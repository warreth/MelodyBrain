import { api } from './api.js';
import {
  EXPLORE_MODULES,
  PERSONAL_MIX_CARDS,
  describeFamiliarityMix,
} from './explore-modules.js';

const STORAGE_ONBOARDING_DONE = 'melodybrain.onboarding.dismissed';
const DEFAULT_JF_MANIFEST_URL = 'https://brain.melodybridge.app/plugins/jellyfin/manifest.json';

const state = {
  view: 'overview',
  overviewTab: 'activity',
  activityCategory: 'all',
  activitySearch: '',
  activityDevMode: false,
  expandedActivityIds: new Set(),
  expandedTrackLists: new Set(),
  recentActivityItems: [],
  helpDrawerOpen: false,
  openPopoverTopic: null,
  pluginGuideExpanded: null,
  settingsPluginGuide: 'jellyfin',
  feedbackTab: 'bug',
  mbDownloads: null,
  pollTick: 0,
  exploreTab: 'radio',
  settingsCategory: 'model',
  status: null,
  settings: null,
  automation: null,
  taste: null,
  activity: null,
  selectedSeed: null,
  radioResponse: null,
  activeMixType: 'discover_weekly',
  activeMixResponse: null,
  activeDailyCluster: 0,
  playlists: [],
  selectedPlaylist: null,
  activePlaylistDetail: null,
  plAction: 'smart_shuffle',
  plBpmMode: 'range',
  plMusicSource: 'mix',
  playlistPreview: null,
  plPreviewFilter: 'all',
  droppedTrackIds: new Set(),
  mbPlaylists: [],
  onboardingOpen: false,
  onboardingStep: 1,
  onboardingTier: 'lite',
  onboardingServerTab: 'jellyfin',
  pollTimer: null,
  lbTimer: null,
};

function $(id) {
  return document.getElementById(id);
}

export function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  return node;
}

export function scoreLabel(item) {
  if (typeof item?.matchPercent === 'number' && Number.isFinite(item.matchPercent)) {
    return `${Math.max(1, Math.min(99, Math.round(item.matchPercent)))}% match`;
  }
  const raw = Number(item?.matchScore ?? item?.score ?? 0);
  if (!Number.isFinite(raw) || raw <= 0) return '75% match';
  const pct = raw <= 1 ? raw * 100 : raw;
  return `${Math.max(1, Math.min(99, Math.round(pct)))}% match`;
}

function showToast(message, tone = 'info', timeoutMs = 4200, actionLabel = null, onAction = null) {
  const region = $('toast-region');
  if (!region) return;
  const toast = el('div', `toast toast-${tone}`);
  toast.appendChild(el('span', '', message));
  if (actionLabel && typeof onAction === 'function') {
    const btn = el('button', 'btn btn-ghost btn-sm', actionLabel);
    btn.type = 'button';
    btn.addEventListener('click', async () => {
      btn.disabled = true;
      await onAction();
      toast.remove();
    });
    toast.appendChild(btn);
  }
  region.appendChild(toast);
  window.setTimeout(() => {
    if (!toast.isConnected) return;
    toast.classList.add('is-leaving');
    window.setTimeout(() => toast.remove(), 220);
  }, timeoutMs);
}

function setBanner(node, text, tone = '') {
  if (!node) return;
  node.hidden = !text;
  node.textContent = text || '';
  node.className = `status-banner${tone ? ` is-${tone}` : ''}`;
}

function formatNumber(n) {
  const num = Number(n ?? 0);
  return Number.isFinite(num) ? num.toLocaleString() : '0';
}

function formatRelativeTime(iso) {
  if (!iso) return 'just now';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return 'recently';
  const diffSec = Math.max(0, Math.round((Date.now() - date.getTime()) / 1000));
  if (diffSec < 10) return 'just now';
  if (diffSec < 60) return `${diffSec}s ago`;
  const diffMin = Math.round(diffSec / 60);
  if (diffMin < 60) return `${diffMin}m ago`;
  const diffHr = Math.round(diffMin / 60);
  if (diffHr < 48) return `${diffHr}h ago`;
  return date.toLocaleDateString();
}

function isMelodyBridgeConfigured() {
  if (state.status?.melodyBridge?.configured) return true;
  return state.settings?.downloaderProvider === 'melodybridge'
    && Boolean((state.settings?.downloaderUrl || '').trim());
}

function resolveMelodyBridgePublicUrl() {
  const configured = (state.status?.melodyBridge?.publicUrl || state.settings?.downloaderPublicUrl || '').trim();
  const isDefaultLocal = /^https?:\/\/(localhost|127\.0\.0\.1)(:3333)?\/?$/i.test(configured);
  const onRemoteHost = window.location.hostname
    && window.location.hostname !== 'localhost'
    && window.location.hostname !== '127.0.0.1';
  if (configured && !(isDefaultLocal && onRemoteHost)) {
    return configured.replace(/\/+$/, '');
  }
  return `${window.location.protocol}//${window.location.hostname}:3333`;
}

function syncThemeUi() {
  const apiTheme = window.melodyTheme;
  const pref = apiTheme ? apiTheme.getThemePreference() : 'auto';
  const uiThemePref = apiTheme?.getUiThemePreference ? apiTheme.getUiThemePreference() : 'auto';
  const uiTheme = apiTheme?.getUiTheme ? apiTheme.getUiTheme() : 'midnight-navy';
  const uiLabel = apiTheme?.getUiThemeLabel ? apiTheme.getUiThemeLabel(uiTheme) : 'Midnight Navy';
  const accent = apiTheme ? apiTheme.getAccent() : 'theme';
  for (const btn of document.querySelectorAll('[data-theme-pref-btn]')) {
    const active = btn.dataset.themePrefBtn === pref;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-pressed', String(active));
  }
  for (const btn of document.querySelectorAll('[data-ui-theme-btn]')) {
    const active = uiThemePref === 'auto'
      ? btn.dataset.uiThemeBtn === uiTheme
      : btn.dataset.uiThemeBtn === uiThemePref;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-pressed', String(active));
  }
  for (const btn of document.querySelectorAll('[data-accent-btn]')) {
    const active = btn.dataset.accentBtn === accent;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-pressed', String(active));
  }
  const toggleLabel = $('theme-toggle-label');
  if (toggleLabel) {
    toggleLabel.textContent = uiLabel;
  }
  const toggleBtn = $('theme-toggle');
  if (toggleBtn) {
    toggleBtn.title = `Theme: ${uiLabel} (click to cycle all 5 presets)`;
  }
}

function setTheme(theme) {
  if (window.melodyTheme) {
    window.melodyTheme.setTheme(theme);
  } else {
    document.documentElement.dataset.theme = theme === 'dark' ? 'dark' : 'light';
  }
  syncThemeUi();
}

function setUiTheme(themeName) {
  if (window.melodyTheme?.setUiTheme) {
    window.melodyTheme.setUiTheme(themeName);
  }
  syncThemeUi();
}

function setOverviewTab(tabId) {
  const allowed = ['activity', 'recent'];
  const valid = allowed.includes(tabId) ? tabId : 'activity';
  state.overviewTab = valid;
  for (const btn of document.querySelectorAll('[data-ov-tab]')) {
    const active = btn.dataset.ovTab === valid;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-selected', String(active));
  }
  for (const name of allowed) {
    const panel = $(`ov-panel-${name}`);
    if (panel) panel.hidden = name !== valid;
  }
}

function openHelpDrawer(topic = null) {
  const drawer = $('help-drawer');
  if (!drawer) return;
  drawer.hidden = false;
  state.helpDrawerOpen = true;
  for (const sec of drawer.querySelectorAll('[data-help-section]')) {
    const match = Boolean(topic) && sec.dataset.helpSection === topic;
    sec.classList.toggle('is-highlighted', match);
    if (match) {
      sec.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
    }
  }
}

function closeHelpDrawer() {
  const drawer = $('help-drawer');
  if (drawer) drawer.hidden = true;
  state.helpDrawerOpen = false;
}

function closeAllPopovers() {
  state.openPopoverTopic = null;
  for (const panel of document.querySelectorAll('[data-popover-panel]')) {
    panel.hidden = true;
  }
  for (const btn of document.querySelectorAll('[data-popover]')) {
    btn.setAttribute('aria-expanded', 'false');
  }
}

function buildPopoverContent(topic) {
  const s = state.settings || {};
  const sqOn = Boolean(s.smartQueueEnabled);
  const sqTrig = Number($('set-smart-queue-trigger')?.value || s.smartQueueTriggerPercent || 50);
  const sqBatch = Number($('set-smart-queue-batch')?.value || s.smartQueueBatchSize || 4);
  const sqFam = Number($('set-smart-queue-fam')?.value ?? s.smartQueueFamiliarityMix ?? 50);

  const ssOn = Boolean(s.smartShuffleLiveEnabled);
  const ssEvery = Number($('set-smart-shuffle-every')?.value || s.smartShuffleInsertEvery || 3);
  const ssFam = Number($('set-smart-shuffle-fam')?.value ?? s.smartShuffleFamiliarityMix ?? 60);

  const plEvery = Number($('pl-insert-every')?.value || 3);
  const plLimit = Number($('pl-limit')?.value || 12);

  const pOn = Boolean(s.personalizationEnabled);
  const pPreset = $('set-reranker-preset')?.value || s.rerankerPreset || 'balanced';
  const pSkip = Number($('set-early-skip')?.value || s.earlySkipSeconds || 3);

  const mbReady = isMelodyBridgeConfigured();
  const dlOn = mbReady && Boolean(s.autoPrefetchMissing);
  const dlCap = Number($('ov-auto-prefetch-limit')?.value || s.autoPrefetchDailyLimit || 20);
  const dlPlaylist = s.downloadTargetPlaylist || 'downloads';

  const radioFam = Number($('radio-familiarity')?.value ?? 50);
  const newPct = 100 - radioFam;

  const map = {
    'smart-queue': {
      title: 'Smart Queue (Autoplay)',
      live: sqOn
        ? `Currently ON: adds ${sqBatch} library track${sqBatch === 1 ? '' : 's'} when 0 or 1 song is left and playback passes ${sqTrig}% (${sqFam}% familiar).`
        : `Currently OFF. When enabled, it adds ${sqBatch} library track${sqBatch === 1 ? '' : 's'} when 0 or 1 song is left past ${sqTrig}%.`,
      body: 'Pauses automatically for 45 minutes whenever Finamp runs its own Radio mode (Similar or Continuous) or AudioMuse is active so songs are never added twice.',
      helpTopic: 'smart-queue',
    },
    'smart-shuffle': {
      title: 'Live Smart Shuffle',
      live: ssOn
        ? `Currently ON: weaves 1 matching library track every ${ssEvery} shuffled song${ssEvery === 1 ? '' : 's'} (${ssFam}% familiar).`
        : `Currently OFF. When enabled, it inserts 1 track every ${ssEvery} shuffled song${ssEvery === 1 ? '' : 's'} on remote-controllable Jellyfin players.`,
      body: 'Temporarily pauses automatically while a client uses its own Radio mode (Finamp Similar/Continuous or AudioMuse). To get Smart Shuffle in apps without live queue control, use Smart Playlist Shuffle in Playlists.',
      helpTopic: 'smart-shuffle',
    },
    'playlist-shuffle': {
      title: 'Smart Playlist Shuffle',
      live: `Current setup: weaves 1 recommendation every ${plEvery} song${plEvery === 1 ? '' : 's'} (up to ${plLimit} additions) into a saved playlist.`,
      body: 'Unlike Live Smart Shuffle, this saves a real playlist on Jellyfin or Navidrome so it works in every music app.',
      helpTopic: 'smart-shuffle',
    },
    personalization: {
      title: 'Personal Reranking',
      live: pOn
        ? `Currently ON: uses the "${pPreset}" preset and treats skips under ${pSkip}s as dislikes.`
        : 'Currently OFF: ranks tracks by pure acoustic and tag similarity only.',
      body: 'Learns from completed plays, early skips, favorites, and Less like this rules to reorder recommendations.',
      helpTopic: 'overview',
    },
    autodownload: {
      title: 'Auto-download missing tracks',
      live: !mbReady
        ? 'MelodyBridge is not connected yet, so new discoveries stay recommendation-only.'
        : dlOn
          ? `Currently ON: sends up to ${dlCap} missing track${dlCap === 1 ? '' : 's'}/day to "${dlPlaylist}".`
          : `Currently OFF: click Download manually on any track to send it to "${dlPlaylist}".`,
      body: 'After downloads finish, MelodyBrain refreshes the MelodyBridge folder and triggers a library scan so tracks become playable.',
      helpTopic: 'overview',
    },
    familiarity: {
      title: 'Familiarity Mix',
      live: `Currently set to ${radioFam}% familiar / ${newPct}% new discoveries.`,
      body: 'At 100%, results stay inside your existing library. At 0%, results focus on brand new tracks you do not own yet.',
      helpTopic: 'familiarity',
    },
  };
  return map[topic] || null;
}

function togglePopover(topic) {
  if (!topic) return;
  if (state.openPopoverTopic === topic) {
    closeAllPopovers();
    return;
  }
  closeAllPopovers();
  const data = buildPopoverContent(topic);
  const panel = document.querySelector(`[data-popover-panel="${topic}"]`);
  const trigger = document.querySelector(`[data-popover="${topic}"]`);
  if (!data || !panel || !trigger) return;

  panel.innerHTML = '';
  panel.appendChild(el('div', 'popover-title', data.title));
  panel.appendChild(el('div', 'popover-live', data.live));
  panel.appendChild(el('div', '', data.body));
  const foot = el('div', 'popover-foot');
  const guideBtn = el('button', 'inline-link-btn', 'Open full guide');
  guideBtn.type = 'button';
  guideBtn.addEventListener('click', () => {
    closeAllPopovers();
    openHelpDrawer(data.helpTopic);
  });
  foot.appendChild(guideBtn);
  panel.appendChild(foot);

  panel.hidden = false;
  trigger.setAttribute('aria-expanded', 'true');
  state.openPopoverTopic = topic;
}

function initTheme() {
  document.addEventListener('mb-theme', syncThemeUi);
  document.addEventListener('mb-accent', syncThemeUi);
  syncThemeUi();
}

function closeMobileSidebar() {
  $('app-sidebar')?.classList.remove('is-open');
  const backdrop = $('sidebar-backdrop');
  if (backdrop) backdrop.hidden = true;
}

function openMobileSidebar() {
  $('app-sidebar')?.classList.add('is-open');
  const backdrop = $('sidebar-backdrop');
  if (backdrop) backdrop.hidden = false;
}

function setView(viewName, settingsCat = null) {
  const valid = ['overview', 'activity', 'explore', 'playlists', 'taste', 'settings'].includes(viewName)
    ? viewName
    : 'overview';
  const changed = state.view !== valid;
  state.view = valid;
  closeMobileSidebar();

  if (changed && typeof window.scrollTo === 'function') {
    window.scrollTo({ top: 0, behavior: 'auto' });
  }

  for (const btn of document.querySelectorAll('.nav-btn[data-nav]')) {
    const active = btn.dataset.nav === valid;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-current', active ? 'page' : 'false');
  }

  for (const section of document.querySelectorAll('section.view-panel[id^="view-"]')) {
    const active = section.id === `view-${valid}`;
    section.hidden = !active;
    section.classList.toggle('is-active', active);
  }

  if (valid === 'explore') {
    setExploreTab(state.exploreTab);
  } else if (valid === 'activity') {
    refreshActivityView();
  } else if (valid === 'playlists') {
    refreshPlaylistsView();
  } else if (valid === 'taste') {
    refreshTaste();
    api.importStatus().then((st) => {
      if (st && (st.state || '').toLowerCase() === 'running') {
        pollListenBrainzStatus($('lb-progress-box'));
      }
    }).catch(() => {});
  } else if (valid === 'settings') {
    setSettingsCategory(settingsCat || state.settingsCategory);
  } else if (valid === 'overview') {
    refreshOverview();
    refreshOverviewActivityPreview();
  }
}

function setExploreTab(tabId) {
  const valid = EXPLORE_MODULES.some((m) => m.tabAttr === tabId) ? tabId : 'radio';
  state.exploreTab = valid;

  for (const btn of document.querySelectorAll('#explore-module-tabs [data-explore-tab]')) {
    const active = btn.dataset.exploreTab === valid;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-selected', String(active));
  }
  for (const mod of EXPLORE_MODULES) {
    const panel = $(mod.panelId);
    if (panel) panel.hidden = mod.tabAttr !== valid;
  }

  if (valid === 'mixes') {
    renderPersonalMixCards();
    if (!state.activeMixResponse && state.status?.modelReady) {
      loadPersonalMix(state.activeMixType);
    }
  }
}

function setSettingsCategory(cat) {
  const allowed = ['model', 'appearance', 'plugins', 'downloader', 'system'];
  const valid = allowed.includes(cat) ? cat : 'model';
  state.settingsCategory = valid;

  for (const btn of document.querySelectorAll('[data-settings-cat]')) {
    btn.classList.toggle('is-active', btn.dataset.settingsCat === valid);
  }
  for (const name of allowed) {
    const sec = $(`settings-sec-${name}`);
    if (sec) sec.hidden = name !== valid;
  }

  if (valid === 'appearance') {
    syncThemeUi();
  } else if (valid === 'plugins') {
    renderPluginsSection();
  } else if (valid === 'downloader') {
    refreshMelodyBridgeSettingsUi();
  } else if (valid === 'model') {
    renderModelSummary();
  }
}

function setPluginGuideTab(kind) {
  state.settingsPluginGuide = kind === 'navidrome' ? 'navidrome' : 'jellyfin';
  for (const btn of document.querySelectorAll('[data-set-plugin-guide]')) {
    const active = btn.dataset.setPluginGuide === state.settingsPluginGuide;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-selected', String(active));
  }
  if ($('set-guide-jellyfin')) $('set-guide-jellyfin').hidden = state.settingsPluginGuide !== 'jellyfin';
  if ($('set-guide-navidrome')) $('set-guide-navidrome').hidden = state.settingsPluginGuide !== 'navidrome';
}

function classifyActivitySource(ev) {
  const src = String(ev?.source || '').toLowerCase();
  const cat = String(ev?.category || '').toLowerCase();
  const sum = String(ev?.summary || '').toLowerCase();
  if (src === 'finamp_radio_continuous' || sum.includes('radio (continuous)')) {
    return { label: 'Finamp Continuous', cls: 'sig-audiomuse' };
  }
  if (src === 'finamp_radio_similar' || sum.includes('radio (similar)')) {
    return { label: 'Finamp Similar', cls: 'sig-audiomuse' };
  }
  if (src.includes('finamp_mix_refresh') || src.includes('background') || sum.includes('background home mixes') || sum.includes('background mix')) {
    return { label: 'Finamp Background', cls: 'sig-warn' };
  }
  if (src.includes('audiomuse') || sum.includes('audiomuse')) {
    return { label: 'AudioMuse', cls: 'sig-audiomuse' };
  }
  if (src.includes('instantmix') || src.includes('instant_mix') || src.includes('instant mix') || sum.includes('instantmix') || sum.includes('instant mix')) {
    return { label: 'Jellyfin InstantMix', cls: 'sig-audiomuse' };
  }
  if (src.includes('smart_queue') || src.includes('smart queue') || sum.includes('smart queue')) {
    return { label: 'Smart Queue', cls: 'sig-queue' };
  }
  if (src.includes('smart_shuffle') || src.includes('smart shuffle') || sum.includes('smart shuffle')) {
    return { label: 'Smart Shuffle', cls: 'sig-shuffle' };
  }
  if (cat === 'downloads' || src.includes('download') || src.includes('melodybridge')) {
    return { label: 'Downloads', cls: 'sig-queue' };
  }
  if (cat === 'playlists' || src.includes('playlist') || src.includes('mix')) {
    return { label: 'Playlists', cls: 'sig-shuffle' };
  }
  if (cat === 'sync' || src.includes('listenbrainz')) {
    return { label: 'ListenBrainz', cls: 'sig-neutral' };
  }
  if (cat === 'servers' || src.includes('plugin') || src.includes('server')) {
    return { label: 'Server', cls: 'sig-neutral' };
  }
  if (cat === 'queue') {
    return { label: 'Smart Queue', cls: 'sig-queue' };
  }
  if (src.includes('similar') || cat === 'recommendations') {
    return { label: 'Similar Radio', cls: 'sig-audiomuse' };
  }
  return { label: ev?.source || 'Web UI', cls: 'sig-neutral' };
}

