import type { WebDesktopPlayerKind } from '@/services/externalPlayerLinks'

export interface MetaTubeSettings {
  enabled: boolean; baseUrl: string; timeoutSeconds: number; downloadImages: boolean
  writeNfo: boolean; autoExecute: boolean; nonDestructive: boolean; skipRepeatedResourceFailures: boolean
}
export interface Crawl4AiSettings {
  enabled: boolean
  apiKey: string
  timeoutSeconds: number
  maxBatchSize: number
  downloadImages: boolean
  apiKeyUpdateRequested?: boolean
}
export type AiProtocolMode = 'chat_completions' | 'responses'
export type AiReasoningEffortMode = 'auto' | 'low' | 'medium' | 'high' | 'default'
export interface AiProviderSettings {
  enabled: boolean
  baseUrl: string
  apiKey: string
  model: string
  protocolMode: AiProtocolMode
  enableWebSearch: boolean
  timeoutSeconds: number
  useProxy: boolean
  allowVisionLookup: boolean
  preferForWebEnrich: boolean
  preferForRenameShortening: boolean
  preferForNumberGuess: boolean
  preferForActorProfile: boolean
  preferForCandidateMatch: boolean
  reasoningEffort?: AiReasoningEffortMode
  apiKeyUpdateRequested?: boolean
}
export const DEFAULT_AI_PROVIDER_SETTINGS: AiProviderSettings = {
  enabled: false,
  baseUrl: 'https://api.x.ai/v1',
  apiKey: '',
  model: 'grok-4',
  protocolMode: 'chat_completions',
  enableWebSearch: true,
  timeoutSeconds: 60,
  useProxy: true,
  allowVisionLookup: false,
  preferForWebEnrich: true,
  preferForRenameShortening: true,
  preferForNumberGuess: true,
  preferForActorProfile: true,
  preferForCandidateMatch: true,
  reasoningEffort: 'auto',
}
export interface AmaneSiteCookies {
  javDb: string
  javBus: string
  javLibrary: string
  dmm: string
  fc2: string
}
export interface AmaneRemoteCookieStatus {
  reachable: boolean
  javDb: boolean
  javBus: boolean
  javLibrary: boolean
  dmm: boolean
  fc2: boolean
  message?: string | null
}
export interface AmaneCookieSyncResult {
  attempted: boolean
  succeeded: boolean
  syncedSites: string[]
  invalidSites: string[]
  message?: string | null
}
export type AmaneCookieTestStatus = 'valid' | 'expired' | 'blocked' | 'geo_restricted' | 'invalid_format' | 'network_error' | 'unconfigured'
export interface AmaneSiteCookieTestItem {
  site: string
  label: string
  status: AmaneCookieTestStatus
  configured: boolean
  syncedToAmane: boolean
  httpStatus?: number | null
  elapsedMs: number
  message: string
}
export interface AmaneCookieTestCommand {
  siteCookies?: AmaneSiteCookies
  sites?: string[]
  amane?: AmaneSettings
}
export interface AmaneCookieTestResult {
  amaneReachable: boolean
  proxySummary: string
  items: AmaneSiteCookieTestItem[]
  message?: string | null
}
export interface AmaneSettings {
  enabled: boolean; baseUrl: string; apiToken: string; timeoutSeconds: number
  downloadImages: boolean; fillMissingOnly: boolean; actorProfilePriority: number
  maxConcurrent?: number
  siteCookies?: AmaneSiteCookies
  siteCookiesUpdateRequested?: boolean
}
export interface JavBusSettings {
  enabled: boolean; priority: number; baseUrl: string; timeoutSeconds: number; retryCount: number
  cookie: string; downloadImages: boolean; fillMissingOnly: boolean; mirrorUrls?: string[]
  cookieUpdateRequested?: boolean
}
export interface WebMetadataSettings {
  enabled: boolean; priority: number; baseUrl: string; timeoutSeconds: number; retryCount: number
  cookie: string; downloadImages: boolean; fillMissingOnly: boolean; mirrorUrls?: string[]
}
export interface ProviderNetworkSettings {
  proxyMode: 'System' | 'Direct' | 'Manual'
  proxyUrl: string
  username: string
  password: string
  directBypassDomains?: string
}

