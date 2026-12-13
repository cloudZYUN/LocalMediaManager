import type { MediaItem } from '@/types/media'

/** Append one waterfall batch while keeping the existing card order and
 * guaranteeing each movie ID appears at most once. */
export function mergeWaterfallMovies(current: MediaItem[], incoming: MediaItem[]): MediaItem[] {
  if (incoming.length === 0) return current
  const known = new Set(current.map(item => item.dataId))
  const appended = incoming.filter(item => !known.has(item.dataId))
  return appended.length === 0 ? current : [...current, ...appended]
}

export function waterfallHasMore(loadedCount: number, total: number) {
  return loadedCount < total
}
