import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'

const repoRoot = path.resolve(import.meta.dirname, '..')
const read = (rel: string) => fs.readFileSync(path.join(repoRoot, rel), 'utf8')

test('Release 3.4.5 QA fixes cover Settings single-line rows, proxy mismatch warning, no_proxy, and Task JSON summaries', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  const tasks = read('src/pages/TasksPage.tsx')
  const template = read('src/utils/scraperComposeTemplate.ts')
  const controller = read('fnos/cmd/scraper_deploy_controller.py')

  // #1: Single-line concise descriptions on external sync providers (Crawl4AI UI removed in 3.5.0)
  assert.match(settings, /description="多站聚合：影片元数据、演员、封面与预览图补充。"/)
  assert.doesNotMatch(settings, /Crawl4AI 联网补缺/)

  // #2: TasksPage human-readable formatter for legacy JSON summaries
  assert.match(tasks, /function formatTaskResultSummary/)
  assert.match(tasks, /formatTaskResultSummary\(task\.resultSummary\)/)

  // #8 & #10: lowercase no_proxy in controller & template + unified proxy relay wiring
  assert.match(controller, /no_proxy:\s*localhost,127\.0\.0\.1/)
  assert.match(controller, /'no_proxy:' in text/)
  assert.match(template, /no_proxy:\s*"localhost,127\.0\.0\.1/)
  assert.match(settings, /UNIFIED_CONTAINER_PROXY_RELAY_URL/)
  assert.match(settings, /LMM 统一代理中继/)
})
