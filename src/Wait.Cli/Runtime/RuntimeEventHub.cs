using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Wait.Cli.Runtime;

/// <summary>
/// Thread-safe event receiver hub for standalone non-ACP hosts. Broadcasts <see cref="RuntimeEvent"/>
/// instances to all matching subscribers (global or filtered by session ID) using bounded channels
/// so a slow consumer can never block agent execution or cause unbounded memory growth.
/// </summary>
public sealed class RuntimeEventHub
{
    private const int SubscriberCapacity = 2048;

    private readonly ConcurrentDictionary<long, Subscriber> _subscribers = new();
    private long _nextSubscriberId;
    private long _nextSeq;

    public int SubscriberCount => _subscribers.Count;

    public RuntimeEventSubscription Subscribe(string? sessionIdFilter = null)
    {
        var id = Interlocked.Increment(ref _nextSubscriberId);
        var channel = Channel.CreateBounded<RuntimeEvent>(new BoundedChannelOptions(SubscriberCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        var subscriber = new Subscriber(
            id,
            string.IsNullOrWhiteSpace(sessionIdFilter) ? null : sessionIdFilter.Trim(),
            channel);
        _subscribers[id] = subscriber;
        return new RuntimeEventSubscription(this, id, channel.Reader);
    }

    public RuntimeEvent Publish(RuntimeEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        evt.Seq = Interlocked.Increment(ref _nextSeq);

        foreach (var (_, subscriber) in _subscribers)
        {
            if (subscriber.SessionIdFilter is not null &&
                !string.Equals(subscriber.SessionIdFilter, evt.SessionId, StringComparison.Ordinal))
            {
                continue;
            }

            subscriber.Channel.Writer.TryWrite(evt);
        }

        return evt;
    }

    public void CompleteAll()
    {
        foreach (var (id, subscriber) in _subscribers)
        {
            if (_subscribers.TryRemove(id, out _))
            {
                subscriber.Channel.Writer.TryComplete();
            }
        }
    }

    internal void Unsubscribe(long id)
    {
        if (_subscribers.TryRemove(id, out var subscriber))
        {
            subscriber.Channel.Writer.TryComplete();
        }
    }

    private sealed record Subscriber(long Id, string? SessionIdFilter, Channel<RuntimeEvent> Channel);
}

public sealed class RuntimeEventSubscription : IDisposable
{
    private readonly RuntimeEventHub _hub;
    private readonly long _id;
    private readonly ChannelReader<RuntimeEvent> _reader;
    private int _disposed;

    internal RuntimeEventSubscription(RuntimeEventHub hub, long id, ChannelReader<RuntimeEvent> reader)
    {
        _hub = hub;
        _id = id;
        _reader = reader;
    }

    public async IAsyncEnumerable<RuntimeEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (await _reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (_reader.TryRead(out var evt))
            {
                yield return evt;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _hub.Unsubscribe(_id);
        }
    }
}
