using System.IO;
using System.Text.Json;
using System.Globalization;

namespace EffluenceAI.App.Services
{
    public sealed class DatasetFile
    {
        public string FilePath { get; init; } = "";
        public string Name { get; init; } = "";     // display name
        public string Sensor { get; init; } = "";   // PH-001 / TSS-001 / TEMP-001
        public string? Unit { get; init; }

        private readonly Dictionary<string, string> _datasetDisplayToPath = new();

    }

    public sealed class DatasetManager
    {
        public string Root { get; }
        public List<DatasetFile> Available { get; } = new();

        private readonly Action<string>? _log;

        public DatasetManager(string root, Action<string>? log = null)
        {
            Root = root;
            _log = log;
        }

        // Optional: cache limits by dataset path to avoid re-parsing
        private readonly Dictionary<string, (double? lower, double? upper)> _limitsCache
            = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Try to read (lower, upper) limits from the dataset JSON.
        /// Supports either top-level "lower"/"upper" or nested
        /// { "limits": { "lower": ..., "upper": ... } }.
        /// Values may be number or string; both are parsed with InvariantCulture.
        /// </summary>
        public (double? lower, double? upper)? TryGetLimits(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                    return null;

                if (_limitsCache.TryGetValue(filePath, out var cached))
                    return cached;

                using var fs = File.OpenRead(filePath);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;

                // 1) direct props
                var lo = ReadDoubleProp(root, "lower");
                var hi = ReadDoubleProp(root, "upper");

                // 2) or nested under "limits"
                if ((!lo.HasValue || !hi.HasValue) &&
                    root.TryGetProperty("limits", out var limitsEl) &&
                    limitsEl.ValueKind == JsonValueKind.Object)
                {
                    lo ??= ReadDoubleProp(limitsEl, "lower");
                    hi ??= ReadDoubleProp(limitsEl, "upper");
                }

                var result = (lo, hi);
                _limitsCache[filePath] = result;
                return result;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[datasets][TryGetLimits][error] {ex.Message}");
                return null;
            }
        }

        private static double? ReadDoubleProp(JsonElement obj, string propName)
        {
            if (!obj.TryGetProperty(propName, out var el)) return null;

            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d))
                return d;

            if (el.ValueKind == JsonValueKind.String &&
                double.TryParse(el.GetString(),
                                NumberStyles.Float | NumberStyles.AllowThousands,
                                CultureInfo.InvariantCulture,
                                out var s))
                return s;

            return null;
        }

        public void Refresh()
        {
            Available.Clear();
            try
            {
                _log?.Invoke($"[datasets] dir = {Root}  exists = {Directory.Exists(Root)}");
                if (!Directory.Exists(Root)) return;

                var files = Directory.EnumerateFiles(Root, "*.json", SearchOption.TopDirectoryOnly).ToList();
                _log?.Invoke($"[datasets] found {files.Count} *.json");

                foreach (var fp in files)
                {
                    try
                    {
                        using var fs = File.OpenRead(fp);
                        using var doc = JsonDocument.Parse(fs);

                        // Expect: { "sensor": "...", "rows": [ { "ts": ..., "value": ... }, ... ] }
                        var rootEl = doc.RootElement;

                        // sensor
                        string sensor = "";
                        if (rootEl.TryGetProperty("sensor", out var sEl) && sEl.ValueKind == JsonValueKind.String)
                            sensor = sEl.GetString() ?? "";

                        // rows array must exist and be non-empty
                        if (!rootEl.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
                        {
                            _log?.Invoke($"[datasets][skip] no 'rows' array: {Path.GetFileName(fp)}");
                            continue;
                        }
                        if (!rowsEl.EnumerateArray().Any())
                        {
                            _log?.Invoke($"[datasets][skip] rows empty: {Path.GetFileName(fp)}");
                            continue;
                        }

                        var name = Path.GetFileNameWithoutExtension(fp);
                        Available.Add(new DatasetFile
                        {
                            FilePath = fp,
                            Name = name,
                            Sensor = string.IsNullOrWhiteSpace(sensor) ? "(unknown)" : sensor,
                            Unit = rootEl.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.String
                                ? uEl.GetString() : null
                        });
                    }
                    catch (Exception exFile)
                    {
                        _log?.Invoke($"[datasets][skip] {Path.GetFileName(fp)} error: {exFile.Message}");
                    }
                }

                _log?.Invoke($"[datasets] usable = {Available.Count}");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[datasets][error] {ex.Message}");
            }
        }

        // Windowed read for chart path
        public List<(DateTime tsUtc, double value)> GetWindow(string filePath, DateTime fromUtc, DateTime toUtc)
        {
            var list = new List<(DateTime, double)>();
            try
            {
                using var fs = File.OpenRead(filePath);
                using var doc = JsonDocument.Parse(fs);

                if (!doc.RootElement.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
                    return list;

                foreach (var row in rows.EnumerateArray())
                {
                    if (!TryReadTs(row, out var ts)) continue;
                    if (!TryReadVal(row, out var val)) continue;

                    var dt = DateTime.SpecifyKind(ts, DateTimeKind.Utc);
                    if (dt >= fromUtc && dt <= toUtc)
                        list.Add((dt, val));
                }
                list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[datasets][GetWindow][error] {ex.Message}");
            }
            return list;
        }

        private static bool TryReadTs(JsonElement row, out DateTime tsUtc)
        {
            tsUtc = default;
            if (row.TryGetProperty("ts", out var tsEl) ||
                row.TryGetProperty("timestamp", out tsEl) ||
                row.TryGetProperty("time", out tsEl))
            {
                if (tsEl.ValueKind == JsonValueKind.Number && tsEl.TryGetInt64(out var ms))
                {
                    tsUtc = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                    return true;
                }
                if (tsEl.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(tsEl.GetString(), out var dto))
                {
                    tsUtc = dto.UtcDateTime;
                    return true;
                }
            }
            return false;
        }

        private static bool TryReadVal(JsonElement row, out double v)
        {
            v = 0;
            if (row.TryGetProperty("value", out var vEl) || row.TryGetProperty("v", out vEl))
            {
                if (vEl.ValueKind == JsonValueKind.Number && vEl.TryGetDouble(out v)) return true;
                if (vEl.ValueKind == JsonValueKind.String &&
                    double.TryParse(vEl.GetString(), System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out v))
                    return true;
            }
            return false;
        }

    }
}
