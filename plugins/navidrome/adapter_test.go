package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"strings"
	"testing"
)

func testConfig(overrides map[string]string) ConfigReader {
	cfg := map[string]string{
		"melodybrain_url":       "http://melodybrain:8080",
		"server_id":             "nd-test",
		"server_name":           "Navidrome Test",
		"auto_prefetch_missing": "false",
		"enable_scrobbling":     "true",
		"enable_library_sync":   "true",
	}
	for k, v := range overrides {
		cfg[k] = v
	}
	return func(key string) (string, bool) {
		v, ok := cfg[key]
		return v, ok
	}
}

func TestRecommendSimilarFailsOpenWhenOffline(t *testing.T) {
	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(nil),
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			if req.TimeoutMs != DefaultTimeoutMs {
				t.Fatalf("expected timeout %d ms, got %d", DefaultTimeoutMs, req.TimeoutMs)
			}
			return nil, errors.New("connection refused")
		},
	})

	items := adapter.RecommendSimilar(SeedInput{Artist: "Daft Punk", Title: "One More Time"}, "alice", 15)
	if items != nil {
		t.Fatalf("expected nil slice when MelodyBrain is unreachable, got %+v", items)
	}
}

func TestRecommendSimilarMapsInLibraryAndPrefetchCount(t *testing.T) {
	var captured SimilarRequest
	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(map[string]string{"auto_prefetch_missing": "true"}),
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			if err := json.Unmarshal(req.Body, &captured); err != nil {
				t.Fatal(err)
			}
			body, _ := json.Marshal(SimilarResponse{
				Items: []RecommendItem{
					{
						TrackId:       42,
						ServerItemId:  "nd-track-99",
						RecordingMbid: "mbid-99",
						Isrc:          "US123",
						ArtistName:    "Justice",
						Title:         "Genesis",
						Score:         0.89,
						MatchPercent:  89,
						InLibrary:     true,
					},
				},
			})
			return &HTTPResponseData{StatusCode: 200, Body: body}, nil
		},
	})

	items := adapter.RecommendSimilar(SeedInput{Artist: "Daft Punk", Title: "Around the World"}, "alice", 10)
	if captured.LibraryOnly {
		t.Fatal("expected libraryOnly=false so Navidrome can match its own library")
	}
	if captured.PrefetchMissingCount != 3 {
		t.Fatalf("expected prefetchMissingCount=3 when auto_prefetch_missing=true, got %d", captured.PrefetchMissingCount)
	}
	if len(items) != 1 || items[0].ServerItemID != "nd-track-99" || items[0].Artist != "Justice" {
		t.Fatalf("unexpected mapped items: %+v", items)
	}
}

func TestPlaybackReportClassifiesSkipsWithoutDuplicateComplete(t *testing.T) {
	var events []EventInput
	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(nil),
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			var ev EventInput
			if err := json.Unmarshal(req.Body, &ev); err != nil {
				t.Fatal(err)
			}
			events = append(events, ev)
			return &HTTPResponseData{StatusCode: 200, Body: []byte(`{"accepted":1}`)}, nil
		},
	})

	track := TrackEventInput{ID: "tr-1", Artist: "Boards of Canada", Title: "Roygbiv", DurationSeconds: 150}

	// Verify pure stop classifier behavior directly
	if got := ClassifyPlaybackStop(130, 150); got != "completed" {
		t.Fatalf("expected ClassifyPlaybackStop to return completed, got %s", got)
	}

	// Instant skip (<4s) is ignored
	adapter.ForwardPlaybackReport("alice", track, "stopped", 2000, 1700000000)
	// Active playing report is ignored until stopped/expired
	adapter.ForwardPlaybackReport("alice", track, "playing", 60000, 1700000010)
	// Early skip (12s of 150s)
	adapter.ForwardPlaybackReport("alice", track, "stopped", 12000, 1700000020)
	// Mid skip (60s of 150s = 40%)
	adapter.ForwardPlaybackReport("alice", track, "stopped", 60000, 1700000040)
	// Completed in PlaybackReport (130s of 150s = 86%) is skipped so ForwardScrobble stays single source of truth
	adapter.ForwardPlaybackReport("alice", track, "expired", 130000, 1700000060)
	// ForwardScrobble sends the single completed event
	adapter.ForwardScrobble("alice", track, 1700000061)

	if len(events) != 3 {
		t.Fatalf("expected 3 recorded events (early_skip, mid_skip, completed), got %d (%+v)", len(events), events)
	}
	if events[0].EventType != "early_skip" || events[1].EventType != "mid_skip" || events[2].EventType != "completed" {
		t.Fatalf("unexpected classification sequence: %s, %s, %s", events[0].EventType, events[1].EventType, events[2].EventType)
	}
}

