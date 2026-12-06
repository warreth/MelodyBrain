import { api } from './api.js';

const ONBOARDING_DISMISSED_KEY = 'melodybrain-onboarding-dismissed';

const state = {
  view: 'overview',
  exploreTab: 'radio',
  settingsCat: 'model',
  obStep: 1,
  obTier: 'lite',
  status: null,
  settings: null,
  automation: null,
  taste: null,
  playlists: [],
  activePlaylist: null,
  plAction: 'extend',
  seedTrack: null,
  lastRadioResults: null,
  activeMixIndex: 0,
  lastMixKind: null,
  importPollTimer: null,
  updaterPollTimer: null,
};

const $ = (sel) => document.querySelector(sel);
const $$ = (sel) => Array.from(document.querySelectorAll(sel));

function el(tag, attrs = {}, children = []) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'className') node.className = String(v);
    else if (k === 'text') node.textContent = String(v);
    else if (k === 'dataset') {
      for (const [dk, dv] of Object.entries(v)) {
        if (dv !== undefined && dv !== null) node.dataset[dk] = String(dv);
      }
    } else if (k.startsWith('on') && typeof v === 'function') {
      node.addEventListener(k.slice(2).toLowerCase(), v);
    } else if (k === 'disabled' || k === 'checked' || k === 'hidden' || k === 'readOnly') {
      node[k] = Boolean(v);
    } else {
      node.setAttribute(k, String(v));
    }
  }
  const list = Array.isArray(children) ? children : [children];
  for (const child of list) {
    if (child === null || child === undefined || child === false) continue;
    node.appendChild(typeof child === 'string' || typeof child === 'number' ? document.createTextNode(String(child)) : child);
  }
  return node;
}

export function scoreLabel(item) {
  if (Number.isFinite(item?.matchPercent)) {
    return `${Math.max(5, Math.min(97, Math.round(item.matchPercent)))}%`;
  }
  const raw = Number(item?.score ?? 0);
  const normalized = raw <= 1 ? raw * 100 : raw;
  const pct = Math.max(5, Math.min(97, Math.min(99, Math.round(normalized))));
  return `${pct}%`;
}

function showToast(message, options = {}) {
  const region = $('#toast-region');
  if (!region) return;

  const toast = el('div', {
    className: `toast${options.isError ? ' is-error' : ''}`,
    role: 'status',
  }, [
    el('span', { text: message }),
  ]);

  if (options.actionLabel && typeof options.onAction === 'function') {
    const actionBtn = el('button', {
      type: 'button',
      className: 'btn btn-ghost btn-sm',
      text: options.actionLabel,
      onClick: async () => {
        toast.remove();
        try {
          await options.onAction();
        } catch (err) {
          showToast(err.message || 'Undo failed', { isError: true });
        }
      },
    });
    toast.appendChild(actionBtn);
  }

  while (region.children.length >= 2) {
    region.firstElementChild?.remove();
  }
  region.appendChild(toast);
  setTimeout(() => {
    toast.remove();
  }, options.durationMs || (options.actionLabel ? 5200 : 2500));
}

function formatNumber(n) {
  return Number(n || 0).toLocaleString();
}

function formatDate(iso) {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  return d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
}

function formatBytes(bytes) {
  const b = Number(bytes || 0);
  if (!b) return '0 MB';
  if (b >= 1e9) return `${(b / 1e9).toFixed(2)} GB`;
  return `${Math.round(b / 1e6)} MB`;
}

function toggleTheme() {
  const cur = document.documentElement.dataset.theme === 'light' ? 'light' : 'dark';
  const next = cur === 'light' ? 'dark' : 'light';
  document.documentElement.dataset.theme = next;
  document.documentElement.dataset.themeIcon = next === 'light' ? 'sun' : 'moon';
  try {
    localStorage.setItem('melody-theme', next);
  } catch {
    // Ignore storage block
  }
}

async function copyText(text) {
  if (navigator.clipboard?.writeText) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Fallback below
    }
  }
  const ta = el('textarea', { className: 'sr-only' });
  ta.value = text;
  document.body.appendChild(ta);
  ta.select();
  let ok = false;
  try {
    ok = document.execCommand('copy');
  } catch {
    ok = false;
  }
  ta.remove();
  return ok;
}

// NAVIGATION
function setView(viewName, subTarget = null) {
  const valid = ['overview', 'explore', 'playlists', 'settings'];
  const next = valid.includes(viewName) ? viewName : 'overview';
  state.view = next;

  $$('.nav-btn').forEach((btn) => {
    const active = btn.dataset.nav === next;
    btn.classList.toggle('is-active', active);
    if (active) btn.setAttribute('aria-current', 'page');
    else btn.removeAttribute('aria-current');
  });

  $$('.view-panel').forEach((panel) => {
    const active = panel.id === `view-${next}`;
    panel.hidden = !active;
    panel.classList.toggle('is-active', active);
  });

  if (next === 'explore' && subTarget) {
    setExploreTab(subTarget);
  }
  if (next === 'settings' && subTarget) {
    setSettingsCategory(subTarget);
  }

  if (next === 'overview') refreshOverview();
  if (next === 'explore' && state.exploreTab === 'taste') refreshTaste();
  if (next === 'playlists') refreshPlaylistsView();
  if (next === 'settings') refreshSettingsView();
}

function setExploreTab(tab) {
  state.exploreTab = tab === 'taste' ? 'taste' : 'radio';
  $$('[data-explore-tab]').forEach((btn) => {
    const active = btn.dataset.exploreTab === state.exploreTab;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-selected', String(active));
  });
  $('#explore-panel-radio').hidden = state.exploreTab !== 'radio';
  $('#explore-panel-taste').hidden = state.exploreTab !== 'taste';

  if (state.exploreTab === 'taste') {
    refreshTaste();
    checkImportStatusLoop();
  }
}

function setSettingsCategory(cat) {
  const valid = ['model', 'personalization', 'downloader', 'plugins', 'system'];
  state.settingsCat = valid.includes(cat) ? cat : 'model';
  $$('.rail-btn').forEach((btn) => {
    btn.classList.toggle('is-active', btn.dataset.settingsCat === state.settingsCat);
  });
  $$('.settings-panel').forEach((panel) => {
    const active = panel.id === `settings-sec-${state.settingsCat}`;
    panel.hidden = !active;
    panel.classList.toggle('is-active', active);
  });
}

// STATUS & OVERVIEW
async function refreshOverview() {
  try {
    const [statusRes, settingsRes, automationRes, tasteRes] = await Promise.allSettled([
      api.status(),
      api.settings(),
      api.automation(),
      api.taste(),
    ]);

    if (statusRes.status === 'fulfilled') {
      state.status = statusRes.value;
    }
    if (settingsRes.status === 'fulfilled') {
      state.settings = settingsRes.value;
    }
    if (automationRes.status === 'fulfilled') {
      state.automation = automationRes.value;
    }
    if (tasteRes.status === 'fulfilled') {
      state.taste = tasteRes.value;
    }

    renderStatusCards();
    renderOverviewSwitches();
    renderOverviewSnapshot();

    if (statusRes.status === 'rejected') {
      showToast(statusRes.reason?.message || 'Failed to load hub status', { isError: true });
      return;
    }

    if (state.status && !state.status.modelReady) {
      let dismissed = false;
      try {
        dismissed = localStorage.getItem(ONBOARDING_DISMISSED_KEY) === 'true';
      } catch {
        dismissed = false;
      }
      if (!dismissed) {
        openOnboarding(1);
      }
    }
  } catch (err) {
    showToast(err.message || 'Failed to load hub status', { isError: true });
  }
}

