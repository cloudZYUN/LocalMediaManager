using System.Net;
using System.Text.Json;
using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ProviderEngineTests
{
    [Fact]
    public void CatalogDeclaresStableOrderCapabilitiesAndRequirements()
    {
        Assert.Equal(["Amane", "MetaTube", "Javinizer", "JavBus"], ProviderCatalog.All.Select(value => value.Name));
        Assert.True(ProviderCatalog.Get("Amane").RequiresAuthentication);
        Assert.False(ProviderCatalog.Get("MetaTube").RequiresPath);
        Assert.True(ProviderCatalog.Supports("JavBus", "Actors"));
        Assert.True(ProviderCatalog.Supports("JavBus", "Detail"));
        Assert.True(ProviderCatalog.Supports("JavBus", "Fanart"));
        Assert.False(ProviderCatalog.Supports("JavBus", "NFO"));
        Assert.False(ProviderCatalog.Supports("JavBus", "Plot"));
        Assert.True(ProviderCatalog.Supports("MetaTube", "Tags"));
        Assert.True(ProviderCatalog.Supports("Amane", "Director"));
        Assert.True(ProviderCatalog.Supports("Amane", "Duration"));
        Assert.True(ProviderCatalog.Supports("Amane", "Preview"));
        Assert.True(ProviderCatalog.Supports("Javinizer", "Fanart"));
    }

    [Fact]
    public void ManagerResolvesProvidersAndHonorsEnabledOrder()
    {
        var amane = new FakeProvider("Amane");
        var meta = new FakeProvider("MetaTube");
        var bus = new FakeProvider("JavBus");
        var manager = new ProviderManager([bus, meta, amane]);

        MetadataProviderContext context = Context();
        Assert.Same(meta, manager.ResolveMetadataProvider("metatube"));
        Assert.Equal(["MetaTube", "JavBus"], manager.OrderedMetadataProviders(context).Select(value => value.Name));
        Assert.Equal(["JavBus"], manager.OrderedMetadataProviders(context with { PreferredSource = "JavBus" }).Select(value => value.Name));
    }

    [Fact]
    public void ManagerHonorsConfiguredJavBusPriority()
    {
        var manager = new ProviderManager([new FakeProvider("JavBus"), new FakeProvider("MetaTube")]);
        MetadataProviderContext context = Context() with { JavBus = Context().JavBus with { Priority = 1 } };
        Assert.Equal("JavBus", manager.OrderedMetadataProviders(context).First().Name);
    }

    [Fact]
    public async Task SdkProviderCanRegisterWithoutChangingSynchronizationDispatch()
    {
        var sdk = new DirectSdkProvider();
        var manager = new ProviderManager(new IProviderSdk[] { sdk });

        Assert.Same(sdk, manager.Resolve("MetaTube"));
        ProviderPlaygroundResult result = await manager.ExecuteAsync("MetaTube", "ABW-001", Context(), true, CancellationToken.None);
        Assert.Equal("SDK ABW-001", result.ProviderResult?.Title);
    }

    [Fact]
    public async Task CacheKeyUsesProviderAndNormalizedCode()
    {
        var provider = new FakeProvider("JavBus");
        var manager = new ProviderManager([provider]);

        ProviderPlaygroundResult first = await manager.ExecuteAsync("JavBus", "sone-001", Context(), false, CancellationToken.None);
        ProviderPlaygroundResult second = await manager.ExecuteAsync("JavBus", "SONE001", Context(), false, CancellationToken.None);

        Assert.False(first.Cache.Hit);
        Assert.True(second.Cache.Hit);
        Assert.Equal(1, provider.SearchCalls);
        Assert.Equal("JavBus:SONE-001", second.Cache.Key);
    }

    [Fact]
    public async Task CacheExpiresAndCanBeCleared()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-07-25T00:00:00Z");
        var provider = new FakeProvider("MetaTube");
        var manager = new ProviderManager([provider], cacheTtl: TimeSpan.FromMinutes(1), clock: () => now);

        await manager.ExecuteAsync("MetaTube", "ABW-001", Context(), false, CancellationToken.None);
        Assert.Equal(1, manager.CacheEntryCount);
        Assert.Equal(1, manager.HistoryEntryCount);
        now = now.AddMinutes(2);
        await manager.ExecuteAsync("MetaTube", "ABW-001", Context(), false, CancellationToken.None);
        Assert.Equal(2, provider.SearchCalls);
        Assert.Equal(1, manager.ClearCache());
        Assert.Equal(0, manager.CacheEntryCount);
    }

    [Fact]
    public async Task MockProviderIsOfflineDeterministicAndPlaygroundNeverWrites()
    {
        var manager = new ProviderManager(new IProviderSdk[] { new MockMetadataProvider() });
        ProviderPlaygroundResult result = await manager.ExecuteAsync("Mock", "IPX-123", Context(), true, CancellationToken.None);

        Assert.Equal("Mock IPX-123", result.ProviderResult?.Title);
        Assert.Contains(result.Diagnostics, value => value.Stage == "Writer" && value.Status == "Skipped");
        Assert.Contains(result.RawResponses, value => value.Format == "json" && value.Content.Contains("offline"));
        Assert.True(result.ParserSucceeded);
    }

    [Fact]
    public async Task RawCaptureRedactsSecrets()
    {
        var provider = new FakeProvider("JavBus", raw: "Cookie: secret-value Authorization=BearerToken password=hunter2 {\"token\":\"json-secret\"}");
        var manager = new ProviderManager([provider]);
        ProviderPlaygroundResult result = await manager.ExecuteAsync("JavBus", "IPX-123", Context(), true, CancellationToken.None);
        string raw = Assert.Single(result.RawResponses).Content;

        Assert.DoesNotContain("secret-value", raw);
        Assert.DoesNotContain("BearerToken", raw);
        Assert.DoesNotContain("hunter2", raw);
        Assert.DoesNotContain("json-secret", raw);
        Assert.Contains("<redacted>", raw);
    }

    [Theory]
    [InlineData("HTTP 404 Not Found", ProviderFailureCategory.NotFound)]
    [InlineData("HTTP 429 Too Many Requests", ProviderFailureCategory.RateLimited)]
    [InlineData("HTTP 403 Forbidden", ProviderFailureCategory.Authentication)]
    [InlineData("Cloudflare challenge", ProviderFailureCategory.Cloudflare)]
    [InlineData("connection refused", ProviderFailureCategory.Network)]
    [InlineData("path mapping is not configured", ProviderFailureCategory.Configuration)]
    public void FailureClassifierSeparatesOperationalCauses(string message, ProviderFailureCategory expected)
    {
        Assert.Equal(expected, ProviderFailureClassifier.Classify(new HttpRequestException(message)));
    }

    [Fact]
    public void FailureClassifierSeparatesTimeoutParserAndUnsupported()
    {
        Assert.Equal(ProviderFailureCategory.Timeout, ProviderFailureClassifier.Classify(new TimeoutException()));
        Assert.Equal(ProviderFailureCategory.Parser, ProviderFailureClassifier.Classify(new JsonException()));
        Assert.Equal(ProviderFailureCategory.Unsupported, ProviderFailureClassifier.Classify(new NotSupportedException()));
    }

    [Fact]
    public async Task BenchmarkAggregatesSuccessAndFailure()
    {
        var success = new FakeProvider("MetaTube");
        var manager = new ProviderManager([success]);
        await manager.ExecuteAsync("MetaTube", "ABW-001", Context(), true, CancellationToken.None);
        success.Error = new HttpRequestException("HTTP 429 Too Many Requests");
        await manager.ExecuteAsync("MetaTube", "ABW-002", Context(), true, CancellationToken.None);

        ProviderBenchmarkSnapshot benchmark = Assert.Single(manager.Dashboard(Context())).Benchmark;
        Assert.Equal(2, benchmark.RequestCount);
        Assert.Equal(1, benchmark.SuccessCount);
        Assert.Equal(1, benchmark.FailureCount);
        Assert.Equal(50, benchmark.SuccessRate);
        Assert.Equal(ProviderFailureCategory.RateLimited, benchmark.LastFailureCategory);
    }

    [Theory]
    [MemberData(nameof(ParserCases))]
    public void JavBusParserRegressionHasRequiredCoverage(string code)
    {
        string html = $"""
            <html><body>
              <h3>{code} Parser Fixture</h3>
              <a class="bigImage" href="/images/{code}.jpg">cover</a>
              <a href="/genre/fixture">Fixture Genre</a>
              <a href="/star/fixture"><img src="/actors/a.jpg"/>Fixture Actor</a>
              <a class="sample-box" href="/samples/{code}-01.jpg">sample</a>
            </body></html>
            """;
        ProviderMetadata result = JavBusParser.Parse(html, "https://example.test/", code);

        Assert.Equal(code, result.Code);
        Assert.Contains("Parser Fixture", result.Title);
        Assert.Contains("Fixture Actor", result.Actors);
        Assert.Contains("Fixture Genre", result.Genres);
        Assert.Contains(result.Images, value => value.Type == "Poster");
        Assert.Contains(result.Images, value => value.Type == "Preview");
        Assert.Contains(result.Images, value => value.Type == "Poster" && value.Url == $"https://example.test/images/{code}.jpg");
        Assert.Contains(result.Images, value => value.Type == "Preview" && value.Url == $"https://example.test/samples/{code}-01.jpg");
        Assert.Contains(result.ActorImages ?? [], value => value.Name == "Fixture Actor" && value.ImageUrl == "https://example.test/actors/a.jpg");
    }

    [Fact]
    public void JavBusParserRejectsNonHttpImageAddresses()
    {
        const string html = """
            <a class="bigImage" href="file:///private/poster.jpg">cover</a>
            <a href="/star/fixture"><img src="file:///private/actor.jpg"/>Fixture Actor</a>
            <a class="sample-box" href="/samples/preview.jpg">sample</a>
            """;
        ProviderMetadata result = JavBusParser.Parse(html, "https://example.test/movie", "IPX-403");

        Assert.DoesNotContain(result.Images, value => value.Type == "Poster");
        Assert.Empty(result.ActorImages ?? []);
        Assert.Contains(result.Images, value => value.Type == "Preview" && value.Url == "https://example.test/samples/preview.jpg");
    }

    [Fact]
    public void JavBusSampleParserHandlesReversedAttributesAndEmptySampleBoxWithoutCapturingCategoryLink()
    {
        const string html = """
            <a class="bigImage" href="https://example.test/cover.jpg">cover</a>
            <a href="/samples/ok.jpg" class="sample-box">sample1</a>
            <a class="sample-box" title="empty"><span>no href</span></a>
            <a href="/genre/wrong-category">Wrong Category</a>
            """;
        ProviderMetadata result = JavBusParser.Parse(html, "https://example.test/IPX-403", "IPX-403");
        var previews = result.Images.Where(i => i.Type == "Preview").Select(i => i.Url).ToArray();
        Assert.Equal(["https://example.test/samples/ok.jpg"], previews);
    }

    [Fact]
    public async Task MetaTubeWithoutCoverFieldsOmitsPosterAndJavBusNotFoundMirrorDoesNotMaskWithTimeout()
    {
        var metatube = new MetaTubeProvider(new InlineFactory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent("""{"data":{"provider":"DMM","id":"m1","number":"IPX-403","title":"Title Without Cover","summary":"Plot"}}""", System.Text.Encoding.UTF8, "application/json")
        })));
        ProviderMetadata? mtMeta = await metatube.GetMetadataAsync(new("DMM", "m1", "IPX-403", "Title Without Cover"), Context(), CancellationToken.None);
        Assert.NotNull(mtMeta);
        Assert.DoesNotContain(mtMeta!.Images, i => i.Type == "Poster");

        var javbus = new JavBusProvider(new InlineFactory((req, _) => {
            if (req.RequestUri!.Host == "slow.mirror.test")
                throw new TaskCanceledException("simulated timeout");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        var jbContext = new MetadataProviderContext(
            SettingsDefaults.Unified.MetaTube with { Enabled = false },
            new JavBusSettingsDto(true, 1, "https://slow.mirror.test/", 1, 0, "", false, false, ["https://fast.mirror.test/"]));
        IReadOnlyList<MetadataSearchResult> results = await javbus.SearchAsync("IPX-403", jbContext, CancellationToken.None);
        Assert.Empty(results);
    }

    private sealed class InlineFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new InlineHandler(handler));
    }

    private sealed class InlineHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    public static IEnumerable<object[]> ParserCases() => Enumerable.Range(1, 50)
        .Select(index => new object[] { $"TST-{index:000}" });

    private static MetadataProviderContext Context() => new(
        SettingsDefaults.Unified.MetaTube with { Enabled = true },
        SettingsDefaults.Unified.JavBus with { Enabled = true });

    private sealed class FakeProvider(string name, string? raw = null) : IMetadataProvider
    {
        public string Name => name;
        public int SearchCalls { get; private set; }
        public Exception? Error { get; set; }

        public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext context, CancellationToken cancellationToken)
        {
            SearchCalls++;
            if (Error is not null) throw Error;
            if (context.ResponseCapture is not null && raw is not null)
                await context.ResponseCapture(Name, "html", raw, cancellationToken);
            return [new(Name, code, code, code)];
        }

        public Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderMetadata?>(new(Name, result.ExternalId, result.Code, $"Title {result.Code}", "Plot", "Director",
                "Studio", null, "Series", 6000, "2026-01-01", "https://example.test", ["Genre"], ["Actor"],
                [new("Poster", "https://example.test/poster.jpg", Name)]));

        public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) => Task.FromResult(metadata.Images);
        public Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderConnectionResult(true, Name, "ok", 1));
    }

    private sealed class DirectSdkProvider : IProviderSdk
    {
        public ProviderDescriptor Descriptor => ProviderCatalog.Get("MetaTube");
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([new("MetaTube", code, code, code)]);
        public Task<ProviderMetadata?> GetDetailAsync(MetadataSearchResult result, MetadataProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderMetadata?>(new("MetaTube", result.ExternalId, result.Code, $"SDK {result.Code}", null, null, null, null, null,
                null, null, null, [], [], []));
        public Task<ProviderConnectionResult> HealthAsync(MetadataProviderContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderConnectionResult(true, "MetaTube", "ok", 0));
    }
}
