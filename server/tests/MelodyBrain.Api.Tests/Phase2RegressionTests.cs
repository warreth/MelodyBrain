using System.Net;
using System.Net.Http.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Tests;

public sealed class Phase2RegressionTests : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client;

    public Phase2RegressionTests(ApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task ListenBrainzToken_IsMaskedAndPreservedAndClearable()
    {
        var current = await _client.GetFromJsonAsync<AppSettings>("/api/v1/settings");
        Assert.NotNull(current);

        // Save token with leading "Token " prefix; response must strip prefix and never return raw token
        current!.ListenBrainzUsername = "testuser";
        current.ListenBrainzToken = "Token secret-token-1234";
        current.ListenBrainzAutoSyncEnabled = true;
        current.ListenBrainzSyncIntervalHours = 12;

        var savedResp = await _client.PutAsJsonAsync("/api/v1/settings", current);
        savedResp.EnsureSuccessStatusCode();
        var savedJson = await savedResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret-token-1234", savedJson);
        Assert.Contains("\"hasListenBrainzToken\":true", savedJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("...1234", savedJson);

        // Subsequent PUT with null token must keep existing token
        current.ListenBrainzToken = null;
        var keptResp = await _client.PutAsJsonAsync("/api/v1/settings", current);
        keptResp.EnsureSuccessStatusCode();
        var keptJson = await keptResp.Content.ReadAsStringAsync();
        Assert.Contains("\"hasListenBrainzToken\":true", keptJson, StringComparison.OrdinalIgnoreCase);

        // Explicit ClearListenBrainzToken removes it
        current.ClearListenBrainzToken = true;
        var clearedResp = await _client.PutAsJsonAsync("/api/v1/settings", current);
        clearedResp.EnsureSuccessStatusCode();
        var clearedJson = await clearedResp.Content.ReadAsStringAsync();
        Assert.Contains("\"hasListenBrainzToken\":false", clearedJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ListenBrainzNormalizeToken_StripsPrefix()
    {
        Assert.Equal("abc-123", ListenBrainzHistoryImporter.NormalizeToken("Token abc-123"));
        Assert.Equal("abc-123", ListenBrainzHistoryImporter.NormalizeToken("  token   abc-123  "));
        Assert.Null(ListenBrainzHistoryImporter.NormalizeToken("   "));
    }

    [Fact]
    public async Task ServerBlockUnblockAndDelete_Enforces403OnInboundRoutes()
    {
        var serverId = $"jf-block-{Guid.NewGuid():N}";
        var reg = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Block Test JF",
            PluginVersion = "1.0.0",
        });
        reg.EnsureSuccessStatusCode();

        // Block server
        var block = await _client.PostAsync($"/api/v1/servers/{serverId}/block", null);
        block.EnsureSuccessStatusCode();

        // Inbound heartbeat and register and pending-actions must return 403
        var hb = await _client.PostAsJsonAsync("/api/v1/servers/heartbeat", new ServerHeartbeatRequest { ServerId = serverId });
        Assert.Equal(HttpStatusCode.Forbidden, hb.StatusCode);

        var reReg = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Block Test JF",
        });
        Assert.Equal(HttpStatusCode.Forbidden, reReg.StatusCode);

        var pending = await _client.GetAsync($"/api/v1/plugins/{serverId}/pending-actions");
        Assert.Equal(HttpStatusCode.Forbidden, pending.StatusCode);

        // Blocked server appears in GET /api/v1/servers with isBlocked = true
        var list = await _client.GetFromJsonAsync<List<RegisteredServerDto>>("/api/v1/servers");
        Assert.Contains(list!, s => s.ServerId == serverId && s.IsBlocked);

        // Unblock restores access
        var unblock = await _client.PostAsync($"/api/v1/servers/{serverId}/unblock", null);
        unblock.EnsureSuccessStatusCode();
        var hbOk = await _client.PostAsJsonAsync("/api/v1/servers/heartbeat", new ServerHeartbeatRequest { ServerId = serverId });
        Assert.Equal(HttpStatusCode.OK, hbOk.StatusCode);

        // Delete removes server
        var del = await _client.DeleteAsync($"/api/v1/servers/{serverId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
    }

    [Fact]
    public void ListeningEventClassifier_DoesNotMark65SecondsAsEarlySkip()
    {
        // 65s of a 321s track (~20%) must be mid_skip, NOT early_skip
        var kind = ListeningEventClassifier.Classify(65, 321, trackChanged: true, wasPaused: false, minimumSeconds: 5);
        Assert.Equal(ListeningEventTypes.MidSkip, kind);

        // 10s of a 240s track IS early_skip
        var early = ListeningEventClassifier.Classify(10, 240, trackChanged: true, wasPaused: false, minimumSeconds: 5);
        Assert.Equal(ListeningEventTypes.EarlySkip, early);
    }

    [Fact]
    public async Task ActivityEndpoints_RecordAndFilterClientEvents()
    {
        var post = await _client.PostAsJsonAsync("/api/v1/activity/client-event", new
        {
            category = "queue",
            source = "smart_shuffle_live",
            clientName = "Finamp",
            action = "smart_shuffle_live_skipped",
            status = "skipped",
            summary = "Smart Shuffle skipped: client does not support remote queue control.",
            decision = "Skipped",
            reason = "Finamp manages playback locally.",
        });
        post.EnsureSuccessStatusCode();

        var filtered = await _client.GetFromJsonAsync<List<ActivityEventRecord>>("/api/v1/activity?category=queue&q=Finamp");
        Assert.NotNull(filtered);
        Assert.Contains(filtered!, e => e.ClientName == "Finamp" && e.Status == "skipped");
    }
}
