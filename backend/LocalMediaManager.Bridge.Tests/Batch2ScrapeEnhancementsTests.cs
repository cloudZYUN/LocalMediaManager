using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Batch2ScrapeEnhancementsTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-batch2-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string MediaStorage => Path.Combine(root, "MediaStorage");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(MediaStorage);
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
    public void BrowserProfileHeadersRemainConsistentAndRotateOnBlock()
    {
        DirectScrapeBrowserProfile initial = DirectScrapeBrowserProfiles.ForOrigin("profile-rotate.bus.test");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://profile-rotate.bus.test/ABC-123");
        DirectScrapeBrowserProfiles.ApplyNavigationHeaders(request, request.RequestUri!, "https://profile-rotate.bus.test/");

        Assert.Equal("same-origin", request.Headers.GetValues("Sec-Fetch-Site").Single());
        Assert.Equal("navigate", request.Headers.GetValues("Sec-Fetch-Mode").Single());
        Assert.Equal("document", request.Headers.GetValues("Sec-Fetch-Dest").Single());
        Assert.Contains(initial.SecChUaPlatform, request.Headers.GetValues("Sec-Ch-Ua-Platform"));
        if (initial.UserAgent.Contains("Edg/", StringComparison.Ordinal))
            Assert.Contains("Microsoft Edge", initial.SecChUa);
        else
            Assert.Contains("Google Chrome", initial.SecChUa);

        DirectScrapeBrowserProfile rotated = DirectScrapeBrowserProfiles.RotateForOrigin("profile-rotate.bus.test");
        Assert.NotEqual(initial.UserAgent, rotated.UserAgent);
    }

    [Fact]
    public void ScopedCookieJarEnforcesSameHostNoHttpsDowngradeAndUserPrecedence()
    {
        var jar = new ScopedSessionCookieJar();
        var origin = new Uri("https://www.javbus.com/");
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Set-Cookie", "PHPSESSID=srv-sess; Path=/; HttpOnly");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "existmag=mag; Path=/");
        jar.Capture(origin, response);

        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["existmag"] = "all" };
        string? sameHostHeader = jar.BuildCookieHeader(
            new Uri("https://javbus.com/ABC-123"),
            origin,
            "existmag=userval; age=verified",
            defaults);
        Assert.NotNull(sameHostHeader);
        Assert.Contains("PHPSESSID=srv-sess", sameHostHeader);
        Assert.Contains("existmag=userval", sameHostHeader);
        Assert.Contains("age=verified", sameHostHeader);
        Assert.DoesNotContain("existmag=mag", sameHostHeader);
        Assert.DoesNotContain("existmag=all", sameHostHeader);

        Assert.Null(jar.BuildCookieHeader(new Uri("https://evil.example/ABC-123"), origin, "age=verified", defaults));
        Assert.Null(jar.BuildCookieHeader(new Uri("http://www.javbus.com/ABC-123"), origin, "age=verified", defaults));
    }

    [Fact]
    public async Task JavBusFailoverCoolsBlockedAndRateLimitedMirrorsAndSkipsThemNextSearch()
    {
        int primaryCalls = 0;
        int fallbackCalls = 0;
        var http = new FakeHttpClientFactory(request => {
            string host = request.RequestUri!.Host;
            if (host == "primary.bus.test") {
                primaryCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("<html><body>Just a moment... cf-chl-bypass</body></html>", Encoding.UTF8, "text/html"),
                };
            }
            if (host == "mirror.bus.test") {
                fallbackCalls++;
                string code = request.RequestUri.AbsolutePath.Trim('/');
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent($"""
                        <html><body>
                          <h3>{code} Mirror Title</h3>
                          <p><span class="header">識別碼:</span> {code}</p>
                          <p><span class="header">發行日期:</span> 2025-05-01</p>
                          <a class="bigImage" href="/pics/cover.jpg"><img src="/pics/thumb.jpg"/></a>
                        </body></html>
                        """, Encoding.UTF8, "text/html"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = new JavBusProvider(http);
        var context = new MetadataProviderContext(
            SettingsDefaults.Unified.MetaTube with { Enabled = false },
            new JavBusSettingsDto(true, 1, "https://primary.bus.test/", 15, 0, "", true, true, ["https://mirror.bus.test/"]),
            Network: ProviderNetworkSettingsDto.Default);

        IReadOnlyList<MetadataSearchResult> first = await provider.SearchAsync("ABP-123", context, CancellationToken.None);
        Assert.Single(first);
        Assert.Equal("ABP-123", first[0].Code);
        Assert.Equal("Mirror Title", first[0].Title);
        Assert.Equal(1, primaryCalls);
        Assert.Equal(1, fallbackCalls);

        IReadOnlyList<MirrorHealthItemDto> health = provider.GetDomainHealthSnapshot(context.JavBus);
        MirrorHealthItemDto primaryHealth = Assert.Single(health, item => item.Host == "primary.bus.test");
        Assert.True(primaryHealth.CoolingDown);
        Assert.Equal("Cloudflare", primaryHealth.LastFailureKind);

        // Next search skips cooling-down primary mirror and goes straight to healthy fallback.
        IReadOnlyList<MetadataSearchResult> second = await provider.SearchAsync("ABP-456", context, CancellationToken.None);
        Assert.Single(second);
        Assert.Equal("ABP-456", second[0].Code);
        Assert.Equal(1, primaryCalls);
        Assert.Equal(2, fallbackCalls);

        // HTTP 429 also triggers RateLimited cooldown + immediate failover to secondary mirror.
        int rateCalls = 0;
        var rateHttp = new FakeHttpClientFactory(request => {
            if (request.RequestUri!.Host == "rate.bus.test") {
                rateCalls++;
                var resp = new HttpResponseMessage((HttpStatusCode)429);
                resp.Headers.TryAddWithoutValidation("Retry-After", "60");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("<html><body><h3>SSIS-888 Ok Title</h3><p><span class=\"header\">識別碼:</span> SSIS-888</p></body></html>", Encoding.UTF8, "text/html"),
            };
        });
        var rateProvider = new JavBusProvider(rateHttp);
        var rateContext = new MetadataProviderContext(
            SettingsDefaults.Unified.MetaTube with { Enabled = false },
            new JavBusSettingsDto(true, 1, "https://rate.bus.test/", 15, 1, "", true, true, ["https://ok2.bus.test/"]),
            Network: ProviderNetworkSettingsDto.Default);
        IReadOnlyList<MetadataSearchResult> rateResult = await rateProvider.SearchAsync("SSIS-888", rateContext, CancellationToken.None);
        Assert.Single(rateResult);
        Assert.Equal(1, rateCalls);
        Assert.True(Assert.Single(rateProvider.GetDomainHealthSnapshot(rateContext.JavBus), i => i.Host == "rate.bus.test").CoolingDown);
    }

    [Fact]
    public async Task MdcxAndEmbyNfoParsingSupportsNumMakerLabelSetAndActorThumb()
    {
        string nfoPath = Path.Combine(root, "mdcx-sample.nfo");
        await File.WriteAllTextAsync(nfoPath, """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <movie>
              <title>Sample MDCX Movie</title>
              <originaltitle>Original JP Title</originaltitle>
              <num>ssis-001</num>
              <maker>S1 NO.1 STYLE</maker>
              <label>LabelX</label>
              <ratings>
                <rating name="default" max="10" default="true">
                  <value>8.5</value>
                </rating>
              </ratings>
              <set><name>SeriesA</name></set>
              <tag>ExclusiveTag</tag>
              <genre>Drama</genre>
              <poster>poster.jpg</poster>
              <fanart><thumb>fanart.jpg</thumb></fanart>
              <actor>
                <name>Aoi Tsukasa</name>
                <thumb>https://img.example/aoi.jpg</thumb>
              </actor>
            </movie>
            """, Encoding.UTF8);

        NfoData parsed = await NfoService.ParseAsync(nfoPath);
        Assert.Equal("SSIS-001", parsed.Code);
        Assert.Equal("Sample MDCX Movie", parsed.Title);
        Assert.Equal("Original JP Title", parsed.OriginalTitle);
        Assert.Equal("S1 NO.1 STYLE", parsed.Studio);
        Assert.Equal("LabelX", parsed.Publisher);
        Assert.Equal(8.5, parsed.Rating);
        Assert.Contains("SeriesA", parsed.Series);
        Assert.Contains("ExclusiveTag", parsed.Tags);
        Assert.DoesNotContain("SeriesA", parsed.Tags);
        Assert.Equal("poster.jpg", parsed.PosterPath);
        Assert.Equal("fanart.jpg", parsed.FanartPath);
        Assert.Equal("https://img.example/aoi.jpg", parsed.ActorImagePaths["Aoi Tsukasa"]);
        Assert.Equal("MDCX", await NfoService.DetectFlavorAsync(nfoPath));
    }

    [Fact]
    public async Task SidecarImportReadsDedicatedMdcxAndIsolatesFlatDirectoryWithoutModifyingSource()
    {
        string mediaRoot = Path.Combine(root, "SourceVideos");
        string dedicatedDir = Path.Combine(mediaRoot, "ABC-001");
        string extraDir = Path.Combine(dedicatedDir, "extrafanart");
        string flatDir = Path.Combine(mediaRoot, "flat");
        Directory.CreateDirectory(extraDir);
        Directory.CreateDirectory(flatDir);

        string v1 = Path.Combine(dedicatedDir, "ABC-001.mp4");
        string v2 = Path.Combine(flatDir, "DEF-002.mp4");
        string v3 = Path.Combine(flatDir, "GHI-003.mp4");
        await File.WriteAllBytesAsync(v1, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(v2, [5, 6, 7, 8]);
        await File.WriteAllBytesAsync(v3, [9, 10, 11, 12]);

        string nfo1 = Path.Combine(dedicatedDir, "movie.nfo");
        await File.WriteAllTextAsync(nfo1, """
            <?xml version="1.0" encoding="utf-8"?>
            <movie>
              <num>ABC-001</num>
              <title>MDCX Title One</title>
              <plot>Should not overwrite locked plot</plot>
              <maker>Maker1</maker>
              <genre>Genre1</genre>
              <tag>SidecarTag</tag>
              <actor><name>ActorOne</name></actor>
            </movie>
            """, Encoding.UTF8);
        byte[] posterBytes = CreateVariedPng(80, 120);
        byte[] fanartBytes = CreateVariedPng(160, 90);
        byte[] extraBytes = CreateVariedPng(120, 80);
        await File.WriteAllBytesAsync(Path.Combine(dedicatedDir, "poster.png"), posterBytes);
        await File.WriteAllBytesAsync(Path.Combine(dedicatedDir, "fanart.png"), fanartBytes);
        await File.WriteAllBytesAsync(Path.Combine(extraDir, "shot1.png"), extraBytes);

        // Flat directory has shared generic files (must NEVER be matched by DEF-002 or GHI-003),
        // plus explicit prefix files for DEF-002 only.
        await File.WriteAllTextAsync(Path.Combine(flatDir, "movie.nfo"), """
            <?xml version="1.0" encoding="utf-8"?><movie><num>WRONG-999</num><title>Ambiguous</title></movie>
            """, Encoding.UTF8);
        await File.WriteAllBytesAsync(Path.Combine(flatDir, "poster.png"), posterBytes);
        await File.WriteAllTextAsync(Path.Combine(flatDir, "DEF-002.nfo"), """
            <?xml version="1.0" encoding="utf-8"?>
            <movie><id>DEF-002</id><title>Emby Exact Title</title></movie>
            """, Encoding.UTF8);
        await File.WriteAllBytesAsync(Path.Combine(flatDir, "DEF-002-poster.png"), posterBytes);

        await using (SqliteConnection conn = await OpenAsync()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,IsFolder,CreatedAt,UpdatedAt) VALUES(1,'Std',1,0,'Standard',0,$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Movies(Id,Code,Title,Description,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'ABC-001','ABC-001','用户手写简介',0,0,'pending','Test',$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(2,'DEF-002','DEF-002',0,0,'pending','Test',$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(3,'GHI-003','GHI-003',0,0,'pending','Test',$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,1,$p,$p,'ABC-001.mp4','Video','Local',1,'Present',$at,$at)", ("$p", v1), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(2,1,$p,$p,'DEF-002.mp4','Video','Local',1,'Present',$at,$at)", ("$p", v2), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(3,1,$p,$p,'GHI-003.mp4','Video','Local',1,'Present',$at,$at)", ("$p", v3), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO UserMovieState(MovieId,IsFavorite,HasUserRating,UserRating,UpdatedAt) VALUES(1,1,1,5,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Tags(Name,NormalizedName,Source,CreatedAt,UpdatedAt) VALUES('珍藏','珍藏','User',$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO MovieTags(MovieId,TagId,CreatedAt) VALUES(1,last_insert_rowid(),$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES(1,'Description',$at)", ("$at", at));
        }

        Dictionary<string, string> beforeSnapshot = SnapshotDirectoryHashes(mediaRoot);

        var resolver = new MediaStoragePathResolver(Database, MediaStorage);
        var health = new MetadataHealthAnalysisService(Database, resolver);
        var service = new LocalSidecarImportService(Database, resolver, new MetadataWriteService(Database), health, new TaskLogService(Database));

        SidecarImportPreviewDto preview = await service.PreviewAsync(new(ImportNfo: true, ImportImages: true, ImportExtrafanart: true, OverwriteExisting: false));
        Assert.Equal(3, preview.Counts.ScannedMovies);
        Assert.Equal(2, preview.Counts.ReadyMovies);
        Assert.Equal(1, preview.Counts.SkippedMovies);

        SidecarImportPreviewItemDto m1Preview = Assert.Single(preview.Items, i => i.MovieId == 1);
        Assert.True(m1Preview.DedicatedFolder);
        Assert.Equal("Ready", m1Preview.Status);
        Assert.Equal("MDCX", m1Preview.SourceFlavor);
        Assert.DoesNotContain("简介", m1Preview.WillWriteFields);

        SidecarImportPreviewItemDto m2Preview = Assert.Single(preview.Items, i => i.MovieId == 2);
        Assert.False(m2Preview.DedicatedFolder);
        Assert.Equal("Ready", m2Preview.Status);
        Assert.Equal("Emby / Kodi", m2Preview.SourceFlavor);

        SidecarImportPreviewItemDto m3Preview = Assert.Single(preview.Items, i => i.MovieId == 3);
        Assert.Equal("Skipped", m3Preview.Status);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ExecuteConfirmedAsync(new("bad-token"), CancellationToken.None));

        SidecarImportLaunchResult launch = await service.ExecuteConfirmedAsync(new(preview.ConfirmationToken), CancellationToken.None);
        Assert.True(await service.RunOnePendingForTestsAsync(CancellationToken.None));

        SidecarImportTaskStatusDto status = await service.GetStatusAsync(launch.TaskId);
        Assert.Equal("Completed", status.Status);
        Assert.Equal(2, status.ImportedCount);

        MovieDetailDto? movie1 = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 1);
        Assert.NotNull(movie1);
        Assert.Equal("MDCX Title One", movie1.Title);
        Assert.Equal("用户手写简介", movie1.Description);
        Assert.True(movie1.Favorite);
        Assert.Equal(5, movie1.UserRating);
        Assert.Contains(movie1.Tags, t => t.Name == "珍藏");
        Assert.Contains(movie1.Tags, t => t.Name == "SidecarTag");
        Assert.Contains(movie1.Actors, a => a.Name == "ActorOne");

        MovieDetailDto? movie2 = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 2);
        Assert.Equal("Emby Exact Title", movie2?.Title);

        MovieDetailDto? movie3 = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 3);
        Assert.Equal("GHI-003", movie3?.Title);

        await using (SqliteConnection verifyConn = await OpenAsync()) {
            await using var imgCmd = verifyConn.CreateCommand();
            imgCmd.CommandText = "SELECT FilePath FROM Images WHERE MovieId IN (1,2)";
            await using var reader = await imgCmd.ExecuteReaderAsync();
            var storedPaths = new List<string>();
            while (await reader.ReadAsync()) storedPaths.Add(reader.GetString(0));
            Assert.Equal(4, storedPaths.Count); // Movie 1 Poster+Fanart+Preview + Movie 2 Poster
            foreach (string storedPath in storedPaths) {
                Assert.StartsWith(Path.GetFullPath(MediaStorage), Path.GetFullPath(storedPath), StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(storedPath));
            }

            await using var nfoCmd = verifyConn.CreateCommand();
            nfoCmd.CommandText = "SELECT Ownership, IsLocked, SourceProvider, FilePath FROM NfoDocuments WHERE MovieId=1";
            await using var nfoReader = await nfoCmd.ExecuteReaderAsync();
            Assert.True(await nfoReader.ReadAsync());
            Assert.Equal("User", nfoReader.GetString(0));
            Assert.Equal(1, nfoReader.GetInt64(1));
            Assert.Equal("LocalSidecar", nfoReader.GetString(2));
            string managedNfo = nfoReader.GetString(3);
            Assert.StartsWith(Path.GetFullPath(MediaStorage), Path.GetFullPath(managedNfo), StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(managedNfo));
            Assert.Equal(await File.ReadAllBytesAsync(nfo1), await File.ReadAllBytesAsync(managedNfo));
        }

        // Source video directory must remain 100% untouched.
        Dictionary<string, string> afterSnapshot = SnapshotDirectoryHashes(mediaRoot);
        Assert.Equal(beforeSnapshot, afterSnapshot);
    }

    [Fact]
    public async Task ReadOnlyImportedLibraryEnforcesFullIsolationAndAutoImportsSidecarOnScan()
    {
        string embyRoot = Path.Combine(root, "EmbyLibrary");
        string movieDir = Path.Combine(embyRoot, "SSIS-777");
        Directory.CreateDirectory(movieDir);
        string videoPath = Path.Combine(movieDir, "SSIS-777.mp4");
        string nfoPath = Path.Combine(movieDir, "SSIS-777.nfo");
        string posterPath = Path.Combine(movieDir, "poster.jpg");
        await File.WriteAllBytesAsync(videoPath, new byte[4096]);
        string nfoXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <movie>
              <title>User Edited Emby Title</title>
              <num>SSIS-777</num>
              <!-- user manual comment preserved -->
              <plot>Manual Emby plot</plot>
              <actor><name>Emby Actress</name></actor>
            </movie>
            """;
        await File.WriteAllTextAsync(nfoPath, nfoXml, Encoding.UTF8);
        await File.WriteAllBytesAsync(posterPath, CreateVariedPng(300, 420));

        await using (SqliteConnection conn = await OpenAsync()) {
            await ExecuteAsync(conn, "UPDATE AppSettings SET ValueJson=$json WHERE Key='mediaStorage.rootPath'",
                ("$json", System.Text.Json.JsonSerializer.Serialize(MediaStorage)));
            await ExecuteAsync(conn, "INSERT OR REPLACE INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES('mediaStorage.rootPath',$json,'string',$at)",
                ("$json", System.Text.Json.JsonSerializer.Serialize(MediaStorage)), ("$at", DateTimeOffset.UtcNow.ToString("O")));
        }

        Dictionary<string, string> beforeSnapshot = SnapshotDirectoryHashes(embyRoot);
        var resolver = new MediaStoragePathResolver(Database, MediaStorage);
        var health = new MetadataHealthAnalysisService(Database, resolver);
        var logs = new TaskLogService(Database);
        var sidecar = new LocalSidecarImportService(Database, resolver, new MetadataWriteService(Database), health, logs);
        var libraryService = new LibraryWorkflowService(
            Database,
            onImportedLibraryScanCompleted: (libId, ct) => sidecar.EnqueueAutoImportForLibraryAsync(libId, ct));

        LibraryMutationResult created = await libraryService.CreateLibraryAsync(new(
            "我的只读 Emby 库",
            "已整理资料",
            true,
            [new(embyRoot, IncludeSubfolders: true)],
            LibraryType: nameof(LibraryType.Imported)));

        IReadOnlyList<LibraryDto> libs = await ProductReader.ReadLibrariesAsync(Database);
        LibraryDto importedLib = Assert.Single(libs, l => l.Id == created.Id);
        Assert.Equal("Imported", importedLib.LibraryType);

        // Execute full scan directly and confirm online Sync tasks are NEVER auto-created,
        // while SidecarImport task IS automatically queued and copies both NFO & images to MediaStorage.
        await libraryService.StartAsync(CancellationToken.None);
        bool scanFinished = false;
        try {
            await libraryService.StartScanAsync(created.Id, new(FullScan: true, AutoSync: true));
            for (int i = 0; i < 300; i++) {
                await using SqliteConnection check = await OpenAsync();
                await using var q = check.CreateCommand();
                q.CommandText = "SELECT COUNT(*) FROM Tasks WHERE TaskType='Scan' AND Status IN ('Completed','Failed')";
                if (Convert.ToInt64(await q.ExecuteScalarAsync()) >= 1) {
                    scanFinished = true;
                    break;
                }
                await Task.Delay(100);
            }
        } finally {
            await libraryService.StopAsync(CancellationToken.None);
        }

        Assert.True(scanFinished, "Imported library scan did not finish within timeout.");
        Assert.True(await sidecar.RunOnePendingForTestsAsync(CancellationToken.None));

        long scannedMovieId;
        await using (SqliteConnection verify = await OpenAsync()) {
            await using (var sq = verify.CreateCommand()) {
                sq.CommandText = "SELECT COUNT(*) FROM Tasks WHERE TaskType='Sync'";
                Assert.Equal(0L, Convert.ToInt64(await sq.ExecuteScalarAsync()));
            }
            await using (var mq = verify.CreateCommand()) {
                mq.CommandText = "SELECT Id, Title, NfoPath FROM Movies ORDER BY Id DESC LIMIT 1";
                await using var r = await mq.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                scannedMovieId = r.GetInt64(0);
                Assert.Equal("User Edited Emby Title", r.GetString(1));
                string storedNfo = r.GetString(2);
                Assert.StartsWith(Path.GetFullPath(MediaStorage), Path.GetFullPath(storedNfo), StringComparison.OrdinalIgnoreCase);
                Assert.Contains("user manual comment preserved", await File.ReadAllTextAsync(storedNfo));
            }
        }

        // Organizer & disk delete must both refuse/skip modifying original files in Imported libraries.
        var organizer = new FileOrganizerService(Database, logs);
        OrganizerPreview renamePreview = await organizer.DryRunAsync(new([scannedMovieId], "{code}-{title}", null));
        OrganizerItem blockedRename = Assert.Single(renamePreview.Items);
        Assert.False(blockedRename.Valid);
        Assert.Contains("只读资料库禁止重命名或移动原文件", blockedRename.Conflict);

        var deleteService = new SafeDeleteWorkflowService(Database, new ProductWriter(Database), logs);
        InvalidOperationException mediaDeleteErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            deleteService.PreviewAsync(new([scannedMovieId], "media", DeleteDatabaseInfo: true)));
        Assert.Contains("禁止删除原始磁盘文件", mediaDeleteErr.Message);

        // Metadata-only removal is permitted cleanly and leaves source directory untouched.
        SafeDeletePreview metadataPreview = await deleteService.PreviewAsync(new([scannedMovieId], "metadata", DeleteDatabaseInfo: true));
        Assert.False(metadataPreview.DeletesOriginalMedia);
        Assert.Equal(beforeSnapshot, SnapshotDirectoryHashes(embyRoot));
    }

    [Fact]
    public async Task SidecarImportPromotesTagsToProviderGenresWhenGenreElementsAreAbsent()
    {
        string embyRoot = Path.Combine(root, "EmbyTagsOnly");
        string movieDir = Path.Combine(embyRoot, "IPX-888");
        Directory.CreateDirectory(movieDir);
        string videoPath = Path.Combine(movieDir, "IPX-888.mp4");
        string nfoPath = Path.Combine(movieDir, "IPX-888.nfo");
        await File.WriteAllBytesAsync(videoPath, new byte[4096]);
        await File.WriteAllTextAsync(nfoPath, """
            <?xml version="1.0" encoding="utf-8"?>
            <movie>
              <num>IPX-888</num>
              <title>Emby Tags Only</title>
              <tag>单体作品</tag>
              <tag>丝袜</tag>
              <actor><name>TestActor</name></actor>
            </movie>
            """, Encoding.UTF8);

        await using (SqliteConnection conn = await OpenAsync()) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await ExecuteAsync(conn, "INSERT OR REPLACE INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES('mediaStorage.rootPath',$json,'string',$at)",
                ("$json", System.Text.Json.JsonSerializer.Serialize(MediaStorage)), ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Libraries(Id,Name,IsEnabled,SortOrder,LibraryType,IsFolder,CreatedAt,UpdatedAt) VALUES(21,'EmbyTagsLib',1,0,'Standard',0,$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(91,'IPX-888','IPX-888',0,0,'pending','Test',$at,$at)", ("$at", at));
            await ExecuteAsync(conn, "INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(91,21,$p,$p,'IPX-888.mp4','Video','Local',1,'Present',$at,$at)", ("$p", videoPath), ("$at", at));
        }

        var resolver = new MediaStoragePathResolver(Database, MediaStorage);
        var health = new MetadataHealthAnalysisService(Database, resolver);
        var service = new LocalSidecarImportService(Database, resolver, new MetadataWriteService(Database), health, new TaskLogService(Database));

        SidecarImportPreviewDto preview = await service.PreviewAsync(new(LibraryId: 21, ImportNfo: true, ImportImages: false, OverwriteExisting: false));
        SidecarImportPreviewItemDto item = Assert.Single(preview.Items, i => i.MovieId == 91);
        Assert.Contains("来源标签", item.WillWriteFields);

        SidecarImportLaunchResult launch = await service.ExecuteConfirmedAsync(new(preview.ConfirmationToken), CancellationToken.None);
        Assert.True(await service.RunOnePendingForTestsAsync(CancellationToken.None));

        MovieDetailDto? detail = await ProductReader.ReadMovieAsync(Database, "http://127.0.0.1:47831", 91);
        Assert.NotNull(detail);
        Assert.Contains(detail.Genres, g => g.Name == "单体作品");
        Assert.Contains(detail.Genres, g => g.Name == "丝袜");
        Assert.DoesNotContain(detail.Tags, t => t.Name == "单体作品" || t.Name == "丝袜");

        TaskPageDto taskPage = await ProductReader.ReadTasksPageAsync(Database, 20, 0, "all", "SidecarImport");
        TaskDto taskRow = Assert.Single(taskPage.Items, t => t.Id == launch.TaskId);
        Assert.Equal("EmbyTagsLib", taskRow.Name);
        Assert.Equal("本地 NFO/图片", taskRow.Provider);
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

    private static Dictionary<string, string> SnapshotDirectoryHashes(string directory)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
            string relative = Path.GetRelativePath(directory, file);
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            map[relative] = hash;
        }
        return map;
    }

    private static byte[] CreateVariedPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)((x * 5) % 255), (byte)((y * 7) % 255), (byte)(((x + y) * 11) % 255)));
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FakeHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(responder), disposeHandler: true);
        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(fn(request));
        }
    }
}
