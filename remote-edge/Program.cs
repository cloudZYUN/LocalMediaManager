using System.IO.Compression;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using LocalMediaManager.RemoteEdge;

var builder = WebApplication.CreateBuilder(args);
// Request and HttpClient information logs include query strings; stream tickets must never reach logs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient.upstream", LogLevel.Warning);
string upstream = (Environment.GetEnvironmentVariable("LMM_EDGE_SERVER_ORIGIN") ?? "http://localmediamanager-server:47831").TrimEnd('/');
string listen = Environment.GetEnvironmentVariable("LMM_EDGE_URL") ?? "https://0.0.0.0:47931";
bool allowHttpTest = Environment.GetEnvironmentVariable("LMM_EDGE_ALLOW_HTTP_TEST") == "1";
bool lanOnly = Environment.GetEnvironmentVariable("LMM_EDGE_LAN_ONLY") != "0";
string bridgeTokenPath = Environment.GetEnvironmentVariable("LMM_BRIDGE_TOKEN_FILE") ?? "/run/localmediamanager/bridge-token";
string? ReadBridgeToken()
{
    try
    {
        string value = File.ReadAllText(bridgeTokenPath).Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
    catch (IOException) { return null; }
    catch (UnauthorizedAccessException) { return null; }
}
if (listen.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !allowHttpTest)
    throw new InvalidOperationException("Remote Edge 必须使用 HTTPS；仅隔离测试可设置 LMM_EDGE_ALLOW_HTTP_TEST=1。");

EdgeCertificateManager? certManager = null;
if (!allowHttpTest)
{
    string caCertPath = Environment.GetEnvironmentVariable("LMM_EDGE_CA_CERTIFICATE_PATH") ?? "/certs/lmm-local-ca.crt";
    string caKeyPath = Environment.GetEnvironmentVariable("LMM_EDGE_CA_CERTIFICATE_KEY_PATH") ?? "/certs/lmm-local-ca.key";
    string certificatePath = Environment.GetEnvironmentVariable("LMM_EDGE_CERTIFICATE_PATH") ?? "/certs/edge-ca.crt";
    string certificateKeyPath = Environment.GetEnvironmentVariable("LMM_EDGE_CERTIFICATE_KEY_PATH") ?? "/certs/edge-ca.key";
    string[] configuredHosts = (Environment.GetEnvironmentVariable("LMM_EDGE_CERTIFICATE_HOSTNAMES") ?? "localmediamanager-remote-edge")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    certManager = new EdgeCertificateManager(caCertPath, caKeyPath, certificatePath, certificateKeyPath, configuredHosts);
    builder.WebHost.ConfigureKestrel(options => options.ConfigureHttpsDefaults(https =>
    {
        https.ServerCertificateSelector = (_, hostName) => certManager.SelectCertificate(hostName);
    }));
}
builder.WebHost.UseUrls(listen);
// Enforce path-scoped request limits explicitly in middleware (2 GiB backup upload, 65 MiB image upload, 64 MiB default).
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = null);
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes =
    [
        "application/json",
        "application/problem+json",
        "text/plain",
        "text/csv",
        "text/css",
        "application/javascript",
        "text/javascript",
        "image/svg+xml",
    ];
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins("http://tauri.localhost", "https://tauri.localhost", "tauri://localhost")
    .AllowAnyHeader()
    .AllowAnyMethod()
    .SetPreflightMaxAge(TimeSpan.FromHours(2))));
builder.Services.AddHttpClient("upstream", client =>
{
    client.BaseAddress = new Uri(upstream);
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    UseCookies = false,
    AllowAutoRedirect = false,
    AutomaticDecompression = DecompressionMethods.None,
    ConnectTimeout = TimeSpan.FromSeconds(10),
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
});

var app = builder.Build();
if (certManager is not null)
{
    app.Lifetime.ApplicationStopping.Register(() => certManager.Dispose());
    var leaf = certManager.CurrentLeafCertificate;
    var ca = certManager.RootCaCertificate;
    app.Logger.LogInformation(
        "Remote Edge TLS ready. leafThumbprint={LeafThumbprint} leafExpiresUtc={LeafExpires:O} caThumbprint={CaThumbprint} caExpiresUtc={CaExpires:O}",
        leaf.Thumbprint, leaf.NotAfter.ToUniversalTime(), ca?.Thumbprint ?? "external", ca?.NotAfter.ToUniversalTime());
}

