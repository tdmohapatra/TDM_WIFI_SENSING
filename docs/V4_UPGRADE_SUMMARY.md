# STAR_SENSING v4.0 — Upgrade Summary & Verification Report

> Baseline: `v3.8.2` (`2cdd0ff`) → Target: **`v4.0.0`** | Date: 2026-12-26  
> Companion full audit: [V4_TECHNICAL_AUDIT.md](V4_TECHNICAL_AUDIT.md)

---

## 1. Architecture & Scope Preserved
All 9 Dashboard workspaces (`Live Sensing`, `Signal Monitor`, `Heatmap`, `Radar`, `Area Map`, `SolidView`, `Motion`, `Operations`, `Environment Digital Twin`), `.NET 10`, WPF, SkiaSharp, ScottPlot, SQL Server schema, `star_sensing.proto`, `max(rule, LSTM × 0.85, CNN × 0.75)` ensemble, calibrated bearings, `STOP ALL` safety (never stops SQL Server), and conservative RF disturbance labels were preserved with **zero breaking schema or contract changes**.

---

## 2. Critical & High-Impact Fixes Implemented

### Engine, Core & SQL (`src/StarSensing.Engine/`)
- **`Program.cs`**: Changed `ListenAnyIP(5050)` → `ListenLocalhost(5050)` (prevents exposing unauthenticated cleartext HTTP/2 gRPC on LAN).
- **`SqlServerStoreService.cs`**: Parameterized `DB_ID(@dbName)` + `sp_executesql` `QUOTENAME(@dbName)` (fixes SQL injection); redacted password in init error log.
- **`WiFiScannerService.cs`**: Added `SemaphoreSlim` serialization across `ScanWorker`/`TriggerScan`, per-batch BSSID deduplication (keeps strongest RSSI), cancellation checks, and lazy interface re-enumeration.
- **`SmartMotionDetectorService.cs`**: Always returns early on `batch.FreshCount == 0` (including cold start); re-checks cache and throttle inside `_processLock`; guards `ResetBaselineAsync` and `_recentEvents`; uses `Volatile` for `_motionConfidence`; catches `OperationCanceledException` without falsely disabling Python; trusts Python's `s.MotionConfidence` directly (clamped `[0, 1]`).
- **`MotionDetectorService.cs`**: Snapshot copy from `RecentEvents` under lock, `Volatile` scalar getters, implements `IDisposable`.
- **`GrpcSensingService.cs`**: Uses `IHostApplicationLifetime.ApplicationStopping` for shared RPC/SQL work (disconnecting Dashboard no longer cancels Python or triggers 10 s fallback); replaces `Task.Delay` with timestamp coalescing; passes `context.CancellationToken` to `WriteAsync`; returns `Success = false` when no Wi-Fi adapter is available.