function dedupeActivityTracks(tracks) {
  if (!Array.isArray(tracks) || tracks.length === 0) return [];
  const priority = {
    downloaded: 7,
    downloading: 6,
    queued: 5,
    injected: 4,
    in_library: 3,
    recommended: 2,
    failed: 1,
  };
  const byKey = new Map();
  for (const tr of tracks) {
    const key = `${String(tr.artist || '').trim().toLowerCase()}|${String(tr.title || '').trim().toLowerCase()}`;
    const prev = byKey.get(key);
    const curRank = priority[tr.status] || 0;
    const prevRank = prev ? (priority[prev.status] || 0) : -1;
    if (!prev || curRank >= prevRank) {
      byKey.set(key, tr);
    }
  }
  return [...byKey.values()];
}

function renderLiveActivityDownloads(act) {
  const host = $('act-live-downloads');
  const list = $('act-live-downloads-list');
  const meta = $('act-live-downloads-meta');
  if (!host || !list) return;
  const activeItems = (act?.items || []).filter((i) => i.status === 'downloading' || i.status === 'queued');
  if (!act?.configured || activeItems.length === 0) {
    host.hidden = true;
    return;
  }
  host.hidden = false;
  if (meta) {
    meta.textContent = `${act.downloadingCount || 0} downloading, ${act.queuedCount || 0} queued`;
  }
  list.innerHTML = '';
  for (const item of activeItems.slice(0, 10)) {
    const row = el('div', 'dl-row');
    const main = el('div', 'dl-main');
    main.appendChild(el('strong', '', `${item.artist || 'Unknown'} - ${item.title || 'Untitled'}`));
    main.appendChild(el('span', '', item.status === 'downloading' ? 'Downloading via MelodyBridge' : 'Waiting in download queue'));
    row.appendChild(main);

    const pct = Math.max(0, Math.min(100, Math.round(Number(item.progressPercent) || 0)));
    const barWrap = el('div', 'dl-bar-wrap');
    const track = el('div', 'dl-bar-track');
    const step = Math.max(10, Math.min(100, Math.round(pct / 10) * 10 || 10));
    track.appendChild(el('div', `dl-bar-fill w-${step}`));
    barWrap.appendChild(track);
    barWrap.appendChild(el('span', 'subtle', `${pct}%`));
    row.appendChild(barWrap);
    list.appendChild(row);
  }
}

function getActivityEventKey(ev, idx) {
  return String(ev.id || `${ev.createdAt || ''}-${ev.summary || ''}-${idx}`);
}

function renderActivityCards(container, items, { compact = false } = {}) {
  if (!container) return;
  container.innerHTML = '';
  if (!Array.isArray(items) || items.length === 0) {
    container.appendChild(el('p', 'empty-state', compact ? 'No recent activity recorded yet.' : 'No matching activity entries yet.'));
    return;
  }

  const statusLabels = {
    in_library: 'In library',
    queued: 'Queued',
    downloading: 'Downloading',
    downloaded: 'Downloaded',
    recommended: 'Discovery',
    injected: 'Added to queue',
    failed: 'Failed',
  };

  items.forEach((ev, idx) => {
    const srcInfo = classifyActivitySource(ev);
    const key = getActivityEventKey(ev, idx);
    const statusPillClass = ev.status === 'error'
      ? 'pill-err'
      : ev.status === 'warn' || ev.status === 'skipped'
        ? 'pill-warn'
        : 'pill-ok';

    const row = el('div', 'act-row');
    const trigger = el('button', 'act-trigger');
    trigger.type = 'button';

    const sourceCell = el('span', 'act-source-cell');
    sourceCell.appendChild(el('span', `sig ${srcInfo.cls}`, srcInfo.label));
    trigger.appendChild(sourceCell);

    const summaryEl = el('span', 'act-summary', ev.summary || ev.category || 'Activity event');
    summaryEl.title = ev.summary || ev.category || '';
    trigger.appendChild(summaryEl);
    trigger.appendChild(el('span', 'act-client', ev.clientName || ev.source || ''));
    trigger.appendChild(el('span', `pill ${statusPillClass} act-status-pill`, ev.status || 'ok'));
    trigger.appendChild(el('span', 'act-time', formatRelativeTime(ev.createdAt)));

    if (compact) {
      trigger.addEventListener('click', () => {
        state.expandedActivityIds.add(key);
        setView('activity');
      });
      row.appendChild(trigger);
      container.appendChild(row);
      return;
    }

    const detail = el('div', 'act-detail');
    const isExpanded = state.expandedActivityIds.has(key);
    detail.hidden = !isExpanded;
    trigger.setAttribute('aria-expanded', String(isExpanded));
    trigger.addEventListener('click', () => {
      const next = detail.hidden;
      detail.hidden = !next;
      trigger.setAttribute('aria-expanded', String(next));
      if (next) state.expandedActivityIds.add(key);
      else state.expandedActivityIds.delete(key);
    });

    if (ev.clientName || ev.source) {
      const metaLine = el('div', 'btn-group');
      if (ev.clientName) metaLine.appendChild(el('span', 'pill pill-info', ev.clientName));
      if (ev.source) metaLine.appendChild(el('span', 'pill pill-muted', ev.source));
      if (ev.category) metaLine.appendChild(el('span', 'pill pill-muted', ev.category));
      detail.appendChild(metaLine);
    }

    if (ev.decision) {
      detail.appendChild(el('div', 'act-decision', ev.decision));
    }
    if (ev.reason) {
      detail.appendChild(el('p', 'act-reason', ev.reason));
    }

    const dedupedTracks = dedupeActivityTracks(ev.tracks);
    if (dedupedTracks.length > 0) {
      const showAll = state.expandedTrackLists.has(key);
      const visibleTracks = showAll ? dedupedTracks : dedupedTracks.slice(0, 12);
      if (dedupedTracks.length > 12) {
        const head = el('div', 'act-tracks-head');
        head.appendChild(el('span', '', showAll
          ? `Showing all ${dedupedTracks.length} tracks`
          : `Showing ${visibleTracks.length} of ${dedupedTracks.length} tracks`));
        const moreBtn = el('button', 'btn btn-ghost btn-sm', showAll ? 'Show fewer' : `Show all ${dedupedTracks.length} tracks`);
        moreBtn.type = 'button';
        moreBtn.addEventListener('click', () => {
          if (state.expandedTrackLists.has(key)) state.expandedTrackLists.delete(key);
          else state.expandedTrackLists.add(key);
          refreshActivityView();
        });
        head.appendChild(moreBtn);
        detail.appendChild(head);
      }
      const tracksWrap = el('div', 'act-tracks-grid');
      for (const tr of visibleTracks) {
        const fullLabel = `${tr.artist} - ${tr.title}`;
        const chip = el('div', 'act-track-chip');
        const nameEl = el('span', 'act-track-name', fullLabel);
        nameEl.title = fullLabel;
        chip.appendChild(nameEl);
        const stClass = tr.status === 'failed' ? 'pill-err'
          : tr.status === 'queued' || tr.status === 'downloading' ? 'pill-warn'
            : tr.status === 'downloaded' || tr.status === 'in_library' || tr.status === 'injected' ? 'pill-ok'
              : 'pill-muted';
        chip.appendChild(el('span', `pill ${stClass}`, statusLabels[tr.status] || tr.status));
        tracksWrap.appendChild(chip);
      }
      detail.appendChild(tracksWrap);
    }

    if (state.activityDevMode && ev.rawJson) {
      const details = el('details', 'activity-raw-box');
      details.appendChild(el('summary', '', 'Raw request JSON'));
      let formatted = ev.rawJson;
      try { formatted = JSON.stringify(JSON.parse(ev.rawJson), null, 2); } catch {}
      details.appendChild(el('pre', 'activity-raw-pre', formatted));
      detail.appendChild(details);
    }

    row.appendChild(trigger);
    row.appendChild(detail);
    container.appendChild(row);
  });
}

async function refreshOverviewActivityPreview() {
  const box = $('ov-recent-activity');
  if (!box) return;
  try {
    const items = await api.activity({ limit: 6 });
    state.recentActivityItems = Array.isArray(items) ? items : [];
    renderActivityCards(box, state.recentActivityItems, { compact: true });
    renderOverviewNowPlaying();
  } catch {
    // Ignore transient errors.
  }
}

async function refreshActivityView() {
  const list = $('act-events-list');
  if (!list) return;
  try {
    const items = await api.activity({
      category: state.activityCategory,
      q: state.activitySearch,
      limit: 120,
    });
    renderActivityCards(list, items, { compact: false });
  } catch (err) {
    list.innerHTML = '';
    list.appendChild(el('p', 'empty-state', err.message || 'Could not load activity.'));
  }
  if (isMelodyBridgeConfigured()) {
    try {
      state.activity = await api.activityDownloads();
      renderLiveActivityDownloads(state.activity);
    } catch {
      renderLiveActivityDownloads(null);
    }
  } else {
    renderLiveActivityDownloads(null);
  }
}

async function copyText(text, label = 'Copied to clipboard') {
  try {
    await navigator.clipboard.writeText(text);
    showToast(label, 'ok');
  } catch {
    showToast('Copy failed. Select the text manually.', 'warn');
  }
}

function renderTopStatusPill() {
  const pill = $('nav-status-pill');
  if (!pill) return;
  const status = state.status;
  if (!status) {
    pill.textContent = 'Checking status...';
    pill.className = 'status-pill';
    return;
  }
  if (!status.modelReady) {
    pill.textContent = 'Model setup needed';
    pill.className = 'status-pill is-warn';
    return;
  }
  const servers = status.servers || [];
  const connected = servers.filter((s) => s.isConnected);
  const labelServers = connected.length > 0
    ? `${connected.length} server${connected.length === 1 ? '' : 's'} live`
    : (servers.length > 0
      ? `${servers.length} server${servers.length === 1 ? '' : 's'} synced`
      : 'No server synced');
  pill.textContent = `${(status.activeTier || 'lite').toUpperCase()} ready · ${labelServers}`;
  pill.className = `status-pill ${connected.length > 0 ? 'is-ok' : 'is-ready'}`;
}

function renderOverviewStatusCards() {
  const status = state.status;
  const settings = state.settings;
  const modelReady = Boolean(status?.modelReady);
  const modelInfo = status?.model;
  const trackCount = modelInfo?.trackCount ?? modelInfo?.tracks ?? 0;

  if ($('ov-model-badge')) {
    $('ov-model-badge').textContent = modelReady ? 'Ready' : 'Setup';
    $('ov-model-badge').className = `pill ${modelReady ? 'pill-ok' : 'pill-warn'}`;
  }
  if ($('ov-model-title')) {
    $('ov-model-title').textContent = modelReady
      ? `${(status?.activeTier || 'lite').toUpperCase()} bundle active`
      : 'Model not installed';
  }
  if ($('ov-model-meta')) {
    $('ov-model-meta').textContent = modelReady
      ? `${formatNumber(trackCount)} tracks indexed for local discovery.`
      : 'Open Setup guide to install the Lite or Deep bundle.';
  }

  const servers = status?.servers || [];
  const primary = servers[0];
  const anyConnected = servers.some((s) => s.isConnected);
  if ($('ov-plugins-badge')) {
    $('ov-plugins-badge').textContent = servers.length > 0
      ? (anyConnected ? `${servers.length} live` : `${servers.length} synced`)
      : 'Waiting';
    $('ov-plugins-badge').className = `pill ${servers.length > 0 ? (anyConnected ? 'pill-ok' : 'pill-warn') : 'pill-muted'}`;
  }
  if (servers.length > 0 && primary) {
    const serverType = primary.serverType === 'navidrome' ? 'Navidrome' : 'Jellyfin';
    const synced = primary.syncedTracks ?? primary.syncedTrackCount ?? 0;
    if ($('ov-plugins-title')) {
      $('ov-plugins-title').textContent = `Connected: ${primary.serverName} (${serverType} · ${formatNumber(synced)} tracks)`;
    }
    if ($('ov-plugins-meta')) {
      const extra = servers.length > 1 ? ` · +${servers.length - 1} more` : '';
      $('ov-plugins-meta').textContent = `Last seen ${formatRelativeTime(primary.lastSeenAt)} · ${formatNumber(primary.playlistCount || 0)} playlists synced${extra}.`;
    }
  } else {
    if ($('ov-plugins-title')) $('ov-plugins-title').textContent = 'Waiting for first plugin heartbeat...';
    if ($('ov-plugins-meta')) {
      $('ov-plugins-meta').textContent = 'Auto-checking every 5s. Copy the Hub URL in Setup or Settings > Server Plugins.';
    }
  }

  const mbConfigured = isMelodyBridgeConfigured();
  const mb = status?.melodyBridge;
  if ($('ov-mb-badge')) {
    if (!mbConfigured) {
      $('ov-mb-badge').textContent = 'Recommended';
      $('ov-mb-badge').className = 'pill pill-info';
    } else if (mb?.reachable) {
      $('ov-mb-badge').textContent = 'Connected';
      $('ov-mb-badge').className = 'pill pill-ok';
    } else {
      $('ov-mb-badge').textContent = 'Offline';
      $('ov-mb-badge').className = 'pill pill-err';
    }
  }
  if ($('ov-mb-title')) {
    if (!mbConfigured) {
      $('ov-mb-title').textContent = 'MelodyBridge';
    } else if (mb?.reachable) {
      $('ov-mb-title').textContent = 'MelodyBridge';
    } else {
      $('ov-mb-title').textContent = 'MelodyBridge unreachable';
    }
  }
  if ($('ov-mb-meta')) {
    if (!mbConfigured) {
      $('ov-mb-meta').textContent = 'Download new discoveries straight into your library.';
    } else if (mb?.reachable) {
      $('ov-mb-meta').textContent = `Saves to "${settings?.downloadTargetPlaylist || 'downloads'}" for instant playback.`;
    } else {
      $('ov-mb-meta').textContent = mb?.message || 'Check your URL in Settings > MelodyBridge.';
    }
  }
}

function renderOverviewFeatures() {
  const s = state.settings;
  if (!s) return;

  if ($('ov-toggle-smart-queue')) $('ov-toggle-smart-queue').checked = Boolean(s.smartQueueEnabled);
  if ($('ov-smart-queue-summary')) {
    $('ov-smart-queue-summary').textContent = s.smartQueueEnabled
      ? `Active · Adds ${s.smartQueueBatchSize} tracks when <=1 left (at ${s.smartQueueTriggerPercent}% of last song · ${s.smartQueueFamiliarityMix}% familiar)`
      : 'Off · Toggle on to add songs near the end of Jellyfin playback';
  }

  if ($('ov-toggle-smart-shuffle')) $('ov-toggle-smart-shuffle').checked = Boolean(s.smartShuffleLiveEnabled);
  if ($('ov-smart-shuffle-summary')) {
    $('ov-smart-shuffle-summary').textContent = s.smartShuffleLiveEnabled
      ? `Live on · Inserts 1 recommendation every ${s.smartShuffleInsertEvery} tracks (${s.smartShuffleFamiliarityMix}% familiar)`
      : 'Live off · Or build Smart Shuffle playlist copies in Playlists';
  }

  if ($('ov-toggle-personalization')) $('ov-toggle-personalization').checked = Boolean(s.personalizationEnabled);
  if ($('ov-reranking-summary')) {
    $('ov-reranking-summary').textContent = s.personalizationEnabled
      ? `Active · ${s.rerankerPreset || 'balanced'} · Familiarity Mix ${s.familiarityMix ?? 60}%`
      : 'Paused · Using acoustic and tag similarity only';
  }

  const radioPause = state.status?.clientRadioPause;
  const pauseText = radioPause?.active
    ? `Temporarily paused while ${radioPause.label || 'client radio mode'} is active.`
    : '';
  const sqPauseEl = $('ov-smart-queue-pause-note');
  if (sqPauseEl) {
    sqPauseEl.hidden = !pauseText || !s.smartQueueEnabled;
    sqPauseEl.textContent = pauseText;
  }
  const ssPauseEl = $('ov-smart-shuffle-pause-note');
  if (ssPauseEl) {
    ssPauseEl.hidden = !pauseText || !s.smartShuffleLiveEnabled;
    ssPauseEl.textContent = pauseText;
  }

  const mbConfigured = isMelodyBridgeConfigured();
  const autoDlToggle = $('ov-toggle-auto-prefetch');
  const autoDlSummary = $('ov-autodownload-summary');
  if (autoDlToggle) {
    autoDlToggle.checked = mbConfigured && Boolean(s.autoPrefetchMissing);
    autoDlToggle.disabled = !mbConfigured;
  }
  if (autoDlSummary) {
    const usedBytes = Number(state.mbDownloads?.usedBytes);
    const hasUsage = Number.isFinite(usedBytes) && usedBytes >= 0 && state.mbDownloads?.usedBytes != null;
    const usedGb = hasUsage ? (usedBytes / (1024 * 1024 * 1024)).toFixed(1) : null;
    const maxGb = state.mbDownloads?.maxGb;
    const budgetPart = maxGb != null
      ? (Number(maxGb) === 0
        ? (usedGb !== null ? ` · ${usedGb} GB used (no cap)` : ' · no size cap')
        : (usedGb !== null ? ` · ${usedGb} / ${maxGb} GB (FIFO)` : ` · ${maxGb} GB cap (FIFO)`))
      : '';
    if (!mbConfigured) {
      autoDlSummary.textContent = 'Connect MelodyBridge to enable auto-downloads.';
    } else if (s.autoPrefetchMissing) {
      autoDlSummary.textContent = `Active · Up to ${s.autoPrefetchDailyLimit ?? 20} tracks/day${budgetPart} -> "${s.downloadTargetPlaylist || 'downloads'}"`;
    } else {
      autoDlSummary.textContent = `Manual only${budgetPart} · Click Download on missing tracks whenever you want them.`;
    }
    const usageNote = $('ov-mb-budget-note');
    if (usageNote) {
      const prefix = usedGb !== null
        ? `Currently using ${usedGb} GB${Number(maxGb) > 0 ? ` of ${maxGb} GB` : ''}${state.mbDownloads?.trackCount != null ? ` (${state.mbDownloads.trackCount} track(s))` : ''}. `
        : '';
      usageNote.textContent = `${prefix}When full, MelodyBridge removes the oldest unliked previews first (FIFO) instead of pausing new prefetches. Hearting a track in Jellyfin or Finamp saves it to Liked Songs and protects it from cleanup.`;
    }
    const setUsage = $('set-mb-budget-usage');
    if (setUsage) {
      if (usedGb !== null) {
        setUsage.hidden = false;
        setUsage.textContent = `Current Downloads usage: ${usedGb} GB${Number(maxGb) > 0 ? ` / ${maxGb} GB budget` : ' (no size cap)'}${state.mbDownloads?.trackCount != null ? ` across ${state.mbDownloads.trackCount} track(s)` : ''}.`;
      } else {
        setUsage.hidden = true;
      }
    }
  }

  const a = state.automation?.config;
  if (a) {
    if ($('ov-dw-schedule-label')) {
      $('ov-dw-schedule-label').textContent = a.discoverWeeklyEnabled
        ? `On · ${a.discoverWeeklyDay}s at ${a.discoverWeeklyTime}`
        : `Off · ${a.discoverWeeklyDay || 'Monday'}s at ${a.discoverWeeklyTime || '06:00'}`;
    }
    if ($('ov-dm-schedule-label')) {
      $('ov-dm-schedule-label').textContent = a.dailyMixesEnabled
        ? `On · Daily at ${a.dailyMixesTime}`
        : `Off · Daily at ${a.dailyMixesTime || '05:00'}`;
    }
  }
}

