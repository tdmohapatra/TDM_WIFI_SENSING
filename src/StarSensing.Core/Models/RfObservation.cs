namespace StarSensing.Core.Models;

/// <summary>
/// Distinguishes legacy Windows commodity Wi-Fi RSSI observations from future optional
/// ESP32-S3 Channel State Information (CSI) observations.
/// RSSI-trained models must NEVER ingest CSI frames.
/// </summary>
public enum RfObservationType
{
    WindowsRssi = 0,
    Esp32S3Csi = 1
}

public enum CsiClockSyncState
{
    Unsynchronized = 0,
    SoftwareSntp = 1,
    HardwarePtp = 2
}

/// <summary>
/// Single complex subcarrier measurement from an optional future ESP32-S3 CSI receiver.
/// </summary>
public sealed record CsiSubcarrierSample(int SubcarrierIndex, float Real, float Imag)
{
    public double Amplitude =>
        double.IsFinite(Real) && double.IsFinite(Imag)
            ? Math.Sqrt((double)Real * Real + (double)Imag * Imag)
            : double.NaN;

    public double PhaseRad =>
        double.IsFinite(Real) && double.IsFinite(Imag)
            ? Math.Atan2(Imag, Real)
            : double.NaN;
}

/// <summary>
/// Hardware-level CSI frame contract (schema v1.0).
/// Experimental target rate: 20–100 Hz (not guaranteed hardware performance).
/// </summary>
public sealed record CsiFrame
{
    public const string CurrentSchemaVersion = "1.0";
    public const string ExperimentalTargetRateNote = "20-100 Hz experimental target (unverified without hardware)";

    public string SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string DeviceId { get; init; } = "";
    public long DeviceTimestampUs { get; init; }
    public DateTimeOffset HostReceivedUtc { get; init; }
    public long SequenceNumber { get; init; }
    public bool PacketLossDetected { get; init; }
    public CsiClockSyncState ClockSyncState { get; init; } = CsiClockSyncState.Unsynchronized;
    public int Channel { get; init; }
    public int BandwidthMhz { get; init; } = 20;
    public int NoiseFloorDbm { get; init; }
    public string CalibrationVersion { get; init; } = "uncalibrated";
    public IReadOnlyList<CsiSubcarrierSample> Subcarriers { get; init; } = Array.Empty<CsiSubcarrierSample>();
}

/// <summary>
/// Versioned RF observation envelope supporting both Windows RSSI and optional future ESP32-S3 CSI.
/// </summary>
public sealed record RfObservationEnvelope
{
    public const string CurrentSchemaVersion = "1.0";

    public string SchemaVersion { get; init; } = CurrentSchemaVersion;
    public RfObservationType ObservationType { get; init; }
    public string SensorId { get; init; } = "";
    public DateTimeOffset DeviceTimestampUtc { get; init; }
    public DateTimeOffset HostReceivedUtc { get; init; }
    public long SequenceNumber { get; init; }
    public bool IsFresh { get; init; }
    public bool PacketLossDetected { get; init; }
    public string CalibrationVersion { get; init; } = "uncalibrated";
    public SignalMeasurement? RssiMeasurement { get; init; }
    public CsiFrame? CsiFrame { get; init; }
}

/// <summary>
/// Runtime contract guard preventing cross-modality contamination between RSSI and CSI pipelines.
/// </summary>
public static class RfContractGuard
{
    public static void EnsureRssiCompatible(RfObservationEnvelope observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.ObservationType != RfObservationType.WindowsRssi || observation.CsiFrame != null)
        {
            throw new InvalidOperationException(
                $"Rejected {observation.ObservationType} observation from RSSI pipeline: " +
                "CSI frames must NEVER be fed into RSSI-trained models or RSSI feature extractors.");
        }
    }

    public static void EnsureCsiCompatible(RfObservationEnvelope observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.ObservationType != RfObservationType.Esp32S3Csi || observation.CsiFrame == null)
        {
            throw new InvalidOperationException(
                $"Rejected {observation.ObservationType} observation from CSI pipeline: expected Esp32S3Csi with CsiFrame.");
        }
    }
}
