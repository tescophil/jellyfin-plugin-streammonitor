namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>Kinds of stream, as shown in the Type column.</summary>
public static class StreamKinds
{
    public const string LiveTv = "LiveTv";
    public const string Recording = "Recording";
    public const string RecordedTv = "RecordedTv";
    public const string Movie = "Movie";
    public const string Episode = "Episode";
    public const string Music = "Music";
    public const string Audiobook = "Audiobook";
    public const string Video = "Video";
    public const string Other = "Other";

    /// <summary>The group a kind belongs to for the filters: livetv, recordings or local.</summary>
    public static string Group(string kind) => kind switch
    {
        LiveTv => "livetv",
        Recording or RecordedTv => "recordings",
        _ => "local"
    };
}

/// <summary>One stream: something playing now, a recording in progress, or a finished entry in the history.</summary>
public class StreamRecord
{
    public string Id { get; set; } = string.Empty;

    public string Kind { get; set; } = StreamKinds.Other;

    public string Group => StreamKinds.Group(Kind);

    public string Title { get; set; } = string.Empty;

    public string? Subtitle { get; set; }

    /// <summary>The Live TV channel (live TV, recordings) or null.</summary>
    public string? Channel { get; set; }

    public string? ItemId { get; set; }

    public string? SessionId { get; set; }

    public string User { get; set; } = string.Empty;

    public string? Device { get; set; }

    public string? Client { get; set; }

    public string? Address { get; set; }

    /// <summary>Where the viewer is: on the home network or somewhere else. Only in Streaming now.</summary>
    public string? Location { get; set; }

    /// <summary>The CPU use of this stream, as a percent of the whole machine: its ffmpegs, and for the monitor itself the drawing. Null when not known. Only in Streaming now.</summary>
    public double? Cpu { get; set; }

    /// <summary>The part of <see cref="Cpu"/> that fetches the channel, which everybody on the channel shares.</summary>
    public double? FeedCpu { get; set; }

    /// <summary>The part of <see cref="Cpu"/> that repackages or re-encodes it for this player.</summary>
    public double? PlaybackCpu { get; set; }

    /// <summary>The part of <see cref="Cpu"/> that draws the pictures; only for the monitor itself.</summary>
    public double? DrawingCpu { get; set; }

    /// <summary>No ffmpeg works for this stream: Jellyfin only passes the data on, which takes next to no CPU but can't be measured apart.</summary>
    public bool NoFfmpeg { get; set; }

    /// <summary>The file a recording is being saved in.</summary>
    internal string? RecordingPath { get; set; }

    /// <summary>The name a TV plugin gave the channel's stream, which is on its ffmpeg's command line too.</summary>
    internal string? FeedName { get; set; }

    /// <summary>Jellyfin's id of the live stream.</summary>
    internal string? LiveId { get; set; }

    /// <summary>Jellyfin's id of this playback, by which it knows its transcode.</summary>
    internal string? PlaySessionId { get; set; }

    /// <summary>Jellyfin's id of the playback its transcode is for, when that isn't the one the player reported (see LostTranscodes).</summary>
    internal string? TranscodeId { get; set; }

    /// <summary>DirectPlay, DirectStream, Transcode, or null when not known (recordings).</summary>
    public string? Method { get; set; }

    /// <summary>The playback <see cref="Method"/> is about.</summary>
    private string? _methodOf;

    /// <summary>
    /// Takes over how Jellyfin says it is played. When its transcode has just ended, as when the viewer stops, Jellyfin turns the
    /// player's last report into direct play. A player that really switches starts a new playback.
    /// </summary>
    internal void SetMethod(string? method)
    {
        if (method == null || (Method == "Transcode" && method == "DirectPlay" && (PlaySessionId ?? TranscodeId) != null && _methodOf == PlaySessionId))
        {
            return;
        }

        Method = method;
        _methodOf = PlaySessionId;
    }

