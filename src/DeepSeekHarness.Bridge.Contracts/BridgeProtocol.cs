using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeekHarness.Bridge.Contracts;

/// <summary>Protocol constants shared by the bridge, clients and adapters.</summary>
public static class BridgeProtocol
{
    /// <summary>Current wire protocol version.</summary>
    public const string Version = "1.0";

    /// <summary>Current protocol major version.</summary>
    public const int Major = 1;

    /// <summary>Current protocol minor version.</summary>
    public const int Minor = 0;

    /// <summary>Maximum payload size of one frame (8 MiB).</summary>
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>Length of the little-endian frame header in bytes.</summary>
    public const int HeaderBytes = 4;

    /// <summary>Default request timeout in milliseconds.</summary>
    public const int DefaultTimeoutMs = 30_000;

    /// <summary>Pipe-name prefix used by the default generated pipe name.</summary>
    public const string DefaultPipePrefix = "deepseek-harness-bridge";
}

/// <summary>Wire values accepted in the message "type" field.</summary>
public static class MessageTypes
{
    public const string Hello = "hello";
    public const string HelloAck = "hello_ack";
    public const string Invoke = "invoke";
    public const string Result = "result";
    public const string Cancel = "cancel";
    public const string Subscribe = "subscribe";
    public const string Event = "event";
    public const string Confirm = "confirm";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Status = "status";
    public const string List = "list";
    public const string Shutdown = "shutdown";

    /// <summary>All thirteen protocol message types.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        Hello, HelloAck, Invoke, Result, Cancel, Subscribe, Event, Confirm,
        Ping, Pong, Status, List, Shutdown,
    ];

    /// <summary>Returns whether <paramref name="type"/> is a known message type.</summary>
    public static bool IsKnown(string? type) => type is not null && All.Contains(type, StringComparer.Ordinal);
}

/// <summary>Standard error codes of protocol v1.0.</summary>
public enum ErrorCode
{
    Unauthorized,
    IncompatibleProtocol,
    BadRequest,
    UnknownAdapter,
    UnknownCapability,
    PolicyDenied,
    ConfirmationTimeout,
    ConfirmationDenied,
    Timeout,
    Cancelled,
    AdapterError,
    InternalError,
    RemoteShutdownDisabled,
}

/// <summary>Machine-readable description of one error code.</summary>
/// <param name="Code">Stable code value.</param>
/// <param name="Stage">Lifecycle stage that produces the error.</param>
/// <param name="Retryable">Whether a client may retry the call.</param>
/// <param name="DefaultMessage">Default human-readable message.</param>
public sealed record ErrorDescriptor(ErrorCode Code, string Stage, bool Retryable, string DefaultMessage);

/// <summary>Authoritative catalog of the thirteen standard error codes.</summary>
public static class ErrorCatalog
{
    private static readonly IReadOnlyList<ErrorDescriptor> Entries =
    [
        new(ErrorCode.Unauthorized, "handshake", false, "Authentication failed: invalid or missing auth_token."),
        new(ErrorCode.IncompatibleProtocol, "handshake", false, "Protocol major version is not compatible."),
        new(ErrorCode.BadRequest, "validation", false, "Message structure or required field is invalid."),
        new(ErrorCode.UnknownAdapter, "routing", false, "No adapter is registered with the requested adapter_id."),
        new(ErrorCode.UnknownCapability, "routing", false, "The requested capability does not exist on the adapter."),
        new(ErrorCode.PolicyDenied, "policy", false, "The call was denied by policy."),
        new(ErrorCode.ConfirmationTimeout, "policy", false, "Timed out waiting for human confirmation."),
        new(ErrorCode.ConfirmationDenied, "policy", false, "Human confirmation was denied."),
        new(ErrorCode.Timeout, "execution", true, "The task timed out during execution."),
        new(ErrorCode.Cancelled, "execution", false, "The task was explicitly cancelled."),
        new(ErrorCode.AdapterError, "execution", true, "The adapter failed during execution."),
        new(ErrorCode.InternalError, "execution", true, "Internal bridge error."),
        new(ErrorCode.RemoteShutdownDisabled, "control", false, "Remote shutdown is disabled."),
    ];

    private static readonly Dictionary<ErrorCode, ErrorDescriptor> ByCode = Entries.ToDictionary(e => e.Code);
    private static readonly Dictionary<string, ErrorDescriptor> ByWire = Entries.ToDictionary(e => WireValue(e.Code), StringComparer.Ordinal);

    /// <summary>All thirteen descriptors in protocol order.</summary>
    public static IReadOnlyList<ErrorDescriptor> All => Entries;

    /// <summary>Returns the descriptor for an error code.</summary>
    public static ErrorDescriptor Get(ErrorCode code) => ByCode[code];

