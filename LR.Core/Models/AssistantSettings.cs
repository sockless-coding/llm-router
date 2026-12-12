using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>Which model answers the dashboard's configuration assistant.</summary>
public enum AssistantProvider
{
    /// <summary>The assistant is off (default).</summary>
    Disabled = 0,

    /// <summary>Anthropic's Claude API (or a compatible proxy at <see cref="AssistantSettings.BaseUrl"/>).</summary>
    Anthropic = 1,

    /// <summary>Any OpenAI-compatible Chat Completions endpoint (OpenAI, OpenRouter, another router, …).</summary>
    OpenAiCompatible = 2,

    /// <summary>One of this router's own chat presets, called in-process over loopback like the Playground.</summary>
    RouterPreset = 3,
}

/// <summary>
/// Settings for the dashboard's configuration assistant. Single-row table, edited on
/// Settings → AI Assistant.
/// </summary>
[Table("AssistantSettings")]
public class AssistantSettings
{
    public const string DefaultAnthropicModel = "claude-opus-5-5";

    /// <summary>Singleton row — this table only ever holds one record, with Id fixed at 1.</summary>
    [Key]
    public int Id { get; set; } = 1;

    public AssistantProvider Provider { get; set; } = AssistantProvider.Disabled;

    /// <summary>
    /// Anthropic: optional base URL override (blank = api.anthropic.com).
    /// OpenAI-compatible: the API base, e.g. <c>https://api.openai.com/v1</c>.
    /// Unused for <see cref="AssistantProvider.RouterPreset"/>.
    /// </summary>
    [MaxLength(512)]
    public string? BaseUrl { get; set; }

    /// <summary>The model id, or for <see cref="AssistantProvider.RouterPreset"/> the preset name.</summary>
    [MaxLength(256)]
    public string? Model { get; set; }

    /// <summary>API key for the external provider. Never shown again once saved.</summary>
    [MaxLength(1024)]
    public string? ApiKey { get; set; }

    /// <summary>
    /// Serve the assistant's tools to external MCP clients (Claude Code, …) at <c>/mcp</c> on the
    /// dashboard port. Off by default; independent of <see cref="Provider"/>.
    /// </summary>
    public bool McpEnabled { get; set; }
}