func TestSyncAllAndPendingActionsNeverCallScan(t *testing.T) {
	var subsonicCalls []string
	var hubPaths []string
	var completedReq ActionCompleteRequest

	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(nil),
		ListUsers:  func() ([]string, error) { return []string{"alice"}, nil },
		CallSubsonic: func(uri string) (string, error) {
			subsonicCalls = append(subsonicCalls, uri)
			if strings.Contains(uri, "startScan") {
				t.Fatalf("plugin must NEVER trigger Subsonic startScan: %s", uri)
			}
			switch {
			case strings.HasPrefix(uri, "search3"):
				return `{"subsonic-response":{"status":"ok","searchResult3":{"song":[{"id":"s-1","title":"One More Time","album":"Discovery","artist":"Daft Punk","year":2001,"musicBrainzId":"mbid-1"}]}}}`, nil
			case strings.HasPrefix(uri, "getPlaylists"):
				return `{"subsonic-response":{"status":"ok","playlists":{"playlist":[{"id":"pl-1","name":"Late Night"}]}}}`, nil
			case strings.HasPrefix(uri, "getPlaylist?"):
				return `{"subsonic-response":{"status":"ok","playlist":{"id":"pl-1","name":"Late Night","entry":[{"id":"s-1","title":"One More Time","artist":"Daft Punk"}]}}}`, nil
			case strings.HasPrefix(uri, "getStarred2"):
				return `{"subsonic-response":{"status":"ok","starred2":{"song":[{"id":"s-1","title":"One More Time","artist":"Daft Punk"}]}}}`, nil
			case strings.HasPrefix(uri, "createPlaylist?"):
				return `{"subsonic-response":{"status":"ok","playlist":{"id":"pl-copy-9"}}}`, nil
			default:
				return `{"subsonic-response":{"status":"ok"}}`, nil
			}
		},
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			hubPaths = append(hubPaths, req.Method+" "+req.URL)
			if strings.HasSuffix(req.URL, "/pending-actions") {
				return &HTTPResponseData{
					StatusCode: 200,
					Body:       []byte(`[{"id":"act-1","serverId":"nd-test","snapshotId":"snap-1","actionType":"create_playlist","payload":{"snapshotId":"snap-1","sourcePlaylistId":"pl-1","name":"Late Night (Extended)","trackIds":["s-1","s-2"]}}]`),
				}, nil
			}
			if strings.HasSuffix(req.URL, "/actions/act-1/complete") {
				_ = json.Unmarshal(req.Body, &completedReq)
			}
			return &HTTPResponseData{StatusCode: 200, Body: []byte(`{"ok":true}`)}, nil
		},
	})

	adapter.SyncAll()
	adapter.ProcessPendingActions()

	if len(subsonicCalls) < 5 {
		t.Fatalf("expected library, playlist, favorites, and createPlaylist calls, got %v", subsonicCalls)
	}
	if !completedReq.Ok || completedReq.TargetPlaylistId != "pl-copy-9" {
		t.Fatalf("expected pending action completion with target pl-copy-9, got %+v", completedReq)
	}
	if len(hubPaths) < 6 {
		t.Fatalf("expected hub API calls for register, library, playlists, favorites, pending-actions, complete; got %v", hubPaths)
	}
}

