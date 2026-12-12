using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Providers.LlamaCpp;

public class LlamaCppEngineDescriptor : IEngineDescriptor
{
    public ServerEngine Engine => ServerEngine.LlamaCpp;

    public string DisplayName => "llama.cpp";

    public EngineModality Modality => EngineModality.Text;

    public string? PresetFormSection => null;

    public Type ProviderType => typeof(LlamaCppProvider);

    public bool SupportsManagedBuilds => true;

    public IReadOnlyList<EngineRecommendation> Recommendations { get; } =
    [
        new(DeviceVendor.Intel, ComputeDeviceKind.Gpu, BackendType.Sycl),
        new(DeviceVendor.Intel, ComputeDeviceKind.Gpu, BackendType.Vulkan),
        new(DeviceVendor.Intel, ComputeDeviceKind.Gpu, BackendType.OpenVino),
        new(DeviceVendor.Intel, ComputeDeviceKind.Npu, BackendType.OpenVino, "The only engine that can use the NPU"),
        new(DeviceVendor.Nvidia, ComputeDeviceKind.Gpu, BackendType.Cuda),
        new(DeviceVendor.Nvidia, ComputeDeviceKind.Gpu, BackendType.Vulkan),
        new(DeviceVendor.Amd, ComputeDeviceKind.Gpu, BackendType.Hip),
        new(DeviceVendor.Amd, ComputeDeviceKind.Gpu, BackendType.Vulkan),
    ];

    public string InstallFolderLabel => "Server Folder Path";

    public string InstallFolderHelp =>
        $"Path to the folder containing your llama.cpp server executable ({LlamaCppProvider.ServerExecutableName}). " +
        "Each GPU backend build should be in its own folder.";

    public string InstallFolderPlaceholder => @"C:\llamacpp\cuda-build";

    public string ModelPathHelp => "Path to the .gguf model file.";

    public string? ValidateInstallFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return $"The folder '{folderPath}' does not exist.";

        return null;
    }
}
