using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Tasks;
using MelodyBrain.JellyfinPlugin.Api;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using MelodyBrain.JellyfinPlugin.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<Func<PluginConfiguration>>(_ =>
            () => Plugin.Instance?.Configuration ?? new PluginConfiguration());

        serviceCollection.AddSingleton<PlaybackEventClassifier>();
        serviceCollection.AddSingleton<IJellyfinBridge, JellyfinServerBridge>();
        serviceCollection.AddHttpClient(MelodyBrainClient.FastClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(4);
        });
        serviceCollection.AddHttpClient(MelodyBrainClient.SyncClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(120);
        });
        serviceCollection.AddSingleton<IMelodyBrainClient>(sp =>
            new MelodyBrainClient(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<Func<PluginConfiguration>>(),
                sp.GetRequiredService<ILogger<MelodyBrainClient>>()));

        serviceCollection.AddSingleton<LibrarySyncCoordinator>();
        serviceCollection.AddSingleton<PlaylistActionApplier>();
        serviceCollection.AddSingleton<ISessionControlBridge, JellyfinSessionControlBridge>();
        serviceCollection.AddSingleton<LiveQueueOrchestrator>();
        serviceCollection.AddSingleton<IInstantMixResolver, JellyfinInstantMixResolver>();
        serviceCollection.AddSingleton<IStartupFilter, InstantMixStartupFilter>();
        serviceCollection.AddSingleton<IScheduledTask, SyncLibraryScheduledTask>();
        serviceCollection.AddSingleton<IScheduledTask, ProcessPendingActionsScheduledTask>();
        serviceCollection.AddHostedService<MelodyBrainEventHostedService>();
    }
}
