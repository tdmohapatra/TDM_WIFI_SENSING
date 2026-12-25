using System.Windows;
using System.Windows.Threading;
using Grpc.Core;
using StarSensing.Core.Protos;

namespace StarSensing.Dashboard.Services;

/// <summary>Single shared gRPC environment stream with automatic reconnection backoff.</summary>
public sealed class EnvironmentStreamService : IDisposable
{
    private readonly NetworkFilterManager _filter;
    private CancellationTokenSource? _cts;
    private int _intervalMs = 100;
    private bool _isConnected;

    public event Action<EnvironmentStateMsg>? StateReceived;
    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => _isConnected;
    public EnvironmentStateMsg? LatestState { get; private set; }

    public EnvironmentStreamService(NetworkFilterManager filter) => _filter = filter;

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
                using var call = grpc.Client.StreamEnvironmentState(
                    new StreamRequest { MinIntervalMs = _intervalMs },
                    cancellationToken: ct);

                SetConnected(true);
                backoffSec = 1;

                await foreach (var state in call.ResponseStream.ReadAllAsync(ct))
                {
                    LatestState = state;
                    var dispatcher = Application.Current?.Dispatcher;
                    if (dispatcher != null)
                    {
                        _ = dispatcher.BeginInvoke(() =>
                        {
                            foreach (var s in state.Signals)
                                _filter.UpdateProcessedSignal(s);
                            StateReceived?.Invoke(state);
                        }, DispatcherPriority.Background);
                    }
                    else
                    {
                        StateReceived?.Invoke(state);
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