function renderStatusCards() {
  const st = state.status;
  if (!st) return;

  const navPill = $('#nav-status-pill');
  const modelBadge = $('#ov-model-badge');
  const modelTitle = $('#ov-model-title');
  const modelMeta = $('#ov-model-meta');

  if (st.modelReady && st.model) {
    const tierLabel = st.activeTier === 'deep' ? 'Deep 5M' : 'Lite 1M';
    navPill.textContent = tierLabel;
    navPill.className = 'status-pill is-ok';
    modelBadge.textContent = 'Ready';
    modelBadge.className = 'status-pill is-ok';
    modelTitle.textContent = tierLabel;
    modelMeta.textContent = `${formatNumber(st.model.tracks)} tracks, ${st.model.dims} dims`;
  } else {
    navPill.textContent = 'Setup needed';
    navPill.className = 'status-pill is-warn';
    modelBadge.textContent = 'Not installed';
    modelBadge.className = 'status-pill is-warn';
    modelTitle.textContent = 'No model';
    modelMeta.textContent = 'Open Setup guide to download the Lite 1M bundle.';
  }

  const servers = st.servers || [];
  const plugBadge = $('#ov-plugins-badge');
  const plugTitle = $('#ov-plugins-title');
  const plugMeta = $('#ov-plugins-meta');
  plugBadge.textContent = `${servers.length} connected`;
  plugBadge.className = servers.length > 0 ? 'status-pill is-ok' : 'status-pill is-neutral';
  if (servers.length > 0) {
    plugTitle.textContent = servers.map((s) => s.serverName).join(', ');
    const totalSynced = servers.reduce((sum, s) => sum + (s.syncedTrackCount || 0), 0);
    plugMeta.textContent = `${formatNumber(totalSynced)} synced tracks pushed by plugins`;
  } else {
    plugTitle.textContent = 'No servers yet';
    plugMeta.textContent = 'Copy your local Hub URL in Settings to connect Jellyfin or Navidrome.';
  }

  const mb = st.melodyBridge || {};
  const mbBadge = $('#ov-mb-badge');
  const mbTitle = $('#ov-mb-title');
  const mbMeta = $('#ov-mb-meta');
  if (!mb.configured) {
    mbBadge.textContent = 'Disabled';
    mbBadge.className = 'status-pill is-neutral';
    mbTitle.textContent = 'Not configured';
    mbMeta.textContent = 'Optional. Configure in Settings to download missing tracks.';
  } else if (mb.reachable) {
    mbBadge.textContent = 'Online';
    mbBadge.className = 'status-pill is-ok';
    mbTitle.textContent = mb.version ? `v${mb.version}` : 'Connected';
    mbMeta.textContent = mb.url || 'Reachable on local network';
  } else {
    mbBadge.textContent = 'Unreachable';
    mbBadge.className = 'status-pill is-warn';
    mbTitle.textContent = 'Offline';
    mbMeta.textContent = mb.message || 'Check MelodyBridge URL in Settings.';
  }
}

function renderOverviewSwitches() {
  if (state.settings) {
    $('#ov-toggle-personalization').checked = Boolean(state.settings.personalizationEnabled);
    $('#ov-toggle-auto-prefetch').checked = Boolean(state.settings.autoPrefetchMissing);
  }
  if (state.automation) {
    const cfg = state.automation.config || state.automation;
    $('#ov-toggle-scheduled-mixes').checked = Boolean(
      cfg.discoverWeeklyEnabled || cfg.dailyMixesEnabled,
    );
  }
}

function renderOverviewSnapshot() {
  const taste = state.taste;
  if (!taste) return;
  $('#ov-plays-count').textContent = formatNumber(taste.totalEvents);
  $('#ov-library-count').textContent = formatNumber(taste.libraryTracks);
  $('#ov-feedback-count').textContent = formatNumber((taste.lessLike || []).length);

  const list = $('#ov-recent-list');
  list.replaceChildren();
  const recent = (taste.recent || []).slice(0, 4);
  if (!recent.length) {
    list.appendChild(el('p', { className: 'muted small-text', text: 'No playback events recorded yet. Connect a plugin or import history.' }));
    return;
  }
  for (const ev of recent) {
    list.appendChild(el('div', { className: 'compact-row' }, [
      el('div', {}, [
        el('strong', { text: ev.title }),
        el('span', { className: 'muted small-text', text: ` by ${ev.artist}` }),
      ]),
      el('span', { className: 'status-pill is-neutral', text: ev.eventType }),
    ]));
  }
}

// AUTOCOMPLETE SEARCH COMBOBOX
function wireSearchBox(inputEl, listEl, onPick) {
  let timer = null;
  let items = [];
  let activeIndex = -1;

  function close() {
    listEl.hidden = true;
    listEl.replaceChildren();
    items = [];
    activeIndex = -1;
  }

  function highlight(idx) {
    activeIndex = idx;
    Array.from(listEl.children).forEach((child, i) => {
      child.classList.toggle('is-highlighted', i === activeIndex);
    });
  }

  async function runQuery(q) {
    if (!q || q.trim().length < 2) {
      close();
      return;
    }
    try {
      const results = await api.search(q.trim(), 8);
      items = Array.isArray(results) ? results : [];
      listEl.replaceChildren();
      activeIndex = -1;
      if (!items.length) {
        listEl.appendChild(el('div', { className: 'autocomplete-item muted', text: 'No catalog matches found' }));
        listEl.hidden = false;
        return;
      }
      items.forEach((track, idx) => {
        const btn = el('button', {
          type: 'button',
          role: 'option',
          className: 'autocomplete-item',
          onClick: () => {
            close();
            onPick(track);
          },
        }, [
          el('div', {}, [
            el('strong', { text: track.title }),
            el('div', { className: 'muted small-text', text: track.artistName }),
          ]),
          track.releaseYear
            ? el('span', { className: 'status-pill is-neutral', text: String(track.releaseYear) })
            : null,
        ]);
        btn.addEventListener('mouseenter', () => highlight(idx));
        listEl.appendChild(btn);
      });
      listEl.hidden = false;
    } catch {
      close();
    }
  }

  inputEl.addEventListener('input', () => {
    clearTimeout(timer);
    timer = setTimeout(() => runQuery(inputEl.value), 160);
  });

  inputEl.addEventListener('keydown', (e) => {
    if (listEl.hidden || !items.length) {
      if (e.key === 'Enter' && inputEl.value.trim()) {
        e.preventDefault();
        onPick({ freeQuery: inputEl.value.trim() });
      }
      return;
    }
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      highlight(Math.min(items.length - 1, activeIndex + 1));
    } else if (e.key === 'ArrowUp') {
      e.preventDefault();
      highlight(Math.max(0, activeIndex - 1));
    } else if (e.key === 'Enter') {
      e.preventDefault();
      const chosen = activeIndex >= 0 ? items[activeIndex] : items[0];
      if (chosen) {
        close();
        onPick(chosen);
      }
    } else if (e.key === 'Escape') {
      close();
    }
  });

  document.addEventListener('click', (e) => {
    if (!listEl.contains(e.target) && e.target !== inputEl) {
      close();
    }
  });
}

