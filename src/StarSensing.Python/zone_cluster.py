"""Dynamic A-Z spatial activity zone clustering with hysteresis and Hungarian tracking.

RSSI does not provide exact physical room boundaries or 3D human coordinates.
Every zone carries an explicit uncertainty score and is labeled "LOCATION UNCERTAIN"
when spatial evidence (AP count, calibrated bearings, or signal strength) is insufficient.
"""

from __future__ import annotations

import logging

import numpy as np
from scipy.optimize import linear_sum_assignment
from sklearn.cluster import KMeans

from map_geometry import meters_to_normalized, stable_hash_bearing

logger = logging.getLogger(__name__)

ZONE_COLORS = [
    "#00f0d0", "#4c7dff", "#22c55e", "#f97316", "#a855f7", "#06b6d4",
    "#ec4899", "#84cc16", "#eab308", "#ef4444", "#10b981", "#8b5cf6",
    "#14b8a6", "#f59e0b", "#38bdf8", "#fb7185", "#4ade80", "#818cf8",
    "#2dd4bf", "#fb923c", "#c084fc", "#60a5fa", "#a3e635", "#facc15",
    "#f87171", "#34d399",
]


def compute_zone_uncertainty(
    supporting_ap_count: int,
    calibrated_fraction: float,
    motion_confidence: float,
) -> tuple[float, bool, str]:
    """Return (uncertainty 0..1, is_uncertain, status_label)."""
    ap_term = (
        0.0 if supporting_ap_count >= 4
        else (0.2 if supporting_ap_count == 3 else (0.45 if supporting_ap_count == 2 else 0.7))
    )
    cal_term = (1.0 - max(0.0, min(1.0, calibrated_fraction))) * 0.45
    weak_term = 0.2 if motion_confidence < 0.15 else 0.0
    uncertainty = float(max(0.0, min(1.0, ap_term + cal_term + weak_term)))
    is_uncertain = (
        supporting_ap_count < 2
        or uncertainty >= 0.6
        or (calibrated_fraction <= 0.0 and supporting_ap_count < 3)
    )
    if is_uncertain:
        return uncertainty, True, "LOCATION UNCERTAIN"
    if uncertainty >= 0.35 or motion_confidence < 0.25:
        return uncertainty, False, "LOW CONFIDENCE"
    return uncertainty, False, "ACTIVE"


def _jaccard(a: set[str], b: set[str]) -> float:
    if not a and not b:
        return 0.0
    union = len(a | b)
    return float(len(a & b) / union) if union > 0 else 0.0


