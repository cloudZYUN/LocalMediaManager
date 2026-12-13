import AutoAwesomeRoundedIcon from '@mui/icons-material/AutoAwesomeRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import DeleteSweepRoundedIcon from '@mui/icons-material/DeleteSweepRounded'
import FilterListRoundedIcon from '@mui/icons-material/FilterListRounded'
import KeyboardArrowDownRoundedIcon from '@mui/icons-material/KeyboardArrowDownRounded'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import SearchRoundedIcon from '@mui/icons-material/SearchRounded'
import ShuffleRoundedIcon from '@mui/icons-material/ShuffleRounded'
import TuneRoundedIcon from '@mui/icons-material/TuneRounded'
import KeyboardArrowUpRoundedIcon from '@mui/icons-material/KeyboardArrowUpRounded'
import { Alert, Box, Button, Chip, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, Divider, Drawer, IconButton, InputAdornment, LinearProgress, List, ListItemButton, ListItemIcon, ListItemText, ListSubheader, Menu, MenuItem, Paper, Popover, Snackbar, Stack, Tab, Tabs, TextField, Tooltip, Typography } from '@mui/material'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import { useNavigate } from 'react-router'
import { MissingMoviesCleanupDialog } from '@/components/MissingMoviesCleanupDialog'
import { UnifiedSearchField } from '@/components/UnifiedSearchField'
import { FloatingPagination } from '@/components/workspace/FloatingPagination'
import { MovieResultContainer, useMovieActions } from '@/components/workspace/MovieResults'
import { WorkspacePage, refreshAction, type WorkspaceAction, type WorkspaceViewMode } from '@/components/workspace/Workspace'
import { defaultMovieWallDisplay, normalizeMovieWallDisplay, readCachedMovieWallDisplay, writeCachedMovieWallDisplay, type MovieWallDisplaySettings } from '@/components/workspace/movieWallDisplay'
import { MovieWallDisplayPopover } from '@/components/workspace/MovieWallDisplayPopover'
import { mergeWaterfallMovies } from '@/components/workspace/movieWallWaterfall'
import { updateMovieWallDisplay } from '@/services/movieWallDisplaySync'
import { bridge, LMM_DELETION_CHANGED_EVENT } from '@/services/bridge'
import { serialPoll } from '@/services/serialPoll'
import { cancelPendingCoverCrops, createCoverCropScope } from '@/services/coverCropBatch'
import { prefetchMovieImageTickets } from '@/services/imageResources'
import type { CoverCropBatchScope } from '@/services/coverCropBatch'
import { beginPerformanceOperation, performanceDiagnosticsEnabled, recordPerformanceEvent } from '@/services/performanceDiagnostics'
import { movieWallDiagnostic, movieWallDiagnosticError } from '@/components/workspace/movieWallDiagnostics'
import type { AdvancedSearchFilters, EntityCard, MediaItem, MediaLibrary, MovieDetail, TagCategory } from '@/types/media'
import type { AiNaturalSearchParseResult, AiProviderSettings } from '@/types/settings'
import { playMovieFile } from '@/services/desktopPlayback'
import { isMetadataHealthFilter, metadataHealthFilters } from '@/features/metadataHealth'
import { formatBytes } from '@/utils/format'
import { getMainScrollContainer, getMainScrollTop, scrollMainTo } from '@/utils/mainScroll'
import { localizeMetadataText } from '@/utils/metadataTermLabels'

const controlSx = {
  height: 36,
  borderRadius: 1.25,
  borderColor: 'divider',
  bgcolor: 'background.paper',
  color: 'text.primary',
  boxShadow: 'inset 0 1px 0 rgba(255,255,255,.04)',
  whiteSpace: 'nowrap',
  '&:hover': {
    borderColor: 'primary.main',
    bgcolor: 'action.hover',
  },
}

function FloatingFilterButton({ label, value, onClick, minWidth = 104 }: { label: string; value: string; onClick: (event: MouseEvent<HTMLButtonElement>) => void; minWidth?: number }) {
  return <Box sx={{ position: 'relative', flex: '0 0 auto', pt: 0.75 }}>
    <Typography component="span" variant="caption" sx={{ position: 'absolute', top: 0, left: 10, zIndex: 1, px: .45, bgcolor: 'background.paper', color: 'text.secondary', lineHeight: 1, fontSize: '.72rem' }}>
      {label}
    </Typography>
    <Button size="small" variant="outlined" color="inherit" aria-label={`${label}：${value}`} endIcon={<KeyboardArrowDownRoundedIcon fontSize="small"/>} onClick={onClick} sx={{ ...controlSx, height: 40, minWidth: { xs: 'auto', md: minWidth }, px: { xs: 1, md: .9 }, fontWeight: 750, '& .MuiButton-endIcon': { ml: .25, mr: 0 } }}>
      {value}
    </Button>
  </Box>
}

export interface MovieWallDefaults {
  actorId?: number
  directorId?: number
  movieTagId?: number
  customTagId?: number
  genreId?: number
  seriesId?: number
  studioId?: number
  libraryId?: number
  favorite?: boolean
  watched?: boolean
  metadataStatus?: string
  fileStatus?: string
  recentDays?: number
  playedWithinDays?: number
}

interface SelectedWallTag {
  kind: 'custom' | 'genre'
  id: number
  name: string
}

interface SavedMovieWallState {
  page?: number
  adaptivePageSize?: number
  search?: string
  query?: string
  sort?: string
  rating?: string
  metadataStatus?: string
  imageStatus?: string
  recentDays?: number
  libraryId?: number
  selectedTag?: SelectedWallTag
  view?: WorkspaceViewMode
  folderPath?: string
  defaultsSignature?: string
  scrollY?: number
  restoreScroll?: boolean
  restoreSignature?: string
  waterfallCount?: number
  waterfallPage?: number
}

export interface MovieWallRenderContext {
  total: number
  items: MediaItem[]
  loading: boolean
  query: string
  filters: AdvancedSearchFilters
  reload: () => void
  folderMode?: boolean
  libraryId?: number
  libraryType?: string
  folderPath?: string
  browseMode?: 'pagination' | 'waterfall'
}

type MenuKind = 'sort' | 'rating' | 'metadata' | 'image' | 'library'

const sortLabelMap: Record<string, string> = {
  newest: '导入时间',
  played: '最近播放',
  recent7: '最近 7 天新增',
  code: '番号',
  title: '标题',
  release: '发行日期',
  rating: '收藏评分',
  size: '文件大小',
  files: '文件数量',
}

function buildVisibleSortOptions(libraryType?: string) {
  return [
    { value: 'newest', label: '导入时间' },
    libraryType === 'Standard' ? { value: 'code', label: '番号' } : { value: 'title', label: '标题' },
    { value: 'release', label: '发行日期' },
    { value: 'rating', label: '收藏评分' },
    { value: 'size', label: '文件大小' },
    { value: 'files', label: '文件数量' },
  ]
}

const ratingOptions = [
  { value: 'all', label: '全部评分' },
  { value: 'unrated', label: '未评分' },
  { value: '5', label: '★★★★★' },
  { value: '4', label: '★★★★' },
  { value: '3', label: '★★★' },
  { value: '2', label: '★★' },
  { value: '1', label: '★' },
]

const metadataOptions = [
  { value: 'all', label: '全部状态' },
  { value: 'complete', label: '已同步' },
  { value: 'incomplete', label: '缺少信息' },
  { value: 'unscraped', label: '未同步' },
  { value: 'missing-media', label: '仅看缺失文件' },
  { value: 'missing-nfo', label: '缺 NFO' },
  { value: 'missing-actors', label: '缺演员' },
  { value: 'missing-tags', label: '缺同步标签' },
  { value: 'missing-description', label: '缺简介' },
]

const imageOptions = [
  { value: 'all', label: '全部图片' },
  { value: 'missing', label: '缺少图片' },
  { value: 'missing-screenshot', label: '缺少截图' },
  { value: 'normal', label: '图片正常' },
]

const EMPTY_MOVIE_WALL_DEFAULTS: MovieWallDefaults = {}

function libraryOptions(libraries: MediaLibrary[]) {
  return [
    { value: '0', label: '全部媒体库' },
    ...libraries.map((library) => ({ value: String(library.id), label: library.name })),
  ]
}

function labelForSort(value: string) {
  const base = sortBase(value)
  const label = sortLabelMap[base] ?? '导入时间'
  if (base === 'recent7') return label
  const direction = value.startsWith('oldest')
    ? (value.endsWith(':desc') ? '倒序' : '正序')
    : value.endsWith(':asc')
      ? '正序'
      : value.endsWith(':desc')
        ? '倒序'
        : ''
  return `${label}${direction ? ` ${direction}` : ''}`
}

function sortBase(value: string) {
  const raw = value.split(':', 1)[0]
  return raw === 'oldest' ? 'newest' : raw
}
function sortDirection(value: string) {
  if (value.startsWith('oldest')) return value.endsWith(':desc') ? 'desc' : 'asc'
  return value.endsWith(':asc') ? 'asc' : value.endsWith(':desc') ? 'desc' : defaultSortDirection(sortBase(value))
}
function defaultSortDirection(value: string) { return value === 'code' || value === 'title' ? 'asc' : 'desc' }

function labelForRating(value: string) {
  return ratingOptions.find((item) => item.value === value)?.label ?? '全部评分'
}

function labelForMetadata(value: string) {
  return metadataOptions.find((item) => item.value === value)?.label
    ?? (isMetadataHealthFilter(value) ? metadataHealthFilters[value] : '全部状态')
}

function labelForImage(value: string) {
  return imageOptions.find((item) => item.value === value)?.label ?? '全部图片'
}

function labelForLibrary(value: number, libraries: MediaLibrary[]) {
  if (!value) return '全部媒体库'
  return libraries.find((item) => item.id === value)?.name ?? '全部媒体库'
}

