from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
REQUIRED = (
    'https://melodybridge.app',
    'https://brain.melodybridge.app',
    'github.com/warreth/',
)

sites = [ROOT / 'site' / 'index.html']
sibling = ROOT.parent / 'melodybridge.app' / 'index.html'
if sibling.exists():
    sites.append(sibling)

failed = False
for site in sites:
    if not site.exists():
        print(f'skip missing site: {site}')
        continue
    text = site.read_text(encoding='utf-8')
    if 'family-bar' not in text:
        print(f'missing family bar: {site}')
        failed = True
    for link in REQUIRED:
        if link not in text:
            print(f'missing link {link}: {site}')
            failed = True

for image in ('song-radio.webp', 'taste-activity.webp', 'smart-shuffle.webp'):
    path = ROOT / 'site' / 'assets' / 'screenshots' / image
    if not path.exists() or path.stat().st_size == 0:
        print(f'missing screenshot: {path}')
        failed = True

if failed:
    sys.exit(1)
print('family bar and screenshots are present')
