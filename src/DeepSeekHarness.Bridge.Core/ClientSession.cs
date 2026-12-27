using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>One authenticated client connection: handshake, dispatch, events and confirmation replies.</summary>
public sealed class ClientSession
{
    private readonly Stream _stream;
    private readonly BridgeRuntime _runtime;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _subscriptionSync = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly object _inflightSync = new();
    private readonly HashSet<Task> _inflight = [];
    private int _closed;

    public ClientSession(Stream stream, BridgeRuntime runtime)
    {
        _stream = stream;
        _runtime = runtime;
        SessionId = "session-" + Guid.NewGuid().ToString("N")[..12];
    }

    /// <summary>Server-assigned session id.</summary>
    public string SessionId { get; }

    /// <summary>Runs the session until the client disconnects, errors or the server shuts down.</summary>
    public async Task RunAsync()
    {
        try
        {
            if (!await HandshakeAsync().ConfigureAwait(false))
            {
                return;
            }

            await DispatchLoopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Normal server shutdown.
        }
        catch (Exception error) when (error is IOException or EndOfStreamException or ObjectDisposedException or InvalidDataException or FrameTooLargeException)
        {
            _runtime.Logger.Debug($"session {SessionId} ended: {error.Message}");
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Requests the session to close.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            try
            {
                _lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            try
            {
                _stream.Dispose();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // Best-effort teardown.
            }
        }
    }

    /// <summary>Waits for in-flight requests to finish (bounded) during graceful shutdown.</summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        Task[] tasks;
        lock (_inflightSync)
        {
            tasks = _inflight.ToArray();
        }

        if (tasks.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            _runtime.Logger.Debug($"session {SessionId} drain timed out: {error.Message}");
        }
    }

    private async Task<bool> HandshakeAsync()
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        byte[]? frame;
        try
        {
            frame = await FrameCodec.ReadFrameAsync(_stream, _runtime.Config.MaxMessageBytes, handshake.Token).ConfigureAwait(false);
        }
        catch (FrameTooLargeException error)
        {
            await SendHandshakeErrorAsync(null, ErrorCode.BadRequest, error.Message).ConfigureAwait(false);
            return false;
        }

