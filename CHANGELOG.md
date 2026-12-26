# Changelog

## [4.1.0] - 2026-12-26

### Added — Unified Navigation & Network Intelligence Coexistence
- **7-Group Hierarchical Collapsible Navigation (`MainWindow.xaml`, `DarkTheme.xaml`, `MainViewModel.cs`):** All **9 original v4.0.0 workspaces** remain intact and cached (`TabItem` indices `0–8`) alongside **22 new functional Network Intelligence entries** (31 total) under native WPF `Expander` groups (`NavGroupExpander` / `NavSubButton`, `242px`/`64px` collapsible rail, keyboard/UIA `ExpandCollapsePattern` support, zero horizontal scroll):
  1. *Sensing & Intelligence* (7 original): Live Sensing, Signal Monitor, Heatmap, Radar, Area Map, SolidView, Motion
  2. *Network Intelligence* (5 new): Network Overview, Internet Stability, Performance Monitor, Wi-Fi Interference, Channel Advisor
  3. *Network Diagnostics* (4 new): Smart Troubleshooting, AI Diagnostics *(honestly labeled rule-based Heuristic Diagnostic Engine)*, Outage Pattern Analysis, Network History
  4. *Coverage & Environment* (3 new + original): Wi-Fi Dead Zone Analyzer, Wi-Fi Coverage Map, Environment Digital Twin *(original)*, RF Change Detector
  5. *Security & Alerts* (3 new): Wi-Fi Security Monitor *(read-only `netsh` audit)*, Real-Time Alerts, Alert History
  6. *Reports & Analytics* (4 new): Daily Reports, Weekly Reports, Coverage Reports, Network Analytics
  7. *Operations & Settings* (original + 4 new): Operations *(original)*, Monitoring Settings, Alert Configuration, Data Management, How It Works & Theory *(interactive visual architecture, formulas, live path-loss calculator & TD MOHAPATRA signature)*
