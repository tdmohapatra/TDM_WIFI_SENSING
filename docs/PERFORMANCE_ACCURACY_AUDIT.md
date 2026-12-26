# STAR_SENSING v3.8 — Performance & Accuracy Audit

> Audit date: 2026-12-26. All findings are verified directly in source code; unmeasured runtime scenarios are explicitly marked `NOT VERIFIED`.

---

## 1. Verified Bottlenecks & Fixes Implemented

| Area | File(s) | Bottleneck Found | Fix Implemented | Status |
|---|---|---|---|---|
| **Python ML Inference** | `src/StarSensing.Python/zone_predictor.py` | Called Keras `model.predict(flat_in, verbose=0)` per batch, incurring `tf.data` / callback dispatch overhead (~`82.85 ms` median). | Switched to direct eager forward call `self._keras_model(flat_in, training=False).numpy()[0]`. | **Verified** (`82.85 → 29.77 ms`, `-64.1%`) |
| **Python Grid Duplication** | `src/StarSensing.Python/server.py`, `spatial_inference.py` | `build_activity_grid()` (24×24 + `gaussian_filter`) ran twice per batch (`cnn.analyze` + `zone_model.predict`). | Passed `precomputed_grid=cnn_grid` from `cnn.analyze()` directly into `spatial.infer_spatial()`. | **Verified** (included in total `164.42 → 91.26 ms`) |
| **Python DSP / Features** | `signal_processor.py`, `feature_extractor.py`, `cnn_heatmap.py` | Uncached `butter()`, `np.histogram(density=True)`, `np.corrcoef` 2×2 matrix allocations, inline `scipy.ndimage` import, non-deterministic `hash()`. | Added `@lru_cache(64)` `_cached_butter`, `density=False` + finite guard, direct dot-product Pearson formula, top-level import, deterministic `blake2b`. | **Verified** (`DSP+FEAT 34.29 → 15.31 ms`, `-55.4%`) |
| **Wi-Fi Polling Overhead** | `src/StarSensing.Engine/appsettings.json` | `ScanIntervalMs: 50` polled `NativeWifi.EnumerateBssNetworks` ~20×/s despite Windows caching OS scans for ~2 s (~`0.2–0.5 Hz`). | Raised `ScanIntervalMs` from `50` to `200` (still ~10× faster than OS scan cycle; cuts redundant polling/allocations ~75%). | **Applied** (live scan-loop delta `NOT VERIFIED` until Engine restart) |
| **Engine RPC Health & Telemetry** | `src/StarSensing.Engine/Services/SmartMotionDetectorService.cs` | Unbounded gRPC `ProcessBatchAsync` call; synchronous `connect.Wait(2s)` port check could block threads; no lightweight RPC/SQL latency counters. | Added `3 s` gRPC deadline + `DeadlineExceeded` catch, async `IsPythonPortReachableAsync` (`350 ms` timeout), and `Interlocked` counters (`DuplicateBatchesSkipped`, `PythonTimeouts`, `LastPythonRpcMs`, `LastProcessMs`, `LastSqlWriteMs`) logged every 60 batches. | **Applied** |
| **SQL Write Round-Trips** | `src/StarSensing.Engine/Services/SqlServerStoreService.cs` | `StoreBatchAsync` and `StoreFeaturesAsync` ran row-by-row `ExecuteNonQueryAsync` loops (~50 round-trips/batch for 25 APs). | Switched both to `SqlBulkCopy` inside the existing transaction when `count >= 4`, while keeping `AccessPoints` `MERGE` and skipping duplicate-only rows. | **Applied** (live DB write latency `NOT VERIFIED` on running DB) |
| **Digital Twin Idle Redraws** | `src/StarSensing.Dashboard/Views/EnvironmentDigitalTwinView.xaml.cs` | `33 ms` `DispatcherTimer` invalidated the SkiaSharp canvas continuously while visible even with zero scene changes. | Added `_sceneDirty` gate so idle ticks skip `InvalidateVisual()` when nothing changed. | **Applied** |
| **Control Center Observability** | `src/StarSensing.Launcher/PerformanceMonitorService.cs`, `MainWindow.xaml/.cs` | No live per-process CPU/RAM/thread/handle view or benchmark export in Launcher. | Added `Performance & Accuracy` tab (6th tab) with bounded `240`-sample history, `2 s` poll only when tab is selected, `START`/`STOP BENCHMARK`, secret-redacted `EXPORT REPORT`, and `evaluation.py` reference card. | **Applied** |

---

## 2. Optional Runtimes Checked (Not Installed)

Checked inside `src/StarSensing.Python/venv`:
- `onnxruntime`: `MISSING`
- `tf2onnx`: `MISSING`
- `tflite_runtime`: `MISSING`
- `ai_edge_litert`: `MISSING`
- `psutil`: `MISSING`

Per scope rules (no unnecessary dependencies, no unbenchmarked runtime swap), TensorFlow/Keras `2.21.0` was retained after the direct forward-call optimization reduced total median `ProcessBatch` latency by `44.5%` (`1.80×` faster).

---

## 3. Remaining Opportunities & Known Limitations

1. **Spatial KMeans Fallback (`zone_cluster.py`):** Measured `n_init=10` (`14.83 ms`, inertia `29.954`) vs. `n_init=3` (`4.89 ms`, inertia `32.586`, `+8.8%` worse). **Kept `n_init=10`** since `~10 ms` on a `0.2–0.5 Hz` scan loop does not justify noisier clusters.
2. **Build Warnings & Security Advisory — RESOLVED:** Pinned `System.Security.Cryptography.Pkcs` to `10.0.16` in `StarSensing.Engine.csproj` (**no vulnerable packages**) and discarded fire-and-forget `Dispatcher.BeginInvoke` tasks in `SolidViewViewModel`, `AreaMapViewModel`, and `SignalMonitorViewModel`. Solution now builds with **`0 Warning(s), 0 Error(s)`**.
3. **SQL Server Extent Bloat & Unused Indexes (Observation Only):** Live profiling showed `dbo.WiFi_Features` allocates `392.07 MB` for `64.75 MB` of used PK pages (~83.5% fragmented extents), and `IDX_WiFi_Features_Bssid` (`81.88 MB`, `74,483` updates) + `IDX_Environment_Batches_BatchId` (`20,261` updates) have `0` seeks/scans/lookups. Left untouched automatically; optional manual maintenance is `ALTER INDEX ALL ON dbo.WiFi_Features REBUILD`.
4. **Uncommitted Trained Model Files:** `src/StarSensing.Python/models/*.keras` remain modified locally prior to v3.8 completion (left untouched; do not auto-retrain).
5. **Hardware Limits:** Commodity Windows RSSI (`~0.2–0.5 Hz`) cannot guarantee 100% obstacle/human detection accuracy or sub-second motion FFT detection.
6. **Not Yet Verified Live:** Real labeled-session accuracy (`dbo.Labeled_Sessions` currently has `0` rows), ONNX Runtime comparison, Engine 60-batch log summary post-restart, and multi-hour/24-hour stability soak tests remain `NOT VERIFIED`.
