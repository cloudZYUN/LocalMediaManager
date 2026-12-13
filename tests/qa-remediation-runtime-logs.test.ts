import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import {
  clearFrontendErrorBuffer,
  getFrontendErrorSnapshot,
  recordFrontendError,
} from '../src/services/frontendErrorBuffer.ts'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('frontendErrorBuffer keeps a bounded 100-entry redacted ring buffer', () => {
  clearFrontendErrorBuffer()
  for (let i = 0; i < 120; i += 1) {
    recordFrontendError({
      type: 'api_error',
      message: `request #${i} Authorization: Bearer secret-${i} token=tok-${i}`,
      url: `/api/demo?token=abc${i}&sign=xyz`,
      status: 502,
    })
  }
  const entries = getFrontendErrorSnapshot()
  assert.equal(entries.length, 100)
  assert.match(entries[0].message, /request #20/)
  assert.match(entries[99].message, /request #119/)
  assert.doesNotMatch(entries[99].message, /secret-119/)
  assert.doesNotMatch(entries[99].message, /tok-119/)
  assert.doesNotMatch(entries[99].url ?? '', /abc119/)
  assert.doesNotMatch(entries[99].url ?? '', /xyz/)
  clearFrontendErrorBuffer()
})

test('access token store no longer writes secrets to Web Storage or appends query tokens', () => {
  const store = read('src/services/accessTokenStore.ts')
  assert.doesNotMatch(store, /localStorage\.setItem/)
  assert.doesNotMatch(store, /sessionStorage\.setItem/)
  assert.doesNotMatch(store, /export function withAccessToken/)
  const bridge = read('src/services/bridge.ts')
  assert.doesNotMatch(bridge, /await import\(['"]@\/services\/accessTokenStore['"]\)/)
})

test('diagnostics category retires PerformanceDiagnosticsSection and ProviderPlayground and mounts RuntimeLogsSection', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  assert.match(settings, /RuntimeLogsSection/)
  assert.match(settings, /一键导出日志包/)
  assert.match(settings, /导出时隐藏媒体文件名/)
  assert.doesNotMatch(settings, /<PerformanceDiagnosticsSection/)
  assert.doesNotMatch(settings, /<ProviderPlayground/)
})

test('router provides wildcard NotFound fallback and AiProvidersPage offers presets', () => {
  const router = read('src/app/router.tsx')
  assert.match(router, /path:\s*'\*'/)
  const dialog = read('src/components/workspace/AiProviderConfigDialog.tsx')
  assert.match(dialog, /xAI Grok/)
  assert.match(dialog, /DeepSeek/)
})
