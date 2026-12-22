using MelodyBrain.Api.Configuration;

namespace MelodyBrain.Api.Services;

public static class ActivityCategories
{
    public const string Recommendations = "recommendations";
    public const string Queue = "queue";
    public const string Downloads = "downloads";
    public const string Playlists = "playlists";
    public const string Sync = "sync";
    public const string Servers = "servers";
}

public sealed class ActivityService
{
    private readonly AppConfigStore _config;
    private readonly ILogger<ActivityService> _logger;

    public ActivityService(AppConfigStore config, ILogger<ActivityService> logger)
    {
        _config = config;
        _logger = logger;
    }

    public void Record(ActivityEventInput input)
    {
        try
        {
            _config.AddActivityEvent(input);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not record activity event ({Category})", input.Category);
        }
    }

    public IReadOnlyList<ActivityEventRecord> List(
        string? category = null,
        string? status = null,
        string? query = null,
        int limit = 100) =>
        _config.ListActivityEvents(category, status, query, limit);
}
