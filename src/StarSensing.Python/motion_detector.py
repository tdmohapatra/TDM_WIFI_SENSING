"""Adaptive RSSI motion detector with baseline calibration, noise-floor estimation,
multi-AP corroboration, false-positive suppression, confidence smoothing, and hysteresis.
"""

from __future__ import annotations

import logging
import time
import numpy as np
from sklearn.ensemble import IsolationForest


class MotionDetector:
    def __init__(
        self,
        enter_threshold: float = 0.45,
        exit_threshold: float = 0.25,
        min_on_batches: int = 2,
        min_off_batches: int = 3,
        subtle_variance: float = 1.5,
        movement_variance: float = 3.0,
        high_variance: float = 6.0,
        min_noise_floor_var: float = 0.25,
        max_tracked_bssids: int = 256,
    ):
        self.logger = logging.getLogger(__name__)
        self.enter_threshold = float(enter_threshold)
        self.exit_threshold = float(exit_threshold)
        self.min_on_batches = max(1, int(min_on_batches))
        self.min_off_batches = max(1, int(min_off_batches))
        self.subtle_variance = float(subtle_variance)
        self.movement_variance = float(movement_variance)
        self.high_variance = float(high_variance)
        self.min_noise_floor_var = float(min_noise_floor_var)
        self.max_tracked_bssids = max(16, int(max_tracked_bssids))

        self.iso_forest = IsolationForest(contamination=0.08, random_state=42)
        self.is_trained = False
        self.baseline_features: list[np.ndarray] = []

        # Per-BSSID adaptive state: baseline RSSI, noise floor, last raw RSSI.
        self._ap_state: dict[str, dict] = {}

        # Hysteresis & smoothing state.
        self._smoothed_confidence: float = 0.0
        self._motion_active: bool = False
        self._on_streak: int = 0
        self._off_streak: int = 0
        self._event_started_at: float | None = None

    @property
    def motion_active(self) -> bool:
        return self._motion_active

    def extract_features(self, signals: list[dict]) -> np.ndarray | None:
        if not signals:
            return None
        variances = [s["variance"] for s in signals]
        entropies = [s.get("entropy", 0.0) for s in signals]
        energies = [s["spectral_energy"] if s.get("frequency_available", False) else 0.0 for s in signals]
        correlations = [s.get("cross_correlation", 0.0) for s in signals]
        return np.array([
            float(np.mean(variances)),
            float(np.max(variances)),
            float(np.mean(entropies)),
            float(np.max(entropies)),
            float(np.mean(energies)),
            float(np.max(energies)),
            float(np.mean(correlations)) if correlations else 0.0,
            float(len(signals)),
        ], dtype=float)

    def _update_ap_baselines(self, signals: list[dict], now_s: float) -> tuple[int, float]:
        elevated_aps = 0
        max_jump = 0.0

        for s in signals:
            bssid = s["bssid"]
            raw = float(s.get("raw_rssi", -70))
            smooth = float(s.get("smoothed_rssi", raw))
            var = float(s.get("variance", 0.0))

            st = self._ap_state.get(bssid)
            if st is None:
                if len(self._ap_state) >= self.max_tracked_bssids:
                    oldest = min(self._ap_state.items(), key=lambda kv: kv[1]["seen"])[0]
                    self._ap_state.pop(oldest, None)
                st = {
                    "baseline": smooth,
                    "noise_var": max(self.min_noise_floor_var, min(var, self.subtle_variance)),
                    "last_raw": raw,
                    "seen": now_s,
                }
                self._ap_state[bssid] = st

            if not s.get("is_fresh", True):
                s["baseline_rssi"] = float(st["baseline"])
                s["baseline_delta"] = float(smooth - st["baseline"])
                s["noise_floor_var"] = float(max(self.min_noise_floor_var, st["noise_var"]))
                s["motion_confidence"] = float(s.get("motion_confidence", 0.0))
                continue

            jump = abs(raw - st["last_raw"])
            max_jump = max(max_jump, jump)
            st["last_raw"] = raw
            st["seen"] = now_s

            # Adapt baseline & noise floor only during quiet, un-attenuated intervals so
            # persistent obstacle drops (>=4.5 dB) are not silently absorbed into the baseline.
            raw_delta = abs(smooth - st["baseline"])
            if not self._motion_active and var <= self.subtle_variance and raw_delta < 4.5:
                st["baseline"] = 0.92 * st["baseline"] + 0.08 * smooth
                quiet_var = max(self.min_noise_floor_var, var)
                st["noise_var"] = 0.92 * st["noise_var"] + 0.08 * quiet_var

            noise_var = max(self.min_noise_floor_var, st["noise_var"])
            snr_ratio = var / noise_var
            baseline_delta = smooth - st["baseline"]

            # Per-AP conservative motion confidence.
            if var > self.high_variance:
                ap_var_score = 1.0
            elif var > self.movement_variance:
                ap_var_score = 0.7
            elif var > self.subtle_variance:
                ap_var_score = 0.35
            else:
                ap_var_score = min(0.25, var / max(0.1, self.subtle_variance) * 0.25)

            ap_snr_score = float(np.clip((snr_ratio - 1.5) / 10.0, 0.0, 0.85))
            ap_jump_score = 0.65 if jump >= 8.0 else (0.35 if jump >= 5.0 else 0.0)
            ap_conf = float(np.clip(max(ap_var_score, ap_snr_score, ap_jump_score), 0.0, 1.0))

            s["baseline_rssi"] = float(st["baseline"])
            s["baseline_delta"] = float(baseline_delta)
            s["noise_floor_var"] = float(noise_var)
            s["motion_confidence"] = ap_conf

            if var > self.subtle_variance or jump >= 6.0:
                elevated_aps += 1

        return elevated_aps, max_jump

    def detect_motion(self, processed_signals: list[dict], now_s: float | None = None) -> tuple[float, list[dict]]:
        now = time.time() if now_s is None else float(now_s)
        features = self.extract_features(processed_signals)
        if features is None:
            return self._smoothed_confidence, []

        elevated_aps, max_jump = self._update_ap_baselines(processed_signals, now)

        # Fit IsolationForest strictly on calm baseline windows when enough are collected.
        max_var = float(max(s["variance"] for s in processed_signals))
        if not self._motion_active and max_var <= self.subtle_variance:
            self.baseline_features.append(features)
            if len(self.baseline_features) > 120:
                self.baseline_features.pop(0)
            if len(self.baseline_features) >= 25 and not self.is_trained:
                try:
                    self.iso_forest.fit(np.vstack(self.baseline_features))
                    self.is_trained = True
                except Exception as ex:
                    self.logger.debug("IsolationForest fit failed: %s", ex)

        iso_conf = 0.0
        if self.is_trained:
            try:
                anomaly_score = float(self.iso_forest.score_samples(features.reshape(1, -1))[0])
                if anomaly_score < -0.55:
                    iso_conf = float(min(1.0, (-anomaly_score - 0.5) * 2.0))
            except Exception:
                iso_conf = 0.0

        # Rule-based variance score.
        if max_var > self.high_variance:
            var_conf = 1.0
        elif max_var > self.movement_variance:
            var_conf = 0.7
        elif max_var > self.subtle_variance:
            var_conf = 0.35
        else:
            var_conf = min(0.2, max_var / max(0.1, self.subtle_variance) * 0.2)

        avg_corr = float(np.mean([abs(s.get("cross_correlation", 0.0)) for s in processed_signals]))
        corr_boost = 0.1 if (elevated_aps >= 2 and avg_corr >= 0.4) else 0.0

        raw_conf = float(np.clip(max(iso_conf, var_conf) + corr_boost, 0.0, 1.0))

        # False-positive suppression: dampen lone single-AP glitches when >= 3 APs visible.
        if len(processed_signals) >= 3 and elevated_aps <= 1 and max_jump < 10.0:
            raw_conf *= 0.45

        return raw_conf, self._update_hysteresis(raw_conf, processed_signals, now)

    def _update_hysteresis(
        self, raw_conf: float, processed_signals: list[dict], now_s: float
    ) -> list[dict]:
        """Smooth confidence and emit start/end motion events with hysteresis."""
        self._smoothed_confidence = float(np.clip(0.6 * raw_conf + 0.4 * self._smoothed_confidence, 0.0, 1.0))
        events: list[dict] = []

        if not self._motion_active:
            if self._smoothed_confidence >= self.enter_threshold:
                self._on_streak += 1
                self._off_streak = 0
                if self._on_streak >= self.min_on_batches:
                    self._motion_active = True
                    self._event_started_at = now_s
                    events.append({
                        "type": "MOVEMENT",
                        "confidence": self._smoothed_confidence,
                        "description": f"Motion started across {len(processed_signals)} APs",
                        "duration_ms": 0,
                        "affected_bssids": [
                            s["bssid"] for s in sorted(processed_signals, key=lambda x: -x["variance"])[:5]
                        ],
                    })
            else:
                self._on_streak = 0
        else:
            if self._smoothed_confidence <= self.exit_threshold:
                self._off_streak += 1
                self._on_streak = 0
                if self._off_streak >= self.min_off_batches:
                    dur_ms = int(max(0.0, (now_s - (self._event_started_at or now_s)) * 1000.0))
                    self._motion_active = False
                    self._event_started_at = None
                    events.append({
                        "type": "MOVEMENT",
                        "confidence": self._smoothed_confidence,
                        "description": f"Motion ended ({dur_ms} ms)",
                        "duration_ms": dur_ms,
                        "affected_bssids": [
                            s["bssid"] for s in sorted(processed_signals, key=lambda x: -x["variance"])[:5]
                        ],
                    })
            else:
                self._off_streak = 0

        return events

    def smooth_ensemble_confidence(self, combined_conf: float) -> float:
        """Apply light clamp keeping ensemble max(rule, LSTM*0.85, CNN*0.75) intact."""
        return float(np.clip(combined_conf, 0.0, 1.0))

    def reset_baseline(self) -> None:
        self._ap_state.clear()
        self.baseline_features.clear()
        self.is_trained = False
        self._smoothed_confidence = 0.0
        self._motion_active = False
        self._on_streak = 0
        self._off_streak = 0
        self._event_started_at = None
