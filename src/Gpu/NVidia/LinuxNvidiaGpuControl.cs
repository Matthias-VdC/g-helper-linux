using System.Globalization;
using System.Text.RegularExpressions;
using GHelper.Linux.I18n;

using GHelper.Linux.Platform;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.Gpu.NVidia;

/// <summary>
/// Linux NVIDIA GPU control using:
///   - nvidia-smi CLI for monitoring and clock limits
///   - /sys/class/hwmon/ nvidia hwmon for temperature
///   - nvidia-settings for clock offsets (requires X11)
/// 
/// Requires nvidia proprietary driver to be installed.
/// nvidia-smi is the most reliable cross-version approach on Linux.
/// 
/// NVML P/Invoke is possible but nvidia-smi is always present when the driver is
/// installed and handles version compatibility automatically.
/// </summary>
public class LinuxNvidiaGpuControl : IGpuControl
{
    private string? _hwmonDir;
    private string? _gpuName;
    private bool _available;

    public string Vendor => "NVIDIA";

    public LinuxNvidiaGpuControl()
    {
        _hwmonDir = SysfsHelper.FindHwmonByName("nvidia");
        _gpuName = ReadGpuName();
        // Without nvidia-smi there is no load, power or clock reading.
        _available = !string.IsNullOrEmpty(_gpuName) && HasNvidiaSmi();

        if (_available)
        {
            Helpers.Logger.WriteLine($"NVIDIA GPU found: {_gpuName ?? "unknown"}");
        }
        else
        {
            Helpers.Logger.WriteLine("NVIDIA GPU not available (driver not loaded, nvidia-smi not found or no GPU)");
        }
    }

    public bool IsAvailable() => _available;

    // Counts GPU changes (XG Mobile): the name and nvml-info of the GPU before do not count any more.
    private static int _gpuChanges;
    private int _nameFrom = Volatile.Read(ref _gpuChanges);

    public string? GetGpuName()
    {
        int gpu = Volatile.Read(ref _gpuChanges);
        if (_nameFrom != gpu && ReadGpuName() is { } name)
        {
            _gpuName = name;
            _nameFrom = gpu;
        }
        return _gpuName;
    }

    // one nvml-temp spawn per second, shared by every temperature reader
    private const int NvmlTempCacheMs = 1000;
    private static readonly object _nvmlTempLock = new();
    private static long _nvmlTempAt = -NvmlTempCacheMs;
    private static int _nvmlTemp = -1;

    /// <summary>
    /// Fast GPU temp read via gpu-helper nvml-temp (~5ms, no nvidia-smi fork).
    /// Returns the temperature in Celsius or -1 on failure.
    /// Usable as a static fallback from both ASUS and Lenovo WMI backends.
    /// </summary>
    public static int GetTempViaNvml()
    {
        if (GpuQueryGate.IsPaused || IsDriverUnresponsive)
            return -1;
        if (!Directory.Exists("/sys/module/nvidia"))
            return -1;
        if (ShouldSkipDgpuPoll())
            return -1;
        if (!Helpers.AppConfig.IsNotFalse("dgpu_monitor"))
            return -1;
        if (!NvidiaProcessScanner.EnsureHelper())
            return -1;
        // Callers are workers: a second one waits for the read that runs.
        lock (_nvmlTempLock)
        {
            if (Environment.TickCount64 - _nvmlTempAt >= NvmlTempCacheMs)
            {
                _nvmlTemp = ReadNvmlTemp();
                _nvmlTempAt = Environment.TickCount64;
            }
            return _nvmlTemp;
        }
    }

