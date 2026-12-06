# MelodyBrain Jellyfin Plugin (`MelodyBrain.JellyfinPlugin`)

Thin Jellyfin 10.10 (`.NET 8`) plugin that connects Jellyfin to your local MelodyBrain Hub API (`/api/v1/*`) without polling or triggering library scans.

## Supported Jellyfin Versions

- **Targets Jellyfin 10.10.x (`net8.0`, `targetAbi: 10.10.0.0`)** built against `Jellyfin.Controller` and `Jellyfin.Model` `10.10.7`.
- Newer server branches such as Jellyfin 10.11+ require `.NET 9`.

## Features

- **Zero-Polling Playback & Skip Tracking**: Hooks `ISessionManager` (`PlaybackStart`, `PlaybackProgress`, `PlaybackStopped`) for Audio items and `IUserDataManager.UserDataSaved` for favorites, classifying `early_skip`, `mid_skip`, `completed`, and `replayed` in memory.
- **Debounced Read-Only Sync**: Pushes audio item metadata, playlists, and favorites on scheduled tasks and debounced library updates. Never writes files to disk and never calls Jellyfin library refresh APIs.
- **Safe Playlist Extend, Smart Shuffle & Undo**: Applies queued changes from MelodyBrain's Web UI and exposes direct **Extend playlist**, **Smart shuffle**, and **Undo** actions in Dashboard (**Plugins -> MelodyBrain**) and via `/MelodyBrain/*` plugin API routes.
- **Optional Web UI Action Script**: Serves a lightweight client helper at `/MelodyBrain/web/melodybrain-jellyfin.js` compatible with Jellyfin File Transformation. All playlist tools also work out of the box from the plugin's Dashboard settings page with zero Web UI injection.
- **Non-Blocking Native API Note**: Because Jellyfin 10.10 does not expose a third-party `IMusicManager` extension hook for the built-in *Instant Mix* menu item, Instant Mix recommendations are surfaced via `/MelodyBrain/similar` and playlist actions in Dashboard / Web UI without mutating Jellyfin core assemblies.

## Quick Install (< 2 minutes)

1. In Jellyfin Dashboard, go to **Plugins -> Repositories -> +**, add `MelodyBrain`, and paste the repository manifest URL from Releases (or unzip `melodybrain-jellyfin-<version>.zip` into `/config/plugins/MelodyBrain/` and restart Jellyfin).
2. Open **Dashboard -> Plugins -> MelodyBrain**.
3. Set **MelodyBrain Hub URL** (default `http://melodybrain:8080`, or e.g. `http://melodybrain:8090` if customized), click **Test connection**, click **Save**, and click **Sync library now**.

## Build & Test

```bash
dotnet build MelodyBrain.JellyfinPlugin.sln -c Release
dotnet test MelodyBrain.JellyfinPlugin.sln -c Release
./build.sh 0.1.0
```