func TestSyncAllSkipsUnchangedLibraryButStillSyncsPlaylists(t *testing.T) {
	var searchCalls, playlistCalls int
	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(nil),
		ListUsers:  func() ([]string, error) { return []string{"alice"}, nil },
		CallSubsonic: func(uri string) (string, error) {
			switch {
			case strings.HasPrefix(uri, "getScanStatus"):
				return `{"subsonic-response":{"status":"ok","scanStatus":{"count":1}}}`, nil
			case strings.HasPrefix(uri, "search3"):
				searchCalls++
				return `{"subsonic-response":{"status":"ok","searchResult3":{"song":[{"id":"s-1","title":"One More Time","album":"Discovery","artist":"Daft Punk","year":2001}]}}}`, nil
			case strings.HasPrefix(uri, "getPlaylists"):
				playlistCalls++
				return `{"subsonic-response":{"status":"ok","playlists":{"playlist":[]}}}`, nil
			case strings.HasPrefix(uri, "getStarred2"):
				return `{"subsonic-response":{"status":"ok","starred2":{"song":[]}}}`, nil
			default:
				return `{"subsonic-response":{"status":"ok"}}`, nil
			}
		},
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			return &HTTPResponseData{StatusCode: 200, Body: []byte(`{"ok":true}`)}, nil
		},
	})

	adapter.SyncAll()
	adapter.SyncAll()

	if searchCalls != 1 {
		t.Fatalf("expected the unchanged scan count to skip the album walk, got %d calls", searchCalls)
	}
	if playlistCalls != 2 {
		t.Fatalf("expected playlists to sync on both runs, got %d calls", playlistCalls)
	}
}

func TestSubsonicFailedStatusDoesNotWipeHubStateAndReportsActionErrors(t *testing.T) {
	var hubCalls []string
	var completedReqs []ActionCompleteRequest

	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(map[string]string{"server_id": "nd/special id"}),
		ListUsers:  func() ([]string, error) { return []string{"alice"}, nil },
		CallSubsonic: func(uri string) (string, error) {
			switch {
			case strings.HasPrefix(uri, "search3"):
				return `{"subsonic-response":{"status":"ok","searchResult3":{"song":[]}}}`, nil
			case strings.HasPrefix(uri, "getPlaylists"):
				return `{"subsonic-response":{"status":"failed","error":{"code":50,"message":"permission denied"}}}`, nil
			case strings.HasPrefix(uri, "getStarred2"):
				return `{"subsonic-response":{"status":"failed","error":{"code":70,"message":"data unavailable"}}}`, nil
			case strings.HasPrefix(uri, "createPlaylist?"):
				return `{"subsonic-response":{"status":"failed","error":{"code":50,"message":"cannot create playlist"}}}`, nil
			default:
				return `{"subsonic-response":{"status":"failed"}}`, nil
			}
		},
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			hubCalls = append(hubCalls, req.Method+" "+req.URL)
			if strings.HasSuffix(req.URL, "/pending-actions") {
				return &HTTPResponseData{
					StatusCode: 200,
					Body:       []byte(`[{"id":"act/1","serverId":"nd/special id","actionType":"create_playlist","payload":{"name":"Fail Mix","trackIds":["s-1"]}}]`),
				}, nil
			}
			if strings.Contains(req.URL, "/complete") {
				var c ActionCompleteRequest
				_ = json.Unmarshal(req.Body, &c)
				completedReqs = append(completedReqs, c)
			}
			return &HTTPResponseData{StatusCode: 200, Body: []byte(`{"ok":true}`)}, nil
		},
	})

	adapter.SyncAll()
	adapter.ProcessPendingActions()

	for _, call := range hubCalls {
		if strings.Contains(call, "/playlists/sync") || strings.Contains(call, "/favorites/sync") {
			t.Fatalf("failed Subsonic read must NOT wipe Hub state: %s", call)
		}
	}
	if !strings.Contains(strings.Join(hubCalls, "\n"), "/plugins/nd%2Fspecial%20id/actions/act%2F1/complete") {
		t.Fatalf("expected URL-escaped path segments in hub calls, got %v", hubCalls)
	}
	if len(completedReqs) != 1 || completedReqs[0].Ok || !strings.Contains(completedReqs[0].Error, "cannot create playlist") {
		t.Fatalf("expected action completion Ok=false with error message, got %+v", completedReqs)
	}
}

