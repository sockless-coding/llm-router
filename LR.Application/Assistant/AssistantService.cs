using System.Text;

using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Assistant;

/// <summary>The page the user is looking at when they ask, so answers can refer to it.</summary>
public sealed record AssistantPageContext(string? Path, string? Title);

public sealed record AssistantChatRequest(IReadOnlyList<AssistantMessage> Messages, AssistantPageContext? Page);

public sealed record AssistantProposalView(Guid Id, string Kind, string Url, string Summary, IReadOnlyList<FieldChange> Changes);

public sealed record AssistantChatResponse(string Reply, IReadOnlyList<string> ToolCalls, IReadOnlyList<AssistantProposalView> Proposals, string? Notice);

/// <summary>Answers one chat turn: picks the configured provider, runs its tool loop, and returns the reply plus any proposals.</summary>
public sealed class AssistantService
{
    private const int MaxHistoryMessages = 24;
    private const int MaxMessageChars = 8_000;

    private readonly AssistantSettingsService _settings;
    private readonly AssistantToolbox _toolbox;
    private readonly SetupProgressService _setup;
    private readonly IHttpClientFactory _httpFactory;
    private readonly GatewaySettings _gateway;

    public AssistantService(AssistantSettingsService settings, AssistantToolbox toolbox, SetupProgressService setup,
        IHttpClientFactory httpFactory, GatewaySettings gateway)
    {
        _settings = settings;
        _toolbox = toolbox;
        _setup = setup;
        _httpFactory = httpFactory;
        _gateway = gateway;
    }

    public async Task<AssistantChatResponse> ChatAsync(AssistantChatRequest request, CancellationToken ct)
    {
        var settings = await _settings.GetAsync(ct);
        var client = CreateClient(settings);

        var history = request.Messages
            .Where(m => (m.Role is "user" or "assistant") && !string.IsNullOrWhiteSpace(m.Content))
            .TakeLast(MaxHistoryMessages)
            .Select(m => m with { Content = m.Content.Length > MaxMessageChars ? m.Content[..MaxMessageChars] : m.Content })
            .ToList();
        // Providers expect the conversation to start with the user.
        while (history.Count > 0 && history[0].Role != "user")
            history.RemoveAt(0);
        if (history.Count == 0 || history[^1].Role != "user")
            throw new AssistantProviderException("Send a message first.");

        var system = await BuildSystemPromptAsync(request.Page, ct);
        var reply = await client.RunAsync(system, history, AssistantToolbox.Definitions, _toolbox, ct);

        return new AssistantChatResponse(
            reply.Text,
            reply.ToolCalls.Select(t => t.Name).Distinct().ToList(),
            _toolbox.Proposals.Select(p => new AssistantProposalView(p.Id, p.Kind.ToString(), p.Url, p.Summary, p.Changes)).ToList(),
            reply.Notice);
    }

    /// <summary>One tool-free round trip, to check the provider settings work.</summary>
    public async Task<string> TestAsync(CancellationToken ct)
    {
        var client = CreateClient(await _settings.GetAsync(ct));
        var reply = await client.RunAsync(
            "You are a connectivity check. Reply with exactly: OK",
            [new AssistantMessage("user", "Reply with OK.")],
            [], _toolbox, ct);
        return string.IsNullOrWhiteSpace(reply.Text) ? reply.Notice ?? "(empty reply)" : reply.Text.Trim();
    }

    private IAssistantModelClient CreateClient(AssistantSettings s)
    {
        switch (s.Provider)
        {
            case AssistantProvider.Anthropic:
                if (string.IsNullOrWhiteSpace(s.ApiKey))
                    throw new AssistantProviderException("No Anthropic API key is set. Add one on Settings → AI Assistant.");
                return new AnthropicModelClient(s.ApiKey, s.Model ?? AssistantSettings.DefaultAnthropicModel, s.BaseUrl);

            case AssistantProvider.OpenAiCompatible:
                if (string.IsNullOrWhiteSpace(s.BaseUrl) || !Uri.TryCreate(s.BaseUrl.TrimEnd('/') + "/chat/completions", UriKind.Absolute, out var url))
                    throw new AssistantProviderException("Set the provider's base URL (e.g. https://api.openai.com/v1) on Settings → AI Assistant.");
                if (string.IsNullOrWhiteSpace(s.Model))
                    throw new AssistantProviderException("Set the model id on Settings → AI Assistant.");
                return new OpenAiCompatibleModelClient(_httpFactory.CreateClient(nameof(AssistantService)), url, s.Model, s.ApiKey);

            case AssistantProvider.RouterPreset:
                if (string.IsNullOrWhiteSpace(s.Model))
                    throw new AssistantProviderException("Pick which preset answers on Settings → AI Assistant.");
                // The Playground's admin-side endpoint: same routing pipeline as /v1/chat/completions, no API key.
                var local = new Uri($"http://127.0.0.1:{_gateway.Port}/api/playground/chat");
                return new OpenAiCompatibleModelClient(_httpFactory.CreateClient(nameof(AssistantService)), local, s.Model, null);

            default:
                throw new AssistantProviderException("The assistant is turned off. Choose a provider on Settings → AI Assistant.");
        }
    }

    private async Task<string> BuildSystemPromptAsync(AssistantPageContext? page, CancellationToken ct)
    {
        var progress = await _setup.GetAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine(AssistantPrompts.Chat);

        sb.AppendLine();
        sb.Append("Setup progress: ");
        sb.AppendLine(progress.IsComplete
            ? "the basic setup is complete."
            : $"{progress.RequiredDone} of {progress.RequiredTotal} steps done; next is {progress.Next}.");

        if (page is { Path: { Length: > 0 } path })
            sb.AppendLine($"The user is on the page \"{page.Title}\" ({path}).");

        return sb.ToString();
    }
}
