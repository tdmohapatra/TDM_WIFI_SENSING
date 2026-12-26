#!/usr/bin/env python3
"""
Train STAR_SENSING LSTM motion + CNN heatmap (+ optional zone) models.

Modes:
  --mode real (DEFAULT)
      Trains strictly from human-labeled ground-truth windows in dbo.Labeled_Sessions
      joined to dbo.WiFi_Features. Never silently falls back to heuristic self-labels
      or synthetic data. Splits train/test BY WHOLE SESSION (no temporal leakage),
      never slides LSTM windows across session boundaries, evaluates Rule vs. LSTM
      vs. CNN vs. Ensemble via evaluation.py, and only promotes candidate models to
      models/*.keras when holdout F1 >= Rule baseline (or --force is passed).

  --mode heuristic-legacy
      Legacy self-distillation from dbo.WiFi_Features.MotionConfidence (and
      dbo.Zone_State if --train-zone-self is set). Cannot beat the rules that
      created the labels; kept only for backward compatibility.

  --mode synthetic-demo
      Pipeline smoke test using synthetic variance batches. Writes candidates to
      models/candidates/ unless --force is set. Never establishes real accuracy.
"""

from __future__ import annotations

import argparse
import json
import logging
import shutil
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import numpy as np

from bearing_store import load_bearings_from_sql, resolve_connection_string
from cnn_heatmap import GRID, build_activity_grid, normalize_activity_grid
from evaluation import (
    MOTION_POSITIVE_LABELS,
    VALID_LABELS,
    EvaluationSample,
    evaluate_predictions,
)
from lstm_predictor import N_FEATURES, SEQ_LEN
from map_geometry import positions_from_signals
from zone_predictor import MAX_ZONES, ZONE_DIM

logging.basicConfig(level=logging.INFO, format="%(asctime)s [%(levelname)s] %(message)s")
logger = logging.getLogger("train_models")

DEFAULT_CS = (
    "Server=localhost;Database=StarSensing;Trusted_Connection=yes;"
    "TrustServerCertificate=yes;Encrypt=no;"
)

FETCH_SIZE = 100_000
LOG_EVERY_ROWS = 500_000
DEFAULT_MOTION_THRESHOLD = 0.45

LABEL_TO_TARGET: dict[str, float] = {
    lbl: (1.0 if lbl in MOTION_POSITIVE_LABELS else 0.0) for lbl in VALID_LABELS
}

BatchRecord = tuple[str, list[dict], float]
SessionMeta = dict[str, Any]
SessionBatch = tuple[str, str, float, str, int, list[dict]]  # sid, label, target, bid, ts_ms, signals


def _pyodbc_connect(connection_string: str):
    import pyodbc  # type: ignore

    cs = resolve_connection_string(connection_string)
    if "DRIVER=" not in cs.upper():
        cs = f"DRIVER={{ODBC Driver 17 for SQL Server}};{cs}"
    return pyodbc.connect(cs)


def _feature_select(max_rows: int) -> str:
    limit = f"TOP ({max_rows}) " if max_rows > 0 else ""
    return f"""
        SELECT {limit}BatchId, Bssid, TimestampMs, RawRssi, Variance, Entropy,
               CrossCorrelation, SpectralEnergy, ChangeRate, MotionConfidence
        FROM dbo.WiFi_Features
        ORDER BY TimestampMs ASC
    """


def _row_to_signal(row: dict) -> dict:
    return {
        "bssid": str(row["Bssid"]).upper(),
        "raw_rssi": int(row.get("RawRssi") if row.get("RawRssi") is not None else -70),
        "variance": float(row.get("Variance") or 0.0),
        "entropy": float(row.get("Entropy") or 0.0),
        "cross_correlation": float(row.get("CrossCorrelation") or 0.0),
        "spectral_energy": float(row.get("SpectralEnergy") or 0.0),
        "change_rate": float(row.get("ChangeRate") or 0.0),
    }


def _load_labeled_sessions(connection_string: str) -> list[SessionMeta]:
    conn = _pyodbc_connect(connection_string)
    try:
        cur = conn.cursor()
        cur.execute("""
            SELECT SessionId, Label, StartedAtMs, EndedAtMs, Notes
            FROM dbo.Labeled_Sessions
            WHERE EndedAtMs IS NOT NULL AND EndedAtMs > StartedAtMs
            ORDER BY StartedAtMs ASC
        """)
        sessions: list[SessionMeta] = []
        for row in cur.fetchall():
            label = str(row[1]).strip().lower()
            if label not in LABEL_TO_TARGET:
                logger.warning("Skipping session %s with unsupported label '%s'.", row[0], label)
                continue
            sessions.append({
                "session_id": str(row[0]),
                "label": label,
                "target": LABEL_TO_TARGET[label],
                "started_at_ms": int(row[2]),
                "ended_at_ms": int(row[3]),
                "notes": str(row[4] or ""),
            })
        return sessions
    finally:
        conn.close()


