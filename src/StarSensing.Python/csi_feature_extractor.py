"""Disabled-by-default ESP32-S3 CSI feature extractor skeleton.

Strictly separated from signal_processor.py / feature_extractor.py (RSSI pipeline).
Never fabricates CSI measurements when hardware is absent.
"""
from __future__ import annotations

from rf_contracts import EXPERIMENTAL_CSI_RATE_NOTE, RfObservationEnvelope, ensure_csi_only


class CsiFeatureExtractor:
    """Placeholder contract for future real ESP32-S3 CSI subcarrier feature extraction."""

    def __init__(self, enabled: bool = False):
        self.enabled = bool(enabled)

    def health_status(self) -> dict:
        return {
            "enabled": self.enabled,
            "hardware_available": False,
            "status": "ENABLED_WAITING_FOR_HARDWARE" if self.enabled else "DISABLED",
            "rate_note": EXPERIMENTAL_CSI_RATE_NOTE,
        }

    def extract_features(self, obs: RfObservationEnvelope) -> dict:
        ensure_csi_only(obs)
        if not self.enabled:
            return {
                "status": "UNAVAILABLE",
                "reason": "CSI feature extraction is disabled in config.yaml (csi.enabled: false)",
                "features": None,
            }
        # Hardware integration is intentionally not fabricated before real CSI frames exist.
        return {
            "status": "UNAVAILABLE",
            "reason": "Real ESP32-S3 CSI extractor not yet calibrated on hardware data",
            "device_id": obs.csi_frame.device_id if obs.csi_frame else "",
            "features": None,
        }
