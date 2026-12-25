# STAR_SENSING V3.5 — Unified Live Sensing Command Center

**Implemented:** 2026-12-26  
**Target stack:** `.NET 10` (`net10.0-windows10.0.19041.0`), WPF, `CommunityToolkit.Mvvm 8.4.2`, `SkiaSharp.Views.WPF 3.119.4`, `ScottPlot.WPF 5.1.58`, optional Python ML gRPC (`:5051`), SQL Server (`StarSensing`).  
**Scope preserved:** Zero changes to `star_sensing.proto`, Python ML algorithms, SQL Server schema, motion confidence formulas, calibration priority, retention windows, or any of the seven existing Dashboard tabs.

---

## 1. Architecture & Navigation Integration

`Live Sensing` is now the **default opening workspace** (`Tag="0"`, `SelectedTabIndex = 0`) in the existing collapsible left navigation rail (`210px` expanded / `64px` collapsed). All seven original tabs remain accessible directly beneath it:

| Index | Group | Workspace |
|---|---|---|
| `0` | `SENSING` | **Live Sensing** *(new V3.5 default)* |
| `1` | `SENSING` | Signal Monitor |
| `2` | `SENSING` | Heatmap |
| `3` | `SENSING` | Radar |
| `4` | `SENSING` | Area Map |
| `5` | `SENSING` | SolidView |
| `6` | `SENSING` | Motion |
| `7` | `UTILITIES` | Operations |

### Top Command Bar (`54px`)
Displays: `STAR_SENSING · <PageTitle>` (`LIVE SENSING` on index `0`), `EngineBadge`, `MlBadge` (Python health or `FALLBACK RULE`), `RateBadge` (measured Hz + fresh/cached counts), `FreshAgeBadge` (`AGE: <1s` / `AGE: Xs` / `AGE: NO DATA`), `LocationBadge` (`LOCATION OK` / `LOCATION UNCERTAIN`), `RF Alerts`, and `UI Clicks` (off by default).

### Files Added / Modified
- **Added:**
  - `src/StarSensing.Dashboard/ViewModels/LiveSensingViewModel.cs`
  - `src/StarSensing.Dashboard/Views/LiveSensingView.xaml`
  - `src/StarSensing.Dashboard/Views/LiveSensingView.xaml.cs`
  - `docs/LIVE_SENSING_V35_IMPLEMENTATION.md`
  - `docs/ui_v35_screenshots/*.png`
- **Modified:**
  - `src/StarSensing.Dashboard/ViewModels/MainViewModel.cs` (added `LiveSensingVM`, `PageTitle`, `FreshAgeBadge`, single `ConnectCommand.Execute(null)` startup, clean `Dispose()`)
  - `src/StarSensing.Dashboard/Views/MainWindow.xaml` (`.cs`) (integrated `Live Sensing` at index `0`, `54px` header, calls `LiveSensingViewControl.Cleanup()` on close)
  - `src/StarSensing.Dashboard/Services/HistoricalTimelineService.cs` (added `HasFrames` + safe dispatcher null check)
  - `src/StarSensing.Dashboard/Controls/TimeRangeReplayBar.xaml` (disabled `Play` when `!HasFrames`, `Pause` when `!IsPlaying`, `Stop` when `!IsHistoricalActive`)
  - `src/StarSensing.Dashboard/Views/SignalMonitorView.xaml.cs` (keeps bounded RSSI buffer populated while hidden and resets empty-chart X axis to `now - 60s .. now` instead of `1899`)
  - `tests/StarSensing.Tests/SensingTests.cs` (added `LiveSensingViewModel_HonestDefaults_CapsTop20Online_AndSwitchesModes`)
  - `PROJECT_GUIDE.md`

---

## 2. UI Layout & Responsive Behavior

- **`1920×1080` (Primary):** Left rail (`210px`), central 3D viewport (`*`), right **Live Intelligence Panel** (`320px`, expanded), bottom **Activity Timeline** (`176px`).
- **`1366×768` (Compact):** `OnRootSizeChanged` auto-collapses the right intelligence panel below `1190px` view width (user can toggle it back anytime with the `Intel` button). Mode pills, layer toggles, and camera buttons sit in `WrapPanel`s; `TimeRangeReplayBar` sits on its own row above the event list so nothing clips or overflows horizontally.
- **Fullscreen:** Collapses both the right intelligence panel and bottom timeline for immersive 3D inspection.

