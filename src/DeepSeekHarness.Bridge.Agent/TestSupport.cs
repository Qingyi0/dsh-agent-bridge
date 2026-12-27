using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DeepSeekHarness.Bridge.Contracts;
using DeepSeekHarness.Bridge.Core;

namespace DeepSeekHarness.Bridge.Agent;

/// <summary>Runs named checks, records PASS/FAIL lines and writes the requested log file.</summary>
public sealed class SuiteRunner
{
    private readonly List<string> _lines = [];
    private readonly TextWriter _console;

    public SuiteRunner(TextWriter? console = null)
    {
        _console = console ?? Console.Out;
    }

    public int Passed { get; private set; }
    public int Failed { get; private set; }
    public IReadOnlyList<string> Lines => _lines;

    public async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test().ConfigureAwait(false);
            Passed++;
            Add($"PASS  {name}");
        }
        catch (Exception error)
        {
            Failed++;
            Add($"FAIL  {name}: {error.Message}");
        }
    }

    public void Add(string line)
    {
        _lines.Add(line);
        _console.WriteLine(line);
    }

    public void WriteLog(string outputPath)
    {
        var full = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllLines(full, _lines, new UTF8Encoding(false));
    }

    public static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'.");
        }
    }
}

/// <summary>Finds repository paths needed by contract and adapter tests.</summary>
public static class RepoPaths
{
    public static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DeepSeekHarnessBridge.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        var current = new DirectoryInfo(Environment.CurrentDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "DeepSeekHarnessBridge.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        // Release layout: published executable sits next to contracts/ and adapters/.
        var baseDirectory = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(baseDirectory, "contracts", "bridge.schema.json")) &&
            File.Exists(Path.Combine(baseDirectory, "adapters", "SampleAdapter.dll")))
        {
            return baseDirectory;
        }

        throw new DirectoryNotFoundException("Could not locate DeepSeekHarnessBridge.sln from AppContext.BaseDirectory or the current directory, and no release layout was found next to the executable.");
    }

    public static string ContractsDirectory => Path.Combine(FindRoot(), "contracts");

    public static string FindBuildOutput(string projectName, string assemblyFileName)
    {
        var root = FindRoot();
        var projectDir = Path.Combine(root, "src", projectName, "bin");
        if (!Directory.Exists(projectDir))
        {
            // Release layout: executables live at the root, adapter DLLs in adapters/.
            if (projectName == "DeepSeekHarness.Bridge.AdapterHost")
            {
                foreach (var candidate in new[]
                         {
                             Path.Combine(root, "AdapterHost.dll"),
                             Path.Combine(root, "AdapterHost.exe"),
                             Path.Combine(root, "AdapterHost"),
                         })
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            if (projectName == "DeepSeekHarness.SampleAdapter")
            {
                var adapter = Path.Combine(root, "adapters", assemblyFileName);
                if (File.Exists(adapter))
                {
                    return adapter;
                }
            }

            throw new DirectoryNotFoundException($"Build output directory not found: {projectDir}. Run 'dotnet build DeepSeekHarnessBridge.sln' first.");
        }

        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        var preferred = Path.Combine(projectDir, configuration, "net8.0", assemblyFileName);
        if (File.Exists(preferred))
        {
            return preferred;
        }

        var found = Directory.GetFiles(projectDir, assemblyFileName, SearchOption.AllDirectories).FirstOrDefault();
        return found ?? throw new FileNotFoundException($"Could not find {assemblyFileName} under {projectDir}. Build the solution first.", preferred);
    }
}

/// <summary>Starts an isolated bridge instance with a temporary config and state directory.</summary>
public sealed class TestBridge : IAsyncDisposable
{
    private readonly string _tempDirectory;

    private TestBridge(string tempDirectory, BridgeRuntime runtime, LoadedBridgeConfig loaded)
    {
        _tempDirectory = tempDirectory;
        Runtime = runtime;
        Loaded = loaded;
    }

