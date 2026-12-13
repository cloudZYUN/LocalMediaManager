using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalMediaManager.Bridge;

public sealed record StorageLayoutMigrationPreviewCommand(
    long LibraryId,
    string TargetMode,
    bool IncludeVideos = true);

public sealed record StorageLayoutMigrationItemPreviewDto(
    long MovieId,
    string Code,
    string Title,
    string Action,
    bool HasConflict,
    string? Conflict,
    IReadOnlyList<string> SampleMoves,
    int AutoMergedAssets = 0);

public sealed record StorageLayoutMigrationPreviewDto(
    long LibraryId,
    string LibraryName,
    string CurrentEffectiveMode,
    string TargetMode,
    bool IncludeVideos,
    int TotalMovies,
    int ActionableMovies,
    int AlreadyCompliantMovies,
    int ConflictMovies,
    int VideoMoves,
    int AssetMigrations,
    int NfoMigrations,
    int SubtitleMigrations,
    IReadOnlyList<StorageLayoutMigrationItemPreviewDto> Items,
    IReadOnlyList<string> Warnings,
    string ConfirmationToken,
    int AutoMergedAssets = 0);

public sealed record StorageLayoutMigrationExecuteCommand(
    long LibraryId,
    string TargetMode,
    bool IncludeVideos,
    string ConfirmationToken,
    bool SkipConflicts = true);

public sealed record StorageLayoutMigrationLaunchResult(
    long TaskId,
    string Status,
    int TotalMovies,
    string Message);

public sealed record AutoPerMovieFolderResult(
    bool Moved,
    string? TargetDirectory,
    string? NewPrimaryVideoPath,
    string? NewNfoPath,
    string? SkipReason);

