using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Keeps interactive requests ahead of automatic maintenance work.
/// Background workers wait before claiming new work and back off when a
/// foreground request is active. It is intentionally process-local: SQLite
/// remains the source of truth and no task is discarded or permanently paused.
/// </summary>
internal static class SqlitePriority
{
    private const int QuietWindowMilliseconds = 750;
    private const int BackgroundPollMilliseconds = 100;
    private const int MaximumBackgroundDeferralMilliseconds = 2000;
    private const int MaximumCpuBackgroundDeferralMilliseconds = 4000;
    internal const int ReadOnlyBusyTimeoutMilliseconds = 750;
    private const int BackgroundWriteBusyTimeoutMilliseconds = 250;
    private const int ForegroundWriteBusyTimeoutMilliseconds = 750;
    private const long JournalSizeLimitBytes = 67_108_864; // 64 MiB
    private static readonly long MmapSizeBytes = ResolveMmapSizeBytes();
    private static readonly ConditionalWeakTable<SQLitePCL.sqlite3, HandleState> ConfiguredHandles = new();
    private static readonly AsyncLocal<bool> foregroundRequestContext = new();
    private static int foregroundRequests;
    private static long quietUntil;

    private static long ResolveMmapSizeBytes()
    {
        string? raw = Environment.GetEnvironmentVariable("LMM_SQLITE_MMAP_BYTES");
        if (!string.IsNullOrWhiteSpace(raw) && long.TryParse(raw.Trim(), out long parsed))
            return Math.Clamp(parsed, 0, 1_073_741_824);
        // Enable 256 MiB mmap by default on 64-bit Linux (NAS/Docker) where
        // unlinking mmap'd files works cleanly; keep 0 on Windows unless opted in
        // so desktop/test temp-file cleanup never hits mapped-file locks.
        return !OperatingSystem.IsWindows() && Environment.Is64BitProcess ? 268_435_456 : 0;
    }

    internal static IDisposable EnterForeground()
    {
        Interlocked.Increment(ref foregroundRequests);
        Volatile.Write(ref quietUntil, Environment.TickCount64 + QuietWindowMilliseconds);
        bool previous = foregroundRequestContext.Value;
        foregroundRequestContext.Value = true;
        return new ForegroundLease(previous);
    }

    internal static bool IsForegroundRequestContext => foregroundRequestContext.Value;

    internal static bool ForegroundActive
        => Volatile.Read(ref foregroundRequests) > 0 || Environment.TickCount64 < Volatile.Read(ref quietUntil);

