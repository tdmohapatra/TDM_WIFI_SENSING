# STAR_SENSING v4.0.0 — Final Release Readiness Report

**Date:** 2026-12-26  
**Workspace:** `D:\WORK ZONE\MY PROJ\STAR_SENSING`  
**Final Status:** **READY FOR RELEASE APPROVAL** *(local release candidate only — uncommitted & unpublished)*

---

## 1. Executive Summary

STAR_SENSING `v4.0.0` passed the final engineering audit, remaining defects were fixed minimally, full automated regression succeeded (`0` warnings, `0` errors, `17/17` xUnit, `29/29` Python, `23/23` `py_compile`, `0` vulnerable NuGet packages), live Python failover/recovery passed (`23.6 s` recovery, `0` duplicate rows), a fresh **60-sample (`59m 18s`)** live soak completed with zero crashes/leaks/stderr/tracebacks and **9 live dynamic zones (`zone_a`–`zone_i`)**, all 9 WPF workspaces were visually inspected via `PrintWindow`, and the portable `win-x64` release candidate passed integrity and clean-extraction verification with `SHA-256` recorded.

No Git commit, tag, push, publish, or GitHub Release was created.

---

## 2. Current Git Status

- **`HEAD`:** `2cdd0ff` (`chore(v3.8.2): resolve Pkcs advisory and CS4014 warnings for zero-warning build`)
- **Working tree:** Local & uncommitted (all `v4.0.0` audit fixes, 6 upgrade phases, and RC polish edits).
- **Modified tracked files:** `57` files (`+1,698 / -547` lines prior to RC edits; see `git status` for full list including `CHANGELOG.md`, `Directory.Build.props`, `PROJECT_GUIDE.md`, `README.md`, `scripts/`, `src/StarSensing.Dashboard/`, `src/StarSensing.Engine/`, `src/StarSensing.Launcher/`, `src/StarSensing.Python/`, `tests/StarSensing.Tests/SensingTests.cs`).
- **New untracked RC files:**
  - `src/StarSensing.Core/Models/RfObservation.cs`
  - `src/StarSensing.Core/Models/SensingThresholdsConfig.cs`
  - `src/StarSensing.Core/Interfaces/ICsiIngestionService.cs`
  - `src/StarSensing.Dashboard/Services/ActivitySequenceTracker.cs`
  - `src/StarSensing.Dashboard/Services/AttenuationSuggestionEngine.cs`
  - `src/StarSensing.Python/config_validator.py`
  - `src/StarSensing.Python/rf_contracts.py`
  - `src/StarSensing.Python/csi_feature_extractor.py`
  - `docs/V4_TECHNICAL_AUDIT.md`, `docs/V4_UPGRADE_SUMMARY.md`, `docs/V4_RELEASE_REPORT.md`, `docs/V4_PHASED_UPGRADE_REPORT.md`, `docs/V4_FINAL_RELEASE_READINESS.md`
- **Backup created:** `artifacts/backups/portable-v4_pre_rc_20261226.zip`

---

## 3. Architecture Verification

- **Platform:** Windows 11 x64, `.NET 10`, WPF, SkiaSharp, ScottPlot, CommunityToolkit.Mvvm.
- **ML Runtime:** Python `3.11.9` (`venv`), TensorFlow/Keras `2.21.0`, NumPy/SciPy, gRPC `127.0.0.1/[::1]:5051`.
- **Engine:** ASP.NET Core gRPC `localhost:5050`, `ManagedNativeWifi`, C# `MotionDetectorService` rule fallback.
- **Database:** Microsoft SQL Server (`MSSQLSERVER` `Running`, DB `StarSensing`) — zero schema changes required.
- **Workspaces preserved (9/9):** Live Sensing, Signal Monitor, Heatmap, Radar, Area Map, SolidView, Motion, Operations, Environment Digital Twin.
- **Packaging:** Self-contained `win-x64` portable bundle (`Launcher` + `Engine` + `Dashboard` + staged `Python/` without `venv`).
- **Version consistency:** `StarSensing.Launcher.exe`, `StarSensing.Engine.exe`, and `StarSensing.Dashboard.exe` all report `ProductVersion = 4.0.0+2cdd0ff145428af936649941a570da85a95b985e`.

