"""KMeans-based probabilistic activity zone inference with uncertainty tracking.

RSSI does not provide exact 3D coordinates. Every zone carries an explicit
uncertainty score and is labeled "LOCATION UNCERTAIN" when spatial evidence
(AP count, calibrated bearings, or signal strength) is insufficient.
"""

from __future__ import annotations

import hashlib
import logging

import numpy as np
from sklearn.cluster import KMeans

logger = logging.getLogger(__name__)

ZONE_COLORS = ["#00f5d4", "#f97316", "#eab308", "#ef4444", "#a855f7", "#22c55e"]


def _stable_angle(bssid: str) -> float:
    h = hashlib.md5(bssid.upper().encode()).hexdigest()
    return (int(h[:8], 16) % 360) / 360.0


def _stable_radius(bssid: str) -> float:
    h = hashlib.md5(bssid.encode()).hexdigest()
    return 0.15 + (int(h[8:12], 16) % 100) / 200.0


def compute_zone_uncertainty(
    supporting_ap_count: int,
    calibrated_fraction: float,
    motion_confidence: float,
) -> tuple[float, bool, str]:
    """Return (uncertainty 0..1, is_uncertain, status_label)."""
    ap_term = 0.0 if supporting_ap_count >= 4 else (0.2 if supporting_ap_count == 3 else (0.45 if supporting_ap_count == 2 else 0.7))
    cal_term = (1.0 - max(0.0, min(1.0, calibrated_fraction))) * 0.45
    weak_term = 0.2 if motion_confidence < 0.15 else 0.0
    uncertainty = float(max(0.0, min(1.0, ap_term + cal_term + weak_term)))
    is_uncertain = supporting_ap_count < 2 or uncertainty >= 0.6 or (calibrated_fraction <= 0.0 and supporting_ap_count < 3)
    if is_uncertain:
        return uncertainty, True, "LOCATION UNCERTAIN"
    if uncertainty >= 0.35 or motion_confidence < 0.25:
        return uncertainty, False, "LOW CONFIDENCE"
    return uncertainty, False, "ACTIVE"


class ZoneClusterer:
    """Clusters routers into probabilistic spatial activity zones."""

    def __init__(self, max_zones: int = 4):
        self.max_zones = max_zones

    def infer_zones(
        self,
        processed_signals: list[dict],
        positions: dict[str, tuple[float, float]] | None = None,
        calibrated_bssids: set[str] | None = None,
    ) -> list[dict]:
        if not processed_signals:
            return []

        calibrated = {b.upper() for b in (calibrated_bssids or set())}

        if len(processed_signals) < 2:
            s = processed_signals[0]
            x, y = self._position(s["bssid"], positions)
            motion = float(min(1.0, s.get("motion_confidence", s.get("variance", 0) / 6.0)))
            cal_frac = 1.0 if s["bssid"].upper() in calibrated else 0.0
            unc, is_unc, status = compute_zone_uncertainty(1, cal_frac, motion)
            return [{
                "zone_id": "zone_0",
                "name": "Zone A",
                "x": x,
                "y": y,
                "radius": 0.24,
                "occupancy_confidence": motion * 0.7,
                "motion_confidence": motion,
                "color": "#eab308" if is_unc else ZONE_COLORS[0],
                "uncertainty": unc,
                "is_uncertain": is_unc,
                "status_label": status,
                "intensity": motion,
                "supporting_ap_count": 1,
            }]

        n_clusters = min(self.max_zones, len(processed_signals))
        features = []
        meta = []
        for s in processed_signals:
            px, py = self._position(s["bssid"], positions)
            features.append([
                s.get("variance", 0.0),
                s.get("entropy", 0.0),
                abs(s.get("change_rate", 0.0)),
                s.get("cross_correlation", 0.0),
                px,
                py,
            ])
            meta.append(s)

        X = np.array(features, dtype=float)
        try:
            km = KMeans(n_clusters=n_clusters, n_init=10, random_state=42)
            labels = km.fit_predict(X)
        except Exception as ex:
            logger.warning("KMeans failed: %s", ex)
            labels = np.zeros(len(processed_signals), dtype=int)

        raw_intensities: list[float] = []
        zones = []
        for cluster_id in range(n_clusters):
            members = [meta[i] for i, lb in enumerate(labels) if lb == cluster_id]
            if not members:
                continue

            avg_var = float(np.mean([m.get("variance", 0) for m in members]))
            avg_ent = float(np.mean([m.get("entropy", 0) for m in members]))
            motion = float(min(1.0, avg_var / 6.0))
            occupancy = float(min(1.0, (avg_var / 6.0) * 0.6 + (avg_ent / 3.0) * 0.4))

            pts = [self._position(m["bssid"], positions) for m in members]
            cx = float(np.clip(np.mean([p[0] for p in pts]), 0.05, 0.95))
            cy = float(np.clip(np.mean([p[1] for p in pts]), 0.05, 0.95))
            spread = float(np.std([p[0] for p in pts]) + np.std([p[1] for p in pts])) * 0.5
            cal_frac = sum(1 for m in members if m["bssid"].upper() in calibrated) / len(members)
            unc, is_unc, status = compute_zone_uncertainty(len(members), cal_frac, motion)
            # Widen visual footprint when uncertain to avoid implying exact coordinates.
            radius = float(np.clip(0.10 + spread + unc * 0.14, 0.10, 0.36))

            color = "#eab308" if is_unc else ZONE_COLORS[cluster_id % len(ZONE_COLORS)]
            raw_intensities.append(motion)
            zones.append({
                "zone_id": f"zone_{cluster_id}",
                "name": f"Zone {chr(65 + cluster_id)}",
                "x": cx,
                "y": cy,
                "radius": radius,
                "occupancy_confidence": occupancy,
                "motion_confidence": motion,
                "color": color,
                "uncertainty": unc,
                "is_uncertain": is_unc,
                "status_label": status,
                "intensity": motion,
                "supporting_ap_count": len(members),
            })

        max_i = max(raw_intensities) if raw_intensities else 0.0
        if max_i > 1e-6:
            for z in zones:
                z["intensity"] = float(np.clip(z["motion_confidence"] / max_i, 0.0, 1.0))

        zones.sort(key=lambda z: (not z["is_uncertain"], z["motion_confidence"], z["occupancy_confidence"]), reverse=True)
        return zones

    @staticmethod
    def _position(bssid: str, positions: dict[str, tuple[float, float]] | None) -> tuple[float, float]:
        if positions and bssid in positions:
            return positions[bssid]
        return _stable_angle(bssid), 0.5 + (_stable_radius(bssid) - 0.4)
