using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Batch1ScrapeEnhancementsTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-batch1-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await DatabaseUpgradeRunner.InitializeFreshAsync(root);
    }

    public async Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) {
            for (int i = 0; i < 5; i++) {
                try { Directory.Delete(root, recursive: true); break; }
                catch (IOException) when (i < 4) { await Task.Delay(50); }
            }
        }
    }

    [Fact]
    public async Task SearchCandidatesAggregatesMetaTubeAndJavBusAndDegradesGracefully()
    {
        await SeedMovieAsync(1, "ABP-123");
        await ConfigureProvidersAsync(metaTubeEnabled: true, javBusEnabled: true);

        var metaTubeHttp = new FakeHttpClientFactory(request => {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)) {
                return JsonOk("""
                    {"data":[
                      {"provider":"FANZA","id":"fanza-1","number":"ABP-123","title":"Exact Fanza Title","release_date":"2024-02-01","thumb_url":"https://img.example/fanza.jpg"},
                      {"provider":"JavBus","id":"bus-sub-2","number":"ABP-1230","title":"Close Match"}
                    ]}
                    """);
            }
            return NotFound();
        });
        var javBusHttp = new FakeHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        MetadataSyncExecutor executor = CreateExecutor(metaTubeHttp, javBusHttp);
        MetadataCandidateSearchResult result = await executor.SearchCandidatesAsync(1, null, null, CancellationToken.None);

        Assert.Equal("ABP-123", result.QueryCode);
        Assert.Equal(2, result.Candidates.Count);
        Assert.True(result.Candidates[0].ExactCodeMatch);
        Assert.Equal("MetaTube", result.Candidates[0].Source);
        Assert.Equal("FANZA", result.Candidates[0].Provider);
        Assert.Equal("2024-02-01", result.Candidates[0].ReleaseDate);
        Assert.Equal("https://img.example/fanza.jpg", result.Candidates[0].CoverUrl);
        Assert.False(result.Candidates[1].ExactCodeMatch);
        Assert.Single(result.Warnings);
        Assert.Contains("JavBus 搜索失败", result.Warnings[0]);
    }

    [Fact]
    public async Task ManualCandidateRoutesMetaTubeJavBusSubProviderToMetaTubeAndPreservesUserState()
    {
        await SeedMovieAsync(1, "OLD-001");
        await ConfigureProvidersAsync(metaTubeEnabled: true, javBusEnabled: true);
        await using (SqliteConnection conn = await OpenAsync()) {
            string now = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn, "INSERT INTO UserMovieState(MovieId,IsFavorite,HasUserRating,UserRating,UpdatedAt) VALUES(1,1,1,5,$at)", ("$at", now));
            await ExecuteAsync(conn, "INSERT INTO Tags(Name,NormalizedName,CreatedAt,UpdatedAt) VALUES('我的最爱','我的最爱',$at,$at)", ("$at", now));
            await ExecuteAsync(conn, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(1,last_insert_rowid(),$at)", ("$at", now));
        }

        int directJavBusCalls = 0;
        var metaTubeHttp = new FakeHttpClientFactory(request => {
            string path = request.RequestUri!.AbsolutePath;
            if (path.Equals("/v1/movies/JavBus/mt-bus-99", StringComparison.OrdinalIgnoreCase)) {
                return JsonOk("""
                    {"data":{"provider":"JavBus","id":"mt-bus-99","number":"REAL-999","title":"Chosen Candidate Title","summary":"Plot from chosen candidate","release_date":"2025-03-10","runtime":95,"actors":["Actor Chosen"],"genres":["Genre Chosen"]}}
                    """);
            }
            return NotFound();
        });
        var javBusHttp = new FakeHttpClientFactory(_ => {
            directJavBusCalls++;
            return NotFound();
        });

        MetadataSyncExecutor executor = CreateExecutor(metaTubeHttp, javBusHttp);
        MetadataSyncLaunchResult launched = await executor.EnqueueCandidateAsync(1,
            new("MetaTube", "JavBus", "mt-bus-99", "REAL-999", Overwrite: true), CancellationToken.None);

        Assert.True(launched.Created);
        await RunSyncTaskAsync(executor, launched.TaskId);
        Assert.Equal(0, directJavBusCalls);

        MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(detail);
        Assert.Equal("Chosen Candidate Title", detail.Title);
        Assert.Equal("REAL-999", detail.Code);
        Assert.Equal(5, detail.UserRating);
        Assert.True(detail.Favorite);
        Assert.Contains(detail.Tags, tag => tag.Name == "我的最爱");
        Assert.Null(detail.LastSyncFailure);
    }

    [Fact]
    public async Task FailureCatalogClassifiesPlainReasonsAndReadMovieReflectsLatestSyncStatus()
    {
        Assert.Equal("InvalidNumber", MetadataSyncFailureCatalog.Classify("Blocked", "影片没有可用于同步的番号。").Category);
        Assert.Equal("NotFound", MetadataSyncFailureCatalog.Classify("NoResult", "MetaTube 未找到 ABC-123 的结果。").Category);
        Assert.Equal("Timeout", MetadataSyncFailureCatalog.Classify("Failed", "Request timed out").Category);
        Assert.Equal("RateLimited", MetadataSyncFailureCatalog.Classify("Failed", "HTTP 429 Too Many Requests").Category);
        Assert.Equal("VerificationBlocked", MetadataSyncFailureCatalog.Classify("Failed", "JavBus Cloudflare challenge detected.").Category);
        Assert.Equal("WriteError", MetadataSyncFailureCatalog.Classify("Failed", "图片写入失败：Access to the path is denied").Category);
        Assert.Equal("Http5xx", MetadataSyncFailureCatalog.Classify("Failed", "HTTP 502 Bad Gateway").Category);
        Assert.Equal("ConnectionRefused", MetadataSyncFailureCatalog.Classify("Failed", "MetaTube: Connection refused (127.0.0.1:8080)").Category);
        Assert.Equal("ProxyError", MetadataSyncFailureCatalog.Classify("Failed", "JavBus: HTTP 407 Proxy Authentication Required").Category);
        Assert.Equal("VerificationBlocked", MetadataSyncFailureCatalog.Classify("Failed", "JavBus HTTP 403 Cloudflare challenge").Category);
        Assert.Equal("Timeout", MetadataSyncFailureCatalog.Classify("Failed", "Amane timeout; 代理模式: System").Category);
        Assert.Equal("FieldUnsupported", MetadataSyncFailureCatalog.Classify("NoResult", "当前来源不支持所请求字段：Rating").Category);

        await SeedMovieAsync(1, "MISS-404");
        await ConfigureProvidersAsync(metaTubeEnabled: true, javBusEnabled: false);
        var metaTubeHttp = new FakeHttpClientFactory(_ => NotFound());
        MetadataSyncExecutor executor = CreateExecutor(metaTubeHttp, new FakeHttpClientFactory(_ => NotFound()));

        MetadataSyncLaunchResult failedLaunch = await executor.EnqueueAsync(1, "Manual", overwrite: false, "MetaTube");
        await RunSyncTaskAsync(executor, failedLaunch.TaskId);

        MovieDetailDto? detailAfterFail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(detailAfterFail?.LastSyncFailure);
        Assert.Equal("NotFound", detailAfterFail.LastSyncFailure!.Category);
        Assert.Equal("查无此片", detailAfterFail.LastSyncFailure.Label);

        IReadOnlyList<TaskDto> tasks = await ProductReader.ReadTasksAsync(Database, 10);
        TaskDto failedTask = Assert.Single(tasks, t => t.Id == failedLaunch.TaskId);
        Assert.Equal("NotFound", failedTask.FailureCategory);
        Assert.Equal("查无此片", failedTask.FailureLabel);

        var okMetaTubeHttp = new FakeHttpClientFactory(request => {
            if (request.RequestUri!.AbsolutePath.Contains("search"))
                return JsonOk("""{"data":[{"provider":"FANZA","id":"ok-1","number":"MISS-404","title":"Found Later"}]}""");
            return JsonOk("""{"data":{"provider":"FANZA","id":"ok-1","number":"MISS-404","title":"Found Later"}}""");
        });
        MetadataSyncExecutor okExecutor = CreateExecutor(okMetaTubeHttp, new FakeHttpClientFactory(_ => NotFound()));
        MetadataSyncLaunchResult okLaunch = await okExecutor.EnqueueAsync(1, "Manual", overwrite: false, "MetaTube");
        await RunSyncTaskAsync(okExecutor, okLaunch.TaskId);

        MovieDetailDto? detailAfterRecovery = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.Null(detailAfterRecovery?.LastSyncFailure);
    }

    [Fact]
    public async Task PlaceholderDetectorRejectsPlaceholderUrlsAndBlank64PxImagesWhileKeepingRealPortraits()
    {
        Assert.True(ActorAvatarPlaceholderDetector.IsPlaceholderUrl("https://cdn.example/imgs/nowprinting.gif"));
        Assert.True(ActorAvatarPlaceholderDetector.IsPlaceholderUrl("https://cdn.example/no_image.jpg?v=1"));
        Assert.False(ActorAvatarPlaceholderDetector.IsPlaceholderUrl("https://cdn.example/actresses/remu.jpg"));

        string solidPath = Path.Combine(root, "solid64.png");
        string portraitPath = Path.Combine(root, "portrait64.png");
        string tinyPath = Path.Combine(root, "tiny8.png");
        await File.WriteAllBytesAsync(solidPath, CreateSolidPng(80, 80, new SKColor(210, 210, 210)));
        await File.WriteAllBytesAsync(portraitPath, CreateVariedPng(80, 80));
        await File.WriteAllBytesAsync(tinyPath, CreateSolidPng(8, 8, new SKColor(210, 210, 210)));

        ImageValidationResult solidValidation = await ImageFileValidator.ValidateAsync(solidPath, "image/png");
        ImageValidationResult portraitValidation = await ImageFileValidator.ValidateAsync(portraitPath, "image/png");
        ImageValidationResult tinyValidation = await ImageFileValidator.ValidateAsync(tinyPath, "image/png");

        Assert.NotNull(await ActorAvatarPlaceholderDetector.DetectPlaceholderImageAsync(solidPath, solidValidation));
        Assert.Null(await ActorAvatarPlaceholderDetector.DetectPlaceholderImageAsync(portraitPath, portraitValidation));
        Assert.Null(await ActorAvatarPlaceholderDetector.DetectPlaceholderImageAsync(tinyPath, tinyValidation));
    }

    [Fact]
    public async Task BatchActorCompletionSkipsNoSourceAndPlaceholderActorsWhileAllowingSingleRefresh()
    {
        await SeedCompleteProfileActorAsync(1, "Actor Placeholder");
        await SeedCompleteProfileActorAsync(2, "Actor NoSource");
        await SeedCompleteProfileActorAsync(3, "Actor Transient");
        await ConfigureActorProvidersAsync(metaTubeEnabled: true);

        byte[] placeholderBytes = CreateSolidPng(96, 96, new SKColor(235, 235, 235));
        byte[] realBytes = CreateVariedPng(96, 96);
        bool retryReturnsReal = false;

        var http = new FakeHttpClientFactory(request => {
            string url = request.RequestUri!.ToString();
            if (url.Contains("v1/actors/search", StringComparison.OrdinalIgnoreCase)) {
                string q = Uri.UnescapeDataString(request.RequestUri.Query);
                if (q.Contains("Actor Placeholder"))
                    return JsonOk("""{"data":[{"id":"p1","name":"Actor Placeholder","provider":"Gfriends","images":["https://img.example/p1.png"]}]}""");
                if (q.Contains("Actor NoSource"))
                    return JsonOk("""{"data":[]}""");
                if (q.Contains("Actor Transient"))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (url.Contains("/v1/actors/Gfriends/p1", StringComparison.OrdinalIgnoreCase)) {
                string img = retryReturnsReal ? "https://img.example/p1-real.png" : "https://img.example/p1.png";
                return JsonOk("{\"data\":{\"id\":\"p1\",\"name\":\"Actor Placeholder\",\"provider\":\"Gfriends\",\"birthday\":\"1995-01-01\",\"height\":160,\"cup_size\":\"C\",\"images\":[\"" + img + "\"]}}");
            }
            if (url.Contains("p1-real.png"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(realBytes) { Headers = { ContentType = new("image/png") } } };
            if (url.Contains("p1.png") || url.Contains("v1/images/primary/Gfriends/p1"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(placeholderBytes) { Headers = { ContentType = new("image/png") } } };
            return NotFound();
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        string mediaStorage = Path.Combine(root, "MediaStorage");
        Directory.CreateDirectory(mediaStorage);
        var importer = new MovieImageImporter(Database, mediaStorage, http);
        var service = new ActorProfileProviderService(
            Database,
            settingsService,
            new MinnanoActorProfileProvider(http, settingsService),
            new WikipediaJpActorProfileProvider(http, settingsService),
            new ActorProfileService(Database),
            importer,
            new JavBusProvider(http),
            new AmaneActorProfileProvider(http, settingsService),
            new MetaTubeActorProfileProvider(http, settingsService));

        await service.CompleteMissingAsync(new(AllActors: true), CancellationToken.None);

        ActorDetailDto? pActor = await ProductReader.ReadActorAsync(Database, 1);
        ActorDetailDto? nActor = await ProductReader.ReadActorAsync(Database, 2);
        ActorDetailDto? tActor = await ProductReader.ReadActorAsync(Database, 3);
        Assert.Equal("InvalidPlaceholder", pActor?.AvatarFetchStatus);
        Assert.Equal("NoSource", nActor?.AvatarFetchStatus);
        Assert.Equal("TransientFailure", tActor?.AvatarFetchStatus);

        // Next batch retries all missing-avatar real actors (no permanent NoSource/InvalidPlaceholder lockout).
        IReadOnlyList<ActorProfileProviderService.ActorProfileTarget> remaining =
            await service.ReadTargetsAsync(new(AllActors: true), CancellationToken.None);
        Assert.Equal(3, remaining.Count);
        Assert.Contains(remaining, r => r.Id == 1);
        Assert.Contains(remaining, r => r.Id == 2);
        Assert.Contains(remaining, r => r.Id == 3);

        // Explicit per-actor refresh bypasses skip memory and downloads the real avatar once available.
        retryReturnsReal = true;
        ActorAvatarRefreshResult refreshed = await service.RefreshActorAvatarAsync(1, CancellationToken.None);
        Assert.True(refreshed.Downloaded);
        Assert.Equal("Ready", refreshed.AvatarFetchStatus);
        Assert.Equal("Ready", (await ProductReader.ReadActorAsync(Database, 1))?.AvatarFetchStatus);
    }

    [Fact]
    public async Task DiagnosticsOverviewReturnsAllSixCardsAndSingleUrlTestRejectsInvalidUrl()
    {
        using var server = new LoopbackDiagnosticsServer();
        await ConfigureProvidersAsync(
            metaTubeEnabled: true,
            javBusEnabled: true,
            metaTubeUrl: server.Url("/metatube/"),
            javBusUrl: server.Url("/javbus/"));
        await ConfigureActorProvidersAsync(
            metaTubeEnabled: true,
            minnanoEnabled: true,
            wikipediaEnabled: true,
            javBusEnabled: true,
            metaTubeUrl: server.Url("/metatube/"),
            minnanoUrl: server.Url("/minnano/"),
            wikipediaUrl: server.Url("/wiki/"),
            javBusUrl: server.Url("/javbus/"));

        var noHttpCalls = new FakeHttpClientFactory(_ => NotFound());
        var settingsService = new MetadataProviderSettingsService(Database);
        var javBus = new JavBusProvider(noHttpCalls);
        var diagnostics = new ProviderDiagnosticsService(
            settingsService,
            new MetaTubeProvider(noHttpCalls),
            javBus,
            new AmaneActorProfileProvider(noHttpCalls, settingsService),
            enableNetworkFiltering: false,
            providerManager: null,
            amaneMovie: new AmaneProvider(noHttpCalls),
            minnanoActors: new MinnanoActorProfileProvider(noHttpCalls, settingsService),
            wikipediaActors: new WikipediaJpActorProfileProvider(noHttpCalls, settingsService),
            ffmpegLocator: new FfmpegLocator(Database, root, searchEnvironmentPath: false),
            ffmpegSettings: new FfmpegPluginSettingsService(Database));

        DiagnosticsOverviewDto overview = await diagnostics.ProbeOverviewAsync(CancellationToken.None);
        Assert.Equal(6, overview.Items.Count);
        Assert.Contains(overview.Items, item => item.Key == "MetaTube" && item.Category == "影片来源" && item.Reachable);
        Assert.DoesNotContain(overview.Items, item => item.Key == "Javinizer");
        ServiceDiagnosticCardDto javBusCard = Assert.Single(overview.Items, item => item.Key == "JavBus");
        Assert.Equal("VerificationBlocked", javBusCard.Status);
        Assert.Equal("需要验证拦截", javBusCard.StatusLabel);
        Assert.Contains(overview.Items, item => item.Key == "Minnano" && item.Category == "演员来源" && item.Reachable);
        Assert.Contains(overview.Items, item => item.Key == "Wikipedia JP" && item.Category == "演员来源" && item.Reachable);
        Assert.Contains(overview.Items, item => item.Key == "FFmpeg" && item.Category == "本地工具");

        ProviderConnectionResult validProbe = await javBus.TestSingleUrlAsync(
            new(server.Url("/")), ProviderNetworkSettingsDto.Default, CancellationToken.None);
        Assert.True(validProbe.Success);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            javBus.TestSingleUrlAsync(new("not-a-url"), ProviderNetworkSettingsDto.Default, CancellationToken.None));
    }

    [Fact]
    public void CandidateNumberSuggesterRestoresMissingAAndMissingFFromCodeAndFilename()
    {
        Assert.Contains(CandidateNumberSuggester.Suggest("VEM-172", "VEM-172", "VEM-172.mp4"), s => s.Code == "VEMA-172");
        Assert.Contains(CandidateNumberSuggester.Suggest("STRS-210", "STRS-210", "STRS-210.mp4"), s => s.Code == "STARS-210");
        Assert.Contains(CandidateNumberSuggester.Suggest("CWD-278", "CWD-278", "CWD-278.mp4"), s => s.Code == "CAWD-278");
        Assert.Contains(CandidateNumberSuggester.Suggest("WNZ-959", "WNZ-959", "WNZ-959.mp4"), s => s.Code == "WANZ-959");
        Assert.Contains(CandidateNumberSuggester.Suggest("OCS-020", "OCS-020", "OCS-020.mp4"), s => s.Code == "FOCS-020");

        IReadOnlyList<SuggestedCodeDto> fromFilename = CandidateNumberSuggester.Suggest(
            "AVAV-77", "AVAV-77", @"X:\downloads\[AVAV-77] CWD-278_HD.mp4");
        Assert.Contains(fromFilename, s => s.Code == "CAWD-278");
        Assert.Contains(fromFilename, s => s.Code == "CWD-278");

        IReadOnlyList<SuggestedCodeDto> simplified = CandidateNumberSuggester.Suggest(
            "865URKN-01402", "865URKN-01402", "865URKN-01402.mp4");
        Assert.Contains(simplified, s => s.Code == "URKN-01402" && s.Kind == "简化");
    }

    [Fact]
    public async Task SearchCandidatesReturnsOriginalFileNameSuggestionsAndCoverPreviewToken()
    {
        await SeedMovieAsync(1, "VEM-172");
        await ConfigureProvidersAsync(metaTubeEnabled: false, javBusEnabled: false);
        await using (SqliteConnection conn = await OpenAsync()) {
            await using var tx = await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAmaneAsync(conn, tx, SettingsDefaults.Amane with { Enabled = true, BaseUrl = "http://127.0.0.1:5800" });
            await tx.CommitAsync();
        }
        new MetadataProviderSettingsService(Database).InvalidateCache();

        var coverStore = new CandidateCoverPreviewStore();
        MetadataSyncExecutor executor = CreateExecutor(new FakeHttpClientFactory(_ => NotFound()), new FakeHttpClientFactory(_ => NotFound()), coverStore);

        MetadataCandidateSearchResult amaneOnlyResult = await executor.SearchCandidatesAsync(1, "VEM-172", null, CancellationToken.None);
        Assert.True(amaneOnlyResult.AmaneEnabled);
        Assert.Equal("VEM-172.mp4", amaneOnlyResult.OriginalFileName);
        Assert.Contains(amaneOnlyResult.SuggestedCodes ?? [], s => s.Code == "VEMA-172");
        Assert.Contains(amaneOnlyResult.Warnings, w => w.Contains("Amane"));

        await ConfigureProvidersAsync(metaTubeEnabled: true, javBusEnabled: false);
        var mtHttp = new FakeHttpClientFactory(request => request.RequestUri!.AbsolutePath.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            ? JsonOk("""{"data":[{"provider":"FANZA","id":"vema-1","number":"VEMA-172","title":"VEMA Title","thumb_url":"https://img.example/vema.jpg"}]}""")
            : NotFound());
        MetadataSyncExecutor mtExecutor = CreateExecutor(mtHttp, new FakeHttpClientFactory(_ => NotFound()), coverStore);

        MetadataCandidateSearchResult found = await mtExecutor.SearchCandidatesAsync(1, "VEMA-172", null, CancellationToken.None);
        MetadataCandidateDto candidate = Assert.Single(found.Candidates);
        Assert.False(string.IsNullOrWhiteSpace(candidate.CoverPreviewToken));
        Assert.True(coverStore.TryResolve(candidate.CoverPreviewToken!, out Uri resolvedUri, out string resolvedSource));
        Assert.Equal("https://img.example/vema.jpg", resolvedUri.ToString());
        Assert.Equal("MetaTube", resolvedSource);
        Assert.False(coverStore.TryResolve("deadbeefdeadbeefdeadbeefdeadbeef", out _, out _));
    }

    [Fact]
    public async Task ManualCandidateUpdatesMovieCodeEvenInNonOverwriteModeAndSupportsAmaneDirectSync()
    {
        await SeedMovieAsync(1, "VEM-172");
        await ConfigureProvidersAsync(metaTubeEnabled: true, javBusEnabled: false);

        var metaTubeHttp = new FakeHttpClientFactory(request => {
            if (request.RequestUri!.AbsolutePath.Equals("/v1/movies/FANZA/vema-172", StringComparison.OrdinalIgnoreCase)) {
                return JsonOk("""{"data":{"provider":"FANZA","id":"vema-172","number":"VEMA-172","title":"Restored VEMA Title","release_date":"2024-01-01"}}""");
            }
            return NotFound();
        });
        MetadataSyncExecutor executor = CreateExecutor(metaTubeHttp, new FakeHttpClientFactory(_ => NotFound()));

        MetadataSyncLaunchResult launched = await executor.EnqueueCandidateAsync(1,
            new("MetaTube", "FANZA", "vema-172", "VEMA-172", Overwrite: false), CancellationToken.None);
        Assert.True(launched.Created);
        await RunSyncTaskAsync(executor, launched.TaskId);

        MovieDetailDto? updated = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(updated);
        Assert.Equal("VEMA-172", updated!.Code);
        Assert.Equal("Restored VEMA Title", updated.Title);

        await SeedMovieAsync(2, "FC-4719763");
        await using (SqliteConnection conn = await OpenAsync()) {
            await using var tx = await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAmaneAsync(conn, tx, SettingsDefaults.Amane with { Enabled = true, BaseUrl = "http://127.0.0.1:5800", ApiToken = "" });
            await tx.CommitAsync();
        }
        new MetadataProviderSettingsService(Database).InvalidateCache();

        var amaneHttp = new FakeHttpClientFactory(request => {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/tasks")
                return JsonOk("""{"id":77,"type":"scrape","status":"done","payload":{"number":"FC2-PPV-4719763"},"result":{"type":"scrape","metadata_id":88,"outcomes":[{"site":"fc2club","outcome":"ok"}]}}""");
            if (request.RequestUri!.AbsolutePath == "/api/metadata/88")
                return JsonOk("""{"metadata":{"id":88,"number":"FC2-PPV-4719763","title":"Amane FC2 Candidate Title","raw":{"fc2club":{"number":"4719763"}}}}""");
            return NotFound();
        });
        MetadataSyncExecutor amaneExecutor = CreateExecutor(amaneHttp, new FakeHttpClientFactory(_ => NotFound()));
        MetadataSyncLaunchResult amaneLaunched = await amaneExecutor.EnqueueCandidateAsync(2,
            new("Amane", "Amane", "FC2-PPV-4719763", "FC-4719763", Overwrite: true), CancellationToken.None);
        Assert.True(amaneLaunched.Created);
        await RunSyncTaskAsync(amaneExecutor, amaneLaunched.TaskId);

        MovieDetailDto? amaneMovie = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 2);
        Assert.NotNull(amaneMovie);
        Assert.Equal("FC2-PPV-4719763", amaneMovie!.Code);
        Assert.Equal("Amane FC2 Candidate Title", amaneMovie.Title);
    }

    private MetadataSyncExecutor CreateExecutor(IHttpClientFactory metaTubeHttp, IHttpClientFactory javBusHttp, CandidateCoverPreviewStore? coverPreviews = null)
    {
        var settings = new MetadataProviderSettingsService(Database);
        var metaTube = new MetaTubeProvider(metaTubeHttp);
        var javBus = new JavBusProvider(javBusHttp);
        var amane = new AmaneProvider(metaTubeHttp);
        var extractor = new MovieNumberExtractor(FindMovieNumberRules());
        var composite = new CompositeMetadataProvider(amane, metaTube, javBus, extractor);
        var diagnostics = new ProviderDiagnosticsService(settings, metaTube, javBus, enableNetworkFiltering: false);
        var mediaStorage = Path.Combine(root, "MediaStorage");
        Directory.CreateDirectory(mediaStorage);
        var resolver = new MediaStoragePathResolver(Database, mediaStorage);
        return new MetadataSyncExecutor(
            Database,
            resolver,
            settings,
            diagnostics,
            composite,
            new MetadataWriteService(Database),
            new ImageDownloadService(metaTubeHttp),
            new NfoService(Database, resolver),
            new TaskLogService(Database),
            movieNumberExtractor: extractor,
            autoSyncFailures: new MetadataAutoSyncFailureService(Database),
            coverPreviews: coverPreviews);
    }

    private async Task SeedMovieAsync(long id, string code)
    {
        await using SqliteConnection conn = await OpenAsync();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(conn, "INSERT OR IGNORE INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,IsFolder,CreatedAt,UpdatedAt) VALUES(1,'Std',1,0,'Standard',0,$at,$at)", ("$at", at));
        await ExecuteAsync(conn, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$code,0,0,'pending','Test',$at,$at)", ("$id", id), ("$code", code), ("$at", at));
        string path = $"Z:\\Videos\\{code}.mp4";
        await ExecuteAsync(conn, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($movie,1,$path,$path,$name,'Video','Local',1,'Present',$at,$at)",
            ("$movie", id), ("$path", path), ("$name", $"{code}.mp4"), ("$at", at));
    }

    private async Task SeedCompleteProfileActorAsync(long id, string name)
    {
        await using SqliteConnection conn = await OpenAsync();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(conn, """
            INSERT INTO Actors(Id,Name,NormalizedName,BirthDate,HeightCm,Cup,Description,CreatedAt,UpdatedAt)
            VALUES($id,$name,$norm,'1995-01-01',160,'C','Bio',$at,$at)
            """, ("$id", id), ("$name", name), ("$norm", name.ToUpperInvariant()), ("$at", at));
    }

    private async Task RunSyncTaskAsync(MetadataSyncExecutor executor, long taskId)
    {
        await executor.StartAsync(CancellationToken.None);
        try {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline) {
                await using SqliteConnection conn = await OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
                cmd.Parameters.AddWithValue("$id", taskId);
                string? status = Convert.ToString(await cmd.ExecuteScalarAsync());
                if (status is "Completed" or "CompletedWithWarnings" or "CompletedWithErrors" or "Failed" or "NoResult" or "Blocked" or "Cancelled")
                    return;
                await Task.Delay(50);
            }
            throw new TimeoutException($"Task {taskId} did not finish in time.");
        } finally {
            await executor.StopAsync(CancellationToken.None);
        }
    }

    private async Task ConfigureProvidersAsync(
        bool metaTubeEnabled,
        bool javBusEnabled,
        string metaTubeUrl = "http://127.0.0.1:8080/",
        string javBusUrl = "https://www.javbus.com/")
    {
        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new(metaTubeEnabled, metaTubeUrl, 15, true, false, false, false));
        await settings.SaveJavBusAsync(new(javBusEnabled, 3, javBusUrl, 15, 0, "", true, true, []));
        await using SqliteConnection conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await MetadataProviderSettingsService.StoreNetworkAsync(conn, tx, ProviderNetworkSettingsDto.Default);
        await tx.CommitAsync();
        settings.InvalidateCache();
    }

    private async Task ConfigureActorProvidersAsync(
        bool metaTubeEnabled,
        bool minnanoEnabled = false,
        bool wikipediaEnabled = false,
        bool javBusEnabled = false,
        string metaTubeUrl = "http://127.0.0.1:8080/",
        string? minnanoUrl = null,
        string? wikipediaUrl = null,
        string javBusUrl = "https://www.javbus.com/")
    {
        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new(metaTubeEnabled, metaTubeUrl, 15, true, false, false, false));
        await settings.SaveJavBusAsync(new(javBusEnabled, 3, javBusUrl, 15, 0, "", true, true, []));
        await using SqliteConnection conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await MetadataProviderSettingsService.StoreAmaneAsync(conn, tx, SettingsDefaults.Amane with { Enabled = false });
        await MetadataProviderSettingsService.StoreWebAsync(conn, tx, "minnano",
            SettingsDefaults.Minnano with { Enabled = minnanoEnabled, BaseUrl = minnanoUrl ?? SettingsDefaults.Minnano.BaseUrl });
        await MetadataProviderSettingsService.StoreWebAsync(conn, tx, "wikipediaJp",
            SettingsDefaults.WikipediaJp with { Enabled = wikipediaEnabled, BaseUrl = wikipediaUrl ?? SettingsDefaults.WikipediaJp.BaseUrl });
        await MetadataProviderSettingsService.StoreNetworkAsync(conn, tx, ProviderNetworkSettingsDto.Default);
        await tx.CommitAsync();
        settings.InvalidateCache();
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json");
    }

    private sealed class LoopbackDiagnosticsServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly int port;

        public LoopbackDiagnosticsServer()
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = Task.Run(AcceptAsync);
        }

        public string Url(string path) => $"http://127.0.0.1:{port}{path}";

        private async Task AcceptAsync()
        {
            while (!cts.IsCancellationRequested) {
                TcpClient? client = null;
                try {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = HandleAsync(client);
                } catch (OperationCanceledException) {
                    client?.Dispose();
                    break;
                } catch {
                    client?.Dispose();
                }
            }
        }

        private static async Task HandleAsync(TcpClient client)
        {
            using TcpClient owned = client;
            await using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? requestLine = await reader.ReadLineAsync();
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }

            string path = requestLine?.Split(' ', 3) is { Length: >= 2 } parts ? parts[1] : "/";
            (string contentType, string body) = path switch {
                var p when p.Contains("/javbus", StringComparison.OrdinalIgnoreCase) =>
                    ("text/html; charset=utf-8", "<html><body>driver-verify</body></html>"),
                var p when p.Contains("/minnano", StringComparison.OrdinalIgnoreCase) || p.Contains("/wiki", StringComparison.OrdinalIgnoreCase) =>
                    ("text/html; charset=utf-8", "<html><body>ok</body></html>"),
                var p when p.Contains("/metatube", StringComparison.OrdinalIgnoreCase) =>
                    ("application/json", "{}"),
                _ => ("text/html; charset=utf-8", "<html><body><a href=\"/ABC-123\">ABC-123</a></body></html>")
            };

            byte[] payload = Encoding.UTF8.GetBytes(body);
            string headers = $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes);
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
        }

        public void Dispose()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { acceptLoop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            cts.Dispose();
        }
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        return conn;
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql, params (string Name, object? Value)[] values)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("not found") };

    private static byte[] CreateSolidPng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(color);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] CreateVariedPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)((x * 3) % 255), (byte)((y * 5) % 255), (byte)(((x + y) * 7) % 255)));
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FakeHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(handler), disposeHandler: true);
        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(responder(request));
        }
    }
}
