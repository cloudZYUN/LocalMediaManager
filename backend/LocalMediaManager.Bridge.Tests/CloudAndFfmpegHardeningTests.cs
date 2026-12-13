using System.Text.Json;
using LocalMediaManager.Bridge;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class CloudAndFfmpegHardeningTests
{
    [Fact]
    public void ParseOpenListPlaybackHeaders_PreservesOpenListHeaderArrayAndOverridesDefaultUa()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {"header":{"User-Agent":["115-UA/1.0"],"Cookie":["UID=abc"]}}
            """);
        var context = new RemoteStorageContext(
            ConnectionId: 1,
            Protocol: RemoteConnectionProtocol.OpenList,
            BaseUrl: "http://openlist.test",
            Username: "alice",
            Secret: new RemoteConnectionSecret("", ""),
            RootPath: "/",
            NetworkPolicy: RemoteNetworkPolicy.Direct,
            RiskControlEnabled: true,
            UserAgent: "LocalMediaManager/fallback",
            Referer: "https://fallback.test/");

        Dictionary<string, string> headers = OpenListStorageProvider.ParseOpenListPlaybackHeaders(document.RootElement, context);

        // 115 signed links require the exact UA OpenList used, never our default.
        Assert.Equal("115-UA/1.0", headers["User-Agent"]);
        Assert.Equal("UID=abc", headers["Cookie"]);
        Assert.DoesNotContain("LocalMediaManager/fallback", headers["User-Agent"], StringComparison.Ordinal);
        // A header OpenList did not provide still falls back to the context value.
        Assert.Equal("https://fallback.test/", headers["Referer"]);

        // Some OpenList deployments serialize header values as plain strings.
        using JsonDocument stringDocument = JsonDocument.Parse("""
            {"header":{"User-Agent":"Plain-UA/2.0","Cookie":"UID=plain"}}
            """);
        Dictionary<string, string> stringHeaders =
            OpenListStorageProvider.ParseOpenListPlaybackHeaders(stringDocument.RootElement, context);
        Assert.Equal("Plain-UA/2.0", stringHeaders["User-Agent"]);
        Assert.Equal("UID=plain", stringHeaders["Cookie"]);
    }

    [Fact]
    public void AppendRemoteHttpOptions_ExtractsUserAgentSeparatelyAndAddsRwTimeout()
    {
        var input = new ServerSideFfmpegInput(
            "https://cdn.test/video.mp4",
            new Dictionary<string, string> {
                ["User-Agent"] = "115-UA/1.0",
                ["Referer"] = "https://115.com/",
                ["Cookie"] = "UID=abc",
            },
            HttpProxyUrl: null,
            IsRemoteCloud: true,
            MediaFileId: 7,
            OriginalFilePath: "/cloud/video.mp4");

        var probe = new List<string>();
        ImageGenerationTaskService.AppendRemoteHttpOptions(probe, input, forProbe: true);
        var capture = new List<string>();
        ImageGenerationTaskService.AppendRemoteHttpOptions(capture, input, forProbe: false);

        foreach (List<string> args in new[] { probe, capture }) {
            Assert.Equal("15000000", ValueAfter(args, "-rw_timeout"));
            Assert.Equal("115-UA/1.0", ValueAfter(args, "-user_agent"));
            string headers = Assert.IsType<string>(ValueAfter(args, "-headers"));
            Assert.DoesNotContain("User-Agent", headers, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Referer: https://115.com/", headers, StringComparison.Ordinal);
            Assert.Contains("Cookie: UID=abc", headers, StringComparison.Ordinal);
        }

        Assert.Equal("2000000", ValueAfter(probe, "-analyzeduration"));
        Assert.Equal("2000000", ValueAfter(probe, "-probesize"));
        Assert.DoesNotContain("-reconnect", probe);
        Assert.Equal("1", ValueAfter(capture, "-reconnect"));
        Assert.Equal("1", ValueAfter(capture, "-reconnect_streamed"));
        Assert.Equal("2", ValueAfter(capture, "-reconnect_delay_max"));
    }

    [Fact]
    public void CropImageNormalized_CropsNormalizedRegionToValidJpeg()
    {
        string source = Path.Combine(Path.GetTempPath(), $"lmm-crop-source-{Guid.NewGuid():N}.png");
        try {
            using (var bitmap = new SKBitmap(200, 100, SKColorType.Rgba8888, SKAlphaType.Premul)) {
                using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.OrangeRed);
                using SKData png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(source, png.ToArray());
            }

            byte[] jpeg = ImageWorkflowService.CropImageNormalized(source, 0.25, 0.2, 0.5, 0.5);

            Assert.True(jpeg.Length > 2);
            Assert.Equal((byte)0xFF, jpeg[0]);
            Assert.Equal((byte)0xD8, jpeg[1]);
            using SKBitmap? decoded = SKBitmap.Decode(jpeg);
            Assert.NotNull(decoded);
            Assert.Equal(100, decoded!.Width);
            Assert.Equal(50, decoded.Height);
        } finally {
            try { if (File.Exists(source)) File.Delete(source); } catch { }
        }
    }

    [Fact]
    public void ValidateCleanup_AllowsCleanCloudDeletionsWhileProtectingUnreachableRoot()
    {
        // A clean, complete scan of an accessible root may report honest deletions.
        Assert.True(CloudLibraryPolicy.ValidateCleanup(rootAccessible: true, rootEmpty: false, existingCount: 100, missingCount: 80).Allowed);
        Assert.True(CloudLibraryPolicy.ValidateCleanup(rootAccessible: true, rootEmpty: true, existingCount: 50, missingCount: 50).Allowed);
        // An unreachable root must never mass-mark everything missing.
        CloudCleanupGuardResult unreachable = CloudLibraryPolicy.ValidateCleanup(rootAccessible: false, rootEmpty: false, existingCount: 100, missingCount: 80);
        Assert.False(unreachable.Allowed);
        Assert.Contains("不可访问", unreachable.Reason, StringComparison.Ordinal);
        // Real scan problems still skip missing marking.
        Assert.False(CloudScanReconciliation.CanCleanup(scanComplete: false, directoryErrors: 0, rateLimited: false,
            rootAccessible: true, rootEmpty: false, existingCount: 100, missingCount: 80).Allowed);
        Assert.False(CloudScanReconciliation.CanCleanup(scanComplete: true, directoryErrors: 1, rateLimited: false,
            rootAccessible: true, rootEmpty: false, existingCount: 100, missingCount: 80).Allowed);
        Assert.False(CloudScanReconciliation.CanCleanup(scanComplete: true, directoryErrors: 0, rateLimited: true,
            rootAccessible: true, rootEmpty: false, existingCount: 100, missingCount: 80).Allowed);
        Assert.True(CloudScanReconciliation.CanCleanup(scanComplete: true, directoryErrors: 0, rateLimited: false,
            rootAccessible: true, rootEmpty: false, existingCount: 100, missingCount: 80).Allowed);
    }

    private static string? ValueAfter(IReadOnlyList<string> args, string option)
    {
        for (int index = 0; index < args.Count - 1; index++)
            if (args[index].Equals(option, StringComparison.Ordinal)) return args[index + 1];
        return null;
    }
}
