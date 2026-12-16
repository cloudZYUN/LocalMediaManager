import type { AiActorDuplicateSuggestionResult } from './settings'
export type { AiActorDuplicateGroupSuggestion, AiActorDuplicateSuggestionResult, MediaStorageLayoutMode } from './settings'

export interface AiActorDuplicateTaskSnapshot {
  id: number
  status: string
  progressCurrent: number
  progressTotal: number
  summary?: string | null
  errorMessage?: string | null
}

export interface AiActorDuplicateStartResult extends AiActorDuplicateTaskSnapshot {
  alreadyRunning: boolean
}

export interface AiActorDuplicateLatestState {
  activeTask?: AiActorDuplicateTaskSnapshot | null
  latestCompletedAt?: string | null
  result?: AiActorDuplicateSuggestionResult | null
  latestFinishedTask?: AiActorDuplicateTaskSnapshot | null
}

export interface AiActorRecommendFilterTaskSnapshot {
  id: number
  status: string
  progressCurrent: number
  progressTotal: number
  summary?: string | null
  errorMessage?: string | null
}

export interface AiActorRecommendFilterStartResult extends AiActorRecommendFilterTaskSnapshot {
  alreadyRunning: boolean
}

export interface AiActorRecommendFilterLatestState {
  activeTask?: AiActorRecommendFilterTaskSnapshot | null
  latestCompletedAt?: string | null
  result?: AiActorRecommendationFilterResult | null
  latestFinishedTask?: AiActorRecommendFilterTaskSnapshot | null
}

export interface TagOption { id: number; name: string; movieCount: number; isRating: boolean; categoryId: number }
export interface TagCategory { id: number; name: string; sortOrder: number; isSystem: boolean; tags: TagOption[] }

export interface MetadataCheck { key: string; label: string; complete: boolean }
export interface MetadataStatus {
  state: 'complete' | 'partial' | 'unscraped'
  icon: string
  label: string
  missingItems: string[]
  checks: MetadataCheck[]
}

export interface MediaItem {
  dataId: number
  code: string
  title: string
  path: string
  grade: number
  favorite: boolean
  releaseDate: string
  importedAt: string
  coverUrl?: string
  metadataStatus: MetadataStatus
  fileCount?: number
  segmentCount?: number
  coverCrop?: CoverCrop
  isFolderCollection?: boolean
  folderLibraryId?: number
  folderPath?: string
  folderLibraryName?: string
  folderItemCount?: number
  folderSubfolderCount?: number
  folderTotalBytes?: number
  storageType?: 'local' | 'cloud_mount' | 'remote_cloud'
  libraryType?: LibraryType
}

export interface MediaPageResult {
  items: MediaItem[]
  total: number
  limit: number
  offset: number
}
export interface MovieGroupMember { movieId: number; code?: string; title?: string; sortOrder: number }
export interface MovieGroup { id: number; canonicalMovieId: number; members: MovieGroupMember[] }
export interface FolderEntry { name: string; itemCount: number }
export interface FolderPageResult { folders: FolderEntry[]; movies: MediaPageResult; currentPath: string }
export interface FolderSubfolderSummary {
  name: string
  relativePath: string
  itemCount: number
  coverUrl?: string
  coverMovieId?: number
}
export interface FolderCollectionDetail {
  libraryId: number
  libraryName: string
  folderPath: string
  folderName: string
  coverUrl?: string
  coverMovieId?: number
  customCoverMovieId?: number | null
  totalItems: number
  matchedItems: number
  totalBytes: number
  ratedCount: number
  directItemCount: number
  subfolders: FolderSubfolderSummary[]
  movies: MediaPageResult
}

export interface BridgeHealth {
  product?: string
  version?: string
  devTag?: string | null
  status: string
  databaseAvailable: boolean
  databasePath: string
  readOnly: boolean
  writeEnabled: boolean
}

export interface DashboardSummary {
  movieCount: number
  standardMovieCount: number
  localMovieCount: number
  unassignedMovieCount: number
  favoriteCount: number
  playedCount: number
  missingFileCount: number
  libraryCount: number
  activeTaskCount: number
  completeMetadataCount: number
  pendingMetadataCount: number
  unscrapedCount: number
  actorCount: number
  directorCount: number
  tagCount: number
  seriesCount: number
  studioCount: number
  maintenance: DashboardMaintenance
  metadataHealth: MetadataHealthSummary
  metadataCompletion: DashboardMetadataCompletion
  recentActivity: DashboardActivity[]
  libraries: DashboardLibrary[]
  topTags: DashboardEntity[]
  topActors: DashboardEntity[]
  topDirectors: DashboardEntity[]
  topStudios: DashboardEntity[]
  topSeries: DashboardEntity[]
  recommendations: PersonalRecommendation[]
  recentImports: MediaItem[]
  recentPlays: MediaItem[]
}

export interface DashboardPending {
  status: 'pending'
  message: string
  retryAfterMilliseconds: number
}

export type DashboardResponse = DashboardSummary | DashboardPending

export interface DashboardMaintenance {
  healthyMovies: number
  pendingMovies: number
  unscrapedMovies: number
  duplicateMovies: number
  missingImages: number
  missingNfo: number
  cacheProblems: number | null
  invalidResourceRecords: number
  unregisteredResources: number
}
export interface DashboardMetadataCompletion {
  pendingCompletion?: number
  providerAllFailed?: number
  numberAnomalies?: number
  offlineRepairable?: number
  eligiblePool?: number
  selectedBatch?: number
  evidenceAt?: string
}

export interface DashboardActivity {
  type: string
  title: string
  detail: string
  createdAt?: string
  movieId?: number
}

export interface DashboardLibrary {
  id: number
  name: string
  movieCount: number
  fileBytes: number
  lastUpdatedAt?: string
}

export interface DashboardEntity {
  id: number
  name: string
  movieCount: number
}
export interface PersonalRecommendation {
  item: MediaItem
  reasons: string[]
  score: number
}

export interface SearchEntity {
  id: number
  name: string
  movieCount: number
}

export interface GlobalSearchResult {
  query: string
  movies: MediaItem[]
  actors: SearchEntity[]
  tags: SearchEntity[]
}

export interface LibraryFolder {
  id: number
  path: string
  enabled: boolean
  includeSubfolders: boolean
  scanMode: string
  lastScannedAt?: string
  excludePatterns: string[]
}

