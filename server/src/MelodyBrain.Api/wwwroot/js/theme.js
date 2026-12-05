(() => {
  try {
    const stored = localStorage.getItem("melody-theme");
    const systemLight = window.matchMedia
      && window.matchMedia("(prefers-color-scheme: light)").matches;
    const theme = stored === "light" || stored === "dark"
      ? stored
      : (systemLight ? "light" : "dark");
    document.documentElement.dataset.theme = theme;
    document.documentElement.dataset.themeIcon = theme === "light" ? "sun" : "moon";
  } catch (error) {
    // Storage can be blocked. The dark default still applies.
  }
})();
