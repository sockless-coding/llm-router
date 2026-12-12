using System.Reflection;
using System.Text.Json;

using ModelContextProtocol.Protocol;

using LR.Core.Services;

namespace LR.Application.Assistant;

/// <summary>
/// Serves the configuration assistant's tools (<see cref="AssistantToolbox"/>) to external MCP
/// clients such as Claude Code over Streamable HTTP at <see cref="Path"/>. Opt-in
/// (<see cref="LR.Core.Models.AssistantSettings.McpEnabled"/>), dashboard port only, and requests
/// from other web origins are refused so a page in the user's browser can't call it.
/// </summary>
public static class AssistantMcp
{
    public const string Path = "/mcp";

    /// <summary>Tools that reach outside the router (the Hugging Face Hub).</summary>
    private static readonly HashSet<string> OpenWorldTools = ["search_huggingface"];

    public static IServiceCollection AddAssistantMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "llm-router",
                    Title = "LLM Router",
                    Version = typeof(AssistantMcp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0",
                };
                options.ServerInstructions = AssistantPrompts.Mcp;
            })
            .WithHttpTransport()
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools.Value }))
            .WithCallToolHandler(async (context, ct) =>
            {
                var services = context.Services ?? throw new InvalidOperationException("No request services.");
                var toolbox = services.GetRequiredService<AssistantToolbox>();
                if (services.GetRequiredService<IHttpContextAccessor>().HttpContext is { } http)
                    toolbox.McpLinkBase = $"{http.Request.Scheme}://{http.Request.Host}";

                var name = context.Params?.Name ?? "";
                var args = context.Params?.Arguments is { } a
                    ? JsonSerializer.SerializeToElement(a)
                    : JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement>());

                var result = await toolbox.ExecuteAsync(name, args, ct);
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = result.Content }],
                    IsError = result.IsError,
                };
            });
        return services;
    }

    public static WebApplication MapAssistantMcp(this WebApplication app)
    {
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments(Path), branch => branch.Use(async (ctx, next) =>
        {
            var settings = await ctx.RequestServices.GetRequiredService<AssistantSettingsService>().GetAsync(ctx.RequestAborted);
            if (!settings.McpEnabled)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsync("The LLM Router MCP endpoint is turned off. Turn it on in the dashboard under Settings → AI Assistant.");
                return;
            }

            // Browsers send Origin on cross-site requests; MCP clients don't. Only the dashboard's own origin may call it.
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || !string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next();
        }));

        app.MapMcp(Path);
        return app;
    }

    private static readonly Lazy<IList<Tool>> Tools = new(() => AssistantToolbox.Definitions.Select(d => new Tool
    {
        Name = d.Name,
        Description = d.Description,
        InputSchema = JsonSerializer.SerializeToElement(d.InputSchema),
        Annotations = new ToolAnnotations
        {
            // Proposals only store a short-lived draft; nothing in the router changes.
            ReadOnlyHint = true,
            OpenWorldHint = OpenWorldTools.Contains(d.Name),
        },
    }).ToList());
}
