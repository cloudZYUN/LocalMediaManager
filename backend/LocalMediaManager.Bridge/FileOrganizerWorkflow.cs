using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalMediaManager.Bridge;

public sealed record OrganizerPlanCommand(
    IReadOnlyList<long> MovieIds,
    string FileNameTemplate,
    string? DestinationDirectory,
    string? InformationSeparator = null,
    string? ListSeparator = null,
    bool? TrimTitle = null,
    string? UncodedTemplate = null,
    bool UseRenameSettings = false,
    IReadOnlyDictionary<long, string>? CustomFileNames = null,
    bool? SkipUncodedMovies = null,
    bool? PreserveCodeSuffix = null);

public sealed record OrganizerItem(
    long MovieId,
    long MediaFileId,
    string SourcePath,
    string DestinationPath,
    string Operation,
    bool Valid,
    string? Conflict,
    long FileSize,
    string RuleKind = "Coded",
    string? Reason = null,
    string? SuggestedCleanTitle = null,
    long? DetectedActorId = null,
    string? DetectedActorName = null,
    bool NeedsManualAttention = false,
    bool IsAutoNumbered = false,
    bool AiRecommended = false,
    bool AiShortenEligible = false);

public sealed record OrganizerAiShortenCommand(
    OrganizerPlanCommand Plan,
    IReadOnlyList<long>? MediaFileIds = null);

public sealed record OrganizerAiShortenItemDto(
    long MediaFileId,
    long MovieId,
    string DestinationPath,
    string? SuggestedCleanTitle,
    string? Reason,
    bool AiRecommended,
    bool FromCache);

public sealed record OrganizerAiShortenResponse(
    IReadOnlyList<OrganizerAiShortenItemDto> Items,
    long ElapsedMs);

public sealed record OrganizerPreview(
    long TaskId,
    string Status,
    string ConfirmationToken,
    IReadOnlyList<OrganizerItem> Items,
    IReadOnlyList<string> Warnings,
    long ValidItems,
    long ConflictItems,
    long AlreadyRenamedCount = 0);

public sealed record OrganizerExecuteCommand(
    string ConfirmationToken,
    bool SyncCleanTitles = false,
    bool LinkDetectedActors = false,
    IReadOnlyList<OrganizerLearnRuleCommand>? LearnRules = null,
    bool SkipConflicts = false,
    IReadOnlyList<long>? ExcludedMediaFileIds = null);

public sealed record OrganizerLaunchResult(long TaskId, string Status, long TotalItems, string Message);

