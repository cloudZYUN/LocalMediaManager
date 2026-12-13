import test from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'

const repoRoot = path.resolve(import.meta.dirname, '..')

function read(relPath: string) {
  return fs.readFileSync(path.join(repoRoot, relPath), 'utf8')
}

test('AppShell exposes AI 智能助手 sidebar entry while hiding legacy AI Provider and AI 中心 labels', () => {
  const appShell = read('src/layouts/AppShell.tsx')
  assert.doesNotMatch(appShell, /['"]AI Provider['"]/)
  assert.doesNotMatch(appShell, /['"]AI 中心['"]/)
  assert.match(appShell, /['"]AI 智能助手['"],\s*['"]\/ai-providers['"]/)
  assert.match(appShell, /NavAiIcon/)
  const router = read('src/app/router.tsx')
  assert.match(router, /folder-collection\/:libraryId/)
  assert.match(router, /ai-providers/)
})

test('SettingsPage removes duplicate DiagnosticsCardWall from both plugins and diagnostics tabs', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  const diagnosticsIdx = settings.indexOf("category === 'diagnostics'")
  const pluginsIdx = settings.indexOf('function PluginsSection(')
  assert.ok(diagnosticsIdx > 0 && pluginsIdx > diagnosticsIdx)
  assert.doesNotMatch(settings, /<DiagnosticsCardWall/)
})

test('LibrariesPage provides unified top scan-all buttons and moves single-library scan to card menu', () => {
  const libraries = read('src/pages/LibrariesPage.tsx')
  const bridge = read('src/services/bridge.ts')
  assert.match(bridge, /scanAllLibraries:\s*\(fullScan = false, autoSync = true, forceRefresh = false\)/)
  assert.match(libraries, /bridge\.scanAllLibraries\(fullScan, true, forceRefresh \|\| fullScan\)/)
  assert.match(libraries, /scanAll\(false\)/)
  assert.match(libraries, /scanAll\(true\)/)
  assert.match(libraries, /单库增量扫描/)
  assert.match(libraries, /单库全量扫描/)
})

test('MovieWall collapses folder collections cleanly and FolderCollectionPage handles TV-series detail UX', () => {
  const movieWall = read('src/components/workspace/MovieWall.tsx')
  const mediaCard = read('src/components/MediaCard.tsx')
  const folderPage = read('src/pages/FolderCollectionPage.tsx')
  const bridge = read('src/services/bridge.ts')

  assert.match(movieWall, /collapseFolders:/)
  assert.match(movieWall, /\/folder-collection\/\$\{item\.folderLibraryId\}/)
  assert.doesNotMatch(movieWall, /folderSortOptions/)
  assert.match(mediaCard, /item\.isFolderCollection/)
  assert.match(mediaCard, /合集 · \$\{episodeCount\} 集/)
  assert.match(folderPage, /bridge\.folderCollectionDetail/)
  assert.match(folderPage, /bridge\.folderCollectionMovieIds/)
  assert.match(folderPage, /整夹重命名/)
  assert.match(folderPage, /整夹截图/)
  assert.match(bridge, /\/api\/libraries\/\$\{libraryId\}\/folder-collection/)
})
