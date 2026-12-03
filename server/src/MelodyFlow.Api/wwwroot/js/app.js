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
  selectedTrack: null,
  searchResults: [],
  history: [],
  playlists: [],
  playlist: null,
  suggestions: [],
  selectedSuggestions: new Set(),
  updateAvailable: false,
  updateTimer: null,
  toastTimer: null,
};

function setStatus(element, message, tone = "neutral") {
  if (!element) return;
  element.textContent = message;
  element.dataset.tone = tone;
}

function showToast(message) {
  const toast = $("#toast");
  if (!toast) return;
  toast.textContent = message;
  toast.classList.add("is-visible");
  clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(() => toast.classList.remove("is-visible"), 5200);
}

function formatNumber(value) {
  return typeof value === "number" ? value.toLocaleString() : String(value ?? "");
}

function shortSha(value) {
  return value ? `${value.slice(0, 10)}...` : "n/a";
}

function detailTags(tags) {
  return tags
    ? tags.split(",").map((tag) => tag.trim()).filter(Boolean).slice(0, 3).join(", ")
    : "";
}

function trackRow(item, index, options = {}) {
  const badge = item.inLibrary
    ? '<span class="badge badge--library">In library</span>'
    : '<span class="badge badge--new">New</span>';
  const score = Number.isFinite(item.score)
    ? `<span class="track-score">${item.score.toFixed(3)}</span>`
    : "";
  const checkbox = options.selectable
    ? `<input type="checkbox" data-suggestion-id="${item.trackId}" aria-label="Select ${esc(item.title)}">`
    : `<span class="track-index">${String(index + 1).padStart(2, "0")}</span>`;
  return `
    <div class="track-row${options.selectable ? " suggestion-row" : ""}" data-track-row="${item.trackId}">
      ${checkbox}
      <div class="track-main">
        <span class="track-title">${esc(item.title)}</span>
        <span class="track-byline">${esc(item.artistName)}${item.releaseYear ? `, ${item.releaseYear}` : ""}${detailTags(item.tags) ? `, ${esc(detailTags(item.tags))}` : ""}</span>
      </div>
      <div class="track-side">${badge}${score}</div>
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

async function loadModel() {
  try {
    state.model = await api.model();
    const model = state.model;
    $("#sidebar-model").textContent = `${model.tier} / ${formatNumber(model.tracks)} tracks`;
    const facts = $("#model-facts");
    if (facts) {
      facts.innerHTML = `
        <dt>Version</dt><dd>${esc(model.version)}</dd>
        <dt>Tier</dt><dd>${esc(model.tier)}</dd>
        <dt>Tracks</dt><dd>${formatNumber(model.tracks)}</dd>
        <dt>Artists</dt><dd>${formatNumber(model.artists)}</dd>
        <dt>Dimensions</dt><dd>${formatNumber(model.dims)}</dd>
        <dt>Bundle</dt><dd>${esc(shortSha(model.sha256))}</dd>`;
    }
    $("#connection-status").innerHTML =
      '<span class="status-dot" aria-hidden="true"></span><span>Local engine</span>';
  } catch (error) {
    $("#sidebar-model").textContent = "Model unavailable";
    $("#connection-status").innerHTML =
      '<span class="status-dot" aria-hidden="true"></span><span>Model unavailable</span>';
    showToast(error.message);
  }
}

async function loadSettings() {
  try {
    state.settings = await api.settings();
    fillSettingsForm(state.settings);
  } catch (error) {
    showToast(error.message);
  }
}

function fillSettingsForm(settings) {
  $("#music-provider").value = settings.musicServerProvider || "none";
  $("#music-url").value = settings.musicServerUrl || "";
  $("#music-username").value = settings.musicServerUsername || "";
  $("#music-password").value = settings.musicServerPassword || "";
  $("#music-api-key").value = settings.musicServerApiKey || "";
  $("#music-user-id").value = settings.musicServerUserId || "";
  $("#downloader-provider").value = settings.downloaderProvider || "none";
  $("#downloader-url").value = settings.downloaderUrl || "";
  $("#downloader-api-key").value = settings.downloaderApiKey || "";
  $("#download-format").value = settings.downloadFormat || "opus";
  $("#download-target").value = settings.downloadTarget || "discovery";
  $("#model-tier").value = settings.modelTier || "lite";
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
    downloadFormat: $("#download-format").value,
    downloadTarget: $("#download-target").value,
    modelTier: $("#model-tier").value,
  };
}

function setView(view) {
  if (!["discover", "extender", "settings"].includes(view)) return;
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
    discover: "A better next track.",
    extender: "Make the room longer.",
    settings: "Set the room.",
  };
  $("#view-title").textContent = titles[view];
  if (view === "extender" && state.playlists.length === 0
      && state.settings?.musicServerProvider !== "none") {
    loadPlaylists();
  }
}

async function searchMusic(query) {
  const results = $("#search-results");
  if (!query.trim()) {
    state.searchResults = [];
    results.innerHTML = "";
    return;
  }
  try {
    state.searchResults = await api.search(query.trim());
    results.innerHTML = state.searchResults
      .map((track, index) => `
        <li role="option" aria-selected="false">
          <button type="button" class="search-result" data-result-index="${index}">
            <span>
              <strong>${esc(track.title)}</strong>
              <small>${esc(track.artistName)}${track.releaseYear ? `, ${track.releaseYear}` : ""}</small>
            </span>
            <span class="badge badge--quiet">${esc(detailTags(track.tags) || "track")}</span>
          </button>
        </li>`)
      .join("");
    $$(".search-result", results).forEach((button) => {
      button.addEventListener("click", () => selectTrack(Number(button.dataset.resultIndex)));
    });
  } catch (error) {
    results.innerHTML = "";
    setStatus($("#search-hint"), error.message, "error");
  }
}

function selectTrack(index) {
  const track = state.searchResults[index];
  if (!track) return;
  state.selectedTrack = track;
  $("#radio-button").disabled = false;
  $("#search-input").value = track.title;
  $("#search-results").innerHTML = "";
  const selection = $("#search-selection");
  selection.hidden = false;
  selection.innerHTML = `
    <span><strong>${esc(track.title)}</strong> by ${esc(track.artistName)}</span>
    <button class="button button--quiet" type="button" id="clear-selection">Clear</button>`;
  $("#clear-selection").addEventListener("click", () => {
    state.selectedTrack = null;
    $("#radio-button").disabled = true;
    $("#search-input").value = "";
    selection.hidden = true;
  });
}

async function startRadio() {
  if (!state.selectedTrack) return;
  const button = $("#radio-button");
  setBusy(button, true, "Tuning");
  setStatus($("#radio-state"), "Reading nearby tracks from the local index.", "loading");
  try {
    const result = await api.radio(state.selectedTrack.trackId, 12);
    renderTracks($("#radio-results"), result.items);
    setStatus($("#radio-state"), `${result.count} tracks from the ${result.model.tier} model.`, "success");
  } catch (error) {
    setStatus($("#radio-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function loadHistoryForView() {
  const response = await api.recentHistory(50);
  if (response.message) {
    return { items: [], message: response.message };
  }
  return { items: response.items || [], message: null };
}

async function buildDiscoverWeekly() {
  const button = $("#discover-weekly-button");
  setBusy(button, true, "Reading");
  setStatus($("#discover-weekly-state"), "Reading recent listening history.", "loading");
  $("#discover-weekly-results").innerHTML = "";
  try {
    const history = await loadHistoryForView();
    if (history.items.length === 0) {
      setStatus($("#discover-weekly-state"), history.message || "No listening history is available yet. Sync a music server in Settings.", "error");
      return;
    }
    const result = await api.discoverWeekly(history.items);
    renderTracks($("#discover-weekly-results"), result.items);
    setStatus($("#discover-weekly-state"), `${result.count} tracks outside your current library.`, "success");
  } catch (error) {
    setStatus($("#discover-weekly-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function buildDailyMixes() {
  const button = $("#daily-button");
  setBusy(button, true, "Reading");
  setStatus($("#daily-state"), "Sorting recent listening into taste clusters.", "loading");
  $("#daily-results").innerHTML = "";
  try {
    const history = await loadHistoryForView();
    if (history.items.length === 0) {
      setStatus($("#daily-state"), history.message || "No listening history is available yet. Sync a music server in Settings.", "error");
      return;
    }
    const result = await api.dailyMixes(history.items);
    $("#daily-results").innerHTML = (result.mixes || []).map((mix) => `
      <article class="mix-card">
        <h3>${esc(mix.name)}</h3>
        <p class="mix-meta">${mix.count} tracks, ${mix.items.filter((item) => item.reason === "known").length} known</p>
        <div class="track-list">${mix.items.map((item, index) => trackRow(item, index)).join("")}</div>
      </article>`).join("");
    setStatus($("#daily-state"), `${result.mixes.length} mixes built from your recent listening.`, "success");
  } catch (error) {
    setStatus($("#daily-state"), error.message, "error");
  } finally {
    setBusy(button, false);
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
    setStatus($("#playlist-state"), "Add a music server in Settings, then load its playlists.", "neutral");
    return;
  }
  setBusy(button, true, "Loading");
  setStatus($("#playlist-state"), "Reading playlists from the configured music server.", "loading");
  try {
    state.playlists = await api.playlists();
    select.innerHTML = state.playlists.length
      ? state.playlists.map((playlist) =>
        `<option value="${esc(playlist.id)}">${esc(playlist.name)} (${playlist.trackCount})</option>`).join("")
      : '<option value="">No playlists found</option>';
    select.disabled = state.playlists.length === 0;
    $("#load-playlist-button").disabled = state.playlists.length === 0;
    setStatus($("#playlist-state"), state.playlists.length
      ? `${state.playlists.length} playlists available.`
      : "No playlists were returned by the music server.", state.playlists.length ? "success" : "neutral");
  } catch (error) {
    state.playlists = [];
    select.innerHTML = '<option value="">No music server configured</option>';
    select.disabled = true;
    $("#load-playlist-button").disabled = true;
    setStatus($("#playlist-state"), `${error.message} Add a server in Settings, then sync the library.`, "error");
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
  try {
    state.playlist = await api.playlist(id);
    const rows = state.playlist.tracks.map((track) => `
      <div class="playlist-row">
        <span class="track-index">${esc(track.serverId.slice(0, 2))}</span>
        <span class="track-main">
          <span class="track-title">${esc(track.title)}</span>
          <span class="track-byline">${esc(track.artist)}${track.album ? `, ${esc(track.album)}` : ""}</span>
        </span>
        <span class="track-side">
          ${track.trackId !== null
            ? '<span class="badge badge--library">In model</span>'
            : '<span class="badge badge--quiet">Not matched</span>'}
        </span>
      </div>`).join("");
    $("#playlist-tracks").innerHTML = rows || '<p class="result-state">This playlist is empty.</p>';
    const mapped = state.playlist.tracks.filter((track) => track.trackId !== null);
    $("#suggest-button").disabled = mapped.length === 0;
    setStatus($("#playlist-state"), mapped.length
      ? `${state.playlist.tracks.length} tracks, ${mapped.length} matched to the model.`
      : "No playlist tracks match the model. Sync the library first.", mapped.length ? "success" : "error");
  } catch (error) {
    setStatus($("#playlist-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

async function suggestForPlaylist() {
  if (!state.playlist) return;
  const mapped = state.playlist.tracks.filter((track) => track.trackId !== null).map((track) => track.trackId);
  if (mapped.length === 0) {
    setStatus($("#suggestions-state"), "No matched playlist tracks to use as seeds.", "error");
    return;
  }
  const button = $("#suggest-button");
  setBusy(button, true, "Thinking");
  setStatus($("#suggestions-state"), "Clustering the playlist and looking for additions.", "loading");
  $("#suggestion-list").innerHTML = "";
  try {
    const adventure = Number($("#adventure").value);
    const result = await api.playlistExtend(mapped, 12, 3, adventure);
    state.suggestions = result.items || [];
    state.selectedSuggestions = new Set(state.suggestions.map((item) => item.trackId));
    renderSuggestions();
    setStatus($("#suggestions-state"), `${state.suggestions.length} suggested tracks, ${state.suggestions.filter((item) => !item.inLibrary).length} new to your library.`, "success");
  } catch (error) {
    setStatus($("#suggestions-state"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

function renderSuggestions() {
  const list = $("#suggestion-list");
  list.innerHTML = state.suggestions
    .map((item, index) => trackRow(item, index, { selectable: true }))
    .join("");
  $$("input[data-suggestion-id]", list).forEach((checkbox) => {
    checkbox.checked = state.selectedSuggestions.has(Number(checkbox.dataset.suggestionId));
    checkbox.addEventListener("change", () => {
      const id = Number(checkbox.dataset.suggestionId);
      if (checkbox.checked) state.selectedSuggestions.add(id);
      else state.selectedSuggestions.delete(id);
      syncSuggestionButton();
    });
  });
  syncSuggestionButton();
}

function syncSuggestionButton() {
  const button = $("#add-download-button");
  if (button) button.disabled = state.selectedSuggestions.size === 0;
}

async function addSelectedAndDownload() {
  if (!state.playlist || state.selectedSuggestions.size === 0) return;
  const button = $("#add-download-button");
  setBusy(button, true, "Adding");
  setStatus($("#download-status"), "Adding tracks to the playlist and queueing downloads.", "loading");
  try {
    const result = await api.extendPlaylist(state.playlist.id, {
      trackIds: [...state.selectedSuggestions],
      format: state.settings?.downloadFormat || "opus",
      target: "library",
    });
    const jobs = result.downloadJobIds || [];
    setStatus($("#download-status"), `${result.addedToPlaylist} added to the playlist. ${result.downloadsQueued} downloads queued.`, "success");
    if (jobs.length) {
      await pollDownloads(jobs);
    }
  } catch (error) {
    setStatus($("#download-status"), error.message, "error");
  } finally {
    setBusy(button, false);
    syncSuggestionButton();
  }
}

async function pollDownloads(jobIds) {
  const status = $("#download-status");
  const seen = new Map(jobIds.map((id) => [id, "queued"]));
  for (let attempt = 0; attempt < 12; attempt += 1) {
    await new Promise((resolve) => setTimeout(resolve, 900));
    for (const id of jobIds) {
      try {
        const job = await api.download(id);
        seen.set(id, job.status);
      } catch {
        seen.set(id, "unknown");
      }
    }
    const completed = [...seen.values()].filter((value) => value === "completed").length;
    const failed = [...seen.values()].filter((value) => value === "failed").length;
    status.innerHTML = `<strong>Download queue</strong><ul>${[...seen.entries()].map(([id, value]) =>
      `<li>${esc(id.slice(0, 8))}: ${esc(value)}</li>`).join("")}</ul>`;
    if (completed + failed === jobIds.length) {
      return;
    }
  }
}

async function saveSettings(event) {
  event.preventDefault();
  const button = event.submitter;
  if (button) setBusy(button, true, "Saving");
  setStatus($("#save-status"), "Saving settings to local app_config.sqlite.", "loading");
  try {
    state.settings = await api.saveSettings(collectSettings());
    setStatus($("#save-status"), "Saved. Refreshing the active connections.", "success");
    await loadPlaylists();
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
  setStatus($("#music-status"), "Reading the library and matching tracks to the brain.", "loading");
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
  setBusy(button, true, "Checking");
  setStatus($("#update-status"), "Comparing the local model with the manifest.", "loading");
  try {
    const result = await api.updateCheck(tier);
    state.updateAvailable = result.updateAvailable;
    $("#apply-update-button").disabled = !result.updateAvailable;
    setStatus($("#update-status"), result.updateAvailable
      ? `Version ${result.remote?.version} is available for ${result.tier}.`
      : "This model is already current.", result.updateAvailable ? "success" : "neutral");
  } catch (error) {
    setStatus($("#update-status"), error.message, "error");
  } finally {
    setBusy(button, false);
  }
}

function setProgress(stage, percent, running) {
  const track = $("#update-progress");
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
  setBusy(button, true, "Installing");
  if (checkButton) checkButton.disabled = true;
  setStatus($("#update-status"), "Downloading and verifying the bundle.", "loading");
  setProgress("starting", 2, true);
  state.updateTimer = setInterval(async () => {
    try {
      const progress = await api.updateProgress();
      setProgress(progress.stage, progress.percent, progress.running);
    } catch {
      // The final apply response is authoritative; polling is best-effort.
    }
  }, 500);
  try {
    const result = await api.updateApply($("#model-tier").value);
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

function bindEvents() {
  $$("[data-view-link]").forEach((link) => {
    link.addEventListener("click", () => setView(link.dataset.viewLink));
  });
  window.addEventListener("hashchange", () => setView(location.hash.slice(1) || "discover"));

  let searchTimer;
  $("#search-input").addEventListener("input", (event) => {
    clearTimeout(searchTimer);
    const value = event.target.value;
    searchTimer = setTimeout(() => searchMusic(value), 180);
  });
  $("#search-form").addEventListener("submit", (event) => {
    event.preventDefault();
    if (!state.selectedTrack && state.searchResults.length > 0) {
      selectTrack(0);
      startRadio();
      return;
    }
    startRadio();
  });
  $("#radio-button").addEventListener("click", startRadio);
  $("#discover-weekly-button").addEventListener("click", buildDiscoverWeekly);
  $("#daily-button").addEventListener("click", buildDailyMixes);
  $("#refresh-playlists-button").addEventListener("click", loadPlaylists);
  $("#load-playlist-button").addEventListener("click", loadPlaylist);
  $("#suggest-button").addEventListener("click", suggestForPlaylist);
  $("#select-all-suggestions").addEventListener("change", (event) => {
    const checked = event.target.checked;
    state.selectedSuggestions = checked
      ? new Set(state.suggestions.map((item) => item.trackId))
      : new Set();
    renderSuggestions();
  });
  $("#add-download-button").addEventListener("click", addSelectedAndDownload);
  $("#settings-form").addEventListener("submit", saveSettings);
  $("#test-music-button").addEventListener("click", testMusicConnection);
  $("#test-downloader-button").addEventListener("click", testDownloaderConnection);
  $("#sync-library-button").addEventListener("click", syncLibrary);
  $("#scan-button").addEventListener("click", scanLibrary);
  $("#check-update-button").addEventListener("click", checkUpdate);
  $("#apply-update-button").addEventListener("click", applyUpdate);
  $("#model-tier").addEventListener("change", () => {
    state.updateAvailable = false;
    $("#apply-update-button").disabled = true;
    setStatus($("#update-status"), "Tier changed. Check for an update before installing.", "neutral");
  });
}

async function init() {
  bindEvents();
  setView(location.hash.slice(1) || "discover");
  await Promise.all([loadModel(), loadSettings()]);
  const hasServer = Boolean(state.settings && state.settings.musicServerProvider !== "none");
  setStatus($("#discover-weekly-state"),
    hasServer ? "Ready when you are. Build a week from recent listening." : "Connect a music server in Settings to build from listening history.",
    "neutral");
  setStatus($("#daily-state"),
    hasServer ? "Refresh mixes when you want a new set of taste clusters." : "Connect a music server in Settings to build daily mixes.",
    "neutral");
  setStatus($("#suggestions-state"), "Load a playlist, then find additions.", "neutral");
  await loadPlaylists();
  if (location.hash === "#extender") {
    setView("extender");
  }
}

init().catch((error) => {
  const message = error instanceof ApiError ? error.message : "The interface could not start.";
  showToast(message);
});

window.addEventListener("unhandledrejection", (event) => {
  event.preventDefault();
  const reason = event.reason;
  showToast(reason?.message || "An unexpected request failed.");
});

window.addEventListener("error", (event) => {
  if (event.message) showToast("A script error was caught. Check the local API log.");
});
