package main

import (
	"encoding/json"
	"fmt"
	"math"
	"net/url"
	"strconv"
	"strings"
	"time"
)

// SongCandidate is a transport-neutral similar-song result mapped into Navidrome PDK SongRef/SonicMatch.
type SongCandidate struct {
	ServerItemID string
	Title        string
	Artist       string
	MBID         string
	ISRC         string
	Similarity   float64
}

// TrackEventInput carries normalized track metadata from Scrobble or PlaybackReport hooks.
type TrackEventInput struct {
	ID              string
	Title           string
	Artist          string
	Album           string
	DurationSeconds float32
	MBZRecordingID  string
}

// HostDeps abstracts Navidrome PDK host functions for testability across WASM and native test builds.
type HostDeps struct {
	ReadConfig        ConfigReader
	SendHTTP          HTTPSender
	CallSubsonic      func(uri string) (string, error)
	ListUsers         func() ([]string, error)
	ScheduleOneTime   func(delaySeconds int32, payload, scheduleID string) (string, error)
	ScheduleRecurring func(cronExpr, payload, scheduleID string) (string, error)
	LogInfo           func(msg string)
	LogWarn           func(msg string)
}

// Adapter implements all Navidrome plugin capabilities cleanly and fails open when MelodyBrain is offline.
type Adapter struct {
	deps HostDeps

	// The scan count lets the one-minute scheduler skip a full library
	// walk when nothing was added or removed. Playlists and favorites are
	// still synced on every run.
	lastSyncedCount int64
	hasSynced       bool
}

func NewAdapter(deps HostDeps) *Adapter {
	return &Adapter{deps: deps}
}

func (a *Adapter) loadConfigAndClient() (Config, *HubClient) {
	cfg := LoadConfig(a.deps.ReadConfig)
	return cfg, NewHubClient(cfg.MelodyBrainURL, a.deps.SendHTTP)
}

func (a *Adapter) info(msg string) {
	if a.deps.LogInfo != nil {
		a.deps.LogInfo(msg)
	}
}

func (a *Adapter) warn(msg string) {
	if a.deps.LogWarn != nil {
		a.deps.LogWarn(msg)
	}
}

// RegisterServer announces this Navidrome instance to MelodyBrain's Hub API.
func (a *Adapter) RegisterServer() {
	cfg, client := a.loadConfigAndClient()
	err := client.RegisterServer(ServerRegisterRequest{
		ServerId:      cfg.ServerID,
		ServerType:    "navidrome",
		ServerName:    cfg.ServerName,
		PluginVersion: DefaultPluginVersion,
		Capabilities: []string{
			"metadata.similar_songs",
			"sonicsimilarity",
			"scrobbler",
			"subsonic_sync",
			"pending_playlist_actions",
		},
	})
	if err != nil {
		a.warn(fmt.Sprintf("melodybrain register skipped (%v)", err))
	} else {
		a.info(fmt.Sprintf("registered server '%s' with %s", cfg.ServerID, cfg.MelodyBrainURL))
	}
}

// OnInit runs on Navidrome startup/settings reload and schedules sync and pending-action polling.
func (a *Adapter) OnInit() error {
	a.RegisterServer()
	cfg := LoadConfig(a.deps.ReadConfig)
	if cfg.EnableLibrarySync && a.deps.ScheduleOneTime != nil && a.deps.ScheduleRecurring != nil {
		if _, err := a.deps.ScheduleOneTime(15, "sync", "melodybrain-initial-sync"); err != nil {
			a.warn(fmt.Sprintf("failed to schedule initial sync: %v", err))
		}
		if _, err := a.deps.ScheduleRecurring("*/30 * * * *", "sync", "melodybrain-library-sync"); err != nil {
			a.warn(fmt.Sprintf("failed to schedule library sync: %v", err))
		}
		if _, err := a.deps.ScheduleRecurring("*/2 * * * *", "actions", "melodybrain-pending-actions"); err != nil {
			a.warn(fmt.Sprintf("failed to schedule action poll: %v", err))
		}
	}
	return nil
}

// OnSchedulerCallback executes background metadata sync or pending playlist actions.
func (a *Adapter) OnSchedulerCallback(scheduleID, payload string) error {
	switch payload {
	case "sync":
		a.SyncAll()
	case "actions":
		a.ProcessPendingActions()
	default:
		a.warn(fmt.Sprintf("unknown scheduler payload '%s' for schedule '%s'", payload, scheduleID))
	}
	return nil
}

