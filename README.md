# STAR_SENSING

Wi-Fi **passive sensing** stack for Windows — scans nearby access points, runs optional ML on RSSI
fluctuations to detect motion, probabilistic zones, and RF disturbances (no cameras), persists to
SQL Server, and visualizes everything in a `.NET 10` WPF command center.

## How it works

```mermaid
flowchart LR
    Launcher["StarSensing.Launcher\n(One-Click / Per-Service UI)"]
    subgraph Engine[".NET 10 Engine — Kestrel HTTP/2 :5050"]
        WS["WiFiScannerService\n(freshness + ~50ms poll)"]
        SS["SqlServerStore\n(raw measurements)"]
        SMD["SmartMotionDetector"]
        MDS["MotionDetectorService\n(local fallback)"]
        GRPC["GrpcSensingService\n:5050"]
        AGG["SignalAggregator"]
    end

    subgraph Python["Python ML Server (optional) — gRPC :5051"]
        SP["SignalProcessor\nenrich + anomaly detection"]
        LSTM["LSTM motion score"]
        CNN["CNN heatmap"]
        ZONE["spatial_inference\n(zones + disturbances)"]
    end

    SQL[("SQL Server\nStarSensing DB")]

    subgraph Dashboard["WPF Dashboard (.NET 10) — Live Sensing + 7 tabs"]
        D0["Live Sensing (default)"]
        D1["Signal Monitor"]
        D2["Heatmap / Radar"]
        D3["Area Map / SolidView"]
        D4["Motion / Operations"]
    end

    Launcher -. "start / stop / logs" .-> Engine
    Launcher -. "start / stop / logs" .-> Python
    Launcher -. "start / stop" .-> Dashboard
    WS --> SS --> SMD
    SMD -- "gRPC ProcessBatch" --> SP
    SP --> LSTM --> ZONE
    SP --> CNN --> ZONE
    SMD -. "Python down? use local" .-> MDS
    SMD --> AGG
    ZONE -. results .-> AGG
    AGG --> GRPC
    SS --> SQL
    SMD --> SQL
    ZONE --> SQL
    GRPC -- "StreamMeasurements /\nStreamEnvironmentState" --> Dashboard
    Dashboard -- "direct SQL\n(locations/replay)" --> SQL
```

- **Launcher** (`.NET 10` WPF): Control Center with one-click `START ALL` / `STOP ALL`, individual `Start` / `Stop` / `Restart`, live logs, **SQL Server Setup Wizard** (DPAPI-protected SQL Auth), **Python ML Setup Wizard**, **Diagnostics** (secret-redacted report), **Requirements**, and **Performance & Accuracy** (bounded per-process CPU/RAM benchmarks + **Ground-Truth Session Recorder**).
- **Engine** (`.NET 10`, ManagedNativeWifi, Grpc.AspNetCore): Scan loop with duplicate/freshness tracking, persistence, gRPC server (`:5050`). Runs standalone — Python is optional.
- **Python** (optional, gRPC `:5051`): LSTM/CNN motion scores, spatial zone inference, RF disturbance detection. Engine falls back to rule-based `MotionDetectorService` when Python is unavailable.
- **SQL Server** (`StarSensing` DB, optional): Single source of truth, schema auto-created on first run.
- **Dashboard** (`.NET 10` WPF): Obsidian Command Center (`v4.1.0`) with **7 expandable/collapsible menu groups (31 functional entries)** uniting **all 9 RF sensing & Digital Twin workspaces** (*Live Sensing*, *Signal Monitor*, *Heatmap*, *Radar*, *Area Map*, *SolidView*, *Motion*, *Operations*, *Environment Digital Twin*) and **22 Network Intelligence capabilities** (*Network Overview*, *Internet Stability*, *Performance Monitor*, *Wi-Fi Interference*, *Channel Advisor*, *Smart Troubleshooting*, *Heuristic AI Diagnostics*, *Outage Pattern Analysis*, *Network History*, *Dead Zone Analyzer*, *Coverage Map*, *RF Change Detector*, *Wi-Fi Security Monitor*, *Real-Time Alerts*, *Alert History*, *Daily/Weekly/Coverage Reports*, *Network Analytics*, *Monitoring Settings*, *Alert Configuration*, *Data Management*).

