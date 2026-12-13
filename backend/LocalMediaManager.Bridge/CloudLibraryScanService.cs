using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record CloudScanPreviewDto(
    long LibraryId,
    bool Complete,
    int DirectoryErrors,
    bool RateLimited,
    string Message,
    int ExistingCount,
    int AddedCount,
    int UnchangedCount,
    int MovedCount,
    int MissingCount,
    bool CleanupAllowed,
    string CleanupReason,
    IReadOnlyList<string> AddedSamples,
    IReadOnlyList<string> MovedSamples,
    IReadOnlyList<CloudDiscoveredFile>? AddedFiles = null,
    IReadOnlyList<CloudMovedFile>? MovedFiles = null,
    IReadOnlyList<CloudDiscoveredFile>? SubtitleFiles = null,
    IReadOnlyList<CloudExistingFile>? MissingFiles = null,
    int RestoredCount = 0,
    IReadOnlyList<CloudMovedFile>? RestoredFiles = null,
    IReadOnlyList<CloudExistingFile>? OutOfRootFiles = null);

/// <summary>
/// Phase-1 remote scan planner. It recursively browses a connection with the
/// per-library network policy, never reads file content, and returns an
/// incremental plan. Import/commit remains a separate explicitly confirmed step.
/// </summary>
public sealed record CloudScanImportResult(int Added, int Moved, int SubtitleFiles, string Message,
    int MissingMarked = 0, int Restored = 0, string MissingSkippedReason = "");

