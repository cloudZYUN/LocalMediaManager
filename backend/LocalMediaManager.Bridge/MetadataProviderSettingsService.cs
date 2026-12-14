using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MetaTubeSettingsDto(
    bool Enabled,
    string BaseUrl,
    int TimeoutSeconds,
    bool DownloadImages,
    bool WriteNfo,
    bool AutoExecute,
    bool NonDestructive,
    bool SkipRepeatedResourceFailures = true);

public sealed record AmaneSiteCookiesDto(
    string JavDb = "",
    string JavBus = "",
    string JavLibrary = "",
    string Dmm = "",
    string Fc2 = "");

public sealed record AmaneSettingsDto(
    bool Enabled,
    string BaseUrl,
    string ApiToken = "",
    int TimeoutSeconds = 120,
    bool DownloadImages = true,
    bool FillMissingOnly = true,
    int ActorProfilePriority = 3,
    AmaneSiteCookiesDto? SiteCookies = null,
    bool SiteCookiesUpdateRequested = false,
    int MaxConcurrent = 3);

public sealed record JavBusSettingsDto(
    bool Enabled,
    int Priority,
    string BaseUrl,
    int TimeoutSeconds,
    int RetryCount,
    string Cookie,
    bool DownloadImages,
    bool FillMissingOnly,
    IReadOnlyList<string>? MirrorUrls = null,
    bool CookieUpdateRequested = false);

public sealed record WebMetadataSettingsDto(
    bool Enabled, int Priority, string BaseUrl, int TimeoutSeconds, int RetryCount,
    string Cookie, bool DownloadImages, bool FillMissingOnly, IReadOnlyList<string>? MirrorUrls = null);

public sealed record ProviderNetworkSettingsDto(string ProxyMode, string ProxyUrl, string Username = "", string Password = "",
    string DirectBypassDomains = "")
{
    public static ProviderNetworkSettingsDto Default => new("System", "");
}

public sealed record MetadataCompletion(bool Exhausted, IReadOnlyList<string> MissingFields,
    IReadOnlyList<string> RemainingProviders, IReadOnlyList<string> FailedProviders, string? StopReason);

public sealed record MetadataProviderContext(MetaTubeSettingsDto MetaTube, JavBusSettingsDto JavBus, string? PreferredSource = null,
    ProviderNetworkSettingsDto? Network = null)
{
    public AmaneSettingsDto Amane { get; init; } = SettingsDefaults.Amane;
    public JavinizerSettingsDto Javinizer { get; init; } = SettingsDefaults.Javinizer;
    public Crawl4AiSettingsDto Crawl4Ai { get; init; } = SettingsDefaults.Crawl4Ai;
    public AiProviderSettingsDto AiProvider { get; init; } = SettingsDefaults.AiProvider;
    public string? CurrentMoviePath { get; init; }
    public IReadOnlySet<string>? RequestedFields { get; init; }
    public IReadOnlySet<string>? EnabledHealthFields { get; init; }
    public IReadOnlySet<string>? MissingFieldsHint { get; init; }
    public bool ForceRefresh { get; init; }
    public Func<string, string, CancellationToken, Task>? ProviderLog { get; init; }
    public Func<string, string, CancellationToken, Task>? ProviderDebugLog { get; init; }
    public Func<string, Exception, CancellationToken, Task>? ProviderFailure { get; init; }
    public Func<string, CancellationToken, Task>? ProviderSuccess { get; init; }
    public Func<string, string, string, CancellationToken, Task>? ResponseCapture { get; init; }
    public Func<string, CancellationToken, Task<long?>>? ReadAmaneRemoteTaskId { get; init; }
    public Func<string, long, CancellationToken, Task>? SaveAmaneRemoteTaskId { get; init; }
    public Func<CancellationToken, Task>? ClearAmaneRemoteTaskId { get; init; }
    public bool DeepRetry { get; init; }
    public bool AllowIncompleteCacheBypass { get; init; }
    public bool DiagnosticDryRun { get; init; }
    public Action<string>? RecordDiagnosticHint { get; init; }
    public Action<TimeSpan>? RecordQueueWait { get; init; }
    public Action<MetadataCompletion>? Completion { get; init; }
    public ProviderNetworkSettingsDto NetworkSettings => Network ?? ProviderNetworkSettingsDto.Default;

    public int TimeoutSeconds(string provider) =>
        provider.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? JavBus.TimeoutSeconds
        : provider.Equals("Amane", StringComparison.OrdinalIgnoreCase) ? Amane.TimeoutSeconds
        : provider.Equals("Javinizer", StringComparison.OrdinalIgnoreCase) ? Javinizer.TimeoutSeconds
        : MetaTube.TimeoutSeconds;

    public bool DownloadImages(string provider) =>
        provider.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? JavBus.DownloadImages
        : provider.Equals("Amane", StringComparison.OrdinalIgnoreCase) ? Amane.DownloadImages
        : provider.Equals("Javinizer", StringComparison.OrdinalIgnoreCase) ? Javinizer.DownloadImages
        : MetaTube.DownloadImages;
}