var rateLimiter = new EdgeRateLimiter();
app.UseCors();
app.UseResponseCompression();
app.Use(async (context, next) =>
{
    IPAddress? remoteIp = context.Connection.RemoteIpAddress;
    string clientAddress = remoteIp is null
        ? "unknown"
        : (remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp).ToString();
    if (lanOnly && !EdgeLanAccess.IsAllowed(remoteIp))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { code = "LAN_ONLY", message = "Remote Bridge 仅允许局域网访问。" });
        return;
    }
    if (certManager is not null && context.Request.Host.HasValue)
    {
        if (certManager.EnsurePrivateIpSan(context.Request.Host.Value))
            app.Logger.LogInformation("Remote Edge renewed leaf certificate to include LAN host {Host}.", context.Request.Host.Host);
    }
    string? pathValue = context.Request.Path.Value;
    EdgeRateLimitDecision decision = rateLimiter.TryEnter(clientAddress, pathValue);
    if (!decision.Allowed)
    {
        app.Logger.LogWarning(
            "Remote Edge rate limit rejected {Category} request. path={Path} count={Count} limit={Limit} windowSeconds={WindowSeconds}",
            decision.Category, pathValue, decision.Count, decision.Limit, decision.Window.TotalSeconds);
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = Math.Max(1, Math.Ceiling(decision.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.WriteAsJsonAsync(new { code = "EDGE_RATE_LIMIT", message = "请求过于频繁，请稍后重试。" });
        return;
    }
    long maxBodyBytes = EdgeRequestPolicy.MaxBodyBytesForPath(pathValue);
    var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (bodySizeFeature is { IsReadOnly: false }) bodySizeFeature.MaxRequestBodySize = maxBodyBytes;
    if (context.Request.ContentLength is long contentLength && contentLength > maxBodyBytes)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        await context.Response.WriteAsJsonAsync(new { code = "PAYLOAD_TOO_LARGE", message = "请求体超过大小限制。" });
        return;
    }
    // Paused video players stall TCP reads for minutes; do not let Kestrel abort the stream after 5s.
    if (IsVideoStreamPath(pathValue))
    {
        IHttpMinResponseDataRateFeature? minRate = context.Features.Get<IHttpMinResponseDataRateFeature>();
        if (minRate is not null) minRate.MinDataRate = null;
    }
    context.Request.Headers.Remove("X-LMM-Session");
    context.Request.Headers.Remove("X-LMM-LAN-ACCESS");
    StripForwardedHeaders(context.Request.Headers);
    await next();
});

