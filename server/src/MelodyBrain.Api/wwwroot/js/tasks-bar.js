import { api } from './api.js';

function createEl(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  return node;
}

function formatBytes(bytes) {
  const n = Number(bytes);
  if (!Number.isFinite(n) || n <= 0) return '';
  if (n >= 1024 * 1024 * 1024) return `${(n / (1024 * 1024 * 1024)).toFixed(1)} GB`;
  if (n >= 1024 * 1024) return `${(n / (1024 * 1024)).toFixed(1)} MB`;
  if (n >= 1024) return `${(n / 1024).toFixed(0)} KB`;
  return `${n} B`;
}

export function createTasksBarController({ onNavigate, onModelDone, onImportDone, onToast }) {
  const container = document.getElementById('tasks-bar');
  let timer = null;
  let inFlight = false;
  let lastActiveCount = 0;
  let prevStates = new Map();

  function render(tasks) {
    if (!container) return;
    if (!Array.isArray(tasks) || tasks.length === 0) {
      container.hidden = true;
      container.innerHTML = '';
      return;
    }
    container.hidden = false;
    container.innerHTML = '';
    for (const t of tasks) {
      const row = createEl('div', `task-row is-${t.state || 'idle'}`);
      const copy = createEl('div', 'task-copy');
      const titleLine = createEl('div', 'task-title-line');
      titleLine.appendChild(createEl('strong', 'task-title', t.title || t.kind));
      const stateText = t.state === 'running'
        ? (typeof t.percent === 'number' ? `${t.percent}%` : 'Running')
        : (t.state || 'idle');
      const pillClass = t.state === 'failed'
        ? 'pill-err'
        : t.state === 'paused' || t.state === 'queued'
          ? 'pill-warn'
          : t.state === 'completed'
            ? 'pill-ok'
            : 'pill-info';
      titleLine.appendChild(createEl('span', `pill ${pillClass}`, stateText));
      copy.appendChild(titleLine);

      const metaParts = [];
      if (t.bytesDownloaded > 0) {
        metaParts.push(t.totalBytes > 0
          ? `${formatBytes(t.bytesDownloaded)} / ${formatBytes(t.totalBytes)}`
          : formatBytes(t.bytesDownloaded));
      }
      if (t.message) metaParts.push(t.message);
      if (metaParts.length > 0) {
        copy.appendChild(createEl('span', 'muted small-text task-meta', metaParts.join(' - ')));
      }

      const actions = createEl('div', 'task-actions');
      if (t.state === 'running' || t.state === 'paused' || t.state === 'queued') {
        const track = createEl('div', 'progress-track task-progress');
        const fill = createEl('div', 'progress-fill');
        const pct = typeof t.percent === 'number' ? Math.max(4, Math.min(100, t.percent)) : 20;
        const step = Math.max(10, Math.min(100, Math.round(pct / 10) * 10 || 10));
        fill.className = `progress-fill w-${step}`;
        if (t.state === 'paused') fill.classList.add('is-paused');
        track.appendChild(fill);
        actions.appendChild(track);
      }

      if (t.canPause) {
        const btn = createEl('button', 'btn btn-secondary btn-sm', 'Pause');
        btn.type = 'button';
        btn.addEventListener('click', () => runAction(t.kind, 'pause'));
        actions.appendChild(btn);
      }
      if (t.canResume) {
        const btn = createEl('button', 'btn btn-primary btn-sm', 'Resume');
        btn.type = 'button';
        btn.addEventListener('click', () => runAction(t.kind, 'resume'));
        actions.appendChild(btn);
      }
      if (t.canCancel) {
        const btn = createEl('button', 'btn btn-ghost btn-sm', 'Cancel');
        btn.type = 'button';
        btn.addEventListener('click', () => runAction(t.kind, 'cancel'));
        actions.appendChild(btn);
      }
      if (t.route && typeof onNavigate === 'function') {
        const viewBtn = createEl('button', 'btn btn-ghost btn-sm', 'View');
        viewBtn.type = 'button';
        viewBtn.addEventListener('click', () => onNavigate(t.route));
        actions.appendChild(viewBtn);
      }

      row.appendChild(copy);
      row.appendChild(actions);
      container.appendChild(row);
    }
  }

  async function runAction(kind, action) {
    try {
      await api.controlTask(kind, action);
      await pollNow();
    } catch (err) {
      if (typeof onToast === 'function') onToast(err.message || `Could not ${action} task.`, 'err');
    }
  }

  async function pollNow() {
    if (inFlight) return;
    inFlight = true;
    try {
      const data = await api.tasks();
      const tasks = Array.isArray(data?.tasks) ? data.tasks : [];
      const activeCount = Number(data?.activeCount) || 0;
      render(tasks);

      for (const t of tasks) {
        const prev = prevStates.get(t.id);
        if (prev && prev !== t.state && t.state === 'completed') {
          if (t.kind === 'model' && typeof onModelDone === 'function') onModelDone(t);
          if (t.kind === 'import' && typeof onImportDone === 'function') onImportDone(t);
        }
        prevStates.set(t.id, t.state);
      }

      const nextInterval = activeCount > 0 ? 2000 : 12000;
      if (activeCount !== lastActiveCount || !timer) {
        lastActiveCount = activeCount;
        schedule(nextInterval);
      }
    } catch {
      // Ignore transient offline polls.
    } finally {
      inFlight = false;
    }
  }

  function schedule(ms) {
    window.clearTimeout(timer);
    timer = window.setTimeout(() => {
      if (document.visibilityState !== 'hidden') {
        pollNow().finally(() => schedule(lastActiveCount > 0 ? 2000 : 12000));
      } else {
        schedule(12000);
      }
    }, ms);
  }

  function start() {
    pollNow();
    schedule(12000);
  }

  function stop() {
    window.clearTimeout(timer);
    timer = null;
  }

  return {
    start,
    stop,
    refresh: pollNow,
  };
}
