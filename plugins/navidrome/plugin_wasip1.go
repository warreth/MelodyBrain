//go:build wasip1

package main

import (
	"fmt"
	"strings"
	"time"

	"github.com/navidrome/navidrome/plugins/pdk/go/host"
	"github.com/navidrome/navidrome/plugins/pdk/go/lifecycle"
	"github.com/navidrome/navidrome/plugins/pdk/go/metadata"
	"github.com/navidrome/navidrome/plugins/pdk/go/pdk"
	"github.com/navidrome/navidrome/plugins/pdk/go/scheduler"
	"github.com/navidrome/navidrome/plugins/pdk/go/scrobbler"
	"github.com/navidrome/navidrome/plugins/pdk/go/sonicsimilarity"
	"github.com/navidrome/navidrome/plugins/pdk/go/types"
)

type navidromePlugin struct {
	adapter *Adapter
}

func init() {
	plug := &navidromePlugin{
		adapter: NewAdapter(HostDeps{
			ReadConfig: host.ConfigGet,
			SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
				resp, err := host.HTTPSend(host.HTTPRequest{
					Method:    req.Method,
					URL:       req.URL,
					Headers:   req.Headers,
					Body:      req.Body,
					TimeoutMs: req.TimeoutMs,
				})
				if err != nil {
					return nil, err
				}
				return &HTTPResponseData{
					StatusCode: resp.StatusCode,
					Body:       resp.Body,
				}, nil
			},
			CallSubsonic: func(uri string) (string, error) {
				type result struct {
					body string
					err  error
				}
				done := make(chan result, 1)
				go func() {
					body, err := host.SubsonicAPICall(uri)
					done <- result{body: body, err: err}
				}()
				select {
				case r := <-done:
					return r.body, r.err
				case <-time.After(15 * time.Second):
					// Navidrome 0.65 can leave an internal Subsonic call
					// waiting forever when its response contains media
					// files. Fail the sync step so the scheduler keeps
					// running and the next pass can retry.
					return "", fmt.Errorf("subsonic call timed out: %s", uri)
				}
			},
			ListUsers: func() ([]string, error) {
				users, err := host.UsersGetUsers()
				if err != nil {
					return nil, err
				}
				out := make([]string, 0, len(users))
				for _, u := range users {
					if u.UserName != "" {
						out = append(out, u.UserName)
					}
				}
				return out, nil
			},
			ScheduleOneTime:   host.SchedulerScheduleOneTime,
			ScheduleRecurring: host.SchedulerScheduleRecurring,
			LogInfo:           func(msg string) { pdk.Log(pdk.LogInfo, msg) },
			LogWarn:           func(msg string) { pdk.Log(pdk.LogWarn, msg) },
		}),
	}

	metadata.Register(plug)
	sonicsimilarity.Register(plug)
	scrobbler.Register(plug)
	lifecycle.Register(plug)
	scheduler.Register(plug)
}

var (
	_ metadata.SimilarSongsByTrackProvider  = (*navidromePlugin)(nil)
	_ metadata.SimilarSongsByAlbumProvider  = (*navidromePlugin)(nil)
	_ metadata.SimilarSongsByArtistProvider = (*navidromePlugin)(nil)
	_ sonicsimilarity.SonicSimilarity       = (*navidromePlugin)(nil)
	_ scrobbler.Scrobbler                   = (*navidromePlugin)(nil)
	_ lifecycle.InitProvider                = (*navidromePlugin)(nil)
	_ scheduler.CallbackProvider            = (*navidromePlugin)(nil)
)

func (p *navidromePlugin) OnInit() error {
	return p.adapter.OnInit()
}

func (p *navidromePlugin) OnCallback(req scheduler.SchedulerCallbackRequest) error {
	return p.adapter.OnSchedulerCallback(req.ScheduleID, req.Payload)
}

func toSongRefs(items []SongCandidate) []types.SongRef {
	out := make([]types.SongRef, 0, len(items))
	for _, it := range items {
		ref := types.SongRef{
			ID:   it.ServerItemID,
			Name: it.Title,
			MBID: it.MBID,
			ISRC: it.ISRC,
		}
		if it.Artist != "" {
			ref.Artists = []types.ArtistRef{{Name: it.Artist}}
		}
		out = append(out, ref)
	}
	return out
}

func (p *navidromePlugin) GetSimilarSongsByTrack(req metadata.SimilarSongsByTrackRequest) (*metadata.SimilarSongsResponse, error) {
	items := p.adapter.RecommendSimilar(SeedInput{
		Mbid:   req.MBID,
		Artist: req.Artist,
		Title:  req.Name,
		Query:  req.Artist + " " + req.Name,
	}, req.Username, req.Count)
	if len(items) == 0 {
		return nil, nil
	}
	return &metadata.SimilarSongsResponse{Songs: toSongRefs(items)}, nil
}

