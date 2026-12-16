using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record AmaneCookieSyncResult(
    bool Attempted,
    bool Succeeded,
    IReadOnlyList<string> SyncedSites,
    IReadOnlyList<string> InvalidSites,
    string? Message);

public sealed record AmaneRemoteCookieStatusDto(
    bool Reachable,
    bool JavDb,
    bool JavBus,
    bool JavLibrary,
    bool Dmm,
    bool Fc2,
    string? Message = null);

public sealed record AmaneCookieTestCommand(
    AmaneSiteCookiesDto? SiteCookies = null,
    IReadOnlyList<string>? Sites = null,
    AmaneSettingsDto? Amane = null);

public sealed record AmaneSiteCookieTestItemDto(
    string Site,
    string Label,
    string Status,
    bool Configured,
    bool SyncedToAmane,
    int? HttpStatus,
    long ElapsedMs,
    string Message);

public sealed record AmaneCookieTestResultDto(
    bool AmaneReachable,
    string ProxySummary,
    IReadOnlyList<AmaneSiteCookieTestItemDto> Items,
    string? Message = null);

public sealed record AmaneDeepSyncSnapshot(
    string BaseUrl,
    Dictionary<string, string[]> ContentRoutes,
    double NetworkTimeout,
    int NetworkMaxRetries,
    string CapturedAt,
    Dictionary<string, double>? NetworkRateLimits = null);

public static class AmaneCookieParser
{
    public static (bool Valid, Dictionary<string, string> Cookies) Parse(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string text = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(text))
            return (true, result);

        if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            text = text[7..].TrimStart();
        if (string.IsNullOrEmpty(text))
            return (true, result);

        string[] segments = text.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments) {
            if (string.IsNullOrWhiteSpace(segment)) continue;
            int eq = segment.IndexOf('=');
            if (eq <= 0) continue;
            string name = segment[..eq].Trim();
            if (string.IsNullOrEmpty(name) || name.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
                continue;
            string value = segment[(eq + 1)..].Trim();
            result[name] = value;
        }
        return result.Count > 0 ? (true, result) : (false, result);
    }
}

