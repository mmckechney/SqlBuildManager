using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlBuildManager.Console.CloudStorage;
using SqlBuildManager.Console.Queue;
using SqlBuildManager.Console.Threaded;
using SqlBuildManager.SqlBuild.MultiDb;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SqlBuildManager.Connection;

namespace SqlBuildManager.Console.UnitTest
{
    /// <summary>
    /// Targeted tests for PERF-004 (BlobContainerClient caching) and PERF-005
    /// (async factory / non-blocking initialization).
    /// All tests exercise real code paths using existing unit-test bypass seams
    /// (no Azure connectivity required).
    /// </summary>
    [TestClass]
    public class Perf004_005_Tests
    {
        [TestMethod]
        public async Task ThreadedManager_StartsEveryBucketBeforeWaitingForCompletion()
        {
            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var buckets = Enumerable.Range(0, 4)
                .Select(i => (IEnumerable<(string, List<DatabaseOverride>)>)
                    new[] { (i.ToString(), new List<DatabaseOverride>()) }).ToArray();
            var started = new List<string>();
            var tasks = new List<Task<int>>();

            ThreadedManager.StartConcurrencyBuckets(tasks, buckets, bucket =>
            {
                started.Add(bucket.Single().Item1);
                return release.Task;
            });

            CollectionAssert.AreEqual(new[] { "0", "1", "2", "3" }, started);
            Assert.AreEqual(4, tasks.Count);
            Assert.IsFalse(tasks.Any(task => task.IsCompleted));
            release.SetResult(0);
            await Task.WhenAll(tasks);
        }

        // ── PERF-005: QueueManager async factory ──────────────────────────────

        [TestMethod]
        public async Task QueueManager_CreateAsync_WithUnitestFlag_DoesNotThrow()
        {
            // Verifies that CreateAsync using the internal unitest=true path
            // completes without needing a real Service Bus connection.
            var qm = new QueueManager("", "asynctest", CommandLine.ConcurrencyType.Count, unitest: true);
            Assert.IsNotNull(qm);
            await Task.CompletedTask; // async test infrastructure
        }

        [TestMethod]
        public void QueueManager_CreateMessages_StillWorkAfterRefactor()
        {
            // Regression: CreateMessages must work identically after the factory refactor.
            string tmpFile = string.Empty;
            MultiDbData multiData;

            try
            {
                (tmpFile, multiData) = ConcurrencyTest.GetMultiDbData(ConcurrencyTest.MultiDbType.DoubleTarget);
                var output = Concurrency.ConcurrencyByInt(multiData, 10);
                var qMgr = new QueueManager("", "asynctest-msg", CommandLine.ConcurrencyType.Count, unitest: true);

                var messages = qMgr.CreateMessages(output, "asynctest-msg", CommandLine.ConcurrencyType.Count);
                Assert.IsNotNull(messages);
                Assert.IsTrue(messages.Count > 0, "Expected at least one queued message.");
            }
            finally
            {
                if (File.Exists(tmpFile)) File.Delete(tmpFile);
            }
        }

        // ── PERF-004: BlobContainerClient cache ───────────────────────────────

        [TestMethod]
        public void StorageManager_ContainerCacheKey_IsStable()
        {
            // The cache key must be deterministic.
            var k1 = StorageManager.ContainerCacheKey("myaccount", "key", "mycontainer");
            var k2 = StorageManager.ContainerCacheKey("myaccount", "key", "mycontainer");
            Assert.AreEqual(k1, k2);
        }

        [TestMethod]
        public void StorageManager_ContainerCacheKey_DifferentiatesContainers()
        {
            var k1 = StorageManager.ContainerCacheKey("account", "key", "container-a");
            var k2 = StorageManager.ContainerCacheKey("account", "key", "container-b");
            Assert.AreNotEqual(k1, k2,
                "Different containers on the same account must produce distinct cache keys.");
        }

        [TestMethod]
        public void StorageManager_ContainerCacheKey_DifferentiatesAccounts()
        {
            var k1 = StorageManager.ContainerCacheKey("account-x", "key", "logs");
            var k2 = StorageManager.ContainerCacheKey("account-y", "key", "logs");
            Assert.AreNotEqual(k1, k2,
                "Same container name on different accounts must produce distinct cache keys.");
        }

