using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

using Microsoft.Win32;

using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Enumerates GPU/NPU devices via WMI (Win32_PnPEntity) and toggles their enabled state via
/// pnputil.exe. Both operations require the process to run elevated (or as the LocalSystem
/// Windows Service) — pnputil reports a non-zero exit code otherwise, which is surfaced back
/// as the returned error message rather than thrown.
/// </summary>
[SupportedOSPlatform("windows")]
public partial class ComputeDeviceService : IComputeDeviceService
{
    // Win32_PnPEntity.ConfigManagerErrorCode value Windows uses for "This device is disabled."
    // (CM_PROB_DISABLED) — the standard way to tell a disabled device apart from a working one.
    private const uint CM_PROB_DISABLED = 22;

    // "NPU" needs a word boundary — a plain Contains("NPU") also matches "USB Input Device"
    // (the letters "npu" fall consecutively inside "Input").
    [GeneratedRegex(@"\bNPU\b", RegexOptions.IgnoreCase)]
    private static partial Regex NpuWordRegex();

    private static readonly string[] NpuPhraseHints =
    {
        "AI Boost", "Neural Processor", "Neural Processing", "IPU 6"
    };

    // Matches the "VEN_xxxx&DEV_xxxx" hardware-id fragment out of a PNPDeviceID, used to find
    // the matching driver key under the display class registry (see TryGetVramBytes).
    [GeneratedRegex(@"VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}", RegexOptions.IgnoreCase)]
    private static partial Regex HardwareIdRegex();

    private const string DisplayClassRegistryKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public Task<IReadOnlyList<ComputeDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult<IReadOnlyList<ComputeDevice>>(Array.Empty<ComputeDevice>());

        var devices = new List<ComputeDevice>();

        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, DeviceID, Manufacturer, PNPClass, ConfigManagerErrorCode, Status FROM Win32_PnPEntity");
        using var results = searcher.Get();

