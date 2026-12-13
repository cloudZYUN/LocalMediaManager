using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed record MirrorHealthItemDto(
    string Url,
    string Host,
    bool CoolingDown,
    string? CooldownUntil,
    int ConsecutiveFailures,
    string? LastFailureKind,
    string? LastFailureMessage,
    long? LastLatencyMs,
    string? LastSucceededAt);

public sealed record JavBusMirrorBatchTestCommand(
    string BaseUrl,
    IReadOnlyList<string>? MirrorUrls = null,
    string? Cookie = null,
    int TimeoutSeconds = 15,
    ProviderNetworkSettingsDto? Network = null);

public sealed record JavBusMirrorProbeItemDto(
    string Url,
    bool Reachable,
    string Status,
    string StatusLabel,
    long ElapsedMilliseconds,
    string Message);

public sealed record JavBusMirrorBatchTestResult(
    IReadOnlyList<JavBusMirrorProbeItemDto> Items,
    string? RecommendedBaseUrl);

internal sealed record DirectScrapeBrowserProfile(
    string UserAgent,
    string SecChUa,
    string SecChUaMobile,
    string SecChUaPlatform,
    string AcceptLanguage);

internal static class DirectScrapeBrowserProfiles
{
    private static readonly DirectScrapeBrowserProfile[] Profiles = [
        new(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36",
            "\"Chromium\";v=\"134\", \"Not:A-Brand\";v=\"24\", \"Google Chrome\";v=\"134\"",
            "?0",
            "\"Windows\"",
            "ja-JP,ja;q=0.9,zh-CN;q=0.8,zh;q=0.7,en-US;q=0.6,en;q=0.5"),
        new(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36",
            "\"Not A(Brand\";v=\"8\", \"Chromium\";v=\"132\", \"Google Chrome\";v=\"132\"",
            "?0",
            "\"Windows\"",
            "ja,en-US;q=0.9,en;q=0.8,zh-TW;q=0.7"),
        new(
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36",
            "\"Not(A:Brand\";v=\"99\", \"Google Chrome\";v=\"133\", \"Chromium\";v=\"133\"",
            "?0",
            "\"macOS\"",
            "ja-JP,ja;q=0.9,en;q=0.8"),
        new(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36 Edg/133.0.0.0",
            "\"Not(A:Brand\";v=\"99\", \"Microsoft Edge\";v=\"133\", \"Chromium\";v=\"133\"",
            "?0",
            "\"Windows\"",
            "ja-JP,ja;q=0.9,zh-CN;q=0.8,en;q=0.7"),
    ];

    private static readonly ConcurrentDictionary<string, int> OriginProfileIndex = new(StringComparer.OrdinalIgnoreCase);

    internal static int Count => Profiles.Length;
    internal static string DefaultUserAgent => Profiles[0].UserAgent;

    public static DirectScrapeBrowserProfile ForOrigin(string? host)
    {
        string key = NormalizeHost(host);
        int index = OriginProfileIndex.GetOrAdd(key, static k => Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(k)) % Profiles.Length);
        return Profiles[Math.Abs(index) % Profiles.Length];
    }

    public static DirectScrapeBrowserProfile RotateForOrigin(string? host)
    {
        string key = NormalizeHost(host);
        int next = OriginProfileIndex.AddOrUpdate(
            key,
            static k => (Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(k)) + 1) % Profiles.Length,
            static (_, current) => (current + 1) % Profiles.Length);
        return Profiles[Math.Abs(next) % Profiles.Length];
    }

    public static void ApplyNavigationHeaders(HttpRequestMessage request, Uri targetUri, string? referer = null, string? cookie = null)
    {
        DirectScrapeBrowserProfile profile = ForOrigin(targetUri.Host);
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd(profile.UserAgent);
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        request.Headers.AcceptLanguage.Clear();
        request.Headers.AcceptLanguage.ParseAdd(profile.AcceptLanguage);

        SetHeader(request, "Sec-Ch-Ua", profile.SecChUa);
        SetHeader(request, "Sec-Ch-Ua-Mobile", profile.SecChUaMobile);
        SetHeader(request, "Sec-Ch-Ua-Platform", profile.SecChUaPlatform);
        SetHeader(request, "Sec-Fetch-Dest", "document");
        SetHeader(request, "Sec-Fetch-Mode", "navigate");
        SetHeader(request, "Sec-Fetch-User", "?1");
        SetHeader(request, "Upgrade-Insecure-Requests", "1");

        Uri? refererUri = !string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out Uri? parsed)
            ? parsed
            : null;
        string fetchSite = refererUri is not null && NormalizeHost(refererUri.Host).Equals(NormalizeHost(targetUri.Host), StringComparison.OrdinalIgnoreCase)
            ? "same-origin"
            : "none";
        SetHeader(request, "Sec-Fetch-Site", fetchSite);
        if (refererUri is not null) request.Headers.Referrer = refererUri;
        if (!string.IsNullOrWhiteSpace(cookie)) SetHeader(request, "Cookie", cookie);
    }

    private static void SetHeader(HttpRequestMessage request, string name, string value)
    {
        request.Headers.Remove(name);
        request.Headers.TryAddWithoutValidation(name, value);
    }

    private static string NormalizeHost(string? host)
    {
        string value = (host ?? string.Empty).Trim();
        return value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;
    }
}

