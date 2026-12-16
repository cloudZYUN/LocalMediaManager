import CameraAltRoundedIcon from '@mui/icons-material/CameraAltRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import FullscreenExitRoundedIcon from '@mui/icons-material/FullscreenExitRounded'
import FullscreenRoundedIcon from '@mui/icons-material/FullscreenRounded'
import GifBoxRoundedIcon from '@mui/icons-material/GifBoxRounded'
import LocalMoviesRoundedIcon from '@mui/icons-material/LocalMoviesRounded'
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import PauseRoundedIcon from '@mui/icons-material/PauseRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import PushPinRoundedIcon from '@mui/icons-material/PushPinRounded'
import SettingsRoundedIcon from '@mui/icons-material/SettingsRounded'
import SkipNextRoundedIcon from '@mui/icons-material/SkipNextRounded'
import SkipPreviousRoundedIcon from '@mui/icons-material/SkipPreviousRounded'
import SubtitlesRoundedIcon from '@mui/icons-material/SubtitlesRounded'
import VolumeOffRoundedIcon from '@mui/icons-material/VolumeOffRounded'
import VolumeUpRoundedIcon from '@mui/icons-material/VolumeUpRounded'
import { Alert, Box, Button, ButtonBase, CircularProgress, Typography } from '@mui/material'
import { useCallback, useEffect, useMemo, useRef, useState, type MouseEvent as ReactMouseEvent, type PointerEvent as ReactPointerEvent } from 'react'
import { clearImageMemoryCacheForMovie } from '@/components/SmartImage'
import { bridge } from '@/services/bridge'
import { clientCapabilities } from '@/services/clientPlatform'
import { resolvePlaybackUrl, type WebPlaybackLaunchDetail } from '@/services/desktopPlayback'
import { downloadM3uPlaylist, isMacOsClient, launchExternalWebPlayer, type ExternalWebPlayerKind } from '@/services/externalPlayerLinks'
import { isFnosIframeHost, isFnosMobileApp, tryOpenInFnosNativePlayer } from '@/services/fnosHostPlayback'
import { attachMediaSource } from '@/services/hlsPlayer'
import { invalidateMovieImages } from '@/services/imageResources'
import type { SeekPreviewInfo, VideoSubtitleTrack } from '@/types/media'
import type { PlaybackSettings } from '@/types/settings'
import { copyTextToClipboard } from '@/utils/clipboard'

const PLAYBACK_RATES = [0.5, 0.75, 1, 1.25, 1.5, 2] as const
const GIF_DURATIONS = [3, 5, 8, 10] as const
const SUBTITLE_ENABLED_KEY = 'lmm.subtitleEnabled.v1'
export const MIN_PLAYER_WIDTH = 360
export const MIN_PLAYER_HEIGHT = 240

export interface PlayerWindowRect {
  x: number
  y: number
  width: number
  height: number
}

const roundEven = (val: number) => Math.max(2, Math.round(val / 2) * 2)
const floorEven = (val: number) => Math.max(2, Math.floor(val / 2) * 2)

export function clampFreeRect(
  rect: PlayerWindowRect,
  viewportWidth = typeof window !== 'undefined' ? window.innerWidth : 1280,
  viewportHeight = typeof window !== 'undefined' ? window.innerHeight : 720,
): PlayerWindowRect {
  const availW = Math.max(240, floorEven(viewportWidth - 16))
  const availH = Math.max(200, floorEven(viewportHeight - 16))
  const minW = Math.min(MIN_PLAYER_WIDTH, availW)
  const minH = Math.min(MIN_PLAYER_HEIGHT, availH)
  const width = roundEven(Math.min(Math.max(Number.isFinite(rect.width) ? rect.width : 960, minW), availW))
  const height = roundEven(Math.min(Math.max(Number.isFinite(rect.height) ? rect.height : 540, minH), availH))
  const x = Math.min(Math.max(8, Math.round(Number.isFinite(rect.x) ? rect.x : 40)), Math.max(8, viewportWidth - width - 8))
  const y = Math.min(Math.max(8, Math.round(Number.isFinite(rect.y) ? rect.y : 40)), Math.max(8, viewportHeight - height - 8))
  return { x, y, width, height }
}

function readSubtitlePreference(): boolean {
  if (typeof window === 'undefined') return true
  try {
    return window.localStorage.getItem(SUBTITLE_ENABLED_KEY) !== 'false'
  } catch {
    return true
  }
}

function writeSubtitlePreference(enabled: boolean) {
  if (typeof window === 'undefined') return
  try {
    window.localStorage.setItem(SUBTITLE_ENABLED_KEY, enabled ? 'true' : 'false')
  } catch {
    // ignore storage quota errors
  }
}

export interface FloatingCinemaPlayerProps {
  playback: WebPlaybackLaunchDetail
  playbackSettings: PlaybackSettings
  initialRect: PlayerWindowRect
  resumePosition: number
  pinned: boolean
  playerError: string
  onPlayerError: (message: string) => void
  onTogglePin: () => boolean
  onOpenSettings: () => void
  onClose: () => void
  onPersistRect: (rect: PlayerWindowRect) => void
  onSavePreference: (next: PlaybackSettings) => void
  onPlayQueueOffset: (offset: number) => void
  onPlaybackStarted: () => void
  onSavePosition: (currentTimeSeconds: number) => void
  onEnded: () => void
}

function formatMediaTime(seconds: number) {
  if (!Number.isFinite(seconds) || seconds < 0) return '00:00'
  const total = Math.floor(seconds)
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = total % 60
  const pad = (v: number) => String(v).padStart(2, '0')
  return h > 0 ? `${pad(h)}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`
}

function appendQueryParam(baseUrl: string, key: string, value: string): string {
  try {
    const parsed = new URL(baseUrl, window.location.href)
    parsed.searchParams.set(key, value)
    return parsed.toString()
  } catch {
    const sep = baseUrl.includes('?') ? '&' : '?'
    return `${baseUrl}${sep}${encodeURIComponent(key)}=${encodeURIComponent(value)}`
  }
}

function buildStreamSrc(baseUrl: string, compat: boolean, startSeconds: number): string {
  if (!compat) return baseUrl
  const floored = startSeconds > 0.5 ? Math.floor(startSeconds) : 0
  try {
    const parsed = new URL(baseUrl, window.location.href)
    parsed.searchParams.set('compat', '1')
    if (floored > 0) parsed.searchParams.set('start', String(floored))
    else parsed.searchParams.delete('start')
    return parsed.toString()
  } catch {
    const sep = baseUrl.includes('?') ? '&' : '?'
    return floored > 0 ? `${baseUrl}${sep}compat=1&start=${floored}` : `${baseUrl}${sep}compat=1`
  }
}

