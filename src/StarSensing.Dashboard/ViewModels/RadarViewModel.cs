using CommunityToolkit.Mvvm.ComponentModel;
using Grpc.Core;
using StarSensing.Core.Protos;
using StarSensing.Dashboard.Models;
using StarSensing.Dashboard.Services;
using System.Collections.ObjectModel;

namespace StarSensing.Dashboard.ViewModels;

public partial class RadarViewModel : ObservableObject
{
    private readonly NetworkFilterManager _filter;
    private readonly HashSet<string> _knownBssids = new(StringComparer.OrdinalIgnoreCase);

    public event Action<MeasurementBatch>? OnDataReceived;
    public event Action<EnvironmentStateMsg>? OnStateReceived;

    [ObservableProperty] private int _targetCount;
    [ObservableProperty] private double _peakVariance;
    [ObservableProperty] private string _statusText = "Live radar sweep";
    [ObservableProperty] private bool _showLabels = true;
    [ObservableProperty] private int _maxTargets = 25;
    [ObservableProperty] private SelectableNetwork? _selectedNetwork;

    public ObservableCollection<SelectableNetwork> Networks => _filter.Networks;
    public ObservableCollection<SelectableNetwork> StrongestTargets { get; } = new();

    public RadarViewModel(
        GrpcClientService grpc,
        NetworkFilterManager filter,
        EnvironmentStreamService envStream,
        MeasurementStreamService? sharedMeasurements = null)
    {
        _filter = filter;
        if (sharedMeasurements != null)
            sharedMeasurements.BatchReceived += HandleBatch;
        else
            _ = SubscribeToMeasurements(grpc);

        envStream.StateReceived += state =>
        {
            PeakVariance = state.Signals.Count > 0 ? state.Signals.Max(s => s.Variance) : 0;
            TargetCount = state.ActiveApCount;
            OnStateReceived?.Invoke(state);
        };
    }

    public SelectableNetwork? GetNetwork(string bssid) => _filter.GetNetwork(bssid);

    private void HandleBatch(MeasurementBatch batch)
    {
        int newCount = 0;
        foreach (var m in batch.Measurements)
        {
            if (_knownBssids.Add(m.Bssid))
                newCount++;
        }
        if (newCount > 0)
        {
            SoundService.NewSignal();
            StatusText = $"New signal detected (+{newCount})";
        }

        // Keep right-panel strongest list bounded & sorted.
        var now = DateTimeOffset.UtcNow;
        var top = _filter.Networks
            .Where(n => n.LastSeen != null && (now - n.LastSeen.Value).TotalSeconds <= 18.0)
            .OrderByDescending(n => n.LatestRssi)
            .Take(MaxTargets)
            .ToList();
        if (top.Count == 0 && _filter.Networks.Count > 0)
            top = _filter.Networks.OrderByDescending(n => n.LatestRssi).Take(MaxTargets).ToList();

        StrongestTargets.Clear();
        foreach (var n in top)
            StrongestTargets.Add(n);

        TargetCount = top.Count;
        OnDataReceived?.Invoke(batch);
    }

    private async Task SubscribeToMeasurements(GrpcClientService grpc)
    {
        if (grpc.Client == null) return;
        try
        {
            var call = grpc.Client.StreamMeasurements(new StreamRequest { MinIntervalMs = 200 });
            await foreach (var batch in call.ResponseStream.ReadAllAsync())
                HandleBatch(batch);
        }
        catch { }
    }
}
