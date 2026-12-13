import { useTaskResult } from '@/services/useTaskResult'
import { dismissSyncFailure, isSyncFailureDismissed, pruneSyncFailureDismissal } from '@/services/syncFailureDismissal'
import { formatVisiblePath, useVisiblePathMappings } from '@/services/visiblePath'
import AddRoundedIcon from '@mui/icons-material/AddRounded'
import ArrowBackRoundedIcon from '@mui/icons-material/ArrowBackRounded'
import ArrowDropDownRoundedIcon from '@mui/icons-material/ArrowDropDownRounded'
import AutoAwesomeRoundedIcon from '@mui/icons-material/AutoAwesomeRounded'
import BrokenImageRoundedIcon from '@mui/icons-material/BrokenImageRounded'
import CameraAltRoundedIcon from '@mui/icons-material/CameraAltRounded'
import CheckRoundedIcon from '@mui/icons-material/CheckRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import DownloadRoundedIcon from '@mui/icons-material/DownloadRounded'
import DriveFileRenameOutlineRoundedIcon from '@mui/icons-material/DriveFileRenameOutlineRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import ExpandLessRoundedIcon from '@mui/icons-material/ExpandLessRounded'
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded'
import FolderRoundedIcon from '@mui/icons-material/FolderRounded'
import ImageSearchRoundedIcon from '@mui/icons-material/ImageSearchRounded'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import NavigateBeforeRoundedIcon from '@mui/icons-material/NavigateBeforeRounded'
import NavigateNextRoundedIcon from '@mui/icons-material/NavigateNextRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import StarBorderRoundedIcon from '@mui/icons-material/StarBorderRounded'
import StarRoundedIcon from '@mui/icons-material/StarRounded'
import SubtitlesRoundedIcon from '@mui/icons-material/SubtitlesRounded'
import SyncRoundedIcon from '@mui/icons-material/SyncRounded'
import TranslateRoundedIcon from '@mui/icons-material/TranslateRounded'
import WarningAmberRoundedIcon from '@mui/icons-material/WarningAmberRounded'
import ZoomInRoundedIcon from '@mui/icons-material/ZoomInRounded'
import ZoomOutRoundedIcon from '@mui/icons-material/ZoomOutRounded'
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  ButtonBase,
  Chip,
  CircularProgress,
  Collapse,
  Dialog,
  DialogActions,
  DialogContent,
  DialogContentText,
  DialogTitle,
  Divider,
  IconButton,
  ListItemIcon,
  ListItemText,
  Menu,
  MenuItem,
  Paper,
  Rating,
  Stack,
  TextField,
  ToggleButton,
  ToggleButtonGroup,
  Tooltip,
  Typography,
} from '@mui/material'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { alpha } from '@mui/material/styles'
import type { PointerEvent as ReactPointerEvent, ReactNode, WheelEvent, MouseEvent as ReactMouseEvent } from 'react'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useLocation, useNavigate, useParams } from 'react-router'
import { FavoriteRatingControl } from '@/components/FavoriteRatingControl'
import { InlineTagQuickCreatePill } from '@/components/InlineTagQuickCreatePill'
import { RenamePreviewDialog } from '@/components/RenamePreviewDialog'
import { SafeDeleteDialog } from '@/components/SafeDeleteDialog'
import { MetadataCandidateDialog } from '@/components/workspace/MetadataCandidateDialog'
import { AiMovieEnrichDialog, AiVisionLookupDialog } from '@/components/workspace/MovieAiDialogs'
import { MovieMetadataEditorDialog } from '@/components/workspace/MovieMetadataEditorDialog'
import { SmartImage, clearImageMemoryCacheForMovie, prefetchSmartImage } from '@/components/SmartImage'
import { ResourceAvatar } from '@/components/ResourceAvatar'
import { copyTextToClipboard } from '@/utils/clipboard'
import { LMM_DATA_CHANGED_EVENT, bridge } from '@/services/bridge'
import { showToast } from '@/services/toast'
import { desktopPlatform } from '@/services/desktopPlatform'
import { LMM_ACTIVE_PLAYBACK_EVENT, getActivePlayback, playMovie, playMovieFile, resolveWebPlaybackStream, type ActivePlaybackState } from '@/services/desktopPlayback'
import { downloadM3uPlaylist, launchExternalWebPlayer, type ExternalWebPlayerKind } from '@/services/externalPlayerLinks'
import { isFnosIframeHost, isFnosMobileApp, tryOpenInFnosNativePlayer } from '@/services/fnosHostPlayback'
import { invalidateCoverCrop } from '@/services/coverCropBatch'
import { chooseAndReplaceMovieImage } from '@/services/imageReplacement'
import { actorAvatarUrl, invalidateMovieImages, prefetchActorImageTickets, prefetchAssetImageTickets, useResolvedImageResource } from '@/services/imageResources'
import { clientCapabilities } from '@/services/clientPlatform'
import { formatBytes } from '@/utils/format'
import { scrollMainTo } from '@/utils/mainScroll'
import type { ActorRecommendation, AdvancedSearchFilters, FavoriteEntityType, ImageAsset, MovieDetail, NamedItem, OrganizerLaunchResult, OrganizerPreview, SafeDeletePreviewCommand, TagCategory, TagSuggestion, TaskItem, VideoSubtitleTrack } from '@/types/media'
import type { AiProviderStatus, RenameSettings } from '@/types/settings'
import type { MovieWallDisplaySettings } from '@/components/workspace/movieWallDisplay'

const RATING_TAG_NAMES = new Set(['一星', '二星', '三星', '四星', '五星'])
const RATING_TAG_BY_SCORE: Record<number, string> = { 1: '一星', 2: '二星', 3: '三星', 4: '四星', 5: '五星' }

const date = (value?: string) => value?.slice(0, 10) || '未知'
const formatDuration = (seconds: number) => {
  if (!seconds) return '未知'
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.round((seconds % 3600) / 60)
  return hours ? `${hours} 小时 ${minutes} 分钟` : `${minutes} 分钟`
}

function isUsableImageAsset(asset: ImageAsset): boolean {
  if (!asset.url) return false
  const status = (asset.validationStatus ?? '').trim().toLowerCase()
  return status !== 'missing' && status !== 'corrupt' && status !== 'unsupported'
}

function resolveHeroImageUrl(movie: MovieDetail | undefined, imageAssets: ImageAsset[], detailImageSource: MovieWallDisplaySettings['detailImageSource'] = 'fanart') {
  const usable = imageAssets.filter(isUsableImageAsset)
  const manualDetail = usable.find(asset => asset.type === 'Fanart' && asset.provider === 'ManualDisplay')?.url
    ?? usable.find(asset => asset.type === 'Preview' && asset.provider === 'ManualDisplay')?.url
  if (manualDetail) return manualDetail
  const fanart = usable.find(asset => asset.type === 'Fanart' && asset.primary)?.url
    ?? usable.find(asset => asset.type === 'Fanart')?.url
  const poster = usable.find(asset => asset.type === 'Poster' && asset.primary)?.url
    ?? usable.find(asset => asset.type === 'Poster')?.url
  const generatedCard = usable.find(asset => asset.type === 'GeneratedCard' && asset.provider === 'ManualDisplay')?.url
    ?? usable.find(asset => asset.type === 'GeneratedCard')?.url
  const screenshot = usable.find(asset => asset.type === 'Screenshot' && asset.primary)?.url
    ?? usable.find(asset => asset.type === 'Screenshot')?.url
  const thumbnail = usable.find(asset => asset.type === 'Thumbnail' && asset.primary)?.url
    ?? usable.find(asset => asset.type === 'Thumbnail')?.url
    ?? usable.find(asset => asset.type === 'Poster' && asset.thumbnailUrl)?.thumbnailUrl
  const landscape = usable.find(asset => ['Landscape', 'Banner'].includes(asset.type))?.url
  const preview = usable.find(asset => asset.type === 'Preview')?.url
  if (detailImageSource === 'poster') return poster ?? generatedCard ?? fanart ?? screenshot ?? landscape ?? preview ?? movie?.coverUrl
  if (detailImageSource === 'thumbnail') return thumbnail ?? screenshot ?? poster ?? generatedCard ?? fanart ?? landscape ?? preview ?? movie?.coverUrl
  return fanart ?? screenshot ?? landscape ?? preview ?? generatedCard ?? poster ?? movie?.coverUrl
}

type ActorAutocompleteOption = NamedItem & { isCreateOption?: boolean }

type MovieDetailCacheEntry = { movie: MovieDetail; imageAssets: ImageAsset[]; expiresAt: number }
const MOVIE_DETAIL_CACHE_TTL_MS = 30_000
const MOVIE_DETAIL_CACHE_MAX = 16
const movieDetailCache = new Map<number, MovieDetailCacheEntry>()

function readMovieDetailCache(movieId: number): MovieDetailCacheEntry | undefined {
  const entry = movieDetailCache.get(movieId)
  if (!entry) return undefined
  if (entry.expiresAt <= Date.now()) {
    movieDetailCache.delete(movieId)
    return undefined
  }
  movieDetailCache.delete(movieId)
  movieDetailCache.set(movieId, entry)
  return entry
}

function writeMovieDetailCache(movieId: number, movie: MovieDetail, imageAssets: ImageAsset[]) {
  movieDetailCache.delete(movieId)
  movieDetailCache.set(movieId, { movie, imageAssets, expiresAt: Date.now() + MOVIE_DETAIL_CACHE_TTL_MS })
  while (movieDetailCache.size > MOVIE_DETAIL_CACHE_MAX) {
    const oldest = movieDetailCache.keys().next().value
    if (oldest === undefined) break
    movieDetailCache.delete(oldest)
  }
}

function invalidateMovieDetailCache(movieId?: number) {
  if (movieId === undefined) movieDetailCache.clear()
  else movieDetailCache.delete(movieId)
}

if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  const clearDetailCache = () => invalidateMovieDetailCache()
  const invalidateSpecificMovieCache = (event: Event) => {
    const movieId = (event as CustomEvent<{ movieId?: number }>).detail?.movieId
    invalidateMovieDetailCache(typeof movieId === 'number' && Number.isFinite(movieId) ? movieId : undefined)
  }
  window.addEventListener(LMM_DATA_CHANGED_EVENT, clearDetailCache)
  window.addEventListener('lmm:deletion-changed', clearDetailCache)
  window.addEventListener('lmm:cover-display-updated', clearDetailCache)
  window.addEventListener('lmm:user-state-updated', clearDetailCache)
  window.addEventListener('lmm:invalidate-movie-cache', invalidateSpecificMovieCache)
}

type PlaybackFile = {
  id: number
  path?: string
  fileName: string
  extension?: string
  fileSize: number
  resolutionWidth?: number
  resolutionHeight?: number
  durationSeconds?: number
  primary: boolean
  existsState: string
  partIndex?: number
  edition?: string
  sourceType?: string
}

function playbackFileTooltip(file: PlaybackFile, isPlaying: boolean, isSuspectDup = false) {
  const durationLabel = file.durationSeconds && file.durationSeconds > 0
    ? `${Math.max(1, Math.round(file.durationSeconds / 60))} 分钟`
    : '未知'
  const resolutionLabel = file.resolutionWidth && file.resolutionHeight
    ? ` · 分辨率：${file.resolutionWidth}×${file.resolutionHeight}`
    : ''
  const visiblePath = file.path ? formatVisiblePath(file.path) : ''
  return <Box sx={{ whiteSpace: 'pre-line', lineHeight: 1.45, maxWidth: 420 }}>
    <Typography variant="caption" sx={{ display: 'block', fontWeight: 700 }}>{file.fileName}</Typography>
    {visiblePath && <Typography variant="caption" sx={{ display: 'block', opacity: .88, overflowWrap: 'anywhere' }}>{visiblePath}</Typography>}
    <Typography variant="caption" sx={{ display: 'block' }}>
      大小：{formatBytes(file.fileSize)} · 时长：{durationLabel}{resolutionLabel}
    </Typography>
    {isSuspectDup && <Typography variant="caption" sx={{ display: 'block', color: 'warning.light', fontWeight: 700 }}>⚠ 与同版本其他文件时长接近，疑似重复副本</Typography>}
    {isPlaying && <Typography variant="caption" sx={{ display: 'block', color: 'success.light', fontWeight: 700 }}>● 当前正在播放此文件</Typography>}
  </Box>
}

const stripStem = (fileName: string) => fileName.replace(/\.[^.]+$/, '')

function sliceCodeHeadTail(stem: string, movieCode?: string | null): string | null {
  const head = stem.split('+')[0].trim()
  if (!head || !movieCode?.trim()) return null
  const upper = movieCode.trim().toUpperCase()
  const fc2 = /^FC2-PPV-(\d+)$/i.exec(upper)
  let pattern: string
  if (fc2) {
    pattern = `(?<![A-Z0-9])FC(?:2)?[\\s._-]*(?:PPV[\\s._-]*)?0*${fc2[1]}(?!\\d)`
  } else {
    const segs = upper.match(/[A-Z]+|\d+/g)
    if (!segs || segs.length === 0) return null
    const parts = segs.map((seg, idx) => {
      const esc = seg.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
      return idx === segs.length - 1 && /^\d+$/.test(seg) ? `0*${esc}` : esc
    })
    const boundary = /^\d+$/.test(segs[segs.length - 1]) ? '(?!\\d)' : '(?![A-Z])'
    pattern = `(?<![A-Z0-9])${parts.join('[\\s._-]*')}${boundary}`
  }
  const m = new RegExp(pattern, 'i').exec(head)
  return m ? head.slice(m.index + m[0].length) : null
}

function hasSiblingLetterPartSet(files: PlaybackFile[], movieCode?: string | null): boolean {
  if (files.length < 2 || !movieCode?.trim()) return false
  let sawA = false
  let sawB = false
  for (const file of files) {
    let rem = sliceCodeHeadTail(stripStem(file.fileName), movieCode)
    if (rem === null) continue
    while (rem.length > 0) {
      const ed = /^[-_.\s]*(?:UC|CU|U)(?=$|[^A-Za-z0-9])/i.exec(rem)
      if (ed) { rem = rem.slice(ed[0].length); continue }
      const letter = /^[-_.]+([A-E])(?=$|[^A-Za-z0-9])/i.exec(rem)
      if (letter) {
        const ch = letter[1].toUpperCase()
        if (ch === 'A') sawA = true
        else if (ch === 'B') sawB = true
        break
      }
      const noise = /^[-_.\s]*(?:AI4K|UPSCALE|2160P|1080P|720P|480P|HDR|REMASTER|FHD|UHD|HD|SD|4KS|8K|4K|2K|1K|VR)/i.exec(rem)
      if (noise) { rem = rem.slice(noise[0].length); continue }
      break
    }
  }
  return sawA && sawB
}

const playbackPartNumber = (file: PlaybackFile, movieCode?: string | null, allowLetterParts = false) => {
  if (Number.isFinite(file.partIndex) && (file.partIndex ?? 0) > 0) return file.partIndex as number
  const stem = stripStem(file.fileName)
  let rem = sliceCodeHeadTail(stem, movieCode)
  if (rem !== null) {
    while (rem.length > 0) {
      const uc = /^[-_.\s]*(?:UC|CU|U)(?=$|[^A-Za-z0-9])/i.exec(rem)
      if (uc) { rem = rem.slice(uc[0].length); continue }
      if (allowLetterParts) {
        const letter = /^[-_.]+([A-E])(?=$|[^A-Za-z0-9])/i.exec(rem)
        if (letter) return letter[1].toUpperCase().charCodeAt(0) - 64
      } else {
        const c = /^[-_.\s]*C(?=$|[^A-Za-z0-9])/i.exec(rem)
        if (c) { rem = rem.slice(c[0].length); continue }
      }
      const kw = /^[-_.\s]*(?:part|cd|disc|disk)[-_\s.]*(0?[1-9]|[1-9]\d)(?=$|[^A-Za-z0-9])/i.exec(rem)
      if (kw) return Number(kw[1])
      const num = /^[-_.]+(?!(?:19\d{2}|20\d{2}|480|720|1080|1440|2160)(?=$|[^A-Za-z0-9]))(0?[1-9])(?=$|[^A-Za-z0-9])(?!-\d{1,2}(?:$|[^0-9]))/i.exec(rem)
      if (num) return Number(num[1])
      const noise = /^[-_.\s]*(?:AI4K|UPSCALE|2160P|1080P|720P|480P|HDR|REMASTER|FHD|UHD|HD|SD|4KS|8K|4K|2K|1K|VR)/i.exec(rem)
      if (noise) { rem = rem.slice(noise[0].length); continue }
      break
    }
  }
  const value = /(?:[-_\s](?:part|cd|disc|disk)|[-_\s]?分集)[-_\s]*(0?[1-9]|[1-9]\d)(?:$|\s*\+)/i.exec(stem)?.[1]
  return value ? Number(value) : 0
}

function playbackEditionKey(file: PlaybackFile) {
  const ed = (file.edition || '').trim()
  if (ed.includes('无码')) return 'uncensored'
  if (ed.includes('AI-破解') || ed.includes('破解')) return 'cracked'
  if (ed.includes('有码')) return 'censored'
  return 'other'
}

function hasNearDuplicateDurations(files: PlaybackFile[], movieDurationSeconds?: number | null) {
  if (files.every(f => (f.durationSeconds ?? 0) > 0) && (movieDurationSeconds ?? 0) >= 600) {
    const sum = files.reduce((acc, f) => acc + (f.durationSeconds ?? 0), 0)
    if (Math.abs(sum - movieDurationSeconds!) / movieDurationSeconds! <= 0.15) return false
  }
  for (let i = 0; i < files.length; i++) {
    const da = files[i].durationSeconds ?? 0
    if (da < 600) continue
    for (let j = i + 1; j < files.length; j++) {
      const db = files[j].durationSeconds ?? 0
      if (db < 600) continue
      const diff = Math.abs(da - db)
      if (diff <= 15 || diff / Math.max(da, db) <= 0.02) return true
    }
  }
  return false
}

function buildPlaybackLabelMap(files: PlaybackFile[], movieCode?: string | null, movieDurationSeconds?: number | null) {
  const result = new Map<number, { label: string; isSuspectDup: boolean; partNumber: number }>()
  if (files.length === 0) return result
  const allowLetterParts = hasSiblingLetterPartSet(files, movieCode)
  const groups = new Map<string, PlaybackFile[]>()
  for (const file of files) {
    const key = playbackEditionKey(file)
    const bucket = groups.get(key)
    if (bucket) bucket.push(file)
    else groups.set(key, [file])
  }
  const hasMixed = groups.size >= 2
  for (const [, groupFiles] of groups) {
    const parts = groupFiles.map(file => playbackPartNumber(file, movieCode, allowLetterParts))
    const isNearDup = groupFiles.length > 1 && hasNearDuplicateDurations(groupFiles, movieDurationSeconds)
    const isValidMultiPart = groupFiles.length > 1
      && !isNearDup
      && parts.every(p => p > 0)
      && new Set(parts).size === groupFiles.length
    groupFiles.forEach((file, idx) => {
      const part = parts[idx]
      const edition = file.edition?.trim() || (file.primary ? '原版' : (hasMixed ? '其他版本' : '标准版'))
      const source = file.sourceType === 'RemoteCloud' ? '远程' : file.sourceType === 'RemoteMount' ? '挂载' : ''
      const base = source
        ? (file.primary ? `主 · ${source} · ${edition}` : `${source} · ${edition}`)
        : (file.primary ? `主 · ${edition}` : edition)
      let label = base
      if (isValidMultiPart && part > 0) {
        label = `${base} · 第 ${part} 段`
      } else if (groupFiles.length > 1 && (!file.primary || idx > 0)) {
        label = `${base} · 文件 ${idx + 1}`
      }
      result.set(file.id, { label, isSuspectDup: isNearDup, partNumber: isValidMultiPart ? part : 0 })
    })
  }
  return result
}

function playbackFileName(file: PlaybackFile) {
  return file.fileName || file.extension || '未命名文件'
}

