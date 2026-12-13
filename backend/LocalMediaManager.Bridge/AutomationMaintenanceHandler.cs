using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>Adapters for the backup and cleanup plans. Cleanup removes only safe,
/// expired task history, 30-day application logs, generated reports, and stale temp artifacts.</summary>
public sealed class AutomationMaintenanceHandler
{
    public const int FixedLogRetentionDays = 30;
    private const int TaskCleanupBatchSize = 250;
    private readonly DataSafetyService safety;
    private readonly string databasePath;
    private readonly AutomationCleanupStatusStore? cleanupStatus;
    private readonly string? reportsRoot;
    private readonly LogMaintenanceService? logMaintenance;
    private readonly MediaStoragePathResolver? pathResolver;
    private readonly RuntimeLogService? runtimeLogs;

    public AutomationMaintenanceHandler(DataSafetyService safety, string databasePath,
        AutomationCleanupStatusStore? cleanupStatus = null, string? reportsRoot = null,
        LogMaintenanceService? logMaintenance = null, MediaStoragePathResolver? pathResolver = null,
        RuntimeLogService? runtimeLogs = null)
    {
        this.safety = safety;
        this.databasePath = databasePath;
        this.cleanupStatus = cleanupStatus;
        this.reportsRoot = reportsRoot;
        this.logMaintenance = logMaintenance;
        this.pathResolver = pathResolver;
        this.runtimeLogs = runtimeLogs;
    }