// EXPLORE: SONG RADIO & MIXES
function setSeedTrack(track) {
  state.seedTrack = track;
  const pill = $('#radio-seed-pill');
  if (!track) {
    pill.textContent = 'No seed selected';
    pill.classList.add('is-empty');
    return;
  }
  const label = track.freeQuery
    ? `Seed: ${track.freeQuery}`
    : `${track.artistName} - ${track.title}`;
  pill.textContent = label;
  pill.classList.remove('is-empty');
  if (!track.freeQuery) {
    $('#radio-search').value = `${track.artistName} - ${track.title}`;
  }
}

async function runSimilarRadio() {
  const queryText = $('#radio-search').value.trim();
  const seed = state.seedTrack;
  if (!seed && !queryText) {
    showToast('Search for a track or artist first', { isError: true });
    return;
  }

  const includeMissing = $('#radio-include-missing').checked;
  const familiarityMix = Number($('#radio-familiarity').value || 35);
  const genreFilter = $('#radio-genre').value.trim() || null;

  const payload = {
    seedTrackId: seed?.trackId || undefined,
    seed: (!seed?.trackId && (seed?.freeQuery || queryText))
      ? { query: seed?.freeQuery || queryText }
      : undefined,
    includeMissing,
    libraryOnly: !includeMissing,
    familiarityMix,
    genreFilter,
    limit: 25,
    usePersonalization: state.settings?.personalizationEnabled ?? true,
  };

  try {
    state.lastMixKind = null;
    const res = await api.recommendSimilar(payload);
    state.lastRadioResults = res;
    const title = seed?.title
      ? `Similar to ${seed.artistName} - ${seed.title}`
      : 'Similar tracks';
    renderRadioResults(title, res);
  } catch (err) {
    showToast(err.message || 'Could not generate similar tracks', { isError: true });
  }
}

async function runMix(type) {
  const familiarityMix = Number($('#radio-familiarity').value || 35);
  const genreFilter = $('#radio-genre').value.trim() || null;

  try {
    state.lastMixKind = type;
    state.activeMixIndex = 0;
    const res = await api.recommendMix({
      type,
      familiarityMix,
      genreFilter,
      limit: 25,
      mixCount: 3,
      tracksPerMix: 15,
    });
    state.lastRadioResults = res;
    const heading = type === 'discover_weekly' ? 'Discover Weekly' : 'Daily Mixes';
    renderRadioResults(heading, res);
  } catch (err) {
    showToast(err.message || 'Could not generate mix', { isError: true });
  }
}

function renderRadioResults(heading, res) {
  $('#radio-results-heading').textContent = heading;
  const mixes = Array.isArray(res?.mixes) ? res.mixes : [];
  const tabsEl = $('#radio-mix-tabs');
  tabsEl.replaceChildren();

  let items = res?.items || [];
  if (mixes.length > 0) {
    tabsEl.hidden = false;
    const safeIdx = Math.min(state.activeMixIndex, mixes.length - 1);
    items = mixes[safeIdx]?.items || items;
    mixes.forEach((mix, idx) => {
      tabsEl.appendChild(el('button', {
        type: 'button',
        className: `pill-tab${idx === safeIdx ? ' is-active' : ''}`,
        text: mix.name || `Mix ${idx + 1}`,
        onClick: () => {
          state.activeMixIndex = idx;
          renderRadioResults(heading, res);
        },
      }));
    });
  } else {
    tabsEl.hidden = true;
  }

  const metaParts = [`${items.length} tracks`];
  if (Number.isFinite(res?.elapsedMs)) metaParts.push(`${res.elapsedMs} ms`);
  if (res?.prefetchQueued > 0) metaParts.push(`${res.prefetchQueued} queued for download`);
  $('#radio-results-meta').textContent = metaParts.join(' · ');

  const warnEl = $('#radio-warnings');
  const warnings = (res?.warnings || []).filter(Boolean);
  if (warnings.length) {
    warnEl.hidden = false;
    warnEl.textContent = warnings.join(' ');
  } else {
    warnEl.hidden = true;
  }

  const listEl = $('#radio-track-list');
  listEl.replaceChildren();

  if (!items.length) {
    listEl.appendChild(el('p', {
      className: 'muted',
      text: 'No matching tracks returned. Try enabling "Include missing tracks" or clearing filters.',
    }));
    return;
  }

  items.forEach((item) => {
    const dlBtn = el('button', {
      type: 'button',
      className: 'btn btn-secondary btn-sm',
      text: item.inLibrary ? 'In library' : 'Download',
      disabled: Boolean(item.inLibrary),
      onClick: async () => {
        dlBtn.disabled = true;
        dlBtn.textContent = 'Queuing...';
        try {
          await api.enqueueDownload({
            trackId: item.trackId,
            mbid: item.recordingMbid,
            isrc: item.isrc,
            artist: item.artistName,
            title: item.title,
          });
          dlBtn.textContent = 'Queued';
          showToast(`Queued ${item.artistName} - ${item.title}`);
        } catch (err) {
          dlBtn.disabled = false;
          dlBtn.textContent = 'Download';
          showToast(err.message || 'Download request failed', { isError: true });
        }
      },
    });

    const row = el('div', { className: 'track-row' }, [
      el('div', { className: 'match-badge', text: scoreLabel(item) }),
      el('div', { className: 'track-meta' }, [
        el('div', { className: 'track-title-line' }, [
          el('span', { className: 'track-title', text: item.title }),
          el('span', {
            className: `status-pill ${item.inLibrary ? 'is-ok' : 'is-neutral'}`,
            text: item.inLibrary ? 'In library' : 'Discovery',
          }),
        ]),
        el('div', {
          className: 'track-sub',
          text: `${item.artistName}${item.releaseYear ? ` (${item.releaseYear})` : ''}`,
        }),
        item.reason ? el('div', { className: 'track-reason', text: item.reason }) : null,
      ]),
      el('div', { className: 'track-actions' }, [
        el('button', {
          type: 'button',
          className: 'btn btn-ghost btn-sm',
          text: 'Radio',
          onClick: () => {
            setSeedTrack(item);
            runSimilarRadio();
          },
        }),
        dlBtn,
        el('button', {
          type: 'button',
          className: 'btn btn-ghost btn-sm',
          text: 'Less like this',
          onClick: async () => {
            try {
              const fb = await api.feedback({
                trackId: item.trackId,
                artistId: item.artistId,
                recordingMbid: item.recordingMbid,
                action: 'less_like_this',
              });
              row.remove();
              refreshTaste();
              showToast(`Hid ${item.title}`, {
                actionLabel: 'Undo',
                onAction: async () => {
                  await api.deleteFeedback(fb.id);
                  if (state.lastMixKind) await runMix(state.lastMixKind);
                  else await runSimilarRadio();
                  refreshTaste();
                  showToast('Feedback undone');
                },
              });
            } catch (err) {
              showToast(err.message || 'Failed to save feedback', { isError: true });
            }
          },
        }),
      ]),
    ]);

    listEl.appendChild(row);
  });
}

