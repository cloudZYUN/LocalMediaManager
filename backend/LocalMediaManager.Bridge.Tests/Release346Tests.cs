using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release346Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r346-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public Release346Tests()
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
    public async Task RatingNormalizerExternalIdUrlStudioPublisherAndCompositeSyncTests()
    {
        // 1. MetaTube parses 5-point score -> 10-point and passes through 10-point rating
        var metaHandler = new StubHttpHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/v1/movies/FANZA/m5")
                return JsonResponse("""{"data":{"number":"SSIS-101","title":"Meta 5pt","score":4.2,"maker":"S1","label":"S1 NO.1 STYLE","homepage":"https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=ssis101/"}}""", HttpStatusCode.OK);
            if (p == "/v1/movies/JAVLIB/m0")
                return JsonResponse("""{"data":{"number":"SSIS-102","title":"Meta 0pt","score":0,"rating":8.7}}""", HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var metaTube = new MetaTubeProvider(new StubHttpClientFactory(metaHandler));
        var baseCtx = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://127.0.0.1:8080/", 15, false, false, false, true),
            new JavBusSettingsDto(false, 4, "https://javbus.local/", 15, 0, "", true, true));

        ProviderMetadata? m5 = await metaTube.GetMetadataAsync(new("FANZA", "m5", "SSIS-101", null), baseCtx, CancellationToken.None);
        Assert.NotNull(m5);
        Assert.Equal(8.4m, m5!.Rating);
        Assert.Equal("S1", m5.Studio);
        Assert.Equal("S1 NO.1 STYLE", m5.Publisher);
        Assert.True(MetadataProviderCapabilities.Satisfies(m5, new HashSet<string>(["Rating"], StringComparer.OrdinalIgnoreCase)));
        Assert.False(MetadataProviderCapabilities.Satisfies(m5 with { Rating = null }, new HashSet<string>(["Rating"], StringComparer.OrdinalIgnoreCase)));

        ProviderMetadata? m0 = await metaTube.GetMetadataAsync(new("JAVLIB", "m0", "SSIS-102", null), baseCtx, CancellationToken.None);
        Assert.NotNull(m0);
        Assert.Equal(8.7m, m0!.Rating);

        // 2. Amane parses maker/label/seller, scores dict (5pt vs javlibrary 10pt), and tolerates null items in poster_urls/preview_urls
        var amaneHandler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/tasks")
                return JsonResponse("""{"id":77,"type":"scrape","status":"done","payload":{"number":"ABP-777"},"result":{"type":"scrape","metadata_id":77}}""", HttpStatusCode.OK);
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/metadata/77")
            {
                return JsonResponse("""
                {
                  "metadata": {
                    "id": 77,
                    "number": "ABP-777",
                    "title": "Amane Maker Label",
                    "maker": "Prestige",
                    "label": "ABSOLUTELY PERFECT",
                    "scores": {"dmm": "4.4"},
                    "poster_urls": [null, "https://img.example.test/abp-poster.jpg"],
                    "thumb_url": "https://img.example.test/abp-fanart.jpg",
                    "preview_urls": [null]
                  }
                }
                """, HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var amane = new AmaneProvider(new StubHttpClientFactory(amaneHandler));
        var amaneCtx = baseCtx with { Amane = new AmaneSettingsDto(true, "http://amane.local/", "tok") };
        ProviderMetadata? abp = await amane.GetMetadataAsync(Assert.Single(await amane.SearchAsync("ABP-777", amaneCtx, CancellationToken.None)), amaneCtx, CancellationToken.None);
        Assert.NotNull(abp);
        Assert.Equal("Prestige", abp!.Studio);
        Assert.Equal("ABSOLUTELY PERFECT", abp.Publisher);
        Assert.Equal(8.8m, abp.Rating);

        // 3. MetadataWriteService writes {Provider}:url (skipping loopback), Rating, and ProductReader deduplicates Studios
        await new SettingsSaveCoordinator(
            Database, root, Path.Combine(root, "legacy.db"),
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")))
            .SaveAsync(SettingsDefaults.UnifiedForEnvironment(root, Database), createMissingMediaStorageRoot: true);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'Main', 'Standard', '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z');
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt) VALUES(1, 'SSIS-101', 'SSIS-101', 0, 'pending', '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z');
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\SSIS-101.mp4', 'c:\lib\ssis-101.mp4', 'SSIS-101.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z');
                INSERT INTO Tasks(Id, TaskType, Status, Stage, Provider, Progress, TotalItems, CompletedItems, CreatedAt, UpdatedAt)
                VALUES(1, 'Sync', 'Running', 'WritingMetadata', 'MetaTube', 50, 1, 0, '2026-12-07T08:00:00Z', '2026-12-07T08:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var writer = new MetadataWriteService(Database);
        await writer.ApplyAsync(1, new(1, "SSIS-101", "SSIS-101", null, null, 0, null, null),
            m5 with
            {
                Studio = "SameCo",
                Publisher = "SameCo",
                Rating = 8.4m,
                WebUrl = "https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=ssis101/",
            },
            new([], null, []), overwrite: false, CancellationToken.None);

        MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(detail);
        Assert.Equal("https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=ssis101/", detail!.SourceUrl);
        Assert.Equal(8.4, detail.ProviderRating, 2);
        Assert.Single(detail.Studios);

        // Internal loopback WebUrl must NOT be saved as {Provider}:url
        await writer.ApplyAsync(1, new(1, "SSIS-101", "SSIS-101", null, null, 0, null, null),
            m0 with { Provider = "MetaTube", ExternalId = "loop1", WebUrl = "http://127.0.0.1:8080/v1/movies/m0" },
            new([], null, []), overwrite: false, CancellationToken.None);
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM ExternalIds WHERE EntityType='Movie' AND EntityId=1 AND ExternalId LIKE 'http://127.0.0.1%'";
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        // 5. Composite regular sync checks enabled optional health fields (director) and deep sync prefers public WebUrl & fills Rating/Publisher
        var compositeCalls = new List<string>();
        var compHandler = new StubHttpHandler(req =>
        {
            string host = req.RequestUri!.Host;
            string path = req.RequestUri.AbsolutePath;
            compositeCalls.Add($"{host}{path}");
            if (host == "amane.local")
            {
                if (path == "/api/tasks") return JsonResponse("""{"id":55,"type":"scrape","status":"done","payload":{"number":"MIDV-555"},"result":{"type":"scrape","metadata_id":55}}""", HttpStatusCode.OK);
                if (path == "/api/metadata/55")
                {
                    return JsonResponse("""
                    {
                      "metadata": {
                        "id": 55,
                        "number": "MIDV-555",
                        "title": "Amane Core Only",
                        "release_date": "2024-03-01",
                        "studio": "MOODYZ",
                        "actors": ["Actress A"],
                        "genres": ["Tag A"],
                        "poster_url": "https://img.example.test/p.jpg",
                        "thumb_url": "https://img.example.test/f.jpg",
                        "url": "http://127.0.0.1:18086/api/metadata/55"
                      }
                    }
                    """, HttpStatusCode.OK);
                }
            }
            if (host == "metatube.local")
            {
                if (path == "/v1/movies/search")
                    return JsonResponse("""{"data":[{"provider":"FANZA","id":"f555","number":"MIDV-555","title":"Meta Title"}]}""", HttpStatusCode.OK);
                if (path == "/v1/movies/FANZA/f555")
                    return JsonResponse("""{"data":{"number":"MIDV-555","title":"Meta Override","director":"Dir M","label":"MOODYZ DIVA","score":4.3,"homepage":"https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=midv555/"}}""", HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var compFactory = new StubHttpClientFactory(compHandler);
        var amaneP = new AmaneProvider(compFactory);
        var metaP = new MetaTubeProvider(compFactory);
        var busP = new JavBusProvider(compFactory);
        var comp = new CompositeMetadataProvider(new ProviderManager([amaneP, metaP, busP]), amaneP, metaP, busP);

        var regularCtx = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://metatube.local/", 15, false, false, false, true),
            new JavBusSettingsDto(false, 4, "https://javbus.local/", 15, 0, "", true, true))
        {
            Amane = new AmaneSettingsDto(true, "http://amane.local/", "tok"),
            EnabledHealthFields = new HashSet<string>(["title", "director", "studio", "actors", "poster", "fanart"], StringComparer.OrdinalIgnoreCase),
        };

        ProviderMetadata? merged = await comp.GetMetadataAsync(new("Composite", "MIDV-555", "MIDV-555", null), regularCtx, CancellationToken.None);
        Assert.NotNull(merged);
        Assert.Equal("Amane Core Only", merged!.Title);
        Assert.Equal("Dir M", merged.Director);
        Assert.Equal("MOODYZ DIVA", merged.Publisher);
        Assert.Equal(8.6m, merged.Rating);
        Assert.Equal("https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=midv555/", merged.WebUrl);
        Assert.Contains(compositeCalls, c => c.StartsWith("metatube.local"));
    }

    [Fact]
    public async Task FreeTier1OfficialLookupsHeyzo1PondoAndR18DevTests()
    {
        var headProbeCount = 0;
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (req.RequestUri.Host == "www.heyzo.com")
            {
                if (url.EndsWith("/moviepages/1130/index.html", StringComparison.Ordinal))
                {
                    return HtmlResponse("""
                    <html><head><title>HEYZO-1130 野外露出</title></head><body>
                    <h1>HEYZO-1130 野外露出</h1>
                    <table>
                      <tr><th>公開日</th><td>2016-04-02</td></tr>
                      <tr><th>出演</th><td><a href="/act/1">ゆうき</a></td></tr>
                      <tr><th>キーワード</th><td><a>屋外</a></td></tr>
                    </table>
                    </body></html>
                    """);
                }
                if (url.EndsWith("/moviepages/1130/gallery.html", StringComparison.Ordinal))
                    return HtmlResponse("<html><body>no inline thumbs</body></html>");
                if (req.Method == HttpMethod.Head && url.EndsWith("/contents/3000/1130/gallery/001.jpg", StringComparison.Ordinal))
                {
                    headProbeCount++;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (req.Method == HttpMethod.Head && url.EndsWith("/contents/3000/1130/gallery/002.jpg", StringComparison.Ordinal))
                {
                    headProbeCount++;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (req.Method == HttpMethod.Head && url.Contains("/gallery/003.jpg", StringComparison.Ordinal))
                {
                    headProbeCount++;
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }
            if (req.RequestUri.Host == "www.1pondo.tv")
            {
                if (url.EndsWith("/dyn/phpauto/movie_details/movie_id/010124_001.json", StringComparison.Ordinal))
                {
                    return JsonResponse("""
                    {
                      "Title": "1Pondo Title",
                      "Desc": "1Pondo Desc",
                      "Release": "2024-01-01",
                      "Duration": 3660,
                      "Series": "Series 1P",
                      "AvgRating": 4.3,
                      "ActressesJa": ["女優A"],
                      "UCNAME": ["美乳"],
                      "ThumbHigh": "https://www.1pondo.tv/assets/thumb_h.jpg"
                    }
                    """, HttpStatusCode.OK);
                }
                if (url.EndsWith("/dyn/dla/json/movie_gallery/010124_001.json", StringComparison.Ordinal))
                {
                    return JsonResponse("""
                    {
                      "Rows": [
                        {"Img": "010124_001/popu/1.jpg", "Protected": false},
                        {"Img": "010124_001/member/secret.jpg", "Protected": true},
                        {"Img": "010124_001/popu/2.jpg", "Protected": false}
                      ]
                    }
                    """, HttpStatusCode.OK);
                }
            }
            if (req.RequestUri.Host == "r18.dev")
            {
                if (url.Contains("dvd_id=SSNI-888/json", StringComparison.Ordinal))
                    return JsonResponse("""{"content_id":"ssni00888"}""", HttpStatusCode.OK);
                if (url.Contains("combined=ssni00888/json", StringComparison.Ordinal))
                {
                    return JsonResponse("""
                    {
                      "dvd_id": "SSNI-888",
                      "title_ja": "R18 日本語タイトル",
                      "comment_ja": "R18 作品紹介",
                      "release_date": "2020-10-07",
                      "runtime_mins": 120,
                      "maker_name_ja": "S1 NO.1 STYLE",
                      "label_name_ja": "S1",
                      "series_name_ja": "ギリモザ",
                      "review_avg": 4.1,
                      "directors": [{"name_kanji": "嵐山みちる"}],
                      "actresses": [{"name_kanji": "三上悠亜"}],
                      "categories": [{"name_ja": "単体作品"}],
                      "jacket_full_url": "https://pics.dmm.co.jp/mono/movie/adult/ssni888/ssni888pl.jpg",
                      "gallery": [
                        {"image_full": "https://pics.dmm.co.jp/digital/video/ssni00888/ssni00888jp-1.jpg"},
                        {"image_full": "https://pics.dmm.co.jp/digital/video/ssni00888/ssni00888jp-2.jpg"}
                      ]
                    }
                    """, HttpStatusCode.OK);
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new FreeWebEnrichClient((_, _) => new HttpClient(handler, disposeHandler: false), (_, _) => Task.CompletedTask);
        var previewMissing = new HashSet<string>(["Preview", "Title", "Actors", "Genres", "Studio", "Publisher", "Director", "Series", "Description", "Rating"], StringComparer.OrdinalIgnoreCase);

        // 1. HEYZO-1130 HEAD gallery probe + metadata
        FreeDirectLookupHit? heyzoHit = null;
        await client.TryDirectLookupAsync("HEYZO-1130", previewMissing, null, hit => { heyzoHit = hit; return Task.FromResult(false); }, null, CancellationToken.None);
        Assert.NotNull(heyzoHit);
        Assert.Equal("HEYZO", heyzoHit!.Data.Studio);
        Assert.Equal("2016-04-02", heyzoHit.Data.ReleaseDate);
        Assert.Contains("ゆうき", heyzoHit.Data.Actors);
        Assert.Equal(2, heyzoHit.Data.PreviewUrls.Count);
        Assert.Equal("https://www.heyzo.com/contents/3000/1130/gallery/001.jpg", heyzoHit.Data.PreviewUrls[0]);
        Assert.Equal(3, headProbeCount);

        // 2. 1PONDO JSON + gallery filter Protected=true
        FreeDirectLookupHit? pondoHit = null;
        await client.TryDirectLookupAsync("1PONDO-010124_001", previewMissing, null, hit => { pondoHit = hit; return Task.FromResult(false); }, null, CancellationToken.None);
        Assert.NotNull(pondoHit);
        Assert.Equal("一本道", pondoHit!.Data.Studio);
        Assert.Equal(8.6m, pondoHit.Data.Rating);
        Assert.Equal(3660, pondoHit.Data.DurationSecondsOverride);
        Assert.Equal(2, pondoHit.Data.PreviewUrls.Count);
        Assert.DoesNotContain(pondoHit.Data.PreviewUrls, u => u.Contains("secret.jpg"));

        // 3. r18.dev 2-step lookup
        FreeDirectLookupHit? r18Hit = null;
        await client.TryDirectLookupAsync("SSNI-888", previewMissing, null, hit => { r18Hit = hit; return Task.FromResult(false); }, null, CancellationToken.None);
        Assert.NotNull(r18Hit);
        Assert.Equal("R18 日本語タイトル", r18Hit!.Data.Title);
        Assert.Equal("S1 NO.1 STYLE", r18Hit.Data.Studio);
        Assert.Equal("S1", r18Hit.Data.Publisher);
        Assert.Equal("嵐山みちる", r18Hit.Data.Director);
        Assert.Equal(8.2m, r18Hit.Data.Rating);
        Assert.Equal(2, r18Hit.Data.PreviewUrls.Count);
    }

    [Fact]
    public async Task FreeTier2PublicSearchSpamFilterAndNoApiKeyTests()
    {
        // 1. Parsers unwrap DDG /l/?uddg= & Bing /ck/a?u=a1... + RankSearchRows drops sites.google.com
        string uddgTarget = Uri.EscapeDataString("https://www.javdb.example/v/HEYZO-1130");
        string ddgHtml = $"""
            <div class="result">
              <a class="result__a" href="https://sites.google.com/view/site-ak7rw71d">HEYZO-1130 Redirect</a>
              <a class="result__snippet">HEYZO-1130 spam</a>
            </div>
            <div class="result">
              <a class="result__a" href="//duckduckgo.com/l/?uddg={uddgTarget}">HEYZO-1130 サンプル画像</a>
              <a class="result__snippet">HEYZO-1130 official gallery</a>
            </div>
            """;
        var ddgRows = FreeWebEnrichClient.ParseDuckDuckGoHtml(ddgHtml);
        Assert.Equal(2, ddgRows.Count);
        Assert.Equal("https://www.javdb.example/v/HEYZO-1130", ddgRows[1].Url);

        Crawl4AiSearchRow[] cleanRanked = Crawl4AiWebEnrichService.RankSearchRows(ddgRows, "HEYZO-1130", new HashSet<string>(["Preview"], StringComparer.OrdinalIgnoreCase));
        Crawl4AiSearchRow singleClean = Assert.Single(cleanRanked);
        Assert.Equal("https://www.javdb.example/v/HEYZO-1130", singleClean.Url);

        string bingTargetB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://ok-site.example/heyzo-1130")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string bingHtml = $"""
            <li class="b_algo">
              <h2><a href="https://www.bing.com/ck/a?!&&p=abc&u=a1{bingTargetB64}&ntb=1">HEYZO-1130 Bing</a></h2>
              <div class="b_caption"><p>HEYZO-1130 preview</p></div>
            </li>
            """;
        var bingRows = FreeWebEnrichClient.ParseBingHtml(bingHtml);
        Assert.Single(bingRows);
        Assert.Equal("https://ok-site.example/heyzo-1130", bingRows[0].Url);

        // 2. End-to-end free-only enrichment with Crawl4AI DISABLED & NO API key, skipping 403 + 500 + challenge cleanly
        string now = "2026-12-07T09:00:00Z";
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, ReleaseDate, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'CUSTOM-346', 'CUSTOM Title', '2024-01-01', 1, 'Matched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\CUSTOM-346.mp4', 'c:\lib\custom-346.mp4', 'CUSTOM-346.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, CreatedAt, UpdatedAt) VALUES(10, 'Actress X', 'actress x', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId) VALUES(1, 10);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var settingsService = new MetadataProviderSettingsService(Database);
        await new SettingsSaveCoordinator(
            Database, root, Path.Combine(root, "legacy.db"),
            settingsService,
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")))
            .SaveAsync(SettingsDefaults.UnifiedForEnvironment(root, Database) with
            {
                // Intentionally DISABLED with empty ApiKey
                Crawl4Ai = new Crawl4AiSettingsDto(false, "", 30, 5, true, ApiKeyUpdateRequested: true),
                MetadataHealth = new MetadataHealthSettingsDto(["code", "title", "releaseDate", "actors", "preview"]),
            }, createMissingMediaStorageRoot: true);

        byte[] jpeg = CreateJpeg();
        int crawl4AiCalls = 0;
        var freeHandler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (req.RequestUri.Host == "html.duckduckgo.com")
            {
                return HtmlResponse("""
                    <div class="result"><a class="result__a" href="https://sites.google.com/view/spam346">CUSTOM-346 spam</a><a class="result__snippet">CUSTOM-346</a></div>
                    <div class="result"><a class="result__a" href="https://blocked.example/custom-346">CUSTOM-346 403</a><a class="result__snippet">CUSTOM-346</a></div>
                    <div class="result"><a class="result__a" href="https://captcha.example/custom-346">CUSTOM-346 cf</a><a class="result__snippet">CUSTOM-346</a></div>
                    <div class="result"><a class="result__a" href="https://broken.example/custom-346">CUSTOM-346 500</a><a class="result__snippet">CUSTOM-346</a></div>
                    <div class="result"><a class="result__a" href="https://good.example/custom-346">CUSTOM-346 サンプル画像</a><a class="result__snippet">CUSTOM-346</a></div>
                    """);
            }
            if (req.RequestUri.Host == "blocked.example") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (req.RequestUri.Host == "captcha.example") return HtmlResponse("<html><title>Just a moment...</title><script src='/cdn-cgi/challenge-platform/foo'></script></html>");
            if (req.RequestUri.Host == "broken.example") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (req.RequestUri.Host == "good.example" && req.RequestUri.AbsolutePath == "/custom-346")
            {
                return HtmlResponse("""
                    <html><head>
                      <title>CUSTOM-346 Gallery Page</title>
                      <script type="application/ld+json">{"@type":"Movie","name":"CUSTOM-346 Full","aggregateRating":{"ratingValue":4.6,"bestRating":5}}</script>
                    </head><body>
                      <table><tr><th>メーカー</th><td>GoodStudio</td></tr><tr><th>レーベル</th><td>GoodLabel</td></tr></table>
                      <a class="sample-box" href="https://good.example/pics/custom346-1.jpg"></a>
                      <a class="sample-box" href="https://good.example/pics/custom346-2.jpg"></a>
                    </body></html>
                    """);
            }
            if (req.RequestUri.Host == "good.example" && req.RequestUri.AbsolutePath.StartsWith("/pics/", StringComparison.Ordinal))
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
                ok.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                return ok;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var crawlClient = new Crawl4AiClient(
            new Crawl4AiRateLimiter(2, 10),
            (_, _) => new HttpClient(new StubHttpHandler(_ => { crawl4AiCalls++; return new HttpResponseMessage(HttpStatusCode.Unauthorized); }), disposeHandler: false)
            { BaseAddress = new Uri(Crawl4AiClient.DefaultBaseUrl) },
            (_, _) => Task.CompletedTask);
        var freeClient = new FreeWebEnrichClient((_, _) => new HttpClient(freeHandler, disposeHandler: false), (_, _) => Task.CompletedTask);

        var enrich = new Crawl4AiWebEnrichService(
            Database,
            new MediaStoragePathResolver(Database, root),
            settingsService,
            crawlClient,
            new MetadataWriteService(Database),
            new ImageDownloadService(new StubHttpClientFactory(freeHandler)),
            new TaskLogService(Database),
            freeClient: freeClient);

        WebEnrichLaunchResult launched = await enrich.EnqueueAsync([1], CancellationToken.None);
        Assert.Equal(1, launched.Count);
        await enrich.ProcessSingleTaskAsync(launched.TaskIds[0], CancellationToken.None);

        Assert.Equal(0, crawl4AiCalls);
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var tCmd = conn.CreateCommand();
            tCmd.CommandText = "SELECT Status, Provider, ResultSummary FROM Tasks WHERE Id=$id";
            tCmd.Parameters.AddWithValue("$id", launched.TaskIds[0]);
            await using var tr = await tCmd.ExecuteReaderAsync();
            Assert.True(await tr.ReadAsync());
            Assert.Equal("Completed", tr.GetString(0));
            Assert.Equal("WebEnrich", tr.GetString(1));
            Assert.Contains("剧照", tr.GetString(2));

            await using var imgCmd = conn.CreateCommand();
            imgCmd.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId=1 AND ImageType='Preview'";
            Assert.Equal(2L, Convert.ToInt64(await imgCmd.ExecuteScalarAsync()));

            MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
            Assert.NotNull(detail);
            Assert.Equal(9.2, detail!.ProviderRating, 2);
            Assert.Equal(2, detail.Studios.Count);
        }
    }

    [Fact]
    public async Task Tier3Crawl4AiNoDoubleCharge500SkipAndPartialPreviewDownloadTests()
    {
        string now = "2026-12-07T09:30:00Z";
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, ReleaseDate, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'TIER3-777', 'Tier3 Title', '2024-01-01', 1, 'Matched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\TIER3-777.mp4', 'c:\lib\tier3-777.mp4', 'TIER3-777.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, CreatedAt, UpdatedAt) VALUES(10, 'Actress T3', 'actress t3', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId) VALUES(1, 10);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var settingsService = new MetadataProviderSettingsService(Database);
        await new SettingsSaveCoordinator(
            Database, root, Path.Combine(root, "legacy.db"),
            settingsService,
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")))
            .SaveAsync(SettingsDefaults.UnifiedForEnvironment(root, Database) with
            {
                Crawl4Ai = new Crawl4AiSettingsDto(true, "c4-test-key", 30, 5, true, ApiKeyUpdateRequested: true),
                MetadataHealth = new MetadataHealthSettingsDto(["code", "title", "releaseDate", "actors", "preview"]),
            }, createMissingMediaStorageRoot: true);

        byte[] jpeg = CreateJpeg();
        var scrapeUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><body>
                      <a class="result__a" href="https://err1.example/tier3-777">TIER3-777 p1</a>
                      <div class="result__snippet">TIER3-777 サンプル画像</div>
                      <a class="result__a" href="https://err2.example/tier3-777">TIER3-777 p2</a>
                      <div class="result__snippet">TIER3-777 サンプル画像</div>
                      <a class="result__a" href="https://empty-scrape.example/tier3-777">TIER3-777 p3</a>
                      <div class="result__snippet">TIER3-777 サンプル画像</div>
                      <a class="result__a" href="https://winner.example/tier3-777">TIER3-777 p4</a>
                      <div class="result__snippet">TIER3-777</div>
                    </body></html>
                    """)
                };
            }
            if (url.Contains("err1.example") || url.Contains("err2.example"))
            {
                scrapeUrls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            if (url.Contains("empty-scrape.example"))
            {
                scrapeUrls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body><div>TIER3-777 no samples here</div></body></html>")
                };
            }
            if (url.Contains("winner.example"))
            {
                scrapeUrls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><body>
                      <p>TIER3-777</p>
                      <a class='sample-box' href='https://img.tier3.test/tier3-777_1.jpg'></a>
                      <a class='sample-box' href='https://img.tier3.test/tier3-777_bad.jpg'></a>
                      <a class='sample-box' href='https://img.tier3.test/tier3-777_2.jpg'></a>
                    </body></html>
                    """)
                };
            }
            if (req.RequestUri.Host == "img.tier3.test")
            {
                if (req.RequestUri.AbsolutePath.EndsWith("_bad.jpg", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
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

        // 1. 500 on p1 & p2 skipped without consuming budget so p4 winner still ran
        Assert.Equal(4, scrapeUrls.Count);
        // 2. Partial download survived 1 failed 404 image and saved the 2 valid previews
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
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

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage HtmlResponse(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
