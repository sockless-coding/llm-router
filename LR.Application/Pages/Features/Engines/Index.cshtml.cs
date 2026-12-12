using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;

namespace LR.Application.Pages.Features.Engines;

/// <summary>
/// The Engines page: shared build settings, then one tab per registered engine
/// (<see cref="IEngineCatalog"/>). Each tab's content is the partial <c>Tabs/_&lt;Engine&gt;.cshtml</c>,
/// rendered with this model — adding an engine's version management means adding that partial.
/// </summary>
public class EnginesIndexModel : PageModel
{
    private readonly IEngineBuildManager _manager;
    private readonly IEngineBuildSettingsService _settings;
    private readonly EngineBuildService _buildService;
    private readonly SharedLibraryDiscovery _discovery;
    private readonly IComputeDeviceService _devices;

    /// <summary>The engines shown as tabs.</summary>
    public IReadOnlyList<IEngineDescriptor> Engines { get; }

    /// <summary>The tab being shown (<c>?engine=</c>), defaulting to the first registered engine.</summary>
    [BindProperty(SupportsGet = true)]
    public ServerEngine? Engine { get; set; }

    public IEngineDescriptor SelectedEngine => Engines.FirstOrDefault(e => e.Engine == Engine) ?? Engines[0];

    /// <summary>Installs of the selected engine.</summary>
    public IReadOnlyList<EngineBuild> Builds { get; set; } = new List<EngineBuild>();
    public IReadOnlyList<LlamaCppBuildRecipe> Recipes { get; set; } = new List<LlamaCppBuildRecipe>();
    public Dictionary<Guid, int> ServerUsageCounts { get; set; } = new();

    /// <summary>The selected engine's builds recommended for this PC's devices.</summary>
    public IReadOnlyList<RecommendedBackend> Recommended { get; set; } = [];

    public RecommendedBackend? RecommendationFor(BackendType backend) => Recommended.FirstOrDefault(r => r.Backend == backend);

    /// <summary>Strata tab: what each checkout holds on disk (engine version, installed models), read live.</summary>
    public Dictionary<Guid, StrataCheckoutInfo> StrataInfo { get; set; } = new();

    [BindProperty]
    public string InstallRootFolder { get; set; } = string.Empty;

    [BindProperty]
    public string? BuildWorkspaceFolder { get; set; }

    [BindProperty]
    public string? GitHubApiToken { get; set; }

    public string? StatusMessage { get; set; }

    /// <summary>The result of a "Scan install root" click.</summary>
    public string? ScanMessage { get; set; }

    public EnginesIndexModel(IEngineBuildManager manager, IEngineBuildSettingsService settings, EngineBuildService buildService, IEngineCatalog engines, SharedLibraryDiscovery discovery,
        IComputeDeviceService devices)
    {
        _devices = devices;
        _discovery = discovery;
        _manager = manager;
        _settings = settings;
        _buildService = buildService;
        Engines = engines.All;
    }

    public async Task OnGetAsync()
    {
        var settings = await _settings.GetAsync();
        InstallRootFolder = settings.InstallRootFolder;
        BuildWorkspaceFolder = settings.BuildWorkspaceFolder;
        GitHubApiToken = settings.GitHubApiToken;
        await LoadAsync();
    }

    public async Task<IActionResult> OnPostSaveSettingsAsync()
    {
        try
        {
            await _settings.SaveAsync(InstallRootFolder ?? string.Empty, BuildWorkspaceFolder, GitHubApiToken);
            StatusMessage = "Engine build settings saved.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to save settings: {ex.Message}";
        }

        await LoadAsync();
        return Page();
    }

    /// <summary>
    /// Registers installs in the install root this instance doesn't track yet (made by another router
    /// instance sharing the folder), and re-reads the ones it does.
    /// </summary>
    public async Task<IActionResult> OnPostScanAsync()
    {
        try
        {
            var added = await _discovery.DiscoverEnginesAsync(HttpContext.RequestAborted);
            await _manager.ReconcileAsync(HttpContext.RequestAborted);
            ScanMessage = added > 0 ? $"Found {added} new install(s) in the install root." : "No new installs found in the install root.";
        }
        catch (Exception ex)
        {
            ScanMessage = $"Scan failed: {ex.Message}";
        }

        var settings = await _settings.GetAsync();
        InstallRootFolder = settings.InstallRootFolder;
        BuildWorkspaceFolder = settings.BuildWorkspaceFolder;
        GitHubApiToken = settings.GitHubApiToken;
        await LoadAsync();
        return Page();
    }

    private async Task LoadAsync()
    {
        var engine = SelectedEngine.Engine;
        Builds = await _manager.GetBuildsAsync(engine);
        Recommended = EngineRecommender.ForEngine(SelectedEngine, await _devices.GetDevicesAsync(HttpContext.RequestAborted));
        // Engines that publish ggml-style release binaries can also be compiled from a recipe.
        if (EngineReleaseProfile.For(engine) is not null)
            Recipes = await _manager.GetRecipesAsync(engine);

        foreach (var b in Builds)
        {
            ServerUsageCounts[b.Id] = await _manager.GetServerUsageCountAsync(b.Id);
            if (b.Engine == ServerEngine.Strata && b.Status is not EngineBuildStatus.Missing)
                StrataInfo[b.Id] = new StrataCheckoutInfo(
                    StrataLayout.ReadEngineVersion(b.InstallPath),
                    StrataLayout.FindRunConfigs(b.InstallPath),
                    StrataLayout.IsGitClone(b.InstallPath));
        }
    }
}

/// <param name="EngineVersion">The installed engine binary's version (can lag the source version).</param>
/// <param name="RunConfigs">The models set up in the checkout.</param>
/// <param name="IsGitClone">Whether the router can pull updates into it.</param>
public sealed record StrataCheckoutInfo(string? EngineVersion, IReadOnlyList<StrataRunConfig> RunConfigs, bool IsGitClone);
