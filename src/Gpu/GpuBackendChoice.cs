using GHelper.Linux.Helpers;
using GHelper.Linux.Platform;

namespace GHelper.Linux.Gpu;

/// <summary>How ghelper switches the dGPU off. Config and marker store it as "asus-wmi", "pci" or "ebpf".</summary>
public enum GpuBackendKind { AsusWmi, Pci, Ebpf }

/// <summary>
/// Which dGPU backend is in use; the only writer of the gpu_backend config. The boot
/// service follows /etc/ghelper/backend: a user pick writes that marker first, while
/// the automatic fallbacks (first-start PCI, leaving eBPF) only follow it.
/// </summary>
internal static class GpuBackendChoice
{
    // Set by upstream builds while the app picked the backend; cleared at startup.
    private const string AutoKey = "gpu_backend_auto";

    /// <summary>Config and marker text of a backend.</summary>
    internal static string Name(GpuBackendKind backend) => backend switch
    {
        GpuBackendKind.Pci => "pci",
        GpuBackendKind.Ebpf => "ebpf",
        _ => "asus-wmi",
    };

    /// <summary>Backend from config or marker text; null when empty or unknown.</summary>
    internal static GpuBackendKind? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "asus-wmi" => GpuBackendKind.AsusWmi,
        "pci" => GpuBackendKind.Pci,
        "ebpf" => GpuBackendKind.Ebpf,
        _ => null,
    };

    /// <summary>Startup: an unset backend is the ASUS firmware one (Windows G-Helper behaviour),
    /// or PCI without ASUS firmware. eBPF is only ever the user's pick. A user pick is kept.</summary>
    internal static void ResolveAtStartup()
    {
        // Upstream builds marked their own automatic eBPF pick; the fork never replaces a backend.
        AppConfig.Set(AutoKey, 0);
        bool unset = string.IsNullOrWhiteSpace(AppConfig.GetString("gpu_backend"));
        if (unset && !AppConfig.HasAsusPlatformDevice())
        {
            AppConfig.Set("gpu_backend", Name(GpuBackendKind.Pci));
            Logger.WriteLine("GpuBackendChoice: no ASUS platform device - gpu_backend=pci");
        }
    }

    /// <summary>Switch the backend: marker first, then config. False leaves both as they were.</summary>
    internal static bool Select(GpuBackendKind backend)
    {
        // The MUX latch is real firmware state, so a backend change keeps it.
        if (!GpuBootFiles.SetBackend(backend))
        {
            Logger.WriteLine($"GpuBackendChoice: marker not saved, staying on {Name(AppConfig.GetGpuBackend())}");
            return false;
        }
        AppConfig.Set("gpu_backend", Name(backend));
        AppConfig.Set(AutoKey, 0);
        AppConfig.Flush();
        Logger.WriteLine($"GpuBackendChoice: gpu_backend={Name(backend)}");
        return true;
    }

    /// <summary>eBPF cannot stay: the config takes the marker's other backend, else the fallback. Returns it.</summary>
    internal static GpuBackendKind LeaveBpf()
    {
        GpuBackendKind? marker = GpuBootFiles.ReadBackend();
        GpuBackendKind backend = marker is GpuBackendKind.AsusWmi or GpuBackendKind.Pci ? marker.Value : Fallback();
        AppConfig.Set("gpu_backend", Name(backend));
        Logger.WriteLine($"GpuBackendChoice: leaving ebpf - gpu_backend={Name(backend)}");
        return backend;
    }

    /// <summary>No backend box ticked means eBPF, unless this kernel or build can never run it.</summary>
    internal static GpuBackendKind WhenUnticked()
        => Block.GpuBlockCapability.IsHardBlock(Block.GpuBlockCapability.UnavailableKey()) ? Fallback() : GpuBackendKind.Ebpf;

    // Backend when eBPF cannot run: MUX mode on ASUS, PCI elsewhere.
    private static GpuBackendKind Fallback() => AppConfig.HasAsusPlatformDevice() ? GpuBackendKind.AsusWmi : GpuBackendKind.Pci;
}
