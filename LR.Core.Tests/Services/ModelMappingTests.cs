using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

/// <summary>
/// Covers what clients see in model listings (<see cref="ExposedModels"/>) and the name rules
/// <see cref="ModelMappingManager"/> enforces so a mapping can always be reached.
/// </summary>
public class ModelMappingTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly LRDbContext _context;
    private readonly ModelMappingManager _manager;
    private readonly ServerInstance _server = new() { Name = "s1" };

    public ModelMappingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new LRDbContext(new DbContextOptionsBuilder<LRDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.ServerInstances.Add(_server);
        _context.SaveChanges();
        _manager = new ModelMappingManager(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private ModelPreset Preset(string name, bool hidden = false)
    {
        var p = new ModelPreset { Name = name, ServerInstanceId = _server.Id, ModelPath = $"/{name}.gguf", HideFromModelList = hidden };
        _context.ModelPresets.Add(p);
        _context.SaveChanges();
        return p;
    }

    [Fact]
    public void Exposed_ListsMappingsFirst_AndSkipsHiddenPresets()
    {
        var visible = new ModelPreset { Name = "visible" };
        var hidden = new ModelPreset { Name = "hidden", HideFromModelList = true };
        ModelMapping[] mappings = [new() { Name = "Default", PresetId = hidden.Id }];

        var exposed = ExposedModels.Build([visible, hidden], mappings);

        Assert.Equal(["Default", "visible"], exposed.Select(e => e.Name));
        Assert.Same(hidden, exposed[0].Preset);
        Assert.Null(exposed[1].Mapping);
    }

    [Fact]
    public void Exposed_DropsMappings_WhoseTargetIsNotListed()
    {
        // e.g. the target was filtered out by the caller's API key or the listing's modality
        var visible = new ModelPreset { Name = "visible" };
        ModelMapping[] mappings = [new() { Name = "Default", PresetId = Guid.NewGuid() }];

        Assert.Equal(["visible"], ExposedModels.Build([visible], mappings).Select(e => e.Name));
    }

    [Fact]
    public async Task Create_RejectsPresetNames_AndDuplicates_IgnoringCase()
    {
        var p = Preset("qwen3-27b");
        await _manager.CreateAsync("Default", p.Id, null);

        var presetClash = await Assert.ThrowsAsync<ArgumentException>(() => _manager.CreateAsync("QWEN3-27B", p.Id, null));
        Assert.Contains("preset", presetClash.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => _manager.CreateAsync("default", p.Id, null));
        await Assert.ThrowsAsync<ArgumentException>(() => _manager.CreateAsync("Default", Guid.NewGuid(), null));
    }

    [Fact]
    public async Task Update_Retargets_AndMayKeepItsOwnName()
    {
        var a = Preset("a");
        var b = Preset("b");
        var mapping = await _manager.CreateAsync("Default", a.Id, null);

        Assert.True(await _manager.UpdateAsync(mapping.Id, "Default", b.Id, "  newer  "));

        var saved = Assert.Single(await _manager.GetAllAsync());
        Assert.Equal(b.Id, saved.PresetId);
        Assert.Equal("newer", saved.Description);
    }
}
