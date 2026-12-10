using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlBuildManager.SqlBuild.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SqlBuildManager.SqlBuild.SqlServer.IntegrationTest
{
    [TestClass]
    [DoNotParallelize]
    public class DacPacCleanupUpgradeTest
    {
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RepeatedTargetMarkers_UpgradeExistingTableWithDefault(bool batchScripts)
        {
            string user = Environment.GetEnvironmentVariable("SBM_TEST_SQL_USER") ?? "";
            var connectionString = new SqlConnectionStringBuilder
            {
                DataSource = Environment.GetEnvironmentVariable("SBM_TEST_SQL_SERVER") ?? @"(local)\SQLEXPRESS",
                InitialCatalog = "tempdb",
                IntegratedSecurity = string.IsNullOrWhiteSpace(user),
                TrustServerCertificate = true,
                ConnectTimeout = 5
            };
            if (!connectionString.IntegratedSecurity)
            {
                connectionString.UserID = user;
                connectionString.Password = Environment.GetEnvironmentVariable("SBM_TEST_SQL_PASSWORD") ?? "";
            }

            using var connection = new SqlConnection(connectionString.ConnectionString);
            await connection.OpenAsync();
            using (var setup = connection.CreateCommand())
            {
                setup.CommandText = """
                    CREATE TABLE #CleanupUpgrade (
                        ProductId INT NOT NULL CONSTRAINT DF_CleanupUpgrade DEFAULT ((0)),
                        CONSTRAINT UQ_CleanupUpgrade UNIQUE (ProductId));
                    INSERT INTO #CleanupUpgrade (ProductId) VALUES (7), (9);
                    """;
                await setup.ExecuteNonQueryAsync();
            }

            const string target = "/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */";
            string script = string.Join("\n", target,
                "ALTER TABLE #CleanupUpgrade DROP CONSTRAINT DF_CleanupUpgrade;", "GO",
                "ALTER TABLE #CleanupUpgrade DROP CONSTRAINT UQ_CleanupUpgrade;", "GO", target,
                "ALTER TABLE #CleanupUpgrade ALTER COLUMN ProductId BIGINT NOT NULL;", "GO", target,
                "ALTER TABLE #CleanupUpgrade ADD CONSTRAINT DF_CleanupUpgrade DEFAULT ((0)) FOR ProductId;", "GO");
            string directory = Path.Combine(Path.GetTempPath(), "sbm-cleanup-upgrade-" + Guid.NewGuid().ToString("N"));
            try
            {
                var package = await DacPacHelper.CreateSbmFromDacPacScriptAsync(
                    script, Path.Combine(directory, "upgrade"), batchScripts, "", 30);
                Assert.AreEqual(DacpacDeltasStatus.Success, package.status);
                var extracted = await SqlBuildFileHelper.ExtractSqlBuildZipFileAsync(
                    package.buildPackageName, Path.Combine(directory, "extracted"), false);
                Assert.IsTrue(extracted.success, extracted.result);
                var (success, model) = await SqlBuildFileHelper.LoadSqlBuildProjectFileAsync(extracted.projectFileName, false);
                Assert.IsTrue(success);
                var batcher = new DefaultScriptBatcher();
                foreach (var item in model.Script.OrderBy(s => s.BuildOrder))
                {
                    foreach (var batch in batcher.ReadBatchFromScriptFile(Path.Combine(extracted.workingDirectory, item.FileName!), false, false))
                    {
                        using var command = connection.CreateCommand();
                        command.CommandText = batch;
                        await command.ExecuteNonQueryAsync();
                    }
                }

                using var verify = connection.CreateCommand();
                verify.CommandText = """
                    INSERT INTO #CleanupUpgrade DEFAULT VALUES;
                    SELECT TYPE_NAME(c.user_type_id), c.is_nullable,
                        (SELECT COUNT(*) FROM tempdb.sys.default_constraints d WHERE d.parent_object_id = c.object_id AND d.definition = '((0))'),
                        (SELECT COUNT(*) FROM tempdb.sys.key_constraints k WHERE k.parent_object_id = c.object_id)
                    FROM tempdb.sys.columns c
                    WHERE c.object_id = OBJECT_ID('tempdb..#CleanupUpgrade') AND c.name = 'ProductId';
                    SELECT ProductId FROM #CleanupUpgrade ORDER BY ProductId;
                    """;
                using var reader = await verify.ExecuteReaderAsync();
                Assert.IsTrue(await reader.ReadAsync());
                Assert.AreEqual("bigint", reader.GetString(0));
                Assert.IsFalse(reader.GetBoolean(1));
                Assert.AreEqual(1, reader.GetInt32(2));
                Assert.AreEqual(0, reader.GetInt32(3));
                Assert.IsTrue(await reader.NextResultAsync());
                foreach (long value in new[] { 0L, 7L, 9L })
                {
                    Assert.IsTrue(await reader.ReadAsync());
                    Assert.AreEqual(value, reader.GetInt64(0));
                }
                Assert.IsFalse(await reader.ReadAsync());
            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
        }
    }
}