export function FloatingCinemaPlayer({
  playback,
  playbackSettings,
  initialRect,
  resumePosition,
  pinned,
  playerError,
  onPlayerError,
  onTogglePin,
  onOpenSettings,
  onClose,
  onPersistRect,
  onSavePreference,
  onPlayQueueOffset,
  onPlaybackStarted,
  onSavePosition,
  onEnded,
}: FloatingCinemaPlayerProps) {
  const containerRef = useRef<HTMLDivElement | null>(null)
  const videoRef = useRef<HTMLVideoElement | null>(null)
  const progressRef = useRef<HTMLDivElement | null>(null)
  const bufferedBarRef = useRef<HTMLDivElement | null>(null)
  const playedBarRef = useRef<HTMLDivElement | null>(null)
  const timeTextRef = useRef<HTMLSpanElement | null>(null)
  const playbackSettingsRef = useRef(playbackSettings)
  playbackSettingsRef.current = playbackSettings
  const initialRectRef = useRef(initialRect)
  initialRectRef.current = initialRect

  const [rect, setRect] = useState<PlayerWindowRect>(() => clampFreeRect(initialRect))
  const rectRef = useRef(rect)
  rectRef.current = rect

  const [paused, setPaused] = useState(false)
  const pausedRef = useRef(paused)
  pausedRef.current = paused
  const [duration, setDuration] = useState(0)
  const currentTimeRef = useRef(0)
  const durationRef = useRef(0)
  const knownDurationRef = useRef(0)
  const bufferedPercentRef = useRef(0)
  const pendingRestoreTimeRef = useRef<number | null>(null)
  const scrubbingPreviewTimeRef = useRef<number | null>(null)
  const initialStartAssignedRef = useRef(false)
  const autoFallbackUsedRef = useRef(false)
  const audioPrefsAppliedRef = useRef(false)

  type PlayerStreamMode = 'direct' | 'auto-hls' | 'auto-fallback-hls' | 'manual-deinterlace-hls' | 'legacy-compat'
  const hasAutoHls = Boolean(playback.hlsUrl && playback.playbackMode && playback.playbackMode !== 'direct')
  const [trackedUrl, setTrackedUrl] = useState(playback.url)
  const [streamMode, setStreamMode] = useState<PlayerStreamMode>(() => (hasAutoHls ? 'auto-hls' : 'direct'))
  const [compatLoading, setCompatLoading] = useState(false)
  const [compatSeek, setCompatSeek] = useState<{ start: number; nonce: number }>({ start: 0, nonce: 0 })
  if (trackedUrl !== playback.url) {
    setTrackedUrl(playback.url)
    setStreamMode(hasAutoHls ? 'auto-hls' : 'direct')
    setCompatSeek({ start: 0, nonce: 0 })
  }
  const [externalMenuOpen, setExternalMenuOpen] = useState(false)

  const [seekPreview, setSeekPreview] = useState<SeekPreviewInfo | null>(null)
  const [spriteReadyUrl, setSpriteReadyUrl] = useState('')
  const [seekDurationHint, setSeekDurationHint] = useState<number>()

  const [subtitleTracks, setSubtitleTracks] = useState<VideoSubtitleTrack[]>([])
  const [activeSubtitleIndex, setActiveSubtitleIndex] = useState(-1)
  const [subtitleMenuOpen, setSubtitleMenuOpen] = useState(false)
  const [uploadingSubtitle, setUploadingSubtitle] = useState(false)
  const subtitleInputRef = useRef<HTMLInputElement | null>(null)

  const [volume, setVolume] = useState(() => Math.round((playbackSettings.rememberVolume ? playbackSettings.volume : 1) * 100))
  const [muted, setMuted] = useState(() => playbackSettings.defaultMuted)
  const [playbackRate, setPlaybackRate] = useState(() => playbackSettings.playbackRate || 1)
  const [speedMenuOpen, setSpeedMenuOpen] = useState(false)
  const [isFullscreen, setIsFullscreen] = useState(false)
  const [controlsIdle, setControlsIdle] = useState(false)
  const [scrubbing, setScrubbing] = useState(false)
  const [hoverSeek, setHoverSeek] = useState<{ leftPercent: number; timeSeconds: number; timeLabel: string } | null>(null)
  const [hud, setHud] = useState<{ text: string; percent?: number; visible: boolean }>({ text: '', visible: false })
  const [flashTick, setFlashTick] = useState(0)
  const [capturingShot, setCapturingShot] = useState(false)
  const [capturingGif, setCapturingGif] = useState(false)
  const [gifDuration, setGifDuration] = useState<3 | 5 | 8 | 10>(5)
  const [gifMenuOpen, setGifMenuOpen] = useState(false)
  const [shotToast, setShotToast] = useState<{ previewUrl: string; visible: boolean }>({ previewUrl: '', visible: false })

  const idleTimerRef = useRef<number | undefined>(undefined)
  const hudTimerRef = useRef<number | undefined>(undefined)
  const toastTimerRef = useRef<number | undefined>(undefined)
  const volumeSaveTimerRef = useRef<number | undefined>(undefined)
  const clickTimerRef = useRef<number | undefined>(undefined)
  const loadingDelayTimerRef = useRef<number | undefined>(undefined)
  const lastPositionSaveRef = useRef(0)

  const compactBar = !isFullscreen && rect.width < 460
  const ultraCompactBar = !isFullscreen && rect.width < 340
  const hideExternalText = !isFullscreen && rect.width < 360
  const ultraCompactBarRef = useRef(ultraCompactBar)
  ultraCompactBarRef.current = ultraCompactBar

  const queueLength = playback.queue?.length ?? 0
  const queueIndex = playback.queueIndex ?? 0
  const hasPrevInQueue = queueLength > 1 && queueIndex > 0
  const hasNextInQueue = queueLength > 1 && queueIndex + 1 < queueLength

  const isLegacyCompat = streamMode === 'legacy-compat'
  const isHlsMode = streamMode === 'auto-hls' || streamMode === 'auto-fallback-hls' || streamMode === 'manual-deinterlace-hls'
  const isCompatOrTranscode = streamMode === 'auto-fallback-hls'
    || streamMode === 'manual-deinterlace-hls'
    || streamMode === 'legacy-compat'
    || (streamMode === 'auto-hls' && playback.playbackMode === 'hls-transcode')
  const isAutoLossless = streamMode === 'auto-hls'
    && (playback.playbackMode === 'hls-mp4-ctts' || playback.playbackMode === 'hls-remux')

  const activeVideoSrc = useMemo(() => {
    if (streamMode === 'auto-hls' && playback.hlsUrl) return playback.hlsUrl
    if (streamMode === 'auto-fallback-hls' && playback.transcodeHlsUrl) return playback.transcodeHlsUrl
    if (streamMode === 'manual-deinterlace-hls' && playback.transcodeHlsUrl) {
      return appendQueryParam(playback.transcodeHlsUrl, 'deinterlace', '1')
    }
    if (streamMode === 'legacy-compat') return buildStreamSrc(playback.url, true, compatSeek.start)
    return playback.url
  }, [compatSeek.start, playback.hlsUrl, playback.transcodeHlsUrl, playback.url, streamMode])

  const clearLoadingDebounce = useCallback(() => {
    if (loadingDelayTimerRef.current !== undefined) {
      window.clearTimeout(loadingDelayTimerRef.current)
      loadingDelayTimerRef.current = undefined
    }
    setCompatLoading(false)
  }, [])

  const scheduleLoadingIndicator = useCallback((delayMs = 350) => {
    if (loadingDelayTimerRef.current !== undefined) {
      window.clearTimeout(loadingDelayTimerRef.current)
    }
    loadingDelayTimerRef.current = window.setTimeout(() => {
      loadingDelayTimerRef.current = undefined
      setCompatLoading(true)
    }, delayMs)
  }, [])

  const persistWindowRect = useCallback((nextRect: PlayerWindowRect) => {
    onPersistRect(nextRect)
  }, [onPersistRect])

  const syncTimelineDom = useCallback((nextTime = currentTimeRef.current, nextDuration = durationRef.current, nextBuffered = bufferedPercentRef.current) => {
    currentTimeRef.current = nextTime
    durationRef.current = nextDuration
    bufferedPercentRef.current = nextBuffered
    const safeDur = Number.isFinite(nextDuration) && nextDuration > 0 ? nextDuration : 0
    const safeTime = Number.isFinite(nextTime) && nextTime > 0 ? nextTime : 0
    const playedPct = safeDur > 0 ? Math.min(100, Math.max(0, (safeTime / safeDur) * 100)) : 0
    if (playedBarRef.current) playedBarRef.current.style.width = `${playedPct}%`
    if (bufferedBarRef.current) bufferedBarRef.current.style.width = `${Math.min(100, Math.max(0, nextBuffered))}%`
    if (timeTextRef.current) {
      timeTextRef.current.textContent = ultraCompactBarRef.current
        ? formatMediaTime(safeTime)
        : `${formatMediaTime(safeTime)} / ${formatMediaTime(safeDur)}`
    }
  }, [])

  const applyVideoTextTrackModes = useCallback(() => {
    const video = videoRef.current
    if (!video?.textTracks) return
    for (let i = 0; i < video.textTracks.length; i++) {
      try {
        video.textTracks[i].mode = i === activeSubtitleIndex ? 'showing' : 'hidden'
      } catch {
        // Ignore read-only text track list in non-browser stubs.
      }
    }
  }, [activeSubtitleIndex])

  useEffect(() => {
    setRect(prev => {
      const clamped = clampFreeRect(initialRect)
      return (Math.abs(prev.width - clamped.width) <= 1
        && Math.abs(prev.height - clamped.height) <= 1
        && Math.abs(prev.x - clamped.x) <= 1
        && Math.abs(prev.y - clamped.y) <= 1)
        ? prev
        : clamped
    })
  }, [initialRect.x, initialRect.y, initialRect.width, initialRect.height])

  useEffect(() => {
    clearLoadingDebounce()
    setExternalMenuOpen(false)
    setSubtitleMenuOpen(false)
    setSeekPreview(null)
    setSpriteReadyUrl('')
    setSeekDurationHint(undefined)
    setSubtitleTracks([])
    setActiveSubtitleIndex(-1)
    pendingRestoreTimeRef.current = null
    initialStartAssignedRef.current = false
    autoFallbackUsedRef.current = false
    audioPrefsAppliedRef.current = false
    const presetDuration = typeof playback.durationSeconds === 'number' && Number.isFinite(playback.durationSeconds) && playback.durationSeconds > 0
      ? playback.durationSeconds
      : 0
    knownDurationRef.current = presetDuration
    setDuration(presetDuration)
    setPaused(false)
    setSpeedMenuOpen(false)
    lastPositionSaveRef.current = 0
    syncTimelineDom(0, presetDuration, 0)
    if (playbackSettingsRef.current.defaultMode === 'fullscreen') {
      const timer = window.setTimeout(() => {
        void containerRef.current?.requestFullscreen?.().catch(() => undefined)
      }, 0)
      return () => window.clearTimeout(timer)
    }
  }, [clearLoadingDebounce, playback.durationSeconds, playback.url, syncTimelineDom])

  const isDiscImage = playback.extension?.trim().toLowerCase().replace(/^\./, '') === 'iso'
  const isoHasServerHls = Boolean(
    isDiscImage
    && ((streamMode === 'auto-hls' && playback.hlsUrl)
      || ((streamMode === 'auto-fallback-hls' || streamMode === 'manual-deinterlace-hls') && playback.transcodeHlsUrl)
      || (playback.hlsUrl && playback.playbackMode && playback.playbackMode !== 'direct')),
  )

  useEffect(() => {
    const video = videoRef.current
    if (!video || !activeVideoSrc) return
    if (isDiscImage && !isoHasServerHls) {
      clearLoadingDebounce()
      setPaused(true)
      onPlayerError(playback.repairReason || '当前 ISO 光盘镜像无法自动拆流（可能为加密盘或网盘只读镜像）；请点击「改用本地播放器打开 / 外部打开」使用 PotPlayer、VLC 等外部播放器播放。')
      return
    }
    const hlsActive = isHlsMode && Boolean(
      (streamMode === 'auto-hls' && playback.hlsUrl)
      || ((streamMode === 'auto-fallback-hls' || streamMode === 'manual-deinterlace-hls') && playback.transcodeHlsUrl),
    )
    let startPos: number | undefined
    if (hlsActive) {
      if (pendingRestoreTimeRef.current !== null) {
        startPos = pendingRestoreTimeRef.current
        pendingRestoreTimeRef.current = null
      } else if (!initialStartAssignedRef.current) {
        initialStartAssignedRef.current = true
        if (!playback.isMultiFile && playbackSettingsRef.current.rememberProgress && resumePosition > 0) {
          startPos = resumePosition
        }
      }
    }

    const detach = attachMediaSource(video, {
      src: activeVideoSrc,
      isHls: hlsActive,
      startPosition: startPos,
      onReady: () => {
        clearLoadingDebounce()
        if (!audioPrefsAppliedRef.current) {
          audioPrefsAppliedRef.current = true
          video.playbackRate = playbackSettingsRef.current.playbackRate || 1
          video.volume = playbackSettingsRef.current.rememberVolume ? playbackSettingsRef.current.volume : 1
          video.muted = playbackSettingsRef.current.defaultMuted
        }
        if (!pausedRef.current) {
          void video.play().catch(() => { setPaused(true) })
        }
      },
      onFatalError: (message) => {
        clearLoadingDebounce()
        // No hidden FFmpeg remux/transcode fallback: a codec/container the
        // native WebView cannot decode ends the loading state immediately and
        // offers the external-player action instead of retrying forever.
        onPlayerError(message)
      },
    })
    return () => {
      detach()
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [activeVideoSrc, compatSeek.nonce, isHlsMode, playback.hlsUrl, playback.transcodeHlsUrl, streamMode])

  useEffect(() => {
    if (paused) return
    let rafId = 0
    const tick = () => {
      const video = videoRef.current
      if (video && !video.paused && !video.ended && scrubbingPreviewTimeRef.current === null) {
        const effectiveTime = (isLegacyCompat ? compatSeek.start : 0) + (Number.isFinite(video.currentTime) ? video.currentTime : 0)
        const rawDur = Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 0
        const effectiveDur = isLegacyCompat
          ? (knownDurationRef.current > 0 ? knownDurationRef.current : (rawDur > 0 ? compatSeek.start + rawDur : durationRef.current))
          : (rawDur > 0 ? rawDur : knownDurationRef.current)
        let nextBuf = bufferedPercentRef.current
        if (effectiveDur > 0 && video.buffered.length > 0) {
          const end = (isLegacyCompat ? compatSeek.start : 0) + video.buffered.end(video.buffered.length - 1)
          nextBuf = Math.min(100, Math.max(0, (end / effectiveDur) * 100))
        }
        syncTimelineDom(effectiveTime, effectiveDur, nextBuf)
      }
      rafId = window.requestAnimationFrame(tick)
    }
    rafId = window.requestAnimationFrame(tick)
    return () => {
      if (rafId) window.cancelAnimationFrame(rafId)
    }
  }, [compatSeek.start, isLegacyCompat, paused, syncTimelineDom])

  useEffect(() => {
    let active = true
    const controller = new AbortController()
    let pollTimer: number | undefined
    let attempts = 0
    const poll = () => {
      attempts += 1
      void bridge.videoSeekPreview(playback.movieId, playback.mediaFileId, seekDurationHint, controller.signal)
        .then(info => {
          if (!active) return
          setSeekPreview(info)
          if (info.status === 'ready' && info.imageUrl) {
            const fullUrl = resolvePlaybackUrl(info.imageUrl)
            if (fullUrl) {
              const probe = new Image()
              probe.onload = () => { if (active) setSpriteReadyUrl(fullUrl) }
              probe.src = fullUrl
            }
            return
          }
          if (info.status === 'generating' && attempts < 36) {
            pollTimer = window.setTimeout(poll, 1500)
          }
        })
        .catch(() => undefined)
    }
    poll()
    return () => {
      active = false
      controller.abort()
      if (pollTimer !== undefined) window.clearTimeout(pollTimer)
    }
  }, [playback.mediaFileId, playback.movieId, seekDurationHint])

  useEffect(() => {
    let active = true
    const controller = new AbortController()
    const loadSubtitles = (preferFileName?: string) => {
      const cloudRequest = playback.sourceType === 'RemoteCloud'
        ? bridge.cloudSubtitles(playback.movieId, playback.mediaFileId, controller.signal).then(result => result?.items ?? []).catch(() => [])
        : Promise.resolve([])
      void Promise.all([bridge.videoSubtitles(playback.movieId, playback.mediaFileId, controller.signal).then(result => result?.items ?? []).catch(() => []), cloudRequest])
        .then(([local, cloud]) => {
          if (!active) return
          const list = [...local, ...cloud]
          setSubtitleTracks(list)
          if (preferFileName) {
            const matchedIdx = list.findIndex(item => item.fileName === preferFileName)
            if (matchedIdx >= 0) {
              setActiveSubtitleIndex(matchedIdx)
              return
            }
          }
          setActiveSubtitleIndex(list.length > 0 && readSubtitlePreference() ? 0 : -1)
        })
        .catch(() => {
          if (!active) return
          setSubtitleTracks([])
          setActiveSubtitleIndex(-1)
        })
    }
    loadSubtitles()
    const onSubtitlesUpdated = (event: Event) => {
      const detail = (event as CustomEvent<{ movieId?: number; fileName?: string }>).detail
      if (detail?.movieId === playback.movieId) {
        loadSubtitles(detail.fileName)
      }
    }
    window.addEventListener('lmm:movie-subtitles-updated', onSubtitlesUpdated)
    return () => {
      active = false
      controller.abort()
      window.removeEventListener('lmm:movie-subtitles-updated', onSubtitlesUpdated)
    }
  }, [playback.mediaFileId, playback.movieId, playback.sourceType])

  const handleSubtitleFileUpload = async (file: File) => {
    if (uploadingSubtitle) return
    setUploadingSubtitle(true)
    try {
      const result = await bridge.uploadVideoSubtitle(playback.movieId, file, playback.mediaFileId)
      const list = result?.items ?? []
      setSubtitleTracks(list)
      const lowerName = file.name.toLowerCase()
      const targetIdx = list.findIndex(item => item.fileName.toLowerCase() === lowerName)
      const nextIdx = targetIdx >= 0 ? targetIdx : (list.length > 0 ? 0 : -1)
      setActiveSubtitleIndex(nextIdx)
      writeSubtitlePreference(true)
      setSubtitleMenuOpen(false)
      showHud(`已导入字幕：${file.name}`)
      window.dispatchEvent(new CustomEvent('lmm:movie-subtitles-updated', { detail: { movieId: playback.movieId, fileName: list[nextIdx]?.fileName ?? file.name } }))
    } catch (reason) {
      showHud(`导入字幕失败：${reason instanceof Error ? reason.message : String(reason)}`)
    } finally {
      setUploadingSubtitle(false)
    }
  }

  useEffect(() => {
    applyVideoTextTrackModes()
  }, [applyVideoTextTrackModes, subtitleTracks, streamMode, compatSeek.start, compatSeek.nonce])

  useEffect(() => {
    const onWindowResize = () => {
      if (document.fullscreenElement) return
      setRect(prev => clampFreeRect(prev))
    }
    window.addEventListener('resize', onWindowResize)
    return () => window.removeEventListener('resize', onWindowResize)
  }, [])

  useEffect(() => {
    const onFsChange = () => {
      setIsFullscreen(document.fullscreenElement === containerRef.current)
    }
    document.addEventListener('fullscreenchange', onFsChange)
    return () => document.removeEventListener('fullscreenchange', onFsChange)
  }, [])

  useEffect(() => () => {
    if (idleTimerRef.current !== undefined) window.clearTimeout(idleTimerRef.current)
    if (hudTimerRef.current !== undefined) window.clearTimeout(hudTimerRef.current)
    if (toastTimerRef.current !== undefined) window.clearTimeout(toastTimerRef.current)
    if (volumeSaveTimerRef.current !== undefined) window.clearTimeout(volumeSaveTimerRef.current)
    if (clickTimerRef.current !== undefined) window.clearTimeout(clickTimerRef.current)
    if (loadingDelayTimerRef.current !== undefined) window.clearTimeout(loadingDelayTimerRef.current)
  }, [])

  const showHud = useCallback((text: string, percent?: number, durationMs = 1300) => {
    setHud({ text, percent, visible: true })
    if (hudTimerRef.current !== undefined) window.clearTimeout(hudTimerRef.current)
    hudTimerRef.current = window.setTimeout(() => {
      setHud(prev => ({ ...prev, visible: false }))
    }, durationMs)
  }, [])

  const controlsEngagedRef = useRef(false)
  const bumpIdle = useCallback(() => {
    setControlsIdle(false)
    if (idleTimerRef.current !== undefined) window.clearTimeout(idleTimerRef.current)
    const videoPaused = videoRef.current?.paused ?? false
    if (!paused && !videoPaused && !scrubbing && !speedMenuOpen && !subtitleMenuOpen && !externalMenuOpen && !playerError && !controlsEngagedRef.current) {
      idleTimerRef.current = window.setTimeout(() => setControlsIdle(true), 2300)
    }
  }, [paused, scrubbing, speedMenuOpen, subtitleMenuOpen, externalMenuOpen, playerError])

  useEffect(() => {
    bumpIdle()
  }, [bumpIdle])

  useEffect(() => {
    if (!speedMenuOpen && !subtitleMenuOpen && !externalMenuOpen) return
    const closeMenus = () => {
      setSpeedMenuOpen(false)
      setGifMenuOpen(false)
      setSubtitleMenuOpen(false)
      setExternalMenuOpen(false)
    }
    window.addEventListener('click', closeMenus)
    return () => window.removeEventListener('click', closeMenus)
  }, [speedMenuOpen, subtitleMenuOpen, externalMenuOpen])

  useEffect(() => {
    const rate = playbackSettings.playbackRate || 1
    setPlaybackRate(rate)
    if (videoRef.current) videoRef.current.playbackRate = rate
  }, [playbackSettings.playbackRate])

  const persistVolumeSetting = useCallback((nextVolumeFraction: number) => {
    const current = playbackSettingsRef.current
    if (!current.rememberVolume) return
    if (volumeSaveTimerRef.current !== undefined) window.clearTimeout(volumeSaveTimerRef.current)
    volumeSaveTimerRef.current = window.setTimeout(() => {
      const latest = playbackSettingsRef.current
      const clamped = Math.max(0, Math.min(1, Number(nextVolumeFraction.toFixed(2))))
      if (Math.abs(latest.volume - clamped) > 0.005) {
        onSavePreference({ ...latest, volume: clamped })
      }
    }, 350)
  }, [onSavePreference])

  const setVolumePercent = useCallback((nextPercent: number, displayHud = true) => {
    const clamped = Math.max(0, Math.min(100, Math.round(nextPercent)))
    const video = videoRef.current
    if (video) {
      video.muted = false
      video.volume = clamped / 100
    }
    setMuted(false)
    setVolume(clamped)
    persistVolumeSetting(clamped / 100)
    if (displayHud) {
      showHud(clamped === 0 ? '已静音' : `音量 ${clamped}%`, clamped)
    }
    bumpIdle()
  }, [bumpIdle, persistVolumeSetting, showHud])

  const toggleMute = useCallback(() => {
    const video = videoRef.current
    const nextMuted = video ? !video.muted : !muted
    if (video) video.muted = nextMuted
    setMuted(nextMuted)
    const activePercent = video ? Math.round(video.volume * 100) : volume
    showHud(nextMuted ? '已静音' : `音量 ${activePercent}%`, nextMuted ? 0 : activePercent)
    bumpIdle()
  }, [bumpIdle, muted, showHud, volume])

  const togglePlay = useCallback(() => {
    const video = videoRef.current
    if (!video) return
    if (video.paused) {
      void video.play().catch(() => undefined)
      setPaused(false)
      showHud('继续播放')
    } else {
      video.pause()
      setPaused(true)
      showHud('已暂停')
    }
    bumpIdle()
  }, [bumpIdle, showHud])

  const seekBySeconds = useCallback((deltaSeconds: number) => {
    const video = videoRef.current
    if (!video) return
    const baseCurrent = isLegacyCompat
      ? compatSeek.start + (Number.isFinite(video.currentTime) ? video.currentTime : 0)
      : (Number.isFinite(video.currentTime) ? video.currentTime : currentTimeRef.current)
    const knownDur = knownDurationRef.current > 0 ? knownDurationRef.current : durationRef.current
    const effectiveDur = isLegacyCompat
      ? (knownDur > 0 ? knownDur : Infinity)
      : (Number.isFinite(video.duration) && video.duration > 0 ? video.duration : (knownDur > 0 ? knownDur : Infinity))
    const nextTime = Math.max(0, Math.min(effectiveDur, baseCurrent + deltaSeconds))
    if (isLegacyCompat) {
      const offsetInStream = nextTime - compatSeek.start
      let bufferedHit = false
      if (offsetInStream >= 0) {
        for (let i = 0; i < video.buffered.length; i += 1) {
          if (offsetInStream >= video.buffered.start(i) && offsetInStream <= video.buffered.end(i)) {
            bufferedHit = true
            break
          }
        }
      }
      if (bufferedHit) {
        video.currentTime = offsetInStream
        syncTimelineDom(nextTime, durationRef.current, bufferedPercentRef.current)
      } else {
        const maxStart = Number.isFinite(effectiveDur) && effectiveDur > 3 ? Math.floor(effectiveDur - 2) : Infinity
        const targetSec = Math.max(0, Math.min(Math.floor(nextTime), maxStart))
        scheduleLoadingIndicator(250)
        setCompatSeek(prev => ({ start: targetSec, nonce: prev.nonce + 1 }))
        syncTimelineDom(targetSec, durationRef.current, 0)
      }
    } else {
      video.currentTime = nextTime
      syncTimelineDom(nextTime, durationRef.current, bufferedPercentRef.current)
    }
    const sign = deltaSeconds >= 0 ? `+${Math.round(deltaSeconds)}` : `${Math.round(deltaSeconds)}`
    showHud(`${deltaSeconds >= 0 ? '快进' : '快退'} ${sign}s · ${formatMediaTime(nextTime)}`)
    bumpIdle()
  }, [bumpIdle, compatSeek.start, isLegacyCompat, scheduleLoadingIndicator, showHud, syncTimelineDom])

  const toggleFullscreen = useCallback(() => {
    const host = containerRef.current
    if (!host) return
    if (document.fullscreenElement) {
      void document.exitFullscreen().catch(() => undefined)
    } else if (host.requestFullscreen) {
      void host.requestFullscreen().catch(() => undefined)
    }
    bumpIdle()
  }, [bumpIdle])

  const selectPlaybackRate = useCallback((nextRate: number) => {
    setSpeedMenuOpen(false)
    setPlaybackRate(nextRate)
    if (videoRef.current) videoRef.current.playbackRate = nextRate
    onSavePreference({ ...playbackSettingsRef.current, playbackRate: nextRate })
    showHud(`播放倍速 ${nextRate}x`)
    bumpIdle()
  }, [bumpIdle, onSavePreference, showHud])

  const captureScreenshot = useCallback(async () => {
    const video = videoRef.current
    if (!video || capturingShot) return
    if (video.readyState < 2 || video.videoWidth <= 0 || video.videoHeight <= 0) {
      showHud('视频画面尚未就绪，请稍候再截图')
      return
    }
    setCapturingShot(true)
    setFlashTick(t => t + 1)
    try {
      const canvas = document.createElement('canvas')
      canvas.width = video.videoWidth
      canvas.height = video.videoHeight
      const ctx = canvas.getContext('2d')
      if (!ctx) throw new Error('无法初始化画布上下文。')
      ctx.drawImage(video, 0, 0, canvas.width, canvas.height)
      const previewUrl = canvas.toDataURL('image/jpeg', 0.85)
      const blob = await new Promise<Blob>((resolve, reject) => {
        canvas.toBlob(result => (result ? resolve(result) : reject(new Error('截图编码失败。'))), 'image/jpeg', 0.92)
      })
      const stamp = Math.max(0, Math.floor((isLegacyCompat ? compatSeek.start : 0) + (video.currentTime || 0)))
      const fileName = `player-shot-${playback.movieId}-${stamp}s.jpg`
      await bridge.uploadMovieImage(playback.movieId, 'Screenshot', blob, fileName, true)
      invalidateMovieImages(playback.movieId)
      clearImageMemoryCacheForMovie(playback.movieId)
      window.dispatchEvent(new CustomEvent('lmm:cover-display-updated', { detail: playback.movieId }))
      window.dispatchEvent(new CustomEvent('lmm:movie-images-updated', { detail: { movieId: playback.movieId, type: 'Screenshot' } }))
      setShotToast({ previewUrl, visible: true })
      if (toastTimerRef.current !== undefined) window.clearTimeout(toastTimerRef.current)
      toastTimerRef.current = window.setTimeout(() => {
        setShotToast(prev => ({ ...prev, visible: false }))
      }, 2600)
      bumpIdle()
    } catch (reason) {
      const msg = reason instanceof Error ? reason.message : String(reason)
      showHud(/taint|security|cross-origin/i.test(msg) ? '跨域安全限制阻止截取当前画面' : `截图失败：${msg}`)
    } finally {
      setCapturingShot(false)
    }
  }, [bumpIdle, capturingShot, compatSeek.start, isLegacyCompat, playback.movieId, showHud])

  const captureGif = useCallback(async (requestedDuration = gifDuration) => {
    const video = videoRef.current
    if (!video || capturingGif) return
    const startSeconds = Math.max(0, (isLegacyCompat ? compatSeek.start : 0) + (video.currentTime || 0))
    setGifMenuOpen(false)
    setCapturingGif(true)
    showHud(`正在从当前位置制作 ${requestedDuration}s GIF…`)
    try {
      await bridge.captureMovieGif(playback.movieId, startSeconds, requestedDuration)
      invalidateMovieImages(playback.movieId)
      clearImageMemoryCacheForMovie(playback.movieId)
      window.dispatchEvent(new CustomEvent('lmm:movie-images-updated', { detail: { movieId: playback.movieId, type: 'GIF' } }))
      showHud(`已制作 ${requestedDuration}s GIF 并加入详情页`)
      bumpIdle()
    } catch (reason) {
      const msg = reason instanceof Error ? reason.message : String(reason)
      showHud(`制作 GIF 失败：${msg}`)
    } finally {
      setCapturingGif(false)
    }
  }, [bumpIdle, capturingGif, compatSeek.start, gifDuration, isLegacyCompat, playback.movieId, showHud])

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return
      if (document.querySelector('.MuiDialog-root')) return
      const target = event.target
      if (target instanceof HTMLElement && (target.isContentEditable || /^(input|textarea|select)$/.test(target.tagName.toLowerCase()))) {
        if (!(target instanceof HTMLInputElement && target.type === 'range')) return
      }
      const settings = playbackSettingsRef.current
      let handled = true
      switch (event.key) {
        case 'Escape':
          if (document.fullscreenElement) {
            void document.exitFullscreen().catch(() => undefined)
          } else {
            onClose()
          }
          break
        case ' ':
          togglePlay()
          break
        case 'ArrowLeft':
          seekBySeconds(-(settings.seekBackwardSeconds || 5))
          break
        case 'ArrowRight':
          seekBySeconds(settings.seekForwardSeconds || 30)
          break
        case 'ArrowUp':
          setVolumePercent((videoRef.current ? Math.round(videoRef.current.volume * 100) : volume) + 5, true)
          break
        case 'ArrowDown':
          setVolumePercent((videoRef.current ? Math.round(videoRef.current.volume * 100) : volume) - 5, true)
          break
        case 'm':
        case 'M':
          toggleMute()
          break
        case 'f':
        case 'F':
          toggleFullscreen()
          break
        case 's':
        case 'S':
          void captureScreenshot()
          break
        default:
          handled = false
      }
      if (handled) {
        event.preventDefault()
        event.stopImmediatePropagation()
      }
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [captureScreenshot, onClose, seekBySeconds, setVolumePercent, toggleFullscreen, toggleMute, togglePlay, volume])

  const handleStageClick = (event: ReactMouseEvent<HTMLDivElement>) => {
    const el = event.target as HTMLElement
    if (el.closest('[data-player-ui="true"]')) return
    if (clickTimerRef.current !== undefined) window.clearTimeout(clickTimerRef.current)
    clickTimerRef.current = window.setTimeout(() => {
      clickTimerRef.current = undefined
      togglePlay()
    }, 170)
  }

  const handleStageDoubleClick = (event: ReactMouseEvent<HTMLDivElement>) => {
    const el = event.target as HTMLElement
    if (el.closest('[data-player-ui="true"]')) return
    if (clickTimerRef.current !== undefined) {
      window.clearTimeout(clickTimerRef.current)
      clickTimerRef.current = undefined
    }
    toggleFullscreen()
  }

  const handleTopDragPointerDown = (event: ReactPointerEvent<HTMLDivElement>) => {
    if (isFullscreen || (event.target as HTMLElement).closest('button')) return
    event.preventDefault()
    const startX = event.clientX
    const startY = event.clientY
    const origin = rectRef.current
    const dragHost = event.currentTarget
    dragHost.setPointerCapture(event.pointerId)
    const onMove = (ev: PointerEvent) => {
      const next = clampFreeRect({
        ...origin,
        x: origin.x + ev.clientX - startX,
        y: origin.y + ev.clientY - startY,
      })
      setRect(next)
    }
    const onUp = () => {
      dragHost.removeEventListener('pointermove', onMove)
      dragHost.removeEventListener('pointerup', onUp)
      dragHost.removeEventListener('pointercancel', onUp)
      persistWindowRect(rectRef.current)
    }
    dragHost.addEventListener('pointermove', onMove)
    dragHost.addEventListener('pointerup', onUp)
    dragHost.addEventListener('pointercancel', onUp)
  }

  const startResizePointerDown = (axis: 'se' | 'e' | 's') => (event: ReactPointerEvent<HTMLDivElement>) => {
    if (isFullscreen) return
    event.preventDefault()
    event.stopPropagation()
    const startX = event.clientX
    const startY = event.clientY
    const origin = rectRef.current
    const handle = event.currentTarget
    handle.setPointerCapture(event.pointerId)
    const onMove = (ev: PointerEvent) => {
      const dx = axis === 's' ? 0 : ev.clientX - startX
      const dy = axis === 'e' ? 0 : ev.clientY - startY
      const next = clampFreeRect({
        ...origin,
        width: origin.width + dx,
        height: origin.height + dy,
      })
      setRect(next)
    }
    const onUp = () => {
      handle.removeEventListener('pointermove', onMove)
      handle.removeEventListener('pointerup', onUp)
      handle.removeEventListener('pointercancel', onUp)
      persistWindowRect(rectRef.current)
    }
    handle.addEventListener('pointermove', onMove)
    handle.addEventListener('pointerup', onUp)
    handle.addEventListener('pointercancel', onUp)
  }

  const seekToPointer = (clientX: number, commitCompatSeek = true) => {
    const bar = progressRef.current
    const video = videoRef.current
    const effectiveDur = isLegacyCompat
      ? (knownDurationRef.current > 0 ? knownDurationRef.current : (video && Number.isFinite(video.duration) ? compatSeek.start + video.duration : durationRef.current))
      : (video && Number.isFinite(video.duration) && video.duration > 0 ? video.duration : (knownDurationRef.current > 0 ? knownDurationRef.current : durationRef.current))
    if (!bar || !video || !Number.isFinite(effectiveDur) || effectiveDur <= 0) return
    const bounds = bar.getBoundingClientRect()
    const ratio = Math.max(0, Math.min(1, (clientX - bounds.left) / Math.max(1, bounds.width)))
    const nextTime = ratio * effectiveDur
    setHoverSeek({ leftPercent: ratio * 100, timeSeconds: nextTime, timeLabel: formatMediaTime(nextTime) })
    if (isLegacyCompat) {
      scrubbingPreviewTimeRef.current = nextTime
      syncTimelineDom(nextTime, effectiveDur, bufferedPercentRef.current)
      if (commitCompatSeek) {
        const offsetInStream = nextTime - compatSeek.start
        let bufferedHit = false
        if (offsetInStream >= 0) {
          for (let i = 0; i < video.buffered.length; i += 1) {
            if (offsetInStream >= video.buffered.start(i) && offsetInStream <= video.buffered.end(i)) {
              bufferedHit = true
              break
            }
          }
        }
        if (bufferedHit) {
          video.currentTime = offsetInStream
        } else {
          const maxStart = effectiveDur > 3 ? Math.floor(effectiveDur - 2) : Infinity
          const startSec = Math.max(0, Math.min(Math.floor(nextTime), maxStart))
          scheduleLoadingIndicator(250)
          setCompatSeek(prev => ({ start: startSec, nonce: prev.nonce + 1 }))
        }
      }
    } else {
      video.currentTime = nextTime
      syncTimelineDom(nextTime, effectiveDur, bufferedPercentRef.current)
    }
    showHud(`跳转到 ${formatMediaTime(nextTime)}`)
  }

  const handleProgressPointerDown = (event: ReactPointerEvent<HTMLDivElement>) => {
    event.stopPropagation()
    event.preventDefault()
    setScrubbing(true)
    seekToPointer(event.clientX, false)
    const bar = event.currentTarget
    bar.setPointerCapture(event.pointerId)
    const onMove = (ev: PointerEvent) => seekToPointer(ev.clientX, false)
    const onUp = (ev: PointerEvent) => {
      setScrubbing(false)
      if (isLegacyCompat) {
        seekToPointer(ev.clientX, true)
      }
      scrubbingPreviewTimeRef.current = null
      bar.removeEventListener('pointermove', onMove)
      bar.removeEventListener('pointerup', onUp)
      bar.removeEventListener('pointercancel', onUp)
      bumpIdle()
    }
    bar.addEventListener('pointermove', onMove)
    bar.addEventListener('pointerup', onUp)
    bar.addEventListener('pointercancel', onUp)
  }

  const openWithSystemDefaultFallback = async () => {
    try {
      const preferredPlayer = playbackSettingsRef.current.useSystemDefault
        ? ''
        : playbackSettingsRef.current.playerPath.trim()
      if (playback.localFilePath) {
        await bridge.openMedia(preferredPlayer, playback.localFilePath, playback.extension || '.mp4', false)
      } else {
        await bridge.openMedia(preferredPlayer, playback.url, playback.extension || '.mp4', true)
      }
      onClose()
    } catch (reason) {
      onPlayerError(reason instanceof Error ? reason.message : '未能唤起外部播放器。')
    }
  }

  const canOpenInFnosNative = Boolean(playback.fnosHostPath && (isFnosIframeHost() || isFnosMobileApp()))
  const macClient = isMacOsClient()

  const openWithFnosNativePlayer = () => {
    setExternalMenuOpen(false)
    if (!playback.fnosHostPath) return
    void tryOpenInFnosNativePlayer(playback.fnosHostPath).then((opened) => {
      if (opened) {
        onClose()
      } else {
        showHud('未能直接唤起飞牛播放器，可改用「下载 .m3u 播放」或「复制视频直链」', undefined, 3600)
      }
    })
  }

  const downloadExternalM3u = () => {
    setExternalMenuOpen(false)
    const ok = downloadM3uPlaylist(playback.url, playback.displayName)
    showHud(
      ok
        ? '已下载 .m3u 播放清单，双击即可用 PotPlayer / VLC 等本机播放器打开'
        : '下载 .m3u 播放清单失败，请改用「复制视频直链」',
      undefined,
      3600,
    )
  }

  const openExternalWebChoice = (kind: ExternalWebPlayerKind, label?: string) => {
    setExternalMenuOpen(false)
    launchExternalWebPlayer(kind, playback.url)
    if (kind !== 'native') {
      showHud(
        `已尝试唤起 ${label ?? kind}；若未弹出请改用「下载 .m3u 播放」或「复制视频直链」`,
        undefined,
        3600,
      )
    }
  }

  const copyStreamUrl = () => {
    setExternalMenuOpen(false)
    void copyTextToClipboard(playback.url).then((copied) => {
      showHud(copied ? '已复制视频直链' : '复制直链失败')
    })
  }

  const formatVideoError = (video: HTMLVideoElement | null) => {
    if (isDiscImage) {
      return isoHasServerHls
        ? 'ISO 服务端拆流转码未能启动或已中断，请点击重试或点击「改用本地播放器打开 / 外部打开」使用 PotPlayer、VLC 播放。'
        : (playback.repairReason || '当前 ISO 光盘镜像无法自动拆流（可能为加密盘或网盘只读镜像）；请点击「改用本地播放器打开 / 外部打开」使用 PotPlayer、VLC 等外部播放器播放。')
    }
    const code = video?.error?.code
    if (code === 1) return '视频加载被中止，请点击重试。'
    if (code === 2) return '网络或连接中断，请检查网络后点击重试。'
    if (code === 3 || code === 4) return '当前浏览器或 WebView 无法解码该视频封装/编码，请点击「改用本地播放器打开」。'
    return '视频播放中断，请点击重试或「改用本地播放器打开」。'
  }

  const showOverlay = !controlsIdle || paused || scrubbing || speedMenuOpen || subtitleMenuOpen || externalMenuOpen || Boolean(playerError)

  return (
    <Box
      ref={containerRef}
      data-testid="cinema-player"
      onMouseMove={bumpIdle}
      onMouseEnter={bumpIdle}
      onClick={handleStageClick}
      onDoubleClick={handleStageDoubleClick}
      onWheel={(event) => {
        event.preventDefault()
        event.stopPropagation()
        const currentPercent = videoRef.current ? Math.round(videoRef.current.volume * 100) : volume
        setVolumePercent(currentPercent + (event.deltaY < 0 ? 5 : -5), true)
      }}
      sx={isFullscreen
        ? {
            position: 'fixed',
            inset: 0,
            width: '100vw',
            height: '100vh',
            zIndex: 1800,
            bgcolor: '#000',
            color: '#fff',
            overflow: 'hidden',
            cursor: showOverlay ? 'default' : 'none',
            userSelect: 'none',
          }
        : {
            position: 'fixed',
            left: rect.x,
            top: rect.y,
            width: rect.width,
            height: rect.height,
            zIndex: pinned ? 1600 : 1200,
            borderRadius: '12px',
            bgcolor: '#000',
            color: '#fff',
            overflow: 'hidden',
            boxShadow: '0 26px 72px rgba(0, 0, 0, 0.58), 0 0 0 1px rgba(255, 255, 255, 0.16)',
            cursor: showOverlay ? 'default' : 'none',
            userSelect: 'none',
          }}
    >
      <video
        ref={videoRef}
        key={playback.url}
        crossOrigin="anonymous"
        preload={isCompatOrTranscode ? 'auto' : 'metadata'}
        autoPlay
        playsInline
        onPlay={() => {
          setPaused(false)
          onPlaybackStarted()
        }}
        onPlaying={() => {
          clearLoadingDebounce()
          setPaused(false)
          bumpIdle()
        }}
        onWaiting={() => {
          scheduleLoadingIndicator(350)
        }}
        onSeeked={() => {
          clearLoadingDebounce()
        }}
        onLoadedData={() => {
          clearLoadingDebounce()
          applyVideoTextTrackModes()
        }}
        onCanPlay={(event) => {
          clearLoadingDebounce()
          if (isCompatOrTranscode && !paused && event.currentTarget.paused) {
            void event.currentTarget.play().catch(() => { setPaused(true) })
          }
        }}
        onPause={() => {
          setPaused(true)
          if (videoRef.current && Number.isFinite(videoRef.current.currentTime)) {
            onSavePosition((isLegacyCompat ? compatSeek.start : 0) + videoRef.current.currentTime)
          }
        }}
        onVolumeChange={(event) => {
          const v = event.currentTarget
          setMuted(v.muted)
          setVolume(Math.round(v.volume * 100))
        }}
        onLoadedMetadata={(event) => {
          const video = event.currentTarget
          if (!audioPrefsAppliedRef.current) {
            audioPrefsAppliedRef.current = true
            const activeRate = playbackSettingsRef.current.playbackRate || 1
            const activeVol = playbackSettingsRef.current.rememberVolume ? playbackSettingsRef.current.volume : 1
            const activeMute = playbackSettingsRef.current.defaultMuted
            video.playbackRate = activeRate
            video.volume = activeVol
            video.muted = activeMute
            setPlaybackRate(activeRate)
            setVolume(Math.round(activeVol * 100))
            setMuted(activeMute)
          } else {
            video.playbackRate = playbackRate
          }
          if (!isLegacyCompat && Number.isFinite(video.duration) && video.duration > 0) {
            knownDurationRef.current = video.duration
            setDuration(video.duration)
            durationRef.current = video.duration
          }
          const totalDur = isLegacyCompat
            ? (knownDurationRef.current > 0 ? knownDurationRef.current : (Number.isFinite(video.duration) && video.duration > 0 ? compatSeek.start + video.duration : 0))
            : (Number.isFinite(video.duration) && video.duration > 0 ? video.duration : knownDurationRef.current)
          if (totalDur > 0 && totalDur !== durationRef.current) {
            setDuration(totalDur)
            durationRef.current = totalDur
          }
          if (totalDur > 0 && seekPreview?.status === 'unavailable' && seekPreview.durationSeconds <= 0 && !seekDurationHint) {
            setSeekDurationHint(Math.round(totalDur))
          }
          applyVideoTextTrackModes()
          if (!isLegacyCompat && !isHlsMode) {
            const restoreTarget = pendingRestoreTimeRef.current !== null
              ? pendingRestoreTimeRef.current
              : (!playback.isMultiFile && playbackSettingsRef.current.rememberProgress && resumePosition > 0 ? resumePosition : null)
            pendingRestoreTimeRef.current = null
            if (restoreTarget !== null && restoreTarget > 0 && video.duration > 0) {
              const restored = Math.min(restoreTarget, Math.max(0, video.duration - 1))
              video.currentTime = restored
              syncTimelineDom(restored, video.duration, bufferedPercentRef.current)
              return
            }
          }
          const effectiveTime = (isLegacyCompat ? compatSeek.start : 0) + (Number.isFinite(video.currentTime) ? video.currentTime : 0)
          syncTimelineDom(effectiveTime, totalDur, bufferedPercentRef.current)
        }}
        onTimeUpdate={(event) => {
          const video = event.currentTarget
          const effectiveTime = scrubbingPreviewTimeRef.current !== null
            ? scrubbingPreviewTimeRef.current
            : (isLegacyCompat ? compatSeek.start : 0) + (Number.isFinite(video.currentTime) ? video.currentTime : 0)
          const rawDur = Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 0
          const effectiveDur = isLegacyCompat
            ? (knownDurationRef.current > 0 ? knownDurationRef.current : (rawDur > 0 ? compatSeek.start + rawDur : durationRef.current))
            : (rawDur > 0 ? rawDur : knownDurationRef.current)
          if (!isLegacyCompat && rawDur > 0) knownDurationRef.current = rawDur
          if (effectiveDur > 0 && Math.abs(effectiveDur - durationRef.current) >= 1) {
            setDuration(effectiveDur)
          }
          let nextBuf = bufferedPercentRef.current
          if (effectiveDur > 0 && video.buffered.length > 0) {
            const end = (isLegacyCompat ? compatSeek.start : 0) + video.buffered.end(video.buffered.length - 1)
            nextBuf = Math.min(100, Math.max(0, (end / effectiveDur) * 100))
          }
          syncTimelineDom(effectiveTime, effectiveDur, nextBuf)
          if (Date.now() - lastPositionSaveRef.current > 10_000) {
            lastPositionSaveRef.current = Date.now()
            onSavePosition(effectiveTime)
          }
        }}
        onProgress={(event) => {
          const video = event.currentTarget
          const effectiveDur = isLegacyCompat ? (knownDurationRef.current || durationRef.current) : (Number.isFinite(video.duration) && video.duration > 0 ? video.duration : knownDurationRef.current)
          if (effectiveDur > 0 && video.buffered.length > 0) {
            const end = (isLegacyCompat ? compatSeek.start : 0) + video.buffered.end(video.buffered.length - 1)
            syncTimelineDom(currentTimeRef.current, effectiveDur, Math.min(100, Math.max(0, (end / effectiveDur) * 100)))
          }
        }}
        onError={(event) => {
          clearLoadingDebounce()
          onPlayerError(formatVideoError(event.currentTarget))
        }}
        onEnded={() => {
          setPaused(true)
          setControlsIdle(false)
          onEnded()
        }}
        style={{
          width: '100%',
          height: '100%',
          display: 'block',
          objectFit: 'contain',
          background: '#000',
        }}
      >
        {subtitleTracks.map((track, idx) => {
          const baseSrc = resolvePlaybackUrl(track.url)
          if (!baseSrc) return null
          const trackSrc = isLegacyCompat && compatSeek.start > 0
            ? `${baseSrc}${baseSrc.includes('?') ? '&' : '?'}offset=${compatSeek.start}`
            : baseSrc
          return (
            <track
              key={`${track.source ?? 'sidecar'}:${track.fileName}:${trackSrc}`}
              kind="subtitles"
              label={track.label}
              srcLang={track.language}
              src={trackSrc}
              default={idx === activeSubtitleIndex}
            />
          )
        })}
      </video>

      {/* Ultra-light semi-transparent top bar floating directly over video */}
      <Box
        data-player-ui="true"
        onPointerDown={handleTopDragPointerDown}
        onMouseEnter={() => { controlsEngagedRef.current = true; bumpIdle() }}
        onMouseLeave={() => { controlsEngagedRef.current = false; bumpIdle() }}
        onFocusCapture={() => { controlsEngagedRef.current = true; bumpIdle() }}
        onBlurCapture={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) { controlsEngagedRef.current = false; bumpIdle() } }}
        sx={{
          position: 'absolute',
          top: 0,
          left: 0,
          right: 0,
          height: 48,
          px: compactBar ? 1 : 1.75,
          pt: 1,
          pb: 1.25,
          background: 'linear-gradient(180deg, rgba(0, 0, 0, 0.44) 0%, rgba(0, 0, 0, 0.14) 68%, transparent 100%)',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: compactBar ? 0.6 : 1.25,
          cursor: isFullscreen ? 'default' : 'move',
          zIndex: 5,
          opacity: showOverlay ? 1 : 0,
          transform: showOverlay ? 'translateY(0)' : 'translateY(-6px)',
          pointerEvents: showOverlay ? 'auto' : 'none',
          transition: 'opacity .22s ease, transform .22s ease',
        }}
      >
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, minWidth: 0, textShadow: '0 1px 4px rgba(0,0,0,0.72)' }}>
          <LocalMoviesRoundedIcon sx={{ fontSize: 17, color: 'rgba(255,255,255,0.92)', flexShrink: 0 }} />
          <Typography noWrap sx={{ fontWeight: 650, fontSize: 13, letterSpacing: '0.2px' }}>
            {playback.displayName}
          </Typography>
          {queueLength > 1 && (
            <Box
              sx={{
                fontSize: 10.5,
                fontWeight: 700,
                color: 'rgba(255,255,255,0.92)',
                px: 0.9,
                py: 0.15,
                borderRadius: 999,
                bgcolor: 'rgba(255,255,255,0.16)',
                flexShrink: 0,
              }}
            >
              {`第 ${queueIndex + 1} / ${queueLength} 段`}
            </Box>
          )}
        </Box>

        <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.4, flexShrink: 0 }}>
          <Box sx={{ position: 'relative' }}>
            <ButtonBase
              title="用外部播放器打开（推荐用于特殊编码/老片）"
              aria-label="外部打开"
              onClick={(e) => {
                e.stopPropagation()
                if (clientCapabilities().isDesktop) {
                  void openWithSystemDefaultFallback()
                } else {
                  setSpeedMenuOpen(false)
                  setExternalMenuOpen(open => !open)
                }
              }}
              sx={{
                height: 28,
                px: hideExternalText ? 0.6 : 0.75,
                gap: 0.4,
                borderRadius: '7px',
                fontSize: 11.5,
                fontWeight: 700,
                color: 'rgba(255,255,255,0.92)',
                '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
              }}
            >
              <OpenInNewRoundedIcon sx={{ fontSize: 15 }} />
              {!hideExternalText && <span>外部打开</span>}
            </ButtonBase>

            {!clientCapabilities().isDesktop && externalMenuOpen && (
              <Box
                onClick={(e) => e.stopPropagation()}
                sx={{
                  position: 'absolute',
                  top: 34,
                  right: 0,
                  zIndex: 12,
                  p: 0.5,
                  borderRadius: '9px',
                  bgcolor: 'rgba(14, 19, 30, 0.94)',
                  border: '1px solid rgba(255,255,255,0.16)',
                  display: 'flex',
                  flexDirection: 'column',
                  minWidth: 160,
                  boxShadow: '0 12px 28px rgba(0,0,0,0.45)',
                }}
              >
                {canOpenInFnosNative && (
                  <ButtonBase
                    onClick={openWithFnosNativePlayer}
                    sx={{
                      justifyContent: 'flex-start',
                      px: 1.25,
                      py: 0.65,
                      borderRadius: '6px',
                      fontSize: 12,
                      fontWeight: 700,
                      color: '#7dd3fc',
                      '&:hover': { bgcolor: 'rgba(255,255,255,0.14)' },
                    }}
                  >
                    飞牛播放器
                  </ButtonBase>
                )}
                <ButtonBase
                  onClick={downloadExternalM3u}
                  sx={{
                    justifyContent: 'flex-start',
                    px: 1.25,
                    py: 0.65,
                    borderRadius: '6px',
                    fontSize: 12,
                    fontWeight: 700,
                    color: '#93c5fd',
                    '&:hover': { bgcolor: 'rgba(255,255,255,0.14)' },
                  }}
                >
                  下载 .m3u 播放（推荐）
                </ButtonBase>
                {([
                  ['native', '浏览器新窗口'],
                  ['potplayer', 'PotPlayer（需已关联协议）'],
                  ['vlc', 'VLC（需已关联协议）'],
                  ...(macClient ? [['iina', 'IINA'] as const] : []),
                ] as const).map(([kind, label]) => (
                  <ButtonBase
                    key={kind}
                    onClick={() => openExternalWebChoice(kind, label.split('（')[0])}
                    sx={{
                      justifyContent: 'flex-start',
                      px: 1.25,
                      py: 0.65,
                      borderRadius: '6px',
                      fontSize: 12,
                      fontWeight: 650,
                      color: 'rgba(255,255,255,0.92)',
                      '&:hover': { bgcolor: 'rgba(255,255,255,0.14)' },
                    }}
                  >
                    {label}
                  </ButtonBase>
                ))}
                <ButtonBase
                  onClick={copyStreamUrl}
                  sx={{
                    justifyContent: 'flex-start',
                    px: 1.25,
                    py: 0.65,
                    borderRadius: '6px',
                    fontSize: 12,
                    fontWeight: 650,
                    color: 'rgba(255,255,255,0.88)',
                    borderTop: '1px solid rgba(255,255,255,0.1)',
                    mt: 0.25,
                    '&:hover': { bgcolor: 'rgba(255,255,255,0.14)' },
                  }}
                >
                  复制视频直链
                </ButtonBase>
              </Box>
            )}
          </Box>

          <ButtonBase
            title={pinned ? '取消置顶' : '置顶窗口'}
            aria-label={pinned ? '取消置顶' : '置顶窗口'}
            aria-pressed={pinned}
            onClick={(e) => {
              e.stopPropagation()
              const nextPinned = onTogglePin()
              showHud(nextPinned ? '已置顶播放窗' : '已取消置顶')
            }}
            sx={{
              width: 28,
              height: 28,
              borderRadius: '7px',
              color: pinned ? '#60a5fa' : 'rgba(255,255,255,0.92)',
              bgcolor: pinned ? 'rgba(46,134,255,0.28)' : 'transparent',
              '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
            }}
          >
            <PushPinRoundedIcon sx={{ fontSize: 16, transform: pinned ? 'none' : 'rotate(45deg)' }} />
          </ButtonBase>

          <ButtonBase
            title="播放器设置"
            aria-label="播放器设置"
            onClick={(e) => {
              e.stopPropagation()
              onOpenSettings()
            }}
            sx={{
              width: 28,
              height: 28,
              borderRadius: '7px',
              color: 'rgba(255,255,255,0.92)',
              '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
            }}
          >
            <SettingsRoundedIcon sx={{ fontSize: 16 }} />
          </ButtonBase>

          <ButtonBase
            title="关闭播放器 (Esc)"
            aria-label="关闭播放器"
            onClick={(e) => {
              e.stopPropagation()
              const video = videoRef.current
              if (video) {
                try {
                  video.pause()
                  video.removeAttribute('src')
                  video.load()
                } catch {
                  // ignore cleanup errors
                }
              }
              onClose()
            }}
            sx={{
              width: 28,
              height: 28,
              borderRadius: '7px',
              color: 'rgba(255,255,255,0.92)',
              '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
            }}
          >
            <CloseRoundedIcon sx={{ fontSize: 17 }} />
          </ButtonBase>
        </Box>
      </Box>

      {/* Compat stream initializing/seeking spinner (unmounted when loaded) */}
      {compatLoading && !playerError && (
        <Box
          sx={{
            position: 'absolute',
            left: '50%',
            top: '50%',
            transform: 'translate(-50%, -50%)',
            zIndex: 6,
            pointerEvents: 'none',
            display: 'flex',
            alignItems: 'center',
            gap: 1.1,
            px: 1.6,
            py: 0.9,
            borderRadius: 999,
            bgcolor: 'rgba(10, 14, 22, 0.84)',
            border: '1px solid rgba(255,255,255,0.2)',
            color: '#fff',
            fontSize: 12,
            fontWeight: 700,
            whiteSpace: 'nowrap',
            boxShadow: '0 10px 26px rgba(0,0,0,0.45)',
          }}
        >
          <CircularProgress size={16} color="inherit" />
          <span>正在加载视频…</span>
        </Box>
      )}

      {/* Center play badge when paused (unmounted during playback so hardware video overlay stays undisturbed) */}
      {paused && !compatLoading && !playerError && (
        <Box
          sx={{
            position: 'absolute',
            left: '50%',
            top: '50%',
            transform: 'translate(-50%, -50%)',
            width: 60,
            height: 60,
            borderRadius: '50%',
            border: '1px solid rgba(255,255,255,0.28)',
            bgcolor: 'rgba(10, 14, 22, 0.74)',
            display: 'grid',
            placeItems: 'center',
            color: '#fff',
            pointerEvents: 'none',
            zIndex: 3,
          }}
        >
          <PlayArrowRoundedIcon sx={{ fontSize: 32, ml: 0.35 }} />
        </Box>
      )}

      {/* HUD feedback pill (unmounted when hidden so no persistent blur layer covers <video>) */}
      {hud.visible && (
        <Box
          sx={{
            position: 'absolute',
            top: 50,
            left: '50%',
            transform: 'translateX(-50%)',
            zIndex: 9,
            pointerEvents: 'none',
            display: 'flex',
            alignItems: 'center',
            gap: 1.1,
            px: 1.75,
            py: 0.75,
            borderRadius: 999,
            bgcolor: 'rgba(12, 16, 24, 0.84)',
            border: '1px solid rgba(255, 255, 255, 0.18)',
            fontSize: 12.5,
            fontWeight: 750,
            color: '#fff',
            boxShadow: '0 10px 26px rgba(0,0,0,0.38)',
            whiteSpace: 'nowrap',
          }}
        >
          <span>{hud.text}</span>
          {typeof hud.percent === 'number' && (
            <Box sx={{ width: 76, height: 4.5, borderRadius: 999, bgcolor: 'rgba(255,255,255,0.22)', overflow: 'hidden' }}>
              <Box sx={{ width: `${Math.max(0, Math.min(100, hud.percent))}%`, height: '100%', bgcolor: '#2e86ff', borderRadius: 999 }} />
            </Box>
          )}
        </Box>
      )}

      {/* Shutter flash */}
      {flashTick > 0 && (
        <Box
          key={flashTick}
          sx={{
            position: 'absolute',
            inset: 0,
            bgcolor: '#fff',
            pointerEvents: 'none',
            zIndex: 10,
            '@keyframes lmmShutterFlash': {
              '0%': { opacity: 0.44 },
              '100%': { opacity: 0 },
            },
            animation: 'lmmShutterFlash .25s ease-out forwards',
          }}
        />
      )}

      {/* Top-right screenshot preview toast (unmounted when hidden) */}
      {shotToast.visible && (
        <Box
          sx={{
            position: 'absolute',
            top: 46,
            right: 14,
            zIndex: 11,
            display: 'flex',
            alignItems: 'center',
            gap: 1.1,
            p: '6px 10px 6px 6px',
            borderRadius: '10px',
            bgcolor: 'rgba(13, 18, 28, 0.9)',
            border: '1px solid rgba(255, 255, 255, 0.18)',
            boxShadow: '0 12px 28px rgba(0,0,0,0.42)',
            pointerEvents: 'none',
          }}
        >
          {shotToast.previewUrl && (
            <img
              src={shotToast.previewUrl}
              alt="截图预览"
              style={{ width: 56, height: 32, objectFit: 'cover', borderRadius: 6, border: '1px solid rgba(255,255,255,0.22)' }}
            />
          )}
          <Box>
            <Typography sx={{ fontSize: 12, fontWeight: 750, color: '#fff', lineHeight: 1.3 }}>已存入影片截图并置顶</Typography>
            <Typography sx={{ fontSize: 10.5, fontWeight: 650, color: '#54e38e', lineHeight: 1.3 }}>已锁定 · 重截不会覆盖</Typography>
          </Box>
        </Box>
      )}

      {/* Inline playback error overlay */}
      {playerError && (
        <Box
          data-player-ui="true"
          onClick={(e) => e.stopPropagation()}
          sx={{ position: 'absolute', left: 14, right: 14, top: 54, zIndex: 12 }}
        >
          <Alert
            severity="warning"
            onClose={() => onPlayerError('')}
            sx={{
              alignItems: 'flex-start',
              '& .MuiAlert-message': { minWidth: 0, overflowWrap: 'anywhere', wordBreak: 'break-word', whiteSpace: 'normal' },
            }}
            action={
              <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                <Button
                  color="inherit"
                  size="small"
                  onClick={() => {
                    onPlayerError('')
                    if (isHlsMode) {
                      pendingRestoreTimeRef.current = currentTimeRef.current
                      setCompatSeek(prev => ({ ...prev, nonce: prev.nonce + 1 }))
                    } else if (videoRef.current) {
                      videoRef.current.load()
                      void videoRef.current.play().catch(() => undefined)
                    }
                  }}
                >
                  重试
                </Button>
                {clientCapabilities().isDesktop ? (
                  <Button color="inherit" size="small" onClick={() => void openWithSystemDefaultFallback()}>
                    改用本地播放器打开
                  </Button>
                ) : (
                  <>
                    {canOpenInFnosNative && (
                      <Button color="inherit" size="small" onClick={openWithFnosNativePlayer}>
                        飞牛播放器
                      </Button>
                    )}
                    <Button color="inherit" size="small" onClick={downloadExternalM3u}>
                      下载 .m3u 播放
                    </Button>
                    <Button color="inherit" size="small" onClick={copyStreamUrl}>
                      复制直链
                    </Button>
                  </>
                )}
              </Box>
            }
          >
            {playerError}
          </Alert>
        </Box>
      )}

      {/* Ultra-light semi-transparent bottom bar floating directly over video */}
      <Box
        data-player-ui="true"
        onClick={(e) => e.stopPropagation()}
        onMouseEnter={() => { controlsEngagedRef.current = true; bumpIdle() }}
        onMouseLeave={() => { controlsEngagedRef.current = false; bumpIdle() }}
        onFocusCapture={() => { controlsEngagedRef.current = true; bumpIdle() }}
        onBlurCapture={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) { controlsEngagedRef.current = false; bumpIdle() } }}
        sx={{
          position: 'absolute',
          left: 0,
          right: 0,
          bottom: 0,
          zIndex: 5,
          px: compactBar ? 0.9 : 1.75,
          pt: 2.25,
          pb: 1,
          background: 'linear-gradient(0deg, rgba(0, 0, 0, 0.56) 0%, rgba(0, 0, 0, 0.18) 65%, transparent 100%)',
          display: 'flex',
          flexDirection: 'column',
          gap: 0.25,
          opacity: showOverlay ? 1 : 0,
          transform: showOverlay ? 'translateY(0)' : 'translateY(8px)',
          pointerEvents: showOverlay ? 'auto' : 'none',
          transition: 'opacity .22s ease, transform .22s ease',
        }}
      >
        <Box
          ref={progressRef}
          onPointerDown={handleProgressPointerDown}
          onMouseMove={(event) => {
            if (!progressRef.current || duration <= 0) return
            const bounds = progressRef.current.getBoundingClientRect()
            const ratio = Math.max(0, Math.min(1, (event.clientX - bounds.left) / Math.max(1, bounds.width)))
            const seconds = ratio * duration
            setHoverSeek({ leftPercent: ratio * 100, timeSeconds: seconds, timeLabel: formatMediaTime(seconds) })
          }}
          onMouseLeave={() => setHoverSeek(null)}
          sx={{
            position: 'relative',
            width: '100%',
            height: 15,
            display: 'flex',
            alignItems: 'center',
            cursor: 'pointer',
            '&:hover .lmm-progress-track': { height: 5.5 },
            '&:hover .lmm-progress-thumb': { transform: 'translateY(-50%) scale(1.15)' },
          }}
        >
          {hoverSeek && (() => {
            const hasSprite = Boolean(
              spriteReadyUrl
              && seekPreview?.status === 'ready'
              && seekPreview.count > 0
              && seekPreview.cols > 0
              && seekPreview.tileWidth > 0
              && seekPreview.tileHeight > 0,
            )
            const tileW = hasSprite ? seekPreview!.tileWidth : 0
            const tileH = hasSprite ? seekPreview!.tileHeight : 0
            const cols = hasSprite ? seekPreview!.cols : 1
            const rows = hasSprite ? seekPreview!.rows : 1
            const interval = hasSprite ? Math.max(1, seekPreview!.intervalSeconds) : 5
            const frameIndex = hasSprite
              ? Math.min(seekPreview!.count - 1, Math.max(0, Math.floor(hoverSeek.timeSeconds / interval)))
              : 0
            const col = frameIndex % cols
            const row = Math.floor(frameIndex / cols)
            const barWidth = progressRef.current?.clientWidth || rect.width
            const halfWidth = hasSprite ? (tileW / 2) + 4 : 34
            const rawLeft = (hoverSeek.leftPercent / 100) * barWidth
            const clampedLeft = Math.max(halfWidth, Math.min(Math.max(halfWidth, barWidth - halfWidth), rawLeft))
            return (
              <Box
                data-testid="cinema-hover-preview"
                sx={{
                  position: 'absolute',
                  bottom: 22,
                  left: `${clampedLeft}px`,
                  transform: 'translateX(-50%)',
                  p: hasSprite ? 0.5 : 0,
                  borderRadius: hasSprite ? '8px' : '6px',
                  bgcolor: 'rgba(12, 16, 24, 0.94)',
                  border: '1px solid rgba(255,255,255,0.18)',
                  boxShadow: hasSprite ? '0 10px 26px rgba(0,0,0,0.62)' : undefined,
                  display: 'flex',
                  flexDirection: 'column',
                  alignItems: 'center',
                  gap: hasSprite ? 0.35 : 0,
                  pointerEvents: 'none',
                  zIndex: 14,
                }}
              >
                {hasSprite && (
                  <Box
                    sx={{
                      width: tileW,
                      height: tileH,
                      borderRadius: '5px',
                      overflow: 'hidden',
                      bgcolor: '#000',
                      backgroundImage: `url("${spriteReadyUrl}")`,
                      backgroundRepeat: 'no-repeat',
                      backgroundSize: `${cols * tileW}px ${rows * tileH}px`,
                      backgroundPosition: `-${col * tileW}px -${row * tileH}px`,
                    }}
                  />
                )}
                <Box
                  component="span"
                  sx={{
                    px: hasSprite ? 0.6 : 0.9,
                    py: hasSprite ? 0.1 : 0.25,
                    color: '#fff',
                    fontSize: 11,
                    fontWeight: 700,
                    fontFamily: 'ui-monospace, monospace',
                    lineHeight: 1.3,
                  }}
                >
                  {hoverSeek.timeLabel}
                </Box>
              </Box>
            )
          })()}
          <Box
            className="lmm-progress-track"
            sx={{
              position: 'relative',
              width: '100%',
              height: 3,
              borderRadius: 999,
              bgcolor: 'rgba(255,255,255,0.28)',
              transition: 'height .14s ease',
              overflow: 'visible',
            }}
          >
            <Box
              ref={bufferedBarRef}
              sx={{
                position: 'absolute',
                inset: '0 auto 0 0',
                width: '0%',
                borderRadius: 999,
                bgcolor: 'rgba(255,255,255,0.32)',
              }}
            />
            <Box
              ref={playedBarRef}
              sx={{
                position: 'relative',
                height: '100%',
                width: '0%',
                borderRadius: 999,
                background: 'linear-gradient(90deg, #2e86ff, #60a5fa)',
              }}
            >
              <Box
                className="lmm-progress-thumb"
                sx={{
                  position: 'absolute',
                  right: -5.5,
                  top: '50%',
                  transform: 'translateY(-50%) scale(0.9)',
                  width: 11,
                  height: 11,
                  borderRadius: '50%',
                  bgcolor: '#fff',
                  boxShadow: '0 0 8px rgba(46,134,255,0.9)',
                  transition: 'transform .14s ease',
                }}
              />
            </Box>
          </Box>
        </Box>

        <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: compactBar ? 0.5 : 1 }}>
          {/* Bottom-left: Play/Pause (+ Prev/Next if multi-part) + Timestamp */}
          <Box sx={{ display: 'flex', alignItems: 'center', gap: compactBar ? 0.2 : 0.35, minWidth: 0 }}>
            <ButtonBase
              title="播放 / 暂停 (Space)"
              aria-label="播放 / 暂停"
              onClick={togglePlay}
              sx={{
                height: 28,
                minWidth: 28,
                px: compactBar ? 0.5 : 0.75,
                borderRadius: '7px',
                color: 'rgba(255,255,255,0.95)',
                '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
              }}
            >
              {paused ? <PlayArrowRoundedIcon sx={{ fontSize: 19 }} /> : <PauseRoundedIcon sx={{ fontSize: 19 }} />}
            </ButtonBase>

            {queueLength > 1 && (
              <>
                <ButtonBase
                  disabled={!hasPrevInQueue}
                  title="上一段"
                  aria-label="上一段"
                  onClick={() => onPlayQueueOffset(-1)}
                  sx={{
                    height: 28,
                    minWidth: 26,
                    borderRadius: '7px',
                    color: hasPrevInQueue ? 'rgba(255,255,255,0.92)' : 'rgba(255,255,255,0.35)',
                    '&:hover': hasPrevInQueue ? { bgcolor: 'rgba(255,255,255,0.18)' } : {},
                  }}
                >
                  <SkipPreviousRoundedIcon sx={{ fontSize: 18 }} />
                </ButtonBase>
                <ButtonBase
                  disabled={!hasNextInQueue}
                  title="下一段"
                  aria-label="下一段"
                  onClick={() => onPlayQueueOffset(1)}
                  sx={{
                    height: 28,
                    minWidth: 26,
                    borderRadius: '7px',
                    color: hasNextInQueue ? 'rgba(255,255,255,0.92)' : 'rgba(255,255,255,0.35)',
                    '&:hover': hasNextInQueue ? { bgcolor: 'rgba(255,255,255,0.18)' } : {},
                  }}
                >
                  <SkipNextRoundedIcon sx={{ fontSize: 18 }} />
                </ButtonBase>
              </>
            )}

            <Typography
              component="span"
              ref={timeTextRef}
              sx={{
                ml: compactBar ? 0.25 : 0.5,
                fontSize: ultraCompactBar ? 11 : 12,
                fontFamily: 'ui-monospace, monospace',
                color: 'rgba(255,255,255,0.92)',
                whiteSpace: 'nowrap',
                textShadow: '0 1px 3px rgba(0,0,0,0.72)',
              }}
            >
              {ultraCompactBar
                ? formatMediaTime(currentTimeRef.current)
                : `${formatMediaTime(currentTimeRef.current)} / ${formatMediaTime(duration)}`}
            </Typography>
          </Box>

          {/* Bottom-right: Screenshot · GIF · Subtitles · Speed · Volume · Fullscreen */}
          <Box sx={{ display: 'flex', alignItems: 'center', gap: compactBar ? 0.25 : 0.45, flexShrink: 0 }}>
            <ButtonBase
              disabled={capturingShot}
              title="一键截图并置顶锁定 (S)"
              aria-label="截图"
              onClick={() => void captureScreenshot()}
              sx={{
                height: 28,
                display: 'inline-flex',
                alignItems: 'center',
                justifyContent: 'center',
                px: compactBar ? 0.6 : 0.8,
                gap: 0.45,
                borderRadius: '7px',
                fontSize: 12,
                fontWeight: 700,
                fontFamily: 'inherit',
                lineHeight: 1,
                color: 'rgba(255,255,255,0.95)',
                textShadow: '0 1px 3px rgba(0,0,0,0.65)',
                '&:hover': { bgcolor: 'rgba(46, 134, 255, 0.34)', color: '#fff' },
              }}
            >
              {capturingShot ? (
                <CircularProgress size={14} color="inherit" />
              ) : (
                <CameraAltRoundedIcon sx={{ fontSize: 17, display: 'block' }} />
              )}
              {!compactBar && <Box component="span" sx={{ lineHeight: 1 }}>截图</Box>}
            </ButtonBase>

            <Box sx={{ position: 'relative', display: 'inline-flex', alignItems: 'center' }}>
              <ButtonBase
                disabled={capturingGif}
                title={`从当前位置制作 ${gifDuration}s GIF 并加入详情页`}
                aria-label="制作GIF"
                onClick={() => void captureGif()}
                sx={{
                  height: 28,
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  pl: compactBar ? 0.55 : 0.75,
                  pr: compactBar ? 0.4 : 0.5,
                  gap: 0.45,
                  borderRadius: '7px 0 0 7px',
                  fontSize: 12,
                  fontWeight: 700,
                  fontFamily: 'inherit',
                  lineHeight: 1,
                  color: 'rgba(255,255,255,0.95)',
                  textShadow: '0 1px 3px rgba(0,0,0,0.65)',
                  '&:hover': { bgcolor: 'rgba(46, 134, 255, 0.34)', color: '#fff' },
                }}
              >
                {capturingGif ? (
                  <CircularProgress size={14} color="inherit" />
                ) : (
                  <GifBoxRoundedIcon sx={{ fontSize: 17, display: 'block' }} />
                )}
                {!compactBar && <Box component="span" sx={{ lineHeight: 1 }}>GIF</Box>}
              </ButtonBase>
              <ButtonBase
                disabled={capturingGif}
                title="选择 GIF 时长"
                aria-label="选择 GIF 时长"
                onClick={(e) => {
                  e.stopPropagation()
                  setSpeedMenuOpen(false)
                  setSubtitleMenuOpen(false)
                  setExternalMenuOpen(false)
                  setGifMenuOpen(open => !open)
                }}
                sx={{
                  height: 28,
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  px: 0.45,
                  borderRadius: '0 7px 7px 0',
                  fontSize: 12,
                  fontWeight: 700,
                  fontFamily: 'inherit',
                  lineHeight: 1,
                  color: 'rgba(255,255,255,0.82)',
                  textShadow: '0 1px 3px rgba(0,0,0,0.65)',
                  '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
                }}
              >
                <Box component="span" sx={{ lineHeight: 1, fontVariantNumeric: 'tabular-nums' }}>{`${gifDuration}s`}</Box>
              </ButtonBase>

              {gifMenuOpen && (
                <Box
                  onClick={(e) => e.stopPropagation()}
                  sx={{
                    position: 'absolute',
                    bottom: 34,
                    right: 0,
                    zIndex: 12,
                    p: 0.5,
                    borderRadius: '9px',
                    bgcolor: 'rgba(14, 19, 30, 0.92)',
                    backdropFilter: 'blur(14px)',
                    border: '1px solid rgba(255,255,255,0.16)',
                    display: 'flex',
                    flexDirection: 'column',
                    minWidth: 96,
                    boxShadow: '0 12px 28px rgba(0,0,0,0.45)',
                  }}
                >
                  {GIF_DURATIONS.map(sec => {
                    const active = gifDuration === sec
                    return (
                      <ButtonBase
                        key={sec}
                        onClick={() => {
                          setGifDuration(sec)
                          setGifMenuOpen(false)
                          bumpIdle()
                        }}
                        sx={{
                          px: 1.25,
                          py: 0.65,
                          borderRadius: '6px',
                          fontSize: 12,
                          fontWeight: 700,
                          justifyContent: 'space-between',
                          color: active ? '#fff' : 'rgba(255,255,255,0.88)',
                          bgcolor: active ? '#2e86ff' : 'transparent',
                          '&:hover': active ? {} : { bgcolor: 'rgba(255,255,255,0.14)' },
                        }}
                      >
                        <span>{`${sec} 秒`}</span>
                        {active && <Typography component="span" sx={{ fontSize: 10.5, opacity: 0.9 }}>默认</Typography>}
                      </ButtonBase>
                    )
                  })}
                </Box>
              )}
            </Box>

            <Box sx={{ position: 'relative', display: 'inline-flex', alignItems: 'center' }}>
              <input
                ref={subtitleInputRef}
                type="file"
                accept=".srt,.ass,.ssa,.vtt"
                style={{ display: 'none' }}
                onChange={(event) => {
                  const chosen = event.target.files?.[0]
                  event.target.value = ''
                  if (chosen) void handleSubtitleFileUpload(chosen)
                }}
              />
              <ButtonBase
                title={activeSubtitleIndex >= 0
                  ? `字幕已开启：${subtitleTracks[activeSubtitleIndex]?.label ?? '外挂字幕'}`
                  : subtitleTracks.length > 0
                    ? '字幕已关闭，点击开启或导入字幕'
                    : '暂无字幕，点击导入字幕'}
                aria-label="字幕切换"
                aria-pressed={activeSubtitleIndex >= 0}
                onClick={(e) => {
                  e.stopPropagation()
                  setSpeedMenuOpen(false)
                  setExternalMenuOpen(false)
                  setSubtitleMenuOpen(open => !open)
                }}
                sx={{
                  height: 28,
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  px: compactBar ? 0.55 : 0.8,
                  gap: 0.45,
                  borderRadius: '7px',
                  fontSize: 12,
                  fontWeight: 700,
                  fontFamily: 'inherit',
                  lineHeight: 1,
                  color: activeSubtitleIndex >= 0 ? '#fff' : 'rgba(255,255,255,0.92)',
                  bgcolor: activeSubtitleIndex >= 0 ? 'rgba(46, 134, 255, 0.78)' : 'transparent',
                  textShadow: '0 1px 3px rgba(0,0,0,0.65)',
                  '&:hover': { bgcolor: activeSubtitleIndex >= 0 ? 'rgba(46, 134, 255, 0.92)' : 'rgba(255,255,255,0.18)', color: '#fff' },
                }}
              >
                <SubtitlesRoundedIcon sx={{ fontSize: 17, display: 'block' }} />
                {!compactBar && <Box component="span" sx={{ lineHeight: 1 }}>{activeSubtitleIndex >= 0 ? '字幕 · 开' : subtitleTracks.length > 0 ? `字幕 (${subtitleTracks.length})` : '字幕'}</Box>}
              </ButtonBase>

              {subtitleMenuOpen && (
                <Box
                  onClick={(e) => e.stopPropagation()}
                  sx={{
                    position: 'absolute',
                    bottom: 34,
                    right: 0,
                    zIndex: 12,
                    p: 0.5,
                    borderRadius: '9px',
                    bgcolor: 'rgba(14, 19, 30, 0.94)',
                    backdropFilter: 'blur(14px)',
                    border: '1px solid rgba(255,255,255,0.16)',
                    display: 'flex',
                    flexDirection: 'column',
                    minWidth: 168,
                    maxWidth: 260,
                    boxShadow: '0 12px 28px rgba(0,0,0,0.48)',
                  }}
                >
                  {subtitleTracks.length > 0 && (
                    <ButtonBase
                      onClick={() => {
                        setSubtitleMenuOpen(false)
                        setActiveSubtitleIndex(-1)
                        writeSubtitlePreference(false)
                        showHud('字幕已关闭')
                      }}
                      sx={{
                        px: 1.25,
                        py: 0.65,
                        borderRadius: '6px',
                        fontSize: 12,
                        fontWeight: 700,
                        justifyContent: 'flex-start',
                        color: activeSubtitleIndex === -1 ? '#fff' : 'rgba(255,255,255,0.86)',
                        bgcolor: activeSubtitleIndex === -1 ? '#2e86ff' : 'transparent',
                        '&:hover': activeSubtitleIndex === -1 ? {} : { bgcolor: 'rgba(255,255,255,0.14)' },
                      }}
                    >
                      关闭字幕
                    </ButtonBase>
                  )}
                  {subtitleTracks.map((track, idx) => {
                    const active = activeSubtitleIndex === idx
                    const sourceBadge = track.source === 'managed' ? '托管' : '同目录'
                    return (
                      <ButtonBase
                        key={`${track.source ?? 'sidecar'}:${track.fileName}:${track.index}`}
                        onClick={() => {
                          setSubtitleMenuOpen(false)
                          setActiveSubtitleIndex(idx)
                          writeSubtitlePreference(true)
                          showHud(`字幕：${track.label}`)
                        }}
                        sx={{
                          px: 1.25,
                          py: 0.65,
                          borderRadius: '6px',
                          fontSize: 12,
                          fontWeight: 700,
                          justifyContent: 'space-between',
                          gap: 1,
                          textAlign: 'left',
                          color: active ? '#fff' : 'rgba(255,255,255,0.88)',
                          bgcolor: active ? '#2e86ff' : 'transparent',
                          '&:hover': active ? {} : { bgcolor: 'rgba(255,255,255,0.14)' },
                        }}
                      >
                        <Typography noWrap sx={{ fontSize: 12, fontWeight: 'inherit' }}>{track.label}</Typography>
                        <Typography sx={{ fontSize: 10.5, opacity: 0.78, flexShrink: 0 }}>{sourceBadge}</Typography>
                      </ButtonBase>
                    )
                  })}
                  <ButtonBase
                    disabled={uploadingSubtitle}
                    onClick={() => subtitleInputRef.current?.click()}
                    sx={{
                      mt: subtitleTracks.length > 0 ? 0.4 : 0,
                      pt: subtitleTracks.length > 0 ? 0.75 : 0.65,
                      borderTop: subtitleTracks.length > 0 ? '1px solid rgba(255,255,255,0.12)' : 'none',
                      px: 1.25,
                      py: 0.65,
                      borderRadius: '6px',
                      fontSize: 12,
                      fontWeight: 700,
                      justifyContent: 'flex-start',
                      color: 'rgba(255,255,255,0.92)',
                      '&:hover': { bgcolor: 'rgba(255,255,255,0.14)' },
                    }}
                  >
                    {uploadingSubtitle ? '正在导入字幕…' : '导入字幕…'}
                  </ButtonBase>
                </Box>
              )}
            </Box>

            <Box sx={{ position: 'relative', display: 'inline-flex', alignItems: 'center' }}>
              <ButtonBase
                title="切换播放倍速"
                aria-label="切换播放倍速"
                onClick={(e) => {
                  e.stopPropagation()
                  setSpeedMenuOpen(open => !open)
                }}
                sx={{
                  height: 28,
                  minWidth: 34,
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  px: 0.75,
                  borderRadius: '7px',
                  fontSize: 12,
                  fontWeight: 700,
                  fontFamily: 'inherit',
                  lineHeight: 1,
                  color: 'rgba(255,255,255,0.95)',
                  textShadow: '0 1px 3px rgba(0,0,0,0.65)',
                  '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
                }}
              >
                <Box component="span" sx={{ lineHeight: 1, fontVariantNumeric: 'tabular-nums' }}>{`${playbackRate}x`}</Box>
              </ButtonBase>

              {speedMenuOpen && (
                <Box
                  onClick={(e) => e.stopPropagation()}
                  sx={{
                    position: 'absolute',
                    bottom: 34,
                    right: 0,
                    zIndex: 12,
                    p: 0.5,
                    borderRadius: '9px',
                    bgcolor: 'rgba(14, 19, 30, 0.92)',
                    backdropFilter: 'blur(14px)',
                    border: '1px solid rgba(255,255,255,0.16)',
                    display: 'flex',
                    flexDirection: 'column',
                    minWidth: 66,
                    boxShadow: '0 12px 28px rgba(0,0,0,0.45)',
                  }}
                >
                  {PLAYBACK_RATES.map(rate => {
                    const active = Math.abs(playbackRate - rate) < 0.01
                    return (
                      <ButtonBase
                        key={rate}
                        onClick={() => selectPlaybackRate(rate)}
                        sx={{
                          px: 1.25,
                          py: 0.65,
                          borderRadius: '6px',
                          fontSize: 12,
                          fontWeight: 700,
                          color: active ? '#fff' : 'rgba(255,255,255,0.88)',
                          bgcolor: active ? '#2e86ff' : 'transparent',
                          '&:hover': active ? {} : { bgcolor: 'rgba(255,255,255,0.14)' },
                        }}
                      >
                        {`${rate}x`}
                      </ButtonBase>
                    )
                  })}
                </Box>
              )}
            </Box>

            <Box
              sx={{
                display: 'flex',
                alignItems: 'center',
                gap: 0.5,
                '&:hover .lmm-vol-slider-wrap': { width: 66 },
              }}
            >
              <ButtonBase
                title="静音 (M) · ↑↓ / 滚轮调音量"
                aria-label="静音"
                onClick={toggleMute}
                sx={{
                  height: 28,
                  minWidth: 28,
                  px: 0.5,
                  borderRadius: '7px',
                  color: 'rgba(255,255,255,0.95)',
                  '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
                }}
              >
                {muted || volume === 0 ? <VolumeOffRoundedIcon sx={{ fontSize: 18, display: 'block' }} /> : <VolumeUpRoundedIcon sx={{ fontSize: 18, display: 'block' }} />}
              </ButtonBase>
              <Box
                className="lmm-vol-slider-wrap"
                sx={{
                  width: 0,
                  overflow: 'hidden',
                  display: 'flex',
                  alignItems: 'center',
                  transition: 'width .18s ease',
                }}
              >
                <input
                  type="range"
                  aria-label="音量滑块"
                  min={0}
                  max={100}
                  value={muted ? 0 : volume}
                  onChange={(e) => setVolumePercent(Number(e.target.value), true)}
                  style={{ width: 62, height: 4, accentColor: '#2e86ff', cursor: 'pointer' }}
                />
              </Box>
            </Box>

            <ButtonBase
              title="全屏 (F)"
              aria-label="全屏"
              onClick={toggleFullscreen}
              sx={{
                height: 28,
                minWidth: 28,
                px: 0.6,
                borderRadius: '7px',
                color: 'rgba(255,255,255,0.95)',
                '&:hover': { bgcolor: 'rgba(255,255,255,0.18)', color: '#fff' },
              }}
            >
              {isFullscreen ? <FullscreenExitRoundedIcon sx={{ fontSize: 18, display: 'block' }} /> : <FullscreenRoundedIcon sx={{ fontSize: 18, display: 'block' }} />}
            </ButtonBase>
          </Box>
        </Box>
      </Box>

      {!showOverlay && (
        <Box
          data-player-ui="true"
          sx={{
            position: 'absolute',
            right: 12,
            bottom: 10,
            zIndex: 3,
            px: 1,
            py: 0.25,
            borderRadius: 999,
            bgcolor: 'rgba(10,14,22,0.42)',
            color: 'rgba(255,255,255,0.68)',
            fontSize: 10.5,
            pointerEvents: 'none',
            backdropFilter: 'blur(4px)',
          }}
        >
          {`${isAutoLossless ? '原画无损' : '原画'} · ${activeSubtitleIndex >= 0 ? '字幕开' : subtitleTracks.length > 0 ? `外挂字幕 ${subtitleTracks.length}` : '无字幕'} · 移入显示控制栏`}
        </Box>
      )}

      {/* Free-resize strips (right edge, bottom edge, bottom-right corner) */}
      {!isFullscreen && (
        <>
          <Box
            data-player-ui="true"
            title="拖拽右侧边框调整宽度"
            onPointerDown={startResizePointerDown('e')}
            sx={{
              position: 'absolute',
              right: 0,
              top: 48,
              bottom: 52,
              width: 8,
              cursor: 'ew-resize',
              zIndex: 7,
            }}
          />
          <Box
            data-player-ui="true"
            title="拖拽底边调整高度"
            onPointerDown={startResizePointerDown('s')}
            sx={{
              position: 'absolute',
              left: 12,
              right: 24,
              bottom: 0,
              height: 8,
              cursor: 'ns-resize',
              zIndex: 7,
            }}
          />
          <Box
            data-player-ui="true"
            title="拖拽自由调整窗口大小"
            onPointerDown={startResizePointerDown('se')}
            sx={{
              position: 'absolute',
              right: 0,
              bottom: 0,
              width: 22,
              height: 22,
              cursor: 'nwse-resize',
              zIndex: 8,
              opacity: showOverlay ? 0.85 : 0,
              transition: 'opacity .15s ease',
              '&::after': {
                content: '""',
                position: 'absolute',
                right: 4,
                bottom: 4,
                width: 8,
                height: 8,
                borderRight: '2px solid rgba(255,255,255,0.72)',
                borderBottom: '2px solid rgba(255,255,255,0.72)',
                borderRadius: '0 0 2px 0',
              },
            }}
          />
        </>
      )}
    </Box>
  )
}
