using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Release352BatchTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-r352-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public Release352BatchTests()
    {
        Directory.CreateDirectory(root);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private sealed class MockHandler(Func<HttpRequestMessage, int, string?, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int callCount;
        public int CallCount => Volatile.Read(ref callCount);

        public MockHandler(Func<HttpRequestMessage, int, string?, HttpResponseMessage> syncResponder)
            : this((req, idx, body, _) => Task.FromResult(syncResponder(req, idx, body)))
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int idx = Interlocked.Increment(ref callCount);
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            return await responder(request, idx, body, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private async Task ConfigureAiSettingsAsync(AiProviderSettingsDto ai)
    {
        await using var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        await MetadataProviderSettingsService.StoreAiProviderAsync(conn, tx, MetadataProviderSettingsService.NormalizeAiProvider(ai));
        await tx.CommitAsync();
    }

    private async Task<long> SeedMovieAsync(string code, string title, string description = "", string? originalTitle = null)
    {
        await using var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        const string now = "2026-12-09T10:00:00Z";
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Libraries(Name, LibraryType, CreatedAt, UpdatedAt)
            SELECT 'Main', 'Standard', $at, $at
             WHERE NOT EXISTS (SELECT 1 FROM Libraries WHERE Name='Main');
            INSERT INTO Movies(Code, Title, OriginalTitle, Description, IsScraped, ScrapeStatus, CreatedAt, UpdatedAt, ImportedAt)
            VALUES($code, $title, $orig, $desc, 1, 'done', $at, $at, $at);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$code", code);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$orig", (object?)originalTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$desc", description);
        cmd.Parameters.AddWithValue("$at", now);
        long movieId = Convert.ToInt64(await cmd.ExecuteScalarAsync());

        string videoPath = Path.Combine(root, $"{code}.mp4");
        File.WriteAllBytes(videoPath, [1, 2, 3, 4]);
        await using var fCmd = conn.CreateCommand();
        fCmd.CommandText = """
            INSERT INTO MediaFiles(MovieId, LibraryId, FilePath, NormalizedPath, FileName, Extension, FileSize, MediaType, SourceType, IsPrimary, ExistsState, DurationSeconds, ResolutionWidth, ResolutionHeight, LastSeenAt, CreatedAt, UpdatedAt)
            SELECT $m, Id, $path, lower($path), $name, '.mp4', 2048, 'Video', 'Standard', 1, 'Present', 3600, 1920, 1080, $at, $at, $at
              FROM Libraries WHERE Name='Main' LIMIT 1;
            """;
        fCmd.Parameters.AddWithValue("$m", movieId);
        fCmd.Parameters.AddWithValue("$path", videoPath);
        fCmd.Parameters.AddWithValue("$name", Path.GetFileName(videoPath));
        fCmd.Parameters.AddWithValue("$at", now);
        await fCmd.ExecuteNonQueryAsync();
        return movieId;
    }

    // 1. Visual Duplicate: setsar=1 on concat branches
    [Fact]
    public void VisualDuplicate_FilterGraphs_IncludeSetsar1OnBothBranches()
    {
        string batch = VisualDuplicateService.BuildBatchDualPHashFilter(3);
        string single = VisualDuplicateService.BuildSingleDualPHashFilter();

        Assert.Contains("setsar=1,setpts=PTS-STARTPTS[fv0]", batch);
        Assert.Contains("setsar=1,setpts=PTS-STARTPTS[cv0]", batch);
        Assert.Contains("setsar=1,setpts=PTS-STARTPTS[fv]", single);
        Assert.Contains("setsar=1,setpts=PTS-STARTPTS[cv]", single);
    }

    // 2. JavBus parallel mirror probe wins quickly without waiting on hanging mirrors
    [Fact]
    public async Task JavBus_TestConnectionAsync_ParallelProbesWinQuickly()
    {
        using var slowListener = new TcpListener(IPAddress.Loopback, 0);
        using var fastListener = new TcpListener(IPAddress.Loopback, 0);
        slowListener.Start();
        fastListener.Start();
        int slowPort = ((IPEndPoint)slowListener.LocalEndpoint).Port;
        int fastPort = ((IPEndPoint)fastListener.LocalEndpoint).Port;

        using var stopCts = new CancellationTokenSource();
        Task slowLoop = Task.Run(async () =>
        {
            var heldSockets = new List<Socket>();
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    Socket s = await slowListener.AcceptSocketAsync(stopCts.Token).ConfigureAwait(false);
                    heldSockets.Add(s);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                foreach (Socket s in heldSockets) { try { s.Dispose(); } catch { } }
            }
        });
        Task fastLoop = Task.Run(async () =>
        {
            const string body = "<html><title>JavBus</title><body><a href='/SSIS-001'>SSIS-001</a></body></html>";
            byte[] responseBytes = Encoding.UTF8.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    using Socket s = await fastListener.AcceptSocketAsync(stopCts.Token).ConfigureAwait(false);
                    byte[] buf = new byte[1024];
                    _ = await s.ReceiveAsync(buf, SocketFlags.None, stopCts.Token).ConfigureAwait(false);
                    await s.SendAsync(responseBytes, SocketFlags.None, stopCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });

        var provider = new JavBusProvider(new StubHttpClientFactory(new MockHandler((_, _, _) => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var javBus = SettingsDefaults.JavBus with
        {
            Enabled = true,
            BaseUrl = $"http://127.0.0.1:{slowPort}/",
            MirrorUrls = [$"http://127.0.0.1:{fastPort}/"],
            TimeoutSeconds = 8,
            RetryCount = 0,
        };
        var ctx = new MetadataProviderContext(SettingsDefaults.Unified.MetaTube, javBus, Network: ProviderNetworkSettingsDto.Default);

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ProviderConnectionResult res = await provider.TestConnectionAsync(ctx, CancellationToken.None);
            sw.Stop();

            Assert.True(res.Success, res.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected fast parallel win, took {sw.Elapsed}");
        }
        finally
        {
            await stopCts.CancelAsync();
            slowListener.Stop();
            fastListener.Stop();
            try { await Task.WhenAll(slowLoop, fastLoop); } catch { }
        }
    }

    // 3. ManualEditLocks block actor overwrite & report exact written counts (preventing false WebEnrich summary)
    [Fact]
    public async Task WebEnrich_ManualEditLocks_BlockActorsAndReportExactZeroActorsWritten()
    {
        long lockedMovieId = await SeedMovieAsync("FC2-PPV-4821506", "FC2-PPV-4821506", "");
        long unlockedMovieId = await SeedMovieAsync("FC2-PPV-4821507", "FC2-PPV-4821507", "");

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Tasks(Id, TaskType, Status, CreatedAt, UpdatedAt)
                VALUES(1001, 'MetadataSync', 'Running', '2026-12-09T10:00:00Z', '2026-12-09T10:00:00Z'),
                      (1002, 'MetadataSync', 'Running', '2026-12-09T10:00:00Z', '2026-12-09T10:00:00Z');
                INSERT OR REPLACE INTO MovieManualEdits(MovieId, FieldName, UpdatedAt) VALUES($m1, 'Actors', '2026-12-09T10:00:00Z');
                """;
            cmd.Parameters.AddWithValue("$m1", lockedMovieId);
            cmd.Parameters.AddWithValue("$m2", unlockedMovieId);
            await cmd.ExecuteNonQueryAsync();
        }

        var writer = new MetadataWriteService(Database);
        var meta = new ProviderMetadata(
            "WebEnrich", "FC2-PPV-4821506", "FC2-PPV-4821506", null, null,
            null, "SellerStudio", null, null, null, null, null,
            [], ["演员A", "演员B"], []);

        string lockedApplied = await writer.ApplyAsync(
            1001,
            new SyncMovie(lockedMovieId, "FC2-PPV-4821506", "FC2-PPV-4821506", "", null, 3600, null, null),
            meta,
            new PreparedFiles([], null, []),
            overwrite: false,
            CancellationToken.None);

        (string lockedSummary, bool lockedAny) = Crawl4AiWebEnrichService.FormatCompletedSummaryFromApplied(lockedApplied, meta, []);
        Assert.True(lockedAny);
        Assert.DoesNotContain("演员", lockedSummary);
        Assert.Contains("片商", lockedSummary);

        string unlockedApplied = await writer.ApplyAsync(
            1002,
            new SyncMovie(unlockedMovieId, "FC2-PPV-4821507", "FC2-PPV-4821507", "", null, 3600, null, null),
            meta with { ExternalId = "FC2-PPV-4821507", Code = "FC2-PPV-4821507", Studio = null },
            new PreparedFiles([], null, []),
            overwrite: false,
            CancellationToken.None);

        (string unlockedSummary, bool unlockedAny) = Crawl4AiWebEnrichService.FormatCompletedSummaryFromApplied(unlockedApplied, meta, []);
        Assert.True(unlockedAny);
        Assert.Contains("演员（2 位）", unlockedSummary);
    }

    // 4. High-clarity 720p pure GIF settings & 128 MB GIF cap vs 64 MB image cap
    [Fact]
    public async Task GifUpgrade_HighClarity720pFilter_Default5s_And128MbGifLimit()
    {
        Assert.Contains("fps=12", ImageWorkflowService.HighQualityGifFilter);
        Assert.Contains("min(1280,iw)", ImageWorkflowService.HighQualityGifFilter);
        Assert.Contains("min(720,iw)", ImageWorkflowService.HighQualityGifFilter);
        Assert.Contains("palettegen=max_colors=256", ImageWorkflowService.HighQualityGifFilter);
        Assert.Contains("stats_mode=diff", ImageWorkflowService.HighQualityGifFilter);
        Assert.Contains("diff_mode=rectangle", ImageWorkflowService.HighQualityGifFilter);
        Assert.Equal(5.0, new VideoGifCaptureCommand(12.5).DurationSeconds);
        Assert.Equal(128L * 1024 * 1024, ImageUploadStaging.MaximumGifBytes);

        // Oversized >64MB JPG is rejected by pre-codec check
        string bigJpg = Path.Combine(root, "too-big.jpg");
        await using (var fs = new FileStream(bigJpg, FileMode.CreateNew, FileAccess.Write))
        {
            fs.SetLength(65L * 1024 * 1024);
        }
        ImageValidationResult jpgRes = await ImageFileValidator.ValidateAsync(bigJpg, "image/jpeg");
        Assert.False(jpgRes.Valid);
        Assert.Contains("64 MB", jpgRes.Error);

        // Oversized >128MB GIF hits 128 MB GIF limit
        string tooBigGif = Path.Combine(root, "too-big.gif");
        await using (var fs = new FileStream(tooBigGif, FileMode.CreateNew, FileAccess.Write))
        {
            fs.SetLength(129L * 1024 * 1024);
        }
        ImageValidationResult tooBigGifRes = await ImageFileValidator.ValidateAsync(tooBigGif, "image/gif");
        Assert.False(tooBigGifRes.Valid);
        Assert.Contains("128 MB", tooBigGifRes.Error);

        // Minimal valid 65 MB GIF passes pre-codec & codec validation (under 128 MB)
        byte[] minimalGif =
        [
            0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00,
            0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00,
            0x01, 0x00, 0x00, 0x02, 0x02, 0x44, 0x01, 0x00, 0x3B
        ];
        string valid65MbGif = Path.Combine(root, "valid-65mb.gif");
        await using (var fs = new FileStream(valid65MbGif, FileMode.CreateNew, FileAccess.Write))
        {
            await fs.WriteAsync(minimalGif);
            fs.SetLength(65L * 1024 * 1024);
        }
        ImageValidationResult okGifRes = await ImageFileValidator.ValidateAsync(valid65MbGif, "image/gif");
        Assert.True(okGifRes.Valid, okGifRes.Error ?? "Expected 65 MB GIF to pass under 128 MB limit");
        Assert.Equal("image/gif", okGifRes.ContentType);
    }

    // 5. Actor duplicates span scraped + custom actors and preserve non-custom Source on merge
    [Fact]
    public async Task ActorCatalog_FullLibraryDuplicates_IncludeScrapedActorsAndPreserveSourceOnMerge()
    {
        long id1;
        long id2;
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            const string now = "2026-12-09T10:00:00Z";
            await using var c1 = conn.CreateCommand();
            c1.CommandText = "INSERT INTO Actors(Name, NormalizedName, Source, CreatedAt, UpdatedAt) VALUES('波多野結衣', '波多野結衣', 'JavBus', $at, $at); SELECT last_insert_rowid();";
            c1.Parameters.AddWithValue("$at", now);
            id1 = Convert.ToInt64(await c1.ExecuteScalarAsync());

            await using var c2 = conn.CreateCommand();
            c2.CommandText = "INSERT INTO Actors(Name, NormalizedName, Source, CreatedAt, UpdatedAt) VALUES('波多野結衣 ', '波多野結衣_alt', 'MetaTube', $at, $at); SELECT last_insert_rowid();";
            c2.Parameters.AddWithValue("$at", now);
            id2 = Convert.ToInt64(await c2.ExecuteScalarAsync());
        }

        var catalog = new ActorCatalogService(Database);
        IReadOnlyList<ActorDuplicateGroupDto> groups = await catalog.ReadDuplicateGroupsAsync();
        Assert.Contains(groups, g => g.Actors.Any(a => a.Id == id1) && g.Actors.Any(a => a.Id == id2));

        ActorMergeMutationResult mergeRes = await catalog.MergeAsync(new ActorMergeCommand([id1, id2], "波多野结衣"));
        Assert.True(mergeRes.Changed);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT Source, CategoryId FROM Actors WHERE Id=$id";
            q.Parameters.AddWithValue("$id", mergeRes.TargetId);
            await using var r = await q.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            string source = r.GetString(0);
            Assert.NotEqual("User", source);
            Assert.True(r.IsDBNull(1));
        }
    }

    // 6. Reasoning effort tiers + automatic parameter strip/retry on HTTP 400
    [Fact]
    public async Task AiProviderClient_ReasoningEffort_ResolvesTiersAndRetriesWithoutUnsupportedParam()
    {
        Assert.Equal("low", AiProviderClient.ResolveReasoningEffort("auto", AiReasoningTaskTier.Low));
        Assert.Equal("medium", AiProviderClient.ResolveReasoningEffort("auto", AiReasoningTaskTier.Medium));
        Assert.Equal("high", AiProviderClient.ResolveReasoningEffort("auto", AiReasoningTaskTier.High));
        Assert.Null(AiProviderClient.ResolveReasoningEffort("default", AiReasoningTaskTier.High));
        Assert.Equal("low", AiProviderClient.ResolveReasoningEffort("low", AiReasoningTaskTier.High));

        var seenPayloads = new List<string>();
        var handler = new MockHandler((_, callIndex, body) =>
        {
            seenPayloads.Add(body ?? "");
            if (callIndex == 1)
            {
                return JsonResponse("""{"error":{"message":"Unknown parameter: 'reasoning_effort'"}}""", HttpStatusCode.BadRequest);
            }
            return JsonResponse("""
                {"choices":[{"message":{"content":"{\"ok\":true}"}}],"usage":{"prompt_tokens":12,"completion_tokens":8,"total_tokens":20}}
                """);
        });

        var stats = new AiUsageStatsService(Path.Combine(root, "data"));
        var client = new AiProviderClient((_, _) => new HttpClient(handler, false), usageStats: stats);
        var cfg = new AiProviderSettingsDto(
            Enabled: true,
            BaseUrl: "https://retry-test.example/v1",
            ApiKey: "sk-r352",
            Model: "model-no-reasoning",
            EnableWebSearch: false,
            ReasoningEffort: "auto");

        AiCallResult res = await client.CompleteJsonAsync(
            cfg,
            ProviderNetworkSettingsDto.Default,
            "sys",
            "user",
            allowWebSearch: false,
            taskTier: AiReasoningTaskTier.High,
            feature: "test_reasoning");

        Assert.True(res.Success);
        Assert.Equal(2, handler.CallCount);
        Assert.Contains("\"reasoning_effort\":\"high\"", seenPayloads[0]);
        Assert.DoesNotContain("reasoning_effort", seenPayloads[1]);

        AiUsageStatsSnapshotDto snapshot = stats.GetSnapshot();
        Assert.Equal(1, snapshot.Total.Calls);
        Assert.Equal(20, snapshot.Total.TotalTokens);
    }

    // 7. Recommended actors AI denoising chunks >30 items and uses low reasoning
    [Fact]
    public async Task AiMetadataService_FilterActorRecommendations_Chunks30WithLowReasoning()
    {
        await ConfigureAiSettingsAsync(new AiProviderSettingsDto(
            Enabled: true,
            BaseUrl: "https://rec-chunk.example/v1",
            ApiKey: "sk-r352",
            Model: "grok-4",
            EnableWebSearch: false,
            ReasoningEffort: "auto"));

        var batchSizes = new List<int>();
        var handler = new MockHandler((_, _, body) =>
        {
            using JsonDocument reqDoc = JsonDocument.Parse(body!);
            Assert.Equal("low", reqDoc.RootElement.GetProperty("reasoning_effort").GetString());
            string userText = reqDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            var decisions = new List<object>();
            int count = 0;
            foreach (string line in userText.Split('\n'))
            {
                if (!line.StartsWith("- key=", StringComparison.Ordinal)) continue;
                string[] parts = line.Split('|', StringSplitOptions.TrimEntries);
                string key = parts[0]["- key=".Length..].Trim();
                string name = parts[1]["name=".Length..].Trim();
                count++;
                decisions.Add(new
                {
                    key,
                    keep = !name.StartsWith("Noise", StringComparison.Ordinal),
                    reason = "test",
                    suggestedName = name,
                    suggestedAliases = Array.Empty<string>(),
                });
            }
            batchSizes.Add(count);
            string inner = JsonSerializer.Serialize(new { decisions });
            return JsonResponse(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = inner } } }
            }));
        });

        var ai = new AiMetadataService(
            Database,
            new MetadataProviderSettingsService(Database),
            new AiProviderClient((_, _) => new HttpClient(handler, false)),
            new AiResultCache(root));

        var inputs = Enumerable.Range(1, 65)
            .Select(i => new AiActorRecommendationItemInput(
                Key: $"k{i}",
                Name: i % 5 == 0 ? $"Noise_{i}" : $"Actor_{i}",
                Source: "title_bracket",
                MovieCount: 1,
                SampleTitles: ["Sample A", "Sample B", "Sample C"]))
            .ToList();

        AiActorRecommendationFilterResultDto result = await ai.FilterActorRecommendationsAsync(
            new AiActorRecommendationFilterCommand(inputs),
            CancellationToken.None);

        Assert.Equal([30, 30, 5], batchSizes);
        Assert.Equal(65, result.Decisions.Count);
        Assert.Equal(52, result.KeptCount);
        Assert.Equal(13, result.ExcludedCount);
    }

    // 8. Pure Chinese translation (single + batch) preserves OriginalTitle & respects locks
    [Fact]
    public async Task AiMetadataService_PureChineseTranslation_SingleAndBatch_RespectsLocksAndOriginalTitle()
    {
        Assert.True(AiMetadataService.NeedsChineseTranslation("ピンク色の乳首"));
        Assert.True(AiMetadataService.NeedsChineseTranslation("Beautiful Summer Story"));
        Assert.False(AiMetadataService.NeedsChineseTranslation("夏日精选合集"));
        Assert.False(AiMetadataService.NeedsChineseTranslation("SSIS-001"));

        await ConfigureAiSettingsAsync(new AiProviderSettingsDto(
            Enabled: true,
            BaseUrl: "https://translate.example/v1",
            ApiKey: "sk-r352",
            Model: "grok-4",
            EnableWebSearch: true,
            ReasoningEffort: "auto"));

        long lockedMovieId = await SeedMovieAsync("SSIS-101", "Original Locked Japanese テスト", "Japanese Plot あいうえお");
        long batchMovieId = await SeedMovieAsync("SSIS-102", "桜の季節の物語", "美しいストーリー");
        await SeedMovieAsync("SSIS-103", "已是中文片名", "已是中文简介");

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO MovieManualEdits(MovieId, FieldName, UpdatedAt) VALUES($m, 'Title', '2026-12-09T10:00:00Z')";
            cmd.Parameters.AddWithValue("$m", lockedMovieId);
            await cmd.ExecuteNonQueryAsync();
        }

        var handler = new MockHandler((_, _, body) =>
        {
            using JsonDocument doc = JsonDocument.Parse(body!);
            Assert.Equal("low", doc.RootElement.GetProperty("reasoning_effort").GetString());
            Assert.False(doc.RootElement.TryGetProperty("search_parameters", out _));
            string userText = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            if (userText.Contains("Japanese Plot", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {"choices":[{"message":{"content":"{\"title\":\"不该覆盖\",\"description\":\"已翻译的中文剧情简介\"}"}}]}
                    """);
            }
            string inner = JsonSerializer.Serialize(new
            {
                items = new[]
                {
                    new { movieId = batchMovieId, title = "樱花季节物语", description = "美丽的剧情故事" }
                }
            });
            return JsonResponse(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = inner } } }
            }));
        });

        var stats = new AiUsageStatsService(Path.Combine(root, "data"));
        var ai = new AiMetadataService(
            Database,
            new MetadataProviderSettingsService(Database),
            new AiProviderClient((_, _) => new HttpClient(handler, false), usageStats: stats),
            new AiResultCache(root),
            usageStats: stats);

        AiUntranslatedMoviesPageDto preCandidates = await ai.ListUntranslatedMoviesAsync(null, null, 50, 0, CancellationToken.None);
        Assert.Contains(preCandidates.Items, c => c.MovieId == lockedMovieId && !c.TitleNeedsTranslation && c.DescriptionNeedsTranslation);

        AiMovieTranslateResultDto singleRes = await ai.TranslateMovieAsync(lockedMovieId, new AiMovieTranslateCommand(), CancellationToken.None);
        Assert.True(singleRes.Changed);
        Assert.False(singleRes.TitleTranslated);
        Assert.True(singleRes.DescriptionTranslated);
        Assert.Equal("Original Locked Japanese テスト", singleRes.Title);
        Assert.Equal("已翻译的中文剧情简介", singleRes.Description);

        AiUntranslatedMoviesPageDto candidates = await ai.ListUntranslatedMoviesAsync(null, null, 50, 0, CancellationToken.None);
        Assert.Contains(candidates.Items, c => c.MovieId == batchMovieId && c.TitleNeedsTranslation && c.DescriptionNeedsTranslation);
        Assert.DoesNotContain(candidates.Items, c => c.Code == "SSIS-103");
        // lockedMovieId has Title manually locked and Description already translated -> no ghost candidate remains.
        Assert.DoesNotContain(candidates.Items, c => c.MovieId == lockedMovieId);

        AiBatchTranslateResultDto batchRes = await ai.TranslateMoviesBatchAsync(
            new AiBatchTranslateCommand([batchMovieId], true, true), CancellationToken.None);
        Assert.Equal(1, batchRes.TranslatedCount);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Title, OriginalTitle, Description FROM Movies WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", batchMovieId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("樱花季节物语", reader.GetString(0));
            Assert.Equal("桜の季節の物語", reader.GetString(1));
            Assert.Equal("美丽的剧情故事", reader.GetString(2));
        }
    }

    // 9. AiUsageStatsService persists, summarizes Today/Total/ByFeature, and resets
    [Fact]
    public void AiUsageStatsService_RecordsPersistsAndResets()
    {
        string statsDir = Path.Combine(root, "data");
        var stats = new AiUsageStatsService(statsDir);

        stats.RecordCall("movie_translate", "grok-4", "low", success: true, elapsedMs: 420, new AiTokenUsage(100, 50, 150, 10));
        stats.RecordCall("web_enrich", "grok-4", "medium", success: false, elapsedMs: 1200, new AiTokenUsage(200, 0, 200, 0));
        stats.RecordCacheHit("web_enrich");

        var reloaded = new AiUsageStatsService(statsDir);
        AiUsageStatsSnapshotDto snap = reloaded.GetSnapshot();
        Assert.Equal(2, snap.Total.Calls);
        Assert.Equal(1, snap.Total.SuccessCalls);
        Assert.Equal(1, snap.Total.FailedCalls);
        Assert.Equal(1, snap.Total.CacheHits);
        Assert.Equal(350, snap.Total.TotalTokens);
        Assert.Equal(10, snap.Total.ReasoningTokens);
        Assert.Equal(1620, snap.Total.TotalElapsedMs);
        Assert.Contains(snap.ByFeature, f => f.Feature == "movie_translate" && f.Label == "标题简介翻译" && f.Calls == 1);

        reloaded.Reset();
        AiUsageStatsSnapshotDto cleared = reloaded.GetSnapshot();
        Assert.Equal(0, cleared.Total.Calls);
        Assert.Equal(0, cleared.Total.CacheHits);
        Assert.Empty(cleared.ByFeature);
    }

    // 10. ActorDetail one-click AI bio/aliases works for regular & custom actors and respects manual locks
    [Fact]
    public async Task ActorProfileProvider_CompleteWithAiAsync_WorksForRegularAndCustomAndRespectsLocks()
    {
        await ConfigureAiSettingsAsync(new AiProviderSettingsDto(
            Enabled: true,
            BaseUrl: "https://actor-ai.example/v1",
            ApiKey: "sk-r352",
            Model: "grok-4",
            EnableWebSearch: true,
            ReasoningEffort: "auto"));

        var catalog = new ActorCatalogService(Database);
        (long customActorId, _, _, _) = await catalog.CreateCustomActorAsync(new CustomActorCreateCommand("CustomStar", ""));

        long regularActorId;
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            const string now = "2026-12-09T10:00:00Z";
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Name, NormalizedName, Source, Description, ProfileFieldSourcesJson, CreatedAt, UpdatedAt)
                VALUES('RegularStar', 'regularstar', 'JavBus', '人工锁定简介', '{"Description":{"Source":"User","UserEdited":true}}', $at, $at);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$at", now);
            regularActorId = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        var handler = new MockHandler((_, _, body) =>
        {
            string payload = body ?? "";
            string matched = payload.Contains("CustomStar", StringComparison.Ordinal) ? "CustomStar" : "RegularStar";
            string inner = JsonSerializer.Serialize(new
            {
                matchedName = matched,
                description = $"{matched} 的中文简介与代表作介绍。",
                aliases = new[] { $"{matched}中文别名", "AliasTwo" },
                confidence = 0.75,
            });
            return JsonResponse(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = inner } } }
            }));
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        var aiService = new AiMetadataService(
            Database,
            settingsService,
            new AiProviderClient((_, _) => new HttpClient(handler, false)),
            new AiResultCache(root));

        var actorProfiles = new ActorProfileProviderService(
            Database,
            settingsService,
            new MinnanoActorProfileProvider(new StubHttpClientFactory(handler)),
            new WikipediaJpActorProfileProvider(new StubHttpClientFactory(handler)),
            new ActorProfileService(Database),
            aiService: aiService);

        AiActorProfileCompleteResultDto customRes = await actorProfiles.CompleteWithAiAsync(customActorId, CancellationToken.None);
        Assert.True(customRes.Success);
        Assert.True(customRes.Changed);
        Assert.Equal(2, customRes.AddedAliases);
        Assert.Contains("简介", customRes.Message);

        AiActorProfileCompleteResultDto regularRes = await actorProfiles.CompleteWithAiAsync(regularActorId, CancellationToken.None);
        Assert.True(regularRes.Success);
        Assert.True(regularRes.Changed);
        Assert.Equal(2, regularRes.AddedAliases);

        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT Description, Alias FROM Actors WHERE Id=$id";
            q.Parameters.AddWithValue("$id", regularActorId);
            await using var r = await q.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("人工锁定简介", r.GetString(0));
            Assert.Contains("RegularStar中文别名", r.GetString(1));
        }
    }
}
