# STAR_SENSING v3.8 — Performance Benchmarks

> Only directly measured results are recorded below. Scenarios not yet executed under the restarted v3.8 binaries or without required packages/labels are explicitly marked `NOT VERIFIED`.

---

## 1. Environment

- **OS:** Windows 11 (`10.0.26300`)
- **Runtime:** `.NET SDK 10.0.302` (`Release`), Python `3.11.9` venv, TensorFlow `2.21.0`
- **Models loaded:** `lstm=keras;cnn=keras;zone=keras`
- **SQL Server:** `MSSQLSERVER` (`Running`), `MSSQL$MSSQCDEV2022` (`Stopped`)

---

## 2. Python ML `ProcessBatch` — Verified Before vs. After

- **Harness:** Synthetic 20-AP batch, 5 warmup iterations, 25 timed warm runs, identical input sequence.
- **Changes measured:** `zone_predictor.py` direct forward call (`model(x, training=False)` replacing `model.predict`), `server.py`/`spatial_inference.py` reusing `cnn_grid`, `signal_processor.py` `@lru_cache(64)` Butterworth filter, `feature_extractor.py` `density=False` + direct dot-product Pearson correlation, `cnn_heatmap.py` top-level import + `blake2b`.

| Metric | Baseline (v3.7) | Optimized (v3.8) | Change |
|---|---:|---:|---:|
| Model load time | `3715.4 ms` | `3778.8 ms` | `+1.7%` (noise) |
| Python Working Set | `395.2 MB` | `380.0 MB` | `-15.2 MB` (`-3.8%`) |
| `DSP + Features` (median / p95) | `34.29 ms` / `41.78 ms` | `15.31 ms` / `18.05 ms` | **`-55.4%` (`2.24×` faster)** |
| `LSTM` (median / p95) | `37.00 ms` / `49.08 ms` | `39.05 ms` / `48.43 ms` | within noise |
| `CNN` (median / p95) | `6.07 ms` / `7.81 ms` | `6.73 ms` / `8.47 ms` | within noise |
| `ZONE` (median / p95) | `82.85 ms` / `101.00 ms` | `29.77 ms` / `35.27 ms` | **`-64.1%` (`2.78×` faster)** |
| **Total `ProcessBatch` (median / p95)** | **`164.42 ms` / `202.33 ms`** | **`91.26 ms` / `113.44 ms`** | **`-44.5%` (`1.80×` faster)** |

---

## 3. Running Stack OS Comparison (v3.7.0 Snapshot vs. v3.8.0 Live 2-Min Benchmark)

Captured via `Get-Process` before restart (`v3.7.0`) and exported via the Launcher `Performance & Accuracy` tab (`v3.8.0.0`, `2026-12-26 05:55:16`–`05:57:57`, `240` total samples = `n=60` per process at `2 s` polling):

| Process | v3.7.0 Snapshot WS | v3.8.0 Avg / Peak WS (`n=60`) | v3.8.0 CPU Avg / Peak |
|---|---:|---:|---:|
| `StarSensing.Engine` | `101.5 MB` | `98.3 MB` / `106.1 MB` | `0.1%` / `0.4%` |
| `StarSensing.Dashboard` | `293.5 MB` | `235.5 MB` / `245.7 MB` | `3.2%` / `4.2%` |
| `StarSensing.Launcher` | `159.7 MB` | `180.9 MB` / `188.0 MB` *(Perf tab active)* | `0.3%` / `2.0%` |
| `python` (ML server worker) | `387.5 MB` *(+`4.3 MB` shim)* | `385.9 MB` / `386.0 MB` *(0.1 MB spread)* | `6.6%` / `13.9%` |

*(Working-set deltas on Dashboard also depend on active tab/loaded AP history; Python ML stayed flat within `0.1 MB` across the 2-minute window.)*

---

## 4. Build & Automated Test Verification (v3.8.0)

| Check | Command | Result |
|---|---|---|
| `.NET 10` Solution Build (`Release`) | `dotnet build StarSensing.slnx -c Release --no-restore -p:BaseOutputPath=...` | **0 Errors**, 8 pre-existing warnings (`NU1902`/`NU1903` + `3 × CS4014`), `13.24 s` |
| `.NET 10` xUnit Tests | `dotnet test tests/StarSensing.Tests/StarSensing.Tests.csproj -c Release --no-build` | **11/11 Passed** (`951 ms`) |
| Python Unit Tests | `.\venv\Scripts\python.exe -m unittest discover -s tests -v` | **13/13 Passed** (`3.442 s`) |

---

## 5. Explicitly `NOT VERIFIED` Items

| Item | Reason |
|---|---|
| Engine GC allocs, exact `pyRpc`/`sql`/`proc` batch ms under live traffic | Not yet collected from 60-batch Engine console log summary |
| Live `SqlBulkCopy` insert latency, query/index usage, retention purge duration | Not benchmarked against active SQL Server load yet |
| ONNX Runtime / TFLite comparison vs. TensorFlow `2.21.0` | `onnxruntime`, `tf2onnx`, `tflite_runtime`, `ai_edge_litert` not installed in venv |
| Real-world Precision / Recall / F1 / False alarms per hour / Confusion matrix | Requires independent human-labeled CSV sessions run via `evaluation.py` |
| Multi-hour / 24-hour stability soak test | Only a 2-minute live benchmark (`n=60` per process) has been recorded |
