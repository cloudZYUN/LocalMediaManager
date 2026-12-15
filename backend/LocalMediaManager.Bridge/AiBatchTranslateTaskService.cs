using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record AiBatchTranslateTaskStartCommand(
    string Scope = "all",
    long? LibraryId = null,
    string? Query = null,
    IReadOnlyList<long>? MovieIds = null,
    IReadOnlyList<long>? ActorIds = null,
    bool TranslateTitle = true,
    bool TranslateDescription = true,
    bool TranslateActorName = false,
    bool TranslateActorDescription = true);

public sealed record AiBatchTranslateTaskSnapshotDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage);

public sealed record AiBatchTranslateStartResultDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage,
    bool AlreadyRunning);

public sealed record AiBatchTranslateTaskResultDto(
    string Model,
    int TotalMovies,
    int DoneMovies,
    int TranslatedMovies,
    int SkippedMovies,
    int TotalActors,
    int DoneActors,
    int TranslatedActors,
    int SkippedActors,
    long ElapsedMs,
    IReadOnlyList<AiBatchTranslateItemResultDto> RecentMovieResults,
    IReadOnlyList<AiActorBatchTranslateItemResultDto> RecentActorResults);

public sealed record AiBatchTranslateLatestStateDto(
    AiBatchTranslateTaskSnapshotDto? ActiveTask,
    string? LatestCompletedAt,
    AiBatchTranslateTaskResultDto? Result,
    AiBatchTranslateTaskSnapshotDto? LatestFinishedTask = null);

public sealed record AiBatchTranslateTaskPayload(
    IReadOnlyList<long> MovieIds,
    IReadOnlyList<long> ActorIds,
    bool TranslateTitle,
    bool TranslateDescription,
    bool TranslateActorName,
    bool TranslateActorDescription);

