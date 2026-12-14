using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed class ProviderNetworkException(string provider, Uri uri, string message, Exception? inner = null)
    : HttpRequestException(message, inner)
{
    public string Provider { get; } = provider;
    public Uri Uri { get; } = uri;
}

public static class ProviderNetworkDiagnostics
{
    private static readonly Regex CloudflareChallenge = new("cf-chl|driver-verify|checking your browser|turnstile|Attention Required!|cf-error-details|Enable JavaScript and cookies to continue|DDoS-Guard|Verify you are human", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Match explicit challenge/login markers only. Generic words such as
    // "region" and "sign in" also occur in normal navigation and ad markup.
    private static readonly Regex Blocked = new("captcha|age.?check|age.?verification|(?:sign.?in|login)\\s+(?:page|required)|not-available-in-your-region|region\\s+(?:blocked|restricted)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<string> ProbeAsync(string provider, Uri uri, int timeoutSeconds, Action<HttpRequestMessage>? configure = null,
        CancellationToken token = default, ProviderNetworkSettingsDto? network = null)
    {
        var lines = new List<string>();
        var watch = Stopwatch.StartNew();
        ProviderNetworkSettingsDto cleanNetwork = ProviderHttpClients.ForEndpoint(uri.AbsoluteUri, network);
        (Uri? proxyUri, string? effectiveChannel) = await EffectiveProxyAsync(uri, cleanNetwork, token);
        lines.Add(string.IsNullOrWhiteSpace(effectiveChannel)
            ? $"Proxy Mode: {cleanNetwork.ProxyMode}"
            : $"Proxy Mode: {cleanNetwork.ProxyMode} ({effectiveChannel})");
        bool skipDirectTcp = cleanNetwork.ProxyMode.Equals("Manual", StringComparison.OrdinalIgnoreCase) || proxyUri is not null;

        if (skipDirectTcp) {
            lines.Add(proxyUri is null
                ? "Direct TCP skipped because manual proxy is configured"
                : $"Direct TCP skipped because proxy {AutoProxyResolver.FormatProxyDisplay(proxyUri)} is active");
        } else {
            IPAddress[] addresses;
            try {
                lines.Add($"DNS Resolve: {uri.Host}");
                addresses = await Dns.GetHostAddressesAsync(uri.Host, token).WaitAsync(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 60)), token);
                lines.Add($"DNS OK: {string.Join(", ", addresses.Select(value => value.ToString()).Take(4))}");
            } catch (Exception error) when (error is SocketException or TimeoutException or OperationCanceledException) {
                lines.Add($"DNS Failed: {error.Message}");
                return Format(provider, lines, watch);
            }

            int port = uri.Port > 0 ? uri.Port : uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
            try {
                lines.Add($"TCP Connect: {uri.Host}:{port}");
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(addresses, port, token).AsTask().WaitAsync(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 60)), token);
                lines.Add("TCP Connected");

