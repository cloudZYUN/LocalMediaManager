import { bridge, currentClientRuntime, serverOrigin } from '@/services/bridge'
import { isWebClient } from '@/services/clientPlatform'
import { launchWebDesktopPlayer, loadWebDesktopPlayerConfig } from '@/services/externalPlayerLinks'
import { isFnosMobileApp, tryOpenInFnosNativePlayer } from '@/services/fnosHostPlayback'
import type { AdvancedSearchFilters, PlaybackSource } from '@/types/media'
import { resolvePlaybackSource, type PlaybackMode } from '@/services/playbackSource'
import { pathBaseName } from '@/utils/format'

export interface ActivePlaybackState {
  movieId: number
  mediaFileId: number
  mode: 'web' | 'external'
}

export interface WebPlaybackQueueItem {
  movieId: number
  mediaFileId?: number
  displayName?: string
}

export interface PlayMovieMeta {
  code?: string
  title?: string
  lastPositionSeconds?: number
  isMultiFile?: boolean
  queue?: WebPlaybackQueueItem[]
  queueIndex?: number
  forceWebPlayer?: boolean
  sourceType?: string
}

export const LMM_ACTIVE_PLAYBACK_EVENT = 'lmm:active-playback-changed'
let activePlaybackState: ActivePlaybackState | undefined

export function getActivePlayback() {
  return activePlaybackState
}

export function setActivePlayback(next: ActivePlaybackState) {
  activePlaybackState = next
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function')
    window.dispatchEvent(new CustomEvent(LMM_ACTIVE_PLAYBACK_EVENT, { detail: next }))
}

export function clearActivePlayback() {
  if (!activePlaybackState) return
  activePlaybackState = undefined
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function')
    window.dispatchEvent(new CustomEvent(LMM_ACTIVE_PLAYBACK_EVENT, { detail: undefined }))
}

function playbackMode(): PlaybackMode {
  if (isWebClient()) return 'Web'
  return currentClientRuntime()?.serverMode === 'Remote' ? 'Remote' : 'Local'
}

function isMobileWebViewport(): boolean {
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return false
  return window.matchMedia('(max-width: 899.95px)').matches
    || window.matchMedia('(pointer: coarse) and (max-height: 540px) and (max-width: 1024px)').matches
}

function isConnectivityError(error: unknown) {
  const message = error instanceof Error ? error.message : String(error)
  return /超时|不可达|failed to fetch|networkerror|load failed|连接失败|连接被拒绝/i.test(message)
}

export function resolvePlaybackUrl(url: string, base = serverOrigin(), web = isWebClient()) {
  try {
    // Server APIs intentionally return root-relative paths. In fnOS Web the
    // gateway lives below an application prefix, so preserve that prefix for
    // API stream URLs instead of letting URL() resolve them from site root.
    const candidate = web && url.startsWith('/api/') ? `${base}${url}` : url
    return new URL(candidate, base).toString()
  } catch { return '' }
}

async function recordRemotePlaybackAfterStream(movieId: number, selectedMediaFileId: number, recordedMediaFileId: number, ticket: { token: string; expiresAt: string }) {
  const resourceId = selectedMediaFileId || movieId
  const expiry = Date.parse(ticket.expiresAt)
  const deadline = Math.min(Date.now() + 30_000, Number.isFinite(expiry) ? expiry : Infinity)
  while (Date.now() < deadline) {
    let requested = false
    try {
      requested = (await bridge.streamTicketState(ticket.token, resourceId)).requested
    } catch {
      // A transient status request must not turn a player launch into a false play.
    }
    if (requested) {
      const playedAt = new Date().toISOString()
      await bridge.recordPlayback(movieId, {
        mediaFileId: recordedMediaFileId,
        startedAt: playedAt,
        endedAt: playedAt,
        playerName: 'windows-external-http-stream',
      })
      return
    }
    await new Promise(resolve => window.setTimeout(resolve, 1500))
  }
}

export interface WebPlaybackLaunchDetail {
  movieId: number
  mediaFileId: number
  url: string
  displayName: string
  lastPositionSeconds: number
  isMultiFile: boolean
  fnosHostPath?: string
  localFilePath?: string
  extension?: string
  playbackMode?: 'direct' | 'hls-mp4-ctts' | 'hls-remux' | 'hls-transcode'
  hlsUrl?: string
  transcodeHlsUrl?: string
  durationSeconds?: number
  repairReason?: string
  queue?: WebPlaybackQueueItem[]
  queueIndex?: number
  filters?: AdvancedSearchFilters
  sourceType?: string
}

