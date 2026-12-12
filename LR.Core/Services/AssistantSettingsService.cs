using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using LR.Core.Data;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>Backs <see cref="AssistantSettings"/> with its single-row table, like <see cref="SyclKeepAliveSettingsService"/>.</summary>
public class AssistantSettingsService
{
    private const int SingletonRowId = 1;

    private readonly IServiceScopeFactory _scopeFactory;

    public AssistantSettingsService(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<AssistantSettings> GetAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();
        var settings = await context.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == SingletonRowId, ct);
        return settings ?? new AssistantSettings();
    }

    /// <param name="apiKey">New key; null keeps the stored one.</param>
    /// <param name="clearApiKey">Remove the stored key.</param>
    /// <param name="mcpEnabled">Serve the tools over MCP at /mcp.</param>
    public async Task SaveAsync(AssistantProvider provider, string? baseUrl, string? model, string? apiKey, bool clearApiKey, bool mcpEnabled, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();

        var settings = await context.AssistantSettings.FindAsync(new object?[] { SingletonRowId }, ct);
        if (settings is null)
        {
            settings = new AssistantSettings { Id = SingletonRowId };
            context.AssistantSettings.Add(settings);
        }

        settings.Provider = provider;
        settings.BaseUrl = Blank(baseUrl)?.TrimEnd('/');
        settings.Model = Blank(model);
        settings.McpEnabled = mcpEnabled;
        if (clearApiKey)
            settings.ApiKey = null;
        else if (Blank(apiKey) is { } key)
            settings.ApiKey = key;

        await context.SaveChangesAsync(ct);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
