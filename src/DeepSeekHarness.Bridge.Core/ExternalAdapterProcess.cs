using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Manages one out-of-process AdapterHost and exposes it as an <see cref="IAdapter"/>.</summary>
public sealed class ExternalAdapterProcess : IAdapter, IAsyncDisposable
{
    private readonly string _registrationId;
    private readonly string _hostPath;
    private readonly string _adapterPath;
    private readonly bool _restartOnCrash;
    private readonly int _maxRestarts;
    private readonly Func<BridgeEvent, Task> _eventPublisher;
    private readonly BridgeLogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AdapterInvokeResult>> _pending = new(StringComparer.Ordinal);

    private readonly object _sync = new();
    private Process? _process;
    private Stream? _stdin;
    private CancellationTokenSource? _processLifetime;
    private TaskCompletionSource<AdapterManifest>? _hello;
    private Task? _readTask;
    private Task? _stderrTask;
    private volatile bool _stopping;
    private volatile bool _healthy;
    private volatile string? _lastError;
    private int _restartAttempts;
    private AdapterManifest _manifest;

    /// <summary>Creates an external adapter process description.</summary>
    public ExternalAdapterProcess(
        string registrationId,
        string hostPath,
        string adapterPath,
        bool restartOnCrash,
        int maxRestarts,
        Func<BridgeEvent, Task> eventPublisher,
        BridgeLogger logger)
    {
        _registrationId = registrationId;
        _hostPath = hostPath;
        _adapterPath = adapterPath;
        _restartOnCrash = restartOnCrash;
        _maxRestarts = maxRestarts;
        _eventPublisher = eventPublisher;
        _logger = logger;
        _manifest = new AdapterManifest { Id = registrationId, Name = registrationId, Kind = "external" };
    }

    /// <summary>Raised when process health changes after startup.</summary>
    public event Action<bool, string?>? HealthChanged;

    /// <inheritdoc />
    public AdapterManifest Manifest => _manifest;

    /// <summary>Whether the most recent AdapterHost process completed hello.</summary>
    public bool IsHealthy => _healthy;

    /// <summary>Last unhealthy reason, if any.</summary>
    public string? LastError => _lastError;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = false;
        await StartProcessAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AdapterInvokeResult> InvokeAsync(AdapterInvocation invocation, CancellationToken cancellationToken)
    {
        if (!_healthy || _stdin is null)
        {
            return AdapterInvokeResult.Fail(BridgeError.Create(
                ErrorCode.AdapterError,
                $"External adapter {_manifest.Id} is unhealthy: {_lastError ?? "process is not running"}"));
        }

        var requestId = "req-" + Guid.NewGuid().ToString("N")[..16];
        var tcs = new TaskCompletionSource<AdapterInvokeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;
        var message = new HostInvokeMessage
        {
            RequestId = requestId,
            TaskId = invocation.TaskId,
            Capability = invocation.Capability,
            Params = invocation.Params,
            SessionId = invocation.SessionId,
            WindowId = invocation.WindowId,
            IdempotencyKey = invocation.IdempotencyKey,
        };

        try
        {
            await WriteLineAsync(message, cancellationToken).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(requestId, out _);
            _ = SendCancelAsync(requestId);
            throw;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            _pending.TryRemove(requestId, out _);
            return AdapterInvokeResult.Fail(BridgeError.Create(ErrorCode.AdapterError, $"Failed to send invoke to AdapterHost: {error.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        Process? process;
        lock (_sync)
        {
            process = _process;
        }

        if (process is not null && !process.HasExited)
        {
            try
            {
                await WriteLineAsync(new HostShutdownMessage { RequestId = "shutdown-" + Guid.NewGuid().ToString("N")[..8] }, CancellationToken.None).ConfigureAwait(false);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    _logger.Warn($"failed to kill AdapterHost {_registrationId}: {killError.Message}");
                }
            }
        }

        _healthy = false;
        lock (_sync)
        {
            _processLifetime?.Cancel();
        }

        FailAllPending("AdapterHost stopped.");
        await AwaitBackgroundTasksAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _processLifetime?.Dispose();
        _writeLock.Dispose();
    }

    private async Task StartProcessAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_hostPath))
        {
            throw new FileNotFoundException($"AdapterHost not found: {_hostPath}", _hostPath);
        }

