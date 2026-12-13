import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'
import {
  buildCustomPlayerHref,
  buildExternalPlayerHref,
  resolveWebDesktopPlayerHref,
} from '../src/services/externalPlayerLinks.ts'
import { buildScraperComposeYaml } from '../src/utils/scraperComposeTemplate.ts'

const repoRoot = path.resolve(import.meta.dirname, '..')

test('buildScraperComposeYaml generates valid compose template with optional proxy', () => {
  const plain = buildScraperComposeYaml({ amanePort: 18086, metaTubePort: 8080, dataDir: './scraper-data' })
  assert.match(plain, /^name:\s+lmm-scraper/m)
  assert.match(plain, /image:\s+ghcr\.io\/sqzw-x\/amane:latest/)
  assert.match(plain, /image:\s+ghcr\.io\/metatube-community\/metatube-server:latest/)
  assert.match(plain, /image:\s+ghcr\.io\/javinizer\/javinizer-go:latest/)
  assert.match(plain, /container_name:\s+lmm-javinizer/)
  assert.match(plain, /JAVINIZER_SETUP_TRUSTED_CIDRS:\s+"127\.0\.0\.0\/8,10\.0\.0\.0\/8,172\.16\.0\.0\/12,192\.168\.0\.0\/16,::1\/128,fc00::\/7,fe80::\/10"/)
  assert.match(plain, /JAVINIZER_INIT_ALLOWED_ORIGINS:\s+"http:\/\/localhost:8765,http:\/\/127\.0\.0\.1:8765,http:\/\/host\.docker\.internal:8765"/)
  assert.match(plain, /"18086:8000"/)
  assert.match(plain, /"8080:8080"/)
  assert.match(plain, /"8765:8765"/)
  assert.match(plain, /\.\/scraper-data\/amane-data:\/data/)
  assert.match(plain, /\.\/scraper-data\/javinizer-data:\/javinizer/)
  assert.doesNotMatch(plain, /HTTP_PROXY/)
  assert.doesNotMatch(plain, /flaresolverr/i)

  const withProxy = buildScraperComposeYaml({
    amanePort: 18087,
    metaTubePort: 8081,
    javinizerPort: 8766,
    proxyUrl: 'http://192.168.1.50:7890',
    dataDir: '/vol1/docker/scrapers/',
  })
  assert.match(withProxy, /"18087:8000"/)
  assert.match(withProxy, /"8081:8080"/)
  assert.match(withProxy, /"8766:8765"/)
  assert.match(withProxy, /HTTP_PROXY:\s+"http:\/\/192\.168\.1\.50:7890"/)
  assert.match(withProxy, /\/vol1\/docker\/scrapers\/metatube-data:\/config/)
  assert.match(withProxy, /\/vol1\/docker\/scrapers\/javinizer-data:\/javinizer/)
  assert.doesNotMatch(withProxy, /\/scraper\/metatube-data:\/config/)
  assert.doesNotMatch(withProxy, /flaresolverr/i)
})

test('user guides and frontend copy avoid stale restart instructions and private NAS leaks', () => {
  for (const rel of ['README.md', 'docs/USER_GUIDE.md', 'deploy/docker/README.md']) {
    const text = fs.readFileSync(path.join(repoRoot, rel), 'utf8')
    assert.ok(!text.includes('192.168.10.21'), `${rel} must not contain private NAS IP`)
    assert.ok(!text.includes('重启一次应用'), `${rel} must not contain stale restart copy`)
  }
  const guide = fs.readFileSync(path.join(repoRoot, 'docs/USER_GUIDE.md'), 'utf8')
  assert.ok(guide.includes('scraper-data/amane-data/token'))
  assert.ok(guide.includes('lmm-scraper'))
  assert.ok(guide.includes('授权媒体目录'))
})

test('buildExternalPlayerHref formats URL schemes cleanly', () => {
  const stream = 'https://nas.test/api/videos/12/stream?ticket=abc%20def'
  assert.equal(buildExternalPlayerHref('native', stream), stream)
  assert.equal(buildExternalPlayerHref('vlc', stream), `vlc://${stream}`)
  assert.equal(buildExternalPlayerHref('nplayer', stream), `nplayer-${stream}`)
  assert.equal(buildExternalPlayerHref('potplayer', stream), `potplayer://${stream}`)
  assert.equal(
    buildExternalPlayerHref('infuse', stream),
    `infuse://x-callback-url/play?url=${encodeURIComponent(stream)}`,
  )
  assert.equal(
    buildExternalPlayerHref('iina', stream),
    `iina://weblink?url=${encodeURIComponent(stream)}`,
  )
})

test('buildCustomPlayerHref and resolveWebDesktopPlayerHref handle presets, custom templates, and default fallback', () => {
  const stream = 'https://nas.test/api/videos/12/stream?ticket=abc'
  assert.equal(buildCustomPlayerHref('   ', stream), null)
  assert.equal(buildCustomPlayerHref('javascript:alert(1)', stream), null)
  assert.equal(buildCustomPlayerHref('potplayer://{url}', stream), `potplayer://${stream}`)
  assert.equal(
    buildCustomPlayerHref('iina://weblink?url={encodedUrl}', stream),
    `iina://weblink?url=${encodeURIComponent(stream)}`,
  )
  assert.equal(buildCustomPlayerHref('vlc://', stream), `vlc://${stream}`)

  assert.deepEqual(resolveWebDesktopPlayerHref({ kind: 'default', customTemplate: '' }, stream), { mode: 'default' })
  assert.deepEqual(resolveWebDesktopPlayerHref({ kind: 'custom', customTemplate: '' }, stream), { mode: 'default' })
  assert.deepEqual(resolveWebDesktopPlayerHref({ kind: 'potplayer', customTemplate: '' }, stream), {
    mode: 'scheme',
    href: `potplayer://${stream}`,
    label: 'potplayer',
  })
  assert.deepEqual(resolveWebDesktopPlayerHref({ kind: 'custom', customTemplate: 'mpv://{url}' }, stream), {
    mode: 'scheme',
    href: `mpv://${stream}`,
    label: 'custom',
  })
})
