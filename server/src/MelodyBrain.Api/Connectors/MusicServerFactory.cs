using MelodyBrain.Api.Configuration;

namespace MelodyBrain.Api.Connectors;

public interface IMusicServerFactory
{
    IMusicServer? Create();
    IMusicServer? Create(AppSettings settings);
}

public sealed class MusicServerFactory : IMusicServerFactory
{
    private readonly AppConfigStore _config;
    private readonly IHttpClientFactory _httpClientFactory;

    public MusicServerFactory(AppConfigStore config, IHttpClientFactory httpClientFactory)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
    }

    public IMusicServer? Create() => Create(_config.GetSettings());

    public IMusicServer? Create(AppSettings settings)
    {
        var provider = (settings.MusicServerProvider ?? "none").Trim().ToLowerInvariant();
        if (provider is "none" or "" || string.IsNullOrWhiteSpace(settings.MusicServerUrl))
        {
            return null;
        }

        if (!UrlValidation.TryNormalizeHttpUrl(settings.MusicServerUrl, out var baseUrl, out var error))
        {
            throw new InvalidOperationException($"Music server {error}");
        }

        var connection = new ServerConnection(
            provider,
            baseUrl,
            settings.MusicServerApiKey,
            settings.MusicServerUsername,
            settings.MusicServerPassword,
            settings.MusicServerUserId);
        var client = _httpClientFactory.CreateClient("MusicServer");
        return provider switch
        {
            "jellyfin" => new JellyfinConnector(client, connection),
            "navidrome" or "opensubsonic" or "subsonic" => new OpenSubsonicConnector(client, connection),
            _ => null,
        };
    }
}
