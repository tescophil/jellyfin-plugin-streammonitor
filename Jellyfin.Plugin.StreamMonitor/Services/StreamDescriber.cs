using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Shared.Picture;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>Turns a Jellyfin session (and what it plays) into a <see cref="StreamRecord"/>.</summary>
public class StreamDescriber
{
    private readonly ILibraryManager _library;
    private readonly IRecordingsManager _recordings;
    private readonly ILogger<StreamDescriber> _logger;
    private readonly ConcurrentDictionary<Guid, (DateTime At, string? Programme)> _programmes = new();
    private (DateTime At, string[] Paths) _recordingPaths = (DateTime.MinValue, Array.Empty<string>());

    private readonly SourcePictures _pictures;

    public StreamDescriber(ILibraryManager library, IRecordingsManager recordings, SourcePictures pictures, ILogger<StreamDescriber> logger)
    {
        _pictures = pictures;
        _library = library;
        _recordings = recordings;
        _logger = logger;
    }

    /// <summary>Describes what a session is playing, or null when it plays nothing.</summary>
    public StreamRecord? Describe(SessionInfo session, BaseItem? item = null)
    {
        item ??= session.FullNowPlayingItem;
        if (item == null)
        {
            return null;
        }

        var r = new StreamRecord
        {
            Id = Key(session.Id, item.Id),
            SessionId = session.Id,
            ItemId = item.Id.ToString("N"),
            User = session.UserName ?? "Someone",
            Device = session.DeviceName,
            Client = session.Client,
            Address = session.RemoteEndPoint,
            CanControl = session.SupportsRemoteControl,
            RuntimeTicks = item.RunTimeTicks
        };
        Fill(r, item);
        Update(r, session, item);
        return r;
    }

    /// <summary>No progress report and no other activity for this long means the app has probably gone.</summary>
    public const int StaleSeconds = 300;

    public static string Key(string sessionId, Guid itemId) => sessionId + "|" + itemId.ToString("N");

