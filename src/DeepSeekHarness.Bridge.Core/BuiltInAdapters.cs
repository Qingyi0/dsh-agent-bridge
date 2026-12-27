using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Built-in adapter used for smoke tests, timeout/cancel and policy verification.</summary>
public sealed class EchoAdapter : IAdapter
{
    private static readonly JsonElement EchoSchema = BridgeJson.ToElement(new
    {
        type = "object",
        properties = new
        {
            text = new { type = "string", description = "Text to echo back." },
        },
    });

    private static readonly JsonElement SlowSchema = BridgeJson.ToElement(new
    {
        type = "object",
        properties = new
        {
            delay_ms = new { type = "integer", minimum = 0 },
            text = new { type = "string" },
        },
    });

    /// <inheritdoc />
    public AdapterManifest Manifest { get; } = new()
    {
        Id = "echo",
        Name = "Built-in echo adapter",
        Version = "1.0.0",
        Kind = "builtin",
        Capabilities =
        [
            new CapabilityDescriptor
            {
                Name = "echo.echo",
                Risk = RiskLevel.Low,
                Description = "Return the provided parameters as the result data.",
                ParamsSchema = EchoSchema,
            },
            new CapabilityDescriptor
            {
                Name = "echo.slow",
                Risk = RiskLevel.Low,
                Description = "Wait delay_ms milliseconds before returning; used for timeout and cancellation checks.",
                ParamsSchema = SlowSchema,
            },
            new CapabilityDescriptor
            {
                Name = "echo.high",
                Risk = RiskLevel.High,
                Description = "High-risk test capability that requires human confirmation.",
                ParamsSchema = EchoSchema,
            },
            new CapabilityDescriptor
            {
                Name = "echo.blocked",
                Risk = RiskLevel.Low,
                Description = "Test capability that can be placed in policy.denied_capabilities.",
                ParamsSchema = EchoSchema,
            },
            new CapabilityDescriptor
            {
                Name = "echo.fail",
                Risk = RiskLevel.Low,
                Description = "Return a structured ADAPTER_ERROR without throwing.",
                ParamsSchema = EchoSchema,
            },
        ],
    };

    /// <inheritdoc />
    public async Task<AdapterInvokeResult> InvokeAsync(AdapterInvocation invocation, CancellationToken cancellationToken)
    {
        switch (invocation.Capability.ToLowerInvariant())
        {
            case "echo.echo":
                return AdapterInvokeResult.Ok(invocation.Params.ValueKind == JsonValueKind.Object ? invocation.Params.Clone() : BridgeJson.EmptyObject());

            case "echo.slow":
            {
                var delayMs = 1_000;
                var text = string.Empty;
                if (invocation.Params.ValueKind == JsonValueKind.Object)
                {
                    if (invocation.Params.TryGetProperty("delay_ms", out var delay) && delay.TryGetInt32(out var parsed))
                    {
                        delayMs = Math.Clamp(parsed, 0, 600_000);
                    }

                    if (invocation.Params.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String)
                    {
                        text = textValue.GetString() ?? string.Empty;
                    }
                }

                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { text, waited_ms = delayMs }));
            }

            case "echo.high":
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { approved = true, text = ReadText(invocation.Params) }));

            case "echo.blocked":
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { blocked = false, text = ReadText(invocation.Params) }));

            case "echo.fail":
                return AdapterInvokeResult.Fail(BridgeError.Create(ErrorCode.AdapterError, "Simulated adapter failure from echo.fail."));

            default:
                return AdapterInvokeResult.UnknownCapability(invocation.Capability);
        }
    }

    private static string ReadText(JsonElement parameters)
    {
        return parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("text", out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }
}
