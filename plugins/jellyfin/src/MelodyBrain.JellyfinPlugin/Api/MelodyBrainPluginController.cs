using System.Reflection;
using System.Security.Claims;
using MediaBrowser.Common.Api;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.JellyfinPlugin.Api;

[ApiController]
[Authorize]
[Route("MelodyBrain")]
[Produces("application/json")]
public sealed class MelodyBrainPluginController : ControllerBase
{
    private readonly IMelodyBrainClient _client;
    private readonly IJellyfinBridge _bridge;
    private readonly LibrarySyncCoordinator _syncCoordinator;
    private readonly PlaylistActionApplier _actionApplier;
    private readonly Func<PluginConfiguration> _getConfig;

    public MelodyBrainPluginController(
        IMelodyBrainClient client,
        IJellyfinBridge bridge,
        LibrarySyncCoordinator syncCoordinator,
        PlaylistActionApplier actionApplier,
        Func<PluginConfiguration> getConfig)
    {
        _client = client;
        _bridge = bridge;
        _syncCoordinator = syncCoordinator;
        _actionApplier = actionApplier;
        _getConfig = getConfig;
    }

    public sealed class TestConnectionRequest
    {
        public string? MelodyBrainUrl { get; set; }
    }

    public sealed class PlaylistActionInput
    {
        public string Mode { get; set; } = "create_copy";
        public string? TargetName { get; set; }
        public int Limit { get; set; } = 15;
        public int InsertEvery { get; set; } = 3;
        public bool PrefetchMissing { get; set; }
    }

