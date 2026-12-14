using System.Net;
using System.Collections.Concurrent;

namespace LocalMediaManager.Bridge;

internal static class ProviderHttpClients
{
    private static readonly ConcurrentDictionary<string, Lazy<HttpMessageHandler>> Pool = new(StringComparer.Ordinal);

    public static HttpClient Create(int timeoutSeconds, ProviderNetworkSettingsDto? network, string? cookie = null)
    {
        ProviderNetworkSettingsDto clean = MetadataProviderSettingsService.NormalizeNetwork(network ?? ProviderNetworkSettingsDto.Default);
        int timeout = Math.Clamp(timeoutSeconds, 5, 180);
        bool automaticRedirects = string.IsNullOrWhiteSpace(cookie);
        string key = $"{clean.ProxyMode}|{clean.ProxyUrl}|{clean.Username}|{clean.Password}|{automaticRedirects}";
        HttpMessageHandler handler = Pool.GetOrAdd(key, _ => new Lazy<HttpMessageHandler>(() => CreatePooled(clean, automaticRedirects), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        // Callers configure headers and timeouts per request source. Only the handler
        // can be shared: a sent HttpClient rejects later Timeout changes, and shared
        // DefaultRequestHeaders can leak source cookies into concurrent requests.
        return new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(timeout) };
    }

    public static ProviderNetworkSettingsDto ForEndpoint(string baseUrl, ProviderNetworkSettingsDto? network) =>
        NetworkChannelPolicy.ForEndpoint(baseUrl, network);

    internal static bool IsInternalHost(string host)
    {
        string trimmed = (host ?? string.Empty).Trim().TrimEnd('.').Trim('[', ']');
        if (string.IsNullOrWhiteSpace(trimmed)) return true;
        if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase) || !trimmed.Contains('.')) return true;
        if (!IPAddress.TryParse(trimmed, out IPAddress? address))
            return trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
        if (IPAddress.IsLoopback(address)) return true;
        byte[] bytes = address.GetAddressBytes();
        return address.AddressFamily switch {
            System.Net.Sockets.AddressFamily.InterNetwork =>
                bytes[0] == 10
                || bytes[0] == 127
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168),
            System.Net.Sockets.AddressFamily.InterNetworkV6 =>
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (bytes.Length > 0 && (bytes[0] & 0xfe) == 0xfc),
            _ => true,
        };
    }

    internal static Uri? ResolveProxyUri(string? explicitProxyUrl = null, bool includeImageEnvFallbacks = false)
    {
        if (Uri.TryCreate(explicitProxyUrl?.Trim(), UriKind.Absolute, out Uri? explicitUri)
            && explicitUri.Scheme is "http" or "https")
            return explicitUri;
        string[] keys = includeImageEnvFallbacks
            ? ["LMM_EXTERNAL_IMAGE_PROXY", "LMM_JAVBUS_PROXY_URL", "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy"]
            : ["HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy"];
        foreach (string key in keys) {
            string? value = Environment.GetEnvironmentVariable(key)?.Trim();
            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https")
                return uri;
        }
        return null;
    }

    public static SocketsHttpHandler CreateSocketsHandler(
        ProviderNetworkSettingsDto? network = null,
        bool allowAutoRedirect = false,
        int? maxConnectionsPerServer = null,
        string? explicitProxyUrl = null,
        bool includeImageEnvFallbacks = false,
        TimeSpan? pooledConnectionIdleTimeout = null)
    {
        var handler = new SocketsHttpHandler {
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            // Long-lived shared handlers must recycle connections so DNS/IP changes
            // of providers (and NAS-side proxies) are picked up without a restart.
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = pooledConnectionIdleTimeout ?? TimeSpan.FromSeconds(90),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        if (maxConnectionsPerServer is > 0)
            handler.MaxConnectionsPerServer = maxConnectionsPerServer.Value;
        ApplyProxy(handler, network, explicitProxyUrl, includeImageEnvFallbacks);
        return handler;
    }

    private static HttpMessageHandler CreatePooled(ProviderNetworkSettingsDto network, bool automaticRedirects) =>
        CreateSocketsHandler(network, allowAutoRedirect: automaticRedirects);

    public static void ApplyProxy(
        SocketsHttpHandler handler,
        ProviderNetworkSettingsDto? network,
        string? explicitProxyUrl = null,
        bool includeImageEnvFallbacks = false)
    {
        ProviderNetworkSettingsDto clean = MetadataProviderSettingsService.NormalizeNetwork(network ?? ProviderNetworkSettingsDto.Default);
        if (clean.ProxyMode.Equals("Direct", StringComparison.OrdinalIgnoreCase)) {
            handler.UseProxy = false;
            return;
        }
        handler.UseProxy = true;
        if (clean.ProxyMode.Equals("Manual", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(clean.ProxyUrl, UriKind.Absolute, out Uri? manualUri)
            && manualUri.Scheme is "http" or "https") {
            var proxy = new PublicResourceProxy(manualUri);
            if (!string.IsNullOrWhiteSpace(clean.Username))
                proxy.Credentials = new NetworkCredential(clean.Username, clean.Password);
            handler.Proxy = proxy;
            return;
        }
        if (clean.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)) {
            if (Uri.TryCreate(explicitProxyUrl?.Trim(), UriKind.Absolute, out Uri? explicitUri)
                && explicitUri.Scheme is "http" or "https")
                handler.Proxy = new PublicResourceProxy(explicitUri);
            else
                handler.Proxy = new SystemResourceProxy(clean, includeImageEnvFallbacks: includeImageEnvFallbacks);
        }
    }
}