        foreach (var obj in results.Cast<ManagementBaseObject>())
        {
            using (obj)
            {
                var name = obj["Name"] as string;
                var deviceId = obj["DeviceID"] as string;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(deviceId))
                    continue;

                var pnpClass = obj["PNPClass"] as string;
                var kind = ClassifyDevice(name, pnpClass);
                if (kind is null)
                    continue;

                var errorCode = obj["ConfigManagerErrorCode"] is { } raw ? Convert.ToUInt32(raw) : 0u;
                var manufacturer = obj["Manufacturer"] as string;
                var vendor = DetectVendor(name, manufacturer);
                var driver = kind == ComputeDeviceKind.Gpu ? TryReadDisplayDriver(deviceId) : null;

                devices.Add(new ComputeDevice
                {
                    InstanceId = deviceId,
                    Name = name,
                    Manufacturer = manufacturer,
                    Kind = kind.Value,
                    Vendor = vendor,
                    IsEnabled = errorCode != CM_PROB_DISABLED,
                    StatusText = obj["Status"] as string,
                    VramBytes = driver?.VramBytes,
                    SupportedBackends = GetSupportedBackends(vendor, kind.Value, driver, driverWorking: errorCode == 0),
                    HasDisplayAttached = kind == ComputeDeviceKind.Gpu && errorCode != CM_PROB_DISABLED
                        ? TryHasDisplayAttached(deviceId)
                        : null,
                    PciAddress = kind == ComputeDeviceKind.Gpu ? TryGetPciAddress(deviceId) : null,
                });
            }
        }

        IReadOnlyList<ComputeDevice> ordered = devices
            .OrderBy(d => d.Kind)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Task.FromResult(ordered);
    }

    public async Task<(bool Success, string? Error)> SetDeviceEnabledAsync(string instanceId, bool enabled, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "Device control is only supported on Windows.");

        if (string.IsNullOrWhiteSpace(instanceId))
            return (false, "Missing device instance ID.");

        var psi = new ProcessStartInfo("pnputil.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(enabled ? "/enable-device" : "/disable-device");
        psi.ArgumentList.Add(instanceId);

        using var process = Process.Start(psi);
        if (process is null)
            return (false, "Failed to start pnputil.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode == 0)
            return (true, null);

        var message = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
        return (false, string.IsNullOrWhiteSpace(message)
            ? $"pnputil exited with code {process.ExitCode}. This usually means the app isn't running elevated."
            : message.Trim());
    }

    private static ComputeDeviceKind? ClassifyDevice(string name, string? pnpClass)
    {
        if (string.Equals(pnpClass, "Display", StringComparison.OrdinalIgnoreCase))
            return ComputeDeviceKind.Gpu;

        if (string.Equals(pnpClass, "Neural processors", StringComparison.OrdinalIgnoreCase))
            return ComputeDeviceKind.Npu;

        if (NpuWordRegex().IsMatch(name) || Array.Exists(NpuPhraseHints, hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase)))
            return ComputeDeviceKind.Npu;

        return null;
    }

    // "ATI" needs a word boundary — a plain Contains("ATI") also matches "Intel Corporation"
    // (the letters "ati" fall consecutively inside "Corporation"), the same class of false
    // positive as the earlier "NPU"-inside-"Input" bug.
    [GeneratedRegex(@"\bATI\b", RegexOptions.IgnoreCase)]
    private static partial Regex AtiWordRegex();

    private static DeviceVendor DetectVendor(string name, string? manufacturer)
    {
        var text = $"{name} {manufacturer}";
        if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return DeviceVendor.Nvidia;
        if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            return DeviceVendor.Intel;
        if (text.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            AtiWordRegex().IsMatch(text))
            return DeviceVendor.Amd;
        return DeviceVendor.Unknown;
    }

    /// <summary>
    /// What a GPU's display driver records about itself in its own registry key: the VRAM size and
    /// the compute runtimes it ships. Each value is null when the driver doesn't write it.
    /// </summary>
    private sealed record DisplayDriverInfo(long? VramBytes, string? LevelZeroDriverPath, string? OpenClDriverPath);

    /// <summary>
    /// Reads the display driver's registry key for this device. Win32_VideoController.AdapterRAM is
    /// a 32-bit value that overflows/clamps for cards with more than ~4GB VRAM, so the accurate value
    /// comes from here — modern NVIDIA/AMD/Intel drivers all write a QWORD. The same key names the
    /// Level Zero and OpenCL drivers the graphics driver installed for this device (they live in the
    /// DriverStore, not System32), which tells SYCL and OpenVINO support apart per device.
    /// </summary>
    private static DisplayDriverInfo? TryReadDisplayDriver(string instanceId)
    {
        // Reading these keys is best-effort: on some machines individual driver subkeys carry
        // ACLs that deny the current (non-elevated) user read access, which surfaces as
        // SecurityException/UnauthorizedAccessException. Missing driver details must never take
        // down the Devices page, so swallow those and report null.
        try
        {
            // The device's own Enum key names its driver key exactly ("{class guid}\0000"), which
            // also tells two identical cards apart.
            using (var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}"))
            {
                if (enumKey?.GetValue("Driver") is string driver && !string.IsNullOrWhiteSpace(driver))
                {
                    using var driverKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driver}");
                    if (driverKey is not null)
                        return ReadDriverInfo(driverKey);
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            // Fall back to matching the hardware ID below.
        }

        var hwIdMatch = HardwareIdRegex().Match(instanceId);
        if (!hwIdMatch.Success)
            return null;

        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassRegistryKey);
            if (classKey is null)
                return null;

            foreach (var subKeyName in classKey.GetSubKeyNames())
            {
                RegistryKey? subKey = null;
                try
                {
                    subKey = classKey.OpenSubKey(subKeyName);
                    var matchingDeviceId = subKey?.GetValue("MatchingDeviceId") as string;
                    if (matchingDeviceId is null || !matchingDeviceId.Contains(hwIdMatch.Value, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var info = ReadDriverInfo(subKey!);
                    if (info.VramBytes is not null)
                        return info;
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
                {
                    // This particular driver subkey is unreadable — skip it and keep looking.
                }
                finally
                {
                    subKey?.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return null;
        }

        return null;
    }

    private static DisplayDriverInfo ReadDriverInfo(RegistryKey key) => new(
        key.GetValue("HardwareInformation.qwMemorySize") is long vram && vram > 0 ? vram : null,
        NonEmpty(key.GetValue("LevelZeroDriverPath")),
        NonEmpty(key.GetValue("OpenCLDriverName")));

    // Driver path values are REG_SZ, or REG_MULTI_SZ on some driver versions.
    private static string? NonEmpty(object? value) => value switch
    {
        string s when !string.IsNullOrWhiteSpace(s) => s,
        string[] a => a.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
        _ => null,
    };

    // --- Attached-monitor detection (cfgmgr32 device tree) ---

    private const int CR_SUCCESS = 0;

    // GUID_DEVCLASS_MONITOR — the setup class every real (or dummy-plug) monitor devnode has.
    private static readonly Guid MonitorClassGuid = new("4d36e96e-e325-11ce-bfc1-08002be10318");

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Child(out uint child, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Sibling(out uint sibling, uint devInst, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint propertyType, out uint buffer, ref uint bufferSize, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern int CM_Get_DevNode_PropertyGuid(uint devInst, ref DEVPROPKEY key, out uint propertyType, out Guid buffer, ref uint bufferSize, uint flags);

    // Property set holding DEVPKEY_Device_ClassGuid (10, DEVPROP_TYPE_GUID), DEVPKEY_Device_BusNumber
    // (23) and DEVPKEY_Device_Address (30), the last two DEVPROP_TYPE_UINT32.
    private static readonly Guid DevicePropertyGuid = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    private static Guid? TryGetClassGuid(uint devInst)
    {
        var key = new DEVPROPKEY { fmtid = DevicePropertyGuid, pid = 10 };
        uint size = 16;
        return CM_Get_DevNode_PropertyGuid(devInst, ref key, out _, out var value, ref size, 0) == CR_SUCCESS ? value : null;
    }

    private static uint? TryGetUInt32Property(uint devInst, uint pid)
    {
        var key = new DEVPROPKEY { fmtid = DevicePropertyGuid, pid = pid };
        uint size = sizeof(uint);
        return CM_Get_DevNode_PropertyW(devInst, ref key, out _, out var value, ref size, 0) == CR_SUCCESS ? value : null;
    }

    /// <summary>
    /// The GPU's PCI location as <c>bb:dd.f</c> (lowercase hex, no domain) — the form the bundled
    /// keep-alive's <c>--device</c> accepts and matches against SYCL's own PCI address, so
    /// two identical cards can still be told apart. For PCI devices, DEVPKEY_Device_Address
    /// packs the device number in the high word and the function in the low word.
    /// </summary>
    private static string? TryGetPciAddress(string instanceId)
    {
        if (!instanceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            if (CM_Locate_DevNodeW(out var devInst, instanceId, 0) != CR_SUCCESS)
                return null;
            if (TryGetUInt32Property(devInst, 23) is not { } bus || TryGetUInt32Property(devInst, 30) is not { } address)
                return null;
            return $"{bus:x2}:{address >> 16:x2}.{address & 0xFFFF:x1}";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// A display adapter enumerates each connected monitor as a child devnode of the Monitor setup
    /// class; unplugging the monitor removes it from the (present-devices-only) device tree.
    /// Walking the GPU's children therefore answers "is a screen attached to this card" without
    /// needing an interactive desktop session, so it also works when the router runs as a service
    /// in session 0. A dummy HDMI/DP plug shows up as a monitor too, which is correct — it also
    /// keeps the driver from dropping VRAM.
    ///
    /// Matching on the class rather than the <c>DISPLAY\</c> instance-ID prefix matters: Intel Arc
    /// drivers also enumerate non-monitor children under that prefix (<c>DISPLAY\INTC_HECI_2</c>,
    /// the firmware interface, and <c>DISPLAY\INTC_PMT</c>, telemetry), both of class System.
    /// </summary>
    private static bool? TryHasDisplayAttached(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out var adapter, instanceId, 0) != CR_SUCCESS)
                return null;

            if (CM_Get_Child(out var child, adapter, 0) != CR_SUCCESS)
                return false;

            do
            {
                if (TryGetClassGuid(child) == MonitorClassGuid)
                    return true;
            }
            while (CM_Get_Sibling(out child, child, 0) == CR_SUCCESS);

            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool RuntimeDllInstalled(string fileName) =>
        File.Exists(Path.Combine(Environment.SystemDirectory, fileName));

    /// <summary>
    /// Which compute runtimes were found for one device: from its own driver key where the driver
    /// records them, otherwise from well-known DLLs in System32.
    /// </summary>
    public sealed record DetectedRuntimes(
        bool Vulkan = false, bool Cuda = false, bool LevelZero = false, bool IntelOpenCl = false, bool Hip = false, bool DriverWorking = true);

    private static IReadOnlyList<BackendType> GetSupportedBackends(DeviceVendor vendor, ComputeDeviceKind kind, DisplayDriverInfo? driver, bool driverWorking) =>
        InferBackends(vendor, kind, new DetectedRuntimes(
            Vulkan: RuntimeDllInstalled("vulkan-1.dll"),
            Cuda: vendor == DeviceVendor.Nvidia && RuntimeDllInstalled("nvcuda.dll"),
            // The Level Zero loader (ze_loader.dll) is normally app-bundled; the GPU driver installs
            // its own Level Zero driver into the DriverStore and records it in the device's key.
            LevelZero: driver?.LevelZeroDriverPath is not null || RuntimeDllInstalled("ze_loader.dll") || RuntimeDllInstalled("ze_intel_gpu64.dll"),
            IntelOpenCl: vendor == DeviceVendor.Intel && driver?.OpenClDriverPath is not null,
            // The HIP runtime ships with the Adrenalin driver and the HIP SDK, named after the ROCm
            // major version (amdhip64_6.dll, amdhip64_7.dll, ...).
            Hip: vendor == DeviceVendor.Amd && AnyRuntimeDllInstalled("amdhip64*.dll"),
            DriverWorking: driverWorking));

    /// <summary>
    /// Infers which backends a device could likely serve, from its vendor and kind plus the
    /// runtimes found for it. A hint for picking a build, not a guarantee one runs.
    /// <list type="bullet">
    ///   <item>OpenVINO needs no toolkit install: llama.cpp's OpenVINO release bundles the runtime.
    ///   On an Intel GPU, OpenVINO's GPU plugin runs on Intel's OpenCL driver; on an Intel NPU, its
    ///   NPU plugin runs on the NPU driver, so a working NPU device is enough.</item>
    ///   <item>OpenCL itself isn't offered: llama.cpp's OpenCL backend targets Qualcomm Adreno.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<BackendType> InferBackends(DeviceVendor vendor, ComputeDeviceKind kind, DetectedRuntimes found)
    {
        var backends = new List<BackendType>();

        if (kind == ComputeDeviceKind.Npu)
        {
            if (vendor == DeviceVendor.Intel && found.DriverWorking)
                backends.Add(BackendType.OpenVino);
            return backends;
        }

        switch (vendor)
        {
            case DeviceVendor.Nvidia:
                if (found.Cuda)
                    backends.Add(BackendType.Cuda);
                break;
            case DeviceVendor.Intel:
                if (found.LevelZero)
                    backends.Add(BackendType.Sycl);
                break;
            case DeviceVendor.Amd:
                if (found.Hip)
                    backends.Add(BackendType.Hip);
                break;
        }

        if (found.Vulkan)
            backends.Add(BackendType.Vulkan);

        if (vendor == DeviceVendor.Intel && found.IntelOpenCl)
            backends.Add(BackendType.OpenVino);

        return backends;
    }

    private static bool AnyRuntimeDllInstalled(string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(Environment.SystemDirectory, pattern).Any();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