    internal static async Task WaitForBackgroundTurnAsync(CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        long deadline = Environment.TickCount64 + MaximumBackgroundDeferralMilliseconds;
        while (ForegroundActive && Environment.TickCount64 < deadline)
            await Task.Delay(BackgroundPollMilliseconds, token);
        double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsed >= BackgroundPollMilliseconds && PerformanceDiagnosticsRuntime.Service?.Enabled == true)
            PerformanceDiagnosticsRuntime.Service.Record("Database", "SQLite", "TASK_QUEUE_WAIT", elapsed,
                "Deferred", null, new Dictionary<string, object?> { ["queue"] = "background-sqlite" });
    }

    internal static async Task WaitForCpuBackgroundTurnAsync(CancellationToken token)
    {
        if (!ForegroundActive) return;
        long started = Stopwatch.GetTimestamp();
        long deadline = Environment.TickCount64 + MaximumCpuBackgroundDeferralMilliseconds;
        while (ForegroundActive && Environment.TickCount64 < deadline)
            await Task.Delay(BackgroundPollMilliseconds, token);
        double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsed >= BackgroundPollMilliseconds && PerformanceDiagnosticsRuntime.Service?.Enabled == true)
            PerformanceDiagnosticsRuntime.Service.Record("Database", "CPU", "BACKGROUND_YIELD", elapsed,
                "Deferred", null, new Dictionary<string, object?> { ["queue"] = "background-cpu" });
    }

    internal static Task ConfigureConnectionAsync(SqliteConnection connection, SqliteOpenMode mode,
        CancellationToken token = default, IReadOnlyDictionary<string, object?>? diagnostics = null) =>
        ConfigureCoreAsync(connection, mode,
            mode == SqliteOpenMode.ReadOnly ? ReadOnlyBusyTimeoutMilliseconds : BackgroundWriteBusyTimeoutMilliseconds,
            token, diagnostics);

    internal static Task ConfigureForegroundConnectionAsync(SqliteConnection connection,
        SqliteOpenMode mode, CancellationToken token = default, int? busyTimeoutOverrideMs = null) =>
        ConfigureCoreAsync(connection, mode,
            busyTimeoutOverrideMs ?? (mode == SqliteOpenMode.ReadOnly ? ReadOnlyBusyTimeoutMilliseconds : ForegroundWriteBusyTimeoutMilliseconds),
            token, diagnostics: null);

    private static async Task ConfigureCoreAsync(SqliteConnection connection, SqliteOpenMode mode,
        int busyTimeoutMs, CancellationToken token, IReadOnlyDictionary<string, object?>? diagnostics)
    {
        // A short bounded timeout prevents a maintenance writer from making
        // an interactive request wait for seconds. Worker-level retry handles
        // SQLITE_BUSY; reads get a small grace period and are retried by the
        // caller where the operation is naturally repeatable.
        bool recordDiagnostics = diagnostics is not null && PerformanceDiagnosticsRuntime.Service?.Enabled == true;
        long started = recordDiagnostics ? Stopwatch.GetTimestamp() : 0;
        if (recordDiagnostics)
            PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_PRAGMA_START", 0, "Started", null, diagnostics);
        try {
            if (TryConfigureNativeHandle(connection, mode, busyTimeoutMs)) {
                if (recordDiagnostics)
                    PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_PRAGMA_END",
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds, "Success", null, diagnostics);
                return;
            }
            await using SqliteCommand command = connection.CreateCommand();
            // Keep the read-only value below 1000 ms. The bundled Linux e_sqlite3
            // busy handler sleeps in whole seconds, so any value >= 1000 turns a
            // millisecond WAL collision into a fixed one-second stall.
            command.CommandText = mode == SqliteOpenMode.ReadOnly
                ? $"PRAGMA busy_timeout={busyTimeoutMs}; PRAGMA temp_store=MEMORY;"
                : $"PRAGMA foreign_keys=ON; PRAGMA busy_timeout={busyTimeoutMs}; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;";
            await command.ExecuteNonQueryAsync(token);
            if (recordDiagnostics)
                PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_PRAGMA_END",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, "Success", null, diagnostics);
        } catch {
            if (recordDiagnostics)
                PerformanceDiagnosticsRuntime.Service!.Record("Image", "Database", "SQLITE_PRAGMA_END",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, "Error", null, diagnostics);
            throw;
        }
    }

    private static bool TryConfigureNativeHandle(SqliteConnection connection, SqliteOpenMode mode, int busyTimeoutMs)
    {
        // Execute persistent per-connection PRAGMAs once per physical pooled handle
        // using SQLitePCL.raw with busy_timeout=0 so Microsoft.Data.Sqlite's
        // managed retry loop never stalls if another connection holds BEGIN EXCLUSIVE.
        try {
            SQLitePCL.sqlite3? handle = connection.Handle;
            if (handle is null || handle.IsInvalid || handle.IsClosed) return false;
            int modeTag = mode == SqliteOpenMode.ReadOnly ? 1 : 2;
            HandleState state = ConfiguredHandles.GetOrCreateValue(handle);
            if (Volatile.Read(ref state.ConfiguredMode) != modeTag) {
                _ = SQLitePCL.raw.sqlite3_busy_timeout(handle, 0);
                string coreSql = mode == SqliteOpenMode.ReadOnly
                    ? "PRAGMA cache_size=-8192; PRAGMA temp_store=MEMORY;"
                    : "PRAGMA cache_size=-16384; PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=ON; PRAGMA synchronous=NORMAL;";
                int rc = SQLitePCL.raw.sqlite3_exec(handle, coreSql);
                if (rc != SQLitePCL.raw.SQLITE_OK) {
                    _ = SQLitePCL.raw.sqlite3_busy_timeout(handle, busyTimeoutMs);
                    return false;
                }
                if (mode != SqliteOpenMode.ReadOnly)
                    _ = SQLitePCL.raw.sqlite3_exec(handle, $"PRAGMA journal_size_limit={JournalSizeLimitBytes};");
                if (MmapSizeBytes > 0)
                    _ = SQLitePCL.raw.sqlite3_exec(handle, $"PRAGMA mmap_size={MmapSizeBytes};");
                Volatile.Write(ref state.ConfiguredMode, modeTag);
            }
            // Always set busy_timeout (nanosecond in-memory C setter) because pooling
            // or previous checkout modes may differ in timeout value.
            _ = SQLitePCL.raw.sqlite3_busy_timeout(handle, busyTimeoutMs);
            return true;
        } catch (ObjectDisposedException) {
            return false;
        }
    }

    internal static async Task<SqliteConnection> OpenAsync(
        string databasePath,
        SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate,
        CancellationToken token = default,
        bool foreground = false,
        int? busyTimeoutOverrideMs = null,
        bool pooling = true)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            Pooling = pooling,
        }.ToString());
        await connection.OpenAsync(token);
        if (foreground)
            await ConfigureForegroundConnectionAsync(connection, mode, token, busyTimeoutOverrideMs);
        else
            await ConfigureConnectionAsync(connection, mode, token);
        return connection;
    }

    internal static Task<SqliteConnection> OpenReadOnlyAsync(
        string databasePath,
        CancellationToken token = default,
        bool foreground = false,
        bool pooling = true) =>
        OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token, foreground, pooling: pooling);

    internal static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken token = default,
        SqliteTransaction? transaction = null)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1";
        command.Parameters.AddWithValueSafe("$name", tableName);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    internal static async Task<bool> ColumnExistsAsync(
        SqliteConnection connection,
        string tableName,
        string columnName,
        CancellationToken token = default,
        SqliteTransaction? transaction = null)
    {
        if (!await TableExistsAsync(connection, tableName, token, transaction))
            return false;
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE lower(name)=lower($column) LIMIT 1";
        command.Parameters.AddWithValueSafe("$table", tableName);
        command.Parameters.AddWithValueSafe("$column", columnName);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    internal static long ComputeDatabaseTicksStamp(string databasePath) =>
        new[] { databasePath, databasePath + "-wal", databasePath + "-shm" }
            .Where(File.Exists)
            .Select(File.GetLastWriteTimeUtc)
            .Select(value => value.Ticks)
            .DefaultIfEmpty(0)
            .Max();

    internal static string ComputeDatabaseFileStamp(string databasePath)
    {
        static string Part(string filePath)
        {
            try {
                var info = new FileInfo(filePath);
                return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "0";
            } catch {
                return "0";
            }
        }
        return $"{Part(databasePath)}|{Part(databasePath + "-wal")}";
    }

    internal static async Task TryOptimizeAndCheckpointAsync(string databasePath, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return;
        try {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 2
            }.ToString());
            await connection.OpenAsync(token);
            await ConfigureCoreAsync(connection, SqliteOpenMode.ReadWrite, 500, token, diagnostics: null);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA optimize; PRAGMA wal_checkpoint(PASSIVE);";
            await command.ExecuteNonQueryAsync(token);
        } catch { /* best-effort maintenance; never fail shutdown or idle tasks */ }
    }

    private sealed class HandleState
    {
        public int ConfiguredMode;
    }

    private sealed class ForegroundLease(bool previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            foregroundRequestContext.Value = previous;
            Interlocked.Decrement(ref foregroundRequests);
            Volatile.Write(ref quietUntil, Environment.TickCount64 + QuietWindowMilliseconds);
        }
    }
}
