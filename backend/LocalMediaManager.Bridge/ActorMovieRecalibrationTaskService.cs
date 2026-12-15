using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record ActorMovieRecalibrationCandidateDto(
    long ActorId,
    string ActorName,
    int CodedMovieCount,
    string SuspectReason,
    string SuspectReasonLabel,
    IReadOnlyList<string> SampleCodes,
    bool HasAvatar);

public sealed record ActorMovieRecalibrationPreviewDto(
    int TotalScannedActors,
    int SuspectActorCount,
    int TotalUniqueCodedMovies,
    IReadOnlyList<ActorMovieRecalibrationCandidateDto> Candidates);

public sealed record ActorMovieRecalibrationStartCommand(
    IReadOnlyList<long>? ActorIds = null,
    bool IncludeAllSuspects = false);

public sealed record ActorMovieRecalibrationTaskSnapshotDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage);

public sealed record ActorMovieRecalibrationStartResultDto(
    long Id,
    string Status,
    int ProgressCurrent,
    int ProgressTotal,
    string? Summary,
    string? ErrorMessage,
    bool AlreadyRunning);

public sealed record ActorMovieRecalibrationChangeDto(
    long MovieId,
    string Code,
    string MovieTitle,
    IReadOnlyList<string> PreviousActors,
    IReadOnlyList<string> UpdatedActors,
    string Provider);

public sealed record ActorMovieRecalibrationResultDto(
    int TotalMovies,
    int CheckedMovies,
    int UpdatedMovies,
    int UnchangedMovies,
    int SkippedMovies,
    int FailedMovies,
    long ElapsedMs,
    IReadOnlyList<ActorMovieRecalibrationChangeDto> RecentChanges);

public sealed record ActorMovieRecalibrationLatestStateDto(
    ActorMovieRecalibrationTaskSnapshotDto? ActiveTask,
    string? LatestCompletedAt,
    ActorMovieRecalibrationResultDto? Result,
    ActorMovieRecalibrationTaskSnapshotDto? LatestFinishedTask = null);

internal sealed record ActorMovieRecalibrationPayload(
    IReadOnlyList<long> ActorIds,
    IReadOnlyList<long> MovieIds);

