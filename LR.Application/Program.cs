using System.Globalization;
using System.Net;
using System.Net.Http;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Providers;
using LR.Application.Services;
using LR.Application.Pages.Api;
using LR.Application.Agents;

// Force invariant number/date formatting on every thread this process creates — including
// Kestrel's request-handling threads — regardless of the host OS's regional settings. Without
// this, ASP.NET Core's form model binder parses "." decimal fields (Temperature, TopP, MinP,
// and every other float/double in the app) using CultureInfo.CurrentCulture, which on a machine
// whose Windows "Region" (not display language) uses a comma decimal separator silently rejects
// any decimal value typed into those fields with a "not valid" ModelState error.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

// Launched from a staged release by AppUpdateService to swap in the new files and restart the
// service — runs instead of the web host.
if (OperatingSystem.IsWindows() && args.Length > 0 && args[0] == UpdateApplyCommand.Flag)
{
    return UpdateApplyCommand.Run(args);
}

var builder = WebApplication.CreateBuilder(args);

// Windows Service support — no-ops when launched standalone (console/dotnet run);
// when launched by the Service Control Manager it fixes the content root (which would
// otherwise default to C:\Windows\System32) and swaps in a service-aware lifetime.
builder.Host.UseWindowsService(options =>
{
    options.ServiceName = AppUpdateService.DefaultServiceName;
});

if (OperatingSystem.IsWindows())
{
    // Console logging isn't visible when running as a service, so also write to the
    // Windows Event Log.
    AddEventLogging(builder.Logging);
}

// Razor Pages with vertical slice structure
builder.Services.AddRazorPages();

// SignalR for real-time server lifecycle events
builder.Services.AddSignalR();

// --- EF Core / SQLite persistence ---
var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "lr.db");
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
var connectionString = $"Data Source={dbPath}";
builder.Services.AddDbContext<LRDbContext>(options => options.UseSqlite(connectionString));

// Provider registry (Singleton — holds runtime IBackendProvider references across scopes)
builder.Services.AddSingleton<ProviderRegistry>();

// Core services (Scoped — need DbContext access per request)
builder.Services.AddScoped<IServerManager, ServerManager>();
builder.Services.AddScoped<IPresetManager, PresetManager>();
builder.Services.AddScoped<IModelMappingManager, ModelMappingManager>();
builder.Services.AddScoped<IStatisticsService, StatisticsService>();
builder.Services.AddScoped<SetupProgressService>();

