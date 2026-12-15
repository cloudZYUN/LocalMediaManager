using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release345Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r345-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public Release345Tests()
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
    public async Task AmaneProviderIgnoresNullNumericFieldsWithoutThrowing()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/tasks")
                return JsonResponse("""{"id":901,"type":"scrape","status":"done","payload":{"number":"FC2-PPV-1174749"},"result":{"type":"scrape","metadata_id":188}}""", HttpStatusCode.OK);
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/metadata/188")
            {
                return JsonResponse("""
                {
                  "metadata": {
                    "id": 188,
                    "number": "FC2-PPV-1174749",
                    "title": "FC2 Null Numeric Sample",
                    "runtime": null,
                    "score": null,
                    "rating": null,
                    "actors": ["Actress NullNum"],
                    "actor_ids": {"Actress NullNum": null},
                    "studio": "Sample Seller",
                    "poster_url": "https://img.example.test/fc2-cover.jpg",
                    "raw": {
                      "freejavbt": {"number": "FC2-PPV-1174749"}
                    }
                  }
                }
                """, HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var amane = new AmaneProvider(new StubHttpClientFactory(handler));
        var ctx = new MetadataProviderContext(SettingsDefaults.Unified.MetaTube, SettingsDefaults.JavBus)
        {
            Amane = new AmaneSettingsDto(true, "http://127.0.0.1:18086/", "tok-1"),
        };
        IReadOnlyList<MetadataSearchResult> matches = await amane.SearchAsync("FC2-PPV-1174749", ctx, CancellationToken.None);
        MetadataSearchResult first = Assert.Single(matches);
        ProviderMetadata? detail = await amane.GetMetadataAsync(first, ctx, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("FC2-PPV-1174749", detail!.Code);
        Assert.Null(detail.DurationSeconds);
        Assert.Null(detail.Rating);
        Assert.Contains("Actress NullNum", detail.Actors);
        Assert.Equal("Sample Seller", detail.Studio);
    }

    [Fact]
    public async Task ImageDownloadFixesMirrorRefererMgstageAndCrossSite403Retry()
    {
        var context = new MetadataProviderContext(SettingsDefaults.Unified.MetaTube,
            new JavBusSettingsDto(true, 4, "https://www.javbus.com/", 30, 0, "existmag=all", true, true,
                MirrorUrls: ["https://www.dmmbus.casa/"]))
        {
            MetaTube = SettingsDefaults.Unified.MetaTube with { Enabled = true },
        };

        ImageDownloadOptions javBusOpts = ImageDownloadService.OptionsForSource(context, "JavBus");
        Assert.Equal(new Uri("https://www.dmmbus.casa/"), ImageDownloadService.RefererFor(new Uri("https://www.dmmbus.casa/pics/cover/abc.jpg"), javBusOpts));
        Assert.Equal(new Uri("https://www.javbus.com/"), ImageDownloadService.RefererFor(new Uri("https://images.javbus.com/cover/abc.jpg"), javBusOpts));
        Assert.Equal(new Uri("https://www.mgstage.com/"), ImageDownloadService.RefererFor(new Uri("https://image.mgstage.com/images/259luxu/1752/cap_e_1.jpg"), javBusOpts));

        ImageDownloadOptions metaTubeOpts = ImageDownloadService.OptionsForSource(context, "MetaTube");
        Assert.True(metaTubeOpts.UseKnownSourceReferer);
        Assert.Equal(new Uri("https://www.javbus.com/"), ImageDownloadService.RefererFor(new Uri("https://www.javbus.com/pics/cover/c2237.jpg"), metaTubeOpts));

        // Cross-site Referer triggering 403 must retry once without Referer or Cookie.
        byte[] jpegBytes = CreateJpeg();
        var seenHeaders = new List<(string? Referer, string? Cookie, string? UserAgent)>();
        var handler = new StubHttpHandler(req =>
        {
            string? referer = req.Headers.Referrer?.ToString();
            string? cookie = req.Headers.TryGetValues("Cookie", out IEnumerable<string>? cookies) ? string.Join(";", cookies) : null;
            string? ua = req.Headers.UserAgent.ToString();
            seenHeaders.Add((referer, cookie, ua));
            if (!string.IsNullOrEmpty(referer))
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpegBytes) };
            ok.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/webp");
            return ok;
        });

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
            cmd.CommandText = """
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'SONE-345', 'Test Referer Retry', 1, 'Matched', '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var downloader = new ImageDownloadService(new StubHttpClientFactory(handler));
        ImageDownloadBatchResult res = await downloader.DownloadBatchAsync(
            new MediaStoragePathResolver(Database, root),
            new MediaStorageMovie(1, "SONE-345", "Test Referer Retry"),
            [new MetadataImage("Fanart", "https://cdn-other.example/img/fanart.jpg", "JavBus")],
            timeoutSeconds: 15,
            overwriteExisting: true,
            cancellationToken: CancellationToken.None,
            options: javBusOpts);

        Assert.True(res.Failures.Count == 0, string.Join(" | ", res.Failures.Select(f => $"{f.Url} [{f.DiagnosticReason}] {f.Error.Message}")));
        Assert.Single(res.Images);
        Assert.Equal(2, seenHeaders.Count);
        Assert.Equal("https://www.javbus.com/", seenHeaders[0].Referer);
        Assert.Contains("Chrome/", seenHeaders[0].UserAgent);
        Assert.Null(seenHeaders[1].Referer);
        Assert.Null(seenHeaders[1].Cookie);

        // CDN image/* mismatch is accepted only when allowCdnImageMimeMismatch=true, never for text/html.
        string webpPath = Path.Combine(root, "cdn-sample.bin");
        await File.WriteAllBytesAsync(webpPath, CreateWebp());
        Assert.False((await ImageFileValidator.ValidateAsync(webpPath, "image/jpeg", CancellationToken.None)).Valid);
        ImageValidationResult cdnValid = await ImageFileValidator.ValidateAsync(webpPath, "image/jpeg", CancellationToken.None, allowCdnImageMimeMismatch: true);
        Assert.True(cdnValid.Valid);
        Assert.Equal("image/webp", cdnValid.ContentType);
        Assert.False((await ImageFileValidator.ValidateAsync(webpPath, "text/html", CancellationToken.None, allowCdnImageMimeMismatch: true)).Valid);
    }

    [Fact]
    public async Task CompositeMetadataProviderRegularSyncChecksPreviewAndDeepSyncAggregatesAllSourcesWithoutOverwriting()
    {
        var calls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            calls.Add($"{req.Method} {req.RequestUri.Host}{path}{req.RequestUri.Query}");
            if (req.RequestUri.Host == "amane.local")
            {
                if (req.Method == HttpMethod.Post && path == "/api/tasks")
                    return JsonResponse("""{"id":10,"type":"scrape","status":"done","payload":{"number":"STARS-638"},"result":{"type":"scrape","metadata_id":20}}""", HttpStatusCode.OK);
                if (path == "/api/metadata/20")
                {
                    return JsonResponse("""
                    {
                      "metadata": {
                        "id": 20,
                        "number": "STARS-638",
                        "title": "Amane Primary Title",
                        "release_date": "2024-02-01",
                        "studio": "SOD Create",
                        "actors": ["Amane Actress"],
                        "genres": ["Drama"],
                        "poster_url": "https://img.example.test/poster.jpg",
                        "thumb_url": "https://img.example.test/fanart.jpg",
                        "raw": {"dmm":{"number":"STARS-638"}}
                      }
                    }
                    """, HttpStatusCode.OK);
                }
            }
            if (req.RequestUri.Host == "metatube.local")
            {
                if (path == "/v1/movies/search")
                {
                    return JsonResponse("""
                    {
                      "data": [
                        {"provider":"FANZA","id":"fanza1","number":"STARS-638","title":"MetaTube Fanza Title"},
                        {"provider":"MGS","id":"mgs1","number":"STARS-638","title":"MetaTube Mgs Title"}
                      ]
                    }
                    """, HttpStatusCode.OK);
                }
                if (path == "/v1/movies/FANZA/fanza1")
                    return JsonResponse("""{"data":{"number":"STARS-638","title":"MetaTube Fanza Title","summary":"Fanza Desc","maker":"MetaMaker"}}""", HttpStatusCode.OK);
                if (path == "/v1/movies/MGS/mgs1")
                    return JsonResponse("""{"data":{"number":"STARS-638","title":"MetaTube Mgs Title","director":"Mgs Dir"}}""", HttpStatusCode.OK);
            }
            if (req.RequestUri.Host == "javbus.local")
            {
                return JsonResponse("", HttpStatusCode.OK); // minimal valid handled below via HTML
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Provide HTML for javbus.local separately
        var multiHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host == "javbus.local")
            {
                calls.Add($"GET javbus.local{req.RequestUri.AbsolutePath}");
                string html = """
                    <html><body>
                    <h3>STARS-638 JavBus Title</h3>
                    <div class="info">
                      <p><span class="header">識別碼:</span> STARS-638</p>
                      <p><span class="header">系列:</span> JavBus Series</p>
                    </div>
                    <a class="bigImage" href="https://javbus.local/pics/cover/stars638.jpg"></a>
                    <a class="sample-box" href="https://javbus.local/pics/sample/stars638_1.jpg"></a>
                    </body></html>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };
            }
            return handler.RespondSync(req);
        });

        var factory = new StubHttpClientFactory(multiHandler);
        var amane = new AmaneProvider(factory);
        var metaTube = new MetaTubeProvider(factory);
        var javBus = new JavBusProvider(factory);
        var manager = new ProviderManager([amane, metaTube, javBus]);
        var composite = new CompositeMetadataProvider(manager, amane, metaTube, javBus);

        var logs = new List<string>();
        var deepContext = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://metatube.local/", 30, false, false, false, true),
            new JavBusSettingsDto(true, 4, "https://javbus.local/", 30, 0, "", true, true))
        {
            Amane = new AmaneSettingsDto(true, "http://amane.local/", "tok"),
            DeepRetry = true,
            EnabledHealthFields = new HashSet<string>(["title", "description", "director", "series", "studio", "actors", "genres", "poster", "fanart", "preview"], StringComparer.OrdinalIgnoreCase),
            MissingFieldsHint = new HashSet<string>(["Description", "Director", "Series", "Preview"], StringComparer.OrdinalIgnoreCase),
            ProviderLog = (src, msg, _) => { logs.Add($"{src}:{msg}"); return Task.CompletedTask; },
        };

        ProviderMetadata? merged = await composite.GetMetadataAsync(new("Composite", "STARS-638", "STARS-638", null), deepContext, CancellationToken.None);
        Assert.NotNull(merged);
        // Existing Amane Title was preserved, NOT overwritten by MetaTube/JavBus
        Assert.Equal("Amane Primary Title", merged!.Title);
        // Missing Description came from MetaTube/FANZA, Director came from MetaTube/MGS, Series & Preview came from JavBus!
        Assert.Equal("Fanza Desc", merged.Description);
        Assert.Equal("Mgs Dir", merged.Director);
        Assert.Equal("JavBus Series", merged.Series);
        Assert.Contains(merged.Images, i => i.Type == "Preview" && i.Url.Contains("stars638_1.jpg"));
        Assert.Contains(logs, l => l.Contains("深度同步汇总"));

        // Regular sync with preview in EnabledHealthFields must NOT stop at Amane when Amane lacks Preview!
        calls.Clear();
        MetadataProviderContext regularContext = deepContext with { DeepRetry = false, MissingFieldsHint = null };
        ProviderMetadata? regularMerged = await composite.GetMetadataAsync(new("Composite", "STARS-638", "STARS-638", null), regularContext, CancellationToken.None);
        Assert.NotNull(regularMerged);
        Assert.Contains(regularMerged!.Images, i => i.Type == "Preview");
    }

    [Fact]
    public async Task Crawl4AiResilienceScrapeMediaRankingAndReadableSummaryTests()
    {
        // 1. Single-language search queries & tube-site/wiki demotion for Preview-only
        var onlyPreview = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Preview" };
        string previewQuery = Crawl4AiWebEnrichService.BuildSearchQuery("STARS-638", onlyPreview);
        Assert.Equal("STARS-638 サンプル画像", previewQuery);
        Assert.DoesNotContain("剧照", previewQuery);

        var posterFanart = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Poster", "Fanart" };
        string coverQuery = Crawl4AiWebEnrichService.BuildSearchQuery("FC2-PPV-1174749", posterFanart);
        Assert.Equal("FC2-PPV-1174749 ジャケット", coverQuery);
        Assert.DoesNotContain("封面", coverQuery);

        Crawl4AiSearchRow[] previewRanked = Crawl4AiWebEnrichService.RankSearchRows(
        [
            new("https://av-wiki.net/stars-638/", "STARS-638 出演女優", "STARS-638 女優", "av-wiki.net"),
            new("https://njav.tv/ja/v/stars-638", "STARS-638 Watch", "STARS-638", "njav.tv"),
            new("https://www.javbus.com/STARS-638", "STARS-638 サンプル画像", "STARS-638", "javbus.com"),
        ],
        "STARS-638",
        onlyPreview);
        Assert.Equal("https://www.javbus.com/STARS-638", previewRanked[0].Url);

        // 2. FC2 & numeric-prefix tolerance
        Assert.True(Crawl4AiWebEnrichService.CodesEquivalent("FC2-PPV-1174749", "1174749"));
        Assert.True(Crawl4AiWebEnrichService.CodesEquivalent("259LUXU-523", "LUXU-523"));
        Assert.False(Crawl4AiWebEnrichService.CodesEquivalent("259LUXU-523", "300LUXU-523"));

        Crawl4AiSearchRow[] fc2Rows = Crawl4AiWebEnrichService.RankSearchRows(
        [
            new("https://fc2ppvdb.com/articles/1174749", "FC2PPV 1174749 Seller", "FC2-PPV-1174749", "fc2ppvdb.com"),
            new("https://www.tnaflix.com/asian/FC2-PPV-1174749", "FC2-PPV-1174749 Free", "FC2-PPV-1174749", "tnaflix.com"),
        ],
        "FC2-PPV-1174749",
        new HashSet<string>(["Studio", "Actors", "Poster"], StringComparer.OrdinalIgnoreCase));
        Assert.Equal("https://fc2ppvdb.com/articles/1174749", fc2Rows[0].Url);

        // 3. 429 multi-retry + 502 skip to page 2 + /tools/scrape gallery extraction + readable Chinese summary
        string now = "2026-12-07T08:00:00Z";
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, ReleaseDate, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'STARS-638', 'Stars Title', '2024-01-01', 1, 'Matched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\STARS-638.mp4', 'c:\lib\stars-638.mp4', 'STARS-638.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, CreatedAt, UpdatedAt) VALUES(10, 'Star Actress', 'star actress', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId) VALUES(1, 10);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var settingsService = new MetadataProviderSettingsService(Database);
        await new SettingsSaveCoordinator(
            Database,
            root,
            Path.Combine(root, "legacy.db"),
            settingsService,
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")))
            .SaveAsync(SettingsDefaults.UnifiedForEnvironment(root, Database) with
            {
                Crawl4Ai = new Crawl4AiSettingsDto(true, "c4-test-key", 30, 5, true, ApiKeyUpdateRequested: true),
                MetadataHealth = new MetadataHealthSettingsDto(["code", "title", "releaseDate", "actors", "preview"]),
            }, createMissingMediaStorageRoot: true);

        int searchCalls = 0;
        var scrapeCalls = new List<string>();
        byte[] jpeg = CreateJpeg();
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
            {
                searchCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><body>
                      <a class="result__a" href="https://bad-502.example/stars-638">STARS-638 サンプル画像</a>
                      <div class="result__snippet">STARS-638</div>
                      <a class="result__a" href="https://good-gallery.example/stars-638">STARS-638 サンプル画像</a>
                      <div class="result__snippet">STARS-638 gallery</div>
                    </body></html>
                    """)
                };
            }
            if (url.Contains("bad-502.example", StringComparison.OrdinalIgnoreCase))
            {
                scrapeCalls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            if (url.Contains("good-gallery.example", StringComparison.OrdinalIgnoreCase))
            {
                scrapeCalls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><body>
                      <p>STARS-638</p>
                      <a class="sample-box" href="https://img.example.test/stars638-jp-1.jpg"></a>
                      <img src="https://img.example.test/logo.png" />
                      <a class="sample-box" href="https://img.example.test/stars638-jp-2.jpg"></a>
                    </body></html>
                    """)
                };
            }
            if (req.RequestUri.Host == "img.example.test")
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
                ok.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                return ok;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var freeClient = new FreeWebEnrichClient((_, _) => new HttpClient(handler, disposeHandler: false));
        var enrich = new Crawl4AiWebEnrichService(
            Database,
            new MediaStoragePathResolver(Database, root),
            settingsService,
            client: null,
            new MetadataWriteService(Database),
            new ImageDownloadService(new StubHttpClientFactory(handler)),
            new TaskLogService(Database),
            freeClient: freeClient);

        WebEnrichLaunchResult launched = await enrich.EnqueueAsync([1], CancellationToken.None);
        await enrich.ProcessSingleTaskAsync(launched.TaskIds[0], CancellationToken.None);

        Assert.True(searchCalls >= 1);
        Assert.Equal(2, scrapeCalls.Count);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Status, ResultSummary, ResultJson FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", launched.TaskIds[0]);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Completed", reader.GetString(0));
            string summary = reader.GetString(1);
            string json = reader.GetString(2);
            Assert.DoesNotContain("{", summary);
            Assert.Contains("剧照", summary);
            Assert.Contains("\"Provider\":\"WebEnrich\"", json);

            await using var imgCmd = conn.CreateCommand();
            imgCmd.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId=1 AND ImageType='Preview'";
            Assert.Equal(2L, Convert.ToInt64(await imgCmd.ExecuteScalarAsync()));
        }
    }

    private static byte[] CreateJpeg()
    {
        using var bitmap = new SKBitmap(24, 24);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.SteelBlue);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static byte[] CreateWebp()
    {
        using var bitmap = new SKBitmap(24, 24);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.Coral);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Webp, 90);
        return data.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpResponseMessage RespondSync(HttpRequestMessage request) => respond(request);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
