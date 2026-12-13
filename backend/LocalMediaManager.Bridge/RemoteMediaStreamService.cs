using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MediaPlaybackInfoDto(
    long MediaFileId,
    string Mode,
    string? LocalPath,
    string? Url,
    IReadOnlyDictionary<string, string> Headers,
    string StorageType,
    string NetworkPolicy);

public sealed class RemoteMediaStreamService(
    string databasePath,
    RemoteConnectionService connections,
    MetadataProviderSettingsService settings,
    ResourceAccessTicketService tickets,
    string? loopbackBaseUrl = null)
{
    private sealed class ActiveRemoteStreamSlot(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Cloud CDNs such as 115 reject a second concurrent GET on the same file
    // with HTTP 403 while an earlier range request is still open (e.g. browser
    // <video> or FFmpeg seeking to a tail moov atom). Track the active stream
    // per MediaFileId so a new seek cleanly closes the prior upstream socket
    // before opening the next one.
    private readonly ConcurrentDictionary<long, SemaphoreSlim> openGates = new();
    private readonly ConcurrentDictionary<long, ActiveRemoteStreamSlot> activeSlots = new();

    internal static string? ResolveLoopbackBaseUrl(string? listenUrl)
    {
        if (string.IsNullOrWhiteSpace(listenUrl)) return null;
        string? first = listenUrl.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first) || !Uri.TryCreate(first, UriKind.Absolute, out Uri? uri)) return null;
        string host = uri.Host is "0.0.0.0" or "*" or "+" or "::" or "[::]" ? "127.0.0.1" : uri.Host;
        var builder = new UriBuilder(uri.Scheme, host, uri.Port);
        return builder.Uri.ToString().TrimEnd('/');
    }

    internal static string ResolveVideoContentType(string? filePath, string? upstreamContentType)
    {
        if (!string.IsNullOrWhiteSpace(upstreamContentType)
            && upstreamContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            return upstreamContentType;
        string extension = Path.GetExtension(filePath ?? "").ToLowerInvariant();
        return extension switch {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".wmv" => "video/x-ms-wmv",
            ".ts" or ".m2ts" or ".mts" => "video/mp2t",
            ".flv" => "video/x-flv",
            ".ogv" => "video/ogg",
            ".mpg" or ".mpeg" => "video/mpeg",
            _ => !string.IsNullOrWhiteSpace(upstreamContentType) ? upstreamContentType : "application/octet-stream",
        };
    }
    public async Task<MediaPlaybackInfoDto> GetPlaybackInfoAsync(long mediaFileId, CancellationToken token = default)
    {
        RemoteMediaTarget target = await ResolveAsync(mediaFileId, token);
        if (target.StorageType != MediaLibraryStorageType.RemoteCloud)
            return new(mediaFileId, "local", target.FilePath, null, new Dictionary<string, string>(), CloudLibraryPolicy.StorageValue(target.StorageType), target.NetworkPolicy.ToString().ToLowerInvariant());

        RemoteConnectionRecord? record = await connections.GetRecordAsync(target.RemoteConnectionId, token)
            ?? throw new KeyNotFoundException("媒体库关联的远程连接不存在。");
        RemoteStorageContext context = await connections.BuildContextAsync(record, target.NetworkPolicy, token);
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await settings.ReadNetworkAsync());
        RemotePlaybackInfo playback = await provider.ResolvePlaybackAsync(context, target.FilePath, token);
        string? url = playback.Url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && ProviderHttpClients.IsInternalHost(uri.Host)) {
            // Private CDN/mount addresses cannot be reached by an external
            // player through Remote Edge. Hand back the LMM range relay.
            ResourceAccessTicket ticket = tickets.Issue(mediaFileId, "stream", TimeSpan.FromHours(6), "video");
            url = $"/api/media/{mediaFileId}/stream?ticket={Uri.EscapeDataString(ticket.Token)}";
        }
        return new(mediaFileId, "remote", null, url, playback.Headers,
            CloudLibraryPolicy.StorageValue(target.StorageType), target.NetworkPolicy.ToString().ToLowerInvariant());
    }

    /// <summary>
    /// Resolves a server-side FFmpeg/ffprobe input. When the local Bridge
    /// loopback relay is available, remote cloud files route through it so
    /// FFmpeg's seek requests reuse our single-connection handoff and 403 retry
    /// (115 CDN otherwise rejects FFmpeg's overlapping seek socket with 403).
    /// When no loopback origin is configured (e.g. unit tests), falls back to
    /// the provider's direct signed URL and headers.
    /// </summary>
    public async Task<ServerSideFfmpegInput> ResolveServerSideFfmpegInputAsync(long mediaFileId, CancellationToken token = default)
    {
        RemoteMediaTarget target = await ResolveAsync(mediaFileId, token);
        if (target.StorageType != MediaLibraryStorageType.RemoteCloud)
            return new(target.FilePath, new Dictionary<string, string>(), null,
                IsRemoteCloud: false, target.MediaFileId, target.FilePath,
                IsCloudStorage: CloudLibraryPolicy.IsCloud(target.StorageType));

        if (!string.IsNullOrWhiteSpace(loopbackBaseUrl)) {
            ResourceAccessTicket ticket = tickets.Issue(mediaFileId, "stream", TimeSpan.FromMinutes(30), "video");
            string relayUrl = $"{loopbackBaseUrl.TrimEnd('/')}/api/media/{mediaFileId}/stream?ticket={Uri.EscapeDataString(ticket.Token)}";
            return new(relayUrl, new Dictionary<string, string>(), HttpProxyUrl: null,
                IsRemoteCloud: true, target.MediaFileId, target.FilePath, IsCloudStorage: true);
        }

        RemoteConnectionRecord? record = await connections.GetRecordAsync(target.RemoteConnectionId, token)
            ?? throw new KeyNotFoundException("媒体库关联的远程连接不存在。");
        RemoteStorageContext context = await connections.BuildContextAsync(record, target.NetworkPolicy, token);
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await settings.ReadNetworkAsync());
        RemotePlaybackInfo playback = await provider.ResolvePlaybackAsync(context, target.FilePath, token);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in playback.Headers) headers[header.Key] = header.Value;
        if (context.Protocol == RemoteConnectionProtocol.WebDav
            && (!string.IsNullOrWhiteSpace(context.Username) || !string.IsNullOrWhiteSpace(context.Secret.Password)))
            headers["Authorization"] = RemoteHttpTransport.BasicAuth(context.Username, context.Secret.Password);

        string? httpProxyUrl = null;
        if (target.NetworkPolicy == RemoteNetworkPolicy.Proxy) {
            ProviderNetworkSettingsDto configured = await settings.ReadNetworkAsync();
            if (string.Equals(configured.ProxyMode, "Manual", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(configured.ProxyUrl)
                && Uri.TryCreate(playback.Url, UriKind.Absolute, out Uri? targetUri)
                && !NetworkChannelPolicy.IsAlwaysDirectHost(targetUri.Host, configured.DirectBypassDomains)
                && Uri.TryCreate(configured.ProxyUrl, UriKind.Absolute, out Uri? proxyUri)) {
                if (!string.IsNullOrWhiteSpace(configured.Username)) {
                    var builder = new UriBuilder(proxyUri) {
                        UserName = Uri.EscapeDataString(configured.Username),
                        Password = Uri.EscapeDataString(configured.Password ?? ""),
                    };
                    httpProxyUrl = builder.Uri.ToString();
                } else {
                    httpProxyUrl = configured.ProxyUrl;
                }
            }
        }
        return new(playback.Url, headers, httpProxyUrl, IsRemoteCloud: true, target.MediaFileId, target.FilePath, IsCloudStorage: true);
    }

    public async Task<ServerSideFfmpegInput> ResolveMoviePrimaryFfmpegInputAsync(long movieId, CancellationToken token = default)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync(token);
        await using (var pragma = connection.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.Id FROM MediaFiles f
             WHERE f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
             ORDER BY f.IsPrimary DESC, f.Id LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$movie", movieId);
        object? scalar = await command.ExecuteScalarAsync(token);
        if (scalar is null || scalar is DBNull) throw new FileNotFoundException("影片文件不存在。");
        long mediaFileId = Convert.ToInt64(scalar);
        if (mediaFileId <= 0) throw new FileNotFoundException("影片文件不存在。");
        return await ResolveServerSideFfmpegInputAsync(mediaFileId, token);
    }

    public async Task StreamAsync(HttpContext http, long mediaFileId, string? range, CancellationToken token)
    {
        RemoteMediaTarget target = await ResolveAsync(mediaFileId, token);
        if (target.StorageType != MediaLibraryStorageType.RemoteCloud) {
            await StreamLocalAsync(http, target.FilePath, range, token);
            return;
        }

        RemoteConnectionRecord? record = await connections.GetRecordAsync(target.RemoteConnectionId, token)
            ?? throw new KeyNotFoundException("媒体库关联的远程连接不存在。");
        RemoteStorageContext context = await connections.BuildContextAsync(record, target.NetworkPolicy, token);
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await settings.ReadNetworkAsync());

        SemaphoreSlim openGate = openGates.GetOrAdd(mediaFileId, _ => new SemaphoreSlim(1, 1));
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var mySlot = new ActiveRemoteStreamSlot(linkedCts);
        RemoteReadResult? read = null;
        bool slotRegistered = false;
        try {
            await openGate.WaitAsync(linkedCts.Token);
            try {
                if (activeSlots.TryGetValue(mediaFileId, out ActiveRemoteStreamSlot? previous)) {
                    try { previous.Cts.Cancel(); } catch (ObjectDisposedException) { }
                    try {
                        await previous.Closed.Task.WaitAsync(TimeSpan.FromMilliseconds(1500), linkedCts.Token);
                    } catch (TimeoutException) {
                        // Proceed with retry backoff even if prior socket took longer to tear down.
                    }
                    // Give single-connection cloud CDNs (such as 115) a brief beat to register the TCP close.
                    await Task.Delay(150, linkedCts.Token);
                }

                activeSlots[mediaFileId] = mySlot;
                slotRegistered = true;

                read = await OpenReadWithRetryAsync(provider, context, target.FilePath, range, linkedCts.Token);
            } finally {
                openGate.Release();
            }

            http.Response.StatusCode = string.IsNullOrWhiteSpace(read.ContentRange) ? StatusCodes.Status200OK : StatusCodes.Status206PartialContent;
            if (read.ContentLength is long length) http.Response.ContentLength = length;
            if (!string.IsNullOrWhiteSpace(read.ContentRange)) http.Response.Headers.ContentRange = read.ContentRange;
            http.Response.ContentType = ResolveVideoContentType(target.FilePath, read.ContentType);
            http.Response.Headers.AcceptRanges = read.AcceptRanges ? "bytes" : "none";
            http.Response.Headers.CacheControl = "private, max-age=0";
            http.Response.Headers["X-LMM-Playback-Mode"] = "remote-stream";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await read.Stream.CopyToAsync(http.Response.Body, 128 * 1024, linkedCts.Token);
        } catch (OperationCanceledException) when (linkedCts.IsCancellationRequested) {
            // Normal when the player cancels a range request or a newer seek
            // preempts the previous upstream connection on the same file.
            // Abort a preempted partial response cleanly so Kestrel does not
            // log a Content-Length mismatch while tearing down the old socket.
            if (http.Response.HasStarted && !token.IsCancellationRequested)
                http.Abort();
        } finally {
            if (read is not null) {
                try { await read.DisposeAsync(); } catch { }
            }
            if (slotRegistered)
                activeSlots.TryRemove(new KeyValuePair<long, ActiveRemoteStreamSlot>(mediaFileId, mySlot));
            mySlot.Closed.TrySetResult();
        }
    }

    internal static async Task<RemoteReadResult> OpenReadWithRetryAsync(
        IRemoteStorageProvider provider,
        RemoteStorageContext context,
        string path,
        string? range,
        CancellationToken token)
    {
        int[] retryDelaysMs = [350, 700];
        for (int attempt = 0; ; attempt++) {
            try {
                return await provider.OpenReadAsync(context, path, range, token);
            } catch (RemoteLinkExpiredException) when (attempt < retryDelaysMs.Length) {
                await Task.Delay(retryDelaysMs[attempt], token);
            }
        }
    }

    internal async Task<RemoteMediaTarget> ResolveAsync(long mediaFileId, CancellationToken token)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync(token);
        await using (var pragma = connection.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.FilePath, COALESCE(l.StorageType,'local'), COALESCE(l.NetworkPolicy,'direct'),
                   COALESCE(l.RemoteConnectionId,0)
              FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
             WHERE f.Id=$id AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
             LIMIT 1
            """;
        command.Parameters.AddWithValueSafe("$id", mediaFileId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new KeyNotFoundException("影片文件不存在。");
        return new(mediaFileId, reader.GetString(0), CloudLibraryPolicy.ParseStorageType(reader.GetString(1)),
            CloudLibraryPolicy.ParseNetworkPolicy(reader.GetString(2)), reader.GetInt64(3));
    }

    internal static async Task StreamLocalAsync(HttpContext http, string path, string? range, CancellationToken token)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("影片文件不存在。");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        long start = 0;
        long end = length - 1;
        bool partial = false;
        if (!string.IsNullOrWhiteSpace(range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) {
            string[] parts = range[6..].Split('-', 2);
            if (long.TryParse(parts[0], out long parsedStart) && parsedStart >= 0 && parsedStart < length) {
                start = parsedStart;
                if (parts.Length > 1 && long.TryParse(parts[1], out long parsedEnd) && parsedEnd >= start && parsedEnd < length) end = parsedEnd;
                partial = true;
            }
        }
        http.Response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        string localContentType = ResolveVideoContentType(path, null);
        http.Response.ContentType = localContentType == "application/octet-stream" ? "video/mp4" : localContentType;
        http.Response.ContentLength = end - start + 1;
        http.Response.Headers.AcceptRanges = "bytes";
        if (partial) http.Response.Headers.ContentRange = $"bytes {start}-{end}/{length}";
        stream.Seek(start, SeekOrigin.Begin);
        byte[] buffer = new byte[128 * 1024];
        long remaining = end - start + 1;
        while (remaining > 0) {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
            if (read == 0) break;
            await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), token);
            remaining -= read;
        }
    }
}

public sealed record RemoteMediaTarget(
    long MediaFileId,
    string FilePath,
    MediaLibraryStorageType StorageType,
    RemoteNetworkPolicy NetworkPolicy,
    long RemoteConnectionId);