// Configuration assistant (dashboard drawer): provider settings, read-only tools, proposals kept in memory
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient(nameof(LR.Application.Assistant.AssistantService), c => c.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddSingleton<AssistantSettingsService>();
builder.Services.AddSingleton<LR.Application.Assistant.AssistantDraftStore>();
builder.Services.AddScoped<LR.Application.Assistant.AssistantToolbox>();
builder.Services.AddScoped<LR.Application.Assistant.AssistantService>();
LR.Application.Assistant.AssistantMcp.AddAssistantMcp(builder.Services);
builder.Services.AddScoped<IApiKeyUsageService, ApiKeyUsageService>();
builder.Services.AddScoped<IRoutingEngine, RoutingEngine>();

// API key authentication (Scoped — need DbContext for validation, and per-request state for scoping)
builder.Services.AddScoped<IApiKeyManager, ApiKeyManager>();
builder.Services.AddScoped<IApiKeyRequestContext, ApiKeyRequestContext>();

// GGUF metadata reader (Singleton — stateless file reader)
builder.Services.AddSingleton<IGgufMetadataReader, GgufMetadataReader>();

// Chat-template free-variable extractor (Singleton — stateless pure-function lexer)
builder.Services.AddSingleton<IChatTemplateVariableExtractor, ChatTemplateVariableExtractor>();

// Compute device inventory (Singleton — stateless WMI/pnputil wrapper). ComputeDeviceService
// checks OperatingSystem.IsWindows() itself at each call site, so it's safe to register
// unconditionally; the pragma silences the platform-compat analyzer's false positive on the
// constructor reference here.
#pragma warning disable CA1416
builder.Services.AddSingleton<IComputeDeviceService, ComputeDeviceService>();
#pragma warning restore CA1416

// SignalR progress publisher (bridges LR.Core and LR.Application)
builder.Services.AddScoped<LR.Core.Interfaces.ISignalRProgressPublisher, SignalRProgressPublisher>();

// SignalR stats publisher (bridges LR.Core and LR.Application)
builder.Services.AddScoped<LR.Core.Interfaces.IStatHubPublisher, StatHubPublisher>();

// --- Model library (registry + Hugging Face integration) ---
// Root folder / HF token are UI-controlled settings the app writes at runtime, so they're
// persisted to the DB (single-row table) rather than appsettings.json — see
// ModelLibrarySettingsService.
builder.Services.AddSingleton<IModelLibrarySettingsService, ModelLibrarySettingsService>();
builder.Services.AddScoped<IModelLibrary, ModelLibraryManager>();
builder.Services.AddHttpClient<IHuggingFaceClient, HuggingFaceClient>(client =>
{
    // Downloads can take a long time; cancellation is controlled by the caller's CancellationToken
    // instead of a fixed client timeout (see ModelDownloadService).
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.GZip,
});
builder.Services.AddSingleton<IModelDownloadProgressPublisher, ModelDownloadProgressPublisher>();
builder.Services.AddSingleton<ModelDownloadService>();

// --- Engine builds (managed llama.cpp releases + compile recipes) ---
// Builds root / GitHub token are UI-controlled settings persisted to a single-row table, same as
// the model library. GitHubReleaseClient is a typed HttpClient with an infinite timeout so large
// asset downloads are bounded only by the caller's CancellationToken (see EngineBuildService).
builder.Services.AddSingleton<IEngineBuildSettingsService, EngineBuildSettingsService>();
builder.Services.AddHttpClient<IGitHubClient, GitHubReleaseClient>(client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.GZip,
});
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.LlamaCppInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.StrataInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.SdCppInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.VllmInstallHandler>();
builder.Services.AddSingleton<IEngineInstallHandler, LR.Core.Services.EngineBuilds.TensorFoldInstallHandler>();
builder.Services.AddHttpClient(VllmRecipeClient.HttpClientName, client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("llm-router");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
});
builder.Services.AddSingleton<IVllmRecipeClient, VllmRecipeClient>();
builder.Services.AddScoped<IVllmModelLibrary, VllmModelLibrary>();
builder.Services.AddScoped<IEngineBuildManager, EngineBuildManager>();
builder.Services.AddSingleton<IEngineBuildProgressPublisher, EngineBuildProgressPublisher>();
builder.Services.AddSingleton<EngineBuildService>();
builder.Services.AddScoped<LR.Application.Services.EngineBuildReconciliationService>();

// Boot-time reconciliation for presets whose model file isn't in the registry yet
// (Scoped — needs DbContext; invoked explicitly below, not a BackgroundService).
builder.Services.AddScoped<ModelLibraryReconciliationService>();

// Picks up engine installs and model files other router instances put in a shared install root or
// model root, and links models to their Hugging Face repo (startup + every few minutes, or "Scan now").
builder.Services.AddScoped<SharedLibraryDiscovery>();
builder.Services.AddHostedService<LR.Application.Services.SharedLibrarySyncService>();

// Logging & auto-restart services (Scoped — need DbContext access per request)
builder.Services.AddScoped<IServerLogService, LR.Core.Services.ServerLogService>();
builder.Services.AddScoped<IAutoRestartService, AutoRestartService>();

// Boot-time reconciliation for wrapper processes that outlived a previous router process
// (Scoped — needs DbContext; invoked explicitly below, not a BackgroundService).
builder.Services.AddScoped<LR.Application.Services.WrapperReconciliationService>();

// API Request Logger (Scoped — needs DbContext for reads/writes)
builder.Services.AddScoped<IApiRequestLogger, ApiRequestLogger>();

// API Request Logger (Scoped — needs DbContext for reads/writes)
builder.Services.AddScoped<IApiRequestLogger, ApiRequestLogger>();

// Responses API conversation-chain reconstruction (Scoped — needs DbContext) and the
// singleton registry of in-flight background responses' cancellation tokens.
builder.Services.AddScoped<ResponseChainBuilder>();
builder.Services.AddSingleton<IBackgroundResponseRegistry, BackgroundResponseRegistry>();

// Supported server engines (llama.cpp, Strata, ...) and the provider factory that creates them
builder.Services.AddBackendEngines();

// --- Gateway configuration ---
var gatewaySettings = builder.Configuration.GetSection("Gateway").Get<GatewaySettings>() ?? new GatewaySettings();
builder.Services.AddSingleton(gatewaySettings);
builder.Services.Configure<GatewaySettings>(builder.Configuration.GetSection("Gateway"));

// The admin UI (Razor pages, SignalR hubs, static assets) always listens on Gateway:Port.
// Routing/protocol endpoints (/v1/*, Ollama /api/*) listen there too unless Gateway:RoutingPort
// is set to a different value, in which case they get their own listener — so the routing API
// can be exposed externally without also exposing the admin dashboard.
var routingPort = gatewaySettings.RoutingPort > 0 ? gatewaySettings.RoutingPort : gatewaySettings.Port;
var splitRoutingPort = routingPort != gatewaySettings.Port;

