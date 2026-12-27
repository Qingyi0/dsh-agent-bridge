using System.Text.Json;

namespace DeepSeekHarness.Bridge.Contracts;

/// <summary>One capability exposed by an adapter.</summary>
public sealed class CapabilityDescriptor
{
    /// <summary>Namespaced capability name, for example <c>notepad.text.set</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Risk level used by the policy engine.</summary>
    public RiskLevel Risk { get; set; } = RiskLevel.Low;

    /// <summary>Human-readable description shown to callers.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Optional JSON Schema for the capability parameters.</summary>
    public JsonElement? ParamsSchema { get; set; }
}

/// <summary>Adapter identity and capability list announced during hello.</summary>
public sealed class AdapterManifest
{
    /// <summary>Stable adapter id declared by the adapter.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Adapter version.</summary>
    public string Version { get; set; } = "1.0.0";

    /// <summary>Implementation kind, for example <c>builtin</c> or <c>external</c>.</summary>
    public string Kind { get; set; } = "external";

    /// <summary>Capabilities implemented by this adapter.</summary>
    public List<CapabilityDescriptor> Capabilities { get; set; } = [];
}

/// <summary>Everything an adapter receives for one invocation.</summary>
public sealed class AdapterInvocation
{
    private Func<BridgeEvent, Task>? _eventSink;

    /// <summary>Task identifier assigned by the router.</summary>
    public string TaskId { get; set; } = string.Empty;

    /// <summary>Adapter id selected by the caller.</summary>
    public string AdapterId { get; set; } = string.Empty;

    /// <summary>Capability name being invoked.</summary>
    public string Capability { get; set; } = string.Empty;

    /// <summary>Validated parameters (JSON object, never undefined).</summary>
    public JsonElement Params { get; set; } = BridgeJson.EmptyObject();

    /// <summary>Client session id, when invoked by a client.</summary>
    public string? SessionId { get; set; }

    /// <summary>Optional window/document identifier used for execution serialization.</summary>
    public string? WindowId { get; set; }

    /// <summary>Caller-provided idempotency key, when present.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>Creates an invocation with a sink used to forward adapter events.</summary>
    public static AdapterInvocation Create(string taskId, string adapterId, string capability, JsonElement parameters, string? sessionId, string? windowId, string? idempotencyKey, Func<BridgeEvent, Task>? eventSink)
    {
        return new AdapterInvocation
        {
            TaskId = taskId,
            AdapterId = adapterId,
            Capability = capability,
            Params = parameters,
            SessionId = sessionId,
            WindowId = windowId,
            IdempotencyKey = idempotencyKey,
            _eventSink = eventSink,
        };
    }

    /// <summary>Publishes one asynchronous event through the single event path.</summary>
    public async Task EmitEventAsync(BridgeEvent bridgeEvent)
    {
        ArgumentNullException.ThrowIfNull(bridgeEvent);
        if (string.IsNullOrEmpty(bridgeEvent.TaskId))
        {
            bridgeEvent.TaskId = TaskId;
        }

        if (string.IsNullOrEmpty(bridgeEvent.AdapterId))
        {
            bridgeEvent.AdapterId = AdapterId;
        }

        if (string.IsNullOrEmpty(bridgeEvent.SessionId))
        {
            bridgeEvent.SessionId = SessionId;
        }

        if (string.IsNullOrEmpty(bridgeEvent.EventId))
        {
            bridgeEvent.EventId = "evt-" + Guid.NewGuid().ToString("N")[..16];
        }

        if (bridgeEvent.Timestamp == 0)
        {
            bridgeEvent.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        if (_eventSink is not null)
        {
            await _eventSink(bridgeEvent).ConfigureAwait(false);
        }
    }
}

/// <summary>Outcome of one adapter invocation.</summary>
public sealed class AdapterInvokeResult
{
    /// <summary>Whether the invocation succeeded.</summary>
    public bool IsSuccess { get; private init; }

    /// <summary>Canonical result data when successful.</summary>
    public JsonElement? Data { get; private init; }

    /// <summary>Structured error when failed.</summary>
    public BridgeError? Error { get; private init; }

    /// <summary>
    /// Retained for source compatibility with early adapters. Events returned here are not republished:
    /// the single event path is <see cref="AdapterInvocation.EmitEventAsync"/>.
    /// </summary>
    public IReadOnlyList<BridgeEvent> Events { get; private init; } = [];

    /// <summary>Creates a successful result. Prefer <see cref="AdapterInvocation.EmitEventAsync"/> for events.</summary>
    public static AdapterInvokeResult Ok(JsonElement data, IEnumerable<BridgeEvent>? events = null) => new()
    {
        IsSuccess = true,
        Data = data,
        Events = events is null ? [] : events.ToList(),
    };

    /// <summary>Creates a failed result from a structured error.</summary>
    public static AdapterInvokeResult Fail(BridgeError error) => new()
    {
        IsSuccess = false,
        Error = error,
    };

    /// <summary>Creates a failed result for a capability that is not implemented by the adapter.</summary>
    public static AdapterInvokeResult UnknownCapability(string capability) =>
        Fail(BridgeError.Create(ErrorCode.UnknownCapability, $"Unknown capability: {capability}"));
}

/// <summary>Contract implemented by every L3 adapter (built-in or external).</summary>
public interface IAdapter
{
    /// <summary>Adapter identity and capabilities reported during handshake.</summary>
    AdapterManifest Manifest { get; }

    /// <summary>Optional initialization before the first invocation.</summary>
    Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Optional cleanup before the host exits.</summary>
    Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Executes one capability call. Implementations should return <see cref="AdapterInvokeResult.Fail"/> rather than throwing.</summary>
    Task<AdapterInvokeResult> InvokeAsync(AdapterInvocation invocation, CancellationToken cancellationToken);
}
