using Jellyfin.Plugin.Shared.Cpu;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>Divides the ffmpegs that are running over the streams they work for.</summary>
public static class StreamCpu
{
    /// <summary>Fills in the CPU use of every stream.</summary>
    /// <param name="rows">The streams.</param>
    /// <param name="reading">CPU use now.</param>
    /// <param name="transcode">The process id of the ffmpeg Jellyfin runs for a playback, by its id; null when there is none.</param>
    /// <param name="monitor">What the monitor's own video uses, by its row or the name of its stream; null when it is something else.</param>
    public static void Fill(IReadOnlyCollection<StreamRecord> rows, CpuReading reading, Func<string, int?> transcode, Func<string, MonitorUse?> monitor)
    {
        if (!reading.Ready)
        {
            return;
        }

        var playing = rows.Where(r => !r.Stopping).ToList();
        var transcodes = playing.Select(r => r.TranscodeId ?? r.PlaySessionId).OfType<string>().Select(transcode).OfType<int>().ToHashSet();
        var claimed = new HashSet<int>(transcodes);
        double? Sum(Func<FfmpegUse, bool> which)
        {
            var list = reading.Ffmpegs.Where(which).ToList();
            claimed.UnionWith(list.Select(f => f.Pid));
            return list.Count == 0 ? null : list.Sum(f => f.Percent);
        }

        foreach (var r in playing)
        {
            var own = monitor(r.FeedName ?? r.Id);
            r.DrawingCpu = own?.Drawing;
            r.FeedCpu = own != null ? Sum(f => own.Pids.Contains(f.Pid))
                : r.FeedName == null ? null : Sum(f => f.CommandLine.Contains(r.FeedName, StringComparison.Ordinal));
            r.PlaybackCpu = (r.TranscodeId ?? r.PlaySessionId) is { } id && transcode(id) is { } pid
                ? reading.Of(pid)
                : r.Method == "Transcode" && r.LiveId != null && playing.Count(o => o.LiveId == r.LiveId && o.Method == "Transcode") == 1

                    // The player didn't say which playback it is, but nobody else has this channel converted.
                    ? Sum(f => f.CommandLine.Contains("/LiveStreamFiles/" + r.LiveId, StringComparison.OrdinalIgnoreCase))

                    // Jellyfin saves some recordings with an ffmpeg. Somebody watching one has its path on theirs too.
                    : r.RecordingPath is { Length: > 0 } path
                        ? Sum(f => !transcodes.Contains(f.Pid) && f.CommandLine.Contains(path, StringComparison.Ordinal))
                        : null;
            r.Cpu = r.FeedCpu == null && r.PlaybackCpu == null && r.DrawingCpu == null ? null : (r.FeedCpu ?? 0) + (r.PlaybackCpu ?? 0) + (r.DrawingCpu ?? 0);
        }

        // With no ffmpeg of its own, Jellyfin only passes the data on. A file played directly never has one; for the others that is only
        // sure when every ffmpeg belongs to another stream, as a channel's feed can't be recognised in its first moments.
        var allKnown = reading.Ffmpegs.All(f => claimed.Contains(f.Pid));
        foreach (var r in playing.Where(r => r.Cpu == null && r.FeedName == null))
        {
            r.NoFfmpeg = r.Kind is not (StreamKinds.LiveTv or StreamKinds.Recording) && r.Method == "DirectPlay"
                || (allKnown && (r.Method is "DirectPlay" or "DirectStream" || r.Kind == StreamKinds.Recording));
        }
    }
}
