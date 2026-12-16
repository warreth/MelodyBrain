# MelodyBrain

Self-hosted music discovery for Jellyfin and Navidrome.

A self-hosted library can do almost everything Spotify does. AudioMuse-AI is good at finding music you own. The missing piece is discovery: a good answer to "what should I play that is not in my library yet?"

MelodyBrain is that piece. It runs an offline 1M or 5M track model, ranks the results with your own plays and skips, and works like a music app instead of a search page. Missing tracks can be cached for autoplay, or downloaded through MelodyBridge in your chosen quality when you add them to a playlist.

![Song Radio with real Lite model results](site/assets/screenshots/song-radio.png)

## What it does

- Song Radio, Discover Weekly and Daily Mixes with true 0% to 100% Familiarity Mix balancing between library tracks and new discoveries.
- Smart Queue (Autoplay) and Live Smart Shuffle in the Jellyfin plugin, controlled from MelodyBrain Overview or Settings -> Features.
- Discovery outside your library from a local vector model. Lite covers 1M tracks, Deep covers 5M. No cloud account and no GPU at runtime.
- Local personalization from plays, early skips, favorites, `Less like this` and full ListenBrainz or Spotify history imports (zip upload or background ListenBrainz sync with cancel and progress tracking).
- Credential-free Hub API (`/api/v1/*`): thin Jellyfin and Navidrome plugins push library items, playlists and playback events directly to MelodyBrain with zero outbound server logins or API keys.
- Smart Shuffle and playlist extender with explicit copy vs in-place safety and one-click snapshot Undo.
- Running & BPM playlist generator: extend running or workout playlists with similar tracks verified at an exact BPM or tempo range (e.g. `170` or `170-175` BPM), choosing library-only, mixed, or new music only.
- Missing tracks can be queued through MelodyBridge over your local network with zero API keys. Favorites and playlist tracks stay; previews are cleaned up. Any downloader that implements the open webhook contract works too.
- Light and dark themes. The UI follows your system preference and remembers your choice.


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
- **Jellyfin (`MelodyBrain.JellyfinPlugin`, 12.4.x)**: In **Dashboard -> Plugins -> Repositories -> +**, add `https://brain.melodybridge.app/plugins/jellyfin/manifest.json`, install **MelodyBrain** from the catalog, and **Restart Jellyfin**. Then open **Dashboard -> Plugins -> MelodyBrain**, enter your Hub URL, click **Test connection**, and click **Sync library now**. Includes native `InstantMix` middleware plus an optional `/AudioMuseAI/*` compatibility API (`EnableAudioMuseCompatApi`, on by default; disable if AudioMuse-AI is already installed) so **Finamp** and **Symfonium** work out of the box alongside the [Jellyfin plugin](plugins/jellyfin/README.md).

## Documentation

- [Installation](docs/installation.md)
- [How it works](docs/how-it-works.md)
- [Architecture](docs/architecture.md)
- [Guide](https://brain.melodybridge.app/guide.html)
- [Product site](https://brain.melodybridge.app)
- [MelodyBridge](https://melodybridge.app)

## License

The code is [AGPL-3.0](LICENSE). The models are CC BY-NC-SA 4.0 and are trained from public ListenBrainz listening data and MusicBrainz metadata. Review the upstream terms before redistributing a derived model.
