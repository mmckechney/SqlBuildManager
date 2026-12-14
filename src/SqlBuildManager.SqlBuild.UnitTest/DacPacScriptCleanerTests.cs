using Microsoft.SqlServer.TransactSql.ScriptDom;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

namespace SqlBuildManager.SqlBuild.UnitTest
{
    [TestClass]
    public class DacPacScriptCleanerTests
    {
        [TestMethod]
        [DataRow("\n")]
        [DataRow("\r\n")]
        public void Clean_PreservesLocalMigrationAcrossRepeatedContextMarkers(string newline)
        {
            string source = ReadDeploymentFixture().ReplaceLineEndings(newline);
            var status = DacPacScriptCleaner.Clean(source, out string cleaned, out var removals);

            Assert.AreEqual(DacpacDeltasStatus.Success, status);
            string[] preserved =
            {
                "SET ANSI_NULLS, ANSI_PADDING", "SET NUMERIC_ROUNDABORT OFF;",
                "DROP INDEX [IX_vSampleAccountLinks_ExternalKey]", "DROP CONSTRAINT [DF_TaskSubscriptions_PlanCode]",
                "DROP CONSTRAINT [UQ_AccountCode]", "ALTER COLUMN [PlanCode]",
                "ADD CONSTRAINT [DF_TaskSubscriptions_PlanCode]", "CREATE TABLE [dbo].[__SampleMigrationLog]",
                "UPDATE TaskDeliveryProcess", "DECLARE capability_cursor", "DECLARE partner_capability_cursor",
                "INSERT INTO dbo.SampleRuntimeSettings", "MERGE INTO SampleRuntimeSettings",
                "DELETE FROM dbo.SampleRuntimeSettings", "DROP TABLE [dbo].[RetiredTaskPool]",
                "DELETE FROM dbo.SampleDeploymentAudit", "ORDER BY AppliedAt DESC"
            };
            int previous = -1;
            foreach (string text in preserved)
            {
                int position = cleaned.IndexOf(text, StringComparison.Ordinal);
                Assert.IsTrue(position > previous, $"Missing or reordered: {text}");
                previous = position;
            }
            Assert.IsFalse(cleaned.Contains("CREATE LOGIN"));
            Assert.IsFalse(cleaned.Contains("FixtureOnly-NotARealPassword-000!"));
            Assert.IsFalse(cleaned.Contains("Synthetic deployment message 13."));
            Assert.IsFalse(cleaned.Contains("ALTER DATABASE"));
            Assert.IsFalse(cleaned.Contains("NOEXEC"));
            Assert.IsFalse(cleaned.Contains("Please run"));
            Assert.IsFalse(cleaned.Contains(":setvar"));
            Assert.IsTrue(cleaned.Contains("-- SBM excluded source lines"));
            Assert.AreEqual(4, removals.Count(removal => removal.RequiresAttention));
            var parser = new TSql170Parser(true);
            parser.Parse(new StringReader(cleaned), out var errors);
            Assert.AreEqual(0, errors.Count);

            var originalTokens = parser.GetTokenStream(new StringReader(source), out errors);
            Assert.AreEqual(0, errors.Count);
            var cleanedTokens = parser.GetTokenStream(new StringReader(cleaned), out errors);
            Assert.AreEqual(0, errors.Count);
            var expected = originalTokens.Where(token => IsExecutableToken(token) &&
                !removals.Any(removal => token.Offset >= removal.StartOffset &&
                    token.Offset < removal.StartOffset + removal.Length));
            CollectionAssert.AreEqual(
                expected.Select(token => (token.TokenType, token.Text)).ToArray(),
                cleanedTokens.Where(IsExecutableToken).Select(token => (token.TokenType, token.Text)).ToArray(),
                "Every SQL token and GO delimiter outside audited removals must survive unchanged and in order.");
            Assert.IsFalse(cleanedTokens.Where(IsExecutableToken).Any(token => token.Text.Contains("$(")));
        }