    /// <summary>Takes over what Jellyfin says about its transcode.</summary>
    internal void Take(MediaBrowser.Model.Session.TranscodingInfo t)
    {
        VideoCodec = t.VideoCodec;
        AudioCodec = t.AudioCodec;
        VideoDirect = t.IsVideoDirect;
        AudioDirect = t.IsAudioDirect;
        Height = t.Height;
        Bitrate = t.Bitrate;
        var hw = t.HardwareAccelerationType?.ToString();
        HwAccel = string.IsNullOrEmpty(hw) || hw.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : hw;
        Reasons = t.TranscodeReasons == 0 ? null : t.TranscodeReasons.ToString();
    }

    /// <summary>Takes over what the arguments of its ffmpeg say, while Jellyfin doesn't say more. What is copied is as in the file.</summary>
    internal void TakeArguments(string? arguments)
    {
        VideoDirect = VideoCopiedBy(arguments);
        if (VideoDirect != true)
        {
            VideoCodec = null;
            Height = null;
            Bitrate = null;
        }

        AudioDirect = arguments?.Contains("-codec:a:0 copy", StringComparison.Ordinal);
        if (AudioDirect != true)
        {
            AudioCodec = null;
        }
    }

    /// <summary>Whether Jellyfin's ffmpeg copies the picture, by its arguments. Null when they don't say, as for music.</summary>
    internal static bool? VideoCopiedBy(string? arguments) =>
        System.Text.RegularExpressions.Regex.Match(arguments ?? string.Empty, @"-codec:v:0 (\S+)") is { Success: true } m ? m.Groups[1].Value == "copy" : null;

    /// <summary>Jellyfin calls it a transcode too when it only puts the picture in another container for the player, which takes next to no CPU.</summary>
    internal bool Repackaged => Method == "Transcode" && VideoDirect == true;

    /// <summary>The picture (or the music) is really re-encoded.</summary>
    internal bool Transcoded => Method == "Transcode" && !Repackaged;

    public bool Paused { get; set; }

    public string? VideoCodec { get; set; }

    public string? AudioCodec { get; set; }

    public bool? VideoDirect { get; set; }

    public bool? AudioDirect { get; set; }

    public int? Height { get; set; }

    public int? Bitrate { get; set; }

    /// <summary>The size of the picture at its source, such as 1080p, whatever the player gets of it.</summary>
    public string? Source { get; set; }

    /// <summary>The source's codec and exact size.</summary>
    public string? SourceDetail { get; set; }

    public string? HwAccel { get; set; }

    public string? Reasons { get; set; }

    public DateTime Start { get; set; }

    public DateTime? End { get; set; }

    public long? PositionTicks { get; set; }

    public long? RuntimeTicks { get; set; }

    /// <summary>Seconds spent paused (history only).</summary>
    public long PausedSeconds { get; set; }

    /// <summary>Seconds since the app last told Jellyfin how playback is going (null for recordings).</summary>
    public int? LastSeenSeconds { get; set; }

    /// <summary>The app has stopped reporting (crashed or lost its connection) but Jellyfin still lists it as playing.</summary>
    public bool Stale { get; set; }

    /// <summary>Playback has ended, and the row stays for a moment in case something else is starting (see StoppingRows).</summary>
    public bool Stopping { get; set; }

    /// <summary>The client takes remote commands (pause, stop, message).</summary>
    public bool CanControl { get; set; }

    /// <summary>Recordings: the Live TV timer, so the recording can be stopped.</summary>
    public string? TimerId { get; set; }

    /// <summary>Recordings: when the programme ends.</summary>
    public DateTime? Ends { get; set; }

    /// <summary>History: played to the end (or a recording that finished on time).</summary>
    public bool Completed { get; set; }

    /// <summary>The monitor cast to a Cast device: its address, so Stop can stop the cast.</summary>
    public string? CastHost { get; set; }

    public int? CastPort { get; set; }

    public StreamRecord Copy() => (StreamRecord)MemberwiseClone();
}
