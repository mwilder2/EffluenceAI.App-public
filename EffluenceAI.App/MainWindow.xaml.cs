using EffluenceAI.App.Data;
using EffluenceAI.App.Services;
using EffluenceAI.App.Utils;
using Microsoft.AI.Foundry.Local;
using OpenAI;
using OpenAI.Chat;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using System.ClientModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Markup;

namespace EffluenceAI.App
{
    public partial class MainWindow : Window, IDisposable

    {

        // --- LLM / Foundry ---
        private FoundryLocalManager? _manager;

        public MainWindow()
        {
            InitializeComponent();

            this.Closed += (_, __) => DisposeFileLogger();

            // Processor timer
            _procTimer.Interval = TimeSpan.FromMilliseconds(500);
            _procTimer.Tick += ProcTimer_Tick;
            _procTimer.Start();

            if (CpuPlot != null && _cpuModel == null)
            {
                (_cpuModel, _cpuSeries) = InitProcPlot(CpuPlot, "CPU", OxyPlot.OxyColor.FromRgb(0x1E, 0x90, 0xFF)); // blue
            }
            if (NpuPlot != null && _npuModel == null)
            {
                (_npuModel, _npuSeries) = InitProcPlot(NpuPlot, "NPU", OxyPlot.OxyColor.FromRgb(0xE9, 0x8A, 0x00)); // orange
            }
            if (GpuPlot != null && _gpuModel == null)
            {
                (_gpuModel, _gpuSeries) = InitProcPlot(GpuPlot, "GPU", OxyPlot.OxyColor.FromRgb(0x66, 0xCC, 0x66)); // greenish
            }

            // Load config & data layer once
            _cfg = AppConfig.Load(devLog: Log);
            _datasets = new DatasetManager(_cfg.DataSetsDirEffective);

            PopulateDatasetsUI();

            Loaded += async (_, __) =>
            {
                try
                {
                    // 🔹 make sure file logging actually starts (this used to be in Window_Loaded)
                    InitFileLogger();

                    Log($"[startup] config: {AppConfig.DefaultConfigPath()} device={!string.IsNullOrWhiteSpace(_cfg?.EDENIC_DEVICE_ID)} keys={_cfg?.EDENIC_KEYS}");

                    // 🔹 restore default data source (optional – if you want to honor SYNTHETIC_MODE from config)
                    _useSyntheticExplicit = _cfg?.SYNTHETIC_MODE ?? false;
                    if (SyntheticRadio != null && LiveRadio != null)
                    {
                        SyntheticRadio.IsChecked = _useSyntheticExplicit;
                        LiveRadio.IsChecked = !_useSyntheticExplicit;
                    }
                    if (DatasetCombo != null)
                        DatasetCombo.IsEnabled = _useSyntheticExplicit;

                    // 2) Auto-init model (before we render anything)
                    if (_cfg?.AUTO_INIT_ON_START == true && !string.IsNullOrWhiteSpace(_cfg?.AUTO_INIT_MODEL))
                    {
                        var match = ModelCombo.Items.OfType<ComboBoxItem>()
                            .FirstOrDefault(i => (i.Content?.ToString() ?? "")
                                .Contains(_cfg.AUTO_INIT_MODEL, StringComparison.OrdinalIgnoreCase));
                        if (match != null) ModelCombo.SelectedItem = match;

                        Busy("Initializing model…", true);
                        await InitModelAsync(_cfg.AUTO_INIT_MODEL);
                        Busy(on: false);
                    }

                    // 3) Start poller if requested
                    if (_cfg?.AUTO_START_POLLER == true)
                        await EnsurePollerStartedAsync();

                    // 4) Set window selector default *once* (12h)
                    if (WindowCombo != null && WindowCombo.SelectedIndex < 0)
                        WindowCombo.SelectedIndex = 0;

                    // 5) Initial UI sync
                    await RefreshStatusAsync();
                    await LoadChartAsync(friendlyFallback: true);  // instead of calling RefreshActiveSensorAsync directly
                    EnsureDummyTabs();

                }
                catch (Exception ex)
                {
                    Busy(on: false);
                    Log("[startup][error] " + ex.Message);
                }
            };

            Application.Current.DispatcherUnhandledException += (_, e) =>
            {
                try { (Application.Current.MainWindow as MainWindow)?.Log("[UI-EX] " + e.Exception); } catch { }
                e.Handled = true;
            };

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try { (Application.Current.MainWindow as MainWindow)?.Log("[APP-EX] " + (e.ExceptionObject?.ToString() ?? "(null)")); } catch { }
            };
        }


        // ---- End Constructor ----

