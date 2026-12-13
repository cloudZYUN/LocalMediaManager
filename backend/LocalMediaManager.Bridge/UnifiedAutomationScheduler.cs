using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed class UnifiedAutomationScheduler : BackgroundService
{
    private readonly AutomationPlanStore store;
    private readonly string owner = $"bridge-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private readonly ConcurrentDictionary<string, Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<long?>>> handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<IReadOnlyList<long>>>> batchHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, IReadOnlyList<long>> pendingBatchTaskIds = new();
    private readonly TimeSpan pollInterval;

    public UnifiedAutomationScheduler(AutomationPlanStore store, TimeSpan? pollInterval = null) { this.store = store; this.pollInterval = pollInterval ?? TimeSpan.FromSeconds(30); }
    public void RegisterHandler(string taskType, Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<long?>> handler) => handlers[taskType.Trim()] = handler ?? throw new ArgumentNullException(nameof(handler));
    public void RegisterBatchHandler(string taskType, Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<IReadOnlyList<long>>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string key = taskType.Trim();
        batchHandlers[key] = handler;
        handlers[key] = async (plan, schedule, token) =>
        {
            IReadOnlyList<long> ids = await handler(plan, schedule, token).ConfigureAwait(false);
            return ids.Count > 0 ? ids[0] : null;
        };
    }
    public Task RunOnceAsync(CancellationToken token = default) => TickAsync(token);

    public async Task<string> RunScheduleNowAsync(long planId, long scheduleId, CancellationToken token = default)
    {
        IReadOnlyList<AutomationPlan> plans = await store.ReadPlansAsync(token);
        AutomationPlan plan = plans.FirstOrDefault(p => p.Id == planId)
            ?? throw new KeyNotFoundException("自动化计划不存在。");
        if (!plan.IsBuiltIn || plan.TaskType.Equals("CustomCheck", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("自定义计划已停用，不支持手动执行。");
        AutomationSchedule schedule = plan.Schedules.FirstOrDefault(s => s.Id == scheduleId)
            ?? throw new KeyNotFoundException("自动化子调度不存在。");
        if (!handlers.TryGetValue(schedule.TaskType, out Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<long?>>? handler))
            throw new InvalidOperationException($"计划类型 {schedule.TaskType} 未注册执行器。");
        if (!await store.TryAcquireLeaseAsync(plan.Id, schedule.Id, owner, TimeSpan.FromMinutes(2), token))
            throw new InvalidOperationException("该定时计划正在执行中，请稍候再试。");

        string occurrenceKey = $"manual:{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        long runId = 0;
        try
        {
            runId = await store.StartRunAsync(plan.Id, schedule.Id, schedule.ScheduleKey, occurrenceKey, token);
        }
        catch
        {
            using CancellationTokenSource releaseTimeout = new(TimeSpan.FromSeconds(3));
            try { await store.ReleaseLeaseAsync(schedule.Id, owner, releaseTimeout.Token); } catch { }
            throw;
        }

        _ = Task.Run(async () =>
        {
            using CancellationTokenSource heartbeatStop = new();
            Task heartbeat = LeaseHeartbeatAsync(schedule.Id, heartbeatStop.Token);
            try
            {
                long? taskId;
                IReadOnlyList<long>? batchIds = null;
                try
                {
                    if (batchHandlers.TryGetValue(schedule.TaskType, out var batchHandler))
                    {
                        batchIds = await batchHandler(plan, schedule, CancellationToken.None);
                        taskId = batchIds.Count > 0 ? batchIds[0] : null;
                    }
                    else
                    {
                        taskId = await handler(plan, schedule, CancellationToken.None);
                    }
                }
                finally { heartbeatStop.Cancel(); try { await heartbeat; } catch (OperationCanceledException) { } }

                AutomationScheduleDefinition definition = ToDefinition(plan, schedule);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                DateTimeOffset? next = schedule.IsEnabled
                    ? (schedule.NextRunAt is { } existing && existing > now
                        ? existing
                        : AutomationSchedulerCore.GetNextOccurrence(definition, now, now))
                    : null;
                await store.FinishRunAsync(runId, "Completed", taskId, token: CancellationToken.None);
                if (batchIds is { Count: > 1 }) pendingBatchTaskIds[runId] = batchIds;
                await store.MarkScheduleDueAsync(schedule.Id, occurrenceKey, next, "Completed", taskId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                try
                {
                    await store.FinishRunAsync(runId, "Failed", error: ex.Message, token: CancellationToken.None);
                    await store.MarkScheduleDueAsync(schedule.Id, occurrenceKey, schedule.IsEnabled ? schedule.NextRunAt : null, "Failed", token: CancellationToken.None);
                }
                catch (Exception persistError) when (persistError is SqliteException or IOException)
                {
                    Console.Error.WriteLine($"AUTOMATION_MANUAL_RUN_PERSIST_FAILED: {persistError.Message}");
                }
            }
            finally
            {
                using CancellationTokenSource releaseTimeout = new(TimeSpan.FromSeconds(3));
                try { await store.ReleaseLeaseAsync(schedule.Id, owner, releaseTimeout.Token); }
                catch (Exception releaseError) { Console.Error.WriteLine($"AUTOMATION_LEASE_RELEASE_FAILED: {releaseError.Message}"); }
            }
        });

        return occurrenceKey;
    }

    private readonly WorkerErrorBackoff tickErrorBackoff = new("AUTOMATION_SCHEDULER_TICK_FAILED");
    private readonly WorkerErrorBackoff reconcileErrorBackoff = new("AUTOMATION_RECONCILE_FAILED");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(pollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
                tickErrorBackoff.Reset();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                _ = tickErrorBackoff.RecordFailure(error);
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task TickAsync(CancellationToken token)
    {
        try
        {
            await store.ReconcileCompletedTaskRunsAsync(token);
            foreach (KeyValuePair<long, IReadOnlyList<long>> pending in pendingBatchTaskIds.ToArray())
            {
                DateTimeOffset? completedAt = await store.TryReadBatchCompletionAsync(pending.Value, token);
                if (completedAt is { } finished)
                {
                    await store.UpdateRunFinishedAtAsync(pending.Key, finished, token);
                    pendingBatchTaskIds.TryRemove(pending.Key, out _);
                }
            }
            reconcileErrorBackoff.Reset();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            _ = reconcileErrorBackoff.RecordFailure(ex);
        }
        IReadOnlyList<AutomationPlan> plans;
        try { plans = await store.ReadPlansAsync(token); } catch (Exception ex) when (ex is SqliteException or IOException) { Console.Error.WriteLine($"AUTOMATION_SCHEDULER_READ_FAILED: {ex.Message}"); return; }
        foreach (AutomationPlan plan in plans.Where(p => p.IsEnabled))
        {
            // Full schedule gets first claim for shared full+incremental plans (library_scan and health_check).
            bool hasFullIncrementalPair = plan.PlanKey.Equals(AutomationSchedulerCore.LibraryScanPlanKey, StringComparison.OrdinalIgnoreCase)
                || plan.PlanKey.Equals(AutomationSchedulerCore.HealthCheckPlanKey, StringComparison.OrdinalIgnoreCase);
            AutomationSchedule? fullSchedule = hasFullIncrementalPair
                ? plan.Schedules.FirstOrDefault(s => s.ScheduleKey.Equals(AutomationSchedulerCore.FullScanScheduleKey, StringComparison.OrdinalIgnoreCase))
                : null;
            AutomationSchedule? incrementalSchedule = hasFullIncrementalPair
                ? plan.Schedules.FirstOrDefault(s => s.ScheduleKey.Equals(AutomationSchedulerCore.IncrementalScanScheduleKey, StringComparison.OrdinalIgnoreCase))
                : null;
            IEnumerable<AutomationSchedule> schedules = hasFullIncrementalPair
                ? plan.Schedules.OrderByDescending(s => s.ScheduleKey.Equals(AutomationSchedulerCore.FullScanScheduleKey, StringComparison.OrdinalIgnoreCase))
                : plan.Schedules;
            foreach (AutomationSchedule schedule in schedules.Where(s => s.IsEnabled))
            {
                if (!handlers.TryGetValue(schedule.TaskType, out Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<long?>>? handler)) continue;
                AutomationScheduleDefinition definition = ToDefinition(plan, schedule);
                if (fullSchedule is not null && schedule.ScheduleKey.Equals(AutomationSchedulerCore.IncrementalScanScheduleKey, StringComparison.OrdinalIgnoreCase))
                {
                    AutomationScheduleDefinition fullDefinition = ToDefinition(plan, fullSchedule);
                    AutomationTriggerDecision fullDecision = AutomationSchedulerCore.Evaluate(fullDefinition, new(plan.PlanKey, fullSchedule.ScheduleKey, plan.IsEnabled && fullSchedule.IsEnabled, fullSchedule.LastOccurrenceKey, fullSchedule.LastRunAt), DateTimeOffset.UtcNow);
                    if (fullDecision.ShouldTrigger) continue;
                }
                AutomationPlanState state = new(plan.PlanKey, schedule.ScheduleKey, plan.IsEnabled && schedule.IsEnabled, schedule.LastOccurrenceKey, schedule.LastRunAt);
                AutomationTriggerDecision decision = AutomationSchedulerCore.Evaluate(definition, state, DateTimeOffset.UtcNow);
                if (fullSchedule is not null
                    && fullSchedule.IsEnabled
                    && schedule.ScheduleKey.Equals(AutomationSchedulerCore.IncrementalScanScheduleKey, StringComparison.OrdinalIgnoreCase)
                    && decision.ShouldTrigger
                    && decision.ScheduledForUtc is { } incDue
                    && fullSchedule.LastRunAt is { } fullRanAt
                    && TimeZoneInfo.ConvertTime(fullRanAt, TimeZoneInfo.Local).Date == TimeZoneInfo.ConvertTime(incDue, TimeZoneInfo.Local).Date)
                {
                    continue;
                }
                if (!decision.ShouldTrigger || !await store.TryAcquireLeaseAsync(plan.Id, schedule.Id, owner, TimeSpan.FromMinutes(2), token)) continue;
                long runId = 0;
                try
                {
                    runId = await store.StartRunAsync(plan.Id, schedule.Id, schedule.ScheduleKey, decision.OccurrenceKey, token);
                    using CancellationTokenSource heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task heartbeat = LeaseHeartbeatAsync(schedule.Id, heartbeatStop.Token);
                    long? taskId;
                    IReadOnlyList<long>? batchIds = null;
                    try
                    {
                        if (batchHandlers.TryGetValue(schedule.TaskType, out var batchHandler))
                        {
                            batchIds = await batchHandler(plan, schedule, token);
                            taskId = batchIds.Count > 0 ? batchIds[0] : null;
                        }
                        else
                        {
                            taskId = await handler(plan, schedule, token);
                        }
                    }
                    finally { heartbeatStop.Cancel(); try { await heartbeat; } catch (OperationCanceledException) { } }
                    DateTimeOffset? next = AutomationSchedulerCore.GetNextOccurrence(definition, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                    await store.FinishRunAsync(runId, "Completed", taskId, token: token);
                    if (batchIds is { Count: > 1 }) pendingBatchTaskIds[runId] = batchIds;
                    await store.MarkScheduleDueAsync(schedule.Id, decision.OccurrenceKey, next, "Completed", taskId, token);
                    if (hasFullIncrementalPair
                        && schedule.ScheduleKey.Equals(AutomationSchedulerCore.FullScanScheduleKey, StringComparison.OrdinalIgnoreCase)
                        && incrementalSchedule is not null)
                    {
                        AutomationScheduleDefinition incDef = ToDefinition(plan, incrementalSchedule);
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        AutomationTriggerDecision incDecision = AutomationSchedulerCore.Evaluate(incDef, new(plan.PlanKey, incrementalSchedule.ScheduleKey, true, incrementalSchedule.LastOccurrenceKey, incrementalSchedule.LastRunAt), now);
                        DateTimeOffset? incNext = AutomationSchedulerCore.GetNextOccurrence(incDef, now, now);
                        if (!string.IsNullOrEmpty(incDecision.OccurrenceKey))
                            await store.MarkScheduleDueAsync(incrementalSchedule.Id, incDecision.OccurrenceKey, incNext, "SkippedByFull", taskId, token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    try {
                        if (runId != 0) await store.FinishRunAsync(runId, "Failed", error: ex.Message, token: token);
                        await store.MarkScheduleDueAsync(schedule.Id, decision.OccurrenceKey, AutomationSchedulerCore.GetNextOccurrence(definition, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), "Failed", token: token);
                    } catch (Exception persistError) when (persistError is SqliteException or IOException) {
                        Console.Error.WriteLine($"AUTOMATION_SCHEDULER_PERSIST_FAILED: {persistError.Message}");
                    }
                }
                finally
                {
                    using CancellationTokenSource releaseTimeout = new(TimeSpan.FromSeconds(3));
                    try { await store.ReleaseLeaseAsync(schedule.Id, owner, releaseTimeout.Token); }
                    catch (Exception releaseError) { Console.Error.WriteLine($"AUTOMATION_LEASE_RELEASE_FAILED: {releaseError.Message}"); }
                }
                if (hasFullIncrementalPair && schedule.ScheduleKey.Equals(AutomationSchedulerCore.FullScanScheduleKey, StringComparison.OrdinalIgnoreCase)) break;
            }
        }
    }

    private async Task LeaseHeartbeatAsync(long scheduleId, CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(30));
        try {
            while (await timer.WaitForNextTickAsync(token))
                if (!await store.RenewLeaseAsync(scheduleId, owner, TimeSpan.FromMinutes(2), token)) return;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Console.Error.WriteLine($"AUTOMATION_LEASE_RENEW_FAILED: {error.Message}"); }
    }

    private static AutomationScheduleDefinition ToDefinition(AutomationPlan plan, AutomationSchedule schedule)
    {
        AutomationScheduleKind kind = schedule.ScheduleKind switch { "interval" => AutomationScheduleKind.Interval, "daily" => AutomationScheduleKind.DailyLocalTime, "weekly" => AutomationScheduleKind.WeeklyLocalTime, _ => AutomationScheduleKind.Manual };
        TimeOnly? runAt = TimeOnly.TryParse(schedule.RunAt, out TimeOnly parsed) ? parsed : null;
        return new(plan.PlanKey, schedule.ScheduleKey, schedule.Name, kind, schedule.IntervalMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null, runAt, schedule.DaysOfWeekMask);
    }
}
