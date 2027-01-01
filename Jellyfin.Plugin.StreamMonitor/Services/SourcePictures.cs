using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Shared.Picture;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// The picture each stream has at its source, whatever the player gets of it. For Live TV and recordings that is read from the
/// file Jellyfin is saving them in, as a channel's size changes between programmes and adverts.
/// </summary>
public partial class SourcePictures
{
    private const long FirstLook = 32L * 1024 * 1024;
    private const long NextLook = 16L * 1024 * 1024;

    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(10);

    private readonly IMediaSourceManager _sources;
    private readonly IRecordingsManager _recordings;
    private readonly IServerConfigurationManager _config;
    private readonly ILogger<SourcePictures> _logger;
    private readonly ConcurrentDictionary<string, Watched> _files = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="SourcePictures"/> class.</summary>
    public SourcePictures(IMediaSourceManager sources, IRecordingsManager recordings, IServerConfigurationManager config, ILogger<SourcePictures> logger)
    {
        _sources = sources;
        _recordings = recordings;
        _config = config;
        _logger = logger;
    }

    /// <summary>The source of what a session plays, or null when it has no picture or it isn't known yet.</summary>
    public StreamPicture? Of(SessionInfo session, BaseItem? item)
    {
        item ??= session.FullNowPlayingItem;
        try
        {
            if (session.PlayState?.LiveStreamId is { Length: > 0 } id && _sources.GetLiveStreamInfo(id) is { } live)
            {
                return InFile(Path.Combine(_config.GetTranscodePath(), live.UniqueId + ".ts")) ?? From(live.MediaSource?.MediaStreams);
            }

            return item is null or LiveTvChannel ? null : From(item.GetMediaStreams());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not read the source picture of {Item}", item?.Name);
            return null;
        }
    }

    /// <summary>
    /// The live stream a session plays: Jellyfin's id for it, and the name its TV plugin gave it. The plugin's ffmpeg writes that name
    /// into the stream, and has it on its command line, so this tells which ffmpeg fetches it. Null for other tuners.
    /// </summary>
    public (string? Id, string? Name) LiveOf(SessionInfo session) =>
        session.PlayState?.LiveStreamId is { Length: > 0 } id && _sources.GetLiveStreamInfo(id) is { } live
            ? (live.UniqueId, _files.GetValueOrDefault(Path.Combine(_config.GetTranscodePath(), live.UniqueId + ".ts"))?.Name)
            : (null, null);

    /// <summary>The same name for a recording in progress.</summary>
    /// <param name="timerId">The own (external) id of its Live TV timer.</param>
    public string? NameOfRecording(string? timerId) =>
        string.IsNullOrEmpty(timerId) || _recordings.GetActiveRecordingPath(timerId) is not { Length: > 0 } path ? null : _files.GetValueOrDefault(path)?.Name;

    /// <summary>The source of a recording in progress.</summary>
    /// <param name="timerId">The own (external) id of its Live TV timer.</param>
    public StreamPicture? OfRecording(string? timerId)
    {
        try
        {
            return string.IsNullOrEmpty(timerId) || _recordings.GetActiveRecordingPath(timerId) is not { Length: > 0 } path ? null : InFile(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not read the source picture of a recording");
            return null;
        }
    }

    private static StreamPicture? From(IEnumerable<MediaStream>? streams) =>
        streams?.FirstOrDefault(s => s.Type == MediaStreamType.Video) is { Width: int w and > 0, Height: int h and > 0 } v
            ? new StreamPicture(v.Codec ?? string.Empty, w, h, v.IsInterlaced)
            : null;

    /// <summary>The last picture in an MPEG-TS file that is being written.</summary>
    private StreamPicture? InFile(string path)
    {
        foreach (var old in _files.Where(f => DateTime.UtcNow - f.Value.Asked > Forget).Select(f => f.Key).ToList())
        {
            _files.TryRemove(old, out _);
        }

        if (!_files.TryGetValue(path, out var w))
        {
            if (!File.Exists(path))
            {
                return null;
            }

            w = _files.GetOrAdd(path, _ => new Watched());
        }

        lock (w)
        {
            var now = DateTime.UtcNow;
            w.Asked = now;
            if (w.Scan.Last != null && now - w.Looked < Every)
            {
                return w.Scan.Last;
            }

            w.Looked = now;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                file.Position = Math.Max(w.Read, file.Length - (w.Scan.Last == null ? FirstLook : NextLook));
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = file.Read(buffer)) > 0)
                {
                    w.Scan.Feed(buffer.AsSpan(0, read));
                    if (w.Name == null && buffer.AsSpan(0, read).IndexOf("livetv-"u8) is var at and >= 0
                        && StreamName().Match(Encoding.ASCII.GetString(buffer, at, Math.Min(60, read - at))) is { Success: true } name)
                    {
                        w.Name = name.Value;
                    }
                }

                w.Read = file.Position;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The stream has just ended: what was seen last still holds.
            }

            return w.Scan.Last;
        }
    }

    [GeneratedRegex("^livetv-[a-z0-9]+-[0-9a-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex StreamName();

    private sealed class Watched
    {
        public PictureScan Scan { get; } = new();

        public string? Name { get; set; }

        public long Read { get; set; }

        public DateTime Looked { get; set; }

        public DateTime Asked { get; set; }
    }
}