export function MovieWall({
  title,
  description,
  stateKey,
  defaults = EMPTY_MOVIE_WALL_DEFAULTS,
  defaultLabel,
  initialSearch = '',
  emptyTitle = '暂无影片',
  emptyDescription = '当前条件下没有可展示的影片。',
  pageSize = 48,
  selectable,
  selectedIds = [],
  onSelect,
  onRatingClick,
  onContextMenu,
  onOpenItem,
  renderStats,
  primaryActions,
  batchBar,
  childrenAfterResults,
  reloadSignal = 0,
  showRandom = true,
  collapsibleToolbar = false,
}: {
  title: string
  description?: (total: number) => string
  stateKey: string
  defaults?: MovieWallDefaults
  defaultLabel?: ReactNode
  initialSearch?: string
  emptyTitle?: string
  emptyDescription?: string
  pageSize?: number
  selectable?: boolean
  selectedIds?: number[]
  onSelect?: (item: MediaItem, selected: boolean) => void
  onRatingClick?: (item: MediaItem, value: number | null) => void
  onContextMenu?: (event: MouseEvent, item: MediaItem) => void
  onOpenItem?: (item: MediaItem, openDefault: () => void) => void
  renderStats?: (context: MovieWallRenderContext) => ReactNode
  primaryActions?: (context: MovieWallRenderContext) => WorkspaceAction[]
  batchBar?: (context: MovieWallRenderContext, options?: { inline?: boolean }) => ReactNode
  childrenAfterResults?: (context: MovieWallRenderContext) => ReactNode
  reloadSignal?: number
  showRandom?: boolean
  collapsibleToolbar?: boolean
}) {
  movieWallDiagnostic('MOVIEWALL_RENDER', { view: 'pending', itemsLength: 0 })
  const navigate = useNavigate()
  const saved = useMemo(() => readSavedState(stateKey), [stateKey])
  const defaultsSignature = useMemo(() => JSON.stringify(defaults), [defaults])
  const canReuseSavedState = saved.defaultsSignature === defaultsSignature

  const [items, setItems] = useState<MediaItem[]>([])
  const [total, setTotal] = useState(0)
  useEffect(() => {
    if (items.length === 0) return
    // One batch ticket request covers the whole page instead of one request per
    // card; individual resolution still falls back if the batch fails.
    void prefetchMovieImageTickets(items.map(item => item.dataId))
  }, [items])
  const successfulDeleteIds = useRef(new Set<number>())
  const deleteAdjustedPage = useRef(false)
  const deleteOverlays = useRef(new Map<number, { ids: Set<number>; resolved: Set<number>; lastState?: string; snapshots: Map<number, { item: MediaItem; index: number; signature: string; following: number[]; preceding: number[] }> }>())
  const deleteView = useRef<{ items: MediaItem[]; signature: string }>({ items: [], signature: '' })
  const normalizedInitialSearch = normalizeSearch(initialSearch)
  const hasExplicitInitialSearch = normalizedInitialSearch.length > 0 && normalizedInitialSearch !== (saved.query ?? '')
  const [page, setPage] = useState(canReuseSavedState && !hasExplicitInitialSearch ? saved.page ?? 1 : 1)
  const [displayPopoverAnchor, setDisplayPopoverAnchor] = useState<HTMLElement | null>(null)
  const [waterfallLoading, setWaterfallLoading] = useState(false)
  const [waterfallError, setWaterfallError] = useState('')
  const [showBackToTop, setShowBackToTop] = useState(false)
  const waterfallCursor = useRef(canReuseSavedState && !hasExplicitInitialSearch ? Math.max(1, saved.waterfallPage ?? 1) : 1)
  const waterfallLoadingRef = useRef(false)
  const waterfallAbort = useRef<AbortController | undefined>(undefined)
  const waterfallSentinel = useRef<HTMLDivElement>(null)
  const waterfallRestoreTarget = useRef(canReuseSavedState && !hasExplicitInitialSearch ? Math.max(0, saved.waterfallCount ?? 0) : 0)
  const [search, setSearch] = useState(hasExplicitInitialSearch ? initialSearch : (canReuseSavedState ? saved.search ?? initialSearch : initialSearch))
  const [query, setQuery] = useState(hasExplicitInitialSearch ? normalizedInitialSearch : (canReuseSavedState ? saved.query ?? normalizedInitialSearch : normalizedInitialSearch))
  const lastAppliedInitialSearch = useRef(normalizedInitialSearch)
  useEffect(() => {
    if (normalizedInitialSearch === lastAppliedInitialSearch.current) return
    lastAppliedInitialSearch.current = normalizedInitialSearch
    setSearch(initialSearch)
    setQuery(normalizedInitialSearch)
    setPage(1)
  }, [initialSearch, normalizedInitialSearch])
  const defaultSort = defaults.playedWithinDays ? 'played' : defaults.recentDays === 7 ? 'recent7' : 'newest'
  const [configuredDefaultSort, setConfiguredDefaultSort] = useState(defaultSort)
  const [sort, setSort] = useState(defaults.playedWithinDays ? 'played' : defaults.recentDays === 7 ? 'recent7' : (canReuseSavedState ? saved.sort ?? 'newest' : 'newest'))
  const [rating, setRating] = useState(canReuseSavedState ? saved.rating ?? 'all' : 'all')
  const [metadataStatus, setMetadataStatus] = useState(defaults.metadataStatus
    ?? (canReuseSavedState ? saved.metadataStatus ?? 'all' : 'all'))
  const [imageStatus, setImageStatus] = useState(canReuseSavedState ? saved.imageStatus ?? 'all' : 'all')
  const [libraryId, setLibraryId] = useState(canReuseSavedState ? saved.libraryId ?? 0 : defaults.libraryId ?? 0)
  const showTagFilter = !defaults.customTagId && !defaults.movieTagId && !defaults.genreId
  const [selectedTag, setSelectedTag] = useState<SelectedWallTag | undefined>(
    showTagFilter && canReuseSavedState ? saved.selectedTag : undefined,
  )
  const [tagPopoverAnchor, setTagPopoverAnchor] = useState<HTMLElement | null>(null)
  const [tagTab, setTagTab] = useState<'custom' | 'genre'>(() => (saved.selectedTag?.kind === 'genre' ? 'genre' : 'custom'))
  const [tagSearch, setTagSearch] = useState('')
  const [tagOptionsLoaded, setTagOptionsLoaded] = useState(false)
  const [tagOptionsLoading, setTagOptionsLoading] = useState(false)
  const [customTagGroups, setCustomTagGroups] = useState<TagCategory[]>([])
  const [sourceGenres, setSourceGenres] = useState<EntityCard[]>([])
  const [view, setView] = useState<WorkspaceViewMode>(canReuseSavedState ? saved.view ?? 'grid' : 'grid')
  const cachedDisplay = useMemo(() => readCachedMovieWallDisplay(), [])
  const [movieWallDisplay, setMovieWallDisplay] = useState<MovieWallDisplaySettings>(() => cachedDisplay ?? defaultMovieWallDisplay)
  const [displaySettingsReady, setDisplaySettingsReady] = useState(() => Boolean(cachedDisplay))
  const [adaptivePageSize, setAdaptivePageSize] = useState(
    canReuseSavedState && typeof saved.adaptivePageSize === 'number' && saved.adaptivePageSize > 0
      ? saved.adaptivePageSize
      : pageSize,
  )
  const prevPageSizeRef = useRef(pageSize)
  const [initialLayoutReady, setInitialLayoutReady] = useState(false)
  const skipNextLoadRef = useRef(false)
  const capacityTimer = useRef<number>(0)
  const capacityUpdateSuppressedUntil = useRef(0)
  const pendingDeleteScrollY = useRef<number | undefined>(undefined)
  const initialLayoutStartedAt = useRef(performance.now())
  const previousLayoutReady = useRef(initialLayoutReady)
  const [shortcutsEnabled, setShortcutsEnabled] = useState(true)
  const [libraries, setLibraries] = useState<MediaLibrary[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const [aiConfigured, setAiConfigured] = useState(false)
  const [aiSearchBusy, setAiSearchBusy] = useState(false)
  const [aiSearchResult, setAiSearchResult] = useState<AiNaturalSearchParseResult>()
  const [randomLoading, setRandomLoading] = useState(false)
  const [missingCleanupOpen, setMissingCleanupOpen] = useState(false)
  const ratingSaveChains = useRef(new Map<number, Promise<unknown>>())
  const ratingSaveSequence = useRef(new Map<number, number>())
  const [pageInputFocusSignal, setPageInputFocusSignal] = useState(0)
  const [menuAnchor, setMenuAnchor] = useState<HTMLElement | null>(null)
  const [menuKind, setMenuKind] = useState<MenuKind>()
  const { isMobile } = useMobileLayout()
  const [mobileSearchOpen, setMobileSearchOpen] = useState(() => Boolean(initialSearch))
  const [mobileFilterOpen, setMobileFilterOpen] = useState(false)
  const [mobileMoreAnchor, setMobileMoreAnchor] = useState<HTMLElement | null>(null)
  const loadSeq = useRef(0)
  const loadAbortController = useRef<AbortController | undefined>(undefined)
  const randomAbortController = useRef<AbortController | undefined>(undefined)
  const pendingPerformanceAction = useRef('Open')
  const [fileChoice, setFileChoice] = useState<{ item: MediaItem; movie: MovieDetail }>()
  const movieActions = useMovieActions({ onNotice: setNotice, onChooseFile: (item, movie) => setFileChoice({ item, movie }) })

  const hasEntityScope = Boolean(defaults.actorId || defaults.directorId || defaults.seriesId || defaults.studioId || defaults.genreId || defaults.customTagId || defaults.movieTagId || selectedTag)
  const collapseFolders = !hasEntityScope && !defaults.favorite && !defaults.watched && metadataStatus !== 'missing-media' && defaults.fileStatus !== 'missing'
  const effectiveRecentDays = sortBase(sort) === 'recent7' ? 7 : (defaults.recentDays && defaults.recentDays !== 7 ? defaults.recentDays : undefined)
  const stateSignature = useMemo(() => JSON.stringify({ defaultsSignature, page, query, sort, rating, metadataStatus, imageStatus, libraryId, selectedTag, view }), [defaultsSignature, imageStatus, libraryId, metadataStatus, page, query, rating, selectedTag, sort, view])
  deleteView.current = { items, signature: stateSignature }
  const [visibleCoverCropScope, setVisibleCoverCropScope] = useState<CoverCropBatchScope>(() => createCoverCropScope())
  const coverCropScopeRef = useRef(visibleCoverCropScope)
  const imageProgressTimerRef = useRef<number | undefined>(undefined)
  const shouldRestoreScroll = useRef(saved.restoreScroll === true && saved.restoreSignature === stateSignature)
  const pendingScrollY = useRef(typeof saved.scrollY === 'number' ? saved.scrollY : 0)
  const savedStateSnapshotRef = useRef<SavedMovieWallState>({ page, adaptivePageSize, search, query, sort, rating, metadataStatus, imageStatus, libraryId, selectedTag, view, defaultsSignature })
  savedStateSnapshotRef.current = { page, adaptivePageSize, search, query, sort, rating, metadataStatus, imageStatus, libraryId, selectedTag, view, defaultsSignature,
    waterfallCount: (movieWallDisplay.browseMode ?? 'pagination') === 'waterfall' ? items.length : undefined,
    waterfallPage: (movieWallDisplay.browseMode ?? 'pagination') === 'waterfall' ? waterfallCursor.current : undefined }
  const buildSavedState = useCallback((): SavedMovieWallState => savedStateSnapshotRef.current, [])
  const activeLibrary = useMemo(() => libraries.find((item) => item.id === libraryId), [libraries, libraryId])
  const visibleSortOptions = useMemo(() => buildVisibleSortOptions(activeLibrary?.libraryType), [activeLibrary?.libraryType])
  const effectiveDefaultSort = defaults.playedWithinDays ? 'played' : defaults.recentDays === 7 ? 'recent7' : configuredDefaultSort
  const filterDirty = rating !== 'all' || metadataStatus !== (defaults.metadataStatus ?? 'all') || imageStatus !== 'all' || libraryId !== (defaults.libraryId ?? 0) || Boolean(selectedTag)
  const activeFilterCount = (query ? 1 : 0) + (sort !== effectiveDefaultSort ? 1 : 0) + (filterDirty ? 1 : 0)
  const effectivePageSize = adaptivePageSize
  const waterfall = (movieWallDisplay.browseMode ?? 'pagination') === 'waterfall'
  const effectiveDisplay = useMemo<MovieWallDisplaySettings>(() => (
    view === 'list' && (movieWallDisplay.browseMode ?? 'pagination') !== 'waterfall'
      ? (movieWallDisplay.posterOrientation === 'landscape'
          ? {
              ...movieWallDisplay,
              posterOrientation: 'portrait',
              posterSize: 'medium',
              wallImageSource: 'poster',
              detailImageSource: 'fanart',
            }
          : {
              ...movieWallDisplay,
              posterOrientation: 'landscape',
              posterSize: 'large',
              wallImageSource: 'fanart',
              detailImageSource: 'fanart',
            })
      : movieWallDisplay
  ), [movieWallDisplay, view, waterfall])
  const totalPages = Math.max(1, Math.ceil(total / effectivePageSize))

  useEffect(() => {
    if (libraries.length === 0) return
    const base = sortBase(sort)
    if (!(base in sortLabelMap)) {
      setSort(defaults.playedWithinDays ? 'played' : defaults.recentDays === 7 ? 'recent7' : configuredDefaultSort)
      return
    }
    const isStandardLibrary = activeLibrary?.libraryType === 'Standard'
    if (isStandardLibrary && base === 'title') {
      setSort(`code:${sortDirection(sort)}`)
    } else if (!isStandardLibrary && base === 'code') {
      setSort(`title:${sortDirection(sort)}`)
    }
  }, [libraries.length, activeLibrary?.libraryType, sort, defaults.playedWithinDays, defaults.recentDays, configuredDefaultSort])

  const buildSearchFilters = useCallback((nextLimit = effectivePageSize, nextOffset = (page - 1) * effectivePageSize): AdvancedSearchFilters => {
    const querySort = sortBase(sort) === 'recent7' ? (sort.includes(':') ? `newest:${sortDirection(sort)}` : 'newest') : sort
    return {
      query,
      ...defaults,
      ratingFilter: rating,
      metadataStatus,
      fileStatus: metadataStatus === 'missing-media' ? 'missing' : defaults.fileStatus,
      imageStatus: imageStatus !== 'all' ? imageStatus : undefined,
      recentDays: effectiveRecentDays,
      libraryId: libraryId || undefined,
      customTagId: defaults.customTagId ?? (selectedTag?.kind === 'custom' ? selectedTag.id : undefined),
      genreId: defaults.genreId ?? (selectedTag?.kind === 'genre' ? selectedTag.id : undefined),
      collapseFolders: collapseFolders || undefined,
      sort: querySort,
      limit: nextLimit,
      offset: nextOffset,
    }
  }, [collapseFolders, defaults, effectivePageSize, effectiveRecentDays, imageStatus, libraryId, metadataStatus, page, query, rating, selectedTag, sort])

  const deletionFilters = useRef<AdvancedSearchFilters>(buildSearchFilters())
  deletionFilters.current = buildSearchFilters()

  const load = useCallback(() => {
    movieWallDiagnostic('MOVIEWALL_LOAD_ENTER', { view, initialLayoutReady, displaySettingsReady, pageCapacity: adaptivePageSize, itemsLength: items.length })
    if (!initialLayoutReady) {
      movieWallDiagnostic('MOVIEWALL_LOAD_BLOCKED_LAYOUT', { view, initialLayoutReady, displaySettingsReady, pageCapacity: adaptivePageSize, itemsLength: items.length })
      return
    }
    deleteAdjustedPage.current = false
    waterfallAbort.current?.abort()
    waterfallLoadingRef.current = false
    setWaterfallLoading(false)
    setWaterfallError('')
    waterfallCursor.current = 1
    cancelPendingCoverCrops(coverCropScopeRef.current)
    const requestCoverCropScope = createCoverCropScope()
    coverCropScopeRef.current = requestCoverCropScope
    loadAbortController.current?.abort()
    const abortController = new AbortController()
    loadAbortController.current = abortController
    const seq = ++loadSeq.current
    const isInitialQuery = pendingPerformanceAction.current === 'Open'
    const diagnostics = beginPerformanceOperation('MovieWall', pendingPerformanceAction.current, {
      page, pageSize: effectivePageSize, offset: (page - 1) * effectivePageSize,
      pagination: 'offset', virtualization: false, lazyImages: true, prefetchPages: 0,
    })
    pendingPerformanceAction.current = 'Reload'
    if (import.meta.env.DEV) console.debug('[MovieWall] Loading Start', { query, page, seq })
    setLoading(true)
    setError('')
    const advancedSearchStartedAt = performance.now()
    movieWallDiagnostic('MOVIEWALL_ADVANCED_SEARCH_START', { page, pageSize: effectivePageSize, offset: (page - 1) * effectivePageSize })
    bridge.advancedSearch(buildSearchFilters(), abortController.signal)
      .then((result) => {
        if (isInitialQuery) recordPerformanceEvent({ category: 'MovieWall', action: 'Open', stage: 'MOVIEWALL_INITIAL_QUERY',
          durationMs: performance.now() - advancedSearchStartedAt, result: 'Success', itemCount: result.items.length,
          extra: { totalMovies: result.total, pageSize: effectivePageSize } })
        movieWallDiagnostic('MOVIEWALL_ADVANCED_SEARCH_SUCCESS', { itemCount: result.items.length, total: result.total })
        diagnostics.event('API_RETURN', undefined, 'Success', result.items.length, {
          totalMovies: result.total, returnedMovies: result.items.length, page, pageSize: effectivePageSize,
        })
        if (seq === loadSeq.current) {
          if (import.meta.env.DEV) console.debug('[MovieWall] Search Response Count', { count: result.items.length, total: result.total, seq })
          // Kick off batch ticket prefetch before React renders child SmartImages so
          // all cards await the single shared batch request instead of firing N+1 calls.
          if (result.items.length > 0) void prefetchMovieImageTickets(result.items.map(item => item.dataId))
          setVisibleCoverCropScope(requestCoverCropScope)
          setItems(result.items); setTotal(result.total)
          if (diagnostics.operationId) {
            window.requestAnimationFrame(() => {
              if (seq !== loadSeq.current) { diagnostics.complete('Superseded', result.items.length, { supersededBySequence: loadSeq.current }); return }
              const cards = Array.from(document.querySelectorAll<HTMLElement>('[data-lmm-movie-card]'))
              const visibleCards = cards.filter(card => { const rect = card.getBoundingClientRect(); return rect.bottom > 0 && rect.top < window.innerHeight })
              const firstCardMs = performance.now() - advancedSearchStartedAt
              diagnostics.event('FIRST_MOVIE_CARD', firstCardMs, 'Success', visibleCards.length)
              diagnostics.complete('Success', result.items.length, {
                totalMovies: result.total, domCards: cards.length, visibleCards: visibleCards.length,
                offscreenCards: Math.max(0, cards.length - visibleCards.length), firstContentTimeMs: firstCardMs,
                pageSize: effectivePageSize, pagination: 'offset', virtualization: false, lazyImages: true, prefetchPages: 0,
              })
              if (visibleCards.length > 0) {
                const imageStartedAt = performance.now()
                let reportedHalf = false
                imageProgressTimerRef.current = window.setInterval(() => {
                  const loadedImages = visibleCards.filter(card => card.querySelector('[data-lmm-loaded-image]')).length
                  const ratio = loadedImages / visibleCards.length
                  if (!reportedHalf && ratio >= .5) {
                    reportedHalf = true
                    diagnostics.event('VISIBLE_IMAGES_50_PERCENT', performance.now() - imageStartedAt, 'Success', loadedImages, { visibleImages: visibleCards.length })
                  }
                  if (ratio >= 1 || performance.now() - imageStartedAt >= 15_000) {
                    diagnostics.event('VISIBLE_IMAGES_100_PERCENT', performance.now() - imageStartedAt, ratio >= 1 ? 'Success' : 'Timeout', loadedImages, { visibleImages: visibleCards.length })
                    window.clearInterval(imageProgressTimerRef.current)
                    imageProgressTimerRef.current = undefined
                  }
                }, 100)
              }
            })
          }
        } else diagnostics.complete('Superseded', result.items.length, { supersededBySequence: loadSeq.current })
      })
      .catch((reason: Error) => { movieWallDiagnostic('MOVIEWALL_ADVANCED_SEARCH_FAIL', movieWallDiagnosticError(reason)); if (isInitialQuery) recordPerformanceEvent({ category: 'MovieWall', action: 'Open', stage: 'MOVIEWALL_INITIAL_QUERY',
        durationMs: performance.now() - advancedSearchStartedAt, result: abortController.signal.aborted ? 'Superseded' : 'Error', extra: { pageSize: effectivePageSize } }); diagnostics.complete(abortController.signal.aborted ? 'Superseded' : 'Error'); if (seq === loadSeq.current && !abortController.signal.aborted) { if (import.meta.env.DEV) console.debug('[MovieWall] Search Error', reason); setError(reason.message) } })
      .finally(() => { if (seq === loadSeq.current) { if (import.meta.env.DEV) console.debug('[MovieWall] Loading End', { seq }); setLoading(false) } })
  }, [buildSearchFilters, effectivePageSize, initialLayoutReady, page, view])

  const loadMoreWaterfall = useCallback(() => {
    if (!waterfall || loading || waterfallLoadingRef.current || waterfallCursor.current * effectivePageSize >= total) return
    const controller = new AbortController()
    waterfallAbort.current?.abort()
    waterfallAbort.current = controller
    waterfallLoadingRef.current = true
    setWaterfallLoading(true)
    setWaterfallError('')
    const nextPage = waterfallCursor.current + 1
    const offset = (nextPage - 1) * effectivePageSize
    bridge.advancedSearch(buildSearchFilters(effectivePageSize, offset), controller.signal)
      .then(result => {
        if (controller.signal.aborted) return
        if (result.items.length > 0) void prefetchMovieImageTickets(result.items.map(item => item.dataId))
        setItems(current => mergeWaterfallMovies(current, result.items))
        setTotal(result.total)
        waterfallCursor.current = nextPage
      })
      .catch((reason: Error) => {
        if (!controller.signal.aborted) setWaterfallError(reason.message || '加载下一批影片失败。')
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          waterfallLoadingRef.current = false
          setWaterfallLoading(false)
        }
      })
  }, [buildSearchFilters, effectivePageSize, loading, total, waterfall])

  useEffect(() => {
    if (!waterfall) return
    const target: EventTarget = getMainScrollContainer() ?? window
    const update = () => setShowBackToTop(getMainScrollTop() > window.innerHeight)
    update()
    target.addEventListener('scroll', update, { passive: true })
    return () => target.removeEventListener('scroll', update)
  }, [waterfall])

  useEffect(() => {
    if (!waterfall || waterfallError || !initialLayoutReady || loading || items.length === 0 || items.length >= total) return
    const sentinel = waterfallSentinel.current
    if (!sentinel || typeof IntersectionObserver === 'undefined') return
    const root = getMainScrollContainer()
    const observer = new IntersectionObserver((entries) => {
      if (entries.some(entry => entry.isIntersecting)) loadMoreWaterfall()
    }, { root: root instanceof HTMLElement ? root : null, rootMargin: '600px 0px' })
    observer.observe(sentinel)
    return () => observer.disconnect()
  }, [initialLayoutReady, items.length, loadMoreWaterfall, loading, total, waterfall, waterfallError])

  useEffect(() => {
    if (!waterfall || waterfallError || items.length === 0) return
    const target = waterfallRestoreTarget.current
    if (target > items.length && items.length < total) {
      loadMoreWaterfall()
      return
    }
    if (target > 0) waterfallRestoreTarget.current = 0
  }, [items.length, loadMoreWaterfall, total, waterfall, waterfallError])

  useEffect(() => {
    movieWallDiagnostic('MOVIEWALL_MOUNT', { view, itemsLength: items.length })
    return () => { cancelPendingCoverCrops(coverCropScopeRef.current); if (imageProgressTimerRef.current !== undefined) window.clearInterval(imageProgressTimerRef.current); imageProgressTimerRef.current = undefined; movieWallDiagnostic('MOVIEWALL_UNMOUNT') }
  }, [])
  const readScrollTop = getMainScrollTop
  const writeScrollTop = (top: number) => scrollMainTo(top, 'auto')

  useEffect(() => {
    if (!performanceDiagnosticsEnabled()) return
    const target: EventTarget = getMainScrollContainer() ?? window
    let lastY = readScrollTop()
    let timer: number | undefined
    const report = () => {
      timer = undefined
      const y = readScrollTop()
      recordPerformanceEvent({ category: 'MovieWall', action: 'Scroll', stage: 'SCROLL_EVENT', durationMs: 0, result: 'Success', extra: { scrollY: y, deltaY: y - lastY, viewportHeight: window.innerHeight, route: window.location.hash } })
      lastY = y
    }
    const onScroll = () => { if (timer === undefined) timer = window.setTimeout(report, 100) }
    target.addEventListener('scroll', onScroll, { passive: true })
    return () => { target.removeEventListener('scroll', onScroll); if (timer !== undefined) window.clearTimeout(timer) }
  }, [view])
  useLayoutEffect(() => {
    cancelPendingCoverCrops(coverCropScopeRef.current)
    if (imageProgressTimerRef.current !== undefined) window.clearInterval(imageProgressTimerRef.current)
    imageProgressTimerRef.current = undefined
  }, [stateSignature])
  useEffect(() => {
    const previous = previousLayoutReady.current
    movieWallDiagnostic('MOVIEWALL_LAYOUT_READY_STATE', { previous, current: initialLayoutReady, reason: previous === initialLayoutReady ? 'state-observed' : 'state-changed', pageCapacity: adaptivePageSize, view })
    previousLayoutReady.current = initialLayoutReady
  }, [initialLayoutReady])
  useEffect(() => { movieWallDiagnostic('MOVIEWALL_DISPLAY_SETTINGS_READY', { displaySettingsReady, view }) }, [displaySettingsReady])
  movieWallDiagnostic('MOVIEWALL_RENDER_STATE', { view, itemsLength: items.length, displaySettingsReady, initialLayoutReady, pageCapacity: adaptivePageSize, loading })

  useEffect(() => {
    const controller = new AbortController()
    let checking = false
    let countSequence = 0
    const refreshCount = async () => {
      const signature = deleteView.current.signature
      const seq = ++countSequence
      const hidden = new Set(successfulDeleteIds.current)
      for (const entry of deleteOverlays.current.values()) for (const id of entry.ids) if (!entry.resolved.has(id)) hidden.add(id)
      const result = await bridge.deleteWallCount(deletionFilters.current, [...hidden], controller.signal)
      if (!controller.signal.aborted && seq === countSequence && signature === deleteView.current.signature) setTotal(result.total)
    }
    const overlay = (id: number, ids: number[]) => {
      let value = deleteOverlays.current.get(id)
      if (!value) { value = { ids: new Set(ids), resolved: new Set(), snapshots: new Map() }; deleteOverlays.current.set(id, value) }
      return value
    }
    const removeCards = (entry: ReturnType<typeof overlay>) => {
      const current = deleteView.current
      const removed = current.items.filter((item, index) => {
        if (!entry.ids.has(item.dataId) || entry.resolved.has(item.dataId)) return false
        entry.snapshots.set(item.dataId, { item, index, signature: current.signature, following: current.items.slice(index+1).map(i=>i.dataId), preceding: current.items.slice(0,index).map(i=>i.dataId).reverse() })
        return true
      })
      if (!removed.length) return
      const ids = new Set(removed.map(item => item.dataId))
      const next = current.items.filter(item => !ids.has(item.dataId))
      deleteView.current = { ...current, items: next }
      deleteAdjustedPage.current = true
      if (pendingDeleteScrollY.current === undefined) pendingDeleteScrollY.current = readScrollTop()
      window.clearTimeout(capacityTimer.current)
      capacityUpdateSuppressedUntil.current = performance.now() + 500
      setItems(next)
      setTotal(value => Math.max(0, value - removed.length))
    }
    const restoreCards = async (entry: ReturnType<typeof overlay>, ids: number[]) => {
      const wanted = ids.filter(id => entry.snapshots.get(id)?.signature === deleteView.current.signature)
      if (!wanted.length) return
      const cards: MediaItem[] = []
      for (let offset = 0; offset < wanted.length; offset += 96) cards.push(...await bridge.videoCards(wanted.slice(offset, offset + 96)))
      if (controller.signal.aborted) return
      const signature = deleteView.current.signature
      const additions = cards.filter(card => entry.snapshots.get(card.dataId)?.signature === signature && !deleteView.current.items.some(item => item.dataId === card.dataId))
        .sort((a, b) => entry.snapshots.get(a.dataId)!.index - entry.snapshots.get(b.dataId)!.index)
      if (!additions.length) return
      const next = [...deleteView.current.items]
      for (const card of additions) {
        const saved = entry.snapshots.get(card.dataId)!
        const following = saved.following.find(id => next.some(item => item.dataId === id))
        const preceding = saved.preceding.find(id => next.some(item => item.dataId === id))
        const index = following !== undefined ? next.findIndex(item => item.dataId === following)
          : preceding !== undefined ? next.findIndex(item => item.dataId === preceding) + 1 : Math.min(saved.index, next.length)
        next.splice(index, 0, card)
      }
      deleteView.current = { signature, items: next }
      setItems(next)
      setTotal(value => value + additions.length)
    }
    const check = async () => {
      if (checking || controller.signal.aborted) return
      checking = true
      try {
        for (const [id, entry] of deleteOverlays.current) {
          const state = await bridge.deleteTaskState(id, controller.signal)
          if (controller.signal.aborted) return
          const terminal = !['Pending', 'Running', 'Paused'].includes(state.status)
          const success = new Set(state.items.filter(item => item.status === 'Success').map(item => item.movieId))
          const failures = state.items.filter(item => item.status !== 'Success' && item.status !== 'InProgress')
          const restore = terminal ? state.movieIds.filter(movieId => !success.has(movieId)) : []
          const fingerprint = JSON.stringify([state.status, state.items])
          if (entry.lastState === fingerprint) continue
          const newlyFailed = restore.filter(movieId => !entry.resolved.has(movieId))
          for (const movieId of success) { entry.resolved.add(movieId); successfulDeleteIds.current.add(movieId) }
          await restoreCards(entry, newlyFailed)
          if (controller.signal.aborted) return
          for (const movieId of restore) entry.resolved.add(movieId)
          if (newlyFailed.length) setError(`${failures.map(item => item.message).join('；') || '删除任务已取消或未完成；仍有效的影片将保留。'} 请到任务中心继续或安全重试原任务。`)
          await refreshCount()
          entry.lastState = fingerprint
          window.dispatchEvent(new CustomEvent(LMM_DELETION_CHANGED_EVENT, { detail: { taskId: id, success: state.success, failed: state.failed, movieIds: [...success] } }))
          if (terminal) deleteOverlays.current.delete(id)
        }
      } catch (reason) {
        if (!controller.signal.aborted) setError(`删除结果尚未确认：${(reason as Error).message}。请到任务中心查看或恢复；入队不表示删除成功。`)
      } finally { checking = false }
    }
    const submitted = (event: Event) => {
      const detail = (event as CustomEvent<{ taskId?: number; movieIds?: number[] }>).detail
      if (!detail.taskId || !detail.movieIds) return
      removeCards(overlay(detail.taskId, detail.movieIds))
      void refreshCount().catch((reason: Error) => { if (!controller.signal.aborted) setError(`统计更新失败：${reason.message}`) })
      void check()
    }
    window.addEventListener('lmm:delete-submitted', submitted)
    void bridge.activeDeleteStates(controller.signal).then(async states => {
      if (controller.signal.aborted) return
      for (const state of states) {
        const entry = overlay(state.taskId, state.movieIds)
        for (const item of state.items) {
          if (item.status === 'Success') entry.resolved.add(item.movieId)
          if (item.status === 'Success') successfulDeleteIds.current.add(item.movieId)
        }
        removeCards(entry)
      }
      if (states.length) await refreshCount()
      return check()
    }).catch((reason: Error) => { if (!controller.signal.aborted) setError(reason.message) })
    const stop = serialPoll(async () => { if (deleteOverlays.current.size && document.visibilityState === 'visible') await check() }, 1500)
    return () => { controller.abort(); stop(); window.removeEventListener('lmm:delete-submitted', submitted) }
  }, [])

  // A normal page/filter navigation may return a still-pending movie. Suppress
  // only those IDs; do not reload a page or invalidate unrelated image elements.
  useEffect(() => {
    const current = deleteView.current
    const hidden = new Set(current.items.filter(item => successfulDeleteIds.current.has(item.dataId)).map(item => item.dataId))
    for (const entry of deleteOverlays.current.values()) current.items.forEach((item, index) => {
      if (entry.ids.has(item.dataId) && !entry.resolved.has(item.dataId)) {
        entry.snapshots.set(item.dataId, { item, index, signature: current.signature, following: current.items.slice(index+1).map(i=>i.dataId), preceding: current.items.slice(0,index).map(i=>i.dataId).reverse() }); hidden.add(item.dataId)
      }
    })
    if (!hidden.size) return
    const next = current.items.filter(item => !hidden.has(item.dataId))
    deleteView.current = { ...current, items: next }
    deleteAdjustedPage.current = true
    setItems(next); setTotal(value => Math.max(0, value - hidden.size))
  }, [items, stateSignature])
  useLayoutEffect(() => {
    const scrollY = pendingDeleteScrollY.current
    if (scrollY === undefined) return
    pendingDeleteScrollY.current = undefined
    writeScrollTop(scrollY)
  }, [items])

  useEffect(() => {
    if (skipNextLoadRef.current) {
      skipNextLoadRef.current = false
      return
    }
    load()
  }, [load, reloadSignal])
  useEffect(() => {
    if (waterfall || loading || error || !initialLayoutReady || page >= totalPages || deleteOverlays.current.size > 0) return
    const controller = new AbortController()
    const timer = window.setTimeout(() => {
      const nextOffset = page * effectivePageSize
      void bridge.advancedSearch(buildSearchFilters(effectivePageSize, nextOffset), controller.signal)
        .then((next) => {
          if (!controller.signal.aborted && next.items.length > 0) {
            void prefetchMovieImageTickets(next.items.map(item => item.dataId))
          }
        })
        .catch(() => undefined)
    }, 200)
    return () => { window.clearTimeout(timer); controller.abort() }
  }, [buildSearchFilters, effectivePageSize, error, initialLayoutReady, loading, page, totalPages, view, waterfall])
  const missingCoverIdsKey = useMemo(() => items.filter(item => !item.coverUrl).map(item => item.dataId).join(','), [items])
  useEffect(() => {
    if (!missingCoverIdsKey) return
    const missingIds = missingCoverIdsKey.split(',').map(Number).filter(id => Number.isInteger(id) && id > 0)
    if (missingIds.length === 0) return
    let attempts = 0
    const maxAttempts = 6
    const stop = serialPoll(async () => {
      if (attempts >= maxAttempts) { stop(); return }
      attempts += 1
      try {
        const updated = await bridge.videoCards(missingIds)
        const withCovers = updated.filter(item => item.coverUrl)
        if (withCovers.length === 0) return
        void prefetchMovieImageTickets(withCovers.map(item => item.dataId))
        const cards = new Map(withCovers.map(item => [item.dataId, item]))
        setItems(current => current.map(item => !item.coverUrl && cards.has(item.dataId) ? cards.get(item.dataId)! : item))
      } catch { /* ignore transient poll failure */ }
    }, 8000)
    return stop
  }, [missingCoverIdsKey])
  useEffect(() => {
    const onCoverUpdated = (event: Event) => {
      const targetId = (event as CustomEvent<number>).detail
      if (typeof targetId === 'number' && targetId > 0) {
        if (!deleteView.current.items.some(item => item.dataId === targetId)) return
      }
      loadRef.current()
    }
    window.addEventListener('lmm:cover-display-updated', onCoverUpdated)
    return () => window.removeEventListener('lmm:cover-display-updated', onCoverUpdated)
  }, [])
  useEffect(() => () => { loadSeq.current += 1; loadAbortController.current?.abort(); randomAbortController.current?.abort(); waterfallAbort.current?.abort() }, [])
  useEffect(() => {
    if (!performanceDiagnosticsEnabled()) return
    const target: EventTarget = getMainScrollContainer() ?? window
    let startedAt = 0
    let lastAt = 0
    let frames = 0
    let raf = 0
    let finishTimer = 0
    const finish = () => {
      if (!startedAt) return
      window.cancelAnimationFrame(raf)
      const duration = Math.max(1, performance.now() - startedAt)
      recordPerformanceEvent({ category: 'MovieWall', action: 'Scroll', stage: 'MOVIE_WALL_SCROLL_SUMMARY', durationMs: duration, result: 'Success',
        extra: { averageFps: Math.round(frames * 1000 / duration), cardsRendered: items.length, totalMovies: total } })
      startedAt = lastAt = frames = 0
    }
    const frame = (now: number) => { frames++; if (now - lastAt < 180) raf = window.requestAnimationFrame(frame); else finish() }
    const onScroll = () => {
      const now = performance.now(); lastAt = now
      if (!startedAt) { startedAt = now; raf = window.requestAnimationFrame(frame) }
      window.clearTimeout(finishTimer); finishTimer = window.setTimeout(finish, 250)
    }
    target.addEventListener('scroll', onScroll, { passive: true })
    return () => { target.removeEventListener('scroll', onScroll); window.clearTimeout(finishTimer); window.cancelAnimationFrame(raf) }
  }, [items.length, total])
  useEffect(() => {
    movieWallDiagnostic('MOVIEWALL_LIBRARIES_START')
    bridge.libraries().then(value => { movieWallDiagnostic('MOVIEWALL_LIBRARIES_SUCCESS', { count: value.length }); setLibraries(value) }).catch(reason => { movieWallDiagnostic('MOVIEWALL_LIBRARIES_FAIL', movieWallDiagnosticError(reason)); return undefined })
  }, [])
  useEffect(() => {
    if (prevPageSizeRef.current === pageSize) return
    prevPageSizeRef.current = pageSize
    setAdaptivePageSize(pageSize)
    setInitialLayoutReady(false)
  }, [pageSize])
  useEffect(() => { if (view !== 'grid') setInitialLayoutReady(true) }, [view])
  useEffect(() => {
    movieWallDiagnostic('MOVIEWALL_SETTINGS_START')
    let fallbackTimer: number | undefined
    const applySettings = (settings: Awaited<ReturnType<typeof bridge.allSettings>>) => {
      movieWallDiagnostic('MOVIEWALL_SETTINGS_SUCCESS')
      const display = normalizeMovieWallDisplay(settings.movieWallDisplay)
      writeCachedMovieWallDisplay(display)
      let reloadForContentChange = false
      setMovieWallDisplay(current => {
        const layoutChanged = current.posterOrientation !== display.posterOrientation || current.posterSize !== display.posterSize
        const contentChanged = current.wallImageSource !== display.wallImageSource || current.coverCropMode !== display.coverCropMode
        const browseChanged = (current.browseMode ?? 'pagination') !== (display.browseMode ?? 'pagination')
        const anyChanged = layoutChanged || contentChanged || browseChanged
          || (current.cardScale ?? 100) !== (display.cardScale ?? 100)
          || current.detailImageSource !== display.detailImageSource || current.defaultViewMode !== display.defaultViewMode
        if (layoutChanged) setInitialLayoutReady(false)
        else if (contentChanged) reloadForContentChange = true
        if (browseChanged) {
          waterfallRestoreTarget.current = 0
          waterfallCursor.current = 1
          setPage(1)
          reloadForContentChange = true
        }
        return anyChanged ? display : current
      })
      if (reloadForContentChange) window.setTimeout(() => loadRef.current(), 0)
      if (settings.search?.defaultSort && !(hasEntityScope && settings.search.defaultSort === 'recent7')) {
        setConfiguredDefaultSort(settings.search.defaultSort)
        if (!canReuseSavedState && !saved.sort && defaults.recentDays !== 7 && !defaults.playedWithinDays) {
          setSort(settings.search.defaultSort)
        }
      }
      if (!canReuseSavedState && (settings.movieWallDisplay?.defaultViewMode === 'grid' || settings.movieWallDisplay?.defaultViewMode === 'list') && !saved.view) {
        setView(settings.movieWallDisplay.defaultViewMode)
      }
      if (settings.system !== undefined) setShortcutsEnabled(settings.system.globalShortcutsEnabled ?? true)
      if (settings.aiProvider !== undefined) setAiConfigured(isAiProviderConfigured(settings.aiProvider))
      setDisplaySettingsReady(true)
      if (fallbackTimer !== undefined) window.clearTimeout(fallbackTimer)
      movieWallDiagnostic('MOVIEWALL_SETTINGS_FINALLY')
    }
    const loadSettings = () => bridge.allSettings().then(applySettings).catch(reason => { movieWallDiagnostic('MOVIEWALL_SETTINGS_FAIL', movieWallDiagnosticError(reason));
      // Settings are optional for querying the wall. Keep the default display and
      // release the initial query when the settings endpoint is unavailable.
      setDisplaySettingsReady(true)
      setInitialLayoutReady(true)
      if (fallbackTimer !== undefined) window.clearTimeout(fallbackTimer)
      return undefined
    })
    const onDisplayUpdated = (event: Event) => {
      const detail = (event as CustomEvent<Awaited<ReturnType<typeof bridge.allSettings>>['movieWallDisplay']>).detail
      if (detail) applySettings({ movieWallDisplay: detail } as Awaited<ReturnType<typeof bridge.allSettings>>)
      else void loadSettings()
    }
    const onSettingsUpdated = (event: Event) => {
      const detail = (event as CustomEvent<Awaited<ReturnType<typeof bridge.allSettings>>>).detail
      if (detail?.system !== undefined) setShortcutsEnabled(detail.system.globalShortcutsEnabled ?? true)
      if (detail?.aiProvider !== undefined) setAiConfigured(isAiProviderConfigured(detail.aiProvider))
    }
    void loadSettings()
    // Display preferences are optional for querying. Do not leave the whole
    // wall in a spinner when a remote settings call is slow; the measured
    // default layout is safe and the response can still apply preferences.
    fallbackTimer = window.setTimeout(() => {
      movieWallDiagnostic('MOVIEWALL_SETTINGS_TIMEOUT_FALLBACK', { timeoutMs: 1200 })
      setDisplaySettingsReady(true)
      setInitialLayoutReady(true)
    }, 1200)
    window.addEventListener('lmm:movie-wall-display-updated', onDisplayUpdated)
    window.addEventListener('lmm:settings-updated', onSettingsUpdated)
    return () => { window.clearTimeout(fallbackTimer); window.removeEventListener('lmm:movie-wall-display-updated', onDisplayUpdated); window.removeEventListener('lmm:settings-updated', onSettingsUpdated) }
  }, [])
  useEffect(() => {
    if (!deleteAdjustedPage.current && !loading && (view !== 'grid' || initialLayoutReady) && total > 0 && page > totalPages) setPage(totalPages)
  }, [initialLayoutReady, loading, page, total, totalPages, view])
  useEffect(() => {
    const next = buildSavedState()
    if (shouldRestoreScroll.current && saved.restoreSignature === stateSignature) {
      window.sessionStorage.setItem(stateKey, JSON.stringify({ ...next, scrollY: pendingScrollY.current, restoreScroll: true, restoreSignature: stateSignature }))
      return
    }
    shouldRestoreScroll.current = false
    window.sessionStorage.setItem(stateKey, JSON.stringify(next))
  }, [adaptivePageSize, buildSavedState, items.length, saved.restoreSignature, stateKey, stateSignature])
  useEffect(() => {
    const timer = window.setTimeout(() => {
      if (shouldRestoreScroll.current) return
      window.sessionStorage.setItem(stateKey, JSON.stringify(savedStateSnapshotRef.current))
    }, 250)
    return () => window.clearTimeout(timer)
  }, [search, stateKey])
  useLayoutEffect(() => {
    if (!shouldRestoreScroll.current || loading || error || !initialLayoutReady || items.length === 0) return
    if (waterfall && waterfallRestoreTarget.current > items.length && items.length < total) return
    shouldRestoreScroll.current = false
    scrollMainTo(pendingScrollY.current, 'auto')
    window.sessionStorage.setItem(stateKey, JSON.stringify(buildSavedState()))
  }, [buildSavedState, error, initialLayoutReady, items.length, loading, stateKey, total, view, waterfall])
  const rememberScrollForDetail = useCallback(() => {
    window.sessionStorage.setItem(stateKey, JSON.stringify({ ...buildSavedState(), scrollY: getMainScrollTop(), restoreScroll: true, restoreSignature: stateSignature }))
  }, [buildSavedState, stateKey, stateSignature])
  const goToPage = useCallback((nextPage: number) => {
    const clamped = Math.max(1, Math.min(totalPages, nextPage))
    if (clamped === page) return
    pendingPerformanceAction.current = 'PageChange'
    setPage(clamped)
    scrollMainTo(0, 'auto')
  }, [page, totalPages])
  const updatePageCapacity = useCallback((nextCapacity: number) => {
    if (waterfall && initialLayoutReady) return
    if (performance.now() < capacityUpdateSuppressedUntil.current) return
    movieWallDiagnostic('MOVIEWALL_UPDATE_CAPACITY', { oldCapacity: adaptivePageSize, newCapacity: nextCapacity, initialLayoutReadyBefore: initialLayoutReady, initialLayoutReadyAfter: true })
    if (!initialLayoutReady) {
      setAdaptivePageSize(nextCapacity)
      setInitialLayoutReady(true)
      recordPerformanceEvent({ category: 'MovieWall', action: 'Open', stage: 'MOVIEWALL_INITIAL_LAYOUT',
        durationMs: performance.now() - initialLayoutStartedAt.current, result: 'Success', extra: { pageSize: nextCapacity } })
      return
    }
    window.clearTimeout(capacityTimer.current)
    capacityTimer.current = window.setTimeout(() => {
      setAdaptivePageSize(current => Math.abs(current - nextCapacity) <= 1 ? current : nextCapacity)
    }, 120)
  }, [initialLayoutReady, waterfall])
  useEffect(() => () => { window.clearTimeout(capacityTimer.current) }, [])
  useEffect(() => {
    const handleKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.defaultPrevented || isMovieWallShortcutBlocked(event)) return
      if (!shortcutsEnabled) return
      if (event.ctrlKey && event.key.toLowerCase() === 'g') {
        event.preventDefault()
        setPageInputFocusSignal((value) => value + 1)
        return
      }
      if (event.ctrlKey || event.altKey || event.metaKey || waterfall) return
      if (event.key === 'ArrowLeft' && page > 1) {
        event.preventDefault()
        goToPage(page - 1)
      } else if (event.key === 'ArrowRight' && page < totalPages) {
        event.preventDefault()
        goToPage(page + 1)
      }
    }
    window.addEventListener('keydown', handleKeyDown)
    return () => window.removeEventListener('keydown', handleKeyDown)
  }, [goToPage, page, shortcutsEnabled, totalPages, waterfall])

  const onOpenItemRef = useRef(onOpenItem)
  onOpenItemRef.current = onOpenItem
  const openMovie = useCallback((item: MediaItem) => {
    const openDefault = () => {
      rememberScrollForDetail()
      if (item.isFolderCollection && item.folderLibraryId && item.folderPath) {
        navigate(`/folder-collection/${item.folderLibraryId}?path=${encodeURIComponent(item.folderPath)}`)
        return
      }
      movieActions.openMovie(item, { source: 'movie-wall', filters: buildSearchFilters(1, 0) })
    }
    if (onOpenItemRef.current) onOpenItemRef.current(item, openDefault)
    else openDefault()
  }, [buildSearchFilters, movieActions, navigate, rememberScrollForDetail])
  const openRandomMovie = () => {
    if (randomLoading) return
    randomAbortController.current?.abort()
    const controller = new AbortController()
    randomAbortController.current = controller
    setRandomLoading(true)
    bridge.randomMovie(buildSearchFilters(effectivePageSize, 0))
      .then((result) => {
        if (controller.signal.aborted) return
        if (result.items.length === 0) {
          setNotice('当前条件下没有可随机的影片。')
          return
        }
        void prefetchMovieImageTickets(result.items.map(item => item.dataId))
        if (page !== 1) skipNextLoadRef.current = true
        setItems(result.items)
        setTotal(result.total)
        setPage(1)
        scrollMainTo(0, 'smooth')
        const first = result.items[0]
        setNotice(`已随机显示 ${result.items.length} 部影片${first ? `，首部：${first.code || first.title || first.dataId}` : ''}`)
      })
      .catch((reason: Error) => { if (!controller.signal.aborted) setNotice(reason.message) })
      .finally(() => { if (!controller.signal.aborted) setRandomLoading(false) })
  }
  const loadRef = useRef(load)
  loadRef.current = load
  const saveRating = useCallback((item: MediaItem, value: number | null) => {
    if (item.isFolderCollection) return
    const sequence = (ratingSaveSequence.current.get(item.dataId) ?? 0) + 1
    ratingSaveSequence.current.set(item.dataId, sequence)
    if (defaults.favorite && value === null) {
      setItems((current) => current.filter((movie) => movie.dataId !== item.dataId))
      setTotal((current) => Math.max(0, current - 1))
    } else {
      setItems((current) => current.map((movie) => movie.dataId === item.dataId ? { ...movie, grade: value ?? 0, favorite: value !== null && value >= 1 } : movie))
    }
    const previous = ratingSaveChains.current.get(item.dataId) ?? Promise.resolve()
    const saving = previous.catch(() => undefined).then(() => bridge.setUserState(item.dataId, value === null ? { clearRating: true } : { rating: value }))
    ratingSaveChains.current.set(item.dataId, saving)
    void saving.then(() => {
      if (ratingSaveSequence.current.get(item.dataId) === sequence) {
        window.dispatchEvent(new CustomEvent('lmm:user-state-updated', { detail: { movieId: item.dataId, rating: value ?? 0 } }))
        setNotice(value === null ? '已清除收藏评分并取消收藏' : `已评 ${value} 星并加入「我的收藏」`)
      }
    }).catch((reason: Error) => {
      if (ratingSaveSequence.current.get(item.dataId) !== sequence) return
      setNotice(reason.message)
      void loadRef.current()
    }).finally(() => {
      if (ratingSaveChains.current.get(item.dataId) === saving) ratingSaveChains.current.delete(item.dataId)
    })
  }, [defaults.favorite])
  const submitSearch = () => { pendingPerformanceAction.current = 'Search'; setPage(1); setQuery(normalizeSearch(search)) }
  const runAiSearch = async () => {
    const trimmed = normalizeSearch(search)
    if (trimmed.length < 2 || aiSearchBusy) return
    setAiSearchBusy(true)
    try {
      const res = await bridge.parseAiSearch(trimmed)
      setAiSearchResult(res)
      pendingPerformanceAction.current = 'Search'
      setPage(1)
      setSearch(res.structuredQuery)
      setQuery(res.structuredQuery)
      if (res.usedAi && res.sort) setSort(res.sort)
      if (!res.usedAi) setNotice(res.explanation || '已回退普通关键词搜索。')
    } catch {
      submitSearch()
      setNotice('AI 搜索解析失败，已使用普通关键词搜索。')
    } finally {
      setAiSearchBusy(false)
    }
  }
  const clearSearch = () => { pendingPerformanceAction.current = 'SearchClear'; setSearch(''); setQuery(''); setAiSearchResult(undefined); setPage(1) }
  const clearAllFilters = () => {
    pendingPerformanceAction.current = 'FilterClear'
    const resetLibraryId = defaults.libraryId ?? 0
    const resetSort = defaults.playedWithinDays ? 'played' : defaults.recentDays === 7 ? 'recent7' : configuredDefaultSort
    setSearch('')
    setQuery('')
    setAiSearchResult(undefined)
    setSort(resetSort)
    setRating('all')
    setMetadataStatus(defaults.metadataStatus ?? 'all')
    setImageStatus('all')
    setLibraryId(resetLibraryId)
    setSelectedTag(undefined)
    setPage(1)
  }

  const ensureTagOptionsLoaded = useCallback(async () => {
    if (!showTagFilter || tagOptionsLoaded || tagOptionsLoading) return
    setTagOptionsLoading(true)
    try {
      const [groups, genresPage] = await Promise.all([
        bridge.tagGroups().catch(() => [] as TagCategory[]),
        bridge.entities('genres', '', 'count', 200, 0).catch(() => ({ items: [] as EntityCard[], total: 0 })),
      ])
      setCustomTagGroups(groups)
      setSourceGenres(genresPage.items)
      setTagOptionsLoaded(true)
      const hasCustom = groups.some((group) => group.tags.length > 0)
      if (!hasCustom && genresPage.items.length > 0 && !selectedTag) setTagTab('genre')
    } finally {
      setTagOptionsLoading(false)
    }
  }, [selectedTag, showTagFilter, tagOptionsLoaded, tagOptionsLoading])

  const normalizedTagSearch = tagSearch.trim().toLocaleLowerCase()
  const filteredCustomTagGroups = useMemo(() => {
    if (!normalizedTagSearch) return customTagGroups.filter((group) => group.tags.length > 0)
    return customTagGroups
      .map((group) => ({
        ...group,
        tags: group.tags.filter((tag) => tag.name.toLocaleLowerCase().includes(normalizedTagSearch) || group.name.toLocaleLowerCase().includes(normalizedTagSearch)),
      }))
      .filter((group) => group.tags.length > 0)
  }, [customTagGroups, normalizedTagSearch])
  const filteredSourceGenres = useMemo(() => {
    if (!normalizedTagSearch) return sourceGenres
    return sourceGenres.filter((genre) => {
      const localized = localizeMetadataText(genre.name).toLocaleLowerCase()
      return genre.name.toLocaleLowerCase().includes(normalizedTagSearch) || localized.includes(normalizedTagSearch)
    })
  }, [normalizedTagSearch, sourceGenres])
  const selectWallTag = (next?: SelectedWallTag) => {
    pendingPerformanceAction.current = 'Filter'
    setPage(1)
    setSelectedTag(next)
    setTagPopoverAnchor(null)
  }
  const selectedTagValue = selectedTag ? `${selectedTag.kind}:${selectedTag.id}` : ''
  const selectedTagLabel = selectedTag
    ? (selectedTag.kind === 'genre' ? localizeMetadataText(selectedTag.name) : selectedTag.name)
    : '全部标签'
  const activeLibraryType = libraryId ? libraries.find((item) => item.id === libraryId)?.libraryType : undefined
  const context = { total, items, loading, query, filters: buildSearchFilters(1, 0), reload: load, libraryId, libraryType: activeLibraryType, browseMode: waterfall ? 'waterfall' : 'pagination' } satisfies MovieWallRenderContext
  const stats = defaultLabel || renderStats ? <Stack spacing={1}>{defaultLabel}{renderStats?.(context)}</Stack> : undefined

  const showingMissingOnly = metadataStatus === 'missing-media' || defaults.fileStatus === 'missing'
  const actionItems: WorkspaceAction[] = [
    ...(showingMissingOnly && total > 0 && !selectable ? [{ key: 'purge-missing', label: '一键清理缺失影片', icon: <DeleteSweepRoundedIcon/>, variant: 'contained' as const, color: 'error' as const, onClick: () => setMissingCleanupOpen(true) }] : []),
    ...(primaryActions?.(context) ?? []),
    ...(!selectable ? [
      ...(showRandom ? [{ key: 'random', label: '随机', icon: <ShuffleRoundedIcon/>, variant: 'outlined' as const, disabled: randomLoading, onClick: openRandomMovie }] : []),
      refreshAction(load, '刷新'),
    ] : []),
  ]
  const menuOptions = menuKind === 'sort'
    ? visibleSortOptions
    : menuKind === 'rating'
      ? ratingOptions
      : menuKind === 'metadata'
        ? metadataOptions
        : menuKind === 'image'
          ? imageOptions
          : libraryOptions(libraries)
  const menuValue = menuKind === 'sort'
    ? sort
    : menuKind === 'rating'
      ? rating
      : menuKind === 'metadata'
        ? metadataStatus
        : menuKind === 'image'
          ? imageStatus
          : String(libraryId || 0)
  const openMenu = (anchor: HTMLElement, kind: MenuKind) => { setMenuAnchor(anchor); setMenuKind(kind) }
  const closeMenu = () => { setMenuAnchor(null); setMenuKind(undefined) }
  const applyMenuValue = (kind: MenuKind, value: string) => {
    pendingPerformanceAction.current = kind === 'sort' ? 'Sort' : kind === 'library' ? 'LibraryFilter' : 'Filter'
    setPage(1)
    if (kind === 'sort') {
      if (value === 'recent7') {
        setSort('recent7')
      } else {
        const currentBase = sortBase(sort)
        const next = value === currentBase
          ? `${value}:${sortDirection(sort) === 'asc' ? 'desc' : 'asc'}`
          : `${value}:${defaultSortDirection(value)}`
        setSort(next)
      }
    }
    else if (kind === 'rating') setRating(value)
    else if (kind === 'metadata') setMetadataStatus(value)
    else if (kind === 'image') setImageStatus(value)
    else {
      const nextLibraryId = Number(value)
      setLibraryId(nextLibraryId)
      const nextLibrary = libraries.find(item => item.id === nextLibraryId)
      const isStandardLibrary = nextLibrary?.libraryType === 'Standard'
      const base = sortBase(sort)
      if (!(base in sortLabelMap)) {
        setSort(defaults.playedWithinDays ? 'played' : defaults.recentDays === 7 ? 'recent7' : configuredDefaultSort)
      } else if (isStandardLibrary && base === 'title') {
        setSort(`code:${sortDirection(sort)}`)
      } else if (!isStandardLibrary && base === 'code') {
        setSort(`title:${sortDirection(sort)}`)
      }
    }
    closeMenu()
  }

  const headerSearch = <UnifiedSearchField
    value={search}
    onChange={setSearch}
    onSubmit={submitSearch}
    onClear={clearSearch}
    placeholder="搜索标题、番号、演员、标签……"
    extraEndAdornment={aiConfigured && search.trim().length >= 2 ? (
      <Tooltip title="AI 自然语言搜索：转换为结构化筛选条件">
        <span>
          <IconButton
            size="small"
            color="primary"
            aria-label="AI 智能搜索"
            disabled={aiSearchBusy}
            onClick={() => void runAiSearch()}
          >
            {aiSearchBusy ? <CircularProgress size={14}/> : <AutoAwesomeRoundedIcon fontSize="small"/>}
          </IconButton>
        </span>
      </Tooltip>
    ) : undefined}
    sx={{ width: '100%', minWidth: 0, '& .MuiInputBase-root': { height: 36, borderRadius: 1.25, bgcolor: 'background.paper', boxShadow: 'inset 0 1px 0 rgba(255,255,255,.04)' } }}
  />

  const inlineBatchBar = !isMobile ? batchBar?.(context, { inline: true }) : undefined

  const filters = <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', rowGap: 0.75, flexWrap: { xs: 'nowrap', md: 'wrap' }, overflowX: { xs: 'auto', md: 'visible' }, pb: { xs: .5, md: 0 }, maxWidth: '100%', WebkitOverflowScrolling: 'touch', scrollbarWidth: 'none', '&::-webkit-scrollbar': { display: 'none' }, minWidth: 0 }}>
    {[
      { key: 'rating', caption: '收藏评分', value: labelForRating(rating) },
      { key: 'metadata', caption: '资料状态', value: labelForMetadata(metadataStatus) },
      { key: 'image', caption: '图片', value: labelForImage(imageStatus) },
      { key: 'library', caption: '媒体库', value: labelForLibrary(libraryId, libraries) },
    ].map((item) => <FloatingFilterButton key={item.key} label={item.caption} value={item.value} minWidth={(inlineBatchBar ? { rating: 108, metadata: 118, image: 108, library: 124 } : { rating: 126, metadata: 132, image: 126, library: 142 })[item.key as 'rating' | 'metadata' | 'image' | 'library']} onClick={(event) => openMenu(event.currentTarget, item.key as MenuKind)}/>)}
    {showTagFilter && (
      <FloatingFilterButton
        label="标签"
        value={selectedTagLabel.length > 10 ? `${selectedTagLabel.slice(0, 10)}…` : selectedTagLabel}
        minWidth={inlineBatchBar ? 108 : 124}
        onClick={(event) => {
          setTagPopoverAnchor(event.currentTarget)
          if (selectedTag) setTagTab(selectedTag.kind)
          void ensureTagOptionsLoaded()
        }}
      />
    )}
    <FloatingFilterButton label="排序" value={labelForSort(sort)} minWidth={inlineBatchBar ? 116 : 132} onClick={(event) => openMenu(event.currentTarget, 'sort')}/>
    <Tooltip title="显示设置">
      <Button
        size="small"
        variant="outlined"
        color="inherit"
        aria-label="显示设置"
        title="显示设置"
        onClick={(event) => setDisplayPopoverAnchor(current => current ? null : event.currentTarget)}
        aria-haspopup="dialog"
        aria-expanded={Boolean(displayPopoverAnchor)}
        sx={{ ...controlSx, height: 40, minWidth: 40, width: 40, p: 0, flexShrink: 0, '& .MuiButton-startIcon': { m: 0 } }}
      ><TuneRoundedIcon fontSize="small"/></Button>
    </Tooltip>
    <Menu open={Boolean(menuAnchor && menuKind)} anchorEl={menuAnchor} onClose={closeMenu}>
      {menuOptions.map((item) => <MenuItem key={item.value} selected={menuKind === 'sort' ? sortBase(menuValue) === item.value : menuValue === item.value} onClick={() => menuKind && applyMenuValue(menuKind, item.value)}>
        {item.label}
      </MenuItem>)}
    </Menu>
    {showTagFilter && (
      <Popover
        open={Boolean(tagPopoverAnchor)}
        anchorEl={tagPopoverAnchor}
        onClose={() => setTagPopoverAnchor(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}
        transformOrigin={{ vertical: 'top', horizontal: 'left' }}
        slotProps={{ paper: { sx: { width: 300, maxHeight: 420, display: 'flex', flexDirection: 'column', borderRadius: 2, overflow: 'hidden' } } }}
      >
        <Box sx={{ p: 1.25, pb: 0.75, borderBottom: 1, borderColor: 'divider' }}>
          <TextField
            size="small"
            fullWidth
            placeholder="搜索标签名称…"
            value={tagSearch}
            onChange={(event) => setTagSearch(event.target.value)}
            slotProps={{
              input: {
                startAdornment: <InputAdornment position="start"><SearchRoundedIcon fontSize="small"/></InputAdornment>,
                endAdornment: tagSearch ? (
                  <InputAdornment position="end">
                    <IconButton size="small" aria-label="清空标签搜索" onClick={() => setTagSearch('')}><CloseRoundedIcon fontSize="small"/></IconButton>
                  </InputAdornment>
                ) : undefined,
              },
            }}
          />
          <Tabs
            value={tagTab}
            onChange={(_, value: 'custom' | 'genre') => setTagTab(value)}
            variant="fullWidth"
            sx={{ mt: 0.5, minHeight: 34, '& .MuiTab-root': { minHeight: 34, py: 0.5, fontSize: '0.8rem', fontWeight: 700 } }}
          >
            <Tab value="custom" label="我的标签"/>
            <Tab value="genre" label="同步标签"/>
          </Tabs>
        </Box>
        <List dense disablePadding sx={{ overflowY: 'auto', flex: 1, py: 0.5 }}>
          <ListItemButton selected={!selectedTag} onClick={() => selectWallTag(undefined)}>
            <ListItemText primary="全部标签" slotProps={{ primary: { sx: { fontWeight: !selectedTag ? 700 : 500 } } }}/>
          </ListItemButton>
          <Divider sx={{ my: 0.25 }}/>
          {tagOptionsLoading ? (
            <Box sx={{ py: 3, display: 'grid', placeItems: 'center' }}><CircularProgress size={20}/></Box>
          ) : tagTab === 'custom' ? (
            filteredCustomTagGroups.length === 0 ? (
              <Typography variant="caption" color="text.secondary" sx={{ display: 'block', textAlign: 'center', py: 2.5 }}>
                {normalizedTagSearch ? '未匹配到自定义标签' : '暂无自定义标签'}
              </Typography>
            ) : (
              filteredCustomTagGroups.map((group) => (
                <Box key={group.id}>
                  <ListSubheader disableSticky sx={{ lineHeight: '28px', fontSize: '0.72rem', fontWeight: 700, bgcolor: 'transparent' }}>
                    {group.name}
                  </ListSubheader>
                  {group.tags.map((tag) => (
                    <ListItemButton
                      key={tag.id}
                      selected={selectedTag?.kind === 'custom' && selectedTag.id === tag.id}
                      onClick={() => selectWallTag({ kind: 'custom', id: tag.id, name: tag.name })}
                    >
                      <ListItemText primary={tag.name} slotProps={{ primary: { noWrap: true } }}/>
                      <Typography variant="caption" color="text.secondary" sx={{ ml: 1, flexShrink: 0 }}>{tag.movieCount}</Typography>
                    </ListItemButton>
                  ))}
                </Box>
              ))
            )
          ) : (
            filteredSourceGenres.length === 0 ? (
              <Typography variant="caption" color="text.secondary" sx={{ display: 'block', textAlign: 'center', py: 2.5 }}>
                {normalizedTagSearch ? '未匹配到同步标签' : '暂无同步标签'}
              </Typography>
            ) : (
              filteredSourceGenres.map((genre) => (
                <ListItemButton
                  key={genre.id}
                  selected={selectedTag?.kind === 'genre' && selectedTag.id === genre.id}
                  onClick={() => selectWallTag({ kind: 'genre', id: genre.id, name: genre.name })}
                >
                  <ListItemText primary={localizeMetadataText(genre.name)} slotProps={{ primary: { noWrap: true } }}/>
                  <Typography variant="caption" color="text.secondary" sx={{ ml: 1, flexShrink: 0 }}>{genre.movieCount}</Typography>
                </ListItemButton>
              ))
            )
          )}
        </List>
      </Popover>
    )}
  </Stack>

  const wallContent = <>
    <MovieWallDisplayPopover
      open={Boolean(displayPopoverAnchor)}
      anchorEl={displayPopoverAnchor}
      value={movieWallDisplay}
      onClose={() => setDisplayPopoverAnchor(null)}
      onChange={(next) => {
        setMovieWallDisplay(updateMovieWallDisplay(next))
      }}
    />
    {isMobile && batchBar?.(context, { inline: false })}
    {aiSearchResult && (
      <Paper variant="outlined" sx={{ px: 1.25, py: 0.75, mb: 1, borderRadius: 2 }}>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={0.75} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
          <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
            <AutoAwesomeRoundedIcon fontSize="small" color={aiSearchResult.usedAi ? 'primary' : 'warning'}/>
            <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>
              {`${aiSearchResult.usedAi ? 'AI 解析：' : ''}${aiSearchResult.explanation}${aiSearchResult.fromCache ? '（缓存）' : ''}`}
            </Typography>
            {aiSearchResult.chips.map(chip => (
              <Chip key={chip.token} size="small" variant="outlined" label={chip.label}/>
            ))}
          </Stack>
          <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', flexShrink: 0 }}>
            <Button
              size="small"
              variant="text"
              onClick={() => {
                const raw = normalizeSearch(aiSearchResult.originalQuery)
                pendingPerformanceAction.current = 'Search'
                setSearch(aiSearchResult.originalQuery)
                setQuery(raw)
                setPage(1)
                setAiSearchResult(undefined)
              }}
            >
              改用原文搜索
            </Button>
            <IconButton size="small" aria-label="关闭 AI 解析提示" onClick={() => setAiSearchResult(undefined)}>
              <CloseRoundedIcon fontSize="small"/>
            </IconButton>
          </Stack>
        </Stack>
      </Paper>
    )}
    <Box sx={{ position: 'relative', pb: total > effectivePageSize ? { xs: 'calc(112px + env(safe-area-inset-bottom))', md: 12 } : { xs: 3, md: 0 } }}>
    <LinearProgress
      aria-label="加载页面中"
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
      <MovieResultContainer items={items} total={total} display={effectiveDisplay} view="grid" selectable={selectable} selectedIds={selectedIds} onSelect={onSelect} onRatingClick={onRatingClick ?? saveRating} onContextMenu={onContextMenu} onPageCapacityChange={updatePageCapacity} measureOnly={displaySettingsReady && !initialLayoutReady} onDiagnostic={movieWallDiagnostic} onPlay={movieActions.playMovie} onOpen={openMovie} coverCropScope={visibleCoverCropScope} emptyTitle={emptyTitle} emptyDescription={emptyDescription}/>
      {!loading && total === 0 && query.trim().length >= 2 && aiConfigured && !aiSearchResult?.usedAi && (
        <Stack direction="row" spacing={1} sx={{ mt: 1.5, justifyContent: 'center', alignItems: 'center', flexWrap: 'wrap' }}>
          <Typography variant="caption" color="text.secondary">
            本地规则未匹配到影片？试试由 AI 将自然语言转为筛选条件：
          </Typography>
          <Button
            size="small"
            variant="outlined"
            startIcon={aiSearchBusy ? <CircularProgress size={14}/> : <AutoAwesomeRoundedIcon fontSize="small"/>}
            disabled={aiSearchBusy}
            onClick={() => void runAiSearch()}
          >
            {aiSearchBusy ? 'AI 解析中…' : '尝试 AI 语义搜索'}
          </Button>
        </Stack>
      )}
    </Box>
    </Box>
    {waterfall ? (
      <Box ref={waterfallSentinel} sx={{ mt: 2, mb: 1, minHeight: 48, display: 'flex', flexDirection: 'column', alignItems: 'center', justifyContent: 'center', gap: 0.75 }}>
        {waterfallLoading || loading ? <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}><CircularProgress size={18}/><Typography variant="caption" color="text.secondary">正在加载下一批影片…</Typography></Stack> : null}
        {waterfallError ? <Alert severity="error" sx={{ py: 0 }} action={<Button size="small" onClick={() => loadMoreWaterfall()}>重试</Button>}>{waterfallError}</Alert> : null}
        {!waterfallError && !waterfallLoading && !loading && items.length >= total && total > 0
          ? <Typography variant="caption" color="text.secondary">{`已显示全部 ${total} 部影片`}</Typography>
          : !waterfallError && !waterfallLoading && !loading && items.length < total
            ? <Button size="small" variant="text" onClick={() => loadMoreWaterfall()}>继续加载（已显示 {items.length} / {total}）</Button>
            : null}
      </Box>
    ) : total > effectivePageSize ? <FloatingPagination page={page} totalPages={totalPages} onPageChange={goToPage} focusSignal={pageInputFocusSignal} enableKeyboardShortcuts={false} loading={loading && items.length > 0}/> : null}
    {waterfall && showBackToTop && <Button
      size="small"
      variant="contained"
      startIcon={<KeyboardArrowUpRoundedIcon/>}
      onClick={() => scrollMainTo(0, 'smooth')}
      sx={{ position: 'fixed', right: { xs: 14, md: 24 }, bottom: { xs: 74, md: 26 }, zIndex: 8, borderRadius: 999, boxShadow: 6, textTransform: 'none' }}
    >回到顶部</Button>}
    {childrenAfterResults?.(context)}
    <MissingMoviesCleanupDialog
      open={missingCleanupOpen}
      scope={{
        query: query || undefined,
        libraryId: libraryId || undefined,
        actorId: defaults.actorId,
        ratingFilter: rating !== 'all' ? rating : undefined,
        libraryName: libraryId ? labelForLibrary(libraryId, libraries) : undefined,
      }}
      onClose={() => setMissingCleanupOpen(false)}
      onCompleted={(result) => {
        setMissingCleanupOpen(false)
        setNotice(result.message)
        setPage(1)
        load()
      }}
    />
    <Snackbar open={Boolean(notice)} autoHideDuration={3500} onClose={() => setNotice('')} message={notice}/>
    <Dialog open={Boolean(fileChoice)} onClose={() => setFileChoice(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>选择播放文件</DialogTitle>
      <DialogContent dividers><Stack spacing={1}>{fileChoice?.movie.mediaFiles.filter(file => file.existsState !== 'Missing').map(file => <Button key={file.id} variant="outlined" onClick={() => { void playMovieFile(fileChoice.movie.id, file.id).then(() => setNotice(`正在打开：${file.fileName}`)).catch((reason: Error) => setNotice(reason.message)); setFileChoice(undefined) }} sx={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: .25, textAlign: 'left' }}>
        <Typography component="span" noWrap sx={{ maxWidth: '100%', fontWeight: 700 }}>{file.partIndex ? `第 ${file.partIndex} 段：` : ''}{file.edition ? `${file.edition}：` : ''}{file.fileName}</Typography>
        <Typography component="span" variant="caption" color="text.secondary">分辨率：{file.resolutionWidth && file.resolutionHeight ? `${file.resolutionWidth} × ${file.resolutionHeight}` : '未知'}　文件大小：{formatBytes(file.fileSize)}</Typography>
      </Button>)}</Stack></DialogContent>
      <DialogActions><Button onClick={() => setFileChoice(undefined)}>取消</Button></DialogActions>
    </Dialog>
  </>

  const mobileSortBase = sortBase(sort)
  const mobileSortOptions = visibleSortOptions.some((item) => item.value === mobileSortBase)
    ? visibleSortOptions
    : [{ value: mobileSortBase, label: sortLabelMap[mobileSortBase] ?? '导入时间' }, ...visibleSortOptions]

  if (isMobile) {
    const mobileFilterCount = (rating !== 'all' ? 1 : 0) + (metadataStatus !== (defaults.metadataStatus ?? 'all') ? 1 : 0) + (imageStatus !== 'all' ? 1 : 0) + (libraryId !== (defaults.libraryId ?? 0) ? 1 : 0) + (selectedTag ? 1 : 0) + (sort !== effectiveDefaultSort ? 1 : 0)
    const layoutMeasurementNode = displaySettingsReady && !initialLayoutReady
      ? <MovieResultContainer items={[]} display={effectiveDisplay} onPageCapacityChange={updatePageCapacity} measureOnly onPlay={movieActions.playMovie} onOpen={openMovie}/>
      : undefined
    return <Box sx={{ minWidth: 0 }}>
      <Paper variant="outlined" data-list-toolbar sx={{ px: 1, py: 0.5, borderRadius: 2, mb: 0.75, width: '100%', boxSizing: 'border-box' }}>
        <Stack spacing={0.6}>
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.65, minHeight: 32 }}>
            <Typography variant="subtitle1" noWrap sx={{ fontWeight: 800, minWidth: 0 }}>{title}</Typography>
            <Typography variant="caption" color="text.secondary" sx={{ flexShrink: 0 }}>{description?.(total) ?? `${total} 部`}</Typography>
            <Stack direction="row" spacing={0.35} sx={{ ml: 'auto', alignItems: 'center', flexShrink: 0 }}>
              <IconButton size="small" aria-label="页内搜索" color={mobileSearchOpen || query ? 'primary' : 'default'} onClick={() => setMobileSearchOpen(value => !value)}>
                <SearchRoundedIcon fontSize="small"/>
              </IconButton>
              <Button
                size="small"
                variant={mobileFilterCount > 0 ? 'contained' : 'outlined'}
                startIcon={<FilterListRoundedIcon sx={{ fontSize: 15 }}/>}
                onClick={() => { setMobileFilterOpen(true); void ensureTagOptionsLoaded() }}
                sx={{ minHeight: 28, px: 0.85, whiteSpace: 'nowrap' }}
              >
                {mobileFilterCount > 0 ? `筛选(${mobileFilterCount})` : '筛选'}
              </Button>
              {!selectable && (
                <IconButton size="small" aria-label="更多页面操作" onClick={(event) => setMobileMoreAnchor(event.currentTarget)}>
                  <MoreVertRoundedIcon fontSize="small"/>
                </IconButton>
              )}
            </Stack>
          </Box>
          {(mobileSearchOpen || Boolean(query)) && (
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
              <Box sx={{ flex: 1, minWidth: 0 }}>{headerSearch}</Box>
              {!query && <IconButton size="small" aria-label="收起搜索" onClick={() => setMobileSearchOpen(false)}><CloseRoundedIcon fontSize="small"/></IconButton>}
            </Box>
          )}
          {selectable && actionItems.length > 0 && (
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.75, overflowX: 'auto', pb: 0.25, scrollbarWidth: 'none', '&::-webkit-scrollbar': { display: 'none' } }}>
              {actionItems.map((action) => (
                <Button key={action.key} size="small" variant={action.variant ?? 'outlined'} color={action.color ?? 'primary'} startIcon={action.icon} onClick={action.onClick} disabled={action.disabled} sx={{ flexShrink: 0, whiteSpace: 'nowrap', minHeight: 32 }}>
                  {action.label}
                </Button>
              ))}
            </Box>
          )}
          {stats && <Box>{stats}</Box>}
        </Stack>
      </Paper>
      <Menu anchorEl={mobileMoreAnchor} open={Boolean(mobileMoreAnchor)} onClose={() => setMobileMoreAnchor(null)}>
        {actionItems.map((action) => (
          <MenuItem key={action.key} disabled={action.disabled} onClick={() => { setMobileMoreAnchor(null); action.onClick() }}>
            {action.icon && <ListItemIcon sx={{ minWidth: 32 }}>{action.icon}</ListItemIcon>}
            <ListItemText primary={action.label} sx={action.color === 'error' ? { color: 'error.main' } : undefined}/>
          </MenuItem>
        ))}
        {activeFilterCount > 0 && <Divider/>}
        {activeFilterCount > 0 && <MenuItem onClick={() => { setMobileMoreAnchor(null); clearAllFilters() }}>重置筛选与排序</MenuItem>}
      </Menu>
      <Drawer
        anchor="bottom"
        open={mobileFilterOpen}
        onClose={() => setMobileFilterOpen(false)}
        slotProps={{ paper: { sx: { borderTopLeftRadius: 16, borderTopRightRadius: 16, maxHeight: '82dvh', pb: 'calc(16px + env(safe-area-inset-bottom))' } } }}
      >
        <Box sx={{ px: 2, py: 1.5, display: 'flex', alignItems: 'center', justifyContent: 'space-between', borderBottom: 1, borderColor: 'divider' }}>
          <Typography variant="subtitle1" sx={{ fontWeight: 850 }}>筛选与排序</Typography>
          <IconButton size="small" aria-label="关闭筛选" onClick={() => setMobileFilterOpen(false)}><CloseRoundedIcon fontSize="small"/></IconButton>
        </Box>
        <Stack spacing={1.5} sx={{ px: 2, py: 1.5, overflowY: 'auto' }}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
            <TextField
              select
              fullWidth
              size="small"
              label="排序方式"
              value={sortBase(sort)}
              onChange={(event) => {
                const value = event.target.value
                pendingPerformanceAction.current = 'Sort'
                setPage(1)
                setSort(value === 'recent7' ? 'recent7' : `${value}:${defaultSortDirection(value)}`)
              }}
            >
              {mobileSortOptions.map((item) => <MenuItem key={item.value} value={item.value}>{item.label}</MenuItem>)}
            </TextField>
            <Button
              variant="outlined"
              disabled={sortBase(sort) === 'recent7'}
              onClick={() => {
                const base = sortBase(sort)
                if (base === 'recent7') return
                pendingPerformanceAction.current = 'Sort'
                setPage(1)
                setSort(`${base}:${sortDirection(sort) === 'asc' ? 'desc' : 'asc'}`)
              }}
              sx={{ minHeight: 40, flexShrink: 0, whiteSpace: 'nowrap' }}
            >
              {sortBase(sort) === 'recent7' ? '近7天' : (sortDirection(sort) === 'asc' ? '正序' : '倒序')}
            </Button>
          </Stack>
          <TextField select fullWidth size="small" label="媒体库" value={String(libraryId || 0)} onChange={(event) => { applyMenuValue('library', event.target.value) }}>
            {libraryOptions(libraries).map((item) => <MenuItem key={item.value} value={item.value}>{item.label}</MenuItem>)}
          </TextField>
          {showTagFilter && (
            <TextField
              select
              fullWidth
              size="small"
              label="标签"
              value={selectedTagValue}
              onChange={(event) => {
                const raw = event.target.value
                if (!raw) { selectWallTag(undefined); return }
                const [kind, idRaw] = raw.split(':')
                const id = Number(idRaw)
                if (kind === 'custom') {
                  const found = customTagGroups.flatMap((group) => group.tags).find((tag) => tag.id === id)
                  if (found) selectWallTag({ kind: 'custom', id: found.id, name: found.name })
                } else if (kind === 'genre') {
                  const found = sourceGenres.find((genre) => genre.id === id)
                  if (found) selectWallTag({ kind: 'genre', id: found.id, name: found.name })
                }
              }}
            >
              <MenuItem value="">全部标签</MenuItem>
              {selectedTag && !customTagGroups.some((g) => g.tags.some((t) => selectedTag.kind === 'custom' && t.id === selectedTag.id))
                && !sourceGenres.some((g) => selectedTag.kind === 'genre' && g.id === selectedTag.id) && (
                <MenuItem value={selectedTagValue}>{selectedTagLabel}</MenuItem>
              )}
              {customTagGroups.flatMap((group) => group.tags.map((tag) => (
                <MenuItem key={`custom:${tag.id}`} value={`custom:${tag.id}`}>{`[我的] ${tag.name} (${tag.movieCount})`}</MenuItem>
              )))}
              {sourceGenres.map((genre) => (
                <MenuItem key={`genre:${genre.id}`} value={`genre:${genre.id}`}>{`[同步] ${localizeMetadataText(genre.name)} (${genre.movieCount})`}</MenuItem>
              ))}
            </TextField>
          )}
          <TextField select fullWidth size="small" label="评分" value={rating} onChange={(event) => { applyMenuValue('rating', event.target.value) }}>
            {ratingOptions.map((item) => <MenuItem key={item.value} value={item.value}>{item.label}</MenuItem>)}
          </TextField>
          <TextField select fullWidth size="small" label="资料状态" value={metadataStatus} onChange={(event) => { applyMenuValue('metadata', event.target.value) }}>
            {metadataOptions.map((item) => <MenuItem key={item.value} value={item.value}>{item.label}</MenuItem>)}
          </TextField>
          <TextField select fullWidth size="small" label="图片状态" value={imageStatus} onChange={(event) => { applyMenuValue('image', event.target.value) }}>
            {imageOptions.map((item) => <MenuItem key={item.value} value={item.value}>{item.label}</MenuItem>)}
          </TextField>
          <Tooltip title="显示设置">
            <Button variant="outlined" aria-label="显示设置" title="显示设置" onClick={(event) => { setMobileFilterOpen(false); setDisplayPopoverAnchor(event.currentTarget) }} sx={{ minHeight: 40, minWidth: 40, width: 40, p: 0, borderRadius: 1.25 }}>
              <TuneRoundedIcon/>
            </Button>
          </Tooltip>
        </Stack>
        <Stack direction="row" spacing={1.25} sx={{ px: 2, pt: 1, borderTop: 1, borderColor: 'divider' }}>
          <Button variant="outlined" disabled={activeFilterCount === 0} onClick={() => { clearAllFilters() }} sx={{ minHeight: 42, whiteSpace: 'nowrap' }}>重置全部</Button>
          <Button variant="contained" fullWidth onClick={() => setMobileFilterOpen(false)} sx={{ minHeight: 42 }}>完成</Button>
        </Stack>
      </Drawer>
      {error && <Alert severity="error" sx={{ mb: 1.5 }}>{error}</Alert>}
      {layoutMeasurementNode}
      {loading && items.length === 0 ? <Box sx={{ minHeight: 280, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box> : wallContent}
    </Box>
  }

  return <WorkspacePage listToolbar collapsibleToolbar={collapsibleToolbar} toolbarExtra={inlineBatchBar} toolbarHighlighted={Boolean(inlineBatchBar)} title={title} description={description?.(total)} stats={stats} headerSearch={headerSearch} primaryActions={actionItems} filters={filters} activeFilterCount={activeFilterCount} onClearFilters={clearAllFilters} loading={loading && items.length === 0} error={error}
    layoutMeasurement={displaySettingsReady && !initialLayoutReady
      ? <MovieResultContainer items={[]} display={effectiveDisplay} onPageCapacityChange={updatePageCapacity} measureOnly onPlay={movieActions.playMovie} onOpen={openMovie}/>
      : undefined}>
    {wallContent}
  </WorkspacePage>
}

function readSavedState(key: string): SavedMovieWallState {
  try {
    return JSON.parse(window.sessionStorage.getItem(key) || '{}') as SavedMovieWallState
  } catch {
    return {}
  }
}

function normalizeSearch(value: string) {
  return value.replace(/\u3000/g, ' ').replace(/\s+/g, ' ').trim()
}

function isAiProviderConfigured(ai?: Partial<AiProviderSettings>) {
  return Boolean(ai?.enabled && ai.baseUrl?.trim() && ai.apiKey?.trim() && ai.model?.trim())
}

function isMovieWallShortcutBlocked(event: globalThis.KeyboardEvent) {
  if (document.querySelector('.MuiModal-root, .MuiPopover-root')) return true
  const target = event.target
  if (!(target instanceof HTMLElement)) return false
  if (target.isContentEditable) return true
  const tag = target.tagName.toLowerCase()
  if (tag === 'input' || tag === 'textarea' || tag === 'select') return true
  const role = target.getAttribute('role')
  if (role === 'textbox' || role === 'combobox' || role === 'spinbutton') return true
  return Boolean(target.closest('[contenteditable="true"], input, textarea, select, [role="textbox"], [role="combobox"], [role="spinbutton"]'))
}