public sealed record ProviderConnectionResult(bool Success, string Provider, string Message, long ElapsedMilliseconds,
    string? DiagnosticCode = null);

public sealed class MetadataProviderSettingsService(string databasePath)
{
    public async Task<MetaTubeSettingsDto> ReadMetaTubeAsync() => BuildMetaTube(await ReadAllMetadataValuesAsync());

    private readonly object cacheLock = new();
    private string? cachedValuesStamp;
    private Dictionary<string, string>? cachedValues;

    private async Task<Dictionary<string, string>> ReadAllMetadataValuesAsync(CancellationToken token = default)
    {
        string stamp = SqlitePriority.ComputeDatabaseFileStamp(databasePath);
        lock (cacheLock)
        {
            if (cachedValues is not null && string.Equals(cachedValuesStamp, stamp, StringComparison.Ordinal))
                return cachedValues;
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(SqliteOpenMode.ReadOnly);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key,ValueJson FROM AppSettings WHERE Key LIKE 'metadata.%'";
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) values[reader.GetString(0)] = reader.GetString(1);
        string afterStamp = SqlitePriority.ComputeDatabaseFileStamp(databasePath);
        lock (cacheLock)
        {
            cachedValuesStamp = afterStamp;
            cachedValues = values;
        }
        return values;
    }

    internal void InvalidateCache()
    {
        lock (cacheLock)
        {
            cachedValuesStamp = null;
            cachedValues = null;
        }
    }

    public async Task<MetadataProviderContext> ReadAllContextAsync(CancellationToken token = default)
    {
        Dictionary<string, string> values = await ReadAllMetadataValuesAsync(token);
        return new MetadataProviderContext(
            BuildMetaTube(values),
            BuildJavBus(values),
            null,
            BuildNetwork(values))
        {
            Amane = BuildAmane(values),
            Javinizer = BuildJavinizer(values),
            Crawl4Ai = BuildCrawl4Ai(values),
        };
    }

    private static MetaTubeSettingsDto BuildMetaTube(IReadOnlyDictionary<string, string> values)
    {
        MetaTubeSettingsDto defaults = SettingsDefaults.Unified.MetaTube;
        string configuredBaseUrl = Text(values, "metadata.metatube.baseUrl", defaults.BaseUrl);
        string baseUrl = ResolveDockerMetaTubeUrl(configuredBaseUrl, defaults.BaseUrl);
        return new(
            Bool(values, "metadata.metatube.enabled", defaults.Enabled),
            NormalizeBaseUrl(baseUrl),
            Math.Clamp(Int(values, "metadata.metatube.timeoutSeconds", defaults.TimeoutSeconds), 15, 180),
            Bool(values, "metadata.metatube.downloadImages", defaults.DownloadImages),
            true,
            Bool(values, "metadata.metatube.autoExecute", defaults.AutoExecute),
            Bool(values, "metadata.metatube.nonDestructive", defaults.NonDestructive),
            Bool(values, "metadata.metatube.skipRepeatedResourceFailures", defaults.SkipRepeatedResourceFailures));
    }

    private static JavBusSettingsDto BuildJavBus(IReadOnlyDictionary<string, string> values)
    {
        JavBusSettingsDto defaults = SettingsDefaults.JavBus;
        return new(
            Bool(values, "metadata.javbus.enabled", defaults.Enabled),
            Math.Clamp(Int(values, "metadata.javbus.priority", defaults.Priority), 1, 99),
            NormalizeBaseUrl(Text(values, "metadata.javbus.baseUrl", defaults.BaseUrl)),
            Math.Clamp(Int(values, "metadata.javbus.timeoutSeconds", defaults.TimeoutSeconds), 10, 180),
            Math.Clamp(Int(values, "metadata.javbus.retryCount", defaults.RetryCount), 0, 3),
            Text(values, "metadata.javbus.cookie", defaults.Cookie),
            Bool(values, "metadata.javbus.downloadImages", defaults.DownloadImages),
            true,
            UrlList(values, "metadata.javbus.mirrorUrls", defaults.MirrorUrls));
    }

