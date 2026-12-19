using System.Collections.Concurrent;
using System.Diagnostics;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Works out a process's CPU use from its total CPU time, as a percent of the whole machine (all cores together).
/// Readings closer than 2 seconds reuse the last value, so several open pages don't make the numbers jumpy.
/// </summary>
public sealed class CpuSampler
{
    private readonly Func<TimeSpan> _cpuTime;
    private readonly object _lock = new();
    private DateTime _lastAt;
    private TimeSpan _lastCpu;
    private double? _lastPercent;

    public CpuSampler(Func<TimeSpan> cpuTime, DateTime startedUtc)
    {
        _cpuTime = cpuTime;
        _lastAt = startedUtc;
        _lastCpu = TimeSpan.Zero;
    }

    public double Percent()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_lastPercent != null && (now - _lastAt).TotalSeconds < 2)
            {
                return _lastPercent.Value;
            }

            var cpu = _cpuTime();
            var wall = (now - _lastAt).TotalSeconds;
            var used = (cpu - _lastCpu).TotalSeconds;
            var percent = wall <= 0 ? 0 : Math.Clamp(used / wall / Environment.ProcessorCount * 100, 0, 100);
            _lastAt = now;
            _lastCpu = cpu;
            _lastPercent = percent;
            return percent;
        }
    }
}

/// <summary>CPU use of the machine, of Jellyfin itself, and of all ffmpeg processes (transcodes, Live TV tuners).</summary>
public static class CpuMonitor
{
    private static readonly ConcurrentDictionary<int, (DateTime Start, CpuSampler Sampler)> Ffmpegs = new();
    private static readonly object MachineLock = new();
    private static DateTime _machineAt;
    private static (long Busy, long Total)? _machineLast;
    private static double? _machinePercent;

    private static readonly Lazy<CpuSampler> JellyfinCpu = new(() =>
    {
        var self = Process.GetCurrentProcess();
        return new CpuSampler(
            () =>
            {
                self.Refresh();
                return self.TotalProcessorTime;
            },
            self.StartTime.ToUniversalTime());
    });

    public static double? Jellyfin()
    {
        try
        {
            return JellyfinCpu.Value.Percent();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Total CPU of every ffmpeg process running now, and how many there are.</summary>
    public static (double Percent, int Count) Ffmpeg()
    {
        double total = 0;
        var seen = new HashSet<int>();
        Process[] list;
        try
        {
            list = Process.GetProcessesByName("ffmpeg");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return (0, 0);
        }

        foreach (var p in list)
        {
            try
            {
                var start = p.StartTime.ToUniversalTime();
                var entry = Ffmpegs.AddOrUpdate(
                    p.Id,
                    id => (start, Sampler(id, start)),
                    (id, old) => old.Start == start ? old : (start, Sampler(id, start)));
                total += entry.Sampler.Percent();
                seen.Add(p.Id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException)
            {
                // It ended while we looked.
            }
            finally
            {
                p.Dispose();
            }
        }

        foreach (var id in Ffmpegs.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            Ffmpegs.TryRemove(id, out _);
        }

        return (Math.Min(100, total), seen.Count);
    }

    private static CpuSampler Sampler(int pid, DateTime start) => new(
        () =>
        {
            using var p = Process.GetProcessById(pid);
            return p.TotalProcessorTime;
        },
        start);

    /// <summary>CPU use of the whole machine from /proc/stat, or null where that isn't available (not Linux).</summary>
    public static double? Machine()
    {
        lock (MachineLock)
        {
            if (_machinePercent != null && (DateTime.UtcNow - _machineAt).TotalSeconds < 2)
            {
                return _machinePercent;
            }

            try
            {
                var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
                if (line == null)
                {
                    return null;
                }

                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
                    .Select(v => long.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                var total = f.Take(Math.Min(f.Length, 8)).Sum();
                var idle = f[3] + (f.Length > 4 ? f[4] : 0);
                var now = (Busy: total - idle, Total: total);
                var percent = _machineLast is { } last && now.Total > last.Total
                    ? 100.0 * (now.Busy - last.Busy) / (now.Total - last.Total)
                    : now.Total > 0 ? 100.0 * now.Busy / now.Total : 0;
                _machineLast = now;
                _machineAt = DateTime.UtcNow;
                _machinePercent = Math.Clamp(percent, 0, 100);
                return _machinePercent;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or IndexOutOfRangeException)
            {
                return null;
            }
        }
    }
}
