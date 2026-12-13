using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualBasic.FileIO;

namespace LocalMediaManager.Bridge;

public sealed record SafeDeletePreviewCommand(IReadOnlyList<long> MovieIds, string Mode, bool DeleteDatabaseInfo = true, bool PreserveMovies = false, IReadOnlyList<long>? MediaFileIds = null);
public sealed record SafeDeleteExecuteCommand(string ConfirmationToken, bool ConfirmOriginalMedia = false, int? ConfirmCount = null, bool AllowPermanentDelete = false);
public sealed record SafeDeleteExecuteRequest(IReadOnlyList<long> MovieIds, string Mode, bool DeleteDatabaseInfo,
    string ConfirmationToken, bool ConfirmOriginalMedia = false, int? ConfirmCount = null, bool AllowPermanentDelete = false, bool PreserveMovies = false, IReadOnlyList<long>? MediaFileIds = null);
public sealed record SafeDeleteLaunchResult(long TaskId, string Status, int TotalItems, string Message) { public IReadOnlyList<long> TaskIds { get; init; } = []; }
public sealed record SafeDeletePreview(string Mode, bool DeleteDatabaseInfo, int MovieCount, long EstimatedBytes,
    bool DeletesOriginalMedia, bool RequiresStrongConfirmation, string ConfirmationToken,
    IReadOnlyList<string> Warnings, IReadOnlyList<SafeDeleteMoviePreview> Items, bool PreserveMovies = false,
    long FileCheckMs = 0, long MovieQueryMs = 0, long MediaFileQueryMs = 0,
    bool DowngradedToDatabaseOnly = false, string? DowngradeReason = null);
public sealed record SafeDeleteMoviePreview(long MovieId, string Code, string Title, string? PrimaryPath,
    bool PrimaryExists, long EstimatedBytes, IReadOnlyList<string> DatabaseInfo,
    IReadOnlyList<SafeDeletePathPreview> Files, IReadOnlyList<string> Warnings,
    bool DowngradedToDatabaseOnly = false, string? DowngradeReason = null);
public sealed record SafeDeletePathPreview(string Kind, string Path, bool Exists, long Size, bool WillDelete, string Status, string? Reason, string? IdentityTicket = null);
public sealed record SafeDeleteTaskPayload(string Mode, bool DeleteDatabaseInfo, IReadOnlyList<long> MovieIds,
    IReadOnlyList<SafeDeleteMoviePreview> Items, bool PreserveMovies = false, long PreviewMs = 0,
    long FileCheckMs = 0, long MovieQueryMs = 0, long MediaFileQueryMs = 0, string? TaskCreatedAt = null, bool PermanentConfirmed = false,
    IReadOnlyList<DuplicateMergeItemPlan>? DuplicateMerges = null, IReadOnlyList<long>? MediaFileIds = null);
public sealed record DuplicateMergeItemPlan(string GroupKey, long KeepMovieId, long SourceMovieId);
public sealed record SafeDeleteMovieResult(long MovieId, string Code, string Status, string Message,
    IReadOnlyList<SafeDeleteFileResult> Files, long? AuditId);
public sealed record SafeDeleteFileResult(string Path, string Kind, string Status, string Message);
public sealed record SafeDeleteTaskResult(int Total, int Success, int Failed, IReadOnlyList<SafeDeleteMovieResult> Items);

