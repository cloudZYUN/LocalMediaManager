using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record AiActorDuplicateTaskSnapshotDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage);

public sealed record AiActorDuplicateStartResultDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage,
    bool AlreadyRunning);

public sealed record AiActorDuplicateLatestStateDto(
    AiActorDuplicateTaskSnapshotDto? ActiveTask,
    string? LatestCompletedAt,
    AiActorDuplicateSuggestionResultDto? Result,
    AiActorDuplicateTaskSnapshotDto? LatestFinishedTask = null);

public sealed record AiActorDuplicateTaskPayload(string? Query);

public sealed class AiActorDuplicateTaskService(
    string databasePath,
    AiMetadataService ai,
    TaskLogService logs) : BackgroundService
{
    private const string TaskType = "AiActorDuplicateScan";
    private const int PageSize = 180;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    private readonly SemaphoreSlim startGate = new(1, 1);

    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out CancellationTokenSource? source)
        ? source.CancelAsync()
        : Task.CompletedTask;

    public async Task<AiActorDuplicateStartResultDto> StartScanAsync(string? query, CancellationToken ct)
    {
        await startGate.WaitAsync(ct);
        try
        {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
            AiActorDuplicateTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);
            if (active is not null)
                return ToStartResult(active, alreadyRunning: true);

            string? normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
            int total = await CountActorsAsync(connection, normalizedQuery, ct);
            string payload = JsonSerializer.Serialize(new AiActorDuplicateTaskPayload(normalizedQuery), JsonOptions);
            await using SqliteCommand create = connection.CreateCommand();
            create.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
                VALUES($type,'Pending','Pending',0,$total,0,$payload,$at,$at);
                SELECT last_insert_rowid();
                """;
            create.Parameters.AddWithValueSafe("$type", TaskType);
            create.Parameters.AddWithValueSafe("$total", total);
            create.Parameters.AddWithValueSafe("$payload", payload);
            create.Parameters.AddWithValueSafe("$at", Now());
            long id = Convert.ToInt64(await create.ExecuteScalarAsync(ct));
            string summary = total == 0 ? "AI 演员查重任务已创建，正在读取演员列表。" : $"AI 演员查重任务已创建，将检视 {total} 位演员。";
            await logs.WriteAsync(id, "Info", summary, ct);
            TaskQueueWakeup.Signal(TaskQueueWakeup.AiActorDuplicate);
            return new(id, "Pending", 0, total, summary, null, false);
        }
        finally
        {
            startGate.Release();
        }
    }

    public async Task<AiActorDuplicateLatestStateDto> GetLatestResultAsync(CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        AiActorDuplicateTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);

        // 运行中任务也读取已落盘的阶段结果，弹窗轮询时可以实时展示已扫出的分组。
        string? activeResultJson = active is null
            ? null
            : await ScalarTextAsync(connection,
                "SELECT ResultJson FROM Tasks WHERE Id=$id AND TaskType=$type",
                ("$id", active.Id), ("$type", TaskType));

        string? latestFinishedAt = null;
        string? latestFinishedResultJson = null;
        AiActorDuplicateTaskSnapshotDto? latestFinishedTask = null;
        await using (SqliteCommand finished = connection.CreateCommand())
        {
            finished.CommandText = """
                SELECT Id,Status,COALESCE(CompletedItems,0),COALESCE(TotalItems,0),COALESCE(ResultSummary,''),COALESCE(ErrorMessage,''),
                       COALESCE(CompletedAt,UpdatedAt),ResultJson
                  FROM Tasks
                 WHERE TaskType=$type
                   AND Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','Failed','Cancelled')
                 ORDER BY COALESCE(CompletedAt,UpdatedAt) DESC, Id DESC
                 LIMIT 1
                """;
            finished.Parameters.AddWithValueSafe("$type", TaskType);
            await using SqliteDataReader reader = await finished.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                latestFinishedTask = new(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5));
                latestFinishedAt = reader.IsDBNull(6) ? null : reader.GetString(6);
                latestFinishedResultJson = reader.IsDBNull(7) ? null : reader.GetString(7);
            }
        }

        // 运行中只显示当前任务的阶段结果，不混用旧任务；结束后显示最近一次已结束任务
        // （包括 Failed/Cancelled 前已落盘的部分结果）。
        string? resultJson = active is not null ? activeResultJson : latestFinishedResultJson;
        AiActorDuplicateSuggestionResultDto? result = null;
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            try { result = JsonSerializer.Deserialize<AiActorDuplicateSuggestionResultDto>(resultJson, JsonOptions); }
            catch (JsonException) { result = null; }
        }
        if (result is not null)
            result = await FilterExistingActorGroupsAsync(connection, result, ct);
        return new(active, latestFinishedAt, result, latestFinishedTask);
    }

    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType=$type",
            ("$id", id), ("$type", TaskType));
        if (status is null) throw new KeyNotFoundException("AI 演员查重任务不存在。");
        if (status is "Completed" or "CompletedWithErrors" or "CompletedWithWarnings" or "Failed" or "Cancelled")
            throw new InvalidOperationException("该任务已经结束。");

        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type
            """, CancellationToken.None, ("$at", Now()), ("$id", id), ("$type", TaskType));
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel();
        await logs.WriteAsync(id, "Warning", "AI 演员查重任务已取消。");
        return new(id, "Cancelled", "AI 演员查重任务已取消。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("AI actor duplicate worker");
        try { await SqliteBusyRetry.ExecuteAsync(RecoverInterruptedAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"AI actor duplicate recovery skipped: {error}"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.AiActorDuplicate);
                long? id = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (id is null)
                {
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.AiActorDuplicate, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
                    continue;
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[id.Value] = linked;
                try { await RunAsync(id.Value, linked.Token); }
                catch (OperationCanceledException) { await MarkCancelledAsync(id.Value); }
                catch (Exception error) { await FailAsync(id.Value, error); }
                finally { cancellations.TryRemove(id.Value, out _); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                await errorBackoff.DelayAfterFailureAsync(error, stoppingToken);
            }
        }
    }

    private async Task RunAsync(long id, CancellationToken token)
    {
        string? query = await ReadQueryAsync(id, token);
        int total = await CountActorsAsync(query, token);
        await logs.WriteAsync(id, "Info", "开始 AI 演员查重；高置信度分组会进行批量复核是否为同一真人。", token);
        await UpdateProgressAsync(id, total, 0, "正在检视演员并批量复核…", token);

        var groups = new List<AiActorDuplicateGroupSuggestionDto>();
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        string model = string.Empty;
        long elapsedMs = 0;
        int inspected = 0;
        int offset = 0;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            await EnsureNotCancelledAsync(id, token);

            AiActorDuplicateSuggestionResultDto page = await ai.SuggestActorDuplicatesAsync(query, PageSize, offset, token);
            model = string.IsNullOrWhiteSpace(page.Model) ? model : page.Model;
            inspected += page.InspectedActors;
            elapsedMs += page.ElapsedMs;
            total = Math.Max(total, page.TotalActors);

            foreach (AiActorDuplicateGroupSuggestionDto group in page.Groups)
            {
                string signature = GroupSignature(group);
                if (signature.Length == 0 || !seenSignatures.Add(signature)) continue;
                groups.Add(group);
            }

            int current = Math.Min(total, Math.Max(offset, page.NextOffset));
            int totalForSummary = Math.Max(total, current);
            string summary = $"已检视 {current}/{totalForSummary} 位演员，已复核 {groups.Count} 组疑似重复。";
            var partialResult = new AiActorDuplicateSuggestionResultDto(
                model,
                inspected,
                groups.ToArray(),
                elapsedMs,
                totalForSummary,
                offset,
                current,
                page.HasMore);
            await UpdateProgressAsync(id, totalForSummary, current, summary, token, partialResult);
            await logs.WriteAsync(id, "Info", summary, token);

            if (!page.HasMore || page.InspectedActors == 0 || page.NextOffset <= offset) break;
            offset = page.NextOffset;
        }

        var result = new AiActorDuplicateSuggestionResultDto(
            model,
            inspected,
            groups,
            elapsedMs,
            total,
            0,
            offset,
            false);
        string finalSummary = $"已检视 {inspected}/{Math.Max(total, inspected)} 位演员，已复核 {groups.Count} 组疑似重复。";
        await CompleteAsync(id, result, Math.Max(total, inspected), finalSummary);
    }

    private async Task<int> CountActorsAsync(string? query, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        return await CountActorsAsync(connection, query, token);
    }

    private static async Task<int> CountActorsAsync(SqliteConnection connection, string? query, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        string filter = string.IsNullOrWhiteSpace(query)
            ? string.Empty
            : " AND (a.Name LIKE $like OR COALESCE(a.Alias,'') LIKE $like)";
        command.CommandText = $"SELECT COUNT(*) FROM Actors a WHERE a.Id>0{filter}";
        if (!string.IsNullOrWhiteSpace(query))
            command.Parameters.AddWithValueSafe("$like", $"%{query.Trim()}%");
        return Convert.ToInt32(await command.ExecuteScalarAsync(token) ?? 0);
    }

    private static string GroupSignature(AiActorDuplicateGroupSuggestionDto group) =>
        string.Join(',', group.Actors.Select(a => a.ActorId).Distinct().OrderBy(id => id));

    private async Task EnsureNotCancelledAsync(long id, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Status, COALESCE(CancellationRequested,0) FROM Tasks WHERE Id=$id AND TaskType=$type";
        command.Parameters.AddWithValueSafe("$id", id);
        command.Parameters.AddWithValueSafe("$type", TaskType);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidOperationException("AI 演员查重任务已不存在。");
        string status = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        bool cancellationRequested = !reader.IsDBNull(1) && reader.GetInt64(1) != 0;
        if (cancellationRequested || status is "Cancelled" or "Cancelling")
            throw new OperationCanceledException(token);
    }

    private async Task UpdateProgressAsync(long id, int total, int current, string summary, CancellationToken token,
        AiActorDuplicateSuggestionResultDto? partialResult = null)
    {
        double progress = total <= 0 ? 0 : Math.Round(Math.Clamp(current * 100d / total, 0, 100), 2);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Running',Stage='Running',Progress=$progress,TotalItems=$total,CompletedItems=$current,
                   ResultSummary=$summary,ResultJson=COALESCE($result,ResultJson),UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status IN ('Preparing','Running')
            """, token, ("$progress", progress), ("$total", total), ("$current", current),
            ("$summary", summary),
            ("$result", partialResult is null ? null : JsonSerializer.Serialize(partialResult, JsonOptions)),
            ("$at", Now()), ("$id", id), ("$type", TaskType));
    }

    private async Task CompleteAsync(long id, AiActorDuplicateSuggestionResultDto result, int total, string summary)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Completed',Stage='Completed',Progress=100,TotalItems=$total,CompletedItems=$current,
                   ResultJson=$result,ResultSummary=$summary,ErrorMessage=NULL,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status IN ('Preparing','Running')
            """, CancellationToken.None,
            ("$total", total), ("$current", result.InspectedActors),
            ("$result", JsonSerializer.Serialize(result, JsonOptions)), ("$summary", summary),
            ("$at", Now()), ("$id", id), ("$type", TaskType));
        await logs.WriteAsync(id, "Info", summary);
    }

    private async Task<long?> ClaimAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        long id = await ScalarLongAsync(connection, "SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType=$type AND Status IN ('Pending','Retrying')",
            ("$type", TaskType));
        if (id == 0) return null;
        await ExecuteAsync(connection, """
            UPDATE Tasks SET Status='Preparing',Stage='Preparing',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status IN ('Pending','Retrying')
            """, token, ("$at", Now()), ("$id", id), ("$type", TaskType));
        return id;
    }

    private async Task<string?> ReadQueryAsync(long id, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        string? payload = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id AND TaskType=$type",
            ("$id", id), ("$type", TaskType));
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            AiActorDuplicateTaskPayload? command = JsonSerializer.Deserialize<AiActorDuplicateTaskPayload>(payload, JsonOptions);
            return string.IsNullOrWhiteSpace(command?.Query) ? null : command.Query.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at
             WHERE TaskType=$type AND Status IN ('Preparing','Running') AND COALESCE(CancellationRequested,0)=1
            """, token, ("$at", Now()), ("$type", TaskType));
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Pending',Stage='Pending',ErrorMessage='上次运行异常中断，已恢复到队列。',UpdatedAt=$at
             WHERE TaskType=$type AND Status IN ('Preparing','Running') AND COALESCE(CancellationRequested,0)=0
            """, token, ("$at", Now()), ("$type", TaskType));
    }

    private async Task MarkCancelledAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','Failed','Cancelled')
            """, CancellationToken.None, ("$at", Now()), ("$id", id), ("$type", TaskType));
        await logs.WriteAsync(id, "Warning", "AI 演员查重任务已取消。");
    }

    private async Task FailAsync(long id, Exception error)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type
            """, CancellationToken.None, ("$error", error.Message), ("$at", Now()), ("$id", id), ("$type", TaskType));
        await logs.WriteAsync(id, "Error", $"AI 演员查重失败：{error.Message}");
    }

    private async Task<AiActorDuplicateSuggestionResultDto> FilterExistingActorGroupsAsync(
        SqliteConnection connection,
        AiActorDuplicateSuggestionResultDto result,
        CancellationToken token)
    {
        long[] actorIds = result.Groups.SelectMany(g => g.Actors).Select(a => a.ActorId).Distinct().ToArray();
        if (actorIds.Length == 0) return result;

        var existing = new HashSet<long>();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Actors WHERE Id IN (SELECT value FROM json_each($ids))";
        command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(actorIds));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            existing.Add(reader.GetInt64(0));

        IReadOnlyList<AiActorDuplicateGroupSuggestionDto> filtered = result.Groups
            .Where(group => group.Actors.Count(actor => existing.Contains(actor.ActorId)) >= 2)
            .ToArray();
        return result with { Groups = filtered };
    }

    private static async Task<AiActorDuplicateTaskSnapshotDto?> ReadActiveSnapshotAsync(SqliteConnection connection, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,Status,COALESCE(CompletedItems,0),COALESCE(TotalItems,0),COALESCE(ResultSummary,''),COALESCE(ErrorMessage,'')
              FROM Tasks
             WHERE TaskType=$type AND Status IN ('Pending','Preparing','Running','Retrying')
             ORDER BY Id DESC
             LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$type", TaskType);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static AiActorDuplicateStartResultDto ToStartResult(AiActorDuplicateTaskSnapshotDto task, bool alreadyRunning) =>
        new(task.Id, task.Status, task.ProgressCurrent, task.ProgressTotal, task.Summary, task.ErrorMessage, alreadyRunning);

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token = default)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken token,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
}