// RecommendSimilar calls MelodyBrain with libraryOnly=true and returns safe candidates (empty slice if offline).
func (a *Adapter) RecommendSimilar(seed SeedInput, username string, count int32) []SongCandidate {
	if count <= 0 {
		count = 20
	}
	if count > 100 {
		count = 100
	}
	cfg, client := a.loadConfigAndClient()
	prefetch := int32(0)
	if cfg.AutoPrefetchMissing {
		prefetch = 3
	}

	resp, err := client.RecommendSimilar(SimilarRequest{
		ServerId:             cfg.ServerID,
		UserId:               username,
		Seed:                 &seed,
		// Let Navidrome match the returned recordings to its own library.
		// Requiring the Hub library map here would hide every result until a
		// background sync has completed, and Navidrome already knows its files.
		LibraryOnly:          false,
		IncludeMissing:       true,
		Limit:                count,
		PrefetchMissingCount: prefetch,
	})
	if err != nil {
		a.warn(fmt.Sprintf("melodybrain recommend failed (failing open): %v", err))
		return nil
	}

	out := make([]SongCandidate, 0, len(resp.Items))
	for _, item := range resp.Items {
		if strings.TrimSpace(item.Title) == "" && strings.TrimSpace(item.ServerItemId) == "" {
			continue
		}
		sim := item.Score
		if item.MatchPercent > 0 {
			sim = float64(item.MatchPercent) / 100.0
		}
		out = append(out, SongCandidate{
			ServerItemID: item.ServerItemId,
			Title:        item.Title,
			Artist:       item.ArtistName,
			MBID:         item.RecordingMbid,
			ISRC:         item.Isrc,
			Similarity:   math.Max(0.0, math.Min(1.0, sim)),
		})
	}
	return out
}

// FindSonicPath asks MelodyBrain for a vector transition path between two library tracks, failing open on errors.
func (a *Adapter) FindSonicPath(start, end SeedInput, maxSteps int32) []SongCandidate {
	if maxSteps <= 0 {
		maxSteps = 15
	}
	if maxSteps < 2 {
		maxSteps = 2
	}
	if maxSteps > 50 {
		maxSteps = 50
	}
	cfg, client := a.loadConfigAndClient()
	resp, err := client.RecommendPath(PathRequest{
		ServerId: cfg.ServerID,
		StartTrack: &PathTrackInput{
			ServerItemId: start.ServerItemId,
			Mbid:         start.Mbid,
			Artist:       start.Artist,
			Title:        start.Title,
			Query:        start.Query,
		},
		EndTrack: &PathTrackInput{
			ServerItemId: end.ServerItemId,
			Mbid:         end.Mbid,
			Artist:       end.Artist,
			Title:        end.Title,
			Query:        end.Query,
		},
		MaxSteps:    maxSteps,
		LibraryOnly: false,
	})
	if err != nil {
		a.warn(fmt.Sprintf("melodybrain recommend/path failed (failing open): %v", err))
		return nil
	}

	out := make([]SongCandidate, 0, len(resp.Path))
	for _, step := range resp.Path {
		if strings.TrimSpace(step.Title) == "" && strings.TrimSpace(step.ServerItemId) == "" {
			continue
		}
		sim := math.Max(0.0, math.Min(1.0, 1.0-step.Distance))
		out = append(out, SongCandidate{
			ServerItemID: step.ServerItemId,
			Title:        step.Title,
			Artist:       step.Artist,
			MBID:         step.Mbid,
			ISRC:         step.Isrc,
			Similarity:   sim,
		})
	}
	return out
}

// IsScrobbleAuthorized reports whether playback tracking is enabled.
func (a *Adapter) IsScrobbleAuthorized() bool {
	cfg := LoadConfig(a.deps.ReadConfig)
	return cfg.EnableScrobbling
}

