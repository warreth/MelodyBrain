namespace MelodyBrain.Api.Hub;

public static class HubRequestSources
{
    public const string SmartQueueLive = "smart_queue_live";
    public const string SmartShuffleLive = "smart_shuffle_live";
    public const string AudioMuseSimilarTracks = "audiomuse_similar_tracks";
    public const string JellyfinInstantMix = "jellyfin_instant_mix";
    public const string FinampRadioSimilar = "finamp_radio_similar";
    public const string FinampRadioContinuous = "finamp_radio_continuous";
    public const string FinampMixRefresh = "finamp_mix_refresh";

    public static bool IsLiveQueue(string? source)
    {
        var s = (source ?? string.Empty).Trim().ToLowerInvariant();
        return s is SmartQueueLive
            or SmartShuffleLive
            or AudioMuseSimilarTracks
            or JellyfinInstantMix
            or FinampRadioSimilar
            or FinampRadioContinuous;
    }

    public static bool ShouldBoostDownloads(string? source) => IsLiveQueue(source);

    public static bool ExcludeRecentByDefault(string? source)
    {
        var s = (source ?? string.Empty).Trim().ToLowerInvariant();
        return s is SmartQueueLive
            or SmartShuffleLive
            or AudioMuseSimilarTracks
            or FinampRadioSimilar
            or FinampRadioContinuous;
    }
}
