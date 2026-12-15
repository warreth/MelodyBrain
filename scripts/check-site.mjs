#!/usr/bin/env node
// Checks the static MelodyBrain site without a build step.
// Run: node scripts/check-site.mjs

import { readFileSync, readdirSync, statSync, existsSync } from 'node:fs'
import { join, dirname, resolve, relative, extname } from 'node:path'

const root = resolve('site')
const problems = []
const fail = (message) => problems.push(message)

const required = [
  'index.html',
  'guide.html',
  'CNAME',
  '.nojekyll',
  'robots.txt',
  'sitemap.xml',
  'favicon.svg',
  'apple-touch-icon.png',
  'melody-tokens.css',
  'melody-site.css',
  'install-modal.js',
  'compose.yml',
  'compose-beta.yml',
  'compose-stack.yml',
  'compose-stack-beta.yml',
  'assets/bridge-icon.svg',
  'assets/brain-icon.svg',
  'assets/screenshots/song-radio.png',
]

for (const file of required) {
  if (!existsSync(join(root, file))) fail(`missing site/${file}`)
}

const cname = readFileSync(join(root, 'CNAME'), 'utf8').trim()
if (cname !== 'brain.melodybridge.app') fail(`CNAME must be brain.melodybridge.app, got ${cname || '(empty)'}`)

const compose = readFileSync(join(root, 'compose.yml'), 'utf8')
if (readFileSync('docker-compose.yml', 'utf8') !== compose)
  fail('docker-compose.yml must be identical to site/compose.yml')
for (const file of ['compose.yml', 'compose-beta.yml']) {
  const text = readFileSync(join(root, file), 'utf8')
  if (!text.includes('TZ=Europe/Brussels')) fail(`site/${file} must set TZ=Europe/Brussels`)
  if (!text.includes('./data:/app/data') || !text.includes('./models:/app/models'))
    fail(`site/${file} must use the local data and model bind mounts`)
  if (!text.includes('PUID=') || !text.includes('PGID=')) fail(`site/${file} must pass PUID and PGID`)
  if (!text.includes('CHOWN') || !text.includes('SETUID') || !text.includes('SETGID') || !text.includes('DAC_OVERRIDE'))
    fail(`site/${file} must keep the entrypoint capabilities`)
}
if (!readFileSync(join(root, 'compose-beta.yml'), 'utf8').includes('melodybrain:beta'))
  fail('site/compose-beta.yml must use the beta image tag')

for (const file of ['compose-stack.yml', 'compose-stack-beta.yml']) {
  const text = readFileSync(join(root, file), 'utf8')
  if (text.includes('MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT'))
    fail(`site/${file} must not reference MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT`)
  if (text.includes('MELODYBRIDGE_API_KEY'))
    fail(`site/${file} must not pass MELODYBRIDGE_API_KEY`)
  if (!text.includes('TZ=Europe/Brussels')) fail(`site/${file} must set TZ=Europe/Brussels`)
  if (!text.includes('./melodybridge/data/music:/music')) fail(`site/${file} must keep the local bridge mounts`)
  if (!text.includes('./melodybrain/data:/app/data')) fail(`site/${file} must keep the local brain mounts`)
  if (!text.includes('PUID=') || !text.includes('PGID=')) fail(`site/${file} must pass PUID and PGID`)
}

const appTokens = readFileSync('server/src/MelodyBrain.Api/wwwroot/css/melody-tokens.css', 'utf8')
const siteTokens = readFileSync(join(root, 'melody-tokens.css'), 'utf8')
if (appTokens !== siteTokens) fail('site/melody-tokens.css is not identical to the app token file')

const bridgeStack = resolve('..', 'melodybridge', 'site', 'compose-stack.yml')
if (existsSync(bridgeStack)) {
  const localStack = readFileSync(join(root, 'compose-stack.yml'), 'utf8')
  if (readFileSync(bridgeStack, 'utf8') !== localStack)
    fail('site/compose-stack.yml must match the MelodyBridge full stack file')
}

// Jellyfin installs the plugin from the repository file this site serves,
// and it validates the md5 of the zip it downloads. The site copy and the
// repository copy therefore have to name the same release, or an install
// from the documented URL stays on an older plugin.
const pluginManifest = readFileSync('plugins/jellyfin/manifest.json', 'utf8')
const siteManifest = join(root, 'plugins', 'jellyfin', 'manifest.json')
if (!existsSync(siteManifest)) {
  fail('missing site/plugins/jellyfin/manifest.json')
} else if (readFileSync(siteManifest, 'utf8') !== pluginManifest) {
  fail('site/plugins/jellyfin/manifest.json must be identical to plugins/jellyfin/manifest.json')
}

