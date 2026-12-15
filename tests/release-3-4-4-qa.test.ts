import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'

const repoRoot = path.resolve(import.meta.dirname, '..')
const read = (rel: string) => fs.readFileSync(path.join(repoRoot, rel), 'utf8')

test('Release 3.4.4 QA round fixes are wired across Settings, SmartOrganization, Tasks, and controller', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  const smartOrg = read('src/pages/SmartOrganizationPage.tsx')
  const tasks = read('src/pages/TasksPage.tsx')
  const controller = read('fnos/cmd/scraper_deploy_controller.py')

  // #1: NAS missing image / compose warning and redeploy affordance
  assert.match(settings, /补齐并重新部署/)
  assert.match(settings, /composeOutdated/)
  assert.match(controller, /inspect_image_exists/)
  assert.match(controller, /read_compose_info/)

  // #2: Javinizer retired with automatic legacy cleanup in controller and Settings
  assert.match(controller, /cleanup_legacy_javinizer/)
  assert.doesNotMatch(settings, /javinizerTokenReady/)
  assert.doesNotMatch(settings, /Javinizer Token 已就绪/)

  // #3 & #4: refreshDiagnostics tests enabled metadata plugins independently while AiProviderConfigDialog keeps AI test button
  assert.match(settings, /probingProviders/)
  assert.doesNotMatch(settings, /bridge\.testAiProvider/)
  const aiDialog = read('src/components/workspace/AiProviderConfigDialog.tsx')
  assert.match(aiDialog, /bridge\.testAiProvider/)
  assert.match(aiDialog, /'测试连接'/)
  assert.doesNotMatch(aiDialog, /测试连接 \/ 查余额/)

  // #5: Crawl4AI UI removed, AI enrich flag retained in AiProviderConfigDialog + Problem Center '未 AI 补全' + eligibleIds batch call
  assert.doesNotMatch(settings, /testCrawl4Ai/)
  assert.doesNotMatch(settings, /preferForWebEnrich/)
  assert.match(aiDialog, /preferForWebEnrich/)
  assert.match(smartOrg, /未 AI 补全/)
  assert.match(smartOrg, /enqueueWebEnrich\(eligibleIds,\s*true\)/)
  assert.match(smartOrg, /enqueueWebEnrich\(\[movieId\],\s*false\)/)

  // #6 & #7: TasksPage status filter label distinction and filter reset placed before clear-all
  assert.match(tasks, /label:\s*'部分完成'/)
  assert.match(tasks, /label:\s*'需要处理（失败\/未命中）'/)
  assert.doesNotMatch(tasks, /onClearFilters/)
  const clearFilterIdx = tasks.indexOf('清除筛选')
  const clearAllIdx = tasks.indexOf('清除所有任务')
  assert.ok(clearFilterIdx > 0 && clearAllIdx > clearFilterIdx, '清除筛选 must sit beside filter dropdowns before 清除所有任务')
})