def _load_batches_for_sessions(
    connection_string: str,
    sessions: list[SessionMeta],
    max_rows: int = 0,
) -> list[SessionBatch]:
    if not sessions:
        return []
    conn = _pyodbc_connect(connection_string)
    records: list[SessionBatch] = []
    limit_sql = f"TOP ({max_rows}) " if max_rows > 0 else ""
    try:
        cur = conn.cursor()
        for sess in sessions:
            cur.execute(
                f"""
                SELECT {limit_sql}BatchId, Bssid, TimestampMs, RawRssi, Variance, Entropy,
                       CrossCorrelation, SpectralEnergy, ChangeRate
                FROM dbo.WiFi_Features
                WHERE TimestampMs >= ? AND TimestampMs <= ?
                ORDER BY TimestampMs ASC
                """,
                sess["started_at_ms"],
                sess["ended_at_ms"],
            )
            cols = [c[0] for c in cur.description]
            by_batch: dict[str, list[dict]] = {}
            batch_times: dict[str, int] = {}
            while True:
                chunk = cur.fetchmany(FETCH_SIZE)
                if not chunk:
                    break
                for raw in chunk:
                    row = dict(zip(cols, raw))
                    bid = str(row["BatchId"])
                    ts = int(row["TimestampMs"])
                    by_batch.setdefault(bid, []).append(_row_to_signal(row))
                    batch_times[bid] = min(batch_times.get(bid, ts), ts)
            for bid in sorted(by_batch.keys(), key=lambda k: batch_times[k]):
                records.append((
                    sess["session_id"],
                    sess["label"],
                    sess["target"],
                    bid,
                    batch_times[bid],
                    by_batch[bid],
                ))
        return records
    finally:
        conn.close()


def split_sessions_stratified(
    sessions: list[SessionMeta],
    test_ratio: float = 0.25,
    seed: int = 42,
) -> tuple[list[str], list[str]]:
    """Split whole sessions into disjoint train/test sets, stratified by binary target."""
    rng = np.random.default_rng(seed)
    by_class: dict[int, list[str]] = {0: [], 1: []}
    for s in sessions:
        by_class[int(s["target"] >= 0.5)].append(str(s["session_id"]))

    train_ids: list[str] = []
    test_ids: list[str] = []
    for cls in (0, 1):
        ids = list(by_class[cls])
        rng.shuffle(ids)
        if len(ids) >= 2:
            n_test = max(1, int(round(len(ids) * max(0.1, min(0.5, test_ratio)))))
            n_test = min(n_test, len(ids) - 1)
            test_ids.extend(ids[:n_test])
            train_ids.extend(ids[n_test:])
        else:
            # With only 1 session in a class, keep it in train so training can proceed
            # and explicitly report holdout class limitation.
            train_ids.extend(ids)
    return train_ids, test_ids


def _extract_seq_features(batch: list[dict]) -> np.ndarray:
    variances = [s["variance"] for s in batch]
    entropies = [s["entropy"] for s in batch]
    energies = [s["spectral_energy"] for s in batch]
    correlations = [s["cross_correlation"] for s in batch]
    change_rates = [abs(s["change_rate"]) for s in batch]
    return np.array([
        np.mean(variances), np.max(variances),
        np.mean(entropies), np.max(entropies),
        np.mean(energies), np.max(energies),
        np.mean(correlations), np.mean(change_rates),
    ], dtype=np.float32)


def _rule_score(batch: list[dict]) -> float:
    if not batch:
        return 0.0
    return float(min(1.0, max(s.get("variance", 0.0) for s in batch) / 6.0))


