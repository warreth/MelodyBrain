# MelodyBrain Jellyfin Plugin (`MelodyBrain.JellyfinPlugin`)

Thin Jellyfin 12.4 plugin that connects Jellyfin to your local MelodyBrain Hub API (`/api/v1/*`) without polling or triggering library scans.

## Supported Jellyfin Versions

- **Targets Jellyfin 12.4.x** (`net10.0`, `targetAbi: 12.0.0.0`) and is built against `Jellyfin.Controller` and `Jellyfin.Model` `12.4.0`.
- Jellyfin 10.10 and older use the previous plugin line and are not supported by this package.

## Features

- **Zero-Polling Playback & Skip Tracking**: Hooks `ISessionManager` (`PlaybackStart`, `PlaybackProgress`, `PlaybackStopped`) for Audio items and `IUserDataManager.UserDataSaved` for favorites, classifying `early_skip`, `mid_skip`, `completed`, and `replayed` in memory.
- **Debounced Read-Only Sync**: Pushes audio item metadata, playlists, and favorites on scheduled tasks and debounced library updates. Never writes files to disk and never calls Jellyfin library refresh APIs.
- **Safe Playlist Extend, Smart Shuffle & Undo**: Applies queued changes from MelodyBrain's Web UI and exposes direct **Extend playlist**, **Smart shuffle**, and **Undo** actions in Dashboard (**Plugins -> MelodyBrain**) and via `/MelodyBrain/*` plugin API routes.
- **Optional Web UI Action Script**: Serves a lightweight client helper at `/MelodyBrain/web/melodybrain-jellyfin.js` compatible with Jellyfin File Transformation. All playlist tools also work out of the box from the plugin's Dashboard settings page with zero Web UI injection.
- **Native Finamp, Jellyfin Web, and AudioMuse-AI Support**: Intercepts `/Items/*/InstantMix` (returning the seed track first for Finamp and Jellyfin Web) and `/Albums/*/Similar` (for Finamp Album Mix), registers `ILocalSimilarItemsProvider` for Jellyfin's **More Like This** row, and serves `/AudioMuseAI/*` compatibility routes (`health`, `info`, `similar_tracks`, `similar_artists`, `search_tracks`, `find_path`, `max_distance`, `playlists`, `create_playlist`) without reflection or changes to Jellyfin assemblies. Server-side Smart Queue automatically pauses for 45 minutes when a client queries recommendations directly.

## Install From The Plugin Repository

1. In Jellyfin, open **Dashboard -> Plugins -> Repositories -> +**.
2. Name it `MelodyBrain` and use this repository URL:

   ```text
   https://brain.melodybridge.app/plugins/jellyfin/manifest.json
   ```

3. Save, open the **Catalog**, install **MelodyBrain**, and restart Jellyfin when prompted.
4. Open **Dashboard -> Plugins -> MelodyBrain**.
5. Set **MelodyBrain Hub URL** (default `http://melodybrain:8080`; change the port only if your Hub uses a different one), click **Test connection**, click **Save**, and click **Sync library now**.

## Manual Install

Download `melodybrain-jellyfin-<release>.zip` from the matching [GitHub release](https://github.com/warreth/MelodyBrain/releases), extract `MelodyBrain.JellyfinPlugin.dll` and `meta.json` into a `MelodyBrain` folder inside Jellyfin's plugin directory, and restart Jellyfin. The package intentionally contains only those two files; every Jellyfin and Microsoft.Extensions assembly comes from the host.

## Build & Test

Requires the .NET 10 SDK. MelodyBrain itself stays on .NET 8.

```bash
dotnet test MelodyBrain.JellyfinPlugin.sln -c Release
./build.sh v1.0.0-beta9
./build.sh --print-assembly-version v1.0.0-beta9
```

Pass a release tag such as `v1.0.0-beta9` and the build derives the strict four part Jellyfin plugin version from it (`0.9.0.9` for that tag; see the mapping table at the top of `build.sh`). The zip file name keeps the exact tag. An explicit four part version plus tag (`./build.sh 0.9.0.9 v1.0.0-beta9`) also works for local builds.

The build writes the zip and a repository manifest to `dist/`. The manifest uses the MD5 checksum of the built zip and the release asset URL. On release tags, the `Plugins` workflow attaches the zip and manifest to the GitHub release, then updates both repository manifest copies (`manifest.json` here and `site/plugins/jellyfin/manifest.json`) from the built zip and redeploys the site, so the live plugin repository at `https://brain.melodybridge.app/plugins/jellyfin/manifest.json` stays current without a manual copy step. `update-manifest.py` is the shared implementation used by `build.sh` locally and by the workflow in CI.
