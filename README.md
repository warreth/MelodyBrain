# MelodyBrain

Self-hosted music discovery for Jellyfin and Navidrome.

A self-hosted library can already do almost everything Spotify does. AudioMuse-AI
is good at finding tracks that sound like the music you own. What was still
missing was a good answer to the next question: what should I play that is not
in my library yet?

MelodyBrain closes that gap. It ships a 1M or 5M track discovery model that runs
offline, ranks candidates with your own plays, skips and feedback, and puts the
result in a web UI that feels like a music app rather than a search tool.

![Song Radio with real Lite model results](site/assets/screenshots/song-radio.webp)

## What it does

- Song Radio, Discover Weekly and Daily Mixes, including scheduled runs.
- Discovery outside your library from a local vector model. Lite covers 1M
  tracks, Deep covers 5M. No cloud account and no GPU is needed at runtime.
- Local personalization from plays, early skips, favorites, `Less like this`
  and optional ListenBrainz or Spotify history import.
- Smart Shuffle for Jellyfin, Finamp, Symfonium and Navidrome, with an optional
  live autoplay mode for Jellyfin clients that support media control.
- Optional MelodyBridge integration, or any downloader that implements the open
  webhook contract, to fetch missing tracks automatically.

![Taste and activity in the local web UI](site/assets/screenshots/taste-activity.webp)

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
uses the published image. Replace `:latest` with `:beta` if you want the beta
channel.

```yaml
services:
  melodybrain:
    image: ghcr.io/warreth/melodybrain:latest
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
    ports:
      - "127.0.0.1:8080:8080"
    volumes:
      - ./model:/app/model:ro
      - ./model:/app/updater:ro
      - melodybrain_data:/app/data
      - melodybrain_models:/app/models

volumes:
  melodybrain_data:
  melodybrain_models:
```

Download `melodybrain-lite.tar.zst` and `manifest.json` from the
[model dataset](https://huggingface.co/datasets/wa-th/melodybrain-models),
unpack the bundle into `./model`, and start the stack:

```bash
docker compose up -d
```

Open <http://localhost:8080>, add your Jellyfin or Navidrome server in Settings,
then pick a track or start a radio.

The full [docker-compose.yml](docker-compose.yml) also includes an optional
MelodyBridge profile. It uses the published image, not a local build path:

```bash
docker compose --profile bridge up -d
```

Set `MELODYBRIDGE_API_KEY` before starting both services. MelodyBridge owns
downloads, playlist sync and the managed Jellyfin library. MelodyBrain only asks
for missing tracks and never deletes audio files.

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