function horizontalWheel(event: WheelEvent<HTMLElement>) {
  event.stopPropagation()
  if (Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return
  event.currentTarget.scrollLeft += event.deltaY
}

const horizontalScrollSx = {
  scrollbarWidth: 'none',
  msOverflowStyle: 'none',
  overscrollBehaviorX: 'contain',
  overscrollBehaviorY: 'none',
  '&::-webkit-scrollbar': { display: 'none' },
}

function DetailActorRail({ actors, onOpen, onEdit, onToggleFavorite, onContextMenu }: {
  actors: NamedItem[]
  onOpen: (actorId: number) => void
  onEdit?: () => void
  onToggleFavorite?: (actor: NamedItem) => void
  onContextMenu?: (event: ReactMouseEvent<HTMLElement>, actor: NamedItem) => void
}) {
  return <Box onWheel={horizontalWheel} sx={{ display: 'flex', gap: { xs: 1.25, md: 2 }, overflowX: 'auto', pb: .25, pt: 0.4, alignItems: 'flex-start', ...horizontalScrollSx }}>
    {actors.length ? actors.map(actor => <Box key={actor.id} sx={{
      position: 'relative',
      flex: { xs: '0 0 64px', md: '0 0 84px' },
      minWidth: 0,
      '&:hover .actor-fav-btn, &:focus-within .actor-fav-btn': {
        opacity: 1,
        pointerEvents: 'auto',
      },
    }}>
      <Tooltip title={actor.name} enterDelay={300}>
        <Box
          onClick={() => onOpen(actor.id)}
          onContextMenu={onContextMenu ? (event) => onContextMenu(event, actor) : undefined}
          sx={{
            textAlign: 'center',
            cursor: 'pointer',
            color: actor.isFavorite ? 'warning.main' : 'primary.main',
            '&:hover': { color: actor.isFavorite ? 'warning.light' : 'primary.light' },
          }}
        >
          <ResourceAvatar
            src={actorAvatarUrl(actor.id)}
            alt={actor.name}
            sx={{
              width: { xs: 44, md: 64 },
              height: { xs: 44, md: 64 },
              mx: 'auto',
              mb: { xs: .4, md: .75 },
              bgcolor: 'action.hover',
              color: 'text.secondary',
              border: actor.isFavorite ? '1.5px solid' : 1,
              borderColor: actor.isFavorite ? 'warning.main' : 'divider',
            }}
          >
            {actor.name.slice(0, 1)}
          </ResourceAvatar>
          <Typography variant="body2" noWrap sx={{ fontWeight: { xs: 700, md: 750 } }}>{actor.name}</Typography>
        </Box>
      </Tooltip>
      {onToggleFavorite && (
        <Tooltip title={actor.isFavorite ? '取消收藏演员' : '收藏演员'} enterDelay={250}>
          <IconButton
            className="actor-fav-btn"
            size="small"
            aria-label={actor.isFavorite ? `取消收藏${actor.name}` : `收藏${actor.name}`}
            onClick={(event) => {
              event.stopPropagation()
              onToggleFavorite(actor)
            }}
            sx={theme => ({
              position: 'absolute',
              top: -2,
              right: { xs: 2, md: 6 },
              zIndex: 1,
              width: 22,
              height: 22,
              p: 0,
              bgcolor: 'background.paper',
              border: 1,
              borderColor: actor.isFavorite ? 'warning.main' : 'divider',
              color: actor.isFavorite ? 'warning.main' : 'text.secondary',
              boxShadow: 1,
              opacity: actor.isFavorite ? 1 : { xs: 0.72, md: 0 },
              pointerEvents: actor.isFavorite ? 'auto' : { xs: 'auto', md: 'none' },
              transition: theme.transitions.create(['opacity', 'border-color', 'color'], { duration: theme.transitions.duration.shortest }),
              '&:hover': { opacity: 1, pointerEvents: 'auto', color: 'warning.main', borderColor: 'warning.main', bgcolor: 'background.paper' },
            })}
          >
            {actor.isFavorite ? <StarRoundedIcon sx={{ fontSize: 15 }}/> : <StarBorderRoundedIcon sx={{ fontSize: 15 }}/>}
          </IconButton>
        </Tooltip>
      )}
    </Box>) : <Typography variant="body2" color="text.secondary" sx={{ alignSelf: 'center' }}>暂无演员信息</Typography>}
    {onEdit && (
      <Tooltip title="编辑演员">
        <Box
          component="button"
          type="button"
          onClick={onEdit}
          sx={{
            flex: '0 0 64px',
            appearance: 'none',
            border: 0,
            bgcolor: 'transparent',
            p: 0,
            textAlign: 'center',
            cursor: 'pointer',
            color: 'primary.main',
            font: 'inherit',
            '&:hover .actor-edit-circle': {
              bgcolor: 'action.selected',
              borderColor: 'primary.main',
            },
          }}
        >
          <Box
            className="actor-edit-circle"
            sx={{
              width: 64,
              height: 64,
              mx: 'auto',
              mb: .75,
              borderRadius: '50%',
              border: '1px dashed',
              borderColor: 'divider',
              bgcolor: 'action.hover',
              display: 'grid',
              placeItems: 'center',
              transition: theme => theme.transitions.create(['background-color', 'border-color'], { duration: theme.transitions.duration.shortest }),
            }}
          >
            <EditRoundedIcon fontSize="small"/>
          </Box>
          <Typography variant="caption" sx={{ display: 'block', fontWeight: 750 }}>编辑</Typography>
        </Box>
      </Tooltip>
    )}
  </Box>
}

function DetailImageRail({ imageTab, stillsCount, screenshotsCount, gifsCount, displayedImages, activeImageUrl, defaultHeroUrl, onImageTabChange, onUploadForTab, onSelect, onOpenViewer, onScreenshotContextMenu, onSetScreenshotTarget, busy }: {
  imageTab: 'stills' | 'screenshots' | 'gifs'
  stillsCount: number
  screenshotsCount: number
  gifsCount: number
  displayedImages: ImageAsset[]
  activeImageUrl?: string
  defaultHeroUrl?: string
  onImageTabChange: (_: unknown, value: 'stills' | 'screenshots' | 'gifs' | null) => void
  onUploadForTab?: (tab: 'stills' | 'screenshots' | 'gifs') => void
  onSelect: (asset: ImageAsset) => void
  onOpenViewer: (index: number) => void
  onScreenshotContextMenu?: (event: ReactMouseEvent<HTMLElement>, asset: ImageAsset) => void
  onSetScreenshotTarget?: (asset: ImageAsset, target: 'wall' | 'detail' | 'both') => void
  busy?: boolean
}) {
  const railRef = useRef<HTMLDivElement | null>(null)
  const trackRef = useRef<HTMLDivElement | null>(null)
  const [scrollMetrics, setScrollMetrics] = useState({ canScroll: false, thumbPercent: 100, thumbLeftPercent: 0 })
  const [draggingScroll, setDraggingScroll] = useState(false)
  const [failedTiles, setFailedTiles] = useState<Record<string, boolean>>({})

  useEffect(() => {
    const active = railRef.current?.querySelector<HTMLElement>('[data-active-thumb="true"]')
    active?.scrollIntoView({ behavior: 'smooth', block: 'nearest', inline: 'nearest' })
  }, [activeImageUrl, imageTab])

  useEffect(() => {
    const rail = railRef.current
    if (!rail) return
    const syncScroll = () => {
      const maxScroll = rail.scrollWidth - rail.clientWidth
      if (maxScroll <= 2 || rail.scrollWidth <= 0) {
        setScrollMetrics(prev => prev.canScroll ? { canScroll: false, thumbPercent: 100, thumbLeftPercent: 0 } : prev)
        return
      }
      const thumbPercent = Math.max(12, Math.min(100, (rail.clientWidth / rail.scrollWidth) * 100))
      const thumbLeftPercent = (rail.scrollLeft / maxScroll) * (100 - thumbPercent)
      setScrollMetrics({ canScroll: true, thumbPercent, thumbLeftPercent })
    }
    syncScroll()
    rail.addEventListener('scroll', syncScroll, { passive: true })
    const observer = typeof ResizeObserver === 'function' ? new ResizeObserver(syncScroll) : undefined
    observer?.observe(rail)
    return () => {
      rail.removeEventListener('scroll', syncScroll)
      observer?.disconnect()
    }
  }, [displayedImages.length, imageTab])

  const handleTrackPointerDown = (event: ReactPointerEvent<HTMLDivElement>) => {
    const rail = railRef.current
    const track = trackRef.current
    if (!rail || !track) return
    const maxScroll = rail.scrollWidth - rail.clientWidth
    if (maxScroll <= 2) return
    event.preventDefault()
    const trackRect = track.getBoundingClientRect()
    const thumbWidth = Math.max(36, (scrollMetrics.thumbPercent / 100) * trackRect.width)
    const currentThumbLeft = (scrollMetrics.thumbLeftPercent / 100) * trackRect.width
    const clickX = event.clientX - trackRect.left
    const insideThumb = clickX >= currentThumbLeft && clickX <= currentThumbLeft + thumbWidth
    const grabOffset = insideThumb ? clickX - currentThumbLeft : thumbWidth / 2
    const applyClientX = (clientX: number) => {
      const movable = Math.max(1, trackRect.width - thumbWidth)
      const leftPx = Math.max(0, Math.min(movable, clientX - trackRect.left - grabOffset))
      rail.scrollLeft = (leftPx / movable) * maxScroll
    }
    if (!insideThumb) applyClientX(event.clientX)
    setDraggingScroll(true)
    track.setPointerCapture(event.pointerId)
    const onMove = (ev: PointerEvent) => applyClientX(ev.clientX)
    const onUp = () => {
      setDraggingScroll(false)
      track.removeEventListener('pointermove', onMove)
      track.removeEventListener('pointerup', onUp)
      track.removeEventListener('pointercancel', onUp)
    }
    track.addEventListener('pointermove', onMove)
    track.addEventListener('pointerup', onUp)
    track.addEventListener('pointercancel', onUp)
  }

  return <Box>
    <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', mb: .5, flexWrap: 'wrap' }}>
      <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
        <ToggleButtonGroup
          exclusive
          size="small"
          value={imageTab}
          onChange={onImageTabChange}
          sx={{
            alignSelf: 'flex-start',
            '& .MuiToggleButton-root': {
              minHeight: { xs: 26, md: 31 },
              minWidth: { xs: 74, md: 96 },
              px: { xs: 1.25, md: 2 },
              py: 0.25,
              fontWeight: 600,
              whiteSpace: 'nowrap',
              '&.Mui-selected': {
                bgcolor: 'primary.main',
                color: 'primary.contrastText',
                borderColor: 'primary.main',
                '&:hover': {
                  bgcolor: 'primary.dark',
                },
              },
            },
          }}
        >
          <ToggleButton value="stills">{`剧照 (${stillsCount})`}</ToggleButton>
          <ToggleButton value="screenshots">{`截图 (${screenshotsCount})`}</ToggleButton>
          <ToggleButton value="gifs">{`GIF (${gifsCount})`}</ToggleButton>
        </ToggleButtonGroup>
      </Stack>
      {(imageTab === 'screenshots' || imageTab === 'stills' || imageTab === 'gifs') && displayedImages.length > 0 && (
        <Typography variant="caption" color="text.secondary" sx={{ display: { xs: 'none', md: 'block' } }}>
          {imageTab === 'screenshots'
            ? '悬停或右键截图可设为封面或删除'
            : imageTab === 'stills'
              ? '悬停或右键剧照可设为封面或删除'
              : '双击可放大播放，右键可删除 GIF'}
        </Typography>
      )}
    </Stack>
    <Box ref={railRef} onWheel={horizontalWheel} sx={{ display: 'flex', gap: { xs: 1, md: 1.25 }, overflowX: 'auto', pb: 0, minHeight: { xs: 82, md: 180 }, ...horizontalScrollSx }}>
      {displayedImages.length ? displayedImages.map((asset, index) => {
        const isActive = Boolean(activeImageUrl && asset.url === activeImageUrl)
        const isPinnedUserShot = asset.type === 'Screenshot' && (asset.locked || asset.ownership === 'User')
        const isDefaultHeroThumb = imageTab === 'stills' && index === 0 && Boolean(defaultHeroUrl && asset.url === defaultHeroUrl)
        const tileKey = `${asset.type}-${asset.id}-${asset.url ?? ''}`
        const tileFailed = Boolean(failedTiles[tileKey])
        return <Box
          key={tileKey}
          data-active-thumb={isActive ? 'true' : undefined}
          onClick={() => onSelect(asset)}
          onDoubleClick={() => onOpenViewer(index)}
          onContextMenu={(event) => {
            if (asset.type === 'Screenshot' || asset.type === 'Preview' || asset.type === 'ExtraPic' || asset.type === 'GIF') {
              onScreenshotContextMenu?.(event, asset)
            }
          }}
          sx={{
            position: 'relative',
            flex: { xs: '0 0 124px', md: '0 0 189px' },
            height: { xs: 78, md: 180 },
            bgcolor: 'background.default',
            border: 1,
            borderColor: isActive ? 'primary.main' : isPinnedUserShot ? 'warning.main' : 'divider',
            borderRadius: 1,
            overflow: 'hidden',
            cursor: 'pointer',
            ...(!isActive ? { '&:hover': { borderColor: 'primary.light' } } : {
              '&::after': {
                content: '""',
                position: 'absolute',
                inset: 0,
                borderRadius: 'inherit',
                border: '3px solid',
                borderColor: 'primary.main',
                boxShadow: (theme) => `inset 0 0 0 2px ${alpha(theme.palette.common.white, 0.85)}`,
                pointerEvents: 'none',
                zIndex: 2,
              },
            }),
            '&:hover .shot-cover-actions, &:focus-within .shot-cover-actions': { opacity: 1 },
          }}
        >
        <SmartImage
          src={asset.thumbnailUrl || asset.url}
          alt={asset.type}
          bgcolor="background.default"
          onError={() => setFailedTiles(current => current[tileKey] ? current : { ...current, [tileKey]: true })}
          onLoad={() => setFailedTiles(current => {
            if (!current[tileKey]) return current
            const next = { ...current }
            delete next[tileKey]
            return next
          })}
        />
        {tileFailed && (
          <Box
            sx={{
              position: 'absolute',
              inset: 0,
              zIndex: 2,
              display: 'flex',
              flexDirection: 'column',
              alignItems: 'center',
              justifyContent: 'center',
              gap: 0.4,
              bgcolor: 'action.hover',
              color: 'text.secondary',
              pointerEvents: 'none',
            }}
          >
            <BrokenImageRoundedIcon sx={{ fontSize: { xs: 20, md: 26 } }}/>
            <Typography variant="caption" sx={{ fontWeight: 700, fontSize: { xs: '0.66rem', md: '0.74rem' } }}>图片损坏</Typography>
          </Box>
        )}
        {isDefaultHeroThumb && !isPinnedUserShot && (
          <Box
            component="span"
            className="cover-role-badge"
            sx={{
              position: 'absolute',
              top: 6,
              left: 6,
              zIndex: 3,
              px: 0.75,
              py: 0.2,
              borderRadius: 999,
              bgcolor: 'rgba(10, 14, 22, 0.74)',
              color: '#fff',
              fontSize: '0.68rem',
              fontWeight: 750,
              lineHeight: 1.3,
              pointerEvents: 'none',
            }}
          >
            封面
          </Box>
        )}
        {isPinnedUserShot && (
          <Box
            sx={{
              position: 'absolute',
              top: 6,
              left: 6,
              zIndex: 3,
              px: 0.7,
              py: 0.2,
              borderRadius: 1,
              bgcolor: 'rgba(217, 119, 6, 0.9)',
              color: '#fff',
              fontSize: '0.68rem',
              fontWeight: 750,
              lineHeight: 1.25,
              pointerEvents: 'none',
            }}
          >
            置顶锁定
          </Box>
        )}
        {isActive && (
          <Box
            aria-label="当前展示"
            sx={{
              position: 'absolute',
              top: 6,
              right: 6,
              zIndex: 3,
              width: 22,
              height: 22,
              borderRadius: '50%',
              bgcolor: 'primary.main',
              color: 'primary.contrastText',
              display: 'grid',
              placeItems: 'center',
              boxShadow: 2,
              pointerEvents: 'none',
            }}
          >
            <CheckRoundedIcon sx={{ fontSize: 14 }}/>
          </Box>
        )}
        {(asset.type === 'Screenshot' || asset.type === 'Preview' || asset.type === 'ExtraPic') && onSetScreenshotTarget && (
          <Stack
            className="shot-cover-actions"
            direction="row"
            spacing={0.5}
            onClick={(event) => event.stopPropagation()}
            sx={{
              display: { xs: 'none', md: 'flex' },
              position: 'absolute',
              left: 0,
              right: 0,
              bottom: 0,
              p: 0.5,
              justifyContent: 'center',
              background: 'linear-gradient(transparent, rgba(0,0,0,0.78))',
              opacity: 0,
              transition: 'opacity .15s ease',
            }}
          >
            <Button size="small" variant="contained" disabled={busy} onClick={() => onSetScreenshotTarget(asset, 'wall')} sx={{ minWidth: 0, px: 0.8, py: 0.2, fontSize: '0.7rem', lineHeight: 1.4 }}>影片墙</Button>
            <Button size="small" variant="contained" color="secondary" disabled={busy} onClick={() => onSetScreenshotTarget(asset, 'detail')} sx={{ minWidth: 0, px: 0.8, py: 0.2, fontSize: '0.7rem', lineHeight: 1.4 }}>详情图</Button>
          </Stack>
        )}
      </Box>
      }) : (!onUploadForTab ? (
        <Box sx={{ flex: 1, minWidth: 0, minHeight: { xs: 78, md: 180 }, display: 'grid', placeItems: 'center', border: 1, borderColor: 'divider', borderRadius: 1, bgcolor: 'action.hover' }}>
          <Typography color="text.secondary">{imageTab === 'stills' ? '暂无剧照' : imageTab === 'screenshots' ? '暂无截图' : '暂无 GIF'}</Typography>
        </Box>
      ) : null)}
      {onUploadForTab && (
        <Tooltip title={imageTab === 'stills' ? '上传剧照' : imageTab === 'screenshots' ? '上传截图' : '上传 GIF'} placement="top" arrow>
          <ButtonBase
            disabled={busy}
            aria-label={imageTab === 'stills' ? '上传剧照' : imageTab === 'screenshots' ? '上传截图' : '上传 GIF'}
            onClick={() => onUploadForTab(imageTab)}
            sx={{
              flex: { xs: '0 0 92px', md: '0 0 132px' },
              height: { xs: 78, md: 180 },
              border: '1.5px dashed',
              borderColor: 'divider',
              borderRadius: 1,
              bgcolor: 'action.hover',
              color: 'text.secondary',
              display: 'flex',
              flexDirection: 'column',
              alignItems: 'center',
              justifyContent: 'center',
              gap: 0.5,
              transition: 'border-color .15s ease, color .15s ease, background-color .15s ease',
              '&:hover': { borderColor: 'primary.main', color: 'primary.main', bgcolor: (theme) => alpha(theme.palette.primary.main, 0.08) },
              '&.Mui-disabled': { opacity: 0.5 },
            }}
          >
            <AddRoundedIcon sx={{ fontSize: { xs: 24, md: 30 } }}/>
            <Typography variant="caption" sx={{ fontWeight: 700, fontSize: { xs: '0.68rem', md: '0.75rem' } }}>
              {imageTab === 'stills' ? '上传剧照' : imageTab === 'screenshots' ? '上传截图' : '上传 GIF'}
            </Typography>
          </ButtonBase>
        </Tooltip>
      )}
    </Box>
    {scrollMetrics.canScroll && (
      <Box
        ref={trackRef}
        data-testid="detail-image-rail-scrollbar"
        onPointerDown={handleTrackPointerDown}
        sx={{
          mt: 0.75,
          height: 14,
          display: 'flex',
          alignItems: 'center',
          cursor: draggingScroll ? 'grabbing' : 'pointer',
          touchAction: 'none',
          '&:hover .detail-rail-thumb': {
            bgcolor: 'primary.main',
          },
        }}
      >
        <Box
          sx={{
            position: 'relative',
            width: '100%',
            height: 6,
            borderRadius: 999,
            bgcolor: (theme) => alpha(theme.palette.text.primary, theme.palette.mode === 'dark' ? 0.14 : 0.1),
            overflow: 'hidden',
          }}
        >
          <Box
            className="detail-rail-thumb"
            sx={{
              position: 'absolute',
              top: 0,
              bottom: 0,
              left: `${scrollMetrics.thumbLeftPercent}%`,
              width: `${scrollMetrics.thumbPercent}%`,
              minWidth: 36,
              borderRadius: 999,
              bgcolor: draggingScroll
                ? 'primary.main'
                : (theme) => alpha(theme.palette.text.primary, theme.palette.mode === 'dark' ? 0.36 : 0.28),
              transition: draggingScroll ? 'background-color .12s ease' : 'background-color .15s ease',
            }}
          />
        </Box>
      </Box>
    )}
  </Box>
}

function SectionTitle({ icon, title }: { icon: ReactNode; title: string }) {
  return <Stack direction="row" spacing={.75} sx={{ alignItems: 'center', mb: .75 }}>
    <Box sx={{ color: 'primary.main', display: 'flex' }}>{icon}</Box>
    <Typography variant="subtitle1" sx={{ fontWeight: 850, lineHeight: 1.2 }}>{title}</Typography>
  </Stack>
}

function LinkText({ children, title, onClick, onContextMenu, highlighted, startIcon }: {
  children: ReactNode
  title?: string
  onClick: () => void
  onContextMenu?: (event: ReactMouseEvent<HTMLElement>) => void
  highlighted?: boolean
  startIcon?: ReactNode
}) {
  const tooltipText = title ?? (typeof children === 'string' ? children : '')
  const button = <Typography component="button" type="button" onClick={onClick} onContextMenu={onContextMenu} sx={theme => ({
    appearance: 'none',
    border: 1,
    borderColor: highlighted ? 'warning.main' : 'divider',
    borderRadius: 1,
    bgcolor: highlighted ? alpha(theme.palette.warning.main, 0.1) : 'action.hover',
    color: highlighted ? 'text.primary' : 'primary.main',
    cursor: 'pointer',
    font: 'inherit',
    fontWeight: 750,
    lineHeight: 1.35,
    display: startIcon ? 'inline-flex' : 'inline-block',
    alignItems: 'center',
    gap: 0.4,
    verticalAlign: 'middle',
    maxWidth: 'min(100%, 220px)',
    whiteSpace: 'nowrap',
    overflow: 'hidden',
    textOverflow: 'ellipsis',
    px: 1,
    py: .35,
    textAlign: 'left',
    transition: theme.transitions.create(['background-color', 'border-color', 'color'], { duration: theme.transitions.duration.shortest }),
    '&:hover': {
      bgcolor: highlighted ? alpha(theme.palette.warning.main, 0.16) : 'action.selected',
      borderColor: highlighted ? 'warning.main' : 'primary.main',
      color: highlighted ? 'text.primary' : 'primary.light',
    },
  })}>
    {startIcon}
    <Box component="span" sx={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{children}</Box>
  </Typography>
  return tooltipText ? <Tooltip title={tooltipText} enterDelay={300}>{button}</Tooltip> : button
}

function DetailField({ label, children, compact = false, noBorder = false }: { label: string; children: ReactNode; compact?: boolean; noBorder?: boolean }) {
  return <Box sx={{
    display: 'grid',
    gridTemplateColumns: compact
      ? { xs: '76px minmax(0,1fr)', sm: '60px minmax(0,1fr)' }
      : { xs: '76px minmax(0,1fr)', sm: '80px minmax(0,1fr)' },
    columnGap: compact ? { xs: 1.5, sm: 1 } : 1.5,
    alignItems: 'start',
    py: .5,
    borderBottom: noBorder ? 0 : 1,
    borderColor: 'divider',
  }}>
    <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 800, lineHeight: 1.7 }}>{label}</Typography>
    <Box sx={{ minHeight: 24, minWidth: 0 }}>{children}</Box>
  </Box>
}

function DetailFieldPair({ leftLabel, left, rightLabel, right }: { leftLabel: string; left: ReactNode; rightLabel: string; right: ReactNode }) {
  return <Box sx={{
    display: 'grid',
    gridTemplateColumns: { xs: '1fr', sm: 'minmax(0,1fr) minmax(0,1fr)' },
    columnGap: 2,
    borderBottomStyle: 'solid',
    borderBottomWidth: { xs: 0, sm: 1 },
    borderBottomColor: 'divider',
  }}>
    <Box sx={{ borderBottomStyle: 'solid', borderBottomWidth: { xs: 1, sm: 0 }, borderBottomColor: 'divider' }}>
      <DetailField label={leftLabel} noBorder>{left}</DetailField>
    </Box>
    <Box sx={{ borderBottomStyle: 'solid', borderBottomWidth: { xs: 1, sm: 0 }, borderBottomColor: 'divider' }}>
      <DetailField label={rightLabel} compact noBorder>{right}</DetailField>
    </Box>
  </Box>
}

function SourceLink({ value, onOpen }: { value?: string; onOpen: (value: string) => void }) {
  if (!value) return <Typography variant="body2" color="text.disabled">暂无</Typography>
  return <Typography
    component="button"
    type="button"
    onClick={() => onOpen(value)}
    variant="body2"
    color="primary"
    sx={{
      appearance: 'none',
      border: 0,
      bgcolor: 'transparent',
      cursor: 'pointer',
      display: 'inline-block',
      lineHeight: 1.7,
      maxWidth: '100%',
      overflowWrap: 'anywhere',
      p: 0,
      textAlign: 'left',
      textDecoration: 'none',
      '&:hover': { textDecoration: 'underline' },
    }}
  >
    {value}
  </Typography>
}

