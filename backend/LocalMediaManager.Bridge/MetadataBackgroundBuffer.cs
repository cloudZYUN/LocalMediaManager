using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record BufferedMetadataResult(
    long TaskId, SyncMovie Movie, ProviderMetadata Metadata, PreparedFiles Files,
    bool Overwrite, string BaseUpdatedAt, bool ForceUpdateCode = false, string ScrapeStatus = "complete",
    string? PlaceholderTitle = null);

/// <summary>
/// Durable, bounded hand-off for completed background metadata work. Only this
/// service writes BackgroundBuffer.db; applying a result is serialized by MainWriter.
/// </summary>
public sealed class MetadataBackgroundBufferService : BackgroundService
{
    internal static Action<string>? TestEventSink { get; set; }
    internal static bool DiagnosticsEnabled { get; set; }
    private const int Capacity = 64;
    private const int MaxRecoveryAttempts = 3;
    private readonly string bufferPath;
    private readonly MetadataWriteService writer;
    private readonly MainWriter mainWriter;
    private readonly Channel<string> queue = Channel.CreateBounded<string>(new BoundedChannelOptions(Capacity) {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false,
    });
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> completions = new();
    private readonly ConcurrentDictionary<string, BufferedMetadataResult> pendingResults = new();

    public MetadataBackgroundBufferService(string databasePath, MetadataWriteService writer, MainWriter mainWriter)
    {
        string directory = Path.GetDirectoryName(databasePath) ?? throw new InvalidOperationException("Database directory is unavailable.");
        bufferPath = Path.Combine(directory, "BackgroundBuffer.db");
        this.writer = writer;
        this.mainWriter = mainWriter;
    }

    public int PendingCount => queue.Reader.Count;

