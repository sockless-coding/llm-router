using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <inheritdoc cref="IModelMappingManager"/>
public class ModelMappingManager : IModelMappingManager
{
    private readonly LRDbContext _context;

    public ModelMappingManager(LRDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<ModelMapping>> GetAllAsync(CancellationToken ct = default) =>
        await _context.ModelMappings.AsNoTracking().OrderBy(m => m.Name).ToListAsync(ct);

    public Task<ModelMapping?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        _context.ModelMappings.FirstOrDefaultAsync(m => m.Id == id, ct);

    public async Task<string?> ValidateNameAsync(string? name, Guid? excludeId = null, CancellationToken ct = default)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
            return "Enter a name.";
        if (name.Length > 256)
            return "The name can be at most 256 characters.";
        if (name.Contains('*'))
            return "A mapping name can't contain '*'.";

        // Preset names are matched case-sensitively but would still shadow a mapping that differs
        // only in case for clients that are sloppy about it, so treat them as one name here.
        var presetNames = await _context.ModelPresets.AsNoTracking().Select(p => p.Name).ToListAsync(ct);
        if (presetNames.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)))
            return $"'{name}' is already a preset's name.";

        var mappings = await _context.ModelMappings.AsNoTracking()
            .Where(m => excludeId == null || m.Id != excludeId)
            .Select(m => m.Name)
            .ToListAsync(ct);
        if (mappings.Any(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)))
            return $"There is already a mapping named '{name}'.";

        return null;
    }

    public async Task<ModelMapping> CreateAsync(string name, Guid presetId, string? description, CancellationToken ct = default)
    {
        await EnsureValidAsync(name, presetId, null, ct);

        var mapping = new ModelMapping
        {
            Name = name.Trim(),
            PresetId = presetId,
            Description = Normalize(description),
        };
        _context.ModelMappings.Add(mapping);
        await _context.SaveChangesAsync(ct);
        return mapping;
    }

    public async Task<bool> UpdateAsync(Guid id, string name, Guid presetId, string? description, CancellationToken ct = default)
    {
        var mapping = await _context.ModelMappings.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (mapping is null)
            return false;

        await EnsureValidAsync(name, presetId, id, ct);

        mapping.Name = name.Trim();
        mapping.PresetId = presetId;
        mapping.Description = Normalize(description);
        mapping.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var mapping = await _context.ModelMappings.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (mapping is null)
            return false;

        _context.ModelMappings.Remove(mapping);
        await _context.SaveChangesAsync(ct);
        return true;
    }

    private async Task EnsureValidAsync(string name, Guid presetId, Guid? excludeId, CancellationToken ct)
    {
        if (await ValidateNameAsync(name, excludeId, ct) is { } error)
            throw new ArgumentException(error);
        if (!await _context.ModelPresets.AnyAsync(p => p.Id == presetId, ct))
            throw new ArgumentException("The target preset doesn't exist.");
    }

    private static string? Normalize(string? description) =>
        string.IsNullOrWhiteSpace(description) ? null : description.Trim();
}
