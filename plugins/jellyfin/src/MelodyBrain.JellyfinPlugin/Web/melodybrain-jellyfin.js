(function () {
  'use strict';

  var TOOLBAR_ATTR = 'data-melodybrain-toolbar';
  var UNDO_STORAGE_KEY = 'melodybrain.lastUndo';
  var UNDO_TTL_MS = 10 * 60 * 1000;
  var inflightItemId = null;

  function parseItemId() {
    var hash = window.location.hash || '';
    var idx = hash.indexOf('?');
    if (idx === -1) return null;
    var params = new URLSearchParams(hash.slice(idx + 1));
    return params.get('id');
  }

  function loadStoredUndo() {
    try {
      var raw = window.sessionStorage.getItem(UNDO_STORAGE_KEY);
      if (!raw) return null;
      var parsed = JSON.parse(raw);
      if (!parsed || !parsed.playlistId || !parsed.snapshotId || !parsed.ts) {
        return null;
      }
      if (Date.now() - parsed.ts > UNDO_TTL_MS) {
        window.sessionStorage.removeItem(UNDO_STORAGE_KEY);
        return null;
      }
      return parsed;
    } catch (_e) {
      return null;
    }
  }

  function saveStoredUndo(playlistId, snapshotId) {
    try {
      window.sessionStorage.setItem(UNDO_STORAGE_KEY, JSON.stringify({
        playlistId: playlistId,
        snapshotId: snapshotId,
        ts: Date.now()
      }));
    } catch (_e) {
      // sessionStorage may be blocked in strict browsing contexts.
    }
  }

  function clearStoredUndo() {
    try {
      window.sessionStorage.removeItem(UNDO_STORAGE_KEY);
    } catch (_e) {
      // Ignore storage cleanup errors.
    }
  }

  function clearToolbars() {
    var existing = document.querySelectorAll('[' + TOOLBAR_ATTR + ']');
    for (var i = 0; i < existing.length; i++) {
      existing[i].remove();
    }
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
      if (res && res.snapshotId) {
        saveStoredUndo(playlistId, res.snapshotId);
      }
      showNotice('Updated "' + ((res && res.targetPlaylistName) || 'playlist') + '". Reloading view.');
      window.location.reload();
    }).catch(function () {
      showNotice('MelodyBrain could not complete the playlist action.');
    });
  }

  function renderToolbar(bar, playlistId) {
    clearToolbars();

    var wrap = document.createElement('span');
    wrap.setAttribute(TOOLBAR_ATTR, playlistId);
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

    var lastUndo = loadStoredUndo();
    if (lastUndo && lastUndo.playlistId === playlistId) {
      var undoBtn = document.createElement('button');
      undoBtn.type = 'button';
      undoBtn.className = 'raised emby-button';
      undoBtn.textContent = 'Undo MelodyBrain';
      undoBtn.addEventListener('click', function () {
        callApi('MelodyBrain/playlists/' + encodeURIComponent(playlistId) + '/undo?snapshotId=' + encodeURIComponent(lastUndo.snapshotId), 'POST', {})
          .then(function () {
            clearStoredUndo();
            showNotice('Restored playlist snapshot.');
            window.location.reload();
          })
          .catch(function () {
            showNotice('MelodyBrain could not undo that playlist action.');
          });
      });
      wrap.appendChild(undoBtn);
    }

    bar.appendChild(wrap);
  }

  function tryInjectToolbar() {
    if ((window.location.hash || '').indexOf('details') === -1) {
      clearToolbars();
      return;
    }

    var itemId = parseItemId();
    if (!itemId) {
      clearToolbars();
      return;
    }

    var existing = document.querySelector('[' + TOOLBAR_ATTR + ']');
    if (existing && existing.getAttribute(TOOLBAR_ATTR) === itemId && document.contains(existing)) {
      return;
    }

    var pageType = document.querySelector('#itemDetailPage');
    var bar = document.querySelector('.detailButtonsContainer, .mainDetailButtons');
    if (!pageType || !bar) {
      return;
    }

    if (!window.ApiClient || typeof window.ApiClient.getItem !== 'function' || typeof window.ApiClient.getCurrentUserId !== 'function') {
      return;
    }

    if (inflightItemId === itemId) {
      return;
    }
    inflightItemId = itemId;

    Promise.resolve(window.ApiClient.getItem(window.ApiClient.getCurrentUserId(), itemId))
      .then(function (item) {
        if (inflightItemId === itemId) {
          inflightItemId = null;
        }
        if (parseItemId() !== itemId) {
          return;
        }
        if (!item || item.Type !== 'Playlist') {
          clearToolbars();
          return;
        }
        var currentBar = document.querySelector('.detailButtonsContainer, .mainDetailButtons');
        if (currentBar) {
          renderToolbar(currentBar, itemId);
        }
      })
      .catch(function () {
        if (inflightItemId === itemId) {
          inflightItemId = null;
        }
      });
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
