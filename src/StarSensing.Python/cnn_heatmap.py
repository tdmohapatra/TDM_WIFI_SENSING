"""CNN spatial heatmap activity analyzer (Keras model or numpy fallback).

Normalizes activity grids against a fixed physical reference scale (ACTIVITY_REF_SCALE)
so low-amplitude noise frames never rescale to 1.0.
"""

from __future__ import annotations

import hashlib
import logging
from pathlib import Path

import numpy as np
from scipy.ndimage import gaussian_filter

logger = logging.getLogger(__name__)

GRID = 24
ACTIVITY_REF_SCALE = 8.0


def build_activity_grid(
    processed_signals: list[dict],
    positions: dict[str, tuple[float, float]] | None = None,
) -> np.ndarray:
    """Build a GRID×GRID activity image from router features and optional positions."""
    grid = np.zeros((GRID, GRID), dtype=np.float32)
    if not processed_signals:
        return grid

    for s in processed_signals:
        bssid = s["bssid"]
        if positions and bssid in positions:
            x, y = positions[bssid]
        else:
            digest = hashlib.blake2b(bssid.upper().encode("utf-8"), digest_size=4).digest()
            h = int.from_bytes(digest, "big") % 10000
            angle = (h % 360) / 360.0
            dist = 0.15 + (h % 100) / 200.0
            x = 0.5 + 0.4 * dist * np.cos(angle * 2 * np.pi)
            y = 0.5 + 0.4 * dist * np.sin(angle * 2 * np.pi)

        col = int(np.clip(x, 0, 0.999) * GRID)
        row = int(np.clip(y, 0, 0.999) * GRID)
        activity = max(s.get("variance", 0.0), s.get("entropy", 0.0) * 1.5)
        grid[row, col] = max(grid[row, col], activity)

    if grid.max() > 0:
        grid = gaussian_filter(grid, sigma=0.8)

    return grid


def normalize_activity_grid(grid: np.ndarray, ref_scale: float = ACTIVITY_REF_SCALE) -> np.ndarray:
    """Scale against a fixed physical reference rather than per-frame max."""
    return np.clip(grid / max(ref_scale, 1e-6), 0.0, 1.0).astype(np.float32)


class CnnHeatmapAnalyzer:
    """Classifies spatial activity from a 2D variance heatmap."""

    def __init__(self, models_dir: str | Path = "models"):
        self.models_dir = Path(models_dir)
        self._keras_model = None
        self._sklearn_model = None
        self._load_error: str | None = None
        self._load_models()

    def _load_models(self) -> None:
        joblib_path = self.models_dir / "cnn_heatmap.joblib"
        try:
            from tensorflow import keras  # type: ignore
            for ext in ("keras", "h5"):
                path = self.models_dir / f"cnn_heatmap.{ext}"
                if not path.exists():
                    continue
                try:
                    self._keras_model = keras.models.load_model(path, compile=False)
                    logger.info("Loaded Keras CNN from %s", path)
                    return
                except Exception as ex:
                    self._load_error = f"{path.name}: {ex}"
                    logger.warning("Keras CNN load failed (%s): %s", path.name, ex)
        except ImportError as ex:
            self._load_error = str(ex)

        try:
            if joblib_path.exists():
                import joblib  # type: ignore
                self._sklearn_model = joblib.load(joblib_path)
                logger.info("Loaded sklearn CNN proxy from %s", joblib_path)
        except Exception as ex:
            self._load_error = f"{joblib_path.name}: {ex}"
            logger.warning("Sklearn CNN proxy load failed: %s", ex)

    @property
    def is_trained(self) -> bool:
        return self._keras_model is not None or self._sklearn_model is not None

    def health_status(self) -> str:
        if self._keras_model is not None:
            return "keras"
        if self._sklearn_model is not None:
            return "sklearn"
        return "heuristic" if self._load_error is None else "fallback"

    def analyze(
        self,
        processed_signals: list[dict],
        positions: dict[str, tuple[float, float]] | None = None,
    ) -> tuple[float, np.ndarray]:
        grid = build_activity_grid(processed_signals, positions)
        norm = normalize_activity_grid(grid)

        if self._keras_model is not None:
            try:
                x = norm.reshape(1, GRID, GRID, 1).astype(np.float32)
                pred = float(self._keras_model(x, training=False).numpy()[0][0])
                if np.isfinite(pred):
                    return float(np.clip(pred, 0.0, 1.0)), grid
            except Exception as ex:
                logger.debug("Keras CNN predict failed: %s", ex)

        if self._sklearn_model is not None:
            try:
                inp = norm.flatten().reshape(1, -1)
                if hasattr(self._sklearn_model, "predict_proba"):
                    pred = float(self._sklearn_model.predict_proba(inp)[0][1])
                else:
                    pred = float(self._sklearn_model.predict(inp)[0])
                if np.isfinite(pred):
                    return float(np.clip(pred, 0.0, 1.0)), grid
            except Exception as ex:
                logger.debug("Sklearn CNN predict failed: %s", ex)

        score = float(np.clip(norm.max() * 0.7 + norm.mean() * 0.3, 0.0, 1.0))
        return score, grid
