using System.Globalization;

namespace LocalMediaManager.Bridge;

public enum AutomationScheduleKind { Interval, DailyLocalTime, WeeklyLocalTime, Manual }

public sealed record AutomationPlanDefinition(string PlanKey, string Name, string Description, string TaskType, bool IsBuiltIn, bool DefaultEnabled);

public sealed record AutomationScheduleDefinition(string PlanKey, string ScheduleKey, string Name, AutomationScheduleKind ScheduleKind, TimeSpan? Interval, TimeOnly? RunAt, int DaysOfWeekMask);

public sealed record AutomationPlanState(string PlanKey, string ScheduleKey, bool IsEnabled, string? LastOccurrenceKey, DateTimeOffset? LastTriggeredUtc);

public sealed record AutomationTriggerDecision(bool ShouldTrigger, string PlanKey, string ScheduleKey, string OccurrenceKey, DateTimeOffset? ScheduledForUtc, string Reason);

public sealed record AutomationLease(string PlanKey, string ScheduleKey, string LeaseOwner, string LeaseToken, DateTimeOffset AcquiredAtUtc, DateTimeOffset ExpiresAtUtc);

public sealed record AutomationLeaseDecision(bool Acquired, AutomationLease? Lease, string Reason);

/// <summary>Pure scheduling rules. Unified failure retry is intentionally absent.</summary>
public static class AutomationSchedulerCore
{
    public const string LibraryScanPlanKey = "library_scan";
    public const string IncrementalScanScheduleKey = "incremental";
    public const string FullScanScheduleKey = "full";
    public const string MetadataSyncPlanKey = "metadata_sync";
    public const string DatabaseBackupPlanKey = "database_backup";
    public const string CleanupPlanKey = "cleanup";
    public const string HealthCheckPlanKey = "health_check";
    public const string ActorProfileCompletePlanKey = "actor_profile_complete";
    public const string ActorHealthAuditPlanKey = "actor_health_audit";
    public const string SmartAutoTagPlanKey = "smart_auto_tag";
    public const string OrphanResourceScanPlanKey = "orphan_resource_scan";
    public const string MissingScreenshotBackfillPlanKey = "missing_screenshot_backfill";

    public static IReadOnlyList<AutomationPlanDefinition> BuiltInPlans { get; } =
    [
        new(LibraryScanPlanKey, "媒体库自动扫描", "增量和全库扫描由同一计划管理。", "LibraryScan", true, true),
        new(MetadataSyncPlanKey, "元数据自动同步", "定期同步需要更新的影片元数据。", "MetadataSync", true, true),
        new(DatabaseBackupPlanKey, "数据库自动备份", "每天创建并校验数据库备份。", "DatabaseBackup", true, true),
        new(CleanupPlanKey, "自动清理", "按固定规则清理过期任务记录、30 天历史日志、过期报告及残留临时文件。", "Cleanup", true, true),
        new(HealthCheckPlanKey, "媒体库健康检查", "按顺序检查媒体、资料、图片、路径和任务状态，只记录问题。", "HealthCheck", true, true),
        new(ActorProfileCompletePlanKey, "演员资料与头像自动补全", "定期从 Amane、MetaTube 和 JavBus 补全缺失的演员资料与头像。", "ActorProfileComplete", true, true),
        new(ActorHealthAuditPlanKey, "演员健康自动体检", "每天只读检测高置信重复演员、异常串并乱码、跨库误关联与异常废卡并记入任务中心，绝不自动修改或删除数据。", "ActorHealthAudit", true, true),
        new(SmartAutoTagPlanKey, "自定义标签自动补全", "扫描文件名后缀与同目录外挂字幕，自动补打字幕 / AI-破解 / 无码 / 有码标签，尊重人工纠错记忆。", "SmartAutoTag", true, false),
        new(OrphanResourceScanPlanKey, "孤立资源自动扫描", "定期只读扫描孤立资源与未引用文件并刷新首页统计，不自动删除任何文件。", "OrphanResourceScan", true, true),
        new(MissingScreenshotBackfillPlanKey, "缺失截图自动补全", "为缺少截图的影片自动分批抽取最佳截图；普通/文件夹库缺封面时自动设为封面，标准库不覆盖海报。", "MissingScreenshotBackfill", true, true),
    ];

