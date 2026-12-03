using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MelodyFlow.Api.Engine;
using MelodyFlow.Api.Models;
using Microsoft.Extensions.Options;

namespace MelodyFlow.Api.Updater;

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

    public async Task<UpdateCheckResponse> CheckAsync(
        string? manifestUrl = null,
        CancellationToken cancellationToken = default)
    {
        var source = manifestUrl ?? _options.ManifestUrl;
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new InvalidOperationException("Updater:ManifestUrl is not configured.");
        }

        var resolvedManifest = PathHelpers.ResolveUrlOrPath(source, _environment.ContentRootPath);
        var manifest = await ReadManifestAsync(resolvedManifest, cancellationToken);
        if (!manifest.Models.TryGetValue(_options.Tier, out var remote))
        {
            throw new InvalidOperationException(
                $"Manifest does not contain tier '{_options.Tier}'.");
        }

        var current = _store.CurrentInfo;
        var changed = !string.Equals(remote.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(remote.Version, current.Version, StringComparison.Ordinal)
                      || remote.Tracks != current.Tracks;
        return new UpdateCheckResponse
        {
            UpdateAvailable = changed,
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
            var check = await CheckAsync(request.ManifestUrl, cancellationToken);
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
            var downloaded = Path.Combine(downloads, $"{_options.Tier}-{Guid.NewGuid():N}.tar.zst");

            try
            {
                _logger.LogInformation("Downloading model {Tier} {Version} from {Url}", _options.Tier,
                    check.Remote.Version, check.ResolvedUrl);
                await DownloadAsync(check.ResolvedUrl, downloaded, cancellationToken);
                await using var downloadedStream = File.OpenRead(downloaded);
                var sha = Convert.ToHexString(
                    await SHA256.HashDataAsync(downloadedStream, cancellationToken)).ToLowerInvariant();
                if (!string.Equals(sha, check.Remote.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA256 mismatch for {_options.Tier}: expected {check.Remote.Sha256}, got {sha}.");
                }
                if (check.Remote.SizeBytes > 0)
                {
                    var size = new FileInfo(downloaded).Length;
                    if (size != check.Remote.SizeBytes)
                    {
                        throw new InvalidDataException(
                            $"Size mismatch for {_options.Tier}: expected {check.Remote.SizeBytes}, got {size}.");
                    }
                }

                var safeVersion = string.Concat(check.Remote.Version.Where(character =>
                    char.IsLetterOrDigit(character) || character is '.' or '-' or '_'));
                var target = Path.Combine(
                    modelsRoot,
                    $"{_options.Tier}-{safeVersion}-{sha[..12]}-{DateTime.UtcNow:yyyyMMddHHmmss}");
                await using (var stream = File.OpenRead(downloaded))
                {
                    await _extractor.ExtractAsync(stream, target, cancellationToken);
                }

                var localManifest = new ManifestDocument
                {
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Models = new Dictionary<string, ModelManifestEntry>(StringComparer.OrdinalIgnoreCase)
                    {
                        [_options.Tier] = check.Remote,
                    },
                };
                await File.WriteAllTextAsync(
                    Path.Combine(target, "manifest.json"),
                    JsonSerializer.Serialize(localManifest, JsonOptions),
                    cancellationToken);

                var previous = _store.CurrentInfo;
                var current = await _store.HotSwapAsync(target, cancellationToken, sha);
                await File.WriteAllTextAsync(
                    Path.Combine(modelsRoot, "active.json"),
                    JsonSerializer.Serialize(new
                    {
                        tier = _options.Tier,
                        version = current.Version,
                        sha256 = sha,
                        path = current.Path,
                        publishedAt = DateTimeOffset.UtcNow,
                    }, JsonOptions),
                    cancellationToken);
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

    private static string ResolveArtifactUrl(string manifestSource, string artifactUrl) =>
        PathHelpers.CombineUrl(manifestSource, artifactUrl);

    private static bool IsHttp(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
