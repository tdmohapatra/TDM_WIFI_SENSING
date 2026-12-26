"""Conservative RF disturbance and possible obstacle-change detector.

Never claims exact physical obstacle shape, material, or coordinates.
Outputs strictly conservative labels:
  - RF DISTURBANCE
  - POSSIBLE OBSTACLE CHANGE
  - PERSISTENT ATTENUATION
  - INSUFFICIENT EVIDENCE
"""

from __future__ import annotations

import time
import numpy as np


LABEL_STABLE = "STABLE"
LABEL_RF_DISTURBANCE = "RF DISTURBANCE"
LABEL_POSSIBLE_OBSTACLE = "POSSIBLE OBSTACLE CHANGE"
LABEL_PERSISTENT_ATTEN = "PERSISTENT ATTENUATION"
LABEL_INSUFFICIENT = "INSUFFICIENT EVIDENCE"


class DisturbanceDetector:
    def __init__(
        self,
        attenuation_threshold_db: float = 4.5,
        strong_attenuation_db: float = 8.0,
        possible_obstacle_sec: float = 8.0,
        persistent_sec: float = 20.0,
        max_tracked_bssids: int = 256,
    ):
        self.attenuation_threshold_db = float(attenuation_threshold_db)
        self.strong_attenuation_db = float(strong_attenuation_db)
        self.possible_obstacle_sec = float(possible_obstacle_sec)
        self.persistent_sec = float(persistent_sec)
        self.max_tracked_bssids = max(16, int(max_tracked_bssids))
        self._state: dict[str, dict] = {}

    def _evict_if_needed(self) -> None:
        if len(self._state) <= self.max_tracked_bssids:
            return
        oldest = min(self._state.items(), key=lambda kv: kv[1]["last_seen"])[0]
        self._state.pop(oldest, None)

    def detect(
        self,
        processed_signals: list[dict],
        router_positions: dict[str, tuple[float, float]] | None = None,
        calibrated_bssids: set[str] | None = None,
        now_s: float | None = None,
    ) -> list[dict]:
        now = time.time() if now_s is None else float(now_s)
        calibrated = {b.upper() for b in (calibrated_bssids or set())}
        disturbances: list[dict] = []

        if len(processed_signals) < 2:
            for s in processed_signals:
                s["disturbance_label"] = LABEL_INSUFFICIENT
                s["attenuation_score"] = 0.0
            return disturbances

        # Count APs showing coherent attenuation for multi-AP consistency.
        attenuated_count = sum(
            1
            for s in processed_signals
            if float(s.get("baseline_delta", 0.0)) <= -self.attenuation_threshold_db
        )

        for s in processed_signals:
            bssid = s["bssid"].upper()
            baseline_delta = float(s.get("baseline_delta", 0.0))
            atten_db = max(0.0, -baseline_delta)
            var = float(s.get("variance", 0.0))
            is_fresh = bool(s.get("is_fresh", True))

            st = self._state.get(bssid)
            if st is None:
                st = {"started_at": None, "last_seen": now, "score": 0.0}
                self._state[bssid] = st
                self._evict_if_needed()

            if is_fresh:
                st["last_seen"] = now
                if atten_db >= self.attenuation_threshold_db:
                    if st["started_at"] is None:
                        st["started_at"] = now
                    duration_s = max(0.0, now - st["started_at"])
                    raw_score = float(np.clip(atten_db / 14.0, 0.0, 1.0))
                    st["score"] = 0.7 * raw_score + 0.3 * st["score"]
                else:
                    st["started_at"] = None
                    st["score"] *= 0.65
                    duration_s = 0.0
            else:
                duration_s = max(0.0, st["last_seen"] - st["started_at"]) if st["started_at"] is not None else 0.0

            s["attenuation_score"] = float(np.clip(st["score"], 0.0, 1.0))

            if atten_db < self.attenuation_threshold_db:
                s["disturbance_label"] = LABEL_STABLE
                continue

            is_calibrated = bssid.upper() in calibrated
            # Estimate conservative position between observer (0.5,0.5) and AP position.
            if router_positions and bssid in router_positions:
                ap_x, ap_y = router_positions[bssid]
            else:
                ap_x, ap_y = 0.5, 0.5

            t = float(np.clip(0.3 + atten_db / 35.0, 0.2, 0.75))
            dx = 0.5 + (ap_x - 0.5) * t
            dy = 0.5 + (ap_y - 0.5) * t

            # Conservative classification strictly based on duration, stability, and AP consistency.
            is_persistent = False
            is_uncertain = (not is_calibrated) or (attenuated_count < 2)
            if duration_s >= self.persistent_sec and var <= 3.0:
                label = LABEL_PERSISTENT_ATTEN
                is_persistent = True
            elif duration_s >= self.possible_obstacle_sec and (attenuated_count >= 2 or atten_db >= self.strong_attenuation_db):
                label = LABEL_POSSIBLE_OBSTACLE
                is_persistent = True
            elif atten_db >= self.attenuation_threshold_db:
                label = LABEL_RF_DISTURBANCE
            else:
                label = LABEL_INSUFFICIENT

            s["disturbance_label"] = label
            disturbances.append({
                "id": f"dist_{bssid.upper().replace(':', '')}",
                "bssid": bssid,
                "label": label,
                "x": float(dx),
                "y": float(dy),
                "score": float(np.clip(st["score"], 0.0, 1.0)),
                "attenuation_db": float(atten_db),
                "supporting_ap_count": int(attenuated_count),
                "is_persistent": bool(is_persistent),
                "duration_ms": int(duration_s * 1000.0),
                "is_uncertain": bool(is_uncertain),
            })

        return disturbances

    def reset(self) -> None:
        self._state.clear()