export interface MediaLibrary {
  id: number
  name: string
  description?: string
  enabled: boolean
  movieCount: number
  missingCount: number
  missingFileCount?: number
  folders: LibraryFolder[]
  libraryType: LibraryType
  sourceType: LibrarySourceType
  storageType?: 'local' | 'cloud_mount' | 'remote_cloud'
  riskControlEnabled?: boolean
  readRemoteNfo?: boolean
  networkPolicy?: 'direct' | 'proxy'
  remoteConnectionId?: number
  remoteRootPath?: string
  scanSchedule?: 'manual' | 'daily' | 'weekly'
  availabilityStatus: LibraryAvailabilityStatus
  lastAvailabilityCheckAt?: string
  uniqueMovieCount?: number
  storageLayoutMode?: 'inherit' | 'centralized' | 'per_movie_folder'
  effectiveStorageLayoutMode?: 'centralized' | 'per_movie_folder'
  autoImportLocalSidecar?: boolean
}

export type LibraryType = 'Standard' | 'Local' | 'Folder' | 'Imported'
export type LibrarySourceType = 'LocalStorage' | 'RemoteMount'
export type LibraryAvailabilityStatus = 'Online' | 'Offline'

export interface TaskItem {
  id: number
  type: string
  status: string
  name: string
  progress: number
  totalItems: number
  completedItems: number
  errorMessage?: string
  createdAt: string
  startedAt?: string
  completedAt?: string
  stage?: string
  provider?: string
  retryCount: number
  currentMovieId?: number
  resultSummary?: string
  libraryId?: number
  failureCategory?: string
  failureLabel?: string
  failureAdvice?: string
  proxyMode?: string
  httpStatus?: number
}

export interface SyncFailureSummary {
  category: string
  label: string
  advice: string
  detail?: string
  failedAt?: string
  taskId?: number
  provider?: string
  proxyMode?: string
  httpStatus?: number
}

export interface SuggestedMovieCode {
  code: string
  kind: string
  reason: string
}

export interface MetadataCandidate {
  source: string
  provider: string
  externalId: string
  code: string
  title?: string
  releaseDate?: string
  coverUrl?: string
  coverPreviewToken?: string
  exactCodeMatch: boolean
}

export interface MetadataCandidateSearchResult {
  movieId: number
  queryCode: string
  candidates: MetadataCandidate[]
  warnings: string[]
  originalFileName?: string
  suggestedCodes?: SuggestedMovieCode[]
  amaneEnabled?: boolean
}

export interface ApplyMetadataCandidateCommand {
  source: string
  provider: string
  externalId: string
  code?: string
  overwrite?: boolean
}

export interface ActorAvatarRefreshResult {
  actorId: number
  downloaded: boolean
  avatarFetchStatus: string
  message: string
}
export interface TaskLogItem { id: number; level: string; message: string; createdAt: string }
export interface TaskMutationResult { taskId: number; status: string; message: string }
export interface TaskCleanupResult { count: number; message: string }
export interface PlatformOpenResult { path: string; message: string }

export interface LibraryFolderInput {
  path: string
  includeSubfolders: boolean
  enabled: boolean
  scanMode: 'normal' | 'watch' | 'manual'
  excludePatterns: string[]
}

export interface LibraryInput {
  name: string
  description?: string
  enabled: boolean
  folders: LibraryFolderInput[]
  libraryType: LibraryType
  sourceType: LibrarySourceType
  storageType?: 'local' | 'cloud_mount' | 'remote_cloud'
  riskControlEnabled?: boolean
  readRemoteNfo?: boolean
  networkPolicy?: 'direct' | 'proxy'
  remoteConnectionId?: number
  remoteRootPath?: string
  scanSchedule?: 'manual' | 'daily' | 'weekly'
  storageLayoutMode?: 'inherit' | 'centralized' | 'per_movie_folder'
  autoImportLocalSidecar?: boolean
}

export interface LibraryMutationResult extends MutationResult { id: number }
export interface LibraryDeletePreview {
  libraryId: number
  name: string
  folderCount: number
  linkedFiles: number
  exclusiveMovieCount: number
  sharedMovieCount: number
  confirmationToken: string
  warnings: string[]
}
export interface LibraryMissingCleanupPreview {
  libraryId: number
  name: string
  missingFileCount: number
  affectedMovies: number
  orphanMovies: number
  confirmationToken: string
  warnings: string[]
}
export interface LibraryMissingCleanupResult {
  libraryId: number
  removedFiles: number
  affectedMovies: number
  removedMovies: number
  auditId: number
  message: string
}
export interface MissingMoviesPurgePreviewCommand {
  query?: string
  libraryId?: number
  actorId?: number
  ratingFilter?: string
  protectRatedOrFavorite?: boolean
  cleanStaleMissingFileLinks?: boolean
}
export interface MissingMoviesLibraryBreakdown {
  libraryId?: number
  libraryName: string
  count: number
}
export interface MissingMoviesPurgePreview {
  totalMissingMovies: number
  targetDeleteCount: number
  protectedRatedCount: number
  protectRatedOrFavorite: boolean
  byLibrary: MissingMoviesLibraryBreakdown[]
  samplePaths: string[]
  confirmationToken: string
  warnings: string[]
  staleMissingFileCount?: number
  staleSamplePaths?: string[]
}
export interface MissingMoviesPurgeExecuteCommand extends MissingMoviesPurgePreviewCommand {
  protectRatedOrFavorite: boolean
  confirmationToken: string
  expectedCount: number
  cleanStaleMissingFileLinks?: boolean
  expectedStaleFileCount?: number
}
export interface MissingMoviesPurgeResult {
  deletedMovies: number
  remainingMissingMovies: number
  auditId: number
  message: string
  removedStaleFileLinks?: number
}
export interface ScanLaunchResult { taskId: number; status: string; message: string }

export type FavoriteEntityType = 'actor' | 'genre' | 'studio' | 'director' | 'series'
export interface EntityFavoriteResult {
  entityType: FavoriteEntityType
  entityId: number
  favorite: boolean
  changed: boolean
  message: string
}
export interface NamedItem { id: number; name: string; isFavorite?: boolean }
export interface MediaFileItem {
  id: number
  path: string
  fileName: string
  extension?: string
  fileSize: number
  resolutionWidth?: number
  resolutionHeight?: number
  durationSeconds?: number
  sourceType: string
  existsState: string
  primary: boolean
  libraryId?: number
  fileHash?: string
  renamedByLmm?: boolean
  originalFileName?: string
  managedFileName?: string
  partIndex?: number
  edition?: string
  folderRelativePath?: string
}

