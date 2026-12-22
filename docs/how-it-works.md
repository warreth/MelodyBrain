# How it works

MelodyBrain is a small local service with three jobs: match your library to a track model, build recommendations, and personalize the order.

## The model

The model is a bundle with a SQLite file of track metadata and two USearch indexes, one for tracks and one for artists. Tracks carry a vector of 64 dimensions in Lite or 128 in Deep, plus MBIDs, ISRCs, release years, popularity and tags.

A bundle is built offline from public ListenBrainz listening data and MusicBrainz metadata. No audio is stored in the bundle. The browser only receives track metadata from the API.

Lite covers 1,000,000 tracks. Deep covers 5,000,000. The same manager installs both, and switching a bundle does not change the database schema.

## Seed resolution

A search or a radio request resolves to a track in this order:

1. Recording MBID.
2. ISRC.
3. A normalized title and artist lookup.
4. An artist fallback.

Radio uses the seed vector to ask USearch for nearby tracks. A small K-Means step groups multiple seeds for playlist extension and Daily Mixes. The candidate set is filtered for known seeds, recently played tracks and your library when you ask for outside-library discovery.

## Diversity and short results

A raw USearch result can be dominated by one artist. Recommendations apply two rules: a maximum number of tracks per primary artist and per raw artist id, and no two tracks by the same artist next to each other.

If the strict pass returns too few tracks, a second pass asks for 350 candidates per seed vector and relaxes the artist limit in steps: 2, then 3, then 4, then no limit while the no-adjacent rule is dropped last. Duplicates are removed at every step. A warning is returned when even the fallback cannot fill the request.

## Personal ranking

`PersonalReranker` runs in the same request as retrieval. It reads a cached taste profile built from:

- Completed plays, replays and synced plays.
- Early and mid skips.
- Explicit `less_like` feedback.
- Favorites imported from Jellyfin or OpenSubsonic.
- The current time slot, when time awareness is enabled.
- Long-term aggregates older than 180 days.

The profile produces a weighted taste vector, per-track and per-artist affinity, skip penalties, a familiarity mix and a short reason for each result, such as "Matches your recent plays" or "New discovery". In Explore and playlist builders, Familiarity splits library tracks against new tracks outside your library. In live queues (which can only play files already in your library), Familiarity balances played favorites against unplayed or freshly downloaded library tracks, while MelodyBridge queues new discoveries in the background when enabled.

## Listening history

Events pushed from connected plugins live in `listening_events` with track, artist, start time (normalized to UTC), listened seconds, completion ratio and classifier result. You can also import full Spotify Extended Streaming History `.zip` archives or official ListenBrainz `.zip` exports up to 250 MB, or run an incremental ListenBrainz API sync with background progress and cancellation.

Same-source plays deduplicate within 2 minutes so legitimate replays still count. Cross-source plays (for example, Jellyfin or Navidrome plugins running alongside ListenBrainz) deduplicate by track ID, MBID, server item ID, or normalized artist/title within a 5 to 10 minute window scaled to track length, keeping the richer plugin event when both exist.

Zip and archive uploads stream entry by entry (`.json`, `.jsonl`, `.ndjson`, `.csv`), enforce entry count, uncompressed byte limits, and path-traversal guards, and store plays in batches with deduplication. Raw events older than 180 days are folded into `listening_aggregates` so long-term taste survives pruning.

## Playlist extender &amp; Smart Shuffle

Playlists synced from Jellyfin or Navidrome plugins can be extended or Smart Shuffled (`<name> (Extended)` or `<name> (Smart Shuffle)` by default). Updating an existing playlist in place is also supported and stores a reversible snapshot (`playlist_action_snapshots`). Clicking Undo queues a restore action for the connected server plugin without MelodyBrain holding server credentials.

## Live queues, Finamp, and AudioMuse-AI compatibility

Smart Queue triggers when 0 or 1 song remains in the queue and the current song passes your trigger percentage. Smart Shuffle inserts a recommendation every N tracks during shuffled playback. Both exclude tracks already in the active queue, recently played tracks (last 6 hours), and previously injected tracks. On very small libraries where that leaves zero candidates, the Hub falls back to relaxing only the recent-play filter while still excluding explicit queue items.

The Jellyfin plugin supports Finamp Desktop and Mobile Radio modes (`Similar`, `Continuous`, and `Album Mix`) plus Jellyfin Web/Desktop (`InstantMix`, `More Like This`, and playlist tools) via `/Items/*/InstantMix`, `/Albums/*/Similar`, `ILocalSimilarItemsProvider`, and `/AudioMuseAI/*`. When a client queries `InstantMix` or `/AudioMuseAI/similar_tracks` directly, the plugin records that client/device as active and defers server-side Smart Queue injection for 45 minutes so the queue is never filled twice. Players without AudioMuse or remote queue support work through Discover Weekly, Daily Mixes, Extended, and Smart Shuffle playlists created directly in the MelodyBrain UI.

## Downloads and automatic cleanup

MelodyBrain sends missing recommendation requests to MelodyBridge over `/api/v1/tracks/request` with zero API keys. New tracks land in `Downloads` by default. Hearting a track or adding it to a playlist keeps it permanently; skipped previews expire automatically according to MelodyBridge retention rules. MelodyBrain never deletes audio files itself.

## Automation

The worker runs Discover Weekly and Daily Mixes on the schedule set in the web UI. It uses the same recommendation service as the manual buttons and updates the existing MelodyBrain playlist in place. Missing-track downloads are optional and capped per run.
