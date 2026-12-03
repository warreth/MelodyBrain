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
  search: (query) =>
    request(`/api/tracks/search?q=${encodeURIComponent(query)}&limit=8`),
  radio: (trackId, limit = 12) =>
    request("/api/recommend/radio", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({
        seeds: [{ trackId }],
        limit,
        adventure: 0.5,
      }),
    }),
  discoverWeekly: (history) =>
    request("/api/recommend/discover-weekly", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ history, limit: 12 }),
    }),
  dailyMixes: (history) =>
    request("/api/recommend/daily-mixes", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ history, mixCount: 4, tracksPerMix: 8 }),
    }),
  recentHistory: (limit = 50) => request(`/api/library/recent?limit=${limit}`),
  syncLibrary: () => request("/api/library/sync", { method: "POST" }),
  libraryStatus: () => request("/api/library/status"),
  scanLibrary: () => request("/api/library/scan", { method: "POST" }),
  playlists: () => request("/api/playlists"),
  playlist: (id) => request(`/api/playlists/${encodeURIComponent(id)}`),
  extendPlaylist: (id, payload) =>
    request(`/api/playlists/${encodeURIComponent(id)}/extend`, {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify(payload),
    }),
  playlistExtend: (seeds, limit = 12, clusters = 3, adventure = 0.5) =>
    request("/api/recommend/playlist-extend", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({
        seeds: seeds.map((trackId) => ({ trackId })),
        limit,
        clusters,
        adventure,
      }),
    }),
  download: (jobId) => request(`/api/downloads/${encodeURIComponent(jobId)}`),
  downloads: (limit = 20) => request(`/api/downloads?limit=${limit}`),
  updateCheck: (tier) =>
    request(`/api/updater/check?tier=${encodeURIComponent(tier)}`),
  updateApply: (tier) =>
    request("/api/updater/apply", {
      method: "POST",
      headers: JSON_HEADERS,
      body: JSON.stringify({ tier }),
    }),
  updateProgress: () => request("/api/updater/progress"),
};