function renderPreflightWarnings() {
  const host = $('ov-preflight-warnings');
  if (!host) return;
  const warnings = state.status?.warnings || [];
  host.innerHTML = '';
  if (warnings.length === 0) {
    host.hidden = true;
    return;
  }
  host.hidden = false;
  for (const w of warnings) {
    const cls = w.severity === 'error' ? 'diag-banner is-err' : 'diag-banner';
    host.appendChild(el('div', cls, w.message));
  }
}

function renderActivityStrip() {
  const bar = $('ov-activity-bar');
  if (!bar) return;
  const act = state.activity;
  if (!act || !act.configured) {
    bar.hidden = true;
    return;
  }

  const warnings = act.warnings || [];
  const items = act.items || [];
  const hasVisibleWork = act.activeCount > 0
    || act.waitingForLibraryCount > 0
    || act.missingInLibraryCount > 0
    || act.failedCount > 0
    || warnings.length > 0;

  if (!hasVisibleWork) {
    bar.hidden = true;
    return;
  }
  bar.hidden = false;

  const titleNode = $('ov-activity-title');
  const metaNode = $('ov-activity-meta');
  const pillNode = $('ov-activity-pill');
  const progWrap = $('ov-activity-progress-wrap');
  const progFill = $('ov-activity-progress-fill');
  const warnHost = $('ov-activity-warnings');

  if (act.activeCount > 0) {
    if (titleNode) titleNode.textContent = `MelodyBridge Downloads (${act.activeCount} active)`;
    const activeItems = items.filter((i) => i.status === 'downloading' || i.status === 'queued');
    const avgPct = activeItems.length > 0
      ? Math.round(activeItems.reduce((sum, i) => sum + (Number(i.progressPercent) || 0), 0) / activeItems.length)
      : 0;
    const first = activeItems[0];
    if (metaNode) {
      metaNode.textContent = first
        ? `${first.artist} - ${first.title}${activeItems.length > 1 ? ` (+${activeItems.length - 1} queued)` : ''}`
        : `${act.downloadingCount} downloading · ${act.queuedCount} queued`;
    }
    if (pillNode) {
      pillNode.textContent = `${avgPct}%`;
      pillNode.className = 'pill pill-accent';
    }
    if (progWrap) progWrap.hidden = false;
    if (progFill) {
      const step = Math.max(10, Math.min(100, Math.round(avgPct / 10) * 10 || 10));
      progFill.className = `progress-fill w-${step}`;
    }
  } else if (act.waitingForLibraryCount > 0) {
    if (titleNode) titleNode.textContent = 'Waiting for media server scan';
    if (metaNode) metaNode.textContent = `${act.waitingForLibraryCount} downloaded track(s) waiting to appear in Jellyfin or Navidrome.`;
    if (pillNode) {
      pillNode.textContent = 'Scanning';
      pillNode.className = 'pill pill-warn';
    }
    if (progWrap) progWrap.hidden = true;
  } else {
    if (titleNode) titleNode.textContent = 'MelodyBridge Download Diagnostics';
    if (metaNode) metaNode.textContent = `${act.completedCount} completed · ${act.failedCount} failed`;
    if (pillNode) {
      pillNode.textContent = warnings.some((w) => w.severity === 'error') ? 'Attention' : 'Notice';
      pillNode.className = `pill ${warnings.some((w) => w.severity === 'error') ? 'pill-err' : 'pill-warn'}`;
    }
    if (progWrap) progWrap.hidden = true;
  }

  if (warnHost) {
    warnHost.innerHTML = '';
    warnHost.hidden = warnings.length === 0;
    for (const w of warnings) {
      const cls = w.severity === 'error' ? 'diag-banner is-err' : 'diag-banner';
      warnHost.appendChild(el('div', cls, w.message));
    }
  }
}

function renderOverviewNowPlaying() {
  const s = state.settings;
  const live = state.status?.nowPlaying || null;
  const recent = state.taste?.recent?.[0] || null;
  const ctxNode = $('ov-now-context');
  const titleNode = $('ov-now-title');
  const artistNode = $('ov-now-artist');
  const radioBtn = $('ov-now-radio-btn');
  const artImg = $('ov-now-artwork');
  const artFallback = $('ov-now-artwork-fallback');

  const setArtwork = (url) => {
    if (!artImg || !artFallback) return;
    if (url) {
      if (artImg.getAttribute('src') !== url) {
        artImg.setAttribute('src', url);
      }
      artImg.hidden = false;
      artFallback.hidden = true;
    } else {
      artImg.hidden = true;
      artFallback.hidden = false;
    }
  };

  if (live && (live.title || live.artist)) {
    const client = live.clientName ? ` on ${live.clientName}` : '';
    const stateLabel = live.isPaused ? 'Paused' : 'Now playing';
    if (ctxNode) ctxNode.textContent = `${stateLabel}${client}`;
    if (titleNode) titleNode.textContent = live.title || 'Untitled track';
    const subParts = [live.artist || 'Unknown artist'];
    if (live.album) subParts.push(live.album);
    if (artistNode) artistNode.textContent = subParts.join(' · ');
    setArtwork(live.artworkUrl || null);
    if (radioBtn) {
      radioBtn.hidden = false;
      radioBtn.dataset.seedArtist = live.artist || '';
      radioBtn.dataset.seedTitle = live.title || '';
      radioBtn.dataset.seedTrackId = live.trackId != null ? String(live.trackId) : '';
    }
  } else if (recent && (recent.title || recent.artist)) {
    const src = recent.source ? `via ${recent.source}` : '';
    const ago = formatRelativeTime(recent.startedAt);
    if (ctxNode) ctxNode.textContent = `Last played ${ago}${src ? ` ${src}` : ''}`;
    if (titleNode) titleNode.textContent = recent.title || 'Untitled track';
    if (artistNode) artistNode.textContent = recent.artist || 'Unknown artist';
    setArtwork(null);
    if (radioBtn) {
      radioBtn.hidden = false;
      radioBtn.dataset.seedArtist = recent.artist || '';
      radioBtn.dataset.seedTitle = recent.title || '';
      radioBtn.dataset.seedTrackId = recent.trackId != null ? String(recent.trackId) : '';
    }
  } else {
    const servers = state.status?.servers || [];
    const connected = servers.some((srv) => srv.isConnected);
    if (ctxNode) ctxNode.textContent = connected ? 'Connected and listening' : 'Ready to listen';
    if (titleNode) titleNode.textContent = connected ? 'Waiting for playback' : 'No track played yet';
    if (artistNode) {
      artistNode.textContent = connected
        ? 'Play a song in Jellyfin, Finamp, or Navidrome, or launch Song Radio below.'
        : 'Connect a server plugin or search a song below to start exploring.';
    }
    setArtwork(null);
    if (radioBtn) radioBtn.hidden = true;
  }

  const sigQueue = $('ov-sig-queue');
  const radioPause = state.status?.clientRadioPause;
  if (sigQueue) {
    const on = Boolean(s?.smartQueueEnabled);
    if (on && radioPause?.active) {
      sigQueue.textContent = 'Smart Queue paused (client radio)';
      sigQueue.className = 'sig sig-warn';
    } else {
      sigQueue.textContent = on ? `Smart Queue on (${s.smartQueueTriggerPercent ?? 50}%)` : 'Smart Queue off';
      sigQueue.className = `sig ${on ? 'sig-queue' : 'sig-neutral'}`;
    }
  }

  const sigAudio = $('ov-sig-audiomuse');
  if (sigAudio) {
    const recentAudioMuse = Boolean(radioPause?.active)
      || (state.recentActivityItems || []).some((ev) => {
        const lbl = classifyActivitySource(ev).label;
        return lbl === 'AudioMuse' || lbl === 'Finamp Similar' || lbl === 'Finamp Continuous';
      });
    const servers = state.status?.servers || [];
    const hasServer = servers.some((srv) => srv.isConnected);
    sigAudio.textContent = radioPause?.active
      ? (radioPause.label || 'Client radio active')
      : recentAudioMuse
        ? 'AudioMuse / Finamp active'
        : hasServer
          ? 'AudioMuse ready'
          : 'AudioMuse waiting for plugin';
    sigAudio.className = `sig ${(recentAudioMuse || hasServer) ? 'sig-audiomuse' : 'sig-neutral'}`;
  }

  const sigShuffle = $('ov-sig-shuffle');
  if (sigShuffle) {
    const on = Boolean(s?.smartShuffleLiveEnabled);
    if (on && radioPause?.active) {
      sigShuffle.textContent = 'Live Shuffle paused (client radio)';
      sigShuffle.className = 'sig sig-warn';
    } else {
      sigShuffle.textContent = on ? `Live Shuffle every ${s.smartShuffleInsertEvery ?? 3}` : 'Live Shuffle off';
      sigShuffle.className = `sig ${on ? 'sig-shuffle' : 'sig-neutral'}`;
    }
  }
}

function renderOverviewStats() {
  const t = state.taste;
  if ($('ov-plays-count')) $('ov-plays-count').textContent = formatNumber(t?.totalEvents ?? 0);
  if ($('ov-library-count')) $('ov-library-count').textContent = formatNumber(t?.libraryTracks ?? 0);
  if ($('ov-feedback-count')) $('ov-feedback-count').textContent = formatNumber((t?.lessLike || []).length);

  renderOverviewNowPlaying();

  const list = $('ov-recent-list');
  if (!list) return;
  list.innerHTML = '';
  const recent = (t?.recent || []).slice(0, 6);
  if (recent.length === 0) {
    list.appendChild(el('p', 'empty-state', 'No playback events synced yet.'));
    return;
  }
  for (const ev of recent) {
    const row = el('div', 'act-row');
    const inner = el('div', 'act-trigger');
    const srcCell = el('span', 'act-source-cell');
    srcCell.appendChild(el('span', 'sig sig-neutral', ev.eventType || 'play'));
    inner.appendChild(srcCell);
    inner.appendChild(el('span', 'act-summary', `${ev.artist || 'Unknown'} - ${ev.title || 'Untitled'}`));
    inner.appendChild(el('span', 'act-client', ev.source || ''));
    inner.appendChild(el('span', 'pill pill-muted act-status-pill', 'played'));
    inner.appendChild(el('span', 'act-time', formatRelativeTime(ev.startedAt)));
    row.appendChild(inner);
    list.appendChild(row);
  }
}

async function refreshOverview() {
  renderOverviewStatusCards();
  renderOverviewFeatures();
  renderOverviewStats();

  if (isMelodyBridgeConfigured()) {
    try {
      state.activity = await api.activityDownloads();
      renderActivityStrip();
    } catch {
      state.activity = null;
      renderActivityStrip();
    }
  } else {
    state.activity = { configured: false, warnings: [] };
    renderActivityStrip();
  }
}

async function saveQuickSettings(patch, toastMsg = 'Settings saved.') {
  if (!state.settings) return;
  const next = { ...state.settings, ...patch };
  try {
    state.settings = await api.saveSettings(next);
    syncSettingsForms();
    renderOverviewFeatures();
    renderOverviewNowPlaying();
    if (toastMsg) showToast(toastMsg, 'ok', 2400);
  } catch (err) {
    showToast(err.message || 'Could not update setting.', 'err');
    renderOverviewFeatures();
  }
}

function wireSearchBox(inputId, resultsId, onPick) {
  const input = $(inputId);
  const results = $(resultsId);
  if (!input || !results) return;

  let timer = null;
  input.addEventListener('input', () => {
    window.clearTimeout(timer);
    const q = input.value.trim();
    if (q.length < 2) {
      results.hidden = true;
      results.innerHTML = '';
      return;
    }
    timer = window.setTimeout(async () => {
      try {
        const res = await api.search(q, 8);
        const items = Array.isArray(res) ? res : (res?.items || res?.tracks || []);
        results.innerHTML = '';
        if (items.length === 0) {
          results.hidden = false;
          results.appendChild(el('div', 'search-empty', 'No matching tracks found in catalog.'));
          return;
        }
        results.hidden = false;
        for (const item of items) {
          const btn = el('button', 'search-hit');
          btn.type = 'button';
          btn.appendChild(el('strong', '', `${item.artistName} - ${item.title}`));
          btn.appendChild(
            el('span', 'subtle', `${item.releaseYear || 'n/a'}${item.tags ? ` · ${item.tags.split(',')[0]}` : ''}`),
          );
          btn.addEventListener('click', () => {
            results.hidden = true;
            onPick(item);
          });
          results.appendChild(btn);
        }
      } catch (err) {
        results.hidden = false;
        results.innerHTML = '';
        results.appendChild(el('div', 'search-empty', err.message || 'Search failed.'));
      }
    }, 180);
  });

  document.addEventListener('click', (e) => {
    if (!results.contains(e.target) && e.target !== input) {
      results.hidden = true;
    }
  });
}

function selectRadioSeed(track) {
  state.selectedSeed = track;
  const pill = $('radio-seed-pill');
  const artist = track?.artistName || track?.artist || '';
  const title = track?.title || '';
  if (pill) {
    pill.hidden = !track;
    pill.textContent = track ? `Seed: ${artist} - ${title}` : '';
  }
  const input = $('radio-search');
  if (input && track) {
    input.value = `${artist} - ${title}`;
  }
  const runBtn = $('radio-run-btn');
  if (runBtn) runBtn.disabled = !track;
}

function createTrackActionRow(item, opts = {}) {
  const row = el('div', 'track-row');
  const main = el('div', 'track-main');

  const artistName = item.artistName || item.artist || 'Unknown';
  const titleLine = el('div', 'track-title-line');
  titleLine.appendChild(el('strong', 'track-title', `${artistName} - ${item.title || 'Untitled'}`));

  const inLib = Boolean(item.inLibrary);
  titleLine.appendChild(
    el('span', `pill ${inLib ? 'pill-ok' : 'pill-muted'}`, inLib ? 'In library' : 'Discovery'),
  );
  titleLine.appendChild(el('span', 'pill pill-score', scoreLabel(item)));
  main.appendChild(titleLine);

  const metaParts = [];
  if (item.reason) metaParts.push(item.reason);
  if (item.releaseYear) metaParts.push(String(item.releaseYear));
  if (item.tags) metaParts.push(item.tags.split(',').slice(0, 2).join(', '));
  main.appendChild(el('div', 'track-sub subtle', metaParts.join(' · ') || 'Similar profile'));
  row.appendChild(main);

  const actions = el('div', 'track-actions');

  if (item.trackId != null) {
    const radioBtn = el('button', 'btn btn-ghost btn-sm', 'Radio');
    radioBtn.type = 'button';
    radioBtn.title = 'Build Song Radio from this track';
    radioBtn.addEventListener('click', () => {
      setView('explore');
      setExploreTab('radio');
      selectRadioSeed({
        trackId: item.trackId,
        artistName,
        title: item.title,
      });
      runRadio();
    });
    actions.appendChild(radioBtn);
  }

  if (!inLib && isMelodyBridgeConfigured()) {
    const dlBtn = el('button', 'btn btn-secondary btn-sm', 'Download');
    dlBtn.type = 'button';
    dlBtn.addEventListener('click', async () => {
      dlBtn.disabled = true;
      dlBtn.textContent = 'Queuing...';
      try {
        await api.enqueueDownload({
          trackId: item.trackId,
          artist: artistName,
          title: item.title,
          mbid: item.recordingMbid,
          isrc: item.isrc,
          format: state.settings?.downloadFormat || 'default',
          target: state.settings?.downloadTarget || 'discovery',
          targetPlaylist: state.settings?.downloadTargetPlaylist || 'downloads',
        });
        dlBtn.textContent = 'Queued';
        showToast(`Queued "${item.title}" for download.`, 'ok');
      } catch (err) {
        dlBtn.disabled = false;
        dlBtn.textContent = 'Download';
        showToast(err.message || 'Download request failed.', 'err');
      }
    });
    actions.appendChild(dlBtn);
  }

  if (item.trackId != null) {
    const lessBtn = el('button', 'btn btn-ghost btn-sm', 'Less like this');
    lessBtn.type = 'button';
    lessBtn.addEventListener('click', async () => {
      try {
        const saved = await api.feedback({
          trackId: item.trackId,
          recordingMbid: item.recordingMbid || null,
          action: 'less_like_this',
        });
        row.classList.add('is-muted');
        lessBtn.disabled = true;
        lessBtn.textContent = 'Muted';
        showToast(
          `Muted "${item.title}".`,
          'info',
          6000,
          saved?.id != null ? 'Undo' : null,
          async () => {
            await api.deleteFeedback(saved.id);
            row.classList.remove('is-muted');
            lessBtn.disabled = false;
            lessBtn.textContent = 'Less like this';
            showToast(`Restored "${item.title}".`, 'ok', 2200);
          },
        );
      } catch (err) {
        showToast(err.message || 'Could not mute track.', 'err');
      }
    });
    actions.appendChild(lessBtn);
  }

  if (opts.onMuteArtist !== false && item.artistId != null) {
    const muteArtistBtn = el('button', 'btn btn-ghost btn-sm', 'Mute artist');
    muteArtistBtn.type = 'button';
    muteArtistBtn.addEventListener('click', async () => {
      try {
        const saved = await api.feedback({
          artistId: item.artistId,
          action: 'artist_mute',
        });
        showToast(
          `Muted artist ${artistName}.`,
          'info',
          6000,
          saved?.id != null ? 'Undo' : null,
          async () => {
            await api.deleteFeedback(saved.id);
            if (opts.afterFeedback) opts.afterFeedback();
          },
        );
        if (opts.afterFeedback) opts.afterFeedback();
      } catch (err) {
        showToast(err.message || 'Could not mute artist.', 'err');
      }
    });
    actions.appendChild(muteArtistBtn);
  }

  row.appendChild(actions);
  return row;
}

async function runRadio() {
  if (!state.selectedSeed) {
    showToast('Pick a seed track first.', 'warn');
    return;
  }
  const runBtn = $('radio-run-btn');
  if (runBtn) {
    runBtn.disabled = true;
    runBtn.textContent = 'Building...';
  }
  const serverId = state.status?.servers?.[0]?.serverId || null;
  const familiarityMix = Number($('radio-familiarity')?.value ?? 50);
  const includeMissing = $('radio-include-missing')?.checked ?? true;
  const genreFilter = $('radio-genre')?.value?.trim() || null;

  try {
    const res = await api.recommendSimilar({
      serverId,
      seedTrackId: state.selectedSeed.trackId,
      familiarityMix,
      includeMissing,
      libraryOnly: !includeMissing,
      genreFilter,
      limit: 25,
      usePersonalization: state.settings?.personalizationEnabled ?? true,
    });
    state.radioResponse = res;
    renderRadioResults(res);
  } catch (err) {
    setBanner($('radio-warnings'), err.message || 'Could not build Song Radio.', 'err');
  } finally {
    if (runBtn) {
      runBtn.disabled = false;
      runBtn.textContent = 'Build Radio';
    }
  }
}

