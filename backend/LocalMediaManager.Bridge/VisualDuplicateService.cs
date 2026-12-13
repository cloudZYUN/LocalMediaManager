using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record VisualDuplicateScanCommand(
    string Scope = "uncoded",
    long? LibraryId = null,
    int MaxDistance = 10,
    string Mode = "cross",
    int? Concurrency = null);

public sealed record VisualDuplicateItemDto(
    long MovieId,
    long MediaFileId,
    string Code,
    string Title,
    string FileName,
    string FilePath,
    long FileSize,
    int ResolutionWidth,
    int ResolutionHeight,
    double DurationSeconds,
    long EstimatedBitrateKbps,
    string LibraryName,
    string SourceType,
    string? Edition,
    int Rating,
    bool Favorite,
    string Recommendation,
    IReadOnlyList<string> RecommendationReasons,
    bool HasCover = true,
    double? MatchedSecond = null);

public sealed record VisualDuplicateGroupDto(
    string GroupKey,
    double SimilarityPercent,
    int AverageHammingDistance,
    int Count,
    IReadOnlyList<VisualDuplicateItemDto> Items,
    string MatchKind = "same_length",
    int MatchedFrames = 0,
    int TotalComparedFrames = 0,
    double EstimatedOffsetSeconds = 0);

public sealed record VisualDuplicateStatusDto(
    string State,
    string Scope,
    long? LibraryId,
    int MaxDistance,
    int TotalCandidates,
    int Processed,
    int CachedHits,
    int NewlyExtracted,
    int FailedCount,
    bool FfmpegAvailable,
    string? ScannedAt,
    string? Error,
    IReadOnlyList<VisualDuplicateGroupDto> Groups,
    string Mode = "cross",
    int Concurrency = 2,
    string Phase = "idle",
    double ItemsPerSecond = 0,
    int? EstimatedRemainingSeconds = null,
    long? TaskId = null);

public sealed record DenseFrameSample(float Second, ulong Hash);

public sealed record DenseVideoFingerprint(
    long MovieId,
    long MediaFileId,
    long FileSize,
    long LastWriteTicks,
    double DurationSeconds,
    byte Tier,
    IReadOnlyList<DenseFrameSample> Samples);

public sealed record DenseMatchResult(
    bool Matched,
    double AvgDistance,
    string MatchKind,
    int MatchedFrames,
    int MinValidFrames,
    double EstimatedOffsetSeconds,
    double MatchedSecondA = 0d,
    double MatchedSecondB = 0d);

internal sealed record DenseCandidate(
    VisualDuplicateService.DbMovieRow Row,
    DenseVideoFingerprint Fingerprint,
    DenseVideoFingerprint? CropFingerprint = null);

public sealed record MultiFileVisualVerifyCommand(
    IReadOnlyList<long> MovieIds,
    int MaxDistance = 10);

public sealed record MultiFileVisualVerifyPairDto(
    long FileAId,
    long FileBId,
    string FileAName,
    string FileBName,
    string Verdict,
    double SimilarityPercent,
    int MatchedFrames,
    int MinValidFrames,
    double AvgDistance,
    double OffsetSeconds,
    double MatchedSecondA = 0d,
    double MatchedSecondB = 0d);

public sealed record MultiFileVisualVerifyMovieDto(
    long MovieId,
    string Verdict,
    string Label,
    string Summary,
    double MaxSimilarityPercent,
    int MatchedFrames,
    double EstimatedOffsetSeconds,
    IReadOnlyList<MultiFileVisualVerifyPairDto> Pairs);

public sealed record MultiFileVisualVerifyResultDto(
    bool FfmpegAvailable,
    int VerifiedMovies,
    int NewlyExtracted,
    int CachedHits,
    IReadOnlyList<MultiFileVisualVerifyMovieDto> Items);

public sealed record VideoVisualFingerprint(
    long MovieId,
    long MediaFileId,
    long FileSize,
    long LastWriteTicks,
    double DurationSeconds,
    IReadOnlyList<ulong> FrameHashes);

public sealed record VisualDuplicateCandidate(
    long MovieId,
    long MediaFileId,
    string Code,
    string Title,
    string FileName,
    string FilePath,
    long FileSize,
    int ResolutionWidth,
    int ResolutionHeight,
    double DurationSeconds,
    string LibraryName,
    string SourceType,
    string? Edition,
    int Rating,
    bool Favorite,
    VideoVisualFingerprint Fingerprint,
    bool HasCover = true);

