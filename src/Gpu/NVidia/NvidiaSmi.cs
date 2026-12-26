using System.Diagnostics;
using GHelper.Linux.Helpers;

namespace GHelper.Linux.Gpu.NVidia;

/// <summary>
/// Runs nvidia-smi, one at a time, and pauses when it does not answer. A slow machine and a
/// wedged driver look the same at first, so the pauses grow but always end. A wedged driver
/// also leaves the killed nvidia-smi in uninterruptible sleep with the NVML lock, and every
/// later one blocks behind it: no new one starts while an earlier one is alive.
/// </summary>
internal sealed class NvidiaSmi(string command = "nvidia-smi", Func<long>? now = null, Action<Process>? kill = null)
{
    // Set by tests only.
    public static NvidiaSmi Shared { get; set; } = new();

    private const int FailThreshold = 2;
    private const long FirstPauseMs = 15_000;
    private const long MaxPauseMs = 240_000;
    // The kill of a healthy process, and a normal exit, take less.
    private const int MinExitWaitMs = 100;

    private readonly Func<long> _now = now ?? (() => Environment.TickCount64);
    private readonly Action<Process> _kill = kill ?? (p => p.Kill());

    private readonly object _runLock = new();
    // Never held while nvidia-smi runs, so IsUnresponsive and Reset do not wait.
    private readonly object _stateLock = new();
    private int _failStreak;
    private long _pausedUntil;
    private int _failures;
    private int _generation;
    private Process? _earlier;
    private bool _missingLogged;

    /// <summary>True during a pause, or while an nvidia-smi that should be gone is still alive.</summary>
    public bool IsUnresponsive
    {
        get
        {
            lock (_stateLock)
                return _now() < _pausedUntil || EarlierAlive();
        }
    }

    /// <summary>True while an nvidia-smi that should be gone is still alive: the driver hangs, not just the machine.</summary>
    public bool IsStuck
    {
        get
        {
            lock (_stateLock)
                return EarlierAlive();
        }
    }

    /// <summary>Forget the failures. One that is still on its way does not count.</summary>
    public void Reset()
    {
        lock (_stateLock)
        {
            _generation++;
            _failStreak = 0;
            _pausedUntil = 0;
        }
    }

    /// <summary>The output, or null when nvidia-smi failed or did not run. skip is asked right before the start.</summary>
    public string? Run(string args, int timeoutMs, Func<bool>? skip = null)
    {
        int failures = Volatile.Read(ref _failures);
        lock (_runLock)
        {
            int generation;
            lock (_stateLock)
            {
                // A failure while this caller waited is the same slow period: do not add to it.
                if (failures != _failures || _now() < _pausedUntil || EarlierAlive())
                    return null;
                generation = _generation;
            }
            if (skip?.Invoke() == true)
                return null;

            string? output = null;
            bool? ok = false;
            try
            {
                (output, ok) = Execute(args, timeoutMs);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Not installed (Fedora RPM Fusion): says nothing about the driver.
                if (!_missingLogged)
                    Logger.WriteLine($"NVIDIA: {command} did not start: {ex.Message}");
                _missingLogged = true;
                return null;
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"NVIDIA: {command} {args} failed", ex);
            }
            if (ok != null)
                Note(ok.Value, generation);
            return output;
        }
    }

    // ok null: the answer came but the process stays, so it is neither a success nor a failure.
    private (string? output, bool? ok) Execute(string args, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        var proc = Process.Start(new ProcessStartInfo(command, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();

        string? output = null;
        if (stdout.Wait(timeoutMs))
            output = stdout.Result.Trim();
        else
        {
            Logger.WriteLine($"RunCommand timeout: {command} {args}");
            try
            { _kill(proc); }
            catch { }
        }

        if (!proc.WaitForExit((int)Math.Max(MinExitWaitMs, timeoutMs - clock.ElapsedMilliseconds)))
        {
            Logger.WriteLine($"NVIDIA: {command} (pid {proc.Id}) does not exit - no new one until it is gone");
            lock (_stateLock)
                _earlier = proc;
            return string.IsNullOrEmpty(output) ? (null, false) : (output, null);
        }

        using (proc)
        {
            if (output == null || proc.ExitCode == 0)
                return (output, output != null);
            Logger.WriteLine($"RunCommand({command} {args}) failed with exit code {proc.ExitCode}: "
                + (stderr.Wait(MinExitWaitMs) ? stderr.Result.Trim() : ""));
            return (null, false);
        }
    }

    private void Note(bool ok, int generation)
    {
        lock (_stateLock)
        {
            if (generation != _generation)
                return;
            if (ok)
            {
                if (_failStreak >= FailThreshold)
                    Logger.WriteLine("NVIDIA: nvidia-smi answers again");
                _failStreak = 0;
                return;
            }
            _failures++;
            if (++_failStreak < FailThreshold)
                return;
            long pause = Math.Min(FirstPauseMs << Math.Min(_failStreak - FailThreshold, 8), MaxPauseMs);
            _pausedUntil = _now() + pause;
            Logger.WriteLine($"NVIDIA: nvidia-smi unresponsive - pausing GPU queries for {pause / 1000}s");
        }
    }

    // Call with _stateLock held.
    private bool EarlierAlive()
    {
        if (_earlier == null)
            return false;
        if (!_earlier.HasExited)
            return true;
        _earlier.Dispose();
        _earlier = null;
        return false;
    }
}
