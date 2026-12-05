import { api, ApiError } from "./api.js";

const $ = (selector, root = document) => root.querySelector(selector);
const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];
const esc = (value) =>
  String(value ?? "").replace(/[&<>"']/g, (char) => ({
    "&": "&amp;",
    "<": "&lt;",
    ">": "&gt;",
    '"': "&quot;",
    "'": "&#039;",
  }[char]));

const state = {
  view: "discover",
  settings: null,
  model: null,
  automation: null,
  selectedSeed: null,
  searchResults: [],
  searchIndex: -1,
  searchToken: 0,
  searchTimer: null,
  searchFallback: null,
  history: [],
  radioItems: [],
  discoverItems: [],
  mixes: [],
  playlists: [],
  playlist: null,
  suggestions: [],
  selectedSuggestions: new Set(),
  suggestionToken: 0,
  suggestionTimer: null,
  trackCache: new Map(),
  downloads: new Map(),
  downloadsTimer: null,
  downloadBarHidden: false,
  updateAvailable: false,
  updateTimer: null,
  toastTimer: null,
  taste: null,
  queueActions: [],
  settingsTab: "connections",
  smartShufflePreview: null,
  smartShuffleReturnFocus: null,
  hiddenTracks: new Map(),
};

const THEME_KEY = "melody-theme";

function applyTheme(theme, persist = true) {
  const dark = theme !== "light";
  document.documentElement.dataset.theme = dark ? "dark" : "light";
  const toggle = $("#theme-toggle");
  if (toggle) {
    toggle.dataset.themeIcon = dark ? "moon" : "sun";
    toggle.setAttribute("aria-label", dark ? "Switch to light mode" : "Switch to dark mode");
    toggle.title = dark ? "Switch to light mode" : "Switch to dark mode";
  }
  if (persist) {
    try {
      localStorage.setItem(THEME_KEY, dark ? "dark" : "light");
    } catch (error) {
      // Storage can be blocked. The theme still follows this session.
    }
  }
}

function initTheme() {
  let stored = null;
  try {
    stored = localStorage.getItem(THEME_KEY);
  } catch (error) {
    stored = null;
  }
  const systemLight = window.matchMedia
    && window.matchMedia("(prefers-color-scheme: light)").matches;
  const initial = stored === "light" || stored === "dark"
    ? stored
    : (systemLight ? "light" : "dark");
  applyTheme(initial, false);
  $("#theme-toggle")?.addEventListener("click", () => {
    applyTheme(document.documentElement.dataset.theme === "dark" ? "light" : "dark");
  });
}

function setStatus(element, message, tone = "neutral") {
  if (!element) return;
  element.textContent = message;
  element.dataset.tone = tone;
}

function showToast(message, tone = "neutral") {
  const toast = $("#toast");
  if (!toast) return;
  toast.textContent = message;
  toast.dataset.tone = tone;
  toast.classList.add("is-visible");
  clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(() => toast.classList.remove("is-visible"), 5000);
}

function showUndoToast(message, onUndo) {
  const toast = $("#toast");
  if (!toast) return;
  toast.innerHTML = `<span>${esc(message)}</span><button class="text-button" type="button" id="toast-undo">Undo</button>`;
  toast.dataset.tone = "neutral";
  toast.classList.add("is-visible");
  clearTimeout(state.toastTimer);
  const undo = $("#toast-undo");
  if (undo) {
    undo.addEventListener("click", async () => {
      undo.disabled = true;
      try {
        await onUndo();
      } finally {
        toast.classList.remove("is-visible");
      }
    }, { once: true });
  }
  state.toastTimer = setTimeout(() => toast.classList.remove("is-visible"), 8000);
}

function reasonLabel(reason) {
  const value = String(reason || "").trim();
  if (!value) return "";
  if (value === "radio") return "Similar vibe";
  if (value === "known") return "Familiar favorite";
  if (value === "new") return "New discovery";
  if (value === "early_skip") return "Early skip";
  if (value === "mid_skip") return "Mid skip";
  if (value === "completed") return "Completed";
  if (value === "replayed") return "Replayed";
  if (value === "synced_play") return "Synced play";
  if (/^cluster\s+\d+$/i.test(value)) return "Taste cluster";
  return value;
}

function hideTrackRows(trackId) {
  const elements = $$(`[data-track-row="${trackId}"]`);
  if (!elements.length) return [];
  const snapshots = elements.map((element) => ({
    parent: element.parentElement,
    next: element.nextSibling,
    node: element.cloneNode(true),
  }));
  elements.forEach((element) => element.remove());
  return snapshots;
}

function restoreTrackRows(snapshots) {
  for (const snapshot of snapshots) {
    if (snapshot.parent && snapshot.node) {
      snapshot.parent.insertBefore(snapshot.node, snapshot.next);
    }
  }
}

function formatNumber(value) {
  return typeof value === "number" ? value.toLocaleString() : String(value ?? "");
}

function formatCompact(value) {
  if (!Number.isFinite(value)) return "0";
  if (value >= 1_000_000) return `${(value / 1_000_000).toFixed(value % 1_000_000 ? 1 : 0)}M`;
  if (value >= 1_000) return `${Math.round(value / 1_000)}k`;
  return String(value);
}

function formatBytes(value) {
  if (!Number.isFinite(value) || value <= 0) return "unknown";
  const units = ["B", "KB", "MB", "GB"];
  let size = value;
  let unit = 0;
  while (size >= 1024 && unit < units.length - 1) {
    size /= 1024;
    unit += 1;
  }
  return `${size.toFixed(size >= 10 || unit === 0 ? 0 : 1)} ${units[unit]}`;
}

function shortSha(value) {
  return value ? `${value.slice(0, 10)}...` : "unknown";
}

function tagList(tags) {
  return (tags || "")
    .split(",")
    .map((tag) => tag.trim())
    .filter(Boolean)
    .slice(0, 3);
}

function tagsMarkup(tags) {
  const values = tagList(tags).slice(0, 2);
  return values.length
    ? `<span class="track-tags">${values.map((tag) => `<span class="track-tag">${esc(tag)}</span>`).join("")}</span>`
    : "";
}

function activeJob(trackId) {
  return state.downloads.get(Number(trackId)) || null;
}

function trackState(item) {
  const job = activeJob(item.trackId);
  if (job) {
    const status = (job.status || "").toLowerCase();
    if (status === "queued") return { label: "Queued", tone: "queued" };
    if (status === "downloading") return { label: "Downloading", tone: "downloading" };
    if (status === "completed") return { label: "Downloaded", tone: "library" };
    if (status === "failed") return { label: "Download failed", tone: "failed" };
  }
  return item.inLibrary
    ? { label: "In library", tone: "library" }
    : { label: "Missing", tone: "missing" };
}

function scoreLabel(item) {
  const score = Number(item.score);
  if (!Number.isFinite(score) || score <= 0) return "";
  return `${Math.min(99, Math.max(1, Math.round(score * 100)))}%`;
}

function trackRow(item, index, options = {}) {
  state.trackCache.set(Number(item.trackId), item);
  const status = trackState(item);
  const score = scoreLabel(item);
  const checkbox = options.selectable
    ? `<input class="track-check" type="checkbox" data-suggestion-id="${Number(item.trackId)}" aria-label="Select ${esc(item.title)}">`
    : `<span class="track-index">${String(index + 1).padStart(2, "0")}</span>`;
  const job = activeJob(item.trackId);
  const downloadAction = !item.inLibrary && (!job || (job.status || "").toLowerCase() === "failed")
    ? `<button class="track-action" type="button" data-action="download" data-track-id="${Number(item.trackId)}" aria-label="Download ${esc(item.title)}" title="Download">
         <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 3v12"/><path d="m7 10 5 5 5-5"/><path d="M5 21h14"/></svg>
       </button>`
    : "";
  return `
    <div class="track-row${options.selectable ? " suggestion-row" : ""}" data-track-row="${Number(item.trackId)}">
      ${checkbox}
      <div class="track-main">
        <span class="track-title">${esc(item.title)}</span>
        <span class="track-byline">${esc(item.artistName || "Unknown artist")}${item.releaseYear ? ` <span class="byline-separator">·</span> ${esc(item.releaseYear)}` : ""}</span>
        ${tagsMarkup(item.tags)}
      </div>
      <div class="track-side">
        <span class="track-status track-status--${status.tone}"><span class="track-status-dot" aria-hidden="true"></span>${esc(status.label)}</span>
        ${item.reason ? `<span class="track-reason" title="${esc(item.reason)}">${esc(reasonLabel(item.reason))}</span>` : ""}
        ${score ? `<span class="track-score" title="Match ${score}">${score}</span>` : ""}
      </div>
      <div class="track-actions">
        <button class="track-action" type="button" data-action="radio" data-track-id="${Number(item.trackId)}" aria-label="Start radio from ${esc(item.title)}" title="Radio">
          <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4.9 6.9a10 10 0 0 0 0 10.2"/><path d="M8.2 9.2a6.4 6.4 0 0 0 0 5.6"/><path d="M15.8 9.2a6.4 6.4 0 0 1 0 5.6"/><path d="M19.1 6.9a10 10 0 0 1 0 10.2"/><circle cx="12" cy="12" r="1.6"/></svg>
        </button>
        ${downloadAction}
        <button class="track-action track-action--danger" type="button" data-action="less-like" data-track-id="${Number(item.trackId)}" aria-label="Less like ${esc(item.title)}" title="Less like this">
          <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M17 14V3"/><path d="M17 4h4l-1.6 6H17"/><path d="M14 3H8.4a2 2 0 0 0-2 1.6l-1.5 7A2 2 0 0 0 6.9 14H10l-1 5a2.2 2.2 0 0 0 2.1 2.8L14 14"/></svg>
        </button>
      </div>
    </div>`;
}

