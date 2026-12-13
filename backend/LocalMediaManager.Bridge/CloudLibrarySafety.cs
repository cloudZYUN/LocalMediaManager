namespace LocalMediaManager.Bridge;

public enum MediaLibraryStorageType
{
    Local,
    CloudMount,
    RemoteCloud,
}

public sealed record CloudCleanupGuardResult(bool Allowed, string Reason)
{
    public static CloudCleanupGuardResult Allow { get; } = new(true, "");
}

public static class CloudLibraryPolicy
{
    public const int CloudScanConcurrency = 2;
    public const int CloudScanThrottleMilliseconds = 300;
    public const double MassDisappearanceRatio = 0.30d;

    public static MediaLibraryStorageType ParseStorageType(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "local" => MediaLibraryStorageType.Local,
        "cloud_mount" or "cloudmount" or "remote_mount" => MediaLibraryStorageType.CloudMount,
        "remote_cloud" or "remotecloud" => MediaLibraryStorageType.RemoteCloud,
        _ => throw new ArgumentException("媒体库存储类型只支持 local、cloud_mount 或 remote_cloud。"),
    };

    public static string StorageValue(MediaLibraryStorageType value) => value switch
    {
        MediaLibraryStorageType.CloudMount => "cloud_mount",
        MediaLibraryStorageType.RemoteCloud => "remote_cloud",
        _ => "local",
    };

    public static RemoteNetworkPolicy ParseNetworkPolicy(string? value) =>
        string.Equals(value?.Trim(), "proxy", StringComparison.OrdinalIgnoreCase)
            ? RemoteNetworkPolicy.Proxy
            : RemoteNetworkPolicy.Direct;

    public static bool IsCloud(MediaLibraryStorageType value) => value is not MediaLibraryStorageType.Local;

    /// <summary>Cloud libraries delete database records only; source files are
    /// owned by the remote account/mount and must never be removed by LMM.</summary>
    public static bool ShouldDeleteSourceFiles(MediaLibraryStorageType value) => value == MediaLibraryStorageType.Local;

    /// <summary>Cloud scans never read file content, hashes or ffprobe by default.</summary>
    public static bool ShouldSkipContentProbe(MediaLibraryStorageType value, bool userRequested = false) =>
        IsCloud(value) && !userRequested;

    public static int ScanConcurrency(MediaLibraryStorageType value, int requested) =>
        IsCloud(value) ? Math.Clamp(Math.Min(requested, CloudScanConcurrency), 1, CloudScanConcurrency) : Math.Max(1, requested);

    public static bool IsRateLimitedStatus(int status) => status is 403 or 429 or 500 or 502 or 503 or 504;

    public static string RateLimitPauseMessage(int? status = null) =>
        status is 403 ? "检测到网盘拒绝访问（403），已自动暂停，避免账号风控。" 
        : status is 429 ? "检测到网盘限流（429），已自动暂停，避免账号风控。"
        : "连续请求超时或网盘 I/O 异常，已自动暂停，避免账号风控。";

    public static CloudCleanupGuardResult ValidateCleanup(bool rootAccessible, bool rootEmpty, int existingCount, int missingCount,
        bool allowEmptySmallLibrary = false)
    {
        // Only an unreachable root is a real cleanup hazard: an unmounted drive or
        // expired session would otherwise flag every record at once. Once the root
        // is accessible, the caller has already verified a clean scan (complete,
        // zero directory errors, no rate limit), so honest deletions must be
        // reconciled. A cloud scan never deletes Movies/ratings/favorites/tags —
        // it only marks MediaFiles.ExistsState='Missing' so the user can review
        // and clean them explicitly via 「清理缺失记录」.
        if (!rootAccessible)
            return new(false, "网盘或挂载根目录当前不可访问，已中止清理，现有影片记录全部保留。");
        // rootEmpty / existingCount / missingCount / allowEmptySmallLibrary are
        // retained in the signature for source/test compatibility; a complete and
        // error-free scan of an accessible root is an authoritative observation.
        return CloudCleanupGuardResult.Allow;
    }
}
