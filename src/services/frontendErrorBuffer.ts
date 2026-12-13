import type { FrontendErrorEntry } from '@/types/settings'

const MAX_ENTRIES = 100
const buffer: FrontendErrorEntry[] = []
let installed = false

function redactString(value?: string): string {
  if (!value) return ''
  return value
    .replace(/([?&](?:token|sign|signature|auth|key|raw_url|access_token|ticket|password|secret|api_key)=)[^&\s]+/gi, '$1<redacted>')
    .replace(/(bearer\s+|token=|password=|secret=|api[_-]?key=|javinizer_session=)[^\s;&]+/gi, '$1<redacted>')
    .slice(0, 600)
}

function currentRoute(): string {
  if (typeof window === 'undefined') return ''
  return (window.location.hash || window.location.pathname || '/').split('?')[0]
}

function currentViewport(): string {
  if (typeof window === 'undefined') return ''
  return `${window.innerWidth}x${window.innerHeight}`
}

export function recordFrontendError(entry: Omit<FrontendErrorEntry, 'timestamp' | 'route' | 'viewport'> & {
  timestamp?: string
  route?: string
  viewport?: string
}) {
  const item: FrontendErrorEntry = {
    timestamp: entry.timestamp ?? new Date().toISOString(),
    type: entry.type,
    message: redactString(entry.message) || '(empty error)',
    route: entry.route ?? currentRoute(),
    viewport: entry.viewport ?? currentViewport(),
    url: entry.url ? redactString(entry.url) : undefined,
    status: entry.status,
  }
  buffer.push(item)
  if (buffer.length > MAX_ENTRIES) {
    buffer.splice(0, buffer.length - MAX_ENTRIES)
  }
}

export function getFrontendErrorSnapshot(): FrontendErrorEntry[] {
  return [...buffer]
}

export function clearFrontendErrorBuffer() {
  buffer.length = 0
}

export function installFrontendErrorBuffer() {
  if (installed || typeof window === 'undefined') return
  installed = true

  window.addEventListener('error', (event) => {
    const detail = event.error instanceof Error
      ? `${event.error.name}: ${event.error.message}`
      : (event.message || 'Unknown window error')
    recordFrontendError({
      type: 'window_error',
      message: detail,
      url: event.filename ? `${event.filename}:${event.lineno ?? 0}:${event.colno ?? 0}` : undefined,
    })
  })

  window.addEventListener('unhandledrejection', (event) => {
    const reason = event.reason
    const detail = reason instanceof Error
      ? `${reason.name}: ${reason.message}`
      : typeof reason === 'string'
        ? reason
        : 'Unhandled promise rejection'
    recordFrontendError({
      type: 'unhandled_rejection',
      message: detail,
    })
  })
}
