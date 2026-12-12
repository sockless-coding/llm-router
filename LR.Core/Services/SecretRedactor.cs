using System.Text.RegularExpressions;

namespace LR.Core.Services;

/// <summary>
/// Masks things that look like credentials in free text (server logs, command lines, settings
/// values) before the configuration assistant sends them to a model provider.
/// </summary>
public static partial class SecretRedactor
{
    public const string Mask = "[redacted]";

    /// <summary>Setting names whose values are always masked, whatever they look like.</summary>
    public static bool IsSecretName(string name) => SecretName().IsMatch(name);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";

        text = FlagValue().Replace(text, m => m.Groups[1].Value + Mask);
        text = KeyValue().Replace(text, m => m.Groups[1].Value + Mask);
        text = Bearer().Replace(text, "Bearer " + Mask);
        text = KnownTokens().Replace(text, Mask);
        return text;
    }

    // --api-key abc, --hf-token=abc, --password "abc"
    [GeneratedRegex(@"(--(?:[a-z0-9-]*(?:api-?key|token|secret|password))[ =])(""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex FlagValue();

    // API_KEY=abc, "hf_token": "abc", password: abc
    [GeneratedRegex(@"((?:[A-Za-z0-9_]*(?:api[_-]?key|token|secret|password))[""']?\s*[:=]\s*[""']?)([^\s""',;}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValue();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    // Hugging Face, OpenAI/Anthropic-style, GitHub, router keys
    [GeneratedRegex(@"\b(?:hf_[A-Za-z0-9]{20,}|sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|lr-[A-Za-z0-9_-]{20,})\b")]
    private static partial Regex KnownTokens();

    [GeneratedRegex(@"(api[_-]?key|token|secret|password|credential)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();
}
