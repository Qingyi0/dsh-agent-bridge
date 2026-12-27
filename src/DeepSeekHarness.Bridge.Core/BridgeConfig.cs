using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Policy section of the bridge configuration.</summary>
public sealed class PolicyConfig
{
    /// <summary>Risk levels approved without human confirmation.</summary>
    public List<string> AutoApproveRisks { get; set; } = ["low", "medium"];

    /// <summary>Capability names always denied.</summary>
    public List<string> DeniedCapabilities { get; set; } = [];

    /// <summary>How long to wait for a confirmation, in milliseconds.</summary>
    public int ConfirmationTimeoutMs { get; set; } = 120_000;
}

/// <summary>One external adapter process registration.</summary>
public sealed class ExternalAdapterConfig
{
    /// <summary>Process registration id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Path to AdapterHost.dll (or AdapterHost.exe). Relative paths resolve against the config file directory.</summary>
    public string HostPath { get; set; } = string.Empty;

    /// <summary>Path to the adapter DLL. Relative paths resolve against the config file directory.</summary>
    public string AdapterPath { get; set; } = string.Empty;

    /// <summary>Whether this registration is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Restart AdapterHost after a crash.</summary>
    public bool RestartOnCrash { get; set; } = true;

    /// <summary>Maximum restart attempts after a crash.</summary>
    public int MaxRestarts { get; set; } = 3;
}

/// <summary>BridgeAgent configuration stored in config/bridge.json.</summary>
public sealed class BridgeConfig
{
    public string BridgeId { get; set; } = "deepseek-harness-bridge";
    public string PipeName { get; set; } = string.Empty;
    public string AuthToken { get; set; } = string.Empty;
    public string StateDirectory { get; set; } = string.Empty;
    public int MaxClients { get; set; } = 16;
    public int MaxMessageBytes { get; set; } = BridgeProtocol.MaxFrameBytes;
    public int DefaultTimeoutMs { get; set; } = BridgeProtocol.DefaultTimeoutMs;
    public bool EnableRemoteShutdown { get; set; }
    public PolicyConfig Policy { get; set; } = new();
    public List<ExternalAdapterConfig> ExternalAdapters { get; set; } = [];
}

/// <summary>Loaded configuration with resolved paths.</summary>
public sealed class LoadedBridgeConfig
{
    public required BridgeConfig Config { get; init; }
    public required string ConfigPath { get; init; }
    public required string ConfigDirectory { get; init; }
    public required string StateDirectory { get; init; }
    public required bool GeneratedSecrets { get; init; }
}

/// <summary>Loads, validates, fills and persists bridge configuration.</summary>
public static class BridgeConfigLoader
{
    private static readonly Regex PipeNamePattern = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Loads a config file (or defaults when missing), fills generated secrets and writes back changes.</summary>
    public static LoadedBridgeConfig LoadOrCreate(string configPath)
    {
        var fullPath = Path.GetFullPath(configPath);
        var directory = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
        BridgeConfig config;
        if (File.Exists(fullPath))
        {
            var text = File.ReadAllText(fullPath, Encoding.UTF8);
            config = string.IsNullOrWhiteSpace(text)
                ? new BridgeConfig()
                : JsonSerializer.Deserialize<BridgeConfig>(text, BridgeJson.Options) ?? new BridgeConfig();
        }
        else
        {
            config = new BridgeConfig();
        }

        var generated = false;
        if (string.IsNullOrWhiteSpace(config.BridgeId))
        {
            config.BridgeId = "deepseek-harness-bridge";
        }

        if (string.IsNullOrWhiteSpace(config.PipeName))
        {
            config.PipeName = BuildDefaultPipeName();
            generated = true;
        }
        else if (!PipeNamePattern.IsMatch(config.PipeName))
        {
            throw new InvalidOperationException("pipe_name may contain only letters, digits, '.', '_' and '-'.");
        }

        if (string.IsNullOrWhiteSpace(config.AuthToken))
        {
            config.AuthToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            generated = true;
        }

        config.Policy ??= new PolicyConfig();
        config.ExternalAdapters ??= [];
        Validate(config);

        if (generated || !File.Exists(fullPath))
        {
            Persist(fullPath, config);
        }

        var stateDirectory = BridgePaths.ResolveStateDirectory(config.StateDirectory);
        BridgePaths.EnsureDirectory(stateDirectory);

        return new LoadedBridgeConfig
        {
            Config = config,
            ConfigPath = fullPath,
            ConfigDirectory = directory,
            StateDirectory = stateDirectory,
            GeneratedSecrets = generated,
        };
    }

    /// <summary>Builds the default pipe name for the current user.</summary>
    public static string BuildDefaultPipeName()
    {
        var user = Sanitize(Environment.UserName);
        if (string.IsNullOrEmpty(user))
        {
            user = "user";
        }

        return $"{BridgeProtocol.DefaultPipePrefix}-{user}";
    }

    /// <summary>Resolves a path from the configuration relative to the config file directory.</summary>
    public static string ResolveConfigPath(string configDirectory, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(configDirectory, path));
    }

    /// <summary>Validates ranges and required values, throwing on invalid configuration.</summary>
    public static void Validate(BridgeConfig config)
    {
        if (config.MaxClients <= 0)
        {
            throw new InvalidOperationException("max_clients must be positive.");
        }

        if (config.MaxMessageBytes < 256 || config.MaxMessageBytes > BridgeProtocol.MaxFrameBytes)
        {
            throw new InvalidOperationException($"max_message_bytes must be between 256 and {BridgeProtocol.MaxFrameBytes}.");
        }

        if (config.DefaultTimeoutMs <= 0)
        {
            throw new InvalidOperationException("default_timeout_ms must be positive.");
        }

        if (config.Policy.ConfirmationTimeoutMs <= 0)
        {
            throw new InvalidOperationException("policy.confirmation_timeout_ms must be positive.");
        }

        if (config.Policy.AutoApproveRisks is null)
        {
            config.Policy.AutoApproveRisks = [];
        }

        if (config.Policy.DeniedCapabilities is null)
        {
            config.Policy.DeniedCapabilities = [];
        }

        foreach (var risk in config.Policy.AutoApproveRisks)
        {
            if (!Enum.TryParse<RiskLevel>(risk, ignoreCase: true, out _))
            {
                throw new InvalidOperationException($"Unknown risk level in policy.auto_approve_risks: {risk}");
            }
        }

        foreach (var adapter in config.ExternalAdapters)
        {
            if (string.IsNullOrWhiteSpace(adapter.Id))
            {
                throw new InvalidOperationException("external_adapters[].id is required.");
            }

            if (adapter.MaxRestarts < 0)
            {
                throw new InvalidOperationException("external_adapters[].max_restarts must not be negative.");
            }
        }
    }

    private static void Persist(string path, BridgeConfig config)
    {
        var directory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new JsonSerializerOptions(BridgeJson.Options) { WriteIndented = true };
        var text = JsonSerializer.Serialize(config, options) + "\n";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            BridgePaths.RestrictFile(temp);
            File.Move(temp, path, overwrite: true);
            BridgePaths.RestrictFile(path);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }
}
