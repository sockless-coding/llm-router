using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Assistant;

/// <summary>
/// Admin-side endpoints for the dashboard's assistant drawer. Under /api/assistant (not /v1), so,
/// like the Playground's, they're only served on the dashboard port and aren't behind API keys.
/// </summary>
public static class AssistantEndpoints
{
    public static IEndpointRouteBuilder MapAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/assistant");

        group.MapGet("/status", async (AssistantSettingsService settings, CancellationToken ct) =>
        {
            var s = await settings.GetAsync(ct);
            return Results.Json(new
            {
                enabled = s.Provider != AssistantProvider.Disabled,
                provider = s.Provider switch
                {
                    AssistantProvider.Anthropic => $"Anthropic · {s.Model ?? AssistantSettings.DefaultAnthropicModel}",
                    AssistantProvider.OpenAiCompatible => $"{Host(s.BaseUrl)} · {s.Model}",
                    AssistantProvider.RouterPreset => $"This router · {s.Model}",
                    _ => null,
                },
            });
        });

        group.MapPost("/chat", async (AssistantChatRequest request, AssistantService assistant, ILoggerFactory loggers, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(await assistant.ChatAsync(request, ct));
            }
            catch (AssistantProviderException ex)
            {
                loggers.CreateLogger(nameof(AssistantEndpoints)).LogWarning(ex, "Assistant request failed");
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        group.MapPost("/test", async (AssistantService assistant, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(new { ok = true, reply = await assistant.TestAsync(ct) });
            }
            catch (AssistantProviderException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message });
            }
        });

        return app;
    }

    private static string Host(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "OpenAI-compatible";
}