func TestUpsertPlaylistCreatesAndUpdatesExistingPlaylist(t *testing.T) {
	var createdCalls []string
	var updatedCalls []string
	var completed []ActionCompleteRequest

	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(nil),
		ListUsers:  func() ([]string, error) { return []string{"alice"}, nil },
		CallSubsonic: func(uri string) (string, error) {
			switch {
			case strings.HasPrefix(uri, "getPlaylists"):
				return `{"subsonic-response":{"status":"ok","playlists":{"playlist":[{"id":"pl-existing","name":"MelodyBrain Discover Weekly"}]}}}`, nil
			case strings.HasPrefix(uri, "getPlaylist?"):
				return `{"subsonic-response":{"status":"ok","playlist":{"id":"pl-existing","name":"MelodyBrain Discover Weekly","entry":[{"id":"old-1"}]}}}`, nil
			case strings.HasPrefix(uri, "updatePlaylist?"):
				updatedCalls = append(updatedCalls, uri)
				return `{"subsonic-response":{"status":"ok"}}`, nil
			case strings.HasPrefix(uri, "createPlaylist?"):
				createdCalls = append(createdCalls, uri)
				return `{"subsonic-response":{"status":"ok","playlist":{"id":"pl-new-dm"}}}`, nil
			default:
				return `{"subsonic-response":{"status":"ok"}}`, nil
			}
		},
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			if strings.HasSuffix(req.URL, "/pending-actions") {
				return &HTTPResponseData{
					StatusCode: 200,
					Body: []byte(`[
						{"id":"u1","serverId":"nd-test","actionType":"upsert_playlist","payload":{"name":"MelodyBrain Discover Weekly","trackIds":["s-1","s-2"]}},
						{"id":"u2","serverId":"nd-test","actionType":"upsert_playlist","payload":{"name":"MelodyBrain Daily Mix 1","trackIds":["s-3"]}}
					]`),
				}, nil
			}
			if strings.Contains(req.URL, "/complete") {
				var c ActionCompleteRequest
				_ = json.Unmarshal(req.Body, &c)
				completed = append(completed, c)
			}
			return &HTTPResponseData{StatusCode: 200, Body: []byte(`{"ok":true}`)}, nil
		},
	})

	adapter.ProcessPendingActions()

	if len(updatedCalls) != 1 || !strings.Contains(updatedCalls[0], "playlistId=pl-existing") {
		t.Fatalf("expected existing playlist update, got %v", updatedCalls)
	}
	if len(createdCalls) != 1 || !strings.Contains(createdCalls[0], "name=MelodyBrain+Daily+Mix+1") {
		t.Fatalf("expected new playlist creation, got %v", createdCalls)
	}
	if len(completed) != 2 || completed[0].TargetPlaylistId != "pl-existing" || completed[1].TargetPlaylistId != "pl-new-dm" {
		t.Fatalf("unexpected completion results: %+v", completed)
	}
}

