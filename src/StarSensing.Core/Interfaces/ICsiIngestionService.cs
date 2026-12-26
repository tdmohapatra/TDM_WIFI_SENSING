using StarSensing.Core.Models;

namespace StarSensing.Core.Interfaces;

public sealed record CsiSensorHealth(
    bool IsEnabled,
    bool IsHardwareAvailable,
    string Status,
    long FramesReceived,
    long PacketsDropped,
    CsiClockSyncState ClockSyncState,
    string RateNote);

/// <summary>
/// Optional future ESP32-S3 CSI ingestion interface.
/// Remains disabled by default until real hardware and measurements are attached.
/// </summary>
public interface ICsiIngestionService
{
    bool IsEnabled { get; }
    bool IsHardwareAvailable { get; }
    CsiSensorHealth GetHealth();
    event Action<CsiFrame>? CsiFrameReceived;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Dedicated CSI feature extraction contract — strictly separate from RSSI ISignalProcessor.
/// </summary>
public interface ICsiFeatureExtractor
{
    bool IsAvailable { get; }
    IReadOnlyDictionary<string, double> ExtractFeatures(RfObservationEnvelope observation);
}

/// <summary>
/// Default disabled CSI ingestion implementation. Never fabricates CSI readings.
/// </summary>
public sealed class DisabledCsiIngestionService : ICsiIngestionService
{
    public bool IsEnabled => false;
    public bool IsHardwareAvailable => false;

#pragma warning disable CS0067 // Event intentionally never raised when hardware is absent
    public event Action<CsiFrame>? CsiFrameReceived;
#pragma warning restore CS0067

    public CsiSensorHealth GetHealth() => new(
        IsEnabled: false,
        IsHardwareAvailable: false,
        Status: "DISABLED — no ESP32-S3 CSI hardware attached (Windows RSSI pipeline active)",
        FramesReceived: 0,
        PacketsDropped: 0,
        ClockSyncState: CsiClockSyncState.Unsynchronized,
        RateNote: CsiFrame.ExperimentalTargetRateNote);

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