export interface AutoProxyProbeStep {
  step: string
  label: string
  status: 'selected' | 'failed' | 'skipped'
  detail: string
  proxyUrl?: string | null
}

export interface AutoProxyStatus {
  proxyMode: string
  effectiveChannel: string
  effectiveProxyUrl: string
  summary: string
  detectedLocalProxyUrl?: string | null
  autoSavedToSettings: boolean
  checkedAtUtc: string
  steps: AutoProxyProbeStep[]
  allProbesFailed?: boolean
}

export interface ProviderConnectionResult { success: boolean; provider: string; message: string; elapsedMilliseconds: number; diagnosticCode?: string }
export interface ProviderDiagnosticResult { provider: string; reachable: boolean; scope: string; recommendation: string; message: string; testedAt: string; elapsedMilliseconds: number; status: 'Available' | 'Partial' | 'Unavailable' | 'AuthenticationRequired' | 'RateLimited' | 'PathMappingMissing' | 'ConfigurationError'; lastSuccessfulAt?: string; diagnosticCode?: string }
export interface NfoSettings { exportPolicy: 'SkipExisting' | 'SeparateFile'; outputDirectory: string; fillEmptyOnly: boolean; includeImages: boolean }
export interface PlaybackSettings {
  playerPath: string; useSystemDefault: boolean
  rememberPosition: boolean; rememberSize: boolean; defaultMode: 'floating' | 'fullscreen'
  seekForwardSeconds: number; seekBackwardSeconds: number; rememberProgress: boolean
  playbackRate: number; autoPlayNext: boolean; rememberVolume: boolean; defaultMuted: boolean; volume: number
  windowX: number; windowY: number; windowWidth: number; windowHeight: number
  webPlayerKind?: WebDesktopPlayerKind
  webCustomPlayerTemplate?: string
}
export interface ClientPlaybackSettings {
  playerPath: string
  useSystemDefault: boolean
}
export interface AppearanceSettings { themeMode: 'light' | 'dark' }
export interface MovieWallDisplaySettings {
  posterOrientation: 'portrait' | 'landscape'
  posterSize: 'small' | 'medium' | 'large'
  wallImageSource: 'poster' | 'thumbnail' | 'fanart'
  detailImageSource: 'poster' | 'thumbnail' | 'fanart'
  defaultViewMode: 'grid' | 'list'
  coverCropMode: 'AutoFace' | 'Left' | 'Center' | 'Right'
  browseMode?: 'pagination' | 'waterfall'
  cardScale?: number
}
export interface ScanSettings { minFileSizeMb: number }
export interface SearchSettings { defaultSort: string; defaultFilter: 'all' }
export interface DataBackupSettings { enabled: boolean; frequencyDays: 1 | 3 | 7; retentionCount: 5 | 10 | 20; backupDirectory: string }
export interface SystemSettings {
  language: 'system' | 'zh-CN'
  closeBehavior: 'exit' | 'minimizeToTray'
  startMinimizedToTray: boolean
  globalShortcutsEnabled: boolean
  autoCheckUpdates: boolean
  lastUpdateCheckAt?: string
}
export type MediaStorageLayoutMode = 'centralized' | 'per_movie_folder'
export type LibraryStorageLayoutMode = 'inherit' | MediaStorageLayoutMode

