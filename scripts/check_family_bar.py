from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]
SITE = ROOT / "site" / "index.html"
PRODUCTS = (
    "https://melodybridge.app",
    "https://brain.melodybridge.app",
)

failed = False
text = SITE.read_text(encoding="utf-8")

# The shared product bar has the two product links on the left and the guide
# plus GitHub on the right. Keep the product order and the active page stable.
product_block = re.search(
    r'<nav class="family"[^>]*>(.*?)</nav>', text, re.DOTALL)
if not product_block:
    print("missing shared product bar")
    failed = True
else:
    links = re.findall(r'<a[^>]+href="([^"]+)"', product_block.group(1))
    if links != list(PRODUCTS):
        print(f"wrong product links: {links}")
        failed = True
    active = re.search(
        r'<a[^>]+href="([^"]+)"[^>]*aria-current="page"', product_block.group(1))
    if not active or active.group(1) != "https://brain.melodybridge.app":
        print("MelodyBrain is not the active product link")
        failed = True

if 'href="guide.html"' not in text:
    print("missing guide link")
    failed = True
if "https://github.com/warreth/melodybrain" not in text:
    print("missing GitHub link")
    failed = True

# Every screenshot the pages point at must be committed and non-empty.
for page in (SITE, ROOT / "site" / "guide.html"):
    if not page.exists():
        print(f"missing page: {page}")
        failed = True
        continue
    page_text = page.read_text(encoding="utf-8")
    if 'class="family"' not in page_text:
        print(f"missing shared bar: {page}")
        failed = True
    for relative in re.findall(r'src="(assets/screenshots/[^"]+)"', page_text):
        image = ROOT / "site" / relative
        if not image.exists() or image.stat().st_size == 0:
            print(f"missing screenshot: {image}")
            failed = True

if failed:
    raise SystemExit(1)
print("shared product bar and screenshots are present")
