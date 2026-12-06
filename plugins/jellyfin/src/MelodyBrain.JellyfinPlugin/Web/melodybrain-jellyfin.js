(function () {
  'use strict';

  var TOOLBAR_ATTR = 'data-melodybrain-injected';
  var lastUndo = null;

  function parsePlaylistId() {
    var hash = window.location.hash || '';
    var idx = hash.indexOf('?');
    if (idx === -1) return null;
    var params = new URLSearchParams(hash.slice(idx + 1));
    return params.get('id');
  }

  function callApi(path, method, body) {
    if (!window.ApiClient || typeof window.ApiClient.fetch !== 'function') {
      return Promise.reject(new Error('Jellyfin ApiClient unavailable'));
    }
    var req = {
      url: window.ApiClient.getUrl(path),
      type: method || 'GET',
      dataType: 'json',
      contentType: 'application/json'
    };
    if (body !== undefined) {
      req.data = JSON.stringify(body);
    }
    return window.ApiClient.fetch(req);
  }

  function showNotice(text) {
    if (window.Dashboard && typeof window.Dashboard.alert === 'function') {
      window.Dashboard.alert(text);
    } else {
      window.console.info('[MelodyBrain]', text);
    }
  }

  function triggerAction(playlistId, action) {
    var updateInPlace = false;
    try {
      updateInPlace = window.confirm('Choose Cancel to create a safe new copy (recommended), or OK to update this playlist in place.');
    } catch (_e) {
      updateInPlace = false;
    }

    var mode = updateInPlace ? 'update_existing' : 'create_copy';
    callApi('MelodyBrain/playlists/' + encodeURIComponent(playlistId) + '/' + action, 'POST', {
      mode: mode,
      limit: 15,
      insertEvery: 3
    }).then(function (res) {
      lastUndo = res && res.snapshotId ? { playlistId: playlistId, snapshotId: res.snapshotId } : null;
      showNotice('Updated "' + (res.targetPlaylistName || 'playlist') + '". Reloading view.');
      window.location.reload();
    }).catch(function () {
      showNotice('MelodyBrain could not complete the playlist action.');
    });
  }

  function tryInjectToolbar() {
    if ((window.location.hash || '').indexOf('details') === -1) return;
    var playlistId = parsePlaylistId();
    if (!playlistId) return;

    var bar = document.querySelector('.detailButtonsContainer, .mainDetailButtons');
    if (!bar || bar.hasAttribute(TOOLBAR_ATTR)) return;

    // Only inject cleanly on playlists by verifying item count or detail container markup safely.
    var pageType = document.querySelector('#itemDetailPage');
    if (!pageType) return;

    bar.setAttribute(TOOLBAR_ATTR, '1');

    var wrap = document.createElement('span');
    wrap.style.display = 'inline-flex';
    wrap.style.gap = '0.5em';
    wrap.style.flexWrap = 'wrap';

    var extendBtn = document.createElement('button');
    extendBtn.type = 'button';
    extendBtn.className = 'raised emby-button';
    extendBtn.textContent = 'Extend playlist';
    extendBtn.addEventListener('click', function () {
      triggerAction(playlistId, 'extend');
    });

    var shuffleBtn = document.createElement('button');
    shuffleBtn.type = 'button';
    shuffleBtn.className = 'raised emby-button';
    shuffleBtn.textContent = 'Smart shuffle';
    shuffleBtn.addEventListener('click', function () {
      triggerAction(playlistId, 'smart-shuffle');
    });

    wrap.appendChild(extendBtn);
    wrap.appendChild(shuffleBtn);

    if (lastUndo && lastUndo.playlistId === playlistId) {
      var undoBtn = document.createElement('button');
      undoBtn.type = 'button';
      undoBtn.className = 'raised emby-button';
      undoBtn.textContent = 'Undo MelodyBrain';
      undoBtn.addEventListener('click', function () {
        callApi('MelodyBrain/playlists/' + encodeURIComponent(playlistId) + '/undo?snapshotId=' + encodeURIComponent(lastUndo.snapshotId), 'POST', {})
          .then(function () {
            lastUndo = null;
            window.location.reload();
          });
      });
      wrap.appendChild(undoBtn);
    }

    bar.appendChild(wrap);
  }

  var timer = null;
  var observer = new MutationObserver(function () {
    if (timer) window.clearTimeout(timer);
    timer = window.setTimeout(tryInjectToolbar, 250);
  });

  if (document.body) {
    observer.observe(document.body, { childList: true, subtree: true });
    tryInjectToolbar();
  }
})();
