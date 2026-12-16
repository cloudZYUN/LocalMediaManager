using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record ImageRepairCommand(IReadOnlyList<long>? MovieIds = null, bool All = false);
public sealed record ImageRepairTask(long TaskId, long MovieId, string Status, string? Message, string? TaskType = null);
public sealed record ImageRepairControl(IReadOnlyList<long> TaskIds, string Action);

public sealed partial class MetadataSyncExecutor
{
    public async Task<BatchTaskMutationResult> ControlQueuedImageRepairsAsync(ImageRepairControl command, CancellationToken token = default)
    {
        if (command.TaskIds.Count is 0 or > 10000) throw new ArgumentException("请选择图片修复任务。");
        (string status, string[] from, string message) = command.Action switch {
            "pause" => ("Paused", new[] { "Pending", "Retrying" }, "未开始的图片修复已暂停。"),
            "resume" => ("Pending", new[] { "Paused" }, "图片修复已重新排队。"),
            "cancel" => ("Cancelled", new[] { "Pending", "Retrying", "Paused" }, "未开始的图片修复已取消。"),
            _ => throw new ArgumentException("不支持的图片修复任务操作。"),
        };
        await using var db = await OpenAsync();
        await using var update = db.CreateCommand();
        update.CommandText = """
            UPDATE Tasks SET Status=$state,Stage=$state,CancellationRequested=$cancel,ResultSummary=$message,
              CompletedAt=CASE WHEN $cancel=1 THEN $at ELSE NULL END,UpdatedAt=$at
            WHERE Id IN (SELECT value FROM json_each($ids)) AND Status IN (SELECT value FROM json_each($from))
              AND TaskType='Sync' AND json_extract(PayloadJson,'$.Trigger')='ImageRepair'
            """;
        update.Parameters.AddWithValueSafe("$state", status); update.Parameters.AddWithValueSafe("$cancel", status == "Cancelled" ? 1 : 0);
        update.Parameters.AddWithValueSafe("$message", message); update.Parameters.AddWithValueSafe("$at", Now());
        update.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(command.TaskIds)); update.Parameters.AddWithValueSafe("$from", JsonSerializer.Serialize(from));
        int affected = await update.ExecuteNonQueryAsync(token);
        if (status == "Pending" && affected > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        if (status is "Paused" or "Cancelled" && affected > 0)
            _ = amaneConfigSync?.RestorePendingSnapshotIfAnyAsync(CancellationToken.None);
        return new(affected, message);
    }

    public async Task<IReadOnlyList<ImageRepairTask>> EnqueueImageRepairAsync(ImageRepairCommand input, CancellationToken token = default)
    {
        if (!input.All && (input.MovieIds is null || input.MovieIds.Count is 0 or > 10000)) throw new ArgumentException("请选择需要修复的影片。");
        var ids = input.All
            ? await SmartOrganizationReader.ReadImageIssueIdsAsync(databasePath, token, includeLocalMissingVisual: imageTasks is not null)
            : input.MovieIds!.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length > 10000) throw new ArgumentException("单批最多修复10000部影片。");
        if (ids.Length == 0) return [];

