using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed class JellyfinServerBridge : IJellyfinBridge
{
    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly IUserManager _userManager;
    private readonly ILibraryMonitor? _libraryMonitor;
    private readonly ILinkedChildrenService? _linkedChildrenService;
    private readonly ILogger<JellyfinServerBridge> _logger;

    public JellyfinServerBridge(
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        IUserManager userManager,
        ILogger<JellyfinServerBridge> logger,
        ILibraryMonitor? libraryMonitor = null,
        ILinkedChildrenService? linkedChildrenService = null)
    {
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
        _userManager = userManager;
        _logger = logger;
        _libraryMonitor = libraryMonitor;
        _linkedChildrenService = linkedChildrenService;
    }

    public IReadOnlyList<JellyfinUserRef> GetUsers()
    {
        return _userManager.GetUsers()
            .Select(u => new JellyfinUserRef(u.Id, u.Username))
            .ToList();
    }

    public bool IsUserAdmin(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return false;
        }
        var user = _userManager.GetUserById(userId);
        return user is not null && user.HasPermission(PermissionKind.IsAdministrator);
    }

    public IReadOnlyList<JellyfinAudioTrack> GetAllAudioTracks()
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsVirtualItem = false,
        });

        var result = new List<JellyfinAudioTrack>(items.Count);
        foreach (var item in items)
        {
            var mapped = MapAudio(item);
            if (mapped is not null)
            {
                result.Add(mapped);
            }
        }
        return result;
    }

    public JellyfinAudioTrack? TryGetAudioTrack(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        return item is null ? null : MapAudio(item);
    }

    public IReadOnlyList<JellyfinPlaylistSummary> GetAllPlaylists()
    {
        var playlists = new Dictionary<Guid, JellyfinPlaylistSummary>();
        foreach (var user in _userManager.GetUsers())
        {
            foreach (var pl in _playlistManager.GetPlaylists(user.Id))
            {
                if (playlists.ContainsKey(pl.Id))
                {
                    continue;
                }
                playlists[pl.Id] = MapPlaylist(pl, user.Id);
            }
        }

        // Also query global playlists folder in case shared playlists exist without user filter.
        var allPlaylistItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Playlist],
            Recursive = true,
        });
        foreach (var item in allPlaylistItems.OfType<Playlist>())
        {
            if (!playlists.ContainsKey(item.Id))
            {
                playlists[item.Id] = MapPlaylist(item, item.OwnerUserId);
            }
        }

        return playlists.Values.ToList();
    }

    public JellyfinPlaylistSummary? GetPlaylist(Guid playlistId)
    {
        var pl = _libraryManager.GetItemById(playlistId) as Playlist;
        if (pl is null)
        {
            return null;
        }
        return MapPlaylist(pl, pl.OwnerUserId);
    }

    public IReadOnlyList<JellyfinPlaylistSummary> GetPlaylistsForUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return Array.Empty<JellyfinPlaylistSummary>();
        }
        return _playlistManager.GetPlaylists(userId)
            .GroupBy(p => p.Id)
            .Select(g => MapPlaylist(g.First(), userId))
            .ToList();
    }

    public IReadOnlyList<JellyfinPlaylistHeader> GetAllPlaylistHeaders()
    {
        var playlists = new Dictionary<Guid, JellyfinPlaylistHeader>();
        foreach (var user in _userManager.GetUsers())
        {
            foreach (var pl in _playlistManager.GetPlaylists(user.Id))
            {
                if (playlists.ContainsKey(pl.Id))
                {
                    continue;
                }
                playlists[pl.Id] = MapPlaylistHeader(pl, user.Id);
            }
        }

        var allPlaylistItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Playlist],
            Recursive = true,
        });
        foreach (var item in allPlaylistItems.OfType<Playlist>())
        {
            if (!playlists.ContainsKey(item.Id))
            {
                playlists[item.Id] = MapPlaylistHeader(item, item.OwnerUserId);
            }
        }

        return playlists.Values.ToList();
    }

    public IReadOnlyList<JellyfinPlaylistHeader> GetPlaylistHeadersForUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return Array.Empty<JellyfinPlaylistHeader>();
        }
        return _playlistManager.GetPlaylists(userId)
            .GroupBy(p => p.Id)
            .Select(g => MapPlaylistHeader(g.First(), userId))
            .ToList();
    }

    public bool CanUserAccessPlaylist(Guid playlistId, Guid userId, bool requireEdit)
    {
        if (playlistId == Guid.Empty || userId == Guid.Empty)
        {
            return false;
        }
        if (_libraryManager.GetItemById(playlistId) is not Playlist pl)
        {
            return false;
        }
        if (pl.OwnerUserId == userId || pl.OpenAccess)
        {
            return true;
        }
        if (requireEdit)
        {
            return pl.Shares.Any(s => s.UserId == userId && s.CanEdit);
        }
        return pl.Shares.Any(s => s.UserId == userId)
               || _playlistManager.GetPlaylistForUser(playlistId, userId) is not null;
    }

    public IReadOnlyList<JellyfinAudioTrack> GetFavoriteAudioTracks(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Array.Empty<JellyfinAudioTrack>();
        }
        var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            IsVirtualItem = false,
        });

        return items.Select(MapAudio).Where(x => x is not null).Cast<JellyfinAudioTrack>().ToList();
    }

    public async Task<string?> CreatePlaylistAsync(
        string name,
        Guid userId,
        IReadOnlyList<Guid> trackIds,
        CancellationToken cancellationToken)
    {
        var ownerId = ResolveUserId(userId);
        if (ownerId == Guid.Empty)
        {
            return null;
        }

        var res = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = name,
            UserId = ownerId,
            MediaType = Jellyfin.Data.Enums.MediaType.Audio,
            ItemIdList = trackIds.ToList(),
            Public = false,
        }).ConfigureAwait(false);
        return res.Id;
    }

    public async Task ReplacePlaylistTracksAsync(
        Guid playlistId,
        IReadOnlyList<Guid> trackIds,
        CancellationToken cancellationToken)
    {
        var pl = _libraryManager.GetItemById(playlistId) as Playlist;
        if (pl is null)
        {
            throw new InvalidOperationException($"Playlist '{playlistId}' was not found.");
        }

        var ownerId = ResolveUserId(pl.OwnerUserId);
        await _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest
        {
            Id = playlistId,
            UserId = ownerId,
            Name = pl.Name,
            Ids = trackIds.ToList(),
        }).ConfigureAwait(false);
    }

    public bool DeletePlaylistOnly(Guid playlistId)
    {
        var item = _libraryManager.GetItemById(playlistId);
        if (item is not Playlist)
        {
            return false;
        }
        _libraryManager.DeleteItem(item, new DeleteOptions
        {
            DeleteFileLocation = false,
        });
        _logger.LogInformation("Removed Jellyfin playlist container {PlaylistId} during Undo without touching audio files.", playlistId);
        return true;
    }

    public Task TriggerLibraryRefreshAsync(CancellationToken cancellationToken)
    {
        if (_libraryMonitor is not null)
        {
            var musicLocations = _libraryManager.GetVirtualFolders()
                .Where(vf => string.Equals(vf.CollectionType?.ToString(), "music", StringComparison.OrdinalIgnoreCase))
                .SelectMany(vf => vf.Locations ?? Array.Empty<string>())
                .Where(loc => !string.IsNullOrWhiteSpace(loc))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (musicLocations.Count > 0)
            {
                foreach (var location in musicLocations)
                {
                    _libraryMonitor.ReportFileSystemChangeComplete(location, true);
                }
                _logger.LogInformation(
                    "Requested targeted Jellyfin music library refresh for {Count} folder(s) from MelodyBrain refresh_library action.",
                    musicLocations.Count);
                return Task.CompletedTask;
            }
        }

        _libraryManager.QueueLibraryScan();
        _logger.LogInformation("Queued Jellyfin library scan from MelodyBrain refresh_library action.");
        return Task.CompletedTask;
    }

    private Guid ResolveUserId(Guid preferred)
    {
        if (preferred != Guid.Empty && _userManager.GetUserById(preferred) is not null)
        {
            return preferred;
        }
        return _userManager.GetUsers().FirstOrDefault()?.Id ?? Guid.Empty;
    }

    private JellyfinPlaylistHeader MapPlaylistHeader(Playlist playlist, Guid fallbackUserId)
    {
        var ownerId = playlist.OwnerUserId != Guid.Empty ? playlist.OwnerUserId : fallbackUserId;
        int trackCount;
        if (playlist.LinkedChildrenLoaded)
        {
            trackCount = playlist.LinkedChildren?.Length ?? 0;
        }
        else if (_linkedChildrenService is not null)
        {
            trackCount = _linkedChildrenService.GetLinkedChildrenIds(playlist.Id, null).Count;
        }
        else
        {
            trackCount = playlist.GetLinkedChildren().Count;
        }
        return new JellyfinPlaylistHeader(playlist.Id, playlist.Name, ownerId, trackCount);
    }

    private JellyfinPlaylistSummary MapPlaylist(Playlist playlist, Guid fallbackUserId)
    {
        var ownerId = ResolveUserId(playlist.OwnerUserId != Guid.Empty ? playlist.OwnerUserId : fallbackUserId);
        var owner = ownerId != Guid.Empty ? _userManager.GetUserById(ownerId) : null;
        var children = owner is not null
            ? playlist.GetChildren(owner, includeLinkedChildren: true, new InternalItemsQuery(owner))
            : playlist.GetLinkedChildren();

        var tracks = new List<JellyfinAudioTrack>();
        foreach (var child in children)
        {
            var mapped = MapAudio(child);
            if (mapped is not null)
            {
                tracks.Add(mapped);
            }
        }
        return new JellyfinPlaylistSummary(playlist.Id, playlist.Name, ownerId, tracks);
    }

    public static JellyfinAudioTrack? MapAudio(BaseItem item)
    {
        if (item is not Audio audio)
        {
            return null;
        }
        string? mbid = null;
        string? isrc = null;
        if (audio.ProviderIds is not null)
        {
            audio.ProviderIds.TryGetValue(nameof(MetadataProvider.MusicBrainzTrack), out mbid);
            if (string.IsNullOrWhiteSpace(mbid))
            {
                audio.ProviderIds.TryGetValue("MusicBrainzRecording", out mbid);
            }
            audio.ProviderIds.TryGetValue("Isrc", out isrc);
            if (string.IsNullOrWhiteSpace(isrc))
            {
                audio.ProviderIds.TryGetValue("ISRC", out isrc);
            }
        }
        int? durationSec = audio.RunTimeTicks is > 0
            ? (int)Math.Round(TimeSpan.FromTicks(audio.RunTimeTicks.Value).TotalSeconds)
            : null;
        var allArtists = audio.Artists
            .Concat(audio.Artists.Count > 0 ? Array.Empty<string>() : audio.AlbumArtists)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var artist = allArtists.FirstOrDefault() ?? string.Empty;
        return new JellyfinAudioTrack(
            audio.Id,
            audio.Name ?? string.Empty,
            artist,
            audio.Album ?? string.Empty,
            audio.ProductionYear,
            durationSec,
            mbid,
            string.IsNullOrWhiteSpace(isrc) ? null : isrc.Trim(),
            allArtists.Count > 0 ? allArtists : null);
    }
}