export interface MediaStorageSettings {
  rootPath: string
  postersDirectory: string
  thumbnailsDirectory: string
  fanartDirectory: string
  previewsDirectory: string
  screenshotsDirectory: string
  wallCropsDirectory: string
  gifDirectory: string
  nfoDirectory: string
  movieFolderTemplate: string
  fileNameTemplate: string
  usingFallbackDefault?: boolean
  subtitleAutoManageEnabled?: boolean
  subtitleAutoManageMode?: 'copy' | 'move'
  layoutMode?: MediaStorageLayoutMode
  layoutChoiceConfirmed?: boolean
}
export interface MetadataHealthSettings {
  enabledFields: string[]
}
export interface UnifiedSettings {
  amane?: AmaneSettings
  metaTube: MetaTubeSettings
  crawl4Ai?: Crawl4AiSettings
  aiProvider?: AiProviderSettings
  javBus: JavBusSettings
  minnano: WebMetadataSettings
  wikipediaJp: WebMetadataSettings
  providerNetwork?: ProviderNetworkSettings
  nfo: NfoSettings
  playback: PlaybackSettings
  appearance: AppearanceSettings
  mediaStorage: MediaStorageSettings
  movieWallDisplay: MovieWallDisplaySettings
  search: SearchSettings
  dataBackup: DataBackupSettings
  scan: ScanSettings
  system: SystemSettings
  rename: RenameSettings
  metadataHealth?: MetadataHealthSettings
}

export interface RuntimeStorageInfo {
  fnosManaged: boolean
  dataContainerPath: string
  mediaStorageContainerPath: string
  hostDataPath?: string
  storagePool?: string
  changeMethod: 'FnosAppStorage' | 'DockerCompose' | 'DesktopManaged'
}
export interface FnosMediaPathSelection {
  supported: boolean
  accessible: boolean
  requiresRemount: boolean
  serverPath?: string
  displayPath: string
  message: string
}
export interface FnosPathDisplayMappingItem {
  containerPrefix: string
  displayPrefix: string
}
export interface FnosPathDisplayMappings {
  enabled: boolean
  mappings: FnosPathDisplayMappingItem[]
}
export interface MediaDirectoryItem { name: string; path: string }
export interface MediaDirectoryListing { available: boolean; path: string; name: string; directories: MediaDirectoryItem[]; message?: string }
export interface UnifiedSettingsSaveResult { settings: UnifiedSettings; changedFields: string[]; message: string }

