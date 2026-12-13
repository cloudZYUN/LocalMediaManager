import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { normalizeRemoteProtocol, remoteProtocolLabel } from '../src/types/remoteStorage.ts'

const read = (relativePath: string) => readFileSync(resolve(process.cwd(), relativePath), 'utf8')

test('normalizeRemoteProtocol and remoteProtocolLabel normalize openlist/webdav case-insensitively', () => {
  assert.equal(normalizeRemoteProtocol('openlist'), 'openlist')
  assert.equal(normalizeRemoteProtocol('OpenList'), 'openlist')
  assert.equal(normalizeRemoteProtocol('  OPENLIST '), 'openlist')
  assert.equal(normalizeRemoteProtocol('webdav'), 'webdav')
  assert.equal(normalizeRemoteProtocol('WebDav'), 'webdav')
  assert.equal(normalizeRemoteProtocol('WEBDAV'), 'webdav')
  assert.equal(normalizeRemoteProtocol(''), 'openlist')
  assert.equal(normalizeRemoteProtocol(undefined), 'openlist')
  assert.equal(normalizeRemoteProtocol(null), 'openlist')

  assert.equal(remoteProtocolLabel('openlist'), 'OpenList')
  assert.equal(remoteProtocolLabel('OpenList'), 'OpenList')
  assert.equal(remoteProtocolLabel('webdav'), 'WebDAV')
  assert.equal(remoteProtocolLabel('WebDav'), 'WebDAV')
})

test('RemoteConnectionManagerDialog uses lowercase protocol values, two-mode browse/edit UX, and omits unpersisted networkPolicy field', () => {
  const source = read('src/components/RemoteConnectionManagerDialog.tsx')
  assert.match(source, /value="openlist"/)
  assert.match(source, /value="webdav"/)
  assert.match(source, /remoteProtocolLabel\(item\.protocol\)/)
  assert.match(source, /type DialogMode = 'browse' \| 'edit'/)
  assert.doesNotMatch(source, /label="网络通道"/)
  assert.match(source, /browse\(selectedId,\s*path,\s*true,\s*true\)/)
})

test('LibrariesPage unlocks Local and Folder for cloud libraries, hides local folders for remote_cloud, and gates force-refresh action', () => {
  const source = read('src/pages/LibrariesPage.tsx')
  assert.match(source, /networkStorage && input\.libraryType === 'Imported' \? 'Standard' : input\.libraryType/)
  assert.match(source, /storageMode !== 'remote_cloud' && <Stack spacing=\{1\}/)
  assert.match(source, /library\.storageType === 'remote_cloud'\s*\?\s*'远程网盘'/)
  assert.match(source, /hasRemoteCloudLibraries/)
})

test('MovieDetailPage restores DetailImageRail for cloud movies, checks usable image status, and disables cloud rename', () => {
  const source = read('src/pages/MovieDetailPage.tsx')
  assert.match(source, /function isUsableImageAsset\(/)
  assert.doesNotMatch(source, /\{!selectedIsCloud && <DetailImageRail/)
  assert.match(source, /<DetailImageRail/)
  assert.match(source, /按需截图/)
  assert.match(source, /disabled=\{busy \|\| playableFiles\.length === 0 \|\| isReadOnlyLibrary \|\| selectedIsCloud\}/)
  assert.match(source, /selectedIsRemoteCloud \? '删除影片 \/ 网盘文件' : selectedIsCloud \? '仅从资料库移除' : '永久删除原始影片'/)
})

test('FloatingCinemaPlayer unlocks GIF capture for cloud videos', () => {
  const source = read('src/components/FloatingCinemaPlayer.tsx')
  assert.doesNotMatch(source, /playback\.sourceType !== 'RemoteCloud' && playback\.sourceType !== 'RemoteMount'/)
})
