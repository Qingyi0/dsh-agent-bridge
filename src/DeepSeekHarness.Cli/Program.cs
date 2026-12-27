using System.Globalization;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyOptions = new(BridgeJson.Options) { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args.Any(arg => arg is "--help" or "-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"argument error: {error.Message}");
            PrintUsage();
            return 2;
        }

        if (string.IsNullOrWhiteSpace(options.Command))
        {
            PrintUsage();
            return 2;
        }

        try
        {
            var (pipe, token) = ResolveConnection(options);
            await using var client = await BridgeClient.ConnectAsync(
                pipe,
                token,
                clientId: "deepseek-harness-cli",
                clientVersion: "1.0.0",
                connectTimeoutMs: 5_000).ConfigureAwait(false);

            switch (options.Command)
            {
                case "status":
                {
                    var result = await client.StatusAsync().ConfigureAwait(false);
                    return PrintResultData(result);
                }

                case "list":
                {
                    var result = await client.ListAsync().ConfigureAwait(false);
                    return PrintResultData(result);
                }

                case "ping":
                {
                    var pong = await client.PingAsync().ConfigureAwait(false);
                    Console.WriteLine(JsonSerializer.Serialize(pong, PrettyOptions));
                    return 0;
                }

                case "cancel":
                {
                    Require(options.TaskId, "--task-id");
                    var result = await client.CancelAsync(options.TaskId!).ConfigureAwait(false);
                    Console.WriteLine(JsonSerializer.Serialize(result, PrettyOptions));
                    return result.IsOk ? 0 : 1;
                }

                case "invoke":
                {
                    Require(options.Adapter, "--adapter");
                    Require(options.Capability, "--capability");
                    var parameters = ParseParams(options.Params);
                    var timeoutMs = options.TimeoutMs;
                    if (timeoutMs is <= 0)
                    {
                        throw new ArgumentException("--timeout must be a positive integer.");
                    }

                    var waitMs = (timeoutMs ?? BridgeProtocol.DefaultTimeoutMs) + 15_000;
                    using var cts = new CancellationTokenSource(waitMs);
                    var result = await client.InvokeAsync(
                        options.Adapter!,
                        options.Capability!,
                        parameters,
                        timeoutMs,
                        options.IdempotencyKey,
                        options.WindowId,
                        cts.Token).ConfigureAwait(false);
                    Console.WriteLine(JsonSerializer.Serialize(result, PrettyOptions));
                    return result.IsOk ? 0 : 1;
                }

                default:
                    Console.Error.WriteLine($"unknown command: {options.Command}");
                    PrintUsage();
                    return 2;
            }
        }
        catch (BridgeClientException error)
        {
            Console.Error.WriteLine(error.Error is null
                ? $"bridge error: {error.Message}"
                : $"bridge error: {ErrorCatalog.WireValue(error.Error.Code)}: {error.Error.Message}");
            return 1;
        }
        catch (Exception error) when (error is ArgumentException or IOException or TimeoutException or OperationCanceledException or JsonException)
        {
            Console.Error.WriteLine($"error: {error.Message}");
            return 1;
        }
    }

    private static (string Pipe, string Token) ResolveConnection(Options options)
    {
        if (!string.IsNullOrWhiteSpace(options.Pipe) && !string.IsNullOrWhiteSpace(options.Token))
        {
            return (options.Pipe, options.Token);
        }

        var stateDirectory = string.IsNullOrWhiteSpace(options.StateDirectory)
            ? BridgePaths.ResolveStateDirectory(null)
            : options.StateDirectory;
        var state = BridgePaths.ReadState(stateDirectory);
        if (state is null)
        {
            throw new ArgumentException(
                $"pipe/token were not provided and state file was not found: {BridgePaths.GetStateFilePath(stateDirectory)}");
        }

        var pipe = string.IsNullOrWhiteSpace(options.Pipe) ? state.PipeName : options.Pipe;
        var token = string.IsNullOrWhiteSpace(options.Token) ? state.AuthToken : options.Token;
        if (string.IsNullOrWhiteSpace(pipe) || string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("state file does not contain pipe_name/auth_token.");
        }

        return (pipe, token);
    }

    private static JsonElement ParseParams(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return BridgeJson.EmptyObject();
        }

        using var document = JsonDocument.Parse(raw);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("--params must be a JSON object.");
        }

        return document.RootElement.Clone();
    }

    private static int PrintResultData(ResultMessage result)
    {
        if (!result.IsOk)
        {
            Console.WriteLine(JsonSerializer.Serialize(result, PrettyOptions));
            return 1;
        }

        Console.WriteLine(result.Data is null ? "{}" : JsonSerializer.Serialize(result.Data.Value, PrettyOptions));
        return 0;
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{name} is required.");
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            DeepSeekHarness.Cli — reference client for DeepSeekHarness Bridge

            Usage:
              DeepSeekHarness.Cli [global options] <command> [command options]

            Global options (may appear anywhere):
              --pipe <name>          Named pipe name (defaults to state file)
              --token <token>        Auth token (defaults to state file)
              --state-dir <dir>      Override state directory
              -h, --help             Show help

            Commands:
              status                 Query bridge status
              list                   List adapters and capabilities
              ping                   Send ping
              cancel --task-id <id>  Cancel a running task
              invoke --adapter <id> --capability <name> [--params <json>]
                     [--timeout <ms>] [--idempotency-key <key>] [--window-id <id>]

            Examples:
              DeepSeekHarness.Cli status
              DeepSeekHarness.Cli --pipe <pipe_name> --token <auth_token> list
              DeepSeekHarness.Cli invoke --adapter echo --capability echo.echo --params '{"text":"hello"}'
            """);
    }

    private sealed class Options
    {
        public string? Command { get; private set; }
        public string? Pipe { get; private set; }
        public string? Token { get; private set; }
        public string? StateDirectory { get; private set; }
        public string? Adapter { get; private set; }
        public string? Capability { get; private set; }
        public string? Params { get; private set; }
        public int? TimeoutMs { get; private set; }
        public string? IdempotencyKey { get; private set; }
        public string? WindowId { get; private set; }
        public string? TaskId { get; private set; }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    if (options.Command is null)
                    {
                        options.Command = arg;
                        continue;
                    }

                    throw new ArgumentException($"unexpected positional argument: {arg}");
                }

                var value = i + 1 < args.Length ? args[++i] : throw new ArgumentException($"missing value for {arg}");
                switch (arg)
                {
                    case "--pipe":
                        options.Pipe = value;
                        break;
                    case "--token":
                        options.Token = value;
                        break;
                    case "--state-dir":
                        options.StateDirectory = value;
                        break;
                    case "--adapter":
                        options.Adapter = value;
                        break;
                    case "--capability":
                        options.Capability = value;
                        break;
                    case "--params":
                        options.Params = value;
                        break;
                    case "--timeout":
                        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout))
                        {
                            throw new ArgumentException("--timeout must be an integer.");
                        }

                        options.TimeoutMs = timeout;
                        break;
                    case "--idempotency-key":
                        options.IdempotencyKey = value;
                        break;
                    case "--window-id":
                        options.WindowId = value;
                        break;
                    case "--task-id":
                        options.TaskId = value;
                        break;
                    default:
                        throw new ArgumentException($"unknown option: {arg}");
                }
            }

            return options;
        }
    }
}