    private static AmaneSettingsDto BuildAmane(IReadOnlyDictionary<string, string> values)
    {
        AmaneSettingsDto defaults = SettingsDefaults.Amane;
        return NormalizeAmane(new(
            Bool(values, "metadata.amane.enabled", defaults.Enabled),
            Text(values, "metadata.amane.baseUrl", defaults.BaseUrl),
            Text(values, "metadata.amane.apiToken", defaults.ApiToken),
            Int(values, "metadata.amane.timeoutSeconds", defaults.TimeoutSeconds),
            Bool(values, "metadata.amane.downloadImages", defaults.DownloadImages),
            Bool(values, "metadata.amane.fillMissingOnly", defaults.FillMissingOnly),
            Int(values, "metadata.amane.actorProfilePriority", defaults.ActorProfilePriority),
            new AmaneSiteCookiesDto(
                Text(values, "metadata.amane.cookie.javdb", ""),
                Text(values, "metadata.amane.cookie.javbus", ""),
                Text(values, "metadata.amane.cookie.javlibrary", ""),
                Text(values, "metadata.amane.cookie.dmm", ""),
                Text(values, "metadata.amane.cookie.fc2", "")),
            SiteCookiesUpdateRequested: false,
            MaxConcurrent: Int(values, "metadata.amane.maxConcurrent", defaults.MaxConcurrent)));
    }

    private static ProviderNetworkSettingsDto BuildNetwork(IReadOnlyDictionary<string, string> values) =>
        NormalizeNetwork(new(
            Text(values, "metadata.network.proxyMode", ProviderNetworkSettingsDto.Default.ProxyMode),
            Text(values, "metadata.network.proxyUrl", ProviderNetworkSettingsDto.Default.ProxyUrl),
            Text(values, "metadata.network.username", ""),
            Text(values, "metadata.network.password", ""),
            Text(values, "metadata.network.directBypassDomains", "")));

    private static WebMetadataSettingsDto BuildWeb(IReadOnlyDictionary<string, string> values, string id, WebMetadataSettingsDto defaults)
    {
        string key = $"metadata.{id}.";
        return new(Bool(values, key + "enabled", defaults.Enabled), Math.Clamp(Int(values, key + "priority", defaults.Priority), 1, 99),
            NormalizeBaseUrl(Text(values, key + "baseUrl", defaults.BaseUrl)), Math.Clamp(Int(values, key + "timeoutSeconds", defaults.TimeoutSeconds), 10, 180),
            Math.Clamp(Int(values, key + "retryCount", defaults.RetryCount), 0, 3), Text(values, key + "cookie", defaults.Cookie),
            Bool(values, key + "downloadImages", defaults.DownloadImages), true, UrlList(values, key + "mirrorUrls", defaults.MirrorUrls));
    }

