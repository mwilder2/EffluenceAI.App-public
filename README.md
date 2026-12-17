# EffluenceAI

EffluenceAI is a Windows desktop dashboard for exploring water-quality telemetry. It brings sensor readings, threshold monitoring, and AI-assisted analysis together in one WPF application.

The app can use live telemetry or bundled synthetic scenarios. Live ingestion and AI features are optional, so the interface can also be explored with local sample data.

## What it does

- **Visualizes sensor readings** for pH, total suspended solids (TSS), and temperature, with selectable time windows and configurable limits.
- **Highlights threshold risk** and displays an estimated time to a limit when the current trend supports an estimate.
- **Supports synthetic and live data** so sample scenarios can be explored without a connected device.
- **Adds local AI analysis** through Foundry Local for summaries, questions about trends, and cross-sensor prompts.
- **Persists telemetry locally** in a SQLite database.
- **Includes developer controls** for selecting a data source and dataset, initializing a model, and viewing diagnostic logs.

## Technology

- C# and .NET 8
- WPF and XAML
- Entity Framework Core with SQLite
- OxyPlot for time-series charts
- Foundry Local and the OpenAI .NET client for local model access

## Getting started

### Requirements

- Windows 10 or later
- .NET 8 SDK

Foundry Local and a compatible model are only needed for AI features. Live telemetry additionally requires an Edenic device and API credentials.

### Run the app with sample data

Clone your new repository and open its root directory before running the commands below.

The app looks for datasets in `%LOCALAPPDATA%\EffluenceAI\Datasets` by default. Copy the included scenarios there:

```powershell
$datasetDir = Join-Path $env:LOCALAPPDATA "EffluenceAI\Datasets"
New-Item -ItemType Directory -Force $datasetDir | Out-Null
Copy-Item ".\EffluenceAI.App\Datasets\*.json" $datasetDir
```

Create `%LOCALAPPDATA%\EffluenceAI\Config.json` to select synthetic mode and avoid trying to start a local model on launch:

```json
{
  "SYNTHETIC_MODE": true,
  "AUTO_INIT_ON_START": false,
  "AUTO_START_POLLER": false
}
```

Then launch:

```powershell
dotnet run --project .\EffluenceAI.App\EffluenceAI.App.csproj
```

In the app, select **Synthetic** in Developer Controls and choose a dataset. The scenarios are re-timed to the present when displayed, so their charts remain useful independently of the dates in the JSON files.

### Configure live telemetry

Set the device and API key outside the repository. For example, in PowerShell before launching the app:

```powershell
$env:EDENIC_DEVICE_ID = "your-device-id"
$env:EDENIC_API_KEY = "your-api-key"
```

The app can also read these values from `Config.json`. Other relevant settings include:

| Setting | Purpose |
| --- | --- |
| `EDENIC_BASE` | Edenic API base URL |
| `EDENIC_KEYS` | Comma-separated telemetry keys to request |
| `POLL_INTERVAL_SEC` | Background polling interval in seconds |
| `AUTO_START_POLLER` | Start polling when the app launches |
| `SYNTHETIC_MODE` | Select synthetic data instead of live telemetry |
| `DATASETS_DIR` | Override the default synthetic-dataset directory |

Keep credentials out of committed config files. Environment variables are a convenient option for local development.

### Configure local AI

Install and start Foundry Local with a compatible model, then enable model initialization in `Config.json`:

```json
{
  "AUTO_INIT_ON_START": true,
  "AUTO_INIT_MODEL": "phi-3-mini-4k-instruct-vitis-npu:1",
  "FOUNDRY_BASE_URL": "http://localhost:1234/v1"
}
```

The model identifier must match a model available to your Foundry Local installation. AI summaries and chat are optional; telemetry charts do not require a model.

## Project layout

```text
EffluenceAI.App/
├── Data/       SQLite context, initialization, and repository
├── Datasets/   Synthetic telemetry scenarios (JSON)
├── Models/     Sensor, reading, and prediction entities
├── Services/   Dataset loading, Edenic client, and poller
├── Utils/      Configuration, paths, and persisted state
├── MainWindow* WPF dashboard and its UI behavior
└── Theme.xaml  Shared application styles
```

The database and application logs are stored under `%LOCALAPPDATA%\EffluenceAI`. Configuration is read from `%LOCALAPPDATA%\EffluenceAI\Config.json` by default; `EFFLUENCEAI_CONFIG` can point to a different file.

## Notes

- The application targets Windows because it uses WPF.
- The processor-style meters in the developer panel are illustrative UI indicators, not measurements of actual system CPU, GPU, or NPU utilization.
- Synthetic data is provided for interface exploration; it is not operational or environmental monitoring data.
