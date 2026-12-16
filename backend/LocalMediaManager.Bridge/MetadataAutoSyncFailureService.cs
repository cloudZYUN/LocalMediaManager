using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record SyncFailureSummary(string Category, string Label, string Advice, string? Detail,
    string? FailedAt = null, long? TaskId = null, string? Provider = null, string? ProxyMode = null, int? HttpStatus = null);

public static class MetadataSyncFailureCatalog
{
    public static SyncFailureSummary Classify(string? status, string? errorMessage, Exception? error = null, string? failedAt = null, long? taskId = null)
    {
        string text = errorMessage?.Trim() ?? error?.Message?.Trim() ?? "";
        string? provider = DetectProvider(text);
        string? proxyMode = DetectProxyMode(text);
        int? httpStatus = DetectHttpStatus(text);

        SyncFailureSummary Make(string category, string label, string advice) =>
            new(category, label, advice, NullIfEmpty(text), failedAt, taskId, provider, proxyMode, httpStatus);

        if (ContainsAny(text, "没有可用于同步的番号", "低于自动同步阈值", "没有番号"))
            return Make("InvalidNumber", "番号无法识别", "请核对文件名或在详情页手动修改番号后重试。");

        if (ContainsAny(text, "geo_restricted", "地域受限", "not-available-in-your-region", "日本节点"))
            return Make("GeoRestricted", "日本站点锁区/受限", "检测到 DMM/MGStage 地域受限或 403，请为同步服务代理切换或分流日本节点。");

        if (ContainsAny(text, "fieldunsupported", "field unsupported", "不支持该字段", "来源不支持", "does not support", "not supported"))
            return Make("FieldUnsupported", "当前来源不支持该字段", "已启用来源不提供所请求的字段；请启用支持该字段的来源后重试。");

        if (ContainsAny(text, "407", "proxy authentication", "代理认证", "proxy connect", "代理连接"))
            return Make("ProxyError", "代理连接失败", "代理无法连接或认证失败（407）；请检查代理地址、账号密码与当前代理模式。");

        bool noExternalProxyDetected = AutoProxyResolver.Shared.LastAllProbesFailed
            && !ContainsAny(text, "127.0.0.1", "localhost", "192.168.", "10.", "172.");

        if (error is TaskCanceledException or TimeoutException
            || ContainsAny(text, "timeout", "timed out", "超时"))
            return noExternalProxyDetected
                ? Make("Timeout", "未检测到可用外网代理", "当前直连外网受阻且未检测到运行中的代理软件（如 Clash / v2rayN）；请先开启代理软件，或前往「设置 → 插件中心」配置代理后重试。")
                : Make("Timeout", "网络或代理超时", $"请求超时（代理模式：{LocalizeProxyMode(proxyMode)}），请检查网络连接、代理设置或来源服务是否繁忙。");

        if (ContainsAny(text, "connection refused", "actively refused", "no connection could be made", "econnrefused", "连接被拒绝", "端口无监听"))
            return Make("ConnectionRefused", "连接被拒绝", "本地或远端服务未启动、端口未监听；请确认服务已运行且地址/端口正确。");

        if (ContainsAny(text, "no such host", "name or service not known", "nodename nor servname", "getaddrinfo", "temporary failure in name resolution", "dns"))
            return noExternalProxyDetected
                ? Make("DnsError", "未检测到可用外网代理", "外网域名无法直连解析且未检测到本机代理软件；请先开启代理软件或在「设置 → 插件中心」配置代理。")
                : Make("DnsError", "域名解析失败", "域名无法解析；请检查 DNS、代理模式与来源地址。");

        if (ContainsAny(text, "ssl", "tls", "certificate", "handshake", "证书", "握手"))
            return noExternalProxyDetected
                ? Make("TlsError", "未检测到可用外网代理", "外网 TLS 握手被中断且未检测到本机代理软件；请先开启代理软件或在「设置 → 插件中心」配置代理。")
                : Make("TlsError", "SSL/TLS 握手失败", "SSL/TLS 握手或证书校验失败；请检查代理、系统时间与目标站点证书。");

        if (httpStatus is >= 500 and <= 599
            || ContainsAny(text, "bad gateway", "service unavailable", "gateway timeout", "internal server error"))
            return Make("Http5xx", "上游服务异常", $"上游返回 HTTP {httpStatus?.ToString() ?? "5xx"}；请稍后重试，或前往「设置 → 系统诊断」检查来源服务状态。");

        if (ContainsAny(text, "driver-verify", "cloudflare", "cf-chl", "cf-turnstile", "authentication", "401", "403", "unauthorized", "forbidden", "token", "需要验证", "认证失败")
            || (ContainsAny(text, "cookie") && !ContainsAny(text, "javdb cookie")))
            return Make("VerificationBlocked", "需要验证拦截", "触发了站点验证或认证失败，请前往「设置 → 插件」更新 Cookie / API Token 或切换代理节点。");

        if (ContainsAny(text, "429", "rate limit", "too many requests", "请求过于频繁", "限流", "限速"))
            return Make("RateLimited", "网站限流", "请求过于频繁被暂时限流，稍后会自动重试。");

        if (ContainsAny(text, "图片写入失败", "nfo 写入失败", "写入失败", "unauthorizedaccess", "access to the path", "disk full", "磁盘", "权限"))
            return Make("WriteError", "资料写入失败", "远端资料已拉取，但本地保存失败，请检查媒体存储目录权限或磁盘空间。");

        if (ContainsAny(text, "未提供", "没有可用图片地址", "未提供可下载的", "来源本身无数据", "暂无可自动匹配", "没有可用的现有图片", "图片下载已关闭"))
            return Make("SourceNoData", "来源暂无该项资料",
                "已启用来源本身未提供对应图片或资料，并非服务故障；可忽略或点击手动上传/更换。");

        if (ContainsAny(text, "未完成健康或路径核查", "健康检查未通过"))
            return Make("HealthSkipped", "来源健康检查跳过",
                "本次执行时部分来源暂时不可达已被跳过，稍后可重试补齐。");

        if (ContainsAny(text, "无法识别番号", "没有有效番号", "缺少番号"))
            return Make("NoCode", "未识别到有效番号",
                "当前影片未识别到标准番号，可进入详情页编辑番号后重新同步。");

        if (error is MetadataNoResultException
            || string.Equals(status, "NoResult", StringComparison.OrdinalIgnoreCase)
            || ContainsAny(text, "未找到", "not found", "404", "没有返回匹配结果"))
            return Make("NotFound", "查无此片",
                ContainsAny(text, "javdb cookie")
                    ? "已启用来源未收录或受限；可在「设置 → 插件 → Amane」补充 JavDB Cookie 或核对番号后在问题页深度重试。"
                    : "已启用来源未收录该番号，可核对番号或点击「选择候选匹配」手动搜索。");

        return Make("ServiceError", "来源服务异常", "远端服务当前不可用或返回异常，请前往「设置 → 系统诊断」或「设置 → 插件中心」检查服务状态。");
    }

