using System.Text.Json;

namespace LocalMediaManager.Bridge;

public sealed record AiUsageBucketDto(
    long Calls,
    long SuccessCalls,
    long FailedCalls,
    long CacheHits,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    long ReasoningTokens,
    long TotalElapsedMs);

public sealed record AiFeatureUsageItemDto(
    string Feature,
    string Label,
    long Calls,
    long CacheHits,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    long TotalElapsedMs);

public sealed record AiUsageStatsSnapshotDto(
    string TodayDate,
    AiUsageBucketDto Today,
    AiUsageBucketDto Total,
    IReadOnlyList<AiFeatureUsageItemDto> ByFeature,
    string? UpdatedAt);

public sealed class AiUsageStatsService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private readonly string statsPath;
    private readonly object syncLock = new();
    private StoredUsageState state;

    public AiUsageStatsService(string dataRoot)
    {
        statsPath = Path.Combine(dataRoot, "AI", "usage-stats.json");
        state = LoadFromDisk();
    }

    public static string LabelForFeature(string? feature) => (feature ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "web_enrich" => "联网补全",
        "web_enrich_deep" => "深度补全",
        "movie_enrich" => "详情补全",
        "movie_translate" => "标题简介翻译",
        "movie_translate_batch" => "批量翻译",
        "actor_translate_batch" => "演员翻译",
        "rename_shorten" => "重命名缩短",
        "vision_lookup" => "视觉识图",
        "actor_profile" => "演员资料",
        "actor_duplicates" => "演员去重",
        "actor_rec_filter" => "推荐去噪",
        "natural_search" => "自然语言搜索",
        "number_guess" => "猜番号",
        "candidate_pick" => "候选消歧",
        "test_connection" => "连接测试",
        _ => "其他",
    };

    public void RecordCall(
        string feature,
        string? model,
        string? reasoningEffort,
        bool success,
        long elapsedMs,
        AiTokenUsage? usage)
    {
        _ = model;
        _ = reasoningEffort;
        string cleanFeature = NormalizeFeature(feature);
        long safeElapsed = Math.Max(0, elapsedMs);
        int inTok = Math.Max(0, usage?.InputTokens ?? 0);
        int outTok = Math.Max(0, usage?.OutputTokens ?? 0);
        int totalTok = Math.Max(0, usage?.TotalTokens ?? (inTok + outTok));
        int reasonTok = Math.Max(0, usage?.ReasoningTokens ?? 0);

        lock (syncLock)
        {
            RollTodayIfNeeded();
            AddCall(state.Today, success, safeElapsed, inTok, outTok, totalTok, reasonTok);
            AddCall(state.Total, success, safeElapsed, inTok, outTok, totalTok, reasonTok);

            if (!state.ByFeature.TryGetValue(cleanFeature, out StoredFeatureStats? feat))
            {
                feat = new StoredFeatureStats();
                state.ByFeature[cleanFeature] = feat;
            }
            feat.Calls++;
            feat.InputTokens += inTok;
            feat.OutputTokens += outTok;
            feat.TotalTokens += totalTok;
            feat.TotalElapsedMs += safeElapsed;

            state.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
            SaveToDisk();
        }
    }

    public void RecordCacheHit(string feature)
    {
        string cleanFeature = NormalizeFeature(feature);
        lock (syncLock)
        {
            RollTodayIfNeeded();
            state.Today.CacheHits++;
            state.Total.CacheHits++;

            if (!state.ByFeature.TryGetValue(cleanFeature, out StoredFeatureStats? feat))
            {
                feat = new StoredFeatureStats();
                state.ByFeature[cleanFeature] = feat;
            }
            feat.CacheHits++;

            state.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
            SaveToDisk();
        }
    }

    public AiUsageStatsSnapshotDto GetSnapshot()
    {
        lock (syncLock)
        {
            RollTodayIfNeeded();
            AiUsageBucketDto todayDto = ToDto(state.Today);
            AiUsageBucketDto totalDto = ToDto(state.Total);
            AiFeatureUsageItemDto[] features = state.ByFeature
                .Select(kvp => new AiFeatureUsageItemDto(
                    kvp.Key,
                    LabelForFeature(kvp.Key),
                    kvp.Value.Calls,
                    kvp.Value.CacheHits,
                    kvp.Value.InputTokens,
                    kvp.Value.OutputTokens,
                    kvp.Value.TotalTokens,
                    kvp.Value.TotalElapsedMs))
                .OrderByDescending(f => f.TotalTokens)
                .ThenByDescending(f => f.Calls)
                .ThenByDescending(f => f.CacheHits)
                .ToArray();
            return new(state.TodayDate, todayDto, totalDto, features, state.UpdatedAt);
        }
    }

    public void Reset()
    {
        lock (syncLock)
        {
            state = new StoredUsageState { TodayDate = CurrentLocalDate(), UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
            SaveToDisk();
        }
    }

    private void RollTodayIfNeeded()
    {
        string today = CurrentLocalDate();
        if (!string.Equals(state.TodayDate, today, StringComparison.Ordinal))
        {
            state.TodayDate = today;
            state.Today = new StoredBucket();
        }
    }

    private static string CurrentLocalDate() => DateTime.Now.ToString("yyyy-MM-dd");

    private static string NormalizeFeature(string? feature) =>
        string.IsNullOrWhiteSpace(feature) ? "general" : feature.Trim().ToLowerInvariant();

    private static void AddCall(
        StoredBucket bucket,
        bool success,
        long elapsedMs,
        int inTok,
        int outTok,
        int totalTok,
        int reasonTok)
    {
        bucket.Calls++;
        if (success) bucket.SuccessCalls++;
        else bucket.FailedCalls++;
        bucket.InputTokens += inTok;
        bucket.OutputTokens += outTok;
        bucket.TotalTokens += totalTok;
        bucket.ReasoningTokens += reasonTok;
        bucket.TotalElapsedMs += elapsedMs;
    }

    private static AiUsageBucketDto ToDto(StoredBucket b) => new(
        b.Calls,
        b.SuccessCalls,
        b.FailedCalls,
        b.CacheHits,
        b.InputTokens,
        b.OutputTokens,
        b.TotalTokens,
        b.ReasoningTokens,
        b.TotalElapsedMs);

    private StoredUsageState LoadFromDisk()
    {
        try
        {
            if (File.Exists(statsPath))
            {
                string json = File.ReadAllText(statsPath);
                StoredUsageState? parsed = JsonSerializer.Deserialize<StoredUsageState>(json, JsonOptions);
                if (parsed is not null)
                {
                    parsed.Today ??= new StoredBucket();
                    parsed.Total ??= new StoredBucket();
                    parsed.ByFeature ??= new Dictionary<string, StoredFeatureStats>(StringComparer.OrdinalIgnoreCase);
                    if (string.IsNullOrWhiteSpace(parsed.TodayDate))
                        parsed.TodayDate = CurrentLocalDate();
                    return parsed;
                }
            }
        }
        catch
        {
            // Corrupted/partial file gracefully falls back to clean stats.
        }
        return new StoredUsageState { TodayDate = CurrentLocalDate() };
    }

    private void SaveToDisk()
    {
        string? dir = Path.GetDirectoryName(statsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string temp = statsPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(temp, json);
            File.Move(temp, statsPath, true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed class StoredUsageState
    {
        public string TodayDate { get; set; } = CurrentLocalDate();
        public StoredBucket Today { get; set; } = new();
        public StoredBucket Total { get; set; } = new();
        public Dictionary<string, StoredFeatureStats> ByFeature { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? UpdatedAt { get; set; }
    }

    private sealed class StoredBucket
    {
        public long Calls { get; set; }
        public long SuccessCalls { get; set; }
        public long FailedCalls { get; set; }
        public long CacheHits { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long TotalTokens { get; set; }
        public long ReasoningTokens { get; set; }
        public long TotalElapsedMs { get; set; }
    }

    private sealed class StoredFeatureStats
    {
        public long Calls { get; set; }
        public long CacheHits { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long TotalTokens { get; set; }
        public long TotalElapsedMs { get; set; }
    }
}
