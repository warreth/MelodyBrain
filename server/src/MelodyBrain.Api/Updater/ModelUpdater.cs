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
    private readonly UpdaterOptions _options;
    private UpdateProgressResponse _progress = new()
    {
        Running = false,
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
            var downloaded = Path.Combine(downloads, $"{selectedTier}-{Guid.NewGuid():N}.tar.zst");

            try
            {
                SetProgress(true, "downloading", 5);
                _logger.LogInformation("Downloading model {Tier} {Version} from {Url}", selectedTier,
                    check.Remote.Version, check.ResolvedUrl);
                await DownloadAsync(check.ResolvedUrl, downloaded, cancellationToken);
                await using var downloadedStream = File.OpenRead(downloaded);
                var sha = Convert.ToHexString(
                    await SHA256.HashDataAsync(downloadedStream, cancellationToken)).ToLowerInvariant();
                SetProgress(true, "verifying", 45);
                if (!string.Equals(sha, check.Remote.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA256 mismatch for {selectedTier}: expected {check.Remote.Sha256}, got {sha}.");
                }
                if (check.Remote.SizeBytes > 0)
                {
                    var size = new FileInfo(downloaded).Length;
                    if (size != check.Remote.SizeBytes)
                    {
                        throw new InvalidDataException(
                            $"Size mismatch for {selectedTier}: expected {check.Remote.SizeBytes}, got {size}.");
                    }
                }

                var safeVersion = string.Concat(check.Remote.Version.Where(character =>
                    char.IsLetterOrDigit(character) || character is '.' or '-' or '_'));
                SetProgress(true, "extracting", 60);
                var target = Path.Combine(
                    modelsRoot,
                    $"{selectedTier}-{safeVersion}-{sha[..12]}-{DateTime.UtcNow:yyyyMMddHHmmss}");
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

                SetProgress(true, "swapping", 85);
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
                SetProgress(false, "done", 100);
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
            finally
            {
                if (File.Exists(downloaded))
                {
                    File.Delete(downloaded);
                }
            }
        }
        catch
        {
            SetProgress(false, "failed", 0);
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

    private async Task DownloadAsync(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        if (IsHttp(source))
        {
            var client = _httpClientFactory.CreateClient(nameof(ModelUpdater));
            using var response = await client.GetAsync(
                source, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var file = File.Create(destination);
            await stream.CopyToAsync(file, cancellationToken);
            return;
        }

        await using var sourceStream = File.OpenRead(source);
        await using var destinationStream = File.Create(destination);
        await sourceStream.CopyToAsync(destinationStream, cancellationToken);
    }

    private void SetProgress(bool running, string stage, int percent) =>
        Volatile.Write(ref _progress, new UpdateProgressResponse
        {
            Running = running,
            Stage = stage,
            Percent = Math.Clamp(percent, 0, 100),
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