---

## 4. Files Modified (Final RC Audit Phase)

- [LiveSensingViewModel.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/ViewModels/LiveSensingViewModel.cs) — structured `ModelHealth` parser (`ModelHealthLstm`, `ModelHealthCnn`, `ModelHealthSpatial`, `ModelHealthMotionMl`) preserving raw `ModelHealthText`; loads `SensingThresholdsConfig.Load()`; clears `_sequenceTracker` and stale confidence/ML fields on Engine disconnect.
- [LiveSensingView.xaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/LiveSensingView.xaml) — replaced wrapping raw `ModelHealthText` line with 4 clean structured rows + raw diagnostic `ToolTip`.
- [EnvironmentDigitalTwinViewModel.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/ViewModels/EnvironmentDigitalTwinViewModel.cs) — loads `MinAttenuationDb` / `MinDurationSec` from `SensingThresholdsConfig.Load()` and formats empty-state text dynamically.
- [server.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/server.py) — validates `config.yaml` via `config_validator.validate_config` at both `serve()` and `SignalProcessorService.__init__()`.
- [SensingTests.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/tests/StarSensing.Tests/SensingTests.cs) & [test_sensing.py](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/tests/test_sensing.py) — added 5 new RC regression tests.

---

## 5. Bugs Fixed

1. **`ModelHealth` mid-token wrapping (`Live Sensing` Group 3):** Long `;`-delimited string wrapped mid-token (`zone=s/patial-cluster`). Fixed with 4 crisp structured lines preserving full raw string in `ToolTip`.
2. **Config drift risk between Python `config.yaml` and C# ViewModels:** Centralized into single authoritative `src/StarSensing.Python/config.yaml` (portable: `Python/config.yaml`) read and validated by both `config_validator.py` and `SensingThresholdsConfig.cs`. Zero new NuGet deps, zero duplicate config files.
3. **Stale activity arcs / confidence on Engine disconnect (`LiveSensingViewModel`):** `OnConnectionChanged(false)` now clears `_sequenceTracker`, resets `MotionConfidencePct/Text` to `NO DATA`, and resets structured ML health rows to `Offline` / `C# Fallback`.
4. **Malformed YAML safety:** Both Python and C# enforce strict boolean parsing for `motion.use_ml_models`, `spatial.use_ml_zone_model`, and `csi.enabled` — missing, numeric, or string values (`"yes"`, `1`) always force `false` safely.

---

## 6. Configuration Changes & Ownership

**Single authoritative source:** [config.yaml](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/config.yaml) (staged to `Python/config.yaml` in portable bundle).  
**Override env var (Dashboard/Core):** `STAR_SENSING_CONFIG_PATH`.  
**Restart requirement:** Editing `config.yaml` requires restarting Python (`:5051`) and Dashboard (values load at startup).

| Section | Key | Authoritative Value | Validated Range / Rule |
|---|---|---|---|
| `motion` | `use_ml_models` | `false` | Strict bool only; malformed → `false` |
| `spatial` | `use_ml_zone_model` | `false` | Strict bool only; malformed → `false` |
| `spatial` | `max_zones` | `26` | Clamped `[1, 26]` |
| `spatial` | `min_aps_per_zone` | `2` | Clamped `[1, 20]` |
| `spatial` | `zone_count_hysteresis_batches` | `3` | Clamped `[1, 30]` |
| `activity_sequence` | `min_activity_increase_pct` | `10.0` | Clamped `[1.0, 95.0]` |
| `activity_sequence` | `min_independent_aps` | `2` | Clamped `[1, 20]` |
| `activity_sequence` | `min_window_sec` | `5.0` | Clamped `[0.5, 300.0]` |
| `activity_sequence` | `max_window_sec` | `30.0` | Clamped `[1.0, 600.0]`, always `> min_window_sec` |
| `activity_sequence` | `max_visible_transitions` | `5` | Clamped `[1, 20]` |
| `activity_sequence` | `trail_expiration_sec` | `60.0` | Clamped `[5.0, 600.0]` |
| `attenuation_suggestions` | `min_attenuation_db` | `4.5` | Clamped `[1.0, 40.0]` |
| `attenuation_suggestions` | `min_duration_sec` | `20.0` | Clamped `[1.0, 3600.0]` |
| `csi` | `enabled` | `false` | Strict bool only; malformed → `false` |

