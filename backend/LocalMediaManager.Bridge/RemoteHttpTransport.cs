using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace LocalMediaManager.Bridge;

public static class RemoteHttpClientFactory
{
    public static HttpClient Create(RemoteStorageContext context, ProviderNetworkSettingsDto? configuredNetwork)
    {
        ProviderNetworkSettingsDto network = context.NetworkPolicy == RemoteNetworkPolicy.Direct
            ? ProviderNetworkSettingsDto.Default with { ProxyMode = "Direct" }
            : configuredNetwork ?? ProviderNetworkSettingsDto.Default;
        // Redirects are followed manually by RemoteHttpTransport so a 302 to a
        // CDN cannot silently switch from the library's proxy/direct channel.
        SocketsHttpHandler handler = ProviderHttpClients.CreateSocketsHandler(
            network, allowAutoRedirect: false, maxConnectionsPerServer: 4,
            pooledConnectionIdleTimeout: TimeSpan.FromSeconds(45));
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
    }

    /// <summary>
    /// Creates an HttpClient for long-lived video streaming relays. Uses an
    /// infinite request timeout (connect timeout remains bounded by
    /// SocketsHttpHandler) so slow or multi-hour streams are never cut off at
    /// 60 seconds. Caller owns the client and must dispose it only after the
    /// response stream finishes reading.
    /// </summary>
    public static HttpClient CreateForStreaming(RemoteStorageContext context, ProviderNetworkSettingsDto? configuredNetwork)
    {
        ProviderNetworkSettingsDto network = context.NetworkPolicy == RemoteNetworkPolicy.Direct
            ? ProviderNetworkSettingsDto.Default with { ProxyMode = "Direct" }
            : configuredNetwork ?? ProviderNetworkSettingsDto.Default;
        SocketsHttpHandler handler = ProviderHttpClients.CreateSocketsHandler(
            network, allowAutoRedirect: false, maxConnectionsPerServer: 4,
            pooledConnectionIdleTimeout: TimeSpan.FromSeconds(45));
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static HttpClient CreateForPolicy(RemoteNetworkPolicy policy, ProviderNetworkSettingsDto? configuredNetwork, bool allowAutoRedirect = false)
    {
        ProviderNetworkSettingsDto network = policy == RemoteNetworkPolicy.Direct
            ? ProviderNetworkSettingsDto.Default with { ProxyMode = "Direct" }
            : configuredNetwork ?? ProviderNetworkSettingsDto.Default;
        SocketsHttpHandler handler = ProviderHttpClients.CreateSocketsHandler(
            network, allowAutoRedirect: allowAutoRedirect, maxConnectionsPerServer: 4);
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
    }
}

/// <summary>Follows media redirects on the exact HttpClient (and thus the exact
/// direct/proxy channel) selected for the library.</summary>
public static class RemoteHttpTransport
{
    public const int MaxRedirects = 5;

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken token)
    {
        HttpRequestMessage current = request;
        for (int hop = 0; hop <= MaxRedirects; hop++) {
            HttpResponseMessage response = await client.SendAsync(current, HttpCompletionOption.ResponseHeadersRead, token);
            if (!IsRedirect(response.StatusCode) || response.Headers.Location is null)
                return response;

            if (hop == MaxRedirects) {
                response.Dispose();
                throw new HttpRequestException("远程媒体重定向次数过多。");
            }
            Uri? previousUri = current.RequestUri;
            Uri next = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location
                : new Uri(previousUri!, response.Headers.Location);
            response.Dispose();

            bool crossOrigin = previousUri is null
                || !string.Equals(previousUri.Scheme, next.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(previousUri.Host, next.Host, StringComparison.OrdinalIgnoreCase)
                || previousUri.Port != next.Port;

            var redirected = new HttpRequestMessage(current.Method, next);
            if (current.Content is not null) {
                // Media/listing requests are GET/POST with small JSON bodies.
                // Content is buffered before sending so a redirect can replay it.
                byte[] body = await current.Content.ReadAsByteArrayAsync(token);
                redirected.Content = new ByteArrayContent(body);
                foreach (var header in current.Content.Headers)
                    redirected.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            foreach (var header in current.Headers) {
                // Never forward Authorization / Cookie credentials across origins (e.g. OpenList/WebDAV -> third-party CDN).
                if (crossOrigin && (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)))
                    continue;
                redirected.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            current = redirected;
        }
        throw new HttpRequestException("远程媒体重定向次数过多。");
    }

    public static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    public static string BasicAuth(string username, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
}
