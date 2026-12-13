using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// One entry of a client model listing: the id the client sees, the preset that serves it, and
/// the mapping that produced it (null for a preset listed under its own name).
/// </summary>
public sealed record ExposedModel(string Name, ModelPreset Preset, ModelMapping? Mapping);

public static class ExposedModels
{
    /// <summary>
    /// What a client model listing shows: every mapping whose target is among
    /// <paramref name="presets"/>, then each of those presets not marked
    /// <see cref="ModelPreset.HideFromModelList"/>. Callers pass presets already narrowed to the
    /// listing's modality and the caller's API key, so a mapping drops out exactly when its
    /// target would. Mappings come first, being the names clients are meant to pick.
    /// </summary>
    public static IReadOnlyList<ExposedModel> Build(IEnumerable<ModelPreset> presets, IEnumerable<ModelMapping> mappings)
    {
        var list = presets.ToList();
        var byId = list.ToDictionary(p => p.Id);

        var mapped = mappings
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Where(m => byId.ContainsKey(m.PresetId))
            .Select(m => new ExposedModel(m.Name, byId[m.PresetId], m));

        var direct = list
            .Where(p => !p.HideFromModelList)
            .Select(p => new ExposedModel(p.Name, p, null));

        return mapped.Concat(direct).ToList();
    }
}
