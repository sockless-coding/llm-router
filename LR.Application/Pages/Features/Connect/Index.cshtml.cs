using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using LR.Application.Pages.Api;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Pages.Features.Connect;

/// <summary>
/// Copy-paste snippets for pointing clients at the router, filled in with this router's own
/// address, preset names and auth mode.
/// </summary>
public class ConnectModel : PageModel
{
    private readonly LRDbContext _db;
    private readonly IServerManager _serverManager;
    private readonly IEngineCatalog _engines;
    private readonly GatewaySettings _startupSettings;
    private readonly IOptionsMonitor<GatewaySettings> _liveSettings;

    public ConnectModel(LRDbContext db, IServerManager serverManager, IEngineCatalog engines,
        GatewaySettings startupSettings, IOptionsMonitor<GatewaySettings> liveSettings)
    {
        _db = db;
        _serverManager = serverManager;
        _engines = engines;
        _startupSettings = startupSettings;
        _liveSettings = liveSettings;
    }

    /// <summary>Scheme, host and routing port, no trailing slash — e.g. <c>http://myhost:5054</c>.</summary>
    public string BaseUrl { get; private set; } = "";

    public int DashboardPort { get; private set; }
    public int RoutingPort { get; private set; }
    public bool SplitRoutingPort => RoutingPort != DashboardPort;

    /// <summary>The page was opened as localhost, so the address shown won't work from other machines.</summary>
    public bool IsLoopbackHost { get; private set; }

    public bool RequireApiKey { get; private set; }
    public bool HasApiKeys { get; private set; }

    public bool OpenAiEnabled { get; private set; }
    public bool ClaudeEnabled { get; private set; }
    public bool OllamaEnabled { get; private set; }

    /// <summary>Model ids a chat client can ask for: chat preset names, then their aliases.</summary>
    public IReadOnlyList<string> ChatModelIds { get; private set; } = [];
    public string? EmbeddingModelId { get; private set; }
    public string? ImageModelId { get; private set; }

    /// <summary>The model id the snippets start with.</summary>
    public string DefaultModel => ChatModelIds.FirstOrDefault() ?? "your-preset-name";

    public async Task OnGetAsync()
    {
        DashboardPort = _startupSettings.Port;
        RoutingPort = _startupSettings.RoutingPort > 0 ? _startupSettings.RoutingPort : _startupSettings.Port;

        var host = Request.Host.Host;
        IsLoopbackHost = host is "localhost" or "127.0.0.1" or "::1" or "[::1]";
        var hostPart = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        BaseUrl = $"{Request.Scheme}://{hostPart}:{RoutingPort}";

        // Protocol endpoints are mapped once at startup, so the startup settings are what's live.
        var enabled = _startupSettings.EnabledProtocols;
        OpenAiEnabled = enabled.Length == 0 || enabled.Contains(ApiProtocol.OpenAI);
        ClaudeEnabled = enabled.Length == 0 || enabled.Contains(ApiProtocol.Claude);
        OllamaEnabled = enabled.Length == 0 || enabled.Contains(ApiProtocol.Ollama);

        // RequireApiKey is read per request by the auth filter, so the live value applies.
        RequireApiKey = _liveSettings.CurrentValue.RequireApiKey;
        HasApiKeys = await _db.ApiKeys.AnyAsync();

        var presets = await _db.ModelPresets.AsNoTracking().OrderBy(p => p.Name).ToListAsync();
        var servers = _serverManager.GetAllInstances();

        var chat = presets.ForChat(servers, _engines).Where(p => p.Embeddings != true).ToList();
        var mappings = await _db.ModelMappings.AsNoTracking().ToListAsync();
        ChatModelIds = ExposedModels.Build(chat, mappings).Select(m => m.Name)
            .Concat(chat.Where(p => !p.HideFromModelList).SelectMany(p => ModelAliasMatcher.ParseAliases(p.Aliases)).Where(a => !a.Contains('*')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        EmbeddingModelId = presets.FirstOrDefault(p => p.Embeddings == true)?.Name;
        ImageModelId = presets.OfModality(servers, _engines, EngineModality.Image).FirstOrDefault()?.Name;
    }
}
