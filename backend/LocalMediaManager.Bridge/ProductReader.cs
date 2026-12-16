using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MetadataCheckDto(string Key, string Label, bool Complete);
public sealed record MetadataStatusDto(string State, string Icon, string Label, IReadOnlyList<string> MissingItems, IReadOnlyList<MetadataCheckDto> Checks);
public sealed record MediaCardDto(long DataId, string Code, string Title, string Path, double Grade,
    bool Favorite, string ReleaseDate, string ImportedAt, string? CoverUrl, MetadataStatusDto MetadataStatus)
{
    // These values are projected with the movie-wall query so cards do not need per-card database reads.
    public long FileCount { get; init; } = 1;
    public long SegmentCount { get; init; }
    public CoverCropDto? CoverCrop { get; init; }
    public bool IsFolderCollection { get; init; }
    public long? FolderLibraryId { get; init; }
    public string? FolderPath { get; init; }
    public string? FolderLibraryName { get; init; }
    public long FolderItemCount { get; init; }
    public long FolderSubfolderCount { get; init; }
    public long FolderTotalBytes { get; init; }
    public string StorageType { get; init; } = "local";
    public string LibraryType { get; init; } = "Standard";
}
public sealed record DashboardActivityDto(string Type, string Title, string Detail, string? CreatedAt, long? MovieId);
public sealed record DashboardEntityDto(long Id, string Name, long MovieCount);
public sealed record DashboardLibraryDto(long Id, string Name, long MovieCount, long FileBytes, string? LastUpdatedAt);
public sealed record DashboardMaintenanceDto(long HealthyMovies, long PendingMovies, long UnscrapedMovies, long DuplicateMovies,
    long MissingImages, long MissingNfo, long? CacheProblems, long InvalidResourceRecords, long UnregisteredResources);
public sealed record DashboardMetadataCompletionDto(long? PendingCompletion, long? ProviderAllFailed,
    long? NumberAnomalies, long? OfflineRepairable, long? EligiblePool, long? SelectedBatch, string? EvidenceAt);
public sealed record PersonalRecommendationDto(MediaCardDto Item, IReadOnlyList<string> Reasons, int Score);
public sealed record DashboardDto(long MovieCount, long StandardMovieCount, long LocalMovieCount, long UnassignedMovieCount,
    long FavoriteCount, long PlayedCount, long MissingFileCount,
    long LibraryCount, long ActiveTaskCount, long CompleteMetadataCount, long PendingMetadataCount, long UnscrapedCount,
    long ActorCount, long DirectorCount, long TagCount, long SeriesCount, long StudioCount,
    DashboardMaintenanceDto Maintenance, MetadataHealthSummary MetadataHealth,
    DashboardMetadataCompletionDto MetadataCompletion,
    IReadOnlyList<DashboardActivityDto> RecentActivity, IReadOnlyList<DashboardLibraryDto> Libraries,
    IReadOnlyList<DashboardEntityDto> TopTags, IReadOnlyList<DashboardEntityDto> TopActors,
    IReadOnlyList<DashboardEntityDto> TopDirectors, IReadOnlyList<DashboardEntityDto> TopStudios,
    IReadOnlyList<DashboardEntityDto> TopSeries, IReadOnlyList<PersonalRecommendationDto> Recommendations,
    IReadOnlyList<MediaCardDto> RecentImports, IReadOnlyList<MediaCardDto> RecentPlays);
public sealed record SearchEntityDto(long Id, string Name, long MovieCount);
public sealed record GlobalSearchDto(string Query, IReadOnlyList<MediaCardDto> Movies,
    IReadOnlyList<SearchEntityDto> Actors, IReadOnlyList<SearchEntityDto> Tags);
public sealed record TagSuggestionDto(long Id, string Name, int EvidenceMovies, string Reason);
public sealed record LibraryFolderDto(long Id, string Path, bool Enabled, bool IncludeSubfolders, string ScanMode,
    string? LastScannedAt, IReadOnlyList<string> ExcludePatterns);
public sealed record LibraryDto(long Id, string Name, string? Description, bool Enabled, long MovieCount,
    long MissingCount, IReadOnlyList<LibraryFolderDto> Folders, string LibraryType, string SourceType,
    string AvailabilityStatus, string? LastAvailabilityCheckAt, long UniqueMovieCount = 0, long MissingFileCount = 0,
    string StorageLayoutMode = "inherit", string EffectiveStorageLayoutMode = "centralized",
    string StorageType = "local", bool RiskControlEnabled = true, bool ReadRemoteNfo = false,
    string NetworkPolicy = "direct", long? RemoteConnectionId = null, string RemoteRootPath = "",
    string ScanSchedule = "manual", bool AutoImportLocalSidecar = false);
public sealed record TaskStatusCountDto(string Type, string Status, long Count);
public sealed record TaskPageDto(IReadOnlyList<TaskDto> Items, long Total, int Limit, int Offset, IReadOnlyList<TaskStatusCountDto> Counts);
public sealed record TaskDto(long Id, string Type, string Status, string Name, double Progress, long TotalItems,
    long CompletedItems, string? ErrorMessage, string CreatedAt, string? StartedAt, string? CompletedAt,
    string? Stage, string? Provider, long RetryCount, long? CurrentMovieId, string? ResultSummary, long? LibraryId = null,
    string? FailureCategory = null, string? FailureLabel = null, string? FailureAdvice = null);
public sealed record TaskLogDto(long Id, string Level, string Message, string CreatedAt);
public sealed record NamedDto(long Id, string Name, bool IsFavorite = false);
public sealed record MediaFileDto(long Id, string Path, string FileName, string? Extension, long FileSize,
    string SourceType, string ExistsState, bool Primary, string? FileHash = null, bool RenamedByLmm = false,
    string? OriginalFileName = null, string? ManagedFileName = null, int? PartIndex = null,
    string? Edition = null, string? FolderRelativePath = null, int ResolutionWidth = 0, int ResolutionHeight = 0, long DurationSeconds = 0,
    long LibraryId = 0);
public sealed record MovieDetailDto(long Id, string? Code, string? Title, string? OriginalTitle, string? ReleaseDate,
    long DurationSeconds, string? Description, double ProviderRating, bool Scraped, string ScrapeStatus,
    string? NfoPath, string? ImportedAt, string UpdatedAt, bool Favorite, double UserRating, bool UserRatingSet, long PlayCount,
    string? LastPlayedAt, long LastPositionSeconds, string? Notes, string? CoverUrl, string? SourceUrl,
    MetadataStatusDto MetadataStatus, IReadOnlyList<MediaFileDto> MediaFiles, IReadOnlyList<NamedDto> Actors, IReadOnlyList<NamedDto> Directors, IReadOnlyList<NamedDto> Tags,
    IReadOnlyList<NamedDto> Genres, IReadOnlyList<NamedDto> Studios, IReadOnlyList<NamedDto> Series,
    MovieNumberExtractionResult? NumberRecognition, string LibraryType = "Standard",
    SyncFailureSummary? LastSyncFailure = null);
public sealed record EntityCardDto(long Id, string Name, long MovieCount, string? ImageUrl, bool IsFavorite = false);
public sealed record ActorDetailDto(long Id, string Name, string? Alias, int? Gender, string? BirthDate, string? Description,
    int? HeightCm, string? Cup, string? BirthPlace, string? ActivityPeriod, string? Source = null, long? CategoryId = null,
    string? AvatarFetchStatus = null, string? AvatarFetchReason = null,
    string? Measurements = null, string? BloodType = null, string? DebutDate = null, string? SourceUrl = null,
    IReadOnlyDictionary<string, ActorProfileFieldSource>? FieldSources = null, bool IsFavorite = false);
public sealed record EntityPageDto(IReadOnlyList<EntityCardDto> Items, long Total, int Limit, int Offset);
public sealed record TypedEntityCardDto(string EntityType, long Id, string Name, long MovieCount, string? ImageUrl, bool IsFavorite = false);
public sealed record AllEntitiesPageDto(IReadOnlyList<TypedEntityCardDto> Items, long Total, int Limit, int Offset);
public sealed record RandomMovieDto(MediaCardDto? Item, IReadOnlyList<MediaCardDto> Items, long Total, int Limit);
internal sealed record AdvancedSearchPlan(string Condition, IReadOnlyList<(string Name, object Value)> Parameters, string OrderBy, bool FilePresenceFirst = true);
internal sealed record EntityConfig(string Table, string Relation, string Key, string EntityCondition, Func<long, string?> ImageUrl)
{
    public static EntityConfig? For(string type, string bridgeUrl) => type.ToLowerInvariant() switch {
        "actors" => new("Actors", "MovieActors", "ActorId", "", id => $"{bridgeUrl}/api/actors/{id}/image?variant=thumbnail"),
        "directors" => new("Directors", "MovieDirectors", "DirectorId", "", _ => null),
        "tags" or "custom-tags" => new("Tags", "MovieTags", "TagId", ProductReader.CustomTagCondition("e"), _ => null),
        "movie-tags" => new("Tags", "MovieTags", "TagId", ProductReader.NotStatusBadgeTagCondition("e"), _ => null),
        "genres" => new("Genres", "MovieGenres", "GenreId", "", _ => null),
        "studios" => new("Studios", "MovieStudios", "StudioId", "", _ => null),
        "series" => new("Series", "MovieSeries", "SeriesId", "", _ => null),
        _ => null,
    };
}
public sealed record MediaPageDto(IReadOnlyList<MediaCardDto> Items, long Total, int Limit, int Offset);
public sealed record FolderEntryDto(string Name, int ItemCount);
public sealed record FolderPageDto(IReadOnlyList<FolderEntryDto> Folders, MediaPageDto Movies, string CurrentPath);
public sealed record FolderSubfolderSummaryDto(string Name, string RelativePath, long ItemCount, string? CoverUrl, long? CoverMovieId);
public sealed record FolderCollectionDetailDto(
    long LibraryId,
    string LibraryName,
    string FolderPath,
    string FolderName,
    string? CoverUrl,
    long? CoverMovieId,
    long TotalItems,
    long MatchedItems,
    long TotalBytes,
    long RatedCount,
    long DirectItemCount,
    IReadOnlyList<FolderSubfolderSummaryDto> Subfolders,
    MediaPageDto Movies,
    long? CustomCoverMovieId = null);
public sealed record MetadataOverviewDto(long TotalMovies, long ScrapedMovies, long CompleteMovies, long PendingMovies, long UnscrapedMovies,
    long MissingTitle, long MissingCover, long MissingFanart, long MissingPreview, long MissingActors, long MissingTags,
    long MissingDescription, long MissingNfo, long MissingFiles, long MissingScreenshots, long MissingGif, long MissingDirectors,
    long MissingSeries, long MissingStudios, long MissingCustomTags);
public sealed record DiagnosticItemDto(string Severity, string Code, string Title, string Detail, long Count);
public sealed record DiagnosticsDto(string Integrity, long ForeignKeyErrors, IReadOnlyList<DiagnosticItemDto> Items);
public sealed record NeighborsDto(long? PreviousId, long? NextId);
public sealed record DuplicateMovieDto(long MovieId, string Code, string Title, string FilePath, string? FileHash, string ImportedAt,
    string Recommendation, IReadOnlyList<string> RecommendationReasons, string FileName, long FileSize, int ResolutionWidth,
    int ResolutionHeight, bool Favorite, double UserRating, bool UserRatingSet, string LibraryName, string SourceType, int MetadataScore,
    bool RenamedByLmm = false, string? Edition = null, long? MediaFileId = null, double DurationSeconds = 0);
public sealed record DuplicateGroupDto(string Rule, string Key, long Count, IReadOnlyList<DuplicateMovieDto> Items);
public sealed record DuplicateResultsDto(long TotalGroups, long TotalMovies, long CodeGroups, long PathGroups, long HashGroups, IReadOnlyList<DuplicateGroupDto> Groups);
public sealed record MultiFileDuplicateFileDto(
    long MediaFileId,
    long LibraryId,
    string LibraryName,
    bool IsReadOnlyLibrary,
    string FilePath,
    string FileName,
    long FileSize,
    int ResolutionWidth,
    int ResolutionHeight,
    double DurationSeconds,
    bool IsPrimary,
    int? PartIndex,
    string Edition,
    string EditionKey,
    bool HasExplicitPartMarker,
    bool HasSuspectPart,
    string? SuspectPartReason,
    string CreatedAt,
    bool RecommendedKeep,
    bool AutoSelectForDelete,
    IReadOnlyList<string> KeepReasons,
    int? ClusterId = null,
    bool IsDistinctClip = false,
    string? ClusterNote = null);
public sealed record MultiFileDuplicateGroupDto(
    long MovieId,
    string Code,
    string Title,
    string Bucket,
    string BucketLabel,
    string? SameEditionSubType,
    bool HasSuspectPart,
    string? SuspectPartReason,
    long RecommendedKeepFileId,
    IReadOnlyList<MultiFileDuplicateFileDto> Files);
public sealed record MultiFileDuplicateResultsDto(
    long TotalGroups,
    long SameEditionGroups,
    long CrossEditionGroups,
    long SuspectPartGroups,
    long NormalPartGroups,
    long TotalExtraFiles,
    long EstimatedReclaimBytes,
    IReadOnlyList<MultiFileDuplicateGroupDto> Groups,
    long ActionableGroups = 0);

