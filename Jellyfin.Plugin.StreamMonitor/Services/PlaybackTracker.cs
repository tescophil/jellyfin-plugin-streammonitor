using System.Collections.Concurrent;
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
    private readonly ILogger<PlaybackTracker> _logger;
    private readonly ConcurrentDictionary<string, Open> _open = new();
    private readonly ConcurrentDictionary<string, StreamRecord> _recordings = new();
    private Timer? _sweep;
    private int _sweeping;

    public PlaybackTracker(ISessionManager sessions, ILiveTvManager liveTv, StreamDescriber describer, HistoryStore history, ILogger<PlaybackTracker> logger)
    {
        _sessions = sessions;
        _liveTv = liveTv;
        _describer = describer;
        _history = history;
        _logger = logger;
    }

    private sealed class Open
    {
        public required StreamRecord Record { get; init; }

        public DateTime LastSeen { get; set; } = DateTime.UtcNow;

        public DateTime? PausedAt { get; set; }

        public object Lock { get; } = new();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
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
            lock (open.Lock)
            {
                open.LastSeen = DateTime.UtcNow;
                _describer.Update(open.Record, e.Session);
                if (e.PlaybackPositionTicks is long pos && open.Record.Kind != StreamKinds.LiveTv)
                {
                    open.Record.PositionTicks = pos;
                }

                Pause(open, e.IsPaused);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Stream Monitor could not follow a playback event");
        }
    }

    private static void Pause(Open open, bool paused)
    {
        var now = DateTime.UtcNow;
        if (paused && open.PausedAt == null)
        {
            open.PausedAt = now;
        }
        else if (!paused && open.PausedAt is { } at)
        {
            open.Record.PausedSeconds += (long)(now - at).TotalSeconds;
            open.PausedAt = null;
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
            Pause(open, false);
            r = open.Record.Copy();
        }

        r.End = DateTime.UtcNow;
        r.Paused = false;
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
            foreach (var (key, open) in _open.ToList())
            {
                if (playing.TryGetValue(key, out var s))
                {
                    lock (open.Lock)
                    {
                        open.LastSeen = DateTime.UtcNow;
                        _describer.Update(open.Record, s);
                        Pause(open, s.PlayState?.IsPaused ?? false);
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

        var ids = active.Select(t => "rec|" + t.Id).ToHashSet();
        foreach (var key in _recordings.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            if (_recordings.TryRemove(key, out var r) && Plugin.Instance!.Configuration.RecordRecordings)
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