                if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) {
                    lines.Add("TLS Handshake");
                    using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, errors) => errors == SslPolicyErrors.None);
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, token)
                        .WaitAsync(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 60)), token);
                    lines.Add($"TLS OK: {ssl.SslProtocol}");
                }
            } catch (Exception error) when (error is SocketException or IOException or AuthenticationException or TimeoutException or OperationCanceledException) {
                lines.Add($"{(uri.Scheme == "https" ? "TLS/TCP" : "TCP")} Failed: {error.Message}");
                return Format(provider, lines, watch);
            }
        }

        await ProbeHttpCoreAsync(uri, timeoutSeconds, allowAutoRedirect: false, includeRedirectDetails: true, configure, cleanNetwork, lines, token);
        return Format(provider, lines, watch);
    }

    public static async Task<string> ProbeHttpAsync(string provider, Uri uri, int timeoutSeconds,
        Action<HttpRequestMessage>? configure = null, CancellationToken token = default,
        ProviderNetworkSettingsDto? network = null)
    {
        var lines = new List<string>();
        var watch = Stopwatch.StartNew();
        ProviderNetworkSettingsDto cleanNetwork = ProviderHttpClients.ForEndpoint(uri.AbsoluteUri, network);
        lines.Add($"Proxy Mode: {cleanNetwork.ProxyMode}");
        await ProbeHttpCoreAsync(uri, timeoutSeconds, allowAutoRedirect: true, includeRedirectDetails: false, configure, cleanNetwork, lines, token);
        return Format(provider, lines, watch);
    }

    private static async Task ProbeHttpCoreAsync(Uri uri, int timeoutSeconds, bool allowAutoRedirect, bool includeRedirectDetails,
        Action<HttpRequestMessage>? configure, ProviderNetworkSettingsDto cleanNetwork, List<string> lines, CancellationToken token)
    {
        try
        {
            using var handler = ProviderHttpClients.CreateSocketsHandler(cleanNetwork, allowAutoRedirect: allowAutoRedirect);
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 180)),
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            configure?.Invoke(request);
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            lines.Add($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            Uri? location = includeRedirectDetails ? response.Headers.Location : null;
            if (location is not null)
                lines.Add($"Redirect: {location}");
            if (includeRedirectDetails && response.Headers.Server.Count > 0)
            {
                string server = string.Join(" ", response.Headers.Server);
                if (!string.IsNullOrWhiteSpace(server)) lines.Add($"Server: {server}");
            }
            string sample = await ReadSampleAsync(response, token);
            bool redirectChallenge = location is not null && CloudflareChallenge.IsMatch(location.AbsoluteUri);
            bool cloudflareChallenge = CloudflareChallenge.IsMatch(sample) || redirectChallenge;
            if (cloudflareChallenge)
                lines.Add(redirectChallenge ? "Cloudflare: verification redirect detected" : "Cloudflare: detected");
            if (Blocked.IsMatch(sample)) lines.Add("Blocked Page: login/age/region/captcha signal detected");
            if (response.IsSuccessStatusCode && !cloudflareChallenge && !Blocked.IsMatch(sample))
                lines.Add("Parse Input: reachable HTML/API response");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException)
        {
            lines.Add(error is TaskCanceledException ? "HTTP Timeout" : $"HTTP Failed: {error.Message}");
        }
    }

    public static void BrowserHeaders(HttpRequestMessage request, string? cookie = null, string? referer = null)
    {
        Uri targetUri = request.RequestUri
            ?? (Uri.TryCreate(referer, UriKind.Absolute, out Uri? refUri) ? refUri : new Uri("https://www.javbus.com/"));
        DirectScrapeBrowserProfiles.ApplyNavigationHeaders(request, targetUri, referer, cookie);
    }

    public static void JsonHeaders(HttpRequestMessage request)
    {
        request.Headers.UserAgent.ParseAdd($"LocalMediaManager/{ProductVersion.Current}");
        request.Headers.Accept.ParseAdd("application/json,*/*;q=0.8");
    }

    private static async Task<(Uri? ProxyUri, string? Channel)> EffectiveProxyAsync(
        Uri uri, ProviderNetworkSettingsDto network, CancellationToken token)
    {
        if (NetworkChannelPolicy.IsAlwaysDirectHost(uri.Host, network.DirectBypassDomains))
            return (null, null);
        if (!network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            return (null, null);
        try {
            AutoProxyResolution resolved = await AutoProxyResolver.Shared.ResolveAsync(
                network, includeImageEnvFallbacks: false, forceRefresh: false, allowAutoSave: true, token);
            return (resolved.ProxyUri, resolved.EffectiveChannel);
        } catch {
            return (null, null);
        }
    }

    private static async Task<string> ReadSampleAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength == 0) return "";
        await using Stream stream = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[16384];
        int read = await stream.ReadAsync(buffer, token);
        return read <= 0 ? "" : System.Text.Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static string Format(string provider, IReadOnlyList<string> lines, Stopwatch watch) =>
        $"{provider} network trace ({watch.ElapsedMilliseconds} ms): {string.Join(" -> ", lines)}";
}