internal sealed class ScopedSessionCookieJar
{
    private const int MaxHosts = 64;
    private const int MaxCookiesPerHost = 32;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> jar = new(StringComparer.OrdinalIgnoreCase);

    public void Capture(Uri origin, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values)) return;
        string hostKey = HostKey(origin.Host);
        if (string.IsNullOrWhiteSpace(hostKey)) return;

        if (!jar.ContainsKey(hostKey) && jar.Count >= MaxHosts) {
            string? oldest = jar.Keys.FirstOrDefault();
            if (oldest is not null) jar.TryRemove(oldest, out _);
        }
        ConcurrentDictionary<string, string> cookies = jar.GetOrAdd(hostKey,
            static _ => new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        foreach (string raw in values) {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string[] parts = raw.Split(';');
            string pair = parts[0].Trim();
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string name = pair[..eq].Trim();
            string value = pair[(eq + 1)..].Trim();
            bool expired = parts.Skip(1).Any(attr =>
                attr.Trim().Equals("Max-Age=0", StringComparison.OrdinalIgnoreCase)
                || attr.Trim().StartsWith("Max-Age=-", StringComparison.OrdinalIgnoreCase));
            if (expired || string.IsNullOrEmpty(value)) {
                cookies.TryRemove(name, out _);
                continue;
            }
            if (!cookies.ContainsKey(name) && cookies.Count >= MaxCookiesPerHost) {
                string? extra = cookies.Keys.FirstOrDefault();
                if (extra is not null) cookies.TryRemove(extra, out _);
            }
            cookies[name] = value;
        }
    }

    public string? BuildCookieHeader(
        Uri target,
        Uri credentialOrigin,
        string? userCookie,
        IReadOnlyDictionary<string, string>? defaultCookies = null)
    {
        if (!ScopedProviderHttp.CredentialHostMatches(target, credentialOrigin))
            return null;

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (defaultCookies is not null) {
            foreach ((string name, string value) in defaultCookies)
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                    merged[name.Trim()] = value.Trim();
        }
        if (jar.TryGetValue(HostKey(target.Host), out ConcurrentDictionary<string, string>? sessionCookies)) {
            foreach ((string name, string value) in sessionCookies)
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                    merged[name] = value;
        }
        if (!string.IsNullOrWhiteSpace(userCookie)) {
            foreach (string segment in userCookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                int eq = segment.IndexOf('=');
                if (eq <= 0) continue;
                string name = segment[..eq].Trim();
                string value = segment[(eq + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(name)) merged[name] = value;
            }
        }
        if (merged.Count == 0) return null;
        return string.Join("; ", merged.Select(pair => $"{pair.Key}={pair.Value}"));
    }

    private static string HostKey(string host)
    {
        string clean = (host ?? string.Empty).Trim();
        return clean.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? clean[4..] : clean;
    }
}

