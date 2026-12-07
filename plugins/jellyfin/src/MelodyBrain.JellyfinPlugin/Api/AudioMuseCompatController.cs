using System.Security.Claims;
using System.Text.Json.Serialization;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Authorization;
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
        "GET /AudioMuseAI/find_path",
    ];

    private readonly IMelodyBrainClient _client;
    private readonly IInstantMixResolver _resolver;
    private readonly Func<PluginConfiguration> _getConfig;

    public AudioMuseCompatController(
        IMelodyBrainClient client,
        IInstantMixResolver resolver,
        Func<PluginConfiguration> getConfig)
    {
        _client = client;
        _resolver = resolver;
        _getConfig = getConfig;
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
        return health is null ? NotFound() : Ok();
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
        var seenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<CompatSimilarTrackDto>(clamped);
        foreach (var tr in authorizedTracks)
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
            output.Add(new CompatSimilarTrackDto
            {
                Author = tr.Artist,
                Distance = distanceById.TryGetValue(tr.Id, out var d) ? d : 0.25,
                ItemId = tr.Id.ToString("N"),
                Title = tr.Name,
            });
        }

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

    private Guid ResolveUserId()
    {
        var raw = User?.FindFirst("Jellyfin-UserId")?.Value
                  ?? User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var uid) ? uid : Guid.Empty;
    }
}