export interface MovieDetail {
  id: number
  code?: string
  title?: string
  originalTitle?: string
  releaseDate?: string
  durationSeconds: number
  description?: string
  providerRating: number
  scraped: boolean
  scrapeStatus: string
  nfoPath?: string
  importedAt?: string
  updatedAt: string
  favorite: boolean
  userRating: number
  userRatingSet: boolean
  playCount: number
  lastPlayedAt?: string
  lastPositionSeconds: number
  notes?: string
  coverUrl?: string
  sourceUrl?: string
  metadataStatus: MetadataStatus
  mediaFiles: MediaFileItem[]
  actors: NamedItem[]
  directors: NamedItem[]
  tags: NamedItem[]
  genres: NamedItem[]
  studios: NamedItem[]
  series: NamedItem[]
  numberRecognition?: MovieNumberRecognition
  libraryType?: LibraryType
  lastSyncFailure?: SyncFailureSummary
}

export interface MovieNumberRecognition {
  originalFileName: string
  detectedNumber?: string
  normalizedNumber?: string
  matchedRule?: string
  confidence: number
  partIndex?: number
  warnings: string[]
}
export interface MovieNumberUpdateResult { changed: boolean; message: string; recognition: MovieNumberRecognition }

export interface EntityCard { id: number; name: string; movieCount: number; imageUrl?: string; isFavorite?: boolean }
export interface TypedEntityCard extends EntityCard { entityType: string }
export interface ActorProfileFieldSource { source: string; updatedAt: string; userEdited: boolean }
export interface ActorDetail { id: number; name: string; alias?: string; gender?: number; birthDate?: string; description?: string; heightCm?: number; cup?: string; birthPlace?: string; activityPeriod?: string; source?: string; categoryId?: number; avatarFetchStatus?: string; avatarFetchReason?: string; measurements?: string; bloodType?: string; debutDate?: string; sourceUrl?: string; fieldSources?: Record<string, ActorProfileFieldSource>; isFavorite?: boolean }
export interface CustomActorOption {
  id: number
  name: string
  alias?: string
  movieCount: number
  categoryId: number
  imageUrl?: string
  isFavorite?: boolean
  standardMovieCount?: number
  nonStandardMovieCount?: number
}
export interface ActorUnlinkMoviesResult {
  actorId: number
  unlinkedCount: number
  remainingMovies: number
  auditId?: number | null
  message: string
}
export interface ActorDemoteResult {
  demotedCount: number
  skippedCount: number
  auditId?: number | null
  message: string
}
export interface MisclassifiedCustomActorItem {
  id: number
  name: string
  alias?: string | null
  categoryId: number
  categoryName: string
  standardMovieCount: number
  nonStandardMovieCount: number
  totalMovieCount: number
  imageUrl?: string | null
}
export interface MisclassifiedCustomActorPreview {
  totalCustomActors: number
  totalAffected: number
  items: MisclassifiedCustomActorItem[]
}
export interface MislinkedActorMovieItem {
  actorId: number
  actorName: string
  movieId: number
  movieTitle: string
  filePath: string
  libraryName: string
  libraryType: string
  reason: string
  reasonLabel: string
  matchedAlias?: string | null
}
export interface MislinkedActorMoviesPreview {
  totalScannedRelations: number
  totalAffected: number
  affectedActorCount: number
  confirmationToken: string
  items: MislinkedActorMovieItem[]
  truncated: boolean
}
export interface MislinkedActorMoviesUnlinkPair {
  actorId: number
  movieId: number
}
export interface MislinkedActorMoviesUnlinkCommand {
  confirmationToken: string
  pairs?: MislinkedActorMoviesUnlinkPair[]
  allMatching?: boolean
  excludedPairs?: MislinkedActorMoviesUnlinkPair[]
}
export interface MislinkedActorMoviesUnlinkResult {
  unlinkedCount: number
  affectedActorCount: number
  skippedCount: number
  auditId?: number | null
  message: string
}
export interface ActorMovieRecalibrationCandidate {
  actorId: number
  actorName: string
  codedMovieCount: number
  suspectReason: 'CurrentPollution' | 'ShortKanaOrUltraShort' | 'EmptyProfileMultiMovie' | string
  suspectReasonLabel: string
  sampleCodes: string[]
  hasAvatar: boolean
}
export interface ActorMovieRecalibrationPreview {
  totalScannedActors: number
  suspectActorCount: number
  totalUniqueCodedMovies: number
  candidates: ActorMovieRecalibrationCandidate[]
}
export interface ActorMovieRecalibrationTaskSnapshot {
  id: number
  status: string
  progressCurrent: number
  progressTotal: number
  summary?: string | null
  errorMessage?: string | null
}
export interface ActorMovieRecalibrationStartResult extends ActorMovieRecalibrationTaskSnapshot {
  alreadyRunning: boolean
}
export interface ActorMovieRecalibrationChange {
  movieId: number
  code: string
  movieTitle: string
  previousActors: string[]
  updatedActors: string[]
  provider: string
}
export interface ActorMovieRecalibrationResult {
  totalMovies: number
  checkedMovies: number
  updatedMovies: number
  unchangedMovies: number
  skippedMovies: number
  failedMovies: number
  elapsedMs: number
  recentChanges: ActorMovieRecalibrationChange[]
}
export interface ActorMovieRecalibrationLatestState {
  activeTask?: ActorMovieRecalibrationTaskSnapshot | null
  latestCompletedAt?: string | null
  result?: ActorMovieRecalibrationResult | null
  latestFinishedTask?: ActorMovieRecalibrationTaskSnapshot | null
}
export interface ActorCategory { id: number; name: string; sortOrder: number; isSystem: boolean; actors: CustomActorOption[] }
export interface LibraryFolderOption {
  libraryId: number
  libraryName: string
  libraryType: string
  folderPath: string
  displayPath: string
  movieCount: number
}
export interface ActorLinkFoldersResult {
  actorId: number
  linkedCount: number
  folderCount: number
  auditId?: number | null
  message: string
}
export interface DirectWebAccessStatus {
  available: boolean
  enabled: boolean
  port: number
  message?: string | null
}
export interface ActorRecommendation {
  name: string
  source: string
  sourceLabel: string
  suggestedCategory: string
  movieCount: number
  movieIds: number[]
  sampleTitles: string[]
  existingActorId?: number
  alreadyLinked?: boolean
  suggestedAliases?: string[]
}
export interface ActorRecommendationAdoptItem { name: string; alias?: string; categoryId?: number; linkMatchedMovies: boolean; movieIds?: number[]; originalName?: string }
export interface ActorRecommendationAdoptResult { createdCount: number; promotedCount: number; linkedRelations: number; message: string; mergedCount?: number }
export interface AiActorRecommendationItemInput {
  key: string
  name: string
  source: string
  movieCount: number
  sampleTitles: string[]
  existingActorId?: number
}
export interface AiActorRecommendationDecision {
  key: string
  keep: boolean
  suggestedName?: string | null
  suggestedAliases: string[]
  confidence: number
  reason: string
}
export interface AiActorRecommendationFilterResult {
  model: string
  totalCount: number
  keptCount: number
  excludedCount: number
  decisions: AiActorRecommendationDecision[]
  elapsedMs: number
}
export interface ActorDuplicateGroup { groupKey: string; suggestedTargetName: string; reason: string; highConfidence: boolean; actors: CustomActorOption[] }
export interface ActorLinkMatchedResult { actorId: number; linkedCount: number; totalMovies: number; message: string }
export interface ActorLinkAllMatchedResult { scannedActors: number; updatedActors: number; linkedRelations: number; message: string }
export interface ActorMergeResult { changed: boolean; auditId: number; message: string; targetId: number; movieCount: number }
export interface EntityPageResult { items: EntityCard[]; total: number; limit: number; offset: number }
export interface AllEntitiesPageResult { items: TypedEntityCard[]; total: number; limit: number; offset: number }
export interface RandomMovieResult { item?: MediaItem; items: MediaItem[]; total: number; limit: number }
export interface AdvancedSearchFilters {
  query: string; actorId?: number; tagId?: number; directorId?: number; movieTagId?: number; customTagId?: number; genreId?: number; seriesId?: number; studioId?: number; favorite?: boolean; watched?: boolean; ratingMin?: number; ratingFilter?: string
  metadata?: string; fileStatus?: string; metadataStatus?: string; imageStatus?: string; recentDays?: number; playedWithinDays?: number; libraryId?: number; sort?: string; limit?: number; offset?: number; targetFields?: string[]; collapseFolders?: boolean
}
export interface PlaybackHistoryClearResult {
  clearedMovies: number; clearedHistoryRows: number; auditId: number; message: string
}
export interface MetadataOverview {
  totalMovies: number; scrapedMovies: number; completeMovies: number; pendingMovies: number; unscrapedMovies: number
  missingTitle: number; missingCover: number; missingFanart: number; missingPreview: number
  missingActors: number; missingTags: number; missingDescription: number; missingNfo: number; missingFiles: number
  missingScreenshots: number; missingGif: number; missingDirectors: number; missingSeries: number; missingStudios: number; missingCustomTags: number
}
export interface FilteredMovieSyncPreview { count: number }
export interface MetadataHealthField { key: string; missing: number; required: boolean }
export interface MetadataHealthScope { allMovies: number; standardMovies: number; localMovies: number; unassignedMovies: number }
export interface MetadataResourceCoverage { databaseMovies: number; physicalMovies: number; missingFileRecords: number; unregisteredFiles: number }
export interface MetadataNfoCoverage extends MetadataResourceCoverage { validPathMovies: number }
export interface MetadataHealthCoverage {
  standardNumberMovies: number; titleMovies: number; releaseDateMovies: number; studioMovies: number
  actorMovies: number; providerTagMovies: number; userTagMovies: number
  poster: MetadataResourceCoverage; fanart: MetadataResourceCoverage; preview: MetadataResourceCoverage; screenshot: MetadataResourceCoverage; nfo: MetadataNfoCoverage
  missingCoreImageMovies: number; invalidResourceRecords: number; unregisteredResources: number; resourceInventoryComplete: boolean
}
export interface MetadataHealthSummary {
  totalMovies: number; completeMovies: number; incompleteMovies: number; completeRate: number
  fields: MetadataHealthField[]; analysisDurationMs: number; analyzedAt: string
  scope: MetadataHealthScope; coverage: MetadataHealthCoverage; completeRule: string[]
  enabledFields?: string[]
}
export interface MetadataRepairScanCommand {
  poster: boolean; fanart: boolean; preview: boolean; screenshot: boolean; nfo: boolean
  repairInvalidPaths: boolean; registerUnregistered: boolean
}
export interface MetadataRepairLaunchResult { taskId: number; status: string; message: string }
export interface MetadataRepairCounts {
  scannedStandardMovies: number; eligibleMovies: number; excludedMissingMedia: number; excludedLowConfidence: number; excludedCodeMismatch: number
  unregisteredPoster: number; unregisteredFanart: number; unregisteredPreview: number; unregisteredScreenshot: number; unregisteredNfo: number
  safeRepairs: number; conflicts: number; lowConfidence: number; existingValidSkipped: number; invalidDatabaseRecords: number
  missingPhysicalFiles: number; unmatchedResources: number; applied: number; skipped: number; failed: number
}
export interface MetadataRepairProjection {
  completeMovies: number; posterMovies: number; fanartMovies: number; previewMovies: number; screenshotMovies: number
  nfoMovies: number; invalidResourceRecords: number; unregisteredResources: number
}
export interface MetadataRepairCandidate {
  itemId: string; movieId: number; number: string; videoPath: string; resourceType: string; existingRecordId?: number
  currentDatabasePath?: string; candidatePath?: string; evidence: string; confidence: number; action: string; status: string
  reason: string; safeToApply: boolean; willOverwrite: boolean; fileFingerprint?: string
}
export interface MetadataRepairPreview {
  taskId: number; status: string; stage: string; progress: number; confirmationToken: string; counts: MetadataRepairCounts
  before: MetadataRepairProjection; projected: MetadataRepairProjection; after?: MetadataRepairProjection; items: MetadataRepairCandidate[]; warnings: string[]
  createdAt: string; completedAt?: string; canExecute: boolean; canRollback: boolean; dryRun: boolean
}
export interface SyncBatchItemIssue { movieId: number; reason: string }
export interface SyncBatchLaunchResult { count: number; reused: number; skipped: number; failed: number; taskIds: number[]; issues: SyncBatchItemIssue[]; message: string }
export interface SyncBatchProgress { total: number; active: number; succeeded: number; failed: number }
export interface FilteredMovieSyncResult { count: number; message: string; reused?: number; skipped?: number; failed?: number; taskIds?: number[]; issues?: SyncBatchItemIssue[] }
export interface DuplicateMovie {
  movieId: number
  code: string
  title: string
  filePath: string
  fileHash?: string
  importedAt: string
  recommendation: string
  recommendationReasons: string[]
  fileName: string
  fileSize: number
  resolutionWidth: number
  resolutionHeight: number
  favorite: boolean
  userRating: number
  userRatingSet: boolean
  libraryName: string
  sourceType: string
  metadataScore: number
  renamedByLmm?: boolean
  edition?: string
  mediaFileId?: number | null
  durationSeconds?: number
}
export interface DuplicateGroup {
  rule: 'code' | 'path' | 'hash'
  key: string
  count: number
  items: DuplicateMovie[]
}
export interface DuplicateResults {
  totalGroups: number
  totalMovies: number
  codeGroups: number
  pathGroups: number
  hashGroups: number
  groups: DuplicateGroup[]
}
export interface MaintenanceStats {
  totalMovies: number
  healthyMovies: number
  problemMovies: number
  duplicateMovies: number
  missingImages: number
  missingNfo: number
  missingMetadata: number
  orphanFiles: number
  emptyDirectories: number
  cacheProblems: number
}
export interface MaintenanceIssue { category: string; severity: string; title: string; detail: string; movieId?: number; path?: string; actorId?: number }
export interface ActorProfileData { birthDate?: string; heightCm?: number; cup?: string; birthPlace?: string; activityPeriod?: string; description?: string; aliases?: string[]; avatarUrl?: string; measurements?: string; bloodType?: string; debutDate?: string; sourceUrl?: string }
export interface ActorProfileCandidate { source: string; matchedName: string; sourceUrl: string; confidence: number; profile: ActorProfileData }
export interface ActorProfilePreview { actorId: number; candidates: ActorProfileCandidate[]; warnings: string[] }
export interface ActorProfileCompleteLaunchResult { taskId: number; status: string; totalItems: number; message: string }
export interface ActorHealthAuditSummary {
  taskId?: number | null
  checkedAt: string
  highConfidenceDuplicateGroups: number
  pollutedProfileCount: number
  mislinkedMovieCount: number
  misclassifiedCustomCount: number
  safeEmptyWasteCount: number
  totalActionableCount: number
  summary: string
}
export interface ActorMaintenanceTaskRecordCommand {
  summary: string
  processedCount?: number
  highConfidenceDuplicateGroups?: number
  pollutedProfileCount?: number
  mislinkedMovieCount?: number
  misclassifiedCustomCount?: number
  safeEmptyWasteCount?: number
}
export interface MaintenancePath { kind: string; path: string; reason: string }
export interface MaintenanceReport {
  stats: MaintenanceStats
  issues: MaintenanceIssue[]
  orphanFiles: MaintenancePath[]
  directories: MaintenancePath[]
  duplicates: DuplicateResults
  limit: number
  offset: number
}
export type SmartOrganizationCategoryKey = 'duplicates' | 'missing-media' | 'metadata' | 'images' | 'tasks'
export interface SmartOrganizationCategory { key: SmartOrganizationCategoryKey; label: string; count: number }
export interface SmartOrganizationIssue { category: SmartOrganizationCategoryKey; severity: 'error' | 'warning'; title: string; detail: string; movieId?: number; taskId?: number; movieCode?: string | null; movieTitle?: string | null; missingFields?: string[] | null; hasSource?: boolean | null; webEnrichStatus?: string | null; webEnrichAttemptedAt?: string | null }
export interface SmartImageRepairBreakdown { missingPoster: number; missingFanart: number; noNumber: number; withNumber: number; missingLocalCover?: number; missingPreview?: number; missingScreenshot?: number }
export interface SmartDuplicateBreakdown { ruleGroups: number; multiFileGroups: number; visualGroups: number }
export interface SmartOrganizationReport {
  categories: SmartOrganizationCategory[]
  issues: SmartOrganizationIssue[]
  imageRepairBreakdown?: SmartImageRepairBreakdown
  ignoredMetadataIssues?: SmartOrganizationIssue[]
  duplicateBreakdown?: SmartDuplicateBreakdown
  ignoredImageIssues?: SmartOrganizationIssue[]
}
export interface MetadataHealthIgnoreResult {
  changed: boolean
  updatedCount: number
  totalIgnoredCount: number
  ignoredMovieIds: number[]
  message: string
}
export interface BatchNumberRepairCandidate {
  movieId: number
  fileName: string
  currentCode: string
  proposedCode: string
  matchedRule?: string
  confidence: number
  isScraped: boolean
  status: 'SafeUpdate' | 'ConflictDuplicate' | 'AlreadyScraped' | string
  conflictMovieIds: number[]
}
export interface BatchNumberRepairPreview {
  checkedMovies: number
  safeUpdateCount: number
  conflictCount: number
  alreadyScrapedCount: number
  unrecognizedCount: number
  confirmationToken: string
  candidates: BatchNumberRepairCandidate[]
}
export interface BatchNumberRepairExecuteResult {
  updatedMovies: number
  skippedMovies: number
  suffixTagsAdded: number
  message: string
}
export interface FilenameSuffixBackfillResult {
  checkedMovies: number
  updatedMovies: number
  tagsAdded: number
  mergedDuplicateCategories: number
  message: string
}
export interface MutationResult { changed: boolean; auditId: number; message: string }
export interface TagSuggestion { id: number; name: string; evidenceMovies: number; reason: string }
export interface ImpactPreview { operation: string; entityId: number; name: string; affectedMovies: number; confirmationToken: string; warnings: string[] }
export interface ActorRepairPreview { candidateActors: number; affectedRelations: number; confirmationToken: string; warnings: string[] }
export interface NeighborResult { previousId?: number; nextId?: number }
export interface SafeDeletePathPreview { kind: string; path: string; exists: boolean; size: number; willDelete: boolean; status: string; reason?: string }
export interface SafeDeleteMoviePreview {
  movieId: number
  code: string
  title: string
  primaryPath?: string
  primaryExists: boolean
  estimatedBytes: number
  databaseInfo: string[]
  files: SafeDeletePathPreview[]
  warnings: string[]
}
export interface SafeDeletePreview {
  mode: 'metadata' | 'media' | 'permanent'
  deleteDatabaseInfo: boolean
  movieCount: number
  estimatedBytes: number
  deletesOriginalMedia: boolean
  requiresStrongConfirmation: boolean
  downgradedToDatabaseOnly?: boolean
  downgradeReason?: string
  confirmationToken: string
  warnings: string[]
  items: SafeDeleteMoviePreview[]
}
export interface SafeDeletePreviewCommand { movieIds: number[]; mode: 'metadata' | 'media' | 'permanent'; deleteDatabaseInfo?: boolean; preserveMovies?: boolean; mediaFileIds?: number[] }
export interface SafeDeleteLaunchResult { taskIds?: number[]; taskId: number; status: string; totalItems: number; message: string }
export interface DuplicateDeleteGroupCommand { groupKey: string; keepMovieId: number; candidateMovieIds: number[] }
export interface DuplicateMergePreview {
  groupKey: string
  keepMovieId: number
  deleteMovieIds: number[]
  favoriteWillMerge: boolean
  ratingToApply?: number
  ratingConflict: boolean
  ratingConflictDetail?: string
  tagsToMerge: string[]
  playCountToApply: number
  lastPlayedAtToApply?: string
  notesConflict: boolean
  notesConflictDetail?: string
  warnings: string[]
}
export interface DuplicateDeletePreview {
  safeDelete: SafeDeletePreview
  merges: DuplicateMergePreview[]
  canExecute: boolean
  confirmationToken: string
  warnings: string[]
  blockers: string[]
}

