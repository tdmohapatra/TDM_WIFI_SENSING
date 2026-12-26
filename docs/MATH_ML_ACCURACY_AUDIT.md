# STAR_SENSING v3.8 — Mathematical & ML Accuracy Audit

> Scope: Line-by-line audit of formulas implemented across `.NET 10` (`StarSensing.Dashboard`, `StarSensing.Engine`) and Python (`src/StarSensing.Python`). All equations below are extracted directly from source code. No unverified accuracy claims are made.

---

## 1. Formula Inventory & Verification

### 1.1 Log-Distance Path Loss (RSSI → Distance)
- **Files:**
  - `src/StarSensing.Dashboard/Models/SelectableNetwork.cs`
  - `src/StarSensing.Python/map_geometry.py` (`rssi_to_distance_m`)
- **Equation:**
  $$d = 10^{\frac{P_{\text{tx}} - \text{RSSI}}{10 n}}, \quad P_{\text{tx}} = -40\,\text{dBm},\; n = 2.7$$
- **Units:** `RSSI`, `TxPower` in dBm; `n` dimensionless indoor path-loss exponent; `d` in meters.
- **Boundary / Stability Checks:**
  - Monotonic: stronger RSSI (e.g., `-30 dBm`) yields smaller distance (~`0.43 m`); weaker RSSI (`-90 dBm`) yields larger distance (~`71.1 m`).
  - `polar_to_meters` clamps `distance_m >= 0.05` so zero/negative degenerate radii never occur.
- **Unsupported Assumptions:** Single indoor `(TxPower, n)` pair does not model walls, antenna polarization, TX power variation across router models, or multipath fading. **Must remain labeled `ESTIMATED`**, never exact physical coordinates.

### 1.2 Compass Bearings & Ground-Plane Coordinates
- **Files:**
  - `src/StarSensing.Dashboard/Services/BearingStoreService.cs` (`NormalizeDeg`, `PolarToMeters`, `MetersPolarToNormalized`)
  - `src/StarSensing.Python/map_geometry.py` (`stable_hash_bearing`, `polar_to_meters`, `meters_to_normalized`)
- **Equation:**
  $$\theta_{\text{norm}} = ((\theta \bmod 360) + 360) \bmod 360$$
  $$\text{east} = d \sin(\theta_{\text{rad}}), \quad \text{north} = d \cos(\theta_{\text{rad}})$$
  $$(x, y) = \operatorname{clip}\!\left(0.5 + \frac{\text{east}}{2R},\; 0,\; 1\right), \quad \operatorname{clip}\!\left(0.5 + \frac{\text{north}}{2R},\; 0,\; 1\right)$$
- **Convention:** `0° = North (+Y)`, `90° = East (+X)`, clockwise. Fallback bearing uses deterministic FNV-1a (`2166136261`, `16777619`) matching across C# and Python.
- **Check:** Verified in both `.NET` (`MathAndBounds_EdgeCasesRemainNumericallyStable`) and Python (`test_zero_degree_north_bearing_is_preserved`).

### 1.3 Effective Sample Rate & Irregularity Gate
- **File:** `src/StarSensing.Python/signal_processor.py` (`_effective_rate`)
- **Equations:**
  $$\Delta t_i = t_{i+1} - t_i \;\text{for } \Delta t_i > 10^{-4}\,\text{s}$$
  $$f_{\text{eff}} = \frac{1}{\overline{\Delta t}}, \quad \mathrm{CV}_{\Delta t} = \frac{\sigma(\Delta t)}{\overline{\Delta t}}$$
- **Units:** `t` in seconds, `f_eff` in Hz, `CV` dimensionless.
- **Boundary Checks:** Duplicate timestamps (`dt <= 1e-4`) and `< 2` samples return `(0.0, 1.0, False)`. Cached duplicates (`is_duplicate == True`) are never inserted into the rolling history deque.

