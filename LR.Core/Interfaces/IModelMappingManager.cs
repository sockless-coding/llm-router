using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Manages <see cref="ModelMapping"/>s: the stable model names clients request, each pointing at
/// a preset that can be swapped without touching the clients.
/// </summary>
public interface IModelMappingManager
{
    Task<IReadOnlyList<ModelMapping>> GetAllAsync(CancellationToken ct = default);

    Task<ModelMapping?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Why <paramref name="name"/> can't be used for a mapping (empty, taken by a preset or by
    /// another mapping), or null if it can. <paramref name="excludeId"/> is the mapping being
    /// renamed, so it doesn't collide with itself.
    /// </summary>
    Task<string?> ValidateNameAsync(string? name, Guid? excludeId = null, CancellationToken ct = default);

    /// <summary>
    /// Creates a mapping. Throws <see cref="ArgumentException"/> when the name is invalid or the
    /// target preset doesn't exist.
    /// </summary>
    Task<ModelMapping> CreateAsync(string name, Guid presetId, string? description, CancellationToken ct = default);

    /// <summary>
    /// Renames, retargets or re-describes a mapping. False if it doesn't exist; throws
    /// <see cref="ArgumentException"/> like <see cref="CreateAsync"/>.
    /// </summary>
    Task<bool> UpdateAsync(Guid id, string name, Guid presetId, string? description, CancellationToken ct = default);

    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}
