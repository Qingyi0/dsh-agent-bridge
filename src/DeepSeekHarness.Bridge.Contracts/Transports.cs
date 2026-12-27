using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeepSeekHarness.Bridge.Contracts;

/// <summary>Raised when a frame declares a payload larger than the configured limit.</summary>
public sealed class FrameTooLargeException(int length, int maxBytes)
    : Exception($"Frame length {length} exceeds maximum {maxBytes} bytes.")
{
    /// <summary>Declared frame length.</summary>
    public int Length { get; } = length;

    /// <summary>Configured maximum.</summary>
    public int MaxBytes { get; } = maxBytes;
}

/// <summary>Length-prefixed UTF-8 JSON framing: 4-byte little-endian length followed by payload.</summary>
public static class FrameCodec
{
    /// <summary>Reads one frame. Returns null on a clean EOF before the header.</summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken cancellationToken = default)
    {
        var header = new byte[BridgeProtocol.HeaderBytes];
        var read = await ReadAtMostAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < header.Length)
        {
            await ReadExactlyAsync(stream, header.AsMemory(read), cancellationToken).ConfigureAwait(false);
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0)
        {
            throw new InvalidDataException($"Invalid frame length: {length}.");
        }

        if (length > maxBytes)
        {
            throw new FrameTooLargeException(length, maxBytes);
        }

        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    /// <summary>Writes one frame.</summary>
    public static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, int maxBytes = BridgeProtocol.MaxFrameBytes, CancellationToken cancellationToken = default)
    {
        if (payload.Length <= 0)
        {
            throw new InvalidDataException("Frame payload must not be empty.");
        }

        if (payload.Length > maxBytes)
        {
            throw new FrameTooLargeException(payload.Length, maxBytes);
        }

        var header = new byte[BridgeProtocol.HeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Serializes a model and writes it as one frame.</summary>
    public static Task WriteJsonFrameAsync(Stream stream, object message, int maxBytes = BridgeProtocol.MaxFrameBytes, CancellationToken cancellationToken = default)
    {
        var payload = BridgeJson.SerializeToUtf8Bytes(message);
        return WriteFrameAsync(stream, payload, maxBytes, cancellationToken);
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var chunk = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (chunk == 0)
            {
                break;
            }

            read += chunk;
        }

        return read;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var chunk = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (chunk == 0)
            {
                throw new EndOfStreamException("Unexpected end of stream while reading a frame.");
            }

            read += chunk;
        }
    }
}