    public static IReadOnlyList<AutomationScheduleDefinition> BuiltInSchedules { get; } =
    [
        new(LibraryScanPlanKey, IncrementalScanScheduleKey, "增量扫描", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(1, 30), 127),
        new(LibraryScanPlanKey, FullScanScheduleKey, "全库扫描", AutomationScheduleKind.WeeklyLocalTime, null, new TimeOnly(1, 30), 64),
        new(MetadataSyncPlanKey, "default", "元数据同步", AutomationScheduleKind.WeeklyLocalTime, null, new TimeOnly(1, 35), 1),
        new(DatabaseBackupPlanKey, "default", "数据库备份", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(10, 0), 127),
        new(CleanupPlanKey, "default", "自动清理", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(1, 5), 127),
        new(HealthCheckPlanKey, "incremental", "增量健康检查", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(1, 40), 127),
        new(HealthCheckPlanKey, "full", "全量健康检查", AutomationScheduleKind.WeeklyLocalTime, null, new TimeOnly(1, 40), 64),
        new(ActorProfileCompletePlanKey, "default", "补全缺失演员资料与头像", AutomationScheduleKind.WeeklyLocalTime, null, new TimeOnly(1, 20), 64),
        new(ActorHealthAuditPlanKey, "default", "只读体检演员健康状态", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(1, 32), 127),
        new(SmartAutoTagPlanKey, "default", "智能补全自定义标签", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(1, 25), 127),
        new(OrphanResourceScanPlanKey, "default", "只读扫描孤立资源", AutomationScheduleKind.WeeklyLocalTime, null, new TimeOnly(1, 15), 64),
        new(MissingScreenshotBackfillPlanKey, "default", "分批补全缺失截图与封面", AutomationScheduleKind.DailyLocalTime, null, new TimeOnly(1, 45), 127),
    ];

    public static AutomationPlanDefinition? FindBuiltIn(string key) => BuiltInPlans.FirstOrDefault(p => string.Equals(p.PlanKey, key, StringComparison.OrdinalIgnoreCase));
    public static AutomationScheduleDefinition? FindBuiltInSchedule(string planKey, string scheduleKey) => BuiltInSchedules.FirstOrDefault(p => string.Equals(p.PlanKey, planKey, StringComparison.OrdinalIgnoreCase) && string.Equals(p.ScheduleKey, scheduleKey, StringComparison.OrdinalIgnoreCase));

    public static AutomationTriggerDecision Evaluate(AutomationScheduleDefinition schedule, AutomationPlanState state, DateTimeOffset nowUtc, TimeZoneInfo? timeZone = null)
    {
        DateTimeOffset now = nowUtc.ToUniversalTime();
        if (!state.IsEnabled) return NotDue(schedule, "DISABLED");
        if (schedule.ScheduleKind == AutomationScheduleKind.Manual) return NotDue(schedule, "MANUAL");
        DateTimeOffset? scheduled = GetMostRecentOccurrence(schedule, now, timeZone ?? TimeZoneInfo.Local);
        if (scheduled is null) return NotDue(schedule, "NO_OCCURRENCE");
        DateTimeOffset dueAt = scheduled.Value.ToUniversalTime();
        string occurrenceKey = BuildOccurrenceKey(schedule.PlanKey, schedule.ScheduleKey, dueAt);
        if (string.Equals(state.LastOccurrenceKey, occurrenceKey, StringComparison.Ordinal)) return new(false, schedule.PlanKey, schedule.ScheduleKey, occurrenceKey, dueAt, "DUPLICATE_OCCURRENCE");
        if (state.LastTriggeredUtc is { } last && last.ToUniversalTime() >= dueAt) return new(false, schedule.PlanKey, schedule.ScheduleKey, occurrenceKey, dueAt, "ALREADY_TRIGGERED");
        return new(true, schedule.PlanKey, schedule.ScheduleKey, occurrenceKey, dueAt, "DUE");
    }