export interface DataSafetyOverview {
  databasePath: string; databaseBytes: number; configDatabasePath: string
  backupDirectory: string; cacheDirectory: string; logDirectory: string; lastBackupAt?: string; backupCount: number
}
export interface BackupCreateCommand { includeConfig: boolean; includeGeneratedCache: boolean }
export interface BackupResult { backupPath: string; bytes: number; createdAt: string; included: string[]; warnings: string[] }
export interface BackupValidation {
  valid: boolean; backupPath: string; bytes: number; createdAt: string; hasDatabase: boolean
  hasConfig: boolean; entries: string[]; errors: string[]
}
export interface RestorePlan { planPath: string; backupPath: string; mode: string; createdAt: string; steps: string[]; warnings: string[] }
export interface DiagnosticCheck { key: string; label: string; status: 'success' | 'warning' | 'error' | 'info'; detail: string }
export interface SystemDiagnostic { checkedAt: string; checks: DiagnosticCheck[]; recentLogs: string[] }
export interface LogFile {
  name: string; path: string; bytes: number; lastWriteTime: string; active: boolean; eligible: boolean; reason: string
}
export interface LogCleanupPreview {
  logDirectory: string; retentionDays: number; fileCount: number; totalBytes: number; deletableCount: number
  deletableBytes: number; oldestLogTime?: string; activeLogs: string[]; files: LogFile[]; confirmationToken: string
}
export interface LogCleanupResult { deletedFiles: number; freedBytes: number; failedFiles: number; failures: string[]; message: string }
export interface PerformanceDiagnosticsStatus {
  sessionId: string; enabled: boolean; startedAt?: string; logBytes: number; logDirectory: string
  recentDiagnosticFile?: string; summaryJson?: string; summaryText?: string
  operationCount: number; slowOperationCount: number; errorCount: number
}
export interface PerformanceDiagnosticsStart {
  clientKind?: string; clientVersion?: string; browser?: string; mediaRootCount?: number
}
export interface UpdateCheckResult {
  currentVersion: string; status: 'up-to-date' | 'update-available' | 'network-error' | 'invalid-response' | 'current-newer'
  message: string; latestVersion?: string; releaseUrl?: string; releaseNotes?: string; checkedAt: string
  installerDownloadUrl?: string; installerFileName?: string; installerSizeBytes?: number; installerSha256?: string
}
export interface DesktopUpdateDownloadCommand {
  downloadUrl: string
  fileName: string
  expectedSha256: string
  version?: string
  expectedSizeBytes?: number
}
export interface DesktopUpdateDownloadStatus {
  state: 'idle' | 'downloading' | 'verifying' | 'ready' | 'failed' | 'cancelled'
  version?: string
  fileName?: string
  filePath?: string
  downloadedBytes: number
  totalBytes?: number
  progress: number
  expectedSha256?: string
  actualSha256?: string
  error?: string
  updatedAt: string
}
export interface FfmpegToolStatus {
  found: boolean
  path?: string
  probePath?: string
  source: string
  version?: string
  probeVersion?: string
  pluginDirectory: string
  message: string
}
export interface FfmpegInstallResult {
  status: FfmpegToolStatus
  settings: FfmpegPluginSettings
  installedDirectory: string
  message: string
}
export interface FfmpegPluginSettings {
  enabled: boolean
  executablePath: string
  parallelCount: number
  autoScreenshotAfterLocalImport: boolean
  skipWhenScreenshotsExist: boolean
  candidateCount: number
  retainedCount: number
  maximumAttempts: number
  skipStartValue: number
  skipStartUnit: 'Percent' | 'Minutes'
  skipEndValue: number
  skipEndUnit: 'Percent' | 'Minutes'
  filterNoPerson: boolean
  filterBlackFrames: boolean
  filterDarkFrames: boolean
  filterBlurredFrames: boolean
  filterDuplicateFrames: boolean
  settingsVersion?: number
}
export interface PersonDetectionStatus { available: boolean; unavailableReason?: string }
export interface RenameAliasRule {
  from: string
  to: string
}

export interface RenameSettings {
  trimTitle: boolean
  renameAfterFavorite: boolean
  informationSeparator: string
  listSeparator: string
  template: string
  uncodedTemplate?: string
  skipUncodedMovies?: boolean
  cleanNoiseWords?: boolean
  stripMeaninglessSymbols?: boolean
  enableGibberishNumbering?: boolean
  gibberishPrefix?: string
  gibberishDigits?: number
  prependFolderForFolderLibrary?: boolean
  maxTitleWidth?: number
  syncEditedTitleOnRename?: boolean
  autoLinkDetectedActorsOnRename?: boolean
  customNoiseWords?: string[]
  customAliasRules?: RenameAliasRule[]
  preserveCodeSuffix?: boolean
}

export interface AmaneToolStatus extends ProviderConnectionResult {}

export interface ServiceDiagnosticCard {
  key: string
  name: string
  category: string
  enabled: boolean
  reachable: boolean
  status: string
  statusLabel: string
  tone: 'success' | 'warning' | 'error' | 'neutral'
  impactScope: string
  recommendation: string
  message: string
  elapsedMilliseconds: number
  testedAt: string
  lastSuccessfulAt?: string
  diagnosticCode?: string
}

export interface DiagnosticsOverview {
  checkedAt: string
  items: ServiceDiagnosticCard[]
}

export interface MirrorHealthItem {
  url: string
  host: string
  coolingDown: boolean
  cooldownUntil?: string
  consecutiveFailures: number
  lastFailureKind?: string
  lastFailureMessage?: string
  lastLatencyMs?: number
  lastSucceededAt?: string
}

export interface JavBusMirrorProbeItem {
  url: string
  reachable: boolean
  status: string
  statusLabel: string
  elapsedMilliseconds: number
  message: string
}

