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

test('auto-proxy amber warning, Javinizer removal, extended actor cleanup checkboxes, AI one-click translate, and UI polish are wired', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  const entity = read('src/pages/EntityPage.tsx')
  const actorMaintenance = read('src/components/workspace/ActorMaintenanceDialog.tsx')
  const actorDetail = read('src/pages/ActorDetailPage.tsx')
  const customActors = read('src/pages/CustomActorsPage.tsx')
  const shell = read('src/layouts/AppShell.tsx')
  const home = read('src/pages/HomePage.tsx')
  const aiPage = read('src/pages/AiProvidersPage.tsx')
  const aiTranslate = read('src/components/workspace/AiBatchTranslateDialog.tsx')
  const bridge = read('src/services/bridge.ts')
  const appCompose = read('fnos/app/docker/docker-compose.yaml')
  const cmdCompose = read('fnos/cmd/media-auth.compose.yaml')

  // 1) Auto-proxy allProbesFailed amber warning + Javinizer & Wikipedia JP UI rows removed + direct bypass collapsed + suffix toggle
  assert.match(settings, /allProbesFailed/)
  assert.match(settings, /未检测到代理/)
  assert.match(settings, /检测代理网络/)
  assert.match(settings, /preserveCodeSuffix/)
  assert.doesNotMatch(settings, /Wikipedia JP/)
  assert.match(settings, /Amane \+ MetaTube/)
  assert.doesNotMatch(settings, /Amane \+ MetaTube \+ Javinizer/)
  assert.match(settings, /直连排除域名/)

  // 2) Unified ActorMaintenanceDialog (5 tabs) + extended empty-actor cleanup checkboxes wired end-to-end
  assert.match(entity, /ActorMaintenanceDialog/)
  assert.match(entity, /演员整理与修复/)
  assert.match(actorMaintenance, /includeMaleActors/)
  assert.match(actorMaintenance, /includeDirtyNames/)
  assert.match(actorMaintenance, /includeAmateurNames/)
  assert.match(actorMaintenance, /同时清理已识别男优/)
  assert.match(actorMaintenance, /同时清理网页脏词演员/)
  assert.match(actorMaintenance, /同时清理素人描述型假演员/)
  assert.match(actorMaintenance, /previewMislinkedActorMovies/)
  assert.match(actorMaintenance, /previewMisclassifiedCustomActors/)
  assert.match(bridge, /includeMaleActors/)
  assert.match(bridge, /includeDirtyNames/)
  assert.match(bridge, /includeAmateurNames/)
  assert.match(bridge, /unlinkActorMovies/)
  assert.match(bridge, /demoteActorsToStandard/)

  // 3) ActorDetail unlink + safe delete (all sources) + CustomActors demote filter + AppShell devTag
  assert.match(actorDetail, /移出此演员/)
  assert.match(actorDetail, /删除演员…/)
  assert.match(actorDetail, /bridge\.unlinkActorMovies/)
  assert.match(actorDetail, /bridge\.deleteActor/)
  assert.match(customActors, /含标准库影片 · 疑似误入/)
  assert.match(customActors, /转回普通演员/)
  assert.match(customActors, /bridge\.demoteActorsToStandard/)
  assert.match(shell, /devTag/)

  // 4) UI polish: HomePage standard library title, EntityPage unified edit route, ActorDetail portrait cover picker
  assert.match(home, /标准媒体库资料状态/)
  assert.match(entity, /\/actors\/\$\{item\.id\}\?edit=1/)
  assert.match(actorDetail, /searchParams\.get\('edit'\)/)
  assert.match(actorDetail, /aspectRatio:\s*'3 \/ 4'/)

  // 5) AI one-click translate covers standard libraries only, starts unchecked, and shows breakdown
  assert.match(aiPage, /AI 一键翻译（影片标题 \/ 简介）/)
  assert.match(aiTranslate, /startAiBatchTranslate/)
  assert.match(aiTranslate, /getLatestAiBatchTranslate/)
  assert.match(aiTranslate, /一键翻译全部/)
  assert.match(aiTranslate, /全部标准媒体库/)
  assert.match(aiTranslate, /仅翻译已勾选/)

  // 6) fnOS compose extra_hosts + pure LF + single-source byte identity
  assert.match(appCompose, /host\.docker\.internal:host-gateway/)
  assert.equal(appCompose.includes('\r'), false, 'fnos/app/docker/docker-compose.yaml must be pure LF')
  assert.equal(appCompose, cmdCompose, 'fnos/app/docker/docker-compose.yaml and fnos/cmd/media-auth.compose.yaml must stay byte-identical')

  // 7) 3.6.5 测试V2: single-actor completion enters Tasks, movie recalibration, and short-kana bucket opt-in cleanup
  const tasksPage = read('src/pages/TasksPage.tsx')
  assert.match(bridge, /completeSingleActorProfile/)
  assert.match(bridge, /previewActorMovieRecalibration/)
  assert.match(bridge, /startActorMovieRecalibration/)
  assert.match(bridge, /getLatestActorMovieRecalibration/)
  assert.match(bridge, /includeShortKanaBuckets/)
  assert.match(actorDetail, /bridge\.completeSingleActorProfile/)
  assert.match(actorDetail, /bridge\.startActorMovieRecalibration/)
  assert.match(actorDetail, /按番号校正关联影片/)
  assert.match(actorMaintenance, /includeShortKanaBuckets/)
  assert.match(actorMaintenance, /无资料纯假名素人化名桶/)
  assert.match(actorMaintenance, /按番号校正历史错绑/)
  assert.match(actorMaintenance, /bridge\.previewActorMovieRecalibration/)
  assert.match(actorMaintenance, /bridge\.startActorMovieRecalibration/)
  assert.match(actorMaintenance, /一键体检/)
  assert.match(actorMaintenance, /一键执行全部确定性安全修复/)
  assert.match(actorMaintenance, /protectedSkippedCount/)
  assert.match(tasksPage, /ActorMovieRecalibration/)
})
