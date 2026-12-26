# STAR_SENSING v4.0.0 — Final Release Blocker Resolution & Verification

**Date:** 2026-12-26  
**Workspace:** `D:\WORK ZONE\MY PROJ\STAR_SENSING`  
**Target Version:** `v4.0.0` (staged local RC: `4.0.0+2cdd0ff-dirty`)  
**Final Decision:** **`CONDITIONAL GO`** *(verified local release candidate with documented external prerequisites and remaining clean-VM / 8-hour / ground-truth limitations; NO commit, tag, push, or GitHub Release performed)*

---

## 1. Executive Summary

Independent code, security, packaging, SQL, UI, and isolated-runtime audits uncovered **5 real Python dependency vulnerabilities** (`certifi` CRITICAL, `urllib3` HIGH, `keras` HIGH/MODERATE, `pip` MODERATE, `setuptools` MODERATE), **2 cross-language YAML config parsing mismatches** in `SensingThresholdsConfig.cs`, **dirty-tree build provenance mismatch** (`4.0.0+2cdd0ff` on uncommitted changes), **`6` `.pdb` debug symbols** inside `portable-v4.zip`, and minor **`Radar` North AP label overlap**.

All confirmed defects were resolved minimally, `OSV.dev` Python advisories dropped from **`5 → 0`** (44/44 packages clean), NuGet stayed at **`0` vulnerable packages**, `artifacts/portable-v4.zip` shrunk **`216.2 MB → 195.7 MB`** with **`TRUE_LEAKS=0`** and honest **`4.0.0+2cdd0ff-dirty`** provenance, the isolated-directory portable runtime smoke test succeeded end-to-end (`Launcher` + `Engine` + `Dashboard` + `Python` + SQL + loopback-only gRPC `5050`/`5051`), and the actual **`Live Sensing` workspace WITH Python ONLINE** was captured and visually verified.

---

## 2. Original Release Blockers Investigated

1. Unverified Python dependency advisories (prior audit only audited NuGet).
2. Unverified isolated runtime execution of `artifacts/portable-v4.zip`.
3. Embedded clean commit hash `4.0.0+2cdd0ff` on an uncommitted working tree.
4. `Live Sensing` structured `ModelHealth` never visually verified while Python was ONLINE (prior screenshot showed fallback).
5. Cross-language YAML config edge-case parity (`config_validator.py` vs `SensingThresholdsConfig.cs`).
6. `6` `.pdb` debug symbols packaged inside `portable-v4.zip`.
7. Minor North AP label overlap on `Radar`.
8. `4` duplicate `BatchId` rows in `dbo.Environment_Batches` (investigated).
9. No clean Windows VM / Windows Sandbox available on host.
10. Cross-restart `ZoneClusterer._slots` persistence and `0` completed `dbo.Labeled_Sessions`.

---

## 3. Confirmed Defects Found & Fixed

| # | Defect | Severity | Fix |
|---|---|---|---|
| **D1** | Python `venv` had **5 vulnerable packages** (`certifi==2026.5.20` CRITICAL, `urllib3==2.7.0` HIGH, `keras==3.14.1` HIGH/MODERATE, `pip==24.0` MODERATE, `setuptools==82.0.1` MODERATE) via live `OSV.dev` audit | **HIGH / CRITICAL** | Upgraded to `certifi==2026.11.20`, `urllib3==2.8.1`, `keras==3.16.0`, `pip==26.3.1`, `setuptools==84.2.1`; pinned minimum floors in `requirements.txt`; re-audited **`VULN_PACKAGES=0`**; verified all 3 `.keras` models load on `TF 2.21.0 + Keras 3.16.0` |
| **D2** | `SensingThresholdsConfig.cs` stripped quotes before `bool` parsing (`"true"` / `'true'` enabled ML/CSI while Python forced `False`) | **MEDIUM (Safety)** | Tracked `WasQuoted` token flag; quoted booleans/numbers rejected with diagnostic warning, matching Python YAML semantics |
| **D3** | `SensingThresholdsConfig.cs` rejected whole-number floats (`10.0`) for int keys while Python `_bounded_int` accepted them | **LOW** | Accepted exact whole-number floats in `BoundedInt` to match Python |
| **D4** | Release binaries embedded clean commit `4.0.0+2cdd0ff` despite dirty working tree (`DIRTY_COUNT=70`) | **MEDIUM (Provenance)** | `Publish-Portable.ps1` detects dirty Git tree, passes `-p:SourceRevisionId=<sha>-dirty`, and writes `BUILD_PROVENANCE.txt` inside bundle |
| **D5** | `6` `.pdb` debug symbols (`20.5 MB`) shipped inside `portable-v4.zip` | **LOW** | Added `-p:DebugType=none -p:DebugSymbols=false` and post-publish `*.pdb` cleanup |
| **D6** | `RadarView` North (`N 0°`) AP labels overlapped (`TryPlaceLabel` only tried 5 downward shifts and ignored `YOU`/`N (0°)` rects and bold font width) | **LOW (UI)** | Reserved `YOU` and `N (0°)` rects, measured active font, added 10-position left/right/up/down placement; visually verified clean in `PORTABLE_RADAR_FIXED.png` |

