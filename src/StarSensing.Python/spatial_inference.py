"""Probabilistic spatial zone inference with temporal smoothing and uncertainty flags."""

from __future__ import annotations

from zone_cluster import ZoneClusterer
from zone_predictor import ZonePredictor


class SpatialInferencer:
    def __init__(self, models_dir: str = "models"):
        self._clusterer = ZoneClusterer(max_zones=4)
        self._zone_model = ZonePredictor(models_dir)
        self._zone_history: dict[str, dict] = {}

    def health_status(self) -> str:
        return self._zone_model.health_status()

    def infer_spatial(
        self,
        processed_signals: list[dict],
        positions: dict[str, tuple[float, float]] | None = None,
        calibrated_bssids: set[str] | None = None,
        precomputed_grid=None,
    ) -> dict:
        if not processed_signals:
            return {
                "occupancy_confidence": 0.0,
                "zones": [],
                "location_status": "LOCATION UNCERTAIN",
            }

        if precomputed_grid is not None and self._zone_model.is_trained:
            cal = {b.upper() for b in (calibrated_bssids or set())}
            cal_frac = sum(1 for s in processed_signals if s["bssid"].upper() in cal) / len(processed_signals)
            zones = self._zone_model.predict_from_grid(precomputed_grid, len(processed_signals), cal_frac)
        else:
            zones = self._zone_model.predict(processed_signals, positions, calibrated_bssids)
        if not zones:
            zones = self._clusterer.infer_zones(processed_signals, positions, calibrated_bssids)
        elif len(zones) < 2 and len(processed_signals) >= 4:
            clustered = self._clusterer.infer_zones(processed_signals, positions, calibrated_bssids)
            if clustered and clustered[0]["occupancy_confidence"] > zones[0]["occupancy_confidence"]:
                zones = clustered

        # Smooth confidence over time per zone ID to reduce flickering.
        smoothed_zones = []
        for z in zones:
            zid = z["zone_id"]
            prev = self._zone_history.get(zid)
            if prev is not None:
                z["motion_confidence"] = float(0.65 * z["motion_confidence"] + 0.35 * prev["motion_confidence"])
                z["occupancy_confidence"] = float(0.65 * z["occupancy_confidence"] + 0.35 * prev["occupancy_confidence"])
            self._zone_history[zid] = {
                "motion_confidence": z["motion_confidence"],
                "occupancy_confidence": z["occupancy_confidence"],
            }
            smoothed_zones.append(z)

        occupancy = max((z["occupancy_confidence"] for z in smoothed_zones), default=0.0)
        any_confident = any(not z.get("is_uncertain", True) for z in smoothed_zones)
        location_status = "OK" if any_confident else "LOCATION UNCERTAIN"
        return {
            "occupancy_confidence": float(occupancy),
            "zones": smoothed_zones,
            "location_status": location_status,
        }

    def reset(self) -> None:
        self._zone_history.clear()
