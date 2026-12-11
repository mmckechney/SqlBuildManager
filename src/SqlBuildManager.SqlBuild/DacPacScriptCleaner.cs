using Microsoft.Extensions.Logging;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SqlBuildManager.SqlBuild
{
    internal static class DacPacScriptCleaner
    {
        private const string ContextPrefix = "Please run the below section of statements against";
        private const string TargetContext = ContextPrefix + " the database name that the above [$(DatabaseName)] variable is assigned to.";
        private const string MasterContext = ContextPrefix + " 'master' database.";
        private const string PostDeployment = "Post-Deployment Script Template";
        private static readonly Regex SetVariable = new Regex(
            "^:setvar\\s+(DatabaseName|DefaultFilePrefix|DefaultDataPath|DefaultLogPath|__IsSqlCmdEnabled)\\s+\"(?:[^\"]|\"\")*\"\\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static DacpacDeltasStatus Clean(string script, out string cleaned, out string error, ILogger? log = null)
        {
            cleaned = string.Empty;
            error = string.Empty;
            var removals = new List<(int Start, int Length)>();
            var directives = new List<TSqlParserToken>();
            var parseText = new StringBuilder(script);
            if (script.StartsWith("\uFEFF", StringComparison.Ordinal))
            {
                parseText[0] = ' ';
                removals.Add((0, 1));
            }

            var parser = new TSql170Parser(true);
            var tokens = parser.GetTokenStream(new StringReader(parseText.ToString()), out var errors);
            if (errors.Count != 0)
                return Fail(errors[0].Line, "Malformed SQL", out error);

            foreach (var token in tokens.Where(t => t.TokenType == TSqlTokenType.Colon))
            {
                int lineStart = script.LastIndexOf('\n', Math.Max(0, token.Offset - 1)) + 1;
                if (!string.IsNullOrWhiteSpace(script.Substring(lineStart, token.Offset - lineStart).TrimStart('\uFEFF')))
                    continue;

                int end = token.Offset;
                while (end < script.Length && script[end] != '\r' && script[end] != '\n')
                    end++;
                var directive = script.Substring(token.Offset, end - token.Offset).Trim();
                if (!SetVariable.IsMatch(directive) &&
                    !Regex.IsMatch(directive, @"^:on\s+error\s+exit$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    return Fail(token.Line, "Unsupported SQLCMD directive", out error);

                directives.Add(token);
                removals.Add((token.Offset, end - token.Offset));
                for (int i = token.Offset; i < end; i++)
                    parseText[i] = ' ';
            }

            var fragment = parser.Parse(new StringReader(parseText.ToString()), out errors);
            if (errors.Count != 0 || fragment is not TSqlScript parsed)
                return Fail(errors.Count == 0 ? 1 : errors[0].Line, "Malformed or unsupported DacFx SQL", out error);

            var statements = parsed.Batches.SelectMany(b => b.Statements).ToList();
            var contexts = new List<(int Start, int Line, bool Master)>();
            var postDeploymentOffsets = new List<int>();
            int statementIndex = 0;
            foreach (var token in tokens.Where(t => t.TokenType == TSqlTokenType.MultilineComment))
            {
                // Comments within modules and expressions are SQL payload, not DacFx control markers.
                while (statementIndex < statements.Count &&
                    token.Offset >= statements[statementIndex].StartOffset + statements[statementIndex].FragmentLength)
                    statementIndex++;
                if (statementIndex < statements.Count && Contains(statements[statementIndex], token.Offset))
                    continue;
                var comment = token.Text.Substring(2, token.Text.Length - 4).Trim();
                if (comment.StartsWith(ContextPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    bool master = string.Equals(comment, MasterContext, StringComparison.OrdinalIgnoreCase);
                    if (!master && !string.Equals(comment, TargetContext, StringComparison.OrdinalIgnoreCase))
                        return Fail(token.Line, "Unsupported database context; only the target database is supported", out error);
                    contexts.Add((token.Offset, token.Line, master));
                    removals.Add((token.Offset, token.Text.Length));
                }
                else if (comment.StartsWith(PostDeployment, StringComparison.Ordinal))
                {
                    postDeploymentOffsets.Add(token.Offset);
                }
            }

            foreach (var use in statements.OfType<UseStatement>())
            {
                bool master = string.Equals(use.DatabaseName.Value, "master", StringComparison.OrdinalIgnoreCase);
                if (!master && use.DatabaseName.Value != "$(DatabaseName)")
                    return Fail(use.StartLine, "Unsupported USE statement; only the target database is supported", out error);
                contexts.Add((use.StartOffset, use.StartLine, master));
            }

            var masterRemovals = new List<(int Start, int Length, int Line)>();
            (int Start, int Line)? masterStart = null;
            foreach (var contextChange in contexts.OrderBy(c => c.Start))
            {
                if (contextChange.Master)
                {
                    masterStart ??= (contextChange.Start, contextChange.Line);
                }
                else if (masterStart is { } start)
                {
                    masterRemovals.Add((start.Start, contextChange.Start - start.Start, start.Line));
                    masterStart = null;
                }
            }
            if (masterStart is { } trailing)
                masterRemovals.Add((trailing.Start, script.Length - trailing.Start, trailing.Line));
            removals.AddRange(masterRemovals.Select(r => (r.Start, r.Length)));
            int postDeployment = postDeploymentOffsets
                .Where(offset => !masterRemovals.Any(r => offset >= r.Start && offset < r.Start + r.Length))
                .DefaultIfEmpty(int.MaxValue).Min();

            bool header = true;
            int bodyStart = script.Length;
            var retained = new List<TSqlStatement>();
            var allowedContext = new HashSet<TSqlFragment>();
            foreach (var statement in statements)
            {
                if (masterRemovals.Any(r => statement.StartOffset >= r.Start && statement.StartOffset < r.Start + r.Length))
                {
                    allowedContext.Add(statement);
                }
                else if (statement is UseStatement use)
                {
                    allowedContext.Add(use);
                    removals.Add((use.StartOffset, use.FragmentLength));
                }
                else if (header && (IsSessionSetup(statement) || IsSqlCmdGuard(statement) || IsDatabaseOptions(statement)))
                {
                    allowedContext.Add(statement);
                    removals.Add((statement.StartOffset, statement.FragmentLength));
                }
                else
                {
                    header = false;
                    bodyStart = Math.Min(bodyStart, statement.StartOffset);
                    retained.Add(statement);
                }
            }

            var lateDirective = directives.FirstOrDefault(d => d.Offset > bodyStart &&
                !masterRemovals.Any(r => d.Offset >= r.Start && d.Offset < r.Start + r.Length));
            if (lateDirective != null)
                return Fail(lateDirective.Line, "SQLCMD setup is only supported in the deployment header", out error);

            var context = new ContextVisitor(allowedContext);
            parsed.Accept(context);
            if (context.Unsupported != null)
                return Fail(context.Unsupported.StartLine, "Unsupported database/server operation", out error);

            for (int i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (IsTrivia(token) || removals.Any(r => token.Offset >= r.Start && token.Offset < r.Start + r.Length))
                    continue;
                if (token.TokenType == TSqlTokenType.Go)
                {
                    int next = i + 1;
                    while (next < tokens.Count && IsTrivia(tokens[next]))
                        next++;
                    if (next < tokens.Count && tokens[next].Line == token.Line)
                        return Fail(token.Line, "Unsupported batch repetition", out error);
                }
                if (token.Text.Contains("$(", StringComparison.Ordinal))
                    return Fail(token.Line, "Unresolved SQLCMD variable in deployment SQL", out error);
            }

            var output = new StringBuilder(script);
            var mergedRemovals = new List<(int Start, int Length)>();
            foreach (var removal in removals.OrderBy(r => r.Start))
            {
                if (mergedRemovals.Count == 0 ||
                    removal.Start > mergedRemovals[^1].Start + mergedRemovals[^1].Length)
                {
                    mergedRemovals.Add(removal);
                }
                else
                {
                    var previous = mergedRemovals[^1];
                    int end = Math.Max(previous.Start + previous.Length, removal.Start + removal.Length);
                    mergedRemovals[^1] = (previous.Start, end - previous.Start);
                }
            }
            foreach (var removal in mergedRemovals.AsEnumerable().Reverse())
                output.Remove(removal.Start, removal.Length);
            cleaned = output.ToString().Trim();

            foreach (var removal in masterRemovals)
                log?.LogInformation(
                    "Removed master-targeted DacFx script section starting at line {Line} ({Length} characters). Script contents redacted.",
                    removal.Line, removal.Length);

            if (retained.Any(s => s is not PrintStatement && s.StartOffset < postDeployment))
                return DacpacDeltasStatus.Success;
            if (postDeployment != int.MaxValue)
                return DacpacDeltasStatus.OnlyPostDeployment;
            return DacpacDeltasStatus.InSync;
        }

        private static DacpacDeltasStatus Fail(int line, string message, out string error)
        {
            error = $"{message} at line {line}. No deployment package was created.";
            return DacpacDeltasStatus.Failure;
        }

        private static bool Contains(TSqlFragment fragment, int offset) =>
            offset >= fragment.StartOffset && offset < fragment.StartOffset + fragment.FragmentLength;

        private static bool IsTrivia(TSqlParserToken token) =>
            token.TokenType == TSqlTokenType.WhiteSpace ||
            token.TokenType == TSqlTokenType.SingleLineComment ||
            token.TokenType == TSqlTokenType.MultilineComment ||
            token.TokenType == TSqlTokenType.EndOfFile;

        private static bool IsSessionSetup(TSqlStatement statement)
        {
            const SetOptions enabled = SetOptions.AnsiNulls | SetOptions.AnsiPadding | SetOptions.AnsiWarnings |
                SetOptions.ArithAbort | SetOptions.ConcatNullYieldsNull | SetOptions.QuotedIdentifier;
            return statement is PredicateSetStatement set &&
                ((set.IsOn && set.Options != SetOptions.None && (set.Options & ~enabled) == 0) ||
                 (!set.IsOn && set.Options == SetOptions.NumericRoundAbort));
        }

        private static bool IsSqlCmdGuard(TSqlStatement statement) =>
            statement is IfStatement conditional && conditional.ElseStatement == null &&
            conditional.Predicate is LikePredicate like && like.NotDefined &&
            like.FirstExpression is StringLiteral variable && variable.Value == "$(__IsSqlCmdEnabled)" &&
            like.SecondExpression is StringLiteral value && value.Value == "True" &&
            like.EscapeExpression == null && !like.OdbcEscape &&
            conditional.ThenStatement is BeginEndBlockStatement block && block.StatementList.Statements.Count == 2 &&
            block.StatementList.Statements[0] is PrintStatement print && print.Expression is StringLiteral message &&
            message.Value == "SQLCMD mode must be enabled to successfully execute this script." &&
            block.StatementList.Statements[1] is PredicateSetStatement set && set.IsOn && set.Options == SetOptions.NoExec;

        private static bool IsDatabaseOptions(TSqlStatement statement) =>
            statement is IfStatement conditional && conditional.ElseStatement == null &&
            conditional.Predicate is ExistsPredicate exists &&
            (TokenText(exists.Subquery) == "( SELECT 1 FROM SYS . DATABASES WHERE NAME = N'$(DATABASENAME)' )" ||
             TokenText(exists.Subquery) == "( SELECT 1 FROM MASTER . DBO . SYSDATABASES WHERE NAME = N'$(DATABASENAME)' )") &&
            conditional.ThenStatement is BeginEndBlockStatement block && block.StatementList.Statements.Count == 1 &&
            block.StatementList.Statements[0] is AlterDatabaseSetStatement options &&
            options.DatabaseName?.Value == "$(DatabaseName)" && options.Options.Count > 0;

        private static string TokenText(TSqlFragment fragment) =>
            string.Join(" ", fragment.ScriptTokenStream.Skip(fragment.FirstTokenIndex)
                .Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
                .Where(t => !IsTrivia(t)).Select(t => t.Text.Trim('[', ']').ToUpperInvariant()));

        private sealed class ContextVisitor : TSqlFragmentVisitor
        {
            private readonly HashSet<TSqlFragment> allowed;
            internal TSqlFragment? Unsupported { get; private set; }

            internal ContextVisitor(HashSet<TSqlFragment> allowed) => this.allowed = allowed;

            public override void ExplicitVisit(CreateProcedureStatement node) { }
            public override void ExplicitVisit(AlterProcedureStatement node) { }
            public override void ExplicitVisit(CreateOrAlterProcedureStatement node) { }
            public override void ExplicitVisit(CreateTriggerStatement node) { }
            public override void ExplicitVisit(AlterTriggerStatement node) { }
            public override void ExplicitVisit(CreateOrAlterTriggerStatement node) { }

            public override void Visit(TSqlFragment node)
            {
                if (Unsupported != null || allowed.Any(a => Contains(a, node.StartOffset)))
                    return;
                if (node is UseStatement or AlterDatabaseStatement or CreateDatabaseStatement or DropDatabaseStatement or
                    CreateLoginStatement or AlterLoginStatement or DropLoginStatement or
                    CreateServerRoleStatement or AlterServerRoleStatement or DropServerRoleStatement)
                    Unsupported = node;
            }
        }
    }
}