Operational RF disturbance uses the rule-based detector by default (`motion.use_ml_models: false` in `src/StarSensing.Python/config.yaml`) so unvalidated legacy LSTM/CNN models remain clearly separated as experimental predictions. When explicitly enabled after real holdout evaluation, the ensemble formula is `max(rule-based, LSTM×0.85, CNN×0.75)`. `spatial.use_ml_zone_model: false` and `csi.enabled: false` are likewise strict safe defaults.

## Tech stack

| Layer | Stack |
|---|---|
| Core | `.NET 10` (`net10.0`) — proto source of truth, shared models, interfaces |
| Engine | `.NET 10` (`net10.0`), Grpc.AspNetCore 2.80, ManagedNativeWifi, Microsoft.Data.SqlClient 7.0 |
| Dashboard | `.NET 10` (`net10.0-windows10.0.19041.0`), WPF, CommunityToolkit.Mvvm 8.4.2, ScottPlot.WPF 5.1.58, SkiaSharp.Views.WPF 3.119.4 |
| Launcher | `.NET 10` (`net10.0-windows10.0.19041.0`), WPF (zero extra NuGet dependencies) |
| Python | 3.10+ (3.11/3.12), gRPC, TensorFlow-CPU/Keras (`.keras`), scikit-learn, NumPy/SciPy, pyodbc |
| RPC | gRPC + Protobuf — `src/StarSensing.Core/Protos/star_sensing.proto` |
| DB | SQL Server (local/Express), schema auto-created/migrated on first run |

## Folder structure

```
src/StarSensing.Core/        Protos/, Models/, Interfaces/ — shared contracts
src/StarSensing.Engine/      Services/, Workers/           — scan → store → process → publish
src/StarSensing.Dashboard/   Views/, ViewModels/, Services/, Controls/, Themes/ — Live Sensing + 7 tabs
src/StarSensing.Launcher/    WPF Control Center (Start/Stop All, per-service controls, live logs)
src/StarSensing.Python/      *.py, models/ (.keras), protos/, tests/ — gRPC ML server + real ground-truth trainer
tests/StarSensing.Tests/     xUnit automated test suite
scripts/                     Setup, launch, purge, and Publish-Portable.ps1 scripts
.github/workflows/ci.yml     GitHub Actions CI (.NET 10, Python tests, tag/dispatch portable zip)
docs/                        Architecture guides, benchmarks, audits & screenshots
```

See [`PROJECT_GUIDE.md`](PROJECT_GUIDE.md) for the file-level map, [`CHANGELOG.md`](CHANGELOG.md) for releases, [`SETUP_REQUIREMENTS.md`](SETUP_REQUIREMENTS.md) for configuration & portability, [`docs/V4_TECHNICAL_AUDIT.md`](docs/V4_TECHNICAL_AUDIT.md), [`docs/V4_UPGRADE_SUMMARY.md`](docs/V4_UPGRADE_SUMMARY.md), [`docs/LIVE_SENSING_V35_IMPLEMENTATION.md`](docs/LIVE_SENSING_V35_IMPLEMENTATION.md), [`docs/ENVIRONMENT_DIGITAL_TWIN.md`](docs/ENVIRONMENT_DIGITAL_TWIN.md), [`docs/CONTROL_CENTER_SETUP_WIZARD.md`](docs/CONTROL_CENTER_SETUP_WIZARD.md), [`docs/PERFORMANCE_BENCHMARKS.md`](docs/PERFORMANCE_BENCHMARKS.md), and [`docs/MATH_ML_ACCURACY_AUDIT.md`](docs/MATH_ML_ACCURACY_AUDIT.md).

## Getting started

### Option 1: Control Center UI (recommended)
Build once, then double-click `StarSensing.Launcher.exe` for one-click `START ALL` / `STOP ALL` or individual service buttons:

```powershell
dotnet build StarSensing.slnx -c Release
.\src\StarSensing.Launcher\bin\Release\net10.0-windows10.0.19041.0\StarSensing.Launcher.exe
```

Services started outside the Launcher are automatically detected as `RUNNING (EXT)` and can still be monitored, stopped, or restarted.

### Option 2: PowerShell launcher
```powershell
.\Start-StarSensing.ps1                 # add -SkipBuild / -NoPython / -SkipSetup as needed
```

### Option 3: Manual / individual services
Each service runs independently in its own terminal (or via `scripts\Launch-*.ps1`):

```powershell
dotnet run --project src/StarSensing.Engine
.\src\StarSensing.Python\venv\Scripts\python.exe .\src\StarSensing.Python\server.py
dotnet run --project src/StarSensing.Dashboard
```