    public BridgeRuntime Runtime { get; }
    public LoadedBridgeConfig Loaded { get; }
    public string PipeName => Loaded.Config.PipeName;
    public string AuthToken => Loaded.Config.AuthToken;

    public static async Task<TestBridge> StartAsync(Action<BridgeConfig>? configure = null, bool includeExternal = true)
    {
        var temp = Path.Combine(Path.GetTempPath(), "dsh-bridge-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(temp);
        var config = new BridgeConfig
        {
            BridgeId = "test-bridge",
            PipeName = "dsh-bridge-test-" + Guid.NewGuid().ToString("N")[..12],
            AuthToken = "test-token-" + Guid.NewGuid().ToString("N"),
            StateDirectory = Path.Combine(temp, "state"),
            MaxClients = 64,
            MaxMessageBytes = BridgeProtocol.MaxFrameBytes,
            DefaultTimeoutMs = 15_000,
            EnableRemoteShutdown = false,
            Policy = new PolicyConfig
            {
                AutoApproveRisks = ["low", "medium"],
                DeniedCapabilities = [],
                ConfirmationTimeoutMs = 5_000,
            },
            ExternalAdapters = [],
        };

        if (includeExternal)
        {
            config.ExternalAdapters.Add(new ExternalAdapterConfig
            {
                Id = "sample-external",
                HostPath = RepoPaths.FindBuildOutput("DeepSeekHarness.Bridge.AdapterHost", "AdapterHost.dll"),
                AdapterPath = RepoPaths.FindBuildOutput("DeepSeekHarness.SampleAdapter", "SampleAdapter.dll"),
                Enabled = true,
                RestartOnCrash = true,
                MaxRestarts = 2,
            });
        }

        configure?.Invoke(config);
        var configPath = Path.Combine(temp, "bridge.json");
        var options = new JsonSerializerOptions(BridgeJson.Options) { WriteIndented = true };
        File.WriteAllText(configPath, JsonSerializer.Serialize(config, options) + "\n", new UTF8Encoding(false));
        var loaded = BridgeConfigLoader.LoadOrCreate(configPath);
        var logger = new BridgeLogger(verbose: false, output: TextWriter.Null);
        var runtime = new BridgeRuntime(loaded, logger);
        try
        {
            await runtime.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            await runtime.StopAsync().ConfigureAwait(false);
            throw;
        }

        return new TestBridge(temp, runtime, loaded);
    }

    public Task<BridgeClient> ConnectAsync(string? token = null, string clientId = "selftest-client")
    {
        return BridgeClient.ConnectAsync(PipeName, token ?? AuthToken, clientId, "1.0.0", 5_000);
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync().ConfigureAwait(false);
        await Task.Delay(50).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Temporary test directory cleanup is best effort.
        }
    }
}

/// <summary>Collects events delivered to a client for ordered assertions.</summary>
public sealed class EventInbox : IDisposable
{
    private readonly BridgeClient _client;
    private readonly Channel<BridgeEvent> _channel = Channel.CreateUnbounded<BridgeEvent>();
    private readonly ConcurrentQueue<BridgeEvent> _all = new();

    public EventInbox(BridgeClient client)
    {
        _client = client;
        _client.EventReceived += OnEvent;
    }

    public IReadOnlyList<BridgeEvent> All => _all.ToArray();

    public async Task<BridgeEvent> NextAsync(Func<BridgeEvent, bool>? predicate = null, int timeoutMs = 5_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (true)
        {
            var item = await _channel.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            if (predicate is null || predicate(item))
            {
                return item;
            }
        }
    }

    public int Count(Func<BridgeEvent, bool> predicate) => _all.Count(predicate);

    public void Dispose()
    {
        _client.EventReceived -= OnEvent;
    }

    private void OnEvent(BridgeEvent bridgeEvent)
    {
        _all.Enqueue(bridgeEvent);
        _channel.Writer.TryWrite(bridgeEvent);
    }
}