func TestLiveMelodyBrainIntegration(t *testing.T) {
	baseURL := strings.TrimRight(os.Getenv("MELODYBRAIN_TEST_URL"), "/")
	if baseURL == "" {
		t.Skip("MELODYBRAIN_TEST_URL not set; skipping live server test")
	}

	httpClient := &http.Client{}
	realSend := func(req HTTPRequestData) (*HTTPResponseData, error) {
		var bodyReader io.Reader
		if req.Body != nil {
			bodyReader = bytes.NewReader(req.Body)
		}
		hreq, err := http.NewRequest(req.Method, req.URL, bodyReader)
		if err != nil {
			return nil, err
		}
		for k, v := range req.Headers {
			hreq.Header.Set(k, v)
		}
		resp, err := httpClient.Do(hreq)
		if err != nil {
			return nil, err
		}
		defer resp.Body.Close()
		b, _ := io.ReadAll(resp.Body)
		return &HTTPResponseData{StatusCode: int32(resp.StatusCode), Body: b}, nil
	}

	// Query real tracks from the running dev bundle
	searchResp, err := realSend(HTTPRequestData{Method: "GET", URL: baseURL + "/api/v1/tracks/search?q=the&limit=6"})
	if err != nil || searchResp.StatusCode != 200 {
		t.Fatalf("live search failed: err=%v status=%v", err, searchResp)
	}
	var found []struct {
		RecordingMbid string `json:"recordingMbid"`
		ArtistName    string `json:"artistName"`
		Title         string `json:"title"`
	}
	if err := json.Unmarshal(searchResp.Body, &found); err != nil || len(found) < 4 {
		t.Fatalf("expected >=4 tracks in live bundle, got err=%v len=%d", err, len(found))
	}

	var deletedPlaylistID string
	adapter := NewAdapter(HostDeps{
		ReadConfig: testConfig(map[string]string{
			"melodybrain_url": baseURL,
			"server_id":       "nd-live-e2e",
			"server_name":     "Navidrome Live Test",
		}),
		SendHTTP:  realSend,
		ListUsers: func() ([]string, error) { return []string{"liveuser"}, nil },
		CallSubsonic: func(uri string) (string, error) {
			switch {
			case strings.HasPrefix(uri, "search3"):
				songs := make([]subsonicSong, 0, len(found))
				for i, tr := range found {
					songs = append(songs, subsonicSong{
						ID:            "nv-live-" + string(rune('1'+i)),
						Title:         tr.Title,
						Artist:        tr.ArtistName,
						Album:         "Live Album",
						MusicBrainzID: tr.RecordingMbid,
					})
				}
				payload, _ := json.Marshal(map[string]any{
					"subsonic-response": map[string]any{
						"status": "ok",
						"searchResult3": map[string]any{"song": songs},
					},
				})
				return string(payload), nil
			case strings.HasPrefix(uri, "getPlaylists"):
				return `{"subsonic-response":{"status":"ok","playlists":{"playlist":[{"id":"pl-live-1","name":"Live Mix"}]}}}`, nil
			case strings.HasPrefix(uri, "getPlaylist?"):
				payload, _ := json.Marshal(map[string]any{
					"subsonic-response": map[string]any{
						"status": "ok",
						"playlist": map[string]any{
							"id":   "pl-live-1",
							"name": "Live Mix",
							"entry": []subsonicSong{
								{ID: "nv-live-1", Title: found[0].Title, Artist: found[0].ArtistName, MusicBrainzID: found[0].RecordingMbid},
								{ID: "nv-live-2", Title: found[1].Title, Artist: found[1].ArtistName, MusicBrainzID: found[1].RecordingMbid},
							},
						},
					},
				})
				return string(payload), nil
			case strings.HasPrefix(uri, "getStarred2"):
				return `{"subsonic-response":{"status":"ok","starred2":{"song":[]}}}`, nil
			case strings.HasPrefix(uri, "createPlaylist?"):
				return `{"subsonic-response":{"status":"ok","playlist":{"id":"pl-live-copy"}}}`, nil
			case strings.HasPrefix(uri, "deletePlaylist?"):
				deletedPlaylistID = uri
				return `{"subsonic-response":{"status":"ok"}}`, nil
			default:
				return `{"subsonic-response":{"status":"ok"}}`, nil
			}
		},
	})

	adapter.SyncAll()
	adapter.ForwardPlaybackReport("liveuser", TrackEventInput{
		ID:              "nv-live-1",
		Title:           found[0].Title,
		Artist:          found[0].ArtistName,
		MBZRecordingID:  found[0].RecordingMbid,
		DurationSeconds: 200,
	}, "stopped", 15000, 1700001000)

	recs := adapter.RecommendSimilar(SeedInput{
		Mbid:   found[0].RecordingMbid,
		Artist: found[0].ArtistName,
		Title:  found[0].Title,
	}, "liveuser", 5)
	if len(recs) == 0 {
		t.Fatal("expected >=1 in-library similar track recommendation from real MelodyBrain.Api")
	}

	// Trigger extend copy via Hub API, then run pending action + undo
	extResp, err := realSend(HTTPRequestData{
		Method:  "POST",
		URL:     baseURL + "/api/v1/playlists/extend",
		Headers: map[string]string{"Content-Type": "application/json"},
		Body:    []byte(`{"serverId":"nd-live-e2e","playlistId":"pl-live-1","mode":"create_copy","previewOnly":false,"limit":3}`),
	})
	if err != nil || extResp.StatusCode != 200 {
		t.Fatalf("live playlist extend failed: err=%v resp=%+v", err, extResp)
	}
	var ext struct {
		SnapshotId string `json:"snapshotId"`
	}
	_ = json.Unmarshal(extResp.Body, &ext)

	adapter.ProcessPendingActions()

	undoResp, err := realSend(HTTPRequestData{
		Method:  "POST",
		URL:     baseURL + "/api/v1/playlists/actions/" + ext.SnapshotId + "/undo",
		Headers: map[string]string{"Content-Type": "application/json"},
		Body:    []byte(`{}`),
	})
	if err != nil || undoResp.StatusCode != 200 {
		t.Fatalf("live playlist undo failed: err=%v resp=%+v", err, undoResp)
	}

	adapter.ProcessPendingActions()
	if !strings.Contains(deletedPlaylistID, "pl-live-copy") {
		t.Fatalf("expected Undo delete_playlist for pl-live-copy, got %q", deletedPlaylistID)
	}
}