    public async Task<long?> BackupAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token)
    {
        Validate(plan, schedule, "database_backup", "DatabaseBackup");
        await safety.CreateBackupAsync(new BackupCreateCommand(IncludeConfig: true, IncludeGeneratedCache: false, Kind: "automatic"), token);
        return null;
    }

    public async Task<long?> CleanupAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token)
    {
        Validate(plan, schedule, "cleanup", "Cleanup");
        var errors = new List<string>();
        (int Completed, int Failed)? taskCounts = null;
        try
        {
            taskCounts = await CleanupTaskHistoryAsync(token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            string reason = $"任务历史清理失败：{error.Message}";
            errors.Add(reason);
            if (cleanupStatus is not null)
            {
                await cleanupStatus.RecordAsync("completed_tasks", null, null, reason, token);
                await cleanupStatus.RecordAsync("failed_tasks", null, null, reason, token);
            }
        }
        if (taskCounts is { } counts && cleanupStatus is not null)
        {
            await cleanupStatus.RecordAsync("completed_tasks", counts.Completed, counts.Completed, null, token);
            await cleanupStatus.RecordAsync("failed_tasks", counts.Failed, counts.Failed, null, token);
        }

        if (logMaintenance is not null || runtimeLogs is not null)
        {
            try
            {
                int checkedLogs = 0;
                int deletedLogs = 0;
                string? reason = null;
                if (logMaintenance is not null)
                {
                    LogCleanupPreviewDto preview = logMaintenance.Preview(FixedLogRetentionDays, includeAllHistory: false);
                    LogCleanupResult logResult = preview.DeletableCount > 0
                        ? logMaintenance.Cleanup(new(FixedLogRetentionDays, false, preview.ConfirmationToken))
                        : new(0, 0, 0, [], "没有到期的历史日志文件。");
                    checkedLogs += preview.FileCount;
                    deletedLogs += logResult.DeletedFiles;
                    if (logResult.FailedFiles > 0)
                        reason = $"{logResult.FailedFiles} 个日志文件清理失败：{string.Join("；", logResult.Failures.Take(3))}";
                }
                if (runtimeLogs is not null)
                {
                    RuntimeLogCleanupResultDto rtCleanup = runtimeLogs.CleanupExpiredArtifacts(FixedLogRetentionDays, exportRetentionHours: 24);
                    checkedLogs += rtCleanup.DeletedFiles;
                    deletedLogs += rtCleanup.DeletedFiles;
                }
                if (cleanupStatus is not null)
                    await cleanupStatus.RecordAsync("app_logs", checkedLogs, deletedLogs, reason, token);
                if (reason is not null) errors.Add(reason);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                string reason = $"历史日志清理失败：{error.Message}";
                errors.Add(reason);
                if (cleanupStatus is not null)
                    await cleanupStatus.RecordAsync("app_logs", null, null, reason, token);
            }
        }

        if (reportsRoot is not null)
        {
            MetadataCompletionReportCleanup? result = null;
            try
            {
                result = MetadataCompletionReportRetention.CleanupExpired(reportsRoot);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                string reason = $"补全报告清理失败：{error.Message}";
                errors.Add(reason);
                if (cleanupStatus is not null)
                    await cleanupStatus.RecordAsync("metadata_reports", null, null, reason, token);
            }
            if (result is not null)
            {
                string? reason = result.FailedFiles > 0
                    ? $"{result.FailedFiles} 个文件清理失败：{string.Join("；", result.FailureReasons.Take(3))}" : null;
                if (cleanupStatus is not null)
                    await cleanupStatus.RecordAsync("metadata_reports", result.CheckedFiles, result.DeletedFiles, reason, token);
                if (reason is not null) errors.Add(reason);
            }
        }

        try
        {
            (int checkedTemp, int deletedTemp) = await CleanupResidualTempAndMaintainDbAsync(token);
            if (cleanupStatus is not null)
                await cleanupStatus.RecordAsync("temp_maintenance", checkedTemp, deletedTemp, null, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            string reason = $"临时文件与数据库整理失败：{error.Message}";
            errors.Add(reason);
            if (cleanupStatus is not null)
                await cleanupStatus.RecordAsync("temp_maintenance", null, null, reason, token);
        }

        if (errors.Count > 0) throw new InvalidOperationException(string.Join("；", errors));
        return null;
    }

    private async Task<(int Completed, int Failed)> CleanupTaskHistoryAsync(CancellationToken token)
    {
        int totalCompleted = 0;
        int totalFailed = 0;
        string now = DateTimeOffset.UtcNow.ToString("O");

        // Drain ALL expired task rows without an artificial 250/day cap, while using short
        // micro-transactions and yielding between chunks so foreground UI never stalls.
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await SqlitePriority.WaitForBackgroundTurnAsync(token);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
            }.ToString());
            await connection.OpenAsync(token);
            await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadWrite, token);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(token);

            const string select = """
                CREATE TEMP TABLE EligibleMaintenanceTaskIds AS
                SELECT Id FROM Tasks WHERE
                    ((Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult')
                        AND julianday(COALESCE(CompletedAt,CreatedAt)) < julianday($now,'-24 hours')) OR
                     (Status IN ('Failed','Blocked','Cancelled')
                        AND julianday(COALESCE(CompletedAt,CreatedAt)) < julianday($now,'-48 hours')))
                    AND NOT EXISTS (SELECT 1 FROM DeleteProtections p WHERE p.TaskId=Tasks.Id)
                    AND NOT EXISTS (SELECT 1 FROM FileOperationJournal j WHERE j.TaskId=Tasks.Id
                        AND (j.Status IN ('Moved','RecoveryRequired','Failed')
                             OR (j.Status='Planned' AND NOT (Tasks.TaskType='Organizer' AND Tasks.Status='NoResult'))))
                ORDER BY Id LIMIT $batchSize;
                """;
            const string delete = """
                DELETE FROM FileOperationJournal
                 WHERE Status='Planned'
                   AND TaskId IN (SELECT Id FROM EligibleMaintenanceTaskIds WHERE Id IN (SELECT Id FROM Tasks WHERE TaskType='Organizer' AND Status='NoResult'));
                UPDATE OrphanResourceScan SET LastTaskId=NULL
                    WHERE LastTaskId IN (SELECT Id FROM EligibleMaintenanceTaskIds);
                DELETE FROM TaskLogs WHERE TaskId IN (SELECT Id FROM EligibleMaintenanceTaskIds);
                DELETE FROM Tasks WHERE Id IN (SELECT Id FROM EligibleMaintenanceTaskIds);
                DROP TABLE EligibleMaintenanceTaskIds;
                """;
            await using var selectCommand = connection.CreateCommand();
            selectCommand.Transaction = tx;
            selectCommand.CommandText = select;
            selectCommand.Parameters.AddWithValueSafe("$now", now);
            selectCommand.Parameters.AddWithValueSafe("$batchSize", TaskCleanupBatchSize);
            await selectCommand.ExecuteNonQueryAsync(token);

            int batchCompleted = 0, batchFailed = 0;
            await using (var counts = connection.CreateCommand())
            {
                counts.Transaction = tx;
                counts.CommandText = """
                    SELECT CASE WHEN t.Status IN ('Failed','Blocked','Cancelled') THEN 'failed' ELSE 'completed' END,
                        COUNT(*) FROM Tasks t JOIN EligibleMaintenanceTaskIds e ON e.Id=t.Id GROUP BY 1
                    """;
                await using var reader = await counts.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    if (reader.GetString(0) == "failed") batchFailed = reader.GetInt32(1);
                    else batchCompleted = reader.GetInt32(1);
                }
            }

            bool hasAutomationRuns = false;
            await using (var tblCheck = connection.CreateCommand())
            {
                tblCheck.Transaction = tx;
                tblCheck.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationPlanRuns' LIMIT 1";
                hasAutomationRuns = await tblCheck.ExecuteScalarAsync(token) is not null;
            }
            if (hasAutomationRuns)
            {
                await using var syncRuns = connection.CreateCommand();
                syncRuns.Transaction = tx;
                syncRuns.CommandText = """
                    UPDATE AutomationPlanRuns
                       SET FinishedAt = (SELECT t.CompletedAt FROM Tasks t WHERE t.Id = AutomationPlanRuns.TaskId),
                           UpdatedAt = $now
                     WHERE TaskId IN (SELECT Id FROM EligibleMaintenanceTaskIds)
                       AND EXISTS (
                           SELECT 1 FROM Tasks t
                            WHERE t.Id = AutomationPlanRuns.TaskId
                              AND t.CompletedAt IS NOT NULL
                              AND (AutomationPlanRuns.FinishedAt IS NULL OR julianday(t.CompletedAt) > julianday(AutomationPlanRuns.FinishedAt))
                       )
                    """;
                syncRuns.Parameters.AddWithValueSafe("$now", now);
                await syncRuns.ExecuteNonQueryAsync(token);
            }

            await using var deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = tx;
            deleteCommand.CommandText = delete;
            await deleteCommand.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);

            int batchTotal = batchCompleted + batchFailed;
            totalCompleted += batchCompleted;
            totalFailed += batchFailed;
            if (batchTotal < TaskCleanupBatchSize) break;
        }
        return (totalCompleted, totalFailed);
    }

    private async Task<(int Checked, int Deleted)> CleanupResidualTempAndMaintainDbAsync(CancellationToken token)
    {
        int checkedCount = 0;
        int deletedCount = 0;
        DateTime cutoffUtc = DateTime.UtcNow.AddHours(-24);

        try
        {
            int abandonedUploads = ImageUploadStaging.CleanupAbandonedUploads();
            checkedCount += abandonedUploads;
            deletedCount += abandonedUploads;
        }
        catch { /* best-effort */ }

        // Clean residual .lmm-temp/<guid> folders left behind by interrupted image downloads.
        if (pathResolver is not null)
        {
            try
            {
                MediaStorageSettingsDto storage = await pathResolver.GetSettingsAsync(token);
                string lmmTemp = Path.Combine(storage.RootPath, ".lmm-temp");
                (int c, int d) = CleanupOldTempDirectories(lmmTemp, "*", cutoffUtc);
                checkedCount += c;
                deletedCount += d;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { /* best-effort */ }
        }

        // Clean residual lmm-shots-* directories left behind by interrupted screenshot jobs.
        try
        {
            (int c, int d) = CleanupOldTempDirectories(Path.GetTempPath(), "lmm-shots-*", cutoffUtc);
            checkedCount += c;
            deletedCount += d;
        }
        catch { /* best-effort */ }

        // Prune AutomationPlanRuns older than 90 days (always keep latest 500 runs).
        try
        {
            await SqlitePriority.WaitForBackgroundTurnAsync(token);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
            }.ToString());
            await connection.OpenAsync(token);
            await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadWrite, token);
            await using var prune = connection.CreateCommand();
            prune.CommandText = """
                DELETE FROM AutomationPlanRuns
                 WHERE julianday(CreatedAt) < julianday($now, '-90 days')
                   AND Id NOT IN (SELECT Id FROM AutomationPlanRuns ORDER BY Id DESC LIMIT 500)
                """;
            prune.Parameters.AddWithValueSafe("$now", DateTimeOffset.UtcNow.ToString("O"));
            int prunedRuns = await prune.ExecuteNonQueryAsync(token);
            checkedCount += prunedRuns;
            deletedCount += prunedRuns;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { /* table may not exist in older fixtures */ }

        // Run low-priority PRAGMA optimize + passive WAL checkpoint after batch deletions.
        await SqlitePriority.WaitForBackgroundTurnAsync(token);
        await SqlitePriority.TryOptimizeAndCheckpointAsync(databasePath, token);
        return (checkedCount, deletedCount);
    }

    private static (int Checked, int Deleted) CleanupOldTempDirectories(string parentDir, string pattern, DateTime cutoffUtc)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir)) return (0, 0);
        if ((File.GetAttributes(parentDir) & FileAttributes.ReparsePoint) != 0) return (0, 0);
        int checkedCount = 0;
        int deletedCount = 0;
        foreach (string dir in Directory.EnumerateDirectories(parentDir, pattern, SearchOption.TopDirectoryOnly))
        {
            checkedCount++;
            try
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LastWriteTimeUtc >= cutoffUtc)
                    continue;
                info.Delete(recursive: true);
                deletedCount++;
            }
            catch { /* active or locked temp folder; skip safely */ }
        }
        return (checkedCount, deletedCount);
    }

    private static void Validate(AutomationPlan plan, AutomationSchedule schedule, string key, string type)
    { if (!plan.PlanKey.Equals(key, StringComparison.OrdinalIgnoreCase) || !schedule.TaskType.Equals(type, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("自动化维护处理器绑定错误。"); }
}
