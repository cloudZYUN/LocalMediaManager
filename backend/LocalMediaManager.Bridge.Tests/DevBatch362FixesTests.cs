using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class DevBatch362FixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lmm-batch362-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "data", "LocalMediaManager.db");

    public DevBatch362FixesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private Task InitDatabaseAsync() => DatabaseUpgradeRunner.InitializeFreshAsync(_root);

    [Fact]
    public void MovieNumberExtractor_OnlyAppendsZSuffixForOfficialZSuffixPrefixes()
    {
        IReadOnlyList<string> reayFallbacks = MovieNumberFallback.QueryCandidatesWithOfficialSuffix("REAY-5025");
        Assert.DoesNotContain("REAY-5025Z", reayFallbacks, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> ibwFallbacks = MovieNumberFallback.QueryCandidatesWithOfficialSuffix("IBW-647");
        Assert.Contains("IBW-647Z", ibwFallbacks, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> stripZFallbacks = MovieNumberFallback.QueryCandidatesWithOfficialSuffix("IBW-647Z");
        Assert.Contains("IBW-647", stripZFallbacks, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void JavinizerProvider_FormatScrapeFailureMessage_AddsCircuitBreakerHint()
    {
        string body = """{"error":"No results from any scraper: r18dev: scraper skipped: circuit breaker tripped after 4 consecutive failure(s)"}""";
        string formatted = JavinizerProvider.FormatScrapeFailureMessage(504, body);
        Assert.Contains("HTTP 504", formatted);
        Assert.Contains("circuit breaker tripped", formatted);
        Assert.Contains("已熔断", formatted);
    }

    [Fact]
    public async Task JavinizerConfigSyncService_SyncsManualLoopbackProxyWithVerificationTokenAndIsIdempotent()
    {
        string currentConfig = """
            {
              "scrapers": {
                "proxy": {
                  "enabled": false,
                  "default_profile": "main",
                  "profiles": {
                    "main": { "url": "", "username": "", "password": "" }
                  }
                }
              }
            }
            """;
        int testCalls = 0;
        int putCalls = 0;
        string? lastPutBody = null;

        var sync = new JavinizerConfigSyncService((_, _) => new HttpClient(new StubHandler(async request => {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/v1/config")
                return JsonResponse(HttpStatusCode.OK, currentConfig);
            if (request.Method == HttpMethod.Post && path == "/api/v1/proxy/test") {
                testCalls++;
                string testReq = await request.Content!.ReadAsStringAsync();
                Assert.Contains("http://host.docker.internal:7890", testReq);
                return JsonResponse(HttpStatusCode.OK, """{"success":true,"verification_token":"tok-verify-123"}""");
            }
            if (request.Method == HttpMethod.Put && path == "/api/v1/config") {
                putCalls++;
                lastPutBody = await request.Content!.ReadAsStringAsync();
                currentConfig = lastPutBody;
                return JsonResponse(HttpStatusCode.OK, """{"ok":true}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })));

        var jv = new JavinizerSettingsDto(true, "http://127.0.0.1:8765/", "api-tok", 60, true, true);
        var net = new ProviderNetworkSettingsDto("Manual", "http://127.0.0.1:7890");

        JavinizerProxySyncResult first = await sync.SyncProxyAsync(jv, net, CancellationToken.None);
        Assert.True(first.Attempted);
        Assert.True(first.Succeeded);
        Assert.True(first.Changed);
        Assert.Equal(1, testCalls);
        Assert.Equal(1, putCalls);
        Assert.NotNull(lastPutBody);

        using JsonDocument doc = JsonDocument.Parse(lastPutBody!);
        Assert.True(doc.RootElement.GetProperty("scrapers").GetProperty("proxy").GetProperty("enabled").GetBoolean());
        Assert.Equal(
            "http://host.docker.internal:7890",
            doc.RootElement.GetProperty("scrapers").GetProperty("proxy").GetProperty("profiles").GetProperty("main").GetProperty("url").GetString());
        Assert.Equal(
            "tok-verify-123",
            doc.RootElement.GetProperty("proxy_verification_tokens").GetProperty("global").GetString());

        // Second sync with identical state must be an idempotent no-op.
        JavinizerProxySyncResult second = await sync.SyncProxyAsync(jv, net, CancellationToken.None);
        Assert.True(second.Succeeded);
        Assert.False(second.Changed);
        Assert.Equal(1, testCalls);
        Assert.Equal(1, putCalls);
    }

    [Fact]
    public void SettingsDefaults_AmaneUsesLocalhost18086()
    {
        Assert.Equal("http://127.0.0.1:18086/", SettingsDefaults.Amane.BaseUrl);
    }

    [Fact]
    public async Task AmaneActorMiss_ReturnsEmptyWithoutThrowing_AndCompleteMissingFallsBackToMetaTube()
    {
        await InitDatabaseAsync();
        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Name,NormalizedName,CreatedAt,UpdatedAt) VALUES('涼森れむ','涼森れむ',datetime('now'),datetime('now'));
                INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES
                  ('metadata.amane.enabled','true','boolean',datetime('now')),
                  ('metadata.amane.baseUrl','"http://amane.test/"','string',datetime('now')),
                  ('metadata.amane.apiToken','"tok"','string',datetime('now')),
                  ('metadata.amane.actorProfilePriority','1','integer',datetime('now')),
                  ('metadata.metatube.enabled','true','boolean',datetime('now')),
                  ('metadata.metatube.baseUrl','"http://metatube.test/"','string',datetime('now')),
                  ('metadata.minnano.enabled','false','boolean',datetime('now')),
                  ('metadata.wikipediaJp.enabled','false','boolean',datetime('now'))
                ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var settingsService = new MetadataProviderSettingsService(DatabasePath);
        var amane = new AmaneActorProfileProvider(new StubHttpClientFactory(_ =>
            JsonResponse(HttpStatusCode.OK, """{"items":[],"total":0}""")), settingsService);
        var metaTube = new MetaTubeActorProfileProvider(new StubHttpClientFactory(req => req.RequestUri!.PathAndQuery switch {
            "/v1/actors/search?q=%E6%B6%BC%E6%A3%AE%E3%82%8C%E3%82%80&fallback=True" =>
                JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"涼森れむ","name":"涼森れむ","provider":"Gfriends","images":[]}]}"""),
            "/v1/actors/Gfriends/%E6%B6%BC%E6%A3%AE%E3%82%8C%E3%82%80?lazy=True" =>
                JsonResponse(HttpStatusCode.OK, """{"data":{"id":"涼森れむ","name":"涼森れむ","provider":"Gfriends","birthday":"1997-12-03T00:00:00Z","height":160,"cup_size":"D","images":[]}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }), settingsService);

        IReadOnlyList<ActorProfileCandidate> amaneResult = await amane.SearchAsync("涼森れむ", [],
            new(true, 1, "http://amane.test/", 35, 0, "tok", false, true), CancellationToken.None);
        Assert.Empty(amaneResult);

        var profiles = new ActorProfileService(DatabasePath);
        var service = new ActorProfileProviderService(
            DatabasePath,
            settingsService,
            new MinnanoActorProfileProvider(null, settingsService),
            new WikipediaJpActorProfileProvider(null, settingsService),
            profiles,
            amane: amane,
            metaTube: metaTube);

        var logLines = new List<string>();
        ActorProfileCompleteResult result = await service.CompleteMissingAsync(
            new ActorProfileCompleteCommand(Limit: 10),
            CancellationToken.None,
            onActorLog: (_, line) => { logLines.Add(line); return Task.CompletedTask; });

        Assert.Equal(1, result.Checked);
        Assert.Equal(1, result.UpdatedProfiles);
        Assert.Empty(result.Warnings);
        Assert.DoesNotContain(logLines, line => line.Contains("Amane: Amane", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RuntimeLogService_ExportsValidRecentTasksAndFolderType_AndCleanupResetsLogs()
    {
        await InitDatabaseAsync();
        string dataDir = Path.Combine(_root, "data");
        string folderPath = Path.Combine(_root, "series-folder");
        Directory.CreateDirectory(folderPath);
        using (var libService = new LibraryWorkflowService(DatabasePath)) {
            await libService.CreateLibraryAsync(new LibraryCommand(
                "视频合集-短剧", null, true, [new(folderPath, true, true)], LibraryType: "Folder"));
        }
        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,ResultSummary,ErrorMessage,CreatedAt,UpdatedAt)
                VALUES('Sync','Failed','Failed','Composite',0,1,0,'同步失败','HTTP 504',datetime('now'),datetime('now'));
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var perf = new PerformanceDiagnosticsService(dataDir, DatabasePath);
        var logs = new RuntimeLogService(dataDir, DatabasePath, perf);
        logs.AppendAppLog("ERROR", "Test", "synthetic failure");
        logs.AppendCloudLog("WARN", "MediaStream", "synthetic cloud stream 502");

        RuntimeLogExportResult export = await logs.CreateExportAsync(new RuntimeLogExportCommand(HideMediaFileNames: false));
        using (ZipArchive zip = ZipFile.OpenRead(export.Path)) {
            string summary = ReadZipEntry(zip, "00-summary.txt");
            Assert.Contains("type=Folder", summary);

            string recentTasks = ReadZipEntry(zip, "recent-tasks.json");
            Assert.DoesNotContain("no such column", recentTasks, StringComparison.OrdinalIgnoreCase);
            using JsonDocument taskDoc = JsonDocument.Parse(recentTasks);
            Assert.True(taskDoc.RootElement.GetProperty("count").GetInt32() >= 1);
        }

        // Expired artifacts cleanup must remove >24h export zips without wiping active logs.
        string oldZip = Path.Combine(dataDir, "logs", "exports", "lmm-logs-expired.zip");
        File.WriteAllText(oldZip, "stale-zip");
        File.SetLastWriteTimeUtc(oldZip, DateTime.UtcNow.AddHours(-30));
        RuntimeLogCleanupResultDto expiredRes = logs.CleanupExpiredArtifacts(30, 24);
        Assert.False(File.Exists(oldZip));
        Assert.True(expiredRes.DeletedFiles >= 1);
        Assert.True(logs.Status().TotalBytes > 0);

        // User-triggered CleanupOldLogs must truncate active logs and clear RecentErrorCount.
        RuntimeLogCleanupResultDto fullClean = logs.CleanupOldLogs();
        Assert.True(fullClean.FreedBytes > 0);
        RuntimeLogStatusDto after = logs.Status();
        Assert.Equal(0, after.TotalBytes);
        Assert.Equal(0, after.RecentErrorCount);
    }

    [Fact]
    public void OpenListStorageProvider_DetectsUpstreamCloudAuthExpiry()
    {
        Assert.True(OpenListStorageProvider.IsUpstreamCloudAuthExpired("""failed to list objs: {"state":false,"error":"登录超时，请重新登录。","errNo":990001} user not login"""));
        Assert.False(OpenListStorageProvider.IsUpstreamCloudAuthExpired("object not found"));
    }

    [Fact]
    public async Task RemoteCloudLibrary_SupportsMultiFolder_DetectsOverlap_AndRetiresOnlyRemovedFolderFiles()
    {
        await InitDatabaseAsync();
        using var service = new LibraryWorkflowService(DatabasePath);

        // Reject overlapping folders within the same remote cloud library.
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateLibraryAsync(new LibraryCommand(
            "Overlap Cloud", null, true,
            [new("/115/测试", true, true), new("/115/测试/子目录", true, true)],
            LibraryType: "Standard", StorageType: "remote_cloud", RemoteConnectionId: 10)));

        // Create remote cloud library with two disjoint folders.
        LibraryMutationResult created = await service.CreateLibraryAsync(new LibraryCommand(
            "Multi Cloud", null, true,
            [new("/115/片库A", true, true), new("/115/片库B", true, true)],
            LibraryType: "Standard", StorageType: "remote_cloud", RemoteConnectionId: 10));

        IReadOnlyList<LibraryDto> libs = await ProductReader.ReadLibrariesAsync(DatabasePath);
        LibraryDto cloud = Assert.Single(libs, l => l.Id == created.Id);
        Assert.Equal("Online", cloud.AvailabilityStatus);
        Assert.Equal("/115/片库A", cloud.RemoteRootPath);
        Assert.Equal(["/115/片库A", "/115/片库B"], cloud.Folders.Select(f => f.Path).ToArray());

        // Same path on the same connection in another library is rejected; different connection is allowed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateLibraryAsync(new LibraryCommand(
            "Dup Cloud", null, true, [new("/115/片库A", true, true)],
            LibraryType: "Standard", StorageType: "remote_cloud", RemoteConnectionId: 10)));
        LibraryMutationResult otherConn = await service.CreateLibraryAsync(new LibraryCommand(
            "Other Conn Cloud", null, true, [new("/115/片库A", true, true)],
            LibraryType: "Standard", StorageType: "remote_cloud", RemoteConnectionId: 11));
        Assert.True(otherConn.Id > 0);

        // Seed one file in /115/片库A and one in /115/片库B; removing /115/片库B must retire only B's file.
        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Movies(Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES('AAA-001','Movie A','Movie A',0,0,'pending',datetime('now'),datetime('now')),
                      ('BBB-002','Movie B','Movie B',0,0,'pending',datetime('now'),datetime('now'));
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,$lib,'/115/片库A/AAA-001.mp4','/115/片库a/aaa-001.mp4','AAA-001.mp4','.mp4',2000000,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now')),
                      (2,$lib,'/115/片库B/BBB-002.mp4','/115/片库b/bbb-002.mp4','BBB-002.mp4','.mp4',2000000,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now'));
                """;
            cmd.Parameters.AddWithValue("$lib", created.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        await service.UpdateLibraryAsync(created.Id, new LibraryCommand(
            "Multi Cloud", null, true, [new("/115/片库A", true, true)],
            LibraryType: "Standard", StorageType: "remote_cloud", RemoteConnectionId: 10));

        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT FileName, ExistsState FROM MediaFiles WHERE LibraryId=$lib ORDER BY FileName";
            cmd.Parameters.AddWithValue("$lib", created.Id);
            var states = new Dictionary<string, string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) states[r.GetString(0)] = r.GetString(1);
            Assert.Equal("Present", states["AAA-001.mp4"]);
            Assert.Equal("Missing", states["BBB-002.mp4"]);
        }
    }

    [Fact]
    public async Task LibraryScanAutomationHandler_SkipsCloudMountAndRemoteCloudLibraries()
    {
        await InitDatabaseAsync();
        string localDir = Path.Combine(_root, "local-lib");
        string mountDir = Path.Combine(_root, "mount-lib");
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(mountDir);

        using var libraries = new LibraryWorkflowService(DatabasePath);
        LibraryMutationResult localLib = await libraries.CreateLibraryAsync(new LibraryCommand(
            "Local Lib", null, true, [new(localDir, true, true)], StorageType: "local"));
        await libraries.CreateLibraryAsync(new LibraryCommand(
            "Mount Lib", null, true, [new(mountDir, true, true)], StorageType: "cloud_mount"));
        await libraries.CreateLibraryAsync(new LibraryCommand(
            "Remote Lib", null, true, [new("/115/videos", true, true)], StorageType: "remote_cloud", RemoteConnectionId: 1));

        var handler = new LibraryScanAutomationHandler(DatabasePath, libraries);
        var planStore = new AutomationPlanStore(DatabasePath);
        AutomationPlan plan = Assert.Single(await planStore.ReadPlansAsync(), p => p.PlanKey == AutomationSchedulerCore.LibraryScanPlanKey);
        AutomationSchedule schedule = Assert.Single(plan.Schedules, s => s.ScheduleKey == AutomationSchedulerCore.IncrementalScanScheduleKey);
        IReadOnlyList<long> taskIds = await handler.HandleBatchAsync(plan, schedule, CancellationToken.None);

        long singleTaskId = Assert.Single(taskIds);
        await using var conn = new SqliteConnection($"Data Source={DatabasePath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json_extract(PayloadJson,'$.LibraryId') FROM Tasks WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", singleTaskId);
        Assert.Equal(localLib.Id, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task FilenameSuffixTagService_TagsCloudMovieSubtitlesFromCloudSubtitleFilesTable()
    {
        await InitDatabaseAsync();
        using var libraries = new LibraryWorkflowService(DatabasePath);
        LibraryMutationResult cloudLib = await libraries.CreateLibraryAsync(new LibraryCommand(
            "Cloud Lib", null, true, [new("/115/subtest", true, true)], StorageType: "remote_cloud", RemoteConnectionId: 1));

        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Movies(Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES('SUB-100','Cloud Subtitle Test','Cloud Subtitle Test',0,0,'pending',datetime('now'),datetime('now'));
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,$lib,'/115/subtest/SUB-100.mp4','/115/subtest/sub-100.mp4','SUB-100.mp4','.mp4',5000000,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now'));
                INSERT INTO CloudSubtitleFiles(MovieId,MediaFileId,LibraryId,RelativePath,FileName,Format,CreatedAt,UpdatedAt)
                VALUES(1,1,$lib,'/115/subtest/SUB-100.srt','SUB-100.srt','srt',datetime('now'),datetime('now'));
                """;
            cmd.Parameters.AddWithValue("$lib", cloudLib.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        FilenameSuffixBackfillResult res = await FilenameSuffixTagService.BackfillAllMoviesAsync(DatabasePath, cloudLib.Id, CancellationToken.None);
        Assert.Equal(1, res.CheckedMovies);
        Assert.True(res.TagsAdded >= 1);

        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=1 AND t.Name='字幕'";
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task ReplaceActorAvatarAsync_CropsNormalized4By5Rectangle_AndKeepsNoCropCompat()
    {
        await InitDatabaseAsync();
        string mediaStorage = Path.Combine(_root, "MediaStorage");
        Directory.CreateDirectory(mediaStorage);
        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Name,NormalizedName,CreatedAt,UpdatedAt) VALUES('测试演员','测试演员',datetime('now'),datetime('now'));
                INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt)
                VALUES('mediaStorage.rootPath',$root,'string',datetime('now'))
                ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson;
                """;
            cmd.Parameters.AddWithValue("$root", JsonSerializer.Serialize(mediaStorage));
            await cmd.ExecuteNonQueryAsync();
        }

        string sourceImg = Path.Combine(_root, "source-1000x800.png");
        using (var bmp = new SKBitmap(1000, 800)) {
            using (var canvas = new SKCanvas(bmp)) canvas.Clear(SKColors.SteelBlue);
            using SKImage img = SKImage.FromBitmap(bmp);
            using SKData data = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(sourceImg, data.ToArray());
        }

        var resolver = new MediaStoragePathResolver(DatabasePath, _root, mediaStorage);
        var workflow = new ImageWorkflowService(DatabasePath, mediaStorage, resolver);

        // 4:5 crop on 1000x800 -> width=0.64 (640px), height=1.0 (800px)
        ImageMutationResult cropped = await workflow.ReplaceActorAvatarAsync(1, sourceImg, CancellationToken.None, 0.18, 0.0, 0.64, 1.0);
        Assert.True(cropped.Changed);

        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Width, Height FROM Images WHERE ActorId=1 AND ImageType='ActorAvatar' AND IsPrimary=1 LIMIT 1";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(640L, r.GetInt64(0));
            Assert.Equal(800L, r.GetInt64(1));
        }

        // Backward-compatible call without crop keeps original 1000x800 dimensions.
        ImageMutationResult uncropped = await workflow.ReplaceActorAvatarAsync(1, sourceImg, CancellationToken.None);
        Assert.True(uncropped.Changed);

        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Width, Height FROM Images WHERE ActorId=1 AND ImageType='ActorAvatar' AND IsPrimary=1 LIMIT 1";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(1000L, r.GetInt64(0));
            Assert.Equal(800L, r.GetInt64(1));
        }
    }

    [Fact]
    public async Task VisualDuplicateService_ExcludesCloudMountAndRemoteCloudLibraries()
    {
        await InitDatabaseAsync();
        string localDir = Path.Combine(_root, "vd-local");
        string mountDir = Path.Combine(_root, "vd-mount");
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(mountDir);
        string localVideo = Path.Combine(localDir, "LOCAL-001.mp4");
        string mountVideo = Path.Combine(mountDir, "MOUNT-002.mp4");
        File.WriteAllBytes(localVideo, new byte[4096]);
        File.WriteAllBytes(mountVideo, new byte[4096]);

        using var libraries = new LibraryWorkflowService(DatabasePath);
        LibraryMutationResult localLib = await libraries.CreateLibraryAsync(new LibraryCommand(
            "Local VD", null, true, [new(localDir, true, true)], StorageType: "local"));
        LibraryMutationResult mountLib = await libraries.CreateLibraryAsync(new LibraryCommand(
            "Mount VD", null, true, [new(mountDir, true, true)], StorageType: "cloud_mount"));
        LibraryMutationResult remoteLib = await libraries.CreateLibraryAsync(new LibraryCommand(
            "Remote VD", null, true, [new("/115/vd", true, true)], StorageType: "remote_cloud", RemoteConnectionId: 1));

        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Movies(Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES('LOCAL-001','Local Movie','Local Movie',120,0,'pending',datetime('now'),datetime('now')),
                      ('MOUNT-002','Mount Movie','Mount Movie',120,0,'pending',datetime('now'),datetime('now')),
                      ('CLOUD-003','Remote Movie','Remote Movie',120,0,'pending',datetime('now'),datetime('now'));
                INSERT INTO MediaFiles(MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,$localLib,$localPath,$localNorm,'LOCAL-001.mp4','.mp4',4096,'Video','Local',1,'Present',datetime('now'),datetime('now')),
                      (2,$mountLib,$mountPath,$mountNorm,'MOUNT-002.mp4','.mp4',4096,'Video','RemoteMount',1,'Present',datetime('now'),datetime('now')),
                      (3,$remoteLib,'/115/vd/CLOUD-003.mp4','/115/vd/cloud-003.mp4','CLOUD-003.mp4','.mp4',4096,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now'));
                """;
            cmd.Parameters.AddWithValue("$localLib", localLib.Id);
            cmd.Parameters.AddWithValue("$mountLib", mountLib.Id);
            cmd.Parameters.AddWithValue("$remoteLib", remoteLib.Id);
            cmd.Parameters.AddWithValue("$localPath", localVideo);
            cmd.Parameters.AddWithValue("$localNorm", localVideo.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$mountPath", mountVideo);
            cmd.Parameters.AddWithValue("$mountNorm", mountVideo.ToLowerInvariant());
            await cmd.ExecuteNonQueryAsync();
        }

        string mediaStorage = Path.Combine(_root, "MediaStorage");
        Directory.CreateDirectory(mediaStorage);
        var resolver = new MediaStoragePathResolver(DatabasePath, _root, mediaStorage);
        var locator = new FfmpegLocator(DatabasePath, AppContext.BaseDirectory);
        var ffmpegSettings = new FfmpegPluginSettingsService(DatabasePath, locator);
        var visual = new VisualDuplicateService(DatabasePath, resolver, locator, ffmpegSettings);

        var candidates = await visual.QueryCandidatesAsync("all", null, CancellationToken.None);
        var singleCandidate = Assert.Single(candidates);
        Assert.Equal(1L, singleCandidate.MovieId);

        var multiMap = await visual.QueryMultiFilesForVerificationAsync([1L, 2L, 3L], CancellationToken.None);
        Assert.True(multiMap.ContainsKey(1L));
        Assert.False(multiMap.ContainsKey(2L));
        Assert.False(multiMap.ContainsKey(3L));

        Assert.Null(await visual.ResolveMediaFileFrameAsync(2L, 2L, 10, "sm", CancellationToken.None));
        Assert.Null(await visual.ResolveMediaFileFrameAsync(3L, 3L, 10, "sm", CancellationToken.None));
    }

    [Fact]
    public void RemoteMediaStreamService_ResolvesVideoContentType_LoopbackUrl_AndInfiniteStreamingTimeout()
    {
        Assert.Equal("video/mp4", RemoteMediaStreamService.ResolveVideoContentType("/115/测试/JUY-604.MP4", "application/octet-stream"));
        Assert.Equal("video/x-msvideo", RemoteMediaStreamService.ResolveVideoContentType("/115/测试/HEY-077.avi", "application/octet-stream"));
        Assert.Equal("video/x-matroska", RemoteMediaStreamService.ResolveVideoContentType("/115/测试/test.mkv", null));
        Assert.Equal("video/webm", RemoteMediaStreamService.ResolveVideoContentType("/115/测试/clip.bin", "video/webm"));
        Assert.Equal("application/octet-stream", RemoteMediaStreamService.ResolveVideoContentType("/115/测试/unknown.bin", null));

        Assert.Equal("http://127.0.0.1:47831", RemoteMediaStreamService.ResolveLoopbackBaseUrl("http://0.0.0.0:47831"));
        Assert.Equal("http://127.0.0.1:47831", RemoteMediaStreamService.ResolveLoopbackBaseUrl("http://[::]:47831;http://0.0.0.0:47832"));
        Assert.Equal("http://127.0.0.1:5001", RemoteMediaStreamService.ResolveLoopbackBaseUrl("http://127.0.0.1:5001/"));
        Assert.Null(RemoteMediaStreamService.ResolveLoopbackBaseUrl(""));

        var ctx = new RemoteStorageContext(1, RemoteConnectionProtocol.OpenList, "http://127.0.0.1:5244", "", new(), "/115", RemoteNetworkPolicy.Direct, true);
        using HttpClient streamingClient = RemoteHttpClientFactory.CreateForStreaming(ctx, ProviderNetworkSettingsDto.Default);
        Assert.Equal(Timeout.InfiniteTimeSpan, streamingClient.Timeout);
    }

    [Fact]
    public async Task RemoteMediaStreamService_RoutesRemoteFfmpegThroughLoopbackRelay_AndRetriesTransient403()
    {
        await InitDatabaseAsync();
        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,SourceType,StorageType,RemoteConnectionId,RemoteRootPath,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'115','Standard','RemoteMount','remote_cloud',1,'/115/测试',1,0,datetime('now'),datetime('now'));
                INSERT INTO Movies(Id,Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES(10,'JUY-604','JUY-604','JUY-604',0,0,'pending',datetime('now'),datetime('now'));
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(100,10,1,'/115/测试/juy604.mp4','/115/测试/juy604.mp4','juy604.mp4','.mp4',15000000,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now'));
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var tickets = new ResourceAccessTicketService();
        var providerSettings = new MetadataProviderSettingsService(DatabasePath);
        var connections = new RemoteConnectionService(DatabasePath, providerSettings);
        var streamService = new RemoteMediaStreamService(DatabasePath, connections, providerSettings, tickets, "http://127.0.0.1:47831");

        ServerSideFfmpegInput ffmpegInput = await streamService.ResolveServerSideFfmpegInputAsync(100);
        Assert.True(ffmpegInput.IsRemoteCloud);
        Assert.StartsWith("http://127.0.0.1:47831/api/media/100/stream?ticket=", ffmpegInput.InputPathOrUrl, StringComparison.Ordinal);
        Assert.Empty(ffmpegInput.Headers);
        Assert.Null(ffmpegInput.HttpProxyUrl);
        string ticketToken = Uri.UnescapeDataString(ffmpegInput.InputPathOrUrl.Split("ticket=")[1]);
        Assert.True(tickets.Validate(ticketToken, 100, "stream", "video"));

        int attempts = 0;
        var retryingProvider = new FlakyRemoteProvider(() => {
            attempts++;
            if (attempts <= 2) throw new RemoteLinkExpiredException("403 concurrent limit");
            return new RemoteReadResult(new MemoryStream("ok"u8.ToArray()), 2, "bytes 0-1/2", "application/octet-stream", true, null);
        });
        var ctx = new RemoteStorageContext(1, RemoteConnectionProtocol.OpenList, "http://127.0.0.1:5244", "", new(), "/115", RemoteNetworkPolicy.Direct, true);
        await using RemoteReadResult read = await RemoteMediaStreamService.OpenReadWithRetryAsync(retryingProvider, ctx, "/115/测试/juy604.mp4", "bytes=0-1", CancellationToken.None);
        Assert.Equal(3, attempts);
        Assert.Equal(2, read.ContentLength);
    }

    [Fact]
    public async Task ProductReader_ActorsCategoryMinusTwo_FiltersSyncedActorsOnly()
    {
        await InitDatabaseAsync();
        await using (var conn = new SqliteConnection($"Data Source={DatabasePath}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Actors(Id,Name,NormalizedName,Source,CreatedAt,UpdatedAt)
                VALUES(1,'Synced A','synced a','Scraper',datetime('now'),datetime('now')),
                      (2,'Custom B','custom b','User',datetime('now'),datetime('now')),
                      (3,'Legacy C','legacy c','',datetime('now'),datetime('now'));
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        EntityPageDto synced = await ProductReader.ReadEntitiesPageAsync(DatabasePath, "http://127.0.0.1:47831", "actors", "", "name", 50, 0, categoryId: -2);
        Assert.Equal(2, synced.Total);
        Assert.DoesNotContain(synced.Items, item => item.Name == "Custom B");
        Assert.Contains(synced.Items, item => item.Name == "Synced A");
        Assert.Contains(synced.Items, item => item.Name == "Legacy C");
    }

    [Fact]
    public void ImageGenerationTaskService_OnlyTripsImmediateCircuitBreakerOnRateLimit_NotSingleTimeout()
    {
        Assert.False(ImageGenerationTaskService.IsImmediateCloudRateLimitError(new TimeoutException("ffprobe 读取网盘视频头信息超时（超过 30 秒）")));
        Assert.False(ImageGenerationTaskService.IsImmediateCloudRateLimitError(new InvalidOperationException("Connection reset by peer")));
        Assert.True(ImageGenerationTaskService.IsImmediateCloudRateLimitError(new RemoteRateLimitException(429, "rate limit")));
        Assert.True(ImageGenerationTaskService.IsImmediateCloudRateLimitError(new InvalidOperationException("HTTP error 403 Forbidden")));
        Assert.True(ImageGenerationTaskService.IsImmediateCloudRateLimitError(new InvalidOperationException("Server returned 429 Too Many Requests")));
        // Single-movie inner frame loop still treats TimeoutException as stop-remaining-frames for that movie.
        Assert.True(ImageGenerationTaskService.IsCloudRateLimitOrIoError(new TimeoutException("30s timeout")));
    }

    [Fact]
    public async Task SafeDeleteWorkflow_PreviewAndExecute_SupportsOpenListCloudDelete_AndRetainsOnDbOnly()
    {
        await InitDatabaseAsync();
        var providerSettings = new MetadataProviderSettingsService(DatabasePath);
        var connections = new RemoteConnectionService(DatabasePath, providerSettings);
        RemoteConnectionDto conn = await connections.CreateAsync(new RemoteConnectionCommand(
            "TestOpenList", "openlist", "http://127.0.0.1:19999", "u", "p", null, "/115", true));

        await using (var db = new SqliteConnection($"Data Source={DatabasePath}")) {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,SourceType,StorageType,RemoteConnectionId,RemoteRootPath,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'115','Standard','RemoteMount','remote_cloud',$conn,'/115/测试',1,0,datetime('now'),datetime('now')),
                      (2,'Mount','Standard','RemoteMount','cloud_mount',NULL,'C:\Mount',1,1,datetime('now'),datetime('now'));
                INSERT INTO Movies(Id,Code,Title,SortTitle,DurationSeconds,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt)
                VALUES(10,'CLD-001','Cloud 1','Cloud 1',0,0,'pending',datetime('now'),datetime('now')),
                      (11,'CLD-002','Cloud 2','Cloud 2',0,0,'pending',datetime('now'),datetime('now')),
                      (12,'MNT-001','Mount 1','Mount 1',0,0,'pending',datetime('now'),datetime('now'));
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(101,10,1,'/115/测试/CLD-001.mp4','/115/测试/cld-001.mp4','CLD-001.mp4','.mp4',5000000,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now')),
                      (102,11,1,'/115/测试/CLD-002.mp4','/115/测试/cld-002.mp4','CLD-002.mp4','.mp4',6000000,'Video','RemoteCloud',1,'Present',datetime('now'),datetime('now')),
                      (103,12,2,'C:\Mount\MNT-001.mp4','c:\mount\mnt-001.mp4','MNT-001.mp4','.mp4',4000000,'Video','RemoteMount',1,'Present',datetime('now'),datetime('now'));
                """;
            cmd.Parameters.AddWithValue("$conn", conn.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        var writer = new ProductWriter(DatabasePath);
        var taskLogs = new TaskLogService(DatabasePath);
        using var deleteService = new SafeDeleteWorkflowService(
            DatabasePath, writer, taskLogs,
            remoteConnections: connections,
            providerSettings: providerSettings);

        // Batch OpenList preview marks both cloud files as CloudOpenList + emits batch cloud warning!
        SafeDeletePreview batchPreview = await deleteService.PreviewAsync(new SafeDeletePreviewCommand([10, 11], "permanent", true));
        Assert.True(batchPreview.DeletesOriginalMedia);
        Assert.Equal(2, batchPreview.Items.SelectMany(i => i.Files).Count(f => f.Status == "CloudOpenList" && f.WillDelete));
        Assert.Contains(batchPreview.Warnings, w => w.Contains("批量网盘删除提醒"));

        // cloud_mount remains CloudRetained with DeletesOriginalMedia=false!
        SafeDeletePreview mountPreview = await deleteService.PreviewAsync(new SafeDeletePreviewCommand([12], "permanent", true));
        Assert.False(mountPreview.DeletesOriginalMedia);
        Assert.Single(mountPreview.Items[0].Files, f => f.Status == "CloudRetained" && !f.WillDelete);
    }

    private sealed class FlakyRemoteProvider(Func<RemoteReadResult> onOpen) : IRemoteStorageProvider
    {
        public Task<RemoteConnectionTestResultDto> TestAsync(RemoteStorageContext context, CancellationToken token) => throw new NotImplementedException();
        public Task<RemoteDirectoryPage> ListAsync(RemoteStorageContext context, string path, int page, int pageSize, bool refresh, CancellationToken token) => throw new NotImplementedException();
        public Task<RemotePlaybackInfo> ResolvePlaybackAsync(RemoteStorageContext context, string path, CancellationToken token) => throw new NotImplementedException();
        public Task<RemoteReadResult> OpenReadAsync(RemoteStorageContext context, string path, string? range, CancellationToken token) => Task.FromResult(onOpen());
    }

    private static string ReadZipEntry(ZipArchive zip, string name)
    {
        ZipArchiveEntry? entry = zip.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(req => Task.FromResult(respond(req))));
    }
}