// Configure Kestrel for long-running inference requests
builder.WebHost.ConfigureKestrel(options =>
{
    // Keep alive settings for long SSE/streaming connections
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);

    if (gatewaySettings.Port > 0)
    {
        options.ListenAnyIP(gatewaySettings.Port);
    }

    if (splitRoutingPort && routingPort > 0)
    {
        options.ListenAnyIP(routingPort);
    }
});

// Request queue (singleton - holds the Channel)
builder.Services.AddSingleton<IRequestQueueService, RequestQueueService>();

// Per-server parallel-request limiter (singleton — in-flight counts are shared across scopes)
builder.Services.AddSingleton<IServerConcurrencyLimiter, ServerConcurrencyLimiter>();

// Protocol handlers (scoped — need DbContext access via preset manager)
builder.Services.AddScoped<LR.Application.Pages.Api.EmbeddingsGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.ImagesGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.SystemOneGateway>();
builder.Services.AddScoped<LR.Application.Pages.Api.OpenAiHandler>();
builder.Services.AddScoped<LR.Application.Pages.Api.ClaudeHandler>();
builder.Services.AddScoped<LR.Application.Pages.Api.OllamaHandler>();
builder.Services.AddScoped<LR.Application.Pages.Api.ResponsesHandler>();

// Background services
builder.Services.AddHostedService<ServerHealthMonitorService>();
builder.Services.AddHostedService<LR.Application.Services.RequestDispatcherService>();
builder.Services.AddHostedService<LR.Application.Services.ServerLoadBroadcastService>();
builder.Services.AddHostedService<LR.Application.Services.IdleUnloadService>();

// Router-wide SYCL keep-alive for headless Intel GPUs on Windows (opt-in, from the Devices page).
// Singleton + hosted so the Devices page can read its status and trigger a re-check.
builder.Services.AddSingleton<ISyclKeepAliveSettingsService, SyclKeepAliveSettingsService>();
builder.Services.AddSingleton<LR.Application.Services.SyclKeepAliveService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LR.Application.Services.SyclKeepAliveService>());

// Self-update from the router's GitHub releases (Singleton — holds check/download state)
builder.Services.AddSingleton<AppUpdateService>();

// --- Remote agents (LR.Agent on other machines: backends, engines and models there) ---
// The connection manager holds every live agent WebSocket and is also the remote wrapper
// connector the providers' process managers use for servers that run on an agent.
builder.Services.AddSingleton<AgentPackageCatalog>();
builder.Services.AddSingleton<AgentSettingsService>();
builder.Services.AddSingleton<AgentConnectionManager>();
builder.Services.AddSingleton<IRemoteWrapperConnector>(sp => sp.GetRequiredService<AgentConnectionManager>());
builder.Services.AddSingleton<AgentDeploymentService>();

// Retention cleanup for request logs (runs hourly)
builder.Services.AddHostedService<RetentionCleanupService>();

var app = builder.Build();

// Ensure database is created and migrations are applied on startup
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
    context.Database.Migrate();
}

// Re-attach to any wrapper processes that outlived a previous router process before accepting
// requests, so the DB/UI reflect reality (not stale pre-restart state) from the first page load.
using (var scope = app.Services.CreateScope())
{
    var reconciliation = scope.ServiceProvider.GetRequiredService<LR.Application.Services.WrapperReconciliationService>();
    await reconciliation.ReconcileAsync();
}

// Servers on remote agents can't be checked until their agent connects (it re-attaches them
// then) — show them as reconnecting rather than with stale pre-restart state.
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
    var remoteUp = await context.ServerInstances
        .Where(s => s.AgentId != null && (s.Status == ServerStatus.Running || s.Status == ServerStatus.Starting))
        .ToListAsync();
    foreach (var server in remoteUp)
        server.Status = ServerStatus.Reconnecting;
    if (remoteUp.Count > 0)
        await context.SaveChangesAsync();
}

// Register existing preset model files into the model library so it's populated without a
// manual import step on upgrade.
using (var scope = app.Services.CreateScope())
{
    var modelReconciliation = scope.ServiceProvider.GetRequiredService<ModelLibraryReconciliationService>();
    await modelReconciliation.ReconcileAsync();
}

// Seed the built-in compile recipes and flag any managed build whose folder has gone missing.
using (var scope = app.Services.CreateScope())
{
    var engineReconciliation = scope.ServiceProvider.GetRequiredService<LR.Application.Services.EngineBuildReconciliationService>();
    await engineReconciliation.ReconcileAsync();
}

