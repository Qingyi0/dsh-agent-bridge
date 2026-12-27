namespace DeepSeekHarness.Bridge.Core;

/// <summary>Per-scope execution locks with reference-counted reclamation (no lock leak).</summary>
public sealed class SessionManager
{
    private readonly object _sync = new();
    private readonly Dictionary<string, LockEntry> _locks = new(StringComparer.Ordinal);

    /// <summary>Number of live execution lock entries (diagnostic; returns to zero after all calls finish).</summary>
    public int ExecutionLockCount
    {
        get
        {
            lock (_sync)
            {
                return _locks.Count;
            }
        }
    }

    /// <summary>Acquires the serial execution lock for a window key. Dispose the handle to release.</summary>
    public async Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        LockEntry entry;
        lock (_sync)
        {
            if (!_locks.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                _locks[key] = entry;
            }

            entry.RefCount++;
        }

        var acquired = false;
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            return new Releaser(this, key, entry);
        }
        catch
        {
            if (acquired)
            {
                entry.Gate.Release();
            }

            ReleaseReference(key, entry);
            throw;
        }
    }

    private void ReleaseReference(string key, LockEntry entry)
    {
        lock (_sync)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 && _locks.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                _locks.Remove(key);
            }
        }
    }

    private sealed class LockEntry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int RefCount;
    }

    private sealed class Releaser(SessionManager manager, string key, LockEntry entry) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                entry.Gate.Release();
                manager.ReleaseReference(key, entry);
            }

            return ValueTask.CompletedTask;
        }
    }
}
