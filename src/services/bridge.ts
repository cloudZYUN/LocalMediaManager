import { invoke } from '@tauri-apps/api/core'
import { isDesktopClient, setClientServerMode, webServerOrigin } from '@/services/clientPlatform'
import { selectLocalSaveLocation, writeLocalDownload } from '@/services/desktopFileDialogs'
import { normalizeBridgeErrorMessage, readSuccessfulJson } from '@/services/bridgeResponse'
import { configurePerformanceEventSink, performanceDiagnosticsEnabled, performanceOperationHeaders, recordPerformanceEvent, type PerformanceEvent } from '@/services/performanceDiagnostics'
import { createAbortableResponseCache, isSingleMovieUserStatePath, isUserStateOrPlaybackPath } from '@/services/bridgeRequestPolicy'
import type { ActorAvatarRefreshResult, ActorCategory, ActorDemoteResult, ActorDetail, ActorDuplicateGroup, ActorLinkAllMatchedResult, ActorLinkMatchedResult, ActorMergeResult, ActorMovieRecalibrationLatestState, ActorMovieRecalibrationPreview, ActorMovieRecalibrationStartResult, ActorProfileCandidate, ActorProfileCompleteLaunchResult, ActorProfilePollutionPreview, ActorProfilePollutionRepairCommand, ActorProfilePollutionRepairResult, ActorProfilePreview, ActorRecommendation, ActorRecommendationAdoptItem, ActorRecommendationAdoptResult, ActorRepairPreview, ActorUnlinkMoviesResult, AdvancedSearchFilters, AiActorRecommendationFilterResult, AiActorRecommendationItemInput, AllEntitiesPageResult, ApplyMetadataCandidateCommand, BridgeHealth, ClearSuspectPartIndexResult, CoverCrop, DashboardResponse, DuplicateDeleteGroupCommand, DuplicateDeletePreview, DuplicateResults, EmptyActorCleanCommand, EmptyActorCleanPreview, EmptyActorCleanResult, EntityFavoriteResult, EntityPageResult, FavoriteEntityType, FilteredMovieSyncPreview, FilteredMovieSyncResult, GlobalSearchResult, ImageAsset, ImageCacheCleanupResult, ImageCachePreview, ImageCacheRebuildLaunchResult, ImageDisplaySelectionResult, ImageMutationResult, ImageTaskLaunchResult, ImpactPreview, LibraryDeletePreview, LibraryInput, LibraryMissingCleanupPreview, LibraryMissingCleanupResult, LibraryMutationResult, MaintenanceReport, MediaItem, MediaLibrary, MediaPageResult, MetadataCandidateSearchResult, MetadataOverview, MetadataRepairLaunchResult, MetadataRepairPreview, MetadataRepairScanCommand, MisclassifiedCustomActorPreview, MislinkedActorMoviesPreview, MislinkedActorMoviesUnlinkCommand, MislinkedActorMoviesUnlinkResult, MovieDetail, MovieMetadataEditorSaveCommand, MovieMetadataEditorSaveResult, MovieMetadataEditorState, MovieMetadataFilenameParseResult, MovieMetadataNfoImportDraft, MovieMetadataNfoPreview, MovieNumberUpdateResult, MultiFileDuplicateResults, MultiFileVisualVerifyResult, MutationResult, NeighborResult, NfoMutationResult, NfoPreview, OrganizerAiShortenResponse, OrganizerLaunchResult, OrganizerLearnRule, OrganizerPreview, PlatformOpenResult, PlaybackRecordCommand, PlaybackSource, RandomMovieResult, RenameKeptDuplicateCommand, RenameKeptDuplicateResult, SafeDeleteLaunchResult, SafeDeletePreview, SafeDeletePreviewCommand, ScanLaunchResult, SeekPreviewInfo, ServerInfo, SmartOrganizationCategoryKey, SmartOrganizationReport, TaskCleanupResult, TaskItem, TaskLogItem, TaskMutationResult, VideoSubtitleList, VisualDuplicateStatus } from '@/types/media'
import type {
  AiActorDuplicateLatestState,
  AiActorDuplicateStartResult,
  AiActorDuplicateSuggestionResult,
  AiActorRecommendFilterLatestState,
  AiActorRecommendFilterStartResult,
  ActorLinkFoldersResult,
  ActorHealthAuditSummary,
  ActorMaintenanceTaskRecordCommand,
  DirectWebAccessStatus,
  LibraryFolderOption,
  SyncBatchLaunchResult,
  SyncBatchProgress,
} from '@/types/media'
import type {
  AiActorProfileCompleteResult,
  AiBatchTranslateLatestState,
  AiBatchTranslateResult,
  AiBatchTranslateStartResult,
  AiBatchTranslateTaskStartCommand,
  AiModelListResult,
  AiMovieEnrichApplyCommand,
  AiMovieEnrichApplyResult,
  AiMovieEnrichPreview,
  AiMovieTranslateResult,
  AiNaturalSearchParseResult,
  AiProviderSettings,
  AiProviderStatus,
  AiUntranslatedActorsPage,
  AiUntranslatedMoviesPage,
  AiUsageStatsSnapshot,
  AiVisionLookupResult,
  AutoProxyStatus,
  JavBusSettings,
  ProviderNetworkSettings,
  StorageLayoutMigrationLaunchResult,
  StorageLayoutMigrationPreview,
  StorageLayoutOnboardingStatus,
} from '@/types/settings'
import type { AmaneCookieSyncResult, AmaneCookieTestCommand, AmaneCookieTestResult, AmaneRemoteCookieStatus, AmaneSettings, AmaneToolStatus, AmaneWebSessionResult, AutomationCleanupItem, AutomationPlan, AutomationPlanRun, AutomationScheduleUpdate, BackupCreateCommand, BackupResult, BackupValidation, ClientPlaybackSettings, CustomAutomationPlan, CustomAutomationPlanRequest, DataSafetyOverview, DesktopUpdateDownloadCommand, DesktopUpdateDownloadStatus, DiagnosticsOverview, FfmpegPluginSettings, FfmpegToolStatus, FnosMediaPathSelection, FnosPathDisplayMappings, FnosScraperDeployCommand, FnosScraperDeployStatus, FnosScraperLogs, FnosScraperSettingsSyncResult, HealthCheckSnapshot, JavBusMirrorBatchTestResult, LogCleanupPreview, LogCleanupResult, MetaTubeSettings, MediaDirectoryListing, MirrorHealthItem, PerformanceDiagnosticsStart, PerformanceDiagnosticsStatus, PersonDetectionStatus, ProviderConnectionResult, ProviderDiagnosticResult, RenameSettings, RestorePlan, RuntimeStorageInfo, ScraperVersionsOverview, SystemDiagnostic, UnifiedSettings, UnifiedSettingsSaveResult, UpdateCheckResult } from '@/types/settings'
import type { ProviderDashboardItem, ProviderPlaygroundResult } from '@/types/providerEngine'
import type { RemoteConnection, RemoteConnectionCommand, RemoteConnectionTestResult, RemoteDirectoryPage } from '@/types/remoteStorage'
import type { AccessLockResult, AccessLockStatus } from '@/types/accessLock'
import { clearAccessToken, currentAccessToken } from '@/services/accessTokenStore'
import { recordFrontendError } from '@/services/frontendErrorBuffer'

const DEFAULT_SERVER_ORIGIN = 'http://127.0.0.1:47831'
let configuredServerOrigin: string | undefined
export interface ClientRuntimeSettings { serverMode: 'Local' | 'Remote'; serverUrl: string }
let clientRuntime: ClientRuntimeSettings | undefined

export async function initializeClientRuntime() {
  if (!isDesktopClient()) {
    configuredServerOrigin = webServerOrigin()
    const localPreview = import.meta.env.DEV
      && typeof window !== 'undefined'
      && window.location.hostname === '127.0.0.1'
      && window.location.port === '1423'
    clientRuntime = { serverMode: localPreview ? 'Local' : 'Remote', serverUrl: configuredServerOrigin }
    setClientServerMode(clientRuntime.serverMode)
    return clientRuntime
  }
  try {
    const value = await invoke<ClientRuntimeSettings>('get_client_runtime')
    clientRuntime = value
    configuredServerOrigin = value.serverMode === 'Remote' ? value.serverUrl.trim().replace(/\/$/, '') : DEFAULT_SERVER_ORIGIN
  } catch {
    configuredServerOrigin = import.meta.env.VITE_LMM_SERVER_ORIGIN?.trim().replace(/\/$/, '') || DEFAULT_SERVER_ORIGIN
    clientRuntime = { serverMode: 'Local', serverUrl: DEFAULT_SERVER_ORIGIN }
  }
  setClientServerMode(clientRuntime.serverMode)
  return clientRuntime
}

function normalizeRuntimeUrl(value: string) {
  const normalized = value.trim().replace(/\/$/, '')
  if (!/^https?:\/\/[^\s]+$/i.test(normalized)) throw new Error('请输入有效的 http/https Server 地址。')
  const parsed = new URL(normalized)
  if (!parsed.hostname) throw new Error('Server 地址必须包含主机名。')
  return normalized
}

async function saveClientRuntime(settings: ClientRuntimeSettings) {
  const next: ClientRuntimeSettings = settings.serverMode === 'Local'
    ? { serverMode: 'Local', serverUrl: DEFAULT_SERVER_ORIGIN }
    : { serverMode: 'Remote', serverUrl: normalizeRuntimeUrl(settings.serverUrl) }
  const saved = isDesktopClient() ? await invoke<ClientRuntimeSettings>('save_client_runtime', { settings: next }) : next
  clientRuntime = saved
  setClientServerMode(saved.serverMode)
  configuredServerOrigin = saved.serverMode === 'Remote' ? saved.serverUrl : DEFAULT_SERVER_ORIGIN
  tokenPromise = undefined
  invalidateBridgeCache()
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    window.dispatchEvent(new CustomEvent('lmm:runtime-changed', { detail: saved }))
  }
  return saved
}

export function serverOrigin() {
  if (!isDesktopClient()) return webServerOrigin()
  if (configuredServerOrigin) return configuredServerOrigin
  configuredServerOrigin = DEFAULT_SERVER_ORIGIN
  return configuredServerOrigin
}

export function currentClientRuntime() { return clientRuntime }

export const LMM_DATA_CHANGED_EVENT = 'lmm:data-changed'
export { isSingleMovieUserStatePath, isUserStateOrPlaybackPath }

const bridgeRequestTimeoutMs = 15_000
const inFlightGets = new Map<string, Promise<unknown>>()
const responseCache = new Map<string, { value: unknown; expiresAt: number }>()
const MAX_RESPONSE_CACHE = 96
const abortableCache = createAbortableResponseCache(MAX_RESPONSE_CACHE)

export function invalidateBridgeCache(prefix?: string) {
  abortableCache.invalidate(prefix)
  if (!prefix) {
    responseCache.clear()
    return
  }
  for (const key of Array.from(responseCache.keys())) {
    if (key.startsWith(prefix) || key.includes(`|${prefix}`)) responseCache.delete(key)
  }
}

if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  const clearAll = () => invalidateBridgeCache()
  const clearUserStateViews = () => {
    invalidateBridgeCache('/api/search/advanced')
    invalidateBridgeCache('/api/libraries/')
    invalidateBridgeCache('/api/dashboard')
    invalidateBridgeCache('/api/collections/')
  }
  window.addEventListener(LMM_DATA_CHANGED_EVENT, (event: Event) => {
    const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
    if (isSingleMovieUserStatePath(path) || path.endsWith('/playback-record')) {
      clearUserStateViews()
      return
    }
    clearAll()
  })
  window.addEventListener('lmm:deletion-changed', clearAll)
  window.addEventListener('lmm:user-state-updated', clearUserStateViews)
  window.addEventListener('lmm:cover-display-updated', clearAll)
  window.addEventListener('lmm:movie-wall-display-updated', clearAll)
}

function cachedGet<T>(key: string, ttlMs: number, loader: () => Promise<T>): Promise<T> {
  const cacheKey = `${serverOrigin()}|${key}`
  const hit = responseCache.get(cacheKey)
  if (hit && hit.expiresAt > Date.now()) {
    return Promise.resolve(hit.value as T)
  }
  if (hit) responseCache.delete(cacheKey)
  return sharedGet(cacheKey, async () => {
    const value = await loader()
    responseCache.delete(cacheKey)
    responseCache.set(cacheKey, { value, expiresAt: Date.now() + ttlMs })
    while (responseCache.size > MAX_RESPONSE_CACHE) {
      const oldest = responseCache.keys().next().value
      if (oldest === undefined) break
      responseCache.delete(oldest)
    }
    return value
  })
}

function sharedGet<T>(key: string, loader: () => Promise<T>): Promise<T> {
  const existing = inFlightGets.get(key)
  if (existing) return existing as Promise<T>
  const pending = loader().finally(() => {
    if (inFlightGets.get(key) === pending) inFlightGets.delete(key)
  })
  inFlightGets.set(key, pending)
  return pending
}

let tokenPromise: Promise<string> | undefined
const sessionToken = (refresh = false) => {
  if (refresh) tokenPromise = undefined
  if (clientRuntime?.serverMode === 'Remote') return Promise.resolve('')
  if (!isDesktopClient()) return Promise.resolve(import.meta.env.VITE_LMM_BRIDGE_TOKEN || '')
  return tokenPromise ??= invoke<string>('bridge_session_token')
    .then(token => token || import.meta.env.VITE_LMM_BRIDGE_TOKEN || '')
    .catch(() => import.meta.env.VITE_LMM_BRIDGE_TOKEN || '')
}