async function dispatchBuiltInPlayback(
  movieId: number,
  resolvedMediaFileId: number,
  url: string,
  filters: AdvancedSearchFilters,
  movieMeta?: PlayMovieMeta,
  extras?: {
    fnosHostPath?: string
    localFilePath?: string
    extension?: string
    playbackMode?: 'direct' | 'hls-mp4-ctts' | 'hls-remux' | 'hls-transcode'
    hlsUrl?: string
    transcodeHlsUrl?: string
    durationSeconds?: number
    repairReason?: string
  },
) {
  let displayName = movieMeta?.code?.trim() || movieMeta?.title?.trim() || ''
  let isMultiFile = movieMeta?.isMultiFile ?? Boolean(movieMeta?.queue?.length && movieMeta.queue.length > 1)
  let lastPositionSeconds = isMultiFile ? 0 : movieMeta?.lastPositionSeconds
  if (!displayName || lastPositionSeconds === undefined || movieMeta?.isMultiFile === undefined) {
    const movie = await bridge.movie(movieId).catch(() => undefined)
    const videoFiles = (movie?.mediaFiles ?? []).filter(file => file.existsState !== 'Missing')
    if (movieMeta?.isMultiFile === undefined && videoFiles.length > 1) isMultiFile = true
    const primaryFile = videoFiles.find(file => file.primary) ?? videoFiles[0]
    const fallbackName = primaryFile?.fileName || pathBaseName(primaryFile?.path)
    if (!displayName) displayName = movie?.code?.trim() || fallbackName || `影片 ${movieId}`
    if (lastPositionSeconds === undefined) lastPositionSeconds = isMultiFile ? 0 : (movie?.lastPositionSeconds ?? 0)
  }
  setActivePlayback({ movieId, mediaFileId: resolvedMediaFileId, mode: 'web' })
  window.dispatchEvent(new CustomEvent<WebPlaybackLaunchDetail>('lmm:web-playback', {
    detail: {
      movieId,
      mediaFileId: resolvedMediaFileId,
      url,
      displayName,
      lastPositionSeconds: isMultiFile ? 0 : (lastPositionSeconds ?? 0),
      isMultiFile,
      fnosHostPath: extras?.fnosHostPath,
      localFilePath: extras?.localFilePath,
      extension: extras?.extension,
      playbackMode: extras?.playbackMode,
      hlsUrl: extras?.hlsUrl,
      transcodeHlsUrl: extras?.transcodeHlsUrl,
      durationSeconds: extras?.durationSeconds,
      repairReason: extras?.repairReason,
      queue: movieMeta?.queue,
      queueIndex: movieMeta?.queueIndex,
      filters,
      sourceType: movieMeta?.sourceType,
    },
  }))
}

function isPreAuthorizedRemoteUrl(url: string): boolean {
  return /^\/api\/media\/\d+\/stream(?:\/[^/?]+)?\?ticket=/.test(url)
}

export async function resolveWebPlaybackStream(movieId: number, mediaFileId?: number): Promise<{
  url: string
  mediaFileId: number
  fnosHostPath?: string
  playbackMode?: 'direct' | 'hls-mp4-ctts' | 'hls-remux' | 'hls-transcode'
  hlsUrl?: string
  transcodeHlsUrl?: string
  durationSeconds?: number
  repairReason?: string
}> {
  let source: PlaybackSource
  try { source = mediaFileId ? await bridge.playSourceFile(movieId, mediaFileId) : await bridge.playSource(movieId) } catch (error) {
    if (isConnectivityError(error)) throw new Error('Server 不可达，无法获取播放源。')
    throw error
  }
  const resolved = resolvePlaybackSource(source, 'Web')
  if (resolved.type === 'Unavailable') throw new Error(resolved.message)
  if (resolved.type !== 'RemoteStream') throw new Error('服务端没有返回远程播放流。')
  let ticket: Awaited<ReturnType<typeof bridge.streamTicket>> | undefined
  const preAuthorizedUrl = resolved.type === 'RemoteStream' && isPreAuthorizedRemoteUrl(resolved.url) ? resolved.url : ''
  const preAuthorized = preAuthorizedUrl !== ''
  if (!preAuthorized) {
    try { ticket = mediaFileId ? await bridge.streamTicketFile(movieId, mediaFileId) : await bridge.streamTicket(movieId) } catch (error) {
      if (isConnectivityError(error)) throw new Error('Server 不可达，无法取得播放授权。')
      throw error
    }
  }
  const url = resolvePlaybackUrl(preAuthorizedUrl || ticket!.url)
  if (!url) throw new Error('Server 没有返回合法的远程播放地址。')
  if (!(ticket?.durationSeconds && ticket.durationSeconds > 0))
    void bridge.probeMedia(movieId).catch(() => undefined)
  return {
    url,
    mediaFileId: resolved.mediaFileId || mediaFileId || 0,
    fnosHostPath: resolved.fnosHostPath,
    playbackMode: ticket?.playbackMode,
    hlsUrl: ticket?.hlsUrl ? resolvePlaybackUrl(ticket.hlsUrl) || undefined : undefined,
    transcodeHlsUrl: ticket?.transcodeHlsUrl ? resolvePlaybackUrl(ticket.transcodeHlsUrl) || undefined : undefined,
    durationSeconds: ticket?.durationSeconds,
    repairReason: ticket?.repairReason,
  }
}

