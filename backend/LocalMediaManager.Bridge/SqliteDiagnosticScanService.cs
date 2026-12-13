using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record DiagnosticScanStatus(
    string State,
    string? SessionId,
    long? TaskId,
    string? ScanStatus,
    double? Progress,
    long? TotalItems,
    long? CompletedItems,
    bool EnvironmentVariableEnabled,
    string? Message,
    string? ExportFileName);

public sealed class SqliteDiagnosticScanService : IDisposable
{
    private readonly object gate = new();
    private readonly string databasePath;
    private readonly LibraryWorkflowService libraries;
    private readonly PerformanceDiagnosticsService performance;
    private CancellationTokenSource? monitorCancellation;
    private bool ownsPerformanceSession;
    private DiagnosticScanStatus status = new("Idle", null, null, null, null, null, null, SqliteLockDiagnostics.EnvironmentEnabled, null, null);

    public SqliteDiagnosticScanService(string databasePath, LibraryWorkflowService libraries, PerformanceDiagnosticsService performance)
    {
        this.databasePath = databasePath;
        this.libraries = libraries;
        this.performance = performance;
    }

    public DiagnosticScanStatus Status()
    {
        lock (gate) return status with { EnvironmentVariableEnabled = SqliteLockDiagnostics.EnvironmentEnabled };
    }

    public async Task<DiagnosticScanStatus> StartAsync(long libraryId, CancellationToken token = default)
    {
        (long TaskId, string Status)? activeScan = await ReadActiveScanAsync(token);
        lock (gate)
        {
            if (status.State is "Starting" or "Running")
                throw new InvalidOperationException("诊断扫描已经在进行中。请等待当前扫描结束。");
            if (activeScan is not null)
                throw new InvalidOperationException($"已有媒体库扫描正在进行（任务 #{activeScan.Value.TaskId}，状态：{activeScan.Value.Status}），本次诊断扫描未启动。请等待该扫描结束后重试。");
            status = new("Starting", null, null, null, null, null, null, SqliteLockDiagnostics.EnvironmentEnabled, "正在创建诊断 Session。", null);
        }

        string sessionId = string.Empty;
        try
        {
            bool reusePerformanceSession = performance.Enabled;
            PerformanceSessionInfo session = reusePerformanceSession
                ? performance.Status()
                : await performance.StartAsync(new("web", ProductVersion.Current, null, null), token);
            sessionId = session.SessionId;
            ownsPerformanceSession = !reusePerformanceSession;
            SqliteLockDiagnostics.BeginRuntimeSession(sessionId);
            ScanLaunchResult launch = await libraries.StartScanAsync(libraryId, new(FullScan: true, AutoSync: true));
            lock (gate)
                status = new("Running", sessionId, launch.TaskId, launch.Status, 0, 0, 0, SqliteLockDiagnostics.EnvironmentEnabled,
                    "诊断扫描进行中。", null);
            monitorCancellation = new CancellationTokenSource();
            _ = MonitorAsync(sessionId, launch.TaskId, monitorCancellation.Token);
            return Status();
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                SqliteLockDiagnostics.EndRuntimeSession(sessionId);
                if (ownsPerformanceSession) performance.Stop();
            }
            ownsPerformanceSession = false;
            lock (gate) status = new("Failed", sessionId, null, null, null, null, null, SqliteLockDiagnostics.EnvironmentEnabled, "诊断扫描启动失败。", null);
            throw;
        }
    }

    private async Task MonitorAsync(string sessionId, long taskId, CancellationToken token)
    {
        string finalState = "Failed";
        string? scanStatus = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                TaskProgress progress = await ReadTaskStatusAsync(taskId, token);
                scanStatus = progress.Status;
                lock (gate) status = status with { ScanStatus = progress.Status, Progress = progress.Progress, TotalItems = progress.TotalItems, CompletedItems = progress.CompletedItems };
                if (scanStatus is "Completed" or "CompletedWithErrors" or "CompletedWithWarnings" or "Failed" or "Cancelled")
                {
                    finalState = scanStatus == "Cancelled" ? "Cancelled" : scanStatus.StartsWith("Completed", StringComparison.Ordinal) ? "Completed" : "Failed";
                    break;
                }
                await Task.Delay(500, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            finalState = "Failed";
            scanStatus = "Unknown";
            lock (gate) status = new("Failed", sessionId, taskId, scanStatus, null, null, null, SqliteLockDiagnostics.EnvironmentEnabled, $"诊断状态读取失败：{error.Message}", null);
        }
        finally
        {
            SqliteLockDiagnostics.EndRuntimeSession(sessionId);
            PerformanceSessionInfo stopped = ownsPerformanceSession ? performance.Stop() : performance.Status();
            ownsPerformanceSession = false;
            lock (gate)
                status = new(finalState, sessionId, taskId, scanStatus, status.Progress, status.TotalItems, status.CompletedItems, SqliteLockDiagnostics.EnvironmentEnabled,
                    finalState == "Completed" ? "扫描完成，诊断已自动停止。" : "扫描已结束，诊断已自动停止。", stopped.SessionId);
        }
    }

    private async Task<TaskProgress> ReadTaskStatusAsync(long taskId, CancellationToken token)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status,Progress,TotalItems,CompletedItems FROM Tasks WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", taskId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return new("Unknown", 0, 0, 0);
        return new(reader.GetString(0), reader.GetDouble(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    private async Task<(long TaskId, string Status)?> ReadActiveScanAsync(CancellationToken token)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Status FROM Tasks WHERE TaskType='Scan' AND Status IN ('Preparing','Running') ORDER BY Id LIMIT 1";
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetInt64(0), reader.GetString(1)) : null;
    }

    public void Dispose()
    {
        string? sessionId;
        lock (gate)
        {
            sessionId = status.SessionId;
            if (status.State is "Starting" or "Running")
                status = status with { State = "Interrupted", Message = "Server 进程已停止，诊断 Session 被中断。" };
        }
        monitorCancellation?.Cancel();
        if (!string.IsNullOrWhiteSpace(sessionId)) SqliteLockDiagnostics.EndRuntimeSession(sessionId);
    }

    private sealed record TaskProgress(string Status, double Progress, long TotalItems, long CompletedItems);
}