function parseBridgeError(body: string, status: number) {
  try {
    const parsed: unknown = JSON.parse(body)
    if (typeof parsed === 'string')
      return { message: normalizeBridgeErrorMessage(parsed) || `Bridge request failed (${status})` }
    if (parsed && typeof parsed === 'object') {
      const value = parsed as { code?: string; message?: unknown }
      const message = typeof value.message === 'string'
        ? normalizeBridgeErrorMessage(value.message)
        : normalizeBridgeErrorMessage(body)
      return { code: value.code, message: message || `Bridge request failed (${status})` }
    }
    return { message: normalizeBridgeErrorMessage(body) || `Bridge request failed (${status})` }
  } catch {
    return { message: normalizeBridgeErrorMessage(body) || `Bridge request failed (${status})` }
  }
}

async function request<T>(path: string, init?: RequestInit, retrySession = true, timeoutMs = bridgeRequestTimeoutMs, externalSignal?: AbortSignal, notifyGlobal = true, transientRetries = 2): Promise<T> {
  const startedAt = performanceDiagnosticsEnabled() ? performance.now() : 0
  const headers = new Headers(init?.headers)
  const accessToken = currentAccessToken()
  if (accessToken) headers.set('X-LMM-Access-Token', accessToken)
  Object.entries(performanceOperationHeaders()).forEach(([key, value]) => headers.set(key, value))
  const method = (init?.method ?? 'GET').toUpperCase()
  if (path !== '/health') {
    if (clientRuntime?.serverMode !== 'Remote') {
      const token = await sessionToken()
      if (token) headers.set('X-LMM-Session', token)
    }
  }
  if (init?.body && !(init.body instanceof FormData)) headers.set('Content-Type', 'application/json')
  const controller = new AbortController()
  const abortFromCaller = () => controller.abort(externalSignal?.reason)
  if (externalSignal?.aborted) abortFromCaller()
  else externalSignal?.addEventListener('abort', abortFromCaller, { once: true })
  const timeout = window.setTimeout(() => controller.abort(), timeoutMs)
  try {
    const response = await fetch(`${serverOrigin()}${path}`, { ...init, headers, signal: controller.signal })
    if (!response.ok) {
    if (method === 'GET' && transientRetries > 0 && [429, 502, 503, 504].includes(response.status)) {
      const retryAfterSeconds = response.status === 429 ? Number(response.headers.get('retry-after')) : Number.NaN
      const retryDelayMs = Number.isFinite(retryAfterSeconds) && retryAfterSeconds > 0
        ? Math.min(10_000, Math.round(retryAfterSeconds * 1000))
        : (3 - transientRetries) * 500 + 500
      await waitForBridgeRetry(retryDelayMs, externalSignal)
      return request<T>(path, init, retrySession, timeoutMs, externalSignal, notifyGlobal, transientRetries - 1)
    }
    const body = await response.text()
    const error = parseBridgeError(body, response.status)
    if (response.status >= 400 && !path.startsWith('/api/performance-diagnostics/') && !path.startsWith('/api/runtime-logs/')) {
      recordFrontendError({
        type: 'api_error',
        message: `${method} ${path.split('?')[0]} -> HTTP ${response.status}: ${error.message}`,
        url: path.split('?')[0],
        status: response.status,
      })
    }
    if (response.status === 401 && error.code === 'ACCESS_LOCKED') {
      clearAccessToken()
      window.dispatchEvent(new Event('lmm:access-lock-changed'))
      throw new Error(error.message || '访问密码锁已开启，请先解锁。')
    }
    if (response.status === 401 && retrySession && error.code === 'INVALID_SESSION') {
      console.warn('[bridge] Session token was rejected; refreshing once and retrying.', { path, method, status: response.status })
      await sessionToken(true)
      return request<T>(path, init, false, timeoutMs, externalSignal, notifyGlobal)
    }
    if (response.status === 401 && error.code === 'INVALID_SESSION') {
      throw new Error('本地服务会话已失效。请关闭残留的 Local Media Manager 进程后重新打开。')
    }
    throw new Error(error.message)
    }
    const result = await readSuccessfulJson<T>(response)
    if (startedAt && !path.startsWith('/api/performance-diagnostics/')) recordPerformanceEvent({
      category: 'Frontend', action: 'ApiRequest', stage: 'API_RESPONSE', durationMs: performance.now() - startedAt,
      result: 'Success', extra: { route: path.split('?')[0], method, statusCode: response.status, responseBytes: Number(response.headers.get('content-length') || 0) },
    })
    const isNonDataMutation = path.startsWith('/api/performance-diagnostics/')
      || path.startsWith('/api/delete/')
      || path.startsWith('/api/orphan-resources')
      || path.startsWith('/api/metadata/health/analysis')
      || path.startsWith('/api/developer/providers')
      || path.startsWith('/api/platform/')
      || path.startsWith('/api/settings/providers/')
      || path.startsWith('/api/settings/playback/preferences')
      || path.startsWith('/api/system/update/')
      || path.startsWith('/api/resources/')
      || path.endsWith('/preview')
      || path.endsWith('/preview-delete')
      || path.endsWith('/playback-position')
      || path.endsWith('/stream-ticket-state')
    if (notifyGlobal && method !== 'GET' && !isNonDataMutation) {
      if (path.endsWith('/playback-record') || isSingleMovieUserStatePath(path)) {
        invalidateBridgeCache('/api/search/advanced')
        invalidateBridgeCache('/api/libraries/')
        invalidateBridgeCache('/api/dashboard')
        invalidateBridgeCache('/api/collections/')
      } else {
        invalidateBridgeCache()
      }
      window.dispatchEvent(new CustomEvent(LMM_DATA_CHANGED_EVENT, { detail: { path, method } }))
    }
    return result
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') {
      if (externalSignal?.aborted) throw error
      throw new Error('服务连接超时，请稍后重试。')
    }
    throw error
  } finally {
    window.clearTimeout(timeout)
    externalSignal?.removeEventListener('abort', abortFromCaller)
  }
}

async function download(path: string, fileName: string, init?: RequestInit): Promise<void> {
  const headers = new Headers(init?.headers)
  const accessToken = currentAccessToken()
  if (accessToken) headers.set('X-LMM-Access-Token', accessToken)
  if (clientRuntime?.serverMode !== 'Remote') {
    const token = await sessionToken()
    if (token) headers.set('X-LMM-Session', token)
  }
  if (init?.body && !(init.body instanceof FormData)) headers.set('Content-Type', 'application/json')
  const response = await fetch(`${serverOrigin()}${path}`, { ...init, headers })
  if (!response.ok) {
    const error = parseBridgeError(await response.text(), response.status)
    throw new Error(error.message)
  }
  const blob = await response.blob()
  if (isDesktopClient()) {
    const path = await selectLocalSaveLocation(fileName)
    if (!path) return
    await writeLocalDownload(path, new Uint8Array(await blob.arrayBuffer()))
    return
  }
  const url = URL.createObjectURL(blob)
  try {
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = fileName
    anchor.style.display = 'none'
    document.body.appendChild(anchor)
    anchor.click()
    anchor.remove()
  } finally {
    window.setTimeout(() => URL.revokeObjectURL(url), 0)
  }
}

function searchParams(filters: AdvancedSearchFilters, includePaging = true) {
  const query = new URLSearchParams({ q: filters.query, sort: filters.sort ?? 'newest', metadata: filters.metadata ?? 'all', fileStatus: filters.fileStatus ?? 'all', metadataStatus: filters.metadataStatus ?? 'all', ratingMin: String(filters.ratingMin ?? 0), ratingFilter: filters.ratingFilter ?? 'all' })
  if (filters.imageStatus && filters.imageStatus !== 'all') query.set('imageStatus', filters.imageStatus)
  if (filters.recentDays && filters.recentDays > 0) query.set('recentDays', String(filters.recentDays))
  if (filters.playedWithinDays && filters.playedWithinDays > 0) query.set('playedWithinDays', String(filters.playedWithinDays))
  if (includePaging) {
    query.set('limit', String(filters.limit ?? 48))
    query.set('offset', String(filters.offset ?? 0))
  }
  if (filters.actorId) query.set('actorId', String(filters.actorId)); if (filters.tagId) query.set('tagId', String(filters.tagId)); if (filters.directorId) query.set('directorId', String(filters.directorId)); if (filters.movieTagId) query.set('movieTagId', String(filters.movieTagId)); if (filters.customTagId) query.set('customTagId', String(filters.customTagId)); if (filters.genreId) query.set('genreId', String(filters.genreId)); if (filters.seriesId) query.set('seriesId', String(filters.seriesId)); if (filters.studioId) query.set('studioId', String(filters.studioId)); if (filters.favorite !== undefined) query.set('favorite', String(filters.favorite)); if (filters.watched !== undefined) query.set('watched', String(filters.watched)); if (filters.libraryId) query.set('libraryId', String(filters.libraryId)); if (filters.collapseFolders) query.set('collapseFolders', 'true')
  return query
}

type SmartOrganizationPending = {
  status: 'pending'
  message?: string
  retryAfterMilliseconds?: number
}

function isSmartOrganizationPending(value: SmartOrganizationReport | SmartOrganizationPending): value is SmartOrganizationPending {
  return 'status' in value && value.status === 'pending'
}

function waitForBridgeRetry(milliseconds: number, signal?: AbortSignal) {
  return new Promise<void>((resolve, reject) => {
    if (signal?.aborted) {
      reject(signal.reason ?? new DOMException('The operation was aborted.', 'AbortError'))
      return
    }
    const timer = window.setTimeout(() => {
      signal?.removeEventListener('abort', abort)
      resolve()
    }, milliseconds)
    const abort = () => {
      window.clearTimeout(timer)
      signal?.removeEventListener('abort', abort)
      reject(signal?.reason ?? new DOMException('The operation was aborted.', 'AbortError'))
    }
    signal?.addEventListener('abort', abort, { once: true })
  })
}

async function readSmartOrganization(category?: SmartOrganizationCategoryKey, limit = 200, signal?: AbortSignal, refresh = false) {
  const query = new URLSearchParams({ category: category ?? 'all', limit: String(limit) })
  if (refresh) query.set('refresh', 'true')
  while (true) {
    const value = await request<SmartOrganizationReport | SmartOrganizationPending>(`/api/smart-organization?${query}`, undefined, true, 15_000, signal)
    if (!isSmartOrganizationPending(value)) return value
    query.delete('refresh')
    await waitForBridgeRetry(Math.min(5000, Math.max(250, value.retryAfterMilliseconds ?? 1500)), signal)
  }
}

