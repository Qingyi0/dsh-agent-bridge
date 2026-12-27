using System.Collections.Concurrent;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Single event channel: every asynchronous event is published here and fanned out to matching subscribers.</summary>
public sealed class EventBus
{
    private readonly object _sync = new();
    private readonly List<Subscription> _subscriptions = [];

    /// <summary>Current number of active subscriptions (diagnostics).</summary>
    public int SubscriptionCount
    {
        get
        {
            lock (_sync)
            {
                return _subscriptions.Count;
            }
        }
    }

    /// <summary>Registers a filtered event subscription. Dispose the handle to unsubscribe.</summary>
    public IDisposable Subscribe(string sessionId, IEnumerable<string> eventTypes, Func<EventMessage, Task> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var filters = eventTypes.ToArray();
        var subscription = new Subscription(this, sessionId, filters, sink);
        lock (_sync)
        {
            _subscriptions.Add(subscription);
        }

        return subscription;
    }

    /// <summary>Publishes one event to all matching subscribers. Subscriber failures are isolated.</summary>
    public async Task PublishAsync(BridgeEvent bridgeEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridgeEvent);
        if (string.IsNullOrEmpty(bridgeEvent.EventId))
        {
            bridgeEvent.EventId = "evt-" + Guid.NewGuid().ToString("N")[..16];
        }

        if (bridgeEvent.Timestamp == 0)
        {
            bridgeEvent.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        var wireType = BridgeJson.ToElement(bridgeEvent).GetProperty("event_type").GetString() ?? string.Empty;
        Subscription[] targets;
        lock (_sync)
        {
            targets = _subscriptions
                .Where(s => s.Matches(wireType))
                .ToArray();
        }

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = new EventMessage
            {
                EventType = bridgeEvent.EventType,
                EventId = bridgeEvent.EventId,
                TaskId = bridgeEvent.TaskId,
                AdapterId = bridgeEvent.AdapterId,
                SessionId = bridgeEvent.SessionId,
                Timestamp = bridgeEvent.Timestamp,
                Payload = bridgeEvent.Payload,
            };
            try
            {
                await target.Sink(message).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // One broken client must not block events to other subscribers.
                System.Diagnostics.Debug.WriteLine($"event subscriber failed: {error.Message}");
            }
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_sync)
        {
            _subscriptions.Remove(subscription);
        }
    }

    private sealed class Subscription(EventBus bus, string sessionId, string[] eventTypes, Func<EventMessage, Task> sink) : IDisposable
    {
        private int _disposed;

        public string SessionId { get; } = sessionId;

        public Func<EventMessage, Task> Sink { get; } = sink;

        public bool Matches(string wireEventType) => eventTypes.Contains("*", StringComparer.Ordinal) || eventTypes.Contains(wireEventType, StringComparer.Ordinal);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                bus.Remove(this);
            }
        }
    }
}