public sealed class AmaneConfigSyncService(
    string databasePath,
    IHttpClientFactory? httpClients,
    MetadataProviderSettingsService settingsService,
    Func<ProviderNetworkSettingsDto, string?, int, HttpClient>? siteProbeClientFactory = null)
{
    internal const string SnapshotAppSettingKey = "metadata.amane.deepSyncRestoreSnapshot";
    private const double DeepSyncRequestTimeoutSeconds = 25;
    private const int DeepSyncMaxRetries = 1;
    private const double DeepSyncFc2ClubRateLimit = 0.5;
    private const double DeepSyncJavDbRateLimit = 0.5;
    private const double DeepSyncJavBusRateLimit = 0.8;
    private const double DeepSyncJavLibraryRateLimit = 0.5;
    private static readonly (string SiteKey, string DefaultHost, double MaxRateLimit)[] DeepSyncRateLimitPolicies = [
        ("fc2club", "fc2club.top", DeepSyncFc2ClubRateLimit),
        ("javdb", "javdb.com", DeepSyncJavDbRateLimit),
        ("javbus", "www.javbus.com", DeepSyncJavBusRateLimit),
        ("javlibrary", "www.javlibrary.com", DeepSyncJavLibraryRateLimit),
    ];

    private static readonly (string Key, string Label, Func<AmaneSiteCookiesDto, string> Read)[] SupportedSites = [
        ("javdb", "JavDB", static c => c.JavDb),
        ("javbus", "JavBus", static c => c.JavBus),
        ("javlibrary", "JavLibrary", static c => c.JavLibrary),
        ("dmm", "DMM", static c => c.Dmm),
        ("fc2", "FC2", static c => c.Fc2),
    ];

    private static readonly IReadOnlyDictionary<string, string[]> DeepRouteCatalog =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) {
            ["censored"] = ["dmm", "javdb", "javbus", "jav321", "javlibrary", "avbase", "freejavbt", "airav", "xcity", "mgstage", "official", "prestige", "faleno", "dahlia", "giga", "r18dev"],
            ["fc2"] = ["javdb", "fc2", "fc2club", "freejavbt", "airav", "fc2ppvdb"],
            ["uncensored"] = ["javdb", "javbus", "freejavbt", "1pondo", "caribbeancom", "10musume", "pacopacomama", "muramura", "h4610", "c0930", "h0930", "heyzo", "kin8", "avsox"],
            ["amateur"] = ["mgstage", "dmm", "javdb", "javbus", "jav321", "avbase", "freejavbt", "airav", "official"],
            ["chinese"] = ["iqqtv", "javdb", "airav", "freejavbt"],
            ["western"] = ["theporndb", "javdb", "freejavbt"],
            ["hentai"] = ["getchu", "dmm", "javdb", "freejavbt"],
        };

    private static readonly HashSet<string> TailFallbackSites = new(StringComparer.OrdinalIgnoreCase) {
        "fc2ppvdb", "avsox",
    };

    private readonly SemaphoreSlim gate = new(1, 1);
    private int activeDeepSyncCount;
    private AmaneDeepSyncSnapshot? activeSnapshot;

    public static IReadOnlyList<string> SupportedSiteKeys => SupportedSites.Select(static s => s.Key).ToArray();

    public static string SiteLabel(string key) =>
        SupportedSites.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Label ?? key;

    public async Task<AmaneRemoteCookieStatusDto> ReadRemoteCookieStatusAsync(
        AmaneSettingsDto amane, ProviderNetworkSettingsDto network, CancellationToken token = default)
    {
        if (!amane.Enabled || string.IsNullOrWhiteSpace(amane.BaseUrl) || string.IsNullOrWhiteSpace(amane.ApiToken))
            return new(false, false, false, false, false, false, "Amane 尚未启用或未配置地址与 Token。");
        try {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            using HttpClient client = CreateClient(amane, network, 10);
            var api = new AmaneApiClient(client, amane.BaseUrl, amane.ApiToken);
            JsonElement config = await api.GetConfigAsync(timeoutCts.Token);
            if (!TryGetProperty(config, "scraping", out JsonElement scraping)
                || !TryGetProperty(scraping, "site_config", out JsonElement siteConfig)
                || siteConfig.ValueKind != JsonValueKind.Object) {
                return new(true, false, false, false, false, false, "Amane 未返回 site_config 结构。");
            }
            string? watermarkHint = HasRemoteWatermarkEnabled(config)
                ? "检测到 Amane 远端开启了封面水印功能；如需无水印原图，建议在 Amane 后台关闭封面水印。"
                : null;
            return new(
                true,
                HasRemoteCookie(siteConfig, "javdb"),
                HasRemoteCookie(siteConfig, "javbus"),
                HasRemoteCookie(siteConfig, "javlibrary"),
                HasRemoteCookie(siteConfig, "dmm"),
                HasRemoteCookie(siteConfig, "fc2"),
                watermarkHint);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception error) {
            return new(false, false, false, false, false, false, SafeErrorSummary(error, amane.ApiToken, []));
        }
    }

    public async Task<AmaneCookieTestResultDto> TestSiteCookiesAsync(
        AmaneSettingsDto savedAmane,
        ProviderNetworkSettingsDto network,
        AmaneCookieTestCommand? command,
        CancellationToken token = default)
    {
        AmaneSettingsDto mergedAmane = command?.Amane is { } incomingAmane
            ? savedAmane with {
                Enabled = incomingAmane.Enabled,
                BaseUrl = string.IsNullOrWhiteSpace(incomingAmane.BaseUrl) ? savedAmane.BaseUrl : incomingAmane.BaseUrl,
                ApiToken = string.IsNullOrWhiteSpace(incomingAmane.ApiToken) ? savedAmane.ApiToken : incomingAmane.ApiToken,
            }
            : savedAmane;
        AmaneSettingsDto cleanAmane = MetadataProviderSettingsService.NormalizeAmane(mergedAmane);
        ProviderNetworkSettingsDto cleanNetwork = MetadataProviderSettingsService.NormalizeNetwork(network);

        HashSet<string>? requestedSites = command?.Sites is { Count: > 0 }
            ? command.Sites.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var targets = SupportedSites
            .Where(s => requestedSites is null || requestedSites.Contains(s.Key))
            .ToArray();
        if (targets.Length == 0)
            targets = SupportedSites.ToArray();

        bool amaneReachable = false;
        string? amaneProxyUrl = null;
        var remoteCustomBaseUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var remoteCookieMaps = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        if (cleanAmane.Enabled && !string.IsNullOrWhiteSpace(cleanAmane.BaseUrl) && !string.IsNullOrWhiteSpace(cleanAmane.ApiToken)) {
            try {
                using var cfgCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cfgCts.CancelAfter(TimeSpan.FromSeconds(10));
                using HttpClient amaneClient = CreateClient(cleanAmane, cleanNetwork, 10);
                var api = new AmaneApiClient(amaneClient, cleanAmane.BaseUrl, cleanAmane.ApiToken);
                JsonElement config = await api.GetConfigAsync(cfgCts.Token);
                amaneReachable = true;
                if (TryGetProperty(config, "network", out JsonElement netEl)
                    && TryGetProperty(netEl, "proxy", out JsonElement proxyEl)
                    && proxyEl.ValueKind == JsonValueKind.String) {
                    string? rawProxy = proxyEl.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawProxy))
                        amaneProxyUrl = rawProxy;
                }
                if (TryGetProperty(config, "scraping", out JsonElement scraping)
                    && TryGetProperty(scraping, "site_config", out JsonElement siteConfig)
                    && siteConfig.ValueKind == JsonValueKind.Object) {
                    foreach (JsonProperty entry in siteConfig.EnumerateObject()) {
                        if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                        if (TryGetProperty(entry.Value, "base_url", out JsonElement baseUrlEl)
                            && baseUrlEl.ValueKind == JsonValueKind.String
                            && Uri.TryCreate(baseUrlEl.GetString()?.Trim(), UriKind.Absolute, out Uri? siteUri)
                            && (siteUri.Scheme == Uri.UriSchemeHttp || siteUri.Scheme == Uri.UriSchemeHttps)) {
                            remoteCustomBaseUrls[entry.Name] = baseUrlEl.GetString()!.Trim();
                        }
                        if (TryGetProperty(entry.Value, "cookie", out JsonElement cookieEl)
                            && cookieEl.ValueKind == JsonValueKind.Object) {
                            var map = new Dictionary<string, string>(StringComparer.Ordinal);
                            foreach (JsonProperty prop in cookieEl.EnumerateObject()) {
                                if (prop.Value.ValueKind == JsonValueKind.String)
                                    map[prop.Name] = prop.Value.GetString() ?? "";
                                else if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                                    map[prop.Name] = prop.Value.GetRawText();
                            }
                            if (map.Count > 0)
                                remoteCookieMaps[entry.Name] = map;
                        }
                    }
                }
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch {
                amaneReachable = false;
            }
        }

        (string proxySummary, ProviderNetworkSettingsDto effectiveNetwork, string? effectiveAmaneProxy) =
            ResolveSiteProbeProxy(cleanNetwork, amaneProxyUrl);

        AmaneSiteCookiesDto? draftCookies = command?.SiteCookies is not null
            ? MetadataProviderSettingsService.NormalizeAmaneCookies(command.SiteCookies)
            : null;
        AmaneSiteCookiesDto savedCookies = MetadataProviderSettingsService.NormalizeAmaneCookies(cleanAmane.SiteCookies);

        var orderedResults = new AmaneSiteCookieTestItemDto[targets.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, targets.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(3, targets.Length), CancellationToken = token },
            async (index, ct) => {
                (string key, string label, Func<AmaneSiteCookiesDto, string> read) = targets[index];
                orderedResults[index] = await ProbeSingleSiteCookieAsync(
                    key, label, read, draftCookies, savedCookies,
                    amaneReachable, remoteCookieMaps, remoteCustomBaseUrls,
                    cleanAmane.ApiToken, effectiveNetwork, effectiveAmaneProxy, ct);
            });

        int validCount = orderedResults.Count(static item => item.Status == "valid");
        int issueCount = orderedResults.Count(static item => item.Status is "expired" or "blocked" or "geo_restricted" or "invalid_format" or "network_error");
        string summaryMessage = issueCount == 0 && validCount > 0
            ? $"站点 Cookie 检测完成：{validCount} 个站点有效。"
            : issueCount > 0
                ? $"站点 Cookie 检测完成：{validCount} 个有效，{issueCount} 个存在失效/拦截或网络异常。"
                : "暂无可检测的已配置 Cookie。";
        return new(amaneReachable, proxySummary, orderedResults, summaryMessage);
    }

    private async Task<AmaneSiteCookieTestItemDto> ProbeSingleSiteCookieAsync(
        string key,
        string label,
        Func<AmaneSiteCookiesDto, string> read,
        AmaneSiteCookiesDto? draftCookies,
        AmaneSiteCookiesDto savedCookies,
        bool amaneReachable,
        IReadOnlyDictionary<string, Dictionary<string, string>> remoteCookieMaps,
        IReadOnlyDictionary<string, string> remoteCustomBaseUrls,
        string apiToken,
        ProviderNetworkSettingsDto probeNetwork,
        string? probeProxyUri,
        CancellationToken token)
    {
        Dictionary<string, string>? remoteMap = null;
        bool syncedToAmane = amaneReachable && remoteCookieMaps.TryGetValue(key, out remoteMap) && remoteMap.Count > 0;
        remoteMap ??= [];

        string? rawInput = draftCookies is not null ? read(draftCookies) : read(savedCookies);
        bool usingRemoteFallback = string.IsNullOrWhiteSpace(rawInput) && syncedToAmane;
        bool usingDraft = draftCookies is not null && !string.IsNullOrWhiteSpace(rawInput);

        if (string.IsNullOrWhiteSpace(rawInput) && !usingRemoteFallback)
            return new(key, label, "unconfigured", false, syncedToAmane, null, 0, "未配置 Cookie");

        var secrets = new List<string>();
        Dictionary<string, string> parsedCookies;
        if (!usingRemoteFallback) {
            secrets.Add(rawInput!);
            (bool valid, parsedCookies) = AmaneCookieParser.Parse(rawInput);
            if (!valid || parsedCookies.Count == 0) {
                return new(key, label, "invalid_format", true, syncedToAmane, null, 0,
                    "Cookie 格式无效，请粘贴浏览器请求头中的 key1=val1; key2=val2 格式。");
            }
        } else {
            parsedCookies = new Dictionary<string, string>(remoteMap, StringComparer.Ordinal);
        }

        foreach ((string ck, string cv) in parsedCookies) {
            secrets.Add($"{ck}={cv}");
            if (cv.Length >= 4) secrets.Add(cv);
        }

        string cookieHeader = string.Join("; ", parsedCookies.Select(static kv => $"{kv.Key}={kv.Value}"));
        Uri probeUri = BuildSiteProbeUri(key, remoteCustomBaseUrls.GetValueOrDefault(key));
        Stopwatch sw = Stopwatch.StartNew();

        try {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            using HttpClient client = CreateSiteProbeClient(probeNetwork, probeProxyUri, 12);

            (HttpResponseMessage response, Uri finalUri) = await SendSiteProbeWithSingleRedirectAsync(
                client, probeUri, cookieHeader, timeoutCts.Token);
            using (response) {
                int statusCode = (int)response.StatusCode;
                string? location = response.Headers.Location?.ToString();
                bool hasCfMitigated = response.Headers.TryGetValues("cf-mitigated", out _);
                string bodySample = await ReadBodySampleAsync(response.Content, 32 * 1024, timeoutCts.Token);
                sw.Stop();

                return ClassifySiteProbeResponse(
                    key, label, statusCode, location, finalUri, hasCfMitigated, bodySample,
                    sw.ElapsedMilliseconds, syncedToAmane, usingDraft, parsedCookies, remoteMap);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception error) {
            sw.Stop();
            return new(key, label, "network_error", true, syncedToAmane, null, sw.ElapsedMilliseconds,
                SafeErrorSummary(error, apiToken, secrets));
        }
    }

    private async Task<(HttpResponseMessage Response, Uri FinalUri)> SendSiteProbeWithSingleRedirectAsync(
        HttpClient client, Uri uri, string cookieHeader, CancellationToken token)
    {
        HttpResponseMessage first = await SendOneSiteProbeGetAsync(client, uri, cookieHeader, token);
        int code = (int)first.StatusCode;
        if (code is >= 300 and < 400 && first.Headers.Location is { } location) {
            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(uri, location);
            string locLower = nextUri.ToString().ToLowerInvariant();
            bool authOrGeoRedirect =
                locLower.Contains("login", StringComparison.Ordinal)
                || locLower.Contains("sign_in", StringComparison.Ordinal)
                || locLower.Contains("age_check", StringComparison.Ordinal)
                || locLower.Contains("verify", StringComparison.Ordinal)
                || locLower.Contains("sorry.dmm.co.jp", StringComparison.Ordinal)
                || locLower.Contains("not-available", StringComparison.Ordinal);
            if (!authOrGeoRedirect && nextUri.Host.Equals(uri.Host, StringComparison.OrdinalIgnoreCase)) {
                first.Dispose();
                HttpResponseMessage second = await SendOneSiteProbeGetAsync(client, nextUri, cookieHeader, token);
                return (second, nextUri);
            }
        }
        return (first, uri);
    }

    private static Task<HttpResponseMessage> SendOneSiteProbeGetAsync(
        HttpClient client, Uri uri, string cookieHeader, CancellationToken token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,ja;q=0.8,en;q=0.7");
        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        return client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
    }

    internal static AmaneSiteCookieTestItemDto ClassifySiteProbeResponse(
        string key,
        string label,
        int statusCode,
        string? location,
        Uri requestUri,
        bool hasCfMitigated,
        string body,
        long elapsedMs,
        bool syncedToAmane,
        bool usingDraft,
        IReadOnlyDictionary<string, string> probedCookies,
        IReadOnlyDictionary<string, string> remoteCookies)
    {
        string locLower = (location ?? "").ToLowerInvariant();
        string bodyLower = body.ToLowerInvariant();

        if (locLower.Contains("sorry.dmm.co.jp", StringComparison.Ordinal)
            || locLower.Contains("not-available", StringComparison.Ordinal)
            || bodyLower.Contains("not available in your region", StringComparison.Ordinal)
            || bodyLower.Contains("not available in your area", StringComparison.Ordinal)
            || body.Contains("申し訳ございません", StringComparison.Ordinal)
            || body.Contains("海外から", StringComparison.Ordinal)
            || body.Contains("地域外", StringComparison.Ordinal)
            || body.Contains("禁止当前地区", StringComparison.Ordinal)) {
            return new(key, label, "geo_restricted", true, syncedToAmane, statusCode, elapsedMs,
                $"目标站点返回地区限制（HTTP {statusCode}），请切换出口节点（例如 DMM 需日本节点、JavDB 避免被屏蔽节点）。");
        }

        if (hasCfMitigated
            || ((statusCode is 403 or 429 or 503)
                && (bodyLower.Contains("just a moment", StringComparison.Ordinal)
                    || bodyLower.Contains("attention required", StringComparison.Ordinal)
                    || bodyLower.Contains("challenges.cloudflare.com", StringComparison.Ordinal)
                    || bodyLower.Contains("cf-chl-", StringComparison.Ordinal)
                    || bodyLower.Contains("access denied", StringComparison.Ordinal)
                    || bodyLower.Contains("captcha", StringComparison.Ordinal)
                    || bodyLower.Contains("robot", StringComparison.Ordinal)))) {
            return new(key, label, "blocked", true, syncedToAmane, statusCode, elapsedMs,
                $"触发站点反爬或 Cloudflare 验证（HTTP {statusCode}），需在当前出口 IP 下重新获取 Cookie。");
        }

        if (statusCode == 401
            || locLower.Contains("/login", StringComparison.Ordinal)
            || locLower.Contains("sign_in", StringComparison.Ordinal)
            || locLower.Contains("age_check", StringComparison.Ordinal)
            || locLower.Contains("verify", StringComparison.Ordinal)) {
            return new(key, label, "expired", true, syncedToAmane, statusCode, elapsedMs,
                $"Cookie 已失效或需要重新登录验证（HTTP {statusCode}）。");
        }

        if (statusCode is >= 200 and < 300) {
            if (key.Equals("javdb", StringComparison.OrdinalIgnoreCase)
                && (bodyLower.Contains("/users/sign_in", StringComparison.Ordinal)
                    || body.Contains("請先登入", StringComparison.Ordinal)
                    || body.Contains("请先登录", StringComparison.Ordinal))
                && !bodyLower.Contains("sign_out", StringComparison.Ordinal)) {
                return new(key, label, "expired", true, syncedToAmane, statusCode, elapsedMs,
                    "JavDB 返回登录页，当前会话 Cookie 已失效，请重新登录后粘贴新 Cookie。");
            }

            if (key.Equals("dmm", StringComparison.OrdinalIgnoreCase)
                && (bodyLower.Contains("age_check", StringComparison.Ordinal)
                    || body.Contains("年齢認証", StringComparison.Ordinal))) {
                return new(key, label, "expired", true, syncedToAmane, statusCode, elapsedMs,
                    "DMM 返回年龄验证页，请确认 Cookie 包含有效的 age_check_done=1 等字段。");
            }

            bool draftMatchesRemote = syncedToAmane
                && remoteCookies.Count == probedCookies.Count
                && probedCookies.All(kv => remoteCookies.TryGetValue(kv.Key, out string? rv) && rv == kv.Value);
            string syncNote = draftMatchesRemote || (!usingDraft && syncedToAmane)
                ? "已同步至 Amane"
                : amaneReachableNote(syncedToAmane);
            return new(key, label, "valid", true, syncedToAmane, statusCode, elapsedMs,
                $"HTTP {statusCode}，站点访问正常（{syncNote}）。");
        }

        if (statusCode is 403 or 429 or 503) {
            return new(key, label, "blocked", true, syncedToAmane, statusCode, elapsedMs,
                $"访问被目标站点拦截或限流（HTTP {statusCode}）。");
        }

        return new(key, label, "network_error", true, syncedToAmane, statusCode, elapsedMs,
            $"站点返回 HTTP {statusCode}（{requestUri.Host}）。");

        static string amaneReachableNote(bool remoteHasCookie) =>
            remoteHasCookie ? "草稿与 Amane 已保存值不同，建议点击同步或保存" : "草稿有效，请点击同步到 Amane";
    }

    internal static Uri BuildSiteProbeUri(string key, string? customBaseUrl)
    {
        string defaultBase = key.ToLowerInvariant() switch {
            "javdb" => "https://javdb.com",
            "javbus" => "https://www.javbus.com",
            "javlibrary" => "https://www.javlibrary.com",
            "dmm" => "https://www.dmm.co.jp",
            "fc2" => "https://adult.contents.fc2.com",
            _ => "https://javdb.com",
        };
        string baseStr = Uri.TryCreate(customBaseUrl?.Trim(), UriKind.Absolute, out Uri? customUri)
            && (customUri.Scheme == Uri.UriSchemeHttp || customUri.Scheme == Uri.UriSchemeHttps)
            ? customUri.ToString().TrimEnd('/')
            : defaultBase;
        string suffix = key.ToLowerInvariant() switch {
            "javdb" => "/users/profile",
            "javlibrary" => "/cn/",
            "dmm" => "/digital/videoa/-/list/=/sort=date/",
            _ => "/",
        };
        return new Uri($"{baseStr}{suffix}", UriKind.Absolute);
    }

    private static (string Summary, ProviderNetworkSettingsDto Network, string? ExplicitProxyUri) ResolveSiteProbeProxy(
        ProviderNetworkSettingsDto cleanNetwork, string? amaneProxyUrl)
    {
        if (cleanNetwork.ProxyMode.Equals("Manual", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(cleanNetwork.ProxyUrl, UriKind.Absolute, out Uri? manualUri)
            && manualUri.Scheme is "http" or "https") {
            return ("LMM 手动代理", cleanNetwork, null);
        }
        if (cleanNetwork.ProxyMode.Equals("Direct", StringComparison.OrdinalIgnoreCase))
            return ("直连（无代理）", cleanNetwork, null);

        if (ProviderHttpClients.ResolveProxyUri(includeImageEnvFallbacks: true) is not null)
            return ("容器/系统代理", cleanNetwork, null);
        if (!string.IsNullOrWhiteSpace(AutoProxyResolver.Shared.LastEffectiveProxyUrl))
            return ($"LMM 自动代理（{AutoProxyResolver.Shared.LastEffectiveProxyUrl}）", cleanNetwork, null);

        if (!string.IsNullOrWhiteSpace(amaneProxyUrl)) {
            string normalized = amaneProxyUrl.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase)
                ? $"socks5://{amaneProxyUrl["socks5h://".Length..]}"
                : amaneProxyUrl;
            if (Uri.TryCreate(normalized, UriKind.Absolute, out Uri? amaneUri)
                && amaneUri.Scheme is "http" or "https" or "socks5") {
                return ("复用 Amane 代理", cleanNetwork, amaneUri.ToString());
            }
        }
        return ("直连（无代理）", cleanNetwork, null);
    }

    private HttpClient CreateSiteProbeClient(ProviderNetworkSettingsDto network, string? explicitProxyUri, int timeoutSeconds)
    {
        if (siteProbeClientFactory is not null)
            return siteProbeClientFactory(network, explicitProxyUri, timeoutSeconds);

        var handler = new SocketsHttpHandler {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        if (!string.IsNullOrWhiteSpace(explicitProxyUri)
            && Uri.TryCreate(explicitProxyUri, UriKind.Absolute, out Uri? proxyUri)) {
            handler.UseProxy = true;
            var proxy = new PublicResourceProxy(proxyUri);
            if (!string.IsNullOrWhiteSpace(network.Username))
                proxy.Credentials = new NetworkCredential(network.Username, network.Password);
            handler.Proxy = proxy;
        } else {
            ProviderHttpClients.ApplyProxy(handler, network, includeImageEnvFallbacks: true);
        }
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
    }

    private static async Task<string> ReadBodySampleAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using Stream stream = await content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[Math.Min(4096, maxBytes)];
        using var ms = new MemoryStream();
        while (ms.Length < maxBytes) {
            int remaining = maxBytes - (int)ms.Length;
            int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public async Task<AmaneCookieSyncResult> SyncSiteCookiesAsync(
        AmaneSettingsDto amane,
        ProviderNetworkSettingsDto network,
        IReadOnlyCollection<string> targetSiteKeys,
        CancellationToken token = default)
    {
        if (targetSiteKeys.Count == 0)
            return new(false, true, [], [], null);
        if (!amane.Enabled || string.IsNullOrWhiteSpace(amane.BaseUrl) || string.IsNullOrWhiteSpace(amane.ApiToken))
            return new(false, false, [], [], "Amane 尚未启用或未填写服务地址 / API Token，Cookie 仅保存在本地。");

        AmaneSiteCookiesDto cookies = MetadataProviderSettingsService.NormalizeAmaneCookies(amane.SiteCookies);
        var sitePatch = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var syncedLabels = new List<string>();
        var invalidLabels = new List<string>();
        var rawSecrets = new List<string>();

        foreach ((string key, string label, Func<AmaneSiteCookiesDto, string> read) in SupportedSites) {
            if (!targetSiteKeys.Contains(key, StringComparer.OrdinalIgnoreCase)) continue;
            string raw = read(cookies);
            if (!string.IsNullOrWhiteSpace(raw)) rawSecrets.Add(raw);
            (bool valid, Dictionary<string, string> parsed) = AmaneCookieParser.Parse(raw);
            if (!valid) {
                invalidLabels.Add(label);
                continue;
            }
            foreach ((string ck, string cv) in parsed) {
                rawSecrets.Add($"{ck}={cv}");
                if (cv.Length >= 4) rawSecrets.Add(cv);
            }
            sitePatch[key] = new { cookie = parsed };
            syncedLabels.Add(label);
        }

        if (sitePatch.Count == 0) {
            string message = invalidLabels.Count > 0
                ? $"以下 Cookie 格式无法识别，未推送到 Amane：{string.Join("、", invalidLabels)}（需为 name=value; ... 格式）。"
                : "没有可同步的站点 Cookie。";
            return new(false, invalidLabels.Count == 0, [], invalidLabels, message);
        }

        try {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using HttpClient client = CreateClient(amane, network, 15);
            var api = new AmaneApiClient(client, amane.BaseUrl, amane.ApiToken);
            await api.PatchConfigAsync(new { scraping = new { site_config = sitePatch } }, timeoutCts.Token);

            string successMsg = $"已同步 {string.Join("、", syncedLabels)} Cookie 到 Amane。";
            if (invalidLabels.Count > 0)
                successMsg += $" 以下格式无效已跳过：{string.Join("、", invalidLabels)}。";
            return new(true, true, syncedLabels, invalidLabels, successMsg);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception error) {
            string safe = SafeErrorSummary(error, amane.ApiToken, rawSecrets);
            return new(true, false, syncedLabels, invalidLabels, $"已保存本地，但自动同步 Cookie 到 Amane 失败：{safe}");
        }
    }

    public async Task<IAsyncDisposable> EnterDeepSyncAsync(
        AmaneSettingsDto amane,
        ProviderNetworkSettingsDto network,
        Func<string, CancellationToken, Task>? log = null,
        CancellationToken token = default)
    {
        if (!amane.Enabled || string.IsNullOrWhiteSpace(amane.BaseUrl) || string.IsNullOrWhiteSpace(amane.ApiToken))
            return NoOpDisposable.Instance;

        await gate.WaitAsync(token);
        try {
            if (activeDeepSyncCount > 0) {
                activeDeepSyncCount++;
                return new DeepSyncLease(this);
            }

            string normalizedUrl = MetadataProviderSettingsService.NormalizeAmane(amane).BaseUrl;
            JsonElement config;
            try {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                readCts.CancelAfter(TimeSpan.FromSeconds(15));
                using HttpClient client = CreateClient(amane, network, 15);
                var api = new AmaneApiClient(client, normalizedUrl, amane.ApiToken);
                config = await api.GetConfigAsync(readCts.Token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (Exception error) {
                if (log is not null)
                    await log($"读取 Amane 当前配置失败，跳过临时全站扩展，仅按 LMM 长超时继续：{SafeErrorSummary(error, amane.ApiToken, [])}", token);
                return NoOpDisposable.Instance;
            }

            AmaneDeepSyncSnapshot? baseline = await ReadSnapshotAsync(token);
            if (baseline is null || !baseline.BaseUrl.Equals(normalizedUrl, StringComparison.OrdinalIgnoreCase)) {
                baseline = ExtractSnapshot(normalizedUrl, config);
                if (baseline is null) {
                    if (log is not null)
                        await log("Amane 配置缺少 content_routes，跳过临时全站扩展，仅按 LMM 长超时继续。", token);
                    return NoOpDisposable.Instance;
                }
                await SaveSnapshotAsync(baseline, token);
            }

            Dictionary<string, string[]> deepRoutes = BuildDeepRoutes(config, baseline.ContentRoutes);
            Dictionary<string, double> deepRateLimits = BuildDeepRateLimits(config, baseline.NetworkRateLimits);
            double deepTimeout = Math.Clamp(Math.Max(baseline.NetworkTimeout, DeepSyncRequestTimeoutSeconds), 5, 300);
            int deepMaxRetries = Math.Clamp(Math.Min(baseline.NetworkMaxRetries, DeepSyncMaxRetries), 0, 10);

            try {
                using var patchCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                patchCts.CancelAfter(TimeSpan.FromSeconds(15));
                using HttpClient client = CreateClient(amane, network, 15);
                var api = new AmaneApiClient(client, normalizedUrl, amane.ApiToken);
                await api.PatchConfigAsync(new {
                    scraping = new { content_routes = deepRoutes },
                    network = new { timeout = deepTimeout, max_retries = deepMaxRetries, rate_limits = deepRateLimits },
                }, patchCts.Token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (Exception error) {
                if (log is not null)
                    await log($"应用 Amane 全站深度配置失败，按原配置长超时继续：{SafeErrorSummary(error, amane.ApiToken, [])}", token);
                await DeleteSnapshotIfEqualsAsync(baseline, CancellationToken.None);
                return NoOpDisposable.Instance;
            }

            activeSnapshot = baseline;
            activeDeepSyncCount = 1;
            if (log is not null) {
                int siteTotal = deepRoutes.Values.SelectMany(static list => list).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                await log($"已临时开启 Amane 全站深度模式（覆盖 {deepRoutes.Count} 类路由 / {siteTotal} 个可用站点，单请求超时={deepTimeout:0}s，最大重试={deepMaxRetries}，高敏站点限速：fc2club/javdb/javlibrary={DeepSyncJavDbRateLimit:0.##} req/s、javbus={DeepSyncJavBusRateLimit:0.##} req/s），结束后自动还原。", token);
            }
            return new DeepSyncLease(this);
        } finally {
            gate.Release();
        }
    }

    public async Task RestorePendingSnapshotIfAnyAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try {
            if (activeDeepSyncCount > 0) return;
            if (await HasPendingDeepRetryTasksAsync(token)) return;
            AmaneDeepSyncSnapshot? snapshot = activeSnapshot ?? await ReadSnapshotAsync(token);
            if (snapshot is null) return;
            AmaneSettingsDto amane = await settingsService.ReadAmaneAsync();
            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync();
            if (!amane.Enabled || string.IsNullOrWhiteSpace(amane.BaseUrl) || string.IsNullOrWhiteSpace(amane.ApiToken))
                return;
            if (!MetadataProviderSettingsService.NormalizeAmane(amane).BaseUrl.Equals(snapshot.BaseUrl, StringComparison.OrdinalIgnoreCase)) {
                await DeleteSnapshotAsync(CancellationToken.None);
                activeSnapshot = null;
                return;
            }
            if (await TryPatchSnapshotAsync(snapshot, amane, network)) {
                activeSnapshot = null;
                await DeleteSnapshotAsync(CancellationToken.None);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        } catch (Exception error) {
            Console.Error.WriteLine($"Amane deep-sync snapshot recovery skipped: {error.Message}");
        } finally {
            gate.Release();
        }
    }

    internal static Dictionary<string, string[]> BuildDeepRoutes(
        JsonElement config,
        IReadOnlyDictionary<string, string[]> currentRoutes)
    {
        var availableSites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool thePornDbReady = false;
        if (TryGetProperty(config, "scraping", out JsonElement scraping)
            && TryGetProperty(scraping, "site_config", out JsonElement siteConfig)
            && siteConfig.ValueKind == JsonValueKind.Object) {
            foreach (JsonProperty entry in siteConfig.EnumerateObject()) {
                availableSites.Add(entry.Name);
                if (entry.Name.Equals("theporndb", StringComparison.OrdinalIgnoreCase)
                    && entry.Value.ValueKind == JsonValueKind.Object
                    && TryGetProperty(entry.Value, "api_token", out JsonElement apiToken)
                    && apiToken.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(apiToken.GetString())) {
                    thePornDbReady = true;
                }
            }
        }

        bool r18Ready = false;
        if (TryGetProperty(config, "r18", out JsonElement r18) && r18.ValueKind == JsonValueKind.Object) {
            foreach (JsonProperty prop in r18.EnumerateObject()) {
                if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString())) {
                    r18Ready = true;
                    break;
                }
            }
        }

        bool CanIncludeSite(string site) {
            if (availableSites.Count > 0 && !availableSites.Contains(site)) return false;
            if (site.Equals("theporndb", StringComparison.OrdinalIgnoreCase)) return thePornDbReady;
            if (site.Equals("r18dev", StringComparison.OrdinalIgnoreCase)) return r18Ready;
            return true;
        }

        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach ((string category, string[] existing) in currentRoutes) {
            var primary = new List<string>();
            var tail = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AppendSite(string site) {
                if (string.IsNullOrWhiteSpace(site) || !CanIncludeSite(site) || !seen.Add(site)) return;
                if (TailFallbackSites.Contains(site)) tail.Add(site);
                else primary.Add(site);
            }

            foreach (string site in existing) AppendSite(site);
            if (DeepRouteCatalog.TryGetValue(category, out string[]? extras)) {
                foreach (string site in extras) AppendSite(site);
            }

            primary.AddRange(tail);
            result[category] = primary.Count > 0 ? primary.ToArray() : existing;
        }
        return result;
    }

    internal static Dictionary<string, double> BuildDeepRateLimits(
        JsonElement config,
        IReadOnlyDictionary<string, double>? baselineRateLimits)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (baselineRateLimits is not null) {
            foreach ((string host, double limit) in baselineRateLimits) {
                if (!string.IsNullOrWhiteSpace(host) && double.IsFinite(limit) && limit >= 0.1)
                    result[host.Trim()] = Math.Clamp(limit, 0.1, 100);
            }
        }

        JsonElement siteConfig = default;
        bool hasSiteConfig = TryGetProperty(config, "scraping", out JsonElement scraping)
            && TryGetProperty(scraping, "site_config", out siteConfig)
            && siteConfig.ValueKind == JsonValueKind.Object;

        foreach ((string siteKey, string defaultHost, double maxLimit) in DeepSyncRateLimitPolicies) {
            var targetHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { defaultHost };
            if (hasSiteConfig
                && TryGetProperty(siteConfig, siteKey, out JsonElement perSiteConfig)
                && perSiteConfig.ValueKind == JsonValueKind.Object
                && TryGetProperty(perSiteConfig, "base_url", out JsonElement baseUrlEl)
                && baseUrlEl.ValueKind == JsonValueKind.String
                && Uri.TryCreate(baseUrlEl.GetString()?.Trim(), UriKind.Absolute, out Uri? customUri)
                && (customUri.Scheme == Uri.UriSchemeHttp || customUri.Scheme == Uri.UriSchemeHttps)
                && !string.IsNullOrWhiteSpace(customUri.Host)) {
                targetHosts.Add(customUri.Host.Trim().ToLowerInvariant());
            }

            foreach (string targetHost in targetHosts) {
                string? existingKey = result.Keys.FirstOrDefault(k => k.Equals(targetHost, StringComparison.OrdinalIgnoreCase));
                string resolvedKey = existingKey ?? targetHost;
                if (result.TryGetValue(resolvedKey, out double existingLimit) && existingLimit > 0)
                    result[resolvedKey] = Math.Clamp(Math.Min(existingLimit, maxLimit), 0.1, 100);
                else
                    result[resolvedKey] = maxLimit;
            }
        }
        return result;
    }

    private async Task ReleaseDeepSyncLeaseAsync()
    {
        await gate.WaitAsync();
        try {
            if (activeDeepSyncCount > 0) activeDeepSyncCount--;
            if (activeDeepSyncCount > 0) return;
            if (await HasPendingDeepRetryTasksAsync(CancellationToken.None)) return;
            AmaneDeepSyncSnapshot? snapshot = activeSnapshot ?? await ReadSnapshotAsync(CancellationToken.None);
            if (snapshot is null) return;
            AmaneSettingsDto amane = await settingsService.ReadAmaneAsync();
            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync();
            if (await TryPatchSnapshotAsync(snapshot, amane, network)) {
                activeSnapshot = null;
                await DeleteSnapshotAsync(CancellationToken.None);
            }
        } catch (Exception error) {
            Console.Error.WriteLine($"Amane deep-sync restore skipped: {error.Message}");
        } finally {
            gate.Release();
        }
    }

    private async Task<bool> TryPatchSnapshotAsync(
        AmaneDeepSyncSnapshot snapshot, AmaneSettingsDto amane, ProviderNetworkSettingsDto network)
    {
        if (!amane.Enabled || string.IsNullOrWhiteSpace(amane.BaseUrl) || string.IsNullOrWhiteSpace(amane.ApiToken))
            return false;
        try {
            using var restoreCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using HttpClient client = CreateClient(amane, network, 15);
            var api = new AmaneApiClient(client, snapshot.BaseUrl, amane.ApiToken);
            await api.PatchConfigAsync(new {
                scraping = new { content_routes = snapshot.ContentRoutes },
                network = new {
                    timeout = snapshot.NetworkTimeout,
                    max_retries = snapshot.NetworkMaxRetries,
                    rate_limits = snapshot.NetworkRateLimits ?? new Dictionary<string, double>(),
                },
            }, restoreCts.Token);
            return true;
        } catch (Exception error) {
            Console.Error.WriteLine($"Amane deep-sync restore failed: {SafeErrorSummary(error, amane.ApiToken, [])}");
            return false;
        }
    }

    private static AmaneDeepSyncSnapshot? ExtractSnapshot(string baseUrl, JsonElement config)
    {
        if (!TryGetProperty(config, "scraping", out JsonElement scraping)
            || !TryGetProperty(scraping, "content_routes", out JsonElement routesEl)
            || routesEl.ValueKind != JsonValueKind.Object)
            return null;

        var routes = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (JsonProperty entry in routesEl.EnumerateObject()) {
            if (entry.Value.ValueKind != JsonValueKind.Array) continue;
            routes[entry.Name] = entry.Value.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString()!)
                .Where(static item => !string.IsNullOrWhiteSpace(item))
                .ToArray();
        }
        if (routes.Count == 0) return null;

        double timeout = 10;
        int maxRetries = 2;
        var rateLimits = new Dictionary<string, double>(StringComparer.Ordinal);
        if (TryGetProperty(config, "network", out JsonElement network) && network.ValueKind == JsonValueKind.Object) {
            if (TryGetProperty(network, "timeout", out JsonElement timeoutEl) && timeoutEl.ValueKind == JsonValueKind.Number && timeoutEl.TryGetDouble(out double parsedTimeout))
                timeout = Math.Clamp(parsedTimeout, 5, 300);
            if (TryGetProperty(network, "max_retries", out JsonElement retryEl) && retryEl.ValueKind == JsonValueKind.Number && retryEl.TryGetInt32(out int parsedRetries))
                maxRetries = Math.Clamp(parsedRetries, 0, 10);
            if (TryGetProperty(network, "rate_limits", out JsonElement limitsEl) && limitsEl.ValueKind == JsonValueKind.Object) {
                foreach (JsonProperty entry in limitsEl.EnumerateObject()) {
                    if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDouble(out double parsedLimit)
                        && double.IsFinite(parsedLimit) && parsedLimit >= 0.1) {
                        rateLimits[entry.Name] = Math.Clamp(parsedLimit, 0.1, 100);
                    }
                }
            }
        }
        return new(baseUrl, routes, timeout, maxRetries, DateTimeOffset.UtcNow.ToString("O"), rateLimits);
    }

    private async Task<bool> HasPendingDeepRetryTasksAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return false;
        try {
            await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT EXISTS(
                    SELECT 1 FROM Tasks
                     WHERE TaskType='Sync'
                       AND Status IN ('Pending','Retrying')
                       AND json_extract(PayloadJson,'$.DeepRetry')=1
                )
                """;
            object? scalar = await command.ExecuteScalarAsync(token);
            return scalar is not null and not DBNull && Convert.ToInt64(scalar) > 0;
        } catch (SqliteException) {
            return false;
        }
    }

    private async Task<AmaneDeepSyncSnapshot?> ReadSnapshotAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return null;
        try {
            await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key LIMIT 1";
            command.Parameters.AddWithValueSafe("$key", SnapshotAppSettingKey);
            string? raw = (await command.ExecuteScalarAsync(token))?.ToString();
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return JsonSerializer.Deserialize<AmaneDeepSyncSnapshot>(raw);
        } catch {
            return null;
        }
    }

    private async Task SaveSnapshotAsync(AmaneDeepSyncSnapshot snapshot, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return;
        await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            await MetadataProviderSettingsService.StoreAsync(connection, tx, SnapshotAppSettingKey, snapshot, "json");
            await tx.CommitAsync(ct);
        }, token, maxAttempts: 4);
    }

    private async Task DeleteSnapshotIfEqualsAsync(AmaneDeepSyncSnapshot expected, CancellationToken token)
    {
        AmaneDeepSyncSnapshot? current = await ReadSnapshotAsync(token);
        if (current is not null && current.CapturedAt == expected.CapturedAt)
            await DeleteSnapshotAsync(token);
    }

    private async Task DeleteSnapshotAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return;
        try {
            await SqliteBusyRetry.ExecuteAsync(async ct => {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "DELETE FROM AppSettings WHERE Key=$key";
                command.Parameters.AddWithValueSafe("$key", SnapshotAppSettingKey);
                await command.ExecuteNonQueryAsync(ct);
            }, token, maxAttempts: 4);
        } catch {
        }
    }

    private HttpClient CreateClient(AmaneSettingsDto settings, ProviderNetworkSettingsDto network, int timeoutSeconds)
    {
        ProviderNetworkSettingsDto effectiveNetwork = ProviderHttpClients.ForEndpoint(settings.BaseUrl, network);
        HttpClient client = httpClients is not null && network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)
            ? httpClients.CreateClient("Amane")
            : ProviderHttpClients.Create(timeoutSeconds, effectiveNetwork);
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        return client;
    }

    private static bool HasRemoteCookie(JsonElement siteConfig, string key) =>
        TryGetProperty(siteConfig, key, out JsonElement site)
        && site.ValueKind == JsonValueKind.Object
        && TryGetProperty(site, "cookie", out JsonElement cookie)
        && cookie.ValueKind == JsonValueKind.Object
        && cookie.EnumerateObject().Any();

    internal static bool HasRemoteWatermarkEnabled(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object) return false;
        return ScanForEnabledWatermark(config, 0);

        static bool ScanForEnabledWatermark(JsonElement node, int depth)
        {
            if (depth > 4 || node.ValueKind != JsonValueKind.Object) return false;
            foreach (JsonProperty prop in node.EnumerateObject()) {
                string name = prop.Name.ToLowerInvariant();
                if (name.Contains("watermark", StringComparison.Ordinal)) {
                    if (prop.Value.ValueKind == JsonValueKind.True) return true;
                    if (prop.Value.ValueKind == JsonValueKind.Object
                        && TryGetProperty(prop.Value, "enabled", out JsonElement enabledEl)
                        && enabledEl.ValueKind == JsonValueKind.True) {
                        return true;
                    }
                }
                if (prop.Value.ValueKind == JsonValueKind.Object && ScanForEnabledWatermark(prop.Value, depth + 1))
                    return true;
            }
            return false;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    private static string SafeErrorSummary(Exception error, string token, IEnumerable<string> secrets)
    {
        string raw = error is HttpRequestException http && http.StatusCode is HttpStatusCode status
            ? $"HTTP {(int)status}"
            : error is OperationCanceledException or TimeoutException ? "请求超时"
            : error.Message;
        if (!string.IsNullOrWhiteSpace(token)) raw = raw.Replace(token, "[REDACTED]", StringComparison.Ordinal);
        foreach (string secret in secrets.OrderByDescending(static s => s.Length)) {
            if (!string.IsNullOrWhiteSpace(secret))
                raw = raw.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        }
        return raw;
    }

    private sealed class DeepSyncLease(AmaneConfigSyncService owner) : IAsyncDisposable
    {
        private int disposed;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                return new ValueTask(owner.ReleaseDeepSyncLeaseAsync());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoOpDisposable : IAsyncDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