def build_real_datasets(
    records: list[SessionBatch],
    session_ids: set[str],
    bearings: dict[str, float],
    map_radius_m: float,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, list[dict]]:
    """Build LSTM/CNN arrays strictly within each session (never crossing boundaries)."""
    by_sess: dict[str, list[SessionBatch]] = {}
    for rec in records:
        if rec[0] in session_ids:
            by_sess.setdefault(rec[0], []).append(rec)

    lstm_x, lstm_y = [], []
    cnn_x, cnn_y = [], []
    meta: list[dict] = []

    for sid, sess_recs in by_sess.items():
        sess_recs.sort(key=lambda r: r[4])
        window: list[np.ndarray] = []
        for _, label, target, bid, ts_ms, batch in sess_recs:
            feat = _extract_seq_features(batch)
            window.append(feat)
            if len(window) > SEQ_LEN:
                window.pop(0)

            positions = positions_from_signals(batch, bearings, map_radius_m)
            grid = build_activity_grid(batch, positions)
            norm = normalize_activity_grid(grid)
            cnn_x.append(norm)
            cnn_y.append(float(target))

            if len(window) < SEQ_LEN:
                pad = [np.zeros(N_FEATURES, dtype=np.float32)] * (SEQ_LEN - len(window))
                seq = np.array(pad + window, dtype=np.float32)
            else:
                seq = np.array(window, dtype=np.float32)
            lstm_x.append(seq)
            lstm_y.append(float(target))

            meta.append({
                "session_id": sid,
                "batch_id": bid,
                "timestamp_ms": ts_ms,
                "label": label,
                "target": float(target),
                "rule_score": _rule_score(batch),
            })

    if not lstm_x:
        return (
            np.empty((0, SEQ_LEN, N_FEATURES), dtype=np.float32),
            np.empty((0,), dtype=np.float32),
            np.empty((0, GRID, GRID), dtype=np.float32),
            np.empty((0,), dtype=np.float32),
            [],
        )

    return (
        np.array(lstm_x, dtype=np.float32),
        np.array(lstm_y, dtype=np.float32),
        np.array(cnn_x, dtype=np.float32),
        np.array(cnn_y, dtype=np.float32),
        meta,
    )


def compute_class_weights(y: np.ndarray) -> dict[int, float] | None:
    if len(y) == 0:
        return None
    pos = int(np.sum(y >= 0.5))
    neg = int(len(y) - pos)
    if pos == 0 or neg == 0:
        return None
    total = float(len(y))
    return {0: total / (2.0 * neg), 1: total / (2.0 * pos)}


def score_binary_predictions(
    meta: list[dict],
    probs: np.ndarray,
    threshold: float = DEFAULT_MOTION_THRESHOLD,
) -> dict[str, Any]:
    samples = [
        EvaluationSample(
            timestamp_ms=int(m["timestamp_ms"]),
            ground_truth_label=str(m["label"]),
            predicted_motion_active=float(p) >= threshold,
            predicted_confidence=float(p),
        )
        for m, p in zip(meta, probs)
    ]
    return evaluate_predictions(samples).to_dict()


def _load_zone_labels(connection_string: str) -> dict[str, list[dict]]:
    labels: dict[str, list[dict]] = {}
    try:
        conn = _pyodbc_connect(connection_string)
        cur = conn.cursor()
        cur.execute("""
            SELECT BatchId, X, Y, Radius, OccupancyConfidence, MotionConfidence
            FROM dbo.Zone_State
            WHERE BatchId IS NOT NULL
            ORDER BY TimestampMs ASC
        """)
        for row in cur.fetchall():
            bid = str(row[0])
            labels.setdefault(bid, []).append({
                "x": float(row[1]),
                "y": float(row[2]),
                "radius": float(row[3]),
                "occupancy": float(row[4]),
                "motion": float(row[5]),
            })
        conn.close()
        for bid in labels:
            labels[bid] = sorted(labels[bid], key=lambda z: -z["occupancy"])[:MAX_ZONES]
        logger.info("Loaded zone labels for %d batches.", len(labels))
    except Exception as ex:
        logger.warning("Zone label load failed (%s).", ex)
    return labels