/// <summary>
/// Deterministic, fail-closed background worker that re-verifies MovieActors for unlocked Standard-library
/// coded movies against authoritative configured metadata providers (Amane / MetaTube / JavBus) without
/// modifying titles, covers, ratings, NFOs, or disk files.
/// </summary>
public sealed class ActorMovieRecalibrationTaskService(
    string databasePath,
    MetadataProviderSettingsService settingsService,
    IMetadataProvider provider,
    TaskLogService logs,
    IMovieNumberExtractor? movieNumberExtractor = null) : BackgroundService
{
    internal const string TaskTypeName = "ActorMovieRecalibration";
    internal const string VerifiedAuditTypeName = "ActorMovieRecalibrationVerified";
    private const int OmnibusSurgicalThreshold = 5;
    private const int MaxRecentChanges = 80;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlySet<string> ActorsOnlyFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Actors" };
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    private readonly SemaphoreSlim startGate = new(1, 1);

    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out CancellationTokenSource? source)
        ? source.CancelAsync()
        : Task.CompletedTask;

    public async Task<TaskMutationResult> CancelAsync(long id, CancellationToken ct = default)
    {
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source))
            await source.CancelAsync();
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType=$type", ("$id", id), ("$type", TaskTypeName)) == 0)
            throw new KeyNotFoundException("按番号校正演员关联任务不存在。");
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
            ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Warning", "按番号校正演员关联任务已取消。", ct);
        return new(id, "Cancelled", "按番号校正演员关联任务已取消。");
    }

    public async Task<ActorMovieRecalibrationPreviewDto> PreviewAsync(CancellationToken ct = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        bool hasSource = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Source", ct);
        bool hasExtended = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "DebutDate", ct);
        bool hasSourcesJson = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", ct);
        bool hasImages = await SqlitePriority.TableExistsAsync(connection, "Images", ct);
        bool hasValidationCol = hasImages && await SqlitePriority.ColumnExistsAsync(connection, "Images", "ValidationStatus", ct);
        bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsFolder", ct);
        bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", ct);
        bool hasLibType = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "LibraryType", ct);
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", ct);

        string sourceExpr = hasSource ? "COALESCE(a.Source,'Scraper')" : "'Scraper'";
        string debutExpr = hasExtended ? "a.DebutDate" : "NULL";
        string jsonExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string validImgClause = hasValidationCol ? " AND COALESCE(i.ValidationStatus,'Valid') NOT IN ('Invalid','Missing','Corrupt','Unsupported')" : "";
        string avatarExpr = hasImages
            ? $"EXISTS(SELECT 1 FROM Images i WHERE i.MovieId IS NULL AND i.ActorId=a.Id AND i.ImageType='ActorAvatar' AND COALESCE(trim(i.FilePath),'')<>''{validImgClause})"
            : "0";
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        string unlockedActorsClause = hasManualEdits
            ? "AND NOT EXISTS(SELECT 1 FROM MovieManualEdits me WHERE me.MovieId=m.Id AND me.FieldName='Actors')"
            : "";

        // Load movie IDs already verified/recalibrated against authoritative sources from OperationAudit
        // (zero DB migration, 100% DEC-003 compliant) so already-verified amateur/short-kana movies
        // drop out of the pending list once verified unless the actor becomes actively polluted again.
        HashSet<long> verifiedMovieIds = await LoadVerifiedMovieIdsAsync(connection, ct);

        // 1. Collect all unlocked Standard-library coded movies grouped by actor.
        var moviesByActor = new Dictionary<long, List<(long MovieId, string Code)>>();
        await using (SqliteCommand mvCmd = connection.CreateCommand()) {
            mvCmd.CommandText = $"""
                SELECT DISTINCT ma.ActorId, m.Id, trim(m.Code)
                  FROM MovieActors ma
                  JOIN Movies m ON m.Id = ma.MovieId
                  JOIN MediaFiles mf ON mf.MovieId = m.Id AND mf.IsPrimary = 1 AND mf.MediaType = 'Video' AND COALESCE(mf.ExistsState,'') <> 'Missing'
                  JOIN Libraries l ON l.Id = mf.LibraryId AND COALESCE(l.IsEnabled,1) = 1
                 WHERE ma.ActorId > 0
                   AND {libTypeExpr} = 'Standard'
                   AND COALESCE(trim(m.Code),'') <> ''
                   AND UPPER(trim(m.Code)) NOT LIKE 'FC2%'
                   {unlockedActorsClause}
                 ORDER BY ma.ActorId, m.Id DESC
                """;
            await using SqliteDataReader r = await mvCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) {
                long actorId = r.GetInt64(0);
                long movieId = r.GetInt64(1);
                string code = r.GetString(2);
                if (!moviesByActor.TryGetValue(actorId, out var list))
                    moviesByActor[actorId] = list = [];
                list.Add((movieId, code));
            }
        }

        if (moviesByActor.Count == 0)
            return new(0, 0, 0, []);

        int totalScannedActors = 0;
        var candidates = new List<ActorMovieRecalibrationCandidateDto>();
        var uniqueMovieIds = new HashSet<long>();

        await using (SqliteCommand aCmd = connection.CreateCommand()) {
            aCmd.CommandText = $"""
                SELECT a.Id, a.Name, {sourceExpr}, a.Alias, a.BirthDate, {debutExpr}, a.Description, a.HeightCm, a.Cup, {jsonExpr}, {avatarExpr}
                  FROM Actors a
                 WHERE a.Id > 0
                """;
            await using SqliteDataReader r = await aCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) {
                totalScannedActors++;
                long id = r.GetInt64(0);
                if (!moviesByActor.TryGetValue(id, out var actorMovies) || actorMovies.Count == 0)
                    continue;

                string name = r.GetString(1);
                if (ActorNameSanitizer.IsDirtyUiActorName(name))
                    continue;
                string source = r.IsDBNull(2) ? "Scraper" : r.GetString(2);
                string? alias = r.IsDBNull(3) ? null : r.GetString(3);
                string? birthDate = r.IsDBNull(4) ? null : r.GetString(4);
                string? debutDate = r.IsDBNull(5) ? null : r.GetString(5);
                string? description = r.IsDBNull(6) ? null : r.GetString(6);
                int? heightCm = r.IsDBNull(7) ? null : r.GetInt32(7);
                string? cup = r.IsDBNull(8) ? null : r.GetString(8);
                string sourcesJson = r.IsDBNull(9) ? string.Empty : r.GetString(9);
                bool hasAvatar = !r.IsDBNull(10) && r.GetInt64(10) == 1;

                string nameCanon = ActorCatalogService.CanonicalKey(name);
                var polluted = ActorCatalogService.InspectActorPollution(name, alias, birthDate, debutDate, description, sourcesJson);
                bool isCurrentlyPolluted = polluted is { RepairAction: "ResetAutoProfile" };
                bool isCustom = string.Equals(source, "User", StringComparison.OrdinalIgnoreCase);
                bool hasRealProfile = ActorProfileService.IsValidStoredDate(birthDate)
                    || !string.IsNullOrWhiteSpace(description)
                    || heightCm is >= 100 and <= 250
                    || !string.IsNullOrWhiteSpace(cup);
                bool isUltraShort = ActorNameSanitizer.IsUltraShortGenericName(name, nameCanon)
                    && (!hasAvatar || actorMovies.Count >= 3 || isCurrentlyPolluted);
                bool isSuspectShortKana = ActorNameSanitizer.IsShortPureKanaName(name, nameCanon)
                    && (!hasAvatar || !hasRealProfile);
                bool isShortKanaOrUltraShort = isUltraShort || isSuspectShortKana;

                // Scale-safe suspect check for 50k-movie libraries: NEVER flag normal full-name commercial actresses
                // (e.g. 三上悠亜 / 天馬ゆい / 森日向子 / 美咲かんな / 美園和花) whose profiles are merely un-enriched;
                // they only need profile enrichment, NOT movie recalibration. Only surface non-full short names
                // (e.g. miru / TINA / 2-kanji without profile) when empty-profile across >=2 movies.
                bool isShortNonFull = !ActorCatalogService.IsSafeFullActorNameForGlobalAlias(name, nameCanon);
                bool isEmptyProfileMultiMovie = !isCustom && !hasAvatar && !hasRealProfile
                    && actorMovies.Count >= 2
                    && isShortNonFull;

                if (!isCurrentlyPolluted && !isShortKanaOrUltraShort && !isEmptyProfileMultiMovie)
                    continue;

                // Skip movies already verified against authoritative sources unless the actor is currently polluted.
                List<(long MovieId, string Code)> effectiveMovies = isCurrentlyPolluted
                    ? actorMovies
                    : actorMovies.Where(m => !verifiedMovieIds.Contains(m.MovieId)).ToList();
                if (effectiveMovies.Count == 0)
                    continue;

                string reason;
                string reasonLabel;
                if (isCurrentlyPolluted) {
                    reason = "CurrentPollution";
                    reasonLabel = "当前串并污染";
                } else if (isShortKanaOrUltraShort) {
                    reason = "ShortKanaOrUltraShort";
                    reasonLabel = "超短/纯假名易串并";
                } else {
                    reason = "EmptyProfileMultiMovie";
                    reasonLabel = "空档案无头像多片核验";
                }

                foreach ((long movieId, _) in effectiveMovies)
                    uniqueMovieIds.Add(movieId);

                string[] sampleCodes = effectiveMovies
                    .Select(x => x.Code)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToArray();

                candidates.Add(new(
                    ActorId: id,
                    ActorName: name,
                    CodedMovieCount: effectiveMovies.Count,
                    SuspectReason: reason,
                    SuspectReasonLabel: reasonLabel,
                    SampleCodes: sampleCodes,
                    HasAvatar: hasAvatar));
            }
        }

        candidates.Sort((a, b) => {
            int Rank(string reason) => reason switch {
                "CurrentPollution" => 0,
                "ShortKanaOrUltraShort" => 1,
                _ => 2,
            };
            int cmp = Rank(a.SuspectReason).CompareTo(Rank(b.SuspectReason));
            if (cmp != 0) return cmp;
            cmp = b.CodedMovieCount.CompareTo(a.CodedMovieCount);
            return cmp != 0 ? cmp : string.Compare(a.ActorName, b.ActorName, StringComparison.Ordinal);
        });

        return new(totalScannedActors, candidates.Count, uniqueMovieIds.Count, candidates);
    }

    public async Task<ActorMovieRecalibrationStartResultDto> StartAsync(
        ActorMovieRecalibrationStartCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        await startGate.WaitAsync(ct);
        try {
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
            ActorMovieRecalibrationTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);
            if (active is not null)
                return ToStartResult(active, alreadyRunning: true);

            long[] actorIds = (command.ActorIds ?? []).Where(id => id > 0).Distinct().ToArray();
            if (actorIds.Length == 0 && command.IncludeAllSuspects) {
                ActorMovieRecalibrationPreviewDto preview = await PreviewAsync(ct);
                actorIds = preview.Candidates.Select(c => c.ActorId).Distinct().ToArray();
            }
            if (actorIds.Length == 0)
                throw new ArgumentException("请至少选择 1 位需要按番号校正关联影片的演员。");

            bool skipAlreadyVerified = command.IncludeAllSuspects || actorIds.Length > 1;
            long[] movieIds = await CollectTargetMovieIdsAsync(connection, actorIds, skipAlreadyVerified, ct);
            if (movieIds.Length == 0 && skipAlreadyVerified && !command.IncludeAllSuspects)
                movieIds = await CollectTargetMovieIdsAsync(connection, actorIds, skipAlreadyVerified: false, ct);
            if (movieIds.Length == 0)
                throw new ArgumentException("所选演员名下没有可按番号校正的未锁定标准库有番号影片。");

            string payload = JsonSerializer.Serialize(new ActorMovieRecalibrationPayload(actorIds, movieIds), JsonOptions);
            await using SqliteCommand create = connection.CreateCommand();
            create.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
                VALUES($type,'Pending','Pending',0,$total,0,$payload,$at,$at);
                SELECT last_insert_rowid();
                """;
            create.Parameters.AddWithValueSafe("$type", TaskTypeName);
            create.Parameters.AddWithValueSafe("$total", movieIds.Length);
            create.Parameters.AddWithValueSafe("$payload", payload);
            create.Parameters.AddWithValueSafe("$at", Now());
            long id = Convert.ToInt64(await create.ExecuteScalarAsync(ct));

            string summary = $"已提交按番号校正任务：涉及 {actorIds.Length} 位演员、共 {movieIds.Length} 部标准库有番号影片（仅核对未锁定演员名单，绝不动磁盘文件）。";
            await logs.WriteAsync(id, "Info", summary, ct);
            TaskQueueWakeup.Signal(TaskQueueWakeup.ActorMovieRecalibration);
            return new(id, "Pending", 0, movieIds.Length, summary, null, false);
        } finally {
            startGate.Release();
        }
    }

    public async Task<ActorMovieRecalibrationLatestStateDto> GetLatestAsync(CancellationToken ct = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        ActorMovieRecalibrationTaskSnapshotDto? active = await ReadActiveSnapshotAsync(connection, ct);

        string? activeResultJson = active is null
            ? null
            : await ScalarTextAsync(connection, "SELECT ResultJson FROM Tasks WHERE Id=$id AND TaskType=$type",
                ("$id", active.Id), ("$type", TaskTypeName));

        string? latestCompletedAt = null;
        string? latestResultJson = null;
        ActorMovieRecalibrationTaskSnapshotDto? latestFinished = null;
        await using (SqliteCommand cmd = connection.CreateCommand()) {
            cmd.CommandText = """
                SELECT Id, Status, COALESCE(CompletedItems,0), COALESCE(TotalItems,0),
                       COALESCE(ResultSummary,''), COALESCE(ErrorMessage,''),
                       COALESCE(CompletedAt,UpdatedAt), ResultJson
                  FROM Tasks
                 WHERE TaskType=$type
                   AND Status IN ('Completed','CompletedWithErrors','CompletedWithWarnings','Failed','Cancelled')
                 ORDER BY COALESCE(CompletedAt,UpdatedAt) DESC, Id DESC
                 LIMIT 1
                """;
            cmd.Parameters.AddWithValueSafe("$type", TaskTypeName);
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) {
                latestFinished = new(
                    r.GetInt64(0),
                    r.GetString(1),
                    r.GetInt32(2),
                    r.GetInt32(3),
                    string.IsNullOrWhiteSpace(r.GetString(4)) ? null : r.GetString(4),
                    string.IsNullOrWhiteSpace(r.GetString(5)) ? null : r.GetString(5));
                latestCompletedAt = r.IsDBNull(6) ? null : r.GetString(6);
                latestResultJson = r.IsDBNull(7) ? null : r.GetString(7);
            }
        }

        string? jsonToParse = !string.IsNullOrWhiteSpace(activeResultJson) ? activeResultJson : latestResultJson;
        ActorMovieRecalibrationResultDto? parsed = null;
        if (!string.IsNullOrWhiteSpace(jsonToParse)) {
            try { parsed = JsonSerializer.Deserialize<ActorMovieRecalibrationResultDto>(jsonToParse, JsonOptions); }
            catch (JsonException) { }
        }
        return new(active, latestCompletedAt, parsed, latestFinished);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Actor movie recalibration worker");
        try { await SqliteBusyRetry.ExecuteAsync(RecoverInterruptedAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Actor movie recalibration recovery skipped: {error}"); }

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.ActorMovieRecalibration);
                long? id = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (id is null) {
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.ActorMovieRecalibration, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
                    continue;
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[id.Value] = linked;
                try { await RunTaskAsync(id.Value, linked.Token); }
                catch (OperationCanceledException) { await MarkCancelledAsync(id.Value); }
                catch (Exception error) { await FailAsync(id.Value, error); }
                finally { cancellations.TryRemove(id.Value, out _); }
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { await errorBackoff.DelayAfterFailureAsync(error, stoppingToken); }
        }
    }

    private async Task RunTaskAsync(long taskId, CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        ActorMovieRecalibrationPayload payload = await ReadPayloadAsync(taskId, ct);
        HashSet<long> targetActorIds = payload.ActorIds.Where(id => id > 0).ToHashSet();
        List<(long MovieId, string Code, string Title)> movies = await ReadMovieDescriptorsAsync(payload.MovieIds, ct);

        int total = movies.Count;
        int checkedMovies = 0;
        int updatedMovies = 0;
        int unchangedMovies = 0;
        int skippedMovies = 0;
        int failedMovies = 0;
        var recentChanges = new List<ActorMovieRecalibrationChangeDto>();
        var stateGate = new object();

        await logs.WriteAsync(taskId, "Info", $"开始按番号核验 {total} 部标准库影片的演员关联（3 路并发，优先读取 Amane/MetaTube 缓存，不下载图片、不动磁盘文件）。", ct);

        MetadataProviderContext baseContext = await settingsService.ReadAllContextAsync(ct);
        MetadataProviderContext lookupContext = baseContext with {
            ForceRefresh = false,
            RequestedFields = ActorsOnlyFields,
            Amane = baseContext.Amane with { DownloadImages = false },
            MetaTube = baseContext.MetaTube with { DownloadImages = false },
            JavBus = baseContext.JavBus with { DownloadImages = false },
        };

        int parallelism = total > 1 ? 3 : 1;
        await Parallel.ForEachAsync(movies,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
            async (movie, itemCt) => {
                itemCt.ThrowIfCancellationRequested();
                if (await IsCancellationRequestedAsync(taskId, itemCt))
                    throw new OperationCanceledException(itemCt);

                (long movieId, string code, string title) = movie;
                try {
                    // Verify Actors field is still unlocked before making any network call.
                    if (await IsMovieActorsLockedAsync(movieId, itemCt)) {
                        Interlocked.Increment(ref skippedMovies);
                        int doneNow = Interlocked.Increment(ref checkedMovies);
                        await logs.EnqueueDetachedAsync(taskId, "Info", $"[跳过锁定] {code}: 该影片演员列表已手工锁定，未修改。", itemCt);
                        await ReportProgressSnapshotAsync(doneNow, code, itemCt);
                        return;
                    }

                    (ProviderMetadata? metadata, string? failReason) = await LookupMovieActorsAsync(code, lookupContext, itemCt);
                    if (metadata is null) {
                        if (failReason is not null) {
                            Interlocked.Increment(ref failedMovies);
                            await logs.EnqueueDetachedAsync(taskId, "Warning", $"[保留原状] {code}: 查询来源失败（{failReason}），未修改现有关联。", itemCt);
                        } else {
                            Interlocked.Increment(ref skippedMovies);
                            await logs.EnqueueDetachedAsync(taskId, "Info", $"[保留原状] {code}: 刮削来源未返回匹配的番号资料，未修改现有关联。", itemCt);
                        }
                        int doneNow = Interlocked.Increment(ref checkedMovies);
                        await ReportProgressSnapshotAsync(doneNow, code, itemCt);
                        return;
                    }

                    string[] validActors = metadata.Actors
                        .Select(a => a?.Trim() ?? string.Empty)
                        .Where(a => a.Length > 0
                            && !ActorNameSanitizer.IsDirtyUiActorName(a)
                            && !ActorNameSanitizer.IsAmateurPersonaName(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                    // Fail-closed invariant: NEVER wipe MovieActors when authoritative source returns 0 valid actors.
                    if (validActors.Length == 0) {
                        bool hasRealMovieRecord = !string.IsNullOrWhiteSpace(metadata.Title)
                            || !string.IsNullOrWhiteSpace(metadata.ReleaseDate)
                            || !string.IsNullOrWhiteSpace(metadata.Studio);
                        if (hasRealMovieRecord) {
                            await SqliteBusyRetry.ExecuteAsync(async token => {
                                await using SqliteConnection conn = await OpenAsync(SqliteOpenMode.ReadWrite, token);
                                await using SqliteTransaction tx = (SqliteTransaction)await conn.BeginTransactionAsync(token);
                                await RecordVerifiedAuditAsync(conn, tx, movieId, code, metadata.Provider, [], Now(), token);
                                await tx.CommitAsync(token);
                            }, itemCt, maxAttempts: 4);
                        }
                        Interlocked.Increment(ref skippedMovies);
                        int doneNow = Interlocked.Increment(ref checkedMovies);
                        string emptyMsg = hasRealMovieRecord
                            ? $"[保留原状] {code}: 来源 {metadata.Provider} 已核验该影片但未公布有效演员名单，已标记核验并保留现有关联。"
                            : $"[保留原状] {code}: 来源 {metadata.Provider} 未返回有效演员名单，未修改现有关联。";
                        await logs.EnqueueDetachedAsync(taskId, "Info", emptyMsg, itemCt);
                        await ReportProgressSnapshotAsync(doneNow, code, itemCt);
                        return;
                    }

                    var outcome = await SqliteBusyRetry.ExecuteAsync(
                        token => ReconcileMovieActorsTxAsync(movieId, code, title, validActors, metadata.Provider, targetActorIds, token),
                        itemCt,
                        maxAttempts: 4);

                    if (outcome.Locked) {
                        Interlocked.Increment(ref skippedMovies);
                        await logs.EnqueueDetachedAsync(taskId, "Info", $"[跳过锁定] {code}: 该影片演员列表已手工锁定，未修改。", itemCt);
                    } else if (outcome.Changed) {
                        Interlocked.Increment(ref updatedMovies);
                        lock (stateGate) {
                            if (recentChanges.Count < MaxRecentChanges)
                                recentChanges.Add(new(movieId, code, title, outcome.PreviousActors, outcome.UpdatedActors, metadata.Provider));
                        }
                        string beforeText = outcome.PreviousActors.Count > 0 ? string.Join("、", outcome.PreviousActors) : "（无）";
                        string afterText = string.Join("、", outcome.UpdatedActors);
                        await logs.EnqueueDetachedAsync(taskId, "Info", $"[已校正] {code}: {beforeText} → {afterText}（来源：{metadata.Provider}）", itemCt);
                    } else {
                        Interlocked.Increment(ref unchangedMovies);
                        await logs.EnqueueDetachedAsync(taskId, "Info", $"[核对一致] {code}: 演员与来源一致（{string.Join("、", outcome.UpdatedActors)}）。", itemCt);
                    }
                    int completedNow = Interlocked.Increment(ref checkedMovies);
                    await ReportProgressSnapshotAsync(completedNow, code, itemCt);
                } catch (OperationCanceledException) when (itemCt.IsCancellationRequested) {
                    throw;
                } catch (Exception error) {
                    Interlocked.Increment(ref failedMovies);
                    int completedNow = Interlocked.Increment(ref checkedMovies);
                    await logs.EnqueueDetachedAsync(taskId, "Warning", $"[保留原状] {code}: 核验异常（{error.Message}），未修改现有关联。", itemCt);
                    await ReportProgressSnapshotAsync(completedNow, code, itemCt);
                }
            });

        async Task ReportProgressSnapshotAsync(int doneNow, string currentCode, CancellationToken progressCt)
        {
            List<ActorMovieRecalibrationChangeDto> snapshotChanges;
            lock (stateGate) snapshotChanges = [.. recentChanges];
            int upd = Volatile.Read(ref updatedMovies);
            int unc = Volatile.Read(ref unchangedMovies);
            int skp = Volatile.Read(ref skippedMovies);
            int fld = Volatile.Read(ref failedMovies);
            await SqliteBusyRetry.ExecuteAsync(
                token => UpdateProgressAsync(taskId, doneNow, total, currentCode,
                    BuildProgressSummary(doneNow, total, upd, unc, skp, fld),
                    BuildResultDto(total, doneNow, upd, unc, skp, fld, sw.ElapsedMilliseconds, snapshotChanges),
                    token),
                progressCt,
                maxAttempts: 3);
        }

        if (updatedMovies > 0) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }

        ActorMovieRecalibrationResultDto finalResult = BuildResultDto(
            total, checkedMovies, updatedMovies, unchangedMovies, skippedMovies, failedMovies, sw.ElapsedMilliseconds, recentChanges);
        string finalSummary = $"已核验 {checkedMovies} 部标准库影片：校正错绑 {updatedMovies} 部，核对一致 {unchangedMovies} 部，保留原状/跳过 {skippedMovies + failedMovies} 部（绝未改动任何影片文件）。";
        string finalStatus = failedMovies > 0 ? "CompletedWithErrors" : "Completed";

        await using SqliteConnection doneConn = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
        await ExecuteAsync(doneConn, """
            UPDATE Tasks
               SET Status=$status, Stage='Completed', Progress=100,
                   CompletedItems=$completed, TotalItems=$total,
                   ResultJson=$result, ResultSummary=$summary, ErrorMessage=NULL,
                   CompletedAt=$at, UpdatedAt=$at
             WHERE Id=$id AND Status IN ('Preparing','Running')
            """,
            ("$status", finalStatus),
            ("$completed", checkedMovies),
            ("$total", total),
            ("$result", JsonSerializer.Serialize(finalResult, JsonOptions)),
            ("$summary", finalSummary),
            ("$at", Now()),
            ("$id", taskId));
        await logs.WriteAsync(taskId, "Info", finalSummary, ct);
    }

    private async Task<(ProviderMetadata? Metadata, string? FailReason)> LookupMovieActorsAsync(
        string code,
        MetadataProviderContext context,
        CancellationToken ct)
    {
        IReadOnlyList<MetadataSearchResult> results;
        try {
            results = await provider.SearchAsync(code, context, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            return (null, ex.Message);
        }
        if (results.Count == 0)
            return (null, null);

        string? lastError = null;
        foreach (MetadataSearchResult candidateResult in results.Take(3)) {
            ct.ThrowIfCancellationRequested();
            try {
                ProviderMetadata? metadata = await provider.GetMetadataAsync(candidateResult, context, ct);
                if (metadata is null) continue;
                bool codeMatches = movieNumberExtractor?.AreEquivalent(code, metadata.Code, metadata.ExternalId)
                    ?? ComparableCode(metadata.Code).Equals(ComparableCode(code), StringComparison.OrdinalIgnoreCase);
                if (!codeMatches) continue;
                return (metadata, null);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                lastError = ex.Message;
            }
        }
        return (null, lastError);
    }

    private async Task<(bool Changed, bool Locked, IReadOnlyList<string> PreviousActors, IReadOnlyList<string> UpdatedActors)>
        ReconcileMovieActorsTxAsync(
            long movieId,
            string code,
            string title,
            IReadOnlyList<string> validActors,
            string sourceProvider,
            HashSet<long> targetActorIds,
            CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        HashSet<string> manualLocks = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, tx, movieId, ct);
        if (MovieManualEditLocks.IsLocked(manualLocks, "Actors")) {
            await tx.CommitAsync(ct);
            return (false, true, [], []);
        }

        var existing = new List<(long Id, string Name)>();
        await using (SqliteCommand readCmd = connection.CreateCommand()) {
            readCmd.Transaction = tx;
            readCmd.CommandText = """
                SELECT ma.ActorId, COALESCE(a.Name,'')
                  FROM MovieActors ma
                  LEFT JOIN Actors a ON a.Id = ma.ActorId
                 WHERE ma.MovieId = $movie
                 ORDER BY ma.SortOrder, ma.ActorId
                """;
            readCmd.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader r = await readCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                existing.Add((r.GetInt64(0), r.GetString(1)));
        }

        string[] previousNames = existing.Select(x => x.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        string now = Now();

        // Anti-downgrade guard: NEVER replace a real full-name commercial actress (e.g. 美咲かんな)
        // with low-quality amateur/short-kana placeholders (e.g. かんなさん / あい / ほのか).
        bool existingHasFullName = existing.Any(e =>
            !string.IsNullOrWhiteSpace(e.Name)
            && !ActorNameSanitizer.IsDirtyUiActorName(e.Name)
            && ActorCatalogService.IsSafeFullActorNameForGlobalAlias(e.Name, ActorCatalogService.CanonicalKey(e.Name)));
        bool providerAllLowQuality = validActors.All(IsLowQualityReplacementName);
        if (existingHasFullName && providerAllLowQuality) {
            await RecordVerifiedAuditAsync(connection, tx, movieId, code, sourceProvider, previousNames, now, ct);
            await tx.CommitAsync(ct);
            return (false, false, previousNames, previousNames);
        }

        var existingIdSet = existing.Select(x => x.Id).Where(id => id > 0).ToHashSet();
        var resolved = new List<(long Id, string Name)>();
        var resolvedIdSet = new HashSet<long>();

        foreach (string actorName in validActors) {
            long resolvedId = await ActorCatalogService.ResolveExistingActorForSyncAsync(
                connection, tx, actorName, existingIdSet, ct);
            string resolvedDisplayName = actorName;
            if (resolvedId <= 0) {
                string normalized = NormalizeActorName(actorName);
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO Actors(Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt)
                    VALUES($name,$normalized,$source,$at,$at);
                    SELECT last_insert_rowid();
                    """;
                insert.Parameters.AddWithValueSafe("$name", actorName);
                insert.Parameters.AddWithValueSafe("$normalized", normalized);
                insert.Parameters.AddWithValueSafe("$source", sourceProvider);
                insert.Parameters.AddWithValueSafe("$at", now);
                resolvedId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct));
            } else {
                await using SqliteCommand nameCmd = connection.CreateCommand();
                nameCmd.Transaction = tx;
                nameCmd.CommandText = "SELECT Name FROM Actors WHERE Id=$id";
                nameCmd.Parameters.AddWithValueSafe("$id", resolvedId);
                string? storedName = (await nameCmd.ExecuteScalarAsync(ct))?.ToString();
                if (!string.IsNullOrWhiteSpace(storedName))
                    resolvedDisplayName = storedName;
            }
            if (resolvedIdSet.Add(resolvedId))
                resolved.Add((resolvedId, resolvedDisplayName));
        }

        // Omnibus / multi-actress compilation safety (>=5 existing actors, e.g. BMW-250, MKCK-318, OFJE-*):
        // Scraper sources often return incomplete casts on large compilations (omitting retired actresses).
        // Perform surgical reconciliation instead of full replacement: ONLY drop suspect target actors
        // (absent from provider cast), dirty UI strings, or truncated name prefixes; preserve all innocent
        // existing actresses and append any missing authoritative actors.
        List<(long Id, string Name)> finalList;
        HashSet<long> finalIdSet;
        if (existing.Count >= OmnibusSurgicalThreshold) {
            finalList = new List<(long Id, string Name)>();
            finalIdSet = new HashSet<long>();
            foreach ((long id, string name) in existing) {
                if (id <= 0) continue;
                bool isDirty = ActorNameSanitizer.IsDirtyUiActorName(name);
                bool isSuspectMissing = targetActorIds.Contains(id) && !resolvedIdSet.Contains(id);
                bool isTruncatedPrefix = !resolvedIdSet.Contains(id) && IsTruncatedPrefixOfAny(name, resolved);
                if (isDirty || isSuspectMissing || isTruncatedPrefix)
                    continue;
                if (finalIdSet.Add(id))
                    finalList.Add((id, name));
            }
            foreach ((long id, string name) in resolved) {
                if (finalIdSet.Add(id))
                    finalList.Add((id, name));
            }
        } else {
            finalList = resolved;
            finalIdSet = resolvedIdSet;
        }

        string[] updatedNames = finalList.Select(x => x.Name).ToArray();

        if (finalIdSet.Count == 0 || existingIdSet.SetEquals(finalIdSet)) {
            await RecordVerifiedAuditAsync(connection, tx, movieId, code, sourceProvider, updatedNames, now, ct);
            await tx.CommitAsync(ct);
            return (false, false, previousNames, updatedNames);
        }

        await using (SqliteCommand del = connection.CreateCommand()) {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM MovieActors WHERE MovieId=$movie";
            del.Parameters.AddWithValueSafe("$movie", movieId);
            await del.ExecuteNonQueryAsync(ct);
        }

        int sortOrder = 0;
        foreach ((long actorId, _) in finalList) {
            await using SqliteCommand ins = connection.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES($movie,$actor,'',$order)";
            ins.Parameters.AddWithValueSafe("$movie", movieId);
            ins.Parameters.AddWithValueSafe("$actor", actorId);
            ins.Parameters.AddWithValueSafe("$order", sortOrder++);
            await ins.ExecuteNonQueryAsync(ct);
        }

        if (await SqlitePriority.TableExistsAsync(connection, "OperationAudit", ct, tx)) {
            await using SqliteCommand audit = connection.CreateCommand();
            audit.Transaction = tx;
            audit.CommandText = """
                INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt)
                VALUES('ActorMovieRecalibration','Movie',$id,$before,$after,$at)
                """;
            audit.Parameters.AddWithValueSafe("$id", movieId);
            audit.Parameters.AddWithValueSafe("$before", JsonSerializer.Serialize(new { Code = code, Title = title, Actors = previousNames }));
            audit.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(new { Code = code, Provider = sourceProvider, Actors = updatedNames }));
            audit.Parameters.AddWithValueSafe("$at", now);
            await audit.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return (true, false, previousNames, updatedNames);
    }

    private static bool IsLowQualityReplacementName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return true;
        string canon = ActorCatalogService.CanonicalKey(trimmed);
        return ActorNameSanitizer.IsUltraShortGenericName(trimmed, canon)
            || ActorNameSanitizer.IsShortPureKanaName(trimmed, canon)
            || trimmed.EndsWith("さん", StringComparison.Ordinal)
            || trimmed.EndsWith("ちゃん", StringComparison.Ordinal);
    }

    private static bool IsTruncatedPrefixOfAny(string existingName, IReadOnlyList<(long Id, string Name)> resolved)
    {
        string canon = ActorCatalogService.CanonicalKey(existingName);
        if (canon.Length < 4) return false;
        foreach ((_, string rName) in resolved) {
            string rCanon = ActorCatalogService.CanonicalKey(rName);
            if (rCanon.Length > canon.Length && rCanon.StartsWith(canon, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static async Task RecordVerifiedAuditAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        long movieId,
        string code,
        string sourceProvider,
        IReadOnlyList<string> actors,
        string now,
        CancellationToken ct)
    {
        if (!await SqlitePriority.TableExistsAsync(connection, "OperationAudit", ct, tx))
            return;
        await using SqliteCommand existsCmd = connection.CreateCommand();
        existsCmd.Transaction = tx;
        existsCmd.CommandText = """
            SELECT 1 FROM OperationAudit
             WHERE EntityType='Movie' AND EntityId=$id
               AND OperationType IN ('ActorMovieRecalibration','ActorMovieRecalibrationVerified')
             LIMIT 1
            """;
        existsCmd.Parameters.AddWithValueSafe("$id", movieId);
        if (await existsCmd.ExecuteScalarAsync(ct) is not null)
            return;

        await using SqliteCommand audit = connection.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = """
            INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt)
            VALUES($type,'Movie',$id,NULL,$after,$at)
            """;
        audit.Parameters.AddWithValueSafe("$type", VerifiedAuditTypeName);
        audit.Parameters.AddWithValueSafe("$id", movieId);
        audit.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(new { Code = code, Provider = sourceProvider, Actors = actors }));
        audit.Parameters.AddWithValueSafe("$at", now);
        await audit.ExecuteNonQueryAsync(ct);
    }

    private static async Task<HashSet<long>> LoadVerifiedMovieIdsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        if (!await SqlitePriority.TableExistsAsync(connection, "OperationAudit", ct))
            return ids;
        try {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT DISTINCT EntityId
                  FROM OperationAudit
                 WHERE EntityType='Movie'
                   AND OperationType IN ('ActorMovieRecalibration','ActorMovieRecalibrationVerified')
                   AND EntityId > 0
                """;
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                ids.Add(r.GetInt64(0));
        } catch { }
        return ids;
    }

    private async Task<long[]> CollectTargetMovieIdsAsync(SqliteConnection connection, long[] actorIds, bool skipAlreadyVerified, CancellationToken ct)
    {
        bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsFolder", ct);
        bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", ct);
        bool hasLibType = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "LibraryType", ct);
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(connection, "MovieManualEdits", ct);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        string unlockedClause = hasManualEdits
            ? "AND NOT EXISTS(SELECT 1 FROM MovieManualEdits me WHERE me.MovieId=m.Id AND me.FieldName='Actors')"
            : "";
        HashSet<long> verifiedMovieIds = skipAlreadyVerified
            ? await LoadVerifiedMovieIdsAsync(connection, ct)
            : [];

        var movieIds = new List<long>();
        var seen = new HashSet<long>();
        foreach (long[] chunk in actorIds.Chunk(400)) {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT DISTINCT m.Id
                  FROM MovieActors ma
                  JOIN Movies m ON m.Id = ma.MovieId
                  JOIN MediaFiles mf ON mf.MovieId = m.Id AND mf.IsPrimary = 1 AND mf.MediaType = 'Video' AND COALESCE(mf.ExistsState,'') <> 'Missing'
                  JOIN Libraries l ON l.Id = mf.LibraryId AND COALESCE(l.IsEnabled,1) = 1
                 WHERE ma.ActorId IN (SELECT value FROM json_each($ids))
                   AND {libTypeExpr} = 'Standard'
                   AND COALESCE(trim(m.Code),'') <> ''
                   AND UPPER(trim(m.Code)) NOT LIKE 'FC2%'
                   {unlockedClause}
                 ORDER BY m.Id DESC
                """;
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(chunk));
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) {
                long movieId = r.GetInt64(0);
                if (skipAlreadyVerified && verifiedMovieIds.Contains(movieId))
                    continue;
                if (seen.Add(movieId)) movieIds.Add(movieId);
            }
        }
        return movieIds.ToArray();
    }

    private async Task<List<(long MovieId, string Code, string Title)>> ReadMovieDescriptorsAsync(IReadOnlyList<long> movieIds, CancellationToken ct)
    {
        var result = new List<(long MovieId, string Code, string Title)>();
        if (movieIds.Count == 0) return result;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        foreach (long[] chunk in movieIds.Chunk(400)) {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT Id, trim(COALESCE(Code,'')), COALESCE(Title,'')
                  FROM Movies
                 WHERE Id IN (SELECT value FROM json_each($ids))
                   AND trim(COALESCE(Code,'')) <> ''
                 ORDER BY Id DESC
                """;
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(chunk));
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        return result;
    }

    private async Task<bool> IsMovieActorsLockedAsync(long movieId, CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        HashSet<string> locks = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, null, movieId, ct);
        return MovieManualEditLocks.IsLocked(locks, "Actors");
    }

    private async Task<ActorMovieRecalibrationTaskSnapshotDto?> ReadActiveSnapshotAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Status, COALESCE(CompletedItems,0), COALESCE(TotalItems,0), COALESCE(ResultSummary,''), COALESCE(ErrorMessage,'')
              FROM Tasks
             WHERE TaskType=$type
               AND Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','Failed','Cancelled')
             ORDER BY Id DESC
             LIMIT 1
            """;
        cmd.Parameters.AddWithValueSafe("$type", TaskTypeName);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new(
            r.GetInt64(0),
            r.GetString(1),
            r.GetInt32(2),
            r.GetInt32(3),
            string.IsNullOrWhiteSpace(r.GetString(4)) ? null : r.GetString(4),
            string.IsNullOrWhiteSpace(r.GetString(5)) ? null : r.GetString(5));
    }

    private async Task<long?> ClaimAsync(CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
        long id = await ScalarLongAsync(connection,
            "SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType=$type AND Status IN ('Pending','Retrying')",
            ("$type", TaskTypeName));
        if (id == 0) return null;
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Preparing',Stage='Preparing',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id AND Status IN ('Pending','Retrying')",
            ("$at", Now()), ("$id", id));
        return id;
    }

    private async Task<ActorMovieRecalibrationPayload> ReadPayloadAsync(long id, CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        string? json = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id", ("$id", id));
        try {
            return JsonSerializer.Deserialize<ActorMovieRecalibrationPayload>(json ?? "{}", JsonOptions)
                ?? new([], []);
        } catch (JsonException) {
            return new([], []);
        }
    }

    private async Task<bool> IsCancellationRequestedAsync(long id, CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", id));
        if (string.Equals(status, "Cancelled", StringComparison.OrdinalIgnoreCase)) return true;
        long flag = await ScalarLongAsync(connection, "SELECT COALESCE(CancellationRequested,0) FROM Tasks WHERE Id=$id", ("$id", id));
        return flag != 0;
    }

    private async Task UpdateProgressAsync(
        long id,
        int completed,
        int total,
        string? currentCode,
        string summary,
        ActorMovieRecalibrationResultDto snapshot,
        CancellationToken ct)
    {
        double progress = total == 0 ? 100 : Math.Round(completed * 100d / total, 2);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
        await ExecuteAsync(connection, """
            UPDATE Tasks
               SET Status='Running', Stage='Running', Progress=$progress,
                   TotalItems=$total, CompletedItems=$completed, Provider=$provider,
                   ResultSummary=$summary, ResultJson=$result, UpdatedAt=$at
             WHERE Id=$id AND Status IN ('Preparing','Running')
            """,
            ("$progress", progress),
            ("$total", total),
            ("$completed", completed),
            ("$provider", currentCode),
            ("$summary", summary),
            ("$result", JsonSerializer.Serialize(snapshot, JsonOptions)),
            ("$at", Now()),
            ("$id", id));
    }

    private async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, ct);
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',ErrorMessage='上次按番号校正任务因服务重启中断，已安全停止；请重新发起。',CompletedAt=$at,UpdatedAt=$at WHERE TaskType=$type AND Status IN ('Preparing','Running')",
            ("$at", Now()), ("$type", TaskTypeName));
    }

    private async Task MarkCancelledAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
            ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Warning", "按番号校正演员关联任务已取消。");
    }

    private async Task FailAsync(long id, Exception error)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection,
            "UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",
            ("$error", error.Message), ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Error", error.Message);
    }

    private static ActorMovieRecalibrationStartResultDto ToStartResult(ActorMovieRecalibrationTaskSnapshotDto snap, bool alreadyRunning) =>
        new(snap.Id, snap.Status, snap.ProgressCurrent, snap.ProgressTotal, snap.Summary, snap.ErrorMessage, alreadyRunning);

    private static ActorMovieRecalibrationResultDto BuildResultDto(
        int total, int checkedMovies, int updated, int unchanged, int skipped, int failed, long elapsedMs,
        List<ActorMovieRecalibrationChangeDto> recentChanges) =>
        new(total, checkedMovies, updated, unchanged, skipped, failed, elapsedMs, recentChanges.ToArray());

    private static string BuildProgressSummary(int checkedMovies, int total, int updated, int unchanged, int skipped, int failed) =>
        $"正在核验 {checkedMovies}/{total} 部：已校正 {updated} 部，一致 {unchanged} 部，跳过/保留 {skipped + failed} 部";

    private static string ComparableCode(string? value) =>
        new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static string NormalizeActorName(string value) =>
        string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken ct = default)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(ct);
        await SqlitePriority.ConfigureConnectionAsync(connection, mode, ct);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters) cmd.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters) cmd.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters) cmd.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }
}
