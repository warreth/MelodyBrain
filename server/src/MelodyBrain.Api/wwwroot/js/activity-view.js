function createEl(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  return node;
}

function getDateGroupLabel(iso) {
  if (!iso) return 'Earlier';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return 'Earlier';
  const now = new Date();
  const startOfToday = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
  const startOfItem = new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
  const diffDays = Math.round((startOfToday - startOfItem) / 86400000);
  if (diffDays === 0) return 'Today';
  if (diffDays === 1) return 'Yesterday';
  return d.toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' });
}

function buildFingerprint(items, devMode, expandedIds, expandedTrackLists) {
  const rows = items.map((ev, idx) => {
    const key = String(ev.id || `${ev.createdAt || ''}-${ev.summary || ''}-${idx}`);
    const trackCount = Array.isArray(ev.tracks) ? ev.tracks.length : 0;
    return `${key}|${ev.status || ''}|${ev.summary || ''}|${trackCount}|${expandedIds.has(key) ? 1 : 0}|${expandedTrackLists.has(key) ? 1 : 0}`;
  });
  return `${devMode ? 1 : 0}::${rows.join(';')}`;
}

export function createActivityViewController({
  api,
  classifyActivitySource,
  dedupeActivityTracks,
  formatRelativeTime,
  expandedIds,
  expandedTrackLists,
  getState,
  onOpenActivity,
}) {
  let lastFingerprint = '';
  let searchTimer = null;

  const statusLabels = {
    in_library: 'In library',
    queued: 'Queued',
    downloading: 'Downloading',
    downloaded: 'Downloaded',
    recommended: 'Discovery',
    injected: 'Added to queue',
    failed: 'Failed',
  };

  function getEventKey(ev, idx) {
    return String(ev.id || `${ev.createdAt || ''}-${ev.summary || ''}-${idx}`);
  }

  function renderCards(container, items, { compact = false, devMode = false, force = false } = {}) {
    if (!container) return;
    if (!compact && !force) {
      const fp = buildFingerprint(Array.isArray(items) ? items : [], devMode, expandedIds, expandedTrackLists);
      if (fp === lastFingerprint) return;
      lastFingerprint = fp;
    }

    container.innerHTML = '';
    if (!Array.isArray(items) || items.length === 0) {
      container.appendChild(createEl(
        'p',
        'empty-state',
        compact ? 'No recent activity recorded yet.' : 'No matching activity entries yet.',
      ));
      return;
    }

    let currentGroup = '';
    items.forEach((ev, idx) => {
      if (!compact) {
        const groupLabel = getDateGroupLabel(ev.createdAt);
        if (groupLabel !== currentGroup) {
          currentGroup = groupLabel;
          container.appendChild(createEl('div', 'act-date-group', groupLabel));
        }
      }

      const srcInfo = classifyActivitySource(ev);
      const key = getEventKey(ev, idx);
      const dedupedTracks = dedupeActivityTracks(ev.tracks);
      const row = createEl('div', 'act-row');
      const trigger = createEl('button', 'act-trigger');
      trigger.type = 'button';

      const sourceCell = createEl('span', 'act-source-cell');
      sourceCell.appendChild(createEl('span', `sig ${srcInfo.cls}`, srcInfo.label));
      trigger.appendChild(sourceCell);

      const summaryEl = createEl('span', 'act-summary', ev.summary || ev.category || 'Activity event');
      summaryEl.title = ev.summary || ev.category || '';
      trigger.appendChild(summaryEl);

      const metaCell = createEl('span', 'act-client', ev.clientName || '');
      trigger.appendChild(metaCell);

      // Keep rows calm: hide noisy "ok" pills and only surface warn/error/skipped.
      if (ev.status === 'error' || ev.status === 'warn' || ev.status === 'skipped') {
        const pillClass = ev.status === 'error' ? 'pill-err' : 'pill-warn';
        trigger.appendChild(createEl('span', `pill ${pillClass} act-status-pill`, ev.status));
      } else if (!compact && dedupedTracks.length > 0) {
        trigger.appendChild(createEl('span', 'act-track-count', `${dedupedTracks.length} track${dedupedTracks.length === 1 ? '' : 's'}`));
      }

      trigger.appendChild(createEl('span', 'act-time', formatRelativeTime(ev.createdAt)));

      if (compact) {
        trigger.addEventListener('click', () => {
          expandedIds.add(key);
          if (typeof onOpenActivity === 'function') onOpenActivity();
        });
        row.appendChild(trigger);
        container.appendChild(row);
        return;
      }

      const chevron = createEl('span', 'act-chevron', '');
      chevron.setAttribute('aria-hidden', 'true');
      trigger.appendChild(chevron);

      const detail = createEl('div', 'act-detail');
      const isExpanded = expandedIds.has(key);
      detail.hidden = !isExpanded;
      trigger.setAttribute('aria-expanded', String(isExpanded));
      if (isExpanded) row.classList.add('is-expanded');

      trigger.addEventListener('click', () => {
        const next = detail.hidden;
        detail.hidden = !next;
        trigger.setAttribute('aria-expanded', String(next));
        row.classList.toggle('is-expanded', next);
        if (next) expandedIds.add(key);
        else expandedIds.delete(key);
        lastFingerprint = '';
      });

      if (ev.clientName || ev.source || ev.category) {
        const metaLine = createEl('div', 'btn-group');
        if (ev.clientName) metaLine.appendChild(createEl('span', 'pill pill-info', ev.clientName));
        if (ev.source) metaLine.appendChild(createEl('span', 'pill pill-muted', ev.source));
        if (ev.category) metaLine.appendChild(createEl('span', 'pill pill-muted', ev.category));
        detail.appendChild(metaLine);
      }

      if (ev.decision) {
        detail.appendChild(createEl('div', 'act-decision', ev.decision));
      }
      if (ev.reason) {
        detail.appendChild(createEl('p', 'act-reason', ev.reason));
      }

      if (dedupedTracks.length > 0) {
        const showAll = expandedTrackLists.has(key);
        const visibleTracks = showAll ? dedupedTracks : dedupedTracks.slice(0, 12);
        if (dedupedTracks.length > 12) {
          const head = createEl('div', 'act-tracks-head');
          head.appendChild(createEl('span', '', showAll
            ? `Showing all ${dedupedTracks.length} tracks`
            : `Showing ${visibleTracks.length} of ${dedupedTracks.length} tracks`));
          const moreBtn = createEl('button', 'btn btn-ghost btn-sm', showAll ? 'Show fewer' : `Show all ${dedupedTracks.length} tracks`);
          moreBtn.type = 'button';
          moreBtn.addEventListener('click', () => {
            if (expandedTrackLists.has(key)) expandedTrackLists.delete(key);
            else expandedTrackLists.add(key);
            refreshView({ force: true });
          });
          head.appendChild(moreBtn);
          detail.appendChild(head);
        }
        const tracksWrap = createEl('div', 'act-tracks-grid');
        for (const tr of visibleTracks) {
          const fullLabel = `${tr.artist} - ${tr.title}`;
          const chip = createEl('div', 'act-track-chip');
          const nameEl = createEl('span', 'act-track-name', fullLabel);
          nameEl.title = fullLabel;
          chip.appendChild(nameEl);
          const stClass = tr.status === 'failed' ? 'pill-err'
            : tr.status === 'queued' || tr.status === 'downloading' ? 'pill-warn'
              : tr.status === 'downloaded' || tr.status === 'in_library' || tr.status === 'injected' ? 'pill-ok'
                : 'pill-muted';
          chip.appendChild(createEl('span', `pill ${stClass}`, statusLabels[tr.status] || tr.status));
          tracksWrap.appendChild(chip);
        }
        detail.appendChild(tracksWrap);
      }

      if (devMode && ev.rawJson) {
        const details = createEl('details', 'activity-raw-box');
        details.appendChild(createEl('summary', '', 'Raw request JSON'));
        let formatted = ev.rawJson;
        try { formatted = JSON.stringify(JSON.parse(ev.rawJson), null, 2); } catch {}
        details.appendChild(createEl('pre', 'activity-raw-pre', formatted));
        detail.appendChild(details);
      }

      row.appendChild(trigger);
      row.appendChild(detail);
      container.appendChild(row);
    });
  }

  async function refreshView({ force = false } = {}) {
    const list = document.getElementById('act-events-list');
    if (!list) return;
    const st = getState();
    try {
      const items = await api.activity({
        category: st.activityCategory,
        q: st.activitySearch,
        limit: 120,
      });
      renderCards(list, items, { compact: false, devMode: Boolean(st.activityDevMode), force });
    } catch (err) {
      lastFingerprint = '';
      list.innerHTML = '';
      list.appendChild(createEl('p', 'empty-state', err.message || 'Could not load activity.'));
    }
  }

  function scheduleSearch(fn) {
    window.clearTimeout(searchTimer);
    searchTimer = window.setTimeout(() => {
      lastFingerprint = '';
      fn();
    }, 200);
  }

  function resetCache() {
    lastFingerprint = '';
  }

  return {
    renderCards,
    refreshView,
    scheduleSearch,
    resetCache,
  };
}
