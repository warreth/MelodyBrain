# SPEC.md — MelodyFlow (Offline Music Discovery Engine)

## 1. Doel & Architectuur
Een volledig lokaal draaiende, zelf-gehoste Spotify-achtige muziek-ontdekkingsengine die:
1. Aanbevelingen doet over **1 miljoen (Lite)** of **5 miljoen (Deep)** tracks — inclusief muziek die de gebruiker nog NIET bezit.
2. Draait op pure CPU (< 10 ms per query, laag RAM-verbruik) via memory-mapped vector search (`USearch`) + `SQLite`.
3. Koppelt met bestaande muziekservers (**Jellyfin** én **Navidrome / OpenSubsonic**) om bibliotheek en luistergeschiedenis te lezen en playlists aan te maken.
4. Ontbrekende aanbevolen tracks automatisch kan opvragen via **MelodyBridge** (1-klik standaard in Docker Compose) of een generieke Webhook/Downloader API.
5. Maandelijks automatisch verse modellen traint op **Modal** en publiceert op **Hugging Face**.

## 2. Mappenstructuur (Monorepo)
```text
melodyflow/
├── SPEC.md
├── docker-compose.yml              # All-in-one stack (MelodyFlow + MelodyBridge netwerk)
├── trainer/                        # Python 3.11+ (uv) + Modal trainingspipeline
│   ├── pyproject.toml
│   ├── modal_app.py                # Modal App + maandelijkse Cron + CLI entrypoints
│   └── src/
│       ├── fetch.py                # Dynamisch laatste ListenBrainz Spark + MusicBrainz dumps ophalen
│       ├── prepare.py              # DuckDB streaming opschoning, sessies & deduplicatie
│       ├── train.py                # Hybride embedding (BM25-ALS + Session-Item2Vec + Tag-SVD)
│       ├── export.py               # Exporteer brain.sqlite, vectors.usearch, artists.usearch, manifest.json
│       ├── evaluate.py             # Automatische sanity-check op vaste benchmark-tracks (moet slagen vóór upload)
│       └── publish.py              # Upload naar Hugging Face + super_squash_history()
└── server/                         # C# (.NET 8) ASP.NET Core Minimal API + moderne Web UI
    ├── Dockerfile
    ├── MelodyFlow.sln
    └── src/MelodyFlow.Api/
        ├── Program.cs
        ├── Models/                 # Shared DTO's & Config
        ├── Engine/                 # USearch loader (mmap), SQLite FTS5 fuzzy matcher, recommender & filters
        ├── Updater/                # Hugging Face manifest check, download, SHA256 verify & atomic swap
        ├── Connectors/
        │   ├── IMusicServer.cs     # JellyfinConnector + OpenSubsonicConnector (Navidrome)
        │   └── IDownloader.cs      # MelodyBridgeDownloader + GenericWebhookDownloader
        └── wwwroot/                # Strakke dark-mode Spotify-achtige Web UI (HTML + Tailwind + Alpine.js/Vanilla JS)

```

---

## 3. Trainingspipeline (`trainer/` op Modal)

### 3.1 Compute & Automatisering (Modal)

* **Modal Image:** Debian Slim + Python 3.11 + `duckdb`, `polars`, `numpy`, `scipy`, `scikit-learn`, `implicit`, `gensim`, `usearch`, `huggingface_hub`, `zstandard`, `httpx`, `tqdm`.
* **Resources:**
* `--dev` modus: CPU (8 cores, 16 GB RAM), ~50.000 tracks, max 2–3 min runtime (voor lokaal/snel testen).
* `lite` (1M tracks) & `deep` (5M tracks): GPU `L4` (of `A10G`), `64 GB RAM`, `ephemeral_disk=150 GB` (of Modal Volume voor download-cache).


* **Modal Secret:** `hf-secret` met `HF_TOKEN` en `HF_REPO_ID`.
* **Cron Schedule:** Maandelijks (`modal.Cron("0 3 2 * *")`) traint automatisch `lite` en `deep`, draait `evaluate.py`, en publiceert alleen bij geslaagde check.

### 3.2 Databronnen (100% gratis, niet-commercieel / CC BY-NC-SA 4.0)

* **ListenBrainz Spark Full Dump** (Parquet bestanden via `https://data.metabrainz.org/pub/musicbrainz/listenbrainz/spark/` — altijd dynamisch nieuwste `-full` directory resolven). Bevat `user_id`, `listened_at`, `recording_mbid`, `artist_name`, `track_name`.
* **MusicBrainz Canonical & Core/Derived Dumps** (`https://data.metabrainz.org/pub/musicbrainz/data/fullexport/` en `canonical/` — dynamisch nieuwste resolven) voor:
* Canonical deduplicatie (remasters, compilaties en dubbele releases samenvoegen tot één canonieke track per `(canonical_artist_id, normalized_title)`).
* Metadata: `recording_mbid`, `artist_mbid`, `artist_name`, `track_name`, `release_year`, `isrc` (eerste geldige ISRC), `tags` (top 5 genre/mood-tags).



### 3.3 Hybride 3-Signaal Embedding Algoritme

