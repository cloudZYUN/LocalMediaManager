using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record AiActorRecommendFilterTaskSnapshotDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage);

public sealed record AiActorRecommendFilterStartResultDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage,
    bool AlreadyRunning);

public sealed record AiActorRecommendFilterLatestStateDto(
    AiActorRecommendFilterTaskSnapshotDto? ActiveTask,
    string? LatestCompletedAt,
    AiActorRecommendationFilterResultDto? Result,
    AiActorRecommendFilterTaskSnapshotDto? LatestFinishedTask = null);

public sealed class AiActorRecommendFilterTaskService(
    string databasePath,
    AiMetadataService ai,
    TaskLogService logs) : BackgroundService
{
    private const string TaskType = "AiActorRecommendFilter";
    private const int ChunkSize = 25;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    private readonly SemaphoreSlim startGate = new(1, 1);

    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out CancellationTokenSource? source)
        ? source.CancelAsync()
        : Task.CompletedTask;

    public async Task<AiActorRecommendFilterStartResultDto> StartFilterAsync(
        AiActorRecommendationFilterCommand command,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        AiActorRecommendationItemInput[] items = (command.Items ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(200)
            .ToArray();
        if (items.Length == 0)
            throw new ArgumentException("当前没有可供 AI 识别去噪的推荐演员候选。");

        AiProviderStatusDto status = await ai.GetStatusAsync(ct).ConfigureAwait(false);
        if (!status.Configured)
            throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」完整配置并开启 AI 服务。");

        await startGate.WaitAsync(ct);
        try
        {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
            AiActorRecommendFilterTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);
            if (active is not null)
                return ToStartResult(active, alreadyRunning: true);

            string payload = JsonSerializer.Serialize(new AiActorRecommendationFilterCommand(items), JsonOptions);
            await using SqliteCommand create = connection.CreateCommand();
            create.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
                VALUES($type,'Pending','Pending',0,$total,0,$payload,$at,$at);
                SELECT last_insert_rowid();
                """;
            create.Parameters.AddWithValueSafe("$type", TaskType);
            create.Parameters.AddWithValueSafe("$total", items.Length);
            create.Parameters.AddWithValueSafe("$payload", payload);
            create.Parameters.AddWithValueSafe("$at", Now());
            long id = Convert.ToInt64(await create.ExecuteScalarAsync(ct));
            string summary = $"推荐演员 AI 去噪任务已创建，将处理 {items.Length} 条候选线索。";
            await logs.WriteAsync(id, "Info", summary, ct);
            TaskQueueWakeup.Signal(TaskQueueWakeup.AiActorRecommendFilter);
            return new(id, "Pending", 0, items.Length, summary, null, false);
        }
        finally
        {
            startGate.Release();
        }
    }

    public async Task<AiActorRecommendFilterLatestStateDto> GetLatestResultAsync(CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        AiActorRecommendFilterTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);

        string? activeResultJson = active is null
            ? null
            : await ScalarTextAsync(connection,
                "SELECT ResultJson FROM Tasks WHERE Id=$id AND TaskType=$type",
                ("$id", active.Id), ("$type", TaskType));

        string? latestFinishedAt = null;
        string? latestFinishedResultJson = null;
        AiActorRecommendFilterTaskSnapshotDto? latestFinishedTask = null;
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

        string? resultJson = active is not null ? activeResultJson : latestFinishedResultJson;
        AiActorRecommendationFilterResultDto? result = null;
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            try { result = JsonSerializer.Deserialize<AiActorRecommendationFilterResultDto>(resultJson, JsonOptions); }
            catch (JsonException) { result = null; }
        }
        return new(active, latestFinishedAt, result, latestFinishedTask);
    }

    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType=$type",
            ("$id", id), ("$type", TaskType));
        if (status is null) throw new KeyNotFoundException("推荐演员 AI 去噪任务不存在。");
        if (status is "Completed" or "CompletedWithErrors" or "CompletedWithWarnings" or "Failed" or "Cancelled")
            throw new InvalidOperationException("该任务已经结束。");

        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type
            """, CancellationToken.None, ("$at", Now()), ("$id", id), ("$type", TaskType));
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel();
        await logs.WriteAsync(id, "Warning", "推荐演员 AI 去噪任务已取消。");
        return new(id, "Cancelled", "推荐演员 AI 去噪任务已取消。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("AI actor recommend filter worker");
        try { await SqliteBusyRetry.ExecuteAsync(RecoverInterruptedAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"AI actor recommend filter recovery skipped: {error}"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.AiActorRecommendFilter);
                long? id = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (id is null)
                {
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.AiActorRecommendFilter, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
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
        IReadOnlyList<AiActorRecommendationItemInput> items = await ReadItemsAsync(id, token);
        int total = items.Count;
        await logs.WriteAsync(id, "Info", $"开始执行推荐演员 AI 识别去噪，共 {total} 条候选。", token);
        await UpdateProgressAsync(id, total, 0, $"正在分析推荐演员线索（0/{total}）…", token);

        var allDecisions = new List<AiActorRecommendationDecisionDto>();
        string model = string.Empty;
        long elapsedMs = 0;
        int processed = 0;

        for (int offset = 0; offset < items.Count; offset += ChunkSize)
        {
            token.ThrowIfCancellationRequested();
            await EnsureNotCancelledAsync(id, token);

            AiActorRecommendationItemInput[] slice = items.Skip(offset).Take(ChunkSize).ToArray();
            AiActorRecommendationFilterResultDto batch = await ai.FilterActorRecommendationsAsync(
                new AiActorRecommendationFilterCommand(slice), token);

            model = string.IsNullOrWhiteSpace(batch.Model) ? model : batch.Model;
            elapsedMs += batch.ElapsedMs;
            processed += slice.Length;
            allDecisions.AddRange(batch.Decisions);

            int kept = allDecisions.Count(d => d.Keep);
            int excluded = allDecisions.Count - kept;
            var partial = new AiActorRecommendationFilterResultDto(
                model,
                processed,
                kept,
                excluded,
                allDecisions.ToArray(),
                elapsedMs);
            string summary = $"已分析 {processed}/{total} 条候选：保留 {kept} 条，排除无用线索 {excluded} 条。";
            await UpdateProgressAsync(id, total, processed, summary, token, partial);
            await logs.WriteAsync(id, "Info", summary, token);
        }

        int finalKept = allDecisions.Count(d => d.Keep);
        int finalExcluded = allDecisions.Count - finalKept;
        var finalResult = new AiActorRecommendationFilterResultDto(
            model,
            total,
            finalKept,
            finalExcluded,
            allDecisions,
            elapsedMs);
        string finalSummary = $"已完成 {total} 条推荐演员 AI 去噪：保留 {finalKept} 条，排除无用线索 {finalExcluded} 条。";
        await CompleteAsync(id, finalResult, total, finalSummary);
    }

    private async Task<IReadOnlyList<AiActorRecommendationItemInput>> ReadItemsAsync(long id, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        string? payload = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id AND TaskType=$type",
            ("$id", id), ("$type", TaskType));
        if (string.IsNullOrWhiteSpace(payload)) return [];
        try
        {
            AiActorRecommendationFilterCommand? cmd = JsonSerializer.Deserialize<AiActorRecommendationFilterCommand>(payload, JsonOptions);
            return cmd?.Items ?? [];
        }
        catch (JsonException) { return []; }
    }

    private async Task EnsureNotCancelledAsync(long id, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Status, COALESCE(CancellationRequested,0) FROM Tasks WHERE Id=$id AND TaskType=$type";
        command.Parameters.AddWithValueSafe("$id", id);
        command.Parameters.AddWithValueSafe("$type", TaskType);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidOperationException("推荐演员 AI 去噪任务已不存在。");
        string status = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        bool cancellationRequested = !reader.IsDBNull(1) && reader.GetInt64(1) != 0;
        if (cancellationRequested || status is "Cancelled" or "Cancelling")
            throw new OperationCanceledException(token);
    }

    private async Task UpdateProgressAsync(long id, int total, int current, string summary, CancellationToken token,
        AiActorRecommendationFilterResultDto? partialResult = null)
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

    private async Task CompleteAsync(long id, AiActorRecommendationFilterResultDto result, int total, string summary)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Completed',Stage='Completed',Progress=100,TotalItems=$total,CompletedItems=$total,
                   ResultJson=$result,ResultSummary=$summary,ErrorMessage=NULL,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status IN ('Preparing','Running')
            """, CancellationToken.None,
            ("$total", total),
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

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Failed',Stage='Failed',ErrorMessage='上次推荐演员 AI 去噪因程序重启中断，请重新发起。',CompletedAt=$at,UpdatedAt=$at
             WHERE TaskType=$type AND Status IN ('Preparing','Running')
            """, token, ("$at", Now()), ("$type", TaskType));
    }

    private async Task MarkCancelledAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status NOT IN ('Completed','Failed')
            """, CancellationToken.None, ("$at", Now()), ("$id", id), ("$type", TaskType));
        await logs.WriteAsync(id, "Warning", "推荐演员 AI 去噪任务已取消。");
    }

    private async Task FailAsync(long id, Exception error)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status IN ('Pending','Preparing','Running')
            """, CancellationToken.None, ("$error", error.Message), ("$at", Now()), ("$id", id), ("$type", TaskType));
        await logs.WriteAsync(id, "Error", $"推荐演员 AI 去噪失败：{error.Message}");
    }

    private static async Task<AiActorRecommendFilterTaskSnapshotDto?> ReadActiveSnapshotAsync(SqliteConnection connection, CancellationToken token)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id,Status,COALESCE(CompletedItems,0),COALESCE(TotalItems,0),COALESCE(ResultSummary,''),COALESCE(ErrorMessage,'')
              FROM Tasks
             WHERE TaskType=$type AND Status IN ('Pending','Preparing','Running','Retrying')
             ORDER BY Id DESC
             LIMIT 1
            """;
        cmd.Parameters.AddWithValueSafe("$type", TaskType);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static AiActorRecommendFilterStartResultDto ToStartResult(AiActorRecommendFilterTaskSnapshotDto s, bool alreadyRunning) =>
        new(s.Id, s.Status, s.ProgressCurrent, s.ProgressTotal, s.Summary, s.ErrorMessage, alreadyRunning);

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token = default)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken token, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
}
