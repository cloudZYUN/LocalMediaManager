using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record HealthCheckResultDto(string Key, string Label, string Status, long Total, long Affected, DateTimeOffset GeneratedAtUtc, string? Error = null);
public sealed record HealthCheckSnapshotDto(long Id, DateTimeOffset StartedAtUtc, DateTimeOffset? FinishedAtUtc, bool IsFull, string Status, string? CurrentCheck, int CompletedChecks, int TotalChecks, IReadOnlyList<HealthCheckResultDto> Results, string? ErrorMessage, long? TaskId = null);
public sealed record HealthCheckRunCommand(bool Full = true);

/// <summary>Runs the read-only health checks serially and stores the latest durable snapshot.</summary>
public sealed class HealthCheckService
{
    private static readonly string[] Keys = ["missing-files", "orphan-resources", "duplicate-movies", "metadata", "images", "image-nfo-links", "movie-files", "nfo-content", "database-links", "file-paths", "preview-resources", "technical-info", "tasks"];
    private static readonly HashSet<string> IncrementalKeys = ["database-links", "file-paths", "tasks"];
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string databasePath;
    public HealthCheckService(string databasePath) => this.databasePath = databasePath;

    public async Task<HealthCheckSnapshotDto?> ReadLatestAsync(CancellationToken token = default)
    {
        if (!File.Exists(databasePath)) return null;
        await using SqliteConnection c = await OpenReadOnlyAsync(token);
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = "SELECT Id,StartedAt,FinishedAt,IsFull,Status,CurrentCheck,CompletedChecks,TotalChecks,ResultsJson,ErrorMessage FROM HealthCheckSnapshots ORDER BY Id DESC LIMIT 1";
        await using SqliteDataReader r = await q.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? Read(r) : null;
    }

