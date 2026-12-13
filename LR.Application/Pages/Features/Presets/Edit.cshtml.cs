using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LR.Application.Pages.Features.Presets;

public class PresetEditModel : PageModel, IPresetFormPageModel
{
    private readonly IPresetManager _presetManager;
    private readonly IModelMappingManager _mappings;
    private readonly IServerManager _serverManager;
    private readonly IModelLibrary _modelLibrary;
    private readonly IChatTemplateVariableExtractor _templateVariableExtractor;

    [BindProperty]
    public PresetViewModel ViewModel { get; set; } = new();

    public IReadOnlyList<ServerInstance> Servers { get; set; } = new List<ServerInstance>();
    public IReadOnlyList<LocalModel> Models { get; set; } = new List<LocalModel>();
    public IReadOnlyList<LocalModel> MmprojCandidates { get; set; } = new List<LocalModel>();
    public IReadOnlyList<ModelPreset> FallbackCandidates { get; set; } = new List<ModelPreset>();
    public IReadOnlyList<ChatTemplateVariable> DetectedTemplateVariables { get; set; } = Array.Empty<ChatTemplateVariable>();

    public PresetEditModel(IPresetManager presetManager, IModelMappingManager mappings, IServerManager serverManager, IModelLibrary modelLibrary, IChatTemplateVariableExtractor templateVariableExtractor)
    {
        _presetManager = presetManager;
        _mappings = mappings;
        _serverManager = serverManager;
        _modelLibrary = modelLibrary;
        _templateVariableExtractor = templateVariableExtractor;
    }

    /// <summary>The assistant proposal applied on top of the saved preset (<c>?draft=</c>), shown as a banner.</summary>
    public LR.Application.Assistant.AssistantDraft? AssistantDraft { get; private set; }

    public async Task<IActionResult> OnGetAsync([FromQuery] Guid Id, [FromQuery] Guid? draft, [FromServices] LR.Application.Assistant.AssistantDraftStore drafts)
    {
        var preset = await _presetManager.GetByIdAsync(Id);
        if (preset is null)
            return BadRequest($"Preset with id {Id} not found.");

        Servers = _serverManager.GetAllInstances();

        FallbackCandidates = _presetManager.GetAllPresets().Where(p => p.Id != Id).ToList();
        Models = await _modelLibrary.GetAllAsync();
        MmprojCandidates = Models.Where(m => ModelKindClassifier.Classify(m) == ModelType.Projector).ToList();
        PresetViewModelMapper.ToViewModel(preset, ViewModel);
        DetectedTemplateVariables = _templateVariableExtractor.Extract(preset.GgufChatTemplate);

        if (drafts.Get(draft, LR.Application.Assistant.AssistantDraftKind.Preset) is { } proposal && proposal.TargetId == Id)
        {
            ViewModelPatcher.Apply(ViewModel, proposal.Values, out _,
                [.. LR.Application.Assistant.AssistantToolbox.PresetSecretFields, nameof(PresetViewModel.ServerInstanceId)]);
            AssistantDraft = proposal;
        }

        return Page();
    }

    /// <summary>
    /// AJAX endpoint backing the ChatTemplateKwargs editor: given a registry model id, extracts
    /// the custom Jinja variables its chat template reads so the UI can refresh the detected
    /// fields when the user switches the linked model. Called from client script.
    /// </summary>
    public async Task<IActionResult> OnGetTemplateVariablesAsync(Guid? modelId)
    {
        if (modelId is null)
            return new JsonResult(Array.Empty<object>());

        var model = await _modelLibrary.GetByIdAsync(modelId.Value);
        var variables = _templateVariableExtractor.Extract(model?.ChatTemplate);
        return new JsonResult(variables.Select(v => new { name = v.Name, literalValues = v.LiteralValues }));
    }

    /// <summary>
    /// AJAX endpoint backing the live command-line preview — see the identical handler on
    /// <see cref="PresetCreateModel"/> for details.
    /// </summary>
    public async Task<IActionResult> OnPostPreviewAsync()
    {
        var preset = new ModelPreset();
        PresetViewModelMapper.ApplyToEntity(ViewModel, preset);
        await PresetPreview.ResolveLinkedModelsAsync(preset, _modelLibrary);
        var engine = _serverManager.GetAllInstances().FirstOrDefault(s => s.Id == ViewModel.ServerInstanceId)?.Engine ?? ServerEngine.LlamaCpp;
        return new JsonResult(PresetPreview.Build(preset, engine));
    }

    public async Task<IActionResult> OnPostAsync([FromQuery] Guid Id)
    {
        if (!ViewModel.ModelId.HasValue && string.IsNullOrWhiteSpace(ViewModel.ModelPath))
            ModelState.AddModelError("ViewModel.ModelPath", "Select a model from the library, or enter a path manually.");

        // Library models live on one machine; the preset's server must run on that same machine.
        if (await PresetPreview.FindMachineMismatchAsync(ViewModel, _serverManager, _modelLibrary) is { } mismatch)
            ModelState.AddModelError("ViewModel.ModelId", mismatch);

        var mappingNames = (await _mappings.GetAllAsync()).Select(m => m.Name).ToList();
        if (mappingNames.Any(m => string.Equals(m, ViewModel.Name?.Trim(), StringComparison.OrdinalIgnoreCase)))
            ModelState.AddModelError("ViewModel.Name", $"'{ViewModel.Name}' is already a model mapping's name. Rename or delete the mapping first.");

        foreach (var alias in ModelAliasMatcher.ParseAliases(ViewModel.Aliases))
        {
            if (mappingNames.Any(m => string.Equals(m, alias, StringComparison.OrdinalIgnoreCase)))
                ModelState.AddModelError("ViewModel.Aliases", $"'{alias}' is a model mapping's name, so the alias would never match.");
            if (_presetManager.GetAllPresets().Any(p => p.Id != Id && p.Name == alias))
                ModelState.AddModelError("ViewModel.Aliases", $"'{alias}' is already another preset's name, so the alias would never match.");
        }

        if (!ModelState.IsValid)
        {
            Servers = _serverManager.GetAllInstances();
            FallbackCandidates = _presetManager.GetAllPresets().Where(p => p.Id != Id).ToList();
            Models = await _modelLibrary.GetAllAsync();
            MmprojCandidates = Models.Where(m => ModelKindClassifier.Classify(m) == ModelType.Projector).ToList();
            return Page();
        }

        var existing = await _presetManager.GetByIdAsync(Id);
        if (existing is null)
            return NotFound();

        PresetViewModelMapper.ApplyToEntity(ViewModel, existing);

        await _presetManager.UpdateAsync(Id, existing);

        return RedirectToPage("Index");
    }
}