function renderTracks(container, items, options = {}) {
  if (!container) return;
  if (!items || items.length === 0) {
    container.innerHTML = "";
    return;
  }
  container.innerHTML = items.map((item, index) => trackRow(item, index, options)).join("");
}

function setBusy(button, busy, label) {
  if (!button) return;
  if (busy) {
    button.dataset.original = button.textContent;
    button.textContent = label || "Working";
    button.disabled = true;
  } else {
    button.textContent = button.dataset.original || button.textContent;
    button.disabled = false;
  }
}

function updateSearchActive() {
  const results = $$("#search-results [role='option']");
  results.forEach((result, index) => {
    const active = index === state.searchIndex;
    result.setAttribute("aria-selected", active ? "true" : "false");
    result.classList.toggle("is-active", active);
    if (active) {
      result.scrollIntoView({ block: "nearest" });
    }
  });
  $("#search-input").setAttribute(
    "aria-activedescendant",
    state.searchIndex >= 0 ? `search-result-${state.searchIndex}` : ""
  );
}

function clearSearch() {
  state.searchResults = [];
  state.searchIndex = -1;
  state.searchFallback = null;
  $("#search-results").innerHTML = "";
  $("#search-fallback").hidden = true;
}

function showSelection(seed, label) {
  state.selectedSeed = seed;
  $("#radio-button").disabled = false;
  $("#search-selection").hidden = false;
  $("#search-selection").innerHTML = `
    <span><strong>${esc(label)}</strong></span>
    <button class="text-button" type="button" id="clear-selection">Clear seed</button>`;
  $("#clear-selection").addEventListener("click", () => {
    state.selectedSeed = null;
    $("#radio-button").disabled = true;
    $("#search-input").value = "";
    $("#search-selection").hidden = true;
    clearSearch();
    $("#search-fallback").hidden = true;
  });
}

function selectSearchResult(index) {
  const track = state.searchResults[index];
  if (!track) return;
  showSelection({ trackId: track.trackId }, `${track.title} by ${track.artistName}`);
  $("#search-input").value = track.title;
  $("#search-results").innerHTML = "";
  state.searchIndex = -1;
  $("#search-fallback").hidden = true;
  $("#search-input").focus();
}

function renderSearchResults(results) {
  const container = $("#search-results");
  container.innerHTML = results
    .map((track, index) => `
      <li id="search-result-${index}" role="option" aria-selected="false">
        <button type="button" class="search-result" data-result-index="${index}">
          <span class="search-result-main">
            <strong>${esc(track.title)}</strong>
            <small>${esc(track.artistName)}${track.releaseYear ? ` / ${esc(track.releaseYear)}` : ""}</small>
          </span>
          <span class="search-result-tags">${tagsMarkup(track.tags)}</span>
        </button>
      </li>`)
    .join("");
  $$(".search-result", container).forEach((button) => {
    button.addEventListener("click", () => selectSearchResult(Number(button.dataset.resultIndex)));
  });
  state.searchIndex = results.length ? 0 : -1;
  updateSearchActive();
}

async function searchMusic(query) {
  const token = ++state.searchToken;
  if (!query.trim()) {
    clearSearch();
    setStatus($("#search-hint"), "Type to search. Use up and down arrows, then Enter to choose.", "neutral");
    return;
  }
  setStatus($("#search-hint"), "Searching the local index.", "loading");
  $("#search-fallback").hidden = true;
  try {
    const results = await api.search(query.trim());
    if (token !== state.searchToken) return;
    state.searchResults = results;
    state.searchFallback = null;
    $("#search-fallback").hidden = true;
    if (results.length) {
      renderSearchResults(results);
      setStatus($("#search-hint"), `${results.length} matches. Use up and down arrows, then Enter.`, "success");
      return;
    }

    try {
      const fallback = await api.resolve(query.trim());
      if (token !== state.searchToken) return;
      if (fallback?.artist) {
        state.searchFallback = { artist: fallback.artist.name };
        $("#search-fallback").hidden = false;
        $("#search-fallback").innerHTML = `
          <span>Matched an artist through fallback: <strong>${esc(fallback.artist.name)}</strong></span>
          <button class="text-button" type="button" data-action="use-fallback">Use artist radio</button>`;
        setStatus($("#search-hint"), "No exact track. Artist fallback is available.", "neutral");
      } else {
        setStatus($("#search-hint"), "No matching track or artist.", "error");
      }
    } catch (error) {
      if (token !== state.searchToken) return;
      setStatus($("#search-hint"), error.status === 404 ? "No matching track or artist." : error.message, "error");
    }
  } catch (error) {
    if (token !== state.searchToken) return;
    clearSearch();
    setStatus($("#search-hint"), error.message, "error");
  }
}

