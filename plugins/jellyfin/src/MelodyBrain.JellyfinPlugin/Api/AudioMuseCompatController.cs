using System.Security.Claims;
using System.Text.Json.Serialization;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.JellyfinPlugin.Api;

[ApiController]
[Route("AudioMuseAI")]
[Produces("application/json")]
public sealed class AudioMuseCompatController : ControllerBase
{
    private static readonly string[] CompatEndpoints =
    [
        "GET /AudioMuseAI/health",
        "GET /AudioMuseAI/info",
        "GET /AudioMuseAI/similar_tracks",
        "GET /AudioMuseAI/similar_artists",
        "GET /AudioMuseAI/search_tracks",
        "GET /AudioMuseAI/find_path",
    ];

    private readonly IMelodyBrainClient _client;
    private readonly IInstantMixResolver _resolver;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly LiveQueueOrchestrator? _queueOrchestrator;

    public AudioMuseCompatController(
        IMelodyBrainClient client,
        IInstantMixResolver resolver,
        Func<PluginConfiguration> getConfig,
        LiveQueueOrchestrator? queueOrchestrator = null)
    {
        _client = client;
        _resolver = resolver;
        _getConfig = getConfig;
        _queueOrchestrator = queueOrchestrator;
    }

    public sealed class CompatInfoResponse
    {
        [JsonPropertyName("Version")]
        public string Version { get; init; } = string.Empty;

        [JsonPropertyName("AvailableEndpoints")]
        public string[] AvailableEndpoints { get; init; } = Array.Empty<string>();
    }

    public sealed class CompatSimilarTrackDto
    {
        [JsonPropertyName("author")]
        public string Author { get; init; } = string.Empty;

        [JsonPropertyName("distance")]
        public double Distance { get; init; }

        [JsonPropertyName("item_id")]
        public string ItemId { get; init; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; init; } = string.Empty;
    }

    public sealed class CompatPathItemDto
    {
        [JsonPropertyName("author")]
        public string Author { get; init; } = string.Empty;

        [JsonPropertyName("item_id")]
        public string ItemId { get; init; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; init; } = string.Empty;
    }

    public sealed class CompatPathResponse
    {
        [JsonPropertyName("path")]
        public List<CompatPathItemDto> Path { get; init; } = new();

        [JsonPropertyName("total_distance")]
        public double TotalDistance { get; init; }
    }

    [HttpGet("info")]
    [AllowAnonymous]
    public ActionResult<CompatInfoResponse> Info()
    {
        var cfg = _getConfig();
        var version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.2.0.0";
        return Ok(new CompatInfoResponse
        {
            Version = version,
            AvailableEndpoints = cfg.EnableAudioMuseCompatApi ? CompatEndpoints : Array.Empty<string>(),
        });
    }

    [HttpGet("health")]
    [AllowAnonymous]
    public async Task<IActionResult> Health(CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        if (!cfg.EnableAudioMuseCompatApi)
        {
            return NotFound();
        }
        var health = await _client.CheckHealthAsync(cfg.NormalizedHubUrl(), cancellationToken).ConfigureAwait(false);
        return health is null ? StatusCode(StatusCodes.Status503ServiceUnavailable) : Ok();
    }

