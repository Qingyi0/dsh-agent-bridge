using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.AdapterHost;

internal static class Program
{
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private static Stream _stdout = null!;
    private static IAdapter _adapter = null!;
    private static AdapterManifest _manifest = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Invocations = new(StringComparer.Ordinal);

    public static async Task<int> Main(string[] args)
    {
        string? adapterPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--adapter", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                adapterPath = args[++i];
            }
        }

        if (string.IsNullOrWhiteSpace(adapterPath))
        {
            Console.Error.WriteLine("usage: DeepSeekHarness.Bridge.AdapterHost --adapter <adapter-dll>");
            return 2;
        }

        var fullPath = Path.GetFullPath(adapterPath);
        if (!File.Exists(fullPath))
        {
            Console.Error.WriteLine($"adapter DLL not found: {fullPath}");
            return 2;
        }

        try
        {
            var adapterDirectory = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
            AssemblyLoadContext.Default.Resolving += (_, name) =>
            {
                var candidate = Path.Combine(adapterDirectory, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
                }

                candidate = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
                return File.Exists(candidate) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate) : null;
            };

            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
            var adapterType = FindAdapterType(assembly);
            _adapter = (IAdapter)(Activator.CreateInstance(adapterType)
                ?? throw new InvalidOperationException($"Could not construct adapter type {adapterType.FullName}."));
            await _adapter.StartAsync(CancellationToken.None).ConfigureAwait(false);
            _manifest = _adapter.Manifest;
            if (string.IsNullOrWhiteSpace(_manifest.Id))
            {
                throw new InvalidOperationException("Adapter manifest id is required.");
            }

            if (string.IsNullOrWhiteSpace(_manifest.Name))
            {
                _manifest.Name = _manifest.Id;
            }

            _manifest.Kind = string.IsNullOrWhiteSpace(_manifest.Kind) ? "external" : _manifest.Kind;
            _manifest.Capabilities ??= [];

            var stdin = Console.OpenStandardInput();
            _stdout = Console.OpenStandardOutput();
            await WriteAsync(new HostHelloMessage { Manifest = _manifest }).ConfigureAwait(false);
            Console.Error.WriteLine($"DeepSeekHarness.Bridge.AdapterHost ready: {_manifest.Id}");

            while (true)
            {
                var line = await LineJson.ReadAsync(stdin, BridgeProtocol.MaxFrameBytes, CancellationToken.None).ConfigureAwait(false);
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
                    Console.Error.WriteLine($"malformed host request ignored: {error.Message}");
                    continue;
                }

                if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                switch (typeElement.GetString())
                {
                    case HostMessageTypes.Invoke:
                    {
                        var message = root.Deserialize<HostInvokeMessage>(BridgeJson.Options);
                        if (message is not null)
                        {
                            _ = Task.Run(() => HandleInvokeAsync(message));
                        }

                        break;
                    }

                    case HostMessageTypes.Cancel:
                    {
                        var message = root.Deserialize<HostCancelMessage>(BridgeJson.Options);
                        if (message is not null && Invocations.TryGetValue(message.RequestId, out var cts))
                        {
                            try
                            {
                                cts.Cancel();
                            }
                            catch (ObjectDisposedException)
                            {
                                // Already completed.
                            }
                        }

                        break;
                    }

                    case HostMessageTypes.Ping:
                    {
                        var message = root.Deserialize<HostPingMessage>(BridgeJson.Options);
                        if (message is not null)
                        {
                            await WriteAsync(new HostPongMessage { RequestId = message.RequestId }).ConfigureAwait(false);
                        }

                        break;
                    }

                    case HostMessageTypes.Shutdown:
                    {
                        await ShutdownAsync().ConfigureAwait(false);
                        return 0;
                    }
                }
            }

            await ShutdownAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"AdapterHost failed: {error}");
            return 1;
        }
    }

    private static Type FindAdapterType(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            types = error.Types.Where(type => type is not null).Cast<Type>().ToArray();
        }

        var candidates = types
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IAdapter).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null)
            .ToArray();
        if (candidates.Length == 0)
        {
            throw new InvalidOperationException("No public IAdapter implementation with a parameterless constructor was found in the adapter DLL.");
        }

        return candidates[0];
    }

    private static async Task HandleInvokeAsync(HostInvokeMessage message)
    {
        using var cts = new CancellationTokenSource();
        Invocations[message.RequestId] = cts;
        AdapterInvokeResult result;
        try
        {
            var parameters = message.Params.ValueKind == JsonValueKind.Object ? message.Params.Clone() : BridgeJson.EmptyObject();
            var invocation = AdapterInvocation.Create(
                message.TaskId,
                _manifest.Id,
                message.Capability,
                parameters,
                message.SessionId,
                message.WindowId,
                message.IdempotencyKey,
                async evt =>
                {
                    if (string.IsNullOrEmpty(evt.AdapterId))
                    {
                        evt.AdapterId = _manifest.Id;
                    }

                    await WriteAsync(new HostEventMessage { Event = evt }).ConfigureAwait(false);
                });

            result = await _adapter.InvokeAsync(invocation, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = AdapterInvokeResult.Fail(BridgeError.Create(ErrorCode.Cancelled, "Adapter invocation was cancelled."));
        }
        catch (Exception error)
        {
            result = AdapterInvokeResult.Fail(BridgeError.Create(ErrorCode.AdapterError, $"Adapter threw {error.GetType().Name}: {error.Message}"));
        }
        finally
        {
            Invocations.TryRemove(message.RequestId, out _);
        }

        try
        {
            await WriteAsync(new HostResultMessage
            {
                RequestId = message.RequestId,
                Status = result.IsSuccess ? "ok" : "error",
                Data = result.Data,
                Error = result.Error,
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"failed to write result: {error.Message}");
        }
    }

    private static async Task ShutdownAsync()
    {
        foreach (var pair in Invocations)
        {
            if (Invocations.TryRemove(pair.Key, out var cts))
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already completed.
                }
            }
        }

        try
        {
            await _adapter.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"adapter stop failed: {error.Message}");
        }
    }

    private static async Task WriteAsync(object message)
    {
        await WriteLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await LineJson.WriteAsync(_stdout, message, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            WriteLock.Release();
        }
    }
}