export interface ImageAsset {
  id: number; type: string; url?: string; thumbnailUrl?: string; ownership: string; locked: boolean; derived: boolean
  primary: boolean; validationStatus: string; width: number; height: number; fileSize: number
  provider?: string; downloadedAt?: string; directory?: string; fileHash?: string
}
export interface ImageMutationResult { changed: boolean; message: string }
export type PlaybackUnavailableReason = 'MissingFile' | 'RemoteUnsupported' | 'ServerUnreachable' | 'NoSource'
/** Wire contract returned by /api/videos/{movieId}/play-source. */
export type PlaybackSource =
  | { type: 'LocalFile'; path?: string; url?: never; mediaFileId?: number; extension?: string }
  // HttpStream is retained for compatibility with the current Server contract;
  // the client normalizes it to RemoteStream before any player is invoked.
  | { type: 'HttpStream' | 'RemoteStream'; path?: never; url?: string; mediaFileId?: number; extension?: string; fnosHostPath?: string }
  | { type: 'Unavailable'; reason?: PlaybackUnavailableReason; message?: string; mediaFileId?: number; extension?: string }
export interface ServerInfo { product: string; version: string; apiVersion: string; platform: string; databaseSchemaVersion: number; capabilities: Record<string, boolean> }
export interface PlaybackRecordCommand { mediaFileId: number; startedAt: string; endedAt: string; playerName?: string }
export interface ImageDisplaySelectionResult { changed: boolean; requiresConfirmation: boolean; message: string }
export interface CoverCrop { mode: 'AutoFace' | 'Left' | 'Center' | 'Right'; focusX: number; focusY: number; manual: boolean }
export interface ImageTaskLaunchResult { taskId: number; status: string; type: string; message: string }
export interface ImageCachePreview {
  entries: number; existingEntries: number; missingEntries: number; bytes: number
  confirmationToken: string; warnings: string[]
}
export interface ImageCacheCleanupResult { deletedEntries: number; deletedBytes: number; failedEntries: number; message: string }
export interface ImageCacheRebuildLaunchResult { taskId: number; status: string; totalItems: number; message: string }
export interface NfoData {
  code: string; title?: string; originalTitle?: string; plot?: string; rating?: number; releaseDate?: string
  runtimeMinutes?: number; director?: string; studio?: string; publisher?: string; country?: string
  actors: string[]; tags: string[]; genres: string[]; series: string[]; imageReferences: string[]; source?: string; sourceId?: string
}
export interface NfoPreview {
  movieId: number; path: string; ownership: string; locked: boolean; exists: boolean; canApply: boolean
  confirmationToken: string; changes: string[]; conflicts: string[]; warnings: string[]; data: NfoData
}
export interface NfoMutationResult { changed: boolean; path: string; ownership: string; locked: boolean; message: string }
export interface OrganizerLearnRule { kind: 'noise' | 'alias'; from: string; to?: string }
export interface OrganizerItem {
  movieId: number
  mediaFileId: number
  sourcePath: string
  destinationPath: string
  operation: string
  valid: boolean
  conflict?: string
  fileSize: number
  ruleKind?: string
  reason?: string
  suggestedCleanTitle?: string
  detectedActorId?: number
  detectedActorName?: string
  needsManualAttention?: boolean
  isAutoNumbered?: boolean
  aiRecommended?: boolean
  aiShortenEligible?: boolean
}
export interface OrganizerAiShortenItemDto {
  mediaFileId: number
  movieId: number
  destinationPath: string
  suggestedCleanTitle?: string
  reason?: string
  aiRecommended: boolean
  fromCache: boolean
}
export interface OrganizerAiShortenResponse {
  items: OrganizerAiShortenItemDto[]
  elapsedMs: number
}
export interface OrganizerPreview { taskId: number; status: string; confirmationToken: string; items: OrganizerItem[]; warnings: string[]; validItems: number; conflictItems: number; alreadyRenamedCount?: number }
export interface OrganizerLaunchResult { taskId: number; status: string; totalItems: number; message: string }

