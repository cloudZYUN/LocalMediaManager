using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace LocalMediaManager.Bridge;

public sealed record AutoProxyProbeStepDto(
    string Step,
    string Label,
    string Status,
    string Detail,
    string? ProxyUrl = null);

public sealed record AutoProxyStatusDto(
    string ProxyMode,
    string EffectiveChannel,
    string EffectiveProxyUrl,
    string Summary,
    string? DetectedLocalProxyUrl,
    bool AutoSavedToSettings,
    string CheckedAtUtc,
    IReadOnlyList<AutoProxyProbeStepDto> Steps);

internal sealed record AutoProxyResolution(
    string EffectiveChannel,
    Uri? ProxyUri,
    ICredentials? Credentials,
    string? DetectedLocalProxyUrl,
    bool AutoSavedToSettings,
    bool AllProbesFailed,
    AutoProxyStatusDto Status);

internal sealed record AutoProxyProbeOutcome(bool Success, long ElapsedMs, string Detail);

/// <summary>
/// Unified 4-step automatic outbound network resolver for ProxyMode = "System" (自动):
/// 1) Direct reachability -> 2) OS / Env system proxy -> 3) Saved fallback proxy URL
/// -> 4) Scan local/host well-known proxy ports and auto-fill working port.
/// Never returns the destination URI as a proxy (prevents .NET SocketsHttpHandler HTTP 400 tunnel bug).
/// </summary>
internal sealed class AutoProxyResolver
{
    public static AutoProxyResolver Shared { get; } = new();

    internal static readonly Uri PrimaryProbeUri = new("https://www.google.com/generate_204", UriKind.Absolute);
    internal static readonly Uri SecondaryProbeUri = new("https://api.github.com/", UriKind.Absolute);

    internal static readonly int[] WellKnownProxyPorts =
    [
        7897, 7890, 7891, 10809, 10808, 20171, 20172, 1081, 8889, 7892, 1080, 8118, 8081,
    ];

    private static readonly TimeSpan SuccessCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FallbackCacheTtl = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(2200);
    private static readonly TimeSpan TcpScanTimeout = TimeSpan.FromMilliseconds(250);

    private readonly Func<CancellationToken, Task<AutoProxyProbeOutcome>> probeDirectAsync;
    private readonly Func<bool, Uri?> readSystemProxy;
    private readonly Func<Uri, ICredentials?, CancellationToken, Task<AutoProxyProbeOutcome>> probeViaProxyAsync;
    private readonly Func<IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<Uri>>> scanListeningPortsAsync;

    private readonly ConcurrentDictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim singleFlight = new(1, 1);

    private sealed record CacheEntry(AutoProxyResolution Resolution, DateTimeOffset ExpiresAtUtc);

    public Func<string, CancellationToken, Task<bool>>? OnLocalProxyDetectedAsync { get; set; }

    public AutoProxyResolver()
        : this(null, null, null, null)
    {
    }

    internal AutoProxyResolver(
        Func<CancellationToken, Task<AutoProxyProbeOutcome>>? probeDirectAsync = null,
        Func<bool, Uri?>? readSystemProxy = null,
        Func<Uri, ICredentials?, CancellationToken, Task<AutoProxyProbeOutcome>>? probeViaProxyAsync = null,
        Func<IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<Uri>>>? scanListeningPortsAsync = null)
    {
        this.probeDirectAsync = probeDirectAsync ?? DefaultProbeDirectAsync;
        this.readSystemProxy = readSystemProxy ?? DefaultReadSystemProxy;
        this.probeViaProxyAsync = probeViaProxyAsync ?? DefaultProbeViaProxyAsync;
        this.scanListeningPortsAsync = scanListeningPortsAsync ?? DefaultScanListeningPortsAsync;
    }

    public void Invalidate() => cache.Clear();

