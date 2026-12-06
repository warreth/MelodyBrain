using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Tasks;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using MelodyBrain.JellyfinPlugin.Tasks;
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
        serviceCollection.AddHttpClient(nameof(MelodyBrainClient), client =>
        {
            client.Timeout = TimeSpan.FromSeconds(4);
        });
        serviceCollection.AddSingleton<IMelodyBrainClient>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var http = factory.CreateClient(nameof(MelodyBrainClient));
            return new MelodyBrainClient(
                http,
                sp.GetRequiredService<Func<PluginConfiguration>>(),
                sp.GetRequiredService<ILogger<MelodyBrainClient>>());
        });

        serviceCollection.AddSingleton<LibrarySyncCoordinator>();
        serviceCollection.AddSingleton<PlaylistActionApplier>();
        serviceCollection.AddSingleton<IScheduledTask, SyncLibraryScheduledTask>();
        serviceCollection.AddSingleton<IScheduledTask, ProcessPendingActionsScheduledTask>();
        serviceCollection.AddHostedService<MelodyBrainEventHostedService>();
    }
}
