# STAR_SENSING v3.8.2 → v4.0 — Complete Technical Audit Report

> Audit date: 2026-12-26 | Scope: all 152 tracked source, test, script, and CI files across `StarSensing.Core`, `StarSensing.Engine`, `StarSensing.Python`, `StarSensing.Dashboard`, `StarSensing.Launcher`, `scripts/`, and `.github/`. (`TDM_REFERENCE/ARCHITECTURE.md` ignored as outdated.)

---

## 1. Executive Summary

| Layer | P0 Critical | P1 High | P2 Medium |
|---|---:|---:|---:|
| `StarSensing.Core` / `Engine` / `SQL` | 0 | 13 | 16 |
| `StarSensing.Python` | 1 | 8 | 15 |
| `StarSensing.Dashboard` (9 workspaces) | 8 | 19 | 12 |
| `StarSensing.Launcher` / `scripts/` / `CI` | 2 | 12 | 9 |
| **Total Confirmed** | **11** | **52** | **52** |

---

## 2. Prioritized P0 / Critical Findings (Fixed in v4.0)

| # | Area | File:Line | Issue |
|---|---|---|---|
| 1 | Python ML | `server.py:110-135, 235-247` | `ThreadPoolExecutor(10)` mutates shared DSP/ML/stateful detectors with **zero locking**. |
| 2 | Launcher ↔ Python | `SqlSetupService.cs:70-89` ↔ `bearing_store.py:27-32` | `SqlClient` 7.0.1 keywords (`Data Source`, `Initial Catalog`, `Integrated Security`, `Trust Server Certificate`) fail in `pyodbc`. |
| 3 | Launcher | `ServiceManager.cs:286-294, 435` | Unsynchronized `_owned` + `proc.Exited` reading `ExitCode` on disposed `Process` (`ObjectDisposedException` crash) & concurrent `PollAsync`. |
| 4 | Dashboard Security | `WifiOperationsService.cs:69,116,120,201` | `netsh` argument quoting injection, predictable plaintext `%TEMP%\ss_*.xml` password file, sequential stdout/stderr deadlock without timeout. |
| 5 | Dashboard Security | `NetworkOpsViewModel.cs:38,204,268` | `SafeHostRegex` allows `-t` (`ping -n 4 -t` hangs); `ConnectFromProfileAsync` needlessly retrieves plaintext password via `key=clear`. |
| 6 | Dashboard Bug | `CompassService.cs:51` | Calls `GetProperty("GetCurrentReading")` instead of `GetMethod("GetCurrentReading")` — compass always returns `null`. |
| 7 | Dashboard Leak | `AreaMapView.xaml.cs:493,789,912+` | Unmanaged `SKPathEffect`, `SKMaskFilter`, `SKRoundRect` created and leaked every 30 FPS frame. |
| 8 | Dashboard Leak | `AreaMapViewModel.cs:386` | Infinite `while (true)` `netsh` loop with no `CancellationToken` or timeout, running even when tab hidden / closed. |

---

## 3. High-Impact P1 Findings Targeted in v4.0

### Engine, Core & SQL
- `SqlServerStoreService.cs:47-49`: SQL injection via string-interpolated `_databaseName` in `DB_ID`/`CREATE DATABASE`.
- `SqlServerStoreService.cs:260`: Logs full `_masterConnectionString` on init failure (credential leak risk).
- `SqlServerStoreService.cs:54-56`: Single persistent `_connection` with no reconnect after transient SQL restart.
- `WiFiScannerService.cs:57-81` & `FreshnessTracker.cs:85-98`: Unsynchronized `ScanAsync` + unconditional `AdvanceScanSequence()` marking cached APs fresh.
- `SmartMotionDetectorService.cs:66-94, 163-170, 309`: Unlocked cache/throttle checks, unlocked `ResetBaselineAsync`, mutable `_recentEvents`, cold-start duplicate-only batch falling through to Python/SQL.
- `GrpcSensingService.cs:96, 288-292`: Disconnecting client `CancellationToken` cancels shared Python RPC and falsely marks Python unavailable for 10 s; `GetHistory` loads all rows into RAM before `TakeLast`; `MinIntervalMs` `Task.Delay` delivers stale queued batches.
- `MotionDetectorService.cs:45-47`: Exposes mutable `_recentEvents` directly.
- `Program.cs:16-19`: Hardcoded `ListenAnyIP(5050)` overrides `appsettings.json` loopback binding.