    public AutoProxyResolution ResolveSync(
        ProviderNetworkSettingsDto network,
        Uri destination,
        bool includeImageEnvFallbacks = false)
    {
        ProviderNetworkSettingsDto clean = NormalizeSafe(network);
        if (TryResolveNonAuto(clean, out AutoProxyResolution? nonAuto))
            return nonAuto!;

        string key = CacheKey(clean, includeImageEnvFallbacks);
        if (cache.TryGetValue(key, out CacheEntry? hit) && hit.ExpiresAtUtc > DateTimeOffset.UtcNow)
            return hit.Resolution;

        try {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            return Task.Run(() => ResolveAsync(clean, includeImageEnvFallbacks, forceRefresh: false, allowAutoSave: true, cts.Token), cts.Token)
                .GetAwaiter()
                .GetResult();
        } catch {
            return BuildFallbackDirect(clean, [
                new("Direct", "直连", "selected", "自动检测超时，已安全回退直连"),
            ], "自动网络探测超时，已安全回退直连");
        }
    }

    public async Task<AutoProxyResolution> ResolveAsync(
        ProviderNetworkSettingsDto network,
        bool includeImageEnvFallbacks = false,
        bool forceRefresh = false,
        bool allowAutoSave = true,
        CancellationToken token = default)
    {
        ProviderNetworkSettingsDto clean = NormalizeSafe(network);
        if (TryResolveNonAuto(clean, out AutoProxyResolution? nonAuto))
            return nonAuto!;

        string key = CacheKey(clean, includeImageEnvFallbacks);
        if (!forceRefresh && cache.TryGetValue(key, out CacheEntry? cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
            return cached.Resolution;

        await singleFlight.WaitAsync(token).ConfigureAwait(false);
        try {
            if (!forceRefresh && cache.TryGetValue(key, out CacheEntry? secondCheck) && secondCheck.ExpiresAtUtc > DateTimeOffset.UtcNow)
                return secondCheck.Resolution;

            AutoProxyResolution result = await RunAutoCascadeAsync(clean, includeImageEnvFallbacks, allowAutoSave, token).ConfigureAwait(false);
            TimeSpan ttl = result.AllProbesFailed ? FallbackCacheTtl : SuccessCacheTtl;
            DateTimeOffset expiresAt = DateTimeOffset.UtcNow.Add(ttl);
            var entry = new CacheEntry(result, expiresAt);
            cache[key] = entry;
            if (result.AutoSavedToSettings && !string.IsNullOrWhiteSpace(result.DetectedLocalProxyUrl))
            {
                string updatedKey = CacheKey(clean with { ProxyUrl = result.DetectedLocalProxyUrl }, includeImageEnvFallbacks);
                cache[updatedKey] = entry;
            }
            return result;
        } finally {
            singleFlight.Release();
        }
    }

    private async Task<AutoProxyResolution> RunAutoCascadeAsync(
        ProviderNetworkSettingsDto clean,
        bool includeImageEnvFallbacks,
        bool allowAutoSave,
        CancellationToken token)
    {
        var steps = new List<AutoProxyProbeStepDto>();
        var testedAuthorities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Uri? systemProxyUri = readSystemProxy(includeImageEnvFallbacks);
        if (systemProxyUri is not null && IsSelfRelayUri(systemProxyUri))
            systemProxyUri = null;
        if (systemProxyUri is not null)
            testedAuthorities.Add(AuthorityKey(systemProxyUri));

        Uri? savedManualUri = null;
        ICredentials? savedManualCreds = null;
        if (Uri.TryCreate(clean.ProxyUrl, UriKind.Absolute, out Uri? parsedManual)
            && parsedManual.Scheme is "http" or "https"
            && !IsSelfRelayUri(parsedManual))
        {
            savedManualUri = parsedManual;
            if (!string.IsNullOrWhiteSpace(clean.Username))
                savedManualCreds = new NetworkCredential(clean.Username, clean.Password);
        }

        bool manualDuplicatesSystem = savedManualUri is not null
            && systemProxyUri is not null
            && AuthorityKey(savedManualUri).Equals(AuthorityKey(systemProxyUri), StringComparison.OrdinalIgnoreCase);
        if (savedManualUri is not null)
            testedAuthorities.Add(AuthorityKey(savedManualUri));

        // Launch Steps 1, 2, 3 concurrently so cold-start latency stays bounded by ~2.5s,
        // while still honoring strict priority order: 1) Direct -> 2) System -> 3) SavedManual -> 4) LocalPortScan.
        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        Task<AutoProxyProbeOutcome> directTask = SafeProbeAsync(ct => probeDirectAsync(ct), token);
        Task<AutoProxyProbeOutcome>? systemTask = systemProxyUri is not null
            ? SafeProbeAsync(ct => probeViaProxyAsync(systemProxyUri, CredentialCache.DefaultCredentials, ct), fallbackCts.Token)
            : null;
        Task<AutoProxyProbeOutcome>? manualTask = savedManualUri is not null && !manualDuplicatesSystem
            ? SafeProbeAsync(ct => probeViaProxyAsync(savedManualUri, savedManualCreds, ct), fallbackCts.Token)
            : null;

        // Step 1: Direct
        AutoProxyProbeOutcome directOutcome = await directTask.ConfigureAwait(false);
        if (directOutcome.Success)
        {
            CancelQuietly(fallbackCts);
            steps.Add(new("Direct", "直连", "selected", $"直连外网可用（{directOutcome.ElapsedMs} ms）"));
            steps.Add(new("SystemProxy", "系统代理", "skipped", "直连已通，无需使用代理"));
            return BuildResolution(clean, "Direct", null, null, null, false, false, steps,
                $"当前自动使用：直连（外网可达，{directOutcome.ElapsedMs} ms）");
        }
        steps.Add(new("Direct", "直连", "failed", directOutcome.Detail));

        // Step 2: System / Env Proxy
        if (systemProxyUri is not null && systemTask is not null)
        {
            AutoProxyProbeOutcome systemOutcome = await systemTask.ConfigureAwait(false);
            if (systemOutcome.Success)
            {
                CancelQuietly(fallbackCts);
                string formatted = FormatProxyDisplay(systemProxyUri);
                steps.Add(new("SystemProxy", "系统代理", "selected", $"系统代理可用：{formatted}（{systemOutcome.ElapsedMs} ms）", formatted));
                return BuildResolution(clean, "SystemProxy", systemProxyUri, CredentialCache.DefaultCredentials, null, false, false, steps,
                    $"当前自动使用：系统代理 {formatted}（{systemOutcome.ElapsedMs} ms）");
            }
            steps.Add(new("SystemProxy", "系统代理", "failed", $"{FormatProxyDisplay(systemProxyUri)} 不可用：{systemOutcome.Detail}", FormatProxyDisplay(systemProxyUri)));
        }
        else
        {
            steps.Add(new("SystemProxy", "系统代理", "skipped", "未检测到系统或环境代理"));
        }

        // Step 3: Saved Manual Proxy URL
        if (savedManualUri is not null)
        {
            if (manualDuplicatesSystem)
            {
                steps.Add(new("SavedManual", "已填代理", "skipped", "与系统代理地址相同，已检测"));
            }
            else if (manualTask is not null)
            {
                AutoProxyProbeOutcome manualOutcome = await manualTask.ConfigureAwait(false);
                if (manualOutcome.Success)
                {
                    string formatted = FormatProxyDisplay(savedManualUri);
                    steps.Add(new("SavedManual", "已填代理", "selected", $"已填代理可用：{formatted}（{manualOutcome.ElapsedMs} ms）", formatted));
                    return BuildResolution(clean, "SavedManual", savedManualUri, savedManualCreds, null, false, false, steps,
                        $"当前自动使用：已填代理 {formatted}（{manualOutcome.ElapsedMs} ms）");
                }
                steps.Add(new("SavedManual", "已填代理", "failed", $"{FormatProxyDisplay(savedManualUri)} 不可用：{manualOutcome.Detail}", FormatProxyDisplay(savedManualUri)));
            }
        }
        else
        {
            steps.Add(new("SavedManual", "已填代理", "skipped", "尚未填写备用代理地址"));
        }

        // Step 4: Scan well-known local / host proxy ports and verify real HTTPS proxy reachability
        IReadOnlyList<Uri> listeningCandidates = [];
        try {
            listeningCandidates = await scanListeningPortsAsync(testedAuthorities, token).ConfigureAwait(false);
        } catch {
            listeningCandidates = [];
        }

        if (listeningCandidates.Count > 0)
        {
            Task<(Uri Candidate, AutoProxyProbeOutcome Outcome)>[] verifyTasks = listeningCandidates
                .Select(async candidate => (candidate, await SafeProbeAsync(ct => probeViaProxyAsync(candidate, null, ct), token).ConfigureAwait(false)))
                .ToArray();
            (Uri Candidate, AutoProxyProbeOutcome Outcome)[] verified = await Task.WhenAll(verifyTasks).ConfigureAwait(false);

            (Uri Candidate, AutoProxyProbeOutcome Outcome) winner = verified.FirstOrDefault(item => item.Outcome.Success);
            if (winner.Candidate is not null)
            {
                string detectedUrl = FormatProxyDisplay(winner.Candidate);
                bool autoSaved = false;
                if (allowAutoSave && OnLocalProxyDetectedAsync is not null)
                {
                    try {
                        autoSaved = await OnLocalProxyDetectedAsync(detectedUrl, token).ConfigureAwait(false);
                    } catch {
                        autoSaved = false;
                    }
                }
                string saveHint = autoSaved ? "，已自动填入设置" : "";
                steps.Add(new("LocalPortScan", "自动查找端口", "selected",
                    $"发现可用本机代理 {detectedUrl}（{winner.Outcome.ElapsedMs} ms）{saveHint}", detectedUrl));
                return BuildResolution(clean, "DetectedLocalPort", winner.Candidate, null, detectedUrl, autoSaved, false, steps,
                    $"当前自动使用：本机代理 {detectedUrl}（自动发现{saveHint}，{winner.Outcome.ElapsedMs} ms）");
            }

            string triedPorts = string.Join(", ", listeningCandidates.Select(uri => uri.Port));
            steps.Add(new("LocalPortScan", "自动查找端口", "failed", $"已检测监听端口（{triedPorts}），均非可用外网 HTTP 代理"));
        }
        else
        {
            steps.Add(new("LocalPortScan", "自动查找端口", "failed", "未发现监听中的常见本机 HTTP 代理端口"));
        }

        return BuildFallbackDirect(clean, steps, "直连与本地代理均暂未联通外网，已安全回退直连（如代理在局域网其他设备，请填写代理地址）");
    }

    private static bool TryResolveNonAuto(ProviderNetworkSettingsDto clean, out AutoProxyResolution? result)
    {
        if (clean.ProxyMode.Equals("Direct", StringComparison.OrdinalIgnoreCase))
        {
            var steps = new AutoProxyProbeStepDto[] {
                new("Direct", "直连", "selected", "已手动选择仅直连模式"),
            };
            result = BuildResolution(clean, "Direct", null, null, null, false, false, steps, "当前模式：仅直连（不使用代理）");
            return true;
        }

        if (clean.ProxyMode.Equals("Manual", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(clean.ProxyUrl, UriKind.Absolute, out Uri? manualUri)
            && manualUri.Scheme is "http" or "https"
            && !IsSelfRelayUri(manualUri))
        {
            ICredentials? creds = string.IsNullOrWhiteSpace(clean.Username)
                ? null
                : new NetworkCredential(clean.Username, clean.Password);
            string formatted = FormatProxyDisplay(manualUri);
            var steps = new AutoProxyProbeStepDto[] {
                new("SavedManual", "手动代理", "selected", $"已手动指定代理 {formatted}", formatted),
            };
            result = BuildResolution(clean, "ManualProxy", manualUri, creds, null, false, false, steps, $"当前模式：仅手动代理 {formatted}");
            return true;
        }

        result = null;
        return false;
    }

    private static AutoProxyResolution BuildFallbackDirect(
        ProviderNetworkSettingsDto clean,
        IReadOnlyList<AutoProxyProbeStepDto> steps,
        string summary) =>
        BuildResolution(clean, "Direct", null, null, null, false, allProbesFailed: true, steps, summary);

    private static AutoProxyResolution BuildResolution(
        ProviderNetworkSettingsDto clean,
        string effectiveChannel,
        Uri? proxyUri,
        ICredentials? credentials,
        string? detectedLocalProxyUrl,
        bool autoSaved,
        bool allProbesFailed,
        IReadOnlyList<AutoProxyProbeStepDto> steps,
        string summary)
    {
        string formatted = proxyUri is null ? "" : FormatProxyDisplay(proxyUri);
        var status = new AutoProxyStatusDto(
            clean.ProxyMode,
            effectiveChannel,
            formatted,
            summary,
            detectedLocalProxyUrl,
            autoSaved,
            DateTimeOffset.UtcNow.ToString("O"),
            steps);
        return new AutoProxyResolution(effectiveChannel, proxyUri, credentials, detectedLocalProxyUrl, autoSaved, allProbesFailed, status);
    }

    private static async Task<AutoProxyProbeOutcome> DefaultProbeDirectAsync(CancellationToken token) =>
        await ProbeHttpReachabilityAsync(proxyUri: null, credentials: null, token).ConfigureAwait(false);

    private static async Task<AutoProxyProbeOutcome> DefaultProbeViaProxyAsync(
        Uri proxyUri, ICredentials? credentials, CancellationToken token) =>
        await ProbeHttpReachabilityAsync(proxyUri, credentials, token).ConfigureAwait(false);

    private static async Task<AutoProxyProbeOutcome> ProbeHttpReachabilityAsync(
        Uri? proxyUri, ICredentials? credentials, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            using var handler = new SocketsHttpHandler {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(1800),
                UseProxy = proxyUri is not null,
                Proxy = proxyUri is not null
                    ? new PublicResourceProxy(proxyUri) { Credentials = credentials }
                    : null,
            };
            using var client = new HttpClient(handler) { Timeout = ProbeTimeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"LocalMediaManager/{ProductVersion.Current}");

            using (var req = new HttpRequestMessage(HttpMethod.Get, PrimaryProbeUri))
            {
                using HttpResponseMessage resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK)
                    return new(true, watch.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode}");
            }

            // Secondary probe if primary returned an unexpected status (e.g. proxy blocks Google specifically)
            using (var fallbackReq = new HttpRequestMessage(HttpMethod.Head, SecondaryProbeUri))
            {
                using HttpResponseMessage resp = await client.SendAsync(fallbackReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if ((int)resp.StatusCode < 500 && resp.Headers.Contains("X-GitHub-Request-Id"))
                    return new(true, watch.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode}");
                return new(false, watch.ElapsedMilliseconds, $"返回非预期状态 HTTP {(int)resp.StatusCode}");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(false, watch.ElapsedMilliseconds, "连接超时");
        }
        catch (Exception error) when (error is HttpRequestException or SocketException or IOException)
        {
            string shortMsg = error.InnerException?.Message ?? error.Message;
            if (shortMsg.Length > 80) shortMsg = shortMsg[..80] + "…";
            return new(false, watch.ElapsedMilliseconds, shortMsg);
        }
    }

    internal static Uri? DefaultReadSystemProxy(bool includeImageEnvFallbacks)
    {
        Uri? envProxy = ProviderHttpClients.ResolveProxyUri(explicitProxyUrl: null, includeImageEnvFallbacks: includeImageEnvFallbacks);
        if (envProxy is not null && !IsSelfRelayUri(envProxy))
            return envProxy;

        try
        {
            IWebProxy system = WebRequest.GetSystemWebProxy();
            if (system.IsBypassed(PrimaryProbeUri)) return null;
            Uri? candidate = system.GetProxy(PrimaryProbeUri);
            if (candidate is null || candidate.Scheme is not ("http" or "https")) return null;
            if (Uri.Compare(candidate, PrimaryProbeUri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
                return null;
            return IsSelfRelayUri(candidate) ? null : candidate;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<Uri>> DefaultScanListeningPortsAsync(
        IReadOnlySet<string> excludedAuthorities, CancellationToken token)
    {
        var hosts = new List<string> { "127.0.0.1" };
        if (IsContainerEnvironment() && await CanResolveHostAsync("host.docker.internal", token).ConfigureAwait(false))
            hosts.Add("host.docker.internal");

        int relayPort = LocalProxyRelayService.ActiveListeningPort;
        var candidates = new List<Uri>();
        foreach (string host in hosts)
        {
            foreach (int port in WellKnownProxyPorts)
            {
                if (port is 47831 or LocalProxyRelayService.DefaultPort || (relayPort > 0 && port == relayPort))
                    continue;
                var uri = new Uri($"http://{host}:{port}", UriKind.Absolute);
                if (excludedAuthorities.Contains(AuthorityKey(uri)))
                    continue;
                candidates.Add(uri);
            }
        }

        Task<(Uri Uri, bool Open)>[] checks = candidates
            .Select(async uri => (uri, await IsTcpPortOpenAsync(uri.Host, uri.Port, token).ConfigureAwait(false)))
            .ToArray();
        (Uri Uri, bool Open)[] results = await Task.WhenAll(checks).ConfigureAwait(false);
        return results.Where(item => item.Open).Select(item => item.Uri).ToArray();
    }

    private static async Task<bool> IsTcpPortOpenAsync(string host, int port, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TcpScanTimeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> CanResolveHostAsync(string host, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        try
        {
            IPAddress[] ips = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            return ips.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsContainerEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Environment.GetEnvironmentVariable("LMM_IN_DOCKER"), "true", StringComparison.OrdinalIgnoreCase)
        || File.Exists("/.dockerenv");

    internal static bool IsSelfRelayUri(Uri proxyUri)
    {
        int activePort = LocalProxyRelayService.ActiveListeningPort;
        bool portMatches = proxyUri.Port == LocalProxyRelayService.DefaultPort
            || (activePort > 0 && proxyUri.Port == activePort);
        if (!portMatches) return false;
        string host = proxyUri.Host.Trim().Trim('[', ']');
        return host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<AutoProxyProbeOutcome> SafeProbeAsync(
        Func<CancellationToken, Task<AutoProxyProbeOutcome>> probe, CancellationToken token)
    {
        try {
            return await probe(token).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            return new(false, 0, "已取消");
        } catch (Exception error) {
            return new(false, 0, error.Message);
        }
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch { }
    }

    private static ProviderNetworkSettingsDto NormalizeSafe(ProviderNetworkSettingsDto? network)
    {
        try {
            return MetadataProviderSettingsService.NormalizeNetwork(network ?? ProviderNetworkSettingsDto.Default);
        } catch {
            return ProviderNetworkSettingsDto.Default;
        }
    }

    private static string CacheKey(ProviderNetworkSettingsDto clean, bool includeImageEnvFallbacks) =>
        $"{clean.ProxyMode}|{clean.ProxyUrl}|{clean.Username}|{clean.Password}|{includeImageEnvFallbacks}";

    private static string AuthorityKey(Uri uri) =>
        $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.Trim('[', ']').ToLowerInvariant()}:{uri.Port}";

    internal static string FormatProxyDisplay(Uri uri) =>
        uri.GetLeftPart(UriPartial.Authority);
}
