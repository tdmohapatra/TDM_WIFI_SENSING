# Changelog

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