// EXPLORE: TASTE & HISTORY
async function refreshTaste() {
  try {
    const taste = await api.taste();
    state.taste = taste;

    $('#taste-total-events').textContent = formatNumber(taste.totalEvents);
    $('#taste-completed').textContent = formatNumber(taste.completed);
    $('#taste-replayed-skipped').textContent = `${formatNumber(taste.replayed)} / ${formatNumber(taste.earlySkips)}`;
    $('#taste-library-tracks').textContent = formatNumber(taste.libraryTracks);
    $('#taste-daypart').textContent = taste.activeDayPart || 'All day';

    const artistsEl = $('#taste-top-artists');
    artistsEl.replaceChildren();
    if (!(taste.topArtists || []).length) {
      artistsEl.appendChild(el('p', { className: 'muted small-text', text: 'Import history or play tracks through a plugin to populate top artists.' }));
    } else {
      taste.topArtists.forEach((a) => {
        artistsEl.appendChild(el('span', { className: 'artist-chip' }, [
          el('strong', { text: a.name }),
          el('span', { className: 'muted', text: `${a.plays}` }),
        ]));
      });
    }

    const recentEl = $('#taste-recent-list');
    recentEl.replaceChildren();
    if (!(taste.recent || []).length) {
      recentEl.appendChild(el('p', { className: 'muted small-text', text: 'No recent events.' }));
    } else {
      taste.recent.slice(0, 8).forEach((ev) => {
        recentEl.appendChild(el('div', { className: 'compact-row' }, [
          el('span', { text: `${ev.artist} - ${ev.title}` }),
          el('span', { className: 'status-pill is-neutral', text: ev.eventType }),
        ]));
      });
    }

    const fbEl = $('#taste-feedback-list');
    fbEl.replaceChildren();
    if (!(taste.lessLike || []).length) {
      fbEl.appendChild(el('p', { className: 'muted small-text', text: 'No muted artists or disliked tracks yet.' }));
    } else {
      taste.lessLike.forEach((fb) => {
        const label = fb.title ? `${fb.artistName} - ${fb.title}` : (fb.artistName || 'Track rule');
        fbEl.appendChild(el('div', { className: 'feedback-row' }, [
          el('div', {}, [
            el('strong', { text: label }),
            el('div', { className: 'muted small-text', text: fb.action }),
          ]),
          el('button', {
            type: 'button',
            className: 'btn btn-secondary btn-sm',
            text: 'Remove',
            onClick: async () => {
              await api.deleteFeedback(fb.id);
              showToast('Removed feedback rule');
              refreshTaste();
            },
          }),
        ]));
      });
    }
  } catch (err) {
    showToast(err.message || 'Failed to load taste summary', { isError: true });
  }
}

async function handleHistoryUpload(file) {
  if (!file) return;
  const box = $('#history-upload-status');
  box.hidden = false;
  box.replaceChildren(el('strong', { text: `Uploading ${file.name}...` }));

  try {
    const res = await api.importHistoryFile(file);
    const headline = (res.imported === 0 && res.matched > 0)
      ? `All ${formatNumber(res.matched)} matched plays were already imported.`
      : (res.message || 'Import complete');
    box.replaceChildren(
      el('strong', { text: headline }),
      el('div', {
        className: 'small-text',
        text: `Imported ${formatNumber(res.imported)} plays (${formatNumber(res.matched)} matched, ${formatNumber(res.skipped)} skipped).`,
      }),
    );
    showToast(`Imported ${formatNumber(res.imported)} plays`);
    refreshTaste();
    refreshOverview();
  } catch (err) {
    box.replaceChildren(el('strong', { text: err.message || 'History import failed' }));
    showToast(err.message || 'History import failed', { isError: true });
  }
}

function renderImportStatus(st) {
  const box = $('#lb-progress-box');
  const cancelBtn = $('#lb-cancel-btn');
  const startBtn = $('#lb-start-btn');

  if (!st || st.state === 'idle') {
    box.hidden = true;
    cancelBtn.hidden = true;
    startBtn.disabled = false;
    return;
  }

  box.hidden = false;
  const running = st.state === 'running';
  cancelBtn.hidden = !running;
  startBtn.disabled = running;

  box.replaceChildren(
    el('div', { className: 'status-card-top' }, [
      el('strong', { text: st.username ? `ListenBrainz sync: ${st.username}` : 'ListenBrainz sync' }),
      el('span', {
        className: `status-pill ${running ? 'is-warn' : st.state === 'completed' ? 'is-ok' : 'is-neutral'}`,
        text: st.state,
      }),
    ]),
    el('div', {
      className: 'small-text',
      text: `Imported ${formatNumber(st.imported)} plays (${formatNumber(st.matched)} matched, ${formatNumber(st.pagesFetched)} pages).`,
    }),
    st.message ? el('div', { className: 'muted small-text', text: st.message }) : null,
  );
}

async function checkImportStatusLoop() {
  clearTimeout(state.importPollTimer);
  try {
    const st = await api.importStatus();
    renderImportStatus(st);
    if (st?.state === 'running') {
      state.importPollTimer = setTimeout(checkImportStatusLoop, 1200);
    } else if (st?.state === 'completed' && state.view === 'explore' && state.exploreTab === 'taste') {
      refreshTaste();
    }
  } catch {
    // Stop polling quietly on transient error
  }
}

// PLAYLISTS VIEW
async function refreshPlaylistsView() {
  try {
    const [playlists, actions] = await Promise.all([
      api.playlists(),
      api.playlistActions(20),
    ]);
    state.playlists = Array.isArray(playlists) ? playlists : [];
    renderPlaylistSelect();
    renderPlaylistActions(actions || []);
  } catch (err) {
    showToast(err.message || 'Failed to load playlists', { isError: true });
  }
}

function renderPlaylistSelect() {
  const sel = $('#playlist-select');
  const prevValue = sel.value;
  sel.replaceChildren();

  if (!state.playlists.length) {
    sel.appendChild(el('option', { value: '', text: 'No synced playlists available' }));
    $('#playlist-source-meta').textContent = 'Connect a Jellyfin or Navidrome plugin and sync playlists first.';
    $('#playlist-source-tracks').replaceChildren(
      el('p', { className: 'muted small-text', text: 'Once a plugin pushes playlists, they appear here for extending and Smart Shuffle.' }),
    );
    state.activePlaylist = null;
    return;
  }

  state.playlists.forEach((p) => {
    sel.appendChild(el('option', {
      value: `${p.serverId || ''}::${p.id}`,
      text: `${p.name} (${p.trackCount} tracks)`,
    }));
  });

  if (prevValue && state.playlists.some((p) => `${p.serverId || ''}::${p.id}` === prevValue)) {
    sel.value = prevValue;
  }
  loadSelectedPlaylist();
}

async function loadSelectedPlaylist() {
  const val = $('#playlist-select').value;
  if (!val) return;
  const [serverId, id] = val.split('::');
  try {
    const detail = await api.playlist(id, serverId);
    state.activePlaylist = detail;
    $('#playlist-source-meta').textContent = `${detail.tracks.length} tracks · source ${detail.provider || 'plugin'}`;
    const list = $('#playlist-source-tracks');
    list.replaceChildren();
    detail.tracks.forEach((t, idx) => {
      list.appendChild(el('div', { className: 'source-track-item' }, [
        el('div', {}, [
          el('strong', { text: `${idx + 1}. ${t.title}` }),
          el('div', { className: 'muted small-text', text: t.artist }),
        ]),
        el('span', {
          className: `status-pill ${t.inLibrary ? 'is-ok' : 'is-neutral'}`,
          text: t.inLibrary ? 'Matched' : 'Metadata',
        }),
      ]));
    });
  } catch (err) {
    showToast(err.message || 'Could not load playlist tracks', { isError: true });
  }
}

