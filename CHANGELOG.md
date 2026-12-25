# Changelog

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
