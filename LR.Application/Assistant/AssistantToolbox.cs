using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using LR.Application.Pages.Features.Presets;
using LR.Application.Pages.Features.Servers;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Assistant;

/// <summary>
/// The tools the configuration assistant can call. Everything here only reads router state, except
/// the two <c>propose_*</c> tools, which save a draft and return a link to a prefilled form: the
/// user reviews and saves it. Secrets (API keys, tokens, preset environment values) are masked.
/// One instance per chat request; <see cref="Proposals"/> collects the drafts it made.
/// </summary>
public sealed class AssistantToolbox : IAssistantToolExecutor
{
    /// <summary>Preset fields a draft may never set, also enforced when a form applies a draft.</summary>
    public static readonly string[] PresetSecretFields = [nameof(PresetViewModel.ApiKey), nameof(PresetViewModel.ApiKeyFile)];

    /// <summary>Preset fields the assistant may not propose: secrets, and the owning server (set separately).</summary>
    private static readonly string[] PresetExcluded = [.. PresetSecretFields, nameof(PresetViewModel.ServerInstanceId)];

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly LRDbContext _db;
    private readonly IServerManager _servers;
    private readonly IEngineCatalog _engines;
    private readonly IComputeDeviceService _devices;
    private readonly IServerLogService _logs;
    private readonly IHuggingFaceClient _hf;
    private readonly SetupProgressService _setup;
    private readonly GatewaySettings _startupSettings;
    private readonly IOptionsMonitor<GatewaySettings> _liveSettings;
    private readonly AssistantDraftStore _drafts;

    public AssistantToolbox(LRDbContext db, IServerManager servers, IEngineCatalog engines, IComputeDeviceService devices,
        IServerLogService logs, IHuggingFaceClient hf, SetupProgressService setup, GatewaySettings startupSettings,
        IOptionsMonitor<GatewaySettings> liveSettings, AssistantDraftStore drafts)
    {
        _db = db;
        _servers = servers;
        _engines = engines;
        _devices = devices;
        _logs = logs;
        _hf = hf;
        _setup = setup;
        _startupSettings = startupSettings;
        _liveSettings = liveSettings;
        _drafts = drafts;
    }

    public List<AssistantDraft> Proposals { get; } = [];

    /// <summary>
    /// Set when the tools are served over MCP: proposal links become absolute (this dashboard's
    /// scheme and host) and the result tells the calling model to hand the link to the user,
    /// since there is no in-dashboard card to show it.
    /// </summary>
    public string? McpLinkBase { get; set; }

    private string ProposalUrl(AssistantDraft draft) => (McpLinkBase ?? "") + draft.Url;

    private string ProposalNote(string extra) => McpLinkBase is null
        ? "Shown to the user as a card with a 'Review & apply' link. Tell them briefly what it changes; don't repeat the URL." + extra
        : "Nothing is saved yet. Give the user this url: it opens the LLM Router dashboard form filled in, and they save it there." + extra;

