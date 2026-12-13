using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release344Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r344-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public Release344Tests()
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
    public async Task JavinizerTestConnectionDistinguishesUninitialized503AndMissingToken401()
    {
        var uninitHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/health")
                return JsonResponse("""{"status":"ok"}""", HttpStatusCode.OK);
            return JsonResponse("""{"error":"authentication is not initialized"}""", HttpStatusCode.ServiceUnavailable);
        });
        var uninitProvider = new JavinizerProvider((_, _) => new HttpClient(uninitHandler, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1:8765/") });
        var context = new MetadataProviderContext(SettingsDefaults.Unified.MetaTube, SettingsDefaults.JavBus)
        {
            Javinizer = new JavinizerSettingsDto(true, "http://127.0.0.1:8765/", "", 10, true, true),
        };
        ProviderConnectionResult uninitRes = await uninitProvider.TestConnectionAsync(context, CancellationToken.None);
        Assert.False(uninitRes.Success);
        Assert.Contains("首次初始化", uninitRes.Message);
        Assert.Equal("Initializing", uninitRes.DiagnosticCode);

        var authHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/health")
                return JsonResponse("""{"status":"ok"}""", HttpStatusCode.OK);
            return JsonResponse("""{"error":"authentication required"}""", HttpStatusCode.Unauthorized);
        });
        var authProvider = new JavinizerProvider((_, _) => new HttpClient(authHandler, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1:8765/") });
        ProviderConnectionResult missingTokRes = await authProvider.TestConnectionAsync(context, CancellationToken.None);
        Assert.False(missingTokRes.Success);
        Assert.Contains("需要 API Token", missingTokRes.Message);
        Assert.Equal("AuthenticationFailed", missingTokRes.DiagnosticCode);
    }

    [Fact]
    public async Task Crawl4AiBatchSkipsPreviouslyAttemptedMoviesAndOrganizationReaderMarksLatestStatus()
    {
        string t1 = "2026-12-07T01:00:00Z";
        string t2 = "2026-12-07T02:00:00Z";
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', $t1, $t1);
                INSERT INTO Movies(Id, Code, Title, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'IPX-901', 'Already NoResult', 0, 'Unmatched', $t1, $t1, $t1),
                      (2, 'IPX-902', 'Previously Failed', 0, 'Unmatched', $t1, $t1, $t1),
                      (3, 'IPX-903', 'Never Enriched', 0, 'Unmatched', $t1, $t1, $t1);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\IPX-901.mp4', 'c:\lib\ipx-901.mp4', 'IPX-901.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $t1, $t1, $t1),
                      (2, 2, 1, 'C:\lib\IPX-902.mp4', 'c:\lib\ipx-902.mp4', 'IPX-902.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $t1, $t1, $t1),
                      (3, 3, 1, 'C:\lib\IPX-903.mp4', 'c:\lib\ipx-903.mp4', 'IPX-903.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $t1, $t1, $t1);
                INSERT INTO Tasks(Id, TaskType, Status, Stage, Provider, Progress, TotalItems, CompletedItems, CreatedAt, UpdatedAt, CompletedAt, CurrentMovieId)
                VALUES(10, 'WebEnrich', 'NoResult', 'NoResult', 'Crawl4AI', 100, 1, 0, $t1, $t1, $t1, 1),
                      (11, 'WebEnrich', 'Completed', 'Completed', 'Crawl4AI', 100, 1, 1, $t1, $t1, $t1, 2),
                      (12, 'WebEnrich', 'Failed', 'Failed', 'Crawl4AI', 0, 1, 0, $t2, $t2, $t2, 2);
                """;
            cmd.Parameters.AddWithValue("$t1", t1);
            cmd.Parameters.AddWithValue("$t2", t2);
            await cmd.ExecuteNonQueryAsync();
        }

        SmartOrganizationReader.Invalidate(Database);
        SmartOrganizationReportDto report = await SmartOrganizationReader.ReadAsync(Database, "metadata", 50, CancellationToken.None, forceRefresh: true);
        SmartOrganizationIssueDto issue1 = Assert.Single(report.Issues, i => i.Category == "metadata" && i.MovieId == 1);
        SmartOrganizationIssueDto issue2 = Assert.Single(report.Issues, i => i.Category == "metadata" && i.MovieId == 2);
        SmartOrganizationIssueDto issue3 = Assert.Single(report.Issues, i => i.Category == "metadata" && i.MovieId == 3);
        Assert.Equal("NoResult", issue1.WebEnrichStatus);
        Assert.Equal(t1, issue1.WebEnrichAttemptedAt);
        // Latest WebEnrich status for Movie 2 is Failed -> NOT marked as attempted.
        Assert.Null(issue2.WebEnrichStatus);
        Assert.Null(issue3.WebEnrichStatus);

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
                Crawl4Ai = new Crawl4AiSettingsDto(true, "c4-test-key", 30, 2, true, ApiKeyUpdateRequested: true),
            }, createMissingMediaStorageRoot: true);
        var mediaStorage = new MediaStoragePathResolver(Database, root);
        var imageSvc = new ImageDownloadService(new StubHttpClientFactory(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var enrichService = new Crawl4AiWebEnrichService(
            Database,
            mediaStorage,
            settingsService,
            new Crawl4AiClient(new Crawl4AiRateLimiter()),
            new MetadataWriteService(Database),
            imageSvc,
            new TaskLogService(Database));

        // 3 movies passed, but Movie 1 is skipped as NoResult -> remaining 2 fits MaxBatchSize=2.
        WebEnrichLaunchResult batchRes = await enrichService.EnqueueAsync([1, 2, 3], CancellationToken.None, skipAttempted: true);
        Assert.Equal(2, batchRes.Count);
        Assert.Equal(1, batchRes.SkippedAttempted);
        Assert.Contains("已查过无新增 1 部", batchRes.Message);

        // Single manual retry on Movie 1 (skipAttempted: false) still succeeds.
        WebEnrichLaunchResult singleRetry = await enrichService.EnqueueAsync([1], CancellationToken.None, skipAttempted: false);
        Assert.Equal(1, singleRetry.Count);
    }

    [Fact]
    public async Task TaskStatusFiltersSeparateWarningFromAttention()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Tasks(Id, TaskType, Status, Stage, TotalItems, CompletedItems, CreatedAt, UpdatedAt)
                VALUES(1, 'Sync', 'CompletedWithErrors', 'CompletedWithErrors', 2, 1, $now, $now),
                      (2, 'Sync', 'CompletedWithWarnings', 'CompletedWithWarnings', 2, 1, $now, $now),
                      (3, 'WebEnrich', 'NoResult', 'NoResult', 1, 0, $now, $now),
                      (4, 'Sync', 'Blocked', 'Blocked', 1, 0, $now, $now),
                      (5, 'Sync', 'Failed', 'Failed', 1, 0, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        TaskPageDto warningPage = await ProductReader.ReadTasksPageAsync(Database, 50, 0, "warning");
        Assert.Equal(2, warningPage.Total);
        Assert.DoesNotContain(warningPage.Items, t => t.Status is "NoResult" or "Blocked");

        TaskPageDto attentionPage = await ProductReader.ReadTasksPageAsync(Database, 50, 0, "attention");
        Assert.Equal(3, attentionPage.Total);
        Assert.Contains(attentionPage.Items, t => t.Status == "NoResult");
        Assert.Contains(attentionPage.Items, t => t.Status == "Blocked");
        Assert.Contains(attentionPage.Items, t => t.Status == "Failed");
    }

    [Fact]
    public void Crawl4AiSearchQueryAndRankingTests()
    {
        var onlyPreview = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Preview" };
        string previewQuery = Crawl4AiWebEnrichService.BuildSearchQuery("259LUXU-714", onlyPreview);
        Assert.StartsWith("259LUXU-714", previewQuery);
        Assert.Contains("サンプル画像", previewQuery);

        var onlyActors = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Actors" };
        string actorsQuery = Crawl4AiWebEnrichService.BuildSearchQuery("AOZ-314", onlyActors);
        Assert.Contains("女優", actorsQuery);

        var multi = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Title", "Studio", "Actors" };
        Assert.Equal("259LUXU-714", Crawl4AiWebEnrichService.BuildSearchQuery("259LUXU-714", multi));

        Crawl4AiSearchRow[] actorRows = Crawl4AiWebEnrichService.RankSearchRows(
        [
            new("https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=aoz314/", "AOZ-314 DMM", "AOZ-314 detail", "dmm.co.jp"),
            new("https://www.javbus.com/AOZ-314", "AOZ-314 JavBus", "AOZ-314 detail", "javbus.com"),
            new("https://www.javlibrary.com/cn/publictopic.php?t=123", "AOZ-314 forum", "AOZ-314Z 出演: 三尾みぐ", "javlibrary.com"),
            new("https://seesaawiki.jp/w/sougouwiki/d/AOZ-314Z", "AOZ-314Z seesaawiki", "AOZ-314Z 出演女優: さつき芽衣", "seesaawiki.jp"),
            new("https://www.avdbs.com/menu/dvd.php?dvd_idx=1", "AOZ-314Z AVDBS", "AOZ-314Z 出演女優：さつき芽衣、小花のん、三尾めぐ", "avdbs.com"),
        ],
        "AOZ-314",
        onlyActors);

        Assert.Equal(5, actorRows.Length);
        Assert.True(
            actorRows[0].Url.Contains("avdbs.com") || actorRows[0].Url.Contains("seesaawiki.jp"),
            $"Expected wiki/avdbs first, got {actorRows[0].Url}");
        int forumIdx = Array.FindIndex(actorRows, r => r.Url.Contains("publictopic"));
        int dmmIdx = Array.FindIndex(actorRows, r => r.Url.Contains("dmm.co.jp"));
        Assert.True(forumIdx < dmmIdx, "Forum fallback must still sit below wikis and above built-in scraper detail pages.");

        Crawl4AiSearchRow[] previewRows = Crawl4AiWebEnrichService.RankSearchRows(
        [
            new("https://lookgirl.tw/cap_e_5_259luxu-714", "cap_e_5 259LUXU-714", "259LUXU-714", "lookgirl.tw"),
            new("https://example.org/movies/259LUXU-714-gallery", "259LUXU-714 gallery", "259LUXU-714 サンプル画像", "example.org"),
        ],
        "259LUXU-714",
        onlyPreview);
        Assert.Equal("https://example.org/movies/259LUXU-714-gallery", previewRows[0].Url);
    }

    [Fact]
    public void Crawl4AiCodesEquivalentAndPreviewFilterTests()
    {
        Assert.True(Crawl4AiWebEnrichService.CodesEquivalent("AOZ-314", "AOZ-314Z"));
        Assert.True(Crawl4AiWebEnrichService.CodesEquivalent("259LUXU-714", "259LUXU-0714"));
        Assert.True(Crawl4AiWebEnrichService.CodesEquivalent("SSIS-101", "SSIS-101-C"));
        Assert.False(Crawl4AiWebEnrichService.CodesEquivalent("AOZ-314", "AOZ-315"));
        Assert.False(Crawl4AiWebEnrichService.CodesEquivalent("AOZ-31", "AOZ-314"));
        Assert.False(Crawl4AiWebEnrichService.CodesEquivalent("SSIS-102", "WRONG-999"));

        Assert.False(Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl("https://site.test/logo.png"));
        Assert.False(Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl("https://site.test/banner/promo.jpg"));
        Assert.False(Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl("https://site.test/avatar/u1.webp"));
        Assert.False(Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl("https://site.test/poster.jpg", posterUrl: "https://site.test/poster.jpg"));
        Assert.True(Crawl4AiWebEnrichService.IsLikelyValidPreviewUrl("https://pics.dmm.test/259luxu714jp-1.jpg", posterUrl: "https://site.test/poster.jpg"));
    }

    [Fact]
    public async Task Crawl4AiSnippetExtractionSavesCreditsAndMultiPageContinuesOnMiss()
    {
        string now = "2026-12-07T03:00:00Z";
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, ReleaseDate, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'AOZ-314', 'AOZ Title', '2024-01-01', 1, 'Matched', $now, $now, $now),
                      (2, 'MIDE-900', 'Dir Only Missing', '2024-01-01', 1, 'Matched', $now, $now, $now),
                      (3, '259LUXU-714', 'Luxu Title', '2024-01-01', 1, 'Matched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\AOZ-314.mp4', 'c:\lib\aoz-314.mp4', 'AOZ-314.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now),
                      (2, 2, 1, 'C:\lib\MIDE-900.mp4', 'c:\lib\mide-900.mp4', 'MIDE-900.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now),
                      (3, 3, 1, 'C:\lib\259LUXU-714.mp4', 'c:\lib\259luxu-714.mp4', '259LUXU-714.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now);
                INSERT INTO Actors(Id, Name, NormalizedName, CreatedAt, UpdatedAt) VALUES(10, 'Existing Actor', 'existing actor', $now, $now);
                INSERT INTO MovieActors(MovieId, ActorId) VALUES(2, 10);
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
                Crawl4Ai = new Crawl4AiSettingsDto(true, "c4-test-key", 30, 5, false, ApiKeyUpdateRequested: true),
                MetadataHealth = new MetadataHealthSettingsDto(["code", "title", "releaseDate", "actors"]),
            }, createMissingMediaStorageRoot: true);

        int searchCalls = 0;
        var extractUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
            {
                searchCalls++;
                if (url.Contains("AOZ-314", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                        <html><body>
                          <a class="result__a" href="https://www.javlibrary.com/cn/publictopic.php?t=99">AOZ-314 演员</a>
                          <div class="result__snippet">AOZ-314Z 出演女優：三尾みぐ</div>
                          <a class="result__a" href="https://www.avdbs.com/menu/dvd.php?dvd_idx=88">AOZ-314Z 作品情報</a>
                          <div class="result__snippet">AOZ-314Z 出演女優：さつき芽衣、小花のん、三尾めぐ | 発売日 2024-01-01</div>
                        </body></html>
                        """)
                    };
                }
                if (url.Contains("259LUXU-714", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                        <html><body>
                          <a class="result__a" href="https://site-miss.example/v/259LUXU-714">259LUXU-714 detail</a>
                          <div class="result__snippet">259LUXU-714 overview</div>
                          <a class="result__a" href="https://site-hit.example/v/259LUXU-714">259LUXU-714 second</a>
                          <div class="result__snippet">259LUXU-714 cast</div>
                        </body></html>
                        """)
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body></body></html>") };
            }
            if (url.Contains("site-miss.example", StringComparison.OrdinalIgnoreCase))
            {
                extractUrls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><head><script type="application/ld+json">
                    {"name":"259LUXU-714","director":"Someone Dir"}
                    </script></head><body>259LUXU-714</body></html>
                    """)
                };
            }
            if (url.Contains("site-hit.example", StringComparison.OrdinalIgnoreCase))
            {
                extractUrls.Add(url);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><head><script type="application/ld+json">
                    {"name":"259LUXU-714","actor":["Test Luxu Actress"]}
                    </script></head><body>259LUXU-714</body></html>
                    """)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var freeClient = new FreeWebEnrichClient((_, _) => new HttpClient(handler, disposeHandler: false));
        var service = new Crawl4AiWebEnrichService(
            Database,
            new MediaStoragePathResolver(Database, root),
            settingsService,
            client: null,
            new MetadataWriteService(Database),
            new ImageDownloadService(new StubHttpClientFactory(handler)),
            new TaskLogService(Database),
            freeClient: freeClient);

        // Case A: AOZ-314 missing only Actors -> snippet hits avdbs directly with 0 page fetch calls.
        WebEnrichLaunchResult launchA = await service.EnqueueAsync([1], CancellationToken.None);
        await service.ProcessSingleTaskAsync(launchA.TaskIds[0], CancellationToken.None);
        Assert.Empty(extractUrls);

        // Case B: MIDE-900 only missing disabled Director -> 0 search or fetch calls, skips immediately.
        int callsBeforeB = searchCalls;
        WebEnrichLaunchResult launchB = await service.EnqueueAsync([2], CancellationToken.None);
        await service.ProcessSingleTaskAsync(launchB.TaskIds[0], CancellationToken.None);
        Assert.Equal(callsBeforeB, searchCalls);

        // Case C: 259LUXU-714 misses Actors on page 1 (only Director) -> continues to page 2 and fills Actors.
        WebEnrichLaunchResult launchC = await service.EnqueueAsync([3], CancellationToken.None);
        await service.ProcessSingleTaskAsync(launchC.TaskIds[0], CancellationToken.None);
        Assert.Equal(2, extractUrls.Count);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var aCmd = conn.CreateCommand();
            aCmd.CommandText = "SELECT a.Name FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=1 ORDER BY a.Name";
            var actorsA = new List<string>();
            await using (var r = await aCmd.ExecuteReaderAsync())
                while (await r.ReadAsync()) actorsA.Add(r.GetString(0));
            Assert.Contains("さつき芽衣", actorsA);
            Assert.Contains("小花のん", actorsA);
            Assert.Contains("三尾めぐ", actorsA);
            Assert.DoesNotContain("三尾みぐ", actorsA);

            await using var cCmd = conn.CreateCommand();
            cCmd.CommandText = "SELECT a.Name FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=3";
            Assert.Equal("Test Luxu Actress", (await cCmd.ExecuteScalarAsync())?.ToString());

            await using var tCmd = conn.CreateCommand();
            tCmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
            tCmd.Parameters.AddWithValue("$id", launchC.TaskIds[0]);
            Assert.Equal("Completed", (await tCmd.ExecuteScalarAsync())?.ToString());

            await using var lCmd = conn.CreateCommand();
            lCmd.CommandText = "SELECT Message FROM TaskLogs WHERE TaskId=$id AND Message LIKE '%待补字段%'";
            lCmd.Parameters.AddWithValue("$id", launchC.TaskIds[0]);
            string? logMsg = (await lCmd.ExecuteScalarAsync())?.ToString();
            Assert.NotNull(logMsg);
            Assert.Contains("演员", logMsg);
            Assert.DoesNotContain("Actors", logMsg);
        }
    }

    [Fact]
    public async Task WebEnrichIgnoresStaleEmptyFieldLockAndStillProtectsNonEmptyLockedFields()
    {
        string now = "2026-12-07T04:00:00Z";
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, Description, ReleaseDate, DurationSeconds, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'LOCK-001', '手动锁定标题', '已有简介', '2024-01-01', 3600, 1, 'Matched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\LOCK-001.mp4', 'c:\lib\lock-001.mp4', 'LOCK-001.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 3600, $now, $now, $now);
                INSERT INTO MovieManualEdits(MovieId, FieldName, UpdatedAt) VALUES(1, 'Actors', $now), (1, 'Title', $now);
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
                MetadataHealth = new MetadataHealthSettingsDto(["title", "actors"]),
            }, createMissingMediaStorageRoot: true);

        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("r18.dev", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Contains("www.avbase.net/works/LOCK-001", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><head><title>远程覆盖标题</title></head><body>
                    LOCK-001
                    <table><tr><th>出演女優</th><td>三上悠亜</td></tr></table>
                    </body></html>
                    """)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var service = new Crawl4AiWebEnrichService(
            Database,
            new MediaStoragePathResolver(Database, root),
            settingsService,
            client: null,
            new MetadataWriteService(Database),
            new ImageDownloadService(new StubHttpClientFactory(handler)),
            new TaskLogService(Database),
            freeClient: new FreeWebEnrichClient((_, _) => new HttpClient(handler, disposeHandler: false)));

        WebEnrichLaunchResult launch = await service.EnqueueAsync([1], CancellationToken.None);
        await service.ProcessSingleTaskAsync(launch.TaskIds[0], CancellationToken.None);

        await using var verify = new SqliteConnection($"Data Source={Database};Mode=ReadOnly");
        await verify.OpenAsync();

        await using var taskCmd = verify.CreateCommand();
        taskCmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
        taskCmd.Parameters.AddWithValue("$id", launch.TaskIds[0]);
        Assert.Equal("Completed", (await taskCmd.ExecuteScalarAsync())?.ToString());

        await using var actorCmd = verify.CreateCommand();
        actorCmd.CommandText = "SELECT a.Name FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=1";
        Assert.Equal("三上悠亜", (await actorCmd.ExecuteScalarAsync())?.ToString());

        await using var staleLockCmd = verify.CreateCommand();
        staleLockCmd.CommandText = "SELECT COUNT(*) FROM MovieManualEdits WHERE MovieId=1 AND FieldName='Actors'";
        Assert.Equal(0L, Convert.ToInt64(await staleLockCmd.ExecuteScalarAsync()));

        await using var titleCmd = verify.CreateCommand();
        titleCmd.CommandText = "SELECT Title FROM Movies WHERE Id=1";
        Assert.Equal("手动锁定标题", (await titleCmd.ExecuteScalarAsync())?.ToString());

        await using var titleLockCmd = verify.CreateCommand();
        titleLockCmd.CommandText = "SELECT COUNT(*) FROM MovieManualEdits WHERE MovieId=1 AND FieldName='Title'";
        Assert.Equal(1L, Convert.ToInt64(await titleLockCmd.ExecuteScalarAsync()));
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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
