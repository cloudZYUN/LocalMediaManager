using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LocalMediaManager.Bridge;

/// <summary>Adapter for the Amane API client. It only returns metadata; LMM's existing importers persist it.</summary>
public sealed class AmaneProvider(
    IHttpClientFactory? clients = null,
    AdaptiveMetadataConcurrency? adaptiveConcurrency = null,
    Func<TimeSpan, CancellationToken, Task>? deepDelayAsync = null) : IMetadataProvider
{
    // The user-configured Amane timeout (15–180 s) is authoritative. The old
    // 28 s silent ceiling cut off legitimately slow external NAS queues.
    internal const int MaximumSyncWaitSeconds = 180;
    internal const int DeepRetryMaxSyncWaitSeconds = 180;
    internal const int DeepRetryMaxConcurrency = 2;
    private const int DeepRetryMinimumSyncWaitSeconds = 65;
    private readonly AdaptiveLaneGate deepRetryGate = new(DeepRetryMaxConcurrency);
    private readonly AdaptiveLaneGate standaloneAmaneGate = new(3);
    private readonly SemaphoreSlim deepPacingGate = new(1, 1);
    private long lastDeepDispatchTimestamp;
    private int consecutiveAntiBotHits;

    public string Name => "Amane";

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!settings.Amane.Enabled) return [];
        string normalized = AmaneApiClient.NormalizeNumber(code);
        await LogAsync(settings, $"已按本地番号 {normalized} 建立 Amane 任务入口候选；该候选不是 Amane 远端搜索命中。", cancellationToken);
        return [new(Name, normalized, normalized, normalized)];
    }

    public async Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        if (!settings.DeepRetry)
            return await GetMetadataWithAdaptiveAsync(result, settings, cancellationToken);
        int userMax = settings.Amane.MaxConcurrent <= 0 ? DeepRetryMaxConcurrency : Math.Clamp(settings.Amane.MaxConcurrent, 1, 12);
        deepRetryGate.SetCapacity(Math.Min(DeepRetryMaxConcurrency, userMax));
        Stopwatch waitWatch = Stopwatch.StartNew();
        using IDisposable deepLease = await deepRetryGate.EnterAsync(cancellationToken);
        await ApplyDeepPacingAndBackoffAsync(settings, cancellationToken);
        waitWatch.Stop();
        if (waitWatch.Elapsed > TimeSpan.Zero)
            settings.RecordQueueWait?.Invoke(waitWatch.Elapsed);
        return await GetMetadataWithAdaptiveAsync(result, settings, cancellationToken);
    }

    private async Task ApplyDeepPacingAndBackoffAsync(MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        await deepPacingGate.WaitAsync(cancellationToken);
        try {
            long prevTimestamp = Volatile.Read(ref lastDeepDispatchTimestamp);
            int hits = Volatile.Read(ref consecutiveAntiBotHits);
            TimeSpan delay = TimeSpan.Zero;
            if (hits > 0) {
                int backoffSeconds = Math.Min(15, 1 << Math.Min(hits, 4));
                delay = TimeSpan.FromSeconds(backoffSeconds);
            } else if (prevTimestamp != 0) {
                TimeSpan sinceLast = Stopwatch.GetElapsedTime(prevTimestamp);
                int jitterMs = Random.Shared.Next(800, 1801);
                TimeSpan target = TimeSpan.FromMilliseconds(jitterMs);
                if (sinceLast < target)
                    delay = target - sinceLast;
            }
            if (delay > TimeSpan.Zero) {
                if (hits > 0)
                    await LogAsync(settings, $"检测到连续限流/Cloudflare 拦截（{hits} 次），深度同步自动退避 {delay.TotalSeconds:0.0}s。", cancellationToken);
                Func<TimeSpan, CancellationToken, Task> delayFn = deepDelayAsync ?? Task.Delay;
                await delayFn(delay, cancellationToken);
            }
            Volatile.Write(ref lastDeepDispatchTimestamp, Stopwatch.GetTimestamp());
        } finally {
            deepPacingGate.Release();
        }
    }

    private async Task<ProviderMetadata?> GetMetadataWithAdaptiveAsync(MetadataSearchResult result, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        int maxConcurrent = settings.Amane.MaxConcurrent <= 0 ? 3 : Math.Clamp(settings.Amane.MaxConcurrent, 1, 12);
        if (adaptiveConcurrency is null) {
            standaloneAmaneGate.SetCapacity(maxConcurrent);
            Stopwatch waitWatch = Stopwatch.StartNew();
            using IDisposable standaloneLease = await standaloneAmaneGate.EnterAsync(cancellationToken);
            waitWatch.Stop();
            if (waitWatch.Elapsed > TimeSpan.Zero)
                settings.RecordQueueWait?.Invoke(waitWatch.Elapsed);
            return await GetMetadataCoreAsync(result, settings, cancellationToken);
        }
        adaptiveConcurrency.SetMaxCapacity(MetadataConcurrencyLane.AmanePolling, maxConcurrent);
        Stopwatch adaptiveWaitWatch = Stopwatch.StartNew();
        using IDisposable lease = await adaptiveConcurrency.EnterAsync(MetadataConcurrencyLane.AmanePolling, cancellationToken);
        adaptiveWaitWatch.Stop();
        if (adaptiveWaitWatch.Elapsed > TimeSpan.Zero)
            settings.RecordQueueWait?.Invoke(adaptiveWaitWatch.Elapsed);
        try
        {
            ProviderMetadata? metadata = await GetMetadataCoreAsync(result, settings, cancellationToken);
            adaptiveConcurrency.ReportSuccess(MetadataConcurrencyLane.AmanePolling);
            return metadata;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            adaptiveConcurrency.ReportFailure(MetadataConcurrencyLane.AmanePolling);
            throw;
        }
    }

    private async Task<ProviderMetadata?> GetMetadataCoreAsync(MetadataSearchResult result, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        if (!settings.Amane.Enabled) return null;

        int configured = Math.Clamp(settings.Amane.TimeoutSeconds, 1, MaximumSyncWaitSeconds);
        int budgetSeconds = settings.DeepRetry
            ? Math.Clamp(Math.Max(configured, DeepRetryMinimumSyncWaitSeconds), 1, DeepRetryMaxSyncWaitSeconds)
            : configured;
        TimeSpan budget = TimeSpan.FromSeconds(budgetSeconds);
        using HttpClient client = CreateClient(settings);
        client.Timeout = budget;
        AmaneApiClient api = new(client, settings.Amane.BaseUrl, settings.Amane.ApiToken);
        Stopwatch total = Stopwatch.StartNew();

        string primaryNumber = AmaneApiClient.NormalizeNumber(result.Code);
        IReadOnlyList<string> candidates = MovieNumberFallback.QueryCandidatesWithOfficialSuffix(primaryNumber);
        bool cacheBypassAttempted = false;
        for (int index = 0; index < candidates.Count; index++) {
            string queryNumber = candidates[index];
            ProviderMetadata? mapped = await TryFetchSingleNumberAsync(api, queryNumber, budget, budgetSeconds, total, settings, cancellationToken);
            if (mapped is not null) {
                if (!cacheBypassAttempted && mapped.CacheHit && !settings.ForceRefresh
                    && settings.AllowIncompleteCacheBypass
                    && MetadataCompletenessPolicy.HasCompletableGap(mapped, settings.CurrentMoviePath)) {
                    cacheBypassAttempted = true;
                    await LogAsync(settings, "Amane 缓存结果缺少可补全字段，按用户重试/补全请求强制穿透缓存一次。", cancellationToken);
                    try {
                        ProviderMetadata? forced = await TryFetchSingleNumberAsync(api, queryNumber, budget, budgetSeconds, total,
                            settings with { ForceRefresh = true, AllowIncompleteCacheBypass = false }, cancellationToken);
                        if (forced is not null) return forced;
                    } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                        await LogAsync(settings, $"Amane 缓存穿透失败，保留已命中缓存：{DescribeError(error, settings.Amane.ApiToken)}。", cancellationToken);
                    }
                }
                return mapped;
            }
            if (index + 1 < candidates.Count && budget - total.Elapsed > TimeSpan.FromMilliseconds(250)) {
                await LogAsync(settings, $"Amane 按番号 {queryNumber} 未命中，尝试回退番号：{candidates[index + 1]}。", cancellationToken);
                continue;
            }
            break;
        }
        return null;
    }

    private async Task<ProviderMetadata?> TryFetchSingleNumberAsync(AmaneApiClient api, string queryNumber, TimeSpan budget,
        int budgetSeconds, Stopwatch total, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        AmaneTask task;
        long? pendingTaskId = settings.ReadAmaneRemoteTaskId is null
            ? null
            : await settings.ReadAmaneRemoteTaskId(queryNumber, cancellationToken);
        if (pendingTaskId is > 0) {
            Stopwatch resume = Stopwatch.StartNew();
            try {
                task = await api.ReadTaskAsync(pendingTaskId.Value, queryNumber, cancellationToken);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) {
                if (settings.ClearAmaneRemoteTaskId is not null)
                    await settings.ClearAmaneRemoteTaskId(cancellationToken);
                await LogDebugAsync(settings, $"Previously saved Amane TaskId={pendingTaskId.Value} returned HTTP 404; cleared.", cancellationToken);
                await LogAsync(settings, "先前的 Amane 同步进度已失效，已清理记录，后续重试将重新提交。", cancellationToken);
                throw;
            }
            catch (InvalidOperationException) {
                if (settings.ClearAmaneRemoteTaskId is not null)
                    await settings.ClearAmaneRemoteTaskId(CancellationToken.None);
                throw;
            }
            resume.Stop();
            await LogDebugAsync(settings,
                $"Resume Amane task: TaskId={task.Id}; status={task.Status}; elapsed={resume.ElapsedMilliseconds}ms.",
                cancellationToken);
            await LogAsync(settings,
                $"已续接先前的 Amane 同步任务（当前状态：{LocalizeRemoteStatus(task.Status)}），无需重复提交。",
                cancellationToken);
        }
        else {
            Stopwatch submit = Stopwatch.StartNew();
            TimeSpan submitBudget = budget - total.Elapsed;
            if (submitBudget <= TimeSpan.Zero) submitBudget = TimeSpan.FromMilliseconds(1);
            using CancellationTokenSource submitDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            submitDeadline.CancelAfter(submitBudget);
            try {
                await LogAsync(settings, $"正在向 Amane 提交同步请求（番号：{queryNumber}，等待上限：{budgetSeconds} 秒，{(settings.ForceRefresh ? "强制刷新" : "优先复用缓存")}）。", cancellationToken);
                task = await api.SubmitScrapeAsync(queryNumber, settings.ForceRefresh, submitDeadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                submit.Stop(); total.Stop();
                await LogDebugAsync(settings, $"Amane submit timeout: elapsed={submit.ElapsedMilliseconds}ms; code={queryNumber}.", CancellationToken.None);
                await LogAsync(settings, $"向 Amane 提交同步请求超时（已等待 {budgetSeconds} 秒），未自动重复提交。", CancellationToken.None);
                throw new TimeoutException($"Amane 提交同步请求超时（{budgetSeconds} 秒），请检查 Amane 容器状态与代理后重试。", new OperationCanceledException());
            }
            catch (Exception error) when (error is not OperationCanceledException) {
                submit.Stop(); total.Stop();
                await LogDebugAsync(settings, $"Amane submit failed: elapsed={submit.ElapsedMilliseconds}ms; {DescribeError(error, settings.Amane.ApiToken)}.", CancellationToken.None);
                await LogAsync(settings, $"向 Amane 提交同步请求失败：{DescribeError(error, settings.Amane.ApiToken)}。", CancellationToken.None);
                throw;
            }
            submit.Stop();
            if (settings.SaveAmaneRemoteTaskId is not null)
                await settings.SaveAmaneRemoteTaskId(queryNumber, task.Id, cancellationToken);
            await LogDebugAsync(settings,
                $"Amane task accepted: TaskId={task.Id}; status={task.Status}; submitElapsed={submit.ElapsedMilliseconds}ms.",
                cancellationToken);
        }

        TimeSpan remaining = budget - total.Elapsed;
        if (remaining <= TimeSpan.Zero) {
            total.Stop();
            bool isQueuedZombie = IsQueuedRemoteStatus(task.Status);
            if (isQueuedZombie)
                await TryCancelQueuedTaskAsync(api, task.Id, settings);
            await LogDebugAsync(settings,
                $"Amane wait timeout before poll: TaskId={task.Id}; status={task.Status}; elapsed={total.ElapsedMilliseconds}ms; budget={budgetSeconds}s; cancelled={isQueuedZombie}.",
                CancellationToken.None);
            string userMsg = isQueuedZombie
                ? $"Amane 远端排队超时（超过 {budgetSeconds} 秒），已自动取消排队占位释放队列，稍后可重试。"
                : $"Amane 远端抓取等待超时（超过 {budgetSeconds} 秒），已保留远端进度避免重复提交。";
            await LogAsync(settings, userMsg, CancellationToken.None);
            throw new TimeoutException(userMsg);
        }

        AmaneResult completed;
        try {
            completed = await api.WaitAsync(task, remaining, TimeSpan.FromMilliseconds(400), cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException) {
            total.Stop();
            if ((error is InvalidOperationException || error is HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                && settings.ClearAmaneRemoteTaskId is not null) {
                await settings.ClearAmaneRemoteTaskId(CancellationToken.None);
            }
            await LogDebugAsync(settings,
                $"Amane poll/detail failed: TaskId={task.Id}; status={task.Status}; elapsed={total.ElapsedMilliseconds}ms; {DescribeError(error, settings.Amane.ApiToken)}.",
                CancellationToken.None);
            await LogAsync(settings,
                $"读取 Amane 同步结果失败：{DescribeError(error, settings.Amane.ApiToken)}。",
                CancellationToken.None);
            throw new InvalidOperationException($"读取 Amane 同步结果失败：{DescribeError(error, settings.Amane.ApiToken)}。", error);
        }

        if ((completed.Status is "done" or "no_result" or "failed" || completed.LastKnownTaskStatus is "done" or "failed")
            && settings.ClearAmaneRemoteTaskId is not null)
            await settings.ClearAmaneRemoteTaskId(cancellationToken);

        long? metadataId = ReadLong(completed.Evidence, "metadata_id");
        string outcomeSummary = SummarizeOutcomes(completed.Evidence);
        int fieldCount = completed.Metadata is JsonElement resolved ? CountUsefulFields(resolved) : 0;
        string remoteQueue = ElapsedBetween(completed.RemoteCreatedAt, completed.RemoteStartedAt);
        string remoteExecution = ElapsedBetween(completed.RemoteStartedAt, completed.RemoteFinishedAt);
        await LogDebugAsync(settings,
            $"Amane done: TaskId={completed.TaskId}; status={completed.Status}; lastStatus={completed.LastKnownTaskStatus ?? "unknown"}; totalMs={total.ElapsedMilliseconds}; queue={remoteQueue}; exec={remoteExecution}; pollMs={completed.ElapsedMilliseconds}; metaMs={completed.MetadataReadMilliseconds}; metadata_id={(metadataId?.ToString() ?? "none")}; fields={fieldCount}; outcomes={outcomeSummary}.",
            cancellationToken);

        if (settings.DeepRetry) {
            if (HasAntiBotOutcome(completed.Evidence))
                Interlocked.Increment(ref consecutiveAntiBotHits);
            else if (completed.Status == "done")
                Interlocked.Exchange(ref consecutiveAntiBotHits, 0);
        }

        if (completed.Status is "no_result" or "failed") {
            await LogAsync(settings,
                completed.Status == "no_result"
                    ? $"Amane 未查到该番号的有效资料（耗时 {total.Elapsed.TotalSeconds:0.0} 秒）。"
                    : $"Amane 刮削未返回有效资料（耗时 {total.Elapsed.TotalSeconds:0.0} 秒）。",
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(completed.Error))
                await LogDebugAsync(settings, $"Amane terminal error: TaskId={completed.TaskId}; {Sanitize(completed.Error, settings.Amane.ApiToken)}.", cancellationToken);
            string? diagnosticHint = BuildOutcomeDiagnosticHint(queryNumber, completed.Evidence, settings.Amane);
            if (!string.IsNullOrWhiteSpace(diagnosticHint)) {
                settings.RecordDiagnosticHint?.Invoke(diagnosticHint);
                await LogAsync(settings, $"排查建议：{diagnosticHint}", cancellationToken);
            }
            return null;
        }
        if (completed.Status == "timed_out") {
            bool isQueuedZombie = IsQueuedRemoteStatus(completed.LastKnownTaskStatus);
            if (isQueuedZombie)
                await TryCancelQueuedTaskAsync(api, completed.TaskId, settings);
            await LogDebugAsync(settings,
                $"Amane wait timeout: TaskId={completed.TaskId}; stage={completed.TimedOutStage ?? "unknown"}; lastStatus={completed.LastKnownTaskStatus ?? "unknown"}; cancelled={isQueuedZombie}; outcomes={outcomeSummary}.",
                CancellationToken.None);
            string timeoutMsg = isQueuedZombie
                ? $"Amane 远端排队等待超时（超过 {budgetSeconds} 秒），已自动取消排队占位释放队列，稍后可重试。"
                : $"Amane 远端抓取等待超时（超过 {budgetSeconds} 秒），任务仍在处理中，已保留进度避免重复提交。";
            await LogAsync(settings, timeoutMsg, CancellationToken.None);
            throw new TimeoutException(timeoutMsg);
        }
        if (completed.Metadata is not JsonElement metadata) {
            await LogDebugAsync(settings, $"Amane metadata payload empty: TaskId={completed.TaskId}; status={completed.Status}; metadata_id={(metadataId?.ToString() ?? "none")}.", cancellationToken);
            await LogAsync(settings, "Amane 未返回可合并的影片详情。", cancellationToken);
            return null;
        }
        if (!metadata.TryGetProperty("number", out JsonElement number)
            || !AmaneApiClient.IsCompatibleResultNumber(number.GetString() ?? "", queryNumber)) {
            string actual = metadata.TryGetProperty("number", out JsonElement actualNumber) ? actualNumber.ToString() : "缺失";
            await LogDebugAsync(settings, $"Amane code mismatch: TaskId={completed.TaskId}; metadata_id={(metadataId?.ToString() ?? "none")}; expected={queryNumber}; actual={actual}.", cancellationToken);
            await LogAsync(settings, $"Amane 返回的番号（{actual}）与目标番号（{queryNumber}）不一致，已忽略。", cancellationToken);
            throw new InvalidOperationException("Amane 返回的番号与影片不匹配。");
        }
        await LogAsync(settings, $"Amane 已返回影片资料（获取 {fieldCount} 项有效信息，耗时 {total.Elapsed.TotalSeconds:0.0} 秒）。", cancellationToken);

        string returnedCode = AmaneApiClient.NormalizeNumber(number.GetString() ?? queryNumber);
        string raw = metadata.GetRawText();
        HashSet<string> maleActors = ReadMaleActorNames(completed.Detail, metadata);
        List<string> actors = Strings(metadata, "actors")
            .Where(actor => !maleActors.Contains(actor.Trim()))
            .ToList();
        List<string> genres = Strings(metadata, "genres", "tags");
        var images = new List<MetadataImage>();
        var fallbackImages = new List<MetadataImage>();
        AddPrimaryAndFallbacks(images, fallbackImages, metadata, "poster_urls", "Poster", settings.Amane.BaseUrl);
        AddSingleImageFallback(images, fallbackImages, metadata, "poster_url", "Poster", settings.Amane.BaseUrl);
        AddPrimaryAndFallbacks(images, fallbackImages, metadata, "thumb_urls", "Fanart", settings.Amane.BaseUrl);
        AddSingleImageFallback(images, fallbackImages, metadata, "thumb_url", "Fanart", settings.Amane.BaseUrl);
        AddPrimaryAndFallbacks(images, fallbackImages, metadata, "fanart_urls", "Fanart", settings.Amane.BaseUrl);
        if (!images.Any(image => image.Type.Equals("Poster", StringComparison.OrdinalIgnoreCase))) {
            AddPrimaryAndFallbacks(images, fallbackImages, metadata, "thumb_urls", "Poster", settings.Amane.BaseUrl);
            AddSingleImageFallback(images, fallbackImages, metadata, "thumb_url", "Poster", settings.Amane.BaseUrl);
            if (!images.Any(image => image.Type.Equals("Poster", StringComparison.OrdinalIgnoreCase)))
                AddPrimaryAndFallbacks(images, fallbackImages, metadata, "fanart_urls", "Poster", settings.Amane.BaseUrl);
        }
        AddImages(images, metadata, "preview_urls", "Preview", settings.Amane.BaseUrl, maxCount: 30);
        AddImages(images, metadata, "extrafanart", "Preview", settings.Amane.BaseUrl, maxCount: 30);
        AddSiteGroupedImages(images, metadata, "extrafanart_urls", "Preview", settings.Amane.BaseUrl, maxCount: 30);
        if (!images.Any(image => image.Type.Equals("Fanart", StringComparison.OrdinalIgnoreCase))) {
            string? fallbackFanart = images.FirstOrDefault(image => image.Type.Equals("Preview", StringComparison.OrdinalIgnoreCase))?.Url
                ?? images.FirstOrDefault(image => image.Type.Equals("Poster", StringComparison.OrdinalIgnoreCase))?.Url;
            if (!string.IsNullOrWhiteSpace(fallbackFanart))
                images.Add(new("Fanart", fallbackFanart, "Amane"));
        }
        string? release = Text(metadata, "release") ?? Text(metadata, "release_date");
        string? director = Strings(metadata, "directors").FirstOrDefault() ?? Text(metadata, "director");
        string? studio = FirstNonBlank(Text(metadata, "studio"), Text(metadata, "maker"), Text(metadata, "seller"),
            Strings(metadata, "studios", "makers").FirstOrDefault());
        string? publisher = FirstNonBlank(Text(metadata, "publisher"), Text(metadata, "label"),
            Strings(metadata, "publishers", "labels").FirstOrDefault());
        string? series = FirstNonBlank(Text(metadata, "series"), Strings(metadata, "series_list").FirstOrDefault());
        int? runtimeMinutes = Int(metadata, "runtime");
        int? durationSeconds = runtimeMinutes is > 0 ? runtimeMinutes * 60 : Int(metadata, "duration");
        bool scoreIsTenPoint = Int(metadata, "score_max") is 10;
        decimal? rating = MetadataRatingNormalizer.NormalizeToTenPoint(PositiveDecimal(metadata, "score"), fivePointScale: !scoreIsTenPoint)
            ?? FirstDictionaryRating(metadata, "scores")
            ?? MetadataRatingNormalizer.NormalizeToTenPoint(PositiveDecimal(metadata, "rating"), fivePointScale: false);
        string? sourceUrl = FirstDictionaryUrl(metadata, "source_urls", settings.Amane.BaseUrl) ?? Text(metadata, "url");
        string? plot = Text(metadata, "plot") ?? Text(metadata, "description") ?? Text(metadata, "summary") ?? Text(metadata, "outline");
        IReadOnlyList<ActorImageMetadata>? actorImages = settings.Amane.DownloadImages
            ? await ReadCachedActorImagesAsync(api, completed.Detail, maleActors, settings.Amane.BaseUrl, cancellationToken)
            : null;
        ProviderMetadata mapped = new(Name, queryNumber, returnedCode,
            Text(metadata, "title"), plot,
            director, studio, publisher, series,
            durationSeconds, release, sourceUrl, genres, actors, images,
            rating, Text(metadata, "original_title"), Text(metadata, "country"),
            ActorImages: actorImages is { Count: > 0 } ? actorImages : null,
            FallbackImages: fallbackImages);
        if (settings.ResponseCapture is not null) await settings.ResponseCapture(Name, "json", raw, cancellationToken);
        return ProviderMetadataEvidence.Attach(mapped, Name, raw, 0.9) with {
            CacheHit = outcomeSummary.Contains("cache_hit", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static HashSet<string> ReadMaleActorNames(JsonElement? detail, JsonElement metadata)
    {
        var males = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectMaleNames(detail, males);
        if (males.Count == 0)
            CollectMaleNames(metadata, males);
        return males;

        static void CollectMaleNames(JsonElement? source, HashSet<string> target)
        {
            if (source is not JsonElement root || root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("actor_genders", out JsonElement genders)
                || genders.ValueKind != JsonValueKind.Object)
                return;
            foreach (JsonProperty entry in genders.EnumerateObject()) {
                string name = entry.Name?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                string? gender = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString()?.Trim() : null;
                if (string.Equals(gender, "male", StringComparison.OrdinalIgnoreCase))
                    target.Add(name);
            }
        }
    }

    internal static bool HasAntiBotOutcome(JsonElement? evidence)
    {
        if (evidence is not JsonElement root || root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("outcomes", out JsonElement outcomes) || outcomes.ValueKind != JsonValueKind.Array)
            return false;
        foreach (JsonElement row in outcomes.EnumerateArray()) {
            string reason = Text(row, "reason") ?? "";
            int? status = row.TryGetProperty("http_status", out JsonElement codeEl) && codeEl.ValueKind == JsonValueKind.Number
                && codeEl.TryGetInt32(out int parsedCode) ? parsedCode : null;
            if (status == 429
                || reason.Contains("cloudflare", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("too_many", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<IReadOnlyList<ActorImageMetadata>> ReadCachedActorImagesAsync(
        AmaneApiClient api, JsonElement? detail, HashSet<string> maleActors, string baseUrl, CancellationToken cancellationToken)
    {
        if (detail is not JsonElement root || root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("actor_ids", out JsonElement actorIds) || actorIds.ValueKind != JsonValueKind.Object)
            return [];
        var result = new List<ActorImageMetadata>();
        int fetched = 0;
        foreach (JsonProperty entry in actorIds.EnumerateObject()) {
            if (fetched >= 8) break;
            string actorName = entry.Name?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(actorName)
                || maleActors.Contains(actorName)
                || entry.Value.ValueKind != JsonValueKind.Number
                || !entry.Value.TryGetInt64(out long amaneActorId) || amaneActorId <= 0)
                continue;
            fetched++;
            try {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(TimeSpan.FromSeconds(3));
                JsonElement actor = await api.ReadActorAsync(amaneActorId, readCts.Token);
                if (string.Equals(Text(actor, "gender")?.Trim(), "male", StringComparison.OrdinalIgnoreCase))
                    continue;
                string? imageUrl = Strings(actor, "image_urls").FirstOrDefault();
                if (string.IsNullOrWhiteSpace(imageUrl)) continue;
                string resolved = Uri.TryCreate(imageUrl, UriKind.Absolute, out Uri? abs)
                    ? abs.ToString()
                    : new Uri(new Uri(baseUrl), imageUrl).ToString();
                result.Add(new(actorName, resolved, "Amane"));
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch {
                // Best-effort cached avatar lookup must never slow down or fail movie sync.
            }
        }
        return result;
    }

    public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) => Task.FromResult(metadata.Images);

    public async Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        Stopwatch timer = Stopwatch.StartNew();
        if (!settings.Amane.Enabled) return new(false, Name, "Amane 未启用。", timer.ElapsedMilliseconds);
        try {
            using HttpClient client = CreateClient(settings);
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.Amane.TimeoutSeconds, 5, 180));
            AmaneConnection connection = await new AmaneApiClient(client, settings.Amane.BaseUrl, settings.Amane.ApiToken).InspectAsync(cancellationToken);
            return new(true, Name, $"Amane API 已连接，版本 {connection.Version}。", timer.ElapsedMilliseconds);
        } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or ArgumentException) {
            return new(false, Name, $"Amane 不可用：{DescribeError(ex, settings.Amane.ApiToken)}", timer.ElapsedMilliseconds);
        }
    }

    private static Task LogAsync(MetadataProviderContext settings, string message, CancellationToken token) =>
        settings.ProviderLog?.Invoke("Amane", message, token) ?? Task.CompletedTask;

    private static Task LogDebugAsync(MetadataProviderContext settings, string message, CancellationToken token)
    {
        RuntimeLogHub.WriteApp("Info", "Amane", message);
        return settings.ProviderDebugLog?.Invoke("Amane", message, token) ?? Task.CompletedTask;
    }

    private static bool IsQueuedRemoteStatus(string? status) =>
        string.IsNullOrWhiteSpace(status) || string.Equals(status.Trim(), "queued", StringComparison.OrdinalIgnoreCase);

    private static string LocalizeRemoteStatus(string? status) => (status ?? "").Trim().ToLowerInvariant() switch {
        "queued" or "pending" => "排队中",
        "running" => "处理中",
        "done" or "completed" => "已完成",
        "failed" => "失败",
        "no_result" => "无结果",
        "cancelled" or "canceled" => "已取消",
        _ => "处理中",
    };

    private static async Task TryCancelQueuedTaskAsync(AmaneApiClient api, long taskId, MetadataProviderContext settings)
    {
        try {
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await api.CancelAsync(taskId, cancelCts.Token);
        } catch {
            // Best-effort cancellation of timed-out queued zombie task; never mask the TimeoutException.
        }
        if (settings.ClearAmaneRemoteTaskId is not null) {
            try { await settings.ClearAmaneRemoteTaskId(CancellationToken.None); } catch { }
        }
    }

    private HttpClient CreateClient(MetadataProviderContext settings)
    {
        // Tests may inject a fake factory with default System network settings.
        // Production configures named HttpClients with PublicResourceProxy so internal
        // LAN/container hosts bypass env proxies automatically, and Manual mode routes
        // through ForEndpoint -> Direct for internal hosts.
        if (clients is not null && settings.NetworkSettings.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            return clients.CreateClient("Amane");
        ProviderNetworkSettingsDto effectiveNetwork = ProviderHttpClients.ForEndpoint(settings.Amane.BaseUrl, settings.NetworkSettings);
        return ProviderHttpClients.Create(settings.Amane.TimeoutSeconds, effectiveNetwork);
    }

    internal static string DescribeError(Exception error, string token = "")
    {
        if (error is HttpRequestException http && http.StatusCode is HttpStatusCode status)
            return $"HTTP {(int)status}";
        if (error is OperationCanceledException or TimeoutException)
            return "请求超时";
        string baseMsg = Sanitize(error.Message, token);
        var details = new List<string>();
        Exception? inner = error.InnerException;
        int depth = 0;
        while (inner is not null && depth < 4) {
            string innerMsg = Sanitize(inner.Message, token);
            if (!string.IsNullOrWhiteSpace(innerMsg)
                && !baseMsg.Contains(innerMsg, StringComparison.OrdinalIgnoreCase)
                && !details.Any(d => d.Equals(innerMsg, StringComparison.OrdinalIgnoreCase))) {
                details.Add(innerMsg);
            }
            inner = inner.InnerException;
            depth++;
        }
        return details.Count > 0
            ? $"{error.GetType().Name}: {baseMsg} ({string.Join(" -> ", details)})"
            : $"{error.GetType().Name}: {baseMsg}";
    }

    private static string Sanitize(string value, string token) => string.IsNullOrWhiteSpace(token)
        ? value
        : value.Replace(token, "[REDACTED]", StringComparison.Ordinal);

    private static string ElapsedBetween(string? start, string? end) =>
        DateTimeOffset.TryParse(start, out DateTimeOffset from) && DateTimeOffset.TryParse(end, out DateTimeOffset to)
            ? $"{Math.Max(0, (long)(to - from).TotalMilliseconds)}ms"
            : "未返回";

    private static long? ReadLong(JsonElement? source, string key) => source is JsonElement value
        && value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out JsonElement item)
        && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out long result)
        ? result : null;

    private static string SummarizeOutcomes(JsonElement? source)
    {
        if (source is not JsonElement value || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("outcomes", out JsonElement outcomes) || outcomes.ValueKind != JsonValueKind.Array)
            return "未返回";
        string[] rows = outcomes.EnumerateArray().Select(row => {
            string site = Text(row, "site") ?? "unknown";
            string outcome = Text(row, "outcome") ?? "unknown";
            string reason = Text(row, "reason") ?? "none";
            string status = row.TryGetProperty("http_status", out JsonElement code) && code.ValueKind == JsonValueKind.Number
                ? $"/HTTP{code.GetInt32()}" : "";
            return $"{site}:{outcome}/{reason}{status}";
        }).Take(12).ToArray();
        return rows.Length == 0 ? "无来源记录" : string.Join(",", rows);
    }

    internal static string? BuildOutcomeDiagnosticHint(string queryNumber, JsonElement? source, AmaneSettingsDto settings)
    {
        if (source is not JsonElement value || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("outcomes", out JsonElement outcomes) || outcomes.ValueKind != JsonValueKind.Array)
            return null;

        bool sawGeoRestricted = false;
        bool sawMgstage403 = false;
        bool sawJavdbMiss = false;
        var upstreamErrors = new List<string>();

        foreach (JsonElement row in outcomes.EnumerateArray()) {
            string site = Text(row, "site") ?? "";
            string outcome = Text(row, "outcome") ?? "";
            string reason = Text(row, "reason") ?? "";
            int? status = row.TryGetProperty("http_status", out JsonElement codeEl) && codeEl.ValueKind == JsonValueKind.Number
                && codeEl.TryGetInt32(out int parsedCode) ? parsedCode : null;

            if (reason.Equals("geo_restricted", StringComparison.OrdinalIgnoreCase))
                sawGeoRestricted = true;
            if (site.Equals("mgstage", StringComparison.OrdinalIgnoreCase) && status == 403)
                sawMgstage403 = true;
            if (site.Equals("javdb", StringComparison.OrdinalIgnoreCase) && outcome != "ok" && outcome != "cache_hit")
                sawJavdbMiss = true;
            if (status >= 500 || reason.Equals("unexpected", StringComparison.OrdinalIgnoreCase)) {
                string desc = status >= 500 ? $"{site}(HTTP {status})" : $"{site}(解析异常)";
                if (!string.IsNullOrWhiteSpace(site) && !upstreamErrors.Contains(desc, StringComparer.OrdinalIgnoreCase))
                    upstreamErrors.Add(desc);
            }
        }

        var hints = new List<string>();
        if (sawGeoRestricted || sawMgstage403)
            hints.Add("检测到 Amane 的 DMM/MGStage 地域受限或 403，请为同步代理切换或分流日本节点");
        if (queryNumber.StartsWith("FC2-", StringComparison.OrdinalIgnoreCase)
            && sawJavdbMiss
            && string.IsNullOrWhiteSpace(settings.SiteCookies?.JavDb))
            hints.Add("未在 LMM 配置 JavDB Cookie，可在「设置 → 插件 → Amane」补充 JavDB Cookie 以提高 FC2 与老片命中率");
        if (upstreamErrors.Count > 0)
            hints.Add($"远端站点临时异常：{string.Join("、", upstreamErrors.Take(3))}");
        return hints.Count == 0 ? null : string.Join("；", hints);
    }

    private static int CountUsefulFields(JsonElement metadata)
    {
        string[] scalar = ["title", "plot", "description", "summary", "outline", "director", "studio", "maker", "seller", "publisher", "label", "series", "release", "release_date", "duration", "runtime", "url", "rating", "score", "original_title", "country", "poster_url", "thumb_url"];
        int count = scalar.Count(key => metadata.TryGetProperty(key, out JsonElement value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && (value.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(value.GetString())));
        count += new[] { "actors", "directors", "genres", "tags", "poster_urls", "thumb_urls", "extrafanart", "preview_urls" }.Sum(key =>
            metadata.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0);
        if (metadata.TryGetProperty("extrafanart_urls", out JsonElement extraDict) && extraDict.ValueKind == JsonValueKind.Object) {
            count += extraDict.EnumerateObject().Sum(prop => prop.Value.ValueKind == JsonValueKind.Array ? prop.Value.GetArrayLength() : (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()) ? 1 : 0));
        }
        return count;
    }

    private static void AddSingleImageFallback(List<MetadataImage> images, List<MetadataImage> fallbackImages,
        JsonElement source, string key, string type, string baseUrl)
    {
        string? value = Text(source, key);
        if (string.IsNullOrWhiteSpace(value)) return;
        if (value.StartsWith('/')) value = baseUrl.TrimEnd('/') + value;
        AddRankedImageCandidate(images, fallbackImages, type, value);
    }

    private static void AddSiteGroupedImages(List<MetadataImage> images, JsonElement source, string key, string type, string baseUrl, int maxCount = int.MaxValue)
    {
        if (!source.TryGetProperty(key, out JsonElement value)) return;
        if (value.ValueKind == JsonValueKind.Array) {
            AddImages(images, source, key, type, baseUrl, maxCount);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object) return;
        int currentCount = images.Count(existing => existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
        foreach (JsonProperty siteEntry in value.EnumerateObject()) {
            if (currentCount >= maxCount) break;
            if (siteEntry.Value.ValueKind == JsonValueKind.Array) {
                foreach (JsonElement item in siteEntry.Value.EnumerateArray()) {
                    if (currentCount >= maxCount) break;
                    string? raw = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    if (TryAddDistinctImage(images, type, raw, baseUrl)) currentCount++;
                }
            } else if (siteEntry.Value.ValueKind == JsonValueKind.String) {
                if (TryAddDistinctImage(images, type, siteEntry.Value.GetString(), baseUrl)) currentCount++;
            }
        }
    }

    private static bool TryAddDistinctImage(List<MetadataImage> images, string type, string? value, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.StartsWith('/')) value = baseUrl.TrimEnd('/') + value;
        if (images.Any(existing => existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase)
            && existing.Url.Equals(value, StringComparison.OrdinalIgnoreCase)))
            return false;
        images.Add(new(type, value, "Amane"));
        return true;
    }

    private static decimal? PositiveDecimal(JsonElement source, string key) =>
        Decimal(source, key) is > 0m and var v ? v : null;

    private static decimal? FirstDictionaryRating(JsonElement source, string key)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(key, out JsonElement dict) || dict.ValueKind != JsonValueKind.Object)
            return null;
        foreach (JsonProperty item in dict.EnumerateObject()) {
            decimal? raw = null;
            bool explicitTenPoint = item.Name.Contains("javlibrary", StringComparison.OrdinalIgnoreCase)
                || item.Name.Contains("imdb", StringComparison.OrdinalIgnoreCase)
                || item.Name.Contains("tmdb", StringComparison.OrdinalIgnoreCase);
            if (item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetDecimal(out decimal d) && d > 0m) {
                raw = d;
            } else if (item.Value.ValueKind == JsonValueKind.String
                && decimal.TryParse(item.Value.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal parsedStr)
                && parsedStr > 0m) {
                raw = parsedStr;
            } else if (item.Value.ValueKind == JsonValueKind.Object) {
                raw = PositiveDecimal(item.Value, "score") ?? PositiveDecimal(item.Value, "value") ?? PositiveDecimal(item.Value, "rating");
                if (Int(item.Value, "max") is 10 || Int(item.Value, "scale") is 10)
                    explicitTenPoint = true;
            }
            if (raw is > 0m) {
                bool fivePoint = !explicitTenPoint;
                decimal? normalized = MetadataRatingNormalizer.NormalizeToTenPoint(raw, fivePointScale: fivePoint);
                if (normalized is > 0m)
                    return normalized;
            }
        }
        return null;
    }

    private static string? FirstDictionaryUrl(JsonElement source, string key, string baseUrl)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(key, out JsonElement dict) || dict.ValueKind != JsonValueKind.Object)
            return null;
        foreach (JsonProperty item in dict.EnumerateObject()) {
            if (item.Value.ValueKind != JsonValueKind.String) continue;
            string? v = item.Value.GetString();
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (Uri.TryCreate(v, UriKind.Absolute, out Uri? abs) && abs.Scheme is "http" or "https") return abs.ToString();
            if (v.StartsWith('/') && Uri.TryCreate(baseUrl.TrimEnd('/') + v, UriKind.Absolute, out Uri? rel) && rel.Scheme is "http" or "https") return rel.ToString();
        }
        return null;
    }

    private static void AddPrimaryAndFallbacks(List<MetadataImage> images, List<MetadataImage> fallbackImages,
        JsonElement source, string key, string type, string baseUrl)
    {
        if (!source.TryGetProperty(key, out JsonElement values) || values.ValueKind != JsonValueKind.Array) return;
        var resolvedUrls = new List<string>();
        foreach (JsonElement item in values.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.String) continue;
            string? value = item.GetString(); if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.StartsWith('/')) value = baseUrl.TrimEnd('/') + value;
            resolvedUrls.Add(value);
        }
        foreach (string value in MetadataImageQualityRanker.RankUrls(resolvedUrls, type, "Amane")) {
            AddRankedImageCandidate(images, fallbackImages, type, value);
        }
    }

    private static void AddRankedImageCandidate(List<MetadataImage> images, List<MetadataImage> fallbackImages,
        string type, string value)
    {
        int existingIndex = images.FindIndex(existing => existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
        var candidate = new MetadataImage(type, value, "Amane");
        if (existingIndex < 0) {
            images.Add(candidate);
            return;
        }
        MetadataImage existing = images[existingIndex];
        if (existing.Url.Equals(value, StringComparison.OrdinalIgnoreCase)) return;
        if (MetadataImageQualityRanker.ShouldReplacePrimary(existing, candidate)) {
            images[existingIndex] = candidate;
            if (!fallbackImages.Any(f => f.Type.Equals(type, StringComparison.OrdinalIgnoreCase) && f.Url.Equals(existing.Url, StringComparison.OrdinalIgnoreCase)))
                fallbackImages.Add(existing);
            return;
        }
        if (!fallbackImages.Any(f => f.Type.Equals(type, StringComparison.OrdinalIgnoreCase) && f.Url.Equals(value, StringComparison.OrdinalIgnoreCase)))
            fallbackImages.Add(candidate);
    }

    private static void AddImages(List<MetadataImage> images, JsonElement source, string key, string type, string baseUrl, int maxCount = int.MaxValue)
    {
        if (!source.TryGetProperty(key, out JsonElement values) || values.ValueKind != JsonValueKind.Array) return;
        int currentCount = images.Count(existing => existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
        foreach (JsonElement item in values.EnumerateArray()) {
            if (currentCount >= maxCount) break;
            if (item.ValueKind != JsonValueKind.String) continue;
            string? value = item.GetString(); if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.StartsWith('/')) value = baseUrl.TrimEnd('/') + value;
            if (!images.Any(existing => existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase)
                && existing.Url.Equals(value, StringComparison.OrdinalIgnoreCase))) {
                images.Add(new(type, value, "Amane"));
                currentCount++;
            }
        }
    }
    private static string? FirstNonBlank(params string?[] candidates) =>
        candidates.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    private static List<string> Strings(JsonElement source, params string[] keys)
    {
        var result = new List<string>();
        foreach (string key in keys)
            if (source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Array)
                result.AddRange(value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()).Where(item => !string.IsNullOrWhiteSpace(item))!);
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList()!;
    }
    private static string? Text(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? Int(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out int result) ? result : null;
    private static decimal? Decimal(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDecimal(out decimal result) ? result : null;
}