### Python ML & DSP
- `signal_processor.py:70-75, 160-172`: `defaultdict` leak on `is_dup=True` — after 256 dup-only BSSIDs, evicts every new fresh AP on arrival.
- `motion_detector.py:102-105` + `disturbance_detector.py`: Baseline EMA (`0.08`/batch) absorbs steady `-7 dB` drops within 6 batches, preventing `PERSISTENT ATTENUATION`.
- `motion_detector.py`, `anomaly_detector.py`, `disturbance_detector.py`: Do not skip stateful updates when `is_fresh=False`.
- `lstm_predictor.py:119` & `cnn_heatmap.py:125`: Call `.predict()` instead of `predict_proba()[:, 1]` for `MLPClassifier` sklearn fallback.
- `bearing_store.py:73-99`: Swallows SQL errors and wipes cached bearings, lacks failure backoff (2 s stall per batch), missing `try...finally` on `conn.close()`.
- `train_models.py:740-741`: Allows promotion on single-class holdout where `f1=0.0 >= 0.0`.
- `evaluation.py:144-145`: `duration_hours` spans inter-session wall-clock gaps, distorting `false_alarms_per_hour`.
- `anomaly_detector.py:5`: Unbounded `self.stats` dictionary growth.

### Dashboard (9 Workspaces)
- `AreaMapView.xaml.cs:1538, 593+`: Inverted zoom-anchor ratio (`newV / oldV` → `oldV / newV`) and zooming shifts zone/disturbance positions instead of using fixed calibration span.
- `HeatmapView.xaml.cs:752`: Per-frame `SKPathEffect.CreateDash` native leak while probing.
- `HeatmapViewModel.cs:216`: `RecalcZoneDistances()` drops `Uncertainty`, `IsUncertain`, `StatusLabel`, `SupportingApCount` (`LOCATION UNCERTAIN` lost on zoom).
- `EnvironmentDigitalTwinView.xaml:179,183`: Wall thickness editor binds `SelWidth`/`SelDepth` instead of `SelThickness`.
- `RadarView.xaml.cs:119`: Sweep wedge collapses when `screenAngle < 52°` instead of wrapping `360°`.
- `MotionView.xaml.cs:128`: Gauge ticks step by `10` with `% 25 == 0`, hiding `25` and `75`.
- `HistoricalTimelineService.cs:46-75` + `TimeRangeReplayBar`: Overlapping `ReloadAsync()` race without cancellation; undisposed `_playTimer`.
- `SolidViewViewModel.cs:236`: CSV export lacks RFC-4180 escaping for SSIDs with commas/quotes.
- `BearingStoreService.cs:12`: Unsynchronized `_cache` dictionary.

### Launcher, Scripts & CI
- `DiagnosticsService.cs:19-21`: `SecretRegex` misses quoted secrets (`Password="..."`, JSON `"password": "..."`, `Bearer ...`).
- `SqlSetupService.cs:225-227`: Unvalidated connection-string / `.env` newline injection + swallowed save errors.
- `ServicePaths.cs:20, 28-30`: `SqlServiceName` & `PythonExe` frozen at startup (UI changes ignored until restart).
- `MainWindow.xaml.cs`: Missing re-entrancy guards in `RunBusyAsync`/`OnRecStart`, unguarded `async void`, active `dbo.Labeled_Sessions` recording orphaned on window close.
- `PythonSetupService.cs:157-177` & `ServiceManager.cs:406-416`: Sequential stdout-only reads risk pipe deadlocks.
- `Publish-Portable.ps1:42-46`: Leaks `models/backups/`, `candidates/`, `last_training_report.json`, nested `__pycache__/`, `.env*`.
- `Invoke-DataPurge.ps1:42-59`: Python code & ODBC injection in `pyodbc` fallback + missing `$LASTEXITCODE` check.
- `Setup-StarSensing.ps1`: `Set-StrictMode` crashes on unset `$env:*` + ignored `$LASTEXITCODE`.

---

## 4. Remaining P2 Roadmap (Post-v4.0)
- Windows Job Object (`KILL_ON_JOB_CLOSE`) in Launcher + Launcher unit tests project reference.
- Per-tab `IsActive` gating for hidden `ObservableCollection` / bitmap rebuilds & `GetPixels()` span writes across Heatmap/Live/Digital Twin.
- Adding `ResetBaseline` RPC to Python `star_sensing.proto` (requires proto regeneration).
- Splitting `SqlServerStoreService` to pooled per-operation connections everywhere and addressing `dbo.WiFi_Features` PK fragmentation (`ALTER INDEX ... REBUILD`).
- Pinning Python `requirements.txt` versions and replacing `joblib` pickle loading with verified manifest/ONNX if deploying to multi-user environments.
- Optional ESP32 CSI ingest pipeline for `20–100+ Hz` multi-subcarrier sensing (requires external ESP32 hardware).