// When the routing API has its own port, keep the two surfaces strictly separated: the admin
// port never serves routing/protocol traffic, and the routing port serves nothing else (so
// exposing it externally doesn't also expose the dashboard, SignalR hubs, or stats API). This
// checks the actual TCP connection port rather than the Host header, which a client could spoof.
if (splitRoutingPort)
{
    app.Use(async (context, next) =>
    {
        var isRoutingPort = context.Connection.LocalPort == routingPort;
        var isRoutingPath = IsRoutingApiPath(context.Request.Path);

        if (isRoutingPath != isRoutingPort && context.Request.Path != "/health")
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next();
    });
}

// Naming a model of the wrong kind (a chat request for an image model, or the reverse) is the
// client's mistake — answer 400 with the reason rather than letting it surface as a 500.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (ModelModalityMismatchException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message, type = "invalid_request_error", code = "model_not_supported" } });
    }
});

app.UseStaticFiles();
app.UseWebSockets();
app.MapRazorPages();

// Agent enrollment, WebSocket, packages, model copies and install scripts
app.MapAgentEndpoints();

// SignalR hub for server lifecycle events
app.MapHub<LR.Application.Hubs.ServerHub>("/serverHub");

// SignalR hub for model download progress
app.MapHub<LR.Application.Hubs.ModelDownloadHub>("/modelDownloadHub");

// SignalR hub for engine build (download/compile) progress
app.MapHub<LR.Application.Hubs.EngineBuildHub>("/engineBuildHub");

// SignalR hub for live inference statistics
app.MapHub<LR.Application.Hubs.StatsHub>("/statsHub");

// --- Health endpoint for agents ---
app.MapGet("/health", async (IServerManager serverManager) =>
{
    var instances = await serverManager.GetAllInstancesAsync();
    var hasHealthyServer = instances.Any(s => s.Status == ServerStatus.Running && s.IsHealthy);

    string status;
    if (!instances.Any())
        status = "degraded";
    else if (hasHealthyServer)
        status = "healthy";
    else
        status = "unhealthy";

    return Results.Json(new
    {
        gateway = "up",
        status,
        servers = instances.Select(s => new
        {
            s.Name,
            s.Status,
            healthy = s.IsHealthy
        })
    });
});

// Playground (dashboard chat + benchmark history) — admin-only, independent of EnabledProtocols
app.MapPlaygroundEndpoints();

// Configuration assistant drawer — admin-only, like the Playground
LR.Application.Assistant.AssistantEndpoints.MapAssistantEndpoints(app);
// The same tools for external MCP clients (Claude Code, …) at /mcp — opt-in, dashboard port only
LR.Application.Assistant.AssistantMcp.MapAssistantMcp(app);

// Map stats API endpoints (Razor Pages return JSON via JsonResult)
// These are accessible at /api/stats/* routes

// --- Protocol API Endpoints ---
var enabledProtocols = gatewaySettings.EnabledProtocols.Length > 0
    ? new HashSet<ApiProtocol>(gatewaySettings.EnabledProtocols)
    : new HashSet<ApiProtocol> { ApiProtocol.OpenAI, ApiProtocol.Claude, ApiProtocol.Ollama };

if (enabledProtocols.Contains(ApiProtocol.OpenAI))
{
    app.MapOpenAiEndpoints();
    app.MapResponsesEndpoints();
}

if (enabledProtocols.Contains(ApiProtocol.Claude))
{
    app.MapClaudeEndpoints();
}

if (enabledProtocols.Contains(ApiProtocol.Ollama))
{
    app.MapOllamaEndpoints();
}

app.Run();
return 0;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void AddEventLogging(ILoggingBuilder logging)
{
    var settings = new Microsoft.Extensions.Logging.EventLog.EventLogSettings { SourceName = "LLM Router" };
    logging.AddEventLog(settings);
}

// Matches the protocol-compatible routing endpoints mapped in LR.Application.Pages.Api
// (OpenAI/Claude/Responses under /v1/*, Ollama under /api/*) — everything else (Razor pages,
// SignalR hubs, static assets, the /api/stats/* dashboard data endpoints) is "admin" traffic.
static bool IsRoutingApiPath(PathString path) =>
    path.StartsWithSegments("/v1") ||
    path.StartsWithSegments("/api/version") ||
    path.StartsWithSegments("/api/chat") ||
    path.StartsWithSegments("/api/tags") ||
    path.StartsWithSegments("/api/show") ||
    path.StartsWithSegments("/api/generate") ||
    path.StartsWithSegments("/api/embed") ||
    path.StartsWithSegments("/api/ps");