public sealed partial class SafeDeleteWorkflowService(
    string databasePath,
    ProductWriter writer,
    TaskLogService logs,
    Func<bool>? recycleBinAvailable = null,
    IPermanentFileDeletion? permanentFiles = null,
    string? orphanImageRoot = null,
    bool autoCleanupManagedResources = false,
    MediaStoragePathResolver? mediaStorageResolver = null,
    Action<IReadOnlyCollection<long>, IReadOnlyCollection<long>?>? onMoviesDeleted = null,
    RemoteConnectionService? remoteConnections = null,
    MetadataProviderSettingsService? providerSettings = null) : BackgroundService
{
    private sealed record CloudVideoDeleteTarget(
        MediaLibraryStorageType StorageType,
        long RemoteConnectionId,
        RemoteNetworkPolicy NetworkPolicy,
        string Protocol,
        string ExistsState);
    private static readonly HashSet<string> Modes = new(StringComparer.OrdinalIgnoreCase) { "metadata", "media", "permanent" };
    private const string DatabaseOnlyDowngradeReason = "所属媒体库已不存在，已自动切换为仅清理数据库记录，不会删除硬盘文件。";
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> confirmations = new();
    private readonly ConcurrentDictionary<string, SafeDeleteMoviePreview[]> permanentPreviews = new();
    // The UI always previews before execute. Reuse that exact preview for
    // non-permanent deletes instead of running every movie/file check twice.
    private readonly ConcurrentDictionary<string, (SafeDeletePreview Preview, DateTimeOffset Expires)> previewCache = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    // Durable receipts are read-modify-write JSON in Tasks. Serialize them even
    // when independent movie file deletions run concurrently.
    private readonly SemaphoreSlim receiptGate = new(1, 1);
    private readonly ConcurrentDictionary<long, Task> postDeleteCleanups = new();
    private readonly CancellationTokenSource postDeleteShutdown = new();
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var source) ? source.CancelAsync() : Task.CompletedTask;
    internal Task WaitForPostDeleteCleanupAsync() => Task.WhenAll(postDeleteCleanups.Values.ToArray());
    private readonly ConcurrentDictionary<long, long> taskCreateTimings = new();

    public Task<SafeDeletePreview> PreviewAsync(SafeDeletePreviewCommand command, CancellationToken token = default) =>
        PreviewAsync(command, allowSharedVideoRetention: false, token);

    internal async Task<SafeDeletePreview> PreviewAsync(SafeDeletePreviewCommand command, bool allowSharedVideoRetention, CancellationToken token = default)
    {
        string mode = NormalizeMode(command.Mode);
        EnsureMediaDeleteSupported(mode);
        long[] ids = command.MovieIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length == 0) throw new ArgumentException("请选择至少 1 部影片。");
        long[]? mediaFileIds = command.MediaFileIds?.Distinct().Where(id => id > 0).ToArray();
        if (mediaFileIds is { Length: 0 } || (mediaFileIds is not null && mode is not ("media" or "permanent"))) throw new ArgumentException("单文件删除仅支持受控永久删除或媒体删除模式。");
        if (mediaFileIds is not null && !command.PreserveMovies) throw new ArgumentException("单文件删除必须保留所属影片记录。");

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        if (!string.Equals(mode, "metadata", StringComparison.OrdinalIgnoreCase))
            await EnsureNoReadOnlySidecarMediaDeleteAsync(connection, ids, mediaFileIds, token);
        var metrics = new PreviewMetrics();
        var items = await BuildMoviesPreviewBatchAsync(connection, ids, mode, command.DeleteDatabaseInfo, token, metrics, mediaFileIds);
        if (mediaFileIds is not null && items.SelectMany(item => item.Files).Count(file => file.Kind == "Video") != mediaFileIds.Length)
            throw new KeyNotFoundException("所选媒体文件不存在，或不属于当前影片。");
        if (mediaFileIds is not null)
            foreach (long id in ids) {
                int plannedForMovie = items.FirstOrDefault(i => i.MovieId == id)?.Files.Count(f => f.Kind == "Video") ?? 0;
                long totalVideosForMovie = await ScalarLongAsync(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video'", token, ("$movie", id));
                if (plannedForMovie == 0 || totalVideosForMovie <= plannedForMovie)
                    throw new InvalidOperationException("每部影片至少需保留一个其他视频文件，请勿删除影片的全部视频。");
            }

        if (mode == "permanent") {
            if ((command.PreserveMovies && mediaFileIds is null) || !command.DeleteDatabaseInfo) throw new ArgumentException("永久删除必须清理所选影片，不支持隐式重复合并模式。");
            await PreparePermanentBatchAsync(connection, items, allowSharedVideoRetention, token, command.PreserveMovies);
        }
        long bytes = items.SelectMany(item => item.Files).Where(file => file.WillDelete).DistinctBy(file => file.Path).Sum(file => file.Size);
        bool downgradedToDatabaseOnly = items.Any(item => item.DowngradedToDatabaseOnly);
        int willDeleteVideoCount = items.SelectMany(item => item.Files).Count(file => file.Kind == "Video" && file.WillDelete);
        int cloudOpenListDeleteCount = items.SelectMany(item => item.Files).Count(file => file.Kind == "Video" && file.WillDelete && file.Status == "CloudOpenList");
        int cloudRetainedCount = items.SelectMany(item => item.Files).Count(file => file.Kind == "Video" && !file.WillDelete && file.Status == "CloudRetained");
        bool deletesOriginal = mode != "metadata" && willDeleteVideoCount > 0;
        int sharedVideoCount = items.SelectMany(item => item.Files).Count(file => file.Kind == "Video" && !file.WillDelete && file.Status == "Shared");
        var warnings = new List<string> {
            mode == "metadata"
                ? "仅移除数据库中的影片记录与关联关系，不删除原始媒体文件；明确归属该影片的受控图片与缓存将同步清理。"
                : mode == "permanent"
                    ? (command.PreserveMovies && mediaFileIds is not null
                        ? "仅永久删除选中的多余/重复视频文件；每部影片会至少保留 1 个视频，评分、收藏、标签、元数据与封面完整保留。"
                        : sharedVideoCount > 0 && willDeleteVideoCount == 0
                            ? "不会删除物理视频文件，仅清理多余资料库记录；共享同一路径的原视频文件完整保留。"
                            : cloudOpenListDeleteCount > 0
                                ? "将通过 OpenList 删除对应网盘原文件（115 等网盘一般移入网盘回收站，部分网盘为不可逆删除），同时清理软件资料库记录与受控图片；如只需删软件记录，请点「仅从软件移除记录」。"
                                : cloudRetainedCount > 0 && willDeleteVideoCount == 0
                                    ? "当前网盘/挂载类型不支持直接删除远端源文件，本次仅清理软件资料库记录与受控图片，原视频文件完整保留。"
                                    : "删除选中影片的全部视频和资料库记录；明确归属该影片的受控图片与缓存将同步清理，共享图片及原视频目录内外部文件完整保留。")
                    : "此操作将删除原始影片文件，默认移动到系统回收站；明确归属该影片的受控图片与缓存将同步清理。",
            "只删除数据库已登记且可明确归属当前影片的文件；无法确认归属的附近文件不会被删除。"
        };
        if (mode == "permanent" && cloudOpenListDeleteCount > 0 && (items.Count > 1 || cloudOpenListDeleteCount > 1))
            warnings.Add($"【批量网盘删除提醒】本次将通过 OpenList 连续删除 {cloudOpenListDeleteCount} 个网盘原文件，提交后无法从本软件撤销；请仔细核对待删列表，或改为「仅从软件移除记录（保留原文件）」。");
        if (mode == "media" && command.DeleteDatabaseInfo)
            warnings.Add(command.PreserveMovies
                ? "重复处理模式只删除目标 MediaFile，影片及评分、收藏、标签和元数据始终保留。"
                : "只有影片文件成功移入回收站后，才会删除对应数据库记录；失败项会保留记录。");
        if (downgradedToDatabaseOnly)
            warnings.Add(DatabaseOnlyDowngradeReason);

        string confirmation = Token(mode, command.DeleteDatabaseInfo, items);
        if (mode == "permanent") {
            confirmation = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            foreach (var stale in confirmations.Where(pair => pair.Value.Expires < DateTimeOffset.UtcNow).ToArray()) { confirmations.TryRemove(stale.Key, out _); permanentPreviews.TryRemove(stale.Key, out _); }
            if (confirmations.Count >= 100) throw new InvalidOperationException("删除预览过多，请等待已有确认过期。");
            confirmations[confirmation] = (Token(mode, command.DeleteDatabaseInfo, items), DateTimeOffset.UtcNow.AddMinutes(15));
            permanentPreviews[confirmation] = items.ToArray();
        }
        var result = new SafeDeletePreview(mode, command.DeleteDatabaseInfo, items.Count, bytes, deletesOriginal,
            deletesOriginal, confirmation, warnings, items, command.PreserveMovies,
            metrics.FileCheckMs, metrics.MovieQueryMs, metrics.MediaFileQueryMs,
            downgradedToDatabaseOnly, downgradedToDatabaseOnly ? DatabaseOnlyDowngradeReason : null);
        if (mode != "permanent") {
            var now = DateTimeOffset.UtcNow;
            foreach (var stale in previewCache.Where(pair => pair.Value.Expires < now).ToArray())
                previewCache.TryRemove(stale.Key, out _);
            if (previewCache.Count >= 100)
                foreach (var stale in previewCache.OrderBy(pair => pair.Value.Expires).Take(20).ToArray())
                    previewCache.TryRemove(stale.Key, out _);
            previewCache[confirmation] = (result, now.AddMinutes(15));
        }
        return result;
    }

    private static async Task EnsureNoReadOnlySidecarMediaDeleteAsync(
        SqliteConnection connection, long[] movieIds, long[]? mediaFileIds, CancellationToken token)
    {
        if (!await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", token))
            return;
        await using SqliteCommand cmd = connection.CreateCommand();
        if (mediaFileIds is { Length: > 0 }) {
            cmd.CommandText = """
                SELECT COUNT(*)
                  FROM MediaFiles f
                  JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.Id IN (SELECT value FROM json_each($fileIds))
                   AND COALESCE(l.IsReadOnlySidecar,0)=1
                """;
            cmd.Parameters.AddWithValueSafe("$fileIds", JsonSerializer.Serialize(mediaFileIds));
        } else {
            cmd.CommandText = """
                SELECT COUNT(*)
                  FROM MediaFiles f
                  JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.MovieId IN (SELECT value FROM json_each($movieIds))
                   AND f.MediaType='Video'
                   AND COALESCE(l.IsReadOnlySidecar,0)=1
                """;
            cmd.Parameters.AddWithValueSafe("$movieIds", JsonSerializer.Serialize(movieIds));
        }
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token) ?? 0L) > 0)
            throw new InvalidOperationException("所选影片属于只读资料库，禁止删除原始磁盘文件；如需清理记录请使用「仅从资料库移除」。");
    }

    private void EnsureMediaDeleteSupported(string mode)
    {
        if (mode == "permanent" && permanentFiles is null && remoteConnections is null)
            throw new PlatformNotSupportedException("当前运行环境未启用受控永久删除能力，文件与数据库均未修改。");
        if (mode == "media" && !(recycleBinAvailable?.Invoke() ?? OperatingSystem.IsWindows()))
            throw new PlatformNotSupportedException("当前 Server 运行环境不支持将原始媒体文件移入系统回收站；原始文件和影片资料均未修改。若只需从资料库移除影片，请在影片详情页选择“从资料库移除”。");
    }

    public async Task<SafeDeleteLaunchResult> ExecuteAsync(SafeDeletePreviewCommand previewCommand,
        SafeDeleteExecuteCommand executeCommand, CancellationToken token = default,
        IReadOnlyList<DuplicateMergeItemPlan>? duplicateMerges = null)
    {
        EnsureMediaDeleteSupported(NormalizeMode(previewCommand.Mode));
        if (!string.Equals(NormalizeMode(previewCommand.Mode), "metadata", StringComparison.OrdinalIgnoreCase)) {
            await using SqliteConnection guardDb = await OpenAsync(SqliteOpenMode.ReadOnly, token);
            long[] guardMovieIds = previewCommand.MovieIds.Distinct().Where(id => id > 0).ToArray();
            long[]? guardFileIds = previewCommand.MediaFileIds?.Distinct().Where(id => id > 0).ToArray();
            if (guardMovieIds.Length > 0)
                await EnsureNoReadOnlySidecarMediaDeleteAsync(guardDb, guardMovieIds, guardFileIds, token);
        }
        var requestTimer = Stopwatch.StartNew();
        SafeDeletePreview preview;
        if (NormalizeMode(previewCommand.Mode) == "permanent") {
            long[]? mediaFileIds = previewCommand.MediaFileIds?.Distinct().Where(id => id > 0).ToArray();
            if (!confirmations.TryGetValue(executeCommand.ConfirmationToken, out var grant) || grant.Expires < DateTimeOffset.UtcNow
                || !permanentPreviews.TryGetValue(executeCommand.ConfirmationToken, out var planned)
                || !planned.Select(item => item.MovieId).Order().SequenceEqual(previewCommand.MovieIds.Distinct().Order()))
                throw new UnauthorizedAccessException("删除确认已失效，请重新预览。");
            bool plannedDeletesOriginal = planned.SelectMany(item => item.Files).Any(file => file.Kind == "Video" && file.WillDelete);
            if (!executeCommand.AllowPermanentDelete
                || executeCommand.ConfirmCount != previewCommand.MovieIds.Distinct().Count()
                || (previewCommand.PreserveMovies && mediaFileIds is null or { Length: 0 }) || !previewCommand.DeleteDatabaseInfo)
                throw new UnauthorizedAccessException("批量清理必须明确确认影片数量。");
            if (mediaFileIds is { Length: > 0 } && (duplicateMerges is not null || !previewCommand.PreserveMovies))
                throw new ArgumentException("单文件删除不支持重复合并且必须保留所属影片。");
            if (grant.Token != Token("permanent", true, planned)) throw new UnauthorizedAccessException("删除范围已变化。");
            bool downgraded = planned.Any(item => item.DowngradedToDatabaseOnly);
            // A user may explicitly choose "remove database record only" even when
            // the whitelist inspection found a deletable source file. Convert the
            // already validated plan into a retained-files plan instead of
            // rejecting the request and leaving the dialog dead.
            if (plannedDeletesOriginal && !executeCommand.ConfirmOriginalMedia) {
                planned = planned.Select(item => item with {
                    Files = item.Files.Select(file => file.Kind == "Video"
                        ? file with {
                            IdentityTicket = null,
                            WillDelete = false,
                            Status = file.Exists ? "Retained" : "Missing",
                            Reason = "用户选择仅移除数据库记录，保留磁盘源文件。",
                        }
                        : file).ToList(),
                }).ToArray();
                plannedDeletesOriginal = false;
                downgraded = true;
            }
            preview = new("permanent", true, planned.Length, planned.SelectMany(item => item.Files).Where(file => file.WillDelete).Sum(file => file.Size),
                plannedDeletesOriginal, plannedDeletesOriginal,
                executeCommand.ConfirmationToken, [], planned, previewCommand.PreserveMovies,
                DowngradedToDatabaseOnly: downgraded, DowngradeReason: downgraded ? DatabaseOnlyDowngradeReason : null);
        } else {
            string mode = NormalizeMode(previewCommand.Mode);
            long[] requestedIds = previewCommand.MovieIds.Distinct().Order().ToArray();
            SafeDeletePreview? cachedPreview = null;
            if (previewCommand.MediaFileIds is null
                && previewCache.TryGetValue(executeCommand.ConfirmationToken, out var cached)
                && cached.Expires > DateTimeOffset.UtcNow
                && cached.Preview.Mode == mode
                && cached.Preview.DeleteDatabaseInfo == previewCommand.DeleteDatabaseInfo
                && cached.Preview.PreserveMovies == previewCommand.PreserveMovies
                && cached.Preview.Items.Select(item => item.MovieId).Order().SequenceEqual(requestedIds))
                cachedPreview = cached.Preview;
            preview = cachedPreview ?? await PreviewAsync(previewCommand, token);
        }
        long previewMs = requestTimer.ElapsedMilliseconds;
        if (preview.Mode != "permanent") VerifyToken(preview, executeCommand.ConfirmationToken);
        if (preview.DeletesOriginalMedia && !executeCommand.ConfirmOriginalMedia)
            throw new UnauthorizedAccessException("删除原始影片文件需要额外确认。");
        if (duplicateMerges is not null && (preview.Mode != "permanent" || duplicateMerges.Count != preview.MovieCount
            || !duplicateMerges.Select(plan => plan.SourceMovieId).Order().SequenceEqual(preview.Items.Select(item => item.MovieId).Order())
            || duplicateMerges.Select(plan => plan.SourceMovieId).Distinct().Count() != duplicateMerges.Count
            || duplicateMerges.Any(plan => plan.KeepMovieId <= 0 || plan.KeepMovieId == plan.SourceMovieId
                || preview.Items.Any(item => item.MovieId == plan.KeepMovieId))))
            throw new ArgumentException("重复删除计划与确认的视频范围不一致。");
        if (preview.Mode == "permanent")
            await ReleaseTerminalProtectionsAsync(preview.Items.Select(item => item.MovieId).ToArray(), token);
        string taskType = preview.Mode != "metadata" ? "DeleteMedia" : "DeleteMetadata";
        string taskCreatedAt = Now();
        string payload = JsonSerializer.Serialize(new SafeDeleteTaskPayload(preview.Mode, preview.DeleteDatabaseInfo,
            preview.Items.Select(item => item.MovieId).ToArray(), preview.Items, preview.PreserveMovies, previewMs,
            preview.FileCheckMs, preview.MovieQueryMs, preview.MediaFileQueryMs, taskCreatedAt, preview.Mode == "permanent", duplicateMerges, previewCommand.MediaFileIds));
        var taskCreateTimer = Stopwatch.StartNew();
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteTransaction? acceptance = duplicateMerges is null ? null : connection.BeginTransaction(deferred: true);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = acceptance;
        command.CommandText = """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
            VALUES($type,'Pending','Pending',0,$total,0,$payload,$at,$at);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValueSafe("$type", taskType);
        command.Parameters.AddWithValueSafe("$total", preview.MovieCount);
        command.Parameters.AddWithValueSafe("$payload", payload);
        command.Parameters.AddWithValueSafe("$at", Now());
        if (preview.Mode == "permanent" && !confirmations.TryRemove(executeCommand.ConfirmationToken, out _))
            throw new UnauthorizedAccessException("该删除确认已被提交，请检查任务中心。");
        long taskId = Convert.ToInt64(await command.ExecuteScalarAsync(token));
        if (duplicateMerges is not null) {
            foreach (var keeper in duplicateMerges.GroupBy(plan => plan.KeepMovieId)) {
                await using var protect = connection.CreateCommand();
                protect.Transaction = acceptance;
                protect.CommandText = """
                    INSERT INTO DeleteProtections(ProtectionKey,MovieId,TaskId,PlanJson,BackupPath,CreatedAt)
                    SELECT 'duplicate-keeper:'||$task||':'||$keep,$keep,$task,$plan,'',$at
                    FROM Movies WHERE Id=$keep
                    """;
                protect.Parameters.AddWithValueSafe("$task", taskId);
                protect.Parameters.AddWithValueSafe("$keep", keeper.Key);
                protect.Parameters.AddWithValueSafe("$plan", JsonSerializer.Serialize(keeper.OrderBy(plan => plan.SourceMovieId).ToArray()));
                protect.Parameters.AddWithValueSafe("$at", Now());
                if (await protect.ExecuteNonQueryAsync(token) != 1)
                    throw new InvalidOperationException("保留影片已不存在，未创建重复删除任务。");
            }
            await acceptance!.CommitAsync(token);
        }
        if (preview.Mode == "permanent") { confirmations.TryRemove(executeCommand.ConfirmationToken, out _); permanentPreviews.TryRemove(executeCommand.ConfirmationToken, out _); }
        long taskCreateMs = taskCreateTimer.ElapsedMilliseconds;
        taskCreateTimings[taskId] = taskCreateMs;
        var logTimer = Stopwatch.StartNew();
        try { await logs.EnqueueDetachedAsync(taskId, "Info", $"{TaskLabel(taskType)}已创建，等待执行。", token); }
        catch (Exception error) {
            // The task and its durable fences have already committed. Reporting this
            // request as rejected would invite a second destructive submission.
            Console.Error.WriteLine($"Delete task {taskId} accepted, but acceptance log failed: {error.GetType().Name}");
            DeleteDiagnosticStage.Record("DELETE_ACCEPTANCE_LOG", taskId, logTimer.Elapsed.TotalMilliseconds,
                "Failed", 1, new() { ["error"] = error.GetType().Name });
        }
        _ = logTimer.ElapsedMilliseconds;
        DeleteDiagnosticStage.Record("DELETE_ACCEPTANCE", taskId, requestTimer.Elapsed.TotalMilliseconds,
            "Accepted", preview.MovieCount, new() { ["taskCreateMs"] = taskCreateMs, ["previewMs"] = previewMs });
        TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        return new(taskId, "Pending", preview.MovieCount, $"{TaskLabel(taskType)}已进入任务中心。");
    }

    public Task<SafeDeleteLaunchResult> ExecuteAsync(SafeDeleteExecuteRequest request, CancellationToken token = default) =>
        ExecuteAsync(new SafeDeletePreviewCommand(request.MovieIds, request.Mode, request.DeleteDatabaseInfo, request.PreserveMovies, request.MediaFileIds),
            new SafeDeleteExecuteCommand(request.ConfirmationToken, request.ConfirmOriginalMedia, request.ConfirmCount, request.AllowPermanentDelete), token);

    public async Task ReleaseTerminalProtectionsAsync(IReadOnlyList<long> movieIds, CancellationToken token = default)
    {
        long[] ids = movieIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length == 0) return;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        string idsJson = JsonSerializer.Serialize(ids);
        await using (SqliteCommand active = connection.CreateCommand()) {
            active.Transaction = (SqliteTransaction)transaction;
            active.CommandText = """
                SELECT p.MovieId,p.TaskId,COALESCE(t.Status,'Unknown')
                  FROM DeleteProtections p LEFT JOIN Tasks t ON t.Id=p.TaskId
                 WHERE p.MovieId IN (SELECT value FROM json_each($ids))
                   AND COALESCE(t.Status,'Unknown') NOT IN ('Failed','Cancelled','Completed','CompletedWithErrors')
                 ORDER BY p.MovieId,p.TaskId
                """;
            active.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader reader = await active.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                throw new InvalidOperationException($"影片 ID {reader.GetInt64(0)} 仍由任务 #{reader.GetInt64(1)}（{reader.GetString(2)}）执行中，未提交新的删除计划。");
        }
        await using SqliteCommand release = connection.CreateCommand();
        release.Transaction = (SqliteTransaction)transaction;
        release.CommandText = """
            DELETE FROM DeleteProtectedPaths
             WHERE ProtectionKey IN (SELECT ProtectionKey FROM DeleteProtections WHERE MovieId IN (SELECT value FROM json_each($ids)));
            DELETE FROM DeleteProtections WHERE MovieId IN (SELECT value FROM json_each($ids));
            """;
        release.Parameters.AddWithValueSafe("$ids", idsJson);
        await release.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public Task<TaskMutationResult> PauseAsync(long id) => UpdateCommandAsync(id, "Paused", "Paused", "删除任务已暂停。", false);
    public async Task<TaskMutationResult> ResumeAsync(long id)
    {
        TaskMutationResult result = await UpdateCommandAsync(id, "Pending", "Pending", "删除任务已继续。", false);
        TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        return result;
    }

    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        bool duplicate = await IsDuplicateDeleteTaskAsync(id);
        string message = duplicate
            ? "重复影片删除已取消；成功项不会回滚，未完成项及保留影片受恢复保护。请在任务中心重试原任务，勿新建相同删除计划。"
            : "删除任务已取消；已成功处理的项目不会回滚。";
        var result = await UpdateCommandAsync(id, "Cancelled", "Cancelled", message, true);
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel();
        return result;
    }

    public async Task<SafeDeleteLaunchResult> RetryAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        TaskSnapshot snapshot = await ReadSnapshotAsync(connection, id);
        if (!IsDeleteTask(snapshot.Type)) throw new KeyNotFoundException("删除任务不存在。");
        if (snapshot.Status is not ("Failed" or "Cancelled" or "CompletedWithErrors"))
            throw new InvalidOperationException("只有失败、部分失败或已取消的删除任务可以重试。");
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Pending',Stage='Pending',Progress=0,ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,RetryCount=RetryCount+1,UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Info", "删除任务已重新进入队列；已成功项目不会重复执行。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        return new(id, "Pending", (int)snapshot.TotalItems,
            await IsDuplicateDeleteTaskAsync(id) ? "重复影片删除已重新进入队列；恢复保护将在未完成项成功后解除。" : "删除任务已重新进入队列。");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await postDeleteShutdown.CancelAsync(); } catch { /* ignore */ }
        try { await Task.WhenAll(postDeleteCleanups.Values.ToArray()); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Console.Error.WriteLine($"Post-delete cleanup stop skipped: {error.Message}"); }
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Safe delete runner");
        try { await RecoverInterruptedAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Safe delete recovery skipped: {error}"); }
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.SafeDelete);
                long? taskId = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (taskId is null) { await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.SafeDelete, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken); continue; }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[taskId.Value] = linked;
                try { await RunAsync(taskId.Value, linked.Token); }
                finally { cancellations.TryRemove(taskId.Value, out _); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "safe delete worker", worker: "SafeDeleteWorkflowService"); await errorBackoff.DelayAfterFailureAsync(error, stoppingToken); }
        }
    }

    private async Task RunAsync(long taskId, CancellationToken token)
    {
        if(await RunResourceTaskAsync(taskId,token)) return;
        var workflowTimer = Stopwatch.StartNew();
        var metrics = new DeletePerformanceMetrics { TaskCreateMs = taskCreateTimings.TryRemove(taskId, out long createdMs) ? createdMs : 0 };
        SafeDeleteTaskPayload payload = await ReadPayloadAsync(taskId, token);
        DateTimeOffset workflowStartedAt = DateTimeOffset.UtcNow;
        metrics.QueueWaitMs = Math.Max(0, (long)(workflowStartedAt - ParseTimestamp(payload.TaskCreatedAt, workflowStartedAt)).TotalMilliseconds);
        SafeDeleteTaskResult? previous = await ReadPreviousResultAsync(taskId, token);
        HashSet<long> alreadySucceeded = previous?.Items.Where(item => item.Status == "Success").Select(item => item.MovieId).ToHashSet() ?? [];
        var results = previous?.Items.Where(item => item.Status == "Success").ToList() ?? [];
        var pendingItems = payload.Items.Where(item => !alreadySucceeded.Contains(item.MovieId)).ToList();
        using var taskDiagnostic = new DeleteDiagnosticStage("DELETE_EXECUTION", taskId, count: pendingItems.Count);
        DeleteDiagnosticStage.Record("DELETE_QUEUE_WAIT", taskId, metrics.QueueWaitMs, "Started", pendingItems.Count);
        int completed = alreadySucceeded.Count;
        try {
            var logTimer = Stopwatch.StartNew();
            await logs.WriteAsync(taskId, "Info", $"开始{(payload.Mode != "metadata" ? "删除影片" : "删除信息")}，待处理 {pendingItems.Count} 项。", token);
            metrics.TaskLogWriteMs += logTimer.ElapsedMilliseconds;
            var resultsGate = new object();
            using var progressGate = new SemaphoreSlim(1, 1);
            var lastProgressPersist = Stopwatch.StartNew();
            async Task ProcessItem(SafeDeleteMoviePreview item, CancellationToken itemToken) {
                itemToken.ThrowIfCancellationRequested();
                await EnsureRunnableAsync(taskId, itemToken);
                SafeDeleteMovieResult result = payload.Mode == "permanent"
                    ? await DeletePermanentCoreAsync(taskId, item, payload.PermanentConfirmed,
                        payload.DuplicateMerges?.FirstOrDefault(plan => plan.SourceMovieId == item.MovieId), payload.DuplicateMerges, payload.PreserveMovies, payload.MediaFileIds, itemToken)
                    : payload.Mode == "media"
                    ? await DeleteMediaItemAsync(taskId, item, payload.DeleteDatabaseInfo, payload.PreserveMovies,
                        payload.MediaFileIds, previous?.Items.FirstOrDefault(result => result.MovieId == item.MovieId), metrics, itemToken)
                    : await DeleteMetadataItemAsync(item, metrics, itemToken);
                lock (resultsGate) results.Add(result);
                int done = Interlocked.Increment(ref completed);
                bool shouldPersistProgress = done == payload.Items.Count
                    || result.Status != "Success"
                    || done % 3 == 0
                    || lastProgressPersist.ElapsedMilliseconds >= 1000;
                if (payload.Mode != "permanent" && shouldPersistProgress) {
                    await progressGate.WaitAsync(itemToken);
                    SafeDeleteMovieResult[] snapshot;
                    try {
                        lock (resultsGate) snapshot = results.ToArray();
                        var progressTimer = Stopwatch.StartNew();
                        await PersistProgressAsync(taskId, payload.Items.Count, done, snapshot.ToList(), CancellationToken.None);
                        metrics.TaskProgressWriteMs += progressTimer.ElapsedMilliseconds;
                        lastProgressPersist.Restart();
                    } finally { progressGate.Release(); }
                }
                var itemLogTimer = Stopwatch.StartNew();
                await logs.EnqueueDetachedAsync(taskId, result.Status == "Success" ? "Info" : "Error",
                    $"{item.Code}: {result.Message}", itemToken);
                metrics.TaskLogWriteMs += itemLogTimer.ElapsedMilliseconds;
            }
            if (payload.Mode == "metadata") {
                await RunMetadataBatchesAsync(taskId, payload.Items.Count, pendingItems, results, metrics, token);
            } else if (payload.Mode == "permanent" && pendingItems.Count > 1 && !(payload.PreserveMovies && payload.MediaFileIds is { Count: > 0 })) {
                await RunPermanentBatchesAsync(taskId, payload, pendingItems, results, metrics, token);
            } else {
                foreach (SafeDeleteMoviePreview item in pendingItems) await ProcessItem(item, token);
            }
            var completeTimer = Stopwatch.StartNew();
            TaskCompletionSource? cleanupGate = null;
            bool deletedFullMovies = payload.Mode == "metadata"
                || (payload.Mode == "permanent" && !(payload.PreserveMovies && payload.MediaFileIds is { Count: > 0 }))
                || (payload.Mode == "media" && payload.DeleteDatabaseInfo && !payload.PreserveMovies);
            if (autoCleanupManagedResources && deletedFullMovies) {
                SafeDeleteMovieResult[] succeededItems = results
                    .Where(item => item.Status == "Success")
                    .ToArray();
                long[] succeededMovieIds = succeededItems
                    .Select(item => item.MovieId)
                    .Distinct()
                    .ToArray();
                if (succeededMovieIds.Length > 0) {
                    var succeededMovieCodes = new Dictionary<long, string>();
                    foreach (SafeDeleteMovieResult item in succeededItems) {
                        if (!string.IsNullOrWhiteSpace(item.Code))
                            succeededMovieCodes.TryAdd(item.MovieId, item.Code);
                    }
                    cleanupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    ScheduleManagedResourceCleanup(taskId, succeededMovieIds, cleanupGate.Task, succeededMovieCodes);
                }
            }
            try {
                await CompleteTaskAsync(taskId, payload.Items.Count, results, metrics, token);
                if (onMoviesDeleted is not null) {
                    long[]? deletedMediaFileIds = payload.PreserveMovies && payload.MediaFileIds is { Count: > 0 }
                        ? payload.MediaFileIds.Where(id => id > 0).Distinct().ToArray()
                        : null;
                    long[] deletedMovieIds = deletedMediaFileIds is { Length: > 0 }
                        ? []
                        : results
                            .Where(item => item.Status == "Success" && item.MovieId > 0)
                            .Select(item => item.MovieId)
                            .Distinct()
                            .ToArray();
                    bool hasSucceeded = results.Any(item => item.Status == "Success");
                    if (hasSucceeded && (deletedMovieIds.Length > 0 || (deletedMediaFileIds?.Length ?? 0) > 0)) {
                        try {
                            onMoviesDeleted(deletedMovieIds, deletedMediaFileIds);
                        } catch {
                            // Visual duplicate cache pruning must never fail safe delete completion.
                        }
                    }
                }
            } finally {
                cleanupGate?.TrySetResult();
            }
            taskDiagnostic.Complete(results.All(item => item.Status == "Success") ? "Success" : "Failed");
            metrics.TaskProgressWriteMs += completeTimer.ElapsedMilliseconds;
        }
        catch (OperationCanceledException error) {
            taskDiagnostic.Failed(error);
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
            await ExecuteAsync(connection, "UPDATE Tasks SET Status=CASE WHEN Status='Cancelled' THEN 'Cancelled' ELSE 'Pending' END,Stage=CASE WHEN Status='Cancelled' THEN 'Cancelled' ELSE 'Pending' END,UpdatedAt=$at WHERE Id=$id",
                CancellationToken.None, ("$at", Now()), ("$id", taskId));
        }
        catch (Exception error) {
            taskDiagnostic.Failed(error);
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
            await ExecuteAsync(connection, "UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,ResultSummary='删除任务失败，未完成项保持原状。',CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                CancellationToken.None, ("$error", error.Message), ("$at", Now()), ("$id", taskId));
            await logs.WriteAsync(taskId, "Error", error.Message);
        }
        finally {
            metrics.ExecutionTotalMs = workflowTimer.ElapsedMilliseconds;
            DeleteDiagnosticStage.Record("DELETE_RESULT", taskId, metrics.ExecutionTotalMs, "Snapshot", payload.Items.Count,
                new() { ["success"] = results.Count(item => item.Status == "Success"), ["failed"] = results.Count(item => item.Status != "Success"),
                    ["remaining"] = payload.Items.Count - results.Count, ["taskProgressWriteMs"] = metrics.TaskProgressWriteMs, ["taskLogWriteMs"] = metrics.TaskLogWriteMs });
            Console.WriteLine($"[Delete Performance] TaskId={taskId} Mode={payload.Mode} PreviewMs={payload.PreviewMs} TaskCreateMs={metrics.TaskCreateMs} QueueWaitMs={metrics.QueueWaitMs} DatabaseBackupMs={metrics.DatabaseBackupMs} DatabaseBackupBytes={metrics.DatabaseBackupBytes} FileCheckMs={metrics.FileCheckMs + payload.FileCheckMs} RecycleBinMs={metrics.RecycleBinMs} MovieQueryMs={payload.MovieQueryMs} MediaFileQueryMs={metrics.MediaFileQueryMs + payload.MediaFileQueryMs} DatabaseWriteMs={metrics.DatabaseWriteMs} TaskProgressWriteMs={metrics.TaskProgressWriteMs} TaskLogWriteMs={metrics.TaskLogWriteMs} ImageNfoCleanupMs=0 ExecutionTotalMs={metrics.ExecutionTotalMs}");
        }
    }

    private async Task RunMetadataBatchesAsync(long taskId, int totalCount, List<SafeDeleteMoviePreview> pendingItems,
        List<SafeDeleteMovieResult> results, DeletePerformanceMetrics metrics, CancellationToken token)
    {
        const int ChunkSize = 32;
        foreach (SafeDeleteMoviePreview[] chunk in pendingItems.Chunk(ChunkSize)) {
            await EnsureRunnableAsync(taskId, token);
            var chunkResults = new List<SafeDeleteMovieResult>(chunk.Length);
            await using SqliteConnection db = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            var writeTimer = Stopwatch.StartNew();
            await using SqliteTransaction tx = db.BeginTransaction(deferred: false);
            foreach (SafeDeleteMoviePreview item in chunk) {
                token.ThrowIfCancellationRequested();
                try {
                    MutationResult deleted = await writer.DeleteMovieInTransactionAsync(item.MovieId, null, db, tx);
                    chunkResults.Add(new(item.MovieId, item.Code, "Success", deleted.Message, [], deleted.AuditId));
                }
                catch (Exception error) {
                    chunkResults.Add(new(item.MovieId, item.Code, "DbUpdateFailed", error.Message, [], null));
                }
            }
            metrics.DatabaseWriteMs += writeTimer.ElapsedMilliseconds;
            results.AddRange(chunkResults);
            var progTimer = Stopwatch.StartNew();
            await SaveBatchMovieReceiptsAsync(taskId, chunkResults, token, db, tx);
            await tx.CommitAsync(token);
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            metrics.TaskProgressWriteMs += progTimer.ElapsedMilliseconds;
            foreach (SafeDeleteMovieResult res in chunkResults)
                await logs.EnqueueDetachedAsync(taskId, res.Status == "Success" ? "Info" : "Error", $"{res.Code}: {res.Message}", token);
        }
    }

    private async Task RunPermanentBatchesAsync(long taskId, SafeDeleteTaskPayload payload, List<SafeDeleteMoviePreview> pendingItems,
        List<SafeDeleteMovieResult> results, DeletePerformanceMetrics metrics, CancellationToken token)
    {
        const int ChunkSize = 24;
        var mergeBySource = payload.DuplicateMerges?.ToDictionary(m => m.SourceMovieId);
        foreach (SafeDeleteMoviePreview[] chunk in pendingItems.Chunk(ChunkSize)) {
            await EnsureRunnableAsync(taskId, token);
            var chunkResults = new Dictionary<long, SafeDeleteMovieResult>(chunk.Length);
            var needsFence = new List<(SafeDeleteMoviePreview Item, string Plan, DuplicateMergeItemPlan? Merge)>(chunk.Length);
            var readyForFiles = new List<(SafeDeleteMoviePreview Item, string Plan, DuplicateMergeItemPlan? Merge)>(chunk.Length);

            if (!payload.PermanentConfirmed || (permanentFiles is null && remoteConnections is null)) {
                foreach (SafeDeleteMoviePreview item in chunk) {
                    var fail = new SafeDeleteMovieResult(item.MovieId, item.Code, "DeleteFailed",
                        "任务没有完整的永久删除确认或文件身份凭证。 未执行视频删除，请核实任务与当前影片状态。", [], null);
                    chunkResults[item.MovieId] = fail;
                }
            } else {
                long[] chunkMovieIds = chunk.Select(i => i.MovieId).ToArray();
                string chunkIdsJson = JsonSerializer.Serialize(chunkMovieIds);
                var existingMovies = new HashSet<long>();
                var protections = new Dictionary<long, (long TaskId, string PlanJson)>();

                await using (SqliteConnection read = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
                    await using (var mq = read.CreateCommand()) {
                        mq.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
                        mq.Parameters.AddWithValueSafe("$ids", chunkIdsJson);
                        await using var rows = await mq.ExecuteReaderAsync(token);
                        while (await rows.ReadAsync(token)) existingMovies.Add(rows.GetInt64(0));
                    }
                    await using (var pq = read.CreateCommand()) {
                        pq.CommandText = "SELECT MovieId,TaskId,PlanJson FROM DeleteProtections WHERE MovieId IN (SELECT value FROM json_each($ids))";
                        pq.Parameters.AddWithValueSafe("$ids", chunkIdsJson);
                        await using var rows = await pq.ExecuteReaderAsync(token);
                        while (await rows.ReadAsync(token)) protections[rows.GetInt64(0)] = (rows.GetInt64(1), rows.GetString(2));
                    }
                }

                foreach (SafeDeleteMoviePreview item in chunk) {
                    if (item.Files.Any(file => file.WillDelete && string.IsNullOrEmpty(file.IdentityTicket))) {
                        chunkResults[item.MovieId] = new(item.MovieId, item.Code, "DeleteFailed",
                            "任务没有完整的永久删除确认或文件身份凭证。 未执行视频删除，请核实任务与当前影片状态。", [], null);
                        continue;
                    }
                    DuplicateMergeItemPlan? merge = null;
                    if (payload.DuplicateMerges is not null && (mergeBySource is null || !mergeBySource.TryGetValue(item.MovieId, out merge))) {
                        chunkResults[item.MovieId] = new(item.MovieId, item.Code, "DeleteFailed",
                            "重复删除任务缺少该影片的合并计划，禁止删除文件。 影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。", [], null);
                        continue;
                    }
                    if (!existingMovies.Contains(item.MovieId)) {
                        chunkResults[item.MovieId] = new(item.MovieId, item.Code, "DeleteFailed",
                            "影片记录已不存在，旧任务不能继续删除文件；请核实原任务结果。 " + (merge is not null ? "影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。" : "未执行视频删除，请核实任务与当前影片状态。"), [], null);
                        continue;
                    }
                    string plan = JsonSerializer.Serialize(item);
                    if (protections.TryGetValue(item.MovieId, out var prot)) {
                        if (prot.TaskId != taskId || prot.PlanJson != plan) {
                            chunkResults[item.MovieId] = new(item.MovieId, item.Code, "DeleteFailed",
                                "影片受其他删除计划保护，禁止替换原任务。 " + (merge is not null ? "影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。" : "未执行视频删除，请核实任务与当前影片状态。"), [], null);
                            continue;
                        }
                        readyForFiles.Add((item, plan, merge));
                    } else {
                        needsFence.Add((item, plan, merge));
                    }
                }

                // Phase 1: Batch Admission + PrepareTransaction for all needs-fence items.
                if (needsFence.Count > 0) {
                    using var admissionDiagnostic = new DeleteDiagnosticStage("DELETE_ADMISSION", taskId, count: needsFence.Count);
                    using IDisposable batchAdmission = await MediaMutationGuard.DeletionAdmissionBatchAsync(
                        databasePath,
                        needsFence.Select(n => n.Item.MovieId),
                        needsFence.SelectMany(n => n.Item.Files.Where(f => f.WillDelete).Select(f => f.Path)),
                        token);
                    admissionDiagnostic.Complete();

                    await SqliteBusyRetry.ExecuteAsync(async retryToken => {
                        await using SqliteConnection db = await OpenAsync(SqliteOpenMode.ReadWrite, retryToken);
                        using var prepareDiagnostic = new DeleteDiagnosticStage("DELETE_PREPARE_TRANSACTION", taskId, count: needsFence.Count);
                        await using SqliteTransaction tx = db.BeginTransaction(deferred: false);
                        prepareDiagnostic.Acquired();

                        long[] fenceIds = needsFence.Select(n => n.Item.MovieId).ToArray();
                        string fenceIdsJson = JsonSerializer.Serialize(fenceIds);
                        var liveVideosByMovie = new Dictionary<long, List<string>>(fenceIds.Length);
                        await using (var vq = db.CreateCommand()) {
                            vq.Transaction = tx;
                            vq.CommandText = "SELECT MovieId, FilePath FROM MediaFiles WHERE MovieId IN (SELECT value FROM json_each($ids)) AND MediaType='Video'";
                            vq.Parameters.AddWithValueSafe("$ids", fenceIdsJson);
                            await using var rows = await vq.ExecuteReaderAsync(retryToken);
                            while (await rows.ReadAsync(retryToken)) {
                                long mid = rows.GetInt64(0);
                                if (!liveVideosByMovie.TryGetValue(mid, out var list)) liveVideosByMovie[mid] = list = new List<string>();
                                list.Add(rows.GetString(1));
                            }
                        }

                        var journalBlocked = new HashSet<long>();
                        if (await HasTableAsync(db, "FileOperationJournal", retryToken, tx)) {
                            await using var jq = db.CreateCommand();
                            jq.Transaction = tx;
                            jq.CommandText = "SELECT DISTINCT MovieId FROM FileOperationJournal WHERE MovieId IN (SELECT value FROM json_each($ids)) AND Status IN ('Planned','Moved','RecoveryRequired','Failed')";
                            jq.Parameters.AddWithValueSafe("$ids", fenceIdsJson);
                            await using var rows = await jq.ExecuteReaderAsync(retryToken);
                            while (await rows.ReadAsync(retryToken)) journalBlocked.Add(rows.GetInt64(0));
                        }

                        string[] allCandidatePaths = needsFence.SelectMany(n => n.Item.Files.Where(f => f.WillDelete).Select(f => f.Path)).Distinct(StringComparer.Ordinal).ToArray();
                        Dictionary<string, HashSet<long>> pathOwners = await SharedPathOwnersBatchAsync(db, allCandidatePaths, retryToken, tx);

                        var toInsert = new List<(SafeDeleteMoviePreview Item, string Plan, DuplicateMergeItemPlan? Merge)>(needsFence.Count);
                        var attemptFailures = new Dictionary<long, SafeDeleteMovieResult>();
                        foreach (var entry in needsFence) {
                            try {
                                var known = entry.Item.Files.Select(file => NormalizePathForKey(file.Path)).ToHashSet(StringComparer.Ordinal);
                                if (liveVideosByMovie.TryGetValue(entry.Item.MovieId, out var liveList)) {
                                    foreach (string p in liveList)
                                        if (!known.Contains(NormalizePathForKey(p)))
                                            throw new IOException("确认后影片新增视频文件，请重新核查原任务，未删除新增视频。");
                                }
                                if (journalBlocked.Contains(entry.Item.MovieId))
                                    throw new IOException("该影片仍有未完成或待恢复的文件整理记录，必须先核实原路径与目标路径，未执行删除。");
                                foreach (var file in entry.Item.Files.Where(f => f.WillDelete)) {
                                    if (pathOwners.TryGetValue(ReferenceKey(file.Path), out var owners) && owners.Any(o => o != entry.Item.MovieId))
                                        throw new IOException("确认后文件出现共享引用，停止删除并保留影片记录。");
                                }
                                if (entry.Merge is not null)
                                    await ValidateDuplicateKeeperAsync(db, tx, taskId, entry.Merge, retryToken);
                                toInsert.Add(entry);
                            }
                            catch (Exception ex) {
                                string advice = entry.Merge is not null
                                    ? "影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。"
                                    : "未执行视频删除，请核实任务与当前影片状态。";
                                attemptFailures[entry.Item.MovieId] = new(entry.Item.MovieId, entry.Item.Code, "DeleteFailed", ex.Message + " " + advice, [], null);
                            }
                        }

                        if (toInsert.Count > 0) {
                            string at = Now();
                            await using var insert = db.CreateCommand();
                            insert.Transaction = tx;
                            insert.CommandText = "INSERT INTO DeleteProtections(ProtectionKey,MovieId,TaskId,PlanJson,BackupPath,CreatedAt) VALUES('movie:'||$movie,$movie,$task,$plan,'',$at)";
                            var pMovie = insert.Parameters.Add("$movie", SqliteType.Integer);
                            insert.Parameters.AddWithValueSafe("$task", taskId);
                            var pPlan = insert.Parameters.Add("$plan", SqliteType.Text);
                            insert.Parameters.AddWithValueSafe("$at", at);

                            await using var pathCmd = db.CreateCommand();
                            pathCmd.Transaction = tx;
                            pathCmd.CommandText = "INSERT INTO DeleteProtectedPaths(Path,ProtectionKey) VALUES($path,'movie:'||$movie)";
                            var ppPath = pathCmd.Parameters.Add("$path", SqliteType.Text);
                            var ppMovie = pathCmd.Parameters.Add("$movie", SqliteType.Integer);

                            foreach (var entry in toInsert) {
                                pMovie.Value = entry.Item.MovieId;
                                pPlan.Value = entry.Plan;
                                await insert.ExecuteNonQueryAsync(retryToken);
                                foreach (string path in entry.Item.Files.Where(f => f.WillDelete).SelectMany(f => MediaMutationGuard.Aliases(f.Path)).Distinct(StringComparer.Ordinal)) {
                                    ppPath.Value = path;
                                    ppMovie.Value = entry.Item.MovieId;
                                    await pathCmd.ExecuteNonQueryAsync(retryToken);
                                }
                            }
                        }
                        await tx.CommitAsync(retryToken);
                        foreach (var kv in attemptFailures) chunkResults[kv.Key] = kv.Value;
                        readyForFiles.AddRange(toInsert);
                        prepareDiagnostic.Complete();
                    }, token, maxAttempts: 4);
                }

                // Phase 2: Validate duplicate merge preflight + parallel file deletion outside SQLite transactions.
                if (readyForFiles.Count > 0) {
                    await EnsureRunnableAsync(taskId, token);
                    if (payload.DuplicateMerges is not null) {
                        var mergeChecked = new List<(SafeDeleteMoviePreview Item, string Plan, DuplicateMergeItemPlan? Merge)>(readyForFiles.Count);
                        await using SqliteConnection check = await OpenAsync(SqliteOpenMode.ReadOnly, token);
                        foreach (var entry in readyForFiles) {
                            try {
                                if (entry.Merge is not null)
                                    await ValidateDuplicateMergeStateAsync(check, null, taskId, entry.Merge, token);
                                mergeChecked.Add(entry);
                            }
                            catch (Exception ex) {
                                chunkResults[entry.Item.MovieId] = new(entry.Item.MovieId, entry.Item.Code, "DeleteFailed",
                                    ex.Message + " 影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。", [], null);
                            }
                        }
                        readyForFiles = mergeChecked;
                    }

                    var localFileTargets = readyForFiles
                        .SelectMany(entry => entry.Item.Files
                            .Where(f => f.WillDelete && !string.Equals(f.Status, "CloudOpenList", StringComparison.Ordinal))
                            .Select(f => (f.Path, f.IdentityTicket!, taskId, entry.Item.MovieId)))
                        .ToArray();
                    var cloudFileTargets = readyForFiles
                        .SelectMany(entry => entry.Item.Files
                            .Where(f => f.WillDelete && string.Equals(f.Status, "CloudOpenList", StringComparison.Ordinal))
                            .Select(f => (f.Path, f.IdentityTicket!)))
                        .ToArray();
                    var deleteErrors = new Dictionary<string, Exception?>(StringComparer.Ordinal);
                    if (localFileTargets.Length > 0) {
                        using var fileDiagnostic = new DeleteDiagnosticStage("DELETE_FILE", taskId, count: localFileTargets.Length);
                        if (permanentFiles is null) {
                            var err = new PlatformNotSupportedException("当前运行环境未启用本地文件受控永久删除能力。");
                            foreach (var target in localFileTargets) deleteErrors[target.Path] = err;
                            fileDiagnostic.Failed(err);
                        } else {
                            IReadOnlyDictionary<string, Exception?> localErrors = await permanentFiles.DeleteBatchAsync(localFileTargets, token);
                            foreach (var kv in localErrors) deleteErrors[kv.Key] = kv.Value;
                            if (localErrors.Values.All(e => e is null)) fileDiagnostic.Complete();
                            else fileDiagnostic.Failed(localErrors.Values.First(e => e is not null)!);
                        }
                    }
                    if (cloudFileTargets.Length > 0) {
                        using var cloudDiagnostic = new DeleteDiagnosticStage("DELETE_CLOUD_FILE", taskId, count: cloudFileTargets.Length);
                        Exception? firstCloudErr = null;
                        for (int ci = 0; ci < cloudFileTargets.Length; ci++) {
                            if (ci > 0) {
                                await EnsureRunnableAsync(taskId, token);
                                await Task.Delay(250, token);
                            }
                            var target = cloudFileTargets[ci];
                            try {
                                await DeleteCloudOpenListFileAsync(target.Path, target.Item2, token);
                                deleteErrors[target.Path] = null;
                            } catch (Exception err) {
                                deleteErrors[target.Path] = err;
                                firstCloudErr ??= err;
                            }
                        }
                        if (firstCloudErr is null) cloudDiagnostic.Complete();
                        else cloudDiagnostic.Failed(firstCloudErr);
                    }

                    var readyForFinal = new List<(SafeDeleteMoviePreview Item, string Plan, DuplicateMergeItemPlan? Merge, List<SafeDeleteFileResult> Files)>(readyForFiles.Count);
                    foreach (var entry in readyForFiles) {
                        var fileResults = new List<SafeDeleteFileResult>(entry.Item.Files.Count);
                        Exception? firstFileError = null;
                        foreach (var file in entry.Item.Files) {
                            if (!file.WillDelete) {
                                fileResults.Add(file.Kind == "Video" && file.Status == "Missing"
                                    ? new(file.Path, file.Kind, "Missing", "历史失效或不在当前授权目录，已跳过磁盘删除并清理资料库记录。")
                                    : file.Kind == "Video" && file.Status == "Shared"
                                        ? new(file.Path, file.Kind, "Shared", file.Reason ?? "与保留影片指向同一磁盘文件：保留磁盘原文件不动，仅合并用户数据并清理多余数据库记录。")
                                        : new(file.Path, file.Kind, file.Status == "Shared" ? "Shared" : "Retained", autoCleanupManagedResources && file.Status != "Shared" ? "独占托管资源已在删除完成时同步清理。" : "资源已保留，后续通过孤立资源检查。"));
                                continue;
                            }
                            if (deleteErrors.TryGetValue(file.Path, out Exception? err) && err is not null) {
                                fileResults.Add(new(file.Path, file.Kind, "DeleteFailed", err.Message));
                                firstFileError ??= err;
                            } else {
                                fileResults.Add(new(file.Path, file.Kind, "Success",
                                    string.Equals(file.Status, "CloudOpenList", StringComparison.Ordinal)
                                        ? "已通过 OpenList 删除网盘原文件。"
                                        : "已永久删除或确认原本不存在。"));
                            }
                        }
                        if (firstFileError is not null) {
                            string advice = entry.Merge is not null
                                ? "影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。"
                                : "未完成删除，影片记录和恢复状态保留，请重试原任务。";
                            chunkResults[entry.Item.MovieId] = new(entry.Item.MovieId, entry.Item.Code, "DeleteFailed",
                                firstFileError.Message + " " + advice, fileResults, null);
                        } else {
                            readyForFinal.Add((entry.Item, entry.Plan, entry.Merge, fileResults));
                        }
                    }

                    // Phase 3: Batch FinalTransaction — merge duplicate user state, delete fences & movies, save receipt once.
                    if (readyForFinal.Count > 0) {
                        await EnsureRunnableAsync(taskId, token);
                        bool batchFinalSucceeded = false;
                        try {
                            await SqliteBusyRetry.ExecuteAsync(async retryToken => {
                                await using SqliteConnection final = await OpenAsync(SqliteOpenMode.ReadWrite, retryToken);
                                using var finalDiagnostic = new DeleteDiagnosticStage("DELETE_FINAL_TRANSACTION", taskId, count: readyForFinal.Count);
                                await using SqliteTransaction commit = final.BeginTransaction(deferred: false);
                                finalDiagnostic.Acquired();

                                string finalIdsJson = JsonSerializer.Serialize(readyForFinal.Select(r => r.Item.MovieId).ToArray());
                                var currentProtections = new Dictionary<long, (long TaskId, string PlanJson)>(readyForFinal.Count);
                                await using (var pq = final.CreateCommand()) {
                                    pq.Transaction = commit;
                                    pq.CommandText = "SELECT MovieId,TaskId,PlanJson FROM DeleteProtections WHERE MovieId IN (SELECT value FROM json_each($ids))";
                                    pq.Parameters.AddWithValueSafe("$ids", finalIdsJson);
                                    await using var rows = await pq.ExecuteReaderAsync(retryToken);
                                    while (await rows.ReadAsync(retryToken)) currentProtections[rows.GetInt64(0)] = (rows.GetInt64(1), rows.GetString(2));
                                }

                                var releasedKeepers = new HashSet<long>();
                                var finalConfirmed = new List<(SafeDeleteMoviePreview Item, DuplicateMergeItemPlan? Merge, List<SafeDeleteFileResult> Files)>(readyForFinal.Count);
                                var attemptResults = new Dictionary<long, SafeDeleteMovieResult>(readyForFinal.Count);
                                foreach (var entry in readyForFinal) {
                                    if (!currentProtections.TryGetValue(entry.Item.MovieId, out var p) || p.TaskId != taskId || p.PlanJson != entry.Plan) {
                                        string advice = entry.Merge is not null
                                            ? "影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。"
                                            : "未完成删除，影片记录和恢复状态保留，请重试原任务。";
                                        attemptResults[entry.Item.MovieId] = new(entry.Item.MovieId, entry.Item.Code, "DeleteFailed",
                                            "删除保护归属已改变，禁止清理影片记录。 " + advice, entry.Files, null);
                                        continue;
                                    }
                                    if (entry.Merge is not null)
                                        await ApplyDuplicateMergeAsync(final, commit, taskId, entry.Merge, retryToken);
                                    finalConfirmed.Add((entry.Item, entry.Merge, entry.Files));
                                }

                                if (finalConfirmed.Count > 0) {
                                    string confirmedKeysJson = JsonSerializer.Serialize(finalConfirmed.Select(c => "movie:" + c.Item.MovieId).ToArray());
                                    string confirmedIdsJson = JsonSerializer.Serialize(finalConfirmed.Select(c => c.Item.MovieId).ToArray());
                                    await using (var rel = final.CreateCommand()) {
                                        rel.Transaction = commit;
                                        rel.CommandText = "DELETE FROM DeleteProtectedPaths WHERE ProtectionKey IN (SELECT value FROM json_each($keys)); DELETE FROM DeleteProtections WHERE TaskId=$task AND MovieId IN (SELECT value FROM json_each($ids));";
                                        rel.Parameters.AddWithValueSafe("$keys", confirmedKeysJson);
                                        rel.Parameters.AddWithValueSafe("$task", taskId);
                                        rel.Parameters.AddWithValueSafe("$ids", confirmedIdsJson);
                                        await rel.ExecuteNonQueryAsync(retryToken);
                                    }

                                    foreach (var entry in finalConfirmed) {
                                        await RetainMovieResourcesAsync(final, commit, taskId, entry.Item, retryToken);
                                        MutationResult delRes = await writer.DeleteMovieInTransactionAsync(entry.Item.MovieId, "", final, commit);
                                        if (entry.Merge is not null) releasedKeepers.Add(entry.Merge.KeepMovieId);
                                        int willDeleteCount = entry.Item.Files.Count(f => f.WillDelete);
                                        bool hasSharedVideo = entry.Item.Files.Any(f => f.Kind == "Video" && f.Status == "Shared");
                                        attemptResults[entry.Item.MovieId] = new(entry.Item.MovieId, entry.Item.Code, "Success",
                                            willDeleteCount == 0
                                                ? (hasSharedVideo
                                                    ? "与保留影片共享同一磁盘视频文件，已保留原文件不动并合并清理多余资料库记录。"
                                                    : "所选影片已无现存视频文件，资料库记录已清理。")
                                                : (autoCleanupManagedResources
                                                    ? "所选影片的视频、资料库记录及独占托管图片/NFO/字幕已清理。"
                                                    : "所选影片的视频及资料库记录已删除；图片、NFO 和元数据存档保留待孤立资源检查。"),
                                            entry.Files, delRes.AuditId);
                                    }

                                    if (payload.DuplicateMerges is not null) {
                                        foreach (long keeperId in releasedKeepers)
                                            await ReleaseDuplicateKeeperIfFinishedAsync(final, commit, taskId, keeperId, payload.DuplicateMerges, retryToken);
                                    }
                                }

                                var orderedBatchResults = chunk
                                    .Select(c => attemptResults.TryGetValue(c.MovieId, out var ar) ? ar : (chunkResults.TryGetValue(c.MovieId, out var cr) ? cr : null))
                                    .Where(r => r is not null)
                                    .Select(r => r!)
                                    .ToList();
                                await SaveBatchMovieReceiptsAsync(taskId, orderedBatchResults, retryToken, final, commit);
                                await commit.CommitAsync(retryToken);
                                foreach (var kv in attemptResults) chunkResults[kv.Key] = kv.Value;
                                results.AddRange(orderedBatchResults);
                                LibraryCacheVersion.BumpMetadata(databasePath);
                                SmartOrganizationReader.Invalidate(databasePath);
                                finalDiagnostic.Complete();
                                batchFinalSucceeded = true;
                            }, token, maxAttempts: 4);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) {
                            // Isolate rare FK/constraint failures per movie by rolling back batch and running remaining individually.
                        }

                        if (!batchFinalSucceeded) {
                            foreach (var entry in readyForFinal) {
                                DuplicateMergeItemPlan? merge = entry.Merge;
                                SafeDeleteMovieResult single = await DeletePermanentCoreAsync(taskId, entry.Item, payload.PermanentConfirmed,
                                    merge, payload.DuplicateMerges, payload.PreserveMovies, payload.MediaFileIds, token);
                                chunkResults[entry.Item.MovieId] = single;
                            }
                            var orderedBatchResults = chunk.Select(c => chunkResults[c.MovieId]).ToList();
                            results.AddRange(orderedBatchResults);
                            await SaveBatchMovieReceiptsAsync(taskId, orderedBatchResults, token);
                        }
                        goto ChunkLogged;
                    }
                }
            }

            var remainingResults = chunk.Select(c => chunkResults[c.MovieId]).ToList();
            if (remainingResults.Count > 0) {
                results.AddRange(remainingResults);
                await SaveBatchMovieReceiptsAsync(taskId, remainingResults, token);
            }

        ChunkLogged:
            foreach (SafeDeleteMoviePreview c in chunk) {
                if (chunkResults.TryGetValue(c.MovieId, out SafeDeleteMovieResult? res))
                    await logs.EnqueueDetachedAsync(taskId, res.Status == "Success" ? "Info" : "Error", $"{res.Code}: {res.Message}", token);
            }
        }
    }

    private async Task<SafeDeleteMovieResult> DeleteMetadataItemAsync(SafeDeleteMoviePreview item, DeletePerformanceMetrics metrics, CancellationToken token)
    {
        try {
            MovieDeletePreview preview = await writer.PreviewDeleteMovieAsync(item.MovieId);
            var timer = Stopwatch.StartNew();
            MutationResult result = await writer.DeleteMovieAsync(item.MovieId, new(preview.ConfirmationToken), null, (ms, bytes) => { metrics.DatabaseBackupMs += ms; metrics.DatabaseBackupBytes += bytes; });
            metrics.DatabaseWriteMs += timer.ElapsedMilliseconds;
            return new(item.MovieId, item.Code, "Success", result.Message, [], result.AuditId);
        }
        catch (Exception error) {
            return new(item.MovieId, item.Code, "DbUpdateFailed", error.Message, [], null);
        }
    }

    private async Task<SafeDeleteMoviePreview> PreparePermanentAsync(SqliteConnection db, SafeDeleteMoviePreview item, bool allowSharedVideoRetention, CancellationToken token, bool preserveMovies = false)
    {
        var files = preserveMovies
            ? item.Files.ToList()
            : await RegisteredFilesAsync(db, item, token);
        string[] videoPaths = files.Where(file => file.Kind == "Video").Select(file => file.Path).ToArray();
        var videoStates = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        await using (var stateCommand = db.CreateCommand()) {
            stateCommand.CommandText = "SELECT FilePath, COALESCE(ExistsState, '') FROM MediaFiles WHERE MovieId=$id AND MediaType='Video'";
            stateCommand.Parameters.AddWithValueSafe("$id", item.MovieId);
            await using var stateReader = await stateCommand.ExecuteReaderAsync(token);
            while (await stateReader.ReadAsync(token)) {
                if (!stateReader.IsDBNull(0)) videoStates[ReferenceKey(stateReader.GetString(0))] = stateReader.GetString(1);
            }
        }
        using var previewPermit = await MediaMutationGuard.EnterAsync(databasePath, item.MovieId, videoPaths, token);
        var planned = new List<SafeDeletePathPreview>();
        bool downgraded = (await LibrarylessMoviesWithOtherLibraryVideosAsync(db, [item.MovieId], token)).Contains(item.MovieId);
        var sharedPaths = await SharedPathsAsync(db, item.MovieId, token, candidates: videoPaths);
        Dictionary<string, CloudVideoDeleteTarget> cloudVideoTargets = await CloudVideoTargetsAsync(db, item.MovieId, token);
        foreach (var file in files.DistinctBy(file => ReferenceKey(file.Path))) {
            bool shared = sharedPaths.Contains(ReferenceKey(file.Path));
            if (file.Kind == "Video" && cloudVideoTargets.TryGetValue(ReferenceKey(file.Path), out CloudVideoDeleteTarget? cloudTarget)) {
                planned.Add(PlanCloudPermanentVideo(file, cloudTarget, shared, allowSharedVideoRetention, remoteConnections is not null));
                continue;
            }
            if (downgraded && file.Kind == "Video") {
                bool fileExists = SafeFileExists(file.Path);
                planned.Add(file with {
                    IdentityTicket = "db-only",
                    Exists = fileExists,
                    Status = fileExists ? "Downgraded" : "Missing",
                    Reason = fileExists ? DatabaseOnlyDowngradeReason : "文件不存在，仅删除资料库记录。",
                    Size = fileExists ? SafeSize(file.Path, file.Size) : 0,
                    WillDelete = false,
                });
                continue;
            }
            if (file.Kind != "Video") {
                planned.Add(file with { IdentityTicket = null, WillDelete = false, Status = shared ? "Shared" : "Retained", Reason = shared ? "保留共享资源。" : autoCleanupManagedResources ? "独占托管资源将在删除完成时同步清理。" : "本次保留，后续通过孤立资源检查。" });
                continue;
            }
            if (shared && allowSharedVideoRetention) {
                bool exists = SafeFileExists(file.Path);
                planned.Add(file with {
                    IdentityTicket = null,
                    Exists = exists,
                    Status = "Shared",
                    Reason = "与保留影片指向同一磁盘文件：保留磁盘原文件不动，仅合并用户数据并清理多余数据库记录。",
                    Size = exists ? SafeSize(file.Path, file.Size) : file.Size,
                    WillDelete = false,
                });
                continue;
            }
            try {
                PermanentFileIdentity identity = await permanentFiles!.InspectAsync(file.Path, item.MovieId, token);
                if (shared) throw new InvalidOperationException("所选影片的视频路径被其他影片或资源引用，禁止删除。");
                bool exists = identity.Ticket != "missing";
                planned.Add(file with {
                    IdentityTicket = identity.Ticket,
                    Exists = exists,
                    Status = exists ? "Ready" : "Missing",
                    Reason = exists ? null : "文件不存在，仅删除资料库记录。",
                    Size = identity.Size,
                    WillDelete = true,
                });
            } catch (UnauthorizedAccessException) {
                bool markedMissing = videoStates.TryGetValue(ReferenceKey(file.Path), out string? state)
                    && string.Equals(state, "Missing", StringComparison.OrdinalIgnoreCase);
                bool legacyWindowsOnLinux = OperatingSystem.IsLinux() && IsWindowsAbsolutePath(file.Path);
                if (!markedMissing && !legacyWindowsOnLinux && SafeFileExists(file.Path)) {
                    downgraded = true;
                    planned.Add(file with {
                        IdentityTicket = "db-only",
                        Exists = true,
                        Status = "Downgraded",
                        Reason = DatabaseOnlyDowngradeReason,
                        Size = SafeSize(file.Path, file.Size),
                        WillDelete = false,
                    });
                    continue;
                }
                planned.Add(file with {
                    IdentityTicket = "db-only-missing",
                    Exists = false,
                    Status = "Missing",
                    Reason = "历史失效路径（不在当前授权媒体目录），仅清理资料库记录，不触碰磁盘。",
                    Size = 0,
                    WillDelete = false,
                });
            }
        }
        if (downgraded)
            planned = planned.Select(file => file.Kind == "Video"
                ? file with { IdentityTicket = "db-only", WillDelete = false, Status = "Downgraded", Reason = DatabaseOnlyDowngradeReason }
                : file).ToList();
        bool primaryExists = planned.Any(file => file.Kind == "Video" && file.Exists);
        bool hasSharedVideo = planned.Any(file => file.Kind == "Video" && file.Status == "Shared");
        var warnings = item.Warnings.ToList();
        if (videoPaths.Length == 0)
            warnings.Add("所选影片没有已登记的视频文件，确认后将仅彻底清理资料库记录（含评分、标签与历史）。");
        else if (hasSharedVideo && planned.All(file => !file.WillDelete))
            warnings.Add("所选影片与保留影片共享同一磁盘视频文件，不会删除物理视频文件，仅合并用户数据并清理多余资料库记录。");
        else if (!primaryExists)
            warnings.Add("所选影片无现存视频文件，确认后仅清理资料库记录，不触碰磁盘。");
        if (downgraded) warnings.Add(DatabaseOnlyDowngradeReason);
        return item with {
            PrimaryExists = primaryExists,
            Files = planned,
            EstimatedBytes = planned.Where(file => file.WillDelete).Sum(file => file.Size),
            Warnings = warnings,
            DowngradedToDatabaseOnly = downgraded,
            DowngradeReason = downgraded ? DatabaseOnlyDowngradeReason : null,
        };
    }

    private static async Task<List<SafeDeletePathPreview>> RegisteredFilesAsync(SqliteConnection db, SafeDeleteMoviePreview item, CancellationToken token, SqliteTransaction? tx = null)
    {
        var files = item.Files.ToList();
        foreach (var (table, column, kind) in new[] { ("ImageCacheEntries", "CachePath", "Thumbnail"), ("NfoDocuments", "FilePath", "NFO") }) {
            if (!await HasTableAsync(db, table, token, tx)) continue;
            await using var query = db.CreateCommand();
            query.Transaction = tx;
            query.CommandText = $"SELECT {column} FROM {table} WHERE MovieId=$id";
            query.Parameters.AddWithValueSafe("$id", item.MovieId);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) if (!reader.IsDBNull(0) && !string.IsNullOrWhiteSpace(reader.GetString(0)))
                files.Add(new(kind, reader.GetString(0), false, 0, false, "Retained", "保留供孤立资源扫描。"));
        }
        return files;
    }

    private static readonly ConcurrentDictionary<string, bool> ExistingTablesCache = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<bool> HasTableAsync(SqliteConnection db, string table, CancellationToken token, SqliteTransaction? tx = null)
    {
        string cacheKey = $"{Path.GetFullPath(db.DataSource)}|{table}";
        if (ExistingTablesCache.TryGetValue(cacheKey, out bool exists) && exists) return true;
        await using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        query.Parameters.AddWithValueSafe("$name", table);
        bool found = Convert.ToInt64(await query.ExecuteScalarAsync(token)) != 0;
        if (found) ExistingTablesCache[cacheKey] = true;
        return found;
    }

    private static string ReferenceKey(string path)
    {
        try { return MediaMutationGuard.ResolveHostPath(path); }
        catch { return (path ?? string.Empty).Trim(); }
    }

    private static string NormalizePathForKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return (path ?? string.Empty).Trim(); }
    }

    private static bool IsWindowsAbsolutePath(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] is '\\' or '/'))
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool SafeFileExists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    private static async Task<HashSet<long>> LibrarylessMoviesWithOtherLibraryVideosAsync(SqliteConnection db,
        IReadOnlyCollection<long> movieIds, CancellationToken token)
    {
        var result = new HashSet<long>();
        if (movieIds.Count == 0) return result;
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT f.MovieId
              FROM MediaFiles f
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
             WHERE f.MovieId IN (SELECT value FROM json_each($ids))
               AND f.MediaType='Video'
               AND COALESCE(f.IsPrimary,0)=1
               AND (f.LibraryId IS NULL OR l.Id IS NULL)
               AND EXISTS (
                   SELECT 1 FROM MediaFiles other
                     JOIN Libraries otherLibrary ON otherLibrary.Id=other.LibraryId
                    WHERE other.MovieId=f.MovieId AND other.MediaType='Video')
            """;
        command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieIds));
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(reader.GetInt64(0));
        return result;
    }

    private static SafeDeletePathPreview PlanCloudPermanentVideo(
        SafeDeletePathPreview file,
        CloudVideoDeleteTarget target,
        bool shared,
        bool allowSharedVideoRetention,
        bool hasRemoteConnections)
    {
        if (hasRemoteConnections
            && target.StorageType == MediaLibraryStorageType.RemoteCloud
            && target.RemoteConnectionId > 0
            && string.Equals(target.Protocol, "openlist", StringComparison.OrdinalIgnoreCase)) {
            if (shared && allowSharedVideoRetention) {
                return file with {
                    IdentityTicket = null,
                    Exists = !string.Equals(target.ExistsState, "Missing", StringComparison.OrdinalIgnoreCase),
                    Status = "Shared",
                    Reason = "与保留影片指向同一网盘路径：保留网盘原文件不动，仅合并用户数据并清理多余数据库记录。",
                    WillDelete = false,
                };
            }
            if (shared)
                throw new InvalidOperationException("所选影片的网盘视频路径被其他影片引用，禁止直接删除网盘原文件。");
            if (string.Equals(target.ExistsState, "Missing", StringComparison.OrdinalIgnoreCase)) {
                return file with {
                    IdentityTicket = "cloud-missing",
                    Exists = false,
                    Status = "Missing",
                    Reason = "网盘文件已标记为缺失，仅清理资料库记录。",
                    WillDelete = false,
                };
            }
            string policyValue = target.NetworkPolicy == RemoteNetworkPolicy.Proxy ? "proxy" : "direct";
            return file with {
                IdentityTicket = $"openlist:{target.RemoteConnectionId}:{policyValue}",
                Exists = true,
                Status = "CloudOpenList",
                Reason = "将通过 OpenList 删除网盘原文件（115 等网盘通常移入网盘回收站，具体取决于网盘规则）。",
                WillDelete = true,
            };
        }
        return file with {
            IdentityTicket = null,
            Exists = false,
            Status = "CloudRetained",
            Reason = "当前网盘/挂载类型不支持直接删除远端源文件，将仅清理资料库记录。",
            WillDelete = false,
        };
    }

    private async Task DeleteCloudOpenListFileAsync(string path, string identityTicket, CancellationToken token)
    {
        if (remoteConnections is null || !TryParseOpenListDeleteTicket(identityTicket, out long remoteConnId, out RemoteNetworkPolicy remotePolicy))
            throw new UnauthorizedAccessException("缺少有效的 OpenList 网盘删除凭证。");
        RemoteConnectionRecord record = await remoteConnections.GetRecordAsync(remoteConnId, token)
            ?? throw new KeyNotFoundException("网盘关联的 OpenList 远程连接不存在，无法删除网盘源文件。");
        RemoteStorageContext remoteContext = await remoteConnections.BuildContextAsync(record, remotePolicy, token);
        ProviderNetworkSettingsDto? netSettings = providerSettings is not null
            ? await providerSettings.ReadNetworkAsync()
            : null;
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(remoteContext, netSettings);
        await provider.DeleteFileAsync(remoteContext, path, token);
    }

    private static bool TryParseOpenListDeleteTicket(string? ticket, out long connectionId, out RemoteNetworkPolicy networkPolicy)
    {
        connectionId = 0;
        networkPolicy = RemoteNetworkPolicy.Direct;
        if (string.IsNullOrWhiteSpace(ticket) || !ticket.StartsWith("openlist:", StringComparison.OrdinalIgnoreCase))
            return false;
        string[] parts = ticket.Split(':', 3);
        if (parts.Length < 2 || !long.TryParse(parts[1], out connectionId) || connectionId <= 0)
            return false;
        if (parts.Length >= 3)
            networkPolicy = CloudLibraryPolicy.ParseNetworkPolicy(parts[2]);
        return true;
    }

    private static async Task<Dictionary<string, CloudVideoDeleteTarget>> CloudVideoTargetsAsync(
        SqliteConnection db, long movieId, CancellationToken token)
    {
        var result = new Dictionary<string, CloudVideoDeleteTarget>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try {
            bool hasRemoteConnectionsTable = await SqlitePriority.ColumnExistsAsync(db, "RemoteConnections", "Protocol", token);
            await using var command = db.CreateCommand();
            command.CommandText = hasRemoteConnectionsTable
                ? """
                  SELECT f.FilePath,
                         COALESCE(l.StorageType,'local'),
                         COALESCE(l.RemoteConnectionId,0),
                         COALESCE(l.NetworkPolicy,'direct'),
                         COALESCE(rc.Protocol,''),
                         COALESCE(f.ExistsState,'')
                    FROM MediaFiles f
                    JOIN Libraries l ON l.Id=f.LibraryId
                    LEFT JOIN RemoteConnections rc ON rc.Id=l.RemoteConnectionId
                   WHERE f.MovieId=$movie AND f.MediaType='Video'
                     AND COALESCE(l.StorageType,'local') IN ('cloud_mount','remote_cloud')
                  """
                : """
                  SELECT f.FilePath,
                         COALESCE(l.StorageType,'local'),
                         0,
                         'direct',
                         '',
                         COALESCE(f.ExistsState,'')
                    FROM MediaFiles f
                    JOIN Libraries l ON l.Id=f.LibraryId
                   WHERE f.MovieId=$movie AND f.MediaType='Video'
                     AND COALESCE(l.StorageType,'local') IN ('cloud_mount','remote_cloud')
                  """;
            command.Parameters.AddWithValueSafe("$movie", movieId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                string key = ReferenceKey(reader.GetString(0));
                result[key] = new CloudVideoDeleteTarget(
                    CloudLibraryPolicy.ParseStorageType(reader.GetString(1)),
                    reader.GetInt64(2),
                    CloudLibraryPolicy.ParseNetworkPolicy(reader.GetString(3)),
                    reader.GetString(4),
                    reader.GetString(5));
            }
        } catch (SqliteException) {
            // Old database without StorageType: no cloud files.
        }
        return result;
    }

    private static async Task<HashSet<string>> SharedPathsAsync(SqliteConnection db, long movieId, CancellationToken token, SqliteTransaction? tx = null, IEnumerable<string>? candidates = null)
    {
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string[]? targets = candidates is null
            ? null
            : candidates.SelectMany(MediaMutationGuard.Aliases).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        if (targets is { Length: 0 }) return paths;
        string? targetsJson = targets is null ? null : JsonSerializer.Serialize(OperatingSystem.IsWindows() ? targets.Select(t => t.ToLowerInvariant()).ToArray() : targets);
        bool hasActors = await HasTableAsync(db, "Actors", token, tx);
        foreach (var (table, column, owner) in new[] { ("Movies", "NfoPath", "Id"), ("MediaFiles", "FilePath", "MovieId"), ("Images", "FilePath", "MovieId"),
            ("NfoDocuments", "FilePath", "MovieId"), ("ImageCacheEntries", "CachePath", "MovieId"), ("ImageCacheEntries", "SourceImagePath", "MovieId") }) {
            if (!await HasTableAsync(db, table, token, tx)) continue;
            await using var query = db.CreateCommand();
            query.Transaction = tx;
            string liveOwnerFilter = table switch {
                "Movies" => string.Empty,
                "Images" or "ImageCacheEntries" => hasActors
                    ? $" AND (({table}.{owner} IS NOT NULL AND EXISTS(SELECT 1 FROM Movies m WHERE m.Id={table}.{owner})) OR ({table}.{owner} IS NULL AND {table}.ActorId IS NOT NULL AND EXISTS(SELECT 1 FROM Actors a WHERE a.Id={table}.ActorId)))"
                    : $" AND ({table}.{owner} IS NOT NULL AND EXISTS(SELECT 1 FROM Movies m WHERE m.Id={table}.{owner}))",
                _ => $" AND {table}.{owner} IS NOT NULL AND EXISTS(SELECT 1 FROM Movies m WHERE m.Id={table}.{owner})",
            };
            query.CommandText = $"SELECT {column} FROM {table} WHERE {column} IS NOT NULL AND ({owner} IS NULL OR {owner}<>$id){liveOwnerFilter}";
            if (targetsJson is not null) {
                query.CommandText += OperatingSystem.IsWindows()
                    ? $" AND lower({column}) IN (SELECT value FROM json_each($targets))"
                    : $" AND {column} IN (SELECT value FROM json_each($targets))";
                query.Parameters.AddWithValueSafe("$targets", targetsJson);
            }
            query.Parameters.AddWithValueSafe("$id", movieId);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) if (!string.IsNullOrWhiteSpace(reader.GetString(0))) paths.Add(ReferenceKey(reader.GetString(0)));
        }
        return paths;
    }

    private static async Task<Dictionary<string, List<string>>> ResolveReferenceProvenanceBatchAsync(
        SqliteConnection db, IEnumerable<string> candidates, CancellationToken token)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var ownersByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var aliasToKey = new Dictionary<string, string>(comparer);
        foreach (string path in candidates) {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string key = ReferenceKey(path);
            foreach (string alias in MediaMutationGuard.Aliases(path))
                aliasToKey.TryAdd(alias, key);
        }
        if (aliasToKey.Count == 0) return ownersByKey;

        static string Predicate(string col) => OperatingSystem.IsWindows()
            ? $"lower({col}) IN (SELECT value FROM json_each($targets))"
            : $"{col} IN (SELECT value FROM json_each($targets))";

        bool hasActors = await HasTableAsync(db, "Actors", token);
        bool hasMediaFiles = await HasTableAsync(db, "MediaFiles", token);
        bool hasImages = await HasTableAsync(db, "Images", token);
        bool hasNfoDocs = await HasTableAsync(db, "NfoDocuments", token);
        bool hasCache = await HasTableAsync(db, "ImageCacheEntries", token);
        string[] rawTargets = OperatingSystem.IsWindows()
            ? aliasToKey.Keys.Select(a => a.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray()
            : aliasToKey.Keys.ToArray();

        static string FormatMovieLabel(long id, string? code, string? title, string role)
        {
            string label = !string.IsNullOrWhiteSpace(code) ? code.Trim()
                : !string.IsNullOrWhiteSpace(title) ? title.Trim()
                : $"#{id}";
            return $"影片 {label} (#{id}, {role})";
        }
        void AddOwner(string rawPath, string ownerLabel)
        {
            if (!aliasToKey.TryGetValue(rawPath, out string? key))
                key = ReferenceKey(rawPath);
            if (!ownersByKey.TryGetValue(key, out List<string>? list))
                ownersByKey[key] = list = [];
            if (!list.Contains(ownerLabel, StringComparer.Ordinal))
                list.Add(ownerLabel);
        }

        foreach (string[] chunk in rawTargets.Chunk(400)) {
            string json = JsonSerializer.Serialize(chunk);
            var clauses = new List<string>(8) {
                $"SELECT m.NfoPath, m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), NULL, '', 'NFO路径' FROM Movies m WHERE m.NfoPath IS NOT NULL AND {Predicate("m.NfoPath")}"
            };
            if (hasMediaFiles)
                clauses.Add($"SELECT mf.FilePath, m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), NULL, '', COALESCE(mf.MediaType,'媒体文件') FROM MediaFiles mf JOIN Movies m ON m.Id=mf.MovieId WHERE mf.FilePath IS NOT NULL AND {Predicate("mf.FilePath")}");
            if (hasNfoDocs)
                clauses.Add($"SELECT nd.FilePath, m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), NULL, '', 'NFO文档' FROM NfoDocuments nd JOIN Movies m ON m.Id=nd.MovieId WHERE nd.FilePath IS NOT NULL AND {Predicate("nd.FilePath")}");
            if (hasImages) {
                clauses.Add($"SELECT i.FilePath, m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), NULL, '', COALESCE(i.ImageType,'图片') FROM Images i JOIN Movies m ON m.Id=i.MovieId WHERE i.FilePath IS NOT NULL AND {Predicate("i.FilePath")}");
                if (hasActors)
                    clauses.Add($"SELECT i.FilePath, NULL, '', '', a.Id, COALESCE(a.Name,''), '演员头像' FROM Images i JOIN Actors a ON a.Id=i.ActorId WHERE i.MovieId IS NULL AND i.FilePath IS NOT NULL AND {Predicate("i.FilePath")}");
            }
            if (hasCache) {
                clauses.Add($"SELECT c.CachePath, m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), NULL, '', '缩略图缓存' FROM ImageCacheEntries c JOIN Movies m ON m.Id=c.MovieId WHERE c.CachePath IS NOT NULL AND {Predicate("c.CachePath")}");
                clauses.Add($"SELECT c.SourceImagePath, m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), NULL, '', '缓存源图' FROM ImageCacheEntries c JOIN Movies m ON m.Id=c.MovieId WHERE c.SourceImagePath IS NOT NULL AND {Predicate("c.SourceImagePath")}");
                if (hasActors) {
                    clauses.Add($"SELECT c.CachePath, NULL, '', '', a.Id, COALESCE(a.Name,''), '演员头像缓存' FROM ImageCacheEntries c JOIN Actors a ON a.Id=c.ActorId WHERE c.MovieId IS NULL AND c.CachePath IS NOT NULL AND {Predicate("c.CachePath")}");
                    clauses.Add($"SELECT c.SourceImagePath, NULL, '', '', a.Id, COALESCE(a.Name,''), '演员缓存源图' FROM ImageCacheEntries c JOIN Actors a ON a.Id=c.ActorId WHERE c.MovieId IS NULL AND c.SourceImagePath IS NOT NULL AND {Predicate("c.SourceImagePath")}");
                }
            }
            await using var cmd = db.CreateCommand();
            cmd.CommandText = string.Join(" UNION ALL ", clauses);
            cmd.Parameters.AddWithValueSafe("$targets", json);
            await using var rows = await cmd.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                if (rows.IsDBNull(0)) continue;
                string rawPath = rows.GetString(0);
                string role = rows.GetString(6);
                if (!rows.IsDBNull(1)) {
                    AddOwner(rawPath, FormatMovieLabel(rows.GetInt64(1), rows.GetString(2), rows.GetString(3), role));
                } else if (!rows.IsDBNull(4)) {
                    long actorId = rows.GetInt64(4);
                    string actorName = rows.GetString(5);
                    AddOwner(rawPath, $"演员 {(string.IsNullOrWhiteSpace(actorName) ? $"#{actorId}" : actorName.Trim())} (#{actorId}, {role})");
                }
            }
        }
        return ownersByKey;
    }

    private static async Task<Dictionary<string, HashSet<long>>> SharedPathOwnersBatchAsync(
        SqliteConnection db, IEnumerable<string> candidates, CancellationToken token, SqliteTransaction? tx = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var ownersByKey = new Dictionary<string, HashSet<long>>(comparer);
        string[] targets = candidates.SelectMany(MediaMutationGuard.Aliases).Distinct(comparer).ToArray();
        if (targets.Length == 0) return ownersByKey;

        string targetsJson = JsonSerializer.Serialize(OperatingSystem.IsWindows() ? targets.Select(t => t.ToLowerInvariant()).ToArray() : targets);
        var clauses = new List<string>(6);
        foreach (var (table, column, owner) in new[] {
            ("Movies", "NfoPath", "Id"),
            ("MediaFiles", "FilePath", "MovieId"),
            ("Images", "FilePath", "MovieId"),
            ("NfoDocuments", "FilePath", "MovieId"),
            ("ImageCacheEntries", "CachePath", "MovieId"),
            ("ImageCacheEntries", "SourceImagePath", "MovieId"),
        }) {
            if (!await HasTableAsync(db, table, token, tx)) continue;
            string predicate = OperatingSystem.IsWindows()
                ? $"lower({column}) IN (SELECT value FROM json_each($targets))"
                : $"{column} IN (SELECT value FROM json_each($targets))";
            clauses.Add($"SELECT {column}, COALESCE({owner}, -1) FROM {table} WHERE {column} IS NOT NULL AND {predicate}");
        }
        if (clauses.Count == 0) return ownersByKey;

        await using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = string.Join(" UNION ALL ", clauses);
        query.Parameters.AddWithValueSafe("$targets", targetsJson);
        await using var reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            if (reader.IsDBNull(0)) continue;
            string rawPath = reader.GetString(0);
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            long owner = reader.GetInt64(1);
            string key = ReferenceKey(rawPath);
            if (!ownersByKey.TryGetValue(key, out HashSet<long>? set))
                ownersByKey[key] = set = new HashSet<long>();
            set.Add(owner);
        }
        return ownersByKey;
    }

    private Task<SafeDeleteMovieResult> DeletePermanentAsync(long taskId, SafeDeleteMoviePreview item, bool confirmed,
        DuplicateMergeItemPlan? duplicateMerge, IReadOnlyList<DuplicateMergeItemPlan>? allMerges, CancellationToken token) =>
        DeletePermanentCoreAsync(taskId, item, confirmed, duplicateMerge, allMerges, preserveMovies: false, mediaFileIds: null, token);

    private async Task<SafeDeleteMovieResult> DeletePermanentCoreAsync(long taskId, SafeDeleteMoviePreview item, bool confirmed,
        DuplicateMergeItemPlan? duplicateMerge, IReadOnlyList<DuplicateMergeItemPlan>? allMerges, bool preserveMovies, IReadOnlyList<long>? mediaFileIds, CancellationToken token)
    {
        bool singleFilePreserve = preserveMovies && mediaFileIds is { Count: > 0 };
        var files = new List<SafeDeleteFileResult>();
        using var movieDiagnostic = new DeleteDiagnosticStage("DELETE_MOVIE", taskId, item.MovieId, item.Files.Count(file => file.WillDelete));
        string phase = "Validation";
        try {
            bool hasLocalDeletions = item.Files.Any(file => file.WillDelete && !string.Equals(file.Status, "CloudOpenList", StringComparison.Ordinal));
            bool hasCloudDeletions = item.Files.Any(file => file.WillDelete && string.Equals(file.Status, "CloudOpenList", StringComparison.Ordinal));
            if (!confirmed
                || (hasLocalDeletions && permanentFiles is null)
                || (hasCloudDeletions && remoteConnections is null)
                || item.Files.Any(file => file.WillDelete && string.IsNullOrEmpty(file.IdentityTicket)))
                throw new UnauthorizedAccessException("任务没有完整的永久删除确认或文件身份凭证。");
            string plan = JsonSerializer.Serialize(item);
            string? backup;
            await using (SqliteConnection read = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
                if (allMerges is not null && duplicateMerge is null)
                    throw new IOException("重复删除任务缺少该影片的合并计划，禁止删除文件。");
                if (duplicateMerge is not null)
                    await ValidateDuplicateKeeperAsync(read, null, taskId, duplicateMerge, token);
                await using var exists = read.CreateCommand();
                exists.CommandText = "SELECT EXISTS(SELECT 1 FROM Movies WHERE Id=$movie)";
                exists.Parameters.AddWithValueSafe("$movie", item.MovieId);
                if (Convert.ToInt64(await exists.ExecuteScalarAsync(token)) == 0)
                    throw new IOException("影片记录已不存在，旧任务不能继续删除文件；请核实原任务结果。");
                await using var get = read.CreateCommand();
                get.CommandText = "SELECT TaskId,PlanJson,BackupPath FROM DeleteProtections WHERE MovieId=$movie";
                get.Parameters.AddWithValueSafe("$movie", item.MovieId);
                await using var row = await get.ExecuteReaderAsync(token);
                backup = null;
                if (await row.ReadAsync(token)) {
                    if (row.GetInt64(0) != taskId || row.GetString(1) != plan) throw new IOException("影片受其他删除计划保护，禁止替换原任务。");
                    backup = row.GetString(2);
                }
            }
            if (backup is null) {
                // Receipts + durable protections handle interrupted quick deletion.
                // Explicit maintenance backups remain unchanged; no full DB copy per task.
                backup = "";
                DeleteDiagnosticStage.Record("DELETE_BACKUP", taskId, 0, "Skipped", 1, new() { ["reason"] = "QuickDeleteUsesDurableReceipts" });
                // Only drain writers of THIS movie/video, outside SQLite.
                phase = "Admission";
                using var admissionDiagnostic = new DeleteDiagnosticStage("DELETE_ADMISSION", taskId, item.MovieId);
                using var admission = await MediaMutationGuard.DeletionAdmissionAsync(databasePath, item.MovieId, item.Files.Where(f => f.WillDelete).Select(f => f.Path), token);
                admissionDiagnostic.Complete();
                phase = "PrepareTransaction";
                await using SqliteConnection db = await OpenAsync(SqliteOpenMode.ReadWrite, token);
                using var prepareDiagnostic = new DeleteDiagnosticStage("DELETE_PREPARE_TRANSACTION", taskId, item.MovieId);
                await using SqliteTransaction tx = db.BeginTransaction(deferred: false);
                prepareDiagnostic.Acquired();
                await ValidatePermanentReferencesAsync(db, tx, item, token, singleFilePreserve ? mediaFileIds : null);
                if (duplicateMerge is not null)
                    await ValidateDuplicateKeeperAsync(db, tx, taskId, duplicateMerge, token);
                await using var insert = db.CreateCommand(); insert.Transaction = tx;
                insert.CommandText = "INSERT INTO DeleteProtections(ProtectionKey,MovieId,TaskId,PlanJson,BackupPath,CreatedAt) VALUES('movie:'||$movie,$movie,$task,$plan,$backup,$at)";
                insert.Parameters.AddWithValueSafe("$movie", item.MovieId); insert.Parameters.AddWithValueSafe("$task", taskId);
                insert.Parameters.AddWithValueSafe("$plan", plan); insert.Parameters.AddWithValueSafe("$backup", backup); insert.Parameters.AddWithValueSafe("$at", Now());
                await insert.ExecuteNonQueryAsync(token);
                foreach (string path in item.Files.Where(f => f.WillDelete).SelectMany(f => MediaMutationGuard.Aliases(f.Path)).Distinct(StringComparer.Ordinal)) {
                    await using var protect = db.CreateCommand(); protect.Transaction = tx;
                    protect.CommandText = "INSERT INTO DeleteProtectedPaths(Path,ProtectionKey) VALUES($path,'movie:'||$movie)";
                    protect.Parameters.AddWithValueSafe("$path", path); protect.Parameters.AddWithValueSafe("$movie", item.MovieId);
                    await protect.ExecuteNonQueryAsync(token);
                }
                await tx.CommitAsync(token);
                prepareDiagnostic.Complete();
            }

            if (duplicateMerge is not null) {
                phase = "DuplicateMergePreflight";
                await using SqliteConnection check = await OpenAsync(SqliteOpenMode.ReadOnly, token);
                await ValidateDuplicateMergeStateAsync(check, null, taskId, duplicateMerge, token);
            }

            // No SQLite connection or transaction is held across ANY file IO.
            // Durable fences survive pause/cancel/crash; receipts make replays safe.
            await EnsureRunnableAsync(taskId, token);
            int filesToDeleteCount = item.Files.Count(file => file.WillDelete);
            int filesDeletedSoFar = 0;
            foreach (var file in item.Files) {
                token.ThrowIfCancellationRequested();
                if (!file.WillDelete) {
                    files.Add(file.Kind == "Video" && file.Status == "Missing"
                        ? new(file.Path, file.Kind, "Missing", "历史失效或不在当前授权目录，已跳过磁盘删除并清理资料库记录。")
                        : file.Kind == "Video" && file.Status == "Shared"
                            ? new(file.Path, file.Kind, "Shared", file.Reason ?? "与保留影片指向同一磁盘文件：保留磁盘原文件不动，仅合并用户数据并清理多余数据库记录。")
                            : new(file.Path, file.Kind, file.Status == "Shared" ? "Shared" : "Retained", autoCleanupManagedResources && file.Status != "Shared" ? "独占托管资源已在删除完成时同步清理。" : "资源已保留，后续通过孤立资源检查。"));
                    continue;
                }
                if (filesDeletedSoFar > 0) await EnsureRunnableAsync(taskId, token);
                try {
                    phase = "FileDelete";
                    using var fileDiagnostic = new DeleteDiagnosticStage("DELETE_FILE", taskId, item.MovieId, 1);
                    if (string.Equals(file.Status, "CloudOpenList", StringComparison.Ordinal)) {
                        try {
                            await DeleteCloudOpenListFileAsync(file.Path, file.IdentityTicket!, token);
                            fileDiagnostic.Complete();
                        } catch (Exception error) { fileDiagnostic.Failed(error); throw; }
                        files.Add(new(file.Path, file.Kind, "Success", "已通过 OpenList 删除网盘原文件。"));
                        filesDeletedSoFar++;
                    } else {
                        try {
                            await permanentFiles!.DeleteAsync(file.Path, file.IdentityTicket!, taskId, item.MovieId, token);
                            fileDiagnostic.Complete();
                        } catch (Exception error) { fileDiagnostic.Failed(error); throw; }
                        files.Add(new(file.Path, file.Kind, "Success", "已永久删除或确认原本不存在。"));
                        filesDeletedSoFar++;
                    }
                } catch (Exception error) {
                    files.Add(new(file.Path, file.Kind, "DeleteFailed", error.Message));
                    throw;
                }
                // For single-file movies, FinalTransaction commits the durable Success receipt
                // immediately after this loop, so skip the redundant intermediate commit.
                if (filesToDeleteCount > 1 && filesDeletedSoFar < filesToDeleteCount) {
                    phase = "FileReceipt";
                    await SaveMovieReceiptAsync(taskId, new(item.MovieId, item.Code, "InProgress", "文件处理中，影片记录仍保留。", files.ToArray(), null), CancellationToken.None);
                }
            }
            await EnsureRunnableAsync(taskId, token);
            phase = "FinalTransaction";
            await using SqliteConnection final = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            using var finalDiagnostic = new DeleteDiagnosticStage("DELETE_FINAL_TRANSACTION", taskId, item.MovieId);
            await using SqliteTransaction commit = final.BeginTransaction(deferred: false);
            finalDiagnostic.Acquired();
            await using (var owner = final.CreateCommand()) {
                owner.Transaction = commit;
                owner.CommandText = "SELECT COUNT(*) FROM DeleteProtections WHERE MovieId=$movie AND TaskId=$task AND PlanJson=$plan";
                owner.Parameters.AddWithValueSafe("$movie", item.MovieId); owner.Parameters.AddWithValueSafe("$task", taskId); owner.Parameters.AddWithValueSafe("$plan", plan);
                if (Convert.ToInt64(await owner.ExecuteScalarAsync(token)) != 1) throw new IOException("删除保护归属已改变，禁止清理影片记录。");
            }
            if (duplicateMerge is not null)
                await ApplyDuplicateMergeAsync(final, commit, taskId, duplicateMerge, token);
            // Remove the fence only inside the SAME final transaction as the
            // record deletion and success receipt. Rollback restores the fence.
            await using (var release = final.CreateCommand()) {
                release.Transaction = commit;
                release.CommandText = "DELETE FROM DeleteProtectedPaths WHERE ProtectionKey='movie:'||$movie; DELETE FROM DeleteProtections WHERE MovieId=$movie AND TaskId=$task";
                release.Parameters.AddWithValueSafe("$movie", item.MovieId); release.Parameters.AddWithValueSafe("$task", taskId);
                await release.ExecuteNonQueryAsync(token);
            }
            SafeDeleteMovieResult success;
            if (singleFilePreserve) {
                string filePlaceholders = string.Join(',', mediaFileIds!.Select((_, i) => $"$mf{i}"));
                await using (var delMf = final.CreateCommand()) {
                    delMf.Transaction = commit;
                    delMf.CommandText = $"DELETE FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND Id IN ({filePlaceholders})";
                    delMf.Parameters.AddWithValueSafe("$movie", item.MovieId);
                    for (int i = 0; i < mediaFileIds!.Count; i++) delMf.Parameters.AddWithValueSafe($"$mf{i}", mediaFileIds[i]);
                    await delMf.ExecuteNonQueryAsync(token);
                }
                await EnsurePrimaryMediaFileExistsAsync(final, commit, item.MovieId, token);
                long? auditId = await RecordSingleFileDeleteAuditAsync(final, commit, item.MovieId, item.Files.Select(f => f.Path), token);
                success = new SafeDeleteMovieResult(item.MovieId, item.Code, "Success",
                    filesToDeleteCount == 0
                        ? "已清理缺失的关联文件记录，影片及评分、收藏、标签和元数据已保留。"
                        : "已永久删除选中的关联视频文件及记录，影片及评分、收藏、标签和元数据已保留。",
                    files.ToArray(), auditId);
            } else {
                await RetainMovieResourcesAsync(final, commit, taskId, item, token);
                MutationResult result = await writer.DeleteMovieInTransactionAsync(item.MovieId, backup, final, commit);
                if (duplicateMerge is not null)
                    await ReleaseDuplicateKeeperIfFinishedAsync(final, commit, taskId, duplicateMerge.KeepMovieId,
                        allMerges!, token);
                bool hasSharedVideo = item.Files.Any(f => f.Kind == "Video" && f.Status == "Shared");
                success = new SafeDeleteMovieResult(item.MovieId, item.Code, "Success",
                    filesToDeleteCount == 0
                        ? (hasSharedVideo
                            ? "与保留影片共享同一磁盘视频文件，已保留原文件不动并合并清理多余资料库记录。"
                            : "所选影片已无现存视频文件，资料库记录已清理。")
                        : (autoCleanupManagedResources
                            ? "所选影片的视频、资料库记录及独占托管图片/NFO/字幕已清理。"
                            : "所选影片的视频及资料库记录已删除；图片、NFO 和元数据存档保留待孤立资源检查。"),
                    files.ToArray(), result.AuditId);
            }
            await SaveMovieReceiptAsync(taskId, success, token, final, commit);
            await commit.CommitAsync(token);
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            finalDiagnostic.Complete();
            movieDiagnostic.Complete();
            return success;
        } catch (Exception error) {
            movieDiagnostic.Failed(error, phase);
            string constraintDetail = error is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } && phase == "FinalTransaction"
                ? await DescribeMovieDeleteForeignKeyBlockersAsync(item.MovieId, CancellationToken.None)
                : "";
            string advice = duplicateMerge is not null
                ? "影片记录、文件收据和保留影片保护已保留；解决冲突或文件错误后请重试原任务。"
                : phase is "Validation" or "Admission" or "PrepareTransaction" or "DuplicateMergePreflight"
                    ? "未执行视频删除，请核实任务与当前影片状态。" : "未完成删除，影片记录和恢复状态保留，请重试原任务。";
            var failure = new SafeDeleteMovieResult(item.MovieId, item.Code, "DeleteFailed", error.Message + (constraintDetail.Length == 0 ? "" : " " + constraintDetail) + " " + advice, files.ToArray(), null);
            await SaveMovieReceiptAsync(taskId, failure, CancellationToken.None);
            return failure;
        }
    }

    private async Task<string> DescribeMovieDeleteForeignKeyBlockersAsync(long movieId, CancellationToken token)
    {
        try {
            await using var db = await OpenAsync(SqliteOpenMode.ReadOnly, token);
            var tables = new List<string>();
            await using (var q = db.CreateCommand()) {
                q.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
                await using var rows = await q.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token)) tables.Add(rows.GetString(0));
            }
            var blockers = new List<string>();
            foreach (string table in tables) {
                string escaped = table.Replace("\"", "\"\"", StringComparison.Ordinal);
                var foreignKeys = new List<(string Column, string Action)>();
                await using (var fk = db.CreateCommand()) {
                    fk.CommandText = $"PRAGMA foreign_key_list(\"{escaped}\")";
                    await using var rows = await fk.ExecuteReaderAsync(token);
                    while (await rows.ReadAsync(token))
                        if (string.Equals(rows.GetString(2), "Movies", StringComparison.OrdinalIgnoreCase)
                            && rows.GetString(6) is ("NO ACTION" or "RESTRICT")) foreignKeys.Add((rows.GetString(3), rows.GetString(6)));
                }
                foreach ((string column, string action) in foreignKeys) {
                    await using var count = db.CreateCommand(); count.CommandText = $"SELECT COUNT(*) FROM \"{escaped}\" WHERE \"{column.Replace("\"", "\"\"", StringComparison.Ordinal)}\"=$movie";
                    count.Parameters.AddWithValueSafe("$movie", movieId);
                    long referenceCount = Convert.ToInt64(await count.ExecuteScalarAsync(token));
                    if (referenceCount > 0) blockers.Add($"{table}.{column}（{referenceCount} 条引用，ON DELETE {action}）");
                }
            }
            return blockers.Count == 0 ? "外键约束未能定位到直接引用行；请检查该影片的迁移表和完整 PRAGMA foreign_key_check。"
                : "阻止删除的外键关联：" + string.Join("；", blockers) + "。";
        } catch (Exception error) { return "外键关联自动定位失败：" + error.Message; }
    }

    private static async Task ValidatePermanentReferencesAsync(SqliteConnection db, SqliteTransaction tx, SafeDeleteMoviePreview item, CancellationToken token, IReadOnlyList<long>? mediaFileIds = null)
    {
        // SQL only: no File.Exists, stat, identity hash, rename or fsync here.
        await using var exists = db.CreateCommand(); exists.Transaction = tx;
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM Movies WHERE Id=$movie)";
        exists.Parameters.AddWithValueSafe("$movie", item.MovieId);
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(token)) == 0)
            throw new IOException("影片记录已不存在，旧任务不能继续删除文件；请核实原任务结果。");
        var known = item.Files.Select(file => NormalizePathForKey(file.Path)).ToHashSet(StringComparer.Ordinal);
        await using var read = db.CreateCommand(); read.Transaction = tx;
        read.Parameters.AddWithValueSafe("$movie", item.MovieId);
        if (mediaFileIds is { Count: > 0 }) {
            int expectedForMovie = item.Files.Count(f => f.Kind == "Video");
            long totalVideos = await ScalarLongAsync(db, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video'", token, tx, ("$movie", item.MovieId));
            if (expectedForMovie <= 0 || totalVideos <= expectedForMovie) throw new IOException("影片至少需保留一个其他视频文件，未执行单文件删除。");
            string filePlaceholders = string.Join(',', mediaFileIds.Select((_, i) => $"$mf{i}"));
            read.CommandText = $"SELECT FilePath FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND Id IN ({filePlaceholders})";
            for (int i = 0; i < mediaFileIds.Count; i++) read.Parameters.AddWithValueSafe($"$mf{i}", mediaFileIds[i]);
            int matched = 0;
            await using (var rows = await read.ExecuteReaderAsync(token))
                while (await rows.ReadAsync(token)) {
                    matched++;
                    if (!known.Contains(NormalizePathForKey(rows.GetString(0)))) throw new IOException("确认后目标文件路径已变化，未删除文件。");
                }
            if (matched != expectedForMovie) throw new IOException("确认后部分目标文件记录已不存在，请重新核查。");
        } else {
            read.CommandText = "SELECT FilePath FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video'";
            await using (var rows = await read.ExecuteReaderAsync(token))
                while (await rows.ReadAsync(token)) if (!known.Contains(NormalizePathForKey(rows.GetString(0)))) throw new IOException("确认后影片新增视频文件，请重新核查原任务，未删除新增视频。");
        }
        read.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='FileOperationJournal'";
        if(Convert.ToInt64(await read.ExecuteScalarAsync(token))>0) {
            read.CommandText="SELECT COUNT(*) FROM FileOperationJournal WHERE MovieId=$movie AND Status IN ('Planned','Moved','RecoveryRequired','Failed')";
            if(Convert.ToInt64(await read.ExecuteScalarAsync(token))>0) throw new IOException("该影片仍有未完成或待恢复的文件整理记录，必须先核实原路径与目标路径，未执行删除。");
        }
        var shared = await SharedPathsAsync(db, item.MovieId, token, tx, item.Files.Where(file => file.WillDelete).Select(file => file.Path));
        if (item.Files.Any(file => file.WillDelete && shared.Contains(ReferenceKey(file.Path)))) throw new IOException("确认后文件出现共享引用，停止删除并保留影片记录。");
    }

    private async Task SaveBatchMovieReceiptsAsync(long taskId, IReadOnlyList<SafeDeleteMovieResult> batchReceipts, CancellationToken token, SqliteConnection? borrowed = null, SqliteTransaction? transaction = null)
    {
        if (batchReceipts.Count == 0) return;
        await receiptGate.WaitAsync(token);
        try {
            await using var owned = borrowed is null ? await OpenAsync(SqliteOpenMode.ReadWrite, token) : null;
            var db = borrowed ?? owned!;
            await using var ownedTransaction = transaction is null ? db.BeginTransaction(deferred: false) : null;
            var tx = transaction ?? ownedTransaction!;
            await using var read = db.CreateCommand(); read.Transaction = tx;
            read.CommandText = "SELECT ResultJson,TotalItems FROM Tasks WHERE Id=$id";
            read.Parameters.AddWithValueSafe("$id", taskId);
            await using var row = await read.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) throw new IOException("删除任务已不存在，不能丢弃恢复依据。");
            var prior = row.IsDBNull(0) ? null : JsonSerializer.Deserialize<SafeDeleteTaskResult>(row.GetString(0));
            int total = row.GetInt32(1);
            var updatedIds = batchReceipts.Select(r => r.MovieId).ToHashSet();
            var receipts = prior?.Items.Where(value => !updatedIds.Contains(value.MovieId)).ToList() ?? [];
            receipts.AddRange(batchReceipts);
            await row.DisposeAsync();
            await using var save = db.CreateCommand(); save.Transaction = tx;
            int done = receipts.Count;
            double progress = total == 0 ? 0 : Math.Round(done * 100d / total, 2);
            SafeDeleteMovieResult lastFailureOrFirst = batchReceipts.LastOrDefault(r => r.Status != "Success") ?? batchReceipts[^1];
            save.CommandText = "UPDATE Tasks SET ResultJson=$result,ResultSummary=CASE WHEN Status='Cancelled' THEN ResultSummary ELSE $summary END,CompletedItems=$done,Progress=$progress,CurrentMovieId=(SELECT Id FROM Movies WHERE Id=$movie),UpdatedAt=$at WHERE Id=$id";
            save.Parameters.AddWithValueSafe("$summary", $"删除进度：{receipts.Count(v => v.Status == "Success")} 成功，{receipts.Count(v => v.Status == "DeleteFailed")} 失败，共 {total} 部。");
            save.Parameters.AddWithValueSafe("$done", done);
            save.Parameters.AddWithValueSafe("$progress", progress);
            save.Parameters.AddWithValueSafe("$movie", lastFailureOrFirst.Status == "Success" ? DBNull.Value : (object)lastFailureOrFirst.MovieId);
            save.Parameters.AddWithValueSafe("$result", JsonSerializer.Serialize(new SafeDeleteTaskResult(total, receipts.Count(v => v.Status == "Success"), receipts.Count(v => v.Status == "DeleteFailed"), receipts)));
            save.Parameters.AddWithValueSafe("$at", Now()); save.Parameters.AddWithValueSafe("$id", taskId);
            await save.ExecuteNonQueryAsync(token);
            if (ownedTransaction is not null) await ownedTransaction.CommitAsync(token);
        } finally { receiptGate.Release(); }
    }

    private async Task SaveMovieReceiptAsync(long taskId, SafeDeleteMovieResult receipt, CancellationToken token, SqliteConnection? borrowed = null, SqliteTransaction? transaction = null)
    {
        await receiptGate.WaitAsync(token);
        try {
            await using var owned = borrowed is null ? await OpenAsync(SqliteOpenMode.ReadWrite, token) : null;
            var db = borrowed ?? owned!;
            await using var ownedTransaction = transaction is null ? db.BeginTransaction(deferred: false) : null;
            var tx = transaction ?? ownedTransaction!;
            await using var read = db.CreateCommand(); read.Transaction = tx;
            read.CommandText = "SELECT ResultJson,TotalItems FROM Tasks WHERE Id=$id";
            read.Parameters.AddWithValueSafe("$id", taskId);
            await using var row = await read.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) throw new IOException("删除任务已不存在，不能丢弃恢复依据。");
            var prior = row.IsDBNull(0) ? null : JsonSerializer.Deserialize<SafeDeleteTaskResult>(row.GetString(0));
            int total = row.GetInt32(1);
            var receipts = prior?.Items.Where(value => value.MovieId != receipt.MovieId).ToList() ?? [];
            receipts.Add(receipt);
            await row.DisposeAsync();
            await using var save = db.CreateCommand(); save.Transaction = tx;
            int done = receipts.Count;
            double progress = total == 0 ? 0 : Math.Round(done * 100d / total, 2);
            // Keep the historical MovieId in ResultJson even after another task removed the
            // movie; CurrentMovieId is a live foreign key and must never mask the real error.
            save.CommandText = "UPDATE Tasks SET ResultJson=$result,ResultSummary=CASE WHEN Status='Cancelled' THEN ResultSummary ELSE $summary END,CompletedItems=$done,Progress=$progress,CurrentMovieId=(SELECT Id FROM Movies WHERE Id=$movie),UpdatedAt=$at WHERE Id=$id";
            save.Parameters.AddWithValueSafe("$summary", $"删除进度：{receipts.Count(v => v.Status == "Success")} 成功，{receipts.Count(v => v.Status == "DeleteFailed")} 失败，共 {total} 部。");
            save.Parameters.AddWithValueSafe("$done", done);
            save.Parameters.AddWithValueSafe("$progress", progress);
            save.Parameters.AddWithValueSafe("$movie", receipt.Status == "Success" ? DBNull.Value : (object)receipt.MovieId);
            save.Parameters.AddWithValueSafe("$result", JsonSerializer.Serialize(new SafeDeleteTaskResult(total, receipts.Count(v => v.Status == "Success"), receipts.Count(v => v.Status == "DeleteFailed"), receipts)));
            save.Parameters.AddWithValueSafe("$at", Now()); save.Parameters.AddWithValueSafe("$id", taskId);
            await save.ExecuteNonQueryAsync(token);
            if (ownedTransaction is not null) await ownedTransaction.CommitAsync(token);
        } finally { receiptGate.Release(); }
    }

    private async Task<SafeDeleteMovieResult> DeleteMediaItemAsync(long taskId, SafeDeleteMoviePreview item, bool deleteDatabaseInfo, bool preserveMovie,
        IReadOnlyList<long>? mediaFileIds, SafeDeleteMovieResult? previousReceipt, DeletePerformanceMetrics metrics, CancellationToken token)
    {
        if (deleteDatabaseInfo && !preserveMovie && previousReceipt?.Status == "FilesDeletedPendingDatabase"
            && !await MovieExistsAsync(item.MovieId, token))
            return new(item.MovieId, item.Code, "Success", "已根据持久化收据确认文件与数据库阶段均已完成。", previousReceipt.Files, previousReceipt.AuditId);
        var fileResults = new List<SafeDeleteFileResult>();
        IEnumerable<SafeDeletePathPreview> filesToDelete;
        if (preserveMovie)
        {
            // Duplicate-organizer preview orders the primary video first. Keep that representative
            // when a Movie has multiple MediaFiles; when specific MediaFileIds were chosen by the
            // caller, BuildMoviePreviewAsync already scoped item.Files to those selections.
            List<SafeDeletePathPreview> videos = item.Files.Where(file => file.WillDelete && file.Kind == "Video").ToList();
            bool explicitSelection = mediaFileIds is { Count: > 0 };
            filesToDelete = !explicitSelection && videos.Count > 1 ? videos.Skip(1) : videos;
        }
        else filesToDelete = item.Files.Where(file => file.WillDelete);
        foreach (SafeDeletePathPreview file in filesToDelete) {
            token.ThrowIfCancellationRequested();
            var fileCheckTimer = Stopwatch.StartNew();
            bool fileExists = File.Exists(file.Path);
            metrics.FileCheckMs += fileCheckTimer.ElapsedMilliseconds;
            if (!fileExists) {
                // A prior durable receipt means the physical operation completed
                // before the process stopped. Treat that path as already deleted
                // so retry can finish the database step without deleting again.
                SafeDeleteFileResult? priorFile = previousReceipt?.Files.FirstOrDefault(value =>
                    string.Equals(Path.GetFullPath(value.Path), Path.GetFullPath(file.Path), StringComparison.OrdinalIgnoreCase));
                if (priorFile?.Status == "Success")
                    fileResults.Add(new(file.Path, file.Kind, "Success", "已根据持久化收据确认此前已移入回收站。"));
                else
                    fileResults.Add(new(file.Path, file.Kind, file.Kind == "Video" ? "FileMissing" : "Skipped", "文件不存在。"));
                continue;
            }
            try {
                var recycleTimer = Stopwatch.StartNew();
                FileSystem.DeleteFile(file.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                metrics.RecycleBinMs += recycleTimer.ElapsedMilliseconds;
                fileResults.Add(new(file.Path, file.Kind, "Success", "已移入系统回收站。"));
            }
            catch (IOException error) {
                fileResults.Add(new(file.Path, file.Kind, "InUse", error.Message));
            }
            catch (UnauthorizedAccessException error) {
                fileResults.Add(new(file.Path, file.Kind, "AccessDenied", error.Message));
            }
            catch (Exception error) {
                fileResults.Add(new(file.Path, file.Kind, "DeleteFailed", error.Message));
            }
        }

        bool hasRecycledVideo = fileResults.Any(result => result.Kind == "Video" && result.Status == "Success");
        bool hasRealVideoFailure = fileResults.Any(result => result.Kind == "Video" && result.Status is "InUse" or "AccessDenied" or "DeleteFailed");
        bool allVideosMissing = fileResults.Where(result => result.Kind == "Video").All(result => result.Status == "FileMissing");
        bool originalFailed = hasRealVideoFailure || (allVideosMissing && !hasRecycledVideo);
        bool anyFailed = fileResults.Any(result => result.Status is "AccessDenied" or "InUse" or "DeleteFailed");
        if (originalFailed || anyFailed)
            return new(item.MovieId, item.Code, originalFailed ? "DeleteFailed" : "CompletedWithErrors",
                hasRecycledVideo
                    ? "部分文件移入回收站后遇到占用或权限错误；已停步并保留当前数据库记录。"
                    : "部分文件未删除，数据库记录已保留。",
                fileResults, null);

        // Persist the physical result before touching database rows. If the
        // process stops between these two systems, recovery can safely replay
        // only the database phase from this receipt.
        if (deleteDatabaseInfo && hasRecycledVideo)
            await SaveMovieReceiptAsync(taskId,
                new(item.MovieId, item.Code, "FilesDeletedPendingDatabase", "文件已移入回收站，等待数据库更新。", fileResults, null),
                CancellationToken.None);

        long? auditId = null;
        string message = "影片文件已移入回收站。";
        if (deleteDatabaseInfo && preserveMovie) {
            using var preservePermit = await MediaMutationGuard.EnterAsync(databasePath, item.MovieId,
                fileResults.Where(r => r.Kind == "Video").Select(r => r.Path).ToArray(), token);
            await SqliteBusyRetry.ExecuteAsync(async ct => {
                await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
                await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
                var queryTimer = Stopwatch.StartNew();
                long videoCount = await ScalarLongAsync(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video'", ct, tx, ("$movie", item.MovieId));
                metrics.MediaFileQueryMs += queryTimer.ElapsedMilliseconds;
                foreach (SafeDeleteFileResult handledVideo in fileResults.Where(result => result.Kind == "Video" && result.Status is "Success" or "FileMissing"))
                {
                    if (videoCount == 1) {
                        var writeTimer = Stopwatch.StartNew();
                        await ExecuteAsync(connection, tx, "UPDATE MediaFiles SET ExistsState='Missing',UpdatedAt=$at WHERE MovieId=$movie AND FilePath=$path", ct,
                            ("$movie", item.MovieId), ("$path", handledVideo.Path), ("$at", Now()));
                        metrics.DatabaseWriteMs += writeTimer.ElapsedMilliseconds;
                    }
                    else {
                        var writeTimer = Stopwatch.StartNew();
                        await ExecuteAsync(connection, tx, "DELETE FROM MediaFiles WHERE MovieId=$movie AND FilePath=$path", ct,
                            ("$movie", item.MovieId), ("$path", handledVideo.Path));
                        metrics.DatabaseWriteMs += writeTimer.ElapsedMilliseconds;
                        videoCount = await ScalarLongAsync(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video'", ct, tx, ("$movie", item.MovieId));
                    }
                }
                await EnsurePrimaryMediaFileExistsAsync(connection, tx, item.MovieId, ct);
                await tx.CommitAsync(ct);
            }, token, maxAttempts: 4);
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            message = "重复媒体文件已移入回收站，影片及评分、收藏、标签和元数据已保留。";
        }
        else if (deleteDatabaseInfo) {
            MovieDeletePreview preview = await writer.PreviewDeleteMovieAsync(item.MovieId);
            var writeTimer = Stopwatch.StartNew();
            MutationResult deleted = await writer.DeleteMovieAsync(item.MovieId, new(preview.ConfirmationToken), null, (ms, bytes) => { metrics.DatabaseBackupMs += ms; metrics.DatabaseBackupBytes += bytes; });
            metrics.DatabaseWriteMs += writeTimer.ElapsedMilliseconds;
            auditId = deleted.AuditId;
            SmartOrganizationReader.Invalidate(databasePath);
            message = "影片文件已移入回收站，数据库记录已删除。";
        }
        return new(item.MovieId, item.Code, "Success", message, fileResults, auditId);
    }

    private async Task<bool> MovieExistsAsync(long movieId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        return await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$id", token, ("$id", movieId)) > 0;
    }

    private async Task<List<SafeDeleteMoviePreview>> BuildMoviesPreviewBatchAsync(SqliteConnection connection, long[] movieIds,
        string mode, bool deleteDatabaseInfo, CancellationToken token, PreviewMetrics metrics, IReadOnlyList<long>? mediaFileIds = null)
    {
        if (movieIds.Length == 1)
            return [await BuildMoviePreviewAsync(connection, movieIds[0], mode, deleteDatabaseInfo, token, metrics, mediaFileIds)];

        string idsJson = JsonSerializer.Serialize(movieIds);
        var movieTimer = Stopwatch.StartNew();
        var movies = new Dictionary<long, (string Code, string Title, string? Nfo)>(movieIds.Length);
        await using (SqliteCommand mq = connection.CreateCommand()) {
            mq.CommandText = "SELECT Id,COALESCE(Code,''),COALESCE(Title,''),COALESCE(NfoPath,'') FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
            mq.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader r = await mq.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long id = r.GetInt64(0);
                string c = string.IsNullOrWhiteSpace(r.GetString(1)) ? $"#{id}" : r.GetString(1);
                string t = r.GetString(2);
                string? nfo = string.IsNullOrWhiteSpace(r.GetString(3)) ? null : r.GetString(3);
                movies[id] = (c, t, nfo);
            }
        }
        metrics.MovieQueryMs += movieTimer.ElapsedMilliseconds;
        foreach (long id in movieIds)
            if (!movies.ContainsKey(id)) throw new KeyNotFoundException($"影片 {id} 不存在。");

        if (mode == "metadata") {
            var metadataInfo = deleteDatabaseInfo
                ? new[] { "影片基本信息", "媒体文件登记", "演员/导演/标签/类型/系列/厂商关系", "评分/收藏/播放历史", "图片登记", "任务关联与外部 ID" }
                : Array.Empty<string>();
            return movieIds.Select(id => new SafeDeleteMoviePreview(id, movies[id].Code, movies[id].Title, null, false, 0,
                metadataInfo, [], ["媒体文件、图片文件和 NFO 均不会被删除。"])).ToList();
        }

        var filesByMovie = movieIds.ToDictionary(id => id, _ => new List<SafeDeletePathPreview>());
        bool skipDiskCheck = mode == "permanent";
        bool hasStorageType = false;
        await using (var columns = connection.CreateCommand()) {
            columns.CommandText = "PRAGMA table_info(Libraries)";
            await using var columnReader = await columns.ExecuteReaderAsync(token);
            while (await columnReader.ReadAsync(token))
                if (string.Equals(columnReader.GetString(1), "StorageType", StringComparison.OrdinalIgnoreCase)) hasStorageType = true;
        }
        string storageSelect = hasStorageType ? "COALESCE(l.StorageType,'local')" : "'local'";
        string storageJoin = hasStorageType ? " LEFT JOIN Libraries l ON l.Id=f.LibraryId" : "";
        var mediaTimer = Stopwatch.StartNew();
        await using (SqliteCommand media = connection.CreateCommand()) {
            media.CommandText = $"SELECT f.MovieId,f.FilePath,COALESCE(f.FileSize,0),f.MediaType,{storageSelect} FROM MediaFiles f{storageJoin} WHERE f.MovieId IN (SELECT value FROM json_each($ids))" + (mediaFileIds is null ? "" : " AND f.Id IN (" + string.Join(',', mediaFileIds.Select((_, index) => "$file" + index)) + ")") + " ORDER BY f.MovieId,f.IsPrimary DESC,f.Id";
            media.Parameters.AddWithValueSafe("$ids", idsJson);
            if (mediaFileIds is not null) for (int index = 0; index < mediaFileIds.Count; index++) media.Parameters.AddWithValueSafe("$file" + index, mediaFileIds[index]);
            await using SqliteDataReader rows = await media.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                long mid = rows.GetInt64(0);
                string path = rows.GetString(1);
                long size = rows.GetInt64(2);
                string kind = rows.GetString(3);
                string storage = rows.GetString(4);
                bool cloud = storage is "cloud_mount" or "remote_cloud";
                var checkTimer = Stopwatch.StartNew();
                bool exists = cloud || (!skipDiskCheck && File.Exists(path));
                metrics.FileCheckMs += checkTimer.ElapsedMilliseconds;
                filesByMovie[mid].Add(new(kind, path, exists, exists && !cloud ? SafeSize(path, size) : size, !cloud,
                    cloud ? "Cloud" : exists ? "Ready" : "Missing",
                    cloud ? "网盘文件由云端管理，不做本地磁盘检查。" : skipDiskCheck || exists ? null : "文件不存在，删除媒体时将保留数据库记录。"));
            }
        }
        metrics.MediaFileQueryMs += mediaTimer.ElapsedMilliseconds;

        if (mediaFileIds is null) {
            await using SqliteCommand img = connection.CreateCommand();
            img.CommandText = "SELECT MovieId,ImageType,FilePath,COALESCE(FileSize,0) FROM Images WHERE MovieId IN (SELECT value FROM json_each($ids)) AND FilePath IS NOT NULL ORDER BY MovieId,ImageType,Id";
            img.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader rows = await img.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                long mid = rows.GetInt64(0);
                string path = rows.GetString(2);
                var checkTimer = Stopwatch.StartNew();
                bool exists = !skipDiskCheck && File.Exists(path);
                metrics.FileCheckMs += checkTimer.ElapsedMilliseconds;
                filesByMovie[mid].Add(new(rows.GetString(1), path, exists, exists ? SafeSize(path, rows.GetInt64(3)) : rows.GetInt64(3),
                    true, exists ? "Ready" : "Missing", exists ? null : "图片文件不存在，仅删除登记。"));
            }
            foreach (long id in movieIds) {
                string? nfo = movies[id].Nfo;
                if (string.IsNullOrWhiteSpace(nfo)) continue;
                var checkTimer = Stopwatch.StartNew();
                bool exists = !skipDiskCheck && File.Exists(nfo);
                metrics.FileCheckMs += checkTimer.ElapsedMilliseconds;
                filesByMovie[id].Add(new("NFO", nfo, exists, exists ? SafeSize(nfo, 0) : 0, true, exists ? "Ready" : "Missing",
                    exists ? null : "NFO 文件不存在。"));
            }
        }

        var dbInfo = deleteDatabaseInfo
            ? new[] { "影片基本信息", "媒体文件登记", "演员/导演/标签/类型/系列/厂商关系", "评分/收藏/播放历史", "图片登记", "任务关联与外部 ID" }
            : Array.Empty<string>();
        var result = new List<SafeDeleteMoviePreview>(movieIds.Length);
        foreach (long id in movieIds) {
            List<SafeDeletePathPreview> files = filesByMovie[id];
            string? primary = files.FirstOrDefault(file => file.Kind == "Video")?.Path;
            bool primaryExists = !skipDiskCheck && primary is not null && File.Exists(primary);
            var warnings = new List<string>();
            if (mode == "media" && !primaryExists) warnings.Add("原始影片文件不存在，执行时不会删除数据库记录。");
            result.Add(new(id, movies[id].Code, movies[id].Title, primary, primaryExists,
                files.Where(f => f.WillDelete).Sum(f => f.Size), dbInfo, files, warnings));
        }
        return result;
    }

    private async Task PreparePermanentBatchAsync(SqliteConnection db, List<SafeDeleteMoviePreview> items, bool allowSharedVideoRetention, CancellationToken token, bool preserveMovies = false)
    {
        if (items.Count == 1) {
            items[0] = await PreparePermanentAsync(db, items[0], allowSharedVideoRetention, token, preserveMovies);
            return;
        }
        long[] movieIds = items.Select(i => i.MovieId).ToArray();
        string idsJson = JsonSerializer.Serialize(movieIds);
        var extraFiles = movieIds.ToDictionary(id => id, _ => new List<SafeDeletePathPreview>());
        HashSet<long> librarylessMovies = await LibrarylessMoviesWithOtherLibraryVideosAsync(db, movieIds, token);
        if (!preserveMovies) {
            foreach (var (table, column, kind) in new[] { ("ImageCacheEntries", "CachePath", "Thumbnail"), ("NfoDocuments", "FilePath", "NFO") }) {
                if (!await HasTableAsync(db, table, token)) continue;
                await using var query = db.CreateCommand();
                query.CommandText = $"SELECT MovieId,{column} FROM {table} WHERE MovieId IN (SELECT value FROM json_each($ids)) AND {column} IS NOT NULL";
                query.Parameters.AddWithValueSafe("$ids", idsJson);
                await using var reader = await query.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) {
                    string val = reader.GetString(1);
                    if (!string.IsNullOrWhiteSpace(val))
                        extraFiles[reader.GetInt64(0)].Add(new(kind, val, false, 0, false, "Retained", "保留供孤立资源扫描。"));
                }
            }
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var videoStates = movieIds.ToDictionary(id => id, _ => new Dictionary<string, string>(comparer));
        await using (var stateCmd = db.CreateCommand()) {
            stateCmd.CommandText = "SELECT MovieId,FilePath,COALESCE(ExistsState,'') FROM MediaFiles WHERE MovieId IN (SELECT value FROM json_each($ids)) AND MediaType='Video'";
            stateCmd.Parameters.AddWithValueSafe("$ids", idsJson);
            await using var reader = await stateCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) {
                if (!reader.IsDBNull(1))
                    videoStates[reader.GetInt64(0)][ReferenceKey(reader.GetString(1))] = reader.GetString(2);
            }
        }

        string[] allVideoPaths = items.SelectMany(i => i.Files.Where(f => f.Kind == "Video").Select(f => f.Path)).Distinct(comparer).ToArray();
        using IDisposable globalAdmission = await MediaMutationGuard.AdmissionAsync(databasePath, false, token);
        await MediaMutationGuard.CheckBatchMoviesAsync(databasePath, movieIds, allVideoPaths, token);
        Dictionary<string, HashSet<long>> pathOwners = await SharedPathOwnersBatchAsync(db, allVideoPaths, token);

        Dictionary<long, Dictionary<string, CloudVideoDeleteTarget>> cloudTargetsByMovie = new(items.Count);
        foreach (SafeDeleteMoviePreview item in items)
            cloudTargetsByMovie[item.MovieId] = await CloudVideoTargetsAsync(db, item.MovieId, token);

        var toInspect = items
            .Where(i => !librarylessMovies.Contains(i.MovieId))
            .SelectMany(i => i.Files
                .Where(f => f.Kind == "Video"
                    && !cloudTargetsByMovie[i.MovieId].ContainsKey(ReferenceKey(f.Path))
                    && !(allowSharedVideoRetention && pathOwners.TryGetValue(ReferenceKey(f.Path), out var owners) && owners.Any(o => o != i.MovieId)))
                .DistinctBy(f => ReferenceKey(f.Path))
                .Select(f => (Path: f.Path, MovieId: i.MovieId)))
            .ToArray();
        IReadOnlyDictionary<string, (PermanentFileIdentity? Identity, Exception? Error)> inspected = toInspect.Length > 0
            ? (permanentFiles is not null
                ? await permanentFiles.InspectBatchAsync(toInspect, token)
                : throw new PlatformNotSupportedException("当前运行环境未启用本地文件受控永久删除能力，文件与数据库均未修改。"))
            : new Dictionary<string, (PermanentFileIdentity?, Exception?)>(StringComparer.Ordinal);

        for (int idx = 0; idx < items.Count; idx++) {
            SafeDeleteMoviePreview item = items[idx];
            bool downgradedMovie = librarylessMovies.Contains(item.MovieId);
            var files = item.Files.ToList();
            files.AddRange(extraFiles[item.MovieId]);
            var planned = new List<SafeDeletePathPreview>(files.Count);
            Dictionary<string, CloudVideoDeleteTarget> cloudTargets = cloudTargetsByMovie[item.MovieId];
            foreach (var file in files.DistinctBy(f => ReferenceKey(f.Path))) {
                bool shared = pathOwners.TryGetValue(ReferenceKey(file.Path), out var owners) && owners.Any(o => o != item.MovieId);
                if (file.Kind == "Video" && cloudTargets.TryGetValue(ReferenceKey(file.Path), out CloudVideoDeleteTarget? cloudTarget)) {
                    planned.Add(PlanCloudPermanentVideo(file, cloudTarget, shared, allowSharedVideoRetention, remoteConnections is not null));
                    continue;
                }
                if (downgradedMovie && file.Kind == "Video") {
                    bool fileExists = SafeFileExists(file.Path);
                    planned.Add(file with {
                        IdentityTicket = "db-only",
                        Exists = fileExists,
                        Status = fileExists ? "Downgraded" : "Missing",
                        Reason = fileExists ? DatabaseOnlyDowngradeReason : "文件不存在，仅删除资料库记录。",
                        Size = fileExists ? SafeSize(file.Path, file.Size) : 0,
                        WillDelete = false,
                    });
                    continue;
                }
                if (file.Kind != "Video") {
                    planned.Add(file with { IdentityTicket = null, WillDelete = false, Status = shared ? "Shared" : "Retained", Reason = shared ? "保留共享资源。" : autoCleanupManagedResources ? "独占托管资源将在删除完成时同步清理。" : "本次保留，后续通过孤立资源检查。" });
                    continue;
                }
                if (shared && allowSharedVideoRetention) {
                    bool existsShared = SafeFileExists(file.Path);
                    planned.Add(file with {
                        IdentityTicket = null,
                        Exists = existsShared,
                        Status = "Shared",
                        Reason = "与保留影片指向同一磁盘文件：保留磁盘原文件不动，仅合并用户数据并清理多余数据库记录。",
                        Size = existsShared ? SafeSize(file.Path, file.Size) : file.Size,
                        WillDelete = false,
                    });
                    continue;
                }
                var (identity, error) = inspected[file.Path];
                if (error is UnauthorizedAccessException) {
                    bool markedMissing = videoStates[item.MovieId].TryGetValue(ReferenceKey(file.Path), out string? state)
                        && string.Equals(state, "Missing", StringComparison.OrdinalIgnoreCase);
                    bool legacyWindowsOnLinux = OperatingSystem.IsLinux() && IsWindowsAbsolutePath(file.Path);
                    if (!markedMissing && !legacyWindowsOnLinux && SafeFileExists(file.Path)) {
                        downgradedMovie = true;
                        planned.Add(file with {
                            IdentityTicket = "db-only",
                            Exists = true,
                            Status = "Downgraded",
                            Reason = DatabaseOnlyDowngradeReason,
                            Size = SafeSize(file.Path, file.Size),
                            WillDelete = false,
                        });
                        continue;
                    }
                    planned.Add(file with {
                        IdentityTicket = "db-only-missing",
                        Exists = false,
                        Status = "Missing",
                        Reason = "历史失效路径（不在当前授权媒体目录），仅清理资料库记录，不触碰磁盘。",
                        Size = 0,
                        WillDelete = false,
                    });
                    continue;
                }
                if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                if (shared) throw new InvalidOperationException("所选影片的视频路径被其他影片或资源引用，禁止删除。");
                bool exists = identity!.Ticket != "missing";
                planned.Add(file with {
                    IdentityTicket = identity.Ticket,
                    Exists = exists,
                    Status = exists ? "Ready" : "Missing",
                    Reason = exists ? null : "文件不存在，仅删除资料库记录。",
                    Size = identity.Size,
                    WillDelete = true,
                });
            }
            if (downgradedMovie)
                planned = planned.Select(file => file.Kind == "Video"
                    ? file with { IdentityTicket = "db-only", WillDelete = false, Status = "Downgraded", Reason = DatabaseOnlyDowngradeReason }
                    : file).ToList();
            bool primaryExists = planned.Any(f => f.Kind == "Video" && f.Exists);
            bool hasSharedVideo = planned.Any(f => f.Kind == "Video" && f.Status == "Shared");
            var warnings = item.Warnings.ToList();
            bool hasVideo = item.Files.Any(f => f.Kind == "Video");
            if (!hasVideo)
                warnings.Add("所选影片没有已登记的视频文件，确认后将仅彻底清理资料库记录（含评分、标签与历史）。");
            else if (hasSharedVideo && planned.All(f => !f.WillDelete))
                warnings.Add("所选影片与保留影片共享同一磁盘视频文件，不会删除物理视频文件，仅合并用户数据并清理多余资料库记录。");
            else if (!primaryExists)
                warnings.Add("所选影片无现存视频文件，确认后仅清理资料库记录，不触碰磁盘。");
            if (downgradedMovie) warnings.Add(DatabaseOnlyDowngradeReason);
            items[idx] = item with {
                PrimaryExists = primaryExists,
                Files = planned,
                EstimatedBytes = planned.Where(f => f.WillDelete).Sum(f => f.Size),
                Warnings = warnings,
                DowngradedToDatabaseOnly = downgradedMovie,
                DowngradeReason = downgradedMovie ? DatabaseOnlyDowngradeReason : null,
            };
        }
    }

    private async Task<SafeDeleteMoviePreview> BuildMoviePreviewAsync(SqliteConnection connection, long movieId,
        string mode, bool deleteDatabaseInfo, CancellationToken token, PreviewMetrics metrics, IReadOnlyList<long>? mediaFileIds = null, SqliteTransaction? tx = null)
    {
        var movieTimer = Stopwatch.StartNew();
        await using SqliteCommand movie = connection.CreateCommand();
        movie.Transaction = tx;
        movie.CommandText = "SELECT Id,COALESCE(Code,''),COALESCE(Title,''),COALESCE(NfoPath,'') FROM Movies WHERE Id=$id";
        movie.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader reader = await movie.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new KeyNotFoundException($"影片 {movieId} 不存在。");
        string code = string.IsNullOrWhiteSpace(reader.GetString(1)) ? $"#{movieId}" : reader.GetString(1);
        string title = reader.GetString(2);
        string? nfo = string.IsNullOrWhiteSpace(reader.GetString(3)) ? null : reader.GetString(3);
        await reader.DisposeAsync();
        metrics.MovieQueryMs += movieTimer.ElapsedMilliseconds;

        if (mode == "metadata") {
            // Database-only deletion never touches media, image or NFO files.
            // Do not stat the whole resource list just to show a confirmation.
            var metadataInfo = deleteDatabaseInfo
                ? new[] { "影片基本信息", "媒体文件登记", "演员/导演/标签/类型/系列/厂商关系", "评分/收藏/播放历史", "图片登记", "任务关联与外部 ID" }
                : Array.Empty<string>();
            return new(movieId, code, title, null, false, 0, metadataInfo, [],
                ["媒体文件、图片文件和 NFO 均不会被删除。"]);
        }

        var files = new List<SafeDeletePathPreview>();
        var mediaTimer = Stopwatch.StartNew();
        await using (SqliteCommand media = connection.CreateCommand()) {
            media.Transaction = tx;
            media.CommandText = "SELECT FilePath,COALESCE(FileSize,0),MediaType,IsPrimary FROM MediaFiles WHERE MovieId=$id" + (mediaFileIds is null ? "" : " AND Id IN (" + string.Join(',', mediaFileIds.Select((_, index) => "$file" + index)) + ")") + " ORDER BY IsPrimary DESC,Id";
            media.Parameters.AddWithValueSafe("$id", movieId);
            if (mediaFileIds is not null) for (int index = 0; index < mediaFileIds.Count; index++) media.Parameters.AddWithValueSafe("$file" + index, mediaFileIds[index]);
            await using SqliteDataReader rows = await media.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                string path = rows.GetString(0);
                long size = rows.GetInt64(1);
                string kind = rows.GetString(2);
                var checkTimer = Stopwatch.StartNew();
                bool skipDiskCheck = mode == "permanent";
                bool exists = !skipDiskCheck && File.Exists(path);
                metrics.FileCheckMs += checkTimer.ElapsedMilliseconds;
                files.Add(new(kind, path, exists, exists ? SafeSize(path, size) : size, mode != "metadata", exists ? "Ready" : "Missing",
                    skipDiskCheck || exists ? null : "文件不存在，删除媒体时将保留数据库记录。"));
            }
        }
        metrics.MediaFileQueryMs += mediaTimer.ElapsedMilliseconds;
        if (mediaFileIds is null) await using (SqliteCommand images = connection.CreateCommand()) {
            images.Transaction = tx;
            images.CommandText = "SELECT ImageType,FilePath,COALESCE(FileSize,0) FROM Images WHERE MovieId=$id AND FilePath IS NOT NULL ORDER BY ImageType,Id";
            images.Parameters.AddWithValueSafe("$id", movieId);
            await using SqliteDataReader rows = await images.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                string path = rows.GetString(1);
                var checkTimer = Stopwatch.StartNew();
                bool exists = mode != "permanent" && File.Exists(path);
                metrics.FileCheckMs += checkTimer.ElapsedMilliseconds;
                files.Add(new(rows.GetString(0), path, exists, exists ? SafeSize(path, rows.GetInt64(2)) : rows.GetInt64(2),
                    mode != "metadata", exists ? "Ready" : "Missing", exists ? null : "图片文件不存在，仅删除登记。"));
            }
        }
        if (mediaFileIds is null && !string.IsNullOrWhiteSpace(nfo)) {
            var checkTimer = Stopwatch.StartNew();
            bool exists = mode != "permanent" && File.Exists(nfo);
            metrics.FileCheckMs += checkTimer.ElapsedMilliseconds;
            files.Add(new("NFO", nfo, exists, exists ? SafeSize(nfo, 0) : 0, mode != "metadata", exists ? "Ready" : "Missing",
                exists ? null : "NFO 文件不存在。"));
        }

        string? primary = files.FirstOrDefault(file => file.Kind == "Video")?.Path;
        bool primaryExists = mode != "permanent" && primary is not null && File.Exists(primary);
        var dbInfo = deleteDatabaseInfo
            ? new[] { "影片基本信息", "媒体文件登记", "演员/导演/标签/类型/系列/厂商关系", "评分/收藏/播放历史", "图片登记", "任务关联与外部 ID" }
            : Array.Empty<string>();
        var warnings = new List<string>();
        if (mode == "media" && !primaryExists) warnings.Add("原始影片文件不存在，执行时不会删除数据库记录。");
        if (mode == "metadata") warnings.Add("媒体文件、图片文件和 NFO 均不会被删除。");
        return new(movieId, code, title, primary, primaryExists, files.Where(file => file.WillDelete).Sum(file => file.Size),
            dbInfo, files, warnings);
    }

    private async Task PersistProgressAsync(long taskId, int total, int completed, List<SafeDeleteMovieResult> results, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        string result = JsonSerializer.Serialize(new SafeDeleteTaskResult(total, results.Count(item => item.Status == "Success"),
            results.Count(item => item.Status != "Success"), results));
        await ExecuteAsync(connection, "UPDATE Tasks SET Stage=CASE WHEN Status='Paused' THEN 'Paused' ELSE Stage END,Progress=$progress,CompletedItems=$done,ResultJson=$result,UpdatedAt=$at WHERE Id=$id",
            token, ("$progress", total == 0 ? 0 : Math.Round(completed * 100d / total, 2)), ("$done", completed),
            ("$result", result), ("$at", Now()), ("$id", taskId));
    }

    private async Task CompleteTaskAsync(long taskId, int total, List<SafeDeleteMovieResult> results, DeletePerformanceMetrics metrics, CancellationToken token)
    {
        int failed = results.Count(item => item.Status != "Success");
        string status = failed == 0 ? "Completed" : results.Any(item => item.Status == "Success") ? "CompletedWithErrors" : "Failed";
        string summary = failed == 0 ? $"删除任务完成：{total} 项成功。" : $"删除任务完成：{results.Count - failed} 项成功，{failed} 项失败。";
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        string? failureMessage = results.FirstOrDefault(item => item.Status != "Success")?.Message;
        await ExecuteAsync(connection, "UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,ResultSummary=$summary,ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
            token, ("$status", status), ("$summary", summary), ("$error", failureMessage), ("$at", Now()), ("$id", taskId));
        var logTimer = Stopwatch.StartNew();
        await logs.WriteAsync(taskId, failed == 0 ? "Info" : "Warning", summary, token);
        metrics.TaskLogWriteMs += logTimer.ElapsedMilliseconds;
    }

    private async Task<long?> ClaimAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using var tx = connection.BeginTransaction(deferred: false);
        await using var claim = connection.CreateCommand(); claim.Transaction = tx;
        claim.CommandText = """
            UPDATE Tasks SET Status='Running',Stage='Running',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at
            WHERE Id=(SELECT MIN(Id) FROM Tasks WHERE TaskType IN ('DeleteMetadata','DeleteMedia','OrphanResourceScan','DeleteResources') AND Status='Pending')
            AND Status='Pending' RETURNING Id
            """;
        claim.Parameters.AddWithValueSafe("$at", Now());
        object? id = await claim.ExecuteScalarAsync(token);
        await tx.CommitAsync(token);
        return id is null || id is DBNull ? null : Convert.ToInt64(id);
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Pending',Stage='Pending',ErrorMessage='上次运行异常中断，已恢复到队列。',UpdatedAt=$at WHERE TaskType IN ('DeleteMetadata','DeleteMedia','OrphanResourceScan','DeleteResources') AND Status='Running'",
            token, ("$at", Now()));
    }

    private async Task EnsureRunnableAsync(long id, CancellationToken token)
    {
        while (true) {
            token.ThrowIfCancellationRequested();
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
            string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id", token, ("$id", id));
            if (status == "Cancelled") throw new OperationCanceledException(token);
            if (status != "Paused") return;
            await Task.Delay(250, token);
        }
    }

    private async Task<SafeDeleteTaskPayload> ReadPayloadAsync(long taskId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        string? json = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id", token, ("$id", taskId));
        return JsonSerializer.Deserialize<SafeDeleteTaskPayload>(json ?? "") ?? throw new InvalidDataException("删除任务缺少执行计划。");
    }

    private async Task<SafeDeleteTaskResult?> ReadPreviousResultAsync(long taskId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        string? json = await ScalarTextAsync(connection, "SELECT ResultJson FROM Tasks WHERE Id=$id", token, ("$id", taskId));
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<SafeDeleteTaskResult>(json);
    }

    private async Task<TaskMutationResult> UpdateCommandAsync(long id, string status, string stage, string message, bool cancel)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        TaskSnapshot snapshot = await ReadSnapshotAsync(connection, id);
        if (!IsDeleteTask(snapshot.Type)) throw new KeyNotFoundException("删除任务不存在。");
        if (status == "Pending" && snapshot.Status != "Paused") throw new InvalidOperationException("只有已暂停的删除任务可以继续；失败或取消请重试原任务。");
        if (snapshot.Status is "Completed" or "CompletedWithErrors" or "Failed" or "Cancelled") throw new InvalidOperationException("删除任务已结束，请查看结果或重试原任务。");
        await ExecuteAsync(connection, "UPDATE Tasks SET Status=$status,Stage=$stage,CancellationRequested=$cancel,ResultSummary=CASE WHEN $cancel=1 THEN $message ELSE ResultSummary END,CompletedAt=CASE WHEN $status='Cancelled' THEN $at ELSE CompletedAt END,UpdatedAt=$at WHERE Id=$id",
            CancellationToken.None, ("$status", status), ("$stage", stage), ("$cancel", cancel ? 1 : 0), ("$message", message), ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, status == "Cancelled" ? "Warning" : "Info", message);
        return new(id, status, message);
    }

    private async Task<TaskSnapshot> ReadSnapshotAsync(SqliteConnection connection, long id)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT TaskType,Status,TotalItems FROM Tasks WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new KeyNotFoundException("任务不存在。");
        return new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
    }

    private async Task<bool> IsDuplicateDeleteTaskAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(json_array_length(json_extract(PayloadJson,'$.DuplicateMerges')),0) FROM Tasks WHERE Id=$id AND TaskType='DeleteMedia'";
        command.Parameters.AddWithValueSafe("$id", id);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private static string NormalizeMode(string mode)
    {
        string value = (mode ?? "").Trim().ToLowerInvariant();
        if (!Modes.Contains(value)) throw new ArgumentException("删除模式必须是 metadata 或 media。");
        return value;
    }

    private static void VerifyToken(SafeDeletePreview preview, string token)
    {
        string expected = Token(preview.Mode, preview.DeleteDatabaseInfo, preview.Items);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token ?? "")))
            throw new UnauthorizedAccessException("确认令牌无效或影响范围已变化，请重新预览。");
    }

    private static string Token(string mode, bool deleteDatabaseInfo, IReadOnlyList<SafeDeleteMoviePreview> items)
    {
        string state = JsonSerializer.Serialize(new {
            mode,
            deleteDatabaseInfo,
            items = items.Select(item => new {
                item.MovieId,
                item.Code,
                files = item.Files.Select(file => new { file.Kind, Path = NormalizePathForKey(file.Path), file.Exists, file.Size, file.WillDelete, file.IdentityTicket })
            })
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lmm-safe-delete|" + state))).ToLowerInvariant();
    }

    private static bool IsDeleteTask(string type) => type is "DeleteMetadata" or "DeleteMedia" or "OrphanResourceScan" or "DeleteResources";
    private static string TaskLabel(string type) => type switch { "DeleteMedia"=>"删除影片任务", "OrphanResourceScan"=>"孤立资源扫描", "DeleteResources"=>"孤立资源清理", _=>"删除信息任务" };
    private static long SafeSize(string path, long fallback) { try { return new FileInfo(path).Length; } catch { return fallback; } }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static DateTimeOffset ParseTimestamp(string? value, DateTimeOffset fallback) => DateTimeOffset.TryParse(value, out DateTimeOffset parsed) ? parsed : fallback;

    private sealed class PreviewMetrics { public long FileCheckMs; public long MovieQueryMs; public long MediaFileQueryMs; }
    private sealed class DeletePerformanceMetrics
    {
        public long TaskCreateMs, QueueWaitMs, DatabaseBackupMs, DatabaseBackupBytes, FileCheckMs, RecycleBinMs;
        public long MediaFileQueryMs, DatabaseWriteMs, TaskProgressWriteMs, TaskLogWriteMs, ExecutionTotalMs;
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token = default)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters) =>
        await ExecuteAsync(connection, null, sql, token, parameters);

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters) =>
        await ScalarLongAsync(connection, sql, token, null, parameters);

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken token,
        SqliteTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        object? raw = await command.ExecuteScalarAsync(token);
        return raw is null or DBNull ? 0L : Convert.ToInt64(raw);
    }

    private static async Task EnsurePrimaryMediaFileExistsAsync(SqliteConnection connection, SqliteTransaction? transaction, long movieId, CancellationToken token)
    {
        long hasPrimary = await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND IsPrimary=1 AND COALESCE(ExistsState,'')<>'Missing'",
            token, transaction, ("$movie", movieId));
        if (hasPrimary > 0) return;

        long nextId;
        try {
            nextId = await ScalarLongAsync(connection,
                """
                SELECT COALESCE((
                    SELECT f.Id FROM MediaFiles f
                      LEFT JOIN Libraries l ON l.Id=f.LibraryId
                     WHERE f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                     ORDER BY CASE COALESCE(l.StorageType,'local') WHEN 'local' THEN 0 WHEN 'cloud_mount' THEN 1 ELSE 2 END,
                              COALESCE(f.CreatedAt,'') ASC, f.Id ASC LIMIT 1), 0)
                """,
                token, transaction, ("$movie", movieId));
        } catch (SqliteException) {
            nextId = await ScalarLongAsync(connection,
                "SELECT COALESCE((SELECT Id FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND COALESCE(ExistsState,'')<>'Missing' ORDER BY COALESCE(CreatedAt,'') ASC, Id ASC LIMIT 1), 0)",
                token, transaction, ("$movie", movieId));
        }
        if (nextId == 0) {
            nextId = await ScalarLongAsync(connection,
                "SELECT COALESCE((SELECT Id FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' ORDER BY COALESCE(CreatedAt,'') ASC, Id ASC LIMIT 1), 0)",
                token, transaction, ("$movie", movieId));
        }
        if (nextId > 0) {
            await ExecuteAsync(connection, transaction,
                "UPDATE MediaFiles SET IsPrimary=CASE WHEN Id=$id THEN 1 ELSE 0 END, UpdatedAt=$at WHERE MovieId=$movie AND MediaType='Video'",
                token, ("$id", nextId), ("$at", Now()), ("$movie", movieId));
        }
    }

    private static async Task<long?> RecordSingleFileDeleteAuditAsync(SqliteConnection connection, SqliteTransaction? transaction, long movieId, IEnumerable<string> paths, CancellationToken token)
    {
        if (!await SqlitePriority.TableExistsAsync(connection, "OperationAudit", token, transaction)) return null;
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES('DeleteMediaFile','Movies',$movie,$before,NULL,$at); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValueSafe("$movie", movieId);
        cmd.Parameters.AddWithValueSafe("$before", JsonSerializer.Serialize(new { Files = paths.ToArray() }));
        cmd.Parameters.AddWithValueSafe("$at", Now());
        object? raw = await cmd.ExecuteScalarAsync(token);
        return raw is null or DBNull ? null : Convert.ToInt64(raw);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync(token))?.ToString();
    }

    private sealed record TaskSnapshot(string Type, string Status, long TotalItems);
}
