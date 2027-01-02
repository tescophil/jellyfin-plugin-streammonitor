using System.Collections.Concurrent;
using Jellyfin.Plugin.Shared.Cpu;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Finds the transcode of a player that never said it has one. An app that reloads while it plays can ask for a transcode without
/// reporting a new playback. Jellyfin then keeps repeating the app's last report, every second: the old playback, played directly.
/// The ffmpeg it runs still tells whose it is: Jellyfin knows each transcode by the file it writes, with the device and the media.
/// </summary>
public class LostTranscodes
{
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(10);

    private readonly ITranscodeManager _transcodes;
    private readonly ConcurrentDictionary<string, Found> _found = new();

    public LostTranscodes(ITranscodeManager transcodes)
    {
        _transcodes = transcodes;
    }

    /// <summary>Corrects a stream that is being transcoded without its player having said so.</summary>
    /// <param name="r">The stream, with its start and the playback its player reported.</param>
    /// <param name="session">The session that plays it.</param>
    /// <param name="ffmpegs">The ffmpegs that are running.</param>
    public void Correct(StreamRecord r, SessionInfo session, IReadOnlyList<FfmpegUse> ffmpegs)
    {
        var now = DateTime.UtcNow;
        foreach (var old in _found.Where(f => now - f.Value.Asked > Forget).Select(f => f.Key).ToList())
        {
            _found.TryRemove(old, out _);
        }

        // One found earlier still counts when its ffmpeg is done: the player has the rest of the file by then. A new playback starts afresh.
        _found.TryGetValue(r.Id, out var before);
        before = before?.Start == r.Start ? before : null;
        var job = (r.PlaySessionId is { Length: > 0 } id ? _transcodes.GetTranscodingJob(id) : null)
            ?? ffmpegs.Select(JobOf).FirstOrDefault(j => j != null && IsFor(j, r, session))
            ?? before?.Job;
        if (job == null)
        {
            return;
        }

        // Jellyfin clears this with every repeated report, and ffmpeg's next line sets it again.
        var info = session.TranscodingInfo ?? (before?.Job == job ? before.Info : null);
        _found[r.Id] = new Found(job, info, r.Start, now);
        if (r.Method == "Transcode" && job.PlaySessionId == r.PlaySessionId)
        {
            return;
        }

        r.TranscodeId = job.PlaySessionId;
        r.SetMethod("Transcode");
        if (info != null)
        {
            r.Take(info);
        }
        else
        {
            r.TakeArguments(ArgumentsOf(job));
        }
    }

    /// <summary>The arguments of a transcode's ffmpeg.</summary>
    internal static string? ArgumentsOf(TranscodingJob? job)
    {
        try
        {
            return job?.Process?.StartInfo.Arguments;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The file an ffmpeg of Jellyfin's writes, by its command line; null for other ffmpegs.</summary>
    internal static string? OutputOf(string commandLine) =>
        commandLine.LastIndexOf(" -y ", StringComparison.Ordinal) is var at and >= 0 ? commandLine[(at + 4)..].Trim() : null;

    private TranscodingJob? JobOf(FfmpegUse ffmpeg) =>
        OutputOf(ffmpeg.CommandLine) is { Length: > 0 } path
            ? _transcodes.GetTranscodingJob(path, TranscodingJobType.Hls) ?? _transcodes.GetTranscodingJob(path, TranscodingJobType.Progressive)
            : null;

    private static bool IsFor(TranscodingJob job, StreamRecord r, SessionInfo session)
    {
        if (string.IsNullOrEmpty(job.DeviceId)
            || !string.Equals(job.DeviceId, session.DeviceId, StringComparison.OrdinalIgnoreCase)
            || job.MediaSource?.Id is not { Length: > 0 } media
            || !(string.Equals(media, session.PlayState?.MediaSourceId, StringComparison.OrdinalIgnoreCase) || string.Equals(media, r.ItemId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        try
        {
            // An older one is left over from the device's previous playback: Jellyfin ends it a minute after it was last asked for.
            return job.Process is { } p && p.StartTime.ToUniversalTime() >= r.Start;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // It ended while we looked.
            return false;
        }
    }

    private sealed record Found(TranscodingJob Job, TranscodingInfo? Info, DateTime Start, DateTime Asked);
}