    private static int ReadNvmlTemp()
    {
        try
        {
            // Periodic poll: never escalate interactively (issue #146).
            string? output = SysfsHelper.RunSudoOrPkexec(
                SysfsHelper.GpuHelperPath, new[] { "nvml-temp" }, allowPkexec: false);
            if (string.IsNullOrWhiteSpace(output))
                return -1;
            int temp = -1;
            foreach (var token in output.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(token.AsSpan(token.IndexOf('=') + 1), out int value) || value <= 0)
                    continue;
                if (token.StartsWith("temp=", StringComparison.Ordinal))
                    temp = value;
                else if (token.StartsWith("util=", StringComparison.Ordinal))
                    NoteDgpuLoad(Environment.TickCount64);
            }
            return temp;
        }
        catch { }
        return -1;
    }

    // Temperature

    public int? GetCurrentTemp()
    {
        // Method 1: hwmon sysfs (fastest, no process spawn)
        if (_hwmonDir != null)
        {
            int temp = SysfsHelper.ReadInt(Path.Combine(_hwmonDir, "temp1_input"), -1);
            if (temp > 0)
                return temp / 1000;
        }

        // Method 2: nvidia-smi
        return GetTempViaSmi();
    }

    /// <summary>GPU temperature from nvidia-smi: slower than nvml-temp, needs no gpu-helper.</summary>
    public static int? GetTempViaSmi()
    {
        // Driver 620 reports a fraction (49.54).
        var output = RunNvidiaSmi("--query-gpu=temperature.gpu", "--format=csv,noheader,nounits");
        if (double.TryParse(output, CultureInfo.InvariantCulture, out double temp))
            return (int)Math.Round(temp);

        return null;
    }

    // one nvidia-smi spawn per monitor tick, shared by load, power and VRAM
    private const int SmiStatsCacheMs = 500;
    private readonly object _smiStatsLock = new();
    private long _smiStatsAt = -SmiStatsCacheMs;
    private string[] _smiStats = [];

    /// <summary>utilization.gpu, power.draw, memory.used, memory.total; empty when nvidia-smi fails.</summary>
    private string[] SmiStats()
    {
        // Callers are workers: a second one waits for the read that runs.
        lock (_smiStatsLock)
        {
            if (Environment.TickCount64 - _smiStatsAt >= SmiStatsCacheMs)
            {
                _smiStats = RunNvidiaSmi("--query-gpu=utilization.gpu,power.draw,memory.used,memory.total",
                    "--format=csv,noheader,nounits")?.Split(',', StringSplitOptions.TrimEntries) ?? [];
                _smiStatsAt = Environment.TickCount64;
            }
            return _smiStats;
        }
    }

    // Utilization

    public int? GetGpuUse()
    {
        var p = SmiStats();
        if (p.Length == 4 && int.TryParse(p[0], out int usage))
            return usage;

        return null;
    }

    public int? GetVramUse()
    {
        var p = SmiStats();
        if (p.Length == 4 && int.TryParse(p[2], out int used)
            && int.TryParse(p[3], out int total) && total > 0)
            return (int)Math.Round(used * 100.0 / total);

        return null;
    }

    // Clocks

    public int? GetCurrentClock()
    {
        var output = RunNvidiaSmi("--query-gpu=clocks.current.graphics", "--format=csv,noheader,nounits");
        if (output != null && int.TryParse(output.Trim(), out int clock))
            return clock;

        return null;
    }

    public int? GetCurrentMemoryClock()
    {
        var output = RunNvidiaSmi("--query-gpu=clocks.current.memory", "--format=csv,noheader,nounits");
        if (output != null && int.TryParse(output.Trim(), out int clock))
            return clock;

        return null;
    }

    // Power

    public int? GetCurrentPower()
    {
        var p = SmiStats();
        if (p.Length == 4 && double.TryParse(p[1], CultureInfo.InvariantCulture, out double watts))
            return (int)Math.Round(watts);

        return null;
    }

    // Clock Offsets

    public void SetCoreClockOffset(int offsetMhz)
    {
        if (!_available)
            return;

        // nvidia-settings requires X11. On X11, this works:
        // nvidia-settings -a "[gpu:0]/GPUGraphicsClockOffsetAllPerformanceLevels=<offset>"
        // On Wayland, we need nvidia-smi or coolbits
        var result = SysfsHelper.RunCommand("nvidia-settings",
            $"-a \"[gpu:0]/GPUGraphicsClockOffsetAllPerformanceLevels={offsetMhz}\"");

        if (result == null)
        {
            // Fallback: try nvidia-smi lock-gpu-clocks with offset
            // This is less precise but works on Wayland
            Helpers.Logger.WriteLine($"NVIDIA: nvidia-settings not available, GPU core offset not set");
            return;
        }

        Helpers.Logger.WriteLine($"NVIDIA: Set core clock offset to {offsetMhz} MHz");
    }

    public void SetMemoryClockOffset(int offsetMhz)
    {
        if (!_available)
            return;

        var result = SysfsHelper.RunCommand("nvidia-settings",
            $"-a \"[gpu:0]/GPUMemoryTransferRateOffsetAllPerformanceLevels={offsetMhz}\"");

        if (result == null)
        {
            Helpers.Logger.WriteLine($"NVIDIA: nvidia-settings not available, GPU memory offset not set");
            return;
        }

        Helpers.Logger.WriteLine($"NVIDIA: Set memory clock offset to {offsetMhz} MHz");
    }

    /// <summary>
    /// Query GPU power limits: (defaultW, minW, maxW, enforcedW).
    /// Returns null if unavailable.
    /// </summary>
    public (int defaultW, int minW, int maxW, int enforcedW)? GetPowerLimits()
    {
        return ParsePowerLimits(QueryPowerLimits());
    }

    // From the last good answer: a reset must not depend on nvidia-smi answering right then.
    private static int? _defaultPowerW;

    public static bool DefaultPowerLimitKnown => _defaultPowerW != null;

    public int? GetDefaultPowerLimit() => GetPowerLimits()?.defaultW ?? _defaultPowerW;

    /// <summary>True after this session set a power limit, until the default is back.</summary>
    public static bool HasPowerLimit { get; private set; }

    internal static void NotePowerLimit(int watts) => HasPowerLimit = watts != _defaultPowerW;

    /// <summary>The driver is unloaded: its power limit is gone too.</summary>
    internal static void NoteDriverGone() => HasPowerLimit = false;

    /// <summary>The driver knows no fan. Laptops: one [N/A] answer is enough.</summary>
    internal static bool NoDriverFan;

    internal static int? ParseFanPercent(string? output)
    {
        // Only ever set here: a failed query (null) does not say there is a fan.
        if (output != null && (output.Contains("N/A", StringComparison.Ordinal)
            || output.Contains("Not Supported", StringComparison.OrdinalIgnoreCase)))
            NoDriverFan = true;
        return int.TryParse(output, out int percent) && percent >= 0 ? percent : null;
    }

    /// <summary>Another GPU is in place now (XG Mobile): forget what the one before it said.</summary>
    internal static void NoteGpuChanged()
    {
        Interlocked.Increment(ref _gpuChanges);
        ResetSmiBreaker();
        _defaultPowerW = null;
        HasPowerLimit = false;
        NoDriverFan = false;
    }

    private static string? QueryPowerLimits() => RunNvidiaSmi(
        "--query-gpu=power.default_limit,power.min_limit,power.max_limit,enforced.power.limit",
        "--format=csv,noheader,nounits");

    private static (int defaultW, int minW, int maxW, int enforcedW)? ParsePowerLimits(string? output)
    {
        if (output == null)
            return null;

        var parts = output.Split(',');
        if (parts.Length < 4)
            return null;

        double ParseW(string s)
        {
            s = s.Trim();
            if (double.TryParse(s, CultureInfo.InvariantCulture, out double v))
                return v;
            return -1;
        }

        var def = ParseW(parts[0]);
        var min = ParseW(parts[1]);
        var max = ParseW(parts[2]);
        var enf = ParseW(parts[3]);

        if (def < 0 || min < 0 || max < 0)
            return null;
        // Any card reporting a default over 1000W has no real power management.
        if (def > 1000)
            return null;
        _defaultPowerW = (int)Math.Round(def);
        return (_defaultPowerW.Value, (int)Math.Round(min), (int)Math.Round(max), (int)Math.Round(enf));
    }

    /// <summary>
    /// Apply power limit and clock lock in a single pkexec call.
    /// clockLockMhz &lt;= 0 means reset clock lock.
    /// </summary>
    public void ApplyGpuSettings(int powerW, int clockLockMhz) => ApplyAll(powerW, clockLockMhz, null, null);

    /// <summary>True after this session set a GPU clock lock, until a reset.</summary>
    public bool HasClockLock { get; private set; }

    /// <summary>True after this session set clock offsets, until a reset to 0.</summary>
    public bool HasClockOffsets { get; private set; }

    // interactive: false for auto-apply paths (startup, mode change) so a
    // broken sudoers degrades to a logged skip instead of an auth dialog.
    public void ApplyAll(int? powerW, int clockLockMhz, int? coreOffsetMhz, int? memOffsetMhz, bool interactive = true)
    {
        if (!_available)
            return;

        int cmdCount = 0;
        int okCount = 0;
        string? nvmlResult = null;

        if (powerW != null)
        {
            var caps = GetCapabilities();
            if (caps.PowerLimit || !CapabilitiesKnown)
            {
                cmdCount++;
                var r = SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "smi", "-pl", powerW.Value.ToString() }, allowPkexec: interactive);
                if (r != null)
                {
                    okCount++;
                    NotePowerLimit(powerW.Value);
                }
                else
                    Helpers.Logger.WriteLine($"NVIDIA: nvidia-smi -pl {powerW.Value} FAILED");
            }
        }
        if (clockLockMhz > 0)
        {
            cmdCount++;
            int lock_ = Math.Clamp(clockLockMhz, 200, 3000);
            var r = SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "smi", "-lgc", $"0,{lock_}" }, allowPkexec: interactive);
            HasClockLock |= r != null;
            if (r != null)
                okCount++;
            else
                Helpers.Logger.WriteLine($"NVIDIA: nvidia-smi -lgc 0,{lock_} FAILED");
        }
        else if (clockLockMhz == 0)
        {
            cmdCount++;
            var r = SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "smi", "-rgc" }, allowPkexec: interactive);
            HasClockLock &= r == null;
            if (r != null)
                okCount++;
            else
                Helpers.Logger.WriteLine("NVIDIA: nvidia-smi -rgc FAILED");
        }
        if (coreOffsetMhz != null || memOffsetMhz != null)
        {
            if (!NvidiaProcessScanner.EnsureHelper())
            {
                Helpers.Logger.WriteLine(
                    "NVIDIA: gpu-helper not available - clock offsets skipped (re-run install script)");
            }
            else
            {
                cmdCount++;
                int reqCore = ClampCore(coreOffsetMhz ?? 0);
                int reqMem = ClampMem(memOffsetMhz ?? 0);
                var (stdout, stderr, _) = SysfsHelper.RunSudoOrPkexecEx(
                    SysfsHelper.GpuHelperPath,
                    new[] { "nvml-clocks", reqCore.ToString(), reqMem.ToString() },
                    allowPkexec: interactive);
                if (stdout != null)
                {
                    okCount++;
                    nvmlResult = stdout;
                    LastApplyResetRequired = false;
                    HasClockOffsets = reqCore != 0 || reqMem != 0;
                    Helpers.Logger.WriteLine($"NVIDIA: nvml-clocks => {nvmlResult}");
                }
                else
                {
                    Helpers.Logger.WriteLine(
                        $"NVIDIA: nvml-clocks {reqCore} {reqMem} FAILED: {stderr}");
                    if (IsResetRequired(stderr))
                        HandleResetRequired(reqCore, reqMem);
                }
            }
        }

        if (cmdCount == 0)
            return;

        InvalidateNvmlCache();

        Helpers.Logger.WriteLine(
            $"NVIDIA: ApplyAll power={powerW?.ToString() ?? "-"}W "
            + $"lock={(clockLockMhz > 0 ? $"{clockLockMhz}MHz" : "unlocked")} "
            + $"coreOff={coreOffsetMhz?.ToString() ?? "-"} "
            + $"memOff={memOffsetMhz?.ToString() ?? "-"} "
            + $"({okCount}/{cmdCount} cmds OK via sudo or pkexec)");
    }

    /// <summary>
    /// True when the last clock-offset apply failed with NVML_ERROR_RESET_REQUIRED
    /// (the GPU firmware crashed from an unstable overclock). The Fans window uses
    /// this to highlight the "Recover dGPU" action.
    /// </summary>
    public static bool LastApplyResetRequired { get; private set; }

    /// <summary>Clear the reset-required flag after a successful recovery.</summary>
    public static void ResetLastApplyState() => LastApplyResetRequired = false;

    private static DateTime _lastResetNotifyUtc;

    private static bool IsResetRequired(string stderr) =>
        !string.IsNullOrEmpty(stderr)
        && (stderr.Contains("nvml-error=16", StringComparison.Ordinal)
            || stderr.Contains("RESET_REQUIRED", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The GPU reports NVML_ERROR_RESET_REQUIRED (Xid 62/154). Revert the offsets
    /// to 0 (best effort), zero the saved config so auto-apply stops re-sending the
    /// bad value, and notify the user once (debounced) - the only real recovery is
    /// a dGPU power-cycle (Eco -> Standard) or reboot.
    /// </summary>
    private void HandleResetRequired(int reqCore, int reqMem)
    {
        LastApplyResetRequired = true;
        HasClockOffsets = false;

        if (reqCore != 0 || reqMem != 0)
        {
            // Try to clear the offending offset and stop it being re-applied.
            SysfsHelper.RunSudoOrPkexecEx(SysfsHelper.GpuHelperPath, new[] { "nvml-clocks", "0", "0" }, allowPkexec: false);
            Helpers.AppConfig.SetMode("gpu_clock_core", 0);
            Helpers.AppConfig.SetMode("gpu_clock_mem", 0);
        }

        if ((DateTime.UtcNow - _lastResetNotifyUtc) < TimeSpan.FromSeconds(30))
            return;
        _lastResetNotifyUtc = DateTime.UtcNow;

        Helpers.Logger.WriteLine(
            "NVIDIA: GPU in RESET_REQUIRED state (overclock crashed) - offsets reverted, power-cycle needed");
        App.System?.ShowNotification(
            Labels.Get("gpu_reset_required_title"),
            Labels.Get("gpu_reset_required_msg"),
            "dialog-error");
    }

    private sealed record NvmlInfo(
        string? Driver,
        (int min, int max)? CoreRange,
        (int min, int max)? MemRange,
        int? CoreOffset,
        int? MemOffset,
        bool LockGpu,
        bool LockMem,
        bool PowerMgmt,
        int? TempShutdown,
        int? TempSlowdown,
        string? Vbios,
        int? MemBusWidth)
    {
        public DateTime At { get; init; }
        /// <summary>_nvmlWrites when the read began.</summary>
        public int Writes { get; init; }
        /// <summary>_gpuChanges when the read began.</summary>
        public int Gpu { get; init; }
        /// <summary>False when the offsets were set again after this read.</summary>
        public bool HasLastOffsets => Writes == Volatile.Read(ref _nvmlWrites);
        public bool IsFresh => HasLastOffsets && DateTime.UtcNow - At < NvmlCacheTtl;
    }

    /// <summary>Per-tunable hardware support, so the UI only shows what the card
    /// can actually do.</summary>
    public readonly record struct GpuCapabilities(
        bool ClockOffset,
        bool PowerLimit,
        bool GpuClockLock,
        bool MemClockLock);

    private volatile NvmlInfo? _nvmlCache;
    // The last answer of the GPU that is in place now.
    private NvmlInfo? KnownInfo => _nvmlCache is { } i && i.Gpu == Volatile.Read(ref _gpuChanges) ? i : null;
    // Held while the helper runs: only workers may call QueryNvmlInfo.
    private readonly object _nvmlLock = new();
    private static int _nvmlWrites;

    private static readonly TimeSpan NvmlCacheTtl = TimeSpan.FromSeconds(30);

    /// <summary>Also makes a read that runs now count as old: it can have the offsets from before the write.</summary>
    public static void InvalidateNvmlCache() => Interlocked.Increment(ref _nvmlWrites);

    // Capability probe: runs unprompted (startup, tab load), so no pkexec. Replaced by tests only.
    internal static Func<string?> ReadNvmlInfo = () => NvidiaProcessScanner.EnsureHelper()
        ? SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "nvml-info" }, allowPkexec: false)
        : null;

    /// <summary>Wakes a sleeping dGPU once to read what it supports and its offsets. False when both are known already, or the dGPU is hidden.</summary>
    public bool WakeForInfo() => KnownInfo is not { HasLastOffsets: true } && QueryNvmlInfo(wake: true) != null;

    /// <summary>Polls (wake false) must not wake the dGPU and stop while nvidia-smi is paused. An action
    /// of the user or a mode change stops only for a driver that hangs, or a GPU switch.</summary>
    internal static bool MayQueryNvml(bool wake) => wake
        ? !GpuQueryGate.IsPaused && !NvidiaSmi.Shared.IsStuck
        : !IsDriverUnresponsive && !ShouldSkipDgpuTelemetry();

    private NvmlInfo? QueryNvmlInfo(bool wake = false)
    {
        if (!_available)
            return null;
        if (KnownInfo is { IsFresh: true } known)
            return known;
        lock (_nvmlLock)
            return RefreshNvmlInfo(wake);
    }

    // Call with _nvmlLock held.
    private NvmlInfo? RefreshNvmlInfo(bool wake)
    {
        // Another caller can have read it while this one waited.
        if (KnownInfo is { IsFresh: true } known)
            return known;
        // Serve the last cache (applied offsets/ranges stay valid across suspend) or null.
        if (!MayQueryNvml(wake))
            return KnownInfo;

        int writes = Volatile.Read(ref _nvmlWrites), gpu = Volatile.Read(ref _gpuChanges);
        string? output = ReadNvmlInfo();
        if (string.IsNullOrWhiteSpace(output))
            return null;

        string? driver = null, vbios = null;
        (int min, int max)? coreRange = null, memRange = null;
        int? coreOff = null, memOff = null;
        int? tempShutdown = null, tempSlowdown = null, memBusWidth = null;
        bool lockGpu = false, lockMem = false, powerMgmt = false;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = line.Substring(0, eq).Trim();
            string val = line.Substring(eq + 1).Trim();
            switch (key)
            {
                case "driver":
                    driver = val;
                    break;
                case "core-offset":
                    if (int.TryParse(val, out var co))
                        coreOff = co;
                    break;
                case "mem-offset":
                    if (int.TryParse(val, out var mo))
                        memOff = mo;
                    break;
                case "core-range":
                    coreRange = ParseRange(val);
                    break;
                case "mem-range":
                    memRange = ParseRange(val);
                    break;
                case "lock-gpu":
                    lockGpu = val == "1";
                    break;
                case "lock-mem":
                    lockMem = val == "1";
                    break;
                case "power-mgmt":
                    powerMgmt = val == "1";
                    break;
                case "temp-shutdown":
                    if (int.TryParse(val, out var ts))
                        tempShutdown = ts;
                    break;
                case "temp-slowdown":
                    if (int.TryParse(val, out var td))
                        tempSlowdown = td;
                    break;
                case "vbios":
                    vbios = val;
                    break;
                case "mem-bus-width":
                    if (int.TryParse(val, out var mbw))
                        memBusWidth = mbw;
                    break;
            }
        }
        var info = new NvmlInfo(driver, coreRange, memRange, coreOff, memOff,
            lockGpu, lockMem, powerMgmt, tempShutdown, tempSlowdown, vbios, memBusWidth)
        { At = DateTime.UtcNow, Writes = writes, Gpu = gpu };
        _nvmlCache = info;
        return KnownInfo;
    }

    private static (int min, int max)? ParseRange(string s)
    {
        var p = s.Split(',');
        if (p.Length == 2 && int.TryParse(p[0].Trim(), out var a) && int.TryParse(p[1].Trim(), out var b))
            return (a, b);
        return null;
    }

    public bool IsClockOffsetSupported() => GetCapabilities().ClockOffset;

    /// <summary>For a reset to 0: true too when nvml-info has no answer, as offsets can be on the GPU then.</summary>
    public bool MayHaveClockOffsets() => IsClockOffsetSupported() || !CapabilitiesKnown;

    /// <summary>What this card supports, derived from the cached nvml-info probe.</summary>
    public GpuCapabilities GetCapabilities() => CapabilitiesOf(QueryCardInfo());

    // What the card supports does not change: one failed read must not hide it. Its offsets can be old.
    private NvmlInfo? QueryCardInfo() => QueryNvmlInfo() ?? KnownInfo;

    private static GpuCapabilities CapabilitiesOf(NvmlInfo? i) => i == null ? default : new GpuCapabilities(
        ClockOffset: i.CoreRange is { } r && r.max > r.min,
        PowerLimit: i.PowerMgmt,
        GpuClockLock: i.LockGpu,
        MemClockLock: i.LockMem);

    private (int min, int max) CoreCap()
    {
        int max = 250, min = -250;
        string n = GetGpuName() ?? "";
        if (n.Contains("5080") || n.Contains("5090"))
            max = 400;
        else if (n.Contains("5070 Ti") || n.Contains("4080") || n.Contains("4090"))
            max = 300;
        return (Helpers.AppConfig.Get("min_gpu_core", min), Helpers.AppConfig.Get("max_gpu_core", max));
    }

    private (int min, int max) MemCap()
    {
        int max = 500, min = -500;
        string n = GetGpuName() ?? "";
        if (n.Contains("5080") || n.Contains("5090"))
            max = 1000;
        return (Helpers.AppConfig.Get("min_gpu_memory", min), Helpers.AppConfig.Get("max_gpu_memory", max));
    }

    private static (int min, int max)? Intersect((int min, int max)? range, (int min, int max) cap)
    {
        if (range == null)
            return null;
        return (Math.Max(range.Value.min, cap.min), Math.Min(range.Value.max, cap.max));
    }

    public (int min, int max)? GetCoreOffsetRange() => Intersect(QueryCardInfo()?.CoreRange, CoreCap());

    public (int min, int max)? GetMemOffsetRange() => Intersect(QueryCardInfo()?.MemRange, MemCap());

    public (int core, int mem)? GetClockOffsets() => OffsetsOf(QueryNvmlInfo());

    private static (int core, int mem)? OffsetsOf(NvmlInfo? i) =>
        i is { HasLastOffsets: true, CoreOffset: { } core, MemOffset: { } mem } ? (core, mem) : null;

    public void ApplyClockOffsets(int coreMhz, int memMhz) => ApplyAll(null, -1, coreMhz, memMhz);

    /// <summary>Clamp a requested offset to the safe + NVML-intersected range.</summary>
    private int ClampCore(int v)
    {
        var r = GetCoreOffsetRange();
        return r == null ? v : Math.Clamp(v, r.Value.min, r.Value.max);
    }

    private int ClampMem(int v)
    {
        var r = GetMemOffsetRange();
        return r == null ? v : Math.Clamp(v, r.Value.min, r.Value.max);
    }

    // Extended queries (not in interface but useful)

    /// <summary>Get comprehensive GPU status in one call.</summary>
    public (int? temp, int? usage, int? clock, int? memClock, int? power, int? fanSpeed)?
        GetFullStatus()
    {
        // Single nvidia-smi call for all values (much faster than 5 separate calls)
        var output = RunNvidiaSmi(
            "--query-gpu=temperature.gpu,utilization.gpu,clocks.current.graphics,clocks.current.memory,power.draw,fan.speed",
            "--format=csv,noheader,nounits");

        if (output == null)
            return null;

        var parts = output.Split(',');
        if (parts.Length < 6)
            return null;

        int? ParsePart(string s)
        {
            s = s.Trim();
            if (s == "[N/A]" || s == "N/A" || s == "")
                return null;
            if (int.TryParse(s, out int v))
                return v;
            if (double.TryParse(s, CultureInfo.InvariantCulture, out double d))
                return (int)Math.Round(d);
            return null;
        }

        return (
            temp: ParsePart(parts[0]),
            usage: ParsePart(parts[1]),
            clock: ParsePart(parts[2]),
            memClock: ParsePart(parts[3]),
            power: ParsePart(parts[4]),
            fanSpeed: ParsePart(parts[5])
        );
    }

    public readonly record struct GpuLiveStatus(
        int? Temp, int? Usage, int? CoreClock, int? MemClock, int? SmClock,
        double? PowerDraw, double? PowerLimit, int? VramUsedMb, int? VramTotalMb,
        string? Pstate, string? ThrottleReason, int? PcieGen, int? PcieWidth);

    public GpuLiveStatus? GetLiveStatus()
    {
        var output = RunNvidiaSmi(
            "--query-gpu=temperature.gpu,utilization.gpu,clocks.current.graphics,clocks.current.memory,"
            + "clocks.current.sm,power.draw,power.limit,memory.used,memory.total,pstate,"
            + "clocks_event_reasons.active,pcie.link.gen.current,pcie.link.width.current,enforced.power.limit",
            "--format=csv,noheader,nounits");
        return output == null ? null : ParseLiveStatus(output);
    }

    internal static GpuLiveStatus? ParseLiveStatus(string output)
    {
        var p = output.Split(',');
        if (p.Length < 14)
            return null;

        int? I(int i)
        {
            var s = p[i].Trim();
            if (s.Contains("N/A", StringComparison.Ordinal) || s == "")
                return null;
            if (int.TryParse(s, out int v))
                return v;
            return double.TryParse(s, CultureInfo.InvariantCulture, out double d) ? (int)Math.Round(d) : null;
        }
        double? D(int i)
        {
            var s = p[i].Trim();
            if (s.Contains("N/A", StringComparison.Ordinal) || s == "")
                return null;
            return double.TryParse(s, CultureInfo.InvariantCulture, out double d) ? d : null;
        }
        string? S(int i)
        {
            var s = p[i].Trim();
            return (s.Contains("N/A", StringComparison.Ordinal) || s == "") ? null : s;
        }

        // Driver 620 has no power.limit on laptops, only the enforced one.
        return new GpuLiveStatus(
            I(0), I(1), I(2), I(3), I(4), D(5), D(6) ?? D(13), I(7), I(8), S(9),
            DecodeThrottle(S(10)), I(11), I(12));
    }

    /// <summary>Decode the clocks_event_reasons.active hex bitmask to a short label.</summary>
    private static string? DecodeThrottle(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return null;
        raw = raw.Trim();
        long bits;
        try
        {
            bits = Convert.ToInt64(raw.Replace("0x", "").Replace("0X", ""), 16);
        }
        catch
        {
            return null;
        }
        // 0x1 = GpuIdle: not a real throttle, hide it.
        if (bits == 0 || bits == 0x1)
            return null;
        var list = new System.Collections.Generic.List<string>();
        if ((bits & 0x4) != 0)
            list.Add("SW Power Cap");
        if ((bits & 0x80) != 0)
            list.Add("HW Power Brake");
        if ((bits & 0x40) != 0)
            list.Add("HW Thermal");
        if ((bits & 0x20) != 0)
            list.Add("SW Thermal");
        if ((bits & 0x8) != 0)
            list.Add("HW Slowdown");
        if ((bits & 0x10) != 0)
            list.Add("Sync Boost");
        if ((bits & 0x2) != 0)
            list.Add("App Clock");
        return list.Count > 0 ? string.Join(", ", list) : null;
    }

    private bool _memClockLocked;

    /// <summary>Lock or reset VRAM (memory) clocks. mhz &lt;= 0 resets (-rmc).</summary>
    public void ApplyMemClockLock(int mhz, bool interactive = true)
    {
        if (!_available || !NvidiaProcessScanner.EnsureHelper())
            return;
        // On a mode change, a reset with no lock from this session would only wake a sleeping dGPU.
        if (mhz <= 0 && !interactive && !_memClockLocked && IsDgpuSuspended())
            return;
        _memClockLocked = mhz > 0;
        if (mhz > 0)
            SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "smi", "-lmc", $"0,{mhz}" }, allowPkexec: interactive);
        else
            SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "smi", "-rmc" }, allowPkexec: interactive);
    }

    /// <summary>Max supported graphics / memory clock (MHz) for lock-slider bounds.</summary>
    public (int core, int mem)? GetMaxClocks() => ParseMaxClocks(QueryMaxClocks());

    private static string? QueryMaxClocks() => RunNvidiaSmi(
        "--query-gpu=clocks.max.graphics,clocks.max.memory", "--format=csv,noheader,nounits");

    private static (int core, int mem)? ParseMaxClocks(string? output)
    {
        if (output == null)
            return null;
        var p = output.Split(',');
        if (p.Length >= 2 && int.TryParse(p[0].Trim(), out var c) && int.TryParse(p[1].Trim(), out var m))
            return (c, m);
        return null;
    }

    /// <summary>What the GPU tuning rows need. CapsKnown, SmiKnown and OffsetsKnown are false when
    /// the query did not run or failed; a value the card does not have is null with the flag true.</summary>
    public readonly record struct TuningInfo(
        GpuCapabilities Caps, bool CapsKnown,
        (int core, int mem)? MaxClocks,
        (int defaultW, int minW, int maxW, int enforcedW)? Limits, bool SmiKnown,
        (int min, int max)? CoreRange, (int min, int max)? MemRange,
        (int core, int mem)? Offsets, bool OffsetsKnown);

    /// <summary>True once nvml-info has told what the card supports.</summary>
    public bool CapabilitiesKnown => KnownInfo != null;

    public TuningInfo GetTuningInfo()
    {
        var info = QueryNvmlInfo();
        var card = info ?? KnownInfo;
        string? clocks = QueryMaxClocks(), limits = QueryPowerLimits();
        return new TuningInfo(CapabilitiesOf(card), card != null,
            ParseMaxClocks(clocks), ParsePowerLimits(limits), clocks != null && limits != null,
            card == null ? null : Intersect(card.CoreRange, CoreCap()),
            card == null ? null : Intersect(card.MemRange, MemCap()), OffsetsOf(info), info is { HasLastOffsets: true });
    }

    /// <summary>What the rows miss, also when the dGPU must wake up for it. Null when they miss nothing, or it does not answer.</summary>
    public TuningInfo? WakeForTuningInfo(TuningInfo? known)
    {
        if (known is { CapsKnown: true, SmiKnown: true, OffsetsKnown: true } || !MayQueryNvml(wake: true))
            return null;
        // nvidia-smi does not run while the dGPU sleeps, and a fresh nvml-info answer would not wake it.
        if (IsDgpuSuspended())
            InvalidateNvmlCache();
        return QueryNvmlInfo(wake: true) != null ? GetTuningInfo() : null;
    }

    // Private helpers

    /// <summary>GPU name from the driver's /proc entry: it is there while the dGPU sleeps, and reading it does not wake the dGPU.</summary>
    private static string? ReadGpuName()
    {
        try
        {
            string root = SysfsHelper.HostPath("/proc/driver/nvidia/gpus");
            if (!Directory.Exists(root))
                return null;
            foreach (string gpu in Directory.GetDirectories(root).Order())
                foreach (string line in File.ReadLines(Path.Combine(gpu, "information")))
                    if (line.StartsWith("Model:", StringComparison.Ordinal))
                        return line["Model:".Length..].Trim();
        }
        catch (Exception ex)
        {
            Helpers.Logger.WriteLine($"NVIDIA: GPU name not readable: {ex.Message}");
        }
        return null;
    }

    private static bool HasNvidiaSmi() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
            .Any(dir => dir.Length > 0 && File.Exists(Path.Combine(dir, "nvidia-smi")));

    private const int SmiTimeoutMs = 1200;

    // dGPU runtime-PM guard. A runtime-suspended (D3cold) dGPU is healthy but
    // powered down. Reading power/runtime_status is passive, but any nvidia-smi
    // or NVML query resumes it from D3cold and defeats Optimus power saving - so
    // telemetry reads short-circuit while it is suspended. The PCI path is
    // stable, so it is cached once found; if absent (e.g. booted in Eco) we
    // re-scan slowly so it appears after a later switch to Standard.
    private static string? _rtStatusPath;
    private static DateTime _rtRescanUtc;

    /// <summary>True when the discrete NVIDIA GPU is runtime-suspended (D3cold).
    /// Passive sysfs read; callers use it to avoid waking the dGPU for telemetry.</summary>
    public static bool IsDgpuSuspended()
    {
        if (_rtStatusPath == null && DateTime.UtcNow >= _rtRescanUtc)
        {
            _rtRescanUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            string? bdf = DgpuPci.Find("0x10de")?.bdf;
            if (bdf != null)
                _rtStatusPath = SysfsHelper.HostPath($"/sys/bus/pci/devices/{bdf}/power/runtime_status");
        }
        return _rtStatusPath != null
            && SysfsHelper.ReadAttribute(_rtStatusPath) == "suspended";
    }

    /// <summary>True when periodic telemetry must skip the dGPU: it is either
    /// runtime-suspended, or idle with runtime PM enabled (control=auto,
    /// usage_count=0). Polling an idle-active dGPU resets its autosuspend
    /// timer on every query, so it never reaches D3cold (issue #157).</summary>
    public static bool ShouldSkipDgpuTelemetry()
    {
        if (IsDgpuSuspended())
            return true;
        if (_rtStatusPath == null)
            return false;
        var powerDir = Path.GetDirectoryName(_rtStatusPath)!;
        // control=on means runtime PM is off; polling cannot break anything.
        if (SysfsHelper.ReadAttribute(Path.Combine(powerDir, "control")) != "auto")
            return false;
        // usage_count=0: no client holds the GPU, suspend is pending.
        return SysfsHelper.ReadInt(Path.Combine(powerDir, "runtime_usage"), -1) == 0;
    }

    // The driver suspends an idle dGPU about 20 s after the last query.
    private const long PollPauseMs = 30_000;
    private const long MinPollMs = 60_000;
    private const long MaxPollMs = 600_000;
    private static readonly object _pollLock = new();
    private static long _pollMs = MinPollMs;
    private static long _pollUntil = Environment.TickCount64 + MinPollMs;
    private static long _pauseUntil;

    /// <summary>True when the temperature poll must skip the dGPU. Kernels without
    /// CONFIG_PM_ADVANCED_DEBUG (Arch, Fedora) have no runtime_usage, so there the poll
    /// pauses when the dGPU has no load, to let it suspend. A dGPU that stays awake is in
    /// use, so the next pause comes later.</summary>
    public static bool ShouldSkipDgpuPoll() => ShouldSkipDgpuPoll(Environment.TickCount64);

    internal static bool ShouldSkipDgpuPoll(long now)
    {
        if (ShouldSkipDgpuTelemetry())
        {
            lock (_pollLock)
            {
                _pollMs = MinPollMs;
                _pollUntil = 0;
            }
            return true;
        }
        string? powerDir = Path.GetDirectoryName(_rtStatusPath);
        if (powerDir == null || File.Exists(Path.Combine(powerDir, "runtime_usage"))
            || SysfsHelper.ReadAttribute(Path.Combine(powerDir, "control")) != "auto")
            return false;
        lock (_pollLock)
        {
            if (now >= _pollUntil)
            {
                _pauseUntil = now + PollPauseMs;
                _pollUntil = _pauseUntil + _pollMs;
                _pollMs = Math.Min(_pollMs * 2, MaxPollMs);
            }
            return now < _pauseUntil;
        }
    }

    internal static void NoteDgpuLoad(long now)
    {
        lock (_pollLock)
            _pollUntil = Math.Max(_pollUntil, now + _pollMs);
    }

    /// <summary>
    /// Forget earlier nvidia-smi failures. Called when the dGPU comes back so
    /// a stale streak from the previous session cannot start a pause.
    /// </summary>
    public static void ResetSmiBreaker() => NvidiaSmi.Shared.Reset();

    /// <summary>True while nvidia-smi does not answer. Every dGPU poll must stop then, as each one
    /// can block in the driver. Ends by itself, unlike the hold of GpuQueryGate.</summary>
    public static bool IsDriverUnresponsive => NvidiaSmi.Shared.IsUnresponsive;

    internal static string? RunNvidiaSmi(string query, string format = "", int timeoutMs = SmiTimeoutMs)
    {
        var args = string.IsNullOrEmpty(format) ? query : $"{query} {format}";
        // Proactive gate: GPU mode switches pause telemetry so we never spawn
        // an nvidia-smi that turns into a driver holder mid-unbind.
        // And never wake a runtime-suspended dGPU just to read telemetry.
        return NvidiaSmi.Shared.Run(args, timeoutMs, () => GpuQueryGate.IsPaused || IsDgpuSuspended());
    }
}