function renderRadioResults(res) {
  const items = res?.items || [];
  if ($('radio-results-heading')) {
    $('radio-results-heading').textContent = state.selectedSeed
      ? `Radio based on "${state.selectedSeed.title}"`
      : 'Radio results';
  }
  if ($('radio-results-meta')) {
    $('radio-results-meta').textContent = `${items.length} tracks · ${res.inLibraryCount ?? 0} in library · ${res.discoveryCount ?? 0} new discoveries · ${res.elapsedMs ?? 0}ms`;
  }
  setBanner($('radio-mix-note'), res.mixNote || '', res.mixNote ? 'info' : '');
  setBanner(
    $('radio-warnings'),
    (res.warnings || []).join(' '),
    (res.warnings || []).length > 0 ? 'warn' : '',
  );

  const host = $('radio-track-list');
  if (!host) return;
  host.innerHTML = '';
  if (items.length === 0) {
    host.appendChild(el('p', 'empty-state', 'No matching tracks found for the current filters.'));
    return;
  }
  for (const item of items) {
    host.appendChild(createTrackActionRow(item, { afterFeedback: () => runRadio() }));
  }
}

function renderPersonalMixCards() {
  const host = $('personal-mix-cards');
  if (!host) return;
  host.innerHTML = '';
  const auto = state.automation;

  for (const card of PERSONAL_MIX_CARDS) {
    const box = el('article', `mix-card${state.activeMixType === card.id ? ' is-active' : ''}`);
    const head = el('div', 'card-header');
    head.appendChild(el('h3', '', card.title));

    const runInfo = auto?.[card.scheduleKey];
    const badgeText = runInfo?.status && runInfo.status !== 'never'
      ? runInfo.status
      : card.defaultSchedule;
    head.appendChild(el('span', 'pill pill-muted', badgeText));
    box.appendChild(head);

    box.appendChild(el('p', 'subtle', card.description));
    const btn = el('button', 'btn btn-primary btn-sm', card.buttonLabel);
    btn.type = 'button';
    btn.addEventListener('click', () => loadPersonalMix(card.id));
    box.appendChild(btn);
    host.appendChild(box);
  }
}

async function loadPersonalMix(type) {
  state.activeMixType = type;
  renderPersonalMixCards();
  const card = $('mix-tracklist-card');
  if (card) card.hidden = false;
  if ($('mix-results-heading')) {
    $('mix-results-heading').textContent = type === 'daily_mix' ? 'Daily Mixes' : 'Discover Weekly';
  }
  if ($('mix-results-meta')) $('mix-results-meta').textContent = 'Generating mix...';

  const serverId = state.status?.servers?.[0]?.serverId || null;
  const fam = state.settings?.familiarityMix ?? 50;
  try {
    const res = await api.recommendMix({
      serverId,
      type,
      limit: 25,
      mixCount: 4,
      tracksPerMix: 12,
      familiarityMix: fam,
    });
    state.activeMixResponse = res;
    state.activeDailyCluster = 0;
    renderMixTracklist();
  } catch (err) {
    setBanner($('mix-warnings'), err.message || 'Could not generate mix.', 'err');
    if ($('mix-results-meta')) $('mix-results-meta').textContent = 'Generation failed.';
  }
}

function renderMixTracklist() {
  const res = state.activeMixResponse;
  if (!res) return;
  const isDaily = res.type === 'daily_mix' && (res.mixes || []).length > 0;
  const tabsHost = $('radio-mix-tabs');
  if (tabsHost) {
    tabsHost.innerHTML = '';
    tabsHost.hidden = !isDaily;
    if (isDaily) {
      res.mixes.forEach((mix, idx) => {
        const b = el('button', `tab-btn${idx === state.activeDailyCluster ? ' is-active' : ''}`, mix.name);
        b.type = 'button';
        b.addEventListener('click', () => {
          state.activeDailyCluster = idx;
          renderMixTracklist();
        });
        tabsHost.appendChild(b);
      });
    }
  }

  const activeItems = isDaily
    ? (res.mixes[state.activeDailyCluster]?.items || [])
    : (res.items || []);

  if ($('mix-results-meta')) {
    const note = res.mixNote ? ` · ${res.mixNote}` : '';
    const inLibCount = isDaily
      ? activeItems.filter((item) => item.inLibrary).length
      : (res.inLibraryCount ?? 0);
    const discoveryCount = isDaily
      ? Math.max(0, activeItems.length - inLibCount)
      : (res.discoveryCount ?? 0);
    $('mix-results-meta').textContent = `${activeItems.length} tracks · Familiarity Mix ${res.familiarityMix ?? 50}% (${inLibCount} in library, ${discoveryCount} discoveries)${note}`;
  }

  setBanner(
    $('mix-warnings'),
    (res.warnings || []).join(' '),
    (res.warnings || []).length > 0 ? 'warn' : '',
  );

  const list = $('mix-track-list');
  if (!list) return;
  list.innerHTML = '';
  if (activeItems.length === 0) {
    list.appendChild(el('p', 'empty-state', 'Not enough taste history or catalog matches yet. Play or import history to populate mixes.'));
    return;
  }
  for (const item of activeItems) {
    list.appendChild(createTrackActionRow(item, {
      afterFeedback: () => loadPersonalMix(state.activeMixType),
    }));
  }
}

async function sendCurrentMixToServer() {
  const servers = state.status?.servers || [];
  if (servers.length === 0) {
    showToast('Connect Jellyfin or Navidrome first before sending mixes to a server.', 'warn');
    return;
  }
  const btn = $('mix-save-playlist-btn');
  if (btn) btn.disabled = true;
  const task = state.activeMixType === 'daily_mix' ? 'daily-mixes' : 'discover-weekly';
  try {
    const res = await api.runAutomation(task);
    showToast(`Queued ${state.activeMixType === 'daily_mix' ? 'Daily Mixes' : 'Discover Weekly'} (${res.trackCount || 0} tracks) for server sync.`, 'ok');
  } catch (err) {
    showToast(err.message || 'Could not queue mix sync.', 'err');
  } finally {
    if (btn) btn.disabled = false;
  }
}

async function refreshTaste() {
  try {
    state.taste = await api.taste();
  } catch {
    return;
  }
  const t = state.taste;
  if ($('taste-total-events')) $('taste-total-events').textContent = formatNumber(t.totalEvents);
  if ($('taste-completed')) $('taste-completed').textContent = formatNumber(t.completed);
  if ($('taste-replayed-skipped')) {
    $('taste-replayed-skipped').textContent = `${formatNumber(t.replayed)} / ${formatNumber(t.earlySkips + t.midSkips)}`;
  }
  if ($('taste-library-tracks')) $('taste-library-tracks').textContent = formatNumber(t.libraryTracks);
  if ($('taste-daypart')) $('taste-daypart').textContent = `Peak listening: ${t.activeDayPart || 'unknown'}`;

  const topHost = $('taste-top-artists');
  if (topHost) {
    topHost.innerHTML = '';
    const artists = t.topArtists || [];
    if (artists.length === 0) {
      topHost.appendChild(el('p', 'empty-state', 'No top artists yet.'));
    } else {
      for (const a of artists.slice(0, 10)) {
        const chip = el('div', 'artist-chip');
        chip.appendChild(el('strong', '', a.name));
        chip.appendChild(el('span', 'pill pill-muted', `${a.plays} plays`));
        topHost.appendChild(chip);
      }
    }
  }

  const recHost = $('taste-recent-list');
  if (recHost) {
    recHost.innerHTML = '';
    const events = t.recent || [];
    if (events.length === 0) {
      recHost.appendChild(el('p', 'empty-state', 'No events yet.'));
    } else {
      for (const ev of events.slice(0, 15)) {
        const row = el('div', 'compact-row');
        const info = el('div', 'compact-main');
        info.appendChild(el('strong', '', `${ev.artist || 'Unknown'} - ${ev.title || 'Untitled'}`));
        info.appendChild(el('span', 'subtle', `${ev.eventType} · ${ev.source} · ${formatRelativeTime(ev.startedAt)}`));
        row.appendChild(info);
        recHost.appendChild(row);
      }
    }
  }

  const fbHost = $('taste-feedback-list');
  if (fbHost) {
    fbHost.innerHTML = '';
    const rules = t.lessLike || [];
    if (rules.length === 0) {
      fbHost.appendChild(el('p', 'empty-state', 'No muted tracks or artists.'));
    } else {
      for (const rule of rules) {
        const row = el('div', 'compact-row');
        const info = el('div', 'compact-main');
        info.appendChild(el('strong', '', rule.title ? `${rule.artistName} - ${rule.title}` : rule.artistName));
        info.appendChild(el('span', 'subtle', `${rule.action} · ${formatRelativeTime(rule.createdAt)}`));
        row.appendChild(info);
        const del = el('button', 'btn btn-ghost btn-sm', 'Remove');
        del.type = 'button';
        del.addEventListener('click', async () => {
          try {
            await api.deleteFeedback(rule.id);
            showToast('Rule removed.', 'ok');
            refreshTaste();
          } catch (err) {
            showToast(err.message || 'Could not remove rule.', 'err');
          }
        });
        row.appendChild(del);
        fbHost.appendChild(row);
      }
    }
  }
}

async function refreshPlaylistsView() {
  const prevBtn = $('pl-preview-btn');
  const applyBtn = $('pl-apply-btn');
  if (prevBtn) prevBtn.disabled = true;
  if (applyBtn) applyBtn.disabled = true;

  try {
    state.playlists = await api.playlists();
  } catch (err) {
    showToast(err.message || 'Could not load playlists.', 'err');
    return;
  }

  const rail = $('playlist-rail');
  const mobileSelect = $('playlist-mobile-select');
  if (rail) {
    rail.innerHTML = '';
    if (mobileSelect) mobileSelect.innerHTML = '';
    if (state.playlists.length === 0) {
      state.selectedPlaylist = null;
      rail.appendChild(el('p', 'empty-state', 'No server playlists synced yet.'));
      if (mobileSelect) {
        const emptyOpt = el('option', '', 'No server playlists synced yet');
        emptyOpt.value = '';
        mobileSelect.appendChild(emptyOpt);
        mobileSelect.disabled = true;
      }
    } else {
      if (mobileSelect) mobileSelect.disabled = false;
      const stillValid = state.selectedPlaylist && state.playlists.some(
        (p) => (p.id || p.playlistId) === state.selectedPlaylist.playlistId
          && (p.serverId || '') === (state.selectedPlaylist.serverId || ''),
      );
      if (!stillValid) {
        const first = state.playlists[0];
        state.selectedPlaylist = {
          serverId: first.serverId || '',
          playlistId: first.id || first.playlistId,
          name: first.name,
          provider: first.provider || 'plugin',
          trackCount: first.trackCount,
        };
      }

      for (const pl of state.playlists) {
        const plId = pl.id || pl.playlistId;
        const provider = pl.provider || pl.serverType || 'plugin';
        const isActive = state.selectedPlaylist
          && state.selectedPlaylist.playlistId === plId
          && state.selectedPlaylist.serverId === (pl.serverId || '');
        if (mobileSelect) {
          const opt = el('option', '', `${pl.name} (${pl.trackCount} tracks)`);
          opt.value = `${pl.serverId || ''}::${plId}`;
          mobileSelect.appendChild(opt);
          if (isActive) mobileSelect.value = opt.value;
        }
        const btn = el('button', `playlist-rail-item${isActive ? ' is-active' : ''}`);
        btn.type = 'button';
        btn.setAttribute('role', 'option');
        btn.setAttribute('aria-selected', String(isActive));
        btn.appendChild(el('span', 'playlist-rail-name', pl.name));
        btn.appendChild(el('span', 'pill pill-muted', `${pl.trackCount} · ${provider}`));
        btn.addEventListener('click', () => {
          state.selectedPlaylist = {
            serverId: pl.serverId || '',
            playlistId: plId,
            name: pl.name,
            provider,
            trackCount: pl.trackCount,
          };
          state.playlistPreview = null;
          state.droppedTrackIds.clear();
          for (const child of rail.querySelectorAll('.playlist-rail-item')) {
            child.classList.remove('is-active');
            child.setAttribute('aria-selected', 'false');
          }
          btn.classList.add('is-active');
          btn.setAttribute('aria-selected', 'true');
          if (mobileSelect) mobileSelect.value = `${pl.serverId || ''}::${plId}`;
          loadSelectedPlaylist();
        });
        rail.appendChild(btn);
      }
      if (prevBtn) prevBtn.disabled = false;
      if (applyBtn) applyBtn.disabled = false;
    }
  }

  const prefetchWrap = $('pl-prefetch-wrap');
  const prefetchChk = $('pl-prefetch-missing');
  const mbReady = isMelodyBridgeConfigured();
  if (prefetchWrap) prefetchWrap.classList.toggle('is-muted', !mbReady);
  if (prefetchChk) {
    prefetchChk.disabled = !mbReady;
    if (!mbReady) prefetchChk.checked = false;
  }

  await loadSelectedPlaylist();
  await refreshPlaylistHistory();
}

function getActiveBpmFilter() {
  const bpmActive = state.plAction === 'running' || Boolean($('pl-bpm-enabled')?.checked);
  if (!bpmActive) return null;
  if (state.plBpmMode === 'exact') {
    const val = Number($('pl-bpm-exact')?.value);
    return { min: val, max: val, exact: true };
  }
  const min = Number($('pl-bpm-min')?.value);
  const max = Number($('pl-bpm-max')?.value);
  return { min, max, exact: Math.abs(max - min) < 0.05 };
}

function formatBpmRangeSuffix(bpm) {
  if (!bpm || !Number.isFinite(bpm.min) || !Number.isFinite(bpm.max)) return 'Running BPM';
  return Math.abs(bpm.max - bpm.min) < 0.05
    ? `${bpm.min} BPM`
    : `${bpm.min}-${bpm.max} BPM`;
}

function formatBpmPill(tr) {
  if (typeof tr?.bpm !== 'number' || !Number.isFinite(tr.bpm)) return null;
  const rounded = Math.round(tr.bpm * 10) / 10;
  if (tr.bpmMatchKind === 'half_time') return `${rounded} BPM · 2×`;
  if (tr.bpmMatchKind === 'double_time') return `${rounded} BPM · ½×`;
  return `${rounded} BPM`;
}

function updatePlaylistApplyButtonLabel() {
  const applyBtn = $('pl-apply-btn');
  if (!applyBtn) return;
  const copyChecked = $('pl-copy-toggle')?.checked ?? true;
  const srcName = state.activePlaylistDetail?.name || state.selectedPlaylist?.name || 'Playlist';
  const bpm = getActiveBpmFilter();
  let suffix = 'Extended';
  if (state.plAction === 'running') {
    suffix = formatBpmRangeSuffix(bpm);
  } else if (state.plAction === 'smart_shuffle') {
    suffix = bpm ? `Smart Shuffle · ${formatBpmRangeSuffix(bpm)}` : 'Smart Shuffle';
  } else if (bpm) {
    suffix = `Extended · ${formatBpmRangeSuffix(bpm)}`;
  }
  const customName = $('pl-target-name')?.value?.trim();
  const targetName = customName || `${srcName} (${suffix})`;

  applyBtn.textContent = copyChecked
    ? `Create "${targetName}"`
    : `Update "${srcName}" (undoable)`;
}

function updatePlaylistActionModeUi() {
  const isShuffle = state.plAction === 'smart_shuffle';
  const isExtend = state.plAction === 'extend';
  const isRunning = state.plAction === 'running';
  $('pl-action-shuffle')?.classList.toggle('is-active', isShuffle);
  $('pl-action-extend')?.classList.toggle('is-active', isExtend);
  $('pl-action-running')?.classList.toggle('is-active', isRunning);

  const insertWrap = $('pl-insert-every-wrap');
  if (insertWrap) insertWrap.hidden = !isShuffle;

  const bpmToggleWrap = $('pl-bpm-toggle-wrap');
  if (bpmToggleWrap) bpmToggleWrap.hidden = isRunning;

  const bpmPanel = $('pl-bpm-panel');
  const bpmEnabled = isRunning || Boolean($('pl-bpm-enabled')?.checked);
  if (bpmPanel) bpmPanel.hidden = !bpmEnabled;

  const isExact = state.plBpmMode === 'exact';
  $('pl-bpm-mode-range')?.classList.toggle('is-active', !isExact);
  $('pl-bpm-mode-exact')?.classList.toggle('is-active', isExact);
  if ($('pl-bpm-range-inputs')) $('pl-bpm-range-inputs').hidden = isExact;
  if ($('pl-bpm-exact-wrap')) $('pl-bpm-exact-wrap').hidden = !isExact;

  for (const btn of document.querySelectorAll('[data-pl-source]')) {
    btn.classList.toggle('is-active', btn.dataset.plSource === state.plMusicSource);
  }
  if ($('pl-familiarity-wrap')) $('pl-familiarity-wrap').hidden = state.plMusicSource !== 'mix';
  if ($('pl-prefetch-wrap')) $('pl-prefetch-wrap').hidden = state.plMusicSource === 'library_only';

  const hint = $('pl-mode-hint');
  if (hint) {
    if (isShuffle) {
      hint.textContent = 'Builds a saved playlist with recommended songs woven in. Works in every music app.';
    } else if (isRunning) {
      hint.textContent = 'Extends your running playlist with similar tracks verified within your exact BPM range.';
    } else {
      hint.textContent = 'Keeps your track order and appends matching tracks at the end.';
    }
  }

  const targetInput = $('pl-target-name');
  if (targetInput && state.activePlaylistDetail) {
    const bpm = getActiveBpmFilter();
    const suffix = isRunning
      ? formatBpmRangeSuffix(bpm)
      : (isShuffle ? 'Smart Shuffle' : 'Extended');
    targetInput.placeholder = `${state.activePlaylistDetail.name} (${suffix})`;
  }
  updatePlaylistApplyButtonLabel();
}

async function detectSelectedPlaylistBpm() {
  const picked = state.selectedPlaylist;
  if (!picked) {
    showToast('Select a synced server playlist first.', 'warn');
    return;
  }
  const btn = $('pl-detect-bpm-btn');
  const status = $('pl-bpm-detect-status');
  if (btn) {
    btn.disabled = true;
    btn.textContent = 'Detecting...';
  }
  if (status) {
    status.hidden = false;
    status.textContent = 'Checking BPM for tracks in this playlist...';
  }
  try {
    const res = await api.detectPlaylistBpm(picked.playlistId, picked.serverId);
    if (res.resolvedCount > 0 && res.suggestedMinBpm != null && res.suggestedMaxBpm != null) {
      state.plBpmMode = 'range';
      if ($('pl-bpm-min')) $('pl-bpm-min').value = Math.round(res.suggestedMinBpm);
      if ($('pl-bpm-max')) $('pl-bpm-max').value = Math.round(res.suggestedMaxBpm);
      if ($('pl-bpm-exact') && res.medianBpm != null) $('pl-bpm-exact').value = Math.round(res.medianBpm);
      if (state.plAction !== 'running' && $('pl-bpm-enabled')) {
        $('pl-bpm-enabled').checked = true;
      }
      for (const chip of document.querySelectorAll('.bpm-chip')) {
        chip.classList.remove('is-active');
      }
      updatePlaylistActionModeUi();
      if (status) {
        status.textContent = `Detected ${res.medianBpm} BPM median (${res.minBpm}-${res.maxBpm} across ${res.resolvedCount}/${res.trackCount} tracks); set range to ${Math.round(res.suggestedMinBpm)}-${Math.round(res.suggestedMaxBpm)} BPM.`;
      }
    } else if (status) {
      status.textContent = 'Could not detect BPM for tracks in this playlist yet. Pick a preset or enter a target BPM.';
    }
  } catch (err) {
    if (status) {
      status.hidden = false;
      status.textContent = err.message || 'BPM detection failed.';
    }
  } finally {
    if (btn) {
      btn.disabled = false;
      btn.textContent = 'Detect playlist BPM';
    }
  }
}

