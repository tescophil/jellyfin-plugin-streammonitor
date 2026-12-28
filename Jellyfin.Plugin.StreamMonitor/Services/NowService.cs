using Jellyfin.Plugin.Shared.Cpu;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

public class NowCounts
{
    public int Streams { get; set; }

    public int LiveTv { get; set; }

    public int Recording { get; set; }

    public int Recordings { get; set; }

    public int Local { get; set; }

    public int Transcoding { get; set; }

    public long Bandwidth { get; set; }
}

public class NowCpu
{
    /// <summary>False until there are two readings to compare.</summary>
    public bool Ready { get; set; }

    public double? Machine { get; set; }

    public double? Jellyfin { get; set; }

    public double Ffmpeg { get; set; }

    public int FfmpegCount { get; set; }

    public int Cores { get; set; }
}

/// <summary>What is streaming now, for the dashboard page and the Live TV channel.</summary>
public class NowSnapshot
{
    public DateTime Now { get; set; }

    public List<StreamRecord> Streams { get; set; } = new();

    public NowCounts Counts { get; set; } = new();

    public NowCpu Cpu { get; set; } = new();

    public int RefreshSeconds { get; set; }
}

public class NowService
{
    private readonly ISessionManager _sessions;
    private readonly StreamDescriber _describer;
    private readonly PlaybackTracker _tracker;
    private readonly MonitorViewers _viewers;
    private readonly ILogger<NowService> _logger;
    private readonly StoppingRows _stopping = new();

    public NowService(ISessionManager sessions, StreamDescriber describer, PlaybackTracker tracker, MonitorViewers viewers, ILogger<NowService> logger)
    {
        _viewers = viewers;
        _sessions = sessions;
        _describer = describer;
        _tracker = tracker;
        _logger = logger;
    }

    public NowSnapshot Snapshot()
    {
        var now = DateTime.UtcNow;
        var rows = new List<StreamRecord>();
        foreach (var s in _sessions.Sessions.Where(s => s.FullNowPlayingItem != null))
        {
            try
            {
                if (_describer.Describe(s) is { } r)
                {
                    r.Start = _tracker.StartOf(r.Id) ?? now;
                    rows.Add(r);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Could not describe session {Session}", s.Id);
            }
        }

        var connected = _sessions.Sessions.Select(s => s.Id).ToHashSet();
        rows = _stopping.Apply(rows, _tracker.Started().Where(r => r.SessionId != null && connected.Contains(r.SessionId)).ToList(), now);
        rows.AddRange(_tracker.Recordings());
        rows.AddRange(_viewers.Now());
        rows = rows.OrderBy(r => r.Start).ToList();
        var cpu = CpuUse.Read();
        return new NowSnapshot
        {
            Now = now,
            Streams = rows,
            Counts = new NowCounts
            {
                Streams = rows.Count,
                LiveTv = rows.Count(r => r.Kind == StreamKinds.LiveTv),
                Recording = rows.Count(r => r.Kind == StreamKinds.Recording),
                Local = rows.Count(r => r.Group == "local"),
                Recordings = rows.Count(r => r.Group == "recordings"),
                Transcoding = rows.Count(r => r.Method == "Transcode" && !r.Stopping),
                Bandwidth = rows.Where(r => r.Kind != StreamKinds.Recording && !r.Stopping).Sum(r => (long)(r.Bitrate ?? 0))
            },
            Cpu = new NowCpu
            {
                Ready = cpu.Ready,
                Machine = cpu.Machine,
                Jellyfin = cpu.Jellyfin,
                Ffmpeg = Math.Min(100, cpu.Ffmpegs.Sum(f => f.Percent)),
                FfmpegCount = cpu.Ffmpegs.Count,
                Cores = Environment.ProcessorCount
            },
            RefreshSeconds = Math.Clamp(Plugin.Instance!.Configuration.RefreshSeconds, 2, 60)
        };
    }
}
