package main

import (
	"encoding/json"
	"fmt"
	"net/url"
	"strings"
)

// HTTPRequestData models an outbound HTTP request sent through Navidrome's PDK or test double.
type HTTPRequestData struct {
	Method    string
	URL       string
	Headers   map[string]string
	Body      []byte
	TimeoutMs int32
}

// HTTPResponseData models an HTTP response returned by Navidrome's PDK or test double.
type HTTPResponseData struct {
	StatusCode int32
	Body       []byte
}

// HTTPSender abstracts host HTTP transport so it works both in WASM PDK and unit/live tests.
type HTTPSender func(req HTTPRequestData) (*HTTPResponseData, error)

// HubClient communicates with MelodyBrain's unauthenticated /api/v1/* Hub API.
type HubClient struct {
	baseURL   string
	timeoutMs int32
	send      HTTPSender
}

// NewHubClient creates a defensive client with short bounded timeouts.
func NewHubClient(baseURL string, send HTTPSender) *HubClient {
	clean := strings.TrimRight(strings.TrimSpace(baseURL), "/")
	if clean == "" {
		clean = DefaultMelodyBrainURL
	}
	return &HubClient{
		baseURL:   clean,
		timeoutMs: DefaultTimeoutMs,
		send:      send,
	}
}

type ServerRegisterRequest struct {
	ServerId      string   `json:"serverId"`
	ServerType    string   `json:"serverType"`
	ServerName    string   `json:"serverName"`
	PluginVersion string   `json:"pluginVersion,omitempty"`
	Capabilities  []string `json:"capabilities,omitempty"`
}

type LibraryItemInput struct {
	ServerItemId string `json:"serverItemId"`
	Mbid         string `json:"mbid,omitempty"`
	Isrc         string `json:"isrc,omitempty"`
	Artist       string `json:"artist"`
	Title        string `json:"title"`
	Album        string `json:"album,omitempty"`
	Year         *int32 `json:"year,omitempty"`
}

type LibrarySyncRequest struct {
	ServerId   string             `json:"serverId"`
	ReplaceAll bool               `json:"replaceAll"`
	Items      []LibraryItemInput `json:"items"`
}

type PlaylistTrackInput struct {
	ServerItemId string `json:"serverItemId"`
	Mbid         string `json:"mbid,omitempty"`
	Isrc         string `json:"isrc,omitempty"`
	Artist       string `json:"artist"`
	Title        string `json:"title"`
}

type PlaylistSyncItem struct {
	PlaylistId string               `json:"playlistId"`
	Name       string               `json:"name"`
	Tracks     []PlaylistTrackInput `json:"tracks"`
}

type PlaylistsSyncRequest struct {
	ServerId   string             `json:"serverId"`
	ReplaceAll bool               `json:"replaceAll"`
	Playlists  []PlaylistSyncItem `json:"playlists"`
}

type FavoritesSyncRequest struct {
	ServerId string               `json:"serverId"`
	UserId   string               `json:"userId"`
	Items    []PlaylistTrackInput `json:"items"`
}

type EventInput struct {
	ServerId        string `json:"serverId,omitempty"`
	UserId          string `json:"userId,omitempty"`
	ServerItemId    string `json:"serverItemId,omitempty"`
	Mbid            string `json:"mbid,omitempty"`
	Isrc            string `json:"isrc,omitempty"`
	Artist          string `json:"artist,omitempty"`
	Title           string `json:"title,omitempty"`
	EventType       string `json:"eventType"`
	DurationSeconds *int32 `json:"durationSeconds,omitempty"`
	ListenedSeconds *int32 `json:"listenedSeconds,omitempty"`
	PlayedAt        string `json:"playedAt,omitempty"`
}

type SeedInput struct {
	ServerItemId string `json:"serverItemId,omitempty"`
	Mbid         string `json:"mbid,omitempty"`
	Artist       string `json:"artist,omitempty"`
	Title        string `json:"title,omitempty"`
	Query        string `json:"query,omitempty"`
}

type PathTrackInput struct {
	ServerItemId string `json:"serverItemId,omitempty"`
	Mbid         string `json:"mbid,omitempty"`
	Isrc         string `json:"isrc,omitempty"`
	Artist       string `json:"artist,omitempty"`
	Title        string `json:"title,omitempty"`
	Query        string `json:"query,omitempty"`
}

type PathRequest struct {
	ServerId    string          `json:"serverId,omitempty"`
	UserId      string          `json:"userId,omitempty"`
	StartTrack  *PathTrackInput `json:"startTrack"`
	EndTrack    *PathTrackInput `json:"endTrack"`
	MaxSteps    int32           `json:"maxSteps"`
	LibraryOnly bool            `json:"libraryOnly"`
}

type PathStep struct {
	TrackId      int64   `json:"trackId"`
	ServerItemId string  `json:"serverItemId"`
	Mbid         string  `json:"mbid"`
	Isrc         string  `json:"isrc"`
	Artist       string  `json:"artist"`
	Title        string  `json:"title"`
	Distance     float64 `json:"distance"`
}