export interface DeleteTaskState {
  taskId: number; status: string; movieIds: number[]; success: number; failed: number; remaining: number
  items: { movieId: number; status: string; message: string }[]
}

export interface OrphanResourceSummary { status: string; taskId?: number; completedAt?: string; total: number; confirmed: number; possible: number; unknown: number; estimatedBytes: number; stale: boolean; missing?: number; referenced?: number }
export interface OrphanResourceItem { id: number; originalMovieId?: number; kind: string; path?: string; size: number; classification: string; reason: string }
export interface OrphanResourcePage { items: OrphanResourceItem[]; total: number; limit: number; offset: number }
export interface OrphanCleanPreview { confirmationToken: string; estimatedBytes: number; items: OrphanResourceItem[] }
export interface OrphanMissingCleanResult { cleaned: number; skipped: number; message: string }
export interface SmartImageRepairTask { taskId: number; movieId: number; status: string; message?: string; taskType?: string }
export interface SmartScreenshotBackfillResult { created: number; skipped: number; taskIds: number[]; message: string; skippedCloudCount?: number }

export interface SidecarImportOptions {
  libraryId?: number | null
  movieIds?: number[] | null
  importNfo: boolean
  importImages: boolean
  importExtrafanart: boolean
  overwriteExisting: boolean
}

