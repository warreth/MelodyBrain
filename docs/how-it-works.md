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

The profile produces a weighted taste vector, per-track and per-artist affinity, skip penalties, a familiarity mix, and a short reason for each result, such as "Matches your recent plays" or "New discovery".

### Familiarity slider and what familiar means

The Familiarity slider runs from `0%` to `100%`, and what "familiar" means depends on whether you are browsing recommendations or playing a live queue:

- **Explore, Song Radio, Discover Weekly, Daily Mixes, and Playlist Extend (`FamiliarityMix`, default `60%`; Discover Weekly Hub default `20%`)**: "Familiar" means tracks already matched in your synced music server library. Setting the slider to `0%` returns 100% new discoveries outside your library. Setting it to `100%` returns only tracks already in your library. The default `60%` aims for roughly 60% library tracks and 40% new discoveries outside your library.
- **Live Queues (`SmartQueueFamiliarityMix`, default `50%`; `SmartShuffleFamiliarityMix`, default `60%`)**: Live queues can only play audio files that already exist on your media server, so "Familiar" means tracks in your library that you have already played or favorited. "Fresh" means unplayed library tracks or newly auto-downloaded tracks (downloads from the last 14 days receive a freshness boost). At `100%`, live queues lean toward comfort favorites you have played or liked. At `0%`, they lean toward unplayed or recently downloaded tracks in your library. When `AutoPrefetchMissing` is enabled and `SmartQueueFamiliarityMix` is below `100%`, MelodyBrain also sends missing discoveries to MelodyBridge in the background so they are ready on future runs.

## Listening history

Events pushed from connected plugins live in `listening_events` with track, artist, start time (normalized to UTC), listened seconds, completion ratio and classifier result. You can also import full Spotify Extended Streaming History `.zip` archives or official ListenBrainz `.zip` exports up to 250 MB, or run an incremental ListenBrainz API sync with background progress and cancellation.

Same-source plays deduplicate within 2 minutes so legitimate replays still count. Cross-source plays (for example, Jellyfin or Navidrome plugins running alongside ListenBrainz) deduplicate by track ID, MBID, server item ID, or normalized artist/title within a 5 to 10 minute window scaled to track length, keeping the richer plugin event when both exist.

Zip and archive uploads stream entry by entry (`.json`, `.jsonl`, `.ndjson`, `.csv`), enforce entry count, uncompressed byte limits, and path-traversal guards, and store plays in batches with deduplication. Raw events older than 180 days are folded into `listening_aggregates` so long-term taste survives pruning.

## Playlist extender &amp; Smart Shuffle

Playlists synced from Jellyfin or Navidrome plugins can be extended or Smart Shuffled (`<name> (Extended)` or `<name> (Smart Shuffle)` by default). Updating an existing playlist in place is also supported and stores a reversible snapshot (`playlist_action_snapshots`). Clicking Undo queues a restore action for the connected server plugin without MelodyBrain holding server credentials.

## Live queues, Finamp, and AudioMuse-AI compatibility

MelodyBrain handles recommendations in three ways depending on your player app and playback mode.

### AudioMuse vs Smart Shuffle vs Smart Queue

- **AudioMuse compatibility (`EnableAudioMuseCompatApi`, on by default in the Jellyfin plugin) and native InstantMix / OpenSubsonic**: Used directly by apps that have built-in radio or mix buttons, such as Finamp, Jellyfin Web/Desktop, Symfonium, Feishin, and Tempus. When a player queries `/Items/*/InstantMix` or `/AudioMuseAI/similar_tracks`, the Jellyfin plugin marks that device as active and pauses server-side Smart Queue for 45 minutes so tracks are never queued twice.
- **Smart Queue (`SmartQueueEnabled`, server-side autoplay)**: Runs inside the Jellyfin plugin on active sessions that support remote media control (`SupportsMediaControl = true`). When your queue is about to run out, it appends library tracks automatically. Like AudioMuse detection, Smart Queue pauses for 45 minutes if a client uses AudioMuse or InstantMix directly, or if a client ignores remote `PlayLast` commands twice in a row.
- **Smart Shuffle (`SmartShuffleLiveEnabled` and UI Playlist Smart Shuffle)**: Works in two places. Live Smart Shuffle (`SmartShuffleLiveEnabled`) runs on controllable Jellyfin sessions when shuffle is on and at least 2 tracks are in the queue, inserting 1 similar library track (`PlayNext` or `PlayLast`) every N tracks (`SmartShuffleInsertEvery`, default `3`, range `1` to `20`). UI Playlist Smart Shuffle works for every player, including apps that block AudioMuse or lack remote queue control: pick any synced playlist in the MelodyBrain UI, weave recommendations in, and sync the playlist back to Jellyfin or Navidrome with a reversible Undo snapshot.

### Smart Queue triggers

Smart Queue only adds tracks when both of these conditions are true:

1. Remaining tracks in the queue after the current song is **0 or 1**.
2. Playback progress of the current song passes your **trigger percentage** slider (`SmartQueueTriggerPercent`, range `10%` to `95%`, default `50%`).

When both conditions hold, the plugin appends `SmartQueueBatchSize` playable library tracks (default `4`, range `1` to `15`) using `PlayLast`. It excludes tracks already in the queue, tracks played in the last 6 hours, and previously injected tracks. On very small libraries where those filters leave zero candidates, the Hub relaxes only the recent-play filter while still keeping explicit queue items out.

### Supported apps: Finamp, Jellyfin Web, and other players

- **Finamp (Desktop and Mobile)**: Natively supported across Radio modes (`Similar`, `Continuous`, and `Album Mix`) using `/Items/*/InstantMix`, `/Albums/*/Similar`, and `/AudioMuseAI/*`.
- **Jellyfin Web and Desktop**: Natively supported for `InstantMix`, `More Like This` (`ILocalSimilarItemsProvider`), live Smart Queue, and live Smart Shuffle.
- **Symfonium, Feishin, and Tempus**: Natively supported via Navidrome OpenSubsonic (`sonicSimilarity` and `getSimilarSongs2` in `melodybrain.ndp`), and Symfonium also works through Jellyfin InstantMix/AudioMuse.
- **Other apps without AudioMuse or remote queue control**: Third-party Subsonic, Jellyfin, DLNA, or MPD players that disallow AudioMuse connections still work by using the MelodyBrain web UI. Search or open Song Radio in MelodyBrain to add songs or queue downloads, or generate Discover Weekly, Daily Mixes, Extended, Running BPM, and Smart Shuffle playlists directly in the UI and sync them to your Jellyfin or Navidrome server.

## Downloads and automatic cleanup

MelodyBrain sends missing recommendation requests to MelodyBridge over `/api/v1/tracks/request` with zero API keys. New tracks land in `Downloads` by default. Hearting a track or adding it to a playlist keeps it permanently; skipped previews expire automatically according to MelodyBridge retention rules. MelodyBrain never deletes audio files itself.

## Automation

The worker runs Discover Weekly and Daily Mixes on the schedule set in the web UI. It uses the same recommendation service as the manual buttons and updates the existing MelodyBrain playlist in place. Missing-track downloads are optional and capped per run.