func TestSonicSimilarity_PathAndFailOpen(t *testing.T) {
	var capturedSimilar SimilarRequest
	var capturedPath PathRequest

	adapter := NewAdapter(HostDeps{
		ReadConfig: func(key string) (string, bool) {
			if key == "melodybrain_url" {
				return "http://127.0.0.1:8080", true
			}
			if key == "server_id" {
				return "nd-sonic-test", true
			}
			return "", false
		},
		SendHTTP: func(req HTTPRequestData) (*HTTPResponseData, error) {
			switch {
			case strings.HasSuffix(req.URL, "/api/v1/recommend/similar"):
				_ = json.Unmarshal(req.Body, &capturedSimilar)
				return &HTTPResponseData{
					StatusCode: 200,
					Body: []byte(`{"items":[{"serverItemId":"s-2","title":"Digital Love","artistName":"Daft Punk","score":0.91,"matchPercent":91,"inLibrary":true}]}`),
				}, nil
			case strings.HasSuffix(req.URL, "/api/v1/recommend/path"):
				_ = json.Unmarshal(req.Body, &capturedPath)
				return &HTTPResponseData{
					StatusCode: 200,
					Body: []byte(`{"path":[{"serverItemId":"s-1","title":"One More Time","artist":"Daft Punk","distance":0.0},{"serverItemId":"s-2","title":"Digital Love","artist":"Daft Punk","distance":0.18}],"totalDistance":0.18}`),
				}, nil
			default:
				return &HTTPResponseData{StatusCode: 404}, nil
			}
		},
	})

	sim := adapter.RecommendSimilar(SeedInput{ServerItemId: "s-1", Artist: "Daft Punk", Title: "One More Time"}, "alice", 10)
	if capturedSimilar.LibraryOnly || capturedSimilar.Seed == nil || capturedSimilar.Seed.ServerItemId != "s-1" {
		t.Fatalf("unexpected similar request payload: %+v", capturedSimilar)
	}
	if len(sim) != 1 || sim[0].ServerItemID != "s-2" || sim[0].Similarity < 0.90 {
		t.Fatalf("unexpected similar candidates: %+v", sim)
	}

	path := adapter.FindSonicPath(
		SeedInput{ServerItemId: "s-1", Artist: "Daft Punk", Title: "One More Time"},
		SeedInput{ServerItemId: "s-9", Artist: "Massive Attack", Title: "Teardrop"},
		12,
	)
	if capturedPath.LibraryOnly || capturedPath.MaxSteps != 12 || capturedPath.StartTrack.ServerItemId != "s-1" || capturedPath.EndTrack.ServerItemId != "s-9" {
		t.Fatalf("unexpected path request payload: %+v", capturedPath)
	}
	if len(path) != 2 || path[1].ServerItemID != "s-2" || path[1].Similarity < 0.81 || path[1].Similarity > 0.83 {
		t.Fatalf("unexpected path candidates: %+v", path)
	}

	// Verify fail-open behavior on transport errors or timeouts
	offlineAdapter := NewAdapter(HostDeps{
		ReadConfig: func(string) (string, bool) { return "", false },
		SendHTTP: func(HTTPRequestData) (*HTTPResponseData, error) {
			return nil, fmt.Errorf("timeout")
		},
	})
	if res := offlineAdapter.RecommendSimilar(SeedInput{ServerItemId: "s-1"}, "", 5); len(res) != 0 {
		t.Fatalf("expected empty fail-open slice for similar, got %+v", res)
	}
	if res := offlineAdapter.FindSonicPath(SeedInput{ServerItemId: "s-1"}, SeedInput{ServerItemId: "s-2"}, 5); len(res) != 0 {
		t.Fatalf("expected empty fail-open slice for path, got %+v", res)
	}
}
