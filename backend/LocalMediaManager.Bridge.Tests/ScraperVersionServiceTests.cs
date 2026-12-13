using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ScraperVersionServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-scraper-version-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("v1.4.0-c0e053f", "1.4.0")]
    [InlineData("0.29.0", "0.29.0")]
    [InlineData("V2.10.3+build1", "2.10.3")]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    [InlineData("unknown", null)]
    public void NormalizeVersion_ExtractsExpectedSemverPrefix(string? raw, string? expected)
    {
        Assert.Equal(expected, ScraperVersionService.NormalizeVersion(raw));
    }

    [Fact]
    public void BuildServiceDto_MapsAllComparisonStatesAccurately()
    {
        const string checkedAt = "2026-12-03T00:00:00Z";
        var latest = new ScraperVersionService.LatestReleaseInfo("v0.30.0", "https://github.com/sqzw-x/amane/releases/tag/v0.30.0");

        var unconfigured = ScraperVersionService.BuildServiceDto("amane", "Amane", "", "0.29.0", latest, "https://fallback", checkedAt);
        Assert.Equal("unconfigured", unconfigured.Status);
        Assert.Null(unconfigured.CurrentVersion);
        Assert.Equal("0.30.0", unconfigured.LatestVersion);

        var unreachable = ScraperVersionService.BuildServiceDto("amane", "Amane", "http://127.0.0.1:18080", null, latest, "https://fallback", checkedAt);
        Assert.Equal("unreachable", unreachable.Status);
        Assert.Null(unreachable.CurrentVersion);

        var upstreamError = ScraperVersionService.BuildServiceDto("amane", "Amane", "http://127.0.0.1:18080", "0.29.0", null, "https://fallback", checkedAt);
        Assert.Equal("upstream-error", upstreamError.Status);
        Assert.Equal("0.29.0", upstreamError.CurrentVersion);
        Assert.Null(upstreamError.LatestVersion);
        Assert.Equal("https://fallback", upstreamError.ReleaseUrl);

        var updateAvailable = ScraperVersionService.BuildServiceDto("amane", "Amane", "http://127.0.0.1:18080", "0.29.0", latest, "https://fallback", checkedAt);
        Assert.Equal("update-available", updateAvailable.Status);
        Assert.Equal("0.29.0", updateAvailable.CurrentVersion);
        Assert.Equal("0.30.0", updateAvailable.LatestVersion);

        var upToDate = ScraperVersionService.BuildServiceDto("amane", "Amane", "http://127.0.0.1:18080", "0.30.0", latest, "https://fallback", checkedAt);
        Assert.Equal("up-to-date", upToDate.Status);

        var currentNewer = ScraperVersionService.BuildServiceDto("amane", "Amane", "http://127.0.0.1:18080", "0.31.0", latest, "https://fallback", checkedAt);
        Assert.Equal("current-newer", currentNewer.Status);
    }

    [Fact]
    public async Task GetOverviewAsync_ProbesLocalAndUpstreamUsesFallbackRepoAndCachesUntilForced()
    {
        string dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        string dbPath = Path.Combine(dataDir, "LocalMediaManager.db");
        await DatabaseUpgradeRunner.InitializeFreshAsync(root);

        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAmaneAsync(conn, tx, new AmaneSettingsDto(true, "http://127.0.0.1:18080", "secret-token"));
            await tx.CommitAsync();
        }
        SqliteConnection.ClearAllPools();

        var settingsService = new MetadataProviderSettingsService(dbPath);
        await settingsService.SaveMetaTubeAsync(new MetaTubeSettingsDto(true, "http://127.0.0.1:8080", 30, true, true, false, true));

        int upstreamCalls = 0;
        int localCalls = 0;
        string amaneLatestTag = "v0.30.0";

        var service = new ScraperVersionService(
            settingsService,
            upstreamClientFactory: _ => new HttpClient(new MockHttpHandler(req =>
            {
                Interlocked.Increment(ref upstreamCalls);
                string url = req.RequestUri?.AbsoluteUri ?? "";
                if (url.Contains("sqzw-x/amane", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk($$"""{"tag_name":"{{amaneLatestTag}}","html_url":"https://github.com/sqzw-x/amane/releases/tag/{{amaneLatestTag}}"}""");
                }
                if (url.Contains("metatube-sdk-go", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (url.Contains("metatube-server-releases", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("""{"tag_name":"v1.4.0","html_url":"https://github.com/metatube-community/metatube-server-releases/releases/tag/v1.4.0"}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })),
            localClientFactory: (_, _) => new HttpClient(new MockHttpHandler(req =>
            {
                Interlocked.Increment(ref localCalls);
                string url = req.RequestUri?.AbsoluteUri ?? "";
                if (url.Contains(":18080/api/health", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("""{"status":"ok","version":"0.29.0"}""");
                }
                if (url.Contains(":8080/", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("""{"name":"MetaTube Server","version":"v1.4.0-c0e053f"}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })));

        ScraperVersionsOverviewDto first = await service.GetOverviewAsync();
        Assert.Equal("update-available", first.Amane.Status);
        Assert.Equal("0.29.0", first.Amane.CurrentVersion);
        Assert.Equal("0.30.0", first.Amane.LatestVersion);
        Assert.Equal("up-to-date", first.MetaTube.Status);
        Assert.Equal("1.4.0", first.MetaTube.CurrentVersion);
        Assert.Equal("1.4.0", first.MetaTube.LatestVersion);
        Assert.NotNull(first.Javinizer);
        Assert.Equal("javinizer", first.Javinizer!.Key);
        Assert.Equal("Javinizer-Go", first.Javinizer.Name);

        int callsAfterFirst = upstreamCalls + localCalls;
        amaneLatestTag = "v0.31.0";

        // Second non-forced call uses 6h in-memory cache without firing HTTP probes.
        ScraperVersionsOverviewDto cached = await service.GetOverviewAsync(force: false);
        Assert.Equal("0.30.0", cached.Amane.LatestVersion);
        Assert.Equal(callsAfterFirst, upstreamCalls + localCalls);

        // Forced call bypasses cache and picks up the new upstream release tag.
        ScraperVersionsOverviewDto forced = await service.GetOverviewAsync(force: true);
        Assert.Equal("0.31.0", forced.Amane.LatestVersion);
        Assert.True(upstreamCalls + localCalls > callsAfterFirst);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
