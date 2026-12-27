using System.Collections.Concurrent;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Core;

/// <summary>Registered adapter plus live health state.</summary>
public sealed class AdapterRegistryEntry
{
    public required IAdapter Adapter { get; init; }
    public required AdapterManifest Manifest { get; init; }
    public required string RegistrationId { get; init; }
    public volatile bool Healthy = true;
    public volatile string? LastError;
}

/// <summary>Owns adapter registration, capability lookup, health tracking and shutdown.</summary>
public sealed class AdapterRegistry
{
    private readonly ConcurrentDictionary<string, AdapterRegistryEntry> _adapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly EventBus _eventBus;
    private readonly BridgeLogger _logger;

    public AdapterRegistry(EventBus eventBus, BridgeLogger logger)
    {
        _eventBus = eventBus;
        _logger = logger;
    }

    /// <summary>Starts and registers an adapter. Duplicate manifest ids are rejected.</summary>
    public async Task<AdapterRegistryEntry> RegisterAsync(IAdapter adapter, string registrationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        await adapter.StartAsync(cancellationToken).ConfigureAwait(false);
        var manifest = adapter.Manifest;
        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            throw new InvalidOperationException("Adapter manifest id is required.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            manifest.Name = manifest.Id;
        }

        if (manifest.Capabilities is null)
        {
            manifest.Capabilities = [];
        }

        var entry = new AdapterRegistryEntry
        {
            Adapter = adapter,
            Manifest = manifest,
            RegistrationId = registrationId,
            Healthy = true,
        };

        if (!_adapters.TryAdd(manifest.Id, entry))
        {
            try
            {
                await adapter.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _logger.Warn($"failed to stop duplicate adapter {manifest.Id}: {error.Message}");
            }

            throw new InvalidOperationException($"Adapter id is already registered: {manifest.Id}");
        }

        if (adapter is ExternalAdapterProcess external)
        {
            external.HealthChanged += (healthy, reason) => OnHealthChanged(entry, healthy, reason);
            entry.Healthy = external.IsHealthy;
            entry.LastError = external.LastError;
        }

        _logger.Info($"adapter registered: {manifest.Id} ({manifest.Kind}, {manifest.Capabilities.Count} capabilities)");
        return entry;
    }

    /// <summary>Registers an adapter that failed to start so it stays visible and unhealthy.</summary>
    public void RegisterUnhealthy(string registrationId, string adapterId, string reason)
    {
        var manifest = new AdapterManifest
        {
            Id = adapterId,
            Name = adapterId,
            Version = "0.0.0",
            Kind = "external",
            Capabilities = [],
        };
        var entry = new AdapterRegistryEntry
        {
            Adapter = new UnavailableAdapter(manifest, reason),
            Manifest = manifest,
            RegistrationId = registrationId,
            Healthy = false,
            LastError = reason,
        };
        _adapters[adapterId] = entry;
    }

    /// <summary>Finds an adapter by id.</summary>
    public bool TryGetAdapter(string adapterId, out AdapterRegistryEntry entry) => _adapters.TryGetValue(adapterId, out entry!);

    /// <summary>Finds a capability on an adapter (case-insensitive name lookup).</summary>
    public static bool TryGetCapability(AdapterRegistryEntry entry, string capability, out CapabilityDescriptor descriptor)
    {
        var found = entry.Manifest.Capabilities.FirstOrDefault(
            candidate => string.Equals(candidate.Name, capability, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            descriptor = null!;
            return false;
        }

        descriptor = found;
        return true;
    }

    /// <summary>Snapshot of all registered adapters.</summary>
    public IReadOnlyList<AdapterRegistryEntry> Snapshot() => _adapters.Values.OrderBy(e => e.Manifest.Id, StringComparer.Ordinal).ToList();

    /// <summary>Builds the data payload for the "list" request.</summary>
    public JsonElement ListData()
    {
        var adapters = Snapshot().Select(entry => new
        {
            id = entry.Manifest.Id,
            name = entry.Manifest.Name,
            version = entry.Manifest.Version,
            kind = entry.Manifest.Kind,
            registration_id = entry.RegistrationId,
            healthy = entry.Healthy,
            last_error = entry.LastError,
            capabilities = entry.Manifest.Capabilities.Select(capability => new
            {
                name = capability.Name,
                risk = capability.Risk,
                description = capability.Description,
                params_schema = capability.ParamsSchema,
            }).ToArray(),
        }).ToArray();

        return BridgeJson.ToElement(new { adapters });
    }

    /// <summary>Stops and clears all adapters.</summary>
    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in Snapshot())
        {
            try
            {
                await entry.Adapter.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _logger.Warn($"failed to stop adapter {entry.Manifest.Id}: {error.Message}");
            }
        }

        _adapters.Clear();
    }

    private void OnHealthChanged(AdapterRegistryEntry entry, bool healthy, string? reason)
    {
        var wasHealthy = entry.Healthy;
        entry.Healthy = healthy;
        entry.LastError = reason;
        if (wasHealthy == healthy)
        {
            return;
        }

        var eventType = healthy ? EventType.AdapterRecovered : EventType.AdapterUnhealthy;
        _logger.Warn($"adapter {entry.Manifest.Id} is now {(healthy ? "healthy" : "unhealthy")}: {reason ?? "no reason"}");
        _ = _eventBus.PublishAsync(new BridgeEvent
        {
            EventType = eventType,
            AdapterId = entry.Manifest.Id,
            Payload = BridgeJson.ToElement(new
            {
                registration_id = entry.RegistrationId,
                adapter_id = entry.Manifest.Id,
                reason = reason ?? string.Empty,
            }),
        });
    }

    private sealed class UnavailableAdapter : IAdapter
    {
        public UnavailableAdapter(AdapterManifest manifest, string reason)
        {
            Manifest = manifest;
            Reason = reason;
        }

        public AdapterManifest Manifest { get; }

        public string Reason { get; }

        public Task<AdapterInvokeResult> InvokeAsync(AdapterInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterInvokeResult.Fail(BridgeError.Create(ErrorCode.AdapterError, Reason)));
    }
}