def _load_batches(connection_string: str, max_rows: int) -> list[BatchRecord]:
    try:
        import pyodbc  # type: ignore  # noqa: F401
    except ImportError:
        logger.warning("pyodbc not installed — cannot load SQL batches.")
        return []

    by_batch: dict[str, list[dict]] = {}
    labels: dict[str, float] = {}
    batch_times: dict[str, int] = {}
    row_count = 0

    try:
        conn = _pyodbc_connect(connection_string)
        cur = conn.cursor()
        cur.execute(_feature_select(max_rows))
        cols = [c[0] for c in cur.description]
        while True:
            chunk = cur.fetchmany(FETCH_SIZE)
            if not chunk:
                break
            for raw in chunk:
                row = dict(zip(cols, raw))
                bid = str(row["BatchId"])
                ts = int(row["TimestampMs"])
                by_batch.setdefault(bid, []).append(_row_to_signal(row))
                labels[bid] = max(labels.get(bid, 0.0), float(row.get("MotionConfidence") or 0.0))
                batch_times[bid] = min(batch_times.get(bid, ts), ts)
                row_count += 1
                if row_count % LOG_EVERY_ROWS == 0:
                    logger.info("Loaded %d rows (%d batches)...", row_count, len(by_batch))
        conn.close()

        ordered_ids = sorted(by_batch.keys(), key=lambda k: batch_times[k])
        batches = [(k, by_batch[k], labels[k]) for k in ordered_ids]
        logger.info("Loaded %d feature rows → %d batches from SQL.", row_count, len(batches))
        return batches
    except Exception as ex:
        logger.warning("SQL load failed (%s).", ex)
        return []


def _synthetic_batches(n: int = 400) -> list[BatchRecord]:
    batches: list[BatchRecord] = []
    rng = np.random.default_rng(42)
    for i in range(n):
        motion = rng.random() > 0.6
        scale = 4.0 if motion else 0.5
        count = rng.integers(3, 12)
        batch = []
        for j in range(count):
            var = abs(rng.normal(scale, 0.8))
            batch.append({
                "bssid": f"aa:bb:cc:{i:02x}:{j:02x}:00",
                "raw_rssi": int(-40 - rng.integers(10, 50)),
                "variance": float(var),
                "entropy": float(abs(rng.normal(scale * 0.4, 0.2))),
                "cross_correlation": float(rng.uniform(0, 0.8)),
                "spectral_energy": float(abs(rng.normal(scale, 0.5))),
                "change_rate": float(rng.normal(0, scale * 0.3)),
            })
        label = min(1.0, max(s["variance"] for s in batch) / 6.0)
        batches.append((f"synth_{i}", batch, label))
    return batches


def build_lstm_dataset(batches: list[BatchRecord]):
    xs, ys = [], []
    window: list[np.ndarray] = []
    for _, batch, label in batches:
        feat = _extract_seq_features(batch)
        window.append(feat)
        if len(window) > SEQ_LEN:
            window.pop(0)
        if len(window) >= SEQ_LEN:
            xs.append(np.array(window, dtype=np.float32))
            ys.append(float(label))
    return np.array(xs), np.array(ys, dtype=np.float32)


def build_cnn_dataset(
    batches: list[BatchRecord],
    bearings: dict[str, float],
    map_radius_m: float,
):
    xs, ys = [], []
    for _, batch, label in batches:
        positions = positions_from_signals(batch, bearings, map_radius_m)
        grid = build_activity_grid(batch, positions)
        norm = normalize_activity_grid(grid)
        xs.append(norm)
        ys.append(float(label))
    return np.array(xs, dtype=np.float32), np.array(ys, dtype=np.float32)


def _zones_to_vector(zones: list[dict]) -> np.ndarray:
    out = np.zeros((MAX_ZONES, ZONE_DIM), dtype=np.float32)
    for i, z in enumerate(zones[:MAX_ZONES]):
        out[i] = [
            float(z["x"]), float(z["y"]), float(z["radius"]),
            float(z["occupancy"]), float(z["motion"]),
        ]
    return out.flatten()


def build_zone_dataset(
    batches: list[BatchRecord],
    zone_labels: dict[str, list[dict]],
    bearings: dict[str, float],
    map_radius_m: float,
):
    xs, ys = [], []
    for batch_id, batch, _ in batches:
        zones = zone_labels.get(batch_id)
        if not zones:
            continue
        positions = positions_from_signals(batch, bearings, map_radius_m)
        grid = build_activity_grid(batch, positions)
        norm = normalize_activity_grid(grid)
        xs.append(norm)
        ys.append(_zones_to_vector(zones))
    return np.array(xs, dtype=np.float32), np.array(ys, dtype=np.float32)


def _fit_batch_size(n_samples: int) -> int:
    if n_samples >= 100_000:
        return 256
    if n_samples >= 10_000:
        return 128
    return 32


def _backup_model(target: Path, backup_root: Path) -> None:
    if not target.exists():
        return
    stamp = datetime.now(timezone.utc).strftime("%Y%m%d_%H%M%S")
    bdir = backup_root / stamp
    bdir.mkdir(parents=True, exist_ok=True)
    shutil.copy2(target, bdir / target.name)
    logger.info("Backed up %s → %s", target.name, bdir / target.name)


