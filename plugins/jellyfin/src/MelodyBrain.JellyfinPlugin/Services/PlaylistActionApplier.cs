using System.Text.Json;
using MelodyBrain.JellyfinPlugin.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

/// <summary>
/// Executes queued playlist actions (create copy, replace tracks, delete copy for undo) cleanly via IJellyfinBridge.
/// </summary>
public sealed class PlaylistActionApplier
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IJellyfinBridge _bridge;
    private readonly IMelodyBrainClient _client;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<PlaylistActionApplier> _logger;

    public PlaylistActionApplier(
        IJellyfinBridge bridge,
        IMelodyBrainClient client,
        Func<PluginConfiguration> getConfig,
        ILogger<PlaylistActionApplier> logger)
    {
        _bridge = bridge;
        _client = client;
        _getConfig = getConfig;
        _logger = logger;
    }

    public async Task<int> ProcessPendingActionsAsync(CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        var serverId = cfg.NormalizedServerId();
        var actions = await _client.GetPendingActionsAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (actions.Count == 0)
        {
            return 0;
        }

        var applied = 0;
        var defaultUser = _bridge.GetUsers().FirstOrDefault()?.Id ?? Guid.Empty;

        foreach (var act in actions)
        {
            HubPendingActionPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<HubPendingActionPayload>(act.Payload.GetRawText(), JsonOptions);
            }
            catch (JsonException ex)
            {
                await _client.CompleteActionAsync(serverId, act.Id, new HubActionCompleteRequest
                {
                    Ok = false,
                    Error = $"Invalid action payload: {ex.Message}",
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (payload is null)
            {
                await _client.CompleteActionAsync(serverId, act.Id, new HubActionCompleteRequest
                {
                    Ok = false,
                    Error = "Empty action payload.",
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                var targetPlaylistId = await ApplyOneAsync(act.ActionType, payload, defaultUser, cancellationToken)
                    .ConfigureAwait(false);
                await _client.CompleteActionAsync(serverId, act.Id, new HubActionCompleteRequest
                {
                    Ok = true,
                    TargetPlaylistId = targetPlaylistId,
                }, cancellationToken).ConfigureAwait(false);
                applied++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply MelodyBrain pending action {ActionId} ({ActionType})", act.Id, act.ActionType);
                await _client.CompleteActionAsync(serverId, act.Id, new HubActionCompleteRequest
                {
                    Ok = false,
                    Error = ex.Message,
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        return applied;
    }

    public async Task<int> RefreshScheduledMixesAsync(CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        if (!cfg.AutoSyncScheduledMixes)
        {
            return 0;
        }
        var serverId = cfg.NormalizedServerId();
        var defaultUser = _bridge.GetUsers().FirstOrDefault();
        if (defaultUser is null)
        {
            return 0;
        }
        var existingPlaylists = _bridge.GetAllPlaylists();
        var updated = 0;

        var dw = await _client.RecommendMixAsync(new HubMixRequest
        {
            ServerId = serverId,
            UserId = defaultUser.Id.ToString("N"),
            Type = "discover_weekly",
            Limit = 25,
        }, cancellationToken).ConfigureAwait(false);
        if (dw is not null)
        {
            updated += await UpsertMixPlaylistAsync(
                "MelodyBrain - Discover Weekly",
                dw.Items,
                defaultUser.Id,
                existingPlaylists,
                cancellationToken).ConfigureAwait(false);
        }

        var dm = await _client.RecommendMixAsync(new HubMixRequest
        {
            ServerId = serverId,
            UserId = defaultUser.Id.ToString("N"),
            Type = "daily_mix",
            MixCount = 3,
            TracksPerMix = 15,
        }, cancellationToken).ConfigureAwait(false);
        if (dm is not null)
        {
            foreach (var mix in dm.Mixes)
            {
                var name = string.IsNullOrWhiteSpace(mix.Name)
                    ? $"MelodyBrain - Daily Mix {mix.Cluster + 1}"
                    : $"MelodyBrain - {mix.Name}";
                updated += await UpsertMixPlaylistAsync(
                    name,
                    mix.Items,
                    defaultUser.Id,
                    existingPlaylists,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return updated;
    }

    private async Task<int> UpsertMixPlaylistAsync(
        string playlistName,
        IReadOnlyList<HubRecommendItem> items,
        Guid userId,
        IReadOnlyList<JellyfinPlaylistSummary> existingPlaylists,
        CancellationToken cancellationToken)
    {
        var trackIds = items
            .Where(i => i.InLibrary && Guid.TryParse(i.ServerItemId, out _))
            .Select(i => Guid.Parse(i.ServerItemId!))
            .Distinct()
            .ToList();
        if (trackIds.Count == 0)
        {
            return 0;
        }

        var match = existingPlaylists.FirstOrDefault(p =>
            string.Equals(p.Name, playlistName, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            await _bridge.ReplacePlaylistTracksAsync(match.Id, trackIds, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        await _bridge.CreatePlaylistAsync(playlistName, userId, trackIds, cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private async Task<string?> ApplyOneAsync(
        string actionType,
        HubPendingActionPayload payload,
        Guid fallbackUserId,
        CancellationToken cancellationToken)
    {
        var trackGuids = payload.TrackIds
            .Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToList();

        switch (actionType)
        {
            case "create_playlist":
            {
                var ownerId = fallbackUserId;
                if (Guid.TryParse(payload.SourcePlaylistId, out var srcId))
                {
                    var src = _bridge.GetPlaylist(srcId);
                    if (src is not null && src.OwnerUserId != Guid.Empty)
                    {
                        ownerId = src.OwnerUserId;
                    }
                }
                var name = string.IsNullOrWhiteSpace(payload.Name) ? "MelodyBrain Mix" : payload.Name.Trim();
                return await _bridge.CreatePlaylistAsync(name, ownerId, trackGuids, cancellationToken)
                    .ConfigureAwait(false);
            }
            case "replace_playlist_tracks":
            {
                if (!Guid.TryParse(payload.PlaylistId, out var plId))
                {
                    throw new InvalidOperationException("Target playlistId is missing or invalid.");
                }
                await _bridge.ReplacePlaylistTracksAsync(plId, trackGuids, cancellationToken).ConfigureAwait(false);
                return plId.ToString("N");
            }
            case "upsert_playlist":
            {
                var name = string.IsNullOrWhiteSpace(payload.Name) ? "MelodyBrain Mix" : payload.Name.Trim();
                var allPlaylists = _bridge.GetAllPlaylists();
                JellyfinPlaylistSummary? match = null;
                if (Guid.TryParse(payload.PlaylistId, out var targetGuid))
                {
                    match = allPlaylists.FirstOrDefault(p => p.Id == targetGuid);
                }
                match ??= allPlaylists.FirstOrDefault(p =>
                    string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

                if (match is not null)
                {
                    await _bridge.ReplacePlaylistTracksAsync(match.Id, trackGuids, cancellationToken)
                        .ConfigureAwait(false);
                    return match.Id.ToString("N");
                }

                if (trackGuids.Count == 0)
                {
                    return null;
                }

                return await _bridge.CreatePlaylistAsync(name, fallbackUserId, trackGuids, cancellationToken)
                    .ConfigureAwait(false);
            }
            case "delete_playlist":
            {
                if (Guid.TryParse(payload.PlaylistId, out var delId))
                {
                    _bridge.DeletePlaylistOnly(delId);
                    return delId.ToString("N");
                }
                return null;
            }
            case "refresh_library":
            {
                await _bridge.TriggerLibraryRefreshAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
            default:
                throw new InvalidOperationException($"Unsupported actionType '{actionType}'.");
        }
    }
}
