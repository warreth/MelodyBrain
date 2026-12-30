import { api } from './api.js';

export function createNowPlayingController({ onUpdate }) {
  let timer = null;
  let inFlight = false;

  async function pollOnce() {
    if (inFlight || document.visibilityState === 'hidden') return;
    inFlight = true;
    try {
      const data = await api.nowPlaying();
      if (typeof onUpdate === 'function') onUpdate(data);
    } catch {
      // Non-fatal: keep last known state on screen.
    } finally {
      inFlight = false;
    }
  }

  function bindArtworkFallback() {
    const img = document.getElementById('ov-now-artwork');
    const fallback = document.getElementById('ov-now-artwork-fallback');
    if (!img || !fallback) return;
    img.addEventListener('error', () => {
      img.hidden = true;
      img.removeAttribute('src');
      fallback.hidden = false;
    });
  }

  function start() {
    bindArtworkFallback();
    if (timer) window.clearInterval(timer);
    timer = window.setInterval(() => {
      if (document.visibilityState === 'visible') {
        pollOnce();
      }
    }, 2000);
  }

  function stop() {
    window.clearInterval(timer);
    timer = null;
  }

  return {
    start,
    stop,
    pollOnce,
  };
}
