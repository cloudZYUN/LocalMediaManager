import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded'
import BrokenImageRoundedIcon from '@mui/icons-material/BrokenImageRounded'
import DescriptionRoundedIcon from '@mui/icons-material/DescriptionRounded'
import ExpandLessRoundedIcon from '@mui/icons-material/ExpandLessRounded'
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded'
import FavoriteRoundedIcon from '@mui/icons-material/FavoriteRounded'
import FolderOffRoundedIcon from '@mui/icons-material/FolderOffRounded'
import FolderRoundedIcon from '@mui/icons-material/FolderRounded'
import MovieRoundedIcon from '@mui/icons-material/MovieRounded'
import PermMediaRoundedIcon from '@mui/icons-material/PermMediaRounded'
import PlayCircleRoundedIcon from '@mui/icons-material/PlayCircleRounded'
import SearchRoundedIcon from '@mui/icons-material/SearchRounded'
import SettingsRoundedIcon from '@mui/icons-material/SettingsRounded'
import SyncRoundedIcon from '@mui/icons-material/SyncRounded'
import TaskAltRoundedIcon from '@mui/icons-material/TaskAltRounded'
import TuneRoundedIcon from '@mui/icons-material/TuneRounded'
import WarningAmberRoundedIcon from '@mui/icons-material/WarningAmberRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import { Alert, Box, Button, Chip, CircularProgress, Collapse, IconButton, LinearProgress, Paper, Stack, Tooltip, Typography } from '@mui/material'
import { useCallback, useEffect, useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { MediaCard } from '@/components/MediaCard'
import { EmptyState, StatCard, SurfaceSection } from '@/components/ProductComponents'
import { ALL_METADATA_HEALTH_FIELDS, MetadataHealthRulesDialog, resolveMetadataHealthFields } from '@/components/workspace/MetadataHealthRulesDialog'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { bridge, LMM_DATA_CHANGED_EVENT, LMM_DELETION_CHANGED_EVENT } from '@/services/bridge'
import { clientCapabilities, isWebClient } from '@/services/clientPlatform'
import { desktopPlatform } from '@/services/desktopPlatform'
import { playMovie } from '@/services/desktopPlayback'
import { prefetchMovieImageTickets } from '@/services/imageResources'
import { FNOS_AUTH_FALLBACK_HINT, openFnosAppSettings } from '@/services/pathPicker'
import { showToast } from '@/services/toast'
import type { OrphanResourceSummary, DashboardPending, DashboardSummary, MediaItem, SmartOrganizationReport } from '@/types/media'
import type { LocalDockerScrapersStatus, RuntimeStorageInfo } from '@/types/settings'

const ONBOARDING_DISMISSED_KEY = 'lmm.onboarding.dismissed.v1'
const HOME_DASHBOARD_CACHE_KEY = 'lmm.home.dashboard.v1'
let cachedDashboard: DashboardSummary | undefined
let cachedOrganization: SmartOrganizationReport | undefined
let cachedOrganizationLoadedAt = 0
let cachedOrphans: OrphanResourceSummary | undefined

function readCachedDashboard(): DashboardSummary | undefined {
  if (cachedDashboard) return cachedDashboard
  try {
    if (typeof window === 'undefined') return undefined
    const raw = window.sessionStorage.getItem(HOME_DASHBOARD_CACHE_KEY)
    if (!raw) return undefined
    const parsed = JSON.parse(raw) as DashboardSummary
    if (!parsed || typeof parsed !== 'object' || !parsed.metadataHealth) return undefined
    cachedDashboard = parsed
    return parsed
  } catch {
    return undefined
  }
}

function writeCachedDashboard(value: DashboardSummary | undefined) {
  cachedDashboard = value
  try {
    if (typeof window === 'undefined') return
    if (value) {
      window.sessionStorage.setItem(HOME_DASHBOARD_CACHE_KEY, JSON.stringify(value))
    } else {
      window.sessionStorage.removeItem(HOME_DASHBOARD_CACHE_KEY)
    }
  } catch { /* ignore storage quota or privacy errors */ }
}

function formatDateTime(value?: string) {
  if (!value) return '暂无记录'
  if (value === 'pending') return '统计进行中（当前数字为实时口径）'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString()
}

function normalizeDashboard(input: DashboardSummary): DashboardSummary {
  return {
    ...input,
    standardMovieCount: input.standardMovieCount ?? input.metadataHealth.totalMovies,
    localMovieCount: input.localMovieCount ?? 0,
    unassignedMovieCount: input.unassignedMovieCount ?? 0,
    completeMetadataCount: input.completeMetadataCount ?? 0,
    pendingMetadataCount: input.pendingMetadataCount ?? 0,
    unscrapedCount: input.unscrapedCount ?? 0,
    actorCount: input.actorCount ?? 0,
    directorCount: input.directorCount ?? 0,
    tagCount: input.tagCount ?? 0,
    seriesCount: input.seriesCount ?? 0,
    studioCount: input.studioCount ?? 0,
    maintenance: input.maintenance ?? {
      healthyMovies: Math.max(0, input.movieCount - (input.missingFileCount ?? 0)),
      pendingMovies: input.pendingMetadataCount ?? 0,
      unscrapedMovies: input.unscrapedCount ?? 0,
      duplicateMovies: 0,
      missingImages: 0,
      missingNfo: 0,
      cacheProblems: 0,
      invalidResourceRecords: 0,
      unregisteredResources: 0,
    },
    metadataHealth: input.metadataHealth,
    metadataCompletion: input.metadataCompletion ?? {
      pendingCompletion: undefined,
      providerAllFailed: undefined,
      numberAnomalies: undefined,
      offlineRepairable: undefined,
    },
    recentActivity: input.recentActivity ?? [],
    libraries: input.libraries ?? [],
    topTags: input.topTags ?? [],
    topActors: input.topActors ?? [],
    topDirectors: input.topDirectors ?? [],
    topStudios: input.topStudios ?? [],
    topSeries: input.topSeries ?? [],
    recommendations: input.recommendations ?? [],
    recentImports: input.recentImports ?? [],
    recentPlays: input.recentPlays ?? [],
  }
}

const USER_STATE_CHANGE_PATH_RE = /^\/api\/videos\/(?:\d+\/state|batch\/(?:rating|favorite)|\d+\/playback-record)$/
let pendingDashboardRefresh: 'none' | 'user-state' | 'full' = 'none'
let pendingDashboardRefreshSeq = 0

if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  window.addEventListener(LMM_DATA_CHANGED_EVENT, (event: Event) => {
    const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
    if (path.endsWith('/playback-position')) return
    pendingDashboardRefreshSeq += 1
    if (USER_STATE_CHANGE_PATH_RE.test(path)) {
      if (pendingDashboardRefresh === 'none') pendingDashboardRefresh = 'user-state'
    } else {
      pendingDashboardRefresh = 'full'
    }
  })
  window.addEventListener('lmm:user-state-updated', () => {
    pendingDashboardRefreshSeq += 1
    if (pendingDashboardRefresh === 'none') pendingDashboardRefresh = 'user-state'
  })
  window.addEventListener(LMM_DELETION_CHANGED_EVENT, () => {
    pendingDashboardRefreshSeq += 1
    pendingDashboardRefresh = 'full'
  })
}

