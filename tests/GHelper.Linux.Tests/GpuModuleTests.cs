// Regressions found while splitting GPUModeControl into modules.

using System.Reflection;
using GHelper.Linux.Gpu;
using GHelper.Linux.Gpu.NVidia;

namespace GHelper.Linux.Tests;

public static class GpuModuleTests
{
    public static void RunAll()
    {
        Console.WriteLine();
        Console.WriteLine("--- GPU switching modules ---");

        Harness.Scenario("SafetyState_HasOneWriter", sb =>
        {
            // The MUX guard and the boot files only hold if nothing goes around their modules.
            string dir = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(dir, "src", "Gpu")))
                dir = Path.GetDirectoryName(dir) ?? throw new Exception("repo root not found");
            var owners = new Dictionary<string, string[]>
            {
                [".SetGpuMuxMode("] = new[] { "MuxLatch.cs", "FirmwareGpuBackend.cs" },
                ["ghelper-gpu-block.conf"] = new[] { "GpuBootFiles.cs" },
                ["50-ghelper-remove-dgpu.rules"] = new[] { "GpuBootFiles.cs" },
                ["gpu-block-helper.sh\""] = new[] { "GpuBootFiles.cs", "Installer.cs", "NixOS.cs" },
            };
            foreach (var file in Directory.EnumerateFiles(Path.Combine(dir, "src"), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains("/obj/") || file.Contains("/bin/"))
                    continue;
                foreach (var line in File.ReadLines(file))
                {
                    string code = line.TrimStart();
                    if (code.StartsWith("//"))
                        continue;
                    foreach (var (needle, allowed) in owners)
                        Harness.Assert(!code.Contains(needle) || allowed.Contains(Path.GetFileName(file)),
                            $"{Path.GetFileName(file)} uses {needle}: go through its module");
                }
            }
        });

        Harness.Scenario("NvidiaControl_DgpuAsleepAtStart_IsFound", sb =>
        {
            // nvidia-smi is not asked while the dGPU sleeps, so the name must come from the driver.
            string gpu = Path.Combine(sb.TempRoot, "proc", "driver", "nvidia", "gpus", "0000:01:00.0");
            Directory.CreateDirectory(gpu);
            File.WriteAllText(Path.Combine(gpu, "information"),
                "Model: \t\t NVIDIA GeForce RTX 5090 Laptop GPU\nIRQ:   \t\t 86\n");
            // A distro can ship the driver without nvidia-smi (Fedora RPM Fusion).
            string? path = Environment.GetEnvironmentVariable("PATH");
            string bin = Path.Combine(sb.TempRoot, "smi-bin");
            Directory.CreateDirectory(bin);
            try
            {
                Environment.SetEnvironmentVariable("PATH", bin);
                Harness.Assert(!new Gpu.NVidia.LinuxNvidiaGpuControl().IsAvailable(), "no nvidia-smi, no control");
                File.WriteAllText(Path.Combine(bin, "nvidia-smi"), "");
                var nvidia = new Gpu.NVidia.LinuxNvidiaGpuControl();
                Directory.Delete(Path.Combine(sb.TempRoot, "proc", "driver"), true);

                Harness.AssertEqual("NVIDIA GeForce RTX 5090 Laptop GPU", nvidia.GetGpuName(), "name");
                Harness.Assert(nvidia.IsAvailable(), "available");
                Harness.Assert(!new Gpu.NVidia.LinuxNvidiaGpuControl().IsAvailable(), "no driver, no control");
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", path);
                Directory.Delete(bin, true);
            }
        });

        Harness.Scenario("Notice_EveryResultTheUserMustSee_HasText", sb =>
        {
            // Tray and main window share this map; a failed re-enable gets a dialog, not a notice.
            foreach (GpuSwitchResult r in Enum.GetValues<GpuSwitchResult>())
            {
                var notice = GpuSwitchNotice.For(r, GpuMode.Standard);
                bool silent = r == GpuSwitchResult.AlreadySet || r == GpuSwitchResult.DriverBlocking
                    || r == GpuSwitchResult.DgpuReenableFailed;
                Harness.Assert(silent == (notice == null), $"{r}: notice {(notice == null ? "missing" : "unexpected")}");
                if (notice is { } n)
                    Harness.Assert(n.Text.Length > 0 && n.Icon.Length > 0, $"{r}: empty notice");
            }
        });

        // Arch and Fedora kernels have no power/runtime_usage.
        Harness.Scenario("DgpuPoll_WithoutRuntimeUsage_PausesSoTheDgpuCanSleep", sb =>
        {
            string power = Path.Combine(sb.ConfigDir, "power");
            Directory.CreateDirectory(power);
            void Set(string attr, string value) => File.WriteAllText(Path.Combine(power, attr), value + "\n");
            var path = typeof(LinuxNvidiaGpuControl).GetField("_rtStatusPath", BindingFlags.NonPublic | BindingFlags.Static)!;
            object? before = path.GetValue(null);
            path.SetValue(null, Path.Combine(power, "runtime_status"));
            try
            {
                long now = 1_000_000;
                bool Skip(int seconds) => LinuxNvidiaGpuControl.ShouldSkipDgpuPoll(now + seconds * 1000L);
                Set("control", "auto");
                Set("runtime_status", "suspended");
                Harness.Assert(Skip(0), "asleep");
                Set("runtime_status", "active");
                Harness.Assert(Skip(1) && Skip(30), "paused for 30 s after it wakes");
                Harness.Assert(!Skip(31) && !Skip(90), "still awake: poll for 60 s");
                Harness.Assert(Skip(91) && Skip(120), "no load: pause");
                Harness.Assert(!Skip(121) && !Skip(240), "still awake: poll for 120 s");
                LinuxNvidiaGpuControl.NoteDgpuLoad(now + 240_000);
                Harness.Assert(!Skip(241) && !Skip(479), "load: no pause");
                Harness.Assert(Skip(480), "pause after the load");
                Set("runtime_usage", "1");
                Harness.Assert(!Skip(481), "in use");
                Set("runtime_usage", "0");
                Harness.Assert(Skip(520), "idle");
            }
            finally
            {
                path.SetValue(null, before);
            }
        });

        Harness.Scenario("NvidiaSmi_SlowForLong_PausesGrowAndEnd", sb =>
        {
            GpuQueryGate.Resume();
            var smi = new FakeSmi(sb, "exec sleep 5");
            Harness.Assert(smi.Run() == null && !smi.Runner.IsUnresponsive, "one slow call: no pause");
            Harness.Assert(smi.Run() == null, "second slow call");
            smi.Script("exit 9");
            int started = 2;
            // Far more failures than the old limit of 4 that held every GPU query for good.
            foreach (int pause in new[] { 15, 30, 60, 120, 240, 240, 240 })
            {
                Harness.Assert(smi.Runner.IsUnresponsive, $"{pause} s pause");
                smi.Now += pause * 1000 - 1;
                Harness.Assert(smi.Run() == null && smi.Starts == started, $"no start inside the {pause} s pause");
                smi.Now++;
                Harness.Assert(!smi.Runner.IsUnresponsive, $"the {pause} s pause ends");
                Harness.Assert(smi.Run() == null && smi.Starts == ++started, "one new try, a fast failure counts too");
            }
            Harness.Assert(!GpuQueryGate.IsPaused, "the gate of the GPU switch is not touched");
            smi.Now += 240_000;
            smi.Script("echo 49.54");
            Harness.AssertEqual("49.54", smi.Run(), "answer after the pauses");
            smi.Script("exit 9");
            smi.Run();
            Harness.Assert(!smi.Runner.IsUnresponsive, "one success: back to normal");
        });

        Harness.Scenario("NvidiaSmi_EarlierOneAlive_StartsNoOther", sb =>
        {
            // Killed on timeout, but in uninterruptible sleep: the kill does nothing.
            System.Diagnostics.Process? stuck = null;
            var smi = new FakeSmi(sb, "exec sleep 30", p => stuck = p);
            Harness.Assert(smi.Run() == null && stuck != null, "timeout");
            smi.Script("echo ok");
            smi.Runner.Reset();
            smi.Now += 1_000_000;
            Harness.Assert(smi.Runner.IsUnresponsive, "other dGPU polls stop too");
            Harness.Assert(smi.Run() == null && smi.Starts == 1, "no second one, also after a reset");
            stuck!.Kill();
            stuck.WaitForExit();
            Harness.Assert(!smi.Runner.IsUnresponsive, "gone");
            Harness.AssertEqual("ok", smi.Run(), "works again");

            // The answer came, the process stays.
            smi.Script("echo $$; exec >&- 2>&-; exec sleep 30");
            string? pid = smi.Run();
            Harness.Assert(int.TryParse(pid, out int id), "the answer counts without an exit code");
            smi.Script("echo ok");
            Harness.Assert(smi.Run() == null && smi.Starts == 3, "no other one next to it");
            using (var p = System.Diagnostics.Process.GetProcessById(id))
                p.Kill();
            Harness.Assert(SpinWait.SpinUntil(() => !smi.Runner.IsUnresponsive, 5000), "gone");
            Harness.AssertEqual("ok", smi.Run(), "works again");
        });

        Harness.Scenario("NvidiaSmi_AnswerWithoutExit_LeavesTheFailuresAlone", sb =>
        {
            string? AnswerAndStay(FakeSmi smi)
            {
                smi.Script("echo $$; exec >&- 2>&-; exec sleep 30");
                string? pid = smi.Run();
                using (var p = System.Diagnostics.Process.GetProcessById(int.Parse(pid!)))
                    p.Kill();
                Harness.Assert(SpinWait.SpinUntil(() => !smi.Runner.IsStuck, 5000), "gone");
                smi.Script("exit 9");
                return pid;
            }
            var smi = new FakeSmi(sb, "exit 9");
            AnswerAndStay(smi);
            smi.Run();
            Harness.Assert(!smi.Runner.IsUnresponsive, "it was no failure");
            AnswerAndStay(smi);
            smi.Run();
            Harness.Assert(smi.Runner.IsUnresponsive, "it was no success");
        });

        Harness.Scenario("NvidiaSmi_FailureFromBeforeAReset_DoesNotCount", sb =>
        {
            var smi = new FakeSmi(sb, "exit 9");
            smi.Run();
            smi.Script("exec sleep 5");
            var late = Task.Run(smi.Run);
            Harness.Assert(SpinWait.SpinUntil(() => smi.Starts == 2, 5000), "started");
            smi.Runner.Reset();
            late.Wait();
            Harness.Assert(!smi.Runner.IsUnresponsive, "late failure");
            smi.Script("exit 9");
            smi.Run();
            Harness.Assert(!smi.Runner.IsUnresponsive, "first failure since the reset");
            smi.Run();
            Harness.Assert(smi.Runner.IsUnresponsive, "second failure since the reset");
        });

        Harness.Scenario("NvidiaSmi_CallersAtTheSameTime_CountOneSlowPeriodOnce", sb =>
        {
            var smi = new FakeSmi(sb, "exec sleep 5");
            var callers = new List<Thread>();
            void Call()
            {
                var t = new Thread(() => smi.Run());
                t.Start();
                callers.Add(t);
            }
            Call();
            Harness.Assert(SpinWait.SpinUntil(() => smi.Starts == 1, 5000), "started");
            for (int i = 0; i < 3; i++)
                Call();
            Harness.Assert(SpinWait.SpinUntil(
                () => callers.Skip(1).All(t => t.ThreadState.HasFlag(ThreadState.WaitSleepJoin)), 5000), "waiting");
            callers.ForEach(t => t.Join());
            Harness.AssertEqual(1, smi.Starts, "starts");
            Harness.Assert(!smi.Runner.IsUnresponsive, "one failure, not four");
        });

        Harness.Scenario("NvidiaSmi_NotInstalled_IsNotAHangingDriver", sb =>
        {
            // The temperature still comes from nvml-temp there, and a pause would stop it.
            var smi = new NvidiaSmi(Path.Combine(sb.ConfigDir, "no-nvidia-smi"));
            for (int i = 0; i < 4; i++)
                Harness.Assert(smi.Run("", 1000) == null, "no output");
            Harness.Assert(!smi.IsUnresponsive, "no pause");
        });

        Harness.Scenario("NvidiaSmi_Skip_StartsNothing", sb =>
        {
            var smi = new FakeSmi(sb, "echo ok");
            Harness.Assert(smi.Runner.Run(smi.Path, 1000, () => true) == null && smi.Starts == 0, "asleep or mid-switch");
            Harness.Assert(!smi.Runner.IsUnresponsive, "not a failure");
        });

        Harness.Scenario("NvidiaPause_WritersStillKnowTheCard", sb =>
        {
            GpuQueryGate.Resume();
            LinuxNvidiaGpuControl.NoteGpuChanged();
            using var smi = new SharedSmi(sb, "echo 100.00, 5.00, 140.00, 80.00");
            var nvidia = new LinuxNvidiaGpuControl();
            Harness.AssertEqual(100, nvidia.GetDefaultPowerLimit(), "default limit");
            smi.Script("exit 9");
            nvidia.GetMaxClocks();
            nvidia.GetMaxClocks();
            Harness.Assert(LinuxNvidiaGpuControl.IsDriverUnresponsive, "paused");
            Harness.AssertEqual(100, nvidia.GetDefaultPowerLimit(), "remembered in the pause");
            Harness.Assert(nvidia.MayHaveClockOffsets(), "a reset sends 0/0 without nvml-info");

            Harness.Assert(!LinuxNvidiaGpuControl.MayQueryNvml(wake: false), "polls stop in the pause");
            Harness.Assert(LinuxNvidiaGpuControl.MayQueryNvml(wake: true), "Apply and Reset do not");
            GpuQueryGate.Pause(TimeSpan.FromSeconds(60), "test");
            Harness.Assert(!LinuxNvidiaGpuControl.MayQueryNvml(wake: true), "GPU switch");
            GpuQueryGate.Resume();

            System.Diagnostics.Process? stuck = null;
            var hung = new FakeSmi(sb, "exec sleep 30", p => stuck = p);
            hung.Run();
            NvidiaSmi.Shared = hung.Runner;
            Harness.Assert(!LinuxNvidiaGpuControl.MayQueryNvml(wake: true), "the driver hangs");
            stuck!.Kill();
            stuck.WaitForExit();
            Harness.Assert(LinuxNvidiaGpuControl.MayQueryNvml(wake: true), "gone");
        });

        // HasPowerLimit decides if the next mode change resets the GPU again (issue #151).
        Harness.Scenario("NvidiaReset_RepeatsOnlyForAPowerLimitWeSent", sb =>
        {
            GpuQueryGate.Resume();
            LinuxNvidiaGpuControl.NoteGpuChanged();
            using var smi = new SharedSmi(sb, "exit 9");
            var nvidia = new LinuxNvidiaGpuControl();
            Harness.Assert(nvidia.GetDefaultPowerLimit() == null, "default unknown");
            Harness.Assert(!LinuxNvidiaGpuControl.HasPowerLimit, "offsets only: one reset is all");

            LinuxNvidiaGpuControl.NotePowerLimit(80);
            Harness.Assert(nvidia.GetDefaultPowerLimit() == null && LinuxNvidiaGpuControl.HasPowerLimit,
                "limit sent, default unknown: again");
            smi.Script("echo 100.00, 5.00, 140.00, 80.00");
            LinuxNvidiaGpuControl.ResetSmiBreaker();
            LinuxNvidiaGpuControl.NotePowerLimit(nvidia.GetDefaultPowerLimit()!.Value);
            Harness.Assert(!LinuxNvidiaGpuControl.HasPowerLimit, "default back: done");

            LinuxNvidiaGpuControl.NotePowerLimit(80);
            LinuxNvidiaGpuControl.NoteDriverGone();
            Harness.Assert(!LinuxNvidiaGpuControl.HasPowerLimit, "Eco: the limit went with the driver");

            LinuxNvidiaGpuControl.NotePowerLimit(80);
            smi.Script("exit 9");
            LinuxNvidiaGpuControl.NoteGpuChanged();
            Harness.Assert(nvidia.GetDefaultPowerLimit() == null && !LinuxNvidiaGpuControl.HasPowerLimit,
                "XG Mobile: nothing left from the GPU before");
        });

        Harness.Scenario("NvidiaStats_CallersAtTheSameTime_GetTheSameNewValue", sb =>
        {
            GpuQueryGate.Resume();
            using var smi = new SharedSmi(sb, "sleep 0.2; echo 14, 4.22, 4094, 8188");
            var nvidia = new LinuxNvidiaGpuControl();
            var loads = new int?[4];
            var callers = loads.Select((_, i) => new Thread(() => loads[i] = nvidia.GetGpuUse())).ToList();
            callers.ForEach(t => t.Start());
            callers.ForEach(t => t.Join());
            Harness.Assert(loads.All(l => l == 14), "load: " + string.Join(", ", loads));
        });

        Harness.Scenario("NvidiaFan_NoFan_IsRemembered", sb =>
        {
            LinuxNvidiaGpuControl.NoteGpuChanged();
            Harness.AssertEqual(35, LinuxNvidiaGpuControl.ParseFanPercent("35"), "percent");
            Harness.Assert(LinuxNvidiaGpuControl.ParseFanPercent(null) == null && !LinuxNvidiaGpuControl.NoDriverFan, "no answer");
            foreach (string none in new[] { "[N/A]", "[Not Supported]" })
            {
                LinuxNvidiaGpuControl.NoteGpuChanged();
                LinuxNvidiaGpuControl.ParseFanPercent(none);
                LinuxNvidiaGpuControl.ParseFanPercent(null);
                Harness.Assert(LinuxNvidiaGpuControl.NoDriverFan, none);
            }
            LinuxNvidiaGpuControl.NoteGpuChanged();
        });

        Harness.Scenario("NvmlInfo_ReadFromBeforeAWrite_IsNotKept", sb =>
        {
            GpuQueryGate.Resume();
            LinuxNvidiaGpuControl.ResetSmiBreaker();
            string gpu = Path.Combine(sb.TempRoot, "proc", "driver", "nvidia", "gpus", "0000:01:00.0");
            Directory.CreateDirectory(gpu);
            File.WriteAllText(Path.Combine(gpu, "information"), "Model: \t\t NVIDIA GeForce RTX 4060 Laptop GPU\n");
            string? path = Environment.GetEnvironmentVariable("PATH");
            File.WriteAllText(Path.Combine(sb.ConfigDir, "nvidia-smi"), "");
            var read = LinuxNvidiaGpuControl.ReadNvmlInfo;
            using var began = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            int offset = 0, reads = 0;
            try
            {
                Environment.SetEnvironmentVariable("PATH", sb.ConfigDir);
                LinuxNvidiaGpuControl.ReadNvmlInfo = () =>
                {
                    Interlocked.Increment(ref reads);
                    int seen = Volatile.Read(ref offset);
                    began.Set();
                    go.Wait();
                    return $"core-range=-1000,1000\nmem-range=-2000,6000\ncore-offset={seen}\nmem-offset=0\npower-mgmt=1";
                };
                var nvidia = new LinuxNvidiaGpuControl();
                var polls = Enumerable.Range(0, 3).Select(_ => new Thread(() => nvidia.GetClockOffsets())).ToList();
                polls[0].Start();
                began.Wait();
                Volatile.Write(ref offset, 100);
                LinuxNvidiaGpuControl.InvalidateNvmlCache();
                polls[1].Start();
                polls[2].Start();
                go.Set();
                polls.ForEach(t => t.Join());
                Harness.AssertEqual(100, nvidia.GetClockOffsets()?.core, "offset after the write");
                Harness.AssertEqual(2, reads, "one read before the write, one shared after it");
                Harness.Assert(nvidia.GetTuningInfo() is { CapsKnown: true, Caps.ClockOffset: true, Offsets.core: 100 }, "tuning info");

                LinuxNvidiaGpuControl.ReadNvmlInfo = () =>
                {
                    LinuxNvidiaGpuControl.InvalidateNvmlCache();
                    return "core-range=-1000,1000\nmem-range=-2000,6000\ncore-offset=0\nmem-offset=0\npower-mgmt=1";
                };
                LinuxNvidiaGpuControl.InvalidateNvmlCache();
                Harness.AssertEqual(null, nvidia.GetClockOffsets(), "offsets from before a write");
                Harness.Assert(nvidia.GetTuningInfo() is { CapsKnown: true, OffsetsKnown: false }, "limits from before a write");

                LinuxNvidiaGpuControl.ReadNvmlInfo = () => null;
                LinuxNvidiaGpuControl.InvalidateNvmlCache();
                Harness.AssertEqual(null, nvidia.GetClockOffsets(), "offsets after a failed read");
                Harness.Assert(nvidia.GetCapabilities().PowerLimit && nvidia.MayHaveClockOffsets(), "still supported");
                Harness.Assert(nvidia.GetTuningInfo() is { CapsKnown: true, CoreRange: not null, MemRange: not null, OffsetsKnown: false }, "ranges stay, offsets unknown");

                File.WriteAllText(Path.Combine(gpu, "information"), "Model: \t\t NVIDIA GeForce RTX 5090 Laptop GPU\n");
                LinuxNvidiaGpuControl.NoteGpuChanged();
                Harness.Assert(!nvidia.CapabilitiesKnown && !nvidia.GetCapabilities().PowerLimit, "another GPU: nothing known");
                Harness.AssertEqual("NVIDIA GeForce RTX 5090 Laptop GPU", nvidia.GetGpuName(), "another GPU: its name");
            }
            finally
            {
                LinuxNvidiaGpuControl.ReadNvmlInfo = read;
                Environment.SetEnvironmentVariable("PATH", path);
                Directory.Delete(Path.Combine(sb.TempRoot, "proc", "driver"), true);
                LinuxNvidiaGpuControl.ResetSmiBreaker();
            }
        });

        Harness.Scenario("WakeForTuningInfo_WakesOnlyForMissingRows", sb =>
        {
            GpuQueryGate.Resume();
            LinuxNvidiaGpuControl.NoteGpuChanged();
            using var smi = new SharedSmi(sb, "echo 3105, 8001, 140, 100");
            string gpu = Path.Combine(sb.TempRoot, "proc", "driver", "nvidia", "gpus", "0000:01:00.0");
            Directory.CreateDirectory(gpu);
            File.WriteAllText(Path.Combine(gpu, "information"), "Model: \t\t NVIDIA GeForce RTX 4060 Laptop GPU\n");
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            string status = Path.Combine(sb.ConfigDir, "runtime_status");
            File.WriteAllText(status, "active\n");
            var path = typeof(LinuxNvidiaGpuControl).GetField("_rtStatusPath", BindingFlags.NonPublic | BindingFlags.Static)!;
            object? before = path.GetValue(null);
            var read = LinuxNvidiaGpuControl.ReadNvmlInfo;
            int reads = 0;
            try
            {
                Environment.SetEnvironmentVariable("PATH", sb.ConfigDir);
                path.SetValue(null, status);
                LinuxNvidiaGpuControl.ReadNvmlInfo = () =>
                {
                    reads++;
                    File.WriteAllText(status, "active\n");
                    return "core-range=-1000,1000\nmem-range=-2000,6000\ncore-offset=100\nmem-offset=500\nlock-gpu=1";
                };
                var nvidia = new LinuxNvidiaGpuControl();
                nvidia.GetCapabilities();
                File.WriteAllText(status, "suspended\n");
                var asleep = nvidia.GetTuningInfo();
                Harness.Assert(asleep is { CapsKnown: true, OffsetsKnown: true, SmiKnown: false } && reads == 1, "asleep: from the cache, no clocks");
                var awake = nvidia.WakeForTuningInfo(asleep);
                Harness.Assert(awake is { SmiKnown: true, OffsetsKnown: true, MaxClocks.core: 3105 } && reads == 2, "woken for the clocks");
                File.WriteAllText(status, "suspended\n");
                Harness.Assert(nvidia.WakeForTuningInfo(awake) == null && reads == 2, "nothing missing: it keeps sleeping");
                GpuQueryGate.Hold("test");
                Harness.Assert(nvidia.WakeForTuningInfo(asleep) == null && reads == 2, "GPU switch: no query");
                GpuQueryGate.Resume();
                Harness.Assert(nvidia.GetClockOffsets() != null, "the offsets stay known");
            }
            finally
            {
                GpuQueryGate.Resume();
                LinuxNvidiaGpuControl.ReadNvmlInfo = read;
                path.SetValue(null, before);
                Environment.SetEnvironmentVariable("PATH", pathEnv);
                Directory.Delete(Path.Combine(sb.TempRoot, "proc", "driver"), true);
                LinuxNvidiaGpuControl.NoteGpuChanged();
            }
        });

        Harness.Scenario("RunCommand_WaitsForTheExitAfterTheOutput", sb =>
        {
            string? Run(string script) =>
                Platform.Linux.SysfsHelper.RunCommandWithTimeout("/bin/sh", new[] { "-c", script }, 5000);
            Harness.AssertEqual("hi", Run("echo hi; exec >&- 2>&-; sleep 0.3"), "slow exit");
            Harness.AssertEqual(null, Run("echo hi; exec >&- 2>&-; sleep 0.3; exit 3"), "slow exit with an error");
            string pidFile = Path.Combine(sb.ConfigDir, "pid");
            Harness.AssertEqual(null, Platform.Linux.SysfsHelper.RunCommandWithTimeout("/bin/sh",
                new[] { "-c", $"echo $$ > {pidFile}; echo hi; exec >&- 2>&-; exec sleep 30" }, 1000), "no exit");
            string proc = "/proc/" + File.ReadAllText(pidFile).Trim();
            Harness.Assert(SpinWait.SpinUntil(() => !Directory.Exists(proc), 5000), "killed");
        });

        Harness.Scenario("LiveStatus_Driver620_HasAPowerLimit", sb =>
        {
            const string driver620 = "49.54, 14, 210, 405, 210, 4.14, [N/A], 298, 8188, P8, 0x0000000000000001, 1, 8";
            var s = LinuxNvidiaGpuControl.ParseLiveStatus(driver620 + ", 100.00")!.Value;
            Harness.AssertEqual(100.0, s.PowerLimit, "enforced limit");
            Harness.AssertEqual(50, s.Temp, "temperature");
            Harness.AssertEqual(4.14, s.PowerDraw, "power");
            Harness.AssertEqual(8188, s.VramTotalMb, "VRAM");
            Harness.AssertEqual("P8", s.Pstate, "P-state");
            Harness.AssertEqual(8, s.PcieWidth, "PCIe width");
            s = LinuxNvidiaGpuControl.ParseLiveStatus(driver620.Replace("[N/A]", "80.00") + ", 100.00")!.Value;
            Harness.AssertEqual(80.0, s.PowerLimit, "power.limit first");
            s = LinuxNvidiaGpuControl.ParseLiveStatus(driver620 + ", [N/A]")!.Value;
            Harness.Assert(s.PowerLimit == null && s.CoreClock == 210, "no limit at all: the rest stays");
        });
    }

    /// <summary>A script as the nvidia-smi of the app.</summary>
    private sealed class SharedSmi : IDisposable
    {
        private readonly NvidiaSmi _before = NvidiaSmi.Shared;
        private readonly string _path;

        public SharedSmi(Harness.Sandbox sb, string script)
        {
            _path = Path.Combine(sb.ConfigDir, "nvidia-smi");
            Script(script);
            NvidiaSmi.Shared = new NvidiaSmi(_path);
        }

        public void Script(string body)
        {
            File.WriteAllText(_path, $"#!/bin/sh\n{body}\n");
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => NvidiaSmi.Shared = _before;
    }

    /// <summary>A shell script in place of nvidia-smi, with a clock the test moves.</summary>
    private sealed class FakeSmi
    {
        public readonly NvidiaSmi Runner;
        public readonly string Path;
        public long Now = 1_000_000;
        private readonly string _starts;
        // Short for a script that sleeps, long for one that answers: a loaded machine must not fail the test.
        private int _timeoutMs;

        public FakeSmi(Harness.Sandbox sb, string script, Action<System.Diagnostics.Process>? kill = null)
        {
            Path = System.IO.Path.Combine(sb.ConfigDir, "nvidia-smi.sh");
            _starts = System.IO.Path.Combine(sb.ConfigDir, "starts");
            File.WriteAllText(_starts, "");
            Script(script);
            // sh reads the script, so a write that just ended cannot make the start fail (ETXTBSY).
            Runner = new NvidiaSmi("/bin/sh", () => Now, kill);
        }

        public void Script(string body)
        {
            File.WriteAllText(Path, $"echo >> {_starts}\n{body}\n");
            _timeoutMs = body.StartsWith("exec sleep") ? 300 : body.Contains("sleep") ? 1000 : 10_000;
        }

        public string? Run() => Runner.Run(Path, _timeoutMs);

        public int Starts => File.ReadAllText(_starts).Length;
    }
}
