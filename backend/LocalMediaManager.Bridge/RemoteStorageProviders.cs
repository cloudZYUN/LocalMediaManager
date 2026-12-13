using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace LocalMediaManager.Bridge;

public static class RemoteStorageProviderFactory
{
    public static IRemoteStorageProvider Create(RemoteStorageContext context, ProviderNetworkSettingsDto? network) => context.Protocol switch
    {
        RemoteConnectionProtocol.OpenList => new OpenListStorageProvider(network),
        RemoteConnectionProtocol.WebDav => new WebDavStorageProvider(network),
        _ => throw new ArgumentException("不支持的远程连接协议。"),
    };
}

internal sealed class OpenListStorageProvider(
    ProviderNetworkSettingsDto? network) : IRemoteStorageProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> TokenCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, SemaphoreSlim> TokenLocks = new();

    internal static void InvalidateToken(long connectionId) => TokenCache.TryRemove(connectionId, out _);

    public async Task<RemoteConnectionTestResultDto> TestAsync(RemoteStorageContext context, CancellationToken token)
    {
        long started = Environment.TickCount64;
        await ListAsync(context, context.RootPath, 1, 1, refresh: true, token);
        return new(true, "OpenList 连接成功。", Environment.TickCount64 - started);
    }

    public async Task<RemoteDirectoryPage> ListAsync(RemoteStorageContext context, string path, int page, int pageSize, bool refresh, CancellationToken token)
    {
        string normalized = NormalizePath(path);
        using IDisposable lease = await RemoteRequestGate.EnterAsync(context.ConnectionId, token, context.DirectoryThrottleMs);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using HttpClient client = RemoteHttpClientFactory.Create(context, network);
        JsonElement data;
        try {
            data = await PostAsync(client, context, "/api/fs/list", new {
                path = normalized,
                password = "",
                page = Math.Max(1, page),
                per_page = Math.Clamp(pageSize, 1, 200),
                refresh,
            }, timeout.Token);
        } catch (HttpRequestException error) when (refresh && error is not RemoteRateLimitException && IsRefreshPermissionRefusal(error)) {
            // Non-admin OpenList accounts may forbid a forced refresh entirely.
            // Retry once from the cached listing so a scheduled/full scan still
            // completes instead of failing the whole library.
            data = await PostAsync(client, context, "/api/fs/list", new {
                path = normalized,
                password = "",
                page = Math.Max(1, page),
                per_page = Math.Clamp(pageSize, 1, 200),
                refresh = false,
            }, timeout.Token);
        }
        return ParseList(data, normalized, page, pageSize, refresh);
    }

    internal static bool IsRefreshPermissionRefusal(Exception error)
    {
        string message = error.Message;
        return message.Contains("403", StringComparison.Ordinal)
            || message.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || message.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("admin", StringComparison.OrdinalIgnoreCase)
            || message.Contains("refresh", StringComparison.OrdinalIgnoreCase)
            || message.Contains("权限", StringComparison.Ordinal);
    }

    internal static RemoteDirectoryPage ParseList(JsonElement data, string path, int page, int pageSize, bool refresh)
    {
        string normalized = NormalizePath(path);
        var entries = new List<RemoteDirectoryEntry>();
        if (data.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement item in content.EnumerateArray()) {
                string name = item.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                bool isDir = item.TryGetProperty("is_dir", out JsonElement d) && d.ValueKind == JsonValueKind.True;
                long size = item.TryGetProperty("size", out JsonElement s) && s.TryGetInt64(out long sizeValue) ? sizeValue : 0;
                string? modified = item.TryGetProperty("modified", out JsonElement m)
                    && m.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
                    ? (m.ValueKind == JsonValueKind.String ? m.GetString() : m.ToString())
                    : null;
                entries.Add(new(name, JoinPath(normalized, name), isDir, size, modified));
            }
        }
        long total = data.TryGetProperty("total", out JsonElement totalElement) && totalElement.TryGetInt64(out long totalValue)
            ? totalValue : entries.Count;
        return new(normalized, entries, total, Math.Max(1, page), Math.Clamp(pageSize, 1, 200), FromCache: !refresh);
    }

    public async Task<RemotePlaybackInfo> ResolvePlaybackAsync(RemoteStorageContext context, string path, CancellationToken token)
    {
        using HttpClient client = RemoteHttpClientFactory.Create(context, network);
        JsonElement data = await PostAsync(client, context, "/api/fs/get", new { path = NormalizePath(path), password = "" }, token);
        string? raw = data.TryGetProperty("raw_url", out JsonElement rawElement) ? rawElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(raw) && data.TryGetProperty("url", out JsonElement urlElement)) raw = urlElement.GetString();
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("OpenList 未返回可播放直链。");
        Uri resolved = Uri.TryCreate(raw, UriKind.Absolute, out Uri? absolute) ? absolute : new Uri(new Uri(context.BaseUrl.TrimEnd('/') + "/"), raw.TrimStart('/'));
        return new(resolved.ToString(), ParseOpenListPlaybackHeaders(data, context), DateTimeOffset.UtcNow.AddMinutes(10));
    }

    /// <summary>
    /// 115 signed links are bound to the exact User-Agent that OpenList used when
    /// signing, so OpenList's own <c>data.header</c> must win over our defaults.
    /// Go serializes <c>http.Header</c> as string arrays; plain deployments may
    /// return strings instead, so both shapes are accepted.
    /// </summary>
    internal static Dictionary<string, string> ParseOpenListPlaybackHeaders(JsonElement data, RemoteStorageContext context)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool hasUserAgent = false;
        bool hasReferer = false;
        if (data.TryGetProperty("header", out JsonElement headerElement) && headerElement.ValueKind == JsonValueKind.Object) {
            foreach (JsonProperty property in headerElement.EnumerateObject()) {
                string? value = property.Value.ValueKind switch {
                    JsonValueKind.String => property.Value.GetString()?.Trim(),
                    JsonValueKind.Array => string.Join(
                        property.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ",
                        property.Value.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString()?.Trim())
                            .Where(item => !string.IsNullOrWhiteSpace(item))),
                    _ => null,
                };
                if (string.IsNullOrWhiteSpace(value)) continue;
                headers[property.Name] = value;
                if (property.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) hasUserAgent = true;
                if (property.Name.Equals("Referer", StringComparison.OrdinalIgnoreCase)) hasReferer = true;
            }
        }
        if (!hasUserAgent && !string.IsNullOrWhiteSpace(context.EffectiveUserAgent))
            headers["User-Agent"] = context.EffectiveUserAgent;
        if (!hasReferer && !string.IsNullOrWhiteSpace(context.Referer))
            headers["Referer"] = context.Referer;
        return headers;
    }

    public async Task<RemoteReadResult> OpenReadAsync(RemoteStorageContext context, string path, string? range, CancellationToken token)
    {
        RemotePlaybackInfo playback = await ResolvePlaybackAsync(context, path, token);
        HttpClient client = RemoteHttpClientFactory.CreateForStreaming(context, network);
        HttpResponseMessage? response = null;
        try {
            var request = new HttpRequestMessage(HttpMethod.Get, playback.Url);
            foreach (var header in playback.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (!string.IsNullOrWhiteSpace(range)) request.Headers.TryAddWithoutValidation("Range", range);
            response = await RemoteHttpTransport.SendAsync(client, request, token);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)) {
                HttpStatusCode status = response.StatusCode;
                response.Dispose();
                client.Dispose();
                if (status == HttpStatusCode.NotFound) throw new RemoteFileMissingException("云端文件已不存在或路径已变更。");
                if (status is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                    throw new RemoteLinkExpiredException("云端直链已过期或触发并发连接限制，正在重新获取。");
                if (CloudLibraryPolicy.IsRateLimitedStatus((int)status))
                    throw new RemoteRateLimitException((int)status, CloudLibraryPolicy.RateLimitPauseMessage((int)status));
                throw new HttpRequestException($"OpenList 媒体读取失败（HTTP {(int)status}）。");
            }
            Stream stream = await response.Content.ReadAsStreamAsync(token);
            return new(
                stream,
                response.Content.Headers.ContentLength,
                response.Content.Headers.ContentRange?.ToString(),
                response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                response.Headers.AcceptRanges.Count > 0 || response.Content.Headers.ContentRange is not null,
                new CompositeRemoteStreamOwner(response, client));
        } catch {
            response?.Dispose();
            client.Dispose();
            throw;
        }
    }

    public async Task DeleteFileAsync(RemoteStorageContext context, string path, CancellationToken token)
    {
        string normalized = NormalizePath(path);
        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash < 0 || lastSlash >= normalized.Length - 1)
            throw new ArgumentException("无效的网盘文件路径，禁止删除根目录。");
        string dir = lastSlash == 0 ? "/" : normalized[..lastSlash];
        string name = normalized[(lastSlash + 1)..];
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new ArgumentException("无效的网盘文件名，禁止删除。");

        using IDisposable lease = await RemoteRequestGate.EnterAsync(context.ConnectionId, token, Math.Max(200, context.DirectoryThrottleMs));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpClient client = RemoteHttpClientFactory.Create(context, network);
        try {
            await PostRawAsync(client, context, "/api/fs/remove", new { dir, names = new[] { name } }, timeout.Token);
        } catch (HttpRequestException error) when (IsAlreadyMissingMessage(error.Message)) {
            // File was already removed on the cloud drive; safe to treat as deleted.
        } catch (HttpRequestException error) when (error is not RemoteRateLimitException && IsPermissionDeniedMessage(error.Message)) {
            throw new UnauthorizedAccessException($"OpenList 账号无权删除该网盘文件，请检查 OpenList 删除权限或选择「仅从软件移除记录」（原始返回：{error.Message}）", error);
        }
    }

    private static bool IsAlreadyMissingMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && (message.Contains("object not found", StringComparison.OrdinalIgnoreCase)
            || message.Contains("file not found", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not exist", StringComparison.OrdinalIgnoreCase)
            || message.Contains("不存在", StringComparison.Ordinal));

    private static bool IsPermissionDeniedMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && (message.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || message.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("权限", StringComparison.Ordinal)
            || message.Contains("code=403", StringComparison.OrdinalIgnoreCase));

    private static async Task PostRawAsync(HttpClient client, RemoteStorageContext context, string path, object payload, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++) {
            string tokenValue = await EnsureTokenAsync(client, context, token, forceLogin: attempt > 0);
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(context.BaseUrl.TrimEnd('/') + "/"), path.TrimStart('/')));
            request.Headers.TryAddWithoutValidation("Authorization", tokenValue);
            request.Headers.TryAddWithoutValidation("User-Agent", context.EffectiveUserAgent);
            if (!string.IsNullOrWhiteSpace(context.Referer)) request.Headers.TryAddWithoutValidation("Referer", context.Referer);
            request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await RemoteHttpTransport.SendAsync(client, request, token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) {
                TokenCache.TryRemove(context.ConnectionId, out _);
                continue;
            }
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode) {
                if (CloudLibraryPolicy.IsRateLimitedStatus((int)response.StatusCode))
                    throw new RemoteRateLimitException((int)response.StatusCode, CloudLibraryPolicy.RateLimitPauseMessage((int)response.StatusCode));
                throw new HttpRequestException($"OpenList 返回 HTTP {(int)response.StatusCode}。");
            }
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("code", out JsonElement code) && code.TryGetInt32(out int codeValue) && codeValue != 200) {
                string message = root.TryGetProperty("message", out JsonElement messageElement)
                    ? messageElement.GetString() ?? "" : "";
                if (codeValue == 401 && attempt == 0) {
                    TokenCache.TryRemove(context.ConnectionId, out _);
                    continue;
                }
                if ((codeValue is 403 or 429) && (codeValue == 429 || MentionsRateLimit(message)))
                    throw new RemoteRateLimitException(codeValue,
                        string.IsNullOrWhiteSpace(message) ? CloudLibraryPolicy.RateLimitPauseMessage(codeValue) : message);
                if (IsUpstreamCloudAuthExpired(message)) {
                    string snippet = message.Length > 180 ? message[..180] + "…" : message;
                    throw new HttpRequestException($"OpenList 中挂载的网盘登录已过期或 Cookie 失效，请先前往 OpenList 后台重新登录 / 刷新网盘驱动后重试（原始返回：{snippet}）");
                }
                throw new HttpRequestException($"OpenList 删除失败（code={codeValue}）：{message}");
            }
            return;
        }
        throw new HttpRequestException("OpenList 认证失败或 Token 已失效。");
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, RemoteStorageContext context, string path, object payload, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++) {
            // On the retry after a 401/code=401, force a real re-login instead of
            // handing back the same expired configured token.
            string tokenValue = await EnsureTokenAsync(client, context, token, forceLogin: attempt > 0);
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(context.BaseUrl.TrimEnd('/') + "/"), path.TrimStart('/')));
            request.Headers.TryAddWithoutValidation("Authorization", tokenValue);
            request.Headers.TryAddWithoutValidation("User-Agent", context.EffectiveUserAgent);
            if (!string.IsNullOrWhiteSpace(context.Referer)) request.Headers.TryAddWithoutValidation("Referer", context.Referer);
            request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await RemoteHttpTransport.SendAsync(client, request, token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) {
                TokenCache.TryRemove(context.ConnectionId, out _);
                continue;
            }
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode) {
                if (CloudLibraryPolicy.IsRateLimitedStatus((int)response.StatusCode))
                    throw new RemoteRateLimitException((int)response.StatusCode, CloudLibraryPolicy.RateLimitPauseMessage((int)response.StatusCode));
                throw new HttpRequestException($"OpenList 返回 HTTP {(int)response.StatusCode}。");
            }
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("code", out JsonElement code) && code.TryGetInt32(out int codeValue) && codeValue != 200) {
                string message = root.TryGetProperty("message", out JsonElement messageElement)
                    ? messageElement.GetString() ?? "" : "";
                // OpenList reports an expired cached JWT as HTTP 200 + {"code":401}.
                // Drop the token so EnsureTokenAsync re-authenticates once.
                if (codeValue == 401 && attempt == 0) {
                    TokenCache.TryRemove(context.ConnectionId, out _);
                    continue;
                }
                if ((codeValue is 403 or 429) && (codeValue == 429 || MentionsRateLimit(message)))
                    throw new RemoteRateLimitException(codeValue,
                        string.IsNullOrWhiteSpace(message) ? CloudLibraryPolicy.RateLimitPauseMessage(codeValue) : message);
                if (IsUpstreamCloudAuthExpired(message)) {
                    string snippet = message.Length > 180 ? message[..180] + "…" : message;
                    throw new HttpRequestException($"OpenList 中挂载的网盘登录已过期或 Cookie 失效，请先前往 OpenList 后台重新登录 / 刷新网盘驱动后重试（原始返回：{snippet}）");
                }
                throw new HttpRequestException($"OpenList 返回 code={codeValue}：{message}");
            }
            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                throw new HttpRequestException("OpenList 响应缺少 data。");
            return data.Clone();
        }
        throw new HttpRequestException("OpenList 认证失败或 Token 已失效。");
    }

    internal static bool IsUpstreamCloudAuthExpired(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && (message.Contains("990001", StringComparison.Ordinal)
            || message.Contains("user not login", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not login", StringComparison.OrdinalIgnoreCase)
            || message.Contains("登录超时", StringComparison.Ordinal)
            || message.Contains("请重新登录", StringComparison.Ordinal)
            || message.Contains("登录已失效", StringComparison.Ordinal)
            || message.Contains("登录已过期", StringComparison.Ordinal)
            || message.Contains("cookie expired", StringComparison.OrdinalIgnoreCase)
            || message.Contains("token expired", StringComparison.OrdinalIgnoreCase));

    internal static bool MentionsRateLimit(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && (message.Contains("rate", StringComparison.OrdinalIgnoreCase)
            || message.Contains("limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too many", StringComparison.OrdinalIgnoreCase)
            || message.Contains("frequent", StringComparison.OrdinalIgnoreCase)
            || message.Contains("风控", StringComparison.Ordinal)
            || message.Contains("限流", StringComparison.Ordinal)
            || message.Contains("频繁", StringComparison.Ordinal));

    private static async Task<string> EnsureTokenAsync(HttpClient client, RemoteStorageContext context, CancellationToken token,
        bool forceLogin = false)
    {
        if (!forceLogin && TokenCache.TryGetValue(context.ConnectionId, out string? cached) && !string.IsNullOrWhiteSpace(cached))
            return cached;
        SemaphoreSlim loginLock = TokenLocks.GetOrAdd(context.ConnectionId, _ => new SemaphoreSlim(1, 1));
        await loginLock.WaitAsync(token);
        try {
            // Another request may have refreshed the token while we waited.
            if (TokenCache.TryGetValue(context.ConnectionId, out cached) && !string.IsNullOrWhiteSpace(cached))
                return cached;
            bool hasCredentials = !string.IsNullOrWhiteSpace(context.Username)
                && !string.IsNullOrWhiteSpace(context.Secret.Password);
            if ((!forceLogin || !hasCredentials) && !string.IsNullOrWhiteSpace(context.Secret.Token)) {
                TokenCache[context.ConnectionId] = context.Secret.Token;
                return context.Secret.Token;
            }
            if (!hasCredentials)
                throw new InvalidOperationException("OpenList 需要账号密码或已配置 Token。");
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(context.BaseUrl.TrimEnd('/') + "/"), "api/auth/login"))
            {
                Content = new StringContent(JsonSerializer.Serialize(new { username = context.Username, password = context.Secret.Password }, JsonOptions), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("User-Agent", context.EffectiveUserAgent);
            using HttpResponseMessage response = await RemoteHttpTransport.SendAsync(client, request, token);
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"OpenList 登录失败（HTTP {(int)response.StatusCode}）。");
            JsonDocument document;
            try {
                document = JsonDocument.Parse(body);
            } catch (JsonException) {
                throw new HttpRequestException("OpenList 登录返回了非 JSON 响应，请核对服务地址是否正确。");
            }
            using (document) {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new HttpRequestException("OpenList 登录响应格式异常。");
                if (root.TryGetProperty("code", out JsonElement codeEl) && codeEl.TryGetInt32(out int codeValue) && codeValue != 200) {
                    string upstreamMsg = root.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String
                        ? msgEl.GetString()?.Trim() ?? ""
                        : "";
                    string friendly = codeValue is 400 or 401 or 403
                        ? (string.IsNullOrWhiteSpace(upstreamMsg) ? "用户名或密码不正确。" : $"登录被拒绝（{upstreamMsg}）。")
                        : (string.IsNullOrWhiteSpace(upstreamMsg) ? $"返回状态码 {codeValue}。" : $"返回 code={codeValue}：{upstreamMsg}");
                    throw new HttpRequestException($"OpenList 登录失败：{friendly}");
                }
                string? newToken = root.TryGetProperty("data", out JsonElement data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("token", out JsonElement tokenElement)
                    && tokenElement.ValueKind == JsonValueKind.String
                    ? tokenElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(newToken)) throw new HttpRequestException("OpenList 登录响应缺少 Token，请检查账号权限或服务端版本。");
                TokenCache[context.ConnectionId] = newToken;
                return newToken;
            }
        } finally {
            loginLock.Release();
        }
    }

    private static string NormalizePath(string? path) => "/" + (path ?? "").Trim().Trim('/');
    private static string JoinPath(string root, string name) => NormalizePath(root).TrimEnd('/') + "/" + name.TrimStart('/');
}

internal sealed class WebDavStorageProvider(
    ProviderNetworkSettingsDto? network) : IRemoteStorageProvider
{
    public async Task<RemoteConnectionTestResultDto> TestAsync(RemoteStorageContext context, CancellationToken token)
    {
        long started = Environment.TickCount64;
        using HttpClient client = RemoteHttpClientFactory.Create(context, network);
        using HttpResponseMessage response = await SendPropfindAsync(client, context, context.RootPath, depth: 0, token);
        if (response.StatusCode is not (HttpStatusCode.MultiStatus or HttpStatusCode.OK)) {
            if (CloudLibraryPolicy.IsRateLimitedStatus((int)response.StatusCode))
                throw new RemoteRateLimitException((int)response.StatusCode, CloudLibraryPolicy.RateLimitPauseMessage((int)response.StatusCode));
            throw new HttpRequestException($"WebDAV 连接失败（HTTP {(int)response.StatusCode}）。");
        }
        return new(true, "WebDAV 连接成功。", Environment.TickCount64 - started);
    }

    public async Task<RemoteDirectoryPage> ListAsync(RemoteStorageContext context, string path, int page, int pageSize, bool refresh, CancellationToken token)
    {
        // WebDAV PROPFIND Depth:1 returns the complete directory in a single
        // response and has no page parameter. Never issue another network call
        // for page>1, otherwise large directories paginate forever.
        if (page > 1)
            return new(NormalizePath(path), [], 0, page, Math.Clamp(pageSize, 1, 200), FromCache: false);
        using IDisposable lease = await RemoteRequestGate.EnterAsync(context.ConnectionId, token, context.DirectoryThrottleMs);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using HttpClient client = RemoteHttpClientFactory.Create(context, network);
        using HttpResponseMessage response = await SendPropfindAsync(client, context, path, depth: 1, timeout.Token);
        if (response.StatusCode != HttpStatusCode.MultiStatus) {
            if (CloudLibraryPolicy.IsRateLimitedStatus((int)response.StatusCode))
                throw new RemoteRateLimitException((int)response.StatusCode, CloudLibraryPolicy.RateLimitPauseMessage((int)response.StatusCode));
            throw new HttpRequestException($"WebDAV 目录读取失败（HTTP {(int)response.StatusCode}）。");
        }
        string xml = await response.Content.ReadAsStringAsync(token);
        var entries = ParsePropfind(xml, context, path);
        return new(NormalizePath(path), entries, entries.Count, 1,
            Math.Max(entries.Count, Math.Clamp(pageSize, 1, 200)), FromCache: false);
    }

    public Task<RemotePlaybackInfo> ResolvePlaybackAsync(RemoteStorageContext context, string path, CancellationToken token)
    {
        string url = BuildWebDavUrl(context.BaseUrl, path);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(context.EffectiveUserAgent)) headers["User-Agent"] = context.EffectiveUserAgent;
        if (!string.IsNullOrWhiteSpace(context.Referer)) headers["Referer"] = context.Referer;
        return Task.FromResult(new RemotePlaybackInfo(url, headers));
    }

    public async Task<RemoteReadResult> OpenReadAsync(RemoteStorageContext context, string path, string? range, CancellationToken token)
    {
        HttpClient client = RemoteHttpClientFactory.CreateForStreaming(context, network);
        HttpResponseMessage? response = null;
        try {
            string url = BuildWebDavUrl(context.BaseUrl, path);
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddAuth(request, context);
            if (!string.IsNullOrWhiteSpace(range)) request.Headers.TryAddWithoutValidation("Range", range);
            response = await RemoteHttpTransport.SendAsync(client, request, token);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)) {
                HttpStatusCode status = response.StatusCode;
                response.Dispose();
                client.Dispose();
                if (status == HttpStatusCode.NotFound) throw new RemoteFileMissingException("云端文件已不存在或路径已变更。");
                if (status is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                    throw new RemoteLinkExpiredException("云端直链已过期，正在重新获取。");
                if (CloudLibraryPolicy.IsRateLimitedStatus((int)status))
                    throw new RemoteRateLimitException((int)status, CloudLibraryPolicy.RateLimitPauseMessage((int)status));
                throw new HttpRequestException($"WebDAV 读取失败（HTTP {(int)status}）。");
            }
            Stream stream = await response.Content.ReadAsStreamAsync(token);
            return new(
                stream,
                response.Content.Headers.ContentLength,
                response.Content.Headers.ContentRange?.ToString(),
                response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                response.Headers.AcceptRanges.Count > 0 || response.Content.Headers.ContentRange is not null,
                new CompositeRemoteStreamOwner(response, client));
        } catch {
            response?.Dispose();
            client.Dispose();
            throw;
        }
    }

    public Task DeleteFileAsync(RemoteStorageContext context, string path, CancellationToken token) =>
        throw new NotSupportedException("WebDAV 暂不支持从本软件直接删除远端源文件，请使用「仅从软件移除记录」。");

    internal static IReadOnlyList<RemoteDirectoryEntry> ParsePropfind(string xml, RemoteStorageContext context, string requestPath)
    {
        var result = new List<RemoteDirectoryEntry>();
        XDocument document = XDocument.Parse(xml);
        XNamespace d = "DAV:";
        Uri baseUri = new(context.BaseUrl.TrimEnd('/') + "/");
        string basePath = baseUri.AbsolutePath.TrimEnd('/');
        string requestFull = new Uri(baseUri, (requestPath ?? "").TrimStart('/')).AbsolutePath.TrimEnd('/');
        foreach (XElement response in document.Descendants(d + "response")) {
            string? href = response.Element(d + "href")?.Value;
            if (string.IsNullOrWhiteSpace(href)) continue;
            string decoded = Uri.UnescapeDataString(href);
            string full = Uri.TryCreate(decoded, UriKind.Absolute, out Uri? absolute) ? absolute.AbsolutePath : decoded;
            string relative = full.TrimEnd('/');
            if (relative.Equals(requestFull, StringComparison.OrdinalIgnoreCase)) continue;
            string entryPath = relative;
            if (basePath.Length > 0 && entryPath.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase))
                entryPath = entryPath[basePath.Length..];
            else if (basePath.Length > 0 && entryPath.Equals(basePath, StringComparison.OrdinalIgnoreCase))
                entryPath = "/";
            string name = entryPath[(entryPath.LastIndexOf('/') + 1)..];
            if (string.IsNullOrWhiteSpace(name)) continue;
            bool isDir = response.Descendants(d + "collection").Any();
            XElement? prop = response.Descendants(d + "prop").FirstOrDefault();
            long size = 0;
            if (long.TryParse(prop?.Element(d + "getcontentlength")?.Value, out long parsed)) size = parsed;
            string? modified = prop?.Element(d + "getlastmodified")?.Value;
            result.Add(new(name, NormalizePath(entryPath), isDir, size, modified));
        }
        return result;
    }

    private static async Task<HttpResponseMessage> SendPropfindAsync(HttpClient client, RemoteStorageContext context, string path, int depth, CancellationToken token)
    {
        string url = BuildWebDavUrl(context.BaseUrl, path);
        var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), url);
        AddAuth(request, context);
        request.Headers.TryAddWithoutValidation("Depth", depth.ToString());
        request.Headers.TryAddWithoutValidation("User-Agent", context.EffectiveUserAgent);
        if (!string.IsNullOrWhiteSpace(context.Referer)) request.Headers.TryAddWithoutValidation("Referer", context.Referer);
        request.Content = new StringContent("""<?xml version="1.0"?><propfind xmlns="DAV:"><prop><resourcetype/><getcontentlength/><getlastmodified/></prop></propfind>""", Encoding.UTF8, "application/xml");
        return await RemoteHttpTransport.SendAsync(client, request, token);
    }

    private static void AddAuth(HttpRequestMessage request, RemoteStorageContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.Username) || !string.IsNullOrWhiteSpace(context.Secret.Password))
            request.Headers.TryAddWithoutValidation("Authorization", RemoteHttpTransport.BasicAuth(context.Username, context.Secret.Password));
    }

    private static string NormalizePath(string? path) => "/" + (path ?? "").Trim().Trim('/');

    internal static string BuildWebDavUrl(string baseUrl, string? path)
    {
        string encoded = string.Join("/", (path ?? "").Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));
        return new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), encoded).AbsoluteUri;
    }
}

internal sealed class CompositeRemoteStreamOwner(HttpResponseMessage response, HttpClient client) : IDisposable
{
    private int disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { response.Dispose(); } finally { client.Dispose(); }
    }
}
