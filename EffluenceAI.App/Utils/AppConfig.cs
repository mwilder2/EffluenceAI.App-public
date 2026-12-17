// AppConfig.cs
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EffluenceAI.App.Utils
{
    /// <summary>
    /// Application config loader with sane defaults, multiple load locations,
    /// ENV fallbacks for secrets, and safe computed accessors.
    /// </summary>
    public sealed class AppConfig
    {
        // ===== Edenic (telemetry) =====
        public string EDENIC_BASE { get; init; } = "https://api.edenic.io";
        public string? EDENIC_API_KEY { get; init; } // prefer ENV if absent
        public string? EDENIC_DEVICE_ID { get; init; }
        /// <summary>CSV of keys to ingest (order matters for some UIs).</summary>
        public string EDENIC_KEYS { get; init; } = "temperature,electrical_conductivity,ph";

        // ===== Polling / windows =====
        /// <summary>Minutes of data to display/fetch per window.</summary>
        public int FETCH_WINDOW_MIN { get; init; } = 15;
        /// <summary>Seconds between background polls (when enabled).</summary>
        public int POLL_INTERVAL_SEC { get; init; } = 60;

        // ===== Demo / behavior toggles =====
        public bool SYNTHETIC_MODE { get; init; } = true;
        public bool AUTO_INIT_ON_START { get; init; } = true;
        public string AUTO_INIT_MODEL { get; init; } = "phi-3-mini-4k-instruct-vitis-npu:1";

        public bool AUTO_START_POLLER { get; init; } = false;
        public bool SKIP_FOUNDRY_MANAGER { get; init; } = false;

        // ===== Foundry Local (OpenAI-compatible) =====
        public string FOUNDRY_BASE_URL { get; init; } = "http://localhost:1234/v1";
        public string? OPENAI_API_KEY { get; init; } // prefer ENV if absent

        // ===== Aliases for backward-compat with current Config.json =====
        public string? EDENIC_BASE_URL { get; init; }  // alias for EDENIC_BASE
        public int? POLL_EVERY_SEC { get; init; }  // alias for POLL_INTERVAL_SEC

        public static string ConfigPath => DefaultConfigPath();

        // Add near your other config fields
        public string? DATASETS_DIR { get; init; }  // optional override via Config.json

        //[JsonIgnore]
        //public string DataSetsDirEffective =>
        //    !string.IsNullOrWhiteSpace(DATASETS_DIR)
        //        ? DATASETS_DIR!
        //        : Path.Combine(AppContext.BaseDirectory, "Datasets"); // default subfolder next to EXEv

        [JsonIgnore]
        public string DataSetsDirEffective
        {
            get
            {
                if (string.IsNullOrWhiteSpace(DATASETS_DIR))
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                        "EffluenceAI", "Datasets");
                return Environment.ExpandEnvironmentVariables(DATASETS_DIR); // supports %LOCALAPPDATA%\...
            }
        }


        // ===== Computed, safe accessors (no mutation of init-only props) =====
        [JsonIgnore] public TimeSpan FetchWindow => TimeSpan.FromMinutes(Math.Max(5, FETCH_WINDOW_MIN));

        /// <summary>Alias-aware configured poll interval (raw, may be &lt;= 0).</summary>
        [JsonIgnore]
        public int PollIntervalConfigured =>
            (POLL_INTERVAL_SEC > 0 ? POLL_INTERVAL_SEC :
            (POLL_EVERY_SEC.HasValue && POLL_EVERY_SEC.Value > 0 ? POLL_EVERY_SEC.Value : 0));

        /// <summary>Clamped poll interval (seconds) with a conservative minimum.</summary>
        [JsonIgnore] public int PollIntervalSafe => Math.Max(10, PollIntervalConfigured);

        [JsonIgnore]
        public string EdenicApiKeyEffective =>
            !string.IsNullOrWhiteSpace(EDENIC_API_KEY)
                ? EDENIC_API_KEY!
                : (Environment.GetEnvironmentVariable("EDENIC_API_KEY") ?? string.Empty);

        [JsonIgnore]
        public string OpenAIKeyEffective =>
            !string.IsNullOrWhiteSpace(OPENAI_API_KEY)
                ? OPENAI_API_KEY!
                : (Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "local-key");

        [JsonIgnore]
        public string EdenicBaseEffective =>
            !string.IsNullOrWhiteSpace(EDENIC_BASE_URL) ? EDENIC_BASE_URL! : EDENIC_BASE;

        [JsonIgnore] public Uri EdenicBaseUri => new Uri(EdenicBaseEffective);
        [JsonIgnore] public Uri FoundryBaseUri => new Uri(FOUNDRY_BASE_URL);

        // === Computed flags ===
        [JsonIgnore]
        public bool HasDevice =>
            !string.IsNullOrWhiteSpace(EDENIC_DEVICE_ID) &&
            !string.IsNullOrWhiteSpace(EdenicApiKeyEffective);

        // ===== Paths / loading =====
        public static string DefaultConfigPath()
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EffluenceAI");
            return Path.Combine(dir, "Config.json");
        }

        /// <summary>
        /// Load order:
        /// 1) explicit path (if provided)
        /// 2) EFFLUENCEAI_CONFIG env var
        /// 3) Config.json next to the executable (portable mode)
        /// 4) %LOCALAPPDATA%\EffluenceAI\Config.json
        /// Falls back to defaults if none exist.
        /// </summary>
        public static AppConfig Load(string? explicitPath = null, Action<string>? devLog = null)
        {
            string ResolvePath()
            {
                if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath)) return explicitPath!;
                var envPath = Environment.GetEnvironmentVariable("EFFLUENCEAI_CONFIG");
                if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath)) return envPath!;
                var exeLocal = Path.Combine(AppContext.BaseDirectory, "Config.json");
                if (File.Exists(exeLocal)) return exeLocal;
                return DefaultConfigPath();
            }

            var path = ResolvePath();
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var cfg = JsonSerializer.Deserialize<AppConfig>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (cfg is not null) return cfg;
                }
                else
                {
                    devLog?.Invoke($"Config not found at '{path}'. Using defaults.");
                }
            }
            catch (Exception ex)
            {
                devLog?.Invoke($"Config load failed from '{path}': {ex.Message}. Using defaults.");
            }

            return new AppConfig();
        }

        /// <summary>Create a template Config.json at the resolved default path (no overwrite).</summary>
        public static string WriteTemplateIfMissing()
        {
            var path = DefaultConfigPath();
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            if (!File.Exists(path))
            {
                var pretty = JsonSerializer.Serialize(new AppConfig(), new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, pretty);
            }
            return path;
        }
    }
}
