using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>The playback history, newest first, kept in history.json in the plugin's state folder.</summary>
public class HistoryStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly object _lock = new();
    private readonly ILogger<HistoryStore> _logger;
    private List<StreamRecord>? _items;
    private Timer? _saveTimer;

    public HistoryStore(ILogger<HistoryStore> logger)
    {
        _logger = logger;
    }

    private static string FilePath => Path.Combine(Plugin.Instance!.StateFolder, "history.json");

    private List<StreamRecord> Items()
    {
        if (_items != null)
        {
            return _items;
        }

        try
        {
            if (File.Exists(FilePath))
            {
                _items = JsonSerializer.Deserialize<List<StreamRecord>>(File.ReadAllText(FilePath), Json);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read the Stream Monitor history; starting a new one");
        }

        _items ??= new List<StreamRecord>();
        return _items;
    }

    public void Add(StreamRecord r)
    {
        lock (_lock)
        {
            var items = Items();
            items.RemoveAll(i => i.Id == r.Id);
            items.Insert(0, r);
            Prune(items);
            ScheduleSave();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Items().Clear();
            ScheduleSave();
        }
    }

    public int Delete(string id)
    {
        lock (_lock)
        {
            var n = Items().RemoveAll(i => i.Id == id);
            ScheduleSave();
            return n;
        }
    }

    /// <summary>A page of the history after filtering, plus the total number that matched.</summary>
    public (List<StreamRecord> Items, int Total, List<string> Users) Query(string? group, string? user, string? search, int page, int size)
    {
        lock (_lock)
        {
            IEnumerable<StreamRecord> q = Items();
            var users = Items().Select(i => i.User).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(u => u, StringComparer.OrdinalIgnoreCase).ToList();
            if (!string.IsNullOrEmpty(group))
            {
                q = q.Where(i => i.Group == group);
            }

            if (!string.IsNullOrEmpty(user))
            {
                q = q.Where(i => string.Equals(i.User, user, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                q = q.Where(i => new[] { i.Title, i.Subtitle, i.Channel, i.User, i.Device, i.Client }
                    .Any(f => f != null && f.Contains(s, StringComparison.OrdinalIgnoreCase)));
            }

            var list = q.ToList();
            size = Math.Clamp(size, 1, 500);
            page = Math.Max(0, page);
            return (list.Skip(page * size).Take(size).Select(i => i.Copy()).ToList(), list.Count, users);
        }
    }

    private static void Prune(List<StreamRecord> items)
    {
        var cfg = Plugin.Instance!.Configuration;
        if (cfg.HistoryDays > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-cfg.HistoryDays);
            items.RemoveAll(i => (i.End ?? i.Start) < cutoff);
        }

        var max = Math.Max(100, cfg.HistoryMax);
        if (items.Count > max)
        {
            items.RemoveRange(max, items.Count - max);
        }
    }

    private void ScheduleSave()
    {
        _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer.Change(2000, Timeout.Infinite);
    }

    /// <summary>Writes the history now (also called at shutdown).</summary>
    public void Save()
    {
        lock (_lock)
        {
            if (_items == null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Plugin.Instance!.StateFolder);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_items, Json));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save the Stream Monitor history");
            }
        }
    }
}
