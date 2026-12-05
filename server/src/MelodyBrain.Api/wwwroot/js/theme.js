(() => {
  try {
    if (localStorage.getItem("melody-theme") === "light") {
      document.documentElement.dataset.theme = "light";
    }
  } catch (error) {
    // Storage can be blocked. The dark default still applies.
  }
})();
