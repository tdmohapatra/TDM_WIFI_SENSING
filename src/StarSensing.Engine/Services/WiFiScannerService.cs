using ManagedNativeWifi;
using StarSensing.Core.Interfaces;
using StarSensing.Core.Models;

namespace StarSensing.Engine.Services;

public class WiFiScannerService : IWiFiScanner
{
    private readonly ILogger<WiFiScannerService> _logger;
    private readonly List<Guid> _interfaces = new();
    private readonly FreshnessTracker _freshness = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private DateTimeOffset _lastTriggerScan = DateTimeOffset.MinValue;
    private static readonly TimeSpan TriggerScanInterval = TimeSpan.FromSeconds(2);

    public bool IsAvailable => _interfaces.Count > 0;

    public WiFiScannerService(ILogger<WiFiScannerService> logger)
    {
        _logger = logger;
        InitializeInterfaces();
    }

    private void InitializeInterfaces()
    {
        try
        {
            var ifaces = NativeWifi.EnumerateInterfaces();
            foreach (var iface in ifaces)
            {
                _interfaces.Add(iface.Id);
                _logger.LogInformation("Found Wi-Fi Interface: {Id} - {Description}", iface.Id, iface.Description);
            }
            
            if (_interfaces.Count == 0)
            {
                _logger.LogWarning("No Wi-Fi interfaces found. Scanning will not work.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate Wi-Fi interfaces. Ensure Location services are enabled in Windows.");
        }
    }

    public IReadOnlyList<Guid> GetInterfaceIds() => _interfaces;

    public async Task<ScanBatch> ScanAsync(CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken);
        try
        {
            if (!IsAvailable)
            {
                InitializeInterfaces();
                if (!IsAvailable) return new ScanBatch { ScanDurationMs = 0 };
            }

            var batch = new ScanBatch { Timestamp = DateTimeOffset.UtcNow };
            var start = DateTimeOffset.UtcNow;

            try
            {
                // Trigger a fresh passive scan periodically; enumerate every tick from driver cache.
                if (DateTimeOffset.UtcNow - _lastTriggerScan >= TriggerScanInterval)
                {
                    try
                    {
                        await NativeWifi.ScanNetworksAsync(TimeSpan.FromSeconds(2), cancellationToken);
                        _lastTriggerScan = DateTimeOffset.UtcNow;
                        if (!cancellationToken.IsCancellationRequested)
                            _freshness.AdvanceScanSequence();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Wi-Fi scan trigger failed; using cached BSS list.");
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                var sampleTime = DateTimeOffset.UtcNow;
                batch.Timestamp = sampleTime;
                batch.ScanSequence = _freshness.CurrentScanSequence;

                // Deduplicate multi-adapter sightings by BSSID (keep strongest signal in batch).
                var bestByBssid = new Dictionary<string, SignalMeasurement>(StringComparer.OrdinalIgnoreCase);

                foreach (var ifaceId in _interfaces)
                {
                    IReadOnlyList<BssNetworkInfo> bssNetworks;
                    try
                    {
                        var (_, networks) = NativeWifi.EnumerateBssNetworks(ifaceId);
                        bssNetworks = networks?.ToList() ?? [];
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to enumerate BSS networks on interface {InterfaceId}.", ifaceId);
                        continue;
                    }

                    foreach (var bss in bssNetworks)
                    {
                        if (bss?.Bssid is null) continue;

                        string bssidStr = bss.Bssid.ToString().ToUpperInvariant();
                        int freqKHz = (int)bss.Frequency;
                        int channel = WiFiNetwork.FrequencyToChannel(freqKHz);
                        if (bestByBssid.TryGetValue(bssidStr, out var existing) && existing.RssiDbm >= bss.Rssi)
                            continue;

                        bestByBssid[bssidStr] = new SignalMeasurement
                        {
                            Bssid = bssidStr,
                            Ssid = bss.Ssid?.ToString() ?? "Hidden",
                            RssiDbm = bss.Rssi,
                            SignalQuality = bss.LinkQuality,
                            FrequencyKHz = freqKHz,
                            Channel = channel,
                            Timestamp = sampleTime
                        };
                    }
                }

                foreach (var measurement in bestByBssid.Values)
                {
                    var (isDup, seq, ageMs) = _freshness.Observe(
                        measurement.Bssid, measurement.RssiDbm, measurement.SignalQuality,
                        measurement.Channel, measurement.FrequencyKHz, sampleTime);
                    measurement.IsDuplicate = isDup;
                    measurement.ScanSequence = seq;
                    measurement.SampleAgeMs = ageMs;
                    batch.Measurements.Add(measurement);
                }

                batch.EffectiveSampleRateHz = _freshness.EffectiveSampleRateHz;

                if (batch.NetworkCount == 0)
                    _logger.LogDebug("Wi-Fi enumerate returned 0 networks (driver may still be scanning).");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error during Wi-Fi scan.");
            }

            batch.ScanDurationMs = (int)(DateTimeOffset.UtcNow - start).TotalMilliseconds;
            return batch;
        }
        finally
        {
            _scanLock.Release();
        }
    }
}