async function loadSelectedPlaylist() {
  const picked = state.selectedPlaylist;
  const meta = $('playlist-source-meta');
  if (!picked) {
    state.activePlaylistDetail = null;
    if (meta) meta.textContent = 'Connect Jellyfin or Navidrome and wait for playlist sync.';
    updatePlaylistActionModeUi();
    return;
  }
  try {
    const detail = await api.playlist(picked.playlistId, picked.serverId);
    state.activePlaylistDetail = detail;
    if (meta) {
      meta.textContent = `${detail.name} · ${(detail.tracks || []).length} tracks · ${detail.provider || picked.provider}`;
    }
    updatePlaylistActionModeUi();
    renderPlaylistPreview();
  } catch (err) {
    if (meta) meta.textContent = err.message || 'Could not load playlist.';
  }
}

async function runPlaylistAction(previewOnly) {
  const picked = state.selectedPlaylist;
  if (!picked) {
    showToast('Select a synced server playlist first.', 'warn');
    return;
  }
  const bpm = getActiveBpmFilter();
  if (bpm) {
    if (!Number.isFinite(bpm.min) || !Number.isFinite(bpm.max) || bpm.min < 40 || bpm.max > 240 || bpm.min > bpm.max) {
      showToast('Enter a valid BPM between 40 and 240 (min <= max).', 'warn');
      return;
    }
  }
  const copyMode = ($('pl-copy-toggle')?.checked ?? true) ? 'create_copy' : 'update_existing';
  const keptNewIds = state.playlistPreview && state.droppedTrackIds.size > 0
    ? (state.playlistPreview.proposedNewTracks || [])
        .filter((t) => t.trackId != null && !state.droppedTrackIds.has(t.trackId))
        .map((t) => t.trackId)
    : null;

  const famMix = state.plMusicSource === 'library_only'
    ? 100
    : (state.plMusicSource === 'new_only' ? 0 : Number($('pl-familiarity')?.value ?? 60));

  const payload = {
    serverId: picked.serverId,
    playlistId: picked.playlistId,
    mode: copyMode,
    previewOnly,
    targetName: $('pl-target-name')?.value?.trim() || null,
    limit: Number($('pl-limit')?.value || 12),
    insertEvery: Number($('pl-insert-every')?.value || 3),
    musicSource: state.plMusicSource,
    familiarityMix: famMix,
    genreFilter: $('pl-genre')?.value?.trim() || null,
    bpmMin: bpm ? bpm.min : null,
    bpmMax: bpm ? bpm.max : null,
    includeHalfDoubleTime: bpm ? Boolean($('pl-bpm-half-double')?.checked) : false,
    prefetchMissing: state.plMusicSource !== 'library_only' && isMelodyBridgeConfigured() && Boolean($('pl-prefetch-missing')?.checked),
    selectedTrackIds: !previewOnly && keptNewIds && keptNewIds.length > 0 ? keptNewIds : null,
  };

  const btn = previewOnly ? $('pl-preview-btn') : $('pl-apply-btn');
  const prevText = btn?.textContent;
  if (btn) {
    btn.disabled = true;
    if (previewOnly && bpm) btn.textContent = 'Checking BPM...';
  }

  try {
    const res = state.plAction === 'smart_shuffle'
      ? await api.smartShufflePlaylist(payload)
      : (state.plAction === 'running'
        ? await api.runningPlaylist(payload)
        : await api.extendPlaylist(payload));

    if (previewOnly) {
      state.playlistPreview = res;
      state.droppedTrackIds.clear();
      state.plPreviewFilter = 'all';
      renderPlaylistPreview();
    } else {
      state.playlistPreview = res;
      renderPlaylistPreview();
      const actionLabel = state.plAction === 'smart_shuffle'
        ? 'Smart Shuffle'
        : (state.plAction === 'running' ? 'Running BPM playlist' : 'Extended playlist');
      showToast(`${actionLabel} queued (${res.newCount} new tracks).`, 'ok');
      await refreshPlaylistHistory();
    }
  } catch (err) {
    showToast(err.message || 'Playlist action failed.', 'err');
  } finally {
    if (btn) {
      btn.disabled = false;
      if (previewOnly && prevText) btn.textContent = prevText;
      else if (!previewOnly) updatePlaylistApplyButtonLabel();
    }
  }
}

function renderPlaylistPreview() {
  const host = $('playlist-preview-result');
  if (!host) return;
  const res = state.playlistPreview;

  // Before clicking Preview, show existing source tracks so left selection feels responsive.
  if (!res) {
    const detail = state.activePlaylistDetail;
    if (!detail || !(detail.tracks || []).length) {
      host.hidden = true;
      host.innerHTML = '';
      return;
    }
    host.hidden = false;
    host.innerHTML = '';
    const sum = el('div', 'preview-summary');
    sum.appendChild(el('span', 'pill pill-muted', `Source playlist: ${detail.tracks.length} tracks`));
    sum.appendChild(el('span', 'muted small-text', 'Click Preview to weave or append recommended tracks.'));
    host.appendChild(sum);
    const list = el('div', 'preview-list');
    detail.tracks.forEach((tr, idx) => {
      const row = el('div', 'preview-row');
      const left = el('div', 'preview-main');
      const line = el('div', 'track-title-line');
      line.appendChild(el('span', 'subtle', `${idx + 1}.`));
      line.appendChild(el('strong', '', `${tr.artist || 'Unknown'} - ${tr.title || 'Untitled'}`));
      line.appendChild(el('span', 'pill pill-muted', tr.trackId != null ? 'Existing · matched' : 'Existing'));
      left.appendChild(line);
      row.appendChild(left);
      list.appendChild(row);
    });
    host.appendChild(list);
    return;
  }

  host.hidden = false;
  host.innerHTML = '';

  const allProposed = res.proposedNewTracks && res.proposedNewTracks.length > 0
    ? res.proposedNewTracks
    : [...(res.addedTracks || []), ...(res.missingTracks || [])];
  const keptNew = allProposed.filter((t) => !(t.trackId != null && state.droppedTrackIds.has(t.trackId)));
  const rawResult = res.resultTracks && res.resultTracks.length > 0
    ? res.resultTracks
    : [...(res.existingTracks || []), ...allProposed];
  const keptFull = rawResult.filter((t) => !(t.isNew && t.trackId != null && state.droppedTrackIds.has(t.trackId)));

  const inLibNew = keptNew.filter((t) => t.inLibrary);
  const missingNew = keptNew.filter((t) => !t.inLibrary);

  const filterBar = el('div', 'tabs preview-tabs');
  const filters = [
    { id: 'all', label: `All (${keptFull.length})` },
    { id: 'only_new', label: `Only new (${keptNew.length})` },
    { id: 'missing', label: `Missing (${missingNew.length})` },
  ];
  for (const f of filters) {
    const b = el('button', `tab-btn${state.plPreviewFilter === f.id ? ' is-active' : ''}`, f.label);
    b.type = 'button';
    b.addEventListener('click', () => {
      state.plPreviewFilter = f.id;
      renderPlaylistPreview();
    });
    filterBar.appendChild(b);
  }
  filterBar.appendChild(el('span', 'pill pill-muted', `Original: ${res.originalCount ?? (res.existingTracks || []).length}`));
  filterBar.appendChild(el('span', 'pill pill-ok', `In library new: ${inLibNew.length}`));
  if (res.bpmFilter) {
    const bf = res.bpmFilter;
    const rangeTxt = Math.abs(bf.maxBpm - bf.minBpm) < 0.05
      ? `${bf.minBpm} BPM`
      : `${bf.minBpm}-${bf.maxBpm} BPM`;
    filterBar.appendChild(el('span', 'pill pill-bpm', `${rangeTxt} · ${bf.matchedCount}/${bf.candidatesScanned} checked`));
  }
  host.appendChild(filterBar);

  if (res.warnings && res.warnings.length > 0) {
    const warn = el('div', 'status-banner is-warn', res.warnings.join(' '));
    host.appendChild(warn);
  }

  let visible = keptFull;
  if (state.plPreviewFilter === 'only_new') visible = keptNew;
  else if (state.plPreviewFilter === 'missing') visible = missingNew;

  const list = el('div', 'preview-list');
  if (visible.length === 0) {
    list.appendChild(el('p', 'empty-state', 'No tracks match this filter.'));
  } else {
    let dividerInserted = false;
    visible.forEach((tr, idx) => {
      if (state.plPreviewFilter === 'all' && (state.plAction === 'extend' || state.plAction === 'running') && tr.isNew && !dividerInserted) {
        dividerInserted = true;
        list.appendChild(el('div', 'preview-divider', `Proposed additions (${keptNew.length})`));
      }
      const row = el('div', `preview-row${tr.isNew ? ' is-new' : ''}`);
      const left = el('div', 'preview-main');
      const line = el('div', 'track-title-line');
      line.appendChild(el('span', 'subtle', `${idx + 1}.`));
      line.appendChild(el('strong', '', `${tr.artist || 'Unknown'} - ${tr.title || 'Untitled'}`));
      if (tr.isNew) {
        line.appendChild(el('span', 'pill pill-accent', 'NEW'));
        const bpmText = formatBpmPill(tr);
        if (bpmText) {
          const bpmPill = el('span', 'pill pill-bpm', bpmText);
          if (tr.bpmSource) bpmPill.title = `BPM source: ${tr.bpmSource}`;
          line.appendChild(bpmPill);
        }
        line.appendChild(
          el('span', `pill ${tr.inLibrary ? 'pill-ok' : 'pill-warn'}`, tr.inLibrary ? 'In library' : (tr.willDownload ? 'Will download' : 'Missing')),
        );
        line.appendChild(el('span', 'pill pill-score', scoreLabel(tr)));
      } else {
        line.appendChild(el('span', 'pill pill-muted', 'Existing'));
      }
      left.appendChild(line);
      if (tr.reason && tr.isNew) {
        left.appendChild(el('div', 'subtle', tr.reason));
      }
      row.appendChild(left);

      if (tr.isNew && tr.trackId != null) {
        const dropBtn = el('button', 'btn btn-ghost btn-sm drop-btn', '×');
        dropBtn.type = 'button';
        dropBtn.title = `Remove "${tr.title}" from this preview`;
        dropBtn.addEventListener('click', () => {
          state.droppedTrackIds.add(tr.trackId);
          renderPlaylistPreview();
        });
        row.appendChild(dropBtn);
      }
      list.appendChild(row);
    });
  }
  host.appendChild(list);
}

async function refreshPlaylistHistory() {
  const host = $('playlist-actions-list');
  if (!host) return;
  try {
    const actions = await api.playlistActions(20);
    host.innerHTML = '';
    if (!actions || actions.length === 0) {
      host.appendChild(el('p', 'empty-state', 'No playlist changes applied yet.'));
      return;
    }
    for (const a of actions) {
      const row = el('div', 'compact-row');
      const main = el('div', 'compact-main');
      main.appendChild(el('strong', '', `${a.targetPlaylistName} (${a.actionType})`));
      main.appendChild(el('span', 'subtle', `${a.previousCount} -> ${a.newCount} tracks · ${formatRelativeTime(a.createdAt)}${a.undone ? ' · Undone' : ''}`));
      row.appendChild(main);
      if (!a.undone) {
        const undo = el('button', 'btn btn-ghost btn-sm', 'Undo');
        undo.type = 'button';
        undo.addEventListener('click', async () => {
          try {
            const res = await api.undoPlaylistAction(a.snapshotId);
            showToast(res.message || 'Undo queued.', 'ok');
            await refreshPlaylistHistory();
          } catch (err) {
            showToast(err.message || 'Undo failed.', 'err');
          }
        });
        row.appendChild(undo);
      }
      host.appendChild(row);
    }
  } catch {
    // Non-critical history panel.
  }
}

function syncSliderLabels() {
  const pairs = [
    ['radio-familiarity', 'radio-familiarity-val', true],
    ['pl-familiarity', 'pl-familiarity-val', true],
    ['set-familiarity-mix', 'set-familiarity-mix-val', false],
    ['set-smart-queue-fam', 'set-smart-queue-fam-val', false],
    ['set-smart-shuffle-fam', 'set-smart-shuffle-fam-val', false],
  ];
  for (const [sliderId, labelId, verbose] of pairs) {
    const s = $(sliderId);
    const l = $(labelId);
    if (s && l) {
      l.textContent = verbose ? describeFamiliarityMix(s.value) : `${Math.round(Number(s.value ?? 50))}%`;
    }
  }
}

function syncSettingsForms() {
  const s = state.settings;
  if (!s) return;

  if ($('set-smart-queue-trigger')) $('set-smart-queue-trigger').value = s.smartQueueTriggerPercent ?? 50;
  if ($('set-smart-queue-batch')) $('set-smart-queue-batch').value = s.smartQueueBatchSize ?? 4;
  if ($('set-smart-queue-fam')) $('set-smart-queue-fam').value = s.smartQueueFamiliarityMix ?? 50;

  if ($('set-smart-shuffle-every')) $('set-smart-shuffle-every').value = s.smartShuffleInsertInterval ?? s.smartShuffleInsertEvery ?? 3;
  if ($('set-smart-shuffle-fam')) $('set-smart-shuffle-fam').value = s.smartShuffleFamiliarityMix ?? 60;

  if ($('set-tracking-enabled')) $('set-tracking-enabled').checked = Boolean(s.trackingEnabled);
  if ($('set-time-of-day')) $('set-time-of-day').checked = Boolean(s.timeOfDayAwareness);
  if ($('set-early-skip')) $('set-early-skip').value = s.earlySkipSeconds ?? 3;
  if ($('set-reranker-preset')) $('set-reranker-preset').value = s.rerankerPreset || 'balanced';
  if ($('set-familiarity-mix')) {
    $('set-familiarity-mix').value = s.familiarityMix ?? 60;
    if ($('radio-familiarity')) $('radio-familiarity').value = s.familiarityMix ?? 60;
    if ($('pl-familiarity')) $('pl-familiarity').value = s.smartShuffleFamiliarityMix ?? s.familiarityMix ?? 60;
  }

  if ($('set-model-tier')) $('set-model-tier').value = s.modelTier || 'lite';
  if ($('set-update-channel')) $('set-update-channel').value = s.updateChannel || 'beta';

  if ($('set-dl-url')) {
    $('set-dl-url').value = s.downloaderProvider === 'none' ? '' : (s.downloaderUrl || '');
  }
  if ($('set-dl-provider')) $('set-dl-provider').value = s.downloaderProvider || 'none';
  if ($('set-dl-format')) $('set-dl-format').value = s.downloadFormat || 'default';
  if ($('downloader-public-url')) $('downloader-public-url').value = s.downloaderPublicUrl || '';
  if ($('set-dl-target')) $('set-dl-target').value = s.downloadTarget || 'discovery';
  if ($('download-target-playlist')) $('download-target-playlist').value = s.downloadTargetPlaylist || 'downloads';
  if ($('set-auto-prefetch')) $('set-auto-prefetch').checked = Boolean(s.autoPrefetchMissing);
  if ($('set-auto-prefetch-limit')) $('set-auto-prefetch-limit').value = s.autoPrefetchDailyLimit ?? 20;
  if ($('ov-auto-prefetch-limit')) $('ov-auto-prefetch-limit').value = s.autoPrefetchDailyLimit ?? 20;
  if ($('set-auto-refresh-download')) $('set-auto-refresh-download').checked = s.autoRefreshAfterDownload !== false;

  if ($('lb-username') && s.listenBrainzUsername && !$('lb-username').value) $('lb-username').value = s.listenBrainzUsername;
  if ($('ob-lb-username') && s.listenBrainzUsername && !$('ob-lb-username').value) $('ob-lb-username').value = s.listenBrainzUsername;
  if ($('lb-incremental')) $('lb-incremental').checked = s.listenBrainzIncremental !== false;
  if ($('lb-sync-freq')) {
    $('lb-sync-freq').value = s.listenBrainzAutoSyncEnabled ? String(s.listenBrainzSyncIntervalHours || 24) : '0';
  }
  if ($('lb-token-status')) {
    $('lb-token-status').textContent = s.hasListenBrainzToken
      ? `Saved token (${s.listenBrainzTokenHint || 'saved'}). Leave blank to keep it.`
      : 'Recommended user token from listenbrainz.org/settings (enables Export API + faster daily sync).';
  }
  if ($('lb-clear-token-row')) $('lb-clear-token-row').hidden = !s.hasListenBrainzToken;
  if ($('lb-clear-token')) $('lb-clear-token').checked = false;
  if ($('ob-mb-url')) $('ob-mb-url').value = s.downloaderProvider === 'none' ? '' : (s.downloaderUrl || '');
  if ($('ob-mb-url-connected')) $('ob-mb-url-connected').value = s.downloaderUrl || '';
  if ($('ob-auto-prefetch')) $('ob-auto-prefetch').checked = Boolean(s.autoPrefetchMissing);

  const a = state.automation?.config;
  if (a) {
    if ($('auto-dw-enabled')) $('auto-dw-enabled').checked = Boolean(a.discoverWeeklyEnabled);
    if ($('auto-dw-day')) $('auto-dw-day').value = a.discoverWeeklyDay || 'Monday';
    if ($('auto-dw-time')) $('auto-dw-time').value = a.discoverWeeklyTime || '06:00';
    if ($('auto-dm-enabled')) $('auto-dm-enabled').checked = Boolean(a.dailyMixesEnabled);
    if ($('auto-dm-time')) $('auto-dm-time').value = a.dailyMixesTime || '05:00';
    if ($('auto-smart-shuffle')) $('auto-smart-shuffle').checked = Boolean(a.smartShuffleEnabled);
    if ($('auto-dl-missing')) $('auto-dl-missing').checked = Boolean(a.autoDownloadMissing);
    if ($('auto-dl-max')) $('auto-dl-max').value = a.maxDownloadsPerRun ?? 15;
  }

  syncSliderLabels();
}

function renderMelodyBridgePlaylistDropdown(items) {
  const select = $('download-target-playlist-select');
  const hiddenInput = $('download-target-playlist');
  if (!select) return;
  const current = (hiddenInput?.value || state.settings?.downloadTargetPlaylist || 'downloads').trim() || 'downloads';

  select.innerHTML = '';
  const seen = new Set();
  const addOpt = (id, label) => {
    if (seen.has(id)) return;
    seen.add(id);
    const opt = el('option', '', label);
    opt.value = id;
    select.appendChild(opt);
  };

  if (Array.isArray(items) && items.length > 0) {
    for (const pl of items) {
      const id = pl.isSystemDownloads ? 'downloads' : pl.id;
      const label = pl.isSystemDownloads
        ? `${pl.name || 'Downloads'} (temporary downloads folder)`
        : pl.isSystemLiked
          ? `${pl.name || 'Liked Songs'} (permanent archive)`
          : `${pl.name}${pl.quality ? ` (${pl.quality})` : ''}`;
      addOpt(id, label);
    }
  } else {
    addOpt('downloads', 'Downloads (recommended default)');
  }

  if (!seen.has(current)) {
    addOpt(current, `${current} (custom)`);
  }
  select.value = current;
  if (hiddenInput) hiddenInput.value = select.value;
}