    public static IReadOnlyList<AssistantToolDefinition> Definitions { get; } =
    [
        Tool("get_setup_status", "Which getting-started steps are done (engine installed, model added, server, preset, running, first request, API keys) and which comes next."),
        Tool("list_devices", "GPUs/NPUs on the router's machine: name, VRAM, enabled, and the compute backends likely to work (CUDA, SYCL, Vulkan, HIP, …)."),
        Tool("list_engine_installs", "Installed engine builds (llama.cpp, vLLM, TensorFold, Strata, stable-diffusion.cpp): id, engine, backend, version, status, path, and which agent they're on."),
        Tool("list_models", "Models in the model library: id, name, format, size, architecture, parameters, quantization, trained context length, kind (chat, embedding, image, …) and Hugging Face repo."),
        Tool("list_servers", "Servers: id, name, engine, status, health, port, bound install, memory group, idle unload, last error, active preset, and their presets."),
        Tool("list_presets", "Presets: id, name, server, model, context size, GPU layers, aliases, fallback, keep-loaded."),
        Tool("get_preset", "Every setting of one preset (as the edit form holds it). Secrets are masked.",
            ("preset", "string", "Preset name or id.", true)),
        Tool("describe_preset_fields", "The field names and types a preset proposal can set (they mirror llama-server flags, e.g. ContextSize = -c, GpuLayers = -ngl, FlashAttention = -fa)."),
        Tool("get_server_logs", "The latest log lines of one server, newest last, with its last error. Use when a server fails to start or errors.",
            ("server", "string", "Server name or id.", true),
            ("lines", "integer", "How many lines (default 60, max 200).", false)),
        Tool("recent_request_errors", "Recent API requests that failed: time, endpoint, model, status code and error.",
            ("limit", "integer", "How many (default 15, max 50).", false)),
        Tool("get_gateway_settings", "Gateway settings: dashboard and API ports, enabled protocols, API-key requirement, queueing, timeouts, request logging."),
        Tool("search_huggingface", "Search the Hugging Face Hub for models in a format the router can use. Returns repo ids with downloads and likes.",
            ("query", "string", "Search text, e.g. 'qwen3 8b'.", true),
            ("format", "string", "gguf (llama.cpp, default), safetensors, or checkpoint (vLLM / TensorFold folders).", false),
            ("limit", "integer", "How many results (default 10, max 25).", false)),
        Tool("read_docs", "The router's README. Without a section, lists its headings; with one, returns that section's text.",
            ("section", "string", "Heading (or part of one) to read, e.g. 'vLLM servers' or 'Remote agents'.", false)),
        Tool("propose_preset_change",
            "Propose creating a preset, or changing an existing one. Nothing is saved: this returns a link to the dashboard's preset form with your values filled in; the user reviews it and saves it themselves. Proposals expire after 2 hours. " +
            "To edit, pass 'preset'. To create, pass 'server' and include Name in changes (and ModelId from list_models, or ModelPath). Call describe_preset_fields first if unsure of a field name.",
            ("preset", "string", "Existing preset name or id to edit. Omit to create a new preset.", false),
            ("server", "string", "Server name or id the new preset belongs to (required when creating).", false),
            ("changes", "object", "Field name → value, e.g. {\"ContextSize\": 32768, \"GpuLayers\": 999}. null clears a field.", true),
            ("summary", "string", "One sentence for the user: what this does and why.", true)),
        Tool("propose_server",
            "Propose creating a server. Nothing is saved: this returns a link to the dashboard's server form filled in; the user creates it themselves. Bind it to a Ready install from list_engine_installs when one exists.",
            ("name", "string", "Server name.", true),
            ("engine", "string", "LlamaCpp, Strata, Vllm, TensorFold or StableDiffusionCpp.", true),
            ("engine_build_id", "string", "Id of a Ready engine install to bind to.", false),
            ("install_folder_path", "string", "Install folder, when not binding to a managed install.", false),
            ("agent_id", "string", "Remote agent id to run it on; omit for this machine.", false),
            ("port", "integer", "Fixed port; omit to let the router assign one.", false),
            ("summary", "string", "One sentence for the user: what this does and why.", true)),
    ];

    public async Task<AssistantToolResult> ExecuteAsync(string name, JsonElement input, CancellationToken ct)
    {
        try
        {
            object result = name switch
            {
                "get_setup_status" => await SetupStatusAsync(ct),
                "list_devices" => await DevicesAsync(ct),
                "list_engine_installs" => await EngineInstallsAsync(ct),
                "list_models" => await ModelsAsync(ct),
                "list_servers" => await ServersAsync(ct),
                "list_presets" => await PresetsAsync(ct),
                "get_preset" => await PresetAsync(Str(input, "preset") ?? throw new ToolInputException("'preset' is required."), ct),
                "describe_preset_fields" => PresetFields(),
                "get_server_logs" => await ServerLogsAsync(input, ct),
                "recent_request_errors" => await RequestErrorsAsync(input, ct),
                "get_gateway_settings" => GatewaySettingsView(),
                "search_huggingface" => await SearchHfAsync(input, ct),
                "read_docs" => ReadmeDocs.Read(Str(input, "section")),
                "propose_preset_change" => await ProposePresetAsync(input, ct),
                "propose_server" => await ProposeServerAsync(input, ct),
                _ => throw new ToolInputException($"Unknown tool '{name}'."),
            };
            return new AssistantToolResult(result as string ?? JsonSerializer.Serialize(result, Json));
        }
        catch (ToolInputException ex)
        {
            return new AssistantToolResult(ex.Message, IsError: true);
        }
    }

    // ---------------------------------------------------------------- read-only tools

