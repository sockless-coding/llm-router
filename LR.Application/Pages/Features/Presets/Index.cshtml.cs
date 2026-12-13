using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LR.Application.Pages.Features.Presets;

public class PresetsListModel : PageModel
{
    private readonly LRDbContext _context;
    private readonly IPresetManager _presetManager;
    private readonly IModelMappingManager _mappings;
    private readonly IServerManager _serverManager;
    private readonly IModelLibrary _modelLibrary;

    public IReadOnlyList<ModelPreset> Presets { get; set; } = new List<ModelPreset>();
    /// <summary>Every preset, regardless of the server filter — the targets a mapping can pick.</summary>
    public IReadOnlyList<ModelPreset> AllPresets { get; set; } = new List<ModelPreset>();
    public IReadOnlyList<ModelMapping> Mappings { get; set; } = new List<ModelMapping>();
    public IReadOnlyList<ServerInstance> Servers { get; set; } = new List<ServerInstance>();
    public Dictionary<Guid, LocalModel> ModelsById { get; set; } = new();

    public PresetsListModel(LRDbContext context, IPresetManager presetManager, IModelMappingManager mappings, IServerManager serverManager, IModelLibrary modelLibrary)
    {
        _context = context;
        _presetManager = presetManager;
        _mappings = mappings;
        _serverManager = serverManager;
        _modelLibrary = modelLibrary;
    }

    public async Task OnGetAsync([FromQuery] Guid? serverId = null)
    {
        AllPresets = (await _context.ModelPresets.AsNoTracking().ToListAsync())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Presets = serverId.HasValue && serverId.Value != Guid.Empty
            ? await _presetManager.GetByServerInstanceIdAsync(serverId.Value)
            : AllPresets;

        Mappings = await _mappings.GetAllAsync();
        Servers = _serverManager.GetAllInstances();
        ModelsById = (await _modelLibrary.GetAllAsync()).ToDictionary(m => m.Id);
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromQuery] Guid id)
    {
        var ok = await _presetManager.DeleteAsync(id);
        if (!ok)
            return BadRequest("Preset not found.");
        return new OkResult();
    }

    /// <summary>Flips a preset's <see cref="ModelPreset.HideFromModelList"/>.</summary>
    public async Task<IActionResult> OnPostToggleHiddenAsync([FromQuery] Guid id)
    {
        var preset = await _context.ModelPresets.FirstOrDefaultAsync(p => p.Id == id);
        if (preset is null)
            return NotFound(new { message = "Preset not found." });

        preset.HideFromModelList = !preset.HideFromModelList;
        await _context.SaveChangesAsync();
        return new JsonResult(new { hidden = preset.HideFromModelList });
    }

    public async Task<IActionResult> OnPostSaveMappingAsync([FromForm] Guid? id, [FromForm] string? name, [FromForm] Guid presetId, [FromForm] string? description)
    {
        try
        {
            if (id is Guid existing)
            {
                if (!await _mappings.UpdateAsync(existing, name ?? "", presetId, description))
                    return NotFound(new { message = "Mapping not found." });
                return new JsonResult(new { id = existing });
            }

            var created = await _mappings.CreateAsync(name ?? "", presetId, description);
            return new JsonResult(new { id = created.Id });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    public async Task<IActionResult> OnPostDeleteMappingAsync([FromQuery] Guid id) =>
        await _mappings.DeleteAsync(id) ? new OkResult() : NotFound(new { message = "Mapping not found." });
}
