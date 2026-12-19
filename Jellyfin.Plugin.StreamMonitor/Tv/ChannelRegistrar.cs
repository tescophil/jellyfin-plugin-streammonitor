using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Tv;

/// <summary>
/// Keeps an M3U tuner and an XMLTV guide entry for the Stream Monitor channel in Jellyfin's Live TV settings while
/// the channel is turned on, and removes them when it is turned off. Runs at startup and when settings are saved.
/// </summary>
public class ChannelRegistrar : IHostedService
{
    public const string TunerName = "Stream Monitor (plugin)";
    public const string PlaylistPath = "/StreamMonitor/tv/playlist.m3u";
    public const string GuidePath = "/StreamMonitor/tv/guide.xml";
    private const string JellyfinGuideTaskKey = "RefreshGuide";

    private readonly IServerConfigurationManager _serverConfig;
    private readonly IServerApplicationHost _host;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<ChannelRegistrar> _logger;
    private readonly object _lock = new();

    public ChannelRegistrar(IServerConfigurationManager serverConfig, IServerApplicationHost host, ITaskManager taskManager, ILogger<ChannelRegistrar> logger)
    {
        _serverConfig = serverConfig;
        _host = host;
        _taskManager = taskManager;
        _logger = logger;
    }

    private static Configuration.PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Ensure();
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e) => Ensure();

    /// <summary>The address Jellyfin uses to reach the plugin: the override if set, otherwise the server's local address.</summary>
    public string BaseUrl()
    {
        var configured = Cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        return !string.IsNullOrEmpty(configured) ? configured : _host.GetApiUrlForLocalAccess(null, false).TrimEnd('/');
    }

    public bool KeyOk(string? key)
    {
        var expected = System.Text.Encoding.UTF8.GetBytes(Cfg.AccessKey ?? string.Empty);
        var actual = System.Text.Encoding.UTF8.GetBytes(key ?? string.Empty);
        return expected.Length > 0 && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public bool IsRegistered()
    {
        var options = _serverConfig.GetConfiguration<LiveTvOptions>("livetv");
        return (options.TunerHosts ?? Array.Empty<TunerHostInfo>())
            .Any(t => (t.Url ?? string.Empty).Contains(PlaylistPath, StringComparison.OrdinalIgnoreCase));
    }

    public void Ensure()
    {
        lock (_lock)
        {
            try
            {
                EnsureLocked();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Could not update the Stream Monitor channel in Jellyfin's Live TV settings");
            }
        }
    }

    private void EnsureLocked()
    {
        var cfg = Cfg;
        if (string.IsNullOrEmpty(cfg.AccessKey))
        {
            cfg.AccessKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            Plugin.Instance!.SaveConfiguration();
        }

        var key = Uri.EscapeDataString(cfg.AccessKey);
        var options = _serverConfig.GetConfiguration<LiveTvOptions>("livetv");
        var tuners = (options.TunerHosts ?? Array.Empty<TunerHostInfo>()).ToList();
        var listings = (options.ListingProviders ?? Array.Empty<ListingsProviderInfo>()).ToList();
        bool OurTuner(TunerHostInfo t) => t.Id == cfg.RegisteredTunerId || t.FriendlyName == TunerName
            || (t.Url ?? string.Empty).Contains(PlaylistPath, StringComparison.OrdinalIgnoreCase);
        bool OurListing(ListingsProviderInfo l) => l.Id == cfg.RegisteredListingId
            || (l.Path ?? string.Empty).Contains(GuidePath, StringComparison.OrdinalIgnoreCase);
        var changed = false;

        if (!cfg.ChannelEnabled)
        {
            changed |= tuners.RemoveAll(OurTuner) > 0;
            changed |= listings.RemoveAll(OurListing) > 0;
            if (changed)
            {
                _logger.LogInformation("Removed the Stream Monitor channel from Live TV");
            }
        }
        else
        {
            var playlistUrl = $"{BaseUrl()}{PlaylistPath}?key={key}";
            var ours = tuners.Where(OurTuner).ToList();
            var tuner = ours.FirstOrDefault(t => t.Id == cfg.RegisteredTunerId) ?? ours.FirstOrDefault();
            if (ours.Count > 1)
            {
                tuners.RemoveAll(t => OurTuner(t) && !ReferenceEquals(t, tuner));
                changed = true;
            }

            if (tuner == null)
            {
                tuner = new TunerHostInfo { Id = Guid.NewGuid().ToString("N"), Type = "m3u", FriendlyName = TunerName, Url = playlistUrl };
                tuners.Add(tuner);
                changed = true;
                _logger.LogInformation("Added the Stream Monitor channel to Live TV");
            }
            else if (!UrlOk(tuner.Url, PlaylistPath, key))
            {
                // Changing the URL changes the channel's id in Jellyfin; only done when the old one can't work.
                tuner.Url = playlistUrl;
                changed = true;
            }

            var baseOfTuner = BaseOf(tuner.Url, PlaylistPath) ?? BaseUrl();
            var guideUrl = $"{baseOfTuner}{GuidePath}?key={key}";
            var oursL = listings.Where(OurListing).ToList();
            var listing = oursL.FirstOrDefault(l => l.Id == cfg.RegisteredListingId) ?? oursL.FirstOrDefault();
            if (oursL.Count > 1)
            {
                listings.RemoveAll(l => OurListing(l) && !ReferenceEquals(l, listing));
                changed = true;
            }

            if (listing == null)
            {
                listing = new ListingsProviderInfo { Id = Guid.NewGuid().ToString("N"), Type = "xmltv", EnableAllTuners = true, Path = guideUrl };
                listings.Add(listing);
                changed = true;
            }
            else if (!string.Equals(listing.Path, guideUrl, StringComparison.Ordinal))
            {
                listing.Path = guideUrl;
                changed = true;
            }

            if (cfg.RegisteredTunerId != tuner.Id || cfg.RegisteredListingId != listing.Id)
            {
                cfg.RegisteredTunerId = tuner.Id;
                cfg.RegisteredListingId = listing.Id;
                Plugin.Instance!.SaveConfiguration();
            }
        }

        if (changed)
        {
            options.TunerHosts = tuners.ToArray();
            options.ListingProviders = listings.ToArray();
            _serverConfig.SaveConfiguration("livetv", options);
            RefreshGuide();
        }
    }

    /// <summary>Asks Jellyfin to re-read its tuners and guides, so the channel appears (or goes) straight away.</summary>
    private void RefreshGuide()
    {
        try
        {
            var worker = _taskManager.ScheduledTasks.FirstOrDefault(t =>
                string.Equals(t.ScheduledTask.Key, JellyfinGuideTaskKey, StringComparison.OrdinalIgnoreCase));
            if (worker != null && worker.State == TaskState.Idle)
            {
                _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not start Jellyfin's Refresh Guide task");
        }
    }

    private static bool UrlOk(string? url, string path, string key)
    {
        if (string.IsNullOrEmpty(url) || !url.Contains(path, StringComparison.OrdinalIgnoreCase)
            || !url.Contains("key=" + key, StringComparison.Ordinal))
        {
            return false;
        }

        var configured = Cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(configured) || url.StartsWith(configured + path, StringComparison.OrdinalIgnoreCase);
    }

    private static string? BaseOf(string? url, string path)
    {
        var i = (url ?? string.Empty).IndexOf(path, StringComparison.OrdinalIgnoreCase);
        return i > 0 ? url![..i] : null;
    }
}