Gebruik DuckDB voor out-of-core aggregatie en filter ruis weg (min. unieke luisteraars per tier; bijv. top 1.000.000 tracks voor `lite`, top 5.000.000 voor `deep`).

1. **Signaal A — User-Track Collaborative (gewicht 0.50):**
* Bouw sparse matrix `(user_idx, track_idx)` met `log1p(play_count)`.
* Pas **BM25-weging** toe (`implicit.nearest_neighbours.bm25_weight(K1=100, B=0.8)`).
* Train `implicit.als.AlternatingLeastSquares` (factors=64 voor Lite, 128 voor Deep, iterations=20, regularization=0.05) op GPU.
* L2-normaliseer elke item-vector.


2. **Signaal B — Session-Flow (gewicht 0.35):**
* Groepeer listens per `user_id` op `listened_at`; start nieuwe sessie bij pauze > 1800 sec. Filter sessies met < 2 of > 200 tracks.
* Train Skip-gram (`gensim.models.Word2Vec`, `sg=1`, `window=5`, `negative=10`, `vector_size=48` of `64`, `min_count=3`, `workers=os.cpu_count()`).
* Tracks zonder sessie-vector krijgen een nulvector (dan vangt Signaal A + C ze op). L2-normaliseer.


3. **Signaal C — Genre/Tag & Era Anker (gewicht 0.15):**
* TF-IDF matrix over `(top_tags + artist_mbid + decade_bucket)` → `TruncatedSVD(n_components=24)`. L2-normaliseer.


4. **Fusie & Kwantisatie:**
* Concateneer `[0.50 * A, 0.35 * B, 0.15 * C]` → projecteer via IncrementalPCA / SVD naar exact **64 dims (Lite)** of **128 dims (Deep)** → L2-normaliseer.
* Bereken per `artist_id` de **Artist Fallback Vector** = populariteitsgewogen gemiddelde van alle track-vectoren van die artiest (L2-genormaliseerd).
* Indexeer in **USearch**: `metric="cos"`, `dtype="i8"`, `connectivity=16`, `expansion_add=128`, `expansion_search=64`. Key = `uint64` `track_id` (en `artist_id` voor `artists.usearch`).



### 3.4 Verplichte Sanity Check (`evaluate.py`)

Vóór publicatie toetst het script minimaal 10 vaste anker-tracks verspreid over pop, rock, indie, hiphop en techno (bijv. Daft Punk, Arctic Monkeys, Radiohead, Kendrick Lamar, Charlotte de Witte / Amelie Lens, Tame Impala). Controleert:

* Aantal tracks >= 90% van target tier (uitgezonderd `--dev`).
* Geen dubbele genormaliseerde `(artist, title)` in de top-20 buren.
* Minstens 10 unieke artiesten in de top-20 buren per testtrack.
* Print de top-10 matches naar stdout voor menselijke inspectie.

---

## 4. Gedeeld Data-Contract (Python ↔ C#)

### 4.1 Bundelformaat op Hugging Face

Elke tier wordt verpakt als `melodyflow-{tier}.tar.zst` (`lite` en `deep`) met daarin:

* `brain.sqlite`
* `vectors.usearch`
* `artists.usearch`
* `bundle_meta.json`

In de root van de Hugging Face repo staat `manifest.json`:

```json
{
  "updated_at": "2026-12-01T03:45:00Z",
  "models": {
    "lite": {
      "version": "2026.12",
      "tracks": 1000000,
      "artists": 180000,
      "dims": 64,
      "size_bytes": 480000000,
      "sha256": "...",
      "url": "[https://huggingface.co/.../resolve/main/melodyflow-lite.tar.zst](https://huggingface.co/.../resolve/main/melodyflow-lite.tar.zst)"
    },
    "deep": {
      "version": "2026.12",
      "tracks": 5000000,
      "artists": 450000,
      "dims": 128,
      "size_bytes": 2100000000,
      "sha256": "...",
      "url": "[https://huggingface.co/.../resolve/main/melodyflow-deep.tar.zst](https://huggingface.co/.../resolve/main/melodyflow-deep.tar.zst)"
    }
  }
}

```

Na upload altijd `api.super_squash_history(repo_id=..., repo_type="dataset")` aanroepen zodat Git LFS opslag niet volloopt.

### 4.2 `brain.sqlite` Schema (Read-Only bij runtime)

