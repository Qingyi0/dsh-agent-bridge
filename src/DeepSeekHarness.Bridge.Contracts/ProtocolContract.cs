using System.Globalization;
using System.Text.Json;

namespace DeepSeekHarness.Bridge.Contracts;

/// <summary>A contract violation returned by <see cref="ProtocolContract.Validate(JsonElement)"/>.</summary>
/// <param name="Code">Protocol error code to return to the peer.</param>
/// <param name="Message">Specific reason.</param>
public sealed record ProtocolViolation(ErrorCode Code, string Message);

/// <summary>Runtime contract validation: the single source of truth for protocol message structure.</summary>
public static class ProtocolContract
{
    private static readonly string[] AllowedMessageStatuses = ["ok", "error"];

    /// <summary>Parses a MAJOR.MINOR protocol string. A missing value means the current version.</summary>
    public static bool TryParseProtocol(string? value, out int major, out int minor)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            major = BridgeProtocol.Major;
            minor = BridgeProtocol.Minor;
            return true;
        }

        var parts = value.Trim().Split('.');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)
            || major < 0 || minor < 0)
        {
            major = 0;
            minor = 0;
            return false;
        }

        return true;
    }

    /// <summary>Returns whether a protocol string has the same major version as the bridge.</summary>
    public static bool IsCompatible(string? value)
    {
        return TryParseProtocol(value, out var major, out _) && major == BridgeProtocol.Major;
    }

    /// <summary>Validates one parsed message against the protocol v1.0 contract.</summary>
    public static ProtocolViolation? Validate(JsonElement message)
    {
        try
        {
            ValidateCore(message);
            return null;
        }
        catch (ProtocolViolationException error)
        {
            return new ProtocolViolation(error.Code, error.Message);
        }
    }

    /// <summary>Parses and validates JSON text. Returns a BAD_REQUEST violation for malformed JSON.</summary>
    public static ProtocolViolation? ValidateJson(string json, out JsonElement message)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            message = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            message = default;
            return new ProtocolViolation(ErrorCode.BadRequest, "Message is not valid JSON.");
        }

        return Validate(message);
    }

    private static void ValidateCore(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            throw Bad("Message root must be a JSON object.");
        }

        // Version negotiation must precede generic field validation so a wrong major version
        // surfaces INCOMPATIBLE_PROTOCOL instead of being masked by BAD_REQUEST.
        var protocolValue = OptionalString(message, "protocol");
        if (!TryParseProtocol(protocolValue, out var major, out _))
        {
            throw Bad("protocol must use MAJOR.MINOR format.");
        }

        if (major != BridgeProtocol.Major)
        {
            throw new ProtocolViolationException(
                ErrorCode.IncompatibleProtocol,
                $"Protocol major version {major} is not compatible with {BridgeProtocol.Major}.x.");
        }

        var type = RequireString(message, "type");
        if (!MessageTypes.IsKnown(type))
        {
            throw Bad($"Unknown message type: {type}");
        }

        if (!string.Equals(type, MessageTypes.Event, StringComparison.Ordinal))
        {
            RequireString(message, "id");
        }
        else if (message.TryGetProperty("id", out var eventId) && eventId.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            throw Bad("id must be a string when present.");
        }

        switch (type)
        {
            case MessageTypes.Hello:
                RequireString(message, "client_id");
                RequireString(message, "auth_token");
                OptionalString(message, "client_version");
                OptionalStringArray(message, "capabilities");
                break;
            case MessageTypes.HelloAck:
                ValidateOperationStatus(message);
                OptionalString(message, "bridge_id");
                OptionalString(message, "bridge_version");
                OptionalString(message, "session_id");
                OptionalStringArray(message, "capabilities");
                break;
            case MessageTypes.Invoke:
                ValidateInvoke(message);
                break;
            case MessageTypes.Result:
                ValidateOperationStatus(message);
                OptionalString(message, "task_id");
                OptionalArray(message, "events");
                if (message.TryGetProperty("error", out var resultError) && resultError.ValueKind != JsonValueKind.Null)
                {
                    ValidateError(resultError);
                }

                break;
            case MessageTypes.Cancel:
                RequireString(message, "task_id");
                break;
            case MessageTypes.Subscribe:
                ValidateSubscribe(message);
                break;
            case MessageTypes.Event:
                ValidateEvent(message);
                break;
            case MessageTypes.Confirm:
                RequireString(message, "confirmation_id");
                RequireBool(message, "approved");
                OptionalString(message, "reason");
                break;
            case MessageTypes.Ping:
                break;
            case MessageTypes.Pong:
                if (message.TryGetProperty("timestamp", out var timestamp) && timestamp.ValueKind != JsonValueKind.Number)
                {
                    throw Bad("timestamp must be a number.");
                }

                break;
            case MessageTypes.Status:
            case MessageTypes.List:
            case MessageTypes.Shutdown:
                break;
            default:
                throw Bad($"Unknown message type: {type}");
        }

        if (message.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            ValidateError(error);
        }
    }

    private static void ValidateOperationStatus(JsonElement message)
    {
        var status = RequireString(message, "status");
        if (!AllowedMessageStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw Bad("status must be \"ok\" or \"error\".");
        }

        if (string.Equals(status, "error", StringComparison.Ordinal)
            && (!message.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null))
        {
            throw Bad("error is required when status is \"error\".");
        }
    }

    private static void ValidateError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object)
        {
            throw Bad("error must be an object.");
        }

        var code = RequireString(error, "code");
        if (!ErrorCatalog.TryParse(code, out _))
        {
            throw Bad($"Unknown error code: {code}");
        }

        RequireString(error, "message");
        RequireBool(error, "retryable");
    }

    private static void ValidateInvoke(JsonElement message)
    {
        OptionalString(message, "session_id");
        if (!message.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object)
        {
            throw Bad("target must be an object.");
        }

        RequireString(target, "adapter_id");
        OptionalString(target, "window_id");
        RequireString(message, "capability");
        OptionalString(message, "idempotency_key");
        if (message.TryGetProperty("params", out var parameters)
            && parameters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
        {
            throw Bad("params must be object or null.");
        }

        if (message.TryGetProperty("options", out var options) && options.ValueKind != JsonValueKind.Null)
        {
            if (options.ValueKind != JsonValueKind.Object)
            {
                throw Bad("options must be an object.");
            }

            if (options.TryGetProperty("timeout_ms", out var timeout) && timeout.ValueKind != JsonValueKind.Null)
            {
                if (timeout.ValueKind != JsonValueKind.Number || !timeout.TryGetInt32(out var timeoutMs) || timeoutMs <= 0)
                {
                    throw Bad("options.timeout_ms must be a positive integer.");
                }
            }

            if (options.TryGetProperty("confirm", out var confirm) && confirm.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            {
                throw Bad("options.confirm must be a boolean.");
            }
        }
    }

    private static void ValidateSubscribe(JsonElement message)
    {
        if (!message.TryGetProperty("event_types", out var eventTypes) || eventTypes.ValueKind != JsonValueKind.Array)
        {
            throw Bad("event_types must be an array.");
        }

        var count = 0;
        foreach (var item in eventTypes.EnumerateArray())
        {
            count++;
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Bad("event_types entries must be strings.");
            }

            var value = item.GetString();
            if (value != "*" && !EventTypes.IsKnown(value))
            {
                throw Bad($"Unknown event type in subscription: {value}");
            }
        }

        if (count == 0)
        {
            throw Bad("event_types must contain at least one entry.");
        }
    }

    private static void ValidateEvent(JsonElement message)
    {
        var eventType = RequireString(message, "event_type");
        if (!EventTypes.IsKnown(eventType))
        {
            throw Bad($"Unknown event_type: {eventType}");
        }

        OptionalString(message, "event_id");
        OptionalString(message, "task_id");
        OptionalString(message, "adapter_id");
        OptionalString(message, "session_id");
        if (message.TryGetProperty("timestamp", out var timestamp) && timestamp.ValueKind != JsonValueKind.Number)
        {
            throw Bad("timestamp must be a number.");
        }

        if (message.TryGetProperty("payload", out var payload)
            && payload.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
        {
            throw Bad("payload must be object or null.");
        }
    }

    private static string RequireString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw Bad($"{name} must be a non-empty string.");
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Bad($"{name} must be a non-empty string.");
        }

        return text;
    }

    private static string? OptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw Bad($"{name} must be a string.");
        }

        return value.GetString();
    }

    private static void OptionalStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Bad($"{name} must be an array of strings.");
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Bad($"{name} must be an array of strings.");
            }
        }
    }

    private static void OptionalArray(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
        {
            throw Bad($"{name} must be an array.");
        }
    }

    private static void RequireBool(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Bad($"{name} must be a boolean.");
        }
    }

    private static ProtocolViolationException Bad(string message) => new(ErrorCode.BadRequest, message);

    private sealed class ProtocolViolationException(ErrorCode code, string message) : Exception(message)
    {
        public ErrorCode Code { get; } = code;
    }
}
