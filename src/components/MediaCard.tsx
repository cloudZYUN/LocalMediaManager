import CloudQueueRoundedIcon from '@mui/icons-material/CloudQueueRounded'
import CollectionsBookmarkRoundedIcon from '@mui/icons-material/CollectionsBookmarkRounded'
import FolderRoundedIcon from '@mui/icons-material/FolderRounded'
import StorageRoundedIcon from '@mui/icons-material/StorageRounded'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import NewReleasesRoundedIcon from '@mui/icons-material/NewReleasesRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import { Box, Card, CardContent, Checkbox, Chip, IconButton, Rating, Tooltip, Typography } from '@mui/material'
import { alpha } from '@mui/material/styles'
import { Children, memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import { SmartImage } from '@/components/SmartImage'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { movieWallCompactCard, movieWallGridGap, movieWallGridTemplate } from '@/components/workspace/movieWallGrid'
import { movieWallPageCapacity } from '@/components/workspace/movieWallPageCapacity'
import { defaultMovieWallDisplay, movieWallAspectRatio, type MovieWallDisplaySettings } from '@/components/workspace/movieWallDisplay'
import type { CoverCrop, MediaItem } from '@/types/media'
import { coverCropForMovie, getCachedCoverCrop, invalidateCoverCrop, subscribeCoverCropUpdate, type CoverCropBatchScope } from '@/services/coverCropBatch'
import { movieWallDiagnostic } from '@/components/workspace/movieWallDiagnostics'
import { formatBytes } from '@/utils/format'

const isRecent = (value: string) => {
  if (!value) return false
  const time = new Date(value).getTime()
  return Number.isFinite(time) && Date.now() - time < 30 * 24 * 60 * 60 * 1000
}

const overlayBadgeSx = {
  height: 20,
  fontSize: '0.6875rem',
  fontWeight: 700,
  borderRadius: 9999,
  '& .MuiChip-label': { px: 0.75, lineHeight: 1 },
  '& .MuiChip-icon': { fontSize: 13, ml: 0.5, mr: -0.25 },
} as const

function originalPosterUrl(url: string) {
  try {
    const parsed = new URL(url, typeof window === 'undefined' ? 'http://localhost' : window.location.href)
    parsed.searchParams.set('variant', 'original')
    parsed.searchParams.set('source', 'poster')
    parsed.searchParams.delete('ticket')
    return parsed.toString()
  } catch {
    return url
  }
}

function resolveDisplayCoverUrl(url: string | undefined, wallImageSource: MovieWallDisplaySettings['wallImageSource']) {
  if (!url) return url
  try {
    const parsed = new URL(url, typeof window === 'undefined' ? 'http://localhost' : window.location.href)
    const currentSource = parsed.searchParams.get('source')
    if (currentSource === wallImageSource) return url
    if (!parsed.pathname.includes('/images/')) return url
    parsed.searchParams.set('source', wallImageSource)
    if (wallImageSource === 'fanart') {
      parsed.searchParams.set('variant', 'original')
    }
    parsed.searchParams.delete('ticket')
    return parsed.toString()
  } catch {
    return url
  }
}

export function MediaCardGrid({ children, display = defaultMovieWallDisplay, onPageCapacityChange, measureOnly = false, diagnostic = movieWallDiagnostic }: { children?: ReactNode; display?: MovieWallDisplaySettings; onPageCapacityChange?: (capacity: number) => void; measureOnly?: boolean; diagnostic?: typeof movieWallDiagnostic }) {
  const gridRef = useRef<HTMLDivElement>(null)
  const hasItems = measureOnly || Children.count(children) > 0
  const cardScale = display.cardScale ?? 100
  useLayoutEffect(() => {
    const grid = gridRef.current
    if (!grid || !onPageCapacityChange || !hasItems) return
    let lastWidth = -1
    let lastViewportHeight = -1
    const aspectRatio = display.posterOrientation === 'landscape' ? (9 / 16) : (3 / 2)
    const updateCapacity = () => {
      const currentWidth = grid.clientWidth
      const currentViewportHeight = window.innerHeight
      if (Math.abs(currentWidth - lastWidth) < 1 && Math.abs(currentViewportHeight - lastViewportHeight) < 1) return
      const card = grid.firstElementChild as HTMLElement | null
      diagnostic('MOVIEWALL_RESIZE_OBSERVER_CALLBACK', { target: 'grid', width: grid.clientWidth, height: grid.clientHeight })
      if (!card) return
      const styles = window.getComputedStyle(grid)
      const gap = Number.parseFloat(styles.columnGap) || 0
      const rowGap = Number.parseFloat(styles.rowGap) || gap
      const gridRect = grid.getBoundingClientRect()
      const cardRect = card.getBoundingClientRect()
      const nominalCardHeight = cardRect.width > 0 ? cardRect.width * aspectRatio + 98 : cardRect.height
      const main = grid.closest('main')
      const scrollTop = main ? main.scrollTop : window.scrollY
      const stableTop = Math.max(0, gridRect.top + scrollTop)
      diagnostic('MOVIEWALL_MEASURE_EFFECT_ENTER', { containerRef: true, measureCardRef: true, containerClientWidth: grid.clientWidth, containerClientHeight: grid.clientHeight, containerRect: { width: gridRect.width, height: gridRect.height }, cardClientWidth: card.clientWidth, cardClientHeight: card.clientHeight, cardRect: { width: cardRect.width, height: nominalCardHeight } })
      const capacity = movieWallPageCapacity({
        containerWidth: gridRect.width, cardWidth: cardRect.width, cardHeight: nominalCardHeight,
        containerTop: stableTop, viewportHeight: currentViewportHeight, columnGap: gap,
        rowGap,
      })
      diagnostic('MOVIEWALL_CAPACITY_INPUT', { containerWidth: gridRect.width, containerHeight: gridRect.height, cardWidth: cardRect.width, cardHeight: nominalCardHeight, gap, rowGap, containerTop: stableTop, viewportHeight: currentViewportHeight })
      if (capacity === undefined) diagnostic('MOVIEWALL_CAPACITY_UNDEFINED', { reasons: { containerWidth: gridRect.width <= 0, containerHeight: gridRect.height <= 0, cardWidth: cardRect.width <= 0, cardHeight: nominalCardHeight <= 0 } })
      else {
        lastWidth = currentWidth
        lastViewportHeight = currentViewportHeight
        diagnostic('MOVIEWALL_CAPACITY_RESULT', { capacity })
        onPageCapacityChange(capacity)
      }
    }
    const observer = new ResizeObserver(updateCapacity)
    diagnostic('MOVIEWALL_RESIZE_OBSERVER_CREATE', { width: grid.clientWidth, height: grid.clientHeight })
    observer.observe(grid)
    window.addEventListener('resize', updateCapacity)
    updateCapacity()
    return () => { observer.disconnect(); diagnostic('MOVIEWALL_RESIZE_OBSERVER_DISCONNECT'); window.removeEventListener('resize', updateCapacity) }
  }, [hasItems, display.posterOrientation, display.posterSize, cardScale, onPageCapacityChange, measureOnly])

  return <Box ref={gridRef} sx={{
    display: 'grid',
    gridTemplateColumns: {
      xs: display.posterOrientation === 'portrait' ? 'repeat(3, minmax(0, 1fr))' : 'repeat(2, minmax(0, 1fr))',
      sm: movieWallGridTemplate(display.posterOrientation, display.posterSize, cardScale),
    },
    gap: { xs: 0.75, md: movieWallGridGap(cardScale) },
    alignItems: 'stretch',
    minWidth: 0,
    width: '100%',
  }}>{measureOnly ? <Box aria-hidden sx={{ width: '100%', '&::before': { content: '""', display: 'block', aspectRatio: movieWallAspectRatio[display.posterOrientation] }, '&::after': { content: '""', display: 'block', height: 114 } }} /> : children}</Box>
}

const isInteractiveCardControl = (target: EventTarget | null) =>
  Boolean((target as HTMLElement | null)?.closest('button, input, [role="checkbox"], .MuiRating-root, .media-play'))

const formatCoverPosition = (crop?: CoverCrop | null) =>
  crop ? `${(crop.focusX * 100).toFixed(2)}% ${(crop.focusY * 100).toFixed(2)}%` : '50% 50%'

export const MediaCard = memo(function MediaCard({ item, display = defaultMovieWallDisplay, onPlay, onOpen, selected, onSelect, onRatingClick, onContextMenu, coverCropScope }: { item: MediaItem; display?: MovieWallDisplaySettings; onPlay: (item: MediaItem) => void; onOpen?: (item: MediaItem) => void; selected?: boolean; onSelect?: (item: MediaItem, selected: boolean) => void; onRatingClick?: (item: MediaItem, value: number | null) => void; onContextMenu?: (event: MouseEvent, item: MediaItem) => void; coverCropScope?: CoverCropBatchScope }) {
  const { isMobile } = useMobileLayout()
  const resolvedSourceCoverUrl = useMemo(
    () => resolveDisplayCoverUrl(item.coverUrl, display.wallImageSource),
    [display.wallImageSource, item.coverUrl],
  )
  const [coverFailed, setCoverFailed] = useState(false)
  const [coverUrl, setCoverUrl] = useState(resolvedSourceCoverUrl)
  const [coverFallback, setCoverFallback] = useState(false)
  const [coverPosition, setCoverPosition] = useState(() => formatCoverPosition(item.coverCrop ?? getCachedCoverCrop(item.dataId)))
  const [animateCrop, setAnimateCrop] = useState(false)
  const coverVisible = useRef(false)
  const coverScopeRef = useRef<CoverCropBatchScope | undefined>(coverCropScope)
  const prevCoverRef = useRef({ id: item.dataId, url: resolvedSourceCoverUrl })
  const pointerDownOnControlRef = useRef(false)
  if (import.meta.env.DEV) console.debug('[MediaCard] Render Start', { id: item.dataId, code: item.code })
  useEffect(() => {
    setCoverFailed(false)
    setCoverFallback(false)
    setCoverUrl(resolvedSourceCoverUrl)
  }, [resolvedSourceCoverUrl])
  useEffect(() => {
    const coverChanged = prevCoverRef.current.id === item.dataId && prevCoverRef.current.url !== resolvedSourceCoverUrl
    prevCoverRef.current = { id: item.dataId, url: resolvedSourceCoverUrl }
    if (coverChanged && !item.coverCrop) {
      invalidateCoverCrop(item.dataId)
      coverVisible.current = false
    }
    setAnimateCrop(false)
    setCoverPosition(formatCoverPosition(item.coverCrop ?? getCachedCoverCrop(item.dataId)))
  }, [item.coverCrop, item.dataId, resolvedSourceCoverUrl])
  const resolveCoverFocus = useCallback((animate = false) => coverCropForMovie(item.dataId, coverCropScope)
    .then(crop => {
      setAnimateCrop(animate)
      setCoverPosition(formatCoverPosition(crop))
    })
    .catch(() => undefined), [coverCropScope, item.dataId])
  const handleCoverVisible = useCallback(() => {
    if (coverScopeRef.current !== coverCropScope) {
      coverScopeRef.current = coverCropScope
      coverVisible.current = false
    }
    if (coverVisible.current) return
    coverVisible.current = true
    if (item.coverCrop || getCachedCoverCrop(item.dataId)) return
    void resolveCoverFocus(false)
  }, [coverCropScope, item.coverCrop, item.dataId, resolveCoverFocus])
  useEffect(() => { coverVisible.current = false }, [coverUrl, item.dataId])
  useEffect(() => {
    return subscribeCoverCropUpdate(item.dataId, (crop) => {
      if (crop) {
        setAnimateCrop(true)
        setCoverPosition(formatCoverPosition(crop))
        return
      }
      if (coverVisible.current) {
        invalidateCoverCrop(item.dataId)
        void resolveCoverFocus(true)
      }
    })
  }, [coverCropScope, item.dataId, resolveCoverFocus])
  const handleCoverError = useCallback(() => {
    if (!coverFallback && item.coverUrl) {
      const fallback = originalPosterUrl(item.coverUrl)
      if (fallback !== coverUrl) {
        setCoverFallback(true)
        setCoverUrl(fallback)
        return
      }
    }
    setCoverFailed(true)
  }, [coverFallback, coverUrl, item.coverUrl])
  const recent = isRecent(item.importedAt)
  const compact = movieWallCompactCard(display.cardScale ?? 100)
  const isCollection = Boolean(item.isFolderCollection)
  const isStandardLibrary = !item.libraryType || item.libraryType === 'Standard'
  const displayTitle = item.title && !item.title.includes('\uFFFD') ? item.title : ''
  const primaryText = isCollection
    ? (displayTitle || item.folderPath || item.code || `合集 ${item.dataId}`)
    : (item.code || displayTitle || `影片 ${item.dataId}`)
  const secondaryTitle = isCollection
    ? `${item.folderSubfolderCount ? `${item.folderSubfolderCount} 个子目录 · ` : ''}${item.folderLibraryName || '文件夹合集'}`
    : (displayTitle && displayTitle !== item.code ? displayTitle : '')
  const episodeCount = item.folderItemCount ?? item.fileCount ?? 0
  const metadataStatus = item.metadataStatus
  const metadataStatusTooltip = metadataStatus.state === 'partial' && metadataStatus.missingItems.length > 0
    ? `${metadataStatus.label}：${metadataStatus.missingItems.join('、')}`
    : metadataStatus.label
  return (
    <Card data-lmm-movie-card role={onOpen ? 'button' : undefined} tabIndex={onOpen ? 0 : undefined} onContextMenu={(event) => { if (!isCollection) onContextMenu?.(event, item) }} onKeyDown={(event) => { if (event.target !== event.currentTarget) return; if (onOpen && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); onOpen(item) } }}
      onPointerDown={(event) => { pointerDownOnControlRef.current = isInteractiveCardControl(event.target) }}
      data-card-scale={display.cardScale ?? 100}
      onClick={(event) => {
        const startedOnControl = pointerDownOnControlRef.current
        pointerDownOnControlRef.current = false
        if (startedOnControl || event.defaultPrevented || isInteractiveCardControl(event.target)) return
        if (onOpen) onOpen(item)
      }} sx={{ overflow: 'hidden', minWidth: 0, height: '100%', display: 'flex', flexDirection: 'column', cursor: onOpen ? 'pointer' : 'default', position: 'relative', borderRadius: compact ? 1.75 : 2.25, borderColor: selected && !isCollection ? 'primary.main' : undefined,
        contentVisibility: 'auto', containIntrinsicSize: `auto ${display.posterOrientation === 'landscape' ? 330 : 390}px`,
        transition: 'transform .24s cubic-bezier(.2,.8,.2,1), border-color .22s ease, box-shadow .24s ease',
        ...(!isMobile && onOpen ? {
          '@media (hover: hover) and (pointer: fine)': {
            '&:hover': { transform: 'translateY(-6px) scale(1.01)', borderColor: 'primary.main', boxShadow: (theme) => `0 20px 42px ${alpha(theme.palette.common.black, theme.palette.mode === 'dark' ? .52 : .16)}` },
            '&:hover .media-play': { opacity: 1 },
            '&:hover .media-image': { transform: 'scale(1.05)' },
            '&:hover .media-vignette': { opacity: 1 },
          },
        } : undefined),
        '@media (prefers-reduced-motion: reduce)': { transition: 'none', '& .media-image, & .media-play, & .media-vignette': { transition: 'none' } } }}>
      <Box sx={{ position: 'relative', aspectRatio: movieWallAspectRatio[display.posterOrientation], bgcolor: 'action.hover', overflow: 'hidden' }}>
        {coverUrl && !coverFailed ? (
          <Box className="media-image" sx={{ position: 'absolute', inset: 0, transition: 'transform .38s cubic-bezier(.2,.8,.2,1)' }}>
            <SmartImage src={coverUrl} alt={primaryText} position={display.posterOrientation === 'landscape' ? '50% 50%' : coverPosition} animatePosition={display.posterOrientation === 'landscape' ? false : animateCrop} onVisible={handleCoverVisible} onError={handleCoverError}/>
          </Box>
        ) : (
          <Box sx={{ height: '100%', display: 'flex', flexDirection: 'column', alignItems: 'center', justifyContent: 'center', gap: 0.75, color: 'text.disabled', px: 1.5, textAlign: 'center', bgcolor: 'action.hover' }}>
            {isCollection && <FolderRoundedIcon sx={{ fontSize: isMobile ? 28 : 42, opacity: 0.45 }}/>}
            <Typography variant="caption" color="inherit">{isCollection ? '暂无封面' : '暂无海报'}</Typography>
          </Box>
        )}
        {!isCollection && item.storageType && item.storageType !== 'local' && (
          <Tooltip title={item.storageType === 'cloud_mount' ? '网盘挂载' : '远程网盘'}>
            <Box sx={{
              position: 'absolute', left: isMobile ? 5 : 7, bottom: isMobile ? 5 : 7, zIndex: 2,
              width: 20, height: 20, borderRadius: 1,
              display: 'grid', placeItems: 'center',
              bgcolor: 'rgba(10,13,20,.68)', color: 'common.white',
              border: '1px solid rgba(255,255,255,.28)', boxShadow: '0 2px 8px rgba(0,0,0,.28)',
            }}>
              {item.storageType === 'cloud_mount'
                ? <StorageRoundedIcon sx={{ fontSize: 13 }}/>
                : <CloudQueueRoundedIcon sx={{ fontSize: 14, color: '#a5f3fc' }}/>}
            </Box>
          </Tooltip>
        )}
        {!isMobile && <Box className="media-vignette" aria-hidden="true" sx={{ position: 'absolute', inset: 0, pointerEvents: 'none', opacity: 0, transition: 'opacity .24s ease', background: 'linear-gradient(180deg, rgba(6,8,14,.14) 0%, rgba(6,8,14,0) 42%, rgba(6,8,14,.58) 100%)' }}/>}
        {onSelect && !isCollection && (
          <Checkbox
            checked={Boolean(selected)}
            onClick={(event) => event.stopPropagation()}
            onChange={(_, checked) => onSelect(item, checked)}
            slotProps={{ input: { 'aria-label': `选择 ${primaryText}` } }}
            sx={{ position: 'absolute', top: isMobile ? 4 : 5, left: isMobile ? 4 : 5, zIndex: 2, p: isMobile ? .25 : .5, bgcolor: 'rgba(10,13,20,.78)', borderRadius: 1.5, color: 'common.white', '&.Mui-checked': { color: 'primary.light' } }}
          />
        )}
        <Box
          sx={{
            position: 'absolute',
            top: isMobile ? 4 : 6,
            left: isMobile ? (onSelect && !isCollection ? 28 : 4) : (onSelect && !isCollection ? 36 : 6),
            right: isMobile ? (onContextMenu && !isCollection ? 28 : (onSelect && !isCollection ? 28 : 4)) : (onSelect && !isCollection ? 36 : 6),
            display: 'flex',
            gap: isMobile ? .35 : .5,
            alignItems: 'center',
            justifyContent: 'center',
            flexWrap: 'nowrap',
            overflow: 'hidden',
            pointerEvents: 'none',
            '& > *': { pointerEvents: 'auto', flexShrink: 1, minWidth: 0 },
          }}
        >
          {isCollection && (
            <Chip
              size="small"
              color="primary"
              icon={isMobile ? undefined : <CollectionsBookmarkRoundedIcon sx={{ color: 'inherit !important' }}/>}
              label={isMobile ? `${episodeCount}集` : `合集 · ${episodeCount} 集`}
              sx={{
                ...overlayBadgeSx,
                bgcolor: (theme) => alpha(theme.palette.primary.main, .92),
                color: 'primary.contrastText',
              }}
            />
          )}
          {!isCollection && recent && (
            <Chip
              size="small"
              color="success"
              icon={isMobile ? undefined : <NewReleasesRoundedIcon sx={{ color: 'inherit !important' }}/>}
              label={isMobile ? '新' : '新加入'}
              sx={{
                ...overlayBadgeSx,
                display: (
                  (isMobile && ((item.fileCount ?? 1) > 1 || (item.segmentCount ?? 0) > 1))
                  || (!isMobile && ((item.fileCount ?? 1) > 1 || (item.segmentCount ?? 0) > 1) && metadataStatus.state !== 'complete')
                ) ? 'none' : 'inline-flex',
              }}
            />
          )}
          {!isCollection && ((item.fileCount ?? 1) > 1 || (item.segmentCount ?? 0) > 1) && (
            <Chip
              size="small"
              color="info"
              label={(item.segmentCount ?? 0) > 1 ? (isMobile ? `${item.segmentCount}段` : `${item.segmentCount} 个分段`) : (isMobile ? `${item.fileCount ?? 0}文件` : `${item.fileCount ?? 0} 个文件`)}
              sx={{
                ...overlayBadgeSx,
                bgcolor: 'rgba(10,13,20,.78)',
                color: 'common.white',
              }}
            />
          )}
          {!isCollection && !isMobile && isStandardLibrary && metadataStatus.state !== 'complete' && <Tooltip title={metadataStatusTooltip}>
            <Chip
              size="small"
              variant="outlined"
              color={metadataStatus.state === 'partial' ? 'warning' : 'default'}
              label={metadataStatus.label}
              sx={{
                ...overlayBadgeSx,
                bgcolor: 'rgba(10,13,20,.78)',
                color: 'common.white',
                borderColor: 'rgba(255,255,255,.32)',
              }}
            />
          </Tooltip>}
        </Box>
        {onContextMenu && isMobile && !isCollection && (
          <IconButton
            size="small"
            aria-label="更多操作"
            onClick={(event) => { event.stopPropagation(); onContextMenu(event, item) }}
            onDoubleClick={(event) => event.stopPropagation()}
            sx={{ position: 'absolute', top: 4, right: 4, zIndex: 2, width: 24, height: 24, bgcolor: 'rgba(10,13,20,.72)', color: 'common.white', '&:hover': { bgcolor: 'rgba(10,13,20,.9)' } }}
          >
            <MoreVertRoundedIcon sx={{ fontSize: 15 }}/>
          </IconButton>
        )}
        <Box
          sx={
            isMobile
              ? { position: 'absolute', zIndex: 3, right: 5, bottom: 5, pointerEvents: 'none' }
              : { position: 'absolute', inset: 0, zIndex: 3, display: 'flex', alignItems: 'center', justifyContent: 'center', pointerEvents: 'none' }
          }
        >
          <Tooltip title={isCollection ? '播放首集' : '播放'} disableInteractive slotProps={{ popper: { sx: { pointerEvents: 'none' } } }}>
            <IconButton
              className="media-play"
              onPointerDown={(event) => event.stopPropagation()}
              onMouseDown={(event) => event.stopPropagation()}
              onClick={(event) => { event.preventDefault(); event.stopPropagation(); onPlay(item) }}
              onDoubleClick={(event) => event.stopPropagation()}
              color="primary"
              sx={{
                pointerEvents: 'auto',
                opacity: isMobile ? 1 : 0,
                transition: 'opacity .22s ease, background-color .18s ease, box-shadow .2s ease, scale .14s cubic-bezier(.2,.8,.2,1)',
                bgcolor: 'rgba(15,23,42,.82)',
                border: '1px solid rgba(255,255,255,.26)',
                color: 'common.white',
                width: isMobile ? 28 : 48,
                height: isMobile ? 28 : 48,
                boxShadow: '0 8px 22px rgba(0,0,0,.38)',
                '&:hover': { bgcolor: 'primary.main', borderColor: 'primary.light', color: 'primary.contrastText', boxShadow: '0 10px 26px rgba(0,0,0,.48)' },
              }}
            >
              <PlayArrowRoundedIcon sx={{ fontSize: isMobile ? 16 : 26 }} />
            </IconButton>
          </Tooltip>
        </Box>
      </Box>
      <CardContent sx={isMobile ? { p: compact ? 0.4 : 0.55, flex: '1 1 auto', display: 'flex', flexDirection: 'column', '&:last-child': { pb: compact ? 0.45 : 0.6 } } : { px: compact ? 0.65 : 1, pt: compact ? 0.45 : 0.65, pb: compact ? 0.5 : 0.65, flex: '1 1 auto', display: 'flex', flexDirection: 'column', '&:last-child': { pb: compact ? 0.5 : 0.65 } }}>
        <Tooltip title={primaryText} placement="top"><Typography align="center" sx={isMobile ? { fontWeight: 700, fontSize: compact ? '0.68rem' : '0.74rem', lineHeight: 1.25, height: '2.5em', display: '-webkit-box', WebkitLineClamp: 2, WebkitBoxOrient: 'vertical', overflow: 'hidden', whiteSpace: 'normal', wordBreak: 'break-word' } : { fontWeight: 800, fontSize: compact ? '0.8rem' : '0.94rem', lineHeight: 1.25, height: '2.5em', display: '-webkit-box', WebkitLineClamp: 2, WebkitBoxOrient: 'vertical', overflow: 'hidden', whiteSpace: 'normal', wordBreak: 'break-word' }}>{isCollection ? primaryText : (item.code || `#${item.dataId}`)}</Typography></Tooltip>
        <Tooltip title={secondaryTitle || primaryText} placement="top"><Typography variant="caption" color="text.secondary" noWrap align="center" sx={{ display: 'block', mt: .1, height: isMobile ? 14 : 15, ...(isMobile ? { fontSize: '0.65rem', lineHeight: 1.2 } : { lineHeight: 1.25 }) }}>{secondaryTitle || '\u00A0'}</Typography></Tooltip>
        {isMobile ? (
          <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: .25, mt: .2, px: .1, height: 16 }}>
            <Typography variant="caption" color="text.secondary" noWrap sx={{ fontSize: '0.64rem' }}>
              {isCollection ? (item.importedAt?.slice(0, 10) || '文件夹合集') : (item.releaseDate?.slice(0, 10) || item.importedAt?.slice(0, 10) || '日期未知')}
            </Typography>
            {item.grade > 0 && (
              <Typography variant="caption" sx={{ fontWeight: 750, color: 'warning.main', fontSize: '0.66rem', flexShrink: 0 }}>
                {`★ ${item.grade}`}
              </Typography>
            )}
          </Box>
        ) : (
          <Box sx={{ mt: 'auto' }}>
            <Typography variant="body2" color="text.secondary" noWrap align="center" sx={{ mt: .2, fontSize: compact ? '0.72rem' : '0.78rem', lineHeight: 1.25, height: 17 }}>
              {isCollection
                ? `${item.importedAt?.slice(0, 10) || '日期未知'}${item.folderTotalBytes ? ` · ${formatBytes(item.folderTotalBytes)}` : ''}`
                : (item.releaseDate?.slice(0, 10) || item.importedAt?.slice(0, 10) || '日期未知')}
            </Typography>
            <Box onClick={(event) => event.stopPropagation()} onDoubleClick={(event) => event.stopPropagation()} sx={{ display: 'flex', justifyContent: 'center', height: compact ? 20 : 23 }}>
              <Tooltip title={onRatingClick && !isCollection ? '收藏评分：点击 1–5 星自动加入「我的收藏」' : ''}>
                <Box sx={{ display: 'inline-flex' }}>
                  <Rating size="medium" readOnly={!onRatingClick || isCollection} value={Math.max(0, Math.min(5, item.grade))} onChange={(_, value) => onRatingClick?.(item, value)} sx={{ mt: .2, display: 'flex', '& .MuiRating-icon': { mx: .05, fontSize: compact ? '1rem' : '1.15rem' } }} />
                </Box>
              </Tooltip>
            </Box>
          </Box>
        )}
      </CardContent>
    </Card>
  )
})