    private async Task<object> SetupStatusAsync(CancellationToken ct)
    {
        var progress = await _setup.GetAsync(ct);
        return new
        {
            next_step = progress.Next?.ToString(),
            complete = progress.IsComplete,
            steps = progress.Steps.Select(s => new { step = s.Key.ToString(), s.Done, s.Optional }),
        };
    }

    private async Task<object> DevicesAsync(CancellationToken ct)
    {
        var devices = await _devices.GetDevicesAsync(ct);
        return devices.Select(d => new
        {
            d.Name,
            d.Manufacturer,
            kind = d.Kind.ToString(),
            vram_gb = d.VramBytes is long b ? Math.Round(b / 1073741824.0, 1) : (double?)null,
            enabled = d.IsEnabled,
            backends = d.SupportedBackends.Select(x => x.ToString()),
            vendor = d.Vendor.ToString(),
            display_attached = d.HasDisplayAttached,
        });
    }

    private async Task<object> EngineInstallsAsync(CancellationToken ct)
    {
        var builds = await _db.EngineBuilds.AsNoTracking().Include(b => b.Agent).OrderBy(b => b.Engine).ThenBy(b => b.Name).ToListAsync(ct);
        return builds.Select(b => new
        {
            id = b.Id,
            engine = b.Engine.ToString(),
            b.Name,
            backend = b.BackendType.ToString(),
            source = b.Source.ToString(),
            status = b.Status.ToString(),
            status_message = Trim(SecretRedactor.Redact(b.StatusMessage), 300),
            version = b.VersionTag,
            commit = b.CommitSha,
            path = b.InstallPath,
            agent = b.Agent?.Name,
        });
    }

    private async Task<object> ModelsAsync(CancellationToken ct)
    {
        var models = await _db.LocalModels.AsNoTracking().OrderBy(m => m.Name).ToListAsync(ct);
        return models.Select(m => new
        {
            id = m.Id,
            m.Name,
            kind = ModelKindClassifier.Classify(m).ToString(),
            format = m.Format.ToString(),
            size_gb = m.FileSizeBytes is long b ? Math.Round(b / 1073741824.0, 2) : (double?)null,
            architecture = m.Architecture,
            parameters = m.ParameterSize,
            quantization = m.QuantizationLevel,
            trained_context = m.ContextLength,
            hf_repo = m.HfRepoId,
            status = m.Status.ToString(),
            path = m.FilePath,
        });
    }

    private async Task<object> ServersAsync(CancellationToken ct)
    {
        var servers = await _db.ServerInstances.AsNoTracking().Include(s => s.Agent).OrderBy(s => s.Name).ToListAsync(ct);
        var configs = await _db.BackendConfigs.AsNoTracking().Include(c => c.EngineBuild).ToDictionaryAsync(c => c.ServerInstanceId, ct);
        var presets = await _db.ModelPresets.AsNoTracking().Select(p => new { p.Id, p.Name, p.ServerInstanceId }).ToListAsync(ct);

        return servers.Select(s =>
        {
            configs.TryGetValue(s.Id, out var cfg);
            return new
            {
                id = s.Id,
                s.Name,
                engine = s.Engine.ToString(),
                status = s.Status.ToString(),
                healthy = s.IsHealthy,
                port = s.Port,
                agent = s.Agent?.Name,
                install = cfg?.EngineBuild?.Name,
                install_folder = cfg?.InstallFolderPath,
                gpu_backend = cfg?.GpuBackendType?.ToString(),
                memory_group = s.MemoryGroup,
                idle_unload_minutes = s.IdleUnloadMinutes,
                last_error = Trim(SecretRedactor.Redact(s.LastErrorMessage), 1000),
                last_error_time = s.LastErrorTime,
                active_preset = presets.FirstOrDefault(p => p.Id == s.ActivePresetId)?.Name,
                presets = presets.Where(p => p.ServerInstanceId == s.Id).Select(p => p.Name),
            };
        });
    }