export async function playMovie(movieId: number, _filters: AdvancedSearchFilters = { query: '', sort: 'newest' }, mediaFileId?: number, movieMeta?: PlayMovieMeta) {
  let source: PlaybackSource
  try { source = mediaFileId ? await bridge.playSourceFile(movieId, mediaFileId) : await bridge.playSource(movieId) } catch (error) {
    if (isConnectivityError(error)) throw new Error('Server 不可达，无法获取播放源。')
    throw error
  }
  const resolved = resolvePlaybackSource(source, playbackMode())
  if (resolved.type === 'Unavailable') throw new Error(resolved.message)
  if (isWebClient()) {
    const resolvedMediaFileId = resolved.mediaFileId || mediaFileId || 0
    const fnosHostPath = resolved.type === 'RemoteStream' ? resolved.fnosHostPath : undefined
    if (!movieMeta?.forceWebPlayer && fnosHostPath && isFnosMobileApp()) {
      const opened = await tryOpenInFnosNativePlayer(fnosHostPath)
      if (opened) {
        setActivePlayback({ movieId, mediaFileId: resolvedMediaFileId, mode: 'external' })
        const playedAt = new Date().toISOString()
        void bridge.recordPlayback(movieId, {
          mediaFileId: resolvedMediaFileId,
          startedAt: playedAt,
          endedAt: playedAt,
          playerName: 'fnos-app-native',
        }).catch(() => undefined)
        return
      }
    }
    let ticket: Awaited<ReturnType<typeof bridge.streamTicket>> | undefined
    const preAuthorizedUrl = resolved.type === 'RemoteStream' && isPreAuthorizedRemoteUrl(resolved.url) ? resolved.url : ''
  const preAuthorized = preAuthorizedUrl !== ''
    if (!preAuthorized) {
      try { ticket = mediaFileId ? await bridge.streamTicketFile(movieId, mediaFileId) : await bridge.streamTicket(movieId) } catch (error) {
        if (isConnectivityError(error)) throw new Error('Server 不可达，无法取得播放授权。')
        throw error
      }
    }
    const url = resolvePlaybackUrl(preAuthorizedUrl || ticket!.url)
    if (!url) throw new Error('Server 没有返回合法的远程播放地址。')
    if (!movieMeta?.forceWebPlayer && !isMobileWebViewport()) {
      const webPlayer = loadWebDesktopPlayerConfig()
      const launched = launchWebDesktopPlayer(webPlayer, url)
      if (launched.launched) {
        setActivePlayback({ movieId, mediaFileId: resolvedMediaFileId, mode: 'external' })
        const playedAt = new Date().toISOString()
        void bridge.recordPlayback(movieId, {
          mediaFileId: resolvedMediaFileId,
          startedAt: playedAt,
          endedAt: playedAt,
          playerName: `web-desktop-${launched.label}`,
        }).catch(() => undefined)
        return
      }
    }
    await dispatchBuiltInPlayback(movieId, resolvedMediaFileId, url, _filters, {
      ...movieMeta,
      isMultiFile: movieMeta?.isMultiFile ?? Boolean(mediaFileId),
      sourceType: movieMeta?.sourceType ?? (preAuthorized ? 'RemoteCloud' : undefined),
    }, {
      fnosHostPath,
      extension: resolved.extension,
      playbackMode: ticket?.playbackMode,
      hlsUrl: ticket?.hlsUrl ? resolvePlaybackUrl(ticket.hlsUrl) || undefined : undefined,
      transcodeHlsUrl: ticket?.transcodeHlsUrl ? resolvePlaybackUrl(ticket.transcodeHlsUrl) || undefined : undefined,
      durationSeconds: ticket?.durationSeconds,
      repairReason: ticket?.repairReason,
    })
    return
  }
  const playback = await bridge.clientPlaybackSettings()
  const resolvedMediaFileId = resolved.mediaFileId || mediaFileId || 0
  const customPlayerPath = playback.useSystemDefault ? '' : playback.playerPath.trim()
  const useCustomExternalPlayer = !movieMeta?.forceWebPlayer && customPlayerPath.length > 0
  if (!useCustomExternalPlayer) {
    let ticket: Awaited<ReturnType<typeof bridge.streamTicket>> | undefined
    const preAuthorizedUrl = resolved.type === 'RemoteStream' && isPreAuthorizedRemoteUrl(resolved.url) ? resolved.url : ''
  const preAuthorized = preAuthorizedUrl !== ''
    if (!preAuthorized) {
      try { ticket = mediaFileId ? await bridge.streamTicketFile(movieId, mediaFileId) : await bridge.streamTicket(movieId) } catch (error) {
        if (isConnectivityError(error)) throw new Error('Server 不可达，无法取得播放授权。')
        throw error
      }
    }
    const url = resolvePlaybackUrl(preAuthorizedUrl || ticket!.url)
    if (!url) throw new Error('Server 没有返回合法的播放流地址。')
    await dispatchBuiltInPlayback(movieId, resolvedMediaFileId, url, _filters, {
      ...movieMeta,
      isMultiFile: movieMeta?.isMultiFile ?? Boolean(mediaFileId),
      sourceType: movieMeta?.sourceType ?? (preAuthorized ? 'RemoteCloud' : undefined),
    }, {
      fnosHostPath: resolved.type === 'RemoteStream' ? resolved.fnosHostPath : undefined,
      localFilePath: resolved.type === 'LocalFile' ? resolved.path : undefined,
      extension: resolved.extension,
      playbackMode: ticket?.playbackMode,
      hlsUrl: ticket?.hlsUrl ? resolvePlaybackUrl(ticket.hlsUrl) || undefined : undefined,
      transcodeHlsUrl: ticket?.transcodeHlsUrl ? resolvePlaybackUrl(ticket.transcodeHlsUrl) || undefined : undefined,
      durationSeconds: ticket?.durationSeconds,
      repairReason: ticket?.repairReason,
    })
    return
  }
  if (resolved.type === 'LocalFile') {
    const extension = resolved.extension || resolved.path.match(/\.[a-z0-9]+$/i)?.[0] || '.mp4'
    await bridge.openMedia(customPlayerPath, resolved.path, extension, false)
    setActivePlayback({ movieId, mediaFileId: resolvedMediaFileId, mode: 'external' })
    const playedAt = new Date().toISOString()
    void bridge.recordPlayback(movieId, {
      mediaFileId: resolved.mediaFileId ?? 0,
      startedAt: playedAt,
      endedAt: playedAt,
      playerName: 'windows-configured-player',
    }).catch(() => undefined)
    return
  }
  let ticket: Awaited<ReturnType<typeof bridge.streamTicket>> | undefined
  const preAuthorizedUrl = resolved.type === 'RemoteStream' && isPreAuthorizedRemoteUrl(resolved.url) ? resolved.url : ''
  const preAuthorized = preAuthorizedUrl !== ''
  if (!preAuthorized) {
    try { ticket = mediaFileId ? await bridge.streamTicketFile(movieId, mediaFileId) : await bridge.streamTicket(movieId) } catch (error) {
      if (isConnectivityError(error)) throw new Error('Server 不可达，无法取得播放授权。')
      throw error
    }
  }
  const url = resolvePlaybackUrl(preAuthorizedUrl || ticket!.url)
  if (!url) throw new Error('Server 没有返回合法的远程播放地址。')
  const extension = resolved.extension || '.mp4'
  await bridge.openMedia(customPlayerPath, url, extension, true)
  setActivePlayback({ movieId, mediaFileId: resolvedMediaFileId, mode: 'external' })
  if (ticket) {
    void recordRemotePlaybackAfterStream(movieId, mediaFileId ?? 0, resolved.mediaFileId ?? 0, ticket).catch(() => {
      console.warn('远程播放器已读取视频，但播放记录写入失败。')
    })
  } else {
    const playedAt = new Date().toISOString()
    void bridge.recordPlayback(movieId, {
      mediaFileId: resolvedMediaFileId,
      startedAt: playedAt,
      endedAt: playedAt,
      playerName: 'windows-configured-player',
    }).catch(() => undefined)
  }
}

/** Play one explicitly selected file while retaining movie-level compatibility. */
export function playMovieFile(movieId: number, mediaFileId: number, filters: AdvancedSearchFilters = { query: '', sort: 'newest' }, movieMeta?: PlayMovieMeta) {
  return playMovie(movieId, filters, mediaFileId, movieMeta)
}
