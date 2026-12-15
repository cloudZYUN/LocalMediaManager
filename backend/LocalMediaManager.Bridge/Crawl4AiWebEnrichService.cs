using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record WebEnrichRequest(IReadOnlyList<long> MovieIds, bool? SkipAttempted = null);

public sealed record WebEnrichLaunchResult(int Count, IReadOnlyList<long> TaskIds, string Message, int SkippedAttempted = 0);

public enum Crawl4AiErrorKind
{
    Auth,
    QuotaExceeded,
    RateLimited,
    Network,
    InvalidResponse,
}

public sealed class Crawl4AiApiException(Crawl4AiErrorKind kind, HttpStatusCode? statusCode, string message)
    : Exception(message)
{
    public Crawl4AiErrorKind Kind { get; } = kind;
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

public sealed record Crawl4AiSearchRow(string Url, string Title, string Snippet, string Source);

public sealed record Crawl4AiSearchResult(
    IReadOnlyList<Crawl4AiSearchRow> Rows,
    double? CostCredits,
    double? BalanceCredits,
    double? AllowanceLeft);

public sealed record Crawl4AiExtractedMovie(
    string? Code,
    string? Title,
    string? OriginalTitle,
    string? Description,
    string? ReleaseDate,
    int? RuntimeMinutes,
    string? Director,
    string? Studio,
    string? Publisher,
    string? Series,
    IReadOnlyList<string> Actors,
    IReadOnlyList<string> Genres,
    string? PosterUrl,
    string? FanartUrl,
    IReadOnlyList<string> PreviewUrls,
    double? CostCredits,
    double? BalanceCredits,
    decimal? Rating = null,
    int? DurationSecondsOverride = null);

public sealed record Crawl4AiScrapedMedia(
    string? PosterUrl,
    string? FanartUrl,
    IReadOnlyList<string> PreviewUrls,
    double? CostCredits,
    double? BalanceCredits,
    decimal? Rating = null,
    int? DurationSecondsOverride = null);

/// <summary>
/// Enforces Crawl4AI Cloud plan limits: max concurrency 2 and max 10 requests per sliding minute.
/// </summary>
public sealed class Crawl4AiRateLimiter(
    int maxConcurrency = 2,
    int maxRequestsPerWindow = 8,
    TimeSpan? window = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    Func<DateTimeOffset>? clock = null,
    TimeSpan? minSpacing = null)
{
    private readonly SemaphoreSlim concurrency = new(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
    private readonly int maxRequests = Math.Max(1, maxRequestsPerWindow);
    private readonly TimeSpan windowSpan = window ?? TimeSpan.FromSeconds(60);
    private readonly TimeSpan requestSpacing = minSpacing ?? (delayAsync is null && clock is null ? TimeSpan.FromMilliseconds(1500) : TimeSpan.Zero);
    private readonly Func<TimeSpan, CancellationToken, Task> delay = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
    private readonly Func<DateTimeOffset> utcNow = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Queue<DateTimeOffset> timestamps = new();
    private DateTimeOffset lastRequestAt = DateTimeOffset.MinValue;
    private DateTimeOffset cooldownUntil = DateTimeOffset.MinValue;
    private readonly object gate = new();

    public void NotifyRateLimited(TimeSpan cooldown)
    {
        if (cooldown <= TimeSpan.Zero) return;
        lock (gate)
        {
            DateTimeOffset until = utcNow() + cooldown;
            if (until > cooldownUntil)
                cooldownUntil = until;
        }
    }

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan wait = TimeSpan.Zero;
                lock (gate)
                {
                    DateTimeOffset now = utcNow();
                    while (timestamps.Count > 0 && now - timestamps.Peek() >= windowSpan)
                        timestamps.Dequeue();

                    TimeSpan cooldownWait = cooldownUntil > now ? cooldownUntil - now : TimeSpan.Zero;
                    TimeSpan spacingWait = requestSpacing > TimeSpan.Zero && lastRequestAt != DateTimeOffset.MinValue
                        && now - lastRequestAt < requestSpacing
                        ? requestSpacing - (now - lastRequestAt)
                        : TimeSpan.Zero;
                    TimeSpan windowWait = timestamps.Count < maxRequests
                        ? TimeSpan.Zero
                        : timestamps.Peek() + windowSpan - now;

                    wait = cooldownWait;
                    if (spacingWait > wait) wait = spacingWait;
                    if (windowWait > wait) wait = windowWait;

                    if (wait <= TimeSpan.Zero)
                    {
                        timestamps.Enqueue(now);
                        lastRequestAt = now;
                        break;
                    }

                    if (wait < TimeSpan.FromMilliseconds(25))
                        wait = TimeSpan.FromMilliseconds(25);
                }

                await delay(wait, cancellationToken).ConfigureAwait(false);
            }

            return new Lease(concurrency);
        }
        catch
        {
            concurrency.Release();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                semaphore.Release();
        }
    }
}