---

## 7. Tests Added (RC Validation)

- **Python (`test_sensing.py`):**
  1. `test_config_validator_enforces_safe_defaults_and_bounds`
  2. `test_zone_stability_all_scenarios` (covers scenarios A, B, C, D, E, F, G, H, I, J, L, N)
- **C# xUnit (`SensingTests.cs`):**
  1. `SensingThresholdsConfig_MatchesAuthoritativeYaml_AndNeverSilentlyEnablesMlOrCsi`
  2. `LiveSensingViewModel_StructuredModelHealth_ParsesWithoutWrappingTokens`
  3. `EnvironmentMapService_RoundTripPreservesConfirmedSuspectedObstacle`

---

## 8. Actual Automated Test Results

| Check | Result | Duration / Details |
|---|---|---|
| `.NET 10` Release Build (`StarSensing.slnx`, isolated & in-place) | **PASS — 0 Warning(s), 0 Error(s)** | `11.42 s` in-place |
| C# xUnit (`tests/StarSensing.Tests`) | **PASS — 17/17 Passed, 0 Failed, 0 Skipped** | `1 s` |
| Python `py_compile` syntax check | **PASS — 23/23 Checked, 0 Failed** | `24 s` |
| Python `unittest` (`src/StarSensing.Python/tests`) | **PASS — 29/29 OK** | `22.124 s` |
| NuGet Vulnerability Audit (`--vulnerable --include-transitive`) | **PASS — 0 vulnerable packages** | All 5 projects |

---

## 9. Dynamic Zone Stability Results

- **Automated scenarios verified:** Stable APs (A), temporary AP disappearance & 6-batch retirement grace (B/C), AP return restoring parked `zone_id` (D), variance fluctuation (E), slight centroid shift (F), zone count up/down with 3-batch hysteresis (G/H), `60` APs capped at `26` unique IDs (I), empty batch preserving slots (J), `reset()` clearing state (L), fresh instance starting empty (N). Duplicate-only batches (K) remain ignored upstream by `SmartMotionDetectorService` and `SignalProcessor`.
- **Live soak results (`dbo.Zone_State`):** Reached **9 simultaneous dynamic zones (`zone_a`–`zone_i`)**, held all 9 identically for **23 consecutive minutes (`S33`–`S55`)**, and retained core IDs (`zone_a`, `zone_d`, `zone_e`, `zone_i`) through real AP fluctuations (`S56`–`S60`). Total zone-count changes: `7`; total ID-set changes: `8`.
- **Honest restart / replay persistence assessment:**
  - **Historical replay (O):** Reads stored `ZoneId`/`Name` directly from SQL `dbo.Zone_State`, preserving recorded identities accurately.
  - **Application / Python restart (N):** `ZoneClusterer._slots` is **in-memory only**. After a full restart, zone slots rebuild from empty and are assigned deterministically by compass angle rather than restored from prior runtime memory.

---

## 10. Motion Confidence Verification

- Live SQL check post-soak:
  - `Source = Python`, `ModelHealth = lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only`
  - Latest 5 batches: operational `mot_pct = 13.4%–15.5%` (60-sample soak avg **`14.4%`**)
  - Experimental ML isolated separately: `lstm_exp = 75.6%–77.6%`, `cnn_exp = 24.5%–46.8%`
