using System.Collections.Concurrent;
using Jellyfin.Plugin.Shared.Cpu;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Follows playback (Jellyfin's start / progress / stop events) and Live TV recordings, keeps the streams that are
/// open now, and adds each one to the history when it ends.
/// </summary>
public sealed class PlaybackTracker : IHostedService, IDisposable
{
    private readonly ISessionManager _sessions;
    private readonly ILiveTvManager _liveTv;
    private readonly StreamDescriber _describer;
    private readonly HistoryStore _history;
    private readonly LostTranscodes _lost;
    private readonly ILogger<PlaybackTracker> _logger;
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(8);

    private readonly ConcurrentDictionary<string, Open> _open = new();
    private readonly ConcurrentDictionary<string, StreamRecord> _recordings = new();
    private Timer? _sweep;
    private int _sweeping;

    public PlaybackTracker(ISessionManager sessions, ILiveTvManager liveTv, StreamDescriber describer, HistoryStore history, LostTranscodes lost, ILogger<PlaybackTracker> logger)
    {
        _sessions = sessions;
        _liveTv = liveTv;
        _describer = describer;
        _history = history;
        _lost = lost;
        _logger = logger;
    }

    private sealed class Open
    {
        public required StreamRecord Record { get; init; }

        public DateTime LastSeen { get; set; } = DateTime.UtcNow;

        public DateTime? PausedAt { get; set; }

        /// <summary>How it was being sent when last logged.</summary>
        public string? How { get; set; }

        /// <summary>What it looks like now, and since when.</summary>
        public string? Seeing { get; set; }

        public DateTime SeeingSince { get; set; }

        /// <summary>Jellyfin reported that it started playing (not only that it is listed).</summary>
        public volatile bool Started;

        public object Lock { get; } = new();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Activity.Add(ActivityKind.Setup, $"Stream Monitor {Plugin.Instance?.Version} started");
        _sessions.PlaybackStart += OnStart;
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStopped += OnStopped;
        _sweep = new Timer(_ => _ = SweepAsync(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnStart;
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStopped -= OnStopped;
        _sweep?.Change(Timeout.Infinite, Timeout.Infinite);

        // Jellyfin is stopping: what is still open ends now.
        foreach (var key in _open.Keys.ToList())
        {
            Close(key, null, false);
        }

        _history.Save();
        return Task.CompletedTask;
    }

    /// <summary>When the stream with this key started (as far as the plugin saw), or null.</summary>
    public DateTime? StartOf(string key) => _open.TryGetValue(key, out var o) ? o.Record.Start : null;

    /// <summary>Jellyfin's id of the playback with this key, or null when its player doesn't say.</summary>
    public string? PlaySessionOf(string key) => _open.TryGetValue(key, out var o) ? o.Record.PlaySessionId : null;

    /// <summary>The streams Jellyfin reported as started and not (yet) as stopped.</summary>
    public IReadOnlyList<StreamRecord> Started()
    {
        var list = new List<StreamRecord>();
        foreach (var o in _open.Values.Where(o => o.Started))
        {
            lock (o.Lock)
            {
                list.Add(o.Record.Copy());
            }
        }

        return list;
    }

    /// <summary>The Live TV recordings in progress, as the last check saw them.</summary>
    public IReadOnlyList<StreamRecord> Recordings() => _recordings.Values.OrderBy(r => r.Start).Select(r => r.Copy()).ToList();

    private void OnStart(object? sender, PlaybackProgressEventArgs e) => Touch(e, true);

    private void OnProgress(object? sender, PlaybackProgressEventArgs e) => Touch(e, false);

    private void Touch(PlaybackProgressEventArgs e, bool started)
    {
        try
        {
            if (e.Session == null || e.Item == null)
            {
                return;
            }

            var key = StreamDescriber.Key(e.Session.Id, e.Item.Id);
            if (started)
            {
                // A new play of the same item in the same session ends the old one first.
                if (_open.ContainsKey(key))
                {
                    Close(key, null, false);
                }

                // Another item in this session (next episode, channel change) closes the earlier one.
                foreach (var other in _open.Keys.Where(k => k.StartsWith(e.Session.Id + "|", StringComparison.Ordinal) && k != key).ToList())
                {
                    Close(other, null, false);
                }
            }

            var open = _open.GetOrAdd(key, _ =>
            {
                var r = _describer.Describe(e.Session, e.Item) ?? new StreamRecord { Id = key, Title = e.Item.Name };
                r.Start = DateTime.UtcNow;
                return new Open { Record = r };
            });
            if (started)
            {
                open.Started = true;
                Activity.Add(ActivityKind.Stream, Who(open.Record) + " started playing", open.Record.Title);
            }

            lock (open.Lock)
            {
                open.LastSeen = DateTime.UtcNow;
                open.Record.PlaySessionId = string.IsNullOrEmpty(e.PlaySessionId) ? open.Record.PlaySessionId : e.PlaySessionId;
                _describer.Update(open.Record, e.Session, e.Item);
                if (e.PlaybackPositionTicks is long pos && open.Record.Kind != StreamKinds.LiveTv)
                {
                    open.Record.PositionTicks = pos;
                }

                Pause(open, e.IsPaused);
                NoteHow(open);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Stream Monitor could not follow a playback event");
        }
    }

    private static string Who(StreamRecord r) => string.IsNullOrEmpty(r.Device) ? r.User : $"{r.User} on {r.Device}";

    private static string Span(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{Math.Max(0, (int)t.TotalSeconds)}s";

    /// <summary>Logs how a stream is sent, and when that changes: a copy that turns into a re-encode costs a lot of CPU.</summary>
    private static void NoteHow(Open open)
    {
        var r = open.Record;
        var converted = r.Method == "Transcode";
        if (string.IsNullOrEmpty(r.Method) || (converted && r.VideoDirect == null))
        {
            return;
        }

        const string Encoding = "re-encoding the video";
        var how = !converted ? "direct play" : r.VideoDirect == true ? "repackaged, with the video copied" : Encoding;
        var now = DateTime.UtcNow;
        if (how != open.Seeing)
        {
            // What Jellyfin reports flickers for a moment when a stream starts or switches; wait until it settles.
            open.Seeing = how;
            open.SeeingSince = now;
        }

        if (how == open.How || now - open.SeeingSince < Settle)
        {
            return;
        }

        var worse = open.How != null && how == Encoding;
        var why = how == Encoding && !string.IsNullOrEmpty(r.Reasons) ? $" ({r.Reasons})" : string.Empty;
        Activity.Add(
            worse ? ActivityKind.Warning : ActivityKind.Stream,
            $"{Who(r)}: {(open.How == null ? string.Empty : "now ")}{how}{why}{(worse ? "; this uses much more CPU than before" : string.Empty)}",
            r.Title);
        open.How = how;
    }

    private static void Pause(Open open, bool paused, bool closing = false)
    {
        var now = DateTime.UtcNow;
        if (paused && open.PausedAt == null)
        {
            open.PausedAt = now;
            Activity.Add(ActivityKind.Stream, Who(open.Record) + " paused", open.Record.Title);
        }
        else if (!paused && open.PausedAt is { } at)
        {
            open.Record.PausedSeconds += (long)(now - at).TotalSeconds;
            open.PausedAt = null;
            if (!closing)
            {
                Activity.Add(ActivityKind.Stream, $"{Who(open.Record)} carried on after {Span(now - at)} paused", open.Record.Title);
            }
        }
    }

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            if (e.Session == null || e.Item == null)
            {
                return;
            }

            Close(StreamDescriber.Key(e.Session.Id, e.Item.Id), e.PlaybackPositionTicks, e.PlayedToCompletion);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Stream Monitor could not follow a playback stop");
        }
    }

    private void Close(string key, long? position, bool completed)
    {
        if (!_open.TryRemove(key, out var open))
        {
            return;
        }

        StreamRecord r;
        lock (open.Lock)
        {
            Pause(open, false, true);
            r = open.Record.Copy();
        }

        r.End = DateTime.UtcNow;
        r.Paused = false;
        Activity.Add(ActivityKind.Stream, $"{Who(r)} stopped after {Span(r.End.Value - r.Start)}", r.Title);
        if (position is long p && r.Kind != StreamKinds.LiveTv)
        {
            r.PositionTicks = p;
        }

        r.Completed = completed || (r.RuntimeTicks is long rt && rt > 0 && r.PositionTicks is long pos && pos >= rt * 0.9);
        r.Id = key + "|" + r.Start.Ticks;
        var seconds = (r.End.Value - r.Start).TotalSeconds;
        if (seconds >= Math.Max(0, Plugin.Instance!.Configuration.MinSeconds))
        {
            _history.Add(r);
        }
    }

    private async Task SweepAsync()
    {
        if (Interlocked.Exchange(ref _sweeping, 1) == 1)
        {
            return;
        }

        try
        {
            // Streams whose session stopped playing them without a stop event (client vanished, server restarted).
            var playing = _sessions.Sessions
                .Where(s => s.FullNowPlayingItem != null)
                .ToDictionary(s => StreamDescriber.Key(s.Id, s.FullNowPlayingItem.Id), s => s);
            var ffmpegs = playing.Count == 0 ? [] : CpuUse.Read().Ffmpegs;
            foreach (var (key, open) in _open.ToList())
            {
                if (playing.TryGetValue(key, out var s))
                {
                    lock (open.Lock)
                    {
                        open.LastSeen = DateTime.UtcNow;
                        _describer.Update(open.Record, s);
                        _lost.Correct(open.Record, s, ffmpegs);
                        Pause(open, s.PlayState?.IsPaused ?? false);
                        NoteHow(open);
                    }
                }
                else if ((DateTime.UtcNow - open.LastSeen).TotalSeconds > 45)
                {
                    Close(key, null, false);
                }
            }

            // Sessions playing something the plugin hasn't seen start (it was installed or restarted mid-play).
            foreach (var (key, s) in playing)
            {
                if (!_open.ContainsKey(key) && _describer.Describe(s) is { } r)
                {
                    r.Start = DateTime.UtcNow;
                    _open.TryAdd(key, new Open { Record = r });
                }
            }

            await SweepRecordingsAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Stream Monitor sweep failed");
        }
        finally
        {
            Interlocked.Exchange(ref _sweeping, 0);
        }
    }

    private async Task SweepRecordingsAsync()
    {
        var timers = await _liveTv.GetTimers(new TimerQuery(), CancellationToken.None).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var active = timers.Items.Where(t => t.Status == RecordingStatus.InProgress && !string.IsNullOrEmpty(t.Id)).ToList();
        foreach (var t in active)
        {
            var key = "rec|" + t.Id;
            if (!_recordings.ContainsKey(key))
            {
                Activity.Add(ActivityKind.Recording, $"Recording {(string.IsNullOrEmpty(t.Name) ? "a programme" : t.Name)}", t.ChannelName);
            }

            _recordings.AddOrUpdate(
                key,
                _ => new StreamRecord
                {
                    Id = key,
                    Kind = StreamKinds.Recording,
                    Title = string.IsNullOrEmpty(t.Name) ? "Recording" : t.Name,
                    Subtitle = t.ProgramInfo?.EpisodeTitle,
                    Channel = t.ChannelName,
                    User = "Jellyfin server",
                    Device = "Live TV recording",
                    TimerId = t.Id,
                    Start = t.StartDate <= now ? t.StartDate : now,
                    Ends = t.EndDate,
                    RuntimeTicks = (t.EndDate - t.StartDate).Ticks
                },
                (_, r) =>
                {
                    r.Ends = t.EndDate;
                    return r;
                });
        }

        foreach (var t in active)
        {
            if (_recordings.TryGetValue("rec|" + t.Id, out var r))
            {
                // The recordings themselves go by the timer's own id, not the one Jellyfin shows.
                _describer.UpdateRecording(r, t.ExternalId);
            }
        }

        var ids = active.Select(t => "rec|" + t.Id).ToHashSet();
        foreach (var key in _recordings.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            if (!_recordings.TryRemove(key, out var r))
            {
                continue;
            }

            Activity.Add(ActivityKind.Recording, $"Finished recording {r.Title} after {Span(now - r.Start)}", r.Channel);
            if (Plugin.Instance!.Configuration.RecordRecordings)
            {
                r.End = now;
                r.Completed = r.Ends is { } ends && now >= ends.AddMinutes(-2);
                r.Id = key + "|" + r.Start.Ticks;
                _history.Add(r);
            }
        }
    }

    public void Dispose() => _sweep?.Dispose();
}
