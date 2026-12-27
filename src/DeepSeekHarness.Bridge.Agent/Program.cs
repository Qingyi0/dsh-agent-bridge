using System.Runtime.InteropServices;
using DeepSeekHarness.Bridge.Agent;
using DeepSeekHarness.Bridge.Core;

namespace DeepSeekHarness.Bridge.Agent;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? configPath = null;
        string? outputPath = null;
        string? mode = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config":
                    if (++i >= args.Length)
                    {
                        Console.Error.WriteLine("--config requires a path.");
                        return 2;
                    }

                    configPath = args[i];
                    break;
                case "--output":
                    if (++i >= args.Length)
                    {
                        Console.Error.WriteLine("--output requires a path.");
                        return 2;
                    }

                    outputPath = args[i];
                    break;
                case "--selftest":
                case "--verify":
                case "--stress":
                    if (mode is not null)
                    {
                        Console.Error.WriteLine("Specify only one of --selftest, --verify or --stress.");
                        return 2;
                    }

                    mode = args[i][2..];
                    break;
                case "--help":
                case "-h":
                    PrintUsage();
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        if (mode is not null)
        {
            return mode switch
            {
                "selftest" => await SelfTestRunner.RunAsync(outputPath).ConfigureAwait(false),
                "verify" => await VerifyRunner.RunAsync(outputPath).ConfigureAwait(false),
                "stress" => await StressRunner.RunAsync(outputPath).ConfigureAwait(false),
                _ => 2,
            };
        }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        PosixSignalRegistration? sigterm = null;
        if (!OperatingSystem.IsWindows())
        {
            sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                shutdown.Cancel();
            });
        }

        try
        {
            return await BridgeHost.RunAsync(configPath ?? Path.Combine("config", "bridge.json"), shutdown.Token).ConfigureAwait(false);
        }
        finally
        {
            sigterm?.Dispose();
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            DeepSeekHarness.Bridge.Agent

            Usage:
              DeepSeekHarness.Bridge.Agent [--config <path>]
              DeepSeekHarness.Bridge.Agent --selftest [--output <log>]
              DeepSeekHarness.Bridge.Agent --verify   [--output <log>]
              DeepSeekHarness.Bridge.Agent --stress   [--output <log>]

            Defaults:
              --config config/bridge.json
              selftest.log / verify.log / stress.log are written only when --output is given.
            """);
    }
}