```sql
CREATE TABLE meta (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
); -- version, tier, dims, built_at

CREATE TABLE artists (
    artist_id INTEGER PRIMARY KEY,      -- exacte key in artists.usearch
    artist_mbid TEXT,
    name TEXT NOT NULL,
    norm_name TEXT NOT NULL,
    popularity REAL NOT NULL            -- 0.0 .. 1.0 (percentile rank)
);
CREATE INDEX idx_artists_mbid ON artists(artist_mbid);
CREATE INDEX idx_artists_norm ON artists(norm_name);

CREATE TABLE tracks (
    track_id INTEGER PRIMARY KEY,       -- exacte key in vectors.usearch
    recording_mbid TEXT,
    isrc TEXT,
    artist_id INTEGER NOT NULL,
    artist_name TEXT NOT NULL,
    title TEXT NOT NULL,
    norm_key TEXT NOT NULL,             -- "{norm_artist} {norm_title}" (zonder remaster/feat/haakjes)
    release_year INTEGER,
    popularity REAL NOT NULL,           -- 0.0 .. 1.0 (percentile rank)
    tags TEXT                           -- comma-separated top tags, bijv. "techno,electronic,minimal"
);
CREATE INDEX idx_tracks_mbid ON tracks(recording_mbid);
CREATE INDEX idx_tracks_isrc ON tracks(isrc);
CREATE INDEX idx_tracks_artist ON tracks(artist_id);

CREATE VIRTUAL TABLE tracks_fts USING fts5(
    norm_key,
    content='tracks',
    content_rowid='track_id',
    tokenize='unicode61 remove_diacritics 2'
);

```

---

## 5. C# Backend & Web UI (`server/` op .NET 8)

### 5.1 Core Engine

* **Packages:** `Cloud.Unum.USearch`, `Microsoft.Data.Sqlite`, `ZstdSharp.Port`, `SharpCompress` (voor `.tar.zst` uitpakken in pure .NET).
* **Memory-Mapping:** Open `vectors.usearch` en `artists.usearch` in `View` (mmap) modus waar mogelijk om RAM laag te houden.
* **Fuzzy Track Resolver (prioriteitsvolgorde):**
1. Exacte match op `recording_mbid`
2. Exacte match op `isrc`
3. Genormaliseerde match via `tracks_fts` (strip `(Remastered...)`, `(feat. ...)`, `[Live]`, leestekens)
4. **Artist Fallback:** match op `artists.norm_name` → gebruik vector uit `artists.usearch`!


* **Recommendation Modes:**
* `POST /api/recommend/radio` — Input: 1..N seed tracks (of artiesten), `limit`, `adventure` (0.0=mainstream hits .. 1.0=diepe niche, filtert/boostt op `popularity`), `exclude_library` (bool), `genre_filter` (optioneel).
* `POST /api/recommend/playlist-extend` — Berekent 1..3 K-Means clusters op de seed-playlist vectoren zodat gevarieerde playlists evenwichtig worden aangevuld.
* `POST /api/recommend/discover-weekly` — Leest recente luistergeschiedenis van Jellyfin/Navidrome, vindt onbekende tracks buiten de bibliotheek.
* `POST /api/recommend/daily-mixes` — Clustert luistergeschiedenis in 3–5 smaak-clusters (bijv. Techno, Indie, Hip-Hop) en mixt 60% bekend + 40% nieuw.


* **Post-Processing Regels (verplicht):**
* Haal `limit * 5` ruwe kandidaten op uit USearch.
* Max 2 tracks per `artist_id` in een playlist; nooit dezelfde artiest 2× achter elkaar.
* Filter tracks uit die al in seed/recente historie (laatste 30 dagen) zitten.
* Markeer per resultaat `in_library: true|false` (o.b.v. periodieke sync van Jellyfin/Navidrome bibliotheek).



### 5.2 Connectors & Open Downloader API

* **Muziekservers (`IMusicServer`):**
* `JellyfinConnector`: bibliotheek ophalen, recent afgespeeld ophalen, playlist aanmaken/bijwerken, gerichte library-scan triggeren.
* `OpenSubsonicConnector` (Navidrome e.a.): bibliotheek/nummers ophalen, playlists aanmaken/bijwerken.


* **Downloader Provider (`IDownloader`):**
* `MelodyBridgeDownloader`: vooringevuld via env var `DOWNLOADER_URL` (bijv. `http://melodybridge:8080`) + API-key.
* `GenericWebhookDownloader`: stuurt open JSON-contract naar elke zelfgekozen URL:
* `POST {base}/api/v1/tracks/request` → `{ "isrc", "recording_mbid", "artist", "title", "format": "opus|flac", "target": "discovery|library" }`
* `GET {base}/api/v1/tracks/status/{job_id}` → `{ "status": "queued|downloading|completed|failed", "path": "..." }`




* **Config opslag:** Lokale `app_config.sqlite` (los van read-only `brain.sqlite`) voor instellingen, server-tokens en gecachete bibliotheek-mapping.

### 5.3 Web UI (`wwwroot/`)

Strakke, responsieve dark-mode Spotify-achtige interface (zonder zware Node build-stap; Tailwind + Alpine.js/HTMX of pure ES-modules):

* **Home / Discover:** Discover Weekly, Daily Mixes, snelle zoekbalk voor directe *Song Radio*.
* **Playlist Extender:** Kies een playlist uit Jellyfin/Navidrome → zie voorgestelde tracks met badge (`In bibliotheek` / `Nieuw`) + avontuurlijkheid-slider → knop **"Toevoegen & Download ontbrekende"**.
* **Settings & Brain Manager:** Kies `Lite (1M)` of `Deep (5M)`, knop **"Check for Model Update"** (met voortgangsbalk en hot-swap), Jellyfin/Navidrome koppeling + verbindingstest, MelodyBridge / Custom Downloader koppeling.

```