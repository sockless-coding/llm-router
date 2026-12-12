using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Static description of a supported server engine: what it's called, which
/// <see cref="IBackendProvider"/> runs it, and how its server-level configuration is presented
/// and validated in the UI. One implementation per engine, registered in DI and surfaced through
/// <see cref="IEngineCatalog"/> — adding an engine means adding a descriptor + provider pair
/// rather than sprinkling engine checks through pages and services.
/// </summary>
public interface IEngineDescriptor
{
    /// <summary>The engine this descriptor describes.</summary>
    ServerEngine Engine { get; }

    /// <summary>Human-readable engine name (e.g. "llama.cpp").</summary>
    string DisplayName { get; }

    /// <summary>
    /// What the engine generates, and so which API endpoints its presets serve (chat for
    /// <see cref="EngineModality.Text"/>, <c>/v1/images/*</c> for <see cref="EngineModality.Image"/>).
    /// </summary>
    EngineModality Modality { get; }

    /// <summary>
    /// Id of the preset-form section holding this engine's own settings (stored in
    /// <see cref="ModelPreset.EngineSettings"/>); the form then shows only Identity and that section.
    /// Null for llama.cpp, whose settings are the form's typed sections.
    /// </summary>
    string? PresetFormSection { get; }

    /// <summary>
    /// Concrete <see cref="IBackendProvider"/> type, created per server instance via DI
    /// (constructor dependencies are resolved from the container).
    /// </summary>
    Type ProviderType { get; }

    /// <summary>
    /// Whether servers of this engine can bind to a managed build from the Engines page
    /// (<see cref="BackendConfig.EngineBuildId"/>). Managed builds are currently llama.cpp-only.
    /// </summary>
    bool SupportsManagedBuilds { get; }

    /// <summary>Whether servers of this engine can run on a remote agent (install folder and models on that machine).</summary>
    bool SupportsRemoteAgents => true;

    /// <summary>
    /// Hardware this engine is known to run well on, by vendor, device kind and build backend. The
    /// Devices page recommends the engine for matching devices. Empty means no recommendation.
    /// </summary>
    IReadOnlyList<EngineRecommendation> Recommendations => [];

    /// <summary>Label for the install folder field (<see cref="BackendConfig.InstallFolderPath"/>).</summary>
    string InstallFolderLabel { get; }

    /// <summary>Help text shown under the install folder field.</summary>
    string InstallFolderHelp { get; }

    /// <summary>Example install folder shown as the field placeholder.</summary>
    string InstallFolderPlaceholder { get; }

    /// <summary>
    /// Help text for a preset's model path when the preset belongs to a server of this engine —
    /// engines differ in what that path points at (a GGUF file, a run-config file, ...).
    /// </summary>
    string ModelPathHelp { get; }

    /// <summary>
    /// Checks that <paramref name="folderPath"/> looks like a usable install of this engine.
    /// Returns an error message to show the user, or null if it's fine.
    /// </summary>
    string? ValidateInstallFolder(string folderPath);
}
