function createEl(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  return node;
}

export function createPopoversController({ getContext, onClose }) {
  let openTopic = null;

  function closeAll() {
    openTopic = null;
    for (const panel of document.querySelectorAll('[data-popover-panel]')) {
      panel.hidden = true;
      panel.style.left = '';
      panel.style.right = '';
    }
    for (const btn of document.querySelectorAll('[data-popover]')) {
      btn.setAttribute('aria-expanded', 'false');
    }
    if (typeof onClose === 'function') onClose();
  }

  function buildInfo(topic) {
    const ctx = getContext() || {};
    const s = ctx.settings || {};
    const sqOn = Boolean(s.smartQueueEnabled);
    const sqTrig = Number(document.getElementById('set-smart-queue-trigger')?.value || s.smartQueueTriggerPercent || 50);
    const sqBatch = Number(document.getElementById('set-smart-queue-batch')?.value || s.smartQueueBatchSize || 4);
    const sqFam = Number(document.getElementById('set-smart-queue-fam')?.value ?? s.smartQueueFamiliarityMix ?? 50);

    const ssOn = Boolean(s.smartShuffleLiveEnabled);
    const ssEvery = Number(document.getElementById('set-smart-shuffle-every')?.value || s.smartShuffleInsertEvery || 3);
    const ssFam = Number(document.getElementById('set-smart-shuffle-fam')?.value ?? s.smartShuffleFamiliarityMix ?? 60);

    const plEvery = Number(document.getElementById('pl-insert-every')?.value || 3);
    const plLimit = Number(document.getElementById('pl-limit')?.value || 12);

    const pOn = Boolean(s.personalizationEnabled);
    const pPreset = document.getElementById('set-reranker-preset')?.value || s.rerankerPreset || 'balanced';
    const pSkip = Number(document.getElementById('set-early-skip')?.value || s.earlySkipSeconds || 3);

    const mbReady = Boolean(ctx.melodyBridgeConfigured);
    const dlOn = mbReady && Boolean(s.autoPrefetchMissing);
    const dlCap = Number(document.getElementById('ov-auto-prefetch-limit')?.value || s.autoPrefetchDailyLimit || 20);
    const dlPlaylist = s.downloadTargetPlaylist || 'downloads';

    const radioFam = Number(document.getElementById('radio-familiarity')?.value ?? 50);
    const newPct = 100 - radioFam;

    const lbUser = (document.getElementById('lb-username')?.value || s.listenBrainzUsername || '').trim();
    const lbFreq = Number(document.getElementById('lb-sync-freq')?.value ?? s.listenBrainzSyncIntervalHours ?? 24);
    const modelTier = ctx.modelTier || s.modelTier || 'lite';

    const map = {
      overview: {
        title: 'Overview',
        live: 'Shows what is playing now, connected services, and live download or sync status.',
        body: 'Everything refreshes automatically. Use the ? buttons on each card to see how that specific setting behaves.',
      },
      modes: {
        title: 'Playback modes',
        live: `Smart Queue is ${sqOn ? 'ON' : 'OFF'}. Live Smart Shuffle is ${ssOn ? 'ON' : 'OFF'}.`,
        body: 'AudioMuse answers Finamp Radio and Instant Mix directly. When a client runs its own Radio queue, Smart Queue and Live Smart Shuffle pause automatically for 15 minutes so songs are never added twice.',
      },
      'smart-queue': {
        title: 'Smart Queue (Autoplay)',
        live: sqOn
          ? `Currently ON: adds ${sqBatch} library track${sqBatch === 1 ? '' : 's'} when 0 or 1 song is left and playback passes ${sqTrig}% (${sqFam}% familiar).`
          : `Currently OFF. When enabled, it adds ${sqBatch} library track${sqBatch === 1 ? '' : 's'} when 0 or 1 song is left past ${sqTrig}%.`,
        body: 'Pauses automatically for 15 minutes while Finamp runs its own Radio mode (Similar or Continuous) or AudioMuse is active. If a player ignores consecutive PlayLast commands, Smart Queue pauses for 30 minutes without pausing Live Smart Shuffle.',
      },
      'smart-shuffle': {
        title: 'Live Smart Shuffle',
        live: ssOn
          ? `Currently ON: weaves 1 matching library track every ${ssEvery} shuffled song${ssEvery === 1 ? '' : 's'} (${ssFam}% familiar).`
          : `Currently OFF. When enabled, it inserts 1 track every ${ssEvery} shuffled song${ssEvery === 1 ? '' : 's'} on remote-controllable Jellyfin players.`,
        body: 'Only pauses while a client runs its own Radio mode. For players without live queue control, use Smart Playlist Shuffle in the Playlists tab.',
      },
      'playlist-shuffle': {
        title: 'Smart Playlist Shuffle',
        live: `Current setup: weaves 1 recommendation every ${plEvery} song${plEvery === 1 ? '' : 's'} (up to ${plLimit} additions) into a saved playlist.`,
        body: 'Saves a real playlist on Jellyfin or Navidrome so every music app can play it, including offline clients.',
      },
      personalization: {
        title: 'Personal Reranking',
        live: pOn
          ? `Currently ON: uses the "${pPreset}" preset and treats skips under ${pSkip}s as dislikes.`
          : 'Currently OFF: ranks tracks by pure acoustic and tag similarity only.',
        body: 'Uses completed plays, early skips, favorites, and muted items to reorder recommendations for your taste.',
      },
      autodownload: {
        title: 'Auto-download missing tracks',
        live: !mbReady
          ? 'MelodyBridge is not connected yet, so new discoveries stay recommendation-only.'
          : dlOn
            ? `Currently ON: queues up to ${dlCap} missing track${dlCap === 1 ? '' : 's'}/day into "${dlPlaylist}".`
            : `Currently OFF. Turn on to send missing discoveries to "${dlPlaylist}" in MelodyBridge.`,
        body: 'When MelodyBridge finishes downloading a recommended track and Jellyfin indexes it, live queues boost it so you actually hear it. Hearting a track keeps it permanently.',
      },
      familiarity: {
        title: 'Familiarity Mix',
        live: `Slider at ${radioFam}%: targets about ${radioFam}% library tracks and ${newPct}% new discoveries.`,
        body: 'In Explore and Playlists, 0% means brand new tracks and 100% means library only. In live queues, only playable library tracks can be queued right away, so lower values prioritize unplayed tracks and recent auto-downloads.',
      },
      activity: {
        title: 'Activity log',
        live: 'Grouped by date and refreshed automatically without collapsing open rows.',
        body: 'Each row shows the request source badge (AudioMuse, Smart Queue, Smart Shuffle, or InstantMix) and client name. Click any row to read why tracks were picked, or enable Developer view for raw JSON.',
      },
      apps: {
        title: 'Supported apps',
        live: 'Finamp, Jellyfin Web/Desktop, Symfonium, Feishin, and Tempus work natively through the plugin.',
        body: 'Any other player works with saved Discover Weekly, Daily Mixes, and Smart Playlist Shuffle playlists created here.',
      },
      listenbrainz: {
        title: 'ListenBrainz sync',
        live: lbUser
          ? `Configured for "${lbUser}" (${lbFreq > 0 ? `auto-sync every ${lbFreq}h` : 'manual only'}).`
          : 'Not configured yet. Enter your username and user token to start syncing.',
        body: 'Uses the Export API for fast initial full imports when a token is provided, then walks incrementally with a safe cursor. Duplicates against Jellyfin/Navidrome plays are filtered automatically.',
      },
      model: {
        title: 'Model downloads',
        live: `Active tier: ${modelTier}.`,
        body: 'Downloads run in the background with byte-level progress and HTTP Range resume. You can pause, resume, cancel, or close this browser tab at any time without losing progress.',
      },
    };
    return map[topic] || null;
  }

  function clampPanel(anchor, panel) {
    panel.style.left = '';
    panel.style.right = '';
    const margin = 12;
    const vw = window.innerWidth || 1280;
    const rect = panel.getBoundingClientRect();
    if (rect.right > vw - margin) {
      panel.style.left = 'auto';
      panel.style.right = '0';
      const updated = panel.getBoundingClientRect();
      if (updated.left < margin) {
        const shift = margin - updated.left;
        panel.style.right = `${-shift}px`;
      }
    } else if (rect.left < margin) {
      panel.style.left = `${margin - anchor.getBoundingClientRect().left}px`;
      panel.style.right = 'auto';
    }
  }

  function toggle(btn) {
    const topic = btn.dataset.popover;
    const anchor = btn.closest('.popover-anchor');
    const panel = anchor?.querySelector(`[data-popover-panel="${topic}"]`);
    if (!panel) return;
    if (openTopic === topic && !panel.hidden) {
      closeAll();
      return;
    }
    closeAll();
    const info = buildInfo(topic);
    if (!info) return;
    panel.innerHTML = '';
    panel.appendChild(createEl('div', 'popover-title', info.title));
    if (info.live) panel.appendChild(createEl('div', 'popover-live', info.live));
    panel.appendChild(createEl('p', 'popover-body', info.body));
    panel.hidden = false;
    btn.setAttribute('aria-expanded', 'true');
    openTopic = topic;
    clampPanel(anchor, panel);
  }

  function bind() {
    for (const btn of document.querySelectorAll('[data-popover]')) {
      btn.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        toggle(btn);
      });
    }
    document.addEventListener('click', (e) => {
      if (!openTopic) return;
      if (!e.target.closest?.('.popover-anchor')) {
        closeAll();
      }
    });
    window.addEventListener('resize', () => {
      if (!openTopic) return;
      const btn = document.querySelector(`[data-popover="${openTopic}"]`);
      const anchor = btn?.closest('.popover-anchor');
      const panel = anchor?.querySelector(`[data-popover-panel="${openTopic}"]`);
      if (anchor && panel && !panel.hidden) clampPanel(anchor, panel);
    });
  }

  return {
    bind,
    closeAll,
    isOpen: () => Boolean(openTopic),
  };
}
