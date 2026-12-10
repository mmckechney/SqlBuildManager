using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
        public void Clean_MixedContext_RejectsEntireDeployment(string newline)
        {
            var raw = Upgrade(newline).Replace(DropUnique, Master + newline + "CREATE LOGIN [ExampleLogin] WITH PASSWORD = 'not-a-real-password';");
            AssertFailure(raw, "context");
        }

        [TestMethod]
        [DataRow("USE master;")]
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
            AssertFailure(Master + "\n" + Upgrade(), "context");
            AssertFailure(Upgrade() + "\n" + Master, "context");
            AssertFailure(Master, "context");
            AssertFailure(Target.Replace("the database name", "an unknown database name") + "\n" + DropDefault, "context");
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
        public void Clean_RecognizedHeader_RemovesAllLeadingSettings(string newline, bool bom)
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
            foreach (var raw in new[] { Upgrade() + "\n" + Master, Upgrade() + "\nUSE master;", "ALTER TABLE" })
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
                Upgrade() + "\n" + Master, Path.Combine(directory, "upgrade"), batchScripts, "revision", 30);
            Assert.AreEqual(DacpacDeltasStatus.Failure, result.status);
            Assert.AreEqual("", result.buildPackageName);
            Assert.IsFalse(Directory.Exists(directory));
        }

        [TestMethod]
        [DataRow(false, "PRINT N'Nothing to do';", DacpacDeltasStatus.InSync)]
        [DataRow(true, "PRINT N'Nothing to do';", DacpacDeltasStatus.InSync)]
        [DataRow(false, "/* Post-Deployment Script Template */\nINSERT INTO dbo.Example VALUES (1);", DacpacDeltasStatus.OnlyPostDeployment)]
        [DataRow(true, "/* Post-Deployment Script Template */\nINSERT INTO dbo.Example VALUES (1);", DacpacDeltasStatus.OnlyPostDeployment)]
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
