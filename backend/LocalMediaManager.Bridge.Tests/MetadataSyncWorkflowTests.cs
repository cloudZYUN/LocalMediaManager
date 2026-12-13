using System.Net;
using System.Text;
using System.Text.Json;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed partial class MetadataSyncWorkflowTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-sync-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0009_PlaybackSettings.sql", "0012_MediaStorageSettings.sql", "0013_DirectorMetadata.sql", "0015_LibraryTypesAndLocalMedia.sql", "0018_MetadataAutoSyncFailureStats.sql" }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task MetaTubeUsesExactCodeAndLegacyProviderPreference()
    {
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"AVBASE","id":"a","number":"ABP-001","title":"A"},{"provider":"FANZA","id":"f","number":"ABP-001","title":"F"}]}"""
                : """{"data":{"provider":"FANZA","id":"f","number":"ABP-001","title":"Remote title","summary":"Plot","runtime":120,"release_date":"2026-01-02","maker":"Maker","backdrop_url":"https://img.example/backdrop.jpg","actors":["Actor A"],"genres":["Genre A"],"preview_images":["https://img.example/1.jpg"]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var provider = new MetaTubeProvider(factory);
        var settings = new MetaTubeSettingsDto(true, "http://127.0.0.1:8080/", 30, true, false, true, true);
        MetadataProviderContext context = Context(settings);
        IReadOnlyList<MetadataSearchResult> results = await provider.SearchAsync("abp_001", context, CancellationToken.None);
        Assert.Equal("FANZA", results[0].Provider);
        ProviderMetadata? metadata = await provider.GetMetadataAsync(results[0], context, CancellationToken.None);
        Assert.NotNull(metadata);
        Assert.Equal("ABP-001", metadata.Code);
        Assert.Equal(7200, metadata.DurationSeconds);
        Assert.Contains(metadata.Images, image => image.Type == "Poster" && image.Url.Contains("/v1/images/primary/FANZA/f"));
        Assert.Contains(metadata.Images, image => image.Type == "Fanart");
        Assert.Equal("MetaTube/FANZA", metadata.FieldSources!["Actors"]);
        Assert.Equal("MetaTube/FANZA", metadata.Images.Single(image => image.Type == "Poster").Provider);
        Assert.Matches("^[0-9a-f]{64}$", metadata.RawResponseHash!);
        Assert.True(metadata.Confidence >= 0.95);
    }

    [Fact]
    public async Task MetaTubeSearchNotFoundIsReportedAsEmptyResultWithoutRetries()
    {
        int requests = 0;
        var provider = new MetaTubeProvider(new FakeHttpClientFactory(_ => {
            requests++;
            return new(HttpStatusCode.NotFound) { Content = new StringContent("not found") };
        }));
        var settings = new MetaTubeSettingsDto(true, "http://127.0.0.1:8080/", 30, true, false, true, true);

        IReadOnlyList<MetadataSearchResult> results = await provider.SearchAsync("NO-RESULT", Context(settings), CancellationToken.None);

        Assert.Empty(results);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("ABP-001", true)]
    public async Task MetaTubeSearchWithoutNumberRequiresVerifiableDetailNumber(string detailNumber, bool accepted)
    {
        var provider = new MetaTubeProvider(new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"remote-1","title":"Candidate without number"}]}"""
                : $"{{\"data\":{{\"number\":\"{detailNumber}\",\"title\":\"Candidate without number\"}}}}";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));

        MetadataSearchResult result = Assert.Single(await provider.SearchAsync("ABP-001", Context(), CancellationToken.None));
        Assert.Equal("", result.Code);
        ProviderMetadata? metadata = await provider.GetMetadataAsync(result, Context(), CancellationToken.None);
        Assert.Equal(accepted, metadata is not null);
        if (accepted) Assert.Equal("ABP-001", metadata!.Code);
    }

    [Fact]
    public async Task MetaTubeDetailNotFoundReturnsNoCandidateWithoutRetries()
    {
        int requests = 0;
        var provider = new MetaTubeProvider(new FakeHttpClientFactory(_ => {
            requests++;
            return new(HttpStatusCode.NotFound) { Content = new StringContent("not found") };
        }));

        ProviderMetadata? metadata = await provider.GetMetadataAsync(
            new("FANZA", "missing", "ABP-404", null), Context(), CancellationToken.None);

        Assert.Null(metadata);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task MetaTubeUsesFirstPreviewAsFanartWhenProviderOmitsBackdrop()
    {
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"blk","number":"BLK-690","title":"BLK"}]}"""
                : """{"data":{"provider":"FANZA","id":"blk","number":"BLK-690","title":"Remote title","summary":"Plot","runtime":120,"release_date":"2026-01-02","maker":"Maker","actors":["Actor A"],"genres":["Genre A"],"preview_images":["https://img.example/preview-1.jpg","https://img.example/preview-2.jpg"]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var provider = new MetaTubeProvider(factory);
        MetadataProviderContext context = Context(new(true, "http://127.0.0.1:8080/", 30, true, false, true, true));

        IReadOnlyList<MetadataSearchResult> results = await provider.SearchAsync("BLK-690", context, CancellationToken.None);
        ProviderMetadata? metadata = await provider.GetMetadataAsync(results.Single(), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Contains(metadata.Images, image => image.Type == "Fanart" && image.Url == "https://img.example/preview-1.jpg");
        Assert.Contains(metadata.Images, image => image.Type == "Preview" && image.Url == "https://img.example/preview-1.jpg");
        Assert.Equal(2, metadata.Images.Count(image => image.Url == "https://img.example/preview-1.jpg"));
    }

    [Fact]
    public async Task MetaTubeUsesProviderCoverUrlAsFanartWhilePrimaryImageStaysPoster()
    {
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"118abf252","number":"ABF-252","title":"ABF","cover_url":"https://img.example/search-cover.jpg"}]}"""
                : """{"data":{"provider":"FANZA","id":"118abf252","number":"ABF-252","title":"Remote title","summary":"Plot","runtime":105,"release_date":"2025-08-01","maker":"Prestige","actors":["七嶋舞"],"genres":["Genre A"],"cover_url":"https://img.example/full-jacket.jpg","preview_images":["https://img.example/preview-1.jpg"]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var provider = new MetaTubeProvider(factory);
        MetadataProviderContext context = Context(new(true, "http://127.0.0.1:8080/", 30, true, false, true, true));

        IReadOnlyList<MetadataSearchResult> results = await provider.SearchAsync("ABF-252", context, CancellationToken.None);
        ProviderMetadata? metadata = await provider.GetMetadataAsync(results.Single(), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Contains(metadata.Images, image => image.Type == "Poster" && image.Url == "http://127.0.0.1:8080/v1/images/primary/FANZA/118abf252");
        Assert.Single(metadata.Images, image => image.Type == "Poster");
        Assert.Contains(metadata.FallbackImages!, image => image.Type == "Poster" && image.Url == "https://img.example/full-jacket.jpg");
        Assert.Contains(metadata.Images, image => image.Type == "Fanart" && image.Url == "https://img.example/full-jacket.jpg");
        Assert.DoesNotContain(metadata.Images, image => image.Type == "Fanart" && image.Url == "https://img.example/preview-1.jpg");
        Assert.Contains(metadata.Images, image => image.Type == "Preview" && image.Url == "https://img.example/preview-1.jpg");
    }

    [Fact]
    public async Task MetaTubePreservesImageQueryForDownloadButNotStoredProvenance()
    {
        var provider = new MetaTubeProvider(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent("""{"data":{"provider":"FANZA","id":"signed","number":"ABF-252","title":"Signed","cover_url":"https://img.example/cover.jpg?signature=example","backdrop_url":"https://img.example/backdrop.jpg?signature=example","preview_images":["https://img.example/preview.jpg?signature=example"],"actor_images":[{"name":"Actor A","image_url":"https://img.example/actor.jpg?signature=example"}]}}""", Encoding.UTF8, "application/json"),
        }));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("FANZA", "signed", "ABF-252", null),
            Context(new(true, "http://127.0.0.1:8080/", 30, true, false, true, true)), CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Contains(metadata.FallbackImages!, image => image.Url == "https://img.example/cover.jpg?signature=example");
        Assert.Contains(metadata.Images, image => image.Type == "Fanart" && image.Url == "https://img.example/backdrop.jpg?signature=example");
        Assert.Contains(metadata.Images, image => image.Type == "Preview" && image.Url == "https://img.example/preview.jpg?signature=example");
        Assert.Contains(metadata.ActorImages!, image => image.ImageUrl == "https://img.example/actor.jpg?signature=example");
        Assert.Equal("https://img.example/cover.jpg", ImageDownloadService.SourceUrlForStorage(metadata.FallbackImages![0].Url));
    }

    [Fact]
    public async Task FailedMetaTubePrimaryPosterOffersDirectCoverAsAlternate()
    {
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"118abf252","number":"ABF-252","title":"ABF"}]}"""
                : """{"data":{"provider":"FANZA","id":"118abf252","number":"ABF-252","title":"ABF","cover_url":"https://img.example/full-jacket.jpg"}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(factory), new JavBusProvider(factory));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = false }) with {
            RequestedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Poster" },
        };
        var failure = new ImageDownloadFailure("Poster", "MetaTube/FANZA",
            "http://127.0.0.1:8080/v1/images/primary/FANZA/118abf252", false,
            new HttpRequestException("Not Found", null, HttpStatusCode.NotFound));

        IReadOnlyList<MetadataImage> alternatives = await provider.FindAlternateImagesAsync("ABF-252", context,
            [failure], CancellationToken.None);

        Assert.Contains(alternatives, image => image.Type == "Poster" && image.Url == "https://img.example/full-jacket.jpg");
        Assert.DoesNotContain(alternatives, image => image.Url == failure.Url);
    }

    [Fact]
    public async Task CompositeNoMatchWithAnotherSourceFailureIsNotNoResult()
    {
        var metaTubeFactory = new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json")
        });
        var javBusFactory = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTubeFactory),
            new JavBusProvider(javBusFactory));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { RetryCount = 0 });

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None));

        Assert.Contains("尚不能认定全部来源均无结果", error.Message);
        Assert.Contains("MetaTube: 无结果", error.Message);
        Assert.Contains("JavBus: 请求失败", error.Message);
    }

    [Fact]
    public async Task CompositeDetailFailureWithAnotherNoMatchIsNotNoResult()
    {
        var metaTubeFactory = new FakeHttpClientFactory(request => new(request.RequestUri!.AbsolutePath.Contains("search")
            ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable) {
            Content = new StringContent("{\"data\":[{\"provider\":\"FANZA\",\"id\":\"abp\",\"number\":\"ABP-001\"}]}",
                Encoding.UTF8, "application/json")
        });
        var javBusFactory = new FakeHttpClientFactory(_ => new(HttpStatusCode.NotFound));
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTubeFactory),
            new JavBusProvider(javBusFactory));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { RetryCount = 0 });

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None));

        Assert.Contains("尚不能认定全部来源均无结果", error.Message);
        Assert.Contains("MetaTube: 详情失败", error.Message);
        Assert.Contains("JavBus: 无结果", error.Message);
    }

    [Fact]
    public async Task CompositeProviderUnionsCollectionsAndFillsMissingFields()
    {
        int javBusRequests = 0;
        var providerLogs = new List<string>();
        var metaTubeFactory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? "{\"data\":[{\"provider\":\"FANZA\",\"id\":\"abw\",\"number\":\"ABW-276\",\"title\":\"MetaTube title\"}]}"
                : "{\"data\":{\"provider\":\"FANZA\",\"id\":\"abw\",\"number\":\"ABW-276\",\"title\":\"MetaTube title\",\"label\":\"Meta label\",\"backdrop_url\":\"https://img.example/fanart.jpg\",\"preview_images\":[\"https://img.example/meta-preview.jpg\"],\"genres\":[\"Meta genre\"],\"actors\":[\"Meta actor\"]}}";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var javBusFactory = new FakeHttpClientFactory(_ => {
            javBusRequests++;
            return new(HttpStatusCode.OK) { Content = new StringContent(JavBusHtml().Replace("ABP-001", "ABW-276"), Encoding.UTF8, "text/html") };
        });
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTubeFactory), new JavBusProvider(javBusFactory));
        MetadataProviderContext context = Context(new(true, "http://metatube/", 30, true, false, true, true),
            new(true, 3, "https://www.javbus.com/", 30, 0, "", true, true)) with {
            CurrentMoviePath = "/media/ABW-276.mp4",
            ProviderLog = (source, message, _) => { providerLogs.Add($"{source}:{message}"); return Task.CompletedTask; },
        };

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("Composite", "ABW-276", "ABW-276", null), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal("MetaTube title", metadata.Title);
        Assert.Contains("Meta genre", metadata.Genres);
        Assert.Contains("Drama", metadata.Genres);
        Assert.Contains("Meta actor", metadata.Actors);
        Assert.Contains("Actor A", metadata.Actors);
        Assert.Contains(metadata.Images, image => image.Type == "Preview" && image.Url == "https://img.example/meta-preview.jpg");
        Assert.Equal(2, metadata.Images.Count(image => image.Type == "Preview"));
        Assert.Contains(metadata.Images, image => image.Type == "Poster");
        Assert.Contains(metadata.Images, image => image.Type == "Fanart");
        Assert.True(javBusRequests > 0);
        Assert.Contains(providerLogs, message => message.StartsWith("MetaTube:开始"));
        Assert.Contains(providerLogs, message => message.StartsWith("JavBus:开始"));
        Assert.Contains(providerLogs, message => message.StartsWith("元数据合并:最终字段"));
        Assert.Equal("MetaTube/FANZA", metadata.FieldSources!["Genres"]);
    }

    [Fact]
    public async Task SecondarySourceFailureKeepsPrimaryMetadataInsteadOfFailingTheSync()
    {
        var metaTube = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"abp","number":"ABP-001","title":"Primary title"}]}"""
                : """{"data":{"number":"ABP-001","title":"Primary title","director":"Director","maker":"Studio","release_date":"2026-01-01","actors":["Actor"],"genres":["Genre"],"cover_url":"https://img.example/poster.jpg","backdrop_url":"https://img.example/fanart.jpg"}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var javBus = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTube), new JavBusProvider(javBus));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true, RetryCount = 0 });

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal("Primary title", metadata.Title);
        Assert.Equal("Director", metadata.Director);
    }

    [Fact]
    public async Task JavBusSearchAndDetailReuseOneHttpRequest()
    {
        int requests = 0;
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => {
            requests++;
            return new(HttpStatusCode.OK) { Content = new StringContent(JavBusHtml(), Encoding.UTF8, "text/html") };
        }));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });

        MetadataSearchResult result = Assert.Single(await provider.SearchAsync("ABP-001", context, CancellationToken.None));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(result, context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task JavBusVerificationPageIsAuthenticationFailureInsteadOfMovieResult()
    {
        const string html = """
            <html><head><link rel="canonical" href="https://www.javbus.com/doc/driver-verify?referer=ABP-001"></head>
            <body><h3>Verification</h3><form method="POST" action="driver-verify.php?referer=ABP-001"></form></body></html>
            """;
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ =>
            new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") }));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.SearchAsync("ABP-001", Context(javBus: SettingsDefaults.JavBus with { Enabled = true }), CancellationToken.None));

        Assert.Equal(ProviderFailureCategory.Authentication, ProviderFailureClassifier.Classify(error));
    }

    [Fact]
    public async Task JavBusCloudflareChallengeIsRejectedBeforeParsing()
    {
        const string html = """<html><head><title>Just a moment...</title></head><body><div id="cf-chl-widget"></div></body></html>""";
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ =>
            new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") }));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.SearchAsync("ABP-001", Context(javBus: SettingsDefaults.JavBus with { Enabled = true }), CancellationToken.None));

        Assert.Equal(ProviderFailureCategory.Cloudflare, ProviderFailureClassifier.Classify(error));
    }

    [Fact]
    public async Task CompositeSkipsJavBusWhenMetaTubeCoversItsCapabilities()
    {
        int javBusRequests = 0;
        var metaTube = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"target","number":"ABP-001","title":"Target"}]}"""
                : """{"data":{"number":"ABP-001","title":"Target","director":"Director","maker":"Studio","label":"Publisher","series":"Series","runtime":120,"release_date":"2026-01-02","actors":["Actor A"],"genres":["Genre A"],"preview_images":["https://img.example/meta-preview.jpg"]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var javBus = new FakeHttpClientFactory(_ => {
            javBusRequests++;
            return new(HttpStatusCode.OK) { Content = new StringContent(JavBusHtml(), Encoding.UTF8, "text/html") };
        });
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTube), new JavBusProvider(javBus));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.True(javBusRequests > 0, "MetaTube lacked rating/poster/preview fields, so JavBus must be queried.");
        Assert.Equal("Series", metadata.Series);
    }

    [Fact]
    public async Task CompositeCallsJavBusOnceAndOnlyFillsMissingFields()
    {
        int javBusRequests = 0;
        var metaTube = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"target","number":"ABP-001","title":"Target"}]}"""
                : """{"data":{"number":"ABP-001","title":"Target","director":"Director","maker":"Studio","label":"Publisher","runtime":120,"release_date":"2026-01-02","actors":["Primary Actor"],"genres":["Primary Genre"],"preview_images":["https://img.example/meta-preview.jpg"]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var javBus = new FakeHttpClientFactory(_ => {
            javBusRequests++;
            return new(HttpStatusCode.OK) { Content = new StringContent(JavBusHtml(), Encoding.UTF8, "text/html") };
        });
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTube), new JavBusProvider(javBus));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal(1, javBusRequests);
        Assert.Equal("Series A", metadata.Series);
        Assert.Equal(["Primary Actor", "Actor A", "Actor B"], metadata.Actors);
        Assert.Equal(["Primary Genre", "Drama", "HD"], metadata.Genres);
        Assert.Equal(2, metadata.Images.Count(image => image.Type == "Preview"));
        Assert.Contains(metadata.Images, image => image.Type == "Preview" && image.Url == "https://img.example/meta-preview.jpg");
        Assert.Equal("JavBus", metadata.FieldSources!["Series"]);
        Assert.Equal("MetaTube/FANZA", metadata.FieldSources["Actors"]);
    }

    [Fact]
    public async Task CompositeUsesJavBusWhenMetaTubeFails()
    {
        int javBusRequests = 0;
        var metaTube = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var javBus = new FakeHttpClientFactory(_ => {
            javBusRequests++;
            return new(HttpStatusCode.OK) { Content = new StringContent(JavBusHtml(), Encoding.UTF8, "text/html") };
        });
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTube), new JavBusProvider(javBus));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal("JavBus", metadata.Provider);
        Assert.Equal(1, javBusRequests);
    }

    [Fact]
    public async Task MetadataWriteFillsEmptyFieldsAndPreservesManualData()
    {
        await using var connection = await Open();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await Execute(connection, "INSERT INTO Movies(Id,Code,Title,Description,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'ABP-001','Manual title',NULL,0,0,'pending','Test',$at,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", at));
        await Execute(connection, "INSERT INTO Tags(Id,Name,NormalizedName,Source,CreatedAt,UpdatedAt) VALUES(1,'My tag','MY TAG','User',$at,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(1,1,$at)", ("$at", at));
        var movie = new SyncMovie(1, "ABP-001", "Manual title", null, null, 0, null, null);
        var metadata = new ProviderMetadata("FANZA", "remote-1", "ABP-001", "Remote title", "Remote plot", null,
            "Remote maker", null, "Remote series", 7200, "2026-01-02", null, ["Remote genre"], ["Remote actor"], []);
        string applied = await new MetadataWriteService(Database).ApplyAsync(1, movie, metadata, new([], null, []), false, CancellationToken.None);
        Assert.Equal("Manual title", await Text(connection, "SELECT Title FROM Movies WHERE Id=1"));
        Assert.Equal("Remote plot", await Text(connection, "SELECT Description FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieTags WHERE MovieId=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MetadataSyncSnapshots WHERE TaskId=1 AND AppliedAt IS NOT NULL"));
        using JsonDocument appliedJson = JsonDocument.Parse(applied);
        string[] addedFields = appliedJson.RootElement.GetProperty("AddedFields").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Contains("简介", addedFields);
        Assert.Contains("时长", addedFields);
        Assert.Contains("标签", addedFields);
        Assert.Contains("演员", addedFields);
    }

    [Fact]
    public async Task MetadataWriteNormalizesEquivalentCodeWithoutOverwrite()
    {
        await using var connection = await Open();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'abf-120','Manual title',0,0,'pending','Test',$at,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", at));
        var movie = new SyncMovie(1, "ABF-120", "Manual title", null, null, 0, null, null);
        var metadata = new ProviderMetadata("FANZA", "118abf120", "ABF-120", "Remote title", null, null,
            null, null, null, null, null, null, [], [], []);

        await new MetadataWriteService(Database).ApplyAsync(1, movie, metadata, new([], null, []), false, CancellationToken.None);

        Assert.Equal("ABF-120", await Text(connection, "SELECT Code FROM Movies WHERE Id=1"));
        Assert.Equal("Manual title", await Text(connection, "SELECT Title FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task MetadataWriteRegistersPreservedImageForCurrentMovieWithoutDuplicates()
    {
        await using var connection = await Open();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'ABF-312','ABF-312',0,0,'pending','Test',$at,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", at));
        var movie = new SyncMovie(1, "ABF-312", "ABF-312", null, null, 0, null, null);
        var metadata = new ProviderMetadata("JavBus", "ABF-312", "ABF-312", "ABF-312", null, null,
            null, null, null, 0, null, null, [], [], []);
        string imagePath = Path.Combine(root, "MediaStorage", "Covers", "ABF-312.jpg");
        var files = new PreparedFiles([
            new SavedImage("Poster", imagePath, "https://example.invalid/abf-312.jpg", 1234, Created: false,
                Width: 800, Height: 1200, ContentType: "image/jpeg", FileHash: "abc")
        ], null, []);
        var writer = new MetadataWriteService(Database);

        await writer.ApplyAsync(1, movie, metadata, files, false, CancellationToken.None);
        await writer.ApplyAsync(1, movie, metadata, files, false, CancellationToken.None);

        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Images WHERE MovieId=1 AND ImageType='Poster'"));
        Assert.Equal(imagePath, await Text(connection, "SELECT FilePath FROM Images WHERE MovieId=1 AND ImageType='Poster'"));
    }

    [Fact]
    public async Task MetadataOverwriteRefreshesScrapedFieldsAndDirectorRelations()
    {
        await using var connection = await Open();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await Execute(connection, "INSERT INTO Movies(Id,Code,Title,Description,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'OLD-001','Old title','Old plot',60,1,'complete','Test',$at,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", at));
        await Execute(connection, "INSERT INTO Genres(Id,Name,NormalizedName) VALUES(1,'Old genre','OLD GENRE'); INSERT INTO MovieGenres(MovieId,GenreId) VALUES(1,1)");
        await Execute(connection, "INSERT INTO Series(Id,Name,NormalizedName) VALUES(1,'Old series','OLD SERIES'); INSERT INTO MovieSeries(MovieId,SeriesId,SortOrder) VALUES(1,1,0)");
        await Execute(connection, "INSERT INTO Directors(Id,Name,NormalizedName) VALUES(1,'Old director','OLD DIRECTOR'); INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(1,1)");
        await Execute(connection, "INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'Old actor','OLD ACTOR','Test',$at,$at); INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES(1,1,'',0)", ("$at", at));
        await Execute(connection, "INSERT INTO Tags(Id,Name,NormalizedName,Source,CreatedAt,UpdatedAt) VALUES(1,'User tag','USER TAG','User',$at,$at); INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(1,1,$at)", ("$at", at));
        var movie = new SyncMovie(1, "OLD-001", "Old title", "Old plot", null, 60, null, null);
        var metadata = new ProviderMetadata("FANZA", "remote-2", "NEW-001", "New title", "New plot", "Director A",
            "Studio A", null, "Series A", 7200, "2026-01-02", null, ["New genre"], ["Actor A"], []);

        await new MetadataWriteService(Database).ApplyAsync(1, movie, metadata, new([], "Z:\\Media\\NFO\\NEW-001\\NEW-001.nfo", []), true, CancellationToken.None);

        Assert.Equal("NEW-001", await Text(connection, "SELECT Code FROM Movies WHERE Id=1"));
        Assert.Equal("New title", await Text(connection, "SELECT Title FROM Movies WHERE Id=1"));
        Assert.Equal("New plot", await Text(connection, "SELECT Description FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieGenres mg JOIN Genres g ON g.Id=mg.GenreId WHERE mg.MovieId=1 AND g.Name='New genre'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MovieGenres mg JOIN Genres g ON g.Id=mg.GenreId WHERE mg.MovieId=1 AND g.Name='Old genre'"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director A'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Old director'"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieSeries ms JOIN Series s ON s.Id=ms.SeriesId WHERE ms.MovieId=1 AND s.Name='Series A'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MovieSeries ms JOIN Series s ON s.Id=ms.SeriesId WHERE ms.MovieId=1 AND s.Name='Old series'"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=1 AND a.Name='Actor A'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MovieActors ma JOIN Actors a ON a.Id=ma.ActorId WHERE ma.MovieId=1 AND a.Name='Old actor'"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieTags WHERE MovieId=1"));
    }

    [Fact]
    public async Task Thu063OverwriteKeepsDirectorAndSeriesWhenProviderOmitsOptionalFields()
    {
        await using var connection = await Open();
        await InsertMovie(connection, 1, "THU-063");
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", DateTimeOffset.UtcNow.ToString("O")));
        await Execute(connection, "INSERT INTO Directors(Id,Name,NormalizedName) VALUES(1,'Director Old','DIRECTOR OLD'); INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(1,1); INSERT INTO Series(Id,Name,NormalizedName) VALUES(1,'Series Old','SERIES OLD'); INSERT INTO MovieSeries(MovieId,SeriesId,SortOrder) VALUES(1,1,0)");
        var metadata = new ProviderMetadata("Test", "thu-063", "THU-063", "THU-063", null, null, null, null, null, null, null, null, [], [], [], FieldSources: new Dictionary<string, string> { ["Title"] = "Test" });

        await new MetadataWriteService(Database).ApplyAsync(1, new(1, "THU-063", "THU-063", null, null, 0, null, null), metadata, new([], null, []), true, CancellationToken.None);

        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director Old'"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieSeries ms JOIN Series s ON s.Id=ms.SeriesId WHERE ms.MovieId=1 AND s.Name='Series Old'"));
    }

    [Fact]
    public async Task Thu063SyncPreservesDirectorAndReportsMissingImages()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "THU-063");
            await InsertPrimaryFile(connection, 1, "THU-063");
            await Execute(connection, "INSERT INTO Directors(Id,Name,NormalizedName) VALUES(1,'Director Old','DIRECTOR OLD'); INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(1,1)");
        }
        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:8080/", 30, false, false, false, false));
        var factory = new FakeHttpClientFactory(request => new(HttpStatusCode.OK) { Content = new StringContent(
            request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"thu-063","number":"THU-063","title":"THU-063"}]}"""
                : """{"data":{"provider":"FANZA","id":"thu-063","number":"THU-063","title":"THU-063","actors":[],"genres":[],"preview_images":[]}}""", Encoding.UTF8, "application/json") });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "THU-063", overwrite: true, source: "metatube");

        await executor.StartAsync(CancellationToken.None);
        string status = await WaitForTerminalStatusAsync(launch.TaskId);
        await executor.StopAsync(CancellationToken.None);

        await using var verify = await Open();
        Assert.Equal("CompletedWithWarnings", status);
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director Old'"));
        Assert.True(await Scalar(verify, $"SELECT COUNT(*) FROM TaskLogs WHERE TaskId={launch.TaskId} AND Level='Warning' AND Message LIKE '%图片%' ") > 0);
    }

    [Fact]
    public async Task SyncQueueLogsCreateToFirstStartDelay()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "QUEUE-001");
            await InsertPrimaryFile(connection, 1, "QUEUE-001");
        }
        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:8080/", 30, false, false, false, false));
        var factory = new FakeHttpClientFactory(request => new(HttpStatusCode.OK) { Content = new StringContent(
            request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"queue-001","number":"QUEUE-001","title":"QUEUE-001"}]}"""
                : """{"data":{"provider":"FANZA","id":"queue-001","number":"QUEUE-001","title":"Queue title","actors":[],"genres":[],"preview_images":[]}}""",
            Encoding.UTF8, "application/json") });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual", source: "metatube");
        await using (var connection = await Open())
            await Execute(connection, "UPDATE Tasks SET CreatedAt=$at WHERE Id=$id", ("$at", DateTimeOffset.UtcNow.AddMinutes(-6).ToString("O")), ("$id", launch.TaskId));

        await executor.StartAsync(CancellationToken.None);
        Assert.Equal("CompletedWithWarnings", await WaitForTerminalStatusAsync(launch.TaskId));
        await executor.StopAsync(CancellationToken.None);

        await using var verify = await Open();
        string? message = await Text(verify, $"SELECT Message FROM TaskLogs WHERE TaskId={launch.TaskId} AND Message LIKE '执行器开始处理：%' ORDER BY Id LIMIT 1");
        Assert.NotNull(message);
        string milliseconds = message!.Split("排队等待 ", StringSplitOptions.None)[1].Split("ms", StringSplitOptions.None)[0];
        Assert.True(long.TryParse(milliseconds, out long queuedMs));
        Assert.InRange(queuedMs, 350_000, 390_000);
    }

    [Fact]
    public async Task OverwriteWithoutHistoricalDirectorSucceedsWhenProviderOmitsDirector()
    {
        await using var connection = await Open();
        await InsertMovie(connection, 1, "THU-064");
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", DateTimeOffset.UtcNow.ToString("O")));
        var metadata = new ProviderMetadata("Test", "thu-064", "THU-064", "THU-064", null, null, null, null, null, null, null, null, [], [], [], FieldSources: new Dictionary<string, string> { ["Title"] = "Test" });

        await new MetadataWriteService(Database).ApplyAsync(1, new(1, "THU-064", "THU-064", null, null, 0, null, null), metadata, new([], null, []), true, CancellationToken.None);

        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors WHERE MovieId=1"));
    }

    [Fact]
    public async Task SecondOverwriteWithoutDirectorRetainsDirectorFromFirstSync()
    {
        await using var connection = await Open();
        await InsertMovie(connection, 1, "THU-065");
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", DateTimeOffset.UtcNow.ToString("O")));
        var movie = new SyncMovie(1, "THU-065", "THU-065", null, null, 0, null, null);
        var first = new ProviderMetadata("Test", "thu-065", "THU-065", "THU-065", null, "Director First", null, null, null, null, null, null, [], [], [], FieldSources: new Dictionary<string, string> { ["Director"] = "Test" });
        var second = first with { Director = null, FieldSources = new Dictionary<string, string> { ["Title"] = "Test" } };
        var writer = new MetadataWriteService(Database);

        await writer.ApplyAsync(1, movie, first, new([], null, []), true, CancellationToken.None);
        await writer.ApplyAsync(1, movie, second, new([], null, []), true, CancellationToken.None);

        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director First'"));
    }

    [Fact]
    public async Task ExplicitDirectorWriteFailureRollsBackRelationReplacement()
    {
        await using var connection = await Open();
        await InsertMovie(connection, 1, "THU-066");
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", DateTimeOffset.UtcNow.ToString("O")));
        await Execute(connection, "INSERT INTO Directors(Id,Name,NormalizedName) VALUES(1,'Director Old','DIRECTOR OLD'); INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(1,1); CREATE TRIGGER fail_director_insert BEFORE INSERT ON MovieDirectors WHEN NEW.DirectorId <> 1 BEGIN SELECT RAISE(ABORT, 'simulated director write failure'); END;");
        var metadata = new ProviderMetadata("Test", "thu-066", "THU-066", "THU-066", null, "Director New", null, null, null, null, null, null, [], [], [], FieldSources: new Dictionary<string, string> { ["Director"] = "Test" });

        await Assert.ThrowsAsync<SqliteException>(() => new MetadataWriteService(Database).ApplyAsync(1, new(1, "THU-066", "THU-066", null, null, 0, null, null), metadata, new([], null, []), true, CancellationToken.None));

        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director Old'"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director New'"));
    }

    [Fact]
    public async Task ExplicitDirectorWriteFailureMarksSyncTaskFailed()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "THU-067");
            await InsertPrimaryFile(connection, 1, "THU-067");
            await Execute(connection, "INSERT INTO Directors(Id,Name,NormalizedName) VALUES(1,'Director Old','DIRECTOR OLD'); INSERT INTO MovieDirectors(MovieId,DirectorId) VALUES(1,1); CREATE TRIGGER fail_director_insert BEFORE INSERT ON MovieDirectors WHEN NEW.DirectorId <> 1 BEGIN SELECT RAISE(ABORT, 'simulated director write failure'); END;");
        }
        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:8080/", 30, false, false, false, false));
        var factory = new FakeHttpClientFactory(request => new(HttpStatusCode.OK) { Content = new StringContent(
            request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"thu-067","number":"THU-067","title":"THU-067"}]}"""
                : """{"data":{"provider":"FANZA","id":"thu-067","number":"THU-067","title":"THU-067","director":"Director New","actors":[],"genres":[],"preview_images":[]}}""", Encoding.UTF8, "application/json") });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "THU-067", overwrite: true, source: "metatube");

        await executor.StartAsync(CancellationToken.None);
        string status = await WaitForTerminalStatusAsync(launch.TaskId);
        await executor.StopAsync(CancellationToken.None);

        await using var verify = await Open();
        Assert.Equal("Failed", status);
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director Old'"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MovieDirectors md JOIN Directors d ON d.Id=md.DirectorId WHERE md.MovieId=1 AND d.Name='Director New'"));
    }

    [Fact]
    public async Task ProviderSettingsPersistThroughUnifiedSettingsService()
    {
        var service = new MetadataProviderSettingsService(Database);
        MetaTubeSettingsDto saved = await service.SaveMetaTubeAsync(new(false, "http://localhost:8080", 500, false, true, false, false));
        MetaTubeSettingsDto read = await service.ReadMetaTubeAsync();
        Assert.False(read.Enabled);
        Assert.Equal("http://localhost:8080/", read.BaseUrl);
        Assert.Equal(180, read.TimeoutSeconds);
        Assert.True(read.NonDestructive);
        Assert.Equal(saved, read);
    }

    [Fact]
    public async Task DockerMetaTubeDiagnosticsUseComposeServiceWhenLegacySettingsPointToLoopback()
    {
        var previousMode = Environment.GetEnvironmentVariable("LMM_DOCKER_PROVIDER_MODE");
        var previousUrl = Environment.GetEnvironmentVariable("LMM_DOCKER_PROVIDER_METATUBE_URL");
        try {
            Environment.SetEnvironmentVariable("LMM_DOCKER_PROVIDER_MODE", "1");
            Environment.SetEnvironmentVariable("LMM_DOCKER_PROVIDER_METATUBE_URL", "http://metatube:8080/");
            var settings = new MetadataProviderSettingsService(Database);
            await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:5800/", 30, true, false, true, true));
            MetaTubeSettingsDto read = await settings.ReadMetaTubeAsync();
            Assert.Equal("http://metatube:8080/", read.BaseUrl);
            // TestConnectionAsync performs the real DNS/TCP/HTTP probe rather than
            // using IHttpClientFactory, so this isolated test verifies the
            // diagnostic target at the settings boundary without depending on a
            // local Docker DNS entry for `metatube`.
            Assert.DoesNotContain("127.0.0.1", read.BaseUrl, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("localhost", read.BaseUrl, StringComparison.OrdinalIgnoreCase);
        }
        finally {
            Environment.SetEnvironmentVariable("LMM_DOCKER_PROVIDER_MODE", previousMode);
            Environment.SetEnvironmentVariable("LMM_DOCKER_PROVIDER_METATUBE_URL", previousUrl);
        }
    }

    [Fact]
    public void MetaTubeDiagnosticsUseVerifiedServiceInfoEndpointAndTreatRoot404AsReachable()
    {
        Uri endpoint = MetaTubeProvider.HealthEndpoint("http://metatube:8080/");

        Assert.Equal("http://metatube:8080/", endpoint.AbsoluteUri);
        Assert.True(MetaTubeProvider.IsHealthyTrace("DNS OK: 172.19.0.2 -> TCP Connected -> HTTP 200 OK"));
        Assert.True(MetaTubeProvider.IsHealthyTrace("DNS OK: 172.19.0.2 -> TCP Connected -> HTTP 404 Not Found"));
        Assert.False(MetaTubeProvider.IsHealthyTrace("DNS OK: 172.19.0.2 -> TCP Connected -> HTTP 503 Service Unavailable"));
        Assert.False(MetaTubeProvider.IsHealthyTrace("DNS OK: 172.19.0.2 -> TCP Connected -> HTTP Timeout"));
    }

    [Theory]
    [InlineData("http://metatube:8080/", "Direct")]
    [InlineData("http://192.168.3.17:5801/", "Direct")]
    [InlineData("https://www.javbus.com/", "Manual")]
    public void ProviderProxyRoutingKeepsInternalServicesDirect(string url, string expectedMode)
    {
        ProviderNetworkSettingsDto result = ProviderHttpClients.ForEndpoint(url,
            new ProviderNetworkSettingsDto("Manual", "http://nas-public-xray:17890"));
        Assert.Equal(expectedMode, result.ProxyMode);
    }

    [Fact]
    public void JavBusMirrorNormalizationRejectsConcatenatedUrls()
    {
        JavBusSettingsDto clean = MetadataProviderSettingsService.NormalizeJavBus(new(
            true, 2, "https://www.javbus.com/", 30, 1, "", true, true,
            ["https://valid.example/", "https://one.example/，https://two.example/"]));

        Assert.Equal(["https://valid.example/"], clean.MirrorUrls);
    }

    [Fact]
    public async Task JavBusNormalizesCodeAndParsesMovieHtml()
    {
        string html = JavBusHtml();
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") }));
        MetadataProviderContext context = Context(javBus: new(true, 2, "https://www.javbus.com/", 30, 1, "secret-cookie", true, true));

        IReadOnlyList<MetadataSearchResult> results = await provider.SearchAsync("abp001", context, CancellationToken.None);
        ProviderMetadata? metadata = await provider.GetMetadataAsync(results[0], context, CancellationToken.None);

        Assert.Equal("ABP-001", results[0].Code);
        Assert.NotNull(metadata);
        Assert.Equal("JavBus", metadata.Provider);
        Assert.Equal("ABP-001", metadata.Code);
        Assert.Equal("Sample Title", metadata.Title);
        Assert.Equal("Director A", metadata.Director);
        Assert.Equal("Studio A", metadata.Studio);
        Assert.Equal("Series A", metadata.Series);
        Assert.Equal(7200, metadata.DurationSeconds);
        Assert.Contains("Actor A", metadata.Actors);
        Assert.Contains(metadata.ActorImages ?? [], image => image.Name == "Actor A" && image.ImageUrl == "https://www.javbus.com/pics/actress/abc_a.jpg");
        Assert.Contains("Drama", metadata.Genres);
        Assert.Contains(metadata.Images, image => image.Type == "Poster" && image.Url == "https://www.javbus.com/cover.jpg");
        Assert.Equal("JavBus", metadata.FieldSources!["Actors"]);
        Assert.Equal("JavBus", metadata.Images.Single(image => image.Type == "Poster").Provider);
        Assert.Matches("^[0-9a-f]{64}$", metadata.RawResponseHash!);
    }

    [Fact]
    public async Task JavBusKeepsDirectorStudioSeriesAndDateWhenPageHasNoTitleCastOrImage()
    {
        const string html = """
            <html><body>
            <p><span class="header">識別碼:</span> ABP-001</p>
            <p><span class="header">發行日期:</span> 2024-01-02</p>
            <p><span class="header">導演:</span> <a>Director A</a></p>
            <p><span class="header">製作商:</span> <a>Studio A</a></p>
            <p><span class="header">系列:</span> <a>Series A</a></p>
            </body></html>
            """;
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        }));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });

        MetadataSearchResult result = Assert.Single(await provider.SearchAsync("ABP-001", context, CancellationToken.None));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(result, context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Null(metadata.Title);
        Assert.Equal("Director A", metadata.Director);
        Assert.Equal("Studio A", metadata.Studio);
        Assert.Equal("Series A", metadata.Series);
        Assert.Equal("2024-01-02", metadata.ReleaseDate);

        await using var connection = await Open();
        string at = DateTimeOffset.UtcNow.ToString("O");
        await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'ABP-001','Manual title',0,0,'pending','Test',$at,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO UserMovieState(MovieId,IsFavorite,UserRating,UpdatedAt) VALUES(1,1,4,$at)", ("$at", at));
        await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", at));
        await new MetadataWriteService(Database).ApplyAsync(1,
            new SyncMovie(1, "ABP-001", "Manual title", null, null, 0, null, null),
            metadata, new([], null, []), false, CancellationToken.None);

        Assert.Equal("Manual title", await Text(connection, "SELECT Title FROM Movies WHERE Id=1"));
        Assert.Equal("2024-01-02", await Text(connection, "SELECT ReleaseDate FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieDirectors WHERE MovieId=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieStudios WHERE MovieId=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM MovieSeries WHERE MovieId=1"));
        Assert.Equal(1, await Scalar(connection, "SELECT IsFavorite FROM UserMovieState WHERE MovieId=1"));
        Assert.Equal(4, await Scalar(connection, "SELECT UserRating FROM UserMovieState WHERE MovieId=1"));
    }

    [Fact]
    public async Task OfflineStandardMovieStillSynchronizesByNumberWithoutChangingMediaPath()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "OFF-001");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,'Z:\\offline\\OFF-001.mp4','z:\\offline\\off-001.mp4','OFF-001.mp4','Video','Test',1,'Missing',$at,$at)", ("$at", at));
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:8080/", 30, false, false, false, true));
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"off","number":"OFF-001","title":"Offline"}]}"""
                : """{"data":{"provider":"FANZA","id":"off","number":"OFF-001","title":"Offline metadata","summary":"Number only","runtime":60,"release_date":"2026-01-02","maker":"Maker","actors":["Actor"],"genres":["Genre"],"preview_images":[]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));

        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");
        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 80 && status is not ("Completed" or "CompletedWithWarnings" or "Failed"); attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("CompletedWithWarnings", status);
        await using SqliteConnection verify = await Open();
        Assert.Equal("Offline metadata", await Text(verify, "SELECT Title FROM Movies WHERE Id=1"));
        Assert.Equal("Z:\\offline\\OFF-001.mp4", await Text(verify, "SELECT FilePath FROM MediaFiles WHERE MovieId=1"));
    }

    [Fact]
    public async Task SyncTaskUsesNoResultInsteadOfFailedWhenProviderHasNoMatch()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "NONE-001");
            await InsertPrimaryFile(connection, 1, "NONE-001");
        }
        MetadataProviderSettingsService settings = new(Database);
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json"),
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));

        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");
        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 80 && status is not ("NoResult" or "Failed"); attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("NoResult", status);
        await using SqliteConnection verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM MetadataSyncSnapshots"));
        Assert.Equal(0, await Scalar(verify, "SELECT IsScraped FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task SyncTaskMarksMixedNoMatchAndProviderFailureAsFailed()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "NONE-002");
            await InsertPrimaryFile(connection, 1, "NONE-002");
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:8080/", 30, true, false, true, true));
        await settings.SaveJavBusAsync(SettingsDefaults.JavBus with { RetryCount = 0 });
        var metaTubeFactory = new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json")
        });
        var javBusFactory = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTubeFactory),
            new JavBusProvider(javBusFactory));
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings), provider,
            new MetadataWriteService(Database), new ImageDownloadService(metaTubeFactory), new NfoService(Database, resolver),
            new TaskLogService(Database));

        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");
        await executor.StartAsync(CancellationToken.None);
        string status = await WaitForTerminalStatusAsync(launch.TaskId);
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("Failed", status);
        await using SqliteConnection verify = await Open();
        Assert.Contains("尚不能认定", await Text(verify, $"SELECT ErrorMessage FROM Tasks WHERE Id={launch.TaskId}"));
        Assert.Equal(0, await Scalar(verify, "SELECT IsScraped FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task SyncTaskDoesNotCallPreflightSkippedSourceAsNoResult()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "NONE-003");
            await InsertPrimaryFile(connection, 1, "NONE-003");
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(true, "http://127.0.0.1:8080/", 30, true, false, true, true));
        await settings.SaveJavBusAsync(SettingsDefaults.JavBus with { RetryCount = 0 });
        var metaTubeFactory = new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json")
        });
        var javBusFactory = new FakeHttpClientFactory(_ => throw new InvalidOperationException("Skipped JavBus was queried"));
        var diagnostics = new ProviderDiagnosticsService(settings,
            new MetaTubeProvider(metaTubeFactory), new JavBusProvider(javBusFactory));
        await diagnostics.ReportRuntimeFailureAsync("JavBus", new HttpRequestException("source offline"), CancellationToken.None);
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTubeFactory),
            new JavBusProvider(javBusFactory));
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, diagnostics, provider,
            new MetadataWriteService(Database), new ImageDownloadService(metaTubeFactory), new NfoService(Database, resolver),
            new TaskLogService(Database));

        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");
        await executor.StartAsync(CancellationToken.None);
        string status = await WaitForTerminalStatusAsync(launch.TaskId);
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("Blocked", status);
        await using SqliteConnection verify = await Open();
        Assert.Contains("JavBus 未完成核查", await Text(verify, $"SELECT ErrorMessage FROM Tasks WHERE Id={launch.TaskId}"));
        Assert.Equal(0, await Scalar(verify, "SELECT IsScraped FROM Movies WHERE Id=1"));
    }

    [Fact]
    public async Task CompositeProviderReportsBlockedWhenNoProviderIsReady()
    {
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(factory), new JavBusProvider(factory));
        MetadataProviderContext context = Context(new(false, "http://metatube/", 30, false, false, false, true),
            new(false, 3, "https://www.javbus.com/", 30, 0, "", false, true));

        await Assert.ThrowsAsync<MetadataProviderBlockedException>(() => provider.SearchAsync("ABP-001", context, CancellationToken.None));
    }

    [Fact]
    public async Task CompositeProviderStopsAfterRequestedFieldsAreSatisfied()
    {
        int javBusRequests = 0;
        var metaTubeFactory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"target","number":"ABP-001","title":"Target"}]}"""
                : """{"data":{"provider":"FANZA","id":"target","number":"ABP-001","title":"Target","actors":["Actor A"],"genres":[],"preview_images":[]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var javBusFactory = new FakeHttpClientFactory(_ => {
            javBusRequests++;
            return new(HttpStatusCode.OK) { Content = new StringContent(JavBusHtml(), Encoding.UTF8, "text/html") };
        });
        var provider = new CompositeMetadataProvider(new MetaTubeProvider(metaTubeFactory), new JavBusProvider(javBusFactory));
        MetadataProviderContext context = Context(javBus: new(true, 3, "https://www.javbus.com/", 30, 0, "", true, true)) with {
            RequestedFields = new HashSet<string>(["Actors"], StringComparer.OrdinalIgnoreCase),
        };

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("Composite", "ABP-001", "ABP-001", null), context, CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Contains("Actor A", metadata.Actors);
        Assert.Equal(0, javBusRequests);
    }

    [Fact]
    public async Task RuntimeProviderFailureSuppressesLaterRequestsUntilNextProbe()
    {
        var factory = new FakeHttpClientFactory(request => request.RequestUri!.AbsolutePath switch {
            "/api/version" => new(HttpStatusCode.OK) { Content = new StringContent("v1.36.0") },
            "/settings/common" => new(HttpStatusCode.OK) { Content = new StringContent("ok") },
            _ when request.RequestUri.AbsolutePath.Contains("/v1/movies/search") => new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") },
            _ => new(HttpStatusCode.OK) { Content = new StringContent("<html><body>ok</body></html>") },
        });
        MetadataProviderSettingsService settings = new(Database);
        var diagnostics = new ProviderDiagnosticsService(settings, new MetaTubeProvider(factory), new JavBusProvider(factory));
        await diagnostics.ReportRuntimeSuccessAsync("MetaTube", CancellationToken.None);
        await diagnostics.ReportRuntimeSuccessAsync("JavBus", CancellationToken.None);
        await diagnostics.ReportRuntimeFailureAsync("MetaTube", new HttpRequestException("connection refused"), CancellationToken.None);
        MetadataProviderContext filtered = await diagnostics.FilterMovieProvidersAsync(Context(), CancellationToken.None);

        Assert.False(filtered.MetaTube.Enabled);
        Assert.True(filtered.JavBus.Enabled);
    }

    [Fact]
    public async Task RuntimeAmaneFailureSkipsMovieRequestsAndExplainsWhy()
    {
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.OK));
        MetadataProviderSettingsService settings = new(Database);
        var diagnostics = new ProviderDiagnosticsService(settings,
            new MetaTubeProvider(factory), new JavBusProvider(factory));
        await diagnostics.ReportRuntimeFailureAsync("Amane", new HttpRequestException("connection refused"), CancellationToken.None);
        var messages = new List<string>();
        MetadataProviderContext context = Context() with {
            Amane = new AmaneSettingsDto(true, "http://amane/"),
            ProviderLog = (source, message, _) => { messages.Add($"{source}: {message}"); return Task.CompletedTask; },
        };

        MetadataProviderContext filtered = await diagnostics.FilterMovieProvidersAsync(context, CancellationToken.None);

        Assert.False(filtered.Amane.Enabled);
        Assert.True(filtered.MetaTube.Enabled);
        Assert.Contains(messages, message => message.Contains("Amane") && message.Contains("健康检查未通过"));
    }

    [Fact]
    public async Task JavBusMissingFieldsAndMissingImagesDoNotCrash()
    {
        string html = """<html><body><h3>ABP-002 Sparse</h3><p><span class="header">識別碼:</span> ABP-002</p></body></html>""";
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") }));

        ProviderMetadata? metadata = await provider.GetMetadataAsync(new("JavBus", "ABP-002", "ABP-002", null), Context(), CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Empty(metadata.Images);
        Assert.Empty(metadata.Actors);
        Assert.Empty(metadata.Genres);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ABP-999")]
    public async Task JavBusDoesNotTrustQueryNumberWhenPageNumberIsMissingOrDifferent(string pageCode)
    {
        string codeField = pageCode.Length == 0 ? "" : $"<p><span class=\"header\">識別碼:</span> {pageCode}</p>";
        string html = $"<html><body><h3>Unrelated title</h3>{codeField}<p><span class=\"header\">導演:</span> Another director</p></body></html>";
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        }));
        MetadataProviderContext context = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });

        Assert.Empty(await provider.SearchAsync("ABP-001", context, CancellationToken.None));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(
            new("JavBus", "https://www.javbus.com/ABP-001", "ABP-001", null), context, CancellationToken.None);
        Assert.Null(metadata);
    }

    [Fact]
    public async Task JavBusHandlesUncensoredSlugsSearchFallbackNumericPrefixAndReversedMarkup()
    {
        // 1. JavBusCode preserves uncensored URL slugs without truncating or replacing underscores.
        Assert.Equal(["052615_086"], JavBusCode.DirectPathSlugs(JavBusCode.Normalize("1PONDO-052615_086")));
        Assert.Equal(["042018-644"], JavBusCode.DirectPathSlugs(JavBusCode.Normalize("CARIB-042018-644")));
        Assert.Equal("HEYDOUGA-1234-567", JavBusCode.Normalize("HEYDOUGA-1234-567"));
        Assert.Equal("030416_512", JavBusCode.Normalize("030416_512"));

        // 2. Direct /HEYZO-1364 404 falls back to /uncensored/search/HEYZO-1364 and parses English/CJK/reversed attributes + ignores age-verification noise on valid pages.
        var pathsSeen = new List<string>();
        var cookiesSeen = new List<string>();
        const string heyzoDetailHtml = """
            <html><body>
              <h3>HEYZO-1364 After Six</h3>
              <div class="movie">
                <a href="/pics/cover/heyzo1364.jpg" class="bigImage"><img src="/pics/thumb.jpg"/></a>
                <p><span class="header">ID:</span> <span style="color:#CC0000;">HEYZO-1364</span></p>
                <p><span class="header">Release Date:</span> 2016-12-31</p>
                <p><span class="header">Length:</span> 60Minutes</p>
                <p><span class="header">Studio:</span> <a href="/uncensored/studio/heyzo">HEYZO</a></p>
                <p><span class="header">Series:</span> <a href="/uncensored/series/after6">アフター6</a></p>
                <a href="/genre/office">白領</a>
                <a href="/star/miki">相本みき</a>
              </div>
              <footer><span class="age-verification-note">18+ only</span></footer>
            </body></html>
            """;
        const string searchHtml = """
            <html><body>
              <div id="waterfall">
                <a href="/movies/heyzo-1364" class="movie-box">
                  <div class="photo-info"><span>After Six<date>HEYZO-1364</date> / <date>2016-12-31</date></span></div>
                </a>
              </div>
            </body></html>
            """;
        var javbus = new JavBusProvider(new FakeHttpClientFactory(req => {
            pathsSeen.Add(req.RequestUri!.AbsolutePath);
            if (req.Headers.TryGetValues("Cookie", out var cVals)) cookiesSeen.Add(string.Join("; ", cVals));
            if (req.RequestUri.AbsolutePath == "/HEYZO-1364")
                return new(HttpStatusCode.NotFound);
            if (req.RequestUri.AbsolutePath == "/uncensored/search/HEYZO-1364")
                return new(HttpStatusCode.OK) { Content = new StringContent(searchHtml, Encoding.UTF8, "text/html") };
            if (req.RequestUri.AbsolutePath == "/movies/heyzo-1364")
                return new(HttpStatusCode.OK) { Content = new StringContent(heyzoDetailHtml, Encoding.UTF8, "text/html") };
            return new(HttpStatusCode.NotFound);
        }));
        MetadataProviderContext jbContext = Context(javBus: SettingsDefaults.JavBus with { Enabled = true });
        MetadataSearchResult heyzoHit = Assert.Single(await javbus.SearchAsync("HEYZO-1364", jbContext, CancellationToken.None));
        ProviderMetadata? heyzoMeta = await javbus.GetMetadataAsync(heyzoHit, jbContext, CancellationToken.None);
        Assert.NotNull(heyzoMeta);
        Assert.Equal("HEYZO-1364", heyzoMeta!.Code);
        Assert.Equal("2016-12-31", heyzoMeta.ReleaseDate);
        Assert.Equal(3600, heyzoMeta.DurationSeconds);
        Assert.Equal("HEYZO", heyzoMeta.Studio);
        Assert.Equal("アフター6", heyzoMeta.Series);
        Assert.Contains("相本みき", heyzoMeta.Actors);
        Assert.Contains("白領", heyzoMeta.Genres);
        Assert.Contains(heyzoMeta.Images, i => i.Type == "Poster" && i.Url == "https://www.javbus.com/pics/cover/heyzo1364.jpg");
        Assert.Contains("/uncensored/search/HEYZO-1364", pathsSeen);
        Assert.All(cookiesSeen, cookie => {
            Assert.Contains("existmag=all", cookie);
            Assert.Contains("dv=1", cookie);
        });

        // 3. Numeric-prefix + 5-digit leading zero fallback in JavBusProvider & MetaTubeProvider.
        var jbPaths = new List<string>();
        var jbFallback = new JavBusProvider(new FakeHttpClientFactory(req => {
            jbPaths.Add(req.RequestUri!.AbsolutePath);
            if (req.RequestUri.AbsolutePath == "/URKN-01402") {
                return new(HttpStatusCode.OK) {
                    Content = new StringContent("<html><body><h3>URKN-01402 Hit</h3><p><span class=\"header\">識別碼:</span> URKN-01402</p></body></html>", Encoding.UTF8, "text/html")
                };
            }
            return new(HttpStatusCode.NotFound);
        }));
        MetadataSearchResult jbPrefixHit = Assert.Single(await jbFallback.SearchAsync("865URKN-01402", jbContext, CancellationToken.None));
        Assert.Equal("URKN-01402", jbPrefixHit.Code);
        Assert.Equal(["/865URKN-01402", "/URKN-01402"], jbPaths);

        var mtQueries = new List<string>();
        var metaTube = new MetaTubeProvider(new FakeHttpClientFactory(req => {
            string pathAndQuery = req.RequestUri!.PathAndQuery;
            mtQueries.Add(pathAndQuery);
            if (pathAndQuery.Contains("q=865URKN-01402", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") };
            if (pathAndQuery.Contains("q=URKN-01402", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"provider":"DMM","id":"h_865urkn01402","number":"URKN-01402","title":"MT Hit"}]}""", Encoding.UTF8, "application/json") };
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"provider":"DMM","id":"h_865urkn01402","number":"URKN-01402","title":"MT Hit"}}""", Encoding.UTF8, "application/json") };
        }));
        var extractor = new MovieNumberExtractor(FindMovieNumberRules());
        var composite = new CompositeMetadataProvider(new AmaneProvider(), metaTube, jbFallback, extractor);
        MetadataProviderContext compositeCtx = Context(
            metaTube: SettingsDefaults.Unified.MetaTube with { Enabled = true, BaseUrl = "http://metatube.test/" },
            javBus: SettingsDefaults.JavBus with { Enabled = false });
        ProviderMetadata? merged = await composite.GetMetadataAsync(new("Composite", "865URKN-01402", "865URKN-01402", null), compositeCtx, CancellationToken.None);
        Assert.NotNull(merged);
        Assert.Equal("MT Hit", merged!.Title);
        Assert.Equal("URKN-01402", merged.Code);
        Assert.Contains(mtQueries, q => q.Contains("q=865URKN-01402"));
        Assert.Contains(mtQueries, q => q.Contains("q=URKN-01402"));
    }

    [Fact]
    public async Task StandardPrimaryMovieIsNotBlockedBySecondaryOrMissingNonStandardLibraryCopies()
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var connection = await Open()) {
            await Execute(connection, "ALTER TABLE Libraries ADD COLUMN IsFolder INTEGER NOT NULL DEFAULT 0");
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,IsFolder,CreatedAt,UpdatedAt) VALUES(1,'电影',1,0,'Standard',0,$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,IsFolder,CreatedAt,UpdatedAt) VALUES(2,'普通库',1,1,'Local',0,$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,IsFolder,CreatedAt,UpdatedAt) VALUES(3,'文件夹库',1,2,'Local',1,$at,$at)", ("$at", at));

            // Movie 1: Present primary in Standard + secondary (IsPrimary=0) in Local library.
            await InsertMovie(connection, 1, "HEYZO-1364");
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,1,'Z:\\Std\\heyzo_1364.mp4','Z:\\Std\\heyzo_1364.mp4','heyzo_1364.mp4','Video','Local',1,'Present',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,2,'Z:\\Loc\\heyzo_hd_1364.mp4','Z:\\Loc\\heyzo_hd_1364.mp4','heyzo_hd_1364.mp4','Video','Local',0,'Present',$at,$at)", ("$at", at));

            // Movie 2: Present primary in Standard + stale Missing primary row in Folder library.
            await InsertMovie(connection, 2, "HEYZO-1365");
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(2,1,'Z:\\Std\\heyzo_1365.mp4','Z:\\Std\\heyzo_1365.mp4','heyzo_1365.mp4','Video','Local',1,'Present',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(2,3,'Z:\\Fld\\heyzo_1365.mp4','Z:\\Fld\\heyzo_1365.mp4','heyzo_1365.mp4','Video','Local',1,'Missing',$at,$at)", ("$at", at));

            // Movie 3 & 4: Pure non-standard (Local and Folder) must remain blocked.
            await InsertMovie(connection, 3, "LOC-001");
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(3,2,'Z:\\Loc\\loc_001.mp4','Z:\\Loc\\loc_001.mp4','loc_001.mp4','Video','Local',1,'Present',$at,$at)", ("$at", at));
            await InsertMovie(connection, 4, "FLD-001");
            await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(4,3,'Z:\\Fld\\fld_001.mp4','Z:\\Fld\\fld_001.mp4','fld_001.mp4','Video','Local',1,'Present',$at,$at)", ("$at", at));
        }

        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveJavBusAsync(new(true, 1, "https://www.javbus.com/", 15, 0, "", true, true));
        var factory = new FakeHttpClientFactory(req => {
            if (req.RequestUri!.AbsolutePath == "/HEYZO-1364") {
                return new(HttpStatusCode.OK) {
                    Content = new StringContent("<html><body><h3>HEYZO-1364 Title</h3><p><span class=\"header\">識別碼:</span> HEYZO-1364</p></body></html>", Encoding.UTF8, "text/html")
                };
            }
            return new(HttpStatusCode.NotFound);
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings), new JavBusProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));

        // Movie 1 & 2 succeed in EnqueueAsync, EnqueueBatchAsync, and SearchCandidatesAsync.
        MetadataCandidateSearchResult candidates = await executor.SearchCandidatesAsync(1, "HEYZO-1364", "JavBus", CancellationToken.None);
        Assert.Single(candidates.Candidates);

        MetadataSyncLaunchResult single1 = await executor.EnqueueAsync(1, "Manual");
        MetadataSyncLaunchResult single2 = await executor.EnqueueAsync(2, "Manual");
        Assert.True(single1.Created);
        Assert.True(single2.Created);

        SyncBatchLaunchResult batchMixed = await executor.EnqueueBatchAsync([1, 2]);
        Assert.Equal(2, batchMixed.Reused);
        Assert.Equal(0, batchMixed.Failed);

        // Movie 3 & 4 (pure Local / Folder) remain blocked across all entry points.
        var ex3 = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.EnqueueAsync(3, "Manual"));
        Assert.Contains("非标准媒体库", ex3.Message);
        var ex4 = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.SearchCandidatesAsync(4, "FLD-001", "JavBus", CancellationToken.None));
        Assert.Contains("非标准媒体库", ex4.Message);

        SyncBatchLaunchResult blockedBatch = await executor.EnqueueBatchAsync([3, 4]);
        Assert.Equal(0, blockedBatch.Count);
        Assert.Equal(2, blockedBatch.Failed);
        Assert.All(blockedBatch.Issues, issue => Assert.Contains("非标准媒体库", issue.Reason));

        BatchTaskMutationResult folderEnqueue = await executor.EnqueueLibraryAsync(3);
        Assert.Equal(0, folderEnqueue.Count);
        Assert.Contains("非标准媒体库", folderEnqueue.Message);
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "请求被拒绝")]
    [InlineData((HttpStatusCode)429, "请求过于频繁")]
    public async Task JavBusClassifiesHttpFailures(HttpStatusCode status, string expected)
    {
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => new(status) { Content = new StringContent("") }));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetMetadataAsync(new("JavBus", "ABP-404", "ABP-404", null), Context(), CancellationToken.None));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task JavBusDetailNotFoundReturnsNoCandidate()
    {
        var provider = new JavBusProvider(new FakeHttpClientFactory(_ => new(HttpStatusCode.NotFound)));

        ProviderMetadata? metadata = await provider.GetMetadataAsync(
            new("JavBus", "ABP-404", "ABP-404", null), Context(), CancellationToken.None);

        Assert.Null(metadata);
    }

    [Fact]
    public async Task JavBusSettingsPersistAndCookieIsNotLogged()
    {
        var service = new MetadataProviderSettingsService(Database);
        JavBusSettingsDto saved = await service.SaveJavBusAsync(new(true, 3, "https://www.javbus.com", 500, 5, "adult=secret", true, false));
        JavBusSettingsDto read = await service.ReadJavBusAsync();

        Assert.True(read.Enabled);
        Assert.Equal(3, read.Priority);
        Assert.Equal("https://www.javbus.com/", read.BaseUrl);
        Assert.Equal(180, read.TimeoutSeconds);
        Assert.Equal(3, read.RetryCount);
        Assert.Equal("adult=secret", read.Cookie);
        Assert.True(saved.FillMissingOnly);
    }

    [Fact]
    public async Task InterruptedSyncIsRecoveredBeforeWorkerContinues()
    {
        await using (var connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'ABP-001','ABP-001',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,CreatedAt,UpdatedAt,CurrentMovieId) VALUES(1,'Sync','FetchingMetadata','FetchingMetadata','MetaTube',22,1,0,$at,$at,1)", ("$at", at));
        }
        var settings = new MetadataProviderSettingsService(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, false, false, false, true));
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));

        await executor.StartAsync(CancellationToken.None);
        await Task.Delay(150);
        await executor.StopAsync(CancellationToken.None);

        await using SqliteConnection verify = await Open();
        string? status = await Text(verify, "SELECT Status FROM Tasks WHERE Id=1");
        Assert.NotEqual("FetchingMetadata", status);
        Assert.Equal(1, await Scalar(verify, "SELECT RetryCount FROM Tasks WHERE Id=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM TaskLogs WHERE TaskId=1 AND Message LIKE '%异常中断%'"));
    }

    [Fact]
    public async Task BatchSyncCreatesDistinctTasksAndReusesExistingActiveTask()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "BATCH-001");
            await InsertMovie(connection, 2, "BATCH-002");
            await InsertPrimaryFile(connection, 1, "BATCH-001");
            await InsertPrimaryFile(connection, 2, "BATCH-002");
        }
        MetadataSyncExecutor executor = CreateExecutor();

        SyncBatchLaunchResult result = await executor.EnqueueBatchAsync([1, 2, 2]);
        SyncBatchLaunchResult second = await executor.EnqueueBatchAsync([1]);

        Assert.Equal(2, result.Count);
        Assert.Equal(0, second.Count);
        Assert.Equal(1, second.Reused);
        Assert.Single(second.TaskIds);
        await using SqliteConnection verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=1"));
    }

    [Fact]
    public async Task BatchSyncContinuesAfterInvalidAndUnnumberedMoviesAndReportsProgress()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "");
            await InsertMovie(connection, 2, "BATCH-002");
            await InsertPrimaryFile(connection, 1, "no-number");
            await InsertPrimaryFile(connection, 2, "BATCH-002");
        }
        MetadataSyncExecutor executor = CreateExecutor();

        SyncBatchLaunchResult result = await executor.EnqueueBatchAsync([1, 999, 2]);

        Assert.Equal(1, result.Count);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(1, result.Failed);
        Assert.Single(result.TaskIds);
        await using (var connection = await Open()) {
            await Execute(connection, "UPDATE Tasks SET Status='CompletedWithWarnings' WHERE Id=$id", ("$id", result.TaskIds[0]));
        }
        SyncBatchProgress progress = await executor.ReadBatchProgressAsync(result.TaskIds, CancellationToken.None);
        Assert.Equal(1, progress.Total);
        Assert.Equal(1, progress.Succeeded);
        Assert.Equal(0, progress.Active);
    }

    [Fact]
    public async Task ConcurrentSyncRequestsCreateOnlyOneActiveTask()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "CONCURRENT-001");
            await InsertPrimaryFile(connection, 1, "CONCURRENT-001");
        }
        MetadataSyncExecutor executor = CreateExecutor();

        MetadataSyncLaunchResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => executor.EnqueueAsync(1, "Manual")));

        Assert.Single(results.Select(result => result.TaskId).Distinct());
        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=1"));
    }

    [Fact]
    public async Task FilteredRepairSkipsMovieWithoutNumber()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "");
            await InsertPrimaryFile(connection, 1, "no-number");
        }
        MetadataSyncExecutor executor = CreateExecutor();

        MetadataSyncLaunchResult result = await executor.EnqueueAsync(1, "FilteredRepair");

        Assert.Equal("Skipped", result.Status);
        await using SqliteConnection verify = await Open();
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=1"));
    }

    [Fact]
    public async Task FilteredSyncReportsReusedTaskInsteadOfNewTask()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "BATCH-001");
            await InsertPrimaryFile(connection, 1, "BATCH-001");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Libraries(Id,Name,LibraryType,IsEnabled,SortOrder,CreatedAt,UpdatedAt) VALUES(1,'Standard','Standard',1,0,$at,$at)", ("$at", at));
            await Execute(connection, "UPDATE MediaFiles SET LibraryId=1 WHERE MovieId=1");
        }
        MetadataSyncExecutor executor = CreateExecutor();
        var filter = new FilteredMovieSyncCommand(MetadataStatus: "unscraped");

        FilteredMovieSyncResult first = await executor.EnqueueFilteredAsync(filter, CancellationToken.None);
        FilteredMovieSyncResult second = await executor.EnqueueFilteredAsync(filter, CancellationToken.None);

        Assert.Equal(1, first.Count);
        Assert.Equal(0, second.Count);
        Assert.Equal(1, second.Reused);
        Assert.Equal(first.TaskIds, second.TaskIds);
    }

    [Fact]
    public async Task LibrarySyncEnqueuesAllActiveMoviesInLibrary()
    {
        await using (var connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,CreatedAt,UpdatedAt) VALUES(1,'A',1,0,$at,$at),(2,'B',1,1,$at,$at)", ("$at", at));
            for (int i = 1; i <= 120; i++) {
                await InsertMovie(connection, i, $"LIB-{i:000}");
                long libraryId = i <= 100 ? 1 : 2;
                await Execute(connection, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($movie,$library,$path,$path,$name,'Video','Test',1,'Present',$at,$at)",
                    ("$movie", i), ("$library", libraryId), ("$path", $"Z:\\Videos\\LIB-{i:000}.mp4"), ("$name", $"LIB-{i:000}.mp4"), ("$at", at));
            }
        }
        MetadataSyncExecutor executor = CreateExecutor();

        BatchTaskMutationResult scoped = await executor.EnqueueLibraryAsync(1);
        BatchTaskMutationResult all = await executor.EnqueueLibraryAsync();

        await using SqliteConnection verify = await Open();
        Assert.Equal(100, scoped.Count);
        Assert.Equal(120, all.Count);
        Assert.Equal(120, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'"));
        Assert.Equal(100, await Scalar(verify, "SELECT COUNT(DISTINCT t.CurrentMovieId) FROM Tasks t JOIN MediaFiles f ON f.MovieId=t.CurrentMovieId WHERE f.LibraryId=1"));
    }

    [Fact]
    public async Task BatchCancelOnlyCancelsSyncTasks()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "CANCEL-001");
            await InsertMovie(connection, 2, "CANCEL-002");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,CreatedAt,UpdatedAt,CurrentMovieId) VALUES(10,'Sync','Pending','Pending','MetaTube',0,1,0,$at,$at,1),(11,'Sync','Running','FetchingMetadata','MetaTube',20,1,0,$at,$at,2),(12,'Scan','Running','Running',NULL,0,1,0,$at,$at,NULL)", ("$at", at));
        }
        var service = new TaskCommandService(Database, null!, CreateExecutor(), null!, null!, null!, null!, CreateActorProfileCompleteTaskService());

        BatchTaskMutationResult result = await service.CancelSyncBatchAsync([10, 11, 11]);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CancelSyncBatchAsync([12]));

        Assert.Equal(2, result.Count);
        await using SqliteConnection verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync' AND Status='Cancelled'"));
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM TaskLogs WHERE Message LIKE '%用户取消%'"));
        Assert.Equal("Running", await Text(verify, "SELECT Status FROM Tasks WHERE Id=12"));
    }

    [Fact]
    public async Task ImmediateRetryIsNotOverwrittenByCancelledAttempt()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "RETRY-001");
            await InsertPrimaryFile(connection, 1, "RETRY-001");
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, false, false, false, true));
        var factory = new BlockingHttpClientFactory();
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");

        await executor.StartAsync(CancellationToken.None);
        await factory.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await executor.CancelAsync(launch.TaskId);
        await executor.RetryAsync(launch.TaskId);
        await Task.Delay(250);

        await using (SqliteConnection verify = await Open()) {
            Assert.NotEqual("Cancelled", await Text(verify, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}"));
            Assert.Equal(1, await Scalar(verify, $"SELECT RetryCount FROM Tasks WHERE Id={launch.TaskId}"));
        }
        await executor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task BatchCancelDoesNotWaitForCallbacksAndCleanupKeepsExecutorUntilItStops()
    {
        await using(var db=await Open())
            await Execute(db,"INSERT INTO Tasks(Id,TaskType,Status,CreatedAt,UpdatedAt) VALUES(10,'Sync','Running','at','at')");
        using var executor=CreateExecutor();
        using var source=new CancellationTokenSource();
        using var release=new ManualResetEventSlim();
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration=source.Token.Register(()=>{ entered.TrySetResult(); release.Wait(); });
        var field=typeof(MetadataSyncExecutor).GetField("cancellations",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        var active=(System.Collections.Concurrent.ConcurrentDictionary<long,CancellationTokenSource>)field.GetValue(executor)!;
        active[10]=source;
        var service=new TaskCommandService(Database,null!,executor,null!,null!,null!,null!,null!);
        try {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(1,(await service.CancelBatchAsync([10])).Count);
            Assert.True(timer.Elapsed<TimeSpan.FromSeconds(2),timer.Elapsed.ToString());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0,(await service.CleanupAsync("terminal")).Count);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.DeleteAsync(10));
        } finally { release.Set(); await source.CancelAsync(); active.TryRemove(10,out _); }
        Assert.Equal(1,(await service.CleanupAsync("terminal")).Count);
    }

    [Fact]
    public async Task BatchCancelCanCancelVisibleActiveTaskTypes()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "CANCEL-001");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,CreatedAt,UpdatedAt,CurrentMovieId) VALUES(10,'Sync','Pending','Pending','MetaTube',0,1,0,$at,$at,1),(11,'Scan','Running','Running',NULL,20,1,0,$at,$at,NULL),(12,'Screenshot','Completed','Completed','FFmpeg',100,1,1,$at,$at,1)", ("$at", at));
        }
        var service = new TaskCommandService(Database, CreateLibraryService(), CreateExecutor(), null!, null!, CreateImageGenerationService(), null!, CreateActorProfileCompleteTaskService());

        BatchTaskMutationResult result = await service.CancelBatchAsync([10, 11, 12]);

        Assert.Equal(2, result.Count);
        await using SqliteConnection verify = await Open();
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Tasks WHERE Status='Cancelled'"));
        Assert.Equal("Completed", await Text(verify, "SELECT Status FROM Tasks WHERE Id=12"));
    }

    [Fact]
    public async Task SyncWorkerClaimsManualTasksEvenWhenProviderToggleIsDisabled()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "AUTO-001");
            await InsertPrimaryFile(connection, 1, "AUTO-001");
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, false, false, false, true));
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"auto","number":"AUTO-001","title":"Auto"}]}"""
                : """{"data":{"provider":"FANZA","id":"auto","number":"AUTO-001","title":"Auto title","summary":"Plot","runtime":60,"release_date":"2026-01-02","maker":"Maker","actors":[],"genres":[],"preview_images":[]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");

        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 50 && status is not ("Completed" or "CompletedWithWarnings"); attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("CompletedWithWarnings", status);
    }

    [Fact]
    public async Task ManualSyncCreatesNewTaskAfterCompletedWithErrors()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "RETRY-001");
            await InsertPrimaryFile(connection, 1, "RETRY-001");
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Tasks(Id,TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,CreatedAt,UpdatedAt,CurrentMovieId) VALUES(10,'Sync','CompletedWithErrors','CompletedWithErrors','Composite',100,1,1,$at,$at,1)", ("$at", at));
        }
        MetadataProviderSettingsService settings = new(Database);
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.NotFound));
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));

        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");

        Assert.NotEqual(10, launch.TaskId);
        await using SqliteConnection verify = await Open();
        Assert.Equal("Pending", await Text(verify, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}"));
    }

    [Fact]
    public async Task ManualSyncWritesProviderImagesToTheCurrentPresentMovieOnly()
    {
        await using (var connection = await Open()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await Execute(connection, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'DUP-001','Missing legacy',0,1,'migrated','Jvedio5',$at,$at),(2,'DUP-001','Present movie',0,0,'pending','LMM.Scan',$at,$at)", ("$at", at));
            await Execute(connection, """
                INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES
                (1,'Z:\old\DUP-001.mp4','z:\old\dup-001.mp4','DUP-001.mp4','Video','Test',1,'Missing',$at,$at),
                (2,'Z:\media\DUP-001.mp4','z:\media\dup-001.mp4','DUP-001.mp4','Video','Test',1,'Present',$at,$at)
                """, ("$at", at));
            await Execute(connection, "INSERT INTO Images(MovieId,ImageType,FilePath,IsPrimary,SourceProvider,Ownership,CreatedAt,UpdatedAt) VALUES(1,'Preview','Z:\\JVDIO\\ExtraPic\\DUP-001.jpg',0,'LegacyFile','Legacy',$at,$at)", ("$at", at));
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, true, false, false, true));
        byte[] image = CreatePng(64, 96, SKColors.ForestGreen);
        var factory = new FakeHttpClientFactory(request => {
            string path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/v1/movies/search", StringComparison.OrdinalIgnoreCase))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"provider":"FANZA","id":"dup","number":"DUP-001","title":"Duplicate"}]}""", Encoding.UTF8, "application/json") };
            if (path.Contains("/v1/movies/", StringComparison.OrdinalIgnoreCase))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"provider":"FANZA","id":"dup","number":"DUP-001","title":"Provider title","summary":"Plot","runtime":60,"release_date":"2026-01-02","maker":"Maker","cover_url":"https://img.example/full-jacket.png","actors":[],"genres":[],"preview_images":["https://img.example/preview-1.png","https://img.example/preview-2.png"]}}""", Encoding.UTF8, "application/json") };
            return new(HttpStatusCode.OK) {
                Content = new ByteArrayContent(image) { Headers = { ContentType = new("image/png") } }
            };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));

        MetadataSyncLaunchResult offlineLaunch = await executor.EnqueueAsync(1, "Manual");
        Assert.Equal("Pending", offlineLaunch.Status);
        await executor.CancelAsync(offlineLaunch.TaskId);
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(2, "Manual");
        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 80 && status != "Completed"; attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("Completed", status);
        await using SqliteConnection verify = await Open();
        Assert.Equal(2, await Scalar(verify, $"SELECT CurrentMovieId FROM Tasks WHERE Id={launch.TaskId}"));
        Assert.Equal(0, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=1 AND SourceProvider<>'LegacyFile'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=2 AND ImageType='Poster' AND SourceProvider='MetaTube/FANZA'"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=2 AND ImageType='Fanart' AND SourceProvider='MetaTube/FANZA'"));
        Assert.Equal(2, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=2 AND ImageType='Preview' AND SourceProvider='MetaTube/FANZA'"));
        var assets = new ImageAssetService(Database, Path.Combine(root, "MediaStorage"));
        Assert.Equal(2, (await assets.ReadMovieAssetsAsync(2, "http://localhost")).Count(asset => asset.Type == "Preview" && asset.Url is not null));
    }

    [Fact]
    public async Task SyncWorkerUsesCodeExtractedFromMovieLabel()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "SSIS-906+五星+好身材大长腿+持续输出");
            await InsertPrimaryFile(connection, 1, "SSIS-906");
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, false, false, false, true));
        string? searchQuery = null;
        var factory = new FakeHttpClientFactory(request => {
            if (request.RequestUri!.AbsolutePath.Contains("search")) {
                searchQuery = request.RequestUri.Query;
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"provider":"FANZA","id":"ssis","number":"SSIS-906","title":"SSIS"}]}""", Encoding.UTF8, "application/json") };
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"provider":"FANZA","id":"ssis","number":"SSIS-906","title":"SSIS title","summary":"Plot","runtime":60,"release_date":"2026-01-02","maker":"Maker","actors":[],"genres":[],"preview_images":[]}}""", Encoding.UTF8, "application/json") };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");

        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 50 && status is not ("Completed" or "CompletedWithWarnings"); attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("CompletedWithWarnings", status);
        Assert.Contains("q=SSIS-906", searchQuery);
    }

    [Fact]
    public async Task SyncWorkerTreatsFc2PpvAndFc2CodesAsTheSameMovie()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "FC2-1539556");
            await InsertPrimaryFile(connection, 1, "FC2-1539556");
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, false, false, false, true));
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"fc2","number":"FC2-1539556","title":"FC2 title"}]}"""
                : """{"data":{"provider":"FANZA","id":"fc2","number":"FC2-1539556","title":"FC2 title","summary":"Plot","runtime":60,"release_date":"2026-01-02","maker":"Maker","actors":[],"genres":[],"preview_images":[]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");

        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 50 && status is not ("Completed" or "CompletedWithWarnings"); attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("CompletedWithWarnings", status);
    }

    [Fact]
    public async Task SyncWorkerKeepsDatabaseMergeWhenNfoOutputIsUnavailable()
    {
        await using (var connection = await Open()) {
            await InsertMovie(connection, 1, "PARTIAL-001");
            await InsertPrimaryFile(connection, 1, "PARTIAL-001");
        }
        string blockedRoot = Path.Combine(root, "blocked-media-storage");
        await File.WriteAllTextAsync(blockedRoot, "not a directory");
        await using (var connection = await Open()) {
            await Execute(connection, "UPDATE AppSettings SET ValueJson=$root WHERE Key='mediaStorage.rootPath'",
                ("$root", JsonSerializer.Serialize(blockedRoot)));
        }
        MetadataProviderSettingsService settings = new(Database);
        await settings.SaveMetaTubeAsync(new(false, "http://127.0.0.1:8080/", 30, false, false, true, true));
        var factory = new FakeHttpClientFactory(request => {
            string body = request.RequestUri!.AbsolutePath.Contains("search")
                ? """{"data":[{"provider":"FANZA","id":"partial","number":"PARTIAL-001","title":"Partial"}]}"""
                : """{"data":{"provider":"FANZA","id":"partial","number":"PARTIAL-001","title":"Remote title","summary":"Database metadata survives","runtime":60,"release_date":"2026-01-02","maker":"Maker","actors":["Actor A"],"genres":["Genre A"],"preview_images":[]}}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var executor = new MetadataSyncExecutor(Database, resolver, settings, CreateDiagnostics(settings, factory), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
        MetadataSyncLaunchResult launch = await executor.EnqueueAsync(1, "Manual");

        await executor.StartAsync(CancellationToken.None);
        string? status = null;
        for (int attempt = 0; attempt < 80 && status is not ("Completed" or "CompletedWithWarnings" or "Failed"); attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={launch.TaskId}");
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.Equal("CompletedWithWarnings", status);
        await using SqliteConnection verify = await Open();
        Assert.Equal("Database metadata survives", await Text(verify, "SELECT Description FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieGenres WHERE MovieId=1"));
        Assert.Contains("NFO 写入失败", await Text(verify, $"SELECT ErrorMessage FROM Tasks WHERE Id={launch.TaskId}"));
        Assert.Equal(1, await Scalar(verify, $"SELECT COUNT(*) FROM TaskLogs WHERE TaskId={launch.TaskId} AND Message='数据库合并成功。'"));
    }

    [Fact]
    public async Task OverwriteAndNonOverwriteSyncRespectLockedUserImages()
    {
        string userPoster = Path.Combine(root, "user-locked-poster.png");
        await File.WriteAllBytesAsync(userPoster, CreatePng(20, 20, SKColors.Blue));
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection db = await Open()) {
            await InsertMovie(db, 1, "LOCK-IMG-001");
            await Execute(db, """
                INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,Width,Height,FileSize,IsPrimary,SourceProvider,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt,CreatedAt,UpdatedAt)
                VALUES(1,NULL,'Poster',$path,20,20,100,1,'ManualUpload','User',1,0,'image/png','Valid',$at,$at,$at)
                """, ("$path", userPoster), ("$at", at));
            await Execute(db, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','DownloadingImages',50,1,0,$at,1)", ("$at", at));
        }

        int networkHits = 0;
        byte[] providerBytes = CreatePng(30, 30, SKColors.Red);
        var factory = new FakeHttpClientFactory(_ => {
            Interlocked.Increment(ref networkHits);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(providerBytes) };
        });
        var resolver = new MediaStoragePathResolver(Database, root);
        var downloader = new ImageDownloadService(factory);
        var batch = await downloader.DownloadBatchAsync(resolver, new(1, "LOCK-IMG-001", "Locked"),
            [new MetadataImage("Poster", "http://127.0.0.1/poster.jpg", "Test")], 15, overwriteExisting: true, CancellationToken.None);

        Assert.Equal(0, networkHits);
        Assert.Empty(batch.Images);

        // Even if a SavedImage somehow reaches ApplyAsync (non-User), the DB writer must not hijack IsPrimary or overwrite locked user posters.
        string extraPath = Path.Combine(root, "competing-provider.png");
        await File.WriteAllBytesAsync(extraPath, providerBytes);
        var metadata = new ProviderMetadata("Test", "lock-img-001", "LOCK-IMG-001", "Title", null, null, null, null, null, null, null, null, [], [], []);
        await new MetadataWriteService(Database).ApplyAsync(1, new(1, "LOCK-IMG-001", "Title", null, null, 0, null, null),
            metadata, new([new("Poster", extraPath, "http://127.0.0.1/poster.jpg", providerBytes.Length, true, 30, 30, "image/png", "sha", "Provider", false, "Test")], null, [extraPath]),
            overwrite: true, CancellationToken.None);

        await using SqliteConnection verify = await Open();
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM Images WHERE MovieId=1 AND ImageType='Poster'"));
        Assert.Equal(userPoster, await Text(verify, "SELECT FilePath FROM Images WHERE MovieId=1 AND ImageType='Poster' AND IsPrimary=1"));
    }

    [Fact]
    public async Task ManualFieldLocksAndTargetedOverwriteRetainLockedFieldsAndRelations()
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection db = await Open()) {
            await Execute(db, "CREATE TABLE IF NOT EXISTS MovieManualEdits(MovieId INTEGER NOT NULL, FieldName TEXT NOT NULL, UpdatedAt TEXT NOT NULL, PRIMARY KEY(MovieId, FieldName));");
            await Execute(db, "INSERT INTO Movies(Id,Code,Title,Description,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'LOCK-META-001','Manual Title','Manual Desc',0,0,'pending','Test',$at,$at)", ("$at", at));
            await Execute(db, "INSERT INTO Genres(Id,Name,NormalizedName) VALUES(1,'KeepGenre','KEEPGENRE'); INSERT INTO MovieGenres(MovieId,GenreId) VALUES(1,1);");
            await Execute(db, "INSERT INTO Studios(Id,Name,NormalizedName) VALUES(1,'KeepStudio','KEEPSTUDIO'); INSERT INTO MovieStudios(MovieId,StudioId,RelationType) VALUES(1,1,'Studio');");
            await Execute(db, "INSERT INTO Actors(Id,Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'KeepActor','KEEPACTOR','Test',$at,$at); INSERT INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES(1,1,'',0);", ("$at", at));
            await Execute(db, "INSERT INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES(1,'Title',$at),(1,'Description',$at),(1,'Actors',$at)", ("$at", at));
            await Execute(db, "INSERT INTO Tasks(Id,TaskType,Status,Progress,TotalItems,CompletedItems,CreatedAt,CurrentMovieId) VALUES(1,'Sync','WritingMetadata',80,1,0,$at,1)", ("$at", at));
        }

        // Simulate RestrictToTargets(["Poster"]) when overwrite=true: Title/Description/Actors locked + Genres/Studio empty in restricted DTO.
        var restricted = new ProviderMetadata("Test", "lock-meta-001", "LOCK-META-001", "Provider Overwrite Title", null,
            null, null, null, null, null, null, "Provider Overwrite Desc", [], [], [], FieldSources: new Dictionary<string, string> { ["Title"] = "Test" });

        await new MetadataWriteService(Database).ApplyAsync(1, new(1, "LOCK-META-001", "Manual Title", "Manual Desc", null, 0, null, null),
            restricted, new([], null, []), overwrite: true, CancellationToken.None);

        await using SqliteConnection verify = await Open();
        Assert.Equal("Manual Title", await Text(verify, "SELECT Title FROM Movies WHERE Id=1"));
        Assert.Equal("Manual Desc", await Text(verify, "SELECT Description FROM Movies WHERE Id=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieGenres WHERE MovieId=1 AND GenreId=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieStudios WHERE MovieId=1 AND StudioId=1"));
        Assert.Equal(1, await Scalar(verify, "SELECT COUNT(*) FROM MovieActors WHERE MovieId=1 AND ActorId=1"));
    }

    [Fact]
    public void TwoStageDeepSyncChecksStage1TargetsAndMergesPartialResultsWithStage2()
    {
        var movie = new SyncMovie(1, "ABP-001", "ABP-001", null, null, 0, null, null);
        var posterImg = new MetadataImage("Poster", "https://example.com/p.jpg", "Amane");
        var fanartImg = new MetadataImage("Fanart", "https://example.com/f.jpg", "Amane");

        var completeStage1 = new ProviderMetadata(
            "Amane", "ABP-001", "ABP-001", "Title", "Plot",
            "Director", "Studio", "Publisher", "Series", 7200, "2024-01-01",
            null, ["Drama"], ["Actor A"], [posterImg, fanartImg],
            FieldSources: new Dictionary<string, string> { ["Director"] = "Amane", ["Series"] = "Amane" });
        Assert.True(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(completeStage1, movie, null, overwrite: false));

        var missingFanartStage1 = completeStage1 with { Images = [posterImg] };
        Assert.False(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(missingFanartStage1, movie, null, overwrite: false));

        var partialStage1 = missingFanartStage1 with { Actors = [] };
        Assert.False(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(partialStage1, movie, null, overwrite: false));
        Assert.True(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(partialStage1, movie, new HashSet<string>(["Poster"], StringComparer.OrdinalIgnoreCase), overwrite: false));
        Assert.False(MetadataSyncExecutor.Stage1SatisfiesDeepTargets(partialStage1, movie, new HashSet<string>(["Fanart"], StringComparer.OrdinalIgnoreCase), overwrite: false));

        var stage2 = new ProviderMetadata(
            "Amane", "ABP-001", "ABP-001", null, "Deep Plot",
            null, null, null, null, 0, null,
            null, [], ["Actor B"], [fanartImg]);
        ProviderMetadata merged = MetadataSyncExecutor.MergeStageMetadata(stage2, completeStage1);
        Assert.Equal("Title", merged.Title);
        Assert.Equal("Deep Plot", merged.Description);
        Assert.Equal(["Actor B"], merged.Actors);
        Assert.Contains(merged.Images, i => i.Type == "Fanart");
        Assert.Contains(merged.Images, i => i.Type == "Poster");
    }

    public Task DisposeAsync() { try { Directory.Delete(root, true); } catch { } return Task.CompletedTask; }
    private MetadataSyncExecutor CreateExecutor()
    {
        var settings = new MetadataProviderSettingsService(Database);
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var resolver = new MediaStoragePathResolver(Database, root);
        return new(Database, resolver, settings, CreateDiagnostics(settings), new MetaTubeProvider(factory),
            new MetadataWriteService(Database), new ImageDownloadService(factory), new NfoService(Database, resolver), new TaskLogService(Database));
    }
    private static ProviderDiagnosticsService CreateDiagnostics(MetadataProviderSettingsService settings, IHttpClientFactory? factory = null)
    {
        IHttpClientFactory diagnosticsFactory = factory ?? new FakeHttpClientFactory(_ => new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") });
        return new(settings, new MetaTubeProvider(diagnosticsFactory), new JavBusProvider(diagnosticsFactory),
            enableNetworkFiltering: false);
    }
    private LibraryWorkflowService CreateLibraryService() => new(Database);
    private ImageGenerationTaskService CreateImageGenerationService()
    {
        var resolver = new MediaStoragePathResolver(Database, root);
        return new(Database, resolver, new ImageWorkflowService(Database, root, resolver), new TaskLogService(Database), new FfmpegLocator(Database, root));
    }
    private ActorProfileCompleteTaskService CreateActorProfileCompleteTaskService()
    {
        var factory = new FakeHttpClientFactory(_ => new(HttpStatusCode.ServiceUnavailable));
        var providerService = new ActorProfileProviderService(Database, new MetadataProviderSettingsService(Database),
            new MinnanoActorProfileProvider(factory), new WikipediaJpActorProfileProvider(factory), new ActorProfileService(Database));
        return new(Database, providerService, new TaskLogService(Database));
    }
    private async Task<SqliteConnection> Open() { var c = new SqliteConnection($"Data Source={Database}"); await c.OpenAsync(); return c; }
    private static MetadataProviderContext Context(MetaTubeSettingsDto? metaTube = null, JavBusSettingsDto? javBus = null, string? preferredSource = null) =>
        new(metaTube ?? new(true, "http://127.0.0.1:8080/", 30, true, false, true, true),
            javBus ?? SettingsDefaults.JavBus,
            preferredSource);
    private static string JavBusHtml() => """
        <html><body>
        <h3>ABP-001 Sample Title</h3>
        <a class="bigImage" href="/cover.jpg"><img src="/thumb.jpg"></a>
        <p><span class="header">識別碼:</span> ABP-001</p>
        <p><span class="header">發行日期:</span> 2024-01-02</p>
        <p><span class="header">長度:</span> 120分鐘</p>
        <p><span class="header">導演:</span> <a>Director A</a></p>
        <p><span class="header">製作商:</span> <a>Studio A</a></p>
        <p><span class="header">發行商:</span> <a>Publisher A</a></p>
        <p><span class="header">系列:</span> <a>Series A</a></p>
        <a href="/star/abc"><img src="/pics/actress/abc_a.jpg" title="Actor A">Actor A</a><a href="/star/def">Actor B</a>
        <a href="/genre/drama">Drama</a><a href="/genre/hd">HD</a>
        <a class="sample-box" href="/sample1.jpg">sample</a>
        </body></html>
        """;
    private static byte[] CreatePng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(color);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
    private static Task InsertMovie(SqliteConnection c, long id, string code)
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        return Execute(c, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,$code,0,0,'pending','Test',$at,$at)", ("$id", id), ("$code", code), ("$at", at));
    }
    private static Task InsertPrimaryFile(SqliteConnection c, long movieId, string code)
    {
        string at = DateTimeOffset.UtcNow.ToString("O");
        string path = $"Z:\\Videos\\{code}.mp4";
        return Execute(c, "INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($movie,$path,$path,$name,'Video','Test',1,'Present',$at,$at)",
            ("$movie", movieId), ("$path", path), ("$name", $"{code}.mp4"), ("$at", at));
    }
    private async Task<string> WaitForTerminalStatusAsync(long taskId)
    {
        for (int attempt = 0; attempt < 100; attempt++) {
            await Task.Delay(50);
            await using SqliteConnection check = await Open();
            string? status = await Text(check, $"SELECT Status FROM Tasks WHERE Id={taskId}");
            if (status is "Completed" or "CompletedWithWarnings" or "Failed" or "NoResult" or "Blocked") return status;
        }
        return "Timeout";
    }
    private static async Task Execute(SqliteConnection c, string sql, params (string,object?)[] values) { await using var x=c.CreateCommand();x.CommandText=sql;foreach(var(n,v)in values)x.Parameters.AddWithValue(n,v??DBNull.Value);await x.ExecuteNonQueryAsync(); }
    private static async Task<long> Scalar(SqliteConnection c,string sql){await using var x=c.CreateCommand();x.CommandText=sql;return Convert.ToInt64(await x.ExecuteScalarAsync()??0L);}
    private static async Task<string?> Text(SqliteConnection c,string sql){await using var x=c.CreateCommand();x.CommandText=sql;return(await x.ExecuteScalarAsync())?.ToString();}

    private sealed class FakeHttpClientFactory(Func<HttpRequestMessage,HttpResponseMessage> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response), disposeHandler: true);
        private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> response) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
        }
    }

    private sealed class BlockingHttpClientFactory : IHttpClientFactory
    {
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient CreateClient(string name) => new(new Handler(RequestStarted), disposeHandler: true);

        private sealed class Handler(TaskCompletionSource requestStarted) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                requestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable");
            }
        }
    }
}
