using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalMediaManager.Bridge;

public sealed record SidecarImportOptionsCommand(
    long? LibraryId = null,
    IReadOnlyList<long>? MovieIds = null,
    bool ImportNfo = true,
    bool ImportImages = true,
    bool ImportExtrafanart = true,
    bool OverwriteExisting = false);

public sealed record SidecarImportPreviewItemDto(
    long MovieId,
    string Code,
    string? Title,
    string VideoPath,
    string DirectoryPath,
    bool DedicatedFolder,
    string SourceFlavor,
    string Status,
    string Reason,
    string? NfoPath,
    string? PosterPath,
    string? FanartPath,
    int ExtrafanartCount,
    IReadOnlyList<string> WillWriteFields,
    IReadOnlyList<string> WillWriteImages,
    IReadOnlyList<string> SkippedReasons);

public sealed record SidecarImportPreviewCountsDto(
    int ScannedMovies,
    int ReadyMovies,
    int SkippedMovies,
    int ConflictMovies,
    int NfoMatchedCount,
    int PosterMatchedCount,
    int FanartMatchedCount,
    int ExtrafanartMatchedCount);

public sealed record SidecarImportPreviewDto(
    string ConfirmationToken,
    SidecarImportOptionsCommand Options,
    SidecarImportPreviewCountsDto Counts,
    IReadOnlyList<SidecarImportPreviewItemDto> Items,
    bool ItemsTruncated,
    IReadOnlyList<string> Warnings,
    string CreatedAt);

public sealed record SidecarImportExecuteCommand(string ConfirmationToken);

public sealed record SidecarImportLaunchResult(long TaskId, string Status, int TotalItems, string Message);

public sealed record SidecarImportTaskStatusDto(
    long TaskId,
    string Status,
    string Stage,
    double Progress,
    int TotalItems,
    int CompletedItems,
    int ImportedCount,
    int SkippedCount,
    int FailedCount,
    string? ResultSummary,
    string? ErrorMessage,
    IReadOnlyList<string> Warnings,
    string CreatedAt,
    string? CompletedAt);