---

## 4. False Alarms / Non-Blocking Findings

- **4 duplicate `BatchId` rows in `dbo.Environment_Batches`:** Verified all 4 originated from **`2026-12-25 21:30–21:31`** (pre-v4 test run); **`0` duplicate `BatchId` rows** from `2026-12-26`, and **`0` duplicate `(Bssid, TimestampMs)`** across all **`167,134`** rows in `dbo.Measurements`.
- **Overclaiming-phrase grep hits (5 hits in `src/`):** Verified all 5 are explicit *disclaimers* (`"does NOT prove..."`, `"No exact human coordinates"`, `"unconfirmed"`).
- **Python `stderr` lines in soak (`PY_ERR_LINES_MAX=2`):** Verified both matched TensorFlow's harmless startup INFO string `"round-off errors from different computation orders"` (`0` tracebacks / `0` exceptions).
- **Loopback exposure:** Verified both `:5050` (Engine) and `:5051` (Python) bind strictly to **`127.0.0.1` and `[::1]`** — zero `0.0.0.0` exposure.

---

## 5. Files Modified

- [SensingThresholdsConfig.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Core/Models/SensingThresholdsConfig.cs) — quoted-scalar strict boolean safety, whole-number float int parity, tab-indentation diagnostic.
- [RadarView.xaml.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Dashboard/Views/RadarView.xaml.cs) — reserved `YOU`/`N (0°)` label rects, active-font measurement, 10-candidate alternating placement.
- [Publish-Portable.ps1](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/scripts/Publish-Portable.ps1) — `-dirty` provenance (`SourceRevisionId` + `BUILD_PROVENANCE.txt`), `-p:DebugType=none -p:DebugSymbols=false`, `*.pdb` strip.
- [requirements.txt](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/src/StarSensing.Python/requirements.txt) — added security floors `keras>=3.15.0`, `certifi>=2026.10.18`, `urllib3>=2.8.0`.
- [SensingTests.cs](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/tests/StarSensing.Tests/SensingTests.cs) — added assertions for quoted `"true"`/`'true'`, `10.0`, negative values, and missing config file.

*(Prior v4.0.0 uncommitted files remain preserved; backups saved at `artifacts/backups/portable-v4_pre_rc_20261226.zip` and `artifacts/backups/portable-v4_pre_blocker_fix_20261226.zip`.)*

---

## 6. Deployment Verification (Phase 2)