// ForwardScrobble sends a completed play event to MelodyBrain non-fatally.
func (a *Adapter) ForwardScrobble(username string, track TrackEventInput, unixTimestamp int64) {
	cfg, client := a.loadConfigAndClient()
	if !cfg.EnableScrobbling {
		return
	}

	dur := int32(track.DurationSeconds)
	var durPtr *int32
	if dur > 0 {
		durPtr = &dur
	}
	playedAt := time.Unix(unixTimestamp, 0).UTC()
	if unixTimestamp <= 0 {
		playedAt = time.Now().UTC()
	}

	err := client.SendEvent(EventInput{
		ServerId:        cfg.ServerID,
		UserId:          username,
		ServerItemId:    track.ID,
		Mbid:            track.MBZRecordingID,
		Artist:          track.Artist,
		Title:           track.Title,
		EventType:       "completed",
		DurationSeconds: durPtr,
		ListenedSeconds: durPtr,
		PlayedAt:        playedAt.Format(time.RFC3339),
	})
	if err != nil {
		a.warn(fmt.Sprintf("failed to forward scrobble (non-fatal): %v", err))
	}
}

// ForwardPlaybackReport forwards early_skip and mid_skip stops cleanly while letting ForwardScrobble handle completed plays (avoiding duplicate completes).
func (a *Adapter) ForwardPlaybackReport(username string, track TrackEventInput, state string, positionMs int64, unixTimestamp int64) {
	cfg, client := a.loadConfigAndClient()
	if !cfg.EnableScrobbling {
		return
	}
	normalizedState := strings.ToLower(strings.TrimSpace(state))
	if normalizedState != "stopped" && normalizedState != "expired" {
		return
	}

	listenedSec := int32(positionMs / 1000)
	if listenedSec < 4 {
		// Ignore accidental instantaneous transitions (<4s) to keep taste profile clean.
		return
	}
	durSec := int32(track.DurationSeconds)
	eventType := ClassifyPlaybackStop(listenedSec, durSec)
	if eventType == "completed" {
		// Navidrome invokes Scrobble separately for completed plays; skip here to avoid double-counting.
		return
	}

	playedAt := time.Unix(unixTimestamp, 0).UTC()
	if unixTimestamp <= 0 {
		playedAt = time.Now().UTC()
	}
	var durPtr *int32
	if durSec > 0 {
		durPtr = &durSec
	}

	err := client.SendEvent(EventInput{
		ServerId:        cfg.ServerID,
		UserId:          username,
		ServerItemId:    track.ID,
		Mbid:            track.MBZRecordingID,
		Artist:          track.Artist,
		Title:           track.Title,
		EventType:       eventType,
		DurationSeconds: durPtr,
		ListenedSeconds: &listenedSec,
		PlayedAt:        playedAt.Format(time.RFC3339),
	})
	if err != nil {
		a.warn(fmt.Sprintf("failed to forward playback report (non-fatal): %v", err))
	}
}

// ClassifyPlaybackStop classifies playback completion ratio cleanly.
func ClassifyPlaybackStop(listenedSec, durationSec int32) string {
	if durationSec > 0 {
		ratio := float64(listenedSec) / float64(durationSec)
		if ratio >= 0.75 {
			return "completed"
		}
		if ratio < 0.25 || listenedSec < 30 {
			return "early_skip"
		}
		return "mid_skip"
	}
	if listenedSec < 30 {
		return "early_skip"
	}
	return "completed"
}

// Subsonic JSON envelopes (minimal projection for read-only metadata and playlist sync).
type subsonicEnvelope struct {
	Response struct {
		Status     string `json:"status"`
		Error      *struct {
			Code    int    `json:"code"`
			Message string `json:"message"`
		} `json:"error"`
		AlbumList2 struct {
			Album []struct {
				ID   string `json:"id"`
				Name string `json:"name"`
				Year int32  `json:"year"`
			} `json:"album"`
		} `json:"albumList2"`
		SearchResult3 struct {
			Song []subsonicSong `json:"song"`
		} `json:"searchResult3"`
		Playlists struct {
			Playlist []struct {
				ID   string `json:"id"`
				Name string `json:"name"`
			} `json:"playlist"`
		} `json:"playlists"`
		Playlist struct {
			ID    string         `json:"id"`
			Name  string         `json:"name"`
			Entry []subsonicSong `json:"entry"`
		} `json:"playlist"`
		Starred2 struct {
			Song []subsonicSong `json:"song"`
		} `json:"starred2"`
		ScanStatus struct {
			Count int64 `json:"count"`
		} `json:"scanStatus"`
	} `json:"subsonic-response"`
}

type subsonicSong struct {
	ID            string `json:"id"`
	Title         string `json:"title"`
	Album         string `json:"album"`
	Artist        string `json:"artist"`
	Year          int32  `json:"year"`
	MusicBrainzID string `json:"musicBrainzId"`
	ISRC          string `json:"isrc"`
}

