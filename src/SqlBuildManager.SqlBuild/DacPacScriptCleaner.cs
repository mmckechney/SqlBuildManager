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
        private static readonly ILogger log = Logging.ApplicationLogging.CreateLogger(typeof(DacPacScriptCleaner));
        private const string ConfigurationReason = "Database configuration must be applied separately to each intended database outside the schema deployment transaction.";
        private const string LoginReason = "Server-scoped login provisioning must be handled once per server before parallel database deployment.";
        private static readonly Regex sqlCmdGuard = new Regex(
            @"\AIF\s+N'\$\(__IsSqlCmdEnabled\)'\s+NOT\s+LIKE\s+N'True'\s+BEGIN\s+PRINT\s+N'SQLCMD mode must be enabled to successfully execute this script\.';\s+SET\s+NOEXEC\s+ON;\s+END\s*;?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex sqlCmdDirective = new Regex(
            @"\A:(?:setvar\s+(?:DatabaseName|DefaultFilePrefix|DefaultDataPath|DefaultLogPath|__IsSqlCmdEnabled)\s+""[^""]*""|on\s+error\s+exit)\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal sealed record Removal(int StartOffset, int Length, int StartLine, int EndLine, string Reason, bool RequiresAttention);

        internal static DacpacDeltasStatus Clean(string source, out string cleaned, out IReadOnlyList<Removal> removals)
        {
            cleaned = string.Empty;
            var removed = new List<Removal>();
            removals = removed;
            var parser = new TSql170Parser(true);
            var tokens = parser.GetTokenStream(new StringReader(source), out var errors);
            if (errors.Count > 0)
                return Fail(errors[0].Line, "Unable to tokenize DACPAC SQL.");

            var masked = new StringBuilder(source);
            foreach (var token in tokens)
            {
                if (token.TokenType == TSqlTokenType.Colon && IsLineStart(source, token.Offset))
                {
                    int end = token.Offset;
                    while (end < source.Length && source[end] != '\r' && source[end] != '\n')
                        end++;
                    if (!sqlCmdDirective.IsMatch(source.Substring(token.Offset, end - token.Offset)))
                        return Fail(token.Line, "Unsupported SQLCMD directive; expand or remove it explicitly before packaging.");
                    Remove(token.Offset, end - token.Offset, "SQLCMD directive is not executed by SBM.", false);
                }
                else if (token.TokenType == TSqlTokenType.MultilineComment && IsGeneratedComment(token.Text))
                {
                    Remove(token.Offset, token.Text.Length, "DacFx execution/header comment is no longer applicable.", false);
                }
            }

            var script = (TSqlScript)parser.Parse(new StringReader(masked.ToString()), out errors);
            if (errors.Count > 0)
                return Fail(errors[0].Line, "Unable to parse DACPAC SQL; no package will be created.");

            var statements = script.Batches.SelectMany(batch => batch.Statements).ToList();
            var retained = new List<TSqlStatement>();
            for (int i = 0; i < statements.Count; i++)
            {
                var statement = statements[i];
                string text = source.Substring(statement.StartOffset, statement.FragmentLength);
                if (sqlCmdGuard.IsMatch(text))
                {
                    RemoveStatement(statement, "Generated SQLCMD-mode guard is unnecessary with SBM.");
                    continue;
                }

                string? reason = GetExclusionReason(statement);
                if (reason == null && statement is PrintStatement && i + 1 < statements.Count)
                {
                    reason = GetExclusionReason(statements[i + 1]);
                }
                if (reason != null)
                {
                    RemoveStatement(statement, reason, true);
                    continue;
                }
                if (statement is UseStatement use && use.DatabaseName.Value == "$(DatabaseName)")
                {
                    RemoveStatement(statement, "SBM selects the target database through its connection and overrides.");
                    continue;
                }
                retained.Add(statement);
            }

            // A mixed control-flow block cannot be dropped without losing database-local work.
            var scopeCheck = new UnsupportedScopeVisitor();
            foreach (var statement in retained)
                statement.Accept(scopeCheck);
            if (scopeCheck.Unsupported != null)
                return Fail(scopeCheck.Unsupported.StartLine, "Unsupported database/server scope or mixed-scope block; separate it explicitly before packaging.");

            var candidate = masked.ToString();
            tokens = parser.GetTokenStream(new StringReader(candidate), out errors);
            foreach (var token in tokens)
            {
                if (token.TokenType != TSqlTokenType.SingleLineComment &&
                    token.TokenType != TSqlTokenType.MultilineComment &&
                    token.Text != null && token.Text.Contains("$(", StringComparison.Ordinal))
                    return Fail(token.Line, "Unresolved SQLCMD variable; SBM does not substitute database names or custom SQLCMD variables.");
            }

            var changes = retained.Where(statement => statement is not PrintStatement && statement is not SetOnOffStatement).ToList();
            if (changes.Count == 0)
            {
                if (removed.Any(removal => removal.RequiresAttention))
                    return Fail(removed.First(removal => removal.RequiresAttention).StartLine, "Only excluded configuration/provisioning work remains; the databases must not be reported as in sync.");
                cleaned = Render(source, removed);
                return DacpacDeltasStatus.InSync;
            }

            int postDeployment = tokens
                .Where(token => token.TokenType == TSqlTokenType.MultilineComment &&
                    token.Text.Contains("Post-Deployment Script Template", StringComparison.Ordinal))
                .Select(token => token.Offset)
                .DefaultIfEmpty(int.MaxValue)
                .First();
            cleaned = Render(source, removed);
            return changes.All(statement => statement.StartOffset > postDeployment)
                ? DacpacDeltasStatus.OnlyPostDeployment
                : DacpacDeltasStatus.Success;

            void RemoveStatement(TSqlStatement statement, string reason, bool attention = false)
                => Remove(statement.StartOffset, statement.FragmentLength, reason, attention);

            void Remove(int offset, int length, string reason, bool attention)
            {
                int startLine = 1 + source.Take(offset).Count(c => c == '\n');
                int endLine = startLine + source.Skip(offset).Take(length).Count(c => c == '\n');
                removed.Add(new Removal(offset, length, startLine, endLine, reason, attention));
                for (int index = offset; index < offset + length; index++)
                    if (masked[index] != '\r' && masked[index] != '\n')
                        masked[index] = ' ';
                if (attention)
                    log.LogWarning("DACPAC source lines {StartLine}-{EndLine} excluded: {Reason}", startLine, endLine, reason);
            }
        }

        private static DacpacDeltasStatus Fail(int line, string message)
        {
            log.LogError("DACPAC cleaning failed at source line {Line}: {Reason}", line, message);
            return DacpacDeltasStatus.Failure;
        }

        private static bool IsLineStart(string source, int offset)
        {
            for (int i = offset - 1; i >= 0 && source[i] != '\r' && source[i] != '\n'; i--)
                if (!char.IsWhiteSpace(source[i]))
                    return false;
            return true;
        }

        private static bool IsGeneratedComment(string text)
        {
            string body = text.Substring(2).TrimStart();
            return body.StartsWith("Deployment script for ", StringComparison.Ordinal) ||
                body.StartsWith("Please run the below section of statements against ", StringComparison.Ordinal) ||
                body.StartsWith("Detect SQLCMD mode and disable script execution if SQLCMD mode is not supported.", StringComparison.Ordinal);
        }

        private static string? GetExclusionReason(TSqlStatement statement)
        {
            switch (statement)
            {
                case CreateLoginStatement:
                case AlterLoginStatement:
                case DropLoginStatement:
                    return LoginReason;
                case AlterDatabaseSetStatement:
                case AlterDatabaseScopedConfigurationStatement:
                    return ConfigurationReason;
                case IfStatement condition when condition.ElseStatement == null:
                    return GetExclusionReason(condition.ThenStatement);
                case BeginEndBlockStatement block when block.StatementList.Statements.Count > 0:
                    var reasons = block.StatementList.Statements.Select(GetExclusionReason).Distinct().ToList();
                    return reasons.Count == 1 ? reasons[0] : null;
                default:
                    return null;
            }
        }

        private static string Render(string source, List<Removal> removals)
        {
            var result = new StringBuilder();
            int offset = 0;
            foreach (var removal in removals.OrderBy(item => item.StartOffset).ThenByDescending(item => item.Length))
            {
                if (removal.StartOffset < offset)
                    continue;
                result.Append(source, offset, removal.StartOffset - offset);
                if (removal.RequiresAttention)
                    result.Append($"-- SBM excluded source lines {removal.StartLine}-{removal.EndLine}: {removal.Reason}{Environment.NewLine}");
                offset = removal.StartOffset + removal.Length;
            }
            result.Append(source, offset, source.Length - offset);
            return result.ToString();
        }

        private sealed class UnsupportedScopeVisitor : TSqlFragmentVisitor
        {
            internal TSqlStatement? Unsupported { get; private set; }

            public override void Visit(TSqlStatement node)
            {
                if (GetExclusionReason(node) != null ||
                    node is UseStatement or CreateDatabaseStatement or DropDatabaseStatement or AlterDatabaseStatement or
                    CreateServerRoleStatement or AlterServerRoleStatement or DropServerRoleStatement or
                    CreateEndpointStatement or AlterEndpointStatement or DropEndpointStatement or
                    AlterServerConfigurationStatement or CreateServerAuditStatement or AlterServerAuditStatement or DropServerAuditStatement or
                    CreateServerAuditSpecificationStatement or AlterServerAuditSpecificationStatement or DropServerAuditSpecificationStatement)
                    Unsupported ??= node;
                base.Visit(node);
            }
        }
    }
}