async function startRadio(seed = state.selectedSeed) {
  if (!seed) {
    const query = $("#search-input").value.trim();
    if (!query) return;
    seed = { query };
  }
  const button = $("#radio-button");
  setBusy(button, true, "Tuning");
  setStatus($("#radio-state"), "Reading nearby tracks from the local index.", "loading");
  try {
    const result = await api.radio(seed, 12, 0.5, Number(state.settings?.familiarityMix ?? 60));
    state.selectedSeed = seed;
    state.radioItems = result.items || [];
    renderTracks($("#radio-results"), state.radioItems);
    const source = result.seedMethod === "artist_fallback"
      ? "Matched artist through fallback."
      : `${result.count} tracks from the ${result.model.tier} model.`;
    setStatus($("#radio-state"), source, "success");
  } catch (error) {
    setStatus($("#radio-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function loadModel() {
  try {
    state.model = await api.model();
    const model = state.model;
    const installed = model.tracks > 0 && model.version !== "not installed";
    $("#sidebar-model").textContent = installed
      ? `${model.tier[0].toUpperCase()}${model.tier.slice(1)} · ${formatCompact(model.tracks)}`
      : "No model";
    $("#model-version").textContent = installed ? model.version : "No model installed";
    $("#model-tier-label").textContent = installed ? model.tier : "";
    $("#model-state-badge").textContent = installed ? "ready" : "not installed";
    $("#model-facts").innerHTML = installed
      ? `
        <dt>Tracks</dt><dd>${formatNumber(model.tracks)}</dd>
        <dt>Artists</dt><dd>${formatNumber(model.artists)}</dd>
        <dt>Vectors</dt><dd>${formatNumber(model.dims)} dims</dd>
        <dt>Bundle</dt><dd>${esc(formatBytes(model.bundleBytes))}</dd>
        <dt>Checksum</dt><dd title="${esc(model.sha256 || "")}">${esc(shortSha(model.sha256))}</dd>`
      : '<dt>Status</dt><dd>Install a model to start discovery</dd>';
    $("#connection-status").innerHTML = installed
      ? '<span class="status-dot" aria-hidden="true"></span><span>Model ready</span>'
      : '<span class="status-dot status-dot--error" aria-hidden="true"></span><span>Model missing</span>';
    const applyButton = $("#apply-update-button");
    if (applyButton) {
      applyButton.textContent = installed ? "Install update" : "Install model";
    }
    const checkButton = $("#check-update-button");
    if (checkButton) {
      checkButton.textContent = installed ? "Check for update" : "Find model";
    }
  } catch (error) {
    $("#sidebar-model").textContent = "Model unavailable";
    $("#model-state-badge").textContent = "unavailable";
    $("#model-version").textContent = "Unavailable";
    $("#model-tier-label").textContent = "";
    $("#model-facts").innerHTML = "";
    $("#connection-status").innerHTML =
      '<span class="status-dot status-dot--error" aria-hidden="true"></span><span>Model unavailable</span>';
    showToast(error.message, "error");
  }
}

async function loadSettings() {
  try {
    state.settings = await api.settings();
    fillSettingsForm(state.settings);
    updateProviderBadges();
    updateMelodyBridgeLink();
    if (state.settings?.downloaderProvider === "melodybridge") {
      // The settings page must not wait on a slow or offline MelodyBridge.
      void loadMelodyBridge();
    }
  } catch (error) {
    showToast(error.message, "error");
  }
}

function fillSettingsForm(settings) {
  $("#music-provider").value = settings.musicServerProvider || "none";
  $("#music-url").value = settings.musicServerUrl || "";
  $("#music-username").value = settings.musicServerUsername || "";
  $("#music-user-id").value = settings.musicServerUserId || "";
  $("#downloader-provider").value = settings.downloaderProvider || "none";
  $("#downloader-url").value = settings.downloaderUrl || "";
  $("#downloader-public-url").value = settings.downloaderPublicUrl || "";
  $("#download-format").value = settings.downloadFormat || "default";
  $("#download-target").value = settings.downloadTarget || "discovery";
  $("#download-target-playlist").value = settings.downloadTargetPlaylist || "downloads";
  $("#model-tier").value = settings.modelTier || "lite";
  $("#update-channel").value = settings.updateChannel || "stable";
  $("#tracking-enabled").checked = Boolean(settings.trackingEnabled);
  $("#tracking-poll").value = settings.trackingPollSeconds ?? 15;
  $("#early-skip").value = settings.earlySkipSeconds ?? 3;
  $("#time-awareness").checked = settings.timeOfDayAwareness !== false;
  $("#reranker-preset").value = settings.rerankerPreset || "balanced";
  $("#familiarity-mix").value = settings.familiarityMix ?? 60;
  $("#autoplay-enabled").checked = Boolean(settings.autoplayEnabled);
  $("#autoplay-device-filter").value = settings.autoplayDeviceFilter || "";
  $("#auto-prefetch-missing").checked = Boolean(settings.autoPrefetchMissing);
  $("#prefetch-daily-limit").value = settings.autoPrefetchDailyLimit ?? 20;
  $("#smart-shuffle-insert-every").value = settings.smartShuffleInsertEvery ?? 3;
  $("#smart-shuffle-mix").value = settings.smartShuffleFamiliarityMix ?? 60;
  updateFamiliarityLabels();

  $("#music-password").value = "";
  $("#music-api-key").value = "";
  $("#downloader-api-key").value = "";
  updateSecretPlaceholders();
}

function normalizeUrlValue(value) {
  return String(value || "").trim().replace(/\/+$/, "");
}

function updateFamiliarityLabels() {
  const mix = Number($("#familiarity-mix")?.value ?? 60);
  const smart = Number($("#smart-shuffle-mix")?.value ?? 60);
  const modal = Number($("#smart-familiarity")?.value ?? smart);
  const extender = Number($("#familiarity")?.value ?? mix);
  if ($("#familiarity-mix-value")) $("#familiarity-mix-value").textContent = `${mix}% familiar`;
  if ($("#smart-shuffle-mix-value")) $("#smart-shuffle-mix-value").textContent = `${smart}% familiar`;
  if ($("#smart-familiarity-value")) $("#smart-familiarity-value").textContent = `${modal}% familiar`;
  if ($("#familiarity-value")) $("#familiarity-value").textContent = `${extender}% familiar`;
}

function updateSecretPlaceholders() {
  const settings = state.settings || {};
  const sameMusicServer =
    $("#music-provider").value === (settings.musicServerProvider || "none")
    && normalizeUrlValue($("#music-url").value) === normalizeUrlValue(settings.musicServerUrl);
  const sameDownloader =
    $("#downloader-provider").value === (settings.downloaderProvider || "none")
    && normalizeUrlValue($("#downloader-url").value) === normalizeUrlValue(settings.downloaderUrl);

  $("#music-password").placeholder = sameMusicServer && settings.musicServerPasswordConfigured
    ? "Saved. Leave blank to keep."
    : "";
  $("#music-api-key").placeholder = sameMusicServer && settings.musicServerApiKeyConfigured
    ? "Saved. Leave blank to keep."
    : "";
  $("#downloader-api-key").placeholder = sameDownloader && settings.downloaderApiKeyConfigured
    ? "Saved. Leave blank to keep."
    : "";
}

function updateMelodyBridgeLink() {
  const link = $("#melodybridge-open");
  const topLink = $("#bridge-link");
  const url = ($("#downloader-public-url").value || "").trim();
  if (topLink) {
    const configured = state.settings?.downloaderProvider === "melodybridge";
    topLink.hidden = !configured;
    topLink.href = url || "http://localhost:3333";
  }
  if (!link) return;
  if (!url) {
    link.hidden = true;
    link.removeAttribute("href");
    return;
  }
  link.hidden = false;
  link.href = url;
}

function updateMelodyBridgePanel() {
  const active = $("#downloader-provider").value === "melodybridge";
  $("#melodybridge-panel").hidden = !active;
  if (active) {
    updateMelodyBridgeLink();
  }
}

function renderMelodyBridgePlaylists(playlists) {
  const select = $("#download-target-playlist");
  const saved = state.settings?.downloadTargetPlaylist || "downloads";
  const items = Array.isArray(playlists) ? playlists : [];
  select.innerHTML = "";
  for (const playlist of items) {
    const option = document.createElement("option");
    option.value = playlist.isSystemDownloads ? "downloads" : playlist.id;
    option.textContent = playlist.isSystemLiked
      ? `${playlist.name} (Liked)`
      : playlist.name;
    select.appendChild(option);
  }
  if (items.length === 0) {
    const option = document.createElement("option");
    option.value = "downloads";
    option.textContent = "Downloads";
    select.appendChild(option);
  }
  const match = items.find((playlist) =>
    (playlist.isSystemDownloads ? "downloads" : playlist.id) === saved
    || playlist.name === saved);
  select.value = match
    ? (match.isSystemDownloads ? "downloads" : match.id)
    : "downloads";
}

function fillMelodyBridgeDownloads(settings) {
  $("#melodybridge-retention-days").value = settings?.retentionDays ?? 0;
  $("#melodybridge-max-gb").value = settings?.maxGb ?? 0;
}

async function loadMelodyBridge() {
  if ($("#downloader-provider").value !== "melodybridge") return;
  setStatus($("#melodybridge-connection-status"), "Reading MelodyBridge playlists and cleanup settings.", "loading");
  try {
    const [playlists, downloads] = await Promise.all([
      api.melodyBridgePlaylists(),
      api.melodyBridgeDownloads(),
    ]);
    renderMelodyBridgePlaylists(playlists);
    fillMelodyBridgeDownloads(downloads);
    setStatus($("#melodybridge-connection-status"), "MelodyBridge is reachable.", "success");
  } catch (error) {
    setStatus(
      $("#melodybridge-connection-status"),
      `${error.message} Check the MelodyBridge URL and API key.`,
      "error"
    );
  }
}

async function importMelodyBridgeConnection() {
  const button = $("#melodybridge-import-button");
  setBusy(button, true, "Importing");
  setStatus($("#melodybridge-connection-status"), "Importing the default connection from MelodyBridge.", "loading");
  try {
    state.settings = await api.importMelodyBridgeConnection();
    fillSettingsForm(state.settings);
    updateProviderBadges();
    updateSecretPlaceholders();
    updateMelodyBridgePanel();
    setStatus($("#melodybridge-connection-status"), "Media server connection imported.", "success");
  } catch (error) {
    setStatus($("#melodybridge-connection-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function syncMelodyBridgeConnection() {
  const button = $("#melodybridge-sync-button");
  setBusy(button, true, "Syncing");
  setStatus($("#melodybridge-connection-status"), "Saving the media server and sending it to MelodyBridge.", "loading");
  try {
    state.settings = await api.saveSettings(collectSettings());
    updateProviderBadges();
    updateSecretPlaceholders();
    const result = await api.syncMelodyBridgeConnection(
      $("#melodybridge-update-existing").checked
    );
    const warning = result.warning ? ` ${result.warning}` : "";
    setStatus(
      $("#melodybridge-connection-status"),
      `${result.name || result.kind || "Connection"} saved in MelodyBridge.${warning}`,
      result.warning ? "error" : "success"
    );
  } catch (error) {
    setStatus($("#melodybridge-connection-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function saveMelodyBridgeDownloads() {
  const button = $("#melodybridge-save-downloads-button");
  setBusy(button, true, "Saving");
  setStatus($("#melodybridge-downloads-status"), "Saving Downloads cleanup settings.", "loading");
  try {
    const updated = await api.saveMelodyBridgeDownloads({
      retentionDays: Number($("#melodybridge-retention-days").value) || 0,
      maxGb: Number($("#melodybridge-max-gb").value) || 0,
    });
    fillMelodyBridgeDownloads(updated);
    setStatus($("#melodybridge-downloads-status"), "Downloads cleanup saved.", "success");
  } catch (error) {
    setStatus($("#melodybridge-downloads-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function loadAutomation() {
  try {
    state.automation = await api.automation();
    fillAutomationForm(state.automation);
  } catch (error) {
    showToast(error.message, "error");
  }
}

function fillAutomationForm(automation) {
  const config = automation?.config || {};
  $("#discover-enabled").checked = Boolean(config.discoverWeeklyEnabled);
  $("#discover-day").value = config.discoverWeeklyDay || "Monday";
  $("#discover-time").value = config.discoverWeeklyTime || "06:00";
  $("#daily-enabled").checked = Boolean(config.dailyMixesEnabled);
  $("#daily-time").value = config.dailyMixesTime || "05:00";
  $("#auto-download").checked = Boolean(config.autoDownloadMissing);
  $("#smart-shuffle-automation").checked = Boolean(config.smartShuffleEnabled);
  $("#max-downloads").value = config.maxDownloadsPerRun || 15;
  $("#automation-timezone").textContent = "server time";
  $("#automation-timezone").title = automation?.timeZone || "";
  renderAutomationRun("discover", automation?.discoverWeekly);
  renderAutomationRun("daily", automation?.dailyMixes);
}

function formatAutomationTime(value) {
  if (!value) return "unknown time";
  const timeZone = state.automation?.timeZone;
  try {
    return new Date(value).toLocaleString(undefined, timeZone ? { timeZone } : undefined);
  } catch {
    return new Date(value).toLocaleString();
  }
}

function renderAutomationRun(prefix, run) {
  const element = $(`#${prefix}-last`);
  if (!element) return;
  if (!run || run.status === "never") {
    element.textContent = "Never run";
    element.dataset.tone = "neutral";
    return;
  }

  const when = formatAutomationTime(run.finishedAt || run.startedAt);
  if (run.status === "running") {
    element.textContent = `Running since ${when}`;
    element.dataset.tone = "loading";
    return;
  }

  const parts = [
    `${run.status === "ok" ? "Last run" : "Last run failed"} ${when}`,
  ];
  if (Number(run.trackCount) > 0) {
    parts.push(`${formatNumber(run.trackCount)} tracks`);
  }
  if (Number(run.downloadsQueued) > 0) {
    parts.push(`${formatNumber(run.downloadsQueued)} downloads queued`);
  }
  element.textContent = parts.join(", ");
  element.dataset.tone = run.status === "ok" ? "success" : "error";
  if (run.status !== "ok" && run.error) {
    element.textContent += `. ${run.error}`;
  }
}

function collectAutomationConfig() {
  return {
    discoverWeeklyEnabled: $("#discover-enabled").checked,
    discoverWeeklyDay: $("#discover-day").value,
    discoverWeeklyTime: $("#discover-time").value || "06:00",
    dailyMixesEnabled: $("#daily-enabled").checked,
    dailyMixesTime: $("#daily-time").value || "05:00",
    autoDownloadMissing: $("#auto-download").checked,
    smartShuffleEnabled: $("#smart-shuffle-automation").checked,
    maxDownloadsPerRun: Number($("#max-downloads").value) || 15,
  };
}

async function saveAutomation(event) {
  event.preventDefault();
  const button = event.submitter;
  if (button) setBusy(button, true, "Saving");
  setStatus($("#automation-status"), "Saving automation settings.", "loading");
  try {
    state.automation = await api.saveAutomation(collectAutomationConfig());
    fillAutomationForm(state.automation);
    setStatus($("#automation-status"), "Automation saved.", "success");
  } catch (error) {
    setStatus($("#automation-status"), error.message, "error");
  } finally {
    if (button) setBusy(button, false);
  }
}

async function runAutomation(task, button) {
  const runButtons = $$("[data-automation-run]");
  runButtons.forEach((runButton) => {
    runButton.disabled = true;
  });
  setBusy(button, true, "Running");
  setStatus($("#automation-status"), "Running automation. This can take a few seconds.", "loading");
  try {
    state.automation = await api.saveAutomation(collectAutomationConfig());
    const result = await api.runAutomation(task);
    await loadAutomation();
    setStatus(
      $("#automation-status"),
      result.status === "ok"
        ? "Automation completed."
        : `Automation failed: ${result.error || "unknown error"}`,
      result.status === "ok" ? "success" : "error"
    );
  } catch (error) {
    await loadAutomation();
    setStatus($("#automation-status"), error.message, "error");
  } finally {
    runButtons.forEach((runButton) => {
      runButton.disabled = false;
    });
    setBusy(button, false);
  }
}

function collectSettings() {
  return {
    musicServerProvider: $("#music-provider").value,
    musicServerUrl: $("#music-url").value.trim(),
    musicServerUsername: $("#music-username").value,
    musicServerPassword: $("#music-password").value,
    musicServerApiKey: $("#music-api-key").value,
    musicServerUserId: $("#music-user-id").value,
    downloaderProvider: $("#downloader-provider").value,
    downloaderUrl: $("#downloader-url").value.trim(),
    downloaderApiKey: $("#downloader-api-key").value,
    downloaderPublicUrl: $("#downloader-public-url").value.trim(),
    downloadFormat: $("#download-format").value,
    downloadTarget: $("#download-target").value,
    downloadTargetPlaylist: $("#download-target-playlist").value || "downloads",
    modelTier: $("#model-tier").value,
    updateChannel: $("#update-channel").value,
    trackingEnabled: $("#tracking-enabled").checked,
    trackingPollSeconds: Number($("#tracking-poll").value) || 15,
    earlySkipSeconds: Number($("#early-skip").value) || 3,
    timeOfDayAwareness: $("#time-awareness").checked,
    rerankerPreset: $("#reranker-preset").value,
    familiarityMix: Number($("#familiarity-mix").value),
    autoplayEnabled: $("#autoplay-enabled").checked,
    autoplayDeviceFilter: $("#autoplay-device-filter").value.trim(),
    autoPrefetchMissing: $("#auto-prefetch-missing").checked,
    autoPrefetchDailyLimit: Number($("#prefetch-daily-limit").value) || 0,
    smartShuffleInsertEvery: Number($("#smart-shuffle-insert-every").value) || 3,
    smartShuffleFamiliarityMix: Number($("#smart-shuffle-mix").value),
  };
}

function updateProviderBadges() {
  const music = $("#music-provider").value;
  const downloader = $("#downloader-provider").value;
  $("#music-provider-badge").textContent = music === "none" ? "not configured" : music;
  $("#downloader-provider-badge").textContent = downloader === "none" ? "not configured" : downloader;
  $("#tracking-badge").textContent = $("#tracking-enabled").checked ? "on" : "off";
  $("#autoplay-badge").textContent = $("#autoplay-enabled").checked ? "on" : "off";
  updateMelodyBridgePanel();
}

function setView(view) {
  if (!["discover", "extender", "taste", "settings"].includes(view)) return;
  state.view = view;
  $$(".view").forEach((section) => {
    const active = section.dataset.view === view;
    section.classList.toggle("is-visible", active);
    section.hidden = !active;
  });
  $$("[data-view-link]").forEach((link) => {
    const active = link.dataset.viewLink === view;
    link.classList.toggle("is-active", active);
    if (active) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
  });
  const titles = {
    discover: "Discover",
    extender: "Playlist extender",
    taste: "Taste & activity",
    settings: "Settings",
  };
  const subtitles = {
    discover: "Start with a track, or let the model pick from recent listening.",
    extender: "Choose a playlist, preview additions, then save a separate copy.",
    taste: "Your recent plays, top artists and the feedback you gave.",
    settings: "Connections, personalization, model and automation.",
  };
  $("#view-title").textContent = titles[view];
  $("#view-subtitle").textContent = subtitles[view];
  document.title = `MelodyBrain | ${view[0].toUpperCase()}${view.slice(1)}`;
  if (view === "extender" && state.playlists.length === 0
      && state.settings?.musicServerProvider !== "none") {
    loadPlaylists();
  }
  if (view === "taste") {
    void loadTaste();
  }
  if (view === "settings") {
    setSettingsTab(state.settingsTab);
    void loadQueueActions();
  }
}

function updateDownloadBar() {
  const bar = $("#download-bar");
  const jobs = [...state.downloads.values()];
  const active = jobs.filter((job) => ["queued", "downloading"].includes((job.status || "").toLowerCase()));
  if (!active.length || state.downloadBarHidden) {
    bar.hidden = true;
    return;
  }
  const completed = jobs.filter((job) => job.status === "completed").length;
  const failed = jobs.filter((job) => job.status === "failed").length;
  $("#download-summary").textContent =
    `${active.length} active, ${completed} complete${failed ? `, ${failed} failed` : ""}`;
  const total = Math.max(jobs.length, 1);
  $("#download-progress").style.width = `${Math.round((completed / total) * 100)}%`;
  bar.hidden = false;
}

async function loadDownloads() {
  try {
    const jobs = await api.downloads(100);
    const next = new Map();
    for (const job of jobs) {
      if (job.trackId !== null && job.trackId !== undefined) {
        next.set(Number(job.trackId), job);
      }
    }
    const hadActive = [...state.downloads.values()].some((job) =>
      ["queued", "downloading"].includes((job.status || "").toLowerCase()));
    state.downloads = next;
    updateDownloadBar();
    refreshTrackViews();
    const hasActive = [...next.values()].some((job) =>
      ["queued", "downloading"].includes((job.status || "").toLowerCase()));
    if (hasActive && !state.downloadsTimer) {
      state.downloadsTimer = setTimeout(async () => {
        state.downloadsTimer = null;
        await loadDownloads();
      }, 2500);
    }
    const failed = [...next.values()].filter((job) =>
      (job.status || "").toLowerCase() === "failed").length;
    if (hadActive && !hasActive) {
      showToast(
        failed ? `${failed} download${failed === 1 ? "" : "s"} failed.` : "Download queue is idle.",
        failed ? "error" : "success"
      );
    }
  } catch {
    // A queue refresh should never interrupt the primary workflow.
  }
}

function refreshTrackViews() {
  if (state.radioItems.length) renderTracks($("#radio-results"), state.radioItems);
  if (state.discoverItems.length) renderTracks($("#discover-weekly-results"), state.discoverItems);
  if (state.suggestions.length && !$("#suggestion-list").contains(document.activeElement)) {
    renderSuggestions();
  }
  if (state.mixes.length) renderMixCards(state.mixes);
}

async function enqueueDownload(item) {
  try {
    const job = await api.enqueueDownload(item);
    state.downloads.set(Number(item.trackId), job);
    state.downloadBarHidden = false;
    updateDownloadBar();
    showToast(`Queued ${item.title}.`, "success");
    await loadDownloads();
  } catch (error) {
    showToast(error.message, "error");
  }
}

function renderMixCards(mixes) {
  const container = $("#daily-results");
  if (!mixes || mixes.length === 0) {
    container.innerHTML = "";
    return;
  }
  container.innerHTML = mixes.map((mix, index) => `
    <article class="mix-card">
      <div class="mix-cover" aria-hidden="true"><span>${String(index + 1).padStart(2, "0")}</span></div>
      <div class="mix-body">
        <div class="mix-heading">
          <div>
            <h3>${esc(mix.name)}</h3>
            <p class="mix-meta">${esc(mix.count)} tracks / ${esc(mix.items.filter((item) => item.inLibrary).length)} known</p>
          </div>
          <button class="button button--quiet button--small" type="button" data-action="push-mix" data-mix-index="${index}">Save to server</button>
        </div>
        <div class="track-list">${mix.items.map((item, itemIndex) => trackRow(item, itemIndex)).join("")}</div>
      </div>
    </article>`).join("");
  state.mixes = mixes;
}

async function buildDailyMixes() {
  const button = $("#daily-button");
  setBusy(button, true, "Reading");
  setStatus($("#daily-state"), "Sorting recent listening into taste clusters.", "loading");
  $("#daily-results").innerHTML = "";
  state.mixes = [];
  try {
    const history = await loadHistory();
    if (history.items.length === 0) {
      setStatus($("#daily-state"), history.message || "Connect a music server in Settings to build daily mixes.", "error");
      return;
    }
    const result = await api.dailyMixes(history.items, Number(state.settings?.familiarityMix ?? 60));
    renderMixCards(result.mixes || []);
    setStatus($("#daily-state"), `${result.mixes.length} mixes built from your recent listening.`, "success");
  } catch (error) {
    setStatus($("#daily-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function loadHistory() {
  const response = await api.recentHistory(50);
  return {
    items: response.items || [],
    message: response.message || null,
  };
}

async function buildDiscoverWeekly() {
  const button = $("#discover-weekly-button");
  setBusy(button, true, "Reading");
  setStatus($("#discover-weekly-state"), "Reading recent listening history.", "loading");
  $("#discover-weekly-results").innerHTML = "";
  state.discoverItems = [];
  try {
    const history = await loadHistory();
    if (history.items.length === 0) {
      setStatus($("#discover-weekly-state"), history.message || "Connect a music server in Settings to build from listening history.", "error");
      return;
    }
    const result = await api.discoverWeekly(history.items, "", 20);
    state.discoverItems = result.items || [];
    renderTracks($("#discover-weekly-results"), state.discoverItems);
    setStatus($("#discover-weekly-state"), `${result.count} tracks outside your library.`, "success");
  } catch (error) {
    setStatus($("#discover-weekly-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function pushMix(index) {
  const mix = state.mixes?.[index];
  if (!mix) return;
  if (!state.settings || state.settings.musicServerProvider === "none") {
    setStatus($("#daily-state"), "Connect a Jellyfin or Navidrome server in Settings before saving a mix.", "error");
    return;
  }
  const trackIds = mix.items.map((item) => item.trackId);
  try {
    const result = await api.createPlaylist(
      mix.name,
      trackIds,
      state.settings.downloadFormat || "default",
      "library"
    );
    setStatus($("#daily-state"), `${mix.name} saved to ${state.settings.musicServerProvider}. ${result.downloadsQueued} missing tracks queued.`, "success");
    await loadDownloads();
  } catch (error) {
    setStatus($("#daily-state"), error.message, "error");
  }
}

async function loadPlaylists() {
  const select = $("#playlist-select");
  const button = $("#refresh-playlists-button");
  if (!state.settings || state.settings.musicServerProvider === "none") {
    state.playlists = [];
    select.innerHTML = '<option value="">Add a music server in Settings first</option>';
    select.disabled = true;
    $("#load-playlist-button").disabled = true;
    $("#playlist-count-badge").textContent = "not configured";
    setStatus($("#playlist-state"), "Add a music server in Settings, then load its playlists.", "neutral");
    return;
  }
  setBusy(button, true, "Loading");
  setStatus($("#playlist-state"), "Reading playlists from the configured music server.", "loading");
  try {
    state.playlists = await api.playlists();
    select.innerHTML = state.playlists.length
      ? state.playlists.map((playlist) =>
        `<option value="${esc(playlist.id)}">${esc(playlist.name)} (${esc(playlist.trackCount)})</option>`).join("")
      : '<option value="">No playlists found</option>';
    select.disabled = state.playlists.length === 0;
    $("#load-playlist-button").disabled = state.playlists.length === 0;
    $("#playlist-count-badge").textContent = `${state.playlists.length} available`;
    setStatus($("#playlist-state"), state.playlists.length
      ? `${state.playlists.length} playlists available.`
      : "No playlists were returned by the music server.", state.playlists.length ? "success" : "neutral");
  } catch (error) {
    state.playlists = [];
    select.innerHTML = '<option value="">Could not load playlists</option>';
    select.disabled = true;
    $("#load-playlist-button").disabled = true;
    $("#playlist-count-badge").textContent = "error";
    setStatus($("#playlist-state"), `${error.message} Check the connection in Settings.`, "error");
  } finally {
    setBusy(button, false);
  }
}

async function loadPlaylist() {
  const id = $("#playlist-select").value;
  if (!id) return;
  const button = $("#load-playlist-button");
  setBusy(button, true, "Loading");
  setStatus($("#playlist-state"), "Loading playlist tracks.", "loading");
  $("#playlist-tracks").innerHTML = "";
  $("#suggestion-list").innerHTML = "";
  $("#suggestions-state").textContent = "";
  $("#suggest-button").disabled = true;
  $("#add-download-button").disabled = true;
  $("#smart-shuffle-button").disabled = true;
  try {
    state.playlist = await api.playlist(id);
    $("#smart-shuffle-button").disabled = state.playlist.tracks.length === 0;
    $("#playlist-count-badge").textContent = `${state.playlist.tracks.length} tracks`;
    const rows = state.playlist.tracks.map((track) => `
      <div class="playlist-row">
        <span class="playlist-index">${esc(track.serverId.slice(0, 2))}</span>
        <span class="track-main">
          <span class="track-title">${esc(track.title)}</span>
          <span class="track-byline">${esc(track.artist)}${track.album ? ` / ${esc(track.album)}` : ""}</span>
        </span>
        <span class="track-side">
          ${track.trackId !== null
            ? '<span class="status-badge status-badge--library">In model</span>'
            : '<span class="status-badge status-badge--missing">Not matched</span>'}
        </span>
      </div>`).join("");
    $("#playlist-tracks").innerHTML = rows || '<p class="result-state">This playlist is empty.</p>';
    const mapped = state.playlist.tracks.filter((track) => track.trackId !== null);
    $("#suggest-button").disabled = mapped.length === 0;
    setStatus($("#playlist-state"), mapped.length
      ? `${state.playlist.tracks.length} tracks, ${mapped.length} matched to the model.`
      : "No playlist tracks match the model. Sync the library first.", mapped.length ? "success" : "error");
    if (mapped.length) {
      await suggestForPlaylist(true);
    }
  } catch (error) {
    setStatus($("#playlist-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

function updateAdventureLabel() {
  $("#adventure-value").textContent = Number($("#adventure").value).toFixed(2);
  updateFamiliarityLabels();
}

function updateSuggestionPreview() {
  const suggestions = state.suggestions;
  $("#preview-count").textContent = formatNumber(suggestions.length);
  $("#preview-missing").textContent = formatNumber(suggestions.filter((item) => !item.inLibrary).length);
  $("#preview-artists").textContent = formatNumber(new Set(suggestions.map((item) => item.artistId)).size);
}

function renderSuggestions() {
  const list = $("#suggestion-list");
  list.innerHTML = state.suggestions
    .map((item, index) => trackRow(item, index, { selectable: true }))
    .join("");
  $$("input[data-suggestion-id]", list).forEach((checkbox) => {
    checkbox.checked = state.selectedSuggestions.has(Number(checkbox.dataset.suggestionId));
  });
  updateSuggestionPreview();
  updateSuggestionButton();
}

function updateSuggestionButton() {
  const button = $("#add-download-button");
  if (!button) return;
  button.disabled = state.selectedSuggestions.size === 0;
  button.textContent = state.selectedSuggestions.size
    ? `Add ${state.selectedSuggestions.size} selected and request missing`
    : "Add selected and request missing";
}

function scheduleSuggestionPreview() {
  clearTimeout(state.suggestionTimer);
  state.suggestionTimer = setTimeout(() => suggestForPlaylist(true), 400);
}

async function suggestForPlaylist(live = false) {
  if (!state.playlist) return;
  const mapped = state.playlist.tracks
    .filter((track) => track.trackId !== null)
    .map((track) => track.trackId);
  if (mapped.length === 0) {
    setStatus($("#suggestions-state"), "No matched playlist tracks to use as seeds.", "error");
    return;
  }
  const token = ++state.suggestionToken;
  if (!live) {
    setBusy($("#suggest-button"), true, "Thinking");
    setStatus($("#suggestions-state"), "Clustering the playlist and looking for additions.", "loading");
  } else {
    setStatus($("#suggestions-state"), "Updating preview.", "loading");
  }
  try {
    const adventure = Number($("#adventure").value);
    const genre = $("#genre-filter").value.trim();
    const result = await api.playlistExtend(
      mapped,
      12,
      3,
      adventure,
      genre,
      Number($("#familiarity").value)
    );
    if (token !== state.suggestionToken) return;
    const previous = state.selectedSuggestions;
    state.suggestions = result.items || [];
    const available = new Set(state.suggestions.map((item) => item.trackId));
    state.selectedSuggestions = new Set([...previous].filter((id) => available.has(id)));
    renderSuggestions();
    setStatus($("#suggestions-state"), `${state.suggestions.length} suggestions, ${state.suggestions.filter((item) => !item.inLibrary).length} missing from your library.`, "success");
  } catch (error) {
    if (token !== state.suggestionToken) return;
    setStatus($("#suggestions-state"), error.message, "error");
  } finally {
    if (!live) setBusy($("#suggest-button"), false);
  }
}

function selectAllMissing() {
  state.selectedSuggestions = new Set(
    state.suggestions.filter((item) => !item.inLibrary).map((item) => item.trackId)
  );
  renderSuggestions();
}

async function addSelectedAndDownload() {
  if (!state.playlist || state.selectedSuggestions.size === 0) return;
  const button = $("#add-download-button");
  setBusy(button, true, "Adding");
  setStatus($("#suggestions-state"), "Adding tracks to the playlist and queueing missing downloads.", "loading");
  try {
    const result = await api.extendPlaylist(state.playlist.id, {
      trackIds: [...state.selectedSuggestions],
      format: state.settings?.downloadFormat || "default",
      target: "library",
    });
    setStatus($("#suggestions-state"), `${result.addedToPlaylist} added to the playlist. ${result.downloadsQueued} missing tracks queued.`, "success");
    state.downloadBarHidden = false;
    await loadDownloads();
  } catch (error) {
    setStatus($("#suggestions-state"), error.message, "error");
  } finally {
    setBusy(button, false);
    updateSuggestionButton();
  }
}

async function saveSettings(event) {
  event.preventDefault();
  const button = event.submitter;
  if (button) setBusy(button, true, "Saving");
  setStatus($("#save-status"), "Saving settings to local app_config.sqlite.", "loading");
  try {
    state.settings = await api.saveSettings(collectSettings());
    updateProviderBadges();
    updateSecretPlaceholders();
    setStatus($("#save-status"), "Settings saved.", "success");
    if (state.settings.downloaderProvider === "melodybridge") {
      void loadMelodyBridge();
    }
    if (state.view === "extender") {
      await loadPlaylists();
    }
  } catch (error) {
    setStatus($("#save-status"), error.message, "error");
  } finally {
    if (button) setBusy(button, false);
  }
}

async function testMusicConnection() {
  const button = $("#test-music-button");
  setBusy(button, true, "Testing");
  setStatus($("#music-status"), "Contacting the music server.", "loading");
  try {
    const result = await api.testMusic({
      provider: $("#music-provider").value,
      url: $("#music-url").value.trim(),
      apiKey: $("#music-api-key").value,
      username: $("#music-username").value,
      password: $("#music-password").value,
      userId: $("#music-user-id").value,
    });
    setStatus($("#music-status"), `${result.provider}: ${result.message}${result.version ? ` (${result.version})` : ""}`, result.ok ? "success" : "error");
  } catch (error) {
    setStatus($("#music-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function testDownloaderConnection() {
  const button = $("#test-downloader-button");
  setBusy(button, true, "Testing");
  setStatus($("#downloader-status"), "Contacting the downloader.", "loading");
  try {
    const result = await api.testDownloader({
      provider: $("#downloader-provider").value,
      url: $("#downloader-url").value.trim(),
      apiKey: $("#downloader-api-key").value,
    });
    setStatus($("#downloader-status"), `${result.provider}: ${result.message}`, result.ok ? "success" : "error");
  } catch (error) {
    setStatus($("#downloader-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function syncLibrary() {
  const button = $("#sync-library-button");
  setBusy(button, true, "Syncing");
  setStatus($("#music-status"), "Reading the library and matching tracks to the local model.", "loading");
  try {
    const result = await api.syncLibrary();
    setStatus($("#music-status"), `${result.matched} of ${result.total} tracks matched from ${result.provider}.`, "success");
  } catch (error) {
    setStatus($("#music-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function scanLibrary() {
  const button = $("#scan-button");
  setBusy(button, true, "Scanning");
  try {
    const result = await api.scanLibrary();
    setStatus($("#music-status"), result.triggered ? "Library scan requested." : "This server does not support a scan trigger.", result.triggered ? "success" : "error");
  } catch (error) {
    setStatus($("#music-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function checkUpdate() {
  const button = $("#check-update-button");
  const tier = $("#model-tier").value;
  const channel = $("#update-channel").value;
  const installed = Boolean(state.model?.tracks);
  setBusy(button, true, "Checking");
  setStatus($("#update-status"), installed
    ? `Checking the ${channel} channel.`
    : `Finding the ${channel} model bundle.`, "loading");
  try {
    const result = await api.updateCheck(tier, channel);
    state.updateAvailable = result.updateAvailable;
    $("#apply-update-button").disabled = !result.updateAvailable;
    if (result.updateAvailable) {
      $("#apply-update-button").textContent = installed ? "Install update" : "Install model";
    }
    setStatus($("#update-status"), result.updateAvailable
      ? `Version ${result.remote?.version} is available on ${result.channel}.`
      : `The ${result.channel} channel is already current.`, result.updateAvailable ? "success" : "neutral");
  } catch (error) {
    setStatus($("#update-status"), `${error.message} The ${channel} channel may have no manifest yet.`, "error");
  } finally {
    setBusy(button, false);
  }
}

function setProgress(stage, percent, running) {
  const track = $("#update-progress");
  if (!track) return;
  const bar = $(".progress-bar", track);
  const label = $(".progress-label", track);
  track.hidden = false;
  bar.style.width = `${percent}%`;
  bar.setAttribute("aria-valuenow", String(percent));
  label.textContent = `${stage} (${percent}%)`;
  if (!running && percent >= 100) {
    setTimeout(() => { track.hidden = true; }, 1400);
  }
}

async function applyUpdate() {
  const button = $("#apply-update-button");
  const checkButton = $("#check-update-button");
  const tier = $("#model-tier").value;
  const channel = $("#update-channel").value;
  const installed = Boolean(state.model?.tracks);
  setBusy(button, true, installed ? "Installing" : "Downloading");
  if (checkButton) checkButton.disabled = true;
  setStatus($("#update-status"), installed
    ? `Downloading the ${channel} bundle.`
    : `Downloading the ${channel} model. This can take a while.`, "loading");
  setProgress("starting", 2, true);
  state.updateTimer = setInterval(async () => {
    try {
      const progress = await api.updateProgress();
      setProgress(progress.stage, progress.percent, progress.running);
    } catch {
      // Polling is informative only; the apply response is authoritative.
    }
  }, 500);
  try {
    const result = await api.updateApply(tier, channel);
    clearInterval(state.updateTimer);
    state.updateTimer = null;
    setProgress("done", 100, false);
    setStatus($("#update-status"), result.updated ? result.message : "No update was applied.", result.updated ? "success" : "neutral");
    await loadModel();
  } catch (error) {
    clearInterval(state.updateTimer);
    state.updateTimer = null;
    setProgress("failed", 0, false);
    setStatus($("#update-status"), error.message, "error");
  } finally {
    setBusy(button, false);
    if (checkButton) checkButton.disabled = false;
    state.updateAvailable = false;
  }
}

async function lessLikeTrack(trackId) {
  const item = state.trackCache.get(Number(trackId));
  if (!item) return;
  const previous = {
    radioItems: state.radioItems,
    discoverItems: state.discoverItems,
    suggestions: state.suggestions,
    mixes: state.mixes,
  };
  const snapshots = hideTrackRows(trackId);
  state.radioItems = state.radioItems.filter((row) => Number(row.trackId) !== Number(trackId));
  state.discoverItems = state.discoverItems.filter((row) => Number(row.trackId) !== Number(trackId));
  state.suggestions = state.suggestions.filter((row) => Number(row.trackId) !== Number(trackId));
  state.mixes = state.mixes.map((mix) => ({
    ...mix,
    items: mix.items.filter((row) => Number(row.trackId) !== Number(trackId)),
  }));
  let feedback;
  try {
    feedback = await api.feedback({ trackId: Number(trackId), action: "less_like_this" });
  } catch (error) {
    Object.assign(state, previous);
    restoreTrackRows(snapshots);
    showToast(error.message, "error");
    return;
  }
  state.hiddenTracks.set(Number(trackId), { item, snapshots, previous, feedbackId: feedback?.id });
  showUndoToast(`${item.title} will appear less often.`, async () => {
    if (feedback?.id) {
      await api.deleteFeedback(feedback.id);
    }
    Object.assign(state, previous);
    restoreTrackRows(snapshots);
    state.hiddenTracks.delete(Number(trackId));
    showToast("Feedback removed.", "success");
    await loadTaste();
  });
}

function setSettingsTab(tab) {
  const allowed = ["connections", "personalization", "queue", "model"];
  state.settingsTab = allowed.includes(tab) ? tab : "connections";
  $$("[data-settings-tab]").forEach((button) => {
    const active = button.dataset.settingsTab === state.settingsTab;
    button.classList.toggle("is-active", active);
    button.setAttribute("aria-pressed", active ? "true" : "false");
  });
  $$("[data-settings-group]").forEach((group) => {
    group.hidden = group.dataset.settingsGroup !== state.settingsTab;
  });
}

async function loadTaste() {
  if (!state.model?.tracks) {
    setStatus($("#taste-slot"), "Install a model to build a taste profile.", "neutral");
    return;
  }
  try {
    state.taste = await api.taste();
    renderTaste(state.taste);
  } catch (error) {
    setStatus($("#taste-slot"), error.message, "error");
  }
}

function renderTaste(taste) {
  if (!taste) return;
  const feedback = taste.lessLike || [];
  const events = taste.recent || [];
  $("#taste-plays").textContent = formatNumber(taste.totalEvents || 0);
  $("#taste-completed").textContent = formatNumber(taste.completed || 0);
  $("#taste-skips").textContent = formatNumber(taste.earlySkips || 0);
  $("#taste-replayed").textContent = formatNumber(taste.replayed || 0);
  $("#taste-history-badge").textContent = taste.hasEnoughHistory ? "learning active" : "needs more plays";
  $("#taste-artists").innerHTML = (taste.topArtists || []).length
    ? taste.topArtists.map((artist) => `
        <li><span>${esc(artist.name)}</span><strong>${formatNumber(artist.plays)}</strong></li>`).join("")
    : '<li class="empty-line">No completed plays yet.</li>';
  $("#taste-tags").innerHTML = (taste.topTags || []).length
    ? taste.topTags.map((tag) => `<span class="tag">${esc(tag)}</span>`).join("")
    : '<span class="empty-line">Tags appear after the first matched plays.</span>';
  $("#taste-slot").textContent = taste.hasEnoughHistory
    ? `Strongest listening window: ${taste.activeTimeSlot}. ${formatNumber(taste.livePlays)} live and ${formatNumber(taste.syncedPlays)} synced plays.`
    : "Import history or play a few tracks to build a time-of-day profile.";
  $("#taste-feedback").innerHTML = feedback.length
    ? feedback.map((item) => `
        <div class="feedback-row">
          <div>
            <strong>${esc(item.title || "Unknown track")}</strong>
            <span>${esc(item.artistName || "Unknown artist")}</span>
          </div>
          <button class="text-button" type="button" data-feedback-undo="${Number(item.id)}">Undo</button>
        </div>`).join("")
    : '<p class="empty-line">Nothing hidden. Use Less like this on a recommendation to add it here.</p>';
  $("#taste-events").innerHTML = events.length
    ? events.map((event) => `
        <div class="activity-row">
          <span class="activity-dot activity-dot--${esc(event.eventType)}" aria-hidden="true"></span>
          <div>
            <strong>${esc(event.title || "Unknown title")}</strong>
            <span>${esc(event.artist || "Unknown artist")}</span>
          </div>
          <div class="activity-meta">
            <span>${esc(reasonLabel(event.eventType))}</span>
            <time>${formatAutomationTime(event.startedAt)}</time>
          </div>
        </div>`).join("")
    : '<p class="empty-line">No listening activity yet.</p>';
}

async function loadQueueActions() {
  try {
    state.queueActions = await api.queueActions(20);
    $("#queue-actions").innerHTML = state.queueActions.length
      ? state.queueActions.map((item) => `
          <div class="queue-log-row">
            <span class="status-badge status-badge--${item.status === "ok" ? "library" : item.status === "failed" ? "failed" : "queued"}">${esc(item.status)}</span>
            <div>
              <strong>${esc(item.deviceName || item.sessionId || "Session")}</strong>
              <span>${esc(item.message || item.action)}</span>
            </div>
            <time>${formatAutomationTime(item.createdAt)}</time>
          </div>`).join("")
      : '<p class="empty-line">No queue actions yet.</p>';
  } catch (error) {
    $("#queue-actions").innerHTML = `<p class="result-state" data-tone="error">${esc(error.message)}</p>`;
  }
}

function openSmartShuffle() {
  if (!state.playlist) {
    setStatus($("#playlist-state"), "Load a playlist first.", "error");
    return;
  }
  const modal = $("#smart-shuffle-modal");
  state.smartShuffleReturnFocus = document.activeElement;
  modal.hidden = false;
  $("#smart-shuffle-name").value = `${state.playlist.name} (Smart Shuffle)`;
  $("#smart-insert-every").value = state.settings?.smartShuffleInsertEvery || 3;
  $("#smart-familiarity").value = state.settings?.smartShuffleFamiliarityMix ?? 60;
  $("#smart-prefetch-missing").checked = Boolean(state.settings?.autoPrefetchMissing);
  $("#smart-shuffle-preview").innerHTML = "";
  $("#smart-save-button").disabled = true;
  $("#smart-shuffle-playlist").textContent = `Source: ${state.playlist.name}. The original playlist stays unchanged.`;
  setStatus($("#smart-shuffle-status"), "Preview the order before saving.", "neutral");
  updateFamiliarityLabels();
  $("#smart-shuffle-name").focus();
}

function closeSmartShuffle() {
  $("#smart-shuffle-modal").hidden = true;
  state.smartShufflePreview = null;
  if (state.smartShuffleReturnFocus instanceof HTMLElement) {
    state.smartShuffleReturnFocus.focus();
  }
  state.smartShuffleReturnFocus = null;
}

function trapSmartShuffleFocus(event) {
  if (event.key !== "Tab") return;
  const focusable = $$(
    "#smart-shuffle-modal button, #smart-shuffle-modal input, " +
    "#smart-shuffle-modal select, #smart-shuffle-modal textarea, " +
    "#smart-shuffle-modal [tabindex]:not([tabindex='-1'])"
  ).filter((element) => !element.disabled && element.offsetParent !== null);
  if (focusable.length === 0) return;
  const first = focusable[0];
  const last = focusable[focusable.length - 1];
  if (event.shiftKey && document.activeElement === first) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && document.activeElement === last) {
    event.preventDefault();
    first.focus();
  }
}

function smartShufflePayload(previewOnly) {
  return {
    playlistId: state.playlist?.id,
    name: $("#smart-shuffle-name").value.trim() || `${state.playlist?.name || "Playlist"} (Smart Shuffle)`,
    insertEvery: Number($("#smart-insert-every").value) || 3,
    familiarityMix: Number($("#smart-familiarity").value),
    prefetchMissing: $("#smart-prefetch-missing").checked,
    previewOnly,
  };
}

async function previewSmartShuffle() {
  const button = $("#smart-preview-button");
  setBusy(button, true, "Mixing");
  setStatus($("#smart-shuffle-status"), "Shuffling and adding discoveries.", "loading");
  try {
    const result = await api.smartShuffle(smartShufflePayload(true));
    state.smartShufflePreview = result;
    renderSmartShufflePreview(result);
    $("#smart-save-button").disabled = (result.tracks || []).length === 0;
    setStatus(
      $("#smart-shuffle-status"),
      `${result.tracks.length} tracks, ${result.addedCount} discoveries, ${result.missingCount} missing.`,
      "success"
    );
  } catch (error) {
    setStatus($("#smart-shuffle-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

function renderSmartShufflePreview(result) {
  const tracks = result.tracks || [];
  const missing = result.missing || [];
  const rows = tracks.map((track, index) => `
    <div class="smart-row">
      <span class="track-index">${String(index + 1).padStart(2, "0")}</span>
      <div class="track-main">
        <span class="track-title">${esc(track.title)}</span>
        <span class="track-byline">${esc(track.artist)}</span>
      </div>
      <span class="status-badge status-badge--${track.source === "recommendation" ? "missing" : "library"}">
        ${track.source === "recommendation" ? "Discovery" : "Original"}
      </span>
    </div>`).join("");
  const missingRows = missing.length
    ? `<div class="smart-missing"><strong>${missing.length} missing discoveries</strong>
       <p>${missing.slice(0, 6).map((track) => esc(`${track.artist} - ${track.title}`)).join(", ")}</p></div>`
    : "";
  $("#smart-shuffle-preview").innerHTML = rows + missingRows;
}

async function saveSmartShuffle(event) {
  event.preventDefault();
  if (!state.smartShufflePreview) {
    await previewSmartShuffle();
    if (!state.smartShufflePreview) return;
  }
  const button = $("#smart-save-button");
  setBusy(button, true, "Saving");
  setStatus($("#smart-shuffle-status"), "Writing the separate Smart Shuffle playlist.", "loading");
  try {
    const result = await api.smartShuffle(smartShufflePayload(false));
    closeSmartShuffle();
    setStatus(
      $("#playlist-state"),
      `${result.playlistName} saved. ${result.addedCount} discoveries, ${result.downloadQueued} downloads queued.`,
      "success"
    );
    showToast(`${result.playlistName} saved.`, "success");
    await loadPlaylists();
  } catch (error) {
    setStatus($("#smart-shuffle-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function undoFeedback(feedbackId) {
  try {
    await api.deleteFeedback(feedbackId);
    await loadTaste();
    showToast("Feedback removed.", "success");
  } catch (error) {
    showToast(error.message, "error");
  }
}

async function importListenBrainz(event) {
  event.preventDefault();
  const button = $("#listenbrainz-button");
  const username = $("#listenbrainz-username").value.trim();
  if (!username) {
    setStatus($("#import-status"), "Enter a ListenBrainz username first.", "error");
    return;
  }
  setBusy(button, true, "Importing");
  setStatus($("#import-status"), "Reading public listens and matching them locally.", "loading");
  try {
    const result = await api.importListenBrainz(
      username,
      Number($("#listenbrainz-limit").value) || 500
    );
    setStatus($("#import-status"), result.message, result.ok ? "success" : "error");
    if (result.ok) {
      await Promise.all([loadTaste(), loadHistory()]);
    }
  } catch (error) {
    setStatus($("#import-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function uploadHistory(event) {
  event.preventDefault();
  const button = $("#history-upload-button");
  const file = $("#history-file").files?.[0];
  if (!file) {
    setStatus($("#import-status"), "Choose a .zip, .json or .csv file first.", "error");
    return;
  }
  setBusy(button, true, "Uploading");
  setStatus($("#import-status"), "Matching the uploaded plays against the local model.", "loading");
  try {
    const result = await api.importHistoryFile(file);
    setStatus($("#import-status"), result.message, result.ok ? "success" : "error");
    if (result.ok) {
      $("#history-file").value = "";
      await Promise.all([loadTaste(), loadHistory()]);
    }
  } catch (error) {
    setStatus($("#import-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

function bindEvents() {
  $$("[data-view-link]").forEach((link) => {
    link.addEventListener("click", () => setView(link.dataset.viewLink));
  });
  $$("[data-radio-link]").forEach((link) => {
    link.addEventListener("click", () => {
      setView("discover");
      window.setTimeout(() => $("#search-input")?.focus(), 0);
    });
  });
  window.addEventListener("hashchange", () => setView(location.hash.slice(1) || "discover"));
  $$("[data-settings-tab]").forEach((button) => {
    button.addEventListener("click", () => setSettingsTab(button.dataset.settingsTab));
  });
  $("#refresh-taste-button").addEventListener("click", loadTaste);
  $("#listenbrainz-form").addEventListener("submit", importListenBrainz);
  $("#history-upload-form").addEventListener("submit", uploadHistory);
  $("#refresh-queue-actions").addEventListener("click", loadQueueActions);
  $("#smart-shuffle-button").addEventListener("click", openSmartShuffle);
  $("#smart-shuffle-close").addEventListener("click", closeSmartShuffle);
  $("#smart-preview-button").addEventListener("click", previewSmartShuffle);
  $("#smart-shuffle-form").addEventListener("submit", saveSmartShuffle);
  $("#smart-shuffle-modal").addEventListener("click", (event) => {
    if (event.target === $("#smart-shuffle-modal")) closeSmartShuffle();
  });
  $("#smart-shuffle-modal").addEventListener("keydown", trapSmartShuffleFocus);
  ["familiarity-mix", "smart-shuffle-mix", "smart-familiarity", "familiarity"]
    .forEach((id) => $(`#${id}`)?.addEventListener("input", updateFamiliarityLabels));
  $("#tracking-enabled").addEventListener("change", updateProviderBadges);
  $("#autoplay-enabled").addEventListener("change", updateProviderBadges);
  $("#reranker-preset").addEventListener("change", () => {
    const preset = $("#reranker-preset").value;
    const mix = preset === "discovery" ? 35 : preset === "comfort" ? 80 : 60;
    $("#familiarity-mix").value = mix;
    updateFamiliarityLabels();
  });
  $("#settings-form").addEventListener("input", (event) => {
    if (event.target.closest("#tracking-enabled")) updateProviderBadges();
    if (event.target.closest("#autoplay-enabled")) updateProviderBadges();
  });

  let searchWait;
  $("#search-input").addEventListener("input", (event) => {
    clearTimeout(searchWait);
    if (state.selectedSeed) {
      state.selectedSeed = null;
      $("#radio-button").disabled = true;
      $("#search-selection").hidden = true;
    }
    const value = event.target.value;
    searchWait = setTimeout(() => searchMusic(value), 180);
  });
  $("#search-input").addEventListener("keydown", (event) => {
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      if (!state.searchResults.length) return;
      event.preventDefault();
      const direction = event.key === "ArrowDown" ? 1 : -1;
      state.searchIndex = (state.searchIndex + direction + state.searchResults.length) % state.searchResults.length;
      updateSearchActive();
    } else if (event.key === "Enter") {
      if (state.searchResults.length) {
        event.preventDefault();
        selectSearchResult(state.searchIndex >= 0 ? state.searchIndex : 0);
      }
    } else if (event.key === "Escape") {
      clearSearch();
    }
  });
  $("#search-form").addEventListener("submit", (event) => {
    event.preventDefault();
    if (state.searchResults.length && !state.selectedSeed) {
      selectSearchResult(state.searchIndex >= 0 ? state.searchIndex : 0);
      startRadio();
      return;
    }
    startRadio();
  });
  $("#radio-button").addEventListener("click", () => startRadio());
  $("#discover-weekly-button").addEventListener("click", buildDiscoverWeekly);
  $("#daily-button").addEventListener("click", buildDailyMixes);
  $("#refresh-playlists-button").addEventListener("click", loadPlaylists);
  $("#load-playlist-button").addEventListener("click", loadPlaylist);
  $("#suggest-button").addEventListener("click", () => suggestForPlaylist(false));
  $("#select-missing-button").addEventListener("click", selectAllMissing);
  $("#add-download-button").addEventListener("click", addSelectedAndDownload);
  $("#dismiss-download-bar").addEventListener("click", () => {
    state.downloadBarHidden = true;
    updateDownloadBar();
  });
  $("#adventure").addEventListener("input", () => {
    updateAdventureLabel();
    scheduleSuggestionPreview();
  });
  $("#genre-filter").addEventListener("input", scheduleSuggestionPreview);
  $("#settings-form").addEventListener("submit", saveSettings);
  $("#automation-form").addEventListener("submit", saveAutomation);
  $$("[data-automation-run]").forEach((button) => {
    button.addEventListener("click", () => runAutomation(button.dataset.automationRun, button));
  });
  $("#test-music-button").addEventListener("click", testMusicConnection);
  $("#test-downloader-button").addEventListener("click", testDownloaderConnection);
  $("#melodybridge-import-button").addEventListener("click", importMelodyBridgeConnection);
  $("#melodybridge-sync-button").addEventListener("click", syncMelodyBridgeConnection);
  $("#melodybridge-save-downloads-button").addEventListener("click", saveMelodyBridgeDownloads);
  $("#downloader-public-url").addEventListener("input", updateMelodyBridgeLink);
  $("#sync-library-button").addEventListener("click", syncLibrary);
  $("#scan-button").addEventListener("click", scanLibrary);
  $("#check-update-button").addEventListener("click", checkUpdate);
  $("#apply-update-button").addEventListener("click", applyUpdate);
  $("#music-provider").addEventListener("change", () => {
    updateProviderBadges();
    updateSecretPlaceholders();
  });
  $("#downloader-provider").addEventListener("change", () => {
    updateProviderBadges();
    updateSecretPlaceholders();
    if ($("#downloader-provider").value === "melodybridge") {
      void loadMelodyBridge();
    }
  });
  $("#music-url").addEventListener("input", updateSecretPlaceholders);
  $("#downloader-url").addEventListener("input", updateSecretPlaceholders);
  $("#model-tier").addEventListener("change", () => {
    state.updateAvailable = false;
    $("#apply-update-button").disabled = true;
    setStatus($("#update-status"), "Tier changed. Check the channel before installing.", "neutral");
  });
  $("#update-channel").addEventListener("change", () => {
    state.updateAvailable = false;
    $("#apply-update-button").disabled = true;
    setStatus($("#update-status"), "Channel changed. Check for an update.", "neutral");
  });

  document.addEventListener("click", (event) => {
    const feedbackUndo = event.target.closest("[data-feedback-undo]");
    if (feedbackUndo) {
      void undoFeedback(Number(feedbackUndo.dataset.feedbackUndo));
      return;
    }
    const action = event.target.closest("[data-action]");
    if (!action) return;
    if (action.dataset.action === "radio") {
      const item = state.trackCache.get(Number(action.dataset.trackId));
      if (item) startRadio({ trackId: item.trackId });
    } else if (action.dataset.action === "less-like") {
      void lessLikeTrack(Number(action.dataset.trackId));
    } else if (action.dataset.action === "download") {
      const item = state.trackCache.get(Number(action.dataset.trackId));
      if (item) enqueueDownload(item);
    } else if (action.dataset.action === "push-mix") {
      pushMix(Number(action.dataset.mixIndex));
    } else if (action.dataset.action === "use-fallback") {
      if (state.searchFallback) {
        showSelection({ artist: state.searchFallback.artist }, `Artist ${state.searchFallback.artist}`);
        startRadio({ artist: state.searchFallback.artist });
      }
    }
  });
  document.addEventListener("change", (event) => {
    const checkbox = event.target.closest("input[data-suggestion-id]");
    if (!checkbox) return;
    const id = Number(checkbox.dataset.suggestionId);
    if (checkbox.checked) state.selectedSuggestions.add(id);
    else state.selectedSuggestions.delete(id);
    updateSuggestionButton();
  });

  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape" && !$("#smart-shuffle-modal").hidden) {
      closeSmartShuffle();
      return;
    }
    if (event.key !== "/" || event.metaKey || event.ctrlKey || event.altKey) return;
    const target = event.target;
    if (target instanceof HTMLInputElement
        || target instanceof HTMLTextAreaElement
        || target instanceof HTMLSelectElement
        || target.isContentEditable) return;
    event.preventDefault();
    $("#search-input").focus();
  });
}

async function init() {
  initTheme();
  bindEvents();
  setView(location.hash.slice(1) || "discover");
  await loadModel();
  await Promise.all([
    loadSettings(),
    loadDownloads(),
    loadAutomation(),
    loadTaste(),
    loadQueueActions(),
  ]);
  const hasServer = Boolean(state.settings && state.settings.musicServerProvider !== "none");
  setStatus($("#discover-weekly-state"),
    hasServer ? "Ready when you are. Build a week from recent listening." : "Connect a music server in Settings to build from listening history.",
    "neutral");
  setStatus($("#daily-state"),
    hasServer ? "Refresh mixes when you want a new set of taste clusters." : "Connect a music server in Settings to build daily mixes.",
    "neutral");
  setStatus($("#suggestions-state"), "Load a playlist, then find additions.", "neutral");
  updateAdventureLabel();
  if (state.view === "extender") {
    await loadPlaylists();
  }
}

init().catch((error) => {
  const message = error instanceof ApiError ? error.message : "The interface could not start.";
  showToast(message, "error");
});

window.addEventListener("unhandledrejection", (event) => {
  event.preventDefault();
  const reason = event.reason;
  showToast(reason?.message || "An unexpected request failed.", "error");
});

window.addEventListener("error", () => {
  showToast("A script error was caught. Check the local API log.", "error");
});
