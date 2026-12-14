using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed record FnosScraperDeployCommand(
    string Action,
    int? AmanePort = null,
    int? MetaTubePort = null,
    string? ProxyUrl = null,
    int? JavinizerPort = null);

public sealed record FnosScraperDeployStatusDto(
    bool Supported,
    string ProjectName,
    string StackDir,
    bool ComposeExists,
    bool DockerAvailable,
    string DockerVersion,
    string State,
    string Stage,
    string Action,
    string RequestId,
    string HostLanIp,
    int AmanePort,
    int MetaTubePort,
    string AmaneUrl,
    bool AmaneExists,
    bool AmaneRunning,
    string AmaneStatus,
    bool AmaneTokenReady,
    string AmaneToken,
    string MetaTubeUrl,
    bool MetaTubeExists,
    bool MetaTubeRunning,
    string MetaTubeStatus,
    string ConfiguredProxy,
    string Message,
    string Error,
    long UpdatedAt,
    int JavinizerPort = 8765,
    string JavinizerUrl = "",
    bool JavinizerExists = false,
    bool JavinizerRunning = false,
    string JavinizerStatus = "",
    bool AmaneImageExists = false,
    bool MetaTubeImageExists = false,
    bool JavinizerImageExists = false,
    bool ComposeOutdated = false,
    IReadOnlyList<string>? MissingImages = null,
    IReadOnlyList<string>? MissingServices = null,
    bool JavinizerInitialized = false,
    bool JavinizerTokenReady = false,
    string JavinizerToken = "",
    string JavinizerError = "",
    string AmaneDiagnostic = "",
    string MetaTubeDiagnostic = "",
    string JavinizerDiagnostic = "",
    FnosScraperFailureDto? LastFailure = null);

public sealed record FnosScraperSettingsSyncResultDto(
    bool Success,
    string Message,
    string AmaneUrl,
    string MetaTubeUrl,
    string JavinizerUrl,
    bool AmaneTokenReady,
    bool JavinizerTokenReady);

public sealed record FnosScraperFailureDto(
    string State,
    string Stage,
    string Message,
    string Error,
    string Action,
    string RequestId,
    long UpdatedAt,
    IReadOnlyDictionary<string, string>? ServiceDiagnostics = null);

public sealed record FnosScraperLogsDto(
    string Service,
    string Container,
    IReadOnlyList<string> Lines,
    string Message,
    long UpdatedAt);

