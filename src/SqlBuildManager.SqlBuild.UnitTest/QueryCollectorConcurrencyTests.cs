using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlBuildManager.Connection;
using SqlBuildManager.SqlBuild.AdHocQuery;
using SqlBuildManager.SqlBuild.MultiDb;
using SqlBuildManager.SqlBuild.Status;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SqlBuildManager.SqlBuild.UnitTest
{
    [TestClass]
    public class QueryCollectorConcurrencyTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [TestMethod]
        [DataRow(1, 1)]
        [DataRow(3, 3)]
        [DataRow(0, 16)]
        [DataRow(-1, 16)]
        public async Task GetQueryResults_HeldRunners_RespectConcurrencyLimit(int configuredLimit, int expectedLimit)
        {
            int queryCount = expectedLimit * 2 + 1;
            using var runners = new ControlledRunners(queryCount);
            var collector = CreateCollector(queryCount);
            Task<bool> collection = collector.GetQueryResultsAsync(runners.OutputFile, ReportType.CSV,
                "SELECT 1", 30, configuredLimit, runners.RunAsync);

            try
            {
                // The async core queues every target before returning its incomplete collection task.
                await runners.Started[expectedLimit - 1].Task.WaitAsync(Timeout);
                Assert.AreEqual(expectedLimit, runners.StartCount);
                Assert.IsFalse(collection.IsCompleted);

                for (int i = 0; i < queryCount; i++)
                {
                    await runners.Started[i].Task.WaitAsync(Timeout);
                    runners.Release[i].TrySetResult();
                    int next = i + expectedLimit;
                    if (next < queryCount)
                    {
                        await runners.Started[next].Task.WaitAsync(Timeout);
                        Assert.AreEqual(next + 1, runners.StartCount);
                    }
                }

                Assert.IsTrue(await collection.WaitAsync(Timeout));
                Assert.AreEqual(queryCount, runners.StartCount);
                Assert.AreEqual(expectedLimit, runners.PeakConcurrency);
                Assert.AreEqual(0, runners.ActiveCount);
                Assert.AreEqual(queryCount + 1, File.ReadAllLines(runners.OutputFile).Length);
            }
            finally
            {
                await runners.DrainAsync(collection);
            }
        }

        [TestMethod]
        public async Task GetQueryResults_FaultedRunner_ReleasesPermitAndWaitsForQueuedQueries()
        {
            const int queryCount = 3;
            using var runners = new ControlledRunners(queryCount);
            var collector = CreateCollector(queryCount);
            Task<bool> collection = collector.GetQueryResultsAsync(runners.OutputFile, ReportType.CSV,
                "SELECT 1", 30, 1, runners.RunAsync);
            var failure = new InvalidOperationException("Controlled query failure");

            try
            {
                await runners.Started[0].Task.WaitAsync(Timeout);
                Assert.AreEqual(1, runners.StartCount);
                runners.Release[0].TrySetException(failure);

                await runners.Started[1].Task.WaitAsync(Timeout);
                Assert.AreEqual(2, runners.StartCount);
                Assert.IsFalse(collection.IsCompleted, "The collector must wait for the remaining queries after a fault.");
                runners.Release[1].TrySetResult();

                await runners.Started[2].Task.WaitAsync(Timeout);
                Assert.AreEqual(queryCount, runners.StartCount);
                Assert.IsFalse(collection.IsCompleted);
                runners.Release[2].TrySetResult();

                var actual = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    async () => await collection.WaitAsync(Timeout));
                Assert.AreSame(failure, actual);
                Assert.AreEqual(1, runners.PeakConcurrency);
                Assert.AreEqual(0, runners.ActiveCount);
            }
            finally
            {
                await runners.DrainAsync(collection);
            }
        }

        private static QueryCollector CreateCollector(int queryCount)
        {
            var targets = new MultiDbData();
            var server = new ServerData { ServerName = "unused-server" };
            for (int i = 0; i < queryCount; i++)
            {
                string database = $"database-{i}";
                server.Overrides.Add(new DatabaseOverride(server.ServerName, database, database));
            }
            targets.Add(server);
            return new QueryCollector(targets, new ConnectionData());
        }

        private sealed class ControlledRunners : IDisposable
        {
            private readonly string directory = Path.Combine(Path.GetTempPath(), $"QueryCollector-{Guid.NewGuid():N}");
            private int startCount;
            private int activeCount;
            private int peakConcurrency;

            public ControlledRunners(int queryCount)
            {
                Directory.CreateDirectory(directory);
                Started = Enumerable.Range(0, queryCount).Select(_ => NewSignal()).ToArray();
                Release = Enumerable.Range(0, queryCount).Select(_ => NewSignal()).ToArray();
            }

            public string OutputFile => Path.Combine(directory, "results.csv");
            public TaskCompletionSource[] Started { get; }
            public TaskCompletionSource[] Release { get; }
            public int StartCount => Volatile.Read(ref startCount);
            public int ActiveCount => Volatile.Read(ref activeCount);
            public int PeakConcurrency => Volatile.Read(ref peakConcurrency);

            public async Task<(int, string)> RunAsync(QueryCollectionRunner runner)
            {
                int index = Interlocked.Increment(ref startCount) - 1;
                int active = Interlocked.Increment(ref activeCount);
                int peak;
                do
                {
                    peak = Volatile.Read(ref peakConcurrency);
                    if (active <= peak)
                        break;
                }
                while (Interlocked.CompareExchange(ref peakConcurrency, active, peak) != peak);

                Started[index].TrySetResult();
                try
                {
                    await Release[index].Task.WaitAsync(Timeout);
                    string result = Path.Combine(directory, $"query-{index}.csv");
                    await File.WriteAllTextAsync(result, $"value{Environment.NewLine}{runner.Query}{Environment.NewLine}");
                    return (0, result);
                }
                finally
                {
                    Interlocked.Decrement(ref activeCount);
                }
            }

            public async Task DrainAsync(Task collection)
            {
                foreach (var gate in Release)
                    gate.TrySetResult();

                // Observe expected faults without hiding a timeout caused by a stranded semaphore waiter.
                await Task.WhenAny(collection).WaitAsync(Timeout);
                if (collection.IsFaulted)
                    _ = collection.Exception;
                else
                    await collection;
            }

            public void Dispose()
            {
                Directory.Delete(directory, true);
            }

            private static TaskCompletionSource NewSignal()
            {
                return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }
}