public sealed class CloudLibraryScanService(
    string databasePath,
    RemoteConnectionService connections,
    MetadataProviderSettingsService settings,
    IMovieNumberExtractor numberExtractor)
{
    public async Task<CloudScanImportResult> ImportAsync(long libraryId, bool forceRefresh, CancellationToken token,
        bool reconcileMissing = false, bool autoSync = true)
    {
        CloudScanPreviewDto preview = await PreviewAsync(libraryId, forceRefresh, token);
        if (!preview.Complete)
            throw new InvalidOperationException(preview.Message);
        if (preview.AddedFiles is null || preview.MovedFiles is null) return new(0, 0, 0, "没有需要写入的增量。");
        await using var db = new SqliteConnection($"Data Source={databasePath}");
        await db.OpenAsync(token);
        await using (var pragma = db.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        var (_, _, _, effectiveRoots, _, libraryType) = await ReadLibraryAsync(db, libraryId, token);
        string MatchRoot(string path) =>
            effectiveRoots.FirstOrDefault(r => IsPathUnderRoot(r, path)) ?? effectiveRoots[0];
        await using var tx = await db.BeginTransactionAsync(token);
        // Old scans could insert the same cloud path more than once when the
        // remote listing returned overlapping pages or a path casing changed.
        // Collapse only exact normalized path duplicates inside this library.
        await using (var dedupe = db.CreateCommand()) {
            dedupe.Transaction = (SqliteTransaction)tx;
            dedupe.CommandText = """
                DELETE FROM MediaFiles
                 WHERE LibraryId=$library AND MediaType='Video'
                   AND Id NOT IN (
                       SELECT MIN(Id) FROM MediaFiles
                        WHERE LibraryId=$library AND MediaType='Video'
                        GROUP BY MovieId, lower(NormalizedPath))
                """;
            dedupe.Parameters.AddWithValueSafe("$library", libraryId);
            await dedupe.ExecuteNonQueryAsync(token);
        }
        int restored = 0;
        if (preview.RestoredFiles is { Count: > 0 }) {
            foreach (CloudMovedFile item in preview.RestoredFiles) {
                string relative = libraryType == LibraryType.Folder
                    ? ComputeFolderRelativePath(MatchRoot(item.Discovered.Path), item.Discovered.Path)
                    : "";
                await using var restore = db.CreateCommand();
                restore.Transaction = (SqliteTransaction)tx;
                restore.CommandText = """
                    UPDATE MediaFiles
                       SET FilePath=$path,NormalizedPath=$normalized,FileName=$name,FileSize=$size,
                           FolderRelativePath=$relative,ExistsState='Present',LastSeenAt=$at,UpdatedAt=$at
                     WHERE Id=$id AND MediaType='Video'
                    """;
                restore.Parameters.AddWithValueSafe("$path", item.Discovered.Path);
                restore.Parameters.AddWithValueSafe("$normalized", item.Discovered.Path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant());
                restore.Parameters.AddWithValueSafe("$name", item.Discovered.FileName);
                restore.Parameters.AddWithValueSafe("$size", item.Discovered.Size);
                restore.Parameters.AddWithValueSafe("$relative", relative);
                restore.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
                restore.Parameters.AddWithValueSafe("$id", item.Existing.MediaFileId);
                if (await restore.ExecuteNonQueryAsync(token) == 1) restored++;
            }
        }
        foreach (CloudMovedFile moved in preview.MovedFiles) {
            string relative = libraryType == LibraryType.Folder
                ? ComputeFolderRelativePath(MatchRoot(moved.Discovered.Path), moved.Discovered.Path)
                : "";
            await using var update = db.CreateCommand();
            update.Transaction = (SqliteTransaction)tx;
            update.CommandText = """
                UPDATE MediaFiles
                   SET FilePath=$path,NormalizedPath=$normalized,FileName=$name,FileSize=$size,FolderRelativePath=$relative,ExistsState='Present',
                       LastSeenAt=$at,UpdatedAt=$at
                 WHERE Id=$id
                """;
            update.Parameters.AddWithValueSafe("$path", moved.Discovered.Path);
            update.Parameters.AddWithValueSafe("$normalized", moved.Discovered.Path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant());
            update.Parameters.AddWithValueSafe("$name", moved.Discovered.FileName);
            update.Parameters.AddWithValueSafe("$size", moved.Discovered.Size);
            update.Parameters.AddWithValueSafe("$relative", relative);
            update.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            update.Parameters.AddWithValueSafe("$id", moved.Existing.MediaFileId);
            await update.ExecuteNonQueryAsync(token);
        }
        int added = 0;
        int syncTasksCreated = 0;
        bool isStandard = libraryType == LibraryType.Standard;
        bool isFolder = libraryType == LibraryType.Folder;
        foreach (CloudDiscoveredFile file in preview.AddedFiles) {
            MovieNumberExtractionResult? extraction = isStandard ? numberExtractor.Extract(file.FileName) : null;
            string code = extraction?.NormalizedNumber ?? "";
            string title = Path.GetFileNameWithoutExtension(file.FileName);
            string relative = isFolder ? ComputeFolderRelativePath(MatchRoot(file.Path), file.Path) : "";
            bool numberAllowsSync = isStandard && autoSync && extraction is not null
                && !string.IsNullOrWhiteSpace(extraction.NormalizedNumber)
                && extraction.Confidence >= numberExtractor.MinimumAutoSyncConfidence;
            long movieId = 0;
            if (isStandard && code.Length > 0) {
                await using var find = db.CreateCommand();
                find.Transaction = (SqliteTransaction)tx;
                find.CommandText = "SELECT COALESCE((SELECT Id FROM Movies WHERE Code=$code LIMIT 1),0)";
                find.Parameters.AddWithValueSafe("$code", code);
                movieId = Convert.ToInt64(await find.ExecuteScalarAsync(token));
            }
            if (movieId == 0) {
                await using var insertMovie = db.CreateCommand();
                insertMovie.Transaction = (SqliteTransaction)tx;
                insertMovie.CommandText = """
                    INSERT INTO Movies(Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt,ImportedAt)
                    VALUES($code,$title,$title,0,0,'pending','LMM.CloudScan',$at,$at,$at);
                    SELECT last_insert_rowid();
                    """;
                insertMovie.Parameters.AddWithValueSafe("$code", code);
                insertMovie.Parameters.AddWithValueSafe("$title", title);
                insertMovie.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
                movieId = Convert.ToInt64(await insertMovie.ExecuteScalarAsync(token));
            }
            string at = DateTimeOffset.UtcNow.ToString("O");
            string normalizedPath = file.Path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            long existingFileId = 0;
            await using (var existingFile = db.CreateCommand()) {
                existingFile.Transaction = (SqliteTransaction)tx;
                existingFile.CommandText = """
                    SELECT COALESCE((SELECT Id FROM MediaFiles
                                      WHERE LibraryId=$library AND MediaType='Video'
                                        AND (lower(FilePath)=lower($path) OR lower(NormalizedPath)=$normalized)
                                      LIMIT 1),0)
                    """;
                existingFile.Parameters.AddWithValueSafe("$library", libraryId);
                existingFile.Parameters.AddWithValueSafe("$path", file.Path);
                existingFile.Parameters.AddWithValueSafe("$normalized", normalizedPath);
                existingFileId = Convert.ToInt64(await existingFile.ExecuteScalarAsync(token) ?? 0L);
            }
            if (existingFileId > 0) {
                await using var updateExisting = db.CreateCommand();
                updateExisting.Transaction = (SqliteTransaction)tx;
                updateExisting.CommandText = """
                    UPDATE MediaFiles
                       SET MovieId=$movie,FilePath=$path,NormalizedPath=$normalized,FileName=$name,
                           Extension=$extension,FileSize=$size,FolderRelativePath=$relative,ExistsState='Present',LastSeenAt=$at,UpdatedAt=$at
                     WHERE Id=$id
                    """;
                updateExisting.Parameters.AddWithValueSafe("$movie", movieId);
                updateExisting.Parameters.AddWithValueSafe("$path", file.Path);
                updateExisting.Parameters.AddWithValueSafe("$normalized", normalizedPath);
                updateExisting.Parameters.AddWithValueSafe("$name", file.FileName);
                updateExisting.Parameters.AddWithValueSafe("$extension", Path.GetExtension(file.FileName).ToLowerInvariant());
                updateExisting.Parameters.AddWithValueSafe("$size", file.Size);
                updateExisting.Parameters.AddWithValueSafe("$relative", relative);
                updateExisting.Parameters.AddWithValueSafe("$at", at);
                updateExisting.Parameters.AddWithValueSafe("$id", existingFileId);
                await updateExisting.ExecuteNonQueryAsync(token);
                continue;
            }
            long hasPrimary = 0;
            await using (var primaryQuery = db.CreateCommand()) {
                primaryQuery.Transaction = (SqliteTransaction)tx;
                primaryQuery.CommandText = """
                    SELECT COUNT(*) FROM MediaFiles
                     WHERE MovieId=$movie AND MediaType='Video' AND IsPrimary=1 AND COALESCE(ExistsState,'')<>'Missing'
                    """;
                primaryQuery.Parameters.AddWithValueSafe("$movie", movieId);
                hasPrimary = Convert.ToInt64(await primaryQuery.ExecuteScalarAsync(token) ?? 0L);
            }
            await using var insertFile = db.CreateCommand();
            insertFile.Transaction = (SqliteTransaction)tx;
            insertFile.CommandText = """
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,FileHash,
                    MediaType,SourceType,IsPrimary,PartIndex,FolderRelativePath,ExistsState,DurationSeconds,LastSeenAt,CreatedAt,UpdatedAt)
                VALUES($movie,$library,$path,$normalized,$name,$extension,$size,$hash,'Video','RemoteCloud',$primary,$part,$relative,'Present',0,$at,$at,$at);
                SELECT last_insert_rowid();
                """;
            insertFile.Parameters.AddWithValueSafe("$movie", movieId);
            insertFile.Parameters.AddWithValueSafe("$library", libraryId);
            insertFile.Parameters.AddWithValueSafe("$path", file.Path);
            insertFile.Parameters.AddWithValueSafe("$normalized", normalizedPath);
            insertFile.Parameters.AddWithValueSafe("$name", file.FileName);
            insertFile.Parameters.AddWithValueSafe("$extension", Path.GetExtension(file.FileName).ToLowerInvariant());
            insertFile.Parameters.AddWithValueSafe("$size", file.Size);
            insertFile.Parameters.AddWithValueSafe("$hash", $"cloud-v1:{file.Size}");
            insertFile.Parameters.AddWithValueSafe("$primary", hasPrimary > 0 ? 0 : 1);
            insertFile.Parameters.AddWithValueSafe("$part", extraction?.PartIndex);
            insertFile.Parameters.AddWithValueSafe("$relative", relative);
            insertFile.Parameters.AddWithValueSafe("$at", at);
            _ = await insertFile.ExecuteScalarAsync(token);
            if (numberAllowsSync) {
                long activeSync = 0;
                await using (var syncCheck = db.CreateCommand()) {
                    syncCheck.Transaction = (SqliteTransaction)tx;
                    syncCheck.CommandText = """
                        SELECT COUNT(*) FROM Tasks
                         WHERE TaskType='Sync' AND CurrentMovieId=$movie
                           AND Status NOT IN ('Completed','Failed','Cancelled','NoResult','Blocked')
                        """;
                    syncCheck.Parameters.AddWithValueSafe("$movie", movieId);
                    activeSync = Convert.ToInt64(await syncCheck.ExecuteScalarAsync(token) ?? 0L);
                }
                if (activeSync == 0) {
                    await using var sync = db.CreateCommand();
                    sync.Transaction = (SqliteTransaction)tx;
                    sync.CommandText = """
                        INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
                        VALUES('Sync','Pending','Pending','Auto',0,1,0,$payload,$at,$at,$movie)
                        """;
                    sync.Parameters.AddWithValueSafe("$payload", System.Text.Json.JsonSerializer.Serialize(new { MovieId = movieId, Trigger = "ScanImport" }));
                    sync.Parameters.AddWithValueSafe("$at", at);
                    sync.Parameters.AddWithValueSafe("$movie", movieId);
                    await sync.ExecuteNonQueryAsync(token);
                    syncTasksCreated++;
                }
            }
            added++;
        }
        int subtitleCount = 0;
        if (preview.SubtitleFiles is { Count: > 0 }) {
            var candidates = new List<(long Id, long MovieId, string Path)>();
            await using (var query = db.CreateCommand()) {
                query.Transaction = (SqliteTransaction)tx;
                query.CommandText = "SELECT Id,MovieId,FilePath FROM MediaFiles WHERE LibraryId=$library AND MediaType='Video'";
                query.Parameters.AddWithValueSafe("$library", libraryId);
                await using var reader = await query.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    candidates.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
            }
            foreach (CloudDiscoveredFile subtitle in preview.SubtitleFiles) {
                string directory = SubtitleDirectory(subtitle.Path);
                string stem = Path.GetFileNameWithoutExtension(subtitle.FileName);
                var match = candidates.FirstOrDefault(item => {
                    if (!string.Equals(SubtitleDirectory(item.Path), directory, StringComparison.OrdinalIgnoreCase))
                        return false;
                    string videoStem = Path.GetFileNameWithoutExtension(item.Path);
                    return stem.Equals(videoStem, StringComparison.OrdinalIgnoreCase)
                        || stem.StartsWith(videoStem + ".", StringComparison.OrdinalIgnoreCase)
                        || stem.StartsWith(videoStem + "_", StringComparison.OrdinalIgnoreCase)
                        || stem.StartsWith(videoStem + "-", StringComparison.OrdinalIgnoreCase);
                });
                if (match.Id == 0) continue;
                string extension = Path.GetExtension(subtitle.FileName).TrimStart('.').ToLowerInvariant();
                string now = DateTimeOffset.UtcNow.ToString("O");
                await using var insert = db.CreateCommand();
                insert.Transaction = (SqliteTransaction)tx;
                insert.CommandText = """
                    INSERT INTO CloudSubtitleFiles(MovieId,MediaFileId,LibraryId,RelativePath,FileName,Format,CreatedAt,UpdatedAt)
                    VALUES($movie,$media,$library,$path,$name,$format,$at,$at)
                    ON CONFLICT(MediaFileId,RelativePath) DO UPDATE SET FileName=excluded.FileName,Format=excluded.Format,UpdatedAt=excluded.UpdatedAt
                    """;
                insert.Parameters.AddWithValueSafe("$movie", match.MovieId);
                insert.Parameters.AddWithValueSafe("$media", match.Id);
                insert.Parameters.AddWithValueSafe("$library", libraryId);
                insert.Parameters.AddWithValueSafe("$path", subtitle.Path);
                insert.Parameters.AddWithValueSafe("$name", subtitle.FileName);
                insert.Parameters.AddWithValueSafe("$format", extension);
                insert.Parameters.AddWithValueSafe("$at", now);
                await insert.ExecuteNonQueryAsync(token);
                subtitleCount++;
            }
        }
        if (preview.Complete) {
            var discoveredSubtitlePaths = new HashSet<string>(
                (preview.SubtitleFiles ?? []).Select(item => item.Path.Replace('\\', '/').TrimEnd('/')),
                StringComparer.OrdinalIgnoreCase);
            await using var prune = db.CreateCommand();
            prune.Transaction = (SqliteTransaction)tx;
            if (discoveredSubtitlePaths.Count == 0) {
                // A complete scan with zero subtitles means every previously
                // recorded sidecar is stale. Delete them without enumerating.
                prune.CommandText = "DELETE FROM CloudSubtitleFiles WHERE LibraryId=$library";
            } else {
                prune.CommandText = """
                    DELETE FROM CloudSubtitleFiles
                     WHERE LibraryId=$library
                       AND (lower(RelativePath) NOT IN (SELECT lower(value) FROM json_each($paths))
                            OR EXISTS (SELECT 1 FROM MediaFiles f
                                        WHERE f.Id=CloudSubtitleFiles.MediaFileId
                                          AND COALESCE(f.ExistsState,'')='Missing'))
                    """;
                prune.Parameters.AddWithValueSafe("$paths",
                    System.Text.Json.JsonSerializer.Serialize(discoveredSubtitlePaths.ToArray()));
            }
            prune.Parameters.AddWithValueSafe("$library", libraryId);
            await prune.ExecuteNonQueryAsync(token);
        }
        int missingMarked = 0;
        string missingSkippedReason = "";
        if (reconcileMissing) {
            // Out-of-root rows belong to the library's previous folder binding.
            // They are stale regardless of the in-root cleanup guard.
            if (preview.Complete && preview.OutOfRootFiles is { Count: > 0 })
                missingMarked += await MarkMissingAsync(db, (SqliteTransaction)tx, preview.OutOfRootFiles, token);
            if (preview.MissingFiles is { Count: > 0 }) {
                if (!preview.CleanupAllowed) missingSkippedReason = preview.CleanupReason;
                else missingMarked += await MarkMissingAsync(db, (SqliteTransaction)tx, preview.MissingFiles, token);
            }
        }
        await tx.CommitAsync(token);
        if (syncTasksCreated > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        string missingMessage = missingMarked > 0
            ? $"，标记 {missingMarked} 个缺失文件"
            : string.IsNullOrWhiteSpace(missingSkippedReason) ? "" : $"，缺失清理已跳过：{missingSkippedReason}";
        return new(added, preview.MovedFiles.Count, subtitleCount,
            $"云端增量已入库：新增 {added} 部，原地更新 {preview.MovedFiles.Count} 个移动/重命名文件，恢复 {restored} 个原路径文件，记录 {subtitleCount} 个外挂字幕{missingMessage}。",
            missingMarked, restored, missingSkippedReason);
    }

    public async Task<CloudScanPreviewDto> PreviewAsync(long libraryId, bool forceRefresh, CancellationToken token)
    {
        await using var db = new SqliteConnection($"Data Source={databasePath}");
        await db.OpenAsync(token);
        await using (var pragma = db.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        var (storage, connectionId, _, effectiveRoots, policy, _) = await ReadLibraryAsync(db, libraryId, token);
        if (storage != MediaLibraryStorageType.RemoteCloud)
            throw new ArgumentException("云端目录预览仅适用于 remote_cloud 媒体库。");
        if (connectionId <= 0) throw new ArgumentException("媒体库尚未关联远程连接。");
        using IDisposable scanLease = await RemoteConnectionScanLock.EnterAsync(connectionId, token);
        RemoteConnectionRecord record = await connections.GetRecordAsync(connectionId, token)
            ?? throw new KeyNotFoundException("媒体库关联的远程连接不存在。");
        RemoteStorageContext context = await connections.BuildContextAsync(record, policy, token, forceRefresh ? 500 : 300);
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await settings.ReadNetworkAsync());

        var files = new List<CloudDiscoveredFile>();
        var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subtitles = new List<CloudDiscoveredFile>();
        var seenSubtitlePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errorDetails = new List<string>();
        int directoryErrors = 0;
        bool rateLimited = false;
        bool limitReached = false;
        string pauseReason = "";
        async Task WalkAsync(string path, int depth)
        {
            if (depth > 8) { limitReached = true; return; }
            if (files.Count >= 5000) { limitReached = true; return; }
            try {
                for (int pageNumber = 1; files.Count < 5000; pageNumber++) {
                    RemoteDirectoryPage page = await provider.ListAsync(context, path, pageNumber, 200, forceRefresh, token);
                    if (page.Entries.Count == 0) break;
                    if (pageNumber >= 100) limitReached = true;
                    foreach (RemoteDirectoryEntry entry in page.Entries.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)) {
                        if (entry.IsDirectory) {
                            if (!IsIgnoredDirectory(entry.Name)) await WalkAsync(entry.Path, depth + 1);
                        } else if (entry.Size <= 0 || entry.Name.EndsWith(".aria2", StringComparison.OrdinalIgnoreCase)) {
                            continue;
                        } else if (IsVideo(entry.Name) && entry.Size >= 1024 * 1024) {
                            if (seenFilePaths.Add(NormalizeCloudRoot(entry.Path)))
                                files.Add(new(entry.Path, entry.Name, entry.Size));
                        } else if (IsSubtitle(entry.Name)) {
                            // Scanning records only the relative path/name; no
                            // subtitle byte is pulled until the user plays the movie.
                            if (seenSubtitlePaths.Add(NormalizeCloudRoot(entry.Path)))
                                subtitles.Add(new(entry.Path, entry.Name, entry.Size));
                        }
                        if (files.Count >= 5000) { limitReached = true; break; }
                    }
                    if (files.Count >= 5000) break;
                    // Providers may return a short final page or a page whose
                    // Total includes non-video entries; use both signals.
                    if (!ShouldReadNextPage(pageNumber, page.PageSize, page.Entries.Count, page.Total, files.Count)) break;
                }
            } catch (RemoteRateLimitException error) {
                rateLimited = true;
                pauseReason = error.Message;
                directoryErrors++;
                errorDetails.Add($"{path}: {RemoteConnectionService.SafeError(error)}");
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) {
                directoryErrors++;
                // Keep a few sanitized samples so the task log tells the user
                // exactly which path failed and why (HTTP status / OpenList error).
                if (errorDetails.Count < 5)
                    errorDetails.Add($"{path}: {RemoteConnectionService.SafeError(error)}");
            }
        }
        foreach (string rootPath in effectiveRoots) {
            if (rateLimited || files.Count >= 5000) break;
            await WalkAsync(rootPath, 0);
        }

        var existing = new List<CloudExistingFile>();
        await using (var command = db.CreateCommand()) {
            command.CommandText = """
                SELECT f.Id,f.MovieId,f.FilePath,f.FileName,f.FileSize,COALESCE(m.Code,''),COALESCE(f.ExistsState,'')
                  FROM MediaFiles f LEFT JOIN Movies m ON m.Id=f.MovieId
                 WHERE f.LibraryId=$library AND f.MediaType='Video'
                """;
            command.Parameters.AddWithValueSafe("$library", libraryId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                existing.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt64(4), reader.GetString(5),
                    string.Equals(reader.GetString(6), "Missing", StringComparison.OrdinalIgnoreCase)));
        }
        var inRootExisting = existing.Where(item => effectiveRoots.Any(r => IsPathUnderRoot(r, item.Path))).ToList();
        var outOfRootExisting = existing.Where(item => !effectiveRoots.Any(r => IsPathUnderRoot(r, item.Path))).ToList();
        CloudScanPlan plan = CloudScanReconciliation.BuildPlan(inRootExisting, files);
        bool complete = !rateLimited && !limitReached && directoryErrors == 0 && files.Count < 5000;
        CloudCleanupGuardResult cleanup = CloudScanReconciliation.CanCleanup(
            complete, directoryErrors, rateLimited, rootAccessible: true, rootEmpty: files.Count == 0,
            existingCount: inRootExisting.Count, missingCount: plan.Missing.Count,
            allowEmptySmallLibrary: forceRefresh && inRootExisting.Count < 10);
        string message = rateLimited ? pauseReason
            : limitReached ? "云端扫描已达到 5000 文件或 100 页上限，本次保留现有记录并跳过缺失对账。"
            : !complete ? (errorDetails.Count > 0
                ? $"云端目录未完整读取（{directoryErrors} 个目录失败），已保留新增项并跳过删除清理。首个错误：{errorDetails[0]}"
                : "云端目录未完整读取，已保留新增项并跳过删除清理。")
            : cleanup.Allowed ? "云端目录预览完成。" : cleanup.Reason;
        return new(libraryId, complete, directoryErrors, rateLimited, message, inRootExisting.Count,
            plan.Added.Count, plan.Unchanged.Count, plan.Moved.Count, plan.Missing.Count,
            cleanup.Allowed, cleanup.Reason,
            plan.Added.Take(10).Select(item => item.Path).ToArray(),
            plan.Moved.Take(10).Select(item => $"{item.Existing.Path} → {item.Discovered.Path}").ToArray(),
            plan.Added,
            plan.Moved,
            subtitles,
            plan.Missing,
            plan.Restored?.Count ?? 0,
            plan.Restored,
            outOfRootExisting);
    }

    private static async Task<(MediaLibraryStorageType Storage, long ConnectionId, string Root, IReadOnlyList<string> EffectiveRoots,
        RemoteNetworkPolicy Policy, LibraryType LibraryType)> ReadLibraryAsync(
        SqliteConnection db, long libraryId, CancellationToken token)
    {
        bool hasFolderColumn = await HasColumnAsync(db, "Libraries", "IsFolder", token);
        await using var command = db.CreateCommand();
        command.CommandText = $"""
            SELECT COALESCE(StorageType,'local'),COALESCE(RemoteConnectionId,0),COALESCE(RemoteRootPath,''),
                   COALESCE(NetworkPolicy,'direct'),COALESCE(LibraryType,'Standard'),{(hasFolderColumn ? "COALESCE(IsFolder,0)" : "0")}
              FROM Libraries WHERE Id=$id
            """;
        command.Parameters.AddWithValueSafe("$id", libraryId);
        string storageRaw;
        long connectionId;
        string root;
        string networkPolicyRaw;
        int isFolder;
        string libraryTypeRaw;
        await using (var reader = await command.ExecuteReaderAsync(token)) {
            if (!await reader.ReadAsync(token)) throw new KeyNotFoundException("媒体库不存在。");
            storageRaw = reader.GetString(0);
            connectionId = reader.GetInt64(1);
            root = reader.GetString(2);
            networkPolicyRaw = reader.GetString(3);
            libraryTypeRaw = reader.GetString(4);
            isFolder = (int)reader.GetInt64(5);
        }
        var effectiveRoots = new List<string>();
        if (await TableExistsAsync(db, "LibraryFolders", token)) {
            await using var folderCmd = db.CreateCommand();
            folderCmd.CommandText = "SELECT FolderPath FROM LibraryFolders WHERE LibraryId=$id AND IsEnabled=1 ORDER BY Id";
            folderCmd.Parameters.AddWithValueSafe("$id", libraryId);
            await using var folderReader = await folderCmd.ExecuteReaderAsync(token);
            while (await folderReader.ReadAsync(token)) {
                string fp = folderReader.IsDBNull(0) ? "" : folderReader.GetString(0);
                if (!string.IsNullOrWhiteSpace(fp)) {
                    string norm = NormalizeCloudRoot(fp);
                    if (!effectiveRoots.Contains(norm, StringComparer.OrdinalIgnoreCase))
                        effectiveRoots.Add(norm);
                }
            }
        }
        if (effectiveRoots.Count == 0) {
            if (string.IsNullOrWhiteSpace(root)) {
                if (await TableExistsAsync(db, "RemoteConnections", token)) {
                    await using var connectionRoot = db.CreateCommand();
                    connectionRoot.CommandText = "SELECT COALESCE(RootPath,'') FROM RemoteConnections WHERE Id=$id";
                    connectionRoot.Parameters.AddWithValueSafe("$id", connectionId);
                    root = Convert.ToString(await connectionRoot.ExecuteScalarAsync(token)) ?? "";
                }
            }
            effectiveRoots.Add(NormalizeCloudRoot(root));
        }
        LibraryType libraryType = MediaLibraryType.ResolveEffectiveType(libraryTypeRaw, isFolder == 1, isReadOnlySidecar: false);
        return (CloudLibraryPolicy.ParseStorageType(storageRaw), connectionId, root,
            effectiveRoots, CloudLibraryPolicy.ParseNetworkPolicy(networkPolicyRaw), libraryType);
    }

    internal static async Task<int> MarkMissingAsync(SqliteConnection db, SqliteTransaction tx,
        IReadOnlyList<CloudExistingFile> files, CancellationToken token)
    {
        int marked = 0;
        foreach (CloudExistingFile missing in files) {
            await using var mark = db.CreateCommand();
            mark.Transaction = tx;
            mark.CommandText = "UPDATE MediaFiles SET ExistsState='Missing',UpdatedAt=$at WHERE Id=$id AND COALESCE(ExistsState,'')<>'Missing'";
            mark.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            mark.Parameters.AddWithValueSafe("$id", missing.MediaFileId);
            if (await mark.ExecuteNonQueryAsync(token) == 1) marked++;
        }
        return marked;
    }

    internal static string NormalizeCloudRoot(string? path)
    {
        string normalized = (path ?? "").Replace('\\', '/').Trim();
        if (normalized.Length == 0) return "/";
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    internal static string ComputeFolderRelativePath(string effectiveRoot, string filePath)
    {
        string root = NormalizeCloudRoot(effectiveRoot);
        string file = (filePath ?? "").Replace('\\', '/').Trim();
        if (root == "/" || root.Length == 0) return file.TrimStart('/');
        if (file.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return file[(root.Length + 1)..];
        return Path.GetFileName(file);
    }

    internal static bool IsPathUnderRoot(string effectiveRoot, string filePath)
    {
        string root = NormalizeCloudRoot(effectiveRoot);
        string file = NormalizeCloudRoot(filePath);
        if (root == "/") return true;
        return file.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
            || file.Equals(root, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ShouldReadNextPage(int pageNumber, int pageSize, int entries, long total, int fileCount)
    {
        if (fileCount >= 5000 || entries == 0) return false;
        // WebDAV and single-page providers advertise the whole directory in
        // one response; a full page equal to Total must never ask for page 2.
        if (total > 0 && entries >= total) return false;
        int size = Math.Max(1, pageSize);
        // Some OpenList deployments return a short intermediate page but still
        // expose the real total. A short page is authoritative only when the
        // advertised total does not point at another page.
        if (entries < size)
            return total > (long)pageNumber * size && pageNumber < 100;
        if (total > 0 && (long)pageNumber * size >= total) return false;
        return pageNumber < 100; // defensive cap: 20,000 entries per directory
    }

    private static bool IsIgnoredDirectory(string name) =>
        name.Equals("#recycle", StringComparison.OrdinalIgnoreCase)
        || name.Equals("@eaDir", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".Trash", StringComparison.OrdinalIgnoreCase)
        || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);

    private static string SubtitleDirectory(string path)
    {
        string normalized = (path ?? "").Replace('\\', '/').TrimEnd('/');
        int slash = normalized.LastIndexOf('/');
        return slash < 0 ? "" : normalized[..slash].TrimEnd('/');
    }

    private static bool IsSubtitle(string name)
    {
        string extension = Path.GetExtension(name);
        return extension.Equals(".srt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ass", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ssa", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vtt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVideo(string name)
    {
        string extension = Path.GetExtension(name);
        return extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m4v", StringComparison.OrdinalIgnoreCase) || extension.Equals(".avi", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".webm", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ts", StringComparison.OrdinalIgnoreCase) || extension.Equals(".m2ts", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".wmv", StringComparison.OrdinalIgnoreCase) || extension.Equals(".flv", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".rmvb", StringComparison.OrdinalIgnoreCase) || extension.Equals(".mpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mpeg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".vob", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".iso", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> HasColumnAsync(SqliteConnection db, string table, string column, CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$column";
        command.Parameters.AddWithValueSafe("$table", table);
        command.Parameters.AddWithValueSafe("$column", column);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L) > 0;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection db, string table, CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$table";
        command.Parameters.AddWithValueSafe("$table", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L) > 0;
    }
}
