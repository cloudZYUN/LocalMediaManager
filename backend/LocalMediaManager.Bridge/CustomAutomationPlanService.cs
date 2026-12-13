using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>Allowed read-only checks exposed to user-created automation plans.</summary>
public enum AutomationCheckKind
{
    MetadataCompleteness,
    OrphanResources,
    LongRunningTasks,
}

public sealed record CustomAutomationPlanRequest(
    string PlanKey,
    string Name,
    string? Description,
    AutomationCheckKind Check,
    string ScheduleKind,
    int? IntervalMinutes = null,
    string? RunAt = null,
    int DaysOfWeekMask = 127,
    bool Enabled = false);

public sealed record CustomAutomationPlanSummary(
    long Id, string PlanKey, string Name, string? Description,
    AutomationCheckKind Check, bool IsEnabled, AutomationSchedule Schedule);

public sealed record AutomationCheckReport(
    AutomationCheckKind Check, DateTimeOffset GeneratedAtUtc, long Total,
    long Affected, IReadOnlyList<AutomationCheckItem> Items,
    bool IsReadOnly = true);

public sealed record AutomationCheckItem(long? Id, string Title, string Detail, string? Path = null);
public sealed record AutomationCheckRequest(int? LongRunningAfterMinutes = null, int? Limit = null);

/// <summary>
/// Persistence and read-only inspection for custom automation plans.  This class deliberately
/// does not execute a workflow, delete files, stop tasks, or register itself with the scheduler.
/// Program/API wiring is kept separate so the shared scheduler files remain single-owner.
/// </summary>
public sealed class CustomAutomationPlanService
{
    private readonly string databasePath;
    public CustomAutomationPlanService(string databasePath) => this.databasePath = databasePath;

    public static IReadOnlyList<AutomationCheckKind> SupportedChecks { get; } =
        [AutomationCheckKind.MetadataCompleteness, AutomationCheckKind.OrphanResources, AutomationCheckKind.LongRunningTasks];