/// <summary>Minimal raw framed client used to inject malformed frames and test handshake failures.</summary>
public sealed class RawPipeClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _stream;

    private RawPipeClient(NamedPipeClientStream stream)
    {
        _stream = stream;
    }

    public static async Task<RawPipeClient> ConnectAndHelloAsync(string pipeName, string token, string protocol = BridgeProtocol.Version)
    {
        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await stream.ConnectAsync(5_000).ConfigureAwait(false);
        var client = new RawPipeClient(stream);
        var hello = new HelloMessage
        {
            Id = "hello-raw",
            Protocol = protocol,
            ClientId = "raw-test",
            ClientVersion = "1.0.0",
            AuthToken = token,
        };
        await client.SendAsync(hello).ConfigureAwait(false);
        var ack = await client.ReadAsync().ConfigureAwait(false);
        if (!string.Equals(ack.GetProperty("status").GetString(), "ok", StringComparison.Ordinal))
        {
            var error = ack.TryGetProperty("error", out var err) ? err.GetProperty("code").GetString() : "unknown";
            throw new InvalidOperationException($"Raw handshake failed: {error}");
        }

        return client;
    }

    public async Task SendAsync(object message)
    {
        var bytes = BridgeJson.SerializeToUtf8Bytes(message);
        await FrameCodec.WriteFrameAsync(_stream, bytes, BridgeProtocol.MaxFrameBytes, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task SendRawFrameAsync(byte[] payload)
    {
        await FrameCodec.WriteFrameAsync(_stream, payload, BridgeProtocol.MaxFrameBytes, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<JsonElement> ReadAsync(int timeoutMs = 5_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var frame = await FrameCodec.ReadFrameAsync(_stream, BridgeProtocol.MaxFrameBytes, cts.Token).ConfigureAwait(false)
            ?? throw new EndOfStreamException("Raw pipe closed.");
        using var document = JsonDocument.Parse(frame);
        return document.RootElement.Clone();
    }

    public static async Task<JsonElement> RawConnectReadAsync(string pipeName, object hello, int timeoutMs = 5_000)
    {
        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await stream.ConnectAsync(5_000).ConfigureAwait(false);
        await using (stream)
        {
            var bytes = BridgeJson.SerializeToUtf8Bytes(hello);
            await FrameCodec.WriteFrameAsync(stream, bytes, BridgeProtocol.MaxFrameBytes, CancellationToken.None).ConfigureAwait(false);
            using var cts = new CancellationTokenSource(timeoutMs);
            var frame = await FrameCodec.ReadFrameAsync(stream, BridgeProtocol.MaxFrameBytes, cts.Token).ConfigureAwait(false);
            if (frame is null)
            {
                throw new EndOfStreamException("No handshake response received.");
            }

            using var document = JsonDocument.Parse(frame);
            return document.RootElement.Clone();
        }
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}

/// <summary>Assertions and polling helpers shared by test suites.</summary>
public static class TestHelpers
{
    public static void Ok(ResultMessage result, string context)
    {
        SuiteRunner.Assert(result.IsOk, $"{context} failed: {Describe(result)}");
    }

    public static void Error(ResultMessage result, ErrorCode expected, string context)
    {
        SuiteRunner.Assert(!result.IsOk && result.Error is not null, $"{context}: expected error {expected}, got {Describe(result)}");
        SuiteRunner.Equal(expected, result.Error!.Code, $"{context} error code");
    }

    public static string Describe(ResultMessage result)
    {
        return result.IsOk
            ? $"ok({result.TaskId})"
            : $"{ErrorCatalog.WireValue(result.Error?.Code ?? ErrorCode.InternalError)}: {result.Error?.Message}";
    }

    public static JsonElement Data(ResultMessage result, string context)
    {
        Ok(result, context);
        SuiteRunner.Assert(result.Data is not null, $"{context}: result has no data.");
        return result.Data!.Value;
    }

    public static string Text(JsonElement data, string property = "text")
    {
        return data.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    public static async Task EventuallyAsync(Func<Task<bool>> predicate, string what, int timeoutMs = 5_000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (await predicate().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException($"Condition not met within {timeoutMs} ms: {what}");
    }
}
