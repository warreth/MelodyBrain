async function request(path, options = {}) {
  const isFormData = typeof FormData !== 'undefined' && options.body instanceof FormData;
  const headers = isFormData
    ? { ...(options.headers || {}) }
    : { 'Content-Type': 'application/json', ...(options.headers || {}) };

  const response = await fetch(path, {
    ...options,
    headers,
  });

  if (response.status === 204) {
    return null;
  }

  const text = await response.text();
  let data = null;
  if (text) {
    try {
      data = JSON.parse(text);
    } catch {
      data = { message: text };
    }
  }

  if (!response.ok) {
    const detail = data?.detail || data?.message || data?.error || data?.title || `Request failed (${response.status})`;
    const err = new Error(detail);
    err.status = response.status;
    err.payload = data;
    throw err;
  }

  return data;
}

function buildQuery(params = {}) {
  const sp = new URLSearchParams();
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== null && value !== '') {
      sp.set(key, String(value));
    }
  }
  const str = sp.toString();
  return str ? `?${str}` : '';
}

export const api = {
  health: () => request('/api/v1/health'),
  status: () => request('/api/v1/status'),
  model: () => request('/api/v1/model'),
  activityDownloads: () => request('/api/v1/activity/downloads'),
  activity: (params = {}) => request(`/api/v1/activity${buildQuery(params)}`),
  servers: () => request('/api/v1/servers'),
  blockServer: (serverId) => request(`/api/v1/servers/${encodeURIComponent(serverId)}/block`, {
    method: 'POST',
    body: '{}',
  }),
  unblockServer: (serverId) => request(`/api/v1/servers/${encodeURIComponent(serverId)}/unblock`, {
    method: 'POST',
    body: '{}',
  }),
  deleteServer: (serverId) => request(`/api/v1/servers/${encodeURIComponent(serverId)}`, {
    method: 'DELETE',
  }),
  pluginConfig: (serverId) => request(`/api/v1/plugins/${encodeURIComponent(serverId)}/config`),
  heartbeat: (body) => request('/api/v1/servers/heartbeat', {
    method: 'POST',
    body: JSON.stringify(body),
  }),

  updaterStatus: () => request('/api/v1/updater/status'),
  updaterCheck: (params = {}) => request(`/api/v1/updater/check${buildQuery(params)}`),
  updaterProgress: () => request('/api/v1/updater/progress'),
  updaterApply: (body = {}) => request('/api/v1/updater/apply', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  updaterStart: (body = {}) => request('/api/v1/updater/start', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  updaterPause: () => request('/api/v1/updater/pause', {
    method: 'POST',
    body: '{}',
  }),
  updaterResume: () => request('/api/v1/updater/resume', {
    method: 'POST',
    body: '{}',
  }),
  updaterCancel: () => request('/api/v1/updater/cancel', {
    method: 'POST',
    body: '{}',
  }),
  tasks: () => request('/api/v1/tasks'),
  controlTask: (kind, action) => request(`/api/v1/tasks/${encodeURIComponent(kind)}/${encodeURIComponent(action)}`, {
    method: 'POST',
    body: '{}',
  }),

  settings: () => request('/api/v1/settings'),
  saveSettings: (body) => request('/api/v1/settings', {
    method: 'PUT',
    body: JSON.stringify(body),
  }),
  testDownloader: (body) => request('/api/v1/settings/test/downloader', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  autoDetectDownloader: () => request('/api/v1/settings/autodetect/downloader', {
    method: 'POST',
    body: '{}',
  }),
  melodyBridgePlaylists: () => request('/api/v1/settings/melodybridge/playlists'),
  melodyBridgeDownloads: () => request('/api/v1/settings/melodybridge/downloads-settings'),
  saveMelodyBridgeDownloads: (body) => request('/api/v1/settings/melodybridge/downloads-settings', {
    method: 'PUT',
    body: JSON.stringify(body),
  }),

  search: (q, limit = 8) => request(`/api/v1/tracks/search${buildQuery({ q, limit })}`),
  resolve: (params) => request(`/api/v1/tracks/resolve${buildQuery(params)}`),

  recommendSimilar: (body) => request('/api/v1/recommend/similar', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  recommendMix: (body) => request('/api/v1/recommend/mix', {
    method: 'POST',
    body: JSON.stringify(body),
  }),

  playlists: (serverId = '') => request(`/api/v1/playlists${buildQuery({ serverId })}`),
  playlist: (id, serverId = '') => request(`/api/v1/playlists/${encodeURIComponent(id)}${buildQuery({ serverId })}`),
  extendPlaylist: (body) => request('/api/v1/playlists/extend', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  runningPlaylist: (body) => request('/api/v1/playlists/running', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  smartShufflePlaylist: (body) => request('/api/v1/playlists/smart-shuffle', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  detectPlaylistBpm: (id, serverId = '') => request(`/api/v1/playlists/${encodeURIComponent(id)}/bpm${buildQuery({ serverId })}`),
  playlistActions: (limit = 25) => request(`/api/v1/playlists/actions${buildQuery({ limit })}`),
  undoPlaylistAction: (snapshotId) => request(`/api/v1/playlists/actions/${encodeURIComponent(snapshotId)}/undo`, {
    method: 'POST',
    body: '{}',
  }),

  nowPlaying: () => request('/api/v1/now-playing'),
  diagnosticsExportUrl: () => '/api/v1/diagnostics/export',
  taste: () => request('/api/v1/taste'),
  feedback: (body) => request('/api/v1/feedback', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  deleteFeedback: (id) => request(`/api/v1/feedback/${encodeURIComponent(id)}`, {
    method: 'DELETE',
  }),

  testListenBrainz: (body) => request('/api/v1/history/listenbrainz/test', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  importListenBrainz: (body) => request('/api/v1/history/import/listenbrainz', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  importStatus: () => request('/api/v1/history/import/status'),
  importPause: () => request('/api/v1/history/import/pause', {
    method: 'POST',
    body: '{}',
  }),
  importResume: () => request('/api/v1/history/import/resume', {
    method: 'POST',
    body: '{}',
  }),
  importCancel: () => request('/api/v1/history/import/cancel', {
    method: 'POST',
    body: '{}',
  }),
  importHistoryFile: (file) => {
    const form = new FormData();
    form.append('file', file);
    return request('/api/v1/history/import/upload', {
      method: 'POST',
      body: form,
    });
  },

  automation: () => request('/api/v1/automation'),
  saveAutomation: (body) => request('/api/v1/automation', {
    method: 'PUT',
    body: JSON.stringify(body),
  }),
  runAutomation: (kind) => request(`/api/v1/automation/${encodeURIComponent(kind)}/run`, {
    method: 'POST',
    body: '{}',
  }),

  enqueueDownload: (body) => request('/api/v1/downloads', {
    method: 'POST',
    body: JSON.stringify(body),
  }),
  download: (jobId) => request(`/api/v1/downloads/${encodeURIComponent(jobId)}`),
  downloads: (limit = 30) => request(`/api/v1/downloads${buildQuery({ limit })}`),
};