        if (!File.Exists(_adapterPath))
        {
            throw new FileNotFoundException($"Adapter DLL not found: {_adapterPath}", _adapterPath);
        }

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_adapterPath) ?? Environment.CurrentDirectory,
        };
        if (_hostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = "dotnet";
            startInfo.ArgumentList.Add(_hostPath);
        }
        else
        {
            startInfo.FileName = _hostPath;
        }

        startInfo.ArgumentList.Add("--adapter");
        startInfo.ArgumentList.Add(_adapterPath);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var lifetime = new CancellationTokenSource();
        var hello = new TaskCompletionSource<AdapterManifest>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _process = process;
            _processLifetime = lifetime;
            _hello = hello;
            _stdin = null;
        }

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("AdapterHost process did not start.");
            }

            var stdin = process.StandardInput.BaseStream;
            var stdout = process.StandardOutput.BaseStream;
            lock (_sync)
            {
                _stdin = stdin;
            }

            _readTask = Task.Run(() => ReadLoopAsync(process, stdout, lifetime, hello));
            _stderrTask = Task.Run(() => DrainStderrAsync(process));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var manifest = await hello.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(manifest.Id))
            {
                throw new InvalidOperationException("AdapterHost hello did not include a manifest id.");
            }

            _manifest = manifest;
            _healthy = true;
            _lastError = null;
            _logger.Info($"external adapter started: {manifest.Id} (process {process.Id})");
        }
        catch
        {
            _healthy = false;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _logger.Warn($"failed to clean up AdapterHost {_registrationId}: {error.Message}");
            }

            lifetime.Cancel();
            throw;
        }
    }

    private async Task ReadLoopAsync(Process process, Stream stdout, CancellationTokenSource lifetime, TaskCompletionSource<AdapterManifest> hello)
    {
        Exception? failure = null;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var line = await LineJson.ReadAsync(stdout, BridgeProtocol.MaxFrameBytes, lifetime.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonElement root;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    root = document.RootElement.Clone();
                }
                catch (JsonException error)
                {
                    _logger.Warn($"ignored malformed line from AdapterHost {_registrationId}: {error.Message}");
                    continue;
                }

                if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                switch (typeElement.GetString())
                {
                    case HostMessageTypes.Hello:
                    {
                        var message = root.Deserialize<HostHelloMessage>(BridgeJson.Options);
                        if (message?.Manifest is not null)
                        {
                            hello.TrySetResult(message.Manifest);
                        }

                        break;
                    }

                    case HostMessageTypes.Result:
                    {
                        var message = root.Deserialize<HostResultMessage>(BridgeJson.Options);
                        if (message is not null && _pending.TryRemove(message.RequestId, out var pending))
                        {
                            var result = string.Equals(message.Status, "ok", StringComparison.Ordinal)
                                ? AdapterInvokeResult.Ok(message.Data ?? BridgeJson.EmptyObject())
                                : AdapterInvokeResult.Fail(message.Error ?? BridgeError.Create(ErrorCode.AdapterError));
                            pending.TrySetResult(result);
                        }

                        break;
                    }

                    case HostMessageTypes.Event:
                    {
                        var message = root.Deserialize<HostEventMessage>(BridgeJson.Options);
                        if (message is not null)
                        {
                            var evt = message.Event;
                            if (string.IsNullOrEmpty(evt.AdapterId))
                            {
                                evt.AdapterId = _manifest.Id;
                            }

                            try
                            {
                                await _eventPublisher(evt).ConfigureAwait(false);
                            }
                            catch (Exception error)
                            {
                                _logger.Warn($"event publish failed for {_registrationId}: {error.Message}");
                            }
                        }

                        break;
                    }

                    case HostMessageTypes.Pong:
                    default:
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Expected during StopAsync.
        }
        catch (Exception error)
        {
            failure = error;
        }

        hello.TrySetException(failure ?? new IOException("AdapterHost exited before hello."));
        if (!lifetime.IsCancellationRequested && !_stopping)
        {
            OnProcessEnded(process, failure?.Message ?? "AdapterHost process exited.");
        }
    }

    private async Task DrainStderrAsync(Process process)
    {
        try
        {
            while (true)
            {
                var line = await process.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    _logger.Debug($"[{_registrationId}] {line}");
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process is exiting.
        }
    }

    private void OnProcessEnded(Process process, string reason)
    {
        var wasHealthy = _healthy;
        _healthy = false;
        _lastError = reason;
        FailAllPending(reason);
        if (!wasHealthy)
        {
            return;
        }

        _logger.Warn($"adapter process exited unexpectedly: {_registrationId}: {reason}");
        HealthChanged?.Invoke(false, reason);

        if (_restartOnCrash && _restartAttempts < _maxRestarts)
        {
            _ = Task.Run(RestartLoopAsync);
        }
    }

    private async Task RestartLoopAsync()
    {
        while (!_stopping && _restartAttempts < _maxRestarts && !_healthy)
        {
            _restartAttempts++;
            var attempt = _restartAttempts;
            _logger.Info($"restarting AdapterHost {_registrationId} (attempt {attempt}/{_maxRestarts})");
            await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt)).ConfigureAwait(false);
            try
            {
                await StartProcessAsync(CancellationToken.None).ConfigureAwait(false);
                _healthy = true;
                _lastError = null;
                HealthChanged?.Invoke(true, $"restarted after crash (attempt {attempt})");
                return;
            }
            catch (Exception error)
            {
                _lastError = $"restart attempt {attempt} failed: {error.Message}";
                _logger.Warn(_lastError);
            }
        }
    }

    private async Task SendCancelAsync(string requestId)
    {
        try
        {
            await WriteLineAsync(new HostCancelMessage { RequestId = requestId }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The process may already be gone; nothing to cancel.
        }
    }

    private async Task WriteLineAsync(object message, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stdin = _stdin ?? throw new ObjectDisposedException(nameof(ExternalAdapterProcess));
            await LineJson.WriteAsync(stdin, message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void FailAllPending(string reason)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var pending))
            {
                pending.TrySetResult(AdapterInvokeResult.Fail(BridgeError.Create(ErrorCode.AdapterError, reason)));
            }
        }
    }

    private async Task AwaitBackgroundTasksAsync()
    {
        foreach (var task in new[] { _readTask, _stderrTask })
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException)
            {
                _logger.Debug($"AdapterHost background task did not end cleanly: {error.Message}");
            }
        }
    }
}
