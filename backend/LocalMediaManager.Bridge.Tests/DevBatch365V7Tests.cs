using LocalMediaManager.Bridge;
using LocalMediaManager.Migration;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class DevBatch365V7Tests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev365v7-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");

    public DevBatch365V7Tests()
    {
        Directory.CreateDirectory(root);
        DatabaseUpgradeRunner.InitializeFreshAsync(root).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private static byte[] CreateTestPngBytes(int width, int height, SKColor fill)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(fill);
        using SKImage img = SKImage.FromBitmap(bmp);
        using SKData data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public async Task ImageUploadStagingAcceptsMislabeledPngAsJpgAndOctetStreamWhileRejectingFakeHtml()
    {
        byte[] pngBytes = CreateTestPngBytes(64, 80, SKColors.CornflowerBlue);

        // 1. Real PNG saved with .jpg extension and declared image/jpeg
        using (var ms = new MemoryStream(pngBytes)) {
            IFormFile formFile = new FormFile(ms, 0, pngBytes.Length, "file", "saved-from-web.jpg") {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            await using StagedImageUpload staged = await ImageUploadStaging.StageAsync(formFile, temporaryRoot: root);
            Assert.True(staged.Validation.Valid);
            Assert.Equal(64, staged.Validation.Width);
            Assert.Equal(80, staged.Validation.Height);
        }

        // 2. Real PNG with application/octet-stream MIME
        using (var ms = new MemoryStream(pngBytes)) {
            IFormFile formFile = new FormFile(ms, 0, pngBytes.Length, "file", "avatar.png") {
                Headers = new HeaderDictionary(),
                ContentType = "application/octet-stream",
            };
            await using StagedImageUpload staged = await ImageUploadStaging.StageAsync(formFile, temporaryRoot: root);
            Assert.True(staged.Validation.Valid);
        }

        // 3. Fake HTML disguised as .jpg must still be rejected
        byte[] fakeHtml = System.Text.Encoding.UTF8.GetBytes("<html><body>403 Forbidden error page padding text</body></html>");
        using (var ms = new MemoryStream(fakeHtml)) {
            IFormFile badFile = new FormFile(ms, 0, fakeHtml.Length, "file", "fake.jpg") {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => ImageUploadStaging.StageAsync(badFile, temporaryRoot: root));
        }
    }

    [Fact]
    public void CropImageNormalizedCompositesTransparentPngOntoWhiteBackground()
    {
        byte[] pngBytes = CreateTestPngBytes(80, 100, SKColors.Transparent);
        string pngPath = Path.Combine(root, "transparent.png");
        File.WriteAllBytes(pngPath, pngBytes);

        byte[] jpegBytes = ImageWorkflowService.CropImageNormalized(pngPath, 0, 0, 1, 1);
        using SKBitmap decoded = SKBitmap.Decode(jpegBytes);
        Assert.NotNull(decoded);
        SKColor corner = decoded.GetPixel(10, 10);
        Assert.True(corner.Red >= 245 && corner.Green >= 245 && corner.Blue >= 245,
            $"Expected white background for transparent PNG -> JPEG, got RGB({corner.Red},{corner.Green},{corner.Blue})");
    }

    [Fact]
    public async Task CustomActorFolderLinkingRespectsLibraryIdAndStripsRemoteRootPath()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsEnabled,StorageType,RemoteRootPath,CreatedAt,UpdatedAt) VALUES
                  (10,'网盘库A','Local',0,1,'remote_cloud','/CloudRoot',$at,$at),
                  (11,'网盘库B','Local',0,1,'remote_cloud','/CloudRoot',$at,$at);
                INSERT INTO Movies(Id,Title,Code,CreatedAt,UpdatedAt) VALUES
                  (101,'Cloud A Video','',$at,$at),
                  (102,'Cloud B Video','',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,CreatedAt,UpdatedAt) VALUES
                  (201,101,10,'/CloudRoot/CreatorX/v1.mp4','/cloudroot/creatorx/v1.mp4','v1.mp4',1024,$at,$at),
                  (202,102,11,'/CloudRoot/CreatorX/v2.mp4','/cloudroot/creatorx/v2.mp4','v2.mp4',1024,$at,$at);
                """;
            cmd.Parameters.AddWithValue("$at", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var catalog = new ActorCatalogService(Database);
        IReadOnlyList<LibraryFolderOptionDto> folders = await catalog.ListLibraryFoldersAsync("CreatorX", 50);
        Assert.Equal(2, folders.Count);
        Assert.Contains(folders, f => f.LibraryId == 10 && f.DisplayPath == "网盘库A / CreatorX");
        Assert.Contains(folders, f => f.LibraryId == 11 && f.DisplayPath == "网盘库B / CreatorX");

        // Link ONLY Library 10's /CloudRoot/CreatorX — must NOT pull in Library 11's movie 102!
        var created = await catalog.CreateCustomActorAsync(new CustomActorCreateCommand(
            "CreatorX-A",
            Folders: [new ActorFolderBindingInput(10, "/CloudRoot/CreatorX")]));
        Assert.Equal(1, created.LinkedMovies);

        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MovieId FROM MovieActors WHERE ActorId=$aid ORDER BY MovieId";
            cmd.Parameters.AddWithValue("$aid", created.Id);
            var ids = new List<long>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt64(0));
            Assert.Equal([101L], ids);
        }
    }

    [Fact]
    public async Task MediaCardProjectsEffectiveLibraryTypeForStandardLocalAndFolderLibraries()
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,IsFolder,IsEnabled,CreatedAt,UpdatedAt) VALUES
                  (10,'标准库','Standard',0,1,$at,$at),
                  (11,'普通库','Local',0,1,$at,$at),
                  (12,'合集库','Local',1,1,$at,$at);
                INSERT INTO Movies(Id,Title,Code,CreatedAt,UpdatedAt) VALUES
                  (101,'Std Movie','SSIS-101',$at,$at),
                  (102,'Local Clip','',$at,$at),
                  (103,'Folder Clip','',$at,$at);
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,FileSize,IsPrimary,MediaType,ExistsState,CreatedAt,UpdatedAt) VALUES
                  (201,101,10,'/std/SSIS-101.mp4','/std/ssis-101.mp4','SSIS-101.mp4',1024,1,'Video','Available',$at,$at),
                  (202,102,11,'/local/clip.mp4','/local/clip.mp4','clip.mp4',1024,1,'Video','Available',$at,$at),
                  (203,103,12,'/folder/ep1.mp4','/folder/ep1.mp4','ep1.mp4',1024,1,'Video','Available',$at,$at);
                """;
            cmd.Parameters.AddWithValue("$at", now);
            await cmd.ExecuteNonQueryAsync();
        }

        MediaPageDto page = await ProductReader.AdvancedSearchAsync(
            Database, "http://127.0.0.1:47831",
            "", null, null, null, null, null, null, null, null, 0, "all", "all", "all", "all", null, "recent", 20, 0);
        Assert.Equal("Standard", page.Items.Single(m => m.DataId == 101).LibraryType);
        Assert.Equal("Local", page.Items.Single(m => m.DataId == 102).LibraryType);
        Assert.Equal("Folder", page.Items.Single(m => m.DataId == 103).LibraryType);

        GlobalSearchDto global = await ProductReader.SearchAsync(Database, "http://127.0.0.1:47831", "Local Clip", 10);
        Assert.Equal("Local", global.Movies.Single(m => m.DataId == 102).LibraryType);
    }

    [Fact]
    public void UncensoredDateCodesStrictlySeparateHyphenAndUnderscoreAcrossAllMatchers()
    {
        string rulePath = Path.Combine(AppContext.BaseDirectory, "movie-number-rules.json");
        var extractor = new MovieNumberExtractor(rulePath);

        // 1. Extraction preserves '-' vs '_'
        Assert.Equal("052721-001", extractor.Extract("052721-001.mp4").NormalizedNumber);
        Assert.Equal("052721_001", extractor.Extract("052721_001.mp4").NormalizedNumber);

        // 2. AmaneApiClient.NormalizeNumber preserves '-' vs '_' on uncensored date codes while keeping standard SSIS_001 -> SSIS-001
        Assert.Equal("052721-001", AmaneApiClient.NormalizeNumber("052721-001"));
        Assert.Equal("052721_001", AmaneApiClient.NormalizeNumber("052721_001"));
        Assert.Equal("1PONDO-052721_001", AmaneApiClient.NormalizeNumber("1pondo-052721_001"));
        Assert.Equal("CARIB-052721-001", AmaneApiClient.NormalizeNumber("carib-052721-001"));
        Assert.Equal("SSIS-001", AmaneApiClient.NormalizeNumber("SSIS_001"));

        // 3. Cross-separator (Caribbeancom '-' vs 1Pondo '_') MUST be rejected everywhere
        Assert.False(extractor.AreEquivalent("052721-001", "052721_001"));
        Assert.False(extractor.AreEquivalent("052721_001", "052721-001"));
        Assert.False(extractor.AreEquivalent("052721-001", "1PONDO-052721_001"));
        Assert.False(extractor.AreEquivalent("052721_001", "CARIB-052721-001"));
        Assert.False(extractor.AreEquivalent("1PONDO-052721_001", "PACO-052721_001"));

        Assert.False(AmaneApiClient.IsCompatibleResultNumber("052721_001", "052721-001"));
        Assert.False(AmaneApiClient.IsCompatibleResultNumber("052721-001", "052721_001"));
        Assert.False(JavBusCode.CodeMatches("052721-001", "052721_001"));
        Assert.False(Crawl4AiWebEnrichService.CodesEquivalent("052721-001", "052721_001"));

        // 4. Same-separator & compatible studio matches MUST still succeed
        Assert.True(extractor.AreEquivalent("052721-001", "CARIB-052721-001"));
        Assert.True(extractor.AreEquivalent("052721_001", "1PONDO-052721_001"));
        Assert.True(AmaneApiClient.IsCompatibleResultNumber("052721-001", "052721-001"));
        Assert.True(AmaneApiClient.IsCompatibleResultNumber("052721_001", "052721_001"));
        Assert.True(JavBusCode.CodeMatches("052721-001", "CARIB-052721-001"));
        Assert.True(JavBusCode.CodeMatches("052721_001", "1PONDO-052721_001"));
        Assert.True(Crawl4AiWebEnrichService.CodesEquivalent("052721_001", "1PONDO-052721_001"));

        // 5. Standard censored codes keep full '-' / '_' compatibility
        Assert.True(extractor.AreEquivalent("SSIS-001", "SSIS_001"));
        Assert.True(AmaneApiClient.IsCompatibleResultNumber("SSIS-001", "SSIS_001"));
        Assert.True(JavBusCode.CodeMatches("SSIS-001", "SSIS_001"));
    }

    [Fact]
    public void NeedsChineseTranslationIgnoresParentheticalJapaneseGlossesInChineseText()
    {
        Assert.False(AiMetadataService.NeedsChineseTranslation(
            "凉森玲梦（日语：凉森 れむ / すずもり れむ，罗马化：Suzumori Remu，1997年12月3日—），日本AV女优，三重县出身。"));
        Assert.False(AiMetadataService.NeedsChineseTranslation(
            "铃村爱里 (日语: 鈴村あいり, 1993年9月24日—) , 日本的AV女优, 神奈川县出身。"));
        Assert.True(AiMetadataService.NeedsChineseTranslation("新人デビュー 涼森れむ"));
        Assert.True(AiMetadataService.NeedsChineseTranslation("高級ソープへようこそ 小島さくら"));
    }
}
