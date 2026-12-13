using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Adapts the existing library scan queue to the unified automation scheduler.
/// The adapter only enqueues scan tasks; the existing LibraryWorkflowService remains
/// the single owner of scan execution and file/database mutation.
/// </summary>
public sealed class LibraryScanAutomationHandler
{
    public const string PlanKey = AutomationSchedulerCore.LibraryScanPlanKey;
    public const string IncrementalScheduleKey = AutomationSchedulerCore.IncrementalScanScheduleKey;
    public const string FullScheduleKey = AutomationSchedulerCore.FullScanScheduleKey;

    private readonly string databasePath;
    private readonly LibraryWorkflowService libraries;

    public LibraryScanAutomationHandler(string databasePath, LibraryWorkflowService libraries)
    {
        this.databasePath = string.IsNullOrWhiteSpace(databasePath)
            ? throw new ArgumentException("必须提供隔离数据库路径。", nameof(databasePath))
            : databasePath;
        this.libraries = libraries ?? throw new ArgumentNullException(nameof(libraries));
    }

    /// <summary>
    /// Delegate shape accepted by UnifiedAutomationScheduler.RegisterHandler.
    /// </summary>
    public Task<long?> HandleAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(schedule);
        if (!plan.PlanKey.Equals(PlanKey, StringComparison.OrdinalIgnoreCase) ||
            !schedule.TaskType.Equals("LibraryScan", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自动扫描处理器收到的计划类型不正确。");

        bool fullScan = schedule.ScheduleKey.Equals(FullScheduleKey, StringComparison.OrdinalIgnoreCase);
        if (!fullScan && !schedule.ScheduleKey.Equals(IncrementalScheduleKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自动扫描处理器收到未知的扫描子调度。");

        return EnqueueEnabledLibrariesAsync(fullScan, token);
    }

    public async Task<IReadOnlyList<long>> HandleBatchAsync(AutomationPlan plan, AutomationSchedule schedule, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(schedule);
        if (!plan.PlanKey.Equals(PlanKey, StringComparison.OrdinalIgnoreCase) ||
            !schedule.TaskType.Equals("LibraryScan", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自动扫描处理器收到的计划类型不正确。");

        bool fullScan = schedule.ScheduleKey.Equals(FullScheduleKey, StringComparison.OrdinalIgnoreCase);
        if (!fullScan && !schedule.ScheduleKey.Equals(IncrementalScheduleKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("自动扫描处理器收到未知的扫描子调度。");

        return await EnqueueEnabledLibrariesBatchAsync(fullScan, token);
    }

    public Func<AutomationPlan, AutomationSchedule, CancellationToken, Task<long?>> AsSchedulerHandler()
        => HandleAsync;

    private async Task<long?> EnqueueEnabledLibrariesAsync(bool fullScan, CancellationToken token)
    {
        IReadOnlyList<long> taskIds = await EnqueueEnabledLibrariesBatchAsync(fullScan, token);
        return taskIds.Count > 0 ? taskIds[^1] : null;
    }

    private async Task<IReadOnlyList<long>> EnqueueEnabledLibrariesBatchAsync(bool fullScan, CancellationToken token)
    {
        IReadOnlyList<long> ids = await ReadEnabledLibraryIdsAsync(token);
        if (ids.Count == 0)
            throw new InvalidOperationException("没有启用的本地媒体库，自动扫描未创建任务（网盘媒体库由各自的定时扫描计划独立控制）。");

        var taskIds = new List<long>(ids.Count);
        foreach (long id in ids)
        {
            token.ThrowIfCancellationRequested();
            // Metadata synchronization has its own automation plan. Keeping this
            // false also preserves the user's separation between scan and sync.
            ScanLaunchResult launch = await libraries.StartScanAsync(id, new(FullScan: fullScan, AutoSync: false));
            taskIds.Add(launch.TaskId);
        }
        return taskIds;
    }

    private async Task<IReadOnlyList<long>> ReadEnabledLibraryIdsAsync(CancellationToken token)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Cache=Private");
        await connection.OpenAsync(token);
        bool hasStorageType = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "StorageType", token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = hasStorageType
            ? "SELECT Id FROM Libraries WHERE IsEnabled=1 AND COALESCE(StorageType,'local') NOT IN ('remote_cloud','cloud_mount') ORDER BY SortOrder,Id"
            : "SELECT Id FROM Libraries WHERE IsEnabled=1 ORDER BY SortOrder,Id";
        var ids = new List<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(reader.GetInt64(0));
        return ids;
    }
}