        IReadOnlyList<string> enabledFields;
        var movieInfo = new Dictionary<long, (bool HasNumber, bool IsLocalOrFolder, bool Online)>(ids.Length);
        var imageRows = new List<(long MovieId, string ImageType, string FilePath, string SourceProvider)>();
        bool hasAvailabilityColumn;
        await using (var db = await OpenAsync()) {
            hasAvailabilityColumn = await SqlitePriority.ColumnExistsAsync(db, "Libraries", "AvailabilityStatus", token);
            bool hasFolderColumn = await HasLibraryFolderColumnAsync(db, token);
            enabledFields = await MetadataHealthRules.ReadEnabledFieldsAsync(db);
            string localOrFolderSql = MetadataHealthDefinition.LocalOrFolderOnlyMovie("m", hasFolderColumn);
            await using (var readMovies = db.CreateCommand()) {
                readMovies.CommandText = $"""
                    SELECT m.Id,
                           COALESCE(NULLIF(TRIM(m.Code),''),''),
                           CASE WHEN {localOrFolderSql} THEN 1 ELSE 0 END,
                           CASE WHEN EXISTS(
                               SELECT 1 FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
                                WHERE f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                                  AND COALESCE(f.ExistsState,'')<>'Missing'
                                  AND (l.Id IS NULL OR (l.IsEnabled=1{(hasAvailabilityColumn ? " AND COALESCE(l.AvailabilityStatus,'Online')='Online'" : string.Empty)}))
                           ) THEN 1 ELSE 0 END
                      FROM Movies m
                     WHERE m.Id IN (SELECT value FROM json_each($ids))
                    """;
                readMovies.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
                await using var reader = await readMovies.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) {
                    movieInfo[reader.GetInt64(0)] = (reader.GetString(1).Length > 0, reader.GetInt64(2) == 1, reader.GetInt64(3) == 1);
                }
            }
            await using (var readImages = db.CreateCommand()) {
                readImages.CommandText = """
                    SELECT i.MovieId, i.ImageType, i.FilePath, COALESCE(i.SourceProvider,'')
                      FROM Images i
                     WHERE i.MovieId IN (SELECT value FROM json_each($ids))
                       AND trim(COALESCE(i.FilePath,''))<>''
                       AND i.ImageType IN ('Poster','Fanart','BigPic','Thumbnail','Preview','ExtraPic','Screenshot','GeneratedCard')
                    """;
                readImages.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
                await using var reader = await readImages.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    imageRows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((_, _, string filePath, _) in imageRows) if (!string.IsNullOrWhiteSpace(filePath)) uniquePaths.Add(filePath);
        Dictionary<string, bool> existsMap = MaintenanceReader.CheckPathsBatch(uniquePaths, null, token);
        var hasPoster = new HashSet<long>();
        var hasFanart = new HashSet<long>();
        var hasPreview = new HashSet<long>();
        var hasScreenshot = new HashSet<long>();
        var hasAnyLocalVisual = new HashSet<long>();
        foreach ((long movieId, string imageType, string filePath, string sourceProvider) in imageRows) {
            if (!existsMap.GetValueOrDefault(filePath)) continue;
            if (imageType.Equals("GeneratedCard", StringComparison.OrdinalIgnoreCase)) {
                if (sourceProvider.Equals("ManualDisplay", StringComparison.OrdinalIgnoreCase)
                    || sourceProvider.Equals("ManualCrop", StringComparison.OrdinalIgnoreCase)
                    || sourceProvider.Equals("LocalReplace", StringComparison.OrdinalIgnoreCase)) {
                    hasPoster.Add(movieId);
                    hasAnyLocalVisual.Add(movieId);
                }
                continue;
            }
            hasAnyLocalVisual.Add(movieId);
            if (imageType.Equals("Poster", StringComparison.OrdinalIgnoreCase))
                hasPoster.Add(movieId);
            else if (imageType.Equals("Fanart", StringComparison.OrdinalIgnoreCase)
                || imageType.Equals("BigPic", StringComparison.OrdinalIgnoreCase)
                || imageType.Equals("Thumbnail", StringComparison.OrdinalIgnoreCase))
                hasFanart.Add(movieId);
            else if (imageType.Equals("Preview", StringComparison.OrdinalIgnoreCase)
                || imageType.Equals("ExtraPic", StringComparison.OrdinalIgnoreCase))
                hasPreview.Add(movieId);
            else if (imageType.Equals("Screenshot", StringComparison.OrdinalIgnoreCase))
                hasScreenshot.Add(movieId);
        }

        var enabledSet = new HashSet<string>(enabledFields, StringComparer.OrdinalIgnoreCase);
        bool checkPoster = enabledSet.Contains("poster");
        bool checkFanart = enabledSet.Contains("fanart");
        bool checkPreview = enabledSet.Contains("preview");
        bool checkScreenshot = enabledSet.Contains("screenshot");

        var screenshotOnlyIds = new List<long>();
        var codelessScreenshotFallback = new HashSet<long>();
        var scrapeIdsByTargetJson = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        var scrapeIds = new List<long>();
        var alsoScreenshotIds = new HashSet<long>();
        void AddScrapeTarget(string targetJson, long movieId)
        {
            if (!scrapeIdsByTargetJson.TryGetValue(targetJson, out List<long>? bucket)) {
                bucket = [];
                scrapeIdsByTargetJson[targetJson] = bucket;
            }
            bucket.Add(movieId);
            scrapeIds.Add(movieId);
        }

        foreach (long id in ids) {
            if (!movieInfo.TryGetValue(id, out var info) || !info.Online) {
                AddScrapeTarget("[\"Poster\",\"Fanart\"]", id);
                continue;
            }
            if (info.IsLocalOrFolder) {
                if (!hasAnyLocalVisual.Contains(id)) {
                    screenshotOnlyIds.Add(id);
                } else {
                    AddScrapeTarget("[\"Poster\",\"Fanart\"]", id);
                }
                continue;
            }
            bool missPoster = checkPoster && !hasPoster.Contains(id);
            bool missFanart = checkFanart && !hasFanart.Contains(id);
            bool missPreview = checkPreview && !hasPreview.Contains(id);
            bool missScreenshot = checkScreenshot && !hasScreenshot.Contains(id);
            bool needsScrape = missPoster || missFanart || missPreview;

            if (missScreenshot && !needsScrape) {
                screenshotOnlyIds.Add(id);
                continue;
            }
            if (!info.HasNumber && missScreenshot && imageTasks is not null) {
                screenshotOnlyIds.Add(id);
                codelessScreenshotFallback.Add(id);
                continue;
            }

            string targetJson = missPreview && !missPoster && !missFanart
                ? "[\"Preview\"]"
                : missPreview
                    ? "[\"Poster\",\"Fanart\",\"Preview\"]"
                    : "[\"Poster\",\"Fanart\"]";
            AddScrapeTarget(targetJson, id);
            if (info.HasNumber && missScreenshot) alsoScreenshotIds.Add(id);
        }

        var syncStates = new Dictionary<long, ImageRepairTask>();
        var withoutNumber = new HashSet<long>();
        if (scrapeIds.Count > 0) {
            await using var db = await OpenAsync();
            await using var tx = db.BeginTransaction(deferred: false);
            string queuedAt = Now();
            int inserted = 0;
            foreach ((string targetJson, List<long> groupIds) in scrapeIdsByTargetJson) {
                await using var insert = db.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = $"""
                    INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
                    SELECT 'Sync','Pending','Pending',0,1,0,json_object('MovieId',m.Id,'Trigger','ImageRepair','DeepRetry',json('true'),'Overwrite',json('false'),'TargetFields',json($targets)),$at,$at,m.Id
                    FROM Movies m WHERE m.Id IN (SELECT value FROM json_each($ids))
                    AND NULLIF(TRIM(COALESCE(m.Code,'')),'') IS NOT NULL
                    AND EXISTS(
                        SELECT 1 FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
                         WHERE f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
                           AND COALESCE(f.ExistsState,'')<>'Missing'
                           AND (l.Id IS NULL OR (l.IsEnabled=1{(hasAvailabilityColumn ? " AND COALESCE(l.AvailabilityStatus,'Online')='Online'" : string.Empty)}))
                    )
                    AND NOT EXISTS(SELECT 1 FROM Tasks t WHERE t.TaskType='Sync' AND t.CurrentMovieId=m.Id AND t.Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled'))
                    """;
                insert.Parameters.AddWithValueSafe("$targets", targetJson);
                insert.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(groupIds));
                insert.Parameters.AddWithValueSafe("$at", queuedAt);
                inserted += await insert.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
            if (inserted > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);

            // Include an already queued image repair, but never claim an unrelated Sync
            // task as an image repair. Conflicts are explicit per-movie results.
            await using var read = db.CreateCommand();
            read.CommandText = """
                SELECT m.Id,t.Id FROM Movies m LEFT JOIN Tasks t ON t.Id=(
                  SELECT MAX(Id) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=m.Id
                    AND json_extract(PayloadJson,'$.Trigger')='ImageRepair'
                    AND (CreatedAt=$at OR Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')))
                WHERE m.Id IN (SELECT value FROM json_each($ids))
                """;
            read.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(scrapeIds));
            read.Parameters.AddWithValueSafe("$at", queuedAt);
            var found = new Dictionary<long, long>();
            await using (var rows = await read.ExecuteReaderAsync(token)) while (await rows.ReadAsync(token)) if (!rows.IsDBNull(1)) found[rows.GetInt64(0)] = rows.GetInt64(1);
            await using (var query = db.CreateCommand()) {
                query.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids)) AND NULLIF(TRIM(COALESCE(Code,'')),'') IS NULL";
                query.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(scrapeIds));
                await using var rows = await query.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token)) withoutNumber.Add(rows.GetInt64(0));
            }
            foreach (var state in await ReadImageRepairStatesAsync(found.Values.ToArray(), token))
                syncStates[state.MovieId] = state;
        }

        IReadOnlyDictionary<long, ImageTaskLaunchResult> shotStates = new Dictionary<long, ImageTaskLaunchResult>();
        long[] allShotIds = screenshotOnlyIds.Concat(alsoScreenshotIds).Distinct().ToArray();
        if (allShotIds.Length > 0 && imageTasks is not null) {
            shotStates = await imageTasks.EnqueueScreenshotBatchAsync(allShotIds, automatic: false, token);
        }

        var screenshotSet = new HashSet<long>(screenshotOnlyIds);
        var results = new List<ImageRepairTask>(ids.Length);
        foreach (long id in ids) {
            if (screenshotSet.Contains(id)) {
                if (imageTasks is null) {
                    results.Add(new(0, id, "Skipped", "当前未启用本地截图任务服务，已跳过。", "Screenshot"));
                } else if (shotStates.TryGetValue(id, out ImageTaskLaunchResult? shot)) {
                    string msg = codelessScreenshotFallback.Contains(id)
                        ? "已发起本地截图任务；缺少番号，未执行封面/背景图同步。"
                        : shot.Message;
                    results.Add(new(shot.TaskId, id, shot.Status, msg, "Screenshot"));
                } else {
                    results.Add(new(0, id, "Failed", "创建本地截图任务失败。", "Screenshot"));
                }
                continue;
            }
            if (syncStates.TryGetValue(id, out ImageRepairTask? syncState)) {
                if (alsoScreenshotIds.Contains(id) && shotStates.TryGetValue(id, out ImageTaskLaunchResult? shot) && shot.TaskId > 0) {
                    string baseMsg = string.IsNullOrWhiteSpace(syncState.Message) ? "已加入图片修复队列" : syncState.Message;
                    syncState = syncState with { Message = $"{baseMsg}（已同时加入本地截图任务）" };
                }
                results.Add(syncState with { TaskType = "Sync" });
            } else if (withoutNumber.Contains(id)) {
                results.Add(new(0, id, "Skipped", "影片没有番号，已跳过图片修复。", "Sync"));
            } else {
                results.Add(new(0, id, "Failed", "影片不存在或已有同步任务，请在任务中心核实后重试。", "Sync"));
            }
        }
        return results;
    }

    public async Task<IReadOnlyList<ImageRepairTask>> ReadImageRepairStatesAsync(IReadOnlyList<long> ids, CancellationToken token = default)
    {
        if (ids.Count > 10000) throw new ArgumentException("任务数量超限。");
        await using var db = await OpenReadOnlyAsync(token);
        await using var read = db.CreateCommand();
        read.CommandText = "SELECT Id,COALESCE(CurrentMovieId,json_extract(PayloadJson,'$.MovieId')),Status,COALESCE(ErrorMessage,ResultSummary),TaskType FROM Tasks WHERE Id IN (SELECT value FROM json_each($ids)) AND TaskType='Sync' AND json_extract(PayloadJson,'$.Trigger')='ImageRepair'";
        read.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
        var states = new List<ImageRepairTask>();
        await using var rows = await read.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token)) states.Add(new(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.GetString(4)));
        return states;
    }

    private async Task<bool> IsImageRepairAsync(long id)
    {
        await using var db = await OpenAsync();
        return await ScalarLongAsync(db, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND json_valid(PayloadJson) AND json_extract(PayloadJson,'$.Trigger')='ImageRepair'", ("$id", id)) > 0;
    }

    private async Task RunImageRepairAsync(long taskId, MetadataProviderContext settings, CancellationToken token)
    {
        try {
            SyncMovie movie = await ReadMovieAsync(taskId, token);
            using var permit = await MediaMutationGuard.EnterAsync(databasePath, movie.Id, [movie.PrimaryFile], token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(240));
            var operation = deadline.Token;
            var storage = await pathResolver.GetSettingsAsync(operation);
            var assets = new ImageWorkflowService(databasePath, storage.RootPath, pathResolver);
            await StageAsync(taskId, "Preparing", 10, "检查并恢复已有图片", operation);
            bool includePreview = await TaskRequestsPreviewAsync(taskId, operation);
            var notes = (await assets.RecoverRepairImagesAsync(movie, operation)).ToList();
            var missing = await assets.MissingRepairImagesAsync(movie.Id, operation, includePreview);
            var repairedTypes = new List<string>();
            var errors = new List<string>();
            bool hadUncheckedSources = false;
            if (missing.Length > 0) {
                await using var db = await OpenAsync();
                var protectedTypes = new HashSet<string>(StringComparer.Ordinal);
                await using (var read = db.CreateCommand()) {
                    read.CommandText = "SELECT DISTINCT ImageType FROM Images WHERE MovieId=$id AND (IsLocked=1 OR Ownership='User')";
                    read.Parameters.AddWithValueSafe("$id", movie.Id);
                    await using var rows = await read.ExecuteReaderAsync(operation);
                    while (await rows.ReadAsync(operation)) protectedTypes.Add(
                        MediaStoragePathResolver.NormalizeResourceType(rows.GetString(0)));
                }
                var requested = missing.Where(type => !protectedTypes.Contains(type)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool hasFolderCol = await HasLibraryFolderColumnAsync(db, operation);
                bool localOnly = await ScalarLongAsync(db,
                    $"SELECT COUNT(*) FROM Movies m WHERE m.Id=$id AND {MetadataHealthDefinition.LocalOrFolderOnlyMovie("m", hasFolderCol)}",
                    ("$id", movie.Id)) > 0;
                if (requested.Count > 0 && !localOnly) {
                    MovieNumberExtractionResult? extraction = movieNumberExtractor?.Extract(movie.Code);
                    string? code = extraction?.NormalizedNumber ?? NormalizeSyncCode(movie.Code);
                    if (!string.IsNullOrWhiteSpace(extraction?.NormalizedNumber)
                        && extraction.Confidence < movieNumberExtractor!.MinimumAutoSyncConfidence)
                        errors.Add($"番号识别置信度 {extraction.Confidence:0.00} 低于自动同步阈值 {movieNumberExtractor.MinimumAutoSyncConfidence:0.00}，未请求图片来源。");
                    else if (string.IsNullOrWhiteSpace(code)) errors.Add("没有可用于图片同步的番号。");
                    else {
                        MetadataProviderContext configuredSettings = settings with {
                            CurrentMoviePath = movie.PrimaryFile,
                            ForceRefresh = false,
                            DeepRetry = false,
                            RequestedFields = requested,
                            ProviderLog = (source, message, logToken) => logs.WriteAsync(taskId, "Info", $"【{source}】{message}", logToken),
                            ProviderFailure = diagnostics.ReportRuntimeFailureAsync,
                            ProviderSuccess = diagnostics.ReportRuntimeSuccessAsync,
                        };
                        settings = await diagnostics.FilterMovieProvidersAsync(configuredSettings, operation);
                        var uncheckedSources = new List<string>();
                        bool selectedSource(string name) => string.IsNullOrWhiteSpace(configuredSettings.PreferredSource)
                            || configuredSettings.PreferredSource.Equals(name, StringComparison.OrdinalIgnoreCase);
                        if (selectedSource("Amane") && configuredSettings.Amane.Enabled && !settings.Amane.Enabled) uncheckedSources.Add("Amane");
                        if (selectedSource("MetaTube") && configuredSettings.MetaTube.Enabled && !settings.MetaTube.Enabled) uncheckedSources.Add("MetaTube");
                        if (selectedSource("JavBus") && configuredSettings.JavBus.Enabled && !settings.JavBus.Enabled) uncheckedSources.Add("JavBus");
                        bool useAmaneDeepScope = amaneConfigSync is not null
                            && settings.Amane.Enabled
                            && (string.IsNullOrWhiteSpace(settings.PreferredSource) || settings.PreferredSource.Equals("Amane", StringComparison.OrdinalIgnoreCase));

                        async Task RunRepairStageAsync(MetadataProviderContext stageSettings, bool isDeepStage)
                        {
                            await StageAsync(taskId, "FetchingMetadata", isDeepStage ? 45 : 30,
                                isDeepStage ? "全站深度查找缺失图片" : "常规来源查漏补缺缺失图片", operation);
                            IReadOnlyList<MetadataSearchResult> matches = provider is CompositeMetadataProvider
                                ? await provider.SearchAsync(code, stageSettings, operation)
                                : await RunProviderCallAsync(() => provider.SearchAsync(code, stageSettings, operation), operation);
                            foreach (var match in matches.Take(5)) {
                                await EnsureRunnableAsync(taskId, operation);
                                ProviderMetadata? metadata = provider is CompositeMetadataProvider
                                    ? await provider.GetMetadataAsync(match, stageSettings, operation)
                                    : await RunProviderCallAsync(() => provider.GetMetadataAsync(match, stageSettings, operation), operation);
                                if (metadata is null || !(movieNumberExtractor?.AreEquivalent(code, metadata.Code, metadata.ExternalId)
                                    ?? Comparable(metadata.Code).Equals(Comparable(code), StringComparison.OrdinalIgnoreCase))) continue;
                                var candidates = (await provider.GetImagesAsync(metadata, operation)).Where(image => requested.Contains(MediaStoragePathResolver.NormalizeResourceType(image.Type))).ToArray();
                                if (candidates.Length == 0)
                                    errors.Add($"来源 {metadata.Provider} 未提供 {string.Join("、", requested)} 图片地址。");
                                await StageAsync(taskId, "DownloadingImages", isDeepStage ? 70 : 55, "下载缺失图片", operation);
                                var failed = new List<ImageDownloadFailure>();
                                async Task TryCandidateAsync(MetadataImage candidate)
                                {
                                    string type = MediaStoragePathResolver.NormalizeResourceType(candidate.Type);
                                    if (!requested.Contains(type)) return;
                                    string source = candidate.Provider?.Split('/')[0] ?? metadata.Provider;
                                    if (!stageSettings.DownloadImages(source)) {
                                        errors.Add($"来源 {source} 的图片下载已关闭。");
                                        return;
                                    }
                                    ImageDownloadOptions options = RepairImageOptions(stageSettings, source) with {
                                        UniqueSuffix = $"repair-{taskId}-{Guid.NewGuid():N}"
                                    };
                                    try {
                                        ImageDownloadBatchResult result = await images.DownloadBatchAsync(pathResolver,
                                            new(movie.Id, movie.Code, movie.Title), [candidate], stageSettings.TimeoutSeconds(source), false, operation, options,
                                            network: stageSettings.NetworkSettings);
                                        foreach (SavedImage image in result.Images) {
                                            await EnsureRunnableAsync(taskId, operation);
                                            await assets.AttachRepairImageAsync(movie.Id, image.Type, image.Path, source, operation);
                                            requested.Remove(image.Type);
                                            lock (repairedTypes) repairedTypes.Add(MediaStoragePathResolver.NormalizeResourceType(image.Type));
                                        }
                                        failed.AddRange(result.Failures);
                                    } catch (Exception error) when (error is not OperationCanceledException) {
                                        failed.Add(new(type, source, candidate.Url, false, error));
                                    }
                                }
                                foreach (MetadataImage candidate in candidates) await TryCandidateAsync(candidate);
                                if (requested.Count > 0 && provider is IImageFallbackProvider fallback
                                    && string.IsNullOrWhiteSpace(stageSettings.PreferredSource)) {
                                    foreach (string type in requested.Where(type => failed.All(failure =>
                                                 !MediaStoragePathResolver.NormalizeResourceType(failure.Type).Equals(type, StringComparison.OrdinalIgnoreCase))))
                                        failed.Add(new(type, metadata.Provider, string.Empty, false,
                                            new InvalidOperationException("当前来源没有可用图片地址。")));
                                    IReadOnlyList<MetadataImage> alternatives = provider is CompositeMetadataProvider
                                        ? await fallback.FindAlternateImagesAsync(code, stageSettings, failed, operation)
                                        : await RunProviderCallAsync(() => fallback.FindAlternateImagesAsync(code, stageSettings, failed, operation), operation);
                                    foreach (MetadataImage alternative in alternatives) await TryCandidateAsync(alternative);
                                }
                                errors.AddRange(failed.Where(failure => requested.Contains(MediaStoragePathResolver.NormalizeResourceType(failure.Type)))
                                    .Select(failure => ImageFailureSummary([failure])));
                                if (requested.Count == 0) break;
                            }
                            if (matches.Count == 0 && isDeepStage) errors.Add("图片数据源没有返回匹配结果。");
                        }

                        // Stage 1: Fast baseline lookup reusing Amane cache and default routes.
                        await RunRepairStageAsync(settings, isDeepStage: false);

                        // Stage 2: Escalate to full-site deep sync only when Stage 1 still leaves requested images missing.
                        if (requested.Count > 0) {
                            errors.Clear();
                            await logs.WriteAsync(taskId, "Info", $"常规来源未补齐缺失图片（{string.Join("、", requested)}），升级至全站深度检索。", operation);
                            await using IAsyncDisposable? amaneDeepScope = useAmaneDeepScope
                                ? await amaneConfigSync!.EnterDeepSyncAsync(settings.Amane, settings.NetworkSettings,
                                    (msg, ct) => logs.WriteAsync(taskId, "Info", $"【Amane 深度模式】{msg}", ct), operation)
                                : null;
                            await RunRepairStageAsync(settings with { ForceRefresh = true, DeepRetry = true }, isDeepStage: true);
                        } else {
                            await logs.WriteAsync(taskId, "Info", "【两段式深度补缺】常规来源已补齐缺失图片，跳过全站深度扩展。", operation);
                        }

                        if (requested.Count > 0 && uncheckedSources.Count == 0 && string.IsNullOrWhiteSpace(settings.PreferredSource) && errors.Count == 0)
                            errors.Add($"找到候选，但当前来源未提供可下载的 {string.Join("、", requested)} 图片。");
                        if (requested.Count > 0 && uncheckedSources.Count > 0) {
                            hadUncheckedSources = true;
                            errors.Add($"来源 {string.Join("、", uncheckedSources)} 未完成健康或路径核查，不能认定全部来源均无可用图片。");
                        }
                    }
                } else if (localOnly) errors.Add("普通媒体库没有可用的现有图片，不执行番号同步。");
            }
            var remaining = await assets.MissingRepairImagesAsync(movie.Id, operation, includePreview);
            await EnsureRunnableAsync(taskId, operation);
            bool onlySourceNoData = remaining.Length > 0
                && !hadUncheckedSources
                && errors.Count > 0
                && errors.All(e => e.Contains("未提供", StringComparison.Ordinal)
                    || e.Contains("没有可用图片地址", StringComparison.Ordinal)
                    || e.Contains("未提供可下载", StringComparison.Ordinal)
                    || e.Contains("图片下载已关闭", StringComparison.Ordinal));
            string status = remaining.Length == 0
                ? "Completed"
                : remaining.Length < missing.Length
                    ? "CompletedWithErrors"
                    : onlySourceNoData
                        ? "CompletedWithWarnings"
                        : "Failed";
            // Local restoration may have repaired one type before the first missing snapshot.
            if (status == "Failed" && notes.Any(note => note.Contains("已恢复"))) status = "CompletedWithErrors";
            static string Label(string t) => MetadataHealthRules.UserLabelFor(t);
            string[] distinctRepaired = repairedTypes.Distinct(StringComparer.OrdinalIgnoreCase).Select(Label).ToArray();
            string[] remainingLabels = remaining.Select(Label).ToArray();
            string repairedSummary = distinctRepaired.Length > 0
                ? $"已补充：{string.Join("、", distinctRepaired)}。"
                : (includePreview ? "封面、背景图和预览图均已正常。" : "封面和背景图均已正常。");
            string message = remaining.Length == 0
                ? repairedSummary
                : $"{(distinctRepaired.Length > 0 ? $"已补充 {string.Join("、", distinctRepaired)}，" : "")}仍缺少 {string.Join("、", remainingLabels)}。{string.Join(" ", notes.Concat(errors))}";
            await using var finish = await OpenAsync();
            await ExecuteAsync(finish, "UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,CompletedItems=1,ResultSummary=$summary,ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
                ("$status", status), ("$summary", message), ("$error", status == "Completed" ? null : message), ("$at", Now()), ("$id", taskId));
            await logs.WriteAsync(taskId, status == "Completed" ? "Info" : "Warning", message, operation);
            health?.Invalidate();
            SmartOrganizationReader.Invalidate(databasePath);
            LibraryCacheVersion.BumpMetadata(databasePath);
        } catch (OperationCanceledException) {
            await using var db = await OpenAsync();
            string? state = await ScalarTextAsync(db, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", taskId));
            if (token.IsCancellationRequested || state is "Cancelled" or "Paused") await MarkInterruptedAsync(taskId);
            else await FailAsync(taskId, new TimeoutException("图片修复请求超时，已有图片和已完成的关联保留，可稍后重试。"));
        }
        catch (Exception error) { await FailAsync(taskId, error); }
    }

    private static Task<bool> HasLibraryFolderColumnAsync(SqliteConnection db, CancellationToken token) =>
        SqlitePriority.ColumnExistsAsync(db, "Libraries", "IsFolder", token);

    private async Task<bool> TaskRequestsPreviewAsync(long taskId, CancellationToken token)
    {
        await using var db = await OpenAsync();
        string? payloadJson = await ScalarTextAsync(db, "SELECT PayloadJson FROM Tasks WHERE Id=$id", ("$id", taskId));
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("TargetFields", out JsonElement targets) && targets.ValueKind == JsonValueKind.Array) {
                foreach (JsonElement item in targets.EnumerateArray()) {
                    string? val = item.GetString();
                    if (val is not null && val.Equals("Preview", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        } catch { }
        return false;
    }

    private static ImageDownloadOptions RepairImageOptions(MetadataProviderContext settings, string source) =>
        ImageDownloadService.OptionsForSource(settings, source);
}
