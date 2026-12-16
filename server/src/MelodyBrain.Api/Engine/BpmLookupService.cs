using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using MelodyBrain.Api.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.Api.Engine;

public sealed class BpmLookupOptions
{
    public string AcousticBrainzBaseUrl { get; set; } = "https://acousticbrainz.org";
    public string DeezerBaseUrl { get; set; } = "https://api.deezer.com";
    public int MaxScanCandidates { get; set; } = 240;
    public int LookupBudgetSeconds { get; set; } = 25;
    public int MaxDeezerConcurrency { get; set; } = 4;
    public bool EnableExternalLookups { get; set; } = true;
}

public sealed record BpmTrackProbe(
    string ProbeKey,
    long? TrackId,
    string? ServerItemId,
    string? RecordingMbid,
    string? Isrc,
    string Artist,
    string Title,
    double? BundleBpm = null,
    double? BundleBpmConf = null);

public sealed record BpmLookupOutcome(
    double? Bpm,
    string Source,
    double? Confidence,
    bool FromCache);

public sealed record BpmBatchLookupResult(
    IReadOnlyDictionary<string, BpmLookupOutcome> Outcomes,
    int CacheHits);

public sealed class BpmLookupService
{
    private static readonly Regex DisallowedVariantRegex = new(
        @"\b(slowed|sped\s*up|speed\s*up|nightcore|acoustic|karaoke|instrumental|cover|tribute|remix|live|lofi|lo-fi|8d)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppConfigStore _config;
    private readonly BpmLookupOptions _options;
    private readonly ILogger<BpmLookupService>? _logger;

    public BpmLookupService(
        IHttpClientFactory httpClientFactory,
        AppConfigStore config,
        BpmLookupOptions? options = null,
        ILogger<BpmLookupService>? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _options = options ?? new BpmLookupOptions();
        _logger = logger;
    }

    public BpmLookupOptions Options => _options;

    public async Task<BpmBatchLookupResult> ResolveBatchAsync(
        IReadOnlyList<BpmTrackProbe> probes,
        BpmFilterSpec? targetFilter = null,
        IReadOnlyDictionary<long, double>? serverLibraryBpms = null,
        IReadOnlyDictionary<string, double>? serverItemBpms = null,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new Dictionary<string, BpmLookupOutcome>(StringComparer.Ordinal);
        if (probes.Count == 0)
        {
            return new BpmBatchLookupResult(outcomes, 0);
        }

        var cacheKeyByProbe = new Dictionary<string, string>(probes.Count, StringComparer.Ordinal);
        var needCacheCheck = new List<BpmTrackProbe>();

        foreach (var probe in probes)
        {
            if (BpmMatcher.IsValidBpm(probe.BundleBpm))
            {
                outcomes[probe.ProbeKey] = new BpmLookupOutcome(
                    probe.BundleBpm, "bundle", probe.BundleBpmConf ?? 0.9, FromCache: false);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(probe.ServerItemId)
                && serverItemBpms is not null
                && serverItemBpms.TryGetValue(probe.ServerItemId, out var itemBpm)
                && BpmMatcher.IsValidBpm(itemBpm))
            {
                outcomes[probe.ProbeKey] = new BpmLookupOutcome(itemBpm, "library", 1.0, FromCache: false);
                continue;
            }

            if (probe.TrackId is { } tid
                && serverLibraryBpms is not null
                && serverLibraryBpms.TryGetValue(tid, out var libBpm)
                && BpmMatcher.IsValidBpm(libBpm))
            {
                outcomes[probe.ProbeKey] = new BpmLookupOutcome(libBpm, "library", 1.0, FromCache: false);
                continue;
            }

            var key = BuildCacheKey(probe);
            cacheKeyByProbe[probe.ProbeKey] = key;
            needCacheCheck.Add(probe);
        }

        if (needCacheCheck.Count == 0)
        {
            return new BpmBatchLookupResult(outcomes, 0);
        }

        var cached = _config.GetCachedBpms(cacheKeyByProbe.Values);
        var cacheHits = 0;
        var unresolved = new List<BpmTrackProbe>();
        var abOctaveCandidates = new Dictionary<string, (double Bpm, double Confidence)>(StringComparer.Ordinal);
        var abHandled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var probe in needCacheCheck)
        {
            var key = cacheKeyByProbe[probe.ProbeKey];
            if (cached.TryGetValue(key, out var entry))
            {
                cacheHits++;
                if (entry.Bpm is { } cachedBpm && BpmMatcher.IsValidBpm(cachedBpm))
                {
                    if (targetFilter is not null
                        && !targetFilter.IncludeHalfDoubleTime
                        && string.Equals(entry.Source, "acousticbrainz", StringComparison.OrdinalIgnoreCase)
                        && BpmMatcher.IsHalfTimeOctaveCandidate(cachedBpm, targetFilter))
                    {
                        // Re-check against Deezer without re-querying AcousticBrainz.
                        abOctaveCandidates[probe.ProbeKey] = (cachedBpm, entry.Confidence ?? 0.8);
                        abHandled.Add(probe.ProbeKey);
                        unresolved.Add(probe);
                        continue;
                    }

                    outcomes[probe.ProbeKey] = new BpmLookupOutcome(
                        cachedBpm, entry.Source, entry.Confidence, FromCache: true);
                    continue;
                }

                outcomes[probe.ProbeKey] = new BpmLookupOutcome(
                    null, entry.Source, null, FromCache: true);
                continue;
            }
            unresolved.Add(probe);
        }

        if (unresolved.Count == 0 || !_options.EnableExternalLookups)
        {
            return new BpmBatchLookupResult(outcomes, cacheHits);
        }

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.LookupBudgetSeconds > 0)
        {
            budgetCts.CancelAfter(TimeSpan.FromSeconds(_options.LookupBudgetSeconds));
        }
        var ct = budgetCts.Token;