/// <summary>
/// Mediates optional, user-initiated deployment of the standalone `lmm-scraper`
/// Docker Compose project on fnOS through the shared bounded `/run/localmediamanager`
/// IPC directory without exposing Docker socket access to the Server container.
/// </summary>
public sealed partial class FnosScraperDeployService
{
    private const int DefaultAmanePort = 18086;
    private const int DefaultMetaTubePort = 8080;
    private const int DefaultJavinizerPort = 8765;
    private const string DefaultProjectName = "lmm-scraper";
    private static readonly HashSet<string> AllowedActions = new(StringComparer.Ordinal)
    {
        "deploy", "start", "stop", "restart", "pull", "remove", "status",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string runDirectory;
    private readonly string? hostDataPath;

    public FnosScraperDeployService(string? fnosHostDataPath, string runDirectory = "/run/localmediamanager")
    {
        hostDataPath = string.IsNullOrWhiteSpace(fnosHostDataPath) ? null : fnosHostDataPath.Trim();
        this.runDirectory = string.IsNullOrWhiteSpace(runDirectory) ? "/run/localmediamanager" : runDirectory.Trim();
    }

    public bool IsSupported => hostDataPath is not null;

    private string StatusFilePath => Path.Combine(runDirectory, "scraper-deploy-status.json");
    private string RequestFilePath => Path.Combine(runDirectory, "scraper-deploy-request.json");
    private string TokenFilePath => Path.Combine(runDirectory, "scraper-amane-token");
    private string JavinizerTokenFilePath => Path.Combine(runDirectory, "scraper-javinizer-token");

    public async Task<FnosScraperDeployStatusDto> GetStatusAsync(bool requestRefresh, CancellationToken token)
    {
        if (!IsSupported)
            return UnsupportedStatus();

        if (requestRefresh && !File.Exists(RequestFilePath))
        {
            var statusSnapshot = await ReadPersistedStatusAsync(token);
            if (!string.Equals(statusSnapshot?.State, "running", StringComparison.OrdinalIgnoreCase))
            {
                await WriteRequestAsync(new ScraperRequestPayload(
                    "status",
                    Guid.NewGuid().ToString("N")[..16],
                    statusSnapshot?.AmanePort is > 0 ? statusSnapshot.AmanePort : DefaultAmanePort,
                    statusSnapshot?.MetaTubePort is > 0 ? statusSnapshot.MetaTubePort : DefaultMetaTubePort,
                    statusSnapshot?.ConfiguredProxy ?? "",
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    statusSnapshot?.JavinizerPort is > 0 ? statusSnapshot.JavinizerPort : DefaultJavinizerPort), token);
            }
        }

        PersistedStatus? current = await ReadPersistedStatusAsync(token);
        ScraperRequestPayload? pending = await ReadPendingRequestAsync(token);
        string amaneToken = await ReadAmaneTokenAsync(token);
        string javinizerToken = await ReadTokenFileAsync(JavinizerTokenFilePath, token);
        if (pending is not null
            && !string.Equals(current?.RequestId, pending.RequestId, StringComparison.Ordinal))
        {
            string hostIp = current?.HostLanIp ?? "";
            int amanePort = pending.AmanePort is >= 1024 and <= 65535 ? pending.AmanePort : DefaultAmanePort;
            int metaTubePort = pending.MetaTubePort is >= 1024 and <= 65535 ? pending.MetaTubePort : DefaultMetaTubePort;
            int javinizerPort = pending.JavinizerPort is int jp and >= 1024 and <= 65535 ? jp : DefaultJavinizerPort;
            return new FnosScraperDeployStatusDto(
                Supported: true,
                ProjectName: DefaultProjectName,
                StackDir: current?.StackDir ?? "",
                ComposeExists: current?.ComposeExists ?? false,
                DockerAvailable: current?.DockerAvailable ?? true,
                DockerVersion: current?.DockerVersion ?? "",
                State: "queued",
                Stage: "queued",
                Action: pending.Action,
                RequestId: pending.RequestId,
                HostLanIp: hostIp,
                AmanePort: amanePort,
                MetaTubePort: metaTubePort,
                AmaneUrl: BuildServiceUrl(hostIp, amanePort),
                AmaneExists: current?.AmaneExists ?? false,
                AmaneRunning: current?.AmaneRunning ?? false,
                AmaneStatus: current?.AmaneStatus ?? "排队中",
                AmaneTokenReady: !string.IsNullOrWhiteSpace(amaneToken),
                AmaneToken: "",
                MetaTubeUrl: BuildServiceUrl(hostIp, metaTubePort),
                MetaTubeExists: current?.MetaTubeExists ?? false,
                MetaTubeRunning: current?.MetaTubeRunning ?? false,
                MetaTubeStatus: current?.MetaTubeStatus ?? "排队中",
                ConfiguredProxy: pending.ProxyUrl,
                Message: DescribeQueuedAction(pending.Action),
                Error: "",
                UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                JavinizerPort: javinizerPort,
                JavinizerUrl: BuildServiceUrl(hostIp, javinizerPort),
                JavinizerExists: current?.JavinizerExists ?? false,
                JavinizerRunning: current?.JavinizerRunning ?? false,
                JavinizerStatus: current?.JavinizerStatus ?? "排队中",
                AmaneImageExists: current?.AmaneImageExists ?? false,
                MetaTubeImageExists: current?.MetaTubeImageExists ?? false,
                JavinizerImageExists: current?.JavinizerImageExists ?? false,
                ComposeOutdated: current?.ComposeOutdated ?? false,
                MissingImages: current?.MissingImages,
                MissingServices: current?.MissingServices,
                JavinizerInitialized: current?.JavinizerInitialized ?? false,
                JavinizerTokenReady: !string.IsNullOrWhiteSpace(javinizerToken),
                JavinizerToken: "");
        }

        if (current is null)
        {
            return new FnosScraperDeployStatusDto(
                Supported: true,
                ProjectName: DefaultProjectName,
                StackDir: "",
                ComposeExists: false,
                DockerAvailable: false,
                DockerVersion: "",
                State: requestRefresh ? "queued" : "idle",
                Stage: requestRefresh ? "waiting-host-poll" : "idle",
                Action: "status",
                RequestId: "",
                HostLanIp: "",
                AmanePort: DefaultAmanePort,
                MetaTubePort: DefaultMetaTubePort,
                AmaneUrl: "",
                AmaneExists: false,
                AmaneRunning: false,
                AmaneStatus: "未检测",
                AmaneTokenReady: !string.IsNullOrWhiteSpace(amaneToken),
                AmaneToken: "",
                MetaTubeUrl: "",
                MetaTubeExists: false,
                MetaTubeRunning: false,
                MetaTubeStatus: "未检测",
                ConfiguredProxy: "",
                Message: "正在同步 NAS Docker 与同步服务状态，请稍候数秒…",
                Error: "",
                UpdatedAt: 0,
                JavinizerTokenReady: !string.IsNullOrWhiteSpace(javinizerToken),
                JavinizerToken: "");
        }

        return ToDto(current, amaneToken, javinizerToken);
    }

    private static string DescribeQueuedAction(string action) => action switch
    {
        "deploy" => "已提交 NAS 一键部署任务（约 15～90 秒，首次拉取镜像需视网络耗时），系统正在后台自动创建独立项目 lmm-scraper…",
        "pull" => "已提交更新同步镜像任务，系统正在后台拉取并重启容器…",
        "start" => "已提交启动 NAS 同步容器任务…",
        "stop" => "已提交停止 NAS 同步容器任务…",
        "restart" => "已提交重启 NAS 同步容器任务…",
        "remove" => "已提交移除 NAS 同步容器任务（数据目录会保留）…",
        "refresh" => "正在排队刷新 NAS 同步服务状态…",
        _ => "正在排队执行 NAS 同步服务操作…",
    };

    private async Task<ScraperRequestPayload?> ReadPendingRequestAsync(CancellationToken token)
    {
        if (!File.Exists(RequestFilePath))
            return null;
        try
        {
            string raw = await File.ReadAllTextAsync(RequestFilePath, token);
            return JsonSerializer.Deserialize<ScraperRequestPayload>(raw, JsonOptions);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    public async Task<FnosScraperDeployStatusDto> EnqueueActionAsync(FnosScraperDeployCommand command, CancellationToken token)
    {
        if (!IsSupported)
            throw new ArgumentException("当前不是由 fnOS 管理的 NAS 运行环境，不能触发 NAS 端一键部署。", nameof(command));

        string action = (command.Action ?? "").Trim().ToLowerInvariant();
        if (!AllowedActions.Contains(action))
            throw new ArgumentException("不支持的 NAS 同步部署操作。", nameof(command.Action));

        PersistedStatus? previous = await ReadPersistedStatusAsync(token);
        int defaultAmane = previous?.AmanePort is >= 1024 and <= 65535 ? previous.AmanePort : DefaultAmanePort;
        int defaultMetaTube = previous?.MetaTubePort is >= 1024 and <= 65535 ? previous.MetaTubePort : DefaultMetaTubePort;
        int defaultJavinizer = previous?.JavinizerPort is >= 1024 and <= 65535 ? previous.JavinizerPort : DefaultJavinizerPort;

        int amanePort = ValidatePort(command.AmanePort, defaultAmane, "Amane 端口");
        int metaTubePort = ValidatePort(command.MetaTubePort, defaultMetaTube, "MetaTube 端口");
        int javinizerPort = ValidatePort(command.JavinizerPort, defaultJavinizer, "Javinizer 端口");
        if (amanePort == metaTubePort || amanePort == javinizerPort || metaTubePort == javinizerPort)
            throw new ArgumentException("Amane、MetaTube 与 Javinizer 端口不能相同。");

        string proxyUrl = ValidateProxyUrl(command.ProxyUrl);
        if (string.IsNullOrWhiteSpace(proxyUrl) && action is "deploy" or "pull" or "start")
            proxyUrl = LocalProxyRelayService.DefaultContainerRelayUrl;
        string requestId = Guid.NewGuid().ToString("N")[..16];

        await WriteRequestAsync(new ScraperRequestPayload(
            action,
            requestId,
            amanePort,
            metaTubePort,
            proxyUrl,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            javinizerPort), token);

        string amaneToken = await ReadAmaneTokenAsync(token);
        string javinizerToken = await ReadTokenFileAsync(JavinizerTokenFilePath, token);
        string hostIp = previous?.HostLanIp ?? "";
        string queuedMsg = action switch
        {
            "deploy" => "已提交 NAS 一键部署任务（约 15～90 秒，首次拉取镜像需视网络耗时），系统正在后台自动创建独立项目 lmm-scraper…",
            "pull" => "已提交更新同步镜像任务，系统正在后台拉取并重启容器…",
            "start" => "已提交启动 NAS 同步容器任务…",
            "stop" => "已提交停止 NAS 同步容器任务…",
            "restart" => "已提交重启 NAS 同步容器任务…",
            "remove" => "已提交移除 NAS 同步容器任务（数据目录会保留）…",
            _ => "已提交状态刷新任务…",
        };

        return new FnosScraperDeployStatusDto(
            Supported: true,
            ProjectName: DefaultProjectName,
            StackDir: previous?.StackDir ?? "",
            ComposeExists: previous?.ComposeExists ?? false,
            DockerAvailable: previous?.DockerAvailable ?? true,
            DockerVersion: previous?.DockerVersion ?? "",
            State: "queued",
            Stage: "queued",
            Action: action,
            RequestId: requestId,
            HostLanIp: hostIp,
            AmanePort: amanePort,
            MetaTubePort: metaTubePort,
            AmaneUrl: BuildServiceUrl(hostIp, amanePort),
            AmaneExists: previous?.AmaneExists ?? false,
            AmaneRunning: previous?.AmaneRunning ?? false,
            AmaneStatus: previous?.AmaneStatus ?? "排队中",
            AmaneTokenReady: !string.IsNullOrWhiteSpace(amaneToken),
            AmaneToken: "",
            MetaTubeUrl: BuildServiceUrl(hostIp, metaTubePort),
            MetaTubeExists: previous?.MetaTubeExists ?? false,
            MetaTubeRunning: previous?.MetaTubeRunning ?? false,
            MetaTubeStatus: previous?.MetaTubeStatus ?? "排队中",
            ConfiguredProxy: proxyUrl,
            Message: queuedMsg,
            Error: "",
            UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            JavinizerPort: javinizerPort,
            JavinizerUrl: BuildServiceUrl(hostIp, javinizerPort),
            JavinizerExists: previous?.JavinizerExists ?? false,
            JavinizerRunning: previous?.JavinizerRunning ?? false,
            JavinizerStatus: previous?.JavinizerStatus ?? "排队中",
            AmaneImageExists: previous?.AmaneImageExists ?? false,
            MetaTubeImageExists: previous?.MetaTubeImageExists ?? false,
            JavinizerImageExists: previous?.JavinizerImageExists ?? false,
            ComposeOutdated: previous?.ComposeOutdated ?? false,
            MissingImages: previous?.MissingImages,
            MissingServices: previous?.MissingServices,
            JavinizerInitialized: previous?.JavinizerInitialized ?? false,
            JavinizerTokenReady: !string.IsNullOrWhiteSpace(javinizerToken),
            JavinizerToken: "",
            JavinizerError: previous?.JavinizerError ?? "");
    }

    internal static int ValidatePort(int? value, int fallback, string label)
    {
        if (value is null)
            return fallback;
        if (value < 1024 || value > 65535)
            throw new ArgumentException($"{label}必须在 1024 到 65535 之间。");
        return value.Value;
    }

    internal static string ValidateProxyUrl(string? raw)
    {
        string trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0)
            return "";
        if (ForbiddenProxyCharPattern().IsMatch(trimmed))
            throw new ArgumentException("容器代理地址包含非法空白或特殊字符。");
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host))
            throw new ArgumentException("容器代理地址仅支持 http:// 或 https:// 协议（不支持 socks5://）。");
        return trimmed;
    }