export interface JavBusMirrorBatchTestResult {
  items: JavBusMirrorProbeItem[]
  recommendedBaseUrl?: string
}
export type AutomationSchedule = { id: number; planId: number; scheduleKey: string; name: string; taskType: string; isEnabled: boolean; scheduleKind: string; intervalMinutes?: number | null; runAt?: string | null; daysOfWeekMask: number; nextRunAt?: string | null; lastStatus?: string | null }
export type AutomationPlan = { id: number; planKey: string; name: string; description?: string | null; taskType: string; isBuiltIn: boolean; isEnabled: boolean; schedules: AutomationSchedule[] }
export type CustomAutomationPlan = { id: number; planKey: string; name: string; description?: string | null; check: string; isEnabled: boolean; schedule: AutomationSchedule }
export type AutomationPlanRun = { id: number; planId: number; scheduleId: number; scheduleKey: string; occurrenceKey: string; taskId?: number | null; attempt: number; status: string; startedAt?: string | null; finishedAt?: string | null; errorMessage?: string | null; createdAt: string; updatedAt: string }
export type HealthCheckResult = { key: string; label: string; status: string; total: number; affected: number; generatedAtUtc: string; error?: string | null }
export type HealthCheckSnapshot = { id: number; startedAtUtc: string; finishedAtUtc?: string | null; isFull: boolean; status: string; currentCheck?: string | null; completedChecks: number; totalChecks: number; results: HealthCheckResult[]; errorMessage?: string | null; taskId?: number | null }
export type AutomationCleanupItem = { key: string; name: string; content: string; retention: string; lastExecutedAt?: string | null; checkedCount?: number | null; deletedCount?: number | null; status?: string | null; failureReason?: string | null }
export type AutomationScheduleUpdate = { isEnabled: boolean; scheduleKind: 'interval' | 'daily' | 'weekly' | 'manual'; intervalMinutes?: number | null; runAt?: string | null; daysOfWeekMask: number }
export type CustomAutomationPlanRequest = { planKey: string; name: string; description?: string | null; check: string; scheduleKind: 'interval' | 'daily' | 'weekly' | 'manual'; intervalMinutes?: number | null; runAt?: string | null; daysOfWeekMask: number; enabled: boolean }

export type LocalDockerEnvironmentState = 'ready' | 'not_installed' | 'daemon_stopped' | 'permission_or_wsl_error' | 'compose_missing'
export interface SwitchedScraperPort { service: 'amane' | 'metatube' | string; oldPort: number; newPort: number; reason: string }
export interface ScraperPortCheck { port: number; status: 'free' | 'occupied' | 'reserved' | 'duplicate' | 'lmm_reserved' | 'invalid'; message: string }
export interface ScraperPortCheckResult { amane: ScraperPortCheck; metaTube: ScraperPortCheck; allValid: boolean }
export interface LocalDockerScraperLogs { service: string; lines: string[]; message: string }

export interface LocalDockerScrapersStatus {
  dockerInstalled: boolean
  dockerRunning: boolean
  dockerVersion: string
  dockerDesktopInstalled: boolean
  dockerComposeAvailable: boolean
  dockerComposeVersion: string
  environmentState: LocalDockerEnvironmentState
  environmentReason: string
  environmentHint: string
  stackDir: string
  composeExists: boolean
  amanePort: number
  amaneExists: boolean
  amaneRunning: boolean
  amaneStatus: string
  amaneUrl: string
  amaneTokenReady: boolean
  amaneToken: string
  metaTubePort: number
  metaTubeExists: boolean
  metaTubeRunning: boolean
  metaTubeStatus: string
  metaTubeUrl: string
  amaneImageExists?: boolean
  metaTubeImageExists?: boolean
  missingImages?: string[]
  configuredProxy: string
  switchedPorts: SwitchedScraperPort[]
  message: string
}

export interface RuntimeLogStatus {
  mode: 'normal' | 'verbose' | string
  verboseExpiresAt?: string | null
  normalBytes: number
  verboseBytes: number
  totalBytes: number
  recentErrorCount: number
  logDirectory: string
  recentErrors: string[]
}