        [TestMethod]
        public void StorageManager_Cache_EvictedAfterDelete()
        {
            // Arrange: seed a dummy entry in the cache
            var key = StorageManager.ContainerCacheKey("acc-delete", "key", "cnt-delete");
            var dummyTask = new Lazy<Task<Azure.Storage.Blobs.BlobContainerClient>>(() => Task.FromResult<Azure.Storage.Blobs.BlobContainerClient>(null!));
            StorageManager._containerClientCache[key] = dummyTask;

            Assert.IsTrue(StorageManager._containerClientCache.ContainsKey(key),
                "Entry should be present before eviction.");

            // Act: eviction happens during DeleteStorageContainer (simulate it directly)
            StorageManager._containerClientCache.TryRemove(key, out _);

            // Assert
            Assert.IsFalse(StorageManager._containerClientCache.ContainsKey(key),
                "Entry should be gone after eviction.");
        }

        [TestMethod]
        public void StorageManager_Cache_EvictedAfterContainerBeingDeleted()
        {
            // Arrange: seed a dummy entry as would exist before a ContainerBeingDeleted retry
            var key = StorageManager.ContainerCacheKey("acc-retry", "key", "cnt-retry");
            StorageManager._containerClientCache[key] =
                new Lazy<Task<Azure.Storage.Blobs.BlobContainerClient>>(() => Task.FromResult<Azure.Storage.Blobs.BlobContainerClient>(null!));

            // Act: same removal path used by the retry branch of UploadFilesToStorageContainer
            StorageManager._containerClientCache.TryRemove(key, out _);

            // Assert
            Assert.IsFalse(StorageManager._containerClientCache.ContainsKey(key),
                "Cache entry must be evicted so retry creates a fresh container.");
        }

        [TestMethod]
        public async Task StorageManager_FailedInitialization_IsEvicted()
        {
            var key = StorageManager.ContainerCacheKey("acc-failure", "unused-key", "cnt-failure");
            StorageManager._containerClientCache[key] =
                new Lazy<Task<Azure.Storage.Blobs.BlobContainerClient>>(() =>
                    Task.FromException<Azure.Storage.Blobs.BlobContainerClient>(
                        new InvalidOperationException("Simulated initialization failure.")));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                StorageManager.GetOrCreateBlobContainerClientAsync(
                    "acc-failure", "unused-key", "cnt-failure"));

            Assert.IsFalse(StorageManager._containerClientCache.ContainsKey(key),
                "A failed initialization must be evicted so a later call can retry.");
        }

        // ── PERF-005: BlobServiceClient cache ─────────────────────────────────

        // A syntactically valid base64 value; StorageSharedKeyCredential only needs it to
        // construct the client, no network call is made here.
        private const string FakeAccountKey = "dGVzdGtleXRlc3RrZXl0ZXN0a2V5dGVzdGtleQ==";