- **Independent Network Intelligence Backend (`src/StarSensing.Dashboard/Services/NetworkIntel/`):** `NetworkIntelModels`, `NetworkIntelStore` (atomic bounded JSON under `%LOCALAPPDATA%\StarSensing\network_intel\`, zero SQL schema changes), `NetworkProbeService` (real gateway/internet ICMP, DNS timing, `netsh wlan show interfaces`, weighted Health Score `0–100`), `ChannelAnalysisService` (reuses shared `NetworkFilterManager` — zero duplicate Wi-Fi scanners), `WifiSecurityAuditService`, `NetworkAlertService`, `NetworkDiagnosticsService`.
- **Single Cached `NetworkIntelViewModel` & 8 Modular Views (`src/StarSensing.Dashboard/Views/NetworkIntel/`):** Real Obsidian Command Center panels, ScottPlot charts, SkiaSharp tier bars, CSV/Markdown/JSON exports, hot-applied settings, and alert rules.
- **4 New xUnit Tests** covering Health Score/diagnostics/reports, channel recommendation, alert lifecycle/cooldown, and atomic store clamping (**21/21 xUnit passed**).

### Added & Hardened (Carried from v4.0.0 RC)
- **Motion Confidence Inflation Fix:** `motion.use_ml_models: false` default (`config.yaml` + `config_validator.py`); operational RF disturbance stays uninflated while experimental LSTM/CNN scores render separately (`ModelHealth: ml=experimental-only`).
- **Dynamic A–Z Spatial Zones:** `zone_cluster.py` supports `1..26` dynamic zones (`Zone A`–`Zone Z`) with hysteresis (`3` batches), `6`-batch retirement grace, and Hungarian identity matching (`linear_sum_assignment`).
- **Cross-Zone RF Activity Sequence:** `ActivitySequenceTracker.cs` + fading dashed arcs labeled `POSSIBLE RF ACTIVITY TRANSITION` in `Live Sensing`.
- **Environmental Attenuation Suggestions:** `AttenuationSuggestionEngine.cs` + translucent `POSSIBLE ATTENUATION REGION` overlays with Undo/Redo-safe Confirm/Dismiss/Evidence actions in `Environment Digital Twin`.
- **Future ESP32-S3 CSI Readiness:** Schema `v1.0` contracts and disabled-by-default stubs (`csi.enabled: false`) in `RfObservation.cs`, `ICsiIngestionService.cs`, `rf_contracts.py`, and `csi_feature_extractor.py`.
- **Single-Source Configuration & Safety:** `config_validator.py` + `SensingThresholdsConfig.cs` enforce strict unquoted booleans, whole-number float ints, range clamping, and safe fallback (never silently enables ML/CSI).
- **Structured `ModelHealth` Display & `Radar` Label Collision Fix:** Replaced mid-token wrapping in `Live Sensing` Group 3; reserved `YOU`/`N (0°)` rects with 10-position placement in `RadarView`.
- **Security & Packaging:** Upgraded Python venv packages (`certifi>=2026.10.18`, `urllib3>=2.8.0`, `keras>=3.15.0`, `pip>=26.1.2`, `setuptools>=84.1.0`; **`0` OSV.dev advisories**, **`0` NuGet advisories**); updated `Publish-Portable.ps1` with honest `SourceRevisionId` provenance (`BUILD_PROVENANCE.txt`) and `*.pdb` stripping; fixed `DarkTheme.xaml` multi-line `TextBox` vertical alignment.

## [4.0.0] - 2026-12-26

### Fixed & Hardened (Complete Codebase Audit)
- **Engine, Core & SQL (`src/StarSensing.Engine/`):** Loopback-only Kestrel binding (`ListenLocalhost(5050)`), parameterized `DB_ID`/`QUOTENAME` DB creation (SQLi fix), password-free SQL init logs, serialized `WiFiScannerService.ScanAsync` + multi-adapter BSSID dedup, `SmartMotionDetectorService` lock/cold-start/cancellation/confidence fixes, thread-safe `MotionDetectorService` (`IDisposable`), and `GrpcSensingService` decoupled host lifetime token + timestamp coalescing.
- **Python ML & DSP (`src/StarSensing.Python/`):** `threading.RLock()` around `ProcessBatch` (P0 race fix), `127.0.0.1` binding, `defaultdict` duplicate-BSSID eviction leak fix, `SqlClient 7.x` → ODBC normalization in `bearing_store.py` (with lock, backoff, and `try...finally`), `AnomalyDetector` LRU eviction + `is_fresh` gating, `MotionDetector` frozen baseline for steady `≥ 4.5 dB` obstacle drops, `DisturbanceDetector` `is_fresh` gating, `MLPClassifier` `predict_proba` + `np.isfinite` guards, `map_geometry` RSSI clamping, `evaluation.py` label validation + inter-session gap exclusion, and `train_models.py` two-class holdout promotion gate + `val_loss` early stopping.
- **Dashboard (`src/StarSensing.Dashboard/`):** `WifiOperationsService` `ArgumentList` + random temp XML + concurrent stdout/stderr drain with timeout; `NetworkOpsViewModel` leading-`-` ping block + removed unnecessary `key=clear` read; `CompassService` `GetMethod("GetCurrentReading")` fix; fixed 10+ unmanaged Skia leaks in `AreaMapView` & `HeatmapView`; fixed `AreaMapView` zoom-anchor inversion; preserved `LOCATION UNCERTAIN` in `HeatmapViewModel.RecalcZoneDistances`; `RadarView` 360° sweep wraparound; `MotionView` 25/75 gauge ticks; RFC-4180 CSV escaping in `SolidViewViewModel`; `Wall Thick (m)` binding in `EnvironmentDigitalTwinView`; `BearingStoreService` cache lock; `HistoricalTimelineService` reload sequence guard + `IDisposable`.
- **Launcher & Scripts (`src/StarSensing.Launcher/`, `scripts/`):** `ServiceManager` `_procLock`, safe `ExitCode`, `Interlocked` polling, concurrent `sc.exe` drain; `DiagnosticsService` quoted/JSON/`Bearer` secret redaction; dynamic `ServicePaths.SqlServiceName` & `RefreshPythonPaths()`; safe `SqlSetupService` connection-string & `.env` handling; `PythonSetupService` timeout/concurrent drain; `MainWindow` re-entrancy & active labeled session close prompt; `Publish-Portable.ps1` leak-free staging; `Invoke-DataPurge.ps1` env-var safe Python fallback.

### Added
- 6 `V4RegressionTests` in `src/StarSensing.Python/tests/test_sensing.py` (total: **23/23 Python tests**).
- `docs/V4_TECHNICAL_AUDIT.md` and `docs/V4_UPGRADE_SUMMARY.md`.

## [3.8.2] - 2026-12-26

### Fixed
- **Zero-warning, zero-vulnerability `.NET 10` build:**
  - Pinned `System.Security.Cryptography.Pkcs` to `10.0.16` in `src/StarSensing.Engine/StarSensing.Engine.csproj`, resolving transitive `NU1902`/`NU1903` advisories (`dotnet list --vulnerable` reports no vulnerable packages).
  - Discarded fire-and-forget `Dispatcher.BeginInvoke` tasks in `SolidViewViewModel`, `AreaMapViewModel`, and `SignalMonitorViewModel`, resolving all 3 `CS4014` warnings.

### Documentation
- Updated `docs/PERFORMANCE_BENCHMARKS.md` and `docs/PERFORMANCE_ACCURACY_AUDIT.md` with live SQL Server space/index profiling (`dbo.WiFi_Features` PK fragmentation & unused indexes), rolled-back 25-row insert timing (`6.33 → 3.32 ms`), and measured `ZoneClusterer` KMeans `n_init` inertia trade-off (`n_init=10` kept).

## [3.8.1] - 2026-12-26

### Changed
- **Real Ground-Truth Model Training (`src/StarSensing.Python/train_models.py`):**
  - Switched default `--mode real` to train **strictly from human-labeled sessions** in existing `dbo.Labeled_Sessions` joined to `dbo.WiFi_Features` — refuses to silently fall back to heuristic `WiFi_Features.MotionConfidence` self-labels or synthetic data (exits `2` with actionable guidance when missing).
  - Splits train/test **by whole session** (stratified, zero leakage) and never slides LSTM windows across session boundaries.
  - Uses `binary_crossentropy` with balanced `class_weight` and `EarlyStopping(restore_best_weights=True)`.
  - Runs holdout evaluation (`Rule` vs. `LSTM` vs. `CNN` vs. `Ensemble`) via `evaluation.py` and **only promotes** candidate models from `models/candidates/` to `models/*.keras` when holdout F1 ≥ rule baseline (or `--force`). Writes `models/last_training_report.json`.
  - Skips `zone_model.keras` self-distillation by default (since `dbo.Labeled_Sessions` has room activity labels, not XY coordinates). Legacy modes require explicit `--mode heuristic-legacy`, `--mode synthetic-demo`, or `--train-zone-self`.
- **Control Center (`src/StarSensing.Launcher/`):**
  - Added [LabeledSessionService.cs](src/StarSensing.Launcher/LabeledSessionService.cs) and a **Ground-Truth Session Recorder** in the `Performance & Accuracy` tab (`START SESSION`, `STOP & SAVE`, `Delete`, `Refresh`, per-label coverage summary writing to existing `dbo.Labeled_Sessions`).
  - Updated `PythonSetupService.TrainModelsAsync` to invoke `--mode real`, pass SQL connection string via `STAR_SENSING_CS` process env (never CLI args), and added `Labeled_Sessions` to `SqlSetupService.RequiredTables`.
  - Fixed latent `VerifyModelsAsync` bug (`s.zone_predictor.health_status()` → `s.health_status()`).

### Added
- `RealTrainingTests` (4 unit tests) in `src/StarSensing.Python/tests/test_sensing.py` covering `LABEL_TO_TARGET`, zero-leakage whole-session splits, intra-session LSTM padding, class weights, and empty-session refusal.

## [3.8.0] - 2026-12-26

### Changed & Optimized
- **Python ML Inference & DSP (`src/StarSensing.Python/`):**
  - `zone_predictor.py`: replaced Keras `model.predict(..., verbose=0)` with direct eager forward call `self._keras_model(flat_in, training=False).numpy()[0]` (**`82.85 → 29.77 ms`** median, `2.78×` faster).
  - `server.py`, `spatial_inference.py`: reused `cnn_grid` from `cnn.analyze()` in `spatial.infer_spatial()` to eliminate duplicate 24×24 Gaussian grid construction.
  - `signal_processor.py`: cached 2nd-order Butterworth coefficients via `@functools.lru_cache(maxsize=64)` and added finite-value guards.
  - `feature_extractor.py`: switched `shannon_entropy` to `density=False` with finite filter; replaced `np.corrcoef` allocation with direct centered dot-product Pearson correlation guarded by `denom <= 1e-12` and clamped to `[-1, 1]` (**`DSP+FEAT 34.29 → 15.31 ms`** median, `2.24×` faster).
  - `cnn_heatmap.py`: moved `scipy.ndimage.gaussian_filter` import to module top-level and replaced non-deterministic `hash()` fallback with `hashlib.blake2b`.
  - Verified Python `ProcessBatch` total median latency dropped **`164.42 → 91.26 ms`** (`-44.5%`, `1.80×` faster) and Working Set dropped `395.2 → 380.0 MB` (TF `2.21.0`, 20 APs).
- **Engine & SQL Server (`src/StarSensing.Engine/`):**
  - `appsettings.json`: adjusted `ScanIntervalMs` from `50` to `200` (still ~10× faster than ~2 s OS scan cycle; reduces redundant Wi-Fi polling/allocations ~75%).
  - `SmartMotionDetectorService.cs`: added `3 s` gRPC deadline (`DeadlineExceeded` handling), async `IsPythonPortReachableAsync` (`350 ms` timeout), and lightweight `Interlocked` telemetry counters (`DuplicateBatchesSkipped`, `PythonTimeouts`, `LastPythonRpcMs`, `LastProcessMs`, `LastSqlWriteMs`) logged every 60 processed batches.
  - `SqlServerStoreService.cs`: upgraded `StoreBatchAsync` (`dbo.Measurements`) and `StoreFeaturesAsync` (`dbo.WiFi_Features`) to `SqlBulkCopy` inside the existing transaction when `count >= 4`.
- **Dashboard (`src/StarSensing.Dashboard/`):**
  - `EnvironmentDigitalTwinView.xaml.cs`: added `_sceneDirty` gate on the `33 ms` `DispatcherTimer` to avoid idle SkiaSharp repaints.

### Added
- **Control Center Performance & Accuracy Tab** (`src/StarSensing.Launcher/PerformanceMonitorService.cs`, `MainWindow.xaml/.cs`): 6th Launcher tab displaying per-process CPU%, Working Set RAM, threads, and handles with bounded `240`-sample history, `2 s` poll only while visible, `START`/`STOP BENCHMARK`, secret-redacted `EXPORT REPORT`, and `evaluation.py` reference card.
- **Numerical Stability Regression Tests:** `MathAndBounds_EdgeCasesRemainNumericallyStable` (`tests/StarSensing.Tests/SensingTests.cs`) and `NumericalStabilityTests` (`src/StarSensing.Python/tests/test_sensing.py`).
- **Documentation:** `docs/PERFORMANCE_ACCURACY_AUDIT.md`, `docs/PERFORMANCE_BENCHMARKS.md`, `docs/MATH_ML_ACCURACY_AUDIT.md`.

### Fixed
- Fixed an async initialization race in `EnvironmentDigitalTwinViewModel.InitializeAsync()` where background map loading could clear `_undoStack` after early user edits (guarded with `_userModified`), and updated `EnvironmentDigitalTwinViewModel_UndoRedo_AndHonestDefaults` to `await vm.InitializeAsync()`.

## [3.7.0] - 2026-12-26

### Added
- **Environment Digital Twin** (9th Dashboard workspace at index `8`, keeping `Live Sensing` default at `0` and all 7 original tabs intact):
  - Multi-floor-ready models (`EnvironmentMap`, `EnvironmentFloor`, `EnvironmentWall`, `EnvironmentObject`) and safe atomic JSON persistence (`EnvironmentMapService`) with sanitization, auto-backup on migration, duplicate, export, and non-destructive import.
  - Interactive 2D Floor Plan & 3D Environment SkiaSharp editor (`EnvironmentDigitalTwinView` / `ViewModel`) with `Edit`/`View` separation, wall drawing (`0.25 m` snap), doors/windows/furniture/obstacles, drag-move, numeric resize/rotate, bounded 30-step Undo/Redo, 7 independent layers, `ESTIMATED COVERAGE` (path-loss + wall attenuation hints), probabilistic motion zones (`LOCATION UNCERTAIN`), conservative RF disturbances with manual object association, and shared `TimeRangeReplayBar`.
  - Dark implicit `ComboBox` / `ComboBoxItem` styles in `Themes/DarkTheme.xaml`.
- **Control Center Setup & Configuration Wizard** (extended `src/StarSensing.Launcher/`, 5 tabs):
  - **SQL Server Setup** (`SqlSetupService`, `SecretStore`): instance discovery (`MSSQLSERVER` + `MSSQL$*`), start service with UAC on exit code `5`, Windows Auth (default) & Windows DPAPI-protected SQL Auth (never plaintext in `.env`/`appsettings.json`), connection/permission/table checks, confirmed non-destructive DB/schema init, config sync.
  - **Python ML Setup** (`PythonSetupService`): Python/venv/package/port `5051`/`.keras` model checks, async venv creation, `requirements.txt` install with cancellation, model verification, backup & confirmed training with synthetic-label honesty warning.
  - **Diagnostics** (`DiagnosticsService`): `.NET 10`, OS, Wi-Fi, Location Services, SQL, Python, ports, redacting secrets on copy/export.
  - **Requirements** summary tab showing live non-secret configuration.
- Unit tests: `EnvironmentMapService_AtomicSaveLoadDuplicateImport_AndValidation`, `EnvironmentDigitalTwinViewModel_UndoRedo_AndHonestDefaults`.
- Docs: `docs/ENVIRONMENT_DIGITAL_TWIN.md`, `docs/CONTROL_CENTER_SETUP_WIZARD.md`, updated `PROJECT_GUIDE.md`, `README.md`, `SETUP_REQUIREMENTS.md`.

### Fixed
- Overrode `ToString()` on `SqlInstanceInfo` and `EnvironmentMapSummary` so custom dark `ComboBox` headers display readable labels instead of type strings.
- Formatted `MODERATE ACTIVITY` classification spacing and nudged Digital Twin 2D/3D zone and door/window labels cleanly off geometry lines.

## [3.6.0] - 2026-12-26

### Added
- **STAR_SENSING Control Center** (`src/StarSensing.Launcher`, WPF `.NET 10`, zero extra dependencies):
  - One-click `▶ START ALL` (SQL check → Python ML `:5051` optional → Engine `:5050` → Dashboard) and `■ STOP ALL` (leaves SQL Server untouched).
  - Independent per-service `Start` / `Stop` / `Restart` controls with live status dots (`RUNNING`, `RUNNING (EXT)`, `STOPPED`, `STARTING...`, `NOT FOUND`), PID, and uptime.
  - Bounded live log console (600 lines) with source filters (`All`, `System`, `Python`, `Engine`, `SQL`), `Auto-scroll`, `Copy`, and `Clear`.
  - Auto-detects Dev Repo vs. Portable Bundle and forwards optional `.env` variables; handles SQL Server UAC elevation gracefully.
- Integrated `StarSensing.Launcher` into `StarSensing.slnx` and `scripts/Publish-Portable.ps1` (published to the root of `artifacts/portable/`).
- Updated `README.md` and `PROJECT_GUIDE.md` for `.NET 10`, `Live Sensing` + 7 tabs, `StarSensing.Launcher`, manual/individual execution, automated tests, and CI.

## [3.5.0] - 2026-12-26

### Added
- **Unified Live Sensing Command Center** (`LiveSensingView`, `LiveSensingViewModel`) as the default opening workspace (index `0`) while preserving all 7 existing tabs (`Signal Monitor`, `Heatmap`, `Radar`, `Area Map`, `SolidView`, `Motion`, `Operations`).
- 5 visualization modes (`COMBINED`, `MOTION`, `RF STRENGTH`, `ZONES`, `DISTURBANCES`), Top-20 online AP cap, click-to-inspect AP/zone details, hover tooltips, collapsible 5-group **Live Intelligence Panel**, and synchronized **Activity Timeline** reusing `TimeRangeReplayBar`.
- Centralized runtime config (`DashboardConfig.cs`, `src/StarSensing.Dashboard/appsettings.json`) and Python SQL resolver (`bearing_store.resolve_connection_string`) supporting `STAR_SENSING_CS`, `SQL_CONNECTION_STRING`, and `DASHBOARD_GRPC_URL`.
- Self-contained Windows x64 bundler (`scripts/Publish-Portable.ps1`) and GitHub Actions CI workflow (`.github/workflows/ci.yml`) with `.NET 10` build/test, Python unit tests, and tag/dispatch portable artifact publishing.
- Root `Directory.Build.props` setting solution version to `3.5.0`.
- Unit tests for `LiveSensingViewModel`, `DashboardConfig`, and Python SQL env normalization.
- Documentation: `docs/LIVE_SENSING_V35_IMPLEMENTATION.md`, updated `PROJECT_GUIDE.md`, and updated `SETUP_REQUIREMENTS.md`.

### Fixed
- Removed duplicate stream start on launch in `MainViewModel`.
- Disabled `TimeRangeReplayBar` playback when no SQL frames are loaded (`HasFrames`).
- Fixed `Signal Monitor` RSSI chart `1899` date reset when opened after `Live Sensing` by buffering samples while hidden.
- Wrapped full `ModelHealth` string in the Intelligence Panel and adjusted `N (0°)`/`S` compass offsets for `1366×768` layouts.