    [HttpGet("similar_tracks")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<CompatSimilarTrackDto>>> SimilarTracks(
        [FromQuery(Name = "item_id")] string? itemIdRaw,
        [FromQuery(Name = "n")] int count = 10,
        [FromQuery(Name = "eliminate_duplicates")] bool eliminateDuplicates = true,
        CancellationToken cancellationToken = default)
    {
        var cfg = _getConfig();
        if (!cfg.EnableAudioMuseCompatApi)
        {
            return NotFound();
        }
        if (string.IsNullOrWhiteSpace(itemIdRaw) || !Guid.TryParse(itemIdRaw.Trim(), out var itemId) || itemId == Guid.Empty)
        {
            return BadRequest(new { message = "A valid item_id query parameter is required." });
        }

        var userId = ResolveUserId();
        var seedTrack = _resolver.GetAuthorizedTrack(itemId, userId);
        if (seedTrack is null)
        {
            return NotFound(new { message = "Audio track not found." });
        }

        var clientName = ResolveClientName();
        var deviceId = ResolveDeviceId();
        _queueOrchestrator?.RecordExternalQueueClientActivity(userId, deviceId, clientName, "audiomuse_similar_tracks");

        var excludedSet = new HashSet<Guid> { itemId };
        if (_queueOrchestrator is not null)
        {
            foreach (var excludedId in _queueOrchestrator.GetExcludedItemIdsForClient(userId, deviceId, clientName))
            {
                excludedSet.Add(excludedId);
            }
        }

        var clamped = Math.Clamp(count, 1, 100);
        var hubLimit = eliminateDuplicates ? Math.Min(100, clamped * 3) : clamped;
        var res = await _client.RecommendSimilarAsync(new HubSimilarRequest
        {
            ServerId = cfg.NormalizedServerId(),
            UserId = userId != Guid.Empty ? userId.ToString("N") : null,
            Seed = new HubSeedInput
            {
                ServerItemId = seedTrack.Id.ToString("N"),
                Mbid = seedTrack.Mbid,
                Artist = seedTrack.Artist,
                Title = seedTrack.Name,
                Query = $"{seedTrack.Artist} {seedTrack.Name}".Trim(),
            },
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = hubLimit,
            PrefetchMissingCount = cfg.AutoPrefetchMissing ? 3 : 0,
            RequestSource = "audiomuse_similar_tracks",
            ClientName = clientName,
            ExcludeServerItemIds = excludedSet.Take(500).Select(g => g.ToString("N")).ToList(),
            ExcludeRecentPlayed = true,
        }, cancellationToken).ConfigureAwait(false);

        var candidateGuids = new List<Guid>();
        var distanceById = new Dictionary<Guid, double>();
        foreach (var item in res?.Items ?? new List<HubRecommendItem>())
        {
            if (!Guid.TryParse(item.ServerItemId, out var g) || g == Guid.Empty || g == itemId)
            {
                continue;
            }
            if (!distanceById.ContainsKey(g))
            {
                candidateGuids.Add(g);
                distanceById[g] = Math.Round(Math.Clamp(1.0 - item.Score, 0.0, 1.0), 4);
            }
        }

        var authorizedTracks = _resolver.ResolveTracksByIds(candidateGuids, userId);
        var freshTracks = authorizedTracks.Where(tr => !excludedSet.Contains(tr.Id)).ToList();
        var pool = freshTracks.Count > 0 ? freshTracks : authorizedTracks;
        var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<CompatSimilarTrackDto>(clamped);
        var outputGuids = new List<Guid>(clamped);
        foreach (var tr in pool)
        {
            if (output.Count >= clamped)
            {
                break;
            }
            var artistKey = tr.Artist.Trim();
            if (eliminateDuplicates && artistKey.Length > 0 && !seenArtists.Add(artistKey))
            {
                continue;
            }
            outputGuids.Add(tr.Id);
            output.Add(new CompatSimilarTrackDto
            {
                Author = tr.Artist,
                Distance = distanceById.TryGetValue(tr.Id, out var d) ? d : 0.25,
                ItemId = tr.Id.ToString("N"),
                Title = tr.Name,
            });
        }

        _queueOrchestrator?.RecordExternalRecommendations(userId, deviceId, clientName, outputGuids);
        return Ok(output);
    }

    [HttpGet("find_path")]
    [Authorize]
    public async Task<ActionResult<CompatPathResponse>> FindPath(
        [FromQuery(Name = "start_song_id")] string? startRaw,
        [FromQuery(Name = "end_song_id")] string? endRaw,
        [FromQuery(Name = "max_steps")] int maxSteps = 25,
        CancellationToken cancellationToken = default)
    {
        var cfg = _getConfig();
        if (!cfg.EnableAudioMuseCompatApi)
        {
            return NotFound();
        }
        if (!Guid.TryParse(startRaw?.Trim(), out var startId)
            || startId == Guid.Empty
            || !Guid.TryParse(endRaw?.Trim(), out var endId)
            || endId == Guid.Empty)
        {
            return BadRequest(new { message = "Valid start_song_id and end_song_id parameters are required." });
        }

        var userId = ResolveUserId();
        var startTrack = _resolver.GetAuthorizedTrack(startId, userId);
        var endTrack = _resolver.GetAuthorizedTrack(endId, userId);
        if (startTrack is null || endTrack is null)
        {
            return NotFound(new { message = "Start or end audio track was not found." });
        }

        var res = await _client.RecommendPathAsync(new HubPathRequest
        {
            ServerId = cfg.NormalizedServerId(),
            UserId = userId != Guid.Empty ? userId.ToString("N") : null,
            StartTrack = new HubPathTrackInput
            {
                ServerItemId = startTrack.Id.ToString("N"),
                Mbid = startTrack.Mbid,
                Artist = startTrack.Artist,
                Title = startTrack.Name,
                Query = $"{startTrack.Artist} {startTrack.Name}".Trim(),
            },
            EndTrack = new HubPathTrackInput
            {
                ServerItemId = endTrack.Id.ToString("N"),
                Mbid = endTrack.Mbid,
                Artist = endTrack.Artist,
                Title = endTrack.Name,
                Query = $"{endTrack.Artist} {endTrack.Name}".Trim(),
            },
            MaxSteps = Math.Clamp(maxSteps, 2, 50),
            LibraryOnly = true,
            RequestSource = "audiomuse_find_path",
            ClientName = ResolveClientName(),
        }, cancellationToken).ConfigureAwait(false);

        if (res is null || res.Path.Count == 0)
        {
            return NotFound(new { message = "Could not build a path between the requested tracks." });
        }

        var stepGuids = res.Path
            .Select(s => Guid.TryParse(s.ServerItemId, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToList();
        var authorizedById = _resolver.ResolveTracksByIds(stepGuids, userId)
            .ToDictionary(t => t.Id);

        var pathItems = new List<CompatPathItemDto>();
        foreach (var step in res.Path)
        {
            if (Guid.TryParse(step.ServerItemId, out var g) && authorizedById.TryGetValue(g, out var track))
            {
                pathItems.Add(new CompatPathItemDto
                {
                    Author = track.Artist,
                    ItemId = track.Id.ToString("N"),
                    Title = track.Name,
                });
            }
        }

        return Ok(new CompatPathResponse
        {
            Path = pathItems,
            TotalDistance = res.TotalDistance,
        });
    }

    [HttpGet("similar_artists")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<object>>> SimilarArtists(
        [FromQuery(Name = "artist")] string? artistQuery,
        [FromQuery(Name = "item_id")] string? itemIdRaw,
        [FromQuery(Name = "n")] int count = 10,
        CancellationToken cancellationToken = default)
    {
        var cfg = _getConfig();
        if (!cfg.EnableAudioMuseCompatApi)
        {
            return NotFound();
        }
        var userId = ResolveUserId();
        HubSeedInput? seed = null;
        if (Guid.TryParse(itemIdRaw?.Trim(), out var itemId) && itemId != Guid.Empty)
        {
            var tr = _resolver.GetAuthorizedTrack(itemId, userId);
            if (tr is not null)
            {
                seed = new HubSeedInput
                {
                    ServerItemId = tr.Id.ToString("N"),
                    Mbid = tr.Mbid,
                    Artist = tr.Artist,
                    Title = tr.Name,
                    Query = tr.Artist,
                };
            }
        }
        if (seed is null && !string.IsNullOrWhiteSpace(artistQuery))
        {
            seed = new HubSeedInput { Artist = artistQuery.Trim(), Query = artistQuery.Trim() };
        }
        if (seed is null)
        {
            return BadRequest(new { message = "artist or item_id query parameter is required." });
        }

        var clamped = Math.Clamp(count, 1, 50);
        var res = await _client.RecommendSimilarAsync(new HubSimilarRequest
        {
            ServerId = cfg.NormalizedServerId(),
            UserId = userId != Guid.Empty ? userId.ToString("N") : null,
            Seed = seed,
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = Math.Min(100, clamped * 5),
            RequestSource = "audiomuse_similar_artists",
            ClientName = ResolveClientName(),
        }, cancellationToken).ConfigureAwait(false);

        var seedArtist = seed.Artist?.Trim() ?? string.Empty;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artists = new List<object>();
        foreach (var item in res?.Items ?? new List<HubRecommendItem>())
        {
            var name = (item.ArtistName ?? string.Empty).Trim();
            if (name.Length == 0 || string.Equals(name, seedArtist, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (seen.Add(name))
            {
                artists.Add(new
                {
                    artist = name,
                    distance = Math.Round(Math.Clamp(1.0 - item.Score, 0.0, 1.0), 4),
                    sample_item_id = item.ServerItemId ?? string.Empty,
                });
                if (artists.Count >= clamped)
                {
                    break;
                }
            }
        }
        return Ok(artists);
    }

    [HttpGet("search_tracks")]
    [Authorize]
    public ActionResult<IReadOnlyList<CompatSimilarTrackDto>> SearchTracks(
        [FromQuery(Name = "q")] string? q,
        [FromQuery(Name = "query")] string? query,
        [FromQuery(Name = "n")] int count = 20)
    {
        var cfg = _getConfig();
        if (!cfg.EnableAudioMuseCompatApi)
        {
            return NotFound();
        }
        var term = !string.IsNullOrWhiteSpace(q) ? q.Trim() : (query ?? string.Empty).Trim();
        if (term.Length == 0)
        {
            return BadRequest(new { message = "Query parameter q is required." });
        }
        var userId = ResolveUserId();
        var tracks = _resolver.SearchAuthorizedTracks(term, userId, Math.Clamp(count, 1, 100));
        var output = tracks.Select(tr => new CompatSimilarTrackDto
        {
            Author = tr.Artist,
            Distance = 0.0,
            ItemId = tr.Id.ToString("N"),
            Title = tr.Name,
        }).ToList();
        return Ok(output);
    }

    private string? ResolveClientName()
    {
        var embyClient = Request?.Headers["X-Emby-Client"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(embyClient)) return embyClient.Trim();
        var auth = Request?.Headers["X-Emby-Authorization"].FirstOrDefault()
                   ?? Request?.Headers["Authorization"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth))
        {
            var idx = auth.IndexOf("Client=\"", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var start = idx + 8;
                var end = auth.IndexOf('"', start);
                if (end > start) return auth[start..end].Trim();
            }
        }
        var ua = Request?.Headers["User-Agent"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(ua) ? null : ua.Split(' ')[0].Trim();
    }

    private string? ResolveDeviceId()
    {
        var embyDevice = Request?.Headers["X-Emby-Device-Id"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(embyDevice)) return embyDevice.Trim();
        var auth = Request?.Headers["X-Emby-Authorization"].FirstOrDefault()
                   ?? Request?.Headers["Authorization"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth))
        {
            var idx = auth.IndexOf("DeviceId=\"", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var start = idx + 10;
                var end = auth.IndexOf('"', start);
                if (end > start) return auth[start..end].Trim();
            }
        }
        return null;
    }

    private Guid ResolveUserId()
    {
        var raw = User?.FindFirst("Jellyfin-UserId")?.Value
                  ?? User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var uid) ? uid : Guid.Empty;
    }
}
