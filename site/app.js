(() => {
  const copyButton = document.querySelector("[data-copy-target]");
  const copyStatus = document.getElementById("copy-status");

  if (copyButton && copyStatus) {
    const target = document.getElementById(copyButton.dataset.copyTarget);
    const label = copyButton.textContent;

    if (target) {
      copyButton.hidden = false;

      copyButton.addEventListener("click", async () => {
        const text = target.textContent;

        try {
          if (navigator.clipboard && window.isSecureContext) {
            await navigator.clipboard.writeText(text);
          } else {
            const area = document.createElement("textarea");
            area.value = text;
            area.setAttribute("readonly", "");
            area.style.position = "fixed";
            area.style.top = "-1000px";
            document.body.appendChild(area);
            area.select();

            if (!document.execCommand("copy")) {
              throw new Error("copy failed");
            }

            area.remove();
          }

          copyButton.textContent = "Copied";
          copyStatus.textContent = "Compose file copied to the clipboard.";
          window.setTimeout(() => {
            copyButton.textContent = label;
          }, 2200);
        } catch {
          copyButton.textContent = "Select and copy";
          copyStatus.textContent = "Copying failed. Select the compose file and copy it manually.";
        }
      });
    }
  }

  const mobileMenu = document.querySelector(".mobile-menu");

  if (mobileMenu) {
    mobileMenu.querySelectorAll("a").forEach((link) => {
      link.addEventListener("click", () => {
        mobileMenu.removeAttribute("open");
      });
    });
  }
})();
