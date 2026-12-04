using System.Collections.Concurrent;
using System.Threading.Channels;
using Library.API.Observability;

namespace Library.API.Realtime;

public sealed record LibraryRealtimeEvent(
    string Type,
    string ServiceName,
    string EventType,
    Guid? ReservationId,
    string? CorrelationId,
    string Message,
    DateTime TimestampUtc);

public sealed class LibraryEventBus(LibraryMetrics metrics) : IDisposable
{
    private readonly LibraryMetrics _metrics = metrics;
    private readonly ConcurrentDictionary<Guid, Channel<LibraryRealtimeEvent>> _subscribers = new();
    private readonly SemaphoreSlim _changeSignal = new(0, 1);
    private long _changeVersion;

    public bool HasSubscribers => !_subscribers.IsEmpty;
    public int SubscriberCount => _subscribers.Count;
    public long ChangeVersion => Interlocked.Read(ref _changeVersion);

    public (Guid SubscriptionId, ChannelReader<LibraryRealtimeEvent> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<LibraryRealtimeEvent>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _subscribers[id] = channel;
        _metrics.IncrementSseConnections();
        SignalWatcher();
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid subscriptionId)
    {
        if (_subscribers.TryRemove(subscriptionId, out var channel))
        {
            channel.Writer.TryComplete();
            _metrics.DecrementSseConnections();
        }
    }

    public void Publish(LibraryRealtimeEvent evt)
    {
        if (_subscribers.IsEmpty)
        {
            return;
        }

        foreach (var (_, channel) in _subscribers)
        {
            channel.Writer.TryWrite(evt);
        }
    }

    public void NotifyLocalChange()
    {
        Interlocked.Increment(ref _changeVersion);
        SignalWatcher();
    }

    private void SignalWatcher()
    {
        if (_changeSignal.CurrentCount == 0)
        {
            try
            {
                _changeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    public Task<bool> WaitForSignalAsync(TimeSpan timeout, CancellationToken ct) =>
        _changeSignal.WaitAsync(timeout, ct);

    public void Dispose()
    {
        foreach (var (id, channel) in _subscribers)
        {
            if (_subscribers.TryRemove(id, out _))
            {
                channel.Writer.TryComplete();
                _metrics.DecrementSseConnections();
            }
        }

        _changeSignal.Dispose();
    }
}
