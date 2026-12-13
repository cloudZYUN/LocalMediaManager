using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class QaRemediationAndRuntimeLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lmm-qa-rem-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "data", "LocalMediaManager.db");

    public QaRemediationAndRuntimeLogTests()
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
    public void AccessLockEnforcesRateLimitOnDisableAndConfigureAndFailsClosedOnCorruptConfig()
    {
        var tickets = new ResourceAccessTicketService();
        var service = new AccessLockService(DatabasePath, tickets);
        Assert.True(service.Configure(new("secret-123", "secret-123", "问题", "答案"), new DefaultHttpContext()).Success);

        // 5 failed Disable attempts trigger lockout (SEC-P0-2)
        for (int i = 0; i < 5; i++) {
            AccessLockResultDto bad = service.Disable("wrong-pass", new DefaultHttpContext());
            Assert.False(bad.Success);
        }
        AccessLockResultDto blocked = service.Disable("secret-123", new DefaultHttpContext());
        Assert.False(blocked.Success);
        Assert.True(blocked.RetryAfterSeconds > 0);

        // Corrupt access-lock.json must fail CLOSED, never open (SEC-P0-2)
        File.WriteAllText(service.ConfigPath, "{corrupt json!!!");
        var restarted = new AccessLockService(DatabasePath, tickets);
        Assert.True(restarted.IsEnabled);
        Assert.True(restarted.IsCorrupted);
        Assert.False(restarted.IsUnlocked(new DefaultHttpContext()));
        Assert.True(restarted.Status(new DefaultHttpContext()).Locked);
        Assert.False(restarted.Unlock(new("secret-123"), new DefaultHttpContext()).Success);
    }

    [Fact]
    public void AccessLockRejectsQueryAccessTokenAndRevokesTicketsOnLock()
    {
        var tickets = new ResourceAccessTicketService();
        var service = new AccessLockService(DatabasePath, tickets);
        Assert.True(service.Configure(new("secret-123", "secret-123", "问题", "答案"), new DefaultHttpContext()).Success);
        AccessLockResultDto unlocked = service.Unlock(new("secret-123"), new DefaultHttpContext());
        Assert.True(unlocked.Success);

        // DEC-027: URL ?access_token= must never unlock
        var queryCtx = new DefaultHttpContext();
        queryCtx.Request.QueryString = new QueryString($"?access_token={unlocked.AccessToken}");
        Assert.False(service.IsUnlocked(queryCtx));

        // Issuing a resource ticket and locking must revoke it immediately
        ResourceAccessTicket ticket = tickets.Issue(42, "image", TimeSpan.FromMinutes(10), "movie");
        Assert.True(tickets.ValidateForRequestPath(ticket.Token, "/api/images/42/primary"));
        var lockCtx = new DefaultHttpContext();
        lockCtx.Request.Headers["X-LMM-Access-Token"] = unlocked.AccessToken;
        service.Lock(lockCtx);
        Assert.False(tickets.ValidateForRequestPath(ticket.Token, "/api/images/42/primary"));
    }

    [Fact]
    public async Task OrphanMovieCleanupPreservesLegacyNullLibraryMoviesAndRequiresConfirmation()
    {
        await InitDatabaseAsync();
        await using (var db = new SqliteConnection($"Data Source={DatabasePath}")) {
            await db.OpenAsync();
            await using (var pragma = db.CreateCommand()) {
                pragma.CommandText = "PRAGMA foreign_keys = OFF;";
                await pragma.ExecuteNonQueryAsync();
            }
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'Active','Standard','local',1,0,$at,$at);
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'LEGACY-001','Legacy Unassigned',0,'pending',$at,$at,$at),
                      (2,'DELETED-LIB-001','Deleted Lib Movie',0,'pending',$at,$at,$at),
                      (3,'ACTIVE-001','Active Movie',0,'pending',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,NULL,'D:\legacy\LEGACY-001.mp4','d:\legacy\legacy-001.mp4','LEGACY-001.mp4','.mp4',10,'Video','Local',1,'Present',$at,$at),
                      (2,2,999,'D:\gone\DELETED-LIB-001.mp4','d:\gone\deleted-lib-001.mp4','DELETED-LIB-001.mp4','.mp4',10,'Video','Local',1,'Present',$at,$at),
                      (3,3,1,'D:\active\ACTIVE-001.mp4','d:\active\active-001.mp4','ACTIVE-001.mp4','.mp4',10,'Video','Local',1,'Present',$at,$at);
                """;
            cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        var cleanup = new OrphanMovieCleanupService(DatabasePath);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cleanup.ExecuteConfirmedAsync("invalid-token"));

        OrphanMovieCleanupPreviewDto preview = await cleanup.PreviewAsync();
        Assert.Equal(1L, preview.OrphanMovieCount);
        Assert.Equal(1L, preview.OrphanFileCount);
        Assert.Single(preview.Items);
        Assert.Equal("DELETED-LIB-001", preview.Items[0].Code);

        OrphanMovieCleanupExecuteResultDto result = await cleanup.ExecuteConfirmedAsync(preview.ConfirmationToken);
        Assert.Equal(1L, result.RemovedMovies);
        Assert.Equal(1L, result.RemovedFiles);

        await using var verify = new SqliteConnection($"Data Source={DatabasePath}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM Movies WHERE Id IN (1,3)";
        Assert.Equal(2L, Convert.ToInt64(await check.ExecuteScalarAsync()));
        check.CommandText = "SELECT COUNT(*) FROM Movies WHERE Id=2";
        Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Migration0049AllowsVttAndSsaCloudSubtitles()
    {
        await InitDatabaseAsync();
        await using var db = new SqliteConnection($"Data Source={DatabasePath}");
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Libraries(Id,Name,LibraryType,StorageType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
            VALUES(1,'Cloud','Standard','remote_cloud',1,0,$at,$at);
            INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
            VALUES(1,'SUB-001','Sub Test',0,'pending',$at,$at,$at);
            INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
            VALUES(1,1,1,'/SUB-001.mp4','/sub-001.mp4','SUB-001.mp4','.mp4',10,'Video','RemoteCloud',1,'Present',$at,$at);
            INSERT INTO CloudSubtitleFiles(MovieId,MediaFileId,LibraryId,RelativePath,FileName,Format,CreatedAt,UpdatedAt)
            VALUES(1,1,1,'/SUB-001.vtt','SUB-001.vtt','vtt',$at,$at),
                  (1,1,1,'/SUB-001.ssa','SUB-001.ssa','ssa',$at,$at);
            """;
        cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        Assert.Equal(5, await cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task RemoteHttpTransportStripsAuthAndCookieAcrossOrigins()
    {
        var seenAuth = new List<string?>();
        var seenCookie = new List<string?>();
        using var handler = new StubHttpHandler(req => {
            seenAuth.Add(req.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : null);
            seenCookie.Add(req.Headers.TryGetValues("Cookie", out var c) ? string.Join(",", c) : null);
            if (req.RequestUri!.Host == "origin.local") {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://cdn.other.example/video.mp4");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        using var client = new HttpClient(handler);
        var req = new HttpRequestMessage(HttpMethod.Get, "http://origin.local/file");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer top-secret");
        req.Headers.TryAddWithoutValidation("Cookie", "sid=secret-cookie");
        using HttpResponseMessage resp = await RemoteHttpTransport.SendAsync(client, req, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("Bearer top-secret", seenAuth[0]);
        Assert.Null(seenAuth[1]);
        Assert.Equal("sid=secret-cookie", seenCookie[0]);
        Assert.Null(seenCookie[1]);
    }

    [Fact]
    public async Task OpenListAuthNullDataProducesFriendlyErrorMessage()
    {
        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent("""{"code":400,"message":"password is incorrect","data":null}""", Encoding.UTF8, "application/json"),
        });
        // Invoke OpenList login failure indirectly through a local loopback HTTP listener
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serverTask = Task.Run(async () => {
            using var tcp = await listener.AcceptTcpClientAsync();
            using var stream = tcp.GetStream();
            byte[] buf = new byte[4096];
            _ = await stream.ReadAsync(buf);
            string json = """{"code":400,"message":"password is incorrect","data":null}""";
            string http = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(http));
        });

        var provider = new OpenListStorageProvider(ProviderNetworkSettingsDto.Default);
        var context = new RemoteStorageContext(0, RemoteConnectionProtocol.OpenList, $"http://127.0.0.1:{port}",
            "baduser", new RemoteConnectionSecret("badpass", ""), "/", RemoteNetworkPolicy.Direct, true, DirectoryThrottleMs: 0);
        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => provider.TestAsync(context, CancellationToken.None));
        Assert.Contains("OpenList 登录失败", ex.Message);
        Assert.Contains("password is incorrect", ex.Message);
        Assert.DoesNotContain("JsonValueKind", ex.Message);
        await serverTask;
    }

    [Fact]
    public async Task JavinizerProviderParsesHealthVersionAndDefaultR18Hint()
    {
        using var handler = new StubHttpHandler(req => {
            if (req.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal)) {
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"status":"ok","scrapers":["r18dev"],"version":"v1.8.1"}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        });
        var provider = new JavinizerProvider((_, _) => new HttpClient(handler, disposeHandler: false));
        var ctx = new MetadataProviderContext(
            SettingsDefaults.Unified.MetaTube,
            SettingsDefaults.JavBus,
            Network: ProviderNetworkSettingsDto.Default) {
            Amane = SettingsDefaults.Amane,
            Javinizer = new JavinizerSettingsDto(true, "http://127.0.0.1:8765/", "tok-123", 90, true, true),
        };

        ProviderConnectionResult res = await provider.TestConnectionAsync(ctx, CancellationToken.None);
        Assert.True(res.Success);
        Assert.Contains("v1.8.1", res.Message);
        Assert.Contains("r18dev", res.Message);
    }

    [Fact]
    public async Task RuntimeLogServiceExportsEightPartRedactedZipBundle()
    {
        await InitDatabaseAsync();
        using var perf = new PerformanceDiagnosticsService(_root, DatabasePath);
        var logs = new RuntimeLogService(_root, DatabasePath, perf);
        logs.AppendAppLog("ERROR", "Sync", "Authorization: Bearer super-secret-token file=D:\\Movies\\SONE-521.mp4");
        logs.AppendCloudLog("WARN", "OpenList", "https://cdn.example/a?sign=abc999&token=secret123");

        RuntimeLogStatusDto status = logs.Status();
        Assert.Equal("normal", status.Mode);
        Assert.True(status.RecentErrorCount >= 2);

        RuntimeLogExportResult exported = await logs.CreateExportAsync(new RuntimeLogExportCommand(
            HideMediaFileNames: true,
            FrontendErrors: [new FrontendErrorEntryDto(DateTimeOffset.UtcNow.ToString("O"), "api_error", "GET /api/x?token=mysecret failed", "#/media", "1440x900", "/api/x?token=mysecret", 502)],
            DesktopSnapshot: new DesktopLogSnapshotDto("desktop token=desk999", "Docker 运行中: true", "Windows 桌面端（本机模式）")));

        Assert.True(File.Exists(exported.Path));
        using ZipArchive zip = ZipFile.OpenRead(exported.Path);
        string[] names = zip.Entries.Select(e => e.FullName).ToArray();
        Assert.Contains("00-summary.txt", names);
        Assert.Contains("bridge-app.log", names);
        Assert.Contains("desktop.log", names);
        Assert.Contains("docker-scrapers.txt", names);
        Assert.Contains("cloud-remote.log", names);
        Assert.Contains("recent-tasks.json", names);
        Assert.Contains("frontend-errors.json", names);

        static string ReadEntry(ZipArchive z, string name)
        {
            using var reader = new StreamReader(z.GetEntry(name)!.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }

        string appLog = ReadEntry(zip, "bridge-app.log");
        Assert.DoesNotContain("super-secret-token", appLog);
        Assert.DoesNotContain("SONE-521.mp4", appLog);
        Assert.Contains("<media-path-hidden>", appLog);

        string cloudLog = ReadEntry(zip, "cloud-remote.log");
        Assert.DoesNotContain("abc999", cloudLog);
        Assert.DoesNotContain("secret123", cloudLog);

        string desktopLog = ReadEntry(zip, "desktop.log");
        Assert.DoesNotContain("desk999", desktopLog);

        string feJson = ReadEntry(zip, "frontend-errors.json");
        Assert.DoesNotContain("mysecret", feJson);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
