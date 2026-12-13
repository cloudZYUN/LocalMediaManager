import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('library delete dialog is minimal and always removes exclusive movie records', () => {
  const page = read('src/pages/LibrariesPage.tsx')
  assert.doesNotMatch(page, /删除媒体库定义/)
  assert.doesNotMatch(page, /removeExclusiveMovies/)
  assert.match(page, /不会删除硬盘或网盘上的原始视频文件/)
  assert.match(page, /将同时移除本库的/)
  assert.match(page, /仅清理本库的文件关联/)
})

test('built-in player no longer offers or auto-starts compatibility transcoding', () => {
  const player = read('src/components/FloatingCinemaPlayer.tsx')
  assert.doesNotMatch(player, /防抖兼容播放/)
  assert.doesNotMatch(player, /正在启动防抖/)
  assert.doesNotMatch(player, /autoFallbackUsedRef\.current\s*=\s*true/)
  assert.match(player, /改用本地播放器打开/)
})

test('access lock screen does not touch movie APIs before unlock', () => {
  const gate = read('src/components/AccessLockGate.tsx')
  assert.doesNotMatch(gate, /from '@\/services\/bridge'/)
  assert.doesNotMatch(gate, /movie|movies|actress|cover/i)
  assert.match(gate, /accessLock\.status/)
  assert.match(gate, /accessLock\.reset/)
})

test('access lock stores only salted hashes in an independent config file', () => {
  const backend = read('backend/LocalMediaManager.Bridge/AccessLockService.cs')
  assert.match(backend, /Rfc2898DeriveBytes\.Pbkdf2/)
  assert.match(backend, /access-lock\.json/)
  assert.match(backend, /LMM_RESET_ACCESS_LOCK/)
  assert.doesNotMatch(backend, /PasswordHash\\s*=\\s*password/)
})
