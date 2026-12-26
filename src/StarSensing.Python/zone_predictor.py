"""ML zone predictor trained from Zone_State history (map-aligned activity grids)."""

from __future__ import annotations

import logging
from pathlib import Path

import numpy as np

from cnn_heatmap import GRID, build_activity_grid, normalize_activity_grid
from zone_cluster import ZONE_COLORS, compute_zone_uncertainty

logger = logging.getLogger(__name__)

MAX_ZONES = 4
ZONE_DIM = 5  # x, y, radius, occupancy, motion


class ZonePredictor:
    """Predicts up to MAX_ZONES spatial zones from an activity heatmap."""

    def __init__(self, models_dir: str | Path = "models"):
        self.models_dir = Path(models_dir)
        self._keras_model = None
        self._sklearn_model = None
        self._load_error: str | None = None
        self._load_models()

    def _load_models(self) -> None:
        joblib_path = self.models_dir / "zone_model.joblib"
        try:
            from tensorflow import keras  # type: ignore
            for ext in ("keras", "h5"):
                path = self.models_dir / f"zone_model.{ext}"
                if not path.exists():
                    continue
                try:
                    self._keras_model = keras.models.load_model(path, compile=False)
                    logger.info("Loaded Keras zone model from %s", path)
                    return
                except Exception as ex:
                    self._load_error = f"{path.name}: {ex}"
                    logger.warning("Keras zone load failed (%s): %s", path.name, ex)
        except ImportError as ex:
            self._load_error = str(ex)

        try:
            if joblib_path.exists():
                import joblib  # type: ignore
                self._sklearn_model = joblib.load(joblib_path)
                logger.info("Loaded sklearn zone model from %s", joblib_path)
        except Exception as ex:
            self._load_error = f"{joblib_path.name}: {ex}"
            logger.warning("Sklearn zone load failed: %s", ex)

    @property
    def is_trained(self) -> bool:
        return self._keras_model is not None or self._sklearn_model is not None

    def health_status(self) -> str:
        if self._keras_model is not None:
            return "keras"
        if self._sklearn_model is not None:
            return "sklearn"
        return "cluster-fallback" if self._load_error is None else "fallback"

    def _decode(
        self,
        flat: np.ndarray,
        supporting_ap_count: int = 0,
        calibrated_fraction: float = 0.0,
    ) -> list[dict]:
        if not np.all(np.isfinite(flat)):
            return []
        arr = np.clip(flat.reshape(MAX_ZONES, ZONE_DIM), 0.0, 1.0)
        zones: list[dict] = []
        for i, row in enumerate(arr):
            occ = float(row[3])
            if occ < 0.04:
                continue
            motion = float(row[4])
            unc, is_unc, status = compute_zone_uncertainty(supporting_ap_count, calibrated_fraction, motion)
            zones.append({
                "zone_id": f"zone_{i}",
                "name": f"Zone {chr(65 + i)}",
                "x": float(row[0]),
                "y": float(row[1]),
                "radius": float(max(0.08, min(0.36, row[2] + unc * 0.08))),
                "occupancy_confidence": occ,
                "motion_confidence": motion,
                "color": "#eab308" if is_unc else ZONE_COLORS[i % len(ZONE_COLORS)],
                "uncertainty": unc,
                "is_uncertain": is_unc,
                "status_label": status,
                "intensity": motion,
                "supporting_ap_count": supporting_ap_count,
            })
        zones.sort(key=lambda z: z["occupancy_confidence"], reverse=True)
        return zones

    def predict_from_grid(
        self,
        grid: np.ndarray,
        supporting_ap_count: int = 0,
        calibrated_fraction: float = 0.0,
    ) -> list[dict]:
        norm = normalize_activity_grid(grid)
        flat_in = norm.reshape(1, GRID, GRID, 1).astype(np.float32)

        if self._keras_model is not None:
            try:
                # Direct forward call avoids per-batch tf.data/callback overhead of model.predict().
                out = self._keras_model(flat_in, training=False).numpy()[0]
                zones = self._decode(np.asarray(out, dtype=np.float32), supporting_ap_count, calibrated_fraction)
                if zones:
                    return zones
            except Exception as ex:
                logger.debug("Keras zone predict failed: %s", ex)

        if self._sklearn_model is not None:
            try:
                out = self._sklearn_model.predict(norm.flatten().reshape(1, -1))[0]
                zones = self._decode(np.asarray(out, dtype=np.float32), supporting_ap_count, calibrated_fraction)
                if zones:
                    return zones
            except Exception as ex:
                logger.debug("Sklearn zone predict failed: %s", ex)

        return []

    def predict(
        self,
        processed_signals: list[dict],
        positions: dict[str, tuple[float, float]] | None = None,
        calibrated_bssids: set[str] | None = None,
    ) -> list[dict]:
        if not self.is_trained or not processed_signals:
            return []
        cal = {b.upper() for b in (calibrated_bssids or set())}
        cal_frac = sum(1 for s in processed_signals if s["bssid"].upper() in cal) / len(processed_signals)
        grid = build_activity_grid(processed_signals, positions)
        return self.predict_from_grid(grid, len(processed_signals), cal_frac)