        [TestMethod]
        [DataRow("\n")]
        [DataRow("\r\n")]
        public void Clean_FullFixture_ExcludesOnlyAuditedScaffoldingConfigurationAndLogin(string newline)
        {
            string source = ReadDeploymentFixture().ReplaceLineEndings(newline);
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacScriptCleaner.Clean(source, out _, out var removals));
            const string databaseContext = "/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */";
            string[] expected =
            {
                """
                /*
                Deployment script for SampleTenantStore

                Sanitized synthetic regression fixture; not a deployment script.
                All application identifiers and data are fictional. Structure follows
                a generated DacFx script to reproduce multi-target cleaning behavior.
                */
                """,
                ":setvar DatabaseName \"SampleTenantStore\"",
                ":setvar DefaultFilePrefix \"SampleTenantStore\"",
                ":setvar DefaultDataPath \"\"",
                ":setvar DefaultLogPath \"\"",
                ":on error exit",
                """
                /*
                Detect SQLCMD mode and disable script execution if SQLCMD mode is not supported.
                To re-enable the script after enabling SQLCMD mode, execute the following:
                SET NOEXEC OFF;
                */
                """,
                ":setvar __IsSqlCmdEnabled \"True\"",
                """
                IF N'$(__IsSqlCmdEnabled)' NOT LIKE N'True'
                    BEGIN
                        PRINT N'SQLCMD mode must be enabled to successfully execute this script.';
                        SET NOEXEC ON;
                    END
                """,
                databaseContext,
                """
                IF EXISTS (SELECT 1
                           FROM   [sys].[databases]
                           WHERE  [name] = N'$(DatabaseName)')
                    BEGIN
                        ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;
                    END
                """,
                """
                IF EXISTS (SELECT 1
                           FROM   [sys].[databases]
                           WHERE  [name] = N'$(DatabaseName)')
                    BEGIN
                        ALTER DATABASE [$(DatabaseName)]
                            SET TEMPORAL_HISTORY_RETENTION ON
                            WITH ROLLBACK IMMEDIATE;
                    END
                """,
                "/* Please run the below section of statements against 'master' database. */",
                "PRINT N'Synthetic deployment message 13.';",
                """
                CREATE LOGIN [SampleWorkerLogin]
                    WITH PASSWORD = N'FixtureOnly-NotARealPassword-000!';
                """,
                databaseContext
            };
            CollectionAssert.AreEquivalent(
                expected.Select(text => text.ReplaceLineEndings("\n")).ToArray(),
                removals.Select(removal => source.Substring(removal.StartOffset, removal.Length).ReplaceLineEndings("\n")).ToArray());
            foreach (var removal in removals)
            {
                Assert.AreEqual(source.Take(removal.StartOffset).Count(c => c == '\n') + 1, removal.StartLine);
                Assert.AreEqual(source.Take(removal.StartOffset + removal.Length).Count(c => c == '\n') + 1, removal.EndLine);
            }
            string[] excludedWork = removals.Where(removal => removal.RequiresAttention)
                .Select(removal => source.Substring(removal.StartOffset, removal.Length)).ToArray();
            Assert.AreEqual(4, excludedWork.Length);
            StringAssert.Contains(excludedWork[0], "ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;");
            StringAssert.Contains(excludedWork[1], "SET TEMPORAL_HISTORY_RETENTION ON");
            StringAssert.Contains(excludedWork[2], "PRINT N'Synthetic deployment message 13.';");
            StringAssert.Contains(excludedWork[3], "CREATE LOGIN [SampleWorkerLogin]");
        }

        [TestMethod]
        public void Clean_FullFixture_RetainsEntirePostDeploymentScriptWhenClassifyingPostDeploymentOnly()
        {
            string source = ReadDeploymentFixture().ReplaceLineEndings("\n");
            string postDeployment = source.Substring(source.IndexOf("/*\nPost-Deployment Script Template", StringComparison.Ordinal));

            Assert.AreEqual(DacpacDeltasStatus.OnlyPostDeployment,
                DacPacHelper.CleanDacPacScript(postDeployment, out string cleaned));
            Assert.AreEqual(postDeployment, cleaned);
        }

        [TestMethod]
        public void Clean_FullFixture_UnresolvedSettingValueRejectsTheEntireMigration()
        {
            string source = ReadDeploymentFixture().Replace("'SyntheticValue003'", "'$(UnsupportedSetting)'", StringComparison.Ordinal);

            Assert.AreEqual(DacpacDeltasStatus.Failure, DacPacHelper.CleanDacPacScript(source, out string cleaned));
            Assert.AreEqual(string.Empty, cleaned);
        }

        [TestMethod]
        [DataRow("CREATE TABLE dbo.Example (Id INT);", DacpacDeltasStatus.Success)]
        [DataRow("-- No changes\nGO\nPRINT N'Finished';", DacpacDeltasStatus.InSync)]
        [DataRow("SET ANSI_NULLS ON;\nGO\nPRINT N'Finished';", DacpacDeltasStatus.InSync)]
        [DataRow("/* Post-Deployment Script Template */\nUPDATE dbo.Example SET Id = 1;", DacpacDeltasStatus.OnlyPostDeployment)]
        [DataRow("CREATE TABLE dbo.Example (Id INT);\n/* Post-Deployment Script Template */\nUPDATE dbo.Example SET Id = 1;", DacpacDeltasStatus.Success)]
        public void Clean_ClassifiesStatementsRatherThanHeaderOrLinePosition(string source, DacpacDeltasStatus expected)
        {
            Assert.AreEqual(expected, DacPacHelper.CleanDacPacScript(source, out _));
        }