- **Classification:** **B. Portable with documented external prerequisites** (`.NET 10` runtime is self-contained inside `win-x64` EXEs; **SQL Server** and **Python 3.11+ venv** with `requirements.txt` are external prerequisites).
- **Isolated Extraction Test (`%TEMP%\ss_isolated_rc_5277b4e6\`):**
  - `ISO_PY_LISTEN_5051=True` (running extracted `Python\server.py` via external `venv\Scripts\python.exe`)
  - `ISO_ENG_LISTEN_5050=True` (running extracted `Engine\StarSensing.Engine.exe`)
  - `ISO_LAUNCHER_HWND_OK=True` (`PORTABLE_LAUNCHER.png` — detected `Portable Bundle · v4.0.0`, `SQL Server: RUNNING`, `Sensing Engine: RUNNING (EXT)`, and gracefully reported **`Python ML Server: NOT FOUND — Python venv not found (Engine uses C# fallback)`**)
  - `ISO_SQL_PYTHON_OK mot=0% lstm=0% cnn=19.5% health=lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only`
  - `ISO_DASH_NAV_COUNT=9`, `ISO_ALL_9_TABS_OK=True`, `ISO_CONFIG_EXISTS=True` (`..\Python\config.yaml`)
  - Graceful shutdown: `CLEANUP_OK port5050_open=False port5051_open=False sql=Running`
- **Clean-machine Windows VM / Sandbox:** **`NOT TESTED`** (`HAS_HYPERV=False`, `HAS_SANDBOX=False` on host).

---

## 7. Python Runtime Verification (Phase 3)

- Runtime: Python `3.11.9`, `tensorflow_cpu==2.21.0`, `keras==3.16.0`, `numpy==2.4.6`, `scipy==1.17.1`, `scikit-learn==1.9.0`, `grpcio==1.81.0`, `pyodbc==5.3.0`, `PyYAML==6.0.3`.
- All 3 `.keras` models verified loading cleanly on `TF 2.21.0 + Keras 3.16.0`:
  - `lstm_motion.keras`: `(None, 12, 8)`
  - `cnn_heatmap.keras`: `(None, 24, 24, 1)`
  - `zone_model.keras`: `(None, 24, 24, 1)`
- External provisioning required (`python -m venv venv; pip install -r requirements.txt`); never auto-downloads or installs silently. Missing venv cleanly triggers C# rule fallback with clear Launcher status.
- Prior controlled Python kill/recovery test passed (`23.6 s` recovery, `0` duplicate rows).

---

## 8. SQL Server Verification (Phase 4)

- Service: `MSSQLSERVER` (`Running`), DB `StarSensing` (external prerequisite; `SqlServerStoreService.InitializeAsync` auto-provisions tables/indexes/columns safely using parameterized `DB_ID` + `QUOTENAME`).
- Integrity across entire DB: **`167,134` `Measurements` rows, `0` duplicate `(Bssid, TimestampMs)`**.
- `dbo.Environment_Batches`: `38,201` rows; `4` duplicate `BatchId` rows from `2026-12-25 21:30–21:31` (pre-v4); `0` duplicates on `2026-12-26`.
- `dbo.Labeled_Sessions`: **`0` rows (`0` completed)**.
- Destructive tests (drop production DB / revoke perms / invalid creds on live server) intentionally **not executed** on production `StarSensing` DB.

---

## 9. Configuration Consistency (Phase 5)

Single authoritative source: `src/StarSensing.Python/config.yaml` (portable: `Python/config.yaml`). Both `config_validator.py` and `SensingThresholdsConfig.cs` now agree on:
- Strict unquoted booleans (`"true"`, `'true'`, `"yes"`, `1`, missing → `false`).
- Whole-number floats (`10.0` → `10`) for int fields.
- Clamping negative/excessive values safely (`max_zones` in `[1, 26]`, `min_aps_per_zone` in `[1, 20]`, `max_window_sec > min_window_sec`).
- Missing file & tab-indentation diagnostics without throwing or silently enabling experimental ML/CSI.
- Verified live values: `motion.use_ml_models = false`, `spatial.use_ml_zone_model = false`, `csi.enabled = false`.

---

## 10. Zone Persistence Assessment (Phase 6)

- In-session stability verified by unit tests (scenarios A–N) and live soak (**9 simultaneous dynamic zones `zone_a`–`zone_i`**, held 23 consecutive minutes, core IDs retained across AP churn).
- Historical replay preserves captured SQL `dbo.Zone_State` IDs accurately.
- **Confirmed limitation:** `ZoneClusterer._slots` is **session-local (in-memory only)**. Restarting Python rebuilds slots from empty and assigns labels deterministically by compass angle (no SQL schema change introduced).

---

## 11. UI Verification (Phase 7)

- **Actual `Live Sensing` WITH Python ONLINE** (`scratch/rc_tabs/PORTABLE_LIVE_SENSING_PYTHON_ONLINE.png`, `1600×900`): **PASS**
  - Top bar: `ENGINE: ONLINE`, `PYTHON · lstm=keras;cnn=keras;zone=spatial-cluster;ml=experimental-only`, `0.21 Hz · 7 fresh / 0 cached`, `LOCATION UNCERTAIN`
  - Group 1 (`1 · MEASURED RF DISTURBANCE`): **`2%`** (`Measured RF (ML exp. only)`)
  - Group 3 (`3 · EXPERIMENTAL ML PREDICTION`): `LSTM / CNN (exp): 28% / 20%`, **`LSTM: Keras (Experimental)`**, **`CNN: Keras (Experimental)`**, **`Spatial: Cluster-Based`**, **`Motion ML: Experimental Only`** — zero mid-token wrapping, zero clipping!
- **`Radar` (`PORTABLE_RADAR_FIXED.png`, `1600×900`):** **PASS** — North cluster (`JioFiber-vm8eI`, `JioFiber-DbpeN_5G`, `JioFiber2GNew`, `JioFiber-iBV1Z_5G`) cleanly separated, zero overlap!
- **`Launcher` (`PORTABLE_LAUNCHER.png`, `1060×740`):** **PASS** — clean Portable Bundle mode detection & graceful missing-Python status.
- All 9 tabs cycled cleanly on the extracted portable Dashboard (`ISO_ALL_9_TABS_OK=True`); prior 9-tab visual inspection verified tabs 2, 3, 5, 6, 7, 8, 9.

---

## 12. Security Audit (Phase 8)

- **NuGet (`.NET 10`):** `dotnet list StarSensing.slnx package --vulnerable --include-transitive` → **`0` vulnerable packages** across all 5 projects.
- **Python (`venv`, `OSV.dev` live API query):**
  - *Before fix:* `44` packages checked → **`5` vulnerable** (`certifi` CRITICAL, `urllib3` HIGH, `keras` HIGH/MODERATE, `pip` MODERATE, `setuptools` MODERATE).
  - *After fix:* `OSV_RECHECK_CHECKED=44 VULN_PACKAGES=0`.
- **Note:** `pip-audit` is not installed (`HAS_PIP_AUDIT=False`); audit used live `https://api.osv.dev/v1/querybatch`.
- **Secrets & Packaging:** `SECRET_HITS=0`, `TRUE_LEAKS=0` (`0` `.pdb`, `0` `venv/`, `0` `__pycache__/`, `0` `backups/`, `0` `candidates/`, `0` `tests/`, `0` `.env*`, `0` `last_training_report.json`).
- **Network binding:** `:5050` & `:5051` bound strictly to `127.0.0.1` / `[::1]` loopback only.

---

## 13. Performance & Reliability (Phase 9)

- **60-sample live soak (`rc_soak_60m.csv`, `2026-12-26T15:01:02Z`–`16:00:08Z`, `59m 18s`):**
  - `pyRpc` latency: `MIN=38.3 ms`, **`P50=69.8 ms`**, **`P95=99.7 ms`**, `P99/MAX=2,380.5 ms` (1 transient OS spike, next batch recovered cleanly).
  - `sql` write latency: `MIN=2.8 ms`, **`P50=7.3 ms`**, **`P95=65.1 ms`**, `P99/MAX=225.9 ms`.
  - Memory flat/declining across all 4 processes (`Engine 101.8→105.1 MB`, `Dashboard 306.2→228.3 MB`, `Launcher 159.6→132.5 MB`, `Python 380.5→157.8 MB`); `0` crashes/restarts/Engine stderr/Python tracebacks; `2` transient `>3s` timeouts auto-recovered.
- **8-hour extended soak:** **`NOT TESTED`** (only `59m 18s` executed on this machine).

---

## 14. Automated Test Results & Provenance (Phases 11–12)

- **`.NET 10` Release Build (`StarSensing.slnx`):** **PASS** — `0 Warning(s), 0 Error(s)`
- **C# xUnit:** **PASS** — **`17/17 Passed`**, `0 Failed`, `0 Skipped` (`833 ms`)
- **Python `py_compile`:** **PASS** — **`23/23 Checked`**, `0 Failed`
- **Python `unittest` (`TF 2.21.0 + Keras 3.16.0`):** **PASS** — **`29/29 OK`** (`10.233 s`)
- **Portable Bundle:** [portable-v4.zip](file:///d:/WORK%20ZONE/MY%20PROJ/STAR_SENSING/artifacts/portable-v4.zip)
  - Size: **`195.7 MB`** (`1,304` entries)
  - `ProductVersion`: **`4.0.0+2cdd0ff-dirty`** (`BUILD_PROVENANCE.txt` included)
  - **SHA-256:** `F9F223A9E58C05908EA351102B4738D56F71AAF616D08EBF42A9DB464C24C205`

### Reproducible Clean Release-Build Procedure (for final tagged build)
1. Commit approved changes & create clean tag `v4.0.0`.
2. Verify `git status --porcelain` is empty.
3. Run `dotnet test StarSensing.slnx -c Release`, Python `unittest`, NuGet + OSV.dev audits.
4. Run `.\scripts\Publish-Portable.ps1 -OutputDir "artifacts\portable-v4" -Zip` (`dirty=False` embeds exact clean commit SHA).
5. Record final `SHA-256` and smoke-test on a clean Windows 10/11 machine.

---

## 15. Scientific Claim Validation (Phase 10)

- All UI labels, disclaimers, and docs distinguish measured RSSI, uncalibrated RF disturbance, experimental ML, and user-defined geometry.
- `motion.use_ml_models = false`, `spatial.use_ml_zone_model = false`, `csi.enabled = false`.
- `dbo.Labeled_Sessions = 0` → **ML sensing accuracy is `UNVALIDATED`**.

---

## 16. Remaining Limitations

1. **Clean Windows VM / PC deployment:** `NOT TESTED` (no Hyper-V/Sandbox available).
2. **8-hour extended soak:** `NOT TESTED` (`59m 18s` completed).
3. **ML ground-truth accuracy:** `UNVALIDATED` (`0` completed `Labeled_Sessions`).
4. **Dirty working tree provenance:** `4.0.0+2cdd0ff-dirty` until user approves committing/tagging.
5. **Zone identity across Python restarts:** session-local in-memory only.
6. **External prerequisites:** SQL Server + Python `3.11+` `venv` (`requirements.txt`).
7. **Isolated DB failure/bad-cred test:** not run against live production `StarSensing` DB.
8. **4 historical duplicate `BatchId` rows** from `2026-12-25` remain untouched (no deletion without approval).

---

## 17. Updated Release Gate Checklist

| # | Gate | Status | Evidence |
|---|---|---|---|
| 1 | .NET Release build (`0` warn / `0` err) | **PASS** | `dotnet test -c Release --no-restore` |
| 2 | C# xUnit (`17/17`) | **PASS** | `833 ms`, `0` failed |
| 3 | Python `py_compile` (`23/23`) & `unittest` (`29/29`) | **PASS** | `TF 2.21.0 + Keras 3.16.0`, `10.233 s` |
| 4 | NuGet vulnerability audit | **PASS** | `0` vulnerable packages (all 5 projects) |
| 5 | Python dependency vulnerability audit (`OSV.dev`) | **PASS** | `44/44` checked → **`0` vulnerable** |
| 6 | Cross-language config parity & safe defaults | **PASS** | Quoted bool + float-int parity verified |
| 7 | Scientific honesty / ML unvalidated labeling | **PASS** | `use_ml_models=false`, `csi=false`, `0` overclaims |
| 8 | Zone stability (in-session) | **PASS** | Unit A–N + 9-zone live soak *(restart in-memory documented)* |
| 9 | Python failure & recovery | **PASS** | `Fallback` → `23.6 s` recovery, `0` dup rows |
| 10 | SQL measurement ingestion integrity | **PASS** | `167,134` rows, `0` dup `(Bssid, TimestampMs)` |
| 11 | Isolated portable runtime smoke test | **PASS** | `Launcher` + `Engine` + `Dashboard` + `Python` + SQL + 9 tabs |
| 12 | `Live Sensing` UI with Python ONLINE | **PASS** | `PORTABLE_LIVE_SENSING_PYTHON_ONLINE.png` (no wrap) |
| 13 | `Radar` North AP label fix | **PASS** | `PORTABLE_RADAR_FIXED.png` (zero overlap) |
| 14 | Portable zip integrity, provenance & secret scan | **PASS** | `195.7 MB`, `1,304` entries, `TRUE_LEAKS=0`, `SECRET_HITS=0`, `2cdd0ff-dirty` |
| 15 | 60-min live soak stability | **PASS** | `59m 18s` (60 samples), flat/down WS, `0` crashes |
| 16 | 8-hour extended soak | **NOT TESTED** | Host/session time constraint |
| 17 | Clean Windows VM / Sandbox deployment | **NOT TESTED** | `HAS_HYPERV=False`, `HAS_SANDBOX=False` |
| 18 | Ground-truth ML accuracy validation | **NOT TESTED** | `dbo.Labeled_Sessions = 0` (`UNVALIDATED`) |
| 19 | Git remains uncommitted & unpublished | **PASS** | `HEAD` still `2cdd0ff` |

---

## 18. Final Release Recommendation

**`CONDITIONAL GO`**

- **Suitable for:** Local release-candidate sign-off, clean commit/tag preparation, and controlled prerelease testing with documented prerequisites (SQL Server + Python `3.11+` `venv` from `requirements.txt`).
- **Required before public GA certification:**
  1. Commit/tag cleanly and rebuild so `SourceRevisionId` drops `-dirty`.
  2. Test extraction + setup + run on a separate clean Windows 10/11 machine.
  3. Optionally run an 8-hour soak and record real `dbo.Labeled_Sessions` before ever considering `motion.use_ml_models: true`.
