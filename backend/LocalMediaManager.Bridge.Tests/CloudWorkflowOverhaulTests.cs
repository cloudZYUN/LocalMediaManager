using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class CloudWorkflowOverhaulTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-cloud-overhaul-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public CloudWorkflowOverhaulTests()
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
    public void WebDavParsePropfind_StripsBaseUriPathPrefix_AndPreventsDoubleDav()
    {
        var context = new RemoteStorageContext(1, RemoteConnectionProtocol.WebDav, "http://nas:5244/dav",
            "", new RemoteConnectionSecret(), "/", RemoteNetworkPolicy.Direct, RiskControlEnabled: true);
        const string xml = """
            <?xml version="1.0"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/115/movie.mp4</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength>123</d:getcontentlength></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;

        IReadOnlyList<RemoteDirectoryEntry> entries = WebDavStorageProvider.ParsePropfind(xml, context, "/115");
        RemoteDirectoryEntry entry = Assert.Single(entries);
        Assert.Equal("/115/movie.mp4", entry.Path);

        string url = WebDavStorageProvider.BuildWebDavUrl(context.BaseUrl, entry.Path);
        Assert.Single(Regex.Matches(url, "/dav/", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void CloudScan_ShouldReadNextPage_StopsOnFullSinglePage()
    {
        Assert.False(CloudLibraryScanService.ShouldReadNextPage(1, 250, 250, 250, 0));
        Assert.False(CloudLibraryScanService.ShouldReadNextPage(1, 200, 250, 250, 0));
    }

    [Fact]
    public void ValidateCleanup_AllowsCleanEmptyDirectoryWhileBlockingUnreachableRoot()
    {
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, true, 5, 5, allowEmptySmallLibrary: false).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(true, true, 12, 12, allowEmptySmallLibrary: true).Allowed);
        Assert.False(CloudLibraryPolicy.ValidateCleanup(false, true, 5, 5, allowEmptySmallLibrary: true).Allowed);
    }

    [Fact]
    public void CloudLibraryScan_ComputeFolderRelativePath_AndIsPathUnderRoot()
    {
        Assert.Equal("S01/EP01.mp4",
            CloudLibraryScanService.ComputeFolderRelativePath("/115/短剧", "/115/短剧/S01/EP01.mp4"));
        Assert.True(CloudLibraryScanService.IsPathUnderRoot("/115/短剧", "/115/短剧/S01/EP01.mp4"));
        Assert.False(CloudLibraryScanService.IsPathUnderRoot("/115/短剧", "/115/其它/EP01.mp4"));
    }

    [Fact]
    public async Task LibraryWorkflowService_CloudAllowsStandardLocalFolder_RejectsImported()
    {
        using var service = new LibraryWorkflowService(Database);
        LibraryMutationResult standard = await service.CreateLibraryAsync(new LibraryCommand(
            "Cloud Standard", null, true, [], LibraryType: "Standard", StorageType: "remote_cloud",
            RemoteConnectionId: 1, RemoteRootPath: "/115/standard"));
        LibraryMutationResult local = await service.CreateLibraryAsync(new LibraryCommand(
            "Cloud Local", null, true, [], LibraryType: "Local", StorageType: "remote_cloud",
            RemoteConnectionId: 1, RemoteRootPath: "/115/local"));
        LibraryMutationResult folder = await service.CreateLibraryAsync(new LibraryCommand(
            "Cloud Folder", null, true, [], LibraryType: "Folder", StorageType: "remote_cloud",
            RemoteConnectionId: 1, RemoteRootPath: "/115/folder"));
        Assert.True(standard.Id > 0);
        Assert.True(local.Id > 0);
        Assert.True(folder.Id > 0);

        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var folderCommand = verify.CreateCommand();
        folderCommand.CommandText = "SELECT COALESCE(IsFolder,0),LibraryType FROM Libraries WHERE Id=$id";
        folderCommand.Parameters.AddWithValue("$id", folder.Id);
        await using var folderRow = await folderCommand.ExecuteReaderAsync();
        Assert.True(await folderRow.ReadAsync());
        Assert.Equal(1L, folderRow.GetInt64(0));

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateLibraryAsync(new LibraryCommand(
            "Cloud Imported", null, true, [], LibraryType: "Imported", StorageType: "remote_cloud",
            RemoteConnectionId: 1, RemoteRootPath: "/115")));

        string mount = Path.Combine(root, "cloud-mount");
        Directory.CreateDirectory(mount);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateLibraryAsync(new LibraryCommand(
            "Mount Imported", null, true, [new LibraryFolderCommand(mount)], LibraryType: "Imported",
            StorageType: "cloud_mount", RemoteConnectionId: 1, RemoteRootPath: "/115")));
    }

    [Fact]
    public async Task LibraryWorkflowService_UpdateCloudRootMarksOutOfRootMediaFilesMissing()
    {
        using var service = new LibraryWorkflowService(Database);
        LibraryMutationResult created = await service.CreateLibraryAsync(new LibraryCommand(
            "Cloud Root", null, true, [], LibraryType: "Standard", StorageType: "remote_cloud",
            RemoteConnectionId: 1, RemoteRootPath: "/115/dirA"));
        await using (var connection = new SqliteConnection($"Data Source={Database}")) {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO Movies(Id,Code,Title,IsScraped,ScrapeStatus,CreatedAt,UpdatedAt,ImportedAt)
                VALUES(1,'ROOT-001','Root One',0,'pending',$at,$at,$at),
                      (2,'ROOT-002','Root Two',0,'pending',$at,$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,$library,'/115/dirA/ROOT-001.mp4','/115/dira/root-001.mp4','ROOT-001.mp4','.mp4',10,'Video','RemoteCloud',1,'Present',$at,$at),
                      (2,2,$library,'/115/dirA/ROOT-002.mp4','/115/dira/root-002.mp4','ROOT-002.mp4','.mp4',10,'Video','RemoteCloud',0,'Present',$at,$at);
                """;
            insert.Parameters.AddWithValue("$library", created.Id);
            insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        await service.UpdateLibraryAsync(created.Id, new LibraryCommand(
            "Cloud Root", null, true, [], LibraryType: "Standard", StorageType: "remote_cloud",
            RemoteConnectionId: 1, RemoteRootPath: "/115/dirB"));

        await using var verify = new SqliteConnection($"Data Source={Database}");
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM MediaFiles WHERE LibraryId=$library AND ExistsState='Missing'";
        check.Parameters.AddWithValue("$library", created.Id);
        Assert.Equal(2L, Convert.ToInt64(await check.ExecuteScalarAsync()));
    }
}
