using System.Collections.Concurrent;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Composes and runs one Bridge instance: adapters, router, policy, events and the pipe listener.</summary>
public sealed class BridgeRuntime : IAsyncDisposable
{
    private readonly object _sessionSync = new();
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private int _stopped;
    private int _started;

    public BridgeRuntime(LoadedBridgeConfig loaded, BridgeLogger? logger = null)
    {
        Loaded = loaded;
        Config = loaded.Config;
        Logger = logger ?? new BridgeLogger();
        Audit = new AuditLogger(loaded.StateDirectory, Logger);
        EventBus = new EventBus();
        Sessions = new SessionManager();
        Policy = new PolicyEngine(Config.Policy, Logger);
        Registry = new AdapterRegistry(EventBus, Logger);
        Router = new MessageRouter(Config, Registry, Policy, Sessions, EventBus, Audit, Logger);
        Server = new PipeBridgeServer(Config.PipeName, Config.MaxClients, this, Logger);
        var version = typeof(BridgeRuntime).Assembly.GetName().Version;
        BridgeVersion = version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        ServerCapabilities = ["invoke", "cancel", "subscribe", "confirm", "status", "list", "ping"];
        if (Config.EnableRemoteShutdown)
        {
            ServerCapabilities.Add("shutdown");
        }
    }

    public LoadedBridgeConfig Loaded { get; }
    public BridgeConfig Config { get; }
    public BridgeLogger Logger { get; }
    public AuditLogger Audit { get; }
    public EventBus EventBus { get; }
    public SessionManager Sessions { get; }
    public PolicyEngine Policy { get; }
    public AdapterRegistry Registry { get; }
    public MessageRouter Router { get; }
    public PipeBridgeServer Server { get; }
    public string BridgeVersion { get; }
    public List<string> ServerCapabilities { get; }