    /// <summary>Refreshes what changes during playback: method, codecs, position, paused.</summary>
    public void Update(StreamRecord r, SessionInfo session, BaseItem? item = null)
    {
        SetSource(r, _pictures.Of(session, item));
        (r.LiveId, r.FeedName) = _pictures.LiveOf(session);
        var ps = session.PlayState;
        // Paused apps stop sending progress but keep their connection (and so their activity time) alive.
        var seen = session.LastPlaybackCheckIn > session.LastActivityDate ? session.LastPlaybackCheckIn : session.LastActivityDate;
        if (seen > DateTime.MinValue.AddYears(1))
        {
            r.LastSeenSeconds = (int)Math.Max(0, (DateTime.UtcNow - seen).TotalSeconds);
            r.Stale = r.LastSeenSeconds > StaleSeconds;
        }

        r.SetMethod(ps?.PlayMethod?.ToString());
        r.Paused = ps?.IsPaused ?? false;
        if (ps?.PositionTicks is long pos && r.Kind != StreamKinds.LiveTv)
        {
            r.PositionTicks = pos;
        }

        var t = session.TranscodingInfo;
        if (t != null)
        {
            r.VideoCodec = t.VideoCodec;
            r.AudioCodec = t.AudioCodec;
            r.VideoDirect = t.IsVideoDirect;
            r.AudioDirect = t.IsAudioDirect;
            r.Height = t.Height;
            r.Bitrate = t.Bitrate;
            var hw = t.HardwareAccelerationType?.ToString();
            r.HwAccel = string.IsNullOrEmpty(hw) || hw.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : hw;
            r.Reasons = t.TranscodeReasons == 0 ? null : t.TranscodeReasons.ToString();
        }
        else if (session.FullNowPlayingItem is { } playing && r.VideoCodec == null && r.AudioCodec == null)
        {
            // Direct play: no transcode info, so show the file's own streams.
            try
            {
                var streams = playing.GetMediaStreams();
                var v = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                var a = streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.IsDefault)
                        ?? streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio);
                r.VideoCodec = v?.Codec;
                r.AudioCodec = a?.Codec;
                r.VideoDirect = v == null ? null : true;
                r.AudioDirect = a == null ? null : true;
                r.Height = v?.Height;
                r.Bitrate = (playing as Video)?.TotalBitrate ?? a?.BitRate;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Could not read media streams of {Item}", playing.Name);
            }
        }
    }

    /// <summary>Notes a recording's source picture.</summary>
    public void UpdateRecording(StreamRecord r, string? timerId)
    {
        SetSource(r, _pictures.OfRecording(timerId));
        r.FeedName = _pictures.NameOfRecording(timerId);
        r.RecordingPath = string.IsNullOrEmpty(timerId) ? null : _recordings.GetActiveRecordingPath(timerId);
    }

    /// <summary>Keeps what was known: the last report of a stream that stops comes when its file is gone.</summary>
    private static void SetSource(StreamRecord r, StreamPicture? picture)
    {
        if (picture != null)
        {
            r.Source = picture.Label;
            r.SourceDetail = picture.Detail;
        }
    }

    private void Fill(StreamRecord r, BaseItem item)
    {
        switch (item)
        {
            case LiveTvChannel ch:
                r.Kind = StreamKinds.LiveTv;
                r.Title = ch.Name;
                r.Channel = ch.Name;
                r.Subtitle = Programme(ch.Id);
                r.RuntimeTicks = null;
                return;
            case Episode ep:
                r.Kind = IsRecording(item) ? StreamKinds.RecordedTv : StreamKinds.Episode;
                r.Title = string.IsNullOrEmpty(ep.SeriesName) ? ep.Name : ep.SeriesName;
                var se = ep.ParentIndexNumber is int s && ep.IndexNumber is int e ? $"S{s:00}E{e:00}" : null;
                r.Subtitle = string.Join(" · ", new[] { se, ep.Name == r.Title ? null : ep.Name }.Where(x => !string.IsNullOrEmpty(x)));
                return;
            case Movie m:
                r.Kind = IsRecording(item) ? StreamKinds.RecordedTv : StreamKinds.Movie;
                r.Title = m.Name;
                r.Subtitle = m.ProductionYear?.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return;
            case AudioBook b:
                r.Kind = StreamKinds.Audiobook;
                r.Title = b.Name;
                r.Subtitle = string.Join(", ", b.Artists ?? Array.Empty<string>());
                return;
            case Audio a:
                r.Kind = StreamKinds.Music;
                r.Title = a.Name;
                r.Subtitle = string.Join(" · ", new[] { string.Join(", ", a.Artists ?? Array.Empty<string>()), a.Album }
                    .Where(x => !string.IsNullOrEmpty(x)));
                return;
            default:
                r.Kind = IsRecording(item) ? StreamKinds.RecordedTv : item is Video ? StreamKinds.Video : StreamKinds.Other;
                r.Title = item.Name;
                r.Subtitle = item.ProductionYear?.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return;
        }
    }

    /// <summary>The programme on a Live TV channel now, from the guide (cached for a minute).</summary>
    public string? Programme(Guid channelId)
    {
        var now = DateTime.UtcNow;
        if (_programmes.TryGetValue(channelId, out var c) && (now - c.At).TotalSeconds < 60)
        {
            return c.Programme;
        }

        string? name = null;
        try
        {
            var p = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.LiveTvProgram },
                ChannelIds = new[] { channelId },
                MaxStartDate = now,
                MinEndDate = now,
                Limit = 1
            }).FirstOrDefault();
            if (p != null)
            {
                name = p.Name;
                if (p is LiveTvProgram prog && !string.IsNullOrEmpty(prog.EpisodeTitle) && prog.EpisodeTitle != p.Name)
                {
                    name += " · " + prog.EpisodeTitle;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not read the guide for channel {Channel}", channelId);
        }

        _programmes[channelId] = (now, name);
        return name;
    }

    /// <summary>True when the item is a Live TV recording (it sits in one of the recording folders).</summary>
    public bool IsRecording(BaseItem item)
    {
        var path = item.Path;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if ((now - _recordingPaths.At).TotalMinutes > 5)
        {
            try
            {
                _recordingPaths = (now, _recordings.GetRecordingFolders()
                    .SelectMany(f => f.Locations ?? Array.Empty<string>())
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => p.TrimEnd('/', '\\') + Path.DirectorySeparatorChar)
                    .ToArray());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Could not read the Live TV recording folders");
                _recordingPaths = (now, Array.Empty<string>());
            }
        }

        return _recordingPaths.Paths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }
}