### Five Visualization Modes
1. **`COMBINED`** — AP markers, probabilistic zones, motion intensity surface, RF disturbances.
2. **`MOTION`** — Motion confidence regions, activity intensity, fading inferred trails.
3. **`RF STRENGTH`** — RSSI-derived strength field, calibrated/saved/estimated AP beacons, radial rays.
4. **`ZONES`** — Probabilistic activity zones, AP support count, dashed uncertainty halos.
5. **`DISTURBANCES`** — Persistent RF attenuation memory (`SpatialMemoryStore`) and live disturbance labels.

### Five Intelligence Panel Groups
1. **Motion Intelligence** — Confidence %, trend (`↑ Rising` / `→ Steady` / `↓ Falling`), classification, detection status.
2. **Spatial Activity** — Active zone count, primary zone summary, AP support & uncertainty %, `LOCATION OK` / `LOCATION UNCERTAIN`.
3. **ML Inference** — `Python ML (:5051)` vs `C# Fallback Rule`, LSTM/CNN scores (`N/A` in fallback), stability index, wrapped full `ModelHealth`, model version.
4. **RF Disturbances** — Active / persistent counts, conservative assessment label (`RF DISTURBANCE`, `POSSIBLE OBSTACLE CHANGE`, `PERSISTENT ATTENUATION`, `INSUFFICIENT EVIDENCE`), confidence.
5. **Sensor Health** — Engine state, effective RF sample rate (`Hz` / `calibrating` / `N/A`), last fresh scan, fresh/cached AP counts, data age (`NO DATA` when empty), `NorthOffsetDeg`.

---

## 3. Shared Services & Data Sources

`LiveSensingViewModel` takes **no `GrpcClientService`** and opens **zero additional gRPC streams**. It consumes the single existing instances created by `MainViewModel`:

- `MeasurementStreamService` (`StreamMeasurements`) — live RSSI updates and fresh scan timestamps
- `EnvironmentStreamService` (`StreamEnvironmentState`) — ML scores, zones, disturbances, events, anomalies, source/health, connection state
- `NetworkFilterManager` — master AP list and selection state
- `BearingStoreService` — `RouterBearings` → `location` → deterministic FNV-1a estimate, plus `NorthOffsetDeg` (`0°=N`, `90°=E`)
- `CompassService` — read-only hardware compass status
- `SpatialMemoryStore` (reusing `HeatmapVM.SpatialMemory`) — single shared `spatial-memory.json` instance
- `SensingDataService`, `TimeRangeService`, `HistoricalTimelineService` — synchronized SQL history & replay

### Scientific Integrity & Provenance
- Every surface, tooltip, selection card, and timeline row distinguishes `LIVE`, `HISTORICAL`, `MEASURED`, `ESTIMATED`, `CALIBRATED`, and `UNCERTAIN`.
- Unavailable metrics display `NO DATA`, `N/A`, `LOCATION UNCERTAIN`, or `MODEL UNAVAILABLE` — never fabricated values.
- No fake human silhouettes, no continuous fabricated trajectories, and no solid physical obstacle walls.
- Visual animation runs at ~30 FPS purely for UI responsiveness/pulses; sensing data updates only when fresh RF batches or replay frames arrive.

---

## 4. Rendering Lifecycle & Performance Optimizations

- **Timer gating:** `_renderTimer` (`33 ms` ≈ 30 FPS) runs **only** while `IsVisible == true` and stops immediately when navigating to another tab or closing.
- **Zero per-frame native allocations:** `SKPaint`, `SKFont`, `SKPathEffect`, `SKPath`, `SKSamplingOptions`, radial backdrop `SKShader`, and offscreen `128×128` `SKBitmap`/`SKImage` are cached and reused.
- **Bilinear GPU/CPU smoothing:** `_surfaceImage` is rebuilt only when `SurfaceGrid` or mode changes and drawn via a single affine-transformed `canvas.DrawImage(..., _linearSampling, _surfacePaint)` call.
- **Bounded buffers:**
  - Visible APs capped to **Top 20 Online** (`<= 18s` last seen, strongest RSSI first).
  - `MotionTrails` capped at `360` samples (aged out by `TrailDurationSeconds = 28s`).
  - `TimelineEvents` capped at `120` deduplicated entries.
- **Explicit disposal:** `MainWindow.Closed` invokes `LiveSensingViewControl.Cleanup()` and `MainViewModel.Dispose()` to detach all event handlers and dispose all native Skia objects.

---

## 5. Replay & Activity Timeline Integration

