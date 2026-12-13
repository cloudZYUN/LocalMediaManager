import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('organizer entry is visible in card menu for local writable libraries and hidden for cloud libraries', () => {
  const page = read('src/pages/LibrariesPage.tsx')
  assert.match(page, /const isCloudLibrary/)
  assert.match(page, /storageType \?\? 'local'/)
  assert.match(page, /cardMenu\.library\.libraryType === 'Standard' && !isCloudLibrary\(cardMenu\.library\)/)
  assert.match(page, /primary="整理文件"/)
  assert.doesNotMatch(page, />\s*整理\s*</)
})

test('remote connection dialog merges credential and maps it by protocol/username', () => {
  const dialog = read('src/components/RemoteConnectionManagerDialog.tsx')
  assert.match(dialog, /const buildCommand/)
  assert.match(dialog, /command\.password = value/)
  assert.match(dialog, /command\.token = value/)
  assert.match(dialog, /normalizeRemoteProtocol\(form\.protocol\) === 'webdav' \|\| command\.username\?\.trim\(\)/)
  assert.match(dialog, /Token \/ 密码/)
  assert.match(dialog, /HelpTip/)
  assert.match(dialog, /不能直接填写 115/)
  assert.doesNotMatch(dialog, /label=\{editingId \? 'Token 留空不覆盖' : 'Token'\}/)
})

test('network library editor allows Standard/Local/Folder, hides Imported/archive, and locks centralized layout', () => {
  const page = read('src/pages/LibrariesPage.tsx')
  assert.match(page, /const networkStorage = storageMode === 'cloud_mount' \|\| storageMode === 'remote_cloud'/)
  assert.match(page, /!networkStorage \|\| option\.value !== 'Imported'/)
  assert.match(page, /!networkStorage && editor\.value\.libraryType === 'Standard'/)
  assert.match(page, /storageLayoutMode: networkStorage\s*\? 'centralized'/)
  assert.match(page, /storageMode !== 'remote_cloud' &&/)
})

test('delete dialog and orphan cleanup retain database-only path', () => {
  const dialog = read('src/components/SafeDeleteDialog.tsx')
  const workflow = read('backend/LocalMediaManager.Bridge/SafeDeleteWorkflow.cs')
  const orphanCleanup = read('backend/LocalMediaManager.Bridge/OrphanMovieCleanupService.cs')
  assert.match(dialog, /仅从软件移除记录（保留硬盘源文件）/)
  assert.match(dialog, /missingRecordOnly/)
  assert.match(workflow, /plannedDeletesOriginal && !executeCommand\.ConfirmOriginalMedia/)
  assert.match(workflow, /用户选择仅移除数据库记录/)
  assert.match(orphanCleanup, /PreviewAsync/)
  assert.match(orphanCleanup, /ExecuteConfirmedAsync/)
  assert.match(orphanCleanup, /LibraryId IS NOT NULL/)
})

test('access lock settings actions align to the right side of the row', () => {
  const section = read('src/components/AccessLockSettingsSection.tsx')
  assert.match(section, /justifyContent: 'space-between'/)
  assert.match(section, /flexWrap: 'wrap'/)
  assert.match(section, /修改密码或密保/)
  assert.match(section, /关闭密码锁/)
  assert.match(section, /LMM_RESET_ACCESS_LOCK=1/)
})