    private async Task<object> PresetsAsync(CancellationToken ct)
    {
        var presets = await _db.ModelPresets.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
        var serverNames = await _db.ServerInstances.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var names = presets.ToDictionary(p => p.Id, p => p.Name);
        var mappings = await _db.ModelMappings.AsNoTracking().ToListAsync(ct);

        return presets.Select(p => new
        {
            id = p.Id,
            p.Name,
            server = serverNames.GetValueOrDefault(p.ServerInstanceId),
            model_id = p.ModelId,
            model_path = p.ModelPath,
            context_size = p.ContextSize,
            gpu_layers = p.GpuLayers,
            aliases = p.Aliases,
            hidden_from_model_list = p.HideFromModelList,
            model_mappings = mappings.Where(m => m.PresetId == p.Id).Select(m => m.Name),
            fallback = p.FallbackPresetId is Guid f ? names.GetValueOrDefault(f) : null,
            keep_loaded = p.KeepLoaded,
            memory_estimate_mb = p.MemoryEstimateMb,
        });
    }

    private async Task<object> PresetAsync(string nameOrId, CancellationToken ct)
    {
        var preset = await FindPresetAsync(nameOrId, ct);
        var vm = new PresetViewModel();
        PresetViewModelMapper.ToViewModel(preset, vm);

        var fields = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (field, prop) in ViewModelPatcher.Fields(typeof(PresetViewModel), [nameof(PresetViewModel.ServerInstanceId)]))
        {
            var value = prop.GetValue(vm);
            if (value is null || value is string { Length: 0 } || value is Dictionary<string, string> { Count: 0 })
                continue;
            fields[prop.Name] = value switch
            {
                _ when SecretRedactor.IsSecretName(prop.Name) => SecretRedactor.Mask,
                Dictionary<string, string> d => d.ToDictionary(kv => kv.Key, kv => SecretRedactor.IsSecretName(kv.Key) ? SecretRedactor.Mask : SecretRedactor.Redact(kv.Value)),
                string s => SecretRedactor.Redact(s),
                _ => value,
            };
        }