        [TestMethod]
        [DataRow(":r other.sql\nGO\nSELECT 1;")]
        [DataRow(":setvar Custom \"value\"\nGO\nSELECT 1;")]
        [DataRow("SELECT N'$(DatabaseName)';")]
        [DataRow("SELECT [$(Custom)] FROM dbo.Example;")]
        [DataRow("CREATE TABLE")]
        [DataRow("USE master;\nGO\nCREATE TABLE dbo.Example (Id INT);")]
        [DataRow("IF 1 = 1 BEGIN ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8; UPDATE dbo.Example SET Id = 1; END")]
        [DataRow("IF 1 = 1 BEGIN CREATE LOGIN ExampleLogin WITH PASSWORD = N'NotARealPassword'; SELECT 1; END")]
        [DataRow("CREATE PROCEDURE dbo.Example AS ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;")]
        [DataRow("ALTER SERVER ROLE sysadmin ADD MEMBER ExampleLogin;")]
        [DataRow("ALTER DATABASE Example MODIFY NAME = Other;")]
        [DataRow("ALTER DATABASE Example SET READ_WRITE;")]
        public void Clean_RejectsUnsupportedOrOnlyExcludedWorkWithoutReturningPartialSql(string source)
        {
            Assert.AreEqual(DacpacDeltasStatus.Failure, DacPacHelper.CleanDacPacScript(source, out string cleaned));
            Assert.AreEqual(string.Empty, cleaned);
        }

        [TestMethod]
        public void Clean_PreservesLookalikesInsideStringsAndComments()
        {
            string source = """
                -- $(DatabaseName) is a comment, not a variable to expand.
                /*
                :r not-an-include.sql
                ALTER DATABASE Example SET READ_WRITE;
                */
                SELECT N'CREATE LOGIN ExampleLogin; GO
                :setvar DatabaseName "NotADirective"
                /* Please run the below section of statements against a database. */';
                """;
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(source, out string cleaned));
            Assert.AreEqual(source, cleaned);
        }

        [TestMethod]
        public void Clean_RemovesGeneratedUseButRetainsFollowingStatements()
        {
            string source = ":setvar DatabaseName \"Example\"\nGO\nUSE [$(DatabaseName)];\nGO\nCREATE TABLE dbo.Example (Id INT);";
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(source, out string cleaned));
            Assert.IsFalse(cleaned.Contains("USE"));
            Assert.IsTrue(cleaned.Contains("CREATE TABLE dbo.Example"));
        }

        [TestMethod]
        public async Task Clean_OutputCanBeBatchedAndPackagedWithoutLosingSessionOptionsOrPrerequisites()
        {
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(ReadDeploymentFixture(), out string cleaned));
            string directory = Path.Combine(Path.GetTempPath(), "DacPacCleaner-" + Guid.NewGuid());
            Directory.CreateDirectory(directory);
            try
            {
                var files = DacPacHelper.BatchAndSaveScripts(cleaned, directory);
                string combined = string.Join("\n", files.Select(File.ReadAllText));
                Assert.IsTrue(combined.Contains("SET NUMERIC_ROUNDABORT OFF;"));
                Assert.IsTrue(combined.IndexOf("DROP CONSTRAINT [DF_TaskSubscriptions_PlanCode]", StringComparison.Ordinal) <
                    combined.IndexOf("ALTER COLUMN [PlanCode]", StringComparison.Ordinal));
                string package = Path.Combine(directory, "cleaned.sbm");
                Assert.IsTrue(await SqlBuildFileHelper.SaveSqlFilesToNewBuildFileAsync(package, files, "client", true, 500));
                using var archive = ZipFile.OpenRead(package);
                Assert.AreEqual(files.Count, archive.Entries.Count(entry => entry.Name.EndsWith(".sql", StringComparison.Ordinal)));
                foreach (string file in files)
                {
                    var entry = archive.GetEntry(Path.GetFileName(file));
                    Assert.IsNotNull(entry);
                    using var reader = new StreamReader(entry.Open());
                    Assert.AreEqual(File.ReadAllText(file), reader.ReadToEnd());
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static bool IsExecutableToken(TSqlParserToken token) =>
            token.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or
                TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile);

        private static string ReadDeploymentFixture()
        {
            using var stream = typeof(DacPacScriptCleanerTests).Assembly.GetManifestResourceStream(
                "SqlBuildManager.SqlBuild.UnitTest.Resources.DacPacDeployment.Sanitized.sql")
                ?? throw new InvalidOperationException("The sanitized DACPAC deployment fixture is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
