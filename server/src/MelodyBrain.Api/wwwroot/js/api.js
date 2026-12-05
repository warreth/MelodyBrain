const JSON_HEADERS = { "Content-Type": "application/json" };

export class ApiError extends Error {
  constructor(message, status) {
    super(message);
    this.name = "ApiError";
    this.status = status;
  }
}

async function request(path, options = {}) {
  const response = await fetch(path, options);
  const contentType = response.headers.get("content-type") || "";
  const body = contentType.includes("application/json")
    ? await response.json().catch(() => null)
    : await response.text().catch(() => "");
  if (!response.ok) {
    const message =
      (body && (body.detail || body.message || body.title)) ||
      (typeof body === "string" && body) ||
      `Request failed (${response.status})`;
    throw new ApiError(message, response.status);
  }
  return body;
}

export const api = {
  settings: () => request("/api/settings"),
  saveSettings: (settings) =>
    request("/api/settings", {
      method: "PUT",
      headers: JSON_HEADERS,
      body: JSON.stringify(settings),
    }),
  testMusic: (settings) =>
    request("/api/settings/test/music", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify(settings),
    }),
  testDownloader: (settings) =>
    request("/api/settings/test/downloader", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify(settings),
    }),
  model: () => request("/api/model"),
  automation: () => request("/api/automation"),
  saveAutomation: (config) =>
    request("/api/automation", {
      method: "PUT",
      headers: JSON_HEADERS,
      body: JSON.stringify(config),
    }),
  runAutomation: (task) =>
    request(`/api/automation/${encodeURIComponent(task)}/run`, { method: "POST" }),
  melodyBridgePlaylists: () => request("/api/settings/melodybridge/playlists"),
  melodyBridgeDownloads: () => request("/api/settings/melodybridge/downloads-settings"),
  saveMelodyBridgeDownloads: (settings) =>
    request("/api/settings/melodybridge/downloads-settings", {
      method: "PUT",
      headers: JSON_HEADERS,
      body: JSON.stringify(settings),
    }),
  importMelodyBridgeConnection: () =>
    request("/api/settings/melodybridge/import-connection", { method: "POST" }),
  syncMelodyBridgeConnection: (updateExisting = false) =>
    request("/api/settings/melodybridge/sync-connection", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ updateExisting }),
    }),
  resolve: (query) => request(`/api/tracks/resolve?query=${encodeURIComponent(query)}`),
  search: (query) =>
    request(`/api/tracks/search?q=${encodeURIComponent(query)}&limit=8`),
  radio: (seed, limit = 12, adventure = 0.5, familiarityMix = 60) =>
    request("/api/recommend/radio", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({
        seeds: [typeof seed === "number" ? { trackId: seed } : seed],
        limit,
        adventure,
        familiarityMix,
      }),
    }),
  discoverWeekly: (history, genreFilter = "", familiarityMix = 20) =>
    request("/api/recommend/discover-weekly", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ history, limit: 12, genreFilter, familiarityMix }),
    }),
  dailyMixes: (history, familiarityMix = 60) =>
    request("/api/recommend/daily-mixes", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ history, mixCount: 4, tracksPerMix: 8, familiarityMix }),
    }),
  feedback: (payload) =>
    request("/api/feedback", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify(payload),
    }),
  deleteFeedback: (id) =>
    request(`/api/feedback/${encodeURIComponent(id)}`, { method: "DELETE" }),
  taste: () => request("/api/taste"),
  queueActions: (limit = 20) => request(`/api/queue/actions?limit=${limit}`),
  historyEvents: (limit = 50) => request(`/api/taste/events?limit=${limit}`),
  importListenBrainz: (username, maxListens = 500) =>
    request("/api/history/import/listenbrainz", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ username, maxListens }),
    }),
  importHistoryFile: (file) => {
    const body = new FormData();
    body.append("file", file);
    return request("/api/history/import/upload", { method: "POST", body });
  },
  smartShuffle: (payload) =>
    request("/api/playlists/smart-shuffle", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify(payload),
    }),
  recentHistory: (limit = 50) => request(`/api/library/recent?limit=${limit}`),
  syncLibrary: () => request("/api/library/sync", { method: "POST" }),
  libraryStatus: () => request("/api/library/status"),
  scanLibrary: () => request("/api/library/scan", { method: "POST" }),
  playlists: () => request("/api/playlists"),
  playlist: (id) => request(`/api/playlists/${encodeURIComponent(id)}`),
  createPlaylist: (name, trackIds, format, target) =>
    request("/api/playlists", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ name, trackIds, format, target }),
    }),
  extendPlaylist: (id, payload) =>
    request(`/api/playlists/${encodeURIComponent(id)}/extend`, {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify(payload),
    }),
  playlistExtend: (seeds, limit = 12, clusters = 3, adventure = 0.5, genreFilter = "", familiarityMix = 60) =>
    request("/api/recommend/playlist-extend", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({
        seeds: seeds.map((trackId) => ({ trackId })),
        limit,
        clusters,
        adventure,
        genreFilter,
        familiarityMix,
      }),
    }),
  download: (jobId) => request(`/api/downloads/${encodeURIComponent(jobId)}`),
  downloads: (limit = 50) => request(`/api/downloads?limit=${limit}`),
  enqueueDownload: (track) =>
    request("/api/downloads", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({
        trackId: track.trackId,
        mbid: track.recordingMbid,
        isrc: track.isrc,
        artist: track.artistName,
        title: track.title,
        target: "discovery",
      }),
    }),
  updateCheck: (tier, channel) =>
    request(`/api/updater/check?tier=${encodeURIComponent(tier)}&channel=${encodeURIComponent(channel)}`),
  updateApply: (tier, channel) =>
    request("/api/updater/apply", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ tier, channel }),
    }),
  updateProgress: () => request("/api/updater/progress"),
};
