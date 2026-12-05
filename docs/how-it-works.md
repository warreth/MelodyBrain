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

The profile produces a weighted taste vector, per-track and per-artist affinity, skip penalties, a familiarity mix and a short reason for each result, such as "Matches your recent plays" or "New discovery". The familiarity mix decides how many known and new tracks end up in the list.

## Listening history

Events live in `listening_events` with the track, artist, start time, listened seconds, completion ratio and classifier result. The web UI can import a Spotify Extended Streaming History zip, a JSON file, a CSV file, or public ListenBrainz listens.

The zip importer reads every `.json` and `.csv` entry, skips other files and paths that try to escape the archive, and refuses archives that are too large, contain too many entries or decompress past the safety limits.

Raw events are pruned after 180 days. Before deletion they are folded into `listening_aggregates` by user, track MBID or track id and artist. The reranker reads the aggregate counts at a lower weight, so long-term taste survives the cleanup without keeping every raw event forever.

## Smart Shuffle and autoplay

Smart Shuffle reads a server playlist, maps its tracks to the model, shuffles with artist spacing and inserts one discovery every N tracks. It writes a separate `<name> (Smart Shuffle)` playlist and never edits the source.

Live Autoplay only works on Jellyfin sessions with media control. Once a track passes halfway, MelodyBrain asks for a short radio, maps available tracks through the library cache and appends them to the session. Missing tracks can be prefetched through MelodyBridge within a daily limit. Paused sessions and unsupported clients are left alone.

## Downloads

MelodyBrain talks to MelodyBridge through `/api/v1/*` with an `X-Api-Key` header. Missing tracks go to the `Downloads` playlist by default, or another playlist you choose. When the bridge already has a track in the requested quality it answers with `already_exists`, and MelodyBrain stops polling.

Favorites and playlist additions are promoted by MelodyBridge and stay. Unused previews are removed by its retention rule. MelodyBrain never deletes audio files.

## Automation

The worker runs Discover Weekly and Daily Mixes on the schedule set in the web UI. It uses the same recommendation service as the manual buttons and updates the existing MelodyBrain playlist in place. Missing-track downloads are optional and capped per run.
