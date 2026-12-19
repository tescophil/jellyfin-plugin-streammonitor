using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.StreamMonitor.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>History entries older than this many days are dropped (0 = keep forever).</summary>
    public int HistoryDays { get; set; } = 90;

    /// <summary>The most history entries kept; the oldest go first.</summary>
    public int HistoryMax { get; set; } = 5000;

    /// <summary>Plays shorter than this many seconds are not added to the history (skipping through, quick checks).</summary>
    public int MinSeconds { get; set; } = 10;

    /// <summary>How often the Streaming now table refreshes, in seconds.</summary>
    public int RefreshSeconds { get; set; } = 5;

    /// <summary>Add Live TV recordings the server made to the history.</summary>
    public bool RecordRecordings { get; set; } = true;
}
