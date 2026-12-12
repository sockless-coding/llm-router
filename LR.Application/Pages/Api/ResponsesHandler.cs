using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Models.OpenAI;
using LR.Core.Models.OpenAI.Responses;
using LR.Core.Services;

namespace LR.Application.Pages.Api;

/// <summary>
/// OpenAI Responses API handler. Maps POST/GET/DELETE /v1/responses[/{id}] and
/// POST /v1/responses/{id}/cancel. llama.cpp only speaks the Chat Completions shape, so every
/// request here is translated into a <see cref="ChatCompletionRequest"/> under the hood (reusing
/// the same RouteRequest/IBackendProvider plumbing as <see cref="OpenAiHandler"/>) and the
/// backend's reply is translated back into Responses API output items.
///
/// Kept separate from <see cref="OpenAiHandler"/>: different request/response DTOs, a different
/// SSE event vocabulary, and a persistence model (<see cref="StoredResponse"/>) that Chat
/// Completions has no equivalent of.
///
/// Not supported (llama.cpp/local-router non-goals): OpenAI built-in tools (web_search,
/// file_search, code_interpreter, computer_use, image_generation, mcp) — only "function" tools
/// work; the Conversations API; `include` selectors; true SSE stream resumption via
/// `starting_after`; reasoning "summary" synthesis (only raw reasoning_content pass-through).
/// </summary>
public class ResponsesHandler
{
    private static readonly JsonSerializerOptions BackendJsonOpts = new() { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly HashSet<string> TerminalStatuses = new() { "completed", "failed", "cancelled", "incomplete" };

    private readonly ILogger<ResponsesHandler> _logger;
    private readonly IServerManager _serverManager;
    private readonly IPresetManager _presetManager;
    private readonly IRoutingEngine _routingEngine;
    private readonly IRequestQueueService _queue;
    private readonly IStatisticsService _statisticsService;
    private readonly IApiRequestLogger _requestLogger;
    private readonly GatewaySettings _gatewaySettings;
    private readonly LRDbContext _db;
    private readonly ResponseChainBuilder _chainBuilder;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBackgroundResponseRegistry _registry;
    private readonly IApiKeyRequestContext _apiKeyContext;

    public ResponsesHandler(
        ILogger<ResponsesHandler> logger,
        IServerManager serverManager,
        IPresetManager presetManager,
        IRoutingEngine routingEngine,
        IRequestQueueService queue,
        IStatisticsService statisticsService,
        IApiRequestLogger requestLogger,
        GatewaySettings gatewaySettings,
        LRDbContext db,
        ResponseChainBuilder chainBuilder,
        IServiceScopeFactory scopeFactory,
        IBackgroundResponseRegistry registry,
        IApiKeyRequestContext apiKeyContext)
    {
        _logger = logger;
        _serverManager = serverManager;
        _presetManager = presetManager;
        _routingEngine = routingEngine;
        _queue = queue;
        _statisticsService = statisticsService;
        _requestLogger = requestLogger;
        _gatewaySettings = gatewaySettings;
        _db = db;
        _chainBuilder = chainBuilder;
        _scopeFactory = scopeFactory;
        _registry = registry;
        _apiKeyContext = apiKeyContext;
    }

    public async Task<IResult> HandleCreateAsync(HttpRequest httpRequest, HttpResponse httpResponse, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(httpRequest.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);

        ResponseCreateRequest? request;
        try { request = JsonSerializer.Deserialize<ResponseCreateRequest>(body); }
        catch (JsonException ex) { return Results.BadRequest(new { error = new { message = $"Invalid JSON: {ex.Message}" } }); }

        if (request is null || string.IsNullOrEmpty(request.Model))
            return Results.BadRequest(new { error = new { message = "`model` is required." } });

        if (request.Input.Any(i => i.Kind == ResponseInputItemKind.Unsupported))
            return Results.BadRequest(new { error = new { message = "One or more `input` items use an unsupported type. Only message, function_call, and function_call_output items are supported." } });

        if (request.Tools is { Count: > 0 } && request.Tools.Any(t => t.Type != "function"))
            return Results.BadRequest(new { error = new { message = "Only \"function\" tools are supported on a llama.cpp backend (built-in tools like web_search are not available)." } });

        bool store = request.Store ?? true;
        if (request.Background && !store)
            return Results.BadRequest(new { error = new { message = "`background: true` requires `store: true` — a background response can only be polled/cancelled if it's persisted." } });

        var responseId = $"resp_{Guid.NewGuid():N}";
        var createdAt = DateTimeOffset.UtcNow;

        Guid logId = Guid.Empty;
        try { logId = await _requestLogger.LogIncomingAsync(ApiProtocol.OpenAI, "/v1/responses", body, request.Model); } catch { /* logging failure shouldn't block the request */ }

        List<ChatMessage> messages;
        try { messages = await _chainBuilder.BuildMessagesAsync(request.PreviousResponseId, request.Instructions, request.Input, cancellationToken); }
        catch (Exception ex) { return Results.BadRequest(new { error = new { message = ex.Message } }); }

        if (messages.Count == 0)
            return Results.BadRequest(new { error = new { message = "`input` (or a valid `previous_response_id` conversation) is required." } });

        var preset = _presetManager.FindByModelName(request.Model);

        // Reject models this API key isn't scoped to before touching the routing engine —
        // RoutingEngine's round-robin fallback would otherwise happily route an unresolved
        // model name to any healthy server, silently bypassing the scoping.
        if (preset is not null && !_apiKeyContext.IsModelAllowed(preset.Id))
            return Results.Json(new { error = new { message = $"Model '{request.Model}' is not accessible with this API key." } }, statusCode: 403);

        // Background + non-streaming: fire-and-forget, return "queued" immediately so the caller
        // can poll GET /v1/responses/{id} or cancel it — llama.cpp itself is always synchronous
        // per-request, so this is emulated entirely in the router.
        if (request.Background && !request.Stream)
        {
            _db.StoredResponses.Add(BuildStoredResponseRow(responseId, createdAt, request, "queued"));
            await _db.SaveChangesAsync(cancellationToken);

            var bgChatRequest = BuildChatCompletionRequest(request, messages, stream: false);
            var bgRouteRequest = BuildRouteRequest(request.Model, preset?.Id, bgChatRequest);

            var cts = new CancellationTokenSource();
            if (_gatewaySettings.BackendTimeoutSeconds > 0)
                cts.CancelAfter(TimeSpan.FromSeconds(_gatewaySettings.BackendTimeoutSeconds));
            _registry.Register(responseId, cts);

            _ = Task.Run(() => ProcessBackgroundAsync(responseId, bgRouteRequest, cts), CancellationToken.None);

            return Results.Json(BuildResponseObject(responseId, createdAt, request, "queued", new List<ResponseOutputItem>(), null), statusCode: 200);
        }

        var chatRequest = BuildChatCompletionRequest(request, messages, stream: request.Stream);
        var routeRequest = BuildRouteRequest(request.Model, preset?.Id, chatRequest);

        if (logId != Guid.Empty) { try { await _requestLogger.LogTranslatedPayloadAsync(logId, routeRequest.Payload); } catch { } }

        // Linked to the client's token so a client disconnect aborts the in-flight call to
        // llama.cpp immediately, plus an independent backend timeout so a hung backend still
        // gets cut off even while the client stays connected. (Not used for request.Background
        // == true — that path is intentionally decoupled from this request's lifetime; see the
        // separate CancellationTokenSource registered with _registry above.)
        using var backendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_gatewaySettings.BackendTimeoutSeconds > 0)
            backendCts.CancelAfter(TimeSpan.FromSeconds(_gatewaySettings.BackendTimeoutSeconds));
        var backendToken = backendCts.Token;

        // The decision holds a reserved parallel-request slot on the chosen server; `using`
        // releases it when this method returns (after the response is built or the streaming
        // handler completes). A null decision means every candidate is busy/starting — queue below.
        using var decision = await _routingEngine.RouteAsync(routeRequest, cancellationToken);
        var server = decision?.Server;

        if (server is not null && request.Stream)
        {
            // background + stream: processed inline (no true reconnect/replay support — out of
            // scope), but still registered for /cancel and persisted up front so GET works
            // concurrently and after the fact.
            if (request.Background) _registry.Register(responseId, backendCts);
            return await HandleStreamingAsync(httpResponse, server, routeRequest, request, responseId, createdAt, preset, store, logId, backendToken, cancellationToken);
        }

        if (server is not null)
        {
            RouteResponse routeResponse;
            try
            {
                routeResponse = await ProcessOnServerAsync(server, routeRequest, preset, logId, backendToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var clientMessage = BackendErrorClassifier.ToClientMessage(ex);
                _logger.LogWarning(ex, "Non-streaming response failed for model {Model} on server {Server}", request.Model, server.Name);
                if (store)
                {
                    // No row exists yet for this synchronous request (unlike the background path,
                    // which persists a "queued" row up front) — add the failed row directly rather
                    // than trying to update one that isn't there.
                    try
                    {
                        var failedRow = BuildStoredResponseRow(responseId, createdAt, request, "failed");
                        failedRow.ErrorMessage = clientMessage;
                        _db.StoredResponses.Add(failedRow);
                        await _db.SaveChangesAsync(CancellationToken.None);
                    }
                    catch { }
                }
                if (logId != Guid.Empty) { try { await _requestLogger.LogErrorAsync(logId, clientMessage); } catch { } }

                var failedResponse = BuildResponseObject(responseId, createdAt, request, "failed", new List<ResponseOutputItem>(), null);
                failedResponse.Error = new ResponseError
                {
                    Code = BackendErrorClassifier.IsContextExceeded(ex) ? "context_length_exceeded" : "server_error",
                    Message = clientMessage
                };
                return Results.Json(failedResponse, statusCode: BackendErrorClassifier.IsContextExceeded(ex) ? 400 : 502);
            }

            var outputItems = BuildOutputItems(routeResponse);
            if (store)
            {
                _db.StoredResponses.Add(BuildStoredResponseRow(responseId, createdAt, request, "completed", outputItems, routeResponse));
                await _db.SaveChangesAsync(cancellationToken);
            }
            return Results.Json(BuildResponseObject(responseId, createdAt, request, "completed", outputItems, BuildUsage(routeResponse)));
        }

        // No server immediately available — queue, mirroring OpenAiHandler/ClaudeHandler. This
        // blocks until a response is ready even if `stream`/`background` was requested, same as
        // the existing protocol handlers do today.
        var queuedRouteResponse = await _queue.EnqueueAsync(routeRequest, backendToken);
        var queuedOutputItems = BuildOutputItems(queuedRouteResponse);
        if (store)
        {
            _db.StoredResponses.Add(BuildStoredResponseRow(responseId, createdAt, request, "completed", queuedOutputItems, queuedRouteResponse));
            await _db.SaveChangesAsync(cancellationToken);
        }
        if (logId != Guid.Empty)
        {
            try { await _requestLogger.LogCompletionAsync(logId, null, preset, queuedRouteResponse, 200, "Queued (Responses API)", false, true); } catch { }
        }
        return Results.Json(BuildResponseObject(responseId, createdAt, request, "completed", queuedOutputItems, BuildUsage(queuedRouteResponse)));
    }

    public async Task<IResult> HandleRetrieveAsync(string id, CancellationToken cancellationToken)
    {
        var row = await _db.StoredResponses.FindAsync(new object?[] { id }, cancellationToken);
        if (row is null) return Results.NotFound(new { error = new { message = $"No response found with id '{id}'." } });
        return Results.Json(RehydrateResponseObject(row));
    }

    public async Task<IResult> HandleDeleteAsync(string id, CancellationToken cancellationToken)
    {
        var row = await _db.StoredResponses.FindAsync(new object?[] { id }, cancellationToken);
        if (row is null) return Results.NotFound(new { error = new { message = $"No response found with id '{id}'." } });

        _db.StoredResponses.Remove(row);
        await _db.SaveChangesAsync(cancellationToken);
        return Results.Json(new { id, @object = "response.deleted", deleted = true });
    }

    public async Task<IResult> HandleCancelAsync(string id, CancellationToken cancellationToken)
    {
        var cancelled = _registry.TryCancel(id);
        var row = await _db.StoredResponses.FindAsync(new object?[] { id }, cancellationToken);

        if (!cancelled && (row is null || TerminalStatuses.Contains(row.Status)))
            return Results.NotFound(new { error = new { message = $"No in-flight background response found with id '{id}'." } });

        if (row is not null && !TerminalStatuses.Contains(row.Status))
        {
            row.Status = "cancelled";
            await _db.SaveChangesAsync(cancellationToken);
        }

        return row is null ? Results.Json(new { id, status = "cancelled" }) : Results.Json(RehydrateResponseObject(row));
    }

    /// <summary>
    /// Runs a background (async) response to completion in its own DI scope — the HTTP request
    /// that started it (and its scoped services) is long gone by the time this finishes.
    /// </summary>
    private async Task ProcessBackgroundAsync(string responseId, RouteRequest routeRequest, CancellationTokenSource cts)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        try
        {
            await UpdateStatusIfNotTerminalAsync(db, responseId, "in_progress", null, CancellationToken.None);

            var routingEngine = scope.ServiceProvider.GetRequiredService<IRoutingEngine>();
            var serverManager = scope.ServiceProvider.GetRequiredService<IServerManager>();
            var statisticsService = scope.ServiceProvider.GetRequiredService<IStatisticsService>();
            var presetManager = scope.ServiceProvider.GetRequiredService<IPresetManager>();

            using var decision = await routingEngine.RouteAsync(routeRequest, cts.Token);
            var server = decision?.Server;
            RouteResponse? routeResponse;
            if (server is not null)
            {
                var provider = serverManager.GetProvider(server.Id);
                if (provider is null) throw new InvalidOperationException($"No backend provider registered for instance {server.Name}");

                routeResponse = await provider.SendRequestAsync(routeRequest.Payload, routeRequest.Protocol, cts.Token);
                if (routeResponse is null) throw new InvalidOperationException("Backend returned no response.");

                try
                {
                    var preset = routeRequest.PresetId.HasValue ? presetManager.GetById(routeRequest.PresetId.Value) : null;
                    await statisticsService.RecordRequestAsync(server, preset, routeResponse, routeRequest.ApiKeyId);
                }
                catch { /* stats recording failure shouldn't fail the background job */ }
            }
            else
            {
                var queueService = scope.ServiceProvider.GetRequiredService<IRequestQueueService>();
                routeResponse = await queueService.EnqueueAsync(routeRequest, cts.Token);
            }

            var outputItems = BuildOutputItems(routeResponse);
            await PersistCompletedAsync(db, responseId, routeResponse, outputItems, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await UpdateStatusIfNotTerminalAsync(db, responseId, "cancelled", null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background response {ResponseId} failed", responseId);
            await UpdateStatusIfNotTerminalAsync(db, responseId, "failed", ex.Message, CancellationToken.None);
        }
        finally
        {
            _registry.Remove(responseId);
        }
    }

    private async Task<IResult> HandleStreamingAsync(
        HttpResponse httpResponse, ServerInstance server, RouteRequest routeRequest, ResponseCreateRequest request,
        string responseId, DateTimeOffset createdAt, ModelPreset? preset, bool store, Guid logId,
        CancellationToken backendToken, CancellationToken clientToken)
    {
        var provider = _serverManager.GetProvider(server.Id);
        if (provider is null)
            return Results.Problem($"No backend provider registered for instance {server.Name}", statusCode: 503);

        httpResponse.StatusCode = 200;
        httpResponse.Headers.ContentType = "text/event-stream";
        httpResponse.Headers.CacheControl = "no-cache";
        var bodyWriter = httpResponse.BodyWriter;
        int seq = 0;

        if (store)
        {
            _db.StoredResponses.Add(BuildStoredResponseRow(responseId, createdAt, request, "in_progress"));
            await _db.SaveChangesAsync(clientToken);
        }

        var startingSnapshot = BuildResponseObject(responseId, createdAt, request, "in_progress", new List<ResponseOutputItem>(), null);
        await WriteEventAsync(bodyWriter, new ResponseStreamEvent { Type = "response.created", SequenceNumber = seq++, Response = startingSnapshot }, clientToken);
        await WriteEventAsync(bodyWriter, new ResponseStreamEvent { Type = "response.in_progress", SequenceNumber = seq++, Response = startingSnapshot }, clientToken);

        // Every item gets its id and output_index when it's opened (output_item.added), and the
        // closing events (output_item.done, response.completed) must reuse exactly those, or
        // spec-following clients treat the closing item as a brand-new one (issue #18).
        var messageItemId = $"msg_{Guid.NewGuid():N}";
        var reasoningItemId = $"rs_{Guid.NewGuid():N}";
        int nextOutputIndex = 0;
        int? reasoningOutputIndex = null;
        int? messageOutputIndex = null;
        bool messageItemOpened = false;
        bool reasoningItemOpened = false;
        var toolItems = new Dictionary<int, StreamedToolCallItem>(); // keyed by the backend's tool-call index
        var textSoFar = new StringBuilder();
        var reasoningSoFar = new StringBuilder();
        RouteResponse? finalRouteResponse = null;

        try
        {
            // Note: no early "if backendToken.IsCancellationRequested break" guard here — once
            // cancelled (client disconnect or backend timeout), the provider stops reading from
            // llama.cpp and yields exactly one more chunk: a synthetic final chunk carrying
            // whatever partial content/stats it captured. Breaking before that chunk is
            // processed would discard it and leave finalRouteResponse unset.
            await foreach (var chunk in provider.SendStreamRequestAsync(routeRequest.Payload, routeRequest.Protocol, backendToken))
            {
                if (chunk.IsFinal && chunk.Response is not null)
                {
                    finalRouteResponse = chunk.Response;
                    break;
                }

                if (!string.IsNullOrEmpty(chunk.ReasoningContentDelta))
                {
                    if (!reasoningItemOpened)
                    {
                        reasoningItemOpened = true;
                        reasoningOutputIndex = nextOutputIndex++;
                        await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                        {
                            Type = "response.output_item.added",
                            SequenceNumber = seq++,
                            OutputIndex = reasoningOutputIndex,
                            Item = new ResponseOutputItem { Id = reasoningItemId, Type = "reasoning" }
                        }, clientToken);
                    }
                    reasoningSoFar.Append(chunk.ReasoningContentDelta);
                    await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                    {
                        Type = "response.reasoning_text.delta",
                        SequenceNumber = seq++,
                        ItemId = reasoningItemId,
                        OutputIndex = reasoningOutputIndex,
                        ContentIndex = 0,
                        Delta = chunk.ReasoningContentDelta
                    }, clientToken);
                }

                if (!string.IsNullOrEmpty(chunk.TextDelta))
                {
                    if (!messageItemOpened)
                    {
                        messageItemOpened = true;
                        messageOutputIndex = nextOutputIndex++;
                        await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                        {
                            Type = "response.output_item.added",
                            SequenceNumber = seq++,
                            OutputIndex = messageOutputIndex,
                            Item = new ResponseOutputItem { Id = messageItemId, Type = "message", Role = "assistant" }
                        }, clientToken);
                    }
                    textSoFar.Append(chunk.TextDelta);
                    await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                    {
                        Type = "response.output_text.delta",
                        SequenceNumber = seq++,
                        ItemId = messageItemId,
                        OutputIndex = messageOutputIndex,
                        ContentIndex = 0,
                        Delta = chunk.TextDelta
                    }, clientToken);
                }

                if (chunk.ToolCallDeltas is { Count: > 0 })
                {
                    foreach (var delta in chunk.ToolCallDeltas)
                    {
                        int toolKey = delta.Index ?? 0;
                        if (!toolItems.TryGetValue(toolKey, out var toolItem))
                        {
                            toolItem = new StreamedToolCallItem($"fc_{Guid.NewGuid():N}", nextOutputIndex++)
                            {
                                CallId = delta.Id ?? string.Empty,
                                Name = delta.Function.Name ?? string.Empty
                            };
                            toolItems[toolKey] = toolItem;
                            await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                            {
                                Type = "response.output_item.added",
                                SequenceNumber = seq++,
                                OutputIndex = toolItem.OutputIndex,
                                Item = new ResponseOutputItem
                                {
                                    Id = toolItem.ItemId,
                                    Type = "function_call",
                                    Status = "in_progress",
                                    CallId = toolItem.CallId,
                                    Name = toolItem.Name,
                                    Arguments = string.Empty
                                }
                            }, clientToken);
                        }
                        else
                        {
                            if (string.IsNullOrEmpty(toolItem.CallId) && !string.IsNullOrEmpty(delta.Id)) toolItem.CallId = delta.Id;
                            if (string.IsNullOrEmpty(toolItem.Name) && !string.IsNullOrEmpty(delta.Function.Name)) toolItem.Name = delta.Function.Name;
                        }

                        if (string.IsNullOrEmpty(delta.Function.Arguments))
                            continue;

                        toolItem.Arguments.Append(delta.Function.Arguments);
                        await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                        {
                            Type = "response.function_call_arguments.delta",
                            SequenceNumber = seq++,
                            ItemId = toolItem.ItemId,
                            OutputIndex = toolItem.OutputIndex,
                            Delta = delta.Function.Arguments
                        }, clientToken);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The stream already started with a 200 status and SSE headers, so a mid-stream
            // backend failure (e.g. llama.cpp's context-exceeded error) can't become a proper
            // HTTP error response — surface it as a "response.failed" event instead of letting
            // the exception propagate and just sever the connection.
            var clientMessage = BackendErrorClassifier.ToClientMessage(ex);
            _logger.LogWarning(ex, "Streaming response {ResponseId} failed", responseId);

            if (store) { try { await UpdateStatusIfNotTerminalAsync(_db, responseId, "failed", clientMessage, CancellationToken.None); } catch { } }
            _registry.Remove(responseId);

            try
            {
                var failedResponse = BuildResponseObject(responseId, createdAt, request, "failed", new List<ResponseOutputItem>(), null);
                failedResponse.Error = new ResponseError
                {
                    Code = BackendErrorClassifier.IsContextExceeded(ex) ? "context_length_exceeded" : "server_error",
                    Message = clientMessage
                };
                await WriteEventAsync(bodyWriter, new ResponseStreamEvent { Type = "response.failed", SequenceNumber = seq++, Response = failedResponse }, clientToken);
            }
            catch (OperationCanceledException) { }

            if (logId != Guid.Empty) { try { await _requestLogger.LogErrorAsync(logId, clientMessage); } catch { } }

            return Results.Empty;
        }

