"""Validation and safe defaults for src/StarSensing.Python/config.yaml.

Single authoritative source of shared sensing, zone, activity-sequence, attenuation,
and CSI defaults. Missing or malformed settings NEVER silently enable experimental ML
or CSI hardware ingestion.
"""
from __future__ import annotations

import logging
import math
from typing import Any

logger = logging.getLogger("StarSensing.Config")


def _strict_bool(section: dict, key: str, section_name: str, warnings: list[str]) -> bool:
    if key not in section:
        return False
    val = section[key]
    if isinstance(val, bool):
        return val
    warnings.append(f"{section_name}.{key}={val!r} is not a boolean; forcing False safely.")
    return False


def _bounded_float(
    section: dict,
    key: str,
    default: float,
    lo: float,
    hi: float,
    section_name: str,
    warnings: list[str],
) -> float:
    if key not in section:
        return default
    raw = section[key]
    if isinstance(raw, bool):
        warnings.append(f"{section_name}.{key}={raw!r} invalid float; using default {default}.")
        return default
    try:
        val = float(raw)
        if not math.isfinite(val):
            raise ValueError("non-finite")
    except (TypeError, ValueError):
        warnings.append(f"{section_name}.{key}={raw!r} invalid float; using default {default}.")
        return default
    if val < lo or val > hi:
        clamped = max(lo, min(hi, val))
        warnings.append(f"{section_name}.{key}={val} out of [{lo}, {hi}]; clamped to {clamped}.")
        return clamped
    return val


def _bounded_int(
    section: dict,
    key: str,
    default: int,
    lo: int,
    hi: int,
    section_name: str,
    warnings: list[str],
) -> int:
    if key not in section:
        return default
    raw = section[key]
    if isinstance(raw, bool):
        warnings.append(f"{section_name}.{key}={raw!r} invalid int; using default {default}.")
        return default
    try:
        val = int(raw)
        if isinstance(raw, float) and not raw.is_integer():
            raise ValueError("non-integer float")
    except (TypeError, ValueError):
        warnings.append(f"{section_name}.{key}={raw!r} invalid int; using default {default}.")
        return default
    if val < lo or val > hi:
        clamped = max(lo, min(hi, val))
        warnings.append(f"{section_name}.{key}={val} out of [{lo}, {hi}]; clamped to {clamped}.")
        return clamped
    return val


def _dict_section(raw: dict, name: str, warnings: list[str]) -> dict:
    val = raw.get(name)
    if val is None:
        return {}
    if not isinstance(val, dict):
        warnings.append(f"Section '{name}' must be a mapping; using defaults.")
        return {}
    return val


