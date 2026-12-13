import {
  normalizeMovieWallDisplay,
  publishMovieWallDisplay,
  type MovieWallDisplaySettings,
} from '@/components/workspace/movieWallDisplay'
import { bridge } from '@/services/bridge'

const SAVE_DEBOUNCE_MS = 450
let pending: MovieWallDisplaySettings | undefined
let timer: number | undefined
let saveChain: Promise<void> = Promise.resolve()

function scheduleFlush() {
  if (typeof window === 'undefined') return
  if (timer !== undefined) window.clearTimeout(timer)
  timer = window.setTimeout(() => {
    timer = undefined
    void flush()
  }, SAVE_DEBOUNCE_MS)
}

async function flush() {
  const value = pending
  pending = undefined
  if (!value) return
  saveChain = saveChain.then(async () => {
    try {
      const current = await bridge.allSettings(true)
      await bridge.saveAllSettings({ ...current, movieWallDisplay: value })
      // If another slider movement arrived while the request was in flight,
      // persist the newest value instead of silently dropping it.
      if (pending) scheduleFlush()
    } catch {
      // Display preferences are cosmetic; leave the local cache/event state
      // intact and let the next interaction retry the backend write.
      if (pending) scheduleFlush()
    }
  }).catch(() => undefined)
  await saveChain
}

/** Update every mounted wall immediately, then debounce one Coordinator-backed
 * `settings.movieWallDisplay` save. This deliberately reuses the one settings
 * endpoint instead of introducing a second Settings writer. */
export function updateMovieWallDisplay(value: Partial<MovieWallDisplaySettings>): MovieWallDisplaySettings {
  const display = normalizeMovieWallDisplay(value)
  publishMovieWallDisplay(display)
  pending = display
  scheduleFlush()
  return display
}

/** Settings page edits preview immediately but stay in its normal unified Save
 * draft; the popover uses updateMovieWallDisplay for auto-save. */
export function previewMovieWallDisplay(value: Partial<MovieWallDisplaySettings>): MovieWallDisplaySettings {
  return publishMovieWallDisplay(value)
}