public sealed class StorageLayoutMigrationService(
    string databasePath,
    MediaStoragePathResolver pathResolver,
    TaskLogService logs) : BackgroundService
{
    private static readonly StringComparer PathCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly HashSet<string> CompanionSubtitleExts = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx" };
    private static readonly HashSet<string> ManagedSubtitleExts = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx" };
    private static readonly HashSet<string> SafeDeleteAssetExts = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".nfo", ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx" };
    private static readonly HashSet<string> ProtectedVideoExts = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".wmv", ".mov", ".m4v", ".ts", ".m2ts", ".flv", ".webm", ".rmvb", ".iso", ".mpg", ".mpeg" };
    private static readonly SemaphoreSlim SyncFolderClaimGate = new(1, 1);
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private sealed record PreviewGrant(
        long LibraryId,
        string TargetMode,
        bool IncludeVideos,
        string ScopeFingerprint,
        DateTimeOffset ExpiresAt);

    private sealed record VideoFileRow(long Id, string FilePath, bool IsPrimary);
    private sealed record ImageRow(long Id, string ImageType, string FilePath, int IndexNumber);
    private sealed record NfoDocRow(long Id, string FilePath);
    private sealed record FileCopyPlan(long? EntityId, string Kind, string SourcePath, string DestinationPath);
    private sealed record MovieMigrationPlan(
        long MovieId,
        string Code,
        string Title,
        string Action,
        bool HasConflict,
        string? Conflict,
        string? LibraryRoot,
        string? TargetMovieDirectory,
        List<(long MediaFileId, string SourcePath, string DestinationPath)> VideoMoves,
        List<FileCopyPlan> AssetCopies,
        string? TargetNfoPath,
        string? CurrentMovieNfoPath,
        List<NfoDocRow> NfoDocRows,
        List<(string SourcePath, string DestinationPath)> SubtitleMoves,
        List<string> SampleMoves,
        int AutoMergedAssets);

    private sealed record MigrationPlan(
        long LibraryId,
        string LibraryName,
        string CurrentEffectiveMode,
        string TargetMode,
        bool IncludeVideos,
        string MediaStorageRoot,
        List<string> LibraryRoots,
        List<MovieMigrationPlan> Movies,
        List<string> Warnings,
        string Fingerprint);

    private sealed record MigrationTaskPayload(long LibraryId, string TargetMode, bool IncludeVideos, bool SkipConflicts);

    private readonly ConcurrentDictionary<string, PreviewGrant> grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    private readonly SemaphoreSlim queueSignal = new(0);

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var cts) ? cts.CancelAsync() : Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("StorageLayoutMigration runner");
        try { await RecoverInterruptedAsync(stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception ex) { Console.Error.WriteLine($"StorageLayoutMigration recovery skipped: {ex}"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken).ConfigureAwait(false);
                long? taskId = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken).ConfigureAwait(false);
                errorBackoff.Reset();
                if (taskId is null)
                {
                    await queueSignal.WaitAsync(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);
                    continue;
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[taskId.Value] = linked;
                try { await ExecuteTaskAsync(taskId.Value, linked.Token).ConfigureAwait(false); }
                finally { cancellations.TryRemove(taskId.Value, out _); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                SqliteLockDiagnostics.ObserveException(ex, "migration worker", worker: nameof(StorageLayoutMigrationService));
                await errorBackoff.DelayAfterFailureAsync(ex, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<StorageLayoutMigrationPreviewDto> PreviewAsync(
        StorageLayoutMigrationPreviewCommand input,
        CancellationToken cancellationToken = default)
    {
        MigrationPlan plan = await BuildPlanAsync(input.LibraryId, input.TargetMode, input.IncludeVideos, cancellationToken).ConfigureAwait(false);
        string token = IssueGrant(plan);

        int actionable = plan.Movies.Count(m => m.Action == "Migrate" && !m.HasConflict);
        int compliant = plan.Movies.Count(m => m.Action == "AlreadyCompliant");
        int conflicts = plan.Movies.Count(m => m.HasConflict);
        int videoMoves = plan.Movies.Where(m => !m.HasConflict).Sum(m => m.VideoMoves.Count);
        int assetMoves = plan.Movies.Where(m => !m.HasConflict).Sum(m => m.AssetCopies.Count(c => c.Kind is "Image" or "Subtitle"));
        int nfoMoves = plan.Movies.Where(m => !m.HasConflict).Sum(m => m.AssetCopies.Count(c => c.Kind == "NFO"));
        int subMoves = plan.Movies.Where(m => !m.HasConflict).Sum(m => m.SubtitleMoves.Count + m.AssetCopies.Count(c => c.Kind == "Subtitle"));
        int autoMergedAssets = plan.Movies.Sum(m => m.AutoMergedAssets);

        var previewItems = plan.Movies
            .OrderByDescending(m => m.HasConflict)
            .ThenByDescending(m => m.Action == "Migrate")
            .ThenBy(m => m.MovieId)
            .Take(250)
            .Select(m => new StorageLayoutMigrationItemPreviewDto(
                m.MovieId, m.Code, m.Title, m.Action, m.HasConflict, m.Conflict, m.SampleMoves, m.AutoMergedAssets))
            .ToArray();

        return new(
            plan.LibraryId,
            plan.LibraryName,
            plan.CurrentEffectiveMode,
            plan.TargetMode,
            plan.IncludeVideos,
            plan.Movies.Count,
            actionable,
            compliant,
            conflicts,
            videoMoves,
            assetMoves,
            nfoMoves,
            subMoves,
            previewItems,
            plan.Warnings,
            token,
            autoMergedAssets);
    }

    public async Task<StorageLayoutMigrationLaunchResult> ExecuteConfirmedAsync(
        StorageLayoutMigrationExecuteCommand input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.ConfirmationToken)
            || !grants.TryGetValue(input.ConfirmationToken, out PreviewGrant? grant)
            || grant.ExpiresAt < DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("目录迁移预检已过期，请重新预览。");

        string normalizedTarget = NormalizeTargetMode(input.TargetMode);
        if (grant.LibraryId != input.LibraryId
            || !string.Equals(grant.TargetMode, normalizedTarget, StringComparison.Ordinal)
            || grant.IncludeVideos != input.IncludeVideos)
            throw new UnauthorizedAccessException("迁移参数与预检不一致，请重新预览。");

        MigrationPlan plan = await BuildPlanAsync(input.LibraryId, normalizedTarget, input.IncludeVideos, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(plan.Fingerprint, grant.ScopeFingerprint, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("媒体库文件状态在预检后发生变化，请重新预览。");
        if (!grants.TryRemove(input.ConfirmationToken, out _))
            throw new UnauthorizedAccessException("迁移确认令牌已被使用，请勿重复提交。");

        int total = input.SkipConflicts
            ? plan.Movies.Count(m => m.Action == "Migrate" && !m.HasConflict)
            : plan.Movies.Count(m => m.Action == "Migrate");
        if (total == 0 && plan.Movies.Any(m => m.HasConflict) && !input.SkipConflicts)
            throw new ArgumentException("存在冲突项，请先解决冲突或勾选跳过冲突后重试。");

        string modeLabel = normalizedTarget == "per_movie_folder" ? "标准一部一目录" : "资源集中托管";
        long taskId = await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Tasks(TaskType, Status, Stage, Provider, Progress, TotalItems, CompletedItems, PayloadJson, CreatedAt, UpdatedAt)
                VALUES('StorageLayoutMigration', 'Pending', 'Pending', 'Local', 0, $total, 0, $payload, $at, $at);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValueSafe("$total", Math.Max(1, total));
            cmd.Parameters.AddWithValueSafe("$payload", JsonSerializer.Serialize(new MigrationTaskPayload(
                input.LibraryId, normalizedTarget, input.IncludeVideos, input.SkipConflicts)));
            cmd.Parameters.AddWithValueSafe("$at", Now());
            long id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return id;
        }, cancellationToken).ConfigureAwait(false);

        await logs.EnqueueDetachedAsync(taskId, "Info",
            $"目录结构迁移任务已创建：媒体库「{plan.LibraryName}」 → {modeLabel}（共 {total} 部待处理影片）。",
            cancellationToken).ConfigureAwait(false);
        queueSignal.Release();

        return new(taskId, "Pending", total, $"已启动「{plan.LibraryName}」目录结构迁移任务（{total} 部影片）。");
    }

    public async Task<TaskMutationResult> CancelAsync(long taskId)
    {
        await SignalCancellation(taskId).ConfigureAwait(false);
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Tasks
                   SET CancellationRequested=1,
                       Status=CASE WHEN Status IN ('Pending','Retrying') THEN 'Cancelled' ELSE Status END,
                       Stage=CASE WHEN Status IN ('Pending','Retrying') THEN 'Cancelled' ELSE Stage END,
                       ResultSummary=CASE WHEN Status IN ('Pending','Retrying') THEN '用户取消目录迁移任务' ELSE ResultSummary END,
                       CompletedAt=CASE WHEN Status IN ('Pending','Retrying') THEN $at ELSE CompletedAt END,
                       UpdatedAt=$at
                 WHERE Id=$id AND TaskType='StorageLayoutMigration'
                """;
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            cmd.Parameters.AddWithValueSafe("$at", Now());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, CancellationToken.None).ConfigureAwait(false);
        return new(taskId, "Cancelling", "已发送取消信号。");
    }

    internal async Task ExecuteTaskAsync(long taskId, CancellationToken token)
    {
        try
        {
            MigrationTaskPayload? payload = await ReadTaskPayloadAsync(taskId, token).ConfigureAwait(false);
            if (payload is null)
            {
                await FinishTaskAsync(taskId, "Failed", 0, 0, "找不到目录迁移任务参数。", "找不到目录迁移任务参数。", token).ConfigureAwait(false);
                return;
            }

            MigrationPlan plan = await BuildPlanAsync(payload.LibraryId, payload.TargetMode, payload.IncludeVideos, token).ConfigureAwait(false);
            int skippedConflicts = plan.Movies.Count(m => m.HasConflict && payload.SkipConflicts);
            List<MovieMigrationPlan> targets = plan.Movies
                .Where(m => m.Action == "Migrate" && (!payload.SkipConflicts || !m.HasConflict))
                .ToList();

            await UpdateProgressAsync(taskId, "Running", 2, targets.Count, 0, $"开始迁移媒体库「{plan.LibraryName}」…", token).ConfigureAwait(false);

            int done = 0;
            int succeeded = 0;
            int failed = 0;
            var errorNotes = new List<string>();
            if (skippedConflicts > 0)
                errorNotes.Add($"跳过冲突 {skippedConflicts} 部");

            foreach (MovieMigrationPlan item in targets)
            {
                token.ThrowIfCancellationRequested();
                await EnsureNotCancelledAsync(taskId, token).ConfigureAwait(false);

                if (item.HasConflict)
                {
                    failed++;
                    done++;
                    errorNotes.Add($"{item.Code}: {item.Conflict}");
                    await logs.EnqueueDetachedAsync(taskId, "Warning", $"跳过冲突影片 {item.Code}：{item.Conflict}", token).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await ExecuteSingleMovieAsync(taskId, item, plan.MediaStorageRoot, token).ConfigureAwait(false);
                    succeeded++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    string msg = $"{item.Code}: {ex.Message}";
                    errorNotes.Add(msg);
                    await logs.EnqueueDetachedAsync(taskId, "Error", $"迁移影片 {item.Code} 失败（已回滚当前部）：{ex.Message}", token).ConfigureAwait(false);
                }

                done++;
                if (done % 5 == 0 || done == targets.Count)
                {
                    double pct = Math.Clamp(5 + 90.0 * done / Math.Max(1, targets.Count), 5, 95);
                    await UpdateProgressAsync(taskId, "Running", pct, targets.Count, done, $"已处理 {done}/{targets.Count} 部", token).ConfigureAwait(false);
                }
            }

            // Persist the library's layout override cleanly when migration finished without unexpected errors.
            if (failed == 0 && (skippedConflicts == 0 || succeeded > 0))
            {
                await SqliteBusyRetry.ExecuteAsync(async ct =>
                {
                    await using var conn = await OpenWriteAsync(ct).ConfigureAwait(false);
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await LibraryStorageLayoutStore.SetOverrideAsync(conn, tx, payload.LibraryId, payload.TargetMode, ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            }

            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);

            string modeLabel = payload.TargetMode == "per_movie_folder" ? "标准一部一目录" : "资源集中托管";
            string status = (failed == 0 && skippedConflicts == 0) ? "Completed" : "CompletedWithErrors";
            string summary = targets.Count == 0 && skippedConflicts == 0
                ? $"媒体库「{plan.LibraryName}」所有影片均已符合「{modeLabel}」结构，已切换库默认模式。"
                : failed == 0 && skippedConflicts == 0
                    ? $"目录迁移完成：共处理 {succeeded} 部影片 → {modeLabel}。"
                    : $"目录迁移完成：成功 {succeeded} 部{(skippedConflicts > 0 ? $"，跳过冲突 {skippedConflicts} 部" : "")}{(failed > 0 ? $"，失败 {failed} 部" : "")}。{string.Join("；", errorNotes.Take(4))}";
            string? err = (failed == 0 && skippedConflicts == 0) ? null : string.Join(" | ", errorNotes.Take(8));
            await FinishTaskAsync(taskId, status, targets.Count, done, summary, err, token).ConfigureAwait(false);
            await logs.EnqueueDetachedAsync(taskId, failed == 0 ? "Info" : "Warning", summary, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await FinishTaskAsync(taskId, "Cancelled", 0, 0, "用户取消目录迁移任务。", null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await FinishTaskAsync(taskId, "Failed", 0, 0, $"目录迁移失败：{ex.Message}", ex.Message, CancellationToken.None).ConfigureAwait(false);
            await logs.EnqueueDetachedAsync(taskId, "Error", $"目录迁移异常中止：{ex.Message}", CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ExecuteSingleMovieAsync(
        long taskId,
        MovieMigrationPlan item,
        string mediaStorageRoot,
        CancellationToken token)
    {
        var guardPaths = new List<string?>();
        guardPaths.AddRange(item.VideoMoves.Select(v => v.SourcePath));
        guardPaths.AddRange(item.VideoMoves.Select(v => v.DestinationPath));
        guardPaths.AddRange(item.AssetCopies.Select(a => a.SourcePath));
        guardPaths.AddRange(item.AssetCopies.Select(a => a.DestinationPath));
        using var permit = await MediaMutationGuard.EnterAsync(databasePath, item.MovieId, guardPaths, token).ConfigureAwait(false);

        var completedVideoMoves = new List<(string Source, string Dest)>();
        var completedSubMoves = new List<(string Source, string Dest)>();
        var createdCopyDestinations = new List<string>();
        var copiedSourcePairs = new List<(string Source, string Dest)>();
        var assetBackups = new List<(string Backup, string Destination)>();
        var resolvedAssetCopies = new List<FileCopyPlan>();

        try
        {
            // Stage 1: Move loose videos & companion subtitles into dedicated movie directory.
            foreach ((_, string srcVideo, string dstVideo) in item.VideoMoves)
            {
                if (!File.Exists(srcVideo))
                    throw new FileNotFoundException($"原视频文件不存在：{srcVideo}", srcVideo);
                if (!PathCmp.Equals(srcVideo, dstVideo))
                {
                    if (File.Exists(dstVideo))
                        throw new IOException($"目标视频已存在，禁止覆盖：{dstVideo}");
                    Directory.CreateDirectory(Path.GetDirectoryName(dstVideo)!);
                    File.Move(srcVideo, dstVideo, overwrite: false);
                    completedVideoMoves.Add((srcVideo, dstVideo));
                }
            }

            foreach ((string srcSub, string dstSub) in item.SubtitleMoves)
            {
                if (!File.Exists(srcSub) || PathCmp.Equals(srcSub, dstSub)) continue;
                string targetSub = dstSub;
                if (File.Exists(targetSub))
                {
                    if (FilesEqual(srcSub, targetSub)) {
                        copiedSourcePairs.Add((srcSub, targetSub));
                        continue;
                    }
                    targetSub = UniqueAssetPath(targetSub);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(targetSub)!);
                File.Move(srcSub, targetSub, overwrite: false);
                completedSubMoves.Add((srcSub, targetSub));
            }

            // Stage 2: Copy & SHA-256 verify non-wallcrop Images, NFO, and managed subtitles.
            // Image/NFO collisions are merged instead of blocking the whole movie; subtitles
            // that differ are retained beside the target with a numeric suffix.
            foreach (FileCopyPlan originalCopy in item.AssetCopies)
            {
                FileCopyPlan copy = originalCopy;
                if (!File.Exists(copy.SourcePath) || PathCmp.Equals(copy.SourcePath, copy.DestinationPath))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(copy.DestinationPath)!);
                if (File.Exists(copy.DestinationPath))
                {
                    if (FilesEqual(copy.SourcePath, copy.DestinationPath))
                    {
                        copiedSourcePairs.Add((copy.SourcePath, copy.DestinationPath));
                        resolvedAssetCopies.Add(copy);
                        continue;
                    }
                    if (copy.Kind == "Subtitle")
                    {
                        copy = copy with { DestinationPath = UniqueAssetPath(copy.DestinationPath) };
                    }
                    else
                    {
                        bool sourcePreferred = PreferSourceAsset(copy.SourcePath, copy.DestinationPath, copy.Kind);
                        if (!sourcePreferred)
                        {
                            copiedSourcePairs.Add((copy.SourcePath, copy.DestinationPath));
                            resolvedAssetCopies.Add(copy);
                            continue;
                        }
                        string backup = FileMutationPaths.BackupPath(copy.DestinationPath);
                        File.Move(copy.DestinationPath, backup);
                        assetBackups.Add((backup, copy.DestinationPath));
                    }
                }

                string tempDest = FileMutationPaths.TempPath(copy.DestinationPath);
                try
                {
                    await using (FileStream src = File.OpenRead(copy.SourcePath))
                    await using (FileStream dst = new(tempDest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                    {
                        await src.CopyToAsync(dst, token).ConfigureAwait(false);
                    }
                    if (!FilesEqual(copy.SourcePath, tempDest))
                        throw new IOException($"迁移校验失败（SHA-256 不一致）：{copy.SourcePath}");
                    File.Move(tempDest, copy.DestinationPath, overwrite: false);
                    createdCopyDestinations.Add(copy.DestinationPath);
                    copiedSourcePairs.Add((copy.SourcePath, copy.DestinationPath));
                    resolvedAssetCopies.Add(copy);
                }
                catch
                {
                    TryDelete(tempDest);
                    throw;
                }
            }

            // Stage 3: Single short SQLite transaction updating DB paths + OperationAudit.
            string now = Now();
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using var conn = await OpenWriteAsync(ct).ConfigureAwait(false);
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

                foreach ((long mediaFileId, string srcVideo, string dstVideo) in item.VideoMoves)
                {
                    if (PathCmp.Equals(srcVideo, dstVideo)) continue;
                    await using var mfCmd = conn.CreateCommand();
                    mfCmd.Transaction = tx;
                    mfCmd.CommandText = "UPDATE MediaFiles SET FilePath=$dest, NormalizedPath=$norm, UpdatedAt=$at WHERE Id=$id";
                    mfCmd.Parameters.AddWithValueSafe("$dest", dstVideo);
                    mfCmd.Parameters.AddWithValueSafe("$norm", NormalizePath(dstVideo));
                    mfCmd.Parameters.AddWithValueSafe("$at", now);
                    mfCmd.Parameters.AddWithValueSafe("$id", mediaFileId);
                    await mfCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                foreach (FileCopyPlan imgCopy in resolvedAssetCopies.Where(c => c.Kind == "Image" && c.EntityId is > 0))
                    await UpdateImagePathWithoutDuplicateAsync(conn, tx, item.MovieId, imgCopy.EntityId!.Value,
                        imgCopy.DestinationPath, now, ct).ConfigureAwait(false);

                FileCopyPlan? nfoCopy = resolvedAssetCopies.FirstOrDefault(c => c.Kind == "NFO");
                if (nfoCopy is not null)
                {
                    await using var movCmd = conn.CreateCommand();
                    movCmd.Transaction = tx;
                    movCmd.CommandText = "UPDATE Movies SET NfoPath=$dest, UpdatedAt=$at WHERE Id=$id";
                    movCmd.Parameters.AddWithValueSafe("$dest", nfoCopy.DestinationPath);
                    movCmd.Parameters.AddWithValueSafe("$at", now);
                    movCmd.Parameters.AddWithValueSafe("$id", item.MovieId);
                    await movCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                    foreach (NfoDocRow nfoDoc in item.NfoDocRows)
                        await UpdateNfoPathWithoutDuplicateAsync(conn, tx, item.MovieId, nfoDoc.Id,
                            nfoCopy.DestinationPath, now, ct).ConfigureAwait(false);
                }

                if (await SqlitePriority.TableExistsAsync(conn, "ImageCacheEntries", ct, tx))
                {
                    await using var cacheCmd = conn.CreateCommand();
                    cacheCmd.Transaction = tx;
                    cacheCmd.CommandText = "DELETE FROM ImageCacheEntries WHERE MovieId=$m";
                    cacheCmd.Parameters.AddWithValueSafe("$m", item.MovieId);
                    await cacheCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var auditCmd = conn.CreateCommand())
                {
                    auditCmd.Transaction = tx;
                    auditCmd.CommandText = """
                        INSERT INTO OperationAudit(OperationType, EntityType, EntityId, BeforeJson, AfterJson, CreatedAt)
                        VALUES('StorageLayoutMigration', 'Movie', $id, $before, $after, $at)
                        """;
                    auditCmd.Parameters.AddWithValueSafe("$id", item.MovieId);
                    auditCmd.Parameters.AddWithValueSafe("$before", JsonSerializer.Serialize(new
                    {
                        Videos = item.VideoMoves.Select(v => v.SourcePath).ToArray(),
                        Assets = item.AssetCopies.Select(a => a.SourcePath).ToArray(),
                    }));
                    auditCmd.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(new
                    {
                        TaskId = taskId,
                        Videos = item.VideoMoves.Select(v => v.DestinationPath).ToArray(),
                        Assets = resolvedAssetCopies.Select(a => a.DestinationPath).ToArray(),
                    }));
                    auditCmd.Parameters.AddWithValueSafe("$at", now);
                    await auditCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);

            try { await RefreshMissingLocalNfoAsync(item, token).ConfigureAwait(false); } catch { /* best-effort local metadata refresh */ }
            try { await RefreshMissingLocalImagesAsync(item, token).ConfigureAwait(false); } catch { /* best-effort local image refresh */ }

            // Stage 4 (post-commit only): Clean up superseded copies only inside safe asset roots.
            foreach ((string src, string dst) in copiedSourcePairs)
            {
                if (PathCmp.Equals(src, dst) || !File.Exists(dst)) continue;
                string ext = Path.GetExtension(src);
                if (!SafeDeleteAssetExts.Contains(ext)) continue;
                bool underMediaStorage = IsUnderRoot(src, mediaStorageRoot);
                bool underLibraryRoot = item.LibraryRoot is not null && IsUnderRoot(src, item.LibraryRoot);
                if (underMediaStorage || underLibraryRoot)
                {
                    TryDelete(src);
                    string rootAnchor = underMediaStorage ? mediaStorageRoot : item.LibraryRoot!;
                    TryPruneEmptySubdirs(Path.GetDirectoryName(src), rootAnchor);
                }
            }
            if (item.LibraryRoot is not null)
            {
                foreach ((string src, _) in completedVideoMoves)
                    TryPruneEmptySubdirs(Path.GetDirectoryName(src), item.LibraryRoot);
            }
            foreach ((string backup, _) in assetBackups) TryDelete(backup);
        }
        catch
        {
            // Full rollback of newly created copies, companion subtitles, and moved videos!
            foreach (string created in createdCopyDestinations) TryDelete(created);
            foreach ((string backup, string destination) in Enumerable.Reverse(assetBackups))
            {
                try {
                    if (File.Exists(backup)) {
                        TryDelete(destination);
                        File.Move(backup, destination);
                    }
                } catch { }
            }
            foreach ((string srcSub, string dstSub) in Enumerable.Reverse(completedSubMoves))
            {
                try { if (File.Exists(dstSub) && !File.Exists(srcSub)) File.Move(dstSub, srcSub); } catch { }
            }
            foreach ((string srcVideo, string dstVideo) in Enumerable.Reverse(completedVideoMoves))
            {
                try
                {
                    if (File.Exists(dstVideo) && !File.Exists(srcVideo))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(srcVideo)!);
                        File.Move(dstVideo, srcVideo);
                    }
                }
                catch { }
            }
            throw;
        }
    }

    private async Task<MigrationPlan> BuildPlanAsync(
        long libraryId,
        string targetModeRaw,
        bool includeVideos,
        CancellationToken token)
    {
        if (libraryId <= 0) throw new ArgumentException("媒体库 ID 无效。", nameof(libraryId));
        string targetMode = NormalizeTargetMode(targetModeRaw);
        MediaStorageSettingsDto storageSettings = await pathResolver.GetSettingsAsync(token).ConfigureAwait(false);
        string mediaStorageRoot = NormalizeRoot(storageSettings.RootPath);

        string libraryName;
        string currentEffectiveMode;
        var libraryRoots = new List<string>();
        var warnings = new List<string>();
        var moviesRaw = new List<(long MovieId, string Code, string Title, string? NfoPath)>();

        await using (var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false))
        {
            bool hasFolderCol = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", token).ConfigureAwait(false);
            bool hasReadOnlyCol = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", token).ConfigureAwait(false);
            bool hasStorageCol = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "StorageType", token).ConfigureAwait(false);
            string folderExpr = hasFolderCol ? "COALESCE(IsFolder,0)" : "0";
            string readOnlyExpr = hasReadOnlyCol ? "COALESCE(IsReadOnlySidecar,0)" : "0";
            string storageExpr = hasStorageCol ? "COALESCE(StorageType,'local')" : "'local'";

            await using (var libCmd = conn.CreateCommand())
            {
                libCmd.CommandText = $"SELECT Name, LibraryType, {folderExpr}, {readOnlyExpr}, {storageExpr} FROM Libraries WHERE Id=$id";
                libCmd.Parameters.AddWithValueSafe("$id", libraryId);
                await using var r = await libCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await r.ReadAsync(token).ConfigureAwait(false))
                    throw new KeyNotFoundException("媒体库不存在。");
                libraryName = r.GetString(0);
                string libType = r.IsDBNull(1) ? "Standard" : r.GetString(1);
                bool isFolder = !r.IsDBNull(2) && r.GetInt64(2) == 1;
                bool isReadOnly = !r.IsDBNull(3) && r.GetInt64(3) == 1;
                string storageType = r.IsDBNull(4) ? "local" : r.GetString(4);
                if (storageType is "cloud_mount" or "remote_cloud")
                    throw new ArgumentException("网盘挂载或远程媒体库不支持文件系统整理（防风控）。");
                string effectiveType = MediaLibraryType.ResolveEffectiveTypeName(libType, isFolder, isReadOnly);
                if (!string.Equals(effectiveType, nameof(LibraryType.Standard), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"媒体库「{libraryName}」不是标准媒体库（当前为只读/本地类型），不支持切换为一部一目录或搬移原片。");

                var overrides = await LibraryStorageLayoutStore.ReadOverridesAsync(conn, null, token).ConfigureAwait(false);
                overrides.TryGetValue(libraryId, out string? ov);
                currentEffectiveMode = LibraryStorageLayoutStore.ResolveEffective(libType, isFolder, isReadOnly, ov, storageSettings.LayoutMode);
            }

            await using (var lfCmd = conn.CreateCommand())
            {
                lfCmd.CommandText = "SELECT FolderPath FROM LibraryFolders WHERE LibraryId=$lib AND IsEnabled=1 AND trim(COALESCE(FolderPath,''))<>'' ORDER BY Id";
                lfCmd.Parameters.AddWithValueSafe("$lib", libraryId);
                await using var r = await lfCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await r.ReadAsync(token).ConfigureAwait(false))
                {
                    string raw = r.GetString(0).Trim();
                    string norm = NormalizeRoot(raw);
                    if (!Directory.Exists(norm))
                        throw new InvalidOperationException($"媒体库目录不可用或离线：{norm}");
                    libraryRoots.Add(norm);
                }
            }
            if (libraryRoots.Count == 0)
                throw new ArgumentException($"媒体库「{libraryName}」未配置可用来源文件夹。");

            await using (var mCmd = conn.CreateCommand())
            {
                mCmd.CommandText = """
                    SELECT DISTINCT m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), m.NfoPath
                      FROM Movies m
                      JOIN MediaFiles f ON f.MovieId=m.Id
                     WHERE f.LibraryId=$lib AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                     ORDER BY m.Id ASC
                    """;
                mCmd.Parameters.AddWithValueSafe("$lib", libraryId);
                await using var r = await mCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await r.ReadAsync(token).ConfigureAwait(false))
                {
                    moviesRaw.Add((
                        r.GetInt64(0),
                        r.GetString(1).Trim(),
                        r.GetString(2).Trim(),
                        r.IsDBNull(3) ? null : r.GetString(3).Trim()));
                }
            }
        }

        // Preload videos, images, nfos for the whole library cleanly in one read-only connection.
        var movieIds = moviesRaw.Select(m => m.MovieId).ToArray();
        var videosByMovie = new Dictionary<long, List<VideoFileRow>>();
        var imagesByMovie = new Dictionary<long, List<ImageRow>>();
        var nfoDocsByMovie = new Dictionary<long, List<NfoDocRow>>();
        var foreignDirsByDir = new Dictionary<string, HashSet<long>>(PathCmp);

        if (movieIds.Length > 0)
        {
            string idsJson = JsonSerializer.Serialize(movieIds);
            await using var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false);

            await using (var vCmd = conn.CreateCommand())
            {
                vCmd.CommandText = """
                    SELECT MovieId, Id, FilePath, IsPrimary
                      FROM MediaFiles
                     WHERE LibraryId=$lib AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'
                     ORDER BY IsPrimary DESC, Id ASC
                    """;
                vCmd.Parameters.AddWithValueSafe("$lib", libraryId);
                await using var r = await vCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await r.ReadAsync(token).ConfigureAwait(false))
                {
                    long mId = r.GetInt64(0);
                    string fPath = r.GetString(2);
                    if (!videosByMovie.TryGetValue(mId, out var list)) videosByMovie[mId] = list = [];
                    list.Add(new(r.GetInt64(1), fPath, r.GetInt64(3) == 1));
                    try
                    {
                        string? dir = Path.GetDirectoryName(Path.GetFullPath(fPath))?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            if (!foreignDirsByDir.TryGetValue(dir, out var set)) foreignDirsByDir[dir] = set = [];
                            set.Add(mId);
                        }
                    }
                    catch { }
                }
            }

            await using (var iCmd = conn.CreateCommand())
            {
                iCmd.CommandText = """
                    SELECT MovieId, Id, ImageType, FilePath
                      FROM Images
                     WHERE ActorId IS NULL AND MovieId IN (SELECT value FROM json_each($ids))
                       AND trim(COALESCE(FilePath,''))<>''
                     ORDER BY IsLocked DESC, IsPrimary DESC, Id ASC
                    """;
                iCmd.Parameters.AddWithValueSafe("$ids", idsJson);
                await using var r = await iCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                var perMovieTypeCount = new Dictionary<(long, string), int>();
                while (await r.ReadAsync(token).ConfigureAwait(false))
                {
                    long mId = r.GetInt64(0);
                    string nType = MediaStoragePathResolver.NormalizeResourceType(r.GetString(2));
                    if (nType == "GeneratedCard") continue; // WallCrop always remains in MediaStorageRoot
                    int idx = perMovieTypeCount.GetValueOrDefault((mId, nType)) + 1;
                    perMovieTypeCount[(mId, nType)] = idx;
                    if (!imagesByMovie.TryGetValue(mId, out var list)) imagesByMovie[mId] = list = [];
                    list.Add(new(r.GetInt64(1), nType, r.GetString(3), idx));
                }
            }

            if (await SqlitePriority.TableExistsAsync(conn, "NfoDocuments", token).ConfigureAwait(false))
            {
                await using var nCmd = conn.CreateCommand();
                nCmd.CommandText = "SELECT MovieId, Id, FilePath FROM NfoDocuments WHERE MovieId IN (SELECT value FROM json_each($ids)) AND trim(COALESCE(FilePath,''))<>''";
                nCmd.Parameters.AddWithValueSafe("$ids", idsJson);
                await using var r = await nCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await r.ReadAsync(token).ConfigureAwait(false))
                {
                    long mId = r.GetInt64(0);
                    if (!nfoDocsByMovie.TryGetValue(mId, out var list)) nfoDocsByMovie[mId] = list = [];
                    list.Add(new(r.GetInt64(1), r.GetString(2)));
                }
            }
        }

        var claimedTargetDirs = new Dictionary<string, long>(PathCmp);
        var moviePlans = new List<MovieMigrationPlan>(moviesRaw.Count);

        foreach ((long movieId, string code, string title, string? movieNfoPath) in moviesRaw)
        {
            List<VideoFileRow> videos = videosByMovie.GetValueOrDefault(movieId) ?? [];
            List<ImageRow> images = imagesByMovie.GetValueOrDefault(movieId) ?? [];
            List<NfoDocRow> nfoDocs = nfoDocsByMovie.GetValueOrDefault(movieId) ?? [];
            VideoFileRow? primaryVideo = videos.FirstOrDefault();

            if (primaryVideo is null)
                continue;

            string? matchedRoot = MatchLongestRoot(primaryVideo.FilePath, libraryRoots);
            var videoMoves = new List<(long, string, string)>();
            var assetCopies = new List<FileCopyPlan>();
            var subMoves = new List<(string SourcePath, string DestinationPath)>();
            var sampleMoves = new List<string>();
            string? conflict = null;
            string? targetMovieDir = null;
            int autoMergedAssets = 0;

            string movieNumSegment = !string.IsNullOrWhiteSpace(code)
                ? SafeSegment(code.ToUpperInvariant())
                : SafeSegment(Path.GetFileNameWithoutExtension(primaryVideo.FilePath), $"MOVIE-{movieId}");

            if (targetMode == "per_movie_folder")
            {
                if (matchedRoot is null)
                {
                    conflict = "主视频不在已启用媒体库根目录下，跳过迁移。";
                }
                else
                {
                    string primaryDir = Path.GetDirectoryName(Path.GetFullPath(primaryVideo.FilePath))!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    bool isAtLibRoot = libraryRoots.Any(r => PathCmp.Equals(r, primaryDir));
                    bool sharedDirWithOtherMovie = foreignDirsByDir.TryGetValue(primaryDir, out var owners) && owners.Any(id => id != movieId);
                    bool alreadyDedicated = !isAtLibRoot && !sharedDirWithOtherMovie;

                    if (!includeVideos)
                    {
                        targetMovieDir = alreadyDedicated ? primaryDir : null;
                    }
                    else
                    {
                        if (alreadyDedicated && videos.All(v => PathCmp.Equals(Path.GetDirectoryName(Path.GetFullPath(v.FilePath))!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), primaryDir)))
                        {
                            targetMovieDir = primaryDir;
                        }
                        else
                        {
                            string candidateParent = (isAtLibRoot || sharedDirWithOtherMovie) ? primaryDir : matchedRoot;
                            string candidate = Path.Combine(candidateParent, movieNumSegment);
                            bool folderOccupiedByOther = (claimedTargetDirs.TryGetValue(candidate, out long prevOwner) && prevOwner != movieId)
                                || (foreignDirsByDir.TryGetValue(candidate, out var diskOwners) && diskOwners.Any(id => id != movieId));
                            if (folderOccupiedByOther)
                                candidate = Path.Combine(candidateParent, $"{movieNumSegment}-{movieId}");
                            claimedTargetDirs[candidate] = movieId;
                            targetMovieDir = candidate;
                        }
                    }

                    // Plan video moves & companion subtitles next to moved videos.
                    if (includeVideos && targetMovieDir is not null)
                    {
                        var plannedVideoDests = new HashSet<string>(PathCmp);
                        foreach (VideoFileRow v in videos)
                        {
                            if (!File.Exists(v.FilePath))
                            {
                                conflict ??= $"源视频文件缺失：{Path.GetFileName(v.FilePath)}";
                                continue;
                            }
                            string destV = Path.Combine(targetMovieDir, Path.GetFileName(v.FilePath));
                            if (!plannedVideoDests.Add(destV))
                            {
                                conflict ??= $"该影片存在同名多文件，无法合并到同一目录：{Path.GetFileName(destV)}";
                                continue;
                            }
                            if (!PathCmp.Equals(v.FilePath, destV))
                            {
                                if (File.Exists(destV))
                                    conflict ??= $"目标目录已存在同名视频：{destV}";
                                videoMoves.Add((v.Id, v.FilePath, destV));
                                sampleMoves.Add($"视频: {Path.GetFileName(v.FilePath)} → {Path.GetFileName(targetMovieDir)}/{Path.GetFileName(destV)}");

                                // Collect companion subtitles sitting beside the old video.
                                string? oldDir = Path.GetDirectoryName(v.FilePath);
                                string stem = Path.GetFileNameWithoutExtension(v.FilePath);
                                if (!string.IsNullOrWhiteSpace(oldDir) && Directory.Exists(oldDir))
                                {
                                    foreach (string file in Directory.EnumerateFiles(oldDir))
                                    {
                                        if (!CompanionSubtitleExts.Contains(Path.GetExtension(file))) continue;
                                        string fStem = Path.GetFileNameWithoutExtension(file);
                                        if (fStem.Equals(stem, PathComp) || fStem.StartsWith(stem + ".", PathComp))
                                        {
                                            string destS = FileMutationPaths.SafePath(Path.Combine(targetMovieDir, Path.GetFileName(file)));
                                            if (!PathCmp.Equals(file, destS) && !subMoves.Any(s => PathCmp.Equals(s.SourcePath, file)))
                                                subMoves.Add((file, destS));
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // Plan images, NFO, and centralized subtitles into per_movie_folder layout.
                    string effectiveVideoStem = Path.GetFileNameWithoutExtension(primaryVideo.FilePath);
                    var synthCtx = new MovieStorageContext(
                        new MediaStorageMovie(movieId, code, title),
                        "per_movie_folder",
                        targetMovieDir is not null ? Path.Combine(targetMovieDir, Path.GetFileName(primaryVideo.FilePath)) : primaryVideo.FilePath,
                        targetMovieDir,
                        effectiveVideoStem,
                        matchedRoot,
                        libraryId);

                    var plannedDestSeen = new HashSet<string>(PathCmp);
                    foreach (ImageRow img in images)
                    {
                        if (!File.Exists(img.FilePath)) continue;
                        // Wallcrop cache files carry anti-cache timestamps; never rename them in place.
                        if (img.ImageType == "GeneratedCard" && IsUnderRoot(img.FilePath, mediaStorageRoot)) continue;
                        string ext = Path.GetExtension(img.FilePath);
                        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
                        int? idx = img.ImageType is "Preview" or "Screenshot" ? img.IndexNumber : null;
                        string? suffix = img.ImageType is "Poster" or "Fanart" or "Thumbnail" or "GIF" && img.IndexNumber > 1
                            ? img.IndexNumber.ToString("00")
                            : null;
                        string destPath = FileMutationPaths.SafePath(pathResolver.ResolveForMovie(storageSettings, synthCtx, img.ImageType, ext, idx, suffix).FullPath);
                        if (!plannedDestSeen.Add(destPath)) continue;
                        if (!PathCmp.Equals(img.FilePath, destPath))
                        {
                            if (File.Exists(destPath) && !FilesEqual(img.FilePath, destPath))
                            {
                                autoMergedAssets++;
                                if (sampleMoves.Count < 4) sampleMoves.Add($"图片冲突已自动保留较新版本：{Path.GetFileName(destPath)}");
                            }
                            assetCopies.Add(new(img.Id, "Image", img.FilePath, destPath));
                            if (sampleMoves.Count < 4) sampleMoves.Add($"图片: {Path.GetFileName(img.FilePath)} → {Path.GetRelativePath(matchedRoot, destPath)}");
                        }
                    }

                    string? srcNfo = !string.IsNullOrWhiteSpace(movieNfoPath) && File.Exists(movieNfoPath)
                        ? movieNfoPath
                        : nfoDocs.Select(d => d.FilePath).FirstOrDefault(File.Exists);
                    if (!string.IsNullOrWhiteSpace(srcNfo))
                    {
                        string destNfo = FileMutationPaths.SafePath(pathResolver.ResolveForMovie(storageSettings, synthCtx, "NFO", ".nfo").FullPath);
                        if (!PathCmp.Equals(srcNfo, destNfo))
                        {
                            if (File.Exists(destNfo) && !FilesEqual(srcNfo, destNfo))
                            {
                                autoMergedAssets++;
                                if (sampleMoves.Count < 4) sampleMoves.Add($"NFO 冲突已自动保留合法较新版本：{Path.GetFileName(destNfo)}");
                            }
                            assetCopies.Add(new(null, "NFO", srcNfo, destNfo));
                            if (sampleMoves.Count < 4) sampleMoves.Add($"NFO → {Path.GetRelativePath(matchedRoot, destNfo)}");
                        }
                    }

                    string? subtitleTargetDir = targetMovieDir ?? Path.GetDirectoryName(primaryVideo.FilePath);
                    if (!string.IsNullOrWhiteSpace(subtitleTargetDir))
                    {
                        foreach (string oldSubDir in GetAllCentralizedSubtitleDirs(mediaStorageRoot, movieId, code))
                        {
                            if (!Directory.Exists(oldSubDir)) continue;
                            foreach (string subFile in Directory.EnumerateFiles(oldSubDir))
                            {
                                if (!ManagedSubtitleExts.Contains(Path.GetExtension(subFile))) continue;
                                string destSub = FileMutationPaths.SafePath(Path.Combine(subtitleTargetDir, Path.GetFileName(subFile)));
                                if (!PathCmp.Equals(subFile, destSub))
                                {
                                    if (File.Exists(destSub) && !FilesEqual(subFile, destSub))
                                    {
                                        autoMergedAssets++;
                                        if (sampleMoves.Count < 4) sampleMoves.Add($"字幕已重命名保留：{Path.GetFileName(destSub)}");
                                    }
                                    assetCopies.Add(new(null, "Subtitle", subFile, destSub));
                                    if (sampleMoves.Count < 4) sampleMoves.Add($"字幕 → {Path.GetFileName(destSub)}");
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                // Centralized normalization: videos and companion subtitles stay untouched.
                // Only the software resource directory is inspected and renamed to Emby layout.
                var mediaMovie = new MediaStorageMovie(movieId, code, title);
                string effectiveVideoStem = Path.GetFileNameWithoutExtension(primaryVideo.FilePath);
                var synthCtx = new MovieStorageContext(
                    mediaMovie,
                    "centralized",
                    primaryVideo.FilePath,
                    null,
                    effectiveVideoStem,
                    matchedRoot,
                    libraryId);
                string centralizedMovieDir = Path.Combine(mediaStorageRoot, SafeSegment(MetadataNamingPolicy.NormalizeMovieNumber(code, movieId)));

                var plannedDestSeen = new HashSet<string>(PathCmp);
                foreach (ImageRow img in images)
                {
                    if (!File.Exists(img.FilePath)) continue;
                    // Keep already-centralized wallcrop files under their anti-cache-suffixed name.
                    if (img.ImageType == "GeneratedCard" && IsUnderRoot(img.FilePath, mediaStorageRoot)) continue;
                    string ext = Path.GetExtension(img.FilePath);
                    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
                    int? idx = img.ImageType is "Preview" or "Screenshot" ? img.IndexNumber : null;
                    string? suffix = img.ImageType is "Poster" or "Fanart" or "Thumbnail" or "GIF" && img.IndexNumber > 1
                        ? img.IndexNumber.ToString("00")
                        : null;
                    string destPath = FileMutationPaths.SafePath(pathResolver.ResolveForMovie(storageSettings, synthCtx, img.ImageType, ext, idx, suffix).FullPath);
                    if (!plannedDestSeen.Add(destPath)) continue;
                    if (!PathCmp.Equals(img.FilePath, destPath))
                    {
                        if (File.Exists(destPath) && !FilesEqual(img.FilePath, destPath))
                        {
                            autoMergedAssets++;
                            if (sampleMoves.Count < 4) sampleMoves.Add($"图片冲突已自动保留较新版本：{Path.GetFileName(destPath)}");
                        }
                        assetCopies.Add(new(img.Id, "Image", img.FilePath, destPath));
                        if (sampleMoves.Count < 4) sampleMoves.Add($"图片: {Path.GetFileName(img.FilePath)} → {Path.GetRelativePath(mediaStorageRoot, destPath)}");
                    }
                }

                string? srcNfo = !string.IsNullOrWhiteSpace(movieNfoPath) && File.Exists(movieNfoPath)
                    ? movieNfoPath
                    : nfoDocs.Select(d => d.FilePath).FirstOrDefault(File.Exists);
                if (!string.IsNullOrWhiteSpace(srcNfo))
                {
                    string destNfo = FileMutationPaths.SafePath(pathResolver.ResolveForMovie(storageSettings, synthCtx, "NFO", ".nfo").FullPath);
                    if (!PathCmp.Equals(srcNfo, destNfo))
                    {
                        if (File.Exists(destNfo) && !FilesEqual(srcNfo, destNfo))
                        {
                            autoMergedAssets++;
                            if (sampleMoves.Count < 4) sampleMoves.Add($"NFO 冲突已自动保留合法较新版本：{Path.GetFileName(destNfo)}");
                        }
                        assetCopies.Add(new(null, "NFO", srcNfo, destNfo));
                        if (sampleMoves.Count < 4) sampleMoves.Add($"NFO: {Path.GetFileName(srcNfo)} → {Path.GetRelativePath(mediaStorageRoot, destNfo)}");
                    }
                }

                // Legacy managed subtitles under <root>/<folder>/subtitles/ move up beside the resources.
                // Stage 4 deletes the superseded copy and prunes the now-empty "subtitles" subdir.
                foreach (string legacySubDir in GetLegacyCentralizedSubtitleDirs(mediaStorageRoot, movieId, code))
                {
                    if (!Directory.Exists(legacySubDir)) continue;
                    foreach (string subFile in Directory.EnumerateFiles(legacySubDir))
                    {
                        if (!ManagedSubtitleExts.Contains(Path.GetExtension(subFile))) continue;
                        string destSub = FileMutationPaths.SafePath(Path.Combine(centralizedMovieDir, Path.GetFileName(subFile)));
                        if (PathCmp.Equals(subFile, destSub)) continue;
                        if (File.Exists(destSub) && !FilesEqual(subFile, destSub))
                        {
                            autoMergedAssets++;
                            if (sampleMoves.Count < 4) sampleMoves.Add($"字幕已重命名保留：{Path.GetFileName(destSub)}");
                        }
                        assetCopies.Add(new(null, "Subtitle", subFile, destSub));
                        if (sampleMoves.Count < 4) sampleMoves.Add($"字幕: {Path.GetFileName(subFile)} → {Path.GetRelativePath(mediaStorageRoot, destSub)}");
                    }
                }
            }

            bool hasWork = videoMoves.Count > 0 || assetCopies.Count > 0 || subMoves.Count > 0;
            string action = conflict is not null ? "Conflict" : hasWork ? "Migrate" : "AlreadyCompliant";
            moviePlans.Add(new(
                movieId,
                string.IsNullOrWhiteSpace(code) ? $"#{movieId}" : code,
                title,
                action,
                conflict is not null,
                conflict,
                matchedRoot,
                targetMovieDir,
                videoMoves,
                assetCopies,
                assetCopies.FirstOrDefault(c => c.Kind == "NFO")?.DestinationPath,
                movieNfoPath,
                nfoDocs,
                subMoves,
                sampleMoves,
                autoMergedAssets));
        }

        if (targetMode == "per_movie_folder" && includeVideos)
            warnings.Add("将把媒体库根目录内散落的视频文件移动到各自「<编号>/」子目录，并自动迁移海报、背景图、NFO 与字幕。BT/PT 做种库请勿开启此模式。");
        else if (targetMode == "centralized")
            warnings.Add(currentEffectiveMode == "centralized"
                ? "当前库未开启移动原片，原视频与原目录保持不动；仅检查并规范软件资源目录中命名或位置不规范的图片、NFO 与托管字幕。"
                : "切回「不移动原片」时，原视频与同目录字幕保持原地不动，仅将图片、NFO 与托管字幕按 Emby 规范归位至软件资源目录。");

        string fp = ComputeFingerprint(moviePlans);
        return new(libraryId, libraryName, currentEffectiveMode, targetMode, includeVideos, mediaStorageRoot, libraryRoots, moviePlans, warnings, fp);
    }

    private string IssueGrant(MigrationPlan plan)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (var pair in grants.Where(g => g.Value.ExpiresAt < now).ToArray())
            grants.TryRemove(pair.Key, out _);
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        grants[token] = new(plan.LibraryId, plan.TargetMode, plan.IncludeVideos, plan.Fingerprint, now.AddMinutes(15));
        return token;
    }

    private static string ComputeFingerprint(List<MovieMigrationPlan> items)
    {
        using var sha = SHA256.Create();
        var sb = new System.Text.StringBuilder();
        foreach (MovieMigrationPlan item in items)
            sb.Append(item.MovieId).Append(':').Append(item.Action).Append(':').Append(item.VideoMoves.Count).Append(':').Append(item.AssetCopies.Count).Append('|');
        return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static IEnumerable<string> GetLegacyCentralizedSubtitleDirs(string mediaStorageRoot, long movieId, string code)
    {
        string folder = SafeSegment(MetadataNamingPolicy.NormalizeMovieNumber(code, movieId));
        yield return Path.Combine(mediaStorageRoot, folder, "subtitles");
        yield return Path.Combine(mediaStorageRoot, $"MOVIE-{movieId}", "subtitles");
    }

    private static IEnumerable<string> GetAllCentralizedSubtitleDirs(string mediaStorageRoot, long movieId, string code)
    {
        string folder = SafeSegment(MetadataNamingPolicy.NormalizeMovieNumber(code, movieId));
        var seen = new HashSet<string>(PathCmp);
        foreach (string dir in new[]
        {
            Path.Combine(mediaStorageRoot, folder),
            Path.Combine(mediaStorageRoot, folder, "subtitles"),
            Path.Combine(mediaStorageRoot, $"MOVIE-{movieId}"),
            Path.Combine(mediaStorageRoot, $"MOVIE-{movieId}", "subtitles"),
        })
        {
            if (seen.Add(dir)) yield return dir;
        }
    }

    private static string? MatchLongestRoot(string path, IReadOnlyList<string> roots)
    {
        try
        {
            string full = Path.GetFullPath(path);
            return roots
                .Where(r => full.Equals(r, PathComp) || full.StartsWith(r + Path.DirectorySeparatorChar, PathComp))
                .OrderByDescending(r => r.Length)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private static bool IsUnderRoot(string path, string root)
    {
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normRoot = NormalizeRoot(root);
            return full.Equals(normRoot, PathComp) || full.StartsWith(normRoot + Path.DirectorySeparatorChar, PathComp);
        }
        catch { return false; }
    }

    private static void TryPruneEmptySubdirs(string? dir, string rootAnchor)
    {
        try
        {
            string normRoot = NormalizeRoot(rootAnchor);
            string? current = string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (!string.IsNullOrEmpty(current))
            {
                if (PathCmp.Equals(current, normRoot) || !current.StartsWith(normRoot + Path.DirectorySeparatorChar, PathComp))
                    break;
                if (Directory.Exists(current) && !Directory.EnumerateFileSystemEntries(current).Any())
                {
                    Directory.Delete(current, recursive: false);
                    current = Path.GetDirectoryName(current)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    continue;
                }
                break;
            }
        }
        catch { }
    }

    private static string NormalizeTargetMode(string? value) =>
        string.Equals(value?.Trim(), "per_movie_folder", StringComparison.OrdinalIgnoreCase)
            ? "per_movie_folder"
            : string.Equals(value?.Trim(), "centralized", StringComparison.OrdinalIgnoreCase)
                ? "centralized"
                : throw new ArgumentException("无效的目录结构目标模式。", nameof(value));

    private static string NormalizeRoot(string path) =>
        Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string NormalizePath(string path) =>
        OperatingSystem.IsWindows() ? Path.GetFullPath(path).ToLowerInvariant() : Path.GetFullPath(path);

    private static string SafeSegment(string? raw, string fallback = "unknown")
    {
        string clean = string.Concat((raw ?? string.Empty).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
        while (clean.EndsWith('.') || clean.EndsWith(' ')) clean = clean[..^1];
        if (string.IsNullOrWhiteSpace(clean)) clean = fallback;
        if (ReservedWindowsNames.Contains(clean)) clean = "_" + clean;
        return clean;
    }

    private async Task RefreshMissingLocalNfoAsync(MovieMigrationPlan item, CancellationToken token)
    {
        string? targetDir = item.TargetMovieDirectory;
        if (string.IsNullOrWhiteSpace(targetDir))
            targetDir = item.VideoMoves.Select(move => Path.GetDirectoryName(move.DestinationPath)).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) return;
        string? localNfo = Directory.EnumerateFiles(targetDir, "*.nfo", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(IsValidMovieNfo);
        if (localNfo is null) return;
        await using SqliteConnection connection = await OpenWriteAsync(token).ConfigureAwait(false);
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT NfoPath FROM Movies WHERE Id=$id";
        read.Parameters.AddWithValueSafe("$id", item.MovieId);
        string? current = (await read.ExecuteScalarAsync(token).ConfigureAwait(false))?.ToString();
        if (!string.IsNullOrWhiteSpace(current) && File.Exists(current)) return;
        await using var update = connection.CreateCommand();
        update.CommandText = "UPDATE Movies SET NfoPath=$path, UpdatedAt=$at WHERE Id=$id";
        update.Parameters.AddWithValueSafe("$path", localNfo);
        update.Parameters.AddWithValueSafe("$at", Now());
        update.Parameters.AddWithValueSafe("$id", item.MovieId);
        await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        if (!await SqlitePriority.TableExistsAsync(connection, "NfoDocuments", token).ConfigureAwait(false)) return;
        await using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM NfoDocuments WHERE MovieId=$id AND FilePath=$path";
        exists.Parameters.AddWithValueSafe("$id", item.MovieId);
        exists.Parameters.AddWithValueSafe("$path", localNfo);
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(token).ConfigureAwait(false) ?? 0) > 0) return;
        await using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO NfoDocuments(MovieId,FilePath,Ownership,IsLocked,CreatedAt,UpdatedAt) VALUES($id,$path,'Local',0,$at,$at)";
        insert.Parameters.AddWithValueSafe("$id", item.MovieId);
        insert.Parameters.AddWithValueSafe("$path", localNfo);
        insert.Parameters.AddWithValueSafe("$at", Now());
        await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private async Task RefreshMissingLocalImagesAsync(MovieMigrationPlan item, CancellationToken token)
    {
        string? targetDir = item.TargetMovieDirectory;
        if (string.IsNullOrWhiteSpace(targetDir))
            targetDir = item.VideoMoves.Select(move => Path.GetDirectoryName(move.DestinationPath)).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) return;
        var candidates = new List<(string Path, string Type)>();
        foreach (string file in Directory.EnumerateFiles(targetDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            string stem = Path.GetFileNameWithoutExtension(name);
            if (stem.Equals("poster", StringComparison.OrdinalIgnoreCase)) candidates.Add((file, "Poster"));
            else if (stem.Equals("fanart", StringComparison.OrdinalIgnoreCase)) candidates.Add((file, "Fanart"));
            else if (stem.Equals("thumb", StringComparison.OrdinalIgnoreCase)) candidates.Add((file, "Thumbnail"));
            else if (stem.Contains("-preview-", StringComparison.OrdinalIgnoreCase)) candidates.Add((file, "Preview"));
        }
        string extra = Path.Combine(targetDir, "extrafanart");
        if (Directory.Exists(extra))
            foreach (string file in Directory.EnumerateFiles(extra, "*", SearchOption.TopDirectoryOnly))
                candidates.Add((file, "Preview"));
        if (candidates.Count == 0) return;
        await using SqliteConnection connection = await OpenWriteAsync(token).ConfigureAwait(false);
        foreach ((string path, string type) in candidates.DistinctBy(candidate => candidate.Path, PathCmp))
        {
            if (!File.Exists(path) || new FileInfo(path).Length <= 0) continue;
            await using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND lower(FilePath)=lower($path)";
            exists.Parameters.AddWithValueSafe("$movie", item.MovieId);
            exists.Parameters.AddWithValueSafe("$path", path);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(token).ConfigureAwait(false) ?? 0) > 0) continue;
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO Images(MovieId,ImageType,FilePath,ContentType,IsPrimary,IsLocked,Ownership,CreatedAt,UpdatedAt)
                VALUES($movie,$type,$path,'image/*',0,0,'Local',$at,$at)
                """;
            insert.Parameters.AddWithValueSafe("$movie", item.MovieId);
            insert.Parameters.AddWithValueSafe("$type", type);
            insert.Parameters.AddWithValueSafe("$path", path);
            insert.Parameters.AddWithValueSafe("$at", Now());
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task UpdateImagePathWithoutDuplicateAsync(SqliteConnection connection, SqliteTransaction transaction,
        long movieId, long imageId, string destination, string now, CancellationToken token)
    {
        long? actorId = null;
        string imageType = "";
        await using (var read = connection.CreateCommand()) {
            read.Transaction = transaction;
            read.CommandText = "SELECT ActorId, ImageType FROM Images WHERE Id=$id";
            read.Parameters.AddWithValueSafe("$id", imageId);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return;
            actorId = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            imageType = reader.GetString(1);
        }
        await using (var duplicate = connection.CreateCommand()) {
            duplicate.Transaction = transaction;
            duplicate.CommandText = """
                SELECT Id FROM Images
                 WHERE MovieId=$movie AND COALESCE(ActorId,0)=COALESCE($actor,0)
                   AND ImageType=$type AND FilePath=$dest COLLATE NOCASE AND Id<>$id
                 LIMIT 1
                """;
            duplicate.Parameters.AddWithValueSafe("$movie", movieId);
            duplicate.Parameters.AddWithValueSafe("$actor", actorId is null ? DBNull.Value : actorId.Value);
            duplicate.Parameters.AddWithValueSafe("$type", imageType);
            duplicate.Parameters.AddWithValueSafe("$dest", destination);
            duplicate.Parameters.AddWithValueSafe("$id", imageId);
            if (await duplicate.ExecuteScalarAsync(token) is not null) {
                await using var remove = connection.CreateCommand();
                remove.Transaction = transaction;
                remove.CommandText = "DELETE FROM Images WHERE Id=$id";
                remove.Parameters.AddWithValueSafe("$id", imageId);
                await remove.ExecuteNonQueryAsync(token);
                return;
            }
        }
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE Images SET FilePath=$dest, UpdatedAt=$at WHERE Id=$id";
        update.Parameters.AddWithValueSafe("$dest", destination);
        update.Parameters.AddWithValueSafe("$at", now);
        update.Parameters.AddWithValueSafe("$id", imageId);
        await update.ExecuteNonQueryAsync(token);
    }

    private static async Task UpdateNfoPathWithoutDuplicateAsync(SqliteConnection connection, SqliteTransaction transaction,
        long movieId, long nfoId, string destination, string now, CancellationToken token)
    {
        await using (var duplicate = connection.CreateCommand()) {
            duplicate.Transaction = transaction;
            duplicate.CommandText = """
                SELECT Id FROM NfoDocuments
                 WHERE MovieId=$movie AND FilePath=$dest COLLATE NOCASE AND Id<>$id
                 LIMIT 1
                """;
            duplicate.Parameters.AddWithValueSafe("$movie", movieId);
            duplicate.Parameters.AddWithValueSafe("$dest", destination);
            duplicate.Parameters.AddWithValueSafe("$id", nfoId);
            if (await duplicate.ExecuteScalarAsync(token) is not null) {
                await using var remove = connection.CreateCommand();
                remove.Transaction = transaction;
                remove.CommandText = "DELETE FROM NfoDocuments WHERE Id=$id";
                remove.Parameters.AddWithValueSafe("$id", nfoId);
                await remove.ExecuteNonQueryAsync(token);
                return;
            }
        }
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE NfoDocuments SET FilePath=$dest, UpdatedAt=$at WHERE Id=$id";
        update.Parameters.AddWithValueSafe("$dest", destination);
        update.Parameters.AddWithValueSafe("$at", now);
        update.Parameters.AddWithValueSafe("$id", nfoId);
        await update.ExecuteNonQueryAsync(token);
    }

    private static bool PreferSourceAsset(string source, string destination, string kind)
    {
        var src = new FileInfo(source);
        var dst = new FileInfo(destination);
        if (!src.Exists || !dst.Exists) return src.Exists;
        if (kind == "NFO") {
            bool sourceValid = IsValidMovieNfo(source);
            bool destinationValid = IsValidMovieNfo(destination);
            if (sourceValid != destinationValid) return sourceValid;
        } else {
            bool sourceValid = src.Length > 0;
            bool destinationValid = dst.Length > 0;
            if (sourceValid != destinationValid) return sourceValid;
        }
        if (src.LastWriteTimeUtc != dst.LastWriteTimeUtc)
            return src.LastWriteTimeUtc > dst.LastWriteTimeUtc;
        return src.Length > dst.Length;
    }

    private static bool IsValidMovieNfo(string path)
    {
        try {
            XDocument document = XDocument.Load(path, LoadOptions.None);
            return document.Root is not null
                && document.Root.Name.LocalName.Equals("movie", StringComparison.OrdinalIgnoreCase);
        } catch { return false; }
    }

    private static string UniqueAssetPath(string destination)
    {
        string directory = Path.GetDirectoryName(destination) ?? "";
        string stem = Path.GetFileNameWithoutExtension(destination);
        string extension = Path.GetExtension(destination);
        for (int index = 1; index < 10_000; index++)
        {
            string candidate = FileMutationPaths.SafePath(Path.Combine(directory, $"{stem}.{index}{extension}"));
            if (!File.Exists(candidate)) return candidate;
        }
        return FileMutationPaths.SafePath(Path.Combine(directory, $"{stem}.{Guid.NewGuid():N}{extension}"));
    }

    private static bool FilesEqual(string left, string right)
    {
        var l = new FileInfo(left);
        var r = new FileInfo(right);
        if (!l.Exists || !r.Exists || l.Length != r.Length) return false;
        using FileStream ls = File.OpenRead(left);
        using FileStream rs = File.OpenRead(right);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(ls), SHA256.HashData(rs));
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private async Task<long?> ClaimAsync(CancellationToken token)
    {
        await using var conn = await OpenWriteAsync(token).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(token).ConfigureAwait(false);
        await using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT Id FROM Tasks WHERE TaskType='StorageLayoutMigration' AND Status='Pending' ORDER BY Id ASC LIMIT 1";
        object? raw = await read.ExecuteScalarAsync(token).ConfigureAwait(false);
        if (raw is null or DBNull)
        {
            await tx.RollbackAsync(token).ConfigureAwait(false);
            return null;
        }
        long id = Convert.ToInt64(raw);
        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE Tasks SET Status='Running', Stage='Running', StartedAt=COALESCE(StartedAt,$at), UpdatedAt=$at WHERE Id=$id";
        upd.Parameters.AddWithValueSafe("$id", id);
        upd.Parameters.AddWithValueSafe("$at", Now());
        await upd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return id;
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using var conn = await OpenWriteAsync(token).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Tasks
               SET Status='Failed', Stage='Failed', ErrorMessage='上次目录迁移任务意外中断，可重新预览继续迁移。',
                   ResultSummary='上次目录迁移任务意外中断', CompletedAt=$at, UpdatedAt=$at
             WHERE TaskType='StorageLayoutMigration' AND Status IN ('Running','Preparing')
            """;
        cmd.Parameters.AddWithValueSafe("$at", Now());
        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private async Task<MigrationTaskPayload?> ReadTaskPayloadAsync(long taskId, CancellationToken token)
    {
        await using var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PayloadJson FROM Tasks WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$id", taskId);
        string? raw = (await cmd.ExecuteScalarAsync(token).ConfigureAwait(false))?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return JsonSerializer.Deserialize<MigrationTaskPayload>(raw);
    }

    private async Task EnsureNotCancelledAsync(long taskId, CancellationToken token)
    {
        await using var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Status, CancellationRequested FROM Tasks WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$id", taskId);
        await using var r = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (await r.ReadAsync(token).ConfigureAwait(false))
        {
            string status = r.IsDBNull(0) ? "" : r.GetString(0);
            bool cancelReq = !r.IsDBNull(1) && r.GetInt64(1) == 1;
            if (cancelReq || status == "Cancelled")
                throw new OperationCanceledException(token);
        }
    }

    private async Task UpdateProgressAsync(long taskId, string stage, double progress, int total, int completed, string summary, CancellationToken token)
    {
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Tasks SET Status=$st, Stage=$st, Progress=$p, TotalItems=$tot, CompletedItems=$done, ResultSummary=$sum, UpdatedAt=$at WHERE Id=$id";
            cmd.Parameters.AddWithValueSafe("$st", stage);
            cmd.Parameters.AddWithValueSafe("$p", progress);
            cmd.Parameters.AddWithValueSafe("$tot", Math.Max(1, total));
            cmd.Parameters.AddWithValueSafe("$done", completed);
            cmd.Parameters.AddWithValueSafe("$sum", summary);
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private async Task FinishTaskAsync(long taskId, string status, int total, int completed, string summary, string? error, CancellationToken token)
    {
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Tasks SET Status=$st, Stage=$st, Progress=100, TotalItems=$tot, CompletedItems=$done, ResultSummary=$sum, ErrorMessage=$err, CompletedAt=$at, UpdatedAt=$at WHERE Id=$id";
            cmd.Parameters.AddWithValueSafe("$st", status);
            cmd.Parameters.AddWithValueSafe("$tot", Math.Max(1, total));
            cmd.Parameters.AddWithValueSafe("$done", completed);
            cmd.Parameters.AddWithValueSafe("$sum", summary);
            cmd.Parameters.AddWithValueSafe("$err", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken token) =>
        SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);

    private Task<SqliteConnection> OpenWriteAsync(CancellationToken token) =>
        SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, token);

    /// <summary>
    /// Synchronously ensures a movie inside a per_movie_folder Standard library lives inside its own dedicated
    /// &lt;Code&gt;/ folder before images and NFO are written. Caller must already hold MediaMutationGuard for movieId.
    /// </summary>
    public static async Task<AutoPerMovieFolderResult> TryEnsureDedicatedMovieFolderForSyncAsync(
        string databasePath,
        MediaStoragePathResolver pathResolver,
        long movieId,
        string? resolvedCode,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) return new(false, null, null, null, null);
        MovieStorageContext ctx = await pathResolver.ResolveMovieContextAsync(movieId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(ctx.EffectiveLayoutMode, "per_movie_folder", StringComparison.OrdinalIgnoreCase)
            || ctx.LibraryId is not > 0
            || string.IsNullOrWhiteSpace(ctx.PrimaryVideoPath)
            || string.IsNullOrWhiteSpace(ctx.LibraryFolderRoot))
        {
            return new(false, null, null, null, null);
        }

        await SyncFolderClaimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var videos = new List<VideoFileRow>();
            string? currentMovieNfoPath = null;
            var nfoDocs = new List<NfoDocRow>();

            await using (var roConn = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false))
            {
                await using (var vCmd = roConn.CreateCommand())
                {
                    vCmd.CommandText = """
                        SELECT Id, FilePath, IsPrimary
                          FROM MediaFiles
                         WHERE MovieId=$m AND LibraryId=$lib AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'
                         ORDER BY IsPrimary DESC, Id ASC
                        """;
                    vCmd.Parameters.AddWithValueSafe("$m", movieId);
                    vCmd.Parameters.AddWithValueSafe("$lib", ctx.LibraryId.Value);
                    await using var vr = await vCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await vr.ReadAsync(cancellationToken).ConfigureAwait(false))
                        videos.Add(new(vr.GetInt64(0), vr.GetString(1), vr.GetInt64(2) == 1));
                }

                if (videos.Count == 0)
                    return new(false, null, null, null, null);

                await using (var mCmd = roConn.CreateCommand())
                {
                    mCmd.CommandText = "SELECT NfoPath FROM Movies WHERE Id=$m";
                    mCmd.Parameters.AddWithValueSafe("$m", movieId);
                    object? rawNfo = await mCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    currentMovieNfoPath = rawNfo is null or DBNull ? null : rawNfo.ToString();
                }

                if (await SqlitePriority.TableExistsAsync(roConn, "NfoDocuments", cancellationToken).ConfigureAwait(false))
                {
                    await using var nCmd = roConn.CreateCommand();
                    nCmd.CommandText = "SELECT Id, FilePath FROM NfoDocuments WHERE MovieId=$m AND trim(COALESCE(FilePath,''))<>''";
                    nCmd.Parameters.AddWithValueSafe("$m", movieId);
                    await using var nr = await nCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await nr.ReadAsync(cancellationToken).ConfigureAwait(false))
                        nfoDocs.Add(new(nr.GetInt64(0), nr.GetString(1)));
                }
            }

            if (!string.IsNullOrWhiteSpace(ctx.DedicatedMovieDirectory))
            {
                string dedicatedNorm = NormalizeRoot(ctx.DedicatedMovieDirectory);
                bool allInDedicated = videos.All(v =>
                {
                    string? d = Path.GetDirectoryName(Path.GetFullPath(v.FilePath));
                    return !string.IsNullOrWhiteSpace(d) && PathCmp.Equals(NormalizeRoot(d), dedicatedNorm);
                });
                if (allInDedicated)
                    return new(false, dedicatedNorm, videos[0].FilePath, null, null);
            }

            string effectiveCode = !string.IsNullOrWhiteSpace(resolvedCode) ? resolvedCode.Trim() : (ctx.Movie.Code ?? string.Empty).Trim();
            string folderSegment = !string.IsNullOrWhiteSpace(effectiveCode)
                ? SafeSegment(effectiveCode.ToUpperInvariant())
                : SafeSegment(Path.GetFileNameWithoutExtension(videos[0].FilePath), $"MOVIE-{movieId}");

            string targetDir;
            if (!string.IsNullOrWhiteSpace(ctx.DedicatedMovieDirectory))
            {
                targetDir = NormalizeRoot(ctx.DedicatedMovieDirectory);
            }
            else
            {
                string parentDir = NormalizeRoot(Path.GetDirectoryName(Path.GetFullPath(videos[0].FilePath))!);
                string candidate = Path.Combine(parentDir, folderSegment);
                var ownedVideoFullPaths = videos.Select(v => Path.GetFullPath(v.FilePath)).ToHashSet(PathCmp);
                bool occupiedByOther = await IsFolderOccupiedByOtherMovieAsync(databasePath, movieId, candidate, ownedVideoFullPaths, cancellationToken).ConfigureAwait(false);
                targetDir = occupiedByOther
                    ? Path.Combine(parentDir, $"{folderSegment}-{movieId}")
                    : candidate;
            }

            var videoMoves = new List<(long MediaFileId, string SourcePath, string DestinationPath, bool IsPrimary)>();
            var plannedVideoDests = new HashSet<string>(PathCmp);
            var subMoves = new List<(string SourcePath, string DestinationPath)>();
            var nfoMoves = new List<(string SourcePath, string DestinationPath)>();
            var seenSidecarSources = new HashSet<string>(PathCmp);

            foreach (VideoFileRow v in videos)
            {
                if (!File.Exists(v.FilePath))
                    return new(false, null, null, null, $"源视频文件不存在：{Path.GetFileName(v.FilePath)}");

                string destV = Path.Combine(targetDir, Path.GetFileName(v.FilePath));
                if (!plannedVideoDests.Add(destV))
                    return new(false, null, null, null, $"同片多文件重名，跳过自动归档：{Path.GetFileName(destV)}");

                if (!PathCmp.Equals(v.FilePath, destV))
                {
                    if (File.Exists(destV))
                        return new(false, null, null, null, $"目标位置已存在同名视频：{destV}");

                    videoMoves.Add((v.Id, v.FilePath, destV, v.IsPrimary));

                    string? oldDir = Path.GetDirectoryName(v.FilePath);
                    string stem = Path.GetFileNameWithoutExtension(v.FilePath);
                    if (!string.IsNullOrWhiteSpace(oldDir) && Directory.Exists(oldDir))
                    {
                        foreach (string file in Directory.EnumerateFiles(oldDir))
                        {
                            string ext = Path.GetExtension(file);
                            string fStem = Path.GetFileNameWithoutExtension(file);
                            bool stemMatch = fStem.Equals(stem, PathComp) || fStem.StartsWith(stem + ".", PathComp);
                            if (!stemMatch || !seenSidecarSources.Add(file)) continue;

                            string destSidecar = Path.Combine(targetDir, Path.GetFileName(file));
                            if (PathCmp.Equals(file, destSidecar) || File.Exists(destSidecar)) continue;

                            if (CompanionSubtitleExts.Contains(ext))
                                subMoves.Add((file, destSidecar));
                            else if (ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase) && fStem.Equals(stem, PathComp))
                                nfoMoves.Add((file, destSidecar));
                        }
                    }
                }
            }

            if (videoMoves.Count == 0)
                return new(false, targetDir, videos[0].FilePath, null, null);

            bool createdTargetDir = !Directory.Exists(targetDir);
            Directory.CreateDirectory(targetDir);

            var movedVideos = new List<(long MediaFileId, string Source, string Dest)>();
            var movedSubs = new List<(string Source, string Dest)>();
            var movedNfos = new List<(string Source, string Dest)>();

            try
            {
                foreach ((long mfId, string srcV, string dstV, _) in videoMoves)
                {
                    File.Move(srcV, dstV, overwrite: false);
                    movedVideos.Add((mfId, srcV, dstV));
                }

                foreach ((string srcS, string dstS) in subMoves)
                {
                    if (!File.Exists(srcS) || File.Exists(dstS)) continue;
                    File.Move(srcS, dstS, overwrite: false);
                    movedSubs.Add((srcS, dstS));
                }

                foreach ((string srcN, string dstN) in nfoMoves)
                {
                    if (!File.Exists(srcN) || File.Exists(dstN)) continue;
                    File.Move(srcN, dstN, overwrite: false);
                    movedNfos.Add((srcN, dstN));
                }

                string? newNfoPath = null;
                if (!string.IsNullOrWhiteSpace(currentMovieNfoPath))
                {
                    var matchedNfo = movedNfos.FirstOrDefault(n => PathCmp.Equals(n.Source, currentMovieNfoPath));
                    if (!string.IsNullOrWhiteSpace(matchedNfo.Dest))
                        newNfoPath = matchedNfo.Dest;
                }

                string now = Now();
                await SqliteBusyRetry.ExecuteAsync(async ct =>
                {
                    await using var conn = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct).ConfigureAwait(false);
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

                    foreach ((long mfId, _, string dstV) in movedVideos)
                    {
                        await using var mfCmd = conn.CreateCommand();
                        mfCmd.Transaction = tx;
                        mfCmd.CommandText = "UPDATE MediaFiles SET FilePath=$dest, NormalizedPath=$norm, UpdatedAt=$at WHERE Id=$id";
                        mfCmd.Parameters.AddWithValueSafe("$dest", dstV);
                        mfCmd.Parameters.AddWithValueSafe("$norm", NormalizePath(dstV));
                        mfCmd.Parameters.AddWithValueSafe("$at", now);
                        mfCmd.Parameters.AddWithValueSafe("$id", mfId);
                        await mfCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrWhiteSpace(newNfoPath))
                    {
                        await using var movCmd = conn.CreateCommand();
                        movCmd.Transaction = tx;
                        movCmd.CommandText = "UPDATE Movies SET NfoPath=$dest, UpdatedAt=$at WHERE Id=$id";
                        movCmd.Parameters.AddWithValueSafe("$dest", newNfoPath);
                        movCmd.Parameters.AddWithValueSafe("$at", now);
                        movCmd.Parameters.AddWithValueSafe("$id", movieId);
                        await movCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    foreach (NfoDocRow doc in nfoDocs)
                    {
                        var movedDoc = movedNfos.FirstOrDefault(n => PathCmp.Equals(n.Source, doc.FilePath));
                        if (string.IsNullOrWhiteSpace(movedDoc.Dest)) continue;
                        await UpdateNfoPathWithoutDuplicateAsync(conn, tx, movieId, doc.Id, movedDoc.Dest, now, ct).ConfigureAwait(false);
                    }

                    await using (var auditCmd = conn.CreateCommand())
                    {
                        auditCmd.Transaction = tx;
                        auditCmd.CommandText = """
                            INSERT INTO OperationAudit(OperationType, EntityType, EntityId, BeforeJson, AfterJson, CreatedAt)
                            VALUES('AutoPerMovieFolder', 'Movie', $id, $before, $after, $at)
                            """;
                        auditCmd.Parameters.AddWithValueSafe("$id", movieId);
                        auditCmd.Parameters.AddWithValueSafe("$before", JsonSerializer.Serialize(new
                        {
                            Videos = movedVideos.Select(v => v.Source).ToArray(),
                            Subtitles = movedSubs.Select(s => s.Source).ToArray(),
                            Nfos = movedNfos.Select(n => n.Source).ToArray(),
                        }));
                        auditCmd.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(new
                        {
                            TargetDirectory = targetDir,
                            Videos = movedVideos.Select(v => v.Dest).ToArray(),
                            Subtitles = movedSubs.Select(s => s.Dest).ToArray(),
                            Nfos = movedNfos.Select(n => n.Dest).ToArray(),
                        }));
                        auditCmd.Parameters.AddWithValueSafe("$at", now);
                        await auditCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);

                string primaryDest = videoMoves.FirstOrDefault(m => m.IsPrimary).DestinationPath
                    ?? movedVideos[0].Dest;
                LibraryCacheVersion.BumpMetadata(databasePath);
                SmartOrganizationReader.Invalidate(databasePath);
                return new(true, targetDir, primaryDest, newNfoPath, null);
            }
            catch
            {
                foreach ((string srcN, string dstN) in Enumerable.Reverse(movedNfos))
                {
                    try { if (File.Exists(dstN) && !File.Exists(srcN)) File.Move(dstN, srcN); } catch { }
                }
                foreach ((string srcS, string dstS) in Enumerable.Reverse(movedSubs))
                {
                    try { if (File.Exists(dstS) && !File.Exists(srcS)) File.Move(dstS, srcS); } catch { }
                }
                foreach ((_, string srcV, string dstV) in Enumerable.Reverse(movedVideos))
                {
                    try { if (File.Exists(dstV) && !File.Exists(srcV)) File.Move(dstV, srcV); } catch { }
                }
                if (createdTargetDir)
                {
                    try { if (Directory.Exists(targetDir) && !Directory.EnumerateFileSystemEntries(targetDir).Any()) Directory.Delete(targetDir); } catch { }
                }
                throw;
            }
        }
        finally
        {
            SyncFolderClaimGate.Release();
        }
    }

    private static async Task<bool> IsFolderOccupiedByOtherMovieAsync(
        string databasePath,
        long movieId,
        string candidateDir,
        HashSet<string> ownedVideoFullPaths,
        CancellationToken cancellationToken)
    {
        string normDir = NormalizeRoot(candidateDir);
        string prefixBack = normDir.ToLowerInvariant().Replace('/', '\\') + "\\";
        string prefixFwd = normDir.ToLowerInvariant().Replace('\\', '/') + "/";

        await using (var conn = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT FilePath FROM MediaFiles
                 WHERE MovieId<>$id AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing'
                   AND (lower(FilePath) LIKE $p1 ESCAPE '!' OR lower(FilePath) LIKE $p2 ESCAPE '!')
                """;
            cmd.Parameters.AddWithValueSafe("$id", movieId);
            cmd.Parameters.AddWithValueSafe("$p1", EscapeLike(prefixBack) + "%");
            cmd.Parameters.AddWithValueSafe("$p2", EscapeLike(prefixFwd) + "%");
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (r.IsDBNull(0)) continue;
                string? existingDir = Path.GetDirectoryName(Path.GetFullPath(r.GetString(0)));
                if (!string.IsNullOrWhiteSpace(existingDir) && PathCmp.Equals(NormalizeRoot(existingDir), normDir))
                    return true;
            }
        }

        if (Directory.Exists(normDir))
        {
            foreach (string entry in Directory.EnumerateFiles(normDir))
            {
                if (ProtectedVideoExts.Contains(Path.GetExtension(entry)) && !ownedVideoFullPaths.Contains(Path.GetFullPath(entry)))
                    return true;
            }
        }
        return false;
    }

    private static string EscapeLike(string value) =>
        value.Replace("!", "!!", StringComparison.Ordinal)
             .Replace("%", "!%", StringComparison.Ordinal)
             .Replace("_", "!_", StringComparison.Ordinal);
}
