using System.Collections.Concurrent;
using System.Net;

namespace LocalMediaManager.Bridge;

internal static class ExternalImageHttpClient
{
    private static readonly ConcurrentDictionary<string, Lazy<SocketsHttpHandler>> PooledHandlers = new(StringComparer.Ordinal);

    public static HttpClient CreateClient(ProviderNetworkSettingsDto network)
    {
        ProviderNetworkSettingsDto clean = MetadataProviderSettingsService.NormalizeNetwork(network);
        string key = $"{clean.ProxyMode}|{clean.ProxyUrl}|{clean.Username}|{clean.Password}";
        SocketsHttpHandler handler = PooledHandlers.GetOrAdd(key, _ => new Lazy<SocketsHttpHandler>(() => CreateSocketsHandler(clean), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return new HttpClient(handler, disposeHandler: false);
    }

    public static async Task<HttpClient> CreateForDownloadAsync(
        IHttpClientFactory? clients,
        string? databasePath,
        ProviderNetworkSettingsDto? network,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? explicitEnv = Environment.GetEnvironmentVariable("LMM_EXTERNAL_IMAGE_PROXY")?.Trim();
        if (Uri.TryCreate(explicitEnv, UriKind.Absolute, out Uri? envUri) && envUri.Scheme is "http" or "https")
            return clients is not null
                ? clients.CreateClient("MetadataImages")
                : CreateClient(new ProviderNetworkSettingsDto("Manual", envUri.ToString()));

        ProviderNetworkSettingsDto? resolved = network;
        if (resolved is null && !string.IsNullOrWhiteSpace(databasePath) && File.Exists(databasePath)) {
            try {
                resolved = await new MetadataProviderSettingsService(databasePath).ReadNetworkAsync();
            } catch {
                resolved = null;
            }
        }
        ProviderNetworkSettingsDto clean = MetadataProviderSettingsService.NormalizeNetwork(resolved ?? ProviderNetworkSettingsDto.Default);
        // Keep the factory seam for tests and for the System-proxy handler, which
        // itself resolves the system proxy dynamically. Manual/Direct always use
        // the current settings snapshot and never a startup-time client.
        if (clients is not null && clean.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            return clients.CreateClient("MetadataImages");
        return CreateClient(clean);
    }

    public static SocketsHttpHandler CreateSocketsHandler(ProviderNetworkSettingsDto? network) =>
        ProviderHttpClients.CreateSocketsHandler(
            MetadataProviderSettingsService.NormalizeNetwork(network ?? ProviderNetworkSettingsDto.Default),
            allowAutoRedirect: false,
            maxConnectionsPerServer: 16,
            includeImageEnvFallbacks: true,
            pooledConnectionIdleTimeout: TimeSpan.FromSeconds(60));

    public static SocketsHttpHandler CreateSocketsHandler(string? proxyUrl) =>
        ProviderHttpClients.CreateSocketsHandler(
            ProviderNetworkSettingsDto.Default,
            allowAutoRedirect: false,
            maxConnectionsPerServer: 16,
            explicitProxyUrl: proxyUrl,
            includeImageEnvFallbacks: true,
            pooledConnectionIdleTimeout: TimeSpan.FromSeconds(60));
}

internal sealed class PublicResourceProxy(Uri proxy) : IWebProxy
{
    public ICredentials? Credentials { get; set; }

    public Uri GetProxy(Uri destination) => IsBypassed(destination) ? destination : proxy;

    public bool IsBypassed(Uri destination) =>
        destination.Scheme is not ("http" or "https") || ProviderHttpClients.IsInternalHost(destination.Host);
}
