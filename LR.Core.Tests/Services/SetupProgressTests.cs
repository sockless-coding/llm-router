using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class SetupProgressTests
{
    private static readonly SetupFacts Nothing = new(false, false, false, false, false, false, false);

    [Fact]
    public void FreshInstall_StartsAtEngine()
    {
        var p = SetupProgress.Evaluate(Nothing);

        Assert.Equal(SetupStepKey.Engine, p.Next);
        Assert.Equal(0, p.RequiredDone);
        Assert.Equal(6, p.RequiredTotal);
        Assert.False(p.IsComplete);
    }

    [Fact]
    public void ServerWithManualInstallFolder_CountsEngineAsDone()
    {
        var p = SetupProgress.Evaluate(Nothing with { HasServer = true });

        Assert.True(p.IsDone(SetupStepKey.Engine));
        Assert.True(p.IsDone(SetupStepKey.Server));
        Assert.Equal(SetupStepKey.Model, p.Next);
    }

    [Fact]
    public void PresetWithRawModelPath_CountsModelAndServerAsDone()
    {
        var p = SetupProgress.Evaluate(Nothing with { HasPreset = true });

        Assert.True(p.IsDone(SetupStepKey.Model));
        Assert.True(p.IsDone(SetupStepKey.Server));
        Assert.True(p.IsDone(SetupStepKey.Engine));
        Assert.Equal(SetupStepKey.Running, p.Next);
    }

    [Fact]
    public void OptionalApiKeyStep_DoesNotBlockCompletion()
    {
        var p = SetupProgress.Evaluate(new SetupFacts(true, true, true, true, true, true, ApiKeysEnforced: false));

        Assert.True(p.IsComplete);
        Assert.Null(p.Next);
        Assert.False(p.IsDone(SetupStepKey.ApiKey));
    }

    [Fact]
    public async Task Service_ReadsFactsFromDatabase()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<LRDbContext>().UseSqlite(connection).Options;
        using var db = new LRDbContext(options);
        db.Database.EnsureCreated();

        var settings = new StaticMonitor(new GatewaySettings());
        var service = new SetupProgressService(db, settings);

        Assert.Equal(SetupStepKey.Engine, (await service.GetAsync()).Next);

        db.EngineBuilds.Add(new EngineBuild { Name = "b1", InstallPath = "C:/e/b1", Status = EngineBuildStatus.Error });
        await db.SaveChangesAsync();
        Assert.Equal(SetupStepKey.Engine, (await service.GetAsync()).Next);

        db.EngineBuilds.Add(new EngineBuild { Name = "b2", InstallPath = "C:/e/b2", Status = EngineBuildStatus.Ready });
        db.ServerInstances.Add(new ServerInstance { Name = "s1", Status = ServerStatus.Running });
        await db.SaveChangesAsync();

        var p = await service.GetAsync();
        Assert.True(p.IsDone(SetupStepKey.Running));
        Assert.Equal(SetupStepKey.Model, p.Next);
    }

    private sealed class StaticMonitor(GatewaySettings value) : IOptionsMonitor<GatewaySettings>
    {
        public GatewaySettings CurrentValue => value;
        public GatewaySettings Get(string? name) => value;
        public IDisposable? OnChange(Action<GatewaySettings, string?> listener) => null;
    }
}