    public async Task<HealthCheckSnapshotDto> RunAsync(bool full, CancellationToken token = default)
    {
        if (!await Gate.WaitAsync(0, token)) throw new InvalidOperationException("媒体库健康检查正在执行，请稍后查看当前进度。");
        try
        {
            DateTimeOffset started = DateTimeOffset.UtcNow;
            long id = await StartSnapshotAsync(started, full, token);
            long? taskId = await TryCreateHealthTaskAsync(full, token);
            var results = new List<HealthCheckResultDto>();
            SmartOrganizationReportDto? organization = null;
            try
            {
                for (int index = 0; index < Keys.Length; index++)
                {
                    string key = Keys[index];
                    if (!full && !IncrementalKeys.Contains(key))
                    {
                        results.Add(new(key, LabelFor(key), "Skipped", 0, 0, DateTimeOffset.UtcNow,
                            "增量模式只执行数据库关联、路径和任务状态检查；该项目需要全量扫描才能安全判断。"));
                        continue;
                    }
                    await UpdateProgressAsync(id, key, index, results, token);
                    await TryUpdateHealthTaskAsync(taskId, index, key, token);
                    if (key is "missing-files" or "duplicate-movies" or "metadata" or "images" or "tasks")
                        organization ??= await SmartOrganizationReader.ReadAsync(databasePath, null, 500, token, true);
                    HealthCheckResultDto result = await RunOneAsync(key, full, token, organization);
                    results.Add(result);
                    await UpdateProgressAsync(id, index + 1 == Keys.Length ? null : Keys[index + 1], index + 1, results, token);
                    await TryUpdateHealthTaskAsync(taskId, index + 1, index + 1 == Keys.Length ? null : Keys[index + 1], token);
                }
                await FinishAsync(id, "Completed", DateTimeOffset.UtcNow, results, null, token);
                long affectedSum = results.Sum(r => r.Affected);
                await TryFinalizeHealthTaskAsync(taskId, "Completed", results.Count, $"数据问题检查完成：共检测 {results.Count} 项，发现 {affectedSum} 个待关注项。", null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await FinishAsync(id, "Cancelled", DateTimeOffset.UtcNow, results, "健康检查已取消。", CancellationToken.None);
                await TryFinalizeHealthTaskAsync(taskId, "Cancelled", results.Count, "数据问题检查已取消。", "健康检查已取消。");
                throw;
            }
            catch (Exception error)
            {
                await FinishAsync(id, "Failed", DateTimeOffset.UtcNow, results, error.Message, CancellationToken.None);
                await TryFinalizeHealthTaskAsync(taskId, "Failed", results.Count, error.Message, error.Message);
                throw;
            }
            HealthCheckSnapshotDto snapshot = (await ReadByIdAsync(id, token))!;
            return snapshot with { TaskId = taskId };
        }
        finally { Gate.Release(); }
    }

    public Task<long?> ExecuteScheduledAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token)
    {
        if (!plan.PlanKey.Equals(AutomationSchedulerCore.HealthCheckPlanKey, StringComparison.OrdinalIgnoreCase) || !schedule.TaskType.Equals("HealthCheck", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("健康检查处理器绑定错误。");
        bool full = schedule.ScheduleKey.Equals("full", StringComparison.OrdinalIgnoreCase) || schedule.PayloadJson.Contains("full", StringComparison.OrdinalIgnoreCase);
        return RunScheduledAsync(full, token);
    }

    private async Task<long?> RunScheduledAsync(bool full, CancellationToken token) { await RunAsync(full, token); return null; }

    private async Task<HealthCheckResultDto> RunOneAsync(string key, bool full, CancellationToken token, SmartOrganizationReportDto? organization)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (key is "missing-files" or "duplicate-movies" or "metadata" or "images" or "tasks")
        {
            SmartOrganizationReportDto report = organization ?? await SmartOrganizationReader.ReadAsync(databasePath, null, 500, token, true);
            string category = key switch { "missing-files" => "missing-media", "duplicate-movies" => "duplicates", _ => key };
            SmartOrganizationCategoryDto item = report.Categories.First(x => x.Key == category);
            return new(key, item.Label, "Completed", item.Count, item.Count, now);
        }
        if (key == "orphan-resources")
        {
            AutomationCheckReport report = await new CustomAutomationPlanService(databasePath).RunCheckAsync(AutomationCheckKind.OrphanResources, limit: 500, token: token);
            return new(key, "孤立资源", "Completed", report.Total, report.Affected, now);
        }
        (long total, long affected, string label) = await SqlCheckAsync(key, token);
        return new(key, label, "Completed", total, affected, now);
    }

    private async Task<(long total, long affected, string label)> SqlCheckAsync(string key, CancellationToken token)
    {
        await using SqliteConnection c = await OpenReadOnlyAsync(token);
        bool hasFolderColumn = await ColumnExistsAsync(c, "Libraries", "IsFolder", token);
        string standardMovie = MetadataHealthDefinition.StandardMovie("m", hasFolderColumn);
        string activeMovie = MetadataHealthDefinition.ActiveMovie("m");
        string label = key switch { "image-nfo-links" => "图片与 NFO 关联", "movie-files" => "影片文件异常", "nfo-content" => "NFO 内容异常", "database-links" => "数据库关联异常", "file-paths" => "文件路径异常", "preview-resources" => "预览资源异常", "technical-info" => "媒体技术信息异常", _ => "检查" };
        string totalSql = key switch
        {
            "database-links" or "movie-files" or "file-paths" or "technical-info" => "SELECT COUNT(*) FROM MediaFiles",
            "nfo-content" => $"SELECT COUNT(*) FROM Movies m WHERE {standardMovie}",
            "preview-resources" => $"SELECT COUNT(*) FROM Movies m WHERE {activeMovie}",
            _ => "SELECT COUNT(*) FROM Movies"
        };
        string affectedSql = key switch
        {
            "image-nfo-links" => "SELECT COUNT(*) FROM Images i LEFT JOIN Movies m ON m.Id=i.MovieId WHERE m.Id IS NULL OR NULLIF(TRIM(COALESCE(i.FilePath,'')),'') IS NULL",
            "movie-files" => "SELECT COUNT(*) FROM MediaFiles f LEFT JOIN Movies m ON m.Id=f.MovieId WHERE m.Id IS NULL OR NULLIF(TRIM(COALESCE(f.FilePath,'')),'') IS NULL OR f.ExistsState='Error'",
            "nfo-content" => $"SELECT COUNT(*) FROM Movies m WHERE {standardMovie} AND NULLIF(TRIM(COALESCE(m.NfoPath,'')),'') IS NOT NULL AND COALESCE(m.IsScraped,0)=0",
            "database-links" => "SELECT COUNT(*) FROM MediaFiles f LEFT JOIN Movies m ON m.Id=f.MovieId WHERE m.Id IS NULL",
            "file-paths" => "SELECT COUNT(*) FROM MediaFiles WHERE NULLIF(TRIM(COALESCE(FilePath,'')),'') IS NULL OR NULLIF(TRIM(COALESCE(NormalizedPath,'')),'') IS NULL",
            "preview-resources" => $"SELECT COUNT(*) FROM Movies m WHERE {activeMovie} AND NOT EXISTS (SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND i.ImageType IN ('Preview','Screenshot'))",
            "technical-info" => "SELECT COUNT(*) FROM MediaFiles WHERE COALESCE(ExistsState,'')<>'Missing' AND (COALESCE(DurationSeconds,0)<=0 OR COALESCE(FileSize,0)<=0)",
            _ => "SELECT 0"
        };
        long total = await ScalarAsync(c, totalSql, token);
        long affected = await ScalarAsync(c, affectedSql, token);
        return (total, affected, label);
    }

    private static Task<bool> ColumnExistsAsync(SqliteConnection c, string table, string column, CancellationToken token) =>
        SqlitePriority.ColumnExistsAsync(c, table, column, token);

    private async Task<long> StartSnapshotAsync(DateTimeOffset started, bool full, CancellationToken token)
    {
        await using SqliteConnection c = await OpenAsync(token); await using SqliteCommand q = c.CreateCommand();
        q.CommandText = "INSERT INTO HealthCheckSnapshots(StartedAt,IsFull,Status,TotalChecks) VALUES($started,$full,'Running',$total); SELECT last_insert_rowid();";
        q.Parameters.AddWithValueSafe("$started", started.ToString("O")); q.Parameters.AddWithValueSafe("$full", full ? 1 : 0); q.Parameters.AddWithValueSafe("$total", Keys.Length);
        return Convert.ToInt64(await q.ExecuteScalarAsync(token));
    }
    private async Task UpdateProgressAsync(long id, string? current, int completed, IReadOnlyList<HealthCheckResultDto> results, CancellationToken token)
    { await using SqliteConnection c=await OpenAsync(token); await using SqliteCommand q=c.CreateCommand(); q.CommandText="UPDATE HealthCheckSnapshots SET CurrentCheck=$current,CompletedChecks=$completed,ResultsJson=$results WHERE Id=$id"; q.Parameters.AddWithValueSafe("$current",(object?)current??DBNull.Value); q.Parameters.AddWithValueSafe("$completed",completed); q.Parameters.AddWithValueSafe("$results",JsonSerializer.Serialize(results)); q.Parameters.AddWithValueSafe("$id",id); await q.ExecuteNonQueryAsync(token); }
    private async Task FinishAsync(long id,string status,DateTimeOffset finished,IReadOnlyList<HealthCheckResultDto> results,string? error,CancellationToken token)
    { await using SqliteConnection c=await OpenAsync(token); await using SqliteCommand q=c.CreateCommand(); q.CommandText="UPDATE HealthCheckSnapshots SET FinishedAt=$finished,Status=$status,CurrentCheck=NULL,CompletedChecks=$completed,ResultsJson=$results,ErrorMessage=$error WHERE Id=$id"; q.Parameters.AddWithValueSafe("$finished",finished.ToString("O")); q.Parameters.AddWithValueSafe("$status",status); q.Parameters.AddWithValueSafe("$completed",results.Count); q.Parameters.AddWithValueSafe("$results",JsonSerializer.Serialize(results)); q.Parameters.AddWithValueSafe("$error",(object?)error??DBNull.Value); q.Parameters.AddWithValueSafe("$id",id); await q.ExecuteNonQueryAsync(token); try { await PruneSnapshotsAsync(CancellationToken.None); } catch { /* 历史清理失败不覆盖已持久化的运行结果。 */ } }
    private async Task PruneSnapshotsAsync(CancellationToken token)
    { await using SqliteConnection c=await OpenAsync(token); await using SqliteCommand q=c.CreateCommand(); q.CommandText="DELETE FROM HealthCheckSnapshots WHERE Status='Completed' AND Id NOT IN (SELECT Id FROM HealthCheckSnapshots ORDER BY Id DESC LIMIT 100)"; await q.ExecuteNonQueryAsync(token); }
    private static string LabelFor(string key) => key switch { "image-nfo-links" => "图片与 NFO 关联", "movie-files" => "影片文件异常", "nfo-content" => "NFO 内容异常", "database-links" => "数据库关联异常", "file-paths" => "文件路径异常", "preview-resources" => "预览资源异常", "technical-info" => "媒体技术信息异常", "missing-files" => "缺失文件", "orphan-resources" => "孤立资源", "duplicate-movies" => "重复影片", "metadata" => "资料不完整", "images" => "图片异常", "tasks" => "失败任务", _ => "检查" };
    private async Task<HealthCheckSnapshotDto?> ReadByIdAsync(long id,CancellationToken token){await using var c=await OpenReadOnlyAsync(token);await using var q=c.CreateCommand();q.CommandText="SELECT Id,StartedAt,FinishedAt,IsFull,Status,CurrentCheck,CompletedChecks,TotalChecks,ResultsJson,ErrorMessage FROM HealthCheckSnapshots WHERE Id=$id";q.Parameters.AddWithValueSafe("$id",id);await using var r=await q.ExecuteReaderAsync(token);return await r.ReadAsync(token)?Read(r):null;}
    private static HealthCheckSnapshotDto Read(SqliteDataReader r){var results=JsonSerializer.Deserialize<List<HealthCheckResultDto>>(r.GetString(8))??[];return new(r.GetInt64(0),DateTimeOffset.Parse(r.GetString(1)),r.IsDBNull(2)?null:DateTimeOffset.Parse(r.GetString(2)),r.GetInt64(3)!=0,r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetInt32(6),r.GetInt32(7),results,r.IsDBNull(9)?null:r.GetString(9));}
    private static async Task<long> ScalarAsync(SqliteConnection c,string sql,CancellationToken token){await using var q=c.CreateCommand();q.CommandText=sql;return Convert.ToInt64(await q.ExecuteScalarAsync(token));}
    private Task<SqliteConnection> OpenAsync(CancellationToken t) => SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, t, foreground: true, busyTimeoutOverrideMs: 750);
    private Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken t) => SqlitePriority.OpenReadOnlyAsync(databasePath, t);

    private async Task<long?> TryCreateHealthTaskAsync(bool full, CancellationToken token)
    {
        try
        {
            await using SqliteConnection c = await OpenAsync(token);
            if (!await SqlitePriority.TableExistsAsync(c, "Tasks", token)) return null;
            bool hasStage = await ColumnExistsAsync(c, "Tasks", "Stage", token);
            bool hasSummary = await ColumnExistsAsync(c, "Tasks", "ResultSummary", token);
            bool hasUpdated = await ColumnExistsAsync(c, "Tasks", "UpdatedAt", token);
            string at = DateTimeOffset.UtcNow.ToString("O");
            var cols = new List<string> { "TaskType", "Status", "Progress", "TotalItems", "CompletedItems", "CreatedAt", "StartedAt" };
            var vals = new List<string> { "'HealthCheck'", "'Running'", "0", "$total", "0", "$at", "$at" };
            if (hasStage) { cols.Add("Stage"); vals.Add("'Running'"); }
            if (hasSummary) { cols.Add("ResultSummary"); vals.Add("$summary"); }
            if (hasUpdated) { cols.Add("UpdatedAt"); vals.Add("$at"); }
            await using SqliteCommand q = c.CreateCommand();
            q.CommandText = $"INSERT INTO Tasks({string.Join(",", cols)}) VALUES({string.Join(",", vals)}); SELECT last_insert_rowid();";
            q.Parameters.AddWithValueSafe("$total", Keys.Length);
            q.Parameters.AddWithValueSafe("$at", at);
            if (hasSummary) q.Parameters.AddWithValueSafe("$summary", full ? "正在扫描全库数据问题…" : "正在执行增量问题检查…");
            return Convert.ToInt64(await q.ExecuteScalarAsync(token));
        }
        catch { return null; }
    }

    private async Task TryUpdateHealthTaskAsync(long? taskId, int completed, string? currentKey, CancellationToken token)
    {
        if (taskId is not > 0) return;
        try
        {
            await using SqliteConnection c = await OpenAsync(token);
            bool hasStage = await ColumnExistsAsync(c, "Tasks", "Stage", token);
            bool hasSummary = await ColumnExistsAsync(c, "Tasks", "ResultSummary", token);
            bool hasUpdated = await ColumnExistsAsync(c, "Tasks", "UpdatedAt", token);
            double pct = Math.Round(Math.Clamp(completed * 100d / Keys.Length, 0d, 100d), 1);
            var sets = new List<string> { "Progress=$p", "CompletedItems=$d" };
            if (hasStage && currentKey is not null) sets.Add("Stage=$s");
            if (hasSummary && currentKey is not null) sets.Add("ResultSummary=$sum");
            if (hasUpdated) sets.Add("UpdatedAt=$at");
            await using SqliteCommand q = c.CreateCommand();
            q.CommandText = $"UPDATE Tasks SET {string.Join(", ", sets)} WHERE Id=$id";
            q.Parameters.AddWithValueSafe("$p", pct);
            q.Parameters.AddWithValueSafe("$d", completed);
            q.Parameters.AddWithValueSafe("$id", taskId.Value);
            if (hasStage && currentKey is not null) q.Parameters.AddWithValueSafe("$s", LabelFor(currentKey));
            if (hasSummary && currentKey is not null) q.Parameters.AddWithValueSafe("$sum", $"正在检查：{LabelFor(currentKey)}（{completed}/{Keys.Length}）");
            if (hasUpdated) q.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await q.ExecuteNonQueryAsync(token);
        }
        catch { }
    }

    private async Task TryFinalizeHealthTaskAsync(long? taskId, string status, int completed, string summary, string? error)
    {
        if (taskId is not > 0) return;
        try
        {
            await using SqliteConnection c = await OpenAsync(CancellationToken.None);
            bool hasStage = await ColumnExistsAsync(c, "Tasks", "Stage", CancellationToken.None);
            bool hasSummary = await ColumnExistsAsync(c, "Tasks", "ResultSummary", CancellationToken.None);
            bool hasUpdated = await ColumnExistsAsync(c, "Tasks", "UpdatedAt", CancellationToken.None);
            double pct = status == "Completed" ? 100d : Math.Round(Math.Clamp(completed * 100d / Keys.Length, 0d, 100d), 1);
            var sets = new List<string> { "Status=$st", "Progress=$p", "CompletedItems=$d", "ErrorMessage=$e", "CompletedAt=$at" };
            if (hasStage) sets.Add("Stage=$st");
            if (hasSummary) sets.Add("ResultSummary=$sum");
            if (hasUpdated) sets.Add("UpdatedAt=$at");
            await using SqliteCommand q = c.CreateCommand();
            q.CommandText = $"UPDATE Tasks SET {string.Join(", ", sets)} WHERE Id=$id";
            q.Parameters.AddWithValueSafe("$st", status);
            q.Parameters.AddWithValueSafe("$p", pct);
            q.Parameters.AddWithValueSafe("$d", completed);
            q.Parameters.AddWithValueSafe("$e", (object?)error ?? DBNull.Value);
            q.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            q.Parameters.AddWithValueSafe("$id", taskId.Value);
            if (hasSummary) q.Parameters.AddWithValueSafe("$sum", summary);
            await q.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch { }
    }
}