public sealed class VisualDuplicateService(
    string databasePath,
    MediaStoragePathResolver mediaStorage,
    FfmpegLocator ffmpegLocator,
    FfmpegPluginSettingsService ffmpegSettings)
{
    private const int HashByteLength = 72; // 9x8 8-bit grayscale (v1 dHash test helper)
    private const int PHashWidth = 32;
    private const int PHashByteLength = PHashWidth * PHashWidth; // 32x32 8-bit grayscale (v2 DCT pHash)
    private const int BatchFrameLimit = 12;
    private const int CheckpointSaveInterval = 25;
    private const string CropIndexFileName = "fingerprints-crop-v1.bin";
    private const double CenterCropRatio = 0.68d;
    private static readonly float[] DctCosineTable = BuildDctCosineTable();
    private static readonly byte[][] LshBandBitIndices = BuildLshBandBitIndices();
    private static readonly SemaphoreSlim FrameExtractGate = new(3, 3);

    private readonly object stateLock = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> activeVerifyCts = new();
    private CancellationTokenSource? activeCts;
    private Task? activeTask;
    private bool scanStarting;
    private VisualDuplicateStatusDto latestStatus = new(
        "Idle", "uncoded", null, 10, 0, 0, 0, 0, 0, true, null, null, [],
        Mode: "cross", Concurrency: DefaultConcurrency(), Phase: "idle", ItemsPerSecond: 0, EstimatedRemainingSeconds: null, TaskId: null);

    internal static int DefaultConcurrency() => Math.Clamp(Environment.ProcessorCount / 3, 1, 4);

    private static void TryLowerProcessPriority(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // Non-fatal: containerized or restricted environments may disallow priority changes.
        }
    }

    internal static string NormalizeMode(string? mode) =>
        (mode ?? string.Empty).Trim().ToLowerInvariant() switch {
            "fast" => "fast",
            "deep" => "deep",
            _ => "cross",
        };

    internal static byte TierForMode(string mode) => mode switch {
        "fast" => 1,
        "deep" => 3,
        _ => 2,
    };

    public VisualDuplicateStatusDto GetStatus()
    {
        lock (stateLock)
            return latestStatus;
    }

    public async Task<VisualDuplicateStatusDto> GetStatusSyncedAsync(CancellationToken token = default)
    {
        VisualDuplicateStatusDto current = GetStatus();
        if (current.State != "Completed" || current.Groups.Count == 0 || !File.Exists(databasePath))
            return current;

        long[] movieIds = current.Groups.SelectMany(g => g.Items).Select(i => i.MovieId).Distinct().ToArray();
        if (movieIds.Length == 0) return current;

        var liveMovies = new Dictionary<long, string>(movieIds.Length);
        var liveFiles = new Dictionary<long, (long MovieId, string FileName, string FilePath)>();
        var primaryFileByMovie = new Dictionary<long, (long FileId, string FileName, string FilePath)>();

        try
        {
            await using SqliteConnection connection = await SqlitePriority.OpenReadOnlyAsync(databasePath, token);
            string idsJson = JsonSerializer.Serialize(movieIds);
            await using (SqliteCommand mq = connection.CreateCommand())
            {
                mq.CommandText = "SELECT Id, COALESCE(Title,'') FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
                mq.Parameters.AddWithValueSafe("$ids", idsJson);
                await using SqliteDataReader mr = await mq.ExecuteReaderAsync(token);
                while (await mr.ReadAsync(token))
                    liveMovies[mr.GetInt64(0)] = mr.GetString(1);
            }

            await using (SqliteCommand fq = connection.CreateCommand())
            {
                fq.CommandText = """
                    SELECT Id, MovieId, COALESCE(FileName,''), COALESCE(FilePath,''), IsPrimary
                      FROM MediaFiles
                     WHERE MovieId IN (SELECT value FROM json_each($ids))
                       AND MediaType='Video'
                       AND COALESCE(ExistsState,'')<>'Missing'
                     ORDER BY IsPrimary DESC, Id ASC
                    """;
                fq.Parameters.AddWithValueSafe("$ids", idsJson);
                await using SqliteDataReader fr = await fq.ExecuteReaderAsync(token);
                while (await fr.ReadAsync(token))
                {
                    long fid = fr.GetInt64(0);
                    long mid = fr.GetInt64(1);
                    string fn = fr.GetString(2);
                    string fp = fr.GetString(3);
                    liveFiles[fid] = (mid, fn, fp);
                    primaryFileByMovie.TryAdd(mid, (fid, fn, fp));
                }
            }
        }
        catch
        {
            return current;
        }

        lock (stateLock)
        {
            if (latestStatus.State != "Completed" || latestStatus.Groups.Count == 0)
                return latestStatus;

            bool changed = false;
            var nextGroups = new List<VisualDuplicateGroupDto>(latestStatus.Groups.Count);
            foreach (VisualDuplicateGroupDto group in latestStatus.Groups)
            {
                var nextItems = new List<VisualDuplicateItemDto>(group.Items.Count);
                foreach (VisualDuplicateItemDto item in group.Items)
                {
                    if (!liveMovies.TryGetValue(item.MovieId, out string? dbTitle))
                    {
                        changed = true;
                        continue;
                    }
                    if (!liveFiles.TryGetValue(item.MediaFileId, out var fileRow) || fileRow.MovieId != item.MovieId)
                    {
                        if (!primaryFileByMovie.TryGetValue(item.MovieId, out var primaryRow))
                        {
                            changed = true;
                            continue;
                        }
                        if (primaryRow.FileId != item.MediaFileId || dbTitle != item.Title || primaryRow.FileName != item.FileName || primaryRow.FilePath != item.FilePath)
                        {
                            changed = true;
                            nextItems.Add(item with { MediaFileId = primaryRow.FileId, Title = dbTitle, FileName = primaryRow.FileName, FilePath = primaryRow.FilePath });
                        }
                        else
                        {
                            nextItems.Add(item);
                        }
                    }
                    else if (dbTitle != item.Title || fileRow.FileName != item.FileName || fileRow.FilePath != item.FilePath)
                    {
                        changed = true;
                        nextItems.Add(item with { Title = dbTitle, FileName = fileRow.FileName, FilePath = fileRow.FilePath });
                    }
                    else
                    {
                        nextItems.Add(item);
                    }
                }

                if (nextItems.Count < 2)
                {
                    if (nextItems.Count != group.Items.Count) changed = true;
                    continue;
                }
                if (nextItems.Count != group.Items.Count) changed = true;
                nextGroups.Add(nextItems.Count == group.Items.Count && !changed
                    ? group
                    : group with { Items = nextItems, Count = nextItems.Count });
            }

            if (changed)
                latestStatus = latestStatus with { Groups = nextGroups };
            return latestStatus;
        }
    }

    public void UpdateRenamedItem(long movieId, long? mediaFileId, string newTitle, string? newFileName, string? newFilePath)
    {
        if (movieId <= 0) return;
        lock (stateLock)
        {
            if (latestStatus.Groups.Count == 0) return;
            bool anyChanged = false;
            var nextGroups = new List<VisualDuplicateGroupDto>(latestStatus.Groups.Count);
            foreach (VisualDuplicateGroupDto group in latestStatus.Groups)
            {
                bool groupChanged = false;
                var nextItems = new List<VisualDuplicateItemDto>(group.Items.Count);
                foreach (VisualDuplicateItemDto item in group.Items)
                {
                    bool matches = item.MovieId == movieId && (!mediaFileId.HasValue || item.MediaFileId == mediaFileId.Value);
                    if (!matches)
                    {
                        nextItems.Add(item);
                        continue;
                    }
                    groupChanged = true;
                    anyChanged = true;
                    nextItems.Add(item with
                    {
                        Title = string.IsNullOrWhiteSpace(newTitle) ? item.Title : newTitle,
                        FileName = string.IsNullOrWhiteSpace(newFileName) ? item.FileName : newFileName,
                        FilePath = string.IsNullOrWhiteSpace(newFilePath) ? item.FilePath : newFilePath,
                    });
                }
                nextGroups.Add(groupChanged ? group with { Items = nextItems } : group);
            }
            if (anyChanged)
                latestStatus = latestStatus with { Groups = nextGroups };
        }
    }

    public void NotifyMoviesDeleted(IReadOnlyCollection<long> movieIds, IReadOnlyCollection<long>? mediaFileIds = null)
    {
        HashSet<long> deletedMovieSet = movieIds is { Count: > 0 }
            ? movieIds.Where(id => id > 0).ToHashSet()
            : [];
        HashSet<long> deletedFileSet = mediaFileIds is { Count: > 0 }
            ? mediaFileIds.Where(id => id > 0).ToHashSet()
            : [];
        if (deletedMovieSet.Count == 0 && deletedFileSet.Count == 0) return;

        lock (stateLock)
        {
            if (latestStatus.Groups.Count > 0)
            {
                bool changed = false;
                var nextGroups = new List<VisualDuplicateGroupDto>(latestStatus.Groups.Count);
                foreach (VisualDuplicateGroupDto group in latestStatus.Groups)
                {
                    var surviving = new List<VisualDuplicateItemDto>(group.Items.Count);
                    foreach (VisualDuplicateItemDto item in group.Items)
                    {
                        bool drop = deletedFileSet.Count > 0
                            ? deletedFileSet.Contains(item.MediaFileId)
                            : deletedMovieSet.Contains(item.MovieId);
                        if (drop) changed = true;
                        else surviving.Add(item);
                    }
                    if (surviving.Count >= 2)
                        nextGroups.Add(surviving.Count == group.Items.Count ? group : group with { Items = surviving, Count = surviving.Count });
                    else if (surviving.Count != group.Items.Count)
                        changed = true;
                }
                if (changed)
                    latestStatus = latestStatus with { Groups = nextGroups };
            }
        }

        _ = Task.Run(() => CleanupCacheForDeletedAsync(deletedMovieSet, deletedFileSet));
    }

    private async Task CleanupCacheForDeletedAsync(HashSet<long> deletedMovieIds, HashSet<long> deletedFileIds)
    {
        try
        {
            string cacheDir = await mediaStorage.ResolveVisualFingerprintCacheDirectoryAsync(CancellationToken.None);
            string frameDir = Path.Combine(cacheDir, "frames");
            if (Directory.Exists(frameDir))
            {
                foreach (string file in Directory.EnumerateFiles(frameDir, "*.jpg"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    string trimmed = name.StartsWith("v2-", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
                    string[] parts = trimmed.Split('-', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 || !long.TryParse(parts[0], out long mid)) continue;
                    bool shouldDelete = deletedFileIds.Count > 0
                        ? long.TryParse(parts[1], out long fid) && deletedFileIds.Contains(fid)
                        : deletedMovieIds.Contains(mid);
                    if (shouldDelete)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }

            bool scanRunning;
            lock (stateLock)
                scanRunning = activeTask is not null && !activeTask.IsCompleted;
            if (!scanRunning)
            {
                foreach (string indexFile in new[] { "fingerprints-v2.bin", CropIndexFileName })
                {
                    string binPath = Path.Combine(cacheDir, indexFile);
                    if (!File.Exists(binPath)) continue;
                    Dictionary<long, DenseVideoFingerprint> cache = LoadDenseIndex(binPath);
                    if (cache.Count == 0) continue;
                    var removeKeys = cache
                        .Where(kv => deletedFileIds.Count > 0
                            ? deletedFileIds.Contains(kv.Key)
                            : deletedMovieIds.Contains(kv.Value.MovieId))
                        .Select(kv => kv.Key)
                        .ToArray();
                    if (removeKeys.Length > 0)
                    {
                        foreach (long key in removeKeys) cache.Remove(key);
                        SaveDenseIndex(cacheDir, binPath, cache);
                    }
                }
            }
        }
        catch
        {
            // Non-fatal: cache pruning failure should not disrupt delete completion.
        }
    }

    public async Task<VisualDuplicateStatusDto> StartScanAsync(VisualDuplicateScanCommand? command, CancellationToken token)
    {
        string scope = string.Equals(command?.Scope, "all", StringComparison.OrdinalIgnoreCase) ? "all" : "uncoded";
        long? libraryId = command?.LibraryId is > 0 ? command.LibraryId : null;
        int maxDistance = Math.Clamp(command?.MaxDistance ?? 10, 2, 24);
        string mode = NormalizeMode(command?.Mode);
        int concurrency = Math.Clamp(command?.Concurrency ?? DefaultConcurrency(), 1, 8);

        lock (stateLock)
        {
            if (scanStarting || (activeTask is not null && !activeTask.IsCompleted))
                return latestStatus;
            scanStarting = true;
        }

        long? createdTaskId = null;
        bool taskLaunched = false;
        try
        {
            string? ffmpegPath = await ResolveFfmpegPathAsync(token);
            if (ffmpegPath is not null)
            {
                createdTaskId = await TryCreateVisualTaskAsync(
                    "VisualDuplicateScan",
                    scope == "all" ? "全局视觉查重" : "无番号视觉查重",
                    CancellationToken.None);
            }

            CancellationTokenSource? previousCts;
            lock (stateLock)
            {
                if (activeTask is not null && !activeTask.IsCompleted)
                    return latestStatus;

                previousCts = activeCts;
                activeCts = new CancellationTokenSource();
                latestStatus = new(
                    ffmpegPath is null ? "Failed" : "Running",
                    scope,
                    libraryId,
                    maxDistance,
                    0, 0, 0, 0, 0,
                    ffmpegPath is not null,
                    DateTimeOffset.UtcNow.ToString("O"),
                    ffmpegPath is null ? "未检测到 FFmpeg，无法抽取关键帧进行视觉去重。" : null,
                    [],
                    Mode: mode,
                    Concurrency: concurrency,
                    Phase: ffmpegPath is null ? "idle" : "extracting",
                    ItemsPerSecond: 0,
                    EstimatedRemainingSeconds: null,
                    TaskId: createdTaskId);

                if (ffmpegPath is null)
                {
                    activeCts.Dispose();
                    activeCts = null;
                    return latestStatus;
                }

                CancellationToken scanToken = activeCts.Token;
                activeTask = Task.Run(() => RunScanAsync(scope, libraryId, maxDistance, mode, concurrency, ffmpegPath, createdTaskId, scanToken), CancellationToken.None);
                taskLaunched = true;
            }

            previousCts?.Dispose();
            return GetStatus();
        }
        finally
        {
            lock (stateLock)
                scanStarting = false;
            if (!taskLaunched && createdTaskId is > 0)
                await TryFinalizeVisualTaskAsync(createdTaskId, "Cancelled", "Cancelled", 0, 0, "扫描启动未完成，已取消。", "扫描启动未完成，已取消。");
        }
    }

    public bool IsExecuting(long taskId)
    {
        if (taskId <= 0) return false;
        if (activeVerifyCts.ContainsKey(taskId)) return true;
        lock (stateLock)
            return activeTask is not null && !activeTask.IsCompleted && latestStatus.TaskId == taskId;
    }

    public VisualDuplicateStatusDto Cancel() => CancelAsync(CancellationToken.None).GetAwaiter().GetResult();

    public async Task<VisualDuplicateStatusDto> CancelAsync(CancellationToken token = default)
    {
        long? taskIdToCancel = null;
        lock (stateLock)
        {
            if (activeCts is not null && activeTask is not null && !activeTask.IsCompleted)
            {
                try { activeCts.Cancel(); } catch { }
                taskIdToCancel = latestStatus.TaskId;
                latestStatus = latestStatus with { State = "Cancelled", Phase = "idle", EstimatedRemainingSeconds = null, Error = "用户已取消视觉查重扫描。" };
            }
        }
        await TryAppendVisualTaskLogAsync(taskIdToCancel, "Warning", "用户请求取消视觉查重扫描。");
        if (taskIdToCancel is > 0)
            _ = await TryFinalizeVisualTaskAsync(taskIdToCancel.Value, "Cancelled", "Cancelled", 0, 0, "用户已取消视觉查重扫描。", "用户已取消视觉查重扫描。");
        return GetStatus();
    }

    public async Task<TaskMutationResult> CancelTaskAsync(long taskId, CancellationToken token = default)
    {
        bool matchedActiveScan = false;
        lock (stateLock)
        {
            if (activeCts is not null && activeTask is not null && !activeTask.IsCompleted && latestStatus.TaskId == taskId)
            {
                matchedActiveScan = true;
                try { activeCts.Cancel(); } catch { }
                latestStatus = latestStatus with { State = "Cancelled", Phase = "idle", EstimatedRemainingSeconds = null, Error = "用户已取消视觉查重扫描。" };
            }
        }
        bool matchedActiveVerify = false;
        if (activeVerifyCts.TryGetValue(taskId, out CancellationTokenSource? verifyCts))
        {
            matchedActiveVerify = true;
            try { verifyCts.Cancel(); } catch { }
        }
        bool updated = await TryFinalizeVisualTaskAsync(taskId, "Cancelled", "Cancelled", 0, 0, "用户已取消视觉任务。", "用户已取消视觉任务。");
        if (updated || matchedActiveScan || matchedActiveVerify)
            await TryAppendVisualTaskLogAsync(taskId, "Warning", matchedActiveScan ? "用户已取消视觉查重扫描。" : "用户已终止该视觉任务。");
        return new(taskId, "Cancelled", "已停止视觉查重任务。");
    }

    public async Task RecoverInterruptedTasksAsync(CancellationToken token = default)
    {
        if (!File.Exists(databasePath)) return;
        try
        {
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                if (!await TableExistsAsync(connection, "Tasks", ct)) return;
                bool hasStage = await ColumnExistsAsync(connection, "Tasks", "Stage", ct);
                bool hasSummary = await ColumnExistsAsync(connection, "Tasks", "ResultSummary", ct);
                bool hasUpdated = await ColumnExistsAsync(connection, "Tasks", "UpdatedAt", ct);
                var sets = new List<string> { "Status='Cancelled'", "ErrorMessage=$msg", "CompletedAt=$at" };
                if (hasStage) sets.Add("Stage='Cancelled'");
                if (hasSummary) sets.Add("ResultSummary=$msg");
                if (hasUpdated) sets.Add("UpdatedAt=$at");
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.CommandText = $"UPDATE Tasks SET {string.Join(", ", sets)} WHERE TaskType IN ('VisualDuplicateScan','VisualDuplicateVerify') AND Status IN ('Running','Pending','Preparing')";
                cmd.Parameters.AddWithValueSafe("$msg", "服务重启时自动中止未完成的视觉查重任务。");
                cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }, token, maxAttempts: 4);
        }
        catch
        {
            // Non-fatal: startup recovery must not abort host boot.
        }
    }

    private static float[] BuildDctCosineTable()
    {
        // 32 samples x 8 frequencies (u = 0..7)
        float[] table = new float[PHashWidth * 8];
        for (int x = 0; x < PHashWidth; x++)
        {
            for (int u = 0; u < 8; u++)
                table[(x * 8) + u] = MathF.Cos(((2f * x + 1f) * u * MathF.PI) / (2f * PHashWidth));
        }
        return table;
    }

    private static byte[][] BuildLshBandBitIndices()
    {
        // 12 bands x 12 bits covering all 64 bits with overlapping deterministic bit positions.
        byte[] perm = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var rng = new Random(0x51A7F3C9);
        for (int i = perm.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (perm[i], perm[j]) = (perm[j], perm[i]);
        }
        byte[][] bands = new byte[12][];
        int cursor = 0;
        for (int b = 0; b < 12; b++)
        {
            bands[b] = new byte[12];
            for (int k = 0; k < 12; k++)
            {
                bands[b][k] = perm[cursor % 64];
                cursor++;
            }
        }
        return bands;
    }

    internal static (ulong Hash, bool IsFlat) ComputePHash64(ReadOnlySpan<byte> gray32x32)
    {
        if (gray32x32.Length != PHashByteLength)
            return (0UL, true);

        byte min = byte.MaxValue;
        byte max = byte.MinValue;
        double sum = 0;
        for (int i = 0; i < PHashByteLength; i++)
        {
            byte v = gray32x32[i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        if (max - min < 16)
            return (0UL, true);

        double mean = sum / PHashByteLength;
        double varianceSum = 0;
        for (int i = 0; i < PHashByteLength; i++)
        {
            double diff = gray32x32[i] - mean;
            varianceSum += diff * diff;
        }
        if (varianceSum / PHashByteLength < 25d)
            return (0UL, true);

        Span<float> temp = stackalloc float[PHashWidth * 8];
        for (int y = 0; y < PHashWidth; y++)
        {
            int rowBase = y * PHashWidth;
            int outBase = y * 8;
            for (int u = 0; u < 8; u++)
            {
                float acc = 0;
                for (int x = 0; x < PHashWidth; x++)
                    acc += gray32x32[rowBase + x] * DctCosineTable[(x * 8) + u];
                temp[outBase + u] = acc;
            }
        }

        Span<float> dct = stackalloc float[64];
        for (int v = 0; v < 8; v++)
        {
            int outBase = v * 8;
            for (int u = 0; u < 8; u++)
            {
                float acc = 0;
                for (int y = 0; y < PHashWidth; y++)
                    acc += temp[(y * 8) + u] * DctCosineTable[(y * 8) + v];
                dct[outBase + u] = acc;
            }
        }

        Span<float> ac = stackalloc float[63];
        Span<float> sorted = stackalloc float[63];
        for (int k = 1; k < 64; k++)
        {
            float val = dct[k];
            ac[k - 1] = val;
            sorted[k - 1] = val;
        }
        for (int i = 1; i < sorted.Length; i++)
        {
            float key = sorted[i];
            int j = i - 1;
            while (j >= 0 && sorted[j] > key)
            {
                sorted[j + 1] = sorted[j];
                j--;
            }
            sorted[j + 1] = key;
        }
        float median = sorted[31];

        ulong hash = 0UL;
        for (int k = 0; k < 63; k++)
        {
            if (ac[k] > median)
                hash |= 1UL << k;
        }

        int ones = BitOperations.PopCount(hash);
        if (ones is < 6 or > 58)
            return (0UL, true);

        return (hash, false);
    }

    internal static double[] BuildSampleTimestamps(double durationSeconds, string mode)
    {
        string norm = NormalizeMode(mode);
        if (durationSeconds <= 0.5d)
            return [10d, 30d, 60d, 120d, 240d, 420d, 600d, 900d, 1200d, 1500d, 1800d, 2400d];

        var list = new List<double>(64);
        if (norm == "fast")
        {
            if (durationSeconds <= 10d)
            {
                foreach (double ratio in new[] { 0.12d, 0.27d, 0.42d, 0.58d, 0.73d, 0.88d })
                    list.Add(Math.Round(Math.Clamp(durationSeconds * ratio, 0.2d, Math.Max(0.2d, durationSeconds - 0.2d)), 2));
                return list.Distinct().ToArray();
            }
            double start = Math.Max(2d, durationSeconds * 0.06d);
            double end = Math.Max(start + 1d, durationSeconds - Math.Max(4d, durationSeconds * 0.06d));
            for (int i = 0; i < 12; i++)
            {
                double t = start + ((end - start) * i / 11d);
                list.Add(Math.Round(Math.Clamp(t, 0.5d, durationSeconds - 1.5d), 2));
            }
            return list.Distinct().ToArray();
        }

        if (durationSeconds <= 12d)
        {
            double step = Math.Max(1d, (durationSeconds - 1.5d) / 11d);
            for (double t = 0.8d; t <= durationSeconds - 0.4d && list.Count < 12; t += step)
                list.Add(Math.Round(t, 2));
            return list.Count > 0 ? list.Distinct().ToArray() : [Math.Round(durationSeconds * 0.5d, 2)];
        }

        double maxEnd = Math.Max(4d, durationSeconds - 4d);
        if (norm == "deep")
        {
            double step = durationSeconds <= 120d ? 4d
                : durationSeconds <= 600d ? 15d
                : Math.Max(30d, Math.Ceiling((durationSeconds - 20d) / 63d));
            double start = Math.Min(10d, step * 0.5d);
            for (double t = Math.Max(2d, start); t <= maxEnd && list.Count < 64; t += step)
                list.Add(Math.Round(t, 2));
            return list.Distinct().ToArray();
        }

        // "cross": fixed-rhythm grid so truncated / longer versions intersect cleanly on shared timestamps.
        double gridStep = durationSeconds <= 120d ? 5d
            : durationSeconds <= 600d ? 20d
            : durationSeconds <= 2400d ? 60d
            : durationSeconds <= 3600d ? 90d
            : Math.Ceiling((durationSeconds - 60d) / 39d);
        double gridStart = durationSeconds <= 120d ? 2d
            : durationSeconds <= 600d ? 10d
            : 30d;
        for (double t = gridStart; t <= maxEnd && list.Count < 40; t += gridStep)
            list.Add(Math.Round(t, 2));
        return list.Count > 0 ? list.Distinct().ToArray() : [Math.Round(durationSeconds * 0.5d, 2)];
    }

    internal static DenseMatchResult CompareDenseFingerprints(
        DenseVideoFingerprint a,
        DenseVideoFingerprint b,
        int maxDistance,
        string mode)
    {
        if (a.Samples.Count == 0 || b.Samples.Count == 0)
            return new(false, 64d, "same_length", 0, 0, 0d);

        DenseFrameSample[] validA = a.Samples.Where(s => s.Hash != 0UL).ToArray();
        DenseFrameSample[] validB = b.Samples.Where(s => s.Hash != 0UL).ToArray();
        int minValid = Math.Min(validA.Length, validB.Length);
        if (minValid == 0)
            return new(false, 64d, "same_length", 0, 0, 0d);

        string normMode = NormalizeMode(mode);
        if (normMode == "fast")
        {
            if (a.DurationSeconds > 0 && b.DurationSeconds > 0)
            {
                double tol = Math.Max(20d, Math.Max(a.DurationSeconds, b.DurationSeconds) * 0.20d);
                if (Math.Abs(a.DurationSeconds - b.DurationSeconds) > tol)
                    return new(false, 64d, "same_length", 0, minValid, 0d);
            }

            int matched = 0;
            int totalDist = 0;
            var usedB = new bool[validB.Length];
            var matchedPairs = new List<(int I, int J, int Dist)>();
            for (int i = 0; i < validA.Length; i++)
            {
                int mappedJ = (int)Math.Round(i * ((double)Math.Max(0, validB.Length - 1) / Math.Max(1, validA.Length - 1)));
                int bestJ = -1;
                int bestD = int.MaxValue;
                for (int dj = -1; dj <= 1; dj++)
                {
                    int j = mappedJ + dj;
                    if (j < 0 || j >= validB.Length || usedB[j]) continue;
                    int d = HammingDistance(validA[i].Hash, validB[j].Hash);
                    if (d <= maxDistance && d < bestD)
                    {
                        bestD = d;
                        bestJ = j;
                    }
                }
                if (bestJ >= 0)
                {
                    usedB[bestJ] = true;
                    matched++;
                    totalDist += bestD;
                    matchedPairs.Add((i, bestJ, bestD));
                }
            }

            int minReq = minValid >= 6 ? 3 : minValid >= 2 ? 2 : 1;
            double overlap = matched / (double)minValid;
            if (matched >= minReq && overlap >= 0.40d)
            {
                (int repI, int repJ, _) = PickRepresentativeMatchedPair(matchedPairs);
                return new(true, totalDist / (double)matched, "same_length", matched, minValid, 0d,
                    Math.Round(validA[repI].Second, 1), Math.Round(validB[repJ].Second, 1));
            }
            return new(false, 64d, "same_length", 0, minValid, 0d);
        }

        // Cross-duration & offset mode (Video Comparer style Δt clustering + monotonic 1-to-1 matching).
        var rawHits = new List<(int I, int J, int Dist, double DeltaT)>();
        for (int i = 0; i < validA.Length; i++)
        {
            ulong ha = validA[i].Hash;
            for (int j = 0; j < validB.Length; j++)
            {
                int d = HammingDistance(ha, validB[j].Hash);
                if (d <= maxDistance)
                    rawHits.Add((i, j, d, validB[j].Second - validA[i].Second));
            }
        }

        int minReqCross = minValid >= 12 ? 4 : minValid >= 6 ? 3 : 2;
        if (rawHits.Count < minReqCross)
            return new(false, 64d, "same_length", 0, minValid, 0d);

        double stepA = validA.Length > 1
            ? (validA[^1].Second - validA[0].Second) / Math.Max(1, validA.Length - 1)
            : 30d;
        double stepB = validB.Length > 1
            ? (validB[^1].Second - validB[0].Second) / Math.Max(1, validB.Length - 1)
            : 30d;
        double windowSec = Math.Max(20d, Math.Max(stepA, stepB) * 0.85d);

        int bestMatched = 0;
        double bestAvgDist = 64d;
        double bestOffset = 0d;
        List<(int I, int J, int Dist)>? bestSequence = null;

        var testedCenters = new List<double>();
        for (int h = 0; h < rawHits.Count; h++)
        {
            double center = rawHits[h].DeltaT;
            if (testedCenters.Any(c => Math.Abs(c - center) <= windowSec * 0.35d))
                continue;
            testedCenters.Add(center);

            // Collect hits within [center - windowSec, center + windowSec], then pick monotonic 1-to-1 sequence.
            var windowHits = rawHits
                .Where(x => Math.Abs(x.DeltaT - center) <= windowSec)
                .OrderBy(x => x.I)
                .ThenBy(x => x.Dist)
                .ThenBy(x => x.J)
                .ToList();
            if (windowHits.Count < minReqCross) continue;

            int count = 0;
            int distSum = 0;
            double offsetSum = 0d;
            int lastI = -1;
            int lastJ = -1;
            var seq = new List<(int I, int J, int Dist)>();
            foreach (var hit in windowHits)
            {
                if (hit.I <= lastI || hit.J <= lastJ) continue;
                lastI = hit.I;
                lastJ = hit.J;
                count++;
                distSum += hit.Dist;
                offsetSum += hit.DeltaT;
                seq.Add((hit.I, hit.J, hit.Dist));
            }

            if (count == 0) continue;
            double avgD = distSum / (double)count;
            if (count > bestMatched || (count == bestMatched && avgD < bestAvgDist))
            {
                bestMatched = count;
                bestAvgDist = avgD;
                bestOffset = Math.Round(offsetSum / count, 1);
                bestSequence = seq;
            }
        }

        double bestOverlap = bestMatched / (double)minValid;
        bool matchedCross = bestMatched >= minReqCross && (bestOverlap >= 0.22d || bestMatched >= 6);
        if (!matchedCross)
            return new(false, 64d, "same_length", bestMatched, minValid, bestOffset);

        double ratio = (a.DurationSeconds > 0 && b.DurationSeconds > 0)
            ? Math.Min(a.DurationSeconds, b.DurationSeconds) / Math.Max(a.DurationSeconds, b.DurationSeconds)
            : 1d;
        string matchKind = ratio < 0.85d
            ? "partial_overlap"
            : Math.Abs(bestOffset) >= 10d
                ? "offset_match"
                : "same_length";
        (int crossI, int crossJ, _) = PickRepresentativeMatchedPair(bestSequence!);
        return new(true, bestAvgDist, matchKind, bestMatched, minValid, bestOffset,
            Math.Round(validA[crossI].Second, 1), Math.Round(validB[crossJ].Second, 1));
    }

    internal static DenseMatchResult CompareDenseFingerprintsWithCrop(
        DenseVideoFingerprint fullA,
        DenseVideoFingerprint? cropA,
        DenseVideoFingerprint fullB,
        DenseVideoFingerprint? cropB,
        int maxDistance,
        string mode)
    {
        DenseMatchResult fullResult = CompareDenseFingerprints(fullA, fullB, maxDistance, mode);
        DenseMatchResult? bestMatch = fullResult.Matched ? fullResult : null;
        int cropMaxDist = Math.Max(4, maxDistance - 1);

        void Consider(DenseVideoFingerprint? left, DenseVideoFingerprint? right)
        {
            if (left is null || right is null) return;
            DenseMatchResult candidate = CompareDenseFingerprints(left, right, cropMaxDist, mode);
            if (!candidate.Matched) return;
            if (bestMatch is null
                || candidate.AvgDistance < bestMatch.AvgDistance
                || (Math.Abs(candidate.AvgDistance - bestMatch.AvgDistance) < 1e-6d && candidate.MatchedFrames > bestMatch.MatchedFrames))
            {
                bestMatch = candidate;
            }
        }

        Consider(cropA, cropB);
        Consider(cropA, fullB);
        Consider(fullA, cropB);
        return bestMatch ?? fullResult;
    }

    private static (int I, int J, int Dist) PickRepresentativeMatchedPair(IReadOnlyList<(int I, int J, int Dist)> pairs)
    {
        int mid = pairs.Count / 2;
        int lo = Math.Max(0, mid - 1);
        int hi = Math.Min(pairs.Count - 1, mid + 1);
        var best = pairs[mid];
        for (int k = lo; k <= hi; k++)
        {
            if (pairs[k].Dist < best.Dist)
                best = pairs[k];
        }
        return best;
    }

    internal static IReadOnlyList<VisualDuplicateGroupDto> ClusterDenseGroups(
        IReadOnlyList<DenseCandidate> items,
        int maxDistance,
        string mode)
    {
        if (items.Count < 2) return [];

        int n = items.Count;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        var edgeDetails = new List<(int A, int B, DenseMatchResult Match)>();

        if (n <= 350)
        {
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    if (items[i].Row.MovieId == items[j].Row.MovieId) continue;
                    DenseMatchResult res = CompareDenseFingerprintsWithCrop(
                        items[i].Fingerprint, items[i].CropFingerprint,
                        items[j].Fingerprint, items[j].CropFingerprint,
                        maxDistance, mode);
                    if (res.Matched)
                    {
                        Union(i, j);
                        edgeDetails.Add((i, j, res));
                    }
                }
            }
        }
        else
        {
            // 12-band 12-bit LSH Multi-Index Hashing for 5k-10k+ scale libraries (indexes both full and center-crop frames).
            int megaThreshold = Math.Max(64, n / 4);
            var pairHitCounts = new Dictionary<long, int>();
            for (int band = 0; band < LshBandBitIndices.Length; band++)
            {
                byte[] maskBits = LshBandBitIndices[band];
                var buckets = new Dictionary<int, List<int>>(4096);
                for (int i = 0; i < n; i++)
                {
                    var seenBucketsForItem = new HashSet<int>();
                    void IndexSamples(IReadOnlyList<DenseFrameSample>? samples)
                    {
                        if (samples is null) return;
                        for (int s = 0; s < samples.Count; s++)
                        {
                            ulong h = samples[s].Hash;
                            if (h == 0UL) continue;
                            int key = 0;
                            for (int b = 0; b < 12; b++)
                            {
                                if (((h >> maskBits[b]) & 1UL) != 0UL)
                                    key |= 1 << b;
                            }
                            if (!seenBucketsForItem.Add(key)) continue;
                            if (!buckets.TryGetValue(key, out List<int>? list))
                                buckets[key] = list = [];
                            list.Add(i);
                        }
                    }
                    IndexSamples(items[i].Fingerprint.Samples);
                    IndexSamples(items[i].CropFingerprint?.Samples);
                }

                foreach (List<int> bucket in buckets.Values)
                {
                    if (bucket.Count < 2 || bucket.Count > megaThreshold) continue;
                    for (int a = 0; a < bucket.Count; a++)
                    {
                        int ia = bucket[a];
                        for (int b = a + 1; b < bucket.Count; b++)
                        {
                            int ib = bucket[b];
                            int lo = Math.Min(ia, ib);
                            int hi = Math.Max(ia, ib);
                            if (items[lo].Row.MovieId == items[hi].Row.MovieId) continue;
                            long pairKey = ((long)lo << 32) | (uint)hi;
                            pairHitCounts[pairKey] = pairHitCounts.GetValueOrDefault(pairKey) + 1;
                        }
                    }
                }
            }

            foreach (KeyValuePair<long, int> pair in pairHitCounts)
            {
                int i = (int)(pair.Key >> 32);
                int j = (int)(uint)pair.Key;
                int minValid = Math.Min(
                    items[i].Fingerprint.Samples.Count(s => s.Hash != 0UL),
                    items[j].Fingerprint.Samples.Count(s => s.Hash != 0UL));
                int requiredHits = minValid < 4 ? 1 : 2;
                if (pair.Value < requiredHits) continue;

                DenseMatchResult res = CompareDenseFingerprintsWithCrop(
                    items[i].Fingerprint, items[i].CropFingerprint,
                    items[j].Fingerprint, items[j].CropFingerprint,
                    maxDistance, mode);
                if (res.Matched)
                {
                    Union(i, j);
                    edgeDetails.Add((i, j, res));
                }
            }
        }

        var clusters = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!clusters.TryGetValue(root, out List<int>? list))
                clusters[root] = list = [];
            list.Add(i);
        }

        var groups = new List<VisualDuplicateGroupDto>();
        foreach (KeyValuePair<int, List<int>> entry in clusters)
        {
            if (entry.Value.Count < 2) continue;
            var memberSet = new HashSet<int>(entry.Value);
            var clusterEdges = edgeDetails
                .Where(e => memberSet.Contains(e.A) && memberSet.Contains(e.B))
                .ToArray();
            DenseMatchResult[] relevant = clusterEdges.Select(e => e.Match).ToArray();
            double avgDist = relevant.Length > 0 ? relevant.Average(m => m.AvgDistance) : 0d;
            double similarity = Math.Round(Math.Clamp((1d - (avgDist / 64d)) * 100d, 0d, 100d), 1);
            DenseMatchResult? topMatch = relevant.OrderByDescending(m => m.MatchedFrames).ThenBy(m => m.AvgDistance).FirstOrDefault();

            List<int> memberIndices = entry.Value;
            double[] memberDurations = memberIndices.Select(i => items[i].Row.DurationSeconds).Where(d => d > 1d).ToArray();
            double maxDur = memberDurations.Length > 0 ? memberDurations.Max() : 0d;
            double minDur = memberDurations.Length > 0 ? memberDurations.Min() : 0d;
            bool hasDurSpread = memberDurations.Length >= 2 && (maxDur - minDur) > Math.Max(30d, maxDur * 0.15d);

            List<DenseCandidate> ordered = memberIndices
                .Select(idx => items[idx])
                .OrderByDescending(c => CompletenessTier(c.Row.DurationSeconds, maxDur, hasDurSpread))
                .ThenByDescending(c => (long)Math.Max(0, c.Row.ResolutionWidth) * Math.Max(0, c.Row.ResolutionHeight))
                .ThenByDescending(c => EstimateBitrateKbps(c.Row.FileSize, c.Row.DurationSeconds))
                .ThenByDescending(c => c.Row.FileSize)
                .ThenByDescending(c => c.Row.Favorite ? 1 : 0)
                .ThenByDescending(c => c.Row.Rating)
                .ThenBy(c => c.Row.MovieId)
                .ToList();

            var matchedSecondByFileId = new Dictionary<long, double>(memberIndices.Count);
            int anchorIdx = memberIndices.First(idx => items[idx].Row.MediaFileId == ordered[0].Row.MediaFileId);
            var anchorEdges = clusterEdges
                .Where(e => e.A == anchorIdx || e.B == anchorIdx)
                .OrderByDescending(e => e.Match.MatchedFrames)
                .ThenBy(e => e.Match.AvgDistance)
                .ToArray();

            var bestAlignedMap = new Dictionary<int, double>();
            int bestValidCount = -1;
            int bestEdgeScore = -1;
            double[] candidateAnchorSecs = anchorEdges
                .Select(e => e.A == anchorIdx ? e.Match.MatchedSecondA : e.Match.MatchedSecondB)
                .Where(s => s > 0d)
                .Distinct()
                .ToArray();

            if (candidateAnchorSecs.Length == 0 && ordered[0].Row.DurationSeconds > 2d)
                candidateAnchorSecs = [Math.Round(ordered[0].Row.DurationSeconds * 0.25d, 1)];

            foreach (double rootSec in candidateAnchorSecs)
            {
                var aligned = new Dictionary<int, double> { [anchorIdx] = rootSec };
                var bfs = new Queue<int>();
                bfs.Enqueue(anchorIdx);
                int validReach = 0;
                int edgeScore = 0;

                while (bfs.Count > 0)
                {
                    int u = bfs.Dequeue();
                    foreach (var e in clusterEdges
                        .Where(edge => edge.A == u || edge.B == u)
                        .OrderByDescending(edge => edge.Match.MatchedFrames)
                        .ThenBy(edge => edge.Match.AvgDistance))
                    {
                        int v = e.A == u ? e.B : e.A;
                        if (aligned.ContainsKey(v)) continue;
                        double uSec = e.A == u ? e.Match.MatchedSecondA : e.Match.MatchedSecondB;
                        double vSec = e.A == u ? e.Match.MatchedSecondB : e.Match.MatchedSecondA;
                        double durV = items[v].Row.DurationSeconds;
                        double targetV;
                        if (uSec > 0d && vSec > 0d)
                        {
                            double shifted = aligned[u] + (vSec - uSec);
                            bool inRange = durV <= 2d || (shifted >= 0.2d && shifted <= durV - 0.5d);
                            targetV = inRange
                                ? (durV > 2d ? Math.Round(Math.Clamp(shifted, 0.5d, durV - 1.5d), 1) : Math.Round(Math.Max(0.5d, shifted), 1))
                                : vSec;
                            if (inRange) validReach++;
                            edgeScore += e.Match.MatchedFrames;
                        }
                        else
                        {
                            targetV = vSec > 0d ? vSec : aligned[u];
                        }
                        aligned[v] = targetV;
                        bfs.Enqueue(v);
                    }
                }

                if (validReach > bestValidCount || (validReach == bestValidCount && edgeScore > bestEdgeScore))
                {
                    bestValidCount = validReach;
                    bestEdgeScore = edgeScore;
                    bestAlignedMap = aligned;
                }
            }

            foreach (int idx in memberIndices)
            {
                if (bestAlignedMap.TryGetValue(idx, out double alignedSec) && alignedSec > 0d)
                {
                    matchedSecondByFileId[items[idx].Row.MediaFileId] = alignedSec;
                }
                else
                {
                    var fallbackEdge = clusterEdges
                        .Where(e => e.A == idx || e.B == idx)
                        .OrderByDescending(e => e.Match.MatchedFrames)
                        .ThenBy(e => e.Match.AvgDistance)
                        .FirstOrDefault();
                    if (fallbackEdge.Match is not null)
                    {
                        double sec = fallbackEdge.A == idx ? fallbackEdge.Match.MatchedSecondA : fallbackEdge.Match.MatchedSecondB;
                        if (sec > 0d) matchedSecondByFileId[items[idx].Row.MediaFileId] = sec;
                    }
                }
            }

            DenseCandidate best = ordered[0];
            DenseCandidate runnerUp = ordered[1];
            var reasons = BuildKeepReasons(
                new(best.Row.MovieId, best.Row.MediaFileId, best.Row.Code, best.Row.Title, best.Row.FileName, best.Row.FilePath,
                    best.Row.FileSize, best.Row.ResolutionWidth, best.Row.ResolutionHeight, best.Row.DurationSeconds,
                    best.Row.LibraryName, best.Row.SourceType, best.Row.Edition, best.Row.Rating, best.Row.Favorite,
                    new(best.Row.MovieId, best.Row.MediaFileId, best.Row.FileSize, best.Fingerprint.LastWriteTicks, best.Row.DurationSeconds, []),
                    best.Row.HasCover),
                new(runnerUp.Row.MovieId, runnerUp.Row.MediaFileId, runnerUp.Row.Code, runnerUp.Row.Title, runnerUp.Row.FileName, runnerUp.Row.FilePath,
                    runnerUp.Row.FileSize, runnerUp.Row.ResolutionWidth, runnerUp.Row.ResolutionHeight, runnerUp.Row.DurationSeconds,
                    runnerUp.Row.LibraryName, runnerUp.Row.SourceType, runnerUp.Row.Edition, runnerUp.Row.Rating, runnerUp.Row.Favorite,
                    new(runnerUp.Row.MovieId, runnerUp.Row.MediaFileId, runnerUp.Row.FileSize, runnerUp.Fingerprint.LastWriteTicks, runnerUp.Row.DurationSeconds, []),
                    runnerUp.Row.HasCover));

            var dtoItems = new List<VisualDuplicateItemDto>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                DbMovieRow r = ordered[i].Row;
                dtoItems.Add(new(
                    r.MovieId,
                    r.MediaFileId,
                    r.Code,
                    r.Title,
                    r.FileName,
                    r.FilePath,
                    r.FileSize,
                    r.ResolutionWidth,
                    r.ResolutionHeight,
                    r.DurationSeconds,
                    EstimateBitrateKbps(r.FileSize, r.DurationSeconds),
                    r.LibraryName,
                    r.SourceType,
                    r.Edition,
                    r.Rating,
                    r.Favorite,
                    i == 0 ? "建议保留" : "候选清理",
                    i == 0 ? reasons : [],
                    r.HasCover,
                    matchedSecondByFileId.TryGetValue(r.MediaFileId, out double matchedSec) ? matchedSec : null));
            }

            groups.Add(new(
                $"visual-{best.Row.MovieId}",
                similarity,
                (int)Math.Round(avgDist),
                dtoItems.Count,
                dtoItems,
                MatchKind: topMatch?.MatchKind ?? "same_length",
                MatchedFrames: topMatch?.MatchedFrames ?? 0,
                TotalComparedFrames: topMatch?.MinValidFrames ?? 0,
                EstimatedOffsetSeconds: topMatch?.EstimatedOffsetSeconds ?? 0d));
        }

        return groups
            .OrderByDescending(g => g.SimilarityPercent)
            .ThenByDescending(g => g.Items.Sum(i => i.FileSize))
            .ToArray();
    }

    internal static (ulong Hash, bool IsFlat) ComputeDHash64(ReadOnlySpan<byte> gray9x8)
    {
        if (gray9x8.Length != HashByteLength)
            return (0UL, true);

        byte min = byte.MaxValue;
        byte max = byte.MinValue;
        for (int i = 0; i < gray9x8.Length; i++)
        {
            byte v = gray9x8[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
        if (max - min < 12)
            return (0UL, true);

        ulong hash = 0UL;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            int rowOffset = y * 9;
            for (int x = 0; x < 8; x++)
            {
                if (gray9x8[rowOffset + x] > gray9x8[rowOffset + x + 1])
                    hash |= 1UL << bit;
                bit++;
            }
        }
        return (hash, false);
    }

    internal static int HammingDistance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    internal static (bool Matched, double AvgDistance) CompareFingerprints(
        VideoVisualFingerprint a,
        VideoVisualFingerprint b,
        int maxDistance)
    {
        if (a.FrameHashes.Count == 0 || b.FrameHashes.Count == 0)
            return (false, 64d);

        if (a.DurationSeconds > 0 && b.DurationSeconds > 0)
        {
            double tolerance = Math.Max(20d, Math.Max(a.DurationSeconds, b.DurationSeconds) * 0.18d);
            if (Math.Abs(a.DurationSeconds - b.DurationSeconds) > tolerance)
                return (false, 64d);
        }

        int len = Math.Min(a.FrameHashes.Count, b.FrameHashes.Count);
        int compared = 0;
        int totalDist = 0;
        for (int i = 0; i < len; i++)
        {
            ulong ha = a.FrameHashes[i];
            ulong hb = b.FrameHashes[i];
            if (ha == 0UL || hb == 0UL) continue;
            totalDist += HammingDistance(ha, hb);
            compared++;
        }

        if (compared == 0) return (false, 64d);
        int maxValidAvailable = Math.Min(
            a.FrameHashes.Count(h => h != 0UL),
            b.FrameHashes.Count(h => h != 0UL));
        if (maxValidAvailable >= 2 && compared < 2)
            return (false, 64d);

        double avg = totalDist / (double)compared;
        return (avg <= maxDistance, avg);
    }

    internal static IReadOnlyList<VisualDuplicateGroupDto> ClusterGroups(
        IReadOnlyList<VisualDuplicateCandidate> items,
        int maxDistance)
    {
        if (items.Count < 2) return [];

        int n = items.Count;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        var edgeDistances = new List<(int A, int B, double Dist)>();
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                if (items[i].MovieId == items[j].MovieId) continue;
                (bool matched, double avgDist) = CompareFingerprints(
                    items[i].Fingerprint, items[j].Fingerprint, maxDistance);
                if (matched)
                {
                    Union(i, j);
                    edgeDistances.Add((i, j, avgDist));
                }
            }
        }

        var clusters = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!clusters.TryGetValue(root, out List<int>? list))
            {
                list = [];
                clusters[root] = list;
            }
            list.Add(i);
        }

        var groups = new List<VisualDuplicateGroupDto>();
        foreach (KeyValuePair<int, List<int>> entry in clusters)
        {
            if (entry.Value.Count < 2) continue;
            var memberSet = new HashSet<int>(entry.Value);
            double[] relevantDistances = edgeDistances
                .Where(e => memberSet.Contains(e.A) && memberSet.Contains(e.B))
                .Select(e => e.Dist)
                .ToArray();
            double avgDist = relevantDistances.Length > 0 ? relevantDistances.Average() : 0d;
            double similarity = Math.Round(Math.Clamp((1d - (avgDist / 64d)) * 100d, 0d, 100d), 1);

            double[] groupDurations = entry.Value.Select(idx => items[idx].DurationSeconds).Where(d => d > 1d).ToArray();
            double maxDur = groupDurations.Length > 0 ? groupDurations.Max() : 0d;
            double minDur = groupDurations.Length > 0 ? groupDurations.Min() : 0d;
            bool hasDurSpread = groupDurations.Length >= 2 && (maxDur - minDur) > Math.Max(30d, maxDur * 0.15d);

            List<VisualDuplicateCandidate> ordered = entry.Value
                .Select(idx => items[idx])
                .OrderByDescending(c => CompletenessTier(c.DurationSeconds, maxDur, hasDurSpread))
                .ThenByDescending(c => (long)Math.Max(0, c.ResolutionWidth) * Math.Max(0, c.ResolutionHeight))
                .ThenByDescending(c => EstimateBitrateKbps(c.FileSize, c.DurationSeconds))
                .ThenByDescending(c => c.FileSize)
                .ThenByDescending(c => c.Favorite ? 1 : 0)
                .ThenByDescending(c => c.Rating)
                .ThenBy(c => c.MovieId)
                .ToList();

            VisualDuplicateCandidate best = ordered[0];
            VisualDuplicateCandidate runnerUp = ordered[1];
            var reasons = BuildKeepReasons(best, runnerUp);

            var dtoItems = new List<VisualDuplicateItemDto>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                VisualDuplicateCandidate c = ordered[i];
                dtoItems.Add(new(
                    c.MovieId,
                    c.MediaFileId,
                    c.Code,
                    c.Title,
                    c.FileName,
                    c.FilePath,
                    c.FileSize,
                    c.ResolutionWidth,
                    c.ResolutionHeight,
                    c.DurationSeconds,
                    EstimateBitrateKbps(c.FileSize, c.DurationSeconds),
                    c.LibraryName,
                    c.SourceType,
                    c.Edition,
                    c.Rating,
                    c.Favorite,
                    i == 0 ? "建议保留" : "候选清理",
                    i == 0 ? reasons : [],
                    c.HasCover));
            }

            string groupKey = $"visual-{best.MovieId}";
            groups.Add(new(groupKey, similarity, (int)Math.Round(avgDist), dtoItems.Count, dtoItems));
        }

        return groups
            .OrderByDescending(g => g.SimilarityPercent)
            .ThenByDescending(g => g.Items.Sum(i => i.FileSize))
            .ToArray();
    }

    internal static int CompletenessTier(double durationSeconds, double maxDurationSeconds, bool hasDurationSpread)
    {
        if (!hasDurationSpread || maxDurationSeconds <= 1d) return 0;
        if (durationSeconds <= 1d) return 0;
        double fullThreshold = Math.Max(maxDurationSeconds * 0.85d, maxDurationSeconds - 90d);
        if (durationSeconds >= fullThreshold) return 100;
        return (int)Math.Clamp(Math.Floor((durationSeconds / maxDurationSeconds) * 10d) * 10d, 10d, 90d);
    }

    private static IReadOnlyList<string> BuildKeepReasons(VisualDuplicateCandidate best, VisualDuplicateCandidate other)
    {
        var reasons = new List<string>();
        if (best.DurationSeconds > 1d && other.DurationSeconds > 1d
            && (best.DurationSeconds - other.DurationSeconds) > Math.Max(30d, best.DurationSeconds * 0.15d))
        {
            reasons.Add("时长更完整");
        }
        long bestPx = (long)Math.Max(0, best.ResolutionWidth) * Math.Max(0, best.ResolutionHeight);
        long otherPx = (long)Math.Max(0, other.ResolutionWidth) * Math.Max(0, other.ResolutionHeight);
        if (bestPx > otherPx) reasons.Add("分辨率更高");
        if (EstimateBitrateKbps(best.FileSize, best.DurationSeconds) > EstimateBitrateKbps(other.FileSize, other.DurationSeconds))
            reasons.Add("码率更高");
        if (best.FileSize > other.FileSize) reasons.Add("文件体积更完整");
        if (best.Favorite && !other.Favorite) reasons.Add("已收藏");
        if (reasons.Count == 0) reasons.Add("综合质量较优");
        return reasons;
    }

    internal static long EstimateBitrateKbps(long fileSizeBytes, double durationSeconds)
    {
        if (fileSizeBytes <= 0 || durationSeconds <= 1d) return 0;
        return (long)Math.Round((fileSizeBytes * 8d) / (durationSeconds * 1000d));
    }

    private async Task RunScanAsync(string scope, long? libraryId, int maxDistance, string mode, int concurrency, string ffmpegPath, long? taskId, CancellationToken token)
    {
        string cacheDir = string.Empty;
        string binIndexPath = string.Empty;
        string cropIndexPath = string.Empty;
        var cache = new Dictionary<long, DenseVideoFingerprint>();
        var cropCache = new Dictionary<long, DenseVideoFingerprint>();
        int newlyExtractedSinceSave = 0;
        bool fullScanPruned = false;
        object cacheLock = new();
        var sw = Stopwatch.StartNew();
        long lastTaskProgressAt = 0;
        long lastTaskLogAt = Environment.TickCount64;
        int lastTaskLogDone = 0;

        try
        {
            string scopeLabel = scope == "all" ? "全局" : "无番号";
            await TryAppendVisualTaskLogAsync(taskId, "Info", $"开始视觉查重扫描：范围={scopeLabel}，模式={mode}，并发={concurrency}，正在查询候选视频...");
            List<DbMovieRow> rows = await QueryCandidatesAsync(scope, libraryId, token);
            cacheDir = await mediaStorage.ResolveVisualFingerprintCacheDirectoryAsync(token);
            binIndexPath = Path.Combine(cacheDir, "fingerprints-v2.bin");
            cropIndexPath = Path.Combine(cacheDir, CropIndexFileName);
            cache = LoadDenseIndex(binIndexPath);
            cropCache = LoadDenseIndex(cropIndexPath);
            byte requestedTier = TierForMode(mode);

            await TryAppendVisualTaskLogAsync(taskId, "Info", $"已查询到 {rows.Count} 个候选视频，已加载 {cache.Count} 条历史指纹缓存（裁剪缓存 {cropCache.Count} 条），正在校验本地文件状态...");
            UpdateStatus(s => s with { TotalCandidates = rows.Count, Phase = "extracting" });
            await TryUpdateVisualTaskProgressAsync(taskId, "extracting", rows.Count, 0, null);

            var candidates = new List<DenseCandidate>(rows.Count);
            var extractionTargets = new List<DbMovieRow>();
            int cacheHits = 0;
            int cropBackfillCount = 0;
            int processed = 0;
            int preMissing = 0;

            static bool IsValidCacheEntry(Dictionary<long, DenseVideoFingerprint> map, long fileId, FileInfo fi, byte minTier, out DenseVideoFingerprint? fp)
            {
                if (map.TryGetValue(fileId, out fp)
                    && fp.FileSize == fi.Length
                    && fp.LastWriteTicks == fi.LastWriteTimeUtc.Ticks
                    && fp.Tier >= minTier
                    && fp.Samples.Count(s => s.Hash != 0UL) >= 2)
                {
                    return true;
                }
                fp = null;
                return false;
            }

            foreach (DbMovieRow row in rows)
            {
                token.ThrowIfCancellationRequested();
                var fi = new FileInfo(row.FilePath);
                if (!fi.Exists)
                {
                    processed++;
                    preMissing++;
                    continue;
                }
                bool hasFull = IsValidCacheEntry(cache, row.MediaFileId, fi, requestedTier, out DenseVideoFingerprint? cachedFull);
                bool hasCrop = IsValidCacheEntry(cropCache, row.MediaFileId, fi, requestedTier, out DenseVideoFingerprint? cachedCrop);
                if (hasFull && hasCrop)
                {
                    cacheHits++;
                    processed++;
                    double effDur = row.DurationSeconds > 0 ? row.DurationSeconds : cachedFull!.DurationSeconds;
                    candidates.Add(new(row with { DurationSeconds = effDur }, cachedFull!, cachedCrop!));
                }
                else
                {
                    if (hasFull) cropBackfillCount++;
                    extractionTargets.Add(row);
                }
            }

            string startSummary = $"扫描准备就绪：候选 {rows.Count} 个视频（缓存命中 {cacheHits}，待提取 {extractionTargets.Count}{(cropBackfillCount > 0 ? $"，含补建中心裁剪指纹 {cropBackfillCount}" : "")}{(preMissing > 0 ? $"，缺失跳过 {preMissing}" : "")}）。";
            UpdateStatus(s => s with { Processed = processed, CachedHits = cacheHits });
            await TryUpdateVisualTaskProgressAsync(taskId, "extracting", rows.Count, processed, startSummary);
            await TryAppendVisualTaskLogAsync(taskId, "Info", startSummary);

            int newlyExtracted = 0;
            int failed = 0;
            int missingDuringExtract = 0;
            int extractedInRun = 0;
            var extractSw = Stopwatch.StartNew();
            string? ffprobePath = ResolveSiblingFfprobePath(ffmpegPath);

            await Parallel.ForEachAsync(
                extractionTargets,
                new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = token },
                async (row, ct) =>
                {
                    await SqlitePriority.WaitForCpuBackgroundTurnAsync(ct);
                    var fi = new FileInfo(row.FilePath);
                    if (!fi.Exists)
                    {
                        bool writeMissingProgress = false;
                        int missingDone = 0;
                        string? missingSummary = null;
                        lock (cacheLock)
                        {
                            processed++;
                            missingDuringExtract++;
                            long nowTick = Environment.TickCount64;
                            if (nowTick - lastTaskProgressAt >= 2000)
                            {
                                lastTaskProgressAt = nowTick;
                                writeMissingProgress = true;
                                missingDone = processed;
                                missingSummary = $"提取指纹中：已完成 {processed}/{rows.Count}（缓存命中 {cacheHits}，新提取 {newlyExtracted}，失败 {failed}）";
                            }
                            UpdateStatus(s => s with { Processed = processed });
                        }
                        if (writeMissingProgress)
                            await TryUpdateVisualTaskProgressAsync(taskId, "extracting", rows.Count, missingDone, missingSummary);
                        return;
                    }
                    (DenseVideoFingerprint? extractedFull, DenseVideoFingerprint? extractedCrop) = await ExtractDenseFingerprintPairAsync(
                        ffmpegPath, ffprobePath, row, fi, mode, requestedTier, ct);
                    if (extractedFull is not null && row.DurationSeconds <= 0.5d && extractedFull.DurationSeconds > 0.5d)
                        await TryPersistProbedDurationAsync(row.MovieId, row.MediaFileId, extractedFull.DurationSeconds);

                    Dictionary<long, DenseVideoFingerprint>? checkpointSnapshot = null;
                    Dictionary<long, DenseVideoFingerprint>? cropCheckpointSnapshot = null;
                    int checkpointCount = 0;
                    bool shouldWriteTaskProgress = false;
                    bool shouldWriteStepLog = false;
                    int taskDone = 0;
                    string? progressSummary = null;
                    string? stepLogMessage = null;
                    lock (cacheLock)
                    {
                        processed++;
                        extractedInRun++;
                        if (extractedFull is not null)
                        {
                            newlyExtracted++;
                            newlyExtractedSinceSave++;
                            cache[row.MediaFileId] = extractedFull;
                            if (extractedCrop is not null) cropCache[row.MediaFileId] = extractedCrop;
                            double effDur = row.DurationSeconds > 0 ? row.DurationSeconds : extractedFull.DurationSeconds;
                            candidates.Add(new(row with { DurationSeconds = effDur }, extractedFull, extractedCrop));
                        }
                        else if (IsValidCacheEntry(cache, row.MediaFileId, fi, requestedTier, out DenseVideoFingerprint? preservedFull))
                        {
                            double effDur = row.DurationSeconds > 0 ? row.DurationSeconds : preservedFull!.DurationSeconds;
                            candidates.Add(new(row with { DurationSeconds = effDur }, preservedFull!, null));
                            failed++;
                        }
                        else
                        {
                            failed++;
                        }

                        if (newlyExtractedSinceSave >= CheckpointSaveInterval)
                        {
                            checkpointSnapshot = new Dictionary<long, DenseVideoFingerprint>(cache);
                            cropCheckpointSnapshot = new Dictionary<long, DenseVideoFingerprint>(cropCache);
                            checkpointCount = checkpointSnapshot.Count;
                            newlyExtractedSinceSave = 0;
                        }

                        long nowTick = Environment.TickCount64;
                        double elapsedSec = Math.Max(0.25d, extractSw.Elapsed.TotalSeconds);
                        double rate = Math.Round(extractedInRun / elapsedSec, 2);
                        int remaining = Math.Max(0, extractionTargets.Count - extractedInRun);
                        int? eta = rate > 0.01d ? (int)Math.Ceiling(remaining / rate) : null;

                        if (nowTick - lastTaskProgressAt >= 2000)
                        {
                            lastTaskProgressAt = nowTick;
                            shouldWriteTaskProgress = true;
                            taskDone = processed;
                            progressSummary = $"提取指纹中：已完成 {processed}/{rows.Count}（缓存命中 {cacheHits}，新提取 {newlyExtracted}，失败 {failed}）";
                        }

                        if ((processed - lastTaskLogDone >= 25) || (nowTick - lastTaskLogAt >= 15000 && processed > lastTaskLogDone))
                        {
                            lastTaskLogAt = nowTick;
                            lastTaskLogDone = processed;
                            shouldWriteStepLog = true;
                            string itemTag = !string.IsNullOrWhiteSpace(row.Code) ? row.Code : row.FileName;
                            stepLogMessage = $"正在提取视频指纹：{processed}/{rows.Count}（当前：{itemTag}，缓存命中 {cacheHits}，新提取 {newlyExtracted}，速率 {rate:F1} 个/秒）";
                        }

                        UpdateStatus(s => s with
                        {
                            Processed = processed,
                            NewlyExtracted = newlyExtracted,
                            FailedCount = failed,
                            ItemsPerSecond = rate,
                            EstimatedRemainingSeconds = eta,
                        });
                    }

                    if (checkpointSnapshot is not null && !string.IsNullOrEmpty(binIndexPath))
                    {
                        SaveDenseIndex(cacheDir, binIndexPath, checkpointSnapshot);
                        if (cropCheckpointSnapshot is not null && !string.IsNullOrEmpty(cropIndexPath))
                            SaveDenseIndex(cacheDir, cropIndexPath, cropCheckpointSnapshot);
                        await TryAppendVisualTaskLogAsync(taskId, "Info", $"已保存指纹缓存检查点（累计 {checkpointCount} 条）。");
                    }
                    if (shouldWriteTaskProgress)
                        await TryUpdateVisualTaskProgressAsync(taskId, "extracting", rows.Count, taskDone, progressSummary);
                    if (shouldWriteStepLog && !string.IsNullOrEmpty(stepLogMessage))
                        await TryAppendVisualTaskLogAsync(taskId, "Info", stepLogMessage);
                });

            string clusteringSummary = $"指纹阶段完成（缓存命中 {cacheHits}，新提取 {newlyExtracted}，失败 {failed}{(missingDuringExtract > 0 ? $"，缺失跳过 {missingDuringExtract}" : "")}），正在聚类比对 {candidates.Count} 组指纹…";
            UpdateStatus(s => s with { Phase = "clustering", EstimatedRemainingSeconds = 0 });
            await TryUpdateVisualTaskProgressAsync(taskId, "clustering", rows.Count, processed, clusteringSummary);
            await TryAppendVisualTaskLogAsync(taskId, "Info", clusteringSummary);

            if (scope == "all" && libraryId is null && rows.Count > 0)
            {
                HashSet<long> liveFileIds = rows.Select(r => r.MediaFileId).ToHashSet();
                lock (cacheLock)
                {
                    foreach (long staleKey in cache.Keys.Where(k => !liveFileIds.Contains(k)).ToArray())
                    {
                        cache.Remove(staleKey);
                        fullScanPruned = true;
                    }
                    foreach (long staleKey in cropCache.Keys.Where(k => !liveFileIds.Contains(k)).ToArray())
                    {
                        cropCache.Remove(staleKey);
                        fullScanPruned = true;
                    }
                }
            }

            IReadOnlyList<VisualDuplicateGroupDto> groups = ClusterDenseGroups(candidates, maxDistance, mode);
            UpdateStatus(s => s with
            {
                State = "Completed",
                Phase = "completed",
                Processed = processed,
                CachedHits = cacheHits,
                NewlyExtracted = newlyExtracted,
                FailedCount = failed,
                ItemsPerSecond = extractSw.Elapsed.TotalSeconds > 0.25d ? Math.Round(extractedInRun / extractSw.Elapsed.TotalSeconds, 2) : 0,
                EstimatedRemainingSeconds = 0,
                ScannedAt = DateTimeOffset.UtcNow.ToString("O"),
                Groups = groups,
            });
            string failedPart = failed > 0 ? $"，失败 {failed}" : "";
            string summary = $"扫描完成：共 {rows.Count} 部，命中缓存 {cacheHits}，新提取 {newlyExtracted}{failedPart}，发现 {groups.Count} 组视觉相似影片。";
            await TryAppendVisualTaskLogAsync(taskId, "Info", summary);
            await TryFinalizeVisualTaskAsync(taskId, "Completed", "completed", rows.Count, processed, summary, null);
        }
        catch (OperationCanceledException)
        {
            UpdateStatus(s => s with { State = "Cancelled", Phase = "idle", EstimatedRemainingSeconds = null, Error = "视觉查重扫描已取消（已保存当前缓存进度）。" });
            await TryAppendVisualTaskLogAsync(taskId, "Warning", "视觉查重扫描已取消（已保存当前缓存进度）。");
            await TryFinalizeVisualTaskAsync(taskId, "Cancelled", "Cancelled", 0, 0, "视觉查重扫描已取消（已保存当前缓存进度）。", "视觉查重扫描已取消（已保存当前缓存进度）。");
        }
        catch (Exception error)
        {
            UpdateStatus(s => s with { State = "Failed", Phase = "idle", EstimatedRemainingSeconds = null, Error = error.Message });
            await TryAppendVisualTaskLogAsync(taskId, "Error", $"视觉查重扫描失败：{error.Message}");
            await TryFinalizeVisualTaskAsync(taskId, "Failed", "Failed", 0, 0, error.Message, error.Message);
        }
        finally
        {
            if ((newlyExtractedSinceSave > 0 || fullScanPruned) && !string.IsNullOrEmpty(binIndexPath))
            {
                Dictionary<long, DenseVideoFingerprint> finalSnapshot;
                Dictionary<long, DenseVideoFingerprint> finalCropSnapshot;
                lock (cacheLock)
                {
                    finalSnapshot = new Dictionary<long, DenseVideoFingerprint>(cache);
                    finalCropSnapshot = new Dictionary<long, DenseVideoFingerprint>(cropCache);
                    newlyExtractedSinceSave = 0;
                }
                SaveDenseIndex(cacheDir, binIndexPath, finalSnapshot);
                if (!string.IsNullOrEmpty(cropIndexPath))
                    SaveDenseIndex(cacheDir, cropIndexPath, finalCropSnapshot);
            }
        }
    }

    public async Task<MultiFileVisualVerifyResultDto> VerifyMultiFileMoviesAsync(
        MultiFileVisualVerifyCommand command,
        CancellationToken token)
    {
        long[] movieIds = (command.MovieIds ?? []).Distinct().Where(id => id > 0).Take(50).ToArray();
        if (movieIds.Length == 0)
            throw new ArgumentException("请选择至少 1 部需要视觉复核的多文件影片。");

        int maxDistance = Math.Clamp(command.MaxDistance, 2, 24);
        string? ffmpegPath = await ResolveFfmpegPathAsync(token);
        if (ffmpegPath is null)
            return new(false, 0, 0, 0, []);

        var movieLabels = await QueryMovieLabelsAsync(movieIds, token);
        string firstLabel = movieLabels.TryGetValue(movieIds[0], out string? lbl) && !string.IsNullOrWhiteSpace(lbl)
            ? lbl
            : $"影片 #{movieIds[0]}";
        string displayLabel = movieIds.Length == 1 ? firstLabel : $"{firstLabel} 等 {movieIds.Length} 部";
        long? singleMovieId = movieIds.Length == 1 ? movieIds[0] : null;
        string payloadJson = JsonSerializer.Serialize(new { MovieIds = movieIds, Label = displayLabel });
        long? verifyTaskId = await TryCreateVisualTaskCoreAsync(
            "VisualDuplicateVerify",
            $"多文件视觉复核：{displayLabel}",
            token,
            singleMovieId,
            payloadJson);

        using var linkedVerifyCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (verifyTaskId is > 0)
            activeVerifyCts[verifyTaskId.Value] = linkedVerifyCts;
        CancellationToken verifyToken = linkedVerifyCts.Token;

        string? ffprobePath = ResolveSiblingFfprobePath(ffmpegPath);
        string cacheDir = await mediaStorage.ResolveVisualFingerprintCacheDirectoryAsync(verifyToken);
        string binIndexPath = Path.Combine(cacheDir, "fingerprints-v2.bin");
        string cropIndexPath = Path.Combine(cacheDir, CropIndexFileName);
        Dictionary<long, DenseVideoFingerprint> cache = LoadDenseIndex(binIndexPath);
        Dictionary<long, DenseVideoFingerprint> cropCache = LoadDenseIndex(cropIndexPath);
        object cacheLock = new();

        try
        {
            await TryAppendVisualTaskLogAsync(verifyTaskId, "Info", $"开始多文件视觉复核：{displayLabel}（共 {movieIds.Length} 部）。");
            var filesByMovie = await QueryMultiFilesForVerificationAsync(movieIds, verifyToken);
            int newlyExtracted = 0;
            int cachedHits = 0;
            var toExtract = new List<DbMovieRow>();
            var fpByFileId = new ConcurrentDictionary<long, DenseVideoFingerprint>();
            var cropByFileId = new ConcurrentDictionary<long, DenseVideoFingerprint>();

            foreach (DbMovieRow row in filesByMovie.SelectMany(kv => kv.Value))
            {
                var fi = new FileInfo(row.FilePath);
                if (!fi.Exists) continue;
                bool hasFull = cache.TryGetValue(row.MediaFileId, out DenseVideoFingerprint? cached)
                    && cached.FileSize == fi.Length
                    && cached.LastWriteTicks == fi.LastWriteTimeUtc.Ticks
                    && cached.Tier >= 2
                    && cached.Samples.Count(s => s.Hash != 0UL) >= 2;
                bool hasCrop = cropCache.TryGetValue(row.MediaFileId, out DenseVideoFingerprint? cachedCrop)
                    && cachedCrop.FileSize == fi.Length
                    && cachedCrop.LastWriteTicks == fi.LastWriteTimeUtc.Ticks
                    && cachedCrop.Tier >= 2
                    && cachedCrop.Samples.Count(s => s.Hash != 0UL) >= 2;
                if (hasFull && hasCrop)
                {
                    cachedHits++;
                    fpByFileId[row.MediaFileId] = cached!;
                    cropByFileId[row.MediaFileId] = cachedCrop!;
                    if (row.DurationSeconds <= 0.5d && cached!.DurationSeconds > 0.5d)
                        await TryPersistProbedDurationAsync(row.MovieId, row.MediaFileId, cached!.DurationSeconds);
                }
                else
                {
                    if (hasFull) fpByFileId[row.MediaFileId] = cached!;
                    toExtract.Add(row);
                }
            }

            if (toExtract.Count > 0)
            {
                await TryAppendVisualTaskLogAsync(verifyTaskId, "Info", $"视觉复核准备就绪：缓存命中 {cachedHits} 个文件，待提取 {toExtract.Count} 个文件。");
                int conc = DefaultConcurrency();
                await Parallel.ForEachAsync(
                    toExtract,
                    new ParallelOptions { MaxDegreeOfParallelism = conc, CancellationToken = verifyToken },
                    async (row, ct) =>
                    {
                        await SqlitePriority.WaitForCpuBackgroundTurnAsync(ct);
                        var fi = new FileInfo(row.FilePath);
                        if (!fi.Exists) return;
                        (DenseVideoFingerprint? fp, DenseVideoFingerprint? cropFp) = await ExtractDenseFingerprintPairAsync(ffmpegPath, ffprobePath, row, fi, "cross", 2, ct);
                        if (fp is null) return;
                        if (row.DurationSeconds <= 0.5d && fp.DurationSeconds > 0.5d)
                            await TryPersistProbedDurationAsync(row.MovieId, row.MediaFileId, fp.DurationSeconds);
                        fpByFileId[row.MediaFileId] = fp;
                        if (cropFp is not null) cropByFileId[row.MediaFileId] = cropFp;
                        lock (cacheLock)
                        {
                            newlyExtracted++;
                            cache[row.MediaFileId] = fp;
                            if (cropFp is not null) cropCache[row.MediaFileId] = cropFp;
                        }
                    });
                if (newlyExtracted > 0)
                {
                    SaveDenseIndex(cacheDir, binIndexPath, cache);
                    SaveDenseIndex(cacheDir, cropIndexPath, cropCache);
                }
            }
            else
            {
                await TryAppendVisualTaskLogAsync(verifyTaskId, "Info", $"视觉复核全部命中缓存（{cachedHits} 个文件），直接开始画面比对。");
            }

        var movieDtos = new List<MultiFileVisualVerifyMovieDto>(movieIds.Length);
        foreach (long movieId in movieIds)
        {
            if (!filesByMovie.TryGetValue(movieId, out List<DbMovieRow>? rows) || rows.Count < 2)
                continue;

            var pairs = new List<MultiFileVisualVerifyPairDto>();
            int insufficientPairs = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                for (int j = i + 1; j < rows.Count; j++)
                {
                    DbMovieRow ra = rows[i];
                    DbMovieRow rb = rows[j];
                    if (!fpByFileId.TryGetValue(ra.MediaFileId, out DenseVideoFingerprint? fa)
                        || !fpByFileId.TryGetValue(rb.MediaFileId, out DenseVideoFingerprint? fb))
                    {
                        insufficientPairs++;
                        pairs.Add(new(ra.MediaFileId, rb.MediaFileId, ra.FileName, rb.FileName, "insufficient", 0d, 0, 0, 64d, 0d));
                        continue;
                    }

                    cropByFileId.TryGetValue(ra.MediaFileId, out DenseVideoFingerprint? cropA);
                    cropByFileId.TryGetValue(rb.MediaFileId, out DenseVideoFingerprint? cropB);
                    DenseMatchResult match = CompareDenseFingerprintsWithCrop(fa, cropA, fb, cropB, maxDistance, "cross");
                    double sim = match.Matched
                        ? Math.Round(Math.Clamp((1d - (match.AvgDistance / 64d)) * 100d, 0d, 100d), 1)
                        : 0d;
                    string pairVerdict = match.MinValidFrames < 2
                        ? "insufficient"
                        : !match.Matched
                            ? "distinct"
                            : match.MatchKind == "partial_overlap" && (match.MatchedFrames / (double)Math.Max(1, match.MinValidFrames)) < 0.45d
                                ? "partial_overlap"
                                : "duplicate";
                    if (pairVerdict == "insufficient") insufficientPairs++;
                    pairs.Add(new(
                        ra.MediaFileId,
                        rb.MediaFileId,
                        ra.FileName,
                        rb.FileName,
                        pairVerdict,
                        sim,
                        match.MatchedFrames,
                        match.MinValidFrames,
                        Math.Round(match.AvgDistance, 1),
                        match.EstimatedOffsetSeconds,
                        match.MatchedSecondA,
                        match.MatchedSecondB));
                }
            }

            if (pairs.Count == 0) continue;

            MultiFileVisualVerifyPairDto? dupPair = pairs.Where(p => p.Verdict == "duplicate").OrderByDescending(p => p.SimilarityPercent).FirstOrDefault();
            MultiFileVisualVerifyPairDto? partialPair = pairs.Where(p => p.Verdict == "partial_overlap").OrderByDescending(p => p.SimilarityPercent).FirstOrDefault();

            string verdict;
            string label;
            string summary;
            double maxSim;
            int matchedFrames;
            double estOffset;

            if (dupPair is not null)
            {
                verdict = "duplicate";
                label = "视觉确认重复";
                maxSim = dupPair.SimilarityPercent;
                matchedFrames = dupPair.MatchedFrames;
                estOffset = dupPair.OffsetSeconds;
                string offsetTip = Math.Abs(dupPair.OffsetSeconds) >= 10d
                    ? $"（时间轴偏移 {dupPair.OffsetSeconds:+0;-0;0}s）"
                    : string.Empty;
                summary = $"检测到「{dupPair.FileAName}」与「{dupPair.FileBName}」画面高度重复（重合 {dupPair.MatchedFrames} 帧，相似度 {dupPair.SimilarityPercent:F1}%）{offsetTip}。";
            }
            else if (partialPair is not null)
            {
                verdict = "partial_overlap";
                label = "疑似片段包含 / 删减版";
                maxSim = partialPair.SimilarityPercent;
                matchedFrames = partialPair.MatchedFrames;
                estOffset = partialPair.OffsetSeconds;
                summary = $"「{partialPair.FileAName}」与「{partialPair.FileBName}」存在 {partialPair.MatchedFrames} 帧连续画面重合（相似度 {partialPair.SimilarityPercent:F1}%），疑似剪辑/删减版。";
            }
            else if (insufficientPairs == pairs.Count)
            {
                verdict = "insufficient";
                label = "画面不足，无法判定";
                maxSim = 0d;
                matchedFrames = 0;
                estOffset = 0d;
                summary = "有效非纯色关键帧不足，无法可靠对比画面。";
            }
            else
            {
                verdict = "distinct";
                label = "画面独立（真分集）";
                maxSim = 0d;
                matchedFrames = 0;
                estOffset = 0d;
                summary = "各文件抽样画面互不重合，属于同一影片的独立分集或不同内容。";
            }

            movieDtos.Add(new(movieId, verdict, label, summary, maxSim, matchedFrames, estOffset, pairs));
            string itemLabel = movieLabels.TryGetValue(movieId, out string? ml) && !string.IsNullOrWhiteSpace(ml) ? ml : $"#{movieId}";
            await TryAppendVisualTaskLogAsync(verifyTaskId, "Info", $"{itemLabel}：{label}（{summary}）");
        }

        string verifySummary = $"视觉复核完成：共 {movieDtos.Count} 部（命中缓存 {cachedHits}，新提取 {newlyExtracted}）。";
        await TryAppendVisualTaskLogAsync(verifyTaskId, "Info", verifySummary);
        await TryFinalizeVisualTaskAsync(verifyTaskId, "Completed", "completed", movieDtos.Count, movieDtos.Count, verifySummary, null);
        return new(true, movieDtos.Count, newlyExtracted, cachedHits, movieDtos);
        }
        catch (OperationCanceledException)
        {
            await TryAppendVisualTaskLogAsync(verifyTaskId, "Warning", "多文件视觉复核已取消。");
            await TryFinalizeVisualTaskAsync(verifyTaskId, "Cancelled", "Cancelled", movieIds.Length, 0, "多文件视觉复核已取消。", "多文件视觉复核已取消。");
            throw;
        }
        catch (Exception error)
        {
            await TryAppendVisualTaskLogAsync(verifyTaskId, "Error", $"多文件视觉复核失败：{error.Message}");
            await TryFinalizeVisualTaskAsync(verifyTaskId, "Failed", "Failed", movieIds.Length, 0, error.Message, error.Message);
            throw;
        }
        finally
        {
            if (verifyTaskId is > 0)
                activeVerifyCts.TryRemove(verifyTaskId.Value, out _);
        }
    }

    private Task<long?> TryCreateVisualTaskAsync(string taskType, string summary, CancellationToken token) =>
        TryCreateVisualTaskCoreAsync(taskType, summary, token, null, null);

    private async Task<long?> TryCreateVisualTaskCoreAsync(
        string taskType,
        string summary,
        CancellationToken token,
        long? currentMovieId,
        string? payloadJson)
    {
        if (!File.Exists(databasePath)) return null;
        try
        {
            return await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                if (!await TableExistsAsync(connection, "Tasks", ct)) return (long?)null;
                bool hasStage = await ColumnExistsAsync(connection, "Tasks", "Stage", ct);
                bool hasSummary = await ColumnExistsAsync(connection, "Tasks", "ResultSummary", ct);
                bool hasUpdated = await ColumnExistsAsync(connection, "Tasks", "UpdatedAt", ct);
                bool hasMovieId = currentMovieId is > 0 && await ColumnExistsAsync(connection, "Tasks", "CurrentMovieId", ct);
                bool hasPayload = !string.IsNullOrWhiteSpace(payloadJson) && await ColumnExistsAsync(connection, "Tasks", "PayloadJson", ct);
                string now = DateTimeOffset.UtcNow.ToString("O");
                var cols = new List<string> { "TaskType", "Status", "Progress", "TotalItems", "CompletedItems", "CreatedAt", "StartedAt" };
                var vals = new List<string> { "$type", "'Running'", "0", "0", "0", "$at", "$at" };
                if (hasStage) { cols.Add("Stage"); vals.Add("'Running'"); }
                if (hasSummary) { cols.Add("ResultSummary"); vals.Add("$summary"); }
                if (hasUpdated) { cols.Add("UpdatedAt"); vals.Add("$at"); }
                if (hasMovieId) { cols.Add("CurrentMovieId"); vals.Add("$movieId"); }
                if (hasPayload) { cols.Add("PayloadJson"); vals.Add("$payload"); }
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.CommandText = $"INSERT INTO Tasks({string.Join(",", cols)}) VALUES({string.Join(",", vals)}); SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValueSafe("$type", taskType);
                cmd.Parameters.AddWithValueSafe("$at", now);
                if (hasSummary) cmd.Parameters.AddWithValueSafe("$summary", summary);
                if (hasMovieId) cmd.Parameters.AddWithValueSafe("$movieId", currentMovieId!.Value);
                if (hasPayload) cmd.Parameters.AddWithValueSafe("$payload", payloadJson!);
                return (long?)Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            }, token, maxAttempts: 4);
        }
        catch
        {
            return null;
        }
    }

    private async Task<Dictionary<long, string>> QueryMovieLabelsAsync(long[] movieIds, CancellationToken token)
    {
        var map = new Dictionary<long, string>(movieIds.Length);
        if (!File.Exists(databasePath) || movieIds.Length == 0) return map;
        try
        {
            await using SqliteConnection connection = await SqlitePriority.OpenReadOnlyAsync(databasePath, token);
            if (!await TableExistsAsync(connection, "Movies", token)) return map;
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT m.Id, COALESCE(NULLIF(trim(m.Code),''), NULLIF(trim(m.Title),''), NULLIF(trim(mf.FileName),''), '')
                  FROM Movies m
                  LEFT JOIN MediaFiles mf ON mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video'
                 WHERE m.Id IN (SELECT value FROM json_each($ids))
                """;
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieIds));
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token))
            {
                string label = r.IsDBNull(1) ? "" : r.GetString(1).Trim();
                if (!string.IsNullOrWhiteSpace(label))
                    map[r.GetInt64(0)] = label;
            }
        }
        catch
        {
            // Non-fatal: label query falls back to movie id.
        }
        return map;
    }

    private async Task TryPersistProbedDurationAsync(long movieId, long mediaFileId, double durationSeconds)
    {
        if (durationSeconds <= 0.5d || !File.Exists(databasePath)) return;
        long roundedSeconds = Math.Max(1L, (long)Math.Round(durationSeconds));
        try
        {
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                string at = DateTimeOffset.UtcNow.ToString("O");
                await using (SqliteCommand mfCmd = connection.CreateCommand())
                {
                    mfCmd.CommandText = "UPDATE MediaFiles SET DurationSeconds=$dur, UpdatedAt=$at WHERE Id=$fid AND COALESCE(DurationSeconds,0)<=0";
                    mfCmd.Parameters.AddWithValueSafe("$dur", roundedSeconds);
                    mfCmd.Parameters.AddWithValueSafe("$at", at);
                    mfCmd.Parameters.AddWithValueSafe("$fid", mediaFileId);
                    await mfCmd.ExecuteNonQueryAsync(ct);
                }
                HashSet<string> locks = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, null, movieId, ct);
                if (!MovieManualEditLocks.IsLocked(locks, "DurationSeconds"))
                {
                    await using SqliteCommand mCmd = connection.CreateCommand();
                    mCmd.CommandText = "UPDATE Movies SET DurationSeconds=$dur, UpdatedAt=$at WHERE Id=$mid AND COALESCE(DurationSeconds,0)<=0";
                    mCmd.Parameters.AddWithValueSafe("$dur", roundedSeconds);
                    mCmd.Parameters.AddWithValueSafe("$at", at);
                    mCmd.Parameters.AddWithValueSafe("$mid", movieId);
                    await mCmd.ExecuteNonQueryAsync(ct);
                }
            }, CancellationToken.None, maxAttempts: 3);
        }
        catch
        {
            // Non-fatal: probed duration backfill must not fail extraction.
        }
    }

    private async Task TryUpdateVisualTaskProgressAsync(long? taskId, string stage, int total, int done, string? summary)
    {
        if (taskId is not > 0 || !File.Exists(databasePath)) return;
        try
        {
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                if (!await TableExistsAsync(connection, "Tasks", ct)) return;
                bool hasStage = await ColumnExistsAsync(connection, "Tasks", "Stage", ct);
                bool hasSummary = await ColumnExistsAsync(connection, "Tasks", "ResultSummary", ct);
                bool hasUpdated = await ColumnExistsAsync(connection, "Tasks", "UpdatedAt", ct);
                double progress = total > 0 ? Math.Round(Math.Clamp(done * 100d / total, 0d, 99d), 1) : 0d;
                var sets = new List<string> { "Progress=$progress", "TotalItems=$total", "CompletedItems=$done" };
                if (hasStage) sets.Add("Stage=$stage");
                if (hasSummary && summary is not null) sets.Add("ResultSummary=$summary");
                if (hasUpdated) sets.Add("UpdatedAt=$at");
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.CommandText = $"UPDATE Tasks SET {string.Join(", ", sets)} WHERE Id=$id AND Status NOT IN ('Completed','Failed','Cancelled','NoResult','Blocked')";
                cmd.Parameters.AddWithValueSafe("$progress", progress);
                cmd.Parameters.AddWithValueSafe("$total", total);
                cmd.Parameters.AddWithValueSafe("$done", done);
                cmd.Parameters.AddWithValueSafe("$id", taskId.Value);
                if (hasStage) cmd.Parameters.AddWithValueSafe("$stage", stage);
                if (hasSummary && summary is not null) cmd.Parameters.AddWithValueSafe("$summary", summary);
                if (hasUpdated) cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }, CancellationToken.None, maxAttempts: 4);
        }
        catch
        {
            // Non-fatal: task log update must not abort background scan.
        }
    }

    private async Task<bool> TryFinalizeVisualTaskAsync(long? taskId, string status, string stage, int total, int done, string? summary, string? error)
    {
        if (taskId is not > 0 || !File.Exists(databasePath)) return false;
        try
        {
            return await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                if (!await TableExistsAsync(connection, "Tasks", ct)) return false;
                bool hasStage = await ColumnExistsAsync(connection, "Tasks", "Stage", ct);
                bool hasSummary = await ColumnExistsAsync(connection, "Tasks", "ResultSummary", ct);
                bool hasUpdated = await ColumnExistsAsync(connection, "Tasks", "UpdatedAt", ct);
                double progress = status == "Completed" ? 100d : (total > 0 ? Math.Round(Math.Clamp(done * 100d / total, 0d, 100d), 1) : 0d);
                var sets = new List<string> { "Status=$status", "Progress=$progress", "ErrorMessage=$error", "CompletedAt=$at" };
                if (total > 0) { sets.Add("TotalItems=$total"); sets.Add("CompletedItems=$done"); }
                if (hasStage) sets.Add("Stage=$stage");
                if (hasSummary) sets.Add("ResultSummary=$summary");
                if (hasUpdated) sets.Add("UpdatedAt=$at");
                await using SqliteCommand cmd = connection.CreateCommand();
                string statusGuard = string.Equals(status, "Cancelled", StringComparison.Ordinal)
                    ? " AND Status NOT IN ('Completed','Failed','Cancelled','NoResult','Blocked')"
                    : " AND Status<>'Cancelled'";
                cmd.CommandText = $"UPDATE Tasks SET {string.Join(", ", sets)} WHERE Id=$id{statusGuard}";
                cmd.Parameters.AddWithValueSafe("$status", status);
                cmd.Parameters.AddWithValueSafe("$progress", progress);
                cmd.Parameters.AddWithValueSafe("$error", (object?)error ?? DBNull.Value);
                cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
                cmd.Parameters.AddWithValueSafe("$id", taskId.Value);
                if (total > 0) { cmd.Parameters.AddWithValueSafe("$total", total); cmd.Parameters.AddWithValueSafe("$done", done); }
                if (hasStage) cmd.Parameters.AddWithValueSafe("$stage", stage);
                if (hasSummary) cmd.Parameters.AddWithValueSafe("$summary", (object?)summary ?? DBNull.Value);
                return await cmd.ExecuteNonQueryAsync(ct) > 0;
            }, CancellationToken.None, maxAttempts: 4);
        }
        catch
        {
            // Non-fatal: final status update must not fail scan completion.
            return false;
        }
    }

    private async Task TryAppendVisualTaskLogAsync(long? taskId, string level, string message)
    {
        if (taskId is not > 0 || !File.Exists(databasePath)) return;
        try
        {
            await SqliteBusyRetry.ExecuteAsync(async ct =>
            {
                await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct);
                if (!await TableExistsAsync(connection, "TaskLogs", ct)) return;
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.CommandText = "INSERT INTO TaskLogs(TaskId,Level,Message,CreatedAt) VALUES($task,$level,$message,$at)";
                cmd.Parameters.AddWithValueSafe("$task", taskId.Value);
                cmd.Parameters.AddWithValueSafe("$level", level);
                cmd.Parameters.AddWithValueSafe("$message", message);
                cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }, CancellationToken.None, maxAttempts: 4);
        }
        catch
        {
            // Non-fatal: log append must not abort scan.
        }
    }

    internal async Task<Dictionary<long, List<DbMovieRow>>> QueryMultiFilesForVerificationAsync(long[] movieIds, CancellationToken token)
    {
        var map = new Dictionary<long, List<DbMovieRow>>(movieIds.Length);
        if (!File.Exists(databasePath) || movieIds.Length == 0) return map;

        await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);
        bool hasEdition = await ColumnExistsAsync(connection, "MediaFiles", "Edition", token);
        bool hasResWidth = await ColumnExistsAsync(connection, "MediaFiles", "ResolutionWidth", token);
        bool hasResHeight = await ColumnExistsAsync(connection, "MediaFiles", "ResolutionHeight", token);
        bool hasStorageType = await ColumnExistsAsync(connection, "Libraries", "StorageType", token);
        string resCols = (hasResWidth && hasResHeight) ? "COALESCE(f.ResolutionWidth,0), COALESCE(f.ResolutionHeight,0)" : "0, 0";
        string editionCol = hasEdition ? "f.Edition" : "NULL";
        string cloudGuard = hasStorageType
            ? "AND COALESCE(l.StorageType,'local') NOT IN ('remote_cloud','cloud_mount') AND COALESCE(f.SourceType,'')<>'RemoteCloud'"
            : "AND COALESCE(f.SourceType,'')<>'RemoteCloud'";

        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT m.Id, f.Id, COALESCE(m.Code,''), COALESCE(m.Title,''),
                   COALESCE(f.FileName,''), COALESCE(f.FilePath,''), COALESCE(f.FileSize,0),
                   {resCols}, COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0),
                   COALESCE(l.Name,''), COALESCE(f.SourceType,''), {editionCol},
                   CAST(ROUND(COALESCE(s.UserRating,0)) AS INTEGER), COALESCE(s.IsFavorite,0)
              FROM Movies m
              JOIN MediaFiles f ON f.MovieId=m.Id AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
              LEFT JOIN UserMovieState s ON s.MovieId=m.Id
             WHERE m.Id IN (SELECT value FROM json_each($ids))
               AND COALESCE(f.FilePath,'')<>''
               {cloudGuard}
             ORDER BY m.Id, f.IsPrimary DESC, f.Id ASC
            """;
        cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieIds));
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            string filePath = r.GetString(5);
            if (!MediaFileExtensions.IsPlayableVideoFile(filePath)) continue;
            long movieId = r.GetInt64(0);
            if (!map.TryGetValue(movieId, out List<DbMovieRow>? list))
                map[movieId] = list = [];
            list.Add(new(
                r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), filePath,
                r.GetInt64(6), r.GetInt32(7), r.GetInt32(8),
                Convert.ToDouble(r.GetValue(9), CultureInfo.InvariantCulture),
                r.GetString(10), r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12),
                r.GetInt32(13), r.GetInt64(14) == 1, true));
        }
        return map;
    }

    private void UpdateStatus(Func<VisualDuplicateStatusDto, VisualDuplicateStatusDto> updater)
    {
        lock (stateLock)
            latestStatus = updater(latestStatus);
    }

    private static string? ResolveSiblingFfprobePath(string ffmpegPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(ffmpegPath);
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
            string candidate = Path.Combine(dir, probeName);
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<double> ProbeDurationSecondsAsync(string ffprobePath, string videoPath, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        var psi = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", videoPath })
            psi.ArgumentList.Add(arg);
        using Process? proc = Process.Start(psi);
        if (proc is null) return 0d;
        TryLowerProcessPriority(proc);
        try { proc.StandardInput.Close(); } catch { }
        try
        {
            string stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            _ = await proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            if (proc.ExitCode == 0 && double.TryParse(stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dur) && dur > 0d)
                return dur;
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
        return 0d;
    }

    private static async Task<(DenseVideoFingerprint? Full, DenseVideoFingerprint? Crop)> ExtractDenseFingerprintPairAsync(
        string ffmpegPath,
        string? ffprobePath,
        DbMovieRow row,
        FileInfo fi,
        string mode,
        byte tier,
        CancellationToken token)
    {
        double duration = row.DurationSeconds;
        if (duration <= 0.5d && ffprobePath is not null)
        {
            double probed = await ProbeDurationSecondsAsync(ffprobePath, row.FilePath, token);
            if (probed > 0.5d) duration = probed;
        }

        double[] timestamps = BuildSampleTimestamps(duration, mode);
        var fullSamples = new List<DenseFrameSample>(timestamps.Length);
        var cropSamples = new List<DenseFrameSample>(timestamps.Length);
        int nonFlatFull = 0;
        int nonFlatCrop = 0;

        foreach (double[] chunk in timestamps.Chunk(BatchFrameLimit))
        {
            token.ThrowIfCancellationRequested();
            await SqlitePriority.WaitForCpuBackgroundTurnAsync(token);
            (ulong[] Full, ulong[] Crop)? batch = await SampleBatchFramesDualPHashAsync(ffmpegPath, row.FilePath, chunk, token);
            if (batch is not null && batch.Value.Full.Length == chunk.Length && batch.Value.Crop.Length == chunk.Length)
            {
                for (int i = 0; i < chunk.Length; i++)
                {
                    ulong fh = batch.Value.Full[i];
                    ulong ch = batch.Value.Crop[i];
                    if (fh != 0UL) nonFlatFull++;
                    if (ch != 0UL) nonFlatCrop++;
                    fullSamples.Add(new((float)chunk[i], fh));
                    cropSamples.Add(new((float)chunk[i], ch));
                }
            }
            else
            {
                foreach (double sec in chunk)
                {
                    token.ThrowIfCancellationRequested();
                    (ulong fh, ulong ch) = await SampleSingleFrameDualPHashAsync(ffmpegPath, row.FilePath, sec, token);
                    if (fh != 0UL) nonFlatFull++;
                    if (ch != 0UL) nonFlatCrop++;
                    fullSamples.Add(new((float)sec, fh));
                    cropSamples.Add(new((float)sec, ch));
                }
            }
        }

        DenseVideoFingerprint? fullFp = nonFlatFull == 0
            ? null
            : new(row.MovieId, row.MediaFileId, fi.Length, fi.LastWriteTimeUtc.Ticks, duration, tier, fullSamples);
        DenseVideoFingerprint? cropFp = nonFlatCrop == 0
            ? null
            : new(row.MovieId, row.MediaFileId, fi.Length, fi.LastWriteTimeUtc.Ticks, duration, tier, cropSamples);
        return (fullFp, cropFp);
    }

    private static async Task<(ulong[] Full, ulong[] Crop)?> SampleBatchFramesDualPHashAsync(
        string ffmpegPath,
        string videoPath,
        double[] seconds,
        CancellationToken token)
    {
        if (seconds.Length == 0) return ([], []);
        if (seconds.Length == 1)
        {
            (ulong fh, ulong ch) = await SampleSingleFrameDualPHashAsync(ffmpegPath, videoPath, seconds[0], token);
            return ([fh], [ch]);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-filter_threads");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-filter_complex_threads");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-nostdin");

        string filterGraph = BuildBatchDualPHashFilter(seconds.Length);
        for (int i = 0; i < seconds.Length; i++)
        {
            startInfo.ArgumentList.Add("-threads");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-noaccurate_seek");
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(seconds[i].ToString("0.###", CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(videoPath);
        }

        startInfo.ArgumentList.Add("-filter_complex");
        startInfo.ArgumentList.Add(filterGraph);
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("[out]");
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("rawvideo");
        startInfo.ArgumentList.Add("pipe:1");

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null) return null;
            TryLowerProcessPriority(process);
            try { process.StandardInput.Close(); } catch { }

            int expectedBytes = seconds.Length * 2 * PHashByteLength;
            byte[] buffer = new byte[expectedBytes];
            int totalRead = 0;
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            Stream stdout = process.StandardOutput.BaseStream;
            while (totalRead < expectedBytes)
            {
                int read = await stdout.ReadAsync(buffer.AsMemory(totalRead, expectedBytes - totalRead), cts.Token);
                if (read <= 0) break;
                totalRead += read;
            }
            await process.WaitForExitAsync(cts.Token);
            _ = await stderrTask;
            if (process.ExitCode != 0 || totalRead != expectedBytes)
                return null;

            ulong[] fullHashes = new ulong[seconds.Length];
            ulong[] cropHashes = new ulong[seconds.Length];
            for (int i = 0; i < seconds.Length; i++)
            {
                (ulong fHash, bool fFlat) = ComputePHash64(buffer.AsSpan((i * 2) * PHashByteLength, PHashByteLength));
                (ulong cHash, bool cFlat) = ComputePHash64(buffer.AsSpan((i * 2 + 1) * PHashByteLength, PHashByteLength));
                fullHashes[i] = fFlat ? 0UL : fHash;
                cropHashes[i] = cFlat ? 0UL : cHash;
            }
            return (fullHashes, cropHashes);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (process is not null) { try { process.Kill(entireProcessTree: true); } catch { } }
            throw;
        }
        catch
        {
            if (process is not null) { try { process.Kill(entireProcessTree: true); } catch { } }
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static string BuildBatchDualPHashFilter(int sampleCount)
    {
        string cropRatioText = CenterCropRatio.ToString("0.##", CultureInfo.InvariantCulture);
        var filterSb = new StringBuilder();
        var concatInputsSb = new StringBuilder();
        for (int i = 0; i < sampleCount; i++)
        {
            if (i > 0) filterSb.Append(';');
            filterSb.Append(
                $"[{i}:v]trim=end_frame=1,format=gray,split[fs{i}][cs{i}];"
                + $"[fs{i}]scale={PHashWidth}:{PHashWidth}:flags=fast_bilinear,setsar=1,setpts=PTS-STARTPTS[fv{i}];"
                + $"[cs{i}]crop=w=max(2\\,iw*{cropRatioText}):h=max(2\\,ih*{cropRatioText}),scale={PHashWidth}:{PHashWidth}:flags=fast_bilinear,setsar=1,setpts=PTS-STARTPTS[cv{i}]");
            concatInputsSb.Append($"[fv{i}][cv{i}]");
        }
        filterSb.Append($";{concatInputsSb}concat=n={sampleCount * 2}:v=1:a=0[out]");
        return filterSb.ToString();
    }

    internal static string BuildSingleDualPHashFilter()
    {
        string cropRatioText = CenterCropRatio.ToString("0.##", CultureInfo.InvariantCulture);
        return
            $"[0:v]trim=end_frame=1,format=gray,split[fs][cs];"
            + $"[fs]scale={PHashWidth}:{PHashWidth}:flags=fast_bilinear,setsar=1,setpts=PTS-STARTPTS[fv];"
            + $"[cs]crop=w=max(2\\,iw*{cropRatioText}):h=max(2\\,ih*{cropRatioText}),scale={PHashWidth}:{PHashWidth}:flags=fast_bilinear,setsar=1,setpts=PTS-STARTPTS[cv];"
            + "[fv][cv]concat=n=2:v=1:a=0[out]";
    }

    private static async Task<(ulong Full, ulong Crop)> SampleSingleFrameDualPHashAsync(
        string ffmpegPath,
        string videoPath,
        double second,
        CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string singleFilter = BuildSingleDualPHashFilter();
        foreach (string arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-threads", "1", "-nostdin",
            "-noaccurate_seek", "-ss", second.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", videoPath,
            "-filter_complex", singleFilter,
            "-map", "[out]",
            "-an", "-sn", "-dn",
            "-f", "rawvideo", "pipe:1",
        })
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null) return (0UL, 0UL);
            TryLowerProcessPriority(process);
            try { process.StandardInput.Close(); } catch { }

            int expectedBytes = 2 * PHashByteLength;
            byte[] buffer = new byte[expectedBytes];
            int totalRead = 0;
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            Stream stdout = process.StandardOutput.BaseStream;
            while (totalRead < expectedBytes)
            {
                int read = await stdout.ReadAsync(buffer.AsMemory(totalRead, expectedBytes - totalRead), cts.Token);
                if (read <= 0) break;
                totalRead += read;
            }
            await process.WaitForExitAsync(cts.Token);
            _ = await stderrTask;
            if (process.ExitCode != 0 || totalRead != expectedBytes)
                return (0UL, 0UL);
            (ulong fHash, bool fFlat) = ComputePHash64(buffer.AsSpan(0, PHashByteLength));
            (ulong cHash, bool cFlat) = ComputePHash64(buffer.AsSpan(PHashByteLength, PHashByteLength));
            return (fFlat ? 0UL : fHash, cFlat ? 0UL : cHash);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (process is not null) { try { process.Kill(entireProcessTree: true); } catch { } }
            throw;
        }
        catch
        {
            if (process is not null) { try { process.Kill(entireProcessTree: true); } catch { } }
            return (0UL, 0UL);
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static Dictionary<long, DenseVideoFingerprint> LoadDenseIndex(string path)
    {
        var map = new Dictionary<long, DenseVideoFingerprint>();
        try
        {
            if (!File.Exists(path)) return map;
            using FileStream fs = File.OpenRead(path);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            byte[] magic = br.ReadBytes(6);
            if (magic.Length != 6 || Encoding.ASCII.GetString(magic) != "LMMVF2") return map;
            ushort version = br.ReadUInt16();
            if (version != 2) return map;
            int count = br.ReadInt32();
            if (count < 0 || count > 2_000_000) return map;
            for (int i = 0; i < count; i++)
            {
                long movieId = br.ReadInt64();
                long fileId = br.ReadInt64();
                long size = br.ReadInt64();
                long ticks = br.ReadInt64();
                double duration = br.ReadDouble();
                byte tier = br.ReadByte();
                ushort sampleCount = br.ReadUInt16();
                var samples = new DenseFrameSample[sampleCount];
                for (int s = 0; s < sampleCount; s++)
                {
                    float sec = br.ReadSingle();
                    ulong h = br.ReadUInt64();
                    samples[s] = new(sec, h);
                }
                map[fileId] = new(movieId, fileId, size, ticks, duration, tier, samples);
            }
            return map;
        }
        catch
        {
            return new Dictionary<long, DenseVideoFingerprint>();
        }
    }

    internal static void SaveDenseIndex(string cacheDir, string path, IReadOnlyDictionary<long, DenseVideoFingerprint> cache)
    {
        try
        {
            Directory.CreateDirectory(cacheDir);
            string tempPath = Path.Combine(cacheDir, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            using (FileStream fs = File.Create(tempPath))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(Encoding.ASCII.GetBytes("LMMVF2"));
                bw.Write((ushort)2);
                bw.Write(cache.Count);
                foreach (DenseVideoFingerprint fp in cache.Values)
                {
                    bw.Write(fp.MovieId);
                    bw.Write(fp.MediaFileId);
                    bw.Write(fp.FileSize);
                    bw.Write(fp.LastWriteTicks);
                    bw.Write(fp.DurationSeconds);
                    bw.Write(fp.Tier);
                    ushort sc = (ushort)Math.Min(ushort.MaxValue, fp.Samples.Count);
                    bw.Write(sc);
                    for (int s = 0; s < sc; s++)
                    {
                        bw.Write(fp.Samples[s].Second);
                        bw.Write(fp.Samples[s].Hash);
                    }
                }
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // Non-fatal: cache write failure does not abort scan.
        }
    }

    internal async Task<List<DbMovieRow>> QueryCandidatesAsync(string scope, long? libraryId, CancellationToken token)
    {
        var result = new List<DbMovieRow>();
        if (!File.Exists(databasePath)) return result;

        await using SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token);
        bool hasEdition = await ColumnExistsAsync(connection, "MediaFiles", "Edition", token);
        bool hasResWidth = await ColumnExistsAsync(connection, "MediaFiles", "ResolutionWidth", token);
        bool hasResHeight = await ColumnExistsAsync(connection, "MediaFiles", "ResolutionHeight", token);
        bool hasLibraryType = await ColumnExistsAsync(connection, "Libraries", "LibraryType", token);
        bool hasIsFolder = await ColumnExistsAsync(connection, "Libraries", "IsFolder", token);
        bool hasStorageType = await ColumnExistsAsync(connection, "Libraries", "StorageType", token);

        string resCols = (hasResWidth && hasResHeight) ? "COALESCE(f.ResolutionWidth,0), COALESCE(f.ResolutionHeight,0)" : "0, 0";
        string editionCol = hasEdition ? "f.Edition" : "NULL";
        string libTypeFilter = (hasLibraryType && hasIsFolder)
            ? "(trim(COALESCE(m.Code,''))='' OR l.LibraryType IN ('Local','Folder','FolderCollection') OR COALESCE(l.IsFolder,0)=1)"
            : hasLibraryType
                ? "(trim(COALESCE(m.Code,''))='' OR l.LibraryType IN ('Local','Folder','FolderCollection'))"
                : "trim(COALESCE(m.Code,''))=''";

        var whereParts = new List<string>
        {
            "f.MediaType='Video'",
            "COALESCE(f.ExistsState,'')<>'Missing'",
            "COALESCE(f.FilePath,'')<>''",
            "COALESCE(f.SourceType,'')<>'RemoteCloud'",
        };
        if (hasStorageType)
            whereParts.Add("COALESCE(l.StorageType,'local') NOT IN ('remote_cloud','cloud_mount')");
        if (scope == "uncoded")
            whereParts.Add(libTypeFilter);
        if (libraryId is > 0)
            whereParts.Add("f.LibraryId=$libraryId");

        bool hasImagesTable = await TableExistsAsync(connection, "Images", token);
        string hasCoverExpr = hasImagesTable
            ? "EXISTS(SELECT 1 FROM Images i WHERE i.MovieId=m.Id AND COALESCE(i.FilePath,'')<>'')"
            : "0";

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT m.Id,
                   f.Id,
                   COALESCE(m.Code,''),
                   COALESCE(m.Title,''),
                   COALESCE(f.FileName,''),
                   COALESCE(f.FilePath,''),
                   COALESCE(f.FileSize,0),
                   {resCols},
                   COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0),
                   COALESCE(l.Name,''),
                   COALESCE(f.SourceType,''),
                   {editionCol},
                   CAST(ROUND(COALESCE(s.UserRating,0)) AS INTEGER),
                   COALESCE(s.IsFavorite,0),
                   {hasCoverExpr}
              FROM Movies m
              JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
              LEFT JOIN UserMovieState s ON s.MovieId=m.Id
             WHERE {string.Join(" AND ", whereParts)}
             ORDER BY m.Id
            """;
        if (libraryId is > 0)
            command.Parameters.AddWithValueSafe("$libraryId", libraryId.Value);

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            string filePath = reader.GetString(5);
            if (!MediaFileExtensions.IsPlayableVideoFile(filePath)) continue;
            result.Add(new(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                filePath,
                reader.GetInt64(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                Convert.ToDouble(reader.GetValue(9), CultureInfo.InvariantCulture),
                reader.GetString(10),
                reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetInt32(13),
                reader.GetInt64(14) == 1,
                Convert.ToInt64(reader.GetValue(15), CultureInfo.InvariantCulture) == 1));
        }
        return result;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table, CancellationToken token)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1";
        cmd.Parameters.AddWithValueSafe("$name", table);
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection connection, string table, string column, CancellationToken token)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private async Task<string?> ResolveFfmpegPathAsync(CancellationToken token)
    {
        string? configured = null;
        try
        {
            FfmpegPluginSettingsDto dto = await ffmpegSettings.ReadAsync(token);
            configured = dto.ExecutablePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignore settings read errors and fall back to locator probes.
        }
        FfmpegLookupResult lookup = ffmpegLocator.Locate(configured);
        return lookup.Found && !string.IsNullOrWhiteSpace(lookup.Path) ? lookup.Path : null;
    }

    public async Task<ImageAssetContent?> ResolveMediaFileFrameAsync(
        long movieId,
        long mediaFileId,
        double? atSeconds,
        string? size,
        CancellationToken token)
    {
        if (movieId <= 0 || !File.Exists(databasePath)) return null;

        string? filePath = null;
        long resolvedFileId = mediaFileId;
        double durationSeconds = 0d;

        await using (SqliteConnection connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token))
        {
            bool hasStorageType = await ColumnExistsAsync(connection, "Libraries", "StorageType", token);
            string cloudGuard = hasStorageType
                ? "AND COALESCE(l.StorageType,'local') NOT IN ('remote_cloud','cloud_mount') AND COALESCE(f.SourceType,'')<>'RemoteCloud'"
                : "AND COALESCE(f.SourceType,'')<>'RemoteCloud'";
            await using SqliteCommand cmd = connection.CreateCommand();
            if (mediaFileId > 0)
            {
                cmd.CommandText = $"""
                    SELECT f.Id, COALESCE(f.FilePath,''), COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0)
                      FROM MediaFiles f
                      JOIN Movies m ON m.Id = f.MovieId
                      LEFT JOIN Libraries l ON l.Id = f.LibraryId
                     WHERE f.Id = $fid AND f.MovieId = $mid AND COALESCE(f.ExistsState,'') <> 'Missing'
                       {cloudGuard}
                     LIMIT 1
                    """;
                cmd.Parameters.AddWithValueSafe("$fid", mediaFileId);
                cmd.Parameters.AddWithValueSafe("$mid", movieId);
            }
            else
            {
                cmd.CommandText = $"""
                    SELECT f.Id, COALESCE(f.FilePath,''), COALESCE(NULLIF(f.DurationSeconds,0), m.DurationSeconds, 0)
                      FROM MediaFiles f
                      JOIN Movies m ON m.Id = f.MovieId
                      LEFT JOIN Libraries l ON l.Id = f.LibraryId
                     WHERE f.MovieId = $mid AND f.MediaType = 'Video' AND COALESCE(f.ExistsState,'') <> 'Missing'
                       {cloudGuard}
                     ORDER BY f.IsPrimary DESC, f.Id ASC
                     LIMIT 1
                    """;
                cmd.Parameters.AddWithValueSafe("$mid", movieId);
            }
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token))
            {
                resolvedFileId = r.GetInt64(0);
                filePath = r.GetString(1);
                durationSeconds = Convert.ToDouble(r.GetValue(2), CultureInfo.InvariantCulture);
            }
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !MediaFileExtensions.IsPlayableVideoFile(filePath))
            return null;

        var fi = new FileInfo(filePath);
        double sec = atSeconds.HasValue && atSeconds.Value >= 0d
            ? Math.Round(atSeconds.Value, 1)
            : durationSeconds > 2d
                ? Math.Round(durationSeconds * 0.25d, 1)
                : Math.Round(Math.Max(0.5d, durationSeconds * 0.5d), 1);
        if (durationSeconds > 2d && sec >= durationSeconds - 1d)
            sec = Math.Round(Math.Max(0.5d, durationSeconds - 1.5d), 1);

        bool large = string.Equals(size, "lg", StringComparison.OrdinalIgnoreCase);
        int width = large ? 640 : 320;
        string sizeTag = large ? "lg" : "sm";
        string cacheRoot = await mediaStorage.ResolveVisualFingerprintCacheDirectoryAsync(token);
        string frameDir = Path.Combine(cacheRoot, "frames");
        string fileName = $"v2-{movieId}-{resolvedFileId}-{(long)Math.Round(sec * 10d)}-{sizeTag}-{fi.Length:x}-{fi.LastWriteTimeUtc.Ticks:x}.jpg";
        string framePath = Path.Combine(frameDir, fileName);

        if (File.Exists(framePath) && new FileInfo(framePath).Length > 0)
            return new ImageAssetContent(framePath, "image/jpeg");

        string? ffmpegPath = await ResolveFfmpegPathAsync(token);
        if (ffmpegPath is null) return null;

        await FrameExtractGate.WaitAsync(token);
        try
        {
            if (File.Exists(framePath) && new FileInfo(framePath).Length > 0)
                return new ImageAssetContent(framePath, "image/jpeg");

            Directory.CreateDirectory(frameDir);
            string tempPath = Path.Combine(frameDir, $"tmp.{Guid.NewGuid():N}.jpg");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string arg in new[]
            {
                "-hide_banner", "-loglevel", "error", "-threads", "1", "-nostdin",
                "-ss", sec.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", filePath,
                "-frames:v", "1",
                "-vf", $"scale={width}:-2:flags=fast_bilinear",
                "-q:v", "4",
                "-y", tempPath,
            })
            {
                startInfo.ArgumentList.Add(arg);
            }

            using Process? process = Process.Start(startInfo);
            if (process is null) return null;
            try { process.StandardInput.Close(); } catch { }
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token);
                _ = await stderrTask;
                if (process.ExitCode == 0 && File.Exists(tempPath) && new FileInfo(tempPath).Length > 0)
                {
                    File.Move(tempPath, framePath, overwrite: true);
                    return new ImageAssetContent(framePath, "image/jpeg");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            catch
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
            return null;
        }
        finally
        {
            FrameExtractGate.Release();
        }
    }

    private static string FingerprintKey(long movieId, long mediaFileId, long fileSize, long lastWriteTicks) =>
        $"{movieId}:{mediaFileId}:{fileSize:x}:{lastWriteTicks:x}";

    private static Dictionary<string, VideoVisualFingerprint> LoadIndex(string indexPath)
    {
        try
        {
            if (!File.Exists(indexPath)) return new(StringComparer.Ordinal);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, VideoVisualFingerprint>>(File.ReadAllText(indexPath));
            return parsed is null
                ? new(StringComparer.Ordinal)
                : new(parsed, StringComparer.Ordinal);
        }
        catch
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static void SaveIndex(string cacheDir, string indexPath, Dictionary<string, VideoVisualFingerprint> cache)
    {
        try
        {
            Directory.CreateDirectory(cacheDir);
            string tempPath = Path.Combine(cacheDir, $"index.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, JsonSerializer.Serialize(cache));
            File.Move(tempPath, indexPath, overwrite: true);
        }
        catch
        {
            // Non-fatal: cache write failure does not fail the scan result.
        }
    }

    internal sealed record DbMovieRow(
        long MovieId,
        long MediaFileId,
        string Code,
        string Title,
        string FileName,
        string FilePath,
        long FileSize,
        int ResolutionWidth,
        int ResolutionHeight,
        double DurationSeconds,
        string LibraryName,
        string SourceType,
        string? Edition,
        int Rating,
        bool Favorite,
        bool HasCover = true);
}