    private static string? DetectProvider(string text)
    {
        foreach (string provider in new[] { "Amane", "MetaTube", "JavBus", "Minnano", "Wikipedia JP", "Wikipedia" })
            if (text.Contains(provider, StringComparison.OrdinalIgnoreCase)) return provider;
        return null;
    }

    private static string LocalizeProxyMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch {
        "system" => "自动 / 系统代理",
        "manual" => "手动代理",
        "direct" => "直连",
        "" => "未知",
        _ => mode!,
    };

    private static string? DetectProxyMode(string text)
    {
        Match match = Regex.Match(text, @"(?:代理模式|Proxy\s*Mode|proxy_mode)\s*[:：=]?\s*(System|Manual|Direct)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static int? DetectHttpStatus(string text)
    {
        Match match = Regex.Match(text, @"(?:HTTP\s*)?\b([1-5]\d{2})\b", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out int status) ? status : null;
    }

    public static string SummarizeForCandidateWarning(Exception error)
    {
        SyncFailureSummary summary = Classify(null, error.Message, error);
        return string.IsNullOrWhiteSpace(summary.Detail) ? summary.Label : $"{summary.Label}（{summary.Detail}）";
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool ContainsAny(string text, params string[] needles) =>
        !string.IsNullOrWhiteSpace(text) && needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
}

// Tracks only stable metadata-resource failures. Network and local write failures never enter this state.
public sealed class MetadataAutoSyncFailureService(string databasePath)
{
    public const int ConsecutiveFailureLimit = 3;

    public async Task<bool> ShouldSkipAsync(long movieId, CancellationToken token = default)
    {
        try
        {
            await using SqliteConnection connection = await OpenReadOnlyAsync(token);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT COALESCE((SELECT ValueJson FROM AppSettings WHERE Key='metadata.metatube.skipRepeatedResourceFailures'), 'true'),
                       COALESCE((SELECT ConsecutiveSameReasonCount FROM MetadataAutoSyncFailureStats WHERE MovieId=$movie), 0)
                """;
            command.Parameters.AddWithValueSafe("$movie", movieId);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return false;
            bool enabled = !reader.IsDBNull(0) && ParseBoolean(reader.GetString(0), true);
            return enabled && reader.GetInt32(1) >= ConsecutiveFailureLimit;
        }
        catch (SqliteException)
        {
            // An older database is upgraded before normal task execution. Do not block sync if it is not yet upgraded.
            return false;
        }
    }

    public async Task RecordAutomaticAttemptAsync(long movieId, CancellationToken token = default)
    {
        await ExecuteAsync(movieId, """
            INSERT INTO MetadataAutoSyncFailureStats(MovieId,AutoSyncAttemptCount,ResourceFailureCount,ConsecutiveFailureKind,ConsecutiveSameReasonCount,CreatedAt,UpdatedAt,LastAutoSyncAt)
            VALUES($movie,1,0,NULL,0,$at,$at,$at)
            ON CONFLICT(MovieId) DO UPDATE SET AutoSyncAttemptCount=MetadataAutoSyncFailureStats.AutoSyncAttemptCount+1,LastAutoSyncAt=excluded.LastAutoSyncAt,UpdatedAt=excluded.UpdatedAt
            """, token);
    }

    public async Task RecordResourceFailureAsync(long movieId, string failureKind, string message, CancellationToken token = default)
    {
        string kind = string.IsNullOrWhiteSpace(failureKind) ? "ProviderNoResult" : failureKind;
        await ExecuteAsync(movieId, """
            INSERT INTO MetadataAutoSyncFailureStats(MovieId,AutoSyncAttemptCount,ResourceFailureCount,ConsecutiveFailureKind,ConsecutiveSameReasonCount,LastFailureMessage,CreatedAt,UpdatedAt,LastAutoSyncAt)
            VALUES($movie,0,1,$kind,1,$message,$at,$at,$at)
            ON CONFLICT(MovieId) DO UPDATE SET
                ResourceFailureCount=MetadataAutoSyncFailureStats.ResourceFailureCount+1,
                ConsecutiveSameReasonCount=CASE WHEN MetadataAutoSyncFailureStats.ConsecutiveFailureKind=excluded.ConsecutiveFailureKind THEN MetadataAutoSyncFailureStats.ConsecutiveSameReasonCount+1 ELSE 1 END,
                ConsecutiveFailureKind=excluded.ConsecutiveFailureKind,
                LastFailureMessage=excluded.LastFailureMessage,
                LastAutoSyncAt=excluded.LastAutoSyncAt,
                UpdatedAt=excluded.UpdatedAt
            """, token, ("$kind", kind), ("$message", message));
    }

    public async Task RecordSuccessfulAutomaticSyncAsync(long movieId, CancellationToken token = default)
    {
        await ExecuteAsync(movieId, """
            INSERT INTO MetadataAutoSyncFailureStats(MovieId,AutoSyncAttemptCount,ResourceFailureCount,ConsecutiveFailureKind,ConsecutiveSameReasonCount,CreatedAt,UpdatedAt,LastAutoSyncAt)
            VALUES($movie,0,0,NULL,0,$at,$at,$at)
            ON CONFLICT(MovieId) DO UPDATE SET ConsecutiveFailureKind=NULL,ConsecutiveSameReasonCount=0,LastFailureMessage=NULL,LastAutoSyncAt=excluded.LastAutoSyncAt,UpdatedAt=excluded.UpdatedAt
            """, token);
    }

    private async Task ExecuteAsync(long movieId, string sql, CancellationToken token, params (string Name, object? Value)[] values)
    {
        try
        {
            await using SqliteConnection connection = await OpenAsync(token);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValueSafe("$movie", movieId);
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            foreach ((string name, object? value) in values) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(token);
        }
        catch (SqliteException)
        {
            // Statistics must never make a metadata task fail, especially while an installation is being upgraded.
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadWrite, token);
        return connection;
    }

    private async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadOnly, token);
        return connection;
    }

    private static bool ParseBoolean(string value, bool fallback)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<bool>(value); }
        catch (System.Text.Json.JsonException) { return fallback; }
    }
}
