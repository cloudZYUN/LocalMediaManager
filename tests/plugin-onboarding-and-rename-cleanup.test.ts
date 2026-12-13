import test from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { createRenamePreviewTaskTracker } from '../src/utils/renamePreviewLifecycle.ts'

const repoRoot = path.resolve(import.meta.dirname, '..')

test('createRenamePreviewTaskTracker discards abandoned unexecuted previews even if parent clears preview prop', () => {
  const discarded: number[] = []
  const tracker = createRenamePreviewTaskTracker((id) => discarded.push(id))

  tracker.track(101)
  tracker.resetSession()

  assert.deepEqual(discarded, [101])
})

test('createRenamePreviewTaskTracker supersedes stale previews once and preserves executed task across close', () => {
  const discarded: number[] = []
  const tracker = createRenamePreviewTaskTracker((id) => discarded.push(id))

  tracker.track(201)
  tracker.supersede(201, 202)
  tracker.supersede(202, 203)
  assert.deepEqual(discarded, [201, 202])

  tracker.markExecuted(203)
  tracker.resetSession()

  assert.deepEqual(discarded, [201, 202])

  // New session cleanly tracks and discards again without leaking prior executed state.
  tracker.track(204)
  tracker.resetSession()
  assert.deepEqual(discarded, [201, 202, 204])
})

test('createRenamePreviewTaskTracker still discards preview on close when execution fails', () => {
  const discarded: number[] = []
  const tracker = createRenamePreviewTaskTracker((id) => discarded.push(id))

  tracker.track(301)
  // Simulate executeOrganizer throwing before markExecuted is called.
  tracker.resetSession()

  assert.deepEqual(discarded, [301])
})

test('SettingsPage, USER_GUIDE, and README document Amane/MetaTube/JavBus/Proxy onboarding and unify external link opener', () => {
  const settingsSource = fs.readFileSync(path.join(repoRoot, 'src/pages/SettingsPage.tsx'), 'utf8')
  const readmeSource = fs.readFileSync(path.join(repoRoot, 'README.md'), 'utf8')
  const guideSource = fs.readFileSync(path.join(repoRoot, 'docs/USER_GUIDE.md'), 'utf8')

  assert.ok(settingsSource.includes('https://github.com/sqzw-x/amane'))
  assert.ok(settingsSource.includes('https://github.com/metatube-community/metatube-sdk-go'))
  assert.ok(guideSource.includes('ghcr.io/sqzw-x/amane:latest'))
  assert.ok(guideSource.includes('ghcr.io/metatube-community/metatube-server:latest'))
  assert.ok(guideSource.includes('不要放进 LMM 安装目录或 `plugins` 文件夹'))
  assert.ok(settingsSource.includes('内置直连来源，无需额外下载服务或放入插件目录'))
  assert.ok(settingsSource.includes('支持 http:// 或 https://（不支持 socks5://）'))
  assert.ok(settingsSource.includes('本机、局域网及国内主流网盘默认直连'))
  assert.ok(settingsSource.includes('const openExternalLink ='))
  assert.ok(!settingsSource.includes('window.open(metaTube.baseUrl'))
  assert.ok(!settingsSource.includes("window.open(javBus.baseUrl || 'https://www.javbus.com/'"))

  assert.ok(readmeSource.includes('https://github.com/sqzw-x/amane'))
  assert.ok(readmeSource.includes('https://github.com/metatube-community/metatube-sdk-go'))
  assert.ok(!settingsSource.includes('192.168.10.21'))
  assert.ok(settingsSource.includes('canManageLocalDockerScrapers'))
  assert.ok(settingsSource.includes('https://www.docker.com/products/docker-desktop/'))

  const hooksBytes = fs.readFileSync(path.join(repoRoot, 'src-tauri/nsis/hooks.nsh'))
  assert.equal(hooksBytes[0], 0xef)
  assert.equal(hooksBytes[1], 0xbb)
  assert.equal(hooksBytes[2], 0xbf)
  const hooksSource = hooksBytes.toString('utf8')
  assert.ok(hooksSource.includes('vc_redist.x64.exe'))
  assert.ok(hooksSource.includes('microsoft-edge/webview2'))
})

test('Organizer PreviewReady cleanup and frontend dialog discard wiring exist', () => {
  const workflowSource = fs.readFileSync(path.join(repoRoot, 'backend/LocalMediaManager.Bridge/MetadataSyncWorkflow.cs'), 'utf8')
  const dialogSource = fs.readFileSync(path.join(repoRoot, 'src/components/RenamePreviewDialog.tsx'), 'utf8')
  const wallControlsSource = fs.readFileSync(path.join(repoRoot, 'src/components/workspace/MovieWallBatchControls.tsx'), 'utf8')
  const detailSource = fs.readFileSync(path.join(repoRoot, 'src/pages/MovieDetailPage.tsx'), 'utf8')

  assert.ok(workflowSource.includes("Tasks.TaskType='Organizer' AND Tasks.Status IN ('NoResult','PreviewReady')"))
  assert.ok(workflowSource.includes("WHERE TaskType='Organizer' AND Status IN ('NoResult','PreviewReady')"))

  assert.ok(dialogSource.includes('createRenamePreviewTaskTracker'))
  assert.ok(dialogSource.includes('bridge.deleteTask(taskId)'))
  assert.ok(dialogSource.includes('previewTrackerRef.current.markExecuted(activePreview.taskId)'))
  assert.ok(wallControlsSource.includes('bridge.deleteTask(preview.taskId)'))
  assert.ok(detailSource.includes('bridge.deleteTask(preview.taskId)'))
})
