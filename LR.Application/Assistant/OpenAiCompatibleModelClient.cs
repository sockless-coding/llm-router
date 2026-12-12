using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LR.Application.Assistant;

/// <summary>
/// Tool-calling loop over an OpenAI-compatible Chat Completions endpoint. Serves both external
/// providers and the router's own presets (through the admin-side Playground chat endpoint, which
/// runs the same routing pipeline as <c>/v1/chat/completions</c>).
/// </summary>
public sealed partial class OpenAiCompatibleModelClient : IAssistantModelClient
{
    private readonly HttpClient _http;
    private readonly Uri _chatCompletionsUrl;
    private readonly string _model;
    private readonly string? _apiKey;

    public OpenAiCompatibleModelClient(HttpClient http, Uri chatCompletionsUrl, string model, string? apiKey)
    {
        _http = http;
        _chatCompletionsUrl = chatCompletionsUrl;
        _model = model;
        _apiKey = apiKey;
    }

    public async Task<AssistantModelReply> RunAsync(
        string systemPrompt,
        IReadOnlyList<AssistantMessage> history,
        IReadOnlyList<AssistantToolDefinition> tools,
        IAssistantToolExecutor executor,
        CancellationToken ct)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = systemPrompt } };
        foreach (var m in history)
            messages.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });

        var toolArray = new JsonArray();
        foreach (var t in tools)
        {
            toolArray.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = t.InputSchema.DeepClone(),
                },
            });
        }

        var trace = new List<AssistantToolCallTrace>();
        for (var call = 0; call < AssistantLimits.MaxModelCalls; call++)
        {
            var body = new JsonObject
            {
                ["model"] = _model,
                ["messages"] = messages.DeepClone(),
                ["stream"] = false,
            };
            if (toolArray.Count > 0)
            {
                body["tools"] = toolArray.DeepClone();
                body["tool_choice"] = "auto";
            }

            var response = await PostAsync(body, ct);
            var choice = response["choices"]?.AsArray().FirstOrDefault()
                ?? throw new AssistantProviderException("The provider returned no choices.");
            var message = choice["message"]?.AsObject()
                ?? throw new AssistantProviderException("The provider returned no message.");
            var finish = choice["finish_reason"]?.GetValue<string>();
            var toolCalls = message["tool_calls"]?.AsArray();
            var content = message["content"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

            if (toolCalls is null || toolCalls.Count == 0)
            {
                var notice = finish == "length" ? "The reply was cut off at the model's output limit." : null;
                return new AssistantModelReply(StripThinking(content), trace, notice);
            }

            if (finish == "length")
                return new AssistantModelReply(StripThinking(content), trace, "The model ran out of output tokens while calling a tool.");

            // Echo the assistant turn (with its tool calls), then one tool message per call.
            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = content,
                ["tool_calls"] = toolCalls.DeepClone(),
            });

            foreach (var tc in toolCalls)
            {
                var id = tc?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                var name = tc?["function"]?["name"]?.GetValue<string>() ?? "";
                var argsText = tc?["function"]?["arguments"]?.GetValue<string>();

                AssistantToolResult result;
                try
                {
                    using var args = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsText) ? "{}" : argsText);
                    result = await executor.ExecuteAsync(name, args.RootElement, ct);
                }
                catch (JsonException)
                {
                    result = new AssistantToolResult("The tool arguments were not valid JSON. Call the tool again with a JSON object.", IsError: true);
                }

                trace.Add(new AssistantToolCallTrace(name, result.IsError));
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = id,
                    ["content"] = AssistantLimits.Truncate(result.Content),
                });
            }
        }

        return new AssistantModelReply("", trace, "Stopped after too many tool calls without an answer. Try a narrower question.");
    }

    private async Task<JsonObject> PostAsync(JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _chatCompletionsUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(_apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new AssistantProviderException($"Couldn't reach {_chatCompletionsUrl.GetLeftPart(UriPartial.Authority)}: {ex.Message}", ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new AssistantProviderException($"The provider answered {(int)response.StatusCode}: {ErrorMessage(text)}");

            try
            {
                return JsonNode.Parse(text)?.AsObject() ?? throw new AssistantProviderException("The provider returned an empty response.");
            }
            catch (JsonException ex)
            {
                throw new AssistantProviderException("The provider's response wasn't JSON. Check the base URL.", ex);
            }
        }
    }

    private static string ErrorMessage(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            var msg = node?["error"]?["message"]?.GetValue<string>() ?? node?["error"]?.ToString() ?? node?["message"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(msg))
                return msg;
        }
        catch (JsonException) { }
        return body.Length > 300 ? body[..300] + "…" : body;
    }

    /// <summary>Local reasoning models sometimes inline their reasoning in the content; drop it.</summary>
    internal static string StripThinking(string text) => ThinkBlock().Replace(text, "").Trim();

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}
