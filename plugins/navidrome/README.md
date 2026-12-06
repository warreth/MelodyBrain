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
2. Download `melodybrain.ndp` from Releases (or build it via `./build.sh`) and drop it into your Navidrome plugins folder.
3. Open Navidrome **Settings -> Plugins**, enable **MelodyBrain**, set **MelodyBrain Hub URL** (default `http://melodybrain:8080`, or e.g. `http://melodybrain:8090` if customized), and grant the requested HTTP host permission for your local Hub address.

## Current Navidrome WASM Platform Limits

- **No library deletion webhook**: Navidrome's PDK scheduler pulls read-only album lists periodically (`*/30 * * * *`) with `replaceAll: true` rather than listening to file deletion events.
- **Primary user scope for playlists**: Navidrome's WASM Subsonic PDK does not provide per-request caller context inside scheduled callbacks, so playlist syncs and pending Hub playlist actions (`create_playlist`, `replace_playlist_tracks`, `upsert_playlist`, `delete_playlist`) run under the first Navidrome user returned by `ListUsers` (favorites still sync per user via `getStarred2?u=<user>`).
- **Network host approvals**: When running MelodyBrain on a private Docker/LAN IP, approve the HTTP host permission inside Navidrome's plugin settings UI or `navidrome plugin edit melodybrain`.

## Build & Test

```bash
go test -v ./...
./build.sh
```

Output archive: `plugins/navidrome/dist/melodybrain.ndp` (containing `manifest.json` + `plugin.wasm`).