export default function HomePage() {
  const [orphans, setOrphans] = useState<OrphanResourceSummary | undefined>(() => cachedOrphans)
  const [dashboard, setDashboard] = useState<DashboardSummary | undefined>(() => cachedDashboard ?? readCachedDashboard())
  const [organization, setOrganization] = useState<SmartOrganizationReport | undefined>(() => cachedOrganization)
  const [error, setError] = useState('')
  const setNotice = useCallback((msg: string) => { if (msg) showToast({ message: msg, severity: 'info' }) }, [])
  const [refreshing, setRefreshing] = useState(false)
  const [recommendationsLoading, setRecommendationsLoading] = useState(false)
  const [rulesDialogOpen, setRulesDialogOpen] = useState(false)
  const [savingRules, setSavingRules] = useState(false)
  const [onboardingDismissed, setOnboardingDismissed] = useState(() => {
    try { return typeof window !== 'undefined' && window.localStorage.getItem(ONBOARDING_DISMISSED_KEY) === '1' } catch { return false }
  })
  const [onboardingStorage, setOnboardingStorage] = useState<RuntimeStorageInfo>()
  const [onboardingMediaReady, setOnboardingMediaReady] = useState<boolean>()
  const [authorizingFnos, setAuthorizingFnos] = useState(false)
  const [fnosAuthProgress, setFnosAuthProgress] = useState('')
  const [fnosAuthError, setFnosAuthError] = useState('')
  const [fnosAuthGuidance, setFnosAuthGuidance] = useState('')
  const [dockerStatus, setDockerStatus] = useState<LocalDockerScrapersStatus>()
  const [dockerBannerDismissed, setDockerBannerDismissed] = useState(false)
  const [launchingDocker, setLaunchingDocker] = useState(false)
  const fnosPollRef = useRef<number | undefined>(undefined)
  const dockerPollRef = useRef<number | undefined>(undefined)
  const { isMobile } = useMobileLayout()
  const [mobileOpsOpen, setMobileOpsOpen] = useState(false)
  const navigate = useNavigate()
  const inFlight = useRef<Promise<void> | undefined>(undefined)
  const abortController = useRef<AbortController | undefined>(undefined)
  const organizationInFlight = useRef<Promise<void> | undefined>(undefined)
  const organizationAbortController = useRef<AbortController | undefined>(undefined)
  const recommendationViewport = useRef<HTMLDivElement>(null)
  const organizationLoadedAt = useRef(cachedOrganizationLoadedAt)
  const lastDashboardLoadedAt = useRef(0)
  const [recommendationLimit, setRecommendationLimit] = useState(() => Math.max(1, Math.min(8, Math.floor((Math.max(360, window.innerWidth - 280)) / 184))))
  const disposed = useRef(false)
  const queuedForceRefresh = useRef(false)
  const queuedUserStateOnly = useRef(true)
  const consecutiveFailures = useRef(0)
  const cooldownUntil = useRef(0)
  const dashboardView = dashboard ? normalizeDashboard(dashboard) : undefined
  const recommendations = dashboardView?.recommendations ?? []

  const load = useCallback(async (showLoading = false, forceRefresh = false, userStateOnly = false, refreshOrganization = false, preferFast = false) => {
    if (disposed.current) return
    if (abortController.current?.signal.aborted) {
      inFlight.current = undefined
      abortController.current = undefined
    }
    if (inFlight.current) {
      if (forceRefresh) {
        queuedForceRefresh.current = true
        queuedUserStateOnly.current = queuedUserStateOnly.current && userStateOnly
      }
      return inFlight.current
    }
    if (!forceRefresh && Date.now() < cooldownUntil.current) return
    if (showLoading) {
      writeCachedDashboard(undefined)
      setDashboard(undefined)
    }
    setRefreshing(true)
    const controller = new AbortController()
    abortController.current = controller
    const refreshSeqAtStart = pendingDashboardRefreshSeq
    const run = (async () => {
      const retryDelays = [0, 750, 2000, 5000]
      let failure: unknown
      for (const delay of retryDelays) {
        if (delay) await new Promise(resolve => window.setTimeout(resolve, delay))
        if (disposed.current) return
        try {
          const value = await bridge.dashboard(forceRefresh, controller.signal, userStateOnly, preferFast)
          if (isDashboardPending(value)) {
            failure = new Error(value.message)
            continue
          }
          if (disposed.current) return
          if (!preferFast && pendingDashboardRefreshSeq === refreshSeqAtStart && (!userStateOnly || pendingDashboardRefresh === 'user-state')) {
            pendingDashboardRefresh = 'none'
          }
          if (value.recommendations?.length) void prefetchMovieImageTickets(value.recommendations.map(item => item.item.dataId))
          lastDashboardLoadedAt.current = Date.now()
          writeCachedDashboard(value)
          setDashboard(value)
          if ((!userStateOnly || organizationLoadedAt.current === 0) && !organizationInFlight.current && (refreshOrganization || Date.now() - organizationLoadedAt.current >= 60_000)) {
            const organizationController = new AbortController()
            organizationAbortController.current = organizationController
            const organizationRun = bridge.smartOrganization(undefined, 1, organizationController.signal, refreshOrganization).then(result => {
              if (!disposed.current) {
                organizationLoadedAt.current = Date.now()
                cachedOrganization = result
                cachedOrganizationLoadedAt = organizationLoadedAt.current
                setOrganization(result)
              }
            }).catch(() => {
              if (!disposed.current) setOrganization(undefined)
            }).finally(() => {
              if (organizationInFlight.current === organizationRun) organizationInFlight.current = undefined
              if (organizationAbortController.current === organizationController) organizationAbortController.current = undefined
            })
            organizationInFlight.current = organizationRun
          }
          consecutiveFailures.current = 0
          cooldownUntil.current = 0
          setError('')
          return
        } catch (reason) {
          if (controller.signal.aborted || disposed.current) return
          failure = reason
        }
      }
      if (disposed.current || controller.signal.aborted) return
      consecutiveFailures.current += 1
      cooldownUntil.current = Date.now() + Math.min(60_000, 2_000 * 2 ** Math.min(consecutiveFailures.current - 1, 5))
      setError(failure instanceof Error ? failure.message : String(failure))
    })()
    inFlight.current = run
    try {
      await run
    } finally {
      const isCurrent = inFlight.current === run
      if (isCurrent) inFlight.current = undefined
      if (abortController.current === controller) abortController.current = undefined
      if (isCurrent) setRefreshing(false)
      if (isCurrent && !disposed.current && queuedForceRefresh.current) {
        queuedForceRefresh.current = false
        const onlyUserState = queuedUserStateOnly.current
        queuedUserStateOnly.current = true
        window.setTimeout(() => void load(false, true, onlyUserState), 0)
      }
    }
  }, [])

  useEffect(() => {
    disposed.current = false
    // Reuse the client SWR cache / persisted server snapshot for instant first paint,
    // then refresh silently without forcing a full-library health invalidation.
    const pending = pendingDashboardRefresh
    const hasInitialCache = Boolean(cachedDashboard ?? readCachedDashboard())
    if (!hasInitialCache) {
      void load(false, false, false, false, true).then(() => {
        if (!disposed.current) void load(false, false, pending === 'user-state', false, false)
      })
    } else if (pending === 'full') {
      organizationLoadedAt.current = 0
      void load(false, false, false, false)
    } else if (pending === 'user-state') {
      void load(false, false, true, false)
    } else if (Date.now() - lastDashboardLoadedAt.current >= 5_000) {
      void load(false, false, false, false)
    }
    const refreshWhenVisible = () => { if (document.visibilityState === 'visible' && Date.now() - lastDashboardLoadedAt.current >= 15_000) void load() }
    const refreshAfterChange = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (path.endsWith('/playback-position')) return
      const onlyUserState = USER_STATE_CHANGE_PATH_RE.test(path)
      if (onlyUserState) {
        if (document.visibilityState === 'visible') void load(false, false, true)
        return
      }
      organizationAbortController.current?.abort()
      organizationAbortController.current = undefined
      organizationInFlight.current = undefined
      organizationLoadedAt.current = 0
      if (document.visibilityState === 'visible') void load(false, false, false, false)
    }
    window.addEventListener('focus', refreshWhenVisible)
    window.addEventListener(LMM_DATA_CHANGED_EVENT, refreshAfterChange)
    document.addEventListener('visibilitychange', refreshWhenVisible)
    const poll = window.setInterval(refreshWhenVisible, 30_000)
    return () => {
      disposed.current = true
      abortController.current?.abort()
      abortController.current = undefined
      inFlight.current = undefined
      organizationAbortController.current?.abort()
      organizationAbortController.current = undefined
      organizationInFlight.current = undefined
      window.removeEventListener('focus', refreshWhenVisible)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, refreshAfterChange)
      document.removeEventListener('visibilitychange', refreshWhenVisible)
      window.clearInterval(poll)
    }
  }, [load])

  useEffect(() => {
    let active = true
    const update = () => {
      void bridge.orphanSummary().then(value => {
        if (!active) return
        cachedOrphans = value
        setOrphans(value)
      }).catch(() => undefined)
    }
    const deletion = () => { update(); void load(false, true) }
    const timer = window.setTimeout(update, 200)
    window.addEventListener(LMM_DELETION_CHANGED_EVENT, deletion)
    return () => { active = false; window.clearTimeout(timer); window.removeEventListener(LMM_DELETION_CHANGED_EVENT, deletion) }
  }, [load])

  useEffect(() => {
    const viewport = recommendationViewport.current
    if (!viewport) return
    const updateLimit = () => {
      const gap = window.innerWidth >= 900 ? 12 : 10
      const minCardWidth = window.innerWidth < 600 ? 150 : 170
      const limit = Math.max(1, Math.floor((viewport.clientWidth + gap) / (minCardWidth + gap)))
      setRecommendationLimit(current => current === limit ? current : limit)
    }
    const observer = new ResizeObserver(updateLimit)
    observer.observe(viewport)
    updateLimit()
    return () => observer.disconnect()
  }, [recommendations.length])

  const play = useCallback((item: MediaItem) => {
    void playMovie(item.dataId, undefined, undefined, { code: item.code, title: item.title })
      .then(() => setNotice(`正在打开：${item.code}`))
      .catch((reason: Error) => setNotice(reason.message))
  }, [])
  const openRecommendation = useCallback((item: MediaItem) => {
    navigate(`/movies/${item.dataId}`)
  }, [navigate])
  const rateRecommendation = useCallback((item: MediaItem, value: number | null) => {
    setDashboard(current => {
      if (!current) return current
      const next = {
        ...current,
        recommendations: current.recommendations.map(rec => rec.item.dataId === item.dataId
          ? { ...rec, item: { ...rec.item, grade: value ?? 0, favorite: value !== null && value >= 1 } }
          : rec),
      }
      writeCachedDashboard(next)
      return next
    })
    void bridge.setUserState(item.dataId, value === null ? { clearRating: true } : { rating: value })
      .then(() => {
        window.dispatchEvent(new CustomEvent('lmm:user-state-updated', { detail: { movieId: item.dataId, rating: value ?? 0 } }))
        setNotice(value === null ? '已清除收藏评分并取消收藏' : `已评 ${value} 星并加入「我的收藏」`)
      })
      .catch((reason: Error) => {
        setNotice(reason.message)
        void load(false, true, true)
      })
  }, [load])
  const swapRecommendations = useCallback(async () => {
    if (recommendationsLoading) return
    setRecommendationsLoading(true)
    try {
      const excludeIds = recommendations.map(rec => rec.item.dataId)
      const next = await bridge.personalRecommendations(12, excludeIds)
      if (next.length) void prefetchMovieImageTickets(next.map(rec => rec.item.dataId))
      setDashboard(current => {
        if (!current) return current
        const updated = { ...current, recommendations: next }
        writeCachedDashboard(updated)
        return updated
      })
    } catch (reason) {
      setNotice((reason as Error).message)
    } finally {
      setRecommendationsLoading(false)
    }
  }, [recommendations, recommendationsLoading])
  const dismissRecommendation = useCallback(async (movieId: number) => {
    const remainingIds = recommendations.filter(rec => rec.item.dataId !== movieId).map(rec => rec.item.dataId)
    setDashboard(current => {
      if (!current) return current
      const updated = {
        ...current,
        recommendations: current.recommendations.filter(rec => rec.item.dataId !== movieId),
      }
      writeCachedDashboard(updated)
      return updated
    })
    try {
      await bridge.dismissRecommendation(movieId)
      setNotice('已标记不感兴趣，后续将减少此类推荐')
      const fresh = await bridge.personalRecommendations(12, remainingIds)
      if (fresh.length) {
        void prefetchMovieImageTickets(fresh.map(rec => rec.item.dataId))
        setDashboard(current => {
          if (!current) return current
          const existing = current.recommendations.filter(rec => rec.item.dataId !== movieId)
          const haveIds = new Set(existing.map(rec => rec.item.dataId))
          const merged = [...existing, ...fresh.filter(rec => rec.item.dataId !== movieId && !haveIds.has(rec.item.dataId))].slice(0, 12)
          const updated = { ...current, recommendations: merged }
          writeCachedDashboard(updated)
          return updated
        })
      }
    } catch (reason) {
      setNotice((reason as Error).message)
    }
  }, [recommendations])
  const organizationCount = (key: 'duplicates' | 'missing-media' | 'metadata' | 'images' | 'tasks') => organization ? (organization.categories.find(item => item.key === key)?.count ?? 0) : '—'
  const mobileRecommendations = recommendations.slice(0, 6)
  const recommendationWall = recommendations.length
    ? (isMobile
      ? <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(3, minmax(0, 1fr))', sm: 'repeat(4, minmax(0, 1fr))' }, gap: 0.75, '& > *': { minWidth: 0 } }}>
        {mobileRecommendations.map((recommendation) => <Box key={recommendation.item.dataId} sx={{ position: 'relative' }}>
          <IconButton
            size="small"
            aria-label="不感兴趣"
            onClick={(event) => { event.stopPropagation(); void dismissRecommendation(recommendation.item.dataId) }}
            sx={{
              position: 'absolute',
              top: 4,
              right: 4,
              zIndex: 3,
              width: 20,
              height: 20,
              bgcolor: 'rgba(15, 18, 25, 0.7)',
              color: '#fff',
              '&:hover': { bgcolor: 'rgba(15, 18, 25, 0.9)' },
            }}
          >
            <CloseRoundedIcon sx={{ fontSize: 13 }}/>
          </IconButton>
          <MediaCard item={recommendation.item} onPlay={play} onOpen={openRecommendation} onRatingClick={rateRecommendation}/>
          <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block', mt: .2, px: .15, fontSize: '0.64rem' }}>{recommendation.reasons.length > 1 ? recommendation.reasons.slice(1).join(' · ') : recommendation.reasons[0] ?? ''}</Typography>
        </Box>)}
      </Box>
      : <Box ref={recommendationViewport} sx={{ display: 'grid', gridTemplateColumns: `repeat(${Math.min(recommendations.length, recommendationLimit)}, minmax(0, 1fr))`, gap: { xs: 1.25, md: 1.5 }, overflow: 'hidden', pb: .5, '& > *': { minWidth: 0 } }}>{recommendations.slice(0, recommendationLimit).map((recommendation) => <Box key={recommendation.item.dataId} sx={{ position: 'relative' }}>
        <Tooltip title="不感兴趣">
          <IconButton
            size="small"
            aria-label="不感兴趣"
            onClick={(event) => { event.stopPropagation(); void dismissRecommendation(recommendation.item.dataId) }}
            sx={{
              position: 'absolute',
              top: 6,
              right: 6,
              zIndex: 3,
              width: 26,
              height: 26,
              bgcolor: 'rgba(15, 18, 25, 0.62)',
              color: '#fff',
              '&:hover': { bgcolor: 'rgba(15, 18, 25, 0.88)' },
            }}
          >
            <CloseRoundedIcon sx={{ fontSize: 16 }}/>
          </IconButton>
        </Tooltip>
        <MediaCard item={recommendation.item} onPlay={play} onOpen={openRecommendation} onRatingClick={rateRecommendation}/>
        <Tooltip title={recommendation.reasons.join('；')}><Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block', mt: .5, px: .25 }}>{recommendation.reasons.length > 1 ? recommendation.reasons.slice(1).join(' · ') : recommendation.reasons[0] ?? ''}</Typography></Tooltip>
      </Box>)}</Box>)
    : <EmptyState title="暂无可能喜欢" description="收藏、正向评分或播放记录出现后，会按已有影片资料生成本地推荐。"/>

  const showOnboarding = Boolean(
    dashboardView
    && dashboardView.libraries.length === 0
    && dashboardView.movieCount === 0
    && !onboardingDismissed,
  )
  useEffect(() => {
    if (!showOnboarding || !isWebClient()) return
    let active = true
    void Promise.all([
      bridge.runtimeStorage().catch(() => undefined),
      bridge.mediaDirectories('/media-roots').then(listing => listing.available && listing.directories.length > 0).catch(() => false),
    ]).then(([storage, hasMedia]) => {
      if (!active) return
      setOnboardingStorage(storage)
      setOnboardingMediaReady(hasMedia)
    })
    return () => { active = false }
  }, [showOnboarding])
  useEffect(() => {
    if (!clientCapabilities().canManageLocalDockerScrapers) return
    let active = true
    void desktopPlatform.getLocalDockerScrapersStatus()
      .then(status => { if (active) setDockerStatus(status) })
      .catch(() => undefined)
    return () => { active = false }
  }, [])
  useEffect(() => () => {
    if (fnosPollRef.current !== undefined) window.clearInterval(fnosPollRef.current)
    if (dockerPollRef.current !== undefined) window.clearInterval(dockerPollRef.current)
  }, [])
  const stopFnosPoll = () => {
    if (fnosPollRef.current !== undefined) {
      window.clearInterval(fnosPollRef.current)
      fnosPollRef.current = undefined
    }
  }
  const refreshFnosMediaReady = async () => {
    try {
      const listing = await bridge.mediaDirectories('/media-roots')
      if (listing.available && listing.directories.length > 0) {
        setOnboardingMediaReady(true)
        setFnosAuthError('')
        setFnosAuthGuidance('')
        setNotice('已检测到授权媒体目录，可以继续创建媒体库。')
      } else {
        setFnosAuthError('尚未检测到已授权的媒体目录，请先在飞牛「应用设置 → 可访问的文件」中添加并保存后再刷新。')
      }
    } catch (reason) {
      setFnosAuthError(reason instanceof Error ? reason.message : String(reason))
    }
  }
  const handleFnosQuickAuthorize = async () => {
    if (authorizingFnos) return
    setAuthorizingFnos(true)
    setFnosAuthError('')
    setFnosAuthGuidance('')
    setFnosAuthProgress('正在打开飞牛「应用设置」…')
    stopFnosPoll()
    try {
      await openFnosAppSettings()
      if (disposed.current) return
      setFnosAuthProgress('')
      setFnosAuthGuidance('已打开飞牛「应用设置」，请切换到「可访问的文件」添加或勾选媒体根目录并点击保存；系统约 10～15 秒自动挂载，检测到目录后会自动进入下一步（也可点「刷新检测」）。')
      let ticks = 0
      let inFlight = false
      fnosPollRef.current = window.setInterval(() => {
        if (inFlight) return
        ticks += 1
        if (ticks > 20) {
          stopFnosPoll()
          return
        }
        inFlight = true
        void bridge.mediaDirectories('/media-roots')
          .then(listing => {
            if (disposed.current) return
            if (!(listing.available && listing.directories.length > 0)) return
            stopFnosPoll()
            setOnboardingMediaReady(true)
            setFnosAuthGuidance('')
            setNotice('已检测到授权媒体目录，可以继续创建媒体库。')
          })
          .catch(() => undefined)
          .finally(() => { inFlight = false })
      }, 3_000)
    } catch (reason) {
      setFnosAuthProgress('')
      setFnosAuthError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setAuthorizingFnos(false)
    }
  }
  const stopDockerPoll = () => {
    if (dockerPollRef.current !== undefined) {
      window.clearInterval(dockerPollRef.current)
      dockerPollRef.current = undefined
    }
  }
  const launchDockerDesktop = async () => {
    if (launchingDocker) return
    setLaunchingDocker(true)
    try {
      await desktopPlatform.launchDockerDesktop()
      if (disposed.current) return
      stopDockerPoll()
      let ticks = 0
      let inFlight = false
      dockerPollRef.current = window.setInterval(() => {
        if (inFlight) return
        ticks += 1
        if (ticks > 30) {
          stopDockerPoll()
          setLaunchingDocker(false)
          return
        }
        inFlight = true
        void desktopPlatform.getLocalDockerScrapersStatus()
          .then(status => {
            if (disposed.current) return
            setDockerStatus(status)
            if (status.dockerRunning) {
              stopDockerPoll()
              setLaunchingDocker(false)
              setNotice('Docker Desktop 已就绪。')
            }
          })
          .catch(() => undefined)
          .finally(() => { inFlight = false })
      }, 3_000)
    } catch (reason) {
      setLaunchingDocker(false)
      setNotice(reason instanceof Error ? reason.message : String(reason))
    }
  }
  const dismissOnboarding = () => {
    setOnboardingDismissed(true)
    try { window.localStorage.setItem(ONBOARDING_DISMISSED_KEY, '1') } catch { /* ignore */ }
  }
  const needFnosQuickAuth = Boolean(isWebClient() && onboardingStorage?.fnosManaged && onboardingMediaReady === false)
  const onboardingCard = showOnboarding ? (
    <SurfaceSection
      title="欢迎使用 Local Media Manager · 4 步快速上手"
      description="检测到当前还没有任何媒体库，按顺序完成以下几步即可开始管理影片。"
      action={<Button size="small" variant="text" onClick={dismissOnboarding}>暂时隐藏</Button>}
    >
      {needFnosQuickAuth && (
        <Alert
          severity="info"
          variant="outlined"
          sx={{ mb: 1.5, borderColor: 'primary.main', bgcolor: 'action.hover', alignItems: 'center' }}
          action={
            <Button size="small" variant="contained" disabled={authorizingFnos} startIcon={<FolderRoundedIcon/>} onClick={() => void handleFnosQuickAuthorize()}>
              {authorizingFnos ? '打开应用设置中…' : '立即授权媒体目录'}
            </Button>
          }
        >
          第一步请先授权 NAS 媒体根目录：在飞牛「应用设置 → 可访问的文件」中添加或勾选顶层媒体文件夹并点击保存（约 10～15 秒自动挂载），再完成以下配置与建库扫描。
        </Alert>
      )}
      <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: 'repeat(2, minmax(0, 1fr))', lg: 'repeat(4, minmax(0, 1fr))' }, gap: 1.25 }}>
        <Paper variant="outlined" sx={{ p: 1.5, borderRadius: 2, display: 'flex', flexDirection: 'column', gap: 1 }}>
          <Typography variant="overline" color="primary.main" sx={{ fontWeight: 850, lineHeight: 1.2 }}>步骤 1 · 媒体资源目录</Typography>
          <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>设置同步图片与 NFO 存储目录</Typography>
          <Typography variant="body2" color="text.secondary" sx={{ flex: 1 }}>
            仅用于存储同步下载的海报、缩略图、背景图、截图、GIF 与 NFO，不会移动或修改你的电影原文件；建议提前设好独立文件夹，卸载或迁移更安心。
          </Typography>
          <Button size="small" variant="outlined" startIcon={<PermMediaRoundedIcon/>} onClick={() => navigate('/settings?section=mediaStorage')} sx={{ alignSelf: 'flex-start' }}>
            前往媒体资源设置
          </Button>
        </Paper>
        <Paper variant="outlined" sx={{ p: 1.5, borderRadius: 2, display: 'flex', flexDirection: 'column', gap: 1 }}>
          <Typography variant="overline" color="primary.main" sx={{ fontWeight: 850, lineHeight: 1.2 }}>步骤 2 · 网络与同步</Typography>
          <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>配置代理与同步服务</Typography>
          <Typography variant="body2" color="text.secondary" sx={{ flex: 1 }}>
            标准番号在线同步与外部图片下载需要可用网络代理，或直接一键部署 Amane / MetaTube 同步服务（仅整理本地视频可跳过）。
          </Typography>
          <Button size="small" variant="outlined" startIcon={<SettingsRoundedIcon/>} onClick={() => navigate('/settings?section=plugins')} sx={{ alignSelf: 'flex-start' }}>
            前往插件与网络
          </Button>
        </Paper>
        <Paper variant="outlined" sx={{ p: 1.5, borderRadius: 2, display: 'flex', flexDirection: 'column', gap: 1, ...(needFnosQuickAuth ? { borderColor: 'primary.main', boxShadow: 1 } : {}) }}>
          <Typography variant="overline" color="primary.main" sx={{ fontWeight: 850, lineHeight: 1.2 }}>步骤 3 · {needFnosQuickAuth ? '授权并建库' : '新建媒体库'}</Typography>
          <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>{needFnosQuickAuth ? '应用内一键授权媒体目录' : '选择视频目录并选型'}</Typography>
          <Typography variant="body2" color="text.secondary" sx={{ flex: 1 }}>
            {needFnosQuickAuth
              ? '尚未检测到已挂载的媒体目录。点击下方按钮打开飞牛「应用设置 → 可访问的文件」，添加或勾选你的顶层媒体文件夹并点击保存，约 10～15 秒自动同步挂载（无需手动重启应用），检测到目录后会自动进入下一步，也可点「刷新检测」。'
              : '在媒体库页添加文件夹，并按内容选择「标准（识别番号同步）」「只读资料库（Emby/MDCX）」「普通（单文件）」或「文件夹（按合集浏览）」。'}
          </Typography>
          {authorizingFnos && (
            <Stack spacing={0.5}>
              <LinearProgress/>
              <Typography variant="caption" color="primary.main">{fnosAuthProgress || '正在打开应用设置…'}</Typography>
            </Stack>
          )}
          {fnosAuthGuidance && (
            <Alert severity="info" onClose={() => setFnosAuthGuidance('')}>
              <Typography variant="body2">{fnosAuthGuidance}</Typography>
            </Alert>
          )}
          {fnosAuthError && (
            <Alert severity="warning">
              <Typography variant="body2">{fnosAuthError}</Typography>
              {!fnosAuthError.includes('应用中心') && (
                <Typography variant="caption" sx={{ display: 'block', mt: 0.5 }}>{FNOS_AUTH_FALLBACK_HINT}</Typography>
              )}
            </Alert>
          )}
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
            {needFnosQuickAuth && (
              <>
                <Button size="small" variant="contained" disabled={authorizingFnos} startIcon={<FolderRoundedIcon/>} onClick={() => void handleFnosQuickAuthorize()}>
                  {authorizingFnos ? '打开应用设置中…' : '授权媒体目录'}
                </Button>
                <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} onClick={() => void refreshFnosMediaReady()}>
                  刷新检测
                </Button>
              </>
            )}
            <Button size="small" variant={needFnosQuickAuth ? 'outlined' : 'contained'} startIcon={<FolderRoundedIcon/>} onClick={() => navigate('/libraries')}>
              创建媒体库
            </Button>
          </Stack>
        </Paper>
        <Paper variant="outlined" sx={{ p: 1.5, borderRadius: 2, display: 'flex', flexDirection: 'column', gap: 1 }}>
          <Typography variant="overline" color="primary.main" sx={{ fontWeight: 850, lineHeight: 1.2 }}>步骤 4 · 扫描入库</Typography>
          <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>一键导入全部影片</Typography>
          <Typography variant="body2" color="text.secondary" sx={{ flex: 1 }}>
            创建完成后在媒体库页顶部点击「增量扫描」或「全量扫描」，可在任务中心查看导入与同步进度。
          </Typography>
          <Button size="small" variant="outlined" startIcon={<SyncRoundedIcon/>} onClick={() => navigate('/libraries')} sx={{ alignSelf: 'flex-start' }}>
            前往媒体库扫描
          </Button>
        </Paper>
      </Box>
    </SurfaceSection>
  ) : null

  const retryDashboard = () => { void load(false, true, false, true) }

  const enabledRuleFields = resolveMetadataHealthFields(dashboardView?.metadataHealth.enabledFields, dashboardView?.metadataHealth.fields)
  const saveHealthRules = async (nextFields: string[]) => {
    setSavingRules(true)
    try {
      await bridge.saveMetadataHealthRules(nextFields)
      setRulesDialogOpen(false)
      await load(false, true, false, true)
      setNotice(`已更新资料完整性检查项（${nextFields.length}/${ALL_METADATA_HEALTH_FIELDS.length}）`)
    } catch (reason) {
      setNotice(reason instanceof Error ? reason.message : '保存检查项失败。')
    } finally {
      setSavingRules(false)
    }
  }
  const metadataRulesDialog = dashboardView ? (
    <MetadataHealthRulesDialog
      open={rulesDialogOpen}
      enabledFields={enabledRuleFields}
      fields={dashboardView.metadataHealth.fields}
      mode="immediate"
      busy={savingRules}
      onClose={() => setRulesDialogOpen(false)}
      onApply={saveHealthRules}
    />
  ) : null
  const showDockerBanner = Boolean(
    dockerStatus
    && dockerStatus.composeExists
    && dockerStatus.dockerInstalled
    && !dockerStatus.dockerRunning
    && !dockerBannerDismissed,
  )
  const dockerBanner = showDockerBanner ? (
    <Alert
      severity="warning"
      sx={{ mb: 1.5 }}
      onClose={() => setDockerBannerDismissed(true)}
      action={
        <Button color="inherit" size="small" disabled={launchingDocker} onClick={() => void launchDockerDesktop()}>
          {launchingDocker ? '正在启动…' : '一键启动 Docker'}
        </Button>
      }
    >
      检测到本机 Docker 刮削服务（Amane / MetaTube）尚未就绪：Docker Desktop 当前未启动，在线同步/刮削将无法连接。
    </Alert>
  ) : null

  if (isMobile) {
    const issueNum = (key: 'duplicates' | 'missing-media' | 'metadata' | 'images' | 'tasks') => organization?.categories.find(item => item.key === key)?.count ?? 0
    const attentionTotal = organization ? issueNum('duplicates') + issueNum('missing-media') + issueNum('metadata') + issueNum('images') + issueNum('tasks') : undefined
    return <Box sx={{ minWidth: 0 }}>
      {error && <Alert severity="error" sx={{ mb: 1.5 }} action={<Button color="inherit" size="small" onClick={retryDashboard} disabled={refreshing}>{refreshing ? '重试中…' : '重新加载'}</Button>}>Dashboard 读取失败：{error}</Alert>}
      {dockerBanner}
      {!dashboardView && !error ? <Box sx={{ minHeight: 320, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box> : dashboardView && <Stack spacing={1}>
        {onboardingCard}
        <Paper variant="outlined" sx={{ px: 1.1, py: 0.8, borderRadius: 2 }}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
            <Box sx={{ minWidth: 0 }}>
              <Typography variant="h6" sx={{ fontWeight: 800, lineHeight: 1.2 }}>媒体库总览</Typography>
              <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>
                {`已同步 ${dashboardView.completeMetadataCount} / ${dashboardView.standardMovieCount} 部`}
              </Typography>
            </Box>
            <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', flexShrink: 0 }}>
              <IconButton size="small" aria-label="刷新统计" disabled={refreshing} onClick={() => void load(false, true, false, true)}>
                {refreshing ? <CircularProgress size={16}/> : <RefreshRoundedIcon fontSize="small"/>}
              </IconButton>
              <Button size="small" variant="outlined" startIcon={<MovieRoundedIcon/>} onClick={() => navigate('/media')} sx={{ whiteSpace: 'nowrap' }}>影片墙</Button>
            </Stack>
          </Stack>
        </Paper>
        <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(4, minmax(0, 1fr))', gap: 0.6 }}>
          <Box onClick={() => navigate('/media')} sx={{ cursor: 'pointer' }}><StatCard dense label="全部影片" value={dashboardView.movieCount} icon={<MovieRoundedIcon fontSize="small"/>}/></Box>
          <Box onClick={() => navigate('/favorites')} sx={{ cursor: 'pointer' }}><StatCard dense label="收藏" value={dashboardView.favoriteCount} icon={<FavoriteRoundedIcon fontSize="small"/>} tone="error.main"/></Box>
          <Box onClick={() => navigate('/history')} sx={{ cursor: 'pointer' }}><StatCard dense label="播放过" value={dashboardView.playedCount} icon={<PlayCircleRoundedIcon fontSize="small"/>} tone="success.main"/></Box>
          <Box onClick={() => navigate('/tasks')} sx={{ cursor: 'pointer' }}><StatCard dense label="活动任务" value={dashboardView.activeTaskCount} icon={<SyncRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
        </Box>
        <SurfaceSection title="可能喜欢" description="本地智能推荐" action={<Stack direction="row" spacing={0.5}>
          <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={recommendationsLoading} onClick={() => void swapRecommendations()}>{recommendationsLoading ? '加载中…' : '换一批'}</Button>
        </Stack>}>
          {recommendationWall}
        </SurfaceSection>
        <Paper variant="outlined" sx={{ borderRadius: 2, overflow: 'hidden' }}>
          <Stack
            component="button"
            type="button"
            direction="row"
            onClick={() => setMobileOpsOpen(value => !value)}
            sx={{
              appearance: 'none', border: 0, bgcolor: 'transparent', width: '100%', textAlign: 'left',
              px: 1.1, py: 0.9, alignItems: 'center', justifyContent: 'space-between', gap: 1, cursor: 'pointer', color: 'inherit', font: 'inherit',
            }}
          >
            <Box sx={{ minWidth: 0 }}>
              <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>资料状态与问题处理</Typography>
              <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>
                {`缺资料 ${dashboardView.pendingMetadataCount + dashboardView.unscrapedCount} 部${attentionTotal !== undefined ? ` · 待处理项 ${attentionTotal}` : ''}`}
              </Typography>
            </Box>
            <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', flexShrink: 0 }}>
              {attentionTotal !== undefined && attentionTotal > 0 && <Chip size="small" color="warning" label={`${attentionTotal} 项待处理`}/>}
              {mobileOpsOpen ? <ExpandLessRoundedIcon/> : <ExpandMoreRoundedIcon/>}
            </Stack>
          </Stack>
          <Collapse in={mobileOpsOpen}>
            <Stack spacing={1} sx={{ px: 1.1, pb: 1.1 }}>
              <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                <Typography variant="caption" color="text.secondary">点击下方指标查看对应列表</Typography>
                <Tooltip title={`检测项 ${enabledRuleFields.length}/${ALL_METADATA_HEALTH_FIELDS.length}`}>
                  <IconButton
                    size="small"
                    aria-label={`检测项 ${enabledRuleFields.length}/${ALL_METADATA_HEALTH_FIELDS.length}`}
                    onClick={() => setRulesDialogOpen(true)}
                    sx={{ color: 'text.secondary', p: 0.45 }}
                  >
                    <TuneRoundedIcon sx={{ fontSize: 16 }} />
                  </IconButton>
                </Tooltip>
              </Stack>
              <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(3, minmax(0, 1fr))', gap: 0.6 }}>
                <Box onClick={() => navigate('/media?health=complete')} sx={{ cursor: 'pointer' }}><StatCard dense label="已同步" value={dashboardView.completeMetadataCount} icon={<TaskAltRoundedIcon fontSize="small"/>} tone="success.main"/></Box>
                <Box onClick={() => navigate('/media?health=incomplete')} sx={{ cursor: 'pointer' }}><StatCard dense label="缺少信息" value={dashboardView.pendingMetadataCount} icon={<WarningAmberRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
                <Box onClick={() => navigate('/media?health=unscraped')} sx={{ cursor: 'pointer' }}><StatCard dense label="未同步" value={dashboardView.unscrapedCount} icon={<SyncRoundedIcon fontSize="small"/>} tone="error.main"/></Box>
                <Box onClick={() => navigate('/smart-organization?category=duplicates')} sx={{ cursor: 'pointer' }}><StatCard dense label="重复影片" value={organizationCount('duplicates')} icon={<ContentCopyRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
                <Box onClick={() => navigate('/tasks?status=attention')} sx={{ cursor: 'pointer' }}><StatCard dense label="失败任务" value={organizationCount('tasks')} icon={<SyncRoundedIcon fontSize="small"/>} tone="error.main"/></Box>
                <Box onClick={() => navigate('/smart-organization?category=orphans')} sx={{ cursor: 'pointer' }}><StatCard dense label="孤立资源" value={!orphans || orphans.status === 'Never' ? '待扫描' : (orphans.confirmed + orphans.possible + orphans.unknown)} icon={<WarningAmberRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
                <Box onClick={() => navigate('/smart-organization?category=missing-media')} sx={{ cursor: 'pointer' }}><StatCard dense label="缺失文件" value={organizationCount('missing-media')} icon={<FolderOffRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
                <Box onClick={() => navigate('/smart-organization?category=metadata')} sx={{ cursor: 'pointer' }}><StatCard dense label="资料不完整" value={organizationCount('metadata')} icon={<DescriptionRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
                <Box onClick={() => navigate('/smart-organization?category=images')} sx={{ cursor: 'pointer' }}><StatCard dense label="图片异常" value={organizationCount('images')} icon={<BrokenImageRoundedIcon fontSize="small"/>} tone="warning.main"/></Box>
              </Box>
            </Stack>
          </Collapse>
        </Paper>
      </Stack>}
      {metadataRulesDialog}
    </Box>
  }

  return <Box>
    {error && <Alert severity="error" action={<Button color="inherit" size="small" onClick={retryDashboard} disabled={refreshing}>{refreshing ? '重试中…' : '重新加载'}</Button>}>Dashboard 读取失败：{error}</Alert>}
    {dockerBanner}
    {!dashboardView && !error ? <Box sx={{ minHeight: 360, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box> : dashboardView && <Stack spacing={2.5}>
      {onboardingCard}
      <Paper variant="outlined" sx={{ p: { xs: 2, md: 2.75 }, borderRadius: 3 }}>
        <Stack direction={{ xs: 'column', md: 'row' }} spacing={2} sx={{ alignItems: { xs: 'stretch', md: 'center' }, justifyContent: 'space-between' }}>
          <Box>
            <Typography variant="overline" color="primary.main" sx={{ fontWeight: 850 }}>总览</Typography>
            <Typography variant="h4" sx={{ fontWeight: 900, fontSize: { xs: '1.5rem', md: '2.125rem' } }}>媒体库总览</Typography>
            <Typography color="text.secondary" sx={{ mt: .75 }}>集中查看影片、资料状态与需要处理的问题。</Typography>
          </Box>
          <Stack direction="row" useFlexGap spacing={1} sx={{ flexWrap: 'wrap' }}>
            <Stack direction="row" spacing={.5} sx={{ alignItems: 'center' }}>
              <Typography variant="caption" color="text.secondary">最后统计 {formatDateTime(dashboardView.metadataHealth.analyzedAt)}</Typography>
              <Tooltip title="刷新统计"><span><IconButton size="small" aria-label="刷新统计" disabled={refreshing} onClick={() => void load(false, true, false, true)}>{refreshing ? <CircularProgress size={18}/> : <RefreshRoundedIcon/>}</IconButton></span></Tooltip>
            </Stack>
            <Button variant="outlined" startIcon={<MovieRoundedIcon/>} onClick={() => navigate('/media')}>影片墙</Button>
            <Button variant="outlined" startIcon={<SearchRoundedIcon/>} onClick={() => navigate('/search')}>搜索</Button>
          </Stack>
        </Stack>
      </Paper>
      <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', lg: 'repeat(2,minmax(0,1fr))' }, gridTemplateAreas: { xs: '"core" "need" "materials" "data"', lg: '"core need" "materials data"' }, gap: { xs: 2, xl: 2.5 }, alignItems: 'stretch' }}>
      <Box sx={{ gridArea: 'core', height: '100%', '& > .MuiPaper-root': { height: '100%' } }}><SurfaceSection title="核心总览" description="媒体库与个人使用情况">
      <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(2,minmax(0,1fr))', sm: 'repeat(4,minmax(0,1fr))', lg: 'repeat(2,minmax(0,1fr))', xl: 'repeat(4,minmax(0,1fr))' }, gap: 1.25 }}>
        <Box onClick={() => navigate('/media')} sx={{ cursor: 'pointer' }}><StatCard label="全部影片" value={dashboardView.movieCount} icon={<MovieRoundedIcon/>}/></Box>
        <Box onClick={() => navigate('/favorites')} sx={{ cursor: 'pointer' }}><StatCard label="收藏" value={dashboardView.favoriteCount} icon={<FavoriteRoundedIcon/>} tone="error.main"/></Box>
        <Box onClick={() => navigate('/history')} sx={{ cursor: 'pointer' }}><StatCard label="播放过" value={dashboardView.playedCount} icon={<PlayCircleRoundedIcon/>} tone="success.main"/></Box>
        <Box onClick={() => navigate('/tasks')} sx={{ cursor: 'pointer' }}><StatCard label="活动任务" value={dashboardView.activeTaskCount} icon={<SyncRoundedIcon/>} tone="warning.main"/></Box>
      </Box>
      </SurfaceSection></Box>
      <Box sx={{ gridArea: 'materials', height: '100%', '& > .MuiPaper-root': { height: '100%' } }}><SurfaceSection
        title="标准媒体库资料状态"
        description={`覆盖率分母：标准库 ${dashboardView.standardMovieCount} 部`}
        action={
          <Tooltip title={`检测项 ${enabledRuleFields.length}/${ALL_METADATA_HEALTH_FIELDS.length}`}>
            <IconButton
              size="small"
              aria-label={`检测项 ${enabledRuleFields.length}/${ALL_METADATA_HEALTH_FIELDS.length}`}
              onClick={() => setRulesDialogOpen(true)}
              sx={{
                color: 'text.secondary',
                p: 0.6,
                borderRadius: 1.5,
                '&:hover': { color: 'text.primary', bgcolor: 'action.hover' },
              }}
            >
              <TuneRoundedIcon sx={{ fontSize: 18 }} />
            </IconButton>
          </Tooltip>
        }
      >
          <Stack spacing={2}>
            <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(2,minmax(0,1fr))', md: 'repeat(3,minmax(0,1fr))' }, gap: 1 }}>
              <Box onClick={() => navigate('/media?health=complete')} sx={{ cursor: 'pointer' }}><StatCard label="已同步" value={dashboardView.completeMetadataCount} icon={<TaskAltRoundedIcon/>} tone="success.main"/></Box>
              <Box onClick={() => navigate('/media?health=incomplete')} sx={{ cursor: 'pointer' }}><StatCard label="缺少信息" value={dashboardView.pendingMetadataCount} icon={<WarningAmberRoundedIcon/>} tone="warning.main"/></Box>
              <Box onClick={() => navigate('/media?health=unscraped')} sx={{ cursor: 'pointer' }}><StatCard label="未同步" value={dashboardView.unscrapedCount} icon={<SyncRoundedIcon/>} tone="error.main"/></Box>
            </Box>
            <Typography variant="caption" color="text.secondary">
              完整规则：{dashboardView.metadataHealth.completeRule.length > 0 ? dashboardView.metadataHealth.completeRule.join('、') : '未启用任何检查项（全部视为已完整）'}
            </Typography>
          </Stack>
      </SurfaceSection></Box>
      <Box sx={{ gridArea: 'need', height: '100%', '& > .MuiPaper-root': { height: '100%' } }}><SurfaceSection title="需要处理" description="只读检查结果；问题数按类别累加，同一影片可能涉及多个类别。">
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(2,minmax(0,1fr))', sm: 'repeat(3,minmax(0,1fr))' }, gap: 1.25 }}>
          <Box onClick={() => navigate('/smart-organization?category=duplicates')} sx={{ cursor: 'pointer' }}><StatCard label="重复影片" value={organizationCount('duplicates')} icon={<ContentCopyRoundedIcon/>} tone="warning.main"/></Box>
          <Box onClick={() => navigate('/tasks?status=attention')} sx={{ cursor: 'pointer' }}><StatCard label="失败任务" value={organizationCount('tasks')} icon={<SyncRoundedIcon/>} tone="error.main"/></Box>
          <Box onClick={() => navigate('/smart-organization?category=orphans')} sx={{ cursor: 'pointer' }}>
            {orphans?.stale && orphans.status !== 'Never' ? (
              <Tooltip title="孤立资源扫描结果已过期，点击进入重新扫描">
                <Box>
                  <StatCard label="孤立 · 待更新" value={orphans.confirmed + orphans.possible + orphans.unknown} icon={<WarningAmberRoundedIcon/>} tone="warning.main"/>
                </Box>
              </Tooltip>
            ) : (
              <StatCard label="孤立资源" value={!orphans || orphans.status === 'Never' ? '待扫描' : (orphans.confirmed + orphans.possible + orphans.unknown)} icon={<WarningAmberRoundedIcon/>} tone="warning.main"/>
            )}
          </Box>
        </Box>
      </SurfaceSection></Box>
      <Box sx={{ gridArea: 'data', height: '100%', '& > .MuiPaper-root': { height: '100%' } }}><SurfaceSection title="数据问题处理" description="资料不完整按标准库统计，图片异常与缺失文件按全库统计；点击卡片查看详情。">
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(2,minmax(0,1fr))', sm: 'repeat(3,minmax(0,1fr))' }, gap: 1.25 }}>
          <Box onClick={() => navigate('/smart-organization?category=missing-media')} sx={{ cursor: 'pointer' }}><StatCard label="缺失文件" value={organizationCount('missing-media')} icon={<FolderOffRoundedIcon/>} tone="warning.main"/></Box>
          <Box onClick={() => navigate('/smart-organization?category=metadata')} sx={{ cursor: 'pointer' }}><StatCard label="资料不完整" value={organizationCount('metadata')} icon={<DescriptionRoundedIcon/>} tone="warning.main"/></Box>
          <Box onClick={() => navigate('/smart-organization?category=images')} sx={{ cursor: 'pointer' }}><StatCard label="图片异常" value={organizationCount('images')} icon={<BrokenImageRoundedIcon/>} tone="warning.main"/></Box>
        </Box>
      </SurfaceSection></Box>
      </Box>
      <SurfaceSection title="可能喜欢" description="基于评分、播放记录和影片资料的本地智能推荐" action={<Stack direction="row" spacing={1}>
        <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={recommendationsLoading} onClick={() => void swapRecommendations()}>{recommendationsLoading ? '加载中…' : '换一批'}</Button>
        <Button size="small" onClick={() => navigate('/media')}>浏览影片墙</Button>
      </Stack>}>
        {recommendationWall}
      </SurfaceSection>
    </Stack>}
    {metadataRulesDialog}
  </Box>
}

function isDashboardPending(value: DashboardSummary | DashboardPending): value is DashboardPending {
  return 'status' in value && value.status === 'pending'
}
