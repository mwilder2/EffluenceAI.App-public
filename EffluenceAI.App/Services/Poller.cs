using EffluenceAI.App.Data;
using EffluenceAI.App.Utils;
using System.Windows.Threading;
using System.Net.Http;

namespace EffluenceAI.App.Services
{
    public class Poller
    {

        private static int _idSeed;
        private readonly int _id = Interlocked.Increment(ref _idSeed);

        private sealed class Lease : IDisposable
        {
            private readonly SemaphoreSlim _sem;
            private int _released;
            public Lease(SemaphoreSlim sem) { _sem = sem; }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    try { _sem.Release(); } catch (SemaphoreFullException) { /* ignore stray release */ }
                }
            }
        }

        private async Task<Lease?> TryEnterAsync()
        {
            // 0-timeout: skip if a previous tick is still running; prevents backlog
            return await _gate.WaitAsync(0) ? new Lease(_gate) : null;
        }

        private readonly EdenicClient _edenic;
        private readonly Repository _repo;
        private readonly AppConfig _cfg;
        private readonly string _deviceId;
        private readonly DispatcherTimer _timer;
        private readonly SemaphoreSlim _gate = new(1, 1);
        public event Action? DataArrived;

        public Action<string>? Log; // hook into your Dev log
        public bool IsRunning => _timer.IsEnabled;

        public Poller(EdenicClient edenic, Repository repo, AppConfig cfg)
        {
            _edenic = edenic;
            _repo = repo;
            _cfg = cfg;
            _deviceId = cfg.EDENIC_DEVICE_ID ?? string.Empty;

            // Use alias-aware, clamped poll interval
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_cfg.PollIntervalSafe) };
            _timer.Tick += async (_, __) => await TickAsync();
        }

        // Poller.cs
        public void Start()
        {
            if (_cfg.SYNTHETIC_MODE)
            {
                Log?.Invoke("[poll] disabled (SYNTHETIC_MODE=true)");
                return;
            }

            if (string.IsNullOrWhiteSpace(_deviceId) || string.IsNullOrWhiteSpace(_cfg.EdenicApiKeyEffective))
            {
                Log?.Invoke("[poll] disabled (missing EDENIC_DEVICE_ID or EDENIC_API_KEY)");
                return;
            }

            if (_timer.IsEnabled)
            {
                Log?.Invoke($"[poll#{_id}] already running");
                return;
            }

            _timer.Interval = TimeSpan.FromSeconds(_cfg.PollIntervalSafe);
            _timer.Start();
            Log?.Invoke($"[poll#{_id}] started, every {_cfg.PollIntervalSafe}s, window {_cfg.FetchWindow.TotalMinutes}m");
        }


        public void Stop()
        {
            if (!_timer.IsEnabled) return;
            _timer.Stop();
            Log?.Invoke("[poll] stopped");
        }

        private async Task TickAsync()
        {
            if (_cfg.SYNTHETIC_MODE) { Log?.Invoke("[poll] skip (synthetic mode)"); return; }

            using var lease = await TryEnterAsync();
            if (lease is null) { Log?.Invoke("[poll] skip (in-progress)"); return; }

            //Log?.Invoke("[poll] tick");
            using var cts = new CancellationTokenSource();
            try
            {
                await DoOnePollAsync(cts.Token);
            }
            catch (Exception ex)
            {
                Log?.Invoke("[poll][error] " + ex.Message);
            }
        }

        private async Task DoOnePollAsync(CancellationToken ct)
        {
            if (_cfg.SYNTHETIC_MODE)
            {
                Log?.Invoke("[poll] skip (synthetic mode)");
                return;
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var last = StateStore.GetLastTs(_deviceId);
            var startMs = last.HasValue ? last.Value + 1
                                        : nowMs - (long)_cfg.FetchWindow.TotalMilliseconds;

            try
            {
                // 55s guard without custom HttpClient
                var fetchTask = _edenic.GetTelemetryAsync(startMs, nowMs, "ASC");
                var done = await Task.WhenAny(fetchTask, Task.Delay(TimeSpan.FromSeconds(55), ct));
                if (done != fetchTask)
                {
                    Log?.Invoke("[poll][error] timeout (55s) during GetTelemetryAsync");
                    return;
                }

                using var doc = await fetchTask;           // JsonDocument (or similar)
                var rows = EdenicClient.Flatten(doc);      // your existing helper
                var insertedBySensor = await InsertBatchesAsync(rows);
                var maxTs = EdenicClient.MaxTs(doc);

                if (maxTs.HasValue) StateStore.SetLastTs(_deviceId, maxTs.Value);

                var total = insertedBySensor.Values.DefaultIfEmpty(0).Sum();
                Log?.Invoke($"[poll] ts={rows.Count} inserted={total} last_ts={maxTs}");
                if (total > 0) DataArrived?.Invoke();

            }
            catch (HttpRequestException ex)
            {
                // Network / 4xx/5xx surfaces here depending on EdenicClient behavior
                Log?.Invoke("[poll][http] " + (ex.Message ?? ex.ToString()));
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                Log?.Invoke("[poll][error] canceled (likely timeout)");
            }
            catch (Exception ex)
            {
                Log?.Invoke("[poll][error] " + ex.Message);
            }
        }





        /// <summary>One-shot fetch over a given window (minutes). Returns counts by sensor name.</summary>
        public async Task<Dictionary<string, int>> FetchOnceAsync(int windowMin)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var startMs = nowMs - (long)TimeSpan.FromMinutes(Math.Max(1, windowMin)).TotalMilliseconds;

            using var doc = await _edenic.GetTelemetryAsync(startMs, nowMs, "ASC");
            var rows = EdenicClient.Flatten(doc);

            var by = await InsertBatchesAsync(rows);

            var maxTs = EdenicClient.MaxTs(doc);
            if (maxTs.HasValue) StateStore.SetLastTs(_deviceId, maxTs.Value);

            var total = by.Values.DefaultIfEmpty(0).Sum();
            Log?.Invoke($"[fetch_once] ts={rows.Count} inserted={total}");
            return by;
        }

        // ---- helpers ----

        private async Task<Dictionary<string, int>> InsertBatchesAsync(List<(long tsMs, Dictionary<string, double> kv)> rows)
        {
            var ph = new List<(DateTime tsUtc, double value)>();
            var temp = new List<(DateTime tsUtc, double value)>();
            var cond = new List<(DateTime tsUtc, double value)>();

            foreach (var (ts, kv) in rows)
            {
                var dt = DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime;
                if (kv.TryGetValue("ph", out var pv)) ph.Add((dt, pv));
                if (kv.TryGetValue("temperature", out var tv)) temp.Add((dt, tv));
                if (kv.TryGetValue("electrical_conductivity", out var cv)) cond.Add((dt, cv));
            }

            var by = new Dictionary<string, int>();

            if (ph.Count > 0) { var n = await _repo.InsertReadingsAsync("PH-001", ph); by["PH-001"] = n; }
            if (temp.Count > 0) { var n = await _repo.InsertReadingsAsync("TEMP-001", temp); by["TEMP-001"] = n; }
            if (cond.Count > 0) { var n = await _repo.InsertReadingsAsync("COND-001", cond); by["COND-001"] = n; }

            return by;
        }
    }
}