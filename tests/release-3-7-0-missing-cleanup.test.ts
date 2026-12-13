import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('library card exposes inline and menu cleanup entries with correct visibility', () => {
  const page = read('src/pages/LibrariesPage.tsx')
  assert.match(page, /action=\{library\.missingCount > 0/)
  assert.match(page, />清理缺失<\/Button>/)
  assert.match(page, /key="purge-missing"/)
  assert.match(page, /disabled=\{\(cardMenu\.library\.missingCount === 0/)
  assert.match(page, /<LibraryMissingCleanupDialog/)
  assert.doesNotMatch(page, /<MissingMoviesCleanupDialog/)
})

test('library cleanup dialog scopes counts and explains source safety', () => {
  const dialog = read('src/components/LibraryMissingCleanupDialog.tsx')
  assert.match(dialog, /preview\.missingFileCount/)
  assert.match(dialog, /preview\.orphanMovies/)
  assert.match(dialog, /仅清理数据库记录，不会删除硬盘或网盘上的任何源文件/)
  assert.match(dialog, /bridge\.cleanupLibraryMissing/)
  assert.match(dialog, /cleanupLibraryMissing\(library\.id, preview\.confirmationToken\)/)
})

test('missing cleanup result carries removed movie count', () => {
  const types = read('src/types/media.ts')
  assert.match(types, /orphanMovies: number/)
  assert.match(types, /removedMovies: number/)
})

test('movie detail ignores Missing files when choosing the default playback file', () => {
  const page = read('src/pages/MovieDetailPage.tsx')
  assert.match(page, /file\.existsState !== 'Missing'/)
  assert.match(page, /const selectedFile = playableFiles\.find\(file => file\.id === selectedMediaFileId\) \?\? playableFiles\[0\]/)
})
