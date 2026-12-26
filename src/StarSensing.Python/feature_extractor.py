"""Per-router and batch-level Wi-Fi sensing features (timestamp-aware)."""

from __future__ import annotations

import numpy as np


def shannon_entropy(values: np.ndarray, bins: int = 8) -> float:
    """Shannon entropy of finite RSSI samples (higher = less stable)."""
    vals = values[np.isfinite(values)]
    if len(vals) < 2:
        return 0.0
    lo, hi = float(np.min(vals)), float(np.max(vals))
    if hi - lo < 1e-6:
        return 0.0
    counts, _ = np.histogram(vals, bins=bins, range=(lo, hi + 1e-6), density=False)
    counts = counts[counts > 0]
    if len(counts) == 0:
        return 0.0
    probs = counts / np.sum(counts)
    return float(-np.sum(probs * np.log2(probs + 1e-12)))


def _align_pair(
    t1: np.ndarray, v1: np.ndarray, t2: np.ndarray, v2: np.ndarray, tol_sec: float = 2.5
) -> tuple[np.ndarray, np.ndarray]:
    """Nearest-neighbor timestamp pairing without inventing intermediate samples."""
    a, b = [], []
    j = 0
    for i in range(len(t1)):
        while j + 1 < len(t2) and abs(t2[j + 1] - t1[i]) <= abs(t2[j] - t1[i]):
            j += 1
        if j < len(t2) and abs(t2[j] - t1[i]) <= tol_sec:
            a.append(v1[i])
            b.append(v2[j])
    return np.asarray(a, dtype=float), np.asarray(b, dtype=float)


def compute_cross_correlations(processed_signals: list[dict]) -> tuple[dict[str, float], float]:
    """
    Timestamp-aligned Pearson correlation between router RSSI windows.
    Returns per-BSSID mean correlation with others, and batch-level average.
    """
    if len(processed_signals) < 2:
        bssid = processed_signals[0]["bssid"] if processed_signals else ""
        return ({bssid: 0.0} if bssid else {}), 0.0

    bssids = [s["bssid"] for s in processed_signals]
    entries = []
    for s in processed_signals:
        hist = s.get("_history")
        if hist is None or len(hist) < 3:
            continue
        arr = np.asarray(hist, dtype=float)
        if np.std(arr) <= 1e-6:
            continue
        ts = s.get("_timestamps")
        ts_arr = np.asarray(ts, dtype=float) if ts is not None and len(ts) == len(arr) else None
        entries.append((s["bssid"], arr, ts_arr))

    if len(entries) < 2:
        return {b: 0.0 for b in bssids}, 0.0

    # Pairwise correlation (timestamp-aligned when timestamps are provided).
    per_router_vals: dict[str, list[float]] = {e[0]: [] for e in entries}
    pair_vals: list[float] = []
    for i in range(len(entries)):
        b1, v1, t1 = entries[i]
        for j in range(i + 1, len(entries)):
            b2, v2, t2 = entries[j]
            if t1 is not None and t2 is not None:
                a, b = _align_pair(t1, v1, t2, v2)
            else:
                min_len = min(len(v1), len(v2))
                a, b = v1[-min_len:], v2[-min_len:]
            if len(a) < 3:
                continue
            da = a - np.mean(a)
            db = b - np.mean(b)
            denom = float(np.sqrt(np.dot(da, da) * np.dot(db, db)))
            if denom <= 1e-12:
                continue
            r = float(np.dot(da, db) / denom)
            if not np.isfinite(r):
                r = 0.0
            else:
                r = max(-1.0, min(1.0, r))
            per_router_vals[b1].append(r)
            per_router_vals[b2].append(r)
            pair_vals.append(r)

    per_router = {b: 0.0 for b in bssids}
    for b, vals in per_router_vals.items():
        if vals:
            per_router[b] = float(np.mean(vals))

    batch_avg = float(np.mean(pair_vals)) if pair_vals else 0.0
    return per_router, batch_avg


def enrich_signals(processed_signals: list[dict]) -> tuple[list[dict], float]:
    """Add entropy and timestamp-aware cross_correlation to each processed signal dict."""
    for s in processed_signals:
        hist = s.get("_history")
        if hist is not None and len(hist) >= 2:
            s["entropy"] = shannon_entropy(np.asarray(hist, dtype=float))
        else:
            s["entropy"] = 0.0

    per_router, batch_corr = compute_cross_correlations(processed_signals)
    for s in processed_signals:
        s["cross_correlation"] = per_router.get(s["bssid"], 0.0)
        s.pop("_history", None)
        s.pop("_timestamps", None)

    return processed_signals, batch_corr


def stability_index(processed_signals: list[dict]) -> float:
    """0 = chaotic, 1 = perfectly stable."""
    if not processed_signals:
        return 1.0
    entropies = [s.get("entropy", 0.0) for s in processed_signals]
    max_ent = max(entropies) if entropies else 0.0
    # Normalized discrete Shannon entropy for 8 bins has theoretical max log2(8) = 3.0.
    return float(max(0.0, min(1.0, 1.0 - max_ent / 3.0)))