export interface SidecarImportPreviewItem {
  movieId: number
  code: string
  title?: string
  videoPath: string
  directoryPath: string
  dedicatedFolder: boolean
  sourceFlavor: string
  status: 'Ready' | 'Skipped' | 'Conflict'
  reason: string
  nfoPath?: string
  posterPath?: string
  fanartPath?: string
  extrafanartCount: number
  willWriteFields: string[]
  willWriteImages: string[]
  skippedReasons: string[]
}

export interface SidecarImportPreviewCounts {
  scannedMovies: number
  readyMovies: number
  skippedMovies: number
  conflictMovies: number
  nfoMatchedCount: number
  posterMatchedCount: number
  fanartMatchedCount: number
  extrafanartMatchedCount: number
}

export interface SidecarImportPreview {
  confirmationToken: string
  options: SidecarImportOptions
  counts: SidecarImportPreviewCounts
  items: SidecarImportPreviewItem[]
  itemsTruncated: boolean
  warnings: string[]
  createdAt: string
}

export interface SidecarImportLaunchResult {
  taskId: number
  status: string
  totalItems: number
  message: string
}

export interface SidecarImportTaskStatus {
  taskId: number
  status: string
  stage: string
  progress: number
  totalItems: number
  completedItems: number
  importedCount: number
  skippedCount: number
  failedCount: number
  resultSummary?: string
  errorMessage?: string
  warnings: string[]
  createdAt: string
  completedAt?: string
}