### Python ML & DSP (`src/StarSensing.Python/`)
- **`server.py`**: Added `threading.RLock()` around stateful `ProcessBatch` execution (fixes **P0** `ThreadPoolExecutor(10)` race); binds `127.0.0.1:{port}`; resolves `config.yaml`/`models/` relative to `__file__`; uses `uuid4` for `event_id` and `len(affected_bssids)` for `affected_ap_count`.
- **`signal_processor.py`**: Fixed `defaultdict` leak on `is_dup=True` (prevents fresh AP eviction lock-up after 256 dup BSSIDs); returns `0.0` for unset proto timestamps so `batch_ts` fallback works; enforces strict `nyquist > motion_band_low_hz`; resets `_last_batch_rate_hz = 0.0` on empty fresh rates.
- **`bearing_store.py`**: Full `.NET SqlClient 7.x` → ODBC keyword normalization (`Data Source`, `Initial Catalog`, `Integrated Security`, `User ID`, `Password`, `Trust Server Certificate`, strips `Connect Timeout`); `threading.Lock()`, `try...finally` connection close, 60 s failure backoff, preserves cached bearings on SQL errors, returns dict copy.
- **`anomaly_detector.py`**: Added `max_tracked_bssids=256` LRU eviction, ignores `is_fresh=False` for EMA updates, computes residual with pre-update `mean`.
- **`motion_detector.py`**: Skips stateful baseline/noise-floor/jump updates on `is_fresh=False`; freezes baseline EMA when `|smooth - baseline| >= 4.5 dB` so steady obstacle drops stay visible; gates IsolationForest baseline collection on `subtle_variance`.
- **`disturbance_detector.py`**: Skips duration/score promotion when `is_fresh=False`; uppercases BSSID keys.
- **`lstm_predictor.py`, `cnn_heatmap.py`, `zone_predictor.py`**: Added `predict_proba()[:, 1]` support for `MLPClassifier` sklearn fallback, `np.isfinite` guards against `NaN` propagation, and symmetric polar fallback in `cnn_heatmap.build_activity_grid`.
- **`map_geometry.py`**: Clamps finite RSSI `[-120, 0]` to prevent `OverflowError`; handles `raw_rssi: None`.
- **`evaluation.py`**: Validates labels against `VALID_LABELS`; sums active durations per gap-separated session (`gap > 60 s`) so disjoint holdouts never dilute `false_alarms_per_hour`.
- **`train_models.py`**: Requires both classes + `f1 > 0.0` on holdout before auto-promoting models; uses `val_loss` + `shuffle=True` for `EarlyStopping` when `val_split > 0`; guards `NULL` SQL columns cleanly.

### Dashboard — All 9 Workspaces (`src/StarSensing.Dashboard/`)
- **`WifiOperationsService.cs`**: Switched to `ProcessStartInfo.ArgumentList` (eliminates `netsh` quoting injection); random temp XML filenames; concurrent stdout/stderr reads with `15 s` timeout and process kill.
- **`NetworkOpsViewModel.cs`**: Blocks leading `-` in `SafeHostRegex` (`ping -t` hang); removes unnecessary `ShowProfilePasswordAsync()` call when connecting via saved profile; null-safe `Dispatcher.BeginInvoke`.
- **`CompassService.cs`**: Fixed `GetMethod("GetCurrentReading")` (previously `GetProperty` always returned `null`).
- **`AreaMapView.xaml.cs`**: Fixed **10 unmanaged Skia native leaks** (`SKPathEffect`, `SKMaskFilter`, `SKRoundRect` wrapped in `using` + removed unused paints); fixed inverted zoom-anchor ratio (`oldV / newV`).
- **`AreaMapViewModel.cs`**: Added `CancellationTokenSource` to connected-network loop and reused `WifiOperationsService.GetCurrentConnectionAsync()`.
- **`HeatmapView.xaml.cs`**: Fixed per-frame `SKPathEffect.CreateDash` native leak.
- **`HeatmapViewModel.cs`**: Preserved `Uncertainty`, `IsUncertain`, `StatusLabel`, `SupportingApCount` inside `RecalcZoneDistances()`.
- **`RadarView.xaml.cs`**: Rotated sweep gradient canvas to wrap seamlessly across `0°/360°`.
- **`MotionView.xaml.cs`**: Stepped gauge tick loop by `5` so `25` and `75` labels render.
- **`SolidViewViewModel.cs`**: RFC-4180 CSV escaping for `Ssid`/`Bssid`.
- **`EnvironmentDigitalTwinView.xaml`**: Added explicit `Wall Thick (m)` input bound to `SelThickness`.
- **`BearingStoreService.cs`**: Synchronized `_cache` with `_cacheLock`.
- **`HistoricalTimelineService.cs`**: Added monotonic `_reloadSeq` race guard against stale SQL reloads and implemented `IDisposable` for `_playTimer`.

