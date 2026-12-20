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

    /// <summary>Show the monitor as a channel in Jellyfin's Live TV, for TV apps that have no dashboard.</summary>
    public bool ChannelEnabled { get; set; } = true;

    /// <summary>The channel number in the guide.</summary>
    public string ChannelNumber { get; set; } = "999";

    /// <summary>Picture height of the channel: 720 or 1080.</summary>
    public int ChannelHeight { get; set; } = 720;

    /// <summary>Optional address Jellyfin uses to reach the plugin (blank = the server's own local address).</summary>
    public string ServerBaseUrl { get; set; } = string.Empty;

    /// <summary>Secret in the tuner and guide URLs, which Jellyfin fetches without signing in. Made on first start.</summary>
    public string AccessKey { get; set; } = string.Empty;

    /// <summary>The picture height Jellyfin last saw the channel at (to clear its cached stream details on a change).</summary>
    public int AppliedChannelHeight { get; set; }

    /// <summary>Cast devices to list besides the ones found on the network: one per line, "address" or "Name = address".</summary>
    public string CastDevices { get; set; } = string.Empty;

    /// <summary>The server address Cast devices use to play from (blank = the address the dashboard is open on).</summary>
    public string CastServerAddress { get; set; } = string.Empty;

    public string RegisteredTunerId { get; set; } = string.Empty;

    public string RegisteredListingId { get; set; } = string.Empty;
}
