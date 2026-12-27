using System.Text.Json;

namespace DeepSeekHarness.Bridge.Contracts;

/// <summary>Line-delimited JSON protocol spoken between BridgeAgent and AdapterHost.</summary>
public static class HostMessageTypes
{
    public const string Hello = "hello";
    public const string Invoke = "invoke";
    public const string Cancel = "cancel";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Shutdown = "shutdown";
    public const string Result = "result";
    public const string Event = "event";
}

/// <summary>First line emitted by AdapterHost after loading the adapter DLL.</summary>
public sealed class HostHelloMessage
{
    public string Type { get; set; } = HostMessageTypes.Hello;
    public string Protocol { get; set; } = BridgeProtocol.Version;
    public AdapterManifest Manifest { get; set; } = new();
}

/// <summary>Bridge to AdapterHost invocation request.</summary>
public sealed class HostInvokeMessage
{
    public string Type { get; set; } = HostMessageTypes.Invoke;
    public string RequestId { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string Capability { get; set; } = string.Empty;
    public JsonElement Params { get; set; } = BridgeJson.EmptyObject();
    public string? SessionId { get; set; }
    public string? WindowId { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>Bridge to AdapterHost cancellation notice.</summary>
public sealed class HostCancelMessage
{
    public string Type { get; set; } = HostMessageTypes.Cancel;
    public string RequestId { get; set; } = string.Empty;
}

/// <summary>Bridge to AdapterHost heartbeat.</summary>
public sealed class HostPingMessage
{
    public string Type { get; set; } = HostMessageTypes.Ping;
    public string RequestId { get; set; } = string.Empty;
}

/// <summary>Bridge to AdapterHost graceful shutdown.</summary>
public sealed class HostShutdownMessage
{
    public string Type { get; set; } = HostMessageTypes.Shutdown;
    public string RequestId { get; set; } = string.Empty;
}

/// <summary>AdapterHost to Bridge result line.</summary>
public sealed class HostResultMessage
{
    public string Type { get; set; } = HostMessageTypes.Result;
    public string RequestId { get; set; } = string.Empty;
    public string Status { get; set; } = "ok";
    public JsonElement? Data { get; set; }
    public BridgeError? Error { get; set; }
}

/// <summary>AdapterHost to Bridge event line.</summary>
public sealed class HostEventMessage
{
    public string Type { get; set; } = HostMessageTypes.Event;
    public BridgeEvent Event { get; set; } = new();
}

/// <summary>AdapterHost heartbeat reply.</summary>
public sealed class HostPongMessage
{
    public string Type { get; set; } = HostMessageTypes.Pong;
    public string RequestId { get; set; } = string.Empty;
}
