using MediaBrowser.Model.Plugins;

namespace MelodyBrain.JellyfinPlugin.Configuration;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public string MelodyBrainUrl { get; set; } = "http://melodybrain:8080";

    public string ServerId { get; set; } = "jellyfin";

    public string ServerName { get; set; } = "Jellyfin";

    public bool EnableEventTracking { get; set; } = true;

    public bool EnableLibrarySync { get; set; } = true;

    public bool EnableInstantMix { get; set; } = true;

    public bool EnableAudioMuseCompatApi { get; set; } = true;

    public bool AutoPrefetchMissing { get; set; }

    public bool AutoSyncScheduledMixes { get; set; } = true;

    public int SyncBatchSize { get; set; } = 250;

    public string NormalizedHubUrl()
    {
        var raw = (MelodyBrainUrl ?? string.Empty).Trim().TrimEnd('/');
        return string.IsNullOrWhiteSpace(raw) ? "http://melodybrain:8080" : raw;
    }

    public string NormalizedServerId()
    {
        var raw = (ServerId ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(raw) ? "jellyfin" : raw;
    }

    public string NormalizedServerName()
    {
        var raw = (ServerName ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(raw) ? "Jellyfin" : raw;
    }
}