export interface RuntimeLogCleanupResult {
  deletedFiles: number
  deletedDiagnosticSessions: number
  freedBytes: number
  logDirectory: string
}

export interface FrontendErrorEntry {
  timestamp: string
  type: 'window_error' | 'unhandled_rejection' | 'react_error' | 'api_error' | string
  message: string
  route?: string
  viewport?: string
  url?: string
  status?: number
}

export interface DesktopLogSnapshot {
  desktopLog: string
  dockerScrapersReport: string
  runtimeMode: string
}

export type FnosScraperDeployAction = 'deploy' | 'start' | 'stop' | 'restart' | 'pull' | 'remove' | 'status'

export interface FnosScraperDeployCommand {
  action: FnosScraperDeployAction
  amanePort?: number
  metaTubePort?: number
  proxyUrl?: string
}

export interface FnosScraperFailure {
  state: string
  stage: string
  message: string
  error: string
  action: string
  requestId: string
  updatedAt: number
  serviceDiagnostics?: Record<string, string>
}

export interface FnosScraperDeployStatus {
  supported: boolean
  projectName: string
  stackDir: string
  composeExists: boolean
  dockerAvailable: boolean
  dockerVersion: string
  state: string
  stage: string
  action: string
  requestId: string
  hostLanIp: string
  amanePort: number
  metaTubePort: number
  amaneUrl: string
  amaneExists: boolean
  amaneRunning: boolean
  amaneStatus: string
  amaneTokenReady: boolean
  metaTubeUrl: string
  metaTubeExists: boolean
  metaTubeRunning: boolean
  metaTubeStatus: string
  configuredProxy: string
  message: string
  error: string
  updatedAt: number
  amaneImageExists?: boolean
  metaTubeImageExists?: boolean
  composeOutdated?: boolean
  missingImages?: string[]
  missingServices?: string[]
  amaneDiagnostic?: string
  metaTubeDiagnostic?: string
  lastFailure?: FnosScraperFailure
}

export interface FnosScraperSettingsSyncResult {
  success: boolean
  message: string
  amaneUrl: string
  metaTubeUrl: string
  amaneTokenReady: boolean
}

export interface FnosScraperLogs {
  service: string
  container: string
  lines: string[]
  message: string
  updatedAt: number
}

export interface AmaneWebSessionResult {
  mode: 'cookie' | 'clipboard' | 'open'
  targetUrl: string
  sameHost: boolean
  message: string
}

export interface ScraperServiceVersion {
  key: 'amane' | 'metatube' | string
  name: string
  currentVersion?: string | null
  latestVersion?: string | null
  status: 'update-available' | 'up-to-date' | 'current-newer' | 'unconfigured' | 'unreachable' | 'upstream-error' | string
  releaseUrl?: string | null
  message?: string | null
  checkedAt: string
}

export interface ScraperVersionsOverview {
  checkedAt: string
  amane: ScraperServiceVersion
  metaTube: ScraperServiceVersion
}

export interface AiProviderStatus {
  enabled: boolean
  configured: boolean
  baseUrl: string
  model: string
  protocolMode: AiProtocolMode | string
  enableWebSearch: boolean
  allowVisionLookup: boolean
  preferForWebEnrich: boolean
  preferForRenameShortening: boolean
  preferForNumberGuess: boolean
  preferForActorProfile: boolean
  preferForCandidateMatch: boolean
  reasoningEffort?: AiReasoningEffortMode | string
}

export interface AiModelListResult {
  success: boolean
  models: string[]
  message: string
  elapsedMs: number
}

export interface AiSourceCitation {
  title: string
  url: string
}

export interface AiEnrichField {
  key: string
  label: string
  currentValue: string
  suggestedValue: string
  isMissing: boolean
  defaultSelected: boolean
}

export interface AiActorSuggestion {
  currentActors: string[]
  suggestedActors: string[]
  missingActors: string[]
  defaultSelectMissingActors: boolean
}