async function runPlaylistAction(previewOnly) {
  if (!state.activePlaylist) {
    showToast('Select a playlist first', { isError: true });
    return;
  }

  const mode = document.querySelector('input[name="pl-write-mode"]:checked')?.value || 'create_copy';
  const body = {
    serverId: state.activePlaylist.serverId || undefined,
    playlistId: state.activePlaylist.id,
    mode,
    previewOnly,
    targetName: $('#pl-target-name').value.trim() || undefined,
    limit: Number($('#pl-limit').value || 15),
    insertEvery: Number($('#pl-insert-every').value || 3),
    familiarityMix: Number($('#pl-familiarity').value || 35),
    genreFilter: $('#pl-genre').value.trim() || undefined,
    prefetchMissing: $('#pl-prefetch-missing').checked,
  };

  try {
    const res = state.plAction === 'smart_shuffle'
      ? await api.smartShufflePlaylist(body)
      : await api.extendPlaylist(body);
    renderPlaylistPreview(res);
    if (!previewOnly) {
      showToast(`${state.plAction === 'smart_shuffle' ? 'Smart Shuffle' : 'Extended'} applied to ${res.targetPlaylistName}`);
      refreshPlaylistsView();
    }
  } catch (err) {
    showToast(err.message || 'Playlist action failed', { isError: true });
  }
}

function renderPlaylistPreview(res) {
  const box = $('#playlist-preview-result');
  box.hidden = false;
  box.replaceChildren();

  box.appendChild(el('div', { className: 'status-card-top' }, [
    el('strong', { text: `${res.previewOnly ? 'Preview' : 'Applied'}: ${res.targetPlaylistName}` }),
    el('span', { className: 'status-pill is-ok', text: res.mode === 'update_existing' ? 'Updated in place' : 'New copy' }),
  ]));

  box.appendChild(el('div', {
    className: 'small-text muted',
    text: `${res.existingTracks.length} existing · ${res.addedTracks.length} added in library · ${res.missingTracks.length} missing`,
  }));

  const appendGroup = (label, tracks) => {
    if (!tracks?.length) return;
    box.appendChild(el('div', { className: 'preview-group-title', text: `${label} (${tracks.length})` }));
    tracks.slice(0, 8).forEach((t) => {
      box.appendChild(el('div', { className: 'compact-row' }, [
        el('span', { text: `${t.artist} - ${t.title}` }),
        el('span', { className: 'mono-val', text: t.matchPercent ? `${t.matchPercent}%` : t.source }),
      ]));
    });
  };

  appendGroup('Added from library', res.addedTracks);
  appendGroup('Missing tracks', res.missingTracks);
  appendGroup('Existing tracks', res.existingTracks);
}

function renderPlaylistActions(actions) {
  const list = $('#playlist-actions-list');
  list.replaceChildren();
  if (!actions.length) {
    list.appendChild(el('p', { className: 'muted small-text', text: 'No playlist edits recorded yet.' }));
    return;
  }

  actions.forEach((act) => {
    const label = `${act.actionType === 'smart_shuffle' ? 'Smart Shuffle' : 'Extend'}: ${act.targetPlaylistName}`;
    const btn = act.undone
      ? el('span', { className: 'status-pill is-neutral', text: 'Undone' })
      : el('button', {
        type: 'button',
        className: 'btn btn-secondary btn-sm',
        text: 'Undo',
        onClick: async () => {
          btn.disabled = true;
          try {
            const res = await api.undoPlaylistAction(act.snapshotId);
            showToast(res.message || 'Undo queued for plugin');
            refreshPlaylistsView();
          } catch (err) {
            btn.disabled = false;
            showToast(err.message || 'Undo failed', { isError: true });
          }
        },
      });

    list.appendChild(el('div', { className: 'action-history-row' }, [
      el('div', {}, [
        el('strong', { text: label }),
        el('div', {
          className: 'muted small-text',
          text: `${act.previousCount} -> ${act.newCount} tracks · ${act.mode} · ${formatDate(act.createdAt)}`,
        }),
      ]),
      btn,
    ]));
  });
}

// SETTINGS VIEW
async function refreshSettingsView() {
  try {
    const [settings, automation, status] = await Promise.all([
      api.settings(),
      api.automation(),
      api.status(),
    ]);
    state.settings = settings;
    state.automation = automation;
    state.status = status;

    populateSettingsForms();
    renderStatusCards();
    loadOptionalMelodyBridgeData();
  } catch (err) {
    showToast(err.message || 'Failed to load settings', { isError: true });
  }
}

function populateSettingsForms() {
  const s = state.settings;
  const a = state.automation?.config || state.automation;
  const st = state.status;

  if (st?.modelReady && st?.model) {
    $('#set-model-summary').replaceChildren(
      el('div', {}, [el('span', { className: 'eyebrow', text: 'Active tier' }), el('div', { text: st.model.tier === 'deep' ? 'Deep 5M' : 'Lite 1M' })]),
      el('div', {}, [el('span', { className: 'eyebrow', text: 'Tracks' }), el('div', { text: formatNumber(st.model.tracks) })]),
      el('div', {}, [el('span', { className: 'eyebrow', text: 'Bundle size' }), el('div', { text: formatBytes(st.model.bundleBytes) })]),
      el('div', {}, [el('span', { className: 'eyebrow', text: 'Version' }), el('div', { text: st.model.version || 'dev' })]),
    );
  } else {
    $('#set-model-summary').replaceChildren(el('span', { className: 'muted', text: 'No model bundle is currently installed.' }));
  }

  if (s) {
    $('#set-model-tier').value = s.modelTier || 'lite';
    $('#set-update-channel').value = s.updateChannel || 'stable';

    $('#set-personalization-enabled').checked = Boolean(s.personalizationEnabled);
    $('#set-tracking-enabled').checked = Boolean(s.trackingEnabled);
    $('#set-time-of-day').checked = Boolean(s.timeOfDayAwareness);
    $('#set-reranker-preset').value = s.rerankerPreset || 'balanced';
    $('#set-early-skip').value = s.earlySkipSeconds ?? 10;
    $('#set-familiarity-mix').value = s.familiarityMix ?? 35;
    $('#set-familiarity-mix-val').textContent = `${s.familiarityMix ?? 35}%`;
    $('#set-smart-shuffle-every').value = s.smartShuffleInsertEvery ?? 4;
    $('#set-smart-shuffle-fam').value = s.smartShuffleFamiliarityMix ?? 35;
    $('#set-smart-shuffle-fam-val').textContent = `${s.smartShuffleFamiliarityMix ?? 35}%`;

    $('#set-dl-provider').value = s.downloaderProvider || 'none';
    $('#set-dl-url').value = s.downloaderUrl || '';
    $('#downloader-public-url').value = s.downloaderPublicUrl || '';
    $('#set-dl-format').value = s.downloadFormat || 'default';
    $('#set-dl-target').value = s.downloadTarget || 'discovery';
    $('#download-target-playlist').value = s.downloadTargetPlaylist || 'downloads';
    $('#set-auto-prefetch').checked = Boolean(s.autoPrefetchMissing);
    $('#set-auto-prefetch-limit').value = s.autoPrefetchDailyLimit ?? 25;
  }

  if (a) {
    $('#auto-dw-enabled').checked = Boolean(a.discoverWeeklyEnabled);
    $('#auto-dw-day').value = a.discoverWeeklyDay || 'Monday';
    $('#auto-dw-time').value = a.discoverWeeklyTime || '06:00';
    $('#auto-dm-enabled').checked = Boolean(a.dailyMixesEnabled);
    $('#auto-dm-time').value = a.dailyMixesTime || '05:30';
    $('#auto-dl-missing').checked = Boolean(a.autoDownloadMissing);
    $('#auto-dl-max').value = a.maxDownloadsPerRun ?? 10;
    $('#auto-smart-shuffle').checked = Boolean(a.smartShuffleEnabled);
  }

  $('#set-hub-url').value = window.location.origin;
  const pluginsList = $('#set-plugins-list');
  pluginsList.replaceChildren();
  const servers = st?.servers || [];
  if (!servers.length) {
    pluginsList.appendChild(el('p', { className: 'muted small-text', text: 'No plugins have registered yet. Copy the Hub URL above and configure Jellyfin or Navidrome.' }));
  } else {
    servers.forEach((srv) => {
      pluginsList.appendChild(el('div', { className: 'plugin-row' }, [
        el('div', {}, [
          el('strong', { text: `${srv.serverName} (${srv.serverType})` }),
          el('div', {
            className: 'muted small-text',
            text: `${formatNumber(srv.syncedTrackCount)} tracks synced (${formatNumber(srv.matchedTrackCount)} matched) · ${srv.playlistCount} playlists`,
          }),
        ]),
        el('span', { className: 'status-pill is-ok', text: srv.pluginVersion ? `v${srv.pluginVersion}` : 'Online' }),
      ]));
    });
  }
}

