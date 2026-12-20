using System.Collections.Concurrent;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Players watching the monitor's MP4 stream (a Cast device it was cast to, or Home Assistant and the like), so the
/// monitor lists them under Streaming now and in the history like any other stream. Jellyfin doesn't see these: they
/// come straight to the plugin, not through a Jellyfin session.
/// </summary>
public class MonitorViewers
{
    /// <summary>A player that reconnects within this time carries on as the same stream (Cast devices reopen the URL).</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, Viewer> _open = new();
    private readonly HistoryStore _history;

    public MonitorViewers(HistoryStore history)
    {
        _history = history;
    }

    private sealed class Viewer
    {
        public required StreamRecord Record { get; init; }

        public int Connections { get; set; }

        public int Generation { get; set; }
    }

    /// <summary>A player connected. device/host: the Cast device, when the address is the one the monitor was cast to.</summary>
    public string Started(string address, string? castName, string? castHost, int? castPort, int height)
    {
        var key = "monitor|" + address;
        var v = _open.GetOrAdd(key, _ => new Viewer
        {
            Record = new StreamRecord
            {
                Id = key,
                Kind = StreamKinds.LiveTv,
                Title = "Stream Monitor",
                Channel = "Stream Monitor",
                Subtitle = "This monitor",
                User = castName != null ? "Cast" : "Direct link",
                Device = castName ?? address,
                Client = castName != null ? "Google Cast" : "MP4 stream",
                Address = address,
                Method = "DirectPlay",
                VideoCodec = "h264",
                AudioCodec = "aac",
                Height = height,
                CastHost = castHost,
                CastPort = castPort,
                Start = DateTime.UtcNow
            }
        });
        lock (v)
        {
            v.Connections++;
            v.Generation++;
        }

        return key;
    }

    /// <summary>A player's connection closed. The stream ends (and goes into the history) unless it reconnects soon.</summary>
    public void Stopped(string key)
    {
        if (!_open.TryGetValue(key, out var v))
        {
            return;
        }

        int generation;
        lock (v)
        {
            if (--v.Connections > 0)
            {
                return;
            }

            generation = v.Generation;
        }

        _ = Task.Delay(Grace).ContinueWith(
            _ =>
            {
                lock (v)
                {
                    if (v.Connections > 0 || v.Generation != generation || !_open.TryRemove(new KeyValuePair<string, Viewer>(key, v)))
                    {
                        return;
                    }
                }

                var r = v.Record.Copy();
                r.End = DateTime.UtcNow.Subtract(Grace);
                r.Id = key + "|" + r.Start.Ticks;
                if ((r.End.Value - r.Start).TotalSeconds >= Math.Max(0, Plugin.Instance!.Configuration.MinSeconds))
                {
                    _history.Add(r);
                }
            },
            TaskScheduler.Default);
    }

    /// <summary>The players watching now, for Streaming now.</summary>
    public IEnumerable<StreamRecord> Now() => _open.Values.Where(v => v.Connections > 0).Select(v => v.Record.Copy());
}
