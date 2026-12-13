export type ExternalWebPlayerKind = 'native' | 'vlc' | 'nplayer' | 'infuse' | 'potplayer' | 'iina'

export type WebDesktopPlayerKind = 'default' | 'potplayer' | 'vlc' | 'iina' | 'native' | 'custom'

export interface WebDesktopPlayerConfig {
  kind: WebDesktopPlayerKind
  customTemplate: string
}

export const DEFAULT_WEB_DESKTOP_PLAYER: WebDesktopPlayerConfig = {
  kind: 'default',
  customTemplate: '',
}

export const WEB_DESKTOP_PLAYER_STORAGE_KEY = 'lmm.web.desktopPlayer.v1'

const VALID_WEB_DESKTOP_PLAYER_KINDS = new Set<WebDesktopPlayerKind>([
  'default',
  'potplayer',
  'vlc',
  'iina',
  'native',
  'custom',
])

export function buildExternalPlayerHref(player: ExternalWebPlayerKind, streamUrl: string): string {
  const url = streamUrl.trim()
  switch (player) {
    case 'native':
      return url
    case 'vlc':
      return `vlc://${url}`
    case 'nplayer':
      return `nplayer-${url}`
    case 'infuse':
      return `infuse://x-callback-url/play?url=${encodeURIComponent(url)}`
    case 'potplayer':
      return `potplayer://${url}`
    case 'iina':
      return `iina://weblink?url=${encodeURIComponent(url)}`
  }
}

export function buildCustomPlayerHref(template: string, streamUrl: string): string | null {
  const trimmed = template.trim()
  if (!trimmed) return null
  const url = streamUrl.trim()
  const encoded = encodeURIComponent(url)
  const href = trimmed.includes('{encodedUrl}') || trimmed.includes('{url}')
    ? trimmed.replaceAll('{encodedUrl}', encoded).replaceAll('{url}', url)
    : `${trimmed}${url}`
  if (!/^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(href) || /^(javascript|data|vbscript):/i.test(href)) {
    return null
  }
  return href
}

export function resolveWebDesktopPlayerHref(
  config: WebDesktopPlayerConfig,
  streamUrl: string,
): { mode: 'default' } | { mode: 'native' | 'scheme'; href: string; label: string } {
  if (config.kind === 'default') return { mode: 'default' }
  if (config.kind === 'custom') {
    const customHref = buildCustomPlayerHref(config.customTemplate, streamUrl)
    return customHref ? { mode: 'scheme', href: customHref, label: 'custom' } : { mode: 'default' }
  }
  if (config.kind === 'native') {
    return { mode: 'native', href: buildExternalPlayerHref('native', streamUrl), label: 'native' }
  }
  return { mode: 'scheme', href: buildExternalPlayerHref(config.kind, streamUrl), label: config.kind }
}

export function normalizeWebDesktopPlayerConfig(raw?: Partial<WebDesktopPlayerConfig> | null): WebDesktopPlayerConfig {
  const kind = raw?.kind && VALID_WEB_DESKTOP_PLAYER_KINDS.has(raw.kind) ? raw.kind : 'default'
  return {
    kind,
    customTemplate: typeof raw?.customTemplate === 'string' ? raw.customTemplate.trim() : '',
  }
}

export function loadWebDesktopPlayerConfig(): WebDesktopPlayerConfig {
  if (typeof window === 'undefined' || !window.localStorage) return DEFAULT_WEB_DESKTOP_PLAYER
  try {
    const raw = window.localStorage.getItem(WEB_DESKTOP_PLAYER_STORAGE_KEY)
    if (!raw) return DEFAULT_WEB_DESKTOP_PLAYER
    return normalizeWebDesktopPlayerConfig(JSON.parse(raw) as Partial<WebDesktopPlayerConfig>)
  } catch {
    return DEFAULT_WEB_DESKTOP_PLAYER
  }
}

export function saveWebDesktopPlayerConfig(config: Partial<WebDesktopPlayerConfig>): WebDesktopPlayerConfig {
  const clean = normalizeWebDesktopPlayerConfig(config)
  if (typeof window !== 'undefined' && window.localStorage) {
    try {
      window.localStorage.setItem(WEB_DESKTOP_PLAYER_STORAGE_KEY, JSON.stringify(clean))
    } catch {
      // Ignore storage quota errors in restricted browser contexts.
    }
  }
  return clean
}

function triggerPlayerHref(mode: 'native' | 'scheme', href: string): void {
  if (mode === 'native') {
    window.open(href, '_blank', 'noopener,noreferrer')
    return
  }
  const link = document.createElement('a')
  link.href = href
  link.style.display = 'none'
  document.body.appendChild(link)
  link.click()
  window.setTimeout(() => link.remove(), 0)
}

export function launchWebDesktopPlayer(config: WebDesktopPlayerConfig, streamUrl: string): { launched: boolean; label: string } {
  const resolved = resolveWebDesktopPlayerHref(config, streamUrl)
  if (resolved.mode === 'default') return { launched: false, label: 'default' }
  triggerPlayerHref(resolved.mode, resolved.href)
  return { launched: true, label: resolved.label }
}

export function launchExternalWebPlayer(player: ExternalWebPlayerKind, streamUrl: string): void {
  const href = buildExternalPlayerHref(player, streamUrl)
  triggerPlayerHref(player === 'native' ? 'native' : 'scheme', href)
}

export function isMacOsClient(): boolean {
  if (typeof navigator === 'undefined') return false
  const platform = `${navigator.platform ?? ''} ${navigator.userAgent ?? ''}`
  return /macintosh|mac os x|macintel|macppc|mac68k/i.test(platform) && !/iphone|ipad|ipod/i.test(platform)
}

export function buildM3uPlaylistContent(streamUrl: string, title?: string): string {
  const cleanUrl = streamUrl.trim()
  const cleanTitle = (title ?? '').replace(/[\r\n]+/g, ' ').trim() || 'LocalMediaManager Video'
  return `#EXTM3U\n#EXTINF:-1,${cleanTitle}\n${cleanUrl}\n`
}

export function sanitizeM3uFilename(title?: string): string {
  const base = (title ?? '')
    .replace(/[<>:"/\\|?*\u0000-\u001f]+/g, '_')
    .replace(/\s+/g, ' ')
    .trim()
    .slice(0, 80)
  return `${base || 'playback'}.m3u`
}

export function downloadM3uPlaylist(streamUrl: string, title?: string): boolean {
  if (typeof document === 'undefined' || typeof Blob === 'undefined' || typeof URL === 'undefined') return false
  const url = streamUrl.trim()
  if (!url) return false
  try {
    const content = buildM3uPlaylistContent(url, title)
    const blob = new Blob([content], { type: 'audio/x-mpegurl;charset=utf-8' })
    const objectUrl = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = objectUrl
    link.download = sanitizeM3uFilename(title)
    link.style.display = 'none'
    document.body.appendChild(link)
    link.click()
    window.setTimeout(() => {
      link.remove()
      URL.revokeObjectURL(objectUrl)
    }, 15_000)
    return true
  } catch {
    return false
  }
}