func decodeSubsonic(raw string, out *subsonicEnvelope) error {
	if err := json.Unmarshal([]byte(raw), out); err != nil {
		return err
	}
	if !strings.EqualFold(out.Response.Status, "ok") {
		if out.Response.Error != nil && out.Response.Error.Message != "" {
			return fmt.Errorf("subsonic error %d: %s", out.Response.Error.Code, out.Response.Error.Message)
		}
		if out.Response.Status == "" {
			return fmt.Errorf("subsonic response missing status")
		}
		return fmt.Errorf("subsonic error: status=%s", out.Response.Status)
	}
	return nil
}

// SyncAll pushes read-only library metadata, playlists, and favorites to MelodyBrain without triggering any library scans.
func (a *Adapter) SyncAll() {
	cfg, client := a.loadConfigAndClient()
	if !cfg.EnableLibrarySync || a.deps.CallSubsonic == nil || a.deps.ListUsers == nil {
		return
	}
	a.RegisterServer()

	users, err := a.deps.ListUsers()
	if err != nil || len(users) == 0 {
		a.warn(fmt.Sprintf("sync skipped: no users accessible (%v)", err))
		return
	}
	primaryUser := users[0]

	// A full album walk is only needed when the scan count moved. The
	// one-minute scheduler still syncs playlists and favorites below.
	scanCount := int64(-1)
	if rawStatus, statusErr := a.deps.CallSubsonic(fmt.Sprintf(
		"getScanStatus?u=%s", url.QueryEscape(primaryUser))); statusErr == nil {
		var statusEnv subsonicEnvelope
		if decodeSubsonic(rawStatus, &statusEnv) == nil && statusEnv.Response.Status == "ok" {
			scanCount = statusEnv.Response.ScanStatus.Count
		}
	}
	libraryUnchanged := a.hasSynced && scanCount >= 0 && scanCount == a.lastSyncedCount

	// 1. Sync library tracks by paging search3 with an empty query. Navidrome
	// returns the full song catalog for an empty query and pages by songOffset.
	const pageSize = 500
	const maxPages = 200
	pages := maxPages
	if libraryUnchanged {
		pages = 0
	}
	offset := 0
	replaceAll := true
	libraryOk := true
	for page := 0; page < pages; page++ {
		rawList, err := a.deps.CallSubsonic(fmt.Sprintf(
			"search3?query=&songCount=%d&songOffset=%d&artistCount=0&albumCount=0&u=%s",
			pageSize, offset, url.QueryEscape(primaryUser),
		))
		if err != nil {
			a.warn(fmt.Sprintf("subsonic search3 failed: %v", err))
			libraryOk = false
			break
		}
		var env subsonicEnvelope
		if err := decodeSubsonic(rawList, &env); err != nil {
			a.warn(fmt.Sprintf("subsonic search3 returned error: %v", err))
			libraryOk = false
			break
		}
		songs := env.Response.SearchResult3.Song
		if len(songs) == 0 {
			if page == 0 {
				if err := client.SyncLibrary(LibrarySyncRequest{
					ServerId:   cfg.ServerID,
					ReplaceAll: true,
					Items:      []LibraryItemInput{},
				}); err != nil {
					a.warn(fmt.Sprintf("hub empty library sync failed: %v", err))
					libraryOk = false
				}
			}
			break
		}

		batch := make([]LibraryItemInput, 0, len(songs))
		for _, s := range songs {
			var yearPtr *int32
			if s.Year > 0 {
				y := s.Year
				yearPtr = &y
			}
			batch = append(batch, LibraryItemInput{
				ServerItemId: s.ID,
				Mbid:         s.MusicBrainzID,
				Isrc:         s.ISRC,
				Artist:       s.Artist,
				Title:        s.Title,
				Album:        s.Album,
				Year:         yearPtr,
			})
		}

		if len(batch) > 0 {
			if err := client.SyncLibrary(LibrarySyncRequest{
				ServerId:   cfg.ServerID,
				ReplaceAll: replaceAll,
				Items:      batch,
			}); err != nil {
				a.warn(fmt.Sprintf("hub library sync failed: %v", err))
				libraryOk = false
				break
			}
			replaceAll = false
		}
		if len(songs) < pageSize {
			break
		}
		if page == maxPages-1 {
			a.warn("subsonic song catalog reached 200 pages (100000 songs); remaining songs skipped")
		}
		offset += pageSize
	}
	if libraryOk && scanCount >= 0 {
		a.lastSyncedCount = scanCount
		a.hasSynced = true
	}

	// 2. Sync playlists.
	rawPls, err := a.deps.CallSubsonic(fmt.Sprintf("getPlaylists?u=%s", url.QueryEscape(primaryUser)))
	if err != nil {
		a.warn(fmt.Sprintf("subsonic getPlaylists failed: %v", err))
	} else {
		var plsEnv subsonicEnvelope
		if err := decodeSubsonic(rawPls, &plsEnv); err != nil {
			a.warn(fmt.Sprintf("subsonic getPlaylists returned error: %v", err))
		} else {
			syncPls := make([]PlaylistSyncItem, 0, len(plsEnv.Response.Playlists.Playlist))
			for _, p := range plsEnv.Response.Playlists.Playlist {
				rawPl, err := a.deps.CallSubsonic(fmt.Sprintf(
					"getPlaylist?id=%s&u=%s",
					url.QueryEscape(p.ID), url.QueryEscape(primaryUser),
				))
				if err != nil {
					continue
				}
				var plEnv subsonicEnvelope
				if err := decodeSubsonic(rawPl, &plEnv); err != nil {
					continue
				}
				tracks := make([]PlaylistTrackInput, 0, len(plEnv.Response.Playlist.Entry))
				for _, e := range plEnv.Response.Playlist.Entry {
					tracks = append(tracks, PlaylistTrackInput{
						ServerItemId: e.ID,
						Mbid:         e.MusicBrainzID,
						Isrc:         e.ISRC,
						Artist:       e.Artist,
						Title:        e.Title,
					})
				}
				syncPls = append(syncPls, PlaylistSyncItem{
					PlaylistId: p.ID,
					Name:       p.Name,
					Tracks:     tracks,
				})
			}
			if err := client.SyncPlaylists(PlaylistsSyncRequest{
				ServerId:   cfg.ServerID,
				ReplaceAll: true,
				Playlists:  syncPls,
			}); err != nil {
				a.warn(fmt.Sprintf("hub playlists sync failed: %v", err))
			}
		}
	}

	// 3. Sync starred favorites per user.
	for _, uname := range users {
		rawStar, err := a.deps.CallSubsonic(fmt.Sprintf("getStarred2?u=%s", url.QueryEscape(uname)))
		if err != nil {
			a.warn(fmt.Sprintf("subsonic getStarred2 failed for user '%s': %v", uname, err))
			continue
		}
		var starEnv subsonicEnvelope
		if err := decodeSubsonic(rawStar, &starEnv); err != nil {
			a.warn(fmt.Sprintf("subsonic getStarred2 returned error for user '%s': %v", uname, err))
			continue
		}
		favs := make([]PlaylistTrackInput, 0, len(starEnv.Response.Starred2.Song))
		for _, s := range starEnv.Response.Starred2.Song {
			favs = append(favs, PlaylistTrackInput{
				ServerItemId: s.ID,
				Mbid:         s.MusicBrainzID,
				Isrc:         s.ISRC,
				Artist:       s.Artist,
				Title:        s.Title,
			})
		}
		if err := client.SyncFavorites(FavoritesSyncRequest{
			ServerId: cfg.ServerID,
			UserId:   uname,
			Items:    favs,
		}); err != nil {
			a.warn(fmt.Sprintf("hub favorites sync failed for user '%s': %v", uname, err))
		}
	}
}

