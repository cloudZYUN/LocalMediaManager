import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import { Box, Button, Card, CardContent, Checkbox, Chip, Rating, Stack, Tooltip, Typography } from '@mui/material'
import { memo, useEffect, useMemo, useRef } from 'react'
import type { MouseEvent } from 'react'
import { useNavigate } from 'react-router'
import { MediaCard, MediaCardGrid } from '@/components/MediaCard'
import { EmptyState, SectionTitle } from '@/components/ProductComponents'
import type { MovieWallDisplaySettings } from '@/components/workspace/movieWallDisplay'
import type { MediaItem, MovieDetail } from '@/types/media'
import type { WorkspaceViewMode } from '@/components/workspace/Workspace'
import { bridge } from '@/services/bridge'
import { playMovie } from '@/services/desktopPlayback'
import { movieWallDiagnostic } from '@/components/workspace/movieWallDiagnostics'
import { formatVisiblePath, useVisiblePathMappings } from '@/services/visiblePath'
import type { CoverCropBatchScope } from '@/services/coverCropBatch'

export function useMovieActions({
  onNotice,
  onChooseFile,
}: {
  onNotice: (message: string) => void
  onChooseFile?: (item: MediaItem, movie: MovieDetail) => void
}) {
  const navigate = useNavigate()
  const callbacks = useRef({ onNotice, onChooseFile })
  callbacks.current = { onNotice, onChooseFile }
  return useMemo(() => ({
    openMovie: (item: MediaItem | { dataId?: number; movieId?: number }, context?: unknown) => {
      const id = 'dataId' in item ? item.dataId : item.movieId
      if (id) navigate(`/movies/${id}`, context ? { state: { context } } : undefined)
    },
    playMovie: (item: MediaItem) => {
      if ((item.fileCount ?? 1) <= 1 || !callbacks.current.onChooseFile) {
        return playMovie(item.dataId, undefined, undefined, { code: item.code, title: item.title })
          .then(() => callbacks.current.onNotice(`正在打开：${item.code || item.title || item.dataId}`))
          .catch((reason: Error) => callbacks.current.onNotice(reason.message))
      }
      return bridge.movie(item.dataId).then(movie => {
        const playable = movie.mediaFiles.filter(file => file.existsState !== 'Missing')
        if (playable.length > 1 && callbacks.current.onChooseFile) { callbacks.current.onChooseFile(item, movie); return }
        return playMovie(item.dataId, undefined, undefined, { code: movie.code, title: movie.title, lastPositionSeconds: movie.lastPositionSeconds ?? 0 })
          .then(() => callbacks.current.onNotice(`正在打开：${item.code || item.title || item.dataId}`))
      }).catch((reason: Error) => callbacks.current.onNotice(reason.message))
    },
  }), [navigate])
}

export const MovieResultContainer = memo(function MovieResultContainer({
  title,
  total,
  items,
  view = 'grid',
  display,
  onPlay,
  onOpen,
  emptyTitle = '暂无影片',
  emptyDescription = '有可展示的影片后会显示在这里。',
  selectable,
  selectedIds = [],
  onSelect,
  onRatingClick,
  onContextMenu,
  onPageCapacityChange,
  measureOnly = false,
  onDiagnostic = movieWallDiagnostic,
  coverCropScope,
}: {
  title?: string
  total?: number
  items: MediaItem[]
  view?: WorkspaceViewMode
  display: MovieWallDisplaySettings
  onPlay: (item: MediaItem) => void
  onOpen: (item: MediaItem) => void
  emptyTitle?: string
  emptyDescription?: string
  selectable?: boolean
  selectedIds?: number[]
  onSelect?: (item: MediaItem, selected: boolean) => void
  onRatingClick?: (item: MediaItem, value: number | null) => void
  onContextMenu?: (event: MouseEvent, item: MediaItem) => void
  onPageCapacityChange?: (capacity: number) => void
  measureOnly?: boolean
  onDiagnostic?: typeof movieWallDiagnostic
  coverCropScope?: CoverCropBatchScope
}) {
  onDiagnostic('MOVIEWALL_MEASURE_RENDER', { measureOnly, itemsLength: items.length, containerMounted: true })
  const selectedSet = useMemo(() => new Set(selectedIds), [selectedIds])
  useEffect(() => {
    if (import.meta.env.DEV) console.debug('[MovieWall] Received Count', { count: items.length, total })
  }, [items.length, total])
  if (measureOnly) return <Box aria-hidden sx={{ position: 'relative', width: '100%', height: 0 }}>
    <Box sx={{ position: 'absolute', insetInline: 0, top: 0, visibility: 'hidden', pointerEvents: 'none' }}>
      <MediaCardGrid display={display} onPageCapacityChange={onPageCapacityChange} measureOnly />
    </Box>
  </Box>
  return <Stack spacing={2}>
    {title && <SectionTitle title={total === undefined ? title : `${title}（${total}）`}/>}
    {items.length === 0 ? <EmptyState title={emptyTitle} description={emptyDescription}/> : view === 'list'
      ? <MovieList items={items} selectable={selectable} selectedSet={selectedSet} onSelect={onSelect} onPlay={onPlay} onOpen={onOpen} onContextMenu={onContextMenu} onRatingClick={onRatingClick}/>
      : <MediaCardGrid display={display} onPageCapacityChange={onPageCapacityChange} diagnostic={onDiagnostic}>{items.map(item => <MediaCard key={item.isFolderCollection ? `folder-${item.folderLibraryId ?? 0}-${item.folderPath ?? item.dataId}` : item.dataId} item={item} display={display} selected={selectedSet.has(item.dataId)} onSelect={selectable ? onSelect : undefined} onRatingClick={onRatingClick} onContextMenu={onContextMenu} onPlay={onPlay} onOpen={onOpen} coverCropScope={coverCropScope}/>)}</MediaCardGrid>}
  </Stack>
})