    private static string BuildServiceUrl(string? hostIp, int port) =>
        string.IsNullOrWhiteSpace(hostIp) ? "" : $"http://{hostIp.Trim()}:{port}/";

    private FnosScraperDeployStatusDto ToDto(PersistedStatus persisted, string amaneToken, string javinizerToken)
    {
        int amanePort = persisted.AmanePort is >= 1024 and <= 65535 ? persisted.AmanePort : DefaultAmanePort;
        int metaTubePort = persisted.MetaTubePort is >= 1024 and <= 65535 ? persisted.MetaTubePort : DefaultMetaTubePort;
        int javinizerPort = persisted.JavinizerPort is >= 1024 and <= 65535 ? persisted.JavinizerPort : DefaultJavinizerPort;
        string hostIp = persisted.HostLanIp ?? "";
        bool hasToken = !string.IsNullOrWhiteSpace(amaneToken);
        bool hasJavinizerToken = !string.IsNullOrWhiteSpace(javinizerToken);
        string Diagnostic(string key) => persisted.ServiceDiagnostics is not null
            && persisted.ServiceDiagnostics.TryGetValue(key, out string? value) ? value : "";
        return new FnosScraperDeployStatusDto(
            Supported: true,
            ProjectName: string.IsNullOrWhiteSpace(persisted.ProjectName) ? DefaultProjectName : persisted.ProjectName,
            StackDir: persisted.StackDir ?? "",
            ComposeExists: persisted.ComposeExists,
            DockerAvailable: persisted.DockerAvailable,
            DockerVersion: persisted.DockerVersion ?? "",
            State: string.IsNullOrWhiteSpace(persisted.State) ? "idle" : persisted.State,
            Stage: string.IsNullOrWhiteSpace(persisted.Stage) ? "idle" : persisted.Stage,
            Action: persisted.Action ?? "",
            RequestId: persisted.RequestId ?? "",
            HostLanIp: hostIp,
            AmanePort: amanePort,
            MetaTubePort: metaTubePort,
            AmaneUrl: BuildServiceUrl(hostIp, amanePort),
            AmaneExists: persisted.AmaneExists,
            AmaneRunning: persisted.AmaneRunning,
            AmaneStatus: persisted.AmaneStatus ?? "未创建",
            AmaneTokenReady: persisted.AmaneTokenReady && hasToken || hasToken,
            AmaneToken: "",
            MetaTubeUrl: BuildServiceUrl(hostIp, metaTubePort),
            MetaTubeExists: persisted.MetaTubeExists,
            MetaTubeRunning: persisted.MetaTubeRunning,
            MetaTubeStatus: persisted.MetaTubeStatus ?? "未创建",
            ConfiguredProxy: persisted.ConfiguredProxy ?? "",
            Message: persisted.Message ?? "",
            Error: persisted.Error ?? "",
            UpdatedAt: persisted.UpdatedAt,
            JavinizerPort: javinizerPort,
            JavinizerUrl: BuildServiceUrl(hostIp, javinizerPort),
            JavinizerExists: persisted.JavinizerExists,
            JavinizerRunning: persisted.JavinizerRunning,
            JavinizerStatus: persisted.JavinizerStatus ?? "未创建",
            AmaneImageExists: persisted.AmaneImageExists,
            MetaTubeImageExists: persisted.MetaTubeImageExists,
            JavinizerImageExists: persisted.JavinizerImageExists,
            ComposeOutdated: persisted.ComposeOutdated,
            MissingImages: persisted.MissingImages,
            MissingServices: persisted.MissingServices,
            JavinizerInitialized: persisted.JavinizerInitialized,
            JavinizerTokenReady: (persisted.JavinizerTokenReady && hasJavinizerToken) || hasJavinizerToken,
            JavinizerToken: "",
            JavinizerError: persisted.JavinizerError ?? "",
            AmaneDiagnostic: persisted.AmaneDiagnostic ?? Diagnostic("amane"),
            MetaTubeDiagnostic: persisted.MetaTubeDiagnostic ?? Diagnostic("metatube"),
            JavinizerDiagnostic: persisted.JavinizerDiagnostic ?? Diagnostic("javinizer"),
            LastFailure: persisted.LastFailure);
    }

