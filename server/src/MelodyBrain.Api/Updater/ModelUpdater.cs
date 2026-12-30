using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Options;

namespace MelodyBrain.Api.Updater;

public sealed class ModelUpdater
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly BrainStore _store;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<ModelUpdater> _logger;
    private readonly BundleExtractor _extractor = new();
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private readonly object _jobGate = new();
    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private UpdateApplyRequest? _lastRequest;
    private volatile bool _paused;
    private volatile bool _cancelled;
    private readonly UpdaterOptions _options;
    private UpdateProgressResponse _progress = new()
    {
        Running = false,
        State = "idle",
        Stage = "idle",
        Percent = 0,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    public ModelUpdater(
        BrainStore store,
        IOptions<UpdaterOptions> options,
        IHttpClientFactory httpClientFactory,
        IHostEnvironment environment,
        ILogger<ModelUpdater> logger)
    {
        _store = store;
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _environment = environment;
        _logger = logger;
    }

    public string ConfiguredManifestUrl => _options.ManifestUrl;
    public string ConfiguredModelsRoot => _options.ModelsRoot;
    public string Tier => _options.Tier;
    public UpdateProgressResponse Progress => Volatile.Read(ref _progress);

    public Task<UpdateCheckResponse> CheckAsync(
        string? manifestUrl = null,
        CancellationToken cancellationToken = default) =>
        CheckAsync(manifestUrl, null, null, cancellationToken);

    public Task<UpdateCheckResponse> CheckAsync(
        string? manifestUrl,
        string? tier,
        CancellationToken cancellationToken = default) =>
        CheckAsync(manifestUrl, tier, null, cancellationToken);

    public async Task<UpdateCheckResponse> CheckAsync(
        string? manifestUrl,
        string? tier,
        string? channel,
        CancellationToken cancellationToken = default)
    {
        var selectedTier = NormalizeTier(tier);
        var selectedChannel = NormalizeChannel(channel);
        var source = manifestUrl ?? _options.ManifestUrl;
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new InvalidOperationException("Updater:ManifestUrl is not configured.");
        }

        var resolvedSource = PathHelpers.ResolveUrlOrPath(source, _environment.ContentRootPath);
        var resolvedManifest = ResolveChannelManifest(resolvedSource, selectedChannel);
        var manifest = await ReadManifestAsync(resolvedManifest, cancellationToken);
        if (!manifest.Models.TryGetValue(selectedTier, out var remote))
        {
            throw new InvalidOperationException(
                $"Manifest does not contain tier '{selectedTier}'.");
        }

        var current = _store.CurrentInfo;
        var changed = !string.Equals(remote.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(remote.Version, current.Version, StringComparison.Ordinal)
                      || remote.Tracks != current.Tracks;
        return new UpdateCheckResponse
        {
            UpdateAvailable = changed,
            Tier = selectedTier,
            Channel = selectedChannel,
            Current = current,
            Remote = remote,
            ManifestUrl = source,
            ResolvedUrl = ResolveArtifactUrl(resolvedManifest, remote.Url),
        };
    }

    public (bool Started, UpdateProgressResponse Progress, string? Error) StartApply(UpdateApplyRequest? request = null)
    {
        request ??= new UpdateApplyRequest();
        lock (_jobGate)
        {
            var cur = Progress;
            if (cur.Running || _activeTask is { IsCompleted: false })
            {
                return (false, cur, "A model download is already running.");
            }
            _lastRequest = new UpdateApplyRequest
            {
                ManifestUrl = request.ManifestUrl,
                Tier = request.Tier,
                Channel = request.Channel,
                Force = request.Force,
            };
            _paused = false;
            _cancelled = false;
            _activeCts?.Dispose();
            var cts = new CancellationTokenSource();
            _activeCts = cts;
            SetProgress(
                running: true,
                state: "running",
                stage: "checking",
                percent: 1,
                bytesDownloaded: 0,
                totalBytes: null,
                tier: request.Tier ?? _options.Tier,
                channel: request.Channel ?? _options.Channel,
                version: null,
                message: "Checking model manifest...",
                error: null,
                canPause: false,
                canResume: false,
                canCancel: true);
            _activeTask = Task.Run(async () =>
            {
                try
                {
                    var result = await ApplyAsync(_lastRequest, cts.Token).ConfigureAwait(false);
                    if (!result.Updated)
                    {
                        SetProgress(
                            running: false,
                            state: "completed",
                            stage: "done",
                            percent: 100,
                            bytesDownloaded: 0,
                            totalBytes: null,
                            tier: _lastRequest.Tier ?? _options.Tier,
                            channel: _lastRequest.Channel ?? _options.Channel,
                            version: result.Current?.Version,
                            message: result.Message,
                            error: null,
                            canPause: false,
                            canResume: false,
                            canCancel: false);
                    }
                }
                catch (OperationCanceledException)
                {
                    var existing = Progress;
                    if (_paused)
                    {
                        SetProgress(
                            running: false,
                            state: "paused",
                            stage: "paused",
                            percent: existing.Percent,
                            bytesDownloaded: existing.BytesDownloaded,
                            totalBytes: existing.TotalBytes,
                            tier: existing.Tier,
                            channel: existing.Channel,
                            version: existing.Version,
                            message: "Model download paused. Resume anytime to continue from where it left off.",
                            error: null,
                            canPause: false,
                            canResume: true,
                            canCancel: true);
                    }
                    else
                    {
                        SetProgress(
                            running: false,
                            state: "cancelled",
                            stage: "cancelled",
                            percent: existing.Percent,
                            bytesDownloaded: existing.BytesDownloaded,
                            totalBytes: existing.TotalBytes,
                            tier: existing.Tier,
                            channel: existing.Channel,
                            version: existing.Version,
                            message: "Model download cancelled.",
                            error: null,
                            canPause: false,
                            canResume: false,
                            canCancel: false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Background model update failed");
                    var existing = Progress;
                    SetProgress(
                        running: false,
                        state: "failed",
                        stage: "failed",
                        percent: existing.Percent,
                        bytesDownloaded: existing.BytesDownloaded,
                        totalBytes: existing.TotalBytes,
                        tier: existing.Tier,
                        channel: existing.Channel,
                        version: existing.Version,
                        message: ex.Message,
                        error: ex.Message,
                        canPause: false,
                        canResume: existing.BytesDownloaded > 0,
                        canCancel: false);
                }
            });
            return (true, Progress, null);
        }
    }

    public UpdateProgressResponse Pause()
    {
        lock (_jobGate)
        {
            var cur = Progress;
            if (cur.Running && cur.Stage == "downloading")
            {
                _paused = true;
                _cancelled = false;
                _activeCts?.Cancel();
                SetProgress(
                    running: false,
                    state: "paused",
                    stage: "paused",
                    percent: cur.Percent,
                    bytesDownloaded: cur.BytesDownloaded,
                    totalBytes: cur.TotalBytes,
                    tier: cur.Tier,
                    channel: cur.Channel,
                    version: cur.Version,
                    message: "Pausing model download...",
                    error: null,
                    canPause: false,
                    canResume: true,
                    canCancel: true);
            }
            return Progress;
        }
    }

    public (bool Started, UpdateProgressResponse Progress, string? Error) Resume()
    {
        UpdateApplyRequest? req;
        lock (_jobGate)
        {
            var cur = Progress;
            if (cur.Running)
            {
                return (false, cur, "Model download is already running.");
            }
            if (!cur.CanResume || _lastRequest is null)
            {
                return (false, cur, "No paused model download to resume.");
            }
            req = _lastRequest;
        }
        return StartApply(req);
    }

    public UpdateProgressResponse Cancel()
    {
        lock (_jobGate)
        {
            var cur = Progress;
            _paused = false;
            _cancelled = true;
            if (cur.Running && _activeCts is not null)
            {
                _activeCts.Cancel();
            }
            CleanupPartFiles(cur.Tier, cur.Version);
            SetProgress(
                running: false,
                state: "cancelled",
                stage: "cancelled",
                percent: 0,
                bytesDownloaded: 0,
                totalBytes: null,
                tier: cur.Tier,
                channel: cur.Channel,
                version: cur.Version,
                message: "Model download cancelled.",
                error: null,
                canPause: false,
                canResume: false,
                canCancel: false);
            return Progress;
        }
    }

    private void CleanupPartFiles(string? tier, string? version)
    {
        try
        {
            var modelsRoot = PathHelpers.ResolvePath(_options.ModelsRoot, _environment.ContentRootPath);
            var downloads = Path.Combine(modelsRoot, ".downloads");
            if (!Directory.Exists(downloads)) return;
            foreach (var file in Directory.GetFiles(downloads, "*.part"))
            {
                if (string.IsNullOrWhiteSpace(tier)
                    || Path.GetFileName(file).StartsWith($"{tier}-", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch (IOException) { }
                }
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    public async Task<UpdateApplyResponse> ApplyAsync(
        UpdateApplyRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        request ??= new UpdateApplyRequest();
        await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var selectedTier = NormalizeTier(request.Tier);
            var selectedChannel = NormalizeChannel(request.Channel);
            var check = await CheckAsync(
                request.ManifestUrl, selectedTier, selectedChannel, cancellationToken);
            if (!check.UpdateAvailable && !request.Force)
            {
                return new UpdateApplyResponse
                {
                    Updated = false,
                    Message = "Already on the newest model.",
                    Current = check.Current,
                    Sha256 = check.Current.Sha256,
                    ElapsedMs = stopwatch.ElapsedMilliseconds,
                };
            }

            if (check.Remote is null || string.IsNullOrWhiteSpace(check.ResolvedUrl))
            {
                throw new InvalidOperationException("The remote manifest is incomplete.");
            }

            var modelsRoot = PathHelpers.ResolvePath(_options.ModelsRoot, _environment.ContentRootPath);
            Directory.CreateDirectory(modelsRoot);
            var downloads = Path.Combine(modelsRoot, ".downloads");
            Directory.CreateDirectory(downloads);
            var shaPrefix = (check.Remote.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
            if (shaPrefix.Length > 12) shaPrefix = shaPrefix[..12];
            var safeVerForFile = string.Concat(check.Remote.Version.Where(character =>
                char.IsLetterOrDigit(character) || character is '.' or '-' or '_'));
            var partFile = Path.Combine(downloads, $"{selectedTier}-{safeVerForFile}-{shaPrefix}.tar.zst.part");
            var downloaded = Path.Combine(downloads, $"{selectedTier}-{safeVerForFile}-{shaPrefix}.tar.zst");

            var keepPartOnExit = false;
            try
            {
                var existingBytes = File.Exists(partFile) ? new FileInfo(partFile).Length : 0L;
                var expectedTotal = check.Remote.SizeBytes > 0 ? check.Remote.SizeBytes : (long?)null;
                SetProgress(
                    running: true,
                    state: "running",
                    stage: "downloading",
                    percent: expectedTotal is > 0 ? (int)Math.Clamp(existingBytes * 70L / expectedTotal.Value, 1, 70) : 5,
                    bytesDownloaded: existingBytes,
                    totalBytes: expectedTotal,
                    tier: selectedTier,
                    channel: selectedChannel,
                    version: check.Remote.Version,
                    message: existingBytes > 0
                        ? $"Resuming {selectedTier} {check.Remote.Version}..."
                        : $"Downloading {selectedTier} {check.Remote.Version}...",
                    error: null,
                    canPause: true,
                    canResume: false,
                    canCancel: true);
                _logger.LogInformation("Downloading model {Tier} {Version} from {Url}", selectedTier,
                    check.Remote.Version, check.ResolvedUrl);
                await DownloadWithResumeAsync(
                    check.ResolvedUrl,
                    partFile,
                    expectedTotal,
                    selectedTier,
                    selectedChannel,
                    check.Remote.Version,
                    cancellationToken);

                if (File.Exists(downloaded)) File.Delete(downloaded);
                File.Move(partFile, downloaded);

                var fileSize = new FileInfo(downloaded).Length;
                SetProgress(
                    running: true,
                    state: "running",
                    stage: "verifying",
                    percent: 72,
                    bytesDownloaded: fileSize,
                    totalBytes: expectedTotal ?? fileSize,
                    tier: selectedTier,
                    channel: selectedChannel,
                    version: check.Remote.Version,
                    message: "Verifying checksum...",
                    error: null,
                    canPause: false,
                    canResume: false,
                    canCancel: true);
                await using var downloadedStream = File.OpenRead(downloaded);
                var sha = Convert.ToHexString(
                    await SHA256.HashDataAsync(downloadedStream, cancellationToken)).ToLowerInvariant();
                if (!string.Equals(sha, check.Remote.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA256 mismatch for {selectedTier}: expected {check.Remote.Sha256}, got {sha}.");
                }
                if (check.Remote.SizeBytes > 0 && fileSize != check.Remote.SizeBytes)
                {
                    throw new InvalidDataException(
                        $"Size mismatch for {selectedTier}: expected {check.Remote.SizeBytes}, got {fileSize}.");
                }

                SetProgress(
                    running: true,
                    state: "running",
                    stage: "extracting",
                    percent: 82,
                    bytesDownloaded: fileSize,
                    totalBytes: expectedTotal ?? fileSize,
                    tier: selectedTier,
                    channel: selectedChannel,
                    version: check.Remote.Version,
                    message: "Extracting model bundle...",
                    error: null,
                    canPause: false,
                    canResume: false,
                    canCancel: false);
                var target = Path.Combine(
                    modelsRoot,
                    $"{selectedTier}-{safeVerForFile}-{sha[..12]}-{DateTime.UtcNow:yyyyMMddHHmmss}");
                await using (var stream = File.OpenRead(downloaded))
                {
                    await _extractor.ExtractAsync(stream, target, cancellationToken);
                }

                var localManifest = new ManifestDocument
                {
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Models = new Dictionary<string, ModelManifestEntry>(StringComparer.OrdinalIgnoreCase)
                    {
                        [selectedTier] = check.Remote,
                    },
                };
                await File.WriteAllTextAsync(
                    Path.Combine(target, "manifest.json"),
                    JsonSerializer.Serialize(localManifest, JsonOptions),
                    cancellationToken);

                SetProgress(
                    running: true,
                    state: "running",
                    stage: "swapping",
                    percent: 94,
                    bytesDownloaded: fileSize,
                    totalBytes: expectedTotal ?? fileSize,
                    tier: selectedTier,
                    channel: selectedChannel,
                    version: check.Remote.Version,
                    message: "Activating new model...",
                    error: null,
                    canPause: false,
                    canResume: false,
                    canCancel: false);
                var previous = _store.CurrentInfo;
                var current = await _store.HotSwapAsync(target, cancellationToken, sha);
                await File.WriteAllTextAsync(
                    Path.Combine(modelsRoot, "active.json"),
                    JsonSerializer.Serialize(new
                    {
                        tier = selectedTier,
                        version = current.Version,
                        sha256 = sha,
                        path = current.Path,
                        publishedAt = DateTimeOffset.UtcNow,
                    }, JsonOptions),
                    cancellationToken);
                SetProgress(
                    running: false,
                    state: "completed",
                    stage: "done",
                    percent: 100,
                    bytesDownloaded: fileSize,
                    totalBytes: expectedTotal ?? fileSize,
                    tier: selectedTier,
                    channel: selectedChannel,
                    version: current.Version,
                    message: $"Model {current.Version} loaded and active.",
                    error: null,
                    canPause: false,
                    canResume: false,
                    canCancel: false);
                _logger.LogInformation(
                    "Hot-swapped model to {Version} ({Sha}) from {Path}",
                    current.Version, sha[..12], target);
                return new UpdateApplyResponse
                {
                    Updated = true,
                    Message = $"Model {current.Version} loaded and hot-swapped.",
                    Current = current,
                    Previous = previous,
                    Sha256 = sha,
                    ElapsedMs = stopwatch.ElapsedMilliseconds,
                };
            }
            catch (OperationCanceledException) when (_paused && !_cancelled)
            {
                keepPartOnExit = true;
                throw;
            }
            finally
            {
                if (File.Exists(downloaded))
                {
                    File.Delete(downloaded);
                }
                if (!keepPartOnExit && !_paused && File.Exists(partFile))
                {
                    try { File.Delete(partFile); } catch (IOException) { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!_paused)
            {
                SetProgress(false, "cancelled", "cancelled", 0, 0, null, request.Tier ?? _options.Tier, request.Channel ?? _options.Channel, null, "Model download cancelled.", null, false, false, false);
            }
            throw;
        }
        catch (Exception ex)
        {
            SetProgress(false, "failed", "failed", 0, 0, null, request.Tier ?? _options.Tier, request.Channel ?? _options.Channel, null, ex.Message, ex.Message, false, false, false);
            throw;
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private async Task<ManifestDocument> ReadManifestAsync(
        string source,
        CancellationToken cancellationToken)
    {
        string json;
        if (IsHttp(source))
        {
            var client = _httpClientFactory.CreateClient(nameof(ModelUpdater));
            json = await client.GetStringAsync(source, cancellationToken);
        }
        else
        {
            json = await File.ReadAllTextAsync(source, cancellationToken);
        }

        var manifest = JsonSerializer.Deserialize<ManifestDocument>(json, JsonOptions);
        return manifest ?? throw new InvalidDataException("manifest.json could not be parsed.");
    }

    private async Task DownloadWithResumeAsync(
        string source,
        string destination,
        long? expectedTotal,
        string tier,
        string channel,
        string version,
        CancellationToken cancellationToken)
    {
        var existingBytes = File.Exists(destination) ? new FileInfo(destination).Length : 0L;
        if (expectedTotal is > 0 && existingBytes > expectedTotal.Value)
        {
            File.Delete(destination);
            existingBytes = 0;
        }

        if (IsHttp(source))
        {
            var client = _httpClientFactory.CreateClient(nameof(ModelUpdater));
            using var req = new HttpRequestMessage(HttpMethod.Get, source);
            if (existingBytes > 0)
            {
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existingBytes, null);
            }
            using var response = await client.SendAsync(
                req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                File.Delete(destination);
                existingBytes = 0;
                using var retryReq = new HttpRequestMessage(HttpMethod.Get, source);
                using var retryRes = await client.SendAsync(
                    retryReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                retryRes.EnsureSuccessStatusCode();
                await CopyStreamWithProgressAsync(
                    retryRes, destination, append: false, startBytes: 0,
                    expectedTotal ?? retryRes.Content.Headers.ContentLength,
                    tier, channel, version, cancellationToken);
                return;
            }
            response.EnsureSuccessStatusCode();
            var isPartial = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
            var totalBytes = expectedTotal
                             ?? response.Content.Headers.ContentRange?.Length
                             ?? (isPartial && response.Content.Headers.ContentLength is { } partLen
                                 ? existingBytes + partLen
                                 : response.Content.Headers.ContentLength);
            await CopyStreamWithProgressAsync(
                response, destination, append: isPartial && existingBytes > 0,
                startBytes: isPartial ? existingBytes : 0,
                totalBytes, tier, channel, version, cancellationToken);
            return;
        }

        await using var sourceStream = File.OpenRead(source);
        var localTotal = expectedTotal ?? sourceStream.Length;
        await using var destinationStream = File.Create(destination);
        await CopyRawStreamWithProgressAsync(
            sourceStream, destinationStream, 0, localTotal, tier, channel, version, cancellationToken);
    }

    private async Task CopyStreamWithProgressAsync(
        HttpResponseMessage response,
        string destination,
        bool append,
        long startBytes,
        long? totalBytes,
        string tier,
        string channel,
        string version,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var file = new FileStream(
            destination,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            useAsync: true);
        await CopyRawStreamWithProgressAsync(
            stream, file, startBytes, totalBytes, tier, channel, version, cancellationToken);
    }

    private async Task CopyRawStreamWithProgressAsync(
        Stream source,
        Stream destination,
        long startBytes,
        long? totalBytes,
        string tier,
        string channel,
        string version,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var downloaded = startBytes;
        var lastEmit = Environment.TickCount64;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            downloaded += read;
            var nowTick = Environment.TickCount64;
            if (nowTick - lastEmit >= 150)
            {
                lastEmit = nowTick;
                var pct = totalBytes is > 0
                    ? (int)Math.Clamp(downloaded * 70L / totalBytes.Value, 1, 70)
                    : 5;
                var msg = totalBytes is > 0
                    ? $"Downloading {tier} {version} ({FormatBytes(downloaded)} / {FormatBytes(totalBytes.Value)})"
                    : $"Downloading {tier} {version} ({FormatBytes(downloaded)})";
                SetProgress(true, "running", "downloading", pct, downloaded, totalBytes, tier, channel, version, msg, null, true, false, true);
            }
        }
        var finalPct = totalBytes is > 0
            ? (int)Math.Clamp(downloaded * 70L / totalBytes.Value, 1, 70)
            : 70;
        SetProgress(true, "running", "downloading", finalPct, downloaded, totalBytes, tier, channel, version, $"Downloaded {FormatBytes(downloaded)}", null, false, false, true);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    private void SetProgress(
        bool running,
        string state,
        string stage,
        int percent,
        long bytesDownloaded,
        long? totalBytes,
        string? tier,
        string? channel,
        string? version,
        string? message,
        string? error,
        bool canPause,
        bool canResume,
        bool canCancel) =>
        Volatile.Write(ref _progress, new UpdateProgressResponse
        {
            Running = running,
            State = state,
            Stage = stage,
            Percent = Math.Clamp(percent, 0, 100),
            BytesDownloaded = bytesDownloaded,
            TotalBytes = totalBytes,
            Tier = tier,
            Channel = channel,
            Version = version,
            Message = message,
            Error = error,
            CanPause = canPause,
            CanResume = canResume,
            CanCancel = canCancel,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    private string NormalizeChannel(string? channel)
    {
        var value = string.IsNullOrWhiteSpace(channel) ? _options.Channel : channel;
        value = value.Trim().ToLowerInvariant();
        if (value is not ("stable" or "beta"))
        {
            throw new InvalidOperationException("Channel must be 'stable' or 'beta'.");
        }
        return value;
    }

    private static string ResolveChannelManifest(string source, string channel)
    {
        if (channel != "beta")
        {
            return source;
        }

        if (IsHttp(source))
        {
            var uri = new Uri(source);
            if (uri.AbsolutePath.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(uri, "beta/manifest.json").ToString();
            }
            return new Uri(uri, "beta/manifest.json").ToString();
        }

        if (Directory.Exists(source))
        {
            return Path.Combine(source, "beta", "manifest.json");
        }

        var parent = Path.GetDirectoryName(source);
        return parent is null
            ? source
            : Path.Combine(parent, "beta", "manifest.json");
    }

    private string NormalizeTier(string? tier)
    {
        var value = string.IsNullOrWhiteSpace(tier) ? _options.Tier : tier;
        value = value.Trim().ToLowerInvariant();
        if (value is not ("lite" or "deep"))
        {
            throw new InvalidOperationException("Tier must be 'lite' or 'deep'.");
        }
        return value;
    }

    private static string ResolveArtifactUrl(string manifestSource, string artifactUrl) =>
        PathHelpers.CombineUrl(manifestSource, artifactUrl);

    private static bool IsHttp(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