        if (frame is null)
        {
            return false;
        }

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(frame);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            await SendHandshakeErrorAsync(null, ErrorCode.BadRequest, "Message is not valid JSON.").ConfigureAwait(false);
            return false;
        }

        var id = ExtractId(root);
        var violation = ProtocolContract.Validate(root);
        if (violation is not null)
        {
            await SendHandshakeErrorAsync(id, violation.Code, violation.Message).ConfigureAwait(false);
            return false;
        }

        if (!root.TryGetProperty("type", out var typeElement)
            || !string.Equals(typeElement.GetString(), MessageTypes.Hello, StringComparison.Ordinal))
        {
            await SendHandshakeErrorAsync(id, ErrorCode.BadRequest, "The first message must be hello.").ConfigureAwait(false);
            return false;
        }

        var hello = root.Deserialize<HelloMessage>(BridgeJson.Options);
        if (hello is null || !TokensEqual(hello.AuthToken, _runtime.Config.AuthToken))
        {
            await SendHandshakeErrorAsync(id, ErrorCode.Unauthorized, "Authentication failed: invalid or missing auth_token.").ConfigureAwait(false);
            return false;
        }

        if (!_runtime.TryRegisterSession(this))
        {
            await SendHandshakeErrorAsync(id, ErrorCode.BadRequest, "max_clients reached.").ConfigureAwait(false);
            return false;
        }

        var ack = new HelloAckMessage
        {
            Id = id,
            Protocol = BridgeProtocol.Version,
            Status = "ok",
            BridgeId = _runtime.Config.BridgeId,
            BridgeVersion = _runtime.BridgeVersion,
            SessionId = SessionId,
            Capabilities = _runtime.ServerCapabilities,
        };
        await SendAsync(ack).ConfigureAwait(false);
        _runtime.Logger.Info($"client connected: session={SessionId} client={hello.ClientId} version={hello.ClientVersion ?? "unknown"}");
        return true;
    }

    private async Task DispatchLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            byte[]? frame;
            try
            {
                frame = await FrameCodec.ReadFrameAsync(_stream, _runtime.Config.MaxMessageBytes, _lifetime.Token).ConfigureAwait(false);
            }
            catch (FrameTooLargeException error)
            {
                await SendErrorResultAsync(null, ErrorCode.BadRequest, error.Message).ConfigureAwait(false);
                break;
            }
            catch (InvalidDataException error)
            {
                await SendErrorResultAsync(null, ErrorCode.BadRequest, error.Message).ConfigureAwait(false);
                break;
            }

            if (frame is null)
            {
                break;
            }

            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(frame);
                root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                await SendErrorResultAsync(null, ErrorCode.BadRequest, "Message is not valid JSON.").ConfigureAwait(false);
                continue;
            }

            var id = ExtractId(root);
            var violation = ProtocolContract.Validate(root);
            if (violation is not null)
            {
                await SendErrorResultAsync(id, violation.Code, violation.Message).ConfigureAwait(false);
                continue;
            }

            var type = root.GetProperty("type").GetString()!;
            try
            {
                if (!await HandleMessageAsync(type, root, id).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
            {
                await SendErrorResultAsync(id, ErrorCode.BadRequest, error.Message).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> HandleMessageAsync(string type, JsonElement root, string? id)
    {
        switch (type)
        {
            case MessageTypes.Ping:
                await SendAsync(new PongMessage { Id = id, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }).ConfigureAwait(false);
                return true;

            case MessageTypes.Status:
                await SendAsync(ResultMessage.Ok(id, _runtime.BuildStatusData())).ConfigureAwait(false);
                return true;

            case MessageTypes.List:
                await SendAsync(ResultMessage.Ok(id, _runtime.Registry.ListData())).ConfigureAwait(false);
                return true;

            case MessageTypes.Invoke:
            {
                var invoke = root.Deserialize<InvokeMessage>(BridgeJson.Options)
                    ?? throw new InvalidOperationException("Invalid invoke message.");
                TrackInvoke(invoke);
                return true;
            }

            case MessageTypes.Cancel:
            {
                var cancel = root.Deserialize<CancelMessage>(BridgeJson.Options)
                    ?? throw new InvalidOperationException("Invalid cancel message.");
                var cancelled = _runtime.Router.CancelTask(cancel.TaskId);
                await SendAsync(ResultMessage.Ok(id, BridgeJson.ToElement(new { task_id = cancel.TaskId, cancelled }))).ConfigureAwait(false);
                return true;
            }

            case MessageTypes.Subscribe:
            {
                var subscribe = root.Deserialize<SubscribeMessage>(BridgeJson.Options)
                    ?? throw new InvalidOperationException("Invalid subscribe message.");
                var subscription = _runtime.EventBus.Subscribe(SessionId, subscribe.EventTypes, SendEventAsync);
                lock (_subscriptionSync)
                {
                    _subscriptions.Add(subscription);
                }

                await SendAsync(ResultMessage.Ok(id, BridgeJson.ToElement(new
                {
                    subscribed = subscribe.EventTypes,
                    subscription_count = _subscriptions.Count,
                }))).ConfigureAwait(false);
                return true;
            }

            case MessageTypes.Confirm:
            {
                var confirm = root.Deserialize<ConfirmMessage>(BridgeJson.Options)
                    ?? throw new InvalidOperationException("Invalid confirm message.");
                var found = _runtime.Policy.Confirm(confirm.ConfirmationId, confirm.Approved);
                if (!found)
                {
                    await SendAsync(ResultMessage.Fail(id, BridgeError.Create(ErrorCode.BadRequest, $"Unknown or expired confirmation_id: {confirm.ConfirmationId}."))).ConfigureAwait(false);
                }
                else
                {
                    await SendAsync(ResultMessage.Ok(id, BridgeJson.ToElement(new
                    {
                        confirmation_id = confirm.ConfirmationId,
                        approved = confirm.Approved,
                    }))).ConfigureAwait(false);
                }

                return true;
            }

            case MessageTypes.Shutdown:
            {
                if (!_runtime.Config.EnableRemoteShutdown)
                {
                    await SendAsync(ResultMessage.Fail(id, BridgeError.Create(ErrorCode.RemoteShutdownDisabled))).ConfigureAwait(false);
                    return true;
                }

                await SendAsync(ResultMessage.Ok(id, BridgeJson.ToElement(new { shutting_down = true }))).ConfigureAwait(false);
                _runtime.Logger.Info($"remote shutdown requested by session {SessionId}");
                _runtime.RequestShutdown();
                return false;
            }

            case MessageTypes.Hello:
            case MessageTypes.HelloAck:
            case MessageTypes.Result:
            case MessageTypes.Event:
            case MessageTypes.Pong:
                await SendAsync(ResultMessage.Fail(id, BridgeError.Create(ErrorCode.BadRequest, $"Unexpected message type from client: {type}"))).ConfigureAwait(false);
                return true;

            default:
                await SendAsync(ResultMessage.Fail(id, BridgeError.Create(ErrorCode.BadRequest, $"Unknown message type: {type}"))).ConfigureAwait(false);
                return true;
        }
    }

    private void TrackInvoke(InvokeMessage invoke)
    {
        var task = Task.Run(async () =>
        {
            ResultMessage result;
            try
            {
                result = await _runtime.Router.RouteInvokeAsync(invoke, SessionId).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _runtime.Logger.Error($"invoke failed unexpectedly: {error}");
                result = ResultMessage.Fail(invoke.Id, BridgeError.Create(ErrorCode.InternalError, "Internal bridge error."));
            }

            try
            {
                await SendAsync(result).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _runtime.Logger.Debug($"result for {invoke.Id} not delivered: {error.Message}");
            }
        });

        lock (_inflightSync)
        {
            _inflight.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_inflightSync)
                {
                    _inflight.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task SendEventAsync(EventMessage message)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        try
        {
            await SendAsync(message).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _runtime.Logger.Debug($"event not delivered to {SessionId}: {error.Message}");
        }
    }

    private async Task SendAsync(object message)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            throw new ObjectDisposedException(nameof(ClientSession));
        }

        var payload = BridgeJson.SerializeToUtf8Bytes(message);
        await _writeLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            await FrameCodec.WriteFrameAsync(_stream, payload, _runtime.Config.MaxMessageBytes, _lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SendHandshakeErrorAsync(string? id, ErrorCode code, string message)
    {
        try
        {
            await SendAsync(new HelloAckMessage
            {
                Id = id ?? NewErrorId(),
                Protocol = BridgeProtocol.Version,
                Status = "error",
                BridgeId = _runtime.Config.BridgeId,
                BridgeVersion = _runtime.BridgeVersion,
                Error = BridgeError.Create(code, message),
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _runtime.Logger.Debug($"handshake error not delivered: {error.Message}");
        }
    }

    private async Task SendErrorResultAsync(string? id, ErrorCode code, string message)
    {
        try
        {
            await SendAsync(ResultMessage.Fail(id ?? NewErrorId(), BridgeError.Create(code, message))).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _runtime.Logger.Debug($"error result not delivered: {error.Message}");
        }
    }

    private async Task CloseAsync()
    {
        if (Volatile.Read(ref _closed) == 0)
        {
            Close();
        }

        lock (_subscriptionSync)
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }

            _subscriptions.Clear();
        }

        _runtime.UnregisterSession(this);
        _runtime.Logger.Info($"client disconnected: session={SessionId}");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static bool TokensEqual(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var left = Encoding.UTF8.GetBytes(provided);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string? ExtractId(JsonElement root)
    {
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("id", out var idElement)
            && idElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(idElement.GetString())
            ? idElement.GetString()
            : null;
    }

    private static string NewErrorId() => "error-" + Guid.NewGuid().ToString("N")[..12];
}
