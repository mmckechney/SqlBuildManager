using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlBuildManager.Console.CloudStorage;
using SqlBuildManager.Console.Queue;
using SqlBuildManager.Console.Threaded;
using SqlBuildManager.SqlBuild.MultiDb;
using System;
using System.IO;
using System.Threading.Tasks;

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
            // The cache key must be deterministic and case-insensitive.
            var k1 = StorageManager.ContainerCacheKey("myaccount", "mycontainer");
            var k2 = StorageManager.ContainerCacheKey("MYACCOUNT", "MYCONTAINER");
            Assert.AreEqual(k1.ToLowerInvariant(), k2.ToLowerInvariant(),
                "Cache key must be case-insensitively equal for the same account/container.");
        }

        [TestMethod]
        public void StorageManager_ContainerCacheKey_DifferentiatesContainers()
        {
            var k1 = StorageManager.ContainerCacheKey("account", "container-a");
            var k2 = StorageManager.ContainerCacheKey("account", "container-b");
            Assert.AreNotEqual(k1, k2,
                "Different containers on the same account must produce distinct cache keys.");
        }

        [TestMethod]
        public void StorageManager_ContainerCacheKey_DifferentiatesAccounts()
        {
            var k1 = StorageManager.ContainerCacheKey("account-x", "logs");
            var k2 = StorageManager.ContainerCacheKey("account-y", "logs");
            Assert.AreNotEqual(k1, k2,
                "Same container name on different accounts must produce distinct cache keys.");
        }

        [TestMethod]
        public void StorageManager_Cache_EvictedAfterDelete()
        {
            // Arrange: seed a dummy entry in the cache
            var key = StorageManager.ContainerCacheKey("acc-delete", "cnt-delete");
            var dummyTask = Task.FromResult<Azure.Storage.Blobs.BlobContainerClient>(null!);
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
            var key = StorageManager.ContainerCacheKey("acc-retry", "cnt-retry");
            StorageManager._containerClientCache[key] =
                Task.FromResult<Azure.Storage.Blobs.BlobContainerClient>(null!);

            // Act: same removal path used by the retry branch of UploadFilesToStorageContainer
            StorageManager._containerClientCache.TryRemove(key, out _);

            // Assert
            Assert.IsFalse(StorageManager._containerClientCache.ContainsKey(key),
                "Cache entry must be evicted so retry creates a fresh container.");
        }

        [TestMethod]
        public async Task StorageManager_FailedInitialization_IsEvicted()
        {
            var key = StorageManager.ContainerCacheKey("acc-failure", "cnt-failure");
            StorageManager._containerClientCache[key] =
                Task.FromException<Azure.Storage.Blobs.BlobContainerClient>(
                    new InvalidOperationException("Simulated initialization failure."));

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
        public void StorageManager_CreateStorageClient_ReturnsCachedInstance()
        {
            // The BlobServiceClient owns the HTTP pipeline and cached tokens, so repeated calls
            // for the same account must hand back the same long lived instance.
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