export const bridge = {
  serverInfo: () => request<ServerInfo>('/api/server-info'),
  health: () => request<BridgeHealth>('/health'),
  dashboard: (refresh = false, signal?: AbortSignal, userStateOnly = false, preferFast = false) => request<DashboardResponse>(`/api/dashboard${userStateOnly ? '?userStateOnly=true' : refresh ? '?refresh=true' : preferFast ? '?preferFast=true' : ''}`, undefined, true, 30_000, signal),
  videoCards: (ids: number[]) => request<MediaItem[]>(`/api/videos/cards?${new URLSearchParams({ ids: ids.join(',') })}`),
  movieGroups: (movieId?: number) => request<import('@/types/media').MovieGroup[]>(`/api/movie-groups${movieId ? `?movieId=${movieId}` : ''}`),
  createMovieGroup: (movieIds: number[], canonicalMovieId?: number) => request<{ message: string; groupId: number }>('/api/movie-groups', { method: 'POST', body: JSON.stringify({ movieIds, canonicalMovieId }) }),
  addMovieGroupMembers: (groupId: number, movieIds: number[], canonicalMovieId?: number) => request<{ message: string; groupId: number }>(`/api/movie-groups/${groupId}/members`, { method: 'POST', body: JSON.stringify({ movieIds, canonicalMovieId }) }),
  removeMovieGroupMember: (groupId: number, movieId: number) => request<{ message: string }>(`/api/movie-groups/${groupId}/members/${movieId}`, { method: 'DELETE' }),
  allSettings: (bypassCache = false, timeoutMs = bridgeRequestTimeoutMs, transientRetries = 2) => {
    if (bypassCache) {
      invalidateBridgeCache('/api/settings/all')
      return request<UnifiedSettings>('/api/settings/all', undefined, true, timeoutMs, undefined, true, transientRetries)
    }
    return cachedGet('/api/settings/all', 30_000, () => request<UnifiedSettings>('/api/settings/all', undefined, true, timeoutMs, undefined, true, transientRetries))
  },
  defaultSettings: () => request<UnifiedSettings>('/api/settings/defaults'),
  saveAllSettings: (value: UnifiedSettings, createMissingMediaStorageRoot = false) => request<UnifiedSettingsSaveResult>(`/api/settings/all?${new URLSearchParams({ createMissingMediaStorageRoot: String(createMissingMediaStorageRoot) })}`, { method: 'PUT', body: JSON.stringify(value) }),
  saveMetadataHealthRules: (enabledFields: string[]) => request<import('@/types/settings').MetadataHealthSettings>('/api/settings/metadata-health/rules', { method: 'PUT', body: JSON.stringify({ enabledFields }) }),
  dataSafetyOverview: (signal?: AbortSignal, timeoutMs = bridgeRequestTimeoutMs, transientRetries = 2) => request<DataSafetyOverview>('/api/settings/data-safety/overview', undefined, true, timeoutMs, signal, true, transientRetries),
  automationPlans: () => request<AutomationPlan[]>('/api/automation/plans'),
  automationCleanupItems: () => request<AutomationCleanupItem[]>('/api/automation/cleanup/items'),
  automationPlanEnabled: (id: number, enabled: boolean) => request<AutomationPlan>(`/api/automation/plans/${id}/enabled`, { method: 'PUT', body: JSON.stringify({ enabled }) }),
  automationSchedule: (id: number, value: AutomationScheduleUpdate) => request<AutomationPlan[]>('/api/automation/schedules/' + id, { method: 'PUT', body: JSON.stringify(value) }),
  runAutomationScheduleNow: (planId: number, scheduleId: number) => request<{ status: string; occurrenceKey?: string; message: string }>(`/api/automation/plans/${planId}/schedules/${scheduleId}/run-now`, { method: 'POST' }),
  automationAllRuns: (limit = 200) => request<AutomationPlanRun[]>(`/api/automation/runs?limit=${limit}`),
  healthCheckLatest: () => request<HealthCheckSnapshot | null>('/api/health-check/latest'),
  runHealthCheck: (full = true) => request<HealthCheckSnapshot>('/api/health-check/run', { method: 'POST', body: JSON.stringify({ full }) }, true, 10 * 60_000),
  customAutomationPlans: () => request<CustomAutomationPlan[]>('/api/automation/custom-plans'),
  createCustomAutomationPlan: (value: CustomAutomationPlanRequest) => request<CustomAutomationPlan>('/api/automation/custom-plans', { method: 'POST', body: JSON.stringify(value) }),
  updateCustomAutomationPlan: (id: number, value: CustomAutomationPlanRequest) => request<CustomAutomationPlan>(`/api/automation/custom-plans/${id}`, { method: 'PUT', body: JSON.stringify(value) }),
  customAutomationPlanEnabled: (id: number, enabled: boolean) => request<CustomAutomationPlan[]>(`/api/automation/custom-plans/${id}/enabled`, { method: 'PUT', body: JSON.stringify({ enabled }) }),
  deleteCustomAutomationPlan: (id: number) => request<void>(`/api/automation/custom-plans/${id}`, { method: 'DELETE' }),
  createBackup: (value: BackupCreateCommand) => request<BackupResult>('/api/settings/data-safety/backup', { method: 'POST', body: JSON.stringify(value) }, true, 5 * 60_000),
  uploadBackup: (file: File) => {
    const form = new FormData()
    form.append('file', file, file.name)
    return request<BackupValidation>('/api/settings/data-safety/backup/upload', { method: 'POST', body: form }, true, 10 * 60_000)
  },
  validateBackup: (path: string) => request<BackupValidation>(`/api/settings/data-safety/backup/validate?${new URLSearchParams({ path })}`, undefined, true, 5 * 60_000),
  createRestorePlan: (backupPath: string, mode: string) => request<RestorePlan>('/api/settings/data-safety/restore-plan', { method: 'POST', body: JSON.stringify({ backupPath, mode }) }, true, 5 * 60_000),
  settingsDiagnostics: () => request<SystemDiagnostic>('/api/settings/diagnostics'),
  logCleanupPreview: (retentionDays: number, includeAllHistory = false) => request<LogCleanupPreview>(`/api/system/logs/cleanup-preview?${new URLSearchParams({ retentionDays: String(retentionDays), includeAllHistory: String(includeAllHistory) })}`),
  cleanupLogs: (retentionDays: number, includeAllHistory: boolean, confirmationToken: string) => request<LogCleanupResult>('/api/system/logs/cleanup', { method: 'POST', body: JSON.stringify({ retentionDays, includeAllHistory, confirmationToken }) }),
  performanceDiagnosticsStatus: () => request<PerformanceDiagnosticsStatus>('/api/performance-diagnostics/status'),
  startPerformanceDiagnostics: (value: PerformanceDiagnosticsStart) => request<PerformanceDiagnosticsStatus>('/api/performance-diagnostics/start', { method: 'POST', body: JSON.stringify(value) }),
  stopPerformanceDiagnostics: () => request<PerformanceDiagnosticsStatus>('/api/performance-diagnostics/stop', { method: 'POST' }),
  generatePerformanceSummary: () => request<PerformanceDiagnosticsStatus>('/api/performance-diagnostics/summary', { method: 'POST' }),
  openPerformanceDiagnosticsDirectory: () => request<PlatformOpenResult>('/api/performance-diagnostics/open-directory', { method: 'POST' }),
  cleanupPerformanceDiagnostics: () => request<{ deletedSessions: number; logDirectory: string }>('/api/performance-diagnostics/cleanup', { method: 'POST' }),
  exportPerformanceDiagnostics: (hideMediaFileNames = true) => download(`/api/performance-diagnostics/export?${new URLSearchParams({ hideMediaFileNames: String(hideMediaFileNames) })}`, `performance-diagnostics-${new Date().toISOString().replace(/[:.]/g, '-')}.zip`),
  runtimeLogStatus: () => request<import('@/types/settings').RuntimeLogStatus>('/api/runtime-logs/status'),
  setRuntimeLogMode: (mode: 'normal' | 'verbose') => request<import('@/types/settings').RuntimeLogStatus>('/api/runtime-logs/mode', { method: 'POST', body: JSON.stringify({ mode }) }),
  exportRuntimeLogBundle: (payload: {
    hideMediaFileNames: boolean
    frontendErrors: import('@/types/settings').FrontendErrorEntry[]
    desktopSnapshot?: import('@/types/settings').DesktopLogSnapshot
  }) => download('/api/runtime-logs/export', `lmm-logs-${new Date().toISOString().replace(/[:.]/g, '-').slice(0, 19)}.zip`, { method: 'POST', body: JSON.stringify(payload) }),
  cleanupRuntimeLogs: () => request<import('@/types/settings').RuntimeLogCleanupResult>('/api/runtime-logs/cleanup', { method: 'POST' }),
  openRuntimeLogDirectory: () => request<PlatformOpenResult>('/api/runtime-logs/open-directory', { method: 'POST' }),
  checkUpdates: () => request<UpdateCheckResult>('/api/system/update/check', { method: 'POST' }),
  startDesktopUpdateDownload: (command: DesktopUpdateDownloadCommand) =>
    request<DesktopUpdateDownloadStatus>('/api/system/update/download', { method: 'POST', body: JSON.stringify(command) }),
  getDesktopUpdateDownloadStatus: () =>
    request<DesktopUpdateDownloadStatus>('/api/system/update/download/status', undefined, true, 10_000, undefined, false),
  cancelDesktopUpdateDownload: () =>
    request<DesktopUpdateDownloadStatus>('/api/system/update/download/cancel', { method: 'POST' }),
  scraperVersions: (force = false) => request<ScraperVersionsOverview>(`/api/settings/providers/versions${force ? '?force=true' : ''}`, undefined, true, 30_000, undefined, false),
  prepareAmaneWebSession: (baseUrl: string, apiToken: string) => request<AmaneWebSessionResult>('/api/settings/providers/amane/web-session', { method: 'POST', body: JSON.stringify({ baseUrl, apiToken }) }, true, bridgeRequestTimeoutMs, undefined, false),
  amaneCookieStatus: () => request<AmaneRemoteCookieStatus>('/api/settings/providers/amane/cookie-status', undefined, true, 15_000, undefined, false),
  syncAmaneCookies: () => request<AmaneCookieSyncResult>('/api/settings/providers/amane/sync-cookies', { method: 'POST' }, true, 20_000),
  testAmaneCookies: (command?: AmaneCookieTestCommand) => request<AmaneCookieTestResult>('/api/settings/providers/amane/test-cookies', { method: 'POST', body: JSON.stringify(command ?? {}) }, true, 45_000),
  testAmane: (value: AmaneSettings) => request<ProviderConnectionResult>('/api/settings/providers/amane/test', { method: 'POST', body: JSON.stringify(value) }, true, 60_000),
  aiProviderStatus: () => cachedGet('/api/settings/providers/ai/status', 15_000, () => request<AiProviderStatus>('/api/settings/providers/ai/status')),
  aiUsageStats: () => request<AiUsageStatsSnapshot>('/api/ai/usage-stats', undefined, true, 15_000, undefined, false),
  resetAiUsageStats: () => request<AiUsageStatsSnapshot>('/api/ai/usage-stats/reset', { method: 'POST' }),
  testAiProvider: (value: AiProviderSettings) => request<ProviderConnectionResult>('/api/settings/providers/ai/test', { method: 'POST', body: JSON.stringify(value) }, true, 60_000),
  listAiModels: (value: AiProviderSettings) => request<AiModelListResult>('/api/settings/providers/ai/models', { method: 'POST', body: JSON.stringify(value) }, true, 60_000),
  previewMovieAiEnrich: (movieId: number, force = false) => request<AiMovieEnrichPreview>(`/api/videos/${movieId}/ai/enrich-preview?force=${force}`, { method: 'POST' }, true, 310_000),
  applyMovieAiEnrich: (movieId: number, command: AiMovieEnrichApplyCommand) => request<AiMovieEnrichApplyResult>(`/api/videos/${movieId}/ai/enrich-apply`, { method: 'POST', body: JSON.stringify(command) }, true, 180_000),
  translateMovie: (movieId: number, command: { translateTitle?: boolean; translateDescription?: boolean } = {}) =>
    request<AiMovieTranslateResult>(`/api/videos/${movieId}/ai/translate`, { method: 'POST', body: JSON.stringify({ translateTitle: command.translateTitle ?? true, translateDescription: command.translateDescription ?? true }) }, true, 120_000),
  aiTranslateCandidates: (params?: { libraryId?: number; query?: string; limit?: number; offset?: number }) => {
    const qs = new URLSearchParams()
    if (params?.libraryId != null) qs.set('libraryId', String(params.libraryId))
    if (params?.query) qs.set('query', params.query)
    if (params?.limit != null) qs.set('limit', String(params.limit))
    if (params?.offset != null) qs.set('offset', String(params.offset))
    const suffix = qs.toString()
    return request<AiUntranslatedMoviesPage>(`/api/ai/translate/candidates${suffix ? `?${suffix}` : ''}`, undefined, true, 60_000, undefined, false)
  },
  aiTranslateActorCandidates: (params?: { query?: string; limit?: number; offset?: number }) => {
    const qs = new URLSearchParams()
    if (params?.query) qs.set('query', params.query)
    if (params?.limit != null) qs.set('limit', String(params.limit))
    if (params?.offset != null) qs.set('offset', String(params.offset))
    const suffix = qs.toString()
    return request<AiUntranslatedActorsPage>(`/api/ai/translate/actor-candidates${suffix ? `?${suffix}` : ''}`, undefined, true, 60_000, undefined, false)
  },
  aiTranslateBatch: (command: { movieIds: number[]; translateTitle?: boolean; translateDescription?: boolean }, signal?: AbortSignal) =>
    request<AiBatchTranslateResult>('/api/ai/translate/batch', { method: 'POST', body: JSON.stringify({ movieIds: command.movieIds, translateTitle: command.translateTitle ?? true, translateDescription: command.translateDescription ?? true }) }, true, 180_000, signal, false),
  startAiBatchTranslate: (command: AiBatchTranslateTaskStartCommand) =>
    request<AiBatchTranslateStartResult>('/api/ai/translate/batch/start', { method: 'POST', body: JSON.stringify(command) }, true, 60_000, undefined, false),
  getLatestAiBatchTranslate: (signal?: AbortSignal) =>
    request<AiBatchTranslateLatestState>('/api/ai/translate/batch/latest', undefined, true, 30_000, signal, false),
  aiCompleteActorProfile: (actorId: number) => request<AiActorProfileCompleteResult>(`/api/actors/${actorId}/ai/complete-profile`, { method: 'POST' }, true, 120_000),
  visionLookupMovieCode: (movieId: number, imageIds: number[]) => request<AiVisionLookupResult>(`/api/videos/${movieId}/ai/vision-lookup`, { method: 'POST', body: JSON.stringify({ imageIds }) }, true, 310_000),
  suggestAiActorDuplicates: (query?: string, limit = 100, offset = 0, signal?: AbortSignal) => {
    const qs = new URLSearchParams({ limit: String(limit), offset: String(offset) })
    if (query?.trim()) qs.set('query', query.trim())
    return request<AiActorDuplicateSuggestionResult>(`/api/actors/ai/suggest-duplicates?${qs}`, { method: 'POST' }, true, 120_000, signal, false)
  },
  startAiActorDuplicateScan: (query?: string) => {
    const qs = query?.trim() ? `?query=${encodeURIComponent(query.trim())}` : ''
    return request<AiActorDuplicateStartResult>(`/api/actors/ai/suggest-duplicates/start${qs}`, { method: 'POST' }, true, 30_000, undefined, false)
  },
  getLatestAiActorDuplicates: (signal?: AbortSignal) =>
    request<AiActorDuplicateLatestState>('/api/actors/ai/suggest-duplicates/latest', undefined, true, 30_000, signal, false),
  parseAiSearch: (query: string) => request<AiNaturalSearchParseResult>('/api/search/ai-parse', { method: 'POST', body: JSON.stringify({ query }) }, true, 45_000),
  testMetaTube: (value: MetaTubeSettings) => request<ProviderConnectionResult>('/api/settings/providers/metatube/test', { method: 'POST', body: JSON.stringify(value) }, true, 60_000),
  testJavBus: (value: JavBusSettings) => request<ProviderConnectionResult>('/api/settings/providers/javbus/test', { method: 'POST', body: JSON.stringify(value) }, true, 60_000),
  testJavBusUrl: (payload: { url: string; cookie?: string; timeoutSeconds?: number; network?: ProviderNetworkSettings }) => request<ProviderConnectionResult>('/api/settings/providers/javbus/test-url', { method: 'POST', body: JSON.stringify(payload) }, true, 60_000),
  testJavBusMirrors: (payload: { baseUrl: string; mirrorUrls?: string[]; cookie?: string; timeoutSeconds?: number; network?: ProviderNetworkSettings }) => request<JavBusMirrorBatchTestResult>('/api/settings/providers/javbus/test-mirrors', { method: 'POST', body: JSON.stringify(payload) }, true, 90_000),
  javBusHealth: () => request<MirrorHealthItem[]>('/api/settings/providers/javbus/health'),
  networkAutoStatus: (refresh = false) => request<AutoProxyStatus>(`/api/settings/network/auto-status${refresh ? '?refresh=true' : ''}`, undefined, true, 30_000),
  detectAutoNetwork: (payload?: { network?: ProviderNetworkSettings; forceRefresh?: boolean; autoSave?: boolean }) =>
    request<AutoProxyStatus>('/api/settings/network/auto-detect', { method: 'POST', body: JSON.stringify(payload ?? { forceRefresh: true, autoSave: true }) }, true, 30_000),
  providerDiagnostics: () => request<ProviderDiagnosticResult[]>('/api/settings/providers/diagnostics', { method: 'POST' }, true, 60_000),
  diagnosticsOverview: (refresh = false) => request<DiagnosticsOverview>('/api/settings/diagnostics/overview', refresh ? { method: 'POST' } : undefined, true, 60_000),
  providerDashboard: () => request<ProviderDashboardItem[]>('/api/developer/providers'),
  testProvider: (provider: string, code: string, bypassCache = false) => request<ProviderPlaygroundResult>('/api/developer/providers/test', { method: 'POST', body: JSON.stringify({ provider, code, bypassCache }) }, true, 120_000),
  clearProviderCache: () => request<{ clearedEntries: number; clearedAt: string }>('/api/developer/providers/cache/clear', { method: 'POST' }),
  ffmpegStatus: () => request<FfmpegToolStatus>('/api/plugins/ffmpeg/status'),
  ffmpegSettings: () => request<FfmpegPluginSettings>('/api/plugins/ffmpeg/settings'),
  saveFfmpegSettings: (value: FfmpegPluginSettings) => request<FfmpegPluginSettings>('/api/plugins/ffmpeg/settings', { method: 'PUT', body: JSON.stringify(value) }),
  installFfmpeg: () => request<import('@/types/settings').FfmpegInstallResult>('/api/plugins/ffmpeg/install', { method: 'POST' }, true, 300_000),
  personDetectionStatus: () => request<PersonDetectionStatus>('/api/plugins/ffmpeg/person-detection'),
  renameSettings: () => request<RenameSettings>('/api/settings/rename'),
  amaneStatus: () => request<AmaneToolStatus>('/api/plugins/amane/status'),
  movie: (id: number, signal?: AbortSignal) => request<MovieDetail>(`/api/videos/${id}`, undefined, true, bridgeRequestTimeoutMs, signal),
  reidentifyMovieNumber: (id: number) => request<MovieNumberUpdateResult>(`/api/videos/${id}/number/reidentify`, { method: 'POST' }),
  updateMovieNumber: (id: number, number: string) => request<MovieNumberUpdateResult>(`/api/videos/${id}/number`, { method: 'PUT', body: JSON.stringify({ number }) }),
  movieImages: (id: number, signal?: AbortSignal) => request<ImageAsset[]>(`/api/videos/${id}/images`, undefined, true, bridgeRequestTimeoutMs, signal),
  imageTicket: (resourceType: 'movie' | 'asset' | 'actor', resourceId: number) => request<{ token?: string; expiresAt?: string; hasImage?: boolean }>(`/api/resources/${resourceType}/${resourceId}/image-ticket`),
  movieImageTickets: (ids: number[]) => request<Record<string, { token?: string; expiresAt?: string }>>('/api/resources/movie/image-tickets', { method: 'POST', body: JSON.stringify({ ids }) }, true, bridgeRequestTimeoutMs, undefined, false),
  actorImageTickets: (ids: number[]) => request<Record<string, { token?: string; expiresAt?: string; hasImage?: boolean }>>('/api/resources/actor/image-tickets', { method: 'POST', body: JSON.stringify({ ids }) }, true, bridgeRequestTimeoutMs, undefined, false),
  assetImageTickets: (ids: number[]) => request<Record<string, { token?: string; expiresAt?: string }>>('/api/resources/asset/image-tickets', { method: 'POST', body: JSON.stringify({ ids }) }, true, bridgeRequestTimeoutMs, undefined, false),
  replaceMovieImage: (movieId: number, type: string, path: string) => request<ImageMutationResult>(`/api/videos/${movieId}/images/${encodeURIComponent(type)}/replace`, { method: 'POST', body: JSON.stringify({ path }) }),
  uploadMovieImage: (movieId: number, type: string, file: Blob, fileName: string, force = false) => { const form = new FormData(); form.append('file', file, fileName); return request<ImageMutationResult>(`/api/videos/${movieId}/images/${encodeURIComponent(type)}/upload${force ? '?force=true' : ''}`, { method: 'POST', body: form }, true, 120_000) },
  captureMovieGif: (movieId: number, startSeconds: number, durationSeconds = 5) => request<ImageMutationResult>(`/api/videos/${movieId}/images/gif/capture`, { method: 'POST', body: JSON.stringify({ startSeconds, durationSeconds }) }, true, 130_000),
  previewDeleteImage: (imageId: number) => request<{ imageId: number; type: string; fileName: string; path?: string; fileWillBeDeleted: boolean; confirmationToken: string; warnings: string[] }>(`/api/image-assets/${imageId}/delete-preview`),
  deleteImage: (imageId: number, confirmationToken: string) => request<ImageMutationResult>(`/api/image-assets/${imageId}/delete`, { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  movieMetadataEditor: (movieId: number, signal?: AbortSignal) => request<MovieMetadataEditorState>(`/api/videos/${movieId}/metadata-editor`, undefined, true, bridgeRequestTimeoutMs, signal),
  saveMovieMetadataEditor: (movieId: number, command: MovieMetadataEditorSaveCommand) => request<MovieMetadataEditorSaveResult>(`/api/videos/${movieId}/metadata-editor`, { method: 'PUT', body: JSON.stringify(command) }),
  parseMovieMetadataFromFilename: (movieId: number) => request<MovieMetadataFilenameParseResult>(`/api/videos/${movieId}/metadata-editor/parse-filename`, { method: 'POST' }),
  readMovieMetadataFromNfo: (movieId: number) => request<MovieMetadataNfoImportDraft>(`/api/videos/${movieId}/metadata-editor/read-nfo`, { method: 'POST' }),
  previewMovieMetadataNfo: (movieId: number, command: MovieMetadataEditorSaveCommand) => request<MovieMetadataNfoPreview>(`/api/videos/${movieId}/metadata-editor/nfo-preview`, { method: 'POST', body: JSON.stringify(command) }),
  replaceActorAvatar: (actorId: number, path: string, crop?: { x: number; y: number; width: number; height: number }) =>
    request<ImageMutationResult>(`/api/actors/${actorId}/image/replace`, {
      method: 'POST',
      body: JSON.stringify(crop
        ? { path, cropX: crop.x, cropY: crop.y, cropWidth: crop.width, cropHeight: crop.height }
        : { path }),
    }),
  uploadActorAvatar: (actorId: number, file: Blob, fileName: string, crop?: { x: number; y: number; width: number; height: number }) => {
    const form = new FormData()
    form.append('file', file, fileName)
    if (crop) {
      form.append('cropX', String(crop.x))
      form.append('cropY', String(crop.y))
      form.append('cropWidth', String(crop.width))
      form.append('cropHeight', String(crop.height))
    }
    return request<ImageMutationResult>(`/api/actors/${actorId}/image/upload`, { method: 'POST', body: form }, true, 120_000)
  },
  setActorAvatarFromMovie: (actorId: number, movieId: number, crop?: { x: number; y: number; width: number; height: number }) => request<ImageMutationResult>(`/api/actors/${actorId}/image/from-movie`, { method: 'POST', body: JSON.stringify({ movieId, ...(crop ? { cropX: crop.x, cropY: crop.y, cropWidth: crop.width, cropHeight: crop.height } : {}) }) }),
  setScreenshotAsDisplay: (movieId: number, imageId: number, confirmed = false, target: 'wall' | 'detail' | 'both' | 'still' = 'both') => request<ImageDisplaySelectionResult>(`/api/videos/${movieId}/images/${imageId}/set-display`, { method: 'POST', body: JSON.stringify({ confirmed, target }) }),
  coverCrop: (movieId: number) => request<CoverCrop>(`/api/videos/${movieId}/cover-crop`),
  coverCrops: (movieIds: number[], signal?: AbortSignal) => request<Record<string, CoverCrop>>(`/api/videos/cover-crops?ids=${movieIds.join(',')}`, undefined, true, bridgeRequestTimeoutMs, signal),
  setCoverCrop: (movieId: number, mode: CoverCrop['mode']) => request<CoverCrop>(`/api/videos/${movieId}/cover-crop`, { method: 'PUT', body: JSON.stringify({ mode }) }),
  generateMovieImage: (movieId: number, type: string, notifyGlobal = true, force = false) => request<ImageTaskLaunchResult>(`/api/videos/${movieId}/images/${encodeURIComponent(type)}/generate${force ? '?force=true' : ''}`, { method: 'POST' }, true, bridgeRequestTimeoutMs, undefined, notifyGlobal),
  imageCachePreview: () => request<ImageCachePreview>('/api/images/cache/cleanup-preview'),
  cleanupImageCache: (confirmationToken: string) => request<ImageCacheCleanupResult>('/api/images/cache/cleanup', { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  rebuildImageCache: () => request<ImageCacheRebuildLaunchResult>('/api/images/cache/rebuild', { method: 'POST' }),
  previewNfoExport: (movieId: number) => request<NfoPreview>(`/api/videos/${movieId}/nfo/export-preview`),
  exportNfo: (movieId: number, confirmationToken: string, separateWhenLocked = false) => request<NfoMutationResult>(`/api/videos/${movieId}/nfo/export?separateWhenLocked=${separateWhenLocked}`, { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  previewNfoImport: (movieId: number) => request<NfoPreview>(`/api/videos/${movieId}/nfo/import-preview`),
  importNfo: (movieId: number, confirmationToken: string) => request<NfoMutationResult>(`/api/videos/${movieId}/nfo/import`, { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  organizerDryRun: (
    movieIds: number[],
    fileNameTemplate: string,
    destinationDirectory?: string,
    rename?: RenameSettings,
    options?: {
      useRenameSettings?: boolean
      customFileNames?: Record<number, string>
      uncodedTemplate?: string
      skipUncodedMovies?: boolean
    },
  ) => request<OrganizerPreview>('/api/organizer/dry-run', {
    method: 'POST',
    body: JSON.stringify({
      movieIds,
      fileNameTemplate,
      destinationDirectory: destinationDirectory || null,
      informationSeparator: rename?.informationSeparator,
      listSeparator: rename?.listSeparator,
      trimTitle: rename?.trimTitle,
      uncodedTemplate: options?.uncodedTemplate,
      useRenameSettings: options?.useRenameSettings ?? false,
      customFileNames: options?.customFileNames,
      skipUncodedMovies: options?.skipUncodedMovies,
    }),
  }, true, movieIds.length > 200 ? 180_000 : 60_000),
  organizerAiShorten: (
    movieIds: number[],
    fileNameTemplate: string,
    destinationDirectory?: string,
    rename?: RenameSettings,
    options?: {
      useRenameSettings?: boolean
      uncodedTemplate?: string
      skipUncodedMovies?: boolean
    },
    mediaFileIds?: number[],
    signal?: AbortSignal,
  ) => request<OrganizerAiShortenResponse>('/api/organizer/ai-shorten', {
    method: 'POST',
    body: JSON.stringify({
      plan: {
        movieIds,
        fileNameTemplate,
        destinationDirectory: destinationDirectory || null,
        informationSeparator: rename?.informationSeparator,
        listSeparator: rename?.listSeparator,
        trimTitle: rename?.trimTitle,
        uncodedTemplate: options?.uncodedTemplate,
        useRenameSettings: options?.useRenameSettings ?? false,
        skipUncodedMovies: options?.skipUncodedMovies,
      },
      mediaFileIds,
    }),
  }, true, 120_000, signal, false),
  executeOrganizer: (
    taskId: number,
    confirmationToken: string,
    options?: {
      syncCleanTitles?: boolean
      linkDetectedActors?: boolean
      learnRules?: OrganizerLearnRule[]
      skipConflicts?: boolean
      excludedMediaFileIds?: number[]
    },
  ) => request<OrganizerLaunchResult>(`/api/organizer/${taskId}/execute`, {
    method: 'POST',
    body: JSON.stringify({
      confirmationToken,
      syncCleanTitles: options?.syncCleanTitles ?? false,
      linkDetectedActors: options?.linkDetectedActors ?? false,
      learnRules: options?.learnRules,
      skipConflicts: options?.skipConflicts ?? false,
      excludedMediaFileIds: options?.excludedMediaFileIds,
    }),
  }, true, 60_000),
  startMetadataRepairDryRun: (value: MetadataRepairScanCommand) => request<MetadataRepairLaunchResult>('/api/metadata/repair/dry-run', { method: 'POST', body: JSON.stringify(value) }),
  metadataRepair: (taskId: number, signal?: AbortSignal) => request<MetadataRepairPreview>(`/api/metadata/repair/${taskId}`, undefined, true, 30_000, signal),
  executeMetadataRepair: (taskId: number, confirmationToken: string) => request<MetadataRepairLaunchResult>(`/api/metadata/repair/${taskId}/execute`, { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  previewDuplicateDelete: (groups: DuplicateDeleteGroupCommand[], mode: 'metadata' | 'media' | 'permanent' = 'permanent', deleteDatabaseInfo = true) =>
    request<DuplicateDeletePreview>('/api/organizer/duplicates/preview-delete', { method: 'POST', body: JSON.stringify({ groups, mode, deleteDatabaseInfo }) }, true, 60_000),
  executeDuplicateDelete: (groups: DuplicateDeleteGroupCommand[], mode: 'metadata' | 'media' | 'permanent', deleteDatabaseInfo: boolean, confirmationToken: string, confirmOriginalMedia = false, confirmCount?: number) =>
    request<SafeDeleteLaunchResult>('/api/organizer/duplicates/execute-delete', { method: 'POST', body: JSON.stringify({ groups, mode, deleteDatabaseInfo, confirmationToken, confirmOriginalMedia, confirmCount }) }),
  renameKeptDuplicate: (payload: RenameKeptDuplicateCommand) =>
    request<RenameKeptDuplicateResult>('/api/duplicates/rename-kept', { method: 'POST', body: JSON.stringify(payload) }),
  searchMovieSyncCandidates: (id: number, query?: string, source?: string) => {
    const params = new URLSearchParams()
    if (query?.trim()) params.set('query', query.trim())
    if (source?.trim()) params.set('source', source.trim())
    const suffix = params.toString()
    return request<MetadataCandidateSearchResult>(`/api/videos/${id}/sync/candidates${suffix ? `?${suffix}` : ''}`, undefined, true, 45_000)
  },
  fetchCandidateCoverBlob: async (coverToken: string, signal?: AbortSignal): Promise<Blob | null> => {
    const clean = coverToken.trim()
    if (!clean) return null
    const headers = new Headers()
    if (clientRuntime?.serverMode !== 'Remote') {
      const token = await sessionToken()
      if (token) headers.set('X-LMM-Session', token)
    }
    const response = await fetch(`${serverOrigin()}/api/videos/sync/candidate-cover/${encodeURIComponent(clean)}`, { headers, signal })
    if (!response.ok) return null
    return await response.blob()
  },
  applyMovieSyncCandidate: (id: number, command: ApplyMetadataCandidateCommand) => request<ScanLaunchResult>(`/api/videos/${id}/sync/candidate`, { method: 'POST', body: JSON.stringify(command) }),
  previewSidecarImport: (options: import('@/types/media').SidecarImportOptions) => request<import('@/types/media').SidecarImportPreview>('/api/metadata/sidecar-import/preview', { method: 'POST', body: JSON.stringify(options) }, true, 120_000),
  executeSidecarImport: (confirmationToken: string) => request<import('@/types/media').SidecarImportLaunchResult>('/api/metadata/sidecar-import/execute', { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  sidecarImportStatus: (taskId: number, signal?: AbortSignal) => request<import('@/types/media').SidecarImportTaskStatus>(`/api/metadata/sidecar-import/${taskId}`, undefined, true, bridgeRequestTimeoutMs, signal),
  cancelSidecarImport: (taskId: number) => request<TaskMutationResult>(`/api/metadata/sidecar-import/${taskId}/cancel`, { method: 'POST' }),
  enqueueWebEnrich: (movieIds: number[], skipAttempted = false) => request<{ count: number; taskIds: number[]; message: string; skippedAttempted?: number }>('/api/metadata/web-enrich', { method: 'POST', body: JSON.stringify({ movieIds, skipAttempted }) }),
  syncMovie: (id: number, source?: 'Amane' | 'MetaTube' | 'JavBus', deepRetry = false) => {
    const query = new URLSearchParams()
    if (source) query.set('source', source)
    if (deepRetry) query.set('deepRetry', 'true')
    const suffix = query.toString()
    return request<ScanLaunchResult>(`/api/videos/${id}/sync${suffix ? `?${suffix}` : ''}`, { method: 'POST' })
  },
  rescrapeMovie: (id: number) => request<ScanLaunchResult>(`/api/videos/${id}/rescrape`, { method: 'POST' }),
  neighbors: (id: number, filters: AdvancedSearchFilters = { query: '' }, signal?: AbortSignal) => request<NeighborResult>(`/api/videos/${id}/neighbors?${searchParams(filters, false)}`, undefined, true, bridgeRequestTimeoutMs, signal),
  search: (query: string, limit = 12, entitiesOnly = false, signal?: AbortSignal) => {
    const params = new URLSearchParams({ q: query, limit: String(limit) })
    if (entitiesOnly) params.set('entitiesOnly', 'true')
    return request<GlobalSearchResult>(`/api/search?${params}`, undefined, true, bridgeRequestTimeoutMs, signal)
  },
  libraries: () => cachedGet('/api/libraries', 30_000, () => request<MediaLibrary[]>('/api/libraries')),
  runtimeStorage: (signal?: AbortSignal) => request<RuntimeStorageInfo>('/api/runtime/storage', undefined, true, bridgeRequestTimeoutMs, signal),
  fnosPathMappings: (signal?: AbortSignal) => request<FnosPathDisplayMappings>('/api/platform/fnos/path-mappings', undefined, true, bridgeRequestTimeoutMs, signal),
  describeFnosMediaFolder: (path: string) => request<FnosMediaPathSelection>(`/api/platform/fnos/media-folder?${new URLSearchParams({ path })}`),
  resolveFnosMediaFolder: (path: string) => request<FnosMediaPathSelection>('/api/platform/fnos/media-folder/resolve', { method: 'POST', body: JSON.stringify({ path }) }),
  fnosScraperStatus: (refresh = false, signal?: AbortSignal) => request<FnosScraperDeployStatus>(`/api/platform/fnos/scrapers/status${refresh ? '?refresh=true' : ''}`, undefined, true, bridgeRequestTimeoutMs, signal),
  fnosScraperAction: (command: FnosScraperDeployCommand) => request<FnosScraperDeployStatus>('/api/platform/fnos/scrapers/action', { method: 'POST', body: JSON.stringify(command) }),
  fnosScraperSyncSettings: () => request<FnosScraperSettingsSyncResult>('/api/platform/fnos/scrapers/sync-settings', { method: 'POST' }),
  getFnosScraperLogs: (service: 'amane' | 'metatube' | string, tail = 50, signal?: AbortSignal) =>
    request<FnosScraperLogs>(`/api/platform/fnos/scrapers/logs?${new URLSearchParams({ service, tail: String(Math.max(1, Math.min(200, tail))) })}`, { signal }),
  mediaDirectories: (path = '/media') => request<MediaDirectoryListing>(`/api/media-directories?${new URLSearchParams({ path })}`),
  createLibrary: (value: LibraryInput) => request<LibraryMutationResult>('/api/libraries', { method: 'POST', body: JSON.stringify(value) }),
  updateLibrary: (libraryId: number, value: LibraryInput) => request<LibraryMutationResult>(`/api/libraries/${libraryId}`, { method: 'PUT', body: JSON.stringify(value) }),
  previewDeleteLibrary: (libraryId: number) => request<LibraryDeletePreview>(`/api/libraries/${libraryId}/delete-preview`),
  deleteLibrary: (libraryId: number, confirmationToken: string, removeExclusiveMovies = false) => request<LibraryMutationResult>(`/api/libraries/${libraryId}/delete`, { method: 'POST', body: JSON.stringify({ confirmationToken, removeExclusiveMovies }) }),
  previewLibraryMissingCleanup: (libraryId: number) => request<LibraryMissingCleanupPreview>(`/api/libraries/${libraryId}/missing-cleanup-preview`),
  cleanupLibraryMissing: (libraryId: number, confirmationToken: string) => request<LibraryMissingCleanupResult>(`/api/libraries/${libraryId}/missing-cleanup`, { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  scanLibrary: (libraryId: number, fullScan = false, autoSync = true, forceRefresh = false) => request<ScanLaunchResult>(`/api/libraries/${libraryId}/scan`, { method: 'POST', body: JSON.stringify({ fullScan, autoSync, forceRefresh }) }),
  scanAllLibraries: (fullScan = false, autoSync = true, forceRefresh = false) => request<ScanLaunchResult>('/api/libraries/scan-all', { method: 'POST', body: JSON.stringify({ fullScan, autoSync, forceRefresh }) }),
  storageLayoutOnboarding: () => request<StorageLayoutOnboardingStatus>('/api/settings/storage-layout/onboarding', undefined, true, 15_000, undefined, false),
  previewStorageLayoutMigration: (command: { libraryId: number; targetMode: 'centralized' | 'per_movie_folder'; includeVideos?: boolean }) =>
    request<StorageLayoutMigrationPreview>('/api/storage-layout/migration/preview', { method: 'POST', body: JSON.stringify({ libraryId: command.libraryId, targetMode: command.targetMode, includeVideos: command.includeVideos ?? true }) }, true, 120_000),
  executeStorageLayoutMigration: (command: { libraryId: number; targetMode: 'centralized' | 'per_movie_folder'; includeVideos: boolean; confirmationToken: string; skipConflicts?: boolean }) =>
    request<StorageLayoutMigrationLaunchResult>('/api/storage-layout/migration/execute', { method: 'POST', body: JSON.stringify({ libraryId: command.libraryId, targetMode: command.targetMode, includeVideos: command.includeVideos, confirmationToken: command.confirmationToken, skipConflicts: command.skipConflicts ?? true }) }, true, 60_000),
  task: (taskId: number, signal?: AbortSignal) => request<TaskItem>(`/api/tasks/${taskId}`, undefined, true, bridgeRequestTimeoutMs, signal),
  tasksPage: (limit = 50, offset = 0, status = 'all', types = '', signal?: AbortSignal, timeoutMs = bridgeRequestTimeoutMs, transientRetries = 2) => request<{ items: TaskItem[]; total: number; limit: number; offset: number; counts: { type: string; status: string; count: number }[] }>(`/api/tasks/page?${new URLSearchParams({ limit: String(limit), offset: String(offset), status, types })}`, undefined, true, timeoutMs, signal, true, transientRetries),
  taskLogs: (taskId: number, limit = 200, signal?: AbortSignal, beforeId?: number) => request<TaskLogItem[]>(`/api/tasks/${taskId}/logs?limit=${limit}${beforeId ? `&beforeId=${beforeId}` : ''}`, undefined, true, bridgeRequestTimeoutMs, signal),
  pauseTask: (taskId: number, localUpdate = false) => request<TaskMutationResult>(`/api/tasks/${taskId}/pause`, { method: 'POST' }, true, bridgeRequestTimeoutMs, undefined, !localUpdate),
  resumeTask: (taskId: number, localUpdate = false) => request<TaskMutationResult>(`/api/tasks/${taskId}/resume`, { method: 'POST' }, true, bridgeRequestTimeoutMs, undefined, !localUpdate),
  cancelTask: (taskId: number, localUpdate = false) => request<TaskMutationResult>(`/api/tasks/${taskId}/cancel`, { method: 'POST' }, true, bridgeRequestTimeoutMs, undefined, !localUpdate),
  cancelTasks: (taskIds: number[]) => request<{ count: number; message: string }>('/api/tasks/batch/cancel', { method: 'POST', body: JSON.stringify(taskIds) }),
  retryTasks: (taskIds: number[]) => request<{ count: number; message: string }>('/api/tasks/batch/retry', { method: 'POST', body: JSON.stringify(taskIds) }),
  cancelSyncTasks: (taskIds: number[]) => request<{ count: number; message: string }>('/api/tasks/batch/cancel-sync', { method: 'POST', body: JSON.stringify(taskIds) }),
  retryTask: (taskId: number, localUpdate = false) => request<ScanLaunchResult>(`/api/tasks/${taskId}/retry`, { method: 'POST' }, true, bridgeRequestTimeoutMs, undefined, !localUpdate),
  deleteTask: (taskId: number) => request<TaskCleanupResult>(`/api/tasks/${taskId}`, { method: 'DELETE' }),
  cleanupTasks: (status: string, types?: string) => request<TaskCleanupResult>('/api/tasks/cleanup', { method: 'POST', body: JSON.stringify({ status, types }) }),
  pauseQueuedTasks: () => request<TaskCleanupResult>('/api/tasks/pause-queued', { method: 'POST' }),
  resumePausedTasks: () => request<TaskCleanupResult>('/api/tasks/resume-paused', { method: 'POST' }),
  entitiesAll: (search = '', sort = 'count', limit = 48, offset = 0, libraryId?: number, types?: string, favoriteOnly = false) => {
    const query = new URLSearchParams({ search, sort, limit: String(limit), offset: String(offset) })
    if (libraryId) query.set('libraryId', String(libraryId))
    if (types) query.set('types', types)
    if (favoriteOnly) query.set('favoriteOnly', 'true')
    const path = `/api/entities/all?${query}`
    return cachedGet(path, 15_000, () => request<AllEntitiesPageResult>(path))
  },
  entities: (type: 'actors' | 'directors' | 'series' | 'studios' | 'genres' | 'tags' | 'custom-tags' | 'movie-tags', search = '', sort = 'count', limit = 48, offset = 0, libraryId?: number, categoryId?: number, favoriteOnly = false) => {
    const query = new URLSearchParams({ search, sort, limit: String(limit), offset: String(offset) })
    if (libraryId) query.set('libraryId', String(libraryId))
    if (categoryId !== undefined && categoryId !== 0) query.set('categoryId', String(categoryId))
    if (favoriteOnly) query.set('favoriteOnly', 'true')
    const path = `/api/entities/${type}?${query}`
    return cachedGet(path, 15_000, () => request<EntityPageResult>(path))
  },
  setEntityFavorite: (entityType: FavoriteEntityType, entityId: number, favorite: boolean) =>
    request<EntityFavoriteResult>(`/api/favorites/entities/${entityType}/${entityId}`, {
      method: 'PUT',
      body: JSON.stringify({ favorite }),
    }),
  actor: (id: number) => request<ActorDetail>(`/api/actors/${id}`),
  actorProfilePreview: (id: number, source?: 'Minnano' | 'Wikipedia JP') => request<ActorProfilePreview>(`/api/actors/${id}/profile-preview${source ? `?${new URLSearchParams({ source })}` : ''}`, undefined, true, 90_000),
  applyActorProfile: (id: number, candidate: ActorProfileCandidate) => request<{ actorId: number; updatedFields: string[]; conflicts: string[] }>(`/api/actors/${id}/profile-apply`, { method: 'POST', body: JSON.stringify(candidate) }),
  completeActorProfiles: (allActors = false, search = '', limit = 24) => request<ActorProfileCompleteLaunchResult>('/api/actors/profile-complete', { method: 'POST', body: JSON.stringify({ search, limit, allActors }) }),
  completeSingleActorProfile: (actorId: number) => request<ActorProfileCompleteLaunchResult>('/api/actors/profile-complete', { method: 'POST', body: JSON.stringify({ actorId }) }),
  refreshActorAvatar: (id: number) => request<ActorAvatarRefreshResult>(`/api/actors/${id}/avatar/refresh`, { method: 'POST' }, true, 60_000),
  advancedSearch: (filters: AdvancedSearchFilters, signal?: AbortSignal) => {
    const path = `/api/search/advanced?${searchParams(filters)}`
    const cacheKey = `${serverOrigin()}|${path}`
    return abortableCache.getOrFetch(
      cacheKey,
      60_000,
      sharedSignal => request<MediaPageResult>(path, undefined, true, bridgeRequestTimeoutMs, sharedSignal),
      signal,
    )
  },
  folderPage: (libraryId: number, path = '', sort = 'folderNameAsc', limit = 48, offset = 0, signal?: AbortSignal) => {
    const requestPath = `/api/libraries/${libraryId}/folder-page?${new URLSearchParams({ path, sort, limit: String(limit), offset: String(offset) })}`
    const cacheKey = `${serverOrigin()}|${requestPath}`
    return abortableCache.getOrFetch(
      cacheKey,
      60_000,
      sharedSignal => request<import('@/types/media').FolderPageResult>(requestPath, undefined, true, bridgeRequestTimeoutMs, sharedSignal),
      signal,
    )
  },
  folderCollectionDetail: (libraryId: number, path: string, options: { subfolder?: string; query?: string; ratingFilter?: string; imageStatus?: string; sort?: string; limit?: number; offset?: number } = {}, signal?: AbortSignal) => {
    const query = new URLSearchParams({ path })
    if (options.subfolder) query.set('subfolder', options.subfolder)
    if (options.query) query.set('q', options.query)
    if (options.ratingFilter && options.ratingFilter !== 'all') query.set('ratingFilter', options.ratingFilter)
    if (options.imageStatus && options.imageStatus !== 'all') query.set('imageStatus', options.imageStatus)
    if (options.sort) query.set('sort', options.sort)
    query.set('limit', String(options.limit ?? 48))
    query.set('offset', String(options.offset ?? 0))
    const requestPath = `/api/libraries/${libraryId}/folder-collection?${query}`
    const cacheKey = `${serverOrigin()}|${requestPath}`
    return abortableCache.getOrFetch(
      cacheKey,
      60_000,
      sharedSignal => request<import('@/types/media').FolderCollectionDetail>(requestPath, undefined, true, bridgeRequestTimeoutMs, sharedSignal),
      signal,
    )
  },
  folderCollectionMovieIds: (libraryId: number, path: string, options: { subfolder?: string; query?: string; ratingFilter?: string; imageStatus?: string; sort?: string } = {}, signal?: AbortSignal) => {
    const query = new URLSearchParams({ path })
    if (options.subfolder) query.set('subfolder', options.subfolder)
    if (options.query) query.set('q', options.query)
    if (options.ratingFilter && options.ratingFilter !== 'all') query.set('ratingFilter', options.ratingFilter)
    if (options.imageStatus && options.imageStatus !== 'all') query.set('imageStatus', options.imageStatus)
    if (options.sort) query.set('sort', options.sort)
    return request<{ total: number; movieIds: number[] }>(`/api/libraries/${libraryId}/folder-collection-ids?${query}`, undefined, true, 60_000, signal)
  },
  setFolderCollectionCover: (libraryId: number, path: string, movieId: number) =>
    request<{ libraryId: number; folderPath: string; customCoverMovieId: number | null; message: string }>(`/api/libraries/${libraryId}/folder-collection/cover`, { method: 'PUT', body: JSON.stringify({ path, movieId }) }),
  clearFolderCollectionCover: (libraryId: number, path: string) =>
    request<{ libraryId: number; folderPath: string; customCoverMovieId: number | null; message: string }>(`/api/libraries/${libraryId}/folder-collection/cover?${new URLSearchParams({ path })}`, { method: 'DELETE' }),
  folderMovieIds: (libraryId: number, path = '', signal?: AbortSignal) =>
    request<{ total: number; movieIds: number[] }>(`/api/libraries/${libraryId}/folder-ids?${new URLSearchParams({ path })}`, undefined, true, 60_000, signal),
  filteredMovieIds: (filters: AdvancedSearchFilters, signal?: AbortSignal) =>
    request<{ total: number; movieIds: number[] }>('/api/search/filtered-ids', { method: 'POST', body: JSON.stringify(filters) }, true, 60_000, signal),
  randomMovie: (filters: AdvancedSearchFilters) => request<RandomMovieResult>(`/api/search/random?${searchParams(filters)}`),
  metadataOverview: () => request<MetadataOverview>('/api/metadata/overview'),
  duplicates: (rule: 'all' | 'code' | 'path' | 'hash' = 'all', limit = 100) => request<DuplicateResults>(`/api/duplicates?${new URLSearchParams({ rule, limit: String(limit) })}`),
  multiFileDuplicates: (params?: { bucket?: string; edition?: string; libraryId?: number; keepStrategy?: 'quality' | 'earliest'; limit?: number }, signal?: AbortSignal) => {
    const query = new URLSearchParams()
    if (params?.bucket) query.set('bucket', params.bucket)
    if (params?.edition) query.set('edition', params.edition)
    if (params?.libraryId && params.libraryId > 0) query.set('libraryId', String(params.libraryId))
    if (params?.keepStrategy) query.set('keepStrategy', params.keepStrategy)
    if (params?.limit) query.set('limit', String(params.limit))
    return request<MultiFileDuplicateResults>(`/api/duplicates/multi-file?${query.toString()}`, undefined, true, bridgeRequestTimeoutMs, signal)
  },
  clearSuspectPartIndex: (movieIds: number[], mediaFileIds?: number[]) =>
    request<ClearSuspectPartIndexResult>('/api/duplicates/multi-file/clear-part-index', {
      method: 'POST',
      body: JSON.stringify({ movieIds, mediaFileIds: mediaFileIds?.length ? mediaFileIds : null }),
    }),
  verifyMultiFileDuplicates: (movieIds: number[], maxDistance = 10) =>
    request<MultiFileVisualVerifyResult>('/api/duplicates/multi-file/visual-verify', {
      method: 'POST',
      body: JSON.stringify({ movieIds, maxDistance }),
    }, true, 120_000, undefined, false),
  startVisualDuplicateScan: (payload?: { scope?: 'uncoded' | 'all'; libraryId?: number; maxDistance?: number; mode?: 'fast' | 'cross' | 'deep'; concurrency?: number }) =>
    request<VisualDuplicateStatus>('/api/duplicates/visual/scan', { method: 'POST', body: JSON.stringify(payload ?? {}) }, true, 30_000, undefined, false),
  visualDuplicateStatus: (signal?: AbortSignal) =>
    request<VisualDuplicateStatus>('/api/duplicates/visual/status', undefined, true, bridgeRequestTimeoutMs, signal, false),
  cancelVisualDuplicateScan: () =>
    request<VisualDuplicateStatus>('/api/duplicates/visual/cancel', { method: 'POST' }, true, bridgeRequestTimeoutMs, undefined, false),
  maintenanceReport: (limit = 50, offset = 0) => request<MaintenanceReport>(`/api/maintenance/report?${new URLSearchParams({ limit: String(limit), offset: String(offset) })}`),
  actorProfileIssues: (signal?: AbortSignal) => request<import('@/types/media').MaintenanceIssue[]>('/api/maintenance/actor-profile-issues', undefined, true, bridgeRequestTimeoutMs, signal),
  movieIssues: (signal?: AbortSignal) => request<import('@/types/media').MaintenanceIssue[]>('/api/maintenance/movie-issues', undefined, true, bridgeRequestTimeoutMs, signal),
  smartOrganization: (category?: SmartOrganizationCategoryKey, limit = 200, signal?: AbortSignal, refresh = false) => readSmartOrganization(category, limit, signal, refresh),
  ignoreMetadataIssues: (movieIds: number[]) => request<import('@/types/media').MetadataHealthIgnoreResult>('/api/smart-organization/metadata/ignore', { method: 'POST', body: JSON.stringify({ movieIds }) }),
  unignoreMetadataIssues: (movieIds: number[]) => request<import('@/types/media').MetadataHealthIgnoreResult>('/api/smart-organization/metadata/unignore', { method: 'POST', body: JSON.stringify({ movieIds }) }),
  previewBatchNumberRepair: (libraryId?: number, includeScraped = false) => request<import('@/types/media').BatchNumberRepairPreview>('/api/maintenance/number-repair/preview', { method: 'POST', body: JSON.stringify({ libraryId: libraryId || null, includeScraped }) }),
  executeBatchNumberRepair: (confirmationToken: string, movieIds?: number[], applySuffixTags = true) => request<import('@/types/media').BatchNumberRepairExecuteResult>('/api/maintenance/number-repair/execute', { method: 'POST', body: JSON.stringify({ confirmationToken, movieIds: movieIds ?? null, applySuffixTags }) }),
  backfillFilenameSuffixTags: (libraryId?: number) => request<import('@/types/media').FilenameSuffixBackfillResult>('/api/tags/apply-filename-suffixes', { method: 'POST', body: JSON.stringify({ libraryId: libraryId || null }) }, true, 5 * 60_000),
  repairSmartImages: (movieIds: number[], all = false) => request<import('@/types/media').SmartImageRepairTask[]>('/api/smart-organization/images/repair', { method: 'POST', body: JSON.stringify({ movieIds, all }) }, true, bridgeRequestTimeoutMs, undefined, false),
  smartImageRepairStates: (taskIds: number[], signal?: AbortSignal) => request<import('@/types/media').SmartImageRepairTask[]>('/api/smart-organization/images/repair-state', { method: 'POST', body: JSON.stringify(taskIds) }, true, bridgeRequestTimeoutMs, signal, false),
  controlQueuedImageRepairs: (taskIds: number[], action: 'pause' | 'resume' | 'cancel') => request<{ count: number; message: string }>('/api/smart-organization/images/repair-control', { method: 'POST', body: JSON.stringify({ taskIds, action }) }, true, bridgeRequestTimeoutMs, undefined, false),
  backfillSmartScreenshots: (movieIds?: number[], maxCount = 50) => request<import('@/types/media').SmartScreenshotBackfillResult>('/api/smart-organization/images/backfill-screenshots', { method: 'POST', body: JSON.stringify({ movieIds: movieIds?.length ? movieIds : null, maxCount }) }, true, 60_000),
  probeMedia: (id: number) => request<unknown>(`/api/media/${id}/probe`, { method: 'POST' }, true, 120_000, undefined, false),
  accessLockStatus: () => request<AccessLockStatus>('/api/access-lock/status', undefined, true, 8_000, undefined, false, 3),
  accessLockUnlock: (password: string, remember: boolean) => request<AccessLockResult>('/api/access-lock/unlock', { method: 'POST', body: JSON.stringify({ password, remember }) }, true, 15_000, undefined, false),
  accessLockReset: (securityAnswer: string, newPassword: string, confirmPassword: string) => request<AccessLockResult>('/api/access-lock/reset', { method: 'POST', body: JSON.stringify({ securityAnswer, newPassword, confirmPassword }) }, true, 15_000, undefined, false),
  accessLockConfigure: (password: string, confirmPassword: string, securityQuestion: string, securityAnswer: string, currentPassword?: string) => request<AccessLockResult>('/api/access-lock/configure', { method: 'POST', body: JSON.stringify({ password, confirmPassword, securityQuestion, securityAnswer, currentPassword }) }, true, 15_000, undefined, false),
  accessLockDisable: (currentPassword?: string) => request<AccessLockResult>('/api/access-lock/disable', { method: 'POST', body: JSON.stringify({ currentPassword }) }, true, 15_000, undefined, false),
  accessLockLock: () => request<AccessLockResult>('/api/access-lock/lock', { method: 'POST' }, true, 8_000, undefined, false),
  remoteConnections: () => request<RemoteConnection[]>('/api/remote-connections'),
  createRemoteConnection: (command: RemoteConnectionCommand) => request<RemoteConnection>('/api/remote-connections', { method: 'POST', body: JSON.stringify(command) }),
  updateRemoteConnection: (id: number, command: RemoteConnectionCommand) => request<RemoteConnection>(`/api/remote-connections/${id}`, { method: 'PUT', body: JSON.stringify(command) }),
  deleteRemoteConnection: (id: number) => request<{ message: string }>(`/api/remote-connections/${id}`, { method: 'DELETE' }),
  testRemoteConnection: (id: number, networkPolicy?: 'direct' | 'proxy') => request<RemoteConnectionTestResult>(`/api/remote-connections/${id}/test${networkPolicy ? `?networkPolicy=${networkPolicy}` : ''}`, { method: 'POST' }, true, 60_000),
  testRemoteConnectionDraft: (command: RemoteConnectionCommand) => request<RemoteConnectionTestResult>('/api/remote-connections/test', { method: 'POST', body: JSON.stringify(command) }, true, 60_000),
  browseRemoteConnection: (id: number, path: string, refresh = false, forceRefresh = false, networkPolicy?: string, page = 1, pageSize = 200) => {
    const query = new URLSearchParams({ path, page: String(page), pageSize: String(pageSize), refresh: String(refresh), forceRefresh: String(forceRefresh) })
    if (networkPolicy) query.set('networkPolicy', networkPolicy)
    return request<RemoteDirectoryPage>(`/api/remote-connections/${id}/browse?${query.toString()}`)
  },
  playSource: (dataId: number) => request<PlaybackSource>(`/api/videos/${dataId}/play-source`),
  playSourceFile: (dataId: number, mediaFileId: number) => request<PlaybackSource>(`/api/videos/${dataId}/media-files/${mediaFileId}/play-source`),
  streamTicket: (dataId: number) => request<{
    token: string
    expiresAt: string
    url: string
    playbackMode?: 'direct' | 'hls-mp4-ctts' | 'hls-remux' | 'hls-transcode'
    hlsUrl?: string
    transcodeHlsUrl?: string
    durationSeconds?: number
    repairReason?: string
  }>(`/api/videos/${dataId}/stream-ticket`),
  streamTicketFile: (dataId: number, mediaFileId: number) => request<{
    token: string
    expiresAt: string
    url: string
    playbackMode?: 'direct' | 'hls-mp4-ctts' | 'hls-remux' | 'hls-transcode'
    hlsUrl?: string
    transcodeHlsUrl?: string
    durationSeconds?: number
    repairReason?: string
  }>(`/api/videos/${dataId}/media-files/${mediaFileId}/stream-ticket`),
  streamTicketState: (token: string, resourceId: number) => request<{ requested: boolean }>('/api/videos/stream-ticket-state',
    { method: 'POST', body: JSON.stringify({ token, resourceId }) }, true, 5000, undefined, false, 0),
  videoSeekPreview: (dataId: number, mediaFileId?: number, durationSeconds?: number, signal?: AbortSignal) => {
    const params = new URLSearchParams()
    if (mediaFileId && mediaFileId > 0) params.set('mediaFileId', String(mediaFileId))
    if (durationSeconds && Number.isFinite(durationSeconds) && durationSeconds > 0) {
      params.set('duration', String(Math.round(durationSeconds)))
    }
    const qs = params.toString()
    return request<SeekPreviewInfo>(`/api/videos/${dataId}/seek-preview${qs ? `?${qs}` : ''}`, undefined, true, bridgeRequestTimeoutMs, signal, false)
  },
  cloudSubtitles: (dataId: number, mediaFileId?: number, signal?: AbortSignal) =>
    request<VideoSubtitleList>(`/api/media/${dataId}/cloud-subtitles?mediaFileId=${mediaFileId ?? 0}`, undefined, true, 15_000, signal, false),
  videoSubtitles: (dataId: number, mediaFileId?: number, signal?: AbortSignal) => {
    const query = mediaFileId && mediaFileId > 0 ? `?mediaFileId=${mediaFileId}` : ''
    return request<VideoSubtitleList>(`/api/videos/${dataId}/subtitles${query}`, undefined, true, bridgeRequestTimeoutMs, signal, false)
  },
  uploadVideoSubtitle: (dataId: number, file: File, mediaFileId?: number) => {
    const query = mediaFileId && mediaFileId > 0 ? `?mediaFileId=${mediaFileId}` : ''
    const form = new FormData()
    form.append('file', file, file.name)
    return request<VideoSubtitleList>(`/api/videos/${dataId}/subtitles${query}`, { method: 'POST', body: form }, true, 60_000)
  },
  deleteVideoSubtitle: (dataId: number, fileName: string, mediaFileId?: number) => {
    const query = mediaFileId && mediaFileId > 0 ? `?mediaFileId=${mediaFileId}` : ''
    return request<VideoSubtitleList>(`/api/videos/${dataId}/subtitles/${encodeURIComponent(fileName)}${query}`, { method: 'DELETE' })
  },
  clientPlaybackSettings: () => invoke<ClientPlaybackSettings>('get_client_playback'),
  saveClientPlaybackSettings: (settings: ClientPlaybackSettings) => invoke<ClientPlaybackSettings>('save_client_playback', { settings }),
  savePlaybackSettings: (settings: UnifiedSettings['playback']) => request<UnifiedSettings['playback']>('/api/settings/playback/preferences', { method: 'PUT', body: JSON.stringify(settings) }),
  saveClientRuntime,
  openMedia: (playerPath: string, source: string, extension = '.mp4', remote = false) => invoke<void>('open_media', { playerPath, source, extension, remote }),
  recordPlayback: (dataId: number, value: PlaybackRecordCommand) => request<{ recorded: boolean }>(`/api/videos/${dataId}/playback-record`, { method: 'POST', body: JSON.stringify(value) }),
  savePlaybackPosition: (dataId: number, positionSeconds: number) => request<{ saved: boolean }>(`/api/videos/${dataId}/playback-position`, { method: 'PUT', body: JSON.stringify({ positionSeconds }) }),
  setUserState: (movieId: number, value: { favorite?: boolean; rating?: number; clearRating?: boolean }) =>
    request<MutationResult>(`/api/videos/${movieId}/state`, { method: 'PATCH', body: JSON.stringify(value) }),
  setBatchRating: (movieIds: number[], rating?: number, clearRating = false) => request<MutationResult>('/api/videos/batch/rating', { method: 'POST', body: JSON.stringify({ movieIds, rating: rating ?? null, clearRating }) }, true, movieIds.length > 200 ? 60_000 : bridgeRequestTimeoutMs),
  createBatchSync: (movieIds: number[], deepRetry = false) => request<SyncBatchLaunchResult>(
    `/api/videos/batch/sync${deepRetry ? '?deepRetry=true' : ''}`,
    { method: 'POST', body: JSON.stringify(movieIds) },
    true,
    movieIds.length > 200 ? 60_000 : bridgeRequestTimeoutMs,
  ),
  syncBatchProgress: (taskIds: number[], signal?: AbortSignal) => request<SyncBatchProgress>('/api/videos/batch/sync-progress', { method: 'POST', body: JSON.stringify({ taskIds }) }, true, bridgeRequestTimeoutMs, signal, false),
  previewFilteredSync: (filters: AdvancedSearchFilters) => request<FilteredMovieSyncPreview>('/api/videos/filter-sync/preview', { method: 'POST', body: JSON.stringify(filters) }),
  createFilteredSync: (filters: AdvancedSearchFilters) => request<FilteredMovieSyncResult>('/api/videos/filter-sync', { method: 'POST', body: JSON.stringify(filters) }),
  createFilteredScreenshots: (filters: AdvancedSearchFilters, options?: { allowCloud?: boolean; cloudMode?: 'cover' | 'normal' }) => request<FilteredMovieSyncResult>('/api/videos/filter-images/screenshot', { method: 'POST', body: JSON.stringify({ ...filters, ...(options ?? {}) }) }),
  enqueueCloudLibraryScreenshots: (libraryId: number, mode: 'cover' | 'normal' = 'cover', maxCount = 50) => request<import('@/types/media').CloudLibraryScreenshotBatchResult>(`/api/libraries/${libraryId}/cloud-screenshots`, { method: 'POST', body: JSON.stringify({ mode, maxCount }) }, true, 60_000),
  orphanMovieRecordCount: () => request<{ count: number }>('/api/orphan-resources/movie-records/count'),
  previewOrphanMovieRecords: () => request<{
    orphanMovieCount: number
    orphanFileCount: number
    totalCount: number
    confirmationToken: string
    items: Array<{ movieId: number; code: string; title: string; mediaFileId: number; filePath: string; staleLibraryId: number; willRemoveMovie: boolean }>
    message: string
  }>('/api/orphan-resources/movie-records/preview', { method: 'POST' }),
  cleanupOrphanMovieRecords: (confirmationToken: string) => request<{ removedMovies: number; removedFiles: number; removed: number; message: string }>('/api/orphan-resources/movie-records/cleanup', { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  orphanSummary: () => request<import('@/types/media').OrphanResourceSummary>('/api/orphan-resources/summary'),
  orphanResources: (kind = '', classification = 'Confirmed', limit = 200, offset = 0) => request<import('@/types/media').OrphanResourcePage>(`/api/orphan-resources?${new URLSearchParams({kind, classification, limit: String(limit), offset: String(offset)})}`),
  scanOrphans: () => request<SafeDeleteLaunchResult>('/api/orphan-resources/scan', { method: 'POST' }),
  previewOrphanCleanup: (resourceIds: number[], allMatching = false, kind = '', excludedIds: number[] = [], allowControlledPossible = false, includeAllActionable = false) => request<import('@/types/media').OrphanCleanPreview>('/api/orphan-resources/preview', { method: 'POST', body: JSON.stringify({resourceIds, allMatching, kind, excludedIds, allowControlledPossible, includeAllActionable}) }, true, allMatching ? 120_000 : bridgeRequestTimeoutMs),
  executeOrphanCleanup: (confirmationToken: string, confirmCount: number) => request<SafeDeleteLaunchResult>('/api/orphan-resources/execute', { method: 'POST', body: JSON.stringify({confirmationToken, confirmCount}) }),
  cleanMissingOrphanHistory: (resourceIds: number[], allMatching = false, kind = '', excludedIds: number[] = [], classification: 'Missing' | 'Unknown' = 'Missing') => request<import('@/types/media').OrphanMissingCleanResult>('/api/orphan-resources/clean-missing', { method: 'POST', body: JSON.stringify({resourceIds, allMatching, kind, excludedIds, classification}) }, true, allMatching ? 120_000 : bridgeRequestTimeoutMs),
  orphanTask: (id: number, signal?: AbortSignal) => request<TaskItem>(`/api/orphan-resources/tasks/${id}`, undefined, true, bridgeRequestTimeoutMs, signal),
  deleteWallCount: (filters: AdvancedSearchFilters, excludedMovieIds: number[], signal?: AbortSignal) => request<{total: number}>('/api/delete/wall-count', {method: 'POST', body: JSON.stringify({filters, excludedMovieIds})}, true, bridgeRequestTimeoutMs, signal),
  activeDeleteStates: (signal?: AbortSignal) => request<import('@/types/media').DeleteTaskState[]>('/api/delete/tasks/active', undefined, true, bridgeRequestTimeoutMs, signal),
  deleteTaskState: (id: number, signal?: AbortSignal) => request<import('@/types/media').DeleteTaskState>(`/api/delete/tasks/${id}/state`, undefined, true, bridgeRequestTimeoutMs, signal),
  previewSafeDelete: (value: SafeDeletePreviewCommand) => request<SafeDeletePreview>('/api/delete/preview', { method: 'POST', body: JSON.stringify(value) }, true, 60_000),
  probeMovieMediaFiles: (movieId: number) => request<{ updated: number; files: Array<{ id: number; durationSeconds: number }> }>(`/api/videos/${movieId}/probe-media-files`, { method: 'POST' }, true, 60_000),
  executeSafeDelete: (preview: SafeDeletePreviewCommand, confirmationToken: string, confirmOriginalMedia = false) =>
    request<SafeDeleteLaunchResult>('/api/delete/execute', { method: 'POST', body: JSON.stringify({ ...preview, confirmationToken, confirmOriginalMedia, allowPermanentDelete: preview.mode === 'permanent', confirmCount: new Set(preview.movieIds).size }) }),
  previewMissingMoviesPurge: (value: import('@/types/media').MissingMoviesPurgePreviewCommand) =>
    request<import('@/types/media').MissingMoviesPurgePreview>('/api/delete/missing-movies/preview', { method: 'POST', body: JSON.stringify(value) }, true, 120_000),
  executeMissingMoviesPurge: async (value: import('@/types/media').MissingMoviesPurgeExecuteCommand) => {
    const result = await request<import('@/types/media').MissingMoviesPurgeResult>('/api/delete/missing-movies/execute', { method: 'POST', body: JSON.stringify(value) }, true, 180_000)
    invalidateBridgeCache()
    return result
  },
  tagGroups: () => cachedGet('/api/tags/groups', 30_000, () => request<import('@/types/media').TagCategory[]>('/api/tags/groups')),
  tagMovieIds: (tagId: number) => request<{ tagId: number; movieIds: number[] }>(`/api/tags/${tagId}/movie-ids`),
  createTagCategory: (name: string) => request<MutationResult & { id: number }>('/api/tag-categories', { method: 'POST', body: JSON.stringify({ name }) }),
  updateTagCategory: (id: number, name: string) => request<MutationResult>(`/api/tag-categories/${id}`, { method: 'PUT', body: JSON.stringify({ name }) }),
  reorderTagCategory: (id: number, sortOrder: number) => request<MutationResult>(`/api/tag-categories/${id}/order`, { method: 'PUT', body: JSON.stringify({ sortOrder }) }),
  reorderCategoryTags: (categoryId: number, tagIds: number[]) => request<MutationResult>(`/api/tag-categories/${categoryId}/tags/order`, { method: 'PUT', body: JSON.stringify({ tagIds }) }),
  deleteTagCategory: (id: number) => request<MutationResult>(`/api/tag-categories/${id}`, { method: 'DELETE', body: JSON.stringify({ confirm: true }) }),
  moveTag: (tagId: number, categoryId: number) => request<MutationResult>(`/api/tags/${tagId}/category`, { method: 'PUT', body: JSON.stringify({ categoryId }) }),
  mergeTags: (sourceTagIds: number[], targetName: string, categoryId: number) => request<MutationResult & { targetId: number; movieCount: number }>('/api/tags/merge', { method: 'POST', body: JSON.stringify({ sourceTagIds, targetName, categoryId }) }),
  createTag: (value: { name: string; description?: string; color?: string; categoryId?: number }) => request<MutationResult & { id: number }>('/api/tags', { method: 'POST', body: JSON.stringify(value) }),
  updateTag: (tagId: number, value: { name: string; description?: string; color?: string }) => request<MutationResult>(`/api/tags/${tagId}`, { method: 'PUT', body: JSON.stringify(value) }),
  previewDeleteTag: (tagId: number) => request<ImpactPreview>(`/api/tags/${tagId}/delete-preview`),
  deleteTag: (tagId: number, confirmationToken: string) => request<MutationResult>(`/api/tags/${tagId}/delete`, { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  updateMovieTags: (movieId: number, addTagIds: number[], removeTagIds: number[]) => request<MutationResult>(`/api/videos/${movieId}/tags`, { method: 'PATCH', body: JSON.stringify({ addTagIds, removeTagIds }) }),
  tagSuggestions: (movieId: number) => request<import('@/types/media').TagSuggestion[]>(`/api/videos/${movieId}/tag-suggestions`),
  updateBatchTags: (movieIds: number[], addTagIds: number[], removeTagIds: number[]) => request<MutationResult>('/api/videos/batch/tags', { method: 'POST', body: JSON.stringify({ movieIds, addTagIds, removeTagIds }) }, true, movieIds.length > 200 ? 60_000 : bridgeRequestTimeoutMs),
  actorGroups: () => cachedGet('/api/actors/groups', 30_000, () => request<ActorCategory[]>('/api/actors/groups')),
  createActorCategory: (name: string) => request<MutationResult & { id: number }>('/api/actor-categories', { method: 'POST', body: JSON.stringify({ name }) }),
  updateActorCategory: (id: number, name: string) => request<MutationResult>(`/api/actor-categories/${id}`, { method: 'PUT', body: JSON.stringify({ name }) }),
  reorderActorCategory: (id: number, sortOrder: number) => request<MutationResult>(`/api/actor-categories/${id}/order`, { method: 'PUT', body: JSON.stringify({ sortOrder }) }),
  deleteActorCategory: (id: number) => request<MutationResult>(`/api/actor-categories/${id}`, { method: 'DELETE' }),
  createActor: (value: { name: string; alias?: string; gender?: number; birthDate?: string; description?: string; categoryId?: number; linkMovieIds?: number[]; autoLinkMatchedMovies?: boolean; folderPaths?: string[]; folders?: Array<{ libraryId?: number; folderPath: string }> }) =>
    request<MutationResult & { id: number; promoted: boolean; linkedMovies: number }>('/api/actors', { method: 'POST', body: JSON.stringify(value) }),
  updateActor: (actorId: number, value: {
    name: string
    alias?: string
    gender?: number
    birthDate?: string
    description?: string
    heightCm?: number
    cup?: string
    birthPlace?: string
    activityPeriod?: string
    measurements?: string
    bloodType?: string
    debutDate?: string
    sourceUrl?: string
    unlockedFields?: string[]
    lockedFields?: string[]
    clearGender?: boolean
    clearHeightCm?: boolean
  }) => request<MutationResult>(`/api/actors/${actorId}`, { method: 'PUT', body: JSON.stringify(value) }),
  moveActorCategory: (actorId: number, categoryId: number) => request<MutationResult>(`/api/actors/${actorId}/category`, { method: 'PUT', body: JSON.stringify({ categoryId }) }),
  mergeActors: (sourceActorIds: number[], targetName: string, categoryId?: number) => request<ActorMergeResult>('/api/actors/merge', { method: 'POST', body: JSON.stringify({ sourceActorIds, targetName, categoryId }) }),
  actorDuplicates: () => request<ActorDuplicateGroup[]>('/api/actors/duplicates'),
  linkActorMatchedMovies: (actorId: number) => request<ActorLinkMatchedResult>(`/api/actors/${actorId}/link-matched`, { method: 'POST' }),
  actorLibraryFolders: (query = '', limit = 300) => {
    const params = new URLSearchParams({ limit: String(limit) })
    if (query.trim()) params.set('query', query.trim())
    return request<LibraryFolderOption[]>(`/api/actors/library-folders?${params}`, undefined, true, 30_000, undefined, false)
  },
  linkActorFolders: (actorId: number, folders: Array<{ libraryId?: number; folderPath: string }> | string[]) => {
    const body = folders.length > 0 && typeof folders[0] === 'string'
      ? { folderPaths: folders as string[] }
      : { folders: folders as Array<{ libraryId?: number; folderPath: string }> }
    return request<ActorLinkFoldersResult>(`/api/actors/${actorId}/link-folders`, { method: 'POST', body: JSON.stringify(body) }, true, 60_000)
  },
  directWebAccessStatus: () => request<DirectWebAccessStatus>('/api/settings/direct-web', undefined, true, 15_000, undefined, false),
  setDirectWebAccess: (enabled: boolean) =>
    request<DirectWebAccessStatus>('/api/settings/direct-web', { method: 'PUT', body: JSON.stringify({ enabled }) }, true, 15_000),
  linkAllCustomActorsMatchedMovies: () => request<ActorLinkAllMatchedResult>('/api/actors/link-matched-all', { method: 'POST' }, true, 60_000),
  previewDeleteActor: (actorId: number) => request<ImpactPreview>(`/api/actors/${actorId}/delete-preview`),
  deleteActor: (actorId: number, confirmationToken: string, unlinkMovies = false) => request<MutationResult>(`/api/actors/${actorId}/delete`, { method: 'POST', body: JSON.stringify({ confirmationToken, unlinkMovies }) }),
  previewEmptyActorsClean: (includeCustom = false, includeUserEdited = false, includeFavorites = false, includeMaleActors = false, includeDirtyNames = false, includeAmateurNames = false, includeShortKanaBuckets = false) =>
    request<EmptyActorCleanPreview>(`/api/actors/empty-preview?${new URLSearchParams({
      includeCustom: String(includeCustom),
      includeUserEdited: String(includeUserEdited),
      ...(includeFavorites ? { includeFavorites: 'true' } : {}),
      ...(includeMaleActors ? { includeMaleActors: 'true' } : {}),
      ...(includeDirtyNames ? { includeDirtyNames: 'true' } : {}),
      ...(includeAmateurNames ? { includeAmateurNames: 'true' } : {}),
      ...(includeShortKanaBuckets ? { includeShortKanaBuckets: 'true' } : {}),
    })}`, undefined, true, 60_000, undefined, false),
  cleanEmptyActors: (command: EmptyActorCleanCommand) =>
    request<EmptyActorCleanResult>('/api/actors/empty-clean', { method: 'POST', body: JSON.stringify(command) }, true, 60_000),
  previewActorProfilePollution: () =>
    request<ActorProfilePollutionPreview>('/api/actors/profile-pollution/preview', undefined, true, 60_000, undefined, false),
  repairActorProfilePollution: (command: ActorProfilePollutionRepairCommand) =>
    request<ActorProfilePollutionRepairResult>('/api/actors/profile-pollution/repair', { method: 'POST', body: JSON.stringify(command) }, true, 60_000),
  unlinkActorMovies: (actorId: number, movieIds: number[]) =>
    request<ActorUnlinkMoviesResult>(`/api/actors/${actorId}/unlink-movies`, { method: 'POST', body: JSON.stringify({ movieIds }) }, true, 60_000),
  previewMislinkedActorMovies: () =>
    request<MislinkedActorMoviesPreview>('/api/actors/maintenance/mislinked-movies/preview', undefined, true, 60_000, undefined, false),
  unlinkMislinkedActorMovies: (command: MislinkedActorMoviesUnlinkCommand) =>
    request<MislinkedActorMoviesUnlinkResult>('/api/actors/maintenance/mislinked-movies/unlink', { method: 'POST', body: JSON.stringify(command) }, true, 60_000),
  previewActorMovieRecalibration: () =>
    request<ActorMovieRecalibrationPreview>('/api/actors/maintenance/recalibrate-movies/preview', undefined, true, 60_000, undefined, false),
  startActorMovieRecalibration: (actorIds?: number[], includeAllSuspects = false) =>
    request<ActorMovieRecalibrationStartResult>('/api/actors/maintenance/recalibrate-movies/start', { method: 'POST', body: JSON.stringify({ actorIds, includeAllSuspects }) }, true, 30_000),
  getLatestActorMovieRecalibration: (signal?: AbortSignal) =>
    request<ActorMovieRecalibrationLatestState>('/api/actors/maintenance/recalibrate-movies/latest', undefined, true, 30_000, signal, false),
  previewMisclassifiedCustomActors: () =>
    request<MisclassifiedCustomActorPreview>('/api/actors/maintenance/misclassified-custom/preview', undefined, true, 60_000, undefined, false),
  demoteActorsToStandard: (actorIds: number[]) =>
    request<ActorDemoteResult>('/api/actors/demote-to-standard', { method: 'POST', body: JSON.stringify({ actorIds }) }, true, 60_000),
  actorHealthAuditLatest: () =>
    request<ActorHealthAuditSummary | null>('/api/actors/maintenance/health-audit/latest', undefined, true, 30_000, undefined, false),
  runActorHealthAudit: () =>
    request<ActorHealthAuditSummary>('/api/actors/maintenance/health-audit/run', { method: 'POST' }, true, 120_000),
  recordActorMaintenanceTask: (command: ActorMaintenanceTaskRecordCommand) =>
    request<{ taskId: number }>('/api/actors/maintenance/record-task', { method: 'POST', body: JSON.stringify(command) }, true, 30_000),
  actorRecommendations: (movieId?: number, limit = 80) => {
    const query = new URLSearchParams({ limit: String(limit) })
    if (movieId) query.set('movieId', String(movieId))
    return request<ActorRecommendation[]>(`/api/actors/recommendations?${query}`)
  },
  adoptActorRecommendations: (items: ActorRecommendationAdoptItem[]) => request<ActorRecommendationAdoptResult>('/api/actors/recommendations/adopt', { method: 'POST', body: JSON.stringify({ items }) }),
  ignoreActorRecommendations: (names: string[]) => request<MutationResult>('/api/actors/recommendations/ignore', { method: 'POST', body: JSON.stringify({ names }) }),
  clearIgnoredActorRecommendations: () => request<MutationResult>('/api/actors/recommendations/ignore', { method: 'DELETE' }),
  aiFilterActorRecommendations: (items: AiActorRecommendationItemInput[], signal?: AbortSignal) => request<AiActorRecommendationFilterResult>('/api/actors/recommendations/ai-filter', { method: 'POST', body: JSON.stringify({ items }) }, true, 120_000, signal, false),
  aiFilterActorRecommendationsStart: (items: AiActorRecommendationItemInput[]) =>
    request<AiActorRecommendFilterStartResult>('/api/actors/recommendations/ai-filter/start', { method: 'POST', body: JSON.stringify({ items }) }, true, 30_000, undefined, false),
  aiFilterActorRecommendationsLatest: (signal?: AbortSignal) =>
    request<AiActorRecommendFilterLatestState>('/api/actors/recommendations/ai-filter/latest', undefined, true, 30_000, signal, false),
  setMovieActors: (movieId: number, actorIds: number[]) => request<MutationResult>(`/api/videos/${movieId}/actors`, { method: 'PUT', body: JSON.stringify({ actorIds }) }),
  setPrimaryMediaFile: (movieId: number, mediaFileId: number) => request<MutationResult>(`/api/videos/${movieId}/media-files/${mediaFileId}/primary`, { method: 'PUT' }),
  personalRecommendations: (limit = 12, excludeIds: number[] = []) => {
    const query = new URLSearchParams({ limit: String(limit) })
    if (excludeIds.length) query.set('excludeIds', excludeIds.join(','))
    return request<import('@/types/media').PersonalRecommendation[]>(`/api/recommendations/personal?${query}`)
  },
  dismissRecommendation: (movieId: number) => request<{ ok: boolean }>(`/api/recommendations/${movieId}/dismiss`, { method: 'POST' }),
  clearPlaybackHistory: () => request<import('@/types/media').PlaybackHistoryClearResult>('/api/collections/history', { method: 'DELETE' }),
  previewActorRepair: () => request<ActorRepairPreview>('/api/actors/repair-preview'),
  applyActorRepair: (confirmationToken: string) => request<MutationResult>('/api/actors/repair', { method: 'POST', body: JSON.stringify({ confirmationToken }) }),
  rollbackOperation: (auditId: number) => request<MutationResult>(`/api/operations/${auditId}/rollback`, { method: 'POST' }),
}

configurePerformanceEventSink((events: PerformanceEvent[]) => request<PerformanceDiagnosticsStatus>('/api/performance-diagnostics/events', {
  method: 'POST', body: JSON.stringify(events),
}, true, 30000, undefined, false))

// Counts and delete-specific views subscribe separately; never reload MovieWall.
export const LMM_DELETION_CHANGED_EVENT = 'lmm:deletion-changed'
