import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'

const repoRoot = path.resolve(import.meta.dirname, '..')
const read = (rel: string) => fs.readFileSync(path.join(repoRoot, rel), 'utf8')

test('Release 3.5.1 Batch 1 UI & Bridge contracts are wired cleanly', () => {
  const appShell = read('src/layouts/AppShell.tsx')
  const aiPage = read('src/pages/AiProvidersPage.tsx')
  const aiDialog = read('src/components/workspace/AiProviderConfigDialog.tsx')
  const settings = read('src/pages/SettingsPage.tsx')
  const movieDetail = read('src/pages/MovieDetailPage.tsx')
  const aiMovieDialogs = read('src/components/workspace/MovieAiDialogs.tsx')
  const renameDialog = read('src/components/RenamePreviewDialog.tsx')
  const customActors = read('src/pages/CustomActorsPage.tsx')
  const player = read('src/components/FloatingCinemaPlayer.tsx')
  const bridge = read('src/services/bridge.ts')
  const program = read('backend/LocalMediaManager.Bridge/Program.cs')

  // #1, #4, #8: AI 智能助手 rename, moved AI config dialog, token warning, Settings cleanup
  assert.match(appShell, /['"]AI 智能助手['"],\s*['"]\/ai-providers['"]/)
  assert.match(aiPage, /AI 智能助手/)
  assert.match(aiPage, /消耗.*Token/)
  assert.match(aiPage, /AiProviderConfigDialog/)
  assert.match(aiDialog, /preferForWebEnrich/)
  assert.doesNotMatch(settings, /preferForWebEnrich/)
  assert.match(settings, /\/ai-providers\?configure=1/)

  // #3: Detail sync menu simplified to 5 items
  assert.match(movieDetail, /自动多源同步/)
  assert.match(movieDetail, /选择候选匹配…/)
  assert.match(movieDetail, /AI 智能补全与翻译…/)
  assert.match(movieDetail, /AI 视觉识图查番号…/)
  assert.match(movieDetail, /强制覆盖重同步/)
  assert.doesNotMatch(movieDetail, /从 Amane 同步/)

  // #5, #6, #14: Detail AI Enrich tabs & defaults
  assert.doesNotMatch(aiMovieDialogs, /缩短文件名并提交重命名任务/)
  assert.match(aiMovieDialogs, /setSelectedTagIds\(new Set\(\)\)/)
  assert.match(aiMovieDialogs, /type EnrichInnerTab = 'missing' \| 'all'/)
  assert.match(aiMovieDialogs, /setInnerTab\(tab\.key\)/)
  assert.match(aiMovieDialogs, /打开完整 NFO \/ 高级编辑…/)

  // #9: Async AI shorten preview & AI 推荐命名 badge
  assert.match(bridge, /organizerAiShorten:/)
  assert.match(program, /\/api\/organizer\/ai-shorten/)
  assert.match(renameDialog, /AI 推荐命名/)
  assert.match(renameDialog, /bridge\.organizerAiShorten/)

  // #10, #11, #15, #16: No-flash reloads, full-library actor dup pagination & retired noisy actor recommendation UI
  const actorDuplicatesDialog = read('src/components/workspace/ActorDuplicatesDialog.tsx')
  assert.match(customActors, /showLoading = true/)
  assert.match(actorDuplicatesDialog, /startAiActorDuplicateScan/)
  assert.match(actorDuplicatesDialog, /getLatestAiActorDuplicates/)
  assert.doesNotMatch(customActors, /库内识别推荐演员/)
  assert.match(program, /\/api\/actors\/recommendations\/ai-filter/)

  // #12: Permanent GIF 3rd tab & trailing + upload tile
  assert.match(movieDetail, /GIF \(\$\{gifsCount\}\)/)
  assert.match(movieDetail, /uploadMovieGalleryAsset/)
  assert.doesNotMatch(movieDetail, /\+ 上传 GIF/)

  // #18: Quick GIF capture button beside 截图 in player
  assert.match(bridge, /captureMovieGif:/)
  assert.match(program, /\/api\/videos\/\{movieId:long\}\/images\/gif\/capture/)
  assert.match(player, /captureGif/)
  assert.match(player, /aria-label="制作GIF"/)
})
