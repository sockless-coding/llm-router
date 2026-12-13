using System.Text.RegularExpressions;

using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Resolves a client-supplied model name to a preset: exact preset name first (case-sensitive,
/// as before aliases existed), then a <see cref="ModelMapping"/> name, then an exact alias, then
/// a wildcard alias — each tier after the first case-insensitive, first match wins within a tier.
/// Tiering keeps a broad pattern like <c>gpt-*</c> on one preset from shadowing a specific
/// <c>gpt-4o</c> alias on another, and lets a mapping be retargeted without an old alias
/// somewhere quietly winning.
/// </summary>
public static class ModelAliasMatcher
{
    private static readonly char[] Separators = [',', '\n', '\r', ';'];

    public static IEnumerable<string> ParseAliases(string? aliases) =>
        string.IsNullOrWhiteSpace(aliases)
            ? []
            : aliases.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static ModelPreset? Resolve(IEnumerable<ModelPreset> presets, string? modelName) =>
        Resolve(presets, [], modelName);

    /// <summary>
    /// Resolves <paramref name="modelName"/> against presets and mappings. A mapping whose target
    /// preset no longer exists resolves to null rather than falling through to aliases, so a
    /// broken mapping shows up as "model not found" instead of silently serving something else.
    /// </summary>
    public static ModelPreset? Resolve(IEnumerable<ModelPreset> presets, IEnumerable<ModelMapping> mappings, string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return null;

        var list = presets as IReadOnlyList<ModelPreset> ?? presets.ToList();

        var byName = list.FirstOrDefault(p => p.Name == modelName);
        if (byName is not null)
            return byName;

        var mapping = mappings.FirstOrDefault(m => string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase));
        if (mapping is not null)
            return list.FirstOrDefault(p => p.Id == mapping.PresetId);

        var byAlias = list.FirstOrDefault(p => ParseAliases(p.Aliases)
            .Any(a => !a.Contains('*') && string.Equals(a, modelName, StringComparison.OrdinalIgnoreCase)));
        if (byAlias is not null)
            return byAlias;

        return list.FirstOrDefault(p => ParseAliases(p.Aliases)
            .Any(a => a.Contains('*') && WildcardMatches(a, modelName)));
    }

    private static bool WildcardMatches(string pattern, string value)
    {
        var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
