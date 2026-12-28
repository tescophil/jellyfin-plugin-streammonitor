namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Keeps a stream's row for a few seconds after its device stops, marked as stopping. When someone changes channel,
/// their app first tells Jellyfin the old one stopped and only reports the new one once it plays, which takes as long
/// as the new channel takes to open; without this the monitor shows nothing in between.
/// </summary>
public class StoppingRows
{
    /// <summary>How long a row stays: a slow channel was seen to take over 7 seconds to start.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromSeconds(8);

    private readonly Dictionary<string, (StreamRecord Row, DateTime LastSeen)> _last = new();
    private readonly object _lock = new();

    /// <param name="live">The rows of what Jellyfin lists as playing now.</param>
    /// <param name="hasStarted">Whether Jellyfin has reported that the stream with this row id started playing.</param>
    /// <param name="now">The time now (UTC).</param>
    /// <returns>The rows to show: the live ones, and the ones that are stopping.</returns>
    public List<StreamRecord> Apply(IEnumerable<StreamRecord> live, Func<string, bool> hasStarted, DateTime now)
    {
        lock (_lock)
        {
            foreach (var old in _last.Where(p => now - p.Value.LastSeen >= Keep).Select(p => p.Key).ToList())
            {
                _last.Remove(old);
            }

            var rows = new List<StreamRecord>();
            foreach (var r in live)
            {
                if (string.IsNullOrEmpty(r.SessionId))
                {
                    rows.Add(r);
                    continue;
                }

                // A new item can be listed for a moment before it has really started. Keep the old row until it has.
                if (_last.TryGetValue(r.SessionId, out var last) && last.Row.Id != r.Id && !hasStarted(r.Id))
                {
                    continue;
                }

                _last[r.SessionId] = (r.Copy(), now);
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