### Control Center & Scripts (`src/StarSensing.Launcher/`, `scripts/`)
- **`ServiceManager.cs`**: Guarded `_owned`/`_startedAt`/`_transient` with `_procLock`, safe `ExitCode` capture in `Exited`, `volatile bool _disposed`, `Interlocked` `_pollingFlag` + `catch` in `PollAsync`, concurrent stdout/stderr reads in `RunScAsync`, updated label to `WPF v4.0`.
- **`DiagnosticsService.cs`**: Fixed `SecretRegex` to redact quoted passwords, JSON `"password": "..."`, and `Bearer` tokens.
- **`ServicePaths.cs`**: Dynamic `SqlServiceName` getter/setter and `RefreshPythonPaths()`.
- **`SqlSetupService.cs`**: Uses `SqlConnectionStringBuilder` (eliminates connection-string keyword injection) and strips `\r`/`\n` in `UpdateDotEnv`.
- **`PythonSetupService.cs`**: Concurrent stdout/stderr reads + `30 s` timeout in `RunQuickAsync`.
- **`MainWindow.xaml.cs`**: Re-entrancy guard in `RunBusyAsync`, calls `_paths.RefreshPythonPaths()` after venv creation, prompts/saves active `dbo.Labeled_Sessions` recording on window close.
- **`scripts/Publish-Portable.ps1`**: Explicit exclusion rules blocking `venv`, `__pycache__`, `.pytest_cache`, `tests`, `models/backups`, `models/candidates`, `models/last_training_report.json`, `.env*`, `*.pyc`, `*.pyo` (verified: **`STAGED_FILES=29 LEAKED=0`**); replaced `&&` with `;` in `PORTABLE_README.txt`.
- **`scripts/Invoke-DataPurge.ps1`**: Eliminated Python code & ODBC CS injection via environment variables + added `$LASTEXITCODE` check.

---

## 3. Verification Results (Measured — Nothing Invented)

| Check | Result |
|---|---|
| `.NET 10` Solution Build (`StarSensing.slnx`, Release, `artifacts/v4-verify/`) | **`0 Warning(s), 0 Error(s)`** (`12.40 s`) |
| `.NET 10` xUnit Tests (`StarSensing.Tests`) | **`11/11 Passed`** (`762 ms`) |
| NuGet Vulnerability Audit (`StarSensing.Engine`) | **No vulnerable packages** (`System.Security.Cryptography.Pkcs 10.0.16`) |
| Python `compileall` + `unittest` (incl. 6 new `V4RegressionTests`) | **`23/23 Passed`** (`6.545 s`) |
| `Publish-Portable.ps1` Python staging filter | **`STAGED_FILES=29 LEAKED=0`** |
| Python `ProcessBatch` (20 APs, `RLock`, `lstm=keras;cnn=keras;zone=cluster-fallback`) | **`med=112.37 ms`, `p95=135.34 ms`**, `LOAD_MS=5006.2 ms` *(includes `~15 ms` KMeans fallback because `models/zone_model.keras` is absent on disk)* |

---

## 4. Remaining Limitations & Recommended Post-v4.0 Roadmap
- **Physical ground-truth recordings:** `dbo.Labeled_Sessions` has `0` rows; real-world Precision/Recall/F1 remains `NOT VERIFIED` until sessions are recorded and trained via `--mode real`.
- **Hardware ceiling:** Commodity Windows `~0.2–0.5 Hz` RSSI cannot detect breathing, gait FFT (`0.5–3 Hz`), or exact 3D obstacle/human coordinates — add **ESP32-S3 CSI** nodes (`20–100+ Hz` multi-subcarrier) as a future v4.x hardware sensor tier.
- **Unaddressed P2 backlog:** Windows Job Object (`KILL_ON_JOB_CLOSE`) in Launcher, `SqlServerStoreService` per-operation pooled connections + `dbo.WiFi_Features` PK rebuild, `ResetBaseline` RPC in `star_sensing.proto`, pinned `requirements.txt`, Launcher unit test project reference, and `IsActive` tab gating for hidden bitmap rebuilds.
- **Note on `models/`:** `models/zone_model.keras` is currently missing on disk (only `.h5`/`.joblib` LSTM/CNN files are present in `src/StarSensing.Python/models/`; backups exist under `models/backups/`).
