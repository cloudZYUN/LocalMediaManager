using LocalMediaManager.Bridge;
using Microsoft.AspNetCore.Http;
using SkiaSharp;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class ImageUploadSecurityTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-upload-tests", Guid.NewGuid().ToString("N"));

    public ImageUploadSecurityTests() => Directory.CreateDirectory(root);

    [Fact]
    public async Task ValidUploadUsesRandomServerNameAndDisposeRemovesTemporaryFile()
    {
        byte[] png = CreatePng();
        IFormFile file = Form(png, "..\\..\\client-name.png", "image/png");
        string stagedPath;
        await using (StagedImageUpload staged = await ImageUploadStaging.StageAsync(file, temporaryRoot: root)) {
            stagedPath = staged.Path;
            Assert.True(staged.Validation.Valid);
            Assert.True(File.Exists(stagedPath));
            Assert.Equal(root, Path.GetDirectoryName(stagedPath));
            Assert.StartsWith("lmm-upload-", Path.GetFileName(stagedPath), StringComparison.Ordinal);
            Assert.DoesNotContain("client-name", stagedPath, StringComparison.OrdinalIgnoreCase);
        }
        Assert.False(File.Exists(stagedPath));
    }

    [Theory]
    [InlineData("poster.exe", "image/png")]
    [InlineData("poster.png", "text/html")]
    [InlineData("poster.jpg", "application/javascript")]
    public async Task InvalidExtensionOrMimeIsRejectedWithoutTemporaryFiles(string name, string mime)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ImageUploadStaging.StageAsync(Form(CreatePng(), name, mime), temporaryRoot: root));
        Assert.Empty(Directory.EnumerateFiles(root));
    }

    [Fact]
    public async Task DisguisedNonImageIsRejectedWhileValidMislabeledImageIsAcceptedByRealHeader()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ImageUploadStaging.StageAsync(Form(System.Text.Encoding.UTF8.GetBytes("this is not a png image"), "fake.png", "image/png"), temporaryRoot: root));
        await Assert.ThrowsAsync<InvalidDataException>(() => ImageUploadStaging.StageAsync(Form(System.Text.Encoding.UTF8.GetBytes("<html><body>not an image payload</body></html>"), "fake.jpg", "application/octet-stream"), temporaryRoot: root));
        Assert.Empty(Directory.EnumerateFiles(root));

        // Real PNG saved from a web page as .jpg or uploaded as application/octet-stream is accepted after SkiaSharp decode verification.
        await using (StagedImageUpload mislabeled = await ImageUploadStaging.StageAsync(Form(CreatePng(), "mismatch.jpg", "image/jpeg"), temporaryRoot: root)) {
            Assert.True(mislabeled.Validation.Valid);
            Assert.Equal("image/png", mislabeled.Validation.ContentType);
        }
        await using (StagedImageUpload octet = await ImageUploadStaging.StageAsync(Form(CreatePng(), "poster.png", "application/octet-stream"), temporaryRoot: root)) {
            Assert.True(octet.Validation.Valid);
            Assert.Equal("image/png", octet.Validation.ContentType);
        }
        Assert.Empty(Directory.EnumerateFiles(root));
    }

    [Fact]
    public async Task OversizedMetadataIsRejectedBeforeReadingBody()
    {
        var file = new FormFile(new MemoryStream([1]), 0, ImageUploadStaging.MaximumBytes + 1, "file", "large.png") {
            Headers = new HeaderDictionary(), ContentType = "image/png"
        };
        await Assert.ThrowsAsync<ArgumentException>(() => ImageUploadStaging.StageAsync(file, temporaryRoot: root));
        Assert.Empty(Directory.EnumerateFiles(root));
    }

    [Fact]
    public async Task InterruptedCopyRemovesPartialTemporaryFile()
    {
        var stream = new InterruptedStream(CreatePng());
        var file = new FormFile(stream, 0, stream.Length, "file", "poster.png") {
            Headers = new HeaderDictionary(), ContentType = "image/png"
        };
        await Assert.ThrowsAnyAsync<IOException>(() => ImageUploadStaging.StageAsync(file, temporaryRoot: root));
        Assert.Empty(Directory.EnumerateFiles(root));
    }

    [Fact]
    public void AbandonedUploadCleanupKeepsRecentAndUnrelatedFiles()
    {
        string old = Path.Combine(root, $"lmm-upload-{Guid.NewGuid():N}.png");
        string recent = Path.Combine(root, $"lmm-upload-{Guid.NewGuid():N}.png");
        string unrelated = Path.Combine(root, "lmm-upload-user-notes.png");
        foreach (string path in new[] { old, recent, unrelated }) File.WriteAllText(path, "temporary test data");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));

        Assert.Equal(1, ImageUploadStaging.CleanupAbandonedUploads(root));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    private static IFormFile Form(byte[] bytes, string name, string mime) => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name) {
        Headers = new HeaderDictionary(), ContentType = mime
    };

    private static byte[] CreatePng()
    {
        using var bitmap = new SKBitmap(24, 24);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.CornflowerBlue);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class InterruptedStream(byte[] data) : MemoryStream(data)
    {
        private bool read;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (read) throw new IOException("interrupted");
            read = true;
            return base.Read(buffer, offset, Math.Min(count, 8));
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (read) return ValueTask.FromException<int>(new IOException("interrupted"));
            read = true;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 8)], cancellationToken);
        }
    }
}