        // Best-effort from here on — the client may already be gone (that's the same disconnect
        // that just cancelled the backend call above). Don't let a failed write skip persistence,
        // stats recording, or logging below.
        try
        {
            if (reasoningItemOpened)
            {
                await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                {
                    Type = "response.reasoning_text.done", SequenceNumber = seq++, ItemId = reasoningItemId, OutputIndex = reasoningOutputIndex, ContentIndex = 0, Text = reasoningSoFar.ToString()
                }, clientToken);
            }
            if (messageItemOpened)
            {
                await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                {
                    Type = "response.output_text.done", SequenceNumber = seq++, ItemId = messageItemId, OutputIndex = messageOutputIndex, ContentIndex = 0, Text = textSoFar.ToString()
                }, clientToken);
            }
            foreach (var toolItem in toolItems.Values.OrderBy(t => t.OutputIndex))
            {
                await WriteEventAsync(bodyWriter, new ResponseStreamEvent
                {
                    Type = "response.function_call_arguments.done", SequenceNumber = seq++, ItemId = toolItem.ItemId, OutputIndex = toolItem.OutputIndex, Arguments = toolItem.Arguments.ToString()
                }, clientToken);
            }
        }
        catch (OperationCanceledException) { }

        var routeResponse = finalRouteResponse ?? new RouteResponse { Payload = textSoFar.ToString(), ReasoningContent = reasoningSoFar.Length > 0 ? reasoningSoFar.ToString() : null };
        var finalItems = ReconcileStreamedOutputItems(
            BuildOutputItems(routeResponse),
            reasoningOutputIndex is int ri ? (reasoningItemId, ri, reasoningSoFar.ToString()) : null,
            messageOutputIndex is int mi ? (messageItemId, mi, textSoFar.ToString()) : null,
            toolItems.Values.OrderBy(t => t.OutputIndex).ToList(),
            nextOutputIndex);
        var outputItems = finalItems.Select(f => f.Item).ToList();
        var usage = BuildUsage(routeResponse);

        try
        {
            foreach (var (outputIndex, item, wasOpened) in finalItems)
            {
                // Items only present in the final response (never streamed) still need an
                // output_item.added so the client has something for the .done to close.
                if (!wasOpened)
                    await WriteEventAsync(bodyWriter, new ResponseStreamEvent { Type = "response.output_item.added", SequenceNumber = seq++, OutputIndex = outputIndex, Item = item }, clientToken);
                await WriteEventAsync(bodyWriter, new ResponseStreamEvent { Type = "response.output_item.done", SequenceNumber = seq++, OutputIndex = outputIndex, Item = item }, clientToken);
            }

            var completedResponse = BuildResponseObject(responseId, createdAt, request, "completed", outputItems, usage);
            await WriteEventAsync(bodyWriter, new ResponseStreamEvent { Type = "response.completed", SequenceNumber = seq++, Response = completedResponse }, clientToken);
        }
        catch (OperationCanceledException) { }

        if (store) await PersistCompletedAsync(_db, responseId, routeResponse, outputItems, CancellationToken.None);
        if (request.Background) _registry.Remove(responseId);

        try
        {
            var presetIdForStats = routeRequest.PresetId ?? server.ActivePresetId;
            var presetForStats = presetIdForStats.HasValue ? _presetManager.GetById(presetIdForStats.Value) : null;
            await _statisticsService.RecordRequestAsync(server, presetForStats, routeResponse, routeRequest.ApiKeyId);
        }
        catch { /* stats recording failure shouldn't block the response */ }

        if (logId != Guid.Empty)
        {
            try { await _requestLogger.LogCompletionAsync(logId, server, preset, routeResponse, 200, $"Streamed (Responses API) {routeResponse.GeneratedTokenCount} tokens", true, false); } catch { }
        }

        return Results.Empty;
    }

    private async Task<RouteResponse> ProcessOnServerAsync(ServerInstance server, RouteRequest routeRequest, ModelPreset? preset, Guid logId, CancellationToken cancellationToken)
    {
        var provider = _serverManager.GetProvider(server.Id);
        if (provider is null)
            throw new InvalidOperationException($"No backend provider registered for instance {server.Name}");

        var response = await provider.SendRequestAsync(routeRequest.Payload, routeRequest.Protocol, cancellationToken);
        if (response is null)
            throw new InvalidOperationException($"Backend returned no response from server {server.Name}");

        try { await _statisticsService.RecordRequestAsync(server, preset, response, routeRequest.ApiKeyId); } catch { }

        if (logId != Guid.Empty)
        {
            try { await _requestLogger.LogCompletionAsync(logId, server, preset, response, 200, $"Non-streaming (Responses API): {response.GeneratedTokenCount} tokens", false, false); } catch { }
        }

        return response;
    }

    private static async Task WriteEventAsync(PipeWriter bodyWriter, ResponseStreamEvent evt, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(evt);
        var frame = $"event: {evt.Type}\ndata: {json}\n\n";
        await bodyWriter.WriteAsync(Encoding.UTF8.GetBytes(frame), ct);
        await bodyWriter.FlushAsync(ct);
    }

    private static async Task<StoredResponse?> UpdateStatusIfNotTerminalAsync(LRDbContext db, string responseId, string status, string? errorMessage, CancellationToken ct)
    {
        var row = await db.StoredResponses.FindAsync(new object?[] { responseId }, ct);
        if (row is null || TerminalStatuses.Contains(row.Status)) return row;
        row.Status = status;
        if (errorMessage is not null) row.ErrorMessage = errorMessage;
        await db.SaveChangesAsync(ct);
        return row;
    }

    private static async Task PersistCompletedAsync(LRDbContext db, string responseId, RouteResponse routeResponse, List<ResponseOutputItem> outputItems, CancellationToken ct)
    {
        var row = await db.StoredResponses.FindAsync(new object?[] { responseId }, ct);
        if (row is null || TerminalStatuses.Contains(row.Status)) return; // store:false, or already cancelled/failed by a race
        row.Status = "completed";
        row.OwnOutputItemsJson = ResponseChainBuilder.SerializeOutputItems(outputItems);
        row.InputTokens = routeResponse.PromptTokensProcessed;
        row.OutputTokens = routeResponse.GeneratedTokenCount;
        await db.SaveChangesAsync(ct);
    }

    private static StoredResponse BuildStoredResponseRow(
        string id, DateTimeOffset createdAt, ResponseCreateRequest request, string status,
        List<ResponseOutputItem>? outputItems = null, RouteResponse? routeResponse = null) => new()
    {
        Id = id,
        CreatedAt = createdAt,
        PreviousResponseId = request.PreviousResponseId,
        Model = request.Model,
        Instructions = request.Instructions,
        OwnInputItemsJson = ResponseChainBuilder.SerializeInputItems(request.Input),
        OwnOutputItemsJson = outputItems is null ? "[]" : ResponseChainBuilder.SerializeOutputItems(outputItems),
        Status = status,
        Store = true,
        Background = request.Background,
        InputTokens = routeResponse?.PromptTokensProcessed ?? 0,
        OutputTokens = routeResponse?.GeneratedTokenCount ?? 0,
        ToolsJson = request.Tools is null ? null : JsonSerializer.Serialize(request.Tools),
        ToolChoiceJson = request.ToolChoice is null ? null : JsonSerializer.Serialize(request.ToolChoice),
        MetadataJson = request.Metadata is null ? null : JsonSerializer.Serialize(request.Metadata)
    };

    private ResponseObject RehydrateResponseObject(StoredResponse row) => new()
    {
        Id = row.Id,
        CreatedAt = row.CreatedAt.ToUnixTimeSeconds(),
        Status = row.Status,
        Error = row.ErrorMessage is null ? null : new ResponseError { Code = "server_error", Message = row.ErrorMessage },
        Instructions = row.Instructions,
        Model = row.Model,
        Output = ResponseChainBuilder.DeserializeOutputItems(row.OwnOutputItemsJson),
        Usage = new ResponseUsage { InputTokens = row.InputTokens, OutputTokens = row.OutputTokens, TotalTokens = row.InputTokens + row.OutputTokens },
        PreviousResponseId = row.PreviousResponseId,
        Store = row.Store,
        Background = row.Background,
        Tools = row.ToolsJson is null ? new List<ResponseTool>() : JsonSerializer.Deserialize<List<ResponseTool>>(row.ToolsJson) ?? new List<ResponseTool>(),
        ToolChoice = row.ToolChoiceJson is null ? null : JsonSerializer.Deserialize<ChatToolChoice>(row.ToolChoiceJson),
        Metadata = row.MetadataJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(row.MetadataJson)
    };

    private static List<ResponseOutputItem> BuildOutputItems(RouteResponse response)
    {
        var items = new List<ResponseOutputItem>();

        if (!string.IsNullOrEmpty(response.ReasoningContent))
        {
            items.Add(new ResponseOutputItem
            {
                Id = $"rs_{Guid.NewGuid():N}",
                Type = "reasoning",
                Content = new List<ResponseOutputContentPart> { new() { Type = "reasoning_text", Text = response.ReasoningContent } }
            });
        }

        if (!string.IsNullOrEmpty(response.Payload))
        {
            items.Add(new ResponseOutputItem
            {
                Id = $"msg_{Guid.NewGuid():N}",
                Type = "message",
                Role = "assistant",
                Status = "completed",
                Content = new List<ResponseOutputContentPart> { new() { Type = "output_text", Text = response.Payload } }
            });
        }

        if (response.ToolCalls is { Count: > 0 })
        {
            foreach (var call in response.ToolCalls)
            {
                items.Add(new ResponseOutputItem
                {
                    Id = $"fc_{Guid.NewGuid():N}",
                    Type = "function_call",
                    Status = "completed",
                    CallId = call.Id,
                    Name = call.Function.Name,
                    Arguments = call.Function.Arguments
                });
            }
        }

        return items;
    }

    /// <summary>
    /// State of a function_call output item opened during streaming.
    /// </summary>
    private sealed class StreamedToolCallItem(string itemId, int outputIndex)
    {
        public string ItemId { get; } = itemId;
        public int OutputIndex { get; } = outputIndex;
        public string CallId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
    }

    /// <summary>
    /// Gives the final output items (built from the backend's final response) the ids and
    /// output indexes the stream already announced via output_item.added, so the closing
    /// output_item.done and response.completed refer to the same items. Items the final
    /// response has but the stream never opened get fresh indexes after the streamed ones;
    /// items the stream opened but the final response lacks are rebuilt from streamed state
    /// so every output_item.added still gets a matching output_item.done.
    /// Returns the items ordered by output index.
    /// </summary>
    private static List<(int OutputIndex, ResponseOutputItem Item, bool WasOpened)> ReconcileStreamedOutputItems(
        List<ResponseOutputItem> builtItems,
        (string Id, int OutputIndex, string Text)? streamedReasoning,
        (string Id, int OutputIndex, string Text)? streamedMessage,
        List<StreamedToolCallItem> streamedTools,
        int nextOutputIndex)
    {
        var result = new List<(int OutputIndex, ResponseOutputItem Item, bool WasOpened)>();
        bool reasoningUsed = false, messageUsed = false;
        var usedTools = new HashSet<StreamedToolCallItem>();

        foreach (var item in builtItems)
        {
            int? index = null;
            switch (item.Type)
            {
                case "reasoning" when streamedReasoning is { } r && !reasoningUsed:
                    item.Id = r.Id; index = r.OutputIndex; reasoningUsed = true;
                    break;
                case "message" when streamedMessage is { } m && !messageUsed:
                    item.Id = m.Id; index = m.OutputIndex; messageUsed = true;
                    break;
                case "function_call":
                    // Prefer matching on call_id; fall back to stream order.
                    var tool = streamedTools.FirstOrDefault(t => !usedTools.Contains(t) && !string.IsNullOrEmpty(t.CallId) && t.CallId == item.CallId)
                               ?? streamedTools.FirstOrDefault(t => !usedTools.Contains(t));
                    if (tool is not null)
                    {
                        usedTools.Add(tool);
                        item.Id = tool.ItemId; index = tool.OutputIndex;
                    }
                    break;
            }
            result.Add((index ?? nextOutputIndex++, item, index.HasValue));
        }

        if (streamedReasoning is { } sr && !reasoningUsed)
        {
            result.Add((sr.OutputIndex, new ResponseOutputItem
            {
                Id = sr.Id,
                Type = "reasoning",
                Content = new List<ResponseOutputContentPart> { new() { Type = "reasoning_text", Text = sr.Text } }
            }, true));
        }
        if (streamedMessage is { } sm && !messageUsed)
        {
            result.Add((sm.OutputIndex, new ResponseOutputItem
            {
                Id = sm.Id,
                Type = "message",
                Role = "assistant",
                Status = "completed",
                Content = new List<ResponseOutputContentPart> { new() { Type = "output_text", Text = sm.Text } }
            }, true));
        }
        foreach (var tool in streamedTools.Where(t => !usedTools.Contains(t)))
        {
            result.Add((tool.OutputIndex, new ResponseOutputItem
            {
                Id = tool.ItemId,
                Type = "function_call",
                Status = "completed",
                CallId = tool.CallId,
                Name = tool.Name,
                Arguments = tool.Arguments.ToString()
            }, true));
        }

        result.Sort((a, b) => a.OutputIndex.CompareTo(b.OutputIndex));
        return result;
    }

    private static ResponseUsage BuildUsage(RouteResponse response) => new()
    {
        InputTokens = response.PromptTokensProcessed,
        OutputTokens = response.GeneratedTokenCount,
        TotalTokens = response.PromptTokensProcessed + response.GeneratedTokenCount
    };

    private static ResponseObject BuildResponseObject(
        string id, DateTimeOffset createdAt, ResponseCreateRequest request, string status,
        List<ResponseOutputItem> output, ResponseUsage? usage) => new()
    {
        Id = id,
        CreatedAt = createdAt.ToUnixTimeSeconds(),
        Status = status,
        Instructions = request.Instructions,
        Model = request.Model,
        Output = output,
        Usage = usage,
        ParallelToolCalls = request.ParallelToolCalls ?? true,
        PreviousResponseId = request.PreviousResponseId,
        Store = request.Store ?? true,
        Background = request.Background,
        Temperature = request.Temperature,
        TopP = request.TopP,
        ToolChoice = request.ToolChoice,
        Tools = request.Tools ?? new List<ResponseTool>(),
        Truncation = request.Truncation,
        Metadata = request.Metadata
    };

    private static ChatCompletionRequest BuildChatCompletionRequest(ResponseCreateRequest request, List<ChatMessage> messages, bool stream)
    {
        var chatRequest = new ChatCompletionRequest
        {
            Model = request.Model,
            Messages = messages,
            Stream = stream,
            Temperature = request.Temperature,
            TopP = request.TopP,
            MaxCompletionTokens = request.MaxOutputTokens,
            ParallelToolCalls = request.ParallelToolCalls,
            ToolChoice = request.ToolChoice,
            Tools = request.Tools?.Select(t => t.ToChatTool()).ToList(),
            ResponseFormat = request.Text?.Format,
            ReasoningEffort = request.Reasoning?.Effort
        };

        // llama.cpp (like OpenAI) only includes token usage in the SSE stream when
        // stream_options.include_usage is set — force it on so usage is always available.
        if (stream)
            chatRequest.StreamOptions = new StreamOptions { IncludeUsage = true };

        return chatRequest;
    }

    private RouteRequest BuildRouteRequest(string model, Guid? presetId, ChatCompletionRequest chatRequest) => new()
    {
        ModelName = model,
        PresetId = presetId,
        ApiKeyId = _apiKeyContext.CurrentKey?.Id,
        // Omit null fields — backend rejects "name":null etc.
        Payload = JsonSerializer.Serialize(chatRequest, BackendJsonOpts)
    };
}
