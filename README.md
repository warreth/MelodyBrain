# MelodyBrain

Discover music outside your Jellyfin or Navidrome library, download the picks automatically, and clean up the ones you skip.

MelodyBrain runs a local 1M or 5M track model ranked by your own plays, skips, and favorites. When paired with MelodyBridge, missing recommendations download quietly in the background. Heart or add a track to keep it; everything else expires automatically.

![MelodyBrain core workflow: Jellyfin playback, local 1M discovery, auto-download queue, and MelodyBridge Downloads](site/assets/demo/melodybrain-loop.gif)

![Song Radio with real Lite model results](site/assets/screenshots/song-radio.png)

## What it does

- **Auto-download and auto-clean**: MelodyBrain automatically detects a running MelodyBridge instance (including local Docker/host networks via `host.docker.internal`) with zero API keys. Missing recommendations queue to MelodyBridge; favorites and playlist additions stay while unused previews expire by retention rules.
- **Discovery outside your library**: Song Radio, Discover Weekly, Daily Mixes, and Running/BPM playlists powered by a local CPU vector model (1M Lite or 5M Deep).
- **Smart Queue and Smart Shuffle**: Smart Queue appends playable tracks when 0 or 1 song remains in the queue and playback passes your trigger percentage. Smart Shuffle weaves recommendations between shuffled songs. Both balance played favorites against unplayed or freshly downloaded library tracks, exclude queued or recent plays, and save snapshots for one-click playlist Undo.
- **Native Finamp, Jellyfin Web, and Navidrome support**: `InstantMix`, `/Albums/*/Similar`, `More Like This`, and `/AudioMuseAI/*` work out of the box for Finamp (Similar, Continuous, Album Mix), Jellyfin Web/Desktop, and Symfonium. Navidrome adds OpenSubsonic `sonicSimilarity` for Symfonium, Feishin, and Tempus. Chained Finamp Continuous Radio calls stay separate from home-screen mix refreshes, and both Smart Queue and Live Smart Shuffle pause automatically when a client runs its own radio mode so tracks are never queued twice.
- **Works with every other player too**: apps that do not support AudioMuse or remote queue control can still use Discover Weekly, Daily Mixes, Extended playlists, and Smart Shuffle playlists built directly in the MelodyBrain UI and synced to your server.
- **Live Now Playing and built-in bug reporting**: Overview auto-refreshes with live playback state, on-demand album artwork when the web UI is open, and MelodyBridge storage budget controls. Use the Feedback button to export a redacted diagnostics JSON bundle and open a prefilled GitHub issue or feature request.
- **Local personalization with cross-source dedup**: plays, skips, favorites, `Less like this`, Spotify exports, and scheduled ListenBrainz sync stay on your hardware. Full ListenBrainz imports use the official Export API when a user token is provided, ongoing sync defaults to daily, archive uploads run in the background even if you close the tab, and cross-source plays deduplicate automatically.
- **Plain-text Activity log**: see every recommendation, queue choice, download, and sync decision clearly (including Finamp Similar vs Continuous badges, expandable full track lists, and hover titles), with an optional developer toggle for raw payloads.
- **Zero stored passwords**: thin Jellyfin and Navidrome plugins push metadata and events to your Hub URL without sharing server credentials.
- **Themes, live popovers, and visual setup**: 5 high-contrast themes (Midnight Navy, Glacier Light, Porcelain Rose, Charcoal Crimson, High Contrast) with accent colors, live `?` popovers that insert your active settings in plain English, a 4-step Setup guide, and a visual server plugin wizard.


## Models

| Tier | Tracks | Vector size | Use case |
| --- | ---: | ---: | --- |
| Lite | 1M | 64 | Small servers and quick updates |
| Deep | 5M | 128 | Larger libraries and deeper discovery |

The model manager downloads the bundle from Hugging Face and installs it without a restart. The public dataset currently carries the Lite beta bundle. Deep uses the same manager when its manifest includes it.