- Reuses `Controls/TimeRangeReplayBar.xaml` bound directly to shared `TimeRangeService` and `HistoricalTimelineService` (`5m`, `15m`, `30m`, `1h`, `24h`).
- `Play` is disabled automatically when `Timeline.HasFrames == false` (e.g., empty range or SQL Server offline).
- Switching to `History` pauses live overwrites, displays `HISTORICAL REPLAY`, queries stored `Motion_Events` (gracefully handling SQL offline with an informative hint), and applies scrubbed/played `ReplayFrame`s to KPIs, zones, disturbances, and the 3D surface.
- Clicking a timeline event selects and highlights its associated zone or AP in the 3D viewport when identifiable.

---

## 6. Build, Test & Visual Verification

### Build & Automated Tests
- `dotnet build StarSensing.slnx -c Release --nologo`: **Succeeded — 0 errors, 10 warnings** (pre-existing `NU1902`/`NU1903` advisories on transitive `System.Security.Cryptography.Pkcs 9.0.13` in `StarSensing.Engine`, plus 3 pre-existing `CS4014` warnings in `SolidViewViewModel`, `AreaMapViewModel`, `SignalMonitorViewModel`).
- `dotnet test tests/StarSensing.Tests -c Release --no-build --verbosity minimal`: **7/7 passed** (`577 ms`), including the new `LiveSensingViewModel_HonestDefaults_CapsTop20Online_AndSwitchesModes` test (verifies `NO DATA`/`N/A` defaults, `Top 20` online AP filtering against offline/weak APs, all 5 mode toggles, AP selection/clear, and `HasFrames == false`).

### Defects Caught & Fixed During Screenshot Inspection
1. **Spurious startup double-connect in `MainViewModel`:** Removed duplicate `_measurementStream.Start` / `_environmentStream.Start` calls after `ConnectCommand.Execute(null)`.
2. **Truncated `Model health` string:** Enabled right-aligned wrapping in Intelligence Panel Group 3 so `lstm=keras;cnn=keras;zone=keras` displays in full.
3. **`1366×768` timeline toolbar crowding:** Placed `TimeRangeReplayBar` on its own dedicated row inside the `176px` timeline panel so all presets and controls remain single-line and readable.
4. **`N (0°)` touching `15 m` ring label at `1366×768`:** Adjusted `N (0°)` vertical offset (`-12f`) and `S` offset (`+14f`).
5. **`Signal Monitor` `1899` chart date reset when opened after `Live Sensing`:** Kept bounded RSSI point buffering active while hidden (skipping hidden plot refreshes) and defaulted X limits to `now - 60s .. now` when `< 2` points exist.

### Live Screenshots (`docs/ui_v35_screenshots/`)
Captured on Windows 11 with live Wi-Fi scanning (`:5050`) and Python ML (`:5051`), cleaned up afterward (`0 stray processes`):
- `live_sensing_combined_1920.png` (`1936×1048`)
- `live_sensing_motion_1920.png` (`1936×1048`)
- `live_sensing_rf_strength_1920.png` (`1936×1048` — earlier pass before minor polish; mode rendering unchanged)
- `live_sensing_zones_1920.png` (`1936×1048`)
- `live_sensing_disturbances_1920.png` (`1936×1048` — earlier pass before minor polish; mode rendering unchanged)
- `live_sensing_combined_1366.png` (`1366×768`)
- `signal_monitor_v35.png` (`1936×1048`)

---

## 7. Known Limitations & Unverified Items

- **Live SQL Server replay/persistence** could not be verified end-to-end because local Windows SQL Server services were stopped during testing; offline handling and disabled playback (`HasFrames == false`) were verified.
- **Initial pre-connect timeline entry:** On launch, `LiveSensingViewModel` records the initial `IsConnected == false` state once (`Engine gRPC disconnected — reconnecting`) immediately before `Engine gRPC stream connected (:5050)` at the same second.
- **Hardware compass sensor** (`CompassService`) and **physical 125–150% DPI scaling** on a high-DPI monitor remain unverified.
- **Existing tabs still using `SignalMonitor` / `AreaMap` legacy paths:** `Live Sensing` reuses the single shared streams cleanly; `Area Map` and `Heatmap` still retain their own existing internal `SpatialMemory`/refresh behavior so no existing tab functionality was altered.
- **Pre-existing dependency warning:** `StarSensing.Engine` pulls `System.Security.Cryptography.Pkcs 9.0.13` transitively (`NU1902`/`NU1903`).
