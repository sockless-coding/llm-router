using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Resolves the engines' <see cref="IEngineDescriptor.Recommendations"/> for one device, marking
/// the ones a ready install on this machine already covers.
/// </summary>
public static class EngineRecommender
{
    public static IReadOnlyList<DeviceEngineRecommendation> For(
        ComputeDevice device, IEnumerable<IEngineDescriptor> engines, IEnumerable<EngineBuild> builds)
    {
        var installed = builds
            .Where(b => b.AgentId == null && b.Status == EngineBuildStatus.Ready)
            .Select(b => (b.Engine, b.BackendType))
            .ToHashSet();

        return engines
            .SelectMany(e => e.Recommendations
                .Where(r => r.Vendor == device.Vendor && r.Kind == device.Kind)
                .Select(r => new DeviceEngineRecommendation(e.Engine, e.DisplayName, r.Backend, r.Note,
                    installed.Contains((e.Engine, r.Backend)))))
            .ToList();
    }

    /// <summary>
    /// The backends <paramref name="engine"/> recommends for this machine's enabled devices, each
    /// with the names of the devices it's recommended for, in the engine's own order.
    /// </summary>
    public static IReadOnlyList<RecommendedBackend> ForEngine(IEngineDescriptor engine, IEnumerable<ComputeDevice> devices)
    {
        var enabled = devices.Where(d => d.IsEnabled).ToList();
        return engine.Recommendations
            .Select(r => (r.Backend, Devices: enabled.Where(d => d.Vendor == r.Vendor && d.Kind == r.Kind).Select(d => d.Name)))
            .GroupBy(x => x.Backend)
            .Select(g => new RecommendedBackend(g.Key, g.SelectMany(x => x.Devices).Distinct().ToList()))
            .Where(r => r.DeviceNames.Count > 0)
            .ToList();
    }
}

/// <summary>A backend recommended for this machine, and the devices it's recommended for.</summary>
public sealed record RecommendedBackend(BackendType Backend, IReadOnlyList<string> DeviceNames);
