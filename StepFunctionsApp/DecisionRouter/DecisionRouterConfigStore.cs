using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace StepFunctionsApp.DecisionRouter
{
    // ═══════════════════════════════════════════════════════════════════════════════
    // DECISION ROUTER CONFIG STORE — one JSON file (decision_router.json) holding the
    // router config document. Lock + atomic temp+move write; missing file ⇒ empty
    // default config, corrupted file ⇒ warning log + empty default (mirrors
    // JsonFileAttributeDomainStore).
    // ═══════════════════════════════════════════════════════════════════════════════

    public class DecisionRouterConfigStore
    {
        private static readonly JsonSerializerSettings CamelCase = new()
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Formatting = Formatting.Indented
        };

        private readonly string _configPath;
        private readonly ILogger<DecisionRouterConfigStore>? _logger;
        private readonly object _lock = new();
        private DecisionRouterConfig _config;

        public DecisionRouterConfigStore(string configPath, ILogger<DecisionRouterConfigStore>? logger = null)
        {
            _configPath = Path.GetFullPath(configPath);
            _logger = logger;
            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(_configPath))
            {
                try
                {
                    _config = JsonConvert.DeserializeObject<DecisionRouterConfig>(File.ReadAllText(_configPath), CamelCase)
                        ?? new DecisionRouterConfig();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Decision router config '{Path}' is corrupted — starting with an empty config", _configPath);
                    _config = new DecisionRouterConfig();
                }
            }
            else
            {
                _logger?.LogWarning("Decision router config '{Path}' does not exist — starting with an empty config", _configPath);
                _config = new DecisionRouterConfig();
            }
        }

        /// <summary>The current config (empty default when no file exists yet).</summary>
        public DecisionRouterConfig Get()
        {
            lock (_lock) return _config;
        }

        /// <summary>Replaces the config and persists it atomically (temp file + move).</summary>
        public void Save(DecisionRouterConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            lock (_lock)
            {
                _config = config;
                WriteToDisk();
            }
        }

        private void WriteToDisk()
        {
            var temp = _configPath + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(_config, CamelCase));
            File.Move(temp, _configPath, overwrite: true);
        }
    }
}
