using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.SampleAdapter;

/// <summary>Reference external adapter demonstrating manifest, structured failure and single-path events.</summary>
public sealed class SampleAdapter : IAdapter
{
    /// <inheritdoc />
    public AdapterManifest Manifest { get; } = new()
    {
        Id = "sample-adapter",
        Name = "Sample external adapter",
        Version = "1.0.0",
        Kind = "external",
        Capabilities =
        [
            new CapabilityDescriptor
            {
                Name = "sample.echo",
                Risk = RiskLevel.Low,
                Description = "Echo text back through the external adapter process.",
                ParamsSchema = BridgeJson.ToElement(new
                {
                    type = "object",
                    properties = new { text = new { type = "string" } },
                }),
            },
            new CapabilityDescriptor
            {
                Name = "sample.progress",
                Risk = RiskLevel.Low,
                Description = "Emit a task.progress event and complete successfully.",
                ParamsSchema = BridgeJson.ToElement(new
                {
                    type = "object",
                    properties = new { text = new { type = "string" } },
                }),
            },
            new CapabilityDescriptor
            {
                Name = "sample.save",
                Risk = RiskLevel.High,
                Description = "Simulated save action that requires human confirmation.",
                ParamsSchema = BridgeJson.ToElement(new
                {
                    type = "object",
                    properties = new { text = new { type = "string" } },
                }),
            },
        ],
    };

    /// <inheritdoc />
    public async Task<AdapterInvokeResult> InvokeAsync(AdapterInvocation invocation, CancellationToken cancellationToken)
    {
        var text = ReadText(invocation.Params);
        switch (invocation.Capability.ToLowerInvariant())
        {
            case "sample.echo":
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { text, adapter = Manifest.Id }));

            case "sample.progress":
                await invocation.EmitEventAsync(new BridgeEvent
                {
                    EventType = EventType.TaskProgress,
                    TaskId = invocation.TaskId,
                    Payload = BridgeJson.ToElement(new { stage = "half", percent = 50 }),
                }).ConfigureAwait(false);
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { ok = true, text }));

            case "sample.save":
                cancellationToken.ThrowIfCancellationRequested();
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { saved = true, text }));

            default:
                return AdapterInvokeResult.Fail(BridgeError.Create(
                    ErrorCode.UnknownCapability,
                    $"Unknown capability: {invocation.Capability}"));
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