def train_lstm(
    x: np.ndarray,
    y: np.ndarray,
    epochs: int,
    out_dir: Path,
    binary: bool = False,
) -> tuple[Path | None, Any]:
    out_dir.mkdir(parents=True, exist_ok=True)
    batch_size = _fit_batch_size(len(x))
    class_weight = compute_class_weights(y) if binary else None
    loss = "binary_crossentropy" if binary else "mse"
    try:
        from tensorflow import keras  # type: ignore
        from tensorflow.keras import layers  # type: ignore

        model = keras.Sequential([
            layers.Input(shape=(SEQ_LEN, N_FEATURES)),
            layers.LSTM(32, return_sequences=False),
            layers.Dropout(0.2),
            layers.Dense(16, activation="relu"),
            layers.Dense(1, activation="sigmoid"),
        ])
        model.compile(optimizer="adam", loss=loss, metrics=["mae"])
        val_split = 0.15 if len(x) >= 40 else 0.0
        monitor = "val_loss" if val_split > 0 else "loss"
        callbacks = [keras.callbacks.EarlyStopping(monitor=monitor, patience=4, restore_best_weights=True)]
        model.fit(
            x, y, epochs=epochs, batch_size=batch_size,
            validation_split=val_split, shuffle=True, class_weight=class_weight,
            callbacks=callbacks, verbose=1,
        )
        path = out_dir / "lstm_motion.keras"
        model.save(path)
        logger.info("Saved Keras LSTM → %s", path)
        return path, model
    except ImportError:
        logger.info("TensorFlow not available — training sklearn sequence model.")
    except Exception as ex:
        logger.warning("Keras LSTM training failed (%s) — sklearn fallback.", ex)

    import joblib  # type: ignore
    from sklearn.neural_network import MLPClassifier, MLPRegressor  # type: ignore

    if binary and len(np.unique(y >= 0.5)) == 2:
        model = MLPClassifier(hidden_layer_sizes=(64, 32), max_iter=300, random_state=42)
        model.fit(x.reshape(len(x), -1), (y >= 0.5).astype(int))
    else:
        model = MLPRegressor(hidden_layer_sizes=(64, 32), max_iter=300, random_state=42)
        model.fit(x.reshape(len(x), -1), y)
    path = out_dir / "lstm_motion.joblib"
    joblib.dump(model, path)
    logger.info("Saved sklearn sequence model → %s", path)
    return path, model


def train_cnn(
    x: np.ndarray,
    y: np.ndarray,
    epochs: int,
    out_dir: Path,
    binary: bool = False,
) -> tuple[Path | None, Any]:
    out_dir.mkdir(parents=True, exist_ok=True)
    batch_size = _fit_batch_size(len(x))
    class_weight = compute_class_weights(y) if binary else None
    loss = "binary_crossentropy" if binary else "mse"
    try:
        from tensorflow import keras  # type: ignore
        from tensorflow.keras import layers  # type: ignore

        x4 = x.reshape(-1, GRID, GRID, 1)
        model = keras.Sequential([
            layers.Input(shape=(GRID, GRID, 1)),
            layers.Conv2D(16, 3, activation="relu", padding="same"),
            layers.MaxPooling2D(2),
            layers.Conv2D(32, 3, activation="relu", padding="same"),
            layers.GlobalAveragePooling2D(),
            layers.Dense(16, activation="relu"),
            layers.Dense(1, activation="sigmoid"),
        ])
        model.compile(optimizer="adam", loss=loss, metrics=["mae"])
        val_split = 0.15 if len(x) >= 40 else 0.0
        monitor = "val_loss" if val_split > 0 else "loss"
        callbacks = [keras.callbacks.EarlyStopping(monitor=monitor, patience=4, restore_best_weights=True)]
        model.fit(
            x4, y, epochs=epochs, batch_size=batch_size,
            validation_split=val_split, shuffle=True, class_weight=class_weight,
            callbacks=callbacks, verbose=1,
        )
        path = out_dir / "cnn_heatmap.keras"
        model.save(path)
        logger.info("Saved Keras CNN → %s", path)
        return path, model
    except ImportError:
        logger.info("TensorFlow not available — training sklearn CNN proxy.")
    except Exception as ex:
        logger.warning("Keras CNN training failed (%s) — sklearn fallback.", ex)

    import joblib  # type: ignore
    from sklearn.neural_network import MLPClassifier, MLPRegressor  # type: ignore

    if binary and len(np.unique(y >= 0.5)) == 2:
        model = MLPClassifier(hidden_layer_sizes=(128, 64), max_iter=300, random_state=42)
        model.fit(x.reshape(len(x), -1), (y >= 0.5).astype(int))
    else:
        model = MLPRegressor(hidden_layer_sizes=(128, 64), max_iter=300, random_state=42)
        model.fit(x.reshape(len(x), -1), y)
    path = out_dir / "cnn_heatmap.joblib"
    joblib.dump(model, path)
    logger.info("Saved sklearn CNN proxy → %s", path)
    return path, model


