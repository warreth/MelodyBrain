(() => {
  const THEME_KEY = 'mb-theme';
  const UI_THEME_KEY = 'mb-ui-theme';
  const ACCENT_KEY = 'mb-accent';
  const THEME_MODES = ['auto', 'light', 'dark'];
  const UI_THEMES = [
    'auto',
    'midnight-navy',
    'glacier-light',
    'porcelain-rose',
    'charcoal-crimson',
    'high-contrast-aaa',
  ];
  const UI_THEME_LABELS = {
    auto: 'Auto',
    'midnight-navy': 'Midnight Navy',
    'glacier-light': 'Glacier Light',
    'porcelain-rose': 'Porcelain Rose',
    'charcoal-crimson': 'Charcoal Crimson',
    'high-contrast-aaa': 'High-Contrast AAA',
  };
  const UI_THEME_POLARITY = {
    'midnight-navy': 'dark',
    'glacier-light': 'light',
    'porcelain-rose': 'light',
    'charcoal-crimson': 'dark',
    'high-contrast-aaa': 'dark',
  };
  const ACCENTS = ['theme', 'teal', 'cyan', 'blue', 'green', 'violet', 'rose', 'orange', 'amber', 'slate'];

  function preferredTheme() {
    try {
      return window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches
        ? 'light'
        : 'dark';
    } catch {
      return 'dark';
    }
  }

  function resolveAutoUiTheme() {
    return preferredTheme() === 'light' ? 'glacier-light' : 'midnight-navy';
  }

  function storedUiTheme() {
    try {
      const val = localStorage.getItem(UI_THEME_KEY);
      if (UI_THEMES.includes(val)) return val;
      const legacyMode = localStorage.getItem(THEME_KEY);
      if (legacyMode === 'light') return 'glacier-light';
      if (legacyMode === 'dark') return 'midnight-navy';
      return 'auto';
    } catch {
      return 'auto';
    }
  }

  function storedTheme() {
    try {
      let val = localStorage.getItem(THEME_KEY);
      if (!THEME_MODES.includes(val)) {
        const legacy = localStorage.getItem('melody-theme') || localStorage.getItem('melodybrain.theme');
        if (legacy === 'light' || legacy === 'dark') {
          val = legacy;
          localStorage.setItem(THEME_KEY, val);
        }
      }
      return THEME_MODES.includes(val) ? val : 'auto';
    } catch {
      return 'auto';
    }
  }

  function storedAccent() {
    try {
      const val = localStorage.getItem(ACCENT_KEY);
      return ACCENTS.includes(val) ? val : 'theme';
    } catch {
      return 'theme';
    }
  }

  function dispatchTheme(pref, effectiveUi, polarity) {
    try {
      document.dispatchEvent(new CustomEvent('mb-theme', {
        detail: {
          preference: pref,
          uiTheme: effectiveUi,
          effective: polarity,
        },
      }));
    } catch {
      // Ignore event dispatch errors.
    }
  }

  function applyUiTheme(uiThemePref) {
    const pref = UI_THEMES.includes(uiThemePref) ? uiThemePref : 'auto';
    const effectiveUi = pref === 'auto' ? resolveAutoUiTheme() : pref;
    const polarity = UI_THEME_POLARITY[effectiveUi] || 'dark';
    const modePref = pref === 'auto' ? 'auto' : polarity;

    document.documentElement.setAttribute('data-ui-theme-pref', pref);
    document.documentElement.setAttribute('data-ui-theme', effectiveUi);
    document.documentElement.setAttribute('data-theme-pref', modePref);
    document.documentElement.setAttribute('data-theme', polarity);
    document.documentElement.dataset.themeIcon = polarity === 'light' ? 'sun' : 'moon';
    return { pref, effectiveUi, polarity, modePref };
  }

  function setUiTheme(uiThemePref) {
    const applied = applyUiTheme(uiThemePref);
    try {
      localStorage.setItem(UI_THEME_KEY, applied.pref);
      localStorage.setItem(THEME_KEY, applied.modePref);
    } catch {
      // Storage may be blocked in private browsing.
    }
    dispatchTheme(applied.modePref, applied.effectiveUi, applied.polarity);
    return applied.effectiveUi;
  }

  function setTheme(mode) {
    const pref = THEME_MODES.includes(mode) ? mode : 'auto';
    const currentUi = document.documentElement.getAttribute('data-ui-theme') || resolveAutoUiTheme();
    let targetUi = 'auto';
    if (pref === 'light') {
      targetUi = currentUi === 'charcoal-crimson' ? 'porcelain-rose' : 'glacier-light';
    } else if (pref === 'dark') {
      targetUi = currentUi === 'porcelain-rose' ? 'charcoal-crimson' : 'midnight-navy';
    }
    return setUiTheme(targetUi);
  }

  function setAccent(accent) {
    const value = ACCENTS.includes(accent) ? accent : 'theme';
    if (value === 'theme') {
      document.documentElement.removeAttribute('data-accent');
    } else {
      document.documentElement.setAttribute('data-accent', value);
    }
    try {
      localStorage.setItem(ACCENT_KEY, value);
    } catch {
      // Ignore storage errors.
    }
    try {
      document.dispatchEvent(new CustomEvent('mb-accent', { detail: { accent: value } }));
    } catch {
      // Ignore event dispatch errors.
    }
    return value;
  }

  function applyAccent(accent) {
    const value = ACCENTS.includes(accent) ? accent : 'theme';
    if (value === 'theme') {
      document.documentElement.removeAttribute('data-accent');
    } else {
      document.documentElement.setAttribute('data-accent', value);
    }
  }

  applyUiTheme(storedUiTheme());
  applyAccent(storedAccent());

  try {
    const media = window.matchMedia('(prefers-color-scheme: light)');
    const sync = () => {
      if (storedUiTheme() === 'auto') {
        const applied = applyUiTheme('auto');
        dispatchTheme(applied.modePref, applied.effectiveUi, applied.polarity);
      }
    };
    if (media.addEventListener) media.addEventListener('change', sync);
    else if (media.addListener) media.addListener(sync);
  } catch {
    // Ignore media query errors.
  }

  window.melodyTheme = {
    ACCENTS,
    THEME_MODES,
    UI_THEMES,
    UI_THEME_LABELS,
    setUiTheme,
    getUiTheme: () => document.documentElement.getAttribute('data-ui-theme') || resolveAutoUiTheme(),
    getUiThemePreference: () => document.documentElement.getAttribute('data-ui-theme-pref') || storedUiTheme(),
    getUiThemeLabel: (name) => UI_THEME_LABELS[name || document.documentElement.getAttribute('data-ui-theme')] || 'Midnight Navy',
    setTheme,
    getTheme: () => document.documentElement.getAttribute('data-theme') || preferredTheme(),
    getThemePreference: () => document.documentElement.getAttribute('data-theme-pref') || storedTheme(),
    setAccent,
    getAccent: () => document.documentElement.getAttribute('data-accent') || 'theme',
  };
})();
