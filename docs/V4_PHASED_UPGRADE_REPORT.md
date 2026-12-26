# STAR_SENSING v4.0.0 — 7-Phase Upgrade Report

**Date:** 2026-12-26  
**Workspace:** `d:\WORK ZONE\MY PROJ\STAR_SENSING`  
**Git Status:** Local & uncommitted (no commit, tag, push, or release performed).  
**Stack Preserved:** .NET 10, WPF (SkiaSharp, ScottPlot, CommunityToolkit.Mvvm), Python 3.11.9 (`venv`, TF 2.21.0, SciPy), SQL Server (`StarSensing`), gRPC (`:5050` / `:5051`), 9 Dashboard workspaces, Control Center Launcher.

---

## 1. Architecture Changes

| Phase | Change | Key Scientific / Engineering Guarantee |
|---|---|---|
| **1. Motion Confidence Inflation** | Added `motion.use_ml_models: false` default in `config.yaml`. Operational `motion_confidence` uses rule-based RF disturbance scoring when `false`; legacy LSTM/CNN remain active and emitted separately. `ModelHealth` reports `ml=experimental-only` or `ml=ensemble-active`. | Separates **Measured RF Disturbance**, **Experimental ML Prediction**, and **Validated Motion Confidence**. Live gauge dropped from ~66% inflated to real ~5–7% (`avg=7.0%`, `max=15.8%`). |
| **2. Dynamic A–Z Spatial Zones** | Rewrote `zone_cluster.py` for configurable `spatial.max_zones: 26` (`Zone A`–`Zone Z`, `zone_a`–`zone_z`), zone-count hysteresis (`3` batches, `6`-batch grace), persistent ID registry, and Hungarian assignment (`scipy.optimize.linear_sum_assignment`). | Collapsed `zone_model.keras` remains disabled (`spatial.use_ml_zone_model: false`). Verified live **5 balanced dynamic zones (`Zone A`–`Zone E`)** in `dbo.Zone_State`. |
| **3. Cross-Zone RF Activity Sequence** | Added `ActivitySequenceTracker` + fading quadratic Bezier dashed arcs in `Live Sensing` with `Sequence` ON/OFF toggle. Defaults: `≥ 10` pct pt jump, `≥ 2` independent APs, `5–30 s` window, max `5` visible, `60 s` expiry, fresh-only gating. | Explicitly labeled **`POSSIBLE RF ACTIVITY TRANSITION`** — never claims confirmed human trajectories. |
| **4. Environmental Attenuation Suggestions** | Added `AttenuationSuggestionEngine` + translucent dashed overlays and Inspector actions (**Confirm Suspected**, **Evidence**, **Dismiss**) in `Environment Digital Twin`. Defaults: `≥ 4.5 dB` for `≥ 20 s`, fresh observations only. | Explicitly labeled **`POSSIBLE ATTENUATION REGION`**. Confirming adds an editable `EnvironmentObject` tagged unconfirmed (via `PushUndoSnapshot()` so Undo/Redo works). Zero auto-generated walls. |
| **5. Future ESP32-S3 CSI Readiness** | Added schema `v1.0` RF observation contracts (`WindowsRssi` vs `Esp32S3Csi`), `DisabledCsiIngestionService`, `CsiFeatureExtractor` skeleton, and cross-modality runtime guards in both C# and Python. | Disabled by default (`csi.enabled: false`). `20–100 Hz` marked experimental target. Rejects feeding CSI frames into RSSI-trained models. Zero fabricated CSI readings. |
| **6. UI/UX Consistency (9 Workspaces)** | Aligned labels across `Live Sensing`, `Signal Monitor`, `Heatmap`, `Area Map`, `Motion`, and `Environment Digital Twin` (`RF DISTURBANCE`, `LSTM(exp)`, `CNN(exp)`). Preserved Obsidian Command Center theme and all 9 tabs. | Consistent scientific terminology across Python ML and C# fallback paths. |

---

## 2. Files Modified (Phases 1–6)

