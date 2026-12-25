# Changelog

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
