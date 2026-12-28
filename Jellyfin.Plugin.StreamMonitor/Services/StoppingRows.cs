namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Turns what Jellyfin lists as playing into the rows to show. Two things go wrong when someone changes channel:
/// <list type="bullet">
/// <item>Their app first says the old channel stopped and only reports the new one once it plays, so nothing is listed in
/// between. The old row is kept for a few seconds, marked as stopping.</item>
/// <item>While a stream is being converted, Jellyfin ends the conversion before it handles "stopped", which can take
/// longer than starting the new channel. The late "stopped" then clears whatever the device plays, so the new channel
/// is unlisted until the app's next progress report, up to 10 seconds later. What was reported as started and not as
/// stopped is still playing, so it stays.</item>
/// </list>
/// </summary>
public class StoppingRows
{
    /// <summary>How long a stopping row stays: a slow channel was seen to take over 7 seconds to start.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromSeconds(8);

    private readonly Dictionary<string, (StreamRecord Row, DateTime LastSeen)> _last = new();
    private readonly object _lock = new();

    /// <param name="listed">The rows of what Jellyfin lists as playing now.</param>
    /// <param name="started">What was reported as started and not yet as stopped, on devices that are still connected.</param>
    /// <param name="now">The time now (UTC).</param>
    /// <returns>The rows to show: what is playing, and what is stopping.</returns>
    public List<StreamRecord> Apply(IEnumerable<StreamRecord> listed, IReadOnlyCollection<StreamRecord> started, DateTime now)
    {
        lock (_lock)
        {
            foreach (var old in _last.Where(p => now - p.Value.LastSeen >= Keep).Select(p => p.Key).ToList())
            {
                _last.Remove(old);
            }

            var startedIds = started.Select(r => r.Id).ToHashSet();
            var rows = new List<StreamRecord>();
            var live = new Dictionary<string, StreamRecord>();
            foreach (var r in listed)
            {
                if (string.IsNullOrEmpty(r.SessionId))
                {
                    rows.Add(r);
                }
                else
                {
                    live[r.SessionId] = r;
                }
            }

            foreach (var r in started)
            {
                if (!string.IsNullOrEmpty(r.SessionId) && (!live.TryGetValue(r.SessionId, out var l) || !startedIds.Contains(l.Id)))
                {
                    live[r.SessionId] = r;
                }
            }

            foreach (var (session, r) in live)
            {
                // A new item can be listed for a moment before it has really started. Keep the old row until it has.
                if (_last.TryGetValue(session, out var last) && last.Row.Id != r.Id && !startedIds.Contains(r.Id))
                {
                    continue;
                }

                _last[session] = (r.Copy(), now);
                rows.Add(r);
            }

            var shown = rows.Where(r => !string.IsNullOrEmpty(r.SessionId)).Select(r => r.SessionId!).ToHashSet();
            foreach (var (session, last) in _last)
            {
                if (shown.Contains(session))
                {
                    continue;
                }

                var r = last.Row.Copy();
                r.Stopping = true;
                r.Paused = false;
                r.Stale = false;
                rows.Add(r);
            }

            return rows;
        }
    }
}
