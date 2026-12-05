using MelodyBrain.Api.Engine;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace MelodyBrain.Api.Infrastructure;

public static class StartupWarmup
{
    public static void Run(WebApplication app)
    {
        if (!app.Services.GetRequiredService<BrainStore>().HasModel)
        {
            return;
        }

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        var baseUrl = addresses?
            .FirstOrDefault(address => address.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return;
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        foreach (var path in new[]
                 {
                     "/health",
                     "/api/model",
                     "/api/tracks/resolve?artist=Daft%20Punk&title=One%20More%20Time",
                 })
        {
            try
            {
                client.GetAsync(baseUrl.TrimEnd('/') + path).GetAwaiter().GetResult().Dispose();
            }
            catch (HttpRequestException)
            {
                // Warmup is best-effort; startup must never fail because of it.
            }
            catch (TaskCanceledException)
            {
                // Same: a slow local request is not a startup error.
            }
        }
    }
}