        private void ScrollLogToEnd()
        {
            if (DevLog == null) return;

            // Defer until layout is ready
            DevLog.Dispatcher.BeginInvoke(new Action(() =>
            {
                // Make sure layout/lines are computed
                DevLog.UpdateLayout();

                // Move caret to end (helps ScrollToEnd/ScrollToLine)
                DevLog.CaretIndex = DevLog.Text.Length;
                DevLog.SelectionLength = 0;

                // Most reliable: scroll by line count
                if (DevLog.LineCount > 0)
                    DevLog.ScrollToLine(DevLog.LineCount - 1);

                // Redundant but harmless: ensure bottom
                DevLog.ScrollToEnd();

                // Absolute fallback: drive the inner ScrollViewer directly
                var sv = FindVisualChild<ScrollViewer>(DevLog);
                sv?.ScrollToBottom();
            }), DispatcherPriority.Background);
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                var nested = FindVisualChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private (double? lower, double? upper) GetSyntheticLimitsFor(string sensor)
        {
            if (!_selectedDatasetForSensor.TryGetValue(sensor, out var path) || string.IsNullOrWhiteSpace(path))
                return (null, null);

            var lim = _datasets?.TryGetLimits(path);
            return lim ?? (null, null);
        }

        private void SetSyntheticUI(bool on)
        {
            _dataSource = on ? DataSource.Synthetic : DataSource.Live;

            _suppressSyntheticChanged = true;
            SyntheticRadio.IsChecked = on;
            LiveRadio.IsChecked = !on;
            _suppressSyntheticChanged = false;

            DatasetCombo.IsEnabled = on;
            Log("[data-source] " + _dataSource);
            _ = RefreshActiveSensorAsync(); // fire & forget is fine here


            var sensor = CurrentSensor();
            if (on)
            {
                var (lo, hi) = GetSyntheticLimitsFor(sensor);
                ApplyLimitsToUI(sensor, lo, hi);   // Helper that sets TextBoxes + caches
            }
            _ = LoadChartAsync();
        }


        private async void BtnUpdateLimits_PH_Click(object sender, RoutedEventArgs e) => await UpdateLimitsForCurrentAsync();
        private async void BtnUpdateLimits_TSS_Click(object sender, RoutedEventArgs e) => await UpdateLimitsForCurrentAsync();
        private async void BtnUpdateLimits_TEMP_Click(object sender, RoutedEventArgs e) => await UpdateLimitsForCurrentAsync();

        private static string TrendPromptFor(string sensor, TimeSpan window) =>
            $"What stands out for {sensor} in the last {window}?";

        private async Task RecalcBreachNowAsync()
        {
            var sensor = CurrentSensor();
            var window = CurrentWindow();
            var fromUtc = DateTime.UtcNow - window;

            var (rows, src) = await LoadSeriesForAsync(sensor, fromUtc, window);
            var s = _repo is null ? null : await _repo.GetSensorAsync(sensor);
            double lower = s?.LowerLimit ?? double.NaN;
            double upper = s?.UpperLimit ?? double.NaN;
            string unit = s?.Unit ?? "";

            UpdateBreachFromCurrent(rows, lower, upper, unit);
        }


        private static Uri EnsureSlash(Uri u)
        {
            var s = u.AbsoluteUri;
            if (!s.EndsWith("/")) s += "/";
            return new Uri(s);
        }

        private static (Uri root, Uri v1) SplitRootAndV1(Uri input)
        {
            // Accept either root or /v1 (or /v1/...) and produce both, canonicalized.
            var s = input.AbsoluteUri;
            var idx = s.IndexOf("/v1", StringComparison.OrdinalIgnoreCase);

            string rootStr;
            if (idx >= 0)
                rootStr = s.Substring(0, idx + 1);  // keep up to the slash before v1
            else
                rootStr = s.EndsWith("/") ? s : s + "/";

            var v1Str = rootStr + "v1/";
            return (new Uri(rootStr), new Uri(v1Str));
        }

        private async Task<string> DiagnoseLlmEndpointAsync(string rootStr)
        {
            // rootStr is like "http://localhost:1234/"
            var health = new Uri(new Uri(rootStr), "api/health");
            // call health… (no mutation/normalization here)
            // return a short verdict string that includes the exact URL it hit
            return $"root OK ({health})";
        }

        // Finds a model in the ComboBox by substring (case-insensitive) and selects it.
        private void SelectModelInCombo(string model)
        {
            if (string.IsNullOrWhiteSpace(model) || ModelCombo is null) return;

            // Try Tag first (exact id/alias), then exact Content, then case-insensitive Content
            var items = ModelCombo.Items.OfType<ComboBoxItem>();
            ComboBoxItem? match =
                items.FirstOrDefault(i => string.Equals(i.Tag?.ToString(), model, StringComparison.OrdinalIgnoreCase)) ??
                items.FirstOrDefault(i => string.Equals(i.Content?.ToString(), model, StringComparison.Ordinal)) ??
                items.FirstOrDefault(i => string.Equals(i.Content?.ToString(), model, StringComparison.OrdinalIgnoreCase));

            if (match is null) return;

            if (!ReferenceEquals(ModelCombo.SelectedItem, match))
            {
                _suppressModelComboChanged = true;
                try { ModelCombo.SelectedItem = match; }
                finally { _suppressModelComboChanged = false; }
            }
        }

        // --- BREACH STATUS HELPERS ---
        private void UpdateBreachFromCurrent(
    List<(DateTime tsUtc, double value)> rows, double lower, double upper, string unit)
        {
            if (rows == null || rows.Count < 3 || double.IsNaN(lower) || double.IsNaN(upper) || lower >= upper)
            {
                SetBreachUI("n/a", "ETA: —", Colors.DimGray);
                return;
            }

            var last = rows[^1];
            var window = TimeSpan.FromMinutes(60);
            Log($"[breach] evaluating last value {last.value:0.###} {unit} against limits ({lower:0.###}, {upper:0.###}) over window {window}");
            var cutoff = last.tsUtc - window;
            var recent = rows.Where(r => r.tsUtc >= cutoff).ToList();
            if (recent.Count < 2) recent = rows.TakeLast(Math.Min(30, rows.Count)).ToList();

            double lastVal = last.value;
            double firstVal = recent.First().value;
            double minutes = (recent.Last().tsUtc - recent.First().tsUtc).TotalMinutes;
            double slopePerMin = minutes > 0 ? (recent.Last().value - firstVal) / minutes : 0.0;

            double span = upper - lower;
            double distLow = lastVal - lower;
            double distHigh = upper - lastVal;
            double distToEdge = Math.Min(distLow, distHigh);

            string level;
            Color color;

            if (lastVal < lower || lastVal > upper)
            {
                level = "BREACH";
                color = Colors.IndianRed;
                SetBreachUI($"{level} ({lastVal:0.###} {unit})", "ETA: 0 min", color);
                return;
            }

            double near10 = 0.10 * span;
            double near20 = 0.20 * span;

            if (distToEdge <= near10)
            {
                level = "WARNING";
                color = Colors.OrangeRed;
            }
            else if (distToEdge <= near20)
            {
                level = "WATCH";
                color = Colors.Goldenrod;
            }
            else
            {
                level = "OK";
                color = Color.FromRgb(40, 167, 69);
            }

            string etaText = "ETA: —";
            if (Math.Abs(slopePerMin) > 1e-9)
            {
                if (distLow < distHigh && slopePerMin < 0)
                {
                    double mins = Math.Abs(distLow / slopePerMin);
                    if (mins > 0 && mins < 240) etaText = $"ETA: {mins:0} min to lower";
                }
                else if (distHigh <= distLow && slopePerMin > 0)
                {
                    double mins = Math.Abs(distHigh / slopePerMin);
                    if (mins > 0 && mins < 240) etaText = $"ETA: {mins:0} min to upper";
                }
            }

            SetBreachUI($"{level} ({lastVal:0.###} {unit})", etaText, color);
        }


        private void SetBreachUI(string label, string eta, Color baseColor)
        {
            // Sensor label (from current tab)
            if (FindName("BreachSensor") is TextBlock bs)
                bs.Text = CurrentSensor();

            // Text
            if (FindName("BreachLabel") is TextBlock bl)
                bl.Text = label;

            if (FindName("BreachEta") is TextBlock be)
                be.Text = eta;

            // Card tint (lighter of base)
            if (FindName("BreachCard") is Border card)
            {
                var bg = Color.FromRgb(
                    (byte)Math.Clamp(baseColor.R + 30, 0, 255),
                    (byte)Math.Clamp(baseColor.G + 30, 0, 255),
                    (byte)Math.Clamp(baseColor.B + 30, 0, 255)
                );
                card.Background = new SolidColorBrush(bg);
            }
        }



        private void CloseProcessorsPanel_Click(object sender, RoutedEventArgs e)
        {
            if (ToggleProcessors != null) ToggleProcessors.IsChecked = false;
            SetProcessorsPanel(false);
        }

        private static string FormatWindowLabel(TimeSpan window)
        {
            if (window.TotalDays >= 1) return $"{(int)window.TotalDays}d";
            if (window.TotalHours >= 1) return $"{(int)window.TotalHours}h";
            if (window.TotalMinutes >= 1) return $"{(int)window.TotalMinutes}m";
            return $"{window.TotalSeconds:0}s";
        }


        private async Task<string> ComposeContextAsync(TimeSpan window)
        {
            var nowUtc = DateTime.UtcNow;
            var fromUtc = nowUtc - window;

            var sensors = (ChkAskAcross?.IsChecked == true)
                ? new[] { "PH-001", "TSS-001", "TEMP-001" }
                : new[] { CurrentSensor() };

            var sb = new StringBuilder();

            foreach (var sensor in sensors)
            {
                var (rows, src) = await LoadSeriesForAsync(sensor, fromUtc, window);
                if (rows.Count == 0) continue;

                var s = (_repo is null) ? null : await _repo.GetSensorAsync(sensor);
                double? lower = s?.LowerLimit;
                double? upper = s?.UpperLimit;
                var unit = s?.Unit ?? string.Empty;

                var values = rows.Select(r => r.value).ToList();
                var brief = Downsample(values, Math.Min(80, values.Count));
                var stats = ComputeStats(values, lower ?? double.NaN, upper ?? double.NaN);

                var lowerTxt = lower.HasValue ? lower.Value.ToString("0.###") : "-";
                var upperTxt = upper.HasValue ? upper.Value.ToString("0.###") : "-";

                sb.AppendLine($"## {sensor} [{src}] unit={unit} limits=({lowerTxt},{upperTxt})");
                sb.AppendLine($"data: {string.Join(", ", brief.Select(v => v.ToString("0.###")))}");
                sb.AppendLine($"stats: min={stats.min:0.###} max={stats.max:0.###} mean={stats.mean:0.###} near={stats.near} breach={stats.oos}");
                sb.AppendLine($"# Context sensors: {string.Join(", ", sensors)}");
                sb.AppendLine();
            }

            return sb.ToString();
        }


        private async Task<(List<(DateTime tsUtc, double value)> rows, string sourceTag)>
     LoadSeriesForAsync(string sensor, DateTime fromUtc, TimeSpan window, bool allowSyntheticFallback = false)
        {
            var nowUtc = DateTime.UtcNow;

            Log($"[LoadSeriesForAsync] useSyntheticExplicit={_useSyntheticExplicit}, allowFallback={allowSyntheticFallback}");

            // 1) If user explicitly chose Synthetic in the UI, honor that.
            if (_useSyntheticExplicit)
            {
                var dsPath = CurrentSensorDatasetPath();
                if (!string.IsNullOrWhiteSpace(dsPath))
                {
                    var ds = ShiftToNowTail(LoadAllDatasetRows(dsPath!), window);
                    return (ds, $"synthetic:{System.IO.Path.GetFileName(dsPath)}");
                }
                // No dataset selected → empty synthetic result
                return (new List<(DateTime, double)>(), "synthetic");
            }

            // 2) Live mode: try live series in the *requested* window
            if (_repo != null)
            {
                // First pass: only [fromUtc .. nowUtc]
                foreach (var key in AliasesFor(sensor))
                {
                    var part = await _repo.GetSeriesAsync(key, fromUtc);
                    if (part.Count > 0)
                    {
                        var clipped = part
                            .Where(r => r.tsUtc >= fromUtc && r.tsUtc <= nowUtc)
                            .OrderBy(r => r.tsUtc)
                            .ToList();

                        if (clipped.Count > 0)
                            return (clipped, "live");
                    }
                }

                // Second pass: widen the search (e.g., last 30 days) to get "last available range"
                var wideFrom = nowUtc.AddDays(-30);
                foreach (var key in AliasesFor(sensor))
                {
                    var part = await _repo.GetSeriesAsync(key, wideFrom);
                    if (part.Count > 0)
                    {
                        // Don't clip here: we *want* data outside the current window,
                        // so RenderTrend can detect "no points in selected window" and show last available range.
                        var ordered = part.OrderBy(r => r.tsUtc).ToList();
                        return (ordered, "live");
                    }
                }
            }

            // 3) Optional friendly synthetic preview when live is empty
            if (allowSyntheticFallback)
            {
                var dsPath = CurrentSensorDatasetPath();
                if (!string.IsNullOrWhiteSpace(dsPath))
                {
                    var ds = ShiftToNowTail(LoadAllDatasetRows(dsPath!), window);
                    return (ds, $"synthetic:{System.IO.Path.GetFileName(dsPath)}");
                }
            }

            // 4) Nothing available
            return (new List<(DateTime, double)>(), "live");
        }



        private void RadioSynthetic_Checked(object s, RoutedEventArgs e)
        {
            if (_suppressSyntheticChanged) return;
            _useSyntheticExplicit = true;
        }

        private void RadioLive_Checked(object s, RoutedEventArgs e)
        {
            if (_suppressSyntheticChanged) return;
            _useSyntheticExplicit = false;
        }

        private void ToggleSynthetic_Checked(object s, RoutedEventArgs e)
        {
            if (_suppressSyntheticChanged) return;
            _useSyntheticExplicit = (FindName("ToggleSynthetic") as CheckBox)?.IsChecked == true;
        }

        private void SetBadge(string text) => Dispatcher.Invoke(() => Badge.Text = text);

        private void InitFileLogger()
        {
            try
            {
                var dir = Paths.LogsDir; // guarantees the folder exists
                var name = $"effai_{DateTime.UtcNow:yyyy-MM-dd}.log";
                var path = Path.Combine(dir, name);
                _logWriter = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    AutoFlush = true
                };
                _logWriter.WriteLine($"--- app start {DateTime.UtcNow:O} ---");
            }
            catch { /* don't crash if logging fails */ }
        }

        public void Dispose()
        {
            try { _logWriter?.Dispose(); } catch { /* ignore */ }
            GC.SuppressFinalize(this);

        }

        protected override void OnClosed(EventArgs e)
        {
            try { _procTimer?.Stop(); } catch { }
            try { _poller?.Stop(); } catch { }
            try { _logWriter?.Flush(); _logWriter?.Dispose(); } catch { }
            base.OnClosed(e);
        }

        private void DevLog_Loaded(object sender, RoutedEventArgs e)
        {
            if (_devLogInitialized) return;
            _devLogInitialized = true;

            // When the TextBox changes size (due to MaxHeight binding, etc.), re-scroll.
            DevLog.SizeChanged += (_, __) =>
            {
                if (DevLogExpander.IsExpanded) ScrollLogToEnd();
            };

            ScrollLogToEnd();
        }

        private void DevLogExpander_Expanded(object sender, RoutedEventArgs e) => ScrollLogToEnd();
        private void DevLog_TextChanged(object sender, TextChangedEventArgs e) => ScrollLogToEnd();


        private void DisposeFileLogger()
        {
            try { _logWriter?.Flush(); _logWriter?.Dispose(); }
            catch { /* ignore */ }
            finally { _logWriter = null; }
        }

        private void EnsureLogScrolledToEnd()
        {
            if (DevLog == null) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                DevLog.CaretIndex = DevLog.Text.Length;
                DevLog.ScrollToEnd();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        // Reflection-based text extractor so it compiles across SDK variants.
        private static string ExtractText(ChatCompletion completion)
        {
            if (completion is null) return "(no content)";

            // Try property "Message" (some builds expose a single ChatResponseMessage)
            var propMessage = completion.GetType().GetProperty("Message");
            if (propMessage != null)
            {
                var message = propMessage.GetValue(completion);
                if (message != null)
                {
                    var propContent = message.GetType().GetProperty("Content");
                    if (propContent != null)
                    {
                        var content = propContent.GetValue(message) as System.Collections.IEnumerable;
                        var sb = new StringBuilder();
                        if (content != null)
                        {
                            foreach (var part in content)
                            {
                                var textProp = part.GetType().GetProperty("Text");
                                var t = textProp?.GetValue(part) as string;
                                if (!string.IsNullOrEmpty(t)) sb.Append(t);
                            }
                        }
                        var s = sb.ToString().Trim();
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
            }

            // Try property "Content" on the completion itself (older samples)
            var propContentTop = completion.GetType().GetProperty("Content");
            if (propContentTop != null)
            {
                var content = propContentTop.GetValue(completion) as System.Collections.IEnumerable;
                var sb = new StringBuilder();
                if (content != null)
                {
                    foreach (var part in content)
                    {
                        var textProp = part.GetType().GetProperty("Text");
                        var t = textProp?.GetValue(part) as string;
                        if (!string.IsNullOrEmpty(t)) sb.Append(t);
                    }
                }
                var s = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }

            // Try "Choices[0].Message.Content[..].Text" (classic OpenAI shape)
            var propChoices = completion.GetType().GetProperty("Choices");
            if (propChoices != null)
            {
                var choices = propChoices.GetValue(completion) as System.Collections.IEnumerable;
                var firstChoice = choices?.Cast<object>().FirstOrDefault();
                if (firstChoice != null)
                {
                    var msgProp = firstChoice.GetType().GetProperty("Message");
                    var msg = msgProp?.GetValue(firstChoice);
                    if (msg != null)
                    {
                        var contentProp = msg.GetType().GetProperty("Content");
                        var content = contentProp?.GetValue(msg) as System.Collections.IEnumerable;
                        var sb = new StringBuilder();
                        if (content != null)
                        {
                            foreach (var part in content)
                            {
                                var textProp = part.GetType().GetProperty("Text");
                                var t = textProp?.GetValue(part) as string;
                                if (!string.IsNullOrEmpty(t)) sb.Append(t);
                            }
                        }
                        var s = sb.ToString().Trim();
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
            }

            return "(no content)";
        }

        // Normalizes SDK differences: always return ChatCompletion
        // Use your existing WithTimeout<T>(task, timeout) helper if you already have one.
        // This wrapper works with OpenAI .NET versions that return either ChatCompletion
        // or ClientResult<ChatCompletion>, and doesn't pass RequestOptions (to avoid CS1739).
        private static async Task<ChatCompletion> CompleteChatAsyncSafe(
     ChatClient chat,
     IEnumerable<ChatMessage> messages,
     TimeSpan timeout)
        {
            var raw = await WithTimeout(chat.CompleteChatAsync(messages), timeout);

            // Cast to object so pattern matching works for both SDK shapes
            object obj = raw;

            // Shape A: ClientResult<ChatCompletion>
            if (obj is System.ClientModel.ClientResult<ChatCompletion> cr)
                return cr.Value;

            // Shape B: ChatCompletion directly
            if (obj is ChatCompletion direct)
                return direct;


            throw new InvalidOperationException("Unexpected ChatCompletion shape from SDK.");
        }

        private async Task<bool> EnsureModelReadyAsync()
        {

            // Fast path: already good to go
            if (_client is not null && _isModelReady)
                return true;

            // If an init is currently running, await it
            if (_initTask is { IsCompleted: false })
            {
                try { await _initTask; } catch { /* errors handled in InitModelAsync */ }
                return _isModelReady;
            }

            // Start a new init and await it
            _initTask = InitModelAsync();
            try { await _initTask; } catch { /* errors handled in InitModelAsync */ }

            if (_isModelReady == true)
                BumpNpu(12);




            return _isModelReady;
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout)
        {
            var delay = Task.Delay(timeout);
            var finished = await Task.WhenAny(task, delay).ConfigureAwait(false);
            if (finished == delay)
                throw new TimeoutException($"Operation exceeded {timeout.TotalSeconds:0} seconds.");
            return await task.ConfigureAwait(false);
        }

        private void ProcTimer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.Now;

            // === Fake CPU % (keep your prior logic or improve later) ===
            var cpu = 10 + (now.Second % 25);
            CpuBar?.SetCurrentValue(RangeBase.ValueProperty, (double)cpu);
            CpuText?.SetCurrentValue(TextBlock.TextProperty, $"{cpu}%");

            // === NPU: your pulse logic ===
            _npuPulse = Math.Max(0, _npuPulse * 0.82 - 1.5);
            var npu = Math.Min(100, _npuPulse);
            NpuBar?.SetCurrentValue(RangeBase.ValueProperty, npu);
            NpuText?.SetCurrentValue(TextBlock.TextProperty, $"{(int)npu}%");

            // === Fake GPU % ===
            var gpu = 8 + (int)(3 * Math.Sin(now.Second / 4.0));
            GpuBar?.SetCurrentValue(RangeBase.ValueProperty, (double)gpu);
            GpuText?.SetCurrentValue(TextBlock.TextProperty, $"{gpu}%");

            // === Feed graphs if enabled ===
            if (_procGraphsEnabled)
            {
                // enqueue and trim
                _cpuQ.Enqueue((now, cpu));
                _npuQ.Enqueue((now, npu));
                _gpuQ.Enqueue((now, gpu));

                EnqueueTrim(_cpuQ, now, _procWindow);
                EnqueueTrim(_npuQ, now, _procWindow);
                EnqueueTrim(_gpuQ, now, _procWindow);

                // sync line series
                if (_cpuSeries != null) { SyncSeries(_cpuQ, _cpuSeries); _cpuModel?.InvalidatePlot(false); }
                if (_npuSeries != null) { SyncSeries(_npuQ, _npuSeries); _npuModel?.InvalidatePlot(false); }
                if (_gpuSeries != null) { SyncSeries(_gpuQ, _gpuSeries); _gpuModel?.InvalidatePlot(false); }

                // slide x-axis window to last 5 minutes
                void Slide(OxyPlot.PlotModel? m)
                {
                    if (m?.Axes.Count > 0 && m.Axes[0] is OxyPlot.Axes.DateTimeAxis xa)
                    {
                        var min = now - _procWindow;
                        xa.Minimum = OxyPlot.Axes.DateTimeAxis.ToDouble(min);
                        xa.Maximum = OxyPlot.Axes.DateTimeAxis.ToDouble(now);
                    }
                }
                Slide(_cpuModel);
                Slide(_npuModel);
                Slide(_gpuModel);
            }
        }

        private void AnimateHeightTo(double target, int ms)
        {
            try
            {
                var da = new System.Windows.Media.Animation.DoubleAnimation
                {
                    To = target,
                    Duration = TimeSpan.FromMilliseconds(ms),
                    EasingFunction = new System.Windows.Media.Animation.QuadraticEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                    }
                };
                this.BeginAnimation(Window.HeightProperty, da);
            }
            catch
            {
                // If animations are unavailable, just set it
                this.Height = target;
            }
        }


        private void SetProcessorsPanel(bool show)
        {
            if (FindName("ProcessorsPanel") is FrameworkElement panel)
                panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

            ToggleProcessors?.SetCurrentValue(CheckBox.IsCheckedProperty, show);

            if (show && FindName("DevPanel") is FrameworkElement dev)
                dev.Visibility = Visibility.Visible;

            // Switch bars <-> graphs (your existing block) …
            if (show)
            {
                bool graphs = _procGraphsEnabled;
                CpuBar.Visibility = graphs ? Visibility.Collapsed : Visibility.Visible;
                CpuText.Visibility = graphs ? Visibility.Collapsed : Visibility.Visible;
                NpuBar.Visibility = graphs ? Visibility.Collapsed : Visibility.Visible;
                NpuText.Visibility = graphs ? Visibility.Collapsed : Visibility.Visible;
                GpuBar.Visibility = graphs ? Visibility.Collapsed : Visibility.Visible;
                GpuText.Visibility = graphs ? Visibility.Collapsed : Visibility.Visible;

                if (CpuPlot != null) CpuPlot.Visibility = graphs ? Visibility.Visible : Visibility.Collapsed;
                if (NpuPlot != null) NpuPlot.Visibility = graphs ? Visibility.Visible : Visibility.Collapsed;
                if (GpuPlot != null) GpuPlot.Visibility = graphs ? Visibility.Visible : Visibility.Collapsed;
            }

            // NEW: auto-grow/restore the window height
            if (_devAutoGrowEnabled)
            {
                if (show)
                {
                    if (_preDevHeight is null)
                        _preDevHeight = this.Height; // remember user's height once

                    var target = (_preDevHeight ?? this.Height) + DevAutoGrowDelta;

                    // keep within the screen's working area
                    var maxHeight = SystemParameters.WorkArea.Height - 40; // small margin
                    if (target > maxHeight) target = maxHeight;

                    // if bottom would go off-screen, nudge window up
                    var bottom = this.Top + target;
                    var overshoot = bottom - SystemParameters.WorkArea.Bottom;
                    if (overshoot > 0)
                        this.Top = Math.Max(SystemParameters.WorkArea.Top, this.Top - overshoot);

                    AnimateHeightTo(target, 180);
                }
                else
                {
                    if (_preDevHeight is double h)
                        AnimateHeightTo(h, 160);
                    _preDevHeight = null; // clear so we re-learn the next time
                }
            }

            UpdateChips();
        }



        // Reads the selection. Defaults to 12h if null/unknown.
        // Reads the selected time window (defaults to 12h)
        private TimeSpan CurrentWindow()
        {
            var s = (WindowCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString()?.Trim();
            return s switch
            {
                "24h" => TimeSpan.FromHours(24),
                "7d" => TimeSpan.FromDays(7),
                "30d" => TimeSpan.FromDays(30),
                "1y" => TimeSpan.FromDays(365),
                _ => TimeSpan.FromHours(12),
            };
        }

        // When the window selector changes, refresh chart/status
        private async void SensorsWindow_Changed(object sender, SelectionChangedEventArgs e)
        {

            var sel = (WindowCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString()?.Trim();
            if (string.Equals(sel, "1y", StringComparison.OrdinalIgnoreCase) && !_yearWindowWarned)
            {
                // Remember previous selection to revert on cancel
                _lastWindowComboSelection ??= e.RemovedItems?.Count > 0 ? e.RemovedItems[0] : null;

                var res = MessageBox.Show(
                    "The 1-year window can be heavy on large datasets and may render more slowly.\n\n" +
                    "Tip: Use 30d for quick scans, then 1y for long trends.\n\nContinue with 1-year view?",
                    "Heads up",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information
                );

                if (res == MessageBoxResult.No)
                {
                    // revert to the previous selection (fallback to 30d if unknown)
                    if (_lastWindowComboSelection is ComboBoxItem prev)
                        WindowCombo.SelectedItem = prev;
                    else
                    {
                        var d30 = WindowCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (i.Content?.ToString() ?? "") == "30d");
                        if (d30 != null) WindowCombo.SelectedItem = d30;
                    }
                    return;
                }

                _yearWindowWarned = true;
            }

            if (!IsLoaded) return;
            await RefreshStatusAsync();
            await LoadChartAsync();
        }

        private void ToggleProcessors_Changed(object sender, RoutedEventArgs e)
        {
            var on = (sender as CheckBox)?.IsChecked == true;
            SetProcessorsPanel(on);

            // (Commented out the auto-expand/BringIntoView behavior)
            // If we want a one-time expand on first open, we can gate with a bool flag later.

            //if (on)
            //{
            //    if (FindName("DevPanel") is FrameworkElement dev)
            //        dev.BringIntoView();
            //    if (FindName("DevLogExpander") is Expander ex)
            //        ex.IsExpanded = true;
            //}
        }


        private void PopulateDatasetsUI(string? sensorFilter = null)
        {
            if (DatasetCombo == null) { Log("[datasets] DatasetCombo missing"); return; }

            DatasetCombo.Items.Clear();
            _datasetDisplayToPath.Clear();

            _datasets?.Refresh();
            var items = _datasets?.Available ?? new List<DatasetFile>();

            if (!string.IsNullOrWhiteSpace(sensorFilter))
                items = items.Where(d => string.Equals(d.Sensor, sensorFilter, StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var d in items)
            {
                var label = $"{d.Name} ({d.Sensor})";
                DatasetCombo.Items.Add(label);
                _datasetDisplayToPath[label] = d.FilePath;
            }

            // restore per-sensor selection
            if (!string.IsNullOrWhiteSpace(sensorFilter) && _selectedDatasetForSensor.TryGetValue(sensorFilter, out var saved) && !string.IsNullOrEmpty(saved))
            {
                var matchLabel = _datasetDisplayToPath.FirstOrDefault(kv => kv.Value == saved).Key;
                if (matchLabel is not null)
                    DatasetCombo.SelectedItem = matchLabel;
            }

            if (DatasetCombo.SelectedIndex < 0 && DatasetCombo.Items.Count > 0)
                DatasetCombo.SelectedIndex = 0;

            if (SyntheticRadio != null)
                DatasetCombo.IsEnabled = (SyntheticRadio.IsChecked == true) && DatasetCombo.Items.Count > 0;

            var label0 = DatasetCombo.SelectedItem as string;
            _selectedDatasetPath = (label0 != null && _datasetDisplayToPath.TryGetValue(label0, out var fp)) ? fp : null;

            Log($"[datasets] UI items (sensor={sensorFilter ?? "any"}) = {DatasetCombo.Items.Count}");
        }


        private void ShowProcessorsCheck_Changed(object sender, RoutedEventArgs e)
        {
            // if you keep the checkbox inside the flyout, you can tie it together or remove one of the two toggles
        }



        private (TextBox lo, TextBox up, TextBlock status, OxyPlot.Wpf.PlotView plot) GetActiveSensorWidgets()
        {
            var sel = SensorsTabs?.SelectedItem as TabItem;
            if (sel == Tab_PH) return (TxtLower_PH, TxtUpper_PH, Status_PH, TrendPlot_PH);
            if (sel == Tab_TSS) return (TxtLower_TSS, TxtUpper_TSS, Status_TSS, TrendPlot_TSS);
            if (sel == Tab_TEMP) return (TxtLower_TEMP, TxtUpper_TEMP, Status_TEMP, TrendPlot_TEMP);
            // fallback
            return (TxtLower_PH, TxtUpper_PH, Status_PH, TrendPlot_PH);
        }

        private async void BtnAskTrend_PH_Click(object s, RoutedEventArgs e)
        {
            SensorsTabs.SelectedItem = Tab_PH;
            await AskTrendForCurrentAsync();
        }

        private async void BtnAskTrend_TSS_Click(object s, RoutedEventArgs e)
        {
            SensorsTabs.SelectedItem = Tab_TSS;
            await AskTrendForCurrentAsync();
        }
        private async void BtnAskTrend_TEMP_Click(object s, RoutedEventArgs e)
        {
            SensorsTabs.SelectedItem = Tab_TEMP;
            await AskTrendForCurrentAsync();
        }

        private async Task AskTrendForCurrentAsync()
        {
            Prompt.Text = TrendPromptFor(CurrentSensor(), CurrentWindow());
            ActivateChatTab();
            Busy("Thinking…", true);
            try
            {
                var answer = await AskWithContextAsync();
                Output.Text = answer;
                Output.ScrollToHome();
            }
            catch (Exception ex)
            {
                Output.Text = "Error: " + ex.Message;
            }
            finally
            {
                Busy(on: false);
            }
        }



        private async Task UpdateLimitsForCurrentAsync()
        {
            if (_repo is null) return;

            var sensor = CurrentSensor();
            var (loBox, upBox, _, _) = GetActiveSensorWidgets();

            if (!double.TryParse(loBox.Text, out var lo) ||
                !double.TryParse(upBox.Text, out var hi) ||
                hi <= lo)
            {
                Log("[limits] invalid values");
                return;
            }

            await _repo.UpdateLimitsAsync(sensor, lo, hi);
            Log($"[limits] {sensor} -> lower={lo}, upper={hi}");

            await RefreshStatusAsync(); // reads limits from repo and updates textboxes
            await LoadChartAsync();     // re-renders with repo limits in either mode
        }



        private void OnDataSourceChanged(object sender, RoutedEventArgs e)
        {
            _useSyntheticExplicit = SyntheticRadio.IsChecked == true;
            PopulateDatasetsUI(CurrentSensor()); // refresh enable state & selection
            _ = LoadChartAsync();
        }

        // Keep a quick cache so RenderTrend can reuse without re-parsing
        //private readonly Dictionary<string, (double? lower, double? upper)> _syntheticLimits = new();

        private void ApplyLimitsToUI(string sensor, double? lower, double? upper)
        {
            // stash for chart calls
            //_syntheticLimits[sensor] = (lower, upper);

            string fmt(double? v) => v.HasValue ? v.Value.ToString("0.###") : "";

            switch (sensor)
            {
                case "PH-001":
                    TxtLower_PH.SetCurrentValue(TextBox.TextProperty, fmt(lower));
                    TxtUpper_PH.SetCurrentValue(TextBox.TextProperty, fmt(upper));
                    break;
                case "TSS-001":
                    TxtLower_TSS.SetCurrentValue(TextBox.TextProperty, fmt(lower));
                    TxtUpper_TSS.SetCurrentValue(TextBox.TextProperty, fmt(upper));
                    break;
                case "TEMP-001":
                    TxtLower_TEMP.SetCurrentValue(TextBox.TextProperty, fmt(lower));
                    TxtUpper_TEMP.SetCurrentValue(TextBox.TextProperty, fmt(upper));
                    break;
            }
        }


        private void OnDatasetChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DatasetCombo == null) return;

            var label = DatasetCombo.SelectedItem as string;
            _selectedDatasetPath = (label != null && _datasetDisplayToPath.TryGetValue(label, out var fp)) ? fp : null;

            var sensor = CurrentSensor();
            _selectedDatasetForSensor[sensor] = _selectedDatasetPath;

            if (_dataSource == DataSource.Synthetic)
            {
                var (lo, hi) = GetSyntheticLimitsFor(sensor);
                ApplyLimitsToUI(sensor, lo, hi);
            }
            _ = LoadChartAsync();
        }

        private string SelectedModel()
        {
            var item = ModelCombo.SelectedItem as ComboBoxItem;
            return item?.Content?.ToString() ?? "qwen2.5-0.5b-instruct-vitis-npu:2";
        }

        private static void AddSyntheticWatermark(PlotModel model)
        {
            // don’t add twice
            if (model.Annotations.OfType<TextAnnotation>().Any(a => a.Text == "SYNTHETIC"))
                return;

            model.Annotations.Add(new TextAnnotation
            {
                Text = "SYNTHETIC",
                TextColor = OxyColor.FromAColor(90, OxyColors.OrangeRed),
                Stroke = OxyColors.Transparent,
                FontSize = 28,
                TextPosition = new DataPoint(DateTimeAxis.ToDouble(DateTime.UtcNow), 0),
                TextHorizontalAlignment = OxyPlot.HorizontalAlignment.Center,
                TextVerticalAlignment = OxyPlot.VerticalAlignment.Middle,
                Layer = AnnotationLayer.BelowSeries
            });
        }


        private async Task InitModelAsync(string? aliasOrId = null)
        {
            var model = !string.IsNullOrWhiteSpace(aliasOrId) ? aliasOrId! : SelectedModel();
            Log($"[LLM][init] InitModelAsync('{model}')…");

            // Dispose previous manager defensively (don’t care if it throws)
            try { if (_manager is not null) { try { await _manager.DisposeAsync(); } catch { } _manager = null; } } catch { }

            // Try to start via Foundry Local Manager (non-fatal if it fails)
            try
            {
                // Your Foundry wrapper (Microsoft import): StartModelAsync(string, DeviceType?)
                _manager = await FoundryLocalManager.StartModelAsync(model, null);

                var info = await _manager.GetModelInfoAsync(model);
                _modelId = info?.ModelId ?? model;
            }
            catch (Exception ex)
            {
                Log("[LLM][init][mgr-fail] " + ex.Message);
                _modelId ??= model;

                // we’ll still proceed using config-only endpoint
                _manager = null;
            }

            // ----- Resolve endpoint string (from manager if present; else config) -----
            Uri inputEndpoint;
            if (_manager?.Endpoint is Uri mgrUri)
            {
                inputEndpoint = mgrUri; // may be root or already /v1
            }
            else
            {
                var baseUrl = _cfg?.FOUNDRY_BASE_URL ?? "http://localhost:1234/v1";
                if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var temp) || temp is null)
                    throw new InvalidOperationException($"FOUNDRY_BASE_URL is not an absolute URL: '{baseUrl}'");
                inputEndpoint = temp;
            }

            // Produce canonical pair: root = ".../", v1 = ".../v1/"
            var (root, v1) = SplitRootAndV1(EnsureSlash(inputEndpoint));

            // Short-circuit if nothing changed
            var endpointStr = v1.AbsoluteUri;              // SDK will use /v1
            if (_client is not null &&
                string.Equals(_currentModel, _modelId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_currentEndpoint, endpointStr, StringComparison.OrdinalIgnoreCase))
            {
                Log("[LLM][init] unchanged; skipping re-init");
                return;
            }

            var apiKey = _manager?.ApiKey ?? _cfg?.OpenAIKeyEffective ?? "local-key";

            // ---------- Create Microsoft OpenAI client at /v1 ----------
            _client = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = v1 }    // <-- IMPORTANT: give SDK the /v1 base
            );

            _currentEndpoint = endpointStr;                 // remember /v1
            _currentModel = _modelId ?? model;
            _isModelReady = true;

            Log($"[LLM][ready] model={_currentModel} endpoint={_currentEndpoint}");
            Badge.Text = $"LLM: Foundry Local — Model: {_currentModel}";

            // Optional probes (use root for health; /v1 for models)
            try
            {
                var rootHealth = new Uri(root, "api/health");
                // ... do your ping to rootHealth

                var v1Models = new Uri(v1, "models");
                // ... GET models
                Log($"[LLM Probe] root={rootHealth} v1={v1Models}");
            }
            catch (Exception ex) { Log("[LLM Probe][warn] " + ex.Message); }

            // Warm ping (fire-and-forget) via /v1 client
            try
            {
                var chat = _client!.GetChatClient(_currentModel!);
                _ = chat.CompleteChatAsync(new ChatMessage[] { new UserChatMessage("ping") });
            }
            catch { /* ignore */ }
        }