public sealed class FileOrganizerService(
    string databasePath,
    TaskLogService logs,
    AiMetadataService? aiService = null) : BackgroundService
{
    private static readonly ConcurrentDictionary<string, bool> IdentityColumnsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var source) ? source.CancelAsync() : Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Organizer runner");
        try { await RecoverInterruptedAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"File organizer recovery skipped: {error}"); }
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.FileOrganizer);
                long? taskId = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (taskId is null) { await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.FileOrganizer, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken); continue; }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[taskId.Value] = linked;
                try { await ExecuteTaskAsync(taskId.Value, linked.Token); }
                finally { cancellations.TryRemove(taskId.Value, out _); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { SqliteLockDiagnostics.ObserveException(error, "organizer worker", worker: "FileOrganizerService"); await errorBackoff.DelayAfterFailureAsync(error, stoppingToken); }
        }
    }

    public async Task<OrganizerPreview> DryRunAsync(OrganizerPlanCommand input,
        CancellationToken cancellationToken = default)
    {
        long[] movieIds = input.MovieIds.Where(id => id > 0).Distinct().Order().ToArray();
        if (movieIds.Length == 0) throw new ArgumentException("至少选择一部影片。");
        if (movieIds.Length > 10000) throw new ArgumentException("单次整理最多 10000 部影片。");

        RenameSettingsDto savedSettings = await ReadRenameSettingsBestEffortAsync(cancellationToken);
        string template = string.IsNullOrWhiteSpace(input.FileNameTemplate)
            ? savedSettings.Template
            : input.FileNameTemplate.Trim();
        ValidateTemplate(template);

        string uncodedTemplate = string.IsNullOrWhiteSpace(input.UncodedTemplate)
            ? (input.UseRenameSettings ? savedSettings.UncodedTemplate : template)
            : input.UncodedTemplate.Trim();
        ValidateTemplate(uncodedTemplate);

        string infoSep = NormalizeSeparator(input.InformationSeparator ?? (input.UseRenameSettings ? savedSettings.InformationSeparator : " - "));
        string listSep = NormalizeSeparator(input.ListSeparator ?? (input.UseRenameSettings ? savedSettings.ListSeparator : " - "));
        bool trimTitle = input.TrimTitle ?? (input.UseRenameSettings ? savedSettings.TrimTitle : true);
        bool skipUncoded = input.SkipUncodedMovies ?? (input.UseRenameSettings && savedSettings.SkipUncodedMovies);
        bool preserveCodeSuffix = input.PreserveCodeSuffix ?? (input.UseRenameSettings ? savedSettings.PreserveCodeSuffix : true);
        bool useUncodedCleaning = input.UseRenameSettings || !string.IsNullOrWhiteSpace(input.UncodedTemplate);
        RenameSettingsDto effectiveSettings = savedSettings with { PreserveCodeSuffix = preserveCodeSuffix };

        string? destination = string.IsNullOrWhiteSpace(input.DestinationDirectory)
            ? null : Path.GetFullPath(input.DestinationDirectory.Trim());
        string now = Now();

        // Read movie metadata, media files, and check filesystem paths/fingerprints
        // outside the write transaction so a large dry-run never holds SQLite's
        // single write lock across NAS/SMB stat calls.
        BuildPlanResult plan;
        await using (SqliteConnection readConnection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
            plan = await BuildItemsAsync(
                readConnection,
                movieIds,
                template,
                uncodedTemplate,
                destination,
                infoSep,
                listSep,
                trimTitle,
                skipUncoded,
                useUncodedCleaning,
                effectiveSettings,
                input.CustomFileNames,
                cancellationToken);
        }

        IReadOnlyList<OrganizerItem> items = plan.Items;
        var journalEntries = new List<(OrganizerItem Item, string Fingerprint)>(items.Count);
        foreach (OrganizerItem item in items) journalEntries.Add((item, Fingerprint(item.SourcePath)));
        bool actionable = items.Any(item => item.Valid);

        OrganizerTaskPayload payload = new(
            movieIds,
            template,
            destination,
            items.ToDictionary(
                item => item.MediaFileId,
                item => new OrganizerItemMeta(
                    item.RuleKind,
                    item.Reason,
                    item.SuggestedCleanTitle,
                    item.DetectedActorId,
                    item.DetectedActorName,
                    item.NeedsManualAttention,
                    plan.ClearDirtyCodeByFileId is not null && plan.ClearDirtyCodeByFileId.GetValueOrDefault(item.MediaFileId),
                    item.IsAutoNumbered,
                    item.AiRecommended,
                    item.AiShortenEligible)),
            plan.Warnings.ToArray(),
            SyncCleanTitles: false,
            LinkDetectedActors: false,
            AlreadyRenamedCount: plan.AlreadyRenamedCount);

        string summaryText = plan.AlreadyRenamedCount > 0
            ? $"Dry Run：{items.Count(item => item.Valid)} 可执行，{items.Count(item => !item.Valid)} 冲突，已跳过 {plan.AlreadyRenamedCount} 项已符合规则。"
            : $"Dry Run：{items.Count(item => item.Valid)} 可执行，{items.Count(item => !item.Valid)} 冲突。";

        long taskId;
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken)) {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            using var diagnostics = SqliteLockDiagnostics.Begin("FileOrganizer", nameof(DryRunAsync), null, movieIds.Length == 1 ? movieIds[0] : null, transaction);
            taskId = await InsertIdAsync(connection, transaction, """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,ResultSummary,CompletedAt,CreatedAt,UpdatedAt)
                VALUES('Organizer',$status,$stage,100,$total,0,$payload,$summary,$completed,$at,$at); SELECT last_insert_rowid();
                """, cancellationToken,
                ("$status", actionable ? "PreviewReady" : "NoResult"),
                ("$stage", actionable ? "DryRun" : "NoResult"),
                ("$total", items.Count),
                ("$payload", JsonSerializer.Serialize(payload)),
                ("$summary", summaryText),
                ("$completed", actionable ? DBNull.Value : now),
                ("$at", now));
            foreach ((OrganizerItem item, string fingerprint) in journalEntries) {
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO FileOperationJournal(TaskId,MovieId,MediaFileId,SourcePath,DestinationPath,OperationType,Status,SourceFingerprint,ErrorMessage,CreatedAt,UpdatedAt)
                    VALUES($task,$movie,$file,$source,$destination,$operation,'Planned',$fingerprint,$error,$at,$at)
                    """, ("$task", taskId), ("$movie", item.MovieId), ("$file", item.MediaFileId),
                    ("$source", item.SourcePath), ("$destination", item.DestinationPath), ("$operation", item.Operation),
                    ("$fingerprint", fingerprint), ("$error", item.Conflict), ("$at", now));
            }
            await transaction.CommitAsync(cancellationToken);
            diagnostics?.Complete("commit");
        }
        await logs.WriteAsync(taskId, "Info", "文件整理 Dry Run 已完成；尚未修改任何文件路径。", cancellationToken);
        return await PreviewAsync(taskId, cancellationToken);
    }

    public async Task<OrganizerAiShortenResponse> EnrichAiShortenAsync(
        OrganizerAiShortenCommand input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Plan);
        if (aiService is null || !await aiService.IsShortenEnabledAsync(cancellationToken).ConfigureAwait(false))
            return new([], 0);

        long[] requestedMovieIds = (input.Plan.MovieIds ?? []).Where(id => id > 0).Distinct().Order().ToArray();
        if (requestedMovieIds.Length == 0)
            return new([], 0);

        var filterFileIds = input.MediaFileIds is { Count: > 0 }
            ? input.MediaFileIds.Where(id => id > 0).Distinct().Take(20).ToHashSet()
            : null;

        if (filterFileIds is { Count: > 0 })
        {
            await using SqliteConnection lookupConn = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false);
            await using SqliteCommand q = lookupConn.CreateCommand();
            q.CommandText = "SELECT DISTINCT MovieId FROM MediaFiles WHERE Id IN (SELECT value FROM json_each($ids))";
            q.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(filterFileIds.ToArray()));
            var matchedMovies = new HashSet<long>();
            await using SqliteDataReader r = await q.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!r.IsDBNull(0)) matchedMovies.Add(r.GetInt64(0));
            }
            requestedMovieIds = requestedMovieIds.Where(id => matchedMovies.Contains(id)).ToArray();
            if (requestedMovieIds.Length == 0)
                return new([], 0);
        }

        RenameSettingsDto savedSettings = await ReadRenameSettingsBestEffortAsync(cancellationToken).ConfigureAwait(false);
        string template = string.IsNullOrWhiteSpace(input.Plan.FileNameTemplate)
            ? savedSettings.Template
            : input.Plan.FileNameTemplate.Trim();
        ValidateTemplate(template);

        string uncodedTemplate = string.IsNullOrWhiteSpace(input.Plan.UncodedTemplate)
            ? (input.Plan.UseRenameSettings ? savedSettings.UncodedTemplate : template)
            : input.Plan.UncodedTemplate.Trim();
        ValidateTemplate(uncodedTemplate);

        string infoSep = NormalizeSeparator(input.Plan.InformationSeparator ?? (input.Plan.UseRenameSettings ? savedSettings.InformationSeparator : " - "));
        string listSep = NormalizeSeparator(input.Plan.ListSeparator ?? (input.Plan.UseRenameSettings ? savedSettings.ListSeparator : " - "));
        bool trimTitle = input.Plan.TrimTitle ?? (input.Plan.UseRenameSettings ? savedSettings.TrimTitle : true);
        bool skipUncoded = input.Plan.SkipUncodedMovies ?? (input.Plan.UseRenameSettings && savedSettings.SkipUncodedMovies);
        bool preserveCodeSuffix = input.Plan.PreserveCodeSuffix ?? (input.Plan.UseRenameSettings ? savedSettings.PreserveCodeSuffix : true);
        bool useUncodedCleaning = input.Plan.UseRenameSettings || !string.IsNullOrWhiteSpace(input.Plan.UncodedTemplate);
        RenameSettingsDto effectiveSettings = savedSettings with { PreserveCodeSuffix = preserveCodeSuffix };
        string? destination = string.IsNullOrWhiteSpace(input.Plan.DestinationDirectory)
            ? null : Path.GetFullPath(input.Plan.DestinationDirectory.Trim());

        BuildPlanResult initialPlan;
        await using (SqliteConnection readConnection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false))
        {
            initialPlan = await BuildItemsAsync(
                readConnection,
                requestedMovieIds,
                template,
                uncodedTemplate,
                destination,
                infoSep,
                listSep,
                trimTitle,
                skipUncoded,
                useUncodedCleaning,
                effectiveSettings,
                customFileNames: null,
                cancellationToken).ConfigureAwait(false);
        }

        var candidates = (initialPlan.ShortenInputs ?? [])
            .Where(s => filterFileIds is null || filterFileIds.Contains(s.MediaFileId))
            .Take(20)
            .ToArray();
        if (candidates.Length == 0)
            return new([], 0);

        AiMetadataService.AiShortenStemBatchResult batchResult = await aiService.TryShortenStemsBatchAsync(
            candidates,
            savedSettings.MaxTitleWidth,
            cancellationToken).ConfigureAwait(false);
        if (batchResult.Stems.Count == 0)
            return new([], batchResult.ElapsedMs);

        long[] hitMovieIds = initialPlan.Items
            .Where(item => batchResult.Stems.ContainsKey(item.MediaFileId))
            .Select(item => item.MovieId)
            .Distinct()
            .Order()
            .ToArray();
        if (hitMovieIds.Length == 0)
            return new([], batchResult.ElapsedMs);

        BuildPlanResult refreshedPlan;
        await using (SqliteConnection readConnection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false))
        {
            refreshedPlan = await BuildItemsAsync(
                readConnection,
                hitMovieIds,
                template,
                uncodedTemplate,
                destination,
                infoSep,
                listSep,
                trimTitle,
                skipUncoded,
                useUncodedCleaning,
                savedSettings,
                customFileNames: null,
                cancellationToken).ConfigureAwait(false);
        }

        var updatedItems = new List<OrganizerAiShortenItemDto>();
        foreach (OrganizerItem item in refreshedPlan.Items)
        {
            if (!batchResult.Stems.TryGetValue(item.MediaFileId, out AiShortenStemResult? stemRes))
                continue;
            if (!item.AiRecommended)
                continue;
            updatedItems.Add(new(
                item.MediaFileId,
                item.MovieId,
                item.DestinationPath,
                item.SuggestedCleanTitle,
                item.Reason,
                item.AiRecommended,
                stemRes.FromCache));
        }
        return new(updatedItems, batchResult.ElapsedMs);
    }

    public async Task<OrganizerPreview> PreviewAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        string? status = null;
        string? payloadJson = null;
        await using (SqliteCommand taskCmd = connection.CreateCommand()) {
            taskCmd.CommandText = "SELECT Status, PayloadJson FROM Tasks WHERE Id=$id AND TaskType='Organizer'";
            taskCmd.Parameters.AddWithValueSafe("$id", taskId);
            await using SqliteDataReader taskReader = await taskCmd.ExecuteReaderAsync(cancellationToken);
            if (!await taskReader.ReadAsync(cancellationToken))
                throw new KeyNotFoundException("整理任务不存在。");
            status = taskReader.GetString(0);
            payloadJson = taskReader.IsDBNull(1) ? null : taskReader.GetString(1);
        }

        OrganizerTaskPayload? payload = DeserializePayload(payloadJson);
        var metaMap = payload?.ItemMeta;

        var rawRows = new List<(long MovieId, long MediaFileId, string Source, string Destination, string Operation, string? Error)>();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT MovieId,MediaFileId,SourcePath,DestinationPath,OperationType,ErrorMessage FROM FileOperationJournal WHERE TaskId=$task ORDER BY Id";
        command.Parameters.AddWithValueSafe("$task", taskId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) {
            rawRows.Add((
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        var previewTargetCounts = new Dictionary<string, int>(PathComparer);
        foreach (var row in rawRows) {
            string normDest = NormalizePath(row.Destination);
            previewTargetCounts[normDest] = previewTargetCounts.GetValueOrDefault(normDest, 0) + 1;
        }
        var batchVacatedSet = new HashSet<string>(PathComparer);
        foreach (var row in rawRows) {
            bool samePath = string.Equals(Path.GetFullPath(row.Source), Path.GetFullPath(row.Destination), StringComparison.Ordinal);
            if (!samePath && previewTargetCounts.GetValueOrDefault(NormalizePath(row.Destination), 0) == 1 && File.Exists(row.Source))
                batchVacatedSet.Add(NormalizePath(row.Source));
        }

        var items = new List<OrganizerItem>(rawRows.Count);
        foreach (var row in rawRows) {
            string? conflict = row.Error ?? ValidateCurrent(row.Source, row.Destination, batchVacatedSet);
            OrganizerItemMeta? meta = metaMap is not null && metaMap.TryGetValue(row.MediaFileId, out var found) ? found : null;
            items.Add(new(
                row.MovieId,
                row.MediaFileId,
                row.Source,
                row.Destination,
                row.Operation,
                conflict is null,
                conflict,
                File.Exists(row.Source) ? new FileInfo(row.Source).Length : 0,
                meta?.RuleKind ?? "Coded",
                meta?.Reason,
                meta?.SuggestedCleanTitle,
                meta?.DetectedActorId,
                meta?.DetectedActorName,
                meta?.NeedsManualAttention ?? false,
                meta?.IsAutoNumbered ?? false,
                meta?.AiRecommended ?? false,
                meta?.AiShortenEligible ?? false));
        }

        string token = PreviewToken(taskId, items);
        var warnings = new List<string> { "执行前会再次校验源文件指纹和目标冲突；目标文件已存在时绝不覆盖。" };
        if (payload?.Warnings is { Length: > 0 }) {
            foreach (string w in payload.Warnings) {
                if (!warnings.Contains(w, StringComparer.Ordinal)) warnings.Add(w);
            }
        }
        return new(taskId, status, token, items, warnings,
            items.LongCount(item => item.Valid), items.LongCount(item => !item.Valid), payload?.AlreadyRenamedCount ?? 0);
    }

    private static async Task EnsureSelectedFilesAreLocalAsync(SqliteConnection connection, IEnumerable<long> mediaFileIds,
        CancellationToken token)
    {
        long[] ids = mediaFileIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0) return;
        bool hasStorageType = false;
        await using (var columns = connection.CreateCommand()) {
            columns.CommandText = "PRAGMA table_info(Libraries)";
            await using var reader = await columns.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                if (string.Equals(reader.GetString(1), "StorageType", StringComparison.OrdinalIgnoreCase)) hasStorageType = true;
        }
        if (!hasStorageType) return;
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM MediaFiles f JOIN Libraries l ON l.Id=f.LibraryId
             WHERE f.Id IN (SELECT value FROM json_each($ids))
               AND COALESCE(l.StorageType,'local') IN ('cloud_mount','remote_cloud')
            """;
        command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
        long cloud = Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0);
        if (cloud > 0)
            throw new InvalidOperationException("网盘挂载/远程影片不支持文件整理，请先取消这些项目。");
    }

    public Task<OrganizerLaunchResult> ExecuteConfirmedAsync(long taskId, string confirmationToken,
        CancellationToken cancellationToken = default) =>
        ExecuteConfirmedAsync(taskId, new OrganizerExecuteCommand(confirmationToken), cancellationToken);

    public async Task<OrganizerLaunchResult> ExecuteConfirmedAsync(long taskId, OrganizerExecuteCommand command,
        CancellationToken cancellationToken = default)
    {
        OrganizerPreview preview = await PreviewAsync(taskId, cancellationToken);
        Verify(preview.ConfirmationToken, command.ConfirmationToken);

        var excludedSet = (command.ExcludedMediaFileIds ?? []).Where(id => id > 0).ToHashSet();
        var selectedItems = preview.Items.Where(item => !excludedSet.Contains(item.MediaFileId)).ToList();
        var excludedItems = preview.Items.Where(item => excludedSet.Contains(item.MediaFileId)).ToList();
        var selectedValid = selectedItems.Where(item => item.Valid).ToList();
        var selectedConflicts = selectedItems.Where(item => !item.Valid).ToList();

        if (selectedValid.Count == 0) {
            throw new InvalidOperationException(
                excludedItems.Count > 0 && preview.ValidItems > 0
                    ? "请至少勾选一项可执行的重命名项目。"
                    : "预览没有可执行项目，请修正冲突后重新 Dry Run。");
        }
        if (selectedConflicts.Count > 0 && !command.SkipConflicts)
            throw new InvalidOperationException("预览没有可执行项目或仍有冲突，必须修正后重新 Dry Run。");

        if (excludedItems.Count > 0) {
            var excludedExistingSources = excludedItems
                .Where(item => File.Exists(item.SourcePath))
                .Select(item => NormalizePath(item.SourcePath))
                .ToHashSet(PathComparer);
            if (selectedValid.Any(item => excludedExistingSources.Contains(NormalizePath(item.DestinationPath)))) {
                throw new InvalidOperationException("部分已勾选项目的目标路径被未勾选项目占用，请一并勾选相关项或微调目标文件名。");
            }
        }

        if (command.LearnRules is { Count: > 0 }) {
            await new RenameSettingsService(databasePath).LearnRulesAsync(command.LearnRules, cancellationToken);
        }

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await EnsureSelectedFilesAreLocalAsync(connection, selectedValid.Select(item => item.MediaFileId), cancellationToken);
        string? existingPayloadJson = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id", cancellationToken, ("$id", taskId));
        OrganizerTaskPayload? payload = DeserializePayload(existingPayloadJson);
        string? updatedPayloadJson = payload is null
            ? existingPayloadJson
            : JsonSerializer.Serialize(payload with {
                SyncCleanTitles = command.SyncCleanTitles,
                LinkDetectedActors = command.LinkDetectedActors,
            });

        long[] skipFileIds = excludedItems
            .Select(item => item.MediaFileId)
            .Concat(selectedConflicts.Select(item => item.MediaFileId))
            .Distinct()
            .ToArray();
        string now = Now();

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        int changed;
        await using (SqliteCommand updateTask = connection.CreateCommand()) {
            updateTask.Transaction = (SqliteTransaction)transaction;
            updateTask.CommandText = "UPDATE Tasks SET Status='Pending',Stage='Pending',TotalItems=$total,PayloadJson=$payload,ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,UpdatedAt=$at WHERE Id=$id AND TaskType='Organizer' AND Status='PreviewReady'";
            updateTask.Parameters.AddWithValueSafe("$total", selectedValid.Count);
            updateTask.Parameters.AddWithValueSafe("$payload", (object?)updatedPayloadJson ?? DBNull.Value);
            updateTask.Parameters.AddWithValueSafe("$at", now);
            updateTask.Parameters.AddWithValueSafe("$id", taskId);
            changed = await updateTask.ExecuteNonQueryAsync(cancellationToken);
        }
        if (changed == 0) throw new InvalidOperationException("整理任务不在可执行的预览状态。");
        if (skipFileIds.Length > 0) {
            await ExecuteAsync(connection, transaction, """
                UPDATE FileOperationJournal
                   SET Status='Skipped', UpdatedAt=$at, CompletedAt=$at
                 WHERE TaskId=$task AND Status='Planned' AND MediaFileId IN (SELECT value FROM json_each($ids))
                """, ("$at", now), ("$task", taskId), ("$ids", JsonSerializer.Serialize(skipFileIds)));
        }
        await transaction.CommitAsync(cancellationToken);

        int skippedConflictCount = selectedConflicts.Count;
        int excludedCount = excludedItems.Count;
        string logMessage;
        string resultMessage;
        if (skippedConflictCount > 0 && excludedCount > 0) {
            logMessage = $"用户已跳过 {skippedConflictCount} 项冲突并取消勾选 {excludedCount} 项，仅执行 {selectedValid.Count} 项有效重命名。";
            resultMessage = $"已跳过 {skippedConflictCount} 项冲突及 {excludedCount} 项未勾选项，{selectedValid.Count} 项重命名任务已进入任务中心。";
        } else if (skippedConflictCount > 0) {
            logMessage = $"用户已确认跳过 {skippedConflictCount} 项冲突，仅执行 {selectedValid.Count} 项有效重命名。";
            resultMessage = $"已跳过 {skippedConflictCount} 项冲突，{selectedValid.Count} 项重命名任务已进入任务中心。";
        } else if (excludedCount > 0) {
            logMessage = $"用户取消勾选 {excludedCount} 项，仅执行其余 {selectedValid.Count} 项有效重命名。";
            resultMessage = $"已跳过 {excludedCount} 项未勾选项，{selectedValid.Count} 项重命名任务已进入任务中心。";
        } else {
            logMessage = "用户已确认整理预览，任务进入执行队列。";
            resultMessage = "文件整理任务已进入任务中心。";
        }

        await logs.WriteAsync(taskId, "Info", logMessage, cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.FileOrganizer);
        return new(taskId, "Pending", selectedValid.Count, resultMessage);
    }

    public Task<TaskMutationResult> PauseAsync(long id) => UpdateCommandAsync(id, "Paused", "Paused", "文件整理任务已暂停。", false);
    public async Task<TaskMutationResult> ResumeAsync(long id)
    {
        TaskMutationResult result = await UpdateCommandAsync(id, "Pending", "Pending", "文件整理任务已继续。", false);
        TaskQueueWakeup.Signal(TaskQueueWakeup.FileOrganizer);
        return result;
    }
    public async Task<TaskMutationResult> CancelAsync(long id) { if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel(); return await UpdateCommandAsync(id, "Cancelled", "Cancelled", "文件整理任务已取消；已完成项目保留在日志中。", true); }
    public async Task<OrganizerLaunchResult> RetryAsync(long id) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite); string? status = await ScalarTextAsync(c, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType='Organizer'", CancellationToken.None, ("$id", id)); if (status is null) throw new KeyNotFoundException("整理任务不存在。"); if (status is not ("Failed" or "Cancelled")) throw new InvalidOperationException("只有失败或已取消的整理任务可以重试。"); await ExecutePlainAsync(c, "UPDATE Tasks SET Status='Pending',Stage='Pending',ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,RetryCount=RetryCount+1,UpdatedAt=$at WHERE Id=$id", CancellationToken.None, ("$at", Now()), ("$id", id)); long total = await ScalarLongAsync(c, "SELECT TotalItems FROM Tasks WHERE Id=$id", CancellationToken.None, ("$id", id)); TaskQueueWakeup.Signal(TaskQueueWakeup.FileOrganizer); return new(id, "Pending", total, "整理任务已重试。"); }

    private async Task ExecuteTaskAsync(long taskId, CancellationToken token)
    {
        int completed = 0, failed = 0;
        var stagedCycleTemps = new Dictionary<long, (string TempVideoPath, List<(string OrigSub, string TempSub)> Subs)>();
        try {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            await ExecutePlainAsync(connection, "UPDATE Tasks SET Status='Running',Stage='MovingFiles',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id", token, ("$at", Now()), ("$id", taskId));
            string? payloadJson = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id", token, ("$id", taskId));
            OrganizerTaskPayload? payload = DeserializePayload(payloadJson);
            var rawRows = await ReadJournalAsync(connection, taskId, token);
            List<PlannedExecutionStep> steps = BuildSafeExecutionPlan(rawRows);
            foreach (PlannedExecutionStep step in steps) {
                JournalRow row = step.Row;
                token.ThrowIfCancellationRequested();
                string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id", token, ("$id", taskId));
                if (status == "Paused") return; if (status == "Cancelled") return;
                if (step.StagePivotsBeforeStep is { Count: > 0 }) {
                    foreach (JournalRow pivot in step.StagePivotsBeforeStep)
                        await StageCyclePivotAsync(pivot, stagedCycleTemps, token);
                }
                OrganizerItemMeta? meta = payload?.ItemMeta is not null && payload.ItemMeta.TryGetValue(row.MediaFileId, out var found) ? found : null;
                string? actualSourceOverride = stagedCycleTemps.TryGetValue(row.Id, out var staged) ? staged.TempVideoPath : null;
                try {
                    await ExecuteItemAsync(connection, taskId, row, meta, payload?.SyncCleanTitles ?? false, payload?.LinkDetectedActors ?? false, token, actualSourceOverride);
                    stagedCycleTemps.Remove(row.Id);
                } catch (Exception error) {
                    failed++;
                    if (stagedCycleTemps.TryGetValue(row.Id, out var rollbackStaged)
                        && !File.Exists(row.SourcePath)
                        && File.Exists(rollbackStaged.TempVideoPath)) {
                        try {
                            using var rollbackPermit = await MediaMutationGuard.EnterAsync(databasePath, row.MovieId, [rollbackStaged.TempVideoPath, row.SourcePath], CancellationToken.None);
                            MoveFileWithCaseSafety(rollbackStaged.TempVideoPath, row.SourcePath);
                            foreach ((string origSub, string tempSub) in rollbackStaged.Subs) {
                                if (!File.Exists(origSub) && File.Exists(tempSub))
                                    MoveFileWithCaseSafety(tempSub, origSub);
                            }
                            stagedCycleTemps.Remove(row.Id);
                        } catch { /* keep temp file intact for manual inspection */ }
                    }
                    string? currentJournalStatus = await ScalarTextAsync(connection, "SELECT Status FROM FileOperationJournal WHERE Id=$id", token, ("$id", row.Id));
                    if (currentJournalStatus is not ("RecoveryRequired" or "RolledBack"))
                        await MarkJournalAsync(connection, row.Id, "Failed", error.Message, token);
                    await logs.WriteAsync(taskId, "Error", $"整理失败：{row.SourcePath} → {row.DestinationPath}；{error.Message}", token);
                }
                completed++; double progress = steps.Count == 0 ? 100 : completed * 100d / steps.Count;
                await ExecutePlainAsync(connection, "UPDATE Tasks SET Progress=$progress,CompletedItems=$completed,CurrentMovieId=$movie,UpdatedAt=$at WHERE Id=$id", token, ("$progress", progress), ("$completed", completed), ("$movie", row.MovieId), ("$at", Now()), ("$id", taskId));
            }
            string summary = $"文件整理完成：{completed - failed} 成功，{failed} 失败。";
            await ExecutePlainAsync(connection, "UPDATE Tasks SET Status=$status,Stage=$stage,Progress=100,ResultSummary=$summary,ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at,CurrentMovieId=NULL WHERE Id=$id", token, ("$status", failed == 0 ? "Completed" : "Failed"), ("$stage", failed == 0 ? "Completed" : "Failed"), ("$summary", summary), ("$error", failed == 0 ? null : summary), ("$at", Now()), ("$id", taskId));
            await logs.WriteAsync(taskId, failed == 0 ? "Info" : "Warning", summary, token);
        } catch (OperationCanceledException) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite); await ExecutePlainAsync(c, "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at WHERE Id=$id", CancellationToken.None, ("$at", Now()), ("$id", taskId)); }
        catch (Exception error) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite); await ExecutePlainAsync(c, "UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id", CancellationToken.None, ("$error", error.Message), ("$at", Now()), ("$id", taskId)); await logs.WriteAsync(taskId, "Error", error.Message); }
    }

    private sealed record PlannedExecutionStep(JournalRow Row, List<JournalRow>? StagePivotsBeforeStep = null);

    private static List<PlannedExecutionStep> BuildSafeExecutionPlan(List<JournalRow> rows)
    {
        if (rows.Count <= 1)
            return rows.Select(r => new PlannedExecutionStep(r)).ToList();

        var sourceToIndex = new Dictionary<string, int>(PathComparer);
        for (int i = 0; i < rows.Count; i++) {
            string normSrc = NormalizePath(rows[i].SourcePath);
            if (!sourceToIndex.ContainsKey(normSrc))
                sourceToIndex[normSrc] = i;
        }

        // Edge blocker -> dependent: blocker must move out of blocker.SourcePath before dependent can move into it.
        var dependents = new List<int>[rows.Count];
        var blockerOf = new int[rows.Count];
        var indegree = new int[rows.Count];
        for (int i = 0; i < rows.Count; i++) {
            dependents[i] = [];
            blockerOf[i] = -1;
        }
        for (int i = 0; i < rows.Count; i++) {
            string normDest = NormalizePath(rows[i].DestinationPath);
            if (sourceToIndex.TryGetValue(normDest, out int blockerIdx) && blockerIdx != i) {
                blockerOf[i] = blockerIdx;
                dependents[blockerIdx].Add(i);
                indegree[i]++;
            }
        }

        var done = new bool[rows.Count];
        var ready = new PriorityQueue<int, int>();
        for (int i = 0; i < rows.Count; i++) {
            if (indegree[i] == 0) ready.Enqueue(i, i);
        }

        var steps = new List<PlannedExecutionStep>(rows.Count);
        var deferredPivots = new List<int>();
        var deferredSet = new HashSet<int>();
        var pendingPivotsToStage = new List<JournalRow>();

        void DrainReady()
        {
            while (ready.Count > 0) {
                int idx = ready.Dequeue();
                if (done[idx]) continue;
                done[idx] = true;
                List<JournalRow>? pivots = null;
                if (pendingPivotsToStage.Count > 0) {
                    pivots = new List<JournalRow>(pendingPivotsToStage);
                    pendingPivotsToStage.Clear();
                }
                steps.Add(new(rows[idx], pivots));
                foreach (int dep in dependents[idx]) {
                    if (done[dep]) continue;
                    indegree[dep]--;
                    if (indegree[dep] <= 0 && !deferredSet.Contains(dep))
                        ready.Enqueue(dep, dep);
                }
            }
        }

        DrainReady();

        while (steps.Count + deferredPivots.Count < rows.Count) {
            int start = -1;
            for (int i = 0; i < rows.Count; i++) {
                if (!done[i] && !deferredSet.Contains(i)) { start = i; break; }
            }
            if (start < 0) break;

            var visitedOrder = new Dictionary<int, int>();
            int cursor = start;
            while (cursor >= 0 && !done[cursor] && !deferredSet.Contains(cursor) && !visitedOrder.ContainsKey(cursor)) {
                visitedOrder[cursor] = visitedOrder.Count;
                cursor = blockerOf[cursor];
            }

            int pivot = cursor >= 0 && visitedOrder.ContainsKey(cursor) ? cursor : start;
            deferredSet.Add(pivot);
            deferredPivots.Add(pivot);
            pendingPivotsToStage.Add(rows[pivot]);
            foreach (int dep in dependents[pivot]) {
                if (done[dep]) continue;
                indegree[dep]--;
                if (indegree[dep] <= 0 && !deferredSet.Contains(dep))
                    ready.Enqueue(dep, dep);
            }

            DrainReady();

            for (int d = deferredPivots.Count - 1; d >= 0; d--) {
                int p = deferredPivots[d];
                if (!done[p] && indegree[p] <= 0) {
                    deferredPivots.RemoveAt(d);
                    deferredSet.Remove(p);
                    ready.Enqueue(p, p);
                }
            }
            DrainReady();
        }

        foreach (int p in deferredPivots) {
            if (!done[p]) {
                List<JournalRow>? pivots = pendingPivotsToStage.Count > 0 ? [.. pendingPivotsToStage] : null;
                pendingPivotsToStage.Clear();
                steps.Add(new(rows[p], pivots));
            }
        }
        return steps;
    }

    private async Task StageCyclePivotAsync(
        JournalRow row,
        Dictionary<long, (string TempVideoPath, List<(string OrigSub, string TempSub)> Subs)> stagedCycleTemps,
        CancellationToken token)
    {
        if (stagedCycleTemps.ContainsKey(row.Id) || !File.Exists(row.SourcePath)) return;
        if (Fingerprint(row.SourcePath) != row.SourceFingerprint)
            throw new IOException("源文件在预览后发生变化，请重新 Dry Run。");

        string dir = Path.GetDirectoryName(Path.GetFullPath(row.SourcePath))!;
        string ext = Path.GetExtension(row.SourcePath);
        string tempStem = $".lmm-swap-{Guid.NewGuid():N}";
        string tempVideo = Path.Combine(dir, tempStem + ext);
        using var stagePermit = await MediaMutationGuard.EnterAsync(databasePath, row.MovieId, [row.SourcePath, tempVideo], token);
        List<(string Source, string Destination)> subs = FindCompanionSubtitles(row.SourcePath, tempVideo);
        MoveFileWithCaseSafety(row.SourcePath, tempVideo);
        var movedSubs = new List<(string OrigSub, string TempSub)>();
        foreach ((string origSub, string tempSub) in subs) {
            try {
                MoveFileWithCaseSafety(origSub, tempSub);
                movedSubs.Add((origSub, tempSub));
            } catch {
                foreach ((string prevOrig, string prevTemp) in movedSubs) {
                    try { if (File.Exists(prevTemp) && !File.Exists(prevOrig)) MoveFileWithCaseSafety(prevTemp, prevOrig); } catch { }
                }
                try { if (File.Exists(tempVideo) && !File.Exists(row.SourcePath)) MoveFileWithCaseSafety(tempVideo, row.SourcePath); } catch { }
                throw;
            }
        }
        stagedCycleTemps[row.Id] = (tempVideo, movedSubs);
    }

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly string[] SubtitleExtensions = [".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx"];

    private async Task ExecuteItemAsync(
        SqliteConnection connection,
        long taskId,
        JournalRow row,
        OrganizerItemMeta? meta,
        bool syncCleanTitles,
        bool linkDetectedActors,
        CancellationToken token,
        string? actualSourcePathOverride = null)
    {
        string physicalSource = actualSourcePathOverride ?? row.SourcePath;
        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, row.MovieId, [row.SourcePath, row.DestinationPath, physicalSource], token);

        string? conflict = ValidateCurrent(physicalSource, row.DestinationPath); if (conflict is not null) throw new IOException(conflict);
        if (actualSourcePathOverride is null && Fingerprint(physicalSource) != row.SourceFingerprint) throw new IOException("源文件在预览后发生变化，请重新 Dry Run。");
        string normalizedDest = NormalizePath(row.DestinationPath);
        await using (SqliteCommand conflicts = connection.CreateCommand()) {
            conflicts.CommandText = "SELECT FilePath,NormalizedPath FROM MediaFiles WHERE Id<>$file AND NormalizedPath=$normalized";
            conflicts.Parameters.AddWithValueSafe("$file", row.MediaFileId);
            conflicts.Parameters.AddWithValueSafe("$normalized", normalizedDest);
            await using SqliteDataReader conflictReader = await conflicts.ExecuteReaderAsync(token);
            while (await conflictReader.ReadAsync(token)) {
                string existingFilePath = conflictReader.IsDBNull(0) ? string.Empty : conflictReader.GetString(0);
                string existingNormalized = conflictReader.IsDBNull(1) ? string.Empty : conflictReader.GetString(1);
                string key = !string.IsNullOrWhiteSpace(existingFilePath) ? NormalizePath(existingFilePath) : existingNormalized;
                if (PathComparer.Equals(key, normalizedDest))
                    throw new IOException("数据库中已有相同目标路径，禁止覆盖。");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(row.DestinationPath)!);
        var movedSubtitles = new List<(string Source, string Destination)>();
        bool isCaseOnlyRename = IsCaseOnlyRename(physicalSource, row.DestinationPath);
        List<(string Source, string Destination)> companionSubtitles = FindCompanionSubtitles(physicalSource, row.DestinationPath);
        MoveFileWithCaseSafety(physicalSource, row.DestinationPath);
        string? companionNfoSource = null;
        string? companionNfoDestination = null;
        try {
            string? currentMovieNfo = null;
            await using (SqliteCommand nfoRead = connection.CreateCommand()) {
                nfoRead.CommandText = "SELECT NfoPath FROM Movies WHERE Id=$id";
                nfoRead.Parameters.AddWithValueSafe("$id", row.MovieId);
                currentMovieNfo = (await nfoRead.ExecuteScalarAsync(token))?.ToString();
            }
            if (!string.IsNullOrWhiteSpace(currentMovieNfo) && File.Exists(currentMovieNfo)) {
                string fullNfo = Path.GetFullPath(currentMovieNfo);
                string? srcDir = Path.GetDirectoryName(Path.GetFullPath(physicalSource));
                string? nfoDir = Path.GetDirectoryName(fullNfo);
                if (!string.IsNullOrWhiteSpace(srcDir)
                    && string.Equals(srcDir, nfoDir, PathComparison)
                    && string.Equals(Path.GetFileNameWithoutExtension(fullNfo), Path.GetFileNameWithoutExtension(row.SourcePath), PathComparison))
                {
                    string candidateNfoDest = FileMutationPaths.SafePath(Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(row.DestinationPath))!,
                        Path.GetFileNameWithoutExtension(row.DestinationPath) + ".nfo"));
                    if (!File.Exists(candidateNfoDest) || IsCaseOnlyRename(fullNfo, candidateNfoDest)) {
                        MoveFileWithCaseSafety(fullNfo, candidateNfoDest);
                        companionNfoSource = fullNfo;
                        companionNfoDestination = candidateNfoDest;
                    }
                }
            }
        } catch {
            try {
                if (isCaseOnlyRename || (File.Exists(row.DestinationPath) && !File.Exists(physicalSource)))
                    MoveFileWithCaseSafety(row.DestinationPath, physicalSource);
            } catch { }
            throw;
        }
        foreach ((string subSource, string subDest) in companionSubtitles) {
            try {
                bool subCaseRename = IsCaseOnlyRename(subSource, subDest);
                if (!subCaseRename && File.Exists(subDest)) continue;
                MoveFileWithCaseSafety(subSource, subDest);
                movedSubtitles.Add((subSource, subDest));
            } catch (Exception) {
                foreach ((string movedSrc, string movedDst) in movedSubtitles) {
                    try {
                        if (IsCaseOnlyRename(movedSrc, movedDst) || (File.Exists(movedDst) && !File.Exists(movedSrc)))
                            MoveFileWithCaseSafety(movedDst, movedSrc);
                    } catch { /* best-effort subtitle rollback before aborting */ }
                }
                if (companionNfoSource is not null && companionNfoDestination is not null) {
                    try {
                        if (IsCaseOnlyRename(companionNfoSource, companionNfoDestination) || (File.Exists(companionNfoDestination) && !File.Exists(companionNfoSource)))
                            MoveFileWithCaseSafety(companionNfoDestination, companionNfoSource);
                    } catch { }
                }
                try {
                    if (isCaseOnlyRename || (File.Exists(row.DestinationPath) && !File.Exists(physicalSource)))
                        MoveFileWithCaseSafety(row.DestinationPath, physicalSource);
                } catch { /* primary rollback failure handled below if needed */ }
                throw;
            }
        }
        await MarkJournalAsync(connection, row.Id, "Moved", null, token);
        bool metadataUpdated = false;
        try {
            string now = Now();
            await using var transaction = await connection.BeginTransactionAsync(token);
            using var diagnostics = SqliteLockDiagnostics.Begin("FileOrganizer", nameof(ExecuteItemAsync), taskId, row.MovieId, transaction);
            await using (SqliteCommand update = connection.CreateCommand()) {
                update.Transaction = (SqliteTransaction)transaction;
                bool identityColumns = await HasIdentityColumnsAsync(connection, transaction, token);
                update.CommandText = identityColumns
                    ? "UPDATE MediaFiles SET FilePath=$path,NormalizedPath=$normalized,FileName=$name,RenamedByLmm=1,OriginalFileName=COALESCE(NULLIF(OriginalFileName,''),$original),ManagedFileName=$managed,UpdatedAt=$at WHERE Id=$id AND FilePath=$source"
                    : "UPDATE MediaFiles SET FilePath=$path,NormalizedPath=$normalized,FileName=$name,UpdatedAt=$at WHERE Id=$id AND FilePath=$source";
                update.Parameters.AddWithValueSafe("$path", row.DestinationPath);
                update.Parameters.AddWithValueSafe("$normalized", normalizedDest);
                update.Parameters.AddWithValueSafe("$name", Path.GetFileName(row.DestinationPath));
                update.Parameters.AddWithValueSafe("$original", Path.GetFileName(row.SourcePath));
                update.Parameters.AddWithValueSafe("$managed", Path.GetFileName(row.DestinationPath));
                update.Parameters.AddWithValueSafe("$at", now);
                update.Parameters.AddWithValueSafe("$id", row.MediaFileId);
                update.Parameters.AddWithValueSafe("$source", row.SourcePath);
                if (await update.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("数据库路径在预览后发生变化，已触发回滚。");
            }

            if (companionNfoSource is not null && companionNfoDestination is not null) {
                await ExecuteAsync(connection, transaction,
                    "UPDATE Movies SET NfoPath=$dest,UpdatedAt=$at WHERE Id=$movie AND NfoPath=$src",
                    ("$dest", companionNfoDestination), ("$src", companionNfoSource), ("$at", now), ("$movie", row.MovieId));
                if (await SqlitePriority.TableExistsAsync(connection, "NfoDocuments", transaction: (SqliteTransaction)transaction)) {
                    await UpdateNfoPathWithoutDuplicateAsync(connection, (SqliteTransaction)transaction, row.MovieId,
                        companionNfoSource, companionNfoDestination, now, token);
                }
            }

            HashSet<string> manualLocks = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, transaction, row.MovieId, token);
            if (syncCleanTitles && !string.IsNullOrWhiteSpace(meta?.SuggestedCleanTitle)
                && !MovieManualEditLocks.IsLocked(manualLocks, "Title")) {
                string cleanTitle = meta.SuggestedCleanTitle.Trim();
                await ExecuteAsync(connection, transaction,
                    "UPDATE Movies SET Title=$title, SortTitle=$title, UpdatedAt=$at WHERE Id=$movie",
                    ("$title", cleanTitle), ("$at", now), ("$movie", row.MovieId));
                metadataUpdated = true;
            }
            if (syncCleanTitles && (meta?.ClearDirtyCode ?? false)
                && !MovieManualEditLocks.IsLocked(manualLocks, "Code")) {
                await ExecuteAsync(connection, transaction,
                    "UPDATE Movies SET Code='', UpdatedAt=$at WHERE Id=$movie",
                    ("$at", now), ("$movie", row.MovieId));
                metadataUpdated = true;
            }

            if (linkDetectedActors && meta?.DetectedActorId is > 0
                && !MovieManualEditLocks.IsLocked(manualLocks, "Actors")) {
                long nextOrder = await ScalarLongTxAsync(connection, transaction,
                    "SELECT COALESCE(MAX(SortOrder),-1)+1 FROM MovieActors WHERE MovieId=$movie",
                    ("$movie", row.MovieId));
                await ExecuteAsync(connection, transaction,
                    "INSERT OR IGNORE INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES($movie,$actor,'',$order)",
                    ("$movie", row.MovieId), ("$actor", meta.DetectedActorId.Value), ("$order", nextOrder));
                metadataUpdated = true;
            }

            await ExecuteAsync(connection, transaction, "UPDATE FileOperationJournal SET Status='DbUpdated',UpdatedAt=$at,CompletedAt=$at WHERE Id=$id", ("$at", now), ("$id", row.Id));
            await ExecuteAsync(connection, transaction, "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES('FileOrganize','MediaFile',$id,$before,$after,$at)",
                ("$id", row.MediaFileId),
                ("$before", JsonSerializer.Serialize(new { Path = row.SourcePath })),
                ("$after", JsonSerializer.Serialize(new { Path = row.DestinationPath, TaskId = taskId })),
                ("$at", now));
            await transaction.CommitAsync(token);
            diagnostics?.Complete("commit");
            if (metadataUpdated)
                LibraryCacheVersion.BumpMetadata(databasePath);
        } catch {
            var rollbackFailures = new List<string>();
            foreach ((string subSource, string subDest) in movedSubtitles) {
                try {
                    if (IsCaseOnlyRename(subSource, subDest) || (File.Exists(subDest) && !File.Exists(subSource)))
                        MoveFileWithCaseSafety(subDest, subSource);
                } catch (Exception rollbackError) {
                    rollbackFailures.Add(rollbackError.Message);
                }
            }
            if (companionNfoSource is not null && companionNfoDestination is not null) {
                try {
                    if (IsCaseOnlyRename(companionNfoSource, companionNfoDestination) || (File.Exists(companionNfoDestination) && !File.Exists(companionNfoSource)))
                        MoveFileWithCaseSafety(companionNfoDestination, companionNfoSource);
                } catch (Exception rollbackError) {
                    rollbackFailures.Add(rollbackError.Message);
                }
            }
            try {
                if (isCaseOnlyRename || (File.Exists(row.DestinationPath) && !File.Exists(physicalSource)))
                    MoveFileWithCaseSafety(row.DestinationPath, physicalSource);
            } catch (Exception rollbackError) {
                rollbackFailures.Add(rollbackError.Message);
            }
            if (rollbackFailures.Count > 0) {
                await MarkJournalAsync(connection, row.Id, "RecoveryRequired",
                    $"数据库更新失败且文件回滚失败，请核对新路径 {row.DestinationPath}：{string.Join("；", rollbackFailures)}",
                    CancellationToken.None);
            } else {
                await MarkJournalAsync(connection, row.Id, "RolledBack", "数据库更新失败，文件已恢复原路径。", CancellationToken.None);
            }
            throw;
        }
    }

    private static async Task UpdateNfoPathWithoutDuplicateAsync(SqliteConnection connection, SqliteTransaction transaction,
        long movieId, string source, string destination, string now, CancellationToken token)
    {
        await using (var duplicate = connection.CreateCommand()) {
            duplicate.Transaction = transaction;
            duplicate.CommandText = "SELECT Id FROM NfoDocuments WHERE MovieId=$movie AND FilePath=$dest COLLATE NOCASE LIMIT 1";
            duplicate.Parameters.AddWithValueSafe("$movie", movieId);
            duplicate.Parameters.AddWithValueSafe("$dest", destination);
            if (await duplicate.ExecuteScalarAsync(token) is not null) {
                await using var remove = connection.CreateCommand();
                remove.Transaction = transaction;
                remove.CommandText = "DELETE FROM NfoDocuments WHERE MovieId=$movie AND FilePath=$src COLLATE NOCASE";
                remove.Parameters.AddWithValueSafe("$movie", movieId);
                remove.Parameters.AddWithValueSafe("$src", source);
                await remove.ExecuteNonQueryAsync(token);
                return;
            }
        }
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE NfoDocuments SET FilePath=$dest, UpdatedAt=$at WHERE MovieId=$movie AND FilePath=$src COLLATE NOCASE";
        update.Parameters.AddWithValueSafe("$dest", destination);
        update.Parameters.AddWithValueSafe("$at", now);
        update.Parameters.AddWithValueSafe("$movie", movieId);
        update.Parameters.AddWithValueSafe("$src", source);
        await update.ExecuteNonQueryAsync(token);
    }

    private static bool IsCaseOnlyRename(string source, string destination) =>
        OperatingSystem.IsWindows()
        && string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.Ordinal);

    private static void MoveFileWithCaseSafety(string source, string destination)
    {
        if (!IsCaseOnlyRename(source, destination)) {
            File.Move(source, destination, false);
            return;
        }
        string dir = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        string temp = Path.Combine(dir, $".lmm-case-{Guid.NewGuid():N}{Path.GetExtension(destination)}");
        File.Move(source, temp, false);
        try {
            File.Move(temp, destination, false);
        } catch {
            try { if (File.Exists(temp) && !File.Exists(source)) File.Move(temp, source, false); } catch { }
            throw;
        }
    }

    private static List<(string Source, string Destination)> FindCompanionSubtitles(string sourceVideo, string destinationVideo)
    {
        var result = new List<(string, string)>();
        string? sourceDir = Path.GetDirectoryName(sourceVideo);
        string? destDir = Path.GetDirectoryName(destinationVideo);
        string sourceStem = Path.GetFileNameWithoutExtension(sourceVideo);
        string destStem = Path.GetFileNameWithoutExtension(destinationVideo);
        if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(destDir)
            || string.IsNullOrWhiteSpace(sourceStem) || string.IsNullOrWhiteSpace(destStem)
            || !Directory.Exists(sourceDir))
            return result;

        foreach (string candidate in Directory.EnumerateFiles(sourceDir)) {
            string ext = Path.GetExtension(candidate);
            if (!SubtitleExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
            string nameWithoutExt = Path.GetFileNameWithoutExtension(candidate);
            if (string.Equals(nameWithoutExt, sourceStem, PathComparison)) {
                result.Add((candidate, FileMutationPaths.SafePath(Path.Combine(destDir, destStem + ext))));
            } else if (nameWithoutExt.Length > sourceStem.Length + 1
                       && nameWithoutExt.StartsWith(sourceStem + ".", PathComparison)) {
                string langSuffix = nameWithoutExt[sourceStem.Length..];
                result.Add((candidate, FileMutationPaths.SafePath(Path.Combine(destDir, destStem + langSuffix + ext))));
            }
        }
        return result;
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Id,TaskId,SourcePath,DestinationPath FROM FileOperationJournal WHERE Status IN ('Planned','Moved') ORDER BY Id";
        var rows = new List<(long Id, long Task, string Source, string Destination)>();
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(token)) {
            while (await reader.ReadAsync(token)) rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
        }
        foreach (var row in rows) {
            if (!File.Exists(row.Destination) || File.Exists(row.Source)) continue;
            try {
                using var recoveryPermit = await MediaMutationGuard.EnterAsync(databasePath, null, [row.Source, row.Destination], token);
                File.Move(row.Destination, row.Source, false);
                await MarkJournalAsync(connection, row.Id, "RolledBack", "应用上次异常退出后已自动恢复原路径。", token);
            } catch (Exception error) {
                await MarkJournalAsync(connection, row.Id, "RecoveryRequired", error.Message, token);
            }
        }
        await ExecutePlainAsync(connection, "UPDATE Tasks SET Status='Failed',Stage='RecoveryReport',ErrorMessage='上次整理异常中断；请查看任务日志和恢复报告。',UpdatedAt=$at WHERE TaskType='Organizer' AND Status IN ('Preparing','Running')", token, ("$at", Now()));
    }

    private async Task<BuildPlanResult> BuildItemsAsync(
        SqliteConnection c,
        long[] movieIds,
        string codedTemplate,
        string uncodedTemplate,
        string? destination,
        string informationSeparator,
        string listSeparator,
        bool trimTitle,
        bool skipUncoded,
        bool useUncodedCleaning,
        RenameSettingsDto settings,
        IReadOnlyDictionary<long, string>? customFileNames,
        CancellationToken token)
    {
        string idsJson = JsonSerializer.Serialize(movieIds);
        bool hasUserMovieState = await SqlitePriority.TableExistsAsync(c, "UserMovieState", token);
        bool hasHasUserRating = hasUserMovieState && await ColumnExistsAsync(c, "UserMovieState", "HasUserRating");
        bool hasTagSource = await ColumnExistsAsync(c, "Tags", "Source");
        string userRatingExpr = hasUserMovieState
            ? $"CASE WHEN {(hasHasUserRating ? "COALESCE(ums.HasUserRating,0)=1" : "1=1")} AND COALESCE(ums.UserRating,0)>=1 THEN ums.UserRating ELSE 0 END"
            : "0";
        string userStateJoin = hasUserMovieState ? "LEFT JOIN UserMovieState ums ON ums.MovieId=m.Id" : string.Empty;
        string customTagFilter = hasTagSource
            ? "AND COALESCE(t.Source,'User') IN ('User','LegacyLabel') AND trim(COALESCE(t.Name,'')) NOT IN ('新加入','已收藏','我的收藏')"
            : "AND trim(COALESCE(t.Name,'')) NOT IN ('新加入','已收藏','我的收藏')";
        var movieValues = new Dictionary<long, RenameValues>(movieIds.Length);
        await using (SqliteCommand movie = c.CreateCommand()) {
            movie.CommandText = $"""
                SELECT m.Id,COALESCE(m.Code,''),COALESCE(m.Title,''),COALESCE(m.ReleaseDate,''),COALESCE(m.DurationSeconds,0),COALESCE(m.ProviderRating,0),
                       COALESCE((SELECT group_concat(a.Name,' - ') FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=m.Id),''),
                       COALESCE((SELECT group_concat(t.Name,' - ') FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=m.Id {customTagFilter}),''),
                       COALESCE((SELECT group_concat(d.Name,' - ') FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=m.Id),''),
                       COALESCE((SELECT group_concat(se.Name,' - ') FROM MovieSeries ms JOIN Series se ON se.Id=ms.SeriesId WHERE ms.MovieId=m.Id),''),
                       COALESCE((SELECT group_concat(g.Name,' - ') FROM MovieGenres mg JOIN Genres g ON g.Id=mg.GenreId WHERE mg.MovieId=m.Id),''),
                       COALESCE((SELECT group_concat(st.Name,' - ') FROM MovieStudios mst JOIN Studios st ON st.Id=mst.StudioId WHERE mst.MovieId=m.Id),''),
                       {userRatingExpr}
                  FROM Movies m
                  {userStateJoin}
                 WHERE m.Id IN (SELECT value FROM json_each($ids))
                """;
            movie.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader r = await movie.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token))
                movieValues[r.GetInt64(0)] = new(r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetDouble(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetString(11), r.GetDouble(12));
        }

        bool hasLibrariesTable = await SqlitePriority.TableExistsAsync(c, "Libraries");
        bool hasLibraryType = hasLibrariesTable && await ColumnExistsAsync(c, "Libraries", "LibraryType");
        bool hasIsFolder = hasLibrariesTable && await ColumnExistsAsync(c, "Libraries", "IsFolder");
        bool hasIsReadOnlySidecar = hasLibrariesTable && await ColumnExistsAsync(c, "Libraries", "IsReadOnlySidecar");
        bool hasLibraryFoldersTable = await SqlitePriority.TableExistsAsync(c, "LibraryFolders");
        bool hasFolderRelPath = await ColumnExistsAsync(c, "MediaFiles", "FolderRelativePath");

        var foldersByLibrary = new Dictionary<long, List<string>>();
        if (hasLibraryFoldersTable) {
            await using SqliteCommand lfCmd = c.CreateCommand();
            lfCmd.CommandText = "SELECT LibraryId, FolderPath FROM LibraryFolders";
            await using SqliteDataReader r = await lfCmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long libId = r.GetInt64(0);
                string folderPath = r.GetString(1);
                if (!foldersByLibrary.TryGetValue(libId, out var list)) foldersByLibrary[libId] = list = [];
                if (!string.IsNullOrWhiteSpace(folderPath)) list.Add(folderPath);
            }
        }

        string libTypeExpr = !hasLibrariesTable
            ? "'Standard'"
            : MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibraryType, hasIsFolder, hasIsReadOnlySidecar);

        bool hasOriginalFileName = await ColumnExistsAsync(c, "MediaFiles", "OriginalFileName");
        bool hasPartIndex = await ColumnExistsAsync(c, "MediaFiles", "PartIndex");
        bool hasEdition = await ColumnExistsAsync(c, "MediaFiles", "Edition");
        var filesByMovie = new Dictionary<long, List<MediaFileRow>>(movieIds.Length);
        int skippedMissingFiles = 0;
        await using (SqliteCommand query = c.CreateCommand()) {
            query.CommandText = hasLibrariesTable
                ? $"""
                  SELECT mf.MovieId, mf.Id, mf.FilePath, COALESCE(mf.FileSize,0),
                         {libTypeExpr},
                         COALESCE(mf.LibraryId,0),
                         {(hasFolderRelPath ? "COALESCE(mf.FolderRelativePath,'')" : "''")},
                         COALESCE(mf.ExistsState,'Present'),
                         {(hasOriginalFileName ? "COALESCE(mf.OriginalFileName,'')" : "''")},
                         COALESCE(mf.IsPrimary,0),
                         {(hasPartIndex ? "mf.PartIndex" : "NULL")},
                         {(hasEdition ? "COALESCE(mf.Edition,'')" : "''")}
                    FROM MediaFiles mf
                    LEFT JOIN Libraries l ON l.Id=mf.LibraryId
                   WHERE mf.MovieId IN (SELECT value FROM json_each($ids)) AND mf.MediaType='Video'
                   ORDER BY mf.MovieId, mf.IsPrimary DESC, mf.Id
                  """
                : $"""
                  SELECT mf.MovieId, mf.Id, mf.FilePath, COALESCE(mf.FileSize,0), 'Standard', 0, '',
                         COALESCE(mf.ExistsState,'Present'),
                         {(hasOriginalFileName ? "COALESCE(mf.OriginalFileName,'')" : "''")},
                         COALESCE(mf.IsPrimary,0),
                         {(hasPartIndex ? "mf.PartIndex" : "NULL")},
                         {(hasEdition ? "COALESCE(mf.Edition,'')" : "''")}
                    FROM MediaFiles mf
                   WHERE mf.MovieId IN (SELECT value FROM json_each($ids)) AND mf.MediaType='Video'
                   ORDER BY mf.MovieId, mf.IsPrimary DESC, mf.Id
                  """;
            query.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader r = await query.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                if (string.Equals(r.GetString(7), "Missing", StringComparison.OrdinalIgnoreCase)) {
                    skippedMissingFiles++;
                    continue;
                }
                long movieId = r.GetInt64(0);
                string filePath = r.GetString(2);
                long libraryId = r.GetInt64(5);
                string libRoot = ResolveLibraryRootForFile(filePath, libraryId, r.GetString(6), foldersByLibrary);
                bool isPrimary = r.GetInt64(9) != 0;
                int? partIndex = r.IsDBNull(10) ? null : Convert.ToInt32(r.GetInt64(10));
                string edition = r.IsDBNull(11) ? string.Empty : r.GetString(11);
                if (!filesByMovie.TryGetValue(movieId, out var list)) filesByMovie[movieId] = list = [];
                list.Add(new(r.GetInt64(1), filePath, r.GetInt64(3), r.GetString(4), libRoot, r.GetString(8), isPrimary, partIndex, edition));
            }
        }

        bool hasActorSource = await ColumnExistsAsync(c, "Actors", "Source");
        var linkedActorsByMovie = new Dictionary<long, List<CustomActorMatchInfo>>();
        await using (SqliteCommand linkedCmd = c.CreateCommand()) {
            linkedCmd.CommandText = hasActorSource
                ? """
                  SELECT ma.MovieId, a.Id, a.Name, COALESCE(a.Alias,''), COALESCE(a.Source,'Scraper')
                    FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId
                   WHERE ma.MovieId IN (SELECT value FROM json_each($ids)) AND a.Id>0
                   ORDER BY CASE WHEN a.Source='User' THEN 0 ELSE 1 END, ma.SortOrder, a.Id
                  """
                : """
                  SELECT ma.MovieId, a.Id, a.Name, COALESCE(a.Alias,''), 'Scraper'
                    FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId
                   WHERE ma.MovieId IN (SELECT value FROM json_each($ids)) AND a.Id>0
                   ORDER BY ma.SortOrder, a.Id
                  """;
            linkedCmd.Parameters.AddWithValueSafe("$ids", idsJson);
            await using SqliteDataReader r = await linkedCmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long movieId = r.GetInt64(0);
                if (!linkedActorsByMovie.TryGetValue(movieId, out var list)) linkedActorsByMovie[movieId] = list = [];
                list.Add(new(r.GetInt64(1), r.GetString(2), ActorCatalogService.SplitAliases(r.GetString(3)),
                    string.Equals(r.GetString(4), "User", StringComparison.OrdinalIgnoreCase)));
            }
        }

        var customActors = new List<CustomActorMatchInfo>();
        if (hasActorSource && useUncodedCleaning) {
            await using SqliteCommand customCmd = c.CreateCommand();
            string hasStdExpr = hasLibrariesTable
                ? $"""
                   EXISTS(
                       SELECT 1 FROM MovieActors ma
                         JOIN Movies m ON m.Id=ma.MovieId
                         JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                         JOIN Libraries l ON l.Id=mf.LibraryId AND COALESCE(l.IsEnabled,1)=1
                        WHERE ma.ActorId=a.Id AND {libTypeExpr}='Standard' AND COALESCE(trim(m.Code),'')<>''
                   )
                   """
                : "0";
            customCmd.CommandText = $"SELECT a.Id, a.Name, COALESCE(a.Alias,''), {hasStdExpr} FROM Actors a WHERE a.Id>0 AND a.Source='User'";
            await using SqliteDataReader r = await customCmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                long actorId = r.GetInt64(0);
                string actorName = r.GetString(1).Trim();
                string[] rawAliases = ActorCatalogService.SplitAliases(r.GetString(2));
                bool hasStdCoded = !r.IsDBNull(3) && r.GetInt64(3) == 1;
                if (ActorCatalogService.IsLikelyPollutedAliasSet(actorName, ActorCatalogService.CanonicalKey(actorName), rawAliases))
                    rawAliases = [];
                bool primaryHasCjk = actorName.Any(ch => ch is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF');
                string[] safeAliases = rawAliases
                    .Where(a => ActorNameSanitizer.IsSafeTokenForUncodedMatch(a)
                        && (!hasStdCoded || !primaryHasCjk || !a.All(ch => ch < 128)))
                    .ToArray();
                if (!ActorNameSanitizer.IsSafeTokenForUncodedMatch(actorName) && safeAliases.Length == 0)
                    continue;
                customActors.Add(new(actorId, actorName, safeAliases, true));
            }
        }

        var knownTagAndActorNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownTagNamesOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownPreservableLabelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownActorNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (useUncodedCleaning) {
            foreach (string s in StarRatingTags) { knownTagNamesOnly.Add(s); knownTagAndActorNames.Add(s); }
            foreach (string s in StatusBadgeTags) { knownTagNamesOnly.Add(s); knownTagAndActorNames.Add(s); }
            foreach (string s in BuiltInCommonLabelNames) {
                knownTagNamesOnly.Add(s);
                knownTagAndActorNames.Add(s);
                knownPreservableLabelNames.Add(s);
            }
            knownTagNamesOnly.Add(ManyActorsPlaceholder);
            knownTagAndActorNames.Add(ManyActorsPlaceholder);
            if (await SqlitePriority.TableExistsAsync(c, "Tags", token)) {
                await using SqliteCommand tagCmd = c.CreateCommand();
                tagCmd.CommandText = hasTagSource
                    ? "SELECT Name, COALESCE(Source,'User') FROM Tags"
                    : "SELECT Name, 'User' FROM Tags";
                await using SqliteDataReader tr = await tagCmd.ExecuteReaderAsync(token);
                while (await tr.ReadAsync(token)) {
                    string name = tr.IsDBNull(0) ? string.Empty : tr.GetString(0).Trim();
                    string src = tr.IsDBNull(1) ? "User" : tr.GetString(1).Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    knownTagNamesOnly.Add(name);
                    knownTagAndActorNames.Add(name);
                    if ((src.Equals("User", StringComparison.OrdinalIgnoreCase) || src.Equals("LegacyLabel", StringComparison.OrdinalIgnoreCase))
                        && !StarRatingTags.Contains(name)
                        && !StatusBadgeTags.Contains(name)
                        && !name.Equals(ManyActorsPlaceholder, StringComparison.OrdinalIgnoreCase)) {
                        knownPreservableLabelNames.Add(name);
                    }
                }
            }
            foreach (CustomActorMatchInfo actor in customActors) {
                if (!string.IsNullOrWhiteSpace(actor.Name)) {
                    string a = actor.Name.Trim();
                    knownTagAndActorNames.Add(a);
                    knownActorNames.Add(a);
                }
                foreach (string alias in actor.Aliases) {
                    if (!string.IsNullOrWhiteSpace(alias)) {
                        string al = alias.Trim();
                        knownTagAndActorNames.Add(al);
                        knownActorNames.Add(al);
                    }
                }
            }
            foreach (var list in linkedActorsByMovie.Values) {
                foreach (CustomActorMatchInfo actor in list) {
                    if (!string.IsNullOrWhiteSpace(actor.Name)) {
                        string a = actor.Name.Trim();
                        knownTagAndActorNames.Add(a);
                        knownActorNames.Add(a);
                    }
                    foreach (string alias in actor.Aliases) {
                        if (!string.IsNullOrWhiteSpace(alias)) {
                            string al = alias.Trim();
                            knownTagAndActorNames.Add(al);
                            knownActorNames.Add(al);
                        }
                    }
                }
            }
            knownTagNamesOnly.ExceptWith(knownActorNames);
            knownPreservableLabelNames.ExceptWith(knownActorNames);
        }
        bool hasJournalTable = useUncodedCleaning && await SqlitePriority.TableExistsAsync(c, "FileOperationJournal", token);

        var dirStemsCache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var batchNumberCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var drafts = new List<DraftItem>(movieIds.Length);
        var readOnlyBlockedItems = new List<OrganizerItem>();
        int skippedUncoded = 0;
        int skippedReadOnly = 0;
        int recoveredOriginalTitleCount = 0;
        bool anyManualAttention = false;
        bool canUseAiShorten = aiService is not null && await aiService.IsShortenEnabledAsync(token);
        var shortenInputs = new List<AiMetadataService.AiShortenStemBatchInput>();

        foreach (long movieId in movieIds) {
            if (!movieValues.TryGetValue(movieId, out RenameValues? values)) continue;
            if (!filesByMovie.TryGetValue(movieId, out var files) || files.Count == 0) continue;

            var writableFiles = new List<MediaFileRow>(files.Count);
            foreach (MediaFileRow candidateFile in files) {
                if (string.Equals(candidateFile.LibraryType, nameof(LibraryType.Imported), StringComparison.OrdinalIgnoreCase)) {
                    skippedReadOnly++;
                    readOnlyBlockedItems.Add(new(
                        movieId,
                        candidateFile.Id,
                        candidateFile.Path,
                        candidateFile.Path,
                        destination is null ? "Rename" : "MoveAndRename",
                        false,
                        "只读资料库禁止重命名或移动原文件",
                        candidateFile.Size,
                        "ReadOnly",
                        "只读资料库禁止重命名或移动原文件"));
                } else {
                    writableFiles.Add(candidateFile);
                }
            }
            if (writableFiles.Count == 0) continue;
            files = writableFiles;

            bool isCoded = IsValidRenameMovieCode(values.Code);
            bool clearDirtyCode = !isCoded && IsDirtyClearableCode(values.Code, knownTagAndActorNames);
            string? dirtyCodeTrimmed = clearDirtyCode ? values.Code.Trim('+', '-', ' ') : null;
            if (!isCoded && skipUncoded) {
                bool hasCustomOverride = customFileNames is not null && files.Any(f => customFileNames.TryGetValue(f.Id, out string? v) && !string.IsNullOrWhiteSpace(v));
                if (!hasCustomOverride) {
                    skippedUncoded++;
                    continue;
                }
            }

            List<CustomActorMatchInfo> linkedActors = linkedActorsByMovie.TryGetValue(movieId, out var foundLinked)
                ? foundLinked
                : [];
            if (files.Count > 1) {
                files.Sort((left, right) => {
                    int lp = ExtractExplicitPartIndex(left.Path, left.PartIndex, values.Code, left.OriginalFileName) ?? int.MaxValue;
                    int rp = ExtractExplicitPartIndex(right.Path, right.PartIndex, values.Code, right.OriginalFileName) ?? int.MaxValue;
                    int cmp = lp.CompareTo(rp);
                    if (cmp != 0) return cmp;
                    cmp = (right.IsPrimary ? 1 : 0).CompareTo(left.IsPrimary ? 1 : 0);
                    return cmp != 0 ? cmp : left.Id.CompareTo(right.Id);
                });
            }
            var (editionKeyByFileId, editionTagByFileId, hasSubtitleByFileId, hasMixedEditions, hasMixedSubtitles, partNumberByFileId, partTokenByFileId, codeEditionSuffixByFileId) =
                AnalyzeMultiFileRenameLayout(files, values.Code, values.Labels);

            HashSet<string> movieKnownTagNamesOnly = useUncodedCleaning
                ? new HashSet<string>(knownTagNamesOnly, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> movieKnownTagAndActorNames = useUncodedCleaning
                ? new HashSet<string>(knownTagAndActorNames, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (useUncodedCleaning) {
                AddMovieOwnTokens(movieKnownTagNamesOnly, values.Labels);
                AddMovieOwnTokens(movieKnownTagNamesOnly, values.Categories);
                foreach (string t in movieKnownTagNamesOnly) movieKnownTagAndActorNames.Add(t);
                AddMovieOwnTokens(movieKnownTagAndActorNames, values.Actors);
                foreach (CustomActorMatchInfo actor in linkedActors) {
                    if (!string.IsNullOrWhiteSpace(actor.Name)) {
                        movieKnownTagNamesOnly.Remove(actor.Name.Trim());
                        movieKnownTagAndActorNames.Add(actor.Name.Trim());
                    }
                    foreach (string alias in actor.Aliases) {
                        if (!string.IsNullOrWhiteSpace(alias)) {
                            movieKnownTagNamesOnly.Remove(alias.Trim());
                            movieKnownTagAndActorNames.Add(alias.Trim());
                        }
                    }
                }
            }

            UncodedCleanResult? movieGibberishClean = null;
            bool movieGibberishRecovered = false;

            var movieDraftTargets = new Dictionary<string, int>(PathComparer);
            var movieDraftStartIndex = drafts.Count;

            bool codedTemplateHasCode = codedTemplate.Contains("{Code}", StringComparison.OrdinalIgnoreCase)
                || codedTemplate.Contains("{VID}", StringComparison.OrdinalIgnoreCase);
            bool codedTemplateHasLabel = codedTemplate.Contains("{Label}", StringComparison.OrdinalIgnoreCase);

            bool preserveCodeSuffix = settings.PreserveCodeSuffix;

            // Precompute tentative coded stems so mixed editions / mixed subtitles without {Label} only append
            // Chinese fallback (-无码/-AI破解/-有码/-字幕) when preserved suffixes do not already disambiguate them.
            var tentativeCodedBaseById = new Dictionary<long, string>(files.Count);
            if ((isCoded || !useUncodedCleaning) && files.Count > 1 && (hasMixedEditions || hasMixedSubtitles) && !codedTemplateHasLabel) {
                foreach (MediaFileRow candidateFile in files) {
                    if (customFileNames is not null && customFileNames.TryGetValue(candidateFile.Id, out string? ov) && !string.IsNullOrWhiteSpace(ov))
                        continue;
                    string? fFolder = UncodedTitleCleaner.ExtractFolderCreator(candidateFile.Path, candidateFile.LibraryRoot, candidateFile.LibraryType);
                    string? fEditionTag = editionTagByFileId.GetValueOrDefault(candidateFile.Id);
                    bool fHasSub = hasSubtitleByFileId.GetValueOrDefault(candidateFile.Id);
                    RenameValues fValues = values with { Labels = BuildFileSpecificLabels(values.Labels, fEditionTag, fHasSub, hasMixedEditions, hasMixedSubtitles) };
                    string fPartToken = partTokenByFileId.GetValueOrDefault(candidateFile.Id, string.Empty);
                    string fEditionSuffix = preserveCodeSuffix ? codeEditionSuffixByFileId.GetValueOrDefault(candidateFile.Id, string.Empty) : string.Empty;
                    string fCodeSuffix = fEditionSuffix + (codedTemplateHasCode ? fPartToken : string.Empty);
                    string fBase = ApplyTemplate(codedTemplate, fValues, informationSeparator, listSeparator, trimTitle, fFolder, codedTemplateHasCode ? fCodeSuffix : null);
                    tentativeCodedBaseById[candidateFile.Id] = fBase;
                }
            }
            var collidingMixedBases = tentativeCodedBaseById
                .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(kv => editionKeyByFileId.GetValueOrDefault(kv.Key, string.Empty)).Distinct(StringComparer.Ordinal).Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var collidingSubtitleBases = tentativeCodedBaseById
                .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(kv => hasSubtitleByFileId.GetValueOrDefault(kv.Key)).Distinct().Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (int index = 0; index < files.Count; index++) {
                MediaFileRow file = files[index];
                string targetDir = destination ?? Path.GetDirectoryName(file.Path)!;
                string ext = Path.GetExtension(file.Path);
                int assignedPart = partNumberByFileId.GetValueOrDefault(file.Id, 0);
                string partToken = partTokenByFileId.GetValueOrDefault(file.Id, assignedPart > 0 ? $"-part{assignedPart}" : string.Empty);
                string partSuffix = assignedPart > 0 ? $"-part{assignedPart}" : string.Empty;
                string fileCodeEditionSuffix = (isCoded && preserveCodeSuffix) ? codeEditionSuffixByFileId.GetValueOrDefault(file.Id, string.Empty) : string.Empty;
                string? fileEditionTag = editionTagByFileId.GetValueOrDefault(file.Id);
                bool fileHasSubtitle = hasSubtitleByFileId.GetValueOrDefault(file.Id);
                RenameValues fileValues = files.Count > 1 && (hasMixedEditions || hasMixedSubtitles)
                    ? values with { Labels = BuildFileSpecificLabels(values.Labels, fileEditionTag, fileHasSubtitle, hasMixedEditions, hasMixedSubtitles) }
                    : values;

                if (customFileNames is not null
                    && customFileNames.TryGetValue(file.Id, out string? rawOverride)
                    && !string.IsNullOrWhiteSpace(rawOverride)) {
                    string overrideName = rawOverride.Trim();
                    string overrideStem = !string.IsNullOrEmpty(ext) && overrideName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                        ? overrideName[..^ext.Length]
                        : Path.GetFileNameWithoutExtension(overrideName);
                    if (string.IsNullOrWhiteSpace(overrideStem)) overrideStem = Path.GetFileNameWithoutExtension(file.Path);
                    string safeTargetFileName = UncodedTitleCleaner.ClampUtf8Bytes(overrideStem, ext, 240);
                    string target = Path.Combine(targetDir, safeTargetFileName);
                    string? derivedCleanTitle = DeriveCleanTitleFromCustomStem(Path.GetFileNameWithoutExtension(safeTargetFileName), values.Labels, partSuffix);
                    CustomActorMatchInfo? customHit = null;
                    if (!isCoded && customActors.Count > 0) {
                        string? overrideFolderCreator = UncodedTitleCleaner.ExtractFolderCreator(file.Path, file.LibraryRoot, file.LibraryType);
                        customHit = UncodedTitleCleaner.FindBestActorMatch(derivedCleanTitle ?? overrideStem, customActors)
                            ?? UncodedTitleCleaner.FindBestActorMatch(values.Title, customActors)
                            ?? (!string.IsNullOrWhiteSpace(overrideFolderCreator) ? UncodedTitleCleaner.FindBestActorMatch(overrideFolderCreator, customActors) : null);
                        if (customHit is not null && linkedActors.Any(a => a.Id == customHit.Id))
                            customHit = null;
                    }
                    drafts.Add(new(
                        movieId,
                        file.Id,
                        file.Path,
                        target,
                        NormalizePath(target),
                        file.Size,
                        isCoded ? "Coded" : "Uncoded",
                        "已手动编辑新文件名",
                        derivedCleanTitle,
                        customHit?.Id,
                        customHit?.Name,
                        false,
                        clearDirtyCode,
                        false));
                    continue;
                }

                string? folderCreator = UncodedTitleCleaner.ExtractFolderCreator(file.Path, file.LibraryRoot, file.LibraryType);
                if (isCoded || !useUncodedCleaning) {
                    string codeSuffix = codedTemplateHasCode ? (fileCodeEditionSuffix + partToken) : string.Empty;
                    string baseName = tentativeCodedBaseById.TryGetValue(file.Id, out string? precomputedBase)
                        ? precomputedBase
                        : ApplyTemplate(codedTemplate, fileValues, informationSeparator, listSeparator, trimTitle, folderCreator, codedTemplateHasCode ? codeSuffix : null);
                    if (files.Count > 1 && hasMixedEditions && !codedTemplateHasLabel && collidingMixedBases.Contains(baseName)) {
                        string? fallbackTag = fileEditionTag switch {
                            "AI-破解" => "AI破解",
                            _ => fileEditionTag,
                        };
                        if (!string.IsNullOrWhiteSpace(fallbackTag)
                            && !baseName.Contains(fallbackTag, StringComparison.OrdinalIgnoreCase)) {
                            baseName = $"{baseName}-{fallbackTag}";
                        }
                    }
                    if (files.Count > 1 && hasMixedSubtitles && !codedTemplateHasLabel
                        && fileHasSubtitle
                        && collidingSubtitleBases.Contains(tentativeCodedBaseById.GetValueOrDefault(file.Id, baseName))
                        && !baseName.Contains("字幕", StringComparison.OrdinalIgnoreCase)) {
                        baseName = $"{baseName}-字幕";
                    }
                    string tailExtension = codedTemplateHasCode ? ext : (partToken + ext);
                    string finalFileName = UncodedTitleCleaner.ClampUtf8Bytes(baseName, tailExtension, 240);
                    string target = Path.Combine(targetDir, finalFileName);
                    string normTarget = NormalizePath(target);
                    movieDraftTargets[normTarget] = movieDraftTargets.GetValueOrDefault(normTarget, 0) + 1;
                    drafts.Add(new(
                        movieId,
                        file.Id,
                        file.Path,
                        target,
                        normTarget,
                        file.Size,
                        isCoded ? "Coded" : "Uncoded",
                        isCoded ? "有番号标准规则" : "标准模板规则",
                        null,
                        null,
                        null,
                        false,
                        clearDirtyCode,
                        false));
                } else {
                    if (!dirStemsCache.TryGetValue(targetDir, out HashSet<string>? existingStems)) {
                        existingStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        try {
                            if (Directory.Exists(targetDir)) {
                                foreach (string path in Directory.EnumerateFiles(targetDir)) {
                                    string? s = Path.GetFileNameWithoutExtension(path);
                                    if (!string.IsNullOrWhiteSpace(s)) existingStems.Add(s);
                                }
                            }
                        } catch { /* remote/unavailable dir handled by ValidateCurrent */ }
                        dirStemsCache[targetDir] = existingStems;
                    }

                    UncodedCleanResult clean;
                    bool recoveredFromHistory = false;
                    bool itemAiRecommended = false;
                    bool itemAiShortenEligible = false;
                    string currentFileStem = Path.GetFileNameWithoutExtension(file.Path).Trim();
                    if (movieGibberishClean is not null) {
                        clean = movieGibberishClean;
                        recoveredFromHistory = movieGibberishRecovered;
                    } else {
                        var cleanContext = new UncodedCleanContext {
                            Settings = settings,
                            CustomActors = customActors,
                            LinkedActors = linkedActors,
                            LibraryType = file.LibraryType,
                            LibraryRoot = file.LibraryRoot,
                            SourcePath = file.Path,
                            ExistingStemsInTargetDir = existingStems,
                        };
                        foreach (var kvp in batchNumberCounters)
                            cleanContext.BatchNumberCounters[kvp.Key] = kvp.Value;

                        string dbTitle = values.Title.Trim();
                        string originalFileStem = !string.IsNullOrWhiteSpace(file.OriginalFileName)
                            ? Path.GetFileNameWithoutExtension(file.OriginalFileName).Trim()
                            : string.Empty;
                        bool IsUsableStem(string candidate) =>
                            !string.IsNullOrWhiteSpace(candidate)
                            && !UncodedTitleCleaner.IsBrokenTagOnlyStem(candidate, dirtyCodeTrimmed, movieKnownTagAndActorNames, movieKnownTagNamesOnly, allowSingleTag: true);

                        string? linkedActorPrefix = linkedActors
                            .OrderByDescending(a => a.IsUserSource)
                            .Select(a => a.Name)
                            .FirstOrDefault();
                        bool currentHasAutoNumber = UncodedTitleCleaner.TryExtractExistingAutoNumber(
                            currentFileStem, settings.GibberishPrefix, folderCreator, out string currentAutoNumber, linkedActorPrefix, settings.GibberishDigits);
                        bool dbTitleIsGibberishOrEmpty = string.IsNullOrWhiteSpace(dbTitle)
                            || UncodedTitleCleaner.TryDetectGibberish(dbTitle, out _);

                        string inputStem;
                        if (currentHasAutoNumber && dbTitleIsGibberishOrEmpty) {
                            inputStem = currentAutoNumber;
                        } else if (IsUsableStem(dbTitle)) {
                            inputStem = dbTitle;
                        } else if (IsUsableStem(currentFileStem)) {
                            inputStem = currentFileStem;
                        } else if (IsUsableStem(originalFileStem)) {
                            inputStem = originalFileStem;
                            recoveredFromHistory = true;
                        } else {
                            string? journalStem = hasJournalTable
                                ? await FindRecoveredJournalStemAsync(c, file.Id, dirtyCodeTrimmed, movieKnownTagAndActorNames, movieKnownTagNamesOnly, token)
                                : null;
                            if (!string.IsNullOrWhiteSpace(journalStem)) {
                                inputStem = journalStem;
                                recoveredFromHistory = true;
                            } else {
                                inputStem = !string.IsNullOrWhiteSpace(originalFileStem)
                                    ? originalFileStem
                                    : (!string.IsNullOrWhiteSpace(dbTitle) ? dbTitle : currentFileStem);
                            }
                        }

                        if (settings.EnableGibberishNumbering
                            && UncodedTitleCleaner.TryExtractLeadingPureNumericFromTaggedStem(inputStem, movieKnownTagAndActorNames, out string numericLead)) {
                            inputStem = numericLead;
                        } else if (inputStem.Contains('+', StringComparison.Ordinal)
                            && !UncodedTitleCleaner.IsBrokenLegacyTagName(inputStem)
                            && !UncodedTitleCleaner.IsBrokenTagOnlyStem(inputStem, dirtyCodeTrimmed, movieKnownTagAndActorNames, movieKnownTagNamesOnly, allowSingleTag: true)) {
                            var movieOwnTagAndActorNames = new HashSet<string>(movieKnownTagAndActorNames, StringComparer.OrdinalIgnoreCase);
                            string starTag = FormatStarRating(values.UserRating, values.Labels);
                            if (!string.IsNullOrEmpty(starTag)) movieOwnTagAndActorNames.Add(starTag);
                            movieOwnTagAndActorNames.Add(ManyActorsPlaceholder);
                            if (UncodedTitleCleaner.TryStripTrailingKnownTags(inputStem, movieOwnTagAndActorNames, out string ownBaseStem))
                                inputStem = ownBaseStem;
                        }

                        if (!recoveredFromHistory && !IsUsableStem(inputStem) && !UncodedTitleCleaner.IsBrokenLegacyTagName(inputStem)) {
                            string deduped = UncodedTitleCleaner.DeduplicatePlusSegments(UncodedTitleCleaner.SanitizeFileNameChars(inputStem));
                            if (string.IsNullOrWhiteSpace(deduped)) deduped = "未命名";
                            clean = new(deduped, deduped, "历史残缺名（已无原始主体，建议在输入框手改）", false, true, null, null, null, null);
                        } else {
                            clean = UncodedTitleCleaner.Clean(inputStem, ext, cleanContext);
                            if (clean.IsGibberish && currentHasAutoNumber) {
                                clean = new(
                                    currentAutoNumber,
                                    currentAutoNumber,
                                    $"保留已有自动编号({currentAutoNumber})",
                                    IsGibberish: false,
                                    NeedsManualAttention: false,
                                    clean.DetectedActorId,
                                    clean.DetectedActorName,
                                    null,
                                    folderCreator);
                            } else {
                                foreach (var kvp in cleanContext.BatchNumberCounters)
                                    batchNumberCounters[kvp.Key] = kvp.Value;
                            }
                            if (canUseAiShorten
                                && settings.MaxTitleWidth > 0
                                && !clean.IsGibberish
                                && !currentHasAutoNumber
                                && (clean.Reason.Contains("柔和截断", StringComparison.Ordinal)
                                    || UncodedTitleCleaner.DisplayWidth(inputStem) > settings.MaxTitleWidth)) {
                                string shortenSource = inputStem.Length >= clean.CleanStem.Length ? inputStem : clean.CleanStem;
                                AiShortenStemResult? aiShorten = await aiService!.TryShortenStemAsync(
                                    shortenSource,
                                    dirtyCodeTrimmed,
                                    values.Title,
                                    settings.MaxTitleWidth,
                                    token,
                                    allowRemoteCall: false);
                                if (aiShorten is not null) {
                                    itemAiRecommended = true;
                                    string aiWidthSummary = $"AI 推荐命名(≤{Math.Max(1, settings.MaxTitleWidth / 2)}字)";
                                    clean = clean with {
                                        CleanStem = aiShorten.Stem,
                                        CleanTitleForDb = aiShorten.Stem,
                                        Reason = string.IsNullOrWhiteSpace(clean.Reason) ? aiWidthSummary : $"{clean.Reason}；{aiWidthSummary}",
                                    };
                                } else {
                                    itemAiShortenEligible = true;
                                    shortenInputs.Add(new(file.Id, shortenSource, dirtyCodeTrimmed, values.Title));
                                }
                            }
                        }

                        if (clean.IsGibberish) {
                            movieGibberishClean = clean;
                            movieGibberishRecovered = recoveredFromHistory;
                        }
                    }

                    if (recoveredFromHistory) recoveredOriginalTitleCount++;
                    if (clean.NeedsManualAttention) anyManualAttention = true;

                    // Deduplicate labels, star ratings & actor names already represented in CleanStem
                    var stemTokens = SplitStemPlusTokens(clean.CleanStem);
                    var preservedTags = new List<string>();
                    string effectiveRawLabels = values.Labels;
                    if (recoveredFromHistory
                        && currentFileStem.Contains('+', StringComparison.Ordinal)
                        && UncodedTitleCleaner.IsBrokenTagOnlyStem(currentFileStem, dirtyCodeTrimmed, movieKnownTagAndActorNames, movieKnownTagNamesOnly, allowSingleTag: true)) {
                        var existingLabelSet = new HashSet<string>(
                            values.Labels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                            StringComparer.OrdinalIgnoreCase);
                        var movieActorTokens = new HashSet<string>(
                            values.Actors.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                            StringComparer.OrdinalIgnoreCase);
                        foreach (CustomActorMatchInfo actor in linkedActors) {
                            if (!string.IsNullOrWhiteSpace(actor.Name)) movieActorTokens.Add(actor.Name.Trim());
                            foreach (string alias in actor.Aliases) {
                                if (!string.IsNullOrWhiteSpace(alias)) movieActorTokens.Add(alias.Trim());
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(clean.DetectedActorName))
                            movieActorTokens.Add(clean.DetectedActorName.Trim());
                        var seenPreserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string seg in currentFileStem.Trim('+', '-', ' ').Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                            if (seg == "0"
                                || StarRatingTags.Contains(seg)
                                || StatusBadgeTags.Contains(seg)
                                || seg.Equals(ManyActorsPlaceholder, StringComparison.OrdinalIgnoreCase)) {
                                continue;
                            }
                            if (!knownPreservableLabelNames.Contains(seg) && !movieKnownTagNamesOnly.Contains(seg))
                                continue;
                            if (existingLabelSet.Contains(seg) || movieActorTokens.Contains(seg) || stemTokens.Contains(seg))
                                continue;
                            if (seenPreserved.Add(seg))
                                preservedTags.Add(seg);
                        }
                        if (preservedTags.Count > 0) {
                            effectiveRawLabels = string.IsNullOrWhiteSpace(values.Labels)
                                ? string.Join(" - ", preservedTags)
                                : $"{values.Labels} - {string.Join(" - ", preservedTags)}";
                        }
                    }

                    string filteredLabels = FilterRedundantLabels(effectiveRawLabels, clean.CleanStem, clean.DetectedActorName, linkedActors);
                    string starWord = FormatStarRating(values.UserRating, values.Labels);
                    bool stemAlreadyHasStar = !string.IsNullOrEmpty(starWord) && stemTokens.Contains(starWord);
                    bool uncodedTemplateHasRating = uncodedTemplate.Contains("{Rating}", StringComparison.OrdinalIgnoreCase);
                    string effectiveLabelsPreview = FormatLabelsForTemplate(filteredLabels, excludeStarTags: uncodedTemplateHasRating);
                    string filteredActors = FilterRedundantActors(values.Actors, clean.CleanStem, clean.DetectedActorName, linkedActors, effectiveLabelsPreview);
                    string? effectiveFolder = IsFolderRedundantWithActor(folderCreator, clean, linkedActors, customActors)
                        ? string.Empty
                        : folderCreator;

                    RenameValues renderedValues = values with {
                        Title = clean.CleanStem,
                        Labels = filteredLabels,
                        Actors = filteredActors,
                        UserRating = stemAlreadyHasStar ? 0 : values.UserRating,
                    };

                    string baseName = ApplyTemplate(uncodedTemplate, renderedValues, informationSeparator, listSeparator, trimTitle: true, folderName: effectiveFolder);
                    if (files.Count > 1 && hasMixedEditions && !uncodedTemplate.Contains("{Label}", StringComparison.OrdinalIgnoreCase)) {
                        string? fallbackTag = fileEditionTag switch {
                            "AI-破解" => "AI破解",
                            _ => fileEditionTag,
                        };
                        if (!string.IsNullOrWhiteSpace(fallbackTag)
                            && !baseName.Contains(fallbackTag, StringComparison.OrdinalIgnoreCase)) {
                            baseName = $"{baseName}-{fallbackTag}";
                        }
                    }
                    string finalFileName = UncodedTitleCleaner.ClampUtf8Bytes(baseName, partSuffix + ext, 240);
                    string target = Path.Combine(targetDir, finalFileName);
                    string normTarget = NormalizePath(target);
                    movieDraftTargets[normTarget] = movieDraftTargets.GetValueOrDefault(normTarget, 0) + 1;
                    string finalStemWithoutExt = Path.GetFileNameWithoutExtension(finalFileName);
                    existingStems.Add(finalStemWithoutExt);
                    var reasonParts = new List<string>();
                    if (recoveredFromHistory) reasonParts.Add("已从原始文件名恢复标题");
                    if (preservedTags.Count > 0) reasonParts.Add($"保留旧名标签：{string.Join("、", preservedTags)}");
                    if (!string.IsNullOrWhiteSpace(clean.Reason)) reasonParts.Add(clean.Reason);
                    string effectiveReason = string.Join("；", reasonParts);

                    drafts.Add(new(
                        movieId,
                        file.Id,
                        file.Path,
                        target,
                        normTarget,
                        file.Size,
                        "Uncoded",
                        effectiveReason,
                        clean.CleanTitleForDb,
                        clean.DetectedActorId,
                        clean.DetectedActorName,
                        clean.NeedsManualAttention,
                        clearDirtyCode,
                        clean.IsGibberish,
                        false,
                        itemAiRecommended,
                        itemAiShortenEligible));
                }
            }

            if (files.Count > 1 && movieDraftTargets.Values.Any(count => count > 1)) {
                for (int d = movieDraftStartIndex; d < drafts.Count; d++) {
                    if (movieDraftTargets.GetValueOrDefault(drafts[d].NormalizedTarget, 0) > 1) {
                        drafts[d] = drafts[d] with { IsSameEditionCollision = true };
                    }
                }
            }
        }

        var existingPaths = new Dictionary<string, HashSet<long>>(PathComparer);
        var batchTargetCounts = new Dictionary<string, int>(PathComparer);
        if (drafts.Count > 0) {
            foreach (DraftItem draft in drafts) {
                batchTargetCounts[draft.NormalizedTarget] = batchTargetCounts.GetValueOrDefault(draft.NormalizedTarget, 0) + 1;
            }
            string[] normalizedTargets = drafts.Select(d => d.NormalizedTarget).Distinct(PathComparer).ToArray();
            await using SqliteCommand dupCmd = c.CreateCommand();
            dupCmd.CommandText = "SELECT FilePath,NormalizedPath,Id FROM MediaFiles WHERE NormalizedPath IN (SELECT value FROM json_each($targets))";
            dupCmd.Parameters.AddWithValueSafe("$targets", JsonSerializer.Serialize(normalizedTargets));
            await using SqliteDataReader r = await dupCmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) {
                string existingFilePath = r.IsDBNull(0) ? string.Empty : r.GetString(0);
                string dbNormalized = r.IsDBNull(1) ? string.Empty : r.GetString(1);
                string normalized = !string.IsNullOrWhiteSpace(existingFilePath) ? NormalizePath(existingFilePath) : dbNormalized;
                if (string.IsNullOrWhiteSpace(normalized)) continue;
                if (!existingPaths.TryGetValue(normalized, out var ids)) existingPaths[normalized] = ids = [];
                ids.Add(r.GetInt64(2));
            }
        }

        var items = new List<OrganizerItem>(drafts.Count + readOnlyBlockedItems.Count);
        items.AddRange(readOnlyBlockedItems);
        string operation = destination is null ? "Rename" : "MoveAndRename";
        int alreadyRenamedCount = 0;
        var activeDrafts = new List<DraftItem>(drafts.Count);
        var batchVacatedByPath = new Dictionary<string, long>(PathComparer);
        foreach (var draft in drafts) {
            bool sameExistingPath = File.Exists(draft.Source)
                && string.Equals(Path.GetFullPath(draft.Source), Path.GetFullPath(draft.Target), StringComparison.Ordinal);
            if (sameExistingPath && !draft.NeedsManualAttention && !draft.IsSameEditionCollision) {
                alreadyRenamedCount++;
                continue;
            }
            activeDrafts.Add(draft);
            if (!sameExistingPath
                && batchTargetCounts.GetValueOrDefault(draft.NormalizedTarget, 0) == 1
                && File.Exists(draft.Source)) {
                string normSrc = NormalizePath(draft.Source);
                if (!batchVacatedByPath.ContainsKey(normSrc))
                    batchVacatedByPath[normSrc] = draft.FileId;
            }
        }
        var batchVacatedSet = batchVacatedByPath.Keys.ToHashSet(PathComparer);

        foreach (var draft in activeDrafts) {
            string? conflict = ValidateCurrent(draft.Source, draft.Target, batchVacatedSet);
            if (draft.IsSameEditionCollision) {
                conflict = "同版本目标文件名冲突（疑似重复副本），请先前往「重复影片 → 同片多文件排查」清理后再重命名。";
            } else if (conflict is null && batchTargetCounts.GetValueOrDefault(draft.NormalizedTarget, 0) > 1) {
                conflict = "同批次存在重复目标路径，请修改文件名后再执行。";
            }
            if (conflict is null && existingPaths.TryGetValue(draft.NormalizedTarget, out var matchingIds)
                && matchingIds.Any(id => id != draft.FileId
                    && !(batchVacatedByPath.TryGetValue(draft.NormalizedTarget, out long vacatingId) && vacatingId == id))) {
                conflict = "数据库中已有相同目标路径，禁止覆盖。";
            }
            items.Add(new(
                draft.MovieId,
                draft.FileId,
                draft.Source,
                draft.Target,
                operation,
                conflict is null,
                conflict,
                draft.Size,
                draft.RuleKind,
                draft.Reason,
                draft.SuggestedCleanTitle,
                draft.DetectedActorId,
                draft.DetectedActorName,
                draft.NeedsManualAttention,
                draft.IsAutoNumbered,
                draft.AiRecommended,
                draft.AiShortenEligible));
        }

        var warnings = new List<string>();
        if (skippedReadOnly > 0)
            warnings.Add($"已拦截 {skippedReadOnly} 个来自只读资料库的文件：只读资料库禁止重命名或移动原文件。");
        if (skippedUncoded > 0)
            warnings.Add($"已按设置跳过 {skippedUncoded} 部无番号影片。");
        if (skippedMissingFiles > 0)
            warnings.Add($"已自动忽略 {skippedMissingFiles} 条已缺失的历史文件记录（仅针对磁盘现存文件生成重命名计划）；如需彻底移除失效记录，可在「媒体库」执行清理缺失记录。");
        if (recoveredOriginalTitleCount > 0)
            warnings.Add($"已自动从原始文件名/整理记录恢复 {recoveredOriginalTitleCount} 项此前缺失标题的片名；确认重命名后将一并写回标题并清理异常识别码。");
        if (anyManualAttention)
            warnings.Add("部分文件为历史残缺名或异常翻译，建议直接在下方「新文件名」输入框微调后再确认。");

        var clearDirtyCodeByFileId = drafts
            .Where(d => d.ClearDirtyCode)
            .ToDictionary(d => d.FileId, d => true);
        return new(items, warnings, clearDirtyCodeByFileId.Count > 0 ? clearDirtyCodeByFileId : null, alreadyRenamedCount, shortenInputs);
    }

    internal const int MaxIndividualActorsInFileName = 5;
    internal const string ManyActorsPlaceholder = "多位演员";

    private static readonly string[] BuiltInCommonLabelNames = [
        "短片", "国产", "欧美", "日韩", "外国", "无码", "有码", "字幕", "国语", "中字",
        "AI-破解", "换脸AI", "骑兵", "步兵", "不露脸", "白虎", "丝袜", "黑丝", "白丝", "肉丝",
        "制服", "紧身裤", "大屌", "高颜值", "好身材", "好身材大长腿", "娇小可爱清纯", "清纯", "纯欲", "反差",
        "萝莉", "人妻", "少妇", "熟女", "御姐", "巨乳", "大奶", "持续", "持续输出", "多人",
        "双飞", "群P", "剧情", "特写", "口交", "足交", "内射", "中出", "潮吹", "颜射",
        "后入", "爆操", "强制", "按摩", "调教", "露出", "偷拍", "自拍", "探花", "主播",
        "网红", "福利姬", "母狗", "绿帽", "乱伦", "重命名", "寻找出处"
    ];

    internal sealed record CodeDecorationInfo(
        string EditionSuffix,
        string PartToken,
        int? PartNumber,
        bool IsLegacyTail,
        bool IsLetterPart);

    private static readonly Regex ExplicitPartSuffixRegex = new(
        @"(?:[-_\s](?<kw>part|cd|disc|disk)|[-_\s]?分集)[-_\s]*(?<num>0?[1-9]|[1-9]\d)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadQualityNoiseTokenRegex = new(
        @"^[-_.\s]*(?:AI4K|UPSCALE|2160P|1080P|720P|480P|HDR|REMASTER|FHD|UHD|HD|SD|4KS|8K|4K|2K|1K|VR|HEVC|H\.?26[45]|AV1|X26[45])(?=$|[^A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadUcTokenRegex = new(
        @"^[-_.\s]*(?:UC|CU)(?=$|[^A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadUTokenRegex = new(
        @"^[-_.\s]*U(?=$|[^A-Za-z0-9])(?!-(?!(?:C|CH|CHS|CHT|SUB|UC|CU|UNC|LEAK|LTX(?:MAX)?|LXT|UMR|PJ|RESTORED|HD|FHD|UHD|SD|4K|2K|8K|VR|AI|CD|PART|DISC|DISK)(?=$|[^A-Za-z0-9]))[A-Za-z]{2,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadCTokenRegex = new(
        @"^[-_.\s]*(?:CHS|CHT|CH|SUB|C)(?=$|[^A-Za-z0-9])(?!\s*(?:カップ|罩杯|cup(?![A-Za-z])))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadCrackedOrExtraEditionTokenRegex = new(
        @"^[-_.\s]*(?<tok>LTXMAX|LTX|LXT|UMR|PJ|RESTORED|UNC|LEAK)(?=$|[^A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadKeywordPartTokenRegex = new(
        @"^[-_.\s]*(?<kw>part|cd|disc|disk)[-_\s.]*(?<num>0?[1-9]|[1-9]\d)(?=$|[^A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadBareNumericPartTokenRegex = new(
        @"^[-_.]+(?!(?:19\d{2}|20\d{2}|480|720|1080|1440|2160)(?=$|[^A-Za-z0-9]))(?<num>0?[1-9])(?=$|[^A-Za-z0-9])(?!-\d{1,2}(?:$|[^0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadLetterPartTokenRegex = new(
        @"^[-_.]+(?<letter>[A-E])(?=$|[^A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CodeSegmentRegex = new(@"[A-Za-z]+|\d+", RegexOptions.Compiled);
    private static readonly Regex Fc2CodePartsRegex = new(@"^FC2-PPV-(?<num>\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HeyzoCodePartsRegex = new(@"^HEYZO-(?<num>\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool TrySliceCodeTail(string stem, string? movieCode, out string codeTail)
    {
        codeTail = string.Empty;
        if (string.IsNullOrWhiteSpace(stem) || string.IsNullOrWhiteSpace(movieCode))
            return false;
        int plusIndex = stem.IndexOf('+');
        string head = (plusIndex >= 0 ? stem[..plusIndex] : stem).Trim();
        if (head.Length == 0) return false;

        string normalized = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(movieCode);
        if (normalized.Length == 0) return false;

        string pattern;
        Match fc2Match = Fc2CodePartsRegex.Match(normalized);
        if (fc2Match.Success) {
            pattern = $@"(?i)(?<![A-Z0-9])FC(?:2)?[\s._-]*(?:PPV[\s._-]*)?0*{Regex.Escape(fc2Match.Groups["num"].Value)}(?!\d)";
        } else {
            Match heyzoMatch = HeyzoCodePartsRegex.Match(normalized);
            if (heyzoMatch.Success) {
                pattern = $@"(?i)(?<![A-Z0-9])HEYZO[\s._-]*(?:(?:HD|FHD|SD|4K|LT)[\s._-]+)?0*{Regex.Escape(heyzoMatch.Groups["num"].Value)}(?!\d)";
            } else {
                var segments = CodeSegmentRegex.Matches(normalized).Select(m => m.Value).ToList();
                if (segments.Count == 0) return false;
                var sb = new StringBuilder(@"(?i)(?<![A-Z0-9])");
                for (int i = 0; i < segments.Count; i++) {
                    if (i > 0) sb.Append(@"[\s._-]*");
                    string seg = segments[i];
                    if (i == segments.Count - 1 && seg.All(char.IsAsciiDigit)) {
                        sb.Append("0*");
                    }
                    sb.Append(Regex.Escape(seg));
                }
                string last = segments[^1];
                sb.Append(last.All(char.IsAsciiDigit) ? @"(?!\d)" : @"(?![A-Za-z])");
                pattern = sb.ToString();
            }
        }

        try {
            Match match = Regex.Match(head, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            if (!match.Success) return false;
            codeTail = head[(match.Index + match.Length)..];
            return true;
        } catch (RegexMatchTimeoutException) {
            return false;
        }
    }

    private static CodeDecorationInfo ParseStemDecorations(
        string? stem,
        string? movieCode,
        bool treatLetterAsPart)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return new(string.Empty, string.Empty, null, false, false);

        bool hasU = false;
        bool hasC = false;
        var extraEditionTokens = new List<string>();
        int? partNumber = null;
        string partToken = string.Empty;
        bool isLegacyTail = false;
        bool isLetterPart = false;

        if (TrySliceCodeTail(stem, movieCode, out string remaining)) {
            while (remaining.Length > 0) {
                Match ucMatch = HeadUcTokenRegex.Match(remaining);
                if (ucMatch.Success) {
                    hasU = true;
                    hasC = true;
                    remaining = remaining[ucMatch.Length..];
                    continue;
                }
                Match extraEditionMatch = HeadCrackedOrExtraEditionTokenRegex.Match(remaining);
                if (extraEditionMatch.Success) {
                    string tok = extraEditionMatch.Groups["tok"].Value.ToUpperInvariant();
                    if (!extraEditionTokens.Contains(tok, StringComparer.OrdinalIgnoreCase))
                        extraEditionTokens.Add(tok);
                    remaining = remaining[extraEditionMatch.Length..];
                    continue;
                }
                Match uMatch = HeadUTokenRegex.Match(remaining);
                if (uMatch.Success) {
                    hasU = true;
                    remaining = remaining[uMatch.Length..];
                    continue;
                }
                if (partNumber is null && treatLetterAsPart) {
                    Match letterMatch = HeadLetterPartTokenRegex.Match(remaining);
                    if (letterMatch.Success) {
                        char ch = char.ToUpperInvariant(letterMatch.Groups["letter"].Value[0]);
                        partNumber = (ch - 'A') + 1;
                        partToken = $"-{ch}";
                        isLetterPart = true;
                        remaining = remaining[letterMatch.Length..];
                        continue;
                    }
                }
                if (!treatLetterAsPart) {
                    Match cMatch = HeadCTokenRegex.Match(remaining);
                    if (cMatch.Success) {
                        hasC = true;
                        remaining = remaining[cMatch.Length..];
                        continue;
                    }
                }
                if (partNumber is null) {
                    Match kwMatch = HeadKeywordPartTokenRegex.Match(remaining);
                    if (kwMatch.Success
                        && int.TryParse(kwMatch.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int kwParsed)
                        && kwParsed is >= 1 and <= 99) {
                        partNumber = kwParsed;
                        partToken = $"-{kwMatch.Groups["kw"].Value}{kwMatch.Groups["num"].Value}";
                        remaining = remaining[kwMatch.Length..];
                        continue;
                    }
                    Match bareMatch = HeadBareNumericPartTokenRegex.Match(remaining);
                    if (bareMatch.Success
                        && int.TryParse(bareMatch.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int bareParsed)
                        && bareParsed is >= 1 and <= 99) {
                        partNumber = bareParsed;
                        partToken = $"-{bareMatch.Groups["num"].Value}";
                        remaining = remaining[bareMatch.Length..];
                        continue;
                    }
                }
                Match noiseMatch = HeadQualityNoiseTokenRegex.Match(remaining);
                if (noiseMatch.Success) {
                    remaining = remaining[noiseMatch.Length..];
                    continue;
                }
                break;
            }
        }

        if (partNumber is null) {
            Match tailMatch = ExplicitPartSuffixRegex.Match(stem);
            if (tailMatch.Success
                && int.TryParse(tailMatch.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int tailParsed)
                && tailParsed is >= 1 and <= 99) {
                partNumber = tailParsed;
                string kw = tailMatch.Groups["kw"].Value;
                string numRaw = tailMatch.Groups["num"].Value;
                partToken = !string.IsNullOrEmpty(kw) ? $"-{kw}{numRaw}" : $"-part{numRaw}";
                isLegacyTail = true;
            }
        }

        string ucSuffix = (hasU && hasC) ? "-UC" : hasU ? "-U" : hasC ? "-C" : string.Empty;
        string extraSuffix = extraEditionTokens.Count > 0
            ? string.Concat(extraEditionTokens.Select(t => "-" + t))
            : string.Empty;
        string editionSuffix = ucSuffix + extraSuffix;
        return new(editionSuffix, partToken, partNumber, isLegacyTail, isLetterPart);
    }

    internal static CodeDecorationInfo ParseCodeDecorations(
        string? filePath,
        string? movieCode,
        string? originalFileName,
        int? dbPartIndex,
        bool treatLetterAsPart)
    {
        string currentStem = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFileNameWithoutExtension(filePath);
        CodeDecorationInfo current = ParseStemDecorations(currentStem, movieCode, treatLetterAsPart);

        string editionSuffix = current.EditionSuffix;
        int? partNumber = current.PartNumber;
        string partToken = current.PartToken;
        bool isLegacyTail = current.IsLegacyTail;
        bool isLetterPart = current.IsLetterPart;

        if (!string.IsNullOrWhiteSpace(originalFileName)) {
            string origStem = Path.GetFileNameWithoutExtension(originalFileName);
            if (!string.IsNullOrWhiteSpace(origStem) && TrySliceCodeTail(origStem, movieCode, out _)) {
                CodeDecorationInfo orig = ParseStemDecorations(origStem, movieCode, treatLetterAsPart);
                if (string.IsNullOrEmpty(editionSuffix) && !string.IsNullOrEmpty(orig.EditionSuffix))
                    editionSuffix = orig.EditionSuffix;
                else if (!string.IsNullOrEmpty(orig.EditionSuffix)
                    && orig.EditionSuffix.Length > editionSuffix.Length
                    && orig.EditionSuffix.StartsWith(editionSuffix + "-", StringComparison.OrdinalIgnoreCase))
                    editionSuffix = orig.EditionSuffix;
                if (orig.PartNumber is int origPart
                    && ((partNumber is null && dbPartIndex == origPart)
                        || (isLegacyTail && partNumber == origPart && !orig.IsLegacyTail))) {
                    partNumber = orig.PartNumber;
                    partToken = orig.PartToken;
                    isLegacyTail = orig.IsLegacyTail;
                    isLetterPart = orig.IsLetterPart;
                }
            }
        }

        if (partNumber is null && dbPartIndex is >= 1 and <= 99) {
            partNumber = dbPartIndex;
            partToken = $"-part{dbPartIndex.Value}";
            isLegacyTail = true;
        }

        return new(editionSuffix, partToken, partNumber, isLegacyTail, isLetterPart);
    }

    internal static bool HasSiblingLetterPartSet(IReadOnlyList<(string FilePath, string? OriginalFileName)> files, string? movieCode)
    {
        if (files.Count < 2 || string.IsNullOrWhiteSpace(movieCode)) return false;
        bool sawA = false;
        bool sawB = false;
        foreach (var (filePath, originalFileName) in files) {
            foreach (string? candidate in new[] { filePath, originalFileName }) {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string stem = Path.GetFileNameWithoutExtension(candidate);
                if (!TrySliceCodeTail(stem, movieCode, out string tail)) continue;
                string rem = tail;
                while (rem.Length > 0) {
                    Match uc = HeadUcTokenRegex.Match(rem);
                    if (uc.Success) { rem = rem[uc.Length..]; continue; }
                    Match extraEd = HeadCrackedOrExtraEditionTokenRegex.Match(rem);
                    if (extraEd.Success) { rem = rem[extraEd.Length..]; continue; }
                    Match u = HeadUTokenRegex.Match(rem);
                    if (u.Success) { rem = rem[u.Length..]; continue; }
                    Match letter = HeadLetterPartTokenRegex.Match(rem);
                    if (letter.Success) {
                        char c = char.ToUpperInvariant(letter.Groups["letter"].Value[0]);
                        if (c == 'A') sawA = true;
                        else if (c == 'B') sawB = true;
                        break;
                    }
                    Match noise = HeadQualityNoiseTokenRegex.Match(rem);
                    if (noise.Success) { rem = rem[noise.Length..]; continue; }
                    break;
                }
            }
        }
        return sawA && sawB;
    }

    internal static int? ExtractExplicitPartIndex(string filePath, int? dbPartIndex) =>
        ExtractExplicitPartIndex(filePath, dbPartIndex, movieCode: null, originalFileName: null);

    internal static int? ExtractExplicitPartIndex(
        string filePath,
        int? dbPartIndex,
        string? movieCode,
        string? originalFileName,
        bool treatLetterAsPart = false) =>
        ParseCodeDecorations(filePath, movieCode, originalFileName, dbPartIndex, treatLetterAsPart).PartNumber;

    private static (
        Dictionary<long, string> EditionKeyByFileId,
        Dictionary<long, string?> EditionTagByFileId,
        Dictionary<long, bool> HasSubtitleByFileId,
        bool HasMixedEditions,
        bool HasMixedSubtitles,
        Dictionary<long, int> PartNumberByFileId,
        Dictionary<long, string> PartTokenByFileId,
        Dictionary<long, string> CodeEditionSuffixByFileId)
        AnalyzeMultiFileRenameLayout(IReadOnlyList<MediaFileRow> files, string movieCode, string movieLabels)
    {
        var editionKeyById = new Dictionary<long, string>(files.Count);
        var editionTagById = new Dictionary<long, string?>(files.Count);
        var hasSubById = new Dictionary<long, bool>(files.Count);
        var partById = new Dictionary<long, int>(files.Count);
        var partTokenById = new Dictionary<long, string>(files.Count);
        var codeSuffixById = new Dictionary<long, string>(files.Count);

        bool hasLetterPartSet = HasSiblingLetterPartSet(
            files.Select(f => (f.Path, (string?)f.OriginalFileName)).ToList(),
            movieCode);

        var parsedById = new Dictionary<long, CodeDecorationInfo>(files.Count);
        foreach (MediaFileRow file in files) {
            CodeDecorationInfo info = ParseCodeDecorations(file.Path, movieCode, file.OriginalFileName, file.PartIndex, hasLetterPartSet);
            parsedById[file.Id] = info;
            codeSuffixById[file.Id] = info.EditionSuffix;
        }

        if (files.Count <= 1) {
            foreach (MediaFileRow file in files) {
                CodeDecorationInfo info = parsedById[file.Id];
                if (info.PartNumber is int p && !string.IsNullOrEmpty(info.PartToken)
                    && (!info.IsLegacyTail || ExplicitPartSuffixRegex.IsMatch(Path.GetFileNameWithoutExtension(file.Path)))) {
                    partById[file.Id] = p;
                    partTokenById[file.Id] = info.PartToken;
                }
            }
            return (editionKeyById, editionTagById, hasSubById, false, false, partById, partTokenById, codeSuffixById);
        }

        bool movieMarkedCensored = movieLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(t => string.Equals(t, "有码", StringComparison.OrdinalIgnoreCase));

        foreach (MediaFileRow file in files) {
            FileEditionInfo detected = FilenameSuffixTagService.DetectFileEdition(
                file.Path,
                FilenameSuffixTagService.ExtractDedicatedFolderHint(file.Path),
                isStandardScraped: false,
                movieCode: movieCode);
            string stored = file.Edition?.Trim() ?? string.Empty;
            CodeDecorationInfo deco = parsedById[file.Id];
            bool letterPartOverridesCSubtitle = deco.IsLetterPart && string.Equals(deco.PartToken, "-C", StringComparison.OrdinalIgnoreCase) && !stored.Contains("字幕", StringComparison.Ordinal);

            bool hasUncSuffix = HasEditionSuffixToken(deco.EditionSuffix, "UC", "U", "UNC", "LEAK");
            bool hasCrackedSuffix = HasEditionSuffixToken(deco.EditionSuffix, "LTX", "LTXMAX", "LXT", "UMR", "PJ", "RESTORED");
            bool hasSubSuffix = HasEditionSuffixToken(deco.EditionSuffix, "UC", "C");

            bool isUncensored = detected.IsUncensored || hasUncSuffix || stored.Contains("无码", StringComparison.Ordinal);
            bool isCracked = !isUncensored && (detected.IsCracked || hasCrackedSuffix || stored.Contains("AI-破解", StringComparison.OrdinalIgnoreCase) || stored.Contains("破解", StringComparison.Ordinal));
            bool isCensored = !isUncensored && !isCracked && (detected.IsCensored || stored.Contains("有码", StringComparison.Ordinal) || movieMarkedCensored);
            bool hasSubtitle = (!letterPartOverridesCSubtitle && detected.HasSubtitle) || hasSubSuffix || stored.Contains("字幕", StringComparison.Ordinal);

            string key = isUncensored ? "uncensored"
                : isCracked ? "cracked"
                : isCensored ? "censored"
                : "other";
            string? tag = isUncensored ? "无码"
                : isCracked ? "AI-破解"
                : isCensored ? "有码"
                : null;
            editionKeyById[file.Id] = key;
            editionTagById[file.Id] = tag;
            hasSubById[file.Id] = hasSubtitle;
        }

        // If at least one file is explicitly uncensored or cracked, treat unclassified sibling(s) as censored
        // so e.g. "ABP-555-UC.mp4" vs "ABP-555.mp4" never collapse onto the same filename even before backfill.
        bool anyHigherEdition = editionKeyById.Values.Any(k => k is "uncensored" or "cracked");
        if (anyHigherEdition) {
            foreach (MediaFileRow file in files) {
                if (editionKeyById[file.Id] == "other") {
                    editionKeyById[file.Id] = "censored";
                    editionTagById[file.Id] = "有码";
                }
            }
        }

        bool hasMixedEditions = editionKeyById.Values.Distinct(StringComparer.Ordinal).Count() >= 2;
        bool hasMixedSubtitles = hasSubById.Values.Distinct().Count() >= 2;

        // Assign part markers ONLY within same-edition groups that form an explicit multi-part set.
        // Different editions (e.g. 无码 + 有码) stay count == 1 per group and never receive -part1/-part2.
        foreach (var group in files.GroupBy(f => editionKeyById[f.Id])) {
            List<MediaFileRow> groupFiles = group.ToList();
            if (groupFiles.Count < 2) continue;

            var explicitParts = groupFiles
                .Select(f => parsedById[f.Id].PartNumber)
                .ToList();
            bool allExplicitAndDistinct = explicitParts.All(p => p.HasValue)
                && explicitParts.Select(p => p!.Value).Distinct().Count() == groupFiles.Count;
            if (!allExplicitAndDistinct) continue;

            foreach (MediaFileRow f in groupFiles) {
                CodeDecorationInfo info = parsedById[f.Id];
                int partNum = info.PartNumber!.Value;
                partById[f.Id] = partNum;
                partTokenById[f.Id] = !string.IsNullOrEmpty(info.PartToken) ? info.PartToken : $"-part{partNum}";
            }
        }

        return (editionKeyById, editionTagById, hasSubById, hasMixedEditions, hasMixedSubtitles, partById, partTokenById, codeSuffixById);
    }

    private static bool HasEditionSuffixToken(string? editionSuffix, params string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(editionSuffix)) return false;
        string[] parts = editionSuffix.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts) {
            foreach (string token in tokens) {
                if (part.Equals(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static string BuildFileSpecificLabels(
        string movieLabels,
        string? fileEditionTag,
        bool fileHasSubtitle,
        bool hasMixedEditions,
        bool hasMixedSubtitles)
    {
        var tokens = new List<string>();
        string preferredSubtitleTag = "字幕";
        foreach (string raw in movieLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (hasMixedEditions && raw is "无码" or "AI-破解" or "破解无码" or "有码") continue;
            if (hasMixedSubtitles && raw is "字幕" or "中文字幕") {
                if (string.Equals(raw, "中文字幕", StringComparison.Ordinal))
                    preferredSubtitleTag = "中文字幕";
                continue;
            }
            if (!tokens.Contains(raw, StringComparer.OrdinalIgnoreCase))
                tokens.Add(raw);
        }
        if (hasMixedSubtitles && fileHasSubtitle && !tokens.Any(t => t is "字幕" or "中文字幕")) {
            tokens.Add(preferredSubtitleTag);
        }
        if (hasMixedEditions && !string.IsNullOrWhiteSpace(fileEditionTag) && !tokens.Contains(fileEditionTag, StringComparer.OrdinalIgnoreCase)) {
            int starIdx = tokens.FindIndex(t => StarRatingTags.Contains(t));
            if (starIdx >= 0) tokens.Insert(starIdx + 1, fileEditionTag);
            else tokens.Insert(0, fileEditionTag);
        }
        return string.Join(" - ", tokens);
    }

    private static readonly HashSet<string> StarRatingTags = new(["五星", "四星", "三星", "二星", "一星"], StringComparer.Ordinal);
    private static readonly HashSet<string> StatusBadgeTags = new(["新加入", "已收藏", "我的收藏"], StringComparer.Ordinal);

    private static void AddMovieOwnTokens(HashSet<string> target, string? rawList)
    {
        if (string.IsNullOrWhiteSpace(rawList)) return;
        foreach (string part in rawList.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (!string.IsNullOrWhiteSpace(part))
                target.Add(part);
        }
    }

    internal static string FormatStarRating(double userRating, string rawLabels)
    {
        if (userRating >= 1d) {
            int stars = Math.Clamp((int)Math.Round(userRating, MidpointRounding.AwayFromZero), 1, 5);
            return stars switch {
                5 => "五星",
                4 => "四星",
                3 => "三星",
                2 => "二星",
                _ => "一星",
            };
        }
        if (!string.IsNullOrWhiteSpace(rawLabels)) {
            string[] parts = rawLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string candidate in new[] { "五星", "四星", "三星", "二星", "一星" }) {
                if (parts.Contains(candidate, StringComparer.Ordinal))
                    return candidate;
            }
        }
        return string.Empty;
    }

    internal static string FormatLabelsForTemplate(string rawLabels, bool excludeStarTags)
    {
        if (string.IsNullOrWhiteSpace(rawLabels)) return string.Empty;
        string[] parts = rawLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keep = new List<string>(parts.Length);
        foreach (string part in parts) {
            if (StatusBadgeTags.Contains(part)) continue;
            if (excludeStarTags && StarRatingTags.Contains(part)) continue;
            keep.Add(part);
        }
        return string.Join(" - ", keep);
    }

    internal static string ApplyTemplate(
        string template,
        RenameValues v,
        string informationSeparator = " - ",
        string listSeparator = " - ",
        bool trimTitle = true,
        string? folderName = null,
        string? codeSuffix = null)
    {
        string year = v.ReleaseDate.Length >= 4 ? v.ReleaseDate[..4] : string.Empty;
        string runtime = v.DurationSeconds > 0 ? $"{Math.Round(v.DurationSeconds / 60d)}min" : string.Empty;
        bool templateHasRating = template.Contains("{Rating}", StringComparison.OrdinalIgnoreCase);
        bool templateHasLabel = template.Contains("{Label}", StringComparison.OrdinalIgnoreCase);
        string rating = FormatStarRating(v.UserRating, v.Labels);
        string effectiveLabels = FormatLabelsForTemplate(v.Labels, excludeStarTags: templateHasRating);
        string formattedActors = FormatActorsForTemplate(v.Actors, effectiveLabels, templateHasLabel, listSeparator);
        string Lists(string value) => value.Replace(" - ", listSeparator, StringComparison.Ordinal);
        string normalizedCode = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(v.Code);
        string renderedCode = normalizedCode.Length > 0 && !string.IsNullOrEmpty(codeSuffix)
            ? normalizedCode + codeSuffix
            : normalizedCode;

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "{VID}", renderedCode },
            { "{Code}", renderedCode },
            { "{Label}", Lists(effectiveLabels) },
            { "{ActorNames}", formattedActors },
            { "{Actors}", formattedActors },
            { "{Title}", trimTitle ? v.Title.Trim() : v.Title },
            { "{Folder}", folderName?.Trim() ?? string.Empty },
            { "{VideoType}", string.Empty },
            { "{Year}", year },
            { "{Runtime}", runtime },
            { "{Country}", string.Empty },
            { "{Director}", Lists(v.Directors) },
            { "{Series}", Lists(v.Series) },
            { "{Category}", Lists(v.Categories) },
            { "{Publisher}", Lists(v.Publishers) },
            { "{Rating}", rating },
            { "{ReleaseDate}", v.ReleaseDate },
        };

        string value = Regex.Replace(template, @"\{[^}]+\}(?=\{[^}]+\})", m => m.Value + informationSeparator);
        foreach (var field in fields) value = value.Replace(field.Key, field.Value, StringComparison.OrdinalIgnoreCase);

        if (informationSeparator == "+") {
            value = Regex.Replace(value, @"\s*\+\s*", "+");
            value = Regex.Replace(value, @"\+{2,}", "+");
        } else {
            value = Regex.Replace(value, @"\s*\+\s*", informationSeparator);
            string escaped = Regex.Escape(informationSeparator);
            value = Regex.Replace(value, $@"(?:{escaped}){{2,}}", informationSeparator);
        }

        value = Regex.Replace(value, @"^(?:\s*[-_·,，+]\s*)+|(?:\s*[-_·,，+]\s*)+$", string.Empty);
        foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
        value = Regex.Replace(value, @"\s+", " ").Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("整理后的文件名为空。");
        return value;
    }

    internal static bool IsValidRenameMovieCode(string? rawCode)
    {
        string normalized = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(rawCode);
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > 48)
            return false;
        if (normalized.Contains('+', StringComparison.Ordinal) || UncodedTitleCleaner.IsBrokenLegacyTagName(normalized))
            return false;
        if (normalized[0] is '-' or '_' or '.' || normalized[^1] is '-' or '_' or '.')
            return false;
        bool hasAlphaOrDigit = false;
        foreach (char ch in normalized) {
            if (ch >= 128) return false;
            if (char.IsAsciiLetterOrDigit(ch)) {
                hasAlphaOrDigit = true;
                continue;
            }
            if (ch is '-' or '_' or '.')
                continue;
            return false;
        }
        return hasAlphaOrDigit;
    }

    private static bool IsDirtyClearableCode(string? rawCode, IReadOnlySet<string> knownTagAndActorNames)
    {
        if (string.IsNullOrWhiteSpace(rawCode) || IsValidRenameMovieCode(rawCode))
            return false;
        string s = rawCode.Trim();
        if (s[0] is '+' or '-' || s.Contains('+', StringComparison.Ordinal))
            return true;
        if (s.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF))
            return true;
        return UncodedTitleCleaner.IsBrokenTagOnlyStem(s, null, knownTagAndActorNames);
    }

    private static async Task<string?> FindRecoveredJournalStemAsync(
        SqliteConnection c,
        long mediaFileId,
        string? dirtyCodeTrimmed,
        IReadOnlySet<string> knownTagAndActorNames,
        IReadOnlySet<string> knownTagNamesOnly,
        CancellationToken token)
    {
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "SELECT SourcePath FROM FileOperationJournal WHERE MediaFileId=$fileId AND Status='DbUpdated' ORDER BY Id DESC LIMIT 10";
        cmd.Parameters.AddWithValueSafe("$fileId", mediaFileId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) {
            if (r.IsDBNull(0)) continue;
            string sourcePath = r.GetString(0);
            if (string.IsNullOrWhiteSpace(sourcePath)) continue;
            string stem = Path.GetFileNameWithoutExtension(sourcePath).Trim();
            if (!string.IsNullOrWhiteSpace(stem)
                && !UncodedTitleCleaner.IsBrokenTagOnlyStem(stem, dirtyCodeTrimmed, knownTagAndActorNames, knownTagNamesOnly, allowSingleTag: true)) {
                return stem;
            }
        }
        return null;
    }

    private static HashSet<string> SplitStemPlusTokens(string cleanStem)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(cleanStem)) return tokens;
        foreach (string part in cleanStem.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (!string.IsNullOrWhiteSpace(part))
                tokens.Add(part);
        }
        return tokens;
    }

    internal static string FormatActorsForTemplate(
        string rawActors,
        string effectiveLabels,
        bool templateHasLabel,
        string listSeparator)
    {
        if (string.IsNullOrWhiteSpace(rawActors)) return string.Empty;
        var labelSet = templateHasLabel && !string.IsNullOrWhiteSpace(effectiveLabels)
            ? new HashSet<string>(
                effectiveLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase)
            : null;
        string[] actorParts = rawActors.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keep = new List<string>(actorParts.Length);
        foreach (string actor in actorParts) {
            if (!seen.Add(actor)) continue;
            if (labelSet is not null && labelSet.Contains(actor)) continue;
            keep.Add(actor);
        }
        if (keep.Count == 0) return string.Empty;
        if (keep.Count > MaxIndividualActorsInFileName) return ManyActorsPlaceholder;
        return string.Join(listSeparator, keep);
    }

    private static string FilterActorsDuplicatedInLabels(string rawActors, string effectiveLabels)
    {
        if (string.IsNullOrWhiteSpace(rawActors) || string.IsNullOrWhiteSpace(effectiveLabels))
            return rawActors;
        var labelSet = new HashSet<string>(
            effectiveLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        if (labelSet.Count == 0) return rawActors;
        string[] actorParts = rawActors.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keep = new List<string>(actorParts.Length);
        foreach (string actor in actorParts) {
            if (!labelSet.Contains(actor))
                keep.Add(actor);
        }
        return string.Join(" - ", keep);
    }

    private static string FilterRedundantLabels(
        string rawLabels,
        string cleanStem,
        string? detectedActorName = null,
        IReadOnlyList<CustomActorMatchInfo>? linkedActors = null)
    {
        if (string.IsNullOrWhiteSpace(rawLabels)) return string.Empty;
        string[] parts = rawLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return string.Empty;

        HashSet<string> stemTokens = SplitStemPlusTokens(cleanStem);
        var keep = new List<string>(parts.Length);
        foreach (string label in parts) {
            if (stemTokens.Contains(label)
                || cleanStem.Contains("+" + label, StringComparison.OrdinalIgnoreCase)
                || cleanStem.Equals(label, StringComparison.OrdinalIgnoreCase)
                || cleanStem.StartsWith(label + "-", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(detectedActorName) && label.Equals(detectedActorName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (linkedActors is not null && linkedActors.Any(a =>
                    a.Name.Equals(label, StringComparison.OrdinalIgnoreCase)
                    && (cleanStem.StartsWith(a.Name + "-", StringComparison.OrdinalIgnoreCase)
                        || cleanStem.StartsWith(a.Name + "0", StringComparison.OrdinalIgnoreCase)
                        || cleanStem.Equals(a.Name, StringComparison.OrdinalIgnoreCase)))) {
                continue;
            }
            keep.Add(label);
        }
        return string.Join(" - ", keep);
    }

    private static string FilterRedundantActors(
        string rawActors,
        string cleanStem,
        string? detectedActorName,
        IReadOnlyList<CustomActorMatchInfo> linkedActors,
        string? effectiveLabels = null)
    {
        if (string.IsNullOrWhiteSpace(rawActors)) return string.Empty;
        string[] parts = rawActors.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return string.Empty;

        HashSet<string> stemTokens = SplitStemPlusTokens(cleanStem);
        if (stemTokens.Contains(ManyActorsPlaceholder) && parts.Length > MaxIndividualActorsInFileName)
            return string.Empty;
        var labelTokens = string.IsNullOrWhiteSpace(effectiveLabels)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(effectiveLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

        var keep = new List<string>(parts.Length);
        foreach (string actor in parts) {
            if (!string.IsNullOrWhiteSpace(detectedActorName) && actor.Equals(detectedActorName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (stemTokens.Contains(actor) || labelTokens.Contains(actor))
                continue;
            if (cleanStem.StartsWith(actor + "-", StringComparison.OrdinalIgnoreCase)
                || cleanStem.Equals(actor, StringComparison.OrdinalIgnoreCase)
                || cleanStem.StartsWith(actor + "0", StringComparison.OrdinalIgnoreCase))
                continue;
            CustomActorMatchInfo? linked = linkedActors.FirstOrDefault(a => a.Name.Equals(actor, StringComparison.OrdinalIgnoreCase));
            if (linked is not null && linked.Aliases.Any(alias =>
                    stemTokens.Contains(alias)
                    || labelTokens.Contains(alias)
                    || cleanStem.StartsWith(alias + "-", StringComparison.OrdinalIgnoreCase)
                    || cleanStem.Contains(alias, StringComparison.OrdinalIgnoreCase)))
                continue;
            keep.Add(actor);
        }
        return string.Join(" - ", keep);
    }

    private static bool IsFolderRedundantWithActor(
        string? folderCreator,
        UncodedCleanResult clean,
        IReadOnlyList<CustomActorMatchInfo> linkedActors,
        IReadOnlyList<CustomActorMatchInfo> customActors)
    {
        if (string.IsNullOrWhiteSpace(folderCreator)) return false;
        if (clean.CleanStem.Contains(folderCreator, StringComparison.OrdinalIgnoreCase))
            return true;

        IEnumerable<CustomActorMatchInfo> representedActors = linkedActors
            .Concat(customActors.Where(a =>
                (clean.DetectedActorId.HasValue && a.Id == clean.DetectedActorId.Value)
                || (!string.IsNullOrWhiteSpace(clean.DetectedActorName) && a.Name.Equals(clean.DetectedActorName, StringComparison.OrdinalIgnoreCase))));

        foreach (CustomActorMatchInfo actor in representedActors) {
            bool stemHasActor = (!string.IsNullOrWhiteSpace(clean.DetectedActorName) && actor.Name.Equals(clean.DetectedActorName, StringComparison.OrdinalIgnoreCase))
                || clean.CleanStem.Equals(actor.Name, StringComparison.OrdinalIgnoreCase)
                || clean.CleanStem.StartsWith(actor.Name + "-", StringComparison.OrdinalIgnoreCase)
                || clean.CleanStem.StartsWith(actor.Name + "0", StringComparison.OrdinalIgnoreCase)
                || clean.CleanStem.Contains(actor.Name, StringComparison.OrdinalIgnoreCase);
            if (!stemHasActor) continue;
            if (actor.Name.Equals(folderCreator, StringComparison.OrdinalIgnoreCase)
                || actor.Aliases.Any(alias => alias.Equals(folderCreator, StringComparison.OrdinalIgnoreCase)
                    || UncodedTitleCleaner.MatchesActorToken(folderCreator, alias))) {
                return true;
            }
        }
        return false;
    }

    private static string? DeriveCleanTitleFromCustomStem(string stem, string rawLabels, string partSuffix)
    {
        string result = stem.Trim();
        if (!string.IsNullOrEmpty(partSuffix) && result.EndsWith(partSuffix, StringComparison.OrdinalIgnoreCase))
            result = result[..^partSuffix.Length].Trim();

        if (!string.IsNullOrWhiteSpace(rawLabels)) {
            string[] labels = rawLabels.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool removed;
            do {
                removed = false;
                foreach (string label in labels) {
                    if (result.EndsWith("+" + label, StringComparison.OrdinalIgnoreCase)
                        || result.EndsWith("-" + label, StringComparison.OrdinalIgnoreCase)
                        || result.EndsWith(" - " + label, StringComparison.OrdinalIgnoreCase)) {
                        int cutLen = result.EndsWith(" - " + label, StringComparison.OrdinalIgnoreCase) ? label.Length + 3 : label.Length + 1;
                        if (result.Length > cutLen) {
                            result = result[..^cutLen].Trim();
                            removed = true;
                        }
                    }
                }
            } while (removed);
        }
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private async Task<RenameSettingsDto> ReadRenameSettingsBestEffortAsync(CancellationToken token)
    {
        try {
            return await new RenameSettingsService(databasePath).ReadAsync(token);
        } catch {
            return RenameSettingsDto.Default;
        }
    }

    private static OrganizerTaskPayload? DeserializePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try {
            return JsonSerializer.Deserialize<OrganizerTaskPayload>(json);
        } catch {
            return null;
        }
    }

    private static string NormalizeSeparator(string? value) =>
        value is " - " or "-" or "+" or "_" or " " or "·" or "," or "，" ? value : " - ";

    private static void ValidateTemplate(string template)
    {
        string cleaned = template;
        foreach (string token in new[] { "{VID}", "{Code}", "{Label}", "{ActorNames}", "{Actors}", "{Title}", "{Folder}", "{VideoType}", "{Year}", "{Runtime}", "{Country}", "{Director}", "{Series}", "{Category}", "{Publisher}", "{Rating}", "{ReleaseDate}" })
            cleaned = cleaned.Replace(token, string.Empty, StringComparison.OrdinalIgnoreCase);
        if (cleaned.Contains('{') || cleaned.Contains('}')) throw new ArgumentException("重命名模板包含不支持的字段。");
    }

    private static string? ValidateCurrent(string source, string destination, IReadOnlySet<string>? batchVacatedTargets = null)
    {
        if (!File.Exists(source)) return "源文件不存在或磁盘不可用。";
        string fullSource = Path.GetFullPath(source);
        string fullDest = Path.GetFullPath(destination);
        bool isCaseOnlyRename = IsCaseOnlyRename(fullSource, fullDest);
        if (string.Equals(fullSource, fullDest, StringComparison.Ordinal)) return "源路径与目标路径相同。";
        if (!isCaseOnlyRename
            && (File.Exists(destination) || Directory.Exists(destination))
            && !(batchVacatedTargets?.Contains(NormalizePath(destination)) ?? false)) {
            return "目标已存在，禁止覆盖。";
        }
        string? root = Path.GetPathRoot(destination);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return "目标磁盘或共享路径不可用。";
        return null;
    }

    private static string Fingerprint(string path) { if (!File.Exists(path)) return "missing"; var file = new FileInfo(path); return $"{file.Length}:{file.LastWriteTimeUtc.Ticks}"; }
    private static string PreviewToken(long taskId, IEnumerable<OrganizerItem> items) { string state = string.Join('|', items.Select(item => $"{item.MediaFileId}:{Path.GetFullPath(item.SourcePath)}:{Path.GetFullPath(item.DestinationPath)}:{Fingerprint(item.SourcePath)}:{item.Conflict}")); return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"organizer|{taskId}|{state}"))).ToLowerInvariant(); }
    private static void Verify(string expected, string supplied) { if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied ?? ""))) throw new UnauthorizedAccessException("整理预览已变化，请重新 Dry Run 后确认。"); }
    private async Task<long?> ClaimAsync(CancellationToken token) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite, token); long id = await ScalarLongAsync(c, "SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType='Organizer' AND Status='Pending'", token); if (id == 0) return null; await ExecutePlainAsync(c, "UPDATE Tasks SET Status='Preparing',Stage='Preparing',UpdatedAt=$at WHERE Id=$id AND Status='Pending'", token, ("$at", Now()), ("$id", id)); return id; }

    private async Task<TaskMutationResult> UpdateCommandAsync(long id, string status, string stage, string message, bool cancel)
    {
        await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite);
        if (await ScalarLongAsync(c, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType='Organizer'", CancellationToken.None, ("$id", id)) == 0)
            throw new KeyNotFoundException("整理任务不存在。");
        string[] allowed = status switch {
            "Paused" => ["Pending", "Preparing", "Running"],
            "Pending" => ["Paused"],
            "Cancelled" => ["Pending", "Preparing", "Running", "Paused"],
            _ => throw new InvalidOperationException("不支持的整理任务状态变化。"),
        };
        int changed = await ExecutePlainAsync(c, """
            UPDATE Tasks SET Status=$status,Stage=$stage,CancellationRequested=$cancel,
                CompletedAt=CASE WHEN $status='Cancelled' THEN $at ELSE CompletedAt END,UpdatedAt=$at
             WHERE Id=$id AND TaskType='Organizer' AND Status IN (SELECT value FROM json_each($allowed))
            """, CancellationToken.None, ("$status", status), ("$stage", stage), ("$cancel", cancel ? 1 : 0),
            ("$at", Now()), ("$id", id), ("$allowed", JsonSerializer.Serialize(allowed)));
        if (changed != 1) throw new InvalidOperationException("整理任务不在可变更状态；待确认计划请使用丢弃预演。");
        await logs.WriteAsync(id, status == "Cancelled" ? "Warning" : "Info", message);
        return new(id, status, message);
    }

    private static async Task<List<JournalRow>> ReadJournalAsync(SqliteConnection c, long taskId, CancellationToken token) { await using SqliteCommand x = c.CreateCommand(); x.CommandText = "SELECT Id,MovieId,MediaFileId,SourcePath,DestinationPath,SourceFingerprint FROM FileOperationJournal WHERE TaskId=$task AND Status IN ('Planned','Failed','RolledBack') ORDER BY Id"; x.Parameters.AddWithValueSafe("$task", taskId); var rows = new List<JournalRow>(); await using SqliteDataReader r = await x.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) rows.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5))); return rows; }
    private static Task MarkJournalAsync(SqliteConnection c, long id, string status, string? error, CancellationToken token) => ExecutePlainAsync(c, "UPDATE FileOperationJournal SET Status=$status,ErrorMessage=$error,UpdatedAt=$at,CompletedAt=CASE WHEN $done=1 THEN $at ELSE CompletedAt END WHERE Id=$id", token, ("$status", status), ("$error", error), ("$at", Now()), ("$done", status is "DbUpdated" or "RolledBack" or "Failed" ? 1 : 0), ("$id", id));
    private Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token = default) => SqlitePriority.OpenAsync(databasePath, mode, token);
    private static async Task<int> ExecutePlainAsync(SqliteConnection c, string sql, CancellationToken token, params (string, object?)[] p) { await using SqliteCommand x = c.CreateCommand(); x.CommandText = sql; foreach (var (n, v) in p) x.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); return await x.ExecuteNonQueryAsync(token); }
    private static async Task ExecuteAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string, object?)[] p) { SqliteLockDiagnostics.ObserveSql(tx, sql, "organizer"); await using SqliteCommand x = c.CreateCommand(); x.Transaction = (SqliteTransaction)tx; x.CommandText = sql; foreach (var (n, v) in p) x.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); try { await x.ExecuteNonQueryAsync(); } catch (Exception e) { SqliteLockDiagnostics.ObserveException(e, "organizer"); throw; } }

    private async Task<bool> HasIdentityColumnsAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, CancellationToken token)
    {
        string key = Path.GetFullPath(databasePath);
        if (IdentityColumnsCache.TryGetValue(key, out bool cached) && cached) return true;
        await using SqliteCommand x = c.CreateCommand();
        x.Transaction = (SqliteTransaction)tx;
        x.CommandText = "SELECT COUNT(*) FROM pragma_table_info('MediaFiles') WHERE name='RenamedByLmm'";
        bool exists = Convert.ToInt64(await x.ExecuteScalarAsync(token) ?? 0) > 0;
        if (exists) IdentityColumnsCache[key] = true;
        return exists;
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection c, string table, string column)
    {
        await using SqliteCommand x = c.CreateCommand();
        x.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name=$col";
        x.Parameters.AddWithValueSafe("$col", column);
        return Convert.ToInt64(await x.ExecuteScalarAsync() ?? 0) > 0;
    }

    private static async Task<long> InsertIdAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, CancellationToken token, params (string, object?)[] p) { SqliteLockDiagnostics.ObserveSql(tx, sql, "organizer"); await using SqliteCommand x = c.CreateCommand(); x.Transaction = (SqliteTransaction)tx; x.CommandText = sql; foreach (var (n, v) in p) x.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); try { return Convert.ToInt64(await x.ExecuteScalarAsync(token)); } catch (Exception e) { SqliteLockDiagnostics.ObserveException(e, "organizer"); throw; } }
    private static async Task<long> ScalarLongAsync(SqliteConnection c, string sql, CancellationToken token, params (string, object?)[] p) { await using SqliteCommand x = c.CreateCommand(); x.CommandText = sql; foreach (var (n, v) in p) x.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); return Convert.ToInt64(await x.ExecuteScalarAsync(token) ?? 0L); }
    private static async Task<long> ScalarLongTxAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string, object?)[] p) { await using SqliteCommand x = c.CreateCommand(); x.Transaction = (SqliteTransaction)tx; x.CommandText = sql; foreach (var (n, v) in p) x.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); return Convert.ToInt64(await x.ExecuteScalarAsync() ?? 0L); }
    private static async Task<string?> ScalarTextAsync(SqliteConnection c, string sql, CancellationToken token, params (string, object?)[] p) { await using SqliteCommand x = c.CreateCommand(); x.CommandText = sql; foreach (var (n, v) in p) x.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); return (await x.ExecuteScalarAsync(token))?.ToString(); }
    private static string ResolveLibraryRootForFile(
        string filePath,
        long libraryId,
        string? folderRelativePath,
        Dictionary<long, List<string>> foldersByLibrary)
    {
        if (libraryId > 0 && foldersByLibrary.TryGetValue(libraryId, out List<string>? roots) && roots.Count > 0) {
            string fullFile = Path.GetFullPath(filePath);
            string? matched = roots
                .Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                .Where(r => fullFile.StartsWith(r + Path.DirectorySeparatorChar, PathComparison)
                         || fullFile.StartsWith(r + Path.AltDirectorySeparatorChar, PathComparison))
                .OrderByDescending(r => r.Length)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(matched)) return matched;
        }
        if (!string.IsNullOrWhiteSpace(folderRelativePath)) {
            // FolderRelativePath is relative to library root (e.g. "黑椒盖饭/01.mp4") -> derive library root if possible
            string? dir = Path.GetDirectoryName(filePath);
            string? relDir = Path.GetDirectoryName(folderRelativePath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(relDir)
                && dir.Length > relDir.Length
                && (dir[dir.Length - relDir.Length - 1] == Path.DirectorySeparatorChar
                    || dir[dir.Length - relDir.Length - 1] == Path.AltDirectorySeparatorChar)
                && dir.EndsWith(relDir, PathComparison)) {
                return dir[..^(relDir.Length)].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
        return string.Empty;
    }

    private static string NormalizePath(string path)
    {
        string normalized = Path.GetFullPath(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private sealed record MediaFileRow(long Id, string Path, long Size, string LibraryType, string LibraryRoot, string OriginalFileName = "", bool IsPrimary = false, int? PartIndex = null, string Edition = "");

    private sealed record DraftItem(
        long MovieId,
        long FileId,
        string Source,
        string Target,
        string NormalizedTarget,
        long Size,
        string RuleKind,
        string? Reason,
        string? SuggestedCleanTitle,
        long? DetectedActorId,
        string? DetectedActorName,
        bool NeedsManualAttention,
        bool ClearDirtyCode = false,
        bool IsAutoNumbered = false,
        bool IsSameEditionCollision = false,
        bool AiRecommended = false,
        bool AiShortenEligible = false);

    private sealed record BuildPlanResult(
        IReadOnlyList<OrganizerItem> Items,
        IReadOnlyList<string> Warnings,
        IReadOnlyDictionary<long, bool>? ClearDirtyCodeByFileId = null,
        int AlreadyRenamedCount = 0,
        IReadOnlyList<AiMetadataService.AiShortenStemBatchInput>? ShortenInputs = null);

    private sealed record OrganizerItemMeta(
        string RuleKind,
        string? Reason,
        string? SuggestedCleanTitle,
        long? DetectedActorId,
        string? DetectedActorName,
        bool NeedsManualAttention,
        bool ClearDirtyCode = false,
        bool IsAutoNumbered = false,
        bool AiRecommended = false,
        bool AiShortenEligible = false);

    private sealed record OrganizerTaskPayload(
        long[]? MovieIds = null,
        string? FileNameTemplate = null,
        string? DestinationDirectory = null,
        Dictionary<long, OrganizerItemMeta>? ItemMeta = null,
        string[]? Warnings = null,
        bool SyncCleanTitles = false,
        bool LinkDetectedActors = false,
        int AlreadyRenamedCount = 0);

    private sealed record JournalRow(long Id, long MovieId, long MediaFileId, string SourcePath, string DestinationPath, string SourceFingerprint);
    internal sealed record RenameValues(string Code, string Title, string ReleaseDate, long DurationSeconds, double Rating, string Actors, string Labels, string Directors, string Series, string Categories, string Publishers, double UserRating = 0);
}
