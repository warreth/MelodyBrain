using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/v1")]
[Produces("application/json")]
public sealed class HubController : ControllerBase
{
    private readonly BrainStore _store;
    private readonly AppConfigStore _config;
    private readonly HubService _hub;
    private readonly NowPlayingStore _nowPlaying;

    public HubController(
        BrainStore store,
        AppConfigStore config,
        HubService hub,
        NowPlayingStore nowPlaying)
    {
        _store = store;
        _config = config;
        _hub = hub;
        _nowPlaying = nowPlaying;
    }

    [HttpGet("health")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Health() =>
        Ok(new
        {
            status = "ok",
            modelReady = _store.HasModel,
            model = _store.CurrentInfo,
        });

    [HttpGet("status")]
    [ProducesResponseType(typeof(HubStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<HubStatusResponse>> Status(CancellationToken cancellationToken) =>
        Ok(await _hub.GetStatusAsync(cancellationToken));

    [HttpGet("servers")]
    [ProducesResponseType(typeof(IReadOnlyList<RegisteredServerDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<RegisteredServerDto>> ListServers() =>
        Ok(_config.ListRegisteredServers());

    [HttpPost("servers/{serverId}/block")]
    [ProducesResponseType(typeof(RegisteredServerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<RegisteredServerDto> BlockServer(string serverId)
    {
        var updated = _config.SetServerBlocked(serverId, true);
        return updated is null ? NotFound(new { message = "Server not found." }) : Ok(updated);
    }

    [HttpPost("servers/{serverId}/unblock")]
    [ProducesResponseType(typeof(RegisteredServerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<RegisteredServerDto> UnblockServer(string serverId)
    {
        var updated = _config.SetServerBlocked(serverId, false);
        return updated is null ? NotFound(new { message = "Server not found." }) : Ok(updated);
    }

    [HttpDelete("servers/{serverId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteServer(string serverId) =>
        _config.DeleteServer(serverId) ? NoContent() : NotFound(new { message = "Server not found." });

    private ActionResult? RejectIfBlocked(string? serverId)
    {
        if (_config.IsServerBlocked(serverId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = $"Server '{serverId}' is blocked in MelodyBrain.",
            });
        }
        return null;
    }

    [HttpPost("servers/register")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<object> RegisterServer([FromBody] ServerRegisterRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        var serverType = (request.ServerType ?? string.Empty).Trim().ToLowerInvariant();
        if (serverType is not ("jellyfin" or "navidrome"))
        {
            return BadRequest(new { message = "serverType must be 'jellyfin' or 'navidrome'." });
        }
        if (string.IsNullOrWhiteSpace(request.ServerName))
        {
            request.ServerName = serverType == "jellyfin" ? "Jellyfin" : "Navidrome";
        }
        request.ServerId = request.ServerId.Trim();
        request.ServerType = serverType;
        var saved = _config.UpsertServer(request);
        return Ok(new { ok = true, server = saved });
    }

    [HttpPost("servers/heartbeat")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<object> HeartbeatServer([FromBody] ServerHeartbeatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        var serverId = request.ServerId.Trim();
        if (RejectIfBlocked(serverId) is { } blocked) return blocked;
        var existing = _config.GetRegisteredServer(serverId);
        if (existing is null)
        {
            var serverType = (request.ServerType ?? "jellyfin").Trim().ToLowerInvariant();
            if (serverType is not ("jellyfin" or "navidrome"))
            {
                serverType = "jellyfin";
            }
            var created = _config.UpsertServer(new ServerRegisterRequest
            {
                ServerId = serverId,
                ServerType = serverType,
                ServerName = string.IsNullOrWhiteSpace(request.ServerName)
                    ? (serverType == "jellyfin" ? "Jellyfin" : "Navidrome")
                    : request.ServerName.Trim(),
                PluginVersion = request.PluginVersion,
            });
            return Ok(new { ok = true, server = created });
        }

        _config.TouchServerLastSeen(serverId);
        return Ok(new { ok = true, server = _config.GetRegisteredServer(serverId) });
    }

    [HttpGet("activity/downloads")]
    [ProducesResponseType(typeof(HubDownloadActivityResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<HubDownloadActivityResponse>> GetDownloadActivity(CancellationToken cancellationToken) =>
        Ok(await _hub.GetDownloadActivityAsync(cancellationToken));

    [HttpPost("library/sync")]
    [ProducesResponseType(typeof(HubLibrarySyncResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<HubLibrarySyncResponse> SyncLibrary([FromBody] HubLibrarySyncRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        return Ok(_hub.SyncLibrary(request));
    }

    [HttpPost("library/items")]
    [ProducesResponseType(typeof(HubLibrarySyncResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<HubLibrarySyncResponse> UpsertLibraryItems([FromBody] HubLibrarySyncRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        request.ReplaceAll = false;
        return Ok(_hub.SyncLibrary(request));
    }

    [HttpDelete("library/items")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<object> DeleteLibraryItems(
        [FromQuery] string? serverId,
        [FromQuery] string? serverItemId,
        [FromBody] HubLibraryDeleteRequest? body = null)
    {
        var resolvedServer = (body?.ServerId ?? serverId)?.Trim();
        if (string.IsNullOrWhiteSpace(resolvedServer))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(resolvedServer) is { } blocked) return blocked;
        var ids = body?.ServerItemIds?.Count > 0
            ? body.ServerItemIds
            : (string.IsNullOrWhiteSpace(serverItemId) ? new List<string>() : new List<string> { serverItemId });
        var removed = _hub.DeleteLibraryItems(resolvedServer, ids);
        return Ok(new { ok = true, serverId = resolvedServer, removed });
    }

    [HttpPost("playlists/sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<object> SyncPlaylists([FromBody] HubPlaylistsSyncRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        var count = _hub.SyncPlaylists(request);
        return Ok(new { ok = true, serverId = request.ServerId.Trim(), synced = count });
    }

    [HttpGet("playlists")]
    [ProducesResponseType(typeof(IReadOnlyList<PlaylistSummaryDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PlaylistSummaryDto>> ListPlaylists([FromQuery] string? serverId = null) =>
        Ok(_config.ListServerPlaylists(serverId));

    [HttpGet("playlists/{playlistId}")]
    [ProducesResponseType(typeof(PlaylistDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<PlaylistDetailDto> GetPlaylist(string playlistId, [FromQuery] string? serverId = null)
    {
        var detail = _config.GetServerPlaylist(playlistId, serverId);
        if (detail is null)
        {
            return NotFound(new { message = "Playlist not found." });
        }
        var server = _config.GetRegisteredServer(detail.ServerId);
        var tracks = detail.Tracks.Select(t => new PlaylistTrackDto(
            t.ServerItemId,
            t.TrackId,
            t.Title,
            t.Artist,
            string.Empty,
            t.Isrc,
            t.RecordingMbid,
            true)).ToList();
        return Ok(new PlaylistDetailDto(
            detail.PlaylistId,
            detail.Name,
            server?.ServerType ?? "plugin",
            tracks,
            detail.ServerId));
    }

    [HttpPost("events")]
    [ProducesResponseType(typeof(HubEventsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<HubEventsResponse> RecordEvents([FromBody] HubEventInput request)
    {
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        try
        {
            return Ok(_hub.RecordEvents(request));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpPost("events/now-playing")]
    [ProducesResponseType(typeof(NowPlayingUpdateResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<NowPlayingUpdateResult> UpdateNowPlaying([FromBody] NowPlayingInput request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        long? trackId = null;
        if (!string.IsNullOrWhiteSpace(request.ItemId))
        {
            trackId = _config.FindTrackIdByServerItemId(request.ServerId.Trim(), request.ItemId.Trim());
        }
        var result = _nowPlaying.Update(request, trackId);
        return Ok(result);
    }

    [HttpPost("events/now-playing/artwork")]
    [RequestSizeLimit(1_048_576)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<object> UploadNowPlayingArtwork([FromBody] NowPlayingArtworkInput request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        if (!_nowPlaying.TryStoreArtwork(request, out var error))
        {
            return BadRequest(new { message = error ?? "Invalid artwork payload." });
        }
        return Ok(new { ok = true });
    }

    [HttpGet("now-playing")]
    [ProducesResponseType(typeof(NowPlayingResponse), StatusCodes.Status200OK)]
    public ActionResult<NowPlayingResponse> GetNowPlaying() =>
        Ok(_nowPlaying.GetCurrent(touchUiViewer: true));

    [HttpGet("now-playing/artwork/{serverId}/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetNowPlayingArtwork(string serverId, string itemId)
    {
        var art = _nowPlaying.GetArtwork(serverId, itemId);
        if (art is null)
        {
            return NotFound();
        }
        Response.Headers.CacheControl = "private, max-age=300";
        Response.Headers.ETag = $"\"{art.Etag}\"";
        return File(art.Bytes, art.ContentType);
    }

    [HttpPost("favorites/sync")]
    [ProducesResponseType(typeof(HubLibrarySyncResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<HubLibrarySyncResponse> SyncFavorites([FromBody] HubFavoritesSyncRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerId))
        {
            return BadRequest(new { message = "serverId is required." });
        }
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        return Ok(_hub.SyncFavorites(request));
    }

    [HttpPost("recommend/similar")]
    [ProducesResponseType(typeof(HubSimilarResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<HubSimilarResponse> RecommendSimilar([FromBody] HubSimilarRequest request)
    {
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        return Ok(_hub.RecommendSimilar(request));
    }

    [HttpPost("recommend/path")]
    [ProducesResponseType(typeof(HubPathResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<HubPathResponse> RecommendPath([FromBody] HubPathRequest request)
    {
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        return Ok(_hub.RecommendPath(request));
    }

    [HttpPost("recommend/mix")]
    [ProducesResponseType(typeof(HubMixResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<HubMixResponse> RecommendMix([FromBody] HubMixRequest request)
    {
        if (RejectIfBlocked(request.ServerId) is { } blocked) return blocked;
        return Ok(_hub.RecommendMix(request));
    }

    [HttpGet("playlists/{playlistId}/bpm")]
    [ProducesResponseType(typeof(HubPlaylistBpmResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HubPlaylistBpmResponse>> DetectPlaylistBpm(
        string playlistId,
        [FromQuery] string? serverId = null,
        CancellationToken cancellationToken = default) =>
        Ok(await _hub.DetectPlaylistBpmAsync(playlistId, serverId, cancellationToken));

    [HttpPost("playlists/extend")]
    [ProducesResponseType(typeof(HubPlaylistActionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<HubPlaylistActionResponse>> ExtendPlaylist(
        [FromBody] HubPlaylistActionRequest request,
        CancellationToken cancellationToken = default) =>
        Ok(await _hub.RunPlaylistActionAsync("extend", request, cancellationToken));

    [HttpPost("playlists/running")]
    [ProducesResponseType(typeof(HubPlaylistActionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<HubPlaylistActionResponse>> RunningPlaylist(
        [FromBody] HubPlaylistActionRequest request,
        CancellationToken cancellationToken = default) =>
        Ok(await _hub.RunPlaylistActionAsync("running", request, cancellationToken));

    [HttpPost("playlists/smart-shuffle")]
    [ProducesResponseType(typeof(HubPlaylistActionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<HubPlaylistActionResponse>> SmartShufflePlaylist(
        [FromBody] HubPlaylistActionRequest request,
        CancellationToken cancellationToken = default) =>
        Ok(await _hub.RunPlaylistActionAsync("smart_shuffle", request, cancellationToken));

    [HttpGet("playlists/actions")]
    [ProducesResponseType(typeof(IReadOnlyList<PlaylistSnapshotSummaryDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PlaylistSnapshotSummaryDto>> ListPlaylistActions([FromQuery] int limit = 25)
    {
        var items = _config.ListPlaylistSnapshots(limit).Select(s =>
        {
            int prevCount = 0;
            int newCount = 0;
            try
            {
                prevCount = JsonDocument.Parse(s.PreviousTracksJson).RootElement.GetArrayLength();
                newCount = JsonDocument.Parse(s.NewTracksJson).RootElement.GetArrayLength();
            }
            catch (JsonException)
            {
                // Ignore malformed historical count if any.
            }
            return new PlaylistSnapshotSummaryDto
            {
                SnapshotId = s.SnapshotId,
                ServerId = s.ServerId,
                ActionType = s.ActionType,
                Mode = s.Mode,
                SourcePlaylistId = s.SourcePlaylistId,
                SourcePlaylistName = s.SourcePlaylistName,
                TargetPlaylistId = s.TargetPlaylistId,
                TargetPlaylistName = s.TargetPlaylistName,
                PreviousCount = prevCount,
                NewCount = newCount,
                Undone = s.Undone,
                CreatedAt = s.CreatedAt,
                UndoneAt = s.UndoneAt,
            };
        }).ToList();
        return Ok(items);
    }

    [HttpPost("playlists/actions/{snapshotId}/undo")]
    [ProducesResponseType(typeof(HubUndoResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<HubUndoResponse> UndoPlaylistAction(string snapshotId) =>
        Ok(_hub.UndoPlaylistAction(snapshotId));

    [HttpGet("plugins/{serverId}/config")]
    [ProducesResponseType(typeof(HubPluginConfigResponse), StatusCodes.Status200OK)]
    public ActionResult<HubPluginConfigResponse> GetPluginConfig(string serverId)
    {
        if (RejectIfBlocked(serverId) is { } blocked) return blocked;
        return Ok(_hub.GetPluginConfig(serverId));
    }

    [HttpGet("plugins/{serverId}/pending-actions")]
    [ProducesResponseType(typeof(IReadOnlyList<PluginPendingActionDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PluginPendingActionDto>> GetPendingPluginActions(string serverId)
    {
        if (RejectIfBlocked(serverId) is { } blocked) return blocked;
        _config.TouchServerLastSeen(serverId);
        return Ok(_config.ListPendingPluginActions(serverId));
    }

    [HttpPost("plugins/{serverId}/actions/{id}/complete")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<object> CompletePluginAction(
        string serverId,
        string id,
        [FromBody] PluginActionCompleteRequest? request = null)
    {
        if (RejectIfBlocked(serverId) is { } blocked) return blocked;
        var req = request ?? new PluginActionCompleteRequest();
        if (!_config.CompletePluginAction(serverId, id, req.Ok, req.TargetPlaylistId, req.Error, out var snapshotId))
        {
            return NotFound(new { message = "Pending action not found for this server." });
        }
        _config.TouchServerLastSeen(serverId);
        return Ok(new { ok = true, id, snapshotId, targetPlaylistId = req.TargetPlaylistId });
    }
}