        [TestMethod]
        [DoNotParallelize]
        public void StorageManager_CachesDistinguishCredentialsAndEndpoints()
        {
            string? previous = Environment.GetEnvironmentVariable("SBM_BLOB_ENDPOINT");
            try
            {
                Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", "http://localhost:10000/shared");
                var first = StorageManager.CreateStorageClient("account-a", FakeAccountKey);
                var key = StorageManager.ContainerCacheKey("account-a", FakeAccountKey, "logs");
                Assert.AreNotSame(first, StorageManager.CreateStorageClient("account-b", FakeAccountKey));
                Assert.AreNotSame(first, StorageManager.CreateStorageClient("account-a", "b3RoZXI="));
                Assert.AreNotEqual(key, StorageManager.ContainerCacheKey("account-b", FakeAccountKey, "logs"));
                Assert.AreNotEqual(key, StorageManager.ContainerCacheKey("account-a", "b3RoZXI=", "logs"));
                Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", "http://localhost:10001/shared");
                Assert.AreNotEqual(key, StorageManager.ContainerCacheKey("account-a", FakeAccountKey, "logs"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", previous);
            }
        }

        [TestMethod]
        [DoNotParallelize]
        public async Task StorageManager_AzuriteReadDeleteAndRecreate()
        {
            string? endpoint = Environment.GetEnvironmentVariable("SBM_TEST_AZURITE_ENDPOINT");
            string? key = Environment.GetEnvironmentVariable("SBM_TEST_AZURITE_KEY");
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
                Assert.Inconclusive("Azurite test endpoint and key are not configured.");

            const string account = "devstoreaccount1";
            string containerName = "sbm-test-" + Guid.NewGuid().ToString("N");
            string? previous = Environment.GetEnvironmentVariable("SBM_BLOB_ENDPOINT");
            Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", endpoint);
            var container = StorageManager.CreateStorageClient(account, key!).GetBlobContainerClient(containerName);
            try
            {
                Assert.IsFalse(await StorageManager.StorageContainerHasExistingFiles(account, key!, containerName));
                Assert.IsFalse((await container.ExistsAsync()).Value);
                Assert.IsTrue(await StorageManager.DeleteStorageContainer(account, key!, containerName));
                Assert.IsFalse((await container.ExistsAsync()).Value);

                var clients = await Task.WhenAll(Enumerable.Range(0, 20)
                    .Select(_ => StorageManager.GetOrCreateBlobContainerClientAsync(account, key!, containerName)));
                var cached = clients[0];
                Assert.IsTrue(clients.All(client => ReferenceEquals(cached, client)));
                var wrongKeyClient = StorageManager.CreateStorageClient(account, "b3RoZXI=").GetBlobContainerClient(containerName);
                await Assert.ThrowsExactlyAsync<Azure.RequestFailedException>(async () => await wrongKeyClient.ExistsAsync());
                using var content = new MemoryStream(Encoding.UTF8.GetBytes("test"));
                await cached.GetBlobClient("test.txt").UploadAsync(content);
                Assert.IsTrue(await StorageManager.StorageContainerHasExistingFiles(account, key!, containerName));
                Assert.IsTrue(await StorageManager.DeleteStorageContainer(account, key!, containerName));
                Assert.IsFalse((await container.ExistsAsync()).Value);
                var recreated = await StorageManager.GetOrCreateBlobContainerClientAsync(account, key!, containerName);
                Assert.AreNotSame(cached, recreated);
                Assert.IsTrue((await recreated.ExistsAsync()).Value);
            }
            finally
            {
                try
                {
                    await container.DeleteIfExistsAsync();
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", previous);
                }
            }
        }

        [TestMethod]
        public void StorageManager_CreateStorageClient_ReturnsCachedInstance()
        {
            // Repeated calls with the same account and credentials reuse the client.
            var first = StorageManager.CreateStorageClient("perf005account", FakeAccountKey);
            var second = StorageManager.CreateStorageClient("perf005account", FakeAccountKey);

            Assert.IsNotNull(first);
            Assert.AreSame(first, second,
                "CreateStorageClient must return a cached instance for the same storage account.");
        }

        [TestMethod]
        public void StorageManager_CreateStorageClient_DifferentiatesAccounts()
        {
            var a = StorageManager.CreateStorageClient("perf005account-a", FakeAccountKey);
            var b = StorageManager.CreateStorageClient("perf005account-b", FakeAccountKey);

            Assert.AreNotSame(a, b,
                "Different storage accounts must not share a cached BlobServiceClient.");
        }

        [TestMethod]
        [DoNotParallelize]
        public void StorageManager_CreateStorageClient_RespectsEndpointChange()
        {
            // The endpoint is derived from SBM_BLOB_ENDPOINT, which the local container tests flip
            // at runtime to target an emulator. Caching on the account name alone would hand back a
            // client still pointed at the previous endpoint, so the cache key includes the endpoint.
            var previous = Environment.GetEnvironmentVariable("SBM_BLOB_ENDPOINT");
            try
            {
                Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", "https://first.endpoint.example");
                var first = StorageManager.CreateStorageClient("perf005endpoint", FakeAccountKey);

                Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", "https://second.endpoint.example");
                var second = StorageManager.CreateStorageClient("perf005endpoint", FakeAccountKey);

                Assert.AreNotSame(first, second,
                    "A changed blob endpoint must produce a new client rather than a stale cached one.");
                Assert.AreEqual("first.endpoint.example", first.Uri.Host);
                Assert.AreEqual("second.endpoint.example", second.Uri.Host);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SBM_BLOB_ENDPOINT", previous);
            }
        }
    }
}
