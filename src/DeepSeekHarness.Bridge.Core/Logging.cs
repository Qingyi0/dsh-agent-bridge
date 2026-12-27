using System.Globalization;
using System.Text;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Minimal structured console logger; secrets must never be passed to it.</summary>
public sealed class BridgeLogger
{
    private readonly TextWriter _output;

    /// <summary>Creates a logger. Tests pass <see cref="TextWriter.Null"/> to stay quiet.</summary>
    public BridgeLogger(bool verbose = false, TextWriter? output = null)
    {
        Verbose = verbose;
        _output = output ?? Console.Error;
    }

    private bool Verbose { get; }

    /// <summary>Writes an informational message.</summary>
    public void Info(string message) => Write("INFO", message);

    /// <summary>Writes a warning.</summary>
    public void Warn(string message) => Write("WARN", message);

    /// <summary>Writes an error.</summary>
    public void Error(string message) => Write("ERROR", message);

    /// <summary>Writes a debug message when verbose logging is enabled.</summary>
    public void Debug(string message)
    {
        if (Verbose)
        {
            Write("DEBUG", message);
        }
    }

    private void Write(string level, string message)
    {
        _output.WriteLine(
            $"[{DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)}] [{level}] {message}");
    }
}

/// <summary>One snake_case audit record appended as JSONL.</summary>
public sealed class AuditRecord
{
    public long Timestamp { get; set; }
    public string Event { get; set; } = "invoke";
    public string? SessionId { get; set; }
    public string? TaskId { get; set; }
    public string? AdapterId { get; set; }
    public string? Capability { get; set; }
    public string? IdempotencyKey { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Code { get; set; }
    public long? DurationMs { get; set; }
}

/// <summary>Append-only JSONL audit log under the state directory.</summary>
public sealed class AuditLogger : IDisposable
{
    private readonly object _sync = new();
    private readonly StreamWriter? _writer;

    /// <summary>Creates the audit log file (owner-only permissions on Unix).</summary>
    public AuditLogger(string stateDirectory, BridgeLogger logger)
    {
        try
        {
            BridgePaths.EnsureDirectory(stateDirectory);
            Path = System.IO.Path.Combine(stateDirectory, "audit.jsonl");
            var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
            BridgePaths.RestrictFile(Path);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.Warn($"audit log disabled: {error.Message}");
            _writer = null;
        }
    }

    /// <summary>Absolute audit log path when available.</summary>
    public string? Path { get; }

    /// <summary>Appends one audit record.</summary>
    public void Append(AuditRecord record)
    {
        if (_writer is null)
        {
            return;
        }

        record.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var line = JsonSerializer.Serialize(record, BridgeJson.Options);
        lock (_sync)
        {
            try
            {
                _writer.WriteLine(line);
            }
            catch (IOException)
            {
                // Audit logging is best effort and must not break invocations.
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _writer?.Dispose();
        }
    }
}
