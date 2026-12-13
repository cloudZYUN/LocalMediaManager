import ArrowBackRoundedIcon from '@mui/icons-material/ArrowBackRounded'
import CollectionsBookmarkRoundedIcon from '@mui/icons-material/CollectionsBookmarkRounded'
import DriveFileRenameOutlineRoundedIcon from '@mui/icons-material/DriveFileRenameOutlineRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import FolderRoundedIcon from '@mui/icons-material/FolderRounded'
import KeyboardArrowDownRoundedIcon from '@mui/icons-material/KeyboardArrowDownRounded'
import PhotoCameraRoundedIcon from '@mui/icons-material/PhotoCameraRounded'
import PhotoLibraryRoundedIcon from '@mui/icons-material/PhotoLibraryRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import { Box, Breadcrumbs, Button, Chip, Dialog, DialogActions, DialogContent, DialogTitle, LinearProgress, Link, ListItemButton, ListItemText, Menu, MenuItem, Paper, Stack, Tooltip, Typography } from '@mui/material'
import { useCallback, useEffect, useMemo, useRef, useState, type MouseEvent } from 'react'
import { useNavigate, useParams, useSearchParams } from 'react-router'
import { appConfirm } from '@/components/AppConfirmDialog'
import { RenamePreviewDialog } from '@/components/RenamePreviewDialog'
import { SmartImage } from '@/components/SmartImage'
import { UnifiedSearchField } from '@/components/UnifiedSearchField'
import { FloatingPagination } from '@/components/workspace/FloatingPagination'
import { defaultMovieWallDisplay, normalizeMovieWallDisplay, type MovieWallDisplaySettings } from '@/components/workspace/movieWallDisplay'
import { MovieResultContainer, useMovieActions } from '@/components/workspace/MovieResults'
import { MovieWallContextOverlay, useMovieWallBatchControls } from '@/components/workspace/MovieWallBatchControls'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { ViewModeToggle, WorkspacePage, refreshAction, type WorkspaceAction, type WorkspaceViewMode } from '@/components/workspace/Workspace'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { bridge, invalidateBridgeCache, isUserStateOrPlaybackPath, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { showToast } from '@/services/toast'
import { cancelPendingCoverCrops, createCoverCropScope, type CoverCropBatchScope } from '@/services/coverCropBatch'
import { playMovie, playMovieFile } from '@/services/desktopPlayback'
import { prefetchMovieImageTickets } from '@/services/imageResources'
import type { FolderCollectionDetail, MediaItem, MovieDetail, OrganizerLaunchResult, OrganizerPreview } from '@/types/media'
import type { RenameSettings } from '@/types/settings'
import { formatBytes } from '@/utils/format'
import { scrollMainTo } from '@/utils/mainScroll'

const ratingOptions = [
  { value: 'all', label: '全部评分' },
  { value: 'unrated', label: '未评分' },
  { value: '5', label: '★★★★★' },
  { value: '4', label: '★★★★' },
  { value: '3', label: '★★★' },
  { value: '2', label: '★★' },
  { value: '1', label: '★' },
]

const imageOptions = [
  { value: 'all', label: '全部图片' },
  { value: 'missing', label: '缺少图片' },
  { value: 'missing-screenshot', label: '缺少截图' },
  { value: 'normal', label: '图片正常' },
]

const sortOptions = [
  { value: 'title', label: '名称' },
  { value: 'newest', label: '导入时间' },
  { value: 'rating', label: '个人评分' },
  { value: 'size', label: '文件大小' },
]

function sortBase(value: string) {
  const raw = value.split(':', 1)[0]
  return raw === 'oldest' ? 'newest' : raw
}
function sortDirection(value: string) {
  if (value.startsWith('oldest')) return value.endsWith(':desc') ? 'desc' : 'asc'
  if (value.endsWith(':asc')) return 'asc'
  if (value.endsWith(':desc')) return 'desc'
  return sortBase(value) === 'title' ? 'asc' : 'desc'
}
function defaultSortDirection(value: string) { return value === 'title' ? 'asc' : 'desc' }
function sortLabel(value: string) {
  const base = sortBase(value)
  const dir = sortDirection(value) === 'asc' ? '正序' : '倒序'
  return `${sortOptions.find(item => item.value === base)?.label ?? '名称'} ${dir}`
}

export default function FolderCollectionPage() {
  const navigate = useNavigate()
  const { libraryId } = useParams()
  const numericLibraryId = Number(libraryId || 0)
  const [searchParams, setSearchParams] = useSearchParams()
  const folderPath = (searchParams.get('path') ?? '').trim()
  const activeSubfolder = (searchParams.get('sub') ?? '').trim()
  const { isMobile } = useMobileLayout()

  const [detail, setDetail] = useState<FolderCollectionDetail>()
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const setNotice = useCallback((msg: string) => { if (msg) showToast({ message: msg, severity: 'info' }) }, [])
  const [page, setPage] = useState(1)
  const [adaptivePageSize, setAdaptivePageSize] = useState(48)
  const [view, setView] = useState<WorkspaceViewMode>('grid')
  const [movieWallDisplay, setMovieWallDisplay] = useState<MovieWallDisplaySettings>(defaultMovieWallDisplay)
  const [searchInput, setSearchInput] = useState('')
  const [query, setQuery] = useState('')
  const [ratingFilter, setRatingFilter] = useState('all')
  const [imageStatus, setImageStatus] = useState('all')
  const [sort, setSort] = useState('title:asc')
  const [reloadSignal, setReloadSignal] = useState(0)
  const [menuAnchor, setMenuAnchor] = useState<{ el: HTMLElement; kind: 'rating' | 'image' | 'sort' }>()
  const [fileChoice, setFileChoice] = useState<{ item: MediaItem; movie: MovieDetail }>()
  const [screenshotBusy, setScreenshotBusy] = useState(false)
  const [subfoldersExpanded, setSubfoldersExpanded] = useState(false)
  const [coverPickerOpen, setCoverPickerOpen] = useState(false)
  const [coverBusy, setCoverBusy] = useState(false)
  const [collectionRenameState, setCollectionRenameState] = useState<{
    open: boolean; movieIds: number[]; preview?: OrganizerPreview; renameSettings?: RenameSettings; loading: boolean; error: string
  }>({ open: false, movieIds: [], loading: false, error: '' })

  const [coverCropScope, setCoverCropScope] = useState<CoverCropBatchScope>(() => createCoverCropScope())
  const coverCropScopeRef = useRef(coverCropScope)
  const loadSeqRef = useRef(0)
  const loadAbortRef = useRef<AbortController | undefined>(undefined)

  useEffect(() => {
    bridge.allSettings()
      .then(settings => {
        if (settings.movieWallDisplay) setMovieWallDisplay(normalizeMovieWallDisplay(settings.movieWallDisplay))
      })
      .catch(() => undefined)
  }, [])

  const effectivePageSize = view === 'grid' ? adaptivePageSize : 48
  const items = detail?.movies.items ?? []
  const total = detail?.movies.total ?? 0
  const totalPages = Math.max(1, Math.ceil(total / effectivePageSize))

  const refresh = useCallback(() => {
    invalidateBridgeCache('/api/libraries/')
    invalidateBridgeCache('/api/search/advanced')
    setReloadSignal(value => value + 1)
  }, [])

  const playCollectionEpisode = useCallback((targetItem: MediaItem) => {
    const queue = items.map(ep => ({ movieId: ep.dataId, displayName: ep.code || ep.title }))
    const queueIndex = items.findIndex(ep => ep.dataId === targetItem.dataId)
    void playMovie(targetItem.dataId, undefined, undefined, {
      code: targetItem.code,
      title: targetItem.title,
      queue: queue.length > 1 ? queue : undefined,
      queueIndex: queueIndex >= 0 ? queueIndex : undefined,
    })
      .then(() => setNotice(`正在打开：${targetItem.code || targetItem.title || targetItem.dataId}`))
      .catch((reason: Error) => setNotice(reason.message))
  }, [items])

  const setAsCollectionCover = useCallback(async (targetMovieId: number) => {
    if (!numericLibraryId || !folderPath || coverBusy) return
    setCoverBusy(true)
    try {
      const result = await bridge.setFolderCollectionCover(numericLibraryId, folderPath, targetMovieId)
      setCoverPickerOpen(false)
      setNotice(result.message || '已设为文件夹合集封面。')
      refresh()
    } catch (reason) {
      setNotice((reason as Error).message || '设置合集封面失败。')
    } finally {
      setCoverBusy(false)
    }
  }, [coverBusy, folderPath, numericLibraryId, refresh])

  const clearCustomCollectionCover = useCallback(async () => {
    if (!numericLibraryId || !folderPath || coverBusy) return
    setCoverBusy(true)
    try {
      const result = await bridge.clearFolderCollectionCover(numericLibraryId, folderPath)
      setCoverPickerOpen(false)
      setNotice(result.message || '已恢复自动挑选合集封面。')
      refresh()
    } catch (reason) {
      setNotice((reason as Error).message || '恢复自动封面失败。')
    } finally {
      setCoverBusy(false)
    }
  }, [coverBusy, folderPath, numericLibraryId, refresh])

  useEffect(() => {
    const onDataChanged = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (isUserStateOrPlaybackPath(path)) return
      refresh()
    }
    const onCoverUpdated = () => refresh()
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    window.addEventListener('lmm:cover-display-updated', onCoverUpdated)
    return () => {
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
      window.removeEventListener('lmm:cover-display-updated', onCoverUpdated)
    }
  }, [refresh])

  const load = useCallback((showLoading = true) => {
    if (!numericLibraryId || !folderPath) {
      setError('缺少有效的文件夹合集路径。')
      setLoading(false)
      return
    }
    cancelPendingCoverCrops(coverCropScopeRef.current)
    const nextScope = createCoverCropScope()
    coverCropScopeRef.current = nextScope
    loadAbortRef.current?.abort()
    const controller = new AbortController()
    loadAbortRef.current = controller
    const seq = ++loadSeqRef.current
    if (showLoading) setLoading(true)
    setError('')
    bridge.folderCollectionDetail(numericLibraryId, folderPath, {
      subfolder: activeSubfolder || undefined,
      query,
      ratingFilter,
      imageStatus,
      sort,
      limit: effectivePageSize,
      offset: (page - 1) * effectivePageSize,
    }, controller.signal)
      .then((result) => {
        if (seq !== loadSeqRef.current || controller.signal.aborted) return
        if (result.movies.items.length > 0) {
          void prefetchMovieImageTickets(result.movies.items.map(item => item.dataId))
        }
        setCoverCropScope(nextScope)
        setDetail(result)
      })
      .catch((reason: Error) => {
        if (seq === loadSeqRef.current && !controller.signal.aborted) setError(reason.message)
      })
      .finally(() => {
        if (seq === loadSeqRef.current) setLoading(false)
      })
  }, [activeSubfolder, effectivePageSize, folderPath, imageStatus, numericLibraryId, page, query, ratingFilter, sort])

  useEffect(() => { setSubfoldersExpanded(false) }, [folderPath, numericLibraryId])
  useEffect(() => { load(true) }, [load])
  const mountedReloadRef = useRef(false)
  useEffect(() => {
    if (!mountedReloadRef.current) {
      mountedReloadRef.current = true
      return
    }
    if (reloadSignal > 0) load(false)
  }, [reloadSignal, load])
  useEffect(() => () => { loadAbortRef.current?.abort(); cancelPendingCoverCrops(coverCropScopeRef.current) }, [])

  const movieActions = useMovieActions({
    onNotice: setNotice,
    onChooseFile: (item, movie) => setFileChoice({ item, movie }),
  })

  const controls = useMovieWallBatchControls({
    resetKey: `${numericLibraryId}:${folderPath}:${activeSubfolder}`,
    onNotice: setNotice,
    onBatchUpdated: refresh,
    enableEditEscape: true,
    hideSyncActions: true,
    hasBlockingModal: collectionRenameState.open || Boolean(fileChoice),
    resolveFilteredMovieIds: (_, signal) => bridge.folderCollectionMovieIds(numericLibraryId, folderPath, {
      subfolder: activeSubfolder || undefined,
      query,
      ratingFilter,
      imageStatus,
      sort,
    }, signal),
  })
  const { selected, setSelected, setEditMode } = controls

  const saveRating = useCallback((item: MediaItem, value: number | null) => {
    setDetail(current => current ? {
      ...current,
      movies: {
        ...current.movies,
        items: current.movies.items.map(movie => movie.dataId === item.dataId ? { ...movie, grade: value ?? 0, favorite: value !== null && value >= 1 } : movie),
      },
    } : current)
    void bridge.setUserState(item.dataId, value === null ? { clearRating: true } : { rating: value })
      .then(() => {
        setNotice(value === null ? '已清除收藏评分并取消收藏' : `已评 ${value} 星并加入「我的收藏」`)
        invalidateBridgeCache('/api/search/advanced')
        invalidateBridgeCache('/api/libraries/')
      })
      .catch((reason: Error) => {
        setNotice(reason.message)
        load(false)
      })
  }, [load])

  const openCollectionRename = async () => {
    setCollectionRenameState({ open: true, movieIds: [], loading: true, error: '' })
    try {
      const [{ movieIds }, renameRule] = await Promise.all([
        bridge.folderCollectionMovieIds(numericLibraryId, folderPath, {
          subfolder: activeSubfolder || undefined,
          query,
          ratingFilter,
          imageStatus,
          sort,
        }),
        bridge.renameSettings(),
      ])
      if (movieIds.length === 0) {
        setCollectionRenameState({ open: false, movieIds: [], loading: false, error: '' })
        setNotice('当前合集下没有可重命名的视频。')
        return
      }
      const codedTemplate = (renameRule?.template ?? '{VID}+{Label}+{ActorNames}').trim()
      const uncodedTemplate = (renameRule?.uncodedTemplate ?? '{Title}+{Label}').trim()
      const preview = await bridge.organizerDryRun(movieIds, codedTemplate, undefined, renameRule, {
        useRenameSettings: true,
        uncodedTemplate,
        skipUncodedMovies: false,
      })
      setCollectionRenameState({ open: true, movieIds, preview, renameSettings: renameRule, loading: false, error: '' })
    } catch (reason) {
      setCollectionRenameState(current => ({ ...current, loading: false, error: (reason as Error).message || '生成重命名预览失败。' }))
    }
  }

  const createCollectionScreenshots = async () => {
    if (screenshotBusy || total === 0) return
    if (!(await appConfirm({
      title: '整夹生成截图',
      message: `将为当前合集范围内 ${total} 部视频创建截图任务，任务将在后台按顺序执行。若包含网盘视频，将自动切换为防风控低速模式（全局单并发、部间冷却 6 秒）。`,
      confirmText: '开始生成',
    }))) return
    setScreenshotBusy(true)
    try {
      const { movieIds } = await bridge.folderCollectionMovieIds(numericLibraryId, folderPath, {
        subfolder: activeSubfolder || undefined,
        query,
        ratingFilter,
        imageStatus,
        sort,
      })
      let succeeded = 0
      let failed = 0
      for (let i = 0; i < movieIds.length; i += 4) {
        const chunk = await Promise.allSettled(movieIds.slice(i, i + 4).map(id => bridge.generateMovieImage(id, 'Screenshot', false)))
        for (const res of chunk) {
          if (res.status === 'fulfilled') succeeded += 1
          else failed += 1
        }
      }
      setNotice(`已为当前合集创建 ${succeeded} 个截图任务${failed ? `（${failed} 个失败）` : ''}，可在任务中心查看进度。${succeeded > 0 ? '含网盘视频时将自动按低速单并发防风控模式执行。' : ''}`)
    } catch (reason) {
      setNotice((reason as Error).message)
    } finally {
      setScreenshotBusy(false)
    }
  }

  const context = useMemo(() => ({
    total,
    items,
    loading,
    query,
    filters: { query, libraryId: numericLibraryId, sort, ratingFilter, imageStatus: imageStatus !== 'all' ? imageStatus : undefined },
    reload: load,
    folderMode: true,
    libraryId: numericLibraryId,
    folderPath: activeSubfolder ? `${folderPath}:${activeSubfolder}` : folderPath,
  }), [activeSubfolder, folderPath, imageStatus, items, load, loading, numericLibraryId, query, ratingFilter, sort, total])

  const primaryActions: WorkspaceAction[] = controls.editMode
    ? []
    : [
      { key: 'back', label: '返回影片墙', icon: <ArrowBackRoundedIcon/>, variant: 'outlined', onClick: () => { if (window.history.length > 1) navigate(-1); else navigate('/media') } },
      { key: 'edit', label: '编辑分集', icon: <EditRoundedIcon/>, variant: 'outlined', onClick: controls.enterEditMode },
      refreshAction(refresh, '刷新'),
    ]

  const selectSubfolder = (nextSub: string) => {
    setPage(1)
    setSelected([])
    setEditMode(false)
    const next = new URLSearchParams(searchParams)
    if (nextSub) next.set('sub', nextSub)
    else next.delete('sub')
    setSearchParams(next, { replace: true })
  }

  const clearFilters = () => {
    setSearchInput('')
    setQuery('')
    setRatingFilter('all')
    setImageStatus('all')
    setSort('title:asc')
    setPage(1)
    if (activeSubfolder) selectSubfolder('')
  }

  const activeFilterCount = (query ? 1 : 0) + (ratingFilter !== 'all' ? 1 : 0) + (imageStatus !== 'all' ? 1 : 0) + (sort !== 'title:asc' ? 1 : 0) + (activeSubfolder ? 1 : 0)

  const headerSearch = <UnifiedSearchField
    value={searchInput}
    onChange={setSearchInput}
    onSubmit={() => { setPage(1); setQuery(searchInput.trim()) }}
    onClear={() => { setSearchInput(''); setQuery(''); setPage(1) }}
    placeholder="搜索合集内文件名、标题、标签……"
    sx={{ width: '100%', minWidth: 0, '& .MuiInputBase-root': { height: 36, borderRadius: 1.25, bgcolor: 'background.paper' } }}
  />

  const openMenu = (event: MouseEvent<HTMLButtonElement>, kind: 'rating' | 'image' | 'sort') => {
    setMenuAnchor({ el: event.currentTarget, kind })
  }

  const filters = <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
    <Button size="small" variant="outlined" color="inherit" endIcon={<KeyboardArrowDownRoundedIcon fontSize="small"/>} onClick={e => openMenu(e, 'rating')}>
      {ratingOptions.find(item => item.value === ratingFilter)?.label ?? '全部评分'}
    </Button>
    <Button size="small" variant="outlined" color="inherit" endIcon={<KeyboardArrowDownRoundedIcon fontSize="small"/>} onClick={e => openMenu(e, 'image')}>
      {imageOptions.find(item => item.value === imageStatus)?.label ?? '全部图片'}
    </Button>
    <Button size="small" variant="outlined" color="inherit" endIcon={<KeyboardArrowDownRoundedIcon fontSize="small"/>} onClick={e => openMenu(e, 'sort')}>
      {sortLabel(sort)}
    </Button>
    <ViewModeToggle value={view} onChange={setView}/>
    <Menu open={Boolean(menuAnchor)} anchorEl={menuAnchor?.el} onClose={() => setMenuAnchor(undefined)}>
      {menuAnchor?.kind === 'rating' && ratingOptions.map(item => (
        <MenuItem key={item.value} selected={ratingFilter === item.value} onClick={() => { setRatingFilter(item.value); setPage(1); setMenuAnchor(undefined) }}>
          {item.label}
        </MenuItem>
      ))}
      {menuAnchor?.kind === 'image' && imageOptions.map(item => (
        <MenuItem key={item.value} selected={imageStatus === item.value} onClick={() => { setImageStatus(item.value); setPage(1); setMenuAnchor(undefined) }}>
          {item.label}
        </MenuItem>
      ))}
      {menuAnchor?.kind === 'sort' && sortOptions.map(item => (
        <MenuItem key={item.value} selected={sortBase(sort) === item.value} onClick={() => {
          const next = sortBase(sort) === item.value
            ? `${item.value}:${sortDirection(sort) === 'asc' ? 'desc' : 'asc'}`
            : `${item.value}:${defaultSortDirection(item.value)}`
          setSort(next)
          setPage(1)
          setMenuAnchor(undefined)
        }}>
          {item.label}
        </MenuItem>
      ))}
    </Menu>
  </Stack>

  const stats = detail && (
    <Stack spacing={1.25}>
      <Breadcrumbs aria-label="合集路径">
        <Link component="button" underline="hover" color="primary" onClick={() => navigate('/media')} sx={{ border: 0, bgcolor: 'transparent', cursor: 'pointer', font: 'inherit', p: 0 }}>
          影片墙
        </Link>
        <Link component="button" underline="hover" color="primary" onClick={() => navigate(`/media?libraryId=${numericLibraryId}&libraryName=${encodeURIComponent(detail.libraryName)}`)} sx={{ border: 0, bgcolor: 'transparent', cursor: 'pointer', font: 'inherit', p: 0 }}>
          {detail.libraryName}
        </Link>
        <Typography color="text.primary" sx={{ fontWeight: 700 }}>{detail.folderName}</Typography>
      </Breadcrumbs>

      <Paper variant="outlined" sx={{ position: 'relative', overflow: 'hidden', p: { xs: 1.5, md: 2 }, borderRadius: 2.5 }}>
        {detail.coverUrl && (
          <Box aria-hidden="true" sx={{ position: 'absolute', inset: 0, pointerEvents: 'none', zIndex: 0, overflow: 'hidden' }}>
            <Box sx={{ position: 'absolute', inset: -24, filter: 'blur(40px) saturate(140%)', transform: 'scale(1.1)', opacity: (theme) => theme.palette.mode === 'dark' ? 0.22 : 0.1 }}>
              <SmartImage src={detail.coverUrl} alt="" eager fit="cover" bgcolor="transparent"/>
            </Box>
            <Box sx={(theme) => ({ position: 'absolute', inset: 0, background: theme.palette.mode === 'dark' ? 'linear-gradient(95deg, rgba(19,24,35,.82) 0%, rgba(19,24,35,.68) 100%)' : 'linear-gradient(95deg, rgba(255,255,255,.88) 0%, rgba(255,255,255,.76) 100%)' })}/>
          </Box>
        )}
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ position: 'relative', zIndex: 1, alignItems: { xs: 'stretch', sm: 'center' } }}>
          <Box sx={{ width: { xs: '100%', sm: 132 }, aspectRatio: '3 / 2', borderRadius: 2, overflow: 'hidden', bgcolor: 'action.hover', flexShrink: 0, display: 'grid', placeItems: 'center', boxShadow: '0 8px 22px rgba(0,0,0,.22)' }}>
            {detail.coverUrl ? (
              <SmartImage src={detail.coverUrl} alt={detail.folderName}/>
            ) : (
              <FolderRoundedIcon sx={{ fontSize: 44, opacity: 0.45 }} color="primary"/>
            )}
          </Box>
          <Stack spacing={1} sx={{ flex: 1, minWidth: 0 }}>
            <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
              <StatusBadge tone="info" label="文件夹合集"/>
              <Chip size="small" icon={<CollectionsBookmarkRoundedIcon/>} label={`${detail.totalItems} 集`}/>
              {detail.subfolders.length > 0 && <Chip size="small" variant="outlined" label={`${detail.subfolders.length} 个子目录`}/>}
              {detail.totalBytes > 0 && <Chip size="small" variant="outlined" label={formatBytes(detail.totalBytes)}/>}
              {detail.ratedCount > 0 && <Chip size="small" color="warning" variant="outlined" label={`已评分 ${detail.ratedCount}`}/>}
              {detail.customCoverMovieId && <Chip size="small" color="primary" variant="outlined" label="已自定义封面"/>}
            </Stack>
            <Typography variant={isMobile ? 'h6' : 'h5'} sx={{ fontWeight: 850, overflowWrap: 'anywhere' }}>{detail.folderName}</Typography>
            <Typography variant="caption" color="text.secondary" sx={{ overflowWrap: 'anywhere' }}>
              路径：{detail.folderPath} · 所属媒体库：{detail.libraryName}
            </Typography>
            <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', pt: .25 }}>
              <Button size="small" variant="outlined" startIcon={<PlayArrowRoundedIcon/>} disabled={items.length === 0} onClick={() => items[0] && playCollectionEpisode(items[0])}>
                播放首集
              </Button>
              <Button size="small" variant="outlined" startIcon={<DriveFileRenameOutlineRoundedIcon/>} disabled={total === 0} onClick={() => void openCollectionRename()}>
                整夹重命名
              </Button>
              <Button size="small" variant="outlined" startIcon={<PhotoCameraRoundedIcon/>} disabled={screenshotBusy || total === 0} onClick={() => void createCollectionScreenshots()}>
                {screenshotBusy ? '创建截图中…' : '整夹截图'}
              </Button>
              <Button size="small" variant="outlined" startIcon={<PhotoLibraryRoundedIcon/>} disabled={coverBusy || total === 0} onClick={() => setCoverPickerOpen(true)}>
                更换合集封面
              </Button>
              {detail.customCoverMovieId && (
                <Button size="small" variant="text" disabled={coverBusy} onClick={() => void clearCustomCollectionCover()}>
                  恢复自动封面
                </Button>
              )}
            </Stack>
          </Stack>
        </Stack>
      </Paper>

      {detail.subfolders.length > 0 && (() => {
        const subfolderCollapseLimit = isMobile ? 6 : 12
        const selectedIndex = activeSubfolder
          ? detail.subfolders.findIndex(sub => activeSubfolder === sub.relativePath || activeSubfolder === sub.name)
          : -1
        const forceExpanded = subfoldersExpanded || selectedIndex >= subfolderCollapseLimit
        const hasHiddenSubfolders = detail.subfolders.length > subfolderCollapseLimit
        const visibleSubfolders = forceExpanded || !hasHiddenSubfolders
          ? detail.subfolders
          : detail.subfolders.slice(0, subfolderCollapseLimit)
        const hiddenSubfolderCount = detail.subfolders.length - visibleSubfolders.length
        return (
          <Box sx={{ display: 'flex', gap: 0.75, flexWrap: 'wrap', alignItems: 'center' }}>
            <Chip
              clickable
              size="small"
              color={!activeSubfolder ? 'primary' : 'default'}
              variant={!activeSubfolder ? 'filled' : 'outlined'}
              label={`全部 (${detail.totalItems})`}
              onClick={() => selectSubfolder('')}
            />
            {detail.directItemCount > 0 && (
              <Chip
                clickable
                size="small"
                color={activeSubfolder === '__direct__' ? 'primary' : 'default'}
                variant={activeSubfolder === '__direct__' ? 'filled' : 'outlined'}
                label={`直接文件 (${detail.directItemCount})`}
                onClick={() => selectSubfolder('__direct__')}
              />
            )}
            {visibleSubfolders.map(sub => {
              const selectedSub = activeSubfolder === sub.relativePath || activeSubfolder === sub.name
              return (
                <Tooltip key={sub.relativePath} title={`${sub.name} (${sub.itemCount})`} enterDelay={300}>
                  <Chip
                    clickable
                    size="small"
                    icon={<FolderRoundedIcon fontSize="small"/>}
                    color={selectedSub ? 'primary' : 'default'}
                    variant={selectedSub ? 'filled' : 'outlined'}
                    label={`${sub.name} (${sub.itemCount})`}
                    onClick={() => selectSubfolder(selectedSub ? '' : sub.relativePath)}
                    sx={{
                      maxWidth: isMobile ? 180 : 240,
                      '& .MuiChip-label': {
                        overflow: 'hidden',
                        textOverflow: 'ellipsis',
                        whiteSpace: 'nowrap',
                      },
                    }}
                  />
                </Tooltip>
              )
            })}
            {hasHiddenSubfolders && (
              <Chip
                clickable
                size="small"
                color="primary"
                variant="outlined"
                label={forceExpanded ? '收起' : `+${hiddenSubfolderCount} 展开`}
                onClick={() => setSubfoldersExpanded(value => !value)}
                sx={{ fontWeight: 700 }}
              />
            )}
          </Box>
        )
      })()}
    </Stack>
  )

  const inlineBatchBar = !isMobile && controls.editMode
    ? controls.renderBatchBar(context, { inline: true })
    : undefined

  return <>
    <WorkspacePage
      listToolbar
      toolbarExtra={inlineBatchBar}
      toolbarHighlighted={Boolean(inlineBatchBar)}
      title={detail?.folderName || folderPath || '文件夹合集'}
      description={detail ? `共 ${detail.totalItems} 集，当前筛选 ${total} 集` : undefined}
      stats={stats}
      headerSearch={headerSearch}
      primaryActions={primaryActions}
      filters={filters}
      activeFilterCount={activeFilterCount}
      onClearFilters={clearFilters}
      loading={loading && !detail}
      error={error}
    >
      {isMobile && controls.renderBatchBar(context, { inline: false })}
      <Box sx={{ position: 'relative', pb: total > effectivePageSize ? { xs: 9, md: 10 } : 0 }}>
        <LinearProgress
          aria-label="加载合集分集中"
          sx={{
            position: 'sticky',
            top: 0,
            zIndex: 5,
            height: 3,
            mb: '-3px',
            borderRadius: 999,
            opacity: loading && items.length > 0 ? 1 : 0,
            pointerEvents: 'none',
            transition: 'opacity .12s ease',
          }}
        />
        <Box sx={{ opacity: loading && items.length > 0 ? 0.55 : 1, transition: 'opacity .12s ease' }}>
          <MovieResultContainer
            items={items}
            total={total}
            display={movieWallDisplay}
            view={view}
            selectable={controls.editMode}
            selectedIds={selected}
            onSelect={controls.handleSelectMovie}
            onRatingClick={saveRating}
            onContextMenu={controls.openContextMenu}
            onPageCapacityChange={setAdaptivePageSize}
            onPlay={playCollectionEpisode}
            onOpen={(item) => controls.handleOpenMovie(item, () => movieActions.openMovie(item, { source: 'folder-collection', libraryId: numericLibraryId, folderPath }))}
            coverCropScope={coverCropScope}
            emptyTitle="合集内暂无分集"
            emptyDescription="当前筛选或子目录下没有可播放的视频文件。"
          />
        </Box>
      </Box>
      {total > effectivePageSize && (
        <FloatingPagination
          page={page}
          totalPages={totalPages}
          onPageChange={(nextPage) => {
            setPage(Math.max(1, Math.min(totalPages, nextPage)))
            scrollMainTo(0, 'auto')
          }}
          loading={loading && items.length > 0}
        />
      )}
    </WorkspacePage>

    <MovieWallContextOverlay
      controls={controls}
      showSingleRename
      extraSingleMenu={(item) => detail?.customCoverMovieId === item.dataId
        ? [<MenuItem key="clear-collection-cover" disabled={coverBusy} onClick={() => { controls.closeContextMenu(); void clearCustomCollectionCover() }}>恢复自动合集封面</MenuItem>]
        : [<MenuItem key="set-collection-cover" disabled={coverBusy} onClick={() => { controls.closeContextMenu(); void setAsCollectionCover(item.dataId) }}>设为合集封面</MenuItem>]}
    />

    <RenamePreviewDialog
      open={collectionRenameState.open}
      mode="batch"
      movieIds={collectionRenameState.movieIds}
      preview={collectionRenameState.preview}
      renameSettings={collectionRenameState.renameSettings}
      loading={collectionRenameState.loading}
      error={collectionRenameState.error}
      skipUncodedOverride={false}
      onPreviewUpdate={(next) => setCollectionRenameState(current => ({ ...current, preview: next, error: '' }))}
      onExecuted={(result: OrganizerLaunchResult) => {
        setCollectionRenameState({ open: false, movieIds: [], loading: false, error: '' })
        setNotice(result.message.includes('任务') ? result.message : `${result.message} 可在任务中心查看进度。`)
        refresh()
      }}
      onClose={() => setCollectionRenameState({ open: false, movieIds: [], loading: false, error: '' })}
    />

    <Dialog open={Boolean(fileChoice)} onClose={() => setFileChoice(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>选择播放文件</DialogTitle>
      <DialogContent dividers><Stack spacing={1}>{fileChoice?.movie.mediaFiles.filter(file => file.existsState !== 'Missing').map(file => <Button key={file.id} variant="outlined" onClick={() => { void playMovieFile(fileChoice.movie.id, file.id).then(() => setNotice(`正在打开：${file.fileName}`)).catch((reason: Error) => setNotice(reason.message)); setFileChoice(undefined) }} sx={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: .25, textAlign: 'left' }}>
        <Typography component="span" noWrap sx={{ maxWidth: '100%', fontWeight: 700 }}>{file.partIndex ? `第 ${file.partIndex} 段：` : ''}{file.edition ? `${file.edition}：` : ''}{file.fileName}</Typography>
        <Typography component="span" variant="caption" color="text.secondary">分辨率：{file.resolutionWidth && file.resolutionHeight ? `${file.resolutionWidth} × ${file.resolutionHeight}` : '未知'}　文件大小：{formatBytes(file.fileSize)}</Typography>
      </Button>)}</Stack></DialogContent>
      <DialogActions><Button onClick={() => setFileChoice(undefined)}>取消</Button></DialogActions>
    </Dialog>

    <Dialog open={coverPickerOpen} onClose={() => !coverBusy && setCoverPickerOpen(false)} fullWidth maxWidth="sm">
      <DialogTitle>选择合集封面</DialogTitle>
      <DialogContent dividers>
        <Stack spacing={1}>
          <Typography variant="body2" color="text.secondary">
            点击当前列表中的任意分集，将其指定为该文件夹合集在影片墙显示的封面；也可以在分集卡片右键菜单中随时切换。
          </Typography>
          {items.map(item => {
            const isSelected = detail?.customCoverMovieId === item.dataId
            const displayLabel = item.code || item.title || `分集 ${item.dataId}`
            return (
              <ListItemButton
                key={item.dataId}
                selected={isSelected}
                disabled={coverBusy}
                onClick={() => void setAsCollectionCover(item.dataId)}
                sx={{ borderRadius: 1.5, border: 1, borderColor: isSelected ? 'primary.main' : 'divider', gap: 1.5 }}
              >
                <Box sx={{ width: 64, height: 42, borderRadius: 1, overflow: 'hidden', bgcolor: 'action.hover', flexShrink: 0, display: 'grid', placeItems: 'center' }}>
                  {item.coverUrl ? (
                    <SmartImage src={item.coverUrl} alt={displayLabel}/>
                  ) : (
                    <FolderRoundedIcon fontSize="small" color="disabled"/>
                  )}
                </Box>
                <ListItemText
                  primary={displayLabel}
                  secondary={isSelected ? '当前合集封面' : item.title && item.title !== displayLabel ? item.title : undefined}
                  slotProps={{ primary: { noWrap: true, sx: { fontWeight: isSelected ? 800 : 600 } }, secondary: { noWrap: true } }}
                />
              </ListItemButton>
            )
          })}
        </Stack>
      </DialogContent>
      <DialogActions>
        {detail?.customCoverMovieId && (
          <Button color="warning" disabled={coverBusy} onClick={() => void clearCustomCollectionCover()}>恢复自动封面</Button>
        )}
        <Button disabled={coverBusy} onClick={() => setCoverPickerOpen(false)}>关闭</Button>
      </DialogActions>
    </Dialog>
  </>
}