type PathResponse struct {
	Path          []PathStep `json:"path"`
	TotalDistance float64    `json:"totalDistance"`
}

type SimilarRequest struct {
	ServerId             string      `json:"serverId,omitempty"`
	UserId               string      `json:"userId,omitempty"`
	Seed                 *SeedInput  `json:"seed,omitempty"`
	Seeds                []SeedInput `json:"seeds,omitempty"`
	LibraryOnly          bool        `json:"libraryOnly"`
	IncludeMissing       bool        `json:"includeMissing"`
	Limit                int32       `json:"limit"`
	PrefetchMissingCount int32       `json:"prefetchMissingCount,omitempty"`
}

type RecommendItem struct {
	TrackId       int64   `json:"trackId"`
	ServerItemId  string  `json:"serverItemId"`
	RecordingMbid string  `json:"recordingMbid"`
	Isrc          string  `json:"isrc"`
	ArtistName    string  `json:"artistName"`
	Title         string  `json:"title"`
	Score         float64 `json:"score"`
	MatchPercent  int32   `json:"matchPercent"`
	InLibrary     bool    `json:"inLibrary"`
}

type SimilarResponse struct {
	Items []RecommendItem `json:"items"`
}

type PendingAction struct {
	Id         string          `json:"id"`
	ServerId   string          `json:"serverId"`
	SnapshotId string          `json:"snapshotId"`
	ActionType string          `json:"actionType"`
	Payload    json.RawMessage `json:"payload"`
}

type PendingActionPayload struct {
	SnapshotId       string   `json:"snapshotId"`
	PlaylistId       string   `json:"playlistId"`
	SourcePlaylistId string   `json:"sourcePlaylistId"`
	Name             string   `json:"name"`
	TrackIds         []string `json:"trackIds"`
}

type ActionCompleteRequest struct {
	Ok               bool   `json:"ok"`
	TargetPlaylistId string `json:"targetPlaylistId,omitempty"`
	Error            string `json:"error,omitempty"`
}

func (c *HubClient) doJSON(method, path string, reqBody any, respOut any) error {
	if c.send == nil {
		return fmt.Errorf("http transport not configured")
	}
	var payload []byte
	if reqBody != nil {
		var err error
		payload, err = json.Marshal(reqBody)
		if err != nil {
			return err
		}
	}

	headers := map[string]string{
		"Accept": "application/json",
	}
	if payload != nil {
		headers["Content-Type"] = "application/json"
	}

	resp, err := c.send(HTTPRequestData{
		Method:    method,
		URL:       c.baseURL + path,
		Headers:   headers,
		Body:      payload,
		TimeoutMs: c.timeoutMs,
	})
	if err != nil {
		return err
	}
	if resp == nil {
		return fmt.Errorf("empty http response")
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		msg := strings.TrimSpace(string(resp.Body))
		if len(msg) > 200 {
			msg = msg[:200]
		}
		return fmt.Errorf("melodybrain %s %s returned %d: %s", method, path, resp.StatusCode, msg)
	}
	if respOut != nil && len(resp.Body) > 0 {
		if err := json.Unmarshal(resp.Body, respOut); err != nil {
			return err
		}
	}
	return nil
}

func (c *HubClient) RegisterServer(req ServerRegisterRequest) error {
	return c.doJSON("POST", "/api/v1/servers/register", req, nil)
}

func (c *HubClient) SyncLibrary(req LibrarySyncRequest) error {
	return c.doJSON("POST", "/api/v1/library/sync", req, nil)
}

func (c *HubClient) SyncPlaylists(req PlaylistsSyncRequest) error {
	return c.doJSON("POST", "/api/v1/playlists/sync", req, nil)
}

func (c *HubClient) SyncFavorites(req FavoritesSyncRequest) error {
	return c.doJSON("POST", "/api/v1/favorites/sync", req, nil)
}

func (c *HubClient) SendEvent(req EventInput) error {
	return c.doJSON("POST", "/api/v1/events", req, nil)
}

func (c *HubClient) RecommendSimilar(req SimilarRequest) (*SimilarResponse, error) {
	var out SimilarResponse
	if err := c.doJSON("POST", "/api/v1/recommend/similar", req, &out); err != nil {
		return nil, err
	}
	return &out, nil
}

func (c *HubClient) RecommendPath(req PathRequest) (*PathResponse, error) {
	var out PathResponse
	if err := c.doJSON("POST", "/api/v1/recommend/path", req, &out); err != nil {
		return nil, err
	}
	return &out, nil
}

func (c *HubClient) PendingActions(serverID string) ([]PendingAction, error) {
	var out []PendingAction
	if err := c.doJSON("GET", "/api/v1/plugins/"+url.PathEscape(serverID)+"/pending-actions", nil, &out); err != nil {
		return nil, err
	}
	return out, nil
}

func (c *HubClient) CompleteAction(serverID, actionID string, req ActionCompleteRequest) error {
	return c.doJSON("POST", "/api/v1/plugins/"+url.PathEscape(serverID)+"/actions/"+url.PathEscape(actionID)+"/complete", req, nil)
}
