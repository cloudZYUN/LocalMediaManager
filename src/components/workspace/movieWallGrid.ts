import {
  movieWallCardMinWidth,
  normalizeMovieWallDisplay,
  type MovieWallDisplaySettings,
  type MovieWallPosterOrientation,
  type MovieWallPosterSize,
} from '@/components/workspace/movieWallDisplay'

/** The card scale is relative to the medium preset, keeping 100% visually
 * identical to the existing medium card and every preset snap continuous. */


export function movieWallGridTemplate(
  orientation: MovieWallPosterOrientation,
  _size?: MovieWallPosterSize,
  scale = 100,
) {
  const min = movieWallCardMinWidth(orientation, scale)
  return `repeat(auto-fill, minmax(min(100%, ${min}px), 1fr))`
}

export function movieWallDisplayGridTemplate(display?: Partial<MovieWallDisplaySettings>) {
  const value = normalizeMovieWallDisplay(display)
  return movieWallGridTemplate(value.posterOrientation, value.posterSize, value.cardScale)
}

export function movieWallGridGap(scale = 100) {
  return scale < 85 ? 0.6 : 1.1
}

export function movieWallCompactCard(scale = 100) {
  return scale < 85
}