async function refreshMelodyBridgeSettingsUi() {
  renderMelodyBridgePlaylistDropdown(state.mbPlaylists);
  const openBtn = $('set-open-mb-ui');
  if (openBtn) {
    const reachable = Boolean(state.status?.melodyBridge?.reachable);
    openBtn.hidden = !reachable;
    openBtn.href = resolveMelodyBridgePublicUrl();
  }
  const cleanupCard = $('downloads-cleanup-card');
  const hint = $('mb-playlist-hint');
  if (!isMelodyBridgeConfigured()) {
    if (cleanupCard) cleanupCard.hidden = true;
    if (hint) hint.textContent = 'Default uses MelodyBridge Downloads playlist. Click Test to load playlists.';
    return;
  }

  try {
    const playlists = await api.melodyBridgePlaylists();
    state.mbPlaylists = playlists || [];
    renderMelodyBridgePlaylistDropdown(state.mbPlaylists);
    if (hint) {
      hint.textContent = `Loaded ${state.mbPlaylists.length} playlists directly from MelodyBridge.`;
    }
  } catch {
    if (hint) hint.textContent = 'Enter and save your MelodyBridge URL to load its live playlist list.';
  }

  try {
    const dlSettings = await api.melodyBridgeDownloads();
    state.mbDownloads = dlSettings || null;
    if (cleanupCard) cleanupCard.hidden = false;
    if ($('set-mb-retention')) $('set-mb-retention').value = dlSettings.retentionDays ?? 14;
    if ($('set-mb-max-gb')) $('set-mb-max-gb').value = dlSettings.maxGb ?? 10;
    if ($('ov-mb-retention')) $('ov-mb-retention').value = dlSettings.retentionDays ?? 14;
    if ($('ov-mb-max-gb')) $('ov-mb-max-gb').value = dlSettings.maxGb ?? 10;
    renderOverviewFeatures();
  } catch {
    if (cleanupCard) cleanupCard.hidden = true;
  }
}

function renderModelSummary() {
  const box = $('set-model-summary');
  if (!box) return;
  const s = state.status;
  if (!s?.modelReady) {
    box.textContent = 'No model bundle installed yet. Choose Lite or Deep and run Check for update / Apply update.';
    return;
  }
  const info = s.model || {};
  box.textContent = `Active tier: ${(s.activeTier || 'lite').toUpperCase()} · ${formatNumber(info.trackCount ?? info.tracks ?? 0)} tracks · ${formatNumber(info.artistCount ?? info.artists ?? 0)} artists`;
}

function renderPluginsSection() {
  const origin = window.location.origin;
  if ($('set-hub-url')) $('set-hub-url').value = origin;
  if ($('set-hub-url-nd')) $('set-hub-url-nd').value = origin;
  if ($('set-jf-manifest-url')) $('set-jf-manifest-url').value = DEFAULT_JF_MANIFEST_URL;
  if ($('ob-hub-url')) $('ob-hub-url').value = origin;
  if ($('ob-hub-url-nd')) $('ob-hub-url-nd').value = origin;
  if ($('ob-jf-manifest-url')) $('ob-jf-manifest-url').value = DEFAULT_JF_MANIFEST_URL;
  setPluginGuideTab(state.settingsPluginGuide);

  const list = $('set-plugins-list');
  const servers = state.status?.servers || [];
  const installPanel = $('set-plugin-install-panel');
  const toggleBtn = $('set-toggle-plugin-guide');
  const shouldShowInstall = state.pluginGuideExpanded === null
    ? servers.length === 0
    : Boolean(state.pluginGuideExpanded);
  if (installPanel) installPanel.hidden = !shouldShowInstall;
  if (toggleBtn) {
    toggleBtn.setAttribute('aria-expanded', String(shouldShowInstall));
    toggleBtn.textContent = shouldShowInstall ? 'Hide guide' : 'Install plugin';
  }

  if (!list) return;
  list.innerHTML = '';
  if (servers.length === 0) {
    list.appendChild(el('p', 'empty-state', 'No servers connected yet. Follow the steps below to link Jellyfin or Navidrome.'));
    return;
  }
  for (const srv of servers) {
    const row = el('div', 'compact-row server-mgmt-row');
    const main = el('div', 'compact-main');
    const line = el('div', 'track-title-line');
    line.appendChild(el('strong', '', srv.serverName));
    if (srv.isBlocked) {
      line.appendChild(el('span', 'pill pill-err', 'Blocked'));
    } else {
      line.appendChild(el('span', `pill ${srv.isConnected ? 'pill-ok' : 'pill-warn'}`, srv.isConnected ? 'Connected' : 'Offline'));
    }
    line.appendChild(el('span', 'pill pill-muted', `${srv.serverType}${srv.pluginVersion ? ` v${srv.pluginVersion}` : ''}`));
    main.appendChild(line);
    main.appendChild(
      el(
        'span',
        'subtle',
        `${formatNumber(srv.syncedTracks ?? srv.syncedTrackCount ?? 0)} library tracks (${formatNumber(srv.matchedTrackCount || 0)} matched) · ${formatNumber(srv.playlistCount || 0)} playlists · last seen ${formatRelativeTime(srv.lastSeenAt)}`,
      ),
    );
    row.appendChild(main);

    const actions = el('div', 'btn-group');
    const toggleBtn = el('button', 'btn btn-secondary btn-sm', srv.isBlocked ? 'Unblock' : 'Block');
    toggleBtn.type = 'button';
    toggleBtn.addEventListener('click', async () => {
      try {
        if (srv.isBlocked) await api.unblockServer(srv.serverId);
        else await api.blockServer(srv.serverId);
        showToast(srv.isBlocked ? `${srv.serverName} unblocked.` : `${srv.serverName} blocked.`, 'ok');
        await refreshStatus();
        renderPluginsSection();
      } catch (err) {
        showToast(err.message || 'Could not update server state.', 'err');
      }
    });
    const delBtn = el('button', 'btn btn-ghost btn-sm', 'Delete');
    delBtn.type = 'button';
    delBtn.addEventListener('click', async () => {
      if (!window.confirm(`Remove '${srv.serverName}' and its synced library cache? Use Block instead if you want to prevent it from re-registering.`)) {
        return;
      }
      try {
        await api.deleteServer(srv.serverId);
        showToast(`${srv.serverName} removed.`, 'ok');
        await refreshStatus();
        renderPluginsSection();
      } catch (err) {
        showToast(err.message || 'Could not remove server.', 'err');
      }
    });
    actions.appendChild(toggleBtn);
    actions.appendChild(delBtn);
    row.appendChild(actions);
    list.appendChild(row);
  }
}

function renderOnboardingServers() {
  const box = $('ob-connected-servers');
  if (!box) return;
  const servers = state.status?.servers || [];
  box.innerHTML = '';
  if (servers.length === 0) {
    box.appendChild(el('span', 'status-banner is-info', 'Waiting for first plugin heartbeat (auto-checking every 5s)...'));
    return;
  }
  for (const srv of servers) {
    const typeLabel = srv.serverType === 'navidrome' ? 'Navidrome' : 'Jellyfin';
    const tracks = srv.syncedTracks ?? srv.syncedTrackCount ?? 0;
    box.appendChild(
      el(
        'div',
        'status-banner is-ok',
        `Connected: ${srv.serverName} (${typeLabel} · ${formatNumber(tracks)} tracks synced)`,
      ),
    );
  }
}

function openOnboarding(step = 1) {
  state.onboardingOpen = true;
  state.onboardingStep = step;
  document.body.classList.add('modal-open');
  const modal = $('onboarding-modal');
  if (modal) {
    modal.hidden = false;
    modal.setAttribute('aria-hidden', 'false');
  }
  renderPluginsSection();
  updateOnboardingUi();
}

function closeOnboarding(dismiss = true) {
  state.onboardingOpen = false;
  document.body.classList.remove('modal-open');
  const modal = $('onboarding-modal');
  if (modal) {
    modal.hidden = true;
    modal.setAttribute('aria-hidden', 'true');
  }
  if (dismiss) {
    localStorage.setItem(STORAGE_ONBOARDING_DONE, '1');
  }
}

function updateOnboardingUi() {
  const step = Math.max(1, Math.min(4, state.onboardingStep));
  state.onboardingStep = step;

  for (const pill of document.querySelectorAll('[data-ob-step]')) {
    pill.classList.toggle('is-active', Number(pill.dataset.obStep) === step);
  }
  for (let i = 1; i <= 4; i += 1) {
    const panel = $(`ob-panel-${i}`);
    if (panel) panel.hidden = i !== step;
  }
  if ($('ob-prev-btn')) $('ob-prev-btn').hidden = step === 1;
  if ($('ob-next-btn')) $('ob-next-btn').hidden = step === 4;
  if ($('ob-finish-btn')) $('ob-finish-btn').hidden = step !== 4;

  for (const btn of document.querySelectorAll('[data-ob-tier]')) {
    btn.classList.toggle('is-active', btn.dataset.obTier === state.onboardingTier);
  }
  for (const tab of document.querySelectorAll('[data-ob-server-tab]')) {
    const active = tab.dataset.obServerTab === state.onboardingServerTab;
    tab.classList.toggle('is-active', active);
    tab.setAttribute('aria-selected', String(active));
  }
  if ($('ob-server-jellyfin')) $('ob-server-jellyfin').hidden = state.onboardingServerTab !== 'jellyfin';
  if ($('ob-server-navidrome')) $('ob-server-navidrome').hidden = state.onboardingServerTab !== 'navidrome';

  const ready = Boolean(state.status?.modelReady);
  const readyBanner = $('ob-model-ready-banner');
  if (readyBanner) {
    readyBanner.hidden = !ready;
    if (ready) {
      const tracks = state.status?.model?.trackCount ?? state.status?.model?.tracks ?? 0;
      readyBanner.textContent = `${(state.status?.activeTier || 'lite').toUpperCase()} bundle is ready (${formatNumber(tracks)} tracks). You can continue to Step 2.`;
    }
  }
  const mb = state.status?.melodyBridge;
  const mbReachable = Boolean(mb?.reachable);
  const mbPublicUrl = resolveMelodyBridgePublicUrl();
  if ($('ob-mb-connected-box')) $('ob-mb-connected-box').hidden = !mbReachable;
  if ($('ob-mb-manual-box')) $('ob-mb-manual-box').hidden = mbReachable;
  if ($('ob-open-mb-ui')) $('ob-open-mb-ui').href = mbPublicUrl;
  if ($('ob-mb-connected-badge')) {
    $('ob-mb-connected-badge').textContent = mb?.autoDetected ? 'Auto-detected & connected' : 'Connected';
  }
  if ($('ob-mb-connected-meta') && mbReachable) {
    const ver = mb?.version ? ` (v${mb.version})` : '';
    const how = mb?.autoDetected ? 'Auto-detected' : 'Connected';
    $('ob-mb-connected-meta').textContent = `${how} at ${mb.url || mbPublicUrl}${ver}. New discoveries download into your Downloads playlist automatically when enabled.`;
  }
  if ($('ob-mb-url-connected') && mb?.url) {
    $('ob-mb-url-connected').value = mb.url;
  }

  renderOnboardingServers();
}

async function installOnboardingModel() {
  const btn = $('ob-install-model-btn');
  const box = $('ob-model-progress');
  if (btn) btn.disabled = true;
  setBanner(box, `Starting ${state.onboardingTier.toUpperCase()} bundle download...`, 'info');
  try {
    await api.updaterApply({
      tier: state.onboardingTier,
      channel: state.settings?.updateChannel || 'beta',
    });
    await refreshStatus();
    updateOnboardingUi();
    setBanner(box, 'Model installed and ready.', 'ok');
  } catch (err) {
    setBanner(box, err.message || 'Model download failed.', 'err');
  } finally {
    if (btn) btn.disabled = false;
  }
}

async function saveListenBrainzSettings({ showToastOnSuccess = true } = {}) {
  if (!state.settings) return;
  const freqVal = Number($('lb-sync-freq')?.value ?? 0);
  const autoEnabled = freqVal > 0;
  const rawToken = ($('lb-token')?.value || '').trim();
  const clearToken = Boolean($('lb-clear-token')?.checked);
  const payload = {
    ...state.settings,
    listenBrainzUsername: ($('lb-username')?.value || '').trim() || null,
    listenBrainzToken: rawToken || null,
    clearListenBrainzToken: clearToken,
    listenBrainzIncremental: Boolean($('lb-incremental')?.checked),
    listenBrainzAutoSyncEnabled: autoEnabled,
    listenBrainzSyncIntervalHours: autoEnabled ? freqVal : (state.settings.listenBrainzSyncIntervalHours || 24),
  };
  state.settings = await api.saveSettings(payload);
  if ($('lb-token')) $('lb-token').value = '';
  syncSettingsForms();
  if (showToastOnSuccess) showToast('ListenBrainz settings saved.', 'ok');
}

function setListenBrainzBusy(busy) {
  for (const id of ['lb-start-btn', 'lb-save-btn', 'lb-test-btn', 'ob-lb-sync-btn']) {
    if ($(id)) $(id).disabled = busy;
  }
  if ($('lb-cancel-btn')) $('lb-cancel-btn').hidden = !busy;
}

function updateListenBrainzProgressBar(st) {
  const wrap = $('lb-progress-wrap');
  const fill = $('lb-progress-fill');
  if (!wrap || !fill) return;
  const pct = typeof st?.progressPercent === 'number' ? Math.max(0, Math.min(100, st.progressPercent)) : null;
  if (pct === null && (st?.state || '').toLowerCase() !== 'running') {
    wrap.hidden = true;
    return;
  }
  wrap.hidden = false;
  fill.style.width = pct === null ? '15%' : `${pct}%`;
}

function updateBackgroundTaskBanner(st) {
  const banner = $('bg-task-banner');
  const title = $('bg-task-title');
  const meta = $('bg-task-meta');
  const wrap = $('bg-task-progress-wrap');
  const fill = $('bg-task-progress-fill');
  if (!banner) return;
  const isRunning = (st?.state || '').toLowerCase() === 'running';
  banner.hidden = !isRunning;
  if (!isRunning) return;
  const pct = typeof st?.progressPercent === 'number' ? Math.max(0, Math.min(100, st.progressPercent)) : null;
  if (title) {
    title.textContent = st.source === 'upload'
      ? `Importing ${st.username || 'history file'}`
      : `Syncing ListenBrainz${st.username ? ` (${st.username})` : ''}`;
  }
  if (meta) {
    const pctText = pct === null ? '' : `${pct}% · `;
    meta.textContent = `${pctText}${st.message || `${formatNumber(st.imported || 0)} imported`}`;
  }
  if (wrap && fill) {
    wrap.hidden = false;
    fill.style.width = pct === null ? '15%' : `${pct}%`;
  }
}

async function startListenBrainzImport({ username, token, incremental = true, saveCredentials = false, statusNode = null }) {
  const cleanUser = (username || '').trim();
  if (!cleanUser) {
    setBanner(statusNode, 'Enter a ListenBrainz username first.', 'warn');
    return;
  }
  setListenBrainzBusy(true);
  try {
    const res = await api.importListenBrainz({
      username: cleanUser,
      token: (token || '').trim() || null,
      incremental,
      saveCredentials,
    });
    if (saveCredentials && state.settings) {
      state.settings = await api.settings();
      syncSettingsForms();
    }
    updateBackgroundTaskBanner(res);
    setBanner(statusNode, `Import started (${res.state || 'running'})...`, 'info');
    pollListenBrainzStatus(statusNode);
  } catch (err) {
    setListenBrainzBusy(false);
    setBanner(statusNode, err.message || 'Could not start ListenBrainz import.', 'err');
  }
}

function pollListenBrainzStatus(statusNode) {
  window.clearInterval(state.lbTimer);
  setListenBrainzBusy(true);
  state.lbTimer = window.setInterval(async () => {
    try {
      const st = await api.importStatus();
      const box = statusNode || (st.source === 'upload' ? $('history-upload-status') : $('lb-progress-box'));
      const importState = (st.state || '').toLowerCase();
      updateListenBrainzProgressBar(st);
      updateBackgroundTaskBanner(st);
      if (importState === 'running') {
        const pctLabel = typeof st.progressPercent === 'number' ? ` (${st.progressPercent}%)` : '';
        const detail = st.message || `${formatNumber(st.imported || 0)} new, ${formatNumber(st.alreadyImported || 0)} already synced, ${formatNumber(st.matched || 0)} matched.`;
        const label = st.source === 'upload' ? 'Importing archive' : 'Syncing ListenBrainz';
        setBanner(box, `${label}${pctLabel}... ${detail}`, 'info');
      } else {
        window.clearInterval(state.lbTimer);
        setListenBrainzBusy(false);
        if (importState === 'failed') {
          setBanner(box, st.message || 'Import failed.', 'err');
        } else if (importState === 'cancelled') {
          setBanner(box, st.message || 'Import cancelled.', 'warn');
        } else {
          setBanner(
            box,
            st.message || `Import complete: ${formatNumber(st.imported || 0)} new, ${formatNumber(st.alreadyImported || 0)} already synced, ${formatNumber(st.matched || 0)} matched.`,
            'ok',
          );
        }
        await refreshTaste();
      }
    } catch {
      window.clearInterval(state.lbTimer);
      setListenBrainzBusy(false);
      updateBackgroundTaskBanner(null);
    }
  }, 1500);
}

async function uploadHistoryArchive(file, statusNode) {
  if (!file) return;
  setBanner(statusNode, `Uploading ${file.name}...`, 'info');
  try {
    const res = await api.importHistoryFile(file);
    if ((res?.state || '').toLowerCase() === 'running') {
      updateBackgroundTaskBanner(res);
      setBanner(statusNode, `Uploaded ${file.name}. Importing in the background (safe to close this tab).`, 'info');
      pollListenBrainzStatus(statusNode);
      return;
    }
    setBanner(
      statusNode,
      `Imported ${formatNumber(res.imported)} plays (${formatNumber(res.matched)} matched).`,
      'ok',
    );
    await refreshTaste();
    await refreshOverview();
  } catch (err) {
    setBanner(statusNode, err.message || 'History import failed.', 'err');
  }
}

function wireDropzone(zoneId, inputId, statusId) {
  const zone = $(zoneId);
  const input = $(inputId);
  const status = $(statusId);
  if (!zone || !input) return;

  zone.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      input.click();
    }
  });
  zone.addEventListener('dragover', (e) => {
    e.preventDefault();
    zone.classList.add('is-drag');
  });
  zone.addEventListener('dragleave', () => zone.classList.remove('is-drag'));
  zone.addEventListener('drop', (e) => {
    e.preventDefault();
    zone.classList.remove('is-drag');
    const file = e.dataTransfer?.files?.[0];
    if (file) uploadHistoryArchive(file, status);
  });
  input.addEventListener('change', () => {
    const file = input.files?.[0];
    if (file) uploadHistoryArchive(file, status);
    input.value = '';
  });
}

async function refreshStatus() {
  try {
    state.status = await api.status();
  } catch {
    return;
  }
  renderTopStatusPill();
  renderOverviewStatusCards();
  renderOverviewFeatures();
  renderOverviewNowPlaying();
  renderPluginsSection();
  if (state.onboardingOpen) {
    updateOnboardingUi();
  }
}