internal static class DirectScrapeBlockDetector
{
    private static readonly Regex DriverVerifyHtml = new(
        @"<link\b[^>]*rel\s*=\s*[""']canonical[""'][^>]*driver-verify|<form\b[^>]*action\s*=\s*[""'][^""']*driver-verify",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AgeVerificationHtml = new(
        @"age.?verification",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JavBusContentPageHtml = new(
        @"class\s*=\s*[""'][^""']*\b(?:bigImage|movie-box)\b|<span[^>]*class\s*=\s*[""'][^""']*\bheader\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloudflareHtml = new(
        @"cf-chl-|challenge-platform|cf-turnstile|Just a moment\.\.\.|Attention Required!\s*\|\s*Cloudflare|cf-error-details|Enable JavaScript and cookies to continue|DDoS-Guard|Verify you are human",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RegionHtml = new(
        @"not-available-in-your-region|This content is not available in your region",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (string Kind, string Message)? Detect(HttpStatusCode status, Uri? finalUri, string? html)
    {
        if (status == (HttpStatusCode)429)
            return ("RateLimited", "来源触发限流（HTTP 429），已自动退避并切换可用镜像。");

        string finalUrl = finalUri?.AbsoluteUri ?? string.Empty;
        string body = html ?? string.Empty;
        if (finalUrl.Contains("driver-verify", StringComparison.OrdinalIgnoreCase)
            || DriverVerifyHtml.IsMatch(body)
            || (AgeVerificationHtml.IsMatch(body) && !JavBusContentPageHtml.IsMatch(body)))
            return ("Verification", "JavBus authentication required: verification page returned (driver-verify). Configure a valid Cookie.");

        if (finalUrl.Contains("cf-chl", StringComparison.OrdinalIgnoreCase)
            || CloudflareHtml.IsMatch(body))
            return ("Cloudflare", "JavBus Cloudflare challenge detected.");

        if (status == HttpStatusCode.Forbidden)
            return ("Cloudflare", "请求被拒绝（HTTP 403），可能触发站点防护、Cookie 失效或 IP 限制，已冷却该域名并尝试切换镜像。");

        if (RegionHtml.IsMatch(body))
            return ("Verification", "当前出口地区受限，请切换代理节点或镜像域名。");

        return null;
    }

    public static bool IsChallengeRedirectLocation(Uri? location)
    {
        if (location is null) return false;
        string text = location.ToString();
        return text.Contains("driver-verify", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cf-chl", StringComparison.OrdinalIgnoreCase)
            || text.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || text.Contains("captcha", StringComparison.OrdinalIgnoreCase);
    }
}

internal static class DirectScrapeBlockExceptionHelper
{
    public static InvalidOperationException Create(string kind, string message, TimeSpan? retryAfter = null)
    {
        var ex = new InvalidOperationException(message);
        ex.Data["LMM.BlockKind"] = kind;
        if (retryAfter is { } span) ex.Data["LMM.RetryAfterSeconds"] = span.TotalSeconds;
        return ex;
    }

    public static bool TryRead(Exception error, out string kind, out TimeSpan? retryAfter)
    {
        if (error.Data["LMM.BlockKind"] is string k && !string.IsNullOrWhiteSpace(k)) {
            kind = k;
            retryAfter = error.Data["LMM.RetryAfterSeconds"] is double secs ? TimeSpan.FromSeconds(secs) : null;
            return true;
        }
        kind = string.Empty;
        retryAfter = null;
        return false;
    }
}

internal sealed class DirectScrapeDomainHealth
{
    private sealed class DomainState
    {
        public int ConsecutiveFailures;
        public DateTimeOffset? CooldownUntil;
        public string? LastFailureKind;
        public string? LastFailureMessage;
        public long? LastLatencyMs;
        public DateTimeOffset? LastSucceededAt;
        public int PacingStep;
    }

    private readonly ConcurrentDictionary<string, DomainState> states = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> OrderMirrors(IReadOnlyList<string> urls, DateTimeOffset? now = null)
    {
        DateTimeOffset current = now ?? DateTimeOffset.UtcNow;
        var clean = new List<(string Url, string Host, int Index, DomainState? State)>();
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < urls.Count; i++) {
            string url = (urls[i] ?? string.Empty).Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https")) continue;
            string host = HostKey(uri.Host);
            if (!seenHosts.Add(uri.Authority)) continue;
            states.TryGetValue(uri.Authority, out DomainState? state);
            clean.Add((url, host, i, state));
        }
        if (clean.Count == 0) return urls;

        var active = clean.Where(item => !IsCoolingDown(item.State, current)).ToList();
        if (active.Count == 0) {
            // All mirrors are in cooldown: probe only the mirror whose cooldown expires soonest.
            return [clean.OrderBy(item => item.State?.CooldownUntil ?? DateTimeOffset.MinValue).ThenBy(item => item.Index).First().Url];
        }

        return active
            .OrderByDescending(item => item.State?.LastSucceededAt.HasValue == true && (item.State.ConsecutiveFailures == 0))
            .ThenBy(item => item.State?.ConsecutiveFailures ?? 0)
            .ThenBy(item => item.State?.LastLatencyMs ?? long.MaxValue)
            .ThenBy(item => item.Index)
            .Select(item => item.Url)
            .ToArray();
    }

    public void Clear(string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) {
            states.Clear();
            return;
        }
        string key = AuthorityKey(baseUrl);
        if (!string.IsNullOrWhiteSpace(key)) states.TryRemove(key, out _);
    }

    public void RecordSuccess(string baseUrl, long elapsedMs)
    {
        string key = AuthorityKey(baseUrl);
        if (string.IsNullOrWhiteSpace(key)) return;
        DomainState state = states.GetOrAdd(key, static _ => new DomainState());
        lock (state) {
            state.ConsecutiveFailures = 0;
            state.CooldownUntil = null;
            state.LastFailureKind = null;
            state.LastFailureMessage = null;
            state.LastLatencyMs = Math.Max(0, elapsedMs);
            state.LastSucceededAt = DateTimeOffset.UtcNow;
            if (state.PacingStep > 0) state.PacingStep--;
        }
    }

    public void RecordFailure(string baseUrl, string failureKind, string message, TimeSpan? retryAfter = null, DateTimeOffset? now = null)
    {
        string key = AuthorityKey(baseUrl);
        if (string.IsNullOrWhiteSpace(key)) return;
        DateTimeOffset current = now ?? DateTimeOffset.UtcNow;
        DomainState state = states.GetOrAdd(key, static _ => new DomainState());
        TimeSpan cooldown;
        lock (state) {
            state.ConsecutiveFailures++;
            state.LastFailureKind = failureKind;
            state.LastFailureMessage = message;
            state.PacingStep = Math.Min(3, state.PacingStep + 1);
            cooldown = failureKind switch {
                "RateLimited" => retryAfter is { } r
                    ? TimeSpan.FromSeconds(Math.Clamp(r.TotalSeconds, 5, 300))
                    : TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, Math.Max(0, state.ConsecutiveFailures - 1)))),
                "Cloudflare" or "Verification" => state.ConsecutiveFailures <= 1
                    ? TimeSpan.FromMinutes(5)
                    : TimeSpan.FromMinutes(15),
                _ => state.ConsecutiveFailures switch {
                    1 => TimeSpan.FromMinutes(1),
                    2 => TimeSpan.FromMinutes(3),
                    _ => TimeSpan.FromMinutes(10),
                },
            };
            state.CooldownUntil = current.Add(cooldown);
        }
        if (failureKind is "Cloudflare" or "Verification" or "RateLimited"
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri))
            DirectScrapeBrowserProfiles.RotateForOrigin(uri.Host);
    }

    public int GetEffectiveSpacingMs(string baseUrl, int baseMinMs = 1000, int jitterMaxMs = 600)
    {
        string key = AuthorityKey(baseUrl);
        int pacingStep = 0;
        if (!string.IsNullOrWhiteSpace(key) && states.TryGetValue(key, out DomainState? state)) {
            lock (state) pacingStep = state.PacingStep;
        }
        int jitter = jitterMaxMs > 150 ? Random.Shared.Next(150, jitterMaxMs) : 0;
        return Math.Clamp(baseMinMs + pacingStep * 1200 + jitter, 500, 8000);
    }

    public IReadOnlyList<MirrorHealthItemDto> Snapshot(IReadOnlyList<string> configuredUrls, DateTimeOffset? now = null)
    {
        DateTimeOffset current = now ?? DateTimeOffset.UtcNow;
        var result = new List<MirrorHealthItemDto>();
        foreach (string raw in configuredUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase)) {
            string key = AuthorityKey(raw);
            if (!string.IsNullOrWhiteSpace(key) && states.TryGetValue(key, out DomainState? state)) {
                lock (state) {
                    bool cooling = IsCoolingDown(state, current);
                    result.Add(new(
                        raw,
                        key,
                        cooling,
                        cooling ? state.CooldownUntil?.ToString("O") : null,
                        state.ConsecutiveFailures,
                        state.LastFailureKind,
                        state.LastFailureMessage,
                        state.LastLatencyMs,
                        state.LastSucceededAt?.ToString("O")));
                }
            } else {
                result.Add(new(raw, key, false, null, 0, null, null, null, null));
            }
        }
        return result;
    }

    private static bool IsCoolingDown(DomainState? state, DateTimeOffset now)
    {
        if (state is null) return false;
        lock (state) return state.CooldownUntil is { } until && until > now;
    }

    private static string AuthorityKey(string url) =>
        Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out Uri? uri) ? uri.Authority : string.Empty;

    private static string HostKey(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
