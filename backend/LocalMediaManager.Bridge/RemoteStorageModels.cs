namespace LocalMediaManager.Bridge;

public enum RemoteConnectionProtocol
{
    OpenList,
    WebDav,
}

public enum RemoteNetworkPolicy
{
    Direct,
    Proxy,
}

public sealed record RemoteConnectionCommand(
    string Name,
    string Protocol,
    string BaseUrl,
    string Username = "",
    string? Password = null,
    string? Token = null,
    string RootPath = "",
    bool Enabled = true,
    string NetworkPolicy = "direct",
    long? ConnectionId = null);

public sealed record RemoteConnectionSecret(string Password = "", string Token = "");

public sealed record RemoteConnectionDto(
    long Id,
    string Name,
    string Protocol,
    string BaseUrl,
    string Username,
    string RootPath,
    bool Enabled,
    bool HasCredential,
    bool TokenReady,
    string LastTestStatus,
    string LastTestError,
    string? LastTestAt,
    string CreatedAt,
    string UpdatedAt);

public sealed record RemoteConnectionTestResultDto(bool Success, string Message, long ElapsedMilliseconds);

public sealed record RemoteDirectoryEntry(string Name, string Path, bool IsDirectory, long Size, string? ModifiedAt);

public sealed record RemoteDirectoryPage(
    string Path,
    IReadOnlyList<RemoteDirectoryEntry> Entries,
    long Total,
    int Page,
    int PageSize,
    bool FromCache);

public sealed record RemotePlaybackInfo(string Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset? ExpiresAt = null);

public sealed record RemoteReadResult(
    Stream Stream,
    long? ContentLength,
    string? ContentRange,
    string? ContentType,
    bool AcceptRanges,
    IDisposable? Owner) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        Owner?.Dispose();
    }
}

public sealed record RemoteStorageContext(
    long ConnectionId,
    RemoteConnectionProtocol Protocol,
    string BaseUrl,
    string Username,
    RemoteConnectionSecret Secret,
    string RootPath,
    RemoteNetworkPolicy NetworkPolicy,
    bool RiskControlEnabled,
    string UserAgent = "",
    string Referer = "",
    int DirectoryThrottleMs = CloudLibraryPolicy.CloudScanThrottleMilliseconds)
{
    internal string EffectiveUserAgent => string.IsNullOrWhiteSpace(UserAgent)
        ? $"LocalMediaManager/{ProductVersion.Current}"
        : UserAgent;
}

public sealed record ServerSideFfmpegInput(
    string InputPathOrUrl,
    IReadOnlyDictionary<string, string> Headers,
    string? HttpProxyUrl,
    bool IsRemoteCloud,
    long MediaFileId,
    string OriginalFilePath,
    bool IsCloudStorage = false);

public sealed class RemoteRateLimitException(int statusCode, string message) : HttpRequestException(message)
{
    public int HttpStatusCodeValue { get; } = statusCode;
}

public sealed class RemoteFileMissingException(string message) : HttpRequestException(message)
{
    public string Code => "CLOUD_FILE_MISSING";
}

public sealed class RemoteLinkExpiredException(string message) : HttpRequestException(message)
{
    public string Code => "CLOUD_LINK_EXPIRED";
}

public interface IRemoteStorageProvider
{
    Task<RemoteConnectionTestResultDto> TestAsync(RemoteStorageContext context, CancellationToken token);
    Task<RemoteDirectoryPage> ListAsync(RemoteStorageContext context, string path, int page, int pageSize, bool refresh, CancellationToken token);
    Task<RemotePlaybackInfo> ResolvePlaybackAsync(RemoteStorageContext context, string path, CancellationToken token);
    Task<RemoteReadResult> OpenReadAsync(RemoteStorageContext context, string path, string? range, CancellationToken token);
    Task DeleteFileAsync(RemoteStorageContext context, string path, CancellationToken token) =>
        throw new NotSupportedException("当前远程协议不支持从本软件删除远端源文件。");
}

public sealed record RemoteConnectionRecord(
    long Id,
    string Name,
    string Protocol,
    string BaseUrl,
    string Username,
    string SecretCipher,
    string RootPath,
    bool Enabled,
    string LastTestStatus,
    string LastTestError,
    string? LastTestAt,
    string CreatedAt,
    string UpdatedAt);
