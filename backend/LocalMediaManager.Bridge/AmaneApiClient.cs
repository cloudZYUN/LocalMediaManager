using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed record AmaneConnection(string Version);
public sealed record AmaneActorCandidate(long Id, string Name, IReadOnlyList<string> Aliases);
public sealed record AmaneActorScrapeTask(long Id, long ActorId, string Status, JsonElement? Result);
public sealed record AmaneTask(long Id, string Number, string Status, string? Error, JsonElement? Result,
    string? CreatedAt = null, string? StartedAt = null, string? FinishedAt = null);
public sealed record AmaneResult(long TaskId, string Status, JsonElement? Metadata, JsonElement? Evidence, string? Error,
    JsonElement? Detail = null, string? LastKnownTaskStatus = null, long ElapsedMilliseconds = 0,
    long MetadataReadMilliseconds = 0, string? RemoteCreatedAt = null, string? RemoteStartedAt = null,
    string? RemoteFinishedAt = null, string? TimedOutStage = null);
public sealed record AmaneBatchSubmission(long TaskId, string Number);

/// <summary>
/// Public API transport for Amane 0.22. This does not register a provider, save LMM data,
/// change Amane configuration, or retry task submission. The caller retains the task ID.
/// </summary>
public sealed class AmaneApiClient
{
    private readonly HttpClient client;
    private readonly Uri root;
    private readonly string token;

