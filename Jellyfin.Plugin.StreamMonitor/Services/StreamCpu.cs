using Jellyfin.Plugin.Shared.Cpu;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>Divides the ffmpegs that are running over the streams they work for.</summary>
public static class StreamCpu
{
    /// <summary>Fills in the CPU use of every stream.</summary>
    /// <param name="rows">The streams.</param>
    /// <param name="reading">CPU use now.</param>
    /// <param name="transcode">The process id of the ffmpeg Jellyfin runs for a playback, by its id; null when there is none.</param>
    public static void Fill(IReadOnlyCollection<StreamRecord> rows, CpuReading reading, Func<string, int?> transcode)
    {
        if (!reading.Ready)
        {
            return;
        }

        foreach (var r in rows.Where(r => !r.Stopping))
        {
            r.FeedCpu = r.FeedName == null ? null : Sum(reading.Ffmpegs.Where(f => f.CommandLine.Contains(r.FeedName, StringComparison.Ordinal)));
            r.PlaybackCpu = r.PlaySessionId is { } id && transcode(id) is { } pid
                ? reading.Of(pid)
                : r.Method == "Transcode" && r.LiveId != null && rows.Count(o => o.LiveId == r.LiveId && o.Method == "Transcode" && !o.Stopping) == 1

                    // The player didn't say which playback it is, but nobody else has this channel converted.
                    ? Sum(reading.Ffmpegs.Where(f => f.CommandLine.Contains("/LiveStreamFiles/" + r.LiveId, StringComparison.OrdinalIgnoreCase)))
                    : null;
            r.Cpu = r.FeedCpu == null && r.PlaybackCpu == null ? null : (r.FeedCpu ?? 0) + (r.PlaybackCpu ?? 0);
        }
    }

    private static double? Sum(IEnumerable<FfmpegUse> ffmpegs)
    {
        var list = ffmpegs.ToList();
        return list.Count == 0 ? null : list.Sum(f => f.Percent);
    }
}
