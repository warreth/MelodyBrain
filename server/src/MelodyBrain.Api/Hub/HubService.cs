using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using MelodyBrain.Api.Services;

namespace MelodyBrain.Api.Hub;

public sealed class HubService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly RecommendationService _recommendations;
    private readonly ListeningHistoryService _history;
    private readonly DownloadQueue _downloads;
    private readonly DownloaderFactory _downloaders;
    private readonly BpmLookupService _bpmLookup;
    private readonly ActivityService? _activity;
    private readonly MelodyBridgeAutoDetectService? _autoDetect;
    private readonly NowPlayingStore? _nowPlaying;
    private readonly MelodyBrain.Api.Infrastructure.StartupPreflightPaths? _preflightPaths;
    private readonly ILogger<HubService> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _mixRefreshActivityAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _statusCacheLock = new();
    private (DateTimeOffset ExpiresAtUtc, string CacheKey, MelodyBridgeStatusDto Status, List<HubDiagnosticWarningDto> BridgeWarnings)? _cachedBridgeStatus;

    public HubService(
        AppConfigStore config,
        BrainStore store,
        TrackResolver resolver,
        RecommendationService recommendations,
        ListeningHistoryService history,
        DownloadQueue downloads,
        DownloaderFactory downloaders,
        BpmLookupService bpmLookup,
        ILogger<HubService> logger,
        ActivityService? activity = null,
        MelodyBridgeAutoDetectService? autoDetect = null,
        NowPlayingStore? nowPlaying = null,
        MelodyBrain.Api.Infrastructure.StartupPreflightPaths? preflightPaths = null)
    {
        _config = config;
        _store = store;
        _resolver = resolver;
        _recommendations = recommendations;
        _history = history;
        _downloads = downloads;
        _downloaders = downloaders;
        _bpmLookup = bpmLookup;
        _logger = logger;
        _activity = activity;
        _autoDetect = autoDetect;
        _nowPlaying = nowPlaying;
        _preflightPaths = preflightPaths;
    }

    public async Task<HubStatusResponse> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var model = _store.CurrentInfo;
        var modelReady = _store.HasModel;
        var settings = _config.GetSettings();
        var servers = _config.ListRegisteredServers();

        MelodyBridgeStatusDto bridgeStatus;
        var bridgeWarnings = new List<HubDiagnosticWarningDto>();
        var provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();
        if (provider == "none" && !settings.DownloaderUserDisabled && _autoDetect is not null)
        {
            var found = await _autoDetect.TryAutoDetectAsync(force: false, cancellationToken);
            if (found is not null)
            {
                settings = _config.GetSettings();
                provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();
            }
        }

        var statusCacheKey = $"{provider}|{settings.DownloaderUrl}|{settings.DownloaderPublicUrl}|{settings.DownloaderAutoDetected}";
        var usedBridgeCache = false;
        lock (_statusCacheLock)
        {
            if (_cachedBridgeStatus is { } cached
                && DateTimeOffset.UtcNow < cached.ExpiresAtUtc
                && string.Equals(cached.CacheKey, statusCacheKey, StringComparison.Ordinal))
            {
                bridgeStatus = cached.Status;
                bridgeWarnings = cached.BridgeWarnings;
                usedBridgeCache = true;
            }
            else
            {
                bridgeStatus = new MelodyBridgeStatusDto();
            }
        }

        if (!usedBridgeCache)
        {
            if (provider != "melodybridge")
            {
                bridgeStatus = new MelodyBridgeStatusDto
                {
                    Configured = provider is "webhook" or "generic",
                    Url = settings.DownloaderUrl,
                    PublicUrl = settings.DownloaderPublicUrl,
                    Reachable = false,
                    AutoDetected = false,
                    Message = provider is "webhook" or "generic"
                        ? "Custom downloader webhook configured."
                        : "Not configured.",
                };
            }
            else
            {
                try
                {
                    var client = _downloaders.CreateMelodyBridge(settings);
                    if (client is null)
                    {
                        bridgeStatus = new MelodyBridgeStatusDto { Configured = false, Message = "Not configured." };
                    }
                    else
                    {
                        var test = await client.TestConnectionAsync(cancellationToken);
                        if (!test.Ok && settings.DownloaderAutoDetected && _autoDetect is not null)
                        {
                            var rediscovered = await _autoDetect.TryAutoDetectAsync(force: false, cancellationToken);
                            if (rediscovered is not null && !string.Equals(rediscovered.Url, settings.DownloaderUrl, StringComparison.OrdinalIgnoreCase))
                            {
                                settings = _config.GetSettings();
                                client = _downloaders.CreateMelodyBridge(settings);
                                if (client is not null)
                                {
                                    test = await client.TestConnectionAsync(cancellationToken);
                                }
                            }
                        }
                        bridgeStatus = new MelodyBridgeStatusDto
                        {
                            Configured = true,
                            Url = settings.DownloaderUrl,
                            PublicUrl = settings.DownloaderPublicUrl,
                            Reachable = test.Ok,
                            AutoDetected = settings.DownloaderAutoDetected,
                            Version = test.Version,
                            Message = test.Message,
                        };
                    }
                }
                catch (Exception exception)
                {
                    bridgeStatus = new MelodyBridgeStatusDto
                    {
                        Configured = true,
                        Url = settings.DownloaderUrl,
                        PublicUrl = settings.DownloaderPublicUrl,
                        Reachable = false,
                        AutoDetected = settings.DownloaderAutoDetected,
                        Message = exception.Message,
                    };
                }
            }

            if (provider == "melodybridge" && bridgeStatus.Reachable)
            {
                try
                {
                    var client = _downloaders.CreateMelodyBridge(settings);
                    if (client is not null)
                    {
                        var health = await client.GetHealthAsync(cancellationToken);
                        if (health?.PreflightWarnings is { Count: > 0 })
                        {
                            foreach (var w in health.PreflightWarnings)
                            {
                                if (string.IsNullOrWhiteSpace(w.Message)) continue;
                                bridgeWarnings.Add(new HubDiagnosticWarningDto
                                {
                                    Code = $"bridge_{w.Code}",
                                    Severity = "warning",
                                    Message = $"MelodyBridge: {w.Message}",
                                    Count = 1,
                                });
                            }
                        }
                    }
                }
                catch
                {
                    // Health warnings are optional for older MelodyBridge releases.
                }
            }

            lock (_statusCacheLock)
            {
                _cachedBridgeStatus = (
                    DateTimeOffset.UtcNow.AddSeconds(10),
                    statusCacheKey,
                    bridgeStatus,
                    bridgeWarnings);
            }
        }

        var warnings = new List<HubDiagnosticWarningDto>();
        if (_preflightPaths is not null)
        {
            try
            {
                warnings.AddRange(MelodyBrain.Api.Infrastructure.StartupPaths.RunSoftChecks(
                    _preflightPaths.DatabasePath, _preflightPaths.ModelsRoot, modelReady));
            }
            catch
            {
                // Non-fatal soft check.
            }
        }
        if (bridgeWarnings.Count > 0)
        {
            warnings.AddRange(bridgeWarnings);
        }

        var liveState = _nowPlaying?.GetCurrent(touchUiViewer: true);
        return new HubStatusResponse
        {
            ModelReady = modelReady,
            ActiveTier = modelReady ? model.Tier : "none",
            Model = model,
            Servers = servers,
            MelodyBridge = bridgeStatus,
            NowPlaying = liveState?.NowPlaying,
            ClientRadioPause = liveState?.ClientRadioPause ?? new ClientRadioPauseDto(),
            Warnings = warnings,
        };
    }

    public HubLibrarySyncResponse SyncLibrary(HubLibrarySyncRequest request)
    {
        var serverId = request.ServerId.Trim();
        var rows = new List<(HubLibraryItemInput Item, long? TrackId, string? Mbid, string? Isrc)>(request.Items.Count);
        var matched = 0;

        if (_store.HasModel)
        {
            using var lease = _store.Acquire();
            var snapshot = lease.Snapshot;
            using var readScope = snapshot.BeginReadScope();
            var existingCache = _config.GetServerLibraryResolutionCache(serverId);
            var batchCache = new Dictionary<(string Mbid, string Isrc, string Artist, string Title), TrackRecord?>();
            var recentDownloads = _config.ListRecentDownloadRequests(200)
                .Where(r => r.TrackId is not null
                            && !string.Equals(r.BridgeStatus, "failed", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(r.BridgeStatus, "cancelled", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(r.BridgeStatus, "canceled", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(r.BridgeStatus, "skipped", StringComparison.OrdinalIgnoreCase)
                            && r.RequestedAt >= DateTimeOffset.UtcNow.AddDays(-14)
                            && (string.IsNullOrWhiteSpace(r.ServerId)
                                || string.Equals(r.ServerId, serverId, StringComparison.Ordinal)))
                .Select(r => (
                    TrackId: r.TrackId!.Value,
                    Mbid: r.TrackMbid?.Trim() ?? string.Empty,
                    Isrc: r.Isrc?.Trim() ?? string.Empty,
                    RawTitle: r.Title?.Trim() ?? string.Empty,
                    ArtistKey: TextNormalizer.PrimaryArtistKey(r.Artist),
                    TitleKey: TextNormalizer.Normalize(r.Title)))
                .ToList();
            (long TrackId, bool IsExact)? MatchRecentDownload(string normMbid, string normIsrc, string normArtist, string normTitle)
            {
                if (recentDownloads.Count == 0)
                {
                    return null;
                }
                var itemArtistKey = TextNormalizer.PrimaryArtistKey(normArtist);
                var itemTitleKey = TextNormalizer.Normalize(normTitle);
                (long TrackId, bool IsExact)? fuzzyMatch = null;
                foreach (var dl in recentDownloads)
                {
                    var mbidExact = normMbid.Length > 0 && dl.Mbid.Length > 0
                        && string.Equals(normMbid, dl.Mbid, StringComparison.OrdinalIgnoreCase);
                    var isrcExact = normIsrc.Length > 0 && dl.Isrc.Length > 0
                        && string.Equals(normIsrc, dl.Isrc, StringComparison.OrdinalIgnoreCase);
                    if (mbidExact || isrcExact)
                    {
                        return (dl.TrackId, true);
                    }

                    // Never fall through to artist/title matching when both sides carry contradicting IDs.
                    var mbidConflict = normMbid.Length > 0 && dl.Mbid.Length > 0;
                    var isrcConflict = normIsrc.Length > 0 && dl.Isrc.Length > 0;
                    if (mbidConflict || isrcConflict)
                    {
                        continue;
                    }

                    if (itemArtistKey.Length > 0 && itemTitleKey.Length > 0 && dl.ArtistKey == itemArtistKey)
                    {
                        // Only treat a title match as exact when the raw trimmed title matches too;
                        // TextNormalizer strips brackets/suffixes like "(Remix)" or "(Acoustic)", so a
                        // TitleKey-only match must remain fuzzy and never hijack an existing track.
                        if (dl.TitleKey == itemTitleKey
                            && string.Equals(dl.RawTitle, normTitle, StringComparison.OrdinalIgnoreCase))
                        {
                            return (dl.TrackId, true);
                        }
                        if (fuzzyMatch is null
                            && (dl.TitleKey == itemTitleKey
                                || (dl.TitleKey.Length >= 4 && itemTitleKey.StartsWith(dl.TitleKey + " ", StringComparison.Ordinal))
                                || (itemTitleKey.Length >= 4 && dl.TitleKey.StartsWith(itemTitleKey + " ", StringComparison.Ordinal))))
                        {
                            fuzzyMatch = (dl.TrackId, false);
                        }
                    }
                }
                return fuzzyMatch;
            }
            foreach (var item in request.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ServerItemId))
                {
                    continue;
                }
                var normItemId = item.ServerItemId.Trim();
                var normMbid = item.Mbid?.Trim() ?? string.Empty;
                var normIsrc = item.Isrc?.Trim() ?? string.Empty;
                var normArtist = item.Artist?.Trim() ?? string.Empty;
                var normTitle = item.Title?.Trim() ?? string.Empty;
                var matchedDownload = MatchRecentDownload(normMbid, normIsrc, normArtist, normTitle);

                if (existingCache.TryGetValue(normItemId, out var prev)
                    && prev.TrackId is { } prevTrackId
                    && (matchedDownload is null || !matchedDownload.Value.IsExact || matchedDownload.Value.TrackId == prevTrackId)
                    && string.Equals(prev.Artist.Trim(), normArtist, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(prev.Title.Trim(), normTitle, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(prev.Mbid?.Trim() ?? string.Empty, normMbid, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(prev.Isrc?.Trim() ?? string.Empty, normIsrc, StringComparison.OrdinalIgnoreCase))
                {
                    matched++;
                    rows.Add((item, prevTrackId, prev.Mbid ?? item.Mbid, prev.Isrc ?? item.Isrc));
                    continue;
                }

                var key = (normMbid, normIsrc, normArtist, normTitle);
                if (!batchCache.TryGetValue(key, out var resolvedTrack))
                {
                    resolvedTrack = _resolver.Resolve(snapshot, new SeedInput
                    {
                        Mbid = item.Mbid,
                        Isrc = item.Isrc,
                        Artist = item.Artist,
                        Title = item.Title,
                    }, allowArtistFallback: false)?.Track;

                    // When a freshly downloaded file arrives with missing MBID/ISRC or slightly
                    // decorated tags (e.g. "(Official Audio)"), bind it back to the exact TrackId
                    // that MelodyBrain requested so auto-downloaded picks stay matched.
                    // Only override an already-resolved different track on an exact download match
                    // so fuzzy prefix matching cannot hijack existing library tracks (e.g. Acoustic/Remix).
                    if (matchedDownload is { } dlMatch
                        && (resolvedTrack is null || (dlMatch.IsExact && resolvedTrack.TrackId != dlMatch.TrackId)))
                    {
                        var requestedTrack = snapshot.GetTrack(dlMatch.TrackId);
                        if (requestedTrack is not null)
                        {
                            resolvedTrack = requestedTrack;
                        }
                    }

                    batchCache[key] = resolvedTrack;
                }
                if (resolvedTrack is not null)
                {
                    matched++;
                }
                rows.Add((
                    item,
                    resolvedTrack?.TrackId,
                    resolvedTrack?.RecordingMbid ?? item.Mbid,
                    resolvedTrack?.Isrc ?? item.Isrc));
            }
        }
        else
        {
            foreach (var item in request.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ServerItemId))
                {
                    continue;
                }
                rows.Add((item, null, item.Mbid, item.Isrc));
            }
        }

        if (request.ReplaceAll)
        {
            _config.ReplaceServerLibrary(serverId, rows);
        }
        else
        {
            _config.UpsertServerLibraryItems(serverId, rows);
        }
        _config.TouchServerLastSeen(serverId);
        _config.MarkAppearedDownloadRequests(DateTimeOffset.UtcNow);

        _logger.LogInformation(
            "Plugin library sync for {ServerId}: {Matched}/{Total} tracks matched (replaceAll={ReplaceAll})",
            serverId, matched, rows.Count, request.ReplaceAll);
        return new HubLibrarySyncResponse
        {
            ServerId = serverId,
            Total = rows.Count,
            Matched = matched,
            Unmatched = rows.Count - matched,
        };
    }

    public int DeleteLibraryItems(string serverId, IReadOnlyList<string> itemIds)
    {
        var removed = _config.DeleteServerLibraryItems(serverId.Trim(), itemIds);
        _config.TouchServerLastSeen(serverId.Trim());
        return removed;
    }

    public int SyncPlaylists(HubPlaylistsSyncRequest request)
    {
        var serverId = request.ServerId.Trim();
        var itemMap = _config.GetServerLibraryItemMap(serverId);
        BrainLease? lease = _store.HasModel ? _store.Acquire() : null;
        using var readScope = lease?.Snapshot.BeginReadScope();
        try
        {
            var stored = new List<StoredPlaylistDetail>(request.Playlists.Count);
            foreach (var playlist in request.Playlists)
            {
                if (string.IsNullOrWhiteSpace(playlist.PlaylistId) || string.IsNullOrWhiteSpace(playlist.Name))
                {
                    continue;
                }
                var tracks = new List<StoredPlaylistTrack>(playlist.Tracks.Count);
                foreach (var t in playlist.Tracks)
                {
                    if (string.IsNullOrWhiteSpace(t.ServerItemId))
                    {
                        continue;
                    }
                    long? trackId = t.TrackId;
                    var knownInLibrary = trackId is null && itemMap.TryGetValue(t.ServerItemId, out trackId);
                    if (!knownInLibrary && trackId is null && lease is not null)
                    {
                        var resolved = _resolver.Resolve(lease.Snapshot, new SeedInput
                        {
                            Mbid = t.Mbid,
                            Isrc = t.Isrc,
                            Artist = t.Artist,
                            Title = t.Title,
                        }, allowArtistFallback: false);
                        trackId = resolved?.Track?.TrackId;
                    }
                    tracks.Add(new StoredPlaylistTrack(
                        t.ServerItemId,
                        trackId,
                        t.Mbid,
                        t.Isrc,
                        t.Artist ?? string.Empty,
                        t.Title ?? string.Empty));
                }
                stored.Add(new StoredPlaylistDetail(
                    serverId, playlist.PlaylistId.Trim(), playlist.Name.Trim(), DateTimeOffset.UtcNow, tracks));
            }
            _config.SaveServerPlaylists(serverId, request.ReplaceAll, stored);
            _config.TouchServerLastSeen(serverId);
            return stored.Count;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    public HubEventsResponse RecordEvents(HubEventInput input)
    {
        var list = input.Events is { Count: > 0 }
            ? input.Events
            : [input];
        var settings = _config.GetSettings();
        if (!settings.TrackingEnabled)
        {
            return new HubEventsResponse { Accepted = 0, Deduplicated = 0, Unmatched = 0 };
        }

        var accepted = 0;
        var deduplicated = 0;
        var unmatched = 0;
        var profileDirty = false;
        BrainLease? lease = _store.HasModel ? _store.Acquire() : null;
        try
        {
            foreach (var item in list)
            {
                var eventType = (item.EventType ?? ListeningEventTypes.Completed).Trim().ToLowerInvariant();
                if (!ListeningEventTypes.IsValid(eventType))
                {
                    throw new ArgumentException($"Unsupported eventType '{item.EventType}'.");
                }
                var serverId = (item.ServerId ?? input.ServerId)?.Trim();
                var userId = (item.UserId ?? input.UserId)?.Trim();
                var playedAt = item.PlayedAt ?? DateTimeOffset.UtcNow;

                long? trackId = item.TrackId
                                ?? _config.FindTrackIdByServerItemId(serverId, item.ServerItemId);
                TrackRecord? resolvedTrack = null;
                if (lease is not null)
                {
                    if (trackId is { } knownId)
                    {
                        resolvedTrack = lease.Snapshot.GetTrack(knownId);
                    }
                    if (resolvedTrack is null)
                    {
                        resolvedTrack = _resolver.Resolve(lease.Snapshot, new SeedInput
                        {
                            TrackId = trackId,
                            Mbid = item.Mbid,
                            Isrc = item.Isrc,
                            Artist = item.Artist,
                            Title = item.Title,
                        })?.Track;
                        trackId = resolvedTrack?.TrackId;
                    }
                }

                if (trackId is null && string.IsNullOrWhiteSpace(item.Artist) && string.IsNullOrWhiteSpace(item.Title))
                {
                    unmatched++;
                    continue;
                }
                if (trackId is null)
                {
                    unmatched++;
                }

                var duration = item.DurationSeconds;
                var listened = item.ListenedSeconds ?? (duration ?? 0);
                var ratio = duration is > 0
                    ? Math.Clamp((double)listened / duration.Value, 0, 1)
                    : (eventType == ListeningEventTypes.EarlySkip ? 0.1 : 1.0);
                var local = playedAt.ToLocalTime();
                var artist = resolvedTrack?.ArtistName ?? item.Artist ?? "Unknown artist";
                var title = resolvedTrack?.Title ?? item.Title ?? "Unknown title";

                var writeResult = _config.RecordOrUpgradeListeningEvent(new ListeningEventRecord
                {
                    ServerUserId = userId,
                    TrackId = trackId,
                    TrackMbid = resolvedTrack?.RecordingMbid ?? item.Mbid,
                    ServerItemId = item.ServerItemId,
                    Artist = artist,
                    Title = title,
                    ArtistKey = TextNormalizer.PrimaryArtistKey(artist),
                    StartedAt = playedAt,
                    EndedAt = duration is > 0 ? playedAt.AddSeconds(duration.Value) : null,
                    ListenedSeconds = Math.Max(0, listened),
                    DurationSeconds = duration,
                    CompletionRatio = ratio,
                    EventType = eventType,
                    HourOfDay = local.Hour,
                    DayOfWeek = (int)local.DayOfWeek,
                    Source = string.IsNullOrWhiteSpace(serverId) ? "plugin" : $"plugin:{serverId}",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                if (writeResult == AppConfigStore.ListeningEventWriteResult.Inserted)
                {
                    accepted++;
                    profileDirty = true;
                }
                else if (writeResult == AppConfigStore.ListeningEventWriteResult.Upgraded)
                {
                    deduplicated++;
                    profileDirty = true;
                }
                else
                {
                    deduplicated++;
                }
                if (!string.IsNullOrWhiteSpace(serverId))
                {
                    _config.TouchServerLastSeen(serverId);
                }
            }
            if (profileDirty)
            {
                _history.InvalidateProfileCache();
            }
        }
        finally
        {
            lease?.Dispose();
        }

        return new HubEventsResponse
        {
            Accepted = accepted,
            Deduplicated = deduplicated,
            Unmatched = unmatched,
        };
    }

    public HubLibrarySyncResponse SyncFavorites(HubFavoritesSyncRequest request)
    {
        var serverId = request.ServerId.Trim();
        var userId = string.IsNullOrWhiteSpace(request.UserId) ? "default" : request.UserId.Trim();
        var mapped = new List<(string ServerItemId, long? TrackId, string Artist, string Title)>(request.Items.Count);
        var matched = 0;

        var itemMap = _config.GetServerLibraryItemMap(serverId);
        BrainLease? lease = _store.HasModel ? _store.Acquire() : null;
        using var readScope = lease?.Snapshot.BeginReadScope();
        try
        {
            foreach (var item in request.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ServerItemId))
                {
                    continue;
                }
                long? trackId = item.TrackId;
                var knownInLibrary = trackId is null && itemMap.TryGetValue(item.ServerItemId, out trackId);
                if (!knownInLibrary && trackId is null && lease is not null)
                {
                    trackId = _resolver.Resolve(lease.Snapshot, new SeedInput
                    {
                        Mbid = item.Mbid,
                        Isrc = item.Isrc,
                        Artist = item.Artist,
                        Title = item.Title,
                    }, allowArtistFallback: false)?.Track?.TrackId;
                }
                if (trackId is not null)
                {
                    matched++;
                }
                mapped.Add((item.ServerItemId, trackId, item.Artist ?? string.Empty, item.Title ?? string.Empty));
            }
        }
        finally
        {
            lease?.Dispose();
        }

        _config.ReplaceServerFavorites(serverId, userId, mapped);
        _config.TouchServerLastSeen(serverId);
        _history.InvalidateProfileCache();
        return new HubLibrarySyncResponse
        {
            ServerId = serverId,
            Total = mapped.Count,
            Matched = matched,
            Unmatched = mapped.Count - matched,
        };
    }

    public HubSimilarResponse RecommendSimilar(HubSimilarRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        var settings = _config.GetSettings();
        var rawSeeds = new List<SeedInput>(request.Seeds);
        if (request.Seed is not null)
        {
            rawSeeds.Add(request.Seed);
        }
        if (request.SeedTrackId is >= 0)
        {
            rawSeeds.Add(new SeedInput { TrackId = request.SeedTrackId });
        }
        var seeds = new List<SeedInput>(rawSeeds.Count);
        foreach (var seed in rawSeeds)
        {
            if (seed.TrackId is null && !string.IsNullOrWhiteSpace(request.ServerId) && !string.IsNullOrWhiteSpace(seed.ServerItemId))
            {
                var mapped = _config.FindTrackIdByServerItemId(request.ServerId.Trim(), seed.ServerItemId.Trim());
                if (mapped is not null)
                {
                    seeds.Add(new SeedInput
                    {
                        TrackId = mapped.Value,
                        ServerItemId = seed.ServerItemId,
                        Mbid = seed.Mbid,
                        Isrc = seed.Isrc,
                        Artist = seed.Artist,
                        Artists = seed.Artists,
                        Title = seed.Title,
                        Query = seed.Query,
                    });
                    continue;
                }
            }
            seeds.Add(seed);
        }

        var libSnap = _config.GetServerLibrarySnapshot(request.ServerId);
        var libraryIds = string.IsNullOrWhiteSpace(request.ServerId)
            ? _config.GetLibraryTrackIds().ToList()
            : libSnap.TrackIds.ToList();
        var serverItemMap = libSnap.ServerItemIdsByTrackId;
        var libraryOnly = request.LibraryOnly || !request.IncludeMissing;
        var limit = Math.Clamp(request.Limit, 1, 100);
        var appliedMix = Math.Clamp(request.FamiliarityMix ?? settings.FamiliarityMix, 0, 100);
        var sourceLabel = string.IsNullOrWhiteSpace(request.RequestSource) ? "hub_similar" : request.RequestSource.Trim();

        var explicitExcludedServerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitExcludedTrackIds = new HashSet<long>();
        if (request.ExcludeTrackIds is { Count: > 0 })
        {
            foreach (var tid in request.ExcludeTrackIds)
            {
                if (tid >= 0)
                {
                    explicitExcludedTrackIds.Add(tid);
                }
            }
        }
        if (request.ExcludeServerItemIds is { Count: > 0 })
        {
            var trackIdByServerItem = libSnap.TrackIdsByServerItemId;
            foreach (var rawSid in request.ExcludeServerItemIds)
            {
                if (string.IsNullOrWhiteSpace(rawSid))
                {
                    continue;
                }
                var trimmed = rawSid.Trim();
                explicitExcludedServerIds.Add(trimmed);
                if (Guid.TryParse(trimmed, out var parsedSid))
                {
                    explicitExcludedServerIds.Add(parsedSid.ToString("N"));
                    explicitExcludedServerIds.Add(parsedSid.ToString("D"));
                }

                if (trackIdByServerItem.TryGetValue(trimmed, out var mappedTid))
                {
                    explicitExcludedTrackIds.Add(mappedTid);
                }
                else if (Guid.TryParse(trimmed, out var guidSid)
                         && trackIdByServerItem.TryGetValue(guidSid.ToString("N"), out var mappedByGuid))
                {
                    explicitExcludedTrackIds.Add(mappedByGuid);
                }
                else if (!string.IsNullOrWhiteSpace(request.ServerId))
                {
                    var fromConfig = _config.FindTrackIdByServerItemId(request.ServerId.Trim(), trimmed);
                    if (fromConfig is not null)
                    {
                        explicitExcludedTrackIds.Add(fromConfig.Value);
                    }
                }
            }
        }

        var excludeRecent = request.ExcludeRecentPlayed
            ?? HubRequestSources.ExcludeRecentByDefault(sourceLabel);
        var recentExcludedTrackIds = new HashSet<long>();
        if (excludeRecent)
        {
            var filterUser = !string.IsNullOrWhiteSpace(request.UserId)
                && !string.Equals(request.UserId.Trim(), "default", StringComparison.OrdinalIgnoreCase)
                ? request.UserId.Trim()
                : null;
            var recentEvents = _config.ListListeningEvents(limit: 80, since: DateTimeOffset.UtcNow.AddHours(-6));
            foreach (var ev in recentEvents)
            {
                if (!ev.TrackId.HasValue || ev.TrackId.Value < 0)
                {
                    continue;
                }
                if (filterUser is not null
                    && !string.IsNullOrWhiteSpace(ev.ServerUserId)
                    && !string.Equals(ev.ServerUserId.Trim(), filterUser, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                recentExcludedTrackIds.Add(ev.TrackId.Value);
            }
        }

        var combinedExcluded = new HashSet<long>(explicitExcludedTrackIds);
        combinedExcluded.UnionWith(recentExcludedTrackIds);

        var recRequest = new RadioRequest
        {
            Seeds = seeds,
            Limit = libraryOnly
                ? Math.Min(500, Math.Max(limit * 4 + combinedExcluded.Count, 100))
                : limit,
            Adventure = request.Adventure,
            GenreFilter = request.GenreFilter,
            LibraryOnly = libraryOnly,
            ExcludeLibrary = !libraryOnly && appliedMix == 0,
            LibraryTrackIds = libraryIds,
            RecentTrackIds = combinedExcluded.ToList(),
            FamiliarityMix = appliedMix,
            UsePersonalization = request.UsePersonalization ?? settings.PersonalizationEnabled,
            AllowRecentPlayed = !excludeRecent,
        };

        var librarySet = libraryOnly
            ? (string.IsNullOrWhiteSpace(request.ServerId) ? new HashSet<long>(libraryIds) : libSnap.TrackIdSet)
            : null;
        bool IsExplicitlyExcluded(RecommendationItem item)
        {
            if (explicitExcludedTrackIds.Contains(item.TrackId))
            {
                return true;
            }
            if (explicitExcludedServerIds.Count > 0
                && serverItemMap.TryGetValue(item.TrackId, out var sid)
                && !string.IsNullOrWhiteSpace(sid)
                && explicitExcludedServerIds.Contains(sid.Trim()))
            {
                return true;
            }
            return false;
        }

        RecommendationResponse result;
        try
        {
            result = _recommendations.Radio(recRequest);
        }
        catch (RecommendationException ex)
        {
            var unresolvedLabel = FormatSeedLabel(seeds.FirstOrDefault(), null);
            _activity?.Record(new ActivityEventInput
            {
                Category = sourceLabel.Contains("queue", StringComparison.OrdinalIgnoreCase) || sourceLabel.Contains("shuffle", StringComparison.OrdinalIgnoreCase)
                    ? ActivityCategories.Queue
                    : ActivityCategories.Recommendations,
                Source = sourceLabel,
                ClientName = request.ClientName,
                ServerId = request.ServerId,
                Status = "warn",
                Summary = $"Could not match {unresolvedLabel} in model",
                Decision = "Fell back to media server",
                Reason = ex.Message,
                Raw = new { request, error = ex.Message, elapsedMs = stopwatch.ElapsedMilliseconds },
            });
            throw;
        }
        IEnumerable<RecommendationItem> sequence = result.Items;
        if (librarySet is not null)
        {
            sequence = sequence.Where(item => librarySet.Contains(item.TrackId));
        }
        sequence = sequence.Where(item => !IsExplicitlyExcluded(item));
        var picked = sequence.Take(limit).ToList();

        // Fallback for tiny libraries where excluding recent plays leaves zero candidates.
        if (picked.Count == 0 && recentExcludedTrackIds.Count > 0)
        {
            var fallbackRequest = new RadioRequest
            {
                Seeds = seeds,
                Limit = libraryOnly
                    ? Math.Min(500, Math.Max(limit * 4 + explicitExcludedTrackIds.Count, 100))
                    : limit,
                Adventure = request.Adventure,
                GenreFilter = request.GenreFilter,
                LibraryOnly = libraryOnly,
                ExcludeLibrary = !libraryOnly && appliedMix == 0,
                LibraryTrackIds = libraryIds,
                RecentTrackIds = explicitExcludedTrackIds.ToList(),
                FamiliarityMix = appliedMix,
                UsePersonalization = request.UsePersonalization ?? settings.PersonalizationEnabled,
                AllowRecentPlayed = true,
            };
            result = _recommendations.Radio(fallbackRequest);
            sequence = result.Items;
            if (librarySet is not null)
            {
                sequence = sequence.Where(item => librarySet.Contains(item.TrackId));
            }
            sequence = sequence.Where(item => !IsExplicitlyExcluded(item));
            picked = sequence.Take(limit).ToList();
        }

        // Prioritize freshly auto-downloaded unplayed discoveries in live queues so
        // downloaded picks actually get played instead of losing to familiar favorites.
        var freshBoostedIds = new HashSet<long>();
        if (libraryOnly
            && librarySet is not null
            && librarySet.Count > 0
            && appliedMix < 100
            && HubRequestSources.ShouldBoostDownloads(sourceLabel))
        {
            var recentAutoIds = _config.GetRecentlyAutoDownloadedTrackIds(
                DateTimeOffset.UtcNow.AddDays(-14),
                request.UserId);
            if (recentAutoIds.Count > 0)
            {
                recentAutoIds.IntersectWith(librarySet);
                recentAutoIds.ExceptWith(combinedExcluded);
                if (recentAutoIds.Count > 0)
                {
                    // Gate on genuine seed similarity (BaseScore) rather than post-spread display
                    // Score so unplayed downloads are not drowned out by liked/familiar boosts.
                    // Also score any recentAutoIds dropped by Radio's artist-diversity or fresh-quota caps.
                    var boostPool = result.Items
                        .Where(item => recentAutoIds.Contains(item.TrackId) && !IsExplicitlyExcluded(item))
                        .ToList();
                    var seenBoostIds = boostPool.Select(i => i.TrackId).ToHashSet();
                    var unscoredAutoIds = recentAutoIds.Where(id => !seenBoostIds.Contains(id)).ToList();
                    if (unscoredAutoIds.Count > 0)
                    {
                        var directScored = _recommendations.ScoreLibraryTracksForSeeds(recRequest, unscoredAutoIds);
                        foreach (var item in directScored)
                        {
                            if (!IsExplicitlyExcluded(item) && seenBoostIds.Add(item.TrackId))
                            {
                                boostPool.Add(item);
                            }
                        }
                    }

                    var topBaseScore = result.Items.Count > 0
                        ? result.Items.Max(i => i.BaseScore)
                        : (boostPool.Count > 0 ? boostPool.Max(i => i.BaseScore) : 0);
                    var minBaseScore = Math.Max(0.15, topBaseScore - 0.35);
                    var maxBoost = Math.Min(limit, Math.Max(1, (limit + 1) / 3));
                    var boosted = boostPool
                        .Where(item => item.BaseScore >= minBaseScore)
                        .OrderByDescending(item => item.BaseScore)
                        .ThenByDescending(item => item.RawScore)
                        .Take(maxBoost)
                        .ToList();
                    if (boosted.Count > 0)
                    {
                        foreach (var b in boosted)
                        {
                            freshBoostedIds.Add(b.TrackId);
                        }
                        var reordered = new List<RecommendationItem>(limit);
                        // Smart Shuffle live only injects Items[0], and tiny batches need slot 0.
                        // Also avoid leading with the same artist as boosted[0] so client-side
                        // artist deduplication (e.g. AudioMuse eliminate_duplicates) does not drop it.
                        var keepLead = sourceLabel != "smart_shuffle_live"
                            && limit >= 3
                            && picked.Count > 0
                            && !freshBoostedIds.Contains(picked[0].TrackId)
                            && picked[0].ArtistId != boosted[0].ArtistId
                            && picked[0].BaseScore > boosted[0].BaseScore + 0.12;
                        if (keepLead)
                        {
                            reordered.Add(picked[0]);
                        }
                        foreach (var b in boosted)
                        {
                            if (reordered.Count >= limit) break;
                            reordered.Add(b);
                        }
                        foreach (var item in picked)
                        {
                            if (reordered.Count >= limit) break;
                            if (!freshBoostedIds.Contains(item.TrackId) && !reordered.Any(r => r.TrackId == item.TrackId))
                            {
                                reordered.Add(item);
                            }
                        }
                        picked = reordered;
                    }
                }
            }
        }

        var effectivePrefetch = 0;
        if (request.PrefetchMissingCount > 0 && settings.AutoPrefetchMissing)
        {
            if (libraryOnly && appliedMix >= 100)
            {
                effectivePrefetch = 0;
            }
            else if (libraryOnly && appliedMix > 50)
            {
                effectivePrefetch = Math.Max(1, request.PrefetchMissingCount / 2);
            }
            else
            {
                effectivePrefetch = request.PrefetchMissingCount;
            }
        }

        var queuedDownloads = new List<ActivityTrackEntry>();
        if (effectivePrefetch > 0)
        {
            IReadOnlyList<RecommendationItem> prefetchPool;
            if (libraryOnly)
            {
                var missingRequest = new RadioRequest
                {
                    Seeds = seeds,
                    Limit = Math.Max(effectivePrefetch * 4, 15),
                    Adventure = request.Adventure,
                    GenreFilter = request.GenreFilter,
                    LibraryOnly = false,
                    ExcludeLibrary = true,
                    LibraryTrackIds = libraryIds,
                    RecentTrackIds = combinedExcluded.ToList(),
                    FamiliarityMix = 0,
                    UsePersonalization = request.UsePersonalization ?? settings.PersonalizationEnabled,
                    AllowRecentPlayed = !excludeRecent,
                };
                prefetchPool = _recommendations.Radio(missingRequest).Items;
            }
            else
            {
                prefetchPool = picked;
            }
            queuedDownloads = EnqueueMissingPrefetch(prefetchPool, effectivePrefetch, "autoplay", request.ServerId);
        }
        var prefetchQueued = queuedDownloads.Count;

        var itemsDto = picked.Select(item =>
        {
            var dto = ToHubItem(item, serverItemMap);
            if (!freshBoostedIds.Contains(item.TrackId))
            {
                return dto;
            }
            return new HubRecommendItemDto
            {
                TrackId = dto.TrackId,
                ServerItemId = dto.ServerItemId,
                RecordingMbid = dto.RecordingMbid,
                Isrc = dto.Isrc,
                ArtistId = dto.ArtistId,
                ArtistName = dto.ArtistName,
                Title = dto.Title,
                ReleaseYear = dto.ReleaseYear,
                Popularity = dto.Popularity,
                Tags = dto.Tags,
                Score = dto.Score,
                MatchPercent = dto.MatchPercent,
                InLibrary = dto.InLibrary,
                Reason = "New auto-downloaded discovery",
            };
        }).ToList();
        var inLibCount = itemsDto.Count(i => i.InLibrary);
        var freshCount = itemsDto.Count - inLibCount;
        var famQuota = Math.Clamp(
            (int)Math.Round(limit * appliedMix / 100.0, MidpointRounding.AwayFromZero),
            0,
            limit);
        var mixNote = libraryOnly
            ? null
            : PersonalReranker.BuildMixNote(
                Math.Clamp(appliedMix, 0, 100),
                limit,
                famQuota,
                limit - famQuota,
                inLibCount,
                freshCount,
                libraryIds.Count > 0);

        var response = new HubSimilarResponse
        {
            Mode = "similar",
            Model = result.Model,
            SeedMethod = result.SeedMethod,
            SeedTrackId = result.SeedTrackId,
            Count = itemsDto.Count,
            FamiliarityMix = Math.Clamp(appliedMix, 0, 100),
            InLibraryCount = inLibCount,
            DiscoveryCount = freshCount,
            MixNote = mixNote,
            PrefetchQueued = prefetchQueued,
            Items = itemsDto,
            Warnings = result.Warnings,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };

        var baseSeedLabel = FormatSeedLabel(seeds.FirstOrDefault(), result.SeedTrackId);
        var seedLabel = seeds.Count > 1 ? $"{baseSeedLabel} (+{seeds.Count - 1} more)" : baseSeedLabel;
        var activityTracks = itemsDto.Take(50).Select(t => new ActivityTrackEntry(
            t.TrackId,
            t.ArtistName,
            t.Title,
            t.InLibrary ? "in_library" : "recommended",
            t.Reason,
            t.ServerItemId)).ToList();
        if (queuedDownloads.Count > 0)
        {
            activityTracks.AddRange(queuedDownloads);
        }
        var decisionText = libraryOnly
            ? (prefetchQueued > 0
                ? $"Playable library picks + {prefetchQueued} new discovery download(s) queued"
                : "Playable library picks (familiar vs fresh balance)")
            : $"Mixed selection ({inLibCount} in library, {freshCount} discovery)";
        var reasonText = libraryOnly
            ? $"Live playback can only queue tracks already in your library. Familiarity {appliedMix}% balances played favorites vs unplayed/new library tracks"
              + (prefetchQueued > 0 ? $"; {prefetchQueued} new discovery track(s) queued to MelodyBridge" : string.Empty)
              + $" ({stopwatch.ElapsedMilliseconds} ms)."
            : (string.IsNullOrWhiteSpace(mixNote)
                ? $"Familiarity {appliedMix}% ({inLibCount} in library, {freshCount} outside library), {prefetchQueued} queued to download ({stopwatch.ElapsedMilliseconds} ms)."
                : $"{mixNote} ({prefetchQueued} queued to download, {stopwatch.ElapsedMilliseconds} ms).");
        if (string.Equals(sourceLabel, "finamp_mix_refresh", StringComparison.OrdinalIgnoreCase))
        {
            var throttleKey = request.ServerId?.Trim() ?? "default";
            var now = DateTimeOffset.UtcNow;
            var shouldLog = true;
            _mixRefreshActivityAt.AddOrUpdate(
                throttleKey,
                now,
                (_, prev) =>
                {
                    if (now - prev < TimeSpan.FromSeconds(30))
                    {
                        shouldLog = false;
                        return prev;
                    }
                    return now;
                });
            if (shouldLog)
            {
                _activity?.Record(new ActivityEventInput
                {
                    Category = ActivityCategories.Recommendations,
                    Source = sourceLabel,
                    ClientName = request.ClientName,
                    ServerId = request.ServerId,
                    Status = "ok",
                    Summary = $"{(string.IsNullOrWhiteSpace(request.ClientName) ? "Client" : request.ClientName)} refreshed background home mixes",
                    Decision = "Served mixes without prefetching",
                    Reason = "Background home-screen mix refresh (excluded from download quota and radio history).",
                    Raw = new { request.ClientName, request.ServerId, latestSeed = seedLabel, count = itemsDto.Count, elapsedMs = stopwatch.ElapsedMilliseconds },
                });
            }
            return response;
        }

        _activity?.Record(new ActivityEventInput
        {
            Category = sourceLabel.Contains("queue", StringComparison.OrdinalIgnoreCase) || sourceLabel.Contains("shuffle", StringComparison.OrdinalIgnoreCase)
                ? ActivityCategories.Queue
                : ActivityCategories.Recommendations,
            Source = sourceLabel,
            ClientName = request.ClientName,
            ServerId = request.ServerId,
            Status = itemsDto.Count > 0 ? "ok" : "warn",
            Summary = $"Recommended {itemsDto.Count} track(s) like {seedLabel}",
            Decision = decisionText,
            Reason = reasonText,
            Tracks = activityTracks,
            Raw = new { request, count = itemsDto.Count, prefetchQueued, elapsedMs = stopwatch.ElapsedMilliseconds },
        });

        return response;
    }

    private static string FormatSeedLabel(SeedInput? seed, long? seedTrackId)
    {
        if (seed is null)
        {
            return $"Track {seedTrackId}";
        }
        var artist = seed.Artist?.Trim() ?? string.Empty;
        var title = seed.Title?.Trim() ?? string.Empty;
        if (artist.Length > 0 && title.Length > 0)
        {
            return $"{artist} - {title}";
        }
        if (artist.Length > 0)
        {
            return artist;
        }
        if (title.Length > 0)
        {
            return title;
        }
        return !string.IsNullOrWhiteSpace(seed.Query)
            ? seed.Query.Trim()
            : $"Track {seedTrackId}";
    }

    public HubPathResponse RecommendPath(HubPathRequest request)
    {
        if (request.StartTrack is null || request.EndTrack is null)
        {
            throw new RecommendationException("Both startTrack and endTrack are required.");
        }

        SeedInput ToSeed(HubPathTrackInput input)
        {
            long? mappedTrackId = input.TrackId;
            if (mappedTrackId is null && !string.IsNullOrWhiteSpace(request.ServerId) && !string.IsNullOrWhiteSpace(input.ServerItemId))
            {
                mappedTrackId = _config.FindTrackIdByServerItemId(request.ServerId.Trim(), input.ServerItemId.Trim());
            }
            return new SeedInput
            {
                TrackId = mappedTrackId,
                Mbid = input.Mbid,
                Isrc = input.Isrc,
                Artist = input.Artist,
                Title = input.Title,
                Query = input.Query,
            };
        }

        var pathLibSnap = _config.GetServerLibrarySnapshot(request.ServerId);
        var libraryIds = string.IsNullOrWhiteSpace(request.ServerId)
            ? _config.GetLibraryTrackIds().ToList()
            : pathLibSnap.TrackIds;
        var serverItemMap = pathLibSnap.ServerItemIdsByTrackId;
        IReadOnlyCollection<long>? allowedIds = request.LibraryOnly && libraryIds.Count > 0
            ? libraryIds
            : null;
        if (request.LibraryOnly && libraryIds.Count == 0 && !string.IsNullOrWhiteSpace(request.ServerId))
        {
            throw new RecommendationException("No library tracks have been synced for this server yet.", 400);
        }

        var result = _recommendations.FindPath(
            ToSeed(request.StartTrack),
            ToSeed(request.EndTrack),
            request.MaxSteps,
            allowedIds);

        var startItemId = string.IsNullOrWhiteSpace(request.StartTrack.ServerItemId)
            ? null
            : request.StartTrack.ServerItemId.Trim();
        var endItemId = string.IsNullOrWhiteSpace(request.EndTrack.ServerItemId)
            ? null
            : request.EndTrack.ServerItemId.Trim();

        return new HubPathResponse
        {
            Path = result.Path.Select((step, idx) =>
            {
                serverItemMap.TryGetValue(step.TrackId, out var serverItemId);
                if (idx == 0 && startItemId is not null)
                {
                    serverItemId = startItemId;
                }
                else if (idx == result.Path.Count - 1 && endItemId is not null)
                {
                    serverItemId = endItemId;
                }
                return new HubPathStepDto
                {
                    TrackId = step.TrackId,
                    ServerItemId = serverItemId,
                    Mbid = step.RecordingMbid,
                    Isrc = step.Isrc,
                    Artist = step.ArtistName,
                    Title = step.Title,
                    Distance = step.Distance,
                };
            }).ToList(),
            TotalDistance = result.TotalDistance,
            ElapsedMs = result.ElapsedMs,
        };
    }

    public HubMixResponse RecommendMix(HubMixRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        var settings = _config.GetSettings();
        var mixLibSnap = _config.GetServerLibrarySnapshot(request.ServerId);
        var libraryIds = string.IsNullOrWhiteSpace(request.ServerId)
            ? _config.GetLibraryTrackIds().ToList()
            : mixLibSnap.TrackIds.ToList();
        var serverItemMap = mixLibSnap.ServerItemIdsByTrackId;
        var history = BuildHistoryInputs(request.UserId, 80);

        if (history.Count == 0 && libraryIds.Count > 0)
        {
            history = libraryIds.Take(12).Select(id => new HistoryInput { TrackId = id }).ToList();
        }
        if (history.Count == 0)
        {
            throw new RecommendationException(
                "No listening history or library items are available yet. Import listening history or sync a server first.");
        }

        var type = (request.Type ?? "discover_weekly").Trim().ToLowerInvariant();
        if (type is "daily_mix" or "daily_mixes" or "daily-mixes")
        {
            var daily = _recommendations.DailyMixes(new DailyMixesRequest
            {
                History = history,
                MixCount = Math.Clamp(request.MixCount, 1, 5),
                TracksPerMix = Math.Clamp(request.TracksPerMix, 5, 50),
                Adventure = request.Adventure,
                GenreFilter = request.GenreFilter,
                FamiliarityMix = request.LibraryOnly ? 100 : (request.FamiliarityMix ?? settings.FamiliarityMix),
                LibraryOnly = request.LibraryOnly,
                UsePersonalization = settings.PersonalizationEnabled,
                LibraryTrackIds = libraryIds,
            });
            var dailyItems = daily.Items.Select(item => ToHubItem(item, serverItemMap)).ToList();
            var dailyInLib = dailyItems.Count(i => i.InLibrary);
            return new HubMixResponse
            {
                Type = "daily_mix",
                Model = daily.Model,
                Count = daily.Count,
                FamiliarityMix = daily.FamiliarityMix,
                InLibraryCount = dailyInLib,
                DiscoveryCount = dailyItems.Count - dailyInLib,
                MixNote = daily.MixNote,
                Items = dailyItems,
                Mixes = daily.Mixes.Select(mix => new HubDailyMixDto
                {
                    Name = mix.Name,
                    Cluster = mix.Cluster,
                    Items = mix.Items.Select(item => ToHubItem(item, serverItemMap)).ToList(),
                }).ToList(),
                Warnings = daily.Warnings,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var familiarity = request.FamiliarityMix ?? 20;
        var weekly = _recommendations.DiscoverWeekly(new DiscoverWeeklyRequest
        {
            History = history,
            Limit = Math.Clamp(request.Limit, 1, 100),
            Adventure = request.Adventure,
            GenreFilter = request.GenreFilter,
            ExcludeLibrary = !request.LibraryOnly && familiarity == 0,
            FamiliarityMix = request.LibraryOnly ? 100 : familiarity,
            UsePersonalization = settings.PersonalizationEnabled,
            LibraryTrackIds = libraryIds,
        });
        var weeklyItems = weekly.Items.Select(item => ToHubItem(item, serverItemMap)).ToList();
        var weeklyInLib = weeklyItems.Count(i => i.InLibrary);
        return new HubMixResponse
        {
            Type = "discover_weekly",
            Model = weekly.Model,
            Count = weekly.Count,
            FamiliarityMix = weekly.FamiliarityMix,
            InLibraryCount = weeklyInLib,
            DiscoveryCount = weeklyItems.Count - weeklyInLib,
            MixNote = weekly.MixNote,
            Items = weeklyItems,
            Warnings = weekly.Warnings,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };
    }

    public async Task<HubPlaylistBpmResponse> DetectPlaylistBpmAsync(
        string playlistId,
        string? serverId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            throw new RecommendationException("A playlist id is required.");
        }
        var playlist = _config.GetServerPlaylist(playlistId.Trim(), serverId)
                       ?? throw new RecommendationException($"Playlist '{playlistId}' was not found.", 404);
        var tracks = playlist.Tracks.Take(40).ToList();

        IReadOnlyDictionary<long, TrackRecord> catalogTracks = new Dictionary<long, TrackRecord>();
        if (_store.HasModel)
        {
            var ids = tracks.Where(t => t.TrackId is not null).Select(t => t.TrackId!.Value).Distinct().ToList();
            if (ids.Count > 0)
            {
                using var lease = _store.Acquire();
                catalogTracks = lease.Snapshot.GetTracksByIds(ids);
            }
        }

        var probes = new List<BpmTrackProbe>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            var tr = tracks[i];
            TrackRecord? cat = tr.TrackId is { } tid && catalogTracks.TryGetValue(tid, out var found) ? found : null;
            probes.Add(new BpmTrackProbe(
                i.ToString(CultureInfo.InvariantCulture),
                tr.TrackId,
                tr.ServerItemId,
                tr.RecordingMbid ?? cat?.RecordingMbid,
                tr.Isrc ?? cat?.Isrc,
                tr.Artist,
                tr.Title,
                cat?.Bpm,
                cat?.BpmConf));
        }

        var lookup = await _bpmLookup.ResolveBatchAsync(
            probes,
            null,
            _config.GetServerLibraryBpms(playlist.ServerId),
            _config.GetServerLibraryBpmsByItemId(playlist.ServerId),
            cancellationToken).ConfigureAwait(false);

        var trackDtos = new List<HubPlaylistTrackBpmDto>(tracks.Count);
        var resolvedBpms = new List<double>();
        for (var i = 0; i < tracks.Count; i++)
        {
            var tr = tracks[i];
            double? bpm = null;
            string? src = null;
            if (lookup.Outcomes.TryGetValue(i.ToString(CultureInfo.InvariantCulture), out var outcome)
                && outcome.Bpm is { } foundBpm)
            {
                bpm = Math.Round(foundBpm, 1);
                src = outcome.Source;
                resolvedBpms.Add(foundBpm);
            }
            trackDtos.Add(new HubPlaylistTrackBpmDto
            {
                ServerItemId = tr.ServerItemId,
                TrackId = tr.TrackId,
                Artist = tr.Artist,
                Title = tr.Title,
                Bpm = bpm,
                BpmSource = src,
            });
        }

        resolvedBpms.Sort();
        double? median = null;
        double? min = null;
        double? max = null;
        double? suggestedMin = null;
        double? suggestedMax = null;
        if (resolvedBpms.Count > 0)
        {
            min = Math.Round(resolvedBpms[0], 1);
            max = Math.Round(resolvedBpms[^1], 1);
            var mid = resolvedBpms.Count / 2;
            var rawMedian = resolvedBpms.Count % 2 == 1
                ? resolvedBpms[mid]
                : (resolvedBpms[mid - 1] + resolvedBpms[mid]) / 2.0;
            median = Math.Round(rawMedian, 1);
            suggestedMin = Math.Max(BpmMatcher.MinValidBpm, Math.Floor(rawMedian - 3.0));
            suggestedMax = Math.Min(BpmMatcher.MaxValidBpm, Math.Ceiling(rawMedian + 3.0));
        }

        return new HubPlaylistBpmResponse
        {
            PlaylistId = playlist.PlaylistId,
            PlaylistName = playlist.Name,
            TrackCount = playlist.Tracks.Count,
            ResolvedCount = resolvedBpms.Count,
            MedianBpm = median,
            MinBpm = min,
            MaxBpm = max,
            SuggestedMinBpm = suggestedMin,
            SuggestedMaxBpm = suggestedMax,
            Tracks = trackDtos,
        };
    }

    public async Task<HubPlaylistActionResponse> RunPlaylistActionAsync(
        string actionType,
        HubPlaylistActionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlaylistId))
        {
            throw new RecommendationException("A playlist id is required.");
        }
        var mode = string.IsNullOrWhiteSpace(request.Mode)
            ? "create_copy"
            : request.Mode.Trim().ToLowerInvariant();
        if (mode is not ("create_copy" or "update_existing"))
        {
            throw new RecommendationException("Mode must be 'create_copy' or 'update_existing'.");
        }
        var musicSource = string.IsNullOrWhiteSpace(request.MusicSource)
            ? "mix"
            : request.MusicSource.Trim().ToLowerInvariant();
        if (musicSource is not ("library_only" or "mix" or "new_only"))
        {
            throw new RecommendationException("musicSource must be 'library_only', 'mix', or 'new_only'.");
        }
        if (actionType == "running" && request.BpmMin is null && request.BpmMax is null)
        {
            throw new RecommendationException("Specify a target BPM or BPM range (e.g. 170 or 170-175).");
        }
        var bpmSpec = BpmFilterSpec.Create(request.BpmMin, request.BpmMax, request.IncludeHalfDoubleTime);

        var playlist = _config.GetServerPlaylist(request.PlaylistId.Trim(), request.ServerId)
                       ?? throw new RecommendationException($"Playlist '{request.PlaylistId}' was not found.", 404);
        var serverId = playlist.ServerId;
        var settings = _config.GetSettings();
        var plLibSnap = _config.GetServerLibrarySnapshot(serverId);
        var serverItemMap = plLibSnap.ServerItemIdsByTrackId;
        var librarySet = plLibSnap.TrackIdSet;

        var existing = playlist.Tracks.Select(track => new HubPlaylistActionTrackDto
        {
            ServerItemId = track.ServerItemId,
            TrackId = track.TrackId,
            RecordingMbid = track.RecordingMbid,
            Isrc = track.Isrc,
            Artist = track.Artist,
            Title = track.Title,
            Source = "existing",
            IsNew = false,
            InLibrary = true,
            WillDownload = false,
        }).ToList();

        var seedIds = playlist.Tracks
            .Where(t => t.TrackId is not null)
            .Select(t => t.TrackId!.Value)
            .Distinct()
            .ToList();
        var existingTrackIds = new HashSet<long>(seedIds);

        if (!_store.HasModel)
        {
            throw new ModelNotInstalledException(_store.InitialPath);
        }

        var libraryOnly = musicSource == "library_only";
        var excludeLibrary = musicSource == "new_only";
        var effectiveFamiliarity = libraryOnly
            ? 100
            : (excludeLibrary
                ? 0
                : (request.FamiliarityMix
                   ?? (actionType == "smart_shuffle" ? settings.SmartShuffleFamiliarityMix : settings.FamiliarityMix)));

        var warnings = new List<string>();
        BpmFilterSummaryDto? bpmSummary = null;
        var recItems = new List<RecommendationItem>();
        if (request.SelectedTrackIds is { Count: > 0 })
        {
            using var lease = _store.Acquire();
            var byId = lease.Snapshot.GetTracksByIds(request.SelectedTrackIds);
            var libBpms = _config.GetServerLibraryBpms(serverId);
            var cacheKeys = byId.Values.Select(t => BpmLookupService.BuildCacheKey(new BpmTrackProbe(
                t.TrackId.ToString(CultureInfo.InvariantCulture),
                t.TrackId,
                null,
                t.RecordingMbid,
                t.Isrc,
                t.ArtistName,
                t.Title,
                t.Bpm,
                t.BpmConf)));
            var cachedBpms = _config.GetCachedBpms(cacheKeys);

            foreach (var tid in request.SelectedTrackIds.Distinct())
            {
                if (!byId.TryGetValue(tid, out var t) || existingTrackIds.Contains(tid))
                {
                    continue;
                }
                double? resolvedBpm = null;
                string? bpmSrc = null;
                if (BpmMatcher.IsValidBpm(t.Bpm))
                {
                    resolvedBpm = t.Bpm;
                    bpmSrc = "bundle";
                }
                else if (libBpms.TryGetValue(t.TrackId, out var libBpm))
                {
                    resolvedBpm = libBpm;
                    bpmSrc = "library";
                }
                else if (cachedBpms.TryGetValue($"tid:{t.TrackId}", out var cached) && cached.Bpm is { } cbpm)
                {
                    resolvedBpm = cbpm;
                    bpmSrc = cached.Source;
                }
                string? matchKind = null;
                if (bpmSpec is not null && resolvedBpm is not null)
                {
                    var m = BpmMatcher.Match(resolvedBpm, bpmSpec);
                    matchKind = m.IsMatch ? m.MatchKind : null;
                }

                recItems.Add(new RecommendationItem
                {
                    TrackId = t.TrackId,
                    RecordingMbid = t.RecordingMbid,
                    Isrc = t.Isrc,
                    ArtistId = t.ArtistId,
                    ArtistName = t.ArtistName,
                    Title = t.Title,
                    ReleaseYear = t.ReleaseYear,
                    Popularity = t.Popularity,
                    Tags = t.Tags,
                    Score = 0.78,
                    MatchPercent = 78,
                    InLibrary = librarySet.Contains(t.TrackId),
                    Reason = "Selected addition",
                    Bpm = resolvedBpm is { } rb ? Math.Round(rb, 1) : null,
                    BpmSource = bpmSrc,
                    BpmMatchKind = matchKind,
                });
            }
        }
        else if (seedIds.Count > 0)
        {
            var requestedLimit = actionType == "smart_shuffle"
                ? Math.Clamp(request.Limit > 0 ? request.Limit : (int)Math.Ceiling(existing.Count / (double)Math.Clamp(request.InsertEvery, 1, 20)) + 4, 1, 120)
                : Math.Clamp(request.Limit, 1, 100);
            var extendReq = new PlaylistExtendRequest
            {
                Seeds = seedIds.Select(id => new SeedInput { TrackId = id }).ToList(),
                Limit = bpmSpec is not null
                    ? requestedLimit
                    : Math.Min(250, requestedLimit + existingTrackIds.Count + 10),
                Clusters = 3,
                Adventure = request.Adventure,
                GenreFilter = request.GenreFilter,
                LibraryOnly = libraryOnly,
                ExcludeLibrary = excludeLibrary,
                FamiliarityMix = effectiveFamiliarity,
                UsePersonalization = settings.PersonalizationEnabled,
                LibraryTrackIds = librarySet.ToList(),
                BpmMin = request.BpmMin,
                BpmMax = request.BpmMax,
                IncludeHalfDoubleTime = request.IncludeHalfDoubleTime,
            };

            RecommendationResponse ext;
            if (bpmSpec is not null)
            {
                ext = await _recommendations.PlaylistExtendWithBpmAsync(
                    extendReq,
                    _bpmLookup,
                    _config.GetServerLibraryBpms(serverId),
                    existingTrackIds,
                    cancellationToken).ConfigureAwait(false);
                bpmSummary = ext.BpmFilter;
            }
            else
            {
                ext = _recommendations.PlaylistExtend(extendReq);
            }

            warnings.AddRange(ext.Warnings);
            recItems = ext.Items
                .Where(item => !existingTrackIds.Contains(item.TrackId))
                .Take(requestedLimit)
                .ToList();
        }
        else
        {
            throw new RecommendationException(
                "None of the tracks in this playlist matched the current model yet.",
                400);
        }

        var bridgeConfigured = string.Equals(settings.DownloaderProvider, "melodybridge", StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrWhiteSpace(settings.DownloaderUrl);
        var addedLibrary = new List<HubPlaylistActionTrackDto>();
        var missing = new List<HubPlaylistActionTrackDto>();
        var proposedNew = new List<HubPlaylistActionTrackDto>();
        foreach (var item in recItems)
        {
            var mappedItemId = serverItemMap.GetValueOrDefault(item.TrackId);
            var inLibrary = mappedItemId is not null || librarySet.Contains(item.TrackId);
            var willDownload = !libraryOnly && !inLibrary && (request.PrefetchMissing || (bridgeConfigured && settings.AutoPrefetchMissing));
            var dto = new HubPlaylistActionTrackDto
            {
                ServerItemId = mappedItemId,
                TrackId = item.TrackId,
                RecordingMbid = item.RecordingMbid,
                Isrc = item.Isrc,
                Artist = item.ArtistName,
                Title = item.Title,
                Source = "recommendation",
                IsNew = true,
                InLibrary = inLibrary,
                WillDownload = willDownload,
                MatchScore = item.Score,
                MatchPercent = item.MatchPercent > 0 ? item.MatchPercent : ScoreCalibration.ToMatchPercent(item.Score),
                Reason = HumanizeReason(item.Reason, item.InLibrary),
                Bpm = item.Bpm,
                BpmSource = item.BpmSource,
                BpmMatchKind = item.BpmMatchKind,
            };
            proposedNew.Add(dto);
            if (mappedItemId is not null)
            {
                addedLibrary.Add(dto);
            }
            else
            {
                missing.Add(dto);
            }
        }

        List<HubPlaylistActionTrackDto> resultTracks;
        if (actionType == "smart_shuffle")
        {
            var shuffledOriginal = SmartShuffleService.Shuffle(
                existing.Select(t => new SmartShuffleTrack
                {
                    ServerId = t.ServerItemId,
                    TrackId = t.TrackId,
                    Title = t.Title,
                    Artist = t.Artist,
                    Source = "original",
                    InLibrary = true,
                }).ToList());
            var shuffledAdditions = (request.PreviewOnly ? proposedNew : addedLibrary).Select(t => new SmartShuffleTrack
            {
                ServerId = !string.IsNullOrWhiteSpace(t.ServerItemId) ? t.ServerItemId : $"preview-{t.TrackId}",
                TrackId = t.TrackId,
                Title = t.Title,
                Artist = t.Artist,
                Source = "recommendation",
                InLibrary = t.InLibrary,
            }).ToList();
            var mixed = SmartShuffleService.Interleave(
                shuffledOriginal,
                shuffledAdditions,
                Math.Clamp(request.InsertEvery, 1, 20));
            var lookupTracks = request.PreviewOnly
                ? existing.Concat(proposedNew)
                : existing.Concat(addedLibrary);
            var byServerId = lookupTracks
                .GroupBy(
                    t => !string.IsNullOrWhiteSpace(t.ServerItemId) ? t.ServerItemId! : $"preview-{t.TrackId}",
                    StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            resultTracks = mixed.Select(m =>
                m.ServerId is not null && byServerId.TryGetValue(m.ServerId, out var full)
                    ? full
                    : new HubPlaylistActionTrackDto
                    {
                        ServerItemId = m.ServerId,
                        TrackId = m.TrackId,
                        Artist = m.Artist,
                        Title = m.Title,
                        Source = m.Source == "recommendation" ? "recommendation" : "existing",
                        IsNew = m.Source == "recommendation",
                        InLibrary = m.InLibrary,
                    }).ToList();
        }
        else
        {
            resultTracks = request.PreviewOnly
                ? existing.Concat(proposedNew).ToList()
                : existing.Concat(addedLibrary).ToList();
        }

        var defaultSuffix = actionType switch
        {
            "running" => bpmSpec is not null ? bpmSpec.RangeLabel : "Running BPM",
            "smart_shuffle" => bpmSpec is not null ? $"Smart Shuffle · {bpmSpec.RangeLabel}" : "Smart Shuffle",
            _ => bpmSpec is not null ? $"Extended · {bpmSpec.RangeLabel}" : "Extended",
        };
        var targetName = mode == "create_copy"
            ? (!string.IsNullOrWhiteSpace(request.TargetName) ? request.TargetName.Trim() : $"{playlist.Name} ({defaultSuffix})")
            : playlist.Name;

        if (request.PreviewOnly)
        {
            return new HubPlaylistActionResponse
            {
                Ok = true,
                ServerId = serverId,
                ActionType = actionType,
                Mode = mode,
                PreviewOnly = true,
                OriginalPlaylistId = playlist.PlaylistId,
                OriginalPlaylistName = playlist.Name,
                TargetPlaylistId = mode == "update_existing" ? playlist.PlaylistId : string.Empty,
                TargetPlaylistName = targetName,
                OriginalCount = existing.Count,
                NewCount = proposedNew.Count,
                InLibraryNewCount = addedLibrary.Count,
                MissingNewCount = missing.Count,
                ExistingTracks = existing,
                AddedTracks = addedLibrary,
                MissingTracks = missing,
                ProposedNewTracks = proposedNew,
                ResultTracks = resultTracks,
                BpmFilter = bpmSummary,
                Warnings = warnings,
            };
        }

        var snapshotId = Guid.NewGuid().ToString("N");
        var targetPlaylistId = mode == "create_copy"
            ? $"mb-{snapshotId[..12]}"
            : playlist.PlaylistId;

        var previousStored = playlist.Tracks.ToList();
        var newStored = resultTracks
            .Where(t => !string.IsNullOrWhiteSpace(t.ServerItemId))
            .Select(t => new StoredPlaylistTrack(
                t.ServerItemId!, t.TrackId, t.RecordingMbid, t.Isrc, t.Artist, t.Title))
            .ToList();

        var snapshot = new PlaylistSnapshotRecord
        {
            SnapshotId = snapshotId,
            ServerId = serverId,
            ActionType = actionType,
            Mode = mode,
            SourcePlaylistId = playlist.PlaylistId,
            SourcePlaylistName = playlist.Name,
            TargetPlaylistId = targetPlaylistId,
            TargetPlaylistName = targetName,
            PreviousTracksJson = JsonSerializer.Serialize(previousStored, JsonOptions),
            NewTracksJson = JsonSerializer.Serialize(newStored, JsonOptions),
            Undone = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _config.SavePlaylistSnapshot(snapshot);

        var pendingActionType = mode == "create_copy" ? "create_playlist" : "replace_playlist_tracks";
        var actionPayload = mode == "create_copy"
            ? (object)new
            {
                snapshotId,
                sourcePlaylistId = playlist.PlaylistId,
                name = targetName,
                trackIds = newStored.Select(t => t.ServerItemId).ToList(),
                tracks = newStored,
            }
            : new
            {
                snapshotId,
                playlistId = playlist.PlaylistId,
                name = targetName,
                trackIds = newStored.Select(t => t.ServerItemId).ToList(),
                tracks = newStored,
            };
        var pendingActionId = _config.QueuePluginAction(serverId, snapshotId, pendingActionType, actionPayload);

        _config.UpsertServerPlaylist(new StoredPlaylistDetail(
            serverId, targetPlaylistId, targetName, DateTimeOffset.UtcNow, newStored));

        var jobIds = new List<string>();
        if (!libraryOnly && request.PrefetchMissing)
        {
            var dailyLimit = Math.Max(0, settings.AutoPrefetchDailyLimit);
            var usedToday = _config.CountPrefetchJobsSince(StartOfTodayUtc());
            foreach (var miss in missing)
            {
                if (usedToday >= dailyLimit || miss.TrackId is null)
                {
                    break;
                }
                var job = _downloads.Enqueue(new DownloadRequest
                {
                    RecordingMbid = miss.RecordingMbid,
                    Isrc = miss.Isrc,
                    Artist = miss.Artist,
                    Title = miss.Title,
                    Format = settings.DownloadFormat,
                    Target = "library",
                    TargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
                        ? "downloads"
                        : settings.DownloadTargetPlaylist,
                }, miss.TrackId, "smart_shuffle", serverId);
                jobIds.Add(job.Id);
                usedToday++;
            }
        }

        return new HubPlaylistActionResponse
        {
            Ok = true,
            SnapshotId = snapshotId,
            PendingActionId = pendingActionId,
            ServerId = serverId,
            ActionType = actionType,
            Mode = mode,
            PreviewOnly = false,
            OriginalPlaylistId = playlist.PlaylistId,
            OriginalPlaylistName = playlist.Name,
            TargetPlaylistId = targetPlaylistId,
            TargetPlaylistName = targetName,
            OriginalCount = existing.Count,
            NewCount = proposedNew.Count,
            InLibraryNewCount = addedLibrary.Count,
            MissingNewCount = missing.Count,
            DownloadsQueued = jobIds.Count,
            DownloadJobIds = jobIds,
            ExistingTracks = existing,
            AddedTracks = addedLibrary,
            MissingTracks = missing,
            ProposedNewTracks = proposedNew,
            ResultTracks = resultTracks,
            BpmFilter = bpmSummary,
            Warnings = warnings,
        };
    }

    public HubUndoResponse UndoPlaylistAction(string snapshotId)
    {
        var snapshot = _config.GetPlaylistSnapshot(snapshotId)
                       ?? throw new RecommendationException("Snapshot not found.", 404);
        if (snapshot.Undone)
        {
            throw new RecommendationException("This playlist change was already undone.", 409);
        }

        List<StoredPlaylistTrack> previousTracks;
        try
        {
            previousTracks = JsonSerializer.Deserialize<List<StoredPlaylistTrack>>(
                snapshot.PreviousTracksJson, JsonOptions) ?? new List<StoredPlaylistTrack>();
        }
        catch (JsonException)
        {
            previousTracks = new List<StoredPlaylistTrack>();
        }

        if (!_config.MarkPlaylistSnapshotUndone(snapshotId))
        {
            throw new RecommendationException("This playlist change was already undone.", 409);
        }

        var cancelledCount = _config.CancelPendingActionsForSnapshot(snapshotId);
        var pendingActionId = string.Empty;
        string message;

        if (snapshot.Mode == "create_copy")
        {
            if (!string.IsNullOrWhiteSpace(snapshot.TargetPlaylistId))
            {
                _config.DeleteServerPlaylist(snapshot.ServerId, snapshot.TargetPlaylistId);
            }

            if (cancelledCount > 0)
            {
                message = $"Cancelled pending creation of '{snapshot.TargetPlaylistName}'.";
            }
            else if (!string.IsNullOrWhiteSpace(snapshot.TargetPlaylistId)
                     && !snapshot.TargetPlaylistId.StartsWith("mb-", StringComparison.Ordinal))
            {
                pendingActionId = _config.QueuePluginAction(
                    snapshot.ServerId,
                    snapshot.SnapshotId,
                    "delete_playlist",
                    new
                    {
                        snapshotId = snapshot.SnapshotId,
                        playlistId = snapshot.TargetPlaylistId,
                        name = snapshot.TargetPlaylistName,
                    });
                message = $"Queued removal of '{snapshot.TargetPlaylistName}'.";
            }
            else
            {
                message = $"Marked '{snapshot.TargetPlaylistName}' for removal once creation finishes.";
            }
        }
        else
        {
            _config.UpsertServerPlaylist(new StoredPlaylistDetail(
                snapshot.ServerId,
                snapshot.SourcePlaylistId,
                snapshot.SourcePlaylistName,
                DateTimeOffset.UtcNow,
                previousTracks));

            if (cancelledCount > 0)
            {
                message = $"Cancelled pending update to '{snapshot.SourcePlaylistName}'.";
            }
            else
            {
                pendingActionId = _config.QueuePluginAction(
                    snapshot.ServerId,
                    snapshot.SnapshotId,
                    "replace_playlist_tracks",
                    new
                    {
                        snapshotId = snapshot.SnapshotId,
                        playlistId = snapshot.SourcePlaylistId,
                        name = snapshot.SourcePlaylistName,
                        trackIds = previousTracks.Select(t => t.ServerItemId).ToList(),
                        tracks = previousTracks,
                    });
                message = $"Queued restore of '{snapshot.SourcePlaylistName}' ({previousTracks.Count} tracks).";
            }
        }

        return new HubUndoResponse
        {
            Ok = true,
            SnapshotId = snapshot.SnapshotId,
            PendingActionId = pendingActionId,
            Undone = true,
            Message = message,
        };
    }

    private List<HistoryInput> BuildHistoryInputs(string? userId, int limit)
    {
        var eligible = _config.ListListeningEvents(limit * 4)
            .Where(item => string.IsNullOrWhiteSpace(userId)
                           || string.IsNullOrWhiteSpace(item.ServerUserId)
                           || string.Equals(item.ServerUserId, userId, StringComparison.OrdinalIgnoreCase))
            .Where(item => item.EventType is not ListeningEventTypes.EarlySkip)
            .ToList();

        // Prefer events already mapped to a bundle TrackId so Personal Mixes
        // do not waste history slots on unmapped metadata rows.
        var ordered = eligible
            .Where(item => item.TrackId is not null)
            .Concat(eligible.Where(item => item.TrackId is null))
            .Take(limit)
            .Select(item => new HistoryInput
            {
                TrackId = item.TrackId,
                Mbid = item.TrackMbid,
                Artist = item.Artist,
                Title = item.Title,
                PlayedAt = item.StartedAt,
            })
            .ToList();

        if (ordered.Count == 0)
        {
            foreach (var favTrackId in _config.GetFavoriteTrackIds().Take(limit))
            {
                ordered.Add(new HistoryInput { TrackId = favTrackId });
            }
        }
        return ordered;
    }

    private List<ActivityTrackEntry> EnqueueMissingPrefetch(
        IReadOnlyList<RecommendationItem> items,
        int maxCount,
        string source,
        string? serverId = null)
    {
        var queued = new List<ActivityTrackEntry>();
        var settings = _config.GetSettings();
        if (!settings.AutoPrefetchMissing
            || string.IsNullOrWhiteSpace(settings.DownloaderProvider)
            || string.Equals(settings.DownloaderProvider, "none", StringComparison.OrdinalIgnoreCase))
        {
            return queued;
        }
        var dailyLimit = Math.Max(0, settings.AutoPrefetchDailyLimit);
        var usedToday = _config.CountPrefetchJobsSince(StartOfTodayUtc());
        var cap = Math.Min(Math.Clamp(maxCount, 0, 50), Math.Max(0, dailyLimit - usedToday));
        foreach (var item in items)
        {
            if (queued.Count >= cap)
            {
                break;
            }
            if (item.InLibrary)
            {
                continue;
            }
            if (_config.HasRecentDownloadJob(item.TrackId, item.RecordingMbid, item.ArtistName, item.Title))
            {
                continue;
            }
            _downloads.Enqueue(new DownloadRequest
            {
                RecordingMbid = item.RecordingMbid,
                Isrc = item.Isrc,
                Artist = item.ArtistName,
                Title = item.Title,
                Format = settings.DownloadFormat,
                Target = "discovery",
                TargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
                    ? "downloads"
                    : settings.DownloadTargetPlaylist,
            }, item.TrackId, source, serverId);
            queued.Add(new ActivityTrackEntry(
                item.TrackId,
                item.ArtistName,
                item.Title,
                "queued",
                "Queued to MelodyBridge for upcoming queues",
                null));
        }
        return queued;
    }

    private static HubRecommendItemDto ToHubItem(
        RecommendationItem item,
        IReadOnlyDictionary<long, string> serverItemMap)
    {
        serverItemMap.TryGetValue(item.TrackId, out var serverItemId);
        var inLibrary = item.InLibrary || serverItemId is not null;
        return new HubRecommendItemDto
        {
            TrackId = item.TrackId,
            ServerItemId = serverItemId,
            RecordingMbid = item.RecordingMbid,
            Isrc = item.Isrc,
            ArtistId = item.ArtistId,
            ArtistName = item.ArtistName,
            Title = item.Title,
            ReleaseYear = item.ReleaseYear,
            Popularity = item.Popularity,
            Tags = item.Tags,
            Score = item.Score,
            MatchPercent = item.MatchPercent > 0 ? item.MatchPercent : ScoreCalibration.ToMatchPercent(item.Score),
            InLibrary = inLibrary,
            Reason = HumanizeReason(item.Reason, inLibrary),
        };
    }

    internal static string HumanizeReason(string? reason, bool inLibrary)
    {
        var raw = (reason ?? string.Empty).Trim();
        if (raw.StartsWith("cluster", StringComparison.OrdinalIgnoreCase))
        {
            return inLibrary ? "Fits this playlist and is in your library" : "Fits this playlist vibe";
        }
        return raw switch
        {
            "" or "radio" => inLibrary ? "Similar sound in your library" : "Similar vibe",
            "known" => "Familiar favorite",
            "new" => "Fresh discovery",
            _ => raw,
        };
    }

    private static DateTimeOffset StartOfTodayUtc()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
    }

    public HubPluginConfigResponse GetPluginConfig(string serverId)
    {
        _config.TouchServerLastSeen(serverId);
        var settings = _config.GetSettings();
        var bridgeConfigured = string.Equals(settings.DownloaderProvider, "melodybridge", StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrWhiteSpace(settings.DownloaderUrl);
        return new HubPluginConfigResponse
        {
            ServerId = serverId,
            SmartQueueEnabled = settings.SmartQueueEnabled,
            SmartQueueTriggerPercent = Math.Clamp(settings.SmartQueueTriggerPercent, 10, 95),
            SmartQueueBatchSize = Math.Clamp(settings.SmartQueueBatchSize, 1, 15),
            SmartQueueFamiliarityMix = Math.Clamp(settings.SmartQueueFamiliarityMix, 0, 100),
            SmartShuffleLiveEnabled = settings.SmartShuffleLiveEnabled,
            SmartShuffleInsertInterval = Math.Clamp(settings.SmartShuffleInsertEvery, 1, 20),
            SmartShuffleFamiliarityMix = Math.Clamp(settings.SmartShuffleFamiliarityMix, 0, 100),
            PersonalizationEnabled = settings.PersonalizationEnabled,
            AutoDownloadMissingEnabled = bridgeConfigured && settings.AutoPrefetchMissing,
            AutoDownloadDailyLimit = Math.Max(0, settings.AutoPrefetchDailyLimit),
            PollIntervalSeconds = 60,
        };
    }

    public async Task<HubDownloadActivityResponse> GetDownloadActivityAsync(CancellationToken cancellationToken = default)
    {
        var settings = _config.GetSettings();
        var provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();
        if (provider != "melodybridge" || string.IsNullOrWhiteSpace(settings.DownloaderUrl))
        {
            return new HubDownloadActivityResponse
            {
                Configured = false,
                Reachable = false,
            };
        }

        var now = DateTimeOffset.UtcNow;
        var warnings = new List<HubDiagnosticWarningDto>();
        var reachable = true;

        var recent = _config.ListRecentDownloadRequests(50);
        var remoteIds = recent
            .Where(r => !string.IsNullOrWhiteSpace(r.RemoteJobId))
            .Select(r => r.RemoteJobId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        try
        {
            var client = _downloaders.CreateMelodyBridge(settings);
            if (client is null)
            {
                return new HubDownloadActivityResponse { Configured = false, Reachable = false };
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));

            var bridgeStatus = await client.GetDownloadsStatusAsync(
                remoteIds.Count > 0 ? remoteIds : null,
                limit: 50,
                timeout.Token);

            if (bridgeStatus is null)
            {
                reachable = false;
                warnings.Add(new HubDiagnosticWarningDto
                {
                    Code = "melodybridge_unreachable",
                    Severity = "warning",
                    Message = "MelodyBridge did not return download status. Check that MelodyBridge is running.",
                    Count = 1,
                });
            }
            else if (bridgeStatus.Items.Count > 0)
            {
                var byRemoteId = recent
                    .Where(r => !string.IsNullOrWhiteSpace(r.RemoteJobId))
                    .GroupBy(r => r.RemoteJobId!, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                foreach (var remote in bridgeStatus.Items)
                {
                    if (!byRemoteId.TryGetValue(remote.JobId, out var local))
                    {
                        continue;
                    }
                    var normStatus = (remote.Status ?? "queued").Trim().ToLowerInvariant() switch
                    {
                        "completed" or "done" or "success" => "completed",
                        "failed" or "error" => "failed",
                        "downloading" or "running" => "downloading",
                        _ => "queued",
                    };
                    var completedAt = normStatus == "completed"
                        ? (remote.CompletedAt ?? local.CompletedAt ?? now)
                        : local.CompletedAt;
                    _config.UpdateDownloadRequestProgress(
                        local.Id,
                        remote.JobId,
                        normStatus,
                        remote.Error,
                        remote.ProgressPercent,
                        completedAt);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            reachable = false;
            warnings.Add(new HubDiagnosticWarningDto
            {
                Code = "melodybridge_unreachable",
                Severity = "warning",
                Message = $"Cannot reach MelodyBridge ({ex.Message}). Check your MelodyBridge URL in Settings.",
                Count = 1,
            });
        }

        _config.MarkAppearedDownloadRequests(now);
        var refreshed = _config.ListRecentDownloadRequests(50);
        var servers = _config.ListRegisteredServers();
        var hasConnectedServer = servers.Any(s => s.IsConnected);

        var items = new List<HubDownloadActivityItemDto>(refreshed.Count);
        var missingInLibraryCount = 0;
        var waitingForLibraryCount = 0;
        var failedRecentCount = 0;
        string? latestError = null;

        foreach (var req in refreshed)
        {
            var isCompleted = string.Equals(req.BridgeStatus, "completed", StringComparison.OrdinalIgnoreCase);
            var notAppeared = isCompleted && req.AppearedInLibraryAt is null;
            var overdue = notAppeared && hasConnectedServer && req.CompletedAt is { } completedAt
                          && (now - completedAt) > TimeSpan.FromMinutes(3);
            if (overdue)
            {
                missingInLibraryCount++;
            }
            else if (notAppeared && hasConnectedServer)
            {
                waitingForLibraryCount++;
            }

            if (string.Equals(req.BridgeStatus, "failed", StringComparison.OrdinalIgnoreCase)
                && req.RequestedAt >= now.AddHours(-24))
            {
                failedRecentCount++;
                latestError ??= req.BridgeError;
            }

            items.Add(new HubDownloadActivityItemDto
            {
                Id = req.Id,
                ServerId = req.ServerId,
                TrackId = req.TrackId,
                TrackMbid = req.TrackMbid,
                Artist = req.Artist,
                Title = req.Title,
                TargetPlaylist = req.TargetPlaylist,
                Status = req.BridgeStatus,
                ProgressPercent = req.ProgressPercent,
                Error = req.BridgeError,
                RequestedAt = req.RequestedAt,
                CompletedAt = req.CompletedAt,
                AppearedInLibraryAt = req.AppearedInLibraryAt,
                MissingInLibrary = overdue,
            });
        }

        if (missingInLibraryCount > 0)
        {
            warnings.Add(new HubDiagnosticWarningDto
            {
                Code = "missing_in_library",
                Severity = "warning",
                Count = missingInLibraryCount,
                Message = $"{missingInLibraryCount} downloaded {(missingInLibraryCount == 1 ? "track has" : "tracks have")} not appeared in Jellyfin/Navidrome yet. Make sure your MelodyBridge Downloads folder is added as a music library folder and scanned.",
            });
        }

        if (failedRecentCount > 0)
        {
            var errDetail = string.IsNullOrWhiteSpace(latestError) ? string.Empty : $" Latest error: {latestError}";
            warnings.Add(new HubDiagnosticWarningDto
            {
                Code = "downloads_failed",
                Severity = "error",
                Count = failedRecentCount,
                Message = $"{failedRecentCount} recent download {(failedRecentCount == 1 ? "request" : "requests")} failed in MelodyBridge.{errDetail}",
            });
        }

        var queuedCount = items.Count(i => i.Status == "queued");
        var downloadingCount = items.Count(i => i.Status == "downloading");
        var completedCount = items.Count(i => i.Status == "completed");
        var failedCount = items.Count(i => i.Status == "failed");

        return new HubDownloadActivityResponse
        {
            Configured = true,
            Reachable = reachable,
            ActiveCount = queuedCount + downloadingCount,
            QueuedCount = queuedCount,
            DownloadingCount = downloadingCount,
            CompletedCount = completedCount,
            FailedCount = failedCount,
            WaitingForLibraryCount = waitingForLibraryCount,
            MissingInLibraryCount = missingInLibraryCount,
            Warnings = warnings,
            Items = items,
        };
    }
}