public sealed class Crawl4AiClient(
    Crawl4AiRateLimiter? rateLimiter = null,
    Func<int, ProviderNetworkSettingsDto?, HttpClient>? clientFactory = null,
    Func<TimeSpan, CancellationToken, Task>? retryDelayAsync = null)
{
    public const string DefaultBaseUrl = "https://api.crawl4ai.com/";
    private readonly Crawl4AiRateLimiter limiter = rateLimiter ?? new Crawl4AiRateLimiter();
    private readonly Func<int, ProviderNetworkSettingsDto?, HttpClient> createClient =
        clientFactory ?? ((timeout, network) => ProviderHttpClients.Create(timeout, network));
    private readonly Func<TimeSpan, CancellationToken, Task> retryDelay =
        retryDelayAsync ?? ((d, ct) => Task.Delay(d, ct));

    public async Task<ProviderConnectionResult> CheckBalanceAsync(
        Crawl4AiSettingsDto settings,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken)
    {
        string apiKey = (settings.ApiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new(false, "Crawl4AI", "请先填写 Crawl4AI API 密钥。", 0);

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            using HttpClient client = CreateConfiguredClient(Math.Clamp(settings.TimeoutSeconds, 10, 60), apiKey, network);
            using HttpResponseMessage response = await client.GetAsync("v1/billing/balance", cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(false, "Crawl4AI", $"Crawl4AI API 密钥无效或无权限（HTTP {(int)response.StatusCode}）。", sw.ElapsedMilliseconds);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new(false, "Crawl4AI", "Crawl4AI 积分余额不足或已达套餐上限（HTTP 402）。", sw.ElapsedMilliseconds);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new(false, "Crawl4AI", "Crawl4AI 请求触发限流（HTTP 429），请稍后再试。", sw.ElapsedMilliseconds);
            if (!response.IsSuccessStatusCode)
                return new(false, "Crawl4AI", $"Crawl4AI 余额查询返回 HTTP {(int)response.StatusCode}。", sw.ElapsedMilliseconds);

            (double? cost, double? balance, double? allowance) = ParseUsageHeaders(response);
            using JsonDocument? doc = TryParseDocument(body);
            if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                balance ??= FirstDouble(doc.RootElement, "balance", "credits", "remaining_credits", "remaining", "credit_balance");
                allowance ??= FirstDouble(doc.RootElement, "allowance_left", "free_remaining", "monthly_remaining");
            }

            string balanceText = balance is not null
                ? $"当前可用积分：{balance.Value.ToString("0.##", CultureInfo.InvariantCulture)}"
                : allowance is not null
                    ? $"本月剩余免费额度：{allowance.Value.ToString("0.##", CultureInfo.InvariantCulture)}"
                    : "API 密钥认证成功，服务可用";
            return new(true, "Crawl4AI", $"Crawl4AI 连接正常（{balanceText}）。", sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new(false, "Crawl4AI", "连接 Crawl4AI 超时，请检查网络或代理设置。", sw.ElapsedMilliseconds);
        }
        catch (Exception error)
        {
            sw.Stop();
            return new(false, "Crawl4AI", $"连接 Crawl4AI 失败：{error.Message}", sw.ElapsedMilliseconds);
        }
    }

    public async Task<Crawl4AiSearchResult> SearchAsync(
        Crawl4AiSettingsDto settings,
        ProviderNetworkSettingsDto? network,
        string query,
        CancellationToken cancellationToken)
    {
        (string body, HttpResponseMessage response) = await SendWithRateLimitAndRetryAsync(
            settings,
            network,
            () => new HttpRequestMessage(HttpMethod.Post, "tools/search")
            {
                Content = JsonContent.Create(new { q = query }),
            },
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            (double? cost, double? balance, double? allowance) = ParseUsageHeaders(response);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            cost ??= NestedUsageCredits(root);

            var rows = new List<Crawl4AiSearchRow>();
            if (TryGetPropertyInsensitive(root, "rows", out JsonElement rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in rowsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string url = Str(item, "url") ?? "";
                    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
                        continue;
                    rows.Add(new(
                        uri.ToString(),
                        Str(item, "title") ?? "",
                        Str(item, "snippet") ?? "",
                        Str(item, "source") ?? uri.Host));
                }
            }

            return new(rows, cost, balance, allowance);
        }
    }

    public async Task<Crawl4AiExtractedMovie?> ExtractAsync(
        Crawl4AiSettingsDto settings,
        ProviderNetworkSettingsDto? network,
        string url,
        string code,
        IReadOnlyCollection<string> missingFields,
        CancellationToken cancellationToken)
    {
        string fieldsText = missingFields.Count > 0 ? string.Join(", ", missingFields) : "title, actors, genres, director, studio, series, description, release_date, runtime_minutes, poster_url, fanart_url";
        var instructionBuilder = new System.Text.StringBuilder(
            $"Extract structured adult-video catalog metadata strictly visible on this page for movie code {code}. Focus on missing fields: {fieldsText}. Never guess or fabricate fields not shown on the page. Return actors as Japanese names if visible, runtime_minutes as integer minutes, release_date as YYYY-MM-DD.");
        if (missingFields.Any(f => f.Equals("Preview", StringComparison.OrdinalIgnoreCase)))
        {
            instructionBuilder.Append(" For preview_urls, extract full-resolution sample/screenshot gallery image URLs (サンプル画像/剧照/预览图) of this movie only; strictly exclude site logos, banners, ads, avatars, UI icons, QR codes, and related-movie thumbnails; prefer original full-size image links over tiny thumbnails.");
        }
        if (missingFields.Any(f => f.Equals("Actors", StringComparison.OrdinalIgnoreCase)))
        {
            instructionBuilder.Append(" For actors, return standard Japanese actress/performer names (出演女優) only, never forum usernames or reviewer handles.");
        }
        if (code.StartsWith("FC2-", StringComparison.OrdinalIgnoreCase))
        {
            instructionBuilder.Append(" For FC2/amateur titles (FC2-PPV-...), map 販売者 / 作者 / 卖家 / 投稿者 / Seller to studio, and always include full code in FC2-PPV-<digits> format.");
        }
        var payload = new
        {
            url,
            instruction = instructionBuilder.ToString(),
            schema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["code"] = new { type = "string" },
                    ["title"] = new { type = "string" },
                    ["original_title"] = new { type = "string" },
                    ["description"] = new { type = "string" },
                    ["release_date"] = new { type = "string" },
                    ["runtime_minutes"] = new { type = "integer" },
                    ["director"] = new { type = "string" },
                    ["studio"] = new { type = "string" },
                    ["publisher"] = new { type = "string" },
                    ["series"] = new { type = "string" },
                    ["rating"] = new { type = "number" },
                    ["actors"] = new { type = "array", items = new { type = "string" } },
                    ["genres"] = new { type = "array", items = new { type = "string" } },
                    ["poster_url"] = new { type = "string" },
                    ["fanart_url"] = new { type = "string" },
                    ["preview_urls"] = new { type = "array", items = new { type = "string" } },
                },
            },
        };

        (string body, HttpResponseMessage response) = await SendWithRateLimitAndRetryAsync(
            settings,
            network,
            () => new HttpRequestMessage(HttpMethod.Post, "tools/extract")
            {
                Content = JsonContent.Create(payload),
            },
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            (double? cost, double? balance, _) = ParseUsageHeaders(response);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            cost ??= NestedUsageCredits(root);

            var dataObjects = new List<JsonElement>();
            void CollectObjects(JsonElement container)
            {
                if (container.ValueKind == JsonValueKind.Object)
                {
                    JsonElement inner = TryGetPropertyInsensitive(container, "data", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object
                        ? nested
                        : container;
                    dataObjects.Add(inner);
                }
            }

            if (TryGetPropertyInsensitive(root, "rows", out JsonElement rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in rowsEl.EnumerateArray())
                    CollectObjects(item);
            }
            else if (TryGetPropertyInsensitive(root, "data", out JsonElement directData))
            {
                if (directData.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in directData.EnumerateArray())
                        CollectObjects(item);
                }
                else
                {
                    CollectObjects(directData);
                }
            }

            if (dataObjects.Count == 0)
                return null;

            Uri? pageUri = Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? u : null;
            string? mCode = null, mTitle = null, mOrigTitle = null, mDesc = null, mDate = null, mDirector = null, mStudio = null, mPublisher = null, mSeries = null, mPoster = null, mFanart = null;
            int? mRuntime = null;
            decimal? mRating = null;
            var mActors = new List<string>();
            var mGenres = new List<string>();
            var mPreviews = new List<string>();
            var seenActors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPreviews = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement dataEl in dataObjects)
            {
                string? rowCode = Str(dataEl, "code");
                if (!string.IsNullOrWhiteSpace(rowCode) && dataObjects.Count > 1 && !Crawl4AiWebEnrichService.CodesEquivalent(code, rowCode))
                    continue;
                mCode ??= rowCode;
                mTitle ??= Str(dataEl, "title");
                mOrigTitle ??= Str(dataEl, "original_title");
                mDesc ??= Str(dataEl, "description");
                mDate ??= NormalizeReleaseDate(Str(dataEl, "release_date"));
                mRuntime ??= IntOrNull(dataEl, "runtime_minutes") ?? IntOrNull(dataEl, "runtime");
                mDirector ??= Str(dataEl, "director");
                mStudio ??= Str(dataEl, "studio");
                mPublisher ??= Str(dataEl, "publisher");
                mSeries ??= Str(dataEl, "series");
                if (mRating is null)
                {
                    decimal? rawRowRating = DecimalOrNull(dataEl, "rating") ?? DecimalOrNull(dataEl, "score");
                    bool fiveScale = pageUri is not null && MetadataRatingNormalizer.IsFivePointSite(pageUri.Host);
                    mRating = MetadataRatingNormalizer.NormalizeToTenPoint(rawRowRating, fivePointScale: fiveScale);
                }
                mPoster ??= ResolveHttpUrl(pageUri, Str(dataEl, "poster_url"));
                mFanart ??= ResolveHttpUrl(pageUri, Str(dataEl, "fanart_url"));
                foreach (string actor in StringList(dataEl, "actors"))
                    if (seenActors.Add(actor)) mActors.Add(actor);
                foreach (string genre in StringList(dataEl, "genres"))
                    if (seenGenres.Add(genre)) mGenres.Add(genre);
                foreach (string preview in StringList(dataEl, "preview_urls"))
                {
                    string? resolved = ResolveHttpUrl(pageUri, preview);
                    if (!string.IsNullOrWhiteSpace(resolved) && seenPreviews.Add(resolved))
                        mPreviews.Add(resolved);
                }
            }

            if (dataObjects.Count > 1
                && mCode is null && mTitle is null && mOrigTitle is null && mDesc is null && mDate is null
                && mRuntime is null && mDirector is null && mStudio is null && mPublisher is null && mSeries is null
                && mPoster is null && mFanart is null && mActors.Count == 0 && mGenres.Count == 0 && mPreviews.Count == 0)
            {
                JsonElement firstObj = dataObjects[0];
                mCode = Str(firstObj, "code");
            }

            return new Crawl4AiExtractedMovie(
                mCode,
                mTitle,
                mOrigTitle,
                mDesc,
                mDate,
                mRuntime,
                mDirector,
                mStudio,
                mPublisher,
                mSeries,
                mActors,
                mGenres,
                mPoster,
                mFanart,
                mPreviews,
                cost,
                balance,
                mRating);
        }
    }

    public async Task<Crawl4AiScrapedMedia?> ScrapePageMediaAsync(
        Crawl4AiSettingsDto settings,
        ProviderNetworkSettingsDto? network,
        string url,
        string normalizedCode,
        CancellationToken cancellationToken)
    {
        try
        {
            (string body, HttpResponseMessage response) = await SendWithRateLimitAndRetryAsync(
                settings,
                network,
                () => new HttpRequestMessage(HttpMethod.Post, "tools/scrape")
                {
                    Content = JsonContent.Create(new
                    {
                        url,
                        format = "html",
                        parse = new[] { "media", "links", "metadata" },
                        country = "jp",
                    }),
                },
                cancellationToken).ConfigureAwait(false);

            using (response)
            {
                (double? cost, double? balance, _) = ParseUsageHeaders(response);
                Uri? pageUri = Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri) ? parsedUri : null;
                Crawl4AiScrapedMedia parsed = ParseScrapedMedia(body, pageUri, normalizedCode);
                return parsed with { CostCredits = cost ?? parsed.CostCredits, BalanceCredits = balance ?? parsed.BalanceCredits };
            }
        }
        catch (Crawl4AiApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return null;
        }
    }

    private static readonly Regex HtmlSampleBoxHrefRegex = new(
        @"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bsample-box\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlImageAnchorHrefRegex = new(
        @"<a\b[^>]*?\bhref\s*=\s*[""']([^""']+\.(?:jpe?g|png|webp)(?:\?[^""']*)?)[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlImgTagSrcRegex = new(
        @"<img\b[^>]*?\b(?:data-src|data-original|data-lazy-src|src)\s*=\s*[""']([^""']+)[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlBigImageRegex = new(
        @"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bbigImage\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static Crawl4AiScrapedMedia ParseScrapedMedia(string body, Uri? pageUri, string normalizedCode)
    {
        if (string.IsNullOrWhiteSpace(body))
            return new(null, null, [], null, null);

        using JsonDocument? doc = TryParseDocument(body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return new(null, null, [], null, null);

        JsonElement root = doc.RootElement;
        double? cost = NestedUsageCredits(root);
        JsonElement container = TryGetPropertyInsensitive(root, "data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object
            ? dataEl
            : root;

        string? posterUrl = null;
        string? fanartUrl = null;
        if (TryGetPropertyInsensitive(container, "metadata", out JsonElement metaEl) && metaEl.ValueKind == JsonValueKind.Object)
        {
            string? ogImg = Str(metaEl, "og:image") ?? Str(metaEl, "og_image") ?? Str(metaEl, "twitter:image");
            string? resolvedOg = ResolveHttpUrl(pageUri, ogImg);
            if (!string.IsNullOrWhiteSpace(resolvedOg))
            {
                posterUrl ??= resolvedOg;
                fanartUrl ??= resolvedOg;
            }
        }

        var rawCandidates = new List<string>();
        if (TryGetPropertyInsensitive(container, "media", out JsonElement mediaEl) && mediaEl.ValueKind == JsonValueKind.Object
            && TryGetPropertyInsensitive(mediaEl, "images", out JsonElement imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement img in imgsEl.EnumerateArray())
            {
                if (img.ValueKind == JsonValueKind.String)
                {
                    rawCandidates.Add(img.GetString() ?? "");
                }
                else if (img.ValueKind == JsonValueKind.Object)
                {
                    string? src = Str(img, "src") ?? Str(img, "url") ?? Str(img, "data_src");
                    if (!string.IsNullOrWhiteSpace(src))
                        rawCandidates.Add(src);
                }
            }
        }

        void CollectLinks(JsonElement arr)
        {
            if (arr.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in arr.EnumerateArray())
            {
                string? href = item.ValueKind == JsonValueKind.String
                    ? item.GetString()
                    : item.ValueKind == JsonValueKind.Object ? (Str(item, "href") ?? Str(item, "url")) : null;
                if (string.IsNullOrWhiteSpace(href)) continue;
                string clean = href.Trim();
                if (clean.Contains(".jpg", StringComparison.OrdinalIgnoreCase)
                    || clean.Contains(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || clean.Contains(".png", StringComparison.OrdinalIgnoreCase)
                    || clean.Contains(".webp", StringComparison.OrdinalIgnoreCase))
                {
                    rawCandidates.Add(clean);
                }
            }
        }

        if (TryGetPropertyInsensitive(container, "links", out JsonElement linksEl))
        {
            if (linksEl.ValueKind == JsonValueKind.Array)
                CollectLinks(linksEl);
            else if (linksEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyInsensitive(linksEl, "internal", out JsonElement intl)) CollectLinks(intl);
                if (TryGetPropertyInsensitive(linksEl, "external", out JsonElement ext)) CollectLinks(ext);
            }
        }

        string? html = Str(container, "html");
        if (!string.IsNullOrWhiteSpace(html))
        {
            Match bigMatch = HtmlBigImageRegex.Match(html);
            if (bigMatch.Success)
            {
                string? cover = ResolveHttpUrl(pageUri, WebUtility.HtmlDecode(bigMatch.Groups[1].Value));
                if (!string.IsNullOrWhiteSpace(cover))
                {
                    posterUrl ??= cover;
                    fanartUrl ??= cover;
                }
            }
            foreach (Match m in HtmlSampleBoxHrefRegex.Matches(html))
                rawCandidates.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
            foreach (Match m in HtmlImageAnchorHrefRegex.Matches(html))
                rawCandidates.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
            foreach (Match m in HtmlImgTagSrcRegex.Matches(html))
                rawCandidates.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
        }

        var previews = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasLargeCap = rawCandidates.Any(c => c.Contains("cap_e_", StringComparison.OrdinalIgnoreCase));
        foreach (string raw in rawCandidates)
        {
            string? resolved = ResolveHttpUrl(pageUri, raw);
            if (string.IsNullOrWhiteSpace(resolved) || !seen.Add(resolved))
                continue;
            if (!Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl(resolved, posterUrl, fanartUrl))
                continue;
            if (hasLargeCap && resolved.Contains("cap_t_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Crawl4AiWebEnrichService.IsRelevantGalleryPreviewUrl(resolved, normalizedCode))
                continue;
            previews.Add(resolved);
            if (previews.Count >= 12)
                break;
        }

        return new(posterUrl, fanartUrl, previews, cost, null);
    }

    private async Task<(string Body, HttpResponseMessage Response)> SendWithRateLimitAndRetryAsync(
        Crawl4AiSettingsDto settings,
        ProviderNetworkSettingsDto? network,
        Func<HttpRequestMessage> buildRequest,
        CancellationToken cancellationToken)
    {
        string apiKey = (settings.ApiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new Crawl4AiApiException(Crawl4AiErrorKind.Auth, HttpStatusCode.Unauthorized, "Crawl4AI API 密钥未配置。");

        for (int attempt = 0; attempt < 4; attempt++)
        {
            HttpResponseMessage response;
            string body;
            using (await limiter.AcquireAsync(cancellationToken).ConfigureAwait(false))
            {
                using HttpClient client = CreateConfiguredClient(Math.Clamp(settings.TimeoutSeconds, 10, 120), apiKey, network);
                using HttpRequestMessage request = buildRequest();
                response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan floor = attempt switch { 0 => TimeSpan.FromSeconds(6), 1 => TimeSpan.FromSeconds(15), _ => TimeSpan.FromSeconds(30) };
                TimeSpan retryAfter = ResolveRetryAfter(response, floor);
                limiter.NotifyRateLimited(retryAfter);
                response.Dispose();
                if (attempt < 3)
                {
                    await retryDelay(retryAfter, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw new Crawl4AiApiException(Crawl4AiErrorKind.RateLimited, HttpStatusCode.TooManyRequests,
                    "Crawl4AI 请求触发限流（HTTP 429），已多次退避仍限流，请稍后重试。");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                HttpStatusCode code = response.StatusCode;
                response.Dispose();
                throw new Crawl4AiApiException(Crawl4AiErrorKind.Auth, code,
                    $"Crawl4AI API 密钥无效或已失效（HTTP {(int)code}），已停止本批任务。");
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                response.Dispose();
                string detail = ExtractQuotaReason(body);
                throw new Crawl4AiApiException(Crawl4AiErrorKind.QuotaExceeded, HttpStatusCode.PaymentRequired,
                    $"Crawl4AI 积分余额不足或已达套餐消费上限（{detail}），已停止本批任务。");
            }

            if (!response.IsSuccessStatusCode)
            {
                HttpStatusCode code = response.StatusCode;
                response.Dispose();
                throw new Crawl4AiApiException(Crawl4AiErrorKind.InvalidResponse, code,
                    $"Crawl4AI 请求失败：HTTP {(int)code}");
            }

            return (body, response);
        }

        throw new Crawl4AiApiException(Crawl4AiErrorKind.RateLimited, HttpStatusCode.TooManyRequests, "Crawl4AI 请求触发限流（HTTP 429）。");
    }

    private HttpClient CreateConfiguredClient(int timeoutSeconds, string apiKey, ProviderNetworkSettingsDto? network)
    {
        HttpClient client = createClient(timeoutSeconds, network);
        if (client.BaseAddress is null)
            client.BaseAddress = new Uri(DefaultBaseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static TimeSpan ResolveRetryAfter(HttpResponseMessage response, TimeSpan? minFloor = null)
    {
        TimeSpan floor = minFloor ?? TimeSpan.FromSeconds(12);
        TimeSpan candidate = floor;
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta > candidate)
            candidate = delta;
        else if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            TimeSpan until = date - DateTimeOffset.UtcNow;
            if (until > candidate)
                candidate = until;
        }
        return candidate > TimeSpan.FromSeconds(65) ? TimeSpan.FromSeconds(65) : candidate;
    }

    private static string ExtractQuotaReason(string body)
    {
        using JsonDocument? doc = TryParseDocument(body);
        if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            string? reason = Str(doc.RootElement, "code") ?? Str(doc.RootElement, "error") ?? Str(doc.RootElement, "message");
            if (!string.IsNullOrWhiteSpace(reason))
                return ProviderSecretRedactor.Redact(reason);
        }
        return "HTTP 402";
    }

    private static (double? Cost, double? Balance, double? AllowanceLeft) ParseUsageHeaders(HttpResponseMessage response)
    {
        double? HeaderDouble(string name)
        {
            if (!response.Headers.TryGetValues(name, out IEnumerable<string>? values)) return null;
            return double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
        }
        return (HeaderDouble("x-c4-cost"), HeaderDouble("x-c4-balance"), HeaderDouble("x-c4-allowance-left"));
    }

    private static double? NestedUsageCredits(JsonElement root)
    {
        if (TryGetPropertyInsensitive(root, "usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
            return FirstDouble(usage, "credits", "cost");
        return null;
    }

    private static JsonDocument? TryParseDocument(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonDocument.Parse(raw); }
        catch (JsonException) { return null; }
    }

    private static double? FirstDouble(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyInsensitive(obj, name, out JsonElement el)) continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d)) return d;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                return parsed;
        }
        return null;
    }

    private static int? IntOrNull(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num)) return num;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        return null;
    }

    private static decimal? DecimalOrNull(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out decimal num)) return num;
        if (el.ValueKind == JsonValueKind.String && decimal.TryParse(el.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
            return parsed;
        return null;
    }

    private static bool TryGetPropertyInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? Str(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return null;
        string? s = el.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static IReadOnlyList<string> StringList(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string s = (item.GetString() ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(s) && seen.Add(s))
                list.Add(s);
        }
        return list;
    }

    private static string? ResolveHttpUrl(Uri? pageUri, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? abs) && abs.Scheme is "http" or "https")
            return abs.ToString();
        if (pageUri is not null && Uri.TryCreate(pageUri, trimmed, out Uri? rel) && rel.Scheme is "http" or "https")
            return rel.ToString();
        return null;
    }

    private static string? NormalizeReleaseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length >= 10 && DateOnly.TryParseExact(trimmed[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return trimmed[..10];
        return trimmed;
    }
}

