using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.StreamMonitor;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<HistoryStore>();
        serviceCollection.AddSingleton<StreamDescriber>();
        serviceCollection.AddSingleton<PlaybackTracker>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PlaybackTracker>());
    }
}