let pluginEntry
try {
  pluginEntry = JSON.parse(pluginManifest)[0]
} catch {
  fail('plugins/jellyfin/manifest.json is not valid JSON')
}
const pluginVersion = pluginEntry?.versions?.[0]
if (pluginVersion) {
  if (!/^[0-9a-f]{32}$/.test(pluginVersion.checksum ?? ''))
    fail('plugins/jellyfin/manifest.json needs the md5 of the released zip')
  const source = /^https:\/\/github\.com\/warreth\/MelodyBrain\/releases\/download\/(v[^/]+)\/(.+\.zip)$/
    .exec(pluginVersion.sourceUrl ?? '')
  if (!source) {
    fail('plugins/jellyfin/manifest.json sourceUrl must point at a MelodyBrain release zip')
  } else if (!source[2].includes(source[1].replace(/^v/, ''))) {
    fail('plugins/jellyfin/manifest.json zip name must match its release tag')
  }
  const image = /^https:\/\/brain\.melodybridge\.app\/(.+)$/.exec(pluginEntry.imageUrl ?? '')
  if (!image || !existsSync(join(root, image[1])))
    fail('plugins/jellyfin/manifest.json imageUrl must resolve to a site asset')
  if (!Number.isFinite(Date.parse(pluginVersion.timestamp ?? '')))
    fail('plugins/jellyfin/manifest.json needs an ISO timestamp')
}

function walk(dir, out = []) {
  for (const entry of readdirSync(dir)) {
    const full = join(dir, entry)
    if (statSync(full).isDirectory()) walk(full, out)
    else out.push(full)
  }
  return out
}

const files = walk(root)
const textFiles = files.filter((file) =>
  ['.html', '.css', '.js', '.txt', '.xml', '.yml'].includes(extname(file)))
const htmlFiles = files.filter((file) => extname(file) === '.html')

let linkCount = 0
for (const file of htmlFiles) {
  const html = readFileSync(file, 'utf8')
  const links = [...html.matchAll(/(?:href|src)="([^"]+)"/g)].map((match) => match[1])
  for (const link of links) {
    if (!link || link.startsWith('#') || link.startsWith('http://') ||
        link.startsWith('https://') || link.startsWith('mailto:') ||
        link.startsWith('data:') || link.startsWith('//')) continue
    const targetPath = link.split('#')[0].split('?')[0]
    if (!targetPath) continue
    const target = targetPath.startsWith('/')
      ? join(root, targetPath.replace(/^\/+/, ''))
      : resolve(dirname(file), targetPath)
    linkCount += 1
    if (!existsSync(target)) {
      fail(`${relative(root, file)}: broken link ${link}`)
      continue
    }
    const hash = link.split('#')[1]
    if (hash && target.endsWith('.html')) {
      const targetHtml = readFileSync(target, 'utf8')
      if (!new RegExp(`id="${hash.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}"`).test(targetHtml)) {
        fail(`${relative(root, file)}: missing anchor ${link}`)
      }
    }
  }
}

const sitemap = readFileSync(join(root, 'sitemap.xml'), 'utf8')
for (const match of sitemap.matchAll(/<loc>https:\/\/brain\.melodybridge\.app([^<]*)<\/loc>/g)) {
  const path = match[1] === '/' ? 'index.html' : match[1].replace(/^\/+/, '')
  if (!existsSync(join(root, path))) fail(`sitemap points at missing page ${match[1]}`)
}

const dash = /[\u2013\u2014]/
// Built from parts so a grep for the plain word only finds real copy.
const filler = [
  'sea' + 'mless', 'ele' + 'vate', 'un' + 'lock', 'effort' + 'less',
  'super' + 'charge', 'game-' + 'changer', 'revolutio' + 'nize',
  'cutting-' + 'edge', 'cra' + 'fted ' + 'with', 'tail' + 'ored',
]
for (const file of textFiles) {
  const text = readFileSync(file, 'utf8')
  text.split('\n').forEach((line, index) => {
    if (dash.test(line)) fail(`${relative(root, file)}:${index + 1}: em or en dash`)
    const lower = line.toLowerCase()
    for (const word of filler) {
      if (lower.includes(word)) fail(`${relative(root, file)}:${index + 1}: filler word "${word}"`)
    }
  })
}

if (problems.length) {
  console.error(`site check failed (${problems.length}):`)
  for (const problem of problems) console.error('  ' + problem)
  process.exit(1)
}
console.log(`site check passed: ${htmlFiles.length} pages, ${linkCount} local links, ${files.length} files`)
