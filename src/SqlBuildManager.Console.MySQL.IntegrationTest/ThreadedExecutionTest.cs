using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlBuildManager.Console.CommandLine;
using SqlBuildManager.Console.Threaded;
using SqlBuildManager.Connection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SqlBuildManager.Console.MySQL.IntegrationTest
{
    [TestClass()]
    [DoNotParallelize]
    public class ThreadedExecutionTest
    {
        private TestContext testContextInstance = null!;
        private static List<Initialization> initObjs = new List<Initialization>();

        private Initialization GetInitializationObject()
        {
            Initialization i = new Initialization();
            initObjs.Add(i);
            return i;
        }

        public TestContext TestContext
        {
            get { return testContextInstance; }
            set { testContextInstance = value; }
        }

        [ClassCleanup()]
        public static void MyClassCleanup()
        {
            foreach (Initialization i in initObjs)
                i.Dispose();
        }

        public static IEnumerable<string> ReadLines(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0x1000, FileOptions.SequentialScan);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                yield return line;
            }
        }

        private const string QueuingMarker = "Queuing up thread";
        private const string StartingMarker = "Starting up thread";
        private const string CompleteMarker = "Thread complete";

        private static readonly Regex threadEventPattern = new Regex(
            @"(?<db>[^\s:]+):\s*(?<evt>Queuing up thread|Starting up thread|Thread complete)\s*$",
            RegexOptions.Compiled);

        /// <summary>
        /// Pulls the thread lifecycle records out of the threaded execution log. Matching on the record
        /// content rather than on absolute line numbers keeps these assertions stable when the log
        /// preamble changes or when parallel buckets interleave their output.
        /// </summary>
        private static List<(int LineIndex, string Database, string Event)> ParseThreadEvents(string[] lines)
        {
            var events = new List<(int, string, string)>();
            for (int i = 0; i < lines.Length; i++)
            {
                var match = threadEventPattern.Match(lines[i]);
                if (match.Success)
                {
                    events.Add((i, match.Groups["db"].Value, match.Groups["evt"].Value));
                }
            }
            return events;
        }

        private static string BuildDiagnostics(string[] lines, List<(int LineIndex, string Database, string Event)> events)
        {
            return $"Parsed {events.Count} thread lifecycle records.\n" +
                $"Threaded log:\n{string.Join(Environment.NewLine, lines)}";
        }

        // A fast bucket can advance before another starts, so cross-bucket ordering is not deterministic.
        private static void AssertTargetsQueuedAndStarted(string[] lines, params string[] expectedLeaders)
        {
            var events = ParseThreadEvents(lines);
            string diagnostics = BuildDiagnostics(lines, events);

            Assert.IsTrue(events.Count > 0,
                $"No thread lifecycle records could be parsed from the threaded log.\n{diagnostics}");

            foreach (string leader in expectedLeaders)
            {
                int queued = events.FindIndex(e => e.Database == leader && e.Event == QueuingMarker);
                int started = events.FindIndex(e => e.Database == leader && e.Event == StartingMarker);

                Assert.IsTrue(queued > -1, $"Expected a '{QueuingMarker}' record for '{leader}'.\n{diagnostics}");
                Assert.IsTrue(started > -1, $"Expected a '{StartingMarker}' record for '{leader}'.\n{diagnostics}");
                Assert.IsTrue(queued < started,
                    $"Expected '{leader}' to be queued before it started.\n{diagnostics}");
            }

        }

        /// <summary>
        /// Asserts that a run executed serially: every database is queued, started and completed before the
        /// next one is queued. A single concurrency bucket produces a fully deterministic ordering, so this
        /// checks the complete event stream instead of a couple of hard coded line numbers.
        /// </summary>
        private static void AssertSequentialExecution(string[] lines, params string[] expectedOrder)
        {
            var events = ParseThreadEvents(lines);
            string diagnostics = BuildDiagnostics(lines, events);

            Assert.AreEqual(expectedOrder.Length * 3, events.Count,
                $"Expected {expectedOrder.Length} databases to each produce a queue/start/complete record.\n{diagnostics}");

            string[] expectedEvents = new[] { QueuingMarker, StartingMarker, CompleteMarker };
            for (int i = 0; i < expectedOrder.Length; i++)
            {
                for (int e = 0; e < expectedEvents.Length; e++)
                {
                    var actual = events[(i * 3) + e];
                    Assert.AreEqual(expectedOrder[i], actual.Database,
                        $"Expected record {(i * 3) + e} to belong to '{expectedOrder[i]}'. Execution was not sequential.\n{diagnostics}");
                    Assert.AreEqual(expectedEvents[e], actual.Event,
                        $"Expected record {(i * 3) + e} for '{expectedOrder[i]}' to be '{expectedEvents[e]}'. Execution was not sequential.\n{diagnostics}");
                }
            }
        }

        /// <summary>
        /// Sequential threaded execution (concurrency=1) against 4 MySQL databases
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_ConcurrencyByNumber_1()
        {
            Initialization init = GetInitializationObject();
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);
            init.CopyDbConfigFile4ToTestPath();

            string multiDbOverrideSettingFileName = Initialization.DbConfigFileName;
            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "--loglevel", "debug",
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "true",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0",
                "--concurrency", "1",
                "--concurrencytype", "Count"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();
                string[] executionLogFile = ReadLines(Path.Combine(loggingPath, "SqlBuildManager.ThreadedExecution.log")).ToArray();

                // With concurrency=1 there is a single bucket, so execution must be strictly sequential
                AssertSequentialExecution(executionLogFile,
                    "sbm_mysql_test", "sbm_mysql_test1", "sbm_mysql_test2", "sbm_mysql_test3");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Parallel threaded execution (concurrency=2) against 4 MySQL databases
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_ConcurrencyByNumber_2()
        {
            Initialization init = GetInitializationObject();
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);
            init.CopyDbConfigFile4ToTestPath();

            string multiDbOverrideSettingFileName = Initialization.DbConfigFileName;
            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "true",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0",
                "--concurrency", "2",
                "--concurrencytype", "Count"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();
                string[] executionLogFile = ReadLines(Path.Combine(loggingPath, "SqlBuildManager.ThreadedExecution.log")).ToArray();

                AssertTargetsQueuedAndStarted(executionLogFile, "sbm_mysql_test", "sbm_mysql_test2");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Higher concurrency (4) against 8 MySQL database targets
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_ConcurrencyByNumber_4()
        {
            Initialization init = GetInitializationObject();
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);
            init.CopyDbConfigFile8ToTestPath();

            string multiDbOverrideSettingFileName = Initialization.DbConfigFileName;
            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "true",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0",
                "--concurrency", "4",
                "--concurrencytype", "Count"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();
                string[] executionLogFile = ReadLines(Path.Combine(loggingPath, "SqlBuildManager.ThreadedExecution.log")).ToArray();

                AssertTargetsQueuedAndStarted(executionLogFile, "sbm_mysql_test", "sbm_mysql_test2");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Threaded execution using Server-based concurrency
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_ConcurrencyByServer()
        {
            Initialization init = GetInitializationObject();
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);
            init.CopyDbConfigFile4ToTestPath();

            string multiDbOverrideSettingFileName = Initialization.DbConfigFileName;
            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "--loglevel", "debug",
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "true",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0",
                "--concurrency", "1",
                "--concurrencytype", "Server"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();
                string[] executionLogFile = ReadLines(Path.Combine(loggingPath, "SqlBuildManager.ThreadedExecution.log")).ToArray();

                // All 4 targets share one server, so server based concurrency yields a single sequential bucket
                AssertSequentialExecution(executionLogFile,
                    "sbm_mysql_test", "sbm_mysql_test1", "sbm_mysql_test2", "sbm_mysql_test3");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }
        /// <summary>
        /// MaxByServer concurrency with 2 max per server against 4 databases on same server
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_ConcurrencyByMaxByServer_2()
        {
            Initialization init = GetInitializationObject();
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);
            init.CopyDbConfigFile4ToTestPath();

            string multiDbOverrideSettingFileName = Initialization.DbConfigFileName;
            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "--loglevel", "debug",
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "true",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0",
                "--concurrency", "2",
                "--concurrencytype", "MaxPerServer"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int expected = (int)SqlBuildManager.Interfaces.Console.ExecutionReturn.Successful;
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                Assert.AreEqual(expected, actual);
                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();
                string[] executionLogFile = ReadLines(Path.Combine(loggingPath, "SqlBuildManager.ThreadedExecution.log")).ToArray();

                // The single server bucket is split into 2 sub buckets of 2, so 2 databases lead
                AssertTargetsQueuedAndStarted(executionLogFile, "sbm_mysql_test", "sbm_mysql_test2");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Commit without using retries - verifies log contains proper commit messages
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_CommitWithoutUsingRetries()
        {
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);

            string cfgContents = $"{Initialization.Server}:sbm_mysql_test,sbm_mysql_test\n{Initialization.Server}:sbm_mysql_test,sbm_mysql_test1";
            string multiDbOverrideSettingFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".cfg";
            File.WriteAllText(multiDbOverrideSettingFileName, cfgContents);

            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "--loglevel", "debug",
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "true",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int expected = (int)SqlBuildManager.Interfaces.Console.ExecutionReturn.Successful;
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                Assert.AreEqual(expected, actual);
                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();

                // sbm_mysql_test should commit 
                string[] logFiles = Directory.GetFiles(Path.Combine(loggingPath, "Working", Initialization.Server, "sbm_mysql_test"), "*.log");
                Assert.AreEqual(1, logFiles.Length, "Unable to find sbm_mysql_test log file");
                string logContents = File.ReadAllText(logFiles[0]);
                Assert.IsTrue(logContents.IndexOf("COMMIT") > -1, "sbm_mysql_test log does not contain a 'COMMIT' message");
                Assert.IsTrue(logContents.IndexOf("ROLLBACK") == -1, "sbm_mysql_test contains a 'ROLLBACK' message");

                // sbm_mysql_test1 should commit
                logFiles = Directory.GetFiles(Path.Combine(loggingPath, "Working", Initialization.Server, "sbm_mysql_test1"), "*.log");
                Assert.AreEqual(1, logFiles.Length, "Unable to find sbm_mysql_test1 log file");
                logContents = File.ReadAllText(logFiles[0]);
                Assert.IsTrue(logContents.IndexOf("COMMIT") > -1, "sbm_mysql_test1 log does not contain a 'COMMIT' message");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Non-transactional threaded execution succeeds without retries
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_SuccessWithoutTransactionsNoRetries()
        {
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllBytes(sbmFileName, Properties.Resources.MySQL_InsertForThreadedTest);

            string cfgContents = $"{Initialization.Server}:sbm_mysql_test,sbm_mysql_test\n{Initialization.Server}:sbm_mysql_test,sbm_mysql_test1";
            string multiDbOverrideSettingFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".cfg";
            File.WriteAllText(multiDbOverrideSettingFileName, cfgContents);

            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "--loglevel", "debug",
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "false",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "0"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int expected = (int)SqlBuildManager.Interfaces.Console.ExecutionReturn.Successful;
            int actual = await target.ExecuteAsync();

            try
            {
                if (actual == -600)
                    Assert.Fail("Unable to complete test.");

                Assert.AreEqual(expected, actual, "Run result was not Successful");
                SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();

                // sbm_mysql_test should not have COMMIT/ROLLBACK (non-transactional)
                string[] logFiles = Directory.GetFiles(Path.Combine(loggingPath, "Working", Initialization.Server, "sbm_mysql_test"), "*.log");
                Assert.AreEqual(1, logFiles.Length, "Unable to find sbm_mysql_test log file");
                string logContents = File.ReadAllText(logFiles[0]);
                Assert.IsTrue(logContents.IndexOf("Completed: No Transaction Set") > -1, "sbm_mysql_test does not contain 'Completed: No Transaction Set' message");
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Non-transactional with retries should fail with BadRetryCountAndTransactionalCombo
        /// </summary>
        [TestMethod()]
        public async Task MySQL_ExecuteTest_NonTransactionalWithRetriesArgsFailure()
        {
            string sbmFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".sbm";
            File.WriteAllText(sbmFileName, "");
            string multiDbOverrideSettingFileName = Path.GetTempPath() + Guid.NewGuid().ToString() + ".cfg";
            File.WriteAllText(multiDbOverrideSettingFileName, "");
            string loggingPath = Path.GetTempPath() + Guid.NewGuid().ToString();

            string[] args = (new string[] {
                "threaded", "run",
                "--rootloggingpath", loggingPath,
                "--transactional", "false",
                "--trial", "false",
                "--override", multiDbOverrideSettingFileName,
                "--packagename", sbmFileName,
                "--timeoutretrycount", "20"
            }).Concat(Initialization.GetAuthArgs())
              .Concat(Initialization.GetPlatformArgs())
              .ToArray();

            var cmdLine = CommandLineBuilder.ParseArguments(args);
            ThreadedManager target = new ThreadedManager(cmdLine);
            int expected = (int)SqlBuildManager.Interfaces.Console.ExecutionReturn.BadRetryCountAndTransactionalCombo;
            int actual;
            SqlBuildManager.Logging.Configure.CloseAndFlushAllLoggers();

            try
            {
                actual = await target.ExecuteAsync();
                Assert.AreEqual(expected, actual);
            }
            finally
            {
                try
                {
                    if (File.Exists(sbmFileName)) File.Delete(sbmFileName);
                    if (File.Exists(multiDbOverrideSettingFileName)) File.Delete(multiDbOverrideSettingFileName);
                    if (Directory.Exists(loggingPath)) Directory.Delete(loggingPath, true);
                }
                catch { }
            }
        }
    }
}
