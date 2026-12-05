# How it works

MelodyBrain is a discovery layer beside Jellyfin or Navidrome. It does not host
your files and it does not replace your music server.

## The model

Each release ships an offline vector index of tracks and artists. Lite covers
1,000,000 tracks with 64 dimensions. Deep covers 5,000,000 tracks with 128
dimensions. The index is read-only at runtime and inference runs on the CPU.

A seed track is resolved to a track id, then the local index returns nearby
tracks. A second stage ranks those candidates with your own history and
feedback.

## What the ranker uses

- Recent completed plays and replays.
- Early skips and mid skips. A single early skip is a mild signal. Repeated
  skips on the same track or artist carry more weight.
- Favorites and explicit `Less like this` feedback.
- A recent-play cooldown, so the same track does not return immediately.
- An optional time-of-day profile built from the current morning, afternoon,
  evening or night listening.
- Old plays and skips after the raw 180-day history is pruned. They are kept in
  a compact aggregate table with a lower weight than recent events.

The result is a short reason on each row, such as `Familiar favorite`,
`Matches your recent plays`, `Skipped before` or `New discovery`.

## Discovery outside the library

Song Radio, Discover Weekly and Daily Mixes can return tracks that are not in
your library. The `In library` and `Missing` badges show which is which.
Missing tracks can be sent to MelodyBridge Downloads, or to your own downloader
through the open webhook contract.

## Smart Shuffle and autoplay

Smart Shuffle works with any player because it writes a separate server
playlist. It spaces artists, inserts a discovery every few tracks, and never
changes the source playlist. Live autoplay is a Jellyfin-only option: it waits
until a supported session passes halfway through a track, then adds a small
batch with `PlayLast`. Paused sessions and sessions without media control are
left alone.

## Your data

Settings, library matches, listening events, feedback and queue actions live in
one SQLite file under `/app/data`. Raw listening events are pruned after 180
days. The aggregate table keeps the long-term counts. Model files are read-only.