- [config.yaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/config.yaml) — added `motion.use_ml_models: false`, `spatial` (`max_zones: 26`, `min_aps_per_zone: 2`, `zone_count_hysteresis_batches: 3`), `activity_sequence`, `attenuation_suggestions`, `csi.enabled: false`.
- [server.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/server.py) — gated ML ensemble on `use_ml_motion_models`; emitted `ml=experimental-only` / `ml=ensemble-active`; wired A–Z cluster parameters.
- [zone_cluster.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/zone_cluster.py) — dynamic `1..26` zones with hysteresis and Hungarian identity preservation (`linear_sum_assignment`).
- [spatial_inference.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/spatial_inference.py) — forwarded cluster parameters, bounded `_zone_history` (64 keys), propagated `reset()`.
- [LiveSensingViewModel.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/ViewModels/LiveSensingViewModel.cs) — integrated `ActivitySequenceTracker`, `ShowActivitySequence`, `ConfidenceModeLabel`, replay clear.
- [LiveSensingView.xaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/LiveSensingView.xaml) — renamed Groups 1 & 3, added `Sequence` checkbox toggle and uncalibrated disturbance disclaimer.
- [LiveSensingView.xaml.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/LiveSensingView.xaml.cs) — added `DrawActivitySequences` with cached/disposed `_seqDashEffect` and expanded zone hit buffer to `26`.
- [EnvironmentDigitalTwinViewModel.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/ViewModels/EnvironmentDigitalTwinViewModel.cs) — integrated `AttenuationSuggestionEngine`, confirm/dismiss/evidence commands with Undo/Redo support.
- [EnvironmentDigitalTwinView.xaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/EnvironmentDigitalTwinView.xaml) — added `POSSIBLE ATTENUATION` panel + actions + `RF DISTURBANCE / MOTION` heading.
- [EnvironmentDigitalTwinView.xaml.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/EnvironmentDigitalTwinView.xaml.cs) — rendered translucent dashed `POSSIBLE ATTENUATION REGION` overlays in 2D and 3D.
- [SignalMonitorView.xaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/SignalMonitorView.xaml), [HeatmapView.xaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/HeatmapView.xaml), [AreaMapView.xaml.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/AreaMapView.xaml.cs), [MotionView.xaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/MotionView.xaml), [MotionView.xaml.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/MotionView.xaml.cs) — aligned `RF DISTURBANCE` / `LSTM(exp)` / `CNN(exp)` labels.
- [SensingTests.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/tests/StarSensing.Tests/SensingTests.cs) & [test_sensing.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/tests/test_sensing.py) — added 6 regression unit tests across C# and Python.

*(Earlier v4.0.0 audit fixes remain uncommitted alongside these files; see [V4_UPGRADE_SUMMARY.md](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/docs/V4_UPGRADE_SUMMARY.md) and [V4_RELEASE_REPORT.md](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/docs/V4_RELEASE_REPORT.md).)*

---

## 3. New Files Created

- [ActivitySequenceTracker.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Services/ActivitySequenceTracker.cs)
- [AttenuationSuggestionEngine.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Services/AttenuationSuggestionEngine.cs)
- [RfObservation.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Core/Models/RfObservation.cs)
- [ICsiIngestionService.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Core/Interfaces/ICsiIngestionService.cs)
- [rf_contracts.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/rf_contracts.py)
- [csi_feature_extractor.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/csi_feature_extractor.py)
- [V4_PHASED_UPGRADE_REPORT.md](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/docs/V4_PHASED_UPGRADE_REPORT.md) (this report)

---

## 4. Configuration Changes (`src/StarSensing.Python/config.yaml`)

- `motion.use_ml_models: false`
- `spatial.use_ml_zone_model: false` (preserved)
- `spatial.max_zones: 26`, `spatial.min_aps_per_zone: 2`, `spatial.zone_count_hysteresis_batches: 3`
- `activity_sequence`: `min_activity_increase_pct: 10.0`, `min_independent_aps: 2`, `min_window_sec: 5.0`, `max_window_sec: 30.0`, `max_visible_transitions: 5`, `trail_expiration_sec: 60.0`
- `attenuation_suggestions`: `min_attenuation_db: 4.5`, `min_duration_sec: 20.0`
- `csi.enabled: false`

---

## 5. Database Migration Requirements

**None.** Existing SQL Server schema (`StarSensing`), `dbo.Environment_Batches`, `dbo.Zone_State`, `dbo.Measurements`, `dbo.RouterBearings`, `dbo.MapSettings`, `dbo.Locations`, `dbo.LocationSignals`, and `dbo.Labeled_Sessions` are fully preserved with zero destructive or schema changes. `Zone_State.ZoneId` / `Name` already accept arbitrary strings (`zone_a`–`zone_z`, `Zone A`–`Zone Z`).

---

## 6. Tests Added

- **Python (`test_sensing.py`):**
  1. `test_motion_ml_models_disabled_by_default_prevents_inflation`
  2. `test_dynamic_az_zones_hysteresis_and_hungarian_identity`
  3. `test_csi_contracts_disabled_by_default_and_prevent_cross_modality`
- **C# xUnit (`SensingTests.cs`):**
  1. `ActivitySequenceTracker_EnforcesFreshness_Jump_ApCount_Window_Cap_AndExpiry`
  2. `AttenuationSuggestionEngine_GatesThresholdDuration_ConfirmUndo_AndDismiss`
  3. `CsiReadinessContracts_DefaultDisabled_AndRejectCrossModality`

---

## 7. Actual Test & Verification Results

