using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LR.Core.Models;

/// <summary>
/// A stable model name the router exposes to clients (e.g. <c>Default</c> or <c>coder</c>) that
/// points at whichever preset should serve it right now. Clients keep requesting the mapping's
/// name while the target is swapped in the router, so moving to a newer model doesn't mean
/// reconfiguring every client. Mappings are listed by <c>/v1/models</c> and <c>/api/tags</c>
/// alongside the presets that aren't hidden.
/// </summary>
[Table("ModelMappings")]
public class ModelMapping
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// The model id clients request. Unique among mappings and never equal to a preset name;
    /// matched case-insensitively.
    /// </summary>
    [Required, MaxLength(256)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The preset requests for <see cref="Name"/> are served by. Deliberately not a foreign key,
    /// like <see cref="ModelPreset.FallbackPresetId"/>: deleting the preset leaves a dangling id
    /// that resolves to nothing, so the mapping stays visible and can be retargeted.
    /// </summary>
    public Guid PresetId { get; set; }

    /// <summary>
    /// Optional note on what the mapping is for (e.g. "everyday coding model").
    /// </summary>
    [MaxLength(512)]
    public string? Description { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
