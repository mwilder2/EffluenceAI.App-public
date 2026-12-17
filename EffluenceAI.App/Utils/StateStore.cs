using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EffluenceAI.App.Utils
{
    public static class StateStore
    {
        private sealed class State
        {
            // Keep the same JSON contract ("last") for backward compat
            [JsonPropertyName("last")]
            public Dictionary<string, long> Last { get; set; } = new();
        }

        private static readonly object _gate = new();

        // Reused JSON options (kills CA1869)
        private static readonly JsonSerializerOptions JsonReadOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions JsonWriteOptions = new()
        {
            WriteIndented = true
        };

        private static string AppDataDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EffluenceAI");

        private static string PathFile => Path.Combine(AppDataDir, "state.json");
        private static State _cache = Load();

        private static State Load()
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                if (File.Exists(PathFile))
                {
                    var json = File.ReadAllText(PathFile);
                    var s = JsonSerializer.Deserialize<State>(json, JsonReadOptions);
                    if (s != null) return s;
                }
            }
            catch (Exception)
            {
                // Try to quarantine a corrupt file so we can recover cleanly
                try
                {
                    var corrupt = Path.Combine(AppDataDir, $"state_corrupt_{DateTime.UtcNow:yyyyMMddHHmmss}.json");
                    File.Move(PathFile, corrupt, overwrite: true);
                }
                catch { /* ignore */ }
                // Fall through to a fresh state
            }
            return new State();
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                var tmp = PathFile + ".tmp";
                var json = JsonSerializer.Serialize(_cache, JsonWriteOptions);

                lock (_gate)
                {
                    File.WriteAllText(tmp, json);
#if NET8_0_OR_GREATER
                    File.Move(tmp, PathFile, overwrite: true);
#else
                    if (File.Exists(PathFile)) File.Delete(PathFile);
                    File.Move(tmp, PathFile);
#endif
                }
            }
            catch { /* swallow: state is non-critical */ }
        }

        public static long? GetLastTs(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return null;
            lock (_gate)
            {
                return _cache.Last.TryGetValue(deviceId, out var v) ? v : (long?)null;
            }
        }

        public static void SetLastTs(string deviceId, long ts)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            lock (_gate)
            {
                _cache.Last[deviceId] = ts;
            }
            Save();
        }

        // Optional niceties:
        public static void SetLastTsIfGreater(string deviceId, long ts)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            lock (_gate)
            {
                if (!_cache.Last.TryGetValue(deviceId, out var cur) || ts > cur)
                    _cache.Last[deviceId] = ts;
            }
            Save();
        }

        public static void RemoveDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            lock (_gate)
            {
                if (_cache.Last.Remove(deviceId))
                    Save();
            }
        }
    }
}