    public static DateTimeOffset? GetNextOccurrence(AutomationScheduleDefinition schedule, DateTimeOffset nowUtc, DateTimeOffset? lastTriggeredUtc = null, TimeZoneInfo? timeZone = null)
    {
        DateTimeOffset now = nowUtc.ToUniversalTime();
        TimeZoneInfo zone = timeZone ?? TimeZoneInfo.Local;
        if (schedule.ScheduleKind == AutomationScheduleKind.Manual) return null;
        if (schedule.ScheduleKind == AutomationScheduleKind.Interval)
        {
            TimeSpan interval = schedule.Interval.GetValueOrDefault();
            if (interval <= TimeSpan.Zero) return null;
            DateTimeOffset next = (lastTriggeredUtc?.ToUniversalTime() ?? now) + interval;
            return next > now ? next : now + interval;
        }
        if (schedule.RunAt is null) return null;
        DateTime localNow = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        for (int dayOffset = 0; dayOffset <= 8; dayOffset++)
        {
            DateTime date = localNow.Date.AddDays(dayOffset);
            if (!IsDayEnabled(schedule, date.DayOfWeek)) continue;
            DateTimeOffset candidate = ConvertLocalToUtc(date.Add(schedule.RunAt.Value.ToTimeSpan()), zone);
            if (candidate > now) return candidate;
        }
        return null;
    }

    public static AutomationLeaseDecision AcquireLease(AutomationLease? current, string planKey, string scheduleKey, string owner, DateTimeOffset nowUtc, TimeSpan duration, string? token = null)
    {
        if (string.IsNullOrWhiteSpace(planKey) || string.IsNullOrWhiteSpace(scheduleKey) || string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("计划、子调度和租约所有者不能为空。");
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        DateTimeOffset now = nowUtc.ToUniversalTime();
        if (current is not null && current.ExpiresAtUtc.ToUniversalTime() > now) return new(false, current, "LEASE_HELD");
        return new(true, new AutomationLease(planKey.Trim(), scheduleKey.Trim(), owner.Trim(), string.IsNullOrWhiteSpace(token) ? Guid.NewGuid().ToString("N") : token.Trim(), now, now + duration), current is null ? "LEASE_ACQUIRED" : "LEASE_RECLAIMED");
    }

    public static string BuildOccurrenceKey(string planKey, string scheduleKey, DateTimeOffset scheduledForUtc) => $"{planKey.Trim().ToLowerInvariant()}:{scheduleKey.Trim().ToLowerInvariant()}:{scheduledForUtc.ToUniversalTime().UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    private static AutomationTriggerDecision NotDue(AutomationScheduleDefinition schedule, string reason) => new(false, schedule.PlanKey, schedule.ScheduleKey, string.Empty, null, reason);
    private static DateTimeOffset? GetMostRecentOccurrence(AutomationScheduleDefinition schedule, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        if (schedule.ScheduleKind == AutomationScheduleKind.Interval)
        {
            TimeSpan interval = schedule.Interval.GetValueOrDefault();
            if (interval <= TimeSpan.Zero) return null;
            long ticks = nowUtc.UtcTicks - nowUtc.UtcTicks % interval.Ticks;
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        if (schedule.RunAt is null) return null;
        DateTime localNow = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        for (int dayOffset = 0; dayOffset <= 8; dayOffset++)
        {
            DateTime date = localNow.Date.AddDays(-dayOffset);
            if (!IsDayEnabled(schedule, date.DayOfWeek)) continue;
            DateTimeOffset candidate = ConvertLocalToUtc(date.Add(schedule.RunAt.Value.ToTimeSpan()), zone);
            if (candidate <= nowUtc) return candidate;
        }
        return null;
    }
    private static bool IsDayEnabled(AutomationScheduleDefinition schedule, DayOfWeek day) => schedule.ScheduleKind == AutomationScheduleKind.DailyLocalTime || (schedule.DaysOfWeekMask & (day == DayOfWeek.Sunday ? 64 : 1 << ((int)day - 1))) != 0;
    private static DateTimeOffset ConvertLocalToUtc(DateTime local, TimeZoneInfo zone)
    {
        DateTime unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        if (zone.IsAmbiguousTime(unspecified)) return new DateTimeOffset(unspecified, zone.GetAmbiguousTimeOffsets(unspecified).Min()).ToUniversalTime();
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), TimeSpan.Zero);
    }
}