### Option 4: Self-contained portable Windows bundle (no `.NET 10` needed on target PC)
```powershell
.\scripts\Publish-Portable.ps1          # outputs artifacts\portable\
.\scripts\Publish-Portable.ps1 -Zip     # outputs artifacts\portable.zip
```

Includes `StarSensing.Launcher.exe`, `Engine\`, `Dashboard\`, staged `Python\` sources (without `venv/`), and `PORTABLE_README.txt`.

## Configuration (cross-machine / non-localhost SQL)

- **Dashboard:** `STAR_SENSING_CS` → `SQL_CONNECTION_STRING` → `appsettings.json` (`ConnectionStrings:StarSensing`) → `Server=localhost;...` (and `DASHBOARD_GRPC_URL` → `ENGINE_GRPC_URL` → `EngineGrpcUrl` → `http://localhost:5050`).
- **Engine:** `src/StarSensing.Engine/appsettings.json`.
- **Python:** `STAR_SENSING_CS` → `SQL_CONNECTION_STRING` → `DEFAULT_CS` (normalizes `.NET` `True`/`False` booleans for `pyodbc`).

## Testing & CI

```powershell
dotnet build StarSensing.slnx -c Release
dotnet test tests/StarSensing.Tests/StarSensing.Tests.csproj -c Release --no-build

cd src/StarSensing.Python
.\venv\Scripts\python.exe -m unittest discover -s tests -v
```

GitHub Actions (`.github/workflows/ci.yml`) runs `.NET 10` build/tests and Python unit tests on every push/PR to `main`, and publishes `star-sensing-win-x64` (`artifacts/portable.zip`) on `v*` tags or manual `workflow_dispatch`.

## Real ground-truth model training (v3.8.1+)

`train_models.py` defaults to `--mode real` — it trains strictly from human-labeled sessions in `dbo.Labeled_Sessions` (never silently falling back to heuristic self-labels or synthetic data):

1. Open **Control Center → Performance & Accuracy → Ground-Truth Session Recorder** and record at least **2 motion** sessions (e.g., `person_walking`, `door_open_close`) and **2 non-motion** sessions (e.g., `empty_room`, `person_stationary`, `wifi_interference`).
2. Click **Train Models...** in **Python ML Setup** (or run `.\venv\Scripts\python.exe train_models.py --mode real` inside `src\StarSensing.Python`).
3. Training splits **by whole session** (no leakage), never slides LSTM windows across session boundaries, evaluates `Rule` vs. `LSTM` vs. `CNN` vs. `Ensemble` via `evaluation.py`, and **only promotes** candidates to `models/*.keras` when holdout F1 ≥ rule baseline (saving metrics to `models/last_training_report.json`).

## Database overview

| Table | Owner | Contents |
|---|---|---|
| `Measurements`, `AccessPoints` | Engine | Raw RSSI scans, AP metadata |
| `WiFi_Features` | Engine | Variance/entropy/motion confidence per batch+AP (training + replay) |
| `Motion_Events`, `Zone_State`, `Rf_Disturbances` | Engine | Motion events, spatial zone occupancy, conservative RF disturbances |
| `Labeled_Sessions` | Launcher / Engine | Human ground-truth session windows (`empty_room`, `person_walking`, etc.) for `--mode real` training |
| `Locations`, `LocationSignals` | Dashboard | Named map snapshots + per-BSSID bearing/distance |
| `RouterBearings`, `MapSettings` | Dashboard | Persistent calibrated bearings, north offset |

dotnet build StarSensing.slnx -c Release

.\scripts\Publish-Portable.ps1 -Zip


---

## Author & Signature

**Created & Engineered by TD MOHAPATRA**  
RF Sensing Systems · `.NET 10` WPF · Python ML · Network Intelligence  
GitHub: https://github.com/tdmohapatra/TDM_WIFI_SENSING  
*© 2026 TD MOHAPATRA*

*(See also the interactive **Operations & Settings → How It Works & Theory** visual guide inside the Dashboard.)*


---

## Author & Signature

**Created & Engineered by TD MOHAPATRA**  
RF Sensing Systems · `.NET 10` WPF · Python ML · Network Intelligence  
GitHub: https://github.com/tdmohapatra/TDM_WIFI_SENSING  
*© 2026 TD MOHAPATRA*

*(See also the interactive **Operations & Settings → How It Works & Theory** visual guide inside the Dashboard.)*