func (p *navidromePlugin) GetSimilarSongsByAlbum(req metadata.SimilarSongsByAlbumRequest) (*metadata.SimilarSongsResponse, error) {
	items := p.adapter.RecommendSimilar(SeedInput{
		Artist: req.Artist,
		Query:  req.Artist + " " + req.Name,
	}, req.Username, req.Count)
	if len(items) == 0 {
		return nil, nil
	}
	return &metadata.SimilarSongsResponse{Songs: toSongRefs(items)}, nil
}

func (p *navidromePlugin) GetSimilarSongsByArtist(req metadata.SimilarSongsByArtistRequest) (*metadata.SimilarSongsResponse, error) {
	items := p.adapter.RecommendSimilar(SeedInput{
		Artist: req.Name,
		Query:  req.Name,
	}, req.Username, req.Count)
	if len(items) == 0 {
		return nil, nil
	}
	return &metadata.SimilarSongsResponse{Songs: toSongRefs(items)}, nil
}

func firstArtist(song types.SongRef) string {
	if len(song.Artists) > 0 && song.Artists[0].Name != "" {
		return song.Artists[0].Name
	}
	return song.Artist
}

func (p *navidromePlugin) GetSonicSimilarTracks(req sonicsimilarity.GetSonicSimilarTracksRequest) (sonicsimilarity.SonicSimilarityResponse, error) {
	artist := firstArtist(req.Song)
	items := p.adapter.RecommendSimilar(SeedInput{
		ServerItemId: req.Song.ID,
		Mbid:         req.Song.MBID,
		Artist:       artist,
		Title:        req.Song.Name,
		Query:        strings.TrimSpace(artist + " " + req.Song.Name),
	}, "", req.Count)
	matches := make([]sonicsimilarity.SonicMatch, 0, len(items))
	for _, it := range items {
		matches = append(matches, sonicsimilarity.SonicMatch{
			Song: types.SongRef{
				ID:      it.ServerItemID,
				Name:    it.Title,
				MBID:    it.MBID,
				ISRC:    it.ISRC,
				Artists: []types.ArtistRef{{Name: it.Artist}},
			},
			Similarity: it.Similarity,
		})
	}
	return sonicsimilarity.SonicSimilarityResponse{Matches: matches}, nil
}

func (p *navidromePlugin) FindSonicPath(req sonicsimilarity.FindSonicPathRequest) (sonicsimilarity.SonicSimilarityResponse, error) {
	startArtist := firstArtist(req.StartSong)
	endArtist := firstArtist(req.EndSong)
	items := p.adapter.FindSonicPath(
		SeedInput{
			ServerItemId: req.StartSong.ID,
			Mbid:         req.StartSong.MBID,
			Artist:       startArtist,
			Title:        req.StartSong.Name,
			Query:        strings.TrimSpace(startArtist + " " + req.StartSong.Name),
		},
		SeedInput{
			ServerItemId: req.EndSong.ID,
			Mbid:         req.EndSong.MBID,
			Artist:       endArtist,
			Title:        req.EndSong.Name,
			Query:        strings.TrimSpace(endArtist + " " + req.EndSong.Name),
		},
		req.Count,
	)
	matches := make([]sonicsimilarity.SonicMatch, 0, len(items))
	for _, it := range items {
		matches = append(matches, sonicsimilarity.SonicMatch{
			Song: types.SongRef{
				ID:      it.ServerItemID,
				Name:    it.Title,
				MBID:    it.MBID,
				ISRC:    it.ISRC,
				Artists: []types.ArtistRef{{Name: it.Artist}},
			},
			Similarity: it.Similarity,
		})
	}
	return sonicsimilarity.SonicSimilarityResponse{Matches: matches}, nil
}

func toTrackEvent(t scrobbler.TrackInfo) TrackEventInput {
	return TrackEventInput{
		ID:              t.ID,
		Title:           t.Title,
		Artist:          t.Artist,
		Album:           t.Album,
		DurationSeconds: t.Duration,
		MBZRecordingID:  t.MBZRecordingID,
	}
}

func (p *navidromePlugin) IsAuthorized(req scrobbler.IsAuthorizedRequest) (bool, error) {
	return p.adapter.IsScrobbleAuthorized(), nil
}

func (p *navidromePlugin) NowPlaying(req scrobbler.NowPlayingRequest) error {
	// NowPlaying is informational only; completion and skip classification happen in Scrobble/PlaybackReport.
	return nil
}

func (p *navidromePlugin) Scrobble(req scrobbler.ScrobbleRequest) error {
	p.adapter.ForwardScrobble(req.Username, toTrackEvent(req.Track), req.Timestamp)
	return nil
}

func (p *navidromePlugin) PlaybackReport(req scrobbler.PlaybackReportRequest) error {
	p.adapter.ForwardPlaybackReport(req.Username, toTrackEvent(req.Track), req.State, req.PositionMs, req.Timestamp)
	return nil
}
