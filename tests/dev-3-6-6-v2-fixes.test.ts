import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import test from 'node:test'

const repoRoot = process.cwd()
const read = (relPath: string) => readFileSync(join(repoRoot, relPath), 'utf8')

test('Landscape mode switches wall image source to full-size fanart while keeping manual toggle functional', () => {
  const card = read('src/components/MediaCard.tsx')
  const popover = read('src/components/workspace/MovieWallDisplayPopover.tsx')
  assert.match(popover, /wallImageSource:\s*posterOrientation === 'landscape' \? 'fanart' : 'thumbnail'/)
  assert.match(card, /resolveDisplayCoverUrl\(item\.coverUrl,\s*display\.wallImageSource\)/)
  assert.match(card, /wallImageSource !== 'fanart' \|\| currentVariant === 'original'/)
})

test('Built-in players provide clear external-player guidance for ISO disc images', () => {
  const floating = read('src/components/FloatingCinemaPlayer.tsx')
  const shell = read('src/layouts/AppShell.tsx')
  assert.match(floating, /playback\.extension\?\.trim\(\)\.toLowerCase\(\)\.replace\(\/\^\\\.\//)
  assert.match(floating, /ISO 光盘镜像/)
  assert.match(shell, /webPlayback\?\.extension\?\.trim\(\)\.toLowerCase\(\)\.replace\(\/\^\\\.\//)
  assert.match(shell, /ISO 光盘镜像/)
})

test('Custom tag batch movie assignment dialog is wired on tag cards and custom-tag wall header', () => {
  const bridge = read('src/services/bridge.ts')
  const dialog = read('src/components/CustomTagBatchAssignDialog.tsx')
  const entity = read('src/pages/EntityPage.tsx')
  const media = read('src/pages/MediaPage.tsx')

  assert.match(bridge, /tagMovieIds:\s*\(tagId: number\)\s*=>\s*request<\{ tagId: number; movieIds: number\[\] \}>\(`\/api\/tags\/\$\{tagId\}\/movie-ids`\)/)
  assert.match(dialog, /bridge\.tagMovieIds\(tag\.id\)/)
  assert.match(dialog, /bridge\.updateBatchTags\(movieIds,\s*\[tag\.id\],\s*\[\]\)/)
  assert.match(entity, /CustomTagBatchAssignDialog/)
  assert.match(entity, /批量添加影片到此标签/)
  assert.match(media, /CustomTagBatchAssignDialog/)
  assert.match(media, /添加影片到此标签/)
})
