using System.IO.Pipes;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Accepts local named-pipe connections and runs one <see cref="ClientSession"/> per connection.</summary>
public sealed class PipeBridgeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly int _maxClients;
    private readonly int _maxInstances;
    private readonly BridgeRuntime _runtime;
    private readonly BridgeLogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _serverLock = new(1, 1);
    private NamedPipeServerStream? _pendingServer;
    private Task? _acceptLoop;

    public PipeBridgeServer(string pipeName, int maxClients, BridgeRuntime runtime, BridgeLogger logger)
    {
        _pipeName = pipeName;
        _maxClients = maxClients;
        _maxInstances = Math.Min(Math.Max(maxClients + 2, 4), 254);
        _runtime = runtime;
        _logger = logger;
    }

    /// <summary>Binds the first pipe instance and starts accepting connections.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var first = CreateServerStream();
        _pendingServer = first;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(first, cancellationToken));
        return Task.CompletedTask;
    }

    /// <summary>Stops accepting new connections. Existing sessions are managed by the runtime.</summary>
    public async Task StopAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        NamedPipeServerStream? pending;
        await _serverLock.WaitAsync().ConfigureAwait(false);
        try
        {
            pending = _pendingServer;
            _pendingServer = null;
        }
        finally
        {
            _serverLock.Release();
        }

        if (pending is not null)
        {
            try
            {
                pending.Dispose();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                _logger.Debug($"pipe listener dispose: {error.Message}");
            }
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException)
            {
                _logger.Debug($"accept loop termination: {error.Message}");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _serverLock.Dispose();
        _lifetime.Dispose();
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream first, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var server = first;
        try
        {
            while (!linked.IsCancellationRequested)
            {
                try
                {
                    await server.WaitForConnectionAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    server.Dispose();
                    break;
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException)
                {
                    server.Dispose();
                    if (linked.IsCancellationRequested)
                    {
                        break;
                    }

                    _logger.Warn($"pipe accept failed: {error.Message}");
                    await Task.Delay(200, linked.Token).ConfigureAwait(false);
                    server = CreateServerStream();
                    await ReplacePendingAsync(server).ConfigureAwait(false);
                    continue;
                }

                var connected = server;
                server = CreateServerStream();
                await ReplacePendingAsync(server).ConfigureAwait(false);

                var session = new ClientSession(connected, _runtime);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await session.RunAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        connected.Dispose();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        finally
        {
            server.Dispose();
        }
    }

    private async Task ReplacePendingAsync(NamedPipeServerStream next)
    {
        await _serverLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _pendingServer = next;
        }
        finally
        {
            _serverLock.Release();
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        var options = PipeOptions.Asynchronous;
        if (OperatingSystem.IsWindows())
        {
            options |= PipeOptions.CurrentUserOnly;
        }

        var stream = new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            _maxInstances,
            PipeTransmissionMode.Byte,
            options,
            inBufferSize: 0,
            outBufferSize: 0);

        if (!OperatingSystem.IsWindows())
        {
            var path = PipeEndpoint.TryGetUnixSocketPath(_pipeName);
            if (path is not null && File.Exists(path))
            {
                BridgePaths.RestrictFile(path);
            }
        }

        return stream;
    }
}
