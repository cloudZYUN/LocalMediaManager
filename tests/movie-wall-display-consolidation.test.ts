import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'

const readSource = (relative: string) =>
  readFileSync(new URL(`../${relative}`, import.meta.url), 'utf8')

test('display popover has single-line browse choices and no global crop control', () => {
  const source = readSource('src/components/workspace/MovieWallDisplayPopover.tsx')
  assert.doesNotMatch(source, /底部页码/)
  assert.doesNotMatch(source, /无限加载/)
  assert.doesNotMatch(source, /封面裁切/)
  assert.match(source, /label: '分页浏览'/)
  assert.match(source, /label: '瀑布流'/)
})

test('movie wall display entry is an icon-only labeled button', () => {
  const source = readSource('src/components/workspace/MovieWall.tsx')
  assert.doesNotMatch(source, /显示 · /)
  assert.match(source, /aria-label="显示设置"/)
  assert.match(source, /title="显示设置"/)
})

test('settings page no longer renders the duplicate movie wall display card', () => {
  const source = readSource('src/pages/SettingsPage.tsx')
  assert.doesNotMatch(source, /影片墙显示/)
  assert.doesNotMatch(source, /MovieWallSection/)
})
