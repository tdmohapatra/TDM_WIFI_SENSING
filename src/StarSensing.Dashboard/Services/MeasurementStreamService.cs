using System.Windows;
using System.Windows.Threading;
using Grpc.Core;
using StarSensing.Core.Protos;

namespace StarSensing.Dashboard.Services;

/// <summary>
/// Single shared gRPC measurement stream with automatic bounded-backoff reconnection.
/// Eliminates redundant per-tab StreamMeasurements calls to the Engine.
/// </summary>
public sealed class MeasurementStreamService : IDisposable
{
    private readonly NetworkFilterManager _filter;
    private CancellationTokenSource? _cts;
    private int _intervalMs = 100;
    private bool _isConnected;

    public event Action<MeasurementBatch>? BatchReceived;
    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => _isConnected;
    public int IntervalMs => _intervalMs;

    public MeasurementStreamService(NetworkFilterManager filter) => _filter = filter;

    public void SetIntervalMs(int ms) => _intervalMs = Math.Max(50, ms);

    public void Start(GrpcClientService grpc)
    {
        Stop();
        _cts = new CancellationTokenSource();
        _ = RunWithReconnectAsync(grpc, _cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private void SetConnected(bool connected)
    {
        if (_isConnected == connected) return;
        _isConnected = connected;
        ConnectionChanged?.Invoke(connected);
    }

    private async Task RunWithReconnectAsync(GrpcClientService grpc, CancellationToken ct)
    {
        int backoffSec = 1;
        while (!ct.IsCancellationRequested)
        {
            if (grpc.Client == null)
            {
                SetConnected(false);
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct); }
                catch (OperationCanceledException) { break; }
                backoffSec = Math.Min(10, backoffSec * 2);
                continue;
            }

            try
            {
                using var call = grpc.Client.StreamMeasurements(
                    new StreamRequest { MinIntervalMs = _intervalMs },
                    cancellationToken: ct);

                SetConnected(true);
                backoffSec = 1;

                await foreach (var batch in call.ResponseStream.ReadAllAsync(ct))
                {
                    var dispatcher = Application.Current?.Dispatcher;
                    if (dispatcher != null)
                    {
                        _ = dispatcher.BeginInvoke(() =>
                        {
                            foreach (var m in batch.Measurements)
                            {
                                string band = m.FrequencyKhz is > 5000000 ? "5 GHz" :
                                              m.FrequencyKhz is > 0 ? "2.4 GHz" : "";
                                _filter.UpdateNetwork(
                                    m.Bssid, m.Ssid, m.RssiDbm, m.Channel, band,
                                    m.SignalQuality, m.FrequencyKhz, !m.IsDuplicate, m.SampleAgeMs);
                            }
                            BatchReceived?.Invoke(batch);
                        }, DispatcherPriority.Background);
                    }
                    else
                    {
                        BatchReceived?.Invoke(batch);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                SetConnected(false);
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct); }
                catch (OperationCanceledException) { break; }
                backoffSec = Math.Min(10, backoffSec * 2);
            }
        }
        SetConnected(false);
    }

    public void Dispose() => Stop();
}
