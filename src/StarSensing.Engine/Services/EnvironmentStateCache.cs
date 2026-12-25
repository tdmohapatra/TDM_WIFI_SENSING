using StarSensing.Core.Models;

namespace StarSensing.Engine.Services;

/// <summary>Thread-safe FIFO-bounded cache of processed environment states keyed by batch id.</summary>
public sealed class EnvironmentStateCache
{
    private const int MaxEntries = 200;

    private readonly object _lock = new();
    private EnvironmentState _latest = new();
    private readonly Dictionary<Guid, EnvironmentState> _byBatch = new();
    private readonly Queue<Guid> _order = new();

    public void Put(Guid batchId, EnvironmentState state)
    {
        lock (_lock)
        {
            _latest = state;
            if (!_byBatch.ContainsKey(batchId))
                _order.Enqueue(batchId);
            _byBatch[batchId] = state;

            while (_byBatch.Count > MaxEntries && _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                _byBatch.Remove(oldest);
            }
        }
    }

    public EnvironmentState? Get(Guid batchId)
    {
        lock (_lock)
        {
            return _byBatch.TryGetValue(batchId, out var s) ? s : null;
        }
    }

    public EnvironmentState Latest
    {
        get { lock (_lock) return _latest; }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _byBatch.Clear();
            _order.Clear();
            _latest = new EnvironmentState();
        }
    }
}