export interface NfoEditorStatus {
  hasNfo: boolean
  path?: string
  ownership: string
  locked: boolean
  defaultWriteNfo: boolean
  targetPath?: string
}

export interface MovieMetadataEditorState {
  movieId: number
  libraryType: string
  primaryFileName?: string
  primaryFilePath?: string
  code: string
  title: string
  originalTitle: string
  releaseDate: string
  runtimeMinutes: number
  providerRating: number
  userRating: number
  userRatingSet: boolean
  studio: string
  director: string
  series: string
  publisher: string
  description: string
  actors: string[]
  genres: string[]
  tags: string[]
  lockedFields: string[]
  nfo: NfoEditorStatus
}

export interface MovieMetadataEditorSaveCommand {
  code?: string
  title?: string
  originalTitle?: string
  releaseDate?: string
  runtimeMinutes: number
  providerRating?: number
  userRating?: number
  clearUserRating: boolean
  studio?: string
  director?: string
  series?: string
  publisher?: string
  description?: string
  actors: string[]
  genres: string[]
  tags: string[]
  lockedFields: string[]
  writeNfo: boolean
  nfoPolicy?: string
}

export interface MovieMetadataEditorSaveResult {
  changed: boolean
  message: string
  lockedFields: string[]
  nfoWritten: boolean
  nfoPath?: string
  nfoMessage?: string
}

export interface MovieMetadataFilenameParseResult {
  code: string
  title: string
  releaseDate: string
  genres: string[]
  tags: string[]
}

export interface MovieMetadataNfoImportDraft {
  code: string
  title: string
  originalTitle: string
  releaseDate: string
  runtimeMinutes: number
  providerRating: number
  studio: string
  director: string
  series: string
  publisher: string
  description: string
  actors: string[]
  genres: string[]
  tags: string[]
}

export interface MovieMetadataNfoPreview {
  xml: string
  targetPath?: string
}

export interface SeekPreviewInfo {
  status: 'ready' | 'generating' | 'unavailable'
  intervalSeconds: number
  cols: number
  rows: number
  tileWidth: number
  tileHeight: number
  count: number
  durationSeconds: number
  imageUrl?: string | null
}

export interface VideoSubtitleTrack {
  index: number
  label: string
  language: string
  format: string
  fileName: string
  url: string
  source?: 'managed' | 'sidecar' | 'cloud'
  deletable?: boolean
}

export interface VideoSubtitleList {
  items: VideoSubtitleTrack[]
}

export interface VisualDuplicateItem {
  movieId: number
  mediaFileId: number
  code: string
  title: string
  fileName: string
  filePath: string
  fileSize: number
  resolutionWidth: number
  resolutionHeight: number
  durationSeconds: number
  estimatedBitrateKbps: number
  libraryName: string
  sourceType: string
  edition?: string | null
  rating: number
  favorite: boolean
  hasCover?: boolean
  recommendation: string
  recommendationReasons: string[]
  matchedSecond?: number | null
}

export interface VisualDuplicateGroup {
  groupKey: string
  similarityPercent: number
  averageHammingDistance: number
  count: number
  items: VisualDuplicateItem[]
  matchKind?: 'same_length' | 'offset_match' | 'partial_overlap' | string
  matchedFrames?: number
  totalComparedFrames?: number
  estimatedOffsetSeconds?: number
}

export interface VisualDuplicateStatus {
  state: 'Idle' | 'Running' | 'Completed' | 'Cancelled' | 'Failed'
  scope: 'uncoded' | 'all' | string
  libraryId?: number | null
  maxDistance: number
  totalCandidates: number
  processed: number
  cachedHits: number
  newlyExtracted: number
  failedCount: number
  ffmpegAvailable: boolean
  scannedAt?: string | null
  error?: string | null
  groups: VisualDuplicateGroup[]
  mode?: 'fast' | 'cross' | 'deep' | string
  concurrency?: number
  phase?: string
  itemsPerSecond?: number
  estimatedRemainingSeconds?: number | null
  taskId?: number | null
}