    /// <summary>Returns the canonical SCREAMING_SNAKE_CASE wire value of a code.</summary>
    public static string WireValue(ErrorCode code) => code switch
    {
        ErrorCode.Unauthorized => "UNAUTHORIZED",
        ErrorCode.IncompatibleProtocol => "INCOMPATIBLE_PROTOCOL",
        ErrorCode.BadRequest => "BAD_REQUEST",
        ErrorCode.UnknownAdapter => "UNKNOWN_ADAPTER",
        ErrorCode.UnknownCapability => "UNKNOWN_CAPABILITY",
        ErrorCode.PolicyDenied => "POLICY_DENIED",
        ErrorCode.ConfirmationTimeout => "CONFIRMATION_TIMEOUT",
        ErrorCode.ConfirmationDenied => "CONFIRMATION_DENIED",
        ErrorCode.Timeout => "TIMEOUT",
        ErrorCode.Cancelled => "CANCELLED",
        ErrorCode.AdapterError => "ADAPTER_ERROR",
        ErrorCode.InternalError => "INTERNAL_ERROR",
        ErrorCode.RemoteShutdownDisabled => "REMOTE_SHUTDOWN_DISABLED",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown error code"),
    };

    /// <summary>Parses a wire error code.</summary>
    public static bool TryParse(string? value, out ErrorCode code)
    {
        if (value is not null && ByWire.TryGetValue(value, out var descriptor))
        {
            code = descriptor.Code;
            return true;
        }

        code = default;
        return false;
    }

    /// <summary>Gets a descriptor by wire value.</summary>
    public static bool TryGetByWire(string? value, out ErrorDescriptor descriptor)
    {
        if (value is not null && ByWire.TryGetValue(value, out var found))
        {
            descriptor = found;
            return true;
        }

        descriptor = null!;
        return false;
    }
}

/// <summary>Structured protocol error embedded in a result or hello_ack.</summary>
public sealed class BridgeError
{
    /// <summary>Stable error code.</summary>
    public ErrorCode Code { get; set; }

    /// <summary>Human-readable explanation.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Whether a client may safely retry with the same idempotency key.</summary>
    public bool Retryable { get; set; }

    /// <summary>Optional structured details.</summary>
    public JsonElement? Details { get; set; }

    /// <summary>Creates an error from the catalog, filling retryability and default message.</summary>
    public static BridgeError Create(ErrorCode code, string? message = null, JsonElement? details = null)
    {
        var descriptor = ErrorCatalog.Get(code);
        return new BridgeError
        {
            Code = code,
            Message = string.IsNullOrWhiteSpace(message) ? descriptor.DefaultMessage : message,
            Retryable = descriptor.Retryable,
            Details = details,
        };
    }
}

/// <summary>Event types delivered by the bridge.</summary>
[JsonConverter(typeof(EventTypeJsonConverter))]
public enum EventType
{
    TaskStarted,
    TaskProgress,
    TaskSucceeded,
    TaskFailed,
    ConfirmationRequired,
    AdapterUnhealthy,
    AdapterRecovered,
}

/// <summary>Maps <see cref="EventType"/> to dotted lowercase wire values.</summary>
public sealed class EventTypeJsonConverter : JsonConverter<EventType>
{
    private static readonly IReadOnlyDictionary<EventType, string> ToWire = new Dictionary<EventType, string>
    {
        [EventType.TaskStarted] = "task.started",
        [EventType.TaskProgress] = "task.progress",
        [EventType.TaskSucceeded] = "task.succeeded",
        [EventType.TaskFailed] = "task.failed",
        [EventType.ConfirmationRequired] = "confirmation.required",
        [EventType.AdapterUnhealthy] = "adapter.unhealthy",
        [EventType.AdapterRecovered] = "adapter.recovered",
    };

    private static readonly IReadOnlyDictionary<string, EventType> FromWire =
        ToWire.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override EventType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (text is not null && FromWire.TryGetValue(text, out var value))
        {
            return value;
        }

        throw new JsonException($"Unknown event_type: {text}");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, EventType value, JsonSerializerOptions options)
    {
        if (!ToWire.TryGetValue(value, out var wire))
        {
            throw new JsonException($"Unknown event type: {value}");
        }

        writer.WriteStringValue(wire);
    }
}

/// <summary>Event types constants for convenient subscriptions.</summary>
public static class EventTypes
{
    public const string TaskStarted = "task.started";
    public const string TaskProgress = "task.progress";
    public const string TaskSucceeded = "task.succeeded";
    public const string TaskFailed = "task.failed";
    public const string ConfirmationRequired = "confirmation.required";
    public const string AdapterUnhealthy = "adapter.unhealthy";
    public const string AdapterRecovered = "adapter.recovered";