async function refreshAll() {
  const [statusRes, settingsRes, autoRes, tasteRes] = await Promise.allSettled([
    api.status(),
    api.settings(),
    api.automation(),
    api.taste(),
  ]);

  if (statusRes.status === 'fulfilled') state.status = statusRes.value;
  if (settingsRes.status === 'fulfilled') state.settings = settingsRes.value;
  if (autoRes.status === 'fulfilled') state.automation = autoRes.value;
  if (tasteRes.status === 'fulfilled') state.taste = tasteRes.value;

  syncSettingsForms();
  renderTopStatusPill();
  renderOverviewStatusCards();
  renderOverviewFeatures();
  renderOverviewStats();
  renderPluginsSection();
  renderPersonalMixCards();
  refreshOverviewActivityPreview();

  if (isMelodyBridgeConfigured()) {
    try {
      state.activity = await api.activityDownloads();
    } catch {
      state.activity = null;
    }
    try {
      state.mbDownloads = await api.melodyBridgeDownloads();
      if ($('ov-mb-retention')) $('ov-mb-retention').value = state.mbDownloads.retentionDays ?? 14;
      if ($('ov-mb-max-gb')) $('ov-mb-max-gb').value = state.mbDownloads.maxGb ?? 10;
      renderOverviewFeatures();
    } catch {
      // Optional MelodyBridge storage budget read.
    }
  } else {
    state.activity = { configured: false, warnings: [] };
  }
  renderPreflightWarnings();
  renderActivityStrip();
}

function startBackgroundPolling() {
  window.clearInterval(state.pollTimer);
  state.pollTimer = window.setInterval(async () => {
    if (document.hidden) return;
    state.pollTick += 1;
    const noServers = !(state.status?.servers?.length);
    const shouldPollStatus = state.onboardingOpen
      || noServers
      || state.view === 'overview'
      || (state.view === 'settings' && state.settingsCategory === 'plugins');

    if (shouldPollStatus) {
      await refreshStatus();
    }

    if (state.view === 'overview') {
      await refreshOverviewActivityPreview();
      if (state.pollTick % 2 === 0) {
        try {
          const [tasteRes, autoRes] = await Promise.allSettled([api.taste(), api.automation()]);
          if (tasteRes.status === 'fulfilled') state.taste = tasteRes.value;
          if (autoRes.status === 'fulfilled') state.automation = autoRes.value;
          renderOverviewStats();
          renderOverviewFeatures();
        } catch {
          // Ignore transient poll errors.
        }
      }
      if (isMelodyBridgeConfigured()) {
        try {
          state.activity = await api.activityDownloads();
          renderActivityStrip();
        } catch {
          // Ignore transient offline error during poll.
        }
      }
    }

    if (state.view === 'activity' && !document.querySelector('#act-events-list details.activity-raw-box[open]')) {
      await refreshActivityView();
    }

    if (state.view === 'taste' && state.pollTick % 3 === 0) {
      const activeTag = document.activeElement?.tagName;
      if (activeTag !== 'INPUT' && activeTag !== 'SELECT' && activeTag !== 'TEXTAREA') {
        await refreshTaste();
      }
    }
  }, 4000);
}

function setFeedbackTab(tab) {
  state.feedbackTab = tab === 'feature' ? 'feature' : 'bug';
  for (const btn of document.querySelectorAll('[data-feedback-tab]')) {
    const active = btn.dataset.feedbackTab === state.feedbackTab;
    btn.classList.toggle('is-active', active);
    btn.setAttribute('aria-selected', String(active));
  }
  if ($('feedback-bug-form')) $('feedback-bug-form').hidden = state.feedbackTab !== 'bug';
  if ($('feedback-feature-form')) $('feedback-feature-form').hidden = state.feedbackTab !== 'feature';
}

function openFeedbackModal(tab = 'bug') {
  const modal = $('feedback-modal');
  if (!modal) return;
  setFeedbackTab(tab);
  setBanner($('fb-bug-status'), '', '');
  modal.hidden = false;
}

function closeFeedbackModal() {
  const modal = $('feedback-modal');
  if (modal) modal.hidden = true;
}

function triggerDiagnosticsDownload() {
  const a = document.createElement('a');
  a.href = api.diagnosticsExportUrl();
  a.download = '';
  document.body.appendChild(a);
  a.click();
  a.remove();
}

