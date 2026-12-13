using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Rule-based routing engine that evaluates incoming requests and selects the best server instance.
/// Rules are evaluated by priority (lowest number first). If no rule matches, falls back to round-robin.
/// Uses EF Core for rule persistence; runtime state (_roundRobinIndex) is kept in-memory.
/// </summary>
public class RoutingEngine : IRoutingEngine
{
    private readonly LRDbContext _context;
    private readonly IServerManager _serverManager;
    private readonly IServerConcurrencyLimiter _concurrencyLimiter;
    private readonly GatewaySettings _settings;
    private readonly IApiKeyRequestContext _apiKeyContext;
    private readonly IEngineCatalog? _engines;
    private int _roundRobinIndex;

    public RoutingEngine(
        LRDbContext context,
        IServerManager serverManager,
        IServerConcurrencyLimiter concurrencyLimiter,
        GatewaySettings settings,
        IApiKeyRequestContext apiKeyContext,
        IEngineCatalog? engines = null)
    {
        _context = context;
        _serverManager = serverManager;
        _concurrencyLimiter = concurrencyLimiter;
        _settings = settings;
        _apiKeyContext = apiKeyContext;
        _engines = engines;
    }

    public async Task<RouteDecision?> RouteAsync(RouteRequest request, CancellationToken cancellationToken = default)
    {
        // Resolve which preset (i.e. which model) this request actually wants, up front.
        // Every path below uses this so we always route to — and (re)start if necessary —
        // the one server instance that owns the requested model, instead of silently handing
        // the request to whatever instance happens to already be running a different model.
        var targetPreset = await ResolveTargetPresetAsync(request, cancellationToken);

        // A chat request naming an image model (or the reverse) can't be served by any server —
        // say so instead of starting the model just to have it reject the request.
        if (targetPreset is not null
            && await GetInstanceAsync(targetPreset.ServerInstanceId, cancellationToken) is { } owner
            && ModalityOf(owner) != request.Modality)
            throw new ModelModalityMismatchException(targetPreset.Name, ModalityOf(owner), request.Modality);

        // 1. Evaluate rules by priority from database (admin-defined overrides)
        var rules = await _context.RoutingRules.OrderBy(r => r.Priority).ToListAsync(cancellationToken);

        foreach (var rule in rules)
        {
            if (!Matches(rule, request))
                continue;

            var instance = await GetInstanceAsync(rule.TargetServerInstanceId, cancellationToken);
            if (instance is null || ModalityOf(instance) != request.Modality)
                continue;

            var ready = await EnsureInstanceServesPresetAsync(instance, targetPreset, cancellationToken);
            if (ready is not null)
            {
                var decision = TryReserve(ready, targetPreset);
                if (decision is not null)
                    return decision;
            }
        }

        // 2. Known model — route straight to (and start/restart as needed) the server instance
        // that owns the matching preset, whether it's idle, errored, or currently running a
        // different model.
        if (targetPreset is not null)
        {
            var instance = await GetInstanceAsync(targetPreset.ServerInstanceId, cancellationToken);
            if (instance is not null)
            {
                var ready = await EnsureInstanceServesPresetAsync(instance, targetPreset, cancellationToken);
                if (ready is not null)
                {
                    var decision = TryReserve(ready, targetPreset);
                    if (decision is not null)
                        return decision;
                }
            }

            // 2b. The preset's own server couldn't take it — try its fallback chain. Status is
            // read after the (re)start attempt above, so a start that just failed counts.
            bool primaryUnavailable = instance is null || instance.Status == ServerStatus.Error;
            var (fallbackDecision, waitForFallback) = await TryFallbackChainAsync(request, targetPreset, primaryUnavailable, cancellationToken);
            if (fallbackDecision is not null || waitForFallback)
                return fallbackDecision;
        }

        // 3. Fallback: round-robin among healthy running servers already serving the requested
        // model (or any healthy server if we couldn't resolve which model was requested).
        // IsBusy is [NotMapped] so meaningless across requests; queue handles concurrency.
        var allInstances = _serverManager.GetAllInstances();
        var healthyInstances = allInstances
            .Where(s => s.Status == ServerStatus.Running && s.IsHealthy && ModalityOf(s) == request.Modality)
            .Where(s => targetPreset is null || s.ActivePresetId == targetPreset.Id)
            .ToList();

        if (healthyInstances.Count > 0)
        {
            // Walk the healthy set in round-robin order and take the first instance that still
            // has a free parallel-request slot. If every one is at capacity, fall through and
            // let the caller queue.
            for (int i = 0; i < healthyInstances.Count; i++)
            {
                var instance = healthyInstances[(_roundRobinIndex + i) % healthyInstances.Count];
                var preset = targetPreset ?? await GetActivePresetAsync(instance, cancellationToken);
                var decision = TryReserve(instance, preset);
                if (decision is not null)
                {
                    _roundRobinIndex += i + 1;
                    return decision;
                }
            }
        }

        // 4. Still nothing, and we don't even know which model was requested — try starting
        // any idle server with a valid preset so *something* can serve the request. (When a
        // model WAS resolved, step 2 above already tried its designated instance — starting an
        // unrelated idle server here would just serve the wrong model.)
        if (targetPreset is null)
        {
            var idleInstances = allInstances
                .Where(s => (s.Status == ServerStatus.Idle || s.Status == ServerStatus.Error) && ModalityOf(s) == request.Modality)
                .ToList();

            foreach (var instance in idleInstances)
            {
                if (await _serverManager.TryAutoStartAsync(instance.Id, cancellationToken))
                {
                    var startedInstance = await GetInstanceAsync(instance.Id, cancellationToken);
                    if (startedInstance?.Status == ServerStatus.Running && startedInstance.IsHealthy)
                    {
                        var preset = await GetActivePresetAsync(startedInstance, cancellationToken);
                        var decision = TryReserve(startedInstance, preset);
                        if (decision is not null)
                            return decision;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Walks <paramref name="primary"/>'s fallback chain (cycle-guarded, skipping presets the
    /// caller's API key can't use and presets hosted on the primary's own server instance — that
    /// instance is already busy with or (re)starting the primary). A fallback that is already
    /// loaded and has a free slot is always taken (overflow). One that would need starting or a
    /// model swap is only used when the primary is unavailable: its start is kicked off and the
    /// request is retargeted at it so the queue waits for the fallback instead of the dead
    /// primary (<c>WaitForFallback</c>). On success, <see cref="RouteRequest.PresetId"/> is
    /// retargeted too, so stats and logs are attributed to the preset that actually served it.
    /// </summary>
    private async Task<(RouteDecision? Decision, bool WaitForFallback)> TryFallbackChainAsync(
        RouteRequest request, ModelPreset primary, bool primaryUnavailable, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid> { primary.Id };
        var nextId = primary.FallbackPresetId;

        while (nextId is Guid id && visited.Add(id))
        {
            var fallback = await _context.ModelPresets.FindAsync([id], cancellationToken);
            if (fallback is null)
                break;
            nextId = fallback.FallbackPresetId;

            if (fallback.ServerInstanceId == primary.ServerInstanceId || !_apiKeyContext.IsModelAllowed(fallback.Id))
                continue;

            var instance = await GetInstanceAsync(fallback.ServerInstanceId, cancellationToken);
            if (instance is null || ModalityOf(instance) != request.Modality)
                continue;

            if (instance.Status == ServerStatus.Running && instance.IsHealthy && instance.ActivePresetId == fallback.Id)
            {
                var decision = TryReserve(instance, fallback);
                if (decision is not null)
                {
                    request.PresetId = fallback.Id;
                    return (decision, false);
                }
                continue;
            }

            if (!primaryUnavailable || instance.Status == ServerStatus.Error)
                continue;

            var ready = await EnsureInstanceServesPresetAsync(instance, fallback, cancellationToken);
            request.PresetId = fallback.Id;
            return (ready is null ? null : TryReserve(ready, fallback), true);
        }

        return (null, false);
    }

    /// <summary>
    /// Resolves the ModelPreset a request targets, preferring an explicit PresetId and
    /// falling back to a model name lookup (preset name, mapping, alias). Returns null if the request
    /// doesn't map to any known preset.
    /// </summary>
    private async Task<ModelPreset?> ResolveTargetPresetAsync(RouteRequest request, CancellationToken cancellationToken)
    {
        if (request.PresetId.HasValue)
        {
            var preset = await _context.ModelPresets.FindAsync([request.PresetId.Value], cancellationToken);
            if (preset is not null)
                return preset;
        }

        if (!string.IsNullOrWhiteSpace(request.ModelName))
            return ModelAliasMatcher.Resolve(
                await _context.ModelPresets.ToListAsync(cancellationToken),
                await _context.ModelMappings.AsNoTracking().ToListAsync(cancellationToken),
                request.ModelName);

        return null;
    }

    /// <summary>
    /// Ensures the given instance is running the requested preset's model, (re)starting it if
    /// needed. Returns the instance immediately if it's already running the correct model and
    /// healthy. Otherwise kicks off a start/restart in the background (model loading can take a
    /// while) and returns null so the caller queues the request until the instance comes up.
    /// </summary>
    private async Task<ServerInstance?> EnsureInstanceServesPresetAsync(ServerInstance instance, ModelPreset? targetPreset, CancellationToken cancellationToken)
    {
        // No specific model resolved for this request — any running, healthy instance will do.
        if (targetPreset is null)
        {
            if (instance.Status == ServerStatus.Running && instance.IsHealthy)
                return instance;

            if (instance.Status == ServerStatus.Idle || instance.Status == ServerStatus.Error)
            {
                if (await _serverManager.TryAutoStartAsync(instance.Id, cancellationToken))
                {
                    var started = await GetInstanceAsync(instance.Id, cancellationToken);
                    if (started?.Status == ServerStatus.Running && started.IsHealthy)
                        return started;
                }
            }

            return null;
        }

        // Already running the requested model — use it directly.
        if (instance.Status == ServerStatus.Running && instance.IsHealthy && instance.ActivePresetId == targetPreset.Id)
            return instance;

        // Running, but a DIFFERENT model is loaded — stop it and restart with the correct preset.
        if (instance.Status == ServerStatus.Running && instance.ActivePresetId != targetPreset.Id)
        {
            await _serverManager.RestartWithPresetAsync(instance.Id, targetPreset.Id, cancellationToken);
            return null; // restart runs in the background — caller should queue/retry
        }

        // Idle/errored — activate the requested preset and start it.
        if (instance.Status == ServerStatus.Idle || instance.Status == ServerStatus.Error)
        {
            if (instance.ActivePresetId != targetPreset.Id)
            {
                instance.ActivePresetId = targetPreset.Id;
                await _context.SaveChangesAsync(cancellationToken);
            }

            await _serverManager.TryAutoStartAsync(instance.Id, cancellationToken);
        }

        // Starting/Stopping (already in flight, possibly from the branches above) — wait it out.
        return null;
    }

    public async Task AddRuleAsync(RoutingRule rule)
    {
        _context.RoutingRules.Add(rule);
        await _context.SaveChangesAsync();
    }

    public void AddRule(RoutingRule rule)
    {
        _context.RoutingRules.Add(rule);
        _context.SaveChanges();
    }

    public async Task<bool> RemoveRuleAsync(Guid ruleId)
    {
        var rule = await _context.RoutingRules.FindAsync(ruleId);
        if (rule is null) return false;

        _context.RoutingRules.Remove(rule);
        await _context.SaveChangesAsync();
        return true;
    }

    public bool RemoveRule(Guid ruleId)
    {
        var rule = _context.RoutingRules.Find(ruleId);
        if (rule is null) return false;

        _context.RoutingRules.Remove(rule);
        _context.SaveChanges();
        return true;
    }

    public async Task<IReadOnlyList<RoutingRule>> GetRulesAsync()
    {
        var rules = await _context.RoutingRules.OrderBy(r => r.Priority).ToListAsync();
        return rules.AsReadOnly();
    }

    public IReadOnlyList<RoutingRule> GetRules()
    {
        return _context.RoutingRules.OrderBy(r => r.Priority).ToList().AsReadOnly();
    }

    /// <summary>
    /// Reserves one parallel-request slot on <paramref name="instance"/>, returning a
    /// <see cref="RouteDecision"/> the caller disposes when the request finishes, or null if the
    /// instance is already at its capacity (caller should queue). Only instances whose provider
    /// reports slot capacity (<see cref="IServerCapacityProvider"/> — llama.cpp, Strata) are
    /// gated — other engines manage their own parallelism and always get a no-op lease.
    ///
    /// Capacity is taken from the live server (its reported <c>total_slots</c>) when
    /// known, else the preset's <see cref="ModelPreset.Parallel"/> when positive, else
    /// <see cref="GatewaySettings.DefaultParallelSlots"/>.
    /// </summary>
    private RouteDecision? TryReserve(ServerInstance instance, ModelPreset? preset)
    {
        var provider = _serverManager.GetProvider(instance.Id);
        if (provider is not IServerCapacityProvider)
            return new RouteDecision { Server = instance, Lease = ServerConcurrencyLimiter.NoopLease };

        // Context-aware queuing: hold the request (return null → caller queues) while the
        // server's KV cache is (almost) full and it already has work in flight.
        if (LlamaSlotCapacity.ShouldHoldForContext(provider, _settings, _concurrencyLimiter.InFlight(instance.Id)))
            return null;

        int capacity = LlamaSlotCapacity.Resolve(provider, preset, _settings.DefaultParallelSlots);

        var lease = _concurrencyLimiter.TryAcquire(instance.Id, capacity);
        return lease is null ? null : new RouteDecision { Server = instance, Lease = lease };
    }

    private async Task<ModelPreset?> GetActivePresetAsync(ServerInstance instance, CancellationToken cancellationToken)
    {
        if (!instance.ActivePresetId.HasValue)
            return null;

        return await _context.ModelPresets.FindAsync([instance.ActivePresetId.Value], cancellationToken);
    }

    private bool Matches(RoutingRule rule, RouteRequest request)
    {
        if (rule.ModelName is not null && !string.Equals(rule.ModelName, request.ModelName, StringComparison.OrdinalIgnoreCase))
            return false;

        if (rule.PresetId.HasValue && rule.PresetId.Value != request.PresetId)
            return false;

        if (rule.BackendType.HasValue && rule.BackendType.Value != request.PreferredBackend)
            return false;

        return true;
    }

    /// <summary>What <paramref name="instance"/>'s engine generates (everything is text when no catalog was given).</summary>
    private EngineModality ModalityOf(ServerInstance instance) =>
        _engines?.ModalityOf(instance.Engine) ?? EngineModality.Text;

    private Task<ServerInstance?> GetInstanceAsync(Guid instanceId, CancellationToken ct = default)
    {
        var health = _serverManager.GetHealthAsync(instanceId);
        return health;
    }
}