async function loadOptionalMelodyBridgeData() {
  if (!state.settings || state.settings.downloaderProvider !== 'melodybridge') return;
  try {
    const [playlists, cleanup] = await Promise.allSettled([
      api.melodyBridgePlaylists(),
      api.melodyBridgeDownloads(),
    ]);
    if (playlists.status === 'fulfilled' && Array.isArray(playlists.value)) {
      const dl = $('#mb-playlists-datalist');
      dl.replaceChildren();
      playlists.value.forEach((p) => dl.appendChild(el('option', { value: p.name })));
    }
    if (cleanup.status === 'fulfilled' && cleanup.value) {
      if (cleanup.value.retentionDays) $('#set-mb-retention').value = cleanup.value.retentionDays;
      if (cleanup.value.maxGb) $('#set-mb-max-gb').value = cleanup.value.maxGb;
    }
  } catch {
    // MelodyBridge unreachable is already surfaced via status card / Test button
  }
}

async function mergeAndSaveSettings(partial, successMsg) {
  const next = { ...(state.settings || {}), ...partial };
  const saved = await api.saveSettings(next);
  state.settings = saved;
  showToast(successMsg);
  refreshOverview();
}

// MODEL UPDATER POLLING
function pollUpdater(progressBoxEl) {
  clearTimeout(state.updaterPollTimer);
  const tick = async () => {
    try {
      const prog = await api.updaterProgress();
      progressBoxEl.hidden = false;
      const bar = el('progress', {
        className: 'progress-bar',
        max: '100',
        value: String(Math.max(0, Math.min(100, prog.percent || 0))),
      });
      progressBoxEl.replaceChildren(
        el('div', { className: 'status-card-top' }, [
          el('strong', { text: `Model update: ${prog.stage}` }),
          el('span', { className: 'mono-val', text: `${prog.percent || 0}%` }),
        ]),
        bar,
      );
      if (prog.running) {
        state.updaterPollTimer = setTimeout(tick, 700);
      }
    } catch {
      // Stop polling if transient failure
    }
  };
  tick();
}

// ONBOARDING MODAL
function openOnboarding(step = 1) {
  state.obStep = step;
  const modal = $('#onboarding-modal');
  modal.hidden = false;
  $('#ob-hub-url').value = window.location.origin;
  if (state.settings?.downloaderUrl) {
    $('#ob-mb-url').value = state.settings.downloaderUrl;
  }
  renderOnboardingStep();
}

function closeOnboarding(dismiss = true) {
  $('#onboarding-modal').hidden = true;
  if (dismiss) {
    try {
      localStorage.setItem(ONBOARDING_DISMISSED_KEY, 'true');
    } catch {
      // Ignore storage block
    }
  }
}

function renderOnboardingStep() {
  const step = state.obStep;
  $$('[data-ob-step]').forEach((pill) => {
    pill.classList.toggle('is-active', Number(pill.dataset.obStep) === step);
  });
  [1, 2, 3].forEach((n) => {
    $(`#ob-panel-${n}`).hidden = n !== step;
  });

  $('#ob-prev-btn').hidden = step === 1;
  $('#ob-next-btn').hidden = step === 3;
  $('#ob-finish-btn').hidden = step !== 3;

  const readyBanner = $('#ob-model-ready-banner');
  if (state.status?.modelReady && state.status?.model) {
    readyBanner.hidden = false;
    readyBanner.textContent = `Installed: ${state.status.activeTier === 'deep' ? 'Deep 5M' : 'Lite 1M'} (${formatNumber(state.status.model.tracks)} tracks). You can continue or update below.`;
  } else {
    readyBanner.hidden = true;
  }

  const obServers = $('#ob-connected-servers');
  const srvs = state.status?.servers || [];
  obServers.textContent = srvs.length
    ? `Connected servers: ${srvs.map((s) => `${s.serverName} (${s.serverType})`).join(', ')}`
    : 'Waiting for first plugin heartbeat. You can connect a server now or later from Settings.';
}

