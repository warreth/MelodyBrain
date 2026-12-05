# MelodyBrain

Self-hosted music discovery for Jellyfin and Navidrome.

A self-hosted library can already do almost everything Spotify does. AudioMuse-AI
is good at finding tracks that sound like the music you own. What was still
missing was a good answer to the next question: what should I play that is not
in my library yet?

MelodyBrain closes that gap. It ships a 1M or 5M track discovery model that runs
offline, ranks candidates with your own plays, skips and feedback, and puts the
result in a web UI that feels like a music app rather than a search tool.

Tracks you do not own are marked as missing. Live Autoplay can cache a few
through MelodyBridge and add them to the queue on a later pass. Add one to a
playlist and MelodyBridge downloads it in the quality you chose and adds it to
your library. Favorites and playlist additions stay in the library and are
upgraded once, and the rest of the Downloads cache is cleaned up by the
retention rule.

![Song Radio with real Lite model results](site/assets/screenshots/song-radio.png)

## What it does

- Song Radio, Discover Weekly and Daily Mixes, including scheduled runs.
- Discovery outside your library from a local vector model. Lite covers 1M
  tracks, Deep covers 5M. No cloud account and no GPU is needed at runtime.
- Local personalization from plays, early skips, favorites, `Less like this`
  and optional ListenBrainz or Spotify history import.
- Smart Shuffle for Jellyfin, Finamp, Symfonium and Navidrome, with an optional
  live autoplay mode for Jellyfin clients that support media control.
- Missing tracks can be cached, queued and downloaded through MelodyBridge in
  the quality you chose. Any downloader that implements the open webhook
  contract works too.

![Taste and activity in the local web UI](site/assets/screenshots/taste-activity.png)

## Models

| Tier | Tracks | Vector size | Use case |
| --- | ---: | ---: | --- |
| Lite | 1M | 64 | Small servers and quick updates |
| Deep | 5M | 128 | Larger libraries and deeper discovery |

Measured on the Lite beta with 1,000,000 tracks and 64 dimensions:

- 255 MB download, 542 MB unpacked.
- 62.1% ISRC coverage and 78.2% tag coverage.
- 3.6 ms p50 and 9.2 ms p95 seed resolution on local loopback.
- About 421 MB peak API memory.

## Quick start

You need Docker, a music server and an unpacked model bundle. The compose file
uses the published MelodyBrain image and includes MelodyBridge for downloads.
Replace `:latest` with `:beta` if you want the beta channel.

```yaml
services:
  melodybrain:
    image: ghcr.io/warreth/melodybrain:latest
    # Use :beta for the beta channel.
    container_name: melodybrain
    restart: unless-stopped
    environment:
      TZ: Europe/Brussels
      ASPNETCORE_URLS: http://+:8080
      Model__Path: /app/model
      Updater__ManifestUrl: /app/updater/manifest.json
      Updater__ModelsRoot: /app/models
      Updater__Tier: lite
      Config__Path: /app/data/app_config.sqlite
      DOWNLOADER_URL: http://melodybridge:3333
      MELODYBRIDGE_API_KEY: "${MELODYBRIDGE_API_KEY:?Set MELODYBRIDGE_API_KEY in .env}"
    ports:
      - "127.0.0.1:8080:8080"
    volumes:
      - ./model:/app/model:ro
      - ./model:/app/updater:ro
      - melodybrain_data:/app/data
      - melodybrain_models:/app/models

  # Already run MelodyBridge or use your own downloader? Remove this service
  # and the two downloader variables above.
  melodybridge:
    image: ghcr.io/warreth/melodybridge:latest
    container_name: melodybridge
    restart: unless-stopped
    environment:
      MELODYBRIDGE_API_KEY: "${MELODYBRIDGE_API_KEY:?Set MELODYBRIDGE_API_KEY in .env}"
      MELODYBRIDGE_DB: /app/state/melodybridge.db
    volumes:
      - ./melodybridge-data/music:/music
      - ./melodybridge-data/playlists:/app/playlists
      - ./melodybridge-data/app:/app/state
    ports:
      - "127.0.0.1:3333:3333"

volumes:
  melodybrain_data:
  melodybrain_models:
```

Download `melodybrain-lite.tar.zst` and `manifest.json` from the
[model dataset](https://huggingface.co/datasets/wa-th/melodybrain-models),
unpack the bundle into `./model`, create the env file and set a shared API key:

```bash
cp .env.example .env
openssl rand -hex 32
# Put the output in MELODYBRIDGE_API_KEY in .env, then:
docker compose up -d
```

Open <http://localhost:8080>, add your Jellyfin or Navidrome server in Settings,
then pick a track or start a radio. MelodyBridge runs on
<http://localhost:3333> and keeps the Downloads playlist, playlist sync and the
managed Jellyfin library.

The full [docker-compose.yml](docker-compose.yml) adds the same two services with
the security options and bind mounts. If you already run MelodyBridge, or use
your own downloader, remove the `melodybridge` service and the `DOWNLOADER_URL`
and `MELODYBRIDGE_API_KEY` lines from the `melodybrain` service. For your own
downloader, choose `Custom webhook` in Settings and point it at that service.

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