public sealed class AiBatchTranslateTaskService(
    string databasePath,
    AiMetadataService ai,
    TaskLogService logs) : BackgroundService
{
    private const string TaskType = "AiBatchTranslate";
    private const int MovieChunkSize = 10;
    private const int ActorChunkSize = 20;
    private const int MaxRecentItems = 60;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    private readonly SemaphoreSlim startGate = new(1, 1);

    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out CancellationTokenSource? source)
        ? source.CancelAsync()
        : Task.CompletedTask;

    public async Task<AiBatchTranslateStartResultDto> StartAsync(
        AiBatchTranslateTaskStartCommand command,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        bool wantMovies = command.TranslateTitle || command.TranslateDescription;
        bool wantActors = command.TranslateActorDescription;
        if (!wantMovies && !wantActors)
            throw new ArgumentException("请至少勾选一项要翻译的内容（影片标题、影片简介或演员简介/出生地）。");

        AiProviderStatusDto status = await ai.GetStatusAsync(ct).ConfigureAwait(false);
        if (!status.Configured)
            throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」完整配置并开启 AI 服务。");

        await startGate.WaitAsync(ct);
        try
        {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
            AiBatchTranslateTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);
            if (active is not null)
                return ToStartResult(active, alreadyRunning: true);

            bool allScope = string.Equals(command.Scope?.Trim(), "all", StringComparison.OrdinalIgnoreCase);
            long[] movieIds = wantMovies
                ? (allScope
                    ? (await ai.ListAllUntranslatedMovieIdsAsync(command.LibraryId, command.Query, command.TranslateTitle, command.TranslateDescription, ct)).ToArray()
                    : (command.MovieIds ?? []).Where(id => id > 0).Distinct().ToArray())
                : [];
            long[] actorIds = wantActors
                ? (allScope
                    ? (await ai.ListAllUntranslatedActorIdsAsync(command.Query, false, command.TranslateActorDescription, ct)).ToArray()
                    : (command.ActorIds ?? []).Where(id => id > 0).Distinct().ToArray())
                : [];

            int total = movieIds.Length + actorIds.Length;
            if (total == 0)
                throw new ArgumentException("当前筛选范围内没有检测到需要翻译的外语影片或演员资料。");

            string payload = JsonSerializer.Serialize(new AiBatchTranslateTaskPayload(
                movieIds,
                actorIds,
                command.TranslateTitle,
                command.TranslateDescription,
                false,
                command.TranslateActorDescription), JsonOptions);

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

            string summary = BuildStartSummary(movieIds.Length, actorIds.Length);
            await logs.WriteAsync(id, "Info", summary, ct);
            TaskQueueWakeup.Signal(TaskQueueWakeup.AiBatchTranslate);
            return new(id, "Pending", 0, total, summary, null, false);
        }
        finally
        {
            startGate.Release();
        }
    }

    public async Task<AiBatchTranslateLatestStateDto> GetLatestResultAsync(CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        AiBatchTranslateTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);

        string? activeResultJson = active is null
            ? null
            : await ScalarTextAsync(connection,
                "SELECT ResultJson FROM Tasks WHERE Id=$id AND TaskType=$type",
                ("$id", active.Id), ("$type", TaskType));

        string? latestFinishedAt = null;
        string? latestFinishedResultJson = null;
        AiBatchTranslateTaskSnapshotDto? latestFinishedTask = null;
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
        AiBatchTranslateTaskResultDto? result = null;
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            try { result = JsonSerializer.Deserialize<AiBatchTranslateTaskResultDto>(resultJson, JsonOptions); }
            catch (JsonException) { result = null; }
        }
        return new(active, latestFinishedAt, result, latestFinishedTask);
    }

    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType=$type",
            ("$id", id), ("$type", TaskType));
        if (status is null) throw new KeyNotFoundException("AI 一键翻译任务不存在。");
        if (status is "Completed" or "CompletedWithErrors" or "CompletedWithWarnings" or "Failed" or "Cancelled")
            throw new InvalidOperationException("该任务已经结束。");

        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type
            """, CancellationToken.None, ("$at", Now()), ("$id", id), ("$type", TaskType));
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel();
        await logs.WriteAsync(id, "Warning", "AI 一键翻译任务已取消。");
        return new(id, "Cancelled", "AI 一键翻译任务已取消。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("AI batch translate worker");
        try { await SqliteBusyRetry.ExecuteAsync(RecoverInterruptedAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"AI batch translate recovery skipped: {error}"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.AiBatchTranslate);
                long? id = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (id is null)
                {
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.AiBatchTranslate, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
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
        AiBatchTranslateTaskPayload payload = await ReadPayloadAsync(id, token);
        int totalMovies = payload.MovieIds.Count;
        int totalActors = payload.ActorIds.Count;
        int total = totalMovies + totalActors;

        await logs.WriteAsync(id, "Info", $"开始执行 AI 一键翻译：影片 {totalMovies} 部，演员 {totalActors} 位。", token);
        await UpdateProgressAsync(id, total, 0, $"正在翻译中（影片 0/{totalMovies} · 演员 0/{totalActors}）…", token);

        string model = string.Empty;
        long elapsedMs = 0;
        int doneMovies = 0, translatedMovies = 0, skippedMovies = 0;
        int doneActors = 0, translatedActors = 0, skippedActors = 0;
        var recentMovies = new List<AiBatchTranslateItemResultDto>();
        var recentActors = new List<AiActorBatchTranslateItemResultDto>();

        if (totalMovies > 0 && (payload.TranslateTitle || payload.TranslateDescription))
        {
            for (int offset = 0; offset < totalMovies; offset += MovieChunkSize)
            {
                token.ThrowIfCancellationRequested();
                await EnsureNotCancelledAsync(id, token);

                long[] slice = payload.MovieIds.Skip(offset).Take(MovieChunkSize).ToArray();
                AiBatchTranslateResultDto res = await ai.TranslateMoviesBatchAsync(
                    new AiBatchTranslateCommand(slice, payload.TranslateTitle, payload.TranslateDescription), token);

                model = string.IsNullOrWhiteSpace(res.Model) ? model : res.Model;
                elapsedMs += res.ElapsedMs;
                doneMovies += slice.Length;
                translatedMovies += res.TranslatedCount;
                skippedMovies += res.SkippedCount;
                recentMovies.AddRange(res.Results);
                if (recentMovies.Count > MaxRecentItems)
                    recentMovies.RemoveRange(0, recentMovies.Count - MaxRecentItems);

                int doneAll = doneMovies + doneActors;
                string summary = BuildProgressSummary(totalMovies, doneMovies, translatedMovies, totalActors, doneActors, translatedActors);
                var snapshot = new AiBatchTranslateTaskResultDto(
                    model, totalMovies, doneMovies, translatedMovies, skippedMovies,
                    totalActors, doneActors, translatedActors, skippedActors,
                    elapsedMs, recentMovies.ToArray(), recentActors.ToArray());
                await UpdateProgressAsync(id, total, doneAll, summary, token, snapshot);
                await logs.WriteAsync(id, "Info", $"影片翻译进度：{doneMovies}/{totalMovies}（本批更新 {res.TranslatedCount} 部）。", token);
            }
        }

        if (totalActors > 0 && payload.TranslateActorDescription)
        {
            for (int offset = 0; offset < totalActors; offset += ActorChunkSize)
            {
                token.ThrowIfCancellationRequested();
                await EnsureNotCancelledAsync(id, token);

                long[] slice = payload.ActorIds.Skip(offset).Take(ActorChunkSize).ToArray();
                AiActorBatchTranslateResultDto res = await ai.TranslateActorsBatchAsync(
                    new AiActorBatchTranslateCommand(slice, false, payload.TranslateActorDescription), token);

                model = string.IsNullOrWhiteSpace(res.Model) ? model : res.Model;
                elapsedMs += res.ElapsedMs;
                doneActors += slice.Length;
                translatedActors += res.TranslatedCount;
                skippedActors += res.SkippedCount;
                recentActors.AddRange(res.Results);
                if (recentActors.Count > MaxRecentItems)
                    recentActors.RemoveRange(0, recentActors.Count - MaxRecentItems);

                int doneAll = doneMovies + doneActors;
                string summary = BuildProgressSummary(totalMovies, doneMovies, translatedMovies, totalActors, doneActors, translatedActors);
                var snapshot = new AiBatchTranslateTaskResultDto(
                    model, totalMovies, doneMovies, translatedMovies, skippedMovies,
                    totalActors, doneActors, translatedActors, skippedActors,
                    elapsedMs, recentMovies.ToArray(), recentActors.ToArray());
                await UpdateProgressAsync(id, total, doneAll, summary, token, snapshot);
                await logs.WriteAsync(id, "Info", $"演员翻译进度：{doneActors}/{totalActors}（本批更新 {res.TranslatedCount} 位）。", token);
            }
        }

        var finalResult = new AiBatchTranslateTaskResultDto(
            model, totalMovies, doneMovies, translatedMovies, skippedMovies,
            totalActors, doneActors, translatedActors, skippedActors,
            elapsedMs, recentMovies.ToArray(), recentActors.ToArray());
        string finalSummary = BuildFinalSummary(totalMovies, translatedMovies, skippedMovies, totalActors, translatedActors, skippedActors);
        await CompleteAsync(id, finalResult, total, finalSummary);
    }

    private static string BuildStartSummary(int movies, int actors)
    {
        var parts = new List<string>(2);
        if (movies > 0) parts.Add($"影片 {movies} 部");
        if (actors > 0) parts.Add($"演员 {actors} 位");
        return $"AI 一键翻译任务已创建，待处理 {string.Join("、", parts)}。";
    }

    private static string BuildProgressSummary(int totalMovies, int doneMovies, int translatedMovies, int totalActors, int doneActors, int translatedActors)
    {
        var parts = new List<string>(2);
        if (totalMovies > 0) parts.Add($"影片 {doneMovies}/{totalMovies}（已译 {translatedMovies}）");
        if (totalActors > 0) parts.Add($"演员 {doneActors}/{totalActors}（已译 {translatedActors}）");
        return $"正在翻译：{string.Join(" · ", parts)}";
    }

    private static string BuildFinalSummary(int totalMovies, int translatedMovies, int skippedMovies, int totalActors, int translatedActors, int skippedActors)
    {
        var parts = new List<string>(2);
        if (totalMovies > 0) parts.Add($"影片更新 {translatedMovies} 部（跳过 {skippedMovies}）");
        if (totalActors > 0) parts.Add($"演员更新 {translatedActors} 位（跳过 {skippedActors}）");
        return parts.Count > 0 ? $"AI 一键翻译完成：{string.Join("；", parts)}。" : "AI 一键翻译完成。";
    }

    private async Task<AiBatchTranslateTaskPayload> ReadPayloadAsync(long id, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        string? payload = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id AND TaskType=$type",
            ("$id", id), ("$type", TaskType));
        if (string.IsNullOrWhiteSpace(payload))
            return new([], [], false, false, false, false);
        try
        {
            return JsonSerializer.Deserialize<AiBatchTranslateTaskPayload>(payload, JsonOptions)
                ?? new([], [], false, false, false, false);
        }
        catch (JsonException) { return new([], [], false, false, false, false); }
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
            throw new InvalidOperationException("AI 一键翻译任务已不存在。");
        string status = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        bool cancellationRequested = !reader.IsDBNull(1) && reader.GetInt64(1) != 0;
        if (cancellationRequested || status is "Cancelled" or "Cancelling")
            throw new OperationCanceledException(token);
    }

    private async Task UpdateProgressAsync(long id, int total, int current, string summary, CancellationToken token,
        AiBatchTranslateTaskResultDto? partialResult = null)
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

    private async Task CompleteAsync(long id, AiBatchTranslateTaskResultDto result, int total, string summary)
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
               SET Status='Failed',Stage='Failed',ErrorMessage='上次 AI 一键翻译因程序重启中断，已完成项已保留，可重新发起翻译剩余项。',CompletedAt=$at,UpdatedAt=$at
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
        await logs.WriteAsync(id, "Warning", "AI 一键翻译任务已取消（已译部分已保留）。");
    }

    private async Task FailAsync(long id, Exception error)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type AND Status IN ('Pending','Preparing','Running')
            """, CancellationToken.None, ("$error", error.Message), ("$at", Now()), ("$id", id), ("$type", TaskType));
        await logs.WriteAsync(id, "Error", $"AI 一键翻译失败：{error.Message}");
    }

    private static async Task<AiBatchTranslateTaskSnapshotDto?> ReadActiveSnapshotAsync(SqliteConnection connection, CancellationToken token)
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

    private static AiBatchTranslateStartResultDto ToStartResult(AiBatchTranslateTaskSnapshotDto s, bool alreadyRunning) =>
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