    /// <summary>All seven wire event type names.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        TaskStarted, TaskProgress, TaskSucceeded, TaskFailed,
        ConfirmationRequired, AdapterUnhealthy, AdapterRecovered,
    ];

    /// <summary>Returns whether a wire event name is known.</summary>
    public static bool IsKnown(string? eventType) => eventType is not null && All.Contains(eventType, StringComparer.Ordinal);
}

/// <summary>One asynchronous event body (also embedded in result.events for backward compatibility).</summary>
public class BridgeEvent
{
    /// <summary>Registered event type.</summary>
    public EventType EventType { get; set; }

    /// <summary>Unique event id.</summary>
    public string? EventId { get; set; }

    /// <summary>Owning task, when applicable.</summary>
    public string? TaskId { get; set; }

    /// <summary>Adapter producing the event, when applicable.</summary>
    public string? AdapterId { get; set; }

    /// <summary>Client session that initiated the task, when applicable.</summary>
    public string? SessionId { get; set; }

    /// <summary>Unix epoch milliseconds.</summary>
    public long Timestamp { get; set; }

    /// <summary>Event payload; shape depends on event_type.</summary>
    public JsonElement Payload { get; set; }
}

/// <summary>Outbound asynchronous event message.</summary>
public sealed class EventMessage : BridgeEvent
{
    /// <summary>Always "event".</summary>
    public string Type { get; set; } = MessageTypes.Event;

    /// <summary>Optional correlation id.</summary>
    public string? Id { get; set; }
}

/// <summary>Result envelope used for every request/response exchange except hello.</summary>
public sealed class ResultMessage
{
    /// <summary>Always "result".</summary>
    public string Type { get; set; } = MessageTypes.Result;

    /// <summary>Echo of the request id.</summary>
    public string? Id { get; set; }

    /// <summary>Protocol version emitted by the server.</summary>
    public string Protocol { get; set; } = BridgeProtocol.Version;

    /// <summary>"ok" or "error".</summary>
    public string Status { get; set; } = "ok";

    /// <summary>Task id for invoke/cancel executions.</summary>
    public string? TaskId { get; set; }

    /// <summary>Operation-specific result data.</summary>
    public JsonElement? Data { get; set; }

    /// <summary>Reserved; always empty because events travel only through the event channel.</summary>
    public List<BridgeEvent> Events { get; set; } = [];

    /// <summary>Error details when status is "error".</summary>
    public BridgeError? Error { get; set; }

    /// <summary>Whether the result represents success.</summary>
    [JsonIgnore]
    public bool IsOk => string.Equals(Status, "ok", StringComparison.Ordinal) && Error is null;

    /// <summary>Creates a successful result.</summary>
    public static ResultMessage Ok(string? id, JsonElement? data = null, string? taskId = null) => new()
    {
        Id = id,
        Status = "ok",
        TaskId = taskId,
        Data = data,
    };

    /// <summary>Creates a failed result.</summary>
    public static ResultMessage Fail(string? id, BridgeError error, string? taskId = null) => new()
    {
        Id = id,
        Status = "error",
        TaskId = taskId,
        Error = error,
    };
}

/// <summary>Handshake request from a client.</summary>
public sealed class HelloMessage
{
    public string Type { get; set; } = MessageTypes.Hello;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
    public string ClientId { get; set; } = string.Empty;
    public string? ClientVersion { get; set; }
    public string AuthToken { get; set; } = string.Empty;
    public List<string> Capabilities { get; set; } = [];
}

/// <summary>Handshake response from the bridge.</summary>
public sealed class HelloAckMessage
{
    public string Type { get; set; } = MessageTypes.HelloAck;
    public string? Id { get; set; }
    public string Protocol { get; set; } = BridgeProtocol.Version;
    public string Status { get; set; } = "ok";
    public string? BridgeId { get; set; }
    public string? BridgeVersion { get; set; }
    public string? SessionId { get; set; }
    public List<string> Capabilities { get; set; } = [];
    public BridgeError? Error { get; set; }

    /// <summary>Whether the handshake succeeded.</summary>
    [JsonIgnore]
    public bool IsOk => string.Equals(Status, "ok", StringComparison.Ordinal) && Error is null;
}

/// <summary>Target reference for an invoke.</summary>
public sealed class TargetRef
{
    public string AdapterId { get; set; } = string.Empty;
    public string? WindowId { get; set; }
}

/// <summary>Invoke options.</summary>
public sealed class InvokeOptions
{
    /// <summary>Per-call timeout in milliseconds; omitted uses the bridge default.</summary>
    public int? TimeoutMs { get; set; }

