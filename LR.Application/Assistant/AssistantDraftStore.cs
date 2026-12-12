using System.Text.Json;

using Microsoft.Extensions.Caching.Memory;

using LR.Core.Services;

namespace LR.Application.Assistant;

public enum AssistantDraftKind
{
    Preset,
    Server,
}

/// <summary>
/// A change the assistant proposed: field values for a form, opened prefilled for the user to
/// review and save. Nothing is applied until the user submits that form.
/// </summary>
public sealed record AssistantDraft(
    Guid Id,
    AssistantDraftKind Kind,
    Guid? TargetId,
    IReadOnlyDictionary<string, JsonElement> Values,
    string Summary,
    IReadOnlyList<FieldChange> Changes)
{
    public string Url => Kind switch
    {
        AssistantDraftKind.Preset when TargetId is { } id => $"/Features/Presets/Edit?id={id}&draft={Id}",
        AssistantDraftKind.Preset => $"/Features/Presets/Create?draft={Id}",
        AssistantDraftKind.Server => $"/Features/Servers/Create?draft={Id}",
        _ => "/",
    };
}

/// <summary>Holds proposals in memory for a couple of hours: long enough to review, gone after a restart.</summary>
public sealed class AssistantDraftStore
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    private readonly IMemoryCache _cache;

    public AssistantDraftStore(IMemoryCache cache)
    {
        _cache = cache;
    }

    public AssistantDraft Add(AssistantDraftKind kind, Guid? targetId, IReadOnlyDictionary<string, JsonElement> values, string summary, IReadOnlyList<FieldChange> changes)
    {
        // Clone the JSON so the draft outlives the request's JsonDocument.
        var copy = values.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        var draft = new AssistantDraft(Guid.NewGuid(), kind, targetId, copy, summary, changes);
        _cache.Set(Key(draft.Id), draft, Lifetime);
        return draft;
    }

    public AssistantDraft? Get(Guid? id, AssistantDraftKind kind) =>
        id is { } key && _cache.TryGetValue(Key(key), out AssistantDraft? draft) && draft!.Kind == kind ? draft : null;

    private static string Key(Guid id) => "assistant-draft:" + id;
}
