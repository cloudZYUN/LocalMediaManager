export type MovieWallPosterOrientation = 'portrait' | 'landscape'
export type MovieWallPosterSize = 'small' | 'medium' | 'large'
export type MovieImageSource = 'poster' | 'thumbnail' | 'fanart'
export type MovieWallDefaultViewMode = 'grid' | 'list'
export type MovieWallBrowseMode = 'pagination' | 'waterfall'

export interface MovieWallDisplaySettings {
  posterOrientation: MovieWallPosterOrientation
  posterSize: MovieWallPosterSize
  wallImageSource: MovieImageSource
  detailImageSource: MovieImageSource
  defaultViewMode: MovieWallDefaultViewMode
  coverCropMode: 'AutoFace' | 'Left' | 'Center' | 'Right'
  browseMode?: MovieWallBrowseMode
  cardScale?: number
}

export const MOVIE_WALL_DISPLAY_UPDATED_EVENT = 'lmm:movie-wall-display-updated'
export const MOVIE_WALL_CARD_SCALE_MIN = 70
export const MOVIE_WALL_CARD_SCALE_MAX = 150
export const MOVIE_WALL_CARD_SCALE_DEFAULT = 100

export const defaultMovieWallDisplay: MovieWallDisplaySettings = {
  posterOrientation: 'portrait',
  posterSize: 'medium',
  wallImageSource: 'poster',
  detailImageSource: 'fanart',
  defaultViewMode: 'grid',
  coverCropMode: 'AutoFace',
  browseMode: 'pagination',
  cardScale: MOVIE_WALL_CARD_SCALE_DEFAULT,
}

export const movieWallAspectRatio: Record<MovieWallPosterOrientation, string> = {
  portrait: '2 / 3',
  landscape: '16 / 9',
}

export const movieWallMinWidth: Record<MovieWallPosterOrientation, Record<MovieWallPosterSize, number>> = {
  portrait: {
    small: 150,
    medium: 190,
    large: 240,
  },
  landscape: {
    small: 220,
    medium: 300,
    large: 380,
  },
}

/** Preset zoom is relative to the medium card so a 100% custom scale always
 * matches the existing “medium” card rather than changing with orientation. */
export const movieWallPresetScale: Record<MovieWallPosterOrientation, Record<MovieWallPosterSize, number>> = {
  portrait: { small: 79, medium: 100, large: 126 },
  landscape: { small: 73, medium: 100, large: 127 },
}

export function movieWallCardMinWidth(orientation: MovieWallPosterOrientation, scale = 100) {
  return Math.round(movieWallMinWidth[orientation].medium * Math.max(MOVIE_WALL_CARD_SCALE_MIN, Math.min(MOVIE_WALL_CARD_SCALE_MAX, scale)) / 100)
}

export function movieWallScaleForPreset(orientation: MovieWallPosterOrientation, size: MovieWallPosterSize) {
  return movieWallPresetScale[orientation][size]
}

export function movieWallPresetForScale(orientation: MovieWallPosterOrientation, scale: number): MovieWallPosterSize | undefined {
  return (['small', 'medium', 'large'] as const).find(size => Math.abs(movieWallPresetScale[orientation][size] - Math.round(scale)) <= 1)
}

export function movieWallBrowseMode(value?: Partial<MovieWallDisplaySettings>): MovieWallBrowseMode {
  return value?.browseMode === 'waterfall' ? 'waterfall' : 'pagination'
}

export function normalizeMovieWallDisplay(value?: Partial<MovieWallDisplaySettings>): MovieWallDisplaySettings {
  const posterOrientation = value?.posterOrientation === 'landscape' ? 'landscape' : 'portrait'
  const posterSize = value?.posterSize === 'small' || value?.posterSize === 'large' ? value.posterSize : 'medium'
  const wallImageSource = value?.wallImageSource === 'thumbnail' || value?.wallImageSource === 'fanart' ? value.wallImageSource : 'poster'
  const detailImageSource = value?.detailImageSource === 'poster' || value?.detailImageSource === 'thumbnail' ? value.detailImageSource : 'fanart'
  const defaultViewMode = value?.defaultViewMode === 'list' ? 'list' : 'grid'
  // The global crop selector was removed. Always fall back to smart face crop
  // so an old persisted Left/Center/Right value cannot override per-card choices.
  const coverCropMode = 'AutoFace' as const
  const requestedScale = typeof value?.cardScale === 'number' && Number.isFinite(value.cardScale)
    ? value.cardScale
    : movieWallScaleForPreset(posterOrientation, posterSize)
  const cardScale = Math.min(MOVIE_WALL_CARD_SCALE_MAX, Math.max(MOVIE_WALL_CARD_SCALE_MIN, Math.round(requestedScale)))
  return {
    posterOrientation,
    posterSize,
    wallImageSource,
    detailImageSource,
    defaultViewMode,
    coverCropMode,
    browseMode: value?.browseMode === 'waterfall' ? 'waterfall' : 'pagination',
    cardScale,
  }
}

/** SettingsPage must never overwrite a display change that the popover has
 * already persisted. The popover writes this cache synchronously before the
 * debounced backend save, so the cache is the freshest cross-page snapshot. */
export function withLatestMovieWallDisplay<T extends { movieWallDisplay: MovieWallDisplaySettings }>(
  draft: T,
  cached?: MovieWallDisplaySettings,
): T {
  return cached ? { ...draft, movieWallDisplay: normalizeMovieWallDisplay(cached) } : draft
}

const MOVIE_WALL_DISPLAY_CACHE_KEY = 'lmm.movieWallDisplay.v1'

export function readCachedMovieWallDisplay(): MovieWallDisplaySettings | undefined {
  try {
    const raw = window.localStorage.getItem(MOVIE_WALL_DISPLAY_CACHE_KEY)
    return raw ? normalizeMovieWallDisplay(JSON.parse(raw)) : undefined
  } catch {
    return undefined
  }
}

export function writeCachedMovieWallDisplay(value: MovieWallDisplaySettings) {
  try {
    window.localStorage.setItem(MOVIE_WALL_DISPLAY_CACHE_KEY, JSON.stringify(normalizeMovieWallDisplay(value)))
  } catch {
    // ignore storage quota errors
  }
}

/** Cache first, then broadcast to every mounted wall/page. The backend write is
 * intentionally handled by movieWallDisplaySync so the popover and settings page
 * share one debounce and cannot save two competing display states. */
export function publishMovieWallDisplay(value: Partial<MovieWallDisplaySettings>): MovieWallDisplaySettings {
  const display = normalizeMovieWallDisplay(value)
  writeCachedMovieWallDisplay(display)
  if (typeof window !== 'undefined') {
    window.dispatchEvent(new CustomEvent<MovieWallDisplaySettings>(MOVIE_WALL_DISPLAY_UPDATED_EVENT, { detail: display }))
  }
  return display
}