    public AmaneApiClient(HttpClient client, string baseUrl, string token = "")
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? address)
            || address.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(address.UserInfo)
            || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            throw new ArgumentException("Amane 服务地址必须是没有凭据、查询参数或片段的 HTTP(S) 地址。", nameof(baseUrl));
        this.client = client;
        root = new Uri(address.AbsoluteUri.TrimEnd('/') + "/");
        this.token = token.Trim();
    }

    public async Task<AmaneConnection> InspectAsync(CancellationToken cancellationToken)
    {
        JsonElement health = await SendAsync(HttpMethod.Get, "api/health", null, cancellationToken);
        JsonElement api;
        try {
            api = await SendAsync(HttpMethod.Get, "openapi.json", null, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) {
            // Amane 0.24.x deployments may expose the document under /api/docs;
            // retain both the older /api and root locations for compatibility.
            try {
                api = await SendAsync(HttpMethod.Get, "api/docs/openapi.json", null, cancellationToken);
            }
            catch (HttpRequestException nested) when (nested.StatusCode == System.Net.HttpStatusCode.NotFound) {
                api = await SendAsync(HttpMethod.Get, "api/openapi.json", null, cancellationToken);
            }
        }
        if (Text(health, "status") != "ok" || !api.TryGetProperty("info", out JsonElement info)
            || Text(info, "title") != "Amane API")
            throw new InvalidOperationException("目标服务未通过 Amane API 身份核对，请检查 Amane 服务地址。");
        // Unlike /health, this route requires authentication. Also verify the actual submission contract.
        JsonElement schema = await SendAsync(HttpMethod.Get, "api/tasks/schema", null, cancellationToken);
        if (!schema.TryGetProperty("$defs", out JsonElement defs)
            || !defs.TryGetProperty("ScrapeSubmission", out JsonElement scrape)
            || !scrape.TryGetProperty("properties", out JsonElement properties)
            || !properties.TryGetProperty("number", out _) || !properties.TryGetProperty("use_cache", out _))
            throw new InvalidOperationException("Amane 单部同步任务契约不受支持。");
        if (!schema.TryGetProperty("$defs", out defs)
            || !defs.TryGetProperty("ActorScrapeSubmission", out JsonElement actorScrape)
            || !actorScrape.TryGetProperty("properties", out JsonElement actorProperties)
            || !actorProperties.TryGetProperty("actor_id", out _))
            throw new InvalidOperationException("Amane 独立演员同步任务契约不受支持。");
        return new(Text(health, "version") ?? throw new InvalidOperationException("Amane 未返回服务版本。"));
    }

    public async Task<IReadOnlyList<AmaneActorCandidate>> SearchActorsAsync(string name, CancellationToken cancellationToken)
    {
        string query = Uri.EscapeDataString(name.Trim());
        JsonElement response = await SendAsync(HttpMethod.Get, $"api/actors?search={query}&limit=100", null, cancellationToken);
        if (!response.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Amane 演员搜索响应缺少 items 列表。");
        var actors = new List<AmaneActorCandidate>();
        foreach (JsonElement item in items.EnumerateArray()) {
            if (!TryReadPositiveInt64(item, "id", out long actorId)
                || Text(item, "name") is not string actorName || string.IsNullOrWhiteSpace(actorName)) continue;
            IReadOnlyList<string> aliases = Strings(item, "aliases");
            actors.Add(new(actorId, actorName, aliases));
        }
        return actors;
    }

    public async Task<JsonElement> ReadActorAsync(long actorId, CancellationToken cancellationToken)
    {
        RequireId(actorId);
        JsonElement actor = await SendAsync(HttpMethod.Get, $"api/actors/{actorId}", null, cancellationToken, retryTransientGet: true);
        if (!TryReadInt64(actor, "id", out long actualId)
            || actualId != actorId || string.IsNullOrWhiteSpace(Text(actor, "name")))
            throw new InvalidOperationException("Amane 演员详情 ID 或名称无效，已拒绝关联。");
        return actor;
    }

    public async Task<AmaneActorScrapeTask> SubmitActorScrapeAsync(long actorId, CancellationToken cancellationToken)
    {
        RequireId(actorId);
        JsonElement response = await SendAsync(HttpMethod.Post, "api/tasks/batch/submit", new {
            submissions = new[] { new { type = "actor_scrape", actor_id = actorId, use_cache = new[] { "metadata", "trans" } } },
        }, cancellationToken);
        if (!response.TryGetProperty("task_ids", out JsonElement ids) || ids.ValueKind != JsonValueKind.Array
            || ids.GetArrayLength() != 1 || ids[0].ValueKind != JsonValueKind.Number
            || !ids[0].TryGetInt64(out long taskId) || taskId <= 0)
            throw new InvalidOperationException("Amane 未为演员同步返回唯一有效的 Task ID。");
        // Persist the returned ID in the caller before another network request.
        // If a follow-up GET fails, the caller can still resume this exact task.
        return new(taskId, actorId, "queued", null);
    }

    // Progressive backoff (e.g. 300 -> 450 -> 675 ... ms) keeps short remote tasks
    // snappy while avoiding a fixed-rate poll storm on long scrapes. The ceiling is
    // bounded relative to the caller's interval so short test intervals stay short.
    private static TimeSpan MaxPollDelay(TimeSpan pollInterval) =>
        TimeSpan.FromTicks(Math.Min(pollInterval.Ticks * 4, Math.Max(pollInterval.Ticks, TimeSpan.FromSeconds(2).Ticks)));
    private static TimeSpan NextPollDelay(TimeSpan current, TimeSpan max) =>
        TimeSpan.FromTicks(Math.Min((long)(current.Ticks * 1.5), max.Ticks));

    public async Task<AmaneActorScrapeTask> ReadActorScrapeTaskAsync(long taskId, long actorId, CancellationToken cancellationToken)
    {
        RequireId(taskId);
        RequireId(actorId);
        JsonElement response = await SendAsync(HttpMethod.Get, $"api/tasks/{taskId}", null, cancellationToken, retryTransientGet: true);
        if (!TryReadInt64(response, "id", out long actualTaskId) || actualTaskId != taskId
            || Text(response, "type") != "actor_scrape"
            || !response.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object
            || !TryReadInt64(payload, "actor_id", out long actualActorId)
            || actualActorId != actorId)
            throw new InvalidOperationException("Amane 演员任务与请求的演员不匹配，已拒绝关联。");
        string? status = Text(response, "status");
        if (status is not ("queued" or "running" or "done" or "failed"))
            throw new InvalidOperationException("Amane 返回未知演员任务状态。");
        return new(taskId, actorId, status,
            response.TryGetProperty("result", out JsonElement result) && result.ValueKind == JsonValueKind.Object ? result.Clone() : null);
    }

    public async Task<(AmaneActorScrapeTask Task, JsonElement? Actor, long ElapsedMilliseconds)> WaitForActorScrapeAsync(
        AmaneActorScrapeTask task, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || pollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try {
            TimeSpan currentDelay = pollInterval;
            TimeSpan maxDelay = MaxPollDelay(pollInterval);
            int pollCount = 0;
            while (task.Status is "queued" or "running") {
                await Task.Delay(currentDelay, deadline.Token);
                pollCount++;
                if (pollCount >= 2) currentDelay = NextPollDelay(currentDelay, maxDelay);
                task = await ReadActorScrapeTaskAsync(task.Id, task.ActorId, deadline.Token);
            }
            JsonElement? actor = task.Status == "done" ? await ReadActorAsync(task.ActorId, deadline.Token) : null;
            return (task, actor, timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            throw new TimeoutException($"Amane 演员任务等待超时；TaskId={task.Id}；status={task.Status}；elapsed={timer.ElapsedMilliseconds}ms；已保留远端任务，不重复提交。");
        }
    }

    public async Task<AmaneTask> SubmitScrapeAsync(string number, bool forceRefresh, CancellationToken cancellationToken)
    {
        string normalized = NormalizeNumber(number);
        JsonElement response = await SendAsync(HttpMethod.Post, "api/tasks", new {
            type = "scrape", number = normalized,
            use_cache = forceRefresh ? Array.Empty<string>() : new[] { "metadata", "trans" },
        }, cancellationToken);
        return ParseTask(response, normalized);
    }

    /// <summary>Submit several scrape tasks in one Amane transaction.</summary>
    public async Task<IReadOnlyList<AmaneBatchSubmission>> SubmitScrapeBatchAsync(
        IReadOnlyList<(string Number, bool ForceRefresh)> entries, CancellationToken cancellationToken)
    {
        if (entries.Count is 0 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(entries), "Amane 批量同步一次最多提交 1000 部影片。");

        var normalized = entries.Select(entry => (Number: NormalizeNumber(entry.Number), entry.ForceRefresh)).ToArray();
        JsonElement response = await SendAsync(HttpMethod.Post, "api/tasks/batch/submit", new
        {
            submissions = normalized.Select(entry => new
            {
                type = "scrape",
                number = entry.Number,
                use_cache = entry.ForceRefresh ? Array.Empty<string>() : new[] { "metadata", "trans" },
            }).ToArray(),
        }, cancellationToken);
        if (!response.TryGetProperty("task_ids", out JsonElement ids) || ids.ValueKind != JsonValueKind.Array
            || ids.GetArrayLength() != normalized.Length)
            throw new InvalidOperationException("Amane 批量提交未返回与影片数量一致的 Task ID 列表。");

        var result = new List<AmaneBatchSubmission>(normalized.Length);
        for (int index = 0; index < normalized.Length; index++)
        {
            if (ids[index].ValueKind != JsonValueKind.Number || !ids[index].TryGetInt64(out long taskId) || taskId <= 0)
                throw new InvalidOperationException("Amane 批量提交返回了无效的 Task ID。");
            result.Add(new(taskId, normalized[index].Number));
        }
        return result;
    }

    public async Task<AmaneTask> ReadTaskAsync(long taskId, string expectedNumber, CancellationToken cancellationToken)
    {
        RequireId(taskId);
        AmaneTask task = ParseTask(await SendAsync(HttpMethod.Get, $"api/tasks/{taskId}", null, cancellationToken, retryTransientGet: true),
            NormalizeNumber(expectedNumber));
        if (task.Id != taskId) throw new InvalidOperationException("Amane 返回了其他任务，已拒绝关联。");
        return task;
    }

    public async Task<AmaneResult> ReadResultAsync(AmaneTask task, CancellationToken cancellationToken)
    {
        RequireId(task.Id);
        if (task.Status is "queued" or "running") return new(task.Id, task.Status, null, task.Result, null);
        if (task.Status == "failed") {
            // A network/auth/source error is a failure, even if the summary says "not found".
            bool noResult = task.Result is JsonElement result
                && result.TryGetProperty("outcomes", out JsonElement outcomes)
                && outcomes.ValueKind == JsonValueKind.Array && outcomes.GetArrayLength() > 0
                && outcomes.EnumerateArray().All(row => Text(row, "outcome") == "failed"
                    && Text(row, "reason") == "no_usable_metadata");
            return new(task.Id, noResult ? "no_result" : "failed", null, task.Result,
                SafeError(task.Error));
        }
        if (task.Status != "done") throw new InvalidOperationException("Amane 返回未知任务状态。");
        if (task.Result is not JsonElement completed || Text(completed, "type") != "scrape"
            || !TryReadPositiveInt64(completed, "metadata_id", out long metadataId))
            throw new InvalidOperationException("Amane 任务结束但没有有效元数据 ID，不能视为同步成功。");
        Stopwatch detailTimer = Stopwatch.StartNew();
        JsonElement detail = await SendAsync(HttpMethod.Get, $"api/metadata/{metadataId}", null, cancellationToken, retryTransientGet: true);
        detailTimer.Stop();
        if (!detail.TryGetProperty("metadata", out JsonElement metadata) || metadata.ValueKind != JsonValueKind.Object
            || !TryReadInt64(metadata, "id", out long actualId)
            || actualId != metadataId || Text(metadata, "number") is not string actualNumber
            || !IsCompatibleResultNumber(actualNumber, task.Number))
            throw new InvalidOperationException("Amane 元数据 ID 或番号不匹配，已拒绝关联。");
        // metadata.number is the submitted number in Amane's upsert; inspect source identities too.
        if (metadata.TryGetProperty("raw", out JsonElement raw) && raw.ValueKind == JsonValueKind.Object) {
            foreach (JsonProperty site in raw.EnumerateObject()) {
                if (site.Value.ValueKind != JsonValueKind.Object) continue;
                string? sourceNumber = Text(site.Value, "number");
                if (string.IsNullOrWhiteSpace(sourceNumber)) continue;
                if (TryNormalizeNumber(sourceNumber, out _) && !IsCompatibleResultNumber(sourceNumber, task.Number))
                    throw new InvalidOperationException("Amane 来源快照中的番号不匹配，已拒绝关联。");
            }
        }
        bool usefulText = new[] { "title", "plot", "description", "summary", "release", "release_date", "studio", "publisher", "series", "poster_url", "thumb_url" }
            .Any(key => Text(metadata, key) is string value && !string.IsNullOrWhiteSpace(value)
                && !value.Equals(task.Number, StringComparison.OrdinalIgnoreCase));
        bool usefulList = new[] { "actors", "directors", "genres", "tags", "poster_urls", "thumb_urls", "extrafanart", "preview_urls" }.Any(key =>
            metadata.TryGetProperty(key, out JsonElement list) && list.ValueKind == JsonValueKind.Array
                && list.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())));
        bool usefulExtraDict = metadata.TryGetProperty("extrafanart_urls", out JsonElement extraObj) && extraObj.ValueKind == JsonValueKind.Object
            && extraObj.EnumerateObject().Any(prop =>
                (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                || (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString())));
        if (!usefulText && !usefulList && !usefulExtraDict)
            return new(task.Id, "no_result", null, completed.Clone(), "任务结束但未返回可用资料。", Detail: detail.Clone(),
                MetadataReadMilliseconds: detailTimer.ElapsedMilliseconds);
        // Detail retains actor_ids and file association evidence for the existing LMM import pipeline.
        return new(task.Id, "done", metadata.Clone(), completed.Clone(), null, detail.Clone(),
            MetadataReadMilliseconds: detailTimer.ElapsedMilliseconds);
    }

    public async Task<AmaneResult> WaitAsync(AmaneTask submitted, TimeSpan timeout,
        TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        Stopwatch timer = Stopwatch.StartNew();
        AmaneTask task = submitted;
        string stage = "TaskState";
        TimeSpan currentDelay = pollInterval;
        TimeSpan maxDelay = MaxPollDelay(pollInterval);
        int pollCount = 0;
        try {
            while (true) {
                cancellationToken.ThrowIfCancellationRequested();
                stage = task.Status == "done" ? "MetadataDetail" : "TaskState";
                AmaneResult result = await ReadResultAsync(task, deadline.Token);
                if (result.Status is not ("queued" or "running"))
                    return result with {
                        LastKnownTaskStatus = task.Status,
                        ElapsedMilliseconds = timer.ElapsedMilliseconds,
                        RemoteCreatedAt = task.CreatedAt,
                        RemoteStartedAt = task.StartedAt,
                        RemoteFinishedAt = task.FinishedAt,
                    };
                stage = "PollInterval";
                await Task.Delay(currentDelay, deadline.Token);
                pollCount++;
                if (pollCount >= 2) currentDelay = NextPollDelay(currentDelay, maxDelay);
                stage = "TaskPoll";
                task = await ReadTaskAsync(submitted.Id, submitted.Number, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            // Do not submit again: Amane may still be running. Resume polling this same ID.
            return new(submitted.Id, "timed_out", null, task.Result,
                "等待 Amane 超时，请按原任务 ID 查询，勿重复提交。", LastKnownTaskStatus: task.Status,
                ElapsedMilliseconds: timer.ElapsedMilliseconds, RemoteCreatedAt: task.CreatedAt,
                RemoteStartedAt: task.StartedAt, RemoteFinishedAt: task.FinishedAt, TimedOutStage: stage);
        }
    }

    public async Task CancelAsync(long taskId, CancellationToken cancellationToken)
    {
        RequireId(taskId);
        await SendAsync(HttpMethod.Post, "api/tasks/batch", new { action = "cancel", task_ids = new[] { taskId } }, cancellationToken);
        // Amane represents cancellation as failed. The orchestrator must read the final state.
    }

    private static bool TryNormalizeNumber(string? number, out string normalized)
    {
        try {
            normalized = NormalizeNumber(number ?? "");
            return true;
        } catch (ArgumentException) {
            normalized = "";
            return false;
        }
    }

    public static string NormalizeNumber(string number)
    {
        string raw = (number ?? "").Trim().ToUpperInvariant();
        // Preserve '-' vs '_' on 6-digit uncensored date codes (e.g. 052721-001 Caribbeancom vs 052721_001 1Pondo).
        if (JavBusCode.TryParseUncensoredDateCode(raw, out string? site, out string date, out char sep, out string seq))
            return site is null ? $"{date}{sep}{seq}" : $"{site}-{date}{sep}{seq}";
        string value = raw.Replace('_', '-');
        Match fc2 = Regex.Match(value, @"\AFC2(?:[-\s]*PPV)?[-\s]*(\d{5,9})\z");
        if (fc2.Success) return "FC2-PPV-" + fc2.Groups[1].Value;
        Match fcShort = Regex.Match(value, @"\AFC(?:[-\s]*PPV)?[-\s]*(\d{6,8})\z");
        if (fcShort.Success) return "FC2-PPV-" + fcShort.Groups[1].Value;
        if (value.Length is 0 or > 100 || !value.Any(char.IsDigit)
            || !Regex.IsMatch(value, @"\A[A-Z0-9]+(?:[-_.][A-Z0-9]+)*\z"))
            throw new ArgumentException("需要明确的影片番号，不能按标题相似度匹配。", nameof(number));
        return value;
    }

    internal static bool IsCompatibleResultNumber(string actual, string expected)
    {
        if (SameNumber(actual, expected)) return true;
        string normalizedExpected = NormalizeNumber(expected);
        string? stripped = MovieNumberFallback.StripNumericStudioPrefix(normalizedExpected);
        return !string.IsNullOrWhiteSpace(stripped) && SameNumber(actual, stripped);
    }

    private static bool SameNumber(string actual, string expected)
    {
        string left = NormalizeNumber(actual), right = NormalizeNumber(expected);
        if (JavBusCode.CompareUncensoredDateCodes(left, right) is bool uncensoredMatch)
            return uncensoredMatch;
        if (left == right) return true;
        if (MovieNumberFallback.AreOfficialSuffixEquivalent(left, right)) return true;
        // Official sources may omit the separator (IPX991, MKBDS03) or pad leading zeros (DIC-0071 vs DIC-071).
        if (left.Replace("-", "", StringComparison.Ordinal).Equals(right.Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
            return true;
        Match expectedFc2 = Regex.Match(right, @"\AFC2-PPV-(\d{5,9})\z");
        if (expectedFc2.Success) {
            Match actualFc2 = Regex.Match(left, @"\A(?:FC2-PPV-|PPV-?)?(\d{5,9})\z");
            if (actualFc2.Success) {
                string fc2LeftDigits = actualFc2.Groups[1].Value.TrimStart('0');
                string fc2RightDigits = expectedFc2.Groups[1].Value.TrimStart('0');
                return fc2LeftDigits.Length > 0 && fc2LeftDigits == fc2RightDigits;
            }
            return false;
        }
        Match l = Regex.Match(left, @"\A((?:\d{2,4})?[A-Z]{2,12})-?([A-Z])?(\d{2,12})\z");
        Match r = Regex.Match(right, @"\A((?:\d{2,4})?[A-Z]{2,12})-?([A-Z])?(\d{2,12})\z");
        if (!l.Success || !r.Success) return false;
        if (l.Groups[1].Value != r.Groups[1].Value || l.Groups[2].Value != r.Groups[2].Value) return false;
        string ld = l.Groups[3].Value, rd = r.Groups[3].Value;
        if (ld == rd) return true;
        return ld.Length >= 3 && rd.Length >= 3 && ld.TrimStart('0') == rd.TrimStart('0');
    }

    private AmaneTask ParseTask(JsonElement response, string expectedNumber)
    {
        if (!TryReadPositiveInt64(response, "id", out long taskId)
            || Text(response, "type") != "scrape" || !response.TryGetProperty("payload", out JsonElement payload)
            || Text(payload, "number") is not string number || !SameNumber(number, expectedNumber))
            throw new InvalidOperationException("Amane 返回的同步任务与提交番号不匹配。");
        string? status = Text(response, "status");
        if (status is not ("queued" or "running" or "done" or "failed"))
            throw new InvalidOperationException("Amane 返回未知任务状态。");
        return new(taskId, expectedNumber, status, SafeError(Text(response, "error")),
            response.TryGetProperty("result", out JsonElement result) && result.ValueKind == JsonValueKind.Object ? result.Clone() : null,
            Text(response, "created_at"), Text(response, "started_at"), Text(response, "finished_at"));
    }

    private static bool TryReadInt64(JsonElement obj, string propertyName, out long value)
    {
        value = 0;
        return obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out JsonElement element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out value);
    }

    private static bool TryReadPositiveInt64(JsonElement obj, string propertyName, out long value) =>
        TryReadInt64(obj, propertyName, out value) && value > 0;

    public Task<JsonElement> GetConfigAsync(CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, "api/config", null, cancellationToken);

    public Task<JsonElement> PatchConfigAsync(object patch, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Patch, "api/config", patch, cancellationToken);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool retryTransientGet = false)
    {
        int maxAttempts = retryTransientGet && method == HttpMethod.Get && body is null ? 3 : 1;
        for (int attempt = 1; ; attempt++) {
            try {
                using var request = new HttpRequestMessage(method, new Uri(root, path));
                if (token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (body is not null) request.Content = JsonContent.Create(body);
                using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Amane 请求失败：HTTP {(int)response.StatusCode}。", null, response.StatusCode);
                try {
                    using JsonDocument json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
                        cancellationToken: cancellationToken);
                    return json.RootElement.Clone();
                }
                catch (JsonException) { throw new InvalidOperationException("Amane 返回内容不是有效 JSON。"); }
            }
            catch (HttpRequestException error) when (attempt < maxAttempts && IsTransientGetError(error) && !cancellationToken.IsCancellationRequested) {
                await Task.Delay(TimeSpan.FromMilliseconds(attempt == 1 ? 300 : 900), cancellationToken);
            }
        }
    }

    private static bool IsTransientGetError(HttpRequestException error) =>
        error.StatusCode is null
        || error.StatusCode is System.Net.HttpStatusCode.BadGateway
            or System.Net.HttpStatusCode.ServiceUnavailable
            or System.Net.HttpStatusCode.GatewayTimeout;

    private string? SafeError(string? error) => string.IsNullOrEmpty(token) ? error : error?.Replace(token, "[REDACTED]", StringComparison.Ordinal);
    private static string? Text(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static IReadOnlyList<string> Strings(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)
            .Where(item => !string.IsNullOrWhiteSpace(item)).ToArray()
        : [];
    private static void RequireId(long id) { if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id)); }
}