def validate_config(raw: Any) -> tuple[dict, list[str]]:
    """Return (normalized_config, warnings). Never raises on malformed config input."""
    warnings: list[str] = []
    if not isinstance(raw, dict):
        if raw is not None:
            warnings.append("Root config.yaml must be a mapping; using safe defaults.")
        raw = {}

    proc = _dict_section(raw, "processing", warnings)
    motion = _dict_section(raw, "motion", warnings)
    spatial = _dict_section(raw, "spatial", warnings)
    seq = _dict_section(raw, "activity_sequence", warnings)
    att = _dict_section(raw, "attenuation_suggestions", warnings)
    csi = _dict_section(raw, "csi", warnings)
    dist = _dict_section(raw, "disturbance", warnings)

    min_win = _bounded_float(seq, "min_window_sec", 5.0, 0.5, 300.0, "activity_sequence", warnings)
    max_win = _bounded_float(seq, "max_window_sec", 30.0, 1.0, 600.0, "activity_sequence", warnings)
    if max_win <= min_win:
        warnings.append(
            f"activity_sequence.max_window_sec ({max_win}) <= min_window_sec ({min_win}); adjusting max_window_sec to {min_win + 5.0}."
        )
        max_win = min_win + 5.0

    normalized = dict(raw)
    normalized["server_port"] = _bounded_int(raw, "server_port", 5051, 1024, 65535, "root", warnings)
    normalized["sample_rate_hz"] = _bounded_float(raw, "sample_rate_hz", 0.5, 0.05, 100.0, "root", warnings)
    normalized["window_size"] = _bounded_int(raw, "window_size", 12, 4, 512, "root", warnings)
    normalized["processing"] = {
        **proc,
        "window_size": _bounded_int(proc, "window_size", normalized["window_size"], 4, 512, "processing", warnings),
        "cutoff_frequency": _bounded_float(proc, "cutoff_frequency", 0.2, 0.01, 50.0, "processing", warnings),
        "motion_threshold": _bounded_float(proc, "motion_threshold", 3.0, 0.1, 50.0, "processing", warnings),
    }
    normalized["motion"] = {
        **motion,
        # Missing/malformed MUST stay False so experimental ML never silently inflates confidence.
        "use_ml_models": _strict_bool(motion, "use_ml_models", "motion", warnings),
        "enter_threshold": _bounded_float(motion, "enter_threshold", 0.45, 0.05, 0.99, "motion", warnings),
        "exit_threshold": _bounded_float(motion, "exit_threshold", 0.25, 0.01, 0.95, "motion", warnings),
        "min_on_batches": _bounded_int(motion, "min_on_batches", 2, 1, 20, "motion", warnings),
        "min_off_batches": _bounded_int(motion, "min_off_batches", 3, 1, 30, "motion", warnings),
    }
    normalized["spatial"] = {
        **spatial,
        "use_ml_zone_model": _strict_bool(spatial, "use_ml_zone_model", "spatial", warnings),
        "max_zones": _bounded_int(spatial, "max_zones", 26, 1, 26, "spatial", warnings),
        "min_aps_per_zone": _bounded_int(spatial, "min_aps_per_zone", 2, 1, 20, "spatial", warnings),
        "zone_count_hysteresis_batches": _bounded_int(
            spatial, "zone_count_hysteresis_batches", 3, 1, 30, "spatial", warnings
        ),
    }
    normalized["activity_sequence"] = {
        "min_activity_increase_pct": _bounded_float(seq, "min_activity_increase_pct", 10.0, 1.0, 95.0, "activity_sequence", warnings),
        "min_independent_aps": _bounded_int(seq, "min_independent_aps", 2, 1, 20, "activity_sequence", warnings),
        "min_window_sec": min_win,
        "max_window_sec": max_win,
        "max_visible_transitions": _bounded_int(seq, "max_visible_transitions", 5, 1, 20, "activity_sequence", warnings),
        "trail_expiration_sec": _bounded_float(seq, "trail_expiration_sec", 60.0, 5.0, 600.0, "activity_sequence", warnings),
    }
    normalized["attenuation_suggestions"] = {
        "min_attenuation_db": _bounded_float(att, "min_attenuation_db", 4.5, 1.0, 40.0, "attenuation_suggestions", warnings),
        "min_duration_sec": _bounded_float(att, "min_duration_sec", 20.0, 1.0, 3600.0, "attenuation_suggestions", warnings),
    }
    normalized["disturbance"] = {
        **dist,
        "attenuation_threshold_db": _bounded_float(
            dist,
            "attenuation_threshold_db",
            normalized["attenuation_suggestions"]["min_attenuation_db"],
            1.0,
            40.0,
            "disturbance",
            warnings,
        ),
        "persistent_sec": _bounded_float(
            dist,
            "persistent_sec",
            normalized["attenuation_suggestions"]["min_duration_sec"],
            1.0,
            3600.0,
            "disturbance",
            warnings,
        ),
    }
    normalized["csi"] = {
        # Missing/malformed MUST stay False until real ESP32-S3 CSI hardware exists.
        "enabled": _strict_bool(csi, "enabled", "csi", warnings),
    }

    for w in warnings:
        logger.warning("Config validation: %s", w)
    return normalized, warnings
