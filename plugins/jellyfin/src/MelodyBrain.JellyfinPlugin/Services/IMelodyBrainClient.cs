namespace MelodyBrain.JellyfinPlugin.Services;

public interface IMelodyBrainClient
{
    Task<HubHealthResponse?> CheckHealthAsync(string? overrideBaseUrl, CancellationToken cancellationToken);
    Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken);
    Task<bool> SendHeartbeatAsync(HubServerRegisterRequest request, CancellationToken cancellationToken);
    Task<HubPluginConfig?> GetPluginConfigAsync(string serverId, CancellationToken cancellationToken);
    Task<HubLibrarySyncResponse?> SyncLibraryAsync(HubLibrarySyncRequest request, CancellationToken cancellationToken);
    Task<bool> DeleteLibraryItemsAsync(HubLibraryDeleteRequest request, CancellationToken cancellationToken);
    Task<bool> SyncPlaylistsAsync(HubPlaylistsSyncRequest request, CancellationToken cancellationToken);
    Task<bool> SyncFavoritesAsync(HubFavoritesSyncRequest request, CancellationToken cancellationToken);
    Task<bool> SendEventAsync(HubEventInput input, CancellationToken cancellationToken);
    Task<HubSimilarResponse?> RecommendSimilarAsync(HubSimilarRequest request, CancellationToken cancellationToken);
    Task<HubPathResponse?> RecommendPathAsync(HubPathRequest request, CancellationToken cancellationToken);
    Task<HubMixResponse?> RecommendMixAsync(HubMixRequest request, CancellationToken cancellationToken);
    Task<HubPlaylistActionResponse?> ExtendPlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken);
    Task<HubPlaylistActionResponse?> SmartShufflePlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken);
    Task<HubUndoResponse?> UndoPlaylistActionAsync(string snapshotId, CancellationToken cancellationToken);
    Task<IReadOnlyList<HubPendingAction>> GetPendingActionsAsync(string serverId, CancellationToken cancellationToken);
    Task<bool> CompleteActionAsync(string serverId, string actionId, HubActionCompleteRequest request, CancellationToken cancellationToken);
    Task<bool> ReportClientActivityAsync(HubClientActivityRequest request, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<HubNowPlayingResponse?> SendNowPlayingAsync(HubNowPlayingRequest request, CancellationToken cancellationToken) => Task.FromResult<HubNowPlayingResponse?>(null);
    Task<bool> SendNowPlayingArtworkAsync(HubNowPlayingArtworkRequest request, CancellationToken cancellationToken) => Task.FromResult(false);
}
