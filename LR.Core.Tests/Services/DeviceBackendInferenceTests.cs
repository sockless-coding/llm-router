using System.Runtime.Versioning;

using LR.Core.Models;
using LR.Core.Services;
using LR.Providers.LlamaCpp;
using LR.Providers.Vllm;

using static LR.Core.Services.ComputeDeviceService;

namespace LR.Core.Tests.Services;

[SupportedOSPlatform("windows")]
public class DeviceBackendInferenceTests
{
    [Fact]
    public void IntelGpu_WithOpenClDriver_GetsOpenVino_WithoutAnyToolkit()
    {
        var backends = InferBackends(DeviceVendor.Intel, ComputeDeviceKind.Gpu, new DetectedRuntimes(Vulkan: true, LevelZero: true, IntelOpenCl: true));
        Assert.Equal([BackendType.Sycl, BackendType.Vulkan, BackendType.OpenVino], backends);
    }

    [Fact]
    public void IntelGpu_WithoutOpenClDriver_GetsNoOpenVino()
    {
        var backends = InferBackends(DeviceVendor.Intel, ComputeDeviceKind.Gpu, new DetectedRuntimes(Vulkan: true, LevelZero: true));
        Assert.DoesNotContain(BackendType.OpenVino, backends);
    }

    [Fact]
    public void IntelNpu_GetsOpenVino_OnlyWhenItsDriverWorks()
    {
        Assert.Equal([BackendType.OpenVino], InferBackends(DeviceVendor.Intel, ComputeDeviceKind.Npu, new DetectedRuntimes(Vulkan: true)));
        Assert.Empty(InferBackends(DeviceVendor.Intel, ComputeDeviceKind.Npu, new DetectedRuntimes(DriverWorking: false)));
    }

    [Fact]
    public void OtherVendorsNpus_GetNothing()
    {
        Assert.Empty(InferBackends(DeviceVendor.Amd, ComputeDeviceKind.Npu, new DetectedRuntimes(Vulkan: true)));
    }

    [Fact]
    public void OpenCl_IsNeverOfferedForNonIntelGpus()
    {
        var backends = InferBackends(DeviceVendor.Nvidia, ComputeDeviceKind.Gpu, new DetectedRuntimes(Vulkan: true, Cuda: true, IntelOpenCl: true));
        Assert.Equal([BackendType.Cuda, BackendType.Vulkan], backends);
    }

    [Fact]
    public void AmdGpu_GetsHipWhenTheRuntimeIsThere()
    {
        Assert.Equal([BackendType.Hip, BackendType.Vulkan], InferBackends(DeviceVendor.Amd, ComputeDeviceKind.Gpu, new DetectedRuntimes(Vulkan: true, Hip: true)));
    }
}

public class EngineRecommenderTests
{
    private static readonly LR.Core.Interfaces.IEngineDescriptor[] All = [new LlamaCppEngineDescriptor(), new VllmEngineDescriptor()];

    private static ComputeDevice Device(DeviceVendor vendor, ComputeDeviceKind kind) =>
        new() { InstanceId = "x", Name = "x", Vendor = vendor, Kind = kind };

    [Fact]
    public void IntelNpu_IsRecommendedLlamaCppOpenVinoOnly()
    {
        var recs = EngineRecommender.For(Device(DeviceVendor.Intel, ComputeDeviceKind.Npu), All, []);
        var rec = Assert.Single(recs);
        Assert.Equal((ServerEngine.LlamaCpp, BackendType.OpenVino), (rec.Engine, rec.Backend));
    }

    [Fact]
    public void NvidiaGpu_IncludesVllm()
    {
        var recs = EngineRecommender.For(Device(DeviceVendor.Nvidia, ComputeDeviceKind.Gpu), All, []);
        Assert.Contains(recs, r => r.Engine == ServerEngine.Vllm && r.Backend == BackendType.Cuda);
        Assert.Contains(recs, r => r.Engine == ServerEngine.LlamaCpp && r.Backend == BackendType.Cuda);
    }

    [Fact]
    public void Installed_OnlyCountsReadyLocalBuildsOfTheSameEngineAndBackend()
    {
        EngineBuild[] builds =
        [
            new() { Engine = ServerEngine.LlamaCpp, BackendType = BackendType.Sycl, Status = EngineBuildStatus.Ready },
            new() { Engine = ServerEngine.LlamaCpp, BackendType = BackendType.Vulkan, Status = EngineBuildStatus.Error },
            new() { Engine = ServerEngine.LlamaCpp, BackendType = BackendType.OpenVino, Status = EngineBuildStatus.Ready, AgentId = Guid.NewGuid() },
            new() { Engine = ServerEngine.Vllm, BackendType = BackendType.Sycl, Status = EngineBuildStatus.Ready },
        ];

        var recs = EngineRecommender.For(Device(DeviceVendor.Intel, ComputeDeviceKind.Gpu), All, builds);

        Assert.Equal([BackendType.Sycl], recs.Where(r => r.Installed).Select(r => r.Backend));
        Assert.Equal(3, recs.Count);
    }

    [Fact]
    public void UnknownVendor_GetsNoRecommendations()
    {
        Assert.Empty(EngineRecommender.For(Device(DeviceVendor.Unknown, ComputeDeviceKind.Gpu), All, []));
    }
}

public class EngineRecommenderForEngineTests
{
    private static ComputeDevice Device(string name, DeviceVendor vendor, ComputeDeviceKind kind = ComputeDeviceKind.Gpu, bool enabled = true) =>
        new() { InstanceId = name, Name = name, Vendor = vendor, Kind = kind, IsEnabled = enabled };

    [Fact]
    public void GroupsDevicesPerBackend_AndSkipsDisabledOnes()
    {
        ComputeDevice[] devices =
        [
            Device("Arc", DeviceVendor.Intel),
            Device("AI Boost", DeviceVendor.Intel, ComputeDeviceKind.Npu),
            Device("RTX", DeviceVendor.Nvidia),
            Device("Radeon", DeviceVendor.Amd, enabled: false),
        ];

        var recs = EngineRecommender.ForEngine(new LlamaCppEngineDescriptor(), devices);

        Assert.Equal([BackendType.Sycl, BackendType.Vulkan, BackendType.OpenVino, BackendType.Cuda], recs.Select(r => r.Backend));
        Assert.Equal(["Arc", "RTX"], recs.Single(r => r.Backend == BackendType.Vulkan).DeviceNames);
        Assert.Equal(["Arc", "AI Boost"], recs.Single(r => r.Backend == BackendType.OpenVino).DeviceNames);
        Assert.DoesNotContain(recs, r => r.Backend == BackendType.Hip);
    }
}
