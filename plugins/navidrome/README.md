# MelodyBrain Navidrome Plugin (`melodybrain.ndp`)

Ultra-thin WebAssembly (`.ndp`) plugin for Navidrome's official plugin system.

## Features

- **Native Instant Mix & Similar Songs**: Implements Navidrome's `MetadataAgent` (`SimilarSongsByTrack`, `SimilarSongsByAlbum`, `SimilarSongsByArtist`) and `SonicSimilarity` capabilities against `POST /api/v1/recommend/similar` (`libraryOnly=true`), powering Navidrome, Tempus, Symfonium, and Feishin natively.
- **Realtime Play & Skip Tracking**: Implements `Scrobbler` (`NowPlaying`, `Scrobble`, `PlaybackReport`) to forward completed plays, `early_skip`, and `mid_skip` events to `POST /api/v1/events` without polling.
- **Credential-Free Metadata Sync & Pending Playlist Actions**: Uses Navidrome's scheduled background callback (`scheduler`) and `subsonicapi` permission to sync library tracks, playlists, and starred favorites, and to apply queued playlist copies/updates/undos triggered from MelodyBrain's Web UI.
- **Zero Scan Loops & Non-Blocking**: Never calls Subsonic `startScan`, uses a 4-second HTTP timeout, and fails open so playback is never blocked if MelodyBrain is offline.

## Quick Install (< 2 minutes)

1. Enable plugins in `navidrome.toml` (or `ND_PLUGINS_ENABLED=true`):
   ```toml
   [Plugins]
   Enabled = true
   Folder = "/data/plugins"
   ```
2. Download `melodybrain.ndp` from the matching [GitHub release](https://github.com/warreth/MelodyBrain/releases) (or build it via `./build.sh`) and drop it into your Navidrome plugins folder. Navidrome does not provide a Jellyfin-style remote plugin repository yet, so this direct package install is the supported path.
3. Open Navidrome **Settings -> Plugins**, enable **MelodyBrain**, and set **MelodyBrain Hub URL** (default `http://melodybrain:8080`; change the port only if your Hub uses a different one). The manifest requests `requiredHosts: ["*"]`, so local Docker, LAN, and custom Hub URLs work without a per-IP host entry; approve the permission if your Navidrome build still prompts.

## Current Navidrome WASM Platform Limits

- **No library deletion webhook**: Navidrome's PDK scheduler pulls read-only album lists periodically (`*/30 * * * *`) with `replaceAll: true` rather than listening to file deletion events.
- **Primary user scope for playlists**: Navidrome's WASM Subsonic PDK does not provide per-request caller context inside scheduled callbacks, so playlist syncs and pending Hub playlist actions (`create_playlist`, `replace_playlist_tracks`, `upsert_playlist`, `delete_playlist`) run under the first Navidrome user returned by `ListUsers` (favorites still sync per user via `getStarred2?u=<user>`).
- **Network host approvals**: The manifest declares `requiredHosts: ["*"]` so a Hub on a Docker service name, LAN address, or custom port is allowed. If your Navidrome build still shows a host approval prompt, approve it in the plugin settings or with `navidrome plugin edit melodybrain`.

## Build & Test

```bash
go test -v ./...
./build.sh
```

Output archive: `plugins/navidrome/dist/melodybrain.ndp` (containing `manifest.json` + `plugin.wasm`).
