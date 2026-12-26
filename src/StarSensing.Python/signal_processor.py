"""Timestamp-aware, freshness-strict Wi-Fi RSSI signal processor.

- Never treats cached duplicate readings as independent fresh RF samples.
- Never invents/interpolates missing intermediate samples.
- Computes actual effective sampling frequency from real fresh timestamps.
- Disables FFT motion-band outputs when the effective sampling rate violates Nyquist
  or sample spacing is too irregular.
"""

from __future__ import annotations

import collections
import functools
import logging
import time
import numpy as np
from scipy.fft import fft, fftfreq
from scipy.signal import butter, filtfilt


@functools.lru_cache(maxsize=64)
def _cached_butter(wn_rounded: float):
    return butter(2, wn_rounded, btype="low", analog=False)


def _proto_timestamp_sec(ts_msg) -> float:
    if ts_msg is None:
        return 0.0
    sec = getattr(ts_msg, "seconds", 0)
    nanos = getattr(ts_msg, "nanos", 0)
    val = float(sec) + float(nanos) * 1e-9
    return val if val > 0 else 0.0


class SignalProcessor:
    def __init__(
        self,
        window_size: int = 12,
        cutoff_frequency: float = 0.2,
        sample_rate: float = 0.5,
        min_samples: int = 4,
        min_fft_samples: int = 6,
        min_fft_rate_hz: float = 1.0,
        max_dt_cv: float = 0.35,
        motion_band_low_hz: float = 0.5,
        motion_band_high_hz: float = 3.0,
        max_gap_sec: float = 15.0,
        max_tracked_bssids: int = 256,
    ):
        self.window_size = max(4, int(window_size))
        self.sample_rate = max(0.05, float(sample_rate))
        self.cutoff_frequency = float(cutoff_frequency)
        self.min_samples = max(2, int(min_samples))
        self.min_fft_samples = max(4, int(min_fft_samples))
        self.min_fft_rate_hz = float(min_fft_rate_hz)
        self.max_dt_cv = float(max_dt_cv)
        self.motion_band_low_hz = float(motion_band_low_hz)
        self.motion_band_high_hz = float(motion_band_high_hz)
        self.max_gap_sec = float(max_gap_sec)
        self.max_tracked_bssids = max(16, int(max_tracked_bssids))

        # Per-BSSID deque of (timestamp_s, rssi_dbm) fresh observations only.
        self.history: dict[str, collections.deque[tuple[float, float]]] = collections.defaultdict(
            lambda: collections.deque(maxlen=self.window_size)
        )
        self.last_seen: dict[str, float] = {}
        self._last_batch_rate_hz: float = 0.0
        self.logger = logging.getLogger(__name__)

    def _evict_if_needed(self) -> None:
        if len(self.history) <= self.max_tracked_bssids:
            return
        oldest = min(self.last_seen.items(), key=lambda kv: kv[1])[0]
        self.history.pop(oldest, None)
        self.last_seen.pop(oldest, None)

    @staticmethod
    def _effective_rate(times: np.ndarray) -> tuple[float, float, bool]:
        """Return (effective_hz, dt_cv, has_valid_spacing)."""
        if len(times) < 2:
            return 0.0, 1.0, False
        dts = np.diff(times)
        valid = dts > 1e-4
        if not np.any(valid):
            return 0.0, 1.0, False
        dts = dts[valid]
        mean_dt = float(np.mean(dts))
        if mean_dt <= 1e-4:
            return 0.0, 1.0, False
        rate = 1.0 / mean_dt
        cv = float(np.std(dts) / mean_dt) if len(dts) > 1 else 0.0
        return rate, cv, True

    def _smooth(self, arr: np.ndarray, eff_rate_hz: float) -> float:
        mean_val = float(np.mean(arr))
        if len(arr) < 6 or eff_rate_hz <= 0.0:
            # Short or low-rate windows: light trailing exponential average avoids ringing.
            weights = np.exp(np.linspace(-1.0, 0.0, len(arr)))
            return float(np.sum(arr * weights) / np.sum(weights))
        nyquist = 0.5 * eff_rate_hz
        cutoff = min(self.cutoff_frequency, nyquist * 0.45)
        wn = cutoff / nyquist
        if wn <= 0.01 or wn >= 0.99:
            return mean_val
        try:
            b, a = _cached_butter(round(wn, 3))
            padlen = 3 * max(len(a), len(b))
            if len(arr) > padlen:
                return float(filtfilt(b, a, arr)[-1])
        except Exception:
            pass
        return mean_val

    def _compute_fft(
        self, arr: np.ndarray, eff_rate_hz: float, dt_cv: float
    ) -> tuple[bool, float, float, list[float], list[float]]:
        """Compute FFT only when sampling rate and regularity satisfy Nyquist."""
        if (
            len(arr) < self.min_fft_samples
            or eff_rate_hz < self.min_fft_rate_hz
            or dt_cv > self.max_dt_cv
        ):
            return False, 0.0, 0.0, [], []

        nyquist = 0.5 * eff_rate_hz
        # Motion band requires strictly greater than lower-edge Nyquist coverage.
        if nyquist <= self.motion_band_low_hz:
            return False, 0.0, 0.0, [], []

        n = len(arr)
        centered = arr - np.mean(arr)
        yf = np.abs(fft(centered))
        xf = fftfreq(n, d=1.0 / eff_rate_hz)

        pos = xf > 0
        if not np.any(pos):
            return False, 0.0, 0.0, [], []

        freqs = xf[pos]
        mags = yf[pos]
        dom_freq = float(freqs[np.argmax(mags)])
        band_hi = min(self.motion_band_high_hz, nyquist)
        in_band = (freqs >= self.motion_band_low_hz) & (freqs <= band_hi)
        spectral_energy = float(np.sum(mags[in_band] ** 2)) if np.any(in_band) else 0.0
        return True, dom_freq, spectral_energy, mags.tolist(), freqs.tolist()

    def process_batch(self, batch) -> list[dict]:
        """Process a MeasurementBatch proto, ignoring duplicate cached reads."""
        processed_signals: list[dict] = []
        fresh_rates: list[float] = []
        batch_ts = _proto_timestamp_sec(getattr(batch, "timestamp", None)) or time.time()

        for m in batch.measurements:
            is_dup = bool(getattr(m, "is_duplicate", False))
            m_ts = _proto_timestamp_sec(getattr(m, "timestamp", None))
            if m_ts <= 0:
                m_ts = batch_ts

            bssid = m.bssid.upper()
            hist = self.history.get(bssid)

            if not is_dup:
                if hist is None:
                    hist = collections.deque(maxlen=self.window_size)
                    self.history[bssid] = hist
                # Avoid inserting strictly non-increasing duplicate timestamps.
                if hist and m_ts < hist[-1][0]:
                    m_ts = hist[-1][0]
                if not hist or m_ts > hist[-1][0] or float(m.rssi_dbm) != hist[-1][1]:
                    if hist and (m_ts - hist[-1][0]) > self.max_gap_sec:
                        # Long dropout gap: restart fresh window instead of bridging stale data.
                        hist.clear()
                    hist.append((m_ts, float(m.rssi_dbm)))
                    self.last_seen[bssid] = m_ts
                    self._evict_if_needed()

            if hist is None or len(hist) < self.min_samples:
                continue

            times = np.array([p[0] for p in hist], dtype=np.float64)
            arr = np.array([p[1] for p in hist], dtype=np.float64)
            if not (np.all(np.isfinite(times)) and np.all(np.isfinite(arr))):
                continue

            eff_rate, dt_cv, has_spacing = self._effective_rate(times)
            if has_spacing and eff_rate > 0 and not is_dup:
                fresh_rates.append(eff_rate)

            mean_val = float(np.mean(arr))
            variance = float(np.var(arr))
            std_dev = float(np.std(arr))
            smoothed = self._smooth(arr, eff_rate)

            elapsed = float(times[-1] - times[0])
            change_rate = float((arr[-1] - arr[0]) / elapsed) if elapsed > 0.05 else 0.0

            freq_ok, dom_freq, spec_energy, fft_mags, fft_freqs = self._compute_fft(
                arr, eff_rate, dt_cv
            )

            processed_signals.append({
                "bssid": bssid,
                "ssid": m.ssid,
                "raw_rssi": int(m.rssi_dbm),
                "smoothed_rssi": float(smoothed),
                "variance": variance,
                "std_dev": std_dev,
                "change_rate": change_rate,
                "dominant_frequency": dom_freq,
                "spectral_energy": spec_energy,
                "fft_magnitudes": fft_mags,
                "fft_frequencies": fft_freqs,
                "is_fresh": not is_dup,
                "effective_sample_rate_hz": float(eff_rate),
                "frequency_available": bool(freq_ok),
                "_history": arr,
                "_timestamps": times,
            })

        if fresh_rates:
            self._last_batch_rate_hz = float(np.median(fresh_rates))
        else:
            self._last_batch_rate_hz = 0.0
        return processed_signals

    @property
    def last_batch_rate_hz(self) -> float:
        return self._last_batch_rate_hz