public sealed class Crawl4AiWebEnrichService(
    string databasePath,
    MediaStoragePathResolver pathResolver,
    MetadataProviderSettingsService settingsService,
    Crawl4AiClient? client,
    MetadataWriteService metadataWrite,
    ImageDownloadService imageDownload,
    TaskLogService logs,
    IMovieNumberExtractor? movieNumberExtractor = null,
    MetadataHealthAnalysisService? healthService = null,
    DashboardSnapshotService? dashboards = null,
    FreeWebEnrichClient? freeClient = null,
    AiMetadataService? aiService = null) : BackgroundService
{
    private const int WorkerConcurrency = 4;
    private readonly SemaphoreSlim wakeup = new(0, int.MaxValue);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();

    public bool IsExecuting(long taskId) => cancellations.ContainsKey(taskId);

    public Task<ProviderConnectionResult> TestConnectionAsync(Crawl4AiSettingsDto input, CancellationToken cancellationToken) =>
        client is null
            ? Task.FromResult(new ProviderConnectionResult(false, "Crawl4AI", "Crawl4AI 已停用，请改用「AI 智能增强」。", 0))
            : client.CheckBalanceAsync(MetadataProviderSettingsService.NormalizeCrawl4Ai(input), null, cancellationToken);

    public async Task<ProviderConnectionResult> TestConnectionAsync(Crawl4AiSettingsDto input, ProviderNetworkSettingsDto? network, CancellationToken cancellationToken) =>
        client is null
            ? new ProviderConnectionResult(false, "Crawl4AI", "Crawl4AI 已停用，请改用「AI 智能增强」。", 0)
            : await client.CheckBalanceAsync(MetadataProviderSettingsService.NormalizeCrawl4Ai(input), network, cancellationToken).ConfigureAwait(false);

    public async Task<WebEnrichLaunchResult> EnqueueAsync(IReadOnlyList<long> movieIds, CancellationToken cancellationToken = default, bool skipAttempted = false)
    {
        AiProviderSettingsDto aiCfg = await settingsService.ReadAiProviderAsync().ConfigureAwait(false);
        bool hasAi = aiService is not null && AiMetadataService.IsConfigured(aiCfg);
        if (aiService is not null && !hasAi)
        {
            if (!aiCfg.Enabled)
                throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」开启 AI 服务后再发起 AI 补全。");
            throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」完整配置 Base URL、API Key 与模型名称后再发起 AI 补全。");
        }
        if (aiService is null && freeClient is null)
        {
            Crawl4AiSettingsDto cfg = await settingsService.ReadCrawl4AiAsync().ConfigureAwait(false);
            if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ApiKey))
                throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」配置并启用 AI 服务后再发起 AI 补全。");
        }

        long[] cleanIds = (movieIds ?? []).Where(id => id > 0).Distinct().ToArray();
        if (cleanIds.Length == 0)
            throw new ArgumentException("请选择至少 1 部需要 AI 补全的影片。");

        var taskIds = new List<long>();
        int skippedOther = 0;
        int skippedAttempted = 0;

        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            taskIds.Clear();
            skippedOther = 0;
            skippedAttempted = 0;
            var eligible = new List<(long MovieId, string Code, string Title)>();

            await using var connection = await OpenWriteAsync().ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (long movieId in cleanIds)
            {
                await using var movieCmd = connection.CreateCommand();
                movieCmd.Transaction = (SqliteTransaction)transaction;
                movieCmd.CommandText = "SELECT COALESCE(Code,''), COALESCE(Title,'') FROM Movies WHERE Id=$id";
                movieCmd.Parameters.AddWithValueSafe("$id", movieId);
                await using var reader = await movieCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    skippedOther++;
                    continue;
                }
                string code = reader.GetString(0).Trim();
                string title = reader.GetString(1).Trim();
                reader.Close();

                if (string.IsNullOrWhiteSpace(JavBusCode.Normalize(code)))
                {
                    skippedOther++;
                    continue;
                }

                await using var dupCmd = connection.CreateCommand();
                dupCmd.Transaction = (SqliteTransaction)transaction;
                dupCmd.CommandText = """
                    SELECT COUNT(*) FROM Tasks
                     WHERE TaskType='WebEnrich' AND CurrentMovieId=$movie
                       AND Status IN ('Pending','Preparing','Running','FetchingMetadata','DownloadingImages','WritingMetadata','Retrying')
                    """;
                dupCmd.Parameters.AddWithValueSafe("$movie", movieId);
                long activeCount = Convert.ToInt64(await dupCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
                if (activeCount > 0)
                {
                    skippedOther++;
                    continue;
                }

                if (skipAttempted)
                {
                    await using var attemptedCmd = connection.CreateCommand();
                    attemptedCmd.Transaction = (SqliteTransaction)transaction;
                    attemptedCmd.CommandText = """
                        SELECT Status FROM Tasks
                         WHERE TaskType='WebEnrich' AND CurrentMovieId=$movie
                           AND Status IN ('NoResult','Completed','Failed')
                         ORDER BY Id DESC
                         LIMIT 1
                        """;
                    attemptedCmd.Parameters.AddWithValueSafe("$movie", movieId);
                    string? latestStatus = (await attemptedCmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
                    if (latestStatus is "NoResult" or "Completed")
                    {
                        skippedAttempted++;
                        continue;
                    }
                }

                eligible.Add((movieId, code, title));
            }

            string initialProvider = hasAi ? "AI" : "WebEnrich";
            foreach ((long movieId, string code, string title) in eligible)
            {
                string label = !string.IsNullOrWhiteSpace(code) ? code : (!string.IsNullOrWhiteSpace(title) ? title : $"#{movieId}");
                string now = Now();
                string payload = JsonSerializer.Serialize(new { MovieId = movieId, Code = code, Label = label });
                await using var insertCmd = connection.CreateCommand();
                insertCmd.Transaction = (SqliteTransaction)transaction;
                insertCmd.CommandText = """
                    INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
                    VALUES('WebEnrich','Pending','Pending',$provider,0,1,0,$payload,$at,$at,$movie);
                    SELECT last_insert_rowid();
                    """;
                insertCmd.Parameters.AddWithValueSafe("$provider", initialProvider);
                insertCmd.Parameters.AddWithValueSafe("$payload", payload);
                insertCmd.Parameters.AddWithValueSafe("$at", now);
                insertCmd.Parameters.AddWithValueSafe("$movie", movieId);
                long id = Convert.ToInt64(await insertCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
                taskIds.Add(id);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }, cancellationToken, maxAttempts: 4).ConfigureAwait(false);

        if (taskIds.Count > 0)
            wakeup.Release();

        string msg;
        if (taskIds.Count > 0)
        {
            var skipParts = new List<string>();
            if (skippedAttempted > 0) skipParts.Add($"已查过无新增 {skippedAttempted} 部");
            if (skippedOther > 0) skipParts.Add($"无有效番号或已排队 {skippedOther} 部");
            msg = $"已提交 {taskIds.Count} 部影片的 AI 补全任务"
                + (skipParts.Count > 0 ? $"（已跳过：{string.Join("、", skipParts)}）" : "")
                + "。";
        }
        else if (skippedAttempted > 0 && skippedOther == 0)
        {
            msg = $"所选 {skippedAttempted} 部影片均已 AI 补全过，已自动跳过；如需重查请点击单行「AI 补全」。";
        }
        else if (skippedAttempted > 0)
        {
            msg = $"所选影片中 {skippedAttempted} 部已 AI 补全过、{skippedOther} 部无有效番号或已在排队中，未新建 AI 补全任务。";
        }
        else
        {
            msg = "所选影片已在排队中，或缺少有效标准番号，未新建联网补缺任务。";
        }
        return new(taskIds.Count, taskIds, msg, skippedAttempted);
    }

    public async Task<TaskMutationResult> CancelAsync(long taskId)
    {
        if (cancellations.TryGetValue(taskId, out CancellationTokenSource? cts))
            await cts.CancelAsync().ConfigureAwait(false);

        int updated = 0;
        string status = "";
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenWriteAsync().ConfigureAwait(false);
            await using var check = connection.CreateCommand();
            check.CommandText = "SELECT Status FROM Tasks WHERE Id=$id AND TaskType='WebEnrich'";
            check.Parameters.AddWithValueSafe("$id", taskId);
            status = (await check.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString() ?? "";
            if (string.IsNullOrEmpty(status))
                throw new KeyNotFoundException("联网补缺任务不存在。");

            if (status is "Completed" or "CompletedWithWarnings" or "CompletedWithErrors" or "NoResult" or "Blocked" or "Failed" or "Cancelled")
                return;

            await using var upd = connection.CreateCommand();
            upd.CommandText = """
                UPDATE Tasks
                   SET Status='Cancelled', Stage='Cancelled', CancellationRequested=1,
                       ResultSummary='用户取消', CompletedAt=$at, UpdatedAt=$at
                 WHERE Id=$id AND TaskType='WebEnrich'
                """;
            upd.Parameters.AddWithValueSafe("$at", Now());
            upd.Parameters.AddWithValueSafe("$id", taskId);
            updated = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);

        if (updated > 0)
            await logs.WriteAsync(taskId, "Info", "用户已取消联网补缺任务。", CancellationToken.None).ConfigureAwait(false);

        return new(taskId, "Cancelled", updated > 0 ? "已取消联网补缺任务。" : $"任务已是终态（{status}）。");
    }

    public async Task<TaskMutationResult> RetryAsync(long taskId)
    {
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var connection = await OpenWriteAsync().ConfigureAwait(false);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE Tasks
                   SET Status='Pending', Stage='Pending', Progress=0, CompletedItems=0,
                       ErrorMessage=NULL, ResultSummary=NULL, CompletedAt=NULL, CancellationRequested=0, UpdatedAt=$at
                 WHERE Id=$id AND TaskType='WebEnrich' AND Status IN ('Failed','NoResult','Blocked','Cancelled')
                """;
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (affected == 0)
                throw new InvalidOperationException("当前任务状态不允许重试或任务不存在。");
        }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);

        wakeup.Release();
        return new(taskId, "Pending", "联网补缺任务已重新加入队列。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Crawl4AiWebEnrichService loop");
        await RecoverInterruptedTasksAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken).ConfigureAwait(false);
                bool processedAny = await DrainPendingBatchAsync(stoppingToken).ConfigureAwait(false);
                errorBackoff.Reset();
                if (!processedAny)
                {
                    await Task.WhenAny(
                        wakeup.WaitAsync(stoppingToken),
                        Task.Delay(TimeSpan.FromSeconds(10), stoppingToken)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                await errorBackoff.DelayAfterFailureAsync(error, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal async Task RecoverInterruptedTasksAsync(CancellationToken token)
    {
        if (!File.Exists(databasePath)) return;
        try
        {
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using var connection = await OpenWriteAsync().ConfigureAwait(false);
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    UPDATE Tasks
                       SET Status=CASE WHEN CancellationRequested=1 THEN 'Cancelled' ELSE 'Failed' END,
                           Stage=CASE WHEN CancellationRequested=1 THEN 'Cancelled' ELSE 'Failed' END,
                           ResultSummary=CASE WHEN CancellationRequested=1 THEN '用户取消' ELSE '服务重启中断，可手动重试' END,
                           ErrorMessage=CASE WHEN CancellationRequested=1 THEN NULL ELSE '服务重启前联网补缺任务被中断' END,
                           CompletedAt=$at,
                           UpdatedAt=$at
                     WHERE TaskType='WebEnrich'
                       AND Status IN ('Pending','Preparing','Running','FetchingMetadata','DownloadingImages','WritingMetadata','Retrying')
                    """;
                cmd.Parameters.AddWithValueSafe("$at", Now());
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, token, maxAttempts: 4).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Recover WebEnrich tasks failed: {error.Message}");
        }
    }

    private async Task<bool> DrainPendingBatchAsync(CancellationToken stoppingToken)
    {
        if (!File.Exists(databasePath)) return false;
        long[] pendingIds = await ReadPendingTaskIdsAsync(20, stoppingToken).ConfigureAwait(false);
        if (pendingIds.Length == 0) return false;

        int abortBatch = 0;
        string abortMessage = "";

        using var concurrencyGate = new SemaphoreSlim(WorkerConcurrency, WorkerConcurrency);
        Task[] workers = pendingIds.Select(async id =>
        {
            await concurrencyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref abortBatch) != 0)
                {
                    await FailTaskAsync(id, abortMessage, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                try
                {
                    await ProcessSingleTaskAsync(id, stoppingToken).ConfigureAwait(false);
                }
                catch (Crawl4AiApiException apiErr) when (apiErr.Kind is Crawl4AiErrorKind.QuotaExceeded or Crawl4AiErrorKind.Auth)
                {
                    Interlocked.Exchange(ref abortBatch, 1);
                    abortMessage = apiErr.Message;
                    await FailTaskAsync(id, apiErr.Message, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                concurrencyGate.Release();
            }
        }).ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        if (Volatile.Read(ref abortBatch) != 0)
        {
            string cleanAbort = ProviderSecretRedactor.Redact(abortMessage);
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using var conn = await OpenWriteAsync().ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE Tasks
                       SET Status='Failed', Stage='Failed', ErrorMessage=$err,
                           ResultSummary='联网补缺失败', CompletedAt=$at, UpdatedAt=$at
                     WHERE TaskType='WebEnrich' AND Status='Pending' AND COALESCE(CancellationRequested,0)=0
                    """;
                cmd.Parameters.AddWithValueSafe("$err", cleanAbort);
                cmd.Parameters.AddWithValueSafe("$at", Now());
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);
        }
        return true;
    }

    internal async Task ProcessSingleTaskAsync(long taskId, CancellationToken stoppingToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cancellations[taskId] = linkedCts;
        CancellationToken ct = linkedCts.Token;

        try
        {
            if (!await TryClaimTaskAsync(taskId, ct).ConfigureAwait(false))
                return;

            AiProviderSettingsDto aiCfg = await settingsService.ReadAiProviderAsync().ConfigureAwait(false);
            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
            bool hasAi = aiService is not null && AiMetadataService.IsConfigured(aiCfg) && aiCfg.PreferForWebEnrich;
            if (freeClient is null && !hasAi)
                throw new Crawl4AiApiException(Crawl4AiErrorKind.Auth, null, "AI 服务未启用或未完整配置。");

            (SyncMovie movie, HashSet<string> requiredMissing, HashSet<string> allMissing, IReadOnlyList<string> lockedMissingEnabled) =
                await LoadMovieAndMissingFieldsAsync(taskId, includeImages: true, ct).ConfigureAwait(false);
            string normalizedCode = JavBusCode.Normalize(movie.Code);
            if (string.IsNullOrWhiteSpace(normalizedCode))
            {
                await CompleteWithoutWriteAsync(taskId, "NoResult", "无标准番号，已跳过", "影片缺少有效的标准番号，无法检索。", ct).ConfigureAwait(false);
                return;
            }

            if (requiredMissing.Count == 0)
            {
                if (lockedMissingEnabled.Count > 0)
                {
                    string lockedLabels = FormatFieldLabels(lockedMissingEnabled);
                    await CompleteWithoutWriteAsync(taskId, "NoResult",
                        $"缺失字段（{lockedLabels}）已被手动锁定，已跳过",
                        $"缺失字段「{lockedLabels}」已在手动编辑中锁定，可在影片「编辑元数据」中解锁后重试。", ct).ConfigureAwait(false);
                }
                else
                    await CompleteWithoutWriteAsync(taskId, "Completed", "已启用检查项均无缺失，无需补全", "当前影片在「缺少信息检查项」中已启用的项目均无缺失，已跳过。", ct).ConfigureAwait(false);
                return;
            }

            string searchQuery = BuildSearchQuery(normalizedCode, requiredMissing);
            await logs.WriteAsync(taskId, "Info",
                $"开始 AI 补全：{normalizedCode}，待补字段：{FormatFieldLabels(requiredMissing)}，搜索词：{searchQuery}（模式：{(hasAi ? $"公开直连与检索优先 → 未补齐字段由 AI（{aiCfg.Model}）深度补全" : "公开直连与检索")}）。",
                ct).ConfigureAwait(false);
            await UpdateStageAsync(taskId, "FetchingMetadata", 20, ct).ConfigureAwait(false);

            var remainingRequired = new HashSet<string>(requiredMissing, StringComparer.OrdinalIgnoreCase);
            var totalRequiredHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var accumulator = new WebEnrichAccumulator();
            bool usedSnippetActors = false;
            bool usedAiResult = false;
            int transientErrors = 0;
            int successfulPages = 0;
            Exception? lastTransientError = null;
            string? aiFailureReason = null;
            IReadOnlyList<Crawl4AiSearchRow> publicRowsForEvidence = [];
            var pageHintsForEvidence = new List<string>();

            // Tier 1: Zero-credit official sites / public JSON APIs (0 Token)
            if (freeClient is not null && remainingRequired.Count > 0)
            {
                await freeClient.TryDirectLookupAsync(
                    normalizedCode,
                    remainingRequired,
                    network,
                    async directHit =>
                    {
                        successfulPages++;
                        List<string> hits = MergeExtractedPage(
                            movie,
                            remainingRequired,
                            allMissing,
                            includeImages: true,
                            directHit.Data,
                            directHit.SourceUrl,
                            accumulator);
                        if (hits.Count > 0)
                        {
                            foreach (string hit in hits)
                            {
                                totalRequiredHits.Add(hit);
                                remainingRequired.Remove(hit);
                            }
                            await logs.WriteAsync(
                                taskId,
                                "Info",
                                $"【第 1 层 · 免费直连（{directHit.SiteName}）】命中：{FormatFieldLabels(hits)}（{directHit.SourceUrl}，0 Token）。",
                                ct).ConfigureAwait(false);
                        }
                        return remainingRequired.Count > 0;
                    },
                    info => logs.WriteAsync(taskId, "Info", $"【第 1 层】{info}", ct),
                    ct).ConfigureAwait(false);
            }

            // Tier 2: Free multi-engine public search + static HTML / JSON-LD scraping (0 Token)
            if (freeClient is not null && remainingRequired.Count > 0)
            {
                Crawl4AiSearchResult publicSearch = await freeClient.SearchPublicWebAsync(
                    searchQuery,
                    normalizedCode,
                    remainingRequired,
                    network,
                    info => logs.WriteAsync(taskId, "Info", $"【第 2 层 · 公开搜索】{info}", ct),
                    ct).ConfigureAwait(false);

                if (publicSearch.Rows.Count > 0)
                {
                    publicRowsForEvidence = publicSearch.Rows;
                    await logs.WriteAsync(taskId, "Info", $"【第 2 层 · 公开搜索】筛选出 {publicSearch.Rows.Count} 个干净候选页（已屏蔽垃圾域名）。", ct).ConfigureAwait(false);
                    if (remainingRequired.Contains("Actors"))
                    {
                        (IReadOnlyList<string> snippetActors, string? snippetSourceUrl) = TryExtractActorsFromSnippets(publicSearch.Rows, normalizedCode);
                        if (snippetActors.Count > 0)
                        {
                            accumulator.MergeActors(snippetActors);
                            if (!string.IsNullOrWhiteSpace(snippetSourceUrl))
                                accumulator.SourceUrl ??= snippetSourceUrl;
                            totalRequiredHits.Add("Actors");
                            remainingRequired.Remove("Actors");
                            usedSnippetActors = true;
                            await logs.WriteAsync(taskId, "Info",
                                $"【第 2 层】已从公开搜索摘要直提演员：{string.Join("、", snippetActors)}（来源：{snippetSourceUrl}）。",
                                ct).ConfigureAwait(false);
                        }
                    }

                    const int maxFreeValidPages = 10;
                    const int maxFreeTotalAttempts = 18;
                    int freeValidInspected = 0;
                    foreach (Crawl4AiSearchRow[] batch in publicSearch.Rows.Take(maxFreeTotalAttempts).Chunk(3))
                    {
                        if (remainingRequired.Count == 0 || freeValidInspected >= maxFreeValidPages)
                            break;

                        ct.ThrowIfCancellationRequested();
                        FreeHtmlPageOutcome[] outcomes = await Task.WhenAll(
                            batch.Select(candidate => freeClient.FetchAndParseHtmlPageAsync(candidate.Url, normalizedCode, network, ct))).ConfigureAwait(false);

                        for (int i = 0; i < batch.Length; i++)
                        {
                            if (remainingRequired.Count == 0 || freeValidInspected >= maxFreeValidPages)
                                break;

                            Crawl4AiSearchRow candidate = batch[i];
                            FreeHtmlPageOutcome outcome = outcomes[i];
                            if (outcome.Status is FreeHtmlPageStatus.BlockedOrChallenge)
                            {
                                await logs.WriteAsync(taskId, "Info", $"【第 2 层】跳过受限或人机验证页（{outcome.Reason}）：{candidate.Url}", ct).ConfigureAwait(false);
                                continue;
                            }
                            if (outcome.Status is FreeHtmlPageStatus.TransientError or FreeHtmlPageStatus.NotFound)
                            {
                                await logs.WriteAsync(taskId, "Info", $"【第 2 层】跳过不可达页（{outcome.Reason}）：{candidate.Url}", ct).ConfigureAwait(false);
                                continue;
                            }
                            if (outcome.Status == FreeHtmlPageStatus.WrongCode || outcome.Data is null)
                            {
                                continue;
                            }

                            freeValidInspected++;
                            successfulPages++;
                            if (outcome.LooksJsRendered)
                            {
                                continue;
                            }

                            if (!string.IsNullOrWhiteSpace(outcome.Data.Title) || !string.IsNullOrWhiteSpace(outcome.Data.Description) || outcome.Data.Actors.Count > 0)
                            {
                                pageHintsForEvidence.Add(
                                    $"{candidate.Url} | title={outcome.Data.Title} | studio={outcome.Data.Studio} | actors={string.Join(",", outcome.Data.Actors)} | desc={TruncateText(outcome.Data.Description, 180)}");
                            }

                            List<string> pageHits = MergeExtractedPage(
                                movie,
                                remainingRequired,
                                allMissing,
                                includeImages: true,
                                outcome.Data,
                                candidate.Url,
                                accumulator);
                            if (pageHits.Count == 0)
                            {
                                continue;
                            }

                            foreach (string hit in pageHits)
                            {
                                totalRequiredHits.Add(hit);
                                remainingRequired.Remove(hit);
                            }
                            await logs.WriteAsync(taskId, "Info",
                                $"【第 2 层 · 静态抓取】命中缺失字段：{FormatFieldLabels(pageHits)}（{candidate.Url}）。",
                                ct).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    await logs.WriteAsync(taskId, "Info", "【第 2 层 · 公开搜索】未找到干净匹配的静态网页候选。", ct).ConfigureAwait(false);
                }
            }

            // Tier 3 & 4: Configured AI Provider (Round 1 with web evidence + Round 2 targeted deep dive)
            if (hasAi && remainingRequired.Count > 0)
            {
                string? webEvidence = BuildWebEvidenceBlock(publicRowsForEvidence, pageHintsForEvidence);
                await logs.WriteAsync(
                    taskId,
                    "Info",
                    $"【第 3 层 · AI 深度补全（{aiCfg.Model}）】仍缺失 {FormatFieldLabels(remainingRequired)}，开始联网与证据提炼{(string.IsNullOrWhiteSpace(webEvidence) ? "" : "（已附公开搜索证据）")}…",
                    ct).ConfigureAwait(false);
                string? folderHint = Path.GetFileName(Path.GetDirectoryName(movie.PrimaryFile ?? "") ?? "");
                AiWebEnrichAttemptResult aiAttempt = await aiService!.TryWebEnrichDetailedAsync(
                    normalizedCode,
                    movie.PrimaryFile,
                    movie.Title,
                    remainingRequired,
                    folderName: folderHint,
                    durationSeconds: movie.DurationSeconds,
                    includeImages: true,
                    webEvidence: webEvidence,
                    allowRound2DeepDive: true,
                    cancellationToken: ct).ConfigureAwait(false);
                if (aiAttempt.Hit is { } aiHit)
                {
                    successfulPages++;
                    usedAiResult = true;
                    if (aiHit.ImageReferers is not null)
                    {
                        foreach (KeyValuePair<string, string> pair in aiHit.ImageReferers)
                            accumulator.ImageReferers.TryAdd(pair.Key, pair.Value);
                    }
                    List<string> aiHits = MergeExtractedPage(
                        movie,
                        remainingRequired,
                        allMissing,
                        includeImages: true,
                        aiHit.Data,
                        aiHit.SourceUrl,
                        accumulator,
                        retainOpportunisticFields: true);
                    if (aiHits.Count > 0)
                    {
                        foreach (string hit in aiHits)
                        {
                            totalRequiredHits.Add(hit);
                            remainingRequired.Remove(hit);
                        }
                        await logs.WriteAsync(
                            taskId,
                            "Info",
                            $"【第 3/4 层 · AI 深度补全（{aiHit.Model}）】命中：{FormatFieldLabels(aiHits)}（{aiHit.SourceUrl}）。",
                            ct).ConfigureAwait(false);
                    }
                    else if (accumulator.HasAnyField)
                    {
                        await logs.WriteAsync(
                            taskId,
                            "Info",
                            $"【第 3/4 层 · AI 深度补全（{aiHit.Model}）】已暂存其他空缺字段（{string.Join("、", accumulator.CollectedFieldLabels())}），仍缺失：{FormatFieldLabels(remainingRequired)}。",
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        aiFailureReason = "AI 未命中新增缺失字段";
                        await logs.WriteAsync(taskId, "Info", $"【第 3/4 层 · AI 深度补全】{aiFailureReason}。", ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    aiFailureReason = aiAttempt.FailureReason ?? "AI 未命中可用字段";
                    await logs.WriteAsync(taskId, "Info", $"【第 3/4 层 · AI 深度补全】{aiFailureReason}。", ct).ConfigureAwait(false);
                }
            }

            if (totalRequiredHits.Count == 0 && !accumulator.HasAnyField)
            {
                if (transientErrors > 0 && successfulPages == 0 && lastTransientError is not null)
                    throw lastTransientError;
                string detailSuffix = string.IsNullOrWhiteSpace(aiFailureReason) ? "" : $"（AI：{aiFailureReason}）";
                await CompleteWithoutWriteAsync(
                    taskId,
                    "NoResult",
                    $"未发现可补充的缺失字段{detailSuffix}",
                    $"已检查可用来源，但均未提取到当前启用检查项缺失字段（{FormatFieldLabels(requiredMissing)}）{detailSuffix}。",
                    ct).ConfigureAwait(false);
                return;
            }

            string enrichProvider = usedAiResult ? "AI" : "WebEnrich";
            ProviderMetadata? filtered = accumulator.ToProviderMetadata(movie, requiredMissing, allMissing, includeImages: true, normalizedCode, enrichProvider);
            if (filtered is null || !ProviderMetadataEvidence.HasUsefulMetadata(filtered))
            {
                await CompleteWithoutWriteAsync(taskId, "NoResult", "未发现可补充的缺失字段", "可用来源没有包含当前缺失的字段内容。", ct).ConfigureAwait(false);
                return;
            }

            var savedImages = new List<SavedImage>();
            var createdPaths = new List<string>();
            if (filtered.Images.Count > 0)
            {
                await UpdateStageAsync(taskId, "DownloadingImages", 60, ct).ConfigureAwait(false);
                var storageMovie = new MediaStorageMovie(movie.Id, normalizedCode, movie.Title);
                int imgTimeoutSeconds = Math.Clamp(aiCfg.TimeoutSeconds > 0 ? aiCfg.TimeoutSeconds : 60, 15, 120);
                try
                {
                    ImageDownloadOptions baseOptions = ImageDownloadService.OptionsForSource(await settingsService.ReadAllContextAsync(ct).ConfigureAwait(false), enrichProvider);
                    ImageDownloadBatchResult batch = await imageDownload.DownloadBatchAsync(
                        pathResolver,
                        storageMovie,
                        filtered.Images,
                        imgTimeoutSeconds,
                        overwriteExisting: false,
                        ct,
                        options: baseOptions,
                        optionsForImage: img =>
                        {
                            if (accumulator.ImageReferers.TryGetValue(img.Url, out string? srcPage)
                                && Uri.TryCreate(srcPage, UriKind.Absolute, out Uri? refUri)
                                && Uri.TryCreate(img.Url, UriKind.Absolute, out Uri? imgUri))
                            {
                                Uri? knownRef = ImageDownloadService.RefererFor(imgUri, baseOptions);
                                if (HostsRelated(refUri.Host, imgUri.Host) || knownRef is null)
                                {
                                    return baseOptions with
                                    {
                                        RestrictedHost = imgUri.Host,
                                        Referer = $"{refUri.Scheme}://{refUri.Host}/",
                                    };
                                }
                            }
                            return baseOptions;
                        },
                        network: network).ConfigureAwait(false);
                    savedImages.AddRange(batch.Images);
                    createdPaths.AddRange(batch.Images.Where(i => i.Created).Select(i => i.Path));
                    if (batch.Failures.Count > 0)
                    {
                        string sampleFailure = string.Join("；", batch.Failures.Take(3).Select(f =>
                            $"{f.Type}: {ImageDownloadService.SafeFailureReason(f.Error)}"));
                        await logs.WriteAsync(taskId, "Warning",
                            ProviderSecretRedactor.Redact($"部分缺失图片下载失败（成功 {batch.Images.Count} 张，失败 {batch.Failures.Count} 张）：{sampleFailure}"),
                            ct).ConfigureAwait(false);
                    }
                }
                catch (Exception imgErr) when (imgErr is not OperationCanceledException)
                {
                    await logs.WriteAsync(taskId, "Warning", ProviderSecretRedactor.Redact($"部分缺失图片下载失败：{imgErr.Message}"), ct).ConfigureAwait(false);
                }
            }

            bool hasTextMetadata =
                !string.IsNullOrWhiteSpace(filtered.Title)
                || !string.IsNullOrWhiteSpace(filtered.Description)
                || !string.IsNullOrWhiteSpace(filtered.ReleaseDate)
                || filtered.DurationSeconds is > 0
                || filtered.Rating is > 0
                || !string.IsNullOrWhiteSpace(filtered.Director)
                || !string.IsNullOrWhiteSpace(filtered.Studio)
                || !string.IsNullOrWhiteSpace(filtered.Publisher)
                || !string.IsNullOrWhiteSpace(filtered.Series)
                || filtered.Actors.Count > 0
                || filtered.Genres.Count > 0;
            if (!hasTextMetadata && savedImages.Count == 0)
            {
                await CompleteWithoutWriteAsync(taskId, "NoResult", "缺失图片下载失败，未写入资料", "找到候选图片地址但下载均失败，未写入数据库。", ct).ConfigureAwait(false);
                return;
            }

            await UpdateStageAsync(taskId, "WritingMetadata", 85, ct).ConfigureAwait(false);
            using IDisposable? permit = createdPaths.Count > 0
                ? await MediaMutationGuard.EnterAsync(databasePath, movie.Id, createdPaths, ct).ConfigureAwait(false)
                : null;

            // Re-read current UpdatedAt right before non-destructive apply so concurrent
            // background work (like video duration backfill) does not discard still-missing fields.
            SyncMovie writeMovie = movie with { BaseUpdatedAt = await ReadMovieUpdatedAtAsync(movie.Id, ct).ConfigureAwait(false) ?? movie.BaseUpdatedAt };
            string resultJson = await metadataWrite.ApplyAsync(
                taskId,
                writeMovie,
                filtered,
                new PreparedFiles(savedImages, null, createdPaths),
                overwrite: false,
                ct,
                markScraped: false,
                ignoreEmptyFieldLocks: true).ConfigureAwait(false);
            if (resultJson.StartsWith("后台结果已过期", StringComparison.Ordinal))
            {
                await CompleteWithoutWriteAsync(taskId, "Blocked", "后台结果已过期，已保留最新数据", resultJson, ct).ConfigureAwait(false);
                return;
            }
            bool usedSnippetOnly = usedSnippetActors && successfulPages == 0 && totalRequiredHits.SetEquals(["Actors"]);
            (string humanSummary, bool persistedAny) = FormatCompletedSummaryFromApplied(resultJson, filtered, savedImages, usedSnippetOnly);
            if (!persistedAny)
            {
                await CompleteWithoutWriteAsync(taskId, "NoResult", "未写入新字段（可能已被锁定或已有最新数据）", "候选结果与库内最新状态比对后无可新增写入字段。", ct).ConfigureAwait(false);
                return;
            }
            if (totalRequiredHits.Count == 0 && remainingRequired.Count > 0)
                humanSummary += $"（仍缺失：{FormatFieldLabels(remainingRequired)}）";

            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
            healthService?.Invalidate();
            dashboards?.Invalidate();

            await logs.WriteAsync(taskId, "Info", $"AI 补全完成：{humanSummary}", ct).ConfigureAwait(false);
            await SqliteBusyRetry.ExecuteAsync(async token2 =>
            {
                await using var conn = await OpenWriteAsync().ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE Tasks
                       SET Status='Completed', Stage='Completed', Progress=100, CompletedItems=1,
                           Provider=$provider, ResultSummary=$summary, ResultJson=$resultJson, CompletedAt=$at, UpdatedAt=$at
                     WHERE Id=$id AND Status<>'Cancelled'
                    """;
                cmd.Parameters.AddWithValueSafe("$provider", enrichProvider);
                cmd.Parameters.AddWithValueSafe("$summary", humanSummary);
                cmd.Parameters.AddWithValueSafe("$resultJson", resultJson);
                cmd.Parameters.AddWithValueSafe("$at", Now());
                cmd.Parameters.AddWithValueSafe("$id", taskId);
                await cmd.ExecuteNonQueryAsync(token2).ConfigureAwait(false);
            }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        catch (OperationCanceledException)
        {
            await CancelSilentAsync(taskId).ConfigureAwait(false);
        }
        catch (Crawl4AiApiException apiErr) when (apiErr.Kind is Crawl4AiErrorKind.QuotaExceeded or Crawl4AiErrorKind.Auth)
        {
            throw;
        }
        catch (Exception error)
        {
            await FailTaskAsync(taskId, error.Message, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            cancellations.TryRemove(taskId, out _);
        }
    }

    private void LogUsageIfAny(long taskId, string phase, double? cost, double? balance, double? allowance)
    {
        var parts = new List<string>();
        if (cost is not null) parts.Add($"消耗积分 {cost.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (balance is not null) parts.Add($"剩余积分 {balance.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (allowance is not null) parts.Add($"免费余量 {allowance.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (parts.Count > 0)
            _ = logs.EnqueueDetachedAsync(taskId, "Info", $"Crawl4AI {phase}：{string.Join("，", parts)}。");
    }

    private static readonly Regex StandardCodeSuffixPattern = new(
        @"^(\d{0,3}[A-Z]{2,8})-?0*(\d{1,7})(?:-?(?:UC|CH|LE|RE|[ZRCU]))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Fc2CodeSuffixPattern = new(
        @"^FC2(?:-?PPV)?-?0*(\d{4,10})(?:-?(?:UC|CH|LE|RE|[ZRCU]))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ActressSnippetLabelPattern = new(
        @"(?:出演(?:女優|者)?|女優(?:名)?|主演|演员|出演者名|배우|Actress(?:es)?|Cast)\s*[:：]\s*([^\r\n|｜。；;【】\[\]()（）]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CjkOrKanaPattern = new(
        @"[\u3040-\u30ff\u4e00-\u9faf]",
        RegexOptions.Compiled);

    private static readonly string[] ActressSnippetStopWords =
    [
        "不明", "なし", "未定", "素人", "その他", "詳細", "画像", "動画", "作品", "無料",
        "サンプル", "ダウンロード", "wiki", "avdbs", "演员", "女優", "出演", "品番", "発売日",
        "メーカー", "レーベル", "シリーズ", "収録時間", "レビュー", "コメント", "ほか", "他", "名",
    ];

    private static readonly string[] TrustedActressSnippetHosts =
    [
        "avdbs.com", "seesaawiki.jp", "av-wiki.net", "minnano-av.com",
        "sougouwiki.com", "avbase.net", "fc2ppvdb.com",
    ];

    private static readonly string[] StandardScraperHosts =
    [
        "dmm.co.jp", "mgstage.com", "javbus.com", "r18.dev",
    ];

    private static readonly string[] StreamingTubeHosts =
    [
        "njav.tv", "njav.com", "javhay.net", "javhay.com", "tnaflix.com", "javhdnow.net",
        "missav.", "jable.tv", "supjav.com", "thisav.com", "netflav.com", "javgg.net",
        "hpjav.tv", "xvideos.com", "pornhub.com", "spankbang.com", "xhamster.com",
        "eporner.com", "javtiful.com", "javdoe.", "123av.com", "7mmtv.",
    ];

    private static readonly string[] Fc2DedicatedHosts =
    [
        "fc2ppvdb.com", "adult.contents.fc2.com", "fc2club", "ppvcontents.blog.fc2.com",
    ];

    private static readonly string[] InvalidPreviewUrlTokens =
    [
        ".svg", ".ico", ".gif", "favicon", "/logo", "logo.", "banner", "avatar", "gravatar",
        "doubleclick", "googlesyndication", "/ads/", "/ad/", "adserver", "emoji", "spinner",
        "loading", "placeholder", "noimage", "no-image", "wp-includes", "1x1", "pixel.",
        "badge", "qrcode", "qr_", "share-", "button",
    ];

    private static readonly string[] SpamOrRedirectHosts =
    [
        "sites.google.com", "docs.google.com", "drive.google.com", "forms.gle",
        "colab.research.google.com", "groups.google.com", "play.google.com", "translate.google.",
        "linkedin.com", "pinterest.", "facebook.com", "instagram.com", "tiktok.com",
        "youtube.com", "youtu.be", "github.com", "gitlab.com", "bitbucket.org",
        "medium.com", "notion.site", "linktr.ee", "bit.ly", "tinyurl.com", "t.me",
        "amazon.", "rakuten.",
        "shopping.yahoo.co.jp", "paypaymall.yahoo.co.jp", "auctions.yahoo.co.jp",
        "zozo.jp", "mercari.com", "fril.jp", "kakaku.com", "yodobashi.com",
        "biccamera.com", "monotaro.com", "askul.co.jp", "ebay.com", "ebay.co.jp",
        "aliexpress.com", "taobao.com", "jd.com", "1688.com", "locondo.jp",
        "magaseek.com", "buyma.com", "wear.jp", "abc-mart.net", "chausser.net",
        "aranciato.jp", "moonstar.co.jp", "qoo10.", "shopify.com", "base.shop",
        "stores.jp", "minne.com", "creema.jp", "wowma.jp",
    ];

    private static bool IsStreamingTubeHost(string urlOrHost) =>
        StreamingTubeHosts.Any(h => urlOrHost.Contains(h, StringComparison.OrdinalIgnoreCase));

    internal static bool IsSpamOrRedirectHost(string host) =>
        !string.IsNullOrWhiteSpace(host)
        && SpamOrRedirectHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase));

    internal static bool IsKnownMediaMetadataHost(string? hostOrUrl)
    {
        if (string.IsNullOrWhiteSpace(hostOrUrl))
            return false;
        string input = hostOrUrl.Trim();
        string host = Uri.TryCreate(input, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : input;
        string[] knownMediaHosts =
        [
            "javlibrary.com", "javdb.com", "jav321.com", "heyzo.com", "1pondo.tv", "10musume.com",
            "pacopacomama.com", "caribbeancom.com", "tokyo-hot.com", "duga.jp", "sokmil.com",
            "prestige-av.com", "sod.co.jp", "s1s1s1.com", "moodyz.com", "ideapocket.com", "faleno.jp",
        ];
        return TrustedActressSnippetHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase))
            || StandardScraperHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase))
            || Fc2DedicatedHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase))
            || knownMediaHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool LooksLikeEcommerceSnippet(string url, string title, string snippet)
    {
        string host = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : "";
        if (IsKnownMediaMetadataHost(host))
            return false;

        string text = $"{url} {title} {snippet}";
        string[] mediaSignals =
        [
            "出演", "女優", "女优", "サンプル画像", "サンプル動画", "動画", "収録時間",
            "動画配信", "配信開始", "アダルト", "DVD", "Blu-ray", "AV", "jav",
            "actress", "剧照", "作品番号", "影片",
        ];
        // "AV"/"jav" must be standalone tokens so words like "favorite"/"javascript" are not treated as media signals.
        bool ContainsMediaSignal(string signal) =>
            signal is "AV" or "jav"
                ? Regex.IsMatch(text, $@"(?<![A-Za-z0-9]){Regex.Escape(signal)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase)
                : text.Contains(signal, StringComparison.OrdinalIgnoreCase);
        if (mediaSignals.Any(ContainsMediaSignal))
            return false;

        string[] ecommerceSignals =
        [
            "送料無料", "税込", "カートに入れる", "買い物かご", "Yahoo!ショッピング", "楽天市場",
            "在庫あり", "ポイント還元", "サイズ感", "ヒール高さ", "セメント製法", "牛革",
            "レザーソール", "Add to Cart", "Free Shipping",
        ];
        if (ecommerceSignals.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase)))
            return true;

        string[] productSpecTerms =
        [
            "シューズ", "スニーカー", "革靴", "キッズシューズ", "アッパー", "ソール", "ウィズ",
            "ヒール", "生産国", "履き心地", "靴幅", "サイズ：", "cm", "レディース", "メンズ",
            "キッズ", "ファッション",
        ];
        int specMatches = productSpecTerms
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(s => text.Contains(s, StringComparison.OrdinalIgnoreCase));
        return specMatches >= 2;
    }

    internal static (string Summary, bool PersistedAny) FormatCompletedSummaryFromApplied(
        string? appliedJson,
        ProviderMetadata candidateMetadata,
        IReadOnlyList<SavedImage> savedImages,
        bool usedSnippetOnly = false)
    {
        if (string.IsNullOrWhiteSpace(appliedJson))
            return ("未写入新字段（可能已被锁定或已有最新数据）", false);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(appliedJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ("未写入新字段（可能已被锁定或已有最新数据）", false);

            var addedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("AddedFields", out JsonElement addedEl) && addedEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in addedEl.EnumerateArray())
                {
                    string? label = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(label)) addedSet.Add(label);
                }
            }

            int actorsWritten = root.TryGetProperty("ActorsWritten", out JsonElement aw) && aw.TryGetInt32(out int awVal)
                ? awVal
                : (addedSet.Contains("演员") ? candidateMetadata.Actors.Count : 0);
            int genresWritten = root.TryGetProperty("GenresWritten", out JsonElement gw) && gw.TryGetInt32(out int gwVal)
                ? gwVal
                : (addedSet.Contains("标签") ? candidateMetadata.Genres.Count : 0);
            int imagesDownloaded = root.TryGetProperty("ImagesDownloaded", out JsonElement idl) && idl.TryGetInt32(out int idlVal)
                ? idlVal
                : savedImages.Count(i => i.Created);

            var items = new List<string>();
            if (addedSet.Contains("标题")) items.Add(FieldLabel("Title"));
            if (actorsWritten > 0) items.Add($"{FieldLabel("Actors")}（{actorsWritten} 位）");
            if (addedSet.Contains("厂商")) items.Add(FieldLabel("Studio"));
            if (addedSet.Contains("导演")) items.Add(FieldLabel("Director"));
            if (addedSet.Contains("系列")) items.Add(FieldLabel("Series"));
            if (addedSet.Contains("日期")) items.Add(FieldLabel("ReleaseDate"));
            if (addedSet.Contains("时长")) items.Add(FieldLabel("Duration"));
            if (addedSet.Contains("评分")) items.Add("评分");
            if (genresWritten > 0) items.Add($"{FieldLabel("Genres")}（{genresWritten} 项）");
            if (addedSet.Contains("简介")) items.Add(FieldLabel("Description"));

            int posterCount = savedImages.Count(i => i.Created && i.Type.Equals("Poster", StringComparison.OrdinalIgnoreCase));
            int fanartCount = savedImages.Count(i => i.Created && i.Type.Equals("Fanart", StringComparison.OrdinalIgnoreCase));
            int previewCount = savedImages.Count(i => i.Created && i.Type.Equals("Preview", StringComparison.OrdinalIgnoreCase));
            if (posterCount > 0 || addedSet.Contains("Poster")) items.Add(FieldLabel("Poster"));
            if (fanartCount > 0 || addedSet.Contains("Fanart")) items.Add(FieldLabel("Fanart"));
            if (previewCount > 0) items.Add($"{FieldLabel("Preview")}（{previewCount} 张）");
            else if (addedSet.Contains("Preview")) items.Add(FieldLabel("Preview"));

            if (items.Count == 0 && imagesDownloaded == 0)
                return ("未写入新字段（可能已被锁定或已有最新数据）", false);

            string prefix = usedSnippetOnly ? "已从百科摘要补充：" : "已补充：";
            return (items.Count > 0 ? $"{prefix}{string.Join("、", items)}" : "AI 补全已完成", true);
        }
        catch (JsonException)
        {
            return (FormatCompletedSummary(candidateMetadata, savedImages, usedSnippetOnly), true);
        }
    }

    internal static string FormatCompletedSummary(
        ProviderMetadata metadata,
        IReadOnlyList<SavedImage> savedImages,
        bool usedSnippetOnly = false)
    {
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(metadata.Title)) items.Add(FieldLabel("Title"));
        if (metadata.Actors.Count > 0) items.Add($"{FieldLabel("Actors")}（{metadata.Actors.Count} 位）");
        if (!string.IsNullOrWhiteSpace(metadata.Studio) || !string.IsNullOrWhiteSpace(metadata.Publisher)) items.Add(FieldLabel("Studio"));
        if (!string.IsNullOrWhiteSpace(metadata.Director)) items.Add(FieldLabel("Director"));
        if (!string.IsNullOrWhiteSpace(metadata.Series)) items.Add(FieldLabel("Series"));
        if (!string.IsNullOrWhiteSpace(metadata.ReleaseDate)) items.Add(FieldLabel("ReleaseDate"));
        if (metadata.DurationSeconds is > 0) items.Add(FieldLabel("Duration"));
        if (metadata.Rating is > 0) items.Add("评分");
        if (metadata.Genres.Count > 0) items.Add($"{FieldLabel("Genres")}（{metadata.Genres.Count} 项）");
        if (!string.IsNullOrWhiteSpace(metadata.Description)) items.Add(FieldLabel("Description"));

        int posterCount = savedImages.Count(i => i.Type.Equals("Poster", StringComparison.OrdinalIgnoreCase));
        int fanartCount = savedImages.Count(i => i.Type.Equals("Fanart", StringComparison.OrdinalIgnoreCase));
        int previewCount = savedImages.Count(i => i.Type.Equals("Preview", StringComparison.OrdinalIgnoreCase));
        if (posterCount > 0) items.Add(FieldLabel("Poster"));
        if (fanartCount > 0) items.Add(FieldLabel("Fanart"));
        if (previewCount > 0) items.Add($"{FieldLabel("Preview")}（{previewCount} 张）");

        if (items.Count == 0)
            return "AI 补全已完成";
        string prefix = usedSnippetOnly ? "已从百科摘要补充：" : "已补充：";
        return $"{prefix}{string.Join("、", items)}";
    }

    internal static bool HostsRelated(string hostA, string hostB)
    {
        if (hostA.Equals(hostB, StringComparison.OrdinalIgnoreCase))
            return true;
        string[] partsA = hostA.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string[] partsB = hostB.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (partsA.Length >= 2 && partsB.Length >= 2)
        {
            string regA = $"{partsA[^2]}.{partsA[^1]}";
            string regB = $"{partsB[^2]}.{partsB[^1]}";
            if (regA.Equals(regB, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static string? BuildWebEvidenceBlock(IReadOnlyList<Crawl4AiSearchRow> rows, IReadOnlyList<string>? pageHints = null)
    {
        if ((rows is null || rows.Count == 0) && (pageHints is null || pageHints.Count == 0))
            return null;
        var sb = new System.Text.StringBuilder();
        if (rows is { Count: > 0 })
        {
            foreach (Crawl4AiSearchRow row in rows.Take(8))
            {
                string line = $"- [{row.Source}] {TruncateText(row.Title, 110)} | {row.Url} | {TruncateText(row.Snippet, 220)}";
                if (sb.Length + line.Length > 2800) break;
                sb.AppendLine(line);
            }
        }
        if (pageHints is { Count: > 0 })
        {
            foreach (string hint in pageHints.Take(4))
            {
                string line = $"- [page] {TruncateText(hint, 320)}";
                if (sb.Length + line.Length > 3200) break;
                sb.AppendLine(line);
            }
        }
        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : null;
    }

    private static string TruncateText(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string single = Regex.Replace(raw, @"\s+", " ").Trim();
        return single.Length <= maxLen ? single : single[..maxLen] + "…";
    }

    internal static string FieldLabel(string field) => field switch
    {
        "Title" => MetadataHealthRules.LabelFor("title"),
        "Description" => MetadataHealthRules.LabelFor("description"),
        "ReleaseDate" => MetadataHealthRules.LabelFor("releaseDate"),
        "Duration" => MetadataHealthRules.LabelFor("duration"),
        "Director" => MetadataHealthRules.LabelFor("director"),
        "Studio" => MetadataHealthRules.LabelFor("studio"),
        "Series" => MetadataHealthRules.LabelFor("series"),
        "Actors" => MetadataHealthRules.LabelFor("actors"),
        "Genres" or "Tags" => "标签",
        "Rating" => "评分",
        "Poster" or "Cover" => MetadataHealthRules.LabelFor("poster"),
        "Fanart" => MetadataHealthRules.LabelFor("fanart"),
        "Preview" => MetadataHealthRules.LabelFor("preview"),
        _ => MetadataHealthRules.UserLabelFor(field),
    };

    internal static string FormatFieldLabels(IEnumerable<string> fields)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = new List<string>();
        foreach (string f in fields)
        {
            string label = FieldLabel(f);
            if (seen.Add(label))
                labels.Add(label);
        }
        return string.Join("、", labels);
    }

    internal static bool IsAmbiguousShortCode(string? normalizedCode)
    {
        string code = normalizedCode?.Trim() ?? "";
        return code.Length > 0
            && Regex.IsMatch(code, @"^[A-Z]{1,2}-\d{2,5}(?:-[A-Z0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static string BuildSearchQuery(string normalizedCode, IReadOnlySet<string> requiredMissing)
    {
        if (requiredMissing.Count == 1 && requiredMissing.Contains("Actors"))
            return $"{normalizedCode} 女優 出演";
        if (requiredMissing.Contains("Preview") && requiredMissing.All(f => f is "Preview" or "Fanart" or "Poster"))
            return $"{normalizedCode} サンプル画像";
        if (requiredMissing.Count > 0 && requiredMissing.All(f => f is "Poster" or "Fanart"))
            return $"{normalizedCode} ジャケット";
        if (requiredMissing.Count <= 2 && requiredMissing.Contains("Actors") && !requiredMissing.Contains("Preview"))
            return $"{normalizedCode} 女優";
        return IsAmbiguousShortCode(normalizedCode) ? $"{normalizedCode} AV 動画" : normalizedCode;
    }

    internal static bool TryGetFc2Digits(string normalizedCode, out string digits)
    {
        Match m = Fc2CodeSuffixPattern.Match(normalizedCode ?? "");
        if (m.Success)
        {
            digits = m.Groups[1].Value;
            return true;
        }
        digits = "";
        return false;
    }

    private bool CodesMatch(string expected, string actual) =>
        (movieNumberExtractor is not null && movieNumberExtractor.AreEquivalent(expected, actual, null))
        || CodesEquivalent(expected, actual);

    internal static bool CodesEquivalent(string expected, string actual)
    {
        string rawActual = (actual ?? "").Trim();
        string a = JavBusCode.Normalize(expected);
        string b = JavBusCode.Normalize(rawActual);
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        if (JavBusCode.CompareUncensoredDateCodes(a, b) is bool uncensoredMatch)
            return uncensoredMatch;
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
            return true;

        Match fc2A = Fc2CodeSuffixPattern.Match(a);
        if (fc2A.Success)
        {
            Match fc2B = Fc2CodeSuffixPattern.Match(b);
            if (fc2B.Success)
                return fc2A.Groups[1].Value.Equals(fc2B.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            if (Regex.IsMatch(rawActual, @"^\d{4,10}$")
                && rawActual.TrimStart('0').Equals(fc2A.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        Match stdA = StandardCodeSuffixPattern.Match(a);
        Match stdB = StandardCodeSuffixPattern.Match(b);
        if (stdA.Success && stdB.Success)
        {
            string leftSeries = stdA.Groups[1].Value;
            string rightSeries = stdB.Groups[1].Value;
            if (leftSeries.Equals(rightSeries, StringComparison.OrdinalIgnoreCase)
                && stdA.Groups[2].Value.Equals(stdB.Groups[2].Value, StringComparison.OrdinalIgnoreCase))
                return true;

            string? strippedLeft = MovieNumberFallback.StripNumericStudioPrefix(a);
            string? strippedRight = MovieNumberFallback.StripNumericStudioPrefix(b);
            if (strippedLeft is not null && strippedRight is null && strippedLeft.Equals(b, StringComparison.OrdinalIgnoreCase))
                return true;
            if (strippedRight is not null && strippedLeft is null && strippedRight.Equals(a, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    internal static bool ContainsCodeToken(string text, string codeToken)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(codeToken))
            return false;
        if (TryGetFc2Digits(codeToken, out string fc2Digits))
        {
            string fc2Pattern = $@"(?<![A-Z0-9])FC2(?:[\s_-]*PPV)?[\s_-]*0*{Regex.Escape(fc2Digits)}(?:-?(?:UC|CH|LE|RE|[ZRCU]))?(?![0-9])";
            if (Regex.IsMatch(text, fc2Pattern, RegexOptions.IgnoreCase))
                return true;
        }
        string pattern = $@"(?<![A-Z0-9]){Regex.Escape(codeToken)}(?:-?(?:UC|CH|LE|RE|[ZRCU]))?(?![A-Z0-9])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
    }

    internal static bool ContainsCodeTokenForRow(string text, string host, string url, string normalizedCode)
    {
        if (ContainsCodeToken(text, normalizedCode))
            return true;
        if (TryGetFc2Digits(normalizedCode, out string fc2Digits)
            && Fc2DedicatedHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase))
            && Regex.IsMatch(url, $@"(?<![0-9])0*{Regex.Escape(fc2Digits)}(?![0-9])", RegexOptions.IgnoreCase))
            return true;
        return false;
    }

    internal static Crawl4AiSearchRow[] RankSearchRows(IReadOnlyList<Crawl4AiSearchRow> rows, string normalizedCode) =>
        RankSearchRows(rows, normalizedCode, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    internal static Crawl4AiSearchRow[] RankSearchRows(
        IReadOnlyList<Crawl4AiSearchRow> rows,
        string normalizedCode,
        IReadOnlySet<string> requiredMissing)
    {
        string compact = normalizedCode.Replace("-", "", StringComparison.OrdinalIgnoreCase);
        string? stripped = MovieNumberFallback.StripNumericStudioPrefix(normalizedCode);
        bool wantsActors = requiredMissing.Contains("Actors");
        bool wantsPreview = requiredMissing.Contains("Preview");
        bool previewWithoutActors = wantsPreview && !wantsActors;
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var scored = new List<(Crawl4AiSearchRow Row, int Score)>();
        foreach (Crawl4AiSearchRow row in rows)
        {
            string canonicalUrl = row.Url.Trim().TrimEnd('/');
            if (!seenUrls.Add(canonicalUrl))
                continue;

            string urlLower = row.Url.ToLowerInvariant();
            string host = Uri.TryCreate(row.Url, UriKind.Absolute, out Uri? uri) ? uri.Host.ToLowerInvariant() : "";
            if (IsSpamOrRedirectHost(host))
                continue;
            if (LooksLikeEcommerceSnippet(row.Url, row.Title, row.Snippet))
                continue;
            string haystack = $"{row.Url} {row.Title} {row.Snippet}";
            int baseScore = 0;
            if (ContainsCodeTokenForRow(haystack, host, row.Url, normalizedCode)) baseScore += 10;
            else if (!string.IsNullOrWhiteSpace(compact) && ContainsCodeToken(haystack, compact)) baseScore += 6;
            else if (!string.IsNullOrWhiteSpace(stripped) && ContainsCodeToken(haystack, stripped)) baseScore += 4;

            if (row.Url.Contains(normalizedCode, StringComparison.OrdinalIgnoreCase)) baseScore += 5;
            else if (!string.IsNullOrWhiteSpace(compact) && row.Url.Contains(compact, StringComparison.OrdinalIgnoreCase)) baseScore += 3;
            else if (!string.IsNullOrWhiteSpace(stripped) && ContainsCodeToken(row.Url, stripped)) baseScore += 2;
            else if (TryGetFc2Digits(normalizedCode, out string fc2Digits)
                     && Fc2DedicatedHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase))
                     && row.Url.Contains(fc2Digits, StringComparison.OrdinalIgnoreCase))
                baseScore += 5;

            if (baseScore <= 0)
                continue;

            int domainAdjust = 0;
            bool isForum = urlLower.Contains("publictopic")
                || urlLower.Contains("/forum/")
                || urlLower.Contains("/bbs/")
                || urlLower.Contains("viewtopic")
                || host.Contains("reddit.com");
            bool isTube = StreamingTubeHosts.Any(h => host.Contains(h, StringComparison.OrdinalIgnoreCase));

            if (isTube)
            {
                domainAdjust -= wantsPreview ? 14 : 9;
            }
            else if (!isForum && (host.Contains("avdbs.com") || host.Contains("seesaawiki.jp") || host.Contains("av-wiki.net") || host.Contains("minnano-av.com")))
            {
                domainAdjust += wantsActors ? 14 : (previewWithoutActors ? -6 : 5);
            }
            else if (!isForum && host.Contains("sougouwiki.com"))
            {
                domainAdjust += wantsActors ? 12 : (previewWithoutActors ? -6 : 5);
            }
            else if (!isForum && (host.Contains("avbase.net") || host.Contains("fc2ppvdb.com") || host.Contains("jav321.com")))
            {
                domainAdjust += wantsActors ? 12 : (previewWithoutActors ? 4 : 5);
            }
            else if (isForum)
            {
                domainAdjust += wantsActors ? 8 : (wantsPreview ? -2 : 1);
            }
            else if (StandardScraperHosts.Any(h => host.Contains(h)) || host.Contains("javlibrary.com") || host.Contains("javdb.com"))
            {
                domainAdjust += wantsPreview ? 4 : 2;
            }

            bool isSingleImagePage = urlLower.Contains("/cap_")
                || urlLower.Contains("/attachment/")
                || urlLower.Contains("attachment_id=")
                || urlLower.Contains("/wp-content/uploads/")
                || urlLower.EndsWith(".jpg")
                || urlLower.EndsWith(".jpeg")
                || urlLower.EndsWith(".png")
                || urlLower.EndsWith(".webp")
                || urlLower.EndsWith(".gif");
            if (isSingleImagePage)
                domainAdjust -= wantsPreview ? 10 : 8;

            if (previewWithoutActors && !isSingleImagePage && !isTube)
            {
                string titleAndSnippet = $"{row.Title} {row.Snippet}";
                if (titleAndSnippet.Contains("サンプル画像", StringComparison.OrdinalIgnoreCase)
                    || titleAndSnippet.Contains("劇照", StringComparison.OrdinalIgnoreCase)
                    || titleAndSnippet.Contains("剧照", StringComparison.OrdinalIgnoreCase)
                    || titleAndSnippet.Contains("gallery", StringComparison.OrdinalIgnoreCase)
                    || titleAndSnippet.Contains("screenshot", StringComparison.OrdinalIgnoreCase)
                    || titleAndSnippet.Contains("sample", StringComparison.OrdinalIgnoreCase))
                {
                    domainAdjust += 4;
                }
            }

            scored.Add((row, baseScore + domainAdjust));
        }

        return scored
            .OrderByDescending(item => item.Score)
            .Select(item => item.Row)
            .ToArray();
    }

    internal static (IReadOnlyList<string> Actors, string? SourceUrl) TryExtractActorsFromSnippets(
        IReadOnlyList<Crawl4AiSearchRow> ranked,
        string normalizedCode)
    {
        foreach (Crawl4AiSearchRow row in ranked)
        {
            string urlLower = row.Url.ToLowerInvariant();
            if (urlLower.Contains("publictopic") || urlLower.Contains("/forum/") || urlLower.Contains("/bbs/") || urlLower.Contains("viewtopic"))
                continue;
            string host = Uri.TryCreate(row.Url, UriKind.Absolute, out Uri? uri) ? uri.Host.ToLowerInvariant() : "";
            if (!TrustedActressSnippetHosts.Any(h => host.Contains(h)))
                continue;

            string combined = $"{row.Title}\n{row.Snippet}";
            if (!ContainsCodeTokenForRow(combined, host, row.Url, normalizedCode))
                continue;

            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in ActressSnippetLabelPattern.Matches(combined))
            {
                string segment = m.Groups[1].Value;
                foreach (string rawPart in Regex.Split(segment, @"[、,，/／・\u3000]+|\s{2,}"))
                {
                    string candidate = rawPart.Trim().Trim('.', '。', ':', '：', '-', '‐', '•', '·');
                    if (IsPlausibleActressName(candidate) && seen.Add(candidate))
                        names.Add(candidate);
                }
            }

            if (names.Count is >= 1 and <= 12)
                return (names, row.Url);
        }

        return ([], null);
    }

    private static bool IsPlausibleActressName(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length is < 2 or > 18)
            return false;
        if (!CjkOrKanaPattern.IsMatch(candidate))
            return false;
        if (candidate.Any(char.IsDigit))
            return false;
        if (candidate.Contains("...") || candidate.Contains('…'))
            return false;
        string lower = candidate.ToLowerInvariant();
        if (lower.Contains("http") || lower.Contains("www.") || lower.Contains(".com") || lower.Contains(".jp") || lower.Contains(".net"))
            return false;
        foreach (string stop in ActressSnippetStopWords)
        {
            if (lower.Equals(stop, StringComparison.OrdinalIgnoreCase) || lower.Contains(stop, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static bool IsLikelyValidPreviewUrl(string url, string? posterUrl = null, string? fanartUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            return false;
        if (!string.IsNullOrWhiteSpace(posterUrl) && trimmed.Equals(posterUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(fanartUrl) && trimmed.Equals(fanartUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        string pathAndQuery = (uri.AbsolutePath + uri.Query).ToLowerInvariant();
        foreach (string bad in InvalidPreviewUrlTokens)
        {
            if (pathAndQuery.Contains(bad, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    internal static bool IsRelevantGalleryPreviewUrl(string url, string normalizedCode)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        string lower = url.ToLowerInvariant();
        if (lower.EndsWith("ps.jpg", StringComparison.Ordinal) || lower.EndsWith("pt.jpg", StringComparison.Ordinal))
            return false;

        string compact = normalizedCode.Replace("-", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        string dateSlug = Regex.Replace(normalizedCode, @"^(?:1PONDO|CARIB|10MUSUME|PACO|HEYDOUGA)-", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        string? stripped = MovieNumberFallback.StripNumericStudioPrefix(normalizedCode);
        string? strippedCompact = stripped?.Replace("-", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (lower.Contains(normalizedCode.ToLowerInvariant(), StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(compact) && lower.Contains(compact, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(dateSlug) && lower.Contains(dateSlug, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(strippedCompact) && lower.Contains(strippedCompact, StringComparison.Ordinal)))
            return true;

        if (TryGetFc2Digits(normalizedCode, out string fc2Digits) && lower.Contains(fc2Digits, StringComparison.Ordinal))
            return true;

        Match heyzoMatch = Regex.Match(normalizedCode, @"^HEYZO-0*(\d{3,5})$", RegexOptions.IgnoreCase);
        if (heyzoMatch.Success && Regex.IsMatch(lower, $@"/contents/\d+/0*{Regex.Escape(heyzoMatch.Groups[1].Value)}/", RegexOptions.IgnoreCase))
            return true;

        return Regex.IsMatch(lower, @"(?:jp-\d+\.|cap_e_\d+|/pics/sample/|/gallery/|/images/l/|/dyn/dla/images/|/popu/|/screenshots?/|/stills?/|sample[-_]?\d+|preview[-_]?\d+|_l\.(?:jpe?g|webp|png)$)", RegexOptions.IgnoreCase);
    }

    private sealed class WebEnrichAccumulator
    {
        public string? Title;
        public string? Description;
        public string? ReleaseDate;
        public int? DurationSeconds;
        public string? Director;
        public string? Studio;
        public string? Publisher;
        public string? Series;
        public decimal? Rating;
        public string? PosterUrl;
        public string? FanartUrl;
        public string? SourceUrl;
        public List<string> Actors { get; } = [];
        public List<string> Genres { get; } = [];
        public List<string> PreviewUrls { get; } = [];
        public Dictionary<string, string> ImageReferers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasAnyField =>
            !string.IsNullOrWhiteSpace(Title)
            || !string.IsNullOrWhiteSpace(Description)
            || !string.IsNullOrWhiteSpace(ReleaseDate)
            || DurationSeconds is > 0
            || !string.IsNullOrWhiteSpace(Director)
            || !string.IsNullOrWhiteSpace(Studio)
            || !string.IsNullOrWhiteSpace(Publisher)
            || !string.IsNullOrWhiteSpace(Series)
            || Rating is > 0
            || Actors.Count > 0
            || Genres.Count > 0
            || !string.IsNullOrWhiteSpace(PosterUrl)
            || !string.IsNullOrWhiteSpace(FanartUrl)
            || PreviewUrls.Count > 0;

        public IReadOnlyList<string> CollectedFieldLabels()
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(Title)) list.Add(FieldLabel("Title"));
            if (!string.IsNullOrWhiteSpace(Studio) || !string.IsNullOrWhiteSpace(Publisher)) list.Add(FieldLabel("Studio"));
            if (!string.IsNullOrWhiteSpace(Director)) list.Add(FieldLabel("Director"));
            if (!string.IsNullOrWhiteSpace(Series)) list.Add(FieldLabel("Series"));
            if (!string.IsNullOrWhiteSpace(ReleaseDate)) list.Add(FieldLabel("ReleaseDate"));
            if (DurationSeconds is > 0) list.Add(FieldLabel("Duration"));
            if (Actors.Count > 0) list.Add(FieldLabel("Actors"));
            if (Genres.Count > 0) list.Add(FieldLabel("Genres"));
            if (!string.IsNullOrWhiteSpace(Description)) list.Add(FieldLabel("Description"));
            if (!string.IsNullOrWhiteSpace(PosterUrl)) list.Add(FieldLabel("Poster"));
            if (!string.IsNullOrWhiteSpace(FanartUrl)) list.Add(FieldLabel("Fanart"));
            if (PreviewUrls.Count > 0) list.Add(FieldLabel("Preview"));
            return list;
        }

        private readonly HashSet<string> seenActors = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> seenGenres = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> seenPreviews = new(StringComparer.OrdinalIgnoreCase);

        public void MergeActors(IEnumerable<string> candidates)
        {
            foreach (string raw in candidates)
            {
                string clean = raw.Trim();
                if (!string.IsNullOrWhiteSpace(clean) && seenActors.Add(clean))
                    Actors.Add(clean);
            }
        }

        public void MergeGenres(IEnumerable<string> candidates)
        {
            foreach (string raw in candidates)
            {
                string clean = raw.Trim();
                if (!string.IsNullOrWhiteSpace(clean) && seenGenres.Add(clean))
                    Genres.Add(clean);
            }
        }

        public void MergePreviews(IEnumerable<string> candidates)
        {
            foreach (string url in candidates)
            {
                if (PreviewUrls.Count >= 8) break;
                if (seenPreviews.Add(url))
                    PreviewUrls.Add(url);
            }
        }

        public ProviderMetadata? ToProviderMetadata(
            SyncMovie movie,
            IReadOnlySet<string> requiredMissing,
            IReadOnlySet<string> allMissing,
            bool includeImages,
            string normalizedCode,
            string providerName = "Crawl4AI")
        {
            string? finalTitle = allMissing.Contains("Title") && string.IsNullOrWhiteSpace(movie.Title) ? Title : null;
            string? finalDesc = allMissing.Contains("Description") && string.IsNullOrWhiteSpace(movie.Description) ? Description : null;
            string? finalDate = allMissing.Contains("ReleaseDate") && string.IsNullOrWhiteSpace(movie.ReleaseDate) ? ReleaseDate : null;
            int? finalDuration = allMissing.Contains("Duration") && movie.DurationSeconds <= 0 ? DurationSeconds : null;
            string? finalDirector = allMissing.Contains("Director") ? Director : null;
            string? finalStudio = allMissing.Contains("Studio") ? Studio : null;
            string? finalPublisher = (allMissing.Contains("Studio") || allMissing.Contains("Publisher")) ? Publisher : null;
            string? finalSeries = allMissing.Contains("Series") ? Series : null;
            decimal? finalRating = allMissing.Contains("Rating") && Rating is > 0 ? Rating : null;
            IReadOnlyList<string> finalActors = allMissing.Contains("Actors") ? Actors : [];
            IReadOnlyList<string> finalGenres = allMissing.Contains("Genres") ? Genres : [];

            var images = new List<MetadataImage>();
            if (includeImages)
            {
                if (requiredMissing.Contains("Poster") && !string.IsNullOrWhiteSpace(PosterUrl))
                    images.Add(new MetadataImage("Poster", PosterUrl, providerName));
                if (requiredMissing.Contains("Fanart") && !string.IsNullOrWhiteSpace(FanartUrl))
                    images.Add(new MetadataImage("Fanart", FanartUrl, providerName));
                if (requiredMissing.Contains("Preview"))
                {
                    foreach (string previewUrl in PreviewUrls.Take(8))
                        images.Add(new MetadataImage("Preview", previewUrl, providerName));
                }
            }

            var fieldSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(finalTitle)) fieldSources["Title"] = providerName;
            if (!string.IsNullOrWhiteSpace(finalDesc)) fieldSources["Description"] = providerName;
            if (!string.IsNullOrWhiteSpace(finalDate)) fieldSources["ReleaseDate"] = providerName;
            if (finalDuration is > 0) fieldSources["Duration"] = providerName;
            if (!string.IsNullOrWhiteSpace(finalDirector)) fieldSources["Director"] = providerName;
            if (!string.IsNullOrWhiteSpace(finalStudio) || !string.IsNullOrWhiteSpace(finalPublisher)) fieldSources["Studio"] = providerName;
            if (!string.IsNullOrWhiteSpace(finalPublisher)) fieldSources["Publisher"] = providerName;
            if (!string.IsNullOrWhiteSpace(finalSeries)) fieldSources["Series"] = providerName;
            if (finalRating is > 0) fieldSources["Rating"] = providerName;
            if (finalActors.Count > 0) fieldSources["Actors"] = providerName;
            if (finalGenres.Count > 0) fieldSources["Genres"] = providerName;
            foreach (string t in images.Select(i => i.Type).Distinct(StringComparer.OrdinalIgnoreCase))
                fieldSources[t] = providerName;

            if (fieldSources.Count == 0)
                return null;

            return new ProviderMetadata(
                providerName,
                normalizedCode,
                normalizedCode,
                finalTitle,
                finalDesc,
                finalDirector,
                finalStudio,
                finalPublisher,
                finalSeries,
                finalDuration,
                finalDate,
                SourceUrl,
                finalGenres,
                finalActors,
                images,
                Rating: finalRating,
                FieldSources: fieldSources);
        }
    }

    private static List<string> MergeExtractedPage(
        SyncMovie movie,
        IReadOnlySet<string> remainingRequired,
        IReadOnlySet<string> allMissing,
        bool includeImages,
        Crawl4AiExtractedMovie extracted,
        string sourceUrl,
        WebEnrichAccumulator accumulator,
        bool retainOpportunisticFields = false)
    {
        var validPreviews = extracted.PreviewUrls
            .Where(u => IsLikelyValidPreviewUrl(u, extracted.PosterUrl, extracted.FanartUrl))
            .ToArray();

        var requiredHits = new List<string>();
        if (remainingRequired.Contains("Title") && string.IsNullOrWhiteSpace(movie.Title) && !string.IsNullOrWhiteSpace(extracted.Title))
            requiredHits.Add("Title");
        if (remainingRequired.Contains("Description") && string.IsNullOrWhiteSpace(movie.Description) && !string.IsNullOrWhiteSpace(extracted.Description))
            requiredHits.Add("Description");
        if (remainingRequired.Contains("ReleaseDate") && string.IsNullOrWhiteSpace(movie.ReleaseDate) && !string.IsNullOrWhiteSpace(extracted.ReleaseDate))
            requiredHits.Add("ReleaseDate");
        if (remainingRequired.Contains("Duration") && movie.DurationSeconds <= 0 && extracted.RuntimeMinutes is > 0)
            requiredHits.Add("Duration");
        if (remainingRequired.Contains("Director") && !string.IsNullOrWhiteSpace(extracted.Director))
            requiredHits.Add("Director");
        if (remainingRequired.Contains("Studio") && (!string.IsNullOrWhiteSpace(extracted.Studio) || !string.IsNullOrWhiteSpace(extracted.Publisher)))
            requiredHits.Add("Studio");
        if (remainingRequired.Contains("Series") && !string.IsNullOrWhiteSpace(extracted.Series))
            requiredHits.Add("Series");
        if (remainingRequired.Contains("Actors") && extracted.Actors.Count > 0)
            requiredHits.Add("Actors");
        if (remainingRequired.Contains("Genres") && extracted.Genres.Count > 0)
            requiredHits.Add("Genres");
        if (includeImages)
        {
            if (remainingRequired.Contains("Poster") && !string.IsNullOrWhiteSpace(extracted.PosterUrl))
                requiredHits.Add("Poster");
            if (remainingRequired.Contains("Fanart") && !string.IsNullOrWhiteSpace(extracted.FanartUrl))
                requiredHits.Add("Fanart");
            if (remainingRequired.Contains("Preview") && validPreviews.Length > 0)
                requiredHits.Add("Preview");
        }

        if (requiredHits.Count == 0 && !retainOpportunisticFields)
            return requiredHits;

        accumulator.SourceUrl ??= sourceUrl;
        if (allMissing.Contains("Title") && string.IsNullOrWhiteSpace(movie.Title) && string.IsNullOrWhiteSpace(accumulator.Title) && !string.IsNullOrWhiteSpace(extracted.Title))
            accumulator.Title = extracted.Title;
        if (allMissing.Contains("Description") && string.IsNullOrWhiteSpace(movie.Description) && string.IsNullOrWhiteSpace(accumulator.Description) && !string.IsNullOrWhiteSpace(extracted.Description))
            accumulator.Description = extracted.Description;
        if (allMissing.Contains("ReleaseDate") && string.IsNullOrWhiteSpace(movie.ReleaseDate) && string.IsNullOrWhiteSpace(accumulator.ReleaseDate) && !string.IsNullOrWhiteSpace(extracted.ReleaseDate))
            accumulator.ReleaseDate = extracted.ReleaseDate;
        if (allMissing.Contains("Duration") && movie.DurationSeconds <= 0 && accumulator.DurationSeconds is null)
        {
            if (extracted.DurationSecondsOverride is > 0)
                accumulator.DurationSeconds = extracted.DurationSecondsOverride.Value;
            else if (extracted.RuntimeMinutes is > 0)
                accumulator.DurationSeconds = extracted.RuntimeMinutes.Value * 60;
        }
        if (allMissing.Contains("Director") && string.IsNullOrWhiteSpace(accumulator.Director) && !string.IsNullOrWhiteSpace(extracted.Director))
            accumulator.Director = extracted.Director;
        if (allMissing.Contains("Studio") || allMissing.Contains("Publisher"))
        {
            if (string.IsNullOrWhiteSpace(accumulator.Studio) && !string.IsNullOrWhiteSpace(extracted.Studio))
                accumulator.Studio = extracted.Studio;
            if (string.IsNullOrWhiteSpace(accumulator.Publisher) && !string.IsNullOrWhiteSpace(extracted.Publisher))
                accumulator.Publisher = extracted.Publisher;
        }
        if (allMissing.Contains("Series") && string.IsNullOrWhiteSpace(accumulator.Series) && !string.IsNullOrWhiteSpace(extracted.Series))
            accumulator.Series = extracted.Series;
        if (allMissing.Contains("Rating") && accumulator.Rating is null && extracted.Rating is > 0)
            accumulator.Rating = extracted.Rating;
        if (allMissing.Contains("Actors") && extracted.Actors.Count > 0)
            accumulator.MergeActors(extracted.Actors);
        if (allMissing.Contains("Genres") && extracted.Genres.Count > 0)
            accumulator.MergeGenres(extracted.Genres);

        if (includeImages)
        {
            if (remainingRequired.Contains("Poster") && string.IsNullOrWhiteSpace(accumulator.PosterUrl) && !string.IsNullOrWhiteSpace(extracted.PosterUrl))
            {
                accumulator.PosterUrl = extracted.PosterUrl;
                accumulator.ImageReferers.TryAdd(extracted.PosterUrl, sourceUrl);
            }
            if (remainingRequired.Contains("Fanart") && string.IsNullOrWhiteSpace(accumulator.FanartUrl) && !string.IsNullOrWhiteSpace(extracted.FanartUrl))
            {
                accumulator.FanartUrl = extracted.FanartUrl;
                accumulator.ImageReferers.TryAdd(extracted.FanartUrl, sourceUrl);
            }
            if (remainingRequired.Contains("Preview") && validPreviews.Length > 0)
            {
                accumulator.MergePreviews(validPreviews);
                foreach (string pUrl in validPreviews)
                    accumulator.ImageReferers.TryAdd(pUrl, sourceUrl);
            }
        }

        return requiredHits;
    }

    private async Task<string?> ReadMovieUpdatedAtAsync(long movieId, CancellationToken token)
    {
        await using var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT UpdatedAt FROM Movies WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        object? value = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    private async Task<(SyncMovie Movie, HashSet<string> RequiredMissing, HashSet<string> AllMissing, IReadOnlyList<string> LockedMissingEnabledFields)> LoadMovieAndMissingFieldsAsync(
        long taskId,
        bool includeImages,
        CancellationToken token)
    {
        await using var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false);
        IReadOnlyList<string> enabledKeys = await MetadataHealthRules.ReadEnabledFieldsAsync(conn).ConfigureAwait(false);
        var enabledSet = new HashSet<string>(enabledKeys, StringComparer.OrdinalIgnoreCase);

        bool hasDirectors = false;
        await using (var dirCheck = conn.CreateCommand())
        {
            dirCheck.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='MovieDirectors' LIMIT 1";
            hasDirectors = await dirCheck.ExecuteScalarAsync(token).ConfigureAwait(false) is not null;
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT m.Id, COALESCE(m.Code,''), m.Title, m.Description, m.ReleaseDate, m.DurationSeconds, m.NfoPath, m.UpdatedAt,
                   (SELECT FilePath FROM MediaFiles WHERE MovieId=m.Id AND IsPrimary=1 AND MediaType='Video' ORDER BY Id LIMIT 1),
                   CASE WHEN {MetadataHealthDefinition.Duration("m")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.Directors("m", hasDirectors)} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.Studios("m")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.Series("m")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.Actors("m")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.ProviderTags("m")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.ImageDatabase("m", "Poster")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.ImageDatabase("m", "Fanart")} THEN 1 ELSE 0 END,
                   CASE WHEN {MetadataHealthDefinition.ImageDatabase("m", "Preview")} THEN 1 ELSE 0 END,
                   CASE WHEN COALESCE(m.ProviderRating,0)>0 THEN 1 ELSE 0 END,
                   CASE WHEN EXISTS(SELECT 1 FROM MovieStudios hms JOIN Studios hs ON hs.Id=hms.StudioId AND trim(COALESCE(hs.Name,''))<>'' WHERE hms.MovieId=m.Id AND hms.RelationType='Publisher') THEN 1 ELSE 0 END
              FROM Tasks t
              JOIN Movies m ON m.Id = t.CurrentMovieId
             WHERE t.Id=$id
            """;
        cmd.Parameters.AddWithValueSafe("$id", taskId);
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
            throw new KeyNotFoundException("联网补缺关联的影片不存在。");

        var movie = new SyncMovie(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7));
        bool hasDuration = reader.GetInt64(9) > 0;
        bool hasDirector = reader.GetInt64(10) > 0;
        bool hasStudio = reader.GetInt64(11) > 0;
        bool hasSeries = reader.GetInt64(12) > 0;
        bool hasActors = reader.GetInt64(13) > 0;
        bool hasGenres = reader.GetInt64(14) > 0;
        bool hasPoster = reader.GetInt64(15) > 0;
        bool hasFanart = reader.GetInt64(16) > 0;
        bool hasPreview = reader.GetInt64(17) > 0;
        bool hasRating = reader.GetInt64(18) > 0;
        bool hasPublisher = reader.GetInt64(19) > 0;

        var allMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Batch WebEnrich / AI enrich must never let a stale empty-field manual lock block
        // backfilling. Non-empty locked fields remain protected by MetadataWriteService.
        var lockedMissingEnabledFields = new List<string>();
        if (string.IsNullOrWhiteSpace(movie.Title)) allMissing.Add("Title");
        if (string.IsNullOrWhiteSpace(movie.Description)) allMissing.Add("Description");
        if (string.IsNullOrWhiteSpace(movie.ReleaseDate)) allMissing.Add("ReleaseDate");
        if (!hasDuration) allMissing.Add("Duration");
        if (!hasDirector) allMissing.Add("Director");
        if (!hasStudio) allMissing.Add("Studio");
        if (!hasPublisher) allMissing.Add("Publisher");
        if (!hasSeries) allMissing.Add("Series");
        if (!hasRating) allMissing.Add("Rating");
        if (!hasActors) allMissing.Add("Actors");
        if (!hasGenres) allMissing.Add("Genres");
        if (!hasPoster) allMissing.Add("Poster");
        if (!hasFanart) allMissing.Add("Fanart");
        if (!hasPreview) allMissing.Add("Preview");

        var requiredMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddIfEnabled(string fieldName, string healthKey)
        {
            if (allMissing.Contains(fieldName) && enabledSet.Contains(healthKey))
                requiredMissing.Add(fieldName);
        }

        AddIfEnabled("Title", "title");
        AddIfEnabled("Description", "description");
        AddIfEnabled("ReleaseDate", "releaseDate");
        AddIfEnabled("Duration", "duration");
        AddIfEnabled("Director", "director");
        AddIfEnabled("Studio", "studio");
        AddIfEnabled("Series", "series");
        AddIfEnabled("Actors", "actors");
        AddIfEnabled("Genres", "officialTags");
        if (includeImages)
        {
            AddIfEnabled("Poster", "poster");
            AddIfEnabled("Fanart", "fanart");
            AddIfEnabled("Preview", "preview");
        }

        return (movie, requiredMissing, allMissing, lockedMissingEnabledFields);
    }

    private async Task<long[]> ReadPendingTaskIdsAsync(int limit, CancellationToken token)
    {
        await using var conn = await OpenReadOnlyAsync(token).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id FROM Tasks
             WHERE TaskType='WebEnrich' AND Status='Pending' AND COALESCE(CancellationRequested,0)=0
             ORDER BY Id ASC
             LIMIT $limit
            """;
        cmd.Parameters.AddWithValueSafe("$limit", limit);
        var ids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            ids.Add(reader.GetInt64(0));
        return [.. ids];
    }

    private async Task<bool> TryClaimTaskAsync(long taskId, CancellationToken token)
    {
        bool claimed = false;
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Tasks
                   SET Status='Preparing', Stage='Preparing', Progress=5, UpdatedAt=$at
                 WHERE Id=$id AND TaskType='WebEnrich' AND Status='Pending' AND COALESCE(CancellationRequested,0)=0
                """;
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            claimed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }, token, maxAttempts: 4).ConfigureAwait(false);
        return claimed;
    }

    private async Task UpdateStageAsync(long taskId, string stage, double progress, CancellationToken token)
    {
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Tasks
                   SET Status=$stage, Stage=$stage, Progress=$progress, UpdatedAt=$at
                 WHERE Id=$id AND Status<>'Cancelled'
                """;
            cmd.Parameters.AddWithValueSafe("$stage", stage);
            cmd.Parameters.AddWithValueSafe("$progress", progress);
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, token, maxAttempts: 4).ConfigureAwait(false);
    }

    private async Task CompleteWithoutWriteAsync(long taskId, string status, string summary, string detail, CancellationToken token)
    {
        await logs.WriteAsync(taskId, status == "NoResult" ? "Warning" : "Info", detail, token).ConfigureAwait(false);
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Tasks
                   SET Status=$status, Stage=$status, Progress=100, CompletedItems=0,
                       ResultSummary=$summary, ErrorMessage=$detail, CompletedAt=$at, UpdatedAt=$at
                 WHERE Id=$id AND Status<>'Cancelled'
                """;
            cmd.Parameters.AddWithValueSafe("$status", status);
            cmd.Parameters.AddWithValueSafe("$summary", summary);
            cmd.Parameters.AddWithValueSafe("$detail", status == "Completed" ? DBNull.Value : detail);
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);
        if (status is "Completed" or "NoResult")
            SmartOrganizationReader.Invalidate(databasePath);
    }

    private async Task FailTaskAsync(long taskId, string message, CancellationToken _)
    {
        string clean = ProviderSecretRedactor.Redact(message);
        try
        {
            await logs.WriteAsync(taskId, "Error", clean, CancellationToken.None).ConfigureAwait(false);
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using var conn = await OpenWriteAsync().ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE Tasks
                       SET Status='Failed', Stage='Failed',
                           ErrorMessage=$err, ResultSummary='联网补缺失败', CompletedAt=$at, UpdatedAt=$at
                     WHERE Id=$id AND Status<>'Cancelled'
                    """;
                cmd.Parameters.AddWithValueSafe("$err", clean);
                cmd.Parameters.AddWithValueSafe("$at", Now());
                cmd.Parameters.AddWithValueSafe("$id", taskId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"Persist WebEnrich failure {taskId} failed: {err.Message}");
        }
    }

    private async Task CancelSilentAsync(long taskId)
    {
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await OpenWriteAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Tasks
                   SET Status='Cancelled', Stage='Cancelled', CancellationRequested=1,
                       ResultSummary='用户取消', CompletedAt=$at, UpdatedAt=$at
                 WHERE Id=$id AND Status NOT IN ('Completed','Failed','NoResult','Cancelled')
                """;
            cmd.Parameters.AddWithValueSafe("$at", Now());
            cmd.Parameters.AddWithValueSafe("$id", taskId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, CancellationToken.None, maxAttempts: 4).ConfigureAwait(false);
    }

    private Task<SqliteConnection> OpenWriteAsync() =>
        SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, CancellationToken.None);

    private Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken token) =>
        SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
}
