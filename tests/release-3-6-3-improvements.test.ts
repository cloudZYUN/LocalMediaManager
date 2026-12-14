import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'
import { buildFeedbackUrl, GITHUB_ISSUES_CHOOSE_URL } from '../src/utils/feedbackLinks.ts'

const repoRoot = path.resolve(import.meta.dirname, '..')
const read = (rel: string) => fs.readFileSync(path.join(repoRoot, rel), 'utf8')

test('buildFeedbackUrl produces open_url_local-safe URLs with encoded version and platform', () => {
  assert.equal(buildFeedbackUrl(), GITHUB_ISSUES_CHOOSE_URL)
  const bugUrl = buildFeedbackUrl({ template: 'bug_report.yml', version: '3.6.3', fnosManaged: true })
  assert.match(bugUrl, /^https:\/\/github\.com\/xiaoxuan19911030-commits\/LocalMediaManager\/issues\/new\?/)
  assert.equal(/\s/.test(bugUrl), false, 'URL must not contain raw whitespace for Rust open_url_local')
  assert.match(bugUrl, /template=bug_report\.yml/)
  assert.match(bugUrl, /version=3\.6\.3/)
  assert.match(bugUrl, /platform=/)
  assert.equal(decodeURIComponent(bugUrl.split('platform=')[1]), '飞牛 fnOS（FPK 应用安装）')
})

test('MovieWall tag filter, standard auto-sidecar toggle, actor manual merge, feedback links, and unified proxy are wired', () => {
  const wall = read('src/components/workspace/MovieWall.tsx')
  const libs = read('src/pages/LibrariesPage.tsx')
  const actor = read('src/pages/ActorDetailPage.tsx')
  const shell = read('src/layouts/AppShell.tsx')
  const settings = read('src/pages/SettingsPage.tsx')

  // MovieWall tag dropdown
  assert.match(wall, /customTagId:\s*defaults\.customTagId/)
  assert.match(wall, /genreId:\s*defaults\.genreId/)
  assert.match(wall, /全部标签/)

  // Standard library optional local sidecar toggle
  assert.match(libs, /扫描时自动导入本地 NFO \/ 图片/)
  assert.match(libs, /autoImportLocalSidecar/)

  // Actor detail manual merge dialog
  assert.match(actor, /合并到其他演员…/)
  assert.match(actor, /bridge\.mergeActors/)

  // Feedback shortcuts & Windows-desktop-only one-click update
  assert.match(shell, /openFeedbackPage/)
  assert.match(shell, /DesktopOneClickUpdateButton/)
  assert.match(settings, /去 GitHub 反馈问题/)
  assert.match(settings, /DesktopOneClickUpdateButton/)

  // Duplicate container proxy textfields removed
  assert.doesNotMatch(settings, /dockerProxyUrl/)
  assert.doesNotMatch(settings, /fnosProxyUrl/)
  assert.doesNotMatch(settings, /composeProxyUrl/)
})

test('auto-proxy amber warning, Wikipedia JP toggle, extended actor cleanup checkboxes, and fnOS compose parity are wired', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  const entity = read('src/pages/EntityPage.tsx')
  const bridge = read('src/services/bridge.ts')
  const appCompose = read('fnos/app/docker/docker-compose.yaml')
  const cmdCompose = read('fnos/cmd/media-auth.compose.yaml')

  // 1) Auto-proxy allProbesFailed amber warning + Wikipedia JP switch + Desktop legacy .env alert + Compose toast
  assert.match(settings, /allProbesFailed/)
  assert.match(settings, /未检测到代理/)
  assert.match(settings, /Wikipedia JP/)
  assert.match(settings, /Amane \+ MetaTube \+ Javinizer/)

  // 2) Extended empty-actor cleanup checkboxes (male + dirty UI) wired end-to-end
  assert.match(entity, /includeMaleActors/)
  assert.match(entity, /includeDirtyNames/)
  assert.match(entity, /同时清理已识别男优/)
  assert.match(entity, /同时清理网页脏词演员/)
  assert.match(bridge, /includeMaleActors/)
  assert.match(bridge, /includeDirtyNames/)

  // 3) fnOS compose extra_hosts + pure LF + single-source byte identity
  assert.match(appCompose, /host\.docker\.internal:host-gateway/)
  assert.equal(appCompose.includes('\r'), false, 'fnos/app/docker/docker-compose.yaml must be pure LF')
  assert.equal(appCompose, cmdCompose, 'fnos/app/docker/docker-compose.yaml and fnos/cmd/media-auth.compose.yaml must stay byte-identical')
})