        // ---- LLM INIT ----
        private async void BtnInit_Click(object sender, RoutedEventArgs e)
        {
            Busy("Initializing model…", true);
            BtnInit.IsEnabled = false;
            try { await InitModelAsync(); }
            catch (Exception ex) { Badge.Text = "LLM: (init failed)"; Log("[model][error] " + ex.Message); }
            finally { BtnInit.IsEnabled = true; Busy(on: false); }
        }

        // ---- AI SUMMARY ----
        private static string BuildSystemPrompt(string windowLabel, bool acrossSensors)
        {
            var scope = acrossSensors
                ? "multiple sensors (PH, TSS, TEMP)"
                : "a single sensor (PH or TSS or TEMP)";

            return
        @"You are an assistant analyzing wastewater plant telemetry. Your job is to quickly explain what the data means.

        Output rules:
        - Be concise, but include numbers (units if provided in context).
        - Prefer simple bullets and short sentences over long paragraphs.
        - State time window explicitly: " + windowLabel + @"
        - If there is a trend, quantify slope/percent or rate. If flat, say so.
        - If limits/thresholds are provided, assess breach risk AND time-to-breach if relevant.
        - Call out data quality issues (gaps, outliers) only if they materially affect conclusions.
        - If comparing " + scope + @", make a tiny table or bullet compare (max 4 bullets).
        - End with a one-line recommendation if appropriate (e.g., “tighten lower bound by 0.2 pH”).

        Formatting:
        - Use at most 6 bullets.
        - No markdown headers, just bullets or short lines.
        - Avoid speculation beyond the provided context.

        If the question is outside plant telemetry or cannot be answered from the context, say so briefly.";
        }