def _predict_probs(model: Any, x: np.ndarray, is_cnn: bool) -> np.ndarray:
    if hasattr(model, "predict_proba"):
        return np.asarray(model.predict_proba(x.reshape(len(x), -1))[:, 1], dtype=np.float32)
    if is_cnn and "keras" in type(model).__module__:
        return np.asarray(model(x.reshape(-1, GRID, GRID, 1), training=False).numpy().flatten(), dtype=np.float32)
    if "keras" in type(model).__module__:
        return np.asarray(model(x, training=False).numpy().flatten(), dtype=np.float32)
    return np.clip(np.asarray(model.predict(x.reshape(len(x), -1)), dtype=np.float32), 0.0, 1.0)


def train_zone(x: np.ndarray, y: np.ndarray, epochs: int, out_dir: Path) -> None:
    if len(x) < 32:
        logger.warning("Only %d zone samples — skipping zone model training.", len(x))
        return

    out_dir.mkdir(parents=True, exist_ok=True)
    batch_size = _fit_batch_size(len(x))
    out_dim = MAX_ZONES * ZONE_DIM
    try:
        from tensorflow import keras  # type: ignore
        from tensorflow.keras import layers  # type: ignore

        x4 = x.reshape(-1, GRID, GRID, 1)
        model = keras.Sequential([
            layers.Input(shape=(GRID, GRID, 1)),
            layers.Conv2D(16, 3, activation="relu", padding="same"),
            layers.MaxPooling2D(2),
            layers.Conv2D(32, 3, activation="relu", padding="same"),
            layers.MaxPooling2D(2),
            layers.Conv2D(16, 3, activation="relu", padding="same"),
            layers.Flatten(),
            layers.Dense(64, activation="relu"),
            layers.Dropout(0.2),
            layers.Dense(out_dim, activation="sigmoid"),
        ])
        model.compile(optimizer="adam", loss="mse", metrics=["mae"])
        model.fit(x4, y, epochs=epochs, batch_size=batch_size, validation_split=0.15, verbose=1)
        path = out_dir / "zone_model.keras"
        model.save(path)
        logger.info("Saved Keras zone model → %s", path)
        return
    except ImportError:
        logger.info("TensorFlow not available — training sklearn zone proxy.")
    except Exception as ex:
        logger.warning("Keras zone training failed (%s) — sklearn fallback.", ex)

    import joblib  # type: ignore
    from sklearn.neural_network import MLPRegressor  # type: ignore

    model = MLPRegressor(hidden_layer_sizes=(256, 128), max_iter=400, random_state=42)
    model.fit(x.reshape(len(x), -1), y)
    joblib.dump(model, out_dir / "zone_model.joblib")
    logger.info("Saved sklearn zone model → %s", out_dir / "zone_model.joblib")


