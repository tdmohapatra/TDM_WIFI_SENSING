using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using StarSensing.Core.Models;

namespace StarSensing.Engine.Services;

/// <summary>
/// Multi-subscriber fan-out pub/sub for scan batches.
/// Each subscriber receives its own bounded channel so multiple Dashboard tabs
/// do not competingly steal batches from each other.
/// </summary>
public class SignalAggregator
{
    private const int PerSubscriberCapacity = 64;

    private readonly ConcurrentDictionary<Guid, Channel<ScanBatch>> _subscribers = new();
    private readonly ILogger<SignalAggregator> _logger;
    private ScanBatch? _latestBatch;

    public int SubscriberCount => _subscribers.Count;

    public SignalAggregator(ILogger<SignalAggregator> logger)
    {
        _logger = logger;
    }

    public ValueTask PublishBatchAsync(ScanBatch batch, CancellationToken ct = default)
    {
        _latestBatch = batch;
        foreach (var (_, channel) in _subscribers)
        {
            // DropOldest keeps publishing non-blocking even if a UI client stalls.
            channel.Writer.TryWrite(batch);
        }
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<ScanBatch> SubscribeAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<ScanBatch>(new BoundedChannelOptions(PerSubscriberCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _subscribers[id] = channel;
        _logger.LogDebug("SignalAggregator subscriber added: {Id} (total={Count})", id, _subscribers.Count);

        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(ct))
            {
                yield return batch;
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
            _logger.LogDebug("SignalAggregator subscriber removed: {Id} (total={Count})", id, _subscribers.Count);
        }
    }

    public ScanBatch? GetLatestBatch() => _latestBatch;
}