    private static string ResolveDockerMetaTubeUrl(string configured, string fallback)
    {
        string normalized = configured.Trim().TrimEnd('/');
        bool legacyLoopback = normalized.Equals("http://127.0.0.1:8080", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("http://localhost:8080", StringComparison.OrdinalIgnoreCase);
        bool dockerProviderMode = string.Equals(Environment.GetEnvironmentVariable("LMM_DOCKER_PROVIDER_MODE"), "1", StringComparison.Ordinal);
        string dockerUrl = Environment.GetEnvironmentVariable("LMM_DOCKER_PROVIDER_METATUBE_URL")?.Trim() ?? "";
        // When the fnOS Docker provider is enabled, its Compose service URL is
        // authoritative even if an older settings row still contains a
        // desktop/legacy loopback address (for example 5800/9207).
        if (dockerProviderMode && !string.IsNullOrWhiteSpace(dockerUrl)) return dockerUrl;
        if (!legacyLoopback || !dockerProviderMode)
            return string.IsNullOrWhiteSpace(configured) ? fallback : configured;
        return string.IsNullOrWhiteSpace(dockerUrl) ? configured : dockerUrl;
    }

    public async Task<JavBusSettingsDto> ReadJavBusAsync() => BuildJavBus(await ReadAllMetadataValuesAsync());

    public async Task<AmaneSettingsDto> ReadAmaneAsync() => BuildAmane(await ReadAllMetadataValuesAsync());

    public async Task<ProviderNetworkSettingsDto> ReadNetworkAsync() => BuildNetwork(await ReadAllMetadataValuesAsync());
    public Task<WebMetadataSettingsDto> ReadMinnanoAsync() => ReadWebAsync("minnano", SettingsDefaults.Minnano);
    public Task<WebMetadataSettingsDto> ReadWikipediaJpAsync() => ReadWebAsync("wikipediaJp", SettingsDefaults.WikipediaJp);

    public async Task<MetaTubeSettingsDto> SaveMetaTubeAsync(MetaTubeSettingsDto input)
    {
        if (!Uri.TryCreate(input.BaseUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("MetaTube 地址必须是有效的 HTTP 或 HTTPS URL。");
        var clean = input with {
            BaseUrl = NormalizeBaseUrl(uri.ToString()),
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds, 15, 180),
            WriteNfo = true,
            NonDestructive = true,
        };
        await using var connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await using var transaction = await connection.BeginTransactionAsync();
        await StoreAsync(connection, transaction, "metadata.metatube.enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, "metadata.metatube.baseUrl", clean.BaseUrl, "string");
        await StoreAsync(connection, transaction, "metadata.metatube.timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, "metadata.metatube.downloadImages", clean.DownloadImages, "boolean");
        await StoreAsync(connection, transaction, "metadata.metatube.writeNfo", clean.WriteNfo, "boolean");
        await StoreAsync(connection, transaction, "metadata.metatube.autoExecute", clean.AutoExecute, "boolean");
        await StoreAsync(connection, transaction, "metadata.metatube.nonDestructive", true, "boolean");
        await StoreAsync(connection, transaction, "metadata.metatube.skipRepeatedResourceFailures", clean.SkipRepeatedResourceFailures, "boolean");
        await transaction.CommitAsync();
        InvalidateCache();
        return clean;
    }

    public async Task<JavBusSettingsDto> SaveJavBusAsync(JavBusSettingsDto input)
    {
        JavBusSettingsDto clean = NormalizeJavBus(input);
        await using var connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await using var transaction = await connection.BeginTransactionAsync();
        await StoreJavBusAsync(connection, transaction, clean);
        await transaction.CommitAsync();
        InvalidateCache();
        return clean;
    }

    public static JavBusSettingsDto NormalizeJavBus(JavBusSettingsDto input)
    {
        if (!Uri.TryCreate(input.BaseUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("JavBus 地址必须是有效的 HTTP 或 HTTPS URL。");
        return input with {
            Priority = Math.Clamp(input.Priority, 1, 99),
            BaseUrl = NormalizeBaseUrl(uri.ToString()),
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds, 10, 180),
            RetryCount = Math.Clamp(input.RetryCount, 0, 3),
            Cookie = input.Cookie?.Trim() ?? "",
            FillMissingOnly = true,
            MirrorUrls = NormalizeUrlList(input.MirrorUrls ?? []),
        };
    }

    public static AmaneSiteCookiesDto NormalizeAmaneCookies(AmaneSiteCookiesDto? input) => new(
        input?.JavDb?.Trim() ?? "",
        input?.JavBus?.Trim() ?? "",
        input?.JavLibrary?.Trim() ?? "",
        input?.Dmm?.Trim() ?? "",
        input?.Fc2?.Trim() ?? "");

    public static AmaneSettingsDto NormalizeAmane(AmaneSettingsDto input)
    {
        string url = NormalizeOptionalHttpUrl(input.BaseUrl, SettingsDefaults.Amane.BaseUrl, "Amane 服务地址");
        return input with {
            BaseUrl = url,
            ApiToken = input.ApiToken?.Trim() ?? "",
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds, 10, 600),
            FillMissingOnly = true,
            ActorProfilePriority = Math.Clamp(input.ActorProfilePriority, 1, 99),
            SiteCookies = NormalizeAmaneCookies(input.SiteCookies),
            MaxConcurrent = input.MaxConcurrent <= 0 ? 3 : Math.Clamp(input.MaxConcurrent, 1, 12),
        };
    }

    public static async Task StoreAmaneAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, AmaneSettingsDto clean)
    {
        AmaneSiteCookiesDto cookies = NormalizeAmaneCookies(clean.SiteCookies);
        await StoreAsync(connection, transaction, "metadata.amane.enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, "metadata.amane.baseUrl", clean.BaseUrl, "string");
        await StoreAsync(connection, transaction, "metadata.amane.apiToken", clean.ApiToken, "secret");
        await StoreAsync(connection, transaction, "metadata.amane.timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, "metadata.amane.downloadImages", clean.DownloadImages, "boolean");
        await StoreAsync(connection, transaction, "metadata.amane.fillMissingOnly", true, "boolean");
        await StoreAsync(connection, transaction, "metadata.amane.actorProfilePriority", clean.ActorProfilePriority, "integer");
        await StoreAsync(connection, transaction, "metadata.amane.maxConcurrent", clean.MaxConcurrent, "integer");
        await StoreAsync(connection, transaction, "metadata.amane.cookie.javdb", cookies.JavDb, "secret");
        await StoreAsync(connection, transaction, "metadata.amane.cookie.javbus", cookies.JavBus, "secret");
        await StoreAsync(connection, transaction, "metadata.amane.cookie.javlibrary", cookies.JavLibrary, "secret");
        await StoreAsync(connection, transaction, "metadata.amane.cookie.dmm", cookies.Dmm, "secret");
        await StoreAsync(connection, transaction, "metadata.amane.cookie.fc2", cookies.Fc2, "secret");
    }

    private static string NormalizeOptionalHttpUrl(string? value, string fallback, string label)
    {
        string text = (value ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text)) text = fallback;
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"{label}必须是有效的 HTTP 或 HTTPS URL。");
        return NormalizeBaseUrl(uri.ToString());
    }

    public static async Task StoreJavBusAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, JavBusSettingsDto clean)
    {
        await StoreAsync(connection, transaction, "metadata.javbus.enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, "metadata.javbus.priority", clean.Priority, "integer");
        await StoreAsync(connection, transaction, "metadata.javbus.baseUrl", clean.BaseUrl, "string");
        await StoreAsync(connection, transaction, "metadata.javbus.timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, "metadata.javbus.retryCount", clean.RetryCount, "integer");
        await StoreAsync(connection, transaction, "metadata.javbus.cookie", clean.Cookie, "secret");
        await StoreAsync(connection, transaction, "metadata.javbus.downloadImages", clean.DownloadImages, "boolean");
        await StoreAsync(connection, transaction, "metadata.javbus.fillMissingOnly", true, "boolean");
        await StoreAsync(connection, transaction, "metadata.javbus.mirrorUrls", clean.MirrorUrls ?? [], "json");
    }

    public static WebMetadataSettingsDto NormalizeWeb(WebMetadataSettingsDto input, string provider)
    {
        if (!Uri.TryCreate(input.BaseUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"{provider} 地址必须是有效的 HTTP 或 HTTPS URL。");
        return input with {
            Priority = Math.Clamp(input.Priority, 1, 99),
            BaseUrl = NormalizeBaseUrl(uri.ToString()),
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds, 10, 180),
            RetryCount = Math.Clamp(input.RetryCount, 0, 3),
            Cookie = input.Cookie?.Trim() ?? "",
            FillMissingOnly = true,
            MirrorUrls = NormalizeUrlList(input.MirrorUrls ?? []),
        };
    }

    public static ProviderNetworkSettingsDto NormalizeNetwork(ProviderNetworkSettingsDto input)
    {
        string mode = input.ProxyMode?.Trim().ToLowerInvariant() switch {
            "direct" => "Direct",
            "manual" => "Manual",
            _ => "System",
        };
        string proxyUrl = (input.ProxyUrl ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(proxyUrl)
            && !proxyUrl.Contains("://", StringComparison.Ordinal)
            && proxyUrl.Contains(':'))
        {
            proxyUrl = $"http://{proxyUrl}";
        }
        bool hasValidProxy = Uri.TryCreate(proxyUrl, UriKind.Absolute, out Uri? parsedProxy)
            && parsedProxy.Scheme is "http" or "https";
        if (mode == "Manual" && !hasValidProxy)
            throw new ArgumentException("手动代理地址必须是有效的 http 或 https URL。");
        if (mode == "System" && !string.IsNullOrWhiteSpace(proxyUrl) && !hasValidProxy)
            throw new ArgumentException("备用代理地址必须是有效的 http 或 https URL（或留空以自动检测）。");
        string normalizedProxyUrl = hasValidProxy ? proxyUrl : "";
        string bypass = string.Join(',', (input.DirectBypassDomains ?? "")
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.Trim().TrimStart('.').ToLowerInvariant())
            .Where(value => value.Length is > 0 and <= 253 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100));
        return new(mode, normalizedProxyUrl, input.Username?.Trim() ?? "", input.Password?.Trim() ?? "", bypass);
    }

    public static async Task StoreWebAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction,
        string id, WebMetadataSettingsDto clean)
    {
        string prefix = $"metadata.{id}.";
        await StoreAsync(connection, transaction, prefix + "enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, prefix + "priority", clean.Priority, "integer");
        await StoreAsync(connection, transaction, prefix + "baseUrl", clean.BaseUrl, "string");
        await StoreAsync(connection, transaction, prefix + "timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, prefix + "retryCount", clean.RetryCount, "integer");
        await StoreAsync(connection, transaction, prefix + "cookie", clean.Cookie, "secret");
        await StoreAsync(connection, transaction, prefix + "downloadImages", clean.DownloadImages, "boolean");
        await StoreAsync(connection, transaction, prefix + "fillMissingOnly", true, "boolean");
        await StoreAsync(connection, transaction, prefix + "mirrorUrls", clean.MirrorUrls ?? [], "json");
    }

    public static async Task StoreNetworkAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction,
        ProviderNetworkSettingsDto clean)
    {
        await StoreAsync(connection, transaction, "metadata.network.proxyMode", clean.ProxyMode, "string");
        await StoreAsync(connection, transaction, "metadata.network.proxyUrl", clean.ProxyUrl, "string");
        await StoreAsync(connection, transaction, "metadata.network.username", clean.Username, "secret");
        await StoreAsync(connection, transaction, "metadata.network.password", clean.Password, "secret");
        await StoreAsync(connection, transaction, "metadata.network.directBypassDomains", clean.DirectBypassDomains, "string");
    }

    public static async Task StoreAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction,
        string key, object value, string type)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$value,$type,$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,ValueType=excluded.ValueType,UpdatedAt=excluded.UpdatedAt
            """;
        command.Parameters.AddWithValueSafe("$key", key);
        command.Parameters.AddWithValueSafe("$value", JsonSerializer.Serialize(value));
        command.Parameters.AddWithValueSafe("$type", type);
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private Task<SqliteConnection> OpenAsync(SqliteOpenMode mode) =>
        SqlitePriority.OpenAsync(databasePath, mode);

    private async Task<WebMetadataSettingsDto> ReadWebAsync(string id, WebMetadataSettingsDto defaults) =>
        BuildWeb(await ReadAllMetadataValuesAsync(), id, defaults);

    private static string NormalizeBaseUrl(string value) => value.Trim().TrimEnd('/') + "/";
    private static IReadOnlyList<string> NormalizeUrlList(IEnumerable<string> values) =>
        values.Select(value => (value ?? "").Trim()).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
                && uri.Scheme is "http" or "https"
                && !uri.PathAndQuery.Contains("://", StringComparison.OrdinalIgnoreCase)
                ? NormalizeBaseUrl(uri.ToString()) : "")
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
    private static IReadOnlyList<string> UrlList(IReadOnlyDictionary<string, string> values, string key, IReadOnlyList<string>? fallback)
    {
        if (!values.TryGetValue(key, out string? raw)) return fallback ?? [];
        try { return NormalizeUrlList(JsonSerializer.Deserialize<string[]>(raw) ?? []); } catch (JsonException) { return fallback ?? []; }
    }
    private static bool Bool(IReadOnlyDictionary<string, string> values, string key, bool fallback) =>
        values.TryGetValue(key, out string? raw) && JsonSerializer.Deserialize<bool>(raw) is bool value ? value : fallback;
    private static int Int(IReadOnlyDictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out string? raw) && int.TryParse(raw, out int value) ? value : fallback;
    private static string Text(IReadOnlyDictionary<string, string> values, string key, string fallback) {
        if (!values.TryGetValue(key, out string? raw)) return fallback;
        try { return JsonSerializer.Deserialize<string>(raw) ?? fallback; } catch (JsonException) { return fallback; }
    }

    public async Task<JavinizerSettingsDto> ReadJavinizerAsync() => BuildJavinizer(await ReadAllMetadataValuesAsync());

    public async Task<Crawl4AiSettingsDto> ReadCrawl4AiAsync() => BuildCrawl4Ai(await ReadAllMetadataValuesAsync());

    public async Task<AiProviderSettingsDto> ReadAiProviderAsync() => BuildAiProvider(await ReadAllMetadataValuesAsync());

    public static JavinizerSettingsDto BuildJavinizer(IReadOnlyDictionary<string, string> values)
    {
        JavinizerSettingsDto defaults = SettingsDefaults.Javinizer;
        return new(
            Bool(values, "metadata.javinizer.enabled", defaults.Enabled),
            Text(values, "metadata.javinizer.baseUrl", defaults.BaseUrl),
            Text(values, "metadata.javinizer.apiToken", defaults.ApiToken),
            Int(values, "metadata.javinizer.timeoutSeconds", defaults.TimeoutSeconds),
            Bool(values, "metadata.javinizer.downloadImages", defaults.DownloadImages),
            Bool(values, "metadata.javinizer.fillMissingOnly", defaults.FillMissingOnly));
    }

    public static Crawl4AiSettingsDto BuildCrawl4Ai(IReadOnlyDictionary<string, string> values)
    {
        Crawl4AiSettingsDto defaults = SettingsDefaults.Crawl4Ai;
        return new(
            Bool(values, "metadata.crawl4ai.enabled", defaults.Enabled),
            Text(values, "metadata.crawl4ai.apiKey", defaults.ApiKey),
            Math.Clamp(Int(values, "metadata.crawl4ai.timeoutSeconds", defaults.TimeoutSeconds), 10, 120),
            Math.Clamp(Int(values, "metadata.crawl4ai.maxBatchSize", defaults.MaxBatchSize), 1, 50),
            Bool(values, "metadata.crawl4ai.downloadImages", defaults.DownloadImages));
    }

    public static AiProviderSettingsDto BuildAiProvider(IReadOnlyDictionary<string, string> values)
    {
        AiProviderSettingsDto defaults = SettingsDefaults.AiProvider;
        string protocol = Text(values, "metadata.ai.protocolMode", defaults.ProtocolMode);
        return new(
            Bool(values, "metadata.ai.enabled", defaults.Enabled),
            Text(values, "metadata.ai.baseUrl", defaults.BaseUrl),
            Text(values, "metadata.ai.apiKey", defaults.ApiKey),
            Text(values, "metadata.ai.model", defaults.Model),
            string.Equals(protocol, "responses", StringComparison.OrdinalIgnoreCase) ? "responses" : "chat_completions",
            Bool(values, "metadata.ai.enableWebSearch", defaults.EnableWebSearch),
            Math.Clamp(Int(values, "metadata.ai.timeoutSeconds", defaults.TimeoutSeconds), 10, 300),
            Bool(values, "metadata.ai.useProxy", defaults.UseProxy),
            Bool(values, "metadata.ai.allowVisionLookup", defaults.AllowVisionLookup),
            Bool(values, "metadata.ai.preferForWebEnrich", defaults.PreferForWebEnrich),
            Bool(values, "metadata.ai.preferForRenameShortening", defaults.PreferForRenameShortening),
            Bool(values, "metadata.ai.preferForNumberGuess", defaults.PreferForNumberGuess),
            Bool(values, "metadata.ai.preferForActorProfile", defaults.PreferForActorProfile),
            Bool(values, "metadata.ai.preferForCandidateMatch", defaults.PreferForCandidateMatch),
            ApiKeyUpdateRequested: false,
            ReasoningEffort: NormalizeReasoningEffort(Text(values, "metadata.ai.reasoningEffort", defaults.ReasoningEffort)));
    }

    public static JavinizerSettingsDto NormalizeJavinizer(JavinizerSettingsDto input)
    {
        string baseUrl = NormalizeOptionalHttpUrl(input.BaseUrl, SettingsDefaults.Javinizer.BaseUrl, "Javinizer 服务地址");
        return new(
            input.Enabled,
            baseUrl,
            input.ApiToken?.Trim() ?? "",
            Math.Clamp(input.TimeoutSeconds, 10, 300),
            input.DownloadImages,
            true,
            input.ApiTokenUpdateRequested);
    }

    public static Crawl4AiSettingsDto NormalizeCrawl4Ai(Crawl4AiSettingsDto input) => new(
        input.Enabled,
        input.ApiKey?.Trim() ?? "",
        Math.Clamp(input.TimeoutSeconds, 10, 120),
        Math.Clamp(input.MaxBatchSize, 1, 50),
        input.DownloadImages,
        input.ApiKeyUpdateRequested);

    public static AiProviderSettingsDto NormalizeAiProvider(AiProviderSettingsDto input)
    {
        string baseUrl = NormalizeOptionalHttpUrl(input.BaseUrl, SettingsDefaults.AiProvider.BaseUrl, "AI 接口 Base URL").TrimEnd('/');
        string protocol = string.Equals(input.ProtocolMode?.Trim(), "responses", StringComparison.OrdinalIgnoreCase)
            ? "responses"
            : "chat_completions";
        string reasoningEffort = NormalizeReasoningEffort(input.ReasoningEffort);
        return new(
            input.Enabled,
            baseUrl,
            input.ApiKey?.Trim() ?? "",
            (input.Model ?? "").Trim(),
            protocol,
            input.EnableWebSearch,
            Math.Clamp(input.TimeoutSeconds, 10, 300),
            input.UseProxy,
            input.AllowVisionLookup,
            input.PreferForWebEnrich,
            input.PreferForRenameShortening,
            input.PreferForNumberGuess,
            input.PreferForActorProfile,
            input.PreferForCandidateMatch,
            input.ApiKeyUpdateRequested,
            reasoningEffort);
    }

    public static string NormalizeReasoningEffort(string? raw)
    {
        string clean = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return clean is "auto" or "low" or "medium" or "high" or "default" ? clean : "auto";
    }

    public static async Task StoreJavinizerAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, JavinizerSettingsDto clean)
    {
        await StoreAsync(connection, transaction, "metadata.javinizer.enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, "metadata.javinizer.baseUrl", clean.BaseUrl, "string");
        await StoreAsync(connection, transaction, "metadata.javinizer.apiToken", clean.ApiToken, "secret");
        await StoreAsync(connection, transaction, "metadata.javinizer.timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, "metadata.javinizer.downloadImages", clean.DownloadImages, "boolean");
        await StoreAsync(connection, transaction, "metadata.javinizer.fillMissingOnly", true, "boolean");
    }

    public static async Task StoreCrawl4AiAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, Crawl4AiSettingsDto clean)
    {
        await StoreAsync(connection, transaction, "metadata.crawl4ai.enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, "metadata.crawl4ai.apiKey", clean.ApiKey, "secret");
        await StoreAsync(connection, transaction, "metadata.crawl4ai.timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, "metadata.crawl4ai.maxBatchSize", clean.MaxBatchSize, "integer");
        await StoreAsync(connection, transaction, "metadata.crawl4ai.downloadImages", clean.DownloadImages, "boolean");
    }

    public static async Task StoreAiProviderAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, AiProviderSettingsDto clean)
    {
        await StoreAsync(connection, transaction, "metadata.ai.enabled", clean.Enabled, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.baseUrl", clean.BaseUrl, "string");
        await StoreAsync(connection, transaction, "metadata.ai.apiKey", clean.ApiKey, "secret");
        await StoreAsync(connection, transaction, "metadata.ai.model", clean.Model, "string");
        await StoreAsync(connection, transaction, "metadata.ai.protocolMode", clean.ProtocolMode, "string");
        await StoreAsync(connection, transaction, "metadata.ai.enableWebSearch", clean.EnableWebSearch, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.timeoutSeconds", clean.TimeoutSeconds, "integer");
        await StoreAsync(connection, transaction, "metadata.ai.useProxy", clean.UseProxy, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.allowVisionLookup", clean.AllowVisionLookup, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.preferForWebEnrich", clean.PreferForWebEnrich, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.preferForRenameShortening", clean.PreferForRenameShortening, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.preferForNumberGuess", clean.PreferForNumberGuess, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.preferForActorProfile", clean.PreferForActorProfile, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.preferForCandidateMatch", clean.PreferForCandidateMatch, "boolean");
        await StoreAsync(connection, transaction, "metadata.ai.reasoningEffort", NormalizeReasoningEffort(clean.ReasoningEffort), "string");
    }
}

public sealed record JavinizerSettingsDto(
    bool Enabled = false,
    string BaseUrl = "http://127.0.0.1:8765/",
    string ApiToken = "",
    int TimeoutSeconds = 60,
    bool DownloadImages = true,
    bool FillMissingOnly = true,
    bool ApiTokenUpdateRequested = false);

public sealed record Crawl4AiSettingsDto(
    bool Enabled = false,
    string ApiKey = "",
    int TimeoutSeconds = 45,
    int MaxBatchSize = 20,
    bool DownloadImages = true,
    bool ApiKeyUpdateRequested = false);

public sealed record AiProviderSettingsDto(
    bool Enabled = false,
    string BaseUrl = "https://api.x.ai/v1",
    string ApiKey = "",
    string Model = "grok-4",
    string ProtocolMode = "chat_completions",
    bool EnableWebSearch = true,
    int TimeoutSeconds = 60,
    bool UseProxy = true,
    bool AllowVisionLookup = false,
    bool PreferForWebEnrich = true,
    bool PreferForRenameShortening = true,
    bool PreferForNumberGuess = true,
    bool PreferForActorProfile = true,
    bool PreferForCandidateMatch = true,
    bool ApiKeyUpdateRequested = false,
    string ReasoningEffort = "auto");