/// <summary>Line-delimited UTF-8 JSON helpers used between Bridge and AdapterHost.</summary>
public static class LineJson
{
    /// <summary>Reads one newline-terminated JSON line. Returns null on EOF.</summary>
    public static async Task<string?> ReadAsync(Stream stream, int maxBytes = BridgeProtocol.MaxFrameBytes, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        var single = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(single.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }

            var value = single[0];
            if (value == (byte)'\n')
            {
                var bytes = buffer.ToArray();
                var length = bytes.Length > 0 && bytes[^1] == (byte)'\r' ? bytes.Length - 1 : bytes.Length;
                return Encoding.UTF8.GetString(bytes, 0, length);
            }

            buffer.WriteByte(value);
            if (buffer.Length > maxBytes)
            {
                throw new FrameTooLargeException((int)buffer.Length, maxBytes);
            }
        }
    }

    /// <summary>Serializes a model as one JSON line and flushes.</summary>
    public static async Task WriteAsync(Stream stream, object message, CancellationToken cancellationToken = default)
    {
        var payload = BridgeJson.SerializeToUtf8Bytes(message);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Exception thrown by <see cref="BridgeClient"/> for protocol-level failures.</summary>
public sealed class BridgeClientException : Exception
{
    /// <summary>Creates a client exception.</summary>
    public BridgeClientException(string message, BridgeError? error = null, Exception? inner = null)
        : base(message, inner)
    {
        Error = error;
    }

    /// <summary>Structured protocol error when available.</summary>
    public BridgeError? Error { get; }
}

/// <summary>Typed named-pipe client implementing handshake, framing, correlation, events and confirmations.</summary>
public sealed class BridgeClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _readLoop;
    private int _disposed;

    private BridgeClient(NamedPipeClientStream stream)
    {
        _stream = stream;
        _readLoop = Task.Run(ReadLoopAsync);
    }

    /// <summary>Raised for every event message received from the bridge.</summary>
    public event Action<BridgeEvent>? EventReceived;

    /// <summary>Raised when the connection closes unexpectedly.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>Handshake response returned by the bridge.</summary>
    public HelloAckMessage? Handshake { get; private set; }

    /// <summary>Session id assigned by the bridge.</summary>
    public string? SessionId { get; private set; }

    /// <summary>Client identity used in hello.</summary>
    public string ClientId { get; private set; } = "harness-plugin";

    /// <summary>Client version used in hello.</summary>
    public string ClientVersion { get; private set; } = "1.0.0";

    /// <summary>Connects to the bridge and completes the hello/hello_ack handshake.</summary>
    public static async Task<BridgeClient> ConnectAsync(
        string pipeName,
        string authToken,
        string? clientId = null,
        string? clientVersion = null,
        int connectTimeoutMs = 5_000,
        string protocol = BridgeProtocol.Version,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        }

        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await stream.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var client = new BridgeClient(stream)
        {
            ClientId = string.IsNullOrWhiteSpace(clientId) ? "harness-plugin" : clientId,
            ClientVersion = string.IsNullOrWhiteSpace(clientVersion) ? "1.0.0" : clientVersion,
        };

        try
        {
            var hello = new HelloMessage
            {
                Id = "hello-" + Guid.NewGuid().ToString("N")[..12],
                Protocol = protocol,
                ClientId = client.ClientId,
                ClientVersion = client.ClientVersion,
                AuthToken = authToken,
                Capabilities = ["invoke", "cancel", "subscribe", "confirm", "status", "list"],
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var response = await client.RequestAsync(hello, timeout.Token).ConfigureAwait(false);
            var ack = response.Deserialize<HelloAckMessage>(BridgeJson.Options)
                ?? throw new BridgeClientException("hello_ack response could not be parsed.");
            if (!ack.IsOk)
            {
                throw new BridgeClientException(ack.Error?.Message ?? "Handshake failed.", ack.Error);
            }

            client.Handshake = ack;
            client.SessionId = ack.SessionId;
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Sends a request object and waits for the correlated response.</summary>
    public async Task<JsonElement> RequestAsync(object message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var node = JsonSerializer.SerializeToNode(message, BridgeJson.Options) as JsonObject
            ?? throw new InvalidOperationException("Only JSON object messages are supported.");
        var id = node["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id))
        {
            var type = node["type"]?.GetValue<string>() ?? "msg";
            id = $"{type}-{Guid.NewGuid():N}";
            node["id"] = id;
        }

        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, tcs))
        {
            throw new InvalidOperationException($"Duplicate message id: {id}");
        }

        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(node, BridgeJson.Options);
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await FrameCodec.WriteFrameAsync(_stream, payload, BridgeProtocol.MaxFrameBytes, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    /// <summary>Sends an invoke request.</summary>
    public async Task<ResultMessage> InvokeAsync(
        string adapterId,
        string capability,
        JsonElement parameters,
        int? timeoutMs = null,
        string? idempotencyKey = null,
        string? windowId = null,
        CancellationToken cancellationToken = default)
    {
        var message = new InvokeMessage
        {
            Id = "invoke-" + Guid.NewGuid().ToString("N")[..16],
            Protocol = BridgeProtocol.Version,
            SessionId = SessionId,
            Target = new TargetRef { AdapterId = adapterId, WindowId = windowId },
            Capability = capability,
            Params = parameters,
            Options = timeoutMs is null ? null : new InvokeOptions { TimeoutMs = timeoutMs },
            IdempotencyKey = idempotencyKey,
        };
        var response = await RequestAsync(message, cancellationToken).ConfigureAwait(false);
        return DeserializeResult(response);
    }

    /// <summary>Queries bridge status.</summary>
    public Task<ResultMessage> StatusAsync(CancellationToken cancellationToken = default) =>
        RequestResultAsync(new StatusMessage { Id = "status-" + Guid.NewGuid().ToString("N")[..12] }, cancellationToken);

    /// <summary>Lists registered adapters and capabilities.</summary>
    public Task<ResultMessage> ListAsync(CancellationToken cancellationToken = default) =>
        RequestResultAsync(new ListMessage { Id = "list-" + Guid.NewGuid().ToString("N")[..12] }, cancellationToken);

    /// <summary>Cancels a running task by task id.</summary>
    public Task<ResultMessage> CancelAsync(string taskId, CancellationToken cancellationToken = default) =>
        RequestResultAsync(new CancelMessage { Id = "cancel-" + Guid.NewGuid().ToString("N")[..12], TaskId = taskId }, cancellationToken);

    /// <summary>Subscribes to event types; use "*" to receive all.</summary>
    public Task<ResultMessage> SubscribeAsync(IEnumerable<string> eventTypes, CancellationToken cancellationToken = default) =>
        RequestResultAsync(new SubscribeMessage
        {
            Id = "subscribe-" + Guid.NewGuid().ToString("N")[..12],
            EventTypes = eventTypes.ToList(),
        }, cancellationToken);

    /// <summary>Approves or denies a pending confirmation.</summary>
    public Task<ResultMessage> ConfirmAsync(string confirmationId, bool approved, string? reason = null, CancellationToken cancellationToken = default) =>
        RequestResultAsync(new ConfirmMessage
        {
            Id = "confirm-" + Guid.NewGuid().ToString("N")[..12],
            ConfirmationId = confirmationId,
            Approved = approved,
            Reason = reason,
        }, cancellationToken);

    /// <summary>Sends ping and returns the pong response.</summary>
    public async Task<PongMessage> PingAsync(CancellationToken cancellationToken = default)
    {
        var id = "ping-" + Guid.NewGuid().ToString("N")[..12];
        var response = await RequestAsync(new PingMessage { Id = id }, cancellationToken).ConfigureAwait(false);
        return response.Deserialize<PongMessage>(BridgeJson.Options)
            ?? throw new BridgeClientException("pong response could not be parsed.");
    }

    /// <summary>Requests remote shutdown (may be rejected by policy).</summary>
    public Task<ResultMessage> ShutdownAsync(CancellationToken cancellationToken = default) =>
        RequestResultAsync(new ShutdownMessage { Id = "shutdown-" + Guid.NewGuid().ToString("N")[..12] }, cancellationToken);

    /// <summary>Disposes the connection and fails pending requests.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        FailPending(new ObjectDisposedException(nameof(BridgeClient)));
        try
        {
            await _readLoop.ConfigureAwait(false);
        }
        catch
        {
            // Read loop termination is expected during disposal.
        }

        _writeLock.Dispose();
        _lifetime.Dispose();
    }

    private async Task<ResultMessage> RequestResultAsync(object request, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(request, cancellationToken).ConfigureAwait(false);
        return DeserializeResult(response);
    }

    private static ResultMessage DeserializeResult(JsonElement response)
    {
        var result = response.Deserialize<ResultMessage>(BridgeJson.Options)
            ?? throw new BridgeClientException("Response is not a valid result message.");
        if (!string.Equals(result.Type, MessageTypes.Result, StringComparison.Ordinal))
        {
            throw new BridgeClientException($"Unexpected response type: {result.Type}");
        }

        return result;
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var frame = await FrameCodec.ReadFrameAsync(_stream, BridgeProtocol.MaxFrameBytes, _lifetime.Token).ConfigureAwait(false);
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
                catch (JsonException error)
                {
                    failure = new BridgeClientException("Bridge sent malformed JSON.", null, error);
                    break;
                }

                if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var type = typeElement.GetString();
                if (string.Equals(type, MessageTypes.Event, StringComparison.Ordinal))
                {
                    var bridgeEvent = root.Deserialize<EventMessage>(BridgeJson.Options);
                    if (bridgeEvent is not null)
                    {
                        RaiseEvent(bridgeEvent);
                    }

                    continue;
                }

                if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                {
                    var id = idElement.GetString();
                    if (id is not null && _pending.TryRemove(id, out var tcs))
                    {
                        tcs.TrySetResult(root);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Normal disposal.
        }
        catch (Exception error)
        {
            failure = error;
        }

        if (!_lifetime.IsCancellationRequested)
        {
            FailPending(failure ?? new EndOfStreamException("Bridge closed the connection."));
            try
            {
                Closed?.Invoke(failure);
            }
            catch
            {
                // Observers must not break connection teardown.
            }
        }
    }

    private void RaiseEvent(BridgeEvent bridgeEvent)
    {
        var handlers = EventReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<BridgeEvent> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(bridgeEvent);
            }
            catch
            {
                // A subscriber exception must not terminate the read loop.
            }
        }
    }

    private void FailPending(Exception error)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetException(error);
            }
        }
    }
}

/// <summary>Unix domain socket fallback helpers (reserved for non-Windows named pipes).</summary>
public static class PipeEndpoint
{
    /// <summary>Returns the local endpoint path used by .NET named pipes on Unix for diagnostics.</summary>
    public static string? TryGetUnixSocketPath(string pipeName)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var temp = Path.GetTempPath();
        return Path.Combine(temp, "CoreFxPipe_" + pipeName);
    }
}