| Gate | Baseline | Result | Notes |
|---|---|---|---|
| `.NET 10` Release Build (`StarSensing.slnx`) | 0 warn / 0 err | **0 Warning(s), 0 Error(s)** | `12.24 s` |
| xUnit (`tests/StarSensing.Tests`) | 11/11 | **14/14 Passed** | `441 ms` |
| Python unittest (`src/StarSensing.Python/tests`) | 24/24 | **27/27 Passed** | `9.575 s` |
| NuGet Vulnerability Audit (`--include-transitive`) | 0 vulnerable | **0 vulnerable packages** | All 5 projects clean |
| Portable Package (`artifacts/portable-v4.zip`) | 216.1 MB / 0 leaks | **216.1 MB / 1,308 entries / `TRUE_LEAKS=0`** | Self-contained `win-x64` |
| Live SQL Server (`Environment_Batches`, `Measurements`, `Zone_State`) | Active | **164 batches, 617 fresh measurements** | `avg_motion_pct=7.0%`, `max=15.8%`, `avg_lstm_exp=65.6%`, `avg_cnn_exp=30.7%`, `ModelHealth=lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only` |
| Live Dynamic Zones (`dbo.Zone_State`) | 4 zones | **5 balanced zones (`Zone A`–`Zone E`)** | Rows: `180 / 175 / 159 / 159 / 156` |
| All 9 Dashboard Workspaces | 9 tabs | **9/9 cycled via UIA (`RadioButton`) without crash** | Visually inspected `Live Sensing`, `Signal Monitor`, `Motion`, `Environment Digital Twin` via `PrintWindow` |
| Live C# Fallback Re-Kill Test | Verified in prior v4.0.0 run | **NOT RE-RUN** post-Phase 1–6 | Unit test `MotionDetectorService_IgnoresDuplicates_AndUsesHysteresis` passed; `MotionDetectorService` unchanged |
| 60-Minute Live Soak Test | Prior v4.0.0: `59m 42s`, `n=60`, `0` restarts | **NOT RE-RUN** post-Phase 1–6 | Short live run (~4 min) completed cleanly with `0` Engine stderr and `0` Python tracebacks |

---

## 8. Performance Impact

- **Engine Perf Logs (live):**
  - `processed=60, dupSkipped=33, pyRpc=68.2ms, proc=68.2ms, sql=7.1ms, timeouts=0`
  - `processed=120, dupSkipped=64, pyRpc=62.7ms, proc=62.7ms, sql=5.5ms, timeouts=0`
- **Process Resource Snapshot (live post-upgrade):**
  - `python` (PID `13792`): `384.2 MB WS`, `76` threads, `659` handles
  - `StarSensing.Engine` (PID `32672`): `99.1 MB WS`, `18` threads, `646` handles
  - `StarSensing.Dashboard` (PID `21948`): `294.9 MB WS`, `33` threads, `1,210` handles (after cycling all 9 tabs)
  - `StarSensing.Launcher` (PID `28740`): `154.8 MB WS`, `23` threads, `1,002` handles
  - `MSSQLSERVER`: `Running`
- **Overhead:** Negligible. Hungarian assignment (`linear_sum_assignment`) runs on at most `26 × 26` centroids; `ActivitySequenceTracker` and `AttenuationSuggestionEngine` use bounded O(n) in-memory state; SkiaSharp dash path effects are cached and disposed.

---

## 9. Known Limitations

- Single commodity Windows laptop Wi-Fi RSSI (~`0.2–0.5 Hz` effective scan rate) **cannot** deliver verified human coordinates, breathing detection, wall/material reconstruction, or guaranteed trajectory tracking.
- `dbo.Labeled_Sessions` currently contains **0 completed ground-truth sessions**; therefore precision, recall, F1, false alarms/hr, and validated motion probability are **NOT VERIFIED**.
- `ActivitySequenceTracker` (`10` pct pts, `2` APs, `5–30 s`, max `5`, `60 s`) and `AttenuationSuggestionEngine` (`4.5 dB`, `20 s`) use **calibration defaults**, not scientifically validated constants.
- ESP32-S3 CSI support is contract/interface scaffolding only; real subcarrier processing requires physical hardware and real measurements.

---

## 10. Remaining Risks

- **Cosmetic:** In `Live Sensing` Group 3, the long semicolon-delimited `ModelHealth` string wraps mid-token (`zone=s/patial-cluster`).
- **Config Coupling:** Dashboard `ActivitySequenceTracker` and `AttenuationSuggestionEngine` defaults match `config.yaml`, though they are currently instantiated in C# rather than parsed directly from YAML.
- **Validation Gap:** Fresh post-Phase-1–6 60-minute soak and live Python-kill fallback test were not re-executed during this session.

---

## 11. Release-Readiness Assessment

**READY FOR USER REVIEW / STAGED LOCAL RELEASE (PENDING APPROVAL):**
- All 7 phased engineering goals are implemented, built (`0` warnings / `0` errors), unit-tested (`14/14` xUnit, `27/27` Python), vulnerability-scanned (`0` vulnerable packages), packaged (`artifacts/portable-v4.zip`, `TRUE_LEAKS=0`), and live-verified with real Wi-Fi RF data (`5` dynamic zones, uninflated `7.0%` average disturbance vs `65.6%`/`30.7%` experimental ML).
- **Recommended next steps before publishing:**
  1. Record real labeled ground-truth sessions (`empty_room`, `person_walking`, `wifi_interference`, etc.) in Control Center before ever flipping `motion.use_ml_models: true`.
  2. Optionally run a fresh 60-minute soak test on the updated build.
  3. Approve Git commit / tag / push / GitHub Release when ready.
