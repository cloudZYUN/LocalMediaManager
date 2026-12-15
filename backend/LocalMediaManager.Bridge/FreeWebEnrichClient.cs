using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public enum FreeHtmlPageStatus
{
    Ok,
    BlockedOrChallenge,
    TransientError,
    NotFound,
    WrongCode,
}

public sealed record FreeHtmlPageOutcome(
    FreeHtmlPageStatus Status,
    Crawl4AiExtractedMovie? Data,
    bool LooksJsRendered = false,
    string? Reason = null,
    bool HasMediaContext = false);

public sealed record FreeDirectLookupHit(
    string SiteName,
    string SourceUrl,
    Crawl4AiExtractedMovie Data);

/// <summary>
/// Tier 1 (official websites / public JSON APIs) and Tier 2 (public search engines + static HTML/JSON-LD scraping)
/// for zero-credit web metadata & preview enrichment without extra containers or anti-bot bypasses.
/// </summary>
public sealed class FreeWebEnrichClient(
    Func<int, ProviderNetworkSettingsDto?, HttpClient>? clientFactory = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int RequestTimeoutSeconds = 8;

    private readonly Func<int, ProviderNetworkSettingsDto?, HttpClient> createClient =
        clientFactory ?? ((timeoutSeconds, network) => ProviderHttpClients.Create(timeoutSeconds, network));
    private readonly Func<TimeSpan, CancellationToken, Task> delay =
        delayAsync ?? ((d, ct) => Task.Delay(d, ct));
    private readonly TimeSpan searchSpacing = delayAsync is null ? TimeSpan.FromMilliseconds(600) : TimeSpan.Zero;
    private readonly SemaphoreSlim searchGate = new(1, 1);
    private DateTimeOffset lastSearchAt = DateTimeOffset.MinValue;

    internal static bool IsBlockedOrChallenge(HttpStatusCode status, HttpResponseHeaders? headers, string? bodySample)
    {
        if (status is HttpStatusCode.Forbidden or (HttpStatusCode)429 or HttpStatusCode.ServiceUnavailable)
            return true;
        if (headers is not null
            && headers.TryGetValues("cf-mitigated", out IEnumerable<string>? cf)
            && cf.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (string.IsNullOrWhiteSpace(bodySample))
            return false;

        string sample = bodySample.Length > 24_000 ? bodySample[..24_000] : bodySample;
        return sample.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || sample.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase)
            || sample.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase)
            || sample.Contains("hcaptcha", StringComparison.OrdinalIgnoreCase)
            || sample.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase)
            || sample.Contains("verify you are human", StringComparison.OrdinalIgnoreCase)
            || sample.Contains("unusual traffic", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool LooksJsRenderedShell(string html, Crawl4AiExtractedMovie extracted)
    {
        if (!string.IsNullOrWhiteSpace(extracted.Title)
            || !string.IsNullOrWhiteSpace(extracted.Description)
            || extracted.Actors.Count > 0
            || extracted.Genres.Count > 0
            || !string.IsNullOrWhiteSpace(extracted.Studio)
            || !string.IsNullOrWhiteSpace(extracted.Publisher)
            || extracted.PreviewUrls.Count > 0)
            return false;

        if (string.IsNullOrWhiteSpace(html)) return false;
        string lower = html.Length > 16_000 ? html[..16_000].ToLowerInvariant() : html.ToLowerInvariant();
        if (lower.Contains("<div id=\"app\"></div>", StringComparison.Ordinal)
            || lower.Contains("<div id=\"root\"></div>", StringComparison.Ordinal)
            || lower.Contains("<div id=\"__next\"></div>", StringComparison.Ordinal)
            || lower.Contains("please enable javascript", StringComparison.Ordinal)
            || lower.Contains("enable javascript to run", StringComparison.Ordinal))
            return true;

        string plainText = NormalizeSpace(Regex.Replace(html, "<script[^>]*>.*?</script>|<style[^>]*>.*?</style>|<[^>]+>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline));
        return plainText.Length < 120;
    }

    internal static bool HasMediaPageContext(string html, Uri? pageUri, Crawl4AiExtractedMovie extracted)
    {
        if (pageUri is not null && Crawl4AiWebEnrichService.IsKnownMediaMetadataHost(pageUri.Host))
            return true;

        if (extracted.Actors.Count > 0
            || !string.IsNullOrWhiteSpace(extracted.Director)
            || extracted.RuntimeMinutes.HasValue)
            return true;

        if (string.IsNullOrWhiteSpace(html))
            return false;

        string[] mediaIndicators =
        [
            "出演女優", "女优", "収録時間", "サンプル動画", "サンプル画像", "動画配信", "AV女優",
            "アダルト", "DVD", "Blu-ray", "VideoObject", "actress", "jav", "uncensored",
            "censored", "剧照", "作品番号", "影片",
        ];
        // "jav" must be a standalone token so ordinary "javascript" markup is not mistaken for media context.
        bool ContainsMediaIndicator(string indicator) =>
            indicator is "jav"
                ? Regex.IsMatch(html, @"(?<![A-Za-z0-9])jav(?![A-Za-z0-9])", RegexOptions.IgnoreCase)
                : html.Contains(indicator, StringComparison.OrdinalIgnoreCase);
        return mediaIndicators.Any(ContainsMediaIndicator);
    }

    internal static bool LooksLikeNonMediaEcommercePage(string html, Uri? pageUri, Crawl4AiExtractedMovie extracted)
    {
        if (HasMediaPageContext(html, pageUri, extracted))
            return false;

        if (pageUri is not null && Crawl4AiWebEnrichService.IsSpamOrRedirectHost(pageUri.Host))
            return true;

        if (string.IsNullOrWhiteSpace(html))
            return false;

        bool hasProductType = Regex.IsMatch(
            html,
            @"""@type""\s*:\s*(?:""Product""|\[[^\]]*""Product""[^\]]*\])",
            RegexOptions.IgnoreCase);
        bool hasVideoType = html.Contains("VideoObject", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(html, @"""Movie""", RegexOptions.IgnoreCase);
        if (hasProductType && !hasVideoType)
            return true;

        string[] ecommerceMarkers =
        [
            "カートに入れる", "買い物かご", "お買い物ガイド", "特定商取引法", "add to cart",
            "shopping cart", "shopify", "woocommerce", "makeshop", "ec-cube", "futureshop",
        ];
        if (ecommerceMarkers.Any(marker => html.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return true;

        string[] productSpecTerms =
        [
            "送料無料", "税込", "サイズ感", "ヒール高さ", "アッパー", "牛革", "本革", "レザーソール",
            "セメント製法", "生産国", "ウィズ", "プレーントゥ", "シューズ", "スニーカー", "革靴",
            "靴幅", "履き心地", "在庫あり", "返品・交換", "配送について", "素材：", "素材:",
            "サイズ：", "サイズ:",
        ];
        int specMatches = productSpecTerms
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(term => html.Contains(term, StringComparison.OrdinalIgnoreCase));
        return specMatches >= 2;
    }

    public async Task TryDirectLookupAsync(
        string normalizedCode,
        IReadOnlySet<string> missingFields,
        ProviderNetworkSettingsDto? network,
        Func<FreeDirectLookupHit, Task<bool>> onHitAsync,
        Func<string, Task>? logInfoAsync,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(normalizedCode)) return;
        string upper = normalizedCode.Trim().ToUpperInvariant();

        // 1. HEYZO
        Match heyzo = Regex.Match(upper, @"^HEYZO-(\d{4})$", RegexOptions.CultureInvariant);
        if (heyzo.Success)
        {
            FreeDirectLookupHit? hit = await LookupHeyzoAsync(upper, heyzo.Groups[1].Value, missingFields.Contains("Preview"), network, cancellationToken).ConfigureAwait(false);
            if (hit is not null)
                await onHitAsync(hit).ConfigureAwait(false);
            else if (logInfoAsync is not null)
                await logInfoAsync("HEYZO 官网直连未返回可用字段，将转向公开搜索。").ConfigureAwait(false);
            return;
        }

        // 2. 1Pondo / 10Musume / Pacopacomama public JSON APIs
        Match dateUncensored = Regex.Match(upper, @"^(1PONDO|10MUSUME|PACO)-(\d{6}[_-]\d{2,3})$", RegexOptions.CultureInvariant);
        if (dateUncensored.Success)
        {
            string family = dateUncensored.Groups[1].Value;
            string movieId = dateUncensored.Groups[2].Value;
            (string host, string studioName, string siteLabel) = family switch
            {
                "1PONDO" => ("www.1pondo.tv", "一本道", "一本道官网 JSON"),
                "10MUSUME" => ("www.10musume.com", "天然むすめ", "天然むすめ官网 JSON"),
                _ => ("www.pacopacomama.com", "パコパコママ", "Pacopacomama 官网 JSON"),
            };
            FreeDirectLookupHit? hit = await LookupDugaStyleJsonSiteAsync(
                upper, movieId, host, studioName, siteLabel, missingFields.Contains("Preview"), network, cancellationToken).ConfigureAwait(false);
            if (hit is not null)
                await onHitAsync(hit).ConfigureAwait(false);
            else if (logInfoAsync is not null)
                await logInfoAsync($"{siteLabel} 未返回可用字段，将转向公开搜索。").ConfigureAwait(false);
            return;
        }

        // 3. Caribbeancom (prefixed CARIB-052721-001 or bare 052721-001 with '-')
        Match carib = Regex.Match(upper, @"^(?:CARIB-)?(\d{6}-\d{3})$", RegexOptions.CultureInvariant);
        if (carib.Success)
        {
            FreeDirectLookupHit? hit = await LookupCaribbeancomAsync(upper, carib.Groups[1].Value, network, cancellationToken).ConfigureAwait(false);
            if (hit is not null)
                await onHitAsync(hit).ConfigureAwait(false);
            return;
        }

        // 3b. Bare underscore uncensored date codes: DDMMYY_NNN (1Pondo / Pacopacomama) or DDMMYY_NN (10Musume)
        Match bareUnderscore3 = Regex.Match(upper, @"^(\d{6}_\d{3})$", RegexOptions.CultureInvariant);
        if (bareUnderscore3.Success)
        {
            string movieId = bareUnderscore3.Groups[1].Value;
            foreach ((string host, string studioName, string siteLabel) in new[]
            {
                ("www.1pondo.tv", "一本道", "一本道官网 JSON"),
                ("www.pacopacomama.com", "パコパコママ", "Pacopacomama 官网 JSON"),
            })
            {
                FreeDirectLookupHit? hit = await LookupDugaStyleJsonSiteAsync(
                    upper, movieId, host, studioName, siteLabel, missingFields.Contains("Preview"), network, cancellationToken).ConfigureAwait(false);
                if (hit is not null)
                {
                    await onHitAsync(hit).ConfigureAwait(false);
                    return;
                }
            }
            return;
        }
        Match bareUnderscore2 = Regex.Match(upper, @"^(\d{6}_\d{2})$", RegexOptions.CultureInvariant);
        if (bareUnderscore2.Success)
        {
            FreeDirectLookupHit? hit = await LookupDugaStyleJsonSiteAsync(
                upper, bareUnderscore2.Groups[1].Value, "www.10musume.com", "天然むすめ", "天然むすめ官网 JSON", missingFields.Contains("Preview"), network, cancellationToken).ConfigureAwait(false);
            if (hit is not null)
                await onHitAsync(hit).ConfigureAwait(false);
            return;
        }

        // 4. FC2-PPV / FC2-xxx
        Match fc2 = Regex.Match(upper, @"^FC2(?:[-\s]?PPV)?[-\s]?0*(\d{4,10})(?:-[A-Z0-9]+)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (fc2.Success)
        {
            string digits = fc2.Groups[1].Value;
            foreach ((string site, string url) in new[]
            {
                ("FC2PPVDB", $"https://fc2ppvdb.com/articles/{digits}"),
                ("FC2 官网", $"https://adult.contents.fc2.com/article/{digits}/"),
            })
            {
                FreeHtmlPageOutcome outcome = await FetchAndParseHtmlPageAsync(url, upper, network, cancellationToken).ConfigureAwait(false);
                if (outcome.Status == FreeHtmlPageStatus.Ok && outcome.Data is not null)
                {
                    bool keepGoing = await onHitAsync(new(site, url, outcome.Data)).ConfigureAwait(false);
                    if (!keepGoing) return;
                }
            }
            return;
        }

        // 5. Standard censored codes: r18.dev 2-step public JSON -> avbase.net HTML fallback
        if (upper.StartsWith("HEYDOUGA-", StringComparison.Ordinal))
            return;

        FreeDirectLookupHit? r18Hit = await LookupR18DevAsync(upper, missingFields.Contains("Preview"), network, cancellationToken).ConfigureAwait(false);
        if (r18Hit is not null)
        {
            bool keepGoing = await onHitAsync(r18Hit).ConfigureAwait(false);
            if (!keepGoing) return;
        }

        string avbaseUrl = $"https://www.avbase.net/works/{Uri.EscapeDataString(upper)}";
        FreeHtmlPageOutcome avbaseOutcome = await FetchAndParseHtmlPageAsync(avbaseUrl, upper, network, cancellationToken).ConfigureAwait(false);
        if (avbaseOutcome.Status == FreeHtmlPageStatus.Ok && avbaseOutcome.Data is not null)
        {
            await onHitAsync(new("AVBase", avbaseUrl, avbaseOutcome.Data)).ConfigureAwait(false);
        }
    }

    public async Task<Crawl4AiSearchResult> SearchPublicWebAsync(
        string primaryQuery,
        string normalizedCode,
        IReadOnlySet<string> requiredMissing,
        ProviderNetworkSettingsDto? network,
        Func<string, Task>? logInfoAsync,
        CancellationToken cancellationToken)
    {
        var allRows = new List<Crawl4AiSearchRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(IEnumerable<Crawl4AiSearchRow> rows)
        {
            foreach (Crawl4AiSearchRow row in rows)
            {
                string key = row.Url.Trim().TrimEnd('/');
                if (seen.Add(key))
                    allRows.Add(row);
            }
        }

        async Task<bool> QueryEnginesAsync(string query)
        {
            bool anyEngineReachable = false;
            foreach ((string engineName, string endpoint, Func<string, IReadOnlyList<Crawl4AiSearchRow>> parser) in new[]
            {
                ("DuckDuckGo", $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}&kl=jp-jp&kp=-2", (Func<string, IReadOnlyList<Crawl4AiSearchRow>>)ParseDuckDuckGoHtml),
                ("Yahoo! Japan", $"https://search.yahoo.co.jp/search?p={Uri.EscapeDataString(query)}&ei=UTF-8", (Func<string, IReadOnlyList<Crawl4AiSearchRow>>)ParseYahooJapanHtml),
                ("Bing", $"https://www.bing.com/search?q={Uri.EscapeDataString(query)}&setlang=ja-JP&adlt=off", (Func<string, IReadOnlyList<Crawl4AiSearchRow>>)ParseBingHtml),
            })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await AcquireSearchSlotAsync(cancellationToken).ConfigureAwait(false);
                    (HttpStatusCode status, HttpResponseHeaders? headers, string html) = await FetchTextAsync(
                        endpoint, referer: null, network, accept: "text/html,application/xhtml+xml,*/*;q=0.8", acceptLanguage: "ja,zh-CN;q=0.9,en;q=0.8", cancellationToken).ConfigureAwait(false);
                    if (status == HttpStatusCode.NotFound || IsBlockedOrChallenge(status, headers, html))
                    {
                        if (logInfoAsync is not null)
                            await logInfoAsync($"{engineName} 搜索受限或不可达（HTTP {(int)status}），已跳过。").ConfigureAwait(false);
                        continue;
                    }
                    if ((int)status >= 400)
                        continue;

                    anyEngineReachable = true;
                    Collect(parser(html));
                    if (Crawl4AiWebEnrichService.RankSearchRows(allRows, normalizedCode, requiredMissing).Length >= 12)
                        break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Skip unreachable public engine and continue to the next engine.
                }
            }
            return anyEngineReachable;
        }

        bool firstRoundReachable = await QueryEnginesAsync(primaryQuery).ConfigureAwait(false);
        if (!firstRoundReachable && allRows.Count == 0)
            return new([], null, null, null);
        if (Crawl4AiWebEnrichService.RankSearchRows(allRows, normalizedCode, requiredMissing).Length < 6
            && !primaryQuery.Equals(normalizedCode, StringComparison.OrdinalIgnoreCase)
            && !Crawl4AiWebEnrichService.IsAmbiguousShortCode(normalizedCode))
        {
            await QueryEnginesAsync(normalizedCode).ConfigureAwait(false);
        }
        if (Crawl4AiWebEnrichService.RankSearchRows(allRows, normalizedCode, requiredMissing).Length < 6
            && Crawl4AiWebEnrichService.TryGetFc2Digits(normalizedCode, out string fc2Digits))
        {
            await QueryEnginesAsync($"FC2 {fc2Digits}").ConfigureAwait(false);
            if (Crawl4AiWebEnrichService.RankSearchRows(allRows, normalizedCode, requiredMissing).Length < 6)
                await QueryEnginesAsync($"FC2-{fc2Digits}").ConfigureAwait(false);
            if (Crawl4AiWebEnrichService.RankSearchRows(allRows, normalizedCode, requiredMissing).Length < 6)
                await QueryEnginesAsync($"FC2PPV {fc2Digits}").ConfigureAwait(false);
        }

        Crawl4AiSearchRow[] ranked = Crawl4AiWebEnrichService.RankSearchRows(allRows, normalizedCode, requiredMissing);
        return new(ranked, null, null, null);
    }

    public async Task<FreeHtmlPageOutcome> FetchAndParseHtmlPageAsync(
        string url,
        string normalizedCode,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? pageUri) || pageUri.Scheme is not ("http" or "https"))
            return new(FreeHtmlPageStatus.NotFound, null, false, "无效 URL");

        try
        {
            string referer = $"{pageUri.Scheme}://{pageUri.Host}/";
            (HttpStatusCode status, HttpResponseHeaders? headers, string html) = await FetchTextAsync(
                url, referer, network, "text/html,application/xhtml+xml,*/*;q=0.8", "ja,zh-CN;q=0.9,en;q=0.8", cancellationToken).ConfigureAwait(false);

            if (status == HttpStatusCode.NotFound || status == HttpStatusCode.Gone)
                return new(FreeHtmlPageStatus.NotFound, null, false, $"HTTP {(int)status}");
            if (IsBlockedOrChallenge(status, headers, html))
                return new(FreeHtmlPageStatus.BlockedOrChallenge, null, false, $"HTTP {(int)status} / 反爬或人机验证页");
            if ((int)status >= 500)
                return new(FreeHtmlPageStatus.TransientError, null, false, $"HTTP {(int)status}");
            if ((int)status >= 400)
                return new(FreeHtmlPageStatus.NotFound, null, false, $"HTTP {(int)status}");

            if (string.IsNullOrWhiteSpace(html))
                return new(FreeHtmlPageStatus.NotFound, null, false, "空响应");

            Crawl4AiExtractedMovie extracted = ParseHtmlDocument(html, pageUri, normalizedCode);
            bool looksJs = LooksJsRenderedShell(html, extracted);
            if (!looksJs && !PageMentionsCode(html, extracted.Code, pageUri, normalizedCode))
                return new(FreeHtmlPageStatus.WrongCode, null, false, "页面正文未包含目标番号");
            if (!looksJs && LooksLikeNonMediaEcommercePage(html, pageUri, extracted))
                return new(FreeHtmlPageStatus.WrongCode, null, false, "页面疑似电商商品页而非影视作品");

            return new(FreeHtmlPageStatus.Ok, extracted, looksJs, HasMediaContext: HasMediaPageContext(html, pageUri, extracted));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            return new(FreeHtmlPageStatus.TransientError, null, false, ex.Message);
        }
    }

    private async Task<FreeDirectLookupHit?> LookupHeyzoAsync(
        string normalizedCode,
        string digits,
        bool wantsPreview,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken)
    {
        string pageUrl = $"https://www.heyzo.com/moviepages/{digits}/index.html";
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri))
            return null;

        HttpStatusCode status;
        HttpResponseHeaders? headers;
        string html;
        try
        {
            (status, headers, html) = await FetchTextAsync(
                pageUrl, "https://www.heyzo.com/", network, "text/html,application/xhtml+xml,*/*;q=0.8", "ja,zh-CN;q=0.9,en;q=0.8", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }

        if (status != HttpStatusCode.OK || IsBlockedOrChallenge(status, headers, html) || string.IsNullOrWhiteSpace(html))
            return null;

        Crawl4AiExtractedMovie parsed = ParseHtmlDocument(html, pageUri, normalizedCode);
        var previews = new List<string>(parsed.PreviewUrls);
        var seenPreviews = new HashSet<string>(previews, StringComparer.OrdinalIgnoreCase);

        void CollectHeyzoGalleryFromHtml(string docHtml)
        {
            foreach (Match m in Regex.Matches(docHtml, @"(?:https?:)?//[^\s""'<>]*/contents/\d+/" + Regex.Escape(digits) + @"/gallery/(?:thumbnail_)?\d+\.(?:jpe?g|png|webp)|/contents/\d+/" + Regex.Escape(digits) + @"/gallery/(?:thumbnail_)?\d+\.(?:jpe?g|png|webp)", RegexOptions.IgnoreCase))
            {
                string raw = m.Value;
                if (raw.StartsWith("//", StringComparison.Ordinal)) raw = "https:" + raw;
                else if (raw.StartsWith("/", StringComparison.Ordinal)) raw = "https://www.heyzo.com" + raw;
                raw = Regex.Replace(raw, @"/thumbnail_(\d+\.(?:jpe?g|png|webp))$", "/$1", RegexOptions.IgnoreCase);
                if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? abs)
                    && Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl(abs.ToString(), parsed.PosterUrl, parsed.FanartUrl)
                    && seenPreviews.Add(abs.ToString()))
                {
                    previews.Add(abs.ToString());
                }
            }
        }

        CollectHeyzoGalleryFromHtml(html);

        if (wantsPreview && previews.Count == 0)
        {
            try
            {
                string galleryPage = $"https://www.heyzo.com/moviepages/{digits}/gallery.html";
                (HttpStatusCode gStatus, HttpResponseHeaders? gHeaders, string gHtml) = await FetchTextAsync(
                    galleryPage, pageUrl, network, "text/html,application/xhtml+xml,*/*;q=0.8", "ja,zh-CN;q=0.9,en;q=0.8", cancellationToken).ConfigureAwait(false);
                if (gStatus == HttpStatusCode.OK && !IsBlockedOrChallenge(gStatus, gHeaders, gHtml))
                    CollectHeyzoGalleryFromHtml(gHtml);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }

        if (wantsPreview && previews.Count == 0)
        {
            for (int n = 1; n <= 12; n++)
            {
                string candidate = $"https://www.heyzo.com/contents/3000/{digits}/gallery/{n:000}.jpg";
                bool exists = await HeadExistsAsync(candidate, pageUrl, network, cancellationToken).ConfigureAwait(false);
                if (!exists) break;
                if (seenPreviews.Add(candidate)) previews.Add(candidate);
            }
        }

        string? poster = parsed.PosterUrl ?? $"https://www.heyzo.com/contents/3000/{digits}/images/player_thumbnail.jpg";
        string? fanart = parsed.FanartUrl ?? poster;
        Crawl4AiExtractedMovie final = parsed with
        {
            Studio = string.IsNullOrWhiteSpace(parsed.Studio) ? "HEYZO" : parsed.Studio,
            PosterUrl = poster,
            FanartUrl = fanart,
            PreviewUrls = previews.Take(12).ToArray(),
        };
        return new("HEYZO 官网", pageUrl, final);
    }

    private async Task<FreeDirectLookupHit?> LookupDugaStyleJsonSiteAsync(
        string normalizedCode,
        string movieId,
        string host,
        string studioName,
        string siteLabel,
        bool wantsPreview,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken)
    {
        string detailUrl = $"https://{host}/dyn/phpauto/movie_details/movie_id/{Uri.EscapeDataString(movieId)}.json";
        string sourceUrl = $"https://{host}/movies/{Uri.EscapeDataString(movieId)}/";
        string body;
        HttpStatusCode status;
        HttpResponseHeaders? headers;
        try
        {
            (status, headers, body) = await FetchTextAsync(
                detailUrl, sourceUrl, network, "application/json,*/*;q=0.8", "ja,en;q=0.8", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }

        if (status != HttpStatusCode.OK || IsBlockedOrChallenge(status, headers, body) || string.IsNullOrWhiteSpace(body))
            return null;

        using JsonDocument? doc = TryParseJson(body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        JsonElement root = doc.RootElement;

        string? title = JsonStr(root, "Title");
        string? desc = JsonStr(root, "Desc");
        string? release = NormalizeReleaseDate(JsonStr(root, "Release"));
        int? durationSec = JsonInt(root, "Duration");
        int? runtimeMinutes = durationSec is > 0 ? Math.Max(1, (int)Math.Round(durationSec.Value / 60.0)) : null;
        string? series = JsonStr(root, "Series");
        decimal? rating = MetadataRatingNormalizer.NormalizeToTenPoint(JsonDecimal(root, "AvgRating"), fivePointScale: true);
        IReadOnlyList<string> actors = JsonStrings(root, "ActressesJa", "Actresses");
        IReadOnlyList<string> genres = JsonStrings(root, "UCNAME", "Genres");

        Uri? pageUri = Uri.TryCreate(sourceUrl, UriKind.Absolute, out Uri? u) ? u : null;
        string? poster = ResolveHttpUrl(pageUri, JsonStr(root, "MovieThumb") ?? JsonStr(root, "ThumbHigh"));
        string? fanart = ResolveHttpUrl(pageUri, JsonStr(root, "ThumbHigh") ?? JsonStr(root, "MovieThumb"));

        var previews = new List<string>();
        if (wantsPreview)
        {
            string galleryUrl = $"https://{host}/dyn/dla/json/movie_gallery/{Uri.EscapeDataString(movieId)}.json";
            try
            {
                (HttpStatusCode gStatus, HttpResponseHeaders? gHeaders, string gBody) = await FetchTextAsync(
                    galleryUrl, sourceUrl, network, "application/json,*/*;q=0.8", "ja,en;q=0.8", cancellationToken).ConfigureAwait(false);
                if (gStatus == HttpStatusCode.OK && !IsBlockedOrChallenge(gStatus, gHeaders, gBody))
                {
                    using JsonDocument? gDoc = TryParseJson(gBody);
                    if (gDoc is not null && gDoc.RootElement.ValueKind == JsonValueKind.Object
                        && TryGetProp(gDoc.RootElement, "Rows", out JsonElement rows) && rows.ValueKind == JsonValueKind.Array)
                    {
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (JsonElement row in rows.EnumerateArray())
                        {
                            if (row.ValueKind != JsonValueKind.Object) continue;
                            if (TryGetProp(row, "Protected", out JsonElement prot) && prot.ValueKind == JsonValueKind.True)
                                continue;
                            string? img = JsonStr(row, "Img");
                            if (string.IsNullOrWhiteSpace(img)) continue;
                            string resolved = img.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                ? img
                                : $"https://{host}/dyn/dla/images/{img.TrimStart('/')}";
                            if (seen.Add(resolved))
                            {
                                previews.Add(resolved);
                                if (previews.Count >= 12) break;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }

        var movie = new Crawl4AiExtractedMovie(
            normalizedCode, title, null, desc, release, runtimeMinutes,
            null, studioName, null, series, actors, genres,
            poster, fanart, previews, null, null, rating, durationSec);
        return new(siteLabel, sourceUrl, movie);
    }

    private async Task<FreeDirectLookupHit?> LookupCaribbeancomAsync(
        string normalizedCode,
        string movieId,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken)
    {
        string url = $"https://www.caribbeancom.com/moviepages/{Uri.EscapeDataString(movieId)}/index.html";
        FreeHtmlPageOutcome outcome = await FetchAndParseHtmlPageAsync(url, normalizedCode, network, cancellationToken).ConfigureAwait(false);
        if (outcome.Status != FreeHtmlPageStatus.Ok || outcome.Data is null)
            return null;

        Crawl4AiExtractedMovie data = outcome.Data with
        {
            Studio = string.IsNullOrWhiteSpace(outcome.Data.Studio) ? "カリビアンコム" : outcome.Data.Studio,
        };
        return new("Caribbeancom 官网", url, data);
    }

    private async Task<FreeDirectLookupHit?> LookupR18DevAsync(
        string normalizedCode,
        bool wantsPreview,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken)
    {
        string lookupUrl = $"https://r18.dev/videos/vod/movies/detail/-/dvd_id={Uri.EscapeDataString(normalizedCode)}/json";
        HttpStatusCode lStatus;
        HttpResponseHeaders? lHeaders;
        string lBody;
        try
        {
            (lStatus, lHeaders, lBody) = await FetchTextAsync(
                lookupUrl, "https://r18.dev/", network, "application/json,*/*;q=0.8", "ja,en;q=0.8", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }

        if (lStatus != HttpStatusCode.OK || IsBlockedOrChallenge(lStatus, lHeaders, lBody) || string.IsNullOrWhiteSpace(lBody))
            return null;

        using JsonDocument? lookupDoc = TryParseJson(lBody);
        if (lookupDoc is null || lookupDoc.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        string? contentId = JsonStr(lookupDoc.RootElement, "content_id");
        if (string.IsNullOrWhiteSpace(contentId))
            return null;

        string combinedUrl = $"https://r18.dev/videos/vod/movies/detail/-/combined={Uri.EscapeDataString(contentId)}/json";
        string sourceUrl = $"https://r18.dev/videos/vod/movies/detail/-/combined={Uri.EscapeDataString(contentId)}/";
        HttpStatusCode cStatus;
        HttpResponseHeaders? cHeaders;
        string cBody;
        try
        {
            (cStatus, cHeaders, cBody) = await FetchTextAsync(
                combinedUrl, "https://r18.dev/", network, "application/json,*/*;q=0.8", "ja,en;q=0.8", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }

        if (cStatus != HttpStatusCode.OK || IsBlockedOrChallenge(cStatus, cHeaders, cBody) || string.IsNullOrWhiteSpace(cBody))
            return null;

        using JsonDocument? combinedDoc = TryParseJson(cBody);
        if (combinedDoc is null || combinedDoc.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        JsonElement root = combinedDoc.RootElement;

        string? dvdId = JsonStr(root, "dvd_id");
        if (!string.IsNullOrWhiteSpace(dvdId) && !Crawl4AiWebEnrichService.CodesEquivalent(normalizedCode, dvdId))
            return null;

        string? title = JsonStr(root, "title_ja") ?? JsonStr(root, "title_en");
        string? originalTitle = JsonStr(root, "title_ja");
        string? desc = JsonStr(root, "comment_ja") ?? JsonStr(root, "comment_en");
        string? release = NormalizeReleaseDate(JsonStr(root, "release_date"));
        int? runtime = JsonInt(root, "runtime_mins");
        string? studio = JsonStr(root, "maker_name_ja") ?? JsonStr(root, "maker_name_en");
        string? publisher = JsonStr(root, "label_name_ja") ?? JsonStr(root, "label_name_en");
        string? series = JsonStr(root, "series_name_ja") ?? JsonStr(root, "series_name_en");
        string? director = null;
        if (TryGetProp(root, "directors", out JsonElement directorsEl) && directorsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement d in directorsEl.EnumerateArray())
            {
                director = JsonStr(d, "name_kanji") ?? JsonStr(d, "name_kana") ?? JsonStr(d, "name_romaji");
                if (!string.IsNullOrWhiteSpace(director)) break;
            }
        }

        var actors = new List<string>();
        var seenActors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (TryGetProp(root, "actresses", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement a in actEl.EnumerateArray())
            {
                string? name = JsonStr(a, "name_kanji") ?? JsonStr(a, "name_kana") ?? JsonStr(a, "name_romaji");
                if (!string.IsNullOrWhiteSpace(name) && seenActors.Add(name))
                    actors.Add(name);
            }
        }

        var genres = new List<string>();
        var seenGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (TryGetProp(root, "categories", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement g in catEl.EnumerateArray())
            {
                string? name = JsonStr(g, "name_ja") ?? JsonStr(g, "name_en");
                if (!string.IsNullOrWhiteSpace(name) && seenGenres.Add(name))
                    genres.Add(name);
            }
        }

        Uri? pageUri = Uri.TryCreate(sourceUrl, UriKind.Absolute, out Uri? u) ? u : null;
        string? poster = ResolveHttpUrl(pageUri, JsonStr(root, "jacket_thumb_url") ?? JsonStr(root, "jacket_full_url"));
        string? fanart = ResolveHttpUrl(pageUri, JsonStr(root, "jacket_full_url") ?? JsonStr(root, "jacket_thumb_url"));

        var previews = new List<string>();
        if (wantsPreview && TryGetProp(root, "gallery", out JsonElement galleryEl) && galleryEl.ValueKind == JsonValueKind.Array)
        {
            var seenGallery = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement g in galleryEl.EnumerateArray())
            {
                string? rawImg = g.ValueKind == JsonValueKind.String
                    ? g.GetString()
                    : (JsonStr(g, "image_full") ?? JsonStr(g, "image_thumb"));
                string? resolved = ResolveHttpUrl(pageUri, rawImg);
                if (!string.IsNullOrWhiteSpace(resolved) && seenGallery.Add(resolved))
                {
                    previews.Add(resolved);
                    if (previews.Count >= 12) break;
                }
            }
        }

        decimal? rawRating = JsonDecimal(root, "review_avg") ?? JsonDecimal(root, "rating");
        decimal? rating = MetadataRatingNormalizer.NormalizeToTenPoint(rawRating, fivePointScale: true);

        var data = new Crawl4AiExtractedMovie(
            normalizedCode, title, originalTitle, desc, release, runtime,
            director, studio, publisher, series, actors, genres,
            poster, fanart, previews, null, null, rating);
        return new("R18.dev", sourceUrl, data);
    }

    internal static IReadOnlyList<Crawl4AiSearchRow> ParseDuckDuckGoHtml(string html)
    {
        var rows = new List<Crawl4AiSearchRow>();
        if (string.IsNullOrWhiteSpace(html)) return rows;

        MatchCollection links = Regex.Matches(
            html,
            @"<a\b[^>]*\bclass\s*=\s*[""'][^""']*\bresult__a\b[^""']*[""'][^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        MatchCollection snippets = Regex.Matches(
            html,
            @"<(?:a|div|span)\b[^>]*\bclass\s*=\s*[""'][^""']*\bresult__snippet\b[^""']*[""'][^>]*>(.*?)</(?:a|div|span)>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        for (int i = 0; i < links.Count; i++)
        {
            string rawHref = WebUtility.HtmlDecode(links[i].Groups[1].Value);
            string? resolved = UnwrapDuckDuckGoUrl(rawHref);
            if (string.IsNullOrWhiteSpace(resolved) || !Uri.TryCreate(resolved, UriKind.Absolute, out Uri? uri))
                continue;
            string title = CleanHtmlText(links[i].Groups[2].Value);
            string snippet = i < snippets.Count ? CleanHtmlText(snippets[i].Groups[1].Value) : "";
            rows.Add(new(uri.ToString(), title, snippet, uri.Host));
        }
        return rows;
    }

    internal static IReadOnlyList<Crawl4AiSearchRow> ParseYahooJapanHtml(string html)
    {
        var rows = new List<Crawl4AiSearchRow>();
        if (string.IsNullOrWhiteSpace(html)) return rows;

        MatchCollection cards = Regex.Matches(
            html,
            @"<div\b[^>]*\bclass\s*=\s*[""'][^""']*\bsw-CardBase\b[^""']*[""'][^>]*>(.*?)</div>\s*</div>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (cards.Count > 0)
        {
            foreach (Match card in cards)
            {
                Match a = Regex.Match(card.Value, @"<a\b[^>]*\bhref\s*=\s*[""'](https?://[^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (!a.Success) continue;
                string href = WebUtility.HtmlDecode(a.Groups[1].Value);
                if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri) || uri.Host.Contains("yahoo.co.jp", StringComparison.OrdinalIgnoreCase))
                    continue;
                string title = CleanHtmlText(a.Groups[2].Value);
                string snippet = CleanHtmlText(Regex.Replace(card.Value, @"<h3[^>]*>.*?</h3>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline));
                rows.Add(new(uri.ToString(), title, snippet, uri.Host));
            }
        }
        if (rows.Count > 0) return rows;

        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*\bhref\s*=\s*[""'](https?://[^""']+)[""'][^>]*>\s*<h3[^>]*>(.*?)</h3>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            string href = WebUtility.HtmlDecode(m.Groups[1].Value);
            if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri) || uri.Host.Contains("yahoo.co.jp", StringComparison.OrdinalIgnoreCase))
                continue;
            rows.Add(new(uri.ToString(), CleanHtmlText(m.Groups[2].Value), "", uri.Host));
        }
        return rows;
    }

    internal static IReadOnlyList<Crawl4AiSearchRow> ParseBingHtml(string html)
    {
        var rows = new List<Crawl4AiSearchRow>();
        if (string.IsNullOrWhiteSpace(html)) return rows;

        foreach (Match block in Regex.Matches(html, @"<li\b[^>]*\bclass\s*=\s*[""'][^""']*\bb_algo\b[^""']*[""'][^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            Match link = Regex.Match(block.Groups[1].Value, @"<h2[^>]*>\s*<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!link.Success) continue;
            string? resolved = UnwrapBingUrl(WebUtility.HtmlDecode(link.Groups[1].Value));
            if (string.IsNullOrWhiteSpace(resolved) || !Uri.TryCreate(resolved, UriKind.Absolute, out Uri? uri))
                continue;
            if (uri.Host.EndsWith("bing.com", StringComparison.OrdinalIgnoreCase))
                continue;
            Match snip = Regex.Match(block.Groups[1].Value, @"<div\b[^>]*\bclass\s*=\s*[""'][^""']*\bb_caption\b[^""']*[""'][^>]*>.*?<p[^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            string snippet = snip.Success ? CleanHtmlText(snip.Groups[1].Value) : "";
            rows.Add(new(uri.ToString(), CleanHtmlText(link.Groups[2].Value), snippet, uri.Host));
        }
        return rows;
    }

    private static string? UnwrapDuckDuckGoUrl(string rawHref)
    {
        if (string.IsNullOrWhiteSpace(rawHref)) return null;
        if (rawHref.StartsWith("//", StringComparison.Ordinal)) rawHref = "https:" + rawHref;
        if (rawHref.StartsWith("/", StringComparison.Ordinal)) rawHref = "https://html.duckduckgo.com" + rawHref;
        if (!Uri.TryCreate(rawHref, UriKind.Absolute, out Uri? uri)) return null;
        if (uri.Host.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
        {
            string? uddg = ReadQueryParam(uri.Query, "uddg");
            if (!string.IsNullOrWhiteSpace(uddg))
            {
                string decoded = Uri.UnescapeDataString(uddg);
                if (Uri.TryCreate(decoded, UriKind.Absolute, out Uri? target) && target.Scheme is "http" or "https")
                    return target.ToString();
            }
            return null;
        }
        return uri.Scheme is "http" or "https" ? uri.ToString() : null;
    }

    private static string? UnwrapBingUrl(string rawHref)
    {
        if (string.IsNullOrWhiteSpace(rawHref)) return null;
        if (!Uri.TryCreate(rawHref, UriKind.Absolute, out Uri? uri)) return null;
        if (uri.Host.EndsWith("bing.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.StartsWith("/ck/a", StringComparison.OrdinalIgnoreCase))
        {
            string? uParam = ReadQueryParam(uri.Query, "u");
            if (!string.IsNullOrWhiteSpace(uParam) && uParam.StartsWith("a1", StringComparison.Ordinal))
            {
                string b64 = uParam[2..].Replace('-', '+').Replace('_', '/');
                int mod = b64.Length % 4;
                if (mod > 0) b64 += new string('=', 4 - mod);
                try
                {
                    string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    if (Uri.TryCreate(decoded, UriKind.Absolute, out Uri? target) && target.Scheme is "http" or "https")
                        return target.ToString();
                }
                catch { }
            }
            return null;
        }
        return uri.Scheme is "http" or "https" ? uri.ToString() : null;
    }

    private static string? ReadQueryParam(string query, string key)
    {
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (part[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
                return part[(eq + 1)..];
        }
        return null;
    }

    internal static Crawl4AiExtractedMovie ParseHtmlDocument(string html, Uri? pageUri, string normalizedCode)
    {
        string? mTitle = null;
        string? mOrigTitle = null;
        string? mDesc = null;
        string? mDate = null;
        int? mRuntime = null;
        string? mDirector = null;
        string? mStudio = null;
        string? mPublisher = null;
        string? mSeries = null;
        decimal? mRating = null;
        string? mPoster = null;
        string? mFanart = null;
        var actors = new List<string>();
        var genres = new List<string>();
        var rawPreviews = new List<string>();
        var seenActors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddActor(string? val) { string s = (val ?? "").Trim(); if (!string.IsNullOrWhiteSpace(s) && seenActors.Add(s)) actors.Add(s); }
        void AddGenre(string? val) { string s = (val ?? "").Trim(); if (!string.IsNullOrWhiteSpace(s) && seenGenres.Add(s)) genres.Add(s); }

        // 1. JSON-LD blocks
        foreach (Match ld in Regex.Matches(html, @"<script\b[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            using JsonDocument? doc = TryParseJson(ld.Groups[1].Value.Trim());
            if (doc is null) continue;
            foreach (JsonElement node in EnumerateJsonLdNodes(doc.RootElement))
            {
                mTitle ??= JsonStr(node, "name") ?? JsonStr(node, "headline");
                mDesc ??= JsonStr(node, "description");
                mDate ??= NormalizeReleaseDate(JsonStr(node, "datePublished") ?? JsonStr(node, "uploadDate"));
                mRuntime ??= ParseIsoDurationMinutes(JsonStr(node, "duration"));
                if (TryGetProp(node, "actor", out JsonElement actorEl)) ExtractJsonLdNames(actorEl, AddActor);
                if (TryGetProp(node, "actors", out JsonElement actorsEl)) ExtractJsonLdNames(actorsEl, AddActor);
                if (TryGetProp(node, "director", out JsonElement dirEl)) mDirector ??= ExtractJsonLdFirstName(dirEl);
                if (TryGetProp(node, "productionCompany", out JsonElement makerEl)) mStudio ??= ExtractJsonLdFirstName(makerEl);
                if (TryGetProp(node, "publisher", out JsonElement pubEl)) mPublisher ??= ExtractJsonLdFirstName(pubEl);
                if (TryGetProp(node, "genre", out JsonElement genreEl)) ExtractJsonLdStrings(genreEl, AddGenre);
                if (TryGetProp(node, "image", out JsonElement imgEl))
                {
                    if (imgEl.ValueKind == JsonValueKind.String)
                    {
                        string? resolved = ResolveHttpUrl(pageUri, imgEl.GetString());
                        mPoster ??= resolved;
                        mFanart ??= resolved;
                    }
                    else if (imgEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in imgEl.EnumerateArray())
                        {
                            string? resolved = item.ValueKind == JsonValueKind.String ? ResolveHttpUrl(pageUri, item.GetString()) : ResolveHttpUrl(pageUri, JsonStr(item, "url"));
                            if (!string.IsNullOrWhiteSpace(resolved))
                            {
                                mPoster ??= resolved;
                                mFanart ??= resolved;
                                rawPreviews.Add(resolved);
                            }
                        }
                    }
                }
                if (mRating is null && TryGetProp(node, "aggregateRating", out JsonElement agg) && agg.ValueKind == JsonValueKind.Object)
                {
                    decimal? val = JsonDecimal(agg, "ratingValue");
                    decimal? best = JsonDecimal(agg, "bestRating");
                    bool fiveScale = best is null or <= 5m;
                    mRating = MetadataRatingNormalizer.NormalizeToTenPoint(val, fivePointScale: fiveScale);
                }
            }
        }

        // 2. Spec key/value rows: <th>..</th><td>..</td>, <dt>..</dt><dd>..</dd>, <span class="header">..</span>..</p>
        void ConsumeSpecPair(string rawLabel, string rawValHtml)
        {
            string label = CleanHtmlText(rawLabel).TrimEnd(':', '：', ' ');
            string valText = CleanHtmlText(rawValHtml);
            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(valText)) return;

            if (Regex.IsMatch(label, @"^(発売日|發行日期|发行日期|配信開始日|配信日|公開日|Release\s*Date)$", RegexOptions.IgnoreCase))
                mDate ??= NormalizeReleaseDate(valText);
            else if (Regex.IsMatch(label, @"^(収録時間|長度|长度|時間|时长|Runtime|Length)$", RegexOptions.IgnoreCase))
                mRuntime ??= ParseDurationMinutes(valText);
            else if (Regex.IsMatch(label, @"^(監督|導演|导演|Director)$", RegexOptions.IgnoreCase))
                mDirector ??= CleanEntityValue(valText);
            else if (Regex.IsMatch(label, @"^(メーカー|製作商|制作商|片商|厂商|販売者|出品者|Studio|Maker|Seller)$", RegexOptions.IgnoreCase))
                mStudio ??= CleanEntityValue(valText);
            else if (Regex.IsMatch(label, @"^(レーベル|發行商|发行商|Label|Publisher)$", RegexOptions.IgnoreCase))
                mPublisher ??= CleanEntityValue(valText);
            else if (Regex.IsMatch(label, @"^(シリーズ|系列|Series)$", RegexOptions.IgnoreCase))
                mSeries ??= CleanEntityValue(valText);
            else if (Regex.IsMatch(label, @"^(出演|出演女優|出演者|女優|演員|演员|Actress(?:es)?|Cast)$", RegexOptions.IgnoreCase))
            {
                foreach (string name in SplitAnchorOrListValues(rawValHtml, valText))
                    AddActor(name);
            }
            else if (Regex.IsMatch(label, @"^(ジャンル|類別|类别|標籤|标签|キーワード|Tags?|Genres?)$", RegexOptions.IgnoreCase))
            {
                foreach (string g in SplitAnchorOrListValues(rawValHtml, valText))
                    AddGenre(g);
            }
            else if (mRating is null && Regex.IsMatch(label, @"^(評価|評分|评分|平均評価|Rating|Score)$", RegexOptions.IgnoreCase))
            {
                Match rm = Regex.Match(valText, @"(\d+(?:\.\d+)?)\s*(?:/\s*(\d+(?:\.\d+)?))?");
                if (rm.Success && decimal.TryParse(rm.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal scoreVal))
                {
                    decimal maxScale = rm.Groups[2].Success && decimal.TryParse(rm.Groups[2].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedMax) ? parsedMax : 5m;
                    mRating = MetadataRatingNormalizer.NormalizeToTenPoint(scoreVal, fivePointScale: maxScale <= 5m);
                }
            }
        }

        foreach (Match tr in Regex.Matches(html, @"<t[hd][^>]*>(.*?)</t[hd]>\s*<td[^>]*>(.*?)</td>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            ConsumeSpecPair(tr.Groups[1].Value, tr.Groups[2].Value);
        foreach (Match dl in Regex.Matches(html, @"<dt[^>]*>(.*?)</dt>\s*<dd[^>]*>(.*?)</dd>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            ConsumeSpecPair(dl.Groups[1].Value, dl.Groups[2].Value);
        foreach (Match jav in Regex.Matches(html, @"<span[^>]*class\s*=\s*[""'][^""']*\bheader\b[^""']*[""'][^>]*>(.*?)</span>\s*(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            ConsumeSpecPair(jav.Groups[1].Value, jav.Groups[2].Value);

        // 3. Title / Description / OG Image fallbacks
        mTitle ??= ReadMetaContent(html, "og:title") ?? ExtractTagText(html, "h1") ?? ExtractTagText(html, "h3") ?? ExtractTagText(html, "title");
        if (!string.IsNullOrWhiteSpace(mTitle))
            mTitle = Regex.Replace(mTitle, @"\s*[-|｜]\s*(HEYZO|JAV.*|R18.*)$", "", RegexOptions.IgnoreCase).Trim();
        mDesc ??= ReadMetaContent(html, "og:description") ?? ReadMetaContent(html, "description");
        string? ogImage = ResolveHttpUrl(pageUri, ReadMetaContent(html, "og:image") ?? ReadMetaContent(html, "twitter:image"));
        if (!string.IsNullOrWhiteSpace(ogImage))
        {
            mPoster ??= ogImage;
            mFanart ??= ogImage;
        }

        // 4. Big cover & Gallery image links
        Match bigMatch = Regex.Match(html, @"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bbigImage\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>", RegexOptions.IgnoreCase);
        if (bigMatch.Success)
        {
            string? cover = ResolveHttpUrl(pageUri, WebUtility.HtmlDecode(bigMatch.Groups[1].Value));
            if (!string.IsNullOrWhiteSpace(cover)) { mPoster ??= cover; mFanart ??= cover; }
        }
        foreach (Match m in Regex.Matches(html, @"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bsample-box\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>", RegexOptions.IgnoreCase))
            rawPreviews.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*?\bhref\s*=\s*[""']([^""']+\.(?:jpe?g|png|webp)(?:\?[^""']*)?)[""'][^>]*>", RegexOptions.IgnoreCase))
            rawPreviews.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
        foreach (Match m in Regex.Matches(html, @"<img\b[^>]*?\b(?:data-src|data-original|data-lazy-src|src)\s*=\s*[""']([^""']+)[""'][^>]*>", RegexOptions.IgnoreCase))
            rawPreviews.Add(WebUtility.HtmlDecode(m.Groups[1].Value));

        var previews = new List<string>();
        var seenPreviews = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasLargeCap = rawPreviews.Any(c => c.Contains("cap_e_", StringComparison.OrdinalIgnoreCase));
        foreach (string raw in rawPreviews)
        {
            string normalizedRaw = Regex.Replace(raw, @"/thumbnail_(\d+\.(?:jpe?g|png|webp))$", "/$1", RegexOptions.IgnoreCase);
            string? resolved = ResolveHttpUrl(pageUri, normalizedRaw);
            if (string.IsNullOrWhiteSpace(resolved) || !seenPreviews.Add(resolved))
                continue;
            if (resolved.Contains("/member/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl(resolved, mPoster, mFanart))
                continue;
            if (hasLargeCap && resolved.Contains("cap_t_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Crawl4AiWebEnrichService.IsRelevantGalleryPreviewUrl(resolved, normalizedCode))
                continue;
            previews.Add(resolved);
            if (previews.Count >= 12) break;
        }

        string? codeMentioned = Regex.IsMatch(normalizedCode, @"^FC2-PPV-\d+$", RegexOptions.IgnoreCase)
            ? (Regex.IsMatch(html, Regex.Replace(normalizedCode, @"^FC2-PPV-", @"FC2(?:[-_\s]*PPV)?[-_\s]*", RegexOptions.IgnoreCase), RegexOptions.IgnoreCase) ? normalizedCode : null)
            : null;

        return new Crawl4AiExtractedMovie(
            codeMentioned,
            mTitle,
            mOrigTitle,
            mDesc,
            mDate,
            mRuntime,
            mDirector,
            mStudio,
            mPublisher,
            mSeries,
            actors,
            genres,
            mPoster,
            mFanart,
            previews,
            null,
            null,
            mRating);
    }

    private static bool PageMentionsCode(string html, string? extractedCode, Uri pageUri, string normalizedCode)
    {
        if (!string.IsNullOrWhiteSpace(extractedCode) && Crawl4AiWebEnrichService.CodesEquivalent(normalizedCode, extractedCode))
            return true;
        string title = ExtractTagText(html, "title") ?? "";
        string h1 = ExtractTagText(html, "h1") ?? "";
        string headSample = html.Length > 40_000 ? html[..40_000] : html;
        string combined = $"{pageUri} {title} {h1} {CleanHtmlText(headSample)}";
        if (Crawl4AiWebEnrichService.ContainsCodeTokenForRow(combined, pageUri.Host, pageUri.AbsoluteUri, normalizedCode))
            return true;
        string compact = normalizedCode.Replace("-", "", StringComparison.OrdinalIgnoreCase);
        return !string.IsNullOrWhiteSpace(compact) && Crawl4AiWebEnrichService.ContainsCodeToken(combined, compact);
    }

    private async Task AcquireSearchSlotAsync(CancellationToken cancellationToken)
    {
        if (searchSpacing <= TimeSpan.Zero) return;
        await searchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TimeSpan elapsed = DateTimeOffset.UtcNow - lastSearchAt;
            if (elapsed < searchSpacing)
                await delay(searchSpacing - elapsed, cancellationToken).ConfigureAwait(false);
            lastSearchAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            searchGate.Release();
        }
    }

    private async Task<(HttpStatusCode Status, HttpResponseHeaders? Headers, string Body)> FetchTextAsync(
        string url,
        string? referer,
        ProviderNetworkSettingsDto? network,
        string accept,
        string acceptLanguage,
        CancellationToken cancellationToken)
    {
        ProviderNetworkSettingsDto effectiveNetwork = ProviderHttpClients.ForEndpoint(url, network);
        using HttpClient client = createClient(RequestTimeoutSeconds, effectiveNetwork);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(DirectScrapeBrowserProfiles.DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        req.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
        if (!string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out Uri? refUri))
            req.Headers.Referrer = refUri;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        using HttpResponseMessage response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        string body = await ReadTextWithLimitAsync(response.Content, MaxResponseBytes, timeoutCts.Token).ConfigureAwait(false);
        return (response.StatusCode, response.Headers, body);
    }

    private async Task<bool> HeadExistsAsync(string url, string referer, ProviderNetworkSettingsDto? network, CancellationToken cancellationToken)
    {
        try
        {
            ProviderNetworkSettingsDto effectiveNetwork = ProviderHttpClients.ForEndpoint(url, network);
            using HttpClient client = createClient(RequestTimeoutSeconds, effectiveNetwork);
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.UserAgent.ParseAdd(DirectScrapeBrowserProfiles.DefaultUserAgent);
            if (Uri.TryCreate(referer, UriKind.Absolute, out Uri? refUri))
                req.Headers.Referrer = refUri;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            using HttpResponseMessage response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private static async Task<string> ReadTextWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int remaining = maxBytes;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
            remaining -= read;
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonDocument? TryParseJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonDocument.Parse(raw); }
        catch (JsonException) { return null; }
    }

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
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
        }
        value = default;
        return false;
    }

    private static string? JsonStr(JsonElement obj, string name)
    {
        if (!TryGetProp(obj, name, out JsonElement el) || el.ValueKind != JsonValueKind.String) return null;
        string? s = el.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static int? JsonInt(JsonElement obj, string name)
    {
        if (!TryGetProp(obj, name, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num)) return num;
        return el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : null;
    }

    private static decimal? JsonDecimal(JsonElement obj, string name)
    {
        if (!TryGetProp(obj, name, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out decimal num)) return num;
        return el.ValueKind == JsonValueKind.String && decimal.TryParse(el.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed) ? parsed : null;
    }

    private static IReadOnlyList<string> JsonStrings(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetProp(obj, name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) continue;
            var list = arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()?.Trim()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (list.Length > 0) return list;
        }
        return [];
    }

    private static IEnumerable<JsonElement> EnumerateJsonLdNodes(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProp(root, "@graph", out JsonElement graph) && graph.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement child in graph.EnumerateArray())
                    if (child.ValueKind == JsonValueKind.Object) yield return child;
            }
            else
            {
                yield return root;
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in root.EnumerateArray())
                foreach (JsonElement sub in EnumerateJsonLdNodes(item))
                    yield return sub;
        }
    }

    private static void ExtractJsonLdNames(JsonElement el, Action<string?> add)
    {
        if (el.ValueKind == JsonValueKind.String) add(el.GetString());
        else if (el.ValueKind == JsonValueKind.Object) add(JsonStr(el, "name"));
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
                ExtractJsonLdNames(item, add);
        }
    }

    private static string? ExtractJsonLdFirstName(JsonElement el)
    {
        string? first = null;
        ExtractJsonLdNames(el, v => first ??= string.IsNullOrWhiteSpace(v) ? null : v);
        return first;
    }

    private static void ExtractJsonLdStrings(JsonElement el, Action<string?> add)
    {
        if (el.ValueKind == JsonValueKind.String) add(el.GetString());
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) add(item.GetString());
        }
    }

    private static IEnumerable<string> SplitAnchorOrListValues(string rawHtml, string plainText)
    {
        MatchCollection anchors = Regex.Matches(rawHtml, @"<a\b[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (anchors.Count > 0)
        {
            var anchorList = anchors.Select(m => CleanEntityValue(CleanHtmlText(m.Groups[1].Value)))
                .Where(v => !string.IsNullOrWhiteSpace(v)).Cast<string>().ToArray();
            if (anchorList.Length > 0) return anchorList;
        }
        return Regex.Split(plainText, @"[、,，/／|｜\u3000]+")
            .Select(CleanEntityValue).Where(v => !string.IsNullOrWhiteSpace(v)).Cast<string>();
    }

    private static string? CleanEntityValue(string? value)
    {
        string clean = (value ?? "").Trim().Trim('-', '‐', '—', ':', '：');
        return string.IsNullOrWhiteSpace(clean) || clean is "-" or "—" or "不明" or "なし" ? null : clean;
    }

    private static string? ReadMetaContent(string html, string nameOrProp)
    {
        string escaped = Regex.Escape(nameOrProp);
        Match m1 = Regex.Match(html, $@"<meta\b[^>]*(?:property|name)\s*=\s*[""']{escaped}[""'][^>]*\bcontent\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
        if (m1.Success) return WebUtility.HtmlDecode(m1.Groups[1].Value).Trim();
        Match m2 = Regex.Match(html, $@"<meta\b[^>]*\bcontent\s*=\s*[""']([^""']*)[""'][^>]*(?:property|name)\s*=\s*[""']{escaped}[""']", RegexOptions.IgnoreCase);
        return m2.Success ? WebUtility.HtmlDecode(m2.Groups[1].Value).Trim() : null;
    }

    private static string? ExtractTagText(string html, string tag)
    {
        Match m = Regex.Match(html, $@"<{tag}\b[^>]*>(.*?)</{tag}>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return null;
        string clean = CleanHtmlText(m.Groups[1].Value);
        return string.IsNullOrWhiteSpace(clean) ? null : clean;
    }

    private static int? ParseIsoDurationMinutes(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        Match m = Regex.Match(iso.Trim(), @"PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        int hours = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        int mins = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        int secs = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        int total = hours * 60 + mins + (secs >= 30 ? 1 : 0);
        return total > 0 ? total : null;
    }

    private static int? ParseDurationMinutes(string? value) =>
        Regex.Match(value ?? "", @"\d+") is { Success: true } m && int.TryParse(m.Value, out int mins) && mins > 0 ? mins : null;

    private static string? NormalizeReleaseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        Match ymd = Regex.Match(raw.Trim(), @"(19\d{2}|20\d{2})[-/.年](\d{1,2})[-/.月](\d{1,2})");
        if (ymd.Success
            && int.TryParse(ymd.Groups[1].Value, out int y)
            && int.TryParse(ymd.Groups[2].Value, out int mo)
            && int.TryParse(ymd.Groups[3].Value, out int d)
            && DateOnly.TryParse($"{y:0000}-{mo:00}-{d:00}", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }

    private static string? ResolveHttpUrl(Uri? pageUri, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            trimmed = $"{pageUri?.Scheme ?? "https"}:{trimmed}";
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? abs) && abs.Scheme is "http" or "https")
            return abs.ToString();
        if (pageUri is not null && Uri.TryCreate(pageUri, trimmed, out Uri? rel) && rel.Scheme is "http" or "https")
            return rel.ToString();
        return null;
    }

    private static string CleanHtmlText(string raw) =>
        NormalizeSpace(Regex.Replace(WebUtility.HtmlDecode(raw ?? ""), "<[^>]+>", " "));

    private static string NormalizeSpace(string value) =>
        Regex.Replace(value ?? "", @"\s+", " ").Trim();
}