public static class ProductReader
{
    // Schema is created by migrations before request handling. Cache only
    // positive table hits: a table added later still gets discovered, while the
    // stable production schema stops paying a separate SQLite open per probe.
    private static readonly ConcurrentDictionary<string, bool> KnownTables = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> KnownColumns = new(StringComparer.OrdinalIgnoreCase);
    public static async Task<IReadOnlyList<TagSuggestionDto>> ReadTagSuggestionsAsync(string databasePath, long movieId)
    {
        return await new TagCatalogService(databasePath).ReadSuggestionsAsync(movieId);
    }
    public static async Task<DashboardDto> ReadDashboardAsync(string databasePath, string bridgeUrl, MetadataHealthSummary? health,
        CancellationToken token = default, bool deferCacheFileCheck = false)
    {
        await using var connection = await OpenAsync(databasePath);
        long dashboardStarted = Stopwatch.GetTimestamp();
        void RecordPhase(string phase, long started, string result = "Success") =>
            PerformanceDiagnosticsRuntime.Service?.Record("Dashboard", "SnapshotRefresh", $"DASHBOARD_{phase}",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, result, null,
                new Dictionary<string, object?> { ["databaseConnectionHeld"] = connection.State != System.Data.ConnectionState.Closed, ["totalElapsedMs"] = Stopwatch.GetElapsedTime(dashboardStarted).TotalMilliseconds });
        long phaseStarted = Stopwatch.GetTimestamp();
        bool hasDirectors = await HasDirectorsAsync(connection);
        RecordPhase("SCHEMA", phaseStarted);
        phaseStarted = Stopwatch.GetTimestamp();
        // 元数据健康快照可能仍在后台刷新；入口数量必须读取当前影片集合。
        var scope = await ReadDashboardScopeAsync(connection, token);
        var (favorites, played) = await ReadDashboardUserStateCountsAsync(connection, token);
        long missing = await ScalarAsync(connection, "SELECT COUNT(*) FROM Movies m WHERE NOT EXISTS(SELECT 1 FROM MediaFiles pf WHERE pf.MovieId=m.Id AND pf.MediaType='Video' AND COALESCE(pf.ExistsState,'')<>'Missing')");
        long libraries = await ScalarAsync(connection, "SELECT COUNT(*) FROM Libraries WHERE IsEnabled=1");
        // Keep the dashboard's "active" count aligned with the task center.
        // PreviewReady dry runs await a decision; they are not executing tasks.
        long tasks = await ScalarAsync(connection, "SELECT COUNT(*) FROM Tasks WHERE Status IN ('Pending','Preparing','FetchingMetadata','DownloadingImages','WritingMetadata','WritingNfo','Retrying','Running','Paused') AND NOT EXISTS (SELECT 1 FROM TaskHistoryDismissals h WHERE h.TaskId=Tasks.Id)");
        // Keep Home counters identical to the movie-wall metadata filters. The
        // previous health snapshot could be stale or use a different inventory
        // phase, so its counters diverged from the numbers users see after click.
        (long complete, long pending, long unscraped) = await ReadMetadataCountsAsync(connection, token);
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection, token);
        IReadOnlyList<string> ruleLabels = MetadataHealthRules.LabelsFor(enabledFields);
        long actors = await ScalarAsync(connection, "SELECT COUNT(*) FROM Actors");
        long directors = hasDirectors ? await ScalarAsync(connection, "SELECT COUNT(*) FROM Directors") : 0;
        long tags = await ScalarAsync(connection, "SELECT COUNT(*) FROM Tags");
        long series = await ScalarAsync(connection, "SELECT COUNT(*) FROM Series");
        long studios = await ScalarAsync(connection, "SELECT COUNT(*) FROM Studios");
        RecordPhase("COUNTS", phaseStarted);
        phaseStarted = Stopwatch.GetTimestamp();
        // Health analysis can take a long time on a cold start. Keep the dashboard
        // usable while it runs; the coverage fields remain explicitly incomplete
        // until the background analysis publishes its first snapshot.
        double completeRate = scope.StandardMovies == 0 ? 100 : complete * 100d / scope.StandardMovies;
        bool healthMatchesLive = health is not null
            && health.TotalMovies == scope.StandardMovies
            && health.CompleteMovies == complete
            && health.IncompleteMovies == pending + unscraped
            && (health.EnabledFields ?? MetadataHealthRules.DefaultEnabledFields).SequenceEqual(enabledFields, StringComparer.OrdinalIgnoreCase);
        MetadataHealthSummary healthValue = health is null
            ? PendingHealthSummary(scope, complete, pending, unscraped, enabledFields, ruleLabels)
            : healthMatchesLive
                ? health
                : health with {
                    TotalMovies = scope.StandardMovies,
                    CompleteMovies = complete,
                    IncompleteMovies = pending + unscraped,
                    CompleteRate = completeRate,
                    CompleteRule = ruleLabels,
                    EnabledFields = enabledFields,
                };
        long missingImages = health?.Coverage.MissingCoreImageMovies ?? 0;
        long missingNfo = health is null ? 0 : Math.Max(0, health.TotalMovies - health.Coverage.Nfo.PhysicalMovies);
        DashboardMetadataCompletionDto metadataCompletion = await ReadMetadataCompletionDashboardAsync(connection);
        var recentActivity = await ReadDashboardActivityAsync(connection);
        var libraryStats = await ReadDashboardLibrariesAsync(connection);
        var topTags = await ReadTopEntitiesAsync(connection, "Tags", "MovieTags", "TagId");
        var topActors = await ReadTopEntitiesAsync(connection, "Actors", "MovieActors", "ActorId");
        var topDirectors = hasDirectors ? await ReadTopEntitiesAsync(connection, "Directors", "MovieDirectors", "DirectorId") : [];
        var topStudios = await ReadTopEntitiesAsync(connection, "Studios", "MovieStudios", "StudioId");
        var topSeries = await ReadTopEntitiesAsync(connection, "Series", "MovieSeries", "SeriesId");
        var recommendations = await ReadPersonalRecommendationsCoreAsync(connection, databasePath, bridgeUrl, 12);
        string globalCoverCropMode = await ReadCoverCropModeSettingAsync(connection, databasePath);
        bool hasCoverCropSettings = await TableExistsCachedAsync(connection, databasePath, "MovieCoverCropSettings");
        var recentImports = await ReadCardsAsync(connection, bridgeUrl, "m.ImportedAt DESC, m.Id DESC", 8, false, false, token, globalCoverCropMode, hasCoverCropSettings);
        var recentPlays = await ReadCardsAsync(connection, bridgeUrl, "s.LastPlayedAt DESC, m.Id DESC", 8, true, false, token, globalCoverCropMode, hasCoverCropSettings);
        RecordPhase("QUERIES", phaseStarted);
        // File.Exists can block on an unavailable mounted path. Do it only
        // after all SQL reads have completed so the shared connection is not
        // retained while the filesystem is slow.
        phaseStarted = Stopwatch.GetTimestamp();
        long duplicateMovieIds = await CountDuplicateMovieIdsAsync(connection, databasePath);
        long? invalidCacheRows = deferCacheFileCheck ? null : await CountInvalidCacheRowsAsync(connection, token);
        RecordPhase("CACHE_FILES", phaseStarted);
        var maintenance = new DashboardMaintenanceDto(
            complete,
            pending,
            unscraped,
            duplicateMovieIds,
            missingImages,
            missingNfo,
            invalidCacheRows,
            health?.Coverage.InvalidResourceRecords ?? 0,
            health?.Coverage.UnregisteredResources ?? 0);
        return new(scope.AllMovies, scope.StandardMovies, scope.LocalMovies, scope.UnassignedMovies,
            favorites, played, missing, libraries, tasks, complete, pending, unscraped,
            actors, directors, tags, series, studios, maintenance, healthValue, metadataCompletion, recentActivity, libraryStats,
            topTags, topActors, topDirectors, topStudios, topSeries, recommendations, recentImports, recentPlays);
    }

    private static MetadataHealthSummary PendingHealthSummary(
        MetadataHealthScope scope,
        long complete,
        long pending,
        long unscraped,
        IReadOnlyList<string>? enabledFields = null,
        IReadOnlyList<string>? ruleLabels = null) =>
        new(scope.StandardMovies, complete, pending + unscraped, scope.StandardMovies == 0 ? 100 : complete * 100d / scope.StandardMovies,
            [], 0, "pending", scope,
            new MetadataHealthCoverage(0, 0, 0, 0, 0, 0, 0,
                new MetadataResourceCoverage(0, 0, 0, 0),
                new MetadataResourceCoverage(0, 0, 0, 0),
                new MetadataResourceCoverage(0, 0, 0, 0),
                new MetadataResourceCoverage(0, 0, 0, 0),
                new MetadataNfoCoverage(0, 0, 0, 0, 0), 0, 0, 0, false),
            ruleLabels ?? MetadataHealthDefinition.CompleteRule,
            enabledFields ?? MetadataHealthRules.DefaultEnabledFields);

    public static async Task<DashboardDto> RefreshDashboardUserStateAsync(
        string databasePath, DashboardDto snapshot, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(databasePath);
        var (favorites, played) = await ReadDashboardUserStateCountsAsync(connection, token);
        return snapshot with { FavoriteCount = favorites, PlayedCount = played };
    }

    public static async Task<DashboardDto> RefreshDashboardCountsAsync(
        string databasePath, DashboardDto snapshot, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(databasePath);
        var scope = await ReadDashboardScopeAsync(connection, token);
        var (favorites, played) = await ReadDashboardUserStateCountsAsync(connection, token);
        (long complete, long pending, long unscraped) = await ReadMetadataCountsAsync(connection, token);
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection, token);
        double completeRate = scope.StandardMovies == 0 ? 100 : complete * 100d / scope.StandardMovies;
        return snapshot with { MovieCount = scope.AllMovies, StandardMovieCount = scope.StandardMovies,
            LocalMovieCount = scope.LocalMovies, UnassignedMovieCount = scope.UnassignedMovies,
            FavoriteCount = favorites, PlayedCount = played,
            CompleteMetadataCount = complete, PendingMetadataCount = pending, UnscrapedCount = unscraped,
            MetadataHealth = snapshot.MetadataHealth with {
                TotalMovies = scope.StandardMovies,
                CompleteMovies = complete,
                IncompleteMovies = pending + unscraped,
                CompleteRate = completeRate,
                CompleteRule = MetadataHealthRules.LabelsFor(enabledFields),
                EnabledFields = enabledFields,
            },
            Maintenance = snapshot.Maintenance with {
                HealthyMovies = complete,
                PendingMovies = pending,
                UnscrapedMovies = unscraped
            }};
    }

    private static async Task<MetadataHealthScope> ReadDashboardScopeAsync(SqliteConnection connection, CancellationToken token)
    {
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        bool hasReadOnlyColumn = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar");
        const string activeAcrossAllEnabledLibraries =
            "EXISTS(SELECT 1 FROM MediaFiles hf LEFT JOIN Libraries hfl ON hfl.Id=hf.LibraryId WHERE hf.MovieId=m.Id AND hf.MediaType='Video' AND COALESCE(hf.ExistsState,'')<>'Missing' AND (hf.LibraryId IS NULL OR COALESCE(hfl.IsEnabled,1)=1))";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COALESCE(SUM(CASE WHEN {activeAcrossAllEnabledLibraries} THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN {activeAcrossAllEnabledLibraries}
                                      AND {MetadataHealthDefinition.StandardMovie("m", hasFolderColumn)} THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN {activeAcrossAllEnabledLibraries}
                                      AND {MetadataHealthDefinition.LocalMovie("m", hasFolderColumn, hasReadOnlyColumn)} THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN {activeAcrossAllEnabledLibraries}
                                      AND {MetadataHealthDefinition.UnassignedMovie("m")} THEN 1 ELSE 0 END),0)
              FROM Movies m
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    private static async Task<(long Favorites, long Played)> ReadDashboardUserStateCountsAsync(SqliteConnection connection, CancellationToken token)
    {
        // Count only movies with at least one usable video file; a Missing-only
        // movie must disappear from favorites/recent-played views as well.
        const string active = "EXISTS(SELECT 1 FROM MediaFiles hf LEFT JOIN Libraries hfl ON hfl.Id=hf.LibraryId WHERE hf.MovieId=m.Id AND hf.MediaType='Video' AND COALESCE(hf.ExistsState,'')<>'Missing' AND (hf.LibraryId IS NULL OR COALESCE(hfl.IsEnabled,1)=1))";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COUNT(DISTINCT CASE WHEN COALESCE(s.HasUserRating,0)=1
                       AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 AND {active} THEN m.Id END),
                   COUNT(DISTINCT CASE WHEN COALESCE(s.PlayCount,0)>0 AND {active} THEN m.Id END)
              FROM Movies m JOIN UserMovieState s ON s.MovieId=m.Id
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    public static async Task<IReadOnlyList<PersonalRecommendationDto>> ReadPersonalRecommendationsAsync(
        string databasePath, string bridgeUrl, int limit = 12, IReadOnlyCollection<long>? excludeMovieIds = null)
    {
        await using var connection = await OpenAsync(databasePath);
        return await ReadPersonalRecommendationsCoreAsync(connection, databasePath, bridgeUrl, limit, excludeMovieIds);
    }

    private sealed record PrefEntity(long EntityId, string Name, double Weight);

    private static async Task<IReadOnlyList<PersonalRecommendationDto>> ReadPersonalRecommendationsCoreAsync(
        SqliteConnection connection, string databasePath, string bridgeUrl, int limit, IReadOnlyCollection<long>? excludeMovieIds = null)
    {
        int clampedLimit = Math.Clamp(limit, 1, 24);
        bool hasDirectors = await HasDirectorsAsync(connection);
        bool hasFeedback = await TableExistsCachedAsync(connection, databasePath, "RecommendationFeedback");

        // 1. Load user's positive history (strictly positive rating ladder 5★ > 4★ > 3★ > 2★ > 1★, no negative penalty).
        var positiveAffinities = new Dictionary<long, double>();
        DateTimeOffset utcNow = DateTimeOffset.UtcNow;
        await using (var posCmd = connection.CreateCommand()) {
            posCmd.CommandText = """
                SELECT s.MovieId,
                       CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END,
                       COALESCE(s.UserRating,0),
                       COALESCE(s.PlayCount,0),
                       COALESCE(s.LastPositionSeconds,0),
                       COALESCE(m.DurationSeconds,0),
                       COALESCE(NULLIF(s.LastPlayedAt,''), s.UpdatedAt, '')
                  FROM UserMovieState s
                  JOIN Movies m ON m.Id=s.MovieId
                 WHERE (COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5)
                    OR COALESCE(s.PlayCount,0)>0
                """;
            await using var reader = await posCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                long movieId = reader.GetInt64(0);
                bool hasRating = reader.GetInt64(1) == 1;
                double rating = reader.GetDouble(2);
                long playCount = reader.GetInt64(3);
                long lastPos = reader.GetInt64(4);
                long duration = reader.GetInt64(5);
                string timestamp = reader.GetString(6);

                double score = 0;
                if (hasRating) {
                    score += rating >= 4.8 ? 20.0
                        : rating >= 4.2 ? 16.5
                        : rating >= 3.5 ? 12.0
                        : rating >= 2.5 ? 7.0
                        : rating >= 1.5 ? 3.0
                        : 1.0;
                }
                if (playCount > 0) {
                    score += 2.0 + Math.Min(playCount - 1, 3) * 2.0;
                    if (lastPos >= 300 || (duration > 0 && lastPos >= duration * 0.25))
                        score += 4.0;
                    else if (!hasRating && playCount == 1 && lastPos > 0 && lastPos < 30)
                        score = 0.5;
                }
                if (score <= 0) continue;

                double decay = 1.0;
                if (DateTimeOffset.TryParse(timestamp, out DateTimeOffset lastDt)) {
                    double days = Math.Max(0, (utcNow - lastDt.ToUniversalTime()).TotalDays);
                    decay = days <= 30 ? 1.25 : days <= 90 ? 1.05 : days <= 365 ? 0.85 : 0.65;
                }
                positiveAffinities[movieId] = score * decay;
            }
        }
        if (positiveAffinities.Count == 0) return [];

        var dismissedIds = new HashSet<long>();
        if (hasFeedback) {
            await using var fbCmd = connection.CreateCommand();
            fbCmd.CommandText = "SELECT MovieId FROM RecommendationFeedback WHERE Action='Dismissed'";
            await using var r = await fbCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) dismissedIds.Add(r.GetInt64(0));
        }

        // 2. Load entities linked to positive & dismissed movies.
        long[] seedIds = positiveAffinities.Keys.Concat(dismissedIds).Distinct().ToArray();
        string seedJson = JsonSerializer.Serialize(seedIds);
        var entityStats = new Dictionary<(string Kind, long EntityId), (string Name, double AffSum, int PosCount, int DismissCount)>();
        await using (var entCmd = connection.CreateCommand()) {
            var parts = new List<string>(6) {
                "SELECT 'A' AS Kind, r.MovieId, e.Id, e.Name FROM MovieActors r JOIN Actors e ON e.Id=r.ActorId WHERE r.MovieId IN (SELECT value FROM json_each($ids))",
                $"SELECT 'T' AS Kind, r.MovieId, e.Id, e.Name FROM MovieTags r JOIN Tags e ON e.Id=r.TagId WHERE r.MovieId IN (SELECT value FROM json_each($ids)) AND {CustomTagCondition("e")}",
                "SELECT 'G' AS Kind, r.MovieId, e.Id, e.Name FROM MovieGenres r JOIN Genres e ON e.Id=r.GenreId WHERE r.MovieId IN (SELECT value FROM json_each($ids))",
                "SELECT 'R' AS Kind, r.MovieId, e.Id, e.Name FROM MovieSeries r JOIN Series e ON e.Id=r.SeriesId WHERE r.MovieId IN (SELECT value FROM json_each($ids))",
                "SELECT 'S' AS Kind, r.MovieId, e.Id, e.Name FROM MovieStudios r JOIN Studios e ON e.Id=r.StudioId WHERE r.MovieId IN (SELECT value FROM json_each($ids))",
            };
            if (hasDirectors)
                parts.Add("SELECT 'D' AS Kind, r.MovieId, e.Id, e.Name FROM MovieDirectors r JOIN Directors e ON e.Id=r.DirectorId WHERE r.MovieId IN (SELECT value FROM json_each($ids))");
            entCmd.CommandText = string.Join(" UNION ALL ", parts);
            entCmd.Parameters.AddWithValueSafe("$ids", seedJson);
            await using var r = await entCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                string kind = r.GetString(0);
                long movieId = r.GetInt64(1);
                long entityId = r.GetInt64(2);
                string name = r.GetString(3).Trim();
                if (name.Length == 0) continue;

                var key = (kind, entityId);
                entityStats.TryGetValue(key, out var cur);
                if (string.IsNullOrEmpty(cur.Name)) cur.Name = name;
                if (positiveAffinities.TryGetValue(movieId, out double aff)) {
                    cur.AffSum += aff;
                    cur.PosCount++;
                }
                if (dismissedIds.Contains(movieId))
                    cur.DismissCount++;
                entityStats[key] = cur;
            }
        }
        if (entityStats.Values.All(v => v.PosCount == 0)) return [];

        long totalMovies = Math.Max(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Movies"));

        // 3. Read document frequency only for preferred entities (uses covering indexes).
        var docFreqs = new Dictionary<(string Kind, long EntityId), long>();
        async Task LoadDocFreqsAsync(string kind, string joinTable, string idCol)
        {
            long[] ids = entityStats.Where(kv => kv.Key.Kind == kind && kv.Value.PosCount > 0).Select(kv => kv.Key.EntityId).Distinct().ToArray();
            if (ids.Length == 0) return;
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT {idCol}, COUNT(DISTINCT MovieId) FROM {joinTable} WHERE {idCol} IN (SELECT value FROM json_each($ids)) GROUP BY {idCol}";
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) docFreqs[(kind, r.GetInt64(0))] = r.GetInt64(1);
        }

        await LoadDocFreqsAsync("A", "MovieActors", "ActorId");
        await LoadDocFreqsAsync("T", "MovieTags", "TagId");
        await LoadDocFreqsAsync("G", "MovieGenres", "GenreId");
        await LoadDocFreqsAsync("R", "MovieSeries", "SeriesId");
        await LoadDocFreqsAsync("S", "MovieStudios", "StudioId");
        if (hasDirectors) await LoadDocFreqsAsync("D", "MovieDirectors", "DirectorId");

        // 4. Build per-kind weighted preference maps (Avg Affinity * TF * IDF * KindWeight * DismissDamping).
        var prefsByKind = new Dictionary<string, Dictionary<long, PrefEntity>>(StringComparer.Ordinal);
        foreach (var kv in entityStats) {
            if (kv.Value.PosCount == 0) continue;
            (string kind, long entityId) = kv.Key;
            double avg = kv.Value.AffSum / kv.Value.PosCount;
            double tf = 1.0 + Math.Log(kv.Value.PosCount);
            long df = docFreqs.GetValueOrDefault(kv.Key, kv.Value.PosCount);
            double idfFactor = totalMovies <= 20
                ? 1.0
                : Math.Clamp(Math.Log(1.0 + (double)totalMovies / (1.0 + df)) / 2.2, 0.45, 1.85);
            double baseMult = kind switch { "A" => 1.35, "R" => 1.25, "T" => 1.15, "G" => 1.0, "D" => 0.90, _ => 0.70 };
            double dismissDamp = kv.Value.DismissCount > 0 ? Math.Pow(0.78, Math.Min(kv.Value.DismissCount, 3)) : 1.0;
            double weight = avg * tf * idfFactor * baseMult * dismissDamp;
            if (!prefsByKind.TryGetValue(kind, out var dict)) prefsByKind[kind] = dict = [];
            dict[entityId] = new PrefEntity(entityId, kv.Value.Name, weight);
        }

        // 5. Index-driven candidate scoring across preferred entities.
        var excludeSet = excludeMovieIds is { Count: > 0 } ? new HashSet<long>(excludeMovieIds) : null;
        var candidateScores = new Dictionary<long, CandidateAccumulator>();
        async Task ScoreKindAsync(string kind, string joinTable, string idCol)
        {
            if (!prefsByKind.TryGetValue(kind, out var prefs) || prefs.Count == 0) return;
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT MovieId, {idCol} FROM {joinTable} WHERE {idCol} IN (SELECT value FROM json_each($ids))";
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(prefs.Keys.ToArray()));
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long movieId = r.GetInt64(0);
                if (positiveAffinities.ContainsKey(movieId) || dismissedIds.Contains(movieId)) continue;
                if (excludeSet is not null && excludeSet.Contains(movieId)) continue;
                long entityId = r.GetInt64(1);
                if (!prefs.TryGetValue(entityId, out var pref)) continue;
                if (!candidateScores.TryGetValue(movieId, out var acc))
                    candidateScores[movieId] = acc = new CandidateAccumulator(movieId);
                acc.Add(kind, pref);
            }
        }

        await ScoreKindAsync("A", "MovieActors", "ActorId");
        await ScoreKindAsync("T", "MovieTags", "TagId");
        await ScoreKindAsync("G", "MovieGenres", "GenreId");
        await ScoreKindAsync("R", "MovieSeries", "SeriesId");
        await ScoreKindAsync("S", "MovieStudios", "StudioId");
        if (hasDirectors) await ScoreKindAsync("D", "MovieDirectors", "DirectorId");

        if (candidateScores.Count == 0) return [];

        var ranked = candidateScores.Values
            .Select(acc => acc.Build())
            .Where(c => c.TotalScore > 0)
            .OrderByDescending(c => c.TotalScore)
            .ThenByDescending(c => c.MovieId)
            .ToList();
        if (ranked.Count == 0) return [];

        // 6. Verify candidate eligibility (present primary video, no code/hash duplicate) in small batches.
        bool hasAvailabilityColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "AvailabilityStatus");
        int targetPool = Math.Max(clampedLimit * 4, 48);
        var eligible = new List<ScoredCandidate>(targetPool);
        for (int offset = 0; offset < ranked.Count && eligible.Count < targetPool; offset += 150) {
            var slice = ranked.Skip(offset).Take(150).ToList();
            var allowed = new HashSet<long>();
            await using var checkCmd = connection.CreateCommand();
            checkCmd.CommandText = $"""
                SELECT DISTINCT m.Id
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE m.Id IN (SELECT value FROM json_each($ids))
                   AND (l.Id IS NULL OR (l.IsEnabled=1{(hasAvailabilityColumn ? " AND COALESCE(l.AvailabilityStatus,'Online')='Online'" : string.Empty)}))
                   AND NOT EXISTS(
                       SELECT 1 FROM Movies dm JOIN MediaFiles df ON df.MovieId=dm.Id AND df.IsPrimary=1 AND df.MediaType='Video' AND COALESCE(df.ExistsState,'')<>'Missing'
                        WHERE dm.Id<>m.Id AND trim(COALESCE(m.Code,''))<>''
                          AND lower(trim(dm.Code))=lower(trim(m.Code)))
                   AND NOT EXISTS(
                       SELECT 1 FROM MediaFiles df
                        WHERE df.MovieId<>m.Id AND df.IsPrimary=1 AND df.MediaType='Video' AND COALESCE(df.ExistsState,'')<>'Missing'
                          AND trim(COALESCE(f.FileHash,''))<>'' AND lower(trim(df.FileHash))=lower(trim(f.FileHash)))
                """;
            checkCmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(slice.Select(s => s.MovieId).ToArray()));
            await using var r = await checkCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) allowed.Add(r.GetInt64(0));
            foreach (var item in slice) {
                if (allowed.Contains(item.MovieId))
                    eligible.Add(item);
            }
        }
        if (eligible.Count == 0) return [];

        // 7. Diversity guard (max 2 movies per primary actor / primary series in one batch; backfill if short).
        var selected = new List<ScoredCandidate>(clampedLimit);
        var selectedIds = new HashSet<long>();
        var actorAppearance = new Dictionary<long, int>();
        var seriesAppearance = new Dictionary<long, int>();

        foreach (var cand in eligible) {
            if (selected.Count >= clampedLimit) break;
            if (cand.PrimaryActorId > 0 && actorAppearance.GetValueOrDefault(cand.PrimaryActorId) >= 2) continue;
            if (cand.PrimarySeriesId > 0 && seriesAppearance.GetValueOrDefault(cand.PrimarySeriesId) >= 2) continue;
            selected.Add(cand);
            selectedIds.Add(cand.MovieId);
            if (cand.PrimaryActorId > 0) actorAppearance[cand.PrimaryActorId] = actorAppearance.GetValueOrDefault(cand.PrimaryActorId) + 1;
            if (cand.PrimarySeriesId > 0) seriesAppearance[cand.PrimarySeriesId] = seriesAppearance.GetValueOrDefault(cand.PrimarySeriesId) + 1;
        }
        if (selected.Count < clampedLimit) {
            foreach (var cand in eligible) {
                if (selected.Count >= clampedLimit) break;
                if (selectedIds.Add(cand.MovieId)) selected.Add(cand);
            }
        }

        IReadOnlyList<MediaCardDto> cards = await ReadCardsByIdsCoreAsync(connection, databasePath, bridgeUrl, selected.Select(item => item.MovieId));
        var cardsById = cards.ToDictionary(item => item.DataId);
        return selected
            .Where(item => cardsById.ContainsKey(item.MovieId))
            .Select(item => new PersonalRecommendationDto(cardsById[item.MovieId], item.Reasons, item.TotalScore))
            .ToList();
    }

    private sealed record ScoredCandidate(
        long MovieId,
        int TotalScore,
        long PrimaryActorId,
        long PrimarySeriesId,
        IReadOnlyList<string> Reasons);

    private sealed class CandidateAccumulator(long movieId)
    {
        private readonly Dictionary<string, (double Sum, PrefEntity? Top)> byKind = new(StringComparer.Ordinal);
        public void Add(string kind, PrefEntity pref)
        {
            byKind.TryGetValue(kind, out var cur);
            cur.Sum += pref.Weight;
            if (cur.Top is null || pref.Weight > cur.Top.Weight) cur.Top = pref;
            byKind[kind] = cur;
        }

        public ScoredCandidate Build()
        {
            double Cap(string k, double max) => byKind.TryGetValue(k, out var cur) ? Math.Min(max, cur.Sum) : 0.0;
            double actor = Cap("A", 36.0);
            double tag = Cap("T", 24.0);
            double series = Cap("R", 22.0);
            double genre = Cap("G", 18.0);
            double director = Cap("D", 12.0);
            double studio = Cap("S", 10.0);
            int total = (int)Math.Round(actor + tag + series + genre + director + studio);

            var reasonCandidates = new List<(double Score, string Text)>(6);
            if (series > 0 && byKind["R"].Top is { } sr) reasonCandidates.Add((series, $"同系列「{sr.Name}」"));
            if (actor > 0 && byKind["A"].Top is { } ac) reasonCandidates.Add((actor, $"同演员偏好「{ac.Name}」"));
            if (tag > 0 && byKind["T"].Top is { } tg) reasonCandidates.Add((tag, $"相似标签「{tg.Name}」"));
            if (genre > 0 && byKind["G"].Top is { } gr) reasonCandidates.Add((genre, $"相似类型「{gr.Name}」"));
            if (director > 0 && byKind["D"].Top is { } dr) reasonCandidates.Add((director, $"同导演「{dr.Name}」"));
            if (studio > 0 && byKind["S"].Top is { } st) reasonCandidates.Add((studio, $"同片商「{st.Name}」"));

            var reasons = new List<string>(4) { "基于评分和观看记录" };
            foreach (var r in reasonCandidates.OrderByDescending(x => x.Score).Take(3))
                reasons.Add(r.Text);

            long topActorId = byKind.TryGetValue("A", out var aEntry) && aEntry.Top is not null ? aEntry.Top.EntityId : 0;
            long topSeriesId = byKind.TryGetValue("R", out var rEntry) && rEntry.Top is not null ? rEntry.Top.EntityId : 0;
            return new(movieId, total, topActorId, topSeriesId, reasons);
        }
    }

    private static async Task<DashboardMetadataCompletionDto> ReadMetadataCompletionDashboardAsync(SqliteConnection connection)
    {
        long? pending = null, providerAllFailed = null, anomalies = null, eligible = null, selected = null;
        string? evidenceAt = null;
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT CAST(json_extract(ResultJson,'$.counts.eligibleMovies') AS INTEGER),
                       CAST(json_extract(ResultJson,'$.counts.plannedNetworkMovies') AS INTEGER),
                       CAST(json_extract(ResultJson,'$.counts.completed') AS INTEGER),
                       CAST(json_extract(ResultJson,'$.counts.noResult') AS INTEGER),
                       CAST(json_extract(ResultJson,'$.counts.excludedLowConfidence') AS INTEGER),
                       CAST(json_extract(ResultJson,'$.counts.excludedMultipleNumbers') AS INTEGER),
                       CAST(json_extract(ResultJson,'$.counts.excludedCodeConflict') AS INTEGER),
                       COALESCE(CompletedAt,UpdatedAt,CreatedAt)
                  FROM Tasks
                 WHERE TaskType='MetadataCompletion' AND ResultJson IS NOT NULL AND json_valid(ResultJson)=1
                 ORDER BY Id DESC LIMIT 1
                """;
            await using SqliteDataReader reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync()) {
                eligible = NullableLong(reader, 0);
                selected = NullableLong(reader, 1);
                long completed = NullableLong(reader, 2) ?? 0;
                pending = eligible is null ? null : Math.Max(0, eligible.Value - completed);
                providerAllFailed = NullableLong(reader, 3);
                anomalies = (NullableLong(reader, 4) ?? 0) + (NullableLong(reader, 5) ?? 0) + (NullableLong(reader, 6) ?? 0);
                evidenceAt = Text(reader, 7);
            }
        }

        long? offlineRepairable = null;
        await using (SqliteCommand command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT CAST(json_extract(ResultJson,'$.counts.safeRepairs') AS INTEGER)
                  FROM Tasks
                 WHERE TaskType='MetadataRepair' AND ResultJson IS NOT NULL AND json_valid(ResultJson)=1
                 ORDER BY Id DESC LIMIT 1
                """;
            object? value = await command.ExecuteScalarAsync();
            if (value is not null and not DBNull) offlineRepairable = Convert.ToInt64(value);
        }
        return new(pending, providerAllFailed, anomalies, offlineRepairable, eligible, selected, evidenceAt);
    }

    public static async Task<GlobalSearchDto> SearchAsync(string databasePath, string bridgeUrl, string query, int limit, bool entitiesOnly = false)
    {
        await using var connection = await OpenAsync(databasePath);
        string trimmedQuery = query.Trim();
        string like = $"%{EscapeLike(trimmedQuery)}%";
        if (entitiesOnly) {
            var entityActors = await ReadEntitiesAsync(connection, "Actors", "MovieActors", "ActorId", like, limit);
            var entityTags = await ReadEntitiesAsync(connection, "Tags", "MovieTags", "TagId", like, limit);
            return new(trimmedQuery, Array.Empty<MediaCardDto>(), entityActors, entityTags);
        }
        bool hasDirectors = await TableExistsCachedAsync(connection, databasePath, "Directors") && await TableExistsCachedAsync(connection, databasePath, "MovieDirectors");
        bool hasNfoDocuments = await TableExistsCachedAsync(connection, databasePath, "NfoDocuments");
        AdvancedSearchPlan plan = await BuildAdvancedSearchPlanAsync(databasePath, trimmedQuery,
            null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "newest",
            existingConnection: connection);
        var matchedIds = new List<long>(Math.Max(0, limit));
        await using (var idCommand = connection.CreateCommand()) {
            idCommand.CommandText = $"""
                SELECT m.Id
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN UserMovieState s ON s.MovieId=m.Id
                 WHERE {plan.Condition}
                 GROUP BY m.Id
                 ORDER BY {FilePresenceOrderSql()},CASE WHEN m.Code=$exact OR {NormalizedCodeSql("m.Code")}=$normalizedExact THEN 0 WHEN m.Code LIKE $prefix ESCAPE '\' OR {NormalizedCodeSql("m.Code")} LIKE $normalizedPrefix ESCAPE '\' THEN 1 ELSE 2 END,m.Id DESC
                 LIMIT $limit
                """;
            foreach ((string name, object value) in plan.Parameters) idCommand.Parameters.AddWithValueSafe(name, value);
            idCommand.Parameters.AddWithValueSafe("$exact", trimmedQuery);
            idCommand.Parameters.AddWithValueSafe("$normalizedExact", NormalizeCode(trimmedQuery));
            idCommand.Parameters.AddWithValueSafe("$prefix", EscapeLike(trimmedQuery) + "%");
            idCommand.Parameters.AddWithValueSafe("$normalizedPrefix", EscapeLike(NormalizeCode(trimmedQuery)) + "%");
            idCommand.Parameters.AddWithValueSafe("$limit", limit);
            await using var idReader = await idCommand.ExecuteReaderAsync();
            while (await idReader.ReadAsync()) matchedIds.Add(idReader.GetInt64(0));
        }
        var movies = new List<MediaCardDto>(matchedIds.Count);
        if (matchedIds.Count > 0) {
            IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection);
            HashSet<long> ignoredMovieIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection);
            string globalCoverCropMode = await ReadCoverCropModeSettingAsync(connection, databasePath);
            bool hasCoverCropSettings = await TableExistsCachedAsync(connection, databasePath, "MovieCoverCropSettings");
            string coverCropJoin = hasCoverCropSettings ? " LEFT JOIN MovieCoverCropSettings cc ON cc.MovieId=m.Id" : "";
            string coverCropColumns = hasCoverCropSettings ? "cc.CoverCropMode,cc.CoverFocusX,cc.CoverFocusY,cc.CoverVersion" : "NULL,NULL,NULL,NULL";
            bool hasLibraryType = await HasColumnCachedAsync(connection, databasePath, "Libraries", "LibraryType");
            bool hasIsFolder = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
            bool hasIsReadOnlySidecar = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsReadOnlySidecar");
            string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibraryType, hasIsFolder, hasIsReadOnlySidecar);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT m.Id,COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(m.Title,''),
                       COALESCE(f.FilePath,''),COALESCE(s.UserRating,0),CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END,
                       COALESCE(m.ReleaseDate,''),COALESCE(m.ImportedAt,m.CreatedAt,''),
                       EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND trim(COALESCE(i.FilePath,''))<>'' AND COALESCE(i.ValidationStatus,'') NOT IN ('Missing','Corrupt','Invalid') AND i.ImageType<>'GIF'),
                       {MetadataColumnsSql(hasDirectors, hasNfoDocuments, allowNetworkAccess: false)},
                       {coverCropColumns},
                       COALESCE((SELECT MAX(i.Id) FROM Images i WHERE i.MovieId=m.Id AND i.FilePath IS NOT NULL),0),
                       {libTypeExpr}
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                  LEFT JOIN UserMovieState s ON s.MovieId=m.Id{coverCropJoin}
                 WHERE m.Id IN (SELECT value FROM json_each($matchedIds))
                 GROUP BY m.Id
                """;
            command.Parameters.AddWithValueSafe("$matchedIds", JsonSerializer.Serialize(matchedIds));
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) movies.Add(Card(reader, bridgeUrl, "poster", globalCoverCropMode: globalCoverCropMode, coverRevisionColumn: 9 + 17 + 4, enabledFields: enabledFields, ignoredMovieIds: ignoredMovieIds, coverCropStart: 9 + 17, libraryTypeColumn: 9 + 17 + 5));
            var orderIndex = new Dictionary<long, int>(matchedIds.Count);
            for (int i = 0; i < matchedIds.Count; i++) orderIndex[matchedIds[i]] = i;
            movies.Sort((left, right) => orderIndex[left.DataId].CompareTo(orderIndex[right.DataId]));
        }
        var actors = await ReadEntitiesAsync(connection, "Actors", "MovieActors", "ActorId", like, limit);
        var tags = await ReadEntitiesAsync(connection, "Tags", "MovieTags", "TagId", like, limit);
        return new(trimmedQuery, movies, actors, tags);
    }

    public static async Task<IReadOnlyList<LibraryDto>> ReadLibrariesAsync(string databasePath)
    {
        var libraries = new List<(long Id,string Name,string? Description,bool Enabled,long Movies,long Missing,long MissingFiles,string Type,
            bool IsFolder,bool IsReadOnlySidecar,string SourceType,string AvailabilityStatus,string? LastAvailabilityCheckAt,
            string StorageType,bool RiskControlEnabled,bool ReadRemoteNfo,string NetworkPolicy,long? RemoteConnectionId,string RemoteRootPath,string ScanSchedule)>();
        long uniqueMovieCount;
        var foldersByLibrary = new Dictionary<long, List<LibraryFolderDto>>();
        string globalLayoutMode = "centralized";
        Dictionary<long, string> layoutOverrides = new();
        HashSet<long> autoSidecarIds = new();
        await using (var connection = await OpenAsync(databasePath)) {
            globalLayoutMode = await LibraryStorageLayoutStore.ReadGlobalLayoutModeAsync(connection);
            layoutOverrides = await LibraryStorageLayoutStore.ReadOverridesAsync(connection);
            autoSidecarIds = await LibraryAutoSidecarStore.ReadEnabledIdsAsync(connection);
            bool hasFolderColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
            bool hasReadOnlyColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsReadOnlySidecar");
            bool hasStorageType = await HasColumnCachedAsync(connection, databasePath, "Libraries", "StorageType");
            bool hasRiskControl = await HasColumnCachedAsync(connection, databasePath, "Libraries", "RiskControlEnabled");
            bool hasReadRemoteNfo = await HasColumnCachedAsync(connection, databasePath, "Libraries", "ReadRemoteNfo");
            bool hasNetworkPolicy = await HasColumnCachedAsync(connection, databasePath, "Libraries", "NetworkPolicy");
            bool hasRemoteConnection = await HasColumnCachedAsync(connection, databasePath, "Libraries", "RemoteConnectionId");
            bool hasRemoteRoot = await HasColumnCachedAsync(connection, databasePath, "Libraries", "RemoteRootPath");
            await using (var command = connection.CreateCommand()) {
                string folderProjection = hasFolderColumn ? "COALESCE(l.IsFolder,0)" : "0";
                string readOnlyProjection = hasReadOnlyColumn ? "COALESCE(l.IsReadOnlySidecar,0)" : "0";
                string storageProjection = hasStorageType ? "COALESCE(l.StorageType,'local')" : "'local'";
                string riskProjection = hasRiskControl ? "COALESCE(l.RiskControlEnabled,1)" : "1";
                string readNfoProjection = hasReadRemoteNfo ? "COALESCE(l.ReadRemoteNfo,0)" : "0";
                string networkProjection = hasNetworkPolicy ? "COALESCE(l.NetworkPolicy,'direct')" : "'direct'";
                string remoteConnectionProjection = hasRemoteConnection ? "l.RemoteConnectionId" : "NULL";
                string remoteRootProjection = hasRemoteRoot ? "COALESCE(l.RemoteRootPath,'')" : "''";
                bool hasScanSchedule = await HasColumnCachedAsync(connection, databasePath, "Libraries", "ScanSchedule");
                string scanScheduleProjection = hasScanSchedule ? "COALESCE(l.ScanSchedule,'manual')" : "'manual'";
                string movieProjection = "COUNT(DISTINCT CASE WHEN f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' THEN f.MovieId END)";
                string missingMovieProjection = "COUNT(DISTINCT CASE WHEN f.IsPrimary=1 AND f.MediaType='Video' AND f.ExistsState='Missing' THEN f.MovieId END)";
                string missingFileProjection = "COUNT(CASE WHEN f.MediaType='Video' AND f.ExistsState='Missing' THEN 1 END)";
                command.CommandText = $"""
                    SELECT l.Id,l.Name,l.Description,l.IsEnabled,
                           {movieProjection},
                           {missingMovieProjection},{missingFileProjection},l.LibraryType,
                           {folderProjection},
                           {readOnlyProjection},
                           l.SourceType,l.AvailabilityStatus,l.LastAvailabilityCheckAt,
                           {storageProjection},{riskProjection},{readNfoProjection},{networkProjection},{remoteConnectionProjection},{remoteRootProjection},{scanScheduleProjection}
                      FROM Libraries l LEFT JOIN MediaFiles f ON f.LibraryId=l.Id
                     GROUP BY l.Id ORDER BY l.SortOrder,l.Name
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) libraries.Add((reader.GetInt64(0),reader.GetString(1),Text(reader,2),reader.GetInt64(3)==1,
                    reader.GetInt64(4),reader.GetInt64(5),reader.GetInt64(6),reader.GetString(7),reader.GetInt64(8)==1,reader.GetInt64(9)==1,reader.GetString(10),reader.GetString(11),Text(reader,12),
                    reader.GetString(13),reader.GetInt64(14)==1,reader.GetInt64(15)==1,reader.GetString(16),reader.IsDBNull(17)?null:reader.GetInt64(17),Text(reader,18) ?? "",Text(reader,19) ?? "manual"));
            }
            await using (var unique = connection.CreateCommand()) {
                unique.CommandText = "SELECT COUNT(DISTINCT f.MovieId) FROM MediaFiles f JOIN Libraries l ON l.Id=f.LibraryId WHERE l.IsEnabled=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'";
                uniqueMovieCount = Convert.ToInt64(await unique.ExecuteScalarAsync() ?? 0);
            }
            await using (var folderCommand = connection.CreateCommand()) {
                folderCommand.CommandText = "SELECT LibraryId,Id,FolderPath,IsEnabled,IncludeSubfolders,ScanMode,LastScannedAt,ExcludePatternsJson FROM LibraryFolders ORDER BY LibraryId,Id";
                await using var reader = await folderCommand.ExecuteReaderAsync();
                while (await reader.ReadAsync()) {
                    long libId = reader.GetInt64(0);
                    IReadOnlyList<string> excludePatterns;
                    try { excludePatterns = System.Text.Json.JsonSerializer.Deserialize<string[]>(reader.IsDBNull(7) ? "[]" : reader.GetString(7)) ?? []; }
                    catch (System.Text.Json.JsonException) { excludePatterns = []; }
                    if (!foldersByLibrary.TryGetValue(libId, out var list)) foldersByLibrary[libId] = list = [];
                    list.Add(new(reader.GetInt64(1),reader.GetString(2),reader.GetInt64(3)==1,
                        reader.GetInt64(4)==1,reader.GetString(5),Text(reader,6),excludePatterns));
                }
            }
        }
        // SQLite connection is closed before probing filesystem availability in parallel.
        string[] availabilities = await Task.WhenAll(libraries.Select(library => {
            if (string.Equals(library.StorageType, "remote_cloud", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(library.AvailabilityStatus);
            IReadOnlyList<LibraryFolderDto> folders = foldersByLibrary.TryGetValue(library.Id, out var list) ? list : Array.Empty<LibraryFolderDto>();
            return ProbeLibraryAvailabilityAsync(folders, library.AvailabilityStatus);
        }));
        var result = new List<LibraryDto>(libraries.Count);
        for (int i = 0; i < libraries.Count; i++) {
            var library = libraries[i];
            IReadOnlyList<LibraryFolderDto> folders = foldersByLibrary.TryGetValue(library.Id, out var list) ? list : Array.Empty<LibraryFolderDto>();
            if (folders.Count == 0
                && string.Equals(library.StorageType, "remote_cloud", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(library.RemoteRootPath)) {
                folders = [new LibraryFolderDto(0, library.RemoteRootPath, true, true, "normal", null, [])];
            }
            string effectiveType = MediaLibraryType.ResolveEffectiveTypeName(library.Type, library.IsFolder, library.IsReadOnlySidecar);
            string rawOverride = layoutOverrides.TryGetValue(library.Id, out string? ov) ? ov : "inherit";
            string effectiveLayout = LibraryStorageLayoutStore.ResolveEffective(library.Type, library.IsFolder, library.IsReadOnlySidecar, rawOverride, globalLayoutMode);
            string displayOverride = string.Equals(effectiveType, nameof(LibraryType.Standard), StringComparison.OrdinalIgnoreCase) ? rawOverride : "centralized";
            bool autoImportLocalSidecar = string.Equals(effectiveType, nameof(LibraryType.Standard), StringComparison.OrdinalIgnoreCase)
                && string.Equals(library.StorageType, "local", StringComparison.OrdinalIgnoreCase)
                && autoSidecarIds.Contains(library.Id);
            result.Add(new(library.Id,library.Name,library.Description,library.Enabled,library.Movies,library.Missing,folders,
                effectiveType,library.SourceType,availabilities[i],library.LastAvailabilityCheckAt,uniqueMovieCount,library.MissingFiles,
                displayOverride,effectiveLayout,library.StorageType,library.RiskControlEnabled,library.ReadRemoteNfo,
                library.NetworkPolicy,library.RemoteConnectionId,library.RemoteRootPath,library.ScanSchedule,autoImportLocalSidecar));
        }
        return result;
    }

    private static async Task<string> ProbeLibraryAvailabilityAsync(IReadOnlyList<LibraryFolderDto> folders, string storedStatus)
    {
        IReadOnlyList<LibraryFolderDto> enabled = folders.Where(folder => folder.Enabled && !string.IsNullOrWhiteSpace(folder.Path)).ToArray();
        if (enabled.Count == 0) return storedStatus;
        try {
            bool[] results = await Task.WhenAll(enabled.Select(folder => Task.Run(() => Directory.Exists(folder.Path)).WaitAsync(TimeSpan.FromSeconds(2))));
            return results.All(value => value) ? nameof(LibraryAvailabilityStatus.Online) : nameof(LibraryAvailabilityStatus.Offline);
        } catch (TimeoutException) {
            return storedStatus;
        } catch (Exception) {
            return nameof(LibraryAvailabilityStatus.Offline);
        }
    }

    public static async Task<FolderPageDto> ReadFolderPageAsync(string databasePath, string bridgeUrl, long libraryId, string? relativePath, string? sort, int limit, int offset, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(databasePath);
        string current = (relativePath ?? string.Empty).Trim().Trim('/').Replace('\\', '/');
        string[] pathSegments = current.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathSegments.Any(segment => segment is "." or ".." || segment.Contains('\0')))
            throw new ArgumentException("目录路径无效。", nameof(relativePath));
        bool hasFolderColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        string libraryCheck = hasFolderColumn
            ? "(l.LibraryType='Folder' OR (l.LibraryType='Local' AND COALESCE(l.IsFolder,0)=1))"
            : "1=0";
        await using (var check = connection.CreateCommand()) {
            check.CommandText = $"SELECT COUNT(*) FROM Libraries l WHERE l.Id=$library AND l.IsEnabled=1 AND {libraryCheck}";
            check.Parameters.AddWithValueSafe("$library", libraryId);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token) ?? 0) == 0)
                throw new InvalidOperationException("目标媒体库不是文件夹媒体库，或当前不可用。");
        }
        string prefix = current.Length == 0 ? string.Empty : current + "/";
        string escapedPrefix = EscapeLike(prefix);
        var folderCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Compute direct child folders and item counts in a single pass instead
        // of scanning MediaFiles twice and streaming every path to C#.
        await using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT substr(f.FolderRelativePath, $start, instr(substr(f.FolderRelativePath, $start), '/') - 1) AS FolderName,
                       COUNT(*) AS ItemCount
                  FROM MediaFiles f
                 WHERE f.LibraryId=$library AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND f.FolderRelativePath IS NOT NULL AND f.FolderRelativePath LIKE $prefix || '%' ESCAPE '\'
                   AND instr(substr(f.FolderRelativePath, $start), '/') > 0
                 GROUP BY FolderName COLLATE NOCASE
                """;
            command.Parameters.AddWithValueSafe("$library", libraryId);
            command.Parameters.AddWithValueSafe("$prefix", escapedPrefix);
            command.Parameters.AddWithValueSafe("$start", prefix.Length + 1);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token) && !reader.IsDBNull(0)) {
                string value = reader.GetString(0);
                if (value.Length > 0) folderCounts[value] = Convert.ToInt32(reader.GetInt64(1));
            }
        }
        string folderSort = sort?.ToLowerInvariant() switch {
            "foldercountasc" => "count ASC, name COLLATE NOCASE ASC",
            "foldercountdesc" => "count DESC, name COLLATE NOCASE ASC",
            "foldernamedesc" => "name COLLATE NOCASE DESC",
            _ => "name COLLATE NOCASE ASC",
        };
        var folders = folderCounts.Select(item => new FolderEntryDto(item.Key, item.Value)).ToList();
        folders.Sort((left, right) => {
            int compare = folderSort.StartsWith("count", StringComparison.Ordinal) ? left.ItemCount.CompareTo(right.ItemCount) : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            if (folderSort.Contains("DESC", StringComparison.Ordinal)) compare = -compare;
            return compare != 0 ? compare : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        });
        // The projected primary file must belong to this folder library and the
        // current directory.  Otherwise a Movie row with a primary file from a
        // different library can leak into the folder view and show the wrong
        // path.  Folder imports create one Movie per path, so this also keeps
        // same-named files in separate directories independent.
        string directCondition = current.Length == 0
            ? "f.LibraryId=$library AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' AND instr(COALESCE(f.FolderRelativePath,''), '/')=0"
            : "f.LibraryId=$library AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' AND f.FolderRelativePath LIKE $relativeLike || '/%' ESCAPE '\\' AND instr(substr(f.FolderRelativePath,length($relative)+2),'/')=0";
        var parameters = new List<(string Name, object Value)> { ("$library", libraryId), ("$relative", current), ("$relativeLike", EscapeLike(current)) };
        MediaPageDto movies = await ReadFilteredCardsAsync(databasePath, bridgeUrl, directCondition, parameters, "m.Title COLLATE NOCASE ASC,m.Id ASC", limit, offset, splitPageQuery: true, token: token);
        return new(folders, movies, current);
    }

    private static string NormalizeFolderSegmentPath(string? value, bool allowEmpty)
    {
        string normalized = (value ?? string.Empty).Trim().Trim('/').Replace('\\', '/');
        if (normalized.Length == 0) {
            if (!allowEmpty) throw new ArgumentException("目录路径不能为空。", nameof(value));
            return string.Empty;
        }
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".." || segment.Contains('\0')))
            throw new ArgumentException("目录路径无效。", nameof(value));
        return string.Join('/', segments);
    }

    private static async Task<(string LibraryName, string FolderPredicate)> RequireFolderLibraryAsync(
        SqliteConnection connection, string databasePath, long libraryId, CancellationToken token)
    {
        bool hasFolderColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        string libraryCheck = hasFolderColumn
            ? "(l.LibraryType='Folder' OR (l.LibraryType='Local' AND COALESCE(l.IsFolder,0)=1))"
            : "1=0";
        await using var check = connection.CreateCommand();
        check.CommandText = $"SELECT l.Name FROM Libraries l WHERE l.Id=$library AND l.IsEnabled=1 AND {libraryCheck}";
        check.Parameters.AddWithValueSafe("$library", libraryId);
        object? scalar = await check.ExecuteScalarAsync(token);
        if (scalar is null or DBNull)
            throw new InvalidOperationException("目标媒体库不是文件夹媒体库，或当前不可用。");
        return (Convert.ToString(scalar) ?? "文件夹媒体库", libraryCheck);
    }

    private static (string Condition, List<(string Name, object Value)> Parameters, string OrderBy) BuildFolderCollectionQuery(
        long libraryId, string normalizedFolderPath,
        string? subfolder, string query, string ratingFilter, string imageStatus, string sort)
    {
        string collectionPrefix = normalizedFolderPath + "/";
        var conditions = new List<string> {
            "f.LibraryId=$fcLibrary",
            "f.MediaType='Video'",
            "COALESCE(f.ExistsState,'')<>'Missing'",
            "f.FolderRelativePath LIKE $fcPrefix || '%' ESCAPE '\\'",
        };
        var parameters = new List<(string Name, object Value)> {
            ("$fcLibrary", libraryId),
            ("$fcPrefix", EscapeLike(collectionPrefix)),
        };

        string subNorm = NormalizeFolderSegmentPath(subfolder, allowEmpty: true);
        if (string.Equals(subNorm, "__direct__", StringComparison.OrdinalIgnoreCase)) {
            conditions.Add("instr(substr(f.FolderRelativePath, $fcSubStart), '/')=0");
            parameters.Add(("$fcSubStart", collectionPrefix.Length + 1));
        } else if (!string.IsNullOrEmpty(subNorm)
            && !string.Equals(subNorm, normalizedFolderPath, StringComparison.OrdinalIgnoreCase)) {
            string subFull = subNorm.StartsWith(collectionPrefix, StringComparison.OrdinalIgnoreCase)
                ? subNorm
                : $"{normalizedFolderPath}/{subNorm}";
            conditions.Add("f.FolderRelativePath LIKE $fcSubFilterPrefix || '%' ESCAPE '\\'");
            parameters.Add(("$fcSubFilterPrefix", EscapeLike(subFull + "/")));
        }

        string trimmedQuery = query.Trim();
        if (!string.IsNullOrEmpty(trimmedQuery)) {
            string[] tokens = trimmedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < tokens.Length; i++) {
                string param = $"$fcKw{i}";
                conditions.Add($"""
                    (COALESCE(m.Code,'') LIKE {param} ESCAPE '\'
                     OR COALESCE(m.Title,'') LIKE {param} ESCAPE '\'
                     OR COALESCE(m.OriginalTitle,'') LIKE {param} ESCAPE '\'
                     OR COALESCE(f.FileName,'') LIKE {param} ESCAPE '\'
                     OR COALESCE(f.FilePath,'') LIKE {param} ESCAPE '\'
                     OR COALESCE(f.FolderRelativePath,'') LIKE {param} ESCAPE '\'
                     OR EXISTS(SELECT 1 FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=m.Id AND t.Name LIKE {param} ESCAPE '\')
                     OR EXISTS(SELECT 1 FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=m.Id AND a.Name LIKE {param} ESCAPE '\'))
                    """);
                parameters.Add((param, $"%{EscapeLike(tokens[i])}%"));
            }
        }

        AddRatingCondition(conditions, parameters, null, false, ratingFilter ?? "all", 0);

        string normalizedImageStatus = (imageStatus ?? "all").Trim().ToLowerInvariant();
        if (normalizedImageStatus == "missing-screenshot") {
            conditions.Add($"NOT ({MetadataHealthDefinition.ImagePhysical("m", "Screenshot")})");
        } else if (normalizedImageStatus == "missing") {
            conditions.Add($"NOT ({MetadataHealthDefinition.LocalVisualPhysical("m")})");
        } else if (normalizedImageStatus == "normal") {
            conditions.Add(MetadataHealthDefinition.LocalVisualPhysical("m"));
        }

        string rawSort = string.IsNullOrWhiteSpace(sort) ? "title:asc" : sort.Trim().ToLowerInvariant();
        string orderBy = MovieSortOrderSql(rawSort);
        return (string.Join(" AND ", conditions), parameters, orderBy);
    }

    public static async Task<FolderCollectionDetailDto> ReadFolderCollectionDetailAsync(
        string databasePath,
        string bridgeUrl,
        long libraryId,
        string relativePath,
        string? subfolder = null,
        string query = "",
        string ratingFilter = "all",
        string imageStatus = "all",
        string sort = "title:asc",
        int limit = 48,
        int offset = 0,
        CancellationToken token = default)
    {
        string current = NormalizeFolderSegmentPath(relativePath, allowEmpty: false);
        await using var connection = await OpenAsync(databasePath);
        (string libraryName, _) = await RequireFolderLibraryAsync(connection, databasePath, libraryId, token);

        string cardImageSource = await ReadImageSourceSettingAsync(connection, databasePath, "movieWall.wallImageSource", "poster");
        string collectionPrefix = current + "/";
        string collectionPrefixLike = EscapeLike(collectionPrefix);
        int subStart = collectionPrefix.Length + 1;

        long totalItems = 0;
        long totalBytes = 0;
        long ratedCount = 0;
        long directItemCount = 0;
        long? coverMovieId = null;
        long? customCoverMovieId = null;

        await using (var summaryCmd = connection.CreateCommand()) {
            summaryCmd.CommandText = """
                SELECT COUNT(DISTINCT m.Id),
                       COALESCE(SUM(COALESCE(f.FileSize,0)), 0),
                       COUNT(DISTINCT CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN m.Id END),
                       COUNT(DISTINCT CASE WHEN instr(substr(f.FolderRelativePath, $subStart), '/')=0 THEN m.Id END)
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN UserMovieState s ON s.MovieId=m.Id
                 WHERE f.LibraryId=$library
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND f.FolderRelativePath LIKE $prefix || '%' ESCAPE '\'
                """;
            summaryCmd.Parameters.AddWithValueSafe("$library", libraryId);
            summaryCmd.Parameters.AddWithValueSafe("$prefix", collectionPrefixLike);
            summaryCmd.Parameters.AddWithValueSafe("$subStart", subStart);
            await using var reader = await summaryCmd.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) {
                totalItems = reader.GetInt64(0);
                totalBytes = reader.GetInt64(1);
                ratedCount = reader.GetInt64(2);
                directItemCount = reader.GetInt64(3);
            }
        }

        const string validCoverImageSql = "EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND trim(COALESCE(i.FilePath,''))<>'' AND COALESCE(i.ValidationStatus,'') NOT IN ('Missing','Corrupt','Invalid') AND i.ImageType<>'GIF')";
        string hasCoverSql = await TableExistsCachedAsync(connection, databasePath, "GeneratedCoverInfo")
            ? $"({validCoverImageSql} OR EXISTS(SELECT 1 FROM GeneratedCoverInfo g WHERE g.MovieId=m.Id AND trim(COALESCE(g.GeneratedCoverPath,''))<>''))"
            : validCoverImageSql;

        if (await TableExistsCachedAsync(connection, databasePath, "FolderCollectionCovers")) {
            await using var customCmd = connection.CreateCommand();
            customCmd.CommandText = """
                SELECT m.Id
                  FROM FolderCollectionCovers fcc
                  JOIN Movies m ON m.Id=fcc.CoverMovieId
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                 WHERE fcc.LibraryId=$library
                   AND fcc.FolderKey=$folderKey
                   AND f.LibraryId=$library
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND f.FolderRelativePath LIKE $prefix || '%' ESCAPE '\'
                 LIMIT 1
                """;
            customCmd.Parameters.AddWithValueSafe("$library", libraryId);
            customCmd.Parameters.AddWithValueSafe("$folderKey", current.ToLowerInvariant());
            customCmd.Parameters.AddWithValueSafe("$prefix", collectionPrefixLike);
            object? customScalar = await customCmd.ExecuteScalarAsync(token);
            if (customScalar is not null and not DBNull) {
                customCoverMovieId = Convert.ToInt64(customScalar);
                coverMovieId = customCoverMovieId;
            }
        }

        if (!coverMovieId.HasValue) {
            await using var coverCmd = connection.CreateCommand();
            coverCmd.CommandText = $"""
                SELECT m.Id
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                 WHERE f.LibraryId=$library
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND f.FolderRelativePath LIKE $prefix || '%' ESCAPE '\'
                   AND {hasCoverSql}
                 ORDER BY COALESCE(m.ImportedAt,m.CreatedAt,'') DESC, m.Id ASC
                 LIMIT 1
                """;
            coverCmd.Parameters.AddWithValueSafe("$library", libraryId);
            coverCmd.Parameters.AddWithValueSafe("$prefix", collectionPrefixLike);
            object? covScalar = await coverCmd.ExecuteScalarAsync(token);
            if (covScalar is not null and not DBNull) coverMovieId = Convert.ToInt64(covScalar);
        }

        var subfolders = new List<FolderSubfolderSummaryDto>();
        await using (var subCmd = connection.CreateCommand()) {
            subCmd.CommandText = $"""
                WITH sub_rows AS (
                    SELECT substr(f.FolderRelativePath, $subStart, instr(substr(f.FolderRelativePath, $subStart), '/') - 1) AS SubName,
                           m.Id AS MovieId,
                           COALESCE(m.ImportedAt,m.CreatedAt,'') AS ImportedAt,
                           CASE WHEN {hasCoverSql} THEN 1 ELSE 0 END AS HasCover
                      FROM Movies m
                      JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                     WHERE f.LibraryId=$library
                       AND COALESCE(f.ExistsState,'')<>'Missing'
                       AND f.FolderRelativePath LIKE $prefix || '%' ESCAPE '\'
                       AND instr(substr(f.FolderRelativePath, $subStart), '/') > 0
                )
                SELECT MIN(SubName) AS Name,
                       COUNT(DISTINCT MovieId) AS ItemCount,
                       (SELECT sr2.MovieId
                          FROM sub_rows sr2
                         WHERE lower(sr2.SubName) = lower(sub_rows.SubName)
                         ORDER BY sr2.HasCover DESC, sr2.ImportedAt DESC, sr2.MovieId ASC
                         LIMIT 1) AS RepMovieId,
                       MAX(HasCover) AS AnyCover
                  FROM sub_rows
                 GROUP BY lower(SubName)
                 ORDER BY Name COLLATE NOCASE ASC
                """;
            subCmd.Parameters.AddWithValueSafe("$library", libraryId);
            subCmd.Parameters.AddWithValueSafe("$prefix", collectionPrefixLike);
            subCmd.Parameters.AddWithValueSafe("$subStart", subStart);
            await using var reader = await subCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                string subName = reader.GetString(0);
                long count = reader.GetInt64(1);
                long? repId = NullableLong(reader, 2);
                bool anyCover = reader.GetInt64(3) == 1;
                string? subCoverUrl = anyCover && repId.HasValue
                    ? $"{bridgeUrl}/api/images/{repId.Value}/primary?variant=thumbnail&source={cardImageSource}"
                    : null;
                subfolders.Add(new(subName, $"{current}/{subName}", count, subCoverUrl, repId));
            }
        }

        (string condition, List<(string Name, object Value)> parameters, string orderBy) = BuildFolderCollectionQuery(
            libraryId, current, subfolder, query, ratingFilter, imageStatus, sort);

        MediaPageDto movies = await ReadFilteredCardsAsync(
            databasePath,
            bridgeUrl,
            condition,
            parameters,
            orderBy,
            Math.Clamp(limit, 1, 96),
            Math.Max(offset, 0),
            filePresenceFirst: false,
            splitPageQuery: true,
            token: token,
            existingConnection: connection);

        string? coverUrl = coverMovieId.HasValue
            ? $"{bridgeUrl}/api/images/{coverMovieId.Value}/primary?variant=thumbnail&source={cardImageSource}"
            : movies.Items.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.CoverUrl))?.CoverUrl;
        string folderName = current.Contains('/') ? current[(current.LastIndexOf('/') + 1)..] : current;

        return new(
            libraryId,
            libraryName,
            current,
            folderName,
            coverUrl,
            coverMovieId,
            totalItems,
            movies.Total,
            totalBytes,
            ratedCount,
            directItemCount,
            subfolders,
            movies,
            customCoverMovieId);
    }

    public static async Task<IReadOnlyList<long>> ReadFolderCollectionMovieIdsAsync(
        string databasePath,
        long libraryId,
        string relativePath,
        string? subfolder = null,
        string query = "",
        string ratingFilter = "all",
        string imageStatus = "all",
        string sort = "title:asc",
        CancellationToken token = default)
    {
        string current = NormalizeFolderSegmentPath(relativePath, allowEmpty: false);
        await using var connection = await OpenAsync(databasePath);
        _ = await RequireFolderLibraryAsync(connection, databasePath, libraryId, token);
        (string condition, List<(string Name, object Value)> parameters, string orderBy) = BuildFolderCollectionQuery(
            libraryId, current, subfolder, query, ratingFilter, imageStatus, sort);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT m.Id
              FROM Movies m
              JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              LEFT JOIN UserMovieState s ON s.MovieId=m.Id
             WHERE {condition}
             GROUP BY m.Id
             ORDER BY {orderBy}
            """;
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValueSafe(name, value);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public static async Task<IReadOnlyList<long>> ReadFolderDirectMovieIdsAsync(
        string databasePath,
        long libraryId,
        string? relativePath,
        CancellationToken token = default)
    {
        await using var connection = await OpenAsync(databasePath);
        string current = (relativePath ?? string.Empty).Trim().Trim('/').Replace('\\', '/');
        string[] pathSegments = current.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathSegments.Any(segment => segment is "." or ".." || segment.Contains('\0')))
            throw new ArgumentException("目录路径无效。", nameof(relativePath));
        bool hasFolderColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        string libraryCheck = hasFolderColumn
            ? "(l.LibraryType='Folder' OR (l.LibraryType='Local' AND COALESCE(l.IsFolder,0)=1))"
            : "1=0";
        await using (var check = connection.CreateCommand()) {
            check.CommandText = $"SELECT COUNT(*) FROM Libraries l WHERE l.Id=$library AND l.IsEnabled=1 AND {libraryCheck}";
            check.Parameters.AddWithValueSafe("$library", libraryId);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token) ?? 0) == 0)
                throw new InvalidOperationException("目标媒体库不是文件夹媒体库，或当前不可用。");
        }
        string directCondition = current.Length == 0
            ? "f.LibraryId=$library AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' AND instr(COALESCE(f.FolderRelativePath,''), '/')=0"
            : "f.LibraryId=$library AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' AND f.FolderRelativePath LIKE $relativeLike || '/%' ESCAPE '\\' AND instr(substr(f.FolderRelativePath,length($relative)+2),'/')=0";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT DISTINCT m.Id
              FROM Movies m
              JOIN MediaFiles f ON f.MovieId=m.Id
             WHERE {directCondition}
             ORDER BY m.Title COLLATE NOCASE ASC, m.Id ASC
            """;
        command.Parameters.AddWithValueSafe("$library", libraryId);
        command.Parameters.AddWithValueSafe("$relative", current);
        command.Parameters.AddWithValueSafe("$relativeLike", EscapeLike(current));
        var ids = new List<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public static async Task<IReadOnlyList<TaskDto>> ReadTasksAsync(string databasePath, int? limit = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenTaskConnectionAsync(databasePath, cancellationToken);
        return await ReadTaskRowsAsync(connection, limit, 0, "all", null, cancellationToken);
    }

    public static async Task<TaskDto?> ReadTaskAsync(string databasePath, long taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenTaskConnectionAsync(databasePath, cancellationToken);
        IReadOnlyList<TaskDto> rows = await ReadTaskRowsAsync(connection, 1, 0, "all", null, cancellationToken, taskId);
        return rows.FirstOrDefault();
    }

    public static async Task<TaskPageDto> ReadTasksPageAsync(string databasePath, int limit, int offset,
        string? status = null, string? types = null, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 200); offset = Math.Max(0, offset);
        return await SqliteBusyRetry.ExecuteAsync(token => ReadTasksPageCoreAsync(databasePath, limit, offset, status, types, token), cancellationToken);
    }

    private static async Task<TaskPageDto> ReadTasksPageCoreAsync(string databasePath, int limit, int offset,
        string? status, string? types, CancellationToken cancellationToken)
    {
        await using var connection = await OpenTaskConnectionAsync(databasePath, cancellationToken);
        var counts = new List<TaskStatusCountDto>();
        const string normalizedStatusSql = "CASE WHEN TaskType='MetadataCompletion' AND Status='Completed' THEN lmm_task_status(TaskType,Status,ResultSummary,TotalItems) ELSE Status END";
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"SELECT TaskType,{normalizedStatusSql},COUNT(*) FROM Tasks WHERE {VisibleTaskHistory} GROUP BY 1,2";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) counts.Add(new(reader.GetString(0),reader.GetString(1),reader.GetInt64(2)));
        }
        string[] selectedTypes = ParseTaskTypes(types);
        long total = counts.Where(item => MatchesTaskStatus(item.Status, status) && (selectedTypes.Length == 0 || selectedTypes.Contains(item.Type))).Sum(item => item.Count);
        var items = await ReadTaskRowsAsync(connection, limit, offset, status, types, cancellationToken);
        return new(items, total, limit, offset, counts);
    }

    private static async Task<SqliteConnection> OpenTaskConnectionAsync(string path, CancellationToken token)
    {
        // The PRAGMA busy_timeout is applied after OpenAsync. Bound the
        // provider-level open/prepare wait as well, otherwise a blocked
        // connection can use the driver's default ~30 second timeout before
        // our four-attempt retry policy even starts.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=path, Mode=SqliteOpenMode.ReadOnly, Cache=SqliteCacheMode.Private,
            Pooling=false, DefaultTimeout=1
        }.ToString());
        try {
            await connection.OpenAsync(token);
            SqliteLockDiagnostics.AttachConnection(connection,"ProductReader.Tasks","read");
            await SqlitePriority.ConfigureConnectionAsync(connection,SqliteOpenMode.ReadOnly, token);
            connection.CreateFunction<string,string,string?,long,string>("lmm_task_status", MetadataCompletionTaskStatus.NormalizeSummary, isDeterministic:true);
            return connection;
        } catch { await connection.DisposeAsync(); throw; }
    }

    private static string[] ParseTaskTypes(string? types) => (types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(30).ToArray();
    private static bool MatchesTaskStatus(string value, string? filter) => filter switch {
        "active" => value is "Pending" or "Preparing" or "FetchingMetadata" or "DownloadingImages" or "WritingMetadata" or "WritingNfo" or "Retrying" or "Running" or "Paused",
        "preview" => value == "PreviewReady",
        "completed" => value == "Completed", "warning" => value is "CompletedWithErrors" or "CompletedWithWarnings",
        "attention" => value is "Failed" or "Blocked" or "NoResult", "failed" => value == "Failed", "cancelled" => value == "Cancelled", _ => true,
    };
    private const string VisibleTaskHistory = "NOT EXISTS (SELECT 1 FROM TaskHistoryDismissals h WHERE h.TaskId=Tasks.Id)";

    private static void AddTaskFilters(SqliteCommand command, string? status, string? types)
    {
        command.Parameters.AddWithValueSafe("$status", status ?? "all");
        command.Parameters.AddWithValueSafe("$types", System.Text.Json.JsonSerializer.Serialize(ParseTaskTypes(types)));
    }

    private static async Task<IReadOnlyList<TaskDto>> ReadTaskRowsAsync(SqliteConnection connection, int? limit, int offset,
        string? status, string? types, CancellationToken cancellationToken, long? taskId = null)
    {
        const string normalized = "CASE WHEN TaskType='MetadataCompletion' AND Status='Completed' THEN lmm_task_status(TaskType,Status,ResultSummary,TotalItems) ELSE Status END";
        string filter = $"""
            (CASE $status WHEN 'active' THEN {normalized} IN ('Pending','Preparing','FetchingMetadata','DownloadingImages','WritingMetadata','WritingNfo','Retrying','Running','Paused')
            WHEN 'preview' THEN {normalized}='PreviewReady'
            WHEN 'completed' THEN {normalized}='Completed' WHEN 'warning' THEN {normalized} IN ('CompletedWithErrors','CompletedWithWarnings')
            WHEN 'attention' THEN {normalized} IN ('Failed','Blocked','NoResult') WHEN 'failed' THEN {normalized}='Failed' WHEN 'cancelled' THEN {normalized}='Cancelled' ELSE 1 END)
            AND (json_array_length($types)=0 OR TaskType IN (SELECT value FROM json_each($types)))
            """;
        if (taskId.HasValue) filter += " AND Id=$taskId";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id,TaskType,Status,
                   CASE WHEN Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked') THEN 100 ELSE Progress END,
                   TotalItems,
                   CASE WHEN Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings') THEN MAX(TotalItems,CompletedItems) ELSE CompletedItems END,
                   ErrorMessage,CreatedAt,StartedAt,CompletedAt,PayloadJson,Stage,Provider,RetryCount,CurrentMovieId,ResultSummary
            FROM Tasks WHERE {VisibleTaskHistory} AND {filter}
            ORDER BY CASE WHEN Status IN ('Preparing','FetchingMetadata','DownloadingImages','WritingMetadata','WritingNfo','Running') THEN 0
                          WHEN Status IN ('Pending','Retrying','Paused') THEN 1
                          ELSE 2 END,
                     Id DESC
            """;
        AddTaskFilters(command, status, types);
        if (taskId.HasValue) command.Parameters.AddWithValueSafe("$taskId", taskId.Value);
        if (limit is > 0) {
            command.CommandText += " LIMIT $limit OFFSET $offset";
            command.Parameters.AddWithValueSafe("$offset", offset);
            command.Parameters.AddWithValueSafe("$limit", limit.Value);
        }
        var tasks = new List<TaskDto>();
        var payloads = new Dictionary<long, string?>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) {
        while (await reader.ReadAsync(cancellationToken)) {
            string type = reader.GetString(1);
            string? payload = Text(reader, 10);
            long? currentMovieId = reader.IsDBNull(14)?null:reader.GetInt64(14);
            string? resultSummary = Text(reader, 15);
            string normalizedStatus = MetadataCompletionTaskStatus.NormalizeSummary(
                type, reader.GetString(2), resultSummary, reader.GetInt64(4));
            string? stage = Text(reader, 11);
            if (normalizedStatus == "CompletedWithErrors" && stage == "Completed") stage = normalizedStatus;
            payloads[reader.GetInt64(0)] = payload;
            string? errorMessage = Text(reader, 6);
            SyncFailureSummary? failure = type is "Sync" or "Poster" or "Preview" or "ActorProfileComplete"
                && normalizedStatus is "Failed" or "NoResult" or "Blocked" or "CompletedWithErrors" or "CompletedWithWarnings"
                && !string.IsNullOrWhiteSpace(errorMessage)
                ? MetadataSyncFailureCatalog.Classify(normalizedStatus, errorMessage)
                : ClassifyTaskFailure(type, normalizedStatus, errorMessage);
            tasks.Add(new(reader.GetInt64(0),type,normalizedStatus,type,reader.GetDouble(3),
                reader.GetInt64(4),reader.GetInt64(5),errorMessage,reader.GetString(7),Text(reader,8),Text(reader,9),
                stage,Text(reader,12),reader.GetInt64(13),currentMovieId,resultSummary,null,
                failure?.Category,failure?.Label,failure?.Advice));
        }
        }

        // Resolve names only for the returned page, after releasing its reader.
        var libraryIds = new HashSet<long>(); var movieIds = new HashSet<long>();
        foreach (var task in tasks) {
            if (task.CurrentMovieId is long current) movieIds.Add(current);
            try {
                if (payloads[task.Id] is not string payload) continue;
                using var json = System.Text.Json.JsonDocument.Parse(payload);
                if (TryExtractLibraryId(json.RootElement, out long id)) libraryIds.Add(id);
                if (json.RootElement.TryGetProperty("MovieId", out var movie) && movie.TryGetInt64(out id)) movieIds.Add(id);
            } catch (System.Text.Json.JsonException) { }
        }
        var libraryNames = await ReadNamesAsync(connection, "SELECT Id,Name FROM Libraries WHERE Id IN (SELECT value FROM json_each($ids))", libraryIds, cancellationToken);
        var movieNames = await ReadNamesAsync(connection, """
            SELECT m.Id,COALESCE(NULLIF(trim(m.Code),''),NULLIF(trim(m.Title),''),NULLIF(trim(mf.FileName),''))
            FROM Movies m LEFT JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video'
            WHERE m.Id IN (SELECT value FROM json_each($ids))
            """, movieIds, cancellationToken);
        return tasks.Select(task => task with {
            Name = TaskName(task.Type, payloads[task.Id], libraryNames, movieNames, task.CurrentMovieId),
            LibraryId = TaskLibraryId(payloads[task.Id]),
        }).ToArray();
    }

    private static bool TryExtractLibraryId(System.Text.Json.JsonElement root, out long libraryId)
    {
        if ((root.TryGetProperty("LibraryId", out var library) || root.TryGetProperty("libraryId", out library))
            && library.TryGetInt64(out libraryId))
            return true;
        if ((root.TryGetProperty("Options", out var options) || root.TryGetProperty("options", out options))
            && options.ValueKind == System.Text.Json.JsonValueKind.Object
            && (options.TryGetProperty("LibraryId", out var nested) || options.TryGetProperty("libraryId", out nested))
            && nested.TryGetInt64(out libraryId))
            return true;
        libraryId = 0;
        return false;
    }

    private static SyncFailureSummary? ClassifyTaskFailure(string type, string status, string? errorMessage)
    {
        if (status is not ("Failed" or "CompletedWithErrors")) return null;
        string msg = errorMessage?.Trim() ?? string.Empty;
        string? detail = string.IsNullOrEmpty(msg) ? null : msg;
        if (type == "Scan") {
            if (msg.Contains("仅大小写不同", StringComparison.Ordinal) || msg.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
                return new("CaseConflict", "存在同目录同名/大小写冲突文件", "点击「查看日志」定位冲突文件名；删除同目录多余副本或将其中一个改名后，重新执行「增量扫描」即可，其余文件已安全入库。", detail);
            if (msg.Contains("不存在", StringComparison.Ordinal) || msg.Contains("不可访问", StringComparison.Ordinal) || msg.Contains("离线", StringComparison.Ordinal))
                return new("SourceUnavailable", "媒体库来源目录不可访问", "请检查磁盘/NAS 挂载或 fnOS 目录访问权限，恢复在线后重新扫描；现有影片数据不会被删除。", detail);
            if (msg.Contains("权限", StringComparison.Ordinal) || msg.Contains("Access", StringComparison.OrdinalIgnoreCase) || msg.Contains("denied", StringComparison.OrdinalIgnoreCase) || msg.Contains("Permission", StringComparison.OrdinalIgnoreCase))
                return new("PermissionDenied", "部分文件缺少读取权限", "点击「查看日志」查看具体路径，检查文件权限或是否被占用后重新扫描。", detail);
            return new("ScanPartialFailure", "部分文件导入失败（其余已完成）", "点击「查看日志」查看失败的具体文件名与原因；处理异常文件（如损坏、被占用或同名冲突）后点击重试或重新扫描即可。", detail);
        }
        if (type == "Organizer") {
            return new("OrganizerFailure", "部分文件整理失败（未改动失败项）", "点击「查看日志」查看失败文件与原因；确认源文件存在且未被占用后重新预览执行。", detail);
        }
        return null;
    }


    private static async Task<Dictionary<long,string>> ReadNamesAsync(SqliteConnection connection, string sql, HashSet<long> ids, CancellationToken token)
    {
        var result = new Dictionary<long,string>();
        if (ids.Count == 0) return result;
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        command.Parameters.AddWithValueSafe("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) if (!reader.IsDBNull(1)) result[reader.GetInt64(0)] = reader.GetString(1);
        return result;
    }

    public static async Task<IReadOnlyList<TaskLogDto>> ReadTaskLogsAsync(string databasePath, long taskId, int limit,
        CancellationToken cancellationToken = default, long? beforeId = null)
    {
        return await SqliteBusyRetry.ExecuteAsync(token => ReadTaskLogsCoreAsync(databasePath, taskId, limit, token, beforeId), cancellationToken);
    }

    private static async Task<IReadOnlyList<TaskLogDto>> ReadTaskLogsCoreAsync(string databasePath, long taskId, int limit,
        CancellationToken cancellationToken, long? beforeId)
    {
        await using var connection = await OpenTaskConnectionAsync(databasePath, cancellationToken);
        await using (var exists = connection.CreateCommand()) {
            exists.CommandText = "SELECT EXISTS(SELECT 1 FROM Tasks WHERE Id=$task)"; exists.Parameters.AddWithValueSafe("$task",taskId);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken)) == 0) throw new KeyNotFoundException("任务不存在。");
        }
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Level,Message,CreatedAt FROM TaskLogs WHERE TaskId=$task AND ($before IS NULL OR Id<$before) ORDER BY Id DESC LIMIT $limit";
        command.Parameters.AddWithValueSafe("$task", taskId); command.Parameters.AddWithValueSafe("$limit", Math.Clamp(limit,1,1000)); command.Parameters.AddWithValueSafe("$before",(object?)beforeId ?? DBNull.Value);
        var result = new List<TaskLogDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetString(3)));
        result.Reverse(); return result;
    }

    private static long? TaskLibraryId(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try {
            using var json = System.Text.Json.JsonDocument.Parse(payload);
            if (TryExtractLibraryId(json.RootElement, out long libraryId))
                return libraryId;
        } catch (System.Text.Json.JsonException) { }
        return null;
    }

    private static string TaskName(string type, string? payload, IReadOnlyDictionary<long, string> libraryNames,
        IReadOnlyDictionary<long, string> movieNames, long? currentMovieId)
    {
        if (currentMovieId.HasValue && movieNames.TryGetValue(currentMovieId.Value, out string? currentMovie))
            return currentMovie;
        if (!string.IsNullOrWhiteSpace(payload)) {
            try {
                using var json = System.Text.Json.JsonDocument.Parse(payload);
                if (type == "Scan"
                    && json.RootElement.TryGetProperty("AllLibraries", out var allLibs)
                    && allLibs.ValueKind == System.Text.Json.JsonValueKind.True) {
                    bool fullScan = json.RootElement.TryGetProperty("FullScan", out var full)
                        && full.ValueKind == System.Text.Json.JsonValueKind.True;
                    return fullScan ? "全部媒体库全量扫描" : "全部媒体库增量扫描";
                }
                if (TryExtractLibraryId(json.RootElement, out long libraryId))
                    return libraryNames.GetValueOrDefault(libraryId, "媒体库任务");
                if (json.RootElement.TryGetProperty("MovieId", out var movie) && movie.TryGetInt64(out long movieId))
                    return movieNames.GetValueOrDefault(movieId, type);
                if (type == "ActorProfileComplete" && json.RootElement.TryGetProperty("Search", out var search)) {
                    string? value = search.GetString();
                    return string.IsNullOrWhiteSpace(value) ? "演员信息补全" : $"演员信息补全：{value.Trim()}";
                }
                if (type == "VisualDuplicateVerify" && json.RootElement.TryGetProperty("Label", out var verifyLabel)) {
                    string? value = verifyLabel.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
                }
            } catch (System.Text.Json.JsonException) { }
        }
        return type switch {
            "ActorRepair" => "演员关系修复",
            "ActorProfileComplete" => "演员信息补全",
            "ActorMovieRecalibration" => "按番号校正演员关联",
            "AiActorDuplicateScan" => "AI 演员查重",
            "AiActorRecommendFilter" => "推荐演员 AI 去噪",
            "AiBatchTranslate" => "AI 一键翻译",
            "SidecarImport" => "导入本地资料",
            "OrphanResourceScan" => "扫描孤立资源",
            "DeleteResources" => "清理孤立资源",
            "MetadataCompletion" => "元数据补全",
            "MetadataRepair" => "元数据修复",
            "ImageCacheRebuild" => "图片缓存重建",
            "GeneratedCover" => "备用封面生成",
            "WebEnrich" => "AI 补全",
            "Scan" => "媒体库扫描",
            _ => type,
        };
    }

    private static string? CanonicalFavoriteType(string entityType) => entityType.Trim().ToLowerInvariant() switch {
        "actor" or "actors" => "actor",
        "genre" or "genres" => "genre",
        "studio" or "studios" => "studio",
        "director" or "directors" => "director",
        "series" => "series",
        _ => null,
    };

    public static async Task<EntityPageDto> ReadEntitiesPageAsync(string databasePath, string bridgeUrl,
        string entityType, string search, string sort, int limit, int offset, long? libraryId = null, long? categoryId = null, bool favoriteOnly = false)
    {
        EntityConfig? config = EntityConfig.For(entityType, bridgeUrl);
        if (config is null) throw new ArgumentException($"Unsupported entity type: {entityType}", nameof(entityType));
        string? favType = CanonicalFavoriteType(entityType);
        string like = $"%{EscapeLike(search.Trim())}%";
        string orderBy = sort.ToLowerInvariant() switch {
            "count-asc" => "MovieCount ASC,e.Name COLLATE NOCASE",
            "name" or "name-asc" => "e.Name COLLATE NOCASE",
            "name-desc" => "e.Name COLLATE NOCASE DESC",
            "favorite" or "favorite-first" => "IsFavorite DESC, MovieCount DESC, e.Name COLLATE NOCASE",
            _ => "MovieCount DESC,e.Name COLLATE NOCASE",
        };
        await using var connection = await OpenAsync(databasePath);
        if (!await TableExistsCachedAsync(connection, databasePath, config.Table) || !await TableExistsCachedAsync(connection, databasePath, config.Relation))
            return new([], 0, limit, offset);
        bool hasEntityFavorites = await TableExistsCachedAsync(connection, databasePath, "UserEntityFavorites");
        if (favoriteOnly && (favType is null || !hasEntityFavorites))
            return new([], 0, limit, offset);

        string entityCondition = string.IsNullOrWhiteSpace(config.EntityCondition) ? "" : $" AND {config.EntityCondition}";
        bool isActors = entityType.Equals("actors", StringComparison.OrdinalIgnoreCase);
        bool hasActorCategories = isActors
            && await HasColumnCachedAsync(connection, databasePath, "Actors", "CategoryId")
            && await HasColumnCachedAsync(connection, databasePath, "Actors", "Source");
        bool bindCategoryParam = false;
        if (categoryId.HasValue && (entityType is "tags" or "custom-tags")) {
            entityCondition += " AND e.CategoryId=$category";
            bindCategoryParam = true;
        } else if (categoryId.HasValue && isActors && hasActorCategories) {
            if (categoryId.Value > 0) {
                entityCondition += " AND e.Source='User' AND e.CategoryId=$category";
                bindCategoryParam = true;
            } else if (categoryId.Value == -1) {
                entityCondition += " AND e.Source='User'";
            } else if (categoryId.Value == -2) {
                entityCondition += " AND COALESCE(e.Source,'Scraper')<>'User'";
            }
        }
        bool bindFavType = hasEntityFavorites && favType is not null;
        string favExpr = bindFavType
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType=$favType AND f.EntityId=e.Id)"
            : "0";
        if (favoriteOnly)
            entityCondition += " AND EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType=$favType AND f.EntityId=e.Id)";

        string searchClause = isActors
            ? "($search='' OR e.Name LIKE $like ESCAPE '\\' OR COALESCE(e.Alias,'') LIKE $like ESCAPE '\\')"
            : "($search='' OR e.Name LIKE $like ESCAPE '\\')";
        string activeMoviePredicate = ActivePrimaryVideoExistsSql("r.MovieId");
        long total;
        await using (var count = connection.CreateCommand()) {
            count.CommandText = libraryId.HasValue
                ? $"""
                  WITH lib_movies AS (SELECT DISTINCT MovieId FROM MediaFiles WHERE LibraryId=$library AND IsPrimary=1 AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing')
                  SELECT COUNT(*)
                    FROM {config.Table} e
                   WHERE {searchClause}{entityCondition}
                     AND EXISTS(SELECT 1 FROM {config.Relation} lr JOIN lib_movies lm ON lm.MovieId=lr.MovieId WHERE lr.{config.Key}=e.Id)
                  """
                : $"SELECT COUNT(*) FROM {config.Table} e WHERE {searchClause}{entityCondition}";
            count.Parameters.AddWithValueSafe("$search", search.Trim()); count.Parameters.AddWithValueSafe("$like", like);
            if (libraryId.HasValue) count.Parameters.AddWithValueSafe("$library", libraryId.Value);
            if (bindCategoryParam) count.Parameters.AddWithValueSafe("$category", categoryId!.Value);
            if (favoriteOnly && bindFavType) count.Parameters.AddWithValueSafe("$favType", favType!);
            total = Convert.ToInt64(await count.ExecuteScalarAsync() ?? 0L);
        }
        bool paginateBeforeCount = !libraryId.HasValue && sort.ToLowerInvariant() is "name" or "name-asc" or "name-desc";
        string pageFavExpr = bindFavType
            ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType=$favType AND f.EntityId=p.Id)"
            : "0";
        await using var command = connection.CreateCommand();
        command.CommandText = libraryId.HasValue
            ? $"""
              WITH lib_movies AS (SELECT DISTINCT MovieId FROM MediaFiles WHERE LibraryId=$library AND IsPrimary=1 AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'),
                   lib_rel AS (SELECT r.{config.Key} AS EntityId, r.MovieId FROM {config.Relation} r JOIN lib_movies lm ON lm.MovieId=r.MovieId)
              SELECT e.Id,e.Name,COUNT(DISTINCT lr.MovieId) AS MovieCount,{favExpr} AS IsFavorite
                FROM {config.Table} e JOIN lib_rel lr ON lr.EntityId=e.Id
               WHERE {searchClause}{entityCondition}
               GROUP BY e.Id ORDER BY {orderBy} LIMIT $limit OFFSET $offset
              """
            : paginateBeforeCount
            ? $"""
              WITH page AS (
                  SELECT e.Id, e.Name
                    FROM {config.Table} e
                   WHERE {searchClause}{entityCondition}
                   ORDER BY {orderBy} LIMIT $limit OFFSET $offset
              )
              SELECT p.Id, p.Name, (SELECT COUNT(DISTINCT r.MovieId) FROM {config.Relation} r WHERE r.{config.Key}=p.Id AND {activeMoviePredicate}) AS MovieCount, {pageFavExpr} AS IsFavorite
                FROM page p
               ORDER BY {(sort.Equals("name-desc", StringComparison.OrdinalIgnoreCase) ? "p.Name COLLATE NOCASE DESC" : "p.Name COLLATE NOCASE")}
              """
            : $"""
              SELECT e.Id,e.Name,COUNT(DISTINCT CASE WHEN {activeMoviePredicate} THEN r.MovieId END) AS MovieCount,{favExpr} AS IsFavorite
                FROM {config.Table} e LEFT JOIN {config.Relation} r ON r.{config.Key}=e.Id
               WHERE {searchClause}{entityCondition}
               GROUP BY e.Id ORDER BY {orderBy} LIMIT $limit OFFSET $offset
              """;
        command.Parameters.AddWithValueSafe("$search", search.Trim()); command.Parameters.AddWithValueSafe("$like", like);
        command.Parameters.AddWithValueSafe("$limit", limit); command.Parameters.AddWithValueSafe("$offset", offset);
        if (libraryId.HasValue) command.Parameters.AddWithValueSafe("$library", libraryId.Value);
        if (bindCategoryParam) command.Parameters.AddWithValueSafe("$category", categoryId!.Value);
        if (bindFavType) command.Parameters.AddWithValueSafe("$favType", favType!);
        var items = new List<EntityCardDto>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            long id = reader.GetInt64(0);
            items.Add(new(id, reader.GetString(1), reader.GetInt64(2), config.ImageUrl(id), reader.GetInt64(3) == 1));
        }
        return new(items, total, limit, offset);
    }

    public static async Task<AllEntitiesPageDto> ReadAllEntitiesPageAsync(string databasePath, string bridgeUrl,
        string search, string sort, int limit, int offset, long? libraryId = null, string? types = null, bool favoriteOnly = false)
    {
        string trimmed = search.Trim();
        string like = $"%{EscapeLike(trimmed)}%";
        string orderBy = sort.ToLowerInvariant() switch {
            "count-asc" => "MovieCount ASC, Name COLLATE NOCASE, EntityType, Id",
            "name" or "name-asc" => "Name COLLATE NOCASE, MovieCount DESC, EntityType, Id",
            "name-desc" => "Name COLLATE NOCASE DESC, MovieCount DESC, EntityType, Id",
            "favorite" or "favorite-first" => "IsFavorite DESC, MovieCount DESC, Name COLLATE NOCASE, EntityType, Id",
            _ => "MovieCount DESC, Name COLLATE NOCASE, EntityType, Id",
        };
        await using var connection = await OpenAsync(databasePath);
        bool hasEntityFavorites = await TableExistsCachedAsync(connection, databasePath, "UserEntityFavorites");
        if (favoriteOnly && !hasEntityFavorites)
            return new([], 0, limit, offset);

        string[] allCandidateTypes = ["actors", "directors", "custom-tags", "genres", "studios", "series"];
        HashSet<string>? requestedTypes = null;
        if (!string.IsNullOrWhiteSpace(types)) {
            requestedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                requestedTypes.Add(raw.Equals("tags", StringComparison.OrdinalIgnoreCase) ? "custom-tags" : raw);
            }
        }
        string[] candidateTypes = requestedTypes is { Count: > 0 }
            ? allCandidateTypes.Where(t => requestedTypes.Contains(t)).ToArray()
            : allCandidateTypes;
        var active = new List<(string Type, EntityConfig Config)>(candidateTypes.Length);
        foreach (string type in candidateTypes) {
            if (favoriteOnly && CanonicalFavoriteType(type) is null) continue;
            EntityConfig? cfg = EntityConfig.For(type, bridgeUrl);
            if (cfg is not null && await TableExistsCachedAsync(connection, databasePath, cfg.Table) && await TableExistsCachedAsync(connection, databasePath, cfg.Relation))
                active.Add((type, cfg));
        }
        if (active.Count == 0) return new([], 0, limit, offset);

        string activeMoviePredicate = ActivePrimaryVideoExistsSql("r.MovieId");
        var countParts = new List<string>(active.Count);
        var pageParts = new List<string>(active.Count);
        foreach (var (type, cfg) in active) {
            string entityCond = string.IsNullOrWhiteSpace(cfg.EntityCondition) ? "" : $" AND {cfg.EntityCondition}";
            string? favType = CanonicalFavoriteType(type);
            string favExpr = (hasEntityFavorites && favType is not null)
                ? $"EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='{favType}' AND f.EntityId=e.Id)"
                : "0";
            string favCond = (favoriteOnly && favType is not null)
                ? $" AND EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='{favType}' AND f.EntityId=e.Id)"
                : "";
            if (libraryId.HasValue) {
                countParts.Add($"""
                    SELECT COUNT(*) FROM {cfg.Table} e
                     WHERE ($search='' OR e.Name LIKE $like ESCAPE '\'){entityCond}{favCond}
                       AND EXISTS(SELECT 1 FROM {cfg.Relation} r JOIN lib_movies lm ON lm.MovieId=r.MovieId WHERE r.{cfg.Key}=e.Id)
                    """);
                pageParts.Add($"""
                    SELECT '{type}' AS EntityType, e.Id, e.Name, COUNT(DISTINCT r.MovieId) AS MovieCount, {favExpr} AS IsFavorite
                      FROM {cfg.Table} e
                      JOIN {cfg.Relation} r ON r.{cfg.Key}=e.Id
                      JOIN lib_movies lm ON lm.MovieId=r.MovieId
                     WHERE ($search='' OR e.Name LIKE $like ESCAPE '\'){entityCond}{favCond}
                     GROUP BY e.Id
                    """);
            } else {
                countParts.Add($"SELECT COUNT(*) FROM {cfg.Table} e WHERE ($search='' OR e.Name LIKE $like ESCAPE '\\'){entityCond}{favCond}");
                pageParts.Add($"""
                    SELECT '{type}' AS EntityType, e.Id, e.Name, COUNT(DISTINCT CASE WHEN {activeMoviePredicate} THEN r.MovieId END) AS MovieCount, {favExpr} AS IsFavorite
                      FROM {cfg.Table} e LEFT JOIN {cfg.Relation} r ON r.{cfg.Key}=e.Id
                     WHERE ($search='' OR e.Name LIKE $like ESCAPE '\'){entityCond}{favCond}
                     GROUP BY e.Id
                    """);
            }
        }
        string withPrefix = libraryId.HasValue ? "WITH lib_movies AS (SELECT DISTINCT MovieId FROM MediaFiles WHERE LibraryId=$library AND IsPrimary=1 AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing') " : "";
        long total;
        await using (var countCmd = connection.CreateCommand()) {
            countCmd.CommandText = $"{withPrefix}SELECT {string.Join(" + ", countParts.Select(part => $"({part})"))}";
            countCmd.Parameters.AddWithValueSafe("$search", trimmed);
            countCmd.Parameters.AddWithValueSafe("$like", like);
            if (libraryId.HasValue) countCmd.Parameters.AddWithValueSafe("$library", libraryId.Value);
            total = Convert.ToInt64(await countCmd.ExecuteScalarAsync() ?? 0L);
        }
        if (total == 0) return new([], 0, limit, offset);
        await using var pageCmd = connection.CreateCommand();
        pageCmd.CommandText = $"{withPrefix}SELECT EntityType, Id, Name, MovieCount, IsFavorite FROM ({string.Join(" UNION ALL ", pageParts)}) ORDER BY {orderBy} LIMIT $limit OFFSET $offset";
        pageCmd.Parameters.AddWithValueSafe("$search", trimmed);
        pageCmd.Parameters.AddWithValueSafe("$like", like);
        pageCmd.Parameters.AddWithValueSafe("$limit", limit);
        pageCmd.Parameters.AddWithValueSafe("$offset", offset);
        if (libraryId.HasValue) pageCmd.Parameters.AddWithValueSafe("$library", libraryId.Value);
        var items = new List<TypedEntityCardDto>(Math.Min(limit, (int)Math.Min(total, int.MaxValue)));
        await using var reader = await pageCmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            string type = reader.GetString(0);
            long id = reader.GetInt64(1);
            items.Add(new(type, id, reader.GetString(2), reader.GetInt64(3), type == "actors" ? $"{bridgeUrl}/api/actors/{id}/image?variant=thumbnail" : null, reader.GetInt64(4) == 1));
        }
        return new(items, total, limit, offset);
    }

    public static async Task<MediaPageDto> ReadEntityMoviesAsync(string databasePath, string bridgeUrl,
        string entityType, long entityId, int limit, int offset)
    {
        EntityConfig? config = EntityConfig.For(entityType, bridgeUrl);
        if (config is null) throw new ArgumentException($"Unsupported entity type: {entityType}", nameof(entityType));
        await using (var connection = await OpenAsync(databasePath))
            if (!await TableExistsAsync(connection, config.Table) || !await TableExistsAsync(connection, config.Relation))
                return new([], 0, limit, offset);
        string extra = string.IsNullOrWhiteSpace(config.EntityCondition) ? "" : $" AND EXISTS(SELECT 1 FROM {config.Table} e WHERE e.Id=er.{config.Key} AND {config.EntityCondition})";
        return await ReadFilteredCardsAsync(databasePath, bridgeUrl,
            $"EXISTS(SELECT 1 FROM {config.Relation} er WHERE er.MovieId=m.Id AND er.{config.Key}=$entity{extra})",
            [("$entity", entityId)], "m.ImportedAt DESC,m.Id DESC", limit, offset, splitPageQuery: true);
    }

    public static async Task<MediaPageDto> ReadCollectionAsync(string databasePath, string bridgeUrl,
        string kind, int limit, int offset)
    {
        string condition = kind.Equals("favorites", StringComparison.OrdinalIgnoreCase) ? "s.HasUserRating=1 AND s.UserRating>=1 AND s.UserRating<=5" : "s.PlayCount>0";
        condition = $"({condition}) AND {ActivePrimaryVideoExistsSql("m.Id")}";
        string order = kind.Equals("favorites", StringComparison.OrdinalIgnoreCase) ? "s.UpdatedAt DESC,m.Id DESC" : "s.LastPlayedAt DESC,m.Id DESC";
        return await ReadFilteredCardsAsync(databasePath, bridgeUrl, condition, [], order, limit, offset, splitPageQuery: true);
    }

    public static async Task<MediaPageDto> ReadVideosPageAsync(string databasePath, string bridgeUrl, string search, string sort, int limit, int offset)
    {
        string query = search.Trim();
        string condition = $"($search='' OR m.Code LIKE $like ESCAPE '\\' OR m.Title LIKE $like ESCAPE '\\') AND {ActivePrimaryVideoExistsSql("m.Id")}";
        var parameters = new List<(string, object)> { ("$search", query), ("$like", $"%{EscapeLike(query)}%") };
        string order = MovieSortOrderSql(sort, newestById: true);
        return await ReadFilteredCardsAsync(databasePath, bridgeUrl, condition, parameters, order, limit, offset, !IsFileSizeSort(sort), splitPageQuery: true);
    }

    public static async Task<MediaPageDto> AdvancedSearchAsync(string databasePath, string bridgeUrl,
        string query, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? seriesId, bool? favorite, bool? watched, double ratingMin, string ratingFilter, string metadata,
        string fileStatus, string metadataStatus, long? libraryId, string sort, int limit, int offset, long? genreId = null, long? studioId = null, CancellationToken token = default, string imageStatus = "all", int? recentDays = null, int? playedWithinDays = null,
        bool collapseFolders = false)
    {
        using IDisposable totalDiagnostics = PerformanceDiagnosticsRuntime.Service?.Enabled == true
            ? PerformanceDiagnosticsRuntime.BeginSpan("Database", "MovieWall.AdvancedSearch", "DATABASE_TOTAL", limit,
                new Dictionary<string, object?> { ["limit"] = limit, ["offset"] = offset, ["pagination"] = "offset", ["countQuery"] = true })
            : PerformanceDiagnosticsRuntime.BeginSpan("Database", "MovieWall.AdvancedSearch", "DATABASE_TOTAL");
        AdvancedSearchPlan plan = await BuildAdvancedSearchPlanAsync(databasePath, query, actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite, watched,
            ratingMin, ratingFilter, metadata, fileStatus, metadataStatus, libraryId, sort, genreId, studioId, imageStatus: imageStatus, recentDays: recentDays, playedWithinDays: playedWithinDays);
        if (collapseFolders) {
            await using var connection = await OpenAsync(databasePath);
            if (await HasFolderLibrariesInScopeAsync(connection, databasePath, libraryId))
                return await ReadCollapsedAdvancedSearchAsync(connection, databasePath, bridgeUrl, plan, sort, limit, offset, token);
        }
        return await ReadFilteredCardsAsync(databasePath, bridgeUrl, plan.Condition, plan.Parameters, plan.OrderBy, limit, offset, plan.FilePresenceFirst, true, token);
    }

    private static async Task<bool> HasFolderLibrariesInScopeAsync(SqliteConnection connection, string databasePath, long? libraryId)
    {
        bool hasFolderColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        string folderPredicate = hasFolderColumn
            ? "(LibraryType='Folder' OR (LibraryType='Local' AND COALESCE(IsFolder,0)=1))"
            : "LibraryType='Folder'";
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = libraryId.HasValue
            ? $"SELECT COUNT(*) FROM Libraries WHERE Id=$id AND {folderPredicate}"
            : $"SELECT COUNT(*) FROM Libraries WHERE {folderPredicate}";
        if (libraryId.HasValue) cmd.Parameters.AddWithValueSafe("$id", libraryId.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private static async Task<string> BuildCollapsedSearchCteSqlAsync(
        SqliteConnection connection,
        string databasePath,
        AdvancedSearchPlan plan,
        bool includeFileCounts,
        string? extraBaseCondition = null)
    {
        bool hasFolderColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        bool hasGeneratedCover = await TableExistsCachedAsync(connection, databasePath, "GeneratedCoverInfo");
        bool hasCustomFolderCovers = await TableExistsCachedAsync(connection, databasePath, "FolderCollectionCovers");
        string customCoverOrder = hasCustomFolderCovers
            ? "CASE WHEN b2.MovieId = (SELECT fcc.CoverMovieId FROM FolderCollectionCovers fcc WHERE fcc.LibraryId = b2.LibraryId AND fcc.FolderKey = lower(b2.TopFolder) LIMIT 1) THEN 0 ELSE 1 END ASC, "
            : "";
        string folderLibExpr = hasFolderColumn
            ? "(l.LibraryType='Folder' OR (l.LibraryType='Local' AND COALESCE(l.IsFolder,0)=1))"
            : "l.LibraryType='Folder'";
        string isFolderItemExpr = $"CASE WHEN l.Id IS NOT NULL AND {folderLibExpr} AND instr(COALESCE(f.FolderRelativePath,''), '/') > 0 THEN 1 ELSE 0 END";
        string topFolderExpr = $"CASE WHEN l.Id IS NOT NULL AND {folderLibExpr} AND instr(COALESCE(f.FolderRelativePath,''), '/') > 0 THEN substr(f.FolderRelativePath, 1, instr(f.FolderRelativePath, '/') - 1) ELSE '' END";
        string subFolderExpr = $"CASE WHEN l.Id IS NOT NULL AND {folderLibExpr} AND instr(COALESCE(f.FolderRelativePath,''), '/') > 0 AND instr(substr(f.FolderRelativePath, instr(f.FolderRelativePath, '/') + 1), '/') > 0 THEN substr(substr(f.FolderRelativePath, instr(f.FolderRelativePath, '/') + 1), 1, instr(substr(f.FolderRelativePath, instr(f.FolderRelativePath, '/') + 1), '/') - 1) ELSE '' END";
        const string validCoverImageSql = "EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND trim(COALESCE(i.FilePath,''))<>'' AND COALESCE(i.ValidationStatus,'') NOT IN ('Missing','Corrupt','Invalid') AND i.ImageType<>'GIF')";
        string hasCoverExpr = hasGeneratedCover
            ? $"CASE WHEN ({validCoverImageSql} OR EXISTS(SELECT 1 FROM GeneratedCoverInfo g WHERE g.MovieId=m.Id AND trim(COALESCE(g.GeneratedCoverPath,''))<>'')) THEN 1 ELSE 0 END"
            : $"CASE WHEN {validCoverImageSql} THEN 1 ELSE 0 END";
        string sizeExpr = includeFileCounts
            ? "COALESCE((SELECT SUM(sf.FileSize) FROM MediaFiles sf WHERE sf.MovieId=m.Id AND sf.MediaType='Video' AND sf.ExistsState<>'Missing' AND sf.FileSize>0), 0)"
            : "COALESCE(f.FileSize, 0)";
        string fileCountExpr = includeFileCounts
            ? "(SELECT COUNT(*) FROM MediaFiles sf WHERE sf.MovieId=m.Id AND sf.MediaType='Video' AND sf.ExistsState<>'Missing')"
            : "1";
        string baseWhere = string.IsNullOrWhiteSpace(extraBaseCondition)
            ? plan.Condition
            : $"({plan.Condition}) AND ({extraBaseCondition})";
        return $"""
            WITH base AS (
                SELECT m.Id AS MovieId,
                       f.LibraryId AS LibraryId,
                       COALESCE(l.Name, '') AS LibraryName,
                       {isFolderItemExpr} AS IsFolderItem,
                       {topFolderExpr} AS TopFolder,
                       {subFolderExpr} AS SubFolder,
                       COALESCE(m.Code, '') AS MovieCode,
                       COALESCE(m.Title, '') AS MovieTitle,
                       COALESCE(m.ReleaseDate, '') AS ReleaseDate,
                       COALESCE(m.ImportedAt, m.CreatedAt, '') AS ImportedAt,
                       COALESCE(s.LastPlayedAt, '') AS LastPlayedAt,
                       COALESCE(s.UserRating, 0) AS UserRating,
                       CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END AS HasUserRating,
                       {sizeExpr} AS MovieSize,
                       {fileCountExpr} AS MovieFileCount,
                       CASE WHEN COALESCE(f.ExistsState,'')<>'Missing' THEN 0 ELSE 1 END AS MissingOrder,
                       {hasCoverExpr} AS HasCover
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                  LEFT JOIN UserMovieState s ON s.MovieId=m.Id
                 WHERE {baseWhere}
                 GROUP BY m.Id
            ),
            grouped AS (
                SELECT 0 AS IsFolderCollection,
                       MovieId AS RepresentativeMovieId,
                       LibraryId AS FolderLibraryId,
                       LibraryName AS FolderLibraryName,
                       '' AS FolderPath,
                       1 AS ItemCount,
                       0 AS SubfolderCount,
                       MovieSize AS TotalBytes,
                       MovieFileCount AS TotalFileCount,
                       MovieCode AS SortCode,
                       MovieTitle AS SortTitle,
                       ImportedAt AS SortImportedAt,
                       ReleaseDate AS SortReleaseDate,
                       LastPlayedAt AS SortLastPlayedAt,
                       UserRating AS SortRating,
                       HasUserRating AS SortHasRating,
                       MissingOrder AS MissingOrder,
                       MovieId AS SortTieId
                  FROM base
                 WHERE IsFolderItem = 0
                UNION ALL
                SELECT 1 AS IsFolderCollection,
                       (SELECT b2.MovieId
                          FROM base b2
                         WHERE b2.IsFolderItem = 1
                           AND b2.LibraryId = base.LibraryId
                           AND lower(b2.TopFolder) = lower(base.TopFolder)
                         ORDER BY {customCoverOrder}b2.HasCover DESC, b2.MissingOrder ASC, b2.ImportedAt DESC, b2.MovieId ASC
                         LIMIT 1) AS RepresentativeMovieId,
                       LibraryId AS FolderLibraryId,
                       MIN(LibraryName) AS FolderLibraryName,
                       MIN(TopFolder) AS FolderPath,
                       COUNT(*) AS ItemCount,
                       COUNT(DISTINCT CASE WHEN SubFolder <> '' THEN lower(SubFolder) END) AS SubfolderCount,
                       COALESCE(SUM(MovieSize), 0) AS TotalBytes,
                       COUNT(*) AS TotalFileCount,
                       MIN(TopFolder) AS SortCode,
                       MIN(TopFolder) AS SortTitle,
                       MAX(ImportedAt) AS SortImportedAt,
                       MAX(ReleaseDate) AS SortReleaseDate,
                       MAX(LastPlayedAt) AS SortLastPlayedAt,
                       MAX(CASE WHEN HasUserRating = 1 THEN UserRating ELSE 0 END) AS SortRating,
                       MAX(HasUserRating) AS SortHasRating,
                       MIN(MissingOrder) AS MissingOrder,
                       MIN(MovieId) AS SortTieId
                  FROM base
                 WHERE IsFolderItem = 1
                 GROUP BY LibraryId, lower(TopFolder)
            )
            """;
    }

    private static string CollapsedSortOrderSql(string? sort, bool filePresenceFirst)
    {
        string rawSort = (sort ?? "newest").ToLowerInvariant();
        string sortKey = rawSort.Split(':', 2)[0];
        bool ascending = rawSort.EndsWith(":asc", StringComparison.Ordinal)
            || (!rawSort.EndsWith(":desc", StringComparison.Ordinal) && sortKey is "code" or "title" or "oldest");
        string direction = ascending ? "ASC" : "DESC";
        string presence = filePresenceFirst ? "MissingOrder ASC," : string.Empty;
        return sortKey switch {
            "code" => $"{presence}SortCode COLLATE NOCASE {direction}, SortTieId {direction}",
            "title" => $"{presence}SortTitle COLLATE NOCASE {direction}, SortTieId {direction}",
            "rating" => $"{presence}SortRating {direction}, SortTieId {direction}",
            "release" => $"{presence}SortReleaseDate {direction}, SortTieId {direction}",
            "size" => $"CASE WHEN TotalBytes > 0 THEN 0 ELSE 1 END ASC, TotalBytes {direction}, SortTieId {direction}",
            "files" or "filecount" => $"{presence}TotalFileCount {direction}, SortTieId {direction}",
            "played" => $"{presence}SortLastPlayedAt {direction}, SortTieId {direction}",
            _ => $"{presence}SortImportedAt {direction}, SortTieId {direction}"
        };
    }

    private sealed record CollapsedRowMeta(
        bool IsFolderCollection,
        long RepresentativeMovieId,
        long? FolderLibraryId,
        string FolderLibraryName,
        string FolderPath,
        long ItemCount,
        long SubfolderCount,
        long TotalBytes,
        string ImportedAt,
        double Rating,
        bool HasRating);

    private static async Task<MediaPageDto> ReadCollapsedAdvancedSearchAsync(
        SqliteConnection connection,
        string databasePath,
        string bridgeUrl,
        AdvancedSearchPlan plan,
        string sort,
        int limit,
        int offset,
        CancellationToken token)
    {
        bool needFileCounts = string.Equals(sort?.Split(':', 2)[0], "files", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sort?.Split(':', 2)[0], "filecount", StringComparison.OrdinalIgnoreCase)
            || IsFileSizeSort(sort);
        string cteSql = await BuildCollapsedSearchCteSqlAsync(connection, databasePath, plan, needFileCounts);

        long total;
        await using (var countCmd = connection.CreateCommand()) {
            countCmd.CommandText = $"{cteSql} SELECT COUNT(*) FROM grouped";
            foreach ((string name, object value) in plan.Parameters) countCmd.Parameters.AddWithValueSafe(name, value);
            total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(token) ?? 0L);
        }
        if (total <= 0) return new([], 0, limit, offset);

        string orderBy = CollapsedSortOrderSql(sort, plan.FilePresenceFirst);
        var rows = new List<CollapsedRowMeta>(Math.Max(0, limit));
        await using (var pageCmd = connection.CreateCommand()) {
            pageCmd.CommandText = $"""
                {cteSql}
                SELECT IsFolderCollection, RepresentativeMovieId, FolderLibraryId, FolderLibraryName,
                       FolderPath, ItemCount, SubfolderCount, TotalBytes, SortImportedAt, SortRating, SortHasRating
                  FROM grouped
                 ORDER BY {orderBy}
                 LIMIT $limit OFFSET $offset
                """;
            foreach ((string name, object value) in plan.Parameters) pageCmd.Parameters.AddWithValueSafe(name, value);
            pageCmd.Parameters.AddWithValueSafe("$limit", limit);
            pageCmd.Parameters.AddWithValueSafe("$offset", offset);
            await using var reader = await pageCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                rows.Add(new(
                    reader.GetInt64(0) == 1,
                    reader.GetInt64(1),
                    NullableLong(reader, 2),
                    Text(reader, 3) ?? string.Empty,
                    Text(reader, 4) ?? string.Empty,
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    Text(reader, 8) ?? string.Empty,
                    reader.IsDBNull(9) ? 0 : reader.GetDouble(9),
                    reader.GetInt64(10) == 1));
            }
        }
        if (rows.Count == 0) return new([], total, limit, offset);

        IReadOnlyList<MediaCardDto> fetched = await ReadCardsByIdsCoreAsync(connection, databasePath, bridgeUrl, rows.Select(row => row.RepresentativeMovieId));
        var cardMap = fetched.ToDictionary(card => card.DataId);
        var items = new List<MediaCardDto>(rows.Count);
        foreach (CollapsedRowMeta row in rows) {
            if (!cardMap.TryGetValue(row.RepresentativeMovieId, out MediaCardDto? card)) continue;
            if (!row.IsFolderCollection) {
                items.Add(card);
                continue;
            }
            string folderTitle = string.IsNullOrWhiteSpace(row.FolderPath) ? card.Title : row.FolderPath;
            items.Add(card with {
                Code = folderTitle,
                Title = folderTitle,
                ImportedAt = !string.IsNullOrWhiteSpace(row.ImportedAt) ? row.ImportedAt : card.ImportedAt,
                Grade = row.HasRating ? row.Rating : 0,
                Favorite = row.HasRating && row.Rating >= 1,
                FileCount = row.ItemCount,
                SegmentCount = 0,
                IsFolderCollection = true,
                FolderLibraryId = row.FolderLibraryId,
                FolderPath = row.FolderPath,
                FolderLibraryName = string.IsNullOrWhiteSpace(row.FolderLibraryName) ? null : row.FolderLibraryName,
                FolderItemCount = row.ItemCount,
                FolderSubfolderCount = row.SubfolderCount,
                FolderTotalBytes = row.TotalBytes,
            });
        }
        return new(items, total, limit, offset);
    }

    public static async Task<long> ReadDeleteWallCountAsync(string databasePath, FilteredMovieSyncCommand filters, IReadOnlyList<long> excluded, CancellationToken token)
    {
        if(excluded.Count>10000) throw new ArgumentException("删除统计目标过多。");
        await using var db=await OpenAsync(databasePath);
        var plan=await BuildAdvancedSearchPlanAsync(databasePath,filters.Query??"",filters.ActorId,filters.TagId,filters.DirectorId,filters.MovieTagId,filters.CustomTagId,filters.SeriesId,filters.Favorite,filters.Watched,
            filters.RatingMin??0,filters.RatingFilter??"all",filters.Metadata??"all",filters.FileStatus??"all",filters.MetadataStatus??"all",filters.LibraryId,filters.Sort??"newest",filters.GenreId,filters.StudioId,existingConnection:db,imageStatus:filters.ImageStatus??"all",recentDays:filters.RecentDays,playedWithinDays:filters.PlayedWithinDays);
        if (filters.CollapseFolders && await HasFolderLibrariesInScopeAsync(db, databasePath, filters.LibraryId)) {
            string cteSql = await BuildCollapsedSearchCteSqlAsync(db, databasePath, plan, false, "m.Id NOT IN (SELECT value FROM json_each($deleteExcluded))");
            await using var collapsedCmd = db.CreateCommand();
            collapsedCmd.CommandText = $"{cteSql} SELECT COUNT(*) FROM grouped";
            foreach(var parameter in plan.Parameters) collapsedCmd.Parameters.AddWithValueSafe(parameter.Name,parameter.Value);
            collapsedCmd.Parameters.AddWithValueSafe("$deleteExcluded",System.Text.Json.JsonSerializer.Serialize(excluded));
            return Convert.ToInt64(await collapsedCmd.ExecuteScalarAsync(token));
        }
        await using var q=db.CreateCommand();
        q.CommandText=$"SELECT COUNT(DISTINCT m.Id) FROM Movies m LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' LEFT JOIN UserMovieState s ON s.MovieId=m.Id WHERE ({plan.Condition}) AND m.Id NOT IN (SELECT value FROM json_each($deleteExcluded))";
        foreach(var parameter in plan.Parameters) q.Parameters.AddWithValueSafe(parameter.Name,parameter.Value);
        q.Parameters.AddWithValueSafe("$deleteExcluded",System.Text.Json.JsonSerializer.Serialize(excluded));
        return Convert.ToInt64(await q.ExecuteScalarAsync(token));
    }

    public static async Task<IReadOnlyList<MediaCardDto>> ReadCardsByIdsAsync(string databasePath, string bridgeUrl, IEnumerable<long> movieIds)
    {
        await using var connection = await OpenAsync(databasePath);
        return await ReadCardsByIdsCoreAsync(connection, databasePath, bridgeUrl, movieIds);
    }

    private static async Task<IReadOnlyList<MediaCardDto>> ReadCardsByIdsCoreAsync(SqliteConnection connection, string databasePath, string bridgeUrl, IEnumerable<long> movieIds)
    {
        long[] ids = movieIds.Where(id => id > 0).Distinct().Take(96).ToArray();
        if (ids.Length == 0) return Array.Empty<MediaCardDto>();
        var parameters = ids.Select((id, index) => ($"$id{index}", (object)id)).ToList();
        string condition = $"m.Id IN ({string.Join(',', parameters.Select(parameter => parameter.Item1))})";
        MediaPageDto page = await ReadFilteredCardsAsync(databasePath, bridgeUrl, condition, parameters, "m.Id", ids.Length, 0, filePresenceFirst: false, existingConnection: connection, knownTotal: ids.Length);
        return page.Items;
    }

    public static async Task<IReadOnlyList<long>> ReadAdvancedSearchMovieIdsAsync(string databasePath,
        string query, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? seriesId, bool? favorite, bool? watched, double ratingMin, string ratingFilter, string metadata,
        string fileStatus, string metadataStatus, long? libraryId, string sort, long? genreId = null, long? studioId = null, string imageStatus = "all", int? recentDays = null, int? playedWithinDays = null, CancellationToken token = default)
    {
        AdvancedSearchPlan plan = await BuildAdvancedSearchPlanAsync(databasePath, query, actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite, watched,
            ratingMin, ratingFilter, metadata, fileStatus, metadataStatus, libraryId, sort, genreId, studioId, imageStatus: imageStatus, recentDays: recentDays, playedWithinDays: playedWithinDays);
        await using var connection = await OpenAsync(databasePath);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT DISTINCT m.Id
              FROM Movies m
              LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              LEFT JOIN UserMovieState s ON s.MovieId=m.Id
             WHERE {plan.Condition}
             ORDER BY {FilePresenceOrderPrefix(plan.FilePresenceFirst)}{plan.OrderBy}
            """;
        foreach ((string name, object value) in plan.Parameters) command.Parameters.AddWithValueSafe(name, value);
        var ids = new List<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public static async Task<RandomMovieDto> ReadRandomMovieAsync(string databasePath, string bridgeUrl,
        string query, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? seriesId, bool? favorite, bool? watched, double ratingMin, string ratingFilter, string metadata,
        string fileStatus, string metadataStatus, long? libraryId, string sort, int limit = 24, long? genreId = null, long? studioId = null, string imageStatus = "all", int? recentDays = null, int? playedWithinDays = null)
    {
        int safeLimit = Math.Clamp(limit, 1, 96);
        await using var connection = await OpenAsync(databasePath);
        AdvancedSearchPlan plan = await BuildAdvancedSearchPlanAsync(databasePath, query, actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite, watched,
            ratingMin, ratingFilter, metadata, fileStatus, metadataStatus, libraryId, sort, genreId, studioId, existingConnection: connection, imageStatus: imageStatus, recentDays: recentDays, playedWithinDays: playedWithinDays);
        bool needsMediaJoin = plan.FilePresenceFirst || ReferencesAlias(plan.Condition, "f");
        bool needsStateJoin = ReferencesAlias(plan.Condition, "s");
        string fromClause = "FROM Movies m"
            + (needsMediaJoin ? " LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'" : "")
            + (needsStateJoin ? " LEFT JOIN UserMovieState s ON s.MovieId=m.Id" : "");
        var presentIds = new List<long>();
        var missingIds = new List<long>();
        await using (var cmd = connection.CreateCommand()) {
            cmd.CommandText = plan.FilePresenceFirst
                ? $"SELECT m.Id, MIN(CASE WHEN COALESCE(f.ExistsState,'')<>'Missing' THEN 0 ELSE 1 END) {fromClause} WHERE {plan.Condition} GROUP BY m.Id"
                : $"SELECT {(needsMediaJoin ? "DISTINCT " : "")}m.Id {fromClause} WHERE {plan.Condition}";
            foreach ((string name, object value) in plan.Parameters) cmd.Parameters.AddWithValueSafe(name, value);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                long id = reader.GetInt64(0);
                if (plan.FilePresenceFirst && reader.GetInt64(1) != 0) missingIds.Add(id);
                else presentIds.Add(id);
            }
        }
        long total = (long)presentIds.Count + missingIds.Count;
        if (total <= 0) return new(null, Array.Empty<MediaCardDto>(), 0, safeLimit);

        static void SampleInPlace(List<long> list, int count, List<long> target) {
            int n = list.Count;
            int take = Math.Min(count, n);
            for (int i = 0; i < take; i++) {
                int j = Random.Shared.Next(i, n);
                (list[i], list[j]) = (list[j], list[i]);
                target.Add(list[i]);
            }
        }
        var chosen = new List<long>(Math.Min(safeLimit, (int)Math.Min(total, int.MaxValue)));
        SampleInPlace(presentIds, safeLimit, chosen);
        if (chosen.Count < safeLimit && missingIds.Count > 0)
            SampleInPlace(missingIds, safeLimit - chosen.Count, chosen);

        IReadOnlyList<MediaCardDto> fetched = await ReadCardsByIdsCoreAsync(connection, databasePath, bridgeUrl, chosen);
        var byId = fetched.ToDictionary(c => c.DataId);
        var ordered = new List<MediaCardDto>(chosen.Count);
        foreach (long id in chosen) if (byId.TryGetValue(id, out MediaCardDto? card)) ordered.Add(card);
        return new(ordered.FirstOrDefault(), ordered, total, safeLimit);
    }

    private static string ActivePrimaryVideoExistsSql(string movieIdExpr) =>
        $"EXISTS(SELECT 1 FROM MediaFiles pf WHERE pf.MovieId={movieIdExpr} AND pf.MediaType='Video' AND COALESCE(pf.ExistsState,'')<>'Missing')";

    internal static async Task<AdvancedSearchPlan> BuildAdvancedSearchPlanAsync(string databasePath,
        string query, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? seriesId, bool? favorite, bool? watched, double ratingMin, string ratingFilter, string metadata,
        string fileStatus, string metadataStatus, long? libraryId, string sort, long? genreId = null, long? studioId = null,
        SqliteConnection? existingConnection = null, string imageStatus = "all", int? recentDays = null, int? playedWithinDays = null)
    {
        var conditions = new List<string>(); var parameters = new List<(string,object)>();
        var parsed = SearchQueryParser.Parse(query);
        favorite ??= parsed.Favorite;
        watched ??= parsed.Watched;
        bool hasDirectors = await TableExistsCachedAsync(databasePath, "Directors") && await TableExistsCachedAsync(databasePath, "MovieDirectors");
        bool hasNfoDocuments = await TableExistsCachedAsync(databasePath, "NfoDocuments");
        int index = 0;
        if (parsed.Keywords.Count > 0) {
            SqliteConnection? owned = existingConnection is null ? await OpenAsync(databasePath) : null;
            try {
                SqliteConnection lookupConnection = existingConnection ?? owned!;
                foreach (string keyword in parsed.Keywords)
                    index = await AddKeywordConditionAsync(lookupConnection, conditions, parameters, keyword, hasDirectors, hasNfoDocuments, index);
            } finally {
                if (owned is not null) await owned.DisposeAsync();
            }
        }
        foreach (TextSearchCondition group in parsed.Codes)
            AddCodeGroupCondition(conditions, parameters, group, ref index);
        foreach (TextSearchCondition group in parsed.Titles)
            AddTextGroupCondition(conditions, parameters, group, ["m.Title", "m.OriginalTitle"], ref index);
        foreach (TextSearchCondition group in parsed.Intros)
            AddTextGroupCondition(conditions, parameters, group, ["m.Description"], ref index);
        foreach (TextSearchCondition group in parsed.Actors)
            AddEntityNameGroupCondition(conditions, parameters, "MovieActors", "Actors", "ActorId", group, ref index);
        if (hasDirectors)
            foreach (TextSearchCondition group in parsed.Directors)
                AddEntityNameGroupCondition(conditions, parameters, "MovieDirectors", "Directors", "DirectorId", group, ref index);
        else if (parsed.Directors.Count > 0)
            conditions.Add("0=1");
        foreach (TextSearchCondition group in parsed.Tags)
            AddEntityNameGroupCondition(conditions, parameters, "MovieTags", "Tags", "TagId", group, ref index, NotStatusBadgeTagCondition("t"));
        foreach (TextSearchCondition group in parsed.CustomTags)
            AddEntityNameGroupCondition(conditions, parameters, "MovieTags", "Tags", "TagId", group, ref index, NotStatusBadgeTagCondition("t"));
        foreach (TextSearchCondition group in parsed.Series)
            AddEntityNameGroupCondition(conditions, parameters, "MovieSeries", "Series", "SeriesId", group, ref index);
        foreach (TextSearchCondition group in parsed.Studios)
            AddEntityNameGroupCondition(conditions, parameters, "MovieStudios", "Studios", "StudioId", group, ref index);
        foreach (TextSearchCondition group in parsed.Libraries)
            AddLibraryNameGroupCondition(conditions, parameters, group, ref index);
        if (actorId.HasValue) { conditions.Add("m.Id IN (SELECT MovieId FROM MovieActors WHERE ActorId=$actor)"); parameters.Add(("$actor", actorId.Value)); }
        if (hasDirectors && directorId.HasValue) { conditions.Add("m.Id IN (SELECT MovieId FROM MovieDirectors WHERE DirectorId=$director)"); parameters.Add(("$director", directorId.Value)); }
        else if (!hasDirectors && directorId.HasValue) conditions.Add("0=1");
        if (tagId.HasValue) customTagId ??= tagId;
        if (customTagId.HasValue) { conditions.Add($"EXISTS(SELECT 1 FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=m.Id AND mt.TagId=$customTag AND {NotStatusBadgeTagCondition("t")})"); parameters.Add(("$customTag", customTagId.Value)); }
        if (movieTagId.HasValue) { conditions.Add($"EXISTS(SELECT 1 FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=m.Id AND mt.TagId=$movieTag AND {NotStatusBadgeTagCondition("t")})"); parameters.Add(("$movieTag", movieTagId.Value)); }
        if (genreId.HasValue) { conditions.Add("m.Id IN (SELECT MovieId FROM MovieGenres WHERE GenreId=$genre)"); parameters.Add(("$genre", genreId.Value)); }
        if (seriesId.HasValue) { conditions.Add("m.Id IN (SELECT MovieId FROM MovieSeries WHERE SeriesId=$series)"); parameters.Add(("$series", seriesId.Value)); }
        if (studioId.HasValue) { conditions.Add("m.Id IN (SELECT MovieId FROM MovieStudios WHERE StudioId=$studio)"); parameters.Add(("$studio", studioId.Value)); }
        if (favorite.HasValue) conditions.Add(favorite.Value
            ? "(s.HasUserRating=1 AND s.UserRating>=1 AND s.UserRating<=5)"
            : "NOT (COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5)");
        if (watched.HasValue) conditions.Add(watched.Value ? "s.PlayCount>0" : "COALESCE(s.PlayCount,0)=0");
        AddRatingCondition(conditions, parameters, parsed.Rating, parsed.Unrated, ratingFilter, ratingMin);
        AddYearCondition(conditions, parameters, parsed.Year);
        AddYearCondition(conditions, parameters, parsed.YearMax, "$yearMax");
        if (parsed.DurationMinutes is { } dur) {
            conditions.Add($"CASE WHEN COALESCE(m.DurationSeconds,0) > 0 THEN m.DurationSeconds ELSE COALESCE((SELECT MAX(mf.DurationSeconds) FROM MediaFiles mf WHERE mf.MovieId=m.Id),0) END {ComparisonSql(dur.Comparison)} $durationSec");
            parameters.Add(("$durationSec", (int)Math.Round(dur.Value * 60d)));
        }
        if (parsed.MissingActors) conditions.Add("NOT EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=m.Id)");
        string effectiveMetadata = string.Equals(metadata, "all", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(parsed.MetadataStatusHint)
            ? parsed.MetadataStatusHint
            : metadata;
        if (effectiveMetadata == "complete") conditions.Add("m.IsScraped=1"); else if (effectiveMetadata == "missing") conditions.Add("m.IsScraped=0");
        await AddMetadataStatusConditionAsync(databasePath, existingConnection, conditions, metadataStatus, hasDirectors, hasNfoDocuments);
        string normalizedImageStatus = (imageStatus ?? "all").Trim().ToLowerInvariant();
        if (normalizedImageStatus == "all" && !string.IsNullOrWhiteSpace(parsed.ImageStatusHint))
            normalizedImageStatus = parsed.ImageStatusHint;
        if (normalizedImageStatus == "missing-screenshot") {
            conditions.Add($"NOT ({MetadataHealthDefinition.ImagePhysical("m", "Screenshot")})");
        } else if (normalizedImageStatus == "missing-cover") {
            conditions.Add(MissingCoverSql());
        } else if (normalizedImageStatus == "missing-fanart") {
            conditions.Add(MissingFanartSql());
        } else if (normalizedImageStatus is "missing" or "normal") {
            bool hasFolderColumn;
            if (existingConnection is not null) {
                hasFolderColumn = await HasColumnCachedAsync(existingConnection, databasePath, "Libraries", "IsFolder");
            } else {
                await using var colConn = await OpenAsync(databasePath);
                hasFolderColumn = await HasColumnCachedAsync(colConn, databasePath, "Libraries", "IsFolder");
            }
            string localOrFolderSql = MetadataHealthDefinition.LocalOrFolderOnlyMovie("m", hasFolderColumn);
            string localVisualOkSql = MetadataHealthDefinition.LocalVisualPhysical("m");
            if (normalizedImageStatus == "missing")
                conditions.Add($"CASE WHEN {localOrFolderSql} THEN NOT ({localVisualOkSql}) ELSE ({MissingCoverSql()} OR {MissingFanartSql()}) END");
            else
                conditions.Add($"CASE WHEN {localOrFolderSql} THEN ({localVisualOkSql}) ELSE ({MetadataHealthDefinition.ImagePhysical("m", "Poster")} AND {MetadataHealthDefinition.CoverBackgroundPhysical("m")}) END");
        }
        if (recentDays is > 0) {
            int clampedDays = Math.Clamp(recentDays.Value, 1, 3650);
            conditions.Add("datetime(COALESCE(NULLIF(m.ImportedAt,''), m.CreatedAt)) >= $recentSince");
            parameters.Add(("$recentSince", DateTimeOffset.UtcNow.AddDays(-clampedDays).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        }
        if (playedWithinDays is > 0) {
            int clampedPlayedDays = Math.Clamp(playedWithinDays.Value, 1, 3650);
            conditions.Add("s.LastPlayedAt IS NOT NULL AND datetime(s.LastPlayedAt) >= $playedSince");
            parameters.Add(("$playedSince", DateTimeOffset.UtcNow.AddDays(-clampedPlayedDays).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        }
        bool useMediaSemiJoin = parsed.Keywords.Count == 0 && metadataStatus != "missing-media";
        if (useMediaSemiJoin) {
            if (fileStatus == "missing" && !libraryId.HasValue) {
                conditions.Add("NOT EXISTS(SELECT 1 FROM MediaFiles pf WHERE pf.MovieId=m.Id AND pf.IsPrimary=1 AND pf.MediaType='Video' AND COALESCE(pf.ExistsState,'')<>'Missing')");
            } else if (libraryId.HasValue) {
                // Use a non-correlated list subquery when filtering by libraryId so
                // SQLite drives from IX_MediaFiles_LibraryId once with a Bloom filter
                // instead of falling into an O(N*M) nested-loop EXISTS before ANALYZE.
                var pfPredicates = new List<string>(4) { "pf.LibraryId=$library", "pf.IsPrimary=1", "pf.MediaType='Video'" };
                if (fileStatus == "missing") pfPredicates.Add("pf.ExistsState='Missing'");
                else if (fileStatus != "include-missing") pfPredicates.Add("COALESCE(pf.ExistsState,'')<>'Missing'");
                parameters.Add(("$library", libraryId.Value));
                conditions.Add($"m.Id IN (SELECT pf.MovieId FROM MediaFiles pf WHERE {string.Join(" AND ", pfPredicates)})");
            } else {
                var pfPredicates = new List<string>(4) { "pf.MovieId=m.Id", "pf.IsPrimary=1", "pf.MediaType='Video'" };
                if (fileStatus == "missing") pfPredicates.Add("pf.ExistsState='Missing'");
                else if (fileStatus != "include-missing") pfPredicates.Add("COALESCE(pf.ExistsState,'')<>'Missing'");
                if (pfPredicates.Count > 3)
                    conditions.Add($"EXISTS(SELECT 1 FROM MediaFiles pf WHERE {string.Join(" AND ", pfPredicates)})");
            }
        } else {
            if (fileStatus == "missing")
                conditions.Add(libraryId.HasValue ? "f.ExistsState='Missing'" : "COALESCE(f.ExistsState,'Missing')='Missing'");
            else if (fileStatus != "include-missing" && metadataStatus != "missing-media")
                conditions.Add("COALESCE(f.ExistsState,'')<>'Missing'");
            if (libraryId.HasValue) { conditions.Add("f.LibraryId=$library"); parameters.Add(("$library", libraryId.Value)); }
        }
        string order = MovieSortOrderSql(sort);
        bool filePresenceFirst = fileStatus == "include-missing" && !IsFileSizeSort(sort);
        return new(conditions.Count == 0 ? "1=1" : string.Join(" AND ", conditions), parameters, order, filePresenceFirst);
    }

    private static string MovieSortOrderSql(string? sort, bool newestById = false)
    {
        string rawSort = (sort ?? "newest").ToLowerInvariant();
        string sortKey = rawSort.Split(':', 2)[0];
        bool ascending = rawSort.EndsWith(":asc", StringComparison.Ordinal)
            || (!rawSort.EndsWith(":desc", StringComparison.Ordinal) && sortKey is "code" or "title" or "oldest");
        string direction = ascending ? "ASC" : "DESC";
        // Movie identity spans multiple files. Unknown totals remain last in both directions.
        const string movieSize = "(SELECT SUM(sf.FileSize) FROM MediaFiles sf WHERE sf.MovieId=m.Id AND sf.MediaType='Video' AND sf.ExistsState<>'Missing' AND sf.FileSize>0)";
        return sortKey switch {
            "code" => $"m.Code COLLATE NOCASE {(ascending ? "ASC" : "DESC")},m.Id {(ascending ? "ASC" : "DESC")}",
            "title" => $"m.Title COLLATE NOCASE {(ascending ? "ASC" : "DESC")},m.Id {(ascending ? "ASC" : "DESC")}",
            "rating" => $"s.UserRating {(ascending ? "ASC" : "DESC")},m.Id {(ascending ? "ASC" : "DESC")}",
            "release" => $"m.ReleaseDate {(ascending ? "ASC" : "DESC")},m.Id {(ascending ? "ASC" : "DESC")}",
            "size" => $"{movieSize} {direction} NULLS LAST,m.Id {direction}",
            "files" or "filecount" => $"(SELECT COUNT(*) FROM MediaFiles sf WHERE sf.MovieId=m.Id AND sf.MediaType='Video' AND sf.ExistsState<>'Missing') {direction},m.Id {direction}",
            "played" => $"COALESCE(s.LastPlayedAt,'') {direction},m.Id {direction}",
            _ => newestById ? $"m.Id {direction}" : $"m.ImportedAt {direction},m.Id {direction}"
        };
    }

    private static async Task<int> AddKeywordConditionAsync(SqliteConnection connection, List<string> conditions, List<(string, object)> parameters, string keyword, bool hasDirectors, bool hasNfoDocuments, int index)
    {
        string likeName = NextName("like", ref index);
        string codeName = NextName("code", ref index);
        string likePattern = $"%{EscapeLike(keyword)}%";
        // Pre-resolve matching MovieIds from small dimension tables via reverse
        // indexes instead of evaluating 7-8 correlated EXISTS subqueries per movie.
        HashSet<long> matchedMovieIds = await ResolveKeywordDimensionMoviesAsync(connection, likePattern, hasDirectors, hasNfoDocuments);
        string entityClause = "";
        if (matchedMovieIds.Count > 0) {
            string entityParam = NextName("kwEntities", ref index);
            entityClause = $" OR m.Id IN (SELECT value FROM json_each({entityParam}))";
            parameters.Add((entityParam, System.Text.Json.JsonSerializer.Serialize(matchedMovieIds)));
        }
        conditions.Add($"""(m.Code LIKE {likeName} ESCAPE '\' OR {NormalizedCodeSql("m.Code")} LIKE {codeName} ESCAPE '\' OR m.Title LIKE {likeName} ESCAPE '\' OR m.OriginalTitle LIKE {likeName} ESCAPE '\' OR m.Description LIKE {likeName} ESCAPE '\' OR m.NfoPath LIKE {likeName} ESCAPE '\' OR f.FilePath LIKE {likeName} ESCAPE '\' OR f.FileName LIKE {likeName} ESCAPE '\' OR COALESCE(f.FolderRelativePath,'') LIKE {likeName} ESCAPE '\'{entityClause})""");
        parameters.Add((likeName, likePattern));
        parameters.Add((codeName, $"%{EscapeLike(NormalizeCode(keyword))}%"));
        return index;
    }

    private static async Task<HashSet<long>> ResolveKeywordDimensionMoviesAsync(SqliteConnection connection, string likePattern, bool hasDirectors, bool hasNfoDocuments)
    {
        var movieIds = new HashSet<long>();
        var parts = new List<string> {
            """SELECT ma.MovieId FROM Actors a JOIN MovieActors ma ON ma.ActorId=a.Id WHERE a.Name LIKE $like ESCAPE '\'""",
            """SELECT mt.MovieId FROM Tags t JOIN MovieTags mt ON mt.TagId=t.Id WHERE t.Name LIKE $like ESCAPE '\'""",
            """SELECT mg.MovieId FROM Genres g JOIN MovieGenres mg ON mg.GenreId=g.Id WHERE g.Name LIKE $like ESCAPE '\'""",
            """SELECT ms.MovieId FROM Studios st JOIN MovieStudios ms ON ms.StudioId=st.Id WHERE st.Name LIKE $like ESCAPE '\'""",
            """SELECT mse.MovieId FROM Series se JOIN MovieSeries mse ON mse.SeriesId=se.Id WHERE se.Name LIKE $like ESCAPE '\'""",
            """SELECT lf.MovieId FROM Libraries l JOIN MediaFiles lf ON lf.LibraryId=l.Id WHERE l.Name LIKE $like ESCAPE '\'""",
        };
        if (hasDirectors)
            parts.Add("""SELECT md.MovieId FROM Directors d JOIN MovieDirectors md ON md.DirectorId=d.Id WHERE d.Name LIKE $like ESCAPE '\'""");
        if (hasNfoDocuments)
            parts.Add("""SELECT nd.MovieId FROM NfoDocuments nd WHERE nd.FilePath LIKE $like ESCAPE '\'""");

        await using var command = connection.CreateCommand();
        command.CommandText = string.Join(" UNION ", parts);
        command.Parameters.AddWithValueSafe("$like", likePattern);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            if (!reader.IsDBNull(0)) movieIds.Add(reader.GetInt64(0));
        }
        return movieIds;
    }

    private static void AddCodeGroupCondition(List<string> conditions, List<(string, object)> parameters, TextSearchCondition group, ref int index)
    {
        var alternatives = new List<string>();
        foreach (string value in group.Alternatives) {
            string likeName = NextName("codeLike", ref index);
            string normalizedName = NextName("codeNormalized", ref index);
            alternatives.Add($"(m.Code LIKE {likeName} ESCAPE '\\' OR {NormalizedCodeSql("m.Code")} LIKE {normalizedName} ESCAPE '\\')");
            parameters.Add((likeName, $"%{EscapeLike(value)}%"));
            parameters.Add((normalizedName, $"%{EscapeLike(NormalizeCode(value))}%"));
        }
        if (alternatives.Count > 0) conditions.Add("(" + string.Join(" OR ", alternatives) + ")");
    }

    private static void AddTextGroupCondition(List<string> conditions, List<(string, object)> parameters, TextSearchCondition group, IReadOnlyList<string> expressions, ref int index)
    {
        var alternatives = new List<string>();
        foreach (string value in group.Alternatives) {
            string name = NextName("text", ref index);
            alternatives.Add("(" + string.Join(" OR ", expressions.Select(expression => $"{expression} LIKE {name} ESCAPE '\\'")) + ")");
            parameters.Add((name, $"%{EscapeLike(value)}%"));
        }
        if (alternatives.Count > 0) conditions.Add("(" + string.Join(" OR ", alternatives) + ")");
    }

    private static void AddEntityNameGroupCondition(List<string> conditions, List<(string, object)> parameters, string relation, string table, string key, TextSearchCondition group, ref int index, string? extra = null)
    {
        var alternatives = new List<string>();
        foreach (string value in group.Alternatives) {
            string name = NextName("entity", ref index);
            alternatives.Add($"t.Name LIKE {name} ESCAPE '\\'");
            parameters.Add((name, $"%{EscapeLike(value)}%"));
        }
        if (alternatives.Count == 0) return;
        string extraCondition = string.IsNullOrWhiteSpace(extra) ? "" : $" AND {extra}";
        conditions.Add($"EXISTS(SELECT 1 FROM {relation} r JOIN {table} t ON t.Id=r.{key} WHERE r.MovieId=m.Id AND ({string.Join(" OR ", alternatives)}){extraCondition})");
    }

    internal static string NotStatusBadgeTagCondition(string alias) => $"trim(COALESCE({alias}.Name,'')) NOT IN ('新加入','已收藏')";
    internal static string CustomTagCondition(string alias) => $"{NotStatusBadgeTagCondition(alias)} AND trim(COALESCE({alias}.Name,'')) NOT IN ('五星','四星','三星','二星','一星')";

    private static void AddLibraryNameGroupCondition(List<string> conditions, List<(string, object)> parameters, TextSearchCondition group, ref int index)
    {
        var alternatives = new List<string>();
        foreach (string value in group.Alternatives) {
            string name = NextName("libraryName", ref index);
            alternatives.Add($"l.Name LIKE {name} ESCAPE '\\'");
            parameters.Add((name, $"%{EscapeLike(value)}%"));
        }
        if (alternatives.Count > 0)
            conditions.Add($"EXISTS(SELECT 1 FROM MediaFiles lf JOIN Libraries l ON l.Id=lf.LibraryId WHERE lf.MovieId=m.Id AND ({string.Join(" OR ", alternatives)}))");
    }

    private static void AddRatingCondition(List<string> conditions, List<(string, object)> parameters,
        NumericSearchCondition? parsedRating, bool parsedUnrated, string ratingFilter, double ratingMin)
    {
        string normalized = ratingFilter.Trim().ToLowerInvariant();
        if (parsedUnrated || normalized is "unrated") {
            conditions.Add("COALESCE(s.HasUserRating,0)=0");
            return;
        }
        if (normalized.StartsWith("stars:", StringComparison.OrdinalIgnoreCase))
            normalized = normalized["stars:".Length..];
        if (int.TryParse(normalized, out int stars) && stars is >= 1 and <= 5) {
            conditions.Add(stars == 5 ? "COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=5" : "COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=$rating AND COALESCE(s.UserRating,0)<$nextRating");
            parameters.Add(("$rating", (double)stars));
            if (stars < 5) parameters.Add(("$nextRating", (double)(stars + 1)));
            return;
        }
        if (parsedRating is not null) {
            conditions.Add($"COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0){ComparisonSql(parsedRating.Comparison)}$rating");
            parameters.Add(("$rating", Math.Clamp(parsedRating.Value, 0, 5)));
            return;
        }
        if (ratingMin > 0) {
            conditions.Add("COALESCE(s.UserRating,0)>=$rating");
            parameters.Add(("$rating", ratingMin));
        }
    }

    private static void AddYearCondition(List<string> conditions, List<(string, object)> parameters, YearSearchCondition? year, string paramName = "$year")
    {
        if (year is null) return;
        string expression = "CAST(substr(m.ReleaseDate,1,4) AS INTEGER)";
        conditions.Add($"trim(COALESCE(m.ReleaseDate,''))<>'' AND {expression}{ComparisonSql(year.Comparison)}{paramName}");
        parameters.Add((paramName, year.Value));
    }

    private static string ComparisonSql(SearchComparison comparison) => comparison switch
    {
        SearchComparison.GreaterThan => ">",
        SearchComparison.GreaterThanOrEqual => ">=",
        SearchComparison.LessThan => "<",
        SearchComparison.LessThanOrEqual => "<=",
        _ => "=",
    };

    private static string NextName(string prefix, ref int index) => "$" + prefix + (++index);
    private static string NormalizeCode(string value) => value.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
    private static string NormalizedCodeSql(string expression) => $"lower(replace(replace(replace(COALESCE({expression},''),'-',''),'_',''),' ',''))";

    public static async Task<MetadataOverviewDto> ReadMetadataOverviewAsync(string databasePath)
    {
        await using var connection = await OpenAsync(databasePath);
        bool hasDirectors = await HasDirectorsAsync(connection);
        bool hasNfoDocuments = await TableExistsAsync(connection, "NfoDocuments");
        string standard = MetadataHealthDefinition.StandardMovie("m");
        string sourceEvidence = MetadataSourceEvidenceSql("m", hasNfoDocuments);
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection);
        HashSet<long> ignoredIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection);
        string completeCondition = MetadataHealthDefinition.Complete("m", enabledFields, hasNfoDocuments, hasDirectors);
        string ignoredCondition = MetadataHealthRules.IgnoredMovieIdsSqlCondition("m", ignoredIds);

        long total = 0, scraped = 0, complete = 0, pending = 0, unscraped = 0;
        long missingTitle = 0, missingCover = 0, missingFanart = 0, missingPreview = 0;
        long missingActors = 0, missingProviderTags = 0, missingDescription = 0, missingNfo = 0;
        long missingScreenshot = 0, missingGif = 0, missingDirectors = 0, missingSeries = 0;
        long missingStudios = 0, missingUserTags = 0;

        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT
                    COUNT(*),
                    COALESCE(SUM(CASE WHEN ({sourceEvidence}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN ({ignoredCondition}) OR (({sourceEvidence}) AND ({completeCondition})) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({ignoredCondition}) AND ({sourceEvidence}) AND NOT ({completeCondition}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({ignoredCondition}) AND NOT ({sourceEvidence}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.Title("m")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN {MissingCoverSql()} THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN {MissingFanartSql()} THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN {MissingPreviewSql()} THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.Actors("m")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.ProviderTags("m")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.Description("m")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.NfoPhysical("m", hasNfoDocuments)}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.ImagePhysical("m", "Screenshot")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND i.ImageType='GIF' AND lmm_file_exists(i.FilePath)=1) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.Directors("m", hasDirectors)}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.Series("m")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.Studios("m")}) THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN NOT ({MetadataHealthDefinition.UserTags("m")}) THEN 1 ELSE 0 END),0)
                  FROM Movies m
                 WHERE {standard}
                """;
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync()) {
                total = reader.GetInt64(0);
                scraped = reader.GetInt64(1);
                complete = reader.GetInt64(2);
                pending = reader.GetInt64(3);
                unscraped = reader.GetInt64(4);
                missingTitle = reader.GetInt64(5);
                missingCover = reader.GetInt64(6);
                missingFanart = reader.GetInt64(7);
                missingPreview = reader.GetInt64(8);
                missingActors = reader.GetInt64(9);
                missingProviderTags = reader.GetInt64(10);
                missingDescription = reader.GetInt64(11);
                missingNfo = reader.GetInt64(12);
                missingScreenshot = reader.GetInt64(13);
                missingGif = reader.GetInt64(14);
                missingDirectors = reader.GetInt64(15);
                missingSeries = reader.GetInt64(16);
                missingStudios = reader.GetInt64(17);
                missingUserTags = reader.GetInt64(18);
            }
        }

        long missingVideo = await ScalarAsync(connection, "SELECT COUNT(DISTINCT f.MovieId) FROM MediaFiles f JOIN Movies m ON m.Id=f.MovieId WHERE f.IsPrimary=1 AND f.MediaType='Video' AND f.ExistsState='Missing'");
        return new(
            total, scraped, complete, pending, unscraped,
            missingTitle, missingCover, missingFanart, missingPreview,
            missingActors, missingProviderTags, missingDescription, missingNfo,
            missingVideo, missingScreenshot, missingGif, missingDirectors,
            missingSeries, missingStudios, missingUserTags);
    }

    public static async Task<DiagnosticsDto> ReadDiagnosticsAsync(string databasePath, bool deep = false)
    {
        await using var connection = await OpenAsync(databasePath);
        await using var integrityCommand = connection.CreateCommand();
        integrityCommand.CommandText = deep ? "PRAGMA integrity_check" : "PRAGMA quick_check(1)";
        string integrity = Convert.ToString(await integrityCommand.ExecuteScalarAsync()) ?? "unknown";
        long foreignKeys = deep ? await CountRowsAsync(connection, "PRAGMA foreign_key_check") : 0;
        var items = new List<DiagnosticItemDto> {
            new("error","MISSING_FILE","缺失媒体文件","数据库记录存在，但对应文件当前不可用。",await ScalarAsync(connection,"SELECT COUNT(*) FROM MediaFiles f JOIN Movies m ON m.Id=f.MovieId WHERE f.IsPrimary=1 AND f.MediaType='Video' AND f.ExistsState='Missing'")),
            new("warning","DUPLICATE_CODE","重复番号","多个影片使用相同的非空番号。",await ScalarAsync(connection,"SELECT COUNT(*) FROM (SELECT lower(trim(Code)) c FROM Movies WHERE trim(COALESCE(Code,''))<>'' GROUP BY c HAVING COUNT(*)>1)")),
            new("warning","CORRUPT_TEXT","损坏文本","标题、演员或标签包含 Unicode 替换字符。",await ScalarAsync(connection,"SELECT (SELECT COUNT(*) FROM Movies WHERE instr(COALESCE(Title,''),'�')>0)+(SELECT COUNT(*) FROM Actors WHERE instr(Name,'�')>0)+(SELECT COUNT(*) FROM Tags WHERE instr(Name,'�')>0)")),
            new("warning","MIGRATION_WARNING","迁移警告","旧数据迁移时保留的兼容性警告。",await ScalarAsync(connection,"SELECT COUNT(*) FROM MigrationWarnings")),
            new("info","MISSING_COVER","缺少图片","尚未关联任何图片资源的影片。",await ScalarAsync(connection,"SELECT COUNT(*) FROM Movies m WHERE NOT EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id)")),
            new("info","MISSING_ACTOR","缺少演员","尚未关联演员的影片。",await ScalarAsync(connection,"SELECT COUNT(*) FROM Movies m WHERE NOT EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=m.Id)")),
            new("info","INCOMPLETE_ACTOR_PROFILE","演员资料缺失","演员缺少生日、身高或罩杯等可补充资料。",await ScalarAsync(connection,"SELECT COUNT(*) FROM Actors WHERE Id>0 AND (BirthDate IS NULL OR HeightCm IS NULL OR Cup IS NULL)"))
        };
        return new(integrity, foreignKeys, items);
    }

    public static async Task<DuplicateResultsDto> ReadDuplicateResultsAsync(string databasePath, string rule, int limit, string? imageRoot = null)
    {
        string normalizedRule = rule.ToLowerInvariant();
        if (normalizedRule is not ("all" or "code" or "path" or "hash")) normalizedRule = "all";
        var rawGroups = new List<(string Rule, string Key, long Count, List<DuplicateRawCandidate> Items)>();
        var imagePathsByMovie = new Dictionary<long, List<string>>();
        string? resolvedImageRoot = !string.IsNullOrWhiteSpace(imageRoot)
            ? imageRoot
            : Environment.GetEnvironmentVariable("LMM_IMAGE_ROOT");

        await using (var connection = await OpenAsync(databasePath)) {
            if (string.IsNullOrWhiteSpace(resolvedImageRoot)) {
                resolvedImageRoot = ReadImageRootSetting(connection);
            }
            bool hasAvailabilityColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "AvailabilityStatus");
            bool hasIdentityColumns = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "RenamedByLmm");
            bool hasEditionColumn = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "Edition");
            string onlineLibraryCondition = hasAvailabilityColumn ? "COALESCE(vl.AvailabilityStatus,'Online')='Online'" : "1=1";
            string onlineOuterCondition = hasAvailabilityColumn ? "COALESCE(dl.AvailabilityStatus,'Online')='Online'" : "1=1";
            if (normalizedRule is "all" or "code")
                rawGroups.AddRange(await ReadDuplicateGroupsRawAsync(connection, "code", "lower(trim(m.Code))", "Movies m", $"trim(COALESCE(m.Code,''))<>'' AND EXISTS(SELECT 1 FROM MediaFiles vf LEFT JOIN Libraries vl ON vl.Id=vf.LibraryId WHERE vf.MovieId=m.Id AND vf.IsPrimary=1 AND vf.MediaType='Video' AND vf.ExistsState<>'Missing' AND {onlineLibraryCondition})", "m.Id", limit, hasIdentityColumns, hasAvailabilityColumn, hasEditionColumn));
            if (normalizedRule is "all" or "path")
                rawGroups.AddRange(await ReadDuplicateGroupsRawAsync(connection, "path", "lower(trim(f.NormalizedPath))", "MediaFiles f JOIN Movies m ON m.Id=f.MovieId LEFT JOIN Libraries dl ON dl.Id=f.LibraryId", $"f.MediaType='Video' AND f.ExistsState<>'Missing' AND {onlineOuterCondition} AND trim(COALESCE(f.NormalizedPath,''))<>''", "f.MovieId", limit, hasIdentityColumns, hasAvailabilityColumn, hasEditionColumn));
            if (normalizedRule is "all" or "hash")
                rawGroups.AddRange(await ReadDuplicateGroupsRawAsync(connection, "hash", "lower(trim(f.FileHash))", "MediaFiles f JOIN Movies m ON m.Id=f.MovieId LEFT JOIN Libraries dl ON dl.Id=f.LibraryId", $"f.MediaType='Video' AND f.ExistsState<>'Missing' AND {onlineOuterCondition} AND trim(COALESCE(f.FileHash,''))<>''", "f.MovieId", limit, hasIdentityColumns, hasAvailabilityColumn, hasEditionColumn));

            long[] movieIds = rawGroups.SelectMany(g => g.Items.Select(i => i.Item.MovieId)).Distinct().ToArray();
            if (movieIds.Length > 0) {
                await using var imgCmd = connection.CreateCommand();
                imgCmd.CommandText = """
                    SELECT MovieId, FilePath
                      FROM Images
                     WHERE MovieId IN (SELECT value FROM json_each($ids))
                       AND ImageType IN ('Poster','Fanart','BigPic','Thumbnail','SmallPic','GeneratedCard','Screenshot','Preview','ExtraPic')
                       AND NULLIF(TRIM(COALESCE(FilePath,'')),'') IS NOT NULL
                    """;
                imgCmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieIds));
                await using var imgReader = await imgCmd.ExecuteReaderAsync();
                while (await imgReader.ReadAsync()) {
                    long movieId = imgReader.GetInt64(0);
                    string path = imgReader.GetString(1);
                    if (!imagePathsByMovie.TryGetValue(movieId, out List<string>? list))
                        imagePathsByMovie[movieId] = list = [];
                    list.Add(path);
                }
            }
        }

        // Batch-check file and physical cover/screenshot existence after closing the SQLite connection.
        var allPaths = rawGroups.SelectMany(g => g.Items.Select(i => i.Item.FilePath)).Where(p => !string.IsNullOrWhiteSpace(p));
        Dictionary<string, bool> existsMap = MaintenanceReader.CheckPathsBatch(allPaths, null, CancellationToken.None);
        var allImagePaths = imagePathsByMovie.Values.SelectMany(list => list).Where(p => !string.IsNullOrWhiteSpace(p));
        Dictionary<string, bool> imageExistsMap = MaintenanceReader.CheckPathsBatch(allImagePaths, resolvedImageRoot, CancellationToken.None);
        var perMovieDirCache = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);
        Func<string, IReadOnlyList<string>?> dirLookup = dir => {
            if (perMovieDirCache.TryGetValue(dir, out IReadOnlyList<string>? cached)) return cached;
            IReadOnlyList<string>? files = null;
            try { if (Directory.Exists(dir)) files = Directory.GetFiles(dir); }
            catch { files = null; }
            perMovieDirCache[dir] = files;
            return files;
        };
        var moviesWithValidVisual = new HashSet<long>();
        foreach ((long movieId, List<string> paths) in imagePathsByMovie) {
            foreach (string path in paths) {
                if (imageExistsMap.GetValueOrDefault(path)
                    || MediaStoragePathCompatibility.ResolveExistingPath(path, resolvedImageRoot, perMovieDirectoryFiles: dirLookup) is not null) {
                    moviesWithValidVisual.Add(movieId);
                    break;
                }
            }
        }

        StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var groups = new List<DuplicateGroupDto>(rawGroups.Count);
        foreach ((string groupRule, string rawKey, long count, List<DuplicateRawCandidate> rawItems) in rawGroups) {
            var candidates = rawItems.Select(item => {
                bool hasValidVisual = moviesWithValidVisual.Contains(item.Item.MovieId);
                int effectiveMetadata = item.MetadataScore + (hasValidVisual ? 1 : 0);
                DuplicateMovieDto dto = item.Item with { MetadataScore = effectiveMetadata };
                bool filePresent = !string.IsNullOrWhiteSpace(dto.FilePath) && existsMap.GetValueOrDefault(dto.FilePath);
                return (
                    Item: dto,
                    item.Favorite,
                    item.Rating,
                    item.Size,
                    item.Plays,
                    item.LastPlayed,
                    item.Pixels,
                    MetadataScore: effectiveMetadata,
                    item.RenamedByLmm,
                    FilePresent: filePresent,
                    HasValidVisual: hasValidVisual,
                    item.TagCount);
            }).ToList();

            bool samePhysicalMedia = groupRule is "path" or "hash"
                || (candidates.Count > 1
                    && candidates.All(c => c.FilePresent && !string.IsNullOrWhiteSpace(c.Item.FilePath))
                    && candidates.Select(c => c.Item.FilePath).Distinct(pathComparer).Count() == 1)
                || (candidates.Count > 1
                    && candidates.All(c => !string.IsNullOrWhiteSpace(c.Item.FileHash))
                    && candidates.Select(c => c.Item.FileHash!).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1);

            IOrderedEnumerable<(DuplicateMovieDto Item, long Favorite, double Rating, long Size, long Plays, string LastPlayed, int Pixels, int MetadataScore, bool RenamedByLmm, bool FilePresent, bool HasValidVisual, int TagCount)> ordered =
                samePhysicalMedia
                    ? candidates
                        .OrderByDescending(item => item.RenamedByLmm)
                        .ThenByDescending(item => item.FilePresent)
                        .ThenByDescending(item => item.HasValidVisual)
                        .ThenByDescending(item => item.Favorite)
                        .ThenByDescending(item => item.Rating)
                        .ThenByDescending(item => item.MetadataScore)
                        .ThenByDescending(item => item.TagCount)
                        .ThenByDescending(item => item.Plays)
                        .ThenByDescending(item => item.Pixels)
                        .ThenByDescending(item => item.Size)
                        .ThenByDescending(item => item.LastPlayed, StringComparer.Ordinal)
                    : candidates
                        .OrderByDescending(item => item.RenamedByLmm)
                        .ThenByDescending(item => item.FilePresent)
                        .ThenByDescending(item => item.Favorite)
                        .ThenByDescending(item => item.Rating)
                        .ThenByDescending(item => item.HasValidVisual)
                        .ThenByDescending(item => item.Pixels)
                        .ThenByDescending(item => item.Size)
                        .ThenByDescending(item => item.MetadataScore)
                        .ThenByDescending(item => item.TagCount)
                        .ThenByDescending(item => item.Plays)
                        .ThenByDescending(item => item.LastPlayed, StringComparer.Ordinal);

            long keepId = ordered.FirstOrDefault().Item?.MovieId ?? 0;
            int maxPixels = candidates.Count == 0 ? 0 : candidates.Max(item => item.Pixels);
            long maxSize = candidates.Count == 0 ? 0 : candidates.Max(item => item.Size);
            int maxMetadata = candidates.Count == 0 ? 0 : candidates.Max(item => item.MetadataScore);
            int maxTagCount = candidates.Count == 0 ? 0 : candidates.Max(item => item.TagCount);
            var items = candidates.Select(candidate => candidate.Item with {
                Recommendation = candidate.Item.MovieId == keepId ? "建议保留" : "待选择",
                RecommendationReasons = candidate.Item.MovieId == keepId
                    ? DuplicateRecommendationReasons(candidate, maxPixels, maxSize, maxMetadata, maxTagCount)
                    : Array.Empty<string>()
            }).ToList();
            string displayKey = groupRule == "code" ? rawKey.ToUpperInvariant() : rawKey;
            groups.Add(new(groupRule, displayKey, count, items));
        }
        groups = groups.OrderBy(item => item.Rule).ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        long totalMovies = groups.SelectMany(group => group.Items.Select(item => item.MovieId)).Distinct().LongCount();
        return new(groups.Count, totalMovies,
            groups.LongCount(group => group.Rule == "code"),
            groups.LongCount(group => group.Rule == "path"),
            groups.LongCount(group => group.Rule == "hash"),
            groups);
    }

    private sealed record MultiFileRawRow(
        long MovieId,
        string Code,
        string Title,
        bool IsScraped,
        long MediaFileId,
        long LibraryId,
        string LibraryName,
        bool IsReadOnlyLibrary,
        bool IsStandardLibrary,
        string FilePath,
        string FileName,
        long FileSize,
        int Width,
        int Height,
        double DurationSeconds,
        bool IsPrimary,
        int? PartIndex,
        string StoredEdition,
        string CreatedAt,
        double MovieDurationSeconds = 0,
        string OriginalFileName = "");

    public static async Task<MultiFileDuplicateResultsDto> ReadMultiFileDuplicatesAsync(
        string databasePath,
        string bucket = "all",
        string editionFilter = "all",
        long? libraryId = null,
        string keepStrategy = "quality",
        int limit = 200)
    {
        string normalizedBucket = (bucket ?? "all").Trim().ToLowerInvariant();
        if (normalizedBucket is not ("all" or "same_edition_dup" or "cross_edition" or "suspect_part" or "normal_parts"))
            normalizedBucket = "all";
        string normalizedEdition = (editionFilter ?? "all").Trim().ToLowerInvariant();
        if (normalizedEdition is not ("all" or "censored" or "uncensored" or "cracked" or "other"))
            normalizedEdition = "all";
        string normalizedStrategy = string.Equals(keepStrategy, "earliest", StringComparison.OrdinalIgnoreCase)
            ? "earliest"
            : "quality";
        limit = Math.Clamp(limit, 1, 500);

        var rowsByMovie = new Dictionary<long, List<MultiFileRawRow>>();
        await using (SqliteConnection connection = await OpenAsync(databasePath)) {
            bool hasAvailabilityColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "AvailabilityStatus");
            bool hasIsReadOnlySidecar = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsReadOnlySidecar");
            bool hasLibraryType = await HasColumnCachedAsync(connection, databasePath, "Libraries", "LibraryType");
            bool hasIsFolder = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
            bool hasPartIndex = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "PartIndex");
            bool hasEdition = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "Edition");
            bool hasDuration = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "DurationSeconds");
            bool hasWidth = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "ResolutionWidth");
            bool hasHeight = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "ResolutionHeight");
            bool hasOriginalFileName = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "OriginalFileName");

            string onlineCondition = hasAvailabilityColumn ? "COALESCE(l.AvailabilityStatus,'Online')='Online'" : "1=1";
            string effectiveLibType = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibraryType, hasIsFolder, hasIsReadOnlySidecar);
            string partExpr = hasPartIndex ? "f.PartIndex" : "NULL";
            string editionExpr = hasEdition ? "COALESCE(f.Edition,'')" : "''";
            string durationExpr = hasDuration ? "COALESCE(f.DurationSeconds,0)" : "0";
            string widthExpr = hasWidth ? "COALESCE(f.ResolutionWidth,0)" : "0";
            string heightExpr = hasHeight ? "COALESCE(f.ResolutionHeight,0)" : "0";
            string originalFileNameExpr = hasOriginalFileName ? "COALESCE(f.OriginalFileName,'')" : "''";

            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                WITH MultiMovies AS (
                    SELECT f.MovieId
                      FROM MediaFiles f
                      LEFT JOIN Libraries l ON l.Id=f.LibraryId
                     WHERE f.MediaType='Video'
                       AND COALESCE(f.ExistsState,'')<>'Missing'
                       AND COALESCE(l.IsEnabled,1)=1
                       AND {onlineCondition}
                     GROUP BY f.MovieId
                    HAVING COUNT(*) > 1
                )
                SELECT m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), COALESCE(m.IsScraped,0),
                       f.Id, COALESCE(f.LibraryId,0), COALESCE(l.Name,''),
                       ({effectiveLibType})='Imported' AS IsReadOnly,
                       ({effectiveLibType})='Standard' AS IsStandard,
                       COALESCE(f.FilePath,''), COALESCE(f.FileName,''), COALESCE(f.FileSize,0),
                       {widthExpr}, {heightExpr}, {durationExpr}, COALESCE(f.IsPrimary,0),
                       {partExpr}, {editionExpr}, COALESCE(f.CreatedAt,''),
                       COALESCE(m.DurationSeconds,0), {originalFileNameExpr}
                  FROM MultiMovies mm
                  JOIN Movies m ON m.Id=mm.MovieId
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE COALESCE(l.IsEnabled,1)=1 AND {onlineCondition}
                 ORDER BY m.Code COLLATE NOCASE, m.Id, f.IsPrimary DESC, f.CreatedAt ASC, f.Id ASC
                """;
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) {
                long movieId = r.GetInt64(0);
                if (!rowsByMovie.TryGetValue(movieId, out List<MultiFileRawRow>? list))
                    rowsByMovie[movieId] = list = [];
                list.Add(new(
                    MovieId: movieId,
                    Code: r.GetString(1),
                    Title: r.GetString(2),
                    IsScraped: r.GetInt64(3) == 1,
                    MediaFileId: r.GetInt64(4),
                    LibraryId: r.GetInt64(5),
                    LibraryName: r.GetString(6),
                    IsReadOnlyLibrary: r.GetInt64(7) == 1,
                    IsStandardLibrary: r.GetInt64(8) == 1,
                    FilePath: r.GetString(9),
                    FileName: r.GetString(10),
                    FileSize: r.GetInt64(11),
                    Width: r.GetInt32(12),
                    Height: r.GetInt32(13),
                    DurationSeconds: r.GetDouble(14),
                    IsPrimary: r.GetInt64(15) == 1,
                    PartIndex: r.IsDBNull(16) ? null : Convert.ToInt32(r.GetInt64(16)),
                    StoredEdition: r.GetString(17),
                    CreatedAt: r.GetString(18),
                    MovieDurationSeconds: r.GetDouble(19),
                    OriginalFileName: r.GetString(20)));
            }
        }

        var allGroups = new List<MultiFileDuplicateGroupDto>(rowsByMovie.Count);
        foreach ((long movieId, List<MultiFileRawRow> movieRows) in rowsByMovie) {
            if (movieRows.Count < 2) continue;
            if (libraryId.HasValue && movieRows.All(r => r.LibraryId != libraryId.Value)) continue;

            var parsedFiles = new List<(
                MultiFileRawRow Row,
                string EditionLabel,
                string EditionKey,
                int EditionTier,
                bool HasSubtitle,
                int? ExplicitPartNumber,
                bool HasExplicitPartMarker)>(movieRows.Count);

            string groupCode = movieRows[0].Code;
            bool hasLetterPartSet = FileOrganizerService.HasSiblingLetterPartSet(
                movieRows.Select(row => (string.IsNullOrWhiteSpace(row.FilePath) ? row.FileName : row.FilePath, (string?)row.OriginalFileName)).ToList(),
                groupCode);

            foreach (MultiFileRawRow row in movieRows) {
                string pathOrName = string.IsNullOrWhiteSpace(row.FilePath) ? row.FileName : row.FilePath;
                FileOrganizerService.CodeDecorationInfo deco = FileOrganizerService.ParseCodeDecorations(
                    pathOrName, row.Code, row.OriginalFileName, row.PartIndex, hasLetterPartSet);
                FileEditionInfo detected = FilenameSuffixTagService.DetectFileEdition(
                    pathOrName,
                    FilenameSuffixTagService.ExtractDedicatedFolderHint(row.FilePath),
                    isStandardScraped: false,
                    movieCode: row.Code);
                string stored = row.StoredEdition.Trim();
                bool letterPartOverridesCSubtitle = deco.IsLetterPart
                    && string.Equals(deco.PartToken, "-C", StringComparison.OrdinalIgnoreCase)
                    && !stored.Contains("字幕", StringComparison.Ordinal);

                string[] suffixTokens = string.IsNullOrWhiteSpace(deco.EditionSuffix)
                    ? []
                    : deco.EditionSuffix.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                bool suffixUncensored = suffixTokens.Any(t => t.Equals("UC", StringComparison.OrdinalIgnoreCase) || t.Equals("U", StringComparison.OrdinalIgnoreCase) || t.Equals("UNC", StringComparison.OrdinalIgnoreCase));
                bool suffixSubtitle = suffixTokens.Any(t => t.Equals("UC", StringComparison.OrdinalIgnoreCase) || t.Equals("C", StringComparison.OrdinalIgnoreCase) || t.Equals("CH", StringComparison.OrdinalIgnoreCase) || t.Equals("CHS", StringComparison.OrdinalIgnoreCase) || t.Equals("CHT", StringComparison.OrdinalIgnoreCase) || t.Equals("SUB", StringComparison.OrdinalIgnoreCase));
                bool isUncensored = detected.IsUncensored || suffixUncensored || stored.Contains("无码", StringComparison.Ordinal);
                bool isCracked = !isUncensored && (detected.IsCracked || stored.Contains("AI-破解", StringComparison.OrdinalIgnoreCase) || stored.Contains("破解", StringComparison.Ordinal));
                bool isCensored = !isUncensored && !isCracked && (detected.IsCensored || stored.Contains("有码", StringComparison.Ordinal) || (row.IsStandardLibrary && row.IsScraped));
                bool hasSubtitle = (!letterPartOverridesCSubtitle && detected.HasSubtitle) || suffixSubtitle || stored.Contains("字幕", StringComparison.Ordinal);

                string key = isUncensored ? "uncensored"
                    : isCracked ? "cracked"
                    : isCensored ? "censored"
                    : "other";
                int tier = key switch {
                    "uncensored" => 3,
                    "cracked" => 2,
                    "censored" => 1,
                    _ => 0,
                };
                string baseLabel = key switch {
                    "uncensored" => "无码",
                    "cracked" => "AI-破解",
                    "censored" => "有码",
                    _ => "未标注",
                };
                string label = !string.IsNullOrWhiteSpace(stored)
                    ? stored
                    : (hasSubtitle && baseLabel != "未标注" ? $"{baseLabel} · 字幕" : hasSubtitle ? "字幕" : baseLabel);

                int? effectivePart = deco.PartNumber ?? (row.PartIndex is >= 1 and <= 99 ? row.PartIndex : null);
                bool hasMarker = row.PartIndex is > 0 || !string.IsNullOrEmpty(deco.PartToken);
                parsedFiles.Add((row, label, key, tier, hasSubtitle, effectivePart, hasMarker));
            }

            // If at least one file is uncensored/cracked, upgrade any "other" sibling to "censored"
            bool anyHigher = parsedFiles.Any(p => p.EditionKey is "uncensored" or "cracked");
            if (anyHigher) {
                for (int i = 0; i < parsedFiles.Count; i++) {
                    var p = parsedFiles[i];
                    if (p.EditionKey == "other") {
                        parsedFiles[i] = p with {
                            EditionKey = "censored",
                            EditionTier = 1,
                            EditionLabel = p.HasSubtitle ? "有码 · 字幕" : "有码",
                        };
                    }
                }
            }

            int distinctEditions = parsedFiles.Select(p => p.EditionKey).Distinct(StringComparer.Ordinal).Count();
            bool allDistinctEditions = distinctEditions == parsedFiles.Count;

            // Detect suspect part markers (mixed editions with part, duplicate/partial part numbers, or full-length similar durations).
            bool hasAnyPartMarker = parsedFiles.Any(p => p.HasExplicitPartMarker);
            string? groupSuspectReason = null;
            if (hasAnyPartMarker) {
                if (allDistinctEditions) {
                    groupSuspectReason = "不同版本（如无码/有码）被误标为分段（-part / PartIndex）";
                } else {
                    foreach (var edGroup in parsedFiles.GroupBy(p => p.EditionKey)) {
                        var groupItems = edGroup.ToList();
                        if (groupItems.Count < 2 || !groupItems.Any(g => g.HasExplicitPartMarker)) continue;
                        var partNums = groupItems.Select(g => g.ExplicitPartNumber).ToList();
                        int nullParts = partNums.Count(p => !p.HasValue);
                        List<int> nonNullParts = partNums.Where(p => p.HasValue).Select(p => p!.Value).ToList();
                        bool implicitPartOneSet = nullParts == 1
                            && nonNullParts.Count == groupItems.Count - 1
                            && nonNullParts.All(n => n >= 2)
                            && nonNullParts.Distinct().Count() == nonNullParts.Count;
                        if (!implicitPartOneSet && (nullParts > 0 || nonNullParts.Distinct().Count() < groupItems.Count)) {
                            groupSuspectReason = "同版本文件分段号重复或残缺，疑似重复副本误标分段";
                            break;
                        }
                        bool allHaveDurations = groupItems.All(g => g.Row.DurationSeconds > 0);
                        double movieDuration = groupItems[0].Row.MovieDurationSeconds;
                        bool durationsMatchMovieTotal = allHaveDurations && movieDuration >= 600
                            && Math.Abs(groupItems.Sum(g => g.Row.DurationSeconds) - movieDuration) / movieDuration <= 0.15;
                        if (!durationsMatchMovieTotal) {
                            bool nearDuplicateDuration = false;
                            for (int a = 0; a < groupItems.Count && !nearDuplicateDuration; a++) {
                                double da = groupItems[a].Row.DurationSeconds;
                                if (da < 600) continue;
                                for (int b = a + 1; b < groupItems.Count; b++) {
                                    double db = groupItems[b].Row.DurationSeconds;
                                    if (db < 600) continue;
                                    double diff = Math.Abs(da - db);
                                    if (diff <= 15 || diff / Math.Max(da, db) <= 0.02) {
                                        nearDuplicateDuration = true;
                                        break;
                                    }
                                }
                            }
                            if (nearDuplicateDuration) {
                                groupSuspectReason = "同版本文件时长几乎一致（相差 ≤ 2%），疑似完整影片重复而非真实上下集";
                                break;
                            }
                        }
                    }
                }
            }
            bool hasSuspectPart = groupSuspectReason is not null;

            string movieBucket;
            string bucketLabel;
            string? sameEditionSubType = null;
            if (allDistinctEditions) {
                movieBucket = "cross_edition";
                bucketLabel = "跨版本共存";
            } else {
                bool validMultiPartSet = !hasSuspectPart && parsedFiles.GroupBy(p => p.EditionKey).All(g => {
                    var items = g.ToList();
                    if (items.Count < 2) return true;
                    int nullParts = items.Count(i => !i.ExplicitPartNumber.HasValue);
                    var nonNull = items.Where(i => i.ExplicitPartNumber.HasValue).Select(i => i.ExplicitPartNumber!.Value).ToList();
                    bool explicitComplete = nullParts == 0 && nonNull.Distinct().Count() == items.Count;
                    bool implicitPartOne = nullParts == 1 && nonNull.Count == items.Count - 1
                        && nonNull.All(n => n >= 2) && nonNull.Distinct().Count() == nonNull.Count;
                    return explicitComplete || implicitPartOne;
                });
                if (validMultiPartSet) {
                    movieBucket = "normal_parts";
                    bucketLabel = "正常分集";
                } else {
                    movieBucket = "same_edition_dup";
                    bucketLabel = "同版本疑似重复";
                    sameEditionSubType = parsedFiles
                        .GroupBy(p => p.EditionKey)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key, StringComparer.Ordinal)
                        .First().Key;
                }
            }

            long keepFileId;
            if (movieBucket == "cross_edition") {
                keepFileId = parsedFiles
                    .OrderByDescending(p => p.EditionTier)
                    .ThenByDescending(p => (long)p.Row.Width * p.Row.Height)
                    .ThenByDescending(p => p.Row.FileSize)
                    .ThenByDescending(p => p.HasSubtitle)
                    .ThenBy(p => string.IsNullOrEmpty(p.Row.CreatedAt) ? "9999" : p.Row.CreatedAt, StringComparer.Ordinal)
                    .ThenBy(p => p.Row.MediaFileId)
                    .First().Row.MediaFileId;
            } else if (normalizedStrategy == "earliest") {
                keepFileId = parsedFiles
                    .OrderByDescending(p => p.Row.IsPrimary)
                    .ThenBy(p => string.IsNullOrEmpty(p.Row.CreatedAt) ? "9999" : p.Row.CreatedAt, StringComparer.Ordinal)
                    .ThenBy(p => p.Row.MediaFileId)
                    .First().Row.MediaFileId;
            } else {
                keepFileId = parsedFiles
                    .OrderByDescending(p => (long)p.Row.Width * p.Row.Height)
                    .ThenByDescending(p => p.Row.FileSize)
                    .ThenByDescending(p => p.HasSubtitle)
                    .ThenByDescending(p => p.Row.IsPrimary)
                    .ThenBy(p => string.IsNullOrEmpty(p.Row.CreatedAt) ? "9999" : p.Row.CreatedAt, StringComparer.Ordinal)
                    .ThenBy(p => p.Row.MediaFileId)
                    .First().Row.MediaFileId;
            }

            int maxPixels = parsedFiles.Max(p => p.Row.Width * p.Row.Height);
            long maxSize = parsedFiles.Max(p => p.Row.FileSize);
            int maxTier = parsedFiles.Max(p => p.EditionTier);

            // Cluster files within each edition so 3+ file groups only auto-check actual duplicate siblings,
            // leaving standalone short clips / distinct parts (e.g. part3 06:59 alongside two 39:51 dupes) unchecked.
            int fileCount = parsedFiles.Count;
            int[] ufParent = new int[fileCount];
            for (int i = 0; i < fileCount; i++) ufParent[i] = i;
            int FindClusterRoot(int x) {
                while (ufParent[x] != x) {
                    ufParent[x] = ufParent[ufParent[x]];
                    x = ufParent[x];
                }
                return x;
            }
            void UnionCluster(int a, int b) {
                int ra = FindClusterRoot(a);
                int rb = FindClusterRoot(b);
                if (ra != rb) ufParent[rb] = ra;
            }

            if (movieBucket == "same_edition_dup") {
                for (int i = 0; i < fileCount; i++) {
                    for (int j = i + 1; j < fileCount; j++) {
                        var a = parsedFiles[i];
                        var b = parsedFiles[j];
                        if (!string.Equals(a.EditionKey, b.EditionKey, StringComparison.Ordinal)) continue;
                        if (AreMultiFilesLikelySameCluster(a, b))
                            UnionCluster(i, j);
                    }
                }
            }

            var rootMembers = new Dictionary<int, List<int>>();
            for (int i = 0; i < fileCount; i++) {
                int root = FindClusterRoot(i);
                if (!rootMembers.TryGetValue(root, out var members))
                    rootMembers[root] = members = [];
                members.Add(i);
            }

            // Order cluster IDs stably (keeper's cluster = 1, then largest/best clusters).
            var orderedRoots = rootMembers.Keys
                .OrderByDescending(r => rootMembers[r].Any(idx => parsedFiles[idx].Row.MediaFileId == keepFileId))
                .ThenByDescending(r => rootMembers[r].Count)
                .ThenBy(r => rootMembers[r][0])
                .ToList();
            var rootToClusterId = new Dictionary<int, int>(orderedRoots.Count);
            var clusterKeepFileIds = new Dictionary<int, long>(orderedRoots.Count);
            for (int cid = 0; cid < orderedRoots.Count; cid++) {
                int r = orderedRoots[cid];
                int clusterId = cid + 1;
                rootToClusterId[r] = clusterId;
                List<int> memberIndices = rootMembers[r];
                long cKeepId = memberIndices.Any(idx => parsedFiles[idx].Row.MediaFileId == keepFileId)
                    ? keepFileId
                    : normalizedStrategy == "earliest"
                        ? memberIndices
                            .OrderByDescending(idx => parsedFiles[idx].Row.IsPrimary)
                            .ThenBy(idx => string.IsNullOrEmpty(parsedFiles[idx].Row.CreatedAt) ? "9999" : parsedFiles[idx].Row.CreatedAt, StringComparer.Ordinal)
                            .ThenBy(idx => parsedFiles[idx].Row.MediaFileId)
                            .Select(idx => parsedFiles[idx].Row.MediaFileId)
                            .First()
                        : memberIndices
                            .OrderByDescending(idx => (long)parsedFiles[idx].Row.Width * parsedFiles[idx].Row.Height)
                            .ThenByDescending(idx => parsedFiles[idx].Row.FileSize)
                            .ThenByDescending(idx => parsedFiles[idx].HasSubtitle)
                            .ThenByDescending(idx => parsedFiles[idx].Row.IsPrimary)
                            .ThenBy(idx => string.IsNullOrEmpty(parsedFiles[idx].Row.CreatedAt) ? "9999" : parsedFiles[idx].Row.CreatedAt, StringComparer.Ordinal)
                            .ThenBy(idx => parsedFiles[idx].Row.MediaFileId)
                            .Select(idx => parsedFiles[idx].Row.MediaFileId)
                            .First();
                clusterKeepFileIds[r] = cKeepId;
            }

            bool hasAnyMultiMemberCluster = rootMembers.Values.Any(m => m.Count >= 2);
            var fileDtos = new List<MultiFileDuplicateFileDto>(parsedFiles.Count);
            for (int i = 0; i < fileCount; i++) {
                var p = parsedFiles[i];
                int root = FindClusterRoot(i);
                int clusterId = rootToClusterId[root];
                int clusterSize = rootMembers[root].Count;
                long clusterKeepId = clusterKeepFileIds[root];
                bool isKeep = p.Row.MediaFileId == keepFileId || (clusterSize >= 2 && p.Row.MediaFileId == clusterKeepId);
                var reasons = new List<string>(3);
                if (isKeep) {
                    if (movieBucket == "cross_edition" && p.EditionTier == maxTier && p.EditionTier >= 2)
                        reasons.Add(p.EditionTier == 3 ? "无码版本优先" : "AI-破解版本优先");
                    if (maxPixels > 0 && p.Row.Width * p.Row.Height == maxPixels) reasons.Add("分辨率最高");
                    if (maxSize > 0 && p.Row.FileSize == maxSize) reasons.Add("体积最大");
                    if (p.HasSubtitle) reasons.Add("含中文字幕");
                    if (p.Row.IsPrimary) reasons.Add("当前主文件");
                    if (reasons.Count == 0) reasons.Add("先入库");
                }
                bool fileHasSuspect = hasSuspectPart && p.HasExplicitPartMarker;
                bool isDistinctClip = movieBucket == "same_edition_dup" && clusterSize == 1;
                bool autoDelete = movieBucket == "same_edition_dup"
                    && !p.Row.IsReadOnlyLibrary
                    && (clusterSize >= 2
                        ? p.Row.MediaFileId != clusterKeepId
                        : false);
                string? clusterNote = movieBucket == "same_edition_dup"
                    ? clusterSize >= 2
                        ? (p.Row.MediaFileId == clusterKeepId ? $"簇 #{clusterId} 建议保留" : $"簇 #{clusterId} 同片重复副本")
                        : (hasAnyMultiMemberCluster
                            ? (p.HasExplicitPartMarker ? "独立分集 / 短片段（未勾选）" : "独立时长片段（未勾选，建议视觉复核）")
                            : (parsedFiles.Any(other =>
                                    other.Row.MediaFileId != p.Row.MediaFileId
                                    && string.Equals(other.EditionKey, p.EditionKey, StringComparison.Ordinal)
                                    && (p.Row.DurationSeconds <= 0 || other.Row.DurationSeconds <= 0))
                                ? "缺少时长信息，请人工或视觉复核"
                                : "时长差异较大，请人工或视觉复核"))
                    : null;
                fileDtos.Add(new(
                    MediaFileId: p.Row.MediaFileId,
                    LibraryId: p.Row.LibraryId,
                    LibraryName: p.Row.LibraryName,
                    IsReadOnlyLibrary: p.Row.IsReadOnlyLibrary,
                    FilePath: p.Row.FilePath,
                    FileName: p.Row.FileName,
                    FileSize: p.Row.FileSize,
                    ResolutionWidth: p.Row.Width,
                    ResolutionHeight: p.Row.Height,
                    DurationSeconds: p.Row.DurationSeconds,
                    IsPrimary: p.Row.IsPrimary,
                    PartIndex: p.Row.PartIndex,
                    Edition: p.EditionLabel,
                    EditionKey: p.EditionKey,
                    HasExplicitPartMarker: p.HasExplicitPartMarker,
                    HasSuspectPart: fileHasSuspect,
                    SuspectPartReason: fileHasSuspect ? groupSuspectReason : null,
                    CreatedAt: p.Row.CreatedAt,
                    RecommendedKeep: isKeep,
                    AutoSelectForDelete: autoDelete,
                    KeepReasons: reasons,
                    ClusterId: clusterId,
                    IsDistinctClip: isDistinctClip,
                    ClusterNote: clusterNote));
            }

            allGroups.Add(new(
                MovieId: movieId,
                Code: movieRows[0].Code,
                Title: movieRows[0].Title,
                Bucket: movieBucket,
                BucketLabel: bucketLabel,
                SameEditionSubType: sameEditionSubType,
                HasSuspectPart: hasSuspectPart,
                SuspectPartReason: groupSuspectReason,
                RecommendedKeepFileId: keepFileId,
                Files: fileDtos));
        }

        long sameEditionGroups = allGroups.LongCount(g => g.Bucket == "same_edition_dup");
        long crossEditionGroups = allGroups.LongCount(g => g.Bucket == "cross_edition");
        long suspectPartGroups = allGroups.LongCount(g => g.HasSuspectPart);
        long normalPartGroups = allGroups.LongCount(g => g.Bucket == "normal_parts");
        long actionableGroups = allGroups.LongCount(g => g.Bucket != "normal_parts" || g.HasSuspectPart);

        IEnumerable<MultiFileDuplicateGroupDto> filtered = normalizedBucket switch {
            "same_edition_dup" => allGroups.Where(g => g.Bucket == "same_edition_dup"),
            "cross_edition" => allGroups.Where(g => g.Bucket == "cross_edition"),
            "suspect_part" => allGroups.Where(g => g.HasSuspectPart),
            "normal_parts" => allGroups.Where(g => g.Bucket == "normal_parts"),
            _ => allGroups.Where(g => g.Bucket != "normal_parts" || g.HasSuspectPart),
        };
        if (normalizedEdition != "all") {
            filtered = filtered.Where(g => g.SameEditionSubType == normalizedEdition
                || g.Files.Any(f => f.EditionKey == normalizedEdition));
        }

        List<MultiFileDuplicateGroupDto> resultGroups = filtered
            .OrderBy(g => g.Bucket == "same_edition_dup" ? 0 : g.HasSuspectPart ? 1 : g.Bucket == "cross_edition" ? 2 : 3)
            .ThenBy(g => string.IsNullOrWhiteSpace(g.Code) ? g.Title : g.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.MovieId)
            .Take(limit)
            .ToList();

        long extraFiles = resultGroups.Sum(g => Math.Max(0, g.Files.Count(f => f.AutoSelectForDelete)));
        long reclaimBytes = resultGroups.Sum(g => g.Files.Where(f => f.AutoSelectForDelete).Sum(f => f.FileSize));

        return new(
            TotalGroups: allGroups.Count,
            SameEditionGroups: sameEditionGroups,
            CrossEditionGroups: crossEditionGroups,
            SuspectPartGroups: suspectPartGroups,
            NormalPartGroups: normalPartGroups,
            TotalExtraFiles: extraFiles,
            EstimatedReclaimBytes: reclaimBytes,
            Groups: resultGroups,
            ActionableGroups: actionableGroups);
    }

    private static bool AreMultiFilesLikelySameCluster(
        (MultiFileRawRow Row, string EditionLabel, string EditionKey, int EditionTier, bool HasSubtitle, int? ExplicitPartNumber, bool HasExplicitPartMarker) a,
        (MultiFileRawRow Row, string EditionLabel, string EditionKey, int EditionTier, bool HasSubtitle, int? ExplicitPartNumber, bool HasExplicitPartMarker) b)
    {
        double da = a.Row.DurationSeconds;
        double db = b.Row.DurationSeconds;
        bool bothPositive = da > 0 && db > 0;
        double diff = Math.Abs(da - db);
        double maxDur = Math.Max(da, db);
        bool veryCloseFullLength = bothPositive && da >= 600 && db >= 600 && (diff <= 15 || diff / maxDur <= 0.02);

        if (a.ExplicitPartNumber.HasValue && b.ExplicitPartNumber.HasValue) {
            if (a.ExplicitPartNumber.Value == b.ExplicitPartNumber.Value)
                return true;
            return veryCloseFullLength;
        }

        if (a.HasExplicitPartMarker != b.HasExplicitPartMarker) {
            return veryCloseFullLength;
        }

        // Neither has explicit part markers (or both lack part numbers).
        if (bothPositive) {
            return diff <= 15 || diff / maxDur <= 0.05;
        }

        string stemA = NormalizeCopyStem(Path.GetFileNameWithoutExtension(a.Row.FileName));
        string stemB = NormalizeCopyStem(Path.GetFileNameWithoutExtension(b.Row.FileName));
        return string.Equals(stemA, stemB, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeCopyStem(string stem)
    {
        string trimmed = stem.Trim();
        return System.Text.RegularExpressions.Regex.Replace(
            trimmed,
            @"(?:[\s_-]*\(\d+\)|[\s_-]*-\s*\d+|[\s_-]*(?:copy|副本|720p|1080p|4k|2160p))+$",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
    }

    private static string? ReadImageRootSetting(SqliteConnection connection)
    {
        try {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key='mediaStorage.rootPath'";
            string? raw = Convert.ToString(cmd.ExecuteScalar());
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try { return JsonSerializer.Deserialize<string>(raw); }
            catch (JsonException) { return raw.Trim().Trim('"'); }
        } catch {
            return null;
        }
    }

    private sealed record DuplicateRawCandidate(DuplicateMovieDto Item, long Favorite, double Rating, long Size, long Plays,
        string LastPlayed, int Pixels, int MetadataScore, bool RenamedByLmm, int TagCount);

    private static async Task<List<(string Rule, string Key, long Count, List<DuplicateRawCandidate> Items)>> ReadDuplicateGroupsRawAsync(
        SqliteConnection connection, string rule, string keyExpression, string from, string where, string movieIdExpression,
        int limit, bool hasIdentityColumns, bool hasAvailabilityColumn, bool hasEditionColumn)
    {
        var keys = new List<(string Key, long Count)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT {keyExpression} AS DuplicateKey, COUNT(DISTINCT {movieIdExpression}) AS DuplicateCount
                  FROM {from}
                 WHERE {where}
                 GROUP BY DuplicateKey
                HAVING COUNT(DISTINCT {movieIdExpression}) > 1
                 ORDER BY DuplicateCount DESC, DuplicateKey COLLATE NOCASE
                 LIMIT $limit
                """;
            command.Parameters.AddWithValueSafe("$limit", limit);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) keys.Add((reader.GetString(0), reader.GetInt64(1)));
        }
        if (keys.Count == 0) return [];

        string onlineCondition = hasAvailabilityColumn ? "COALESCE(vl.AvailabilityStatus,'Online')='Online'" : "1=1";
        string onlineOuterCondition = hasAvailabilityColumn ? "COALESCE(l.AvailabilityStatus,'Online')='Online'" : "1=1";
        string renamedExpression = hasIdentityColumns ? "COALESCE(f.RenamedByLmm,0)" : "0";
        string editionExpression = hasEditionColumn ? "COALESCE(f.Edition,'')" : "''";
        (string groupKeySelect, string condition) = rule switch {
            "code" => ("lower(trim(m.Code))", $"lower(trim(m.Code)) IN (SELECT value FROM json_each($keys)) AND EXISTS(SELECT 1 FROM MediaFiles vf LEFT JOIN Libraries vl ON vl.Id=vf.LibraryId WHERE vf.MovieId=m.Id AND vf.IsPrimary=1 AND vf.MediaType='Video' AND vf.ExistsState<>'Missing' AND {onlineCondition})"),
            "path" => ("lower(trim(f.NormalizedPath))", $"lower(trim(f.NormalizedPath)) IN (SELECT value FROM json_each($keys)) AND {onlineOuterCondition}"),
            _ => ("lower(trim(f.FileHash))", $"lower(trim(f.FileHash)) IN (SELECT value FROM json_each($keys)) AND {onlineOuterCondition}"),
        };

        var itemsByKey = new Dictionary<string, List<DuplicateRawCandidate>>(StringComparer.OrdinalIgnoreCase);
        var seenByKey = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT {groupKeySelect} AS GroupKey,
                       m.Id,COALESCE(m.Code,''),COALESCE(m.Title,''),COALESCE(f.FilePath,''),f.FileHash,COALESCE(m.ImportedAt,m.CreatedAt,''),
                       CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END,COALESCE(s.UserRating,0),COALESCE(f.FileSize,0),COALESCE(s.PlayCount,0),COALESCE(s.LastPlayedAt,''),
                       COALESCE(f.FileName,''),COALESCE(f.ResolutionWidth,0),COALESCE(f.ResolutionHeight,0),COALESCE(s.HasUserRating,0),
                       COALESCE(l.Name,f.SourceType,''),COALESCE(f.SourceType,''),
                       (CASE WHEN trim(COALESCE(m.Code,''))<>'' THEN 1 ELSE 0 END+
                        CASE WHEN trim(COALESCE(m.Title,''))<>'' THEN 1 ELSE 0 END+
                        CASE WHEN trim(COALESCE(m.ReleaseDate,''))<>'' THEN 1 ELSE 0 END+
                        CASE WHEN trim(COALESCE(m.Description,''))<>'' THEN 1 ELSE 0 END+
                        CASE WHEN EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=m.Id) THEN 1 ELSE 0 END+
                        CASE WHEN EXISTS(SELECT 1 FROM MovieTags mt WHERE mt.MovieId=m.Id) THEN 1 ELSE 0 END) AS MetadataScore,
                       {renamedExpression} AS RenamedByLmm,
                       {editionExpression} AS Edition,
                       COALESCE(m.IsScraped,0) AS IsScraped,
                       COALESCE((SELECT COUNT(*) FROM MovieTags mt WHERE mt.MovieId=m.Id),0) AS TagCount,
                       COALESCE(f.Id,0) AS MediaFileId,
                       COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0) AS DurationSeconds
                  FROM Movies m
                  LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.MediaType='Video' AND f.ExistsState<>'Missing' AND (f.IsPrimary=1 OR $rule<>'code')
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                  LEFT JOIN UserMovieState s ON s.MovieId=m.Id
                 WHERE {condition}
                 ORDER BY m.Code COLLATE NOCASE,m.Id,f.Id
                """;
            command.Parameters.AddWithValueSafe("$keys", JsonSerializer.Serialize(keys.Select(k => k.Key).ToArray()));
            command.Parameters.AddWithValueSafe("$rule", rule);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                string groupKey = reader.GetString(0);
                long id = reader.GetInt64(1);
                if (!seenByKey.TryGetValue(groupKey, out var seen)) seenByKey[groupKey] = seen = [];
                if (!seen.Add(id)) continue;
                int width = reader.GetInt32(13);
                int height = reader.GetInt32(14);
                int metadataScore = reader.GetInt32(18);
                bool renamedByLmm = hasIdentityColumns && reader.GetInt64(19) == 1;
                string filePath = reader.GetString(4);
                string fileName = reader.GetString(12);
                string code = reader.GetString(2);
                bool isScraped = reader.GetInt64(21) == 1;
                int tagCount = reader.GetInt32(22);
                long mediaFileId = reader.GetInt64(23);
                double durationSeconds = Convert.ToDouble(reader.GetValue(24), CultureInfo.InvariantCulture);
                string rawEdition = reader.GetString(20).Trim();
                string? edition = !string.IsNullOrWhiteSpace(rawEdition)
                    ? rawEdition
                    : FilenameSuffixTagService.DetectFileEdition(
                        string.IsNullOrWhiteSpace(filePath) ? fileName : filePath,
                        FilenameSuffixTagService.ExtractDedicatedFolderHint(filePath),
                        isScraped,
                        code).EditionLabel;
                var dto = new DuplicateMovieDto(id, code, reader.GetString(3), filePath, Text(reader, 5), reader.GetString(6),
                    "待选择", Array.Empty<string>(), fileName, reader.GetInt64(9), width, height, reader.GetInt64(7) == 1,
                    reader.GetDouble(8), reader.GetInt64(15) == 1, reader.GetString(16), reader.GetString(17), metadataScore, renamedByLmm, edition,
                    mediaFileId > 0 ? mediaFileId : null, durationSeconds);
                if (!itemsByKey.TryGetValue(groupKey, out var list)) itemsByKey[groupKey] = list = [];
                list.Add(new DuplicateRawCandidate(dto, reader.GetInt64(7), reader.GetDouble(8), reader.GetInt64(9), reader.GetInt64(10), reader.GetString(11), width * height, metadataScore, renamedByLmm, tagCount));
            }
        }
        return keys.Select(entry => (rule, entry.Key, entry.Count, itemsByKey.GetValueOrDefault(entry.Key) ?? [])).ToList();
    }

    private static IReadOnlyList<string> DuplicateRecommendationReasons(
        (DuplicateMovieDto Item, long Favorite, double Rating, long Size, long Plays, string LastPlayed, int Pixels, int MetadataScore, bool RenamedByLmm, bool FilePresent, bool HasValidVisual, int TagCount) candidate,
        int maxPixels,
        long maxSize,
        int maxMetadata,
        int maxTagCount)
    {
        var reasons = new List<string>();
        if (candidate.RenamedByLmm) reasons.Add("已由 LMM 重命名/整理");
        if (candidate.FilePresent) reasons.Add("文件当前可访问");
        if (candidate.HasValidVisual) reasons.Add("有封面/截图");
        if (candidate.Pixels > 0 && candidate.Pixels == maxPixels) reasons.Add("分辨率最高");
        if (candidate.Size > 0 && candidate.Size == maxSize) reasons.Add("文件最大");
        if (candidate.Favorite == 1) reasons.Add("收藏");
        if (candidate.Item.UserRatingSet) reasons.Add("已评分");
        if (candidate.TagCount > 0 && candidate.TagCount == maxTagCount) reasons.Add("标签更完整");
        if (candidate.MetadataScore > 0 && candidate.MetadataScore == maxMetadata) reasons.Add("元数据更完整");
        return reasons.Count == 0 ? new[] { "排序优先" } : reasons;
    }

    public static async Task<MovieDetailDto?> ReadMovieAsync(string databasePath, string bridgeUrl, long movieId, IMovieNumberExtractor? extractor = null)
    {
        await using var connection = await OpenAsync(databasePath);
        string detailImageSource = await ReadImageSourceSettingAsync(connection, databasePath, "movieWall.detailImageSource", "fanart");
        bool hasDirectors = await TableExistsCachedAsync(connection, databasePath, "Directors") && await TableExistsCachedAsync(connection, databasePath, "MovieDirectors");
        bool hasNfoDocuments = await TableExistsCachedAsync(connection, databasePath, "NfoDocuments");
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection);
        HashSet<long> ignoredIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection);
        (long Id,string? Code,string? Title,string? Original,string? Release,long Duration,string? Description,double Provider,bool Scraped,string Status,string? Nfo,string? Imported,string Updated,bool Favorite,double Rating,bool RatingSet,long Plays,string? LastPlayed,long Position,string? Notes,long CoverRevision)? movie = null;
        MetadataStatusDto? metadataStatus = null;
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"""
                SELECT m.Id,m.Code,m.Title,m.OriginalTitle,m.ReleaseDate,m.DurationSeconds,m.Description,COALESCE(m.ProviderRating,0),m.IsScraped,m.ScrapeStatus,m.NfoPath,m.ImportedAt,m.UpdatedAt,
                       CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END,COALESCE(s.UserRating,0),COALESCE(s.HasUserRating,0),COALESCE(s.PlayCount,0),s.LastPlayedAt,COALESCE(s.LastPositionSeconds,0),s.Notes,
                       COALESCE((SELECT MAX(i.Id) FROM Images i WHERE i.MovieId=m.Id),0),
                       {MetadataColumnsSql(hasDirectors, hasNfoDocuments)}
                  FROM Movies m LEFT JOIN UserMovieState s ON s.MovieId=m.Id WHERE m.Id=$id
                """;
            command.Parameters.AddWithValueSafe("$id", movieId);
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync()) {
                movie = (reader.GetInt64(0),Text(reader,1),Text(reader,2),Text(reader,3),Text(reader,4),reader.GetInt64(5),Text(reader,6),reader.GetDouble(7),reader.GetInt64(8)==1,reader.GetString(9),Text(reader,10),Text(reader,11),reader.GetString(12),reader.GetInt64(13)==1,reader.GetDouble(14),reader.GetInt64(15)==1,reader.GetInt64(16),Text(reader,17),reader.GetInt64(18),Text(reader,19),reader.GetInt64(20));
                metadataStatus = MetadataStatusFromReader(reader, 21, enabledFields, ignoredIds.Contains(reader.GetInt64(0)));
            }
        }
        if (movie is null) return null;
        var value = movie.Value;
        string? sourceUrl = await ReadSourceUrlAsync(connection, databasePath, value.Id);
        var files = new List<MediaFileDto>();
        bool hasLibraryType = await HasColumnCachedAsync(connection, databasePath, "Libraries", "LibraryType");
        bool hasIsFolder = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        bool hasIsReadOnlySidecar = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsReadOnlySidecar");
        string? primaryLibraryType = null;
        bool primaryIsFolder = false;
        bool primaryIsReadOnlySidecar = false;
        await using (var command = connection.CreateCommand()) {
            bool hasIdentityColumns = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "RenamedByLmm");
            bool hasPartIndex = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "PartIndex");
            bool hasEdition = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "Edition");
            bool hasFolderRelativePath = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "FolderRelativePath");
            bool hasResolution = await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "ResolutionWidth")
                && await HasColumnCachedAsync(connection, databasePath, "MediaFiles", "ResolutionHeight");
            string identitySelect = hasIdentityColumns ? ",f.FileHash,COALESCE(f.RenamedByLmm,0),f.OriginalFileName,f.ManagedFileName" : ",f.FileHash,0,NULL,NULL";
            string partSelect = hasPartIndex ? ",f.PartIndex" : ",NULL";
            string editionSelect = hasEdition ? ",f.Edition" : ",NULL";
            string relativeSelect = hasFolderRelativePath ? ",f.FolderRelativePath" : ",NULL";
            string resolutionSelect = hasResolution ? ",COALESCE(f.ResolutionWidth,0),COALESCE(f.ResolutionHeight,0)" : ",0,0";
            string librarySelect = hasLibraryType ? ",l.LibraryType" : ",NULL";
            string folderSelect = hasIsFolder ? ",COALESCE(l.IsFolder,0)" : ",0";
            string readOnlySelect = hasIsReadOnlySidecar ? ",COALESCE(l.IsReadOnlySidecar,0)" : ",0";
            string libraryJoin = (hasLibraryType || hasIsFolder || hasIsReadOnlySidecar) ? " LEFT JOIN Libraries l ON l.Id=f.LibraryId" : "";
            string partOrder = hasPartIndex ? "COALESCE(f.PartIndex,2147483647)" : "CASE WHEN 1=1 THEN 2147483647 END";
            command.CommandText = $"SELECT f.Id,f.FilePath,f.FileName,f.Extension,f.FileSize{resolutionSelect},f.SourceType,f.ExistsState,f.IsPrimary{identitySelect}{partSelect}{editionSelect}{relativeSelect}{librarySelect}{folderSelect},COALESCE(f.DurationSeconds,0){readOnlySelect},COALESCE(f.LibraryId,0) FROM MediaFiles f{libraryJoin} WHERE f.MovieId=$id ORDER BY f.IsPrimary DESC,{partOrder},f.Id";
            command.Parameters.AddWithValueSafe("$id", movieId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                bool isPrimary = reader.GetInt64(9) == 1;
                if (isPrimary && primaryLibraryType is null) {
                    primaryLibraryType = Text(reader, 17);
                    primaryIsFolder = reader.GetInt64(18) == 1;
                    primaryIsReadOnlySidecar = reader.GetInt64(20) == 1;
                }
                files.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),Text(reader,3),reader.GetInt64(4),reader.GetString(7),reader.GetString(8),isPrimary,Text(reader,10),reader.GetInt64(11)==1,Text(reader,12),Text(reader,13),reader.IsDBNull(14) ? null : Convert.ToInt32(reader.GetInt64(14)),Text(reader,15),Text(reader,16),reader.GetInt32(5),reader.GetInt32(6),reader.GetInt64(19),reader.GetInt64(21)));
            }
        }
        string resolvedLibraryType = MediaLibraryType.ResolveEffectiveTypeName(primaryLibraryType, primaryIsFolder, primaryIsReadOnlySidecar);
        bool standardLibrary = string.Equals(resolvedLibraryType, "Standard", StringComparison.OrdinalIgnoreCase);
        MovieNumberExtractionResult? recognition = extractor is null || files.Count == 0 || !standardLibrary ? null : extractor.Extract(files[0].FileName);

        // Load all 6 entity relation lists in one UNION ALL round-trip instead of 6+ queries.
        var actors = new List<NamedDto>();
        var directors = new List<NamedDto>();
        var tags = new List<NamedDto>();
        var genres = new List<NamedDto>();
        var studios = new List<NamedDto>();
        var series = new List<NamedDto>();
        bool hasEntityFavorites = await TableExistsCachedAsync(connection, databasePath, "UserEntityFavorites");
        string actorFav = hasEntityFavorites ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=e.Id)" : "0";
        string genreFav = hasEntityFavorites ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='genre' AND f.EntityId=e.Id)" : "0";
        string studioFav = hasEntityFavorites ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='studio' AND f.EntityId=e.Id)" : "0";
        string directorFav = hasEntityFavorites ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='director' AND f.EntityId=e.Id)" : "0";
        string seriesFav = hasEntityFavorites ? "EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='series' AND f.EntityId=e.Id)" : "0";
        await using (var relCmd = connection.CreateCommand()) {
            var unionParts = new List<string>(6) {
                $"SELECT 'A' AS Kind, e.Id, e.Name, {actorFav} AS IsFavorite FROM Actors e JOIN MovieActors r ON r.ActorId=e.Id WHERE r.MovieId=$id",
                "SELECT 'T' AS Kind, e.Id, e.Name, 0 AS IsFavorite FROM Tags e JOIN MovieTags r ON r.TagId=e.Id WHERE r.MovieId=$id",
                $"SELECT 'G' AS Kind, e.Id, e.Name, {genreFav} AS IsFavorite FROM Genres e JOIN MovieGenres r ON r.GenreId=e.Id WHERE r.MovieId=$id",
                $"SELECT DISTINCT 'S' AS Kind, e.Id, e.Name, {studioFav} AS IsFavorite FROM Studios e JOIN MovieStudios r ON r.StudioId=e.Id WHERE r.MovieId=$id",
                $"SELECT 'R' AS Kind, e.Id, e.Name, {seriesFav} AS IsFavorite FROM Series e JOIN MovieSeries r ON r.SeriesId=e.Id WHERE r.MovieId=$id",
            };
            if (hasDirectors)
                unionParts.Add($"SELECT 'D' AS Kind, e.Id, e.Name, {directorFav} AS IsFavorite FROM Directors e JOIN MovieDirectors r ON r.DirectorId=e.Id WHERE r.MovieId=$id");
            relCmd.CommandText = $"SELECT Kind, Id, Name, IsFavorite FROM ({string.Join(" UNION ALL ", unionParts)}) ORDER BY Kind, Name";
            relCmd.Parameters.AddWithValueSafe("$id", movieId);
            await using var reader = await relCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                var dto = new NamedDto(reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3) == 1);
                switch (reader.GetString(0)) {
                    case "A": actors.Add(dto); break;
                    case "D": directors.Add(dto); break;
                    case "T": tags.Add(dto); break;
                    case "G": genres.Add(dto); break;
                    case "S": studios.Add(dto); break;
                    case "R": series.Add(dto); break;
                }
            }
        }

        SyncFailureSummary? lastSyncFailure = standardLibrary ? await ReadLastSyncFailureAsync(connection, databasePath, value.Id) : null;
        return new(value.Id,value.Code,value.Title,value.Original,value.Release,value.Duration,value.Description,value.Provider,value.Scraped,value.Status,value.Nfo,value.Imported,value.Updated,value.Favorite,value.Rating,value.RatingSet,value.Plays,value.LastPlayed,value.Position,value.Notes,value.CoverRevision > 0?$"{bridgeUrl}/api/images/{movieId}/primary?source={detailImageSource}&v={value.CoverRevision}":null,
            sourceUrl,metadataStatus!,files,actors,directors,tags,genres,studios,series,recognition,resolvedLibraryType,lastSyncFailure);
    }

    private static async Task<SyncFailureSummary?> ReadLastSyncFailureAsync(SqliteConnection connection, string databasePath, long movieId)
    {
        bool hasDismissals = await TableExistsCachedAsync(connection, databasePath, "TaskHistoryDismissals");
        string dismissalFilter = hasDismissals ? $" AND {VisibleTaskHistory}" : "";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, Status, ErrorMessage, COALESCE(CompletedAt, UpdatedAt)
              FROM Tasks
             WHERE CurrentMovieId=$id
               AND TaskType='Sync'
               AND Status IN ('Completed','CompletedWithWarnings','CompletedWithErrors','Failed','NoResult','Blocked'){dismissalFilter}
             ORDER BY Id DESC
             LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$id", movieId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        long taskId = reader.GetInt64(0);
        string status = reader.GetString(1);
        if (status is not ("Failed" or "NoResult" or "Blocked" or "CompletedWithErrors"))
            return null;
        string? error = Text(reader, 2);
        string? failedAt = Text(reader, 3);
        return MetadataSyncFailureCatalog.Classify(status, error, failedAt: failedAt, taskId: taskId);
    }

    private static async Task<string?> ReadSourceUrlAsync(SqliteConnection connection, string databasePath, long movieId)
    {
        if (!await TableExistsCachedAsync(connection, databasePath, "ExternalIds")) return null;
        var ids = new List<(string Provider, string ExternalId)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT Provider,ExternalId
                  FROM ExternalIds
                 WHERE EntityType='Movie' AND EntityId=$id
                 ORDER BY CASE WHEN lower(Provider) LIKE '%:url' THEN 0 WHEN ExternalId LIKE 'http%' THEN 1 ELSE 2 END, Id DESC
                """;
            command.Parameters.AddWithValueSafe("$id", movieId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) ids.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach ((_, string externalId) in ids)
            if (IsPublicSourceUrl(externalId)) return externalId;
        foreach ((_, string externalId) in ids)
            if (Uri.IsWellFormedUriString(externalId, UriKind.Absolute)) return externalId;
        foreach ((string provider, string externalId) in ids) {
            string? url = SourceUrlFromExternalId(provider, externalId);
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }
        return null;
    }

    private static bool IsPublicSourceUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)) return false;
        return !uri.IsLoopback && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static string? SourceUrlFromExternalId(string provider, string externalId)
    {
        string id = externalId.Trim();
        if (id.Length == 0) return null;
        string key = provider.Trim().ToLowerInvariant();
        if (key is "fanza" or "dmm") return $"https://www.dmm.co.jp/mono/dvd/-/detail/=/cid={Uri.EscapeDataString(id)}/";
        if (key is "javbus" or "bus") return $"https://www.javbus.com/{Uri.EscapeDataString(id)}";
        if (key is "fc2" or "fc2hub") {
            string digits = new string(id.Where(char.IsDigit).ToArray());
            return digits.Length > 0 ? $"https://adult.contents.fc2.com/article/{digits}/" : null;
        }
        if (key is "mgs") return $"https://www.mgstage.com/product/product_detail/{Uri.EscapeDataString(id)}/";
        if (key is "jav321") return $"https://www.jav321.com/video/{Uri.EscapeDataString(id.ToLowerInvariant())}";
        if (key is "tokyo-hot") return $"https://my.tokyo-hot.com/product/{Uri.EscapeDataString(id)}/";
        return null;
    }

    public static async Task<ActorDetailDto?> ReadActorAsync(string databasePath, long actorId)
    {
        await using var connection = await OpenAsync(databasePath);
        bool hasCategory = await HasColumnCachedAsync(connection, databasePath, "Actors", "CategoryId")
            && await HasColumnCachedAsync(connection, databasePath, "Actors", "Source");
        bool hasAvatarState = await HasColumnCachedAsync(connection, databasePath, "Actors", "AvatarFetchStatus")
            && await HasColumnCachedAsync(connection, databasePath, "Actors", "AvatarFetchReason");
        bool hasExtended0043 = await HasColumnCachedAsync(connection, databasePath, "Actors", "Measurements");
        bool hasFieldSources = await HasColumnCachedAsync(connection, databasePath, "Actors", "ProfileFieldSourcesJson");
        bool hasEntityFavorites = await TableExistsCachedAsync(connection, databasePath, "UserEntityFavorites");
        await using var command = connection.CreateCommand();
        string categoryCols = hasCategory ? ",Source,CategoryId" : ",NULL,NULL";
        string avatarCols = hasAvatarState ? ",AvatarFetchStatus,AvatarFetchReason" : ",NULL,NULL";
        string extendedCols = hasExtended0043 ? ",Measurements,BloodType,DebutDate,SourceUrl" : ",NULL,NULL,NULL,NULL";
        string sourcesCol = hasFieldSources ? ",ProfileFieldSourcesJson" : ",NULL";
        string favCol = hasEntityFavorites ? ",EXISTS(SELECT 1 FROM UserEntityFavorites f WHERE f.EntityType='actor' AND f.EntityId=Actors.Id)" : ",0";
        command.CommandText = $"SELECT Id,Name,Alias,Gender,BirthDate,Description,HeightCm,Cup,BirthPlace,ActivityPeriod{categoryCols}{avatarCols}{extendedCols}{sourcesCol}{favCol} FROM Actors WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", actorId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new(reader.GetInt64(0), reader.GetString(1), Text(reader, 2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
            ActorProfileService.SanitizeStoredDate(Text(reader, 4)), Text(reader, 5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6), Text(reader, 7), Text(reader, 8), Text(reader, 9),
            hasCategory ? Text(reader, 10) : null,
            hasCategory && !reader.IsDBNull(11) ? reader.GetInt64(11) : null,
            hasAvatarState ? Text(reader, 12) : null,
            hasAvatarState ? Text(reader, 13) : null,
            hasExtended0043 ? Text(reader, 14) : null,
            hasExtended0043 ? Text(reader, 15) : null,
            hasExtended0043 ? ActorProfileService.SanitizeStoredDate(Text(reader, 16)) : null,
            hasExtended0043 ? Text(reader, 17) : null,
            hasFieldSources ? ActorProfileService.ParseFieldSources(Text(reader, 18)) : null,
            !reader.IsDBNull(19) && reader.GetInt64(19) == 1);
    }

    public static async Task<NeighborsDto> ReadNeighborsAsync(string databasePath, long movieId, string search, string sort)
        => await ReadNeighborsAsync(databasePath, movieId, search, null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, sort);

    public static async Task<NeighborsDto> ReadNeighborsAsync(string databasePath, long movieId,
        string query, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? seriesId, bool? favorite, bool? watched, double ratingMin, string ratingFilter, string metadata,
        string fileStatus, string metadataStatus, long? libraryId, string sort, long? genreId = null, long? studioId = null, string imageStatus = "all", int? recentDays = null, int? playedWithinDays = null)
    {
        await using var connection = await OpenAsync(databasePath);
        AdvancedSearchPlan plan = await BuildAdvancedSearchPlanAsync(databasePath, query, actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite, watched,
            ratingMin, ratingFilter, metadata, fileStatus, metadataStatus, libraryId, sort, genreId, studioId, existingConnection: connection, imageStatus: imageStatus, recentDays: recentDays, playedWithinDays: playedWithinDays);
        if (TryBuildNeighborKeyset(sort, out string keyExpr, out bool nocase, out bool numeric, out bool ascending)) {
            return await ReadNeighborsKeysetAsync(connection, movieId, plan, keyExpr, nocase, numeric, ascending);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH ordered AS (
                SELECT m.Id, ROW_NUMBER() OVER (ORDER BY {FilePresenceOrderPrefix(plan.FilePresenceFirst)}{plan.OrderBy}) AS rn
                FROM Movies m
                LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                LEFT JOIN UserMovieState s ON s.MovieId=m.Id
                WHERE {plan.Condition}
                GROUP BY m.Id
            ), current AS (SELECT rn FROM ordered WHERE Id=$id)
            SELECT
                (SELECT Id FROM ordered WHERE rn=(SELECT rn-1 FROM current)),
                (SELECT Id FROM ordered WHERE rn=(SELECT rn+1 FROM current))
            """;
        command.Parameters.AddWithValueSafe("$id", movieId);
        foreach ((string name, object value) in plan.Parameters) command.Parameters.AddWithValueSafe(name, value);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return new(null, null);
        return new(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    private static bool TryBuildNeighborKeyset(string? sort, out string keyExpr, out bool nocase, out bool numeric, out bool ascending)
    {
        string rawSort = (sort ?? "newest").ToLowerInvariant();
        string sortKey = rawSort.Split(':', 2)[0];
        ascending = rawSort.EndsWith(":asc", StringComparison.Ordinal)
            || (!rawSort.EndsWith(":desc", StringComparison.Ordinal) && sortKey is "code" or "title");
        switch (sortKey) {
            case "code": keyExpr = "m.Code"; nocase = true; numeric = false; return true;
            case "title": keyExpr = "m.Title"; nocase = true; numeric = false; return true;
            case "release": keyExpr = "m.ReleaseDate"; nocase = false; numeric = false; return true;
            case "rating": keyExpr = "s.UserRating"; nocase = false; numeric = true; return true;
            case "newest":
            case "": keyExpr = "m.ImportedAt"; nocase = false; numeric = false; return true;
            default: keyExpr = ""; nocase = false; numeric = false; return false;
        }
    }

    private static async Task<NeighborsDto> ReadNeighborsKeysetAsync(SqliteConnection connection, long movieId,
        AdvancedSearchPlan plan, string keyExpr, bool nocase, bool numeric, bool ascending)
    {
        string presenceExpr = FilePresenceOrderSql(plan.FilePresenceFirst);
        bool needsMediaJoin = plan.FilePresenceFirst || ReferencesAlias(plan.Condition, "f");
        bool needsStateJoin = ReferencesAlias(plan.Condition, "s") || keyExpr.StartsWith("s.", StringComparison.Ordinal);
        string fromJoin = "FROM Movies m"
            + (needsMediaJoin ? " LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'" : "")
            + (needsStateJoin ? " LEFT JOIN UserMovieState s ON s.MovieId=m.Id" : "");

        long curPresence;
        long curNotNull;
        object curVal;
        await using (var currentCmd = connection.CreateCommand()) {
            string valSelect = numeric ? $"COALESCE({keyExpr}, 0.0)" : $"COALESCE({keyExpr}, '')";
            string groupBy = needsMediaJoin ? " GROUP BY m.Id" : "";
            currentCmd.CommandText = $"SELECT {presenceExpr}, CASE WHEN {keyExpr} IS NULL THEN 0 ELSE 1 END, {valSelect} {fromJoin} WHERE m.Id=$id AND ({plan.Condition}){groupBy} LIMIT 1";
            currentCmd.Parameters.AddWithValueSafe("$id", movieId);
            foreach ((string name, object value) in plan.Parameters) currentCmd.Parameters.AddWithValueSafe(name, value);
            await using var reader = await currentCmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return new(null, null);
            curPresence = reader.GetInt64(0);
            curNotNull = reader.GetInt64(1);
            curVal = numeric ? (object)reader.GetDouble(2) : reader.GetString(2);
        }

        async Task<long?> FetchOneAsync(string boundCondition, string orderBy) {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT m.Id {fromJoin} WHERE ({plan.Condition}) AND m.Id<>$id AND {boundCondition} ORDER BY {orderBy} LIMIT 1";
            cmd.Parameters.AddWithValueSafe("$id", movieId);
            cmd.Parameters.AddWithValueSafe("$curPresence", curPresence);
            cmd.Parameters.AddWithValueSafe("$curNotNull", curNotNull);
            cmd.Parameters.AddWithValueSafe("$curVal", curVal);
            foreach ((string name, object value) in plan.Parameters) cmd.Parameters.AddWithValueSafe(name, value);
            object? scalar = await cmd.ExecuteScalarAsync();
            return scalar is null or DBNull ? null : Convert.ToInt64(scalar);
        }

        // Fast index-seek path when file presence is not part of the primary sort:
        // avoid COALESCE/CASE wrappers so SQLite seeks IX_Movies_ImportedAt_Id / IX_Movies_Code directly.
        if (!plan.FilePresenceFirst) {
            string rawCol = nocase ? $"{keyExpr} COLLATE NOCASE" : keyExpr;
            string orderAsc = $"{rawCol} ASC, m.Id ASC";
            string orderDesc = $"{rawCol} DESC, m.Id DESC";
            if (curNotNull == 1) {
                string ltCond = nocase
                    ? $"({keyExpr} IS NOT NULL AND ({rawCol} < $curVal OR ({rawCol} = $curVal AND m.Id < $id)))"
                    : $"({keyExpr} IS NOT NULL AND ({keyExpr}, m.Id) < ($curVal, $id))";
                string gtCond = nocase
                    ? $"({keyExpr} IS NOT NULL AND ({rawCol} > $curVal OR ({rawCol} = $curVal AND m.Id > $id)))"
                    : $"({keyExpr} IS NOT NULL AND ({keyExpr}, m.Id) > ($curVal, $id))";
                long? prev = ascending
                    ? await FetchOneAsync(ltCond, orderDesc) ?? await FetchOneAsync($"{keyExpr} IS NULL", "m.Id DESC")
                    : await FetchOneAsync(gtCond, orderAsc);
                long? next = ascending
                    ? await FetchOneAsync(gtCond, orderAsc)
                    : await FetchOneAsync(ltCond, orderDesc) ?? await FetchOneAsync($"{keyExpr} IS NULL", "m.Id DESC");
                return new(prev, next);
            } else {
                // Current row has NULL sort key (sorts first in ASC, last in DESC).
                long? prev = ascending
                    ? await FetchOneAsync($"{keyExpr} IS NULL AND m.Id < $id", "m.Id DESC")
                    : await FetchOneAsync($"{keyExpr} IS NULL AND m.Id > $id", "m.Id ASC")
                        ?? await FetchOneAsync($"{keyExpr} IS NOT NULL", orderAsc);
                long? next = ascending
                    ? await FetchOneAsync($"{keyExpr} IS NULL AND m.Id > $id", "m.Id ASC")
                        ?? await FetchOneAsync($"{keyExpr} IS NOT NULL", orderAsc)
                    : await FetchOneAsync($"{keyExpr} IS NULL AND m.Id < $id", "m.Id DESC");
                return new(prev, next);
            }
        }

        string cmpExpr = numeric ? $"COALESCE({keyExpr}, 0.0)" : (nocase ? $"COALESCE({keyExpr}, '') COLLATE NOCASE" : $"COALESCE({keyExpr}, '')");
        string notNullExpr = $"CASE WHEN {keyExpr} IS NULL THEN 0 ELSE 1 END";
        // For "before" in overall order: presence is ALWAYS ascending (0 before 1),
        // while (notNull, val, id) follows ascending/descending.
        string keyBefore = ascending
            ? $"(({notNullExpr} < $curNotNull) OR ({notNullExpr} = $curNotNull AND {cmpExpr} < $curVal) OR ({notNullExpr} = $curNotNull AND {cmpExpr} = $curVal AND m.Id < $id))"
            : $"(({notNullExpr} > $curNotNull) OR ({notNullExpr} = $curNotNull AND {cmpExpr} > $curVal) OR ({notNullExpr} = $curNotNull AND {cmpExpr} = $curVal AND m.Id > $id))";
        string keyAfter = ascending
            ? $"(({notNullExpr} > $curNotNull) OR ({notNullExpr} = $curNotNull AND {cmpExpr} > $curVal) OR ({notNullExpr} = $curNotNull AND {cmpExpr} = $curVal AND m.Id > $id))"
            : $"(({notNullExpr} < $curNotNull) OR ({notNullExpr} = $curNotNull AND {cmpExpr} < $curVal) OR ({notNullExpr} = $curNotNull AND {cmpExpr} = $curVal AND m.Id < $id))";

        string beforeCond = $"(({presenceExpr} < $curPresence) OR ({presenceExpr} = $curPresence AND {keyBefore}))";
        string afterCond = $"(({presenceExpr} > $curPresence) OR ({presenceExpr} = $curPresence AND {keyAfter}))";

        string prevOrder = $"{presenceExpr} DESC,{notNullExpr} {(ascending ? "DESC" : "ASC")},{cmpExpr} {(ascending ? "DESC" : "ASC")},m.Id {(ascending ? "DESC" : "ASC")}";
        string nextOrder = $"{presenceExpr} ASC,{notNullExpr} {(ascending ? "ASC" : "DESC")},{cmpExpr} {(ascending ? "ASC" : "DESC")},m.Id {(ascending ? "ASC" : "DESC")}";

        long? prevId = await FetchOneAsync(beforeCond, prevOrder);
        long? nextId = await FetchOneAsync(afterCond, nextOrder);
        return new(prevId, nextId);
    }

    private static async Task<List<MediaCardDto>> ReadCardsAsync(SqliteConnection connection, string bridgeUrl, string orderBy, int limit,
        bool playedOnly, bool allowNetworkAccess = true, CancellationToken token = default, string globalCoverCropMode = "AutoFace", bool hasCoverCropSettings = false)
    {
        string metadataColumns = MetadataColumnsSql(
            await HasDirectorsAsync(connection),
            await TableExistsAsync(connection, "NfoDocuments"),
            allowNetworkAccess);
        const string validCoverImageSql = "EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND trim(COALESCE(i.FilePath,''))<>'' AND COALESCE(i.ValidationStatus,'') NOT IN ('Missing','Corrupt','Invalid') AND i.ImageType<>'GIF')";
        string displayCover = await TableExistsAsync(connection, "GeneratedCoverInfo")
            ? $"({validCoverImageSql} OR EXISTS(SELECT 1 FROM GeneratedCoverInfo g WHERE g.MovieId=m.Id AND trim(COALESCE(g.GeneratedCoverPath,''))<>''))"
            : validCoverImageSql;
        string coverCropJoin = hasCoverCropSettings ? " LEFT JOIN MovieCoverCropSettings cc ON cc.MovieId=m.Id" : "";
        string coverCropColumns = hasCoverCropSettings ? "cc.CoverCropMode,cc.CoverFocusX,cc.CoverFocusY,cc.CoverVersion" : "NULL,NULL,NULL,NULL";
        bool hasLibraryType = await HasColumnCachedAsync(connection, connection.DataSource, "Libraries", "LibraryType");
        bool hasIsFolder = await HasColumnCachedAsync(connection, connection.DataSource, "Libraries", "IsFolder");
        bool hasIsReadOnlySidecar = await HasColumnCachedAsync(connection, connection.DataSource, "Libraries", "IsReadOnlySidecar");
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibraryType, hasIsFolder, hasIsReadOnlySidecar);
        await using var command=connection.CreateCommand();
        string playedFilter = playedOnly
            ? "COALESCE(s.PlayCount,0)>0 AND s.LastPlayedAt IS NOT NULL AND datetime(s.LastPlayedAt) >= $playedSince"
            : "1=1";
        command.CommandText=$"""
            SELECT m.Id,COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(m.Title,''),COALESCE(f.FilePath,''),
                   COALESCE(s.UserRating,0),CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END,COALESCE(m.ReleaseDate,''),COALESCE(m.ImportedAt,m.CreatedAt,''),{displayCover},
                   {metadataColumns},
                   {coverCropColumns},
                   COALESCE((SELECT MAX(i.Id) FROM Images i WHERE i.MovieId=m.Id AND i.FilePath IS NOT NULL),0),
                   {libTypeExpr}
              FROM Movies m LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' LEFT JOIN Libraries l ON l.Id=f.LibraryId LEFT JOIN UserMovieState s ON s.MovieId=m.Id{coverCropJoin}
             WHERE EXISTS(SELECT 1 FROM MediaFiles vf WHERE vf.MovieId=m.Id AND vf.MediaType='Video' AND COALESCE(vf.ExistsState,'')<>'Missing') AND {playedFilter} ORDER BY {orderBy} LIMIT $limit
            """;
        if (playedOnly) command.Parameters.AddWithValueSafe("$playedSince", DateTimeOffset.UtcNow.AddDays(-30).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection, token);
        HashSet<long> ignoredMovieIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection, token);
        command.Parameters.AddWithValueSafe("$limit",limit);
        var items=new List<MediaCardDto>(); await using var reader=await command.ExecuteReaderAsync(token); while(await reader.ReadAsync(token)) items.Add(Card(reader,bridgeUrl,"poster", globalCoverCropMode: globalCoverCropMode, coverRevisionColumn: 9 + 17 + 4, enabledFields: enabledFields, ignoredMovieIds: ignoredMovieIds, coverCropStart: 9 + 17, libraryTypeColumn: 9 + 17 + 5)); return items;
    }
    private static bool ReferencesAlias(string sql, string alias)
    {
        string needle = alias + ".";
        int index = 0;
        while ((index = sql.IndexOf(needle, index, StringComparison.Ordinal)) >= 0) {
            if (index == 0 || (!char.IsLetterOrDigit(sql[index - 1]) && sql[index - 1] != '_'))
                return true;
            index += needle.Length;
        }
        return false;
    }

    private static async Task<MediaPageDto> ReadFilteredCardsAsync(string databasePath, string bridgeUrl,
        string condition, IReadOnlyList<(string Name,object Value)> parameters, string orderBy, int limit, int offset,
        bool filePresenceFirst = true, bool splitPageQuery = false, CancellationToken token = default, long? knownTotal = null,
        SqliteConnection? existingConnection = null)
    {
        await using var ownedConnection = existingConnection is null ? await OpenAsync(databasePath) : null;
        var connection = existingConnection ?? ownedConnection!;
        string cardImageSource = await ReadImageSourceSettingAsync(connection, databasePath, "movieWall.wallImageSource", "poster");
        string globalCoverCropMode = await ReadCoverCropModeSettingAsync(connection, databasePath);
        bool hasCoverCropSettings = await TableExistsCachedAsync(connection, databasePath, "MovieCoverCropSettings");
        const string validCoverImageSql = "EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND trim(COALESCE(i.FilePath,''))<>'' AND COALESCE(i.ValidationStatus,'') NOT IN ('Missing','Corrupt','Invalid') AND i.ImageType<>'GIF')";
        string displayCover = await TableExistsCachedAsync(connection, databasePath, "GeneratedCoverInfo")
            ? $"({validCoverImageSql} OR EXISTS(SELECT 1 FROM GeneratedCoverInfo g WHERE g.MovieId=m.Id AND trim(COALESCE(g.GeneratedCoverPath,''))<>''))"
            : validCoverImageSql;
        bool hasDirectors = await TableExistsCachedAsync(connection, databasePath, "Directors") && await TableExistsCachedAsync(connection, databasePath, "MovieDirectors");
        bool hasNfoDocuments = await TableExistsCachedAsync(connection, databasePath, "NfoDocuments");
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection, token);
        HashSet<long> ignoredMovieIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection, token);
        string metadataColumns = MetadataColumnsSql(hasDirectors, hasNfoDocuments, allowNetworkAccess: false);
        string orderPrefix = FilePresenceOrderPrefix(filePresenceFirst);
        bool needsMediaJoinForFilter = filePresenceFirst || ReferencesAlias(condition, "f");
        bool needsStateJoinForFilter = ReferencesAlias(condition, "s");
        bool needsStateJoinForOrder = ReferencesAlias(orderBy, "s");
        string countFrom = "FROM Movies m"
            + (needsMediaJoinForFilter ? " LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'" : "")
            + (needsStateJoinForFilter ? " LEFT JOIN UserMovieState s ON s.MovieId=m.Id" : "");
        long total = knownTotal ?? 0L;
        if (knownTotal is null) {
            await using var count = connection.CreateCommand();
            count.CommandText = $"SELECT {(needsMediaJoinForFilter ? "COUNT(DISTINCT m.Id)" : "COUNT(*)")} {countFrom} WHERE {condition}";
            foreach (var parameter in parameters) count.Parameters.AddWithValueSafe(parameter.Name, parameter.Value);
            using (PerformanceDiagnosticsRuntime.BeginSpan("Database", "MovieWall.AdvancedSearch", "COUNT_QUERY"))
                total = Convert.ToInt64(await count.ExecuteScalarAsync(token) ?? 0L);
        }

        long[]? pageIds = null;
        if (splitPageQuery) {
            string idFrom = "FROM Movies m"
                + (needsMediaJoinForFilter ? " LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'" : "")
                + (needsStateJoinForFilter || needsStateJoinForOrder ? " LEFT JOIN UserMovieState s ON s.MovieId=m.Id" : "");
            string idGroupBy = needsMediaJoinForFilter ? " GROUP BY m.Id" : "";
            await using var idCommand = connection.CreateCommand();
            idCommand.CommandText = $"""
                SELECT m.Id
                  {idFrom}
                 WHERE {condition}
                 {idGroupBy} ORDER BY {orderPrefix}{orderBy} LIMIT $limit OFFSET $offset
                """;
            foreach (var parameter in parameters) idCommand.Parameters.AddWithValueSafe(parameter.Name, parameter.Value);
            idCommand.Parameters.AddWithValueSafe("$limit", limit); idCommand.Parameters.AddWithValueSafe("$offset", offset);
            var ids = new List<long>(Math.Max(0, limit));
            using (PerformanceDiagnosticsRuntime.BeginSpan("Database", "MovieWall.AdvancedSearch", "ID_PAGE_QUERY", limit)) {
                await using var idReader = await idCommand.ExecuteReaderAsync(token);
                while (await idReader.ReadAsync(token)) ids.Add(idReader.GetInt64(0));
            }
            pageIds = ids.ToArray();
            if (pageIds.Length == 0) return new([], total, limit, offset);
        }

        await using var command = connection.CreateCommand();
        string pageCondition = splitPageQuery
            ? "m.Id IN (SELECT value FROM json_each($pageMovieIds))"
            : condition;
        string pageOrderClause = splitPageQuery
            ? ""
            : $" ORDER BY {orderPrefix}{orderBy} LIMIT $limit OFFSET $offset";
        bool hasStorageType = await HasColumnCachedAsync(connection, databasePath, "Libraries", "StorageType");
        bool hasLibraryType = await HasColumnCachedAsync(connection, databasePath, "Libraries", "LibraryType");
        bool hasIsFolder = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsFolder");
        bool hasIsReadOnlySidecar = await HasColumnCachedAsync(connection, databasePath, "Libraries", "IsReadOnlySidecar");
        string storageTypeColumn = hasStorageType
            ? "CASE WHEN EXISTS (SELECT 1 FROM MediaFiles lf JOIN Libraries ll ON ll.Id=lf.LibraryId WHERE lf.MovieId=m.Id AND lf.MediaType='Video' AND COALESCE(ll.StorageType,'local')='local') THEN 'local' ELSE COALESCE(l.StorageType,'local') END"
            : "'local'";
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibraryType, hasIsFolder, hasIsReadOnlySidecar);
        string storageLibraryJoin = " LEFT JOIN Libraries l ON l.Id=f.LibraryId";
        string coverCropJoin = hasCoverCropSettings ? " LEFT JOIN MovieCoverCropSettings cc ON cc.MovieId=m.Id" : "";
        string coverCropColumns = hasCoverCropSettings ? "cc.CoverCropMode,cc.CoverFocusX,cc.CoverFocusY,cc.CoverVersion" : "NULL,NULL,NULL,NULL";
        string mediaCountsJoin = splitPageQuery
            ? """
               LEFT JOIN (
                   SELECT mf.MovieId,
                          COUNT(*) AS FileCount,
                          SUM(CASE WHEN lower(COALESCE(mf.FileName,'')) GLOB '*-part[0-9]*.*' THEN 1 ELSE 0 END) AS SegmentCount
                     FROM MediaFiles mf
                    WHERE mf.MovieId IN (SELECT value FROM json_each($pageMovieIds))
                      AND mf.MediaType='Video' AND mf.ExistsState<>'Missing'
                    GROUP BY mf.MovieId
               ) mfc ON mfc.MovieId=m.Id
              """
            : "";
        string mediaCountsColumns = splitPageQuery
            ? "COALESCE(mfc.FileCount,0),COALESCE(mfc.SegmentCount,0)"
            : """
              (SELECT COUNT(*) FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' AND mf.ExistsState<>'Missing'),
              (SELECT COUNT(*) FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' AND mf.ExistsState<>'Missing' AND lower(COALESCE(mf.FileName,'')) GLOB '*-part[0-9]*.*')
              """;
        command.CommandText = $"""
            SELECT m.Id,COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(m.Title,''),COALESCE(f.FilePath,''),
                   COALESCE(s.UserRating,0),CASE WHEN COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>=1 AND COALESCE(s.UserRating,0)<=5 THEN 1 ELSE 0 END,COALESCE(m.ReleaseDate,''),COALESCE(m.ImportedAt,m.CreatedAt,''),{displayCover},
                   {metadataColumns},
                   {mediaCountsColumns},
                   {coverCropColumns},
                   COALESCE((SELECT MAX(i.Id) FROM Images i WHERE i.MovieId=m.Id AND i.FilePath IS NOT NULL),0),
                   {storageTypeColumn},
                   {libTypeExpr}
              FROM Movies m LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'{storageLibraryJoin}
                   LEFT JOIN UserMovieState s ON s.MovieId=m.Id{coverCropJoin}{mediaCountsJoin}
              WHERE {pageCondition} GROUP BY m.Id{pageOrderClause}
            """;
        if (splitPageQuery) command.Parameters.AddWithValueSafe("$pageMovieIds", System.Text.Json.JsonSerializer.Serialize(pageIds));
        else {
            foreach (var parameter in parameters) command.Parameters.AddWithValueSafe(parameter.Name, parameter.Value);
            command.Parameters.AddWithValueSafe("$limit", limit); command.Parameters.AddWithValueSafe("$offset", offset);
        }
        var items = new List<MediaCardDto>();
        PerformanceDiagnosticsService? diagnostics = PerformanceDiagnosticsRuntime.Service;
        bool measurePhases = diagnostics?.Enabled == true;
        double firstRowElapsedMs = 0;
        double rowReadElapsedMs = 0;
        double cardMappingElapsedMs = 0;
        int subsequentReadCount = 0;
        bool firstRowReturned = false;
        using (measurePhases
            ? PerformanceDiagnosticsRuntime.BeginSpan("Database", "MovieWall.AdvancedSearch", "PAGE_QUERY", limit,
                new Dictionary<string, object?> { ["totalMovies"] = total, ["limit"] = limit, ["offset"] = offset })
            : PerformanceDiagnosticsRuntime.BeginSpan("Database", "MovieWall.AdvancedSearch", "PAGE_QUERY"))
        {
            long sqlStarted = measurePhases ? Stopwatch.GetTimestamp() : 0;
            await using var reader = await command.ExecuteReaderAsync(token);
            firstRowReturned = await reader.ReadAsync(token);
            if (measurePhases) firstRowElapsedMs = Stopwatch.GetElapsedTime(sqlStarted).TotalMilliseconds;
            bool hasRow = firstRowReturned;
            while (hasRow) {
                long mapStarted = measurePhases ? Stopwatch.GetTimestamp() : 0;
                items.Add(Card(reader, bridgeUrl, cardImageSource, 9 + 17, globalCoverCropMode, coverRevisionColumn: 9 + 17 + 6, enabledFields: enabledFields, ignoredMovieIds: ignoredMovieIds, storageTypeColumn: hasStorageType ? reader.FieldCount - 2 : -1, libraryTypeColumn: reader.FieldCount - 1));
                if (measurePhases) cardMappingElapsedMs += Stopwatch.GetElapsedTime(mapStarted).TotalMilliseconds;
                if (measurePhases) sqlStarted = Stopwatch.GetTimestamp();
                hasRow = await reader.ReadAsync(token);
                if (measurePhases) {
                    rowReadElapsedMs += Stopwatch.GetElapsedTime(sqlStarted).TotalMilliseconds;
                    subsequentReadCount++;
                }
            }
            if (measurePhases) {
                var phaseContext = new Dictionary<string, object?> {
                    ["totalMovies"] = total, ["limit"] = limit, ["offset"] = offset,
                    ["rowsReturned"] = items.Count, ["firstRowReturned"] = firstRowReturned
                };
                diagnostics!.Record("Database", "MovieWall.AdvancedSearch", "PAGE_SQL_FIRST_ROW",
                    firstRowElapsedMs, "Success", items.Count, phaseContext);
                diagnostics.Record("Database", "MovieWall.AdvancedSearch", "PAGE_ROW_READ",
                    rowReadElapsedMs, "Success", subsequentReadCount, phaseContext);
                diagnostics.Record("Database", "MovieWall.AdvancedSearch", "PAGE_CARD_MAPPING",
                    cardMappingElapsedMs, "Success", items.Count, phaseContext);
            }
        }
        if (pageIds is not null) {
            var orderIndex = pageIds.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
            items.Sort((left, right) => orderIndex[left.DataId].CompareTo(orderIndex[right.DataId]));
        }
        return new(items, total, limit, offset);
    }
    private static CoverCropDto? ReadCoverCropFromReader(SqliteDataReader reader, int modeIndex, string globalCoverCropMode)
    {
        string? rowMode = reader.IsDBNull(modeIndex) ? null : reader.GetString(modeIndex);
        if (rowMode is "Left" or "Center" or "Right") {
            double x = reader.IsDBNull(modeIndex + 1) ? (rowMode == "Left" ? 0 : rowMode == "Right" ? 1 : .5) : reader.GetDouble(modeIndex + 1);
            double y = reader.IsDBNull(modeIndex + 2) ? .5 : reader.GetDouble(modeIndex + 2);
            return new(rowMode, x, y, true);
        }
        if (globalCoverCropMode is "Left" or "Center" or "Right") {
            return new(globalCoverCropMode, globalCoverCropMode == "Left" ? 0 : globalCoverCropMode == "Right" ? 1 : .5, .5, false);
        }
        if (rowMode is not null) {
            string? rowVersion = reader.IsDBNull(modeIndex + 3) ? null : reader.GetString(modeIndex + 3);
            if (!string.Equals(rowMode, "AutoFace", StringComparison.Ordinal) || CoverCropService.IsCurrentAutoFaceVersion(rowVersion)) {
                double x = reader.IsDBNull(modeIndex + 1) ? .5 : reader.GetDouble(modeIndex + 1);
                double y = reader.IsDBNull(modeIndex + 2) ? .5 : reader.GetDouble(modeIndex + 2);
                return new(rowMode, x, y, false);
            }
        }
        return null;
    }

    private static MediaCardDto Card(SqliteDataReader reader,string bridgeUrl,string imageSource, int aggregateStart = -1, string globalCoverCropMode = "AutoFace", int coverRevisionColumn = -1, IReadOnlyCollection<string>? enabledFields = null, HashSet<long>? ignoredMovieIds = null, int coverCropStart = -1, int storageTypeColumn = -1, int libraryTypeColumn = -1)
    {
        long movieId = reader.GetInt64(0);
        long coverRevision = coverRevisionColumn >= 0 && !reader.IsDBNull(coverRevisionColumn) ? reader.GetInt64(coverRevisionColumn) : 0;
        string wallVersionTag = coverRevision > 0 ? $"wall-v6-{coverRevision}" : "wall-thumbnail-v6";
        bool isIgnored = ignoredMovieIds is not null && ignoredMovieIds.Contains(movieId);
        MediaCardDto card = new(movieId,reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetDouble(4),reader.GetInt64(5)==1,reader.GetString(6),reader.GetString(7),reader.GetInt64(8)==1?$"{bridgeUrl}/api/images/{movieId}/primary?variant=thumbnail&source={imageSource}&v={wallVersionTag}":null,MetadataStatusFromReader(reader,9,enabledFields,isIgnored));
        if (storageTypeColumn >= 0 && !reader.IsDBNull(storageTypeColumn))
            card = card with { StorageType = reader.GetString(storageTypeColumn) };
        if (libraryTypeColumn >= 0 && !reader.IsDBNull(libraryTypeColumn))
            card = card with { LibraryType = reader.GetString(libraryTypeColumn) };
        if (aggregateStart >= 0) {
            CoverCropDto? crop = ReadCoverCropFromReader(reader, aggregateStart + 2, globalCoverCropMode);
            return card with { FileCount = reader.GetInt64(aggregateStart), SegmentCount = reader.GetInt64(aggregateStart + 1), CoverCrop = crop };
        }
        if (coverCropStart >= 0) {
            return card with { CoverCrop = ReadCoverCropFromReader(reader, coverCropStart, globalCoverCropMode) };
        }
        return card;
    }
    private static async Task<IReadOnlyList<SearchEntityDto>> ReadEntitiesAsync(SqliteConnection connection,string table,string relation,string key,string like,int limit){
        string activeMoviePredicate = ActivePrimaryVideoExistsSql("r.MovieId");
        await using var command=connection.CreateCommand();command.CommandText=$"SELECT e.Id,e.Name,COUNT(DISTINCT CASE WHEN {activeMoviePredicate} THEN r.MovieId END) FROM {table} e LEFT JOIN {relation} r ON r.{key}=e.Id WHERE e.Name LIKE $like ESCAPE '\\' GROUP BY e.Id ORDER BY COUNT(DISTINCT CASE WHEN {activeMoviePredicate} THEN r.MovieId END) DESC,e.Name LIMIT $limit";command.Parameters.AddWithValueSafe("$like",like);command.Parameters.AddWithValueSafe("$limit",limit);
        var result=new List<SearchEntityDto>();await using var reader=await command.ExecuteReaderAsync();while(await reader.ReadAsync())result.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetInt64(2)));return result;
    }
    private static async Task<long> CountDuplicateMovieIdsAsync(SqliteConnection connection, string databasePath)
    {
        bool hasAvailabilityColumn = await HasColumnCachedAsync(connection, databasePath, "Libraries", "AvailabilityStatus");
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH active_files AS (
                SELECT f.MovieId, f.NormalizedPath, f.FileHash, m.Code
                  FROM MediaFiles f
                  JOIN Movies m ON m.Id=f.MovieId
                  LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.MediaType='Video'
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND (l.Id IS NULL OR (l.IsEnabled=1{(hasAvailabilityColumn ? " AND COALESCE(l.AvailabilityStatus,'Online')='Online'" : string.Empty)}))
            ),
            duplicate_codes AS (
                SELECT lower(trim(Code)) AS Key
                  FROM (SELECT DISTINCT MovieId, Code FROM active_files WHERE trim(COALESCE(Code,''))<>'')
                 GROUP BY Key HAVING COUNT(*)>1
            ),
            duplicate_paths AS (
                SELECT lower(trim(NormalizedPath)) AS Key
                  FROM active_files
                 WHERE trim(COALESCE(NormalizedPath,''))<>''
                 GROUP BY Key HAVING COUNT(DISTINCT MovieId)>1
            ),
            duplicate_hashes AS (
                SELECT lower(trim(FileHash)) AS Key
                  FROM active_files
                 WHERE trim(COALESCE(FileHash,''))<>''
                 GROUP BY Key HAVING COUNT(DISTINCT MovieId)>1
            )
            SELECT COUNT(DISTINCT MovieId) FROM (
                SELECT af.MovieId FROM active_files af JOIN duplicate_codes d ON lower(trim(af.Code))=d.Key
                UNION ALL
                SELECT af.MovieId FROM active_files af JOIN duplicate_paths d ON lower(trim(af.NormalizedPath))=d.Key
                UNION ALL
                SELECT af.MovieId FROM active_files af JOIN duplicate_hashes d ON lower(trim(af.FileHash))=d.Key
            )
            """;
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }
    private static async Task<long> CountInvalidCacheRowsAsync(SqliteConnection connection, CancellationToken token,
        bool background = false)
    {
        if (!await TableExistsAsync(connection, "ImageCacheEntries")) return 0;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CachePath FROM ImageCacheEntries LIMIT 10000";
        var paths = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            token.ThrowIfCancellationRequested();
            if (!reader.IsDBNull(0)) paths.Add(reader.GetString(0));
        }
        // No SQL work follows this helper. Release the read connection before
        // probing paths so a slow filesystem cannot retain a SQLite snapshot.
        connection.Close();
        long count = 0;
        int checkedPaths = 0;
        foreach (string path in paths) {
            token.ThrowIfCancellationRequested();
            if (background && ++checkedPaths % 128 == 0) {
                // Physical checks are optional dashboard maintenance data.
                // Let interactive reads run between small batches.
                if (SqlitePriority.ForegroundActive) await Task.Delay(100, token);
                else await Task.Yield();
            }
            if (!MetadataHealthDefinition.RequiresNetworkAccess(path) && !File.Exists(path)) count++;
        }
        return count;
    }

    internal static async Task<long> CountInvalidDashboardCacheRowsAsync(string databasePath, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(databasePath);
        return await CountInvalidCacheRowsAsync(connection, token, background: true);
    }
    private static async Task<IReadOnlyList<DashboardActivityDto>> ReadDashboardActivityAsync(SqliteConnection connection)
    {
        var result = new List<DashboardActivityDto>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT m.Id,COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(m.ImportedAt,m.CreatedAt,'')
                  FROM Movies m ORDER BY COALESCE(m.ImportedAt,m.CreatedAt,'') DESC,m.Id DESC LIMIT 5
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add(new("recent-import", "最近新增影片", reader.GetString(1), Text(reader, 2), reader.GetInt64(0)));
        }
        await using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT CurrentMovieId,TaskType,Status,COALESCE(CompletedAt,StartedAt,CreatedAt,'')
                  FROM Tasks
                 WHERE TaskType LIKE '%Sync%' OR TaskType LIKE '%Metadata%' OR TaskType LIKE '%Scan%' OR TaskType='ImageCacheRebuild' OR TaskType='ActorProfileComplete'
                 ORDER BY Id DESC LIMIT 8
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add(new("task", "任务动态", $"{reader.GetString(1)} · {reader.GetString(2)}", Text(reader, 3), reader.IsDBNull(0) ? null : reader.GetInt64(0)));
        }
        await using (var command = connection.CreateCommand()) {
            command.CommandText = """
                SELECT s.MovieId,COALESCE(NULLIF(m.Code,''),NULLIF(m.Title,''),CAST(m.Id AS TEXT)),COALESCE(s.UpdatedAt,''),COALESCE(s.UserRating,0),CASE WHEN s.HasUserRating=1 AND s.UserRating>=1 AND s.UserRating<=5 THEN 1 ELSE 0 END,COALESCE(s.HasUserRating,0)
                  FROM UserMovieState s JOIN Movies m ON m.Id=s.MovieId
                 WHERE s.HasUserRating=1 AND s.UserRating>=1 AND s.UserRating<=5
                 ORDER BY s.UpdatedAt DESC LIMIT 10
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                bool hasRating = reader.GetInt64(5) == 1;
                result.Add(new(hasRating ? "rating" : "favorite", hasRating ? "评分更新" : "收藏更新",
                    hasRating ? $"{reader.GetString(1)} · {reader.GetDouble(3):0.#}" : reader.GetString(1),
                    Text(reader, 2), reader.GetInt64(0)));
            }
        }
        return result.OrderByDescending(item => item.CreatedAt ?? "").Take(20).ToList();
    }
    private static async Task<IReadOnlyList<DashboardLibraryDto>> ReadDashboardLibrariesAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.Id,l.Name,COUNT(DISTINCT f.MovieId),COALESCE(SUM(f.FileSize),0),MAX(COALESCE(f.LastSeenAt,l.CreatedAt,''))
              FROM Libraries l LEFT JOIN MediaFiles f ON f.LibraryId=l.Id
             GROUP BY l.Id,l.Name ORDER BY COUNT(DISTINCT f.MovieId) DESC,l.Name LIMIT 10
            """;
        var result = new List<DashboardLibraryDto>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), Text(reader, 4)));
        return result;
    }
    private static async Task<IReadOnlyList<DashboardEntityDto>> ReadTopEntitiesAsync(SqliteConnection connection, string table, string relation, string key)
    {
        if (!await TableExistsAsync(connection, table) || !await TableExistsAsync(connection, relation)) return [];
        string activeMoviePredicate = ActivePrimaryVideoExistsSql("r.MovieId");
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT e.Id,e.Name,COUNT(DISTINCT CASE WHEN {activeMoviePredicate} THEN r.MovieId END) AS MovieCount
              FROM {table} e LEFT JOIN {relation} r ON r.{key}=e.Id
             GROUP BY e.Id,e.Name ORDER BY MovieCount DESC,e.Name LIMIT 10
            """;
        var result = new List<DashboardEntityDto>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
        return result;
    }
    private static async Task<IReadOnlyList<NamedDto>> ReadNamesAsync(SqliteConnection connection,string table,string relation,string key,long movieId){
        await using var command=connection.CreateCommand();command.CommandText=$"SELECT e.Id,e.Name FROM {table} e JOIN {relation} r ON r.{key}=e.Id WHERE r.MovieId=$id ORDER BY e.Name";command.Parameters.AddWithValueSafe("$id",movieId);
        var result=new List<NamedDto>();await using var reader=await command.ExecuteReaderAsync();while(await reader.ReadAsync())result.Add(new(reader.GetInt64(0),reader.GetString(1)));return result;
    }
    private static async Task<IReadOnlyList<NamedDto>> ReadNamesIfExistsAsync(SqliteConnection connection,string table,string relation,string key,long movieId) =>
        await TableExistsAsync(connection, table) && await TableExistsAsync(connection, relation) ? await ReadNamesAsync(connection,table,relation,key,movieId) : [];
    private static async Task<long> ScalarAsync(SqliteConnection connection,string sql){await using var command=connection.CreateCommand();command.CommandText=sql;return Convert.ToInt64(await command.ExecuteScalarAsync()??0);}
    private static async Task<long> CountRowsAsync(SqliteConnection connection,string sql){await using var command=connection.CreateCommand();command.CommandText=sql;await using var reader=await command.ExecuteReaderAsync();long count=0;while(await reader.ReadAsync())count++;return count;}
    private static async Task<SqliteConnection> OpenAsync(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            // Private cache avoids shared-cache table locks when bulk tasks
            // hold a writer open; under load a read PRAGMA could otherwise
            // wait seconds before this request even reached its SELECT.
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 1,
        }.ToString());
        MetadataHealthDefinition.RegisterMemoizedFileFunctions(connection, enableDirectorySnapshot: false);
        bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        long started = diagEnabled ? Stopwatch.GetTimestamp() : 0;
        try {
            await connection.OpenAsync();
            if (diagEnabled)
                PerformanceDiagnosticsRuntime.Service!.Record("Database", "SQLite", "DB_CONNECTION_OPEN",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, "Success", null,
                    new Dictionary<string, object?> { ["module"] = "ProductReader", ["role"] = "read" });
            SqliteLockDiagnostics.AttachConnection(connection, "ProductReader", "read");
            long pragmaStarted = diagEnabled ? Stopwatch.GetTimestamp() : 0;
            await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadOnly);
            if (diagEnabled)
                PerformanceDiagnosticsRuntime.Service!.Record("Database", "SQLite", "DB_CONNECTION_PRAGMA",
                    Stopwatch.GetElapsedTime(pragmaStarted).TotalMilliseconds, "Success", null,
                    new Dictionary<string, object?> { ["module"] = "ProductReader", ["role"] = "read" });
            return connection;
        } catch {
            if (diagEnabled)
                PerformanceDiagnosticsRuntime.Service!.Record("Database", "SQLite", "DB_CONNECTION_OPEN",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, "Error", null,
                    new Dictionary<string, object?> { ["module"] = "ProductReader", ["role"] = "read" });
            await connection.DisposeAsync();
            throw;
        }
    }
    private static async Task<bool> HasDirectorsAsync(SqliteConnection connection) => await TableExistsAsync(connection, "Directors") && await TableExistsAsync(connection, "MovieDirectors");
    private static Task<bool> HasColumnAsync(SqliteConnection connection, string table, string column) =>
        SqlitePriority.ColumnExistsAsync(connection, table, column);
    private static Task<bool> TableExistsAsync(SqliteConnection connection, string table) =>
        SqlitePriority.TableExistsAsync(connection, table);
    private static Task<bool> ColumnExistsAsync(SqliteConnection connection, string table, string column) =>
        SqlitePriority.ColumnExistsAsync(connection, table, column);
    private static async Task<bool> TableExistsAsync(string databasePath, string table)
    {
        await using var connection = await OpenAsync(databasePath);
        return await TableExistsAsync(connection, table);
    }
    private static async Task<bool> TableExistsCachedAsync(string databasePath, string table)
    {
        string key = Path.GetFullPath(databasePath) + "\0" + table;
        if (KnownTables.ContainsKey(key)) return true;
        bool exists = await TableExistsAsync(databasePath, table);
        if (exists) KnownTables.TryAdd(key, true);
        return exists;
    }
    private static async Task<bool> TableExistsCachedAsync(SqliteConnection connection, string databasePath, string table)
    {
        string key = Path.GetFullPath(databasePath) + "\0" + table;
        if (KnownTables.ContainsKey(key)) return true;
        bool exists = await TableExistsAsync(connection, table);
        if (exists) KnownTables.TryAdd(key, true);
        return exists;
    }
    private static async Task<bool> HasColumnCachedAsync(SqliteConnection connection, string databasePath, string table, string column)
    {
        string key = Path.GetFullPath(databasePath) + "\0" + table + "\0" + column;
        if (KnownColumns.ContainsKey(key)) return true;
        bool exists = await HasColumnAsync(connection, table, column);
        if (exists) KnownColumns.TryAdd(key, true);
        return exists;
    }
    private static string ActiveImageSql(string alias) => MetadataHealthDefinition.ActiveImageSql(alias);
    private static string ActiveMovieSql(string alias) => MetadataHealthDefinition.ActiveMovie(alias);
    private static bool IsFileSizeSort(string? sort) => string.Equals(sort?.Split(':', 2)[0], "size", StringComparison.OrdinalIgnoreCase);
    private static string FilePresenceOrderSql(bool enabled = true) => enabled
        ? "CASE WHEN COALESCE(f.ExistsState,'')<>'Missing' THEN 0 ELSE 1 END"
        : "CASE WHEN 1=1 THEN 0 END";
    private static string FilePresenceOrderPrefix(bool enabled) => enabled
        ? "CASE WHEN COALESCE(f.ExistsState,'')<>'Missing' THEN 0 ELSE 1 END,"
        : "";
    private static string MissingCoverSql() => $"NOT ({MetadataHealthDefinition.ImagePhysical("m", "Poster")})";
    private static string MissingFanartSql() => $"NOT ({MetadataHealthDefinition.CoverBackgroundPhysical("m")})";
    private static string MissingPreviewSql() => $"NOT ({MetadataHealthDefinition.ImagePhysical("m", "Preview")})";
    private static string MissingDirectorSql(bool hasDirectors) => $"NOT ({MetadataHealthDefinition.Directors("m", hasDirectors)})";
    private static string MetadataSourceEvidenceSql(string movieAlias, bool hasNfoDocuments) => hasNfoDocuments
        ? $"(COALESCE({movieAlias}.IsScraped,0)=1 OR EXISTS(SELECT 1 FROM NfoDocuments hnd WHERE hnd.MovieId={movieAlias}.Id))"
        : $"COALESCE({movieAlias}.IsScraped,0)=1";

    private static string MetadataColumnsSql(bool hasDirectors, bool hasNfoDocuments, bool allowNetworkAccess = true) => $"""
        CASE WHEN {MetadataSourceEvidenceSql("m", hasNfoDocuments)} THEN 1 ELSE 0 END AS MetadataScraped,
        CASE WHEN {MetadataHealthDefinition.Number("m")} THEN 1 ELSE 0 END AS MetadataCode,
        CASE WHEN {MetadataHealthDefinition.Title("m")} THEN 1 ELSE 0 END AS MetadataTitle,
        CASE WHEN {MetadataHealthDefinition.ReleaseDate("m")} THEN 1 ELSE 0 END AS MetadataReleaseDate,
        CASE WHEN {MetadataHealthDefinition.Studios("m")} THEN 1 ELSE 0 END AS MetadataStudio,
        CASE WHEN {MissingImageSql("Poster", allowNetworkAccess)} THEN 0 ELSE 1 END AS MetadataCover,
        CASE WHEN {MissingImageSql("Fanart", allowNetworkAccess)} THEN 0 ELSE 1 END AS MetadataFanart,
        CASE WHEN {MissingImageSql("Preview", allowNetworkAccess)} THEN 0 ELSE 1 END AS MetadataPreview,
        CASE WHEN {MetadataHealthDefinition.NfoPhysical("m", hasNfoDocuments, allowNetworkAccess)} THEN 1 ELSE 0 END AS MetadataNfo,
        CASE WHEN {MetadataHealthDefinition.Actors("m")} THEN 1 ELSE 0 END AS MetadataActors,
        CASE WHEN {MissingDirectorSql(hasDirectors)} THEN 0 ELSE 1 END AS MetadataDirectors,
        CASE WHEN {MetadataHealthDefinition.Series("m")} THEN 1 ELSE 0 END AS MetadataSeries,
        CASE WHEN {MetadataHealthDefinition.ProviderTags("m")} THEN 1 ELSE 0 END AS MetadataTags,
        CASE WHEN {MetadataHealthDefinition.Description("m")} THEN 1 ELSE 0 END AS MetadataDescription,
        CASE WHEN {MetadataHealthDefinition.Duration("m")} THEN 1 ELSE 0 END AS MetadataDuration,
        CASE WHEN {MetadataHealthDefinition.UserTags("m")} THEN 1 ELSE 0 END AS MetadataUserTags,
        CASE WHEN {MetadataHealthDefinition.ImagePhysical("m", "Screenshot", allowNetworkAccess)} THEN 1 ELSE 0 END AS MetadataScreenshot
        """;

    private static string MissingImageSql(string type, bool allowNetworkAccess) =>
        $"NOT ({MetadataHealthDefinition.ImagePhysical("m", type, allowNetworkAccess)})";
    private static MetadataStatusDto MetadataStatusFromReader(SqliteDataReader reader, int start, IReadOnlyCollection<string>? enabledFields = null, bool isIgnored = false)
    {
        var checks = new List<MetadataCheckDto> {
            new("code","标准番号",reader.GetInt64(start + 1)==1),
            new("title","标题",reader.GetInt64(start + 2)==1),
            new("releaseDate","发行日期",reader.GetInt64(start + 3)==1),
            new("studio","片商",reader.GetInt64(start + 4)==1),
            new("cover","封面",reader.GetInt64(start + 5)==1),
            new("fanart","背景图",reader.GetInt64(start + 6)==1),
            new("preview","剧照 / 预览图",reader.GetInt64(start + 7)==1),
            new("nfo","NFO 文件",reader.GetInt64(start + 8)==1),
            new("actors","演员",reader.GetInt64(start + 9)==1),
            new("directors","导演",reader.GetInt64(start + 10)==1),
            new("series","系列",reader.GetInt64(start + 11)==1),
            new("tags","来源标签",reader.GetInt64(start + 12)==1),
            new("description","剧情简介",reader.GetInt64(start + 13)==1),
            new("duration","影片时长",reader.GetInt64(start + 14)==1),
            new("userTags","我的标签",reader.GetInt64(start + 15)==1),
            new("screenshot","视频截图",reader.GetInt64(start + 16)==1),
        };
        bool scraped = reader.GetInt64(start) == 1;
        return MetadataStatus(scraped, checks, enabledFields, isIgnored);
    }
    private static MetadataStatusDto MetadataStatus(bool scraped, IReadOnlyList<MetadataCheckDto> checks, IReadOnlyCollection<string>? enabledFields = null, bool isIgnored = false)
    {
        if (isIgnored) return new("complete", "✓", "已同步", [], checks);
        IReadOnlyList<string> effective = MetadataHealthRules.NormalizeEnabledFields(enabledFields);
        var required = new HashSet<string>(effective.Select(MapRuleKeyToCheckKey), StringComparer.OrdinalIgnoreCase);
        var missing = checks.Where(item => !item.Complete && required.Contains(item.Key)).Select(item => item.Label).ToList();
        if (!scraped) return new("unscraped","✕","未同步",missing,checks);
        if (missing.Count == 0) return new("complete","✓","已同步",missing,checks);
        return new("partial","⚠","缺少信息",missing,checks);
    }
    private static string MapRuleKeyToCheckKey(string ruleKey) => ruleKey switch
    {
        "poster" => "cover",
        "officialTags" => "tags",
        "director" => "directors",
        _ => ruleKey,
    };
    private static async Task<string> ReadCoverCropModeSettingAsync(SqliteConnection connection, string databasePath)
    {
        if (!await TableExistsCachedAsync(connection, databasePath, "AppSettings")) return "AutoFace";
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key='movieWall.coverCropMode'";
        // Global crop choice is fixed to smart mode; do not let a legacy
        // Left/Center/Right setting override per-movie right-click choices.
        _ = Convert.ToString(await command.ExecuteScalarAsync());
        return "AutoFace";
    }

    private static async Task<string> ReadImageSourceSettingAsync(SqliteConnection connection, string databasePath, string key, string fallback)
    {
        if (!await TableExistsCachedAsync(connection, databasePath, "AppSettings")) return fallback;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        command.Parameters.AddWithValueSafe("$key", key);
        string? raw = Convert.ToString(await command.ExecuteScalarAsync());
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        try {
            string? parsed = JsonSerializer.Deserialize<string>(raw);
            return parsed?.Trim().ToLowerInvariant() switch {
                "thumbnail" => "thumbnail",
                "fanart" or "background" or "backdrop" => "fanart",
                "poster" => "poster",
                _ => fallback
            };
        } catch (JsonException) {
            return fallback;
        }
    }

    private static async Task<MetadataStatusDto> ReadMetadataStatusAsync(SqliteConnection connection, long movieId)
    {
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection);
        HashSet<long> ignoredMovieIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {MetadataColumnsSql(
            await HasDirectorsAsync(connection),
            await TableExistsAsync(connection, "NfoDocuments"))} FROM Movies m WHERE m.Id=$id";
        command.Parameters.AddWithValueSafe("$id", movieId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? MetadataStatusFromReader(reader, 0, enabledFields, ignoredMovieIds.Contains(movieId)) : MetadataStatus(false, [], enabledFields, ignoredMovieIds.Contains(movieId));
    }
    private static async Task AddMetadataStatusConditionAsync(
        string databasePath,
        SqliteConnection? existingConnection,
        List<string> conditions,
        string metadataStatus,
        bool hasDirectors,
        bool hasNfoDocuments)
    {
        IReadOnlyList<string> enabledFields = MetadataHealthRules.DefaultEnabledFields;
        HashSet<long> ignoredIds = [];
        if (metadataStatus is "complete" or "incomplete" or "incomplete-all" or "unscraped") {
            SqliteConnection? owned = existingConnection is null ? await OpenAsync(databasePath) : null;
            try {
                SqliteConnection lookup = existingConnection ?? owned!;
                enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(lookup);
                ignoredIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(lookup);
            } finally {
                if (owned is not null) await owned.DisposeAsync();
            }
        }
        string complete = MetadataHealthDefinition.Complete("m", enabledFields, hasNfoDocuments, hasDirectors);
        string sourceEvidence = MetadataSourceEvidenceSql("m", hasNfoDocuments);
        string ignoredCondition = MetadataHealthRules.IgnoredMovieIdsSqlCondition("m", ignoredIds);
        if (metadataStatus != "all" && metadataStatus != "missing-media") conditions.Add(MetadataHealthDefinition.StandardMovie("m"));
        switch (metadataStatus) {
            case "complete": conditions.Add($"(({ignoredCondition}) OR (({sourceEvidence}) AND ({complete})))"); break;
            case "incomplete": conditions.Add($"(NOT ({ignoredCondition}) AND ({sourceEvidence}) AND NOT ({complete}))"); break;
            case "incomplete-all": conditions.Add($"(NOT ({ignoredCondition}) AND NOT ({complete}))"); break;
            case "unscraped": conditions.Add($"(NOT ({ignoredCondition}) AND NOT ({sourceEvidence}))"); break;
            case "missing-images": conditions.Add($"({MissingCoverSql()} OR {MissingFanartSql()} OR {MissingPreviewSql()})"); break;
            case "missing-poster": conditions.Add(MissingCoverSql()); break;
            case "missing-fanart": conditions.Add(MissingFanartSql()); break;
            case "missing-preview": conditions.Add(MissingPreviewSql()); break;
            case "missing-screenshot": conditions.Add($"NOT ({MetadataHealthDefinition.ImagePhysical("m", "Screenshot")})"); break;
            case "missing-nfo": conditions.Add($"NOT ({MetadataHealthDefinition.NfoPhysical("m", hasNfoDocuments)})"); break;
            case "missing-actors": conditions.Add($"NOT ({MetadataHealthDefinition.Actors("m")})"); break;
            case "missing-tags": conditions.Add($"NOT ({MetadataHealthDefinition.ProviderTags("m")})"); break;
            case "missing-description": conditions.Add("trim(COALESCE(m.Description,''))=''"); break;
            case "missing-duration": conditions.Add("COALESCE(m.DurationSeconds,0)=0"); break;
            case "missing-director": conditions.Add($"NOT ({MetadataHealthDefinition.Directors("m", hasDirectors)})"); break;
            case "missing-studio": conditions.Add($"NOT ({MetadataHealthDefinition.Studios("m")})"); break;
            case "missing-series": conditions.Add($"NOT ({MetadataHealthDefinition.Series("m")})"); break;
            case "missing-media": conditions.Add("COALESCE(f.ExistsState,'Missing')='Missing'"); break;
        }
    }
    private static async Task<(long Complete, long Pending, long Unscraped)> ReadMetadataCountsAsync(SqliteConnection connection, CancellationToken token = default)
    {
        bool hasNfoDocuments = await TableExistsAsync(connection, "NfoDocuments");
        bool hasDirectors = await HasDirectorsAsync(connection);
        IReadOnlyList<string> enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(connection, token);
        HashSet<long> ignoredIds = await MetadataHealthRules.ReadIgnoredMovieIdsAsync(connection, token);
        string standard = MetadataHealthDefinition.StandardMovie("m");
        string completeCondition = MetadataHealthDefinition.Complete("m", enabledFields, hasNfoDocuments, hasDirectors);
        string sourceEvidence = MetadataSourceEvidenceSql("m", hasNfoDocuments);
        string ignoredCondition = MetadataHealthRules.IgnoredMovieIdsSqlCondition("m", ignoredIds);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
                COALESCE(SUM(CASE WHEN ({ignoredCondition}) OR (({sourceEvidence}) AND ({completeCondition})) THEN 1 ELSE 0 END),0),
                COALESCE(SUM(CASE WHEN NOT ({ignoredCondition}) AND ({sourceEvidence}) AND NOT ({completeCondition}) THEN 1 ELSE 0 END),0),
                COALESCE(SUM(CASE WHEN NOT ({ignoredCondition}) AND NOT ({sourceEvidence}) THEN 1 ELSE 0 END),0)
              FROM Movies m
             WHERE {standard} AND {ActivePrimaryVideoExistsSql("m.Id")}
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (0, 0, 0);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static string EscapeLike(string value)=>value.Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_");
    private static long? NullableLong(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : Convert.ToInt64(reader.GetValue(index));
    private static string? Text(SqliteDataReader reader,int index)=>reader.IsDBNull(index)?null:reader.GetString(index);
}