    public async Task<string> EnqueueAndWaitAsync(BufferedMetadataResult result, CancellationToken token)
    {
        string id = $"{result.TaskId}:{Guid.NewGuid():N}";
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        completions[id] = completion;
        bool queued = false;
        try
        {
            pendingResults[id] = result;
            await queue.Writer.WriteAsync(id, token);
            queued = true;
            return await completion.Task.WaitAsync(token);
        }
        finally
        {
            completions.TryRemove(id, out _);
            if (!queued) pendingResults.TryRemove(id, out _);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SqliteConnection? connection = null;
        try
        {
            connection = await InitializeAndOpenAsync(stoppingToken);
            // Process recovered rows directly instead of writing them into the
            // capacity-64 bounded channel before the reader starts (which would
            // deadlock startup whenever >64 rows remained from prior crashes).
            foreach (string recoveredId in await ReadPendingIdsAsync(connection, stoppingToken))
            {
                if (stoppingToken.IsCancellationRequested) break;
                connection = await EnsureOpenAsync(connection, stoppingToken);
                await ProcessOneAsync(connection, recoveredId, fromRecovery: true, stoppingToken);
            }

            await foreach (string id in queue.Reader.ReadAllAsync(stoppingToken))
            {
                connection = await EnsureOpenAsync(connection, stoppingToken);
                await ProcessOneAsync(connection, id, fromRecovery: false, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            if (connection is not null) await connection.DisposeAsync();
        }
    }

    private async Task ProcessOneAsync(SqliteConnection connection, string id, bool fromRecovery, CancellationToken stoppingToken)
    {
        try
        {
            BufferedMetadataResult result = pendingResults.TryGetValue(id, out BufferedMetadataResult? memory)
                ? memory
                : await ReadPendingAsync(connection, id, stoppingToken) ?? throw new InvalidOperationException("Buffered metadata result is missing.");
            if (!fromRecovery || memory is not null)
                await PersistAsync(connection, id, result, stoppingToken);
            Emit($"MAINWRITER_WAIT taskId={result.TaskId} timestamp={DateTimeOffset.UtcNow:O}");
            string summary = await mainWriter.ExecuteBackgroundAsync(ct => writer.ApplyAsync(
                result.TaskId, result.Movie, result.Metadata, result.Files, result.Overwrite, ct,
                forceUpdateCode: result.ForceUpdateCode, scrapeStatus: result.ScrapeStatus,
                placeholderTitle: result.PlaceholderTitle), stoppingToken,
                $"buffer-task-{result.TaskId}");
            Emit($"MAINWRITER_TX taskId={result.TaskId} timestamp={DateTimeOffset.UtcNow:O}");
            await DeleteAsync(connection, id, stoppingToken);
            pendingResults.TryRemove(id, out _);
            if (completions.TryRemove(id, out TaskCompletionSource<string>? completion)) completion.TrySetResult(summary);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Always evict the in-memory payload so failed tasks cannot leak RAM.
            pendingResults.TryRemove(id, out _);
            bool callerNotified = completions.TryRemove(id, out TaskCompletionSource<string>? completion);
            if (callerNotified) completion!.TrySetException(error);
            try
            {
                // When the live sync worker is notified, it cleans up temporary/newly created
                // files and marks the task failed; delete the buffer row too so a later restart
                // cannot commit ghost DB rows pointing to deleted files.
                bool terminal = callerNotified || error is KeyNotFoundException or InvalidOperationException or JsonException
                    or MediaDeletionConflictException or ArgumentException;
                int attempts = terminal ? MaxRecoveryAttempts : await IncrementAttemptAsync(connection, id, CancellationToken.None);
                if (terminal || attempts >= MaxRecoveryAttempts)
                {
                    await DeleteAsync(connection, id, CancellationToken.None);
                    if (!callerNotified)
                        Console.Error.WriteLine($"MetadataBackgroundBuffer dropped poisoned entry {id} after {attempts} attempt(s): {error.GetType().Name}: {error.Message}");
                }
            }
            catch { /* best-effort dead-letter cleanup */ }
            // Keep transient recovery failures for next restart without spinning in the foreground path.
            if (!callerNotified)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            }
        }
    }

    private async Task<SqliteConnection> InitializeAndOpenAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(bufferPath)!);
        SqliteConnection connection = await OpenAsync(token);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; CREATE TABLE IF NOT EXISTS PendingResults (Id TEXT PRIMARY KEY, TaskId INTEGER NOT NULL, PayloadJson TEXT NOT NULL, CreatedAt TEXT NOT NULL, AttemptCount INTEGER NOT NULL DEFAULT 0);";
            await command.ExecuteNonQueryAsync(token);
        }
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('PendingResults') WHERE name='AttemptCount'";
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token)) == 0)
            {
                await using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE PendingResults ADD COLUMN AttemptCount INTEGER NOT NULL DEFAULT 0;";
                await alter.ExecuteNonQueryAsync(token);
            }
        }
        return connection;
    }

    private async Task<SqliteConnection> EnsureOpenAsync(SqliteConnection? connection, CancellationToken token)
    {
        if (connection is not null && connection.State == System.Data.ConnectionState.Open) return connection;
        if (connection is not null) await connection.DisposeAsync();
        return await OpenAsync(token);
    }

    private async Task PersistAsync(SqliteConnection connection, string id, BufferedMetadataResult result, CancellationToken token)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Emit($"BUFFER_INSERT_START id={id} taskId={result.TaskId}");
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO PendingResults(Id,TaskId,PayloadJson,CreatedAt,AttemptCount) VALUES($id,$task,$payload,$at,COALESCE((SELECT AttemptCount FROM PendingResults WHERE Id=$id),0))";
        command.Parameters.AddWithValueSafe("$id", id);
        command.Parameters.AddWithValueSafe("$task", result.TaskId);
        command.Parameters.AddWithValueSafe("$payload", JsonSerializer.Serialize(result));
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(token);
        Emit($"BackgroundBuffer INSERT taskId={result.TaskId}");
        Emit($"BUFFER_INSERT_END id={id} taskId={result.TaskId} durationMs={(DateTimeOffset.UtcNow - started).TotalMilliseconds:F3}");
    }

    private async Task<string[]> ReadPendingIdsAsync(SqliteConnection connection, CancellationToken token)
    {
        if (!File.Exists(bufferPath)) return [];
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM PendingResults ORDER BY CreatedAt";
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(reader.GetString(0));
        return ids.ToArray();
    }

    private static async Task<BufferedMetadataResult?> ReadPendingAsync(SqliteConnection connection, string id, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PayloadJson FROM PendingResults WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", id);
        string? json = (await command.ExecuteScalarAsync(token))?.ToString();
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<BufferedMetadataResult>(json);
    }

    private static async Task<int> IncrementAttemptAsync(SqliteConnection connection, string id, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE PendingResults SET AttemptCount = AttemptCount + 1 WHERE Id=$id; SELECT AttemptCount FROM PendingResults WHERE Id=$id;";
        command.Parameters.AddWithValueSafe("$id", id);
        object? value = await command.ExecuteScalarAsync(token);
        return value is null || value is DBNull ? MaxRecoveryAttempts : Convert.ToInt32(value);
    }

    private static async Task DeleteAsync(SqliteConnection connection, string id, CancellationToken token)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Emit($"BUFFER_DELETE_START id={id}");
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PendingResults WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", id);
        await command.ExecuteNonQueryAsync(token);
        Emit($"BackgroundBuffer DELETE id={id}");
        Emit($"BUFFER_DELETE_END id={id} durationMs={(DateTimeOffset.UtcNow - started).TotalMilliseconds:F3}");
    }

    private static void Emit(string message)
    {
        if (!DiagnosticsEnabled) return;
        try { TestEventSink?.Invoke(message); } catch { /* diagnostics must never affect durable buffering */ }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = bufferPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        SqliteLockDiagnostics.AttachConnection(connection, "MetadataBackgroundBuffer", "write");
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(token);
        return connection;
    }
}