export interface AiTagSuggestion {
  id: number
  name: string
  categoryName: string
  alreadyAssigned: boolean
}

export interface AiRenameSuggestion {
  mediaFileId?: number | null
  currentFileName: string
  suggestedFileName: string
  isReadOnly: boolean
  defaultSelected: boolean
}

export interface AiImageCandidate {
  type: 'Poster' | 'Fanart' | 'Preview' | string
  label: string
  url: string
  previewUrl?: string | null
  sourceUrl: string
  isMissing: boolean
  isLocked: boolean
  defaultSelected: boolean
}

export interface AiImageApplyItem {
  type: string
  url: string
  sourceUrl?: string | null
}

export interface AiMovieEnrichPreview {
  movieId: number
  code: string
  title: string
  model: string
  fromCache: boolean
  confidence: number
  notes: string
  fields: AiEnrichField[]
  actors: AiActorSuggestion
  tags: AiTagSuggestion[]
  rename?: AiRenameSuggestion | null
  sources: AiSourceCitation[]
  elapsedMs: number
  images?: AiImageCandidate[]
}

export interface AiMovieEnrichApplyCommand {
  selectedFields?: string[]
  values?: Record<string, string>
  actors?: string[]
  addTagIds?: number[]
  applyRename?: boolean
  targetFileName?: string | null
  downloadImages?: AiImageApplyItem[]
}

export interface AiMovieEnrichApplyResult {
  changed: boolean
  appliedFields: string[]
  addedTags: number
  renameTaskId?: number | null
  message: string
  downloadedImages?: number
  failedImages?: number
}

export interface AiVisionCodeCandidate {
  code: string
  title?: string | null
  actors: string[]
  confidence: number
  evidence: string
  sourceUrl?: string | null
}

export interface AiVisionLookupResult {
  movieId: number
  model: string
  candidates: AiVisionCodeCandidate[]
  notes?: string | null
  sources: AiSourceCitation[]
  elapsedMs: number
}

export interface AiActorDuplicateItem {
  actorId: number
  name: string
  alias?: string | null
  movieCount: number
}

export interface AiActorDuplicateGroupSuggestion {
  recommendedPrimaryId: number
  targetName: string
  confidence: number
  reason: string
  actors: AiActorDuplicateItem[]
}

export interface AiActorDuplicateSuggestionResult {
  model: string
  inspectedActors: number
  groups: AiActorDuplicateGroupSuggestion[]
  elapsedMs: number
  totalActors?: number
  offset?: number
  nextOffset?: number
  hasMore?: boolean
}

export interface AiNaturalSearchChip {
  label: string
  token: string
}

export interface AiNaturalSearchParseResult {
  originalQuery: string
  structuredQuery: string
  sort?: string | null
  explanation: string
  chips: AiNaturalSearchChip[]
  usedAi: boolean
  fromCache: boolean
  model?: string | null
  elapsedMs: number
}

export interface AiUsageBucket {
  calls: number
  successCalls: number
  failedCalls: number
  cacheHits: number
  inputTokens: number
  outputTokens: number
  totalTokens: number
  reasoningTokens: number
  totalElapsedMs: number
}

export interface AiFeatureUsageItem {
  feature: string
  label: string
  calls: number
  cacheHits: number
  inputTokens: number
  outputTokens: number
  totalTokens: number
  totalElapsedMs: number
}

export interface AiUsageStatsSnapshot {
  todayDate: string
  today: AiUsageBucket
  total: AiUsageBucket
  byFeature: AiFeatureUsageItem[]
  updatedAt?: string | null
}

export interface AiMovieTranslateResult {
  movieId: number
  changed: boolean
  titleTranslated: boolean
  descriptionTranslated: boolean
  title?: string | null
  originalTitle?: string | null
  description?: string | null
  model: string
  elapsedMs: number
  message: string
}

export interface AiUntranslatedMovieCandidate {
  movieId: number
  code: string
  title: string
  descriptionPreview: string
  titleNeedsTranslation: boolean
  descriptionNeedsTranslation: boolean
  libraryId?: number | null
  libraryName?: string | null
}