function wireEvents() {
  for (const btn of document.querySelectorAll('.nav-btn[data-nav]')) {
    btn.addEventListener('click', () => setView(btn.dataset.nav));
  }
  document.querySelector('[data-brand-link]')?.addEventListener('click', (e) => {
    e.preventDefault();
    setView('overview');
  });

  for (const btn of document.querySelectorAll('[data-goto-settings]')) {
    btn.addEventListener('click', () => setView('settings', btn.dataset.gotoSettings));
  }
  for (const btn of document.querySelectorAll('[data-goto-explore]')) {
    btn.addEventListener('click', () => {
      setView('explore');
      setExploreTab(btn.dataset.gotoExplore || 'radio');
    });
  }
  for (const btn of document.querySelectorAll('[data-goto-taste]')) {
    btn.addEventListener('click', () => setView('taste'));
  }

  for (const btn of document.querySelectorAll('[data-drawer-toggle]')) {
    btn.addEventListener('click', () => {
      const targetId = btn.dataset.drawerToggle;
      const panel = $(targetId);
      if (!panel) return;
      const open = panel.hidden;
      panel.hidden = !open;
      btn.setAttribute('aria-expanded', String(open));
      btn.textContent = open ? 'Close' : 'Configure';
    });
  }

  $('theme-toggle')?.addEventListener('click', () => {
    const order = ['midnight-navy', 'glacier-light', 'porcelain-rose', 'charcoal-crimson', 'high-contrast-aaa'];
    const cur = window.melodyTheme?.getUiTheme ? window.melodyTheme.getUiTheme() : 'midnight-navy';
    const next = order[(order.indexOf(cur) + 1) % order.length];
    setUiTheme(next);
  });
  $('set-toggle-theme-btn')?.addEventListener('click', () => {
    const cur = window.melodyTheme ? window.melodyTheme.getTheme() : 'dark';
    setTheme(cur === 'dark' ? 'light' : 'dark');
  });
  for (const btn of document.querySelectorAll('[data-ui-theme-btn]')) {
    btn.addEventListener('click', () => setUiTheme(btn.dataset.uiThemeBtn));
  }
  for (const btn of document.querySelectorAll('[data-ov-tab]')) {
    btn.addEventListener('click', () => setOverviewTab(btn.dataset.ovTab));
  }
  for (const btn of document.querySelectorAll('[data-open-help]')) {
    btn.addEventListener('click', () => {
      closeMobileSidebar();
      openHelpDrawer(btn.dataset.openHelp || 'overview');
    });
  }
  for (const btn of document.querySelectorAll('[data-help-topic]')) {
    btn.addEventListener('click', () => openHelpDrawer(btn.dataset.helpTopic));
  }
  for (const btn of document.querySelectorAll('[data-popover]')) {
    btn.addEventListener('click', (e) => {
      e.stopPropagation();
      togglePopover(btn.dataset.popover);
    });
  }
  document.addEventListener('click', (e) => {
    if (state.openPopoverTopic && !e.target.closest('.popover-anchor')) {
      closeAllPopovers();
    }
  });
  $('set-toggle-plugin-guide')?.addEventListener('click', () => {
    const panel = $('set-plugin-install-panel');
    state.pluginGuideExpanded = panel ? panel.hidden : true;
    renderPluginsSection();
  });
  $('set-copy-hub-url-nd')?.addEventListener('click', () => {
    copyText($('set-hub-url-nd')?.value || window.location.origin, 'MelodyBrain server URL copied');
  });
  $('help-drawer-close')?.addEventListener('click', closeHelpDrawer);
  $('mobile-setup-guide-btn')?.addEventListener('click', () => {
    closeMobileSidebar();
    openOnboarding(1);
  });
  $('ov-now-radio-btn')?.addEventListener('click', async () => {
    const btn = $('ov-now-radio-btn');
    const trackIdRaw = btn?.dataset?.seedTrackId;
    const artist = btn?.dataset?.seedArtist || '';
    const title = btn?.dataset?.seedTitle || '';
    setView('explore');
    setExploreTab('radio');
    if (trackIdRaw) {
      selectRadioSeed({ trackId: Number(trackIdRaw), artistName: artist, title });
      runRadio();
    } else if (artist || title) {
      const q = `${artist} ${title}`.trim();
      if ($('radio-search')) $('radio-search').value = q;
      try {
        const res = await api.search(q, 1);
        const first = (Array.isArray(res) ? res : (res?.items || res?.tracks || []))[0];
        if (first) {
          selectRadioSeed(first);
          runRadio();
        }
      } catch {
        // Leave search query populated so user can pick manually.
      }
    }
  });
  $('mobile-menu-btn')?.addEventListener('click', openMobileSidebar);
  $('sidebar-close-btn')?.addEventListener('click', closeMobileSidebar);
  $('sidebar-backdrop')?.addEventListener('click', closeMobileSidebar);
  for (const btn of document.querySelectorAll('[data-theme-pref-btn]')) {
    btn.addEventListener('click', () => setTheme(btn.dataset.themePrefBtn));
  }
  for (const btn of document.querySelectorAll('[data-accent-btn]')) {
    btn.addEventListener('click', () => {
      if (window.melodyTheme) window.melodyTheme.setAccent(btn.dataset.accentBtn);
      syncThemeUi();
    });
  }
  for (const btn of document.querySelectorAll('[data-goto-nav]')) {
    btn.addEventListener('click', () => setView(btn.dataset.gotoNav));
  }
  for (const btn of document.querySelectorAll('[data-set-plugin-guide]')) {
    btn.addEventListener('click', () => setPluginGuideTab(btn.dataset.setPluginGuide));
  }
  for (const btn of document.querySelectorAll('[data-act-cat]')) {
    btn.addEventListener('click', () => {
      state.activityCategory = btn.dataset.actCat || 'all';
      for (const b of document.querySelectorAll('[data-act-cat]')) {
        b.classList.toggle('is-active', b === btn);
      }
      refreshActivityView();
    });
  }
  $('act-search-input')?.addEventListener('input', (e) => {
    state.activitySearch = e.target.value || '';
    refreshActivityView();
  });
  $('act-dev-mode')?.addEventListener('change', (e) => {
    state.activityDevMode = Boolean(e.target.checked);
    refreshActivityView();
  });
  $('act-refresh-btn')?.addEventListener('click', refreshActivityView);

  $('open-setup-guide')?.addEventListener('click', () => openOnboarding(1));
  $('set-open-guide-btn')?.addEventListener('click', () => openOnboarding(1));
  $('ob-close-btn')?.addEventListener('click', () => closeOnboarding(true));
  $('ob-prev-btn')?.addEventListener('click', () => {
    state.onboardingStep -= 1;
    updateOnboardingUi();
  });
  $('ob-next-btn')?.addEventListener('click', () => {
    state.onboardingStep += 1;
    updateOnboardingUi();
  });
  $('ob-finish-btn')?.addEventListener('click', async () => {
    const obUser = ($('ob-lb-username')?.value || '').trim();
    const obToken = ($('ob-lb-token')?.value || '').trim();
    if (obUser && state.settings) {
      try {
        state.settings = await api.saveSettings({
          ...state.settings,
          listenBrainzUsername: obUser,
          listenBrainzToken: obToken || null,
          listenBrainzIncremental: true,
          listenBrainzAutoSyncEnabled: true,
          listenBrainzSyncIntervalHours: state.settings.listenBrainzSyncIntervalHours || 24,
        });
        syncSettingsForms();
      } catch {
        // Closing onboarding should still succeed if settings save fails.
      }
    }
    closeOnboarding(true);
  });
  $('onboarding-modal')?.addEventListener('click', (e) => {
    if (e.target === $('onboarding-modal')) closeOnboarding(true);
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') {
      if (state.openPopoverTopic) closeAllPopovers();
      else if (state.onboardingOpen) closeOnboarding(true);
      else if (state.helpDrawerOpen) closeHelpDrawer();
    }
  });
  for (const pill of document.querySelectorAll('[data-ob-step]')) {
    pill.addEventListener('click', () => {
      state.onboardingStep = Number(pill.dataset.obStep || 1);
      updateOnboardingUi();
    });
  }

  for (const btn of document.querySelectorAll('[data-ob-tier]')) {
    btn.addEventListener('click', () => {
      state.onboardingTier = btn.dataset.obTier;
      updateOnboardingUi();
    });
  }
  $('ob-install-model-btn')?.addEventListener('click', installOnboardingModel);

  for (const tab of document.querySelectorAll('[data-ob-server-tab]')) {
    tab.addEventListener('click', () => {
      state.onboardingServerTab = tab.dataset.obServerTab;
      updateOnboardingUi();
    });
  }
  $('ob-copy-jf-manifest-btn')?.addEventListener('click', () => {
    copyText($('ob-jf-manifest-url')?.value || DEFAULT_JF_MANIFEST_URL, 'Jellyfin manifest URL copied');
  });
  $('ob-copy-hub-btn')?.addEventListener('click', () => {
    copyText($('ob-hub-url')?.value || window.location.origin, 'MelodyBrain server URL copied');
  });
  $('ob-copy-hub-nd-btn')?.addEventListener('click', () => {
    copyText($('ob-hub-url-nd')?.value || window.location.origin, 'MelodyBrain server URL copied');
  });

  $('ob-lb-sync-btn')?.addEventListener('click', () => {
    startListenBrainzImport({
      username: $('ob-lb-username')?.value,
      token: $('ob-lb-token')?.value,
      incremental: true,
      saveCredentials: true,
      statusNode: $('ob-history-msg'),
    });
  });

  $('ob-goto-zip-import')?.addEventListener('click', () => {
    closeOnboarding(true);
    setView('taste');
  });

  const saveAndTestOnboardingMb = async (urlInputId, statusNode) => {
    const url = ($(urlInputId)?.value || '').trim();
    if (!url) {
      setBanner(statusNode, 'Leave blank to skip MelodyBridge setup.', 'info');
      return;
    }
    try {
      const test = await api.testDownloader({ provider: 'melodybridge', url });
      if (test.ok) {
        if (state.settings) {
          state.settings = await api.saveSettings({
            ...state.settings,
            downloaderProvider: 'melodybridge',
            downloaderUrl: url,
            autoPrefetchMissing: Boolean($('ob-auto-prefetch')?.checked),
          });
          await refreshStatus();
          syncSettingsForms();
          refreshOverview();
          updateOnboardingUi();
        }
        setBanner(statusNode, test.message || 'Connected to MelodyBridge and saved.', 'ok');
      } else {
        setBanner(statusNode, test.message || 'Could not reach MelodyBridge.', 'err');
      }
    } catch (err) {
      setBanner(statusNode, err.message || 'MelodyBridge test failed.', 'err');
    }
  };

  $('ob-mb-test-btn')?.addEventListener('click', () => saveAndTestOnboardingMb('ob-mb-url', $('ob-mb-test-msg')));
  $('ob-mb-retest-btn')?.addEventListener('click', () => saveAndTestOnboardingMb('ob-mb-url-connected', $('ob-mb-test-msg')));

  $('ob-mb-autodetect-btn')?.addEventListener('click', async () => {
    const msg = $('ob-mb-test-msg');
    setBanner(msg, 'Searching Docker and localhost for MelodyBridge...', 'info');
    try {
      const res = await api.autoDetectDownloader();
      if (res.ok) {
        await refreshAll();
        updateOnboardingUi();
        showToast(res.message || 'MelodyBridge auto-detected.', 'ok');
      } else {
        setBanner(msg, res.message || 'No MelodyBridge instance found.', 'warn');
      }
    } catch (err) {
      setBanner(msg, err.message || 'Auto-detect failed.', 'err');
    }
  });

  $('ob-auto-prefetch')?.addEventListener('change', (e) => {
    if (isMelodyBridgeConfigured()) {
      saveQuickSettings({ autoPrefetchMissing: e.target.checked }, 'Auto-download updated.');
    }
  });

  $('set-dl-autodetect-btn')?.addEventListener('click', async () => {
    const msg = $('set-dl-test-result');
    setBanner(msg, 'Searching Docker and localhost for MelodyBridge...', 'info');
    try {
      const res = await api.autoDetectDownloader();
      if (res.ok) {
        await refreshAll();
        await refreshMelodyBridgeSettingsUi();
        setBanner(msg, res.message || 'MelodyBridge auto-detected.', 'ok');
      } else {
        setBanner(msg, res.message || 'No MelodyBridge instance found.', 'warn');
      }
    } catch (err) {
      setBanner(msg, err.message || 'Auto-detect failed.', 'err');
    }
  });

  // Overview switches & inline drawers
  $('ov-toggle-smart-queue')?.addEventListener('change', (e) => {
    saveQuickSettings({ smartQueueEnabled: e.target.checked }, 'Smart Queue updated.');
  });
  $('ov-toggle-smart-shuffle')?.addEventListener('change', (e) => {
    saveQuickSettings({ smartShuffleLiveEnabled: e.target.checked }, 'Smart Shuffle updated.');
  });
  $('ov-toggle-personalization')?.addEventListener('change', (e) => {
    saveQuickSettings({ personalizationEnabled: e.target.checked }, 'Personal Reranking updated.');
  });
  $('ov-toggle-auto-prefetch')?.addEventListener('change', (e) => {
    saveQuickSettings({ autoPrefetchMissing: e.target.checked }, 'Auto-download updated.');
  });

  $('drawer-smart-queue')?.addEventListener('submit', (e) => {
    e.preventDefault();
    saveQuickSettings({
      smartQueueTriggerPercent: Number($('set-smart-queue-trigger')?.value || 50),
      smartQueueBatchSize: Number($('set-smart-queue-batch')?.value || 4),
      smartQueueFamiliarityMix: Number($('set-smart-queue-fam')?.value ?? 50),
    }, 'Smart Queue threshold saved.');
  });

  $('drawer-smart-shuffle')?.addEventListener('submit', (e) => {
    e.preventDefault();
    const every = Number($('set-smart-shuffle-every')?.value || 3);
    saveQuickSettings({
      smartShuffleInsertEvery: every,
      smartShuffleInsertInterval: every,
      smartShuffleFamiliarityMix: Number($('set-smart-shuffle-fam')?.value ?? 60),
    }, 'Smart Shuffle settings saved.');
  });

  $('drawer-personalization')?.addEventListener('submit', (e) => {
    e.preventDefault();
    saveQuickSettings({
      trackingEnabled: Boolean($('set-tracking-enabled')?.checked),
      timeOfDayAwareness: Boolean($('set-time-of-day')?.checked),
      rerankerPreset: $('set-reranker-preset')?.value || 'balanced',
      earlySkipSeconds: Number($('set-early-skip')?.value || 3),
      familiarityMix: Number($('set-familiarity-mix')?.value ?? 60),
    }, 'Personalization rules saved.');
  });

  $('drawer-auto-download')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    await saveQuickSettings({
      autoPrefetchDailyLimit: Number($('ov-auto-prefetch-limit')?.value || 20),
    }, 'Auto-download cap saved.');
    if (isMelodyBridgeConfigured()) {
      const maxGb = Number($('ov-mb-max-gb')?.value || 10);
      const retentionDays = Number($('ov-mb-retention')?.value || 14);
      try {
        const updated = await api.saveMelodyBridgeDownloads({ retentionDays, maxGb });
        state.mbDownloads = updated || { retentionDays, maxGb };
        if ($('set-mb-max-gb')) $('set-mb-max-gb').value = state.mbDownloads.maxGb ?? maxGb;
        if ($('set-mb-retention')) $('set-mb-retention').value = state.mbDownloads.retentionDays ?? retentionDays;
        renderOverviewFeatures();
        showToast('Storage budget saved.', 'ok', 2200);
      } catch (err) {
        showToast(err.message || 'Could not update MelodyBridge storage budget.', 'err');
      }
    }
  });

  $('drawer-scheduled-mixes')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      state.automation = await api.saveAutomation({
        discoverWeeklyEnabled: Boolean($('auto-dw-enabled')?.checked),
        discoverWeeklyDay: $('auto-dw-day')?.value || 'Monday',
        discoverWeeklyTime: $('auto-dw-time')?.value || '06:00',
        dailyMixesEnabled: Boolean($('auto-dm-enabled')?.checked),
        dailyMixesTime: $('auto-dm-time')?.value || '05:00',
        smartShuffleEnabled: Boolean($('auto-smart-shuffle')?.checked),
        autoDownloadMissing: Boolean($('auto-dl-missing')?.checked),
        maxDownloadsPerRun: Number($('auto-dl-max')?.value || 15),
      });
      renderOverviewFeatures();
      renderPersonalMixCards();
      showToast('Scheduled mixes saved.', 'ok');
    } catch (err) {
      showToast(err.message || 'Could not save schedules.', 'err');
    }
  });

  $('auto-dw-run-btn')?.addEventListener('click', async () => {
    try {
      const res = await api.runAutomation('discover-weekly');
      state.automation = await api.automation();
      renderOverviewFeatures();
      renderPersonalMixCards();
      if (res.status === 'failed') {
        showToast(res.error || 'Discover Weekly run failed.', 'err');
      } else {
        showToast(`Discover Weekly run finished (${res.trackCount || 0} tracks).`, 'ok');
      }
    } catch (err) {
      showToast(err.message || 'Run failed.', 'err');
    }
  });
  $('auto-dm-run-btn')?.addEventListener('click', async () => {
    try {
      const res = await api.runAutomation('daily-mixes');
      state.automation = await api.automation();
      renderOverviewFeatures();
      renderPersonalMixCards();
      if (res.status === 'failed') {
        showToast(res.error || 'Daily Mixes run failed.', 'err');
      } else {
        showToast(`Daily Mixes run finished (${res.trackCount || 0} tracks).`, 'ok');
      }
    } catch (err) {
      showToast(err.message || 'Run failed.', 'err');
    }
  });

  $('ov-open-playlists-btn')?.addEventListener('click', () => setView('playlists'));
  $('ov-run-discover')?.addEventListener('click', () => {
    setView('explore');
    setExploreTab('mixes');
    loadPersonalMix('discover_weekly');
  });
  $('ov-run-daily')?.addEventListener('click', () => {
    setView('explore');
    setExploreTab('mixes');
    loadPersonalMix('daily_mix');
  });

  wireSearchBox('ov-quick-search', 'ov-quick-results', (track) => {
    setView('explore');
    setExploreTab('radio');
    selectRadioSeed(track);
    runRadio();
  });

  // Explore
  for (const btn of document.querySelectorAll('#explore-module-tabs [data-explore-tab]')) {
    btn.addEventListener('click', () => setExploreTab(btn.dataset.exploreTab));
  }
  wireSearchBox('radio-search', 'radio-suggestions', (track) => selectRadioSeed(track));
  $('radio-run-btn')?.addEventListener('click', runRadio);
  const syncRadioPresetChips = () => {
    const val = Number($('radio-familiarity')?.value ?? 50);
    for (const chip of document.querySelectorAll('[data-radio-fam]')) {
      chip.classList.toggle('is-active', Number(chip.dataset.radioFam) === val);
    }
  };
  $('radio-familiarity')?.addEventListener('input', () => {
    syncSliderLabels();
    syncRadioPresetChips();
  });
  for (const chip of document.querySelectorAll('[data-radio-fam]')) {
    chip.addEventListener('click', () => {
      const targetVal = Number(chip.dataset.radioFam ?? 50);
      if ($('radio-familiarity')) $('radio-familiarity').value = targetVal;
      if ($('radio-include-missing')) $('radio-include-missing').checked = targetVal < 100;
      syncSliderLabels();
      syncRadioPresetChips();
    });
  }
  $('mix-refresh-btn')?.addEventListener('click', () => loadPersonalMix(state.activeMixType));
  $('mix-save-playlist-btn')?.addEventListener('click', sendCurrentMixToServer);

  // Taste & History
  $('lb-save-btn')?.addEventListener('click', async () => {
    try {
      await saveListenBrainzSettings({ showToastOnSuccess: true });
    } catch (err) {
      showToast(err.message || 'Could not save ListenBrainz settings.', 'err');
    }
  });
  $('lb-test-btn')?.addEventListener('click', async () => {
    const box = $('lb-progress-box');
    setBanner(box, 'Testing ListenBrainz connection...', 'info');
    try {
      const res = await api.testListenBrainz({
        username: $('lb-username')?.value || '',
        token: ($('lb-token')?.value || '').trim() || null,
      });
      setBanner(box, res.message || (res.ok ? 'Connected.' : 'Failed.'), res.ok ? 'ok' : 'err');
    } catch (err) {
      setBanner(box, err.message || 'Connection test failed.', 'err');
    }
  });
  $('lb-sync-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await saveListenBrainzSettings({ showToastOnSuccess: false });
    } catch {
      // Non-fatal.
    }
    startListenBrainzImport({
      username: $('lb-username')?.value,
      token: $('lb-token')?.value,
      incremental: $('lb-incremental')?.checked ?? true,
      statusNode: $('lb-progress-box'),
    });
  });
  $('lb-cancel-btn')?.addEventListener('click', async () => {
    try {
      await api.importCancel();
      window.clearInterval(state.lbTimer);
      setListenBrainzBusy(false);
      if ($('lb-cancel-btn')) $('lb-cancel-btn').hidden = true;
      setBanner($('lb-progress-box'), 'ListenBrainz import cancelled.', 'warn');
    } catch {
      setListenBrainzBusy(false);
    }
  });
  wireDropzone('history-dropzone', 'history-file-input', 'history-upload-status');

  // Playlist Studio
  $('playlist-refresh-btn')?.addEventListener('click', refreshPlaylistsView);
  $('playlist-mobile-select')?.addEventListener('change', (e) => {
    const raw = e.target.value || '';
    const idx = raw.indexOf('::');
    if (idx < 0) return;
    const srvId = raw.slice(0, idx);
    const plId = raw.slice(idx + 2);
    const matched = state.playlists.find(
      (p) => (p.id || p.playlistId) === plId && (p.serverId || '') === srvId,
    );
    if (!matched) return;
    state.selectedPlaylist = {
      serverId: matched.serverId || '',
      playlistId: plId,
      name: matched.name,
      provider: matched.provider || matched.serverType || 'plugin',
      trackCount: matched.trackCount,
    };
    state.playlistPreview = null;
    state.droppedTrackIds.clear();
    const rail = $('playlist-rail');
    if (rail) {
      const items = [...rail.querySelectorAll('.playlist-rail-item')];
      const matchIdx = state.playlists.indexOf(matched);
      items.forEach((child, i) => {
        const active = i === matchIdx;
        child.classList.toggle('is-active', active);
        child.setAttribute('aria-selected', String(active));
      });
    }
    loadSelectedPlaylist();
  });
  for (const btn of document.querySelectorAll('[data-pl-action]')) {
    btn.addEventListener('click', () => {
      state.plAction = btn.dataset.plAction;
      state.playlistPreview = null;
      state.droppedTrackIds.clear();
      updatePlaylistActionModeUi();
      renderPlaylistPreview();
    });
  }
  $('pl-bpm-enabled')?.addEventListener('change', () => {
    updatePlaylistActionModeUi();
  });
  for (const btn of [ $('pl-bpm-mode-range'), $('pl-bpm-mode-exact') ]) {
    btn?.addEventListener('click', () => {
      state.plBpmMode = btn.dataset.bpmMode === 'exact' ? 'exact' : 'range';
      updatePlaylistActionModeUi();
    });
  }
  for (const chip of document.querySelectorAll('.bpm-chip')) {
    chip.addEventListener('click', () => {
      const min = Number(chip.dataset.bpmMin);
      const max = Number(chip.dataset.bpmMax);
      const mode = chip.dataset.bpmMode === 'exact' ? 'exact' : 'range';
      state.plBpmMode = mode;
      if ($('pl-bpm-min')) $('pl-bpm-min').value = min;
      if ($('pl-bpm-max')) $('pl-bpm-max').value = max;
      if ($('pl-bpm-exact')) $('pl-bpm-exact').value = min;
      for (const c of document.querySelectorAll('.bpm-chip')) {
        c.classList.toggle('is-active', c === chip);
      }
      updatePlaylistActionModeUi();
    });
  }
  for (const id of ['pl-bpm-min', 'pl-bpm-max', 'pl-bpm-exact']) {
    $(id)?.addEventListener('input', () => {
      for (const c of document.querySelectorAll('.bpm-chip')) {
        c.classList.remove('is-active');
      }
      updatePlaylistApplyButtonLabel();
    });
  }
  $('pl-detect-bpm-btn')?.addEventListener('click', detectSelectedPlaylistBpm);
  for (const btn of document.querySelectorAll('[data-pl-source]')) {
    btn.addEventListener('click', () => {
      state.plMusicSource = btn.dataset.plSource || 'mix';
      updatePlaylistActionModeUi();
    });
  }
  $('pl-target-name')?.addEventListener('input', updatePlaylistApplyButtonLabel);
  $('pl-copy-toggle')?.addEventListener('change', updatePlaylistApplyButtonLabel);
  $('pl-familiarity')?.addEventListener('input', syncSliderLabels);
  $('pl-preview-btn')?.addEventListener('click', () => runPlaylistAction(true));
  $('pl-apply-btn')?.addEventListener('click', () => runPlaylistAction(false));

  // Sliders
  $('set-smart-queue-fam')?.addEventListener('input', syncSliderLabels);
  $('set-smart-shuffle-fam')?.addEventListener('input', syncSliderLabels);
  $('set-familiarity-mix')?.addEventListener('input', syncSliderLabels);

  // Settings tabs
  for (const btn of document.querySelectorAll('[data-settings-cat]')) {
    btn.addEventListener('click', () => setSettingsCategory(btn.dataset.settingsCat));
  }

  $('settings-model-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!state.settings) return;
    try {
      state.settings = await api.saveSettings({
        ...state.settings,
        modelTier: $('set-model-tier')?.value || 'lite',
        updateChannel: $('set-update-channel')?.value || 'beta',
      });
      showToast('Model settings saved.', 'ok');
    } catch (err) {
      showToast(err.message || 'Could not save model settings.', 'err');
    }
  });

  $('set-check-update-btn')?.addEventListener('click', async () => {
    const statusNode = $('set-update-status');
    setBanner(statusNode, 'Checking manifest...', 'info');
    try {
      const check = await api.updaterCheck({
        tier: $('set-model-tier')?.value || 'lite',
        channel: $('set-update-channel')?.value || 'beta',
      });
      const applyBtn = $('set-apply-update-btn');
      if (applyBtn) applyBtn.disabled = false;
      const latestVer = check.remote?.version || check.latestVersion || check.tier;
      const currentVer = check.current?.version || check.currentVersion || 'active';
      setBanner(
        statusNode,
        check.updateAvailable
          ? `Update available: ${latestVer}`
          : `Bundle is up to date (${currentVer}).`,
        check.updateAvailable ? 'info' : 'ok',
      );
    } catch (err) {
      setBanner(statusNode, err.message || 'Manifest check failed.', 'err');
    }
  });

  $('set-apply-update-btn')?.addEventListener('click', async () => {
    const statusNode = $('set-update-status');
    setBanner(statusNode, 'Downloading and applying bundle...', 'info');
    try {
      await api.updaterApply({
        tier: $('set-model-tier')?.value || 'lite',
        channel: $('set-update-channel')?.value || 'beta',
      });
      await refreshAll();
      setBanner(statusNode, 'Bundle updated and loaded.', 'ok');
    } catch (err) {
      setBanner(statusNode, err.message || 'Bundle update failed.', 'err');
    }
  });

  $('download-target-playlist-select')?.addEventListener('change', (e) => {
    if ($('download-target-playlist')) {
      $('download-target-playlist').value = e.target.value || 'downloads';
    }
  });
  $('download-target-playlist')?.addEventListener('input', () => {
    renderMelodyBridgePlaylistDropdown(state.mbPlaylists);
  });

  $('set-dl-test-btn')?.addEventListener('click', async () => {
    const url = ($('set-dl-url')?.value || '').trim();
    const msg = $('set-dl-test-result');
    if (!url) {
      setBanner(msg, 'Leave blank to skip MelodyBridge setup.', 'info');
      return;
    }
    const provider = $('set-dl-provider')?.value === 'webhook' ? 'webhook' : 'melodybridge';
    setBanner(msg, 'Testing connection...', 'info');
    try {
      const res = await api.testDownloader({ provider, url });
      setBanner(msg, res.message || (res.ok ? 'Connected.' : 'Failed.'), res.ok ? 'ok' : 'err');
    } catch (err) {
      setBanner(msg, err.message || 'Connection test failed.', 'err');
    }
  });

  $('settings-downloader-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!state.settings) return;
    const url = ($('set-dl-url')?.value || '').trim();
    const advProvider = $('set-dl-provider')?.value || 'none';
    const provider = !url
      ? 'none'
      : (advProvider === 'webhook' ? 'webhook' : 'melodybridge');

    const selectedPlaylist = ($('download-target-playlist')?.value || $('download-target-playlist-select')?.value || 'downloads').trim() || 'downloads';
    try {
      state.settings = await api.saveSettings({
        ...state.settings,
        downloaderProvider: provider,
        downloaderUrl: url || null,
        downloaderPublicUrl: ($('downloader-public-url')?.value || '').trim() || null,
        downloadFormat: $('set-dl-format')?.value || 'default',
        downloadTarget: $('set-dl-target')?.value || 'discovery',
        downloadTargetPlaylist: selectedPlaylist,
        autoPrefetchMissing: Boolean(url) && Boolean($('set-auto-prefetch')?.checked),
        autoPrefetchDailyLimit: Number($('set-auto-prefetch-limit')?.value || 20),
        autoRefreshAfterDownload: Boolean($('set-auto-refresh-download')?.checked),
      });
      await refreshAll();
      await refreshMelodyBridgeSettingsUi();
      showToast(url ? 'MelodyBridge settings saved.' : 'MelodyBridge disabled.', 'ok');
    } catch (err) {
      showToast(err.message || 'Could not save MelodyBridge settings.', 'err');
    }
  });

  $('settings-cleanup-form')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const retentionDays = Number($('set-mb-retention')?.value || 14);
    const maxGb = Number($('set-mb-max-gb')?.value || 10);
    try {
      const updated = await api.saveMelodyBridgeDownloads({ retentionDays, maxGb });
      state.mbDownloads = updated || { retentionDays, maxGb };
      if ($('ov-mb-retention')) $('ov-mb-retention').value = state.mbDownloads.retentionDays ?? retentionDays;
      if ($('ov-mb-max-gb')) $('ov-mb-max-gb').value = state.mbDownloads.maxGb ?? maxGb;
      renderOverviewFeatures();
      showToast('MelodyBridge retention settings updated.', 'ok');
    } catch (err) {
      showToast(err.message || 'Could not update retention settings.', 'err');
    }
  });

  // Global background task banner
  $('bg-task-open-btn')?.addEventListener('click', () => setView('taste'));
  $('bg-task-cancel-btn')?.addEventListener('click', async () => {
    try {
      await api.importCancel();
      window.clearInterval(state.lbTimer);
      setListenBrainzBusy(false);
      updateBackgroundTaskBanner(null);
      showToast('Import cancelled.', 'warn');
    } catch {
      updateBackgroundTaskBanner(null);
    }
  });

  // Feedback / Bug Report modal
  for (const btn of document.querySelectorAll('[data-open-feedback]')) {
    btn.addEventListener('click', () => {
      closeMobileSidebar();
      openFeedbackModal('bug');
    });
  }
  $('feedback-close-btn')?.addEventListener('click', closeFeedbackModal);
  $('feedback-modal')?.addEventListener('click', (e) => {
    if (e.target === $('feedback-modal')) closeFeedbackModal();
  });
  for (const tab of document.querySelectorAll('[data-feedback-tab]')) {
    tab.addEventListener('click', () => setFeedbackTab(tab.dataset.feedbackTab));
  }
  $('fb-download-only-btn')?.addEventListener('click', () => {
    triggerDiagnosticsDownload();
    setBanner($('fb-bug-status'), 'Diagnostics JSON downloaded (tokens and API keys redacted).', 'ok');
  });
  $('feedback-bug-form')?.addEventListener('submit', (e) => {
    e.preventDefault();
    const title = ($('fb-bug-title')?.value || '').trim();
    const desc = ($('fb-bug-desc')?.value || '').trim();
    if (!title || !desc) return;
    triggerDiagnosticsDownload();
    const body = `${desc}\n\n---\nPlease drag and drop the downloaded \`melodybrain-diagnostics-*.json\` file into this box before submitting (tokens and API keys are redacted automatically).`;
    const url = `https://github.com/warreth/MelodyBrain/issues/new?template=bug_report.yml&labels=bug&title=${encodeURIComponent(title)}&description=${encodeURIComponent(body)}`;
    window.open(url, '_blank', 'noopener,noreferrer');
    setBanner($('fb-bug-status'), 'Diagnostics JSON downloaded and GitHub issue tab opened. Attach the downloaded file before submitting.', 'ok');
  });
  $('feedback-feature-form')?.addEventListener('submit', (e) => {
    e.preventDefault();
    const title = ($('fb-feat-title')?.value || '').trim();
    const desc = ($('fb-feat-desc')?.value || '').trim();
    if (!title || !desc) return;
    const url = `https://github.com/warreth/MelodyBrain/issues/new?template=feature_request.yml&labels=enhancement&title=${encodeURIComponent(title)}&description=${encodeURIComponent(desc)}`;
    window.open(url, '_blank', 'noopener,noreferrer');
    closeFeedbackModal();
  });

  $('set-copy-hub-url')?.addEventListener('click', () => {
    copyText($('set-hub-url')?.value || window.location.origin, 'MelodyBrain server URL copied');
  });
  $('set-copy-jf-manifest')?.addEventListener('click', () => {
    copyText($('set-jf-manifest-url')?.value || DEFAULT_JF_MANIFEST_URL, 'Jellyfin manifest URL copied');
  });

  window.addEventListener('focus', refreshStatus);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) refreshStatus();
  });
}

async function init() {
  initTheme();
  wireEvents();
  await refreshAll();
  startBackgroundPolling();

  // Re-attach to any running background import even after closing/reopening the tab.
  try {
    const importSt = await api.importStatus();
    if ((importSt?.state || '').toLowerCase() === 'running') {
      updateBackgroundTaskBanner(importSt);
      pollListenBrainzStatus(importSt.source === 'upload' ? $('history-upload-status') : $('lb-progress-box'));
    }
  } catch {
    // Non-fatal startup check.
  }

  const shouldOpenOnboarding = !state.status?.modelReady
    && localStorage.getItem(STORAGE_ONBOARDING_DONE) !== '1';
  if (shouldOpenOnboarding) {
    openOnboarding(1);
  }
}

init();