### 1.4 Butterworth Low-Pass Smoothing
- **File:** `src/StarSensing.Python/signal_processor.py` (`_smooth`)
- **Equation:** 2nd-order digital Butterworth (`butter(2, wn, btype='low')`) with zero-phase `filtfilt` when `len(arr) > 3 * max(len(a), len(b))`, where `wn = min(cutoff, 0.45 * Nyquist) / Nyquist`. Short windows fall back to trailing exponential weights `exp(linspace(-1, 0, N))`.
- **V3.8 Optimization & Safety:** Added `@functools.lru_cache(maxsize=64)` on `_cached_butter(round(wn, 3))` to avoid recomputing filter coefficients per AP per batch, and guarded against non-finite inputs.

### 1.5 FFT & Motion-Band Spectral Energy
- **File:** `src/StarSensing.Python/signal_processor.py` (`_compute_fft`)
- **Equations:** Mean-centered DFT `yf = |fft(x - mean(x))|`, bins `xf = fftfreq(N, d=1/f_eff)`. Motion-band energy sums `yf^2` over `[0.5 Hz, min(3.0 Hz, f_eff/2)]`.
- **Scientific Integrity Gate:** Disabled (`frequency_available = False`) whenever `N < min_fft_samples (6)`, `f_eff < min_fft_rate_hz (1.0 Hz)`, `dt_cv > max_dt_cv (0.35)`, or Nyquist `< 0.5 Hz`. Typical Windows Wi-Fi scans (`0.2–0.5 Hz`) **correctly report FFT unavailable** rather than inventing aliased frequency peaks.

### 1.6 Shannon Entropy & Stability Index
- **File:** `src/StarSensing.Python/feature_extractor.py` (`shannon_entropy`, `stability_index`)
- **Equations:**
  $$H = -\sum_{k} p_k \log_2(p_k + 10^{-12}), \quad p_k = \frac{c_k}{\sum c_j}\; (8\text{ bins})$$
  $$\text{Stability} = \operatorname{clip}\!\left(1 - \frac{\max_i H_i}{3.0},\; 0,\; 1\right)$$
- **V3.8 Fix:** Switched `np.histogram(..., density=False)` (previous code wasted effort dividing by bin width before re-normalizing) and filtered `np.isfinite(values)` to prevent `NaN`/`Inf` from raising histogram exceptions.

### 1.7 Timestamp-Aligned Pearson Cross-Correlation
- **File:** `src/StarSensing.Python/feature_extractor.py` (`compute_cross_correlations`)
- **Equation:** Nearest-neighbor pairing within `tol_sec = 2.5 s` (no interpolation), then:
  $$r = \frac{\sum (a_k - \bar{a})(b_k - \bar{b})}{\sqrt{\sum (a_k - \bar{a})^2 \cdot \sum (b_k - \bar{b})^2}}$$
- **V3.8 Optimization & Guard:** Replaced `np.corrcoef` 2×2 matrix allocation with direct dot-product formula, guarded `denom <= 1e-12` (zero-variance series), checked `np.isfinite(r)`, and clamped `r ∈ [-1, 1]`.

### 1.8 Motion Ensemble, LSTM, CNN, Zones & Disturbances
- **Ensemble Formula (Preserved):**
  `motion_conf = smooth(max(rule_conf, lstm_conf * 0.85, cnn_conf * 0.75))`
  (`src/StarSensing.Python/server.py`).