export interface AiUntranslatedMoviesPage {
  items: AiUntranslatedMovieCandidate[]
  total: number
}

export interface AiBatchTranslateItemResult {
  movieId: number
  code: string
  changed: boolean
  titleTranslated: boolean
  descriptionTranslated: boolean
  newTitle?: string | null
  message: string
}

export interface AiBatchTranslateResult {
  model: string
  requestedCount: number
  translatedCount: number
  skippedCount: number
  elapsedMs: number
  results: AiBatchTranslateItemResult[]
}

export interface AiUntranslatedActorCandidate {
  actorId: number
  name: string
  alias?: string | null
  descriptionPreview: string
  birthPlace?: string | null
  nameNeedsTranslation: boolean
  descriptionNeedsTranslation: boolean
  birthPlaceNeedsTranslation: boolean
  movieCount: number
}

export interface AiUntranslatedActorsPage {
  items: AiUntranslatedActorCandidate[]
  total: number
}

export interface AiActorBatchTranslateItemResult {
  actorId: number
  originalName: string
  changed: boolean
  nameTranslated: boolean
  descriptionTranslated: boolean
  birthPlaceTranslated: boolean
  newName?: string | null
  message: string
}

export interface AiBatchTranslateTaskStartCommand {
  scope: 'all' | 'selected'
  libraryId?: number
  query?: string
  movieIds?: number[]
  actorIds?: number[]
  translateTitle: boolean
  translateDescription: boolean
  translateActorName: boolean
  translateActorDescription: boolean
}

export interface AiBatchTranslateTaskSnapshot {
  id: number
  status: string
  progressCurrent: number
  progressTotal: number
  summary?: string | null
  errorMessage?: string | null
}

export interface AiBatchTranslateStartResult extends AiBatchTranslateTaskSnapshot {
  alreadyRunning: boolean
}

export interface AiBatchTranslateTaskResult {
  model: string
  totalMovies: number
  doneMovies: number
  translatedMovies: number
  skippedMovies: number
  totalActors: number
  doneActors: number
  translatedActors: number
  skippedActors: number
  elapsedMs: number
  recentMovieResults: AiBatchTranslateItemResult[]
  recentActorResults: AiActorBatchTranslateItemResult[]
}

export interface AiBatchTranslateLatestState {
  activeTask?: AiBatchTranslateTaskSnapshot | null
  latestCompletedAt?: string | null
  result?: AiBatchTranslateTaskResult | null
  latestFinishedTask?: AiBatchTranslateTaskSnapshot | null
}

export interface AiActorProfileCompleteResult {
  success: boolean
  changed: boolean
  model: string
  updatedFields: string[]
  addedAliases: number
  message: string
}

export interface StorageLayoutOnboardingStatus {
  needsOnboarding: boolean
  currentMode: MediaStorageLayoutMode | string
  confirmed: boolean
  libraryCount: number
  movieCount: number
}

export interface StorageLayoutMigrationItemPreview {
  movieId: number
  code: string
  title: string
  action: string
  hasConflict: boolean
  conflict?: string | null
  sampleMoves: string[]
  autoMergedAssets?: number
}

export interface StorageLayoutMigrationPreview {
  libraryId: number
  libraryName: string
  currentEffectiveMode: MediaStorageLayoutMode | string
  targetMode: MediaStorageLayoutMode | string
  includeVideos: boolean
  totalMovies: number
  actionableMovies: number
  alreadyCompliantMovies: number
  conflictMovies: number
  videoMoves: number
  assetMigrations: number
  nfoMigrations: number
  subtitleMigrations: number
  items: StorageLayoutMigrationItemPreview[]
  warnings: string[]
  confirmationToken: string
  autoMergedAssets?: number
}

export interface StorageLayoutMigrationLaunchResult {
  taskId: number
  status: string
  totalMovies: number
  message: string
}
