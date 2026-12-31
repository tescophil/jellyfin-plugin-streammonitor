using Jellyfin.Plugin.StreamMonitor.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.StreamMonitor;

/// <summary>A consolidated "streaming now" and playback history page in the Jellyfin dashboard.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Where the history is kept (/var/lib/jellyfin/data/streammonitor on a normal Linux install), outside the
    /// plugin's install folder, which Jellyfin replaces on every update.
    /// </summary>
    public string StateFolder => Path.Combine(ApplicationPaths.DataPath, "streammonitor");

    public override string Name => "Stream Monitor";

    public override Guid Id => Guid.Parse("124b57a5-d96b-4254-98c9-bddb8bf47e79");

    public override string Description =>
        "Everything streaming from Jellyfin on one dashboard page, one line per stream, with a playback history.";

    public override void OnUninstalling()
    {
        WebScript.Write(ApplicationPaths.WebPath, null, null);
        base.OnUninstalling();
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "StreamMonitor",
            DisplayName = "Stream Monitor",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "insights"
        };
    }
}