function MovieList({ items, selectable, selectedSet, onSelect, onPlay, onOpen, onContextMenu, onRatingClick }: { items: MediaItem[]; selectable?: boolean; selectedSet?: Set<number>; onSelect?: (item: MediaItem, selected: boolean) => void; onPlay: (item: MediaItem) => void; onOpen: (item: MediaItem) => void; onContextMenu?: (event: MouseEvent, item: MediaItem) => void; onRatingClick?: (item: MediaItem, value: number | null) => void }) {
  useVisiblePathMappings()
  return <Stack spacing={1}>
    {items.map(item => {
      const isCollection = Boolean(item.isFolderCollection)
      const title = item.title || item.code || `#${item.dataId}`
      const isSelected = !isCollection && Boolean(selectedSet?.has(item.dataId))
      const episodeCount = item.folderItemCount ?? item.fileCount ?? 0
      return <Card key={isCollection ? `folder-${item.folderLibraryId ?? 0}-${item.folderPath ?? item.dataId}` : item.dataId} variant="outlined" onClick={() => onOpen(item)} onContextMenu={(event) => { if (!isCollection) onContextMenu?.(event, item) }} sx={{ cursor: 'pointer', borderColor: isSelected ? 'primary.main' : undefined }}><CardContent sx={{ py: 1.25, '&:last-child': { pb: 1.25 } }}>
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: selectable && onSelect ? 'auto minmax(130px,.7fr) minmax(220px,1.3fr) 120px auto' : 'minmax(130px,.7fr) minmax(220px,1.3fr) 120px auto' }, gap: 1.25, alignItems: 'center' }}>
          {selectable && onSelect && (isCollection ? <Box sx={{ width: 26 }} /> : <Checkbox size="small" checked={isSelected} onClick={(event) => event.stopPropagation()} onChange={(_, checked) => onSelect(item, checked)} slotProps={{ input: { 'aria-label': `选择 ${title}` } }} sx={{ p: .25 }}/>)}
          <Box sx={{ minWidth: 0 }}><Stack direction="row" spacing={.5} sx={{ alignItems: 'center' }}><Typography noWrap sx={{ fontWeight: 800 }}>{isCollection ? `合集 · ${episodeCount} 集` : (item.code || `#${item.dataId}`)}</Typography>{!isCollection && item.storageType === 'cloud_mount' && <Chip size="small" label="挂载" variant="outlined"/>}{!isCollection && item.storageType === 'remote_cloud' && <Chip size="small" label="远程" color="info" variant="outlined"/>}</Stack><Typography variant="caption" color="text.secondary">{isCollection ? (item.folderLibraryName || '文件夹合集') : `ID ${item.dataId}`}</Typography></Box>
          <Tooltip title={title}><Typography noWrap>{title}</Typography></Tooltip>
          <Box onClick={(event) => event.stopPropagation()} onDoubleClick={(event) => event.stopPropagation()}>
            <Rating size="small" readOnly={!onRatingClick || isCollection} value={Math.max(0, Math.min(5, item.grade || 0))} onChange={(_, value) => onRatingClick?.(item, value)}/>
          </Box>
          <Stack direction="row" spacing={.5} sx={{ justifyContent: 'flex-end', alignItems: 'center' }}>
            <Button size="small" startIcon={<PlayArrowRoundedIcon/>} onClick={(event) => { event.stopPropagation(); onPlay(item) }}>{isCollection ? '播首集' : '播放'}</Button>
            <Button size="small" startIcon={<OpenInNewRoundedIcon/>} onClick={(event) => { event.stopPropagation(); onOpen(item) }}>{isCollection ? '打开合集' : '详情'}</Button>
          </Stack>
        </Box>
        {item.path && <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: .75, overflowWrap: 'anywhere' }}>{formatVisiblePath(item.path)}</Typography>}
      </CardContent></Card>
    })}
  </Stack>
}