// ProcessPendingActions applies queued playlist extend, smart shuffle, and undo actions from MelodyBrain.
func (a *Adapter) ProcessPendingActions() {
	cfg, client := a.loadConfigAndClient()
	if !cfg.EnableLibrarySync || a.deps.CallSubsonic == nil || a.deps.ListUsers == nil {
		return
	}

	actions, err := client.PendingActions(cfg.ServerID)
	if err != nil {
		a.warn(fmt.Sprintf("pending actions poll skipped (%v)", err))
		return
	}
	if len(actions) == 0 {
		return
	}

	users, err := a.deps.ListUsers()
	if err != nil || len(users) == 0 {
		a.warn(fmt.Sprintf("cannot apply pending actions: no users (%v)", err))
		return
	}
	primaryUser := users[0]

	for _, act := range actions {
		var payload PendingActionPayload
		if err := json.Unmarshal(act.Payload, &payload); err != nil {
			_ = client.CompleteAction(cfg.ServerID, act.Id, ActionCompleteRequest{
				Ok:    false,
				Error: "invalid payload: " + err.Error(),
			})
			continue
		}

		targetID, applyErr := a.applyPlaylistAction(primaryUser, act.ActionType, payload)
		if applyErr != nil {
			_ = client.CompleteAction(cfg.ServerID, act.Id, ActionCompleteRequest{
				Ok:    false,
				Error: applyErr.Error(),
			})
			continue
		}

		_ = client.CompleteAction(cfg.ServerID, act.Id, ActionCompleteRequest{
			Ok:               true,
			TargetPlaylistId: targetID,
		})
	}
}

