# MelodyBrain

Self-hosted music discovery for Jellyfin and Navidrome.

A self-hosted library can already do almost everything Spotify does. AudioMuse-AI
is good at finding music you own. The missing piece was discovery: a good answer
to "what should I play that is not in my library yet?"

MelodyBrain is that piece. It runs an offline 1M or 5M track model, ranks the
results with your own plays and skips, and works like a music app instead of a
search page. Missing tracks can be cached for autoplay, or downloaded through
MelodyBridge in your chosen quality when you add them to a playlist.

![Song Radio with real Lite model results](site/assets/screenshots/song-radio.png)

## What it does

- Song Radio, Discover Weekly and Daily Mixes, including scheduled runs.
- Discovery outside your library from a local vector model. Lite covers 1M
  tracks, Deep covers 5M. No cloud account and no GPU is needed at runtime.
- Local personalization from plays, early skips, favorites, `Less like this`
  and optional ListenBrainz or Spotify history import.
- Smart Shuffle for Jellyfin, Finamp, Symfonium and Navidrome, with optional
  Live Autoplay on compatible Jellyfin clients.
- Missing tracks can be cached, queued and downloaded through MelodyBridge.
  Favorites and playlist tracks stay; previews are cleaned up. Any downloader
  that implements the open webhook contract works too.

![Taste and activity in the local web UI](site/assets/screenshots/taste-activity.png)

## Models

| Tier | Tracks | Vector size | Use case |
| --- | ---: | ---: | --- |
| Lite | 1M | 64 | Small servers and quick updates |
| Deep | 5M | 128 | Larger libraries and deeper discovery |

The model manager downloads the bundle from Hugging Face and installs it without
a restart. The public dataset currently carries the Lite beta bundle. Deep uses
the same manager when its manifest includes it.

Measured on the Lite beta with 1,000,000 tracks and 64 dimensions:

- 255 MB download, 542 MB unpacked.
- 62.1% ISRC coverage and 78.2% tag coverage.
- 3.6 ms p50 and 9.2 ms p95 seed resolution on local loopback.
- About 421 MB peak API memory.

## Quick start

You need Docker and a music server. The stack starts MelodyBrain and MelodyBridge.
Open MelodyBrain, install a model in Settings, Model, then add your server.

```yaml
services:
  melodybrain:
    image: ghcr.io/warreth/melodybrain:latest
    # Use :beta for the beta channel.
    container_name: melodybrain
    restart: unless-stopped
    environment:
      TZ: Europe/Brussels
    ports:
      - "127.0.0.1:8080:8080"
    volumes:
      - melodybrain_data:/app/data
      - melodybrain_models:/app/models

  # MelodyBridge is included. Remove it if you already run it or use your own
  # downloader.
  melodybridge:
    image: ghcr.io/warreth/melodybridge:latest
    container_name: melodybridge
    restart: unless-stopped
    volumes:
      # Point this at the music library Jellyfin or Navidrome reads.
      - ./music:/music
      # Default M3U8 output folder for publish jobs.
      - ./melodybridge-data/playlists:/app/playlists
      - melodybridge_state:/app/state
    ports:
      - "127.0.0.1:3333:3333"

volumes:
  melodybrain_data:
  melodybrain_models:
  melodybridge_state:
```

Start the stack:

```bash
docker compose up -d
```

Open <http://localhost:8080>. Install a model in Settings, Model. The manager
downloads the bundle and hot-swaps it. Then add your Jellyfin or
Navidrome server in Settings, Connections and run a library sync.

Settings and models live in Docker volumes. To keep them in host folders, create
them and replace the two volume lines with bind mounts:

```bash
mkdir -p data models
sudo chown -R 1654:1654 data models
```

MelodyBridge runs on <http://localhost:3333>. Open it once, create an API key in
Advanced, API access, then choose MelodyBridge as the downloader in MelodyBrain
Settings, Connections and paste the key. The endpoint is prefilled with
`http://melodybridge:3333`. The `Import from MelodyBridge` button can copy the
shared media connection when credential export is enabled in MelodyBridge
Advanced settings.

If you already run MelodyBridge, or use your own downloader, remove the
`melodybridge` service. For another downloader, choose `Custom webhook` in
Settings and point it at that service.

## Documentation

- [Installation](docs/installation.md)
- [How it works](docs/how-it-works.md)
- [Architecture](docs/architecture.md)
- [Product site](https://brain.melodybridge.app)
- [MelodyBridge](https://melodybridge.app)

## License

The code is AGPL-3.0. The models are CC BY-NC-SA 4.0 and are trained from public
ListenBrainz listening data and MusicBrainz metadata. Review the upstream terms
before redistributing a derived model.