Measured on the Lite beta with 1,000,000 tracks and 64 dimensions:

- 255 MB download, 542 MB unpacked.
- 62.1% ISRC coverage and 78.2% tag coverage.
- 3.6 ms p50 and 9.2 ms p95 seed resolution on local loopback.
- About 421 MB peak API memory.

## Quick start

You need Docker and a music server. Start MelodyBrain, open it, install a model in Settings, Model, then add your server.

```bash
mkdir melodybrain && cd melodybrain
wget https://brain.melodybridge.app/compose.yml
docker compose up -d
```

Open <http://localhost:8080>. Follow the first-install Setup guide to download Lite 1M, copy your local Hub URL for the Jellyfin or Navidrome plugin, and test MelodyBridge. The compose file uses `ghcr.io/warreth/melodybrain:latest`; switch to `:beta` for the beta channel. It keeps state in `./data` and models in `./models`, both next to the compose file. The entrypoint creates them and gives them to `PUID:PGID`, 1000 by default, so no manual `mkdir` or `chown` is needed.

For a complete stack with MelodyBridge and FlareSolverr on one network:

```bash
wget https://brain.melodybridge.app/compose-stack.yml
docker compose -f compose-stack.yml up -d
```

MelodyBrain runs on <http://localhost:8080>, MelodyBridge on <http://localhost:3333>. Both services run credential-free on the local Docker network, and MelodyBrain is pre-configured to reach MelodyBridge at `http://melodybridge:3333` with zero API keys.

If you already run MelodyBridge, or use your own downloader, use the standalone file. For another downloader, choose `Custom webhook` in Settings and point it at that service.

## Server plugins & client apps

MelodyBrain never stores Jellyfin or Navidrome credentials. Install the matching server plugin and point it at your local Hub URL:

- **Navidrome (`melodybrain.ndp`)**: Enable plugins in `navidrome.toml`, drop [melodybrain.ndp](plugins/navidrome/README.md) into your plugins folder, open **Settings -> Plugins -> MelodyBrain**, approve the HTTP host permission (`requiredHosts: ["*"]`), and set Hub URL (`http://melodybrain:8080` in Docker, or your host/port). Implements OpenSubsonic `sonicSimilarity` (v1) (`GetSonicSimilarTracks` and `FindSonicPath` backed by `POST /api/v1/recommend/path`) plus `getSimilarSongs2`, enabling **Symfonium**, **Feishin**, and **Tempus**.
- **Jellyfin (`MelodyBrain.JellyfinPlugin`, 12.4.x)**: In **Dashboard -> Plugins -> Repositories -> +**, add `https://brain.melodybridge.app/plugins/jellyfin/manifest.json`, install **MelodyBrain** from the catalog, and **Restart Jellyfin**. Then open **Dashboard -> Plugins -> MelodyBrain**, enter your Hub URL, click **Test connection**, and click **Sync library now**. Includes native `InstantMix`, `/Albums/*/Similar`, Jellyfin `More Like This` (`ILocalSimilarItemsProvider`), and `/AudioMuseAI/*` compatibility routes (`EnableAudioMuseCompatApi`, on by default; disable if AudioMuse-AI is already installed) so **Finamp** (Desktop and Mobile Radio modes), **Jellyfin Web/Desktop**, and **Symfonium** work natively. Other apps without AudioMuse or remote queue support work through playlists built in the MelodyBrain UI.

## Documentation

- [Installation](docs/installation.md)
- [How it works](docs/how-it-works.md)
- [Architecture](docs/architecture.md)
- [Guide](https://brain.melodybridge.app/guide.html)
- [Product site](https://brain.melodybridge.app)
- [MelodyBridge](https://melodybridge.app)

## License

The code is [AGPL-3.0](LICENSE). The models are CC BY-NC-SA 4.0 and are trained from public ListenBrainz listening data and MusicBrainz metadata. Review the upstream terms before redistributing a derived model.
