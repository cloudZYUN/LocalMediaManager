using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalMediaManager.Bridge;

#pragma warning disable CS0162 // Legacy scan control branches are bypassed by persistent Task state handling.

public sealed record LibraryFolderCommand(
    string Path,
    bool IncludeSubfolders = true,
    bool Enabled = true,
    string ScanMode = "normal",
    IReadOnlyList<string>? ExcludePatterns = null);

public sealed record LibraryCommand(
    string Name,
    string? Description,
    bool Enabled,
    IReadOnlyList<LibraryFolderCommand> Folders,
    string LibraryType = nameof(LocalMediaManager.Bridge.LibraryType.Standard),
    string SourceType = nameof(LibrarySourceType.LocalStorage),
    string StorageLayoutMode = "inherit",
    string StorageType = "local",
    bool RiskControlEnabled = true,
    bool ReadRemoteNfo = false,
    string NetworkPolicy = "direct",
    long? RemoteConnectionId = null,
    string RemoteRootPath = "",
    string ScanSchedule = "manual",
    bool AutoImportLocalSidecar = false);

public sealed record LibraryMutationResult(long Id, bool Changed, long AuditId, string Message);
public sealed record LibraryDeleteCommand(string ConfirmationToken, bool? RemoveExclusiveMovies = null)
{
    public bool ShouldRemoveExclusiveMovies => RemoveExclusiveMovies ?? true;
}
public sealed record LibraryDeletePreview(
    long LibraryId,
    string Name,
    long FolderCount,
    long LinkedFiles,
    string ConfirmationToken,
    IReadOnlyList<string> Warnings,
    long ExclusiveMovieCount = 0,
    long SharedMovieCount = 0);
public sealed record LibraryMissingCleanupPreview(
    long LibraryId,
    string Name,
    long MissingFileCount,
    long AffectedMovies,
    long OrphanMovies,
    string ConfirmationToken,
    IReadOnlyList<string> Warnings);
public sealed record LibraryMissingCleanupResult(long LibraryId, long RemovedFiles, long AffectedMovies, long RemovedMovies, long AuditId, string Message);
public sealed record ScanLibraryCommand(bool FullScan = false, bool AutoSync = true, bool ForceRefresh = false);
public sealed record ScanLaunchResult(long TaskId, string Status, string Message);
public sealed record TaskMutationResult(long TaskId, string Status, string Message);
public sealed record MissingMoviesPurgePreviewCommand(
    string? Query = null,
    long? LibraryId = null,
    long? ActorId = null,
    string? RatingFilter = null,
    bool ProtectRatedOrFavorite = true,
    bool CleanStaleMissingFileLinks = false);
public sealed record MissingMoviesPurgeExecuteCommand(
    string? Query,
    long? LibraryId,
    long? ActorId,
    string? RatingFilter,
    bool ProtectRatedOrFavorite,
    string ConfirmationToken,
    int ExpectedCount,
    bool CleanStaleMissingFileLinks = false,
    int ExpectedStaleFileCount = 0);
public sealed record MissingMoviesLibraryBreakdown(long? LibraryId, string LibraryName, long Count);
public sealed record MissingMoviesPurgePreview(
    int TotalMissingMovies,
    int TargetDeleteCount,
    int ProtectedRatedCount,
    bool ProtectRatedOrFavorite,
    IReadOnlyList<MissingMoviesLibraryBreakdown> ByLibrary,
    IReadOnlyList<string> SamplePaths,
    string ConfirmationToken,
    IReadOnlyList<string> Warnings,
    int StaleMissingFileCount = 0,
    IReadOnlyList<string>? StaleSamplePaths = null);
public sealed record MissingMoviesPurgeResult(
    int DeletedMovies,
    int RemainingMissingMovies,
    long AuditId,
    string Message,
    int RemovedStaleFileLinks = 0,
    IReadOnlyList<long>? DeletedMovieIds = null);

