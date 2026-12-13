namespace LocalMediaManager.Bridge;

public enum NetworkChannelKind
{
    ExternalScrape,
    Direct,
    Media,
}

/// <summary>
/// Keeps the three network channels isolated:
/// external scraping uses the configured proxy; local/cloud control domains are
/// always direct; media streams use the library-level direct/proxy policy.
/// </summary>
public static class NetworkChannelPolicy
{
    private static readonly string[] DomesticCloudDomains =
    [
        "115.com", "115cdn.net", "quark.cn", "alipan.com", "aliyundrive.com",
        "pan.baidu.com", "123pan.com", "123684.com", "123865.com", "lanzou.com",
        "lanzoui.com", "lanzoux.com", "jianguoyun.com", "weiyun.com", "cloud.189.cn",
    ];

    public static bool IsDomesticCloudHost(string? host) =>
        !string.IsNullOrWhiteSpace(host)
        && DomesticCloudDomains.Any(domain => MatchesDomain(host, domain));

    public static bool IsAlwaysDirectHost(string? host, string? bypassDomains = null)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        if (ProviderHttpClients.IsInternalHost(host) || IsDomesticCloudHost(host)) return true;
        return (bypassDomains ?? "")
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(domain => MatchesDomain(host, domain));
    }

    public static ProviderNetworkSettingsDto ForEndpoint(string baseUrl, ProviderNetworkSettingsDto? configured)
    {
        ProviderNetworkSettingsDto clean = MetadataProviderSettingsService.NormalizeNetwork(configured ?? ProviderNetworkSettingsDto.Default);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri)) return clean;
        return IsAlwaysDirectHost(uri.Host, clean.DirectBypassDomains)
            ? ProviderNetworkSettingsDto.Default with { ProxyMode = "Direct" }
            : clean;
    }

    public static ProviderNetworkSettingsDto ForMedia(RemoteNetworkPolicy policy, ProviderNetworkSettingsDto? configured) =>
        policy == RemoteNetworkPolicy.Direct
            ? ProviderNetworkSettingsDto.Default with { ProxyMode = "Direct" }
            : MetadataProviderSettingsService.NormalizeNetwork(configured ?? ProviderNetworkSettingsDto.Default);

    private static bool MatchesDomain(string host, string domain)
    {
        string normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        string candidate = domain.Trim().TrimStart('.').ToLowerInvariant();
        return normalized.Equals(candidate, StringComparison.Ordinal)
            || normalized.EndsWith("." + candidate, StringComparison.Ordinal);
    }
}
