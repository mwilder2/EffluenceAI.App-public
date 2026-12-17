// MainWindow.Fields.cs
#nullable enable
using EffluenceAI.App.Data;
using EffluenceAI.App.Services;
using EffluenceAI.App.Utils;
using Microsoft.AI.Foundry.Local;

// If you use OpenAI's SDK, keep this; otherwise remove or adjust.
using OpenAI;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using OxyPlot.Wpf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace EffluenceAI.App
{
    public partial class MainWindow : Window, IDisposable
    {
        // ========= Config / Data Layer =========
        // --- Window / UI state ---
        private bool _yearWindowWarned;
        private object? _lastWindowComboSelection;

        // --- HTTP / endpoints ---
        private static readonly HttpClient _pollHttp = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private string? _endpointRoot;  // always ".../"
        private string? _endpointV1;    // always ".../v1/"

        // --- Rendering / async safety ---
        private int _renderTicker = 0; // prevents out-of-order paints

        // --- Dev panel auto-grow ---
        private const double DevAutoGrowDelta = 150;  // try 80–150 to taste
        private double? _preDevHeight;                // remembers user’s window height
        private bool _devAutoGrowEnabled = true;      // feature flag

        // NOTE: Codebase uses _cfg; keep this name to avoid churn.
        private AppConfig? _cfg;
        private Repository? _repo;
        private DatasetManager? _datasets;

        // ========= Edenic live polling =========
        private EdenicClient? _edenic;
        private Poller? _poller;
        private bool _pollerStarted;

        // ========= AI / Foundry Local / Model init state =========
        private OpenAIClient? _client;
        private string? _modelId;

        private volatile bool _isModelReady;
        private Task? _initTask;
        private readonly SemaphoreSlim _initLock = new(1, 1);

        private string? _currentEndpoint;
        private string? _currentModel;
        private string? _pendingModel;

        // ========= Synthetic/live mode =========
        private bool _useSyntheticExplicit;

        // ========= Processor meter / “task-mgr style” mini-graph =========
        // Prefer readonly instance; configure in ctor (don’t reassign).
        private readonly DispatcherTimer _procTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Queue<(DateTime ts, double val)> _procCpu = new();
        private PlotModel? _procCpuModel;
        private bool _showProcGraphs; // feature flag (off by default)

        // === Processor mini-graphs (5-minute window) ===
        private readonly TimeSpan _procWindow = TimeSpan.FromMinutes(5);

        private readonly Queue<(DateTime t, double v)> _cpuQ = new();
        private readonly Queue<(DateTime t, double v)> _npuQ = new();
        private readonly Queue<(DateTime t, double v)> _gpuQ = new();

        private OxyPlot.PlotModel? _cpuModel, _npuModel, _gpuModel;
        private OxyPlot.Series.LineSeries? _cpuSeries, _npuSeries, _gpuSeries;

        private bool _procGraphsEnabled = true;  // feature flag; leave true for now

        // ========= Breach polling (no LLM dependency) =========
        private DispatcherTimer? _breachTimer;
        private int _breachPollSeconds = 120; // move to AppConfig later if desired

        // ========= Busy overlay & UI coordination =========
        private int _busyCount;
        private Grid? _busyOverlay;
        private TextBlock? _busyText;

        // ========= Logging =========
        private StreamWriter? _logWriter; // file logger
        private DateTime _logDate = DateTime.UtcNow.Date;
        private bool _devLogInitialized;

        // ========= Dataset selection / data source state =========
        private string? _selectedDatasetPath; // full path from DatasetManager.Available
        private bool _suppressModelComboChanged;
        private bool _suppressSyntheticChanged;

        private enum DataSource { Live, Synthetic }
        private DataSource _dataSource = DataSource.Live;

        private readonly Dictionary<string, string> _datasetDisplayToPath = new();

        // Map of sensor -> selected dataset file path (or null)
        private readonly Dictionary<string, string?> _selectedDatasetForSensor = new()
        {
            { "PH-001",   null },
            { "TSS-001",  null },
            { "TEMP-001", null }
        };

        private const double NearLimitMargin = 0.2;

        // ========= NPU “pulse” meter helper =========
        private double _npuPulse;
        private void BumpNpu(int amt = 28) => _npuPulse = Math.Min(100, _npuPulse + amt);

        // ========= Small UI helpers used across partials =========
        // (Keep tiny helpers that don’t depend on constructor order here if helpful)
        private void EnsureBusyRefs()
        {
            _busyOverlay ??= FindName("BusyOverlay") as Grid;
            _busyText ??= FindName("BusyText") as TextBlock;
        }

        private void Busy(string? message = null, bool on = true)
        {
            EnsureBusyRefs();
            if (on) _busyCount++; else _busyCount = Math.Max(0, _busyCount - 1);

            if (message != null && _busyText != null) _busyText.Text = message;
            if (_busyOverlay != null)
                _busyOverlay.Visibility = _busyCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            BtnInit?.SetCurrentValue(IsEnabledProperty, _busyCount == 0);
            BtnAsk?.SetCurrentValue(IsEnabledProperty, _busyCount == 0);
            BtnRefreshSummary?.SetCurrentValue(IsEnabledProperty, _busyCount == 0);
        }

        // Optional: tiny convenience to switch tabs from anywhere
        private void ActivateChatTab() => AiTabs.SelectedIndex = 1;

        // Helper to look up the dataset path for the active sensor (used by chart/loaders)
        private string? CurrentSensorDatasetPath()
        {
            var sensor = CurrentSensor();
            return _selectedDatasetForSensor.TryGetValue(sensor, out var p) ? p : null;
        }

        // Generate a quick synthetic series for the last `span`
        private static List<(DateTime tsUtc, double value)> GenerateDummySeries(TimeSpan span, int stepSeconds = 60, double amp = 10, double bias = 50)
        {
            var rng = new Random(1234);
            var now = DateTime.UtcNow;
            var start = now - span;

            var rows = new List<(DateTime, double)>();
            for (var t = start; t <= now; t = t.AddSeconds(stepSeconds))
            {
                var phase = (t - start).TotalSeconds / (stepSeconds * 30.0); // slow wave
                var val = bias + amp * Math.Sin(phase) + (rng.NextDouble() - 0.5) * 3.0; // sine + small noise
                rows.Add((t, val));
            }
            return rows;
        }

        // Create a self-contained PlotView with a black chart field and light tracker
        private PlotView BuildDummyPlot(TimeSpan span, string? unit = null)
        {
            var pv = new PlotView { MinHeight = 260, Margin = new Thickness(0) };

            var model = new PlotModel();
            var x = new DateTimeAxis { Position = AxisPosition.Bottom, StringFormat = span >= TimeSpan.FromDays(2) ? "dd MMM" : "HH:mm\ndd MMM" };
            var y = new LinearAxis { Position = AxisPosition.Left, Title = unit ?? "" };
            model.Axes.Add(x); model.Axes.Add(y);

            // series
            var points = GenerateDummySeries(span);
            var s = new LineSeries { StrokeThickness = 2, MarkerType = MarkerType.None, Color = OxyColor.FromRgb(0x1E, 0x90, 0xFF) };
            foreach (var (ts, v) in points) s.Points.Add(new DataPoint(DateTimeAxis.ToDouble(ts.ToLocalTime()), v));
            s.TrackerFormatString = "{2:yyyy-MM-dd HH:mm}\n{4:0.###} " + (unit ?? "");
            model.Series.Add(s);

            // optional: simple fixed limits (looks legit)
            var lower = 40.0; var upper = 60.0;
            model.Annotations.Add(new OxyPlot.Annotations.LineAnnotation { Type = OxyPlot.Annotations.LineAnnotationType.Horizontal, Y = lower, Color = OxyColors.Red, Text = $"Lower {lower:0.#}" });
            model.Annotations.Add(new OxyPlot.Annotations.LineAnnotation { Type = OxyPlot.Annotations.LineAnnotationType.Horizontal, Y = upper, Color = OxyColors.Red, Text = $"Upper {upper:0.#}" });

            // theme (black plot area)
            ApplyPlotTheme(model);
            pv.Model = model;

            // ensure default controller (click-to-track)
            pv.Controller = null;

            // local system brush overrides to guarantee black tracker text on the light tooltip
            pv.Resources[SystemColors.ControlTextBrushKey] = new SolidColorBrush(System.Windows.Media.Colors.Black);
            pv.Resources[SystemColors.ControlBrushKey] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F9FAFB"));
            pv.Resources[SystemColors.ControlLightBrushKey] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F9FAFB"));
            pv.Resources[SystemColors.ControlDarkBrushKey] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E5E7EB"));

            return pv;
        }

        // Build a simple tab layout: status row + plot
        private TabItem BuildDummyTab(string sensorHeader, string statusText = "Dummy data")
        {
            var grid = new Grid { Margin = new Thickness(6) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var status = new TextBlock
            {
                Text = statusText,
                Margin = new Thickness(14, 0, 0, 8),
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };

            var statusWrap = new WrapPanel
            {
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            }; statusWrap.Children.Add(status);


            Grid.SetRow(statusWrap, 0);
            grid.Children.Add(statusWrap);

            // plot (use current selected global window so it matches others)
            var span = CurrentWindow();
            var pv = BuildDummyPlot(span);
            Grid.SetRow(pv, 1);
            grid.Children.Add(pv);

            // put in a ScrollViewer to match real tabs
            var sv = new ScrollViewer
            {
                Content = grid,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            return new TabItem { Header = sensorHeader, Content = sv };
        }

        // Call once on load to add the three dummy tabs (idempotent)
        private void EnsureDummyTabs()
        {
            if (SensorsTabs == null) return;

            bool Has(string header)
                => SensorsTabs.Items.OfType<TabItem>().Any(t => (t.Header?.ToString() ?? "") == header);

            var wants = new[] { "BOD-001", "COD-001", "TOC-001" };
            foreach (var h in wants)
                if (!Has(h))
                    SensorsTabs.Items.Add(BuildDummyTab(h));
        }

        private (OxyPlot.PlotModel model, OxyPlot.Series.LineSeries series) InitProcPlot(OxyPlot.Wpf.PlotView pv, string title, OxyPlot.OxyColor color)
        {
            var m = new OxyPlot.PlotModel { Title = null, Subtitle = null };
            var x = new OxyPlot.Axes.DateTimeAxis
            {
                Position = OxyPlot.Axes.AxisPosition.Bottom,
                StringFormat = "HH:mm",
                IsZoomEnabled = false,
                IsPanEnabled = false,
                MajorGridlineStyle = OxyPlot.LineStyle.Solid,
                MinorGridlineStyle = OxyPlot.LineStyle.Dot
            };
            var y = new OxyPlot.Axes.LinearAxis
            {
                Position = OxyPlot.Axes.AxisPosition.Left,
                Minimum = 0,
                Maximum = 100,
                IsZoomEnabled = false,
                IsPanEnabled = false,
                MajorGridlineStyle = OxyPlot.LineStyle.Solid,
                MinorGridlineStyle = OxyPlot.LineStyle.Dot
            };
            m.Axes.Add(x); m.Axes.Add(y);

            var s = new OxyPlot.Series.LineSeries
            {
                Color = color,
                StrokeThickness = 2,
                MarkerType = OxyPlot.MarkerType.None
            };
            m.Series.Add(s);

            // Black plot field to match app
            ApplyPlotTheme(m);  // your existing theme call
            pv.Model = m;
            pv.Controller = null; // default mouse behavior
            return (m, s);
        }

        private static void EnqueueTrim(Queue<(DateTime t, double v)> q, DateTime now, TimeSpan window)
        {
            while (q.Count > 0 && q.Peek().t < now - window) q.Dequeue();
        }

        private static void SyncSeries(Queue<(DateTime t, double v)> q, OxyPlot.Series.LineSeries series)
        {
            series.Points.Clear();
            foreach (var (t, v) in q)
                series.Points.Add(new OxyPlot.DataPoint(OxyPlot.Axes.DateTimeAxis.ToDouble(t), v));
        }
    }
}
