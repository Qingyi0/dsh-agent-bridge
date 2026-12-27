using System.Collections.Concurrent;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Policy decision: allowed, or a structured error to return.</summary>
public sealed record PolicyDecision(bool Allowed, BridgeError? Error)
{
    public static PolicyDecision Allow { get; } = new(true, null);

    public static PolicyDecision Deny(BridgeError error) => new(false, error);
}

/// <summary>Risk-based policy engine with human confirmation for high-risk capabilities.</summary>
public sealed class PolicyEngine
{
    private readonly PolicyConfig _config;
    private readonly HashSet<RiskLevel> _autoApprove;
    private readonly HashSet<string> _denied;
    private readonly ConcurrentDictionary<string, PendingConfirmation> _pending = new(StringComparer.Ordinal);
    private readonly BridgeLogger _logger;

    public PolicyEngine(PolicyConfig config, BridgeLogger logger)
    {
        _config = config;
        _logger = logger;
        _autoApprove = config.AutoApproveRisks
            .Select(value => Enum.Parse<RiskLevel>(value, ignoreCase: true))
            .ToHashSet();
        _denied = config.DeniedCapabilities
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Number of confirmations currently awaiting a reply.</summary>
    public int PendingConfirmations => _pending.Count;

    /// <summary>Authorizes one invocation, requesting human confirmation when risk is not auto-approved.</summary>
    public async Task<PolicyDecision> AuthorizeAsync(
        AdapterManifest manifest,
        CapabilityDescriptor capability,
        string taskId,
        string sessionId,
        Func<BridgeEvent, Task> emitEvent,
        CancellationToken cancellationToken)
    {
        if (_denied.Contains(capability.Name))
        {
            return PolicyDecision.Deny(BridgeError.Create(ErrorCode.PolicyDenied, $"Capability {capability.Name} is denied by policy."));
        }

        if (_autoApprove.Contains(capability.Risk))
        {
            return PolicyDecision.Allow;
        }

        var confirmationId = "confirm-" + Guid.NewGuid().ToString("N")[..16];
        var pending = new PendingConfirmation();
        _pending[confirmationId] = pending;
        try
        {
            await emitEvent(new BridgeEvent
            {
                EventType = EventType.ConfirmationRequired,
                TaskId = taskId,
                AdapterId = manifest.Id,
                SessionId = sessionId,
                Payload = BridgeJson.ToElement(new
                {
                    confirmation_id = confirmationId,
                    task_id = taskId,
                    adapter_id = manifest.Id,
                    capability = capability.Name,
                    risk = capability.Risk.ToString().ToLowerInvariant(),
                    reason = $"Capability {capability.Name} requires human confirmation.",
                    timeout_ms = _config.ConfirmationTimeoutMs,
                }),
            }).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_config.ConfirmationTimeoutMs);
            try
            {
                var approved = await pending.Decision.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (approved)
                {
                    return PolicyDecision.Allow;
                }

                return PolicyDecision.Deny(BridgeError.Create(ErrorCode.ConfirmationDenied, $"Confirmation {confirmationId} was denied."));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return PolicyDecision.Deny(BridgeError.Create(ErrorCode.ConfirmationTimeout, $"Confirmation {confirmationId} timed out."));
            }
        }
        finally
        {
            _pending.TryRemove(confirmationId, out _);
        }
    }

    /// <summary>Resolves a pending confirmation. Returns false when the id is unknown or already settled.</summary>
    public bool Confirm(string confirmationId, bool approved)
    {
        if (!_pending.TryRemove(confirmationId, out var pending))
        {
            return false;
        }

        pending.Decision.TrySetResult(approved);
        return true;
    }

    /// <summary>Cancels all pending confirmations (shutdown).</summary>
    public void CancelAll()
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var pending))
            {
                pending.Decision.TrySetCanceled();
            }
        }
    }

    private sealed class PendingConfirmation
    {
        public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
