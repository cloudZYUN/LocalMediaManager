using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release347SyncSpeedTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r347-speed-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public Release347SyncSpeedTests()
    {
        Directory.CreateDirectory(root);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    [Fact]
    public async Task MetaTubeProvider_DoesNotRetryTimeoutsOrBadRequest_AndCaps503AtOneRetry()
    {
        var baseCtx = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://metatube.local/", 15, false, false, false, true),
            SettingsDefaults.JavBus with { Enabled = false });

        int timeoutCalls = 0;
        var timeoutProvider = new MetaTubeProvider(new StubHttpClientFactory(new AsyncStubHandler(_ =>
        {
            Interlocked.Increment(ref timeoutCalls);
            throw new TaskCanceledException("simulated request timeout");
        })));
        await Assert.ThrowsAsync<ProviderNetworkException>(() =>
            timeoutProvider.GetMetadataAsync(new("FANZA", "id1", "ABC-001", null), baseCtx, CancellationToken.None));
        Assert.Equal(1, timeoutCalls);

        int badRequestCalls = 0;
        var badRequestProvider = new MetaTubeProvider(new StubHttpClientFactory(new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref badRequestCalls);
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        })));
        await Assert.ThrowsAsync<ProviderNetworkException>(() =>
            badRequestProvider.GetMetadataAsync(new("FANZA", "id2", "ABC-002", null), baseCtx, CancellationToken.None));
        Assert.Equal(1, badRequestCalls);

        int unavailableCalls = 0;
        var unavailableProvider = new MetaTubeProvider(new StubHttpClientFactory(new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref unavailableCalls);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        })));
        await Assert.ThrowsAsync<ProviderNetworkException>(() =>
            unavailableProvider.GetMetadataAsync(new("FANZA", "id3", "ABC-003", null), baseCtx, CancellationToken.None));
        Assert.Equal(2, unavailableCalls);
    }

    [Fact]
    public async Task CompositeRegularSync_ContinuesJavBusWhenCompletableFieldsRemainDespiteHealthFields()
    {
        int javBusRequests = 0;
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host == "metatube.local")
            {
                if (req.RequestUri.AbsolutePath == "/v1/movies/search")
                    return JsonResponse("""{"data":[{"provider":"FANZA","id":"f1","number":"SSIS-001","title":"Title 1"}]}""", HttpStatusCode.OK);
                return JsonResponse("""{"data":{"number":"SSIS-001","title":"Title 1","maker":"S1","release_date":"2024-01-01","actors":["A1"],"genres":["G1"],"cover_url":"https://img.example/p.jpg","backdrop_url":"https://img.example/f.jpg"}}""", HttpStatusCode.OK);
            }
            if (req.RequestUri.Host == "javbus.local")
            {
                Interlocked.Increment(ref javBusRequests);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = new StubHttpClientFactory(handler);
        var amane = new AmaneProvider(factory);
        var metaTube = new MetaTubeProvider(factory);
        var javBus = new JavBusProvider(factory);
        var comp = new CompositeMetadataProvider(new ProviderManager([amane, metaTube, javBus]), amane, metaTube, javBus);

        var ctx = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://metatube.local/", 15, false, false, false, true),
            new JavBusSettingsDto(true, 4, "https://javbus.local/", 15, 0, "", true, true))
        {
            EnabledHealthFields = new HashSet<string>(["title", "studio", "actors", "officialTags", "poster", "fanart"], StringComparer.OrdinalIgnoreCase),
        };

        ProviderMetadata? result = await comp.GetMetadataAsync(new("Composite", "SSIS-001", "SSIS-001", null), ctx, CancellationToken.None);
        Assert.NotNull(result);
        Assert.True(javBusRequests > 0, "Missing rating/preview/series must continue to the next enabled source.");
    }

    [Fact]
    public async Task CompositeDeepSync_PreservesCandidatePriorityOrderUnderBoundedConcurrency()
    {
        var handler = new AsyncStubHandler(async req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/v1/movies/search")
            {
                return JsonResponse("""
                {
                  "data": [
                    {"provider":"FANZA","id":"f1","number":"IPX-100","title":"FANZA Title"},
                    {"provider":"MGS","id":"m1","number":"IPX-100","title":"MGS Title"}
                  ]
                }
                """, HttpStatusCode.OK);
            }
            if (p == "/v1/movies/FANZA/f1")
            {
                // Intentionally finish slower than MGS to verify priority order still wins
                await Task.Delay(60);
                return JsonResponse("""{"data":{"number":"IPX-100","title":"FANZA Primary Title","summary":"FANZA Desc"}}""", HttpStatusCode.OK);
            }
            if (p == "/v1/movies/MGS/m1")
            {
                return JsonResponse("""{"data":{"number":"IPX-100","title":"MGS Secondary Title","director":"MGS Director"}}""", HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = new StubHttpClientFactory(handler);
        var amane = new AmaneProvider(factory);
        var metaTube = new MetaTubeProvider(factory);
        var javBus = new JavBusProvider(factory);
        var comp = new CompositeMetadataProvider(new ProviderManager([amane, metaTube, javBus]), amane, metaTube, javBus);

        var ctx = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://metatube.local/", 15, false, false, false, true),
            SettingsDefaults.JavBus with { Enabled = false })
        {
            DeepRetry = true,
            MissingFieldsHint = new HashSet<string>(["Title", "Description", "Director"], StringComparer.OrdinalIgnoreCase),
        };

        ProviderMetadata? merged = await comp.GetMetadataAsync(new("Composite", "IPX-100", "IPX-100", null), ctx, CancellationToken.None);
        Assert.NotNull(merged);
        Assert.Equal("FANZA Primary Title", merged!.Title);
        Assert.Equal("FANZA Desc", merged.Description);
        Assert.Equal("MGS Director", merged.Director);
    }

    [Fact]
    public async Task ImageDownloadService_CircuitsDeadPreviewHostWhileStillFetchingPoster()
    {
        await new SettingsSaveCoordinator(
            Database,
            root,
            Path.Combine(root, "legacy.db"),
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")))
            .SaveAsync(SettingsDefaults.UnifiedForEnvironment(root, Database), createMissingMediaStorageRoot: true);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO Movies(Id, Code, Title, CreatedAt, UpdatedAt) VALUES(21, 'FAST-021', 'Fast 21', '2026-12-08T00:00:00Z', '2026-12-08T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        }

        int previewHttpRequests = 0;
        int posterHttpRequests = 0;
        byte[] jpeg = CreateJpeg();
        var service = new ImageDownloadService(new StubHttpClientFactory(new AsyncStubHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/poster.jpg", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref posterHttpRequests);
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
                ok.Content.Headers.ContentType = new("image/jpeg");
                return Task.FromResult(ok);
            }
            Interlocked.Increment(ref previewHttpRequests);
            throw new TaskCanceledException("simulated slow preview cdn timeout");
        })));

        var images = new List<MetadataImage>();
        for (int i = 1; i <= 14; i++)
            images.Add(new("Preview", $"https://dead-cdn.example/p{i}.jpg", "MetaTube"));
        images.Add(new("Poster", "https://dead-cdn.example/poster.jpg", "MetaTube"));

        ImageDownloadBatchResult result = await service.DownloadBatchAsync(
            new MediaStoragePathResolver(Database, root),
            new MediaStorageMovie(21, "FAST-021", "Fast 21"),
            images,
            timeoutSeconds: 10,
            overwriteExisting: false,
            cancellationToken: CancellationToken.None);

        Assert.Single(result.Images);
        Assert.Equal("Poster", result.Images[0].Type);
        Assert.Equal(1, posterHttpRequests);
        Assert.Equal(14, result.Failures.Count);
        Assert.Contains(result.Failures, f => f.DiagnosticReason == "HostTimeoutCircuitOpen");
        Assert.True(previewHttpRequests < 14, $"Expected circuit breaker to skip later previews, got {previewHttpRequests}");
    }

    [Fact]
    public void AdaptiveMetadataConcurrency_IsolatesSupplementFailuresFromGlobalPressure()
    {
        var concurrency = new AdaptiveMetadataConcurrency(TimeSpan.FromSeconds(20));
        for (int i = 0; i < 6; i++)
        {
            concurrency.ReportFailure(MetadataConcurrencyLane.JavBusSupplement, pressure: true);
            concurrency.ReportFailure(MetadataConcurrencyLane.MetaTubeSupplement, pressure: true);
        }
        Assert.False(concurrency.HasRecentPressure);

        for (int i = 0; i < 4; i++)
            concurrency.ReportFailure(MetadataConcurrencyLane.AmanePolling, pressure: true);
        Assert.False(concurrency.HasRecentPressure);

        concurrency.ReportFailure(MetadataConcurrencyLane.AmanePolling, pressure: true);
        Assert.True(concurrency.HasRecentPressure);
    }

    [Fact]
    public async Task FreeWebEnrichClient_StopsFollowupQueriesWhenAllPublicEnginesAreBlocked()
    {
        int requests = 0;
        var client = new FreeWebEnrichClient(
            (_, _) => new HttpClient(new StubHttpHandler(_ =>
            {
                Interlocked.Increment(ref requests);
                return new HttpResponseMessage((HttpStatusCode)429);
            }), disposeHandler: false),
            (_, _) => Task.CompletedTask);

        Crawl4AiSearchResult res = await client.SearchPublicWebAsync(
            "\"FC2-PPV-1234567\" title",
            "FC2-PPV-1234567",
            new HashSet<string>(["Actors"], StringComparer.OrdinalIgnoreCase),
            network: null,
            logInfoAsync: null,
            cancellationToken: CancellationToken.None);

        Assert.Empty(res.Rows);
        // Only the 3 engines from the first query round should be tried, not 3 rounds x 3 engines = 9
        Assert.Equal(3, requests);
    }

    private static byte[] CreateJpeg()
    {
        using var bitmap = new SKBitmap(24, 24);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.SteelBlue);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