        var server = await _db.ServerInstances.AsNoTracking().FirstOrDefaultAsync(s => s.Id == preset.ServerInstanceId, ct);
        return new
        {
            id = preset.Id,
            server = server?.Name,
            engine = server?.Engine.ToString(),
            fields,
            note = "Fields left out are unset (the engine's default applies).",
        };
    }

    private static object PresetFields() => new
    {
        note = "Unset fields use the engine's own default. EngineSettings holds engine-specific keys (vLLM, TensorFold, Strata, stable-diffusion.cpp sections); read an existing preset of that engine with get_preset to see its keys.",
        fields = ViewModelPatcher.Fields(typeof(PresetViewModel), PresetExcluded)
            .Values.OrderBy(p => p.MetadataToken)
            .Select(p => new { name = p.Name, type = ViewModelPatcher.Describe(p.PropertyType) }),
    };

    private async Task<object> ServerLogsAsync(JsonElement input, CancellationToken ct)
    {
        var server = await FindServerAsync(Str(input, "server") ?? throw new ToolInputException("'server' is required."), ct);
        var count = Math.Clamp(Int(input, "lines") ?? 60, 1, 200);
        var logs = await _logs.GetLogsAsync(server.Id, count);
        return new
        {
            server = server.Name,
            status = server.Status.ToString(),
            last_error = SecretRedactor.Redact(server.LastErrorMessage),
            lines = logs.OrderBy(l => l.Timestamp).Select(l => $"{l.Timestamp:u} [{l.Level}] {Trim(SecretRedactor.Redact(l.Message), 2000)}"),
        };
    }

    private async Task<object> RequestErrorsAsync(JsonElement input, CancellationToken ct)
    {
        var limit = Math.Clamp(Int(input, "limit") ?? 15, 1, 50);
        var errors = await _db.ApiRequestLogs.AsNoTracking()
            .Where(l => l.StatusCode >= 400 || l.ErrorMessage != null)
            .OrderByDescending(l => l.Timestamp)
            .Take(limit)
            .Select(l => new { l.Timestamp, l.EndpointPath, l.ModelName, l.StatusCode, l.ErrorMessage })
            .ToListAsync(ct);
        return errors.Select(e => new
        {
            time = e.Timestamp,
            endpoint = e.EndpointPath,
            model = e.ModelName,
            status = e.StatusCode,
            error = Trim(SecretRedactor.Redact(e.ErrorMessage), 800),
        });
    }

    private object GatewaySettingsView()
    {
        var live = _liveSettings.CurrentValue;
        var routingPort = _startupSettings.RoutingPort > 0 ? _startupSettings.RoutingPort : _startupSettings.Port;
        return new
        {
            dashboard_port = _startupSettings.Port,
            api_port = routingPort,
            enabled_protocols = _startupSettings.EnabledProtocols.Length == 0 ? ["OpenAI", "Claude", "Ollama"] : _startupSettings.EnabledProtocols.Select(p => p.ToString()).ToArray(),
            require_api_key = live.RequireApiKey,
            max_queue_size = live.MaxQueueSize,
            queue_timeout_seconds = live.QueueTimeoutSeconds,
            default_parallel_slots = live.DefaultParallelSlots,
            context_aware_queuing = live.ContextAwareQueuing,
            backend_timeout_seconds = live.BackendTimeoutSeconds,
            request_logging = live.EnableRequestLogging,
            log_full_payloads = live.LogFullPayloads,
            request_log_retention_days = live.RequestLogRetentionDays,
            note = "Ports and enabled protocols are set in appsettings.json and need a restart; the rest is on the Settings page.",
        };
    }

    private async Task<object> SearchHfAsync(JsonElement input, CancellationToken ct)
    {
        var query = Str(input, "query") ?? throw new ToolInputException("'query' is required.");
        var format = Str(input, "format") is { } f
            ? Enum.TryParse<HfModelFormat>(f, ignoreCase: true, out var parsed) ? parsed : throw new ToolInputException("format must be gguf, safetensors or checkpoint.")
            : HfModelFormat.Gguf;
        var limit = Math.Clamp(Int(input, "limit") ?? 10, 1, 25);

        IReadOnlyList<HfModelSummary> results;
        try
        {
            results = await _hf.SearchModelsAsync(query, format, limit: limit, ct: ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ToolInputException($"Hugging Face search failed: {ex.Message}");
        }

        return new
        {
            format = format.ToString(),
            results = results.Select(r => new { repo = r.Id, r.Downloads, r.Likes }),
            note = "Download from Models → Hugging Face in the dashboard; the assistant can't download.",
        };
    }

    // ---------------------------------------------------------------- proposals

    private async Task<object> ProposePresetAsync(JsonElement input, CancellationToken ct)
    {
        if (!input.TryGetProperty("changes", out var changesEl) || changesEl.ValueKind != JsonValueKind.Object)
            throw new ToolInputException("'changes' must be an object of field → value.");
        var summary = Str(input, "summary") ?? "";
        var values = changesEl.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        if (values.Count == 0)
            throw new ToolInputException("'changes' is empty.");

        var vm = new PresetViewModel();
        Guid? targetId = null;
        if (Str(input, "preset") is { } presetRef)
        {
            var preset = await FindPresetAsync(presetRef, ct);
            PresetViewModelMapper.ToViewModel(preset, vm);
            targetId = preset.Id;
        }
        else
        {
            var server = await FindServerAsync(Str(input, "server") ?? throw new ToolInputException("Pass 'preset' to edit, or 'server' to create a new preset."), ct);
            if (!values.Keys.Any(k => k.Equals(nameof(PresetViewModel.Name), StringComparison.OrdinalIgnoreCase)))
                throw new ToolInputException("A new preset needs a Name in 'changes'.");
            values[nameof(PresetViewModel.ServerInstanceId)] = JsonSerializer.SerializeToElement(server.Id);
        }

        // ServerInstanceId is allowed only as the value set above, never from the model.
        var excluded = targetId is null ? PresetExcluded.Where(f => f != nameof(PresetViewModel.ServerInstanceId)) : PresetExcluded;
        var changes = ViewModelPatcher.Apply(vm, values, out var errors, excluded);
        var shown = changes.Where(c => c.Field != nameof(PresetViewModel.ServerInstanceId)).ToList();
        if (shown.Count == 0)
            throw new ToolInputException(errors.Count > 0 ? string.Join(" ", errors) + " Use describe_preset_fields for valid names." : "None of the values differ from the preset's current settings.");

        // Keep only what was accepted, so the form applies exactly the changes shown.
        var accepted = changes.Select(c => c.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stored = values.Where(kv => accepted.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var draft = _drafts.Add(AssistantDraftKind.Preset, targetId, stored, summary, shown);
        Proposals.Add(draft);
        return new
        {
            draft_id = draft.Id,
            url = ProposalUrl(draft),
            changes = shown,
            ignored = errors,
            note = ProposalNote(""),
        };
    }

    private async Task<object> ProposeServerAsync(JsonElement input, CancellationToken ct)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        void Map(string from, string to)
        {
            if (input.TryGetProperty(from, out var v) && v.ValueKind != JsonValueKind.Null)
                values[to] = v;
        }
        Map("name", nameof(ServerCreateViewModel.Name));
        Map("engine", nameof(ServerCreateViewModel.Engine));
        Map("engine_build_id", nameof(ServerCreateViewModel.EngineBuildId));
        Map("install_folder_path", nameof(ServerCreateViewModel.InstallFolderPath));
        Map("agent_id", nameof(ServerCreateViewModel.AgentId));
        Map("port", nameof(ServerCreateViewModel.Port));

        if (!values.TryGetValue(nameof(ServerCreateViewModel.Engine), out var engineEl)
            || !Enum.TryParse<ServerEngine>(engineEl.GetString(), ignoreCase: true, out var engine)
            || _engines.Get(engine) is null)
            throw new ToolInputException("'engine' must be one of: " + string.Join(", ", _engines.All.Select(e => e.Engine)));
        values[nameof(ServerCreateViewModel.Engine)] = JsonSerializer.SerializeToElement(engine.ToString());

        if (values.TryGetValue(nameof(ServerCreateViewModel.EngineBuildId), out var buildEl))
        {
            if (!Guid.TryParse(buildEl.GetString(), out var buildId)
                || await _db.EngineBuilds.AsNoTracking().FirstOrDefaultAsync(b => b.Id == buildId, ct) is not { } build)
                throw new ToolInputException("engine_build_id doesn't match an install. Use list_engine_installs.");
            if (build.Engine != engine)
                throw new ToolInputException($"That install is {build.Engine}, not {engine}.");
            if (build.Status != EngineBuildStatus.Ready)
                throw new ToolInputException($"That install isn't ready ({build.Status}).");
        }

        var vm = new ServerCreateViewModel();
        var changes = ViewModelPatcher.Apply(vm, values, out var errors);
        if (errors.Count > 0)
            throw new ToolInputException(string.Join(" ", errors));

        var draft = _drafts.Add(AssistantDraftKind.Server, null, values, Str(input, "summary") ?? "", changes);
        Proposals.Add(draft);
        return new
        {
            draft_id = draft.Id,
            url = ProposalUrl(draft),
            changes,
            note = ProposalNote(" A preset can be proposed for it once the user has created it."),
        };
    }

    // ---------------------------------------------------------------- helpers

    private async Task<ModelPreset> FindPresetAsync(string nameOrId, CancellationToken ct)
    {
        var all = await _db.ModelPresets.AsNoTracking().ToListAsync(ct);
        return (Guid.TryParse(nameOrId, out var id) ? all.FirstOrDefault(p => p.Id == id) : null)
            ?? all.FirstOrDefault(p => p.Name.Equals(nameOrId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolInputException($"No preset named '{nameOrId}'. Presets: {string.Join(", ", all.Select(p => p.Name))}");
    }

    private async Task<ServerInstance> FindServerAsync(string nameOrId, CancellationToken ct)
    {
        var all = await _db.ServerInstances.AsNoTracking().ToListAsync(ct);
        return (Guid.TryParse(nameOrId, out var id) ? all.FirstOrDefault(s => s.Id == id) : null)
            ?? all.FirstOrDefault(s => s.Name.Equals(nameOrId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolInputException($"No server named '{nameOrId}'. Servers: {string.Join(", ", all.Select(s => s.Name))}");
    }

    private static string? Str(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim()
            : null;

    private static int? Int(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
            return i;
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s) ? s : null;
    }

    private static string? Trim(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";

    private static AssistantToolDefinition Tool(string name, string description, params (string Name, string Type, string Description, bool Required)[] parameters)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var p in parameters)
        {
            props[p.Name] = p.Type == "object"
                ? new JsonObject { ["type"] = "object", ["description"] = p.Description, ["additionalProperties"] = true }
                : new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            if (p.Required)
                required.Add(p.Name);
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0)
            schema["required"] = required;
        return new AssistantToolDefinition(name, description, schema);
    }

    private sealed class ToolInputException(string message) : Exception(message);
}