- **CNN Activity Grid Normalization:** `normalize_activity_grid(grid) = clip(grid / 8.0, 0, 1)` (fixed physical reference scale `ACTIVITY_REF_SCALE = 8.0` so quiet noise never rescales to `1.0`).
- **Fallback Determinism (V3.8 Fix):** In `cnn_heatmap.py`, replaced Python's per-process salted `hash(bssid.upper())` fallback with deterministic `hashlib.blake2b(..., digest_size=4)` so uncalibrated grids remain reproducible across restarts.
- **Zone Uncertainty (`zone_cluster.py`):** Explicitly flags `LOCATION UNCERTAIN` when `supporting_ap_count < 2`, `uncertainty >= 0.6`, or `(calibrated_fraction == 0 and supporting_ap_count < 3)`.
- **Disturbance Labels (`disturbance_detector.py`):** Strictly conservative labels: `STABLE`, `RF DISTURBANCE`, `POSSIBLE OBSTACLE CHANGE`, `PERSISTENT ATTENUATION`, `INSUFFICIENT EVIDENCE`. Never claims exact obstacle shape, material, or coordinates.

---

## 2. Regression Tests Added in v3.8

| Suite | Test | What it verifies |
|---|---|---|
| `.NET` xUnit (`tests/StarSensing.Tests/SensingTests.cs`) | `MathAndBounds_EdgeCasesRemainNumericallyStable` | Path-loss monotonicity (`-30` vs `-90 dBm`), deterministic bearing `[0,360)`, `0°` North polar mapping, extreme normalization clamps |
| Python `unittest` (`src/StarSensing.Python/tests/test_sensing.py`) | `test_zero_variance_nan_and_empty_inputs` | Zero variance, `NaN`/`Inf`, empty arrays return finite `0.0` / `1.0` |
| Python `unittest` | `test_duplicate_timestamps_and_extreme_rssi` | Duplicate timestamps do not divide by zero; extreme RSSI stays finite |
| Python `unittest` | `test_correlation_bounds_and_constant_series` | Constant series yield `0.0`; identical/anti-correlated series stay within `[-1, 1]` |

---

## 3. Real Ground-Truth Training & Evaluation (`train_models.py`, `evaluation.py`)

As of **v3.8.1**, `src/StarSensing.Python/train_models.py` defaults to `--mode real`:
- Reads completed human-labeled windows from existing `dbo.Labeled_Sessions` joined to `dbo.WiFi_Features` (refuses to self-distill `MotionConfidence` or invent synthetic data — exits `2` when missing).
- Uses **whole-session stratified splitting** (`split_sessions_stratified`) so no adjacent batches leak between train and test, and builds LSTM windows strictly within each session.
- Trains with `binary_crossentropy`, balanced `class_weight`, and `EarlyStopping(restore_best_weights=True)`.
- Evaluates `Rule baseline`, `LSTM`, `CNN`, and `Ensemble` on held-out sessions via `evaluation.py`, and **only promotes** candidates from `models/candidates/` to `models/*.keras` when holdout F1 ≥ rule baseline (unless `--force` is passed). Writes `models/last_training_report.json`.
- Skips `zone_model.keras` self-distillation by default (explicit `--train-zone-self` required).

Record real sessions directly in **Control Center → Performance & Accuracy** (`empty_room`, `person_walking`, `person_stationary`, `multiple_people_moving`, `door_open_close`, `furniture_movement`, `wifi_interference`), or evaluate any labeled CSV offline:

```powershell
cd src\StarSensing.Python
.\venv\Scripts\python.exe evaluation.py path\to\labeled_session.csv
```

Outputs: `precision`, `recall`, `f1`, `false_alarms_per_hour`, `mean_detection_latency_ms`, and `confusion_matrix`. Keep training and test sessions strictly disjoint to avoid data leakage.

---

## 4. Physical Limits (Commodity Windows RSSI)

- Commodity Windows `NativeWifi` RSSI scans refresh roughly every `~2 s` (`0.2–0.5 Hz`), limiting bandwidth well below the `0.5–3.0 Hz` human gait band needed for Doppler/FFT signature analysis.
- Single-receiver RSSI cannot uniquely resolve physical 3D obstacle geometry, material composition, or multi-person trajectories. Higher spatial fidelity requires hardware outside this software stack (e.g., CSI-capable NICs, multi-anchor receivers, or UWB/mmWave sensors).