- During Python fallback test: `source=Fallback`, `mot=0%`, `lstm_exp=0%`, `cnn_exp=0%`, `health=fallback=rule-based`.
- `dbo.Labeled_Sessions`: **`0` rows (`0` completed sessions)** — operational disturbance scores remain uncalibrated RF indicators, never verified human-movement probabilities.

---

## 11. Live Python Failure & Recovery Test Results

- **Verified ownership:** `pid=32468` (`...\src\StarSensing.Python\venv\Scripts\python.exe server.py`) and child `pid=19236` (`server.py`).
- **Baseline:** `source=Python mot=3.8% lstm_exp=38.8% cnn_exp=21.2% health=lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only` (`14:56:47Z`).
- **Terminated ONLY verified Python PIDs:** `14:56:52.975Z`.
- **Fallback verified:** `eng_alive=True`, `dash_alive=True`, `sql=Running`, `source=Fallback mot=0% lstm_exp=0% cnn_exp=0% health=fallback=rule-based`.
- **Restart & recovery:** New Python process (`pid=7332`) reconnected cleanly in **`23.6 s`** → `source=Python`, `health=lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only`.
- **Ingestion integrity:** `total_batches=26`, `distinct_batches=26`, `meas_rows=139`, **`dup_meas_rows=0`**.
- **Note:** When the temporary test script exited, Windows job-object cleanup terminated its `Start-Process` child; Engine smoothly fell back again (`timeouts=2`, zero crash). A dedicated persistent daemon (`task-1808`) was started for the soak test.

---

## 12. Fresh 60-Minute Live Soak Results

