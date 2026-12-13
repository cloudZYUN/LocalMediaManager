import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { normalizeBridgeErrorMessage } from '../src/services/bridgeResponse.ts'
import { buildM3uPlaylistContent, sanitizeM3uFilename } from '../src/services/externalPlayerLinks.ts'
import { normalizeUpdateVersionKey, shouldShowUpdateDialog } from '../src/services/updatePrompt.ts'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('bridge error parser unwraps JSON string error bodies', () => {
  assert.equal(normalizeBridgeErrorMessage('"选中的影片文件不存在。"'), '选中的影片文件不存在。')
  assert.equal(normalizeBridgeErrorMessage('"云端文件已不存在\\n请刷新"'), '云端文件已不存在\n请刷新')
  assert.equal(normalizeBridgeErrorMessage('{"message":"普通文本"}'), '{"message":"普通文本"}')
  assert.equal(normalizeBridgeErrorMessage('普通错误'), '普通错误')
})

test('remote cloud play-source uses remote playback and returns explicit cloud errors', () => {
  const program = read('backend/LocalMediaManager.Bridge/Program.cs')
  assert.match(program, /RemotePlaySourceAsync/)
  assert.match(program, /remoteStream\.ResolveAsync/)
  assert.match(program, /CLOUD_FILE_MISSING/)
  assert.match(program, /\/api\/media\/\{mediaFileId\}\/stream\?ticket=/)
  assert.match(program, /bool remoteCloud = CloudLibraryPolicy\.ParseStorageType/)
})

test('frontend accepts an already-authorized remote stream without a local ticket', () => {
  const playback = read('src/services/desktopPlayback.ts')
  assert.match(playback, /function isPreAuthorizedRemoteUrl/)
  assert.match(playback, /const preAuthorizedUrl = resolved\.type === 'RemoteStream' && isPreAuthorizedRemoteUrl\(resolved\.url\)/)
  assert.match(playback, /preAuthorizedUrl \|\| ticket!\.url/)
})

test('m3u playlist helper builds valid playlist content and safe filename', () => {
  const content = buildM3uPlaylistContent('http://127.0.0.1:8089/api/media/1/stream?ticket=abc', 'HEY-077\nTitle')
  assert.equal(content, '#EXTM3U\n#EXTINF:-1,HEY-077 Title\nhttp://127.0.0.1:8089/api/media/1/stream?ticket=abc\n')
  assert.equal(sanitizeM3uFilename('HEY-077: foo/bar?'), 'HEY-077_ foo_bar_.m3u')
  assert.equal(sanitizeM3uFilename('   '), 'playback.m3u')
})

test('floating player exposes m3u download, fnOS native option and guards IINA to macOS', () => {
  const player = read('src/components/FloatingCinemaPlayer.tsx')
  assert.match(player, /下载 \.m3u 播放/)
  assert.match(player, /飞牛播放器/)
  assert.match(player, /macClient \? \[\['iina', 'IINA'\] as const\] : \[\]/)
})

test('actors page adds synced filter pill mapped to categoryId -2', () => {
  const entity = read('src/pages/EntityPage.tsx')
  assert.match(entity, /value="synced">同步<\/ToggleButton>/)
  assert.match(entity, /actorCategoryId === -2 \? 'synced'/)
  assert.match(entity, /setActorCategoryId\(-2\)/)
})

test('cloud library card promotes shortened slow-screenshot button out of overflow menu', () => {
  const libraries = read('src/pages/LibrariesPage.tsx')
  assert.match(libraries, /isCloudLibrary\(library\)[\s\S]*?低速截图/)
  assert.doesNotMatch(libraries, /<ListItemText primary="低速批量截封面 \/ 截图"\/>/)
})

test('desktopPlayback propagates RemoteCloud sourceType for pre-authorized remote streams so cloud subtitles load from wall', () => {
  const playback = read('src/services/desktopPlayback.ts')
  assert.match(playback, /sourceType:\s*movieMeta\?\.sourceType \?\? \(preAuthorized \? 'RemoteCloud' : undefined\)/)
})

test('SafeDeleteDialog distinguishes OpenList cloud deletion, enforces batch checkbox confirmation, and preserves DB-only option', () => {
  const dialog = read('src/components/SafeDeleteDialog.tsx')
  const bridgeSrc = read('src/services/bridge.ts')
  assert.match(dialog, /status === 'CloudOpenList'/)
  assert.match(dialog, /批量删除网盘原文件提醒/)
  assert.match(dialog, /isBatchCloudDelete && !batchCloudConfirmed/)
  assert.match(dialog, /仅从软件移除记录（保留网盘文件）/)
  assert.match(bridgeSrc, /allowPermanentDelete:\s*preview\.mode === 'permanent'/)
})

test('startup update dialog helper respects dismissed and snoozed versions while prompting for newer releases', () => {
  assert.equal(normalizeUpdateVersionKey(' v3.6.2 '), '3.6.2')
  const available = {
    currentVersion: '3.6.1',
    status: 'update-available' as const,
    message: '发现新版本 v3.6.2。',
    latestVersion: '3.6.2',
    releaseUrl: 'https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/tag/v3.6.2',
    checkedAt: '2026-12-13T12:00:00Z',
  }
  assert.equal(shouldShowUpdateDialog(available, { dismissedVersion: null, snoozedVersion: null }), true)
  assert.equal(shouldShowUpdateDialog(available, { dismissedVersion: 'v3.6.2', snoozedVersion: null }), false)
  assert.equal(shouldShowUpdateDialog(available, { dismissedVersion: null, snoozedVersion: '3.6.2' }), false)
  assert.equal(shouldShowUpdateDialog({ ...available, latestVersion: '3.6.3' }, { dismissedVersion: '3.6.2', snoozedVersion: '3.6.2' }), true)
  assert.equal(shouldShowUpdateDialog({ ...available, status: 'up-to-date' }, { dismissedVersion: null, snoozedVersion: null }), false)
  assert.equal(shouldShowUpdateDialog({ ...available, latestVersion: '' }, { dismissedVersion: null, snoozedVersion: null }), false)

  const appShell = read('src/layouts/AppShell.tsx')
  assert.match(appShell, /shouldShowUpdateDialog\(result\)\)setUpdateDialogOpen\(true\)/)
  assert.match(appShell, /忽略此版本/)
  assert.match(appShell, /稍后提醒/)
  assert.match(appShell, /前往下载/)
})
