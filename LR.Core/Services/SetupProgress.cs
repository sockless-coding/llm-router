using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using LR.Core.Data;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// The steps from a fresh install to a router that answers requests, in the order they have to
/// happen: a server needs an engine install, a preset belongs to a server and points at a model,
/// and a server only runs once it has a preset.
/// </summary>
public enum SetupStepKey
{
    Engine,
    Model,
    Server,
    Preset,
    Running,
    FirstRequest,

    /// <summary>Optional: turn on API-key auth before exposing the routing port.</summary>
    ApiKey,
}

/// <summary>What exists in the database, as far as the setup steps care.</summary>
public sealed record SetupFacts(
    bool HasReadyEngine,
    bool HasModel,
    bool HasServer,
    bool HasPreset,
    bool HasRunningServer,
    bool HasTraffic,
    bool ApiKeysEnforced);

public sealed record SetupStepState(SetupStepKey Key, bool Done, bool Optional);

public sealed record SetupProgress(IReadOnlyList<SetupStepState> Steps)
{
    public int RequiredTotal => Steps.Count(s => !s.Optional);
    public int RequiredDone => Steps.Count(s => !s.Optional && s.Done);
    public bool IsComplete => RequiredDone == RequiredTotal;

    /// <summary>The first required step not done yet, or null when setup is complete.</summary>
    public SetupStepKey? Next => Steps.FirstOrDefault(s => !s.Optional && !s.Done)?.Key;

    public bool IsDone(SetupStepKey key) => Steps.Any(s => s.Key == key && s.Done);

    public static SetupProgress Evaluate(SetupFacts f)
    {
        // A later step implies the earlier ones it depends on: a server can be pointed at an
        // install folder by hand (no managed engine build), and a preset can use a raw model
        // path (no library entry), so the earlier fact alone would under-report progress.
        var running = f.HasRunningServer;
        var preset = f.HasPreset;
        var server = f.HasServer || preset || running;
        var model = f.HasModel || preset;
        var engine = f.HasReadyEngine || server;

        return new SetupProgress(
        [
            new(SetupStepKey.Engine, engine, false),
            new(SetupStepKey.Model, model, false),
            new(SetupStepKey.Server, server, false),
            new(SetupStepKey.Preset, preset, false),
            new(SetupStepKey.Running, running, false),
            new(SetupStepKey.FirstRequest, f.HasTraffic, false),
            new(SetupStepKey.ApiKey, f.ApiKeysEnforced, true),
        ]);
    }
}

/// <summary>Reads <see cref="SetupFacts"/> from the database and evaluates them.</summary>
public class SetupProgressService
{
    private readonly LRDbContext _db;
    private readonly IOptionsMonitor<GatewaySettings> _settings;

    public SetupProgressService(LRDbContext db, IOptionsMonitor<GatewaySettings> settings)
    {
        _db = db;
        _settings = settings;
    }

    public async Task<SetupProgress> GetAsync(CancellationToken ct = default)
    {
        var facts = new SetupFacts(
            HasReadyEngine: await _db.EngineBuilds.AnyAsync(b => b.Status == EngineBuildStatus.Ready, ct),
            HasModel: await _db.LocalModels.AnyAsync(ct) || await _db.VllmModels.AnyAsync(ct),
            HasServer: await _db.ServerInstances.AnyAsync(ct),
            HasPreset: await _db.ModelPresets.AnyAsync(ct),
            HasRunningServer: await _db.ServerInstances.AnyAsync(s => s.Status == ServerStatus.Running, ct),
            HasTraffic: await _db.ApiRequestLogs.AnyAsync(ct)
                || await _db.PlaygroundRuns.AnyAsync(ct)
                || await _db.ApiKeyUsageHourly.AnyAsync(ct),
            ApiKeysEnforced: _settings.CurrentValue.RequireApiKey && await _db.ApiKeys.AnyAsync(ct));

        return SetupProgress.Evaluate(facts);
    }
}
