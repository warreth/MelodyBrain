using System.Security.Cryptography;

namespace MelodyBrain.Api.Hub;

public sealed class NowPlayingRecord
{
    public string ServerId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string? UserId { get; init; }
    public string? ClientName { get; init; }
    public string? DeviceId { get; init; }
    public string? ItemId { get; init; }
    public long? TrackId { get; init; }
    public string Artist { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Album { get; init; }
    public bool IsPaused { get; init; }
    public long PositionMs { get; init; }
    public long? DurationMs { get; init; }
    public bool HasArtwork { get; init; }
    public string? ArtworkUrl { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class ClientRadioPauseDto
{
    public bool Active { get; init; }
    public string? ClientName { get; init; }
    public string? Source { get; init; }
    public string? Label { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed class NowPlayingInput
{
    public string ServerId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string? ClientName { get; set; }
    public string? DeviceId { get; set; }
    public string? ItemId { get; set; }
    public string? Artist { get; set; }
    public string? Title { get; set; }
    public string? Album { get; set; }
    public bool IsPlaying { get; set; }
    public bool IsPaused { get; set; }
    public long PositionMs { get; set; }
    public long? DurationMs { get; set; }
    public bool? ClientRadioActive { get; set; }
    public string? ClientRadioClientName { get; set; }
    public string? ClientRadioSource { get; set; }
    public DateTimeOffset? ClientRadioExpiresAt { get; set; }
}

public sealed class NowPlayingArtworkInput
{
    public string ServerId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string ContentType { get; set; } = "image/jpeg";
    public string Base64 { get; set; } = string.Empty;
}

public sealed class NowPlayingUpdateResult
{
    public bool Ok { get; init; }
    public bool WantsArtwork { get; init; }
}

public sealed class NowPlayingResponse
{
    public NowPlayingRecord? NowPlaying { get; init; }
    public ClientRadioPauseDto ClientRadioPause { get; init; } = new();
}

public sealed record CachedArtwork(byte[] Bytes, string ContentType, string Etag, DateTimeOffset CachedAtUtc);

public sealed class NowPlayingStore
{
    public const int MaxArtworkBytes = 2 * 1024 * 1024;
    private const int MaxArtworkEntries = 50;
    private static readonly TimeSpan ActiveTtl = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan UiViewerWindow = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> AllowedMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/jpg",
        "image/png",
        "image/webp",
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, NowPlayingRecord> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedArtwork> _artwork = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _artworkOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _artworkNodes = new(StringComparer.OrdinalIgnoreCase);
    private ClientRadioPauseDto _clientRadio = new();
    private DateTimeOffset _lastUiViewerAtUtc = DateTimeOffset.MinValue;

    public void TouchUiViewer(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _lastUiViewerAtUtc = now;
        }
    }

    public bool HasActiveUiViewer(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            return _lastUiViewerAtUtc != DateTimeOffset.MinValue
                   && now - _lastUiViewerAtUtc <= UiViewerWindow;
        }
    }

    public NowPlayingUpdateResult Update(NowPlayingInput input, long? resolvedTrackId = null, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var serverId = (input.ServerId ?? string.Empty).Trim();
        var sessionId = string.IsNullOrWhiteSpace(input.SessionId) ? serverId : input.SessionId.Trim();
        if (serverId.Length == 0)
        {
            return new NowPlayingUpdateResult { Ok = false, WantsArtwork = false };
        }

        lock (_gate)
        {
            PruneExpiredLocked(now);

            if (input.ClientRadioActive == true)
            {
                var exp = input.ClientRadioExpiresAt ?? now.AddMinutes(15);
                _clientRadio = new ClientRadioPauseDto
                {
                    Active = exp > now,
                    ClientName = CleanText(input.ClientRadioClientName),
                    Source = CleanText(input.ClientRadioSource),
                    Label = FormatClientRadioLabel(input.ClientRadioClientName, input.ClientRadioSource),
                    ExpiresAt = exp > now ? exp : null,
                };
            }
            else if (input.ClientRadioActive == false)
            {
                _clientRadio = new ClientRadioPauseDto { Active = false };
            }

            if (!input.IsPlaying || (string.IsNullOrWhiteSpace(input.Title) && string.IsNullOrWhiteSpace(input.Artist)))
            {
                var sessionKey = BuildSessionKey(serverId, sessionId);
                var stoppedItemId = CleanText(input.ItemId);
                if (stoppedItemId is null
                    || (_sessions.TryGetValue(sessionKey, out var currentRec)
                        && string.Equals(currentRec.ItemId, stoppedItemId, StringComparison.OrdinalIgnoreCase)))
                {
                    _sessions.Remove(sessionKey);
                }
                return new NowPlayingUpdateResult { Ok = true, WantsArtwork = false };
            }

            var itemId = CleanText(input.ItemId);
            var hasCachedArt = false;
            string? artUrl = null;
            if (!string.IsNullOrWhiteSpace(itemId))
            {
                var artKey = BuildArtworkKey(serverId, itemId);
                if (_artwork.TryGetValue(artKey, out var cached))
                {
                    hasCachedArt = true;
                    artUrl = BuildArtworkUrl(serverId, itemId, cached.Etag);
                }
            }

            _sessions[BuildSessionKey(serverId, sessionId)] = new NowPlayingRecord
            {
                ServerId = serverId,
                SessionId = sessionId,
                UserId = CleanText(input.UserId),
                ClientName = CleanText(input.ClientName),
                DeviceId = CleanText(input.DeviceId),
                ItemId = itemId,
                TrackId = resolvedTrackId,
                Artist = CleanText(input.Artist) ?? string.Empty,
                Title = CleanText(input.Title) ?? string.Empty,
                Album = CleanText(input.Album),
                IsPaused = input.IsPaused,
                PositionMs = Math.Max(0, input.PositionMs),
                DurationMs = input.DurationMs is > 0 ? input.DurationMs : null,
                HasArtwork = hasCachedArt,
                ArtworkUrl = artUrl,
                UpdatedAtUtc = now,
            };

            var uiOpen = _lastUiViewerAtUtc != DateTimeOffset.MinValue && now - _lastUiViewerAtUtc <= UiViewerWindow;
            var wantsArtwork = uiOpen && !hasCachedArt && !string.IsNullOrWhiteSpace(itemId);
            return new NowPlayingUpdateResult { Ok = true, WantsArtwork = wantsArtwork };
        }
    }

    public bool TryStoreArtwork(NowPlayingArtworkInput input, out string? error, DateTimeOffset? nowUtc = null)
    {
        error = null;
        var serverId = (input.ServerId ?? string.Empty).Trim();
        var itemId = (input.ItemId ?? string.Empty).Trim();
        if (serverId.Length == 0 || itemId.Length == 0)
        {
            error = "serverId and itemId are required.";
            return false;
        }
        var mime = (input.ContentType ?? string.Empty).Trim().ToLowerInvariant();
        if (mime == "image/jpg") mime = "image/jpeg";
        if (!AllowedMimeTypes.Contains(mime))
        {
            error = "Unsupported image content type. Use image/jpeg, image/png, or image/webp.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(input.Base64))
        {
            error = "Image data is empty.";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(input.Base64.Trim());
        }
        catch (FormatException)
        {
            error = "Image data is not valid base64.";
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > MaxArtworkBytes)
        {
            error = $"Artwork must be between 1 byte and {MaxArtworkBytes / 1024} KB.";
            return false;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var etag = Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
        var artKey = BuildArtworkKey(serverId, itemId);
        var artUrl = BuildArtworkUrl(serverId, itemId, etag);

        lock (_gate)
        {
            if (_artworkNodes.TryGetValue(artKey, out var existingNode))
            {
                _artworkOrder.Remove(existingNode);
            }
            var node = _artworkOrder.AddFirst(artKey);
            _artworkNodes[artKey] = node;
            _artwork[artKey] = new CachedArtwork(bytes, mime, etag, now);

            while (_artworkOrder.Count > MaxArtworkEntries && _artworkOrder.Last is { } oldest)
            {
                _artworkOrder.RemoveLast();
                _artworkNodes.Remove(oldest.Value);
                _artwork.Remove(oldest.Value);
            }

            foreach (var pair in _sessions.ToList())
            {
                var rec = pair.Value;
                if (string.Equals(rec.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(rec.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                {
                    _sessions[pair.Key] = new NowPlayingRecord
                    {
                        ServerId = rec.ServerId,
                        SessionId = rec.SessionId,
                        UserId = rec.UserId,
                        ClientName = rec.ClientName,
                        DeviceId = rec.DeviceId,
                        ItemId = rec.ItemId,
                        TrackId = rec.TrackId,
                        Artist = rec.Artist,
                        Title = rec.Title,
                        Album = rec.Album,
                        IsPaused = rec.IsPaused,
                        PositionMs = rec.PositionMs,
                        DurationMs = rec.DurationMs,
                        HasArtwork = true,
                        ArtworkUrl = artUrl,
                        UpdatedAtUtc = rec.UpdatedAtUtc,
                    };
                }
            }
        }
        return true;
    }

    public CachedArtwork? GetArtwork(string serverId, string itemId)
    {
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }
        var artKey = BuildArtworkKey(serverId.Trim(), itemId.Trim());
        lock (_gate)
        {
            if (!_artwork.TryGetValue(artKey, out var art))
            {
                return null;
            }
            if (_artworkNodes.TryGetValue(artKey, out var node))
            {
                _artworkOrder.Remove(node);
                _artworkOrder.AddFirst(node);
            }
            return art;
        }
    }

    public NowPlayingResponse GetCurrent(bool touchUiViewer = false, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (touchUiViewer)
            {
                _lastUiViewerAtUtc = now;
            }
            PruneExpiredLocked(now);
            var active = _sessions.Values
                .OrderBy(r => r.IsPaused ? 1 : 0)
                .ThenByDescending(r => r.UpdatedAtUtc)
                .FirstOrDefault();
            return new NowPlayingResponse
            {
                NowPlaying = active,
                ClientRadioPause = _clientRadio,
            };
        }
    }

    public static string FormatClientRadioLabel(string? clientName, string? source)
    {
        var src = (source ?? string.Empty).Trim().ToLowerInvariant();
        var client = string.IsNullOrWhiteSpace(clientName) ? "client" : clientName.Trim();
        if (src.Contains("ignored_play_last")) return $"{client} queue paused (PlayLast ignored)";
        if (src.Contains("continuous")) return $"{client} Radio (Continuous)";
        if (src.Contains("similar") && src.Contains("finamp")) return $"{client} Radio (Similar)";
        if (src.Contains("audiomuse")) return "AudioMuse radio";
        if (src.Contains("instant_mix") || src.Contains("instantmix")) return $"{client} InstantMix";
        return $"{client} radio mode";
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        var cutoff = now - ActiveTtl;
        var expired = _sessions.Where(p => p.Value.UpdatedAtUtc < cutoff).Select(p => p.Key).ToList();
        foreach (var key in expired)
        {
            _sessions.Remove(key);
        }
        if (_clientRadio.Active && _clientRadio.ExpiresAt is { } exp && exp <= now)
        {
            _clientRadio = new ClientRadioPauseDto { Active = false };
        }
    }

    private static string BuildSessionKey(string serverId, string sessionId) => $"{serverId}\u0000{sessionId}";
    private static string BuildArtworkKey(string serverId, string itemId) => $"{serverId}\u0000{itemId}";
    private static string BuildArtworkUrl(string serverId, string itemId, string etag) =>
        $"/api/v1/now-playing/artwork/{Uri.EscapeDataString(serverId)}/{Uri.EscapeDataString(itemId)}?v={etag}";
    private static string? CleanText(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