    /// <summary>Optional client hint; policy still decides whether confirmation is required.</summary>
    public bool? Confirm { get; set; }
}

/// <summary>Invoke request.</summary>
public sealed class InvokeMessage
{
    public string Type { get; set; } = MessageTypes.Invoke;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
    public string? SessionId { get; set; }
    public TargetRef Target { get; set; } = new();
    public string Capability { get; set; } = string.Empty;
    public JsonElement? Params { get; set; }
    public InvokeOptions? Options { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>Cancel a running task.</summary>
public sealed class CancelMessage
{
    public string Type { get; set; } = MessageTypes.Cancel;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
    public string TaskId { get; set; } = string.Empty;
}

/// <summary>Subscribe to asynchronous events.</summary>
public sealed class SubscribeMessage
{
    public string Type { get; set; } = MessageTypes.Subscribe;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
    public List<string> EventTypes { get; set; } = [];
}

/// <summary>Approve or deny a pending high-risk confirmation.</summary>
public sealed class ConfirmMessage
{
    public string Type { get; set; } = MessageTypes.Confirm;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
    public string ConfirmationId { get; set; } = string.Empty;
    public bool Approved { get; set; }
    public string? Reason { get; set; }
}

/// <summary>Heartbeat request.</summary>
public sealed class PingMessage
{
    public string Type { get; set; } = MessageTypes.Ping;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
}

/// <summary>Heartbeat response.</summary>
public sealed class PongMessage
{
    public string Type { get; set; } = MessageTypes.Pong;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
    public long Timestamp { get; set; }
}

/// <summary>Status query.</summary>
public sealed class StatusMessage
{
    public string Type { get; set; } = MessageTypes.Status;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
}

/// <summary>Adapter/capability list query.</summary>
public sealed class ListMessage
{
    public string Type { get; set; } = MessageTypes.List;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
}

/// <summary>Graceful remote shutdown request (disabled by default).</summary>
public sealed class ShutdownMessage
{
    public string Type { get; set; } = MessageTypes.Shutdown;
    public string? Id { get; set; }
    public string? Protocol { get; set; } = BridgeProtocol.Version;
}

/// <summary>JSON configuration shared across the bridge, CLI and adapters.</summary>
public static class BridgeJson
{
    /// <summary>Global serializer options: snake_case, relaxed UTF-8, null omission.</summary>
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
            PropertyNameCaseInsensitive = true,
        };
        options.Converters.Add(new ErrorCodeJsonConverter());
        options.Converters.Add(new RiskLevelJsonConverter());
        options.Converters.Add(new EventTypeJsonConverter());
        return options;
    }

    /// <summary>Serializes a value to UTF-8 JSON bytes.</summary>
    public static byte[] SerializeToUtf8Bytes(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Serializes a value to a JSON string.</summary>
    public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Serializes a value into a detached <see cref="JsonElement"/>.</summary>
    public static JsonElement ToElement(object? value)
    {
        if (value is null)
        {
            return EmptyObject();
        }

        return JsonSerializer.SerializeToElement(value, Options);
    }

    /// <summary>Returns a detached empty JSON object.</summary>
    public static JsonElement EmptyObject() => JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

    /// <summary>Clones a JSON element so it outlives its source document.</summary>
    public static JsonElement Clone(JsonElement element) => element.Clone();

    /// <summary>Deserializes JSON into a model using Bridge options.</summary>
    public static T? Deserialize<T>(JsonElement element) => element.Deserialize<T>(Options);

    /// <summary>Deserializes JSON text into a model using Bridge options.</summary>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}

/// <summary>Serializes <see cref="ErrorCode"/> as SCREAMING_SNAKE_CASE.</summary>
public sealed class ErrorCodeJsonConverter : JsonConverter<ErrorCode>
{
    /// <inheritdoc />
    public override ErrorCode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (ErrorCatalog.TryParse(text, out var code))
        {
            return code;
        }

        throw new JsonException($"Unknown error code: {text}");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ErrorCode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(ErrorCatalog.WireValue(value));
    }
}

/// <summary>Risk level of an adapter capability.</summary>
[JsonConverter(typeof(RiskLevelJsonConverter))]
public enum RiskLevel
{
    Low,
    Medium,
    High,
    Critical,
}

/// <summary>Serializes <see cref="RiskLevel"/> as lowercase.</summary>
public sealed class RiskLevelJsonConverter : JsonConverter<RiskLevel>
{
    /// <inheritdoc />
    public override RiskLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (text is not null && Enum.TryParse<RiskLevel>(text, ignoreCase: true, out var risk))
        {
            return risk;
        }

        throw new JsonException($"Unknown risk level: {text}");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, RiskLevel value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString().ToLowerInvariant());
    }
}