    private static FnosScraperDeployStatusDto UnsupportedStatus() =>
        new(
            Supported: false,
            ProjectName: DefaultProjectName,
            StackDir: "",
            ComposeExists: false,
            DockerAvailable: false,
            DockerVersion: "",
            State: "unsupported",
            Stage: "unsupported",
            Action: "",
            RequestId: "",
            HostLanIp: "",
            AmanePort: DefaultAmanePort,
            MetaTubePort: DefaultMetaTubePort,
            AmaneUrl: "",
            AmaneExists: false,
            AmaneRunning: false,
            AmaneStatus: "未启用",
            AmaneTokenReady: false,
            AmaneToken: "",
            MetaTubeUrl: "",
            MetaTubeExists: false,
            MetaTubeRunning: false,
            MetaTubeStatus: "未启用",
            ConfiguredProxy: "",
            Message: "当前运行环境不支持应用内 NAS 一键部署，请使用手动 Docker Compose 模板。",
            Error: "",
            UpdatedAt: 0);

    /// <summary>Reads the local token handoff files for server-side settings
    /// synchronization. Tokens never leave the host through the status DTO.</summary>
    public async Task<(string AmaneToken, string JavinizerToken)> ReadTokensAsync(CancellationToken token)
    {
        if (!IsSupported) return ("", "");
        string amane = await ReadAmaneTokenAsync(token);
        string javinizer = await ReadTokenFileAsync(JavinizerTokenFilePath, token);
        return (amane.Trim(), javinizer.Trim());
    }

