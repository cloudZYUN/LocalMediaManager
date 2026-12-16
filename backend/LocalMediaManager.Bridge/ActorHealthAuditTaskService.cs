using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record ActorHealthAuditSummaryDto(
    long? TaskId,
    string CheckedAt,
    int HighConfidenceDuplicateGroups,
    int PollutedProfileCount,
    int MislinkedMovieCount,
    int MisclassifiedCustomCount,
    int SafeEmptyWasteCount,
    int TotalActionableCount,
    string Summary);

public sealed record ActorMaintenanceTaskRecordCommand(
    string Summary,
    int ProcessedCount = 0,
    int? HighConfidenceDuplicateGroups = null,
    int? PollutedProfileCount = null,
    int? MislinkedMovieCount = null,
    int? MisclassifiedCustomCount = null,
    int? SafeEmptyWasteCount = null);

/// <summary>
/// Read-only actor health checkup service wired into Automation Plans (daily 01:32, enabled by default)
/// and Task Center. Never mutates or deletes actor data automatically; only reports actionable counts
/// and records an auditable task entry so users can review and confirm fixes manually.
/// </summary>
public sealed class ActorHealthAuditTaskService(
    string databasePath,
    ActorCatalogService actorCatalog,
    TaskLogService taskLogs,
    string bridgeBaseUrl)
{
    public const string TaskTypeName = "ActorHealthAudit";
    public const string ManualFixTaskTypeName = "ActorMaintenanceFix";
    private const string LatestSettingKey = "actors.healthAudit.latest";

    private readonly SemaphoreSlim runGate = new(1, 1);

    public async Task<long?> ExecuteScheduledAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token)
    {
        if (!plan.PlanKey.Equals(AutomationSchedulerCore.ActorHealthAuditPlanKey, StringComparison.OrdinalIgnoreCase)
            || !schedule.TaskType.Equals(TaskTypeName, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException("演员健康体检处理器绑定错误。");
        }
        ActorHealthAuditSummaryDto result = await RunAuditAsync("Scheduled", token);
        return result.TaskId;
    }

    public async Task<ActorHealthAuditSummaryDto> RunAuditAsync(string trigger = "Manual", CancellationToken token = default)
    {
        await runGate.WaitAsync(token);
        try {
            long taskId = await CreateTaskAsync(TaskTypeName, trigger, 5, token);
            try {
                await taskLogs.WriteAsync(taskId, "Info", $"开始执行演员健康只读体检（触发方式：{(trigger == "Scheduled" ? "定时计划" : "手动检查")}）。", token);

                var duplicates = await actorCatalog.ReadDuplicateGroupsAsync(bridgeBaseUrl);
                int highDupCount = duplicates.Count(g => g.HighConfidence);
                await UpdateProgressAsync(taskId, 1, 5, "检查异常串并资料", token);

                var pollution = await actorCatalog.PreviewProfilePollutionAsync(token);
                int pollutedCount = pollution.TotalAffected;
                await UpdateProgressAsync(taskId, 2, 5, "检查跨库误关联影片", token);

                var mislinked = await actorCatalog.PreviewMislinkedActorMoviesAsync(token);
                int mislinkedCount = mislinked.TotalAffected;
                await UpdateProgressAsync(taskId, 3, 5, "检查误入自定义的演员", token);

                var misclassified = await actorCatalog.PreviewMisclassifiedCustomActorsAsync(bridgeBaseUrl, token);
                int misclassifiedCount = misclassified.TotalAffected;
                await UpdateProgressAsync(taskId, 4, 5, "检查空演员与异常废卡", token);

                var safeEmpty = await actorCatalog.PreviewEmptyActorsCleanAsync(
                    false,
                    false,
                    token,
                    includeFavorites: false,
                    includeMaleActors: false,
                    includeDirtyNames: true,
                    includeAmateurNames: true,
                    includeShortKanaBuckets: false);
                int wasteCount = safeEmpty.EligibleCount;

                int totalActionable = highDupCount + pollutedCount + mislinkedCount + misclassifiedCount + wasteCount;
                string summary = BuildSummary(highDupCount, pollutedCount, mislinkedCount, misclassifiedCount, wasteCount, totalActionable);
                string checkedAt = DateTimeOffset.UtcNow.ToString("O");

                await taskLogs.WriteAsync(taskId, "Info",
                    $"体检明细：高置信重复 {highDupCount} 组、异常串并/乱码 {pollutedCount} 位、欧美跨库误关联 {mislinkedCount} 条、误入自定义 {misclassifiedCount} 位、安全可清废卡 {wasteCount} 位。",
                    token);
                await taskLogs.WriteAsync(taskId, "Info", summary, token);

                await CompleteTaskAsync(taskId, "Completed", 5, 5, summary, null, token);

                var snapshot = new ActorHealthAuditSummaryDto(
                    taskId, checkedAt, highDupCount, pollutedCount, mislinkedCount, misclassifiedCount, wasteCount, totalActionable, summary);
                await PersistLatestAsync(snapshot, token);
                return snapshot;
            } catch (Exception error) when (error is not OperationCanceledException) {
                await taskLogs.WriteAsync(taskId, "Error", $"演员健康体检失败：{error.Message}", CancellationToken.None);
                await CompleteTaskAsync(taskId, "Failed", 0, 5, null, error.Message, CancellationToken.None);
                throw;
            }
        } finally {
            runGate.Release();
        }
    }

    public async Task<ActorHealthAuditSummaryDto?> ReadLatestAsync(CancellationToken token = default)
    {
        if (!File.Exists(databasePath)) return null;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings", token)) return null;
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key LIMIT 1";
        cmd.Parameters.AddWithValueSafe("$key", LatestSettingKey);
        string? raw = Convert.ToString(await cmd.ExecuteScalarAsync(token));
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try {
            return JsonSerializer.Deserialize<ActorHealthAuditSummaryDto>(raw);
        } catch (JsonException) {
            return null;
        }
    }

    public async Task<long> RecordManualFixAsync(ActorMaintenanceTaskRecordCommand command, CancellationToken token = default)
    {
        string summary = string.IsNullOrWhiteSpace(command.Summary) ? "已完成演员整理与修复。" : command.Summary.Trim();
        int count = Math.Max(1, command.ProcessedCount);
        long taskId = await CreateTaskAsync(ManualFixTaskTypeName, "Manual", count, token);
        await taskLogs.WriteAsync(taskId, "Info", summary, token);
        await CompleteTaskAsync(taskId, "Completed", count, count, summary, null, token);

        if (command.HighConfidenceDuplicateGroups is int dup
            && command.PollutedProfileCount is int pol
            && command.MislinkedMovieCount is int mislink
            && command.MisclassifiedCustomCount is int misclass
            && command.SafeEmptyWasteCount is int waste) {
            int total = dup + pol + mislink + misclass + waste;
            var refreshed = new ActorHealthAuditSummaryDto(
                taskId, DateTimeOffset.UtcNow.ToString("O"),
                dup, pol, mislink, misclass, waste, total,
                BuildSummary(dup, pol, mislink, misclass, waste, total));
            await PersistLatestAsync(refreshed, token);
        }
        return taskId;
    }

    private static string BuildSummary(int highDup, int polluted, int mislinked, int misclassified, int waste, int total)
    {
        if (total == 0) return "只读体检完成：全部 5 项确定性检查均正常，无需处理。";
        var parts = new List<string>(5);
        if (highDup > 0) parts.Add($"高置信重复 {highDup} 组");
        if (polluted > 0) parts.Add($"异常串并/乱码 {polluted} 位");
        if (mislinked > 0) parts.Add($"欧美跨库误关联 {mislinked} 条");
        if (misclassified > 0) parts.Add($"误入自定义 {misclassified} 位");
        if (waste > 0) parts.Add($"安全可清废卡 {waste} 位");
        return $"只读体检发现 {total} 项确定性待处理（{string.Join("、", parts)}），请前往演员页「整理与修复」预览确认。";
    }

    private async Task<long> CreateTaskAsync(string taskType, string trigger, int totalItems, CancellationToken token)
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        string payload = JsonSerializer.Serialize(new { trigger });
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,StartedAt,CreatedAt,UpdatedAt)
            VALUES($type,'Running','检查中',0,$total,0,$payload,$at,$at,$at);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValueSafe("$type", taskType);
        cmd.Parameters.AddWithValueSafe("$total", totalItems);
        cmd.Parameters.AddWithValueSafe("$payload", payload);
        cmd.Parameters.AddWithValueSafe("$at", now);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }

    private async Task UpdateProgressAsync(long taskId, int completed, int total, string stage, CancellationToken token)
    {
        double progress = total > 0 ? Math.Min(99, completed * 100.0 / total) : 0;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Tasks SET Stage=$stage,CompletedItems=$done,Progress=$progress,UpdatedAt=$at WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$stage", stage);
        cmd.Parameters.AddWithValueSafe("$done", completed);
        cmd.Parameters.AddWithValueSafe("$progress", progress);
        cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValueSafe("$id", taskId);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task CompleteTaskAsync(long taskId, string status, int completed, int total, string? summary, string? errorMessage, CancellationToken token)
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Tasks
               SET Status=$status, Stage=$stage, Progress=$progress, CompletedItems=$done, TotalItems=$total,
                   ResultSummary=$summary, ErrorMessage=$error, CompletedAt=$at, UpdatedAt=$at
             WHERE Id=$id
            """;
        cmd.Parameters.AddWithValueSafe("$status", status);
        cmd.Parameters.AddWithValueSafe("$stage", status == "Completed" ? "Completed" : "Failed");
        cmd.Parameters.AddWithValueSafe("$progress", status == "Completed" ? 100 : 0);
        cmd.Parameters.AddWithValueSafe("$done", completed);
        cmd.Parameters.AddWithValueSafe("$total", total);
        cmd.Parameters.AddWithValueSafe("$summary", (object?)summary ?? DBNull.Value);
        cmd.Parameters.AddWithValueSafe("$error", (object?)errorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValueSafe("$at", now);
        cmd.Parameters.AddWithValueSafe("$id", taskId);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task PersistLatestAsync(ActorHealthAuditSummaryDto snapshot, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        if (!await SqlitePriority.TableExistsAsync(connection, "AppSettings", token)) return;
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$value,'json',$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,ValueType='json',UpdatedAt=excluded.UpdatedAt
            """;
        cmd.Parameters.AddWithValueSafe("$key", LatestSettingKey);
        cmd.Parameters.AddWithValueSafe("$value", JsonSerializer.Serialize(snapshot));
        cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, mode, token);
        return connection;
    }
}
