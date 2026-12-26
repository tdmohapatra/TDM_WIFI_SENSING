"""Shared map geometry: bearings, RSSI distance, normalized floor-plan coordinates."""

from __future__ import annotations

import math

DEFAULT_MAP_RADIUS_M = 30.0
TX_POWER_DBM = -40.0
PATH_LOSS_N = 2.7


def stable_hash_bearing(bssid: str) -> float:
    """Match dashboard SelectableNetwork.EstimateBearingFromBssid (FNV-1a)."""
    fnv_offset = 2166136261
    fnv_prime = 16777619
    h = fnv_offset
    for c in bssid:
        h ^= ord(c.upper())
        h = (h * fnv_prime) & 0xFFFFFFFF
    return float(h % 360)


def rssi_to_distance_m(rssi_dbm: float) -> float:
    if not math.isfinite(rssi_dbm):
        return 10.0
    clamped = max(-120.0, min(0.0, float(rssi_dbm)))
    return float(math.pow(10.0, (TX_POWER_DBM - clamped) / (10.0 * PATH_LOSS_N)))


def polar_to_meters(bearing_deg: float, distance_m: float) -> tuple[float, float]:
    rad = math.radians(bearing_deg)
    dist = max(0.05, distance_m)
    return dist * math.sin(rad), dist * math.cos(rad)


def meters_to_normalized(
    bearing_deg: float,
    distance_m: float,
    map_radius_m: float = DEFAULT_MAP_RADIUS_M,
) -> tuple[float, float]:
    east, north = polar_to_meters(bearing_deg, distance_m)
    span = max(5.0, map_radius_m) * 2.0
    x = max(0.0, min(1.0, 0.5 + east / span))
    y = max(0.0, min(1.0, 0.5 + north / span))
    return x, y


def build_router_positions(
    rssi_by_bssid: dict[str, float],
    bearings: dict[str, float],
    map_radius_m: float = DEFAULT_MAP_RADIUS_M,
) -> dict[str, tuple[float, float]]:
    """Map BSSID → normalized (x, y) using calibrated or estimated bearing + RSSI distance."""
    positions: dict[str, tuple[float, float]] = {}
    for bssid, rssi in rssi_by_bssid.items():
        if bssid.upper() in bearings:
            bearing = bearings[bssid.upper()]
        elif bssid in bearings:
            bearing = bearings[bssid]
        else:
            bearing = stable_hash_bearing(bssid)
        dist = rssi_to_distance_m(float(rssi))
        positions[bssid] = meters_to_normalized(bearing, dist, map_radius_m)
    return positions


def positions_from_signals(
    signals: list[dict],
    bearings: dict[str, float],
    map_radius_m: float = DEFAULT_MAP_RADIUS_M,
) -> dict[str, tuple[float, float]]:
    rssi_map: dict[str, float] = {}
    for s in signals:
        bssid = s.get("bssid", "")
        if not bssid:
            continue
        raw = s.get("raw_rssi")
        if raw is None:
            raw = s.get("smoothed_rssi")
        rssi = -70.0 if raw is None else float(raw)
        rssi_map[bssid] = rssi
    return build_router_positions(rssi_map, bearings, map_radius_m)