    public async Task<IReadOnlyList<CustomAutomationPlanSummary>> ReadAsync(CancellationToken token = default)
    {
        await using SqliteConnection connection = await OpenAsync(token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.Id,p.PlanKey,p.Name,p.Description,p.IsEnabled,s.Id,s.PlanId,s.ScheduleKey,s.Name,s.TaskType,
                   s.IsEnabled,s.ScheduleKind,s.IntervalMinutes,s.RunAt,s.DaysOfWeekMask,s.PayloadJson,
                   s.LastRunAt,s.NextRunAt,s.LastOccurrenceKey,s.LastStatus,s.LastTaskId,s.SortOrder,
                   s.CreatedAt,s.UpdatedAt
              FROM AutomationPlans p JOIN AutomationPlanSchedules s ON s.PlanId=p.Id
             WHERE p.IsBuiltIn=0 ORDER BY p.SortOrder,p.Id,s.SortOrder,s.Id
            """;
        var result = new List<CustomAutomationPlanSummary>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            AutomationSchedule schedule = ReadSchedule(reader, 5);
            result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), CheckFromPayload(schedule.PayloadJson),
                reader.GetInt64(4) != 0, schedule));
        }
        return result;
    }

    public async Task<CustomAutomationPlanSummary> CreateAsync(CustomAutomationPlanRequest request, CancellationToken token = default)
    {
        Validate(request);
        string key = request.PlanKey.Trim();
        if (AutomationSchedulerCore.FindBuiltIn(key) is not null)
            throw new ArgumentException("自定义计划不能使用内置计划标识。", nameof(request));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string payload = JsonSerializer.Serialize(new { check = request.Check.ToString() });
        await using SqliteConnection connection = await OpenAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        long planId;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO AutomationPlans(PlanKey,Name,Description,TaskType,IsBuiltIn,IsEnabled,SortOrder,PayloadJson,CreatedAt,UpdatedAt)
                VALUES($key,$name,$description,'CustomCheck',0,$enabled,
                    COALESCE((SELECT MAX(SortOrder)+1 FROM AutomationPlans),0),$payload,$at,$at);
                SELECT last_insert_rowid();
                """;
            Add(command, "$key", key); Add(command, "$name", request.Name.Trim()); Add(command, "$description", (object?)request.Description?.Trim() ?? DBNull.Value);
            Add(command, "$enabled", request.Enabled ? 1 : 0); Add(command, "$payload", payload); Add(command, "$at", now.ToString("O"));
            planId = Convert.ToInt64(await command.ExecuteScalarAsync(token));
        }
        long scheduleId;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO AutomationPlanSchedules(PlanId,ScheduleKey,Name,TaskType,IsEnabled,ScheduleKind,IntervalMinutes,RunAt,DaysOfWeekMask,PayloadJson,SortOrder,CreatedAt,UpdatedAt)
                VALUES($plan,'default',$name,'CustomCheck',$enabled,$kind,$interval,$runAt,$days,$payload,0,$at,$at);
                SELECT last_insert_rowid();
                """;
            Add(command, "$plan", planId); Add(command, "$name", request.Name.Trim()); Add(command, "$enabled", request.Enabled ? 1 : 0);
            Add(command, "$kind", request.ScheduleKind.Trim().ToLowerInvariant()); Add(command, "$interval", (object?)request.IntervalMinutes ?? DBNull.Value);
            Add(command, "$runAt", (object?)request.RunAt ?? DBNull.Value); Add(command, "$days", request.DaysOfWeekMask); Add(command, "$payload", payload); Add(command, "$at", now.ToString("O"));
            scheduleId = Convert.ToInt64(await command.ExecuteScalarAsync(token));
        }
        await transaction.CommitAsync(token);
        return (await ReadAsync(token)).Single(p => p.Id == planId && p.Schedule.Id == scheduleId);
    }

    public async Task SetEnabledAsync(long planId, bool enabled, CancellationToken token = default)
    {
        await using SqliteConnection connection = await OpenAsync(token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE AutomationPlans SET IsEnabled=$enabled,UpdatedAt=$at WHERE Id=$id AND IsBuiltIn=0";
        Add(command, "$enabled", enabled ? 1 : 0); Add(command, "$at", DateTimeOffset.UtcNow.ToString("O")); Add(command, "$id", planId);
        if (await command.ExecuteNonQueryAsync(token) == 0) throw new KeyNotFoundException("自定义计划不存在。");
        command.CommandText = "UPDATE AutomationPlanSchedules SET IsEnabled=$enabled,UpdatedAt=$at WHERE PlanId=$id";
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<CustomAutomationPlanSummary> UpdateAsync(long planId, CustomAutomationPlanRequest request, CancellationToken token = default)
    {
        Validate(request);
        string key = request.PlanKey.Trim();
        if (AutomationSchedulerCore.FindBuiltIn(key) is not null)
            throw new ArgumentException("自定义计划不能使用内置计划标识。", nameof(request));
        string payload = JsonSerializer.Serialize(new { check = request.Check.ToString() });
        await using SqliteConnection connection = await OpenAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE AutomationPlans SET PlanKey=$key,Name=$name,Description=$description,PayloadJson=$payload,IsEnabled=$enabled,UpdatedAt=$at WHERE Id=$id AND IsBuiltIn=0";
            Add(command, "$key", key); Add(command, "$name", request.Name.Trim()); Add(command, "$description", (object?)request.Description?.Trim() ?? DBNull.Value);
            Add(command, "$payload", payload); Add(command, "$enabled", request.Enabled ? 1 : 0); Add(command, "$at", now.ToString("O")); Add(command, "$id", planId);
            if (await command.ExecuteNonQueryAsync(token) == 0) throw new KeyNotFoundException("只能修改存在的自定义计划。");
        }
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            DateTimeOffset? next = request.Enabled ? AutomationSchedulerCore.GetNextOccurrence(new(key, "default", request.Name, request.ScheduleKind switch { "interval" => AutomationScheduleKind.Interval, "daily" => AutomationScheduleKind.DailyLocalTime, "weekly" => AutomationScheduleKind.WeeklyLocalTime, _ => AutomationScheduleKind.Manual }, request.IntervalMinutes is { } m ? TimeSpan.FromMinutes(m) : null, TimeOnly.TryParse(request.RunAt, out TimeOnly time) ? time : null, request.DaysOfWeekMask), now) : null;
            command.CommandText = "UPDATE AutomationPlanSchedules SET Name=$name,IsEnabled=$enabled,ScheduleKind=$kind,IntervalMinutes=$interval,RunAt=$runAt,DaysOfWeekMask=$days,PayloadJson=$payload,NextRunAt=$next,UpdatedAt=$at WHERE PlanId=$id";
            Add(command, "$name", request.Name.Trim()); Add(command, "$enabled", request.Enabled ? 1 : 0); Add(command, "$kind", request.ScheduleKind.Trim().ToLowerInvariant());
            Add(command, "$interval", (object?)request.IntervalMinutes ?? DBNull.Value); Add(command, "$runAt", (object?)request.RunAt ?? DBNull.Value); Add(command, "$days", request.DaysOfWeekMask);
            Add(command, "$payload", payload); Add(command, "$next", (object?)next?.ToString("O") ?? DBNull.Value); Add(command, "$at", now.ToString("O")); Add(command, "$id", planId);
            await command.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return (await ReadAsync(token)).Single(p => p.Id == planId);
    }

    public async Task<long?> ExecuteScheduledCheckAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token)
    {
        if (!plan.PlanKey.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) || !schedule.TaskType.Equals("CustomCheck", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自定义检查处理器绑定错误。");
        AutomationCheckKind check = CheckFromPayload(plan.PayloadJson);
        await RunCheckAsync(check, token: token);
        return null;
    }

    public async Task DeleteAsync(long planId, CancellationToken token = default)
    {
        await using SqliteConnection connection = await OpenAsync(token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM AutomationPlans WHERE Id=$id AND IsBuiltIn=0"; Add(command, "$id", planId);
        if (await command.ExecuteNonQueryAsync(token) == 0) throw new KeyNotFoundException("只能删除存在的自定义计划。");
    }

    public async Task<AutomationCheckReport> RunCheckAsync(AutomationCheckKind check, TimeSpan? longRunningAfter = null, int limit = 200, CancellationToken token = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        await using SqliteConnection connection = await OpenReadOnlyAsync(token);
        return check switch
        {
            AutomationCheckKind.MetadataCompleteness => await MetadataAsync(connection, limit, token),
            AutomationCheckKind.OrphanResources => await OrphansAsync(connection, limit, token),
            AutomationCheckKind.LongRunningTasks => await LongRunningAsync(connection, longRunningAfter ?? TimeSpan.FromHours(2), limit, token),
            _ => throw new ArgumentOutOfRangeException(nameof(check)),
        };
    }

    private static async Task<AutomationCheckReport> MetadataAsync(SqliteConnection connection, int limit, CancellationToken token)
    {
        bool hasLibraryScope = await TableExistsAsync(connection, "MediaFiles", token)
            && await TableExistsAsync(connection, "Libraries", token);
        bool hasFolderColumn = hasLibraryScope && await HasColumnAsync(connection, "Libraries", "IsFolder", token);
        string standardScope = hasLibraryScope
            ? MetadataHealthDefinition.StandardMovie("m", excludeFolderLibraries: hasFolderColumn)
            : "1=1";
        long total = await ScalarAsync(connection, $"SELECT COUNT(*) FROM Movies m WHERE {standardScope}", token);
        string where = $"{standardScope} AND (COALESCE(m.IsScraped,0)=0 OR NULLIF(TRIM(COALESCE(m.Description,'')),'') IS NULL OR NULLIF(TRIM(COALESCE(m.NfoPath,'')),'') IS NULL)";
        long affected = await ScalarAsync(connection, $"SELECT COUNT(*) FROM Movies m WHERE {where}", token);
        return new(AutomationCheckKind.MetadataCompleteness, DateTimeOffset.UtcNow, total, affected, await ItemsAsync(connection, $"SELECT m.Id,COALESCE(m.Title,m.Code,''), '影片缺少 NFO、描述或同步状态', m.NfoPath FROM Movies m WHERE {where} ORDER BY m.Id LIMIT $limit", limit, token));
    }

    private static Task<bool> HasColumnAsync(SqliteConnection connection, string table, string column, CancellationToken token) =>
        SqlitePriority.ColumnExistsAsync(connection, table, column, token);

    private static async Task<AutomationCheckReport> OrphansAsync(SqliteConnection connection, int limit, CancellationToken token)
    {
        if (!await TableExistsAsync(connection, "RetainedResources", token)) return new(AutomationCheckKind.OrphanResources, DateTimeOffset.UtcNow, 0, 0, []);
        long total = await ScalarAsync(connection, "SELECT COUNT(*) FROM RetainedResources", token);
        long affected = await ScalarAsync(connection, "SELECT COUNT(*) FROM RetainedResources WHERE Classification IN ('Confirmed','Possible','Unknown') OR Classification IS NULL", token);
        return new(AutomationCheckKind.OrphanResources, DateTimeOffset.UtcNow, total, affected, await ItemsAsync(connection, "SELECT Id,COALESCE(Path,Kind,''),COALESCE(Classification,'未分类'),Path FROM RetainedResources WHERE Classification IN ('Confirmed','Possible','Unknown') OR Classification IS NULL ORDER BY Id LIMIT $limit", limit, token));
    }

    private static async Task<AutomationCheckReport> LongRunningAsync(SqliteConnection connection, TimeSpan threshold, int limit, CancellationToken token)
    {
        if (threshold <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(threshold));
        string cutoff = DateTimeOffset.UtcNow.Subtract(threshold).ToString("O");
        long total = await ScalarAsync(connection, "SELECT COUNT(*) FROM Tasks", token);
        const string active = "Status IN ('Pending','Preparing','Running','Retrying','Paused') AND COALESCE(StartedAt,CreatedAt) <= $cutoff";
        long affected = await ScalarAsync(connection, $"SELECT COUNT(*) FROM Tasks WHERE {active}", token, ("$cutoff", cutoff));
        return new(AutomationCheckKind.LongRunningTasks, DateTimeOffset.UtcNow, total, affected, await ItemsAsync(connection, $"SELECT Id,TaskType,COALESCE(Status,''),NULL FROM Tasks WHERE {active} ORDER BY COALESCE(StartedAt,CreatedAt),Id LIMIT $limit", limit, token, ("$cutoff", cutoff)));
    }

    private static async Task<IReadOnlyList<AutomationCheckItem>> ItemsAsync(SqliteConnection c, string sql, int limit, CancellationToken token, params (string, object)[] values)
    { await using SqliteCommand q=c.CreateCommand(); q.CommandText=sql; Add(q,"$limit",limit); foreach(var (name,value) in values) Add(q,name,value); var items=new List<AutomationCheckItem>(); await using var r=await q.ExecuteReaderAsync(token); while(await r.ReadAsync(token)) items.Add(new(r.IsDBNull(0)?null:r.GetInt64(0),r.IsDBNull(1)?"":r.GetString(1),r.IsDBNull(2)?"":r.GetString(2),r.IsDBNull(3)?null:r.GetString(3))); return items; }
    private static AutomationSchedule ReadSchedule(SqliteDataReader r, int offset) => new(r.GetInt64(offset),r.GetInt64(offset+1),r.GetString(offset+2),r.GetString(offset+3),r.GetString(offset+4),r.GetInt64(offset+5)!=0,r.GetString(offset+6),r.IsDBNull(offset+7)?null:r.GetInt32(offset+7),r.IsDBNull(offset+8)?null:r.GetString(offset+8),r.GetInt32(offset+9),r.GetString(offset+10),Date(r,offset+11),Date(r,offset+12),r.IsDBNull(offset+13)?null:r.GetString(offset+13),r.IsDBNull(offset+14)?null:r.GetString(offset+14),r.IsDBNull(offset+15)?null:r.GetInt64(offset+15),r.GetInt32(offset+16),Date(r,offset+17)??DateTimeOffset.MinValue,Date(r,offset+18)??DateTimeOffset.MinValue);
    private static DateTimeOffset? Date(SqliteDataReader r,int i)=>r.IsDBNull(i)||!DateTimeOffset.TryParse(r.GetString(i),out var v)?null:v;
    private static AutomationCheckKind CheckFromPayload(string payload)=>JsonSerializer.Deserialize<JsonElement>(payload).TryGetProperty("check",out var x)&&Enum.TryParse<AutomationCheckKind>(x.GetString(),true,out var c)?c:AutomationCheckKind.MetadataCompleteness;
    private static async Task<long> ScalarAsync(SqliteConnection c,string sql,CancellationToken token,params(string,object)[] values){await using var q=c.CreateCommand();q.CommandText=sql;foreach(var(name,value)in values)Add(q,name,value);return Convert.ToInt64(await q.ExecuteScalarAsync(token));}
    private static Task<bool> TableExistsAsync(SqliteConnection c,string table,CancellationToken token)=>SqlitePriority.TableExistsAsync(c,table,token);
    private static void Validate(CustomAutomationPlanRequest r){if(string.IsNullOrWhiteSpace(r.PlanKey)||string.IsNullOrWhiteSpace(r.Name))throw new ArgumentException("计划标识和名称不能为空。"); if(r.PlanKey.Any(char.IsWhiteSpace))throw new ArgumentException("计划标识不能包含空格。"); if(!SupportedChecks.Contains(r.Check))throw new ArgumentOutOfRangeException(nameof(r.Check)); if(!new[]{"interval","daily","weekly","manual"}.Contains(r.ScheduleKind,StringComparer.OrdinalIgnoreCase))throw new ArgumentException("不支持的调度类型。"); if(r.IntervalMinutes is <=0)throw new ArgumentException("间隔必须为正数。"); if(r.DaysOfWeekMask is <0 or >127)throw new ArgumentOutOfRangeException(nameof(r.DaysOfWeekMask)); if(r.ScheduleKind.Equals("daily",StringComparison.OrdinalIgnoreCase)||r.ScheduleKind.Equals("weekly",StringComparison.OrdinalIgnoreCase)){if(!TimeOnly.TryParse(r.RunAt,out _))throw new ArgumentException("每日或每周计划需要有效时间。");}}
    private Task<SqliteConnection> OpenAsync(CancellationToken t) => SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, t, foreground: true, busyTimeoutOverrideMs: 5000);
    private Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken t) => SqlitePriority.OpenReadOnlyAsync(databasePath, t);
    private static void Add(SqliteCommand c,string n,object v){c.Parameters.AddWithValueSafe(n,v);}
}
