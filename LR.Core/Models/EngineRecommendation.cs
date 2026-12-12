namespace LR.Core.Models;

/// <summary>
/// An engine build known to work on a kind of hardware: an <see cref="LR.Core.Interfaces.IEngineDescriptor"/>
/// lists these so the Devices page can recommend engines per device.
/// </summary>
/// <param name="Vendor">The device vendor it applies to.</param>
/// <param name="Kind">GPU or NPU.</param>
/// <param name="Backend">The build's backend.</param>
/// <param name="Note">A short caveat shown with it (e.g. "Linux or WSL"), or null.</param>
public sealed record EngineRecommendation(DeviceVendor Vendor, ComputeDeviceKind Kind, BackendType Backend, string? Note = null);

/// <summary>A recommendation resolved for one device: which engine, and whether a matching build is installed here.</summary>
public sealed record DeviceEngineRecommendation(ServerEngine Engine, string EngineName, BackendType Backend, string? Note, bool Installed);
