using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed record ScraperServiceVersionDto(
    string Key,
    string Name,
    string? CurrentVersion,
    string? LatestVersion,
    string Status,
    string? ReleaseUrl,
    string? Message,
    string CheckedAt);

public sealed record ScraperVersionsOverviewDto(
    string CheckedAt,
    ScraperServiceVersionDto Amane,
    ScraperServiceVersionDto MetaTube,
    ScraperServiceVersionDto? Javinizer = null);

public sealed class ScraperVersionService(
    MetadataProviderSettingsService settingsService,
    Func<ProviderNetworkSettingsDto, HttpClient>? upstreamClientFactory = null,
    Func<string, ProviderNetworkSettingsDto, HttpClient>? localClientFactory = null)
{
    private const string AmaneLatestReleaseApi = "https://api.github.com/repos/sqzw-x/amane/releases/latest";
    private const string AmaneReleasesPage = "https://github.com/sqzw-x/amane/releases";
    private const string MetaTubeLatestReleaseApi = "https://api.github.com/repos/metatube-community/metatube-sdk-go/releases/latest";
    private const string MetaTubeFallbackReleaseApi = "https://api.github.com/repos/metatube-community/metatube-server-releases/releases/latest";
    private const string MetaTubeReleasesPage = "https://github.com/metatube-community/metatube-sdk-go/releases";
    private const string JavinizerLatestReleaseApi = "https://api.github.com/repos/javinizer/javinizer-go/releases/latest";
    private const string JavinizerReleasesPage = "https://github.com/javinizer/javinizer-go/releases";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private static readonly Regex SemverPrefixRegex = new(@"(\d+(?:\.\d+){1,3})", RegexOptions.CultureInvariant);

    private readonly SemaphoreSlim cacheLock = new(1, 1);
    private DateTimeOffset cachedAt = DateTimeOffset.MinValue;
    private ScraperVersionsOverviewDto? cachedOverview;

    public async Task<ScraperVersionsOverviewDto> GetOverviewAsync(bool force = false, CancellationToken token = default)
    {
        if (!force && cachedOverview is not null && DateTimeOffset.UtcNow - cachedAt < CacheTtl)
            return cachedOverview;

        await cacheLock.WaitAsync(token);
        try
        {
            if (!force && cachedOverview is not null && DateTimeOffset.UtcNow - cachedAt < CacheTtl)
                return cachedOverview;

            AmaneSettingsDto amane = await settingsService.ReadAmaneAsync();
            MetaTubeSettingsDto metaTube = await settingsService.ReadMetaTubeAsync();
            JavinizerSettingsDto javinizer = await settingsService.ReadJavinizerAsync();
            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync();

            using HttpClient upstreamClient = upstreamClientFactory is not null
                ? upstreamClientFactory(network)
                : ProviderHttpClients.Create(12, network);

            Task<LatestReleaseInfo?> amaneLatestTask = FetchLatestGitHubReleaseAsync(
                upstreamClient, AmaneLatestReleaseApi, AmaneReleasesPage, token);
            Task<LatestReleaseInfo?> metaLatestTask = FetchMetaTubeLatestAsync(upstreamClient, token);
            Task<LatestReleaseInfo?> javinizerLatestTask = FetchLatestGitHubReleaseAsync(
                upstreamClient, JavinizerLatestReleaseApi, JavinizerReleasesPage, token);
            Task<string?> amaneCurrentTask = FetchAmaneCurrentVersionAsync(amane.BaseUrl, network, token);
            Task<string?> metaCurrentTask = FetchMetaTubeCurrentVersionAsync(metaTube.BaseUrl, network, token);
            Task<string?> javinizerCurrentTask = FetchJavinizerCurrentVersionAsync(javinizer.BaseUrl, network, token);

            await Task.WhenAll(amaneLatestTask, metaLatestTask, javinizerLatestTask,
                amaneCurrentTask, metaCurrentTask, javinizerCurrentTask);

            string checkedAt = DateTimeOffset.UtcNow.ToString("O");
            ScraperServiceVersionDto amaneDto = BuildServiceDto(
                "amane", "Amane", amane.BaseUrl, amaneCurrentTask.Result, amaneLatestTask.Result, AmaneReleasesPage, checkedAt);
            ScraperServiceVersionDto metaDto = BuildServiceDto(
                "metatube", "MetaTube", metaTube.BaseUrl, metaCurrentTask.Result, metaLatestTask.Result, MetaTubeReleasesPage, checkedAt);
            ScraperServiceVersionDto javinizerDto = BuildServiceDto(
                "javinizer", "Javinizer-Go", javinizer.BaseUrl, javinizerCurrentTask.Result,
                javinizerLatestTask.Result, JavinizerReleasesPage, checkedAt);

            var overview = new ScraperVersionsOverviewDto(checkedAt, amaneDto, metaDto, javinizerDto);
            cachedOverview = overview;
            cachedAt = DateTimeOffset.UtcNow;
            return overview;
        }
        finally
        {
            cacheLock.Release();
        }
    }

    internal static string? NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim().TrimStart('v', 'V');
        Match match = SemverPrefixRegex.Match(trimmed);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static ScraperServiceVersionDto BuildServiceDto(
        string key,
        string name,
        string? baseUrl,
        string? rawCurrent,
        LatestReleaseInfo? latestInfo,
        string fallbackReleaseUrl,
        string checkedAt)
    {
        string? current = NormalizeVersion(rawCurrent);
        string? latest = NormalizeVersion(latestInfo?.TagName);
        string releaseUrl = !string.IsNullOrWhiteSpace(latestInfo?.HtmlUrl)
            ? latestInfo!.HtmlUrl!
            : fallbackReleaseUrl;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new(
                key,
                name,
                null,
                latest,
                "unconfigured",
                releaseUrl,
                latest is null ? $"{name} 尚未配置服务地址。" : $"{name} 上游最新版本 v{latest}（本机尚未配置）。",
                checkedAt);
        }

        if (current is null)
        {
            return new(
                key,
                name,
                null,
                latest,
                "unreachable",
                releaseUrl,
                $"未能读取 {name} 当前运行版本。",
                checkedAt);
        }

        if (latest is null)
        {
            return new(
                key,
                name,
                current,
                null,
                "upstream-error",
                releaseUrl,
                $"当前版本 v{current}（暂无法连接上游版本检查）。",
                checkedAt);
        }

        int compare = UpdateCheckService.CompareVersions(current, latest);
        if (compare < 0)
        {
            return new(
                key,
                name,
                current,
                latest,
                "update-available",
                releaseUrl,
                $"发现新版本 v{latest}（当前 v{current}）",
                checkedAt);
        }

        if (compare > 0)
        {
            return new(
                key,
                name,
                current,
                latest,
                "current-newer",
                releaseUrl,
                $"当前版本 v{current}（上游最新 v{latest}）",
                checkedAt);
        }

        return new(
            key,
            name,
            current,
            latest,
            "up-to-date",
            releaseUrl,
            $"已是最新版本 v{current}",
            checkedAt);
    }

    private HttpClient CreateLocalClient(string baseUrl, ProviderNetworkSettingsDto network) =>
        localClientFactory is not null
            ? localClientFactory(baseUrl, network)
            : ProviderHttpClients.Create(6, ProviderHttpClients.ForEndpoint(baseUrl, network));

    private async Task<string?> FetchAmaneCurrentVersionAsync(
        string? baseUrl,
        ProviderNetworkSettingsDto network,
        CancellationToken token)
    {
        if (!TryBuildRootUri(baseUrl, out Uri? root)) return null;
        try
        {
            using HttpClient client = CreateLocalClient(root!.AbsoluteUri, network);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using HttpResponseMessage response = await client.GetAsync(new Uri(root, "api/health"), cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            using JsonDocument doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cts.Token), cancellationToken: cts.Token);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("version", out JsonElement ver)
                && ver.ValueKind == JsonValueKind.String)
                return ver.GetString();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Swallow local probe failures so version overview degrades gracefully.
        }
        return null;
    }

    private async Task<string?> FetchMetaTubeCurrentVersionAsync(
        string? baseUrl,
        ProviderNetworkSettingsDto network,
        CancellationToken token)
    {
        if (!TryBuildRootUri(baseUrl, out Uri? root)) return null;
        try
        {
            using HttpClient client = CreateLocalClient(root!.AbsoluteUri, network);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using HttpResponseMessage response = await client.GetAsync(root, cts.Token);
            string body = await response.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("data", out JsonElement data)
                        && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("version", out JsonElement nestedVer)
                        && nestedVer.ValueKind == JsonValueKind.String)
                        return nestedVer.GetString();
                    if (doc.RootElement.TryGetProperty("version", out JsonElement rootVer)
                        && rootVer.ValueKind == JsonValueKind.String)
                        return rootVer.GetString();
                }
            }
            catch (JsonException)
            {
                // Fall back to plain text regex extraction if MetaTube returns non-JSON text.
            }
            Match match = Regex.Match(body, @"v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.]+)?", RegexOptions.CultureInvariant);
            return match.Success ? match.Value : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Swallow local probe failures so version overview degrades gracefully.
        }
        return null;
    }

    private async Task<string?> FetchJavinizerCurrentVersionAsync(
        string? baseUrl,
        ProviderNetworkSettingsDto network,
        CancellationToken token)
    {
        if (!TryBuildRootUri(baseUrl, out Uri? root)) return null;
        try
        {
            using HttpClient client = CreateLocalClient(root!.AbsoluteUri, network);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using HttpResponseMessage response = await client.GetAsync(new Uri(root, "health"), cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Headers.TryGetValues("X-Javinizer-Version", out IEnumerable<string>? values))
            {
                string? header = values.FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(header)) return header;
            }
            string body = await response.Content.ReadAsStringAsync(cts.Token);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (string key in new[] { "version", "appVersion", "buildVersion" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out JsonElement version)
                            && version.ValueKind == JsonValueKind.String)
                            return version.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Some builds return plain text; fall through to semver extraction.
            }
            Match match = Regex.Match(body, @"v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.]+)?", RegexOptions.CultureInvariant);
            return match.Success ? match.Value : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<LatestReleaseInfo?> FetchMetaTubeLatestAsync(HttpClient client, CancellationToken token)
    {
        LatestReleaseInfo? primary = await FetchLatestGitHubReleaseAsync(
            client, MetaTubeLatestReleaseApi, MetaTubeReleasesPage, token);
        if (primary is not null) return primary;
        return await FetchLatestGitHubReleaseAsync(
            client, MetaTubeFallbackReleaseApi, MetaTubeReleasesPage, token);
    }

    private static async Task<LatestReleaseInfo?> FetchLatestGitHubReleaseAsync(
        HttpClient client,
        string url,
        string fallbackPage,
        CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"LocalMediaManager/{ProductVersion.Current}");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using HttpResponseMessage response = await client.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            GitHubReleasePayload? payload = await response.Content.ReadFromJsonAsync<GitHubReleasePayload>(cancellationToken: cts.Token);
            if (payload is null || string.IsNullOrWhiteSpace(payload.TagName)) return null;
            return new(payload.TagName, string.IsNullOrWhiteSpace(payload.HtmlUrl) ? fallbackPage : payload.HtmlUrl);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryBuildRootUri(string? raw, out Uri? root)
    {
        root = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? parsed)) return false;
        if (parsed.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(parsed.Host)) return false;
        root = new Uri(parsed.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    internal sealed record LatestReleaseInfo(string TagName, string? HtmlUrl);

    private sealed record GitHubReleasePayload(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("html_url")] string? HtmlUrl);
}
