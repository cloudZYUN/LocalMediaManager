import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('remote connection test only renders success when success is explicitly true', () => {
  const dialog = read('src/components/RemoteConnectionManagerDialog.tsx')
  assert.match(dialog, /if \(result\.success === true\)/)
  assert.match(dialog, /else setError\(result\.message \|\| '远程连接测试失败。'\)/)
  assert.match(dialog, /\{error && <Alert severity="error">\{error\}<\/Alert>\}/)
  assert.match(dialog, /\{notice && <Alert severity="success">\{notice\}<\/Alert>\}/)
})

test('scan task provider labels distinguish remote cloud, cloud mount and local', () => {
  const page = read('src/pages/TasksPage.tsx')
  assert.match(page, /RemoteCloud: '远程网盘扫描'/)
  assert.match(page, /CloudMount: '网盘挂载扫描'/)
  assert.match(page, /Local: '本地扫描'/)
  assert.match(page, /if \(task\.type === 'Scan' && scanProviderNames\[raw\]\) return scanProviderNames\[raw\]/)
  const backend = read('backend/LocalMediaManager.Bridge/LibraryWorkflowService.cs')
  assert.match(backend, /ScanProviderForStorage/)
  assert.match(backend, /MediaLibraryStorageType\.RemoteCloud => "RemoteCloud"/)
  assert.match(backend, /MediaLibraryStorageType\.CloudMount => "CloudMount"/)
})
