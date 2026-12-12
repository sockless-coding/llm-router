using System.Text.Json;
using System.Text.Json.Nodes;

using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace LR.Application.Assistant;

/// <summary>
/// Tool-calling loop over Anthropic's Messages API, through the official SDK. Uses the beta
/// endpoint so current models can opt into server-side refusal fallbacks.
/// </summary>
public sealed class AnthropicModelClient : IAssistantModelClient
{
    private const int MaxTokens = 16_000;
    private const string FallbackBeta = "server-side-fallback-2026-07-01";

    // Models that accept the server-side "default" fallback and an explicit effort setting.
    private static readonly HashSet<string> FallbackModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5",
    };

    private readonly AnthropicClient _client;
    private readonly string _model;
    private readonly bool _customBaseUrl;

    public AnthropicModelClient(string apiKey, string model, string? baseUrl)
    {
        _model = model;
        _customBaseUrl = !string.IsNullOrWhiteSpace(baseUrl);
        _client = _customBaseUrl
            ? new AnthropicClient { ApiKey = apiKey, BaseUrl = baseUrl! }
            : new AnthropicClient { ApiKey = apiKey };
    }

    public async Task<AssistantModelReply> RunAsync(
        string systemPrompt,
        IReadOnlyList<AssistantMessage> history,
        IReadOnlyList<AssistantToolDefinition> tools,
        IAssistantToolExecutor executor,
        CancellationToken ct)
    {
        List<BetaMessageParam> messages = [];
        foreach (var m in history)
        {
            if (m.Role == "assistant")
                messages.Add(new BetaAssistantMessageParam { Content = m.Content });
            else
                messages.Add(new BetaUserMessageParam { Content = m.Content });
        }

        List<BetaToolUnion> toolDefs = tools.Select(ToTool).ToList();
        var trace = new List<AssistantToolCallTrace>();

        for (var call = 0; call < AssistantLimits.MaxModelCalls; call++)
        {
            var parameters = new MessageCreateParams
            {
                Model = _model,
                MaxTokens = MaxTokens,
                System = systemPrompt,
                Messages = messages,
                Tools = toolDefs,
            };
            // Fallbacks are documented for the Claude API itself, not for proxies at a custom base URL.
            if (FallbackModels.Contains(_model) && !_customBaseUrl)
            {
                parameters = parameters with
                {
                    Betas = [FallbackBeta],
                    Fallbacks = new Default(),
                    OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                };
            }

            BetaMessage response;
            try
            {
                response = await _client.Beta.Messages.Create(parameters, ct);
            }
            catch (AnthropicUnauthorizedException ex)
            {
                throw new AssistantProviderException("Anthropic rejected the API key. Check it on Settings → AI Assistant.", ex);
            }
            catch (AnthropicForbiddenException ex)
            {
                throw new AssistantProviderException("This API key isn't allowed to use that model.", ex);
            }
            catch (AnthropicNotFoundException ex)
            {
                throw new AssistantProviderException($"Model '{_model}' wasn't found. Check the model id.", ex);
            }
            catch (AnthropicRateLimitException ex)
            {
                throw new AssistantProviderException("Anthropic's rate limit was hit. Wait a moment and try again.", ex);
            }
            catch (AnthropicBadRequestException ex)
            {
                throw new AssistantProviderException($"Anthropic rejected the request: {ex.Message}", ex);
            }
            catch (AnthropicApiException ex)
            {
                throw new AssistantProviderException($"Anthropic API error: {ex.Message}", ex);
            }
            catch (AnthropicIOException ex)
            {
                throw new AssistantProviderException($"Couldn't reach the Anthropic API: {ex.Message}", ex);
            }

            var text = string.Join("\n\n", response.Content
                .Select(b => b.TryPickText(out var t) ? t.Text : null)
                .Where(t => !string.IsNullOrWhiteSpace(t)));
            var toolUses = response.Content
                .Select(b => b.TryPickToolUse(out var tu) ? tu : null)
                .OfType<BetaToolUseBlock>()
                .ToList();
            var stop = response.StopReason?.Raw();

            if (stop == "refusal")
                return new AssistantModelReply(text, trace, "The model declined to answer this request.");

            // A tool input cut off at max_tokens can still parse; don't run it.
            if (stop == "max_tokens")
                return new AssistantModelReply(text, trace, "The reply was cut off at the output limit.");

            // Server-side pause: send the turn back unchanged to continue.
            if (stop == "pause_turn")
            {
                messages.Add(Echo(response));
                continue;
            }

            if (stop != "tool_use" || toolUses.Count == 0)
                return new AssistantModelReply(text, trace);

            List<BetaContentBlockParam> results = [];
            foreach (var use in toolUses)
            {
                var input = JsonSerializer.SerializeToElement(use.Input);
                var result = await executor.ExecuteAsync(use.Name, input, ct);
                trace.Add(new AssistantToolCallTrace(use.Name, result.IsError));
                results.Add(new BetaToolResultBlockParam
                {
                    ToolUseID = use.ID,
                    Content = AssistantLimits.Truncate(result.Content),
                    IsError = result.IsError,
                });
            }

            messages.Add(Echo(response));
            // All results for one assistant turn go back in a single user message.
            messages.Add(new BetaUserMessageParam { Content = results });
        }

        return new AssistantModelReply("", trace, "Stopped after too many tool calls without an answer. Try a narrower question.");
    }

    /// <summary>The assistant turn sent back as it came, so thinking blocks stay intact.</summary>
    private static BetaAssistantMessageParam Echo(BetaMessage response) =>
        new() { Content = response.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList() };

    private static BetaToolUnion ToTool(AssistantToolDefinition def)
    {
        var properties = new Dictionary<string, JsonElement>();
        if (def.InputSchema["properties"] is JsonObject props)
        {
            foreach (var (name, schema) in props)
                properties[name] = JsonSerializer.SerializeToElement(schema);
        }

        List<string> required = def.InputSchema["required"] is JsonArray req
            ? req.Select(r => r!.GetValue<string>()).ToList()
            : [];

        return new BetaTool
        {
            Name = def.Name,
            Description = def.Description,
            InputSchema = new() { Properties = properties, Required = required },
        };
    }
}
