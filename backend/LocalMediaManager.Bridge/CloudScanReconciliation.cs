namespace LocalMediaManager.Bridge;

public sealed record CloudDiscoveredFile(string Path, string FileName, long Size, string? Code = null);

public sealed record CloudExistingFile(long MediaFileId, long MovieId, string Path, string FileName, long Size, string? Code = null, bool Missing = false);

public sealed record CloudMovedFile(CloudExistingFile Existing, CloudDiscoveredFile Discovered);

public sealed record CloudScanPlan(
    IReadOnlyList<CloudDiscoveredFile> Added,
    IReadOnlyList<CloudDiscoveredFile> Unchanged,
    IReadOnlyList<CloudMovedFile> Moved,
    IReadOnlyList<CloudExistingFile> Missing,
    IReadOnlyList<CloudMovedFile>? Restored = null);

public static class CloudScanReconciliation
{
    /// <summary>
    /// Pure incremental plan. Existing unchanged files are skipped without any
    /// content read; a same-size file with a matching name/code is treated as a
    /// cloud move/rename before it can become a delete candidate.
    /// </summary>
    public static CloudScanPlan BuildPlan(
        IEnumerable<CloudExistingFile> existingFiles,
        IEnumerable<CloudDiscoveredFile> discoveredFiles)
    {
        var existing = existingFiles.ToList();
        var discovered = discoveredFiles.ToList();
        var discoveredByPath = new Dictionary<string, CloudDiscoveredFile>(StringComparer.OrdinalIgnoreCase);
        foreach (CloudDiscoveredFile file in discovered) discoveredByPath[Normalize(file.Path)] = file;
        var usedExisting = new HashSet<long>();
        var added = new List<CloudDiscoveredFile>();
        var unchanged = new List<CloudDiscoveredFile>();
        var missing = new List<CloudExistingFile>();
        var restored = new List<CloudMovedFile>();

        foreach (CloudExistingFile existingFile in existing) {
            if (!discoveredByPath.TryGetValue(Normalize(existingFile.Path), out CloudDiscoveredFile? match)) {
                missing.Add(existingFile);
                continue;
            }
            usedExisting.Add(existingFile.MediaFileId);
            if (existingFile.Missing) restored.Add(new(existingFile, match));
            else if (match.Size == existingFile.Size) unchanged.Add(match);
            else added.Add(match); // same path but changed size still re-imports.
        }

        var unusedDiscovered = discovered
            .Where(file => !unchanged.Any(item => SamePath(item.Path, file.Path))
                && !added.Any(item => SamePath(item.Path, file.Path))
                && !restored.Any(item => SamePath(item.Discovered.Path, file.Path)))
            .ToList();
        var moved = new List<CloudMovedFile>();
        foreach (CloudExistingFile missingFile in missing.ToList()) {
            CloudDiscoveredFile? candidate = unusedDiscovered.FirstOrDefault(file =>
                file.Size == missingFile.Size
                && (SameName(file.FileName, missingFile.FileName)
                    || (!string.IsNullOrWhiteSpace(file.Code) && !string.IsNullOrWhiteSpace(missingFile.Code)
                        && string.Equals(file.Code, missingFile.Code, StringComparison.OrdinalIgnoreCase))));
            if (candidate is null) continue;
            moved.Add(new(missingFile, candidate));
            missing.Remove(missingFile);
            unusedDiscovered.Remove(candidate);
            usedExisting.Add(missingFile.MediaFileId);
        }
        added.AddRange(unusedDiscovered);
        return new(added, unchanged, moved, missing, restored);
    }

    /// <summary>
    /// Missing marking is safe only after a complete, error-free, non-rate-limited
    /// walk. Everything else (partial tree, one unreadable directory, a 403/429
    /// pause, unreachable root) keeps every existing record intact. Once the walk
    /// is clean, honest deletions are reported as Missing — never mass-cleaned.
    /// </summary>
    public static CloudCleanupGuardResult CanCleanup(
        bool scanComplete,
        int directoryErrors,
        bool rateLimited,
        bool rootAccessible,
        bool rootEmpty,
        int existingCount,
        int missingCount,
        bool allowEmptySmallLibrary = false)
    {
        if (!scanComplete || directoryErrors > 0 || rateLimited)
            return new(false, "本次扫描未完整完成或曾发生目录读取失败/限流暂停，已保留新增记录并跳过缺失清理。");
        return CloudLibraryPolicy.ValidateCleanup(rootAccessible, rootEmpty, existingCount, missingCount, allowEmptySmallLibrary);
    }

    private static string Normalize(string path) => (path ?? "").Replace('\\', '/').TrimEnd('/');
    private static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
    private static bool SameName(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