    /// <summary>Starts adapters, the pipe listener and writes the state file.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("BridgeRuntime has already been started.");
        }

        await Registry.RegisterAsync(new EchoAdapter(), "builtin-echo", cancellationToken).ConfigureAwait(false);

        foreach (var external in Config.ExternalAdapters.Where(item => item.Enabled))
        {
            var hostPath = BridgeConfigLoader.ResolveConfigPath(Loaded.ConfigDirectory, external.HostPath);
            var adapterPath = BridgeConfigLoader.ResolveConfigPath(Loaded.ConfigDirectory, external.AdapterPath);
            var process = new ExternalAdapterProcess(
                external.Id,
                hostPath,
                adapterPath,
                external.RestartOnCrash,
                external.MaxRestarts,
                bridgeEvent => EventBus.PublishAsync(bridgeEvent),
                Logger);
            try
            {
                await Registry.RegisterAsync(process, external.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Logger.Error($"external adapter {external.Id} failed to start: {error.Message}");
                Registry.RegisterUnhealthy(external.Id, external.Id, error.Message);
                await EventBus.PublishAsync(new BridgeEvent
                {
                    EventType = EventType.AdapterUnhealthy,
                    AdapterId = external.Id,
                    Payload = BridgeJson.ToElement(new
                    {
                        registration_id = external.Id,
                        adapter_id = external.Id,
                        reason = error.Message,
                    }),
                }).ConfigureAwait(false);
            }
        }

        await Server.StartAsync(cancellationToken).ConfigureAwait(false);
        WriteStateFile();
        Logger.Info($"bridge {Config.BridgeId} started; pipe={Config.PipeName}; clients={Config.MaxClients}; state={Loaded.StateDirectory}");
    }

    /// <summary>Stops accepting clients, drains, cancels tasks, stops adapters and removes the state file.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        Logger.Info("bridge stopping...");
        await Server.DisposeAsync().ConfigureAwait(false);
        await DrainSessionsAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        CloseAllSessions();
        Router.CancelAll();
        await Registry.StopAllAsync(CancellationToken.None).ConfigureAwait(false);
        Audit.Dispose();
        BridgePaths.DeleteState(Loaded.StateDirectory, Environment.ProcessId);
        Logger.Info("bridge stopped.");
    }

    /// <summary>Returns when shutdown is requested remotely or through <paramref name="cancellationToken"/>.</summary>
    public async Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown requested.
        }
    }

    /// <summary>Requests a graceful shutdown from inside the process (remote shutdown message).</summary>
    public void RequestShutdown()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }
    }

    /// <summary>Builds the data payload of a status response (never includes secrets).</summary>
    public JsonElement BuildStatusData()
    {
        var adapters = Registry.Snapshot();
        var data = new
        {
            bridge_id = Config.BridgeId,
            version = BridgeVersion,
            protocol = BridgeProtocol.Version,
            pid = Environment.ProcessId,
            uptime_ms = (long)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds,
            clients = SessionCount,
            max_clients = Config.MaxClients,
            adapters = adapters.Count,
            healthy_adapters = adapters.Count(entry => entry.Healthy),
            idempotency_entries = Router.IdempotencyEntries,
            active_tasks = Router.ActiveTasks,
            execution_locks = Router.ExecutionLocks,
            pending_confirmations = Policy.PendingConfirmations,
            subscriptions = EventBus.SubscriptionCount,
            max_message_bytes = Config.MaxMessageBytes,
            default_timeout_ms = Config.DefaultTimeoutMs,
            enable_remote_shutdown = Config.EnableRemoteShutdown,
            audit_log = Audit.Path,
        };
        return BridgeJson.ToElement(data);
    }

    /// <summary>Attempts to register a connected session within max_clients.</summary>
    public bool TryRegisterSession(ClientSession session)
    {
        lock (_sessionSync)
        {
            if (_sessions.Count >= Config.MaxClients)
            {
                return false;
            }

            return _sessions.TryAdd(session.SessionId, session);
        }
    }

    /// <summary>Removes a disconnected session.</summary>
    public void UnregisterSession(ClientSession session)
    {
        if (_sessions.TryGetValue(session.SessionId, out var existing) && ReferenceEquals(existing, session))
        {
            _sessions.TryRemove(session.SessionId, out _);
        }
    }

    /// <summary>Current number of authenticated client sessions.</summary>
    public int SessionCount => _sessions.Count;

    /// <summary>Waits for active sessions to finish delivering their in-flight responses.</summary>
    public async Task DrainSessionsAsync(TimeSpan timeout)
    {
        var sessions = _sessions.Values.ToArray();
        foreach (var session in sessions)
        {
            await session.DrainAsync(timeout).ConfigureAwait(false);
        }
    }

    /// <summary>Closes every session (used during shutdown).</summary>
    public void CloseAllSessions()
    {
        foreach (var session in _sessions.Values.ToArray())
        {
            session.Close();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private void WriteStateFile()
    {
        var state = new BridgeStateFile
        {
            BridgeId = Config.BridgeId,
            PipeName = Config.PipeName,
            AuthToken = Config.AuthToken,
            Pid = Environment.ProcessId,
            Version = BridgeVersion,
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        BridgePaths.WriteState(Loaded.StateDirectory, state);
        Logger.Info($"state file written: {BridgePaths.GetStateFilePath(Loaded.StateDirectory)}");
    }
}

/// <summary>Top-level BridgeAgent host entry used by the Agent executable.</summary>
public static class BridgeHost
{
    /// <summary>Runs a bridge until Ctrl+C, SIGTERM or a permitted remote shutdown.</summary>
    public static async Task<int> RunAsync(string configPath, CancellationToken cancellationToken = default)
    {
        LoadedBridgeConfig loaded;
        try
        {
            loaded = BridgeConfigLoader.LoadOrCreate(configPath);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Bridge configuration error: {error.Message}");
            return 1;
        }

        var verbose = string.Equals(Environment.GetEnvironmentVariable("DSH_BRIDGE_VERBOSE"), "1", StringComparison.Ordinal);
        var logger = new BridgeLogger(verbose);
        logger.Info($"config={loaded.ConfigPath} state={loaded.StateDirectory} pipe={loaded.Config.PipeName}");
        if (loaded.GeneratedSecrets)
        {
            logger.Info("pipe_name/auth_token were generated and written back to the config file.");
        }

        var runtime = new BridgeRuntime(loaded, logger);
        using var registration = cancellationToken.Register(runtime.RequestShutdown);
        try
        {
            await runtime.StartAsync(cancellationToken).ConfigureAwait(false);
            logger.Info("Bridge is running. Press Ctrl+C to stop.");
            await runtime.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
            await runtime.StopAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception error)
        {
            logger.Error($"bridge failed: {error}");
            await runtime.StopAsync().ConfigureAwait(false);
            return 1;
        }
        finally
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
        }
    }
}
