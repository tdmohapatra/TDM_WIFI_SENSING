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

## 4. SQL Server Live Profiling & Rolled-Back Insert Benchmark

Measured against live `localhost/StarSensing` (`MSSQLSERVER` Running):

| Table | Rows | Total / Used Space | Notes |
|---|---:|---:|---|
| `WiFi_Features` | `222,532` (`19,419` batches) | `503.15 MB` total | Clustered PK: `392.07 MB` total / `64.75 MB` used (~83.5% fragmented extents); `IDX_WiFi_Features_Bssid`: `81.88 MB` total, `0` seeks/scans/lookups, `74,483` updates |
| `Measurements` | `89,731` | `80.02 MB` | `IDX_Measurements_Bssid_Timestamp`: `200` seeks; `IDX_Measurements_Timestamp`: `48` seeks |
| `Environment_Batches` | `20,258` | `10.15 MB` | `IDX_Environment_Batches_BatchId`: `0` seeks/scans/lookups, `20,261` updates |
| `Zone_State` | `20,454` | `5.39 MB` | `IDX_Zone_State_Timestamp`: `10` seeks |
| `Labeled_Sessions` | `0` | `0.00 MB` | Empty — ready for real physical recordings |

| Query / Operation | Rows | Latency |
|---|---:|---:|
| `Measurements` (latest) | `500` | `3.01 ms` |
| `WiFi_Features` (latest) | `200` | `2.30 ms` |
| `Zone_State` (latest) | `100` | `1.63 ms` |
| `Motion_Events` (latest) | `30` | `1.58 ms` |
| Rolled-back 25-row `INSERT` (row-by-row vs `fast_executemany`) | `25` | `6.33 ms` → `3.32 ms` (`1.91×` faster; count unchanged `89,731`) |

*(No live indexes were dropped or rebuilt automatically; optional DBA action: `ALTER INDEX ALL ON dbo.WiFi_Features REBUILD` can reclaim ~`400 MB` of unused extents.)*

---

## 5. `ZoneClusterer` KMeans `n_init` Trade-Off (Measured)

| Config (`20 APs × 6 features`, 15 runs) | Median / p95 | Inertia | Decision |
|---|---:|---:|---|
| `n_init=10` (current) | `14.83 ms` / `15.85 ms` | `29.954` | **Kept** — tighter clusters outweigh `~10 ms` on `0.2–0.5 Hz` scans |
| `n_init=3` | `4.89 ms` / `5.10 ms` | `32.586` (`+8.8%` worse) | Rejected |
| `n_init=1` | `2.03 ms` / `2.23 ms` | `34.923` (`+16.6%` worse) | Rejected |

---

## 6. Build & Automated Test Verification

| Check | Command | Result |
|---|---|---|
| NuGet Vulnerability Audit (`StarSensing.Engine`) | `dotnet list src/StarSensing.Engine/StarSensing.Engine.csproj package --include-transitive --vulnerable` | **No vulnerable packages** (`System.Security.Cryptography.Pkcs` pinned to `10.0.16`) |
| `.NET 10` Solution Build (`Release`) | `dotnet build StarSensing.slnx -c Release --no-restore -p:BaseOutputPath=...` | **0 Warnings, 0 Errors** (`17.42 s`) |
| `.NET 10` xUnit Tests | `dotnet test tests/StarSensing.Tests/StarSensing.Tests.csproj -c Release --no-build` | **11/11 Passed** (`810 ms`) |
| Python Unit Tests | `.\venv\Scripts\python.exe -m unittest discover -s tests -v` | **17/17 Passed** (`3.532 s`) |

---

## 7. Explicitly `NOT VERIFIED` Items

| Item | Reason |
|---|---|
| Physical labeled-session accuracy (`evaluation.py` P/R/F1/FA-per-hr) | Requires real room recordings in `dbo.Labeled_Sessions` (currently `0` rows; never fabricated) |
| Engine 60-batch console log timing (`pyRpc`/`sql`/`proc` ms) | Running Engine process is still `3.8.0.0`; restart after full rebuild to observe |
| ONNX Runtime / TFLite comparison vs. TensorFlow `2.21.0` | `onnxruntime`, `tf2onnx`, `tflite_runtime`, `ai_edge_litert` not installed in venv |
| Multi-hour / 24-hour stability soak test | Only a 2-minute live benchmark (`n=60` per process) has been recorded |
| Clean-machine portable zip & SQL Auth login flow | Requires second Windows PC / dedicated SQL login |
