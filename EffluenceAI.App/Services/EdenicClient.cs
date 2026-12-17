using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace EffluenceAI.App.Services
{
    public class EdenicClient
    {
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
        private readonly string _base;
        private readonly string _deviceId;
        private readonly string _keys;
        private readonly string _apiKey;

        private static readonly HashSet<string> META_KEYS = new(StringComparer.OrdinalIgnoreCase)
        { "devicesOnline", "attributesUploaded", "telemetryUploaded" };

        public EdenicClient(string edenicBase, string deviceId, string keys, string apiKey)
        {
            _base = edenicBase.TrimEnd('/');
            _deviceId = deviceId;
            _keys = keys;
            _apiKey = apiKey;
        }

        public async Task<JsonDocument?> GetTelemetryAsync(long startMs, long endMs, string? order = "ASC")
        {
            var url = $"{_base}/api/v1/telemetry/{_deviceId}?startTs={startMs}&endTs={endMs}";
            if (!string.IsNullOrWhiteSpace(_keys)) url += $"&keys={Uri.EscapeDataString(_keys)}";
            if (!string.IsNullOrWhiteSpace(order)) url += $"&orderBy={order}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", _apiKey);
            var resp = await _http.SendAsync(req);

            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                using var req2 = new HttpRequestMessage(HttpMethod.Get, url);
                req2.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
                resp = await _http.SendAsync(req2);
            }

            resp.EnsureSuccessStatusCode();
            var stream = await resp.Content.ReadAsStreamAsync();
            return await JsonDocument.ParseAsync(stream);
        }

        // ---- Flexible readers that accept numbers or numeric strings (and ISO time for ts) ----
        private static bool TryGetInt64Flexible(JsonElement el, out long value)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value)) return true;

            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;

                    // also allow ISO time strings: "2025-10-07T12:34:56Z"
                    if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                    {
                        value = dto.ToUnixTimeMilliseconds();
                        return true;
                    }
                }
            }

            value = 0;
            return false;
        }

        private static bool TryGetDoubleFlexible(JsonElement el, out double value)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;

            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s) &&
                    double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value))
                    return true;
            }

            value = 0;
            return false;
        }

        /// <summary>
        /// Flatten to [(ts_ms, {key:value})...] merged by timestamp; numeric values only.
        /// Accepts numbers or numeric strings; ts may be epoch-ms or ISO string.
        /// </summary>
        public static List<(long ts, Dictionary<string, double> kv)> Flatten(JsonDocument? doc)
        {
            var outList = new List<(long, Dictionary<string, double>)>();
            if (doc is null) return outList;

            var buckets = new Dictionary<long, Dictionary<string, double>>();

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var key = prop.Name;
                if (META_KEYS.Contains(key) || prop.Value.ValueKind != JsonValueKind.Array) continue;

                foreach (var item in prop.Value.EnumerateArray())
                {
                    // ts can be "ts", "timestamp", or "time"
                    JsonElement tsEl;
                    if (!(item.TryGetProperty("ts", out tsEl) ||
                          item.TryGetProperty("timestamp", out tsEl) ||
                          item.TryGetProperty("time", out tsEl)))
                        continue;

                    if (!TryGetInt64Flexible(tsEl, out var ts)) continue;

                    // value can be in "value" or "v" and might be a string
                    double val;
                    JsonElement vEl;
                    if ((item.TryGetProperty("value", out vEl) && TryGetDoubleFlexible(vEl, out val)) ||
                        (item.TryGetProperty("v", out vEl) && TryGetDoubleFlexible(vEl, out val)))
                    {
                        if (!buckets.TryGetValue(ts, out var map)) { map = new(); buckets[ts] = map; }
                        map[key] = val;
                    }
                }
            }

            foreach (var kv in buckets.OrderBy(k => k.Key))
                outList.Add((kv.Key, kv.Value));

            return outList;
        }

        public static long? MaxTs(JsonDocument? doc)
        {
            if (doc is null) return null;
            long? m = null;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array || META_KEYS.Contains(prop.Name)) continue;

                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.TryGetProperty("ts", out var tsEl) ||
                        item.TryGetProperty("timestamp", out tsEl) ||
                        item.TryGetProperty("time", out tsEl))
                    {
                        if (TryGetInt64Flexible(tsEl, out var t))
                            m = m is null || t > m ? t : m;
                    }
                }
            }
            return m;
        }

        public async Task<IReadOnlyList<(DateTime Ts, string Key, double Value)>> FetchRangeAsync(
    DateTime fromUtc, DateTime? toUtc = null, CancellationToken ct = default)
        {
            var startMs = new DateTimeOffset(fromUtc.ToUniversalTime()).ToUnixTimeMilliseconds();
            var endMs = new DateTimeOffset((toUtc ?? DateTime.UtcNow).ToUniversalTime()).ToUnixTimeMilliseconds();

            using var doc = await GetTelemetryAsync(startMs, endMs, order: "ASC");
            var flat = Flatten(doc); // [(tsMs, { key: value, ... }), ...]

            var list = new List<(DateTime Ts, string Key, double Value)>(flat.Count * 2);
            foreach (var (tsMs, map) in flat)
            {
                var ts = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime;
                foreach (var kv in map)
                {
                    // kv.Key is the Edenic key (e.g., "ph", "temperature", etc.)
                    // kv.Value is the numeric value we parsed
                    list.Add((ts, kv.Key, kv.Value));
                }
            }
            return list;
        }

        public async Task<IReadOnlyList<(DateTime Ts, string Key, double Value)>> FetchRangeAsync(
    string deviceId, DateTime fromUtc, string keysCsv, CancellationToken ct = default)
        {
            // If the provided device/keys differ from the constructor’s, just build the URL here directly.
            // To keep it simple (and avoid duplicating logic), if they match we delegate to the field-based overload.

            if (string.Equals(deviceId, _deviceId, StringComparison.Ordinal) &&
                string.Equals(keysCsv, _keys, StringComparison.Ordinal))
            {
                return await FetchRangeAsync(fromUtc, null, ct);
            }

            // Ad-hoc request with overrides:
            var startMs = new DateTimeOffset(fromUtc.ToUniversalTime()).ToUnixTimeMilliseconds();
            var endMs = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds();

            var url = $"{_base}/api/v1/telemetry/{Uri.EscapeDataString(deviceId)}?startTs={startMs}&endTs={endMs}";
            if (!string.IsNullOrWhiteSpace(keysCsv)) url += $"&keys={Uri.EscapeDataString(keysCsv)}";
            url += "&orderBy=ASC";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            // Authorization header (handle both formats like your original)
            if (!string.IsNullOrWhiteSpace(_apiKey))
            {
                req.Headers.TryAddWithoutValidation("Authorization", _apiKey);
            }
            using var resp1 = await _http.SendAsync(req, ct);
            var resp = resp1;

            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                using var req2 = new HttpRequestMessage(HttpMethod.Get, url);
                req2.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
                resp = await _http.SendAsync(req2, ct);
            }

            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            var flat = Flatten(doc);
            var list = new List<(DateTime Ts, string Key, double Value)>(flat.Count * 2);
            foreach (var (tsMs, map) in flat)
            {
                var ts = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime;
                foreach (var kv in map) list.Add((ts, kv.Key, kv.Value));
            }
            return list;
        }


    }
}
