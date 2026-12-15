using Microsoft.AspNetCore.Http;

namespace LocalMediaManager.Bridge;

public sealed class StagedImageUpload(string path, ImageValidationResult validation) : IAsyncDisposable
{
    public string Path { get; } = path;
    public ImageValidationResult Validation { get; } = validation;

    public ValueTask DisposeAsync()
    {
        try { if (File.Exists(Path)) File.Delete(Path); } catch { }
        return ValueTask.CompletedTask;
    }
}

public static class ImageUploadStaging
{
    public const long MaximumBytes = 64L * 1024 * 1024;
    public const long MaximumGifBytes = 128L * 1024 * 1024;
    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/jpeg", "image/jpg", "image/pjpeg", "image/png", "image/webp", "image/gif", "application/octet-stream" };
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".gif" };

    public static int CleanupAbandonedUploads(string? temporaryRoot = null, DateTime? utcNow = null)
    {
        string root = temporaryRoot is null ? System.IO.Path.GetTempPath() : System.IO.Path.GetFullPath(temporaryRoot);
        if (!Directory.Exists(root)) return 0;
        DateTime cutoff = (utcNow ?? DateTime.UtcNow).AddDays(-1);
        int deleted = 0;
        foreach (string path in Directory.EnumerateFiles(root, "lmm-upload-*", SearchOption.TopDirectoryOnly))
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!name.StartsWith("lmm-upload-", StringComparison.Ordinal)
                || !Guid.TryParseExact(name["lmm-upload-".Length..], "N", out _)
                || !AllowedExtensions.Contains(System.IO.Path.GetExtension(path))) continue;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || File.GetLastWriteTimeUtc(path) >= cutoff)
                    continue;
                File.Delete(path);
                deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return deleted;
    }

    public static async Task<StagedImageUpload> StageAsync(IFormFile file, CancellationToken token = default,
        string? temporaryRoot = null)
    {
        string declaredType = file.ContentType?.Split(';', 2)[0].Trim() ?? string.Empty;
        string extension = System.IO.Path.GetExtension(file.FileName).ToLowerInvariant();
        bool isGif = string.Equals(declaredType, "image/gif", StringComparison.OrdinalIgnoreCase) || extension == ".gif";
        long sizeLimit = isGif ? MaximumGifBytes : MaximumBytes;
        if (file.Length <= 0 || file.Length > sizeLimit)
            throw new ArgumentException(isGif ? "GIF 文件缺失或超过 128 MB 限制。" : "图片文件缺失或超过 64 MB 限制。", nameof(file));
        if (!string.IsNullOrEmpty(declaredType) && !AllowedContentTypes.Contains(declaredType))
            throw new ArgumentException("不支持的图片 MIME。", nameof(file));
        if (!AllowedExtensions.Contains(extension))
            throw new ArgumentException("不支持的图片扩展名。", nameof(file));

        // Browsers and desktop pickers frequently report empty/octet-stream MIME or mislabeled
        // extensions (e.g. a WebP/PNG image saved from a web page as .jpg). Trust SkiaSharp's
        // real header + full pixel decode verification instead of rejecting benign MIME mismatches.
        string? validatorDeclaredType = string.IsNullOrEmpty(declaredType)
            || declaredType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
                ? null
                : declaredType;

        string root = temporaryRoot is null ? System.IO.Path.GetTempPath() : System.IO.Path.GetFullPath(temporaryRoot);
        Directory.CreateDirectory(root);
        string temporary = System.IO.Path.Combine(root, $"lmm-upload-{Guid.NewGuid():N}{extension}");
        try {
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.CopyToAsync(output, token);
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(
                temporary, validatorDeclaredType, token,
                allowCdnImageMimeMismatch: true, verifyDecode: true);
            if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "图片实际内容校验失败。");
            return new StagedImageUpload(temporary, validation);
        } catch {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
    }
}
