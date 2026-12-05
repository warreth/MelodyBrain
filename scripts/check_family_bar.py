from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]
PRODUCTS = (
    'https://melodybridge.app',
    'https://brain.melodybridge.app',
)


def family_links(text: str) -> tuple[list[str], str | None]:
    start = text.find('<div class="family-bar">')
    if start == -1:
        return [], None
    end = text.find('<header', start)
    if end == -1:
        end = text.find('<main', start)
    block = text[start:end if end != -1 else None]
    hrefs = re.findall(r'<a[^>]+href="([^"]+)"', block)
    active = re.search(r'<a[^>]+href="([^"]+)"[^>]*aria-current="page"', block)
    return hrefs, active.group(1) if active else None


sites = [(ROOT / 'site' / 'index.html', 'https://brain.melodybridge.app')]
sibling = ROOT.parent / 'melodybridge.app' / 'index.html'
if sibling.exists():
    sites.append((sibling, 'https://melodybridge.app'))

failed = False
for site, expected_active in sites:
    if not site.exists():
        print(f'skip missing site: {site}')
        continue
    text = site.read_text(encoding='utf-8')
    if 'family-bar' not in text:
        print(f'missing family bar: {site}')
        failed = True
        continue
    links, active = family_links(text)
    if links[:2] != list(PRODUCTS):
        print(f'wrong product links: {site}')
        print(f'  expected {list(PRODUCTS)}, got {links[:2]}')
        failed = True
    if len(links) != 3 or not links[2].startswith('https://github.com/warreth/'):
        print(f'missing GitHub link: {site}')
        print(f'  got {links}')
        failed = True
    if active != expected_active:
        print(f'wrong active link: {site}')
        print(f'  expected {expected_active}, got {active}')
        failed = True

for image in ('song-radio.png', 'taste-activity.png', 'smart-shuffle.png'):
    path = ROOT / 'site' / 'assets' / 'screenshots' / image
    if not path.exists() or path.stat().st_size == 0:
        print(f'missing screenshot: {path}')
        failed = True

if failed:
    sys.exit(1)
print('family bars match and screenshots are present')
