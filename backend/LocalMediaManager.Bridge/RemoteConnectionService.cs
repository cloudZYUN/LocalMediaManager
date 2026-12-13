namespace LocalMediaManager.Bridge;

public sealed class RemoteConnectionService(
    string databasePath,
    MetadataProviderSettingsService settings)
{
    private readonly RemoteConnectionStore store = new(databasePath);

    public Task<IReadOnlyList<RemoteConnectionDto>> ListAsync(CancellationToken token = default) =>
        store.ListAsync(token);

    public async Task<RemoteConnectionDto> CreateAsync(RemoteConnectionCommand command, CancellationToken token = default)
    {
        string protocol = NormalizeProtocol(command.Protocol);
        Validate(command, protocol, allowExistingSecret: false);
        RemoteConnectionSecret secret = new(command.Password?.Trim() ?? "", command.Token?.Trim() ?? "");
        return await store.CreateAsync(command, secret, protocol, token);
    }

    public async Task<RemoteConnectionDto> UpdateAsync(long id, RemoteConnectionCommand command, CancellationToken token = default)
    {
        string protocol = NormalizeProtocol(command.Protocol);
        Validate(command, protocol, allowExistingSecret: true);
        RemoteConnectionSecret? secret = command.Password is null && command.Token is null
            ? null
            : new(command.Password?.Trim() ?? "", command.Token?.Trim() ?? "");
        RemoteConnectionDto updated = await store.UpdateAsync(id, command, secret, protocol, token);
        // A changed URL/account/password must not keep using the previous token.
        OpenListStorageProvider.InvalidateToken(id);
        return updated;
    }

    public async Task DeleteAsync(long id, CancellationToken token = default)
    {
        await store.DeleteIfUnusedAsync(id, token);
        OpenListStorageProvider.InvalidateToken(id);
    }

    public async Task<RemoteConnectionTestResultDto> TestAsync(long id, string? networkPolicy = null, CancellationToken token = default)
    {
        RemoteConnectionRecord record = await store.GetAsync(id, token) ?? throw new KeyNotFoundException("远程连接不存在。");
        RemoteNetworkPolicy policy = CloudLibraryPolicy.ParseNetworkPolicy(networkPolicy);
        RemoteStorageContext context = await BuildContextAsync(record, policy, token);
        long started = Environment.TickCount64;
        try {
            IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await ReadNetworkAsync(token));
            RemoteConnectionTestResultDto result = await provider.TestAsync(context, token);
            await store.MarkTestAsync(id, true, "", token);
            string channel = policy == RemoteNetworkPolicy.Proxy ? "代理" : "直连";
            return result with { Message = $"{channel}成功 · {result.ElapsedMilliseconds}ms" };
        } catch (Exception error) {
            string message = SafeError(error);
            await store.MarkTestAsync(id, false, message, token);
            return new(false, message, Environment.TickCount64 - started);
        }
    }

    public async Task<RemoteConnectionTestResultDto> TestDraftAsync(RemoteConnectionCommand command, CancellationToken token = default)
    {
        long started = Environment.TickCount64;
        try {
            string protocol = NormalizeProtocol(command.Protocol);
            RemoteConnectionSecret secret = new(command.Password?.Trim() ?? "", command.Token?.Trim() ?? "");
            bool hasIncomingSecret = !string.IsNullOrWhiteSpace(secret.Password) || !string.IsNullOrWhiteSpace(secret.Token);
            if (!hasIncomingSecret && command.ConnectionId is > 0) {
                RemoteConnectionRecord? existing = await store.GetAsync(command.ConnectionId.Value, token);
                if (existing is not null) {
                    secret = await store.ReadSecretAsync(existing, token);
                }
            }
            Validate(
                command with {
                    Name = string.IsNullOrWhiteSpace(command.Name) ? "草稿连接" : command.Name,
                    Password = secret.Password,
                    Token = secret.Token,
                },
                protocol,
                allowExistingSecret: !string.IsNullOrWhiteSpace(secret.Password) || !string.IsNullOrWhiteSpace(secret.Token));

            RemoteNetworkPolicy policy = CloudLibraryPolicy.ParseNetworkPolicy(command.NetworkPolicy);
            RemoteStorageContext context = new(0,
                protocol == "webdav" ? RemoteConnectionProtocol.WebDav : RemoteConnectionProtocol.OpenList,
                command.BaseUrl.Trim().TrimEnd('/'),
                command.Username?.Trim() ?? "",
                secret,
                string.IsNullOrWhiteSpace(command.RootPath) ? "/" : command.RootPath.Trim(),
                policy,
                RiskControlEnabled: true,
                DirectoryThrottleMs: 0);
            IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await ReadNetworkAsync(token));
            RemoteConnectionTestResultDto result = await provider.TestAsync(context, token);
            string channel = policy == RemoteNetworkPolicy.Proxy ? "代理" : "直连";
            return result with { Message = $"{channel}成功 · {result.ElapsedMilliseconds}ms" };
        } catch (Exception error) {
            return new(false, SafeError(error), Environment.TickCount64 - started);
        }
    }

    public async Task<RemoteDirectoryPage> BrowseAsync(long id, string path, int page, int pageSize, bool refresh,
        string? networkPolicy, CancellationToken token = default, bool forceRefresh = false)
    {
        RemoteConnectionRecord record = await store.GetAsync(id, token) ?? throw new KeyNotFoundException("远程连接不存在。");
        if (!record.Enabled) throw new ArgumentException("远程连接已停用。");
        RemoteStorageContext context = await BuildContextAsync(record, CloudLibraryPolicy.ParseNetworkPolicy(networkPolicy), token,
            forceRefresh ? 500 : CloudLibraryPolicy.CloudScanThrottleMilliseconds);
        refresh |= forceRefresh;
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await ReadNetworkAsync(token));
        return await provider.ListAsync(context, path, Math.Max(1, page), Math.Clamp(pageSize, 1, 200), refresh, token);
    }

    internal Task<RemoteConnectionRecord?> GetRecordAsync(long id, CancellationToken token) => store.GetAsync(id, token);

    internal async Task<RemoteStorageContext> BuildContextAsync(RemoteConnectionRecord record, RemoteNetworkPolicy policy, CancellationToken token, int? throttleMs = null)
    {
        RemoteConnectionSecret secret = await store.ReadSecretAsync(record, token);
        return new(record.Id,
            record.Protocol.Equals("webdav", StringComparison.OrdinalIgnoreCase) ? RemoteConnectionProtocol.WebDav : RemoteConnectionProtocol.OpenList,
            record.BaseUrl, record.Username, secret, record.RootPath, policy, RiskControlEnabled: true,
            DirectoryThrottleMs: throttleMs ?? CloudLibraryPolicy.CloudScanThrottleMilliseconds);
    }

    internal Task<ProviderNetworkSettingsDto> ReadNetworkAsync(CancellationToken token) => settings.ReadNetworkAsync();

    internal static string SafeError(Exception error)
    {
        string message = error switch
        {
            HttpRequestException http => $"远程连接失败：{http.Message}",
            OperationCanceledException => "远程连接测试已取消。",
            _ => $"远程连接失败：{error.Message}",
        };
        string redacted = RedactSignedUrls(message);
        RuntimeLogHub.WriteCloud("WARN", "RemoteConnection", redacted);
        return redacted;
    }

    internal static string RedactSignedUrls(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value,
            @"([?&](?:token|sign|signature|auth|key|raw_url)=)[^&\s]+",
            "$1***", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string NormalizeProtocol(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "openlist" => "openlist",
        "webdav" or "web_dav" => "webdav",
        _ => throw new ArgumentException("远程连接协议只支持 openlist 或 webdav。"),
    };

    private static void Validate(RemoteConnectionCommand command, string protocol, bool allowExistingSecret)
    {
        string name = command.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 100) throw new ArgumentException("远程连接名称长度必须为 1 到 100 个字符。");
        if (!Uri.TryCreate(command.BaseUrl?.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("远程连接地址必须是有效的 HTTP 或 HTTPS URL。");
        if (command.RootPath?.Length > 1024) throw new ArgumentException("远程根目录过长。");
        if (!allowExistingSecret && protocol == "openlist" && string.IsNullOrWhiteSpace(command.Password) && string.IsNullOrWhiteSpace(command.Token))
            throw new ArgumentException("OpenList 连接至少需要密码或 Token。");
    }
}