def _run_real_training(args, cs: str, out_dir: Path, bearings: dict[str, float]) -> int:
    try:
        sessions = _load_labeled_sessions(cs)
    except Exception as ex:
        logger.error("Failed to read dbo.Labeled_Sessions (%s).", ex)
        return 2

    if not sessions:
        logger.error(
            "NO completed sessions in dbo.Labeled_Sessions. Refusing to self-distill or invent "
            "synthetic data in '--mode real'. Record labeled sessions in Control Center → "
            "Performance & Accuracy (e.g., empty_room, person_walking, wifi_interference)."
        )
        return 2

    records = _load_batches_for_sessions(cs, sessions, args.max_rows)
    if not records:
        logger.error("Completed labeled sessions exist (%d), but no matching dbo.WiFi_Features rows fell inside their timestamps.", len(sessions))
        return 2

    train_ids, test_ids = split_sessions_stratified(sessions, test_ratio=args.test_split, seed=42)
    lstm_tr, y_tr, cnn_tr, cy_tr, _ = build_real_datasets(records, set(train_ids), bearings, args.map_radius_m)
    lstm_te, _, cnn_te, _, test_meta = build_real_datasets(records, set(test_ids), bearings, args.map_radius_m)

    pos_tr = int(np.sum(y_tr >= 0.5))
    neg_tr = int(len(y_tr) - pos_tr)
    if len(y_tr) < SEQ_LEN or pos_tr == 0 or neg_tr == 0:
        logger.error(
            "Insufficient ground-truth training data: total=%d, positive_motion=%d, negative_static=%d. "
            "Record at least one motion session (e.g. person_walking) AND one non-motion session "
            "(e.g. empty_room / person_stationary / wifi_interference) before training.",
            len(y_tr), pos_tr, neg_tr,
        )
        return 2

    cand_dir = out_dir / "candidates"
    cand_dir.mkdir(parents=True, exist_ok=True)
    logger.info(
        "REAL ground-truth split: %d train session(s) (%d batches: pos=%d, neg=%d) | %d test session(s) (%d batches)",
        len(train_ids), len(y_tr), pos_tr, neg_tr, len(test_ids), len(test_meta),
    )

    lstm_path, lstm_model = train_lstm(lstm_tr, y_tr, args.epochs, cand_dir, binary=True)
    cnn_path, cnn_model = train_cnn(cnn_tr, cy_tr, args.epochs, cand_dir, binary=True)

    report: dict[str, Any] = {
        "trained_at_utc": datetime.now(timezone.utc).isoformat(),
        "mode": "real",
        "epochs": args.epochs,
        "train_sessions": len(train_ids),
        "test_sessions": len(test_ids),
        "train_batches": int(len(y_tr)),
        "train_positive": pos_tr,
        "train_negative": neg_tr,
        "test_batches": len(test_meta),
        "zone_training": "skipped (Labeled_Sessions has activity labels, not ground-truth XY coordinates)",
        "promoted": {},
        "holdout_metrics": {},
    }

    if test_meta:
        rule_probs = np.array([m["rule_score"] for m in test_meta], dtype=np.float32)
        lstm_probs = _predict_probs(lstm_model, lstm_te, is_cnn=False)
        cnn_probs = _predict_probs(cnn_model, cnn_te, is_cnn=True)
        ens_probs = np.maximum.reduce([rule_probs, lstm_probs * 0.85, cnn_probs * 0.75])

        m_rule = score_binary_predictions(test_meta, rule_probs)
        m_lstm = score_binary_predictions(test_meta, lstm_probs)
        m_cnn = score_binary_predictions(test_meta, cnn_probs)
        m_ens = score_binary_predictions(test_meta, ens_probs)
        report["holdout_metrics"] = {
            "rule_baseline": m_rule,
            "lstm": m_lstm,
            "cnn": m_cnn,
            "ensemble": m_ens,
        }
        logger.info("HOLDOUT RULE     : P=%.3f R=%.3f F1=%.3f FA/hr=%.1f", m_rule["precision"], m_rule["recall"], m_rule["f1"], m_rule["false_alarms_per_hour"])
        logger.info("HOLDOUT LSTM     : P=%.3f R=%.3f F1=%.3f FA/hr=%.1f", m_lstm["precision"], m_lstm["recall"], m_lstm["f1"], m_lstm["false_alarms_per_hour"])
        logger.info("HOLDOUT CNN      : P=%.3f R=%.3f F1=%.3f FA/hr=%.1f", m_cnn["precision"], m_cnn["recall"], m_cnn["f1"], m_cnn["false_alarms_per_hour"])
        logger.info("HOLDOUT ENSEMBLE : P=%.3f R=%.3f F1=%.3f FA/hr=%.1f", m_ens["precision"], m_ens["recall"], m_ens["f1"], m_ens["false_alarms_per_hour"])

        has_pos_te = any(m["target"] >= 0.5 for m in test_meta)
        has_neg_te = any(m["target"] < 0.5 for m in test_meta)
        if has_pos_te and has_neg_te:
            lstm_promote = bool(args.force or (m_lstm["f1"] > 0.0 and m_lstm["f1"] >= m_rule["f1"]))
            cnn_promote = bool(args.force or (m_cnn["f1"] > 0.0 and m_cnn["f1"] >= m_rule["f1"]))
        else:
            logger.warning("Holdout split lacks both classes — refusing auto-promotion without --force.")
            lstm_promote = bool(args.force)
            cnn_promote = bool(args.force)
    else:
        logger.warning("Only 1 session per class — no holdout evaluation possible. Keeping models in models/candidates/ unless --force.")
        lstm_promote = bool(args.force)
        cnn_promote = bool(args.force)

    for key, cand_path, promote in (
        ("lstm", lstm_path, lstm_promote),
        ("cnn", cnn_path, cnn_promote),
    ):
        if cand_path is None:
            report["promoted"][key] = False
            continue
        if promote:
            dest = out_dir / cand_path.name
            _backup_model(dest, out_dir / "backups")
            shutil.copy2(cand_path, dest)
            logger.info("PROMOTED %s → %s", key.upper(), dest)
            report["promoted"][key] = True
        else:
            logger.info("HELD BACK %s (kept at %s — did not beat rule baseline or no holdout split).", key.upper(), cand_path)
            report["promoted"][key] = False

    if args.train_zone_self:
        logger.warning("--train-zone-self enabled: training zone_model from self-generated dbo.Zone_State.")
        zone_labels = _load_zone_labels(cs)
        legacy_batches = _load_batches(cs, args.max_rows)
        zx, zy = build_zone_dataset(legacy_batches, zone_labels, bearings, args.map_radius_m)
        train_zone(zx, zy, args.epochs, out_dir)
        report["zone_training"] = "self-distilled (--train-zone-self)"

    report_path = out_dir / "last_training_report.json"
    report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    logger.info("Wrote training report → %s", report_path)
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Train StarSensing LSTM + CNN (+ optional zone) models")
    parser.add_argument(
        "--mode",
        choices=("real", "heuristic-legacy", "synthetic-demo"),
        default="real",
        help="Default 'real' trains strictly from dbo.Labeled_Sessions (no fake/self labels).",
    )
    parser.add_argument("--connection-string", default=None)
    parser.add_argument("--epochs", type=int, default=20)
    parser.add_argument("--models-dir", default="models")
    parser.add_argument("--max-rows", type=int, default=0, help="Max WiFi_Features rows (0 = all)")
    parser.add_argument("--map-radius-m", type=float, default=30.0)
    parser.add_argument("--test-split", type=float, default=0.25, help="Fraction of whole sessions held out for test")
    parser.add_argument("--force", action="store_true", help="Promote candidate models even without beating rule baseline")
    parser.add_argument("--train-zone-self", action="store_true", help="Legacy: self-distill zone_model from dbo.Zone_State")
    args = parser.parse_args()

    cs = resolve_connection_string(args.connection_string)
    out_dir = Path(args.models_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    bearings = load_bearings_from_sql(cs)
    logger.info("Mode=%s | Using %d calibrated bearings.", args.mode, len(bearings))

    if args.mode == "real":
        return _run_real_training(args, cs, out_dir, bearings)

    if args.mode == "synthetic-demo":
        logger.warning("SYNTHETIC DEMO MODE — outputs DO NOT measure real-world accuracy.")
        batches = _synthetic_batches()
        target_dir = out_dir if args.force else (out_dir / "candidates")
        lstm_x, lstm_y = build_lstm_dataset(batches)
        cnn_x, cnn_y = build_cnn_dataset(batches, bearings, args.map_radius_m)
        train_lstm(lstm_x, lstm_y, args.epochs, target_dir)
        train_cnn(cnn_x, cnn_y, args.epochs, target_dir)
        return 0

    # heuristic-legacy
    logger.warning("HEURISTIC-LEGACY MODE — self-distills WiFi_Features.MotionConfidence (cannot beat rule baseline).")
    zone_labels = _load_zone_labels(cs)
    batches = _load_batches(cs, args.max_rows)
    if len(batches) < SEQ_LEN + 5:
        logger.error("Not enough SQL batches (%d) for legacy training.", len(batches))
        return 2
    lstm_x, lstm_y = build_lstm_dataset(batches)
    cnn_x, cnn_y = build_cnn_dataset(batches, bearings, args.map_radius_m)
    train_lstm(lstm_x, lstm_y, args.epochs, out_dir)
    train_cnn(cnn_x, cnn_y, args.epochs, out_dir)
    if args.train_zone_self:
        zx, zy = build_zone_dataset(batches, zone_labels, bearings, args.map_radius_m)
        train_zone(zx, zy, args.epochs, out_dir)
    logger.info("Done. Restart Python server to load new models.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
