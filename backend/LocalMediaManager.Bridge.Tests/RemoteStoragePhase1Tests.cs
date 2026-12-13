using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class RemoteStoragePhase1Tests : IDisposable
{
    [Fact]
    public void WebDavPathSegmentsEscapeReservedAndUnicodeCharacters()
    {
        string url = WebDavStorageProvider.BuildWebDavUrl("http://nas.local/dav", "/影片 + # % & 日文/abc.srt");
        Assert.Contains("%E7%89%87", url, StringComparison.Ordinal);
        Assert.Contains("%2B", url, StringComparison.Ordinal);
        Assert.Contains("%23", url, StringComparison.Ordinal);
        Assert.Contains("%25", url, StringComparison.Ordinal);
        Assert.Contains("%26", url, StringComparison.Ordinal);
        Assert.Contains("%E6%97%A5%E6%96%87", url, StringComparison.Ordinal);
        Assert.Contains("%20", url, StringComparison.Ordinal);
    }
    private readonly string root = Path.Combine(Path.GetTempPath(), $"lmm-remote-{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(root, "lmm.db");

    public RemoteStoragePhase1Tests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, recursive: true); } catch { } }

    [Fact]
    public void SignedRawUrlsAreRedactedFromErrors()
    {
        string value = RemoteConnectionService.RedactSignedUrls("failed https://cdn/x?token=secret&sign=abc&name=ok");
        Assert.DoesNotContain("secret", value, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", value, StringComparison.Ordinal);
        Assert.Contains("name=ok", value, StringComparison.Ordinal);
    }

    [Fact]
    public void SecretProtectorRoundTripsAndNeverStoresPlaintext()
    {
        var protector = new RemoteSecretProtector(DatabasePath);
        string cipher = protector.Protect("超级-secret-token");
        Assert.DoesNotContain("超级", cipher);
        Assert.Equal("超级-secret-token", protector.Unprotect(cipher));
    }

    [Fact]
    public async Task ConnectionStoreReturnsOnlyCredentialReadyFlags()
    {
        await DatabaseUpgradeRunner.InitializeFreshAsync(root);
        string migratedDb = Path.Combine(root, "data", "LocalMediaManager.db");
        var store = new RemoteConnectionStore(migratedDb);
        RemoteConnectionDto created = await store.CreateAsync(
            new RemoteConnectionCommand("家庭网盘", "openlist", "https://openlist.example.test", "alice", Password: "secret", RootPath: "/media"),
            new RemoteConnectionSecret("secret", ""), "openlist");
        Assert.True(created.HasCredential);
        Assert.True(created.TokenReady);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(created), StringComparison.OrdinalIgnoreCase);
        Assert.Single(await store.ListAsync());
        Assert.Equal("secret", (await store.ReadSecretAsync((await store.GetAsync(created.Id))!)).Password);
    }

    [Fact]
    public void OpenListListParserKeepsPaginationAndCacheFlag()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {"content":[{"name":"Movies","is_dir":true,"size":0,"modified":"2026-01-01"},{"name":"a.mp4","is_dir":false,"size":123}],"total":42}
            """);
        RemoteDirectoryPage page = OpenListStorageProvider.ParseList(document.RootElement, "/media", 2, 25, false);
        Assert.Equal(42, page.Total);
        Assert.Equal(2, page.Page);
        Assert.Equal(25, page.PageSize);
        Assert.True(page.FromCache);
        Assert.Equal("/media/Movies", page.Entries[0].Path);
        Assert.True(page.Entries[0].IsDirectory);
        Assert.Equal("a.mp4", page.Entries[1].Name);
    }

    [Fact]
    public void CloudScanReadsEveryPageUntilTotalOrShortPage()
    {
        Assert.True(CloudLibraryScanService.ShouldReadNextPage(1, 200, 200, 1000, 0));
        Assert.True(CloudLibraryScanService.ShouldReadNextPage(4, 200, 200, 1000, 0));
        Assert.False(CloudLibraryScanService.ShouldReadNextPage(5, 200, 200, 1000, 0));
        Assert.False(CloudLibraryScanService.ShouldReadNextPage(1, 200, 190, 0, 0));
        Assert.True(CloudLibraryScanService.ShouldReadNextPage(2, 200, 148, 900, 348));
        Assert.True(CloudLibraryScanService.ShouldReadNextPage(1, 200, 200, 0, 0));
        Assert.False(CloudLibraryScanService.ShouldReadNextPage(1, 200, 200, 0, 5000));
    }

    [Fact]
    public async Task OpenListEntriesWithMissingOptionalMetadataWriteAsDbNull()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {"content":[{"name":"nullable.mp4","is_dir":false,"size":123,"modified":null,"sign":null,"hash":null}],"total":1}
            """);
        RemoteDirectoryPage page = OpenListStorageProvider.ParseList(document.RootElement, "/media", 1, 25, false);
        RemoteDirectoryEntry entry = Assert.Single(page.Entries);
        Assert.Null(entry.ModifiedAt);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand()) {
            create.CommandText = "CREATE TABLE ScanValues(Path TEXT, Modified TEXT, Sign TEXT, Hash TEXT, PartIndex INTEGER, Size INTEGER)";
            await create.ExecuteNonQueryAsync();
        }
        await using (var insert = connection.CreateCommand()) {
            insert.CommandText = "INSERT INTO ScanValues(Path,Modified,Sign,Hash,PartIndex,Size) VALUES($path,$modified,$sign,$hash,$part,$size)";
            insert.Parameters.AddWithValueSafe("$path", entry.Path);
            insert.Parameters.AddWithValueSafe("$modified", entry.ModifiedAt);
            insert.Parameters.AddWithValueSafe("$sign", null);
            insert.Parameters.AddWithValueSafe("$hash", null);
            insert.Parameters.AddWithValueSafe("$part", (int?)null);
            insert.Parameters.AddWithValueSafe("$size", entry.Size);
            await insert.ExecuteNonQueryAsync();
        }
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT Path,Modified,Sign,Hash,PartIndex,Size FROM ScanValues";
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("/media/nullable.mp4", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
        Assert.True(reader.IsDBNull(2));
        Assert.True(reader.IsDBNull(3));
        Assert.True(reader.IsDBNull(4));
        Assert.Equal(123, reader.GetInt64(5));
    }

    [Fact]
    public void WebDavPropfindParserHandlesNamesAndCollections()
    {
        const string xml = """
            <?xml version="1.0"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response><d:href>/dav/media/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response>
              <d:response><d:href>/dav/media/电影/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response>
              <d:response><d:href>/dav/media/abc.mp4</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>99</d:getcontentlength><d:getlastmodified>2026-01-01</d:getlastmodified></d:prop></d:propstat></d:response>
            </d:multistatus>
            """;
        var context = new RemoteStorageContext(1, RemoteConnectionProtocol.WebDav, "https://dav.example.test/dav", "u", new("p"), "/media", RemoteNetworkPolicy.Direct, true);
        IReadOnlyList<RemoteDirectoryEntry> entries = WebDavStorageProvider.ParsePropfind(xml, context, "/media");
        Assert.Equal(2, entries.Count);
        Assert.Equal("电影", entries[0].Name);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal(99, entries[1].Size);
    }

    [Fact]
    public async Task RedirectFollowsInsideSameTransport()
    {
        var handler = new RedirectHandler();
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openlist.example.test/api/fs/get");
        using HttpResponseMessage response = await RemoteHttpTransport.SendAsync(client, request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Requests);
        Assert.Equal("https://cdn.example.test/file.mp4", handler.LastUri);
    }

    [Fact]
    public void DirectBypassDomainsAreNormalizedAndApplied()
    {
        ProviderNetworkSettingsDto clean = MetadataProviderSettingsService.NormalizeNetwork(
            new("System", "", DirectBypassDomains: ".Example.com, bad_host;115.com,example.com"));
        Assert.Equal("example.com,115.com", clean.DirectBypassDomains);
        Assert.True(NetworkChannelPolicy.IsAlwaysDirectHost("media.example.com", clean.DirectBypassDomains));
        Assert.False(NetworkChannelPolicy.IsAlwaysDirectHost("other.test", clean.DirectBypassDomains));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5244", true)]
    [InlineData("http://192.168.1.20:5244", true)]
    [InlineData("https://115.com", true)]
    [InlineData("https://cdn.115cdn.net", true)]
    [InlineData("https://quark.cn", true)]
    [InlineData("https://example.com", false)]
    public void AlwaysDirectPolicyCoversLocalAndCloudDomains(string url, bool direct) =>
        Assert.Equal(direct, NetworkChannelPolicy.IsAlwaysDirectHost(new Uri(url).Host));

    [Fact]
    public void CleanupGuardBlocksInaccessibleRootWhileAllowingCleanCloudDeletions()
    {
        Assert.False(CloudLibraryPolicy.ValidateCleanup(false, false, 10, 2).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, true, 10, 2).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, false, 100, 51).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, false, 100, 20).Allowed);
    }

    [Fact]
    public void ProbeJsonParsesDurationResolutionAndCodecs()
    {
        const string json = """
            {"format":{"duration":"123.9"},"streams":[
              {"codec_type":"video","codec_name":"h264","width":1920,"height":1080},
              {"codec_type":"audio","codec_name":"aac"}]}
            """;
        MediaProbeResult result = MediaProbeService.ParseProbeJson(7, json);
        Assert.Equal(124, result.DurationSeconds);
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
        Assert.Equal("h264", result.VideoCodec);
        Assert.Equal("aac", result.AudioCodec);
    }

    [Fact]
    public void IncrementalPlanSkipsUnchangedAndReconcilesMovesBeforeDelete()
    {
        var existing = new[]
        {
            new CloudExistingFile(1, 10, "/old/a.mp4", "a.mp4", 100, "ABC-001"),
            new CloudExistingFile(2, 11, "/same/b.mp4", "b.mp4", 200, "ABC-002"),
            new CloudExistingFile(3, 12, "/gone/c.mp4", "c.mp4", 300, "ABC-003"),
        };
        var discovered = new[]
        {
            new CloudDiscoveredFile("/new/a.mp4", "renamed.mp4", 100, "ABC-001"),
            new CloudDiscoveredFile("/same/b.mp4", "b.mp4", 200, "ABC-002"),
            new CloudDiscoveredFile("/new/d.mp4", "d.mp4", 400, "ABC-004"),
        };
        CloudScanPlan plan = CloudScanReconciliation.BuildPlan(existing, discovered);
        Assert.Single(plan.Moved);
        Assert.Equal(1, plan.Moved[0].Existing.MediaFileId);
        Assert.Single(plan.Unchanged);
        Assert.Single(plan.Added);
        Assert.Single(plan.Missing);
        Assert.Equal(3, plan.Missing[0].MediaFileId);
        Assert.False(CloudScanReconciliation.CanCleanup(true, 0, true, true, false, 100, 10).Allowed);
        Assert.False(CloudScanReconciliation.CanCleanup(false, 0, false, true, false, 100, 10).Allowed);
        Assert.True(CloudScanReconciliation.CanCleanup(true, 0, false, true, false, 100, 10).Allowed);
    }

    [Fact]
    public void MissingCloudFileRestoresOnSamePathAndSmallLibraryIsNotGuardBlocked()
    {
        var existing = new[]
        {
            new CloudExistingFile(1, 10, "/cloud/missing.mp4", "missing.mp4", 100, "ABC-001", Missing: true),
            new CloudExistingFile(2, 11, "/cloud/gone.mp4", "gone.mp4", 200, "ABC-002", Missing: true),
        };
        var discovered = new[]
        {
            new CloudDiscoveredFile("/cloud/missing.mp4", "missing.mp4", 100, "ABC-001"),
            new CloudDiscoveredFile("/cloud/new.mp4", "new.mp4", 300, "ABC-003"),
        };
        CloudScanPlan plan = CloudScanReconciliation.BuildPlan(existing, discovered);
        Assert.Single(plan.Restored!);
        Assert.Equal(1, plan.Restored![0].Existing.MediaFileId);
        Assert.DoesNotContain(plan.Added, item => item.Path == "/cloud/missing.mp4");
        Assert.Single(plan.Missing);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, false, 10, 5).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, false, 100, 20).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, false, 100, 31).Allowed);
        Assert.False(CloudLibraryPolicy.ValidateCleanup(false, false, 100, 31).Allowed);
    }

    [Fact]
    public async Task CompleteCloudScanMarksMissingFilesAsMissing()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        await using (var create = db.CreateCommand()) {
            create.CommandText = "CREATE TABLE MediaFiles(Id INTEGER PRIMARY KEY, ExistsState TEXT, UpdatedAt TEXT)";
            await create.ExecuteNonQueryAsync();
            create.CommandText = "INSERT INTO MediaFiles VALUES(1,'Present','old'),(2,'Present','old')";
            await create.ExecuteNonQueryAsync();
        }
        await using var tx = (SqliteTransaction)await db.BeginTransactionAsync();
        int marked = await CloudLibraryScanService.MarkMissingAsync(db, tx,
            [new CloudExistingFile(1, 10, "/cloud/gone.mp4", "gone.mp4", 100)], CancellationToken.None);
        await tx.CommitAsync();
        Assert.Equal(1, marked);
        await using var verify = db.CreateCommand();
        verify.CommandText = "SELECT ExistsState FROM MediaFiles WHERE Id=1";
        Assert.Equal("Missing", (string?)await verify.ExecuteScalarAsync());
    }

    [Fact]
    public void PlaybackMissingAndRateLimitErrorsAreClassified()
    {
        var missing = new RemoteFileMissingException("云端文件已不存在或路径已变更。");
        Assert.Equal("CLOUD_FILE_MISSING", missing.Code);
        Assert.True(CloudLibraryPolicy.IsRateLimitedStatus(429));
        Assert.True(CloudLibraryPolicy.IsRateLimitedStatus(403));
        Assert.False(CloudLibraryPolicy.IsRateLimitedStatus(404));
        Assert.Contains("限流", CloudLibraryPolicy.RateLimitPauseMessage(429));
    }

    [Fact]
    public void CloudScanSkipsProbeAndCapsConcurrency()
    {
        Assert.True(CloudLibraryPolicy.ShouldSkipContentProbe(MediaLibraryStorageType.CloudMount));
        Assert.True(CloudLibraryPolicy.ShouldSkipContentProbe(MediaLibraryStorageType.RemoteCloud));
        Assert.False(CloudLibraryPolicy.ShouldSkipContentProbe(MediaLibraryStorageType.Local));
        Assert.Equal(2, CloudLibraryPolicy.ScanConcurrency(MediaLibraryStorageType.RemoteCloud, 8));
        Assert.True(CloudLibraryPolicy.ShouldDeleteSourceFiles(MediaLibraryStorageType.Local));
        Assert.False(CloudLibraryPolicy.ShouldDeleteSourceFiles(MediaLibraryStorageType.CloudMount));
        Assert.False(CloudLibraryPolicy.ShouldDeleteSourceFiles(MediaLibraryStorageType.RemoteCloud));
    }

    private sealed class RedirectHandler : HttpMessageHandler
    {
        public int Requests;
        public string? LastUri;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastUri = request.RequestUri?.ToString();
            if (Requests == 1) {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://cdn.example.test/file.mp4");
                return Task.FromResult(redirect);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
