using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>What the monitor's own video costs. Its pictures are drawn inside Jellyfin, so that part is timed here; its ffmpeg is known by its process id.</summary>
public class MonitorCpu
{
    /// <summary>The same time as the other CPU figures look back over.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Run, byte> _runs = new();

    /// <summary>Notes that the monitor's video started.</summary>
    /// <param name="key">Whose it is: the viewer's row, or the name of the Live TV stream.</param>
    /// <param name="pid">The process id of its ffmpeg.</param>
    /// <returns>The video; dispose it when it ends.</returns>
    public Run Started(string key, int pid)
    {
        var run = new Run(this, key, pid);
        _runs[run] = 0;
        return run;
    }

    /// <summary>The monitor's video under a name, or null when that isn't the monitor's. One player can have it open twice while it reconnects.</summary>
    /// <param name="key">The name given to <see cref="Started"/>.</param>
    /// <returns>The ffmpegs, and the drawing as a percent of the whole machine.</returns>
    public MonitorUse? Of(string key)
    {
        var runs = _runs.Keys.Where(r => r.Key == key).ToList();
        return runs.Count == 0 ? null : new MonitorUse(runs.Select(r => r.Pid).ToList(), runs.Sum(r => r.Drawing(Stopwatch.GetTimestamp(), Environment.ProcessorCount)));
    }

    /// <summary>The CPU time this thread has used, or just the time where that can't be read (not Linux).</summary>
    internal static TimeSpan ThreadTime()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (ClockGetTime(3, out var t) == 0)
                {
                    return TimeSpan.FromSeconds(t.Seconds) + TimeSpan.FromMicroseconds(t.Nanoseconds / 1000.0);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        return Stopwatch.GetElapsedTime(0);
    }

    // 3 = CLOCK_THREAD_CPUTIME_ID
    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clock, out TimeSpec time);

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    /// <summary>One video the monitor is making.</summary>
    public sealed class Run : IDisposable
    {
        private readonly MonitorCpu _owner;
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly Queue<(long At, TimeSpan Used)> _drawn = new();

        internal Run(MonitorCpu owner, string key, int pid)
        {
            (_owner, Key, Pid) = (owner, key, pid);
        }

        internal string Key { get; }

        internal int Pid { get; }

        /// <summary>Times the drawing of one picture. It has to stay on this thread.</summary>
        public T Draw<T>(Func<T> draw)
        {
            var before = ThreadTime();
            try
            {
                return draw();
            }
            finally
            {
                Drew(Stopwatch.GetTimestamp(), ThreadTime() - before);
            }
        }

        /// <inheritdoc />
        public void Dispose() => _owner._runs.TryRemove(this, out _);

        internal void Drew(long at, TimeSpan used)
        {
            lock (_drawn)
            {
                _drawn.Enqueue((at, used));
                Trim(at);
            }
        }

        internal double Drawing(long now, int cores)
        {
            lock (_drawn)
            {
                Trim(now);

                // One picture a second: in the first moments a single one would count for far too much.
                var seconds = Math.Clamp(Stopwatch.GetElapsedTime(_start, now).TotalSeconds, 1, Window.TotalSeconds);
                return Math.Clamp(_drawn.Sum(d => d.Used.TotalSeconds) / seconds / cores * 100, 0, 100);
            }
        }

        private void Trim(long now)
        {
            while (_drawn.TryPeek(out var d) && Stopwatch.GetElapsedTime(d.At, now) > Window)
            {
                _drawn.Dequeue();
            }
        }
    }
}

/// <summary>What the monitor's own video uses.</summary>
/// <param name="Pids">Its ffmpegs.</param>
/// <param name="Drawing">Drawing the pictures, as a percent of the whole machine.</param>
public sealed record MonitorUse(IReadOnlyList<int> Pids, double Drawing);