    public async Task<FnosScraperLogsDto> GetLogsAsync(string? service, int tail, CancellationToken token)
    {
        if (!IsSupported)
            throw new ArgumentException("当前不是由 fnOS 管理的 NAS 运行环境。", nameof(service));
        string key = (service ?? "").Trim().ToLowerInvariant() switch
        {
            "amane" => "amane",
            "metatube" or "meta_tube" => "metatube",
            "javinizer" => "javinizer",
            _ => throw new ArgumentException("不支持的刮削服务名称。", nameof(service)),
        };
        string container = key switch
        {
            "amane" => "lmm-amane",
            "metatube" => "lmm-metatube",
            _ => "lmm-javinizer",
        };
        string path = Path.Combine(runDirectory, $"scraper-{key}-logs.txt");
        DateTime before = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        bool stale = before == DateTime.MinValue || DateTime.UtcNow - before > TimeSpan.FromSeconds(10);
        if (stale && !File.Exists(RequestFilePath))
        {
            // The Server container has no Docker socket. Ask the privileged
            // fnOS helper to refresh live logs, then give its poll loop a short
            // chance to write the file before falling back to the cached copy.
            await RequestStatusRefreshAsync(token);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(150, token);
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > before) break;
            }
        }
        if (!File.Exists(path))
        {
            return new FnosScraperLogsDto(key, container, [], "已请求刷新实时容器日志；请稍后重新打开日志。",
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        string[] all = await File.ReadAllLinesAsync(path, token);
        int count = Math.Clamp(tail <= 0 ? 50 : tail, 1, 200);
        string[] lines = all.TakeLast(count)
            .Select(RedactLogLine)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        long updatedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds();
        return new FnosScraperLogsDto(key, container, lines,
            lines.Length == 0 ? "日志为空。" : $"最近 {lines.Length} 行（已脱敏）。", updatedAt);
    }

    private static string RedactLogLine(string line)
    {
        string result = TokenLikePattern().Replace(line, "$1<redacted>");
        result = BearerPattern().Replace(result, "$1<redacted>");
        result = SessionPattern().Replace(result, "$1<redacted>");
        return result;
    }

    private async Task<PersistedStatus?> ReadPersistedStatusAsync(CancellationToken token)
    {
        if (!File.Exists(StatusFilePath))
            return null;
        try
        {
            string raw = await File.ReadAllTextAsync(StatusFilePath, token);
            return JsonSerializer.Deserialize<PersistedStatus>(raw, JsonOptions);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    private Task<string> ReadAmaneTokenAsync(CancellationToken token) =>
        ReadTokenFileAsync(TokenFilePath, token);

    private static async Task<string> ReadTokenFileAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path))
            return "";
        try
        {
            return (await File.ReadAllTextAsync(path, token)).Trim();
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private async Task RequestStatusRefreshAsync(CancellationToken token)
    {
        PersistedStatus? snapshot = await ReadPersistedStatusAsync(token);
        await WriteRequestAsync(new ScraperRequestPayload(
            "status",
            Guid.NewGuid().ToString("N")[..16],
            snapshot?.AmanePort is > 0 ? snapshot.AmanePort : DefaultAmanePort,
            snapshot?.MetaTubePort is > 0 ? snapshot.MetaTubePort : DefaultMetaTubePort,
            snapshot?.ConfiguredProxy ?? "",
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            snapshot?.JavinizerPort is > 0 ? snapshot.JavinizerPort : DefaultJavinizerPort), token);
    }

    private async Task WriteRequestAsync(ScraperRequestPayload payload, CancellationToken token)
    {
        Directory.CreateDirectory(runDirectory);
        string tmp = RequestFilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        string json = JsonSerializer.Serialize(payload, JsonOptions) + "\n";
        await File.WriteAllTextAsync(tmp, json, token);
        File.Move(tmp, RequestFilePath, true);
    }

    private sealed record ScraperRequestPayload(
        string Action,
        string RequestId,
        int AmanePort,
        int MetaTubePort,
        string ProxyUrl,
        long RequestedAt,
        int? JavinizerPort = null);

    private sealed record PersistedStatus(
        [property: JsonPropertyName("projectName")] string? ProjectName,
        [property: JsonPropertyName("stackDir")] string? StackDir,
        [property: JsonPropertyName("composeExists")] bool ComposeExists,
        [property: JsonPropertyName("dockerAvailable")] bool DockerAvailable,
        [property: JsonPropertyName("dockerVersion")] string? DockerVersion,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("stage")] string? Stage,
        [property: JsonPropertyName("action")] string? Action,
        [property: JsonPropertyName("requestId")] string? RequestId,
        [property: JsonPropertyName("hostLanIp")] string? HostLanIp,
        [property: JsonPropertyName("amanePort")] int AmanePort,
        [property: JsonPropertyName("metaTubePort")] int MetaTubePort,
        [property: JsonPropertyName("amaneExists")] bool AmaneExists,
        [property: JsonPropertyName("amaneRunning")] bool AmaneRunning,
        [property: JsonPropertyName("amaneStatus")] string? AmaneStatus,
        [property: JsonPropertyName("amaneTokenReady")] bool AmaneTokenReady,
        [property: JsonPropertyName("metaTubeExists")] bool MetaTubeExists,
        [property: JsonPropertyName("metaTubeRunning")] bool MetaTubeRunning,
        [property: JsonPropertyName("metaTubeStatus")] string? MetaTubeStatus,
        [property: JsonPropertyName("configuredProxy")] string? ConfiguredProxy,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("updatedAt")] long UpdatedAt,
        [property: JsonPropertyName("javinizerPort")] int JavinizerPort = DefaultJavinizerPort,
        [property: JsonPropertyName("javinizerExists")] bool JavinizerExists = false,
        [property: JsonPropertyName("javinizerRunning")] bool JavinizerRunning = false,
        [property: JsonPropertyName("javinizerStatus")] string? JavinizerStatus = null,
        [property: JsonPropertyName("amaneImageExists")] bool AmaneImageExists = false,
        [property: JsonPropertyName("metaTubeImageExists")] bool MetaTubeImageExists = false,
        [property: JsonPropertyName("javinizerImageExists")] bool JavinizerImageExists = false,
        [property: JsonPropertyName("composeOutdated")] bool ComposeOutdated = false,
        [property: JsonPropertyName("missingImages")] IReadOnlyList<string>? MissingImages = null,
        [property: JsonPropertyName("missingServices")] IReadOnlyList<string>? MissingServices = null,
        [property: JsonPropertyName("javinizerInitialized")] bool JavinizerInitialized = false,
        [property: JsonPropertyName("javinizerTokenReady")] bool JavinizerTokenReady = false,
        [property: JsonPropertyName("javinizerError")] string? JavinizerError = null,
        [property: JsonPropertyName("amaneDiagnostic")] string? AmaneDiagnostic = null,
        [property: JsonPropertyName("metaTubeDiagnostic")] string? MetaTubeDiagnostic = null,
        [property: JsonPropertyName("javinizerDiagnostic")] string? JavinizerDiagnostic = null,
        [property: JsonPropertyName("serviceDiagnostics")] Dictionary<string, string>? ServiceDiagnostics = null,
        [property: JsonPropertyName("lastFailure")] FnosScraperFailureDto? LastFailure = null);

    [GeneratedRegex("[\\s\"'`$|&;<>\\\\\\x00-\\x1f\\x7f]")]
    private static partial Regex ForbiddenProxyCharPattern();

    [GeneratedRegex(@"(?i)(token|password|secret|authorization)[^=:\n]*[=:]\s*\S+")]
    private static partial Regex TokenLikePattern();

    [GeneratedRegex(@"(?i)(authorization:\s*bearer\s+)\S+")]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?i)(javinizer_session=)[^;\s]+")]
    private static partial Regex SessionPattern();
}

