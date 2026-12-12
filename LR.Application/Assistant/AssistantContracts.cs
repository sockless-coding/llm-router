using System.Text.Json;
using System.Text.Json.Nodes;

namespace LR.Application.Assistant;

/// <summary>One chat turn as the browser keeps it: plain text only (tool calls stay server-side within a turn).</summary>
public sealed record AssistantMessage(string Role, string Content);

/// <summary>A tool the model may call: name, what it does, and a JSON Schema for its input object.</summary>
public sealed record AssistantToolDefinition(string Name, string Description, JsonObject InputSchema);

/// <summary>Runs a tool call and returns its result text (usually JSON).</summary>
public interface IAssistantToolExecutor
{
    Task<AssistantToolResult> ExecuteAsync(string name, JsonElement input, CancellationToken ct);
}

public sealed record AssistantToolResult(string Content, bool IsError = false);

/// <summary>A tool call made while answering, shown in the chat as "looked at …".</summary>
public sealed record AssistantToolCallTrace(string Name, bool IsError);

/// <summary>The model's final answer for a turn.</summary>
public sealed record AssistantModelReply(string Text, IReadOnlyList<AssistantToolCallTrace> ToolCalls, string? Notice = null);

/// <summary>A model provider that can run a tool-calling loop to the end of one user turn.</summary>
public interface IAssistantModelClient
{
    Task<AssistantModelReply> RunAsync(
        string systemPrompt,
        IReadOnlyList<AssistantMessage> history,
        IReadOnlyList<AssistantToolDefinition> tools,
        IAssistantToolExecutor executor,
        CancellationToken ct);
}

/// <summary>Thrown for provider problems worth showing the user as-is (bad key, unreachable endpoint, …).</summary>
public sealed class AssistantProviderException(string message, Exception? inner = null) : Exception(message, inner);

internal static class AssistantLimits
{
    /// <summary>Model calls per user turn before giving up — each tool round is one call.</summary>
    public const int MaxModelCalls = 12;

    /// <summary>Tool results are cut to this many characters so one big log can't flood the context.</summary>
    public const int MaxToolResultChars = 24_000;

    public static string Truncate(string text) =>
        text.Length <= MaxToolResultChars
            ? text
            : text[..MaxToolResultChars] + $"\n…[truncated {text.Length - MaxToolResultChars} characters]";
}
