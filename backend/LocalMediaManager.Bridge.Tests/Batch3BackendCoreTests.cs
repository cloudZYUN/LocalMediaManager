using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Batch3BackendCoreTests
{
    [Fact]
    public void CompletenessPolicyDetectsRatingPreviewAndPlaceholderTitleIndependentlyFromHealthRules()
    {
        var metadata = Metadata(
            title: "ABP-001",
            rating: null,
            genres: [],
            actors: [],
            images: [new("Poster", "https://img.example/poster.jpg", "Test")],
            preview: false);

        IReadOnlyList<string> missing = MetadataCompletenessPolicy.MissingFields(metadata, "/media/ABP-001.mp4");
        Assert.Contains("Title", missing);
        Assert.Contains("Rating", missing);
        Assert.Contains("Preview", missing);
        Assert.Contains("Description", missing);
        Assert.Contains("Genres", missing);
        Assert.Contains("Actors", missing);
        Assert.DoesNotContain("rating", MetadataHealthRules.DefaultEnabledFields);

        Assert.True(MetadataTitlePolicy.IsPlaceholderTitle("ABP 001", "ABP-001", null));
        Assert.True(MetadataTitlePolicy.IsPlaceholderTitle("ABP-001.mp4", "ABP-001", "/media/ABP-001.mp4"));
        Assert.False(MetadataTitlePolicy.IsPlaceholderTitle("Real English Title", "ABP-001", "/media/ABP-001.mp4"));
    }

    [Fact]
    public void ScrapeStatusIsCompleteOnlyWhenExhaustedOrTargetsSatisfied()
    {
        var metadata = Metadata("Real Title", rating: null, genres: ["Genre"], actors: ["Actor"],
            images: [new("Poster", "https://img.example/poster.jpg", "Test")], preview: false);

        var exhausted = new MetadataCompletion(true, ["Rating", "Preview"], [], [], "已穷尽");
        var complete = MetadataSyncExecutor.ResolveScrapeStatus(metadata, exhausted, null, [], null);
        Assert.Equal("complete", complete.Status);
        Assert.Contains("已穷尽", complete.Note);

        var failed = new MetadataCompletion(true, ["Rating", "Preview"], [], ["JavBus"], "来源失败");
        Assert.Equal("partial", MetadataSyncExecutor.ResolveScrapeStatus(metadata, failed, null, [], null).Status);

        var skipped = new MetadataCompletion(true, ["Rating", "Preview"], [], [], "目标字段已满足");
        Assert.Equal("partial", MetadataSyncExecutor.ResolveScrapeStatus(metadata, skipped, null, ["JavBus"], null).Status);

        var titleOnly = new HashSet<string>(["Title"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("complete", MetadataSyncExecutor.ResolveScrapeStatus(metadata, failed, titleOnly, [], null).Status);
    }

    [Fact]
    public void MergeUnionsGenresActorsAndPreviewButKeepsHighQualityPrimaryFields()
    {
        var primary = Metadata(
            title: "ABP-001",
            rating: null,
            genres: ["Primary Genre"],
            actors: ["Primary Actor"],
            images: [
                new("Poster", "https://img.example/primary-poster.jpg", "Primary"),
                new("Preview", "https://img.example/primary-preview.jpg", "Primary"),
            ],
            preview: true,
            description: "Primary description",
            series: "Primary Series");
        var fallback = Metadata(
            title: "Fallback Real Title",
            rating: 8.2m,
            genres: ["Primary Genre", "Fallback Genre"],
            actors: ["Primary Actor", "Fallback Actor"],
            images: [
                new("Poster", "https://img.example/fallback-poster.jpg", "Fallback"),
                new("Preview", "https://img.example/fallback-preview.jpg", "Fallback"),
            ],
            preview: true,
            description: "Fallback description",
            series: "Fallback Series");

        ProviderMetadata merged = CompositeMetadataProvider.Merge(primary, fallback);

        Assert.Equal("Fallback Real Title", merged.Title);
        Assert.Equal("Primary description", merged.Description);
        Assert.Equal("Primary Series", merged.Series);
        Assert.Equal(8.2m, merged.Rating);
        Assert.Equal(["Primary Genre", "Fallback Genre"], merged.Genres);
        Assert.Equal(["Primary Actor", "Fallback Actor"], merged.Actors);
        Assert.Equal(2, merged.Images.Count(image => image.Type == "Preview"));
        Assert.Single(merged.Images, image => image.Type == "Poster" && image.Url.Contains("primary-poster"));
    }

    [Fact]
    public void ImageCapabilityRequiresNonEmptyUrlAndUnknownResourceTypeIsNotPoster()
    {
        var missingUrl = Metadata(
            title: "Real Title",
            rating: 8m,
            genres: ["Genre"],
            actors: ["Actor"],
            images: [new("Preview", "", "Test")],
            preview: false);
        Assert.False(MetadataProviderCapabilities.Satisfies(missingUrl, new HashSet<string>(["Preview"], StringComparer.OrdinalIgnoreCase)));

        var withUrl = missingUrl with { Images = [new("Preview", "https://img.example/preview.jpg", "Test")] };
        Assert.True(MetadataProviderCapabilities.Satisfies(withUrl, new HashSet<string>(["Preview"], StringComparer.OrdinalIgnoreCase)));
        Assert.Equal("Unknown", MediaStoragePathResolver.NormalizeResourceType(""));
        Assert.Equal("Poster", MediaStoragePathResolver.NormalizeResourceType("poster"));
        Assert.Equal("Preview", MediaStoragePathResolver.NormalizeResourceType("extrapic"));
    }

    [Fact]
    public async Task JavBusDryRunDoesNotWriteDomainCooldownAndManualSuccessClearsIt()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var responses = new Queue<string>(["503 Service Unavailable", "503 Service Unavailable", "200 OK"]);
        Task server = Task.Run(async () => {
            while (responses.Count > 0) {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                byte[] buffer = new byte[2048];
                await stream.ReadAsync(buffer);
                string status = responses.Dequeue();
                byte[] body = Encoding.UTF8.GetBytes(status.StartsWith("200") ? "JavBus test page" : "unavailable");
                string header = $"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                await stream.WriteAsync(body);
            }
        });
        try {
            var provider = new JavBusProvider();
            var javBus = new JavBusSettingsDto(true, 3, $"http://127.0.0.1:{port}/", 5, 0, "", false, false);
            MetadataProviderContext Context(bool dryRun) => new(
                new MetaTubeSettingsDto(false, "http://metatube.test", 5, false, false, false, false),
                javBus,
                Network: new ProviderNetworkSettingsDto("Direct", "")) { DiagnosticDryRun = dryRun };

            ProviderConnectionResult first = await provider.TestConnectionAsync(Context(true), default);
            Assert.False(first.Success);
            Assert.All(provider.GetDomainHealthSnapshot(javBus), item => Assert.Equal(0, item.ConsecutiveFailures));

            ProviderConnectionResult second = await provider.TestConnectionAsync(Context(false), default);
            Assert.False(second.Success);
            Assert.Contains(provider.GetDomainHealthSnapshot(javBus), item => item.ConsecutiveFailures > 0);

            ProviderConnectionResult success = await provider.TestConnectionAsync(Context(false), default);
            Assert.True(success.Success);
            Assert.All(provider.GetDomainHealthSnapshot(javBus), item => Assert.Equal(0, item.ConsecutiveFailures));
        } finally {
            listener.Stop();
            await Task.WhenAny(server, Task.Delay(1000));
        }
    }

    [Fact]
    public void SystemProxyAlwaysBypassesLoopbackAndPrivateLanHosts()
    {
        var withProxyResolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 10, "blocked")),
            readSystemProxy: _ => new Uri("http://127.0.0.1:7897"),
            probeViaProxyAsync: (_, _, _) => Task.FromResult(new AutoProxyProbeOutcome(true, 15, "HTTP 204")),
            scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([]));
        var proxy = new SystemResourceProxy(ProviderNetworkSettingsDto.Default, resolver: withProxyResolver);
        foreach (string host in new[] { "127.0.0.1", "localhost", "[::1]", "192.168.1.10", "10.0.0.5", "172.22.0.2" }) {
            Uri internalUri = new($"http://{host}:8080/");
            Assert.True(proxy.IsBypassed(internalUri));
            Assert.Null(proxy.GetProxy(internalUri));
        }
        Uri publicUri = new("https://example.com/");
        Assert.False(proxy.IsBypassed(publicUri));
        Assert.Equal("http://127.0.0.1:7897/", proxy.GetProxy(publicUri)?.ToString());
    }

    private static ProviderMetadata Metadata(string title, decimal? rating, IReadOnlyList<string> genres,
        IReadOnlyList<string> actors, IReadOnlyList<MetadataImage> images, bool preview,
        string? description = null, string? series = null) =>
        new("Test", "1", "ABP-001", title, description ?? (preview ? "Description" : null),
            "Director", "Studio", "Publisher", series, 120, "2026-01-01",
            "https://example.com/item", genres, actors, images, rating);
}
