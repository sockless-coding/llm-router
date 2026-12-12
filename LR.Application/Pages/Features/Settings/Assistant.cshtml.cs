using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

using LR.Application.Pages.Api;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Pages.Features.Settings;

/// <summary>Settings → AI Assistant: which model answers the dashboard's configuration assistant.</summary>
public class AssistantModel : PageModel
{
    private readonly AssistantSettingsService _settings;
    private readonly IPresetManager _presets;
    private readonly IServerManager _servers;
    private readonly IEngineCatalog _engines;

    public AssistantModel(AssistantSettingsService settings, IPresetManager presets, IServerManager servers, IEngineCatalog engines)
    {
        _settings = settings;
        _presets = presets;
        _servers = servers;
        _engines = engines;
    }

    [BindProperty] public AssistantProvider Provider { get; set; }
    [BindProperty] public string? BaseUrl { get; set; }
    [BindProperty] public string? ModelName { get; set; }
    [BindProperty] public string? PresetName { get; set; }
    [BindProperty] public string? ApiKey { get; set; }
    [BindProperty] public bool ClearApiKey { get; set; }
    [BindProperty] public bool McpEnabled { get; set; }

    /// <summary>The MCP endpoint's URL as this browser reaches the dashboard.</summary>
    public string McpUrl => $"{Request.Scheme}://{Request.Host}{LR.Application.Assistant.AssistantMcp.Path}";

    public bool HasApiKey { get; private set; }
    public IReadOnlyList<string> ChatPresets { get; private set; } = [];
    public string? StatusMessage { get; private set; }

    public async Task OnGetAsync()
    {
        var s = await _settings.GetAsync();
        Provider = s.Provider;
        BaseUrl = s.BaseUrl;
        ModelName = s.Provider == AssistantProvider.RouterPreset ? null : s.Model;
        PresetName = s.Provider == AssistantProvider.RouterPreset ? s.Model : null;
        HasApiKey = !string.IsNullOrEmpty(s.ApiKey);
        McpEnabled = s.McpEnabled;
        LoadPresets();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var model = Provider == AssistantProvider.RouterPreset ? PresetName : ModelName;
        if (Provider == AssistantProvider.OpenAiCompatible && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            ModelState.AddModelError(nameof(BaseUrl), "Enter the provider's API base URL, e.g. https://api.openai.com/v1.");
        if (Provider == AssistantProvider.Anthropic && !string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            ModelState.AddModelError(nameof(BaseUrl), "Enter a full URL, or leave it blank for api.anthropic.com.");
        if ((Provider is AssistantProvider.OpenAiCompatible or AssistantProvider.RouterPreset) && string.IsNullOrWhiteSpace(model))
            ModelState.AddModelError(Provider == AssistantProvider.RouterPreset ? nameof(PresetName) : nameof(ModelName), "Required.");

        if (!ModelState.IsValid)
        {
            HasApiKey = !string.IsNullOrEmpty((await _settings.GetAsync()).ApiKey);
            LoadPresets();
            return Page();
        }

        var baseUrl = Provider == AssistantProvider.RouterPreset ? null : BaseUrl;
        await _settings.SaveAsync(Provider, baseUrl, model, ApiKey, ClearApiKey, McpEnabled);
        TempData["AssistantSaved"] = "Saved.";
        return RedirectToPage();
    }

    private void LoadPresets()
    {
        ChatPresets = _presets.GetAllPresets()
            .ForChat(_servers.GetAllInstances(), _engines)
            .Where(p => p.Embeddings != true)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        StatusMessage = TempData["AssistantSaved"] as string;
    }
}