app.Run(async context =>
{
    // Read-only public CA certificate download (LAN-gated, never serves private keys)
    // so Windows clients can import the 20-year private Root CA once.
    if (context.Request.Path.Equals("/ca.crt", StringComparison.OrdinalIgnoreCase)
        && HttpMethods.IsGet(context.Request.Method)
        && certManager is not null
        && File.Exists(certManager.CaCertificatePath))
    {
        context.Response.ContentType = "application/x-x509-ca-cert";
        context.Response.Headers.ContentDisposition = "attachment; filename=\"lmm-local-ca.crt\"";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.SendFileAsync(certManager.CaCertificatePath, context.RequestAborted);
        return;
    }
    if (!(context.Request.Path.StartsWithSegments("/api") || context.Request.Path.Equals("/health")))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
    string encodedPathAndQuery = context.Request.PathBase.ToUriComponent()
        + context.Request.Path.ToUriComponent()
        + context.Request.QueryString.ToUriComponent();
    using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), encodedPathAndQuery);
    bool canHaveBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? false;
    if (canHaveBody || context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        request.Content = new StreamContent(context.Request.Body, 65536);
    foreach (var pair in context.Request.Headers)
    {
        // Strip Host, internal auth/forwarded headers, RFC 9110 hop-by-hop headers, and Accept-Encoding
        // (let RemoteEdge compress once at the edge instead of double-compressing across localhost/Docker).
        if (pair.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals("X-LMM-Session", StringComparison.OrdinalIgnoreCase)
            || pair.Key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
            || IsHopByHopHeader(pair.Key)) continue;
        if (!request.Headers.TryAddWithoutValidation(pair.Key, pair.Value.ToArray()) && request.Content is not null)
            request.Content.Headers.TryAddWithoutValidation(pair.Key, pair.Value.ToArray());
    }
    if (lanOnly || EdgeLanAccess.IsAllowed(context.Connection.RemoteIpAddress))
    {
        request.Headers.TryAddWithoutValidation("X-LMM-LAN-ACCESS", "1");
        // LAN access is authenticated for this deployment boundary, but the
        // internal Bridge session must still be present for host-only NAS
        // endpoints. Read the token from the shared run volume, never from
        // the browser request.
        string? bridgeToken = ReadBridgeToken();
        if (!string.IsNullOrWhiteSpace(bridgeToken))
            request.Headers.TryAddWithoutValidation("X-LMM-Session", bridgeToken);
    }
    TimeSpan? upstreamTimeout = UpstreamTimeoutForPath(context.Request.Path.Value);
    using CancellationTokenSource? timeoutCts = upstreamTimeout is { } limit
        ? CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
        : null;
    if (timeoutCts is not null && upstreamTimeout is { } configuredLimit)
        timeoutCts.CancelAfter(configuredLimit);
    CancellationToken upstreamToken = timeoutCts?.Token ?? context.RequestAborted;
    try
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, upstreamToken);
        context.Response.StatusCode = (int)response.StatusCode;
        foreach (var pair in response.Headers)
        {
            if (IsHopByHopHeader(pair.Key)) continue;
            context.Response.Headers[pair.Key] = pair.Value.ToArray();
        }
        bool isHeadRequest = HttpMethods.IsHead(context.Request.Method);
        bool clientAcceptsCompression = ClientAcceptsCompression(context.Request.Headers.AcceptEncoding.ToString());
        bool responseCompressible = !isHeadRequest
            && clientAcceptsCompression
            && !response.Content.Headers.ContentEncoding.Any()
            && IsCompressibleContentType(response.Content.Headers.ContentType?.MediaType);
        foreach (var pair in response.Content.Headers)
        {
            if (IsHopByHopHeader(pair.Key)) continue;
            // Clear upstream Content-Length when ResponseCompression middleware will wrap the body.
            if (responseCompressible && pair.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            context.Response.Headers[pair.Key] = pair.Value.ToArray();
        }
        if (isHeadRequest) return;
        await response.Content.CopyToAsync(context.Response.Body, upstreamToken);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // Client closed connection (e.g., stopped video stream or navigated away).
    }
    catch (IOException) when (context.RequestAborted.IsCancellationRequested)
    {
        // Client reset TCP socket while streaming body.
    }
    catch (IOException error)
    {
        app.Logger.LogWarning("Remote Edge upstream I/O error for {Path}: {Error}", context.Request.Path.Value, error.Message);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsJsonAsync(new { code = "UPSTREAM_UNAVAILABLE", message = "上游媒体服务传输中断，请稍后重试。" });
        }
    }
    catch (OperationCanceledException error)
    {
        app.Logger.LogWarning("Remote Edge upstream request timed out for {Path}: {Error}", context.Request.Path.Value, error.Message);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            await context.Response.WriteAsJsonAsync(new { code = "UPSTREAM_TIMEOUT", message = "上游媒体服务响应超时，请稍后重试。" });
        }
    }
    catch (HttpRequestException error)
    {
        app.Logger.LogWarning("Remote Edge upstream request failed for {Path}: {Error}", context.Request.Path.Value, error.Message);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsJsonAsync(new { code = "UPSTREAM_UNAVAILABLE", message = "上游媒体服务暂时不可用，请稍后重试。" });
        }
    }
});
await app.RunAsync();

static TimeSpan? UpstreamTimeoutForPath(string? path)
{
    if (IsVideoStreamPath(path)) return null;
    if (path is null) return TimeSpan.FromSeconds(180);
    if (path.Equals("/api/settings/data-safety/backup/upload", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/settings/data-safety/backup", StringComparison.OrdinalIgnoreCase))
        return TimeSpan.FromMinutes(30);
    if (path.Equals("/api/health-check/run", StringComparison.OrdinalIgnoreCase))
        return TimeSpan.FromMinutes(10);
    return TimeSpan.FromSeconds(180);
}

static bool IsVideoStreamPath(string? path) =>
    path is not null
    && ((path.StartsWith("/api/videos/", StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/stream/hls/", StringComparison.OrdinalIgnoreCase)))
        || (path.StartsWith("/api/media/", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase)));

static bool IsHopByHopHeader(string name) =>
    name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
    || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
    || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);

static bool ClientAcceptsCompression(string acceptEncoding) =>
    !string.IsNullOrEmpty(acceptEncoding)
    && (acceptEncoding.Contains("br", StringComparison.OrdinalIgnoreCase)
        || acceptEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase));

static bool IsCompressibleContentType(string? mediaType) =>
    mediaType is not null
    && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/problem+json", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("text/csv", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("text/css", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/javascript", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("text/javascript", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase));

static void StripForwardedHeaders(IHeaderDictionary headers)
{
    List<string>? toRemove = null;
    foreach (string key in headers.Keys)
    {
        if (key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase))
        {
            toRemove ??= new List<string>(2);
            toRemove.Add(key);
        }
    }
    if (toRemove is not null)
    {
        foreach (string key in toRemove) headers.Remove(key);
    }
}