    [HttpGet("status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> GetStatus(CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        var health = await _client.CheckHealthAsync(cfg.NormalizedHubUrl(), cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            hubUrl = cfg.NormalizedHubUrl(),
            serverId = cfg.NormalizedServerId(),
            serverName = cfg.NormalizedServerName(),
            reachable = health is not null,
            modelReady = health?.ModelReady ?? false,
        });
    }

    [HttpPost("test-connection")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> TestConnection(
        [FromBody] TestConnectionRequest? request,
        CancellationToken cancellationToken)
    {
        var url = string.IsNullOrWhiteSpace(request?.MelodyBrainUrl)
            ? _getConfig().NormalizedHubUrl()
            : request.MelodyBrainUrl.Trim().TrimEnd('/');

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            return BadRequest(new
            {
                ok = false,
                url,
                modelReady = false,
                message = "MelodyBrain URL must use http or https.",
            });
        }

        var health = await _client.CheckHealthAsync(url, cancellationToken).ConfigureAwait(false);
        if (health is null)
        {
            return Ok(new
            {
                ok = false,
                url,
                modelReady = false,
                message = "Could not reach MelodyBrain at this URL.",
            });
        }

        return Ok(new
        {
            ok = true,
            url,
            modelReady = health.ModelReady,
            message = health.ModelReady
                ? "Connected and model is ready."
                : "Connected, but no model bundle is installed in MelodyBrain yet.",
        });
    }

    [HttpPost("sync-now")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> SyncNow(
        CancellationToken cancellationToken = default,
        [FromQuery] bool background = false)
    {
        if (background)
        {
            var started = _syncCoordinator.TryStartBackgroundSync(
                ct => _actionApplier.ProcessPendingActionsAsync(ct));
            return Accepted(new
            {
                ok = true,
                started,
                status = _syncCoordinator.GetStatus(),
            });
        }

        var (summary, applied) = await _syncCoordinator.SyncAndApplyAsync(
            ct => _actionApplier.ProcessPendingActionsAsync(ct),
            cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            ok = true,
            tracksSynced = summary.TracksSynced,
            playlistsSynced = summary.PlaylistsSynced,
            favoriteUsersSynced = summary.FavoriteUsersSynced,
            pendingActionsApplied = applied,
        });
    }

    [HttpGet("sync-status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<object> GetSyncStatus() => Ok(_syncCoordinator.GetStatus());

    [HttpGet("playlists")]
    public ActionResult<object> ListPlaylists()
    {
        if (!TryGetCallerContext(out var callerId, out var isAdmin))
        {
            return Forbid();
        }

        var source = isAdmin
            ? _bridge.GetAllPlaylistHeaders()
            : _bridge.GetPlaylistHeadersForUser(callerId);

        var lists = source.Select(p => new
        {
            id = p.Id.ToString("N"),
            name = p.Name,
            trackCount = p.TrackCount,
        }).ToList();
        return Ok(lists);
    }

    [HttpGet("similar")]
    public async Task<ActionResult<object>> GetSimilar(
        [FromQuery] Guid itemId,
        [FromQuery] Guid? userId = null,
        [FromQuery] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var cfg = _getConfig();
        if (!cfg.EnableInstantMix || itemId == Guid.Empty)
        {
            return Ok(Array.Empty<object>());
        }

        if (!TryGetCallerContext(out var callerId, out var isAdmin))
        {
            return Forbid();
        }

        var effectiveUserId = isAdmin && userId is { } uid && uid != Guid.Empty
            ? uid
            : callerId;

        var track = _bridge.TryGetAudioTrack(itemId);
        if (track is null)
        {
            return NotFound(new { message = "Audio track not found." });
        }

        var res = await _client.RecommendSimilarAsync(new HubSimilarRequest
        {
            ServerId = cfg.NormalizedServerId(),
            UserId = effectiveUserId != Guid.Empty ? effectiveUserId.ToString("N") : null,
            Seed = new HubSeedInput
            {
                ServerItemId = track.Id.ToString("N"),
                Mbid = track.Mbid,
                Artist = track.Artist,
                Artists = track.Artists is { Count: > 1 } ? track.Artists.ToList() : null,
                Title = track.Name,
                Query = $"{track.Artist} {track.Name}".Trim(),
            },
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = Math.Clamp(limit, 1, 100),
            PrefetchMissingCount = cfg.AutoPrefetchMissing ? 3 : 0,
        }, cancellationToken).ConfigureAwait(false);

        return Ok(res?.Items ?? new List<HubRecommendItem>());
    }

    [HttpPost("playlists/{playlistId}/extend")]
    public async Task<ActionResult<object>> ExtendPlaylist(
        string playlistId,
        [FromBody] PlaylistActionInput? request,
        CancellationToken cancellationToken)
    {
        return await RunPlaylistActionAsync("extend", playlistId, request, cancellationToken).ConfigureAwait(false);
    }

    [HttpPost("playlists/{playlistId}/smart-shuffle")]
    public async Task<ActionResult<object>> SmartShufflePlaylist(
        string playlistId,
        [FromBody] PlaylistActionInput? request,
        CancellationToken cancellationToken)
    {
        return await RunPlaylistActionAsync("smart_shuffle", playlistId, request, cancellationToken).ConfigureAwait(false);
    }

    [HttpPost("playlists/{playlistId}/undo")]
    public async Task<ActionResult<object>> UndoPlaylist(
        string playlistId,
        [FromQuery] string snapshotId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            return BadRequest(new { message = "snapshotId is required." });
        }
        if (!Guid.TryParse(playlistId, out var parsedId))
        {
            return BadRequest(new { message = "Invalid Jellyfin playlist ID." });
        }
        if (_bridge.GetPlaylist(parsedId) is null)
        {
            return NotFound(new { message = "Playlist not found in Jellyfin." });
        }
        if (!TryGetCallerContext(out var callerId, out var isAdmin)
            || (!isAdmin && !_bridge.CanUserAccessPlaylist(parsedId, callerId, requireEdit: true)))
        {
            return Forbid();
        }

        var undo = await _client.UndoPlaylistActionAsync(snapshotId, cancellationToken).ConfigureAwait(false);
        if (undo is null || !undo.Ok)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "MelodyBrain could not undo snapshot." });
        }

        var applied = await _actionApplier.ProcessPendingActionsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            ok = true,
            snapshotId = undo.SnapshotId,
            applied,
            message = undo.Message,
        });
    }

    [HttpGet("web/melodybrain-jellyfin.js")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public ActionResult GetClientScript()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resource = $"{typeof(Plugin).Namespace}.Web.melodybrain-jellyfin.js";
        using var stream = asm.GetManifestResourceStream(resource);
        if (stream is null)
        {
            return NotFound();
        }
        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), "application/javascript");
    }

    private async Task<ActionResult<object>> RunPlaylistActionAsync(
        string kind,
        string playlistId,
        PlaylistActionInput? request,
        CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        if (!Guid.TryParse(playlistId, out var parsedId))
        {
            return BadRequest(new { message = "Invalid Jellyfin playlist ID." });
        }

        var current = _bridge.GetPlaylist(parsedId);
        if (current is null)
        {
            return NotFound(new { message = "Playlist not found in Jellyfin." });
        }

        var mode = string.Equals(request?.Mode, "update_existing", StringComparison.OrdinalIgnoreCase)
            ? "update_existing"
            : "create_copy";
        var requireEdit = string.Equals(mode, "update_existing", StringComparison.Ordinal);

        if (!TryGetCallerContext(out var callerId, out var isAdmin)
            || (!isAdmin && !_bridge.CanUserAccessPlaylist(parsedId, callerId, requireEdit)))
        {
            return Forbid();
        }

        // Push current playlist snapshot just before asking MelodyBrain to extend or Smart Shuffle it.
        var serverId = cfg.NormalizedServerId();
        await _client.SyncPlaylistsAsync(new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = current.Id.ToString("N"),
                    Name = current.Name,
                    Tracks = current.Tracks.Select(t => new HubPlaylistTrackInput
                    {
                        ServerItemId = t.Id.ToString("N"),
                        Mbid = t.Mbid,
                        Artist = t.Artist,
                        Title = t.Name,
                    }).ToList(),
                },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var body = new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = current.Id.ToString("N"),
            Mode = mode,
            PreviewOnly = false,
            TargetName = request?.TargetName,
            Limit = Math.Clamp(request?.Limit ?? 15, 1, 100),
            InsertEvery = Math.Clamp(request?.InsertEvery ?? 3, 1, 20),
            PrefetchMissing = request?.PrefetchMissing ?? cfg.AutoPrefetchMissing,
        };

        var actionResult = kind == "smart_shuffle"
            ? await _client.SmartShufflePlaylistAsync(body, cancellationToken).ConfigureAwait(false)
            : await _client.ExtendPlaylistAsync(body, cancellationToken).ConfigureAwait(false);

        if (actionResult is null || !actionResult.Ok)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "MelodyBrain could not process the playlist action." });
        }

        var applied = await _actionApplier.ProcessPendingActionsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            ok = true,
            snapshotId = actionResult.SnapshotId,
            targetPlaylistName = actionResult.TargetPlaylistName,
            mode = actionResult.Mode,
            applied,
        });
    }

    private bool TryGetCallerContext(out Guid callerId, out bool isAdmin)
    {
        callerId = Guid.Empty;
        isAdmin = false;

        var rawUser = User?.FindFirst("Jellyfin-UserId")?.Value
                      ?? User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrWhiteSpace(rawUser))
        {
            Guid.TryParse(rawUser, out callerId);
        }

        isAdmin = (User?.IsInRole("Administrator") ?? false)
                  || (User?.HasClaim("Jellyfin-IsApiKey", "true") ?? false)
                  || (callerId != Guid.Empty && _bridge.IsUserAdmin(callerId));

        return isAdmin || callerId != Guid.Empty;
    }
}
