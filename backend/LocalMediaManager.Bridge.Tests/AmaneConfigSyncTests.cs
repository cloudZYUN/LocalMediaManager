using System.Net;
using System.Text;
using System.Text.Json;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class AmaneConfigSyncTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-amane-config-sync-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "test.db");
    private string LegacyDatabase => Path.Combine(root, "legacy.db");
    private string InstallRoot => Path.Combine(root, "install");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(InstallRoot);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] {
            "0001_InitialSchema.sql",
            "0003_UserStateAuditAndRatingMemory.sql",
            "0004_LibraryScanWorkflow.sql",
            "0005_MetadataSyncWorkflow.sql",
            "0006_ImageAssetWorkflow.sql",
            "0007_NfoWorkflow.sql",
            "0008_FileOrganizerWorkflow.sql",
            "0009_PlaybackSettings.sql",
            "0010_DeletedMovieRatings.sql",
            "0011_RemoveRatingRetentionClearSetting.sql",
            "0012_MediaStorageSettings.sql",
            "0013_DirectorMetadata.sql",
            "0015_LibraryTypesAndLocalMedia.sql",
            "0018_MetadataAutoSyncFailureStats.sql",
        }) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
        Directory.CreateDirectory(SettingsDefaults.MediaStorageForEnvironment(InstallRoot, Database).RootPath);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public void CookieParserHandlesFormatsAndRejectsInvalidText()
    {
        (bool emptyValid, Dictionary<string, string> empty) = AmaneCookieParser.Parse("   ");
        Assert.True(emptyValid);
        Assert.Empty(empty);

        (bool standardValid, Dictionary<string, string> standard) = AmaneCookieParser.Parse("Cookie: _jdb_session=abc==; over18=1\ntheme=dark; over18=2");
        Assert.True(standardValid);
        Assert.Equal("abc==", standard["_jdb_session"]);
        Assert.Equal("2", standard["over18"]);
        Assert.Equal("dark", standard["theme"]);

        (bool invalidValid, Dictionary<string, string> invalid) = AmaneCookieParser.Parse("not_a_cookie_pair");
        Assert.False(invalidValid);
        Assert.Empty(invalid);
    }

    [Fact]
    public async Task SyncSiteCookiesSendsExpectedPatchClearsExplicitlyAndRedactsErrors()
    {
        string? capturedMethod = null;
        string? capturedAuth = null;
        string? capturedBody = null;
        var factory = new TestHttpClientFactory(async request => {
            capturedMethod = request.Method.Method;
            capturedAuth = request.Headers.Authorization?.ToString();
            capturedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        var syncService = new AmaneConfigSyncService(Database, factory, settingsService);
        var amane = new AmaneSettingsDto(
            true,
            "http://amane.local:18086/",
            "tok-secret-123",
            120,
            true,
            true,
            3,
            new AmaneSiteCookiesDto(JavDb: "_jdb_session=val=1; over18=1", JavBus: "", Dmm: "bad-no-equals"));

        AmaneCookieSyncResult result = await syncService.SyncSiteCookiesAsync(
            amane,
            ProviderNetworkSettingsDto.Default,
            ["javdb", "javbus", "dmm"]);

        Assert.True(result.Attempted);
        Assert.True(result.Succeeded);
        Assert.Equal("PATCH", capturedMethod);
        Assert.Equal("Bearer tok-secret-123", capturedAuth);
        using JsonDocument doc = JsonDocument.Parse(capturedBody!);
        JsonElement siteConfig = doc.RootElement.GetProperty("scraping").GetProperty("site_config");
        Assert.Equal("val=1", siteConfig.GetProperty("javdb").GetProperty("cookie").GetProperty("_jdb_session").GetString());
        Assert.Empty(siteConfig.GetProperty("javbus").GetProperty("cookie").EnumerateObject());
        Assert.False(siteConfig.TryGetProperty("dmm", out _));
        Assert.Contains("DMM", result.InvalidSites);

        var failingFactory = new TestHttpClientFactory(_ => Task.FromException<HttpResponseMessage>(
            new InvalidOperationException("Boom tok-secret-123 and _jdb_session=val=1")));
        var failService = new AmaneConfigSyncService(Database, failingFactory, settingsService);
        AmaneCookieSyncResult failResult = await failService.SyncSiteCookiesAsync(
            amane, ProviderNetworkSettingsDto.Default, ["javdb"]);
        Assert.False(failResult.Succeeded);
        Assert.DoesNotContain("tok-secret-123", failResult.Message);
        Assert.DoesNotContain("_jdb_session=val=1", failResult.Message);
    }

    [Fact]
    public async Task ReadRemoteCookieStatusReturnsBooleansOnly()
    {
        var factory = new TestHttpClientFactory(_ => Task.FromResult(Json("""
            {
              "scraping": {
                "site_config": {
                  "javdb": { "cookie": { "_jdb_session": "super-secret-cookie" } },
                  "javbus": { "cookie": {} },
                  "fc2": { "cookie": { "age": "1" } }
                }
              }
            }
            """)));
        var syncService = new AmaneConfigSyncService(Database, factory, new MetadataProviderSettingsService(Database));
        AmaneRemoteCookieStatusDto status = await syncService.ReadRemoteCookieStatusAsync(
            new AmaneSettingsDto(true, "http://amane.local:18086/", "tok"),
            ProviderNetworkSettingsDto.Default);

        Assert.True(status.Reachable);
        Assert.True(status.JavDb);
        Assert.False(status.JavBus);
        Assert.False(status.JavLibrary);
        Assert.False(status.Dmm);
        Assert.True(status.Fc2);
    }

    [Fact]
    public async Task DeepSyncScopeExpandsRoutesRaisesTimeoutDefersRestoreForPendingBatchAndRecoversCrash()
    {
        string currentConfigJson = """
            {
              "network": { "timeout": 10, "max_retries": 2 },
              "r18": { "postgres_dsn": "", "data_url": null },
              "scraping": {
                "content_routes": {
                  "censored": ["dmm", "javdb", "javbus", "official"],
                  "fc2": ["javdb", "fc2ppvdb", "fc2", "freejavbt", "airav"],
                  "uncensored": ["javdb", "javbus", "avsox", "1pondo"],
                  "western": ["theporndb", "javdb"]
                },
                "site_config": {
                  "dmm": {}, "javdb": {}, "javbus": {}, "jav321": {}, "javlibrary": {}, "avbase": {},
                  "freejavbt": {}, "airav": {}, "xcity": {}, "mgstage": {}, "official": {}, "r18dev": {},
                  "fc2": {}, "fc2club": {}, "fc2ppvdb": {}, "avsox": {}, "1pondo": {},
                  "theporndb": { "api_token": null }
                }
              }
            }
            """;

        var patches = new List<JsonElement>();
        var factory = new TestHttpClientFactory(async request => {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/config")
                return Json(currentConfigJson);
            if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath == "/api/config") {
                string body = await request.Content!.ReadAsStringAsync();
                patches.Add(JsonDocument.Parse(body).RootElement.Clone());
                return Json("{}");
            }
            throw new InvalidOperationException("Unexpected request");
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAmaneAsync(conn, tx,
                new AmaneSettingsDto(true, "http://amane.local:18086/", "tok"));
            await tx.CommitAsync();
        }
        settingsService.InvalidateCache();

        var syncService = new AmaneConfigSyncService(Database, factory, settingsService);
        var amane = await settingsService.ReadAmaneAsync();

        // Insert one pending DeepRetry task to verify batch anti-thrash defers restore.
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
                VALUES('Sync','Pending','Pending','Auto',0,1,0,'{"MovieId":1,"DeepRetry":true}',$at,$at)
                """;
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        await using (IAsyncDisposable lease1 = await syncService.EnterDeepSyncAsync(amane, ProviderNetworkSettingsDto.Default)) {
            await using (IAsyncDisposable lease2 = await syncService.EnterDeepSyncAsync(amane, ProviderNetworkSettingsDto.Default)) {
                Assert.Single(patches);
            }
            Assert.Single(patches);
        }

        // Still 1 patch because a pending DeepRetry task exists in DB.
        Assert.Single(patches);

        JsonElement expandPatch = patches[0];
        Assert.Equal(25, expandPatch.GetProperty("network").GetProperty("timeout").GetDouble());
        Assert.Equal(1, expandPatch.GetProperty("network").GetProperty("max_retries").GetInt32());
        Assert.Equal(0.5, expandPatch.GetProperty("network").GetProperty("rate_limits").GetProperty("fc2club.top").GetDouble());

        JsonElement routes = expandPatch.GetProperty("scraping").GetProperty("content_routes");
        string[] censored = routes.GetProperty("censored").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains("javlibrary", censored);
        Assert.Contains("jav321", censored);
        Assert.DoesNotContain("r18dev", censored);

        string[] fc2 = routes.GetProperty("fc2").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains("fc2club", fc2);
        Assert.Equal("fc2ppvdb", fc2[^1]); // moved to tail

        string[] uncensored = routes.GetProperty("uncensored").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal("avsox", uncensored[^1]); // moved to tail

        string[] western = routes.GetProperty("western").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.DoesNotContain("theporndb", western);

        // Snapshot is persisted in SQLite.
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$k";
            check.Parameters.AddWithValue("$k", AmaneConfigSyncService.SnapshotAppSettingKey);
            Assert.NotNull(await check.ExecuteScalarAsync());

            // Simulate pending deep tasks completing, then run startup/idle recovery.
            await using var clearTask = conn.CreateCommand();
            clearTask.CommandText = "UPDATE Tasks SET Status='Completed'";
            await clearTask.ExecuteNonQueryAsync();
        }

        var restartedSyncService = new AmaneConfigSyncService(Database, factory, settingsService);
        await restartedSyncService.RestorePendingSnapshotIfAnyAsync();

        Assert.Equal(2, patches.Count);
        JsonElement restorePatch = patches[1];
        Assert.Equal(10, restorePatch.GetProperty("network").GetProperty("timeout").GetDouble());
        Assert.Equal(2, restorePatch.GetProperty("network").GetProperty("max_retries").GetInt32());
        Assert.Empty(restorePatch.GetProperty("network").GetProperty("rate_limits").EnumerateObject());
        Assert.Equal(new[] { "dmm", "javdb", "javbus", "official" },
            restorePatch.GetProperty("scraping").GetProperty("content_routes").GetProperty("censored")
                .EnumerateArray().Select(x => x.GetString()!).ToArray());

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM AppSettings WHERE Key=$k";
            check.Parameters.AddWithValue("$k", AmaneConfigSyncService.SnapshotAppSettingKey);
            Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task SettingsSaveCoordinatorStoresSiteCookiesAsSecretPreservesOnEmptyAndSyncsToAmane()
    {
        var patchBodies = new List<string>();
        var factory = new TestHttpClientFactory(async request => {
            if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath == "/api/config")
                patchBodies.Add(await request.Content!.ReadAsStringAsync());
            return Json("{}");
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        var syncService = new AmaneConfigSyncService(Database, factory, settingsService);
        var coordinator = new SettingsSaveCoordinator(
            Database,
            InstallRoot,
            LegacyDatabase,
            settingsService,
            new NfoService(Database, new MediaStoragePathResolver(Database, InstallRoot)),
            new PlaybackSettingsService(Database, LegacyDatabase),
            amaneConfigSync: syncService);

        UnifiedSettingsDto initial = await coordinator.ReadAsync();
        UnifiedSettingsDto withCookie = initial with {
            Amane = new AmaneSettingsDto(
                true,
                "http://amane.local:18086/",
                "tok-amane",
                120,
                true,
                true,
                3,
                new AmaneSiteCookiesDto(JavDb: "_jdb_session=abc; over18=1", Fc2: "fc2=ok"),
                SiteCookiesUpdateRequested: true),
        };

        UnifiedSettingsSaveResult save1 = await coordinator.SaveAsync(withCookie);
        Assert.Contains("JavDB", save1.Message);
        Assert.Contains("FC2", save1.Message);
        Assert.False(save1.Settings.Amane!.SiteCookiesUpdateRequested);
        Assert.Single(patchBodies);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ValueType FROM AppSettings WHERE Key='metadata.amane.cookie.javdb'";
            Assert.Equal("secret", (await cmd.ExecuteScalarAsync())?.ToString());
        }

        // Empty incoming without SiteCookiesUpdateRequested preserves existing secrets.
        UnifiedSettingsSaveResult save2 = await coordinator.SaveAsync(initial with {
            Amane = new AmaneSettingsDto(true, "http://amane.local:18086/", "tok-amane", 120, true, true, 3,
                new AmaneSiteCookiesDto(), SiteCookiesUpdateRequested: false),
        });
        Assert.Equal("_jdb_session=abc; over18=1", save2.Settings.Amane!.SiteCookies!.JavDb);
        Assert.Single(patchBodies);

        // Explicit clear when SiteCookiesUpdateRequested = true.
        UnifiedSettingsSaveResult save3 = await coordinator.SaveAsync(save2.Settings with {
            Amane = save2.Settings.Amane! with {
                SiteCookies = new AmaneSiteCookiesDto(JavDb: "", Fc2: "fc2=ok"),
                SiteCookiesUpdateRequested = true,
            },
        });
        Assert.Equal("", save3.Settings.Amane!.SiteCookies!.JavDb);
        Assert.Equal(2, patchBodies.Count);
        using JsonDocument clearDoc = JsonDocument.Parse(patchBodies[1]);
        Assert.Empty(clearDoc.RootElement.GetProperty("scraping").GetProperty("site_config").GetProperty("javdb").GetProperty("cookie").EnumerateObject());
    }

    [Fact]
    public async Task AmaneProviderEmitsDiagnosticHintsAndFailureCatalogClassifiesGeoRestriction()
    {
        var logs = new List<string>();
        var hints = new List<string>();
        var factory = new TestHttpClientFactory(_ => Task.FromResult(Json("""
            {
              "id": 99,
              "type": "scrape",
              "status": "failed",
              "payload": { "number": "FC2-PPV-2955361" },
              "error": "no metadata",
              "result": {
                "type": "scrape",
                "metadata_id": null,
                "outcomes": [
                  { "site": "dmm", "outcome": "failed", "reason": "geo_restricted", "http_status": null },
                  { "site": "fc2ppvdb", "outcome": "failed", "reason": "server_error", "http_status": 526 },
                  { "site": "javdb", "outcome": "failed", "reason": "no_usable_metadata", "http_status": null }
                ]
              }
            }
            """)));

        var provider = new AmaneProvider(factory);
        var context = new MetadataProviderContext(
            new MetaTubeSettingsDto(false, "http://127.0.0.1:8080/", 30, true, true, true, true),
            SettingsDefaults.JavBus) {
            Amane = new AmaneSettingsDto(true, "http://amane.local:18086/", "tok"),
            DeepRetry = true,
            ForceRefresh = true,
            ProviderLog = (_, message, _) => { logs.Add(message); return Task.CompletedTask; },
            RecordDiagnosticHint = hint => hints.Add(hint),
        };

        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("FC2-PPV-2955361", context, default));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidate, context, default);
        Assert.Null(metadata);
        Assert.Single(hints);
        Assert.Contains("日本节点", hints[0]);
        Assert.Contains("JavDB Cookie", hints[0]);
        Assert.Contains("fc2ppvdb(HTTP 526)", hints[0]);

        SyncFailureSummary geoSummary = MetadataSyncFailureCatalog.Classify("NoResult", hints[0]);
        Assert.Equal("GeoRestricted", geoSummary.Category);
        Assert.Equal("日本站点锁区/受限", geoSummary.Label);

        SyncFailureSummary cookieOnlySummary = MetadataSyncFailureCatalog.Classify(
            "NoResult",
            "Amane 未找到 FC2-PPV-2955361 的结果；诊断：未在 LMM 配置 JavDB Cookie。");
        Assert.Equal("NotFound", cookieOnlySummary.Category);
        Assert.Contains("JavDB Cookie", cookieOnlySummary.Advice);
    }

    [Fact]
    public async Task MetadataSyncExecutorDeepRetrySkipsPrefetchUsesAmaneDeepScopeAndRestoresConfig()
    {
        var requests = new List<string>();
        var patchBodies = new List<string>();
        var factory = new TestHttpClientFactory(async request => {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/config") {
                return Json("""
                    {
                      "network": { "timeout": 10, "max_retries": 2 },
                      "scraping": {
                        "content_routes": { "fc2": ["javdb", "fc2"] },
                        "site_config": { "javdb": {}, "fc2": {}, "fc2club": {} }
                      }
                    }
                    """);
            }
            if (request.Method == HttpMethod.Patch && request.RequestUri.AbsolutePath == "/api/config") {
                patchBodies.Add(await request.Content!.ReadAsStringAsync());
                return Json("{}");
            }
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/api/tasks/batch/submit")
                throw new InvalidOperationException("Batch prefetch should be skipped when deepRetry=true");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/api/tasks") {
                string submitBody = await request.Content!.ReadAsStringAsync();
                Assert.Contains("\"use_cache\":[]", submitBody);
                return Json("""{"id":501,"type":"scrape","status":"done","payload":{"number":"FC2-PPV-3122325"},"result":{"type":"scrape","metadata_id":801,"outcomes":[{"site":"fc2club","outcome":"ok","reason":null,"http_status":null}]}}""");
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/metadata/801") {
                return Json("""{"metadata":{"id":801,"number":"FC2-PPV-3122325","title":"FC2 Test Title","raw":{"fc2club":{"number":"FC2-PPV-3122325"}}}}""");
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/")
                return Json("""{"version":"0.32.0"}""");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/health")
                return Json("""{"status":"ok","version":"0.32.0"}""");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/openapi.json")
                return Json("""{"info":{"title":"Amane API"}}""");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/tasks/schema")
                return Json("""{"$defs":{"ScrapeSubmission":{"properties":{"number":{},"use_cache":{}}},"ActorScrapeSubmission":{"properties":{"actor_id":{}}}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string at = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await MetadataProviderSettingsService.StoreAmaneAsync(conn, tx,
                new AmaneSettingsDto(true, "http://amane.local:18086/", "tok"));
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.metatube.enabled", false, "boolean");
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.javbus.enabled", false, "boolean");
            await tx.CommitAsync();

            await using var insLib = conn.CreateCommand();
            insLib.CommandText = "INSERT INTO Libraries(Id,Name,LibraryType,IsEnabled,CreatedAt,UpdatedAt) VALUES(1,'Lib','Standard',1,$at,$at)";
            insLib.Parameters.AddWithValue("$at", at);
            await insLib.ExecuteNonQueryAsync();

            await using var insMovie = conn.CreateCommand();
            insMovie.CommandText = "INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1,'FC2-PPV-3122325','Original Locked Title',0,0,'pending','Test',$at,$at)";
            insMovie.Parameters.AddWithValue("$at", at);
            await insMovie.ExecuteNonQueryAsync();

            await using var insFile = conn.CreateCommand();
            insFile.CommandText = "INSERT INTO MediaFiles(LibraryId,MovieId,FilePath,NormalizedPath,FileName,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES(1,1,'Z:\\Videos\\FC2-PPV-3122325.mp4','Z:\\Videos\\FC2-PPV-3122325.mp4','FC2-PPV-3122325.mp4','Video','Test',1,'Present',$at,$at)";
            insFile.Parameters.AddWithValue("$at", at);
            await insFile.ExecuteNonQueryAsync();
        }

        var settingsService = new MetadataProviderSettingsService(Database);
        var pathResolver = new MediaStoragePathResolver(Database, InstallRoot);
        var amaneProvider = new AmaneProvider(factory);
        var metaTubeProvider = new MetaTubeProvider(factory);
        var javBusProvider = new JavBusProvider(factory);
        var extractor = new MovieNumberExtractor(FindMovieNumberRules());
        var manager = new ProviderManager(new IMetadataProvider[] { amaneProvider, metaTubeProvider, javBusProvider }, extractor);
        var composite = new CompositeMetadataProvider(manager, amaneProvider, metaTubeProvider, javBusProvider, extractor);
        var diagnostics = new ProviderDiagnosticsService(settingsService, metaTubeProvider, javBusProvider, enableNetworkFiltering: false, providerManager: manager, amaneMovie: amaneProvider);
        await using var logs = new TaskLogService(Database);
        var configSync = new AmaneConfigSyncService(Database, factory, settingsService);
        var executor = new MetadataSyncExecutor(
            Database,
            pathResolver,
            settingsService,
            diagnostics,
            composite,
            new MetadataWriteService(Database),
            new ImageDownloadService(factory),
            new NfoService(Database, pathResolver),
            logs,
            movieNumberExtractor: extractor,
            httpClients: factory,
            amaneConfigSync: configSync);

        SyncBatchLaunchResult launched = await executor.EnqueueBatchAsync([1], deepRetry: true);
        long taskId = Assert.Single(launched.TaskIds);
        Assert.DoesNotContain("POST /api/tasks/batch/submit", requests);

        using var workerCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await executor.StartAsync(workerCts.Token);
        string status = "Timeout";
        for (int i = 0; i < 300; i++) {
            await Task.Delay(50);
            await using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", taskId);
            status = (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            if (status is "Completed" or "CompletedWithWarnings" or "Failed" or "NoResult" or "Blocked") break;
        }
        await executor.StopAsync(CancellationToken.None);

        Assert.True(status is "Completed" or "CompletedWithWarnings", $"Unexpected status: {status}");
        Assert.Equal(2, patchBodies.Count);
        Assert.Contains("fc2club", patchBodies[0]);
        Assert.DoesNotContain("fc2club", patchBodies[1]); // Restored back to ["javdb", "fc2"]

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var checkTitle = conn.CreateCommand();
            checkTitle.CommandText = "SELECT Title FROM Movies WHERE Id=1";
            // Non-destructive mode (Overwrite=false) preserved existing Title.
            Assert.Equal("Original Locked Title", (await checkTitle.ExecuteScalarAsync())?.ToString());
        }
    }

    [Fact]
    public async Task TestSiteCookiesClassifiesOutcomesPrefersDraftAndRedactsSecrets()
    {
        var amaneFactory = new TestHttpClientFactory(request => {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/config") {
                return Task.FromResult(Json("""
                    {
                      "network": { "proxy": "socks5h://127.0.0.1:17890" },
                      "scraping": {
                        "site_config": {
                          "javdb": { "cookie": { "_jdb_session": "saved-session" } },
                          "javbus": { "base_url": "https://www.busmirror.example", "cookie": {} },
                          "javlibrary": { "cookie": {} },
                          "dmm": { "cookie": { "age_check_done": "1" } },
                          "fc2": { "cookie": {} }
                        }
                      }
                    }
                    """));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        string? capturedProxyUri = null;
        var settingsService = new MetadataProviderSettingsService(Database);
        var syncService = new AmaneConfigSyncService(
            Database,
            amaneFactory,
            settingsService,
            siteProbeClientFactory: (_, proxyUri, _) => {
                capturedProxyUri = proxyUri;
                return new HttpClient(new SiteProbeStubHandler(request => {
                    string host = request.RequestUri!.Host;
                    string cookie = request.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : "";
                    if (host == "javdb.com") {
                        Assert.Contains("draft-jdb-secret", cookie);
                        return new HttpResponseMessage(HttpStatusCode.OK) {
                            Content = new StringContent("<html><body>Profile <a href=\"/users/sign_out\">Logout</a></body></html>", Encoding.UTF8, "text/html"),
                        };
                    }
                    if (host == "www.busmirror.example") {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                        redirect.Headers.Location = new Uri("https://www.busmirror.example/login");
                        return redirect;
                    }
                    if (host == "www.javlibrary.com") {
                        var blocked = new HttpResponseMessage(HttpStatusCode.Forbidden) {
                            Content = new StringContent("<html><title>Just a moment...</title></html>", Encoding.UTF8, "text/html"),
                        };
                        blocked.Headers.TryAddWithoutValidation("cf-mitigated", "challenge");
                        return blocked;
                    }
                    if (host == "www.dmm.co.jp") {
                        return new HttpResponseMessage(HttpStatusCode.OK) {
                            Content = new StringContent("<html><body>Sorry, this content is not available in your region.</body></html>", Encoding.UTF8, "text/html"),
                        };
                    }
                    throw new HttpRequestException($"boom tok-secret-999 fc2secret=abc123");
                }), disposeHandler: true);
            });

        var amane = new AmaneSettingsDto(true, "http://amane.local:18086/", "tok-secret-999", 120);
        var result = await syncService.TestSiteCookiesAsync(
            amane,
            ProviderNetworkSettingsDto.Default,
            new AmaneCookieTestCommand(
                SiteCookies: new AmaneSiteCookiesDto(
                    JavDb: "_jdb_session=draft-jdb-secret; over18=1",
                    JavBus: "exist=1",
                    JavLibrary: "cf_clearance=xyz",
                    Dmm: "",
                    Fc2: "bad-no-equals")));

        Assert.True(result.AmaneReachable);
        Assert.Equal("复用 Amane 代理", result.ProxySummary);
        Assert.Equal("socks5://127.0.0.1:17890/", capturedProxyUri);
        Assert.Equal(5, result.Items.Count);

        var javDb = result.Items.Single(x => x.Site == "javdb");
        Assert.Equal("valid", javDb.Status);
        Assert.True(javDb.Configured);
        Assert.True(javDb.SyncedToAmane);
        Assert.DoesNotContain("draft-jdb-secret", javDb.Message);

        var javBus = result.Items.Single(x => x.Site == "javbus");
        Assert.Equal("expired", javBus.Status);
        Assert.Equal(302, javBus.HttpStatus);

        var javLib = result.Items.Single(x => x.Site == "javlibrary");
        Assert.Equal("blocked", javLib.Status);

        var dmm = result.Items.Single(x => x.Site == "dmm");
        Assert.Equal("geo_restricted", dmm.Status);
        Assert.True(dmm.Configured);
        Assert.True(dmm.SyncedToAmane);

        var fc2 = result.Items.Single(x => x.Site == "fc2");
        Assert.Equal("invalid_format", fc2.Status);
        Assert.False(fc2.Configured && !fc2.Status.Equals("invalid_format", StringComparison.Ordinal));
        Assert.DoesNotContain("tok-secret-999", fc2.Message);
    }

    [Fact]
    public void BuildDeepRateLimitsCapsCustomFc2ClubHostAndPreservesStricterUserLimits()
    {
        using JsonDocument doc = JsonDocument.Parse("""
            {
              "scraping": {
                "site_config": {
                  "fc2club": { "base_url": "https://mirror.fc2club.example/path" },
                  "javbus": { "base_url": "https://mirror.javbus.example/" }
                }
              }
            }
            """);
        var existing = new Dictionary<string, double> {
            ["javdb.com"] = 3.0,
            ["mirror.fc2club.example"] = 0.2,
            ["fc2club.top"] = 2.0,
            ["www.javbus.com"] = 2.5,
            ["www.javlibrary.com"] = 1.5,
            ["other.site.example"] = 4.0,
        };

        Dictionary<string, double> result = AmaneConfigSyncService.BuildDeepRateLimits(doc.RootElement, existing);

        Assert.Equal(0.5, result["javdb.com"]);
        Assert.Equal(0.2, result["mirror.fc2club.example"]);
        Assert.Equal(0.5, result["fc2club.top"]);
        Assert.Equal(0.8, result["www.javbus.com"]);
        Assert.Equal(0.8, result["mirror.javbus.example"]);
        Assert.Equal(0.5, result["www.javlibrary.com"]);
        Assert.Equal(4.0, result["other.site.example"]);
    }

    [Fact]
    public async Task NonOverwriteSyncReplacesSuffixedPlaceholderTitleViaBufferedWriter()
    {
        var at = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var tx = conn.BeginTransaction();
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.amane.enabled", true, "boolean");
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.amane.baseUrl", "http://amane.local:18086/", "string");
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.amane.apiToken", "tok-1", "string");
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.amane.downloadImages", false, "boolean");
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.metatube.enabled", false, "boolean");
            await MetadataProviderSettingsService.StoreAsync(conn, tx, "metadata.javbus.enabled", false, "boolean");
            await tx.CommitAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,IsEnabled,CreatedAt,UpdatedAt)
                VALUES(2,'Std','Standard',1,$at,$at);
                INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt)
                VALUES(2,'DEMO-777','DEMO-777_UNC',0,0,'pending','Test',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(2,2,2,'Z:\Videos\DEMO-777_UNC.mp4','z:\videos\demo-777_unc.mp4','DEMO-777_UNC.mp4','.mp4',1024,'Video','Local',1,'Present',$at,$at);
                """;
            cmd.Parameters.AddWithValue("$at", at);
            await cmd.ExecuteNonQueryAsync();
        }

        var factory = new TestHttpClientFactory(request => {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/api/tasks")
                return Task.FromResult(Json("""{"id":901,"type":"scrape","status":"queued","payload":{"number":"DEMO-777"},"result":null}"""));
            if (path == "/api/tasks/901")
                return Task.FromResult(Json("""{"id":901,"type":"scrape","status":"done","payload":{"number":"DEMO-777"},"result":{"type":"scrape","metadata_id":902,"outcomes":[{"site":"dmm","outcome":"ok"}]}}"""));
            if (path == "/api/metadata/902")
                return Task.FromResult(Json("""{"metadata":{"id":902,"number":"DEMO-777","title":"真正的完整中文标题","original_title":"Original Title","maker":"Studio","release":"2026-01-01","actors":["Lead Actress"],"genres":["Drama"]}}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var settingsService = new MetadataProviderSettingsService(Database);
        var pathResolver = new MediaStoragePathResolver(Database, InstallRoot);
        var amaneProvider = new AmaneProvider(factory);
        var metaTubeProvider = new MetaTubeProvider(factory);
        var javBusProvider = new JavBusProvider(factory);
        var extractor = new MovieNumberExtractor(FindMovieNumberRules());
        var manager = new ProviderManager(new IMetadataProvider[] { amaneProvider, metaTubeProvider, javBusProvider }, extractor);
        var composite = new CompositeMetadataProvider(manager, amaneProvider, metaTubeProvider, javBusProvider, extractor);
        var diagnostics = new ProviderDiagnosticsService(settingsService, metaTubeProvider, javBusProvider, enableNetworkFiltering: false, providerManager: manager, amaneMovie: amaneProvider);
        await using var logs = new TaskLogService(Database);
        var writer = new MetadataWriteService(Database);
        var mainWriter = new MainWriter();
        var buffer = new MetadataBackgroundBufferService(Database, writer, mainWriter);
        var executor = new MetadataSyncExecutor(
            Database, pathResolver, settingsService, diagnostics, composite, writer,
            new ImageDownloadService(factory), new NfoService(Database, pathResolver), logs,
            movieNumberExtractor: extractor, httpClients: factory, buffer: buffer);

        SyncBatchLaunchResult launched = await executor.EnqueueBatchAsync([2], deepRetry: false);
        long taskId = Assert.Single(launched.TaskIds);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await buffer.StartAsync(cts.Token);
        await executor.StartAsync(cts.Token);
        string status = "Timeout";
        for (int i = 0; i < 200; i++) {
            await Task.Delay(50);
            await using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Status FROM Tasks WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", taskId);
            status = (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            if (status is "Completed" or "CompletedWithWarnings" or "Failed" or "NoResult" or "Blocked") break;
        }
        await executor.StopAsync(CancellationToken.None);
        await buffer.StopAsync(CancellationToken.None);

        Assert.True(status is "Completed" or "CompletedWithWarnings", $"Unexpected status: {status}");
        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT Title FROM Movies WHERE Id=2";
        Assert.Equal("真正的完整中文标题", (await check.ExecuteScalarAsync())?.ToString());
    }

    private sealed class SiteProbeStubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static string FindMovieNumberRules()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json not found");
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class TestHttpClientFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond), disposeHandler: true);
        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request);
        }
    }
}