function InlineEntityList({ items, empty = '暂无', onOpen, trailing, maxVisible, resetKey, onToggleFavorite, onItemContextMenu, touchFavoriteMode }: {
  items: NamedItem[]
  empty?: string
  onOpen: (item: NamedItem) => void
  trailing?: ReactNode
  maxVisible?: number
  resetKey?: string | number
  onToggleFavorite?: (item: NamedItem) => void
  onItemContextMenu?: (event: ReactMouseEvent<HTMLElement>, item: NamedItem) => void
  touchFavoriteMode?: boolean
}) {
  const [expanded, setExpanded] = useState(false)
  useEffect(() => { setExpanded(false) }, [resetKey])

  const seen = new Set<number>()
  const readable = (items ?? []).filter((item) => {
    if (!item.name || item.name.includes('\uFFFD') || seen.has(item.id)) return false
    seen.add(item.id)
    return true
  })
  if (!readable.length && !trailing) return <Typography variant="body2" color="text.disabled">{empty}</Typography>
  const hasHidden = Boolean(maxVisible && readable.length > maxVisible)
  const displayed = hasHidden && !expanded ? readable.slice(0, maxVisible) : readable
  return <Stack direction="row" spacing={.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
    {displayed.map((item) => <Box key={item.id} sx={{
      position: 'relative',
      display: 'inline-flex',
      alignItems: 'center',
      maxWidth: '100%',
      '&:hover .inline-fav-btn, &:focus-within .inline-fav-btn': {
        opacity: 1,
        pointerEvents: 'auto',
      },
    }}>
      <LinkText
        title={item.name}
        highlighted={Boolean(onToggleFavorite && item.isFavorite)}
        startIcon={onToggleFavorite && item.isFavorite ? <StarRoundedIcon sx={{ fontSize: 14, color: 'warning.main', flexShrink: 0 }}/> : undefined}
        onClick={() => onOpen(item)}
        onContextMenu={onItemContextMenu ? (event) => onItemContextMenu(event, item) : undefined}
      >
        {item.name}
      </LinkText>
      {onToggleFavorite && (touchFavoriteMode ? (
        <Tooltip title={item.isFavorite ? '取消收藏' : '加入收藏'}>
          <IconButton
            size="small"
            aria-label={item.isFavorite ? `取消收藏${item.name}` : `收藏${item.name}`}
            onClick={(event) => {
              event.stopPropagation()
              onToggleFavorite(item)
            }}
            sx={{
              ml: 0.25,
              width: 24,
              height: 24,
              p: 0,
              border: 1,
              borderColor: item.isFavorite ? 'warning.main' : 'divider',
              color: item.isFavorite ? 'warning.main' : 'text.secondary',
              bgcolor: 'background.paper',
            }}
          >
            {item.isFavorite ? <StarRoundedIcon sx={{ fontSize: 15 }}/> : <StarBorderRoundedIcon sx={{ fontSize: 15 }}/>}
          </IconButton>
        </Tooltip>
      ) : (
        <Tooltip title={item.isFavorite ? '取消收藏' : '加入收藏'} enterDelay={250}>
          <IconButton
            className="inline-fav-btn"
            size="small"
            aria-label={item.isFavorite ? `取消收藏${item.name}` : `收藏${item.name}`}
            onClick={(event) => {
              event.stopPropagation()
              onToggleFavorite(item)
            }}
            sx={theme => ({
              position: 'absolute',
              top: -8,
              right: -8,
              zIndex: 2,
              width: 20,
              height: 20,
              p: 0,
              bgcolor: 'background.paper',
              border: 1,
              borderColor: item.isFavorite ? 'warning.main' : 'divider',
              color: item.isFavorite ? 'warning.main' : 'text.secondary',
              boxShadow: 1,
              opacity: 0,
              pointerEvents: 'none',
              transition: theme.transitions.create(['opacity', 'border-color', 'color'], { duration: theme.transitions.duration.shortest }),
              '&:hover': { opacity: 1, pointerEvents: 'auto', color: 'warning.main', borderColor: 'warning.main', bgcolor: 'background.paper' },
            })}
          >
            {item.isFavorite ? <StarRoundedIcon sx={{ fontSize: 13 }}/> : <StarBorderRoundedIcon sx={{ fontSize: 13 }}/>}
          </IconButton>
        </Tooltip>
      ))}
    </Box>)}
    {hasHidden && (
      <Tooltip title={expanded ? '收起列表' : `展开全部 ${readable.length} 项`}>
        <Chip
          clickable
          size="small"
          color="primary"
          variant="outlined"
          label={expanded ? '收起' : `+${readable.length - (maxVisible ?? 0)} 展开`}
          onClick={() => setExpanded(value => !value)}
          sx={{ fontWeight: 700, height: 26 }}
        />
      </Tooltip>
    )}
    {trailing}
  </Stack>
}

export default function MovieDetailPage() {
  const capabilities = clientCapabilities()
  const { isMobile } = useMobileLayout()
  const { id } = useParams()
  const navigate = useNavigate()
  const location = useLocation()
  const locationState = location.state as { context?: { source?: string; filters?: AdvancedSearchFilters; search?: string; sort?: string }; openMetadataEditor?: boolean } | null
  const context = locationState?.context
  const [metadataEditorOpen, setMetadataEditorOpen] = useState(Boolean(locationState?.openMetadataEditor))
  const keepMetadataEditorOpenRef = useRef(false)

  const [movie, setMovie] = useState<MovieDetail>()
  const [imageAssets, setImageAssets] = useState<ImageAsset[]>([])
  const [neighbors, setNeighbors] = useState<{ previousId?: number; nextId?: number }>({})
  const [shortcutsEnabled, setShortcutsEnabled] = useState(true)
  const [detailImageSource, setDetailImageSource] = useState<MovieWallDisplaySettings['detailImageSource']>('fanart')
  const [syncMenuAnchor, setSyncMenuAnchor] = useState<HTMLElement | null>(null)
  const [webPlayerMenuAnchor, setWebPlayerMenuAnchor] = useState<HTMLElement | null>(null)
  const [mobileMoreAnchor, setMobileMoreAnchor] = useState<HTMLElement | null>(null)
  const [detailMoreAnchor, setDetailMoreAnchor] = useState<HTMLElement | null>(null)
  const [mobileInfoOpen, setMobileInfoOpen] = useState(false)
  const [mobileEntityFavMode, setMobileEntityFavMode] = useState(false)
  const [entityCtxMenu, setEntityCtxMenu] = useState<{ mouseX: number; mouseY: number; entityType: FavoriteEntityType; item: NamedItem } | null>(null)
  const [syncTask, setSyncTask] = useState<TaskItem>()
  const syncTargetMovieIdRef = useRef<number | undefined>(undefined)
  const [rescrapeDialogOpen, setRescrapeDialogOpen] = useState(false)
  const [candidateDialogOpen, setCandidateDialogOpen] = useState(false)
  const [syncFailureDismissTick, setSyncFailureDismissTick] = useState(0)
  const [screenshotTask, setScreenshotTask] = useState<TaskItem>()
  const screenshotTargetMovieIdRef = useRef<number | undefined>(undefined)
  const [error, setError] = useState('')
  const setNotice = useCallback((msg: string) => { if (msg) showToast({ message: msg, severity: 'info' }) }, [])
  const [busy, setBusy] = useState(false)
  const [posterFailed, setPosterFailed] = useState(false)
  const [descriptionExpanded, setDescriptionExpanded] = useState(false)
  const [descriptionOverflow, setDescriptionOverflow] = useState(false)
  const descriptionRef = useRef<HTMLDivElement | null>(null)
  const [imageTab, setImageTab] = useState<'stills' | 'screenshots' | 'gifs'>('stills')
  const [heroOverrideUrl, setHeroOverrideUrl] = useState<string>()
  const [screenshotContext, setScreenshotContext] = useState<{ asset: ImageAsset; x: number; y: number }>()
  const [imageDeletePreview, setImageDeletePreview] = useState<{ imageId: number; type: string; fileName: string; path?: string; fileWillBeDeleted: boolean; confirmationToken: string; warnings: string[]; assetUrl?: string }>()
  const [deletingImage, setDeletingImage] = useState(false)
  const [mediaFileContext, setMediaFileContext] = useState<{ file: PlaybackFile; x: number; y: number }>()
  const [displayConfirmation, setDisplayConfirmation] = useState<{ asset: ImageAsset; target: 'wall' | 'detail' | 'both' | 'still' }>()
  const [numberDialog, setNumberDialog] = useState(false)
  const [manualNumber, setManualNumber] = useState('')
  const [aiStatus, setAiStatus] = useState<AiProviderStatus>()
  const [aiEnrichOpen, setAiEnrichOpen] = useState(false)
  const [aiVisionOpen, setAiVisionOpen] = useState(false)
  const [translatingAi, setTranslatingAi] = useState(false)
  const [recognitionOpen, setRecognitionOpen] = useState(false)
  const [renameDialogOpen, setRenameDialogOpen] = useState(false)
  const [renameLoading, setRenameLoading] = useState(false)
  const [renameError, setRenameError] = useState('')
  const [renameRule, setRenameRule] = useState<RenameSettings>()
  const [renamePreview, setRenamePreview] = useState<OrganizerPreview>()
  const renameTargetMovieIdRef = useRef<number | undefined>(undefined)
  const renameRequestSeqRef = useRef(0)
  const ratingSaveChain = useRef<Promise<unknown>>(Promise.resolve())
  const ratingSaveSequence = useRef(0)

  const [tagDialog, setTagDialog] = useState(false)
  const tagDialogRef = useRef(tagDialog)
  tagDialogRef.current = tagDialog
  useVisiblePathMappings()
  const [tagDialogLayout, setTagDialogLayout] = useState<{ top: number; left: number; width: number; height: number }>()
  const detailInfoRef = useRef<HTMLDivElement | null>(null)
  const [tagGroups, setTagGroups] = useState<TagCategory[]>([])
  const tagGroupsRef = useRef<TagCategory[]>(tagGroups)
  tagGroupsRef.current = tagGroups
  const [tagSuggestions, setTagSuggestions] = useState<TagSuggestion[]>([])
  const [selectedTags, setSelectedTags] = useState<NamedItem[]>([])
  const [inlineTagGroupId, setInlineTagGroupId] = useState<number | null>(null)
  const [actorDialog, setActorDialog] = useState(false)
  const [actorOptions, setActorOptions] = useState<NamedItem[]>([])
  const [selectedActors, setSelectedActors] = useState<NamedItem[]>([])
  const [actorSearch, setActorSearch] = useState('')
  const [movieActorRecs, setMovieActorRecs] = useState<ActorRecommendation[]>([])
  const [creatingInlineActor, setCreatingInlineActor] = useState(false)
  const [savingActors, setSavingActors] = useState(false)

  const [deleteCommand, setDeleteCommand] = useState<SafeDeletePreviewCommand>()
  const [cloudMissingOpen, setCloudMissingOpen] = useState(false)
  const [serverDeleteCaps, setServerDeleteCaps] = useState<{ permanentDelete: boolean; recycleBin: boolean }>({ permanentDelete: !capabilities.canRevealLocalFile, recycleBin: capabilities.canRevealLocalFile })
  const [activePlayback, setActivePlayback] = useState<ActivePlaybackState | undefined>(() => getActivePlayback())
  const [subtitleTracks, setSubtitleTracks] = useState<VideoSubtitleTrack[]>([])
  const [subtitleBusy, setSubtitleBusy] = useState(false)
  const subtitleUploadInputRef = useRef<HTMLInputElement | null>(null)
  const probedMediaMovieIds = useRef(new Set<number>())
  const singleFileDeleteMovieIdRef = useRef<number | undefined>(undefined)

  useEffect(() => {
    setMobileEntityFavMode(false)
    setEntityCtxMenu(null)
  }, [movie?.id])

  const toggleEntityFavorite = (entityType: FavoriteEntityType, item: NamedItem) => {
    if (!movie) return
    const nextFavorite = !item.isFavorite
    const applyPatch = (targetMovie: MovieDetail, flag: boolean): MovieDetail => {
      const updateList = (list: NamedItem[]) => list.map(entry => entry.id === item.id ? { ...entry, isFavorite: flag } : entry)
      return {
        ...targetMovie,
        actors: entityType === 'actor' ? updateList(targetMovie.actors) : targetMovie.actors,
        genres: entityType === 'genre' ? updateList(targetMovie.genres) : targetMovie.genres,
        studios: entityType === 'studio' ? updateList(targetMovie.studios) : targetMovie.studios,
        directors: entityType === 'director' ? updateList(targetMovie.directors) : targetMovie.directors,
      }
    }
    setMovie(current => current ? applyPatch(current, nextFavorite) : current)
    bridge.setEntityFavorite(entityType, item.id, nextFavorite)
      .then((result) => {
        setNotice(result.message)
        invalidateMovieDetailCache(movie.id)
      })
      .catch((reason: Error) => {
        setMovie(current => current ? applyPatch(current, Boolean(item.isFavorite)) : current)
        setNotice(reason.message)
      })
  }

  const openEntityContextMenu = (event: ReactMouseEvent<HTMLElement>, entityType: FavoriteEntityType, item: NamedItem) => {
    event.preventDefault()
    event.stopPropagation()
    setEntityCtxMenu({ mouseX: event.clientX, mouseY: event.clientY, entityType, item })
  }

  const [viewerItems, setViewerItems] = useState<ImageAsset[]>([])
  const [viewerIndex, setViewerIndex] = useState(0)
  const [zoom, setZoom] = useState(1)
  const viewerImageRef = useRef<HTMLImageElement | null>(null)
  const viewerContentRef = useRef<HTMLDivElement | null>(null)
  const heroGridRef = useRef<HTMLDivElement | null>(null)
  const leftHeroRef = useRef<HTMLDivElement | null>(null)
  const actionBarRef = useRef<HTMLDivElement | null>(null)
  const [preservedHeroHeight, setPreservedHeroHeight] = useState<number>()
  const [leftColumnHeight, setLeftColumnHeight] = useState<number>()
  const currentViewer = viewerItems[viewerIndex]
  const currentViewerImage = useResolvedImageResource(currentViewer?.url)

  const loadSeq = useRef(0)
  const lastTabMovieId = useRef<number>(0)
  const [switching, setSwitching] = useState(false)
  const movieRef = useRef<MovieDetail | undefined>(movie)
  movieRef.current = movie
  const playRef = useRef<() => void>(() => undefined)
  const saveRatingRef = useRef<(value: number | null) => void>(() => undefined)

  useEffect(() => {
    let active = true
    void bridge.allSettings()
      .then((settings) => {
        if (!active) return
        setShortcutsEnabled(settings.system?.globalShortcutsEnabled ?? true)
        if (settings.movieWallDisplay?.detailImageSource) setDetailImageSource(settings.movieWallDisplay.detailImageSource)
      })
      .catch(() => undefined)
    const onDisplayUpdated = (event: Event) => {
      const detail = (event as CustomEvent<MovieWallDisplaySettings>).detail
      if (detail?.detailImageSource) setDetailImageSource(detail.detailImageSource)
    }
    const onSettingsUpdated = (event: Event) => {
      const detail = (event as CustomEvent<{ system?: { globalShortcutsEnabled?: boolean }; movieWallDisplay?: MovieWallDisplaySettings }>).detail
      if (detail?.system !== undefined) setShortcutsEnabled(detail.system.globalShortcutsEnabled ?? true)
      if (detail?.movieWallDisplay?.detailImageSource) setDetailImageSource(detail.movieWallDisplay.detailImageSource)
    }
    const onImagesUpdated = (event: Event) => {
      const detail = (event as CustomEvent<{ movieId?: number }>).detail
      const targetId = detail?.movieId
      if (targetId && movieRef.current?.id === targetId) {
        invalidateMovieImages(targetId)
        clearImageMemoryCacheForMovie(targetId)
        invalidateMovieDetailCache(targetId)
        void loadMovie(targetId, ++loadSeq.current, { bypassCache: true })
      }
    }
    window.addEventListener('lmm:movie-wall-display-updated', onDisplayUpdated)
    window.addEventListener('lmm:settings-updated', onSettingsUpdated)
    window.addEventListener('lmm:movie-images-updated', onImagesUpdated)
    return () => {
      active = false
      window.removeEventListener('lmm:movie-wall-display-updated', onDisplayUpdated)
      window.removeEventListener('lmm:settings-updated', onSettingsUpdated)
      window.removeEventListener('lmm:movie-images-updated', onImagesUpdated)
    }
  }, [])

  const applyMovieData = (value: MovieDetail, assets: ImageAsset[]) => {
    if (value.actors?.length) void prefetchActorImageTickets(value.actors.map(a => a.id))
    const assetIds = assets.filter(a => a.id > 0).map(a => a.id)
    if (assetIds.length > 0) void prefetchAssetImageTickets(assetIds)
    setMovie(value)
    setImageAssets(assets)
  }

  const loadMovie = async (movieId: number, seq = ++loadSeq.current, options?: { signal?: AbortSignal; bypassCache?: boolean }) => {
    const bypassCache = options?.bypassCache ?? true
    if (!bypassCache) {
      const cached = readMovieDetailCache(movieId)
      if (cached) {
        if (seq === loadSeq.current) applyMovieData(cached.movie, cached.imageAssets)
        return
      }
    }
    const [value, assets] = await Promise.all([
      bridge.movie(movieId, options?.signal),
      bridge.movieImages(movieId, options?.signal),
    ])
    if (options?.signal?.aborted || seq !== loadSeq.current) return
    writeMovieDetailCache(movieId, value, assets)
    applyMovieData(value, assets)
  }

  useEffect(() => {
    scrollMainTo(0, 'auto')
    const movieId = Number(id)
    if (!Number.isFinite(movieId)) {
      setError('无效影片编号')
      return
    }
    const seq = ++loadSeq.current
    const controller = new AbortController()
    const cached = readMovieDetailCache(movieId)
    setPosterFailed(false)
    setHeroOverrideUrl(undefined)
    setDescriptionExpanded(false)
    setMobileInfoOpen(false)
    setRescrapeDialogOpen(false)
    setCandidateDialogOpen(false)
    setNumberDialog(false)
    setAiEnrichOpen(false)
    setAiVisionOpen(false)
    setRecognitionOpen(false)
    setRenameDialogOpen(false)
    setTagDialog(false)
    setActorDialog(false)
    if (keepMetadataEditorOpenRef.current) {
      keepMetadataEditorOpenRef.current = false
      setMetadataEditorOpen(true)
    } else {
      setMetadataEditorOpen(Boolean((location.state as { openMetadataEditor?: boolean } | null)?.openMetadataEditor))
    }
    setDeleteCommand(undefined)
    setDisplayConfirmation(undefined)
    setScreenshotContext(undefined)
    setMediaFileContext(undefined)
    setViewerItems([])
    setError('')
    if (cached) {
      setSwitching(false)
      applyMovieData(cached.movie, cached.imageAssets)
    } else {
      setSwitching(true)
      loadMovie(movieId, seq, { signal: controller.signal, bypassCache: false })
        .catch((reason: Error) => { if (!controller.signal.aborted && seq === loadSeq.current) setError(reason.message) })
        .finally(() => { if (!controller.signal.aborted && seq === loadSeq.current) setSwitching(false) })
    }
    const filters = context?.filters ?? { query: context?.search ?? '', sort: context?.sort ?? 'newest' }
    bridge.neighbors(movieId, filters, controller.signal)
      .then(value => { if (!controller.signal.aborted && seq === loadSeq.current) setNeighbors(value) })
      .catch(() => { if (!controller.signal.aborted && seq === loadSeq.current) setNeighbors({}) })
    return () => controller.abort()
  }, [id])

  useEffect(() => {
    const targets = [neighbors.nextId, neighbors.previousId].filter((value): value is number => typeof value === 'number' && value > 0)
    if (!targets.length) return
    const controller = new AbortController()
    let idleId: number | undefined
    let timeoutId: number | undefined
    const run = async () => {
      for (const targetId of targets) {
        if (controller.signal.aborted) return
        const existing = readMovieDetailCache(targetId)
        if (existing) {
          void prefetchSmartImage(resolveHeroImageUrl(existing.movie, existing.imageAssets, detailImageSource))
          continue
        }
        try {
          const [nextMovie, nextAssets] = await Promise.all([
            bridge.movie(targetId, controller.signal),
            bridge.movieImages(targetId, controller.signal),
          ])
          if (controller.signal.aborted) return
          writeMovieDetailCache(targetId, nextMovie, nextAssets)
          if (nextMovie.actors?.length) void prefetchActorImageTickets(nextMovie.actors.map(a => a.id))
          const assetIds = nextAssets.filter(a => a.id > 0).map(a => a.id)
          if (assetIds.length > 0) void prefetchAssetImageTickets(assetIds)
          void prefetchSmartImage(resolveHeroImageUrl(nextMovie, nextAssets, detailImageSource))
        } catch {
          if (controller.signal.aborted) return
        }
      }
    }
    const win = window as Window & { requestIdleCallback?: (cb: () => void, opts?: { timeout: number }) => number; cancelIdleCallback?: (id: number) => void }
    if (typeof win.requestIdleCallback === 'function') {
      idleId = win.requestIdleCallback(() => { void run() }, { timeout: 400 })
    } else {
      timeoutId = window.setTimeout(() => { void run() }, 180)
    }
    return () => {
      controller.abort()
      if (idleId !== undefined && typeof win.cancelIdleCallback === 'function') win.cancelIdleCallback(idleId)
      if (timeoutId !== undefined) window.clearTimeout(timeoutId)
    }
  }, [neighbors.nextId, neighbors.previousId])

  useEffect(() => {
    setZoom(1)
  }, [viewerIndex])

  useEffect(() => {
    const container = viewerContentRef.current
    if (!currentViewer || !container) return
    const onWheel = (event: globalThis.WheelEvent) => {
      event.preventDefault()
      setZoom(value => Math.max(.4, Math.min(4, value + (event.deltaY < 0 ? .15 : -.15))))
    }
    container.addEventListener('wheel', onWheel, { passive: false })
    return () => container.removeEventListener('wheel', onWheel)
  }, [currentViewer])

  useEffect(() => {
    if (!currentViewer) return
    void prefetchSmartImage(viewerItems[viewerIndex + 1]?.url)
    void prefetchSmartImage(viewerItems[viewerIndex - 1]?.url)
  }, [currentViewer, viewerIndex, viewerItems])

  useEffect(() => {
    if (!actorDialog) return
    const timer = window.setTimeout(() => {
      bridge.entities('actors', actorSearch, 'name', 48, 0)
        .then((result) => setActorOptions([...selectedActors, ...result.items.filter((item) => !selectedActors.some((selected) => selected.id === item.id))]))
        .catch((reason: Error) => setNotice(reason.message))
    }, 200)
    return () => window.clearTimeout(timer)
  }, [actorDialog, actorSearch, selectedActors])

  useEffect(() => {
    if (!currentViewer) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        if (document.fullscreenElement) void document.exitFullscreen()
        else setViewerItems([])
      } else if (event.key === 'ArrowLeft') {
        setViewerIndex((value) => Math.max(0, value - 1))
      } else if (event.key === 'ArrowRight') {
        setViewerIndex((value) => Math.min(viewerItems.length - 1, value + 1))
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [currentViewer, viewerItems.length])

  useEffect(() => {
    bridge.serverInfo().then(info => {
      setServerDeleteCaps({
        permanentDelete: Boolean(info.capabilities?.permanentDelete),
        recycleBin: Boolean(info.capabilities?.recycleBin),
      })
    }).catch(() => undefined)
    const onPlaybackChanged = (event: Event) => {
      setActivePlayback((event as CustomEvent<ActivePlaybackState | undefined>).detail ?? getActivePlayback())
    }
    const onPlaybackRecorded = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      const currentMovieId = movieRef.current?.id
      if (!currentMovieId || path !== `/api/videos/${currentMovieId}/playback-record`) return
      invalidateMovieDetailCache(currentMovieId)
      void bridge.movie(currentMovieId)
        .then((fresh) => {
          if (movieRef.current?.id === currentMovieId) setMovie(fresh)
        })
        .catch(() => undefined)
    }
    window.addEventListener(LMM_ACTIVE_PLAYBACK_EVENT, onPlaybackChanged)
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onPlaybackRecorded)
    return () => {
      window.removeEventListener(LMM_ACTIVE_PLAYBACK_EVENT, onPlaybackChanged)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, onPlaybackRecorded)
    }
  }, [])

  useEffect(() => {
    const refreshAi = () => {
      bridge.aiProviderStatus().then(setAiStatus).catch(() => undefined)
    }
    refreshAi()
    window.addEventListener('lmm:settings-updated', refreshAi)
    return () => window.removeEventListener('lmm:settings-updated', refreshAi)
  }, [])

  useEffect(() => {
    if (currentViewer || metadataEditorOpen || tagDialog || actorDialog || numberDialog || aiEnrichOpen || aiVisionOpen || renameDialogOpen || rescrapeDialogOpen || candidateDialogOpen || Boolean(deleteCommand) || Boolean(displayConfirmation)) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey) return
      const target = event.target
      if (target instanceof HTMLElement && (target.isContentEditable || /^(input|textarea|select)$/.test(target.tagName.toLowerCase()))) return
      if (event.key === 'ArrowLeft' && neighbors.previousId) {
        event.preventDefault()
        navigate(`/movies/${neighbors.previousId}`, { state: { context }, replace: true })
      } else if (event.key === 'ArrowRight' && neighbors.nextId) {
        event.preventDefault()
        navigate(`/movies/${neighbors.nextId}`, { state: { context }, replace: true })
      } else if (event.key === 'Escape') {
        event.preventDefault()
        navigate(-1)
      } else if (shortcutsEnabled && !event.repeat && movieRef.current) {
        if (/^[1-5]$/.test(event.key)) {
          event.preventDefault()
          const star = Number(event.key)
          const current = movieRef.current
          saveRatingRef.current(current.userRatingSet && current.userRating === star ? null : star)
        } else if (event.key === '0') {
          event.preventDefault()
          saveRatingRef.current(null)
        } else if (event.key === 'p' || event.key === 'P') {
          event.preventDefault()
          playRef.current()
        }
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [actorDialog, aiEnrichOpen, aiVisionOpen, candidateDialogOpen, context, currentViewer, deleteCommand, displayConfirmation, metadataEditorOpen, navigate, neighbors.nextId, neighbors.previousId, numberDialog, renameDialogOpen, rescrapeDialogOpen, shortcutsEnabled, tagDialog])

  useEffect(() => {
    if (!viewerItems.length) return
    const onViewerKeyDown = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey) return
      if (event.key === 'ArrowLeft') {
        event.preventDefault()
        setViewerIndex(value => Math.max(0, value - 1))
      } else if (event.key === 'ArrowRight') {
        event.preventDefault()
        setViewerIndex(value => Math.min(viewerItems.length - 1, value + 1))
      }
    }
    window.addEventListener('keydown', onViewerKeyDown)
    return () => window.removeEventListener('keydown', onViewerKeyDown)
  }, [viewerItems.length])

  const stills = useMemo(() => {
    const seenHashes = new Set<string>()
    const seenUrls = new Set<string>()
    return imageAssets.filter((asset) => {
      if (asset.type !== 'Preview' || !asset.url || !isUsableImageAsset(asset)) return false
      if (seenUrls.has(asset.url)) return false
      const hash = asset.fileHash?.trim().toLowerCase() ?? ''
      if (hash && seenHashes.has(hash)) return false
      seenUrls.add(asset.url)
      if (hash) seenHashes.add(hash)
      return true
    })
  }, [imageAssets])
  const screenshots = useMemo(() => imageAssets.filter(asset => asset.type === 'Screenshot' && isUsableImageAsset(asset)), [imageAssets])
  const gifs = useMemo(() => imageAssets.filter(asset => asset.type === 'GIF' && isUsableImageAsset(asset)), [imageAssets])

  useEffect(() => {
    const currentId = movie?.id ?? 0
    if (!currentId || lastTabMovieId.current === currentId) return
    if (stills.length === 0 && screenshots.length === 0 && gifs.length === 0) return
    lastTabMovieId.current = currentId
    setImageTab(stills.length ? 'stills' : screenshots.length ? 'screenshots' : 'gifs')
  }, [gifs.length, movie?.id, screenshots.length, stills.length])

  const heroImageUrl = resolveHeroImageUrl(movie, imageAssets, detailImageSource)
  const displayedHeroImageUrl = heroOverrideUrl ?? heroImageUrl
  useEffect(() => { setPosterFailed(false) }, [displayedHeroImageUrl])

  useEffect(() => {
    if (movie?.id && !movie.lastSyncFailure)
      pruneSyncFailureDismissal(movie.id)
  }, [movie?.id, movie?.lastSyncFailure])

  const defaultHeroAsset = useMemo<ImageAsset | undefined>(() => {
    if (!heroImageUrl) return undefined
    return imageAssets.find((asset) => asset.url === heroImageUrl) ?? {
      id: 0,
      type: 'DefaultHero',
      url: heroImageUrl,
      ownership: 'System',
      locked: false,
      derived: false,
      primary: true,
      validationStatus: 'Valid',
      width: 0,
      height: 0,
      fileSize: 0,
    }
  }, [heroImageUrl, imageAssets])
  const defaultHeroHash = defaultHeroAsset?.fileHash?.trim().toLowerCase() ?? ''
  const displayedImages = useMemo(() => (
    imageTab === 'stills'
      ? [
        ...(defaultHeroAsset ? [defaultHeroAsset] : []),
        ...stills.filter((asset) => {
          if (asset.url === heroImageUrl) return false
          const assetHash = asset.fileHash?.trim().toLowerCase() ?? ''
          if (defaultHeroHash && assetHash && assetHash === defaultHeroHash) return false
          return true
        }),
      ]
      : imageTab === 'screenshots'
        ? screenshots
        : gifs
  ), [defaultHeroAsset, defaultHeroHash, gifs, heroImageUrl, imageTab, screenshots, stills])
  useEffect(() => {
    if (heroOverrideUrl && !displayedImages.some((asset) => asset.url === heroOverrideUrl)) setHeroOverrideUrl(undefined)
  }, [displayedImages, heroOverrideUrl])
  const [selectedMediaFileId, setSelectedMediaFileId] = useState<number>()
  const playableFiles = useMemo(() => (movie?.mediaFiles ?? [])
    .filter(file => file.extension && file.existsState !== 'Missing' && /\.(mp4|m4v|mkv|webm|mov|avi|wmv|ts|m2ts|flv|vob|mpg|mpeg)$/i.test(file.fileName || file.extension || ''))
    .slice()
    .sort((left, right) => {
      const editionLeft = left.edition?.trim() || (left.primary ? '原版' : '其他版本')
      const editionRight = right.edition?.trim() || (right.primary ? '原版' : '其他版本')
      return Number(right.primary) - Number(left.primary)
        || editionLeft.localeCompare(editionRight, 'zh-Hans')
        || playbackPartNumber(left) - playbackPartNumber(right)
        || left.fileName.localeCompare(right.fileName, 'zh-Hans')
        || left.id - right.id
    }), [movie?.mediaFiles])
  const selectedFile = playableFiles.find(file => file.id === selectedMediaFileId) ?? playableFiles[0]
  const primaryFile = selectedFile ?? movie?.mediaFiles.find(file => file.primary) ?? movie?.mediaFiles[0]
  const selectedIsRemoteCloud = primaryFile?.sourceType === 'RemoteCloud'
  const selectedIsCloud = selectedIsRemoteCloud || primaryFile?.sourceType === 'RemoteMount'
  const [playbackPreference, setPlaybackPreference] = useState<string | undefined>(() => {
    try { return window.localStorage.getItem('lmm.playback.preference') || undefined } catch { return undefined }
  })
  const rememberPlaybackPreference = (kind: string) => {
    setPlaybackPreference(kind)
    try { window.localStorage.setItem('lmm.playback.preference', kind) } catch { }
  }
  useEffect(() => {
    const libraryId = context?.filters?.libraryId
    const preferred = libraryId ? playableFiles.find(file => file.libraryId === libraryId) : undefined
    setSelectedMediaFileId(preferred?.id)
  }, [movie?.id, context?.filters?.libraryId, playableFiles])
  useEffect(() => {
    if (!movie || playableFiles.length <= 1) return
    if (!playableFiles.some(file => !file.durationSeconds || file.durationSeconds <= 0)) return
    if (probedMediaMovieIds.current.has(movie.id)) return
    probedMediaMovieIds.current.add(movie.id)
    const targetMovieId = movie.id
    void bridge.probeMovieMediaFiles(targetMovieId).then(result => {
      if (!result.files?.length || movieRef.current?.id !== targetMovieId) return
      const durationById = new Map(result.files.map(item => [item.id, item.durationSeconds]))
      setMovie(current => current && current.id === targetMovieId ? {
        ...current,
        mediaFiles: current.mediaFiles.map(file => durationById.has(file.id) ? { ...file, durationSeconds: durationById.get(file.id) } : file),
      } : current)
    }).catch(() => undefined)
  }, [movie?.id, playableFiles])
  const selectedPrimaryFileId = selectedFile?.id
  const playbackLabels = useMemo(
    () => buildPlaybackLabelMap(playableFiles, movie?.code, movie?.durationSeconds),
    [playableFiles, movie?.code, movie?.durationSeconds],
  )
  const [showAllFilePaths, setShowAllFilePaths] = useState(false)
  useEffect(() => {
    const movieId = movie?.id
    if (!movieId) {
      setSubtitleTracks([])
      return
    }
    let active = true
    const controller = new AbortController()
    const refreshSubtitles = () => {
      const cloud = selectedFile?.sourceType === 'RemoteCloud'
      const localRequest = bridge.videoSubtitles(movieId, selectedPrimaryFileId, controller.signal)
        .then(res => res?.items ?? []).catch(() => [])
      const cloudRequest = cloud
        ? bridge.cloudSubtitles(movieId, selectedPrimaryFileId, controller.signal).then(res => res?.items ?? []).catch(() => [])
        : Promise.resolve([])
      void Promise.all([localRequest, cloudRequest])
        .then(([local, remote]) => { if (active) setSubtitleTracks([...local, ...remote]) })
        .catch(() => { if (active) setSubtitleTracks([]) })
    }
    refreshSubtitles()
    const onSubtitlesUpdated = (event: Event) => {
      const detail = (event as CustomEvent<{ movieId?: number }>).detail
      if (detail?.movieId === movieId) refreshSubtitles()
    }
    window.addEventListener('lmm:movie-subtitles-updated', onSubtitlesUpdated)
    return () => {
      active = false
      controller.abort()
      window.removeEventListener('lmm:movie-subtitles-updated', onSubtitlesUpdated)
    }
  }, [movie?.id, selectedPrimaryFileId, selectedFile?.sourceType])

  const handleUploadSubtitles = async (fileList: FileList | null) => {
    if (!movie || !fileList?.length || subtitleBusy) return
    setSubtitleBusy(true)
    try {
      let latestItems: VideoSubtitleTrack[] = subtitleTracks
      for (const file of Array.from(fileList)) {
        const res = await bridge.uploadVideoSubtitle(movie.id, file, selectedPrimaryFileId)
        latestItems = res?.items ?? latestItems
      }
      setSubtitleTracks(latestItems)
      setNotice('已导入字幕到媒体资源目录（未改动电影原目录）')
      window.dispatchEvent(new CustomEvent('lmm:movie-subtitles-updated', { detail: { movieId: movie.id } }))
    } catch (reason) {
      setNotice(`导入字幕失败：${reason instanceof Error ? reason.message : String(reason)}`)
    } finally {
      setSubtitleBusy(false)
    }
  }

  const handleDeleteSubtitle = async (track: VideoSubtitleTrack) => {
    if (!movie || !track.deletable || subtitleBusy) return
    setSubtitleBusy(true)
    try {
      const res = await bridge.deleteVideoSubtitle(movie.id, track.fileName, selectedPrimaryFileId)
      setSubtitleTracks(res?.items ?? [])
      setNotice(`已删除托管字幕：${track.fileName}`)
      window.dispatchEvent(new CustomEvent('lmm:movie-subtitles-updated', { detail: { movieId: movie.id } }))
    } catch (reason) {
      setNotice(`删除字幕失败：${reason instanceof Error ? reason.message : String(reason)}`)
    } finally {
      setSubtitleBusy(false)
    }
  }
  const metadataChecks = movie?.metadataStatus?.checks ?? []
  const metadataComplete = (matcher: (value: string) => boolean) => metadataChecks.some(item => matcher(`${item.key} ${item.label}`.toLowerCase()) && item.complete)
  const hasImageType = (type: string) => imageAssets.some(asset => asset.type === type && isUsableImageAsset(asset))
  const hasManualGeneratedCard = imageAssets.some(
    asset => asset.type === 'GeneratedCard'
      && isUsableImageAsset(asset)
      && ['manualdisplay', 'manualcrop', 'localreplace'].includes((asset.provider ?? '').toLowerCase()),
  )
  const isNonStandardLibrary = movie?.libraryType === 'Local' || movie?.libraryType === 'Folder'
  const isReadOnlyLibrary = movie?.libraryType === 'Imported'
  const cloudOnDemandScreenshots = !isNonStandardLibrary && selectedIsCloud && screenshots.length === 0
  const statusRows: Array<{ label: string; complete: boolean; optional?: boolean }> = movie ? (isNonStandardLibrary ? [
    { label: '影片墙封面', complete: hasImageType('GeneratedCard') || hasImageType('Poster') || screenshots.length > 0 },
    { label: '详情封面', complete: hasImageType('Fanart') || screenshots.length > 0 || hasImageType('Poster') },
    { label: '截图', complete: screenshots.length > 0 },
  ] : [
    { label: '元数据', complete: movie.scraped || movie.metadataStatus?.state === 'complete' },
    { label: '封面', complete: hasImageType('Poster') || hasManualGeneratedCard },
    { label: '背景图', complete: hasImageType('Fanart') || hasImageType('BigPic') || hasImageType('Thumbnail') },
    { label: '演员', complete: movie.actors.length > 0 || metadataComplete(value => value.includes('actor') || value.includes('演员')) },
    { label: '剧照', complete: stills.length > 0 },
    { label: cloudOnDemandScreenshots ? '按需截图' : '截图', complete: screenshots.length > 0, ...(cloudOnDemandScreenshots ? { optional: true } : {}) },
    { label: 'NFO 文件', complete: Boolean(movie.nfoPath) || metadataComplete(value => value.includes('nfo')) },
  ]) : []

  const openFilteredWall = (param: string, nameParam: string, item: NamedItem) => {
    navigate(`/media?${new URLSearchParams({ [param]: String(item.id), [nameParam]: item.name })}`)
  }
  const go = (movieId?: number) => movieId && navigate(`/movies/${movieId}`, { state: { context }, replace: true })
  const playSelectedFile = (mediaFileId?: number) => {
    if (!movie) return
    if (mediaFileId) setSelectedMediaFileId(mediaFileId)
    const filters = context?.filters ?? { query: context?.search ?? '', sort: context?.sort ?? 'newest' }
    const isMultiFile = playableFiles.length > 1
    const queue = isMultiFile
      ? playableFiles.map((file, idx) => {
          const metaLabel = playbackLabels.get(file.id)
          const suffix = metaLabel?.partNumber
            ? `第 ${metaLabel.partNumber} 段`
            : `${file.edition?.trim() || `${idx + 1}/${playableFiles.length}`}`
          return {
            movieId: movie.id,
            mediaFileId: file.id,
            displayName: `${movie.code || movie.title} · ${suffix}`,
          }
        })
      : undefined
    const selectedIdx = queue && mediaFileId ? queue.findIndex(item => item.mediaFileId === mediaFileId) : 0
    const movieMeta = {
      code: movie.code,
      title: movie.title,
      lastPositionSeconds: isMultiFile ? 0 : (movie.lastPositionSeconds ?? 0),
      isMultiFile,
      queue,
      queueIndex: queue ? Math.max(0, selectedIdx) : undefined,
      sourceType: selectedFile?.sourceType,
    }
    const action = mediaFileId ? playMovieFile(movie.id, mediaFileId, filters, movieMeta) : playMovie(movie.id, filters, undefined, movieMeta)
    action.then(() => setNotice(`正在打开：${movie.code || movie.title}`)).catch((reason: Error) => {
      const message = reason.message || ''
      if (/CLOUD_FILE_MISSING|云端文件已不存在/.test(message)) {
        setCloudMissingOpen(true)
        setNotice('云端文件已不存在或路径已变更。')
      } else setNotice(message)
    })
  }
  const openWithExternalWebPlayer = async (kind: 'fnos' | 'web' | ExternalWebPlayerKind | 'copy' | 'm3u') => {
    setWebPlayerMenuAnchor(null)
    if (kind !== 'copy' && kind !== 'm3u') rememberPlaybackPreference(kind)
    if (!movie) return
    const selectedFileId = selectedFile?.id
    const filters = context?.filters ?? { query: context?.search ?? '', sort: context?.sort ?? 'newest' }
    const isMultiFile = playableFiles.length > 1
    if (kind === 'web') {
      void playMovie(movie.id, filters, selectedFileId, {
        code: movie.code,
        title: movie.title,
        lastPositionSeconds: isMultiFile ? 0 : (movie.lastPositionSeconds ?? 0),
        isMultiFile,
        forceWebPlayer: true,
      }).catch((reason: Error) => setNotice(reason.message))
      return
    }
    try {
      const stream = await resolveWebPlaybackStream(movie.id, selectedFileId)
      if (kind === 'fnos') {
        if (!stream.fnosHostPath) {
          setNotice('未检测到飞牛授权目录映射，尝试改用浏览器新窗口打开。')
          launchExternalWebPlayer('native', stream.url)
        } else {
          const ok = await tryOpenInFnosNativePlayer(stream.fnosHostPath)
          if (!ok) {
            setNotice('未能直接唤起飞牛自带播放器，请尝试用浏览器新窗口或 VLC/Infuse 打开。')
            return
          }
          setNotice(`已在飞牛自带播放器中打开：${movie.code || movie.title}`)
        }
      } else if (kind === 'm3u') {
        const downloaded = downloadM3uPlaylist(stream.url, movie.code || movie.title)
        setNotice(downloaded ? '已下载 .m3u 播放清单，双击即可用本机播放器打开' : '下载 .m3u 播放清单失败，请改用复制播放直链。')
        return
      } else if (kind === 'copy') {
        const copied = await copyTextToClipboard(stream.url)
        setNotice(copied ? '已复制视频播放直链' : '复制直链失败，请手动复制。')
        return
      } else {
        launchExternalWebPlayer(kind, stream.url)
        setNotice(`正在外部播放器中打开：${movie.code || movie.title}`)
      }
      const playedAt = new Date().toISOString()
      void bridge.recordPlayback(movie.id, {
        mediaFileId: stream.mediaFileId,
        startedAt: playedAt,
        endedAt: playedAt,
        playerName: kind === 'fnos' ? 'fnos-app-native' : `web-external-${kind}`,
      }).catch(() => undefined)
    } catch (reason) {
      setNotice(reason instanceof Error ? reason.message : '打开外部播放器失败。')
    }
  }
  const play = () => {
    if (!movie) return
    if (playbackPreference && playbackPreference !== 'web') {
      void openWithExternalWebPlayer(playbackPreference as 'fnos' | ExternalWebPlayerKind)
      return
    }
    playSelectedFile(selectedFile?.id)
  }
  playRef.current = play
  const mutate = (action: Promise<unknown>, movieOnly = false) => {
    if (!movie) return
    setBusy(true)
    const targetMovieId = movie.id
    const reload = movieOnly ? async () => {
      invalidateMovieDetailCache(targetMovieId)
      const fresh = await bridge.movie(targetMovieId)
      setMovie(fresh)
    } : async () => {
      invalidateMovieDetailCache(targetMovieId)
      await loadMovie(targetMovieId)
    }
    action.then(reload).then(() => setNotice('已保存')).catch((reason: Error) => setNotice(reason.message)).finally(() => setBusy(false))
  }
  const saveRating = (value: number | null) => {
    if (!movie) return
    const targetMovieId = movie.id
    const sequence = ++ratingSaveSequence.current
    const patchRatingTags = (tags: NamedItem[]) => {
      const stripped = (tags ?? []).filter(item => !RATING_TAG_NAMES.has(item.name))
      if (value === null) return stripped
      const targetName = RATING_TAG_BY_SCORE[value]
      const matched = targetName
        ? tagGroupsRef.current.flatMap(g => g.tags).find(t => t.isRating && t.name === targetName)
        : undefined
      if (!matched) return stripped
      return [{ id: matched.id, name: matched.name, isRating: true }, ...stripped]
    }
    const nextTags = patchRatingTags(movie.tags ?? [])
    const updatedMovie = { ...movie, userRating: value ?? 0, userRatingSet: value !== null, tags: nextTags }
    setMovie(current => current ? { ...current, userRating: value ?? 0, userRatingSet: value !== null, tags: patchRatingTags(current.tags ?? []) } : current)
    const cached = readMovieDetailCache(targetMovieId)
    if (cached) writeMovieDetailCache(targetMovieId, updatedMovie, cached.imageAssets)
    ratingSaveChain.current = ratingSaveChain.current.catch(() => undefined).then(() => bridge.setUserState(targetMovieId, value === null ? { clearRating: true } : { rating: value }))
    void ratingSaveChain.current.then(() => {
      if (ratingSaveSequence.current !== sequence) return
      window.dispatchEvent(new CustomEvent('lmm:user-state-updated', { detail: { movieId: targetMovieId, rating: value ?? 0 } }))
      setNotice(value === null ? '已清除收藏评分并取消收藏' : `已评 ${value} 星并加入「我的收藏」`)
      invalidateMovieDetailCache(targetMovieId)
      void bridge.movie(targetMovieId)
        .then((fresh) => {
          if (movieRef.current?.id !== targetMovieId || ratingSaveSequence.current !== sequence) return
          const currentCached = readMovieDetailCache(targetMovieId)
          writeMovieDetailCache(targetMovieId, fresh, currentCached?.imageAssets ?? imageAssets)
          setMovie(fresh)
          if (tagDialogRef.current) {
            const ratingIdSet = new Set(tagGroupsRef.current.flatMap(g => g.tags.filter(t => t.isRating).map(t => t.id)))
            const freshRatingTags = (fresh.tags ?? []).filter(t => ratingIdSet.has(t.id) || RATING_TAG_NAMES.has(t.name))
            setSelectedTags(prev => [...prev.filter(t => !ratingIdSet.has(t.id) && !RATING_TAG_NAMES.has(t.name)), ...freshRatingTags])
          }
        })
        .catch(() => undefined)
    }).catch((reason: Error) => {
      if (ratingSaveSequence.current !== sequence) return
      invalidateMovieDetailCache(targetMovieId)
      setNotice(reason.message)
      void loadMovie(targetMovieId)
    })
  }
  saveRatingRef.current = saveRating
  const observeSync = useTaskResult(
    () => {
      const targetId = syncTargetMovieIdRef.current
      syncTargetMovieIdRef.current = undefined
      setSyncTask(undefined)
      if (targetId) {
        invalidateCoverCrop(targetId)
        invalidateMovieImages(targetId)
        clearImageMemoryCacheForMovie(targetId)
        invalidateMovieDetailCache(targetId)
        if (movieRef.current?.id === targetId) void loadMovie(targetId)
      }
      setNotice('同步任务已完成，资料与图片已刷新。')
    },
    (message) => {
      const targetId = syncTargetMovieIdRef.current
      syncTargetMovieIdRef.current = undefined
      setSyncTask(undefined)
      if (targetId) {
        invalidateMovieDetailCache(targetId)
        if (movieRef.current?.id === targetId) void loadMovie(targetId)
      }
      setNotice(message)
    },
    (task) => setSyncTask(task),
  )
  const syncMetadata = (source?: 'Amane' | 'MetaTube' | 'Javinizer' | 'JavBus') => {
    setSyncMenuAnchor(null)
    if (!movie) return
    const targetId = movie.id
    syncTargetMovieIdRef.current = targetId
    bridge.syncMovie(targetId, source).then(result => { observeSync(result.taskId); setNotice(`${result.message} 可在任务中心查看进度。`) }).catch((reason: Error) => { syncTargetMovieIdRef.current = undefined; setNotice(reason.message) })
  }
  const rescrapeMetadata = () => {
    setSyncMenuAnchor(null)
    if (!movie) return
    setRescrapeDialogOpen(true)
  }
  const confirmRescrapeMetadata = () => {
    setRescrapeDialogOpen(false)
    if (!movie) return
    const targetId = movie.id
    syncTargetMovieIdRef.current = targetId
    bridge.rescrapeMovie(targetId).then(result => { observeSync(result.taskId); setNotice(`${result.message} 可在任务中心查看进度。`) }).catch((reason: Error) => { syncTargetMovieIdRef.current = undefined; setNotice(reason.message) })
  }
  const reidentifyNumber = () => movie && mutate(bridge.reidentifyMovieNumber(movie.id))
  const saveManualNumber = () => {
    if (!movie || !manualNumber.trim()) return
    setBusy(true)
    bridge.updateMovieNumber(movie.id, manualNumber.trim())
      .then(result => loadMovie(movie.id).then(() => setNotice(result.message)))
      .then(() => setNumberDialog(false))
      .catch((reason: Error) => setNotice(reason.message))
      .finally(() => setBusy(false))
  }
  const requestDeleteMovieImage = async (asset: ImageAsset) => {
    if (!movie || asset.id <= 0) return
    setScreenshotContext(undefined)
    setBusy(true)
    try {
      const preview = await bridge.previewDeleteImage(asset.id)
      setImageDeletePreview({ ...preview, assetUrl: asset.url })
    } catch (reason) {
      setNotice((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }
  const confirmDeleteMovieImage = async () => {
    if (!movie || !imageDeletePreview || deletingImage) return
    setDeletingImage(true)
    try {
      const res = await bridge.deleteImage(imageDeletePreview.imageId, imageDeletePreview.confirmationToken)
      if (heroOverrideUrl && imageDeletePreview.assetUrl && heroOverrideUrl === imageDeletePreview.assetUrl) {
        setHeroOverrideUrl(undefined)
      }
      setImageDeletePreview(undefined)
      invalidateCoverCrop(movie.id)
      invalidateMovieImages(movie.id)
      clearImageMemoryCacheForMovie(movie.id)
      invalidateMovieDetailCache(movie.id)
      await loadMovie(movie.id)
      setNotice(res.message || '图片已删除。')
    } catch (reason) {
      setNotice((reason as Error).message)
    } finally {
      setDeletingImage(false)
    }
  }
  const uploadMovieGalleryAsset = async (tab: 'stills' | 'screenshots' | 'gifs') => {
    if (!movie || busy) return
    const imageType = tab === 'stills' ? 'Preview' : tab === 'screenshots' ? 'Screenshot' : 'GIF'
    const accept = tab === 'gifs' ? '.gif' : '.jpg,.jpeg,.png,.webp'
    const fallbackMsg = tab === 'stills' ? '剧照已上传。' : tab === 'screenshots' ? '截图已上传。' : 'GIF 已上传。'
    setBusy(true)
    try {
      const result = await chooseAndReplaceMovieImage(movie.id, imageType, accept)
      if (!result) return
      invalidateMovieDetailCache(movie.id)
      lastTabMovieId.current = movie.id
      setImageTab(tab)
      await loadMovie(movie.id)
      setNotice(result.message || fallbackMsg)
    } catch (reason) {
      setNotice((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }
  const setScreenshotAsDisplay = async (asset: ImageAsset, target: 'wall' | 'detail' | 'both' | 'still' = 'both', confirmed = false) => {
    if (!movie) return
    setScreenshotContext(undefined)
    setBusy(true)
    try {
      const result = await bridge.setScreenshotAsDisplay(movie.id, asset.id, confirmed, target)
      if (result.requiresConfirmation) {
        setDisplayConfirmation({ asset, target })
        return
      }
      invalidateCoverCrop(movie.id)
      invalidateMovieImages(movie.id)
      clearImageMemoryCacheForMovie(movie.id)
      invalidateMovieDetailCache(movie.id)
      setHeroOverrideUrl(undefined)
      await loadMovie(movie.id)
      window.dispatchEvent(new CustomEvent('lmm:cover-display-updated', { detail: movie.id }))
      setNotice(result.message)
    } catch (reason) {
      setNotice((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }
  const observeScreenshots = useTaskResult(
    () => {
      const targetId = screenshotTargetMovieIdRef.current
      screenshotTargetMovieIdRef.current = undefined
      setScreenshotTask(undefined)
      if (targetId) {
        invalidateCoverCrop(targetId)
        invalidateMovieImages(targetId)
        clearImageMemoryCacheForMovie(targetId)
        invalidateMovieDetailCache(targetId)
        if (movieRef.current?.id === targetId) void loadMovie(targetId)
        window.dispatchEvent(new CustomEvent('lmm:cover-display-updated', { detail: targetId }))
      }
      setNotice('截图已生成，图片与资料状态已刷新。')
    },
    (message) => {
      screenshotTargetMovieIdRef.current = undefined
      setScreenshotTask(undefined)
      setNotice(message)
    },
    (task) => setScreenshotTask(task),
  )
  const isGeneratingScreenshots = Boolean(screenshotTask && screenshotTargetMovieIdRef.current === movie?.id)
  const generateScreenshots = () => {
    if (!movie || isGeneratingScreenshots) return
    const targetId = movie.id
    setBusy(true)
    screenshotTargetMovieIdRef.current = targetId
    bridge.generateMovieImage(targetId, 'Screenshot', true, true)
      .then((result) => {
        if (result.taskId > 0) {
          observeScreenshots(result.taskId)
          setNotice(`${result.message} 完成后将自动刷新。`)
        } else {
          screenshotTargetMovieIdRef.current = undefined
          invalidateCoverCrop(targetId)
          invalidateMovieImages(targetId)
          clearImageMemoryCacheForMovie(targetId)
          invalidateMovieDetailCache(targetId)
          if (movieRef.current?.id === targetId) void loadMovie(targetId)
          setNotice(result.message)
        }
      })
      .catch((reason: Error) => {
        screenshotTargetMovieIdRef.current = undefined
        setNotice(reason.message)
      })
      .finally(() => setBusy(false))
  }
  const observeRename = useTaskResult(
    () => {
      const targetId = renameTargetMovieIdRef.current
      renameTargetMovieIdRef.current = undefined
      if (targetId) {
        invalidateMovieDetailCache(targetId)
        if (movieRef.current?.id === targetId) void loadMovie(targetId)
      }
      setNotice('重命名已完成，文件路径已刷新。')
    },
    (message) => {
      renameTargetMovieIdRef.current = undefined
      setNotice(message)
    },
  )
  const openRenameDialog = () => {
    if (!movie) return
    if (isReadOnlyLibrary || selectedIsCloud) {
      setNotice(selectedIsCloud ? '网盘影片为只读模式，禁止重命名或移动原文件。' : '只读资料库禁止重命名或移动原文件。')
      return
    }
    const targetId = movie.id
    const seq = ++renameRequestSeqRef.current
    setRenameDialogOpen(true)
    setRenameLoading(true)
    setRenameError('')
    setRenamePreview(undefined)
    void bridge.renameSettings()
      .then((settings) => {
        if (renameRequestSeqRef.current !== seq) return undefined
        setRenameRule(settings)
        return bridge.organizerDryRun([targetId], settings.template, undefined, settings, {
          useRenameSettings: true,
          uncodedTemplate: settings.uncodedTemplate,
          skipUncodedMovies: false,
        })
      })
      .then((preview) => {
        if (!preview) return
        if (renameRequestSeqRef.current !== seq) {
          if (preview.taskId) void bridge.deleteTask(preview.taskId).catch(() => undefined)
          return
        }
        setRenamePreview(preview)
      })
      .catch((reason: Error) => {
        if (renameRequestSeqRef.current !== seq) return
        setRenameError(reason.message)
      })
      .finally(() => {
        if (renameRequestSeqRef.current !== seq) return
        setRenameLoading(false)
      })
  }
  const handleRenameExecuted = (result: OrganizerLaunchResult) => {
    if (movie) renameTargetMovieIdRef.current = movie.id
    setRenameDialogOpen(false)
    setRenamePreview(undefined)
    observeRename(result.taskId)
    setNotice(`${result.message} 完成后将自动刷新文件路径。`)
  }
  const copyText = (value: string | undefined, successMessage: string) => {
    if (!value) return
    void copyTextToClipboard(value).then((copied) => {
      setNotice(copied ? successMessage : '复制失败，请手动选中复制。')
    })
  }
  const copyFilePath = () => copyText(primaryFile?.path ? formatVisiblePath(primaryFile.path) : undefined, '已复制文件路径')
  const copyDirectLink = async () => {
    if (!movie) return
    try {
      const stream = await resolveWebPlaybackStream(movie.id, selectedFile?.id)
      await copyTextToClipboard(stream.url)
      setNotice('已复制视频播放直链')
    } catch (reason) { setNotice(reason instanceof Error ? reason.message : '复制直链失败。') }
  }
  const openMovieFolder = () => {
    if (!capabilities.canRevealLocalFile) {
      setNotice('远程媒体无法直接打开文件位置。')
      return
    }
    const path = primaryFile?.path
    if (!path) {
      setNotice('没有可打开的文件目录')
      return
    }
    desktopPlatform.revealFile(path).then((message) => setNotice(message)).catch((reason: Error) => setNotice(reason.message))
  }
  const openImageFolder = () => {
    if (!capabilities.canOpenLocalFolder) {
      setNotice('远程媒体无法直接打开文件位置。')
      return
    }
    const directory = imageAssets.find(asset => asset.directory)?.directory
    if (!directory) {
      openMovieFolder()
      return
    }
    desktopPlatform.openDirectory(directory).then((message) => setNotice(message)).catch((reason: Error) => setNotice(reason.message))
  }
  const openTags = () => {
    if (!movie) return
    const targetMovieId = movie.id
    setSelectedTags(movie.tags ?? [])
    setInlineTagGroupId(null)
    setTagDialog(true)
    bridge.tagGroups().then((groups) => {
      setTagGroups(groups)
      const latestMovie = movieRef.current
      if (latestMovie && latestMovie.id === targetMovieId) {
        const ratingTags = groups.flatMap(g => g.tags.filter(t => t.isRating))
        const ratingIdSet = new Set(ratingTags.map(t => t.id))
        const targetRatingName = latestMovie.userRatingSet ? RATING_TAG_BY_SCORE[latestMovie.userRating] : undefined
        const matchedRatingTag = targetRatingName ? ratingTags.find(t => t.name === targetRatingName) : undefined
        setSelectedTags(prev => {
          const withoutRating = prev.filter(t => !ratingIdSet.has(t.id) && !RATING_TAG_NAMES.has(t.name))
          return matchedRatingTag
            ? [{ id: matchedRatingTag.id, name: matchedRatingTag.name, isRating: true }, ...withoutRating]
            : withoutRating
        })
      }
    }).catch((reason: Error) => setNotice(reason.message))
    bridge.tagSuggestions(movie.id).then(setTagSuggestions).catch(() => setTagSuggestions([]))
  }
  const saveTags = () => {
    if (!movie) return
    const current = new Set((movie.tags ?? []).map((item) => item.id))
    const selected = new Set(selectedTags.map((item) => item.id))
    mutate(bridge.updateMovieTags(movie.id, [...selected].filter((tag) => !current.has(tag)), [...current].filter((tag) => !selected.has(tag))), true)
    setTagDialog(false)
  }
  const toggleSelectedTag = (tag: NamedItem) => {
    setSelectedTags((value) => {
      if (value.some((item) => item.id === tag.id)) return value.filter((item) => item.id !== tag.id)
      const ratingIds = new Set(tagGroups.flatMap(group => group.tags.filter(item => item.isRating).map(item => item.id)))
      return ratingIds.has(tag.id) ? [...value.filter(item => !ratingIds.has(item.id)), tag] : [...value, tag]
    })
  }
  const openActors = () => {
    if (!movie) return
    setSelectedActors(movie.actors ?? [])
    setActorOptions(movie.actors ?? [])
    setActorSearch('')
    setMovieActorRecs([])
    setActorDialog(true)
    void bridge.actorRecommendations(movie.id, 12)
      .catch(() => [])
      .then((recs) => setMovieActorRecs(recs))
  }
  const addQuickActor = async (name: string, existingId?: number) => {
    const cleanName = name.trim()
    if (!cleanName || creatingInlineActor) return
    if (existingId) {
      const next = { id: existingId, name: cleanName }
      setSelectedActors(curr => curr.some(a => a.id === existingId) ? curr : [...curr, next])
      setActorOptions(curr => curr.some(a => a.id === existingId) ? curr : [next, ...curr])
      setMovieActorRecs(curr => curr.filter(r => r.name !== name))
      if (actorSearch.trim().toLowerCase() === cleanName.toLowerCase()) setActorSearch('')
      return
    }
    setCreatingInlineActor(true)
    try {
      const created = await bridge.createActor({ name: cleanName, autoLinkMatchedMovies: true })
      const next = { id: created.id, name: cleanName }
      setSelectedActors(curr => curr.some(a => a.id === created.id) ? curr : [...curr, next])
      setActorOptions(curr => curr.some(a => a.id === created.id) ? curr : [next, ...curr])
      setMovieActorRecs(curr => curr.filter(r => r.name.toLowerCase() !== cleanName.toLowerCase()))
      if (actorSearch.trim().toLowerCase() === cleanName.toLowerCase()) setActorSearch('')
      setNotice(created.message)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '新建演员失败。')
    } finally {
      setCreatingInlineActor(false)
    }
  }
  const saveActors = async () => {
    if (!movie || savingActors || creatingInlineActor) return
    setSavingActors(true)
    setBusy(true)
    try {
      const targetMovieId = movie.id
      let finalActors = [...selectedActors]
      const pendingName = actorSearch.trim()
      if (pendingName && !finalActors.some(a => a.name.toLowerCase() === pendingName.toLowerCase())) {
        let matched = actorOptions.find(o => o.name.toLowerCase() === pendingName.toLowerCase())
        if (!matched) {
          const searchResult = await bridge.entities('actors', pendingName, 'name', 20, 0).catch(() => ({ items: [] as NamedItem[] }))
          matched = searchResult.items.find(item => item.name.toLowerCase() === pendingName.toLowerCase())
        }
        if (matched) {
          finalActors = [...finalActors, matched]
        } else {
          const created = await bridge.createActor({ name: pendingName, autoLinkMatchedMovies: true })
          const createdActor = { id: created.id, name: pendingName }
          finalActors = [...finalActors, createdActor]
          setActorOptions(curr => curr.some(a => a.id === createdActor.id) ? curr : [createdActor, ...curr])
        }
      }
      setActorSearch('')
      setSelectedActors(finalActors)
      await bridge.setMovieActors(targetMovieId, finalActors.map((item) => item.id))
      invalidateMovieDetailCache(targetMovieId)
      const fresh = await bridge.movie(targetMovieId)
      if (movieRef.current?.id === targetMovieId) setMovie(fresh)
      setNotice('已保存')
      setActorDialog(false)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '保存演员关系失败。')
    } finally {
      setSavingActors(false)
      setBusy(false)
    }
  }
  const previewDelete = (forceMetadataOnly = false) => {
    if (!movie) return
    if (!forceMetadataOnly && selectedFile && playableFiles.length > 1) {
      previewDeleteMediaFile(selectedFile)
      return
    }
    const command = forceMetadataOnly || isReadOnlyLibrary || (selectedIsCloud && !selectedIsRemoteCloud)
      ? { movieIds: [movie.id], mode: 'metadata', deleteDatabaseInfo: true } satisfies SafeDeletePreviewCommand
      : { movieIds: [movie.id], mode: 'permanent', deleteDatabaseInfo: true } satisfies SafeDeletePreviewCommand
    setDeleteCommand(command)
  }
  const observeSingleFileDelete = useTaskResult(
    () => {
      const targetId = singleFileDeleteMovieIdRef.current
      singleFileDeleteMovieIdRef.current = undefined
      if (targetId) {
        invalidateMovieDetailCache(targetId)
        if (movieRef.current?.id === targetId) void loadMovie(targetId)
      }
      setNotice('已删除所选关联文件，影片与其余文件已保留。')
    },
    (message) => {
      singleFileDeleteMovieIdRef.current = undefined
      setNotice(message)
    },
  )
  const previewDeleteMediaFile = (file: PlaybackFile) => {
    if (!movie) return
    setMediaFileContext(undefined)
    const singleFileMode = serverDeleteCaps.permanentDelete || !serverDeleteCaps.recycleBin ? 'permanent' : 'media'
    setDeleteCommand({ movieIds: [movie.id], mode: singleFileMode, deleteDatabaseInfo: true, preserveMovies: true, mediaFileIds: [file.id] })
  }
  const setPrimaryMediaFile = (file: PlaybackFile) => {
    if (!movie) return
    setMediaFileContext(undefined)
    mutate(bridge.setPrimaryMediaFile(movie.id, file.id), true)
  }
  const closeDeleteDialog = () => {
    setDeleteCommand(undefined)
  }
  const handleDeleteLaunched = (result: { taskId: number; message: string }) => {
    const isSingleFile = Boolean(deleteCommand?.preserveMovies)
    const targetMovieId = deleteCommand?.movieIds[0]
    closeDeleteDialog()
    if (isSingleFile) {
      singleFileDeleteMovieIdRef.current = targetMovieId
      observeSingleFileDelete(result.taskId)
      setNotice(`${result.message} 完成后将自动刷新关联文件列表。`)
      return
    }
    navigate('/media', { replace: true })
    window.setTimeout(() => setNotice(`${result.message} 可在任务中心查看结果。`), 0)
  }
  const openViewer = (items: ImageAsset[], index: number) => {
    setViewerItems(items)
    setViewerIndex(index)
    setZoom(1)
  }
  const enterFullscreen = () => {
    if (viewerImageRef.current && !document.fullscreenElement) void viewerImageRef.current.requestFullscreen()
  }
  const onImageTabChange = (_: unknown, value: 'stills' | 'screenshots' | 'gifs' | null) => {
    if (!value) return
    if (movie?.id) lastTabMovieId.current = movie.id
    setImageTab(value)
  }
  const selectedTagIds = useMemo(() => new Set(selectedTags.map((tag) => tag.id)), [selectedTags])
  useEffect(() => {
    if (!tagDialog) return
    const place = () => {
      if (window.innerWidth < 900 || window.innerHeight < 540) {
        setTagDialogLayout({ top: 12, left: 8, width: window.innerWidth - 16, height: window.innerHeight - 24 })
        return
      }
      const rect = detailInfoRef.current?.getBoundingClientRect()
      if (!rect) return
      const width = Math.min(window.innerWidth - 16, Math.max(280, rect.width - 8))
      const left = Math.max(8, Math.min(rect.left + 4, window.innerWidth - width - 8))
      // Keep the tag picker above the detail action bar so it does not cover
      // the return/play/sync/navigation controls at the bottom of the panel.
      const top = Math.max(8, Math.min(rect.top + 12, window.innerHeight - 360))
      const actionBarHeight = actionBarRef.current?.offsetHeight ?? 68
      const height = Math.max(280, Math.min(rect.height - actionBarHeight - 20, window.innerHeight - top - 8))
      setTagDialogLayout({ top, left, width, height })
    }
    const onScroll = (event: Event) => {
      if (event.target instanceof HTMLElement && event.target.closest('.MuiDialog-root')) return
      place()
    }
    place()
    window.addEventListener('resize', place)
    window.addEventListener('scroll', onScroll, true)
    return () => { window.removeEventListener('resize', place); window.removeEventListener('scroll', onScroll, true) }
  }, [tagDialog])
  const hasMovie = Boolean(movie)
  useEffect(() => {
    const element = heroGridRef.current
    const leftElement = leftHeroRef.current
    if (!element) return
    let rafId: number | undefined
    const applyHeight = () => {
      rafId = undefined
      const gridWidth = Math.round(element.clientWidth)
      if (gridWidth > 0) {
        const leftWidth = leftElement ? Math.round(leftElement.getBoundingClientRect().width) : 0
        const estimatedLeft = leftWidth > 200 ? leftWidth : Math.max(320, gridWidth - Math.min(600, Math.max(380, Math.round(gridWidth * 0.44))) - 12)
        const nextHero = Math.round(Math.max(320, estimatedLeft * 9 / 16))
        setPreservedHeroHeight(prev => (prev !== undefined && Math.abs(prev - nextHero) <= 1) ? prev : nextHero)
      }
      if (leftElement) {
        const measured = Math.round(leftElement.getBoundingClientRect().height)
        if (measured > 0) {
          setLeftColumnHeight(prev => (prev !== undefined && Math.abs(prev - measured) <= 1) ? prev : measured)
        }
      }
    }
    const scheduleUpdate = () => {
      if (rafId !== undefined) return
      rafId = window.requestAnimationFrame(applyHeight)
    }
    applyHeight()
    const observer = new ResizeObserver(scheduleUpdate)
    observer.observe(element)
    if (leftElement) observer.observe(leftElement)
    return () => {
      observer.disconnect()
      if (rafId !== undefined) window.cancelAnimationFrame(rafId)
    }
  }, [hasMovie])
  const heroColumns = { xs: '1fr', lg: 'minmax(0, 1fr) minmax(380px, 44%)', xl: 'minmax(0, 1fr) minmax(480px, 600px)' }
  const isSyncing = Boolean(syncTask && syncTargetMovieIdRef.current === movie?.id)
  const syncButtonLabel = isSyncing
    ? (syncTask && syncTask.progress > 0 ? `同步 ${Math.round(syncTask.progress)}%` : '同步中…')
    : '重新同步'
  const syncStageTooltip = isSyncing && syncTask?.stage ? `当前同步阶段：${syncTask.stage}` : ''
  const screenshotButtonLabel = isGeneratingScreenshots
    ? (screenshotTask && screenshotTask.progress > 0 ? `截图中 ${Math.round(screenshotTask.progress)}%` : '截图中…')
    : '生成截图'
  useEffect(() => {
    if (!movie?.description) {
      setDescriptionOverflow(false)
      return
    }
    if (descriptionExpanded) return
    const textEl = descriptionRef.current?.firstElementChild
    if (textEl instanceof HTMLElement) {
      setDescriptionOverflow(textEl.scrollWidth > textEl.clientWidth + 1)
    }
  }, [movie?.id, movie?.description, descriptionExpanded, leftColumnHeight])
  const currentHeroIndex = displayedImages.findIndex((asset) => asset.url === displayedHeroImageUrl)
  const stepHeroImage = (delta: -1 | 1) => {
    if (displayedImages.length <= 1) return
    const startIndex = currentHeroIndex >= 0 ? currentHeroIndex : 0
    const nextIndex = (startIndex + delta + displayedImages.length) % displayedImages.length
    const nextAsset = displayedImages[nextIndex]
    if (!nextAsset?.url) return
    setHeroOverrideUrl(nextAsset.id === 0 || nextAsset.url === heroImageUrl ? undefined : nextAsset.url)
    setPosterFailed(false)
  }
  const headerSubtitle = movie
    ? (isNonStandardLibrary ? (primaryFile?.fileName || movie.title || '') : (movie.title || movie.originalTitle || movie.code || `影片 ${movie.id}`))
    : ''
  const looksForeignForTranslate = (text?: string | null) => {
    const value = (text ?? '').trim()
    if (!value) return false
    if (/[\u3040-\u30ff\uac00-\ud7af]/.test(value)) return true
    const withoutCodes = value.replace(/[A-Z]{2,10}-\d{2,6}/gi, '').trim()
    return /[a-zA-Z]{4,}/.test(withoutCodes) && !/[\u4e00-\u9fff]/.test(withoutCodes)
  }
  const canQuickTranslate = Boolean(
    movie && (looksForeignForTranslate(movie.title) || looksForeignForTranslate(movie.description))
  )
  const runQuickTranslate = async () => {
    if (!movie || translatingAi) return
    setTranslatingAi(true)
    try {
      const res = await bridge.translateMovie(movie.id, { translateTitle: true, translateDescription: true })
      invalidateMovieDetailCache(movie.id)
      await loadMovie(movie.id, ++loadSeq.current, { bypassCache: true })
      showToast({ message: res.message, severity: res.changed ? 'success' : 'info' })
    } catch (reason) {
      showToast({ message: reason instanceof Error ? reason.message : 'AI 翻译失败。', severity: 'error' })
    } finally {
      setTranslatingAi(false)
    }
  }
  const mobileInfoSummary = movie
    ? [movie.releaseDate ? date(movie.releaseDate) : '', movie.durationSeconds ? formatDuration(movie.durationSeconds) : '', primaryFile?.resolutionHeight ? `${primaryFile.resolutionHeight}P` : ''].filter(Boolean).join(' · ') || '发行日期、简介、厂商、标签'
    : ''
  const detailMetadataFields = movie ? <>
    <DetailFieldPair
      leftLabel="发行日期"
      left={<Typography variant="body2" sx={{ lineHeight: 1.7 }}>{date(movie.releaseDate)}</Typography>}
      rightLabel="时长"
      right={<Typography variant="body2" sx={{ lineHeight: 1.7 }}>{formatDuration(movie.durationSeconds)}</Typography>}
    />
    <DetailFieldPair
      leftLabel="文件大小"
      left={<Typography variant="body2" sx={{ lineHeight: 1.7 }}>{formatBytes(primaryFile?.fileSize)}{playableFiles.length > 1 ? ` · 共 ${playableFiles.length} 个文件` : ''}</Typography>}
      rightLabel="分辨率"
      right={<Typography variant="body2" sx={{ lineHeight: 1.7 }}>{primaryFile?.resolutionWidth && primaryFile?.resolutionHeight ? `${primaryFile.resolutionWidth} × ${primaryFile.resolutionHeight}` : (primaryFile?.extension ? primaryFile.extension.replace(/^\./, '').toUpperCase() : '未读取')}</Typography>}
    />
    <DetailField label="简介">
      <Stack direction="row" spacing={.75} sx={{ alignItems: 'flex-start', minWidth: 0 }}>
        <Box ref={descriptionRef} sx={{ flex: '1 1 auto', minWidth: 0 }}>
          <Typography
            component={movie.description && (descriptionOverflow || descriptionExpanded) ? 'button' : 'p'}
            type={movie.description && (descriptionOverflow || descriptionExpanded) ? 'button' : undefined}
            onClick={() => movie.description && (descriptionOverflow || descriptionExpanded) && setDescriptionExpanded(value => !value)}
            color="text.secondary"
            sx={{
              appearance: 'none',
              border: 0,
              bgcolor: 'transparent',
              color: 'text.secondary',
              cursor: movie.description && (descriptionOverflow || descriptionExpanded) ? 'pointer' : 'default',
              font: 'inherit',
              lineHeight: 1.7,
              p: 0,
              textAlign: 'left',
              whiteSpace: descriptionExpanded ? 'pre-wrap' : 'nowrap',
              overflow: 'hidden',
              textOverflow: descriptionExpanded ? 'clip' : 'ellipsis',
              width: '100%',
              display: 'block',
            }}
          >{movie.description || '暂无简介'}</Typography>
        </Box>
        {movie.description && (descriptionOverflow || descriptionExpanded) && (
          <Button
            size="small"
            variant="text"
            onClick={() => setDescriptionExpanded(value => !value)}
            sx={{ flexShrink: 0, minWidth: 0, px: .75, py: 0, lineHeight: 1.7 }}
          >
            {descriptionExpanded ? '收起' : '展开'}
          </Button>
        )}
      </Stack>
    </DetailField>
    <DetailFieldPair
      leftLabel="厂商"
      left={<InlineEntityList
        items={movie.studios}
        maxVisible={4}
        resetKey={movie.id}
        touchFavoriteMode={isMobile && mobileEntityFavMode}
        onToggleFavorite={(item) => toggleEntityFavorite('studio', item)}
        onItemContextMenu={(event, item) => openEntityContextMenu(event, 'studio', item)}
        onOpen={(item) => openFilteredWall('studioId', 'studioName', item)}
      />}
      rightLabel="导演"
      right={<InlineEntityList
        items={movie.directors}
        maxVisible={4}
        resetKey={movie.id}
        touchFavoriteMode={isMobile && mobileEntityFavMode}
        onToggleFavorite={(item) => toggleEntityFavorite('director', item)}
        onItemContextMenu={(event, item) => openEntityContextMenu(event, 'director', item)}
        onOpen={(item) => openFilteredWall('directorId', 'directorName', item)}
      />}
    />
    <DetailFieldPair
      leftLabel="系列"
      left={<InlineEntityList
        items={movie.series}
        maxVisible={4}
        resetKey={movie.id}
        touchFavoriteMode={isMobile && mobileEntityFavMode}
        onToggleFavorite={(item) => toggleEntityFavorite('series', item)}
        onItemContextMenu={(event, item) => openEntityContextMenu(event, 'series', item)}
        onOpen={(item) => openFilteredWall('seriesId', 'seriesName', item)}
      />}
      rightLabel="来源评分"
      right={movie.providerRating > 0
        ? <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', minHeight: 24 }}>
            <StarRoundedIcon sx={{ fontSize: 17, color: 'warning.main' }}/>
            <Typography variant="body2" sx={{ fontWeight: 700, lineHeight: 1.7 }}>{movie.providerRating.toFixed(1)}</Typography>
            <Typography variant="caption" color="text.secondary">/ 10</Typography>
          </Stack>
        : <Typography variant="body2" color="text.disabled" sx={{ lineHeight: 1.7 }}>暂无</Typography>}
    />
    <DetailField label="标签">
      <InlineEntityList
        items={movie.genres}
        maxVisible={isMobile ? 8 : 12}
        resetKey={movie.id}
        touchFavoriteMode={isMobile && mobileEntityFavMode}
        onToggleFavorite={(item) => toggleEntityFavorite('genre', item)}
        onItemContextMenu={(event, item) => openEntityContextMenu(event, 'genre', item)}
        onOpen={(item) => openFilteredWall('genreId', 'genreName', item)}
        trailing={isMobile && (movie.genres.length > 0 || movie.studios.length > 0 || movie.directors.length > 0 || movie.series.length > 0) ? (
          <Chip
            clickable
            size="small"
            variant={mobileEntityFavMode ? 'filled' : 'outlined'}
            color={mobileEntityFavMode ? 'warning' : 'default'}
            icon={mobileEntityFavMode ? <StarRoundedIcon sx={{ fontSize: 15 }}/> : <StarBorderRoundedIcon sx={{ fontSize: 15 }}/>}
            label={mobileEntityFavMode ? '完成星标' : '点选收藏'}
            onClick={() => setMobileEntityFavMode(value => !value)}
            sx={{ height: 26, fontWeight: 700 }}
          />
        ) : undefined}
      />
    </DetailField>
    <DetailField label="来源页"><SourceLink value={movie.sourceUrl} onOpen={(url) => capabilities.isWeb ? window.open(url, '_blank', 'noopener,noreferrer') : desktopPlatform.openUrl(url).catch((reason: Error) => setNotice(reason.message))}/></DetailField>
  </> : null

  return <Box sx={{ '@keyframes detailIn': { from: { opacity: 0, transform: 'translateY(10px)' }, to: { opacity: 1, transform: 'translateY(0)' } } }}>
    {error && <Alert severity="error" sx={{ mb: 1.5 }} action={<Stack direction="row" spacing={.75}>
      <Button color="inherit" size="small" onClick={() => { const movieId = Number(id); if (Number.isFinite(movieId)) { setError(''); void loadMovie(movieId).catch((reason: Error) => setError(reason.message)) } }}>重试</Button>
      <Button color="inherit" size="small" onClick={() => navigate(-1)}>返回</Button>
    </Stack>}>{error}</Alert>}
    {!movie && !error ? <Box sx={{ minHeight: 420, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box> : movie && <Stack spacing={1.75} sx={{ minWidth: 0, opacity: switching ? .65 : 1, transition: 'opacity .15s ease', animation: 'detailIn .24s ease both', '@media (prefers-reduced-motion: reduce)': { animation: 'none', transition: 'none' } }}>
      {isMobile && (
        <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', minWidth: 0 }}>
          <Button size="small" variant="text" startIcon={<ArrowBackRoundedIcon/>} onClick={() => navigate(-1)} sx={{ minWidth: 0, px: 0.75 }}>返回</Button>
          <Box sx={{ flex: 1 }}/>
          <IconButton size="small" aria-label="上一部" disabled={!neighbors.previousId} onClick={() => go(neighbors.previousId)}><NavigateBeforeRoundedIcon/></IconButton>
          <IconButton size="small" aria-label="下一部" disabled={!neighbors.nextId} onClick={() => go(neighbors.nextId)}><NavigateNextRoundedIcon/></IconButton>
          <IconButton size="small" aria-label="影片更多操作" onClick={(event) => setMobileMoreAnchor(event.currentTarget)}><MoreVertRoundedIcon/></IconButton>
          <Menu anchorEl={mobileMoreAnchor} open={Boolean(mobileMoreAnchor)} onClose={() => setMobileMoreAnchor(null)}>
            {!isNonStandardLibrary && [
              <MenuItem key="sync-auto" disabled={isSyncing} onClick={() => { setMobileMoreAnchor(null); syncMetadata() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><SyncRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="自动多源同步（补缺）"/>
              </MenuItem>,
              <MenuItem key="sync-candidate" onClick={() => { setMobileMoreAnchor(null); setCandidateDialogOpen(true) }}>
                <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="选择候选匹配…"/>
              </MenuItem>,
              <MenuItem key="sync-force" disabled={isSyncing} onClick={() => { setMobileMoreAnchor(null); rescrapeMetadata() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><WarningAmberRoundedIcon fontSize="small" color="warning"/></ListItemIcon>
                <ListItemText primary="强制覆盖重同步" sx={{ color: 'warning.main' }}/>
              </MenuItem>,
              <Divider key="sync-divider"/>,
            ]}
            <MenuItem disabled={busy || isGeneratingScreenshots} onClick={() => { setMobileMoreAnchor(null); generateScreenshots() }}>
              <ListItemIcon sx={{ minWidth: 32 }}><CameraAltRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary={screenshotButtonLabel}/>
            </MenuItem>
            <MenuItem disabled={busy || playableFiles.length === 0 || isReadOnlyLibrary || selectedIsCloud} onClick={() => { setMobileMoreAnchor(null); openRenameDialog() }}>
              <ListItemIcon sx={{ minWidth: 32 }}><DriveFileRenameOutlineRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary={isReadOnlyLibrary || selectedIsCloud ? '重命名（只读锁定）' : '重命名'}/>
            </MenuItem>
            <MenuItem disabled={busy} onClick={() => { setMobileMoreAnchor(null); setMetadataEditorOpen(true) }}>
              <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary="编辑元数据 / NFO"/>
            </MenuItem>
            <MenuItem disabled={busy} onClick={() => { setMobileMoreAnchor(null); setAiEnrichOpen(true) }}>
              <ListItemIcon sx={{ minWidth: 32 }}><AutoAwesomeRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary="AI 补全与翻译"/>
            </MenuItem>
            <MenuItem disabled={busy} onClick={() => { setMobileMoreAnchor(null); setAiVisionOpen(true) }}>
              <ListItemIcon sx={{ minWidth: 32 }}><ImageSearchRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary="AI 识图查番号"/>
            </MenuItem>
            <MenuItem disabled={busy} onClick={() => { setMobileMoreAnchor(null); openActors() }}>
              <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary="编辑演员"/>
            </MenuItem>
            {movie.numberRecognition && [
              <MenuItem key="reid" disabled={busy} onClick={() => { setMobileMoreAnchor(null); reidentifyNumber() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><RefreshRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="重新识别番号"/>
              </MenuItem>,
              <MenuItem key="manual-code" disabled={busy} onClick={() => { setMobileMoreAnchor(null); setManualNumber(movie.code || ''); setNumberDialog(true) }}>
                <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="修改番号"/>
              </MenuItem>,
            ]}
            <Divider/>
            <MenuItem onClick={() => { setMobileMoreAnchor(null); previewDelete() }}>
              <ListItemIcon sx={{ minWidth: 32 }}><DeleteOutlineRoundedIcon fontSize="small" color="error"/></ListItemIcon>
              <ListItemText primary={isReadOnlyLibrary ? '仅从资料库移除' : selectedIsRemoteCloud ? '删除影片 / 网盘文件' : selectedIsCloud ? '仅从资料库移除' : '永久删除原始影片'} sx={{ color: 'error.main' }}/>
            </MenuItem>
          </Menu>
        </Stack>
      )}
      <Box sx={{ position: 'relative' }}>
        {!isMobile && displayedHeroImageUrl && !posterFailed && (
          <Box aria-hidden="true" sx={{ position: 'absolute', inset: 0, borderRadius: { xs: 2, md: 3 }, pointerEvents: 'none', zIndex: 0, overflow: 'hidden' }}>
            <Box sx={{ position: 'absolute', inset: -24, filter: 'blur(42px) saturate(145%)', transform: 'scale(1.1)', opacity: (theme) => theme.palette.mode === 'dark' ? 0.28 : 0.14 }}>
              <SmartImage src={displayedHeroImageUrl} alt="" eager fit="cover" bgcolor="transparent"/>
            </Box>
            <Box sx={(theme) => ({ position: 'absolute', inset: 0, background: `linear-gradient(180deg, ${alpha(theme.palette.background.default, 0.25)} 0%, ${theme.palette.background.default} 100%)` })}/>
          </Box>
        )}
      <Box ref={heroGridRef} sx={{ position: 'relative', zIndex: 1, display: 'grid', gridTemplateColumns: heroColumns, gap: 1.5, minWidth: 0, alignItems: 'start' }}>
        <Stack ref={leftHeroRef} spacing={{ xs: 1, md: 1.75 }} sx={{ minWidth: 0 }}>
          <Tooltip title={isMobile ? '' : (displayedHeroImageUrl && !posterFailed ? '点击查看大图' : '')} placement="bottom">
            <Box
              onClick={(event) => {
                if ((event.target as HTMLElement | null)?.closest('.hero-nav-zone, button')) return
                if (!displayedHeroImageUrl || posterFailed) return
                const list = displayedImages.length ? displayedImages : (defaultHeroAsset ? [defaultHeroAsset] : [])
                const index = Math.max(0, list.findIndex((asset) => asset.url === displayedHeroImageUrl))
                if (list.length) openViewer(list, index)
              }}
              sx={{ position: 'relative', aspectRatio: { xs: '16 / 9', xl: 'auto' }, height: { xl: preservedHeroHeight ? `${preservedHeroHeight}px` : undefined }, minHeight: { xs: 180, md: 360 }, bgcolor: 'background.default', display: 'grid', placeItems: 'center', overflow: 'hidden', border: 1, borderColor: 'divider', borderRadius: 2.5, boxShadow: (theme) => `0 16px 38px ${alpha(theme.palette.common.black, theme.palette.mode === 'dark' ? .46 : .14)}`, cursor: displayedHeroImageUrl && !posterFailed ? 'zoom-in' : 'default', '&:hover .hero-nav-btn, &:focus-within .hero-nav-btn': { opacity: 0.96 } }}
            >
              {displayedHeroImageUrl && !posterFailed ? <SmartImage src={displayedHeroImageUrl} alt={movie.code || movie.title || ''} fit="contain" eager fetchPriority="high" bgcolor="background.default" onError={() => setPosterFailed(true)}/> : <Typography color="text.disabled">{posterFailed ? '图片损坏或不可用' : '暂无图片'}</Typography>}
              {heroOverrideUrl && (
                <Button
                  size="small"
                  variant="contained"
                  onClick={(event) => {
                    event.stopPropagation()
                    setHeroOverrideUrl(undefined)
                    setPosterFailed(false)
                  }}
                  sx={(theme) => ({
                    position: 'absolute',
                    top: 10,
                    left: 10,
                    zIndex: 2,
                    minHeight: 28,
                    px: 1.25,
                    py: .25,
                    borderRadius: 999,
                    bgcolor: alpha(theme.palette.common.black, 0.65),
                    color: theme.palette.common.white,
                    backdropFilter: 'blur(4px)',
                    '&:hover': { bgcolor: alpha(theme.palette.common.black, 0.82) },
                  })}
                >
                  返回封面
                </Button>
              )}
              {displayedImages.length > 1 && !posterFailed && <>
                <Box
                  className="hero-nav-zone"
                  onPointerDown={(event) => event.stopPropagation()}
                  onMouseDown={(event) => event.stopPropagation()}
                  onClick={(event) => { event.preventDefault(); event.stopPropagation(); stepHeroImage(-1) }}
                  sx={{
                    position: 'absolute',
                    left: 0,
                    top: '18%',
                    height: '64%',
                    width: { xs: 52, md: 68 },
                    zIndex: 3,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    cursor: 'pointer',
                  }}
                >
                  <IconButton
                    className="hero-nav-btn"
                    aria-label="上一张预览图"
                    onPointerDown={(event) => event.stopPropagation()}
                    onMouseDown={(event) => event.stopPropagation()}
                    onClick={(event) => { event.preventDefault(); event.stopPropagation(); stepHeroImage(-1) }}
                    sx={(theme) => ({
                      width: 44,
                      height: 44,
                      opacity: 0.72,
                      transition: 'opacity .15s ease, background-color .15s ease, transform .15s ease',
                      bgcolor: alpha(theme.palette.common.black, 0.58),
                      border: '1px solid rgba(255,255,255,0.22)',
                      color: theme.palette.common.white,
                      '&:hover': { opacity: 1, bgcolor: alpha(theme.palette.common.black, 0.85), transform: 'scale(1.06)' },
                    })}
                  >
                    <NavigateBeforeRoundedIcon sx={{ fontSize: 28 }}/>
                  </IconButton>
                </Box>
                <Box
                  className="hero-nav-zone"
                  onPointerDown={(event) => event.stopPropagation()}
                  onMouseDown={(event) => event.stopPropagation()}
                  onClick={(event) => { event.preventDefault(); event.stopPropagation(); stepHeroImage(1) }}
                  sx={{
                    position: 'absolute',
                    right: 0,
                    top: '18%',
                    height: '64%',
                    width: { xs: 52, md: 68 },
                    zIndex: 3,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    cursor: 'pointer',
                  }}
                >
                  <IconButton
                    className="hero-nav-btn"
                    aria-label="下一张预览图"
                    onPointerDown={(event) => event.stopPropagation()}
                    onMouseDown={(event) => event.stopPropagation()}
                    onClick={(event) => { event.preventDefault(); event.stopPropagation(); stepHeroImage(1) }}
                    sx={(theme) => ({
                      width: 44,
                      height: 44,
                      opacity: 0.72,
                      transition: 'opacity .15s ease, background-color .15s ease, transform .15s ease',
                      bgcolor: alpha(theme.palette.common.black, 0.58),
                      border: '1px solid rgba(255,255,255,0.22)',
                      color: theme.palette.common.white,
                      '&:hover': { opacity: 1, bgcolor: alpha(theme.palette.common.black, 0.85), transform: 'scale(1.06)' },
                    })}
                  >
                    <NavigateNextRoundedIcon sx={{ fontSize: 28 }}/>
                  </IconButton>
                </Box>
              </>}
              {displayedImages.length > 1 && currentHeroIndex >= 0 && !posterFailed && (
                <Typography
                  variant="caption"
                  sx={(theme) => ({
                    position: 'absolute',
                    bottom: 10,
                    right: 10,
                    zIndex: 2,
                    px: 1,
                    py: .25,
                    borderRadius: 999,
                    pointerEvents: 'none',
                    bgcolor: alpha(theme.palette.common.black, 0.62),
                    color: theme.palette.common.white,
                    backdropFilter: 'blur(4px)',
                    fontWeight: 700,
                    lineHeight: 1.4,
                  })}
                >
                  {`${currentHeroIndex + 1} / ${displayedImages.length}`}
                </Typography>
              )}
            </Box>
          </Tooltip>
          <DetailImageRail imageTab={imageTab} stillsCount={stills.length} screenshotsCount={screenshots.length} gifsCount={gifs.length} displayedImages={displayedImages} activeImageUrl={displayedHeroImageUrl} defaultHeroUrl={heroImageUrl} onImageTabChange={onImageTabChange} onUploadForTab={(tab) => void uploadMovieGalleryAsset(tab)} onSelect={(asset) => { setHeroOverrideUrl(asset.id === 0 || asset.url === heroImageUrl ? undefined : asset.url); setPosterFailed(false) }} onOpenViewer={(index) => openViewer(displayedImages, index)} onScreenshotContextMenu={(event, asset) => { event.preventDefault(); event.stopPropagation(); setScreenshotContext({ asset, x: event.clientX, y: event.clientY }) }} onSetScreenshotTarget={(asset, target) => void setScreenshotAsDisplay(asset, target)} busy={busy}/>
        </Stack>
        <Box
          ref={detailInfoRef}
          sx={{
            minWidth: 0,
            display: 'flex',
            flexDirection: 'column',
            height: { xl: leftColumnHeight ? `${leftColumnHeight}px` : undefined },
            overflow: { xl: 'hidden' },
            border: 1,
            borderColor: 'divider',
            borderRadius: 2.5,
            bgcolor: (theme) => theme.palette.mode === 'dark' ? 'rgba(19,24,35,.92)' : 'rgba(255,255,255,.94)',
            boxShadow: (theme) => `0 12px 32px ${alpha(theme.palette.common.black, theme.palette.mode === 'dark' ? .36 : .08)}`,
          }}
        >
          <Stack
            spacing={.75}
            sx={{
              minWidth: 0,
              flex: { xl: '1 1 auto' },
              minHeight: 0,
              overflowY: { xl: 'auto' },
              px: { xs: 1.5, md: 2.5 },
              pt: { xs: 1.5, md: 2.5 },
              pb: 1.5,
              scrollbarWidth: 'thin',
            }}
          >
            <Box sx={{ minWidth: 0 }}>
              <Stack direction="row" spacing={.75} sx={{ alignItems: 'center', minWidth: 0 }}>
                <Typography variant="h5" sx={{ fontWeight: 850, minWidth: 0, overflowWrap: 'anywhere' }}>{isNonStandardLibrary ? (movie.title || movie.originalTitle || primaryFile?.fileName || `影片 ${movie.id}`) : (movie.code || '番号未知')}</Typography>
                {!isNonStandardLibrary && movie.code && (
                  <Tooltip title="复制番号">
                    <IconButton size="small" aria-label="复制番号" onClick={() => copyText(movie.code, '已复制番号')} sx={{ color: 'text.secondary' }}>
                      <ContentCopyRoundedIcon sx={{ fontSize: 16 }}/>
                    </IconButton>
                  </Tooltip>
                )}
                {primaryFile?.sourceType === 'RemoteMount' && <Chip size="small" color="info" variant="outlined" label="网盘挂载 · 防风控"/>}
                {primaryFile?.sourceType === 'RemoteCloud' && <Chip size="small" color="info" variant="outlined" label="远程网盘"/>}
                {movie.playCount > 0 && (
                  <Typography variant="caption" color="text.secondary" sx={{ flexShrink: 0, px: 1, py: .25, borderRadius: 999, bgcolor: 'action.hover', fontWeight: 700 }}>
                    {`已播 ${movie.playCount} 次`}
                  </Typography>
                )}
                {isReadOnlyLibrary && (
                  <Chip size="small" color="info" variant="outlined" label="只读资料库" sx={{ flexShrink: 0, fontWeight: 700 }}/>
                )}
              </Stack>
              <Stack direction="row" spacing={.5} sx={{ mt: .75, alignItems: 'flex-start', minWidth: 0 }}>
                <Typography variant="body2" color="text.secondary" sx={{ lineHeight: 1.7, overflowWrap: 'anywhere', minWidth: 0, flex: '0 1 auto' }}>
                  {headerSubtitle}
                </Typography>
                {headerSubtitle && (
                  <Tooltip title={isNonStandardLibrary ? '复制文件名' : '复制片名'}>
                    <IconButton
                      size="small"
                      aria-label={isNonStandardLibrary ? '复制文件名' : '复制片名'}
                      onClick={() => copyText(headerSubtitle, isNonStandardLibrary ? '已复制文件名' : '已复制片名')}
                      sx={{ color: 'text.secondary', p: .3, mt: '2px', flexShrink: 0 }}
                    >
                      <ContentCopyRoundedIcon sx={{ fontSize: 15 }}/>
                    </IconButton>
                  </Tooltip>
                )}
                {canQuickTranslate && (
                  <Tooltip title={aiStatus?.configured ? '使用 AI 将外语标题/简介快速译为中文（保留原片名）' : '请先在 AI 智能助手页配置模型'}>
                    <span>
                      <Button
                        size="small"
                        variant="text"
                        disabled={translatingAi || !aiStatus?.configured}
                        startIcon={translatingAi ? <CircularProgress size={13}/> : <TranslateRoundedIcon sx={{ fontSize: 15 }}/>}
                        onClick={() => void runQuickTranslate()}
                        sx={{ px: .75, py: .15, minHeight: 24, flexShrink: 0, fontSize: '0.75rem', whiteSpace: 'nowrap' }}
                      >
                        {translatingAi ? '翻译中…' : '译为中文'}
                      </Button>
                    </span>
                  </Tooltip>
                )}
              </Stack>
              {isMobile && (
                <>
                  <Stack direction="row" spacing={1} sx={{ mt: 1 }}>
                    <Button variant="contained" fullWidth startIcon={<PlayArrowRoundedIcon/>} onClick={play} sx={{ minHeight: 38, fontWeight: 800 }}>播放影片</Button>
                    {capabilities.isWeb && (
                      <Button
                        variant="outlined"
                        endIcon={<ArrowDropDownRoundedIcon/>}
                        onClick={(event) => setWebPlayerMenuAnchor(event.currentTarget)}
                        sx={{ minHeight: 38, flexShrink: 0, whiteSpace: 'nowrap' }}
                      >
                        外部
                      </Button>
                    )}
                    {!isNonStandardLibrary && (
                      <Button
                        variant="outlined"
                        startIcon={<SyncRoundedIcon/>}
                        endIcon={!isSyncing ? <ArrowDropDownRoundedIcon/> : undefined}
                        disabled={isSyncing}
                        onClick={(event) => setSyncMenuAnchor(event.currentTarget)}
                        sx={{ minHeight: 38, flexShrink: 0, whiteSpace: 'nowrap' }}
                      >
                        {isSyncing ? syncButtonLabel : '同步'}
                      </Button>
                    )}
                  </Stack>
                  <Box sx={{ mt: 0.85, px: 1.1, py: 0.55, borderRadius: 1.75, bgcolor: 'action.hover', display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 0.75 }}>
                    <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', minWidth: 0 }}>
                      <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700, flexShrink: 0 }}>收藏评分</Typography>
                      <Rating value={movie.userRatingSet ? movie.userRating : 0} precision={1} size="medium" onChange={(_, value) => saveRating(value)} sx={{ '& .MuiRating-icon': { p: 0.15 } }}/>
                      {movie.userRatingSet && (
                        <Chip size="small" color="warning" label="已收藏" sx={{ height: 20, fontSize: '0.68rem', fontWeight: 700 }}/>
                      )}
                    </Stack>
                    {movie.userRatingSet && (
                      <Button size="small" variant="text" onClick={() => saveRating(null)} sx={{ minWidth: 0, px: 0.75, py: 0, minHeight: 24, fontSize: '0.72rem', flexShrink: 0 }}>清除</Button>
                    )}
                  </Box>
                </>
              )}
            </Box>
            {!isNonStandardLibrary && !isSyncing && movie.lastSyncFailure && (syncFailureDismissTick >= 0) && !isSyncFailureDismissed(movie.id, movie.lastSyncFailure) && (
              <Alert
                severity={movie.lastSyncFailure.category === 'NotFound' ? 'info' : 'warning'}
                sx={{ '& .MuiAlert-message': { minWidth: 0, flex: 1 } }}
                action={
                  <IconButton
                    size="small"
                    color="inherit"
                    aria-label="关闭同步失败提示"
                    title="关闭（仅隐藏本次提示，不删除任务记录）"
                    onClick={() => {
                      if (!movie.lastSyncFailure) return
                      dismissSyncFailure(movie.id, movie.lastSyncFailure)
                      setSyncFailureDismissTick(tick => tick + 1)
                    }}
                  >
                    <CloseRoundedIcon fontSize="small"/>
                  </IconButton>
                }
              >
                <Typography variant="body2" sx={{ fontWeight: 750, overflowWrap: 'anywhere' }}>
                  上次同步：{movie.lastSyncFailure.provider ? `${movie.lastSyncFailure.provider} · ` : ''}{movie.lastSyncFailure.label}
                </Typography>
                <Typography variant="caption" component="div" color="text.secondary">
                  {[
                    movie.lastSyncFailure.proxyMode ? `代理模式：${movie.lastSyncFailure.proxyMode}` : '',
                    movie.lastSyncFailure.httpStatus ? `HTTP ${movie.lastSyncFailure.httpStatus}` : '',
                    movie.lastSyncFailure.category ? `分类：${movie.lastSyncFailure.category}` : '',
                  ].filter(Boolean).join(' · ')}
                </Typography>
                <Typography variant="caption" component="div" color="text.secondary">
                  {movie.lastSyncFailure.advice}
                </Typography>
                {movie.lastSyncFailure.detail && (
                  <Box component="details" sx={{ mt: 0.5 }}>
                    <Typography component="summary" variant="caption" sx={{ cursor: 'pointer', color: 'text.secondary' }}>
                      查看技术详情
                    </Typography>
                    <Typography variant="caption" sx={{ display: 'block', mt: 0.25, overflowWrap: 'anywhere', color: 'text.secondary' }}>
                      {movie.lastSyncFailure.detail}
                    </Typography>
                  </Box>
                )}
                <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center', mt: 0.75 }}>
                  <Button size="small" variant="outlined" color="inherit" onClick={() => setCandidateDialogOpen(true)}>选择候选</Button>
                  <Button size="small" variant="text" color="inherit" onClick={() => navigate('/settings?section=plugins')}>网络代理 / 插件</Button>
                  <Button size="small" variant="text" color="inherit" onClick={() => navigate('/settings?section=plugins')}>部署面板</Button>
                  <Button size="small" variant="outlined" color="inherit" onClick={() => syncMetadata()}>重试</Button>
                </Stack>
              </Alert>
            )}
            {isMobile ? (
              <>
                <DetailField label="我的标签">
                  <InlineEntityList
                    items={movie.tags}
                    maxVisible={isMobile ? 8 : 12}
                    resetKey={movie.id}
                    onOpen={(item) => openFilteredWall('customTagId', 'customTagName', item)}
                    trailing={
                      <Button
                        size="small"
                        variant="outlined"
                        startIcon={<AddRoundedIcon sx={{ fontSize: 16 }}/>}
                        onClick={openTags}
                        sx={{ borderStyle: 'dashed', borderRadius: 1, minHeight: 26, px: 0.85, py: .15, fontWeight: 700 }}
                      >
                        {movie.tags.length ? '添加' : '添加标签'}
                      </Button>
                    }
                  />
                </DetailField>
                <Box sx={{ borderBottom: 1, borderColor: 'divider', py: 0.25 }}>
                  <Stack
                    component="button"
                    type="button"
                    direction="row"
                    onClick={() => setMobileInfoOpen(value => !value)}
                    sx={{
                      appearance: 'none', border: 0, bgcolor: 'transparent', width: '100%', textAlign: 'left',
                      py: 0.5, alignItems: 'center', justifyContent: 'space-between', gap: 1, cursor: 'pointer', color: 'inherit', font: 'inherit',
                    }}
                  >
                    <Box sx={{ minWidth: 0 }}>
                      <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>详细信息</Typography>
                      {!mobileInfoOpen && (
                        <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>
                          {mobileInfoSummary}
                        </Typography>
                      )}
                    </Box>
                    <Stack direction="row" spacing={0.25} sx={{ alignItems: 'center', flexShrink: 0, color: 'text.secondary' }}>
                      <Typography variant="caption">{mobileInfoOpen ? '收起' : '展开'}</Typography>
                      {mobileInfoOpen ? <ExpandLessRoundedIcon fontSize="small"/> : <ExpandMoreRoundedIcon fontSize="small"/>}
                    </Stack>
                  </Stack>
                  <Collapse in={mobileInfoOpen}>
                    <Box sx={{ pt: 0.25 }}>
                      <DetailField label="演员">
                        <DetailActorRail
                          actors={movie.actors}
                          onOpen={(actorId) => navigate(`/actors/${actorId}`)}
                          onToggleFavorite={(actor) => toggleEntityFavorite('actor', actor)}
                          onContextMenu={(event, actor) => openEntityContextMenu(event, 'actor', actor)}
                        />
                      </DetailField>
                      {detailMetadataFields}
                    </Box>
                  </Collapse>
                </Box>
              </>
            ) : (
              <>
                <DetailField label="演员">
                  <DetailActorRail
                    actors={movie.actors}
                    onOpen={(actorId) => navigate(`/actors/${actorId}`)}
                    onEdit={openActors}
                    onToggleFavorite={(actor) => toggleEntityFavorite('actor', actor)}
                    onContextMenu={(event, actor) => openEntityContextMenu(event, 'actor', actor)}
                  />
                </DetailField>
                {detailMetadataFields}
                <DetailField label="收藏评分">
                  <FavoriteRatingControl
                    value={movie.userRatingSet ? movie.userRating : 0}
                    onChange={(value) => saveRating(value)}
                    size="large"
                    showHint
                    shortcutTip={shortcutsEnabled ? '快捷键：按 1–5 收藏评分，按 0 清除评分' : undefined}
                  />
                </DetailField>
                <DetailField label="我的标签">
                  <InlineEntityList
                    items={movie.tags}
                    maxVisible={isMobile ? 8 : 12}
                    resetKey={movie.id}
                    onOpen={(item) => openFilteredWall('customTagId', 'customTagName', item)}
                    trailing={
                      <Button
                        size="small"
                        variant="outlined"
                        startIcon={<AddRoundedIcon sx={{ fontSize: 16 }}/>}
                        onClick={openTags}
                        sx={{ borderStyle: 'dashed', borderRadius: 1, minHeight: 28, px: 1, py: .2, fontWeight: 700 }}
                      >
                        {movie.tags.length ? '添加' : '添加标签'}
                      </Button>
                    }
                  />
                </DetailField>
                <Box sx={{ height: { xs: 0, md: 18 } }}/>
              </>
            )}
            {playableFiles.length > 1 && <Box sx={{ minWidth: 0, p: 1.25, border: 1, borderColor: 'divider', borderRadius: 1 }}>
              <SectionTitle icon={<FolderRoundedIcon/>} title="关联文件"/>
              <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 76px), 1fr))', maxWidth: 568, maxHeight: 220, overflowY: 'auto', pr: 0.25, gap: .75, minWidth: 0 }}>
                {playableFiles.map((file) => {
                  const isPlaying = Boolean(activePlayback && activePlayback.movieId === movie.id && (activePlayback.mediaFileId === file.id || (activePlayback.mediaFileId === 0 && file.primary)))
                  const isSelected = primaryFile?.id === file.id
                  const labelMeta = playbackLabels.get(file.id)
                  const fileLabel = labelMeta?.label || (file.primary ? '主' : '其他版本')
                  return <Tooltip key={file.id} title={playbackFileTooltip(file, isPlaying, labelMeta?.isSuspectDup)} placement="top" arrow>
                    <Button
                      variant={isPlaying || isSelected ? 'contained' : 'outlined'}
                      color={isPlaying ? 'success' : 'primary'}
                      onClick={() => playSelectedFile(file.id)}
                      onContextMenu={(event) => { event.preventDefault(); event.stopPropagation(); setMediaFileContext({ file, x: event.clientX, y: event.clientY }) }}
                      sx={{
                        minWidth: 0, minHeight: 58, px: .5, py: .5, display: 'flex', flexDirection: 'column', alignItems: 'center', justifyContent: 'center',
                        textTransform: 'none', overflow: 'hidden', lineHeight: 1.2,
                        ...(isPlaying ? { boxShadow: (theme) => `0 0 0 2px ${theme.palette.success.light}` } : isSelected ? { boxShadow: (theme) => `0 0 0 2px ${theme.palette.primary.light}` } : {}),
                      }}
                    >
                      <Typography component="span" variant="caption" sx={{ fontWeight: 800, lineHeight: 1.25, whiteSpace: 'nowrap', maxWidth: '100%', overflow: 'hidden', textOverflow: 'ellipsis', display: 'inline-flex', alignItems: 'center', gap: .25 }}>
                        {isPlaying && <PlayArrowRoundedIcon sx={{ fontSize: 13 }}/>}
                        {isPlaying ? `播放中 · ${fileLabel}` : fileLabel}
                      </Typography>
                      <Typography component="span" variant="caption" sx={{ opacity: .78, maxWidth: '100%', whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>{playbackFileName(file)}</Typography>
                    </Button>
                  </Tooltip>
                })}
              </Box>
            </Box>}
          </Stack>
          <Box
            ref={actionBarRef}
            sx={{
              ...(isMobile ? { display: 'none' } : { display: { xs: 'none', md: 'block' } }),
              position: { md: 'sticky', xl: 'static' },
              bottom: 0,
              zIndex: 1,
              flexShrink: 0,
              px: { xs: 1.25, md: 1.25 },
              py: 1.1,
              bgcolor: 'background.paper',
              borderTop: 1,
              borderColor: 'divider',
            }}
          >
            <Stack direction="row" spacing={0.5} useFlexGap sx={{ alignItems: 'center', flexWrap: { xs: 'wrap', md: 'nowrap' }, width: '100%', minWidth: 0, overflow: 'hidden', '& > *': { flex: { md: '1 1 auto' }, display: 'flex', minWidth: 0 }, '& > span > .MuiButton-root': { flex: '1 1 auto' }, '& .MuiButton-root': { minWidth: 0, px: 0.75, py: 0.6, fontSize: '0.8rem', whiteSpace: 'nowrap' }, '& .MuiButton-startIcon': { mr: 0.3, ml: -0.15, '& > svg': { fontSize: 16 } }, '& .MuiButton-endIcon': { ml: 0.25, mr: -0.15, '& > svg': { fontSize: 16 } } }}>
              <Tooltip title={shortcutsEnabled ? '返回 (Esc)' : ''}><Button variant="outlined" startIcon={<ArrowBackRoundedIcon/>} onClick={() => navigate(-1)} sx={{ whiteSpace: 'nowrap' }}>返回</Button></Tooltip>
              <Tooltip title={shortcutsEnabled ? '播放影片 (P)' : ''}><Button variant="contained" startIcon={<PlayArrowRoundedIcon/>} onClick={play} sx={{ whiteSpace: 'nowrap' }}>播放影片</Button></Tooltip>
              {!isNonStandardLibrary && <>
                <Tooltip title={syncStageTooltip}>
                  <span>
                    <Button
                      variant="outlined"
                      startIcon={<SyncRoundedIcon/>}
                      endIcon={!isSyncing ? <ArrowDropDownRoundedIcon/> : undefined}
                      disabled={isSyncing}
                      onClick={(event) => setSyncMenuAnchor(event.currentTarget)}
                      sx={{ whiteSpace: 'nowrap' }}
                    >
                      {syncButtonLabel}
                    </Button>
                  </span>
                </Tooltip>
              </>}
              <Tooltip title={shortcutsEnabled ? '上一部 (←)' : ''}><span><Button variant="outlined" startIcon={<NavigateBeforeRoundedIcon/>} disabled={!neighbors.previousId} onClick={() => go(neighbors.previousId)} sx={{ whiteSpace: 'nowrap' }}>上一部</Button></span></Tooltip>
              <Tooltip title={shortcutsEnabled ? '下一部 (→)' : ''}><span><Button variant="outlined" endIcon={<NavigateNextRoundedIcon/>} disabled={!neighbors.nextId} onClick={() => go(neighbors.nextId)} sx={{ whiteSpace: 'nowrap' }}>下一部</Button></span></Tooltip>
            </Stack>
          </Box>
        </Box>
      </Box>
      </Box>

      {!isMobile && (
      <Box sx={{ minWidth: 0, p: { xs: 1.25, md: 2 }, border: 1, borderColor: 'divider', borderRadius: 2.5, bgcolor: 'background.paper' }}>
        <Box>
        <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
          <Stack direction="row" spacing={.75} sx={{ alignItems: 'center', mr: .5 }}>
            <Box sx={{ color: 'primary.main', display: 'flex' }}><InfoOutlinedIcon fontSize="small"/></Box>
            <Typography variant="subtitle2" sx={{ fontWeight: 850 }}>资料状态</Typography>
          </Stack>
          {statusRows.map(item => {
            const screenshotPill = item.label === '截图' || item.label === '按需截图'
            const optional = Boolean(item.optional)
            const pillDisabled = screenshotPill && (busy || isGeneratingScreenshots)
            const clickable = item.label === 'NFO' || ((optional || !item.complete) && !pillDisabled && (screenshotPill || item.label === '演员'))
            const tip = item.label === 'NFO'
              ? '点击打开元数据 / NFO 编辑器'
              : optional
                ? (selectedIsCloud ? '按需单部低频抽帧（最多 4 张，防风控）' : '点击按需生成截图')
                : !item.complete
                  ? (screenshotPill ? (isGeneratingScreenshots ? '正在生成截图…' : '点击生成截图') : item.label === '演员' ? '点击编辑演员' : '')
                  : ''
            const onPillClick = item.label === 'NFO'
              ? () => setMetadataEditorOpen(true)
              : clickable
                ? (screenshotPill ? generateScreenshots : item.label === '演员' ? openActors : undefined)
                : undefined
            const pill = <Box
              component={clickable ? 'button' : 'span'}
              type={clickable ? 'button' : undefined}
              onClick={onPillClick}
              sx={(theme) => ({
                display: 'inline-flex',
                alignItems: 'center',
                gap: .5,
                px: 1,
                py: .35,
                borderRadius: 999,
                border: 1,
                borderColor: item.complete ? alpha(theme.palette.success.main, 0.35) : optional ? alpha(theme.palette.info.main, 0.35) : alpha(theme.palette.warning.main, 0.45),
                bgcolor: item.complete ? alpha(theme.palette.success.main, 0.1) : optional ? alpha(theme.palette.info.main, 0.08) : alpha(theme.palette.warning.main, 0.12),
                color: item.complete ? 'success.main' : optional ? 'text.secondary' : 'warning.main',
                font: 'inherit',
                fontSize: '0.78rem',
                fontWeight: 700,
                lineHeight: 1.3,
                cursor: clickable ? 'pointer' : 'default',
                appearance: 'none',
                transition: theme.transitions.create(['background-color', 'border-color'], { duration: theme.transitions.duration.shortest }),
                ...(clickable ? {
                  '&:hover': {
                    bgcolor: item.complete ? alpha(theme.palette.success.main, 0.18) : optional ? alpha(theme.palette.info.main, 0.14) : alpha(theme.palette.warning.main, 0.2),
                    borderColor: item.complete ? 'success.main' : optional ? 'info.main' : 'warning.main',
                  },
                } : {}),
              })}
            >
              {item.complete ? <CheckRoundedIcon sx={{ fontSize: 14 }}/> : optional ? <InfoOutlinedIcon sx={{ fontSize: 14 }}/> : <WarningAmberRoundedIcon sx={{ fontSize: 14 }}/>}
              <span>{item.complete || optional ? item.label : `${item.label} 缺失`}</span>
            </Box>
            return tip ? <Tooltip key={item.label} title={tip}>{pill}</Tooltip> : <Box key={item.label} sx={{ display: 'inline-flex' }}>{pill}</Box>
          })}
          <Divider orientation="vertical" flexItem sx={{ mx: .25, my: .25, display: { xs: 'none', sm: 'block' } }}/>
          <Button variant="outlined" size="small" startIcon={<EditRoundedIcon/>} onClick={() => setMetadataEditorOpen(true)}>编辑 / NFO</Button>
          <Button variant="outlined" size="small" startIcon={<AutoAwesomeRoundedIcon/>} disabled={busy} onClick={() => setAiEnrichOpen(true)}>AI 补全</Button>
          <Tooltip placement="top" title={selectedIsCloud ? '按需单部低频抽帧（最多 4 张，防风控）' : ''}>
            <span>
              <Button variant="outlined" size="small" startIcon={<CameraAltRoundedIcon/>} disabled={busy || isGeneratingScreenshots} onClick={generateScreenshots}>{screenshotButtonLabel}</Button>
            </span>
          </Tooltip>
          <Tooltip placement="top" title={selectedIsCloud ? '网盘影片为只读模式，禁止重命名或移动原文件' : isReadOnlyLibrary ? '只读资料库禁止重命名或移动原文件' : ''}>
            <span>
              <Button variant="outlined" size="small" startIcon={<DriveFileRenameOutlineRoundedIcon/>} disabled={busy || playableFiles.length === 0 || isReadOnlyLibrary || selectedIsCloud} onClick={openRenameDialog}>重命名</Button>
            </span>
          </Tooltip>
          <input
            ref={subtitleUploadInputRef}
            type="file"
            accept=".srt,.ass,.ssa,.vtt"
            multiple
            style={{ display: 'none' }}
            onChange={(event) => {
              const files = event.target.files
              void handleUploadSubtitles(files).finally(() => { event.target.value = '' })
            }}
          />
          <Button
            variant="outlined"
            size="small"
            startIcon={<MoreVertRoundedIcon/>}
            onClick={(event) => setDetailMoreAnchor(event.currentTarget)}
          >
            更多操作
          </Button>
          <Menu anchorEl={detailMoreAnchor} open={Boolean(detailMoreAnchor)} onClose={() => setDetailMoreAnchor(null)}>
            <MenuItem disabled={subtitleBusy} onClick={() => { setDetailMoreAnchor(null); subtitleUploadInputRef.current?.click() }}>
              <ListItemIcon sx={{ minWidth: 32 }}><SubtitlesRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary={subtitleBusy ? '导入字幕中…' : '导入字幕'}/>
            </MenuItem>
            <MenuItem disabled={busy} onClick={() => { setDetailMoreAnchor(null); setAiVisionOpen(true) }}>
              <ListItemIcon sx={{ minWidth: 32 }}><ImageSearchRoundedIcon fontSize="small"/></ListItemIcon>
              <ListItemText primary="AI 识图查番号"/>
            </MenuItem>
            {primaryFile?.sourceType === 'RemoteCloud' && (
              <MenuItem onClick={() => { setDetailMoreAnchor(null); void copyDirectLink() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><ContentCopyRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="复制直链"/>
              </MenuItem>
            )}
            {capabilities.canRevealLocalFile && primaryFile?.sourceType !== 'RemoteCloud' && (
              <MenuItem onClick={() => { setDetailMoreAnchor(null); openMovieFolder() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><FolderRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="打开目录"/>
              </MenuItem>
            )}
            {capabilities.canOpenLocalFolder && (
              <MenuItem onClick={() => { setDetailMoreAnchor(null); openImageFolder() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><CameraAltRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="打开图片目录"/>
              </MenuItem>
            )}
            {movie.numberRecognition && (
              <MenuItem disabled={busy} onClick={() => { setDetailMoreAnchor(null); reidentifyNumber() }}>
                <ListItemIcon sx={{ minWidth: 32 }}><RefreshRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="重新识别"/>
              </MenuItem>
            )}
            {movie.numberRecognition && (
              <MenuItem disabled={busy} onClick={() => { setDetailMoreAnchor(null); setManualNumber(movie.code || ''); setNumberDialog(true) }}>
                <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
                <ListItemText primary="修改番号"/>
              </MenuItem>
            )}
            <Divider/>
            <MenuItem onClick={() => { setDetailMoreAnchor(null); previewDelete() }}>
              <ListItemIcon sx={{ minWidth: 32 }}><DeleteOutlineRoundedIcon fontSize="small" color="error"/></ListItemIcon>
              <ListItemText primary={isReadOnlyLibrary ? '仅从资料库移除' : selectedIsRemoteCloud ? '删除影片 / 网盘文件' : selectedIsCloud ? '仅从资料库移除' : '永久删除原始影片'} sx={{ color: 'error.main' }}/>
            </MenuItem>
          </Menu>
        </Stack>

        <Stack spacing={.75} sx={{ mt: 1.5, pt: 1.25, borderTop: 1, borderColor: 'divider', minWidth: 0 }}>
          {playableFiles.length <= 1 ? (
            <>
              <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '64px minmax(0,1fr)', sm: '72px minmax(0,1fr)' }, columnGap: 1.5, alignItems: 'center', minWidth: 0 }}>
                <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 750 }}>文件名</Typography>
                <Stack direction="row" spacing={.5} sx={{ alignItems: 'center', minWidth: 0 }}>
                  <Tooltip title={primaryFile?.fileName || ''}>
                    <Typography variant="body2" noWrap sx={{ minWidth: 0, flex: '0 1 auto' }}>{primaryFile?.fileName || '暂无'}</Typography>
                  </Tooltip>
                  {primaryFile?.fileName && (
                    <Tooltip title="复制文件名">
                      <IconButton size="small" aria-label="复制文件名" onClick={() => copyText(primaryFile.fileName, '已复制文件名')} sx={{ color: 'text.secondary', p: .35, flexShrink: 0 }}>
                        <ContentCopyRoundedIcon sx={{ fontSize: 15 }}/>
                      </IconButton>
                    </Tooltip>
                  )}
                  {movie.numberRecognition && (
                    <Button
                      size="small"
                      variant="text"
                      endIcon={recognitionOpen ? <ExpandLessRoundedIcon sx={{ fontSize: 16 }}/> : <ExpandMoreRoundedIcon sx={{ fontSize: 16 }}/>}
                      onClick={() => setRecognitionOpen(value => !value)}
                      sx={{ ml: 'auto', flexShrink: 0, minWidth: 0, px: 1, py: .2 }}
                    >
                      识别详情
                    </Button>
                  )}
                </Stack>
              </Box>
              <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '64px minmax(0,1fr)', sm: '72px minmax(0,1fr)' }, columnGap: 1.5, alignItems: 'center', minWidth: 0 }}>
                <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 750 }}>路径</Typography>
                <Stack direction="row" spacing={.5} sx={{ alignItems: 'center', minWidth: 0 }}>
                  <Tooltip title={primaryFile?.path ? formatVisiblePath(primaryFile.path) : ''}>
                    <Typography variant="body2" color="text.secondary" noWrap sx={{ minWidth: 0, flex: '0 1 auto' }}>{primaryFile?.path ? formatVisiblePath(primaryFile.path) : '暂无'}</Typography>
                  </Tooltip>
                  {primaryFile?.path && (
                    <Tooltip title="复制路径">
                      <IconButton size="small" aria-label="复制路径" onClick={copyFilePath} sx={{ color: 'text.secondary', p: .35, flexShrink: 0 }}>
                        <ContentCopyRoundedIcon sx={{ fontSize: 15 }}/>
                      </IconButton>
                    </Tooltip>
                  )}
                </Stack>
              </Box>
            </>
          ) : (
            <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '64px minmax(0,1fr)', sm: '72px minmax(0,1fr)' }, columnGap: 1.5, alignItems: 'start', minWidth: 0 }}>
              <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 750, pt: .5 }}>文件与路径</Typography>
              <Stack spacing={.75} sx={{ minWidth: 0 }}>
                <Stack direction="row" spacing={.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                  <Chip size="small" color="info" variant="outlined" label={`含 ${playableFiles.length} 个视频文件`}/>
                  {playableFiles.length > 4 && (
                    <Button size="small" variant="text" onClick={() => setShowAllFilePaths(value => !value)} sx={{ minWidth: 0, px: 1, py: .2 }}>
                      {showAllFilePaths ? '收起多余路径' : `展开全部 ${playableFiles.length} 个文件路径`}
                    </Button>
                  )}
                  {movie.numberRecognition && (
                    <Button
                      size="small"
                      variant="text"
                      endIcon={recognitionOpen ? <ExpandLessRoundedIcon sx={{ fontSize: 16 }}/> : <ExpandMoreRoundedIcon sx={{ fontSize: 16 }}/>}
                      onClick={() => setRecognitionOpen(value => !value)}
                      sx={{ ml: 'auto', flexShrink: 0, minWidth: 0, px: 1, py: .2 }}
                    >
                      识别详情
                    </Button>
                  )}
                </Stack>
                {(playableFiles.length <= 4 || showAllFilePaths ? playableFiles : playableFiles.slice(0, 3)).map((file) => {
                  const labelMeta = playbackLabels.get(file.id)
                  const visiblePath = file.path ? formatVisiblePath(file.path) : '暂无路径'
                  const resLabel = file.resolutionWidth && file.resolutionHeight ? `${file.resolutionWidth}×${file.resolutionHeight}` : ''
                  const durLabel = file.durationSeconds && file.durationSeconds > 0 ? `${Math.max(1, Math.round(file.durationSeconds / 60))} 分钟` : ''
                  const metaLine = [formatBytes(file.fileSize), durLabel, resLabel].filter(Boolean).join(' · ')
                  return (
                    <Box key={file.id} sx={{ px: 1, py: .75, border: 1, borderColor: file.primary ? 'primary.main' : 'divider', borderRadius: 1.5, bgcolor: file.primary ? 'action.hover' : 'transparent', minWidth: 0 }}>
                      <Stack direction="row" spacing={.75} sx={{ alignItems: 'center', minWidth: 0 }}>
                        <Chip size="small" color={file.primary ? 'primary' : 'default'} variant={file.primary ? 'filled' : 'outlined'} label={labelMeta?.label || (file.primary ? '主文件' : '关联文件')} sx={{ flexShrink: 0 }}/>
                        <Tooltip title={file.fileName}>
                          <Typography variant="body2" noWrap sx={{ fontWeight: 700, minWidth: 0, flex: '0 1 auto' }}>{file.fileName}</Typography>
                        </Tooltip>
                        <Tooltip title="复制文件名">
                          <IconButton size="small" aria-label={`复制文件名 ${file.fileName}`} onClick={() => copyText(file.fileName, '已复制文件名')} sx={{ color: 'text.secondary', p: .25, flexShrink: 0 }}>
                            <ContentCopyRoundedIcon sx={{ fontSize: 14 }}/>
                          </IconButton>
                        </Tooltip>
                        <Typography variant="caption" color="text.secondary" noWrap sx={{ ml: 'auto', flexShrink: 0, display: { xs: 'none', sm: 'block' } }}>{metaLine}</Typography>
                      </Stack>
                      <Stack direction="row" spacing={.5} sx={{ alignItems: 'center', minWidth: 0, mt: .35 }}>
                        <Tooltip title={visiblePath}>
                          <Typography variant="caption" color="text.secondary" noWrap sx={{ minWidth: 0, flex: '0 1 auto' }}>{visiblePath}</Typography>
                        </Tooltip>
                        {file.path && (
                          <Tooltip title="复制路径">
                            <IconButton size="small" aria-label={`复制路径 ${visiblePath}`} onClick={() => copyText(visiblePath, '已复制文件路径')} sx={{ color: 'text.secondary', p: .25, flexShrink: 0 }}>
                              <ContentCopyRoundedIcon sx={{ fontSize: 14 }}/>
                            </IconButton>
                          </Tooltip>
                        )}
                      </Stack>
                    </Box>
                  )
                })}
              </Stack>
            </Box>
          )}
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '64px minmax(0,1fr)', sm: '72px minmax(0,1fr)' }, columnGap: 1.5, alignItems: 'center', minWidth: 0 }}>
            <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 750 }}>外挂字幕</Typography>
            <Stack direction="row" spacing={.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
              {subtitleTracks.length > 0 ? subtitleTracks.map(track => (
                <Box key={`${track.source ?? 'sidecar'}:${track.fileName}:${track.index}`} sx={{ display: 'inline-flex', alignItems: 'center', gap: .25 }}>
                  <Chip
                    size="small"
                    variant="outlined"
                    color={track.source === 'managed' ? 'primary' : 'default'}
                    label={`${track.label} · ${track.source === 'managed' ? '托管' : track.source === 'cloud' ? '网盘' : '同目录'}`}
                    title={track.fileName}
                    onDelete={track.deletable && !subtitleBusy ? () => void handleDeleteSubtitle(track) : undefined}
                    sx={{ maxWidth: 240, '& .MuiChip-label': { overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' } }}
                  />
                  {track.source === 'cloud' && <IconButton size="small" aria-label="下载字幕" title="下载字幕" onClick={() => window.open(`${track.url}&download=1`, '_blank')}><DownloadRoundedIcon sx={{ fontSize: 16 }}/></IconButton>}
                </Box>
              )) : <Typography variant="body2" color="text.secondary">暂无</Typography>}
            </Stack>
          </Box>
          {movie.numberRecognition && (
            <Collapse in={recognitionOpen}>
              <Box sx={{ mt: .5, p: 1.25, borderRadius: 1, bgcolor: 'action.hover', border: 1, borderColor: 'divider' }}>
                <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: 'repeat(2, minmax(0, 1fr))' }, gap: 1 }}>
                  <Typography variant="caption" color="text.secondary" sx={{ gridColumn: { md: '1 / -1' }, overflowWrap: 'anywhere' }}>
                    <strong>原始文件名：</strong>{movie.numberRecognition.originalFileName}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    <strong>识别番号：</strong>{movie.numberRecognition.detectedNumber || '未识别'}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    <strong>标准番号：</strong>{movie.numberRecognition.normalizedNumber || '未识别'}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    <strong>识别规则：</strong>{movie.numberRecognition.matchedRule || '无匹配规则'}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    <strong>识别置信度：</strong>{Math.round(movie.numberRecognition.confidence * 100)}%
                  </Typography>
                </Box>
              </Box>
            </Collapse>
          )}
        </Stack>
        </Box>
      </Box>
      )}
    </Stack>}

    <Dialog open={numberDialog} onClose={() => !busy && setNumberDialog(false)} fullWidth maxWidth="xs">
      <DialogTitle>修改番号</DialogTitle>
      <DialogContent>
        <TextField
          autoFocus
          fullWidth
          margin="normal"
          label="番号"
          value={manualNumber}
          onChange={event => setManualNumber(event.target.value)}
          onKeyDown={(event) => {
            if (event.key === 'Enter' && !busy && manualNumber.trim()) {
              event.preventDefault()
              saveManualNumber()
            }
          }}
          helperText="只更新数据库标准番号，不修改原始文件名或路径。"
        />
      </DialogContent>
      <DialogActions><Button onClick={() => setNumberDialog(false)}>取消</Button><Button variant="contained" disabled={busy || !manualNumber.trim()} onClick={saveManualNumber}>保存番号</Button></DialogActions>
    </Dialog>

    <RenamePreviewDialog
      open={renameDialogOpen}
      mode="single"
      movieIds={movie ? [movie.id] : []}
      preview={renamePreview}
      renameSettings={renameRule}
      loading={renameLoading}
      busy={busy}
      error={renameError}
      skipUncodedOverride={false}
      onPreviewUpdate={(next) => setRenamePreview(next)}
      onExecuted={handleRenameExecuted}
      onClose={() => { renameRequestSeqRef.current += 1; setRenameDialogOpen(false); setRenamePreview(undefined) }}
    />

    <Dialog open={tagDialog} onClose={() => { setTagDialog(false); setInlineTagGroupId(null) }} maxWidth={false} sx={{ '& .MuiDialog-container': { alignItems: 'flex-start', justifyContent: 'flex-start' } }} slotProps={{ paper: { sx: { m: 0, position: 'fixed', top: tagDialogLayout?.top ?? 8, left: tagDialogLayout?.left ?? 8, width: tagDialogLayout?.width ?? 'calc(100vw - 16px)', height: tagDialogLayout?.height ?? 'calc(100vh - 16px)', maxHeight: 'calc(100vh - 16px)', display: 'flex', flexDirection: 'column' } } }}>
      <DialogTitle>选择我的标签</DialogTitle>
      <DialogContent sx={{ minHeight: 0, overflowY: 'auto' }}>
        <Box sx={{ mt: 1.5 }}>
          <Typography variant="caption" color="text.secondary" sx={{ display: 'block', fontWeight: 800, mb: .75 }}>已选择 {selectedTags.length} 个</Typography>
          {selectedTags.length ? <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
            {selectedTags.map((tag) => <Button key={tag.id} size="small" variant="contained" onClick={() => toggleSelectedTag(tag)} sx={{ borderRadius: 999, minWidth: 0, px: 1.25, py: .35, textTransform: 'none' }}>
              {tag.name}
              <Box component="span" aria-label={`取消选择 ${tag.name}`} onClick={(event) => { event.stopPropagation(); toggleSelectedTag(tag) }} sx={{ ml: .75, fontWeight: 900, lineHeight: 1 }}>×</Box>
            </Button>)}
          </Box> : <Typography variant="body2" color="text.disabled">还没有选择标签</Typography>}
        </Box>
        <Paper variant="outlined" sx={{ mt: 1.5, p: 1.25, borderRadius: 2 }}>
          <Stack spacing={1.5}>
            {(() => {
              const ratingNames = ['一星', '二星', '三星', '四星', '五星'] as const
              const ratingTagByStar = new Map<number, { id: number; name: string }>()
              const ratingTagIds = new Set<number>()
              for (const group of tagGroups) {
                for (const tag of group.tags) {
                  if (!tag.isRating) continue
                  ratingTagIds.add(tag.id)
                  const starIdx = ratingNames.indexOf(tag.name.trim() as (typeof ratingNames)[number])
                  if (starIdx >= 0) ratingTagByStar.set(starIdx + 1, { id: tag.id, name: tag.name })
                }
              }
              const currentDialogRating = (() => {
                for (const tag of selectedTags) {
                  const starIdx = ratingNames.indexOf(tag.name.trim() as (typeof ratingNames)[number])
                  if (starIdx >= 0) return starIdx + 1
                }
                return 0
              })()
              const nonRatingGroups = tagGroups
                .map(group => ({ ...group, tags: group.tags.filter(tag => !tag.isRating) }))
                .filter(group => group.tags.length > 0)
              return <>
                {ratingTagByStar.size > 0 && (
                  <Box sx={{ pb: 1.25, borderBottom: 1, borderColor: 'divider' }}>
                    <Typography variant="subtitle2" sx={{ fontWeight: 800, mb: .75 }}>收藏评分</Typography>
                    <FavoriteRatingControl
                      value={currentDialogRating}
                      size="large"
                      showHint
                      hintText="与详情页评分互相同步。"
                      onChange={(next) => {
                        setSelectedTags(value => {
                          const base = value.filter(item => !ratingTagIds.has(item.id))
                          if (next === null || next <= 0) return base
                          const target = ratingTagByStar.get(next)
                          return target ? [...base, target] : base
                        })
                      }}
                    />
                  </Box>
                )}
                {tagSuggestions.length > 0 && (
                  <Typography variant="caption" color="warning.main" sx={{ fontWeight: 650 }}>
                    橙色边框为库内智能推荐标签（悬停可查看匹配原因，点击一键勾选）
                  </Typography>
                )}
                {nonRatingGroups.map((group) => <Box key={group.id}>
                  <Typography variant="subtitle2" sx={{ fontWeight: 800, mb: .75 }}>{group.name}</Typography>
                  <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
                    {group.tags.map((tag) => {
                      const item = { id: tag.id, name: tag.name }
                      const selected = selectedTagIds.has(tag.id)
                      const suggestion = !selected && tagSuggestions.find(item => item.id === tag.id)
                      return <Tooltip key={tag.id} title={suggestion ? `智能提示：${suggestion.reason}` : ''}>
                        <Button
                          size="small"
                          variant={selected ? 'contained' : 'outlined'}
                          color={selected ? 'primary' : 'inherit'}
                          onClick={() => toggleSelectedTag(item)}
                          sx={(theme) => ({
                            borderRadius: 999,
                            minWidth: 0,
                            px: 1.25,
                            py: .45,
                            textTransform: 'none',
                            ...(suggestion ? {
                              borderColor: 'warning.main',
                              color: 'warning.main',
                              backgroundColor: alpha(theme.palette.warning.main, 0.12),
                            } : {}),
                          })}
                        >
                          {selected ? `✓ ${tag.name}` : tag.name}
                        </Button>
                      </Tooltip>
                    })}
                    <InlineTagQuickCreatePill
                      groupId={group.id}
                      groupName={group.name}
                      allGroups={tagGroups}
                      active={inlineTagGroupId === group.id}
                      onActivate={() => setInlineTagGroupId(group.id)}
                      onCancel={() => setInlineTagGroupId(null)}
                      onGroupsUpdated={setTagGroups}
                      onSelectTag={(createdTag, existed) => {
                        setSelectedTags((value) => (value.some((item) => item.id === createdTag.id) ? value : [...value, createdTag]))
                        if (existed) setNotice(`标签「${createdTag.name}」已存在，已自动为你勾选。`)
                      }}
                    />
                  </Box>
                </Box>)}
                {!nonRatingGroups.length && ratingTagByStar.size === 0 && <Typography variant="body2" color="text.disabled">暂无自定义标签</Typography>}
              </>
            })()}
          </Stack>
        </Paper>
      </DialogContent>
      <DialogActions><Button sx={{ mr: 'auto' }} onClick={() => { setTagDialog(false); setInlineTagGroupId(null); navigate('/tags/custom') }}>标签管理</Button><Button onClick={() => { setTagDialog(false); setInlineTagGroupId(null) }}>取消</Button><Button variant="contained" onClick={saveTags}>保存</Button></DialogActions>
    </Dialog>

    <Dialog open={actorDialog} onClose={() => { if (!savingActors && !creatingInlineActor) setActorDialog(false) }} fullWidth maxWidth="sm">
      <DialogTitle>编辑演员关系</DialogTitle>
      <DialogContent dividers>
        <Stack spacing={1.25}>
          {movieActorRecs.filter(rec => !selectedActors.some(a => a.id === rec.existingActorId || a.name.toLowerCase() === rec.name.toLowerCase())).length > 0 && (
            <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
              <Typography variant="caption" color="text.secondary" sx={{ display: 'block', fontWeight: 800, mb: 0.75 }}>
                库内识别推荐（点击一键关联或新建自定义演员）
              </Typography>
              <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.75 }}>
                {movieActorRecs
                  .filter(rec => !selectedActors.some(a => a.id === rec.existingActorId || a.name.toLowerCase() === rec.name.toLowerCase()))
                  .map(rec => (
                    <Tooltip key={`${rec.source}:${rec.name}`} title={rec.sourceLabel}>
                      <Chip
                        size="small"
                        clickable
                        color={rec.existingActorId ? 'success' : 'primary'}
                        variant="outlined"
                        disabled={creatingInlineActor}
                        label={rec.existingActorId ? `＋ 关联已有：${rec.name}` : `＋ 推荐新建并添加：${rec.name}`}
                        onClick={() => void addQuickActor(rec.name, rec.existingActorId)}
                      />
                    </Tooltip>
                  ))}
              </Box>
            </Paper>
          )}
          <Autocomplete<ActorAutocompleteOption, true, false, true>
            multiple
            freeSolo
            clearOnBlur={false}
            handleHomeEndKeys
            selectOnFocus
            limitTags={12}
            noOptionsText="无匹配演员，按回车或点保存可直接新建"
            filterOptions={(options, params) => {
              const trimmed = params.inputValue.trim()
              const filtered: ActorAutocompleteOption[] = [...options]
              if (
                trimmed.length >= 1
                && !selectedActors.some(a => a.name.toLowerCase() === trimmed.toLowerCase())
                && !options.some(o => o.name.toLowerCase() === trimmed.toLowerCase())
              ) {
                filtered.push({ id: -1, name: trimmed, isCreateOption: true })
              }
              return filtered
            }}
            options={actorOptions}
            value={selectedActors}
            isOptionEqualToValue={(a, b) => typeof a !== 'string' && typeof b !== 'string' && a.id === b.id}
            getOptionLabel={(option) => (typeof option === 'string' ? option : option.name)}
            renderOption={(props, option) => {
              const { key, ...rest } = props
              return (
                <li key={key} {...rest}>
                  {option.isCreateOption ? `＋ 新建并添加「${option.name}」` : option.name}
                </li>
              )
            }}
            inputValue={actorSearch}
            onInputChange={(_, value, reason) => {
              if (reason !== 'reset' || value === '') setActorSearch(value)
            }}
            onChange={(_, value) => {
              const nextExisting: ActorAutocompleteOption[] = []
              let pendingToAdd: string | undefined
              for (const item of value) {
                if (typeof item === 'string') {
                  const clean = item.trim()
                  if (clean) pendingToAdd = clean
                } else if (item.isCreateOption) {
                  pendingToAdd = item.name
                } else if (!nextExisting.some(existing => existing.id === item.id)) {
                  nextExisting.push(item)
                }
              }
              setSelectedActors(nextExisting)
              if (pendingToAdd) {
                const matched = actorOptions.find(o => o.name.toLowerCase() === pendingToAdd.toLowerCase())
                void addQuickActor(matched?.name ?? pendingToAdd, matched?.id)
              }
            }}
            slotProps={{
              chip: {
                size: 'small',
                sx: {
                  maxWidth: 220,
                  '& .MuiChip-label': {
                    overflow: 'hidden',
                    textOverflow: 'ellipsis',
                    whiteSpace: 'nowrap',
                  },
                },
              },
            }}
            renderInput={(params) => <TextField {...params} autoFocus label="搜索并选择演员（支持输入新演员名）" margin="dense"/>}
          />
          {actorSearch.trim().length >= 1
            && !actorOptions.some(o => o.name.toLowerCase() === actorSearch.trim().toLowerCase())
            && !selectedActors.some(o => o.name.toLowerCase() === actorSearch.trim().toLowerCase()) && (
            <Box>
              <Button
                variant="outlined"
                size="small"
                startIcon={<AddRoundedIcon />}
                disabled={creatingInlineActor}
                onClick={() => void addQuickActor(actorSearch)}
              >
                {creatingInlineActor ? '创建中…' : `新建自定义演员「${actorSearch.trim()}」`}
              </Button>
            </Box>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button sx={{ mr: 'auto' }} onClick={() => { setActorDialog(false); navigate('/actors/custom') }}>自定义演员管理</Button>
        <Button disabled={savingActors || creatingInlineActor} onClick={() => setActorDialog(false)}>取消</Button>
        <Button variant="contained" disabled={savingActors || creatingInlineActor} onClick={() => void saveActors()}>{savingActors || creatingInlineActor ? '保存中…' : '保存'}</Button>
      </DialogActions>
    </Dialog>

    {capabilities.isWeb && isMobile && (
      <Menu
        anchorEl={webPlayerMenuAnchor}
        open={Boolean(webPlayerMenuAnchor)}
        onClose={() => setWebPlayerMenuAnchor(null)}
        anchorOrigin={isMobile ? { vertical: 'bottom', horizontal: 'right' } : { vertical: 'top', horizontal: 'left' }}
        transformOrigin={isMobile ? { vertical: 'top', horizontal: 'right' } : { vertical: 'bottom', horizontal: 'left' }}
      >
        {(isFnosMobileApp() || isFnosIframeHost()) && (
          <MenuItem onClick={() => void openWithExternalWebPlayer('fnos')}>用飞牛自带播放器打开</MenuItem>
        )}
        {isFnosMobileApp() && (
          <MenuItem onClick={() => void openWithExternalWebPlayer('web')}>用网页内置播放器打开</MenuItem>
        )}
        <MenuItem onClick={() => void openWithExternalWebPlayer('native')}>浏览器原生新窗口打开</MenuItem>
        <MenuItem onClick={() => void openWithExternalWebPlayer('vlc')}>VLC 播放器打开</MenuItem>
        <MenuItem onClick={() => void openWithExternalWebPlayer('nplayer')}>nPlayer 打开</MenuItem>
        <MenuItem onClick={() => void openWithExternalWebPlayer('infuse')}>Infuse 打开</MenuItem>
        <Divider/>
        <MenuItem onClick={() => void openWithExternalWebPlayer('m3u')}>下载 .m3u 播放清单</MenuItem>
        <MenuItem onClick={() => void openWithExternalWebPlayer('copy')}>复制播放直链</MenuItem>
      </Menu>
    )}

    <Dialog open={cloudMissingOpen} onClose={() => setCloudMissingOpen(false)} maxWidth="xs" fullWidth>
      <DialogTitle>云端文件不可用</DialogTitle>
      <DialogContent><Typography>云端文件已不存在或路径已变更。可以从媒体库移除这份影片记录，不会删除网盘上的任何文件。</Typography></DialogContent>
      <DialogActions><Button onClick={() => setCloudMissingOpen(false)}>取消</Button><Button color="warning" variant="contained" onClick={() => { setCloudMissingOpen(false); previewDelete(true) }}>从媒体库移除</Button></DialogActions>
    </Dialog>
    <SafeDeleteDialog command={deleteCommand} onClose={closeDeleteDialog} onLaunched={handleDeleteLaunched}/>

    {!isNonStandardLibrary && (
      <Menu
        anchorEl={syncMenuAnchor}
        open={Boolean(syncMenuAnchor)}
        onClose={() => setSyncMenuAnchor(null)}
        anchorOrigin={isMobile ? { vertical: 'bottom', horizontal: 'right' } : { vertical: 'top', horizontal: 'left' }}
        transformOrigin={isMobile ? { vertical: 'top', horizontal: 'right' } : { vertical: 'bottom', horizontal: 'left' }}
      >
        <MenuItem onClick={() => syncMetadata()}>自动多源同步</MenuItem>
        <MenuItem onClick={() => { setSyncMenuAnchor(null); setCandidateDialogOpen(true) }}>选择候选匹配…</MenuItem>
        <MenuItem onClick={() => { setSyncMenuAnchor(null); setAiEnrichOpen(true) }}>AI 智能补全与翻译…</MenuItem>
        <MenuItem onClick={() => { setSyncMenuAnchor(null); setAiVisionOpen(true) }}>AI 视觉识图查番号…</MenuItem>
        <Divider/>
        <MenuItem onClick={rescrapeMetadata} sx={{ color: 'warning.main' }}>强制覆盖重同步</MenuItem>
      </Menu>
    )}

    <Menu
      open={Boolean(screenshotContext)}
      onClose={() => setScreenshotContext(undefined)}
      anchorReference="anchorPosition"
      anchorPosition={screenshotContext ? { top: screenshotContext.y, left: screenshotContext.x } : undefined}
    >
      {screenshotContext?.asset.type !== 'GIF' && [
        <MenuItem key="wall" onClick={() => screenshotContext && void setScreenshotAsDisplay(screenshotContext.asset, 'wall')}>设为影片墙封面</MenuItem>,
        <MenuItem key="detail" onClick={() => screenshotContext && void setScreenshotAsDisplay(screenshotContext.asset, 'detail')}>设为详情封面</MenuItem>,
        <MenuItem key="both" onClick={() => screenshotContext && void setScreenshotAsDisplay(screenshotContext.asset, 'both')}>同时设为影片墙与详情封面</MenuItem>,
      ]}
      {screenshotContext?.asset.type === 'Screenshot' && [
        <Divider key="div-still"/>,
        <MenuItem key="still" onClick={() => screenshotContext && void setScreenshotAsDisplay(screenshotContext.asset, 'still')}>设为剧照</MenuItem>,
      ]}
      {(screenshotContext?.asset.id ?? 0) > 0 && [
        screenshotContext?.asset.type !== 'GIF' && <Divider key="div-del"/>,
        <MenuItem key="delete" onClick={() => screenshotContext && void requestDeleteMovieImage(screenshotContext.asset)} sx={{ color: 'error.main' }}>
          <ListItemIcon sx={{ minWidth: 30, color: 'error.main' }}><DeleteOutlineRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="删除图片"/>
        </MenuItem>,
      ]}
    </Menu>

    <Dialog open={Boolean(imageDeletePreview)} onClose={() => { if (!deletingImage) setImageDeletePreview(undefined) }} fullWidth maxWidth="xs">
      <DialogTitle>确认删除图片</DialogTitle>
      <DialogContent dividers>
        <Stack spacing={1}>
          <DialogContentText>
            {`确定删除${imageDeletePreview?.type === 'Screenshot' ? '截图' : imageDeletePreview?.type === 'GIF' ? ' GIF ' : '剧照'}「${imageDeletePreview?.fileName || ''}」吗？`}
          </DialogContentText>
          <Typography variant="caption" color="text.secondary">
            {imageDeletePreview?.fileWillBeDeleted
              ? '此操作会同时移除磁盘上的受控图片文件，删除后无法恢复。'
              : '此操作仅移除数据库图片记录，不会删除外部原始文件。'}
          </Typography>
          {(imageDeletePreview?.warnings ?? []).map((w, i) => (
            <Alert key={i} severity="warning" sx={{ py: 0.25 }}>{w}</Alert>
          ))}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setImageDeletePreview(undefined)} disabled={deletingImage}>取消</Button>
        <Button variant="contained" color="error" disabled={deletingImage} onClick={() => void confirmDeleteMovieImage()}>
          {deletingImage ? '删除中…' : '确认删除'}
        </Button>
      </DialogActions>
    </Dialog>

    <Menu
      open={Boolean(mediaFileContext)}
      onClose={() => setMediaFileContext(undefined)}
      anchorReference="anchorPosition"
      anchorPosition={mediaFileContext ? { top: mediaFileContext.y, left: mediaFileContext.x } : undefined}
    >
      <MenuItem disabled={!mediaFileContext || mediaFileContext.file.primary} onClick={() => mediaFileContext && setPrimaryMediaFile(mediaFileContext.file)}>设为默认播放主版本</MenuItem>
      <MenuItem disabled={!mediaFileContext?.file.path} onClick={() => { if (mediaFileContext?.file.path) copyText(formatVisiblePath(mediaFileContext.file.path), '已复制文件路径'); setMediaFileContext(undefined) }}>复制路径</MenuItem>
      <MenuItem disabled={isReadOnlyLibrary} onClick={() => mediaFileContext && previewDeleteMediaFile(mediaFileContext.file)}>{isReadOnlyLibrary ? '只读资料库禁止删除原文件' : '删除此文件'}</MenuItem>
    </Menu>

    {movie && <MetadataCandidateDialog
      open={candidateDialogOpen}
      movieId={movie.id}
      initialCode={movie.code}
      originalFileName={primaryFile?.fileName}
      onClose={() => setCandidateDialogOpen(false)}
      onApplied={(result) => {
        setCandidateDialogOpen(false)
        syncTargetMovieIdRef.current = movie.id
        observeSync(result.taskId)
        setNotice(`${result.message} 可在任务中心查看进度。`)
      }}
    />}

    <Dialog open={rescrapeDialogOpen} onClose={() => !busy && setRescrapeDialogOpen(false)} maxWidth="sm" fullWidth>
      <DialogTitle>确认强制覆盖重同步</DialogTitle>
      <DialogContent>
        <DialogContentText>强制覆盖重同步会重新拉取元数据并覆盖现有同步资料（个人评分与自定义标签仍受保护）。是否继续？</DialogContentText>
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setRescrapeDialogOpen(false)} disabled={busy}>取消</Button>
        <Button variant="contained" color="warning" disabled={busy} onClick={confirmRescrapeMetadata}>确认重同步</Button>
      </DialogActions>
    </Dialog>

    <Dialog open={Boolean(displayConfirmation)} onClose={() => !busy && setDisplayConfirmation(undefined)} maxWidth="sm" fullWidth>
      <DialogTitle>确认替换展示图</DialogTitle>
      <DialogContent>
        <DialogContentText>该影片已有番号和同步图片。确认后，所选图片会覆盖对应的展示封面，原始图片和同步图片文件仍会保留。</DialogContentText>
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setDisplayConfirmation(undefined)} disabled={busy}>取消</Button>
        <Button variant="contained" color="warning" disabled={busy || !displayConfirmation} onClick={() => { const item = displayConfirmation; setDisplayConfirmation(undefined); if (item) void setScreenshotAsDisplay(item.asset, item.target, true) }}>确认设置</Button>
      </DialogActions>
    </Dialog>

    <Dialog open={Boolean(currentViewer)} onClose={() => setViewerItems([])} maxWidth="lg" fullWidth>
      <DialogTitle>{imageTab === 'stills' ? '剧照' : imageTab === 'screenshots' ? '截图' : 'GIF'} {viewerItems.length ? `${viewerIndex + 1} / ${viewerItems.length}` : ''}</DialogTitle>
      <DialogContent ref={viewerContentRef} sx={{ position: 'relative', height: '72vh', display: 'grid', placeItems: 'center', overflow: 'auto', bgcolor: 'background.default' }}>
        {currentViewerImage.url && (
          <Box component="img" ref={viewerImageRef} src={currentViewerImage.url} alt={currentViewer?.type} decoding="async" onError={() => { void currentViewerImage.retryOnce() }} onDoubleClick={enterFullscreen} sx={{ maxWidth: zoom === 1 ? '100%' : 'none', maxHeight: zoom === 1 ? '100%' : 'none', transform: `scale(${zoom})`, transformOrigin: 'center', transition: 'transform .12s ease' }}/>
        )}
        {viewerItems.length > 1 && <>
          <Box sx={{ position: 'fixed', top: 0, bottom: 0, left: { xs: 16, md: 36 }, zIndex: 3, display: 'flex', alignItems: 'center', pointerEvents: 'none' }}>
            <IconButton
              aria-label="上一张大图"
              disabled={viewerIndex <= 0}
              onClick={() => setViewerIndex(value => Math.max(0, value - 1))}
              sx={(theme) => ({
                pointerEvents: 'auto',
                width: 48,
                height: 48,
                opacity: viewerIndex <= 0 ? 0.25 : 0.78,
                bgcolor: alpha(theme.palette.common.black, 0.58),
                border: '1px solid rgba(255,255,255,0.22)',
                color: theme.palette.common.white,
                '&:hover': { opacity: 1, bgcolor: alpha(theme.palette.common.black, 0.85) },
              })}
            >
              <NavigateBeforeRoundedIcon sx={{ fontSize: 30 }}/>
            </IconButton>
          </Box>
          <Box sx={{ position: 'fixed', top: 0, bottom: 0, right: { xs: 16, md: 36 }, zIndex: 3, display: 'flex', alignItems: 'center', pointerEvents: 'none' }}>
            <IconButton
              aria-label="下一张大图"
              disabled={viewerIndex >= viewerItems.length - 1}
              onClick={() => setViewerIndex(value => Math.min(viewerItems.length - 1, value + 1))}
              sx={(theme) => ({
                pointerEvents: 'auto',
                width: 48,
                height: 48,
                opacity: viewerIndex >= viewerItems.length - 1 ? 0.25 : 0.78,
                bgcolor: alpha(theme.palette.common.black, 0.58),
                border: '1px solid rgba(255,255,255,0.22)',
                color: theme.palette.common.white,
                '&:hover': { opacity: 1, bgcolor: alpha(theme.palette.common.black, 0.85) },
              })}
            >
              <NavigateNextRoundedIcon sx={{ fontSize: 30 }}/>
            </IconButton>
          </Box>
        </>}
      </DialogContent>
      <DialogActions sx={{ flexWrap: 'wrap', gap: 0.5 }}>
        {(currentViewer?.type === 'Screenshot' || currentViewer?.type === 'Preview' || currentViewer?.type === 'ExtraPic') && (
          <>
            <Button variant="outlined" size="small" disabled={busy} onClick={() => void setScreenshotAsDisplay(currentViewer, 'wall')}>设为影片墙封面</Button>
            <Button variant="outlined" size="small" disabled={busy} onClick={() => void setScreenshotAsDisplay(currentViewer, 'detail')}>设为详情封面</Button>
            {currentViewer.type === 'Screenshot' && (
              <Button variant="outlined" size="small" disabled={busy} onClick={() => void setScreenshotAsDisplay(currentViewer, 'still')}>设为剧照</Button>
            )}
          </>
        )}
        <Button startIcon={<NavigateBeforeRoundedIcon/>} disabled={viewerIndex <= 0} onClick={() => setViewerIndex(value => Math.max(0, value - 1))}>上一张</Button>
        <Button endIcon={<NavigateNextRoundedIcon/>} disabled={viewerIndex >= viewerItems.length - 1} onClick={() => setViewerIndex(value => Math.min(viewerItems.length - 1, value + 1))}>下一张</Button>
        <Button startIcon={<ZoomOutRoundedIcon/>} onClick={() => setZoom(value => Math.max(.4, value - .25))}>缩小</Button>
        <Button startIcon={<ZoomInRoundedIcon/>} onClick={() => setZoom(value => Math.min(4, value + .25))}>放大</Button>
        <Button onClick={() => setZoom(1)}>适应窗口</Button>
        <Button onClick={enterFullscreen}>全屏</Button>
        <Button onClick={() => setViewerItems([])}>关闭</Button>
      </DialogActions>
    </Dialog>

    <MovieMetadataEditorDialog
      open={metadataEditorOpen}
      movieId={movie?.id}
      nextMovieId={neighbors.nextId}
      onClose={() => setMetadataEditorOpen(false)}
      onSaved={async (savedMovieId, message, goNext) => {
        invalidateCoverCrop(savedMovieId)
        invalidateMovieImages(savedMovieId)
        clearImageMemoryCacheForMovie(savedMovieId)
        invalidateMovieDetailCache(savedMovieId)
        setNotice(message)
        if (goNext && neighbors.nextId) {
          keepMetadataEditorOpenRef.current = true
          go(neighbors.nextId)
        } else {
          setMetadataEditorOpen(false)
          await loadMovie(savedMovieId)
        }
      }}
      onImagesChanged={async (targetMovieId, message) => {
        invalidateCoverCrop(targetMovieId)
        invalidateMovieImages(targetMovieId)
        clearImageMemoryCacheForMovie(targetMovieId)
        invalidateMovieDetailCache(targetMovieId)
        setHeroOverrideUrl(undefined)
        if (movieRef.current?.id === targetMovieId) await loadMovie(targetMovieId)
        if (message) setNotice(message)
      }}
    />

    <AiMovieEnrichDialog
      open={aiEnrichOpen}
      movieId={movie?.id}
      movieLabel={movie?.code || movie?.title || `影片 ${movie?.id ?? ''}`}
      aiStatus={aiStatus}
      onClose={() => setAiEnrichOpen(false)}
      onOpenSettings={() => navigate('/ai-providers?configure=1')}
      onOpenMetadataEditor={() => setMetadataEditorOpen(true)}
      onApplied={async (result) => {
        const targetId = movie?.id
        if (targetId) {
          invalidateCoverCrop(targetId)
          if ((result.downloadedImages ?? 0) > 0) {
            invalidateMovieImages(targetId)
            clearImageMemoryCacheForMovie(targetId)
            setHeroOverrideUrl(undefined)
          }
          invalidateMovieDetailCache(targetId)
          await loadMovie(targetId, ++loadSeq.current, { bypassCache: true })
          if ((result.downloadedImages ?? 0) > 0) {
            window.dispatchEvent(new CustomEvent('lmm:cover-display-updated', { detail: targetId }))
          }
        }
        setNotice(result.message)
      }}
    />

    <AiVisionLookupDialog
      open={aiVisionOpen}
      movieId={movie?.id}
      imageAssets={imageAssets}
      aiStatus={aiStatus}
      onClose={() => setAiVisionOpen(false)}
      onOpenSettings={() => navigate('/ai-providers?configure=1')}
      onAdoptCode={async (code, alsoSync) => {
        if (!movie) return
        const targetId = movie.id
        const result = await bridge.updateMovieNumber(targetId, code)
        invalidateMovieDetailCache(targetId)
        await loadMovie(targetId)
        setAiVisionOpen(false)
        setNotice(result.message)
        if (alsoSync) {
          syncMetadata()
        }
      }}
    />

    <Menu
      open={Boolean(entityCtxMenu)}
      onClose={() => setEntityCtxMenu(null)}
      anchorReference="anchorPosition"
      anchorPosition={entityCtxMenu ? { top: entityCtxMenu.mouseY, left: entityCtxMenu.mouseX } : undefined}
    >
      {entityCtxMenu && [
        <MenuItem
          key="toggle-fav"
          onClick={() => {
            const target = entityCtxMenu
            setEntityCtxMenu(null)
            toggleEntityFavorite(target.entityType, target.item)
          }}
        >
          <ListItemIcon sx={{ minWidth: 32, color: entityCtxMenu.item.isFavorite ? 'warning.main' : 'inherit' }}>
            {entityCtxMenu.item.isFavorite ? <StarRoundedIcon fontSize="small"/> : <StarBorderRoundedIcon fontSize="small"/>}
          </ListItemIcon>
          <ListItemText primary={
            entityCtxMenu.item.isFavorite
              ? `取消收藏「${entityCtxMenu.item.name}」`
              : `收藏${({ actor: '演员', genre: '标签', studio: '厂商', director: '导演', series: '系列' })[entityCtxMenu.entityType]}「${entityCtxMenu.item.name}」`
          }/>
        </MenuItem>,
        <MenuItem
          key="open-entity"
          onClick={() => {
            const target = entityCtxMenu
            setEntityCtxMenu(null)
            if (target.entityType === 'actor') {
              navigate(`/actors/${target.item.id}`)
            } else if (target.entityType === 'genre') {
              openFilteredWall('genreId', 'genreName', target.item)
            } else if (target.entityType === 'studio') {
              openFilteredWall('studioId', 'studioName', target.item)
            } else if (target.entityType === 'series') {
              openFilteredWall('seriesId', 'seriesName', target.item)
            } else {
              openFilteredWall('directorId', 'directorName', target.item)
            }
          }}
        >
          <ListItemIcon sx={{ minWidth: 32 }}><FolderRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary={entityCtxMenu.entityType === 'actor' ? '打开演员详情页' : '按该项筛选影片墙'}/>
        </MenuItem>,
      ]}
    </Menu>
  </Box>
}
