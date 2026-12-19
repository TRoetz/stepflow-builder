using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using StepFunctionsApp.StepFunctions;
using Xunit;

namespace StepFunctionsApp.Tests
{
    /// <summary>
    /// Receive-side dedup key store: window semantics, disk persistence across restarts,
    /// expiry filtering on load, corrupt-file resilience and prune behaviour.
    /// </summary>
    public class QueueDeduplicationStoreTests : IDisposable
    {
        private readonly string _dir;

        public QueueDeduplicationStoreTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "stepflow-dedup-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { /* best effort */ }
        }

        private QueueDeduplicationStore MemoryStore()
        {
            var store = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            store.Initialize(path: null); // memory-only
            return store;
        }

        [Fact]
        public void Mark_MakesKeyDuplicateWithinWindow()
        {
            var store = MemoryStore();

            store.Mark("fake:orders:msg-1", TimeSpan.FromHours(1));

            Assert.True(store.IsDuplicate("fake:orders:msg-1"));
            Assert.False(store.IsDuplicate("fake:orders:msg-2"));
        }

        [Fact]
        public void ZeroWindow_IsImmediatelyExpired()
        {
            var store = MemoryStore();

            store.Mark("fake:orders:msg-1", TimeSpan.Zero);

            Assert.False(store.IsDuplicate("fake:orders:msg-1"));
        }

        [Fact]
        public void Marks_PersistToDisk_AndReloadOnInitialize()
        {
            var path = Path.Combine(_dir, "dedup.json");
            var store = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            store.Initialize(path);
            store.Mark("fake:orders:msg-1", TimeSpan.FromHours(1));

            // Simulate a process restart: a fresh store over the same file sees the key.
            var reloaded = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            reloaded.Initialize(path);

            Assert.True(reloaded.IsDuplicate("fake:orders:msg-1"));
            Assert.Contains("\"keys\"", File.ReadAllText(path));
        }

        [Fact]
        public void ExpiredKeys_AreDroppedOnLoad()
        {
            var path = Path.Combine(_dir, "dedup.json");
            File.WriteAllText(path, new JObject
            {
                ["keys"] = new JObject
                {
                    ["expired"] = "2020-01-01T00:00:00.0000000Z",
                    ["valid"] = "2999-01-01T00:00:00.0000000Z",
                },
            }.ToString());

            var store = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            store.Initialize(path);

            Assert.False(store.IsDuplicate("expired"));
            Assert.True(store.IsDuplicate("valid"));
        }

        [Fact]
        public void CorruptFile_StartsEmptyAndRecoversOnNextMark()
        {
            var path = Path.Combine(_dir, "dedup.json");
            File.WriteAllText(path, "this is not json {{{");

            var store = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            store.Initialize(path); // must not throw

            Assert.False(store.IsDuplicate("any"));

            store.Mark("fake:orders:msg-1", TimeSpan.FromHours(1)); // rewrite wins over the corrupt file
            var reloaded = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            reloaded.Initialize(path);
            Assert.True(reloaded.IsDuplicate("fake:orders:msg-1"));
        }

        [Fact]
        public void LargeKeyCount_KeepsValidKeys()
        {
            var store = MemoryStore();

            // Well past the prune threshold: only expired keys may ever be evicted, never valid ones.
            for (var i = 0; i < 5000; i++)
                store.Mark($"fake:orders:{i}", TimeSpan.FromHours(1));

            Assert.True(store.IsDuplicate("fake:orders:0"));
            Assert.True(store.IsDuplicate("fake:orders:4999"));
        }

        [Fact]
        public void ExpiredKeys_ArePrunedOnNextMark()
        {
            var path = Path.Combine(_dir, "dedup.json");
            File.WriteAllText(path, new JObject
            {
                ["keys"] = new JObject { ["expired"] = "2020-01-01T00:00:00.0000000Z" },
            }.ToString());

            var store = new QueueDeduplicationStore(NullLogger<QueueDeduplicationStore>.Instance);
            store.Initialize(path);
            store.Mark("fake:orders:fresh", TimeSpan.FromHours(1));

            // The expired key was loaded out and the file rewritten without it.
            var root = JObject.Parse(File.ReadAllText(path));
            Assert.DoesNotContain("expired", ((JObject)root["keys"]!).Properties().Select(p => p.Name));
        }
    }
}
