using System.Collections.Concurrent;

namespace LocalMediaManager.Bridge;

public sealed record ProviderDiagnosticResult(string Provider, bool Reachable, string Scope, string Recommendation,
    string Message, string TestedAt, long ElapsedMilliseconds, string Status = "Unavailable",
    string? LastSuccessfulAt = null, string? DiagnosticCode = null);

public sealed record ServiceDiagnosticCardDto(
    string Key,
    string Name,
    string Category,
    bool Enabled,
    bool Reachable,
    string Status,
    string StatusLabel,
    string Tone,
    string ImpactScope,
    string Recommendation,
    string Message,
    long ElapsedMilliseconds,
    string TestedAt,
    string? LastSuccessfulAt = null,
    string? DiagnosticCode = null);

public sealed record DiagnosticsOverviewDto(
    string CheckedAt,
    IReadOnlyList<ServiceDiagnosticCardDto> Items);

public sealed class ProviderDiagnosticsService(
    MetadataProviderSettingsService settings,
    MetaTubeProvider metaTube,
    JavBusProvider javBus,
    AmaneActorProfileProvider? amaneActors = null,
    bool enableNetworkFiltering = true,
    ProviderManager? providerManager = null,
    AmaneProvider? amaneMovie = null,
    MinnanoActorProfileProvider? minnanoActors = null,
    WikipediaJpActorProfileProvider? wikipediaActors = null,
    FfmpegLocator? ffmpegLocator = null,
    FfmpegPluginSettingsService? ffmpegSettings = null,
    JavinizerProvider? javinizerMovie = null,
    FnosScraperDeployService? fnosScraper = null) : BackgroundService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, ProviderDiagnosticResult> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProviderDiagnosticResult> actorSourceCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProviderCooldownState> cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TimeoutWindowState> timeoutWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private DateTimeOffset refreshedAt = DateTimeOffset.MinValue;
    private sealed record ProviderCooldownState(int ConsecutiveQuarantines, DateTimeOffset QuarantinedUntil);
    private sealed record TimeoutWindowState(int Count, DateTimeOffset WindowStart);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await RefreshAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception error) { Console.Error.WriteLine($"Provider diagnostics startup probe failed: {error.Message}"); }

        using var timer = new PeriodicTimer(CacheTtl);
        while (await timer.WaitForNextTickAsync(stoppingToken)) {
            try { await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken); await RefreshAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { Console.Error.WriteLine($"Provider diagnostics refresh failed: {error.Message}"); }
        }
    }

    public async Task<IReadOnlyList<ProviderDiagnosticResult>> ProbeAsync(CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken, force: true);
        return Snapshot();
    }

    public async Task<DiagnosticsOverviewDto> GetOverviewSnapshotAsync(CancellationToken cancellationToken)
    {
        MetadataProviderContext context = await settings.ReadAllContextAsync(cancellationToken);
        WebMetadataSettingsDto minnano = await settings.ReadMinnanoAsync();
        WebMetadataSettingsDto wikipedia = await settings.ReadWikipediaJpAsync();
        return await BuildOverviewAsync(context, minnano, wikipedia, cancellationToken);
    }

    public async Task<DiagnosticsOverviewDto> ProbeOverviewAsync(CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken, force: true);
        MetadataProviderContext context = await settings.ReadAllContextAsync(cancellationToken);
        WebMetadataSettingsDto minnano = await settings.ReadMinnanoAsync();
        WebMetadataSettingsDto wikipedia = await settings.ReadWikipediaJpAsync();

        var actorTasks = new List<Task>();
        if (minnanoActors is not null && minnano.Enabled)
            actorTasks.Add(ProbeActorSourceAsync("Minnano", "演员生日、身高、罩杯等扩展档案",
                () => minnanoActors.TestConnectionAsync(minnano, cancellationToken)));
        else
            actorSourceCache.TryRemove("Minnano", out _);

        if (wikipediaActors is not null && wikipedia.Enabled)
            actorTasks.Add(ProbeActorSourceAsync("Wikipedia JP", "演员生日、身高、罩杯与简介补充",
                () => wikipediaActors.TestConnectionAsync(wikipedia, cancellationToken)));
        else
            actorSourceCache.TryRemove("Wikipedia JP", out _);

        if (actorTasks.Count > 0)
            await Task.WhenAll(actorTasks);

        return await BuildOverviewAsync(context, minnano, wikipedia, cancellationToken);
    }

    private async Task ProbeActorSourceAsync(string name, string scope, Func<Task<ProviderConnectionResult>> run)
    {
        ProviderConnectionResult result;
        try { result = await run(); }
        catch (Exception error) {
            result = new(false, name, $"检测失败：{error.Message}", 0);
        }
        actorSourceCache[name] = ToDiagnostic(scope, result, actorSourceCache);
    }

    private async Task<DiagnosticsOverviewDto> BuildOverviewAsync(MetadataProviderContext context,
        WebMetadataSettingsDto minnano, WebMetadataSettingsDto wikipedia, CancellationToken cancellationToken)
    {
        string checkedAt = DateTimeOffset.UtcNow.ToString("O");
        var items = new List<ServiceDiagnosticCardDto>(7) {
            BuildProviderCard("Amane", "Amane", "影片来源", context.Amane.Enabled,
                !string.IsNullOrWhiteSpace(context.Amane.BaseUrl),
                "影片资料、演员关系、海报与预览图", cache),
            BuildProviderCard("MetaTube", "MetaTube", "影片来源", context.MetaTube.Enabled,
                !string.IsNullOrWhiteSpace(context.MetaTube.BaseUrl),
                "影片资料、候选匹配、标签与封面", cache),
            BuildProviderCard("Javinizer", "Javinizer", "影片来源", context.Javinizer.Enabled,
                !string.IsNullOrWhiteSpace(context.Javinizer.BaseUrl),
                "多源聚合影片资料、演员、标签、封面与预览图", cache),
            BuildProviderCard("JavBus", "JavBus", "影片来源", context.JavBus.Enabled,
                !string.IsNullOrWhiteSpace(context.JavBus.BaseUrl),
                "内置直连影片标题、演员、导演、标签与封面", cache),
            BuildProviderCard("Minnano", "Minnano", "演员来源", minnano.Enabled,
                !string.IsNullOrWhiteSpace(minnano.BaseUrl),
                "演员生日、身高、罩杯等扩展档案", actorSourceCache),
            BuildProviderCard("Wikipedia JP", "Wikipedia JP", "演员来源", wikipedia.Enabled,
                !string.IsNullOrWhiteSpace(wikipedia.BaseUrl),
                "演员生日、身高、罩杯与简介补充", actorSourceCache),
        };

        items.Add(await BuildFfmpegCardAsync(checkedAt, cancellationToken));
        return new(checkedAt, items);
    }

    private static ServiceDiagnosticCardDto BuildProviderCard(string key, string name, string category,
        bool enabled, bool configured, string impactScope,
        ConcurrentDictionary<string, ProviderDiagnosticResult> sourceCache)
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        if (!enabled) {
            return new(key, name, category, false, false, "Disabled", "未启用", "neutral",
                impactScope, "当前已关闭；需要时可在下方开启开关", "来源未启用", 0, now);
        }
        if (!configured) {
            return new(key, name, category, true, false, "ConfigurationError", "未配置地址", "warning",
                impactScope, "请先填写服务地址后保存并测试", "未配置服务地址", 0, now);
        }
        if (!sourceCache.TryGetValue(key, out ProviderDiagnosticResult? cached)) {
            return new(key, name, category, true, false, "Untested", "待检测", "neutral",
                impactScope, "点击右上角「一键检测全部」查看当前连通状态", "尚未执行连通性检测", 0, now);
        }

        string cleanMsg = ProviderSecretRedactor.Redact(cached.Message ?? "");
        if (cached.Reachable) {
            return new(key, name, category, true, true, "Available", "正常可用", "success",
                impactScope, "当前无需处理", cleanMsg, cached.ElapsedMilliseconds, cached.TestedAt, cached.LastSuccessfulAt, cached.DiagnosticCode);
        }

        bool isVerification = cleanMsg.Contains("cloudflare", StringComparison.OrdinalIgnoreCase)
            || cleanMsg.Contains("driver-verify", StringComparison.OrdinalIgnoreCase)
            || cleanMsg.Contains("verification", StringComparison.OrdinalIgnoreCase)
            || cleanMsg.Contains("需要验证", StringComparison.OrdinalIgnoreCase);
        bool isTimeout = cleanMsg.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || cleanMsg.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || cleanMsg.Contains("超时", StringComparison.OrdinalIgnoreCase);

        (string status, string label, string tone, string advice) = isVerification
            ? ("VerificationBlocked", "需要验证拦截", "error", "触发了站点验证，请补充有效 Cookie、更换镜像域名或切换代理节点")
            : cached.Status == "AuthenticationRequired"
                ? ("AuthenticationRequired", "认证失败", "error", "请核对 API Token 或 Cookie 后重新测试")
                : cached.Status == "RateLimited"
                    ? ("RateLimited", "请求限流", "warning", "来源正在限速，稍后重试即可")
                    : cached.Status == "ConfigurationError"
                        ? ("ConfigurationError", "配置错误", "warning", "请检查填写的服务地址格式是否正确")
                        : isTimeout
                            ? ("Timeout", "连接超时", "error", "连接超时，请检查代理配置、端口或服务是否在线")
                            : ("Unavailable", "暂不可用", "error", "服务当前不可达，请检查服务是否启动或网络代理");

        return new(key, name, category, true, false, status, label, tone,
            impactScope, advice, cleanMsg, cached.ElapsedMilliseconds, cached.TestedAt, cached.LastSuccessfulAt, cached.DiagnosticCode);
    }

    private async Task<ServiceDiagnosticCardDto> BuildFfmpegCardAsync(string checkedAt, CancellationToken cancellationToken)
    {
        const string impact = "自动截图、缩略图、预览图与 GIF 生成";
        if (ffmpegLocator is null) {
            return new("FFmpeg", "FFmpeg", "本地工具", false, false, "Unavailable", "未接入检测", "neutral",
                impact, "请在本地工具区查看 FFmpeg 状态", "未注入定位器", 0, checkedAt);
        }
        FfmpegPluginSettingsDto? pluginSettings = ffmpegSettings is null ? null : await ffmpegSettings.ReadAsync(cancellationToken);
        FfmpegToolStatusDto status = ffmpegLocator.Status(pluginSettings?.ExecutablePath);
        bool enabled = pluginSettings?.Enabled ?? true;
        if (!status.Found) {
            return new("FFmpeg", "FFmpeg", "本地工具", enabled, false, "Unavailable",
                enabled ? "未检测到" : "未检测到（已关闭）", "warning",
                impact, "不影响扫描、播放与同步；需要截图时按插件指引放入 ffmpeg.exe", status.Message, 0, checkedAt);
        }
        if (!enabled) {
            return new("FFmpeg", "FFmpeg", "本地工具", false, true, "Disabled", "已安装但关闭", "neutral",
                impact, "已检测到可执行文件，开启开关即可自动截图", status.Message, 0, checkedAt, checkedAt);
        }
        bool hasProbe = !string.IsNullOrWhiteSpace(status.ProbePath);
        return new("FFmpeg", "FFmpeg", "本地工具", true, true, "Available",
            hasProbe ? "已就绪" : "部分就绪", hasProbe ? "success" : "warning",
            impact, hasProbe ? "当前无需处理" : "未找到 ffprobe，视频时长读取会降级", status.Message, 0, checkedAt, checkedAt);
    }

    public async Task<MetadataProviderContext> FilterMovieProvidersAsync(MetadataProviderContext context, CancellationToken cancellationToken)
    {
        if (!enableNetworkFiltering)
            return context;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (cache.IsEmpty && cooldowns.IsEmpty)
            await RefreshAsync(cancellationToken, force: false);
        else if (refreshedAt != DateTimeOffset.MinValue && now - refreshedAt > CacheTtl)
            // Stale-while-revalidate: avoid stalling all active sync workers on refreshLock every 10 minutes.
            _ = Task.Run(async () => {
                try { await RefreshAsync(CancellationToken.None, force: false); }
                catch { }
            });

        bool allowed(string provider, bool configured)
        {
            if (!configured) return false;
            if (!cache.TryGetValue(provider, out ProviderDiagnosticResult? result) || result.Reachable) return true;
            // Allow half-open retry once per-provider exponential cooldown expires so healthy peers never mask recovery.
            if (cooldowns.TryGetValue(provider, out ProviderCooldownState? state) && now >= state.QuarantinedUntil)
                return true;
            return false;
        }

        if (context.ProviderLog is not null) {
            foreach ((string name, bool configured) in new[] {
                         ("Amane", context.Amane.Enabled),
                         ("MetaTube", context.MetaTube.Enabled),
                         ("Javinizer", context.Javinizer.Enabled),
                         ("JavBus", context.JavBus.Enabled) }) {
                if (configured && !allowed(name, true)
                    && (string.IsNullOrWhiteSpace(context.PreferredSource)
                        || context.PreferredSource.Equals(name, StringComparison.OrdinalIgnoreCase))
                    && cache.TryGetValue(name, out ProviderDiagnosticResult? result))
                    await context.ProviderLog(name, $"来源健康检查未通过（{result.Status}），本次跳过；其他已启用来源继续查询。", cancellationToken);
            }
        }

        return context with {
            Amane = context.Amane with { Enabled = allowed("Amane", context.Amane.Enabled) },
            MetaTube = context.MetaTube with { Enabled = allowed("MetaTube", context.MetaTube.Enabled) },
            Javinizer = context.Javinizer with { Enabled = allowed("Javinizer", context.Javinizer.Enabled) },
            JavBus = context.JavBus with { Enabled = allowed("JavBus", context.JavBus.Enabled) },
        };
    }

    public Task ReportRuntimeFailureAsync(string provider, Exception error, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShouldQuarantineRuntimeFailure(error)) return Task.CompletedTask;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ProviderFailureCategory category = ProviderFailureClassifier.Classify(error);
        // Require >= 3 consecutive timeouts within 60s before quarantining a whole provider;
        // an isolated single slow movie must not block 30-300 healthy movies.
        if (category == ProviderFailureCategory.Timeout)
        {
            TimeoutWindowState nextWindow = timeoutWindows.AddOrUpdate(
                provider,
                _ => new(1, now),
                (_, existing) => now - existing.WindowStart > TimeSpan.FromSeconds(60)
                    ? new(1, now)
                    : new(existing.Count + 1, existing.WindowStart));
            if (nextWindow.Count < 3) return Task.CompletedTask;
            timeoutWindows.TryRemove(provider, out _);
        }
        string message = error.Message;
        string status = ReadinessStatus(new(false, provider, message, 0));
        ProviderDiagnosticResult previous = cache.TryGetValue(provider, out ProviderDiagnosticResult? current)
            ? current
            : new(provider, false, "运行时请求", "当前会话将跳过该来源", message, now.ToString("O"), 0);
        int level = cooldowns.TryGetValue(provider, out ProviderCooldownState? existingCooldown)
            ? Math.Min(existingCooldown.ConsecutiveQuarantines + 1, 4) : 1;
        TimeSpan backoff = status switch {
            "AuthenticationRequired" or "ConfigurationError" => TimeSpan.FromMinutes(10),
            "RateLimited" => TimeSpan.FromSeconds(Math.Min(600, 120 * level)),
            _ => level switch { 1 => TimeSpan.FromSeconds(60), 2 => TimeSpan.FromSeconds(180), _ => TimeSpan.FromMinutes(10) },
        };
        cooldowns[provider] = new(level, now + backoff);
        cache[provider] = previous with {
            Reachable = false,
            Status = status,
            Recommendation = status == "RateLimited" ? "来源正在限速；将在冷却后自动重试或手动重新检测" : "运行时请求失败；将在短时冷却后自动恢复探测",
            Message = message,
            TestedAt = now.ToString("O"),
        };
        providerManager?.ReportHealth(provider, ToEngineStatus(status));
        return Task.CompletedTask;
    }

    internal static bool ShouldQuarantineRuntimeFailure(Exception error)
    {
        string message = error.Message;
        if (message.Contains("path mapping", StringComparison.OrdinalIgnoreCase)
            || message.Contains("media file", StringComparison.OrdinalIgnoreCase)) return false;
        ProviderFailureCategory category = ProviderFailureClassifier.Classify(error);
        if (category == ProviderFailureCategory.Network)
            return error is HttpRequestException or System.Net.Sockets.SocketException;
        if (category == ProviderFailureCategory.Configuration)
            return message.Contains("invalid URL", StringComparison.OrdinalIgnoreCase)
                || message.Contains("invalid URI", StringComparison.OrdinalIgnoreCase)
                || message.Contains("base URL", StringComparison.OrdinalIgnoreCase)
                || message.Contains("配置错误", StringComparison.OrdinalIgnoreCase);
        return category is ProviderFailureCategory.Authentication or ProviderFailureCategory.RateLimited
            or ProviderFailureCategory.Cloudflare
            || (category == ProviderFailureCategory.Timeout
                && error is (HttpRequestException or TaskCanceledException));
    }

    public void RecordManualTestSuccess(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return;
        string now = DateTimeOffset.UtcNow.ToString("O");
        ProviderDiagnosticResult current = cache.TryGetValue(provider, out ProviderDiagnosticResult? existing)
            ? existing
            : new(provider, true, "手动测试连接", "当前无需处理", "手动测试连接成功", now, 0);
        cache[provider] = current with {
            Reachable = true,
            Status = "Available",
            Recommendation = "当前无需处理",
            TestedAt = now,
            LastSuccessfulAt = now,
        };
        cooldowns.TryRemove(provider, out _);
        timeoutWindows.TryRemove(provider, out _);
        providerManager?.ReportHealth(provider, ProviderHealthStatus.Available);
    }

    public Task ReportRuntimeSuccessAsync(string provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string now = DateTimeOffset.UtcNow.ToString("O");
        ProviderDiagnosticResult current = cache.TryGetValue(provider, out ProviderDiagnosticResult? existing)
            ? existing
            : new(provider, true, "运行时请求", "当前无需处理", "运行时请求成功", now, 0);
        cache[provider] = current with {
            Reachable = true,
            Status = "Available",
            Recommendation = "当前无需处理",
            TestedAt = now,
            LastSuccessfulAt = now,
        };
        cooldowns.TryRemove(provider, out _);
        timeoutWindows.TryRemove(provider, out _);
        providerManager?.ReportHealth(provider, ProviderHealthStatus.Available);
        return Task.CompletedTask;
    }

    private IReadOnlyList<ProviderDiagnosticResult> Snapshot()
    {
        string[] order = ["Amane", "MetaTube", "Javinizer", "JavBus"];
        return order.Where(cache.ContainsKey).Select(provider => cache[provider]).ToArray();
    }

    private async Task RefreshAsync(CancellationToken cancellationToken, bool force = false)
    {
        await refreshLock.WaitAsync(cancellationToken);
        try {
            if (!force && !cache.IsEmpty && DateTimeOffset.UtcNow - refreshedAt < TimeSpan.FromSeconds(30))
                return;

            MetadataProviderContext rawContext = await settings.ReadAllContextAsync(cancellationToken);
            MetadataProviderContext context = rawContext with { DiagnosticDryRun = true };

            var probes = new List<(string Scope, Func<Task<ProviderConnectionResult>> Run)>();
            if (context.MetaTube.Enabled)
                probes.Add(("影片搜索 / 演员 / 标签 / 图片", () => metaTube.TestConnectionAsync(context, cancellationToken)));
            else
                cache.TryRemove("MetaTube", out _);
            if (context.JavBus.Enabled)
                probes.Add(("影片标题 / 演员 / 导演 / 系列 / 标签 / 封面", () => javBus.TestConnectionAsync(context, cancellationToken)));
            else
                cache.TryRemove("JavBus", out _);
            if (javinizerMovie is not null && context.Javinizer.Enabled)
                probes.Add(("Javinizer 影片资料 / 演员 / 图片", () => ProbeJavinizerAsync(context, cancellationToken)));
            else
                cache.TryRemove("Javinizer", out _);
            if (amaneMovie is not null && context.Amane.Enabled) {
                probes.Add(("Amane 影片资料 / 图片", () => amaneMovie.TestConnectionAsync(context, cancellationToken)));
            } else if (amaneActors is not null && context.Amane.Enabled) {
                var actorSettings = new WebMetadataSettingsDto(true, 1, context.Amane.BaseUrl, Math.Clamp(context.Amane.TimeoutSeconds, 5, 180),
                    0, context.Amane.ApiToken, context.Amane.DownloadImages, context.Amane.FillMissingOnly);
                probes.Add(("Amane 演员资料 / 别名 / 头像", () => amaneActors.TestConnectionAsync(actorSettings, cancellationToken)));
            } else {
                cache.TryRemove("Amane", out _);
            }

            ProviderDiagnosticResult[] results = await Task.WhenAll(probes.Select(async probe => {
                ProviderConnectionResult result;
                try { result = await probe.Run(); }
                catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    result = new(false, ProviderNameFromScope(probe.Scope), $"Probe failed: {error.Message}", 0);
                }
                return ToDiagnostic(probe.Scope, result, reportHealth: false);
            }));

            foreach (ProviderDiagnosticResult result in results) {
                cache[result.Provider] = result;
                // Dry-run diagnostics must be observation-only. Only an explicit
                // manual test is allowed to clear a business cooldown.
                if (!context.DiagnosticDryRun && result.Reachable) cooldowns.TryRemove(result.Provider, out _);
            }
            refreshedAt = DateTimeOffset.UtcNow;
        } finally {
            refreshLock.Release();
        }
    }

    public Task<ProviderConnectionResult> TestJavinizerConnectionAsync(MetadataProviderContext context, CancellationToken token) =>
        ProbeJavinizerAsync(context, token);

    private async Task<ProviderConnectionResult> ProbeJavinizerAsync(MetadataProviderContext context, CancellationToken token)
    {
        if (javinizerMovie is null)
            return new(false, "Javinizer", "Javinizer 未注册。", 0, "NotConfigured");

        // Always perform a real HTTP probe against the configured BaseUrl + ApiToken so:
        // 1) manual/external Javinizer deployments work on fnOS without being blocked by managed container state, and
        // 2) broken URLs (like container loopback 127.0.0.1:8765) or stale tokens are never reported as false-positive Available.
        ProviderConnectionResult live = await javinizerMovie.TestConnectionAsync(context, token);
        if (live.Success || fnosScraper?.IsSupported != true)
            return live;

        try {
            FnosScraperDeployStatusDto status = await fnosScraper.GetStatusAsync(false, token);
            bool targetsManagedOrLoopback = Uri.TryCreate(context.Javinizer.BaseUrl, UriKind.Absolute, out Uri? configuredUri)
                && (configuredUri.IsLoopback
                    || (!string.IsNullOrWhiteSpace(status.JavinizerUrl)
                        && Uri.TryCreate(status.JavinizerUrl, UriKind.Absolute, out Uri? managedUri)
                        && string.Equals(configuredUri.Host, managedUri.Host, StringComparison.OrdinalIgnoreCase)
                        && configuredUri.Port == managedUri.Port));
            if (targetsManagedOrLoopback) {
                if (!status.JavinizerRunning) {
                    return new(false, "Javinizer",
                        string.IsNullOrWhiteSpace(status.JavinizerError)
                            ? $"NAS 端 Javinizer 容器未运行（状态：{status.JavinizerStatus}），且实测不可达（{live.Message}）。"
                            : $"{status.JavinizerError}（{live.Message}）",
                        live.ElapsedMilliseconds, "ContainerNotRunning");
                }
                if (configuredUri!.IsLoopback && !string.IsNullOrWhiteSpace(status.JavinizerUrl)) {
                    return new(false, "Javinizer",
                        $"当前地址指向容器回环 {context.Javinizer.BaseUrl}（不可达）；NAS 端容器运行于 {status.JavinizerUrl}，请点击「同步地址与 Token」更新。",
                        live.ElapsedMilliseconds, live.DiagnosticCode ?? "ConfigurationError");
                }
                if (!status.JavinizerInitialized || !status.JavinizerTokenReady) {
                    return new(false, "Javinizer",
                        "NAS 端 Javinizer 容器正在首次初始化或尚未生成 Token；请稍候重试或重新同步 Token。",
                        live.ElapsedMilliseconds, "Initializing");
                }
            }
        } catch {
            // Fall back to the real HTTP probe result if reading fnOS status fails.
        }
        return live;
    }

    private ProviderDiagnosticResult ToDiagnostic(string scope, ProviderConnectionResult result,
        ConcurrentDictionary<string, ProviderDiagnosticResult>? targetCache = null, bool reportHealth = true)
    {
        string status = ReadinessStatus(result);
        var lookupCache = targetCache ?? cache;
        string? lastSuccess = result.Success
            ? DateTimeOffset.UtcNow.ToString("O")
            : lookupCache.TryGetValue(result.Provider, out ProviderDiagnosticResult? previous) ? previous.LastSuccessfulAt : null;
        string recommendation = status switch {
            "Available" => "当前无需处理",
            "AuthenticationRequired" => "需要更新认证信息；同步会暂时跳过该来源",
            "RateLimited" => "来源正在限速；稍后重试，本次会话不重复请求",
            "ConfigurationError" => "检查 Provider 地址和配置",
            _ => "当前不可用；正式同步会暂时跳过该来源",
        };
        if (targetCache is null && reportHealth)
            providerManager?.ReportHealth(result.Provider, ToEngineStatus(status));
        return new(result.Provider, result.Success, scope, recommendation, result.Message,
            DateTimeOffset.UtcNow.ToString("O"), result.ElapsedMilliseconds, status, lastSuccess, result.DiagnosticCode);
    }

    internal static string ReadinessStatus(ProviderConnectionResult result)
    {
        if (result.Success)
            return "Available";
        if (result.Message.Contains("401", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("403", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("login", StringComparison.OrdinalIgnoreCase)) return "AuthenticationRequired";
        if (result.Message.Contains("429", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("rate", StringComparison.OrdinalIgnoreCase)) return "RateLimited";
        if (result.Message.Contains("invalid URL", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("invalid URI", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("URL 无效", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("URL 未配置", StringComparison.OrdinalIgnoreCase)
            || result.Message.Contains("配置错误", StringComparison.OrdinalIgnoreCase)) return "ConfigurationError";
        return "Unavailable";
    }

    private static string ProviderNameFromScope(string scope) =>
        scope.Contains("Amane", StringComparison.OrdinalIgnoreCase) ? "Amane"
        : scope.Contains("Javinizer", StringComparison.OrdinalIgnoreCase) ? "Javinizer"
        : scope.Contains("导演", StringComparison.OrdinalIgnoreCase) ? "JavBus"
        : "MetaTube";

    private static ProviderHealthStatus ToEngineStatus(string status) => status switch {
        "Available" => ProviderHealthStatus.Available,
        "Partial" => ProviderHealthStatus.Partial,
        "AuthenticationRequired" => ProviderHealthStatus.AuthenticationRequired,
        "RateLimited" => ProviderHealthStatus.RateLimited,
        "ConfigurationError" or "PathMappingMissing" => ProviderHealthStatus.ConfigurationError,
        "ParserBroken" => ProviderHealthStatus.ParserBroken,
        "Unsupported" => ProviderHealthStatus.Unsupported,
        _ => ProviderHealthStatus.Offline,
    };
}