/// <summary>
/// Resolves outbound routing dynamically in Auto ("System") mode via AutoProxyResolver
/// (1. Direct -> 2. System/Env Proxy -> 3. Saved fallback ProxyUrl -> 4. Local port scan),
/// always bypassing internal/LAN/domestic-cloud hosts and returning null (never destination)
/// when direct so .NET SocketsHttpHandler never treats the target website as a proxy server.
/// </summary>
internal sealed class SystemResourceProxy : IWebProxy
{
    private readonly ProviderNetworkSettingsDto network;
    private readonly bool includeImageEnvFallbacks;
    private readonly AutoProxyResolver resolver;

    public SystemResourceProxy(
        ProviderNetworkSettingsDto? network = null,
        bool includeImageEnvFallbacks = false,
        AutoProxyResolver? resolver = null)
    {
        this.network = network ?? ProviderNetworkSettingsDto.Default;
        this.includeImageEnvFallbacks = includeImageEnvFallbacks;
        this.resolver = resolver ?? AutoProxyResolver.Shared;
    }

    public ICredentials? Credentials { get; set; } = CredentialCache.DefaultCredentials;

    public Uri? GetProxy(Uri destination) => ResolveEffectiveProxy(destination);

    public bool IsBypassed(Uri destination) => ResolveEffectiveProxy(destination) is null;

    private Uri? ResolveEffectiveProxy(Uri destination)
    {
        if (destination.Scheme is not ("http" or "https")) return null;
        if (NetworkChannelPolicy.IsAlwaysDirectHost(destination.Host, network.DirectBypassDomains)) return null;
        try {
            AutoProxyResolution resolved = resolver.ResolveSync(network, destination, includeImageEnvFallbacks);
            Uri? candidate = resolved.ProxyUri;
            if (candidate is null || candidate.Scheme is not ("http" or "https")) return null;
            if (Uri.Compare(candidate, destination, UriComponents.AbsoluteUri,
                UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
                return null;
            if (AutoProxyResolver.IsSelfRelayUri(candidate)) return null;
            Credentials = resolved.Credentials ?? CredentialCache.DefaultCredentials;
            return candidate;
        } catch {
            return null;
        }
    }
}
