"""Probabilistic spatial zone inference with temporal smoothing and uncertainty flags."""

from __future__ import annotations

from zone_cluster import ZoneClusterer
from zone_predictor import ZonePredictor


class SpatialInferencer:
    def __init__(
        self,
        models_dir: str = "models",
        use_ml_zone_model: bool = False,
        max_zones: int = 26,
        min_aps_per_zone: int = 2,
        hysteresis_batches: int = 3,
    ):
        self._clusterer = ZoneClusterer(
            max_zones=max_zones,
            min_aps_per_zone=min_aps_per_zone,
            hysteresis_batches=hysteresis_batches,
        )
        self._use_ml_zone_model = bool(use_ml_zone_model)
        # Skip loading the self-distilled zone_model.keras by default since it lacks
        # ground-truth XY labels and collapses to a single center zone (Zone A).
        self._zone_model = ZonePredictor(models_dir) if self._use_ml_zone_model else None
        self._zone_history: dict[str, dict] = {}

    def health_status(self) -> str:
        if self._zone_model is not None and self._zone_model.is_trained:
            return self._zone_model.health_status()
        return "spatial-cluster"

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

        zones = []
        if self._zone_model is not None and self._zone_model.is_trained:
            if precomputed_grid is not None:
                cal = {b.upper() for b in (calibrated_bssids or set())}
                cal_frac = sum(1 for s in processed_signals if s["bssid"].upper() in cal) / len(processed_signals)
                zones = self._zone_model.predict_from_grid(precomputed_grid, len(processed_signals), cal_frac)
            else:
                zones = self._zone_model.predict(processed_signals, positions, calibrated_bssids)

        # Always fall back to real live-AP spatial clustering when ML returns < 2 zones
        # for >= 4 visible APs (prevents mode-collapsed single-zone lock-in).
        if not zones or (len(zones) < 2 and len(processed_signals) >= 4):
            zones = self._clusterer.infer_zones(processed_signals, positions, calibrated_bssids)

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

        # Keep smoothing history bounded.
        if len(self._zone_history) > 64:
            active_ids = {z["zone_id"] for z in smoothed_zones}
            for k in list(self._zone_history.keys()):
                if k not in active_ids:
                    self._zone_history.pop(k, None)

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
        self._clusterer.reset()
