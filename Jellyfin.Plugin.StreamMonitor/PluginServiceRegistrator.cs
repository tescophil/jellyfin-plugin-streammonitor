using Jellyfin.Plugin.StreamMonitor.Services;
using Jellyfin.Plugin.StreamMonitor.Tv;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.StreamMonitor;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<HistoryStore>();
        serviceCollection.AddSingleton<SourcePictures>();
        serviceCollection.AddSingleton<StreamDescriber>();
        serviceCollection.AddSingleton<LostTranscodes>();
        serviceCollection.AddSingleton<MonitorViewers>();
        serviceCollection.AddSingleton<PlaybackTracker>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PlaybackTracker>());
        serviceCollection.AddSingleton<PlaybackStopper>();
        serviceCollection.AddHostedService<LiveBufferTrimmer>();
        serviceCollection.AddSingleton<RemotePlaces>();
        serviceCollection.AddSingleton<MonitorCpu>();
        serviceCollection.AddSingleton<NowService>();
        serviceCollection.AddSingleton<ChannelStreamer>();
        serviceCollection.AddSingleton<Cast.CastDiscovery>();
        serviceCollection.AddSingleton<Cast.CastService>();
        serviceCollection.AddSingleton<ChannelRegistrar>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<ChannelRegistrar>());
        serviceCollection.AddHostedService<WebScript>();
    }
}
