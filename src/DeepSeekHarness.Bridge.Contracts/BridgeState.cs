using System.Text;

namespace DeepSeekHarness.Bridge.Contracts;

/// <summary>Runtime state file written by BridgeAgent and read by clients.</summary>
public sealed class BridgeStateFile
{
    /// <summary>Bridge instance id.</summary>
    public string? BridgeId { get; set; }

    /// <summary>Named pipe name clients connect to.</summary>
    public string PipeName { get; set; } = string.Empty;

    /// <summary>Shared secret used in the hello handshake.</summary>
    public string AuthToken { get; set; } = string.Empty;

    /// <summary>Process id of the running bridge.</summary>
    public int Pid { get; set; }

    /// <summary>Bridge version.</summary>
    public string? Version { get; set; }

    /// <summary>Unix epoch milliseconds when the bridge started.</summary>
    public long? StartedAt { get; set; }
}

/// <summary>Cross-platform locations and secure I/O for the bridge state file.</summary>
public static class BridgePaths
{
    /// <summary>State file name inside the state directory.</summary>
    public const string StateFileName = "bridge.json";

    /// <summary>Resolves the default per-user state directory.</summary>
    public static string ResolveStateDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "DeepSeekHarnessBridge");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
        {
            return Path.Combine(xdg, "DeepSeekHarnessBridge");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".local", "share", "DeepSeekHarnessBridge");
    }

    /// <summary>Returns the state file path for a state directory.</summary>
    public static string GetStateFilePath(string stateDirectory) => Path.Combine(stateDirectory, StateFileName);

    /// <summary>Reads the current state file, or null when absent or unreadable.</summary>
    public static BridgeStateFile? ReadState(string stateDirectory)
    {
        var path = GetStateFilePath(stateDirectory);
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return BridgeJson.Deserialize<BridgeStateFile>(text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the state file atomically with owner-only permissions where supported.</summary>
    public static void WriteState(string stateDirectory, BridgeStateFile state)
    {
        EnsureDirectory(stateDirectory);
        var path = GetStateFilePath(stateDirectory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = BridgeJson.SerializeToUtf8Bytes(state);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.WriteByte((byte)'\n');
                stream.Flush(true);
            }

            RestrictFile(temp);
            File.Move(temp, path, overwrite: true);
            RestrictFile(path);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>Deletes the state file when it belongs to the given process.</summary>
    public static void DeleteState(string stateDirectory, int? onlyIfPid = null)
    {
        var path = GetStateFilePath(stateDirectory);
        if (onlyIfPid is not null)
        {
            var current = ReadState(stateDirectory);
            if (current is not null && current.Pid != onlyIfPid)
            {
                return;
            }
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup during shutdown.
        }
    }

    /// <summary>Creates a directory with owner-only permissions on Unix.</summary>
    public static void EnsureDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (IOException)
            {
                // Permission bits are best-effort on filesystems that do not support them.
            }
        }
    }

    /// <summary>Restricts a file to the current user on Unix.</summary>
    public static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best-effort hardening.
        }
    }
}