class ZoneClusterer:
    """Clusters live APs into 1..26 persistent spatial activity zones (Zone A..Z)."""

    def __init__(
        self,
        max_zones: int = 26,
        min_aps_per_zone: int = 2,
        hysteresis_batches: int = 3,
        missing_grace_batches: int = 6,
    ):
        self.max_zones = max(1, min(26, int(max_zones)))
        self.min_aps_per_zone = max(1, int(min_aps_per_zone))
        self.hysteresis_batches = max(1, int(hysteresis_batches))
        self.missing_grace_batches = max(1, int(missing_grace_batches))

        # Zone-count hysteresis state
        self._active_k: int | None = None
        self._pending_k: int | None = None
        self._pending_k_streak: int = 0

        # Persistent slot registry: slot_idx (0..25) -> {x, y, bssids, missed}
        self._slots: dict[int, dict] = {}

    @property
    def active_k(self) -> int:
        return self._active_k or 0

    def reset(self) -> None:
        self._active_k = None
        self._pending_k = None
        self._pending_k_streak = 0
        self._slots.clear()

    def _select_k(self, n_signals: int) -> int:
        if n_signals <= 1:
            target_k = 1
        else:
            target_k = max(1, min(self.max_zones, n_signals // self.min_aps_per_zone))
        target_k = min(target_k, n_signals)

        if self._active_k is None:
            self._active_k = target_k
            return target_k

        if target_k == self._active_k:
            self._pending_k = None
            self._pending_k_streak = 0
            return self._active_k

        if self._pending_k == target_k:
            self._pending_k_streak += 1
        else:
            self._pending_k = target_k
            self._pending_k_streak = 1

        if self._pending_k_streak >= self.hysteresis_batches:
            self._active_k = target_k
            self._pending_k = None
            self._pending_k_streak = 0

        # Never request more clusters than available data points.
        return max(1, min(self._active_k, n_signals))

    def _assign_persistent_slots(self, candidates: list[dict]) -> list[dict]:
        """Match candidate clusters to persistent Zone A..Z slots using Hungarian assignment."""
        existing_ids = sorted(self._slots.keys())
        assigned_slot: dict[int, int] = {}
        used_slots: set[int] = set()

        if existing_ids and candidates:
            cost = np.zeros((len(existing_ids), len(candidates)), dtype=np.float64)
            for r, slot_idx in enumerate(existing_ids):
                prev = self._slots[slot_idx]
                for c, cand in enumerate(candidates):
                    dist = float(np.hypot(cand["x"] - prev["x"], cand["y"] - prev["y"]))
                    dist_norm = min(1.0, dist / 1.415)
                    ap_sim = _jaccard(prev["bssids"], cand["bssids"])
                    cost[r, c] = 0.65 * dist_norm + 0.35 * (1.0 - ap_sim)

            row_ind, col_ind = linear_sum_assignment(cost)
            for r, c in zip(row_ind, col_ind):
                if cost[r, c] <= 0.72:
                    slot_idx = existing_ids[r]
                    assigned_slot[c] = slot_idx
                    used_slots.add(slot_idx)

        # Allocate lowest free slot (0..25 => Zone A..Z) for genuinely new clusters,
        # ordered geographically by compass angle for deterministic initial naming.
        unmatched = [c for c in range(len(candidates)) if c not in assigned_slot]
        unmatched.sort(key=lambda c: candidates[c]["angle_deg"])
        for c in unmatched:
            free_slot = next((idx for idx in range(self.max_zones) if idx not in self._slots and idx not in used_slots), None)
            if free_slot is None:
                # Re-use oldest parked slot if all 26 labels are occupied.
                parked = [idx for idx in range(self.max_zones) if idx not in used_slots]
                free_slot = max(parked, key=lambda idx: self._slots.get(idx, {}).get("missed", 0)) if parked else 0
            assigned_slot[c] = free_slot
            used_slots.add(free_slot)

        # Update persistent registry and prune slots absent past grace window.
        for slot_idx in list(self._slots.keys()):
            if slot_idx not in used_slots:
                self._slots[slot_idx]["missed"] += 1
                if self._slots[slot_idx]["missed"] >= self.missing_grace_batches:
                    self._slots.pop(slot_idx, None)

        zones: list[dict] = []
        for c, cand in enumerate(candidates):
            slot_idx = assigned_slot[c]
            self._slots[slot_idx] = {
                "x": cand["x"],
                "y": cand["y"],
                "bssids": cand["bssids"],
                "missed": 0,
            }
            letter = chr(65 + slot_idx)
            zones.append({
                "zone_id": f"zone_{letter.lower()}",
                "name": f"Zone {letter}",
                "x": cand["x"],
                "y": cand["y"],
                "radius": cand["radius"],
                "occupancy_confidence": cand["occupancy_confidence"],
                "motion_confidence": cand["motion_confidence"],
                "color": "#eab308" if cand["is_uncertain"] else ZONE_COLORS[slot_idx % len(ZONE_COLORS)],
                "uncertainty": cand["uncertainty"],
                "is_uncertain": cand["is_uncertain"],
                "status_label": cand["status_label"],
                "intensity": cand["intensity"],
                "supporting_ap_count": cand["supporting_ap_count"],
                "member_bssids": sorted(cand["bssids"]),
            })
        return zones

    def infer_zones(
        self,
        processed_signals: list[dict],
        positions: dict[str, tuple[float, float]] | None = None,
        calibrated_bssids: set[str] | None = None,
    ) -> list[dict]:
        if not processed_signals:
            return []

        calibrated = {b.upper() for b in (calibrated_bssids or set())}
        n_clusters = self._select_k(len(processed_signals))

        if n_clusters == 1:
            members = list(processed_signals)
            labels = np.zeros(len(members), dtype=int)
        else:
            features = []
            for s in processed_signals:
                px, py = self._position(s["bssid"], positions)
                var_n = min(1.0, max(0.0, float(s.get("variance", 0.0))) / 6.0)
                ent_n = min(1.0, max(0.0, float(s.get("entropy", 0.0))) / 3.0)
                features.append([px * 3.0, py * 3.0, var_n * 0.4, ent_n * 0.3])
            X = np.array(features, dtype=float)
            try:
                km = KMeans(n_clusters=n_clusters, n_init=10, random_state=42)
                labels = km.fit_predict(X)
            except Exception as ex:
                logger.warning("KMeans failed: %s", ex)
                labels = np.zeros(len(processed_signals), dtype=int)

        candidates: list[dict] = []
        raw_intensities: list[float] = []
        for cluster_id in range(n_clusters):
            members = [processed_signals[i] for i, lb in enumerate(labels) if lb == cluster_id]
            if not members:
                continue

            avg_var = float(np.mean([m.get("variance", 0.0) for m in members]))
            avg_ent = float(np.mean([m.get("entropy", 0.0) for m in members]))
            motion = float(min(1.0, avg_var / 6.0))
            occupancy = float(min(1.0, (avg_var / 6.0) * 0.6 + (avg_ent / 3.0) * 0.4))

            pts = [self._position(m["bssid"], positions) for m in members]
            cx = float(np.clip(np.mean([p[0] for p in pts]), 0.05, 0.95))
            cy = float(np.clip(np.mean([p[1] for p in pts]), 0.05, 0.95))
            spread = float(np.std([p[0] for p in pts]) + np.std([p[1] for p in pts])) * 0.5
            cal_frac = sum(1 for m in members if m["bssid"].upper() in calibrated) / len(members)
            unc, is_unc, status = compute_zone_uncertainty(len(members), cal_frac, motion)
            radius = float(np.clip(0.08 + spread + unc * 0.10, 0.08, 0.34))
            angle_deg = (float(np.degrees(np.arctan2(cx - 0.5, cy - 0.5))) + 360.0) % 360.0

            raw_intensities.append(motion)
            candidates.append({
                "angle_deg": angle_deg,
                "x": cx,
                "y": cy,
                "radius": radius,
                "occupancy_confidence": occupancy,
                "motion_confidence": motion,
                "uncertainty": unc,
                "is_uncertain": is_unc,
                "status_label": status,
                "intensity": motion,
                "supporting_ap_count": len(members),
                "bssids": {m["bssid"].upper() for m in members},
            })

        max_i = max(raw_intensities) if raw_intensities else 0.0
        if max_i > 1e-6:
            for cand in candidates:
                cand["intensity"] = float(np.clip(cand["motion_confidence"] / max_i, 0.0, 1.0))

        zones = self._assign_persistent_slots(candidates)
        zones.sort(key=lambda z: (not z["is_uncertain"], z["motion_confidence"], z["occupancy_confidence"]), reverse=True)
        return zones

    @staticmethod
    def _position(bssid: str, positions: dict[str, tuple[float, float]] | None) -> tuple[float, float]:
        if positions:
            if bssid in positions:
                return positions[bssid]
            up = bssid.upper()
            if up in positions:
                return positions[up]
        return meters_to_normalized(stable_hash_bearing(bssid), 12.0)
