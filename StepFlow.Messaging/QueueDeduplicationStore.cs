using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace StepFunctionsApp.StepFunctions
{
    /// <summary>
    /// Windowed duplicate-detection store: processed message key → expiry. In-memory with optional JSON-file
    /// persistence (keys reload on <see cref="Initialize"/>, so a restart doesn't reprocess the window).
    /// One StepFlow instance owns its queue consumption — this is not a shared/multi-process store.
    /// </summary>
    public class QueueDeduplicationStore
    {
        /// <summary>Persistence path the builder host uses when Messaging:DuplicateDetection:StorePath is unset.</summary>
        public const string DefaultPath = "flow-state/queue-dedup.json";

        private const int PruneThreshold = 4096;

        private readonly ILogger<QueueDeduplicationStore> _logger;
        private readonly object _lock = new();
        private readonly Dictionary<string, DateTimeOffset> _keys = new();
        private string? _path;

        public QueueDeduplicationStore(ILogger<QueueDeduplicationStore> logger) => _logger = logger;

        /// <summary>Loads persisted keys (if the file exists) and enables persistence. Null/empty path = memory-only.</summary>
        public void Initialize(string? path)
        {
            lock (_lock)
            {
                _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
                if (_path == null) return;
                try
                {
                    if (File.Exists(_path))
                    {
                        var root = JObject.Parse(File.ReadAllText(_path));
                        var now = DateTimeOffset.UtcNow;
                        foreach (var prop in ((root["keys"] as JObject) ?? new JObject()).Properties())
                        {
                            if (DateTimeOffset.TryParse(prop.Value?.ToString(), out var expires) && expires > now)
                                _keys[prop.Name] = expires;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not load the queue dedup store from {Path} — starting empty", _path);
                }
            }
        }

        /// <summary>True when the key was processed within its window.</summary>
        public bool IsDuplicate(string key)
        {
            lock (_lock)
            {
                return _keys.TryGetValue(key, out var expires) && expires > DateTimeOffset.UtcNow;
            }
        }

        /// <summary>Records the key as processed until now+window, then persists the store.</summary>
        public void Mark(string key, TimeSpan window)
        {
            lock (_lock)
            {
                _keys[key] = DateTimeOffset.UtcNow.Add(window);
                if (_keys.Count > PruneThreshold) PruneExpiredLocked();
                SaveLocked();
            }
        }

        private void PruneExpiredLocked()
        {
            var now = DateTimeOffset.UtcNow;
            List<string>? stale = null;
            foreach (var kv in _keys)
            {
                if (kv.Value <= now) (stale ??= new List<string>()).Add(kv.Key);
            }
            if (stale != null)
            {
                foreach (var key in stale) _keys.Remove(key);
            }
        }

        private void SaveLocked()
        {
            if (_path == null) return;
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var keys = new JObject();
                foreach (var kv in _keys) keys[kv.Key] = kv.Value.ToUniversalTime().ToString("O");
                var root = new JObject { ["keys"] = keys };
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, root.ToString());
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not persist the queue dedup store to {Path}", _path);
            }
        }
    }
}
