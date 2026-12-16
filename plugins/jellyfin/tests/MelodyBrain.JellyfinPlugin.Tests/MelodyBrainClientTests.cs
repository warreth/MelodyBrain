using System.Net;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.JellyfinPlugin.Tests;

public sealed class MelodyBrainClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
        {
            _fn = fn;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request, cancellationToken);
    }

    [Fact]
    public async Task OfflineErrorsAndTimeoutsFailOpenWithoutThrowing()
    {
        var client = new MelodyBrainClient(
            new HttpClient(new StubHandler((_, _) => throw new HttpRequestException("Connection refused")))
            {
                Timeout = TimeSpan.FromSeconds(1),
            },
            () => new PluginConfiguration(),
            NullLogger<MelodyBrainClient>.Instance);

        var health = await client.CheckHealthAsync(null, CancellationToken.None);
        Assert.Null(health);

        var sent = await client.SendEventAsync(new HubEventInput { EventType = "completed", Artist = "A", Title = "B" }, CancellationToken.None);
        Assert.False(sent);

        var similar = await client.RecommendSimilarAsync(new HubSimilarRequest { LibraryOnly = true }, CancellationToken.None);
        Assert.Null(similar);

        var actions = await client.GetPendingActionsAsync("jellyfin", CancellationToken.None);
        Assert.Empty(actions);
    }

    [Fact]
    public async Task NotFoundOnOptionalEndpointsFailsOpenWithoutThrowing()
    {
        // Older MelodyBrain servers answer 404 for newer optional routes.
        // The plugin must treat that as "no data", never as a fatal error.
        var client = new MelodyBrainClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"error\":\"not found\"}"),
                })))
            {
                Timeout = TimeSpan.FromSeconds(1),
            },
            () => new PluginConfiguration { MelodyBrainUrl = "http://melodybrain:8080" },
            NullLogger<MelodyBrainClient>.Instance);

        Assert.Null(await client.GetPluginConfigAsync("jellyfin", CancellationToken.None));
        Assert.Null(await client.CheckHealthAsync(null, CancellationToken.None));
        Assert.False(await client.RegisterServerAsync(
            new HubServerRegisterRequest { ServerId = "jellyfin" }, CancellationToken.None));
    }

    [Fact]
    public async Task UnknownJsonFieldsFromNewerServersAreIgnored()
    {
        // Newer servers may add fields the plugin does not know yet.
        // Deserialization must keep the known fields and ignore the rest.
        const string body = """
            {
              "serverId": "jellyfin",
              "smartQueueEnabled": true,
              "smartQueueBatchSize": 7,
              "brandNewServerField": { "nested": [1, 2, 3] },
              "anotherFutureField": "ignored"
            }
            """;
        var client = new MelodyBrainClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body),
                })))
            {
                Timeout = TimeSpan.FromSeconds(1),
            },
            () => new PluginConfiguration { MelodyBrainUrl = "http://melodybrain:8080" },
            NullLogger<MelodyBrainClient>.Instance);

        var config = await client.GetPluginConfigAsync("jellyfin", CancellationToken.None);
        Assert.NotNull(config);
        Assert.Equal("jellyfin", config!.ServerId);
        Assert.True(config.SmartQueueEnabled);
        Assert.Equal(7, config.SmartQueueBatchSize);
    }

    [Fact]
    public async Task TimeoutCancelsWithinBoundedDelayAndFailsOpen()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var client = new MelodyBrainClient(
            new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(150) },
            () => new PluginConfiguration { MelodyBrainUrl = "http://melodybrain:8080" },
            NullLogger<MelodyBrainClient>.Instance);

        var health = await client.CheckHealthAsync(null, CancellationToken.None);
        Assert.Null(health);
    }
}
