using Microsoft.Extensions.Logging;
using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SqlBuildManager.SqlBuild.UnitTest
{
    [TestClass]
    public class DacPacHelperTests
    {
        private const string Target = "/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */";
        private const string Master = "/* Please run the below section of statements against 'master' database. */";
        private const string DropDefault = "ALTER TABLE [dbo].[Example] DROP CONSTRAINT [DF_Example_ProductId];";
        private const string DropUnique = "ALTER TABLE [dbo].[Example] DROP CONSTRAINT [UQ_Example_ProductId];";
        private const string AlterColumn = "ALTER TABLE [dbo].[Example] ALTER COLUMN [ProductId] BIGINT NOT NULL;";
        private const string AddDefault = "ALTER TABLE [dbo].[Example] ADD CONSTRAINT [DF_Example_ProductId] DEFAULT ((0)) FOR [ProductId];";
        private const string Options = """
            IF EXISTS (SELECT 1 FROM [sys].[databases] WHERE [name] = N'$(DatabaseName)')
            BEGIN
                ALTER DATABASE [$(DatabaseName)] SET ALLOW_SNAPSHOT_ISOLATION OFF;
            END
            GO
            """;
        private const string ScopedOptions = """
            IF EXISTS (SELECT 1 FROM [sys].[databases] WHERE [name] = N'$(DatabaseName)')
            BEGIN
                ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;
            END
            """;

        private string directory = null!;

        [TestInitialize]
        public void Initialize() => directory = Path.Combine(Path.GetTempPath(), "sbm-dacpac-" + Guid.NewGuid().ToString("N"));

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }

        private static string Upgrade(string newline = "\n") =>
            string.Join(newline, Target, DropDefault, "GO", DropUnique, "GO", Target, AlterColumn, "GO", Target, AddDefault, "GO");

        [TestMethod]
        [DataRow("\r\n")]
        [DataRow("\n")]
        public void Clean_RepeatedTargetMarkers_PreservesEveryOperationInOrder(string newline)
        {
            var raw = Upgrade(newline);
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw.Replace(Target, "").Trim(), cleaned);
        }

        [TestMethod]
        [DataRow("\r\n")]
        [DataRow("\n")]
        public void Clean_MixedContext_RemovesMasterSectionAndPreservesTargetOperations(string newline)
        {
            string master = Master + newline + "CREATE LOGIN [ExampleLogin] WITH PASSWORD = 'not-a-real-password';";
            var raw = Upgrade(newline).Replace(DropUnique, master);
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(Upgrade(newline).Replace(Target, "").Replace(DropUnique + newline + "GO" + newline, "").Trim(),
                WithoutExclusionNotices(cleaned));
        }

        [TestMethod]
        [DataRow("USE [other];")]
        [DataRow("IF 1 = 1 BEGIN USE [$(DatabaseName)]; END")]
        [DataRow("CREATE LOGIN [ExampleLogin] WITH PASSWORD = 'not-a-real-password';")]
        [DataRow("ALTER LOGIN [ExampleLogin] DISABLE;")]
        [DataRow("DROP LOGIN [ExampleLogin];")]
        [DataRow("CREATE DATABASE [other];")]
        [DataRow("ALTER DATABASE [other] SET READ_ONLY;")]
        [DataRow("DROP DATABASE [other];")]
        [DataRow("CREATE SERVER ROLE [ExampleRole];")]
        [DataRow("ALTER SERVER ROLE [ExampleRole] ADD MEMBER [ExampleLogin];")]
        [DataRow("DROP SERVER ROLE [ExampleRole];")]
        public void Clean_UnsupportedContextOrServerOperation_Fails(string sql) =>
            AssertFailure(Target + "\n" + DropDefault + "\nGO\n" + sql);

        [TestMethod]
        public void Clean_NonTargetMarkers_AreRejectedAtEveryPosition()
        {
            string unknown = Target.Replace("the database name", "an unknown database name");
            AssertFailure(unknown + "\n" + Upgrade(), "context");
            AssertFailure(Upgrade() + "\n" + unknown, "context");
            AssertFailure(unknown, "context");
        }

        [TestMethod]
        [DataRow("USE master;", "USE [$(DatabaseName)];", "\n")]
        [DataRow("use [MaStEr];", "USE [$(DatabaseName)];", "\r\n")]
        [DataRow(Master, Target, "\n")]
        [DataRow(Master + "\nUSE [master];", Target + "\nUSE [$(DatabaseName)];", "\r\n")]
        [DataRow("USE master;", Target, "\n")]
        [DataRow(Master, "USE [$(DatabaseName)];", "\n")]
        public void Clean_MasterContext_RemovesAllBatchesUntilTargetResumes(string master, string target, string newline)
        {
            string removed = """
                -- secret comment
                CREATE LOGIN [ExampleLogin] WITH PASSWORD = N'not-a-real-password';
                GO
                PRINT N'$(Unknown)';
                GO
                IF 1 = 1 BEGIN ALTER LOGIN [ExampleLogin] DISABLE; END
                GO
                """;
            string raw = string.Join(newline, DropDefault, "GO", master, "GO", removed.ReplaceLineEndings(newline),
                target, "GO", AlterColumn, "GO", master, "GO", removed.ReplaceLineEndings(newline));

            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            string retainedContext = target.Replace(Target, "").Replace("USE [$(DatabaseName)];", "");
            Assert.AreEqual(string.Join(newline, DropDefault, "GO", retainedContext, "GO", AlterColumn, "GO"),
                WithoutExclusionNotices(cleaned));
        }

        [TestMethod]
        [DataRow("USE master;")]
        [DataRow(Master)]
        [DataRow("USE [master];\nGO\nCREATE LOGIN [ExampleLogin] WITH PASSWORD = 'not-a-real-password';")]
        [DataRow(Master + "\n/* Post-Deployment Script Template */\nPRINT N'secret';")]
        public void Clean_OnlyMasterContext_ReturnsInSync(string raw)
        {
            Assert.AreEqual(DacpacDeltasStatus.InSync, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual("", WithoutExclusionNotices(cleaned));
        }

        [TestMethod]
        public void Clean_RemovedPostDeploymentMarker_DoesNotHideTargetSchemaChanges()
        {
            string raw = Master + "\n/* Post-Deployment Script Template */\nPRINT N'secret';\nGO\n" + Upgrade();
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(Upgrade().Replace(Target, "").Trim(), WithoutExclusionNotices(cleaned));
        }

        [TestMethod]
        public void Clean_MasterSections_DoNotWeakenValidationOfRetainedSql()
        {
            AssertFailure("USE master;\nGO\nUSE [other];", "USE");
            AssertFailure(Master + "\n" + Target + "\nCREATE LOGIN [ExampleLogin] WITH PASSWORD = 'secret';", "operation");
            AssertFailure("USE master;\nGO\nUSE [$(DatabaseName)];\nSELECT N'$(Unknown)';", "variable");
            AssertFailure(Master + "\n" + Target + "\nIF 1 = 1 BEGIN USE master; END", "operation");
        }

        [TestMethod]
        public void Clean_MasterRemoval_LogsWarningWithoutSensitiveSql()
        {
            var logger = new Mock<ILogger>();
            string raw = """
                USE master;
                GO
                -- sensitive comment
                CREATE LOGIN [SensitiveLogin] WITH PASSWORD = N'escaped''password';
                GO
                EXEC(N'connection string with secrets');
                GO
                """ + "\n" + Upgrade();

            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacScriptCleaner.Clean(raw, out _, out var error, logger.Object));
            Assert.AreEqual("", error);
            var entry = logger.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log));
            Assert.AreEqual(LogLevel.Warning, entry.Arguments[0]);
            string? message = entry.Arguments[2]?.ToString();
            Assert.IsNotNull(message);
            Assert.Contains("master", message);
            Assert.Contains("lines 1-", message);
            Assert.Contains("redacted", message);
            foreach (string sensitive in new[] { "sensitive comment", "SensitiveLogin", "escaped", "password", "connection string", "secrets" })
                Assert.DoesNotContain(sensitive, message);
        }

        [TestMethod]
        public void Clean_TargetUseStatements_AreRemovedWithoutChangingDdl()
        {
            string raw = "use [$(DatabaseName)];\nGO\n" + Upgrade() + "\nUSE [$(DatabaseName)];";
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw.Replace(Target, "").Replace("use [$(DatabaseName)];", "").Replace("USE [$(DatabaseName)];", "").Trim(), cleaned);
        }

        [TestMethod]
        [DataRow("\r\n", false)]
        [DataRow("\n", false)]
        [DataRow("\r\n", true)]
        [DataRow("\n", true)]
        public void Clean_RecognizedHeader_PreservesSessionSettingsAndRemovesDatabaseOptions(string newline, bool bom)
        {
            string header = """
                /* Deployment script for Example */
                GO
                SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON;
                SET NUMERIC_ROUNDABORT OFF;
                GO
                :setvar DatabaseName "Example"
                :setvar DefaultFilePrefix "Example"
                :setvar DefaultDataPath ""
                :setvar DefaultLogPath ""
                GO
                :on error exit
                GO
                :setvar __IsSqlCmdEnabled "True"
                GO
                IF N'$(__IsSqlCmdEnabled)' NOT LIKE N'True'
                BEGIN
                    PRINT N'SQLCMD mode must be enabled to successfully execute this script.';
                    SET NOEXEC ON;
                END
                GO
                """;
            string raw = (bom ? "\uFEFF" : "") + header.ReplaceLineEndings(newline) + newline +
                Target + newline + Options.ReplaceLineEndings(newline) + newline +
                Options.ReplaceLineEndings(newline) + newline + Upgrade(newline);
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.IsFalse(cleaned.Contains("$(", StringComparison.Ordinal));
            Assert.IsFalse(cleaned.Contains("ALTER DATABASE", StringComparison.Ordinal));
            Assert.IsFalse(cleaned.Contains(":setvar", StringComparison.Ordinal));
            StringAssert.Contains(cleaned, "SET ANSI_NULLS, ANSI_PADDING");
            StringAssert.Contains(cleaned, "SET NUMERIC_ROUNDABORT OFF;");
            Assert.IsTrue(cleaned.EndsWith(Upgrade(newline).Replace(Target, "").Trim(), StringComparison.Ordinal));
        }

        [TestMethod]
        [DataRow("\r\n")]
        [DataRow("\n")]
        public void Clean_DirectivesInsideSqlCmdGuard_PreservesFollowingDdl(string newline)
        {
            string guard = """
                IF N'$(__IsSqlCmdEnabled)' NOT LIKE N'True'
                BEGIN
                    :setvar DatabaseName "Example"
                    PRINT N'SQLCMD mode must be enabled to successfully execute this script.';
                    :setvar DefaultFilePrefix "Example"
                    SET NOEXEC ON;
                END
                """;
            string raw = guard.ReplaceLineEndings(newline) + newline + "GO" + newline + DropDefault;

            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual("GO" + newline + DropDefault, cleaned);
        }

        [TestMethod]
        [DataRow("CREATE PROCEDURE dbo.EnableSnapshots AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;")]
        [DataRow("ALTER PROCEDURE dbo.EnableSnapshots AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;")]
        [DataRow("CREATE OR ALTER PROCEDURE dbo.EnableSnapshots AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;")]
        [DataRow("CREATE TRIGGER dbo.EnableSnapshots ON dbo.Example AFTER INSERT AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;")]
        [DataRow("ALTER TRIGGER dbo.EnableSnapshots ON dbo.Example AFTER INSERT AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;")]
        [DataRow("CREATE OR ALTER TRIGGER dbo.EnableSnapshots ON dbo.Example AFTER INSERT AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;")]
        [DataRow("CREATE PROCEDURE dbo.SetParallelism AS ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;")]
        public void Clean_StoredModuleContextOperation_PreservesDefinition(string raw)
        {
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw, cleaned);
        }

        [TestMethod]
        [DataRow("IF 1 = 1 BEGIN ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON; END")]
        [DataRow("BEGIN ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON; END")]
        public void Clean_DeploymentContextOperationAfterModule_Fails(string deployment)
        {
            string raw = "CREATE PROCEDURE dbo.EnableSnapshots AS ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;\nGO\n" + deployment;
            AssertFailure(raw, "operation");
        }

        [TestMethod]
        public void Clean_SettingsDoNotRestartAfterDdl_AndMixedBlocksAreNotDiscarded()
        {
            AssertFailure(Upgrade() + "\n" + Options, "operation");
            AssertFailure(Options.Replace("END", DropDefault + "\nEND"), "operation");
            var raw = DropDefault + "\nGO\nSET ANSI_NULLS OFF;\nGO\n" + AlterColumn;
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw, cleaned);
        }

        [TestMethod]
        public void Clean_LegacyDatabaseOptionsHeader_IsSupported()
        {
            string raw = "\uFEFF:setvar DatabaseName \"Example\"\nGO\n" +
                Options.Replace("[sys].[databases]", "[master].[dbo].[sysdatabases]") + "\n" + Upgrade();
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.IsFalse(cleaned.Contains("$(", StringComparison.Ordinal));
            Assert.IsTrue(cleaned.EndsWith(Upgrade().Replace(Target, "").Trim(), StringComparison.Ordinal));
        }

        [TestMethod]
        [DataRow("\n", false)]
        [DataRow("\r\n", true)]
        public void Clean_ScopedConfigurationHeader_IsAuditedWithoutExposingSql(string newline, bool bom)
        {
            var logger = new Mock<ILogger>();
            string block = ScopedOptions.Replace("BEGIN", "BEGIN\n-- sensitive configuration comment").ReplaceLineEndings(newline);
            string raw = (bom ? "\uFEFF" : "") + "SET ANSI_NULLS ON;" + newline + "GO" + newline +
                block + newline + "GO" + newline + Upgrade(newline);

            Assert.AreEqual(DacpacDeltasStatus.Success,
                DacPacScriptCleaner.Clean(raw, out var cleaned, out var error, out var removals, logger.Object), error);
            var removal = removals.Single(r => r.RequiresAttention);
            Assert.AreEqual(block, raw.Substring(removal.StartOffset, removal.Length));
            Assert.AreEqual(3, removal.StartLine);
            StringAssert.Contains(cleaned, "SET ANSI_NULLS ON;");
            StringAssert.Contains(cleaned, $"-- SBM excluded source lines {removal.StartLine}-{removal.EndLine}:");
            Assert.IsFalse(cleaned.Contains("ALTER DATABASE", StringComparison.Ordinal));
            Assert.IsFalse(cleaned.Contains("sensitive configuration comment", StringComparison.Ordinal));
            var entry = logger.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log));
            Assert.AreEqual(LogLevel.Warning, entry.Arguments[0]);
            string message = entry.Arguments[2]?.ToString() ?? "";
            Assert.IsFalse(message.Contains("sensitive configuration comment", StringComparison.Ordinal));
            Assert.IsFalse(message.Contains("MAXDOP", StringComparison.Ordinal));
            Assert.IsFalse(message.Contains("$(DatabaseName)", StringComparison.Ordinal));
        }

        [TestMethod]
        public void Clean_ScopedConfiguration_MustBeGuardedForTargetAndConfinedToHeader()
        {
            foreach (string raw in new[]
            {
                "ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;",
                ScopedOptions.Replace("N'$(DatabaseName)'", "N'OtherDatabase'"),
                ScopedOptions.Replace("END", "UPDATE dbo.Example SET ProductId = 1;\nEND"),
                ScopedOptions + "\nELSE SELECT 1;",
                Upgrade() + "\n" + ScopedOptions,
                ScopedOptions.Replace("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;",
                    "ALTER DATABASE [OtherDatabase] SET READ_ONLY;")
            })
                AssertFailure(raw, "operation");
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Package_ConfigurationOnly_FailsWithoutCreatingFiles(bool batchScripts)
        {
            var result = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                "SET ANSI_NULLS ON;\nGO\n" + ScopedOptions, Path.Combine(directory, "upgrade"), batchScripts, "", 30);
            Assert.AreEqual(DacpacDeltasStatus.Failure, result.status);
            Assert.AreEqual("", result.buildPackageName);
            Assert.IsFalse(Directory.Exists(directory));
        }

        [TestMethod]
        public void Clean_CommentAndStringLookalikes_DoNotActAsControlMarkers()
        {
            var raw = """
                -- USE master; GO $(DatabaseName)
                /* Example: Please run the below section of statements against 'master' database. */
                PRINT N'GO USE master; Please run the below section of statements against the database';
                GO
                CREATE PROCEDURE [dbo].[GOExample]
                AS
                BEGIN
                    /* Please run the below section of statements against 'master' database. */
                    /* Post-Deployment Script Template */
                    SELECT N'GO
                USE master;';
                END
                """;
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw, cleaned);
        }

        [TestMethod]
        [DataRow(":r other.sql")]
        [DataRow(":setvar Unexpected \"value\"")]
        [DataRow(":on error ignore")]
        [DataRow("SELECT N'$(DatabaseName)';")]
        [DataRow("SELECT $(Unknown);")]
        [DataRow("/* unterminated")]
        [DataRow("SELECT N'unterminated")]
        [DataRow("ALTER TABLE")]
        [DataRow("SELECT 1;\nGO 2")]
        public void Clean_UnsupportedOrMalformedInput_FailsExplicitly(string sql) => AssertFailure(sql);

        [TestMethod]
        public void Clean_HeaderDirectivesCannotAppearAfterRealSql() =>
            AssertFailure(DropDefault + "\nGO\n:setvar DatabaseName \"Example\"", "header");

        [TestMethod]
        [DataRow("")]
        [DataRow(" \r\n\t")]
        [DataRow("-- nothing to do\nGO\nPRINT N'Nothing to do';\nGO")]
        [DataRow("/* no changes */")]
        [DataRow(Target)]
        [DataRow("SET ANSI_NULLS ON;\nGO\nSET NUMERIC_ROUNDABORT OFF;")]
        public void Clean_NoExecutableChanges_ReturnsInSync(string raw) =>
            Assert.AreEqual(DacpacDeltasStatus.InSync, DacPacHelper.CleanDacPacScript(raw, out _));

        [TestMethod]
        public void Clean_HeaderlessDdlAndShortSchemaChanges_AreNotSkipped()
        {
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(DropDefault, out var cleaned));
            Assert.AreEqual(DropDefault, cleaned);
            string raw = DropDefault + "\nGO\n/* Post-Deployment Script Template */\nINSERT INTO dbo.Example VALUES (1);";
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out cleaned));
            Assert.AreEqual(raw, cleaned);
        }

        [TestMethod]
        public void Clean_PostDeploymentOnly_PreservesExistingSkipPolicy()
        {
            string raw = Target + "\n/* Post-Deployment Script Template */\nINSERT INTO dbo.Example VALUES (1);";
            Assert.AreEqual(DacpacDeltasStatus.OnlyPostDeployment, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw.Replace(Target, "").Trim(), cleaned);
        }

        [TestMethod]
        public void Clean_MixedLineEndingsAndNoFinalDelimiter_PreservesTransactionsAndUnicode()
        {
            string raw = Target + "\r\nBEGIN TRANSACTION;\n" + DropDefault + "\r\nGO\n" +
                Target + "\n" + AlterColumn + "\r\nGO\n" + AddDefault + "\nPRINT N'\u00E9';\r\nCOMMIT TRANSACTION;";
            Assert.AreEqual(DacpacDeltasStatus.Success, DacPacHelper.CleanDacPacScript(raw, out var cleaned));
            Assert.AreEqual(raw.Replace(Target, "").Trim(), cleaned);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Package_RepeatedMarkers_PreservesOrderedOperations(bool batchScripts)
        {
            var result = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                Upgrade(), Path.Combine(directory, "upgrade"), batchScripts, "", 30);
            Assert.AreEqual(DacpacDeltasStatus.Success, result.status);
            Assert.AreEqual(Path.Combine(directory, "upgrade.sbm"), result.buildPackageName);
            await AssertPackagedUpgrade(result.buildPackageName);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Package_MasterSections_AreNotIncludedInDeployment(bool batchScripts)
        {
            string master = Master + "\nUSE master;\nGO\nCREATE LOGIN [ExampleLogin] WITH PASSWORD = 'secret';\nGO\n";
            string raw = master + Upgrade() + "\n" + master;
            var result = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                raw, Path.Combine(directory, "upgrade"), batchScripts, "", 30);

            Assert.AreEqual(DacpacDeltasStatus.Success, result.status);
            await AssertPackagedUpgrade(result.buildPackageName);
            using var archive = ZipFile.OpenRead(result.buildPackageName);
            string sql = ReadSql(archive);
            Assert.DoesNotContain("USE master", sql);
            StringAssert.Contains(sql, "-- SBM excluded source lines");
            Assert.DoesNotContain("ExampleLogin", sql);
            Assert.DoesNotContain("secret", sql);
        }

        [TestMethod]
        public void BatchAndSaveScripts_PortableFileNames_AreSafeAcrossPlatforms()
        {
            Directory.CreateDirectory(directory);
            string script = "/* Deployment script for empty-target\r\n\r\nThis code.sql. */\r\nGO\r\nCREATE TABLE [dbo].[Example] ([Id] int NOT NULL);";

            var files = DacPacHelper.BatchAndSaveScripts(script, directory);

            Assert.IsTrue(files.Count > 0);
            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                Assert.IsFalse(name.Any(c => c < 32 || "<>:\"|?*\\/".Contains(c)), name);
                SqlBuildManager.SqlBuild.Utilities.PackagePath.NormalizeRelativePath(name);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Package_Failure_WritesNothingAndLeavesExistingFilesUntouched(bool batchScripts)
        {
            Directory.CreateDirectory(directory);
            string package = Path.Combine(directory, "upgrade.sbm");
            string sql = Path.Combine(directory, "upgrade.sql");
            string unrelated = Path.Combine(directory, "unrelated.txt");
            File.WriteAllText(package, "existing package");
            File.WriteAllText(sql, "existing SQL");
            File.WriteAllText(unrelated, "unrelated");
            foreach (var raw in new[] { Upgrade() + "\nUSE [other];", Upgrade() + "\nCREATE LOGIN [ExampleLogin] WITH PASSWORD = 'secret';", "ALTER TABLE" })
            {
                var result = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                    raw, Path.Combine(directory, "upgrade"), batchScripts, "revision", 30);
                Assert.AreEqual(DacpacDeltasStatus.Failure, result.status);
                Assert.AreEqual(string.Empty, result.buildPackageName);
                Assert.AreEqual("existing package", File.ReadAllText(package));
                Assert.AreEqual("existing SQL", File.ReadAllText(sql));
                Assert.AreEqual("unrelated", File.ReadAllText(unrelated));
                Assert.AreEqual(3, Directory.GetFiles(directory).Length);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Package_Failure_DoesNotCreateOutputDirectory(bool batchScripts)
        {
            var result = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                Upgrade() + "\nUSE [other];", Path.Combine(directory, "upgrade"), batchScripts, "revision", 30);
            Assert.AreEqual(DacpacDeltasStatus.Failure, result.status);
            Assert.AreEqual("", result.buildPackageName);
            Assert.IsFalse(Directory.Exists(directory));
        }

        [TestMethod]
        [DataRow(false, "PRINT N'Nothing to do';", DacpacDeltasStatus.InSync)]
        [DataRow(true, "PRINT N'Nothing to do';", DacpacDeltasStatus.InSync)]
        [DataRow(false, "/* Post-Deployment Script Template */\nINSERT INTO dbo.Example VALUES (1);", DacpacDeltasStatus.OnlyPostDeployment)]
        [DataRow(true, "/* Post-Deployment Script Template */\nINSERT INTO dbo.Example VALUES (1);", DacpacDeltasStatus.OnlyPostDeployment)]
        [DataRow(false, "USE master;\nGO\nCREATE LOGIN [ExampleLogin] WITH PASSWORD = 'secret';", DacpacDeltasStatus.InSync)]
        [DataRow(true, "USE master;\nGO\nCREATE LOGIN [ExampleLogin] WITH PASSWORD = 'secret';", DacpacDeltasStatus.InSync)]
        public async Task Package_NoSchemaChanges_ReturnsStatusWithoutWritingFiles(bool batchScripts, string raw, DacpacDeltasStatus expected)
        {
            var result = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                raw, Path.Combine(directory, "upgrade"), batchScripts, "revision", 30);
            Assert.AreEqual(expected, result.status);
            Assert.AreEqual("", result.buildPackageName);
            Assert.IsFalse(Directory.Exists(directory));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task DacFx_GeneratedExistingTableUpgrade_PreservesDependencyChain(bool batchScripts)
        {
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "target.dacpac");
            var source = Path.Combine(directory, "source.dacpac");
            BuildDacPac(target, "INT");
            BuildDacPac(source, "BIGINT");
            string raw = DacPacHelper.ScriptDacPacDeltas(source, target, directory, false, false);
            Assert.IsFalse(string.IsNullOrWhiteSpace(raw));
            var result = await DacPacHelper.CreateSbmFromDacPacDifferencesAsync(source, target, batchScripts, "", 30, false);
            Assert.AreEqual(DacpacDeltasStatus.Success, result.status, raw);
            using var archive = ZipFile.OpenRead(result.buildPackageName);
            string sql = ReadSql(archive);
            Assert.IsTrue(sql.IndexOf("DROP CONSTRAINT [DF_Example_ProductId]", StringComparison.Ordinal) <
                sql.IndexOf("ALTER COLUMN [ProductId] BIGINT", StringComparison.Ordinal), sql);
            Assert.IsTrue(sql.Contains("DROP CONSTRAINT [DF_Example_ProductId]", StringComparison.Ordinal), sql);
            Assert.IsTrue(sql.Contains("ALTER COLUMN [ProductId] BIGINT", StringComparison.Ordinal), sql);
            Assert.IsTrue(sql.Contains("ADD CONSTRAINT [DF_Example_ProductId]", StringComparison.Ordinal), sql);
            Assert.IsTrue(sql.IndexOf("ALTER COLUMN [ProductId] BIGINT", StringComparison.Ordinal) <
                sql.IndexOf("ADD CONSTRAINT [DF_Example_ProductId]", StringComparison.Ordinal), sql);
        }

        [TestMethod]
        public async Task DacFx_IdenticalModels_DoNotCreatePackage()
        {
            Directory.CreateDirectory(directory);
            string source = Path.Combine(directory, "source.dacpac");
            BuildDacPac(source, "INT");
            var result = await DacPacHelper.CreateSbmFromDacPacDifferencesAsync(source, source, false, "revision", 30, false);
            Assert.AreEqual(DacpacDeltasStatus.InSync, result.status);
            Assert.AreEqual("", result.buildPackageName);
            Assert.AreEqual(1, Directory.GetFiles(directory).Length);
        }

        private static void BuildDacPac(string file, string columnType)
        {
            using var model = new TSqlModel(SqlServerVersion.Sql160, new TSqlModelOptions());
            model.AddObjects($"CREATE TABLE [dbo].[Example] ([ProductId] {columnType} NOT NULL CONSTRAINT [DF_Example_ProductId] DEFAULT ((0)));");
            DacPackageExtensions.BuildPackage(file, model, new PackageMetadata { Name = "CleanupRegression", Version = "1.0.0.0" });
        }

        private static string WithoutExclusionNotices(string sql) =>
            Regex.Replace(sql, @"(?m)^-- SBM excluded source lines [^\r\n]*(?:\r?\n)?", "").Trim();

        private static void AssertFailure(string raw, string diagnostic = "")
        {
            Assert.AreEqual(DacpacDeltasStatus.Failure, DacPacHelper.CleanDacPacScript(raw, out var cleaned), raw);
            Assert.AreEqual("", cleaned);
            Assert.AreEqual(DacpacDeltasStatus.Failure, DacPacScriptCleaner.Clean(raw, out _, out var error));
            Assert.IsTrue(error.Contains("line ", StringComparison.Ordinal), error);
            Assert.IsTrue(error.Contains(diagnostic, StringComparison.OrdinalIgnoreCase), error);
        }

        private async Task AssertPackagedUpgrade(string package)
        {
            var extracted = await SqlBuildFileHelper.ExtractSqlBuildZipFileAsync(package, Path.Combine(directory, "extracted"), false);
            Assert.IsTrue(extracted.success, extracted.result);
            var (success, model) = await SqlBuildFileHelper.LoadSqlBuildProjectFileAsync(extracted.projectFileName, false);
            Assert.IsTrue(success);
            string sql = string.Join("\n", model.Script.OrderBy(s => s.BuildOrder)
                .Select(s => File.ReadAllText(Path.Combine(extracted.workingDirectory, s.FileName!))));
            int previous = -1;
            foreach (var operation in new[] { DropDefault, DropUnique, AlterColumn, AddDefault })
            {
                int position = sql.IndexOf(operation, StringComparison.Ordinal);
                Assert.IsTrue(position > previous, sql);
                Assert.AreEqual(position, sql.LastIndexOf(operation, StringComparison.Ordinal), sql);
                previous = position;
            }
        }

        private static string ReadSql(ZipArchive archive) =>
            string.Join("\n", archive.Entries.Where(e => e.FullName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.Ordinal).Select(e =>
                {
                    using var reader = new StreamReader(e.Open());
                    return reader.ReadToEnd();
                }));
    }
}