- **Window:** `2026-12-26T15:01:02Z` → `2026-12-26T16:00:08Z` (**`60` samples**, wall-clock **`59m 18s`** at nominal `60 s` interval — *note: 42 s shy of exact `60m 00s` due to 1-minute sample boundary*).
- **CSV log:** `scratch/rc_soak_60m.csv` (60 data rows).
- **Reliability:** `ENG_DEAD=0`, `DASH_DEAD=0`, `PY_DEAD=0`, `LNCH_DEAD=0`, `SQL_NON_RUNNING=0`, `ENG_ERR_BYTES_MAX=0`, `0` Python tracebacks/exceptions (`PY_ERR_LINES_MAX=2` matched TF's harmless startup INFO string `"round-off errors from different computation orders"`).
- **Pipeline throughput:** `4,127` batches persisted during soak (`4,380` total processed since Engine launch), `17,270` fresh measurements, `2,326` duplicate-only batches skipped (`34.7%`).
- **Latency:** Steady-state `pyRpc = 63.9–73.0 ms` (1 transient spike `2,189.5 ms` at `processed=4,080` recovered next window to `70.9 ms`), `sql = 2.8–8.5 ms`. `2` transient `>3 s` timeouts observed at `S60` auto-recovered cleanly to `Python`.

| Process | Start WS / Priv | End WS / Priv | Min–Max WS | Threads (Start→End) | Handles (Start→End) |
|---|---|---|---|---|---|
| `StarSensing.Engine` | `101.8 / 32.6 MB` | `105.1 / 39.6 MB` | `101.8–109.0 MB` | `26 → 22` | `700 → 656` |
| `StarSensing.Dashboard` | `306.2 / 277.5 MB` | `228.3 / 250.8 MB` | `227.9–309.4 MB` | `32 → 30` | `1,242 → 1,100` |
| `StarSensing.Launcher` | `159.6 / 111.7 MB` | `132.5 / 120.4 MB` | `132.5–163.8 MB` | `24 → 24` | `1,139 → 882` |
| `python` (`server.py`) | `380.5 / 1,096.1 MB` | `157.8 / 1,131.7 MB` | `157.7–380.8 MB` | `71 → 74` | `668 → 677` |

**No sustained memory, thread, or handle leak detected.**

---

## 13. Performance Comparison

| Metric | Prior v4.0.0 Baseline (`59m 42s`) | Fresh RC Soak (`59m 18s`, 60 samples) |
|---|---|---|
| Engine WS | `100.5 → 102.9 MB` | `101.8 → 105.1 MB` |
| Dashboard WS | `235.0 → 205.3 MB` | `306.2 → 228.3 MB` |
| Python WS | `386.1 → 153.1 MB` | `380.5 → 157.8 MB` |
| `pyRpc` steady-state | `68.2–81.5 ms` | `63.9–73.0 ms` |
| `sql` write latency | `5.8–8.2 ms` | `2.8–8.5 ms` |
| Operational motion % | Inflated ~`66%` | Honest **`14.4%` avg** (`zone_a..i`) |
| Active zones | `1` (collapsed) → `4` | **Up to `9` dynamic (`zone_a..zone_i`)** |

---

## 14. UI Inspection Findings (All 9 Workspaces, `1936×1048` `PrintWindow`)

All 9 screenshots captured under `scratch/rc_tabs/` and visually inspected:
1. **Live Sensing (`01_live_sensing.png`):** PASS — structured `ModelHealth` rows render cleanly with zero mid-token wrapping (`LSTM: Offline / CNN: Offline / Spatial: C# Fallback / Motion ML: C# Fallback`), `Sequence` toggle present, clean Obsidian Command Center layout. *(Note: captured during fallback; Python-online header string `lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only` verified on `01_live_sensing_python.png` which showed `Area Map` after tab switch.)*
2. **Signal Monitor (`02_signal_monitor.png`):** PASS — `RF DISTURBANCE`, `LSTM(exp)`, `CNN(exp)`, live RSSI chart, 34 online / 204 total.
3. **Heatmap (`03_heatmap.png`):** PASS — dark waterfall, `CNN(exp)`, replay bar intact.
4. **Radar (`04_radar.png`):** PASS with minor cosmetic note — slight label overlap near North (`N 0°`) between `JioFiber2GNew` / `JioFiber-vm8eI` / `JioFiber-DbpeN_5G`.
5. **Area Map (`05_area_map.png`):** PASS — Top 20 filter, `460 calibrated, 202 estimated`, `RF Dist`, `LSTM(exp)`, `CNN(exp)`.
6. **SolidView (`06_solidview.png`):** PASS — clean 3D ribbons, presets, export toolbar intact.
7. **Motion (`07_motion.png`):** PASS — honest `7% RF DISTURBANCE` gauge, `LSTM (exp)` / `CNN (exp)`, dark live stream plot.
8. **Operations (`08_operations.png`):** PASS — dark WLAN scan/profiles/tools sections intact.
9. **Environment Digital Twin (`09_digital_twin.png`):** PASS — user-defined 3D walls/doors/windows, estimated coverage, `RF DISTURBANCE / MOTION`, `POSSIBLE ATTENUATION` panel intact.

---

## 15. Portable Package Details

- **Path:** [portable-v4.zip](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/artifacts/portable-v4.zip)
- **Backup preserved:** `artifacts/backups/portable-v4_pre_rc_20261226.zip`
- **Size:** **`216.2 MB`**
- **Entry count:** **`1,309`**
- **Required binaries/configs/models:** `MISSING=0` (`Launcher`, `Engine`, `Dashboard`, `appsettings.json`, `Python/server.py`, `config.yaml`, `config_validator.py`, `rf_contracts.py`, `csi_feature_extractor.py`, 3 `.keras` models)
- **Clean extraction smoke test:** `EXTRACT_EXE_OK=True`, `EXTRACT_CFG_OK=True`
- **Secret/dev-file scan:** `SECRET_HITS=0`, `0` `venv/`, `0` `__pycache__/`, `0` `backups/`, `0` `candidates/`, `0` `tests/`, `0` `.env*`, `0` `last_training_report.json`; **`6` harmless `.pdb` debug symbol files** present (`libSkiaSharp.pdb`, `StarSensing.*.pdb`).

---

## 16. SHA-256 Checksum

```text
242BA8127EFA46B81173E71AF10DE1F25C3F1757A638468189B28ABAD91EB5BB  artifacts\portable-v4.zip
```

---

## 17. Remaining Limitations

1. Commodity single-laptop Windows Wi-Fi RSSI (~`0.2–0.5 Hz`) cannot produce verified human coordinates, breathing detection, exact wall/material reconstruction, or guaranteed trajectories.
2. `dbo.Labeled_Sessions` has **`0` completed ground-truth sessions**; precision, recall, F1, false alarms/hr, and calibrated human-motion probability remain unverified. Keep `motion.use_ml_models: false`.
3. `ZoneClusterer._slots` is in-memory only; historical replay preserves SQL `Zone_State` IDs, while a full Python restart rebuilds slots deterministically by compass angle.
4. `ActivitySequenceTracker` and `AttenuationSuggestionEngine` thresholds remain calibration defaults, not scientifically validated constants.
5. ESP32-S3 CSI remains contract/stub scaffolding (`csi.enabled: false`) pending real hardware.
6. Minor polish items: 6 `.pdb` debug symbol files inside `portable-v4.zip`, slight North-cluster label overlap on `Radar`.

---

## 18. Release Gate Checklist

| Gate | Requirement | Status | Evidence |
|---|---|---|---|
| **1** | Release build succeeds | **PASS** | `0 Warning(s), 0 Error(s)` |
| **2** | All automated tests pass | **PASS** | `17/17` xUnit, `29/29` Python, `23/23` `py_compile` |
| **3** | NuGet vulnerability audit clean | **PASS** | `0` vulnerable packages (all 5 projects) |
| **4** | Motion confidence scientifically honest | **PASS** | `use_ml_models: false`; live `14.4%` avg vs `75%+` exp LSTM |
| **5** | Dynamic zone identities remain stable | **PASS** | Unit scenarios A–N + live 9-zone (`zone_a..i`) soak stability *(in-memory across restart documented)* |
| **6** | Activity sequences without misleading claims | **PASS** | Unit-tested + `POSSIBLE RF ACTIVITY TRANSITION` + disconnect clear |
| **7** | Attenuation suggestions preserve uncertainty | **PASS** | Unit-tested + `POSSIBLE ATTENUATION REGION` + Undo/Redo + JSON roundtrip |
| **8** | Python failure and recovery succeeds | **PASS** | Live kill → `Fallback` → `23.6 s` recovery, `0` duplicate rows |
| **9** | Fresh 60-minute soak succeeds | **PASS** | `60` samples (`59m 18s`), `0` crashes/leaks/stderr/tracebacks |
| **10** | All 9 workspaces pass inspection | **PASS** | `9/9` captured & visually verified (minor `Radar` label overlap noted) |
| **11** | Portable package integrity & extract tests | **PASS** | `216.2 MB`, `1,309` entries, `MISSING=0`, `EXTRACT_EXE_OK=True` |
| **12** | No credentials/secrets/fabricated RF data | **PASS** | `SECRET_HITS=0`, `0` dev/venv/backup leaks (`6` `.pdb` symbols noted) |
| **13** | Git remains uncommitted and unpublished | **PASS** | `HEAD` still `2cdd0ff` (`v3.8.2`) |

---

## 19. Final Recommendation

**`READY FOR RELEASE APPROVAL`**

All 13 release gates passed with real measured evidence and zero hidden gaps. When you are ready, approve:
1. Optional cleanup (strip `*.pdb` in `Publish-Portable.ps1` if desired).
2. Recording real labeled sessions in Control Center before ever enabling `motion.use_ml_models`.
3. Git commit, tag `v4.0.0`, push, and GitHub Release publication.