func (a *Adapter) applyPlaylistAction(username, actionType string, p PendingActionPayload) (string, error) {
	switch actionType {
	case "create_playlist":
		return a.createSubsonicPlaylist(username, p.Name, p.TrackIds)

	case "replace_playlist_tracks":
		return a.replaceSubsonicPlaylistTracks(username, p.PlaylistId, p.TrackIds)

	case "upsert_playlist":
		name := strings.TrimSpace(p.Name)
		if name == "" {
			name = "MelodyBrain Mix"
		}
		rawPls, err := a.deps.CallSubsonic(fmt.Sprintf("getPlaylists?u=%s", url.QueryEscape(username)))
		if err != nil {
			return "", err
		}
		var plsEnv subsonicEnvelope
		if err := decodeSubsonic(rawPls, &plsEnv); err != nil {
			return "", err
		}
		var matchedID string
		for _, existing := range plsEnv.Response.Playlists.Playlist {
			if (strings.TrimSpace(p.PlaylistId) != "" && existing.ID == strings.TrimSpace(p.PlaylistId)) ||
				strings.EqualFold(existing.Name, name) {
				matchedID = existing.ID
				break
			}
		}
		if matchedID != "" {
			return a.replaceSubsonicPlaylistTracks(username, matchedID, p.TrackIds)
		}
		if len(p.TrackIds) == 0 {
			return "", nil
		}
		return a.createSubsonicPlaylist(username, name, p.TrackIds)

	case "delete_playlist":
		if strings.TrimSpace(p.PlaylistId) == "" {
			return "", nil
		}
		q := url.Values{}
		q.Set("id", p.PlaylistId)
		q.Set("u", username)
		raw, err := a.deps.CallSubsonic("deletePlaylist?" + q.Encode())
		if err != nil {
			return "", err
		}
		var env subsonicEnvelope
		if err := decodeSubsonic(raw, &env); err != nil {
			return "", err
		}
		return p.PlaylistId, nil

	default:
		return "", fmt.Errorf("unsupported actionType: %s", actionType)
	}
}

func (a *Adapter) createSubsonicPlaylist(username, name string, trackIds []string) (string, error) {
	q := url.Values{}
	q.Set("name", name)
	q.Set("u", username)
	for _, id := range trackIds {
		if strings.TrimSpace(id) != "" {
			q.Add("songId", id)
		}
	}
	raw, err := a.deps.CallSubsonic("createPlaylist?" + q.Encode())
	if err != nil {
		return "", err
	}
	var env subsonicEnvelope
	if err := decodeSubsonic(raw, &env); err != nil {
		return "", err
	}
	return env.Response.Playlist.ID, nil
}

func (a *Adapter) replaceSubsonicPlaylistTracks(username, playlistID string, trackIds []string) (string, error) {
	rawPl, err := a.deps.CallSubsonic(fmt.Sprintf(
		"getPlaylist?id=%s&u=%s",
		url.QueryEscape(playlistID), url.QueryEscape(username),
	))
	if err != nil {
		return "", err
	}
	var env subsonicEnvelope
	if err := decodeSubsonic(rawPl, &env); err != nil {
		return "", err
	}

	q := url.Values{}
	q.Set("playlistId", playlistID)
	q.Set("u", username)
	for idx := range env.Response.Playlist.Entry {
		q.Add("songIndexToRemove", strconv.Itoa(idx))
	}
	for _, id := range trackIds {
		if strings.TrimSpace(id) != "" {
			q.Add("songIdToAdd", id)
		}
	}
	rawUpd, err := a.deps.CallSubsonic("updatePlaylist?" + q.Encode())
	if err != nil {
		return "", err
	}
	var updEnv subsonicEnvelope
	if err := decodeSubsonic(rawUpd, &updEnv); err != nil {
		return "", err
	}
	return playlistID, nil
}
