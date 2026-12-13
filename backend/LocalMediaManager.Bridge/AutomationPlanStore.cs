using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record AutomationSchedule(
    long Id, long PlanId, string ScheduleKey, string Name, string TaskType, bool IsEnabled,
    string ScheduleKind, int? IntervalMinutes, string? RunAt, int DaysOfWeekMask, string PayloadJson,
    DateTimeOffset? LastRunAt, DateTimeOffset? NextRunAt, string? LastOccurrenceKey, string? LastStatus,
    long? LastTaskId, int SortOrder, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record AutomationPlan(
    long Id, string PlanKey, string Name, string? Description, string TaskType, bool IsBuiltIn,
    bool IsEnabled, int SortOrder, string PayloadJson, string? LastStatus, long? LastTaskId,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<AutomationSchedule> Schedules);

public sealed record AutomationPlanRun(
    long Id, long PlanId, long ScheduleId, string ScheduleKey, string OccurrenceKey, long? TaskId,
    int Attempt, string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? ErrorMessage,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record AutomationPlanEnabledCommand(bool Enabled);
public sealed record AutomationScheduleUpdateCommand(bool IsEnabled, string ScheduleKind, int? IntervalMinutes, string? RunAt, int DaysOfWeekMask, string? PayloadJson = null);

public sealed class AutomationPlanStore
{
    private static readonly (string PlanKey, string ScheduleKey, string LegacyKind, string LegacyRunAt, int LegacyMask)[] LegacyMigrationScheduleDefaults =
    [
        (AutomationSchedulerCore.MetadataSyncPlanKey, "default", "daily", "04:00", 127),
        (AutomationSchedulerCore.CleanupPlanKey, "default", "daily", "11:00", 127),
        (AutomationSchedulerCore.HealthCheckPlanKey, "incremental", "daily", "01:30", 127),
        (AutomationSchedulerCore.HealthCheckPlanKey, "full", "weekly", "01:30", 64),
    ];

    private readonly string databasePath;
    public AutomationPlanStore(string databasePath) => this.databasePath = databasePath;

    public async Task EnsureBuiltInPlansAsync(CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        await using (SqliteCommand check = c.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationPlans' LIMIT 1";
            if (await check.ExecuteScalarAsync(token) is null) return;
        }
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        string at = nowUtc.ToString("O");
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(token);
        for (int index = 0; index < AutomationSchedulerCore.BuiltInPlans.Count; index++)
        {
            AutomationPlanDefinition plan = AutomationSchedulerCore.BuiltInPlans[index];
            await using (SqliteCommand insertPlan = c.CreateCommand())
            {
                insertPlan.Transaction = tx;
                insertPlan.CommandText = """
                    INSERT OR IGNORE INTO AutomationPlans(PlanKey,Name,Description,TaskType,IsBuiltIn,IsEnabled,SortOrder,PayloadJson,CreatedAt,UpdatedAt)
                    VALUES($key,$name,$desc,$type,1,$enabled,$sort,'{}',$at,$at)
                    """;
                insertPlan.Parameters.AddWithValueSafe("$key", plan.PlanKey);
                insertPlan.Parameters.AddWithValueSafe("$name", plan.Name);
                insertPlan.Parameters.AddWithValueSafe("$desc", plan.Description);
                insertPlan.Parameters.AddWithValueSafe("$type", plan.TaskType);
                insertPlan.Parameters.AddWithValueSafe("$enabled", plan.DefaultEnabled ? 1 : 0);
                insertPlan.Parameters.AddWithValueSafe("$sort", index + 1);
                insertPlan.Parameters.AddWithValueSafe("$at", at);
                await insertPlan.ExecuteNonQueryAsync(token);
            }
            long planId;
            await using (SqliteCommand findPlan = c.CreateCommand())
            {
                findPlan.Transaction = tx;
                findPlan.CommandText = "SELECT Id FROM AutomationPlans WHERE PlanKey=$key LIMIT 1";
                findPlan.Parameters.AddWithValueSafe("$key", plan.PlanKey);
                planId = Convert.ToInt64(await findPlan.ExecuteScalarAsync(token) ?? 0L);
            }
            if (planId <= 0) continue;
            var schedules = AutomationSchedulerCore.BuiltInSchedules
                .Where(s => s.PlanKey.Equals(plan.PlanKey, StringComparison.OrdinalIgnoreCase)).ToArray();
            for (int sIdx = 0; sIdx < schedules.Length; sIdx++)
            {
                AutomationScheduleDefinition s = schedules[sIdx];
                string kind = s.ScheduleKind switch
                {
                    AutomationScheduleKind.Interval => "interval",
                    AutomationScheduleKind.DailyLocalTime => "daily",
                    AutomationScheduleKind.WeeklyLocalTime => "weekly",
                    _ => "manual",
                };
                DateTimeOffset? initialNext = plan.DefaultEnabled ? AutomationSchedulerCore.GetNextOccurrence(s, nowUtc) : null;
                await using SqliteCommand insertSched = c.CreateCommand();
                insertSched.Transaction = tx;
                insertSched.CommandText = """
                    INSERT OR IGNORE INTO AutomationPlanSchedules(PlanId,ScheduleKey,Name,TaskType,IsEnabled,ScheduleKind,IntervalMinutes,RunAt,DaysOfWeekMask,PayloadJson,NextRunAt,SortOrder,CreatedAt,UpdatedAt)
                    VALUES($planId,$key,$name,$type,$enabled,$kind,$interval,$runAt,$days,'{}',$next,$sort,$at,$at)
                    """;
                insertSched.Parameters.AddWithValueSafe("$planId", planId);
                insertSched.Parameters.AddWithValueSafe("$key", s.ScheduleKey);
                insertSched.Parameters.AddWithValueSafe("$name", s.Name);
                insertSched.Parameters.AddWithValueSafe("$type", plan.TaskType);
                insertSched.Parameters.AddWithValueSafe("$enabled", plan.DefaultEnabled ? 1 : 0);
                insertSched.Parameters.AddWithValueSafe("$kind", kind);
                insertSched.Parameters.AddWithValueSafe("$interval", s.Interval is { } interval ? (int)interval.TotalMinutes : DBNull.Value);
                insertSched.Parameters.AddWithValueSafe("$runAt", s.RunAt is { } runAt ? runAt.ToString("HH:mm") : DBNull.Value);
                insertSched.Parameters.AddWithValueSafe("$days", s.DaysOfWeekMask);
                insertSched.Parameters.AddWithValueSafe("$next", (object?)initialNext?.ToString("O") ?? DBNull.Value);
                insertSched.Parameters.AddWithValueSafe("$sort", sIdx + 1);
                insertSched.Parameters.AddWithValueSafe("$at", at);
                await insertSched.ExecuteNonQueryAsync(token);
            }
        }
        foreach (var legacy in LegacyMigrationScheduleDefaults)
        {
            AutomationScheduleDefinition? target = AutomationSchedulerCore.FindBuiltInSchedule(legacy.PlanKey, legacy.ScheduleKey);
            if (target is null) continue;
            string newKind = target.ScheduleKind switch
            {
                AutomationScheduleKind.Interval => "interval",
                AutomationScheduleKind.DailyLocalTime => "daily",
                AutomationScheduleKind.WeeklyLocalTime => "weekly",
                _ => "manual",
            };
            await using SqliteCommand reconcile = c.CreateCommand();
            reconcile.Transaction = tx;
            reconcile.CommandText = """
                UPDATE AutomationPlanSchedules
                   SET ScheduleKind=$newKind, IntervalMinutes=$newInterval, RunAt=$newRunAt, DaysOfWeekMask=$newDays
                 WHERE PlanId=(SELECT Id FROM AutomationPlans WHERE PlanKey=$planKey AND IsBuiltIn=1 AND IsEnabled=0)
                   AND ScheduleKey=$scheduleKey
                   AND LastRunAt IS NULL
                   AND NextRunAt IS NULL
                   AND CreatedAt = UpdatedAt
                   AND ScheduleKind=$legacyKind
                   AND RunAt=$legacyRunAt
                   AND DaysOfWeekMask=$legacyMask
                """;
            reconcile.Parameters.AddWithValueSafe("$newKind", newKind);
            reconcile.Parameters.AddWithValueSafe("$newInterval", target.Interval is { } interval ? (int)interval.TotalMinutes : DBNull.Value);
            reconcile.Parameters.AddWithValueSafe("$newRunAt", target.RunAt is { } runAt ? runAt.ToString("HH:mm") : DBNull.Value);
            reconcile.Parameters.AddWithValueSafe("$newDays", target.DaysOfWeekMask);
            reconcile.Parameters.AddWithValueSafe("$planKey", legacy.PlanKey);
            reconcile.Parameters.AddWithValueSafe("$scheduleKey", legacy.ScheduleKey);
            reconcile.Parameters.AddWithValueSafe("$legacyKind", legacy.LegacyKind);
            reconcile.Parameters.AddWithValueSafe("$legacyRunAt", legacy.LegacyRunAt);
            reconcile.Parameters.AddWithValueSafe("$legacyMask", legacy.LegacyMask);
            await reconcile.ExecuteNonQueryAsync(token);
        }
        // Enable untouched built-in plans whose factory default is enabled (all except smart_auto_tag),
        // without touching any plan or schedule customized or explicitly disabled by the user.
        foreach (AutomationPlanDefinition plan in AutomationSchedulerCore.BuiltInPlans.Where(p => p.DefaultEnabled))
        {
            long untouchedPlanId = 0;
            await using (SqliteCommand findUntouched = c.CreateCommand())
            {
                findUntouched.Transaction = tx;
                findUntouched.CommandText = """
                    SELECT Id FROM AutomationPlans
                     WHERE PlanKey=$key AND IsBuiltIn=1 AND IsEnabled=0 AND CreatedAt = UpdatedAt
                       AND NOT EXISTS (
                           SELECT 1 FROM AutomationPlanSchedules s
                            WHERE s.PlanId = AutomationPlans.Id
                              AND (s.LastRunAt IS NOT NULL OR s.NextRunAt IS NOT NULL OR (s.CreatedAt <> s.UpdatedAt AND instr(s.UpdatedAt, 'T') > 0))
                       )
                     LIMIT 1
                    """;
                findUntouched.Parameters.AddWithValueSafe("$key", plan.PlanKey);
                untouchedPlanId = Convert.ToInt64(await findUntouched.ExecuteScalarAsync(token) ?? 0L);
            }
            if (untouchedPlanId <= 0) continue;

            await using (SqliteCommand enablePlan = c.CreateCommand())
            {
                enablePlan.Transaction = tx;
                enablePlan.CommandText = "UPDATE AutomationPlans SET IsEnabled=1, UpdatedAt=$at WHERE Id=$id";
                enablePlan.Parameters.AddWithValueSafe("$at", at);
                enablePlan.Parameters.AddWithValueSafe("$id", untouchedPlanId);
                await enablePlan.ExecuteNonQueryAsync(token);
            }

            var toEnable = new List<(long Id, string ScheduleKey, string Name, string Kind, int? Interval, string? RunAt, int Mask)>();
            await using (SqliteCommand listSched = c.CreateCommand())
            {
                listSched.Transaction = tx;
                listSched.CommandText = "SELECT Id, ScheduleKey, Name, ScheduleKind, IntervalMinutes, RunAt, DaysOfWeekMask FROM AutomationPlanSchedules WHERE PlanId=$planId";
                listSched.Parameters.AddWithValueSafe("$planId", untouchedPlanId);
                await using SqliteDataReader sr = await listSched.ExecuteReaderAsync(token);
                while (await sr.ReadAsync(token))
                {
                    toEnable.Add((
                        sr.GetInt64(0),
                        sr.GetString(1),
                        sr.GetString(2),
                        sr.GetString(3),
                        sr.IsDBNull(4) ? null : sr.GetInt32(4),
                        sr.IsDBNull(5) ? null : sr.GetString(5),
                        sr.GetInt32(6)));
                }
            }

            foreach (var s in toEnable)
            {
                DateTimeOffset? next = AutomationSchedulerCore.GetNextOccurrence(
                    new AutomationScheduleDefinition(
                        plan.PlanKey,
                        s.ScheduleKey,
                        s.Name,
                        s.Kind switch
                        {
                            "interval" => AutomationScheduleKind.Interval,
                            "daily" => AutomationScheduleKind.DailyLocalTime,
                            "weekly" => AutomationScheduleKind.WeeklyLocalTime,
                            _ => AutomationScheduleKind.Manual,
                        },
                        s.Interval is { } minutes ? TimeSpan.FromMinutes(minutes) : null,
                        TimeOnly.TryParse(s.RunAt, out TimeOnly parsedTime) ? parsedTime : null,
                        s.Mask),
                    nowUtc);
                await using SqliteCommand enableSched = c.CreateCommand();
                enableSched.Transaction = tx;
                enableSched.CommandText = "UPDATE AutomationPlanSchedules SET IsEnabled=1, NextRunAt=$next, UpdatedAt=$at WHERE Id=$id";
                enableSched.Parameters.AddWithValueSafe("$next", (object?)next?.ToString("O") ?? DBNull.Value);
                enableSched.Parameters.AddWithValueSafe("$at", at);
                enableSched.Parameters.AddWithValueSafe("$id", s.Id);
                await enableSched.ExecuteNonQueryAsync(token);
            }
        }
        await using (SqliteCommand normalizeDisabledSchedules = c.CreateCommand())
        {
            normalizeDisabledSchedules.Transaction = tx;
            normalizeDisabledSchedules.CommandText = """
                UPDATE AutomationPlanSchedules
                   SET IsEnabled=0
                 WHERE PlanId IN (SELECT Id FROM AutomationPlans WHERE IsBuiltIn=1 AND IsEnabled=0)
                   AND IsEnabled=1
                   AND LastRunAt IS NULL
                   AND NextRunAt IS NULL
                   AND CreatedAt = UpdatedAt
                """;
            await normalizeDisabledSchedules.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
    }

    public async Task<IReadOnlyList<AutomationPlan>> ReadPlansAsync(CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        var plans = new List<AutomationPlan>();
        await using (SqliteCommand q = c.CreateCommand())
        {
            q.CommandText = "SELECT Id,PlanKey,Name,Description,TaskType,IsBuiltIn,IsEnabled,SortOrder,PayloadJson,LastStatus,LastTaskId,CreatedAt,UpdatedAt FROM AutomationPlans ORDER BY SortOrder,Id";
            await using SqliteDataReader r = await q.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) plans.Add(ReadPlan(r, []));
        }
        return await AttachSchedulesAsync(c, plans, token);
    }

    public async Task<AutomationPlan?> ReadPlanAsync(long id, CancellationToken token = default)
    {
        IReadOnlyList<AutomationPlan> plans = await ReadPlansAsync(token);
        return plans.FirstOrDefault(p => p.Id == id);
    }

    public async Task SetPlanEnabledAsync(long id, bool enabled, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = "UPDATE AutomationPlans SET IsEnabled=$enabled,UpdatedAt=$at WHERE Id=$id";
        q.Parameters.AddWithValueSafe("$enabled", enabled ? 1 : 0); q.Parameters.AddWithValueSafe("$at", Now()); q.Parameters.AddWithValueSafe("$id", id);
        if (await q.ExecuteNonQueryAsync(token) == 0) throw new KeyNotFoundException("自动化计划不存在。");
        if (enabled) await InitializeNextRunsAsync(id, token);
    }

    public async Task SetScheduleAsync(long scheduleId, AutomationScheduleUpdateCommand input, CancellationToken token = default)
    {
        ValidateSchedule(input);
        await using SqliteConnection c = await OpenAsync(token);
        await using SqliteCommand q = c.CreateCommand();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset? next = input.IsEnabled ? AutomationSchedulerCore.GetNextOccurrence(ToDefinition(input), now) : null;
        q.CommandText = "UPDATE AutomationPlanSchedules SET IsEnabled=$enabled,ScheduleKind=$kind,IntervalMinutes=$interval,RunAt=$runAt,DaysOfWeekMask=$days,PayloadJson=COALESCE($payload,PayloadJson),NextRunAt=$next,UpdatedAt=$at WHERE Id=$id";
        q.Parameters.AddWithValueSafe("$enabled", input.IsEnabled ? 1 : 0); q.Parameters.AddWithValueSafe("$kind", input.ScheduleKind);
        q.Parameters.AddWithValueSafe("$interval", (object?)input.IntervalMinutes ?? DBNull.Value); q.Parameters.AddWithValueSafe("$runAt", (object?)input.RunAt ?? DBNull.Value);
        q.Parameters.AddWithValueSafe("$days", input.DaysOfWeekMask); q.Parameters.AddWithValueSafe("$payload", (object?)input.PayloadJson ?? DBNull.Value); q.Parameters.AddWithValueSafe("$next", (object?)next?.ToString("O") ?? DBNull.Value);
        q.Parameters.AddWithValueSafe("$at", Now()); q.Parameters.AddWithValueSafe("$id", scheduleId);
        if (await q.ExecuteNonQueryAsync(token) == 0) throw new KeyNotFoundException("自动化子调度不存在。");
    }

    public async Task<bool> TryAcquireLeaseAsync(long planId, long scheduleId, string owner, TimeSpan duration, CancellationToken token = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow; DateTimeOffset expires = now.Add(duration); string leaseToken = Guid.NewGuid().ToString("N");
        await using SqliteConnection c = await OpenAsync(token);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(token);
        await using SqliteCommand q = c.CreateCommand(); q.Transaction = tx;
        q.CommandText = "INSERT INTO AutomationPlanLeases(ScheduleId,PlanId,LeaseOwner,LeaseToken,AcquiredAt,ExpiresAt) VALUES($schedule,$plan,$owner,$token,$at,$expires) ON CONFLICT(ScheduleId) DO UPDATE SET PlanId=excluded.PlanId,LeaseOwner=excluded.LeaseOwner,LeaseToken=excluded.LeaseToken,AcquiredAt=excluded.AcquiredAt,ExpiresAt=excluded.ExpiresAt WHERE AutomationPlanLeases.ExpiresAt <= $at";
        q.Parameters.AddWithValueSafe("$schedule", scheduleId); q.Parameters.AddWithValueSafe("$plan", planId); q.Parameters.AddWithValueSafe("$owner", owner); q.Parameters.AddWithValueSafe("$token", leaseToken); q.Parameters.AddWithValueSafe("$at", now.ToString("O")); q.Parameters.AddWithValueSafe("$expires", expires.ToString("O"));
        bool acquired = await q.ExecuteNonQueryAsync(token) == 1; await tx.CommitAsync(token); return acquired;
    }

    public async Task ReleaseLeaseAsync(long scheduleId, string owner, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token); await using SqliteCommand q = c.CreateCommand();
        q.CommandText = "DELETE FROM AutomationPlanLeases WHERE ScheduleId=$schedule AND LeaseOwner=$owner"; q.Parameters.AddWithValueSafe("$schedule", scheduleId); q.Parameters.AddWithValueSafe("$owner", owner); await q.ExecuteNonQueryAsync(token);
    }

    public async Task<bool> RenewLeaseAsync(long scheduleId, string owner, TimeSpan duration, CancellationToken token = default)
    {
        DateTimeOffset expires = DateTimeOffset.UtcNow.Add(duration);
        await using SqliteConnection c = await OpenAsync(token);
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = "UPDATE AutomationPlanLeases SET ExpiresAt=$expires WHERE ScheduleId=$schedule AND LeaseOwner=$owner";
        q.Parameters.AddWithValueSafe("$expires", expires.ToString("O")); q.Parameters.AddWithValueSafe("$schedule", scheduleId); q.Parameters.AddWithValueSafe("$owner", owner);
        return await q.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<long> StartRunAsync(long planId, long scheduleId, string scheduleKey, string occurrenceKey, CancellationToken token = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow; await using SqliteConnection c = await OpenAsync(token); await using SqliteCommand q = c.CreateCommand();
        q.CommandText = "INSERT INTO AutomationPlanRuns(PlanId,ScheduleId,ScheduleKey,OccurrenceKey,Attempt,Status,StartedAt,CreatedAt,UpdatedAt) VALUES($plan,$schedule,$key,$occurrence,1,'Running',$at,$at,$at); SELECT last_insert_rowid();";
        q.Parameters.AddWithValueSafe("$plan", planId); q.Parameters.AddWithValueSafe("$schedule", scheduleId); q.Parameters.AddWithValueSafe("$key", scheduleKey); q.Parameters.AddWithValueSafe("$occurrence", occurrenceKey); q.Parameters.AddWithValueSafe("$at", now.ToString("O"));
        return Convert.ToInt64(await q.ExecuteScalarAsync(token));
    }

    public async Task FinishRunAsync(long runId, string status, long? taskId = null, string? error = null, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token); await using SqliteCommand q = c.CreateCommand(); q.CommandText = "UPDATE AutomationPlanRuns SET Status=$status,TaskId=COALESCE($task,TaskId),FinishedAt=$at,ErrorMessage=$error,UpdatedAt=$at WHERE Id=$id";
        q.Parameters.AddWithValueSafe("$status", status); q.Parameters.AddWithValueSafe("$task", (object?)taskId ?? DBNull.Value); q.Parameters.AddWithValueSafe("$error", (object?)error ?? DBNull.Value); q.Parameters.AddWithValueSafe("$at", Now()); q.Parameters.AddWithValueSafe("$id", runId); await q.ExecuteNonQueryAsync(token);
    }

    public async Task UpdateRunFinishedAtAsync(long runId, DateTimeOffset finishedAt, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = """
            UPDATE AutomationPlanRuns
               SET FinishedAt=$finished,
                   UpdatedAt=$at
             WHERE Id=$id
               AND (FinishedAt IS NULL OR julianday($finished) > julianday(FinishedAt))
            """;
        q.Parameters.AddWithValueSafe("$finished", finishedAt.ToString("O"));
        q.Parameters.AddWithValueSafe("$at", Now());
        q.Parameters.AddWithValueSafe("$id", runId);
        await q.ExecuteNonQueryAsync(token);
    }

    public async Task ReconcileCompletedTaskRunsAsync(CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        if (!await SqlitePriority.TableExistsAsync(c, "Tasks", token)) return;
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = """
            UPDATE AutomationPlanRuns
               SET FinishedAt = (
                       SELECT t.CompletedAt
                         FROM Tasks t
                        WHERE t.Id = AutomationPlanRuns.TaskId
                          AND t.Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')
                          AND t.CompletedAt IS NOT NULL
                   ),
                   UpdatedAt = $at
             WHERE TaskId IS NOT NULL
               AND EXISTS (
                   SELECT 1
                     FROM Tasks t
                    WHERE t.Id = AutomationPlanRuns.TaskId
                      AND t.Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')
                      AND t.CompletedAt IS NOT NULL
                      AND (AutomationPlanRuns.FinishedAt IS NULL OR julianday(t.CompletedAt) > julianday(AutomationPlanRuns.FinishedAt))
               )
            """;
        q.Parameters.AddWithValueSafe("$at", Now());
        await q.ExecuteNonQueryAsync(token);
    }

    public async Task<DateTimeOffset?> TryReadBatchCompletionAsync(IReadOnlyList<long> taskIds, CancellationToken token = default)
    {
        if (taskIds.Count == 0) return null;
        await using SqliteConnection c = await OpenAsync(token);
        if (!await SqlitePriority.TableExistsAsync(c, "Tasks", token)) return null;
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = """
            SELECT COUNT(*),
                   SUM(CASE WHEN Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled') THEN 1 ELSE 0 END),
                   MAX(CASE WHEN Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled') THEN CompletedAt ELSE NULL END)
              FROM Tasks
             WHERE Id IN (SELECT value FROM json_each($ids))
            """;
        q.Parameters.AddWithValueSafe("$ids", System.Text.Json.JsonSerializer.Serialize(taskIds));
        await using SqliteDataReader r = await q.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        long found = r.GetInt64(0);
        long done = r.IsDBNull(1) ? 0 : r.GetInt64(1);
        if (found == 0 || done < found) return null;
        return Date(r, 2);
    }

    public async Task MarkScheduleDueAsync(long scheduleId, string occurrenceKey, DateTimeOffset? nextRunAt, string status, long? taskId = null, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token); await using SqliteCommand q = c.CreateCommand(); q.CommandText = "UPDATE AutomationPlanSchedules SET LastRunAt=$last,LastOccurrenceKey=$occurrence,NextRunAt=$next,LastStatus=$status,LastTaskId=COALESCE($task,LastTaskId),UpdatedAt=$last WHERE Id=$id";
        q.Parameters.AddWithValueSafe("$last", Now()); q.Parameters.AddWithValueSafe("$occurrence", occurrenceKey); q.Parameters.AddWithValueSafe("$next", (object?)nextRunAt?.ToString("O") ?? DBNull.Value); q.Parameters.AddWithValueSafe("$status", status); q.Parameters.AddWithValueSafe("$task", (object?)taskId ?? DBNull.Value); q.Parameters.AddWithValueSafe("$id", scheduleId); await q.ExecuteNonQueryAsync(token);
    }

    public async Task<IReadOnlyList<AutomationPlanRun>> ReadRunsAsync(long planId, long? scheduleId = null, int limit = 100, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        bool hasTasksTable = await SqlitePriority.TableExistsAsync(c, "Tasks", token);
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = hasTasksTable
            ? """
              SELECT r.Id,r.PlanId,r.ScheduleId,r.ScheduleKey,r.OccurrenceKey,r.TaskId,r.Attempt,r.Status,r.StartedAt,
                     CASE
                       WHEN t.Id IS NULL THEN r.FinishedAt
                       WHEN t.Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')
                            AND t.CompletedAt IS NOT NULL
                         THEN CASE
                                WHEN r.FinishedAt IS NOT NULL AND julianday(r.FinishedAt) > julianday(t.CompletedAt) THEN r.FinishedAt
                                ELSE t.CompletedAt
                              END
                       ELSE NULL
                     END AS EffectiveFinishedAt,
                     r.ErrorMessage,r.CreatedAt,r.UpdatedAt
                FROM AutomationPlanRuns r
                LEFT JOIN Tasks t ON t.Id=r.TaskId
               WHERE r.PlanId=$plan AND ($schedule IS NULL OR r.ScheduleId=$schedule)
               ORDER BY r.CreatedAt DESC,r.Id DESC LIMIT $limit
              """
            : "SELECT Id,PlanId,ScheduleId,ScheduleKey,OccurrenceKey,TaskId,Attempt,Status,StartedAt,FinishedAt,ErrorMessage,CreatedAt,UpdatedAt FROM AutomationPlanRuns WHERE PlanId=$plan AND ($schedule IS NULL OR ScheduleId=$schedule) ORDER BY CreatedAt DESC,Id DESC LIMIT $limit";
        q.Parameters.AddWithValueSafe("$plan", planId); q.Parameters.AddWithValueSafe("$schedule", (object?)scheduleId ?? DBNull.Value); q.Parameters.AddWithValueSafe("$limit", Math.Clamp(limit, 1, 500));
        var result = new List<AutomationPlanRun>(); await using SqliteDataReader r = await q.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) result.Add(ReadRun(r)); return result;
    }

    public async Task<IReadOnlyList<AutomationPlanRun>> ReadAllRunsAsync(int limit = 200, CancellationToken token = default)
    {
        await using SqliteConnection c = await OpenAsync(token);
        bool hasTasksTable = await SqlitePriority.TableExistsAsync(c, "Tasks", token);
        await using SqliteCommand q = c.CreateCommand();
        q.CommandText = hasTasksTable
            ? """
              SELECT r.Id,r.PlanId,r.ScheduleId,r.ScheduleKey,r.OccurrenceKey,r.TaskId,r.Attempt,r.Status,r.StartedAt,
                     CASE
                       WHEN t.Id IS NULL THEN r.FinishedAt
                       WHEN t.Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')
                            AND t.CompletedAt IS NOT NULL
                         THEN CASE
                                WHEN r.FinishedAt IS NOT NULL AND julianday(r.FinishedAt) > julianday(t.CompletedAt) THEN r.FinishedAt
                                ELSE t.CompletedAt
                              END
                       ELSE NULL
                     END AS EffectiveFinishedAt,
                     r.ErrorMessage,r.CreatedAt,r.UpdatedAt
                FROM AutomationPlanRuns r
                LEFT JOIN Tasks t ON t.Id=r.TaskId
               ORDER BY r.CreatedAt DESC,r.Id DESC LIMIT $limit
              """
            : "SELECT Id,PlanId,ScheduleId,ScheduleKey,OccurrenceKey,TaskId,Attempt,Status,StartedAt,FinishedAt,ErrorMessage,CreatedAt,UpdatedAt FROM AutomationPlanRuns ORDER BY CreatedAt DESC,Id DESC LIMIT $limit";
        q.Parameters.AddWithValueSafe("$limit", Math.Clamp(limit, 1, 500));
        var result = new List<AutomationPlanRun>();
        await using SqliteDataReader r = await q.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(ReadRun(r));
        return result;
    }

    private async Task<IReadOnlyList<AutomationPlan>> AttachSchedulesAsync(SqliteConnection c, IReadOnlyList<AutomationPlan> plans, CancellationToken token)
    {
        var schedules = new Dictionary<long, List<AutomationSchedule>>(); await using SqliteCommand q = c.CreateCommand(); q.CommandText = "SELECT Id,PlanId,ScheduleKey,Name,TaskType,IsEnabled,ScheduleKind,IntervalMinutes,RunAt,DaysOfWeekMask,PayloadJson,LastRunAt,NextRunAt,LastOccurrenceKey,LastStatus,LastTaskId,SortOrder,CreatedAt,UpdatedAt FROM AutomationPlanSchedules ORDER BY PlanId,SortOrder,Id";
        await using SqliteDataReader r = await q.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) { AutomationSchedule s = ReadSchedule(r); if (!schedules.TryGetValue(s.PlanId, out List<AutomationSchedule>? list)) schedules[s.PlanId] = list = []; list.Add(s); }
        return plans.Select(p => p with { Schedules = schedules.TryGetValue(p.Id, out List<AutomationSchedule>? list) ? list : [] }).ToArray();
    }

    private static AutomationPlan ReadPlan(SqliteDataReader r, IReadOnlyList<AutomationSchedule> schedules) => new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4),r.GetInt64(5)!=0,r.GetInt64(6)!=0,r.GetInt32(7),r.GetString(8),r.IsDBNull(9)?null:r.GetString(9),r.IsDBNull(10)?null:r.GetInt64(10),Date(r,11)??DateTimeOffset.MinValue,Date(r,12)??DateTimeOffset.MinValue,schedules);
    private static AutomationSchedule ReadSchedule(SqliteDataReader r)
    {
        DateTimeOffset? nextRunAt = Date(r, 12);
        if (nextRunAt is { } next)
            nextRunAt = next.ToOffset(TimeZoneInfo.Local.GetUtcOffset(next));
        return new(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt64(5)!=0,r.GetString(6),r.IsDBNull(7)?null:r.GetInt32(7),r.IsDBNull(8)?null:r.GetString(8),r.GetInt32(9),r.GetString(10),Date(r,11),nextRunAt,r.IsDBNull(13)?null:r.GetString(13),r.IsDBNull(14)?null:r.GetString(14),r.IsDBNull(15)?null:r.GetInt64(15),r.GetInt32(16),Date(r,17)??DateTimeOffset.MinValue,Date(r,18)??DateTimeOffset.MinValue);
    }
    private static AutomationPlanRun ReadRun(SqliteDataReader r) => new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetInt64(5),r.GetInt32(6),r.GetString(7),Date(r,8),Date(r,9),r.IsDBNull(10)?null:r.GetString(10),Date(r,11)??DateTimeOffset.MinValue,Date(r,12)??DateTimeOffset.MinValue);
    private static DateTimeOffset? Date(SqliteDataReader r,int i) => r.IsDBNull(i)||!DateTimeOffset.TryParse(r.GetString(i),out DateTimeOffset v)?null:v;
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static void ValidateSchedule(AutomationScheduleUpdateCommand input)
    {
        if (!new[]{"interval","daily","weekly","manual"}.Contains(input.ScheduleKind,StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("不支持的调度类型。");
        if (input.DaysOfWeekMask is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(input.DaysOfWeekMask));
        if (input.ScheduleKind.Equals("interval",StringComparison.OrdinalIgnoreCase) && input.IntervalMinutes is not > 0) throw new ArgumentException("间隔调度必须设置正数分钟数。");
        if (input.ScheduleKind is "daily" or "weekly" && !TimeOnly.TryParse(input.RunAt,out _)) throw new ArgumentException("每日或每周调度必须设置有效时间。");
    }
    private static AutomationScheduleDefinition ToDefinition(AutomationScheduleUpdateCommand input) => new("config", "config", "config", input.ScheduleKind switch { "interval" => AutomationScheduleKind.Interval, "daily" => AutomationScheduleKind.DailyLocalTime, "weekly" => AutomationScheduleKind.WeeklyLocalTime, _ => AutomationScheduleKind.Manual }, input.IntervalMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null, TimeOnly.TryParse(input.RunAt, out TimeOnly time) ? time : null, input.DaysOfWeekMask);
    private async Task InitializeNextRunsAsync(long planId, CancellationToken token)
    {
        IReadOnlyList<AutomationPlan> plans = await ReadPlansAsync(token); AutomationPlan? plan = plans.FirstOrDefault(p => p.Id == planId); if (plan is null) return;
        await using SqliteConnection c = await OpenAsync(token);
        foreach (AutomationSchedule schedule in plan.Schedules.Where(s => s.IsEnabled))
        {
            DateTimeOffset? next = AutomationSchedulerCore.GetNextOccurrence(new(plan.PlanKey, schedule.ScheduleKey, schedule.Name, schedule.ScheduleKind switch { "interval" => AutomationScheduleKind.Interval, "daily" => AutomationScheduleKind.DailyLocalTime, "weekly" => AutomationScheduleKind.WeeklyLocalTime, _ => AutomationScheduleKind.Manual }, schedule.IntervalMinutes is { } m ? TimeSpan.FromMinutes(m) : null, TimeOnly.TryParse(schedule.RunAt, out TimeOnly t) ? t : null, schedule.DaysOfWeekMask), DateTimeOffset.UtcNow);
            await using SqliteCommand q = c.CreateCommand(); q.CommandText = "UPDATE AutomationPlanSchedules SET NextRunAt=$next,UpdatedAt=$at WHERE Id=$id"; q.Parameters.AddWithValueSafe("$next", (object?)next?.ToString("O") ?? DBNull.Value); q.Parameters.AddWithValueSafe("$at", Now()); q.Parameters.AddWithValueSafe("$id", schedule.Id); await q.ExecuteNonQueryAsync(token);
        }
    }
    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var c = new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite;Cache=Private");
        await c.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(c, SqliteOpenMode.ReadWrite, token, busyTimeoutOverrideMs: 5000);
        return c;
    }
}