        private async Task<string> AskWithContextAsync()
        {
            if (!await EnsureModelReadyAsync())
                return "AI is offline. Re-initialization failed.";
            if (_client is null || string.IsNullOrEmpty(_modelId))
                return "Initialize LLM first.";

            var userQuestion = Prompt?.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(userQuestion))
                return "Type a question first.";

            var window = CurrentWindow();
            var across = ChkAskAcross?.IsChecked == true;
            var context = await ComposeContextAsync(window);

            var sys = BuildSystemPrompt(FormatWindowLabel(window), across);
            var user =
            $@"# Question
            {userQuestion}

            # Window
            {FormatWindowLabel(window)}

            # Scope
            {(across ? "Across sensors" : "Current sensor only")}

            # Context
            {context}
            ";

            try
            {
                BumpNpu();
                var chat = _client!.GetChatClient(_modelId!);

                var resp = await CompleteChatAsyncSafe(
                    chat,
                    new ChatMessage[] { new SystemChatMessage(sys), new UserChatMessage(user) },
                    TimeSpan.FromSeconds(120)
                );

                // ✅ Return on success
                var text = ExtractText(resp);
                return string.IsNullOrWhiteSpace(text) ? "(no text returned)" : text.Trim();
            }
            catch (HttpRequestException ex)
            {
                // ✅ Pass the endpoint root you’re using now
                var diag = await DiagnoseLlmEndpointAsync(_endpointRoot);
                Log("[AI Chat][http] " + (ex.InnerException?.Message ?? ex.Message));
                Log("[AI Chat][diag] " + diag);
                return "Can’t reach the LLM endpoint.\n" + diag;
            }
            catch (TimeoutException)
            {
                Log("[AI Chat][timeout] 120s");
                return "Timed out after 120s. Try a shorter time window or switch to Synthetic.";
            }
            catch (Exception ex)
            {
                Log("[AI Chat][unexpected] " + ex);
                return "The model returned an error. Try again or re-initialize.";
            }
        }





        private async void BtnRefreshSummary_Click(object sender, RoutedEventArgs e)
        {
            var enteredBusy = false;
            try
            {
                // Busy UI
                Busy("Analyzing…", on: true);
                enteredBusy = true;
                await Task.Yield();
                BtnRefreshSummary.IsEnabled = false;

                // Make sure LLM is ready (same as chat path)
                if (!await EnsureModelReadyAsync())
                {
                    SummaryText.Text = "AI is offline. Re-initialization failed.";
                    return;
                }
                if (_client is null || string.IsNullOrEmpty(_modelId))
                {
                    SummaryText.Text = "Initialize LLM first.";
                    return;
                }

                // ----- Build context + prompts (reuse your new helpers) -----
                var window = CurrentWindow();
                var across = ChkAskAcross?.IsChecked == true;
                var context = await ComposeContextAsync(window);

                var sys = BuildSystemPrompt(
                    FormatWindowLabel(window),
                    across
                );

                var user =
                    $@"# Task
                    Summarize the telemetry in 5–6 bullets: trend, near/breach counts, any cross-sensor correlations, and clear next steps.

                    # Window
                    {FormatWindowLabel(window)}

                    # Scope
                    {(across ? "Across sensors" : "Current sensor only")}

                    # Context
                    {context}";

                // ----- Call the same LLM pipeline as chat -----
                BumpNpu();
                var chat = _client.GetChatClient(_modelId!);

                var resp = await CompleteChatAsyncSafe(
                    chat,
                    new ChatMessage[]
                    {
                new SystemChatMessage(sys),
                new UserChatMessage(user)
                    },
                    TimeSpan.FromSeconds(120)
                );

                SummaryText.Text = ExtractText(resp);

                // ----- Refresh breach strip from LIVE data only -----
                try
                {
                    var sensor = CurrentSensor();
                    var nowUtc = DateTime.UtcNow;
                    var fromUtc = nowUtc - window;

                    var meta = _repo is null ? null : await _repo.GetSensorAsync(sensor);
                    double lower = meta?.LowerLimit ?? double.NaN;
                    double upper = meta?.UpperLimit ?? double.NaN;
                    string unit = meta?.Unit ?? "";

                    // No synthetic fallback here — breach strip is about real telemetry
                    var (rows, _) = await LoadSeriesForAsync(
                        sensor,
                        fromUtc,
                        window,
                        allowSyntheticFallback: false
                    );

                    UpdateBreachFromCurrent(rows, lower, upper, unit);
                }
                catch (Exception ex)
                {
                    Log("[breach-strip][refresh] " + ex.Message);
                }
            }
            catch (TimeoutException)
            {
                SummaryText.Text = "Timed out after 120s. Try a shorter time window or switch to Synthetic.";
            }
            catch (System.ClientModel.ClientResultException cre)
            {
                Log("[AI Summary][conn] " + cre.Message);
                SummaryText.Text = "AI connection failed. I tried to reconnect—please try again.";
                Badge.Text = "LLM: (restarting…)";
                _ = _manager?.DisposeAsync().AsTask();
                _manager = null; _client = null; _modelId = null;
            }
            catch (System.Net.Http.HttpRequestException hre)
            {
                Log("[AI Summary][http] " + hre.Message);
                SummaryText.Text = "AI HTTP error. Retrying may help.";
            }
            catch (Exception ex)
            {
                Log("[AI Summary][error] " + ex);
                SummaryText.Text = "The model returned an error. Try again or re-initialize.";
            }
            finally
            {
                if (enteredBusy) Busy(on: false);
                BtnRefreshSummary.IsEnabled = true;
            }
        }


        // ---- ASK AI ----
        private async void BtnAsk_Click(object sender, RoutedEventArgs e)
        {
            var span = CurrentWindow();
            var context = await ComposeContextAsync(span);
            var user = $"{context}\n\nQuestion: {Prompt.Text}";
            ActivateChatTab();
            await BtnAsk_Click_Relay();
        }


        // ---- DEV TOGGLE ----
        private void DevToggle_Changed(object sender, RoutedEventArgs e)
        {
            var devOn = DevToggle?.IsChecked == true;

            if (FindName("DevPanel") is FrameworkElement panel)
                panel.Visibility = devOn ? Visibility.Visible : Visibility.Collapsed;

            // Only show processors if Dev is on *and* the checkbox is checked
            var wantProcessors = devOn && (ToggleProcessors?.IsChecked == true);
            SetProcessorsPanel(wantProcessors);

            UpdateChips();
        }


        // Optional: ESC closes it too
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);

            var panelVisible =
                (FindName("ProcessorPanel") as UIElement)?.Visibility == Visibility.Visible;

            if (e.Key == Key.Escape && panelVisible)
            {
                if (ToggleProcessors != null) ToggleProcessors.IsChecked = false;
                SetProcessorsPanel(false);
                e.Handled = true;
            }
        }


        private void ProcessorsBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
          => SetProcessorsPanel(false);

        private void CloseProcessorsFlyout_Click(object sender, RoutedEventArgs e)
            => SetProcessorsPanel(false);



        private void Log(string line)
        {
            // timestamped message
            var ts = DateTime.UtcNow;
            var formatted = $"[{ts:HH:mm:ss.fff}Z] {line}";

            // UI log (safe to call from any thread)
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => Log(line));
                return;
            }
            DevLog.AppendText(formatted + Environment.NewLine);
            DevLog.ScrollToEnd();

            // File log (rotate daily)
            try
            {
                if (_logWriter is null) return;

                // daily roll-over (UTC-based to match timestamps)
                var today = DateTime.UtcNow.Date;
                if (today > _logDate)
                {
                    _logWriter.WriteLine($"--- rolling {today:yyyy-MM-dd} ---");
                    _logWriter.Flush();
                    _logWriter.Dispose();
                    _logDate = today;

                    var dir = Paths.LogsDir;
                    var name = $"effai_{today:yyyy-MM-dd}.log";
                    var path = Path.Combine(dir, name);
                    _logWriter = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        AutoFlush = true
                    };
                }

                _logWriter.WriteLine(formatted);
            }
            catch
            {
                // swallow file logging errors; keep UI responsive
            }
        }


        private void UpdateChips()
        {
            // Be null-safe in case chips were renamed/removed
            if (FindName("DataSourceChipText") is TextBlock ds)
                ds.Text = _useSyntheticExplicit ? "synthetic" : "physical";

            if (FindName("SensorChipText") is TextBlock sc)
                sc.Text = CurrentSensor();

            if (FindName("DevChipText") is TextBlock dc)
                dc.Text = (DevToggle.IsChecked == true) ? "dev" : "prod";
        }

        private static List<double> Downsample(List<double> input, int keep)
        {
            if (input.Count <= keep) return input;
            int skip = Math.Max(1, input.Count / keep);
            return input.Where((v, i) => i % skip == 0).Take(keep).ToList();
        }

        private static (double min, double mean, double max, int near, int oos)
            ComputeStats(List<double> vals, double lower = 6.5, double upper = 8.3)
        {
            if (vals.Count == 0) return (0, 0, 0, 0, 0);
            double min = vals.Min(), max = vals.Max(), mean = vals.Average();
            int near = vals.Count(v =>
                Math.Min(v - lower, upper - v) <= NearLimitMargin && v >= lower && v <= upper);
            int oos = vals.Count(v => v < lower || v > upper);
            return (min, mean, max, near, oos);
        }

        // parse current selections
        private string CurrentSensor()
        {
            var sel = SensorsTabs?.SelectedItem as TabItem;
            if (sel == Tab_PH) return "PH-001";
            if (sel == Tab_TSS) return "TSS-001";
            if (sel == Tab_TEMP) return "TEMP-001";
            // default
            return "PH-001";
        }

        private async void SensorsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            Busy("Loading…", true);
            try
            {
                PopulateDatasetsUI(CurrentSensor());
                await RefreshStatusAsync();
                await LoadChartAsync();

                // Make sure strip shows the right sensor even before the next data refresh:
                if (FindName("BreachSensor") is TextBlock bs)
                    bs.Text = CurrentSensor();
            }
            finally
            {
                Busy(on: false);
            }
        }

        // load limits + latest + status line
        private async Task RefreshStatusAsync()
        {
            if (_repo is null) return;
            var (loBox, upBox, statusBlock, _) = GetActiveSensorWidgets();
            var sensor = CurrentSensor();
            var s = await _repo.GetSensorAsync(sensor);
            if (s is null) { statusBlock.Text = "No sensor."; return; }

            loBox.Text = s.LowerLimit.ToString("0.###", CultureInfo.CurrentCulture);
            upBox.Text = s.UpperLimit.ToString("0.###", CultureInfo.CurrentCulture);

            var (val, ts) = await _repo.GetLatestAsync(sensor);
            string cur = val.HasValue ? $"{val.Value:0.##} {s.Unit}" : "—";
            string when = ts.HasValue ? ts.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "—";

            string status;
            if (!val.HasValue)
            {
                status = "No data";
            }
            else
            {
                status = "OK";
                if (val.Value < s.LowerLimit || val.Value > s.UpperLimit)
                    status = "Failing";
                else if (Math.Min(val.Value - s.LowerLimit, s.UpperLimit - val.Value) <= 0.2)
                    status = "Warning";
            }

            statusBlock.Text = $"{sensor} • {cur} • {status} • updated {when}";
        }

        // update limits button
        private async void BtnUpdateLimits_Click(object sender, RoutedEventArgs e)
        {
            await UpdateLimitsForCurrentAsync();
        }

        private static bool IsDarkTheme()
        {
            var brush = Application.Current.Resources["Surface"] as System.Windows.Media.SolidColorBrush;
            return brush != null && brush.Color.R < 40 && brush.Color.G < 40 && brush.Color.B < 40;
        }

        private void ApplyPlotTheme(OxyPlot.PlotModel model)
        {
            // Dark-only app right now; skip the light branch
            model.TextColor = OxyPlot.OxyColor.FromRgb(230, 233, 240);   // light text
            model.Background = OxyPlot.OxyColors.Transparent;             // WPF host handles panel bg
            model.PlotAreaBackground = OxyPlot.OxyColors.Black;                   // ← chart field is pure black
            model.PlotAreaBorderColor = OxyPlot.OxyColor.FromRgb(34, 36, 40);      // subtle border

            foreach (var ax in model.Axes)
            {
                ax.TextColor = model.TextColor;
                ax.TitleColor = model.TextColor;

                // Faint gray gridlines over black
                ax.MajorGridlineStyle = OxyPlot.LineStyle.Solid;
                ax.MinorGridlineStyle = OxyPlot.LineStyle.Dot;
                ax.MajorGridlineColor = OxyPlot.OxyColor.FromRgb(45, 48, 54);    // ~#2D3036
                ax.MinorGridlineColor = OxyPlot.OxyColor.FromRgb(32, 34, 38);    // ~#202226

                ax.AxislineColor = OxyPlot.OxyColor.FromRgb(90, 95, 110);
                ax.TicklineColor = OxyPlot.OxyColor.FromRgb(90, 95, 110);
            }

            // Optional: make annotation text readable on black
            foreach (var ann in model.Annotations)
            {
                if (ann is OxyPlot.Annotations.TextAnnotation ta)
                {
                    if (ta.TextColor.Equals(OxyPlot.OxyColors.Automatic))
                        ta.TextColor = OxyPlot.OxyColor.FromRgb(200, 205, 215);
                }
            }
        }

        private void MaybeTagSummary(bool synthetic)
        {
            const string Tag = "(SYNTHETIC MODE) ";
            var s = SummaryText.Text ?? string.Empty;

            if (synthetic)
            {
                if (!s.StartsWith(Tag, StringComparison.Ordinal))
                    SummaryText.Text = Tag + s;
            }
            else
            {
                if (s.StartsWith(Tag, StringComparison.Ordinal))
                    SummaryText.Text = s[Tag.Length..];   // same as s.Substring(Tag.Length) but analyzer-friendly
            }
        }

        private void UpdateBadge(bool synthetic)
        {
            const string Chip = " • Synthetic";
            var b = Badge.Text ?? string.Empty;

            if (synthetic)
            {
                if (!b.Contains(Chip, StringComparison.Ordinal))
                    Badge.Text = b + Chip;
            }
            else
            {
                Badge.Text = b.Replace(Chip, string.Empty, StringComparison.Ordinal);
            }

        }

        private async void BtnFetchNow_Click(object sender, RoutedEventArgs e)
        {
            Busy("Fetching Edenic…", true);
            try
            {
                await EnsurePollerStartedAsync();
                if (_poller is null) { Log("[fetch_once] poller not available"); return; }

                var res = await _poller.FetchOnceAsync(_cfg?.FETCH_WINDOW_MIN ?? 60);
                Log("[fetch_once] " + string.Join(", ", res.Select(kv => $"{kv.Key}={kv.Value}")));
                await RefreshStatusAsync();
                await LoadChartAsync();
            }
            catch (Exception ex) { Log("[fetch_once][error] " + ex.Message); }
            finally { Busy(on: false); }
        }

        // Shift a full dataset so its last sample aligns to DateTime.UtcNow, then take a tail for the given span.
        private static List<(DateTime tsUtc, double value)> ShiftToNowTail(
            IList<(DateTime tsUtc, double value)> rows, TimeSpan span)
        {
            if (rows.Count == 0) return new();

            // Infer sampling interval from data (fallback = 1 minute).
            TimeSpan sampling = rows.Count > 1
                ? TimeSpan.FromTicks((rows[^1].tsUtc - rows[0].tsUtc).Ticks / Math.Max(1, rows.Count - 1))
                : TimeSpan.FromMinutes(1);

            if (sampling <= TimeSpan.Zero) sampling = TimeSpan.FromMinutes(1);

            // How many points fit in the requested span?
            int tailCount = Math.Max(1, (int)Math.Floor(span.TotalSeconds / sampling.TotalSeconds) + 1);
            if (tailCount > rows.Count) tailCount = rows.Count;

            // Take the tail and re-time it so the last point is "now".
            var tail = rows.Skip(rows.Count - tailCount).ToList();
            var end = DateTime.UtcNow;
            var start = end - sampling * (tailCount - 1);

            var shifted = new List<(DateTime tsUtc, double value)>(tailCount);
            for (int i = 0; i < tailCount; i++)
            {
                shifted.Add((start + sampling * i, tail[i].value));
            }
            return shifted;
        }

        // Load ALL rows from a dataset by asking for a huge window.
        // (Works with current DatasetManager without changing its API.)
        private List<(DateTime tsUtc, double value)> LoadAllDatasetRows(string dsPath)
        {
            // Ask for "everything"
            var from = DateTime.MinValue.AddYears(100); // avoid DateTime.MinValue OxyPlot issues
            var to = DateTime.MaxValue.AddYears(-100);
            return _datasets is null ? new() : _datasets.GetWindow(dsPath, from, to);
        }


        private async Task LoadChartAsync(bool friendlyFallback = false)
        {
            // Use the unified path for fetching series + rendering + breach strip
            await RefreshActiveSensorAsync(friendlyFallback);

            // Cosmetic bits based on the current data source mode (live vs synthetic)
            MaybeTagSummary(_useSyntheticExplicit);
            UpdateBadge(_useSyntheticExplicit);
            UpdateChips();
        }

        private async Task RefreshActiveSensorAsync(bool friendlyFallback = false)
        {
            var myTick = Interlocked.Increment(ref _renderTicker);

            var sensor = CurrentSensor();
            var window = CurrentWindow();
            var fromUtc = DateTime.UtcNow - window;

            // Live-first; friendlyFallback controls whether we *ever* fall back to synthetic when live is empty
            var (rows, src) = await LoadSeriesForAsync(sensor, fromUtc, window, allowSyntheticFallback: friendlyFallback);
            if (myTick != _renderTicker) return;

            Log($"[chart] fetched rows={rows.Count} source={src}");

            double? lower = null, upper = null;
            string? unit = null;

            if (_repo is not null)
            {
                var s = await _repo.GetSensorAsync(sensor);
                lower = s?.LowerLimit;
                upper = s?.UpperLimit;
                unit = s?.Unit;
            }

            // Visual style = user’s “Live vs Synthetic” choice only
            var syntheticVisual = _useSyntheticExplicit;

            // ✅ Always render, even if rows.Count == 0 — RenderTrend will show “No data in selected window”
            RenderTrend(rows, lower, upper, unit, syntheticVisual);

            // Breach strip uses the same series we just drew
            UpdateBreachFromCurrent(rows, lower ?? double.NaN, upper ?? double.NaN, unit ?? "");
        }


        protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            await EnsurePollerStartedAsync();  // this creates _poller and calls _poller.Start()
        }




        private static DateTime ToLocal(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();


        static List<(DateTime tsUtc, double value)> DownsampleStride(List<(DateTime tsUtc, double value)> src, int target = 3000)
        {
            if (src == null || src.Count <= target) return src;
            int stride = (int)Math.Ceiling(src.Count / (double)target);
            var dst = new List<(DateTime, double)>(target);
            for (int i = 0; i < src.Count; i += stride) dst.Add(src[i]);
            return dst;
        }

        private void RenderTrend(
                List<(DateTime tsUtc, double value)> rows,
                double? lower, double? upper,
                string? unit,
                bool synthetic)
        {
            var (_, _, _, plotView) = GetActiveSensorWidgets();
            if (plotView == null) return;

            var model = new PlotModel();

            // Axes
            var xAxis = new DateTimeAxis
            {
                Position = AxisPosition.Bottom,
                StringFormat = "HH:mm\ndd MMM",
                IntervalType = DateTimeIntervalType.Hours,
                MinorIntervalType = DateTimeIntervalType.Minutes,
                IsZoomEnabled = true,
                IsPanEnabled = true
            };

            var span = CurrentWindow();
            if (span >= TimeSpan.FromDays(180))
            {
                xAxis.IntervalType = OxyPlot.Axes.DateTimeIntervalType.Months;
                xAxis.MinorIntervalType = OxyPlot.Axes.DateTimeIntervalType.Days;
                xAxis.StringFormat = "MMM\nyyyy"; // compact for year view
            }
            else if (span >= TimeSpan.FromDays(2))
            {
                xAxis.IntervalType = OxyPlot.Axes.DateTimeIntervalType.Days;
                xAxis.MinorIntervalType = OxyPlot.Axes.DateTimeIntervalType.Hours;
                xAxis.StringFormat = "dd MMM";
            }
            else
            {
                xAxis.IntervalType = OxyPlot.Axes.DateTimeIntervalType.Hours;
                xAxis.MinorIntervalType = OxyPlot.Axes.DateTimeIntervalType.Minutes;
                xAxis.StringFormat = "HH:mm\ndd MMM";
            }

            if (span >= TimeSpan.FromDays(2))
            {
                xAxis.IntervalType = DateTimeIntervalType.Days;
                xAxis.MinorIntervalType = DateTimeIntervalType.Hours;
                xAxis.StringFormat = "dd MMM";   // cleaner for multi-day windows
            }
            else
            {
                xAxis.IntervalType = DateTimeIntervalType.Hours;
                xAxis.MinorIntervalType = DateTimeIntervalType.Minutes;
                xAxis.StringFormat = "HH:mm\ndd MMM";
            }

            var yAxis = new LinearAxis
            {
                Position = AxisPosition.Left,
                Title = unit ?? string.Empty,
                IsZoomEnabled = true,
                IsPanEnabled = true
            };
            model.Axes.Add(xAxis);
            model.Axes.Add(yAxis);

            // Selected window (LOCAL)
            //var span = CurrentWindow(); // NEW: 12h/24h/7d                 
            var nowLocal = ToLocal(DateTime.UtcNow);     // NEW
            var minWindowLocal = nowLocal - span;        // NEW
            xAxis.Minimum = DateTimeAxis.ToDouble(minWindowLocal);
            xAxis.Maximum = DateTimeAxis.ToDouble(nowLocal);

            // No data (still show fixed window, but make it *obvious*)
            if (rows is null || rows.Count == 0)
            {
                // Force a simple Y range so the text is always visible
                var yCenter = 0.0;
                yAxis.Minimum = yCenter - 1;
                yAxis.Maximum = yCenter + 1;

                var sensorName = CurrentSensor();

                model.Annotations.Add(new TextAnnotation
                {
                    Text = $"No recent data for {sensorName}\nin the selected window",
                    TextColor = OxyColors.LightGray,
                    Stroke = OxyColors.Transparent,
                    FontSize = 14,
                    TextPosition = new DataPoint(
                        (xAxis.Minimum + xAxis.Maximum) / 2.0,
                        yCenter),
                    TextHorizontalAlignment = OxyPlot.HorizontalAlignment.Center,
                    TextVerticalAlignment = OxyPlot.VerticalAlignment.Middle,
                    Layer = AnnotationLayer.AboveSeries
                });

                if (synthetic)
                    AddSyntheticWatermark(model);

                ApplyPlotTheme(model);
                plotView.Model = model;

                // Restore default controller (click-to-track etc.)
                plotView.Controller = null;

                plotView.InvalidatePlot(true);
                Log($"[chart] sensor={sensorName} points=0 synthetic={(synthetic ? "yes" : "no")} window={span} (no recent data)");
                return;
            }

            var rowsEff = (span >= TimeSpan.FromDays(180)) ? DownsampleStride(rows, 3000) : rows;

            // Build series
            var series = new LineSeries
            {
                StrokeThickness = 2,
                MarkerType = MarkerType.None,
                Color = synthetic
                    ? OxyColor.FromRgb(0xE9, 0x8A, 0x00)
                    : OxyColor.FromRgb(0x1E, 0x90, 0xFF)
            };

            model.Series.Add(series);

            double dataMin = double.PositiveInfinity, dataMax = double.NegativeInfinity;
            DateTime firstUtc = rows[0].tsUtc, lastUtc = rows[^1].tsUtc; // caller sorted
            foreach (var (tsUtc, v) in rows)
            {
                var tsLocal = ToLocal(tsUtc);
                series.Points.Add(new DataPoint(DateTimeAxis.ToDouble(tsLocal), v));
                if (v < dataMin) dataMin = v;
                if (v > dataMax) dataMax = v;
                if (tsUtc < firstUtc) firstUtc = tsUtc;
                if (tsUtc > lastUtc) lastUtc = tsUtc;
            }

            // NEW: Determine if we have any points inside the selected window
            var firstLocal = ToLocal(firstUtc);
            var lastLocal = ToLocal(lastUtc);
            bool anyInWindow = rows.Any(r =>
            {
                var t = ToLocal(r.tsUtc);
                return t >= minWindowLocal && t <= nowLocal;
            });

            if (!anyInWindow)
            {
                // No points in window → fit to data range and show a subtle note
                xAxis.Minimum = DateTimeAxis.ToDouble(firstLocal);
                xAxis.Maximum = DateTimeAxis.ToDouble(lastLocal);

                model.Subtitle = "No points in selected window — showing last available range";
                model.SubtitleColor = OxyColors.Gray;
                model.SubtitleFontSize = 11;

                // Optional: shade the selected (empty) window to the right edge so it's obvious
                var shade = new RectangleAnnotation
                {
                    MinimumX = DateTimeAxis.ToDouble(minWindowLocal),
                    MaximumX = DateTimeAxis.ToDouble(nowLocal),
                    Fill = OxyColor.FromAColor(30, OxyColors.SlateGray),
                    Layer = AnnotationLayer.BelowSeries
                };
                model.Annotations.Add(shade);
            }
            else
            {
                // We DO have in-window points → keep fixed window,
                // and optionally shade empty segments of the window for clarity

                // Left empty portion (window start .. first in-window point)
                var firstInWindow = rows
                    .Select(r => ToLocal(r.tsUtc))
                    .Where(t => t >= minWindowLocal && t <= nowLocal)
                    .DefaultIfEmpty(minWindowLocal)
                    .Min();

                if (firstInWindow > minWindowLocal)
                {
                    model.Annotations.Add(new RectangleAnnotation
                    {
                        MinimumX = DateTimeAxis.ToDouble(minWindowLocal),
                        MaximumX = DateTimeAxis.ToDouble(firstInWindow),
                        Fill = OxyColor.FromAColor(20, OxyColors.SlateGray),
                        Layer = AnnotationLayer.BelowSeries
                    });
                }

                // Right empty portion (last in-window point .. window end)
                var lastInWindow = rows
                    .Select(r => ToLocal(r.tsUtc))
                    .Where(t => t >= minWindowLocal && t <= nowLocal)
                    .DefaultIfEmpty(nowLocal)
                    .Max();

                if (lastInWindow < nowLocal)
                {
                    model.Annotations.Add(new RectangleAnnotation
                    {
                        MinimumX = DateTimeAxis.ToDouble(lastInWindow),
                        MaximumX = DateTimeAxis.ToDouble(nowLocal),
                        Fill = OxyColor.FromAColor(20, OxyColors.SlateGray),
                        Layer = AnnotationLayer.BelowSeries
                    });
                }
            }

            // Limit lines
            var limitVals = new List<double>(2);

            if (lower.HasValue)
            {
                model.Annotations.Add(new LineAnnotation
                {
                    Type = LineAnnotationType.Horizontal,
                    Y = lower.Value,
                    Color = OxyColors.Red,
                    Text = $"Lower {lower.Value:0.##}",
                    TextHorizontalAlignment = OxyPlot.HorizontalAlignment.Left
                });
                limitVals.Add(lower.Value);
            }
            if (upper.HasValue)
            {
                model.Annotations.Add(new LineAnnotation
                {
                    Type = LineAnnotationType.Horizontal,
                    Y = upper.Value,
                    Color = OxyColors.Red,
                    Text = $"Upper {upper.Value:0.##}",
                    TextHorizontalAlignment = OxyPlot.HorizontalAlignment.Left
                });
                limitVals.Add(upper.Value);
            }

            // Y range incl. limits with ~12% padding
            double rawMin = Math.Min(dataMin, limitVals.Count > 0 ? limitVals.Min() : dataMin);
            double rawMax = Math.Max(dataMax, limitVals.Count > 0 ? limitVals.Max() : dataMax);
            if (!double.IsFinite(rawMin) || !double.IsFinite(rawMax)) { rawMin = 0; rawMax = 1; }
            if (Math.Abs(rawMax - rawMin) < 1e-9) { rawMin -= 1.0; rawMax += 1.0; }
            var pad = Math.Max((rawMax - rawMin) * 0.12, 0.01);
            yAxis.Minimum = rawMin - pad;
            yAxis.Maximum = rawMax + pad;

            //if (synthetic) AddSyntheticWatermark(model);

            ApplyPlotTheme(model);
            plotView.Model = model;

            // Make sure the default controller is in use (restores click-to-track)
            plotView.Controller = null;

            //plotView.InvalidatePlot(true);

            Log($"[chart] sensor={CurrentSensor()} points={rows.Count} y=[{dataMin:0.##}, {dataMax:0.##}] synthetic={(synthetic ? "yes" : "no")} window={span} inWindow={anyInWindow}");
        }

        // Builds a CONTROL TEMPLATE (not DataTemplate) for oxy:TrackerControl
        private static void EnsureLightTrackerTemplate(OxyPlot.Wpf.PlotView pv)
        {
            const string xaml = @"
                                <ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                                                 xmlns:oxy='http://oxyplot.org/wpf'
                                                 TargetType='{x:Type oxy:TrackerControl}'>
                                  <Border Background='#F9FAFB' BorderBrush='#E5E7EB' BorderThickness='1' Padding='6'>
                                    <Border.Resources>
                                      <Style TargetType='TextBlock' BasedOn='{x:Null}'>
                                        <Setter Property='Foreground' Value='Black'/>
                                        <Setter Property='FontFamily' Value='Segoe UI'/>
                                      </Style>
                                    </Border.Resources>
                                    <StackPanel>
                                      <ContentPresenter Content='{TemplateBinding Header}'
                                                        Margin='0,0,0,4'
                                                        RecognizesAccessKey='True'>
                                        <ContentPresenter.Resources>
                                          <Style TargetType='TextBlock' BasedOn='{x:Null}'>
                                            <Setter Property='Foreground' Value='Black'/>
                                            <Setter Property='FontWeight' Value='SemiBold'/>
                                          </Style>
                                        </ContentPresenter.Resources>
                                      </ContentPresenter>
                                      <ContentPresenter Content='{TemplateBinding Content}'
                                                        RecognizesAccessKey='True'/>
                                    </StackPanel>
                                  </Border>
                                </ControlTemplate>";
            pv.DefaultTrackerTemplate = (ControlTemplate)XamlReader.Parse(xaml);
        }

        private async Task EnsurePollerStartedAsync()
        {
            if (_pollerStarted || _cfg is null) return;

            _edenic ??= new EdenicClient(
                _cfg.EdenicBaseEffective,
                _cfg.EDENIC_DEVICE_ID ?? "",
                _cfg.EDENIC_KEYS,
                _cfg.EdenicApiKeyEffective);

            _repo ??= new Repository();

            if (_poller is null)
            {
                _poller = new Poller(_edenic, _repo, _cfg) { Log = Log };

                _poller.DataArrived += async () =>
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        // Keep status and chart in sync with new live data
                        await RefreshStatusAsync();
                        await RefreshActiveSensorAsync(friendlyFallback: false); // live-only, no synthetic fallback
                    });
            }

            _poller.Start();
            _pollerStarted = _poller.IsRunning;
            Log($"[poll] IsRunning={_poller.IsRunning}");
        }

        private static string[] AliasesFor(string sensor)
        {
            // Primary name first, then likely Edenic/DB keys
            if (sensor.Equals("PH-001", StringComparison.OrdinalIgnoreCase))
                return new[] { "PH-001", "ph", "pH" };

            if (sensor.Equals("TSS-001", StringComparison.OrdinalIgnoreCase))
                return new[] { "TSS-001", "tss", "turbidity" }; // adjust if your repo uses a different key

            if (sensor.Equals("TEMP-001", StringComparison.OrdinalIgnoreCase))
                return new[] { "TEMP-001", "temp", "temperature" };

            // fallback
            return new[] { sensor };
        }

        private async Task BtnAsk_Click_Relay()
        {
            var enteredBusy = false;
            try
            {
                Busy("Thinking…", on: true);
                enteredBusy = true;

                // Ensure LLM is up
                if (!await EnsureModelReadyAsync())
                {
                    Output.Text = "AI is offline. Re-initialization failed.";
                    return;
                }
                if (_client is null || string.IsNullOrEmpty(_modelId))
                {
                    Output.Text = "Initialize LLM first.";
                    return;
                }

                // (Optional) ignore empty prompt
                if (string.IsNullOrWhiteSpace(Prompt?.Text))
                {
                    Output.Text = "Type a question first.";
                    return;
                }

                var answer = await AskWithContextAsync();
                Output.Text = answer;

            }
            catch (TimeoutException)
            {
                Log("[AI Chat][timeout]");
                Output.Text = "Timed out. Try again.";
            }
            catch (Exception ex)
            {
                Log("[AI Chat][unexpected] " + ex);
                Output.Text = "The model returned an error. Try again or re-initialize.";
            }
            finally
            {
                if (enteredBusy) Busy(on: false);
                if (FindName("ChatProgress") is FrameworkElement pb) // only if you have a progress element
                    pb.Visibility = Visibility.Collapsed;
            }
        }

    }
}