public sealed class LocalSidecarImportService(
    string databasePath,
    MediaStoragePathResolver pathResolver,
    MetadataWriteService writer,
    MetadataHealthAnalysisService health,
    TaskLogService logs) : BackgroundService
{
    private const string TaskType = "SidecarImport";
    private const int MaxPreviewItemsReturned = 500;
    private const int MaxExtrafanartPerMovie = 20;
    private static readonly TimeSpan PlanTtl = TimeSpan.FromMinutes(30);
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];
    private static readonly string[] ActiveStates = ["Pending", "Running", "Preparing", "Retrying"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, CachedPlan> cachedPlans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, ExecutionPlan> taskPlans = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();

    private sealed record MovieScanRow(
        long Id,
        string Code,
        string? Title,
        string? OriginalTitle,
        string? Description,
        string? ReleaseDate,
        int DurationSeconds,
        double? ProviderRating,
        string? NfoPath,
        string UpdatedAt,
        string VideoPath,
        string FileName,
        bool HasDirector,
        bool HasStudio,
        bool HasSeries,
        bool HasActors,
        bool HasGenres);

    private sealed record DirectorySnapshot(
        string DirectoryPath,
        IReadOnlyList<string> TopFiles,
        IReadOnlyList<string> ExtrafanartFiles);

    private sealed record PlannedMovieWork(
        MovieScanRow Movie,
        bool DedicatedFolder,
        string SourceFlavor,
        string? NfoPath,
        NfoData? NfoData,
        string? PosterPath,
        string? FanartPath,
        IReadOnlyList<string> ExtrafanartPaths,
        IReadOnlyList<string> WillWriteFields,
        IReadOnlyList<string> WillWriteImages);

    private sealed record ExecutionPlan(
        SidecarImportOptionsCommand Options,
        IReadOnlyList<PlannedMovieWork> ReadyItems,
        int ScannedMovies,
        int SkippedMovies,
        int ConflictMovies);

    private sealed record CachedPlan(string Token, ExecutionPlan Plan, DateTimeOffset ExpiresAt);

    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);

    internal Task SignalCancellation(long id) =>
        cancellations.TryGetValue(id, out CancellationTokenSource? source) ? source.CancelAsync() : Task.CompletedTask;

    public async Task<SidecarImportPreviewDto> PreviewAsync(SidecarImportOptionsCommand command, CancellationToken cancellationToken = default)
    {
        SidecarImportOptionsCommand options = NormalizeOptions(command);
        PruneExpiredPlans();

        (ExecutionPlan plan, List<SidecarImportPreviewItemDto> previewItems, List<string> warnings,
            int nfoMatched, int posterMatched, int fanartMatched, int extrafanartMatched) = await BuildPlanAsync(options, cancellationToken);

        string confirmationToken = ComputeToken(options, plan.ReadyItems);
        cachedPlans[confirmationToken] = new(confirmationToken, plan, DateTimeOffset.UtcNow.Add(PlanTtl));

        bool truncated = previewItems.Count > MaxPreviewItemsReturned;
        IReadOnlyList<SidecarImportPreviewItemDto> visibleItems = truncated
            ? previewItems.Take(MaxPreviewItemsReturned).ToArray()
            : previewItems;

        return new(
            confirmationToken,
            options,
            new(plan.ScannedMovies, plan.ReadyItems.Count, plan.SkippedMovies, plan.ConflictMovies,
                nfoMatched, posterMatched, fanartMatched, extrafanartMatched),
            visibleItems,
            truncated,
            warnings.Distinct().ToArray(),
            Now());
    }

    public async Task<SidecarImportLaunchResult?> EnqueueAutoImportForLibraryAsync(long libraryId, CancellationToken cancellationToken = default)
    {
        if (libraryId <= 0) return null;
        var options = NormalizeOptions(new SidecarImportOptionsCommand(
            LibraryId: libraryId,
            ImportNfo: true,
            ImportImages: true,
            ImportExtrafanart: true,
            OverwriteExisting: false));
        (ExecutionPlan plan, _, _, _, _, _, _) = await BuildPlanAsync(options, cancellationToken);
        if (plan.ReadyItems.Count == 0) return null;

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        long existingTaskId = await ScalarLongAsync(connection, null,
            $"SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType='{TaskType}' AND Status IN ('Pending','Running','Preparing','Retrying') AND (CAST(COALESCE(json_extract(PayloadJson,'$.libraryId'),json_extract(PayloadJson,'$.LibraryId'),0) AS INTEGER)=$libraryId OR (json_extract(PayloadJson,'$.libraryId') IS NULL AND json_extract(PayloadJson,'$.LibraryId') IS NULL))",
            cancellationToken, ("$libraryId", libraryId));
        if (existingTaskId > 0) return null;

        string compactPayload = JsonSerializer.Serialize(new {
            LibraryId = options.LibraryId,
            options,
            ReadyCount = plan.ReadyItems.Count,
            MovieIds = plan.ReadyItems.Select(item => item.Movie.Id).Take(500).ToArray(),
        }, JsonOptions);
        string at = Now();
        long taskId = await InsertIdAsync(connection, null, """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
            VALUES('SidecarImport','Pending','Pending',0,$total,0,$payload,$at,$at);
            SELECT last_insert_rowid();
            """, cancellationToken, ("$total", plan.ReadyItems.Count), ("$payload", compactPayload), ("$at", at));

        taskPlans[taskId] = plan;
        await logs.WriteAsync(taskId, "Info", $"媒体库扫描完成，已自动排队导入本地 NFO 与图片：共 {plan.ReadyItems.Count} 部影片（仅读取本地资料，不改动源视频文件）。", cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.SidecarImport);
        return new(taskId, "Pending", plan.ReadyItems.Count, $"已自动创建本地资料导入任务（共 {plan.ReadyItems.Count} 部）。");
    }

    private async Task<(ExecutionPlan Plan, List<SidecarImportPreviewItemDto> PreviewItems, List<string> Warnings,
        int NfoMatched, int PosterMatched, int FanartMatched, int ExtrafanartMatched)> BuildPlanAsync(
        SidecarImportOptionsCommand options, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        List<MovieScanRow> movies = await ReadCandidateMoviesAsync(connection, options, cancellationToken);

        // Determine per-directory ownership so shared/flat folders never steal generic movie.nfo or poster.jpg.
        Dictionary<string, HashSet<long>> folderMovieIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (MovieScanRow movie in movies) {
            string dir = Path.GetDirectoryName(movie.VideoPath) ?? string.Empty;
            if (!folderMovieIds.TryGetValue(dir, out HashSet<long>? ids)) {
                ids = [];
                folderMovieIds[dir] = ids;
            }
            ids.Add(movie.Id);
        }

        // Also count other Video files tracked in MediaFiles in those same folders (across libraries) so a filter by MovieIds still respects shared folders.
        Dictionary<string, HashSet<long>> allFolderMovieIds = await ReadFolderVideoCountsAsync(connection, folderMovieIds.Keys, cancellationToken);

        Dictionary<long, HashSet<string>> manualLocks = await ReadManualLocksByMovieAsync(connection, cancellationToken);
        Dictionary<long, HashSet<string>> protectedImageTypes = await ReadProtectedImageTypesAsync(connection, cancellationToken);
        Dictionary<long, HashSet<string>> existingImageTypes = await ReadValidImageTypesAsync(connection, cancellationToken);
        HashSet<string> lockedNfoPaths = await ReadProtectedNfoPathsAsync(connection, cancellationToken);

        var dirCache = new Dictionary<string, DirectorySnapshot>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var previewItems = new List<SidecarImportPreviewItemDto>(movies.Count);
        var readyWork = new List<PlannedMovieWork>();

        int readyCount = 0;
        int skippedCount = 0;
        int conflictCount = 0;
        int nfoMatched = 0;
        int posterMatched = 0;
        int fanartMatched = 0;
        int extrafanartMatched = 0;

        foreach (MovieScanRow movie in movies) {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = Path.GetDirectoryName(movie.VideoPath) ?? string.Empty;
            bool dedicatedFolder = allFolderMovieIds.TryGetValue(directory, out HashSet<long>? allIds)
                ? allIds.Count <= 1
                : folderMovieIds.GetValueOrDefault(directory)?.Count <= 1;

            DirectorySnapshot snapshot = GetSnapshot(directory, options.ImportExtrafanart, dirCache, warnings);
            string videoStem = Path.GetFileNameWithoutExtension(movie.FileName);
            string codeStem = MetadataNamingPolicy.NormalizeMovieNumber(movie.Code, movie.Id);

            string? matchedNfo = options.ImportNfo
                ? MatchNfo(snapshot.TopFiles, videoStem, codeStem, dedicatedFolder)
                : null;
            string? matchedPoster = options.ImportImages
                ? MatchPoster(snapshot.TopFiles, videoStem, codeStem, dedicatedFolder)
                : null;
            string? matchedFanart = options.ImportImages
                ? MatchFanart(snapshot.TopFiles, videoStem, codeStem, dedicatedFolder, matchedPoster)
                : null;
            string[] matchedExtra = options.ImportImages && options.ImportExtrafanart && dedicatedFolder
                ? snapshot.ExtrafanartFiles.Take(MaxExtrafanartPerMovie).ToArray()
                : [];

            if (matchedNfo is not null) nfoMatched++;
            if (matchedPoster is not null) posterMatched++;
            if (matchedFanart is not null) fanartMatched++;
            if (matchedExtra.Length > 0) extrafanartMatched += matchedExtra.Length;

            if (matchedNfo is null && matchedPoster is null && matchedFanart is null && matchedExtra.Length == 0) {
                skippedCount++;
                previewItems.Add(new(
                    movie.Id, movie.Code, movie.Title, movie.VideoPath, directory, dedicatedFolder,
                    "未发现附属文件", "Skipped", "目录中未找到匹配的 NFO 或图片文件（仅只读扫描）。",
                    null, null, null, 0, [], [], []));
                continue;
            }

            string sourceFlavor = matchedNfo is not null
                ? await NfoService.DetectFlavorAsync(matchedNfo, cancellationToken)
                : "Emby / Kodi";
            NfoData? parsedNfo = null;
            if (matchedNfo is not null) {
                try {
                    parsedNfo = await NfoService.ParseAsync(matchedNfo, cancellationToken);
                } catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) {
                    conflictCount++;
                    previewItems.Add(new(
                        movie.Id, movie.Code, movie.Title, movie.VideoPath, directory, dedicatedFolder,
                        sourceFlavor, "Conflict", $"NFO 解析失败，已跳过：{error.Message}",
                        matchedNfo, matchedPoster, matchedFanart, matchedExtra.Length, [], [], []));
                    continue;
                }
            }

            var skippedReasons = new List<string>();
            if (matchedNfo is not null && lockedNfoPaths.Contains(matchedNfo) && options.OverwriteExisting)
                skippedReasons.Add("原有 NFO 标记为 User 锁定，导入仅更新允许字段。");

            HashSet<string> movieLocks = manualLocks.GetValueOrDefault(movie.Id) ?? [];
            List<string> writableFields = parsedNfo is not null
                ? ComputeWritableFields(movie, parsedNfo, movieLocks, options.OverwriteExisting, skippedReasons)
                : [];

            HashSet<string> lockedImgs = protectedImageTypes.GetValueOrDefault(movie.Id) ?? [];
            HashSet<string> existingImgs = existingImageTypes.GetValueOrDefault(movie.Id) ?? [];
            var writableImages = new List<string>();
            if (matchedPoster is not null) {
                if (lockedImgs.Contains("Poster")) skippedReasons.Add("Poster 已被用户锁定");
                else if (!options.OverwriteExisting && existingImgs.Contains("Poster")) skippedReasons.Add("已有有效 Poster");
                else writableImages.Add("Poster");
            }
            if (matchedFanart is not null) {
                if (lockedImgs.Contains("Fanart")) skippedReasons.Add("Fanart 已被用户锁定");
                else if (!options.OverwriteExisting && existingImgs.Contains("Fanart")) skippedReasons.Add("已有有效 Fanart");
                else writableImages.Add("Fanart");
            }
            if (matchedExtra.Length > 0) {
                if (lockedImgs.Contains("Preview")) skippedReasons.Add("Preview 已被用户锁定");
                else if (!options.OverwriteExisting && existingImgs.Contains("Preview")) skippedReasons.Add("已有有效 Preview");
                else writableImages.Add($"Preview x{matchedExtra.Length}");
            }

            if (writableFields.Count == 0 && writableImages.Count == 0 && matchedNfo is null) {
                skippedCount++;
                previewItems.Add(new(
                    movie.Id, movie.Code, movie.Title, movie.VideoPath, directory, dedicatedFolder,
                    sourceFlavor, "Skipped",
                    skippedReasons.Count > 0 ? string.Join("；", skippedReasons) : "已有资料完整，无需导入。",
                    matchedNfo, matchedPoster, matchedFanart, matchedExtra.Length, [], [], skippedReasons));
                continue;
            }

            if (writableFields.Count == 0 && writableImages.Count == 0 && !string.IsNullOrWhiteSpace(movie.NfoPath)) {
                skippedCount++;
                previewItems.Add(new(
                    movie.Id, movie.Code, movie.Title, movie.VideoPath, directory, dedicatedFolder,
                    sourceFlavor, "Skipped",
                    skippedReasons.Count > 0 ? string.Join("；", skippedReasons) : "NFO 与图片均已存在且无需覆盖。",
                    matchedNfo, matchedPoster, matchedFanart, matchedExtra.Length, [], [], skippedReasons));
                continue;
            }

            readyCount++;
            string reason = writableFields.Count > 0 || writableImages.Count > 0
                ? $"准备导入：{string.Join("、", writableFields.Concat(writableImages))}"
                : "仅登记 NFO 关联（不覆盖字段）";
            previewItems.Add(new(
                movie.Id, movie.Code, movie.Title, movie.VideoPath, directory, dedicatedFolder,
                sourceFlavor, "Ready", reason,
                matchedNfo, matchedPoster, matchedFanart, matchedExtra.Length, writableFields, writableImages, skippedReasons));

            readyWork.Add(new(
                movie,
                dedicatedFolder,
                sourceFlavor,
                matchedNfo,
                parsedNfo,
                writableImages.Contains("Poster") ? matchedPoster : null,
                writableImages.Contains("Fanart") ? matchedFanart : null,
                writableImages.Any(w => w.StartsWith("Preview", StringComparison.Ordinal)) ? matchedExtra : [],
                writableFields,
                writableImages));
        }

        warnings.Add("全程对原视频目录保持严格只读：原影片不复制、不移动，绝不修改或删除原目录文件；匹配到的 NFO（完整保留手工编辑）与图片会复制到 LMM 受控存储目录。");
        warnings.Add("用户收藏、星级评分、自定义标签与手动锁定字段将完整保留。");

        var plan = new ExecutionPlan(options, readyWork, movies.Count, skippedCount, conflictCount);
        return (plan, previewItems, warnings, nfoMatched, posterMatched, fanartMatched, extrafanartMatched);
    }

    public async Task<SidecarImportLaunchResult> ExecuteConfirmedAsync(SidecarImportExecuteCommand command, CancellationToken cancellationToken = default)
    {
        string token = (command.ConfirmationToken ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(token) || !cachedPlans.TryGetValue(token, out CachedPlan? cached) || cached.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("导入预演结果不存在或已过期，请重新扫描预演后再执行。");
        if (cached.Plan.ReadyItems.Count == 0)
            throw new InvalidOperationException("当前预演计划没有可导入的项目。");

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        long activeTaskId = await ScalarLongAsync(connection, null,
            $"SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType='{TaskType}' AND Status IN ('Pending','Running','Preparing','Retrying')",
            cancellationToken);
        if (activeTaskId > 0)
            throw new InvalidOperationException($"已有目录导入任务正在运行（任务 #{activeTaskId}）。");

        string compactPayload = JsonSerializer.Serialize(new {
            LibraryId = cached.Plan.Options.LibraryId,
            cached.Plan.Options,
            ReadyCount = cached.Plan.ReadyItems.Count,
            MovieIds = cached.Plan.ReadyItems.Select(item => item.Movie.Id).Take(500).ToArray(),
        }, JsonOptions);
        string at = Now();
        long taskId = await InsertIdAsync(connection, null, """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
            VALUES('SidecarImport','Pending','Pending',0,$total,0,$payload,$at,$at);
            SELECT last_insert_rowid();
            """, cancellationToken, ("$total", cached.Plan.ReadyItems.Count), ("$payload", compactPayload), ("$at", at));

        taskPlans[taskId] = cached.Plan;
        cachedPlans.TryRemove(token, out _);
        await logs.WriteAsync(taskId, "Info", $"已排队只读导入 MDCX/Emby 资料：共 {cached.Plan.ReadyItems.Count} 部影片。", cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.SidecarImport);
        return new(taskId, "Pending", cached.Plan.ReadyItems.Count, $"已提交目录资料导入任务（共 {cached.Plan.ReadyItems.Count} 部，源目录只读不改）。");
    }

    public async Task<SidecarImportTaskStatusDto> GetStatusAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Status,Stage,Progress,TotalItems,CompletedItems,ResultJson,ResultSummary,ErrorMessage,CreatedAt,CompletedAt FROM Tasks WHERE Id=$id AND TaskType='SidecarImport'";
        command.Parameters.AddWithValueSafe("$id", taskId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new KeyNotFoundException("未找到该目录资料导入任务。");

        string? resultJson = reader.IsDBNull(5) ? null : reader.GetString(5);
        int imported = 0, skipped = 0, failed = 0;
        IReadOnlyList<string> warnings = [];
        if (!string.IsNullOrWhiteSpace(resultJson)) {
            try {
                using JsonDocument doc = JsonDocument.Parse(resultJson);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("importedCount", out JsonElement imp)) imported = imp.GetInt32();
                if (root.TryGetProperty("skippedCount", out JsonElement skp)) skipped = skp.GetInt32();
                if (root.TryGetProperty("failedCount", out JsonElement fld)) failed = fld.GetInt32();
                if (root.TryGetProperty("warnings", out JsonElement warn) && warn.ValueKind == JsonValueKind.Array)
                    warnings = warn.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray();
            } catch { }
        }
        return new(
            taskId,
            reader.GetString(0),
            reader.GetString(1),
            reader.GetDouble(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            imported,
            skipped,
            failed,
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            warnings,
            reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    public async Task<TaskMutationResult> CancelAsync(long taskId)
    {
        if (cancellations.TryGetValue(taskId, out CancellationTokenSource? source))
            source.Cancel();
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, CancellationToken.None);
        long count = await ScalarLongAsync(connection, null, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType='SidecarImport'", CancellationToken.None, ("$id", taskId));
        if (count == 0) throw new KeyNotFoundException("未找到该目录资料导入任务。");
        await ExecuteAsync(connection, null,
            "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=COALESCE(CompletedAt,$at),UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$at", Now()), ("$id", taskId));
        taskPlans.TryRemove(taskId, out _);
        await logs.WriteAsync(taskId, "Warning", "目录资料导入任务已取消。", CancellationToken.None);
        return new(taskId, "Cancelled", "目录资料导入任务已取消。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Sidecar import worker");
        try { await SqliteBusyRetry.ExecuteAsync(RecoverInterruptedAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Sidecar import recovery skipped: {error.Message}"); }

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.SidecarImport);
                long? taskId = await SqliteBusyRetry.ExecuteAsync(ClaimNextAsync, stoppingToken);
                errorBackoff.Reset();
                if (taskId is null) {
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.SidecarImport, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
                    continue;
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[taskId.Value] = linked;
                try { await ProcessTaskAsync(taskId.Value, linked.Token); }
                finally {
                    cancellations.TryRemove(taskId.Value, out _);
                    taskPlans.TryRemove(taskId.Value, out _);
                    TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
                }
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) {
                await errorBackoff.DelayAfterFailureAsync(error, stoppingToken);
            }
        }
    }

    internal async Task<bool> RunOnePendingForTestsAsync(CancellationToken cancellationToken)
    {
        long? taskId = await ClaimNextAsync(cancellationToken);
        if (taskId is null) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellations[taskId.Value] = linked;
        try { await ProcessTaskAsync(taskId.Value, linked.Token); return true; }
        finally {
            cancellations.TryRemove(taskId.Value, out _);
            taskPlans.TryRemove(taskId.Value, out _);
        }
    }

    private async Task ProcessTaskAsync(long taskId, CancellationToken token)
    {
        if (!taskPlans.TryGetValue(taskId, out ExecutionPlan? plan)) {
            plan = await TryRebuildPlanFromTaskPayloadAsync(taskId, token);
        }
        if (plan is null) {
            await MarkFailedAsync(taskId, "导入计划缓存已失效，请重新扫描预演后执行。");
            return;
        }

        int total = plan.ReadyItems.Count;
        int completed = 0;
        int imported = 0;
        int skipped = 0;
        int failed = 0;
        var warnings = new List<string>();

        await logs.WriteAsync(taskId, "Info", $"开始只读导入 {total} 部影片的 NFO 与本地图片到 MediaStorage。", token);

        foreach (PlannedMovieWork item in plan.ReadyItems) {
            if (token.IsCancellationRequested || await IsCancellationRequestedAsync(taskId)) {
                await MarkCancelledAsync(taskId, completed, total);
                return;
            }
            try {
                await ImportSingleMovieAsync(taskId, item, plan.Options, warnings, token);
                imported++;
            } catch (OperationCanceledException) {
                await MarkCancelledAsync(taskId, completed, total);
                return;
            } catch (Exception error) {
                failed++;
                string msg = $"{item.Movie.Code}: {error.Message}";
                if (warnings.Count < 30) warnings.Add(msg);
                await logs.EnqueueDetachedAsync(taskId, "Warning", msg, token);
            }
            completed++;
            double progress = total == 0 ? 100 : Math.Round(completed * 100d / total, 2);
            await UpdateProgressAsync(taskId, total, completed, progress, "本地 NFO/图片", token);
        }

        if (imported > 0) {
            health.Invalidate();
            SmartOrganizationReader.Invalidate(databasePath);
            LibraryCacheVersion.BumpMetadata(databasePath);
        }

        string status = failed > 0 ? "CompletedWithErrors" : "Completed";
        string summary = $"只读导入完成：成功 {imported} 部，跳过 {skipped} 部，失败 {failed} 部（源目录保持只读未改）。";
        string resultJson = JsonSerializer.Serialize(new {
            importedCount = imported,
            skippedCount = skipped,
            failedCount = failed,
            warnings = warnings.Take(20).ToArray(),
        }, JsonOptions);

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, null, """
            UPDATE Tasks
               SET Status=$status, Stage='Completed', Progress=100, TotalItems=$total, CompletedItems=$completed,
                   ResultJson=$result, ResultSummary=$summary, ErrorMessage=$err, CompletedAt=$at, UpdatedAt=$at
             WHERE Id=$id
            """, token,
            ("$status", status),
            ("$total", total),
            ("$completed", completed),
            ("$result", resultJson),
            ("$summary", summary),
            ("$err", failed > 0 ? warnings.FirstOrDefault() : null),
            ("$at", Now()),
            ("$id", taskId));
        await logs.WriteAsync(taskId, failed > 0 ? "Warning" : "Info", summary, token);
    }

    private async Task ImportSingleMovieAsync(
        long taskId,
        PlannedMovieWork item,
        SidecarImportOptionsCommand options,
        List<string> warnings,
        CancellationToken token)
    {
        using var permit = await MediaMutationGuard.EnterAsync(databasePath, item.Movie.Id, [], token);
        var savedImages = new List<SavedImage>();
        var createdStoragePaths = new List<string>();

        var movieInfo = new MediaStorageMovie(item.Movie.Id, item.Movie.Code, item.NfoData?.Title ?? item.Movie.Title);

        if (item.PosterPath is not null) {
            SavedImage? img = await CopySidecarImageAsync(movieInfo, item.PosterPath, "Poster", null, item.SourceFlavor, createdStoragePaths, warnings, token);
            if (img is not null) savedImages.Add(img);
        }
        if (item.FanartPath is not null) {
            SavedImage? img = await CopySidecarImageAsync(movieInfo, item.FanartPath, "Fanart", null, item.SourceFlavor, createdStoragePaths, warnings, token);
            if (img is not null) savedImages.Add(img);
        }
        int previewIndex = 1;
        foreach (string extraPath in item.ExtrafanartPaths) {
            SavedImage? img = await CopySidecarImageAsync(movieInfo, extraPath, "Preview", previewIndex++, item.SourceFlavor, createdStoragePaths, warnings, token);
            if (img is not null) savedImages.Add(img);
        }

        NfoData? nfo = item.NfoData;
        // 方案 A：Emby/MDCX NFO 仅含 <tag> 而无 <genre> 时，自动将 <tag> 写入「来源标签」以防误判缺项，且不重复塞入「我的标签」。
        bool tagsFallbackToGenres = nfo is not null && nfo.Genres.Count == 0 && nfo.Tags.Count > 0;
        IReadOnlyList<string> importedGenres = tagsFallbackToGenres ? nfo!.Tags : (nfo?.Genres ?? []);
        string code = !string.IsNullOrWhiteSpace(item.Movie.Code)
            ? item.Movie.Code
            : (!string.IsNullOrWhiteSpace(nfo?.Code) ? nfo.Code : MetadataNamingPolicy.NormalizeMovieNumber(item.Movie.Code, item.Movie.Id));
        string providerName = item.NfoData is not null ? $"LocalSidecar/{item.SourceFlavor}" : "LocalSidecar";
        var rawMetadata = new ProviderMetadata(
            Provider: providerName,
            ExternalId: item.NfoPath ?? item.PosterPath ?? item.FanartPath ?? $"sidecar:{item.Movie.Id}",
            Code: code,
            Title: nfo?.Title,
            Description: nfo?.Plot,
            Director: nfo?.Director,
            Studio: nfo?.Studio,
            Publisher: nfo?.Publisher,
            Series: nfo?.Series.FirstOrDefault(),
            DurationSeconds: nfo?.RuntimeMinutes is > 0 ? nfo.RuntimeMinutes.Value * 60 : null,
            ReleaseDate: nfo?.ReleaseDate,
            WebUrl: null,
            Genres: importedGenres,
            Actors: nfo?.Actors ?? [],
            Images: [],
            Rating: nfo?.Rating is { } r ? (decimal)r : null,
            OriginalTitle: nfo?.OriginalTitle,
            Country: nfo?.Country);
        ProviderMetadata metadata = ProviderMetadataEvidence.Attach(
            rawMetadata,
            providerName,
            item.NfoPath ?? item.PosterPath ?? item.Movie.VideoPath,
            0.98);

        string? managedNfoPath = item.NfoPath;
        string? managedNfoHash = null;
        if (item.NfoPath is not null && item.NfoData is not null) {
            (string copiedPath, string copiedHash) = await CopySidecarNfoAsync(
                movieInfo, item.NfoPath, options.OverwriteExisting, createdStoragePaths, token);
            managedNfoPath = copiedPath;
            managedNfoHash = copiedHash;
        }

        var syncMovie = new SyncMovie(
            item.Movie.Id,
            item.Movie.Code,
            item.Movie.Title,
            item.Movie.Description,
            item.Movie.ReleaseDate,
            item.Movie.DurationSeconds,
            item.Movie.VideoPath,
            managedNfoPath ?? item.Movie.NfoPath);

        if (options.OverwriteExisting && savedImages.Count > 0) {
            await DemoteNonLockedPrimaryImagesAsync(item.Movie.Id, savedImages.Select(s => s.Type).Distinct().ToArray(), token);
        }

        await writer.ApplyAsync(
            taskId,
            syncMovie,
            metadata,
            new PreparedFiles(savedImages, managedNfoPath, createdStoragePaths),
            options.OverwriteExisting,
            token,
            markScraped: item.NfoData is not null,
            placeholderTitle: Path.GetFileNameWithoutExtension(item.Movie.FileName));

        if (managedNfoPath is not null && managedNfoHash is not null && item.NfoData is not null) {
            await RegisterSidecarNfoAndTagsAsync(
                item.Movie.Id, managedNfoPath, managedNfoHash, item.NfoData,
                options.OverwriteExisting, token, skipTagsImport: tagsFallbackToGenres);
        }

        await logs.EnqueueDetachedAsync(taskId, "Info",
            $"已导入 {code}（{item.SourceFlavor}）：图片 {savedImages.Count} 张" + (managedNfoPath is not null ? "，已复制 NFO 至受控存储（原目录只读未改）" : ""),
            token);
    }

    private async Task<SavedImage?> CopySidecarImageAsync(
        MediaStorageMovie movie,
        string sourcePath,
        string resourceType,
        int? index,
        string sourceFlavor,
        List<string> createdPaths,
        List<string> warnings,
        CancellationToken token)
    {
        if (!File.Exists(sourcePath)) return null;
        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(sourcePath, null, token);
        if (!validation.Valid) {
            if (warnings.Count < 30) warnings.Add($"{movie.Code} 跳过无效图片 {Path.GetFileName(sourcePath)}: {validation.Error}");
            return null;
        }
        string extension = ExtensionFor(validation.ContentType, Path.GetExtension(sourcePath));
        string? uniqueSuffix = validation.Sha256 is { Length: >= 8 } sha ? sha[..8] : null;
        MediaStorageResourcePath resolved = await pathResolver.ResolveForMovieAsync(movie, resourceType, extension, index, uniqueSuffix, token);
        Directory.CreateDirectory(Path.GetDirectoryName(resolved.FullPath)!);
        bool created = false;
        if (!File.Exists(resolved.FullPath)) {
            string temporary = resolved.FullPath + $".{Guid.NewGuid():N}.sidecar-part";
            try {
                await using (FileStream src = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                await using (FileStream dst = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await src.CopyToAsync(dst, token);
                File.Move(temporary, resolved.FullPath, overwrite: false);
                created = true;
                createdPaths.Add(resolved.FullPath);
            } catch {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                throw;
            }
        }
        ImageValidationResult copiedValidation = await ImageFileValidator.ValidateAsync(resolved.FullPath, validation.ContentType, token);
        if (!copiedValidation.Valid) return null;
        return new SavedImage(
            resourceType,
            resolved.FullPath,
            sourcePath,
            copiedValidation.FileSize,
            created,
            copiedValidation.Width,
            copiedValidation.Height,
            copiedValidation.ContentType,
            copiedValidation.Sha256,
            Ownership: "Provider",
            IsDerived: false,
            SourceProvider: $"LocalSidecar/{sourceFlavor}");
    }

    private async Task DemoteNonLockedPrimaryImagesAsync(long movieId, IReadOnlyList<string> types, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        string at = Now();
        foreach (string type in types) {
            await ExecuteAsync(connection, null,
                "UPDATE Images SET IsPrimary=0, UpdatedAt=$at WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'",
                token, ("$movie", movieId), ("$type", type), ("$at", at));
        }
    }

    private async Task<(string ManagedPath, string Sha256)> CopySidecarNfoAsync(
        MediaStorageMovie movie,
        string sourceNfoPath,
        bool overwriteExisting,
        List<string> createdPaths,
        CancellationToken token)
    {
        if (!File.Exists(sourceNfoPath))
            throw new FileNotFoundException($"源 NFO 文件不存在：{sourceNfoPath}", sourceNfoPath);

        byte[] sourceBytes = await File.ReadAllBytesAsync(sourceNfoPath, token);
        string sourceHash = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();

        MediaStorageResourcePath resolved = await pathResolver.ResolveForMovieAsync(movie, "NFO", ".nfo", null, null, token);
        string targetPath = resolved.FullPath;
        pathResolver.EnsureDirectoryForWrite(targetPath);

        bool targetExists = File.Exists(targetPath);
        if (targetExists) {
            byte[] existingBytes = await File.ReadAllBytesAsync(targetPath, token);
            string existingHash = Convert.ToHexString(SHA256.HashData(existingBytes)).ToLowerInvariant();
            if (existingHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                return (targetPath, sourceHash);
            if (!overwriteExisting)
                return (targetPath, existingHash);
        }

        string temporary = targetPath + $".{Guid.NewGuid():N}.nfo-part";
        try {
            await File.WriteAllBytesAsync(temporary, sourceBytes, token);
            File.Move(temporary, targetPath, overwrite: targetExists);
            if (!targetExists)
                createdPaths.Add(targetPath);
        } catch {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
        return (targetPath, sourceHash);
    }

    private async Task RegisterSidecarNfoAndTagsAsync(
        long movieId,
        string managedNfoPath,
        string hash,
        NfoData nfoData,
        bool overwriteExisting,
        CancellationToken token,
        bool skipTagsImport = false)
    {
        string at = Now();
        bool existingInsideStorage = false;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using (SqliteCommand check = connection.CreateCommand()) {
            check.CommandText = "SELECT COALESCE(NfoPath,'') FROM Movies WHERE Id=$movie";
            check.Parameters.AddWithValueSafe("$movie", movieId);
            string currentNfo = (await check.ExecuteScalarAsync(token))?.ToString() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(currentNfo))
                existingInsideStorage = await pathResolver.IsInsideMediaStorageAsync(currentNfo, token);
        }

        await using var transaction = await connection.BeginTransactionAsync(token);
        await ExecuteAsync(connection, transaction, """
            UPDATE Movies
               SET NfoPath=CASE WHEN trim(ifnull(NfoPath,''))='' OR $overwrite=1 OR $existingInsideStorage=0 THEN $path ELSE NfoPath END,
                   UpdatedAt=$at
             WHERE Id=$movie
            """, token,
            ("$movie", movieId),
            ("$path", managedNfoPath),
            ("$overwrite", overwriteExisting ? 1 : 0),
            ("$existingInsideStorage", existingInsideStorage ? 1 : 0),
            ("$at", at));

        await ExecuteAsync(connection, transaction, """
            INSERT INTO NfoDocuments(MovieId,FilePath,Ownership,IsLocked,FileHash,EncodingName,SourceProvider,LastReadAt,CreatedAt,UpdatedAt)
            VALUES($movie,$path,'User',1,$hash,'utf-8','LocalSidecar',$at,$at,$at)
            ON CONFLICT(MovieId,FilePath) DO UPDATE SET
                Ownership='User',
                IsLocked=1,
                FileHash=excluded.FileHash,
                SourceProvider=COALESCE(NfoDocuments.SourceProvider, excluded.SourceProvider),
                LastReadAt=excluded.LastReadAt,
                UpdatedAt=excluded.UpdatedAt
            """, token, ("$movie", movieId), ("$path", managedNfoPath), ("$hash", hash), ("$at", at));

        if (!skipTagsImport && nfoData.Tags.Count > 0) {
            HashSet<long> excludedTagIds = await MovieManualEditLocks.ReadExcludedTagIdsAsync(connection, transaction, movieId, token);
            foreach (string rawTag in nfoData.Tags) {
                string clean = rawTag.Trim();
                if (clean.Length == 0) continue;
                string normalized = NormalizeName(clean);
                long tagId = await ScalarLongAsync(connection, transaction,
                    "SELECT COALESCE(MAX(Id),0) FROM Tags WHERE NormalizedName=$name", token, ("$name", normalized));
                if (tagId == 0) {
                    tagId = await InsertIdAsync(connection, transaction, """
                        INSERT INTO Tags(Name,NormalizedName,Source,CreatedAt,UpdatedAt)
                        VALUES($name,$norm,'NFO',$at,$at);
                        SELECT last_insert_rowid();
                        """, token, ("$name", clean), ("$norm", normalized), ("$at", at));
                }
                if (excludedTagIds.Contains(tagId)) continue;
                await ExecuteAsync(connection, transaction,
                    "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)",
                    token, ("$movie", movieId), ("$tag", tagId), ("$at", at));
            }
        }

        await transaction.CommitAsync(token);
    }

    private static List<string> ComputeWritableFields(
        MovieScanRow movie,
        NfoData nfo,
        HashSet<string> locked,
        bool overwrite,
        List<string> skippedReasons)
    {
        var fields = new List<string>();
        void Check(string lockKey, string label, bool hasIncoming, bool currentlyMissing)
        {
            if (!hasIncoming) return;
            if (MovieManualEditLocks.IsLocked(locked, lockKey)) {
                skippedReasons.Add($"{label}已手动锁定");
                return;
            }
            if (overwrite || currentlyMissing) fields.Add(label);
        }

        string fileStem = Path.GetFileNameWithoutExtension(movie.FileName);
        bool titleIsPlaceholder = string.IsNullOrWhiteSpace(movie.Title)
            || movie.Title.Equals(movie.Code, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(fileStem) && movie.Title.Equals(fileStem, StringComparison.OrdinalIgnoreCase));
        Check("Title", "标题", !string.IsNullOrWhiteSpace(nfo.Title), titleIsPlaceholder);
        Check("OriginalTitle", "原始标题", !string.IsNullOrWhiteSpace(nfo.OriginalTitle), string.IsNullOrWhiteSpace(movie.OriginalTitle));
        Check("Description", "简介", !string.IsNullOrWhiteSpace(nfo.Plot), string.IsNullOrWhiteSpace(movie.Description));
        Check("ReleaseDate", "发行日期", !string.IsNullOrWhiteSpace(nfo.ReleaseDate), string.IsNullOrWhiteSpace(movie.ReleaseDate));
        Check("DurationSeconds", "时长", nfo.RuntimeMinutes is > 0, movie.DurationSeconds <= 0);
        Check("ProviderRating", "评分", nfo.Rating is > 0, movie.ProviderRating is null or 0);
        Check("Director", "导演", !string.IsNullOrWhiteSpace(nfo.Director), !movie.HasDirector);
        Check("Studio", "厂商", !string.IsNullOrWhiteSpace(nfo.Studio) || !string.IsNullOrWhiteSpace(nfo.Publisher), !movie.HasStudio);
        Check("Series", "系列", nfo.Series.Count > 0, !movie.HasSeries);
        bool tagsFallbackToGenres = nfo.Genres.Count == 0 && nfo.Tags.Count > 0;
        Check("Actors", "演员", nfo.Actors.Count > 0, !movie.HasActors);
        Check("Genres", "来源标签", nfo.Genres.Count > 0 || tagsFallbackToGenres, !movie.HasGenres);
        if (!tagsFallbackToGenres && nfo.Tags.Count > 0) fields.Add("我的标签");
        return fields.Distinct(StringComparer.Ordinal).ToList();
    }

    private static DirectorySnapshot GetSnapshot(
        string directory,
        bool includeExtrafanart,
        Dictionary<string, DirectorySnapshot> cache,
        List<string> warnings)
    {
        if (cache.TryGetValue(directory, out DirectorySnapshot? existing)) return existing;
        var topFiles = new List<string>();
        var extraFiles = new List<string>();
        try {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) {
                topFiles.AddRange(Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly));
                if (includeExtrafanart) {
                    foreach (string sub in Directory.EnumerateDirectories(directory)) {
                        string name = Path.GetFileName(sub).ToLowerInvariant();
                        if (name is "extrafanart" or "extrapic" or "previews" or "preview") {
                            foreach (string img in Directory.EnumerateFiles(sub, "*", SearchOption.TopDirectoryOnly)
                                .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                                extraFiles.Add(img);
                        }
                    }
                }
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            if (warnings.Count < 20) warnings.Add($"目录读取受限，已跳过：{directory}（{error.Message}）");
        }
        var snapshot = new DirectorySnapshot(directory, topFiles, extraFiles);
        cache[directory] = snapshot;
        return snapshot;
    }

    private static string? MatchNfo(IReadOnlyList<string> files, string videoStem, string codeStem, bool dedicatedFolder)
    {
        string? FindStem(string targetStem) => files.FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".nfo", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileNameWithoutExtension(f).Equals(targetStem, StringComparison.OrdinalIgnoreCase));

        return FindStem(videoStem)
            ?? (!string.IsNullOrWhiteSpace(codeStem) ? FindStem(codeStem) : null)
            ?? (dedicatedFolder ? FindStem("movie") : null);
    }

    private static string? MatchPoster(IReadOnlyList<string> files, string videoStem, string codeStem, bool dedicatedFolder)
    {
        string? FindImage(params string[] stems) => files.FirstOrDefault(f =>
            ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())
            && stems.Any(s => !string.IsNullOrWhiteSpace(s)
                && Path.GetFileNameWithoutExtension(f).Equals(s, StringComparison.OrdinalIgnoreCase)));

        string? result = FindImage($"{videoStem}-poster", $"{videoStem}-cover", videoStem);
        if (result is null && !string.IsNullOrWhiteSpace(codeStem))
            result = FindImage($"{codeStem}-poster", $"{codeStem}-cover", codeStem);
        if (result is null && dedicatedFolder)
            result = FindImage("poster", "cover", "folder");
        return result;
    }

    private static string? MatchFanart(IReadOnlyList<string> files, string videoStem, string codeStem, bool dedicatedFolder, string? chosenPoster)
    {
        string? FindImage(params string[] stems) => files.FirstOrDefault(f =>
            !string.Equals(f, chosenPoster, StringComparison.OrdinalIgnoreCase)
            && ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())
            && stems.Any(s => !string.IsNullOrWhiteSpace(s)
                && Path.GetFileNameWithoutExtension(f).Equals(s, StringComparison.OrdinalIgnoreCase)));

        string? result = FindImage(
            $"{videoStem}-fanart", $"{videoStem}-backdrop", $"{videoStem}-landscape", $"{videoStem}-thumb");
        if (result is null && !string.IsNullOrWhiteSpace(codeStem))
            result = FindImage(
                $"{codeStem}-fanart", $"{codeStem}-backdrop", $"{codeStem}-landscape", $"{codeStem}-thumb");
        if (result is null && dedicatedFolder)
            result = FindImage("fanart", "backdrop", "background", "landscape", "thumb");
        return result;
    }

    private static SidecarImportOptionsCommand NormalizeOptions(SidecarImportOptionsCommand command) => new(
        LibraryId: command.LibraryId is > 0 ? command.LibraryId : null,
        MovieIds: command.MovieIds?.Where(id => id > 0).Distinct().Take(2000).ToArray(),
        ImportNfo: command.ImportNfo,
        ImportImages: command.ImportImages,
        ImportExtrafanart: command.ImportExtrafanart,
        OverwriteExisting: command.OverwriteExisting);

    private static string ComputeToken(SidecarImportOptionsCommand options, IReadOnlyList<PlannedMovieWork> work)
    {
        var sb = new StringBuilder();
        sb.Append(options.LibraryId).Append('|')
            .Append(options.ImportNfo).Append('|')
            .Append(options.ImportImages).Append('|')
            .Append(options.ImportExtrafanart).Append('|')
            .Append(options.OverwriteExisting).Append('|');
        foreach (PlannedMovieWork item in work) {
            sb.Append(item.Movie.Id).Append(':')
                .Append(item.NfoPath ?? "").Append(':')
                .Append(item.PosterPath ?? "").Append(':')
                .Append(item.FanartPath ?? "").Append(':')
                .Append(item.ExtrafanartPaths.Count).Append(';');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private void PruneExpiredPlans()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach ((string key, CachedPlan plan) in cachedPlans)
            if (plan.ExpiresAt <= now) cachedPlans.TryRemove(key, out _);
        while (cachedPlans.Count > 8) {
            string? oldest = cachedPlans.OrderBy(p => p.Value.ExpiresAt).Select(p => p.Key).FirstOrDefault();
            if (oldest is null || !cachedPlans.TryRemove(oldest, out _)) break;
        }
    }

    private async Task<ExecutionPlan?> TryRebuildPlanFromTaskPayloadAsync(long taskId, CancellationToken token)
    {
        try {
            string? payloadJson = null;
            await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
                payloadJson = await ScalarTextAsync(connection, null, "SELECT PayloadJson FROM Tasks WHERE Id=$id", token, ("$id", taskId));
            }
            if (string.IsNullOrWhiteSpace(payloadJson)) return null;
            using JsonDocument doc = JsonDocument.Parse(payloadJson);
            if (!doc.RootElement.TryGetProperty("options", out JsonElement optEl)) return null;
            SidecarImportOptionsCommand? parsed = optEl.Deserialize<SidecarImportOptionsCommand>(JsonOptions);
            if (parsed is null) return null;
            (ExecutionPlan rebuilt, _, _, _, _, _, _) = await BuildPlanAsync(NormalizeOptions(parsed), token);
            return rebuilt;
        } catch {
            return null;
        }
    }

    private async Task<List<MovieScanRow>> ReadCandidateMoviesAsync(
        SqliteConnection connection,
        SidecarImportOptionsCommand options,
        CancellationToken token)
    {
        bool hasFolder = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsFolder", token);
        bool hasReadOnly = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", token);
        bool hasAvail = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "AvailabilityStatus", token);
        bool hasDirectors = await TableExistsAsync(connection, "MovieDirectors", token);

        string folderClause = hasFolder ? " AND COALESCE(l.IsFolder,0)=0" : string.Empty;
        string readOnlyClause = hasReadOnly ? "COALESCE(l.IsReadOnlySidecar,0)=1" : "l.LibraryType='Imported'";
        string availClause = hasAvail ? " AND COALESCE(l.AvailabilityStatus,'Online')='Online'" : string.Empty;
        string libraryClause = options.LibraryId.HasValue ? " AND l.Id=$libraryId" : string.Empty;
        string movieIdsClause = options.MovieIds is { Count: > 0 }
            ? " AND m.Id IN (SELECT value FROM json_each($movieIds))"
            : string.Empty;
        string hasDirectorExpr = hasDirectors
            ? "EXISTS(SELECT 1 FROM MovieDirectors md WHERE md.MovieId=m.Id)"
            : "0";

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT m.Id, COALESCE(m.Code,''), m.Title, m.OriginalTitle, m.Description, m.ReleaseDate,
                   COALESCE(m.DurationSeconds,0), m.ProviderRating, m.NfoPath, m.UpdatedAt,
                   mf.FilePath, COALESCE(mf.FileName,''),
                   {hasDirectorExpr},
                   EXISTS(SELECT 1 FROM MovieStudios ms WHERE ms.MovieId=m.Id),
                   EXISTS(SELECT 1 FROM MovieSeries ms2 WHERE ms2.MovieId=m.Id),
                   EXISTS(SELECT 1 FROM MovieActors ma WHERE ma.MovieId=m.Id),
                   EXISTS(SELECT 1 FROM MovieGenres mg WHERE mg.MovieId=m.Id)
              FROM Movies m
              JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
              JOIN Libraries l ON l.Id=mf.LibraryId
             WHERE l.IsEnabled=1 AND ((l.LibraryType IN ('Standard','General'){folderClause}) OR ({readOnlyClause})){availClause}{libraryClause}{movieIdsClause}
             ORDER BY m.Id
            """;
        if (options.LibraryId.HasValue) command.Parameters.AddWithValueSafe("$libraryId", options.LibraryId.Value);
        if (options.MovieIds is { Count: > 0 }) command.Parameters.AddWithValueSafe("$movieIds", JsonSerializer.Serialize(options.MovieIds));

        var list = new List<MovieScanRow>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            list.Add(new(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetDouble(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetString(11),
                reader.GetInt64(12) > 0,
                reader.GetInt64(13) > 0,
                reader.GetInt64(14) > 0,
                reader.GetInt64(15) > 0,
                reader.GetInt64(16) > 0));
        }
        return list;
    }

    private static async Task<Dictionary<string, HashSet<long>>> ReadFolderVideoCountsAsync(
        SqliteConnection connection,
        IEnumerable<string> directories,
        CancellationToken token)
    {
        var wanted = directories.Where(d => !string.IsNullOrWhiteSpace(d)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return map;
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT MovieId, FilePath FROM MediaFiles WHERE MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing' AND trim(COALESCE(FilePath,''))<>''";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            long movieId = reader.GetInt64(0);
            string dir = Path.GetDirectoryName(reader.GetString(1)) ?? string.Empty;
            if (!wanted.Contains(dir)) continue;
            if (!map.TryGetValue(dir, out HashSet<long>? ids)) {
                ids = [];
                map[dir] = ids;
            }
            ids.Add(movieId);
        }
        return map;
    }

    private static async Task<Dictionary<long, HashSet<string>>> ReadManualLocksByMovieAsync(SqliteConnection connection, CancellationToken token)
    {
        var map = new Dictionary<long, HashSet<string>>();
        if (!await TableExistsAsync(connection, "MovieManualEdits", token)) return map;
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT MovieId, FieldName FROM MovieManualEdits";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            long movieId = reader.GetInt64(0);
            if (!map.TryGetValue(movieId, out HashSet<string>? fields)) {
                fields = new(StringComparer.OrdinalIgnoreCase);
                map[movieId] = fields;
            }
            fields.Add(reader.GetString(1));
        }
        return map;
    }

    private static async Task<Dictionary<long, HashSet<string>>> ReadProtectedImageTypesAsync(SqliteConnection connection, CancellationToken token)
    {
        var map = new Dictionary<long, HashSet<string>>();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT MovieId, ImageType FROM Images WHERE MovieId IS NOT NULL AND ActorId IS NULL AND (IsLocked=1 OR Ownership='User')";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            long movieId = reader.GetInt64(0);
            if (!map.TryGetValue(movieId, out HashSet<string>? types)) {
                types = new(StringComparer.OrdinalIgnoreCase);
                map[movieId] = types;
            }
            types.Add(reader.GetString(1));
        }
        return map;
    }

    private static async Task<Dictionary<long, HashSet<string>>> ReadValidImageTypesAsync(SqliteConnection connection, CancellationToken token)
    {
        var map = new Dictionary<long, HashSet<string>>();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT MovieId, ImageType FROM Images WHERE MovieId IS NOT NULL AND ActorId IS NULL AND trim(COALESCE(FilePath,''))<>''";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            long movieId = reader.GetInt64(0);
            if (!map.TryGetValue(movieId, out HashSet<string>? types)) {
                types = new(StringComparer.OrdinalIgnoreCase);
                map[movieId] = types;
            }
            types.Add(reader.GetString(1));
        }
        return map;
    }

    private static async Task<HashSet<string>> ReadProtectedNfoPathsAsync(SqliteConnection connection, CancellationToken token)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!await TableExistsAsync(connection, "NfoDocuments", token)) return set;
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT FilePath FROM NfoDocuments WHERE IsLocked=1 OR Ownership='User'";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) set.Add(reader.GetString(0));
        return set;
    }

    private async Task<long?> ClaimNextAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        long id = await ScalarLongAsync(connection, null,
            "SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType='SidecarImport' AND Status='Pending'", token);
        if (id == 0) return null;
        string at = Now();
        await ExecuteAsync(connection, null,
            "UPDATE Tasks SET Status='Running', Stage='Running', StartedAt=COALESCE(StartedAt,$at), UpdatedAt=$at WHERE Id=$id AND Status='Pending'",
            token, ("$at", at), ("$id", id));
        return id;
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, null,
            "UPDATE Tasks SET Status='Failed', Stage='Failed', ErrorMessage='上次目录导入因服务重启中断，请重新扫描预演后执行（原目录未被修改）。', CompletedAt=$at, UpdatedAt=$at WHERE TaskType='SidecarImport' AND Status IN ('Pending','Running','Preparing','Retrying')",
            token, ("$at", Now()));
    }

    private async Task<bool> IsCancellationRequestedAsync(long taskId)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, CancellationToken.None);
        string? status = await ScalarTextAsync(connection, null, "SELECT Status FROM Tasks WHERE Id=$id", CancellationToken.None, ("$id", taskId));
        return status == "Cancelled";
    }

    private async Task UpdateProgressAsync(long taskId, int total, int completed, double progress, string provider, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, null,
            "UPDATE Tasks SET TotalItems=$total, CompletedItems=$completed, Progress=$progress, Provider=$provider, UpdatedAt=$at WHERE Id=$id",
            token, ("$total", total), ("$completed", completed), ("$progress", progress), ("$provider", provider), ("$at", Now()), ("$id", taskId));
    }

    private async Task MarkCancelledAsync(long taskId, int completed, int total)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, CancellationToken.None);
        await ExecuteAsync(connection, null,
            "UPDATE Tasks SET Status='Cancelled', Stage='Cancelled', CompletedItems=$completed, TotalItems=$total, CompletedAt=$at, UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$completed", completed), ("$total", total), ("$at", Now()), ("$id", taskId));
        await logs.WriteAsync(taskId, "Warning", $"目录资料导入已取消（已处理 {completed}/{total}）。", CancellationToken.None);
    }

    private async Task MarkFailedAsync(long taskId, string message)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, CancellationToken.None);
        await ExecuteAsync(connection, null,
            "UPDATE Tasks SET Status='Failed', Stage='Failed', ErrorMessage=$err, CompletedAt=$at, UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$err", message), ("$at", Now()), ("$id", taskId));
        await logs.WriteAsync(taskId, "Error", message, CancellationToken.None);
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token) =>
        await SqlitePriority.OpenAsync(databasePath, mode, token);

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string name, CancellationToken token) =>
        await ScalarLongAsync(connection, null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name", token, ("$name", name)) > 0;

    private static async Task ExecuteAsync(SqliteConnection connection, System.Data.Common.DbTransaction? tx, string sql, CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction?)tx;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> InsertIdAsync(SqliteConnection connection, System.Data.Common.DbTransaction? tx, string sql, CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction?)tx;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L, CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, System.Data.Common.DbTransaction? tx, string sql, CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction?)tx;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L, CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, System.Data.Common.DbTransaction? tx, string sql, CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction?)tx;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync(token))?.ToString();
    }

    private static string ExtensionFor(string? contentType, string fallbackExt) => contentType switch {
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "image/jpeg" => ".jpg",
        _ => string.IsNullOrWhiteSpace(fallbackExt) ? ".jpg" : fallbackExt.ToLowerInvariant(),
    };

    private static string NormalizeName(string value) =>
        string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
}
