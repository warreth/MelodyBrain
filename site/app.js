(() => {
  const tabs = [...document.querySelectorAll(".terminal-tab")];
  const copyButton = document.getElementById("copy-command");
  const terminal = document.querySelector(".terminal");

  function activePanel() {
    return tabs.find((tab) => tab.classList.contains("is-active"))?.dataset.panel;
  }

  function panelText(id) {
    return document.getElementById(id)?.textContent?.trim() || "";
  }

  function selectTab(tab) {
    tabs.forEach((item) => {
      const active = item === tab;
      item.classList.toggle("is-active", active);
      item.setAttribute("aria-selected", String(active));
      const panel = document.getElementById(item.dataset.panel);
      if (panel) panel.hidden = !active;
    });
  }

  tabs.forEach((tab) => {
    tab.addEventListener("click", () => selectTab(tab));
    tab.addEventListener("keydown", (event) => {
      if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return;
      event.preventDefault();
      const index = tabs.indexOf(tab);
      const next = event.key === "ArrowRight"
        ? tabs[(index + 1) % tabs.length]
        : tabs[(index - 1 + tabs.length) % tabs.length];
      selectTab(next);
      next.focus();
    });
  });

  if (copyButton && terminal) {
    const label = copyButton.textContent;
    copyButton.addEventListener("click", async () => {
      const id = activePanel();
      const text = id ? panelText(id) : "";
      if (!text) return;
      try {
        let copied = false;
        if (navigator.clipboard && window.isSecureContext) {
          try {
            await navigator.clipboard.writeText(text);
            copied = true;
          } catch (error) {
            copied = false;
          }
        }
        if (!copied) {
          const area = document.createElement("textarea");
          area.value = text;
          area.setAttribute("readonly", "");
          area.style.position = "fixed";
          area.style.top = "-1000px";
          document.body.appendChild(area);
          area.select();
          copied = document.execCommand("copy");
          area.remove();
        }
        if (!copied) throw new Error("copy failed");
        copyButton.textContent = "Copied";
        window.setTimeout(() => { copyButton.textContent = label; }, 1600);
      } catch (error) {
        copyButton.textContent = "Select and copy";
        window.setTimeout(() => { copyButton.textContent = label; }, 2200);
      }
    });
  }
})();
