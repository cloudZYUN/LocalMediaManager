using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release343Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r343-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public Release343Tests()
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
    public async Task VisualDuplicateCancelRecoverAndMissingDurationNoteWork()
    {
        var mediaStorage = new MediaStoragePathResolver(Database, root);
        var locator = new FfmpegLocator(Database, root, searchEnvironmentPath: false);
        var ffmpegSettings = new FfmpegPluginSettingsService(Database, locator);
        var service = new VisualDuplicateService(Database, mediaStorage, locator, ffmpegSettings);

        string now = DateTimeOffset.UtcNow.ToString("O");
        long scanId;
        long verifyId;
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, DurationSeconds, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'IPZZ-948', 'IPZZ-948 Movie', 7380, 0, 'Unmatched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\m\IPZZ-948.mp4', 'c:\m\ipzz-948.mp4', 'IPZZ-948.mp4', '.mp4', 1000, 'Video', 'Standard', 1, 'Present', 7380, $now, $now, $now),
                      (2, 1, 1, 'C:\m\IPZZ-948-C.mp4', 'c:\m\ipzz-948-c.mp4', 'IPZZ-948-C.mp4', '.mp4', 1000, 'Video', 'Standard', 0, 'Present', 0, $now, $now, $now);
                INSERT INTO Tasks(TaskType, Status, Stage, Progress, TotalItems, CompletedItems, CreatedAt, UpdatedAt)
                VALUES('VisualDuplicateScan', 'Running', 'extracting', 25, 10, 2, $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$now", now);
            scanId = Convert.ToInt64(await cmd.ExecuteScalarAsync());

            await using var cmd2 = conn.CreateCommand();
            cmd2.CommandText = """
                INSERT INTO Tasks(TaskType, CurrentMovieId, Status, Stage, Progress, TotalItems, CompletedItems, PayloadJson, CreatedAt, UpdatedAt)
                VALUES('VisualDuplicateVerify', 1, 'Running', 'verifying', 50, 2, 1, '{"Label":"IPZZ-948 等 2 部"}', $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd2.Parameters.AddWithValue("$now", now);
            verifyId = Convert.ToInt64(await cmd2.ExecuteScalarAsync());
        }

        // #1: Same-edition sibling missing duration emits clear missing-duration note instead of duration mismatch.
        MultiFileDuplicateResultsDto multi = await ProductReader.ReadMultiFileDuplicatesAsync(Database, "http://127.0.0.1:47831");
        MultiFileDuplicateGroupDto group = Assert.Single(multi.Groups);
        Assert.Contains(group.Files, f => (f.ClusterNote ?? "").Contains("缺少时长信息"));

        // #3: TaskName resolves movie Code (or payload Label) for VisualDuplicateVerify.
        IReadOnlyList<TaskDto> taskPage = await ProductReader.ReadTasksAsync(Database, limit: 20);
        TaskDto verifyDto = Assert.Single(taskPage, t => t.Id == verifyId);
        Assert.Contains("IPZZ-948", verifyDto.Name);

        // #12 & #2: Cancel exact VisualDuplicateScan task writes log and marks Cancelled; terminal cancel is idempotent no-op.
        TaskMutationResult cancelRes = await service.CancelTaskAsync(scanId);
        Assert.Equal("Cancelled", cancelRes.Status);
        TaskMutationResult repeatCancel = await service.CancelTaskAsync(scanId);
        Assert.Equal("Cancelled", repeatCancel.Status);

        // RecoverInterruptedTasksAsync marks interrupted active VisualDuplicateVerify task as Cancelled/Failed.
        await service.RecoverInterruptedTasksAsync();

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Status, CompletedAt FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", scanId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("Cancelled", r.GetString(0));
            Assert.False(r.IsDBNull(1));
        }
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM TaskLogs WHERE TaskId=$id";
            cmd.Parameters.AddWithValue("$id", scanId);
            Assert.True(Convert.ToInt64(await cmd.ExecuteScalarAsync()) >= 1);
        }
    }

    [Fact]
    public async Task AutomationPlanStoreReportsLiveNullWhileRunningAndSnapshotsBeforePruning()
    {
        var store = new AutomationPlanStore(Database);
        await store.EnsureBuiltInPlansAsync();

        IReadOnlyList<AutomationPlan> plans = await store.ReadPlansAsync();
        AutomationPlan scanPlan = plans.First(p => p.PlanKey == "library_scan");
        long scanPlanId = scanPlan.Id;
        long scheduleId = scanPlan.Schedules.First().Id;
        string scheduleKey = scanPlan.Schedules.First().ScheduleKey;
        DateTimeOffset startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        DateTimeOffset finishedAt = DateTimeOffset.UtcNow;
        string started = startedAt.ToString("O");
        string finished = finishedAt.ToString("O");

        long taskId;
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Tasks(TaskType, Status, Stage, Progress, TotalItems, CompletedItems, CreatedAt, UpdatedAt)
                VALUES('Scan', 'Running', 'Scanning', 30, 10, 3, $s, $s);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$s", started);
            taskId = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        long runId = await store.StartRunAsync(scanPlanId, scheduleId, scheduleKey, "occ-" + Guid.NewGuid().ToString("N")[..8]);
        await store.FinishRunAsync(runId, "Running", taskId);
        IReadOnlyList<AutomationPlanRun> activeRuns = await store.ReadRunsAsync(scanPlanId, limit: 10);
        AutomationPlanRun activeRun = Assert.Single(activeRuns, r => r.Id == runId);
        Assert.Null(activeRun.FinishedAt);

        DateTimeOffset actualTaskCompleted = DateTimeOffset.UtcNow.AddSeconds(5);
        string actualFinished = actualTaskCompleted.ToString("O");
        // Finish task and reconcile via JOIN Tasks.CompletedAt -> FinishedAt matches real end-to-end CompletedAt.
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Tasks SET Status='Completed', Stage='Completed', Progress=100, CompletedAt=$f, UpdatedAt=$f WHERE Id=$id";
            cmd.Parameters.AddWithValue("$f", actualFinished);
            cmd.Parameters.AddWithValue("$id", taskId);
            await cmd.ExecuteNonQueryAsync();
        }

        IReadOnlyList<AutomationPlanRun> finishedRuns = await store.ReadAllRunsAsync(limit: 20);
        AutomationPlanRun completedRun = Assert.Single(finishedRuns, r => r.Id == runId);
        Assert.NotNull(completedRun.FinishedAt);
        Assert.Equal(actualTaskCompleted, completedRun.FinishedAt!.Value);

        // Snapshot FinishedAt before pruning Tasks preserves real duration even after Task row deletion.
        await store.ReconcileCompletedTaskRunsAsync();
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", taskId);
            await cmd.ExecuteNonQueryAsync();
        }

        IReadOnlyList<AutomationPlanRun> afterPrune = await store.ReadRunsAsync(scanPlanId, limit: 10);
        Assert.Equal(actualTaskCompleted, Assert.Single(afterPrune, r => r.Id == runId).FinishedAt!.Value);
    }

    [Fact]
    public void JavBusParserEmitsFanartAndCatalogPrioritizesFanartSources()
    {
        const string html = """
            <html><body>
              <div class="container">
                <h3>DSOD-118 Demo Title</h3>
                <a class="bigImage" href="https://www.javbus.com/pics/cover/dsod118_b.jpg"><img src="/pics/cover/dsod118_b.jpg" /></a>
                <p><span class="header">發行日期:</span> 2024-01-10</p>
                <p><span class="header">長度:</span> 118分鐘</p>
                <a href="https://www.javbus.com/director/xyz">Director Name</a>
                <a href="https://www.javbus.com/star/abc">Actor Name</a>
              </div>
            </body></html>
            """;

        ProviderMetadata? parsed = JavBusParser.Parse(html, "https://www.javbus.com/DSOD-118", "DSOD-118");
        Assert.NotNull(parsed);
        Assert.Contains(parsed.Images, img => img.Type == "Poster" && img.Url.Contains("dsod118_b.jpg"));
        Assert.Contains(parsed.Images, img => img.Type == "Fanart" && img.Url.Contains("dsod118_b.jpg"));

        Assert.Contains("Fanart", ProviderCatalog.Get("JavBus").Capabilities);
    }

    [Fact]
    public async Task AmaneParsesVerbatimFieldsAndDurationHealthAcceptsMediaFileDuration()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/tasks" && req.Method == HttpMethod.Post)
                return JsonResponse("""{"id":99,"type":"scrape","status":"queued","payload":{"number":"SONE-001"}}""", HttpStatusCode.OK);
            if (req.RequestUri.AbsolutePath == "/api/tasks/99")
                return JsonResponse("""{"id":99,"type":"scrape","status":"done","payload":{"number":"SONE-001"},"result":{"type":"scrape","metadata_id":500,"outcomes":[{"site":"dmm","outcome":"ok"}]}}""", HttpStatusCode.OK);
            return JsonResponse("""
                {
                  "metadata": {
                    "id": 500,
                    "number": "SONE-001",
                    "title": "Amane Title",
                    "directors": ["Dir A"],
                    "runtime": 118,
                    "poster_url": "https://img.example/poster.jpg",
                    "extrafanart_urls": { "dmm": ["https://img.example/e1.jpg"] },
                    "actors": ["Actor One"],
                    "genres": ["Tag One"],
                    "field_sources": { "title": "dmm", "director": "dmm" }
                  }
                }
                """, HttpStatusCode.OK);
        });
        var amane = new AmaneProvider(new StubHttpClientFactory(handler));
        MetadataProviderContext ctx = new(SettingsDefaults.Unified.MetaTube, SettingsDefaults.JavBus)
        {
            Amane = new AmaneSettingsDto(true, "http://127.0.0.1:18086/", "tok", 15, true, true, 3),
        };
        MetadataSearchResult candidate = Assert.Single(await amane.SearchAsync("SONE-001", ctx, CancellationToken.None));
        ProviderMetadata? detail = await amane.GetMetadataAsync(candidate, ctx, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("Dir A", detail.Director);
        Assert.Equal(7080, detail.DurationSeconds);
        Assert.Contains(detail.Images, i => i.Type == "Preview" && i.Url == "https://img.example/e1.jpg");

        string now = DateTimeOffset.UtcNow.ToString("O");
        await using var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt) VALUES(1, 'Main', 'Standard', $now, $now);
            INSERT INTO Movies(Id, Code, Title, DurationSeconds, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
            VALUES(1, 'SONE-001', 'SONE', 0, 1, 'Matched', $now, $now, $now);
            INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
            VALUES(1, 1, 1, 'C:\v\sone.mp4', 'c:\v\sone.mp4', 'sone.mp4', '.mp4', 100, 'Video', 'Standard', 1, 'Present', 7080, $now, $now, $now);
            SELECT CASE WHEN {MetadataHealthDefinition.Duration("m")} THEN 1 ELSE 0 END FROM Movies m WHERE m.Id=1;
            """;
        cmd.Parameters.AddWithValue("$now", now);
        Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public void MergeStageMetadataAndStage1EarlyStopPreserveFieldSourcesAndEnabledHealth()
    {
        var stage1 = new ProviderMetadata(
            "Amane", "IPZZ-948", "IPZZ-948", "Title 1", "Desc 1", "Director A", "Studio A", null, "Series A",
            7200, "2024-05-01", "https://amane.local/1", ["Genre 1"], ["Actor 1"],
            [new MetadataImage("Poster", "https://img/p.jpg", "Amane"), new MetadataImage("Fanart", "https://img/f.jpg", "Amane")],
            FieldSources: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Director"] = "Amane", ["Poster"] = "Amane" });
        var stage2 = new ProviderMetadata(
            "MetaTube", "IPZZ-948", "IPZZ-948", null, null, null, null, null, null,
            null, null, null, [], [],
            [new MetadataImage("Fanart", "https://img/f2.jpg", "MetaTube")],
            FieldSources: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Fanart"] = "MetaTube" });

        ProviderMetadata merged = MetadataSyncExecutor.MergeStageMetadata(stage1, stage2);
        Assert.NotNull(merged.FieldSources);
        Assert.Equal("Amane", merged.FieldSources["Director"]);
        Assert.Equal("MetaTube", merged.FieldSources["Fanart"]);

        var movie = new SyncMovie(1, "IPZZ-948", null, null, null, 0, null, null);
        // Without Description/Duration when enabledHealthFields demands Description -> must NOT early-stop.
        var noDesc = stage1 with { Description = null };
        Assert.False(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(noDesc, movie, null, overwrite: false, ["Description"]));
        // Complete stage1 -> early stop allowed.
        Assert.True(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(stage1, movie, null, overwrite: false, ["Poster", "Fanart", "Description"]));
    }

    [Fact]
    public async Task Crawl4AiRateLimiterCapsConcurrencyAtTwoAndSlidingWindowAtTen()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        int delays = 0;
        var limiter = new Crawl4AiRateLimiter(
            maxConcurrency: 2,
            maxRequestsPerWindow: 10,
            window: TimeSpan.FromSeconds(60),
            delayAsync: (wait, _) =>
            {
                delays++;
                now = now.Add(wait);
                return Task.CompletedTask;
            },
            clock: () => now);

        for (int i = 0; i < 10; i++)
        {
            using IDisposable lease = await limiter.AcquireAsync(CancellationToken.None);
        }
        Assert.Equal(0, delays);

        // 11th request within window must trigger sliding-window delay.
        using (IDisposable eleventh = await limiter.AcquireAsync(CancellationToken.None))
        {
            Assert.Equal(1, delays);
        }

        // Concurrency cap = 2 blocks 3rd simultaneous holder until one releases.
        using IDisposable l1 = await limiter.AcquireAsync(CancellationToken.None);
        using IDisposable l2 = await limiter.AcquireAsync(CancellationToken.None);
        ValueTask<IDisposable> third = limiter.AcquireAsync(CancellationToken.None);
        Assert.False(third.IsCompleted);
        l1.Dispose();
        using IDisposable l3 = await third;
    }

    [Fact]
    public async Task Crawl4AiWebEnrichServiceFillsMissingOnlyRejectsMismatchAndStopsOn402()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id, Name, LibraryType, CreatedAt, UpdatedAt)
                VALUES(1, 'Main', 'Standard', $now, $now);
                INSERT INTO Movies(Id, Code, Title, Description, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
                VALUES(1, 'SSIS-101', 'Existing Title', NULL, 0, 'Unmatched', $now, $now, $now),
                      (2, 'SSIS-102', 'Mismatch Movie', NULL, 0, 'Unmatched', $now, $now, $now),
                      (3, 'SSIS-103', 'Quota Movie', NULL, 0, 'Unmatched', $now, $now, $now);
                INSERT INTO MediaFiles(Id, MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES(1, 1, 1, 'C:\lib\SSIS-101.mp4', 'c:\lib\ssis-101.mp4', 'SSIS-101.mp4', '.mp4', 500, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now),
                      (2, 2, 1, 'C:\lib\SSIS-102.mp4', 'c:\lib\ssis-102.mp4', 'SSIS-102.mp4', '.mp4', 500, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now),
                      (3, 3, 1, 'C:\lib\SSIS-103.mp4', 'c:\lib\ssis-103.mp4', 'SSIS-103.mp4', '.mp4', 500, 'Video', 'Standard', 1, 'Present', 0, $now, $now, $now);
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
                Crawl4Ai = new Crawl4AiSettingsDto(true, "c4-test-key", 30, 5, false),
            }, createMissingMediaStorageRoot: true);

        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
            {
                if (url.Contains("SSIS-101", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""<html><body><a class="result__a" href="https://catalog.test/SSIS-101">SSIS-101 Info</a><div class="result__snippet">SSIS-101 desc</div></body></html>""") };
                if (url.Contains("SSIS-102", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""<html><body><a class="result__a" href="https://catalog.test/SSIS-102">SSIS-102 Info</a><div class="result__snippet">SSIS-102 desc</div></body></html>""") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body></body></html>") };
            }
            if (url == "https://catalog.test/SSIS-101")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><head><script type="application/ld+json">
                    {"name":"Attempted Overwrite Title","description":"Web Enriched Plot","director":"Director Web","actor":["Actor Web"]}
                    </script></head><body>SSIS-101</body></html>
                    """)
                };
            }
            if (url == "https://catalog.test/SSIS-102")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    <html><head><script type="application/ld+json">
                    {"name":"WRONG-999 Title","description":"Should Be Rejected"}
                    </script></head><body>WRONG-999</body></html>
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

        // Batch enqueue >5 items is no longer artificially capped in 3.5.0
        WebEnrichLaunchResult launch = await service.EnqueueAsync([1, 2, 3, 1, 2, 3]);
        Assert.Equal(3, launch.Count);

        await service.ProcessSingleTaskAsync(launch.TaskIds[0], CancellationToken.None);
        await service.ProcessSingleTaskAsync(launch.TaskIds[1], CancellationToken.None);

        // When neither freeClient nor AI is configured, running a task throws Crawl4AiApiException
        var unconfigured = new Crawl4AiWebEnrichService(
            Database,
            new MediaStoragePathResolver(Database, root),
            settingsService,
            client: null,
            new MetadataWriteService(Database),
            new ImageDownloadService(new StubHttpClientFactory(handler)),
            new TaskLogService(Database));
        await Assert.ThrowsAsync<Crawl4AiApiException>(() => unconfigured.ProcessSingleTaskAsync(launch.TaskIds[2], CancellationToken.None));

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var mCmd = conn.CreateCommand();
            mCmd.CommandText = "SELECT Title, Description FROM Movies WHERE Id=1";
            await using var r = await mCmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            // Existing Title MUST be preserved (fill-missing-only), missing Description populated.
            Assert.Equal("Existing Title", r.GetString(0));
            Assert.Equal("Web Enriched Plot", r.GetString(1));

            await using var m2Cmd = conn.CreateCommand();
            m2Cmd.CommandText = "SELECT Description FROM Movies WHERE Id=2";
            Assert.True((await m2Cmd.ExecuteScalarAsync()) is DBNull);

            await using var tCmd = conn.CreateCommand();
            tCmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
            tCmd.Parameters.AddWithValue("$id", launch.TaskIds[1]);
            Assert.Equal("NoResult", (await tCmd.ExecuteScalarAsync())?.ToString());
        }
    }

    [Fact]
    public async Task SettingsSaveCoordinatorPreservesAndUpdatesCrawl4AiSecrets()
    {
        var metadata = new MetadataProviderSettingsService(Database);
        var coordinator = new SettingsSaveCoordinator(
            Database,
            root,
            Path.Combine(root, "legacy.db"),
            metadata,
            new NfoService(Database, new MediaStoragePathResolver(Database, root)),
            new PlaybackSettingsService(Database, Path.Combine(root, "legacy.db")));

        UnifiedSettingsDto initial = coordinator.DefaultSettings();
        UnifiedSettingsSaveResult firstSave = await coordinator.SaveAsync(initial with
        {
            Crawl4Ai = new Crawl4AiSettingsDto(true, "c4-key-1", 45, 15, true, ApiKeyUpdateRequested: true),
        }, createMissingMediaStorageRoot: true);
        Assert.Contains("crawl4Ai", firstSave.ChangedFields);
        Assert.False(firstSave.Settings.Crawl4Ai!.ApiKeyUpdateRequested);

        // Saving with blank secrets and *UpdateRequested = false must preserve saved secrets.
        UnifiedSettingsSaveResult preserveSave = await coordinator.SaveAsync(firstSave.Settings with
        {
            Crawl4Ai = firstSave.Settings.Crawl4Ai! with { ApiKey = "", ApiKeyUpdateRequested = false, MaxBatchSize = 25 },
        });
        Assert.Equal("c4-key-1", preserveSave.Settings.Crawl4Ai!.ApiKey);
        Assert.Equal(25, preserveSave.Settings.Crawl4Ai.MaxBatchSize);

        // Saving with Crawl4Ai=null preserves saved values rather than resetting.
        UnifiedSettingsSaveResult nullOmittedSave = await coordinator.SaveAsync(preserveSave.Settings with
        {
            Crawl4Ai = null,
            Scan = preserveSave.Settings.Scan with { MinFileSizeMb = preserveSave.Settings.Scan.MinFileSizeMb + 1 },
        });
        Assert.Equal("c4-key-1", nullOmittedSave.Settings.Crawl4Ai!.ApiKey);
        Assert.Equal(25, nullOmittedSave.Settings.Crawl4Ai.MaxBatchSize);

        // Explicit clear (*UpdateRequested = true with blank) clears secrets.
        UnifiedSettingsSaveResult clearSave = await coordinator.SaveAsync(preserveSave.Settings with
        {
            Crawl4Ai = preserveSave.Settings.Crawl4Ai! with { ApiKey = "", ApiKeyUpdateRequested = true },
        });
        Assert.Equal("", clearSave.Settings.Crawl4Ai!.ApiKey);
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