// INITIALIZATION & EVENT BINDING
function bindEvents() {
  $$('.nav-btn').forEach((btn) => {
    btn.addEventListener('click', () => setView(btn.dataset.nav));
  });

  $('[data-brand-link]').addEventListener('click', (e) => {
    e.preventDefault();
    setView('overview');
  });

  $$('[data-goto-settings]').forEach((btn) => {
    btn.addEventListener('click', () => setView('settings', btn.dataset.gotoSettings));
  });

  $$('[data-goto-explore]').forEach((btn) => {
    btn.addEventListener('click', () => setView('explore', btn.dataset.gotoExplore));
  });

  $$('[data-explore-tab]').forEach((btn) => {
    btn.addEventListener('click', () => setExploreTab(btn.dataset.exploreTab));
  });

  $$('.rail-btn').forEach((btn) => {
    btn.addEventListener('click', () => setSettingsCategory(btn.dataset.settingsCat));
  });

  $('#theme-toggle').addEventListener('click', toggleTheme);
  $('#set-toggle-theme-btn').addEventListener('click', toggleTheme);

  // Overview toggles
  $('#ov-toggle-personalization').addEventListener('change', async (e) => {
    const val = e.target.checked;
    try {
      await mergeAndSaveSettings({ personalizationEnabled: val }, `Personal reranking ${val ? 'enabled' : 'paused'}`);
    } catch (err) {
      e.target.checked = !val;
      showToast(err.message || 'Save failed', { isError: true });
    }
  });

  $('#ov-toggle-auto-prefetch').addEventListener('change', async (e) => {
    const val = e.target.checked;
    try {
      await mergeAndSaveSettings({ autoPrefetchMissing: val }, `Auto-download ${val ? 'enabled' : 'disabled'}`);
    } catch (err) {
      e.target.checked = !val;
      showToast(err.message || 'Save failed', { isError: true });
    }
  });

  $('#ov-toggle-scheduled-mixes').addEventListener('change', async (e) => {
    const val = e.target.checked;
    try {
      const next = {
        ...(state.automation?.config || {}),
        discoverWeeklyEnabled: val,
        dailyMixesEnabled: val,
      };
      state.automation = await api.saveAutomation(next);
      showToast(`Scheduled mixes ${val ? 'enabled' : 'paused'}`);
    } catch (err) {
      e.target.checked = !val;
      showToast(err.message || 'Save failed', { isError: true });
    }
  });

  wireSearchBox($('#ov-quick-search'), $('#ov-quick-results'), (track) => {
    setView('explore', 'radio');
    setSeedTrack(track);
    runSimilarRadio();
  });

  $('#ov-run-discover').addEventListener('click', () => {
    setView('explore', 'radio');
    runMix('discover_weekly');
  });

  $('#ov-run-daily').addEventListener('click', () => {
    setView('explore', 'radio');
    runMix('daily_mix');
  });

  // Song radio
  wireSearchBox($('#radio-search'), $('#radio-suggestions'), (track) => {
    setSeedTrack(track);
    runSimilarRadio();
  });
  $('#radio-run-btn').addEventListener('click', runSimilarRadio);
  $('#mix-discover-weekly').addEventListener('click', () => runMix('discover_weekly'));
  $('#mix-daily-mix').addEventListener('click', () => runMix('daily_mix'));

  $('#radio-familiarity').addEventListener('input', (e) => {
    $('#radio-familiarity-val').textContent = `${e.target.value}%`;
  });

  // Keyboard shortcut / focuses radio search
  document.addEventListener('keydown', (e) => {
    const tag = document.activeElement?.tagName;
    if (e.key === '/' && tag !== 'INPUT' && tag !== 'TEXTAREA' && tag !== 'SELECT') {
      e.preventDefault();
      setView('explore', 'radio');
      $('#radio-search').focus();
    } else if (e.key === 'Escape' && !$('#onboarding-modal').hidden) {
      closeOnboarding(true);
    }
  });

  // History file dropzone & ListenBrainz sync
  const dz = $('#history-dropzone');
  const fileInput = $('#history-file-input');
  dz.addEventListener('dragover', (e) => {
    e.preventDefault();
    dz.classList.add('is-dragover');
  });
  dz.addEventListener('dragleave', () => dz.classList.remove('is-dragover'));
  dz.addEventListener('drop', (e) => {
    e.preventDefault();
    dz.classList.remove('is-dragover');
    if (e.dataTransfer?.files?.[0]) handleHistoryUpload(e.dataTransfer.files[0]);
  });
  fileInput.addEventListener('change', () => {
    if (fileInput.files?.[0]) handleHistoryUpload(fileInput.files[0]);
  });

  $('#lb-sync-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const username = $('#lb-username').value.trim();
    const token = $('#lb-token').value.trim();
    const incremental = $('#lb-incremental').checked;
    if (!username) return;
    try {
      const st = await api.importListenBrainz({
        username,
        token: token || undefined,
        incremental,
        maxListens: 0,
      });
      $('#lb-token').value = '';
      renderImportStatus(st);
      checkImportStatusLoop();
    } catch (err) {
      showToast(err.message || 'Could not start ListenBrainz sync', { isError: true });
    }
  });

  $('#lb-cancel-btn').addEventListener('click', async () => {
    try {
      const st = await api.importCancel();
      renderImportStatus(st);
      showToast('Sync cancellation requested');
    } catch (err) {
      showToast(err.message || 'Cancel failed', { isError: true });
    }
  });

  // Playlists
  $('#playlist-refresh-btn').addEventListener('click', refreshPlaylistsView);
  $('#playlist-select').addEventListener('change', loadSelectedPlaylist);
  $$('[data-pl-action]').forEach((btn) => {
    btn.addEventListener('click', () => {
      state.plAction = btn.dataset.plAction;
      $$('[data-pl-action]').forEach((b) => b.classList.toggle('is-active', b === btn));
      $('#pl-insert-every-wrap').hidden = state.plAction !== 'smart_shuffle';
    });
  });
  $('#pl-familiarity').addEventListener('input', (e) => {
    $('#pl-familiarity-val').textContent = `${e.target.value}%`;
  });
  $('#pl-preview-btn').addEventListener('click', () => runPlaylistAction(true));
  $('#pl-apply-btn').addEventListener('click', () => runPlaylistAction(false));

  // Settings sliders
  $('#set-familiarity-mix').addEventListener('input', (e) => {
    $('#set-familiarity-mix-val').textContent = `${e.target.value}%`;
  });
  $('#set-smart-shuffle-fam').addEventListener('input', (e) => {
    $('#set-smart-shuffle-fam-val').textContent = `${e.target.value}%`;
  });

  // Settings forms
  $('#settings-model-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await mergeAndSaveSettings({
        modelTier: $('#set-model-tier').value,
        updateChannel: $('#set-update-channel').value,
      }, 'Model preferences saved');
    } catch (err) {
      showToast(err.message || 'Save failed', { isError: true });
    }
  });

  $('#set-check-update-btn').addEventListener('click', async () => {
    const box = $('#set-update-status');
    box.hidden = false;
    box.textContent = 'Checking remote manifest...';
    try {
      const tier = $('#set-model-tier').value;
      const channel = $('#set-update-channel').value;
      const res = await api.updaterCheck({ tier, channel });
      const applyBtn = $('#set-apply-update-btn');
      if (res.updateAvailable) {
        applyBtn.hidden = false;
        box.textContent = `Update available: ${res.remote?.version} (${formatBytes(res.remote?.sizeBytes)}).`;
      } else {
        applyBtn.hidden = false;
        box.textContent = `Up to date (${res.current?.version || 'dev'}, tier ${res.tier}).`;
      }
    } catch (err) {
      box.textContent = err.message || 'Update check failed';
    }
  });

  $('#set-apply-update-btn').addEventListener('click', async () => {
    const box = $('#set-update-status');
    pollUpdater(box);
    try {
      const res = await api.updaterApply({
        tier: $('#set-model-tier').value,
        channel: $('#set-update-channel').value,
        force: true,
      });
      clearTimeout(state.updaterPollTimer);
      box.hidden = false;
      box.textContent = res.message || 'Model updated cleanly';
      showToast('Model bundle updated');
      refreshOverview();
      refreshSettingsView();
    } catch (err) {
      clearTimeout(state.updaterPollTimer);
      box.hidden = false;
      box.textContent = err.message || 'Model install failed';
      showToast(err.message || 'Model install failed', { isError: true });
    }
  });

  $('#settings-automation-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      state.automation = await api.saveAutomation({
        discoverWeeklyEnabled: $('#auto-dw-enabled').checked,
        discoverWeeklyDay: $('#auto-dw-day').value,
        discoverWeeklyTime: $('#auto-dw-time').value,
        dailyMixesEnabled: $('#auto-dm-enabled').checked,
        dailyMixesTime: $('#auto-dm-time').value,
        autoDownloadMissing: $('#auto-dl-missing').checked,
        maxDownloadsPerRun: Number($('#auto-dl-max').value || 10),
        smartShuffleEnabled: $('#auto-smart-shuffle').checked,
      });
      showToast('Automation schedule saved');
      renderOverviewSwitches();
    } catch (err) {
      showToast(err.message || 'Failed to save schedule', { isError: true });
    }
  });

  $('#auto-dw-run-btn').addEventListener('click', async () => {
    try {
      const res = await api.runAutomation('discover-weekly');
      if (res?.status === 'failed') {
        showToast(res.error || 'Discover Weekly run could not complete', { isError: true });
      } else {
        showToast(`Discover Weekly generated ${res?.trackCount ?? 0} tracks`);
      }
    } catch (err) {
      showToast(err.message || 'Run failed', { isError: true });
    }
  });

  $('#auto-dm-run-btn').addEventListener('click', async () => {
    try {
      const res = await api.runAutomation('daily-mixes');
      if (res?.status === 'failed') {
        showToast(res.error || 'Daily Mixes run could not complete', { isError: true });
      } else {
        showToast(`Daily Mixes generated ${res?.trackCount ?? 0} tracks`);
      }
    } catch (err) {
      showToast(err.message || 'Run failed', { isError: true });
    }
  });

  $('#settings-personalization-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await mergeAndSaveSettings({
        personalizationEnabled: $('#set-personalization-enabled').checked,
        trackingEnabled: $('#set-tracking-enabled').checked,
        timeOfDayAwareness: $('#set-time-of-day').checked,
        rerankerPreset: $('#set-reranker-preset').value,
        earlySkipSeconds: Number($('#set-early-skip').value || 10),
        familiarityMix: Number($('#set-familiarity-mix').value || 35),
        smartShuffleInsertEvery: Number($('#set-smart-shuffle-every').value || 4),
        smartShuffleFamiliarityMix: Number($('#set-smart-shuffle-fam').value || 35),
      }, 'Personalization settings saved');
    } catch (err) {
      showToast(err.message || 'Save failed', { isError: true });
    }
  });

  $('#settings-downloader-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await mergeAndSaveSettings({
        downloaderProvider: $('#set-dl-provider').value,
        downloaderUrl: $('#set-dl-url').value.trim(),
        downloaderPublicUrl: $('#downloader-public-url').value.trim(),
        downloadFormat: $('#set-dl-format').value,
        downloadTarget: $('#set-dl-target').value,
        downloadTargetPlaylist: $('#download-target-playlist').value.trim() || 'downloads',
        autoPrefetchMissing: $('#set-auto-prefetch').checked,
        autoPrefetchDailyLimit: Number($('#set-auto-prefetch-limit').value || 25),
      }, 'Downloader settings saved');
    } catch (err) {
      showToast(err.message || 'Save failed', { isError: true });
    }
  });

  $('#set-dl-test-btn').addEventListener('click', async () => {
    const out = $('#set-dl-test-result');
    out.hidden = false;
    out.textContent = 'Testing connection...';
    try {
      const res = await api.testDownloader({
        provider: $('#set-dl-provider').value,
        url: $('#set-dl-url').value.trim(),
      });
      out.textContent = res.ok
        ? `Connected${res.version ? ` (v${res.version})` : ''}: ${res.message || 'Reachable'}`
        : `Failed: ${res.message || 'Unreachable'}`;
    } catch (err) {
      out.textContent = err.message || 'Connection test failed';
    }
  });

  $('#settings-cleanup-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await api.saveMelodyBridgeDownloads({
        retentionDays: Number($('#set-mb-retention').value || 30),
        maxGb: Number($('#set-mb-max-gb').value || 20),
      });
      showToast('Downloads cleanup limits updated');
    } catch (err) {
      showToast(err.message || 'Could not update MelodyBridge cleanup limits', { isError: true });
    }
  });

  $('#set-copy-hub-url').addEventListener('click', async () => {
    const ok = await copyText($('#set-hub-url').value);
    showToast(ok ? 'Hub URL copied' : 'Copy the URL manually from the box');
  });

  // Onboarding modal bindings
  $('#open-setup-guide').addEventListener('click', () => openOnboarding(1));
  $('#set-open-guide-btn').addEventListener('click', () => openOnboarding(1));
  $('#ob-close-btn').addEventListener('click', () => closeOnboarding(true));
  $('#ob-finish-btn').addEventListener('click', () => closeOnboarding(true));
  $('#onboarding-modal').addEventListener('click', (e) => {
    if (e.target.id === 'onboarding-modal') closeOnboarding(true);
  });

  $$('[data-ob-step]').forEach((pill) => {
    pill.addEventListener('click', () => {
      state.obStep = Number(pill.dataset.obStep);
      renderOnboardingStep();
    });
  });

  $('#ob-prev-btn').addEventListener('click', () => {
    state.obStep = Math.max(1, state.obStep - 1);
    renderOnboardingStep();
  });

  $('#ob-next-btn').addEventListener('click', () => {
    state.obStep = Math.min(3, state.obStep + 1);
    renderOnboardingStep();
  });

  $$('[data-ob-tier]').forEach((card) => {
    card.addEventListener('click', () => {
      state.obTier = card.dataset.obTier;
      $$('[data-ob-tier]').forEach((c) => c.classList.toggle('is-selected', c === card));
    });
  });

  $('#ob-install-model-btn').addEventListener('click', async () => {
    const box = $('#ob-model-progress');
    pollUpdater(box);
    try {
      await api.updaterApply({ tier: state.obTier, force: true });
      clearTimeout(state.updaterPollTimer);
      box.hidden = false;
      box.textContent = 'Model installed cleanly.';
      showToast('Model ready');
      await refreshOverview();
      renderOnboardingStep();
    } catch (err) {
      clearTimeout(state.updaterPollTimer);
      box.hidden = false;
      box.textContent = err.message || 'Model download failed';
    }
  });

  $('#ob-copy-hub-btn').addEventListener('click', async () => {
    const ok = await copyText($('#ob-hub-url').value);
    showToast(ok ? 'Hub URL copied' : 'Copy the URL manually');
  });

  $('#ob-mb-test-btn').addEventListener('click', async () => {
    const url = $('#ob-mb-url').value.trim();
    const msg = $('#ob-mb-test-msg');
    msg.textContent = 'Testing...';
    try {
      const res = await api.testDownloader({ provider: 'melodybridge', url });
      if (res.ok) {
        await mergeAndSaveSettings({ downloaderProvider: 'melodybridge', downloaderUrl: url }, 'MelodyBridge saved');
        msg.textContent = `Connected${res.version ? ` (v${res.version})` : ''}.`;
      } else {
        msg.textContent = res.message || 'Could not reach MelodyBridge.';
      }
    } catch (err) {
      msg.textContent = err.message || 'Connection test failed';
    }
  });

  $('#ob-lb-sync-btn').addEventListener('click', async () => {
    const username = $('#ob-lb-username').value.trim();
    const msg = $('#ob-history-msg');
    if (!username) {
      msg.textContent = 'Enter a ListenBrainz username first.';
      return;
    }
    try {
      const st = await api.importListenBrainz({ username, incremental: true, maxListens: 0 });
      msg.textContent = `Sync started (${st.state}). You can inspect live progress in Explore -> Taste & history.`;
      checkImportStatusLoop();
    } catch (err) {
      msg.textContent = err.message || 'Could not start ListenBrainz sync';
    }
  });

  $('#ob-history-file').addEventListener('change', async (e) => {
    const file = e.target.files?.[0];
    if (!file) return;
    const msg = $('#ob-history-msg');
    msg.textContent = `Uploading ${file.name}...`;
    try {
      const res = await api.importHistoryFile(file);
      msg.textContent = `Imported ${formatNumber(res.imported)} plays (${formatNumber(res.matched)} matched).`;
      refreshOverview();
    } catch (err) {
      msg.textContent = err.message || 'Upload failed';
    }
  });
}

bindEvents();
setView('overview');
