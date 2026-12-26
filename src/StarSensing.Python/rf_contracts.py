"""Versioned RF observation contracts (schema v1.0) separating Windows RSSI from optional ESP32-S3 CSI."""
from __future__ import annotations

from dataclasses import dataclass, field
from enum import Enum
import math
from typing import Optional

SCHEMA_VERSION = "1.0"
EXPERIMENTAL_CSI_RATE_NOTE = "20-100 Hz experimental target (not guaranteed hardware performance)"


class RfObservationType(str, Enum):
    WINDOWS_RSSI = "windows_rssi"
    ESP32_S3_CSI = "esp32_s3_csi"


class CsiClockSyncState(str, Enum):
    UNSYNCHRONIZED = "unsynchronized"
    SOFTWARE_SNTP = "software_sntp"
    HARDWARE_PTP = "hardware_ptp"


@dataclass(frozen=True)
class CsiSubcarrierSample:
    subcarrier_index: int
    real: float
    imag: float

    @property
    def amplitude(self) -> float:
        if math.isfinite(self.real) and math.isfinite(self.imag):
            return math.hypot(self.real, self.imag)
        return float("nan")

    @property
    def phase_rad(self) -> float:
        if math.isfinite(self.real) and math.isfinite(self.imag):
            return math.atan2(self.imag, self.real)
        return float("nan")


@dataclass(frozen=True)
class CsiFrame:
    device_id: str
    device_timestamp_us: int
    host_received_ms: int
    sequence_number: int
    subcarriers: tuple[CsiSubcarrierSample, ...] = ()
    packet_loss_detected: bool = False
    clock_sync_state: CsiClockSyncState = CsiClockSyncState.UNSYNCHRONIZED
    channel: int = 0
    bandwidth_mhz: int = 20
    noise_floor_dbm: int = -95
    calibration_version: str = "uncalibrated"
    schema_version: str = SCHEMA_VERSION


@dataclass(frozen=True)
class RfObservationEnvelope:
    observation_type: RfObservationType
    sensor_id: str
    device_timestamp_ms: int
    host_received_ms: int
    sequence_number: int
    is_fresh: bool
    packet_loss_detected: bool = False
    calibration_version: str = "uncalibrated"
    schema_version: str = SCHEMA_VERSION
    rssi_payload: Optional[dict] = field(default=None)
    csi_frame: Optional[CsiFrame] = field(default=None)


def ensure_rssi_only(obs: RfObservationEnvelope) -> None:
    """Rejects CSI observations from entering RSSI feature extractors or RSSI-trained models."""
    if obs.observation_type != RfObservationType.WINDOWS_RSSI or obs.csi_frame is not None:
        raise ValueError(
            f"Rejected {obs.observation_type.value} observation from RSSI pipeline: "
            "CSI data must NEVER be fed into RSSI-trained models."
        )


def ensure_csi_only(obs: RfObservationEnvelope) -> None:
    """Rejects non-CSI observations from entering the CSI feature extractor."""
    if obs.observation_type != RfObservationType.ESP32_S3_CSI or obs.csi_frame is None:
        raise ValueError(
            f"Rejected {obs.observation_type.value} observation from CSI pipeline: "
            "expected esp32_s3_csi with CsiFrame."
        )
