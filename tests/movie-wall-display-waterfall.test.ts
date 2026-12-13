import test from 'node:test'
import assert from 'node:assert/strict'
import {
  MOVIE_WALL_CARD_SCALE_DEFAULT,
  movieWallCardMinWidth,
  movieWallPresetForScale,
  movieWallPresetScale,
  normalizeMovieWallDisplay,
  withLatestMovieWallDisplay,
} from '../src/components/workspace/movieWallDisplay.ts'
import { localizeMetadataText } from '../src/utils/metadataTermLabels.ts'
import { mergeWaterfallMovies } from '../src/components/workspace/movieWallWaterfall.ts'
import type { MediaItem } from '../src/types/media.ts'

test('movie wall card scale and presets stay bidirectionally linked', () => {
  const medium = normalizeMovieWallDisplay({ posterSize: 'medium', posterOrientation: 'portrait' })
  assert.equal(medium.cardScale, MOVIE_WALL_CARD_SCALE_DEFAULT)
  assert.equal(movieWallPresetForScale('portrait', 100), 'medium')

  const small = normalizeMovieWallDisplay({ posterSize: 'small', posterOrientation: 'portrait' })
  assert.equal(small.cardScale, movieWallPresetScale.portrait.small)
  assert.equal(movieWallPresetForScale('portrait', small.cardScale!), 'small')

  const custom = normalizeMovieWallDisplay({ posterSize: 'small', posterOrientation: 'portrait', cardScale: 87 })
  assert.equal(custom.cardScale, 87)
  assert.equal(movieWallPresetForScale('portrait', 87), undefined)

  assert.equal(normalizeMovieWallDisplay({ cardScale: 20 }).cardScale, 70)
  assert.equal(normalizeMovieWallDisplay({ cardScale: 300 }).cardScale, 150)
})

test('card scale changes grid density without changing orientation', () => {
  assert.equal(movieWallCardMinWidth('portrait', 100), 190)
  assert.equal(movieWallCardMinWidth('portrait', 70), 133)
  assert.equal(movieWallCardMinWidth('landscape', 150), 450)
})

test('waterfall batch merge preserves order and deduplicates by movie id', () => {
  const first = [{ dataId: 1 }, { dataId: 2 }] as unknown as MediaItem[]
  const incoming = [{ dataId: 2 }, { dataId: 3 }, { dataId: 4 }] as unknown as MediaItem[]
  const merged = mergeWaterfallMovies(first, incoming)
  assert.deepEqual(merged.map(item => item.dataId), [1, 2, 3, 4])
  assert.equal(mergeWaterfallMovies(merged, incoming), merged)
})

test('browse mode defaults to pagination and waterfall remains opt-in', () => {
  assert.equal(normalizeMovieWallDisplay({}).browseMode, 'pagination')
  assert.equal(normalizeMovieWallDisplay({ browseMode: 'waterfall' }).browseMode, 'waterfall')
})

test('legacy global crop values fall back to smart crop', () => {
  assert.equal(normalizeMovieWallDisplay({ coverCropMode: 'Left' }).coverCropMode, 'AutoFace')
  assert.equal(normalizeMovieWallDisplay({ coverCropMode: 'Right' }).coverCropMode, 'AutoFace')
})

test('settings save prefers the display popover cache snapshot', () => {
  const oldDraft = { movieWallDisplay: normalizeMovieWallDisplay({ posterSize: 'small' }) }
  const latest = normalizeMovieWallDisplay({ posterSize: 'large', browseMode: 'waterfall' })
  const merged = withLatestMovieWallDisplay(oldDraft, latest)
  assert.equal(merged.movieWallDisplay.posterSize, 'large')
  assert.equal(merged.movieWallDisplay.browseMode, 'waterfall')
})

test('legacy English sync summaries are localized for users', () => {
  const text = localizeMetadataText('本片标记为 partial，缺失：Rating、Director；来源失败：Javinizer')
  assert.equal(text, '本片标记为 部分完成，缺失：评分、导演；来源失败：Javinizer')
})
