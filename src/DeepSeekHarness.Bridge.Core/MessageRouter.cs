using System.Diagnostics;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Result of one routed invocation before the caller-specific message id is attached.</summary>
public sealed class InvocationOutcome
{
    public required string TaskId { get; init; }
    public bool Ok { get; init; }
    public JsonElement? Data { get; init; }
    public BridgeError? Error { get; init; }
}

/// <summary>Routes invokes to adapters with policy, single-flight idempotency, timeouts, cancellation and events.</summary>
public sealed class MessageRouter
{
    private const int MaxIdempotencyEntries = 1_000;
    private static readonly TimeSpan IdempotencyTtl = TimeSpan.FromHours(1);

    private readonly BridgeConfig _config;
    private readonly AdapterRegistry _registry;
    private readonly PolicyEngine _policy;
    private readonly SessionManager _sessions;
    private readonly EventBus _eventBus;
    private readonly AuditLogger _audit;
    private readonly BridgeLogger _logger;

    private readonly object _idemSync = new();
    private readonly Dictionary<string, IdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private readonly object _activeSync = new();
    private readonly Dictionary<string, ActiveTask> _active = new(StringComparer.Ordinal);

    public MessageRouter(
        BridgeConfig config,
        AdapterRegistry registry,
        PolicyEngine policy,
        SessionManager sessions,
        EventBus eventBus,
        AuditLogger audit,
        BridgeLogger logger)
    {
        _config = config;
        _registry = registry;
        _policy = policy;
        _sessions = sessions;
        _eventBus = eventBus;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>Number of cached idempotency entries.</summary>
    public int IdempotencyEntries
    {
        get
        {
            lock (_idemSync)
            {
                CleanupExpired(DateTimeOffset.UtcNow);
                return _idempotency.Count;
            }
        }
    }

    /// <summary>Number of tasks currently executing.</summary>
    public int ActiveTasks
    {
        get
        {
            lock (_activeSync)
            {
                return _active.Count;
            }
        }
    }

    /// <summary>Number of live per-window execution locks.</summary>
    public int ExecutionLocks => _sessions.ExecutionLockCount;

    /// <summary>Routes one validated invoke message to its adapter.</summary>
    public async Task<ResultMessage> RouteInvokeAsync(InvokeMessage request, string? sessionId)
    {
        var adapterId = request.Target?.AdapterId ?? string.Empty;
        var capabilityName = request.Capability;
        if (!_registry.TryGetAdapter(adapterId, out var entry))
        {
            var error = BridgeError.Create(ErrorCode.UnknownAdapter, $"No adapter is registered with id '{adapterId}'.");
            _audit.Append(AuditRecordFor(sessionId, null, adapterId, capabilityName, request.IdempotencyKey, "error", error.Code, 0));
            return ResultMessage.Fail(request.Id, error);
        }

        if (!AdapterRegistry.TryGetCapability(entry, capabilityName, out var capability))
        {
            var error = BridgeError.Create(ErrorCode.UnknownCapability, $"Adapter '{entry.Manifest.Id}' does not expose capability '{capabilityName}'.");
            _audit.Append(AuditRecordFor(sessionId, null, adapterId, capabilityName, request.IdempotencyKey, "error", error.Code, 0));
            return ResultMessage.Fail(request.Id, error);
        }

        if (!entry.Healthy)
        {
            var error = BridgeError.Create(ErrorCode.AdapterError, $"Adapter '{entry.Manifest.Id}' is unhealthy: {entry.LastError ?? "unknown reason"}");
            _audit.Append(AuditRecordFor(sessionId, null, adapterId, capabilityName, request.IdempotencyKey, "error", error.Code, 0));
            return ResultMessage.Fail(request.Id, error);
        }

        var parameters = request.Params is { ValueKind: JsonValueKind.Object } value ? value.Clone() : BridgeJson.EmptyObject();
        var timeoutMs = request.Options?.TimeoutMs ?? _config.DefaultTimeoutMs;
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();

        InvocationOutcome outcome;
        if (key is null)
        {
            outcome = await ExecuteInvokeAsync(entry, capability, parameters, timeoutMs, sessionId, request, key).ConfigureAwait(false);
        }
        else
        {
            var task = StartIdempotent(key, () => ExecuteInvokeAsync(entry, capability, parameters, timeoutMs, sessionId, request, key));
            outcome = await task.ConfigureAwait(false);
        }

        return outcome.Ok
            ? ResultMessage.Ok(request.Id, outcome.Data, outcome.TaskId)
            : ResultMessage.Fail(request.Id, outcome.Error ?? BridgeError.Create(ErrorCode.InternalError), outcome.TaskId);
    }

    /// <summary>Cancels a running task by task id. Returns false when no such active task exists.</summary>
    public bool CancelTask(string taskId)
    {
        ActiveTask? active;
        lock (_activeSync)
        {
            _active.TryGetValue(taskId, out active);
        }

        if (active is null)
        {
            return false;
        }

        try
        {
            active.Cancellation.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Requests cancellation of every active task (shutdown).</summary>
    public void CancelAll()
    {
        List<ActiveTask> snapshot;
        lock (_activeSync)
        {
            snapshot = _active.Values.ToList();
        }

        foreach (var active in snapshot)
        {
            try
            {
                active.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed.
            }
        }

        _policy.CancelAll();
    }

    private async Task<InvocationOutcome> ExecuteInvokeAsync(
        AdapterRegistryEntry entry,
        CapabilityDescriptor capability,
        JsonElement parameters,
        int timeoutMs,
        string? sessionId,
        InvokeMessage request,
        string? idempotencyKey)
    {
        var taskId = "task-" + Guid.NewGuid().ToString("N")[..12];
        var stopwatch = Stopwatch.StartNew();
        using var taskCancellation = new CancellationTokenSource();
        using var timeoutCancellation = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(taskCancellation.Token, timeoutCancellation.Token);
        var active = new ActiveTask(taskCancellation);
        lock (_activeSync)
        {
            _active[taskId] = active;
        }

        try
        {
            await PublishAsync(new BridgeEvent
            {
                EventType = EventType.TaskStarted,
                TaskId = taskId,
                AdapterId = entry.Manifest.Id,
                SessionId = sessionId,
                Payload = BridgeJson.ToElement(new
                {
                    adapter_id = entry.Manifest.Id,
                    capability = capability.Name,
                    idempotency_key = idempotencyKey,
                    timeout_ms = timeoutMs,
                }),
            }).ConfigureAwait(false);

            PolicyDecision decision;
            try
            {
                decision = await _policy.AuthorizeAsync(
                    entry.Manifest,
                    capability,
                    taskId,
                    sessionId ?? string.Empty,
                    evt => _eventBus.PublishAsync(evt),
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return await FailAsync(MapCancellation(taskCancellation, timeoutCancellation), stopwatch, taskId, entry, capability, sessionId, idempotencyKey).ConfigureAwait(false);
            }

            if (!decision.Allowed)
            {
                return await FailAsync(decision.Error ?? BridgeError.Create(ErrorCode.PolicyDenied), stopwatch, taskId, entry, capability, sessionId, idempotencyKey).ConfigureAwait(false);
            }

            AdapterInvokeResult result;
            var lockKey = entry.Manifest.Id + "|" + (request.Target?.WindowId ?? "default");
            try
            {
                await using var lease = await _sessions.AcquireAsync(lockKey, linked.Token).ConfigureAwait(false);
                var invocation = AdapterInvocation.Create(
                    taskId,
                    entry.Manifest.Id,
                    capability.Name,
                    parameters,
                    sessionId,
                    request.Target?.WindowId,
                    idempotencyKey,
                    evt => PublishAdapterEventAsync(evt, taskId, entry.Manifest.Id, sessionId));
                result = await entry.Adapter.InvokeAsync(invocation, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return await FailAsync(MapCancellation(taskCancellation, timeoutCancellation), stopwatch, taskId, entry, capability, sessionId, idempotencyKey).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _logger.Warn($"adapter {entry.Manifest.Id} threw during {capability.Name}: {error.GetType().Name}: {error.Message}");
                return await FailAsync(
                    BridgeError.Create(ErrorCode.AdapterError, $"Adapter '{entry.Manifest.Id}' failed: {error.Message}"),
                    stopwatch, taskId, entry, capability, sessionId, idempotencyKey).ConfigureAwait(false);
            }

            if (!result.IsSuccess)
            {
                return await FailAsync(
                    result.Error ?? BridgeError.Create(ErrorCode.AdapterError),
                    stopwatch, taskId, entry, capability, sessionId, idempotencyKey).ConfigureAwait(false);
            }

            stopwatch.Stop();
            var data = result.Data ?? BridgeJson.EmptyObject();
            await PublishAsync(new BridgeEvent
            {
                EventType = EventType.TaskSucceeded,
                TaskId = taskId,
                AdapterId = entry.Manifest.Id,
                SessionId = sessionId,
                Payload = BridgeJson.ToElement(new
                {
                    duration_ms = stopwatch.ElapsedMilliseconds,
                    adapter_id = entry.Manifest.Id,
                    capability = capability.Name,
                }),
            }).ConfigureAwait(false);
            _audit.Append(AuditRecordFor(sessionId, taskId, entry.Manifest.Id, capability.Name, idempotencyKey, "ok", null, stopwatch.ElapsedMilliseconds));
            return new InvocationOutcome { TaskId = taskId, Ok = true, Data = data };
        }
        finally
        {
            lock (_activeSync)
            {
                _active.Remove(taskId);
            }
        }
    }

    private async Task<InvocationOutcome> FailAsync(
        BridgeError error,
        Stopwatch stopwatch,
        string taskId,
        AdapterRegistryEntry entry,
        CapabilityDescriptor capability,
        string? sessionId,
        string? idempotencyKey)
    {
        stopwatch.Stop();
        var duration = stopwatch.ElapsedMilliseconds;
        await PublishAsync(new BridgeEvent
        {
            EventType = EventType.TaskFailed,
            TaskId = taskId,
            AdapterId = entry.Manifest.Id,
            SessionId = sessionId,
            Payload = BridgeJson.ToElement(new
            {
                duration_ms = duration,
                adapter_id = entry.Manifest.Id,
                capability = capability.Name,
                code = ErrorCatalog.WireValue(error.Code),
                message = error.Message,
                retryable = error.Retryable,
            }),
        }).ConfigureAwait(false);
        _audit.Append(AuditRecordFor(sessionId, taskId, entry.Manifest.Id, capability.Name, idempotencyKey, "error", error.Code, duration));
        return new InvocationOutcome { TaskId = taskId, Ok = false, Error = error };
    }

    private static BridgeError MapCancellation(CancellationTokenSource taskCancellation, CancellationTokenSource timeoutCancellation)
    {
        if (taskCancellation.IsCancellationRequested)
        {
            return BridgeError.Create(ErrorCode.Cancelled, "The task was cancelled.");
        }

        if (timeoutCancellation.IsCancellationRequested)
        {
            return BridgeError.Create(ErrorCode.Timeout, "The task timed out.");
        }

        return BridgeError.Create(ErrorCode.Cancelled, "The task was cancelled.");
    }

    private Task<InvocationOutcome> StartIdempotent(string key, Func<Task<InvocationOutcome>> execute)
    {
        lock (_idemSync)
        {
            var now = DateTimeOffset.UtcNow;
            CleanupExpired(now);
            if (_idempotency.TryGetValue(key, out var existing))
            {
                return existing.Task.Value;
            }

            while (_idempotency.Count >= MaxIdempotencyEntries)
            {
                var oldest = _idempotency.MinBy(pair => pair.Value.CreatedAt);
                _idempotency.Remove(oldest.Key);
            }

            var lazy = new Lazy<Task<InvocationOutcome>>(
                () => Task.Run(execute),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var entry = new IdempotencyEntry(now, lazy);
            _idempotency[key] = entry;
            return entry.Task.Value;
        }
    }

    private void CleanupExpired(DateTimeOffset now)
    {
        if (_idempotency.Count == 0)
        {
            return;
        }

        var expired = _idempotency
            .Where(pair => now - pair.Value.CreatedAt > IdempotencyTtl)
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in expired)
        {
            _idempotency.Remove(key);
        }
    }

    private async Task PublishAdapterEventAsync(BridgeEvent bridgeEvent, string taskId, string adapterId, string? sessionId)
    {
        if (string.IsNullOrEmpty(bridgeEvent.TaskId))
        {
            bridgeEvent.TaskId = taskId;
        }

        if (string.IsNullOrEmpty(bridgeEvent.AdapterId))
        {
            bridgeEvent.AdapterId = adapterId;
        }

        if (string.IsNullOrEmpty(bridgeEvent.SessionId))
        {
            bridgeEvent.SessionId = sessionId;
        }

        await PublishAsync(bridgeEvent).ConfigureAwait(false);
    }

    private Task PublishAsync(BridgeEvent bridgeEvent) => _eventBus.PublishAsync(bridgeEvent);

    private AuditRecord AuditRecordFor(
        string? sessionId,
        string? taskId,
        string adapterId,
        string capability,
        string? idempotencyKey,
        string status,
        ErrorCode? code,
        long durationMs)
    {
        return new AuditRecord
        {
            Event = "invoke",
            SessionId = sessionId,
            TaskId = taskId,
            AdapterId = adapterId,
            Capability = capability,
            IdempotencyKey = idempotencyKey,
            Status = status,
            Code = code is null ? null : ErrorCatalog.WireValue(code.Value),
            DurationMs = durationMs,
        };
    }

    private sealed class ActiveTask(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
    }

    private sealed class IdempotencyEntry(DateTimeOffset createdAt, Lazy<Task<InvocationOutcome>> task)
    {
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public Lazy<Task<InvocationOutcome>> Task { get; } = task;
    }
}