export interface MultiFileVisualVerifyPair {
  fileAId: number
  fileBId: number
  fileAName: string
  fileBName: string
  verdict: 'duplicate' | 'partial_overlap' | 'distinct' | 'insufficient' | string
  similarityPercent: number
  matchedFrames: number
  minValidFrames: number
  avgDistance: number
  offsetSeconds: number
  matchedSecondA?: number
  matchedSecondB?: number
}

export interface MultiFileVisualVerifyMovie {
  movieId: number
  verdict: 'duplicate' | 'partial_overlap' | 'distinct' | 'insufficient' | string
  label: string
  summary: string
  maxSimilarityPercent: number
  matchedFrames: number
  estimatedOffsetSeconds: number
  pairs: MultiFileVisualVerifyPair[]
}

export interface MultiFileVisualVerifyResult {
  ffmpegAvailable: boolean
  verifiedMovies: number
  newlyExtracted: number
  cachedHits: number
  items: MultiFileVisualVerifyMovie[]
}

export interface EmptyActorItem {
  id: number
  name: string
  source: string
  alias?: string | null
  isCustom: boolean
  hasUserEditedProfile: boolean
  hasAvatar: boolean
  createdAt?: string | null
  isFavorite?: boolean
  reason?: 'Empty' | 'Male' | 'DirtyName' | 'AmateurName' | 'ShortKanaBucket' | string
  movieCount?: number
}

export interface EmptyActorCleanPreview {
  totalEmpty: number
  eligibleCount: number
  systemCount: number
  customCount: number
  userEditedCount: number
  avatarFileCount: number
  includeCustom: boolean
  includeUserEdited: boolean
  confirmationToken: string
  items: EmptyActorItem[]
  truncated: boolean
  favoriteCount?: number
  includeFavorites?: boolean
  maleActorCount?: number
  dirtyNameCount?: number
  amateurNameCount?: number
  shortKanaBucketCount?: number
  includeMaleActors?: boolean
  includeDirtyNames?: boolean
  includeAmateurNames?: boolean
  includeShortKanaBuckets?: boolean
  protectedSkippedCount?: number
}

export interface EmptyActorCleanCommand {
  confirmationToken: string
  includeCustom?: boolean
  includeUserEdited?: boolean
  actorIds?: number[]
  excludedIds?: number[]
  allMatching?: boolean
  includeFavorites?: boolean
  includeMaleActors?: boolean
  includeDirtyNames?: boolean
  includeAmateurNames?: boolean
  includeShortKanaBuckets?: boolean
  protectedSkippedCount?: number
}

export interface EmptyActorCleanResult {
  deletedCount: number
  skippedCount: number
  retainedAvatarCount: number
  auditId?: number | null
  message: string
}

export interface PollutedActorItem {
  id: number
  name: string
  movieCount: number
  aliasCount: number
  safeFullAliasCount: number
  aliasSample?: string | null
  reason: 'AliasExplosion' | 'ShortNamePolluted' | 'InvalidZeroDate' | string
  reasonLabel: string
  repairAction: 'ResetAutoProfile' | 'ClearZeroDatesOnly' | string
  hasAutoAvatar: boolean
  hasUserEditedProfile: boolean
  invalidBirthDate?: string | null
  invalidDebutDate?: string | null
}

export interface ActorProfilePollutionPreview {
  totalScanned: number
  totalAffected: number
  aliasExplosionCount: number
  shortNamePollutedCount: number
  zeroDateOnlyCount: number
  autoAvatarCount: number
  confirmationToken: string
  items: PollutedActorItem[]
  truncated: boolean
}

export interface ActorProfilePollutionRepairCommand {
  confirmationToken: string
  actorIds?: number[]
  allMatching?: boolean
  excludedIds?: number[]
  clearAutoAvatars?: boolean
}

export interface ActorProfilePollutionRepairResult {
  repairedCount: number
  resetProfileCount: number
  clearedZeroDateCount: number
  clearedAvatarCount: number
  skippedCount: number
  auditId?: number | null
  message: string
}

export interface MultiFileDuplicateFile {
  mediaFileId: number
  libraryId: number
  libraryName: string
  isReadOnlyLibrary: boolean
  filePath: string
  fileName: string
  fileSize: number
  resolutionWidth: number
  resolutionHeight: number
  durationSeconds: number
  isPrimary: boolean
  partIndex?: number | null
  edition: string
  editionKey: string
  hasExplicitPartMarker: boolean
  hasSuspectPart: boolean
  suspectPartReason?: string | null
  createdAt: string
  recommendedKeep: boolean
  autoSelectForDelete: boolean
  keepReasons: string[]
  clusterId?: number | null
  isDistinctClip?: boolean
  clusterNote?: string | null
}

export interface MultiFileDuplicateGroup {
  movieId: number
  code: string
  title: string
  bucket: 'same_edition_dup' | 'cross_edition' | 'normal_parts' | string
  bucketLabel: string
  sameEditionSubType?: string | null
  hasSuspectPart: boolean
  suspectPartReason?: string | null
  recommendedKeepFileId: number
  files: MultiFileDuplicateFile[]
}

export interface MultiFileDuplicateResults {
  totalGroups: number
  actionableGroups?: number
  sameEditionGroups: number
  crossEditionGroups: number
  suspectPartGroups: number
  normalPartGroups: number
  totalExtraFiles: number
  estimatedReclaimBytes: number
  groups: MultiFileDuplicateGroup[]
}

export interface ClearSuspectPartIndexResult {
  clearedFiles: number
  affectedMovies: number
  message: string
}

export interface RenameKeptDuplicateCommand {
  movieId: number
  mediaFileId?: number | null
  newTitle?: string | null
  newFileName?: string | null
}

export interface RenameKeptDuplicateResult {
  changed: boolean
  title: string
  fileName?: string | null
  filePath?: string | null
  message: string
}

export interface CloudLibraryScreenshotBatchResult {
  created: number
  reused: number
  skippedExisting: number
  remainingUnqueued: number
  mode: 'cover' | 'normal'
  taskIds: number[]
  message: string
}