        var client = _httpClientFactory.CreateClient("BpmLookup");
        var toCache = new ConcurrentBag<BpmCacheEntry>();
        var transientFailures = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        // Step 4: AcousticBrainz batch lookup (25 MBIDs per call)
        var mbidProbes = unresolved
            .Where(p => !abHandled.Contains(p.ProbeKey) && !string.IsNullOrWhiteSpace(p.RecordingMbid))
            .ToList();

        foreach (var chunk in mbidProbes.Chunk(25))
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            var abResult = await QueryAcousticBrainzBatchAsync(client, chunk, ct).ConfigureAwait(false);
            if (abResult.TransientError)
            {
                foreach (var p in chunk)
                {
                    transientFailures[p.ProbeKey] = true;
                }
                continue;
            }
            foreach (var p in chunk)
            {
                var mbid = p.RecordingMbid!.Trim().ToLowerInvariant();
                if (!abResult.BpmsByMbid.TryGetValue(mbid, out var hit))
                {
                    continue;
                }
                if (targetFilter is not null
                    && !targetFilter.IncludeHalfDoubleTime
                    && BpmMatcher.IsHalfTimeOctaveCandidate(hit.Bpm, targetFilter))
                {
                    abOctaveCandidates[p.ProbeKey] = hit;
                    continue;
                }

                outcomes[p.ProbeKey] = new BpmLookupOutcome(hit.Bpm, "acousticbrainz", hit.Confidence, FromCache: false);
                abHandled.Add(p.ProbeKey);
                toCache.Add(MakeCacheEntry(cacheKeyByProbe[p.ProbeKey], p, hit.Bpm, "acousticbrainz", hit.Confidence));
            }
        }

        // Step 5: Deezer ISRC / strict artist+title lookup
        var deezerQueue = unresolved.Where(p => !abHandled.Contains(p.ProbeKey)).ToList();
        using var gate = new SemaphoreSlim(Math.Max(1, _options.MaxDeezerConcurrency));
        var deezerResolved = new ConcurrentDictionary<string, BpmLookupOutcome>(StringComparer.Ordinal);

        var tasks = deezerQueue.Select(async probe =>
        {
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                transientFailures[probe.ProbeKey] = true;
                return;
            }
            try
            {
                if (ct.IsCancellationRequested)
                {
                    transientFailures[probe.ProbeKey] = true;
                    return;
                }

                var dz = await QueryDeezerTrackAsync(client, probe, ct).ConfigureAwait(false);
                if (dz.TransientError)
                {
                    transientFailures[probe.ProbeKey] = true;
                }

                if (abOctaveCandidates.TryGetValue(probe.ProbeKey, out var abOctave))
                {
                    if (dz.Bpm is { } dzBpm
                        && Math.Abs(dzBpm - abOctave.Bpm * 2.0) / (abOctave.Bpm * 2.0) <= 0.04)
                    {
                        deezerResolved[probe.ProbeKey] = new BpmLookupOutcome(dzBpm, dz.Source, dz.Confidence, FromCache: false);
                        toCache.Add(MakeCacheEntry(cacheKeyByProbe[probe.ProbeKey], probe, dzBpm, dz.Source, dz.Confidence));
                    }
                    else
                    {
                        deezerResolved[probe.ProbeKey] = new BpmLookupOutcome(abOctave.Bpm, "acousticbrainz", abOctave.Confidence, FromCache: false);
                        toCache.Add(MakeCacheEntry(cacheKeyByProbe[probe.ProbeKey], probe, abOctave.Bpm, "acousticbrainz", abOctave.Confidence));
                    }
                    return;
                }

                if (dz.Bpm is { } foundBpm)
                {
                    deezerResolved[probe.ProbeKey] = new BpmLookupOutcome(foundBpm, dz.Source, dz.Confidence, FromCache: false);
                    toCache.Add(MakeCacheEntry(cacheKeyByProbe[probe.ProbeKey], probe, foundBpm, dz.Source, dz.Confidence));
                }
                else if (!dz.TransientError && !transientFailures.ContainsKey(probe.ProbeKey))
                {
                    deezerResolved[probe.ProbeKey] = new BpmLookupOutcome(null, "not_found", null, FromCache: false);
                    toCache.Add(MakeCacheEntry(cacheKeyByProbe[probe.ProbeKey], probe, null, "not_found", null));
                }
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var kv in deezerResolved)
        {
            outcomes[kv.Key] = kv.Value;
        }
        foreach (var kv in abOctaveCandidates)
        {
            if (!outcomes.ContainsKey(kv.Key))
            {
                outcomes[kv.Key] = new BpmLookupOutcome(kv.Value.Bpm, "acousticbrainz", kv.Value.Confidence, FromCache: false);
            }
        }

        if (!toCache.IsEmpty)
        {
            try
            {
                _config.UpsertCachedBpms(toCache);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to persist {Count} BPM cache entries", toCache.Count);
            }
        }

        return new BpmBatchLookupResult(outcomes, cacheHits);
    }

    public static string BuildCacheKey(BpmTrackProbe probe)
    {
        if (probe.TrackId is { } tid)
        {
            return $"tid:{tid}";
        }
        if (!string.IsNullOrWhiteSpace(probe.RecordingMbid))
        {
            return $"mbid:{probe.RecordingMbid.Trim().ToLowerInvariant()}";
        }
        if (!string.IsNullOrWhiteSpace(probe.Isrc))
        {
            return $"isrc:{probe.Isrc.Trim().ToUpperInvariant()}";
        }
        return $"meta:{TextNormalizer.PrimaryArtistKey(probe.Artist)}|{TextNormalizer.Normalize(probe.Title)}";
    }

    public static bool IsStrictDeezerMatch(
        string expectedArtistRaw,
        string expectedTitleRaw,
        string? candidateArtistRaw,
        string? candidateTitleRaw)
    {
        if (string.IsNullOrWhiteSpace(candidateArtistRaw) || string.IsNullOrWhiteSpace(candidateTitleRaw))
        {
            return false;
        }

        var expectedArtist = TextNormalizer.PrimaryArtistKey(expectedArtistRaw);
        var actualArtist = TextNormalizer.PrimaryArtistKey(candidateArtistRaw);
        if (expectedArtist.Length == 0 || actualArtist.Length == 0)
        {
            return false;
        }

        var artistMatch = string.Equals(expectedArtist, actualArtist, StringComparison.Ordinal)
                          || (expectedArtist.Length >= 4 && actualArtist.Length >= 4
                              && (actualArtist.Contains(expectedArtist, StringComparison.Ordinal)
                                  || expectedArtist.Contains(actualArtist, StringComparison.Ordinal)))
                          || (expectedArtist.Length >= 6 && actualArtist.Length >= 6
                              && TextNormalizer.EditDistance(expectedArtist, actualArtist, 1) <= 1);
        if (!artistMatch)
        {
            return false;
        }

        var expectedTitle = TextNormalizer.Normalize(expectedTitleRaw);
        var actualTitle = TextNormalizer.Normalize(candidateTitleRaw);
        if (expectedTitle.Length == 0 || actualTitle.Length == 0)
        {
            return false;
        }
        if (!string.Equals(expectedTitle, actualTitle, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedVariants = ExtractVariantTokens(expectedTitleRaw);
        var actualVariants = ExtractVariantTokens(candidateTitleRaw);
        foreach (var variant in actualVariants)
        {
            if (!expectedVariants.Contains(variant))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string> ExtractVariantTokens(string? rawTitle)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return set;
        }
        foreach (Match match in DisallowedVariantRegex.Matches(rawTitle))
        {
            var token = Regex.Replace(match.Value.ToLowerInvariant(), @"[\s-]+", string.Empty);
            set.Add(token);
        }
        return set;
    }

    private static BpmCacheEntry MakeCacheEntry(
        string key,
        BpmTrackProbe probe,
        double? bpm,
        string source,
        double? confidence) =>
        new(
            key,
            probe.TrackId,
            string.IsNullOrWhiteSpace(probe.RecordingMbid) ? null : probe.RecordingMbid.Trim(),
            string.IsNullOrWhiteSpace(probe.Isrc) ? null : probe.Isrc.Trim().ToUpperInvariant(),
            bpm,
            source,
            confidence,
            DateTimeOffset.UtcNow);

    private async Task<(Dictionary<string, (double Bpm, double Confidence)> BpmsByMbid, bool TransientError)>
        QueryAcousticBrainzBatchAsync(
            HttpClient client,
            IReadOnlyList<BpmTrackProbe> probes,
            CancellationToken ct)
    {
        var map = new Dictionary<string, (double Bpm, double Confidence)>(StringComparer.OrdinalIgnoreCase);
        var mbids = probes
            .Select(p => p.RecordingMbid!.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (mbids.Length == 0)
        {
            return (map, false);
        }

        var baseUrl = _options.AcousticBrainzBaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/api/v1/low-level?recording_ids={string.Join(';', mbids)}&features=rhythm.bpm;rhythm.beats_count";
        try
        {
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            {
                return (map, true);
            }
            if (!response.IsSuccessStatusCode)
            {
                return (map, false);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (map, false);
            }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object
                    || !prop.Value.TryGetProperty("0", out var zero)
                    || !zero.TryGetProperty("rhythm", out var rhythm)
                    || !rhythm.TryGetProperty("bpm", out var bpmEl)
                    || bpmEl.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }
                var bpm = bpmEl.GetDouble();
                if (!BpmMatcher.IsValidBpm(bpm))
                {
                    continue;
                }
                var beats = rhythm.TryGetProperty("beats_count", out var bcEl) && bcEl.ValueKind == JsonValueKind.Number
                    ? bcEl.GetInt32()
                    : 0;
                var conf = beats >= 50 ? 0.9 : 0.75;
                map[prop.Name] = (bpm, conf);
            }
            return (map, false);
        }
        catch (OperationCanceledException)
        {
            return (map, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger?.LogDebug(ex, "AcousticBrainz batch BPM lookup failed");
            return (map, true);
        }
    }

    private async Task<(double? Bpm, string Source, double? Confidence, bool TransientError)>
        QueryDeezerTrackAsync(HttpClient client, BpmTrackProbe probe, CancellationToken ct)
    {
        var baseUrl = _options.DeezerBaseUrl.TrimEnd('/');
        var hadTransientError = false;

        if (!string.IsNullOrWhiteSpace(probe.Isrc))
        {
            var isrcUrl = $"{baseUrl}/track/isrc:{Uri.EscapeDataString(probe.Isrc.Trim())}";
            var isrcResult = await FetchDeezerTrackDetailAsync(client, isrcUrl, ct).ConfigureAwait(false);
            if (isrcResult.TransientError)
            {
                hadTransientError = true;
            }
            else if (isrcResult.Bpm is { } isrcBpm)
            {
                return (isrcBpm, "deezer_isrc", 0.95, false);
            }
        }

        if (string.IsNullOrWhiteSpace(probe.Artist) || string.IsNullOrWhiteSpace(probe.Title))
        {
            return (null, "not_found", null, hadTransientError);
        }

        var strictQuery = $"artist:\"{probe.Artist}\" track:\"{probe.Title}\"";
        var searchResult = await SearchDeezerHitsAsync(client, baseUrl, strictQuery, probe.Artist, probe.Title, ct).ConfigureAwait(false);
        if (searchResult.TransientError)
        {
            hadTransientError = true;
        }
        if (searchResult.HitIds.Count == 0 && !searchResult.TransientError)
        {
            var broadQuery = $"{probe.Artist} {probe.Title}";
            searchResult = await SearchDeezerHitsAsync(client, baseUrl, broadQuery, probe.Artist, probe.Title, ct).ConfigureAwait(false);
            if (searchResult.TransientError)
            {
                hadTransientError = true;
            }
        }

        foreach (var id in searchResult.HitIds.Take(2))
        {
            if (ct.IsCancellationRequested)
            {
                return (null, "not_found", null, true);
            }
            var detail = await FetchDeezerTrackDetailAsync(client, $"{baseUrl}/track/{id}", ct).ConfigureAwait(false);
            if (detail.TransientError)
            {
                hadTransientError = true;
                continue;
            }
            if (detail.Bpm is { } bpm)
            {
                return (bpm, "deezer", 0.9, false);
            }
        }

        return (null, "not_found", null, hadTransientError);
    }

    private async Task<(List<long> HitIds, bool TransientError)> SearchDeezerHitsAsync(
        HttpClient client,
        string baseUrl,
        string query,
        string expectedArtist,
        string expectedTitle,
        CancellationToken ct)
    {
        var ids = new List<long>();
        var url = $"{baseUrl}/search?q={Uri.EscapeDataString(query)}&limit=4";
        try
        {
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            {
                return (ids, true);
            }
            if (!response.IsSuccessStatusCode)
            {
                return (ids, false);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (IsDeezerQuotaError(doc.RootElement))
            {
                return (ids, true);
            }
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return (ids, false);
            }
            foreach (var item in data.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }
                var hitTitle = item.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                    ? titleEl.GetString()
                    : null;
                var hitArtist = item.TryGetProperty("artist", out var artistEl)
                                && artistEl.ValueKind == JsonValueKind.Object
                                && artistEl.TryGetProperty("name", out var nameEl)
                                && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                if (IsStrictDeezerMatch(expectedArtist, expectedTitle, hitArtist, hitTitle))
                {
                    ids.Add(idEl.GetInt64());
                }
            }
            return (ids, false);
        }
        catch (OperationCanceledException)
        {
            return (ids, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger?.LogDebug(ex, "Deezer search failed for {Query}", query);
            return (ids, true);
        }
    }

    private static bool IsDeezerQuotaError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error))
        {
            return false;
        }
        if (error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number)
        {
            return code.GetInt32() is 4 or 700;
        }
        return false;
    }

    private async Task<(double? Bpm, bool TransientError)> FetchDeezerTrackDetailAsync(
        HttpClient client,
        string url,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
            {
                return (null, true);
            }
            if (!response.IsSuccessStatusCode)
            {
                return (null, false);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (IsDeezerQuotaError(doc.RootElement))
            {
                return (null, true);
            }
            if (doc.RootElement.TryGetProperty("bpm", out var bpmEl) && bpmEl.ValueKind == JsonValueKind.Number)
            {
                var bpm = bpmEl.GetDouble();
                if (BpmMatcher.IsValidBpm(bpm))
                {
                    return (bpm, false);
                }
            }
            return (null, false);
        }
        catch (OperationCanceledException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger?.LogDebug(ex, "Deezer track detail failed for {Url}", url);
            return (null, true);
        }
    }
}