public sealed class LibraryWorkflowService(string databasePath, IMovieNumberExtractor? movieNumberExtractor = null,
    MetadataProviderSettingsService? metadataSettings = null,
    FfmpegPluginSettingsService? ffmpegSettings = null,
    ImageGenerationTaskService? imageTasks = null,
    string? allowedLibraryRoot = null,
    Action<TimeSpan>? transactionTiming = null,
    Action? progressUpdate = null,
    VideoSubtitleService? subtitleService = null,
    Func<long, CancellationToken, Task<SidecarImportLaunchResult?>>? onImportedLibraryScanCompleted = null,
    MetadataSyncExecutor? metadataSync = null,
    SafeDeleteWorkflowService? safeDelete = null,
    CloudLibraryScanService? cloudScan = null) : BackgroundService
{
    // Progress is a persisted UI hint, not a per-file journal. Real scan logs
    // showed 43 progress writes taking 26 seconds for 2694 files. Bound writes
    // for fast scans while still reporting progress during slow scans.
    private const int ProgressUpdateBatchSize = 256;
    private static readonly TimeSpan ProgressUpdateInterval = TimeSpan.FromSeconds(5);
    private const int ForegroundProgressUpdateBatchSize = 512;
    private static readonly TimeSpan ForegroundProgressUpdateInterval = TimeSpan.FromSeconds(10);

    private sealed record ExistingMediaFile(long MovieId, long? LibraryId, string? FileHash, long FileSize, string? ExistsState, string RawFilePath);

    private readonly ConcurrentDictionary<string, PreviewGrant> grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MissingPurgeGrant> missingPurgeGrants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, ScanControl> scanControls = new();
    internal bool IsExecuting(long id) => scanControls.ContainsKey(id);
    internal Task SignalCancellation(long id) => scanControls.TryGetValue(id, out var control) ? control.Cancellation.CancelAsync() : Task.CompletedTask;
    private readonly SemaphoreSlim scanLock = new(1, 1);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Library scan runner");
        try { await RecoverInterruptedScansAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Library scan recovery skipped: {error}"); }
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                await CleanupOrphanMediaFilesAsync(stoppingToken);
                await RunScheduledCloudScansAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.LibraryScan);
                long? taskId = await SqliteBusyRetry.ExecuteAsync(ClaimScanAsync, stoppingToken);
                errorBackoff.Reset();
                if (taskId is null) {
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.LibraryScan, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
                    continue;
                }
                await RunClaimedScanAsync(taskId.Value, stoppingToken);
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            } catch (Exception error) {
                SqliteLockDiagnostics.ObserveException(error, "claim scan", module: "Library", method: nameof(ClaimScanAsync), worker: "LibraryWorkflowService");
                await errorBackoff.DelayAfterFailureAsync(error, stoppingToken);
            }
        }
    }

    private readonly Dictionary<long, DateTimeOffset> scheduledScanRuns = new();

    private async Task RunScheduledCloudScansAsync(CancellationToken token)
    {
        if (!File.Exists(databasePath)) return;
        var due = new List<long>();
        try {
            await using var connection = await OpenAsync();
            var candidates = new List<(long Id, string Schedule)>();
            await using (var command = connection.CreateCommand()) {
                command.CommandText = """
                    SELECT Id,COALESCE(ScanSchedule,'manual')
                      FROM Libraries
                     WHERE IsEnabled=1 AND COALESCE(StorageType,'local') IN ('cloud_mount','remote_cloud')
                       AND COALESCE(ScanSchedule,'manual') IN ('daily','weekly')
                    """;
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    candidates.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach ((long id, string schedule) in candidates) {
                if (!scheduledScanRuns.TryGetValue(id, out DateTimeOffset last)) {
                    string? lastText = await ScalarTextAsync(connection, null, """
                        SELECT MAX(COALESCE(CompletedAt, StartedAt, CreatedAt))
                          FROM Tasks
                         WHERE TaskType='Scan'
                           AND Status IN ('Pending','Preparing','Running','Retrying','Completed','CompletedWithWarnings')
                           AND json_valid(PayloadJson)
                           AND json_extract(PayloadJson,'$.LibraryId')=$id
                        """, ("$id", id));
                    if (!string.IsNullOrWhiteSpace(lastText)
                        && DateTimeOffset.TryParse(lastText, out DateTimeOffset persisted)) {
                        scheduledScanRuns[id] = persisted;
                        last = persisted;
                    }
                }
                if (scheduledScanRuns.TryGetValue(id, out last)) {
                    if (schedule == "daily" && last.LocalDateTime.Date == now.LocalDateTime.Date) continue;
                    if (schedule == "weekly" && now - last < TimeSpan.FromDays(7)) continue;
                }
                scheduledScanRuns[id] = now;
                due.Add(id);
            }
        } catch (OperationCanceledException) { throw; }
        catch (Exception error) { Console.Error.WriteLine($"Scheduled scan query skipped: {error.Message}"); return; }
        foreach (long id in due) {
            try {
                _ = await StartScanAsync(id, new ScanLibraryCommand(FullScan: true, AutoSync: false, ForceRefresh: false));
            } catch (Exception error) {
                Console.Error.WriteLine($"Scheduled scan skipped for library {id}: {error.Message}");
            }
        }
    }

    private async Task CleanupOrphanMediaFilesAsync(CancellationToken token)
    {
        if (!File.Exists(databasePath)) return;
        try {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(token);
            var affected = new List<long>();
            await using (var query = connection.CreateCommand()) {
                query.Transaction = (SqliteTransaction)transaction;
                query.CommandText = """
                    SELECT DISTINCT f.MovieId
                      FROM MediaFiles f
                     WHERE f.LibraryId IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM Libraries l WHERE l.Id=f.LibraryId)
                       AND EXISTS (SELECT 1 FROM MediaFiles other
                                    JOIN Libraries l ON l.Id=other.LibraryId
                                   WHERE other.MovieId=f.MovieId AND other.MediaType='Video')
                    """;
                await using var reader = await query.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) affected.Add(reader.GetInt64(0));
            }
            if (affected.Count == 0) { await transaction.RollbackAsync(token); return; }
            await using (var delete = connection.CreateCommand()) {
                delete.Transaction = (SqliteTransaction)transaction;
                delete.CommandText = """
                    DELETE FROM MediaFiles
                     WHERE LibraryId IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM Libraries l WHERE l.Id=MediaFiles.LibraryId)
                       AND EXISTS (SELECT 1 FROM MediaFiles other
                                     JOIN Libraries l ON l.Id=other.LibraryId
                                    WHERE other.MovieId=MediaFiles.MovieId
                                      AND other.MediaType='Video')
                    """;
                await delete.ExecuteNonQueryAsync(token);
            }
            foreach (long movieId in affected)
                await PromoteSurvivingPrimaryMediaFileAsync(connection, transaction, movieId, token);
            await transaction.CommitAsync(token);
            LibraryCacheVersion.BumpMetadata(databasePath);
        } catch (OperationCanceledException) { throw; }
        catch (Exception error) {
            Console.Error.WriteLine($"Orphan media file cleanup skipped: {error.Message}");
        }
    }

    public async Task<LibraryMutationResult> CreateLibraryAsync(LibraryCommand input)
    {
        LibraryCommand clean = Validate(input);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        long id = await InsertLibraryAsync(connection, transaction, clean);
        await ReplaceFoldersAsync(connection, transaction, id, clean.Folders, clean.StorageType, clean.RemoteConnectionId);
        LibraryType createdType = MediaLibraryType.Parse(clean.LibraryType);
        string effectiveOverride = createdType == LibraryType.Standard
            ? LibraryStorageLayoutStore.NormalizeOverride(clean.StorageLayoutMode)
            : "inherit";
        await LibraryStorageLayoutStore.SetOverrideAsync(connection, transaction, id, effectiveOverride);
        bool effectiveAutoSidecar = createdType == LibraryType.Standard
            && string.Equals(clean.StorageType, "local", StringComparison.OrdinalIgnoreCase)
            && clean.AutoImportLocalSidecar;
        await LibraryAutoSidecarStore.SetEnabledAsync(connection, transaction, id, effectiveAutoSidecar);
        long auditId = await AuditAsync(connection, transaction, "LibraryCreate", "Library", id, null, clean);
        await transaction.CommitAsync();
        return new(id, true, auditId, "媒体库已创建。");
    }

    public async Task<LibraryMutationResult> UpdateLibraryAsync(long libraryId, LibraryCommand input)
    {
        LibraryCommand clean = Validate(input);
        await using var connection = await OpenAsync();
        object before = await ReadLibrarySnapshotAsync(connection, libraryId)
            ?? throw new KeyNotFoundException("媒体库不存在。");
        (string PrevStorageType, long PrevConnectionId, string PrevRootPath, LibraryType PrevLibraryType)? previous =
            await ReadCloudBindingAsync(connection, libraryId);
        await using var transaction = await connection.BeginTransactionAsync();
        // cloud_mount stores real local mount paths. Remember the previous folder
        // set so a manual folder edit can retire only the files that fell outside
        // the newly saved folders (mirroring the remote_cloud root-change path).
        IReadOnlyList<string>? previousCloudMountFolders = clean.StorageType == "cloud_mount"
            ? await ReadEnabledFolderPathsAsync(connection, transaction, libraryId)
            : null;
        LibraryType parsedType = MediaLibraryType.Parse(clean.LibraryType);
        bool isNowRemoteCloud = clean.StorageType == "remote_cloud";
        string prevStorageType = previous?.PrevStorageType ?? "local";
        long prevConnectionId = previous?.PrevConnectionId ?? 0;
        string prevRootPath = previous?.PrevRootPath ?? "";
        LibraryType prevLibraryType = previous?.PrevLibraryType ?? LibraryType.Standard;
        IReadOnlyList<string> previousRemoteFolders = isNowRemoteCloud
            ? await ReadEffectiveRemoteFoldersAsync(connection, transaction, libraryId, prevRootPath)
            : Array.Empty<string>();
        string[] newRemoteFolders = isNowRemoteCloud
            ? (clean.Folders.Where(folder => folder.Enabled).Select(folder => CloudLibraryScanService.NormalizeCloudRoot(folder.Path)).ToArray() is { Length: > 0 } explicitRemote
                ? explicitRemote
                : (!string.IsNullOrWhiteSpace(clean.RemoteRootPath) ? [CloudLibraryScanService.NormalizeCloudRoot(clean.RemoteRootPath)] : []))
            : [];
        bool remoteConnectionChanged = isNowRemoteCloud
            && (!prevStorageType.Equals("remote_cloud", StringComparison.OrdinalIgnoreCase)
                || prevConnectionId != (clean.RemoteConnectionId ?? 0));
        bool remoteRootChanged = isNowRemoteCloud
            && !SameRemoteFolderSet(previousRemoteFolders, newRemoteFolders);
        bool remoteTypeChanged = isNowRemoteCloud && prevLibraryType != parsedType;
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        bool hasReadOnlySidecarColumn = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar");
        string folderSet = hasFolderColumn ? ",IsFolder=$folder" : string.Empty;
        string readOnlySet = hasReadOnlySidecarColumn ? ",IsReadOnlySidecar=$readOnly" : string.Empty;
        var values = new List<(string Name, object? Value)> {
            ("$name", clean.Name), ("$description", clean.Description),
            ("$enabled", clean.Enabled ? 1 : 0), ("$type", MediaLibraryType.StorageValue(parsedType)), ("$source", clean.SourceType),
            ("$at", Now()), ("$id", libraryId)
        };
        if (hasFolderColumn) values.Add(("$folder", parsedType == LibraryType.Folder ? 1 : 0));
        if (hasReadOnlySidecarColumn) values.Add(("$readOnly", parsedType == LibraryType.Imported ? 1 : 0));
        bool hasStorageColumns = await HasColumnAsync(connection, "Libraries", "StorageType");
        string storageSet = hasStorageColumns
            ? ",StorageType=$storageType,RiskControlEnabled=$riskControl,ReadRemoteNfo=$readNfo,NetworkPolicy=$networkPolicy,RemoteConnectionId=$remoteConnection,RemoteRootPath=$remoteRoot,ScanSchedule=$scanSchedule"
            : string.Empty;
        if (hasStorageColumns) {
            values.AddRange([
                ("$storageType", clean.StorageType), ("$riskControl", clean.RiskControlEnabled ? 1 : 0),
                ("$readNfo", clean.ReadRemoteNfo ? 1 : 0), ("$networkPolicy", clean.NetworkPolicy),
                ("$remoteConnection", clean.RemoteConnectionId), ("$remoteRoot", clean.RemoteRootPath),
                ("$scanSchedule", clean.ScanSchedule),
            ]);
        }
        await ExecuteAsync(connection, transaction, $"""
            UPDATE Libraries
               SET Name=$name,Description=$description,IsEnabled=$enabled,LibraryType=$type{folderSet}{readOnlySet},SourceType=$source{storageSet},
                   AvailabilityStatus=CASE WHEN SourceType=$source THEN AvailabilityStatus ELSE 'Online' END,
                   LastAvailabilityCheckAt=CASE WHEN SourceType=$source THEN LastAvailabilityCheckAt ELSE NULL END,
                   LastAvailabilityError=CASE WHEN SourceType=$source THEN LastAvailabilityError ELSE NULL END,
                   UpdatedAt=$at
             WHERE Id=$id
            """, values.ToArray());
        await ReplaceFoldersAsync(connection, transaction, libraryId, clean.Folders, clean.StorageType, clean.RemoteConnectionId);
        string effectiveOverride = parsedType == LibraryType.Standard
            ? LibraryStorageLayoutStore.NormalizeOverride(clean.StorageLayoutMode)
            : "inherit";
        await LibraryStorageLayoutStore.SetOverrideAsync(connection, transaction, libraryId, effectiveOverride);
        bool effectiveAutoSidecar = parsedType == LibraryType.Standard
            && string.Equals(clean.StorageType, "local", StringComparison.OrdinalIgnoreCase)
            && clean.AutoImportLocalSidecar;
        await LibraryAutoSidecarStore.SetEnabledAsync(connection, transaction, libraryId, effectiveAutoSidecar);
        string cloudChangedAt = Now();
        bool cloudMountFoldersChanged = false;
        if (clean.StorageType == "cloud_mount" && previousCloudMountFolders is not null) {
            string[] newFolders = clean.Folders.Where(folder => folder.Enabled).Select(folder => folder.Path).ToArray();
            cloudMountFoldersChanged = !SameFolderSet(previousCloudMountFolders, newFolders);
            if (cloudMountFoldersChanged && newFolders.Length > 0)
                await MarkCloudMountFilesOutsideFoldersMissingAsync(connection, transaction, libraryId, newFolders, cloudChangedAt);
        }
        if (remoteConnectionChanged) {
            // A new connection is effectively a new library source. Keep the
            // movie metadata but retire every old cloud file immediately.
            await ExecuteAsync(connection, transaction, """
                UPDATE MediaFiles
                   SET ExistsState='Missing',UpdatedAt=$at
                 WHERE LibraryId=$id AND MediaType='Video' AND COALESCE(ExistsState,'')='Present'
                """, ("$at", cloudChangedAt), ("$id", libraryId));
            if (await TableExistsAsync(connection, "CloudSubtitleFiles"))
                await ExecuteAsync(connection, transaction,
                    "DELETE FROM CloudSubtitleFiles WHERE LibraryId=$id", ("$id", libraryId));
        } else if (remoteRootChanged) {
            var effectiveNewRoots = new List<string>(newRemoteFolders);
            if (effectiveNewRoots.Count == 0 && clean.RemoteConnectionId is > 0
                && await TableExistsAsync(connection, "RemoteConnections")) {
                string connRoot = await ScalarTextAsync(connection, transaction,
                    "SELECT COALESCE(RootPath,'') FROM RemoteConnections WHERE Id=$id",
                    ("$id", clean.RemoteConnectionId.Value)) ?? "";
                if (!string.IsNullOrWhiteSpace(connRoot))
                    effectiveNewRoots.Add(CloudLibraryScanService.NormalizeCloudRoot(connRoot));
            }
            if (effectiveNewRoots.Count == 0) effectiveNewRoots.Add("/");
            var outOfRootFileIds = new List<long>();
            await using (var files = connection.CreateCommand()) {
                files.Transaction = (SqliteTransaction)transaction;
                files.CommandText = """
                    SELECT Id,FilePath FROM MediaFiles
                     WHERE LibraryId=$id AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'
                    """;
                files.Parameters.AddWithValueSafe("$id", libraryId);
                await using var reader = await files.ExecuteReaderAsync();
                while (await reader.ReadAsync()) {
                    string filePath = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    if (!effectiveNewRoots.Any(root => CloudLibraryScanService.IsPathUnderRoot(root, filePath)))
                        outOfRootFileIds.Add(reader.GetInt64(0));
                }
            }
            bool hasSubtitleTable = await TableExistsAsync(connection, "CloudSubtitleFiles");
            foreach (long fileId in outOfRootFileIds) {
                await ExecuteAsync(connection, transaction,
                    "UPDATE MediaFiles SET ExistsState='Missing',UpdatedAt=$at WHERE Id=$id",
                    ("$at", cloudChangedAt), ("$id", fileId));
                if (hasSubtitleTable)
                    await ExecuteAsync(connection, transaction,
                        "DELETE FROM CloudSubtitleFiles WHERE MediaFileId=$media", ("$media", fileId));
            }
        }
        long auditId = await AuditAsync(connection, transaction, "LibraryUpdate", "Library", libraryId, before, clean);
        await transaction.CommitAsync();
        bool cloudBindingChanged = remoteConnectionChanged || remoteRootChanged || remoteTypeChanged;
        if (cloudBindingChanged || cloudMountFoldersChanged) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        if (isNowRemoteCloud && clean.Enabled && cloudScan is not null && cloudBindingChanged) {
            try {
                await StartScanAsync(libraryId, new ScanLibraryCommand(FullScan: true,
                    AutoSync: parsedType == LibraryType.Standard, ForceRefresh: true));
                return new(libraryId, true, auditId, "媒体库已保存，已自动开始刷新远程网盘目录。");
            } catch {
                // Already scanning or busy — the library save still succeeded.
            }
        }
        return new(libraryId, true, auditId, "媒体库已保存。");
    }

    public async Task<LibraryDeletePreview> PreviewDeleteLibraryAsync(long libraryId)
    {
        await using var connection = await OpenAsync();
        string? name = await ScalarTextAsync(connection, null, "SELECT Name FROM Libraries WHERE Id=$id", ("$id", libraryId));
        if (name is null) throw new KeyNotFoundException("媒体库不存在。");
        long folders = await ScalarLongAsync(connection, null, "SELECT COUNT(*) FROM LibraryFolders WHERE LibraryId=$id", ("$id", libraryId));
        long files = await ScalarLongAsync(connection, null, "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id", ("$id", libraryId));
        long exclusive = await ScalarLongAsync(connection, null, """
            SELECT COUNT(DISTINCT f.MovieId)
              FROM MediaFiles f
              JOIN Movies m ON m.Id=f.MovieId
             WHERE f.LibraryId=$id
               AND NOT EXISTS (
                   SELECT 1 FROM MediaFiles other
                     JOIN Libraries l ON l.Id=other.LibraryId
                    WHERE other.MovieId=f.MovieId AND other.LibraryId<>$id)
            """, ("$id", libraryId));
        long shared = await ScalarLongAsync(connection, null, """
            SELECT COUNT(DISTINCT f.MovieId)
              FROM MediaFiles f
              JOIN Movies m ON m.Id=f.MovieId
             WHERE f.LibraryId=$id
               AND EXISTS (
                   SELECT 1 FROM MediaFiles other
                     JOIN Libraries l ON l.Id=other.LibraryId
                    WHERE other.MovieId=f.MovieId AND other.LibraryId<>$id)
            """, ("$id", libraryId));
        string token = Grant("LibraryDelete", libraryId);
        return new(libraryId, name, folders, files, token, [
            "删除媒体库定义和来源文件夹；默认同时清理仅属于该库的影片记录，不删除任何磁盘文件。",
            files > 0 ? $"{files} 个媒体文件将解除媒体库关联；仅属于该库的 {exclusive} 部影片可一并移除。" : "当前没有关联媒体文件。",
            shared > 0 ? $"{shared} 部影片在其他媒体库仍有文件，将完整保留影片记录与文件关联。" : "没有跨媒体库共享的影片。",
            "确认后立即处理；如选择保留影片，可使用 removeExclusiveMovies=false。"
        ], exclusive, shared);
    }

    public async Task<LibraryMutationResult> DeleteLibraryAsync(long libraryId, LibraryDeleteCommand input)
    {
        Consume(input.ConfirmationToken, "LibraryDelete", libraryId);
        await CancelActiveLibraryTasksAsync(libraryId);
        await using var connection = await OpenAsync();
        object before = await ReadLibrarySnapshotAsync(connection, libraryId)
            ?? throw new KeyNotFoundException("媒体库不存在。");
        List<long> exclusiveMovieIds = [];
        if (input.ShouldRemoveExclusiveMovies) {
            await using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT DISTINCT f.MovieId
                  FROM MediaFiles f
                  JOIN Movies m ON m.Id=f.MovieId
                 WHERE f.LibraryId=$id
                   AND NOT EXISTS (
                       SELECT 1 FROM MediaFiles other
                         JOIN Libraries l ON l.Id=other.LibraryId
                        WHERE other.MovieId=f.MovieId AND other.LibraryId<>$id)
                 ORDER BY f.MovieId
                """;
            query.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) exclusiveMovieIds.Add(reader.GetInt64(0));
        }
        // Shared movies keep their Movie row, but every MediaFiles row owned by
        // the deleted library must be unbound. Record affected movies first so
        // their primary file can be re-elected after the unlink.
        var sharedAffectedMovieIds = new List<long>();
        await using (var affected = connection.CreateCommand()) {
            affected.CommandText = """
                SELECT DISTINCT f.MovieId
                  FROM MediaFiles f
                 WHERE f.LibraryId=$id AND f.MediaType='Video'
                   AND EXISTS (SELECT 1 FROM MediaFiles other
                                JOIN Libraries l ON l.Id=other.LibraryId
                               WHERE other.MovieId=f.MovieId AND other.LibraryId<>$id)
                """;
            affected.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await affected.ExecuteReaderAsync();
            while (await reader.ReadAsync()) sharedAffectedMovieIds.Add(reader.GetInt64(0));
        }
        await using var transaction = await connection.BeginTransactionAsync();
        if (exclusiveMovieIds.Count > 0) {
            await ExecuteAsync(connection, transaction,
                "DELETE FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))",
                ("$ids", JsonSerializer.Serialize(exclusiveMovieIds)));
        }
        await ExecuteAsync(connection, transaction,
            "DELETE FROM MediaFiles WHERE LibraryId=$id", ("$id", libraryId));
        // Cloud scans historically left Movies rows behind after their last
        // MediaFiles row was removed. Clean those cloud-only orphans now so
        // deleting a cloud library does not leave a wall of empty records.
        long orphanCloudMovies = await ScalarLongAsync(connection, transaction, """
            SELECT COUNT(*) FROM Movies m
             WHERE COALESCE(m.LegacySource,'')='LMM.CloudScan'
               AND NOT EXISTS (SELECT 1 FROM MediaFiles f WHERE f.MovieId=m.Id)
            """);
        if (orphanCloudMovies > 0) {
            await ExecuteAsync(connection, transaction, """
                DELETE FROM Movies
                 WHERE COALESCE(LegacySource,'')='LMM.CloudScan'
                   AND NOT EXISTS (SELECT 1 FROM MediaFiles f WHERE f.MovieId=Movies.Id)
                """);
        }
        foreach (long movieId in sharedAffectedMovieIds)
            await PromoteSurvivingPrimaryMediaFileAsync(connection, transaction, movieId, CancellationToken.None);
        await ExecuteAsync(connection, transaction, "DELETE FROM Libraries WHERE Id=$id", ("$id", libraryId));
        await LibraryStorageLayoutStore.RemoveOverrideAsync(connection, transaction, libraryId);
        await LibraryAutoSidecarStore.RemoveAsync(connection, transaction, libraryId);
        long auditId = await AuditAsync(connection, transaction, "LibraryDelete", "Library", libraryId, before,
            new { RemovedExclusiveMovies = exclusiveMovieIds.Count, RemovedOrphanCloudMovies = orphanCloudMovies,
                RemoveExclusiveMovies = input.ShouldRemoveExclusiveMovies });
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        string message = exclusiveMovieIds.Count > 0
            ? $"媒体库定义已删除；同时清理仅属于该库的 {exclusiveMovieIds.Count} 部影片记录"
              + (orphanCloudMovies > 0 ? $"，并清理 {orphanCloudMovies} 条无文件的云端孤儿记录。" : "（未删除任何磁盘文件）。")
            : orphanCloudMovies > 0
                ? $"媒体库定义已删除；已清理 {orphanCloudMovies} 条无文件的云端孤儿记录（未删除任何磁盘文件）。"
                : "媒体库定义已删除；未移除影片记录。";
        return new(libraryId, true, auditId, message);
    }

    private async Task CancelActiveLibraryTasksAsync(long libraryId)
    {
        await using var connection = await OpenAsync();
        var scanIds = new List<long>();
        await using (var scanQuery = connection.CreateCommand()) {
            scanQuery.CommandText = """
                SELECT Id FROM Tasks
                 WHERE TaskType='Scan'
                   AND Status IN ('Pending','Preparing','Running','Retrying','Cancelling')
                   AND json_valid(PayloadJson)
                   AND json_extract(PayloadJson,'$.LibraryId')=$id
                """;
            scanQuery.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await scanQuery.ExecuteReaderAsync();
            while (await reader.ReadAsync()) scanIds.Add(reader.GetInt64(0));
        }
        foreach (long scanId in scanIds) {
            try { await CancelTaskAsync(scanId); }
            catch (KeyNotFoundException) { }
            catch (InvalidOperationException) { }
        }
        var syncIds = new List<long>();
        await using (var syncQuery = connection.CreateCommand()) {
            syncQuery.CommandText = """
                SELECT Id FROM Tasks
                 WHERE TaskType='Sync'
                   AND Status IN ('Pending','Preparing','Running','Retrying','Cancelling')
                   AND CurrentMovieId IN (SELECT DISTINCT MovieId FROM MediaFiles WHERE LibraryId=$id)
                """;
            syncQuery.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await syncQuery.ExecuteReaderAsync();
            while (await reader.ReadAsync()) syncIds.Add(reader.GetInt64(0));
        }
        if (metadataSync is not null)
            foreach (long syncId in syncIds) await metadataSync.SignalCancellation(syncId);
        var deleteIds = new List<long>();
        await using (var deleteQuery = connection.CreateCommand()) {
            deleteQuery.CommandText = """
                SELECT DISTINCT t.Id
                  FROM Tasks t
                 WHERE t.TaskType IN ('DeleteMedia','DeleteMetadata')
                   AND t.Status IN ('Pending','Preparing','Running','Retrying','Cancelling')
                   AND json_valid(t.PayloadJson)
                   AND EXISTS (
                       SELECT 1 FROM json_each(json_extract(t.PayloadJson,'$.MovieIds')) j
                         JOIN MediaFiles f ON f.MovieId=j.value
                        WHERE f.LibraryId=$id)
                """;
            deleteQuery.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await deleteQuery.ExecuteReaderAsync();
            while (await reader.ReadAsync()) deleteIds.Add(reader.GetInt64(0));
        }
        if (safeDelete is not null)
            foreach (long deleteId in deleteIds) await safeDelete.SignalCancellation(deleteId);
        string at = Now();
        await ExecuteAsync(connection, null, """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
             WHERE Status IN ('Pending','Preparing','Running','Retrying','Cancelling')
               AND (
                    (TaskType IN ('Sync','DeleteResources','Screenshot','MetadataRepair')
                     AND CurrentMovieId IN (
                         SELECT DISTINCT MovieId FROM MediaFiles WHERE LibraryId=$id))
                    OR (TaskType IN ('DeleteMedia','DeleteMetadata')
                        AND json_valid(PayloadJson)
                        AND EXISTS (
                            SELECT 1 FROM json_each(json_extract(PayloadJson,'$.MovieIds')) j
                              JOIN MediaFiles f ON f.MovieId=j.value
                             WHERE f.LibraryId=$id))
                    OR (TaskType='Scan'
                        AND json_valid(PayloadJson)
                        AND json_extract(PayloadJson,'$.LibraryId')=$id)
               )
            """, ("$at", at), ("$id", libraryId));
    }

    public async Task<LibraryMissingCleanupPreview> PreviewMissingCleanupAsync(long libraryId)
    {
        await using var connection = await OpenAsync();
        await EnsureCloudCleanupSafeAsync(connection, libraryId);
        string? name = await ScalarTextAsync(connection, null, "SELECT Name FROM Libraries WHERE Id=$id", ("$id", libraryId));
        if (name is null) throw new KeyNotFoundException("媒体库不存在。");
        long missingFiles = await ScalarLongAsync(connection, null,
            "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND ExistsState='Missing'", ("$id", libraryId));
        long affectedMovies = await ScalarLongAsync(connection, null,
            "SELECT COUNT(DISTINCT MovieId) FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND ExistsState='Missing'", ("$id", libraryId));
        long orphanMovies = await ScalarLongAsync(connection, null, """
            SELECT COUNT(*) FROM Movies m
             WHERE EXISTS(SELECT 1 FROM MediaFiles f WHERE f.MovieId=m.Id AND f.LibraryId=$id
                           AND f.MediaType='Video' AND f.ExistsState='Missing')
               AND NOT EXISTS(SELECT 1 FROM MediaFiles f WHERE f.MovieId=m.Id
                               AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing')
            """, ("$id", libraryId));
        string token = Grant("LibraryMissingCleanup", libraryId);
        return new(libraryId, name, missingFiles, affectedMovies, orphanMovies, token, [
            $"将从数据库移除 {missingFiles} 条已确认缺失的文件关联，涉及 {affectedMovies} 部影片；其中 {orphanMovies} 部已无任何可用副本，将一并移除影片记录。",
            "仅清理数据库记录，不会删除磁盘或网盘上的任何源文件。",
            $"影片仍有可用副本时，只删除失效关联并保留影片与全部元数据、评分、收藏和标签。"
        ]);
    }

    private static async Task EnsureCloudCleanupSafeAsync(SqliteConnection connection, long libraryId)
    {
        bool hasStorage = await HasColumnAsync(connection, "Libraries", "StorageType");
        string storageRaw = hasStorage
            ? await ScalarTextAsync(connection, null, "SELECT COALESCE(StorageType,'local') FROM Libraries WHERE Id=$id", ("$id", libraryId)) ?? "local"
            : "local";
        MediaLibraryStorageType storage = CloudLibraryPolicy.ParseStorageType(storageRaw);
        if (!CloudLibraryPolicy.IsCloud(storage)) return;
        if (storage == MediaLibraryStorageType.RemoteCloud) return; // remote provider health is checked by the remote scan/cleanup path.

        var folders = new List<string>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT FolderPath FROM LibraryFolders WHERE LibraryId=$id AND IsEnabled=1";
            command.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) folders.Add(reader.GetString(0));
        }
        int existing = Convert.ToInt32(await ScalarLongAsync(connection, null,
            "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'", ("$id", libraryId)));
        int missing = Convert.ToInt32(await ScalarLongAsync(connection, null,
            "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND ExistsState='Missing'", ("$id", libraryId)));
        bool accessible = folders.Count > 0 && folders.All(Directory.Exists);
        bool empty = folders.Count == 0 || folders.All(folder => !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any());
        CloudCleanupGuardResult guard = CloudLibraryPolicy.ValidateCleanup(accessible, empty, existing, missing);
        if (!guard.Allowed) throw new InvalidOperationException(guard.Reason);
    }

    public async Task<LibraryMissingCleanupResult> CleanupMissingAsync(long libraryId, ConfirmCommand input)
    {
        Consume(input.ConfirmationToken, "LibraryMissingCleanup", libraryId);
        await using var connection = await OpenAsync();
        await EnsureCloudCleanupSafeAsync(connection, libraryId);
        await using var transaction = await connection.BeginTransactionAsync();
        var affectedMovieIds = new List<long>();
        await using (var primaryCmd = connection.CreateCommand()) {
            primaryCmd.Transaction = (SqliteTransaction)transaction;
            primaryCmd.CommandText = "SELECT DISTINCT MovieId FROM MediaFiles WHERE LibraryId=$id AND MovieId IS NOT NULL AND MediaType='Video' AND ExistsState='Missing'";
            primaryCmd.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await primaryCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) affectedMovieIds.Add(reader.GetInt64(0));
        }
        long affectedMovies = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(DISTINCT MovieId) FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND ExistsState='Missing'", ("$id", libraryId));
        long missingFiles = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND ExistsState='Missing'", ("$id", libraryId));
        await ExecuteAsync(connection, transaction,
            "DELETE FROM MediaFiles WHERE LibraryId=$id AND MediaType='Video' AND ExistsState='Missing'", ("$id", libraryId));
        foreach (long movieId in affectedMovieIds) {
            await PromoteSurvivingPrimaryMediaFileAsync(connection, transaction, movieId, CancellationToken.None);
        }
        long removedMovies = 0;
        foreach (long movieId in affectedMovieIds) {
            await using var remove = connection.CreateCommand();
            remove.Transaction = (SqliteTransaction)transaction;
            remove.CommandText = """
                DELETE FROM Movies
                 WHERE Id=$movie
                   AND NOT EXISTS(SELECT 1 FROM MediaFiles f WHERE f.MovieId=$movie
                                  AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing')
                """;
            remove.Parameters.AddWithValueSafe("$movie", movieId);
            removedMovies += await remove.ExecuteNonQueryAsync();
        }
        long auditId = await AuditAsync(connection, transaction, "LibraryMissingCleanup", "Library", libraryId,
            new { MissingFiles = missingFiles, AffectedMovies = affectedMovies, RemovedMovies = removedMovies },
            new { RemovedFiles = missingFiles, RemovedMovies = removedMovies });
        await transaction.CommitAsync();
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        return new(libraryId, missingFiles, affectedMovies, removedMovies, auditId,
            $"已清理 {missingFiles} 条缺失文件记录，涉及 {affectedMovies} 部影片；其中 {removedMovies} 部无可用副本的影片记录已移除。");
    }

    public async Task<MissingMoviesPurgePreview> PreviewMissingMoviesPurgeAsync(
        MissingMoviesPurgePreviewCommand input,
        CancellationToken token = default)
    {
        await using var connection = await OpenAsync();
        List<MissingMovieCandidate> candidates = await QueryMissingPurgeCandidatesAsync(
            connection, input.Query, input.LibraryId, input.ActorId, input.RatingFilter, token);
        List<StaleMissingFileCandidate> staleFiles = await QueryStaleMissingFileCandidatesAsync(
            connection, input.Query, input.LibraryId, input.ActorId, token);
        int protectedRated = candidates.Count(c => c.ProtectedByState);
        MissingMovieCandidate[] targets = input.ProtectRatedOrFavorite
            ? candidates.Where(c => !c.ProtectedByState).ToArray()
            : candidates.ToArray();

        MissingMoviesLibraryBreakdown[] byLibrary = candidates
            .GroupBy(c => (c.LibraryId, c.LibraryName))
            .Select(g => new MissingMoviesLibraryBreakdown(g.Key.LibraryId, g.Key.LibraryName, g.Count()))
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.LibraryName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string[] samplePaths = targets
            .Select(c => c.SampleLabel)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(6)
            .ToArray();
        string[] staleSamplePaths = staleFiles
            .Select(f => f.FilePath)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(6)
            .ToArray();

        int expectedStaleCount = input.CleanStaleMissingFileLinks ? staleFiles.Count : 0;
        string fingerprint = ComputePurgeScopeFingerprint(
            targets.Select(t => t.MovieId),
            input.CleanStaleMissingFileLinks ? staleFiles.Select(f => f.MediaFileId) : null);
        var now = DateTimeOffset.UtcNow;
        foreach (var stale in missingPurgeGrants.Where(pair => pair.Value.ExpiresAt < now).ToArray())
            missingPurgeGrants.TryRemove(stale.Key, out _);
        if (missingPurgeGrants.Count >= 100)
            foreach (var stale in missingPurgeGrants.OrderBy(pair => pair.Value.ExpiresAt).Take(20).ToArray())
                missingPurgeGrants.TryRemove(stale.Key, out _);

        string confirmationToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        missingPurgeGrants[confirmationToken] = new(fingerprint, targets.Length, expectedStaleCount, now.AddMinutes(15));

        var warnings = new List<string> {
            "仅清理数据库中已无磁盘现存视频文件的残余影片记录，绝不删除磁盘上任何现存影片文件。",
            "如果影片只是在外部移动了位置或修改了文件名，请先对新目录执行扫描让系统按指纹自动承接原截图、资料、标签和评分，不要先点清理缺失。",
            "执行前会自动备份当前数据库（保留最近 10 次清理操作备份）。"
        };
        if (input.ProtectRatedOrFavorite && protectedRated > 0)
            warnings.Add($"已启用保护：将保留 {protectedRated} 部已评分或已收藏影片记录，只清理其余 {targets.Length} 部。");
        else if (!input.ProtectRatedOrFavorite && protectedRated > 0)
            warnings.Add($"注意：本次未启用保护，将一并删除 {protectedRated} 部已评分或已收藏的缺失影片记录。");
        if (input.CleanStaleMissingFileLinks && staleFiles.Count > 0)
            warnings.Add($"本次还将清理 {staleFiles.Count} 条挂载在现存影片下的已失效副文件记录（只移除失效路径关联，不删除影片资料和任何磁盘文件）。");

        return new(
            candidates.Count,
            targets.Length,
            protectedRated,
            input.ProtectRatedOrFavorite,
            byLibrary,
            samplePaths,
            confirmationToken,
            warnings,
            staleFiles.Count,
            staleSamplePaths);
    }

    public async Task<MissingMoviesPurgeResult> ExecuteMissingMoviesPurgeAsync(
        MissingMoviesPurgeExecuteCommand input,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(input.ConfirmationToken)
            || !missingPurgeGrants.TryGetValue(input.ConfirmationToken, out MissingPurgeGrant? grant)
            || grant.ExpiresAt < DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("清理确认已失效，请重新预检。");
        if (input.ExpectedCount != grant.ExpectedCount || input.ExpectedStaleFileCount != grant.ExpectedStaleFileCount)
            throw new UnauthorizedAccessException("待清理数量与预检不一致，请重新预检。");

        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, null, "PRAGMA foreign_keys = ON;", token);
        List<MissingMovieCandidate> candidates = await QueryMissingPurgeCandidatesAsync(
            connection, input.Query, input.LibraryId, input.ActorId, input.RatingFilter, token);
        List<StaleMissingFileCandidate> staleFiles = input.CleanStaleMissingFileLinks
            ? await QueryStaleMissingFileCandidatesAsync(connection, input.Query, input.LibraryId, input.ActorId, token)
            : [];
        MissingMovieCandidate[] targets = input.ProtectRatedOrFavorite
            ? candidates.Where(c => !c.ProtectedByState).ToArray()
            : candidates.ToArray();

        string currentFingerprint = ComputePurgeScopeFingerprint(
            targets.Select(t => t.MovieId),
            input.CleanStaleMissingFileLinks ? staleFiles.Select(f => f.MediaFileId) : null);
        if (targets.Length != grant.ExpectedCount
            || staleFiles.Count != grant.ExpectedStaleFileCount
            || !string.Equals(currentFingerprint, grant.ScopeFingerprint, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("清理范围已发生变化，请重新预检。");
        if (!missingPurgeGrants.TryRemove(input.ConfirmationToken, out _))
            throw new UnauthorizedAccessException("该清理确认已被使用，请勿重复提交。");

        if (targets.Length == 0 && staleFiles.Count == 0)
            return new(0, candidates.Count, 0, "当前范围内没有可清理的缺失影片或失效副文件记录。", 0);

        string backupPath = await BackupDatabaseAsync("missing-movies-purge");
        string? databaseDir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(databaseDir))
            ProductWriter.PruneOperationBackups(Path.Combine(databaseDir, "backups", "operations"), "missing-movies-purge", 10);

        bool hasMovieGroupMembers = await SqlitePriority.TableExistsAsync(connection, "MovieGroupMembers", token);
        bool hasMovieGroups = await SqlitePriority.TableExistsAsync(connection, "MovieGroups", token);
        const int batchSize = 250;
        long[] targetIds = targets.Select(t => t.MovieId).ToArray();
        int deleted = 0;

        for (int offset = 0; offset < targetIds.Length; offset += batchSize)
        {
            token.ThrowIfCancellationRequested();
            if (offset > 0)
                await SqlitePriority.WaitForBackgroundTurnAsync(token);

            long[] batch = targetIds.Skip(offset).Take(batchSize).ToArray();
            string idsJson = JsonSerializer.Serialize(batch);
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (hasMovieGroupMembers || hasMovieGroups)
            {
                var groupedIds = new HashSet<long>();
                if (hasMovieGroupMembers)
                {
                    await using var gm = connection.CreateCommand();
                    gm.Transaction = (SqliteTransaction)transaction;
                    gm.CommandText = "SELECT DISTINCT MovieId FROM MovieGroupMembers WHERE MovieId IN (SELECT value FROM json_each($ids))";
                    gm.Parameters.AddWithValueSafe("$ids", idsJson);
                    await using var r = await gm.ExecuteReaderAsync(token);
                    while (await r.ReadAsync(token)) groupedIds.Add(r.GetInt64(0));
                }
                if (hasMovieGroups)
                {
                    await using var gg = connection.CreateCommand();
                    gg.Transaction = (SqliteTransaction)transaction;
                    gg.CommandText = "SELECT DISTINCT CanonicalMovieId FROM MovieGroups WHERE CanonicalMovieId IN (SELECT value FROM json_each($ids))";
                    gg.Parameters.AddWithValueSafe("$ids", idsJson);
                    await using var r = await gg.ExecuteReaderAsync(token);
                    while (await r.ReadAsync(token)) groupedIds.Add(r.GetInt64(0));
                }
                foreach (long groupedId in groupedIds)
                    await ProductWriter.DetachMovieFromGroupsAsync(connection, transaction, groupedId);
            }

            var formerActorIds = new List<long>();
            if (await SqlitePriority.TableExistsAsync(connection, "MovieActors", token, (SqliteTransaction)transaction)) {
                await using var aq = connection.CreateCommand();
                aq.Transaction = (SqliteTransaction)transaction;
                aq.CommandText = "SELECT DISTINCT ActorId FROM MovieActors WHERE MovieId IN (SELECT value FROM json_each($ids)) AND ActorId>0";
                aq.Parameters.AddWithValueSafe("$ids", idsJson);
                await using var ar = await aq.ExecuteReaderAsync(token);
                while (await ar.ReadAsync(token)) formerActorIds.Add(ar.GetInt64(0));
            }

            foreach (long purgeMovieId in batch)
                await SafeDeleteWorkflowService.RetainMovieResourcesAsync(
                    connection, (SqliteTransaction)transaction, null, purgeMovieId, token, includeMetadataSnapshot: false);

            await using (var del = connection.CreateCommand())
            {
                del.Transaction = (SqliteTransaction)transaction;
                del.CommandText = "DELETE FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
                del.Parameters.AddWithValueSafe("$ids", idsJson);
                deleted += await del.ExecuteNonQueryAsync(token);
            }
            if (formerActorIds.Count > 0) {
                await ActorCatalogService.CleanupOrphanedSystemActorsInTransactionAsync(
                    connection, (SqliteTransaction)transaction, formerActorIds, token);
            }
            await SafeDeleteWorkflowService.MarkOrphanScanStaleAsync(connection, (SqliteTransaction)transaction, token);
            await transaction.CommitAsync(token);
        }

        int removedStaleLinks = 0;
        if (staleFiles.Count > 0)
        {
            for (int offset = 0; offset < staleFiles.Count; offset += batchSize)
            {
                token.ThrowIfCancellationRequested();
                if (offset > 0 || targetIds.Length > 0)
                    await SqlitePriority.WaitForBackgroundTurnAsync(token);

                StaleMissingFileCandidate[] staleBatch = staleFiles.Skip(offset).Take(batchSize).ToArray();
                string staleIdsJson = JsonSerializer.Serialize(staleBatch.Select(f => f.MediaFileId).ToArray());
                await using var staleTx = await connection.BeginTransactionAsync(token);
                await using (var delFiles = connection.CreateCommand())
                {
                    delFiles.Transaction = (SqliteTransaction)staleTx;
                    delFiles.CommandText = "DELETE FROM MediaFiles WHERE Id IN (SELECT value FROM json_each($ids)) AND MediaType='Video' AND ExistsState='Missing'";
                    delFiles.Parameters.AddWithValueSafe("$ids", staleIdsJson);
                    removedStaleLinks += await delFiles.ExecuteNonQueryAsync(token);
                }
                foreach (long affectedMovieId in staleBatch.Where(f => f.IsPrimary).Select(f => f.MovieId).Distinct())
                {
                    await PromoteSurvivingPrimaryMediaFileAsync(connection, staleTx, affectedMovieId, token);
                }
                await staleTx.CommitAsync(token);
            }
        }

        long auditId;
        await using (var auditTx = await connection.BeginTransactionAsync(token))
        {
            auditId = await AuditAsync(connection, auditTx, "MissingMoviesPurge", "Library", input.LibraryId,
                new {
                    BackupPath = backupPath,
                    TotalMatched = candidates.Count,
                    TargetCount = targets.Length,
                    ProtectedRated = input.ProtectRatedOrFavorite,
                    CleanStaleMissingFileLinks = input.CleanStaleMissingFileLinks,
                    TargetStaleFileCount = staleFiles.Count,
                    SamplePaths = targets.Select(t => t.SampleLabel).Take(10).ToArray(),
                    StaleSamplePaths = staleFiles.Select(f => f.FilePath).Take(10).ToArray()
                },
                new { DeletedMovies = deleted, RemovedStaleFileLinks = removedStaleLinks });
            await auditTx.CommitAsync(token);
        }

        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);

        long remaining = await ScalarLongAsync(connection, null,
            "SELECT COUNT(*) FROM Movies m WHERE NOT EXISTS(SELECT 1 FROM MediaFiles pf WHERE pf.MovieId=m.Id AND pf.IsPrimary=1 AND pf.MediaType='Video' AND COALESCE(pf.ExistsState,'')<>'Missing')");

        string summaryMessage = (deleted, removedStaleLinks) switch {
            (> 0, > 0) => $"已清理 {deleted} 条缺失影片记录与 {removedStaleLinks} 条失效副文件记录（已自动备份数据库）。",
            (> 0, 0) => $"已清理 {deleted} 条缺失影片记录（已自动备份数据库）。",
            (0, > 0) => $"已清理 {removedStaleLinks} 条失效副文件记录，现存影片与资料已完整保留（已自动备份数据库）。",
            _ => "未删除任何缺失影片或失效副文件记录。"
        };
        return new(deleted, (int)remaining, auditId, summaryMessage, removedStaleLinks, deleted > 0 ? targetIds : null);
    }

    private async Task<List<MissingMovieCandidate>> QueryMissingPurgeCandidatesAsync(
        SqliteConnection connection,
        string? query,
        long? libraryId,
        long? actorId,
        string? ratingFilter,
        CancellationToken token)
    {
        AdvancedSearchPlan plan = await ProductReader.BuildAdvancedSearchPlanAsync(
            databasePath,
            query ?? string.Empty,
            actorId,
            null, null, null, null, null, null, null,
            0,
            string.IsNullOrWhiteSpace(ratingFilter) ? "all" : ratingFilter,
            "all",
            "missing",
            "missing-media",
            libraryId,
            "newest",
            existingConnection: connection);

        var items = new List<MissingMovieCandidate>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT m.Id,
                   f.LibraryId,
                   COALESCE(l.Name, '未归属媒体库 / 残余记录') AS LibraryName,
                   COALESCE(NULLIF(f.FilePath,''), NULLIF(m.Title,''), NULLIF(m.Code,''), CAST(m.Id AS TEXT)) AS SampleLabel,
                   CASE WHEN COALESCE(s.IsFavorite,0)=1 OR (COALESCE(s.HasUserRating,0)=1 AND COALESCE(s.UserRating,0)>0) THEN 1 ELSE 0 END AS IsProtected
              FROM Movies m
              LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
              LEFT JOIN UserMovieState s ON s.MovieId=m.Id
             WHERE ({plan.Condition})
               AND NOT EXISTS(SELECT 1 FROM MediaFiles pf WHERE pf.MovieId=m.Id AND pf.MediaType='Video' AND COALESCE(pf.ExistsState,'')<>'Missing')
             GROUP BY m.Id
             ORDER BY m.Id
            """;
        foreach ((string paramName, object paramValue) in plan.Parameters)
            cmd.Parameters.AddWithValueSafe(paramName, paramValue);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            items.Add(new(
                reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4) == 1));
        }
        return items;
    }

    private static async Task<List<StaleMissingFileCandidate>> QueryStaleMissingFileCandidatesAsync(
        SqliteConnection connection,
        string? query,
        long? libraryId,
        long? actorId,
        CancellationToken token)
    {
        var conditions = new List<string> {
            "mf.MediaType='Video'",
            "mf.ExistsState='Missing'",
            "EXISTS(SELECT 1 FROM MediaFiles pf WHERE pf.MovieId=mf.MovieId AND pf.MediaType='Video' AND COALESCE(pf.ExistsState,'')<>'Missing')"
        };
        var parameters = new List<(string Name, object Value)>();
        if (libraryId.HasValue) {
            conditions.Add("mf.LibraryId=$library");
            parameters.Add(("$library", libraryId.Value));
        }
        if (actorId.HasValue) {
            conditions.Add("EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=mf.MovieId AND ma.ActorId=$actor)");
            parameters.Add(("$actor", actorId.Value));
        }
        if (!string.IsNullOrWhiteSpace(query)) {
            conditions.Add("(mf.FilePath LIKE $q OR COALESCE(m.Code,'') LIKE $q OR COALESCE(m.Title,'') LIKE $q)");
            parameters.Add(("$q", $"%{query.Trim()}%"));
        }

        var items = new List<StaleMissingFileCandidate>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT mf.Id, mf.MovieId, mf.LibraryId, COALESCE(l.Name, '未归属媒体库 / 残余记录') AS LibraryName, mf.FilePath, COALESCE(mf.IsPrimary,0)
              FROM MediaFiles mf
              JOIN Movies m ON m.Id=mf.MovieId
              LEFT JOIN Libraries l ON l.Id=mf.LibraryId
             WHERE {string.Join(" AND ", conditions)}
             ORDER BY mf.MovieId, mf.Id
            """;
        foreach ((string paramName, object paramValue) in parameters)
            cmd.Parameters.AddWithValueSafe(paramName, paramValue);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            items.Add(new(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5) == 1));
        }
        return items;
    }

    private static async Task PromoteSurvivingPrimaryMediaFileAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        long movieId,
        CancellationToken token)
    {
        await FilenameSuffixTagService.ReconcileMovieEditionsAndPrimaryAsync(connection, transaction, movieId, token);
        long hasPresentPrimary = await ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing' AND IsPrimary=1",
            ("$movie", movieId));
        if (hasPresentPrimary > 0) return;

        long winnerId;
        try {
            winnerId = await ScalarLongAsync(connection, transaction,
                """
                SELECT COALESCE((
                    SELECT f.Id FROM MediaFiles f
                      LEFT JOIN Libraries l ON l.Id=f.LibraryId
                     WHERE f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                     ORDER BY CASE COALESCE(l.StorageType,'local') WHEN 'local' THEN 0 WHEN 'cloud_mount' THEN 1 ELSE 2 END,
                              COALESCE(f.PartIndex, 999999), f.Id LIMIT 1), 0)
                """,
                ("$movie", movieId));
        } catch (SqliteException) {
            winnerId = await ScalarLongAsync(connection, transaction,
                "SELECT COALESCE((SELECT Id FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing' ORDER BY COALESCE(PartIndex, 999999), Id LIMIT 1), 0)",
                ("$movie", movieId));
        }
        if (winnerId <= 0) return;

        await ExecuteAsync(connection, transaction,
            "UPDATE MediaFiles SET IsPrimary=CASE WHEN Id=$winner THEN 1 ELSE 0 END, UpdatedAt=$at WHERE MovieId=$movie AND MediaType='Video'",
            token, ("$winner", winnerId), ("$at", Now()), ("$movie", movieId));
    }

    private static string ComputePurgeScopeFingerprint(IEnumerable<long> movieIds, IEnumerable<long>? staleFileIds = null)
    {
        string joined = string.Join(',', movieIds.OrderBy(id => id));
        if (staleFileIds is not null)
            joined += "|stale:" + string.Join(',', staleFileIds.OrderBy(id => id));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }

    public async Task<ScanLaunchResult> StartScanAsync(long libraryId, ScanLibraryCommand input)
    {
        await using var connection = await OpenAsync();
        long exists = await ScalarLongAsync(connection, null,
            "SELECT COUNT(*) FROM Libraries WHERE Id=$id AND IsEnabled=1", ("$id", libraryId));
        if (exists == 0) throw new KeyNotFoundException("媒体库不存在或已停用。");
        long activeScanId = await ScalarLongAsync(connection, null,
            "SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType='Scan' AND Status IN ('Pending','Preparing','Running','Retrying') AND json_valid(PayloadJson) AND json_extract(PayloadJson,'$.LibraryId')=$id",
            ("$id", libraryId));
        if (activeScanId > 0) return new(activeScanId, "Running", "该媒体库已有正在进行的扫描任务，已复用当前任务。");
        string at = Now();
        string storageRaw = await HasColumnAsync(connection, "Libraries", "StorageType")
            ? await ScalarTextAsync(connection, null,
                "SELECT COALESCE(StorageType,'local') FROM Libraries WHERE Id=$id", ("$id", libraryId)) ?? "local"
            : "local";
        string provider = ScanProviderForStorage(storageRaw);
        string insertSql = await HasColumnAsync(connection, "Tasks", "Provider")
            ? """
              INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
              VALUES('Scan','Pending','Pending',$provider,0,0,0,$payload,$at,$at);
              SELECT last_insert_rowid();
              """
            : """
              INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
              VALUES('Scan','Pending','Pending',0,0,0,$payload,$at,$at);
              SELECT last_insert_rowid();
              """;
        long taskId = await InsertIdAsync(connection, null, insertSql,
            ("$provider", provider), ("$payload", JsonSerializer.Serialize(new { LibraryId = libraryId, input.FullScan, input.AutoSync, input.ForceRefresh })), ("$at", at));
        await LogAsync(connection, null, taskId, "Info", "扫描任务已进入队列。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        return new(taskId, "Pending", "扫描任务已创建，可在任务中心查看进度。");
    }

    private static string ScanProviderForStorage(string? raw) =>
        CloudLibraryPolicy.ParseStorageType(raw) switch
        {
            MediaLibraryStorageType.RemoteCloud => "RemoteCloud",
            MediaLibraryStorageType.CloudMount => "CloudMount",
            _ => "Local",
        };

    private static string ScanProviderForLibraries(string? raw)
    {
        string[] values = (raw ?? "local")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return values.Length == 1 ? ScanProviderForStorage(values[0]) : "Mixed";
    }

    public async Task<ScanLaunchResult> StartScanAllAsync(ScanLibraryCommand input)
    {
        await using var connection = await OpenAsync();
        long enabledCount = await ScalarLongAsync(connection, null,
            "SELECT COUNT(*) FROM Libraries WHERE IsEnabled=1");
        if (enabledCount == 0) throw new InvalidOperationException("当前没有已启用的媒体库，请先创建并启用媒体库。");
        long activeScanId = await ScalarLongAsync(connection, null,
            "SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType='Scan' AND Status IN ('Pending','Preparing','Running','Retrying') AND json_valid(PayloadJson) AND COALESCE(json_extract(PayloadJson,'$.AllLibraries'),0)=1");
        if (activeScanId > 0) return new(activeScanId, "Running", "全部媒体库已有正在进行的扫描任务，已复用当前任务。");
        string at = Now();
        string storages = await HasColumnAsync(connection, "Libraries", "StorageType")
            ? await ScalarTextAsync(connection, null,
                "SELECT COALESCE(GROUP_CONCAT(DISTINCT COALESCE(StorageType,'local')),'local') FROM Libraries WHERE IsEnabled=1") ?? "local"
            : "local";
        string provider = ScanProviderForLibraries(storages);
        string insertSql = await HasColumnAsync(connection, "Tasks", "Provider")
            ? """
              INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
              VALUES('Scan','Pending','Pending',$provider,0,0,0,$payload,$at,$at);
              SELECT last_insert_rowid();
              """
            : """
              INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
              VALUES('Scan','Pending','Pending',0,0,0,$payload,$at,$at);
              SELECT last_insert_rowid();
              """;
        long taskId = await InsertIdAsync(connection, null, insertSql,
            ("$provider", provider), ("$payload", JsonSerializer.Serialize(new { AllLibraries = true, input.FullScan, input.AutoSync, input.ForceRefresh })), ("$at", at));
        await LogAsync(connection, null, taskId, "Info", input.FullScan ? "全部媒体库全量扫描任务已进入队列。" : "全部媒体库增量扫描任务已进入队列。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        return new(taskId, "Pending", "全部媒体库扫描任务已创建，可在任务中心查看进度。");
    }

    public async Task<TaskMutationResult> PauseTaskAsync(long taskId)
    {
        await using var persistentConnection = await OpenAsync();
        if (await ScalarLongAsync(persistentConnection, null, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType='Scan'", ("$id", taskId)) == 0)
            throw new KeyNotFoundException("任务不存在。");
        if (scanControls.TryGetValue(taskId, out ScanControl? persistentControl)) persistentControl.Paused = true;
        await ExecuteAsync(persistentConnection, null, """
            UPDATE Tasks
               SET Status='Paused',Stage='Paused',UpdatedAt=$at
             WHERE Id=$id AND Status IN ('Pending','Retrying','Preparing','Running')
            """, ("$at", Now()), ("$id", taskId));
        await LogAsync(persistentConnection, null, taskId, "Info", "任务已暂停。");
        return new(taskId, "Paused", "任务已暂停。");
    }

    public async Task<TaskMutationResult> ResumeTaskAsync(long taskId)
    {
        await using var persistentConnection = await OpenAsync();
        if (await ScalarLongAsync(persistentConnection, null, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType='Scan'", ("$id", taskId)) == 0)
            throw new KeyNotFoundException("任务不存在。");
        if (scanControls.TryGetValue(taskId, out ScanControl? persistentControl)) persistentControl.Paused = false;
        await ExecuteAsync(persistentConnection, null, """
            UPDATE Tasks
               SET Status='Pending',Stage='Pending',UpdatedAt=$at
             WHERE Id=$id AND Status='Paused'
            """, ("$at", Now()), ("$id", taskId));
        await LogAsync(persistentConnection, null, taskId, "Info", "任务已继续。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        return new(taskId, "Pending", "任务已继续。");
    }

    public async Task<TaskMutationResult> CancelTaskAsync(long taskId)
    {
        await using var persistentConnection = await OpenAsync();
        string? persistentStatus = await ScalarTextAsync(persistentConnection, null, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType='Scan'", ("$id", taskId));
        if (persistentStatus is null) throw new KeyNotFoundException("任务不存在。");
        if (persistentStatus is "Completed" or "Failed" or "Cancelled") throw new InvalidOperationException("该任务已经结束。");
        if (scanControls.TryGetValue(taskId, out ScanControl? persistentControl)) persistentControl.Cancellation.Cancel();
        await ExecuteAsync(persistentConnection, null, """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id
            """, ("$at", Now()), ("$id", taskId));
        await LogAsync(persistentConnection, null, taskId, "Warning", "任务已由用户取消。");
        return new(taskId, "Cancelled", "任务已取消；已经提交的单项导入不会回滚。");
    }

    public async Task<ScanLaunchResult> RetryTaskAsync(long taskId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TaskType,Status,PayloadJson FROM Tasks WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", taskId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new KeyNotFoundException("任务不存在。");
        string type = reader.GetString(0);
        string status = reader.GetString(1);
        string payload = reader.IsDBNull(2) ? "" : reader.GetString(2);
        if (type != "Scan") throw new InvalidOperationException("当前仅扫描任务支持重试。");
        if (status is not ("Failed" or "Cancelled")) throw new InvalidOperationException("只有失败或已取消的任务可以重试。");
        _ = payload;
        await ExecuteAsync(connection, null, """
            UPDATE Tasks
               SET Status='Retrying',Stage='Retrying',Progress=0,CompletedItems=0,ErrorMessage=NULL,
                   CompletedAt=NULL,CancellationRequested=0,RetryCount=RetryCount+1,UpdatedAt=$at
             WHERE Id=$id
            """, ("$at", Now()), ("$id", taskId));
        await LogAsync(connection, null, taskId, "Info", "扫描任务已进入重试队列。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        return new(taskId, "Retrying", "扫描任务已进入重试队列。");
    }

    public async Task<bool> RunQueuedScanForTestsAsync(long taskId, CancellationToken cancellationToken = default)
    {
        if (!await ClaimSpecificScanAsync(taskId, cancellationToken)) return false;
        await RunClaimedScanAsync(taskId, cancellationToken);
        return true;
    }

    public Task RecoverInterruptedScansForTestsAsync(CancellationToken cancellationToken = default) =>
        RecoverInterruptedScansAsync(cancellationToken);

    private async Task RunClaimedScanAsync(long taskId, CancellationToken cancellationToken)
    {
        ScanTaskPayload payload = await ReadScanTaskPayloadAsync(taskId, cancellationToken);
        scanControls[taskId] = new ScanControl();
        using CancellationTokenRegistration registration = cancellationToken.Register(() => {
            if (scanControls.TryGetValue(taskId, out ScanControl? control)) control.Cancellation.Cancel();
        });
        if (payload.AllLibraries)
            await ExecuteScanAllAsync(taskId, new(payload.FullScan, payload.AutoSync, payload.ForceRefresh));
        else
            await ExecuteScanAsync(taskId, payload.LibraryId!.Value, new(payload.FullScan, payload.AutoSync, payload.ForceRefresh));
    }

    private async Task RecoverInterruptedScansAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync();
        var recovered = new List<long>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT Id FROM Tasks WHERE TaskType='Scan' AND Status IN ('Preparing','Running')";
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) recovered.Add(reader.GetInt64(0));
        }
        await ExecuteAsync(connection, null, """
            UPDATE Tasks
               SET Status='Retrying',Stage='Retrying',RetryCount=RetryCount+1,
                   ErrorMessage='上次扫描异常中断，已恢复到可重试队列。',UpdatedAt=$at
             WHERE TaskType='Scan' AND Status IN ('Preparing','Running')
            """, ("$at", Now()));
        foreach (long id in recovered)
            await LogAsync(connection, null, id, "Warning", "上次扫描异常中断，任务已恢复到可重试队列。");
    }

    private async Task<long?> ClaimScanAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Tasks
               SET Status='Preparing',Stage='Preparing',StartedAt=COALESCE(StartedAt,$at),
                   UpdatedAt=$at,CancellationRequested=0
             WHERE Id=(
                SELECT Id FROM Tasks
                 WHERE TaskType='Scan' AND Status IN ('Pending','Retrying')
                 ORDER BY Id
                 LIMIT 1
             )
             RETURNING Id
            """;
        command.Parameters.AddWithValueSafe("$at", Now());
        object? result = await command.ExecuteScalarAsync(token);
        return result is null or DBNull ? null : Convert.ToInt64(result);
    }

    private async Task<bool> ClaimSpecificScanAsync(long taskId, CancellationToken token)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Tasks
               SET Status='Preparing',Stage='Preparing',StartedAt=COALESCE(StartedAt,$at),
                   UpdatedAt=$at,CancellationRequested=0
             WHERE Id=$id AND TaskType='Scan' AND Status IN ('Pending','Retrying')
             RETURNING Id
            """;
        command.Parameters.AddWithValueSafe("$at", Now());
        command.Parameters.AddWithValueSafe("$id", taskId);
        object? result = await command.ExecuteScalarAsync(token);
        return result is not null and not DBNull;
    }

    private async Task<ScanTaskPayload> ReadScanTaskPayloadAsync(long taskId, CancellationToken token)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PayloadJson FROM Tasks WHERE Id=$id AND TaskType='Scan'";
        command.Parameters.AddWithValueSafe("$id", taskId);
        string payload = Convert.ToString(await command.ExecuteScalarAsync(token)) ?? "{}";
        using JsonDocument json = JsonDocument.Parse(payload);
        bool allLibraries = json.RootElement.TryGetProperty("AllLibraries", out JsonElement all) && all.GetBoolean();
        long? libraryId = json.RootElement.TryGetProperty("LibraryId", out JsonElement lib) && lib.TryGetInt64(out long parsedId) ? parsedId : null;
        if (!allLibraries && !libraryId.HasValue)
            throw new InvalidOperationException("扫描任务缺少媒体库标识。");
        bool fullScan = json.RootElement.TryGetProperty("FullScan", out JsonElement full) && full.GetBoolean();
        bool autoSync = !json.RootElement.TryGetProperty("AutoSync", out JsonElement sync) || sync.GetBoolean();
        bool forceRefresh = json.RootElement.TryGetProperty("ForceRefresh", out JsonElement force) && force.GetBoolean();
        return new(libraryId, allLibraries, fullScan, autoSync, forceRefresh);
    }

    private async Task<(Dictionary<string, long> Candidates, List<string> FolderErrors, bool SkippedOffline)> DiscoverLibraryCandidatesAsync(
        SqliteConnection connection,
        long taskId,
        long libraryId,
        LibrarySourceType sourceType,
        IReadOnlyList<ScanFolder> folders,
        long minimumFileSizeBytes,
        ScanControl control,
        PerformanceStageAggregation scanMetrics)
    {
        var rawCandidates = new Dictionary<string, (long Length, long LastWriteTicks)>(PathComparer);
        var folderErrors = new List<string>();
        if (sourceType == LibrarySourceType.RemoteMount) {
            foreach (ScanFolder folder in folders) {
                string? availabilityError = ProbeDirectory(folder.Path);
                if (availabilityError is not null) folderErrors.Add(availabilityError);
            }
            if (folderErrors.Count > 0) {
                await SetLibraryAvailabilityAsync(connection, libraryId, LibraryAvailabilityStatus.Offline, string.Join("；", folderErrors));
                return (new Dictionary<string, long>(PathComparer), folderErrors, true);
            }
        }
        foreach (ScanFolder folder in folders) {
            using (scanMetrics.Measure("CONTROL_WAIT")) await WaitIfPausedAsync(connection, taskId, control);
            control.Cancellation.Token.ThrowIfCancellationRequested();
            bool directoryExists;
            using (scanMetrics.Measure("DIRECTORY_ENUM"))
                directoryExists = Directory.Exists(folder.Path);
            if (!directoryExists) {
                string error = $"来源文件夹不存在：{folder.Path}";
                folderErrors.Add(error);
                await LogAsync(connection, null, taskId, "Warning", error);
                continue;
            }
            try {
                var options = new EnumerationOptions {
                    RecurseSubdirectories = folder.IncludeSubfolders,
                    IgnoreInaccessible = sourceType != LibrarySourceType.RemoteMount,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = FileAttributes.System
                };
                var enumerable = new FileSystemEnumerable<(string FullPath, long Length, long LastWriteTicks)>(
                    folder.Path,
                    (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.UtcTicks),
                    options) {
                    ShouldRecursePredicate = (ref FileSystemEntry entry) => {
                        ReadOnlySpan<char> name = entry.FileName;
                        return !name.Equals("@eaDir", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("#recycle", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals(".Trash", StringComparison.OrdinalIgnoreCase)
                            && !name.StartsWith(".Trash-", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals(".lmm-cache", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals(".lmm-temp", StringComparison.OrdinalIgnoreCase)
                            && !name.StartsWith(".lmm-delete", StringComparison.OrdinalIgnoreCase);
                    },
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                        !entry.IsDirectory && entry.Length >= minimumFileSizeBytes,
                };
                using (scanMetrics.Measure("FILE_DISCOVERY"))
                    foreach ((string file, long length, long lastWriteTicks) in enumerable) {
                        bool accepted;
                        using (scanMetrics.Measure("FILE_FILTER"))
                            accepted = MediaFileExtensions.IsLibraryVideoFile(file)
                                && !IsExcluded(folder.Path, file, folder.ExcludePatterns);
                        if (accepted) rawCandidates[Path.GetFullPath(file)] = (length, lastWriteTicks);
                    }
            } catch (Exception error) {
                string message = $"扫描来源失败：{folder.Path}；{error.Message}";
                folderErrors.Add(message);
                await LogAsync(connection, null, taskId, "Error", message);
            }
        }
        var candidates = new Dictionary<string, long>(rawCandidates.Count, PathComparer);
        // Import oldest files first so newest files acquire higher Id / ImportedAt and
        // land on page 1 of the Movie Wall, where Sync & AutoScreenshot also start.
        foreach (var entry in rawCandidates.OrderBy(item => item.Value.LastWriteTicks).ThenBy(item => item.Key, PathComparer))
            candidates[entry.Key] = entry.Value.Length;
        if (folderErrors.Count > 0) {
            await SetLibraryAvailabilityAsync(connection, libraryId, LibraryAvailabilityStatus.Offline, string.Join("；", folderErrors));
            if (sourceType == LibrarySourceType.RemoteMount)
                return (candidates, folderErrors, true);
        } else {
            await SetLibraryAvailabilityAsync(connection, libraryId, LibraryAvailabilityStatus.Online, null);
        }
        return (candidates, folderErrors, false);
    }

    private sealed record EnabledLibraryScanMeta(
        long Id,
        string Name,
        LibraryType LibraryType,
        LibrarySourceType SourceType,
        IReadOnlyList<ScanFolder> Folders,
        Dictionary<string, long> Candidates,
        List<string> FolderErrors,
        bool AutoSync,
        MediaLibraryStorageType StorageType = MediaLibraryStorageType.Local);

    private async Task ExecuteScanAllAsync(long taskId, ScanLibraryCommand input)
    {
        if (!scanControls.TryGetValue(taskId, out ScanControl? control)) return;
        using IDisposable? performanceOperation = PerformanceDiagnosticsRuntime.Service?.PushOperation($"scan-all-task-{taskId}");
        using IDisposable scanTotal = PerformanceDiagnosticsRuntime.BeginSpan("Scan", "LibraryScanAll", "SCAN_TOTAL", null,
            new Dictionary<string, object?> { ["taskId"] = taskId, ["allLibraries"] = true });
        using PerformanceStageAggregation scanMetrics = PerformanceDiagnosticsRuntime.BeginAggregation("Scan", "LibraryScanAll");
        bool lockAcquired = false;
        int completed = 0;
        int totalCandidates = 0;
        try {
            await scanLock.WaitAsync(control.Cancellation.Token);
            lockAcquired = true;
            await using var connection = await OpenAsync();
            await ExecuteAsync(connection, null,
                "UPDATE Tasks SET Status='Running',Stage='发现媒体库文件…',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id",
                ("$at", Now()), ("$id", taskId));
            await LogAsync(connection, null, taskId, "Info", input.FullScan ? "开始全部媒体库全量扫描。" : "开始全部媒体库增量扫描。");

            bool hasIsFolder = await HasColumnAsync(connection, "Libraries", "IsFolder");
            bool hasIsReadOnlySidecar = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar");
            bool hasStorageColumn = await HasColumnAsync(connection, "Libraries", "StorageType");
            string storageExpr = hasStorageColumn ? "COALESCE(StorageType,'local')" : "'local'";
            var rawLibraries = new List<(long Id, string Name, LibraryType LibraryType, LibrarySourceType SourceType, MediaLibraryStorageType StorageType)>();
            await using (var libCmd = connection.CreateCommand()) {
                string folderExpr = hasIsFolder ? "COALESCE(IsFolder,0)" : "0";
                string readOnlyExpr = hasIsReadOnlySidecar ? "COALESCE(IsReadOnlySidecar,0)" : "0";
                libCmd.CommandText = $"SELECT Id,Name,LibraryType,{folderExpr},{readOnlyExpr},SourceType,{storageExpr} FROM Libraries WHERE IsEnabled=1 ORDER BY SortOrder,Id";
                await using var libReader = await libCmd.ExecuteReaderAsync(control.Cancellation.Token);
                while (await libReader.ReadAsync(control.Cancellation.Token)) {
                    LibraryType libType = MediaLibraryType.ResolveEffectiveType(
                        libReader.GetString(2),
                        libReader.GetInt64(3) == 1,
                        libReader.GetInt64(4) == 1);
                    LibrarySourceType srcType = MediaLibrarySourceType.Parse(libReader.GetString(5));
                    rawLibraries.Add((libReader.GetInt64(0), libReader.GetString(1), libType, srcType,
                        CloudLibraryPolicy.ParseStorageType(libReader.GetString(6))));
                }
            }
            if (rawLibraries.Count == 0) throw new InvalidOperationException("当前没有已启用的媒体库。");

            bool autoSyncEnabled = metadataSettings is null || (await metadataSettings.ReadMetaTubeAsync()).AutoExecute;
            FfmpegPluginSettingsDto? ffmpeg = ffmpegSettings is not null
                ? await ffmpegSettings.ReadAsync(control.Cancellation.Token)
                : null;
            bool autoScreenshotEnabled = ffmpeg is { Enabled: true, AutoScreenshotAfterLocalImport: true };
            bool skipExistingScreenshots = ffmpeg?.SkipWhenScreenshotsExist ?? true;
            long minimumFileSizeBytes = await ReadMinimumFileSizeBytesAsync(connection);

            var activeLibraries = new List<EnabledLibraryScanMeta>();
            var allFolderErrors = new List<string>();
            int offlineLibraries = 0;
            int cloudAdded = 0;
            int rateLimitedLibraries = 0;
            foreach ((long libId, string libName, LibraryType libType, LibrarySourceType srcType, MediaLibraryStorageType storageType) in rawLibraries) {
                control.Cancellation.Token.ThrowIfCancellationRequested();
                if (storageType == MediaLibraryStorageType.RemoteCloud && cloudScan is not null) {
                    try {
                        bool cloudAutoSync = libType == LibraryType.Standard && input.AutoSync && autoSyncEnabled;
                        // Cloud scans always walk the remote tree; an
                        // incremental trigger must still reconcile deletions,
                        // otherwise a file removed on the cloud never disappears.
                        CloudScanImportResult cloudResult = await cloudScan.ImportAsync(libId,
                            input.ForceRefresh,
                            control.Cancellation.Token, reconcileMissing: true, autoSync: cloudAutoSync);
                        cloudAdded += cloudResult.Added;
                        await LogAsync(connection, null, taskId, "Info",
                            $"媒体库「{libName}」远程云扫描完成：{cloudResult.Message}");
                        if (!string.IsNullOrWhiteSpace(cloudResult.MissingSkippedReason))
                            await LogAsync(connection, null, taskId, "Warning",
                                $"缺失对账已跳过：{cloudResult.MissingSkippedReason}");
                    } catch (OperationCanceledException) when (control.Cancellation.IsCancellationRequested) {
                        throw;
                    } catch (RemoteRateLimitException error) {
                        rateLimitedLibraries++;
                        await LogAsync(connection, null, taskId, "Warning",
                            $"媒体库「{libName}」远程网盘限流/拒绝访问，已暂停本次云扫描：{error.Message}");
                    } catch (Exception error) {
                        await LogAsync(connection, null, taskId, "Warning",
                            $"媒体库「{libName}」远程云扫描失败：{error.Message}");
                    }
                    continue;
                }
                IReadOnlyList<ScanFolder> folders = await ReadScanFoldersAsync(connection, libId);
                if (folders.Count == 0) {
                    string warn = $"媒体库「{libName}」没有启用的来源文件夹，已跳过。";
                    allFolderErrors.Add(warn);
                    await LogAsync(connection, null, taskId, "Warning", warn);
                    continue;
                }
                (Dictionary<string, long> libCandidates, List<string> libErrors, bool skippedOffline) =
                    await DiscoverLibraryCandidatesAsync(connection, taskId, libId, srcType, folders, minimumFileSizeBytes, control, scanMetrics);
                if (skippedOffline) {
                    offlineLibraries++;
                    await LogAsync(connection, null, taskId, "Warning", $"远程媒体库「{libName}」当前不可访问，已跳过，现有影片不会删除。");
                    continue;
                }
                allFolderErrors.AddRange(libErrors);
                bool autoSync = libType == LibraryType.Standard && input.AutoSync && autoSyncEnabled;
                activeLibraries.Add(new(libId, libName, libType, srcType, folders, libCandidates, libErrors, autoSync, storageType));
                totalCandidates += libCandidates.Count;
            }

            totalCandidates += cloudAdded;
            completed += cloudAdded;
            await ExecuteAsync(connection, null, "UPDATE Tasks SET TotalItems=$total,CompletedItems=$completed WHERE Id=$id",
                ("$total", totalCandidates), ("$completed", completed), ("$id", taskId));

            var allCandidatePaths = activeLibraries.SelectMany(lib => lib.Candidates.Keys).ToList();
            Dictionary<string, ExistingMediaFile[]> existingMediaFilesByPath;
            using (scanMetrics.Measure("DB_LOOKUP"))
                existingMediaFilesByPath = await LoadExistingMediaFilesForScanAsync(connection, allCandidatePaths, control.Cancellation.Token);
            var discoveredNormalizedPaths = new HashSet<string>(allCandidatePaths.Select(NormalizePath), PathComparer);

            bool anyStandardNeedsFingerprint = activeLibraries.Any(lib =>
                lib.LibraryType != LibraryType.Folder
                && lib.Candidates.Any(entry => !IsUnchangedExistingFile(entry.Key, NormalizePath(entry.Key), entry.Value, lib.Id, existingMediaFilesByPath)));
            Dictionary<string, List<long>> normalizedCodeIndex = anyStandardNeedsFingerprint
                ? await LoadMovieCodeIndexAsync(connection)
                : new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);

            int imported = 0, skipped = 0, restored = 0, failed = 0;
            var failureSamples = new List<string>(3);
            int lastProgressUpdate = 0;
            long lastProgressUpdateAt = Stopwatch.GetTimestamp();
            const int scanChunkSize = 16;
            int maxFingerprintConcurrency = OperatingSystem.IsWindows() ? 3 : 2;

            for (int libIndex = 0; libIndex < activeLibraries.Count; libIndex++) {
                EnabledLibraryScanMeta lib = activeLibraries[libIndex];
                string stageLabel = $"扫描中：{lib.Name} ({libIndex + 1}/{activeLibraries.Count})";
                await ExecuteAsync(connection, null, "UPDATE Tasks SET Stage=$stage,UpdatedAt=$at WHERE Id=$id",
                    ("$stage", stageLabel), ("$at", Now()), ("$id", taskId));
                await LogAsync(connection, null, taskId, "Info", $"开始扫描媒体库「{lib.Name}」（{lib.Candidates.Count} 个文件，类型：{lib.LibraryType}）。");

                foreach (KeyValuePair<string, long>[] chunk in lib.Candidates.Chunk(scanChunkSize)) {
                    using (scanMetrics.Measure("CONTROL_WAIT")) await WaitIfPausedAsync(connection, taskId, control);
                    control.Cancellation.Token.ThrowIfCancellationRequested();

                    var chunkNeedingFingerprint = new List<(string Path, long Length)>();
                    foreach ((string candidatePath, long candidateLength) in chunk) {
                        if (!IsUnchangedExistingFile(candidatePath, NormalizePath(candidatePath), candidateLength, lib.Id, existingMediaFilesByPath))
                            chunkNeedingFingerprint.Add((candidatePath, candidateLength));
                    }
                    var precomputedFingerprints = new ConcurrentDictionary<string, string>(PathComparer);
                    if (!CloudLibraryPolicy.IsCloud(lib.StorageType) && chunkNeedingFingerprint.Count >= 2) {
                        using (scanMetrics.Measure("MEDIA_PROBE")) {
                            await Parallel.ForEachAsync(chunkNeedingFingerprint,
                                new ParallelOptions { MaxDegreeOfParallelism = maxFingerprintConcurrency, CancellationToken = control.Cancellation.Token },
                                async (entry, fpToken) => {
                                    try {
                                        string normalized = NormalizePath(entry.Path);
                                        if (existingMediaFilesByPath.TryGetValue(normalized, out ExistingMediaFile[]? rows)
                                            && rows.Length > 0
                                            && !string.IsNullOrWhiteSpace(rows[0].FileHash)
                                            && rows[0].FileHash!.StartsWith("sample-v1:", StringComparison.OrdinalIgnoreCase)
                                            && rows[0].FileSize == entry.Length) {
                                            precomputedFingerprints[entry.Path] = rows[0].FileHash!;
                                            return;
                                        }
                                        precomputedFingerprints[entry.Path] = await ComputeMediaFingerprintAsync(entry.Path, entry.Length, fpToken);
                                    } catch (OperationCanceledException) when (fpToken.IsCancellationRequested) { throw; }
                                    catch { }
                                });
                        }
                    }

                    foreach ((string path, long fileLength) in chunk) {
                        using (scanMetrics.Measure("CONTROL_WAIT")) await WaitIfPausedAsync(connection, taskId, control);
                        control.Cancellation.Token.ThrowIfCancellationRequested();
                        try {
                            string? folderRelativePath = lib.LibraryType == LibraryType.Folder
                                ? lib.Folders.Where(folder => IsWithinRoot(path, folder.Path))
                                    .OrderByDescending(folder => folder.Path.Length)
                                    .Select(folder => Path.GetRelativePath(folder.Path, path).Replace(Path.DirectorySeparatorChar, '/'))
                                    .FirstOrDefault()
                                : null;
                            precomputedFingerprints.TryGetValue(path, out string? precomputedFingerprint);
                            ImportOutcome outcome;
                            using (scanMetrics.Measure("MOVIE_IDENTIFICATION"))
                                outcome = await ImportFileAsync(connection, taskId, lib.Id, path, fileLength, precomputedFingerprint, folderRelativePath, lib.AutoSync, autoScreenshotEnabled && !CloudLibraryPolicy.IsCloud(lib.StorageType), lib.LibraryType, lib.SourceType, scanMetrics, normalizedCodeIndex, existingMediaFilesByPath, discoveredNormalizedPaths, control.Cancellation.Token, skipExistingScreenshots, CloudLibraryPolicy.IsCloud(lib.StorageType));
                            imported += outcome.Imported ? 1 : 0;
                            skipped += outcome.Imported ? 0 : 1;
                            restored += outcome.RatingRestored ? 1 : 0;
                        } catch (OperationCanceledException) when (control.Cancellation.IsCancellationRequested) {
                            throw;
                        } catch (Exception error) {
                            failed++;
                            string displayError = error is SqliteException sqlite && sqlite.SqliteErrorCode == 19
                                && error.Message.Contains("MediaFiles.MovieId, MediaFiles.NormalizedPath", StringComparison.OrdinalIgnoreCase)
                                ? "同目录存在仅大小写不同的同名文件，请删除多余副本或将其中一个改名后重新扫描。"
                                : error.Message;
                            string safePath = SafePathForLog(path);
                            string errorDetail = $"{error.GetType().Name}: {displayError}";
                            if (failureSamples.Count < 3)
                                failureSamples.Add($"{safePath}：{errorDetail}");
                            await LogAsync(connection, null, taskId, "Error", $"导入失败：{safePath}；{errorDetail}");
                        }
                        completed++;
                        double progress = totalCandidates == 0 ? 100 : completed * 100d / totalCandidates;
                        bool foregroundActive = SqlitePriority.ForegroundActive;
                        int progressBatchSize = foregroundActive ? ForegroundProgressUpdateBatchSize : ProgressUpdateBatchSize;
                        TimeSpan progressInterval = foregroundActive ? ForegroundProgressUpdateInterval : ProgressUpdateInterval;
                        if (completed == totalCandidates || completed - lastProgressUpdate >= progressBatchSize
                            || Stopwatch.GetElapsedTime(lastProgressUpdateAt) >= progressInterval) {
                            using (scanMetrics.Measure("PROGRESS_UPDATE")) {
                                progressUpdate?.Invoke();
                                await ExecuteAsync(connection, null,
                                    "UPDATE Tasks SET Progress=$progress,CompletedItems=$completed,UpdatedAt=$at WHERE Id=$id",
                                    control.Cancellation.Token,
                                    ("$progress", progress), ("$completed", completed), ("$at", Now()), ("$id", taskId));
                            }
                            lastProgressUpdate = completed;
                            lastProgressUpdateAt = Stopwatch.GetTimestamp();
                        }
                    }
                }
            }

            // Refresh missing states AFTER all online libraries finish discovery/relink so files
            // moved across libraries relink to the destination library before source missing check.
            int missing = 0;
            using (scanMetrics.Measure("POST_PROCESSING")) {
                foreach (EnabledLibraryScanMeta lib in activeLibraries) {
                    control.Cancellation.Token.ThrowIfCancellationRequested();
                    if (lib.FolderErrors.Count == 0)
                        missing += await RefreshMissingStatesAsync(connection, lib.Id, lib.Candidates.Keys, scanMetrics);
                }
                long[] subtitleLibIds = activeLibraries
                    .Where(lib => lib.LibraryType != LibraryType.Imported)
                    .Select(lib => lib.Id)
                    .ToArray();
                if (subtitleService is not null && subtitleLibIds.Length > 0) {
                    await RunSubtitleAutoManageAsync(
                        connection,
                        taskId,
                        subtitleLibIds,
                        control.Cancellation.Token);
                }
                if (onImportedLibraryScanCompleted is not null) {
                    HashSet<long> autoSidecarIds = await LibraryAutoSidecarStore.ReadEnabledIdsAsync(connection, null, control.Cancellation.Token);
                    foreach (EnabledLibraryScanMeta sidecarLib in activeLibraries.Where(lib =>
                        lib.LibraryType == LibraryType.Imported
                        || (lib.LibraryType == LibraryType.Standard && !CloudLibraryPolicy.IsCloud(lib.StorageType) && autoSidecarIds.Contains(lib.Id)))) {
                        try {
                            SidecarImportLaunchResult? launched = await onImportedLibraryScanCompleted(sidecarLib.Id, control.Cancellation.Token);
                            if (launched is not null) {
                                string kindLabel = sidecarLib.LibraryType == LibraryType.Imported ? "只读资料库" : "标准媒体库";
                                await LogAsync(connection, null, taskId, "Info", $"{kindLabel}「{sidecarLib.Name}」扫描完成，已自动排队本地 NFO 与图片导入（任务 #{launched.TaskId}，共 {launched.TotalItems} 项）。");
                            }
                        } catch (OperationCanceledException) when (control.Cancellation.IsCancellationRequested) {
                            throw;
                        } catch (Exception error) {
                            string kindLabel = sidecarLib.LibraryType == LibraryType.Imported ? "只读资料库" : "标准媒体库";
                            await LogAsync(connection, null, taskId, "Warning", $"{kindLabel}「{sidecarLib.Name}」自动导入本地 NFO/图片排队跳过：{error.Message}");
                        }
                    }
                }
            }

            control.Cancellation.Token.ThrowIfCancellationRequested();
            string finished = Now();
            string result = JsonSerializer.Serialize(new {
                AllLibraries = true,
                ScannedLibraries = activeLibraries.Count,
                OfflineLibraries = offlineLibraries,
                Imported = imported,
                Skipped = skipped,
                Failed = failed,
                RatingRestored = restored,
                Missing = missing,
                FolderErrors = allFolderErrors.Count,
                RateLimitedLibraries = rateLimitedLibraries,
            });
            string status = failed > 0 || allFolderErrors.Count > 0 ? "Failed" : "Completed";
            string? errorMessage = status == "Failed"
                ? (allFolderErrors.Count > 0
                    ? $"{failed + allFolderErrors.Count} 项失败（{allFolderErrors[0]}）；其余项目已安全完成。"
                    : failureSamples.Count > 0
                        ? $"{failed} 项导入失败（{failureSamples[0]}）；其余项目已安全完成。"
                        : $"{failed + allFolderErrors.Count} 项失败；其余项目已安全完成。")
                : null;
            await SqliteBusyRetry.ExecuteAsync(async ct => {
                await using var finalTx = await connection.BeginTransactionAsync(ct);
                foreach (EnabledLibraryScanMeta lib in activeLibraries)
                    foreach (ScanFolder folder in lib.Folders)
                        await ExecuteAsync(connection, finalTx, "UPDATE LibraryFolders SET LastScannedAt=$at,UpdatedAt=$at WHERE Id=$id",
                            ("$at", finished), ("$id", folder.Id));
                await ExecuteAsync(connection, finalTx, """
                    UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,CompletedItems=$completed,ResultJson=$result,
                                     ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id
                    """, ("$status", status), ("$completed", completed), ("$result", result),
                    ("$error", errorMessage), ("$at", finished), ("$id", taskId));
                await finalTx.CommitAsync(ct);
            }, CancellationToken.None, maxAttempts: 4);
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            await LogAsync(connection, null, taskId, status == "Completed" ? "Info" : "Warning",
                $"全部媒体库扫描结束：扫描 {activeLibraries.Count} 个库（离线跳过 {offlineLibraries}），新增 {imported}，跳过 {skipped}，失败 {failed}，恢复评分 {restored}，缺失 {missing}。");
        } catch (OperationCanceledException) {
            try {
                await using var connection = await OpenAsync();
                double progress = totalCandidates == 0 ? 0 : completed * 100d / totalCandidates;
                await ExecuteAsync(connection, null, "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',Progress=$progress,CompletedItems=$completed,CompletedAt=COALESCE(CompletedAt,$at),UpdatedAt=$at WHERE Id=$id",
                    ("$progress", progress), ("$completed", completed), ("$at", Now()), ("$id", taskId));
            } catch (Exception persistenceError) { Console.Error.WriteLine($"Could not persist cancellation for task {taskId}: {persistenceError}"); }
        } catch (Exception error) {
            try {
                await using var connection = await OpenAsync();
                await ExecuteAsync(connection, null, "UPDATE Tasks SET Status='Failed',Stage='Failed',Progress=$progress,CompletedItems=$completed,ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                    ("$progress", totalCandidates == 0 ? 0 : completed * 100d / totalCandidates), ("$completed", completed), ("$error", error.Message), ("$at", Now()), ("$id", taskId));
                await LogAsync(connection, null, taskId, "Error", error.Message);
            } catch (Exception persistenceError) {
                Console.Error.WriteLine($"Scan-all task {taskId} failed and could not persist its error: {persistenceError}");
            }
        } finally {
            TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
            if (lockAcquired) scanLock.Release();
            scanControls.TryRemove(taskId, out _);
            control.Cancellation.Dispose();
        }
    }

    private async Task ExecuteScanAsync(long taskId, long libraryId, ScanLibraryCommand input)
    {
        if (!scanControls.TryGetValue(taskId, out ScanControl? control)) return;
        using IDisposable? performanceOperation = PerformanceDiagnosticsRuntime.Service?.PushOperation($"scan-task-{taskId}");
        using IDisposable scanTotal = PerformanceDiagnosticsRuntime.BeginSpan("Scan", "LibraryScan", "SCAN_TOTAL", null,
            new Dictionary<string, object?> { ["taskId"] = taskId, ["libraryId"] = libraryId, ["directoryConcurrency"] = 1, ["fileConcurrency"] = 1, ["probeConcurrency"] = 1, ["dbConcurrency"] = 1 });
        using PerformanceStageAggregation scanMetrics = PerformanceDiagnosticsRuntime.BeginAggregation("Scan", "LibraryScan");
        bool lockAcquired = false;
        int completed = 0;
        int totalCandidates = 0;
        try {
            await scanLock.WaitAsync(control.Cancellation.Token);
            lockAcquired = true;
            await using var connection = await OpenAsync();
            await ExecuteAsync(connection, null,
                "UPDATE Tasks SET Status='Running',Stage='Running',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id", ("$at", Now()), ("$id", taskId));
            await LogAsync(connection, null, taskId, "Info", input.FullScan ? "开始全量扫描。" : "开始增量扫描。");

            bool isFolder = await HasColumnAsync(connection, "Libraries", "IsFolder")
                && await ScalarLongAsync(connection, null, "SELECT COALESCE(IsFolder,0) FROM Libraries WHERE Id=$id", ("$id", libraryId)) == 1;
            bool isReadOnlySidecar = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar")
                && await ScalarLongAsync(connection, null, "SELECT COALESCE(IsReadOnlySidecar,0) FROM Libraries WHERE Id=$id", ("$id", libraryId)) == 1;
            LibraryType libraryType = MediaLibraryType.ResolveEffectiveType(
                await ScalarTextAsync(connection, null, "SELECT LibraryType FROM Libraries WHERE Id=$id", ("$id", libraryId)),
                isFolder,
                isReadOnlySidecar);
            LibrarySourceType sourceType = MediaLibrarySourceType.Parse(await ScalarTextAsync(connection, null,
                "SELECT SourceType FROM Libraries WHERE Id=$id", ("$id", libraryId)));
            bool hasStorageColumnForScan = await HasColumnAsync(connection, "Libraries", "StorageType");
            MediaLibraryStorageType storageType = hasStorageColumnForScan
                ? CloudLibraryPolicy.ParseStorageType(await ScalarTextAsync(connection, null, "SELECT COALESCE(StorageType,'local') FROM Libraries WHERE Id=$id", ("$id", libraryId)))
                : MediaLibraryStorageType.Local;
            bool cloudLibrary = CloudLibraryPolicy.IsCloud(storageType);
            bool autoSyncEnabled = metadataSettings is null || (await metadataSettings.ReadMetaTubeAsync()).AutoExecute;
            bool autoSync = libraryType == LibraryType.Standard && input.AutoSync && autoSyncEnabled;
            if (storageType == MediaLibraryStorageType.RemoteCloud && cloudScan is not null) {
                try {
                    CloudScanImportResult cloudResult = await cloudScan.ImportAsync(libraryId,
                        input.ForceRefresh,
                        control.Cancellation.Token, reconcileMissing: true, autoSync: autoSync);
                    await ExecuteAsync(connection, null,
                        "UPDATE Tasks SET Status='Completed',Stage='Completed',Progress=100,CompletedItems=1,ResultSummary=$summary,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                        ("$summary", cloudResult.Message), ("$at", Now()), ("$id", taskId));
                    await LogAsync(connection, null, taskId, "Info", cloudResult.Message);
                    if (!string.IsNullOrWhiteSpace(cloudResult.MissingSkippedReason))
                        await LogAsync(connection, null, taskId, "Warning", $"缺失对账已跳过：{cloudResult.MissingSkippedReason}");
                    return;
                } catch (RemoteRateLimitException error) {
                    await ExecuteAsync(connection, null,
                        "UPDATE Tasks SET Status='Paused',Stage='Paused',ResultSummary=$reason,ErrorMessage=$reason,UpdatedAt=$at WHERE Id=$id",
                        ("$reason", error.Message), ("$at", Now()), ("$id", taskId));
                    await LogAsync(connection, null, taskId, "Warning", error.Message);
                    return;
                }
            }
            FfmpegPluginSettingsDto? ffmpeg = ffmpegSettings is not null
                ? await ffmpegSettings.ReadAsync(control.Cancellation.Token)
                : null;
            bool autoScreenshotAfterLocalImport = !cloudLibrary && ffmpeg is { Enabled: true, AutoScreenshotAfterLocalImport: true };
            bool skipExistingScreenshots = ffmpeg?.SkipWhenScreenshotsExist ?? true;
            await LogAsync(connection, null, taskId, "Info", $"媒体库类型：{libraryType}；来源类型：{sourceType}；元数据自动同步：{autoSync}。");

            IReadOnlyList<ScanFolder> folders;
            using (scanMetrics.Measure("MEDIA_ROOT_ENUM"))
                folders = await ReadScanFoldersAsync(connection, libraryId);
            if (folders.Count == 0) throw new InvalidOperationException("媒体库没有启用的来源文件夹。");
            long minimumFileSizeBytes = await ReadMinimumFileSizeBytesAsync(connection);

            (Dictionary<string, long> candidates, List<string> folderErrors, bool skippedOffline) =
                await DiscoverLibraryCandidatesAsync(connection, taskId, libraryId, sourceType, folders, minimumFileSizeBytes, control, scanMetrics);
            if (skippedOffline) {
                await CompleteOfflineScanAsync(connection, taskId, folderErrors);
                return;
            }

            await ExecuteAsync(connection, null, "UPDATE Tasks SET TotalItems=$total WHERE Id=$id",
                ("$total", candidates.Count), ("$id", taskId));
            totalCandidates = candidates.Count;
            Dictionary<string, ExistingMediaFile[]> existingMediaFilesByPath;
            using (scanMetrics.Measure("DB_LOOKUP"))
                existingMediaFilesByPath = await LoadExistingMediaFilesForScanAsync(connection, candidates.Keys, control.Cancellation.Token);
            var discoveredNormalizedPaths = new HashSet<string>(candidates.Keys.Select(NormalizePath), PathComparer);

            // Identify whether any file requires fingerprinting/DB work so unchanged scans skip code-index loading.
            bool anyNeedsFingerprint = false;
            foreach ((string candidatePath, long candidateLength) in candidates) {
                if (!IsUnchangedExistingFile(candidatePath, NormalizePath(candidatePath), candidateLength, libraryId, existingMediaFilesByPath)) {
                    anyNeedsFingerprint = true;
                    break;
                }
            }
            Dictionary<string, List<long>> normalizedCodeIndex = libraryType != LibraryType.Folder && anyNeedsFingerprint
                ? await LoadMovieCodeIndexAsync(connection)
                : new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);

            int imported = 0, skipped = 0, restored = 0, failed = 0;
            var failureSamples = new List<string>(3);
            int lastProgressUpdate = 0;
            long lastProgressUpdateAt = Stopwatch.GetTimestamp();
            const int scanChunkSize = 16;
            int maxFingerprintConcurrency = OperatingSystem.IsWindows() ? 3 : 2;
            foreach (KeyValuePair<string, long>[] chunk in candidates.Chunk(scanChunkSize)) {
                using (scanMetrics.Measure("CONTROL_WAIT")) await WaitIfPausedAsync(connection, taskId, control);
                control.Cancellation.Token.ThrowIfCancellationRequested();

                var chunkNeedingFingerprint = new List<(string Path, long Length)>();
                foreach ((string candidatePath, long candidateLength) in chunk) {
                    if (!IsUnchangedExistingFile(candidatePath, NormalizePath(candidatePath), candidateLength, libraryId, existingMediaFilesByPath))
                        chunkNeedingFingerprint.Add((candidatePath, candidateLength));
                }
                var precomputedFingerprints = new ConcurrentDictionary<string, string>(PathComparer);
                if (!cloudLibrary && chunkNeedingFingerprint.Count >= 2) {
                    using (scanMetrics.Measure("MEDIA_PROBE")) {
                        await Parallel.ForEachAsync(chunkNeedingFingerprint,
                            new ParallelOptions { MaxDegreeOfParallelism = maxFingerprintConcurrency, CancellationToken = control.Cancellation.Token },
                            async (entry, fpToken) => {
                                try {
                                    string normalized = NormalizePath(entry.Path);
                                    if (existingMediaFilesByPath.TryGetValue(normalized, out ExistingMediaFile[]? rows)
                                        && rows.Length > 0
                                        && !string.IsNullOrWhiteSpace(rows[0].FileHash)
                                        && rows[0].FileHash!.StartsWith("sample-v1:", StringComparison.OrdinalIgnoreCase)
                                        && rows[0].FileSize == entry.Length) {
                                        precomputedFingerprints[entry.Path] = rows[0].FileHash!;
                                        return;
                                    }
                                    precomputedFingerprints[entry.Path] = await ComputeMediaFingerprintAsync(entry.Path, entry.Length, fpToken);
                                } catch (OperationCanceledException) when (fpToken.IsCancellationRequested) { throw; }
                                catch { /* Individual file errors will be reported accurately inside ImportFileAsync. */ }
                            });
                    }
                }

                foreach ((string path, long fileLength) in chunk) {
                    using (scanMetrics.Measure("CONTROL_WAIT")) await WaitIfPausedAsync(connection, taskId, control);
                    control.Cancellation.Token.ThrowIfCancellationRequested();
                    try {
                        ImportOutcome outcome;
                        string? folderRelativePath = libraryType == LibraryType.Folder
                                ? folders.Where(folder => IsWithinRoot(path, folder.Path))
                                    .OrderByDescending(folder => folder.Path.Length)
                                    .Select(folder => Path.GetRelativePath(folder.Path, path).Replace(Path.DirectorySeparatorChar, '/'))
                                    .FirstOrDefault()
                                : null;
                        precomputedFingerprints.TryGetValue(path, out string? precomputedFingerprint);
                        using (scanMetrics.Measure("MOVIE_IDENTIFICATION"))
                            outcome = await ImportFileAsync(connection, taskId, libraryId, path, fileLength, precomputedFingerprint, folderRelativePath, autoSync, autoScreenshotAfterLocalImport, libraryType, sourceType, scanMetrics, normalizedCodeIndex, existingMediaFilesByPath, discoveredNormalizedPaths, control.Cancellation.Token, skipExistingScreenshots, cloudLibrary);
                        imported += outcome.Imported ? 1 : 0;
                        skipped += outcome.Imported ? 0 : 1;
                        restored += outcome.RatingRestored ? 1 : 0;
                    } catch (OperationCanceledException) when (control.Cancellation.IsCancellationRequested) {
                        throw;
                    } catch (Exception error) {
                        failed++;
                        string displayError = error is SqliteException sqlite && sqlite.SqliteErrorCode == 19
                            && error.Message.Contains("MediaFiles.MovieId, MediaFiles.NormalizedPath", StringComparison.OrdinalIgnoreCase)
                            ? "同目录存在仅大小写不同的同名文件，请删除多余副本或将其中一个改名后重新扫描。"
                            : error.Message;
                        if (failureSamples.Count < 3)
                            failureSamples.Add($"{Path.GetFileName(path)}：{displayError}");
                        await LogAsync(connection, null, taskId, "Error", $"导入失败：{Path.GetFileName(path)}；{displayError}");
                    }
                    completed++;
                    double progress = candidates.Count == 0 ? 100 : completed * 100d / candidates.Count;
                    // A progress row is a UI hint. During foreground traffic,
                    // coalesce more of these short background writes; the final
                    // result is still persisted at scan completion.
                    bool foregroundActive = SqlitePriority.ForegroundActive;
                    int progressBatchSize = foregroundActive ? ForegroundProgressUpdateBatchSize : ProgressUpdateBatchSize;
                    TimeSpan progressInterval = foregroundActive ? ForegroundProgressUpdateInterval : ProgressUpdateInterval;
                    if (completed == candidates.Count || completed - lastProgressUpdate >= progressBatchSize
                        || Stopwatch.GetElapsedTime(lastProgressUpdateAt) >= progressInterval) {
                        using (scanMetrics.Measure("PROGRESS_UPDATE"))
                        {
                            progressUpdate?.Invoke();
                            await ExecuteAsync(connection, null,
                                "UPDATE Tasks SET Progress=$progress,CompletedItems=$completed,UpdatedAt=$at WHERE Id=$id",
                                control.Cancellation.Token,
                                ("$progress", progress), ("$completed", completed), ("$at", Now()), ("$id", taskId));
                        }
                        lastProgressUpdate = completed;
                        lastProgressUpdateAt = Stopwatch.GetTimestamp();
                    }
                }
            }

            int missing = 0;
            using (scanMetrics.Measure("POST_PROCESSING")) {
                if (folderErrors.Count == 0)
                    missing = await RefreshMissingStatesAsync(connection, libraryId, candidates.Keys, scanMetrics);
                if (subtitleService is not null && libraryType != LibraryType.Imported) {
                    await RunSubtitleAutoManageAsync(connection, taskId, [libraryId], control.Cancellation.Token);
                }
                bool autoSidecarForStandard = libraryType == LibraryType.Standard
                    && !cloudLibrary
                    && await LibraryAutoSidecarStore.IsEnabledAsync(connection, libraryId, null, control.Cancellation.Token);
                if ((libraryType == LibraryType.Imported || autoSidecarForStandard) && (imported > 0 || input.FullScan) && onImportedLibraryScanCompleted is not null) {
                    try {
                        SidecarImportLaunchResult? launched = await onImportedLibraryScanCompleted(libraryId, control.Cancellation.Token);
                        if (launched is not null) {
                            string kindLabel = libraryType == LibraryType.Imported ? "只读资料库" : "标准媒体库";
                            await LogAsync(connection, null, taskId, "Info", $"{kindLabel}扫描完成，已自动排队本地 NFO 与图片导入（任务 #{launched.TaskId}，共 {launched.TotalItems} 项）。");
                        }
                    } catch (OperationCanceledException) when (control.Cancellation.IsCancellationRequested) {
                        throw;
                    } catch (Exception error) {
                        string kindLabel = libraryType == LibraryType.Imported ? "只读资料库" : "标准媒体库";
                        await LogAsync(connection, null, taskId, "Warning", $"自动导入{kindLabel} NFO/图片排队跳过：{error.Message}");
                    }
                }
            }

            control.Cancellation.Token.ThrowIfCancellationRequested();

            string finished = Now();
            string result = JsonSerializer.Serialize(new { Imported = imported, Skipped = skipped, Failed = failed, RatingRestored = restored, Missing = missing, FolderErrors = folderErrors.Count });
            string status = failed > 0 || folderErrors.Count > 0 ? "Failed" : "Completed";
            string? errorMessage = status == "Failed"
                ? (folderErrors.Count > 0
                    ? $"{failed + folderErrors.Count} 项失败（{folderErrors[0]}）；其余项目已安全完成。"
                    : failureSamples.Count > 0
                        ? $"{failed} 项导入失败（{failureSamples[0]}）；其余项目已安全完成。"
                        : $"{failed + folderErrors.Count} 项失败；其余项目已安全完成。")
                : null;
            await SqliteBusyRetry.ExecuteAsync(async ct => {
                await using var finalTx = await connection.BeginTransactionAsync(ct);
                foreach (ScanFolder folder in folders)
                    await ExecuteAsync(connection, finalTx, "UPDATE LibraryFolders SET LastScannedAt=$at,UpdatedAt=$at WHERE Id=$id",
                        ("$at", finished), ("$id", folder.Id));
                await ExecuteAsync(connection, finalTx, """
                    UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,CompletedItems=$completed,ResultJson=$result,
                                     ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id
                    """, ("$status", status), ("$completed", completed), ("$result", result),
                    ("$error", errorMessage), ("$at", finished), ("$id", taskId));
                await finalTx.CommitAsync(ct);
            }, CancellationToken.None, maxAttempts: 4);
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            await LogAsync(connection, null, taskId, status == "Completed" ? "Info" : "Warning",
                $"扫描结束：新增 {imported}，跳过 {skipped}，失败 {failed}，恢复评分 {restored}，缺失 {missing}。");
        } catch (OperationCanceledException) {
            try {
                await using var connection = await OpenAsync();
                double progress = totalCandidates == 0 ? 0 : completed * 100d / totalCandidates;
                await ExecuteAsync(connection, null, "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',Progress=$progress,CompletedItems=$completed,CompletedAt=COALESCE(CompletedAt,$at),UpdatedAt=$at WHERE Id=$id",
                    ("$progress", progress), ("$completed", completed), ("$at", Now()), ("$id", taskId));
            } catch (Exception persistenceError) { Console.Error.WriteLine($"Could not persist cancellation for task {taskId}: {persistenceError}"); }
        } catch (Exception error) {
            try {
                await using var connection = await OpenAsync();
                await ExecuteAsync(connection, null, "UPDATE Tasks SET Status='Failed',Stage='Failed',Progress=$progress,CompletedItems=$completed,ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                    ("$progress", totalCandidates == 0 ? 0 : completed * 100d / totalCandidates), ("$completed", completed), ("$error", error.Message), ("$at", Now()), ("$id", taskId));
                await LogAsync(connection, null, taskId, "Error", error.Message);
            } catch (Exception persistenceError) {
                Console.Error.WriteLine($"Scan task {taskId} failed and could not persist its error: {persistenceError}");
            }
        } finally {
            TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
            if (lockAcquired) scanLock.Release();
            scanControls.TryRemove(taskId, out _);
            control.Cancellation.Dispose();
        }
    }

    private async Task WaitIfPausedAsync(SqliteConnection connection, long taskId, ScanControl control)
    {
        control.Cancellation.Token.ThrowIfCancellationRequested();
        // User controls update the in-process token/flag immediately. Persisted
        // state is still checked for external commands, without opening and
        // configuring another connection for every discovered media file.
        if (!control.Paused && Environment.TickCount64 < control.NextStateCheckAt) return;
        while (true) {
            control.Cancellation.Token.ThrowIfCancellationRequested();
            string? status = await ScalarTextAsync(connection, null, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", taskId));
            if (status == "Cancelled") throw new OperationCanceledException(control.Cancellation.Token);
            if (status != "Paused" && !control.Paused) {
                if (status == "Pending")
                    await ExecuteAsync(connection, null, "UPDATE Tasks SET Status='Running',Stage='Running',UpdatedAt=$at WHERE Id=$id AND Status='Pending'", ("$at", Now()), ("$id", taskId));
                control.NextStateCheckAt = Environment.TickCount64 + 250;
                return;
            }
            await Task.Delay(100, control.Cancellation.Token);
        }
    }

    private static bool IsUnchangedExistingFile(string rawPath, string normalizedPath, long fileLength, long libraryId,
        IReadOnlyDictionary<string, ExistingMediaFile[]> existingMediaFilesByPath)
    {
        if (!existingMediaFilesByPath.TryGetValue(normalizedPath, out ExistingMediaFile[]? rows) || rows.Length != 1)
            return false;
        ExistingMediaFile existing = rows[0];
        return existing.MovieId > 0
            && existing.LibraryId == libraryId
            && string.Equals(existing.ExistsState, "Present", StringComparison.OrdinalIgnoreCase)
            && existing.FileSize == fileLength
            && string.Equals(Path.GetFileName(existing.RawFilePath), Path.GetFileName(rawPath), StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(existing.FileHash)
            && (existing.FileHash.StartsWith("sample-v1:", StringComparison.OrdinalIgnoreCase)
                || existing.FileHash.StartsWith("cloud-v1:", StringComparison.OrdinalIgnoreCase));
    }

    private static string SafePathForLog(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "(空路径)";
        string normalized = path.Replace('\\', '/').Trim();
        int query = normalized.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0) normalized = normalized[..query];
        if (Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) && uri.UserInfo.Length > 0)
            normalized = normalized.Replace(uri.UserInfo + "@", "", StringComparison.Ordinal);
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string tail = parts.Length <= 4 ? normalized : "…/" + string.Join('/', parts[^4..]);
        return tail.Length <= 240 ? tail : "…" + tail[^240..];
    }

    private async Task<ImportOutcome> ImportFileAsync(SqliteConnection connection, long scanTaskId, long libraryId, string path, long fileLength,
        string? precomputedFingerprint, string? folderRelativePath, bool autoSync,
        bool autoScreenshotAfterLocalImport, LibraryType libraryType, LibrarySourceType librarySourceType, PerformanceStageAggregation scanMetrics,
        Dictionary<string, List<long>> normalizedCodeIndex, IReadOnlyDictionary<string, ExistingMediaFile[]> existingMediaFilesByPath,
        HashSet<string> discoveredNormalizedPaths, CancellationToken cancellationToken, bool skipExistingScreenshots = true,
        bool cloudLibrary = false)
    {
        string normalized = NormalizePath(path);
        // Unchanged registered files perform zero DB/disk mutations: skip before acquiring MediaMutationGuard
        // so incremental scans never spawn thousands of .delete-scopes lock files or SQLite reads.
        if (IsUnchangedExistingFile(path, normalized, fileLength, libraryId, existingMediaFilesByPath))
            return new(false, false);

        IDisposable deletePermit;
        try { deletePermit = await MediaMutationGuard.EnterAsync(databasePath, null, [path], cancellationToken); }
        catch (MediaDeletionConflictException) { return new(false, false); }
        using var deletePermitLifetime = deletePermit;
        string fileName = Path.GetFileName(path);
        string fileExtension = Path.GetExtension(path);
        ExistingMediaFile[] existingRows = existingMediaFilesByPath.TryGetValue(normalized, out ExistingMediaFile[]? cachedRows)
            ? cachedRows
            : [];
        ExistingMediaFile? existing = existingRows.FirstOrDefault();
        string? existingFingerprint = existing?.FileHash;
        long existingSize = existing?.FileSize ?? 0;
        string preparedFingerprint;
        if (cloudLibrary)
            preparedFingerprint = $"cloud-v1:{fileLength}";
        else if (!string.IsNullOrWhiteSpace(precomputedFingerprint))
            preparedFingerprint = precomputedFingerprint;
        else
            using (scanMetrics.Measure("MEDIA_PROBE"))
                preparedFingerprint = !string.IsNullOrWhiteSpace(existingFingerprint)
                    && existingFingerprint.StartsWith("sample-v1:", StringComparison.OrdinalIgnoreCase)
                    && existingSize == fileLength
                    ? existingFingerprint
                    : await ComputeMediaFingerprintAsync(path, fileLength, cancellationToken);

        // File probing is finished; yield before taking the per-file write lock.
        // Never wait inside a transaction, where that would retain the lock.
        await SqlitePriority.WaitForBackgroundTurnAsync(cancellationToken);
        Stopwatch transactionStopwatch = Stopwatch.StartNew();
        await using var transaction = await connection.BeginTransactionAsync();
        using var diagnostics = SqliteLockDiagnostics.Begin("Library", nameof(ImportFileAsync), scanTaskId, null, transaction);
        long existingRowId = 0;
        long caseInsensitiveRowId = 0;
        using (scanMetrics.Measure("DB_LOOKUP")) {
            await using SqliteCommand existingLookup = connection.CreateCommand();
            existingLookup.Transaction = (SqliteTransaction)transaction;
            existingLookup.CommandText = "SELECT Id,FilePath,NormalizedPath FROM MediaFiles WHERE NormalizedPath=$path OR FilePath=$rawPath ORDER BY Id";
            existingLookup.Parameters.AddWithValueSafe("$path", normalized);
            existingLookup.Parameters.AddWithValueSafe("$rawPath", path);
            await using SqliteDataReader existingReader = await existingLookup.ExecuteReaderAsync(cancellationToken);
            while (await existingReader.ReadAsync(cancellationToken)) {
                string dbFilePath = existingReader.IsDBNull(1) ? string.Empty : existingReader.GetString(1);
                string dbNormalized = existingReader.IsDBNull(2) ? string.Empty : existingReader.GetString(2);
                string key = !string.IsNullOrWhiteSpace(dbFilePath) ? NormalizePath(dbFilePath) : dbNormalized;
                if (PathComparer.Equals(key, normalized)) {
                    existingRowId = existingReader.GetInt64(0);
                    break;
                }
                if (caseInsensitiveRowId == 0
                    && StringComparer.OrdinalIgnoreCase.Equals(key, normalized)
                    && !discoveredNormalizedPaths.Contains(key)) {
                    caseInsensitiveRowId = existingReader.GetInt64(0);
                }
            }
        }
        bool updatedCaseOnly = false;
        if (existingRowId == 0 && caseInsensitiveRowId > 0) {
            existingRowId = caseInsensitiveRowId;
            updatedCaseOnly = true;
        }
        if (existingRowId > 0) {
            using (scanMetrics.Measure("DB_UPDATE"))
                await ExecuteAsync(connection, transaction,
                    "UPDATE MediaFiles SET LibraryId=$library,FilePath=$path,NormalizedPath=$normalized,FileName=$name,Extension=$extension,FileHash=$hash,FileSize=$size,FolderRelativePath=$relative,ExistsState='Present',LastSeenAt=$at,UpdatedAt=$at WHERE Id=$id",
                    ("$library", libraryId), ("$path", path), ("$normalized", normalized), ("$name", fileName), ("$extension", fileExtension.ToLowerInvariant()), ("$hash", preparedFingerprint), ("$size", Math.Max(0, fileLength)), ("$relative", folderRelativePath), ("$at", Now()), ("$id", existingRowId));
            if (updatedCaseOnly) {
                await LogAsync(connection, transaction, scanTaskId, "Info", $"[Media Identity] 路径大小写已同步更新：{fileName}");
            }
            using (scanMetrics.Measure("SAVE_CHANGES")) await CommitTransactionAsync(transaction, transactionStopwatch, transactionTiming);
            diagnostics?.Complete("commit");
            return new(false, false);
        }

        string fingerprint = preparedFingerprint;
        string baseName = Path.GetFileNameWithoutExtension(path).Trim();
        string title = string.IsNullOrWhiteSpace(baseName) ? fileName : baseName;
        bool isFolderLibrary = libraryType == LibraryType.Folder;
        bool extractsNumber = libraryType is LibraryType.Standard or LibraryType.Imported;
        MovieNumberExtractionResult? extraction = extractsNumber
            ? movieNumberExtractor?.Extract(fileName)
            : null;
        string code = extraction?.NormalizedNumber ?? (movieNumberExtractor is null && libraryType == LibraryType.Standard ? title : string.Empty);
        bool numberAllowsSync = extraction is null || (extraction.Confidence >= (movieNumberExtractor?.MinimumAutoSyncConfidence ?? 1)
            && !string.IsNullOrWhiteSpace(extraction.NormalizedNumber));
        // Folder libraries remain independent when co-existing identical files exist
        // on disk, while a uniquely missing file moved within the same library OR
        // relocated from another library relinks cleanly to preserve tags, actors,
        // screenshots and user state.
        // Never fingerprint-match 0-byte stub files: every 0-byte file yields the
        // exact same sample-v1 hash, which would otherwise merge unrelated codes
        // into Copy/Relink entries under the first imported movie.
        IReadOnlyList<MediaIdentityCandidate> identityCandidates = [];
        if (fileLength > 0)
        {
            if (!isFolderLibrary)
            {
                using (scanMetrics.Measure("DUPLICATE_CHECK")) identityCandidates = await FindIdentityCandidatesAsync(connection, transaction, fingerprint);
            }
            else
            {
                IReadOnlyList<MediaIdentityCandidate> allIdentityCandidates;
                using (scanMetrics.Measure("DUPLICATE_CHECK"))
                    allIdentityCandidates = await FindIdentityCandidatesAsync(connection, transaction, fingerprint);
                MediaIdentityCandidate[] sameLibraryCandidates = allIdentityCandidates
                    .Where(candidate => candidate.LibraryId == libraryId)
                    .ToArray();
                if (sameLibraryCandidates.Length > 0)
                    identityCandidates = sameLibraryCandidates;
                else if (allIdentityCandidates.Count == 1 && !File.Exists(allIdentityCandidates[0].Path))
                    identityCandidates = allIdentityCandidates;
            }
        }
        MediaIdentityCandidate[] missingCandidates;
        using (scanMetrics.Measure("EXISTENCE_CHECK")) missingCandidates = identityCandidates.Where(candidate => !File.Exists(candidate.Path)).ToArray();
        if (!isFolderLibrary && identityCandidates.Count == 0)
        {
            IReadOnlyList<MediaIdentityCandidate> managedMatches;
            using (scanMetrics.Measure("DUPLICATE_CHECK")) managedMatches = await FindManagedFileCandidatesAsync(connection, transaction, fileName);
            if (managedMatches.Count == 1)
            {
                identityCandidates = managedMatches;
                using (scanMetrics.Measure("EXISTENCE_CHECK")) missingCandidates = managedMatches.Where(candidate => !File.Exists(candidate.Path)).ToArray();
            }
        }
        if (identityCandidates.Count == 0 && fileLength >= 10L * 1024 * 1024)
        {
            IReadOnlyList<MediaIdentityCandidate> sizeMatches;
            using (scanMetrics.Measure("DUPLICATE_CHECK")) sizeMatches = await FindUnfingerprintedSizeCandidatesAsync(connection, transaction, fileLength);
            if (sizeMatches.Count == 1 && !File.Exists(sizeMatches[0].Path))
            {
                identityCandidates = sizeMatches;
                missingCandidates = [sizeMatches[0]];
            }
        }
        if (identityCandidates.Count == 1 && missingCandidates.Length == 1) {
            MediaIdentityCandidate match = missingCandidates[0];
            string relinkSourceType = ResolveMediaSourceType(path, librarySourceType);
            string relinkAt = Now();
            string? edition = FilenameSuffixTagService.DetectFileEdition(path, FilenameSuffixTagService.ExtractDedicatedFolderHint(path), isStandardScraped: false, movieCode: code).EditionLabel;
            using (scanMetrics.Measure("DB_UPDATE"))
                await ExecuteAsync(connection, transaction, """
                    UPDATE MediaFiles
                       SET LibraryId=$library,FilePath=$path,NormalizedPath=$normalized,FileName=$name,Extension=$extension,
                           FileSize=$size,FileHash=$hash,PartIndex=$part,Edition=$edition,FolderRelativePath=$relative,SourceType=$source,ExistsState='Present',LastSeenAt=$at,UpdatedAt=$at
                     WHERE Id=$id
                    """, ("$library", libraryId), ("$path", path), ("$normalized", normalized), ("$name", fileName),
                    ("$extension", fileExtension.ToLowerInvariant()), ("$size", Math.Max(0, fileLength)), ("$hash", fingerprint), ("$part", extraction?.PartIndex), ("$edition", edition), ("$relative", folderRelativePath),
                    ("$source", relinkSourceType), ("$at", relinkAt), ("$id", match.Id));
            await FilenameSuffixTagService.ReconcileMovieEditionsAndPrimaryAsync(connection, transaction, match.MovieId, cancellationToken);
            await FilenameSuffixTagService.ApplyForMovieAsync(connection, transaction, match.MovieId, path,
                FilenameSuffixTagService.ExtractDedicatedFolderHint(path), cancellationToken);
            await LogAsync(connection, transaction, scanTaskId, "Info",
                $"[Media Identity] MovieId={match.MovieId}; previous={match.Path}; current={path}; fingerprint={fingerprint}; action=Relink");
            using (scanMetrics.Measure("SAVE_CHANGES")) await CommitTransactionAsync(transaction, transactionStopwatch, transactionTiming);
            diagnostics?.Complete("commit");
            return new(false, false);
        }
        if (!isFolderLibrary && missingCandidates.Length > 1) {
            await LogAsync(connection, transaction, scanTaskId, "Warning",
                $"[Media Identity] 文件指纹匹配到 {missingCandidates.Length} 个缺失记录，未自动合并：{path}");
        }
        long matchedMovieId = !isFolderLibrary && identityCandidates.Count == 1 && missingCandidates.Length == 0
            ? identityCandidates[0].MovieId
            : 0;
        if (!isFolderLibrary && matchedMovieId == 0 && !string.IsNullOrWhiteSpace(code))
        {
            long[] codeMatches;
            using (scanMetrics.Measure("DUPLICATE_CHECK")) codeMatches = FindMoviesByNormalizedCode(normalizedCodeIndex, code);
            if (codeMatches.Length == 1) matchedMovieId = codeMatches[0];
            else if (codeMatches.Length > 1)
                await LogAsync(connection, transaction, scanTaskId, "Warning", $"[Media Identity] 标准番号 {code} 存在多个影片，未自动选择：{path}");
        }
        string at = Now();
        if (matchedMovieId > 0)
        {
            if (extraction is not null)
            {
                string extractionWarnings = extraction.Warnings.Count == 0 ? "无" : string.Join(',', extraction.Warnings.Select(warning => warning == "NoCandidate" ? "未找到可识别番号" : warning));
                await LogAsync(connection, transaction, scanTaskId, numberAllowsSync ? "Info" : "Warning",
                    $"影片番号识别：原始文件名：{extraction.OriginalFileName}；匹配规则：{extraction.MatchedRule ?? "无"}；识别结果：{extraction.DetectedNumber ?? "无"}；标准番号：{extraction.NormalizedNumber ?? "无"}；置信度：{extraction.Confidence:0.00}；分集：{extraction.PartIndex?.ToString() ?? "无"}；提示：{extractionWarnings}");
            }
            string copySourceType = ResolveMediaSourceType(path, librarySourceType);
            long[] missingForMovie;
            using (scanMetrics.Measure("DB_LOOKUP")) missingForMovie = await FindMissingMediaFileIdsAsync(connection, transaction, matchedMovieId);
            string? edition = FilenameSuffixTagService.DetectFileEdition(path, FilenameSuffixTagService.ExtractDedicatedFolderHint(path), isStandardScraped: false, movieCode: code).EditionLabel;
            if (missingForMovie.Length == 1)
            {
                using (scanMetrics.Measure("DB_UPDATE"))
                    await ExecuteAsync(connection, transaction, """
                        UPDATE MediaFiles SET LibraryId=$library,FilePath=$path,NormalizedPath=$normalized,FileName=$name,Extension=$extension,
                            FileSize=$size,FileHash=$hash,PartIndex=$part,Edition=$edition,FolderRelativePath=$relative,SourceType=$source,ExistsState='Present',LastSeenAt=$at,UpdatedAt=$at WHERE Id=$id
                        """, ("$library", libraryId), ("$path", path), ("$normalized", normalized), ("$name", fileName),
                        ("$extension", fileExtension.ToLowerInvariant()), ("$size", Math.Max(0, fileLength)), ("$hash", fingerprint), ("$part", extraction?.PartIndex), ("$edition", edition), ("$relative", folderRelativePath),
                        ("$source", copySourceType), ("$at", at), ("$id", missingForMovie[0]));
                await FilenameSuffixTagService.ReconcileMovieEditionsAndPrimaryAsync(connection, transaction, matchedMovieId, cancellationToken);
                await FilenameSuffixTagService.ApplyForMovieAsync(connection, transaction, matchedMovieId, path,
                    FilenameSuffixTagService.ExtractDedicatedFolderHint(path), cancellationToken);
                await LogAsync(connection, transaction, scanTaskId, "Info", $"[Media Identity] MovieId={matchedMovieId}; current={path}; action=RestoreMissing");
                using (scanMetrics.Measure("SAVE_CHANGES")) await CommitTransactionAsync(transaction, transactionStopwatch, transactionTiming);
                diagnostics?.Complete("commit");
                return new(false, false);
            }
            long conflictingFileId = 0;
            string conflictingFilePath = string.Empty;
            using (scanMetrics.Measure("DB_LOOKUP")) {
                await using SqliteCommand conflictCmd = connection.CreateCommand();
                conflictCmd.Transaction = (SqliteTransaction)transaction;
                conflictCmd.CommandText = "SELECT Id,FilePath FROM MediaFiles WHERE MovieId=$movie AND NormalizedPath=$normalized COLLATE NOCASE ORDER BY Id LIMIT 1";
                conflictCmd.Parameters.AddWithValueSafe("$movie", matchedMovieId);
                conflictCmd.Parameters.AddWithValueSafe("$normalized", normalized);
                await using SqliteDataReader conflictReader = await conflictCmd.ExecuteReaderAsync(cancellationToken);
                if (await conflictReader.ReadAsync(cancellationToken)) {
                    conflictingFileId = conflictReader.GetInt64(0);
                    conflictingFilePath = conflictReader.IsDBNull(1) ? string.Empty : conflictReader.GetString(1);
                }
            }
            if (conflictingFileId > 0) {
                string conflictKey = !string.IsNullOrWhiteSpace(conflictingFilePath) ? NormalizePath(conflictingFilePath) : string.Empty;
                if (!string.IsNullOrWhiteSpace(conflictKey) && discoveredNormalizedPaths.Contains(conflictKey)) {
                    throw new InvalidOperationException($"同目录下存在仅大小写不同的同名文件（已入库：{Path.GetFileName(conflictingFilePath)}，当前：{fileName}）；数据库不支持同一影片在同一目录保存仅大小写不同的两份文件，请删除多余副本或将其中一个改名后重新扫描。");
                }
                using (scanMetrics.Measure("DB_UPDATE"))
                    await ExecuteAsync(connection, transaction, """
                        UPDATE MediaFiles SET LibraryId=$library,FilePath=$path,NormalizedPath=$normalized,FileName=$name,Extension=$extension,
                            FileSize=$size,FileHash=$hash,PartIndex=$part,Edition=$edition,FolderRelativePath=$relative,SourceType=$source,ExistsState='Present',LastSeenAt=$at,UpdatedAt=$at WHERE Id=$id
                        """, ("$library", libraryId), ("$path", path), ("$normalized", normalized), ("$name", fileName),
                        ("$extension", fileExtension.ToLowerInvariant()), ("$size", Math.Max(0, fileLength)), ("$hash", fingerprint), ("$part", extraction?.PartIndex), ("$edition", edition), ("$relative", folderRelativePath),
                        ("$source", copySourceType), ("$at", at), ("$id", conflictingFileId));
                await FilenameSuffixTagService.ReconcileMovieEditionsAndPrimaryAsync(connection, transaction, matchedMovieId, cancellationToken);
                await FilenameSuffixTagService.ApplyForMovieAsync(connection, transaction, matchedMovieId, path,
                    FilenameSuffixTagService.ExtractDedicatedFolderHint(path), cancellationToken);
                await LogAsync(connection, transaction, scanTaskId, "Info", $"[Media Identity] MovieId={matchedMovieId}; current={path}; action=RestoreMissing");
                using (scanMetrics.Measure("SAVE_CHANGES")) await CommitTransactionAsync(transaction, transactionStopwatch, transactionTiming);
                diagnostics?.Complete("commit");
                return new(false, false);
            }
            using (scanMetrics.Measure("DB_INSERT"))
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,FileHash,MediaType,SourceType,IsPrimary,PartIndex,Edition,FolderRelativePath,ExistsState,DurationSeconds,LastSeenAt,CreatedAt,UpdatedAt)
                    VALUES($movie,$library,$path,$normalized,$name,$extension,$size,$hash,'Video',$source,0,$part,$edition,$relative,'Present',0,$at,$at,$at)
                    """, ("$movie", matchedMovieId), ("$library", libraryId), ("$path", path), ("$normalized", normalized),
                    ("$name", fileName), ("$extension", fileExtension.ToLowerInvariant()), ("$size", Math.Max(0, fileLength)),
                    ("$hash", fingerprint), ("$source", copySourceType), ("$part", extraction?.PartIndex), ("$edition", edition), ("$relative", folderRelativePath), ("$at", at));
            await FilenameSuffixTagService.ReconcileMovieEditionsAndPrimaryAsync(connection, transaction, matchedMovieId, cancellationToken);
            await FilenameSuffixTagService.ApplyForMovieAsync(connection, transaction, matchedMovieId, path,
                FilenameSuffixTagService.ExtractDedicatedFolderHint(path), cancellationToken);
            await LogAsync(connection, transaction, scanTaskId, "Info", $"[Media Identity] MovieId={matchedMovieId}; current={path}; action={(identityCandidates.Count == 1 ? "Copy" : "CodeReuse")}");
            using (scanMetrics.Measure("SAVE_CHANGES")) await CommitTransactionAsync(transaction, transactionStopwatch, transactionTiming);
                diagnostics?.Complete("commit");
            return new(true, false);
        }
        long movieId;
        using (scanMetrics.Measure("DB_INSERT"))
            movieId = await InsertIdAsync(connection, transaction, """
                INSERT INTO Movies(Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                VALUES($code,$title,$title,0,0,'pending','LMM.Scan',$at,$at,$at);
                SELECT last_insert_rowid();
                """, ("$code", code), ("$title", title), ("$at", at));
        string sourceType = ResolveMediaSourceType(path, librarySourceType);
        string? newEdition = FilenameSuffixTagService.DetectFileEdition(path, FilenameSuffixTagService.ExtractDedicatedFolderHint(path), isStandardScraped: false, movieCode: code).EditionLabel;
        using (scanMetrics.Measure("DB_INSERT"))
            await ExecuteAsync(connection, transaction, """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,FileHash,MediaType,SourceType,IsPrimary,PartIndex,Edition,FolderRelativePath,ExistsState,DurationSeconds,LastSeenAt,CreatedAt,UpdatedAt)
                VALUES($movie,$library,$path,$normalized,$name,$extension,$size,$hash,'Video',$source,1,$part,$edition,$relative,'Present',0,$at,$at,$at)
                """, ("$movie", movieId), ("$library", libraryId), ("$path", path), ("$normalized", normalized),
                ("$name", fileName), ("$extension", fileExtension.ToLowerInvariant()), ("$size", Math.Max(0, fileLength)),
                ("$hash", fingerprint), ("$source", sourceType), ("$part", extraction?.PartIndex), ("$edition", newEdition), ("$relative", folderRelativePath), ("$at", at));

        if (extraction is not null) {
            string warnings = extraction.Warnings.Count == 0 ? "无" : string.Join(',', extraction.Warnings.Select(warning => warning == "NoCandidate" ? "未找到可识别番号" : warning));
            await LogAsync(connection, transaction, scanTaskId, numberAllowsSync ? "Info" : "Warning",
                $"影片番号识别：原始文件名：{extraction.OriginalFileName}；匹配规则：{extraction.MatchedRule ?? "无"}；识别结果：{extraction.DetectedNumber ?? "无"}；标准番号：{extraction.NormalizedNumber ?? "无"}；置信度：{extraction.Confidence:0.00}；分集：{extraction.PartIndex?.ToString() ?? "无"}；提示：{warnings}");
        }

        await FilenameSuffixTagService.ApplyForMovieAsync(connection, transaction, movieId, path,
            FilenameSuffixTagService.ExtractDedicatedFolderHint(path), cancellationToken);

        const bool restored = false;
        if (autoSync && numberAllowsSync) {
            long syncTaskId = await InsertIdAsync(connection, transaction, """
                INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
                VALUES('Sync','Pending','Pending','MetaTube',0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();
                """, ("$payload", JsonSerializer.Serialize(new { MovieId = movieId, Trigger = "ScanImport" })), ("$at", at), ("$movie", movieId));
            await LogAsync(connection, transaction, syncTaskId, "Info", "影片导入完成，等待元数据同步执行器处理。");
        }
        using (scanMetrics.Measure("SAVE_CHANGES")) await CommitTransactionAsync(transaction, transactionStopwatch, transactionTiming);
        diagnostics?.Complete("commit");
        AddMovieCode(normalizedCodeIndex, code, movieId);
        // A standard import with an automatic sync task must wait for sync to
        // reach a terminal state before scheduling a cover fallback. Local
        // imports (and imports where no sync task was created) keep their
        // existing post-import screenshot behavior.
        bool syncScheduled = autoSync && numberAllowsSync;
        if (syncScheduled) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        if (autoScreenshotAfterLocalImport && !syncScheduled && imageTasks is not null)
        {
            try
            {
                if (!skipExistingScreenshots || !await imageTasks.HasGeneratedScreenshotsAsync(movieId, cancellationToken)) {
                    await imageTasks.EnqueueAsync(movieId, "Screenshot", cancellationToken, force: false, automatic: true);
                    await LogAsync(connection, null, scanTaskId, "Info", $"媒体导入完成，已排队自动截图任务：MovieId={movieId}（将在扫描与元数据同步空闲后执行）。");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Optional post-import work must never make a successful import fail.
                await LogAsync(connection, null, scanTaskId, "Warning", $"媒体导入完成，但创建自动截图任务失败：{error.Message}");
            }
        }
        return new(true, restored);
    }

    private static async Task<IReadOnlyList<MediaIdentityCandidate>> FindIdentityCandidatesAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, string fingerprint)
    {
        var result = new List<MediaIdentityCandidate>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT Id,MovieId,FilePath,LibraryId FROM MediaFiles WHERE FileHash=$hash AND MediaType='Video'";
        command.Parameters.AddWithValueSafe("$hash", fingerprint);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3)));
        return result;
    }

    private static async Task<IReadOnlyList<MediaIdentityCandidate>> FindManagedFileCandidatesAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, string fileName)
    {
        var result = new List<MediaIdentityCandidate>();
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT Id,MovieId,FilePath,LibraryId FROM MediaFiles WHERE ManagedFileName=$name COLLATE NOCASE AND MediaType='Video'";
        command.Parameters.AddWithValueSafe("$name", fileName);
        try
        {
            await using SqliteDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3)));
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 1)
        {
            // Databases before Migration 0020 have no rename history; fingerprint/number matching still applies.
        }
        return result;
    }

    private static async Task<IReadOnlyList<MediaIdentityCandidate>> FindUnfingerprintedSizeCandidatesAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, long fileSize)
    {
        var result = new List<MediaIdentityCandidate>();
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = """
            SELECT Id,MovieId,FilePath,LibraryId
              FROM MediaFiles
             WHERE MediaType='Video'
               AND FileSize=$size
               AND (FileHash IS NULL OR trim(FileHash)='' OR FileHash NOT LIKE 'sample-v1:%')
            """;
        command.Parameters.AddWithValueSafe("$size", fileSize);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3)));
        return result;
    }

    private static async Task<long[]> FindMissingMediaFileIdsAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, long movieId)
    {
        var ids = new List<long>();
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = "SELECT Id,FilePath,ExistsState FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' ORDER BY Id";
        command.Parameters.AddWithValueSafe("$movie", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            long id = reader.GetInt64(0);
            string filePath = reader.GetString(1);
            string? state = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (string.Equals(state, "Missing", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(filePath)
                || !File.Exists(filePath))
                ids.Add(id);
        }
        return ids.ToArray();
    }

    private static Task<string> ComputeMediaFingerprintAsync(string path, long length, CancellationToken cancellationToken) =>
        MediaFileIdentity.ComputeStableFingerprintAsync(path, length, cancellationToken);

    private static async Task CommitTransactionAsync(System.Data.Common.DbTransaction transaction, Stopwatch stopwatch, Action<TimeSpan>? timing)
    {
        await transaction.CommitAsync();
        timing?.Invoke(stopwatch.Elapsed);
    }

    private static async Task<Dictionary<string, ExistingMediaFile[]>> LoadExistingMediaFilesForScanAsync(
        SqliteConnection connection, IEnumerable<string> candidatePaths, CancellationToken cancellationToken)
    {
        const int pathsPerQuery = 400;
        string[] paths = candidatePaths.Select(NormalizePath).Distinct(PathComparer).ToArray();
        var rowsByPath = new Dictionary<string, List<ExistingMediaFile>>(PathComparer);
        for (int offset = 0; offset < paths.Length; offset += pathsPerQuery)
        {
            string[] batch = paths.Skip(offset).Take(pathsPerQuery).ToArray();
            await using SqliteCommand command = connection.CreateCommand();
            string[] parameterNames = Enumerable.Range(0, batch.Length).Select(index => "$path" + index).ToArray();
            command.CommandText = $"SELECT FilePath,NormalizedPath,MovieId,LibraryId,FileHash,COALESCE(FileSize,0),ExistsState FROM MediaFiles WHERE NormalizedPath IN ({string.Join(',', parameterNames)}) ORDER BY NormalizedPath,Id";
            for (int index = 0; index < batch.Length; index++)
                command.Parameters.AddWithValueSafe(parameterNames[index], batch[index]);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string rawFilePath = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                string rawNormalized = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                string normalizedPath = !string.IsNullOrWhiteSpace(rawFilePath) ? NormalizePath(rawFilePath) : rawNormalized;
                if (string.IsNullOrWhiteSpace(normalizedPath)) continue;
                if (!rowsByPath.TryGetValue(normalizedPath, out List<ExistingMediaFile>? rows))
                    rowsByPath[normalizedPath] = rows = [];
                rows.Add(new(reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), rawFilePath));
            }
        }
        return rowsByPath.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), PathComparer);
    }

    private static async Task<Dictionary<string, List<long>>> LoadMovieCodeIndexAsync(SqliteConnection connection)
    {
        var index = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Code FROM Movies WHERE trim(COALESCE(Code,''))<>''";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            AddMovieCode(index, reader.GetString(1), reader.GetInt64(0));
        return index;
    }

    private static void AddMovieCode(Dictionary<string, List<long>> index, string? code, long movieId)
    {
        string normalized = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(code ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normalized)) return;
        if (!index.TryGetValue(normalized, out List<long>? matches))
            index[normalized] = matches = [];
        if (!matches.Contains(movieId)) matches.Add(movieId);
    }

    private static long[] FindMoviesByNormalizedCode(Dictionary<string, List<long>> index, string code)
    {
        string normalized = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(code);
        return index.TryGetValue(normalized, out List<long>? matches) ? matches.ToArray() : [];
    }

    private static async Task<int> RefreshMissingStatesAsync(SqliteConnection connection, long libraryId,
        IEnumerable<string> discoveredPaths, PerformanceStageAggregation scanMetrics)
    {
        bool hasStorageType = false;
        await using (var columns = connection.CreateCommand()) {
            columns.CommandText = "PRAGMA table_info(Libraries)";
            await using var columnReader = await columns.ExecuteReaderAsync();
            while (await columnReader.ReadAsync())
                if (string.Equals(columnReader.GetString(1), "StorageType", StringComparison.OrdinalIgnoreCase)) hasStorageType = true;
        }
        if (hasStorageType) {
            await using var storage = connection.CreateCommand();
            storage.CommandText = "SELECT COALESCE(StorageType,'local') FROM Libraries WHERE Id=$library";
            storage.Parameters.AddWithValueSafe("$library", libraryId);
            string? type = (await storage.ExecuteScalarAsync())?.ToString();
            // remote_cloud is reconciled by CloudLibraryScanService. cloud_mount
            // is a real local mount: after a successful scan, vanished files
            // must become Missing just like local-library files.
            if (type is "remote_cloud") return 0;
        }
        var discoveredNormalized = new HashSet<string>(
            discoveredPaths.Select(NormalizePath),
            PathComparer);
        var files = new List<(long Id, string Path, string? ExistsState)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT Id,FilePath,ExistsState FROM MediaFiles WHERE LibraryId=$library AND MediaType='Video'";
            command.Parameters.AddWithValueSafe("$library", libraryId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) files.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        int missing = 0;
        var updates = new List<(long Id, string DesiredState)>();
        var directoryExistsCache = new Dictionary<string, bool>(PathComparer);
        foreach ((long id, string path, string? currentState) in files) {
            bool exists;
            if (discoveredNormalized.Contains(NormalizePath(path)))
                exists = true;
            else
                using (scanMetrics.Measure("EXISTENCE_CHECK")) {
                    string? parentDir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(parentDir)) {
                        if (!directoryExistsCache.TryGetValue(parentDir, out bool dirExists))
                            directoryExistsCache[parentDir] = dirExists = Directory.Exists(parentDir);
                        exists = dirExists && File.Exists(path);
                    } else {
                        exists = File.Exists(path);
                    }
                }
            if (!exists) missing++;
            string desiredState = exists ? "Present" : "Missing";
            if (!string.Equals(currentState, desiredState, StringComparison.OrdinalIgnoreCase))
                updates.Add((id, desiredState));
        }
        if (updates.Count > 0) {
            string at = Now();
            using (scanMetrics.Measure("DB_UPDATE")) {
                await using var tx = await connection.BeginTransactionAsync();
                foreach ((long id, string desiredState) in updates)
                    await ExecuteAsync(connection, tx,
                        "UPDATE MediaFiles SET ExistsState=$state,UpdatedAt=$at WHERE Id=$id",
                        ("$state", desiredState), ("$at", at), ("$id", id));
                await tx.CommitAsync();
            }
        }
        return missing;
    }

    private static async Task<IReadOnlyList<ScanFolder>> ReadScanFoldersAsync(SqliteConnection connection, long libraryId)
    {
        var result = new List<ScanFolder>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,FolderPath,IncludeSubfolders,ExcludePatternsJson
              FROM LibraryFolders WHERE LibraryId=$library AND IsEnabled=1 ORDER BY Id
            """;
        command.Parameters.AddWithValueSafe("$library", libraryId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            string json = reader.IsDBNull(3) ? "[]" : reader.GetString(3);
            IReadOnlyList<string> patterns;
            try { patterns = JsonSerializer.Deserialize<string[]>(json) ?? []; }
            catch (JsonException) { patterns = []; }
            result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) == 1, patterns));
        }
        return result;
    }

    private static async Task<long> ReadMinimumFileSizeBytesAsync(SqliteConnection connection)
    {
        string? raw = await ScalarTextAsync(connection, null, "SELECT ValueJson FROM AppSettings WHERE Key='scan.minFileSizeMb'");
        double mb = 0;
        if (!string.IsNullOrWhiteSpace(raw)) {
            try { mb = JsonSerializer.Deserialize<double>(raw); }
            catch (JsonException) { mb = 0; }
        }
        if (double.IsNaN(mb) || double.IsInfinity(mb) || mb < 0) mb = 0;
        mb = Math.Min(mb, 1024 * 1024);
        return (long)Math.Round(mb * 1024d * 1024d, MidpointRounding.AwayFromZero);
    }

    private static string? ProbeDirectory(string path)
    {
        if (!Directory.Exists(path)) return $"来源文件夹不存在：{path}";
        try {
            using IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.System,
            }).GetEnumerator();
            _ = entries.MoveNext();
            return null;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
            return $"来源文件夹不可访问：{path}；{error.Message}";
        }
    }

    private static async Task SetLibraryAvailabilityAsync(SqliteConnection connection, long libraryId,
        LibraryAvailabilityStatus status, string? error)
    {
        await ExecuteAsync(connection, null, """
            UPDATE Libraries
               SET AvailabilityStatus=$status,LastAvailabilityCheckAt=$at,LastAvailabilityError=$error,UpdatedAt=$at
             WHERE Id=$id
            """, ("$status", status.ToString()), ("$at", Now()), ("$error", error), ("$id", libraryId));
    }

    private static async Task CompleteOfflineScanAsync(SqliteConnection connection, long taskId, IReadOnlyList<string> folderErrors)
    {
        string at = Now();
        string result = JsonSerializer.Serialize(new {
            SkippedOffline = true,
            Imported = 0,
            Skipped = 0,
            Failed = 0,
            RatingRestored = 0,
            Missing = 0,
            FolderErrors = folderErrors.Count,
        });
        await ExecuteAsync(connection, null, """
            UPDATE Tasks
               SET Status='Completed',Stage='Completed',Progress=100,TotalItems=0,CompletedItems=0,
                   ResultJson=$result,ErrorMessage=NULL,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id
            """, ("$result", result), ("$at", at), ("$id", taskId));
        await LogAsync(connection, null, taskId, "Warning", "远程媒体库当前不可访问，已跳过扫描，现有影片不会删除。");
    }

    private static bool IsExcluded(string root, string path, IReadOnlyList<string> patterns)
    {
        string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        string[] segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in patterns) {
            string pattern = raw.Trim().Replace('\\', '/');
            if (pattern.Length == 0) continue;
            if (FileSystemName.MatchesSimpleExpression(pattern, relative, ignoreCase: true)) return true;
            if (!pattern.Contains('/') && segments.Any(segment => FileSystemName.MatchesSimpleExpression(pattern, segment, ignoreCase: true))) return true;
        }
        return false;
    }

    private LibraryCommand Validate(LibraryCommand input)
    {
        string name = input.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 100) throw new ArgumentException("媒体库名称长度必须为 1 到 100 个字符。");
        MediaLibraryStorageType storageType = CloudLibraryPolicy.ParseStorageType(input.StorageType);
        if (storageType != MediaLibraryStorageType.RemoteCloud && (input.Folders is null || input.Folders.Count is 0))
            throw new ArgumentException("媒体库至少需要一个来源文件夹。");
        if (storageType == MediaLibraryStorageType.RemoteCloud && input.RemoteConnectionId is not > 0)
            throw new ArgumentException("远程网盘库必须选择远程连接。");
        if (storageType != MediaLibraryStorageType.Local && input.RemoteConnectionId is > 0 && input.RemoteRootPath?.Length > 2048)
            throw new ArgumentException("远程根目录过长。");
        if (CloudLibraryPolicy.ParseNetworkPolicy(input.NetworkPolicy) == RemoteNetworkPolicy.Proxy
            && string.IsNullOrWhiteSpace(input.NetworkPolicy)) throw new ArgumentException("网络策略无效。");
        if (input.Folders is { Count: > 64 }) throw new ArgumentException("单个媒体库最多支持 64 个来源文件夹。");
        var normalized = new HashSet<string>(PathComparer);
        var folders = new List<LibraryFolderCommand>();
        string primaryRemoteRoot = input.RemoteRootPath?.Trim() ?? "";
        if (storageType == MediaLibraryStorageType.RemoteCloud) {
            var incomingRemote = new List<LibraryFolderCommand>();
            foreach (LibraryFolderCommand folder in input.Folders ?? []) {
                string raw = folder.Path?.Trim() ?? string.Empty;
                if (raw.Length == 0) continue;
                incomingRemote.Add(folder);
            }
            if (incomingRemote.Count == 0 && !string.IsNullOrWhiteSpace(primaryRemoteRoot)) {
                incomingRemote.Add(new(primaryRemoteRoot, true, true, "normal", []));
            }
            var seenRemote = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LibraryFolderCommand folder in incomingRemote) {
                string raw = folder.Path.Trim();
                if (raw.Length > 2048) throw new ArgumentException("远程目录路径过长。");
                string cloudPath = CloudLibraryScanService.NormalizeCloudRoot(raw);
                if (!seenRemote.Add(cloudPath))
                    throw new ArgumentException($"远程网盘目录重复：{cloudPath}");
                if (folders.Any(other => CloudLibraryScanService.IsPathUnderRoot(other.Path, cloudPath)
                    || CloudLibraryScanService.IsPathUnderRoot(cloudPath, other.Path)))
                    throw new ArgumentException($"同一媒体库的网盘目录存在父子包含重叠，请只保留外层或互不重叠的目录：{cloudPath}");
                folders.Add(new(cloudPath, true, true, "normal", []));
            }
            if (folders.Count > 0)
                primaryRemoteRoot = folders[0].Path;
        } else {
            foreach (LibraryFolderCommand folder in input.Folders ?? []) {
                string path = folder.Path?.Trim() ?? string.Empty;
                if (path.Length == 0) continue;
                if (!Path.IsPathFullyQualified(path)) throw new ArgumentException($"来源文件夹必须是绝对路径：{path}");
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string[] roots = (allowedLibraryRoot ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (roots.Length > 0 && !roots.Any(root => IsWithinRoot(full, root)))
                    throw new ArgumentException($"服务器媒体库目录必须位于已授权的媒体根目录下：{full}");
                if (!normalized.Add(NormalizePath(full))) throw new ArgumentException($"来源文件夹重复：{full}");
                if (folders.Any(other => IsOverlappingFolder(full, other.Path)))
                    throw new ArgumentException($"同一媒体库的来源文件夹存在父子包含重叠，请只保留外层或互不重叠的目录：{full}");
                string scanMode = folder.ScanMode?.Trim().ToLowerInvariant() ?? "normal";
                if (scanMode is not ("normal" or "watch" or "manual")) throw new ArgumentException("扫描模式只支持 normal、watch 或 manual。");
                string[] exclusions = (folder.ExcludePatterns ?? []).Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
                folders.Add(new(full, folder.IncludeSubfolders, folder.Enabled, scanMode, exclusions));
            }
        }
        if (folders.Count == 0 && storageType != MediaLibraryStorageType.RemoteCloud)
            throw new ArgumentException("媒体库至少需要一个来源文件夹。");
        LibraryType parsedLibraryType = MediaLibraryType.Parse(input.LibraryType);
        if (storageType != MediaLibraryStorageType.Local && parsedLibraryType == LibraryType.Imported)
            throw new ArgumentException("网盘媒体库暂不支持只读资料库，请选择标准影片库、普通媒体库或文件夹媒体库。");
        string libraryType = parsedLibraryType.ToString();
        string sourceType = MediaLibrarySourceType.Parse(input.SourceType).ToString();
        if (storageType != MediaLibraryStorageType.Local) sourceType = nameof(LibrarySourceType.RemoteMount);
        string storageLayoutMode = LibraryStorageLayoutStore.NormalizeOverride(input.StorageLayoutMode);
        string scanSchedule = (input.ScanSchedule ?? "manual").Trim().ToLowerInvariant();
        if (scanSchedule is not ("manual" or "daily" or "weekly"))
            throw new ArgumentException("定时增量扫只支持 manual、daily 或 weekly。");
        if (storageType == MediaLibraryStorageType.Local) scanSchedule = "manual";
        bool autoImportLocalSidecar = parsedLibraryType == LibraryType.Standard
            && storageType == MediaLibraryStorageType.Local
            && input.AutoImportLocalSidecar;
        return new(name, input.Description?.Trim(), input.Enabled, folders, libraryType, sourceType, storageLayoutMode,
            CloudLibraryPolicy.StorageValue(storageType), input.RiskControlEnabled, input.ReadRemoteNfo,
            CloudLibraryPolicy.ParseNetworkPolicy(input.NetworkPolicy).ToString().ToLowerInvariant(),
            input.RemoteConnectionId, primaryRemoteRoot, scanSchedule, autoImportLocalSidecar);
    }

    private static bool IsWithinRoot(string candidate, string root)
    {
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string relative = Path.GetRelativePath(fullRoot, candidate);
        if (relative == ".") return true;
        if (Path.IsPathRooted(relative) || relative == "..") return false;
        return !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool IsOverlappingFolder(string firstPath, string secondPath)
    {
        if (string.IsNullOrWhiteSpace(firstPath) || string.IsNullOrWhiteSpace(secondPath))
            return false;
        string firstFull = Path.GetFullPath(firstPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string secondFull = Path.GetFullPath(secondPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (PathComparer.Equals(NormalizePath(firstFull), NormalizePath(secondFull)))
            return true;
        return IsWithinRoot(firstFull, secondFull) || IsWithinRoot(secondFull, firstFull);
    }

    private static async Task<IReadOnlyList<string>> ReadEnabledFolderPathsAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, long libraryId)
    {
        var folders = new List<string>();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT FolderPath FROM LibraryFolders WHERE LibraryId=$id AND IsEnabled=1 ORDER BY Id";
        command.Parameters.AddWithValueSafe("$id", libraryId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
            string path = reader.IsDBNull(0) ? "" : reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(path)) folders.Add(path);
        }
        return folders;
    }

    private static bool SameFolderSet(IEnumerable<string> previous, IEnumerable<string> current)
    {
        var before = new HashSet<string>(previous.Select(NormalizePath), PathComparer);
        var after = new HashSet<string>(current.Select(NormalizePath), PathComparer);
        return before.SetEquals(after);
    }

    private static bool SameRemoteFolderSet(IEnumerable<string> previous, IEnumerable<string> current)
    {
        var before = new HashSet<string>(previous.Select(CloudLibraryScanService.NormalizeCloudRoot), StringComparer.OrdinalIgnoreCase);
        var after = new HashSet<string>(current.Select(CloudLibraryScanService.NormalizeCloudRoot), StringComparer.OrdinalIgnoreCase);
        return before.SetEquals(after);
    }

    private static async Task<IReadOnlyList<string>> ReadEffectiveRemoteFoldersAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, long libraryId, string fallbackRoot)
    {
        IReadOnlyList<string> stored = await ReadEnabledFolderPathsAsync(connection, transaction, libraryId);
        if (stored.Count > 0)
            return stored.Select(CloudLibraryScanService.NormalizeCloudRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return !string.IsNullOrWhiteSpace(fallbackRoot)
            ? [CloudLibraryScanService.NormalizeCloudRoot(fallbackRoot)]
            : Array.Empty<string>();
    }

    /// <summary>
    /// A manual cloud_mount folder edit is an authoritative source change. Rows
    /// that no longer live under any saved folder are marked Missing (never
    /// deleted); the user reviews them through 「清理缺失记录」.
    /// </summary>
    private static async Task<int> MarkCloudMountFilesOutsideFoldersMissingAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, long libraryId, IReadOnlyList<string> folders, string at)
    {
        var outOfFolderFileIds = new List<long>();
        await using (var files = connection.CreateCommand()) {
            files.Transaction = (SqliteTransaction)transaction;
            files.CommandText = """
                SELECT Id,FilePath FROM MediaFiles
                 WHERE LibraryId=$id AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'
                """;
            files.Parameters.AddWithValueSafe("$id", libraryId);
            await using var reader = await files.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                string filePath = reader.IsDBNull(1) ? "" : reader.GetString(1);
                if (string.IsNullOrWhiteSpace(filePath)) continue;
                if (!folders.Any(folder => IsWithinRoot(filePath, folder)))
                    outOfFolderFileIds.Add(reader.GetInt64(0));
            }
        }
        if (outOfFolderFileIds.Count == 0) return 0;
        bool hasSubtitleTable = await SqlitePriority.TableExistsAsync(connection, "CloudSubtitleFiles",
            transaction: (SqliteTransaction)transaction);
        foreach (long fileId in outOfFolderFileIds) {
            await ExecuteAsync(connection, transaction,
                "UPDATE MediaFiles SET ExistsState='Missing',UpdatedAt=$at WHERE Id=$id",
                ("$at", at), ("$id", fileId));
            if (hasSubtitleTable)
                await ExecuteAsync(connection, transaction,
                    "DELETE FROM CloudSubtitleFiles WHERE MediaFileId=$media", ("$media", fileId));
        }
        return outOfFolderFileIds.Count;
    }

    private static async Task<long> InsertLibraryAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, LibraryCommand input)
    {
        string at = Now();
        LibraryType parsedType = MediaLibraryType.Parse(input.LibraryType);
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        bool hasReadOnlySidecarColumn = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar");
        bool hasStorageColumns = await HasColumnAsync(connection, "Libraries", "StorageType");
        var columns = new List<string> { "Name", "Description", "IsEnabled", "SortOrder", "CreatedAt", "UpdatedAt", "LibraryType", "SourceType", "AvailabilityStatus" };
        var valueExprs = new List<string> { "$name", "$description", "$enabled", "COALESCE((SELECT MAX(SortOrder)+1 FROM Libraries),0)", "$at", "$at", "$type", "$source", "'Online'" };
        var parameters = new List<(string Name, object? Value)> {
            ("$name", input.Name),
            ("$description", input.Description),
            ("$enabled", input.Enabled ? 1 : 0),
            ("$at", at),
            ("$type", MediaLibraryType.StorageValue(parsedType)),
            ("$source", input.SourceType),
        };
        if (hasFolderColumn) {
            columns.Add("IsFolder");
            valueExprs.Add("$folder");
            parameters.Add(("$folder", parsedType == LibraryType.Folder ? 1 : 0));
        }
        if (hasReadOnlySidecarColumn) {
            columns.Add("IsReadOnlySidecar");
            valueExprs.Add("$readOnly");
            parameters.Add(("$readOnly", parsedType == LibraryType.Imported ? 1 : 0));
        }
        if (hasStorageColumns) {
            columns.AddRange(["StorageType", "RiskControlEnabled", "ReadRemoteNfo", "NetworkPolicy", "RemoteConnectionId", "RemoteRootPath", "ScanSchedule"]);
            valueExprs.AddRange(["$storageType", "$riskControl", "$readNfo", "$networkPolicy", "$remoteConnection", "$remoteRoot", "$scanSchedule"]);
            parameters.AddRange([
                ("$storageType", input.StorageType),
                ("$riskControl", input.RiskControlEnabled ? 1 : 0),
                ("$readNfo", input.ReadRemoteNfo ? 1 : 0),
                ("$networkPolicy", input.NetworkPolicy),
                ("$remoteConnection", input.RemoteConnectionId),
                ("$remoteRoot", input.RemoteRootPath),
                ("$scanSchedule", input.ScanSchedule),
            ]);
        }
        string sql = $"""
            INSERT INTO Libraries({string.Join(",", columns)})
            VALUES({string.Join(",", valueExprs)});
            SELECT last_insert_rowid();
            """;
        return await InsertIdAsync(connection, transaction, sql, parameters.ToArray());
    }

    private static string FolderNormalizedKey(string path, bool isRemoteCloud, long? remoteConnectionId) =>
        isRemoteCloud
            ? $"remote:{remoteConnectionId ?? 0}:{CloudLibraryScanService.NormalizeCloudRoot(path).ToLowerInvariant()}"
            : NormalizePath(path);

    private static async Task ReplaceFoldersAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction,
        long libraryId, IReadOnlyList<LibraryFolderCommand> folders, string storageType = "local", long? remoteConnectionId = null)
    {
        bool isRemoteCloud = string.Equals(storageType, "remote_cloud", StringComparison.OrdinalIgnoreCase);
        var otherLibraryFolders = new List<(string EffectivePath, string LibraryName, string StorageType, long RemoteConnectionId)>();
        bool hasLibrariesTable = await SqlitePriority.TableExistsAsync(connection, "Libraries", transaction: (SqliteTransaction)transaction);
        bool hasStorageColumns = hasLibrariesTable
            && await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "StorageType", transaction: (SqliteTransaction)transaction)
            && await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "RemoteConnectionId", transaction: (SqliteTransaction)transaction);
        await using (var otherCmd = connection.CreateCommand()) {
            otherCmd.Transaction = (SqliteTransaction)transaction;
            otherCmd.CommandText = hasLibrariesTable
                ? $"""
                  SELECT lf.FolderPath, lf.NormalizedPath, COALESCE(l.Name, ''),
                         {(hasStorageColumns ? "COALESCE(l.StorageType, 'local')" : "'local'")},
                         {(hasStorageColumns ? "COALESCE(l.RemoteConnectionId, 0)" : "0")}
                    FROM LibraryFolders lf
                    LEFT JOIN Libraries l ON l.Id = lf.LibraryId
                   WHERE lf.LibraryId <> $library
                  """
                : """
                  SELECT lf.FolderPath, lf.NormalizedPath, '', 'local', 0
                    FROM LibraryFolders lf
                   WHERE lf.LibraryId <> $library
                  """;
            otherCmd.Parameters.AddWithValueSafe("$library", libraryId);
            await using var otherReader = await otherCmd.ExecuteReaderAsync();
            while (await otherReader.ReadAsync()) {
                string fp = otherReader.IsDBNull(0) ? string.Empty : otherReader.GetString(0);
                string norm = otherReader.IsDBNull(1) ? string.Empty : otherReader.GetString(1);
                string libName = otherReader.IsDBNull(2) ? string.Empty : otherReader.GetString(2);
                string otherStorage = otherReader.IsDBNull(3) ? "local" : otherReader.GetString(3);
                long otherConnId = otherReader.IsDBNull(4) ? 0L : otherReader.GetInt64(4);
                string effective = !string.IsNullOrWhiteSpace(fp) ? fp : norm;
                if (!string.IsNullOrWhiteSpace(effective))
                    otherLibraryFolders.Add((effective, libName, otherStorage, otherConnId));
            }
        }
        foreach (LibraryFolderCommand folder in folders) {
            if (isRemoteCloud) {
                string incomingCloud = CloudLibraryScanService.NormalizeCloudRoot(folder.Path);
                long connId = remoteConnectionId ?? 0L;
                foreach ((string otherPath, string otherName, string otherStorage, long otherConnId) in otherLibraryFolders) {
                    if (!string.Equals(otherStorage, "remote_cloud", StringComparison.OrdinalIgnoreCase) || otherConnId != connId)
                        continue;
                    string otherCloud = CloudLibraryScanService.NormalizeCloudRoot(otherPath);
                    if (incomingCloud.Equals(otherCloud, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"远程网盘目录已被其他媒体库使用：{incomingCloud}");
                    if (CloudLibraryScanService.IsPathUnderRoot(incomingCloud, otherCloud)
                        || CloudLibraryScanService.IsPathUnderRoot(otherCloud, incomingCloud)) {
                        string targetName = string.IsNullOrWhiteSpace(otherName) ? "其他媒体库" : $"媒体库「{otherName}」";
                        throw new InvalidOperationException($"远程网盘目录与{targetName}的目录存在父子包含重叠（{otherCloud}），为避免重复入库请调整目录范围。");
                    }
                }
            } else {
                string normalizedIncoming = NormalizePath(folder.Path);
                foreach ((string otherPath, string otherName, string otherStorage, _) in otherLibraryFolders) {
                    if (string.Equals(otherStorage, "remote_cloud", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (PathComparer.Equals(normalizedIncoming, NormalizePath(otherPath)))
                        throw new InvalidOperationException($"来源文件夹已被其他媒体库使用：{folder.Path}");
                    if (IsOverlappingFolder(folder.Path, otherPath)) {
                        string targetName = string.IsNullOrWhiteSpace(otherName) ? "其他媒体库" : $"媒体库「{otherName}」";
                        throw new InvalidOperationException($"来源文件夹与{targetName}的目录存在父子包含重叠（{otherPath}），为避免重复入库请调整目录范围。");
                    }
                }
            }
        }

        var existing = new Dictionary<string, long>(PathComparer);
        await using (var read = connection.CreateCommand()) {
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = "SELECT Id,FolderPath,NormalizedPath FROM LibraryFolders WHERE LibraryId=$library";
            read.Parameters.AddWithValueSafe("$library", libraryId);
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync()) {
                string fp = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                string norm = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                string key = isRemoteCloud
                    ? (!string.IsNullOrWhiteSpace(norm) ? norm : FolderNormalizedKey(fp, true, remoteConnectionId))
                    : (!string.IsNullOrWhiteSpace(fp) ? NormalizePath(fp) : norm);
                if (!string.IsNullOrWhiteSpace(key)) existing[key] = reader.GetInt64(0);
            }
        }
        foreach (LibraryFolderCommand folder in folders) {
            string at = Now();
            string normalized = FolderNormalizedKey(folder.Path, isRemoteCloud, remoteConnectionId);
            try {
                if (existing.Remove(normalized, out long folderId))
                    await ExecuteAsync(connection, transaction, """
                        UPDATE LibraryFolders SET FolderPath=$path,NormalizedPath=$normalized,IncludeSubfolders=$subfolders,IsEnabled=$enabled,
                            ScanMode=$mode,ExcludePatternsJson=$exclude,UpdatedAt=$at WHERE Id=$id
                        """, ("$path", folder.Path), ("$normalized", normalized), ("$subfolders", folder.IncludeSubfolders ? 1 : 0),
                        ("$enabled", folder.Enabled ? 1 : 0), ("$mode", folder.ScanMode),
                        ("$exclude", JsonSerializer.Serialize(folder.ExcludePatterns ?? [])), ("$at", at), ("$id", folderId));
                else
                    await ExecuteAsync(connection, transaction, """
                        INSERT INTO LibraryFolders(LibraryId,FolderPath,NormalizedPath,IncludeSubfolders,IsEnabled,ScanMode,ExcludePatternsJson,CreatedAt,UpdatedAt)
                        VALUES($library,$path,$normalized,$subfolders,$enabled,$mode,$exclude,$at,$at)
                        """, ("$library", libraryId), ("$path", folder.Path), ("$normalized", normalized),
                        ("$subfolders", folder.IncludeSubfolders ? 1 : 0), ("$enabled", folder.Enabled ? 1 : 0),
                        ("$mode", folder.ScanMode), ("$exclude", JsonSerializer.Serialize(folder.ExcludePatterns ?? [])), ("$at", at));
            } catch (SqliteException error) when (error.SqliteErrorCode == 19) {
                throw new InvalidOperationException($"来源文件夹已被其他媒体库使用：{folder.Path}");
            }
        }
        foreach (long removedId in existing.Values)
            await ExecuteAsync(connection, transaction, "DELETE FROM LibraryFolders WHERE Id=$id", ("$id", removedId));
    }

    private static async Task<object?> ReadLibrarySnapshotAsync(SqliteConnection connection, long libraryId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name,Description,IsEnabled,LibraryType,SourceType,AvailabilityStatus FROM Libraries WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", libraryId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new { Name = reader.GetString(0), Description = reader.IsDBNull(1) ? null : reader.GetString(1), Enabled = reader.GetInt64(2) == 1,
            LibraryType = reader.GetString(3), SourceType = reader.GetString(4), AvailabilityStatus = reader.GetString(5) };
    }

    private static async Task<(string StorageType, long RemoteConnectionId, string RemoteRootPath, LibraryType LibraryType)?>
        ReadCloudBindingAsync(SqliteConnection connection, long libraryId)
    {
        bool hasStorage = await HasColumnAsync(connection, "Libraries", "StorageType");
        bool hasConnection = await HasColumnAsync(connection, "Libraries", "RemoteConnectionId");
        bool hasRoot = await HasColumnAsync(connection, "Libraries", "RemoteRootPath");
        bool hasFolder = await HasColumnAsync(connection, "Libraries", "IsFolder");
        string storageExpr = hasStorage ? "COALESCE(StorageType,'local')" : "'local'";
        string connectionExpr = hasConnection ? "COALESCE(RemoteConnectionId,0)" : "0";
        string rootExpr = hasRoot ? "COALESCE(RemoteRootPath,'')" : "''";
        string folderExpr = hasFolder ? "COALESCE(IsFolder,0)" : "0";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {storageExpr},{connectionExpr},{rootExpr},COALESCE(LibraryType,'Standard'),{folderExpr}
              FROM Libraries WHERE Id=$id
            """;
        command.Parameters.AddWithValueSafe("$id", libraryId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        LibraryType libraryType = MediaLibraryType.ResolveEffectiveType(reader.GetString(3), reader.GetInt64(4) == 1, isReadOnlySidecar: false);
        return (reader.GetString(0), reader.GetInt64(1), reader.GetString(2), libraryType);
    }

    private static string NormalizeCloudPath(string? path)
    {
        string normalized = (path ?? "").Replace('\\', '/').Trim();
        if (normalized.Length == 0) return "/";
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$table";
        command.Parameters.AddWithValueSafe("$table", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private async Task<string> BackupDatabaseAsync(string operation)
    {
        string directory = Path.GetDirectoryName(databasePath) ?? throw new InvalidOperationException("无法确定数据库目录。");
        string backupDirectory = Path.Combine(directory, "backups", "operations", DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss_fff"));
        Directory.CreateDirectory(backupDirectory);
        string backupPath = Path.Combine(backupDirectory, $"{operation}-LocalMediaManager.db");
        await using var source = await OpenAsync();
        await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        await destination.OpenAsync();
        source.BackupDatabase(destination);
        return backupPath;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private
        }.ToString());
        await connection.OpenAsync();
        SqliteLockDiagnostics.AttachConnection(connection, "Library", "write");
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadWrite, busyTimeoutOverrideMs: 750);
        return connection;
    }

    private static async Task<bool> HasColumnAsync(SqliteConnection connection, string table, string column)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$column";
        command.Parameters.AddWithValueSafe("$table", table);
        command.Parameters.AddWithValueSafe("$column", column);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private string Grant(string operation, long entityId)
    {
        string token = Convert.ToHexString(Guid.NewGuid().ToByteArray());
        grants[token] = new(operation, entityId, DateTimeOffset.UtcNow.AddMinutes(5));
        return token;
    }

    private void Consume(string token, string operation, long entityId)
    {
        if (!grants.TryRemove(token, out PreviewGrant? grant) || grant.Operation != operation || grant.EntityId != entityId || grant.ExpiresAt < DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("确认令牌无效或已过期，请重新预览影响范围。");
    }

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string ResolveMediaSourceType(string path, LibrarySourceType librarySourceType) =>
        librarySourceType == LibrarySourceType.RemoteMount || path.StartsWith("\\\\", StringComparison.Ordinal)
            ? "NAS"
            : "Local";

    private static string NormalizePath(string path)
    {
        string normalized = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }
    private static async Task LogAsync(SqliteConnection connection, System.Data.Common.DbTransaction? transaction, long taskId, string level, string message) =>
        await ExecuteAsync(connection, transaction, "INSERT INTO TaskLogs(TaskId,Level,Message,CreatedAt) VALUES($task,$level,$message,$at)",
            ("$task", taskId), ("$level", level), ("$message", message), ("$at", Now()));
    private static async Task<long> AuditAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, string operation, string entity, long? id, object? before, object? after) =>
        await InsertIdAsync(connection, transaction, """
            INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt)
            VALUES($operation,$entity,$id,$before,$after,$at); SELECT last_insert_rowid();
            """, ("$operation", operation), ("$entity", entity), ("$id", id),
            ("$before", before is null ? null : JsonSerializer.Serialize(before)), ("$after", after is null ? null : JsonSerializer.Serialize(after)), ("$at", Now()));
    private static Task ExecuteAsync(SqliteConnection connection, System.Data.Common.DbTransaction? transaction, string sql, params (string Name, object? Value)[] values)
        => ExecuteAsync(connection, transaction, sql, CancellationToken.None, values);

    private static async Task ExecuteAsync(SqliteConnection connection, System.Data.Common.DbTransaction? transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        // Scan progress, logs and final status use this autocommit path. Let an
        // active interactive read run before starting a background write.
        if (transaction is null && !SqlitePriority.IsForegroundRequestContext
            && !sql.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
            await SqlitePriority.WaitForBackgroundTurnAsync(cancellationToken);
        using var commandDiagnostics = transaction is null ? SqliteLockDiagnostics.Begin("Library", "AutocommitCommand") : null;
        SqliteLockDiagnostics.AttachConnection(connection, "Library", "write");
        SqliteLockDiagnostics.ObserveSql(transaction, sql, "library");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        try { await command.ExecuteNonQueryAsync(cancellationToken); commandDiagnostics?.Complete("success"); }
        catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "library command"); throw; }
    }
    private static async Task<long> InsertIdAsync(SqliteConnection connection, System.Data.Common.DbTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        SqliteLockDiagnostics.ObserveSql(transaction, sql, "library");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        try { return Convert.ToInt64(await command.ExecuteScalarAsync()); }
        catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "library scalar"); throw; }
    }
    private static async Task<long> ScalarLongAsync(SqliteConnection connection, System.Data.Common.DbTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        SqliteLockDiagnostics.ObserveSql(transaction, sql, "library");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        try { return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L); }
        catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "library scalar"); throw; }
    }
    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, System.Data.Common.DbTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction as SqliteTransaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in values) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private async Task RunSubtitleAutoManageAsync(
        SqliteConnection connection,
        long taskId,
        IReadOnlyCollection<long> libraryIds,
        CancellationToken token)
    {
        if (subtitleService is null || libraryIds.Count == 0) return;
        try
        {
            SubtitleAutoManageSummary summary = await subtitleService.AutoManageSidecarSubtitlesForLibrariesAsync(libraryIds, token);
            if (summary.Copied + summary.Moved + summary.Failed > 0)
            {
                await LogAsync(
                    connection,
                    null,
                    taskId,
                    summary.Failed > 0 ? "Warning" : "Info",
                    $"外挂字幕统一托管：复制 {summary.Copied}，迁移 {summary.Moved}，跳过已托管 {summary.Skipped}，失败 {summary.Failed}。");
                foreach (string warning in summary.Warnings.Take(3))
                    await LogAsync(connection, null, taskId, "Warning", warning);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            await LogAsync(connection, null, taskId, "Warning", $"外挂字幕统一托管处理异常：{error.Message}");
        }
    }

    private sealed record PreviewGrant(string Operation, long EntityId, DateTimeOffset ExpiresAt);
    private sealed record MissingPurgeGrant(string ScopeFingerprint, int ExpectedCount, int ExpectedStaleFileCount, DateTimeOffset ExpiresAt);
    private sealed record MissingMovieCandidate(long MovieId, long? LibraryId, string LibraryName, string SampleLabel, bool ProtectedByState);
    private sealed record StaleMissingFileCandidate(long MediaFileId, long MovieId, long? LibraryId, string LibraryName, string FilePath, bool IsPrimary);
    private sealed record ScanFolder(long Id, string Path, bool IncludeSubfolders, IReadOnlyList<string> ExcludePatterns);
    private sealed record ScanTaskPayload(long? LibraryId, bool AllLibraries, bool FullScan, bool AutoSync, bool ForceRefresh = false);
    private sealed record ImportOutcome(bool Imported, bool RatingRestored);
    private sealed record MediaIdentityCandidate(long Id, long MovieId, string Path, long? LibraryId);
    private sealed class ScanControl
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public volatile bool Paused;
        public long NextStateCheckAt;
    }
}
