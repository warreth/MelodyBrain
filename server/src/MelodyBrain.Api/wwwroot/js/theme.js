(() => {
  const THEME_KEY = 'mb-theme';
  const ACCENT_KEY = 'mb-accent';
  const THEME_MODES = ['auto', 'light', 'dark'];
  const ACCENTS = ['teal', 'cyan', 'blue', 'green', 'violet', 'rose', 'orange', 'amber', 'slate'];

  function preferredTheme() {
    try {
      return window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches
        ? 'light'
        : 'dark';
    } catch {
      return 'dark';
    }
  }

  function resolveTheme(mode) {
    return mode === 'auto' ? preferredTheme() : mode;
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
      return ACCENTS.includes(val) ? val : 'teal';
    } catch {
      return 'teal';
    }
  }

  function applyTheme(mode) {
    const pref = THEME_MODES.includes(mode) ? mode : 'auto';
    const effective = resolveTheme(pref);
    document.documentElement.setAttribute('data-theme-pref', pref);
    document.documentElement.setAttribute('data-theme', effective);
    document.documentElement.dataset.themeIcon = effective === 'light' ? 'sun' : 'moon';
    return effective;
  }

  function setTheme(mode) {
    const pref = THEME_MODES.includes(mode) ? mode : 'auto';
    const effective = applyTheme(pref);
    try {
      localStorage.setItem(THEME_KEY, pref);
    } catch {
      // Storage may be blocked in private browsing.
    }
    try {
      document.dispatchEvent(new CustomEvent('mb-theme', { detail: { preference: pref, effective } }));
    } catch {
      // Ignore event dispatch errors.
    }
    return effective;
  }

  function setAccent(accent) {
    const value = ACCENTS.includes(accent) ? accent : 'teal';
    document.documentElement.setAttribute('data-accent', value);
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

  applyTheme(storedTheme());
  document.documentElement.setAttribute('data-accent', storedAccent());

  try {
    const media = window.matchMedia('(prefers-color-scheme: light)');
    const sync = () => {
      if (storedTheme() === 'auto') {
        const effective = applyTheme('auto');
        document.dispatchEvent(new CustomEvent('mb-theme', { detail: { preference: 'auto', effective } }));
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
    setTheme,
    getTheme: () => document.documentElement.getAttribute('data-theme') || resolveTheme(storedTheme()),
    getThemePreference: () => document.documentElement.getAttribute('data-theme-pref') || storedTheme(),
    setAccent,
    getAccent: () => document.documentElement.getAttribute('data-accent') || storedAccent(),
  };
})();
