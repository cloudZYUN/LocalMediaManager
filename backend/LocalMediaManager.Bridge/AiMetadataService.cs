using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace LocalMediaManager.Bridge;

public sealed record AiProviderStatusDto(
    bool Enabled,
    bool Configured,
    string BaseUrl,
    string Model,
    string ProtocolMode,
    bool EnableWebSearch,
    bool AllowVisionLookup,
    bool PreferForWebEnrich,
    bool PreferForRenameShortening,
    bool PreferForNumberGuess,
    bool PreferForActorProfile,
    bool PreferForCandidateMatch,
    string ReasoningEffort = "auto");

public sealed record AiEnrichFieldDto(
    string Key,
    string Label,
    string CurrentValue,
    string SuggestedValue,
    bool IsMissing,
    bool DefaultSelected);

public sealed record AiActorSuggestionDto(
    IReadOnlyList<string> CurrentActors,
    IReadOnlyList<string> SuggestedActors,
    IReadOnlyList<string> MissingActors,
    bool DefaultSelectMissingActors);

public sealed record AiTagSuggestionDto(
    long Id,
    string Name,
    string CategoryName,
    bool AlreadyAssigned);

public sealed record AiRenameSuggestionDto(
    long? MediaFileId,
    string CurrentFileName,
    string SuggestedFileName,
    bool IsReadOnly,
    bool DefaultSelected = false);

public sealed record AiImageCandidateDto(
    string Type,
    string Label,
    string Url,
    string? PreviewUrl,
    string SourceUrl,
    bool IsMissing,
    bool IsLocked,
    bool DefaultSelected);

public sealed record AiImageApplyItem(string Type, string Url, string? SourceUrl = null);

public sealed record AiMovieEnrichPreviewDto(
    long MovieId,
    string Code,
    string Title,
    string Model,
    bool FromCache,
    double Confidence,
    string Notes,
    IReadOnlyList<AiEnrichFieldDto> Fields,
    AiActorSuggestionDto Actors,
    IReadOnlyList<AiTagSuggestionDto> Tags,
    AiRenameSuggestionDto? Rename,
    IReadOnlyList<AiSourceCitation> Sources,
    long ElapsedMs,
    IReadOnlyList<AiImageCandidateDto>? Images = null);

public sealed record AiMovieEnrichApplyCommand(
    IReadOnlyList<string>? SelectedFields,
    IReadOnlyDictionary<string, string>? Values,
    IReadOnlyList<string>? Actors,
    IReadOnlyList<long>? AddTagIds,
    bool ApplyRename = false,
    string? TargetFileName = null,
    IReadOnlyList<AiImageApplyItem>? DownloadImages = null);

public sealed record AiMovieEnrichApplyResultDto(
    bool Changed,
    IReadOnlyList<string> AppliedFields,
    int AddedTags,
    long? RenameTaskId,
    string Message,
    int DownloadedImages = 0,
    int FailedImages = 0);

public sealed record AiVisionLookupCommand(IReadOnlyList<long>? ImageIds);

public sealed record AiVisionCodeCandidateDto(
    string Code,
    string? Title,
    IReadOnlyList<string> Actors,
    double Confidence,
    string Evidence,
    string? SourceUrl);

public sealed record AiVisionLookupResultDto(
    long MovieId,
    string Model,
    IReadOnlyList<AiVisionCodeCandidateDto> Candidates,
    string? Notes,
    IReadOnlyList<AiSourceCitation> Sources,
    long ElapsedMs);

public sealed record AiActorDuplicateItemDto(
    long ActorId,
    string Name,
    string? Alias,
    long MovieCount,
    string? BirthDate = null);

public sealed record AiActorDuplicateGroupSuggestionDto(
    long RecommendedPrimaryId,
    string TargetName,
    double Confidence,
    string Reason,
    IReadOnlyList<AiActorDuplicateItemDto> Actors);

public sealed record AiActorDuplicateSuggestionResultDto(
    string Model,
    int InspectedActors,
    IReadOnlyList<AiActorDuplicateGroupSuggestionDto> Groups,
    long ElapsedMs,
    int TotalActors = 0,
    int Offset = 0,
    int NextOffset = 0,
    bool HasMore = false);

public sealed record AiActorRecommendationItemInput(
    string Key,
    string Name,
    string Source,
    int MovieCount,
    IReadOnlyList<string> SampleTitles,
    long? ExistingActorId = null);

public sealed record AiActorRecommendationFilterCommand(
    IReadOnlyList<AiActorRecommendationItemInput> Items);

public sealed record AiActorRecommendationDecisionDto(
    string Key,
    bool Keep,
    string? SuggestedName,
    IReadOnlyList<string> SuggestedAliases,
    double Confidence,
    string Reason);

public sealed record AiActorRecommendationFilterResultDto(
    string Model,
    int TotalCount,
    int KeptCount,
    int ExcludedCount,
    IReadOnlyList<AiActorRecommendationDecisionDto> Decisions,
    long ElapsedMs);

public sealed record AiWebEnrichHit(
    Crawl4AiExtractedMovie Data,
    string SourceUrl,
    string Model,
    double Confidence,
    IReadOnlyDictionary<string, string>? ImageReferers = null);

public sealed record AiWebEnrichAttemptResult(
    AiWebEnrichHit? Hit,
    string? FailureReason = null);

public sealed record AiNumberGuessResult(
    string? Code,
    string? CleanTitle,
    double Confidence,
    string? Reason);

public sealed record AiShortenStemResult(string Stem, bool FromCache);
public sealed record AiCandidatePickResult(int Index, string Reason);
public sealed record AiNaturalSearchCommand(string Query);
public sealed record AiNaturalSearchChipDto(string Label, string Token);
public sealed record AiNaturalSearchParseResultDto(
    string OriginalQuery,
    string StructuredQuery,
    string? Sort,
    string Explanation,
    IReadOnlyList<AiNaturalSearchChipDto> Chips,
    bool UsedAi,
    bool FromCache,
    string? Model,
    long ElapsedMs);

public sealed record AiMovieTranslateCommand(bool TranslateTitle = true, bool TranslateDescription = true);

public sealed record AiMovieTranslateResultDto(
    long MovieId,
    bool Changed,
    bool TitleTranslated,
    bool DescriptionTranslated,
    string? Title,
    string? OriginalTitle,
    string? Description,
    string Model,
    long ElapsedMs,
    string Message);

public sealed record AiUntranslatedMovieCandidateDto(
    long MovieId,
    string Code,
    string Title,
    string DescriptionPreview,
    bool TitleNeedsTranslation,
    bool DescriptionNeedsTranslation,
    long? LibraryId,
    string? LibraryName);

public sealed record AiUntranslatedMoviesPageDto(
    IReadOnlyList<AiUntranslatedMovieCandidateDto> Items,
    int Total);

public sealed record AiBatchTranslateCommand(
    IReadOnlyList<long> MovieIds,
    bool TranslateTitle = true,
    bool TranslateDescription = true);

public sealed record AiBatchTranslateItemResultDto(
    long MovieId,
    string Code,
    bool Changed,
    bool TitleTranslated,
    bool DescriptionTranslated,
    string? NewTitle,
    string Message);

public sealed record AiBatchTranslateResultDto(
    string Model,
    int RequestedCount,
    int TranslatedCount,
    int SkippedCount,
    long ElapsedMs,
    IReadOnlyList<AiBatchTranslateItemResultDto> Results);

public sealed record AiUntranslatedActorCandidateDto(
    long ActorId,
    string Name,
    string? Alias,
    string DescriptionPreview,
    string? BirthPlace,
    bool NameNeedsTranslation,
    bool DescriptionNeedsTranslation,
    bool BirthPlaceNeedsTranslation,
    long MovieCount);

public sealed record AiUntranslatedActorsPageDto(
    IReadOnlyList<AiUntranslatedActorCandidateDto> Items,
    int Total);

public sealed record AiActorBatchTranslateCommand(
    IReadOnlyList<long> ActorIds,
    bool TranslateName = false,
    bool TranslateDescription = true);

public sealed record AiActorBatchTranslateItemResultDto(
    long ActorId,
    string OriginalName,
    bool Changed,
    bool NameTranslated,
    bool DescriptionTranslated,
    bool BirthPlaceTranslated,
    string? NewName,
    string Message);

public sealed record AiActorBatchTranslateResultDto(
    string Model,
    int RequestedCount,
    int TranslatedCount,
    int SkippedCount,
    long ElapsedMs,
    IReadOnlyList<AiActorBatchTranslateItemResultDto> Results);

public sealed class AiMetadataService(
    string databasePath,
    MetadataProviderSettingsService settingsService,
    AiProviderClient client,
    AiResultCache cache,
    MovieMetadataEditorService? metadataEditor = null,
    FileOrganizerService? organizer = null,
    FreeWebEnrichClient? freeWebClient = null,
    ImageDownloadService? imageDownload = null,
    MediaStoragePathResolver? pathResolver = null,
    CandidateCoverPreviewStore? coverPreviews = null,
    AiUsageStatsService? usageStats = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] RatingAndSystemTagNames = ["五星", "四星", "三星", "二星", "一星", "已收藏", "我的收藏", "新加入"];

    public static bool IsConfigured(AiProviderSettingsDto cfg) =>
        cfg.Enabled
        && !string.IsNullOrWhiteSpace(cfg.BaseUrl)
        && !string.IsNullOrWhiteSpace(cfg.ApiKey)
        && !string.IsNullOrWhiteSpace(cfg.Model);

    public async Task<AiProviderStatusDto> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
            await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
        return new(
            cfg.Enabled,
            IsConfigured(cfg),
            cfg.BaseUrl,
            cfg.Model,
            cfg.ProtocolMode,
            cfg.EnableWebSearch,
            cfg.AllowVisionLookup,
            cfg.PreferForWebEnrich,
            cfg.PreferForRenameShortening,
            cfg.PreferForNumberGuess,
            cfg.PreferForActorProfile,
            cfg.PreferForCandidateMatch,
            cfg.ReasoningEffort);
    }

    public async Task<ProviderConnectionResult> TestConnectionAsync(
        AiProviderSettingsDto input,
        ProviderNetworkSettingsDto? network = null,
        CancellationToken cancellationToken = default)
    {
        AiProviderSettingsDto effective = await ResolveInputSettingsAsync(input).ConfigureAwait(false);
        ProviderNetworkSettingsDto effectiveNetwork = network ?? await settingsService.ReadNetworkAsync().ConfigureAwait(false);
        return await client.TestConnectionAsync(effective, effectiveNetwork, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AiModelListResult> ListModelsAsync(
        AiProviderSettingsDto input,
        ProviderNetworkSettingsDto? network = null,
        CancellationToken cancellationToken = default)
    {
        AiProviderSettingsDto effective = await ResolveInputSettingsAsync(input).ConfigureAwait(false);
        ProviderNetworkSettingsDto effectiveNetwork = network ?? await settingsService.ReadNetworkAsync().ConfigureAwait(false);
        return await client.ListModelsAsync(effective, effectiveNetwork, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AiProviderSettingsDto> ResolveInputSettingsAsync(AiProviderSettingsDto input)
    {
        AiProviderSettingsDto normalized = MetadataProviderSettingsService.NormalizeAiProvider(input);
        if (!normalized.ApiKeyUpdateRequested && string.IsNullOrWhiteSpace(normalized.ApiKey))
        {
            AiProviderSettingsDto saved = await settingsService.ReadAiProviderAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(saved.ApiKey))
                normalized = normalized with { ApiKey = saved.ApiKey };
        }
        return normalized;
    }

    private async Task<(AiProviderSettingsDto Settings, ProviderNetworkSettingsDto Network)> ReadRequiredSettingsAsync()
    {
        AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
            await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
        if (!cfg.Enabled)
            throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」开启 AI Provider。");
        if (string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.ApiKey) || string.IsNullOrWhiteSpace(cfg.Model))
            throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」完整配置 Base URL、API Key 与模型名称。");
        ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
        return (cfg, network);
    }

    public async Task<AiMovieEnrichPreviewDto> PreviewMovieEnrichAsync(
        long movieId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));
        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);

        MovieSnapshot snapshot = await LoadMovieSnapshotAsync(movieId, cancellationToken).ConfigureAwait(false);
        List<(long Id, string Name, string CategoryName)> availableTags = await LoadCustomTagsAsync(cancellationToken).ConfigureAwait(false);
        int maxTitleWidth = await ReadMaxTitleWidthAsync(cancellationToken).ConfigureAwait(false);

        string tagInventoryKey = string.Join("|", availableTags.Select(t => $"{t.Id}:{t.Name}"));
        string cacheKey = $"movie-enrich:v3:{movieId}:{snapshot.Code}:{snapshot.PrimaryFileName}:{cfg.Model}:{cfg.ProtocolMode}:{cfg.EnableWebSearch}:{maxTitleWidth}:{AiResultCache.Hash(tagInventoryKey)}";
        string normalizedCode = JavBusCode.Normalize(snapshot.Code);
        if (string.IsNullOrWhiteSpace(normalizedCode) && !string.IsNullOrWhiteSpace(snapshot.Code))
            normalizedCode = snapshot.Code.Trim().ToUpperInvariant();
        string? sharedKey = string.IsNullOrWhiteSpace(normalizedCode)
            ? null
            : SharedEnrichCacheKey(normalizedCode, cfg);

        CachedMovieEnrichPayload? payload = null;
        bool fromCache = false;
        long elapsedMs = 0;
        if (!forceRefresh)
        {
            payload = await cache.ReadAsync<CachedMovieEnrichPayload>(cacheKey, cancellationToken).ConfigureAwait(false);
            if (payload is not null)
            {
                fromCache = true;
                usageStats?.RecordCacheHit("movie_enrich");
            }
            else if (sharedKey is not null)
            {
                CachedSharedEnrichFact? sharedFact = await cache.ReadAsync<CachedSharedEnrichFact>(sharedKey, cancellationToken).ConfigureAwait(false);
                if (sharedFact is not null)
                {
                    usageStats?.RecordCacheHit("movie_enrich");
                    var availableSet = new HashSet<string>(availableTags.Select(t => t.Name.Trim()), StringComparer.OrdinalIgnoreCase);
                    string[] matchedFromGenres = (sharedFact.Genres ?? [])
                        .Where(g => availableSet.Contains(g.Trim()))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    payload = new(
                        sharedFact.Code,
                        sharedFact.Title,
                        sharedFact.OriginalTitle,
                        sharedFact.ReleaseDate,
                        sharedFact.Studio,
                        sharedFact.Director,
                        sharedFact.Series,
                        sharedFact.Description,
                        sharedFact.Actors ?? [],
                        matchedFromGenres,
                        SuggestedShortStem: null,
                        sharedFact.Confidence,
                        string.IsNullOrWhiteSpace(sharedFact.Notes) ? "复用批量 AI 补全结果（0 额外 Token）" : sharedFact.Notes,
                        sharedFact.Sources ?? [],
                        sharedFact.DiscoveredImages);
                    fromCache = true;
                }
            }
        }

        if (payload is null)
        {
            FreeEvidenceGatherResult freeEvidence = freeWebClient is not null && !string.IsNullOrWhiteSpace(normalizedCode)
                ? await GatherFreeWebEvidenceAsync(normalizedCode, network, cancellationToken).ConfigureAwait(false)
                : new(null, null, []);

            string tagListPrompt = availableTags.Count > 0
                ? string.Join(", ", availableTags.Select(t => $"{t.CategoryName}/{t.Name}"))
                : "(无自定义标签)";
            string systemPrompt = """
                You are an expert Japanese/Asian & international movie metadata cataloger.
                Search public information when web search is enabled, check Japanese, Simplified Chinese, and Traditional Chinese metadata databases, accessible public mirror sites, wikis, AND community/forum performer-identification threads (especially for amateur/FC2 works).
                Translate titles/summaries into natural Simplified Chinese while keeping originalTitle accurate, and map tags ONLY to the exact provided library tag names.
                Code variants rule:
                - For FC2 works (e.g. FC2-PPV-1050737), also search variants such as FC2-1050737, "FC2PPV 1050737", and the bare ID together with FC2 context, because community/forum posts frequently omit "-PPV-".
                Strict anti-fabrication rules:
                - Never fabricate descriptions, actors, dates, or credits from the filename alone.
                - NEVER put disclaimers like "未能核实", "无法确认", "仅依据文件名推断" into "title" or "description" — leave any unverified field as "" and explain uncertainty ONLY inside "notes".
                - Never use generic platform/code prefixes like "FC2" or "FC2-PPV" as "studio" or "series" (for FC2, "studio" must be the actual seller/creator name, otherwise "").
                - If an actor name or detail comes only from a single community/forum thread, cite that thread URL in "sources", note it concisely inside "notes", and reflect the certainty in "confidence".
                Return ONLY a single valid JSON object with these exact keys:
                {
                  "code": "string (standardized code/ID if known or inferred from filename, otherwise empty string)",
                  "title": "string (concise natural Simplified Chinese title)",
                  "originalTitle": "string (original title if found)",
                  "releaseDate": "string (YYYY-MM-DD or empty)",
                  "studio": "string",
                  "director": "string",
                  "series": "string",
                  "description": "string (natural Simplified Chinese summary, <= 400 chars)",
                  "actors": ["string"],
                  "suggestedTags": ["exact tag name from provided list"],
                  "confidence": 0.0,
                  "notes": "string (short Chinese explanation of match certainty or uncertainty)",
                  "sources": [{ "title": "string", "url": "https://..." }]
                }
                """;
            string evidenceSection = string.IsNullOrWhiteSpace(freeEvidence.WebEvidence)
                ? string.Empty
                : $"\n\nPublic search snippets & page hints gathered locally (verify facts and use valid URLs):\n{freeEvidence.WebEvidence}";
            string userPrompt = $$"""
                Movie info in local library:
                - Current code: {{snapshot.Code}}
                - Current title: {{snapshot.Title}}
                - Primary filename: {{snapshot.PrimaryFileName}}
                - Folder hint: {{snapshot.FolderName}}
                - Duration seconds: {{snapshot.DurationSeconds}}
                - Existing actors: {{string.Join(", ", snapshot.Actors)}}

                Allowed existing library tags (MUST choose suggestedTags strictly from the tag name after '/'):
                {{tagListPrompt}}{{evidenceSection}}
                """;

            AiCallResult call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                userPrompt,
                images: null,
                allowWebSearch: cfg.EnableWebSearch,
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Medium,
                feature: "movie_enrich").ConfigureAwait(false);

            elapsedMs = call.ElapsedMs;
            if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
                throw new InvalidOperationException(call.ErrorMessage ?? "AI 补全请求失败。");

            CachedMovieEnrichPayload parsedPayload = ParseMovieEnrichPayload(call.JsonText, call.Citations);

            List<string> missingAfterRound1 = MissingMovieCoreFields(parsedPayload, snapshot);
            if (missingAfterRound1.Count > 0 && ShouldRunRound2MovieEnrich(parsedPayload, freeEvidence))
            {
                string round2Prompt = $$"""
                    First-pass search for movie code "{{(string.IsNullOrWhiteSpace(normalizedCode) ? snapshot.Code : normalizedCode)}}" still left these core fields empty: {{string.Join(", ", missingAfterRound1)}}.
                    Known clues so far:
                    - Title: {{parsedPayload.Title}}
                    - Original title: {{parsedPayload.OriginalTitle}}
                    - Studio/Seller: {{parsedPayload.Studio}}
                    - Filename: {{snapshot.PrimaryFileName}}
                    Do a deeper targeted search focusing ONLY on the missing fields (check Japanese databases, mirror pages, and community/forum performer threads using code variants and original title).
                    Return ONLY the same JSON schema with any newly verified values (leave unverified fields empty).
                    """;
                AiCallResult round2Call = await client.CompleteJsonAsync(
                    cfg,
                    network,
                    systemPrompt,
                    round2Prompt,
                    images: null,
                    allowWebSearch: cfg.EnableWebSearch,
                    cancellationToken: cancellationToken,
                    taskTier: AiReasoningTaskTier.High,
                    feature: "web_enrich_deep").ConfigureAwait(false);
                elapsedMs += round2Call.ElapsedMs;
                if (round2Call.Success && !string.IsNullOrWhiteSpace(round2Call.JsonText))
                {
                    CachedMovieEnrichPayload round2Parsed = ParseMovieEnrichPayload(round2Call.JsonText, round2Call.Citations);
                    parsedPayload = MergeMovieEnrichPayloads(parsedPayload, round2Parsed);
                }
            }

            if (freeEvidence.Fallback is not null || freeEvidence.Citations.Count > 0)
                parsedPayload = MergeFreeFallbackIntoMovieEnrich(parsedPayload, freeEvidence.Fallback, freeEvidence.Citations);

            string effectiveCodeForImages = CleanSuggestedCode(parsedPayload.Code);
            if (string.IsNullOrWhiteSpace(effectiveCodeForImages))
                effectiveCodeForImages = snapshot.Code;
            IReadOnlyList<CachedImageCandidate> discoveredImages = await DiscoverGroundedImagesAsync(
                effectiveCodeForImages,
                parsedPayload.Sources ?? [],
                network,
                cancellationToken).ConfigureAwait(false);
            payload = parsedPayload with { SuggestedShortStem = null, DiscoveredImages = discoveredImages };
            await cache.WriteAsync(cacheKey, payload, cancellationToken).ConfigureAwait(false);
            if (sharedKey is not null)
            {
                await cache.WriteAsync(sharedKey, new CachedSharedEnrichFact(
                    CleanSuggestedCode(payload.Code),
                    CleanText(payload.Title),
                    CleanText(payload.OriginalTitle),
                    CleanText(payload.Description),
                    NormalizeIsoDate(payload.ReleaseDate),
                    CleanText(payload.Director),
                    CleanText(payload.Studio),
                    CleanText(payload.Series),
                    payload.Actors ?? [],
                    [],
                    Math.Clamp(payload.Confidence, 0, 1),
                    CleanText(payload.Notes),
                    payload.Sources?.FirstOrDefault()?.Url,
                    payload.Sources ?? [],
                    discoveredImages), cancellationToken).ConfigureAwait(false);
            }
        }

        AiEnrichFieldDto[] fields = [
            BuildField("code", "番号", snapshot.Code, CleanSuggestedCode(payload.Code), true),
            BuildField("title", "片名（中文）", snapshot.Title, CleanText(payload.Title), true),
            BuildField("originalTitle", "原标题", snapshot.OriginalTitle, CleanText(payload.OriginalTitle), true),
            BuildField("releaseDate", "发行日期", snapshot.ReleaseDate, NormalizeIsoDate(payload.ReleaseDate), true),
            BuildField("studio", "厂商/卖家", snapshot.Studio, CleanText(payload.Studio), true),
            BuildField("director", "导演", snapshot.Director, CleanText(payload.Director), true),
            BuildField("series", "系列", snapshot.Series, CleanText(payload.Series), true),
            BuildField("description", "简介", snapshot.Description, CleanText(payload.Description), true),
        ];

        string[] suggestedActors = (payload.Actors ?? [])
            .Select(CleanText)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();
        var currentActorSet = new HashSet<string>(snapshot.Actors, StringComparer.OrdinalIgnoreCase);
        string[] missingActors = suggestedActors.Where(a =>
        {
            if (snapshot.ActorProfiles is { } actorProfiles)
                return !actorProfiles.Any(existing => ActorCatalogService.MatchesMovieActorIdentity(a, existing.Name, existing.Alias));
            return !currentActorSet.Contains(a);
        }).ToArray();
        var actorSuggestion = new AiActorSuggestionDto(
            snapshot.Actors,
            suggestedActors,
            missingActors,
            missingActors.Length > 0);

        var assignedTagIds = new HashSet<long>(snapshot.AssignedTagIds);
        var tagByName = new Dictionary<string, (long Id, string Name, string CategoryName)>(StringComparer.OrdinalIgnoreCase);
        foreach ((long id, string name, string categoryName) tag in availableTags)
            tagByName.TryAdd(tag.name.Trim(), tag);

        var matchedTags = new List<AiTagSuggestionDto>();
        var seenMatchedTagIds = new HashSet<long>();
        foreach (string rawTag in payload.SuggestedTags ?? [])
        {
            string trimmed = rawTag.Trim();
            int slashIdx = trimmed.LastIndexOf('/');
            if (slashIdx >= 0 && slashIdx + 1 < trimmed.Length)
                trimmed = trimmed[(slashIdx + 1)..].Trim();
            if (tagByName.TryGetValue(trimmed, out var matched) && seenMatchedTagIds.Add(matched.Id))
                matchedTags.Add(new(matched.Id, matched.Name, matched.CategoryName, assignedTagIds.Contains(matched.Id)));
        }

        AiRenameSuggestionDto? renameSuggestion = null;

        MovieImageHealthSnapshot imgState = await LoadMovieImageHealthSnapshotAsync(movieId, cancellationToken).ConfigureAwait(false);
        var imageCandidates = new List<AiImageCandidateDto>();
        bool pickedDefaultPoster = false;
        bool pickedDefaultFanart = false;
        int pickedDefaultPreview = 0;
        foreach (CachedImageCandidate item in payload.DiscoveredImages ?? [])
        {
            if (!IsPublicHttpUrl(item.Url)) continue;
            bool isPoster = string.Equals(item.Type, "Poster", StringComparison.OrdinalIgnoreCase);
            bool isFanart = string.Equals(item.Type, "Fanart", StringComparison.OrdinalIgnoreCase);
            bool isPreview = string.Equals(item.Type, "Preview", StringComparison.OrdinalIgnoreCase);
            if (!isPoster && !isFanart && !isPreview) continue;

            string normType = isPoster ? "Poster" : isFanart ? "Fanart" : "Preview";
            string label = isPoster ? "封面" : isFanart ? "背景图" : "剧照";
            bool isMissing = isPoster ? !imgState.HasPoster : isFanart ? !imgState.HasFanart : imgState.PreviewCount == 0;
            bool isLocked = (isPoster && imgState.PosterLocked) || (isFanart && imgState.FanartLocked);
            bool alreadyRecorded = imgState.RecordedSourceUrls.Contains(item.Url);
            bool defaultSelected = false;
            if (!isLocked && !alreadyRecorded)
            {
                if (isPoster && !imgState.HasPoster && !pickedDefaultPoster)
                {
                    defaultSelected = true;
                    pickedDefaultPoster = true;
                }
                else if (isFanart && !imgState.HasFanart && !pickedDefaultFanart)
                {
                    defaultSelected = true;
                    pickedDefaultFanart = true;
                }
                else if (isPreview && imgState.PreviewCount == 0 && pickedDefaultPreview < 4)
                {
                    defaultSelected = true;
                    pickedDefaultPreview++;
                }
            }

            string? previewToken = coverPreviews?.Register(item.Url, "WebEnrich", item.SourceUrl);
            string? previewUrl = previewToken is not null ? $"/api/videos/sync/candidate-cover/{previewToken}" : null;
            imageCandidates.Add(new(
                normType,
                label,
                item.Url,
                previewUrl,
                item.SourceUrl,
                isMissing,
                isLocked,
                defaultSelected));
        }

        return new(
            movieId,
            snapshot.Code,
            snapshot.Title,
            cfg.Model,
            fromCache,
            Math.Clamp(payload.Confidence, 0, 1),
            CleanText(payload.Notes),
            fields,
            actorSuggestion,
            matchedTags,
            renameSuggestion,
            AiProviderClient.DedupeCitations(payload.Sources ?? []),
            elapsedMs,
            imageCandidates);
    }

    public async Task<AiMovieEnrichApplyResultDto> ApplyMovieEnrichAsync(
        long movieId,
        AiMovieEnrichApplyCommand command,
        MovieMetadataEditorService? editorOverride = null,
        FileOrganizerService? organizerOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));
        ArgumentNullException.ThrowIfNull(command);

        MovieMetadataEditorService editor = editorOverride ?? metadataEditor
            ?? throw new InvalidOperationException("MovieMetadataEditorService is unavailable.");

        MovieMetadataEditorStateDto state = await editor.ReadStateAsync(movieId, cancellationToken).ConfigureAwait(false);
        var selected = new HashSet<string>(command.SelectedFields ?? [], StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string> values = command.Values ?? new Dictionary<string, string>();

        string ResolveField(string key, string fallback) =>
            selected.Contains(key) && values.TryGetValue(key, out string? v)
                ? v.Trim()
                : fallback;

        var appliedFields = new List<string>();
        foreach (string key in new[] { "code", "title", "originalTitle", "releaseDate", "studio", "director", "series", "description" })
        {
            if (selected.Contains(key) && values.ContainsKey(key))
                appliedFields.Add(key);
        }

        IReadOnlyList<string> finalActors = state.Actors;
        if (selected.Contains("actors") && command.Actors is { Count: > 0 })
        {
            var mergedActors = new List<string>(state.Actors);
            var seen = new HashSet<string>(state.Actors, StringComparer.OrdinalIgnoreCase);
            foreach (string actor in command.Actors)
            {
                string trimmed = CleanText(actor);
                if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                    mergedActors.Add(trimmed);
            }
            finalActors = mergedActors;
            appliedFields.Add("actors");
        }

        bool changed = false;
        if (appliedFields.Count > 0)
        {
            var saveCmd = new MovieMetadataEditorSaveCommand(
                Code: ResolveField("code", state.Code),
                Title: ResolveField("title", state.Title),
                OriginalTitle: ResolveField("originalTitle", state.OriginalTitle),
                ReleaseDate: ResolveField("releaseDate", state.ReleaseDate),
                RuntimeMinutes: state.RuntimeMinutes,
                ProviderRating: state.ProviderRating,
                UserRating: state.UserRatingSet ? state.UserRating : null,
                ClearUserRating: false,
                Studio: ResolveField("studio", state.Studio),
                Director: ResolveField("director", state.Director),
                Series: ResolveField("series", state.Series),
                Publisher: state.Publisher,
                Description: ResolveField("description", state.Description),
                Actors: finalActors,
                Genres: state.Genres,
                Tags: state.Tags,
                LockedFields: state.LockedFields,
                WriteNfo: false,
                NfoPolicy: null);

            MovieMetadataEditorSaveResult saveResult = await editor.SaveAsync(movieId, saveCmd, cancellationToken).ConfigureAwait(false);
            changed |= saveResult.Changed;
        }

        int addedTags = 0;
        long[] requestedTagIds = (command.AddTagIds ?? []).Where(id => id > 0).Distinct().ToArray();
        if (requestedTagIds.Length > 0)
        {
            addedTags = await AddCustomTagsToMovieAsync(movieId, requestedTagIds, cancellationToken).ConfigureAwait(false);
            if (addedTags > 0) changed = true;
        }

        long? renameTaskId = null;
        if (command.ApplyRename && !string.IsNullOrWhiteSpace(command.TargetFileName))
        {
            if (string.Equals(state.LibraryType, "Imported", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("只读资料库禁止重命名原文件。");
            FileOrganizerService org = organizerOverride ?? organizer
                ?? throw new InvalidOperationException("FileOrganizerService is unavailable.");
            long primaryMediaFileId = await ReadPrimaryMediaFileIdAsync(movieId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("找不到主视频文件，无法执行重命名。");

            string cleanTarget = UncodedTitleCleaner.SanitizeFileNameChars(Path.GetFileName(command.TargetFileName.Trim()));
            if (string.IsNullOrWhiteSpace(cleanTarget))
                throw new ArgumentException("目标文件名无效。");

            OrganizerPreview preview = await org.DryRunAsync(
                new OrganizerPlanCommand(
                    [movieId],
                    "{MovieCode}",
                    null,
                    CustomFileNames: new Dictionary<long, string> { [primaryMediaFileId] = cleanTarget }),
                cancellationToken).ConfigureAwait(false);

            OrganizerLaunchResult launch = await org.ExecuteConfirmedAsync(
                preview.TaskId,
                new OrganizerExecuteCommand(preview.ConfirmationToken),
                cancellationToken).ConfigureAwait(false);
            renameTaskId = launch.TaskId;
            changed = true;
        }

        int downloadedImages = 0;
        int failedImages = 0;
        if (command.DownloadImages is { Count: > 0 } && imageDownload is not null && pathResolver is not null)
        {
            string effectiveCode = ResolveField("code", state.Code);
            string effectiveTitle = ResolveField("title", state.Title);
            (int dlOk, int dlFail) = await DownloadAndRegisterSelectedImagesAsync(
                movieId,
                effectiveCode,
                effectiveTitle,
                command.DownloadImages,
                cancellationToken).ConfigureAwait(false);
            downloadedImages = dlOk;
            failedImages = dlFail;
            if (downloadedImages > 0) changed = true;
        }

        var parts = new List<string>();
        if (appliedFields.Count > 0) parts.Add($"已更新 {appliedFields.Count} 项元数据");
        if (addedTags > 0) parts.Add($"新增 {addedTags} 个标签");
        if (downloadedImages > 0) parts.Add($"下载 {downloadedImages} 张图片");
        if (failedImages > 0) parts.Add($"{failedImages} 张图片下载失败");
        if (renameTaskId.HasValue) parts.Add($"已提交重命名任务 #{renameTaskId.Value}");
        string msg = parts.Count > 0
            ? $"AI 补全应用{(downloadedImages == 0 && failedImages > 0 && appliedFields.Count == 0 && addedTags == 0 ? "异常" : "完成")}：{string.Join("，", parts)}。"
            : "未选择需要应用的更改。";
        return new(changed, appliedFields, addedTags, renameTaskId, msg, downloadedImages, failedImages);
    }

    public async Task<AiWebEnrichHit?> TryWebEnrichAsync(
        string normalizedCode,
        string? fileName,
        string? currentTitle,
        IReadOnlySet<string> missingFields,
        CancellationToken cancellationToken = default) =>
        (await TryWebEnrichDetailedAsync(
            normalizedCode,
            fileName,
            currentTitle,
            missingFields,
            folderName: null,
            durationSeconds: 0,
            includeImages: false,
            cancellationToken).ConfigureAwait(false)).Hit;

    public async Task<AiWebEnrichAttemptResult> TryWebEnrichDetailedAsync(
        string normalizedCode,
        string? fileName,
        string? currentTitle,
        IReadOnlySet<string> missingFields,
        string? folderName = null,
        int durationSeconds = 0,
        bool includeImages = true,
        CancellationToken cancellationToken = default,
        string? webEvidence = null,
        bool allowRound2DeepDive = true)
    {
        if (string.IsNullOrWhiteSpace(normalizedCode))
            return new(null, "缺少有效标准番号");
        try
        {
            AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
                await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
            if (!IsConfigured(cfg))
                return new(null, "AI 服务未启用或未完整配置");
            if (!cfg.PreferForWebEnrich)
                return new(null, "未勾选「批量补全在公开检索未补齐时启用 AI 深度补全」");

            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
            string key = $"web-enrich:v2:{normalizedCode}:{cfg.Model}:{cfg.ProtocolMode}:{cfg.EnableWebSearch}";
            string sharedKey = SharedEnrichCacheKey(normalizedCode, cfg);
            CachedWebEnrichPayload? cached = await cache.ReadAsync<CachedWebEnrichPayload>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
                usageStats?.RecordCacheHit("web_enrich");
            if (cached is null)
            {
                CachedSharedEnrichFact? shared = await cache.ReadAsync<CachedSharedEnrichFact>(sharedKey, cancellationToken).ConfigureAwait(false);
                if (shared is not null)
                {
                    usageStats?.RecordCacheHit("web_enrich");
                    cached = new(
                        shared.Code,
                        shared.Title,
                        shared.OriginalTitle,
                        shared.Description,
                        shared.ReleaseDate,
                        shared.Director,
                        shared.Studio,
                        shared.Series,
                        shared.Actors,
                        shared.Genres,
                        shared.Confidence,
                        shared.SourceUrl,
                        shared.Sources,
                        shared.DiscoveredImages);
                }
            }
            if (cached is null)
            {
                string systemPrompt = """
                    You are an expert Japanese/Asian & international movie metadata lookup assistant.
                    When web search is enabled, check Japanese, Simplified Chinese, and Traditional Chinese metadata databases, accessible public mirror sites, wikis, AND community/forum performer-identification threads (especially for amateur/FC2 works).
                    Return factual metadata in Simplified Chinese where appropriate while preserving originalTitle accurately.
                    Code variants rule:
                    - For FC2 works (e.g. FC2-PPV-1050737), also search variants such as FC2-1050737, "FC2PPV 1050737", and the bare ID together with FC2 context, because forum threads frequently omit "-PPV-".
                    Strict anti-fabrication rules:
                    - Do NOT guess or fabricate image URLs, descriptions, actors, dates, or credits from the filename alone.
                    - NEVER put disclaimers like "未能核实" or "无法确认" into "title" or "description" — leave any unverified field as "".
                    - Never use generic platform/code prefixes like "FC2" or "FC2-PPV" as "studio" or "series" (for FC2, "studio" must be the actual seller/creator name, otherwise "").
                    Reply strictly with a single JSON object:
                    {
                      "code": "string",
                      "title": "string (Simplified Chinese title if found or accurately translated)",
                      "originalTitle": "string",
                      "description": "string (natural Simplified Chinese summary <= 400 chars, or empty)",
                      "releaseDate": "string (YYYY-MM-DD or empty)",
                      "director": "string",
                      "studio": "string",
                      "series": "string",
                      "actors": ["string"],
                      "genres": ["string"],
                      "confidence": 0.0,
                      "sourceUrl": "https://...",
                      "sources": [{ "title": "string", "url": "https://..." }]
                    }
                    """;
                string evidenceBlock = string.IsNullOrWhiteSpace(webEvidence)
                    ? string.Empty
                    : $"\nWeb snippets & page hints gathered from public search (verify and extract factual fields):\n{webEvidence}";
                string userPrompt = $$"""
                    Code: {{normalizedCode}}
                    Filename: {{fileName}}
                    Folder hint: {{folderName}}
                    Duration seconds: {{durationSeconds}}
                    Current title: {{currentTitle}}
                    Priority missing fields: {{string.Join(", ", missingFields)}}{{evidenceBlock}}
                    """;

                AiCallResult call = await client.CompleteJsonAsync(
                    cfg,
                    network,
                    systemPrompt,
                    userPrompt,
                    images: null,
                    allowWebSearch: cfg.EnableWebSearch,
                    cancellationToken: cancellationToken,
                    taskTier: AiReasoningTaskTier.Medium,
                    feature: "web_enrich").ConfigureAwait(false);
                if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
                    return new(null, SanitizeBriefError(call.ErrorMessage, "AI 未返回有效 JSON"));

                cached = ParseWebEnrichPayload(call.JsonText, call.Citations);
                if (cached is null)
                    return new(null, "AI 返回内容缺少可解析 JSON");

                if (allowRound2DeepDive)
                {
                    List<string> missingCore = MissingWebEnrichCoreFields(cached, missingFields);
                    if (missingCore.Count > 0 && ShouldRunRound2WebEnrich(cached, webEvidence))
                    {
                        string round2UserPrompt = $$"""
                            First-pass search for "{{normalizedCode}}" still missed required fields: {{string.Join(", ", missingCore)}}.
                            Known clues so far:
                            - Title: {{cached.Title}}
                            - Original title: {{cached.OriginalTitle}}
                            - Studio/Seller: {{cached.Studio}}
                            - Filename: {{fileName}}
                            Run a deeper targeted lookup for ONLY these remaining missing fields using code variants, original title, and community/forum performer-identification threads.
                            Reply with the exact same JSON schema containing any newly verified values.
                            """;
                        AiCallResult round2Call = await client.CompleteJsonAsync(
                            cfg,
                            network,
                            systemPrompt,
                            round2UserPrompt,
                            images: null,
                            allowWebSearch: cfg.EnableWebSearch,
                            cancellationToken: cancellationToken,
                            taskTier: AiReasoningTaskTier.High,
                            feature: "web_enrich_deep").ConfigureAwait(false);
                        if (round2Call.Success && !string.IsNullOrWhiteSpace(round2Call.JsonText))
                        {
                            CachedWebEnrichPayload? round2Parsed = ParseWebEnrichPayload(round2Call.JsonText, round2Call.Citations);
                            if (round2Parsed is not null)
                                cached = MergeWebEnrichPayloads(cached, round2Parsed);
                        }
                    }
                }
            }

            if (cached.Confidence < 0.4)
                return new(null, $"AI 匹配置信度过低（{cached.Confidence:0.00} < 0.40）");

            bool wantImages = includeImages
                && (missingFields.Contains("Poster")
                    || missingFields.Contains("Fanart")
                    || missingFields.Contains("Preview")
                    || missingFields.Contains("Thumbnail"));
            IReadOnlyList<CachedImageCandidate> discoveredImages = cached.DiscoveredImages ?? [];
            if (wantImages && cached.DiscoveredImages is null)
            {
                string effectiveCode = CleanSuggestedCode(cached.Code);
                if (string.IsNullOrWhiteSpace(effectiveCode))
                    effectiveCode = normalizedCode;
                List<AiSourceCitation> sourceList = (cached.Sources ?? []).ToList();
                if (IsPublicHttpUrl(cached.SourceUrl) && sourceList.All(s => !string.Equals(s.Url, cached.SourceUrl, StringComparison.OrdinalIgnoreCase)))
                    sourceList.Insert(0, new("AI Source", cached.SourceUrl!));
                discoveredImages = await DiscoverGroundedImagesAsync(effectiveCode, sourceList, network, cancellationToken).ConfigureAwait(false);
                cached = cached with { DiscoveredImages = discoveredImages };
            }

            await cache.WriteAsync(key, cached, cancellationToken).ConfigureAwait(false);
            await cache.WriteAsync(sharedKey, new CachedSharedEnrichFact(
                CleanSuggestedCode(cached.Code),
                CleanText(cached.Title),
                CleanText(cached.OriginalTitle),
                CleanText(cached.Description),
                NormalizeIsoDate(cached.ReleaseDate),
                CleanText(cached.Director),
                CleanText(cached.Studio),
                CleanText(cached.Series),
                cached.Actors ?? [],
                cached.Genres ?? [],
                cached.Confidence,
                null,
                cached.SourceUrl,
                cached.Sources ?? [],
                cached.DiscoveredImages), cancellationToken).ConfigureAwait(false);

            string? posterUrl = discoveredImages.FirstOrDefault(i => i.Type == "Poster")?.Url;
            string? fanartUrl = discoveredImages.FirstOrDefault(i => i.Type == "Fanart")?.Url;
            string[] previewUrls = discoveredImages.Where(i => i.Type == "Preview").Select(i => i.Url).ToArray();
            var imageReferers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (CachedImageCandidate img in discoveredImages)
            {
                if (IsPublicHttpUrl(img.Url) && IsPublicHttpUrl(img.SourceUrl))
                    imageReferers.TryAdd(img.Url, img.SourceUrl);
            }

            var extracted = new Crawl4AiExtractedMovie(
                Code: CleanSuggestedCode(cached.Code),
                Title: CleanText(cached.Title),
                OriginalTitle: CleanText(cached.OriginalTitle),
                Description: CleanText(cached.Description),
                ReleaseDate: NormalizeIsoDate(cached.ReleaseDate),
                RuntimeMinutes: null,
                Director: CleanText(cached.Director),
                Studio: CleanText(cached.Studio),
                Publisher: null,
                Series: CleanText(cached.Series),
                Actors: (cached.Actors ?? []).Select(CleanText).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Genres: (cached.Genres ?? []).Select(CleanText).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                PosterUrl: posterUrl,
                FanartUrl: fanartUrl,
                PreviewUrls: previewUrls,
                CostCredits: null,
                BalanceCredits: null);

            bool hasAnyHit = !string.IsNullOrWhiteSpace(extracted.Title)
                || !string.IsNullOrWhiteSpace(extracted.OriginalTitle)
                || !string.IsNullOrWhiteSpace(extracted.Description)
                || !string.IsNullOrWhiteSpace(extracted.ReleaseDate)
                || !string.IsNullOrWhiteSpace(extracted.Studio)
                || !string.IsNullOrWhiteSpace(extracted.Director)
                || !string.IsNullOrWhiteSpace(extracted.Series)
                || extracted.Actors.Count > 0
                || extracted.Genres.Count > 0
                || !string.IsNullOrWhiteSpace(extracted.PosterUrl)
                || !string.IsNullOrWhiteSpace(extracted.FanartUrl)
                || extracted.PreviewUrls.Count > 0;
            if (!hasAnyHit)
                return new(null, "AI 未检索到新增有效文本或图片字段");

            string sourceUrl = IsValidHttpUrl(cached.SourceUrl) ? cached.SourceUrl! : $"ai://{cfg.Model}";
            return new(new(extracted, sourceUrl, cfg.Model, cached.Confidence, imageReferers), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(null, SanitizeBriefError(ex.Message, "AI 请求异常"));
        }
    }

    public async Task<bool> IsShortenEnabledAsync(CancellationToken cancellationToken = default)
    {
        AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
            await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
        return IsConfigured(cfg) && cfg.PreferForRenameShortening;
    }

    public sealed record AiShortenStemBatchInput(long MediaFileId, string InputStem, string? Code, string? Title);
    public sealed record AiShortenStemBatchResult(IReadOnlyDictionary<long, AiShortenStemResult> Stems, long ElapsedMs);

    public async Task<AiShortenStemBatchResult> TryShortenStemsBatchAsync(
        IReadOnlyList<AiShortenStemBatchInput> inputs,
        int maxTitleWidth,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<long, AiShortenStemResult>();
        if (inputs is null || inputs.Count == 0)
            return new(results, 0);

        AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
            await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
        if (!IsConfigured(cfg) || !cfg.PreferForRenameShortening)
            return new(results, 0);

        int effectiveWidth = maxTitleWidth > 0 ? maxTitleWidth : 40;
        var uncached = new List<AiShortenStemBatchInput>();
        foreach (AiShortenStemBatchInput item in inputs)
        {
            if (item.MediaFileId <= 0 || string.IsNullOrWhiteSpace(item.InputStem)) continue;
            string key = $"shorten-stem:v1:{item.InputStem}:{item.Code}:{effectiveWidth}:{cfg.Model}";
            CachedShortenPayload? cached = await cache.ReadAsync<CachedShortenPayload>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null && !string.IsNullOrWhiteSpace(cached.Stem))
            {
                usageStats?.RecordCacheHit("rename_shorten");
                results[item.MediaFileId] = new(cached.Stem, FromCache: true);
            }
            else
                uncached.Add(item);
        }

        if (uncached.Count == 0)
            return new(results, 0);

        ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
        string systemPrompt = """
            You shorten messy uncoded/short-video filename stems cleanly while keeping meaningful subject and readability. Remove website/ad prefixes and redundant filler.
            Do NOT add star ratings or extra tags (the organizer appends tags/ratings separately).
            Reply strictly with valid JSON:
            {"items":[{"id":1,"shortStem":"..."}]}
            Never include a file extension or path slashes.
            """;

        long totalElapsed = 0;
        var chunks = uncached.Chunk(15).ToArray();
        await Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken }, async (chunk, ct) =>
        {
            string lines = string.Join("\n", chunk.Select(item =>
                $"- id={item.MediaFileId} | stem={item.InputStem} | code={item.Code ?? ""} | title={item.Title ?? ""}"));
            string userPrompt = $$"""
                Max display width (1 CJK char = 2, 1 ASCII char = 1): {{effectiveWidth}}
                Items:
                {{lines}}
                """;
            try
            {
                AiCallResult call = await client.CompleteJsonAsync(
                    cfg,
                    network,
                    systemPrompt,
                    userPrompt,
                    images: null,
                    allowWebSearch: false,
                    timeoutOverrideSeconds: Math.Clamp(cfg.TimeoutSeconds, 15, 30),
                    cancellationToken: ct,
                    taskTier: AiReasoningTaskTier.Low,
                    feature: "rename_shorten").ConfigureAwait(false);
                Interlocked.Add(ref totalElapsed, call.ElapsedMs);
                if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText)) return;

                using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
                if (!doc.RootElement.TryGetProperty("items", out JsonElement itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                    return;

                var byId = chunk.ToDictionary(x => x.MediaFileId);
                foreach (JsonElement entry in itemsEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    if (!entry.TryGetProperty("id", out JsonElement idEl)) continue;
                    long id = 0;
                    bool parsedId = idEl.ValueKind == JsonValueKind.Number
                        ? idEl.TryGetInt64(out id)
                        : idEl.ValueKind == JsonValueKind.String && long.TryParse(idEl.GetString(), out id);
                    if (!parsedId) continue;
                    if (!byId.TryGetValue(id, out AiShortenStemBatchInput? input)) continue;
                    string? rawStem = TryGetString(entry, "shortStem");
                    string cleanStem = SanitizeAiStem(rawStem, null);
                    if (string.IsNullOrWhiteSpace(cleanStem)
                        || cleanStem.Contains('/')
                        || cleanStem.Contains('\\')
                        || cleanStem.Length > input.InputStem.Length + 4)
                    {
                        continue;
                    }
                    string key = $"shorten-stem:v1:{input.InputStem}:{input.Code}:{effectiveWidth}:{cfg.Model}";
                    await cache.WriteAsync(key, new CachedShortenPayload(cleanStem), ct).ConfigureAwait(false);
                    lock (results)
                    {
                        results[id] = new(cleanStem, FromCache: false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Keep partial batch results when a chunk fails.
            }
        }).ConfigureAwait(false);

        return new(results, totalElapsed);
    }

    public async Task<AiShortenStemResult?> TryShortenStemAsync(
        string inputStem,
        string? code,
        string? title,
        int maxTitleWidth,
        CancellationToken cancellationToken = default,
        bool allowRemoteCall = true)
    {
        if (string.IsNullOrWhiteSpace(inputStem)) return null;
        try
        {
            AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
                await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
            if (!IsConfigured(cfg) || !cfg.PreferForRenameShortening) return null;

            int effectiveWidth = maxTitleWidth > 0 ? maxTitleWidth : 40;
            string key = $"shorten-stem:v1:{inputStem}:{code}:{effectiveWidth}:{cfg.Model}";
            CachedShortenPayload? cached = await cache.ReadAsync<CachedShortenPayload>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null && !string.IsNullOrWhiteSpace(cached.Stem))
            {
                usageStats?.RecordCacheHit("rename_shorten");
                return new(cached.Stem, FromCache: true);
            }

            if (!allowRemoteCall) return null;

            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
            string systemPrompt = """
                You shorten messy video filename stems cleanly while keeping the core code/ID, meaningful subject, and readability. Remove website/ad prefixes and redundant filler.
                Reply strictly with valid JSON: {"shortStem":"..."}. Never include a file extension or path slashes.
                """;
            string userPrompt = $$"""
                Original filename stem: {{inputStem}}
                Movie code (if any): {{code}}
                Movie title (if any): {{title}}
                Max display width (1 CJK char = 2, 1 ASCII char = 1): {{effectiveWidth}}
                """;

            AiCallResult call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                userPrompt,
                images: null,
                allowWebSearch: false,
                timeoutOverrideSeconds: Math.Min(cfg.TimeoutSeconds, 20),
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Low,
                feature: "rename_shorten").ConfigureAwait(false);
            if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText)) return null;

            using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
            string? rawStem = doc.RootElement.TryGetProperty("shortStem", out JsonElement el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
            string cleanStem = SanitizeAiStem(rawStem, null);
            if (string.IsNullOrWhiteSpace(cleanStem)
                || cleanStem.Contains('/')
                || cleanStem.Contains('\\')
                || cleanStem.Length > inputStem.Length + 4)
            {
                return null;
            }

            await cache.WriteAsync(key, new CachedShortenPayload(cleanStem), cancellationToken).ConfigureAwait(false);
            return new(cleanStem, FromCache: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<AiNumberGuessResult?> TryGuessNumberFromFilenameAsync(
        string fileName,
        string? folderName,
        int durationSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        try
        {
            AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
                await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
            if (!IsConfigured(cfg) || !cfg.PreferForNumberGuess) return null;

            string key = $"guess-code:v1:{fileName}:{folderName}:{durationSeconds}:{cfg.Model}";
            AiNumberGuessResult? cached = await cache.ReadAsync<AiNumberGuessResult>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                usageStats?.RecordCacheHit("number_guess");
                return cached;
            }

            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
            string systemPrompt = """
                Extract or infer the standardized release code/ID (e.g. ABC-123, FC2-PPV-1234567) and clean title from noisy video filenames when regex missed them.
                If it is truly an uncoded amateur video with no release code, set "code" to "" rather than inventing one.
                Reply strictly with valid JSON:
                {"code":"","cleanTitle":"","confidence":0.0,"reason":""}
                """;
            string userPrompt = $"Filename: {fileName}\nFolder: {folderName}\nDuration seconds: {durationSeconds}";

            AiCallResult call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                userPrompt,
                images: null,
                allowWebSearch: cfg.EnableWebSearch,
                timeoutOverrideSeconds: Math.Min(cfg.TimeoutSeconds, 25),
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Low,
                feature: "number_guess").ConfigureAwait(false);
            if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText)) return null;

            using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
            JsonElement root = doc.RootElement;
            string code = CleanSuggestedCode(TryGetString(root, "code"));
            string cleanTitle = CleanText(TryGetString(root, "cleanTitle"));
            double confidence = Math.Clamp(TryGetDouble(root, "confidence"), 0, 1);
            string reason = CleanText(TryGetString(root, "reason"));
            if (string.IsNullOrWhiteSpace(code) && string.IsNullOrWhiteSpace(cleanTitle)) return null;

            var result = new AiNumberGuessResult(code, cleanTitle, confidence, reason);
            await cache.WriteAsync(key, result, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<AiVisionLookupResultDto> LookupCodeByVisionAsync(
        long movieId,
        IReadOnlyList<long> imageIds,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));
        long[] distinctIds = (imageIds ?? []).Where(id => id > 0).Distinct().ToArray();
        if (distinctIds.Length is < 1 or > 3)
            throw new ArgumentException("请选择 1 到 3 张当前影片的图片进行视觉识别。");

        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);
        if (!cfg.AllowVisionLookup)
            throw new ArgumentException("未开启「允许视觉查番号（发送本地图片给 AI）」开关，请先在「AI 智能助手 → 配置 AI 服务」开启。");

        (string fileName, int durationSeconds, int width, int height, List<string> paths) =
            await LoadMovieVisionInputsAsync(movieId, distinctIds, cancellationToken).ConfigureAwait(false);

        var encodedImages = new List<AiImageInput>(paths.Count);
        foreach (string path in paths)
            encodedImages.Add(EncodeImageForVision(path));

        string systemPrompt = """
            Identify the likely release code/ID (e.g. ABC-123, FC2-PPV-1234567), title, and performers from the provided movie frames/images plus local filename context.
            Do NOT fabricate certainty when uncertain; rank up to 5 plausible candidates with evidence and valid source URLs when web search finds matches.
            Reply strictly with valid JSON:
            {
              "candidates": [
                {
                  "code": "string",
                  "title": "string",
                  "actors": ["string"],
                  "confidence": 0.0,
                  "evidence": "string (Chinese)",
                  "sourceUrl": "https://..."
                }
              ],
              "notes": "string (Chinese)"
            }
            """;
        string userPrompt = $"Local filename: {fileName}\nDuration seconds: {durationSeconds}\nResolution: {width}x{height}";

        AiCallResult call = await client.CompleteJsonAsync(
            cfg,
            network,
            systemPrompt,
            userPrompt,
            images: encodedImages,
            allowWebSearch: cfg.EnableWebSearch,
            cancellationToken: cancellationToken,
            taskTier: AiReasoningTaskTier.High,
            feature: "vision_lookup").ConfigureAwait(false);

        if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
            throw new InvalidOperationException(call.ErrorMessage ?? "AI 视觉识别未返回有效结果。");

        using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        JsonElement root = doc.RootElement;
        var candidates = new List<AiVisionCodeCandidateDto>();
        if (root.TryGetProperty("candidates", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string code = CleanSuggestedCode(TryGetString(item, "code"));
                if (string.IsNullOrWhiteSpace(code)) continue;
                string? title = NullIfEmpty(CleanText(TryGetString(item, "title")));
                string[] actors = ReadStringArray(item, "actors");
                double confidence = Math.Clamp(TryGetDouble(item, "confidence"), 0, 1);
                string evidence = CleanText(TryGetString(item, "evidence"));
                string? sourceUrl = ValidateOptionalHttpUrl(TryGetString(item, "sourceUrl"));
                candidates.Add(new(code, title, actors, confidence, evidence, sourceUrl));
                if (candidates.Count >= 5) break;
            }
        }

        return new(
            movieId,
            cfg.Model,
            candidates,
            NullIfEmpty(CleanText(TryGetString(root, "notes"))),
            call.Citations,
            call.ElapsedMs);
    }

    public async Task<ActorProfileCandidate?> TryLookupActorProfileAsync(
        string name,
        IReadOnlyList<string> aliases,
        CancellationToken cancellationToken = default,
        bool manualRequest = false,
        bool bypassCache = false)
    {
        string cleanName = CleanText(name);
        if (string.IsNullOrWhiteSpace(cleanName)) return null;
        if (ActorNameSanitizer.IsUltraShortGenericName(cleanName)) return null;
        if (!manualRequest && (ActorNameSanitizer.IsDirtyUiActorName(cleanName) || ActorNameSanitizer.IsAmateurPersonaName(cleanName)))
            return null;
        try
        {
            AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
                await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
            if (!IsConfigured(cfg) || (!manualRequest && !cfg.PreferForActorProfile)) return null;

            string key = $"actor-profile:v2:{cleanName}:{string.Join(",", aliases ?? [])}:{cfg.Model}:{cfg.EnableWebSearch}";
            CachedActorProfilePayload? cached = bypassCache
                ? null
                : await cache.ReadAsync<CachedActorProfilePayload>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
                usageStats?.RecordCacheHit("actor_profile");
            if (cached is null)
            {
                ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
                string systemPrompt = """
                    Look up factual public profile details for the performer/creator using web search when enabled. Do NOT guess or fabricate avatarUrl.
                    Requirements:
                    - Write a concise, informative Simplified Chinese bio in "description".
                    - In "aliases", list known common Simplified/Traditional Chinese names, Japanese original name, romaji, and former stage names (deduplicated, excluding the exact input name).
                    - Only fill factual measurements/birthDate/debutDate/heightCm/cup when reliable; leave unknown fields empty or null.
                    Reply strictly with valid JSON:
                    {
                      "matchedName": "string",
                      "birthDate": "YYYY-MM-DD or empty",
                      "heightCm": null,
                      "cup": "single letter A-Z or empty",
                      "birthPlace": "string",
                      "activityPeriod": "string",
                      "description": "string (Simplified Chinese bio)",
                      "aliases": ["string"],
                      "measurements": "string (e.g. B88 / W58 / H86)",
                      "bloodType": "string (A/B/O/AB)",
                      "debutDate": "YYYY-MM-DD or YYYY-MM",
                      "sourceUrl": "https://...",
                      "confidence": 0.0
                    }
                    """;
                string userPrompt = $"Actor name: {cleanName}\nKnown aliases: {string.Join(", ", aliases ?? [])}";

                AiCallResult call = await client.CompleteJsonAsync(
                    cfg,
                    network,
                    systemPrompt,
                    userPrompt,
                    images: null,
                    allowWebSearch: cfg.EnableWebSearch,
                    cancellationToken: cancellationToken,
                    taskTier: AiReasoningTaskTier.Medium,
                    feature: "actor_profile").ConfigureAwait(false);
                if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText)) return null;

                cached = ParseActorProfilePayload(call.JsonText, call.Citations);
                if (cached is null) return null;
                await cache.WriteAsync(key, cached, cancellationToken).ConfigureAwait(false);
            }

            double confidence = Math.Clamp(cached.Confidence, 0, 0.95);
            double minThreshold = manualRequest ? 0.65 : 0.85;
            if (confidence < minThreshold) return null;

            var profile = new ActorProfileData(
                BirthDate: NormalizeIsoDate(cached.BirthDate),
                HeightCm: cached.HeightCm is >= 100 and <= 250 ? cached.HeightCm : null,
                Cup: NullIfEmpty(CleanText(cached.Cup)),
                BirthPlace: NullIfEmpty(CleanText(cached.BirthPlace)),
                ActivityPeriod: NullIfEmpty(CleanText(cached.ActivityPeriod)),
                Description: NullIfEmpty(CleanText(cached.Description)),
                Aliases: (cached.Aliases ?? []).Select(CleanText).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                AvatarUrl: null,
                Gender: null,
                FallbackAvatarUrls: null,
                Measurements: NullIfEmpty(CleanText(cached.Measurements)),
                BloodType: NullIfEmpty(CleanText(cached.BloodType)),
                DebutDate: NullIfEmpty(CleanText(cached.DebutDate)),
                SourceUrl: ValidateOptionalHttpUrl(cached.SourceUrl));

            bool hasMeaningful = !string.IsNullOrWhiteSpace(profile.BirthDate)
                || profile.HeightCm.HasValue
                || !string.IsNullOrWhiteSpace(profile.Cup)
                || !string.IsNullOrWhiteSpace(profile.Description)
                || (profile.Aliases?.Count ?? 0) > 0
                || !string.IsNullOrWhiteSpace(profile.Measurements);
            if (!hasMeaningful) return null;

            return new ActorProfileCandidate(
                $"AI ({cfg.Model})",
                string.IsNullOrWhiteSpace(cached.MatchedName) ? cleanName : cached.MatchedName.Trim(),
                profile.SourceUrl ?? $"ai://{cfg.Model}",
                confidence,
                profile);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<AiActorDuplicateSuggestionResultDto> SuggestActorDuplicatesAsync(
        string? query = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);
        int boundedLimit = Math.Clamp(limit, 20, 250);
        List<AiActorDuplicateItemDto> allActors = await LoadAllActorsForDuplicateScanAsync(query, cancellationToken).ConfigureAwait(false);
        List<AiActorDuplicateItemDto> orderedActors = ClusterActorsForDuplicateScan(allActors);
        int safeOffset = Math.Clamp(offset, 0, orderedActors.Count);
        List<AiActorDuplicateItemDto> actors = orderedActors.Skip(safeOffset).Take(boundedLimit).ToList();
        int nextOffset = Math.Min(orderedActors.Count, safeOffset + actors.Count);
        bool hasMore = nextOffset < orderedActors.Count;
        if (actors.Count < 2)
            return new(cfg.Model, actors.Count, [], 0, orderedActors.Count, safeOffset, nextOffset, hasMore);

        var actorById = actors.ToDictionary(a => a.ActorId);
        string actorLines = string.Join("\n", actors.Select(a => $"{a.ActorId}|{a.Name}|{a.Alias ?? ""}|{a.BirthDate ?? ""}|{a.MovieCount}"));

        string systemPrompt = """
            You are an actor identity verifier for a personal media library.
            Input format per line: actorId|name|aliases|birthDate|movieCount.
            Find ONLY actor records that are 100% certain to represent the SAME real person
            (official stage-name changes, official aliases, or confirmed Japanese/Chinese/English name variants).
            Strictly verify identity:
            - NEVER group two actors who have DIFFERENT known birthDates!
            - Do NOT merge distinct people who merely share a surname, short nickname, similar spelling, or a broad translingual transliteration.
            - If there is any doubt or conflicting evidence, leave the actors ungrouped.
            Use ONLY the provided numeric actorIds. The "reason" must be concise Simplified Chinese (简体中文).
            Reply strictly with valid JSON:
            {
              "groups": [
                {
                  "actorIds": [1, 2],
                  "recommendedPrimaryId": 1,
                  "targetName": "preferred canonical name",
                  "confidence": 0.9,
                  "reason": "简体中文简要理由"
                }
              ]
            }
            """;

        AiCallResult call = await CompleteJsonWithTransientRetryAsync(
            cfg,
            network,
            systemPrompt,
            $"Candidate actors:\n{actorLines}",
            allowWebSearch: false,
            cancellationToken: cancellationToken,
            taskTier: AiReasoningTaskTier.Medium,
            feature: "actor_duplicates").ConfigureAwait(false);

        if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
            throw new InvalidOperationException(call.ErrorMessage ?? "AI 演员查重分析失败。");

        using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        var resultGroups = new List<AiActorDuplicateGroupSuggestionDto>();
        if (doc.RootElement.TryGetProperty("groups", out JsonElement groupsEl) && groupsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in groupsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var validMembers = new List<AiActorDuplicateItemDto>();
                var seenMemberIds = new HashSet<long>();
                if (item.TryGetProperty("actorIds", out JsonElement idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement idEl in idsEl.EnumerateArray())
                    {
                        if (idEl.TryGetInt64(out long aid) && actorById.TryGetValue(aid, out AiActorDuplicateItemDto? actorItem) && seenMemberIds.Add(aid))
                            validMembers.Add(actorItem);
                    }
                }
                if (validMembers.Count < 2) continue;
                // Hard birthday conflict circuit breaker: NEVER allow merging actors with different valid BirthDates.
                if (HasBirthDateConflict(validMembers)) continue;

                double confidence = Math.Clamp(TryGetDouble(item, "confidence"), 0, 1);
                if (confidence < 0.7) continue;

                long recPrimary = item.TryGetProperty("recommendedPrimaryId", out JsonElement recEl) && recEl.TryGetInt64(out long parsedPrimary)
                    && seenMemberIds.Contains(parsedPrimary)
                    ? parsedPrimary
                    : validMembers.OrderByDescending(a => a.MovieCount).ThenBy(a => a.ActorId).First().ActorId;

                AiActorDuplicateItemDto primaryActor = actorById[recPrimary];
                string targetName = CleanText(TryGetString(item, "targetName"));
                if (string.IsNullOrWhiteSpace(targetName))
                    targetName = primaryActor.Name;
                string reason = CleanText(TryGetString(item, "reason"));
                if (string.IsNullOrWhiteSpace(reason))
                    reason = "AI 判定为同人不同名或译名";

                resultGroups.Add(new(
                    recPrimary,
                    targetName,
                    confidence,
                    reason,
                    validMembers.OrderByDescending(a => a.ActorId == recPrimary).ThenByDescending(a => a.MovieCount).ToArray()));
            }
        }

        var confirmedGroups = new List<AiActorDuplicateGroupSuggestionDto>();
        var groupsToVerify = new List<AiActorDuplicateGroupSuggestionDto>();
        foreach (AiActorDuplicateGroupSuggestionDto group in resultGroups)
        {
            if (IsTrivialActorDuplicateNameMatch(group.Actors) && group.Confidence >= 0.98)
                confirmedGroups.Add(group);
            else
                groupsToVerify.Add(group);
        }

        long verifyElapsedMs = 0;
        void ApplyVerification(JsonElement verified, AiActorDuplicateGroupSuggestionDto group)
        {
            if (verified.ValueKind != JsonValueKind.Object) return;
            if (!verified.TryGetProperty("verified", out JsonElement verifiedEl) || verifiedEl.ValueKind != JsonValueKind.True)
                return;
            if (verified.TryGetProperty("conflict", out JsonElement conflictEl) && conflictEl.ValueKind == JsonValueKind.True)
                return;

            double confirmedConfidence = Math.Clamp(TryGetDouble(verified, "confidence"), 0, 1);
            string verificationMode = CleanText(TryGetString(verified, "verificationMode")).ToLowerInvariant();
            if (verificationMode is not ("web" or "knowledge"))
                verificationMode = cfg.EnableWebSearch ? "web" : "knowledge";
            double requiredConfidence = string.Equals(verificationMode, "web", StringComparison.Ordinal) ? 0.95 : 0.90;
            if (confirmedConfidence < requiredConfidence) return;

            var memberIds = group.Actors.Select(a => a.ActorId).ToHashSet();
            long confirmedPrimary = verified.TryGetProperty("recommendedPrimaryId", out JsonElement primaryEl)
                && primaryEl.TryGetInt64(out long parsedPrimary) && memberIds.Contains(parsedPrimary)
                ? parsedPrimary
                : group.RecommendedPrimaryId;
            string confirmedTargetName = CleanText(TryGetString(verified, "targetName"));
            if (string.IsNullOrWhiteSpace(confirmedTargetName))
                confirmedTargetName = group.TargetName;
            string confirmedReason = CleanText(TryGetString(verified, "reason"));
            if (string.IsNullOrWhiteSpace(confirmedReason))
                confirmedReason = group.Reason;
            if (string.Equals(verificationMode, "knowledge", StringComparison.Ordinal)
                && !confirmedReason.StartsWith("模型知识核验", StringComparison.Ordinal)
                && !confirmedReason.StartsWith("联网核验", StringComparison.Ordinal))
                confirmedReason = $"模型知识核验（请人工确认）：{confirmedReason}";

            confirmedGroups.Add(new(
                confirmedPrimary,
                confirmedTargetName,
                confirmedConfidence,
                confirmedReason,
                group.Actors.OrderByDescending(a => a.ActorId == confirmedPrimary).ThenByDescending(a => a.MovieCount).ToArray()));
        }

        foreach (AiActorDuplicateGroupSuggestionDto[] batch in groupsToVerify.Chunk(12))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string verificationLines = string.Join("\n", batch.Select((group, index) =>
            {
                string memberLines = string.Join("\n", group.Actors.Select(a =>
                    $"- id={a.ActorId} | name={a.Name} | aliases={a.Alias ?? ""} | birthDate={a.BirthDate ?? ""} | movies={a.MovieCount}"));
                return $"[groupIndex={index}] pass1TargetName=\"{group.TargetName}\" pass1Confidence={group.Confidence:0.00} recommendedPrimaryId={group.RecommendedPrimaryId}\n{memberLines}";
            }));

            string verificationPrompt = $$"""
                Verify online when the current model supports real-time web retrieval.
                The candidate groups below were grouped by Pass 1; independently verify whether ALL actor records in each group are the EXACT same real person.
                Rules:
                1. If the current model supports real-time online retrieval, prefer authoritative online sources and set "verificationMode": "web".
                2. If the current relay/model does NOT support web access or cannot perform online retrieval, do NOT reject a well-known official stage-name change, official alias, or an exact Japanese/Chinese/English romanization of the same person (for example 三上悠亜 and Yua Mikami) just because the web is unavailable. Carefully verify with solid existing knowledge, set "verificationMode": "knowledge", and set "verified": true only when highly confident (confidence >= 0.90) that they are the same real person. Never fabricate online sources.
                3. If you are uncertain, if the names only share a surname, a short nickname, a generic transliteration, a namesake, or if sources/profiles conflict, set "verified": false.
                Pass 1 target names and confidence are hints only; do not trust Pass 1 without independent verification.
                The "reason" must be concise Simplified Chinese (简体中文).
                Reply strictly with valid JSON:
                {"results":[{"groupIndex":0,"verified":true,"verificationMode":"web","confidence":0.99,"recommendedPrimaryId":1,"targetName":"preferred canonical name","reason":"简体中文核验理由"}]}

                Candidate groups:
                {{verificationLines}}
                """;

            AiCallResult verifyCall = await CompleteJsonWithTransientRetryAsync(
                cfg,
                network,
                "You are a strict real-person identity verifier. Never guess. Prefer authoritative online evidence; if the current relay/model cannot access the web, carefully use solid existing knowledge and never fabricate sources.",
                verificationPrompt,
                allowWebSearch: cfg.EnableWebSearch,
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Medium,
                feature: "actor_duplicates_verify").ConfigureAwait(false);
            verifyElapsedMs += verifyCall.ElapsedMs;
            if (!verifyCall.Success)
                throw new InvalidOperationException(verifyCall.ErrorMessage ?? "AI 演员查重复核失败。");
            if (string.IsNullOrWhiteSpace(verifyCall.JsonText))
                continue;

            try
            {
                using JsonDocument verifyDoc = JsonDocument.Parse(verifyCall.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
                JsonElement root = verifyDoc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                // 兼容旧测试/单组模型输出：本批只有 1 组时允许根对象直接返回 verified。
                if (batch.Length == 1 && root.TryGetProperty("verified", out _))
                {
                    ApplyVerification(root, batch[0]);
                    continue;
                }
                if (!root.TryGetProperty("results", out JsonElement resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (JsonElement item in resultsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!item.TryGetProperty("groupIndex", out JsonElement indexEl) || !indexEl.TryGetInt32(out int groupIndex)
                        || groupIndex < 0 || groupIndex >= batch.Length)
                        continue;
                    ApplyVerification(item, batch[groupIndex]);
                }
            }
            catch (JsonException)
            {
                // Invalid verification output cannot satisfy the certainty gate.
            }
        }

        return new(cfg.Model, actors.Count, confirmedGroups, call.ElapsedMs + verifyElapsedMs, orderedActors.Count, safeOffset, nextOffset, hasMore);
    }

    private static bool HasBirthDateConflict(IReadOnlyList<AiActorDuplicateItemDto> actors)
    {
        string? firstValid = null;
        foreach (AiActorDuplicateItemDto actor in actors)
        {
            if (string.IsNullOrWhiteSpace(actor.BirthDate)) continue;
            string? norm = ActorProfileService.NormalizeDate(actor.BirthDate);
            if (norm is null) continue;
            if (firstValid is null) firstValid = norm;
            else if (!string.Equals(firstValid, norm, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsTrivialActorDuplicateNameMatch(IReadOnlyList<AiActorDuplicateItemDto> actors)
    {
        if (actors.Count < 2 || HasBirthDateConflict(actors)) return false;
        // Ultra-short generic names or 1-3 char pure-kana first-name buckets (e.g. "あい (A)" vs "あい (B)",
        // "ほのか (22)" vs "ほのか (25)") must NEVER bypass Pass-2 verification!
        if (actors.Any(a => ActorNameSanitizer.IsUltraShortGenericName(a.Name) || ActorNameSanitizer.IsShortPureKanaName(a.Name))) return false;
        string first = NormalizeActorNameForVerification(actors[0].Name);
        if (first.Length < 3 || ActorNameSanitizer.IsUltraShortGenericName(first, first) || ActorNameSanitizer.IsShortPureKanaName(first, first)) return false;
        return actors.All(a => NormalizeActorNameForVerification(a.Name) == first);
    }

    private static string NormalizeActorNameForVerification(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string normalized = value.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        var result = new StringBuilder(normalized.Length);
        int parenthesesDepth = 0;
        foreach (char ch in normalized)
        {
            if (ch is '(' or '（' or '[' or '【' or '{' or '｛')
            {
                parenthesesDepth++;
                continue;
            }
            if (ch is ')' or '）' or ']' or '】' or '}' or '｝')
            {
                if (parenthesesDepth > 0) parenthesesDepth--;
                continue;
            }
            if (parenthesesDepth > 0) continue;
            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch)) continue;
            result.Append(ch);
        }
        return result.ToString();
    }

    private static bool IsTransientAiError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains("503", StringComparison.OrdinalIgnoreCase)
            || message.Contains("429", StringComparison.OrdinalIgnoreCase)
            || message.Contains("ServiceUnavailable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase)
            || message.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
            || message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || message.Contains("超时", StringComparison.Ordinal)
            || message.Contains("暂时不可用", StringComparison.Ordinal)
            || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<AiCallResult> CompleteJsonWithTransientRetryAsync(
        AiProviderSettingsDto cfg,
        ProviderNetworkSettingsDto network,
        string systemPrompt,
        string userPrompt,
        bool allowWebSearch,
        CancellationToken cancellationToken,
        AiReasoningTaskTier taskTier,
        string feature)
    {
        AiCallResult call = await client.CompleteJsonAsync(
            cfg,
            network,
            systemPrompt,
            userPrompt,
            images: null,
            allowWebSearch: allowWebSearch,
            cancellationToken: cancellationToken,
            taskTier: taskTier,
            feature: feature).ConfigureAwait(false);
        int[] retryDelaysMs = [2000, 5000];
        for (int attempt = 0; attempt < retryDelaysMs.Length && !call.Success && IsTransientAiError(call.ErrorMessage); attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(retryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
            call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                userPrompt,
                images: null,
                allowWebSearch: allowWebSearch,
                cancellationToken: cancellationToken,
                taskTier: taskTier,
                feature: feature).ConfigureAwait(false);
        }
        return call;
    }

    public async Task<AiActorRecommendationFilterResultDto> FilterActorRecommendationsAsync(
        AiActorRecommendationFilterCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);
        AiActorRecommendationItemInput[] validItems = (command.Items ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => item.Key.Trim(), StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(200)
            .ToArray();
        if (validItems.Length == 0)
            return new(cfg.Model, 0, 0, 0, [], 0);

        string systemPrompt = """
            You are filtering candidate actor clues automatically extracted from local video filenames/folders in a personal media manager.
            For each item, decide whether it represents a REAL performer / creator / model / actress / anchor handle, or non-performer noise.
            Rules:
            1. Set keep=false for series/storyline/episode titles (e.g. "漂亮干姐姐1-10", "女友帮我操闺蜜1-7", "同学聚会"), generic genres/tags/statuses (e.g. "完全顔出し", "無修正", "中文字幕", "素人", "国产网红", "合集"), resolution/count/format codes (e.g. "1080P", "4K", "29V"), website domains (e.g. "U6A6.COM"), or obvious junk words.
            2. IMPORTANT: If the extracted candidate "name" is noise (e.g. "29V" or a site/tag token) BUT "sampleTitles" clearly contain a real creator/performer handle or name shared across samples (e.g. "[U6A6.COM]-最新国产网红-little_sula_05" -> "little_sula"), set keep=true and put that cleaned performer name/handle in "suggestedName" (without trailing episode numbers like "_05"), and briefly explain in Chinese!
            3. If "existingActorId" is present, normally keep=true unless clearly junk.
            4. Keep valid performer/creator names, stage names, or real-looking handles. Do NOT invent names unsupported by "name" or "sampleTitles".
            Reply strictly with valid JSON:
            {
              "decisions": [
                {
                  "key": "exact input key",
                  "keep": true,
                  "suggestedName": "optional cleaned performer name or empty string",
                  "suggestedAliases": ["optional alias"],
                  "confidence": 0.9,
                  "reason": "short Chinese reason"
                }
              ]
            }
            """;

        var decisionByKey = new Dictionary<string, AiActorRecommendationDecisionDto>(StringComparer.Ordinal);
        long totalElapsedMs = 0;
        foreach (AiActorRecommendationItemInput[] chunk in validItems.Chunk(30))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string payloadLines = string.Join("\n", chunk.Select(item =>
            {
                string samples = string.Join(" | ", (item.SampleTitles ?? [])
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Take(2)
                    .Select(t => { string s = t.Trim(); return s.Length > 80 ? s[..80] : s; }));
                return $"- key={item.Key.Trim()} | name={item.Name.Trim()} | source={item.Source} | movies={item.MovieCount} | existingActorId={(item.ExistingActorId?.ToString() ?? "")} | samples={samples}";
            }));

            AiCallResult call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                $"Candidate clues:\n{payloadLines}",
                images: null,
                allowWebSearch: false,
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Low,
                feature: "actor_rec_filter").ConfigureAwait(false);
            totalElapsedMs += call.ElapsedMs;
            if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
                throw new InvalidOperationException(call.ErrorMessage ?? "AI 候选演员去噪分析失败。");

            using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
            if (doc.RootElement.TryGetProperty("decisions", out JsonElement decEl) && decEl.ValueKind == JsonValueKind.Array)
            {
                var chunkKeySet = chunk.Select(i => i.Key.Trim()).ToHashSet(StringComparer.Ordinal);
                foreach (JsonElement el in decEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string key = CleanText(TryGetString(el, "key"));
                    if (string.IsNullOrWhiteSpace(key) || !chunkKeySet.Contains(key)) continue;
                    bool keep = !el.TryGetProperty("keep", out JsonElement keepEl) || keepEl.ValueKind != JsonValueKind.False;
                    string? suggestedName = NullIfEmpty(CleanText(TryGetString(el, "suggestedName")));
                    string[] suggestedAliases = ReadStringArray(el, "suggestedAliases")
                        .Select(CleanText)
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    double confidence = Math.Clamp(TryGetDouble(el, "confidence"), 0, 1);
                    if (confidence == 0) confidence = 0.85;
                    string reason = CleanText(TryGetString(el, "reason"));
                    if (string.IsNullOrWhiteSpace(reason))
                        reason = keep ? "AI 判定为有效演员/创作者线索" : "AI 判定为非演员描述或编号噪声";
                    decisionByKey[key] = new(key, keep, suggestedName, suggestedAliases, confidence, reason);
                }
            }
        }

        var orderedDecisions = new List<AiActorRecommendationDecisionDto>(validItems.Length);
        foreach (AiActorRecommendationItemInput item in validItems)
        {
            string key = item.Key.Trim();
            if (decisionByKey.TryGetValue(key, out AiActorRecommendationDecisionDto? existing))
            {
                orderedDecisions.Add(existing);
            }
            else
            {
                orderedDecisions.Add(new(
                    key,
                    Keep: true,
                    SuggestedName: null,
                    SuggestedAliases: [],
                    Confidence: 0.5,
                    Reason: item.ExistingActorId is > 0 ? "已匹配库内演员" : "AI 未明确排除，建议人工确认"));
            }
        }

        int keptCount = orderedDecisions.Count(d => d.Keep);
        int excludedCount = orderedDecisions.Count - keptCount;
        return new(cfg.Model, orderedDecisions.Count, keptCount, excludedCount, orderedDecisions, totalElapsedMs);
    }

    public async Task<AiCandidatePickResult?> TryPickBestCandidateIndexAsync(
        string queryCode,
        string? fileName,
        int durationSeconds,
        IReadOnlyList<MetadataSearchResult> candidates,
        CancellationToken cancellationToken = default)
    {
        if (candidates is null || candidates.Count < 2) return null;
        try
        {
            AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
                await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
            if (!IsConfigured(cfg) || !cfg.PreferForCandidateMatch) return null;

            MetadataSearchResult[] slice = candidates.Take(8).ToArray();
            string candSignature = string.Join("|", slice.Select((c, i) => $"{i}:{c.Provider}:{c.Code}:{c.Title}:{c.ReleaseDate}"));
            string key = $"pick-candidate:v1:{queryCode}:{fileName}:{durationSeconds}:{cfg.Model}:{AiResultCache.Hash(candSignature)}";
            AiCandidatePickResult? cached = await cache.ReadAsync<AiCandidatePickResult>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null && cached.Index >= 0 && cached.Index < slice.Length)
            {
                usageStats?.RecordCacheHit("candidate_pick");
                return cached;
            }

            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
            string lines = string.Join("\n", slice.Select((c, i) =>
                $"[{i}] source={c.Source ?? c.Provider}, code={c.Code}, date={c.ReleaseDate ?? ""}, title={c.Title ?? ""}"));
            string systemPrompt = """
                Choose the single best matching candidate index for the local video file.
                Reply strictly with valid JSON: {"bestIndex":0,"confidence":0.0,"reason":"short Chinese reason"}.
                If none is clearly better, set confidence < 0.65.
                """;
            string userPrompt = $"Query code: {queryCode}\nLocal filename: {fileName}\nDuration seconds: {durationSeconds}\nCandidates:\n{lines}";

            AiCallResult call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                userPrompt,
                images: null,
                allowWebSearch: false,
                timeoutOverrideSeconds: Math.Min(cfg.TimeoutSeconds, 15),
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Low,
                feature: "candidate_pick").ConfigureAwait(false);
            if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText)) return null;

            using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("bestIndex", out JsonElement idxEl) || !idxEl.TryGetInt32(out int bestIndex))
                return null;
            if (bestIndex < 0 || bestIndex >= slice.Length) return null;

            double confidence = Math.Clamp(TryGetDouble(doc.RootElement, "confidence"), 0, 1);
            if (confidence < 0.65) return null;

            string reason = CleanText(TryGetString(doc.RootElement, "reason"));
            if (string.IsNullOrWhiteSpace(reason)) reason = "AI 语义比对最匹配";
            var picked = new AiCandidatePickResult(bestIndex, reason);
            await cache.WriteAsync(key, picked, cancellationToken).ConfigureAwait(false);
            return picked;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<AiNaturalSearchParseResultDto> ParseNaturalSearchAsync(
        string? query,
        CancellationToken cancellationToken = default)
    {
        string trimmed = CleanText(query);
        if (string.IsNullOrWhiteSpace(trimmed))
            return new("", "", null, "", [], false, false, null, 0);

        AiProviderSettingsDto cfg = MetadataProviderSettingsService.NormalizeAiProvider(
            await settingsService.ReadAiProviderAsync().ConfigureAwait(false));
        if (!IsConfigured(cfg))
        {
            return new(
                trimmed,
                trimmed,
                null,
                "AI 未启用或未完整配置，已使用普通关键词搜索。",
                [],
                UsedAi: false,
                FromCache: false,
                Model: null,
                ElapsedMs: 0);
        }

        try
        {
            List<(long Id, string Name, string CategoryName)> availableTags = await LoadCustomTagsAsync(cancellationToken).ConfigureAwait(false);
            List<string> libraries = await LoadLibraryNamesAsync(cancellationToken).ConfigureAwait(false);
            string tagInventory = string.Join(", ", availableTags.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(150));
            string libraryInventory = string.Join(", ", libraries.Take(50));
            string cacheKey = $"nl-search:v1:{trimmed}:{cfg.Model}:{AiResultCache.Hash(tagInventory + "|" + libraryInventory)}";

            CachedNaturalSearchPayload? cached = await cache.ReadAsync<CachedNaturalSearchPayload>(cacheKey, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                usageStats?.RecordCacheHit("natural_search");
                return new(
                    trimmed,
                    cached.StructuredQuery,
                    cached.Sort,
                    cached.Explanation,
                    cached.Chips,
                    cached.UsedAi,
                    FromCache: true,
                    Model: cfg.Model,
                    ElapsedMs: 0);
            }

            ProviderNetworkSettingsDto network = await settingsService.ReadNetworkAsync().ConfigureAwait(false);
            string systemPrompt = """
                Convert a natural-language movie library search query into structured search filters.
                Reply strictly with valid JSON matching this schema:
                {
                  "yearOp": ">=|<=|>|<|=|null",
                  "year": 2023,
                  "ratingOp": ">=|<=|>|<|=|null",
                  "rating": 4,
                  "unrated": false,
                  "favorite": null,
                  "watched": null,
                  "actors": ["string"],
                  "directors": ["string"],
                  "tags": ["string"],
                  "studios": ["string"],
                  "series": ["string"],
                  "codes": ["string"],
                  "libraries": ["string"],
                  "keywords": ["string"],
                  "sort": "newest:desc|newest:asc|release:desc|release:asc|rating:desc|rating:asc|played:desc|size:desc|code:asc|title:asc|null",
                  "explanation": "string (concise Chinese summary)"
                }
                Rules:
                - Prefer exact tag names from AvailableTags when the user mentions a matching concept.
                - Put general hints like resolution/subtitles (e.g. 4K, 中字) into "keywords" only when not already in AvailableTags.
                - Use numeric "rating" 1..5 (e.g. 高分 -> ratingOp ">=", rating 4). Use "year" 1950..2100.
                - Set unrequested booleans to null and arrays to [].
                """;
            string userPrompt = $$"""
                User query: {{trimmed}}
                AvailableTags: {{(string.IsNullOrWhiteSpace(tagInventory) ? "(none)" : tagInventory)}}
                AvailableLibraries: {{(string.IsNullOrWhiteSpace(libraryInventory) ? "(none)" : libraryInventory)}}
                """;

            AiCallResult call = await client.CompleteJsonAsync(
                cfg,
                network,
                systemPrompt,
                userPrompt,
                images: null,
                allowWebSearch: false,
                timeoutOverrideSeconds: Math.Clamp(cfg.TimeoutSeconds, 30, 90),
                cancellationToken: cancellationToken,
                taskTier: AiReasoningTaskTier.Low,
                feature: "natural_search").ConfigureAwait(false);

            if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
            {
                string reason = SanitizeBriefError(call.ErrorMessage, "响应为空");
                return BuildLocalFallbackSearchResult(trimmed, $"AI 解析暂不可用（{reason}）", cfg.Model, call.ElapsedMs);
            }

            CachedNaturalSearchPayload? built = BuildNaturalSearchPayload(call.JsonText, trimmed);
            if (built is null)
            {
                return BuildLocalFallbackSearchResult(trimmed, "AI 未返回可解析的筛选结构", cfg.Model, call.ElapsedMs);
            }

            await cache.WriteAsync(cacheKey, built, cancellationToken).ConfigureAwait(false);
            return new(
                trimmed,
                built.StructuredQuery,
                built.Sort,
                built.Explanation,
                built.Chips,
                built.UsedAi,
                FromCache: false,
                Model: cfg.Model,
                ElapsedMs: call.ElapsedMs);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildLocalFallbackSearchResult(trimmed, SanitizeBriefError(ex.Message, "请求异常"), cfg.Model, 0);
        }
    }

    private static AiNaturalSearchParseResultDto BuildLocalFallbackSearchResult(
        string originalQuery,
        string reason,
        string? model,
        long elapsedMs)
    {
        SearchCriteria localCriteria = SearchQueryParser.Parse(originalQuery);
        IReadOnlyList<AiNaturalSearchChipDto> localChips = SearchQueryParser.DescribeParsedChips(localCriteria);
        if (localChips.Count > 0)
        {
            return new(
                originalQuery,
                originalQuery,
                null,
                $"{reason}，已使用本地规则解析出 {localChips.Count} 项条件。",
                localChips,
                UsedAi: false,
                FromCache: false,
                Model: model,
                ElapsedMs: elapsedMs);
        }
        return new(
            originalQuery,
            originalQuery,
            null,
            $"{reason}，已回退普通关键词搜索。",
            [],
            UsedAi: false,
            FromCache: false,
            Model: model,
            ElapsedMs: elapsedMs);
    }

    private static string SanitizeBriefError(string? raw, string fallback)
    {
        string text = CleanText(ProviderSecretRedactor.Redact(raw ?? string.Empty));
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 80 ? text[..80].TrimEnd() + "…" : text;
    }

    private static AiImageInput EncodeImageForVision(string path)
    {
        if (!File.Exists(path))
            throw new KeyNotFoundException($"图片文件不存在：{path}");
        using SKBitmap? decoded = SKBitmap.Decode(path);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
            throw new InvalidDataException($"无法解码图片文件：{path}");

        const int maxDim = 1024;
        int targetW = decoded.Width;
        int targetH = decoded.Height;
        if (Math.Max(decoded.Width, decoded.Height) > maxDim)
        {
            double scale = maxDim / (double)Math.Max(decoded.Width, decoded.Height);
            targetW = Math.Max(1, (int)Math.Round(decoded.Width * scale));
            targetH = Math.Max(1, (int)Math.Round(decoded.Height * scale));
        }

        using SKBitmap resized = targetW == decoded.Width && targetH == decoded.Height
            ? decoded
            : decoded.Resize(new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear))
              ?? throw new InvalidOperationException("缩放图片失败。");
        using SKImage img = SKImage.FromBitmap(resized);
        using SKData encoded = img.Encode(SKEncodedImageFormat.Jpeg, 80);
        return new AiImageInput("image/jpeg", Convert.ToBase64String(encoded.ToArray()));
    }

    private async Task<MovieSnapshot> LoadMovieSnapshotAsync(long movieId, CancellationToken ct)
    {
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(m.Code,''), COALESCE(m.Title,''), COALESCE(m.OriginalTitle,''),
                   COALESCE(m.ReleaseDate,''), COALESCE(m.Description,''), COALESCE(m.DurationSeconds,0),
                   COALESCE((SELECT mf.Id FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1), 0),
                   COALESCE((SELECT mf.FileName FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1), ''),
                   COALESCE((SELECT mf.FilePath FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1), ''),
                   COALESCE((SELECT l.LibraryType FROM MediaFiles mf JOIN Libraries l ON l.Id=mf.LibraryId WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1), 'Standard')
              FROM Movies m
             WHERE m.Id=$id
            """;
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
            throw new KeyNotFoundException("影片不存在。");

        string code = r.GetString(0).Trim();
        string title = r.GetString(1).Trim();
        string originalTitle = r.GetString(2).Trim();
        string releaseDate = r.GetString(3).Trim();
        string description = r.GetString(4).Trim();
        int durationSeconds = r.GetInt32(5);
        long rawMediaId = r.GetInt64(6);
        string primaryFileName = r.GetString(7).Trim();
        string primaryFilePath = r.GetString(8).Trim();
        string libraryType = r.GetString(9).Trim();
        await r.DisposeAsync().ConfigureAwait(false);

        string studio = await ReadFirstScalarTextAsync(conn,
            "SELECT e.Name FROM Studios e JOIN MovieStudios r ON r.StudioId=e.Id WHERE r.MovieId=$id ORDER BY CASE WHEN r.RelationType='Studio' THEN 0 ELSE 1 END, e.Name LIMIT 1", movieId, ct).ConfigureAwait(false) ?? "";
        string director = await ReadFirstScalarTextAsync(conn,
            "SELECT e.Name FROM Directors e JOIN MovieDirectors r ON r.DirectorId=e.Id WHERE r.MovieId=$id ORDER BY e.Name LIMIT 1", movieId, ct).ConfigureAwait(false) ?? "";
        string series = await ReadFirstScalarTextAsync(conn,
            "SELECT e.Name FROM Series e JOIN MovieSeries r ON r.SeriesId=e.Id WHERE r.MovieId=$id ORDER BY r.SortOrder, e.Name LIMIT 1", movieId, ct).ConfigureAwait(false) ?? "";

        var actors = new List<string>();
        var actorProfiles = new List<(string Name, string? Alias)>();
        await using (var aCmd = conn.CreateCommand())
        {
            aCmd.CommandText = "SELECT e.Name, COALESCE(e.Alias,'') FROM Actors e JOIN MovieActors r ON r.ActorId=e.Id WHERE r.MovieId=$id ORDER BY r.SortOrder, e.Id";
            aCmd.Parameters.AddWithValueSafe("$id", movieId);
            await using var aReader = await aCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await aReader.ReadAsync(ct).ConfigureAwait(false))
            {
                string actorName = aReader.GetString(0).Trim();
                actors.Add(actorName);
                string alias = aReader.GetString(1).Trim();
                actorProfiles.Add((actorName, alias.Length == 0 ? null : alias));
            }
        }

        var tagIds = new List<long>();
        await using (var tCmd = conn.CreateCommand())
        {
            tCmd.CommandText = "SELECT TagId FROM MovieTags WHERE MovieId=$id";
            tCmd.Parameters.AddWithValueSafe("$id", movieId);
            await using var tReader = await tCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await tReader.ReadAsync(ct).ConfigureAwait(false))
                tagIds.Add(tReader.GetInt64(0));
        }

        string? folderName = string.IsNullOrWhiteSpace(primaryFilePath) ? null : Path.GetFileName(Path.GetDirectoryName(primaryFilePath));
        return new(
            code,
            title,
            originalTitle,
            releaseDate,
            studio,
            director,
            series,
            description,
            durationSeconds,
            rawMediaId > 0 ? rawMediaId : null,
            primaryFileName,
            folderName,
            string.Equals(libraryType, "Imported", StringComparison.OrdinalIgnoreCase),
            actors,
            tagIds,
            ActorProfiles: actorProfiles);
    }

    private async Task<List<(long Id, string Name, string CategoryName)>> LoadCustomTagsAsync(CancellationToken ct)
    {
        var list = new List<(long, string, string)>();
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.Id, t.Name, COALESCE(c.Name, '自定义')
              FROM Tags t
              LEFT JOIN TagCategories c ON c.Id=t.CategoryId
             WHERE t.Source IN ('User','LegacyLabel')
               AND t.Name NOT IN ('五星','四星','三星','二星','一星','已收藏','我的收藏','新加入')
             ORDER BY COALESCE(c.SortOrder, 999), t.Name
             LIMIT 250
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add((r.GetInt64(0), r.GetString(1).Trim(), r.GetString(2).Trim()));
        return list;
    }

    private async Task<List<string>> LoadLibraryNamesAsync(CancellationToken ct)
    {
        var list = new List<string>();
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Name FROM Libraries WHERE COALESCE(Name,'')<>'' ORDER BY Name LIMIT 50";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(r.GetString(0).Trim());
        return list;
    }

    private async Task<int> ReadMaxTitleWidthAsync(CancellationToken ct)
    {
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        string? raw = await ReadFirstScalarTextAsync(conn, "SELECT ValueJson FROM AppSettings WHERE Key='rename.settings'", null, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return 40;
        try
        {
            RenameSettingsDto? dto = JsonSerializer.Deserialize<RenameSettingsDto>(raw, JsonOptions);
            return dto?.MaxTitleWidth ?? 40;
        }
        catch (JsonException)
        {
            return 40;
        }
    }

    private async Task<int> AddCustomTagsToMovieAsync(long movieId, long[] tagIds, CancellationToken ct)
    {
        int added = 0;
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await SqlitePriority.ConfigureConnectionAsync(conn, SqliteOpenMode.ReadWrite, ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (long tagId in tagIds)
        {
            await using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT Name FROM Tags WHERE Id=$id";
            checkCmd.Parameters.AddWithValueSafe("$id", tagId);
            string? tagName = Convert.ToString(await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            if (string.IsNullOrWhiteSpace(tagName)
                || RatingAndSystemTagNames.Contains(tagName.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            await using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText = "INSERT OR IGNORE INTO MovieTags(MovieId, TagId, CreatedAt) VALUES($m, $t, $at)";
            insCmd.Parameters.AddWithValueSafe("$m", movieId);
            insCmd.Parameters.AddWithValueSafe("$t", tagId);
            insCmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            added += await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (added > 0)
        {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        return added;
    }

    private async Task<long?> ReadPrimaryMediaFileIdAsync(long movieId, CancellationToken ct)
    {
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id FROM MediaFiles WHERE MovieId=$m AND MediaType='Video' ORDER BY IsPrimary DESC, Id LIMIT 1";
        cmd.Parameters.AddWithValueSafe("$m", movieId);
        object? raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return raw is null or DBNull ? null : Convert.ToInt64(raw);
    }

    private async Task<(string FileName, int DurationSeconds, int Width, int Height, List<string> Paths)> LoadMovieVisionInputsAsync(
        long movieId,
        long[] imageIds,
        CancellationToken ct)
    {
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        await using var mCmd = conn.CreateCommand();
        mCmd.CommandText = """
            SELECT COALESCE((SELECT mf.FileName FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1),''),
                   COALESCE(m.DurationSeconds,0),
                   COALESCE((SELECT mf.ResolutionWidth FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1),0),
                   COALESCE((SELECT mf.ResolutionHeight FROM MediaFiles mf WHERE mf.MovieId=m.Id AND mf.MediaType='Video' ORDER BY mf.IsPrimary DESC, mf.Id LIMIT 1),0)
              FROM Movies m WHERE m.Id=$m
            """;
        mCmd.Parameters.AddWithValueSafe("$m", movieId);
        await using var mr = await mCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await mr.ReadAsync(ct).ConfigureAwait(false))
            throw new KeyNotFoundException("影片不存在。");
        string fileName = mr.GetString(0).Trim();
        int duration = mr.GetInt32(1);
        int width = mr.GetInt32(2);
        int height = mr.GetInt32(3);
        await mr.DisposeAsync().ConfigureAwait(false);

        var pathById = new Dictionary<long, string>();
        await using (var iCmd = conn.CreateCommand())
        {
            iCmd.CommandText = "SELECT Id, COALESCE(FilePath,'') FROM Images WHERE MovieId=$m AND Id IN (SELECT value FROM json_each($ids))";
            iCmd.Parameters.AddWithValueSafe("$m", movieId);
            iCmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(imageIds));
            await using var ir = await iCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await ir.ReadAsync(ct).ConfigureAwait(false))
                pathById[ir.GetInt64(0)] = ir.GetString(1);
        }

        var paths = new List<string>(imageIds.Length);
        foreach (long id in imageIds)
        {
            if (!pathById.TryGetValue(id, out string? p) || string.IsNullOrWhiteSpace(p))
                throw new ArgumentException($"所选图片 #{id} 不属于当前影片或缺少文件路径。");
            paths.Add(p);
        }
        return (fileName, duration, width, height, paths);
    }

    private async Task<List<AiActorDuplicateItemDto>> LoadAllActorsForDuplicateScanAsync(string? query, CancellationToken ct)
    {
        var list = new List<AiActorDuplicateItemDto>();
        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        bool hasBirthDate = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "BirthDate", ct).ConfigureAwait(false);
        bool hasGender = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Gender", ct).ConfigureAwait(false);
        string birthExpr = hasBirthDate ? "a.BirthDate" : "NULL";
        string genderExpr = hasGender ? "a.Gender" : "NULL";
        await using var cmd = conn.CreateCommand();
        string filter = string.IsNullOrWhiteSpace(query)
            ? "WHERE a.Id > 0"
            : "WHERE a.Id > 0 AND (a.Name LIKE $like OR COALESCE(a.Alias,'') LIKE $like)";
        cmd.CommandText = $"""
            SELECT a.Id, a.Name, a.Alias, COUNT(ma.MovieId) AS MovieCount, {birthExpr}, {genderExpr}
              FROM Actors a
              LEFT JOIN MovieActors ma ON ma.ActorId=a.Id
              {filter}
             GROUP BY a.Id, a.Name, a.Alias
             ORDER BY MovieCount DESC, a.Name
            """;
        if (!string.IsNullOrWhiteSpace(query))
            cmd.Parameters.AddWithValueSafe("$like", $"%{query.Trim()}%");
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            long id = r.GetInt64(0);
            string name = r.GetString(1).Trim();
            string? alias = r.IsDBNull(2) ? null : r.GetString(2).Trim();
            long movieCount = r.GetInt64(3);
            string? rawBirth = r.IsDBNull(4) ? null : r.GetString(4).Trim();
            object? rawGender = r.IsDBNull(5) ? null : r.GetValue(5);
            string? validBirth = ActorProfileService.IsValidStoredDate(rawBirth)
                ? ActorProfileService.NormalizeDate(rawBirth) ?? rawBirth
                : null;
            bool isMale = ActorNameSanitizer.IsMaleActor(rawGender, alias);
            bool hasConfirmedIdentity = !string.IsNullOrWhiteSpace(validBirth)
                || (!string.IsNullOrWhiteSpace(alias) && ActorCatalogService.SplitAliases(alias).Any(a => !ActorNameSanitizer.IsGenericShortAliasToken(a)));
            bool skipAmateur = ActorNameSanitizer.IsAmateurPersonaName(name)
                && !(ActorNameSanitizer.IsHonorificAmateurHandle(name) && hasConfirmedIdentity);
            if (isMale
                || ActorNameSanitizer.IsDirtyUiActorName(name)
                || skipAmateur
                || ActorNameSanitizer.IsUltraShortGenericName(name)
                || (ActorNameSanitizer.IsShortPureKanaName(name) && string.IsNullOrWhiteSpace(validBirth)))
                continue;
            list.Add(new(id, name, alias, movieCount, validBirth));
        }
        return list;
    }

    private static List<AiActorDuplicateItemDto> ClusterActorsForDuplicateScan(IReadOnlyList<AiActorDuplicateItemDto> actors)
    {
        if (actors.Count <= 2)
            return actors.ToList();

        int n = actors.Count;
        int[] parent = Enumerable.Range(0, n).ToArray();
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

        var tokenOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++)
        {
            AiActorDuplicateItemDto actor = actors[i];
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectKeys(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                foreach (string part in raw.Split([',', '，', '/', '|', '、', '(', ')', '（', '）'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string norm = new string(part.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                    if (norm.Length >= 2)
                    {
                        keys.Add($"eq:{norm}");
                        // 2-char prefix helps group CJK variants sharing a surname/kanji stem.
                        if (norm[0] > 127)
                            keys.Add($"p2:{norm[..2]}");
                        else if (norm.Length >= 3)
                            keys.Add($"p3:{norm[..3]}");
                    }
                    foreach (string word in part.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        string wNorm = new string(word.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                        if (wNorm.Length >= 3) keys.Add($"w:{wNorm}");
                    }
                }
            }

            CollectKeys(actor.Name);
            CollectKeys(actor.Alias);
            foreach (string key in keys)
            {
                if (tokenOwner.TryGetValue(key, out int existing))
                    Union(existing, i);
                else
                    tokenOwner[key] = i;
            }
        }

        var clusters = new Dictionary<int, List<AiActorDuplicateItemDto>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!clusters.TryGetValue(root, out List<AiActorDuplicateItemDto>? list))
            {
                list = [];
                clusters[root] = list;
            }
            list.Add(actors[i]);
        }

        var ordered = new List<AiActorDuplicateItemDto>(n);
        foreach (List<AiActorDuplicateItemDto> group in clusters.Values
            .Where(g => g.Count > 1)
            .OrderByDescending(g => g.Max(a => a.MovieCount))
            .ThenByDescending(g => g.Count)
            .ThenBy(g => g[0].Name, StringComparer.OrdinalIgnoreCase))
        {
            ordered.AddRange(group.OrderByDescending(a => a.MovieCount).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase));
        }

        foreach (List<AiActorDuplicateItemDto> single in clusters.Values
            .Where(g => g.Count == 1)
            .OrderBy(g => g[0].Name, StringComparer.OrdinalIgnoreCase))
        {
            ordered.Add(single[0]);
        }

        return ordered;
    }

    private async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await SqlitePriority.ConfigureConnectionAsync(conn, SqliteOpenMode.ReadOnly, ct).ConfigureAwait(false);
        return conn;
    }

    private static async Task<string?> ReadFirstScalarTextAsync(SqliteConnection conn, string sql, long? movieId, CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            if (movieId.HasValue) cmd.Parameters.AddWithValueSafe("$id", movieId.Value);
            return (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static AiEnrichFieldDto BuildField(string key, string label, string current, string suggested, bool allowDefaultSelect = true)
    {
        bool isMissing = string.IsNullOrWhiteSpace(current);
        return new(key, label, current, suggested, isMissing, allowDefaultSelect && isMissing && !string.IsNullOrWhiteSpace(suggested));
    }

    private static string SanitizeAiStem(string? raw, string? extension)
    {
        string value = CleanText(raw);
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        value = Path.GetFileName(value.Trim());
        if (!string.IsNullOrWhiteSpace(extension) && value.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            value = value[..^extension.Length];
        return UncodedTitleCleaner.SanitizeFileNameChars(value).Trim().Trim('.');
    }

    private static string CleanSuggestedCode(string? raw)
    {
        string text = CleanText(raw).ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(text) || text is "NONE" or "N/A" or "UNKNOWN" or "NULL")
            return string.Empty;
        return text.Length > 48 ? text[..48] : text;
    }

    private static string NormalizeIsoDate(string? raw)
    {
        string text = CleanText(raw);
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly exact))
            return exact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return string.Empty;
    }

    private static string CleanText(string? value) => (value ?? string.Empty).Trim();
    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsValidHttpUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw)
        && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri)
        && uri.Scheme is "http" or "https";

    private static string? ValidateOptionalHttpUrl(string? raw) =>
        IsValidHttpUrl(raw) ? raw!.Trim() : null;

    private static bool? TryGetBool(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool parsed))
            return parsed;
        return null;
    }

    private static CachedNaturalSearchPayload? BuildNaturalSearchPayload(string jsonText, string fallbackQuery)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var tokens = new List<string>();
        var chips = new List<AiNaturalSearchChipDto>();

        bool? favorite = TryGetBool(root, "favorite");
        if (favorite == true) { tokens.Add("已收藏"); chips.Add(new("已收藏", "已收藏")); }
        else if (favorite == false) { tokens.Add("未收藏"); chips.Add(new("未收藏", "未收藏")); }

        bool? watched = TryGetBool(root, "watched");
        if (watched == true) { tokens.Add("已观看"); chips.Add(new("已观看", "已观看")); }
        else if (watched == false) { tokens.Add("未观看"); chips.Add(new("未观看", "未观看")); }

        if (TryGetBool(root, "unrated") == true)
        {
            tokens.Add("未评分");
            chips.Add(new("未评分", "未评分"));
        }

        int? year = TryGetInt(root, "year");
        if (year is >= 1950 and <= 2100)
        {
            string op = WhitelistSearchOp(TryGetString(root, "yearOp"));
            string token = $"年份{op}{year.Value}";
            tokens.Add(token);
            chips.Add(new($"年份 {op} {year.Value}", token));
        }

        double rating = TryGetDouble(root, "rating");
        if (rating is >= 1 and <= 5)
        {
            string op = WhitelistSearchOp(TryGetString(root, "ratingOp"));
            string ratingStr = rating % 1 == 0
                ? ((int)rating).ToString(CultureInfo.InvariantCulture)
                : rating.ToString("0.#", CultureInfo.InvariantCulture);
            string token = $"评分{op}{ratingStr}";
            tokens.Add(token);
            chips.Add(new($"评分 {op} {ratingStr}", token));
        }

        void AppendFieldTokens(string jsonProp, string queryPrefix, string chipPrefix)
        {
            foreach (string rawVal in ReadStringArray(root, jsonProp))
            {
                string val = SanitizeSearchValue(rawVal);
                if (string.IsNullOrWhiteSpace(val)) continue;
                string token = $"{queryPrefix}:{QuoteSearchValueIfNeeded(val)}";
                tokens.Add(token);
                chips.Add(new($"{chipPrefix}: {val}", token));
            }
        }

        AppendFieldTokens("codes", "番号", "番号");
        AppendFieldTokens("actors", "演员", "演员");
        AppendFieldTokens("directors", "导演", "导演");
        AppendFieldTokens("tags", "标签", "标签");
        AppendFieldTokens("studios", "厂商", "厂商");
        AppendFieldTokens("series", "系列", "系列");
        AppendFieldTokens("libraries", "媒体库", "媒体库");

        foreach (string rawKw in ReadStringArray(root, "keywords"))
        {
            string kw = SanitizeSearchValue(rawKw);
            if (string.IsNullOrWhiteSpace(kw)) continue;
            string token = QuoteSearchValueIfNeeded(kw);
            tokens.Add(token);
            chips.Add(new($"关键词: {kw}", token));
        }

        string? sort = WhitelistSearchSort(TryGetString(root, "sort"));
        if (tokens.Count == 0 && string.IsNullOrWhiteSpace(sort))
        {
            return new(fallbackQuery, null, "未识别出额外结构化条件，已使用普通关键词搜索。", [], false);
        }

        string structured = string.Join(" ", tokens);
        _ = SearchQueryParser.Parse(structured);
        string explanation = CleanText(TryGetString(root, "explanation"));
        if (string.IsNullOrWhiteSpace(explanation))
            explanation = chips.Count > 0 ? $"已解析为 {chips.Count} 个筛选条件" : "已应用排序偏好";
        return new(structured, sort, explanation, chips, true);
    }

    private static string WhitelistSearchOp(string? raw) => (raw ?? string.Empty).Trim() switch
    {
        ">=" => ">=",
        "<=" => "<=",
        ">" => ">",
        "<" => "<",
        _ => "=",
    };

    private static string? WhitelistSearchSort(string? raw)
    {
        string value = CleanText(raw).ToLowerInvariant();
        return value switch
        {
            "newest:desc" or "newest:asc" or "played:desc" or "played:asc"
                or "release:desc" or "release:asc" or "rating:desc" or "rating:asc"
                or "size:desc" or "size:asc" or "code:asc" or "code:desc"
                or "title:asc" or "title:desc" => value,
            _ => null,
        };
    }

    private static string SanitizeSearchValue(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsControl(ch) || ch == '"') continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static string QuoteSearchValueIfNeeded(string value) =>
        value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num)) return num;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        return null;
    }

    private static double TryGetDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double num)) return num;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;
        return 0;
    }

    private static string[] ReadStringArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
            return [];
        return el.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static CachedMovieEnrichPayload ParseMovieEnrichPayload(string jsonText, IReadOnlyList<AiSourceCitation> citations)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        JsonElement root = doc.RootElement;
        var combinedSources = new List<AiSourceCitation>(citations);
        if (root.TryGetProperty("sources", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in srcEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    AiProviderClient.AddValidCitation(combinedSources, null, item.GetString());
                else if (item.ValueKind == JsonValueKind.Object)
                    AiProviderClient.AddValidCitation(combinedSources, TryGetString(item, "title"), TryGetString(item, "url"));
            }
        }
        return new(
            TryGetString(root, "code"),
            TryGetString(root, "title"),
            TryGetString(root, "originalTitle"),
            TryGetString(root, "releaseDate"),
            TryGetString(root, "studio"),
            TryGetString(root, "director"),
            TryGetString(root, "series"),
            TryGetString(root, "description"),
            ReadStringArray(root, "actors"),
            ReadStringArray(root, "suggestedTags"),
            TryGetString(root, "suggestedShortStem"),
            TryGetDouble(root, "confidence"),
            TryGetString(root, "notes"),
            combinedSources);
    }

    private static CachedWebEnrichPayload? ParseWebEnrichPayload(string jsonText, IReadOnlyList<AiSourceCitation> citations)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        var combinedSources = new List<AiSourceCitation>(citations);
        if (root.TryGetProperty("sources", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in srcEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    AiProviderClient.AddValidCitation(combinedSources, null, item.GetString());
                else if (item.ValueKind == JsonValueKind.Object)
                    AiProviderClient.AddValidCitation(combinedSources, TryGetString(item, "title"), TryGetString(item, "url"));
            }
        }
        string? url = ValidateOptionalHttpUrl(TryGetString(root, "sourceUrl"))
            ?? combinedSources.FirstOrDefault()?.Url;
        return new(
            TryGetString(root, "code"),
            TryGetString(root, "title"),
            TryGetString(root, "originalTitle"),
            TryGetString(root, "description"),
            TryGetString(root, "releaseDate"),
            TryGetString(root, "director"),
            TryGetString(root, "studio"),
            TryGetString(root, "series"),
            ReadStringArray(root, "actors"),
            ReadStringArray(root, "genres"),
            Math.Clamp(TryGetDouble(root, "confidence"), 0, 1),
            url,
            combinedSources);
    }

    private static CachedActorProfilePayload? ParseActorProfilePayload(string jsonText, IReadOnlyList<AiSourceCitation> citations)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? sourceUrl = ValidateOptionalHttpUrl(TryGetString(root, "sourceUrl"))
            ?? citations.FirstOrDefault()?.Url;
        return new(
            TryGetString(root, "matchedName"),
            TryGetString(root, "birthDate"),
            TryGetInt(root, "heightCm"),
            TryGetString(root, "cup"),
            TryGetString(root, "birthPlace"),
            TryGetString(root, "activityPeriod"),
            TryGetString(root, "description"),
            ReadStringArray(root, "aliases"),
            TryGetString(root, "measurements"),
            TryGetString(root, "bloodType"),
            TryGetString(root, "debutDate"),
            sourceUrl,
            TryGetDouble(root, "confidence"));
    }

    private async Task<IReadOnlyList<CachedImageCandidate>> DiscoverGroundedImagesAsync(
        string? normalizedCode,
        IReadOnlyList<AiSourceCitation> sources,
        ProviderNetworkSettingsDto network,
        CancellationToken cancellationToken)
    {
        if (freeWebClient is null) return [];

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(TimeSpan.FromSeconds(25));
        CancellationToken imgCt = budgetCts.Token;

        var collected = new List<CachedImageCandidate>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int posterCount = 0;
        int fanartCount = 0;
        int previewCount = 0;

        void TryAddImage(string type, string? url, string sourceUrl)
        {
            if (collected.Count >= 12 || !IsPublicHttpUrl(url)) return;
            string cleanUrl = url!.Trim();
            if (!seenUrls.Add(cleanUrl)) return;
            if (type == "Poster")
            {
                if (posterCount >= 2) return;
                posterCount++;
            }
            else if (type == "Fanart")
            {
                if (fanartCount >= 2) return;
                fanartCount++;
            }
            else if (type == "Preview")
            {
                if (previewCount >= 8) return;
                previewCount++;
            }
            else return;
            collected.Add(new(type, cleanUrl, IsPublicHttpUrl(sourceUrl) ? sourceUrl.Trim() : cleanUrl));
        }

        void CollectFromExtracted(Crawl4AiExtractedMovie? data, string sourceUrl)
        {
            if (data is null) return;
            TryAddImage("Poster", data.PosterUrl, sourceUrl);
            TryAddImage("Fanart", data.FanartUrl, sourceUrl);
            foreach (string pv in data.PreviewUrls ?? [])
            {
                TryAddImage("Preview", pv, sourceUrl);
                if (previewCount >= 8) break;
            }
        }

        try
        {
            string cleanCode = CleanText(normalizedCode);
            AiSourceCitation[] distinctCitations = sources
                .Where(s => IsPublicHttpUrl(s.Url))
                .DistinctBy(s => s.Url, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
            foreach (AiSourceCitation[] batch in distinctCitations.Chunk(3))
            {
                if (imgCt.IsCancellationRequested || collected.Count >= 12) break;
                FreeHtmlPageOutcome?[] batchOutcomes = await Task.WhenAll(batch.Select(async cite =>
                {
                    try
                    {
                        return await freeWebClient.FetchAndParseHtmlPageAsync(
                            cite.Url,
                            cleanCode,
                            network,
                            imgCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        return (FreeHtmlPageOutcome?)null;
                    }
                })).ConfigureAwait(false);

                for (int i = 0; i < batch.Length; i++)
                {
                    FreeHtmlPageOutcome? outcome = batchOutcomes[i];
                    if (outcome is not null && outcome.Status == FreeHtmlPageStatus.Ok && outcome.Data is not null)
                        CollectFromExtracted(outcome.Data, batch[i].Url);
                }
            }

            if (!string.IsNullOrWhiteSpace(cleanCode)
                && !imgCt.IsCancellationRequested
                && (posterCount == 0 || fanartCount == 0 || previewCount < 4))
            {
                var wanted = new HashSet<string>(["Poster", "Fanart", "Preview"], StringComparer.OrdinalIgnoreCase);
                await freeWebClient.TryDirectLookupAsync(
                    cleanCode,
                    wanted,
                    network,
                    hit =>
                    {
                        CollectFromExtracted(hit.Data, hit.SourceUrl);
                        return Task.FromResult(!(posterCount > 0 && fanartCount > 0 && previewCount >= 4));
                    },
                    null,
                    imgCt).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(cleanCode)
                && !imgCt.IsCancellationRequested
                && (posterCount == 0 || fanartCount == 0 || previewCount < 4))
            {
                var wanted = new HashSet<string>(["Poster", "Fanart", "Preview"], StringComparer.OrdinalIgnoreCase);
                Crawl4AiSearchResult searchRes = await freeWebClient.SearchPublicWebAsync(
                    Crawl4AiWebEnrichService.BuildSearchQuery(cleanCode, wanted),
                    cleanCode,
                    wanted,
                    network,
                    null,
                    imgCt).ConfigureAwait(false);
                bool ambiguousShortCode = Crawl4AiWebEnrichService.IsAmbiguousShortCode(cleanCode);
                foreach (Crawl4AiSearchRow[] batch in searchRes.Rows.Take(6).Chunk(3))
                {
                    if (imgCt.IsCancellationRequested || (posterCount > 0 && fanartCount > 0 && previewCount >= 4))
                        break;
                    FreeHtmlPageOutcome?[] outcomes = await Task.WhenAll(batch.Select(async row =>
                    {
                        try
                        {
                            return await freeWebClient.FetchAndParseHtmlPageAsync(row.Url, cleanCode, network, imgCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            return (FreeHtmlPageOutcome?)null;
                        }
                    })).ConfigureAwait(false);
                    for (int i = 0; i < batch.Length; i++)
                    {
                        FreeHtmlPageOutcome? outcome = outcomes[i];
                        if (outcome is not null
                            && outcome.Status == FreeHtmlPageStatus.Ok
                            && outcome.Data is not null
                            && (!ambiguousShortCode
                                || outcome.HasMediaContext
                                || Crawl4AiWebEnrichService.IsKnownMediaMetadataHost(batch[i].Url)))
                        {
                            CollectFromExtracted(outcome.Data, batch[i].Url);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep partial image candidates if budget expires or remote host rejects.
        }

        return collected;
    }

    private async Task<MovieImageHealthSnapshot> LoadMovieImageHealthSnapshotAsync(long movieId, CancellationToken ct)
    {
        bool hasPoster = false;
        bool posterLocked = false;
        bool hasFanart = false;
        bool fanartLocked = false;
        int previewCount = 0;
        var recordedSourceUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var conn = await OpenReadOnlyAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ImageType, COALESCE(FilePath,''), COALESCE(SourceUrl,''),
                   COALESCE(IsLocked,0), COALESCE(Ownership,''), COALESCE(SourceProvider,'')
              FROM Images
             WHERE MovieId=$m AND ActorId IS NULL
               AND ImageType IN ('Poster','Fanart','Preview','GeneratedCard')
            """;
        cmd.Parameters.AddWithValueSafe("$m", movieId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            string type = r.GetString(0);
            string filePath = r.GetString(1);
            string srcUrl = r.GetString(2).Trim();
            bool isLockedFlag = r.GetInt64(3) == 1 || string.Equals(r.GetString(4), "User", StringComparison.OrdinalIgnoreCase);
            string srcProvider = r.GetString(5);
            bool exists = !string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath);
            if (!string.IsNullOrWhiteSpace(srcUrl))
                recordedSourceUrls.Add(srcUrl);

            if (type == "Poster")
            {
                if (exists) hasPoster = true;
                if (isLockedFlag) posterLocked = true;
            }
            else if (type == "Fanart")
            {
                if (exists) hasFanart = true;
                if (isLockedFlag) fanartLocked = true;
            }
            else if (type == "Preview")
            {
                if (exists) previewCount++;
            }
            else if (type == "GeneratedCard"
                && (isLockedFlag || srcProvider is "ManualDisplay" or "ManualCrop" or "LocalReplace"))
            {
                if (exists) hasPoster = true;
                posterLocked = true;
            }
        }
        return new(hasPoster, posterLocked, hasFanart, fanartLocked, previewCount, recordedSourceUrls);
    }

    private async Task<(int Downloaded, int Failed)> DownloadAndRegisterSelectedImagesAsync(
        long movieId,
        string code,
        string title,
        IReadOnlyList<AiImageApplyItem> items,
        CancellationToken ct)
    {
        if (imageDownload is null || pathResolver is null)
            return (0, 0);

        MovieImageHealthSnapshot imgState = await LoadMovieImageHealthSnapshotAsync(movieId, ct).ConfigureAwait(false);
        var filtered = new List<MetadataImage>();
        var refererByUrl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool addedPoster = false;
        bool addedFanart = false;

        foreach (AiImageApplyItem raw in items)
        {
            if (filtered.Count >= 12) break;
            if (!IsPublicHttpUrl(raw.Url)) continue;
            string cleanUrl = raw.Url.Trim();
            string? normType = raw.Type?.Trim() switch
            {
                string t when t.Equals("Poster", StringComparison.OrdinalIgnoreCase) => "Poster",
                string t when t.Equals("Fanart", StringComparison.OrdinalIgnoreCase) => "Fanart",
                string t when t.Equals("Preview", StringComparison.OrdinalIgnoreCase) => "Preview",
                _ => null,
            };
            if (normType is null) continue;
            if (normType == "Poster")
            {
                if (imgState.PosterLocked || addedPoster) continue;
                addedPoster = true;
            }
            else if (normType == "Fanart")
            {
                if (imgState.FanartLocked || addedFanart) continue;
                addedFanart = true;
            }
            if (!seen.Add($"{normType}|{cleanUrl}")) continue;

            filtered.Add(new(normType, cleanUrl, "AiWebEnrich"));
            if (!string.IsNullOrWhiteSpace(raw.SourceUrl) && IsPublicHttpUrl(raw.SourceUrl))
                refererByUrl[cleanUrl] = raw.SourceUrl.Trim();
        }

        if (filtered.Count == 0)
            return (0, 0);

        MetadataProviderContext ctx = await settingsService.ReadAllContextAsync(ct).ConfigureAwait(false);
        ImageDownloadOptions baseOptions = ImageDownloadService.OptionsForSource(ctx, "WebEnrich");
        int timeoutSeconds = Math.Clamp(ctx.AiProvider.TimeoutSeconds, 15, 60);
        var storageMovie = new MediaStorageMovie(movieId, code, title);

        ImageDownloadOptions ResolveOptionsForImage(MetadataImage img)
        {
            if (refererByUrl.TryGetValue(img.Url, out string? srcPage)
                && Uri.TryCreate(srcPage, UriKind.Absolute, out Uri? refUri)
                && Uri.TryCreate(img.Url, UriKind.Absolute, out Uri? imgUri))
            {
                Uri? knownRef = ImageDownloadService.RefererFor(imgUri, baseOptions);
                if (Crawl4AiWebEnrichService.HostsRelated(refUri.Host, imgUri.Host) || knownRef is null)
                {
                    return baseOptions with
                    {
                        RestrictedHost = imgUri.Host,
                        Referer = $"{refUri.Scheme}://{refUri.Host}/",
                    };
                }
            }
            return baseOptions;
        }

        MetadataImage[] replaceTargets = filtered.Where(i => i.Type is "Poster" or "Fanart").ToArray();
        MetadataImage[] previewTargets = filtered.Where(i => i.Type is not ("Poster" or "Fanart")).ToArray();

        var downloadedImages = new List<SavedImage>();
        var downloadFailures = new List<ImageDownloadFailure>();

        if (replaceTargets.Length > 0)
        {
            ImageDownloadBatchResult replaceBatch = await imageDownload.DownloadBatchAsync(
                pathResolver,
                storageMovie,
                replaceTargets,
                timeoutSeconds,
                overwriteExisting: true,
                ct,
                options: baseOptions,
                optionsForImage: ResolveOptionsForImage,
                network: ctx.NetworkSettings).ConfigureAwait(false);
            downloadedImages.AddRange(replaceBatch.Images);
            downloadFailures.AddRange(replaceBatch.Failures);
        }

        if (previewTargets.Length > 0)
        {
            ImageDownloadOptions previewBaseOptions = imgState.PreviewCount > 0
                ? baseOptions with { UniqueSuffix = $"ai-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}" }
                : baseOptions;
            ImageDownloadBatchResult previewBatch = await imageDownload.DownloadBatchAsync(
                pathResolver,
                storageMovie,
                previewTargets,
                timeoutSeconds,
                overwriteExisting: false,
                ct,
                options: previewBaseOptions,
                optionsForImage: img =>
                {
                    ImageDownloadOptions resolved = ResolveOptionsForImage(img);
                    return previewBaseOptions.UniqueSuffix is not null && resolved.UniqueSuffix is null
                        ? resolved with { UniqueSuffix = previewBaseOptions.UniqueSuffix }
                        : resolved;
                },
                network: ctx.NetworkSettings).ConfigureAwait(false);
            downloadedImages.AddRange(previewBatch.Images);
            downloadFailures.AddRange(previewBatch.Failures);
        }

        if (downloadedImages.Count == 0)
            return (0, downloadFailures.Count);

        string[] createdPaths = downloadedImages.Where(i => i.Created).Select(i => i.Path).ToArray();
        using IDisposable permit = await MediaMutationGuard.EnterAsync(databasePath, movieId, createdPaths, ct).ConfigureAwait(false);

        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await SqlitePriority.ConfigureConnectionAsync(conn, SqliteOpenMode.ReadWrite, ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        string now = DateTimeOffset.UtcNow.ToString("O");
        bool coverChanged = false;
        int registered = 0;

        foreach (SavedImage image in downloadedImages)
        {
            if (image.Type is "Poster" or "Fanart")
            {
                await using var lockCmd = conn.CreateCommand();
                lockCmd.Transaction = tx;
                lockCmd.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId=$m AND ActorId IS NULL AND ImageType=$t AND (IsLocked=1 OR Ownership='User')";
                lockCmd.Parameters.AddWithValueSafe("$m", movieId);
                lockCmd.Parameters.AddWithValueSafe("$t", image.Type);
                long locked = Convert.ToInt64(await lockCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
                if (locked > 0) continue;
            }

            long lockedPrimaryPoster = 0;
            if (image.Type == "Poster")
            {
                await using var lpCmd = conn.CreateCommand();
                lpCmd.Transaction = tx;
                lpCmd.CommandText = "SELECT COUNT(*) FROM Images WHERE MovieId=$m AND ActorId IS NULL AND ImageType='Poster' AND IsPrimary=1 AND (IsLocked=1 OR Ownership='User')";
                lpCmd.Parameters.AddWithValueSafe("$m", movieId);
                lockedPrimaryPoster = Convert.ToInt64(await lpCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
                if (lockedPrimaryPoster == 0)
                {
                    await using var resetCmd = conn.CreateCommand();
                    resetCmd.Transaction = tx;
                    resetCmd.CommandText = "UPDATE Images SET IsPrimary=0, UpdatedAt=$at WHERE MovieId=$m AND ActorId IS NULL AND ImageType='Poster' AND IsPrimary=1 AND COALESCE(IsLocked,0)=0 AND COALESCE(Ownership,'')<>'User'";
                    resetCmd.Parameters.AddWithValueSafe("$at", now);
                    resetCmd.Parameters.AddWithValueSafe("$m", movieId);
                    await resetCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            int isPrimaryValue = image.Type == "Poster" && lockedPrimaryPoster == 0 ? 1 : 0;
            int updatedRows = 0;
            await using (var updCmd = conn.CreateCommand())
            {
                updCmd.Transaction = tx;
                updCmd.CommandText = """
                    UPDATE Images
                       SET SourceUrl=$url,
                           Width=$width,
                           Height=$height,
                           FileSize=$size,
                           FileHash=$hash,
                           IsPrimary=$primary,
                           SourceProvider=$provider,
                           DownloadedAt=$at,
                           UpdatedAt=$at,
                           Ownership=$ownership,
                           IsDerived=$derived,
                           ContentType=$content,
                           ValidationStatus='Valid',
                           ValidatedAt=$at
                     WHERE MovieId=$movie
                       AND ActorId IS NULL
                       AND ImageType=$type
                       AND lower(FilePath)=lower($path)
                       AND COALESCE(IsLocked,0)=0
                       AND COALESCE(Ownership,'')<>'User'
                    """;
                updCmd.Parameters.AddWithValueSafe("$movie", movieId);
                updCmd.Parameters.AddWithValueSafe("$type", image.Type);
                updCmd.Parameters.AddWithValueSafe("$path", image.Path);
                updCmd.Parameters.AddWithValueSafe("$url", image.SourceUrl);
                updCmd.Parameters.AddWithValueSafe("$width", image.Width);
                updCmd.Parameters.AddWithValueSafe("$height", image.Height);
                updCmd.Parameters.AddWithValueSafe("$size", image.Size);
                updCmd.Parameters.AddWithValueSafe("$hash", (object?)image.FileHash ?? DBNull.Value);
                updCmd.Parameters.AddWithValueSafe("$primary", isPrimaryValue);
                updCmd.Parameters.AddWithValueSafe("$provider", image.SourceProvider ?? "AiWebEnrich");
                updCmd.Parameters.AddWithValueSafe("$ownership", image.Ownership);
                updCmd.Parameters.AddWithValueSafe("$derived", image.IsDerived ? 1 : 0);
                updCmd.Parameters.AddWithValueSafe("$content", (object?)image.ContentType ?? DBNull.Value);
                updCmd.Parameters.AddWithValueSafe("$at", now);
                updatedRows = await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (updatedRows > 0)
            {
                registered += updatedRows;
            }
            else
            {
                await using var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = """
                    INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,SourceUrl,Width,Height,FileSize,FileHash,
                        IsPrimary,SourceProvider,DownloadedAt,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt)
                    SELECT $movie,NULL,$type,$path,$url,$width,$height,$size,$hash,$primary,$provider,$at,$at,$at,
                        $ownership,0,$derived,$content,'Valid',$at
                    WHERE NOT EXISTS (
                        SELECT 1 FROM Images
                         WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type
                           AND lower(FilePath)=lower($path))
                    """;
                insCmd.Parameters.AddWithValueSafe("$movie", movieId);
                insCmd.Parameters.AddWithValueSafe("$type", image.Type);
                insCmd.Parameters.AddWithValueSafe("$path", image.Path);
                insCmd.Parameters.AddWithValueSafe("$url", image.SourceUrl);
                insCmd.Parameters.AddWithValueSafe("$width", image.Width);
                insCmd.Parameters.AddWithValueSafe("$height", image.Height);
                insCmd.Parameters.AddWithValueSafe("$size", image.Size);
                insCmd.Parameters.AddWithValueSafe("$hash", (object?)image.FileHash ?? DBNull.Value);
                insCmd.Parameters.AddWithValueSafe("$primary", isPrimaryValue);
                insCmd.Parameters.AddWithValueSafe("$provider", image.SourceProvider ?? "AiWebEnrich");
                insCmd.Parameters.AddWithValueSafe("$ownership", image.Ownership);
                insCmd.Parameters.AddWithValueSafe("$derived", image.IsDerived ? 1 : 0);
                insCmd.Parameters.AddWithValueSafe("$content", (object?)image.ContentType ?? DBNull.Value);
                insCmd.Parameters.AddWithValueSafe("$at", now);
                registered += await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (image.Type is "Poster" or "Fanart")
                coverChanged = true;
        }

        var staleCachePaths = new List<string>();
        if (coverChanged)
        {
            await using var tblCmd = conn.CreateCommand();
            tblCmd.Transaction = tx;
            tblCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MovieCoverCropSettings'";
            if (Convert.ToInt64(await tblCmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            {
                await using var delCrop = conn.CreateCommand();
                delCrop.Transaction = tx;
                delCrop.CommandText = "DELETE FROM MovieCoverCropSettings WHERE MovieId=$m AND CoverCropMode='AutoFace'";
                delCrop.Parameters.AddWithValueSafe("$m", movieId);
                await delCrop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var cacheTblCmd = conn.CreateCommand();
            cacheTblCmd.Transaction = tx;
            cacheTblCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ImageCacheEntries'";
            if (Convert.ToInt64(await cacheTblCmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            {
                await using (var qCache = conn.CreateCommand())
                {
                    qCache.Transaction = tx;
                    qCache.CommandText = "SELECT CachePath FROM ImageCacheEntries WHERE MovieId=$m";
                    qCache.Parameters.AddWithValueSafe("$m", movieId);
                    await using var rCache = await qCache.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await rCache.ReadAsync(ct).ConfigureAwait(false))
                    {
                        if (!rCache.IsDBNull(0)) staleCachePaths.Add(rCache.GetString(0));
                    }
                }
                await using (var delCache = conn.CreateCommand())
                {
                    delCache.Transaction = tx;
                    delCache.CommandText = "DELETE FROM ImageCacheEntries WHERE MovieId=$m";
                    delCache.Parameters.AddWithValueSafe("$m", movieId);
                    await delCache.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        foreach (string cachePath in staleCachePaths)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(cachePath)
                    && cachePath.Contains(".lmm-cache", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(cachePath))
                {
                    File.Delete(cachePath);
                }
            }
            catch { }
        }
        if (registered > 0 || downloadedImages.Any(i => i.Created))
        {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }

        return (Math.Max(registered, downloadedImages.Count(i => i.Created)), downloadFailures.Count);
    }

    private static bool IsPublicHttpUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (uri.IsLoopback) return false;
        string host = uri.DnsSafeHost.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host)
            || host == "localhost"
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal))
        {
            return false;
        }
        if (System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip)
                || ip.Equals(System.Net.IPAddress.Any)
                || ip.Equals(System.Net.IPAddress.IPv6Any)
                || ip.IsIPv6LinkLocal
                || ip.IsIPv6SiteLocal)
            {
                return false;
            }
            byte[] bytes = ip.GetAddressBytes();
            if (bytes.Length == 4)
            {
                if (bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168)
                    || (bytes[0] == 169 && bytes[1] == 254)
                    || bytes[0] == 127
                    || bytes[0] == 0)
                {
                    return false;
                }
            }
            else if (bytes.Length == 16 && (bytes[0] & 0xFE) == 0xFC)
            {
                return false;
            }
        }
        return true;
    }

    private sealed record MovieImageHealthSnapshot(
        bool HasPoster,
        bool PosterLocked,
        bool HasFanart,
        bool FanartLocked,
        int PreviewCount,
        HashSet<string> RecordedSourceUrls);

    private sealed record MovieSnapshot(
        string Code,
        string Title,
        string OriginalTitle,
        string ReleaseDate,
        string Studio,
        string Director,
        string Series,
        string Description,
        int DurationSeconds,
        long? PrimaryMediaFileId,
        string PrimaryFileName,
        string? FolderName,
        bool IsReadOnly,
        IReadOnlyList<string> Actors,
        IReadOnlyList<long> AssignedTagIds,
        IReadOnlyList<(string Name, string? Alias)>? ActorProfiles = null);

    private sealed record CachedImageCandidate(string Type, string Url, string SourceUrl);

    private sealed record FreeEvidenceGatherResult(
        Crawl4AiExtractedMovie? Fallback,
        string? WebEvidence,
        List<AiSourceCitation> Citations);

    private static string SharedEnrichCacheKey(string normalizedCode, AiProviderSettingsDto cfg) =>
        $"shared-enrich:v1:{normalizedCode}:{cfg.Model}:{cfg.ProtocolMode}:{cfg.EnableWebSearch}";

    private async Task<FreeEvidenceGatherResult> GatherFreeWebEvidenceAsync(
        string normalizedCode,
        ProviderNetworkSettingsDto network,
        CancellationToken cancellationToken)
    {
        if (freeWebClient is null || string.IsNullOrWhiteSpace(normalizedCode))
            return new(null, null, []);

        using var gatherCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        gatherCts.CancelAfter(TimeSpan.FromSeconds(12));
        CancellationToken ct = gatherCts.Token;

        var wanted = new HashSet<string>(["Title", "Description", "ReleaseDate", "Studio", "Director", "Series", "Actors"], StringComparer.OrdinalIgnoreCase);
        Crawl4AiExtractedMovie? fallback = null;
        var citations = new List<AiSourceCitation>();
        var pageHints = new List<string>();

        static Crawl4AiExtractedMovie MergeExtracted(Crawl4AiExtractedMovie? first, Crawl4AiExtractedMovie next)
        {
            if (first is null) return next;
            return first with
            {
                Code = string.IsNullOrWhiteSpace(first.Code) ? next.Code : first.Code,
                Title = string.IsNullOrWhiteSpace(first.Title) ? next.Title : first.Title,
                OriginalTitle = string.IsNullOrWhiteSpace(first.OriginalTitle) ? next.OriginalTitle : first.OriginalTitle,
                Description = string.IsNullOrWhiteSpace(first.Description) ? next.Description : first.Description,
                ReleaseDate = string.IsNullOrWhiteSpace(first.ReleaseDate) ? next.ReleaseDate : first.ReleaseDate,
                Director = string.IsNullOrWhiteSpace(first.Director) ? next.Director : first.Director,
                Studio = string.IsNullOrWhiteSpace(first.Studio) ? next.Studio : first.Studio,
                Publisher = string.IsNullOrWhiteSpace(first.Publisher) ? next.Publisher : first.Publisher,
                Series = string.IsNullOrWhiteSpace(first.Series) ? next.Series : first.Series,
                Actors = first.Actors.Count > 0 ? first.Actors : next.Actors,
                Genres = first.Genres.Count > 0 ? first.Genres : next.Genres,
            };
        }

        IReadOnlyList<Crawl4AiSearchRow> rankedRows = [];
        try
        {
            await freeWebClient.TryDirectLookupAsync(
                normalizedCode,
                wanted,
                network,
                hit =>
                {
                    fallback = MergeExtracted(fallback, hit.Data);
                    AiProviderClient.AddValidCitation(citations, hit.SiteName, hit.SourceUrl);
                    return Task.FromResult(
                        string.IsNullOrWhiteSpace(fallback?.Title)
                        || string.IsNullOrWhiteSpace(fallback?.Description)
                        || string.IsNullOrWhiteSpace(fallback?.Studio)
                        || (fallback?.Actors.Count ?? 0) == 0);
                },
                null,
                ct).ConfigureAwait(false);

            if (!ct.IsCancellationRequested
                && (fallback is null
                    || string.IsNullOrWhiteSpace(fallback.Title)
                    || string.IsNullOrWhiteSpace(fallback.Description)
                    || string.IsNullOrWhiteSpace(fallback.Studio)
                    || fallback.Actors.Count == 0))
            {
                Crawl4AiSearchResult searchRes = await freeWebClient.SearchPublicWebAsync(
                    Crawl4AiWebEnrichService.BuildSearchQuery(normalizedCode, wanted),
                    normalizedCode,
                    wanted,
                    network,
                    null,
                    ct).ConfigureAwait(false);
                rankedRows = searchRes.Rows;

                foreach (Crawl4AiSearchRow[] batch in rankedRows.Take(6).Chunk(3))
                {
                    if (ct.IsCancellationRequested) break;
                    FreeHtmlPageOutcome?[] outcomes = await Task.WhenAll(batch.Select(async row =>
                    {
                        try
                        {
                            return await freeWebClient.FetchAndParseHtmlPageAsync(row.Url, normalizedCode, network, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            return (FreeHtmlPageOutcome?)null;
                        }
                    })).ConfigureAwait(false);
                    for (int i = 0; i < batch.Length; i++)
                    {
                        FreeHtmlPageOutcome? outcome = outcomes[i];
                        if (outcome is { Status: FreeHtmlPageStatus.Ok, Data: { } pageData })
                        {
                            pageHints.Add($"{batch[i].Url} | title={pageData.Title} | studio={pageData.Studio} | actors={string.Join(",", pageData.Actors)}");
                            string rowHost = Uri.TryCreate(batch[i].Url, UriKind.Absolute, out Uri? rowUri) ? rowUri.Host : "";
                            if (Crawl4AiWebEnrichService.IsKnownMediaMetadataHost(rowHost))
                            {
                                fallback = MergeExtracted(fallback, pageData);
                                AiProviderClient.AddValidCitation(citations, batch[i].Title, batch[i].Url);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Bounded free gatherer must never fail AI preview.
        }

        string? evidence = Crawl4AiWebEnrichService.BuildWebEvidenceBlock(rankedRows, pageHints);
        return new(fallback, evidence, citations);
    }

    private static List<string> MissingMovieCoreFields(CachedMovieEnrichPayload p, MovieSnapshot snapshot)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(snapshot.Title) && string.IsNullOrWhiteSpace(p.Title)) missing.Add("title");
        if (string.IsNullOrWhiteSpace(snapshot.OriginalTitle) && string.IsNullOrWhiteSpace(p.OriginalTitle)) missing.Add("originalTitle");
        if (string.IsNullOrWhiteSpace(snapshot.ReleaseDate) && string.IsNullOrWhiteSpace(NormalizeIsoDate(p.ReleaseDate))) missing.Add("releaseDate");
        if (string.IsNullOrWhiteSpace(snapshot.Studio) && string.IsNullOrWhiteSpace(p.Studio)) missing.Add("studio");
        if (string.IsNullOrWhiteSpace(snapshot.Description) && string.IsNullOrWhiteSpace(p.Description)) missing.Add("description");
        if (snapshot.Actors.Count == 0 && (p.Actors?.Count ?? 0) == 0) missing.Add("actors");
        if ((p.Sources?.Count ?? 0) == 0) missing.Add("sources");
        return missing;
    }

    private static bool ShouldRunRound2MovieEnrich(CachedMovieEnrichPayload p, FreeEvidenceGatherResult freeEvidence) =>
        p.Confidence >= 0.25
        || !string.IsNullOrWhiteSpace(p.Title)
        || !string.IsNullOrWhiteSpace(p.OriginalTitle)
        || (p.Sources?.Count ?? 0) > 0
        || !string.IsNullOrWhiteSpace(freeEvidence.WebEvidence);

    private static CachedMovieEnrichPayload MergeMovieEnrichPayloads(CachedMovieEnrichPayload first, CachedMovieEnrichPayload second)
    {
        var citations = new List<AiSourceCitation>(first.Sources ?? []);
        foreach (AiSourceCitation cite in second.Sources ?? [])
            AiProviderClient.AddValidCitation(citations, cite.Title, cite.Url);
        string[] actors = (first.Actors ?? []).Concat(second.Actors ?? [])
            .Select(CleanText)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] tags = (first.SuggestedTags ?? []).Concat(second.SuggestedTags ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return first with
        {
            Code = string.IsNullOrWhiteSpace(first.Code) ? second.Code : first.Code,
            Title = string.IsNullOrWhiteSpace(first.Title) ? second.Title : first.Title,
            OriginalTitle = string.IsNullOrWhiteSpace(first.OriginalTitle) ? second.OriginalTitle : first.OriginalTitle,
            ReleaseDate = string.IsNullOrWhiteSpace(NormalizeIsoDate(first.ReleaseDate)) ? second.ReleaseDate : first.ReleaseDate,
            Studio = string.IsNullOrWhiteSpace(first.Studio) ? second.Studio : first.Studio,
            Director = string.IsNullOrWhiteSpace(first.Director) ? second.Director : first.Director,
            Series = string.IsNullOrWhiteSpace(first.Series) ? second.Series : first.Series,
            Description = string.IsNullOrWhiteSpace(first.Description) ? second.Description : first.Description,
            Actors = actors,
            SuggestedTags = tags,
            Confidence = Math.Max(first.Confidence, second.Confidence),
            Notes = string.IsNullOrWhiteSpace(first.Notes) ? second.Notes : first.Notes,
            Sources = AiProviderClient.DedupeCitations(citations),
        };
    }

    private static CachedMovieEnrichPayload MergeFreeFallbackIntoMovieEnrich(
        CachedMovieEnrichPayload current,
        Crawl4AiExtractedMovie? fallback,
        IReadOnlyList<AiSourceCitation> freeCitations)
    {
        var citations = new List<AiSourceCitation>(current.Sources ?? []);
        foreach (AiSourceCitation cite in freeCitations)
            AiProviderClient.AddValidCitation(citations, cite.Title, cite.Url);
        if (fallback is null)
            return current with { Sources = AiProviderClient.DedupeCitations(citations) };
        string[] actors = (current.Actors?.Count ?? 0) > 0
            ? current.Actors!.ToArray()
            : (fallback.Actors ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return current with
        {
            Code = string.IsNullOrWhiteSpace(current.Code) ? fallback.Code : current.Code,
            Title = string.IsNullOrWhiteSpace(current.Title) ? fallback.Title : current.Title,
            OriginalTitle = string.IsNullOrWhiteSpace(current.OriginalTitle) ? fallback.OriginalTitle : current.OriginalTitle,
            ReleaseDate = string.IsNullOrWhiteSpace(NormalizeIsoDate(current.ReleaseDate)) ? fallback.ReleaseDate : current.ReleaseDate,
            Studio = string.IsNullOrWhiteSpace(current.Studio) ? (fallback.Studio ?? fallback.Publisher) : current.Studio,
            Director = string.IsNullOrWhiteSpace(current.Director) ? fallback.Director : current.Director,
            Series = string.IsNullOrWhiteSpace(current.Series) ? fallback.Series : current.Series,
            Description = string.IsNullOrWhiteSpace(current.Description) ? fallback.Description : current.Description,
            Actors = actors,
            Sources = AiProviderClient.DedupeCitations(citations),
        };
    }

    private static List<string> MissingWebEnrichCoreFields(CachedWebEnrichPayload p, IReadOnlySet<string> requested)
    {
        var missing = new List<string>();
        if (requested.Contains("Title") && string.IsNullOrWhiteSpace(p.Title)) missing.Add("title");
        if (requested.Contains("Description") && string.IsNullOrWhiteSpace(p.Description)) missing.Add("description");
        if (requested.Contains("ReleaseDate") && string.IsNullOrWhiteSpace(NormalizeIsoDate(p.ReleaseDate))) missing.Add("releaseDate");
        if (requested.Contains("Studio") && string.IsNullOrWhiteSpace(p.Studio)) missing.Add("studio");
        if (requested.Contains("Actors") && (p.Actors?.Count ?? 0) == 0) missing.Add("actors");
        if ((requested.Contains("Poster") || requested.Contains("Fanart") || requested.Contains("Preview"))
            && string.IsNullOrWhiteSpace(p.SourceUrl)
            && (p.Sources?.Count ?? 0) == 0)
        {
            missing.Add("sourceUrl/sources");
        }
        return missing;
    }

    private static bool ShouldRunRound2WebEnrich(CachedWebEnrichPayload p, string? webEvidence) =>
        p.Confidence >= 0.25
        || !string.IsNullOrWhiteSpace(p.Title)
        || !string.IsNullOrWhiteSpace(p.OriginalTitle)
        || (p.Sources?.Count ?? 0) > 0
        || !string.IsNullOrWhiteSpace(webEvidence);

    private static CachedWebEnrichPayload MergeWebEnrichPayloads(CachedWebEnrichPayload first, CachedWebEnrichPayload second)
    {
        var citations = new List<AiSourceCitation>(first.Sources ?? []);
        foreach (AiSourceCitation cite in second.Sources ?? [])
            AiProviderClient.AddValidCitation(citations, cite.Title, cite.Url);
        string[] actors = (first.Actors ?? []).Concat(second.Actors ?? [])
            .Select(CleanText)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] genres = (first.Genres ?? []).Concat(second.Genres ?? [])
            .Select(CleanText)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return first with
        {
            Code = string.IsNullOrWhiteSpace(first.Code) ? second.Code : first.Code,
            Title = string.IsNullOrWhiteSpace(first.Title) ? second.Title : first.Title,
            OriginalTitle = string.IsNullOrWhiteSpace(first.OriginalTitle) ? second.OriginalTitle : first.OriginalTitle,
            Description = string.IsNullOrWhiteSpace(first.Description) ? second.Description : first.Description,
            ReleaseDate = string.IsNullOrWhiteSpace(NormalizeIsoDate(first.ReleaseDate)) ? second.ReleaseDate : first.ReleaseDate,
            Director = string.IsNullOrWhiteSpace(first.Director) ? second.Director : first.Director,
            Studio = string.IsNullOrWhiteSpace(first.Studio) ? second.Studio : first.Studio,
            Series = string.IsNullOrWhiteSpace(first.Series) ? second.Series : first.Series,
            Actors = actors,
            Genres = genres,
            Confidence = Math.Max(first.Confidence, second.Confidence),
            SourceUrl = IsValidHttpUrl(first.SourceUrl) ? first.SourceUrl : second.SourceUrl,
            Sources = AiProviderClient.DedupeCitations(citations),
        };
    }

    private static readonly Regex KanaCharPattern = new(@"[\u3040-\u30ff]", RegexOptions.Compiled);
    private static readonly Regex HangulCharPattern = new(@"[\uac00-\ud7af]", RegexOptions.Compiled);
    private static readonly Regex CjkIdeographPattern = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex LatinWordPattern = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);
    // Parenthetical glosses inside already-Chinese text (e.g. "凉森玲梦（日语：凉森 れむ / すずもり れむ...）")
    // should not cause the surrounding Chinese prose to be falsely classified as untranslated Japanese.
    private static readonly Regex ParentheticalForeignGlossPattern = new(
        @"[（(]\s*(?:日语|日語|日文|假名|仮名|罗马化|羅馬化|罗马字|羅馬字|原名|英语|英語|英文)\s*[:：][^）)]{1,200}[）)]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MovieCodeTokenStripPattern = new(
        @"\b(?:FC2(?:-?PPV)?-?\d+|[A-Z]{2,8}-?\d{2,7}(?:-(?:LTXMAX|RESTORED|UNCENSORED|[A-Z0-9]{1,4}))*|4K|8K|1080P|720P|2160P|HDR|FHD|UHD|VR|MP4|MKV|AVI|WMV|ISO|UC|CH|CHS|CHT|SUB|LTX|LTXMAX|LXT|UMR|PJ|UNC|LEAK|RESTORED)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CompactLowerDigitHashPattern = new(
        @"^(?=[a-z0-9_-]{10,36}$)(?=.*[a-z])(?=.*\d)[a-z0-9_-]+$",
        RegexOptions.Compiled);

    private static readonly Regex JapaneseOrTraditionalKanjiPattern = new(
        @"[亜桜沢絵実恵愛優葉華夢遙綾紗紀純聖麗藍蘭響楓鈴東國學楽気辺斉斎黒広廣瀬瀨観関駅聴豊満濱澤櫻結織穂涼島鳥橋長岡塚宮浜滝蓮陽輝風飛馬戸歩環]",
        RegexOptions.Compiled);

    internal static bool IsUntranslatableMovieTitle(string? title, string? code)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        string trimmed = title.Trim();
        // Pass moviePath: null so legitimate untranslated Japanese titles matching fileStem are NOT treated as placeholders.
        if (MetadataTitlePolicy.IsPlaceholderTitle(trimmed, code, moviePath: null))
            return true;
        if (UncodedTitleCleaner.TryDetectGibberish(trimmed, out _))
            return true;
        // Also catch 10-36 char all-lowercase+digit random hashes (e.g. f9a3k2m8x1q4) with no spaces.
        if (!trimmed.Contains(' ') && !trimmed.Contains('-') && CompactLowerDigitHashPattern.IsMatch(trimmed))
            return true;
        return false;
    }

    internal static bool NeedsMovieTitleTranslation(string? title, string? code) =>
        !IsUntranslatableMovieTitle(title, code) && NeedsChineseTranslation(title);

    internal static bool NeedsActorNameTranslation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (ActorNameSanitizer.IsDirtyUiActorName(trimmed) || ActorNameSanitizer.IsAmateurPersonaName(trimmed))
            return false;
        string canon = ActorCatalogService.CanonicalKey(trimmed);
        // Never translate ultra-short generic names (e.g. "あい" -> "爱") or short ASCII stage names (e.g. "JULIA" -> "朱莉娅").
        if (!ActorCatalogService.IsSafeFullActorNameForGlobalAlias(trimmed, canon))
            return false;
        return NeedsChineseTranslation(trimmed) || JapaneseOrTraditionalKanjiPattern.IsMatch(trimmed);
    }

    internal static bool NeedsChineseTranslation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = ParentheticalForeignGlossPattern.Replace(text.Trim(), " ").Trim();
        if (trimmed.Length == 0) return false;
        if (KanaCharPattern.IsMatch(trimmed) || HangulCharPattern.IsMatch(trimmed))
            return true;

        string stripped = MovieCodeTokenStripPattern.Replace(trimmed, " ");
        int latinChars = 0;
        foreach (Match m in LatinWordPattern.Matches(stripped))
            latinChars += m.Length;
        if (latinChars < 4) return false;

        int cjkCount = CjkIdeographPattern.Matches(stripped).Count;
        return cjkCount == 0 || latinChars > cjkCount * 2;
    }

    public async Task<AiMovieTranslateResultDto> TranslateMovieAsync(
        long movieId,
        AiMovieTranslateCommand command,
        CancellationToken cancellationToken = default)
    {
        if (movieId <= 0) throw new ArgumentException("影片 ID 无效。", nameof(movieId));
        ArgumentNullException.ThrowIfNull(command);

        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);

        string code = "";
        string currentTitle = "";
        string currentOriginal = "";
        string currentDesc = "";
        HashSet<string> manualLocks;
        await using (SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false))
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(Code,''), COALESCE(Title,''), COALESCE(OriginalTitle,''), COALESCE(Description,'') FROM Movies WHERE Id=$id";
            cmd.Parameters.AddWithValueSafe("$id", movieId);
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new KeyNotFoundException("影片不存在。");
            code = r.GetString(0).Trim();
            currentTitle = r.GetString(1).Trim();
            currentOriginal = r.GetString(2).Trim();
            currentDesc = r.GetString(3).Trim();
            manualLocks = await MovieManualEditLocks.ReadLockedFieldsAsync(conn, null, movieId, cancellationToken).ConfigureAwait(false);
        }

        bool titleLocked = MovieManualEditLocks.IsLocked(manualLocks, "Title");
        bool descLocked = MovieManualEditLocks.IsLocked(manualLocks, "Description");
        bool wantTitle = command.TranslateTitle && !titleLocked && NeedsChineseTranslation(currentTitle);
        bool wantDesc = command.TranslateDescription && !descLocked && NeedsChineseTranslation(currentDesc);

        if (!wantTitle && !wantDesc)
        {
            string msg = (titleLocked && command.TranslateTitle && NeedsChineseTranslation(currentTitle))
                || (descLocked && command.TranslateDescription && NeedsChineseTranslation(currentDesc))
                ? "待翻译字段已被手动锁定，未修改。"
                : "标题与简介已是中文或无需翻译。";
            return new(movieId, false, false, false, currentTitle, currentOriginal, currentDesc, cfg.Model, 0, msg);
        }

        string systemPrompt = """
            You are a professional Japanese/English-to-Simplified-Chinese subtitle & movie metadata translator.
            Translate the given movie title and/or description naturally into fluent Simplified Chinese.
            Rules:
            - Keep movie codes, numbers, and proper performer names accurate.
            - Return ONLY translated Simplified Chinese text for requested fields; leave unrequested or empty fields as "".
            Reply strictly with valid JSON:
            {"title":"...","description":"..."}
            """;
        string userPrompt = $$"""
            Code: {{code}}
            Title to translate (only if non-empty): {{(wantTitle ? currentTitle : "")}}
            Description to translate (only if non-empty): {{(wantDesc ? currentDesc : "")}}
            """;

        AiCallResult call = await client.CompleteJsonAsync(
            cfg,
            network,
            systemPrompt,
            userPrompt,
            images: null,
            allowWebSearch: false,
            timeoutOverrideSeconds: Math.Clamp(cfg.TimeoutSeconds, 20, 60),
            cancellationToken: cancellationToken,
            taskTier: AiReasoningTaskTier.Low,
            feature: "movie_translate").ConfigureAwait(false);

        if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
            throw new InvalidOperationException(call.ErrorMessage ?? "AI 翻译失败。");

        using JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true });
        string translatedTitle = wantTitle ? CleanText(TryGetString(doc.RootElement, "title")) : "";
        string translatedDesc = wantDesc ? CleanText(TryGetString(doc.RootElement, "description")) : "";

        bool applyTitle = wantTitle && !string.IsNullOrWhiteSpace(translatedTitle)
            && !string.Equals(translatedTitle, currentTitle, StringComparison.Ordinal);
        bool applyDesc = wantDesc && !string.IsNullOrWhiteSpace(translatedDesc)
            && !string.Equals(translatedDesc, currentDesc, StringComparison.Ordinal);

        if (!applyTitle && !applyDesc)
            return new(movieId, false, false, false, currentTitle, currentOriginal, currentDesc, cfg.Model, call.ElapsedMs, "AI 未返回新的中文译文。");

        string nextTitle = applyTitle ? translatedTitle : currentTitle;
        string nextOriginal = applyTitle && string.IsNullOrWhiteSpace(currentOriginal) ? currentTitle : currentOriginal;
        string nextDesc = applyDesc ? translatedDesc : currentDesc;

        await PersistTranslatedRowsAsync(
            [(movieId, applyTitle ? nextTitle : null, applyTitle && string.IsNullOrWhiteSpace(currentOriginal) ? nextOriginal : null, applyDesc ? nextDesc : null)],
            cancellationToken).ConfigureAwait(false);

        return new(
            movieId,
            true,
            applyTitle,
            applyDesc,
            nextTitle,
            nextOriginal,
            nextDesc,
            cfg.Model,
            call.ElapsedMs,
            $"已翻译：{(applyTitle && applyDesc ? "标题与简介" : applyTitle ? "标题" : "简介")}");
    }

    public async Task<AiUntranslatedMoviesPageDto> ListUntranslatedMoviesAsync(
        long? libraryId = null,
        string? query = null,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        int clampedOffset = Math.Max(0, offset);
        string trimmedQuery = (query ?? string.Empty).Trim();

        var candidates = new List<AiUntranslatedMovieCandidateDto>();
        await using (SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false))
        {
            bool hasLibType = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "LibraryType", cancellationToken).ConfigureAwait(false);
            bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", cancellationToken).ConfigureAwait(false);
            bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", cancellationToken).ConfigureAwait(false);
            string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
            bool hasManualEdits = await SqlitePriority.TableExistsAsync(conn, "MovieManualEdits", cancellationToken).ConfigureAwait(false);

            var conditions = new List<string>
            {
                "mf.IsPrimary=1",
                "mf.MediaType='Video'",
                "l.IsEnabled=1",
                $"{libTypeExpr}='Standard'",
                "COALESCE(mf.ExistsState,'')<>'Missing'",
                "(trim(COALESCE(m.Title,''))<>'' OR trim(COALESCE(m.Description,''))<>'')",
            };
            await using SqliteCommand cmd = conn.CreateCommand();
            if (libraryId is > 0)
            {
                conditions.Add("mf.LibraryId=$libId");
                cmd.Parameters.AddWithValueSafe("$libId", libraryId.Value);
            }
            if (!string.IsNullOrWhiteSpace(trimmedQuery))
            {
                conditions.Add("(COALESCE(m.Code,'') LIKE $kw OR COALESCE(m.Title,'') LIKE $kw OR COALESCE(m.Description,'') LIKE $kw)");
                cmd.Parameters.AddWithValueSafe("$kw", $"%{trimmedQuery}%");
            }
            string titleLockExpr = hasManualEdits
                ? "EXISTS(SELECT 1 FROM MovieManualEdits me WHERE me.MovieId=m.Id AND me.FieldName='Title')"
                : "0";
            string descLockExpr = hasManualEdits
                ? "EXISTS(SELECT 1 FROM MovieManualEdits me WHERE me.MovieId=m.Id AND me.FieldName='Description')"
                : "0";
            cmd.CommandText = $"""
                SELECT m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), COALESCE(m.Description,''), mf.LibraryId, l.Name,
                       {titleLockExpr}, {descLockExpr}
                  FROM Movies m
                  JOIN MediaFiles mf ON mf.MovieId=m.Id
                  JOIN Libraries l ON l.Id=mf.LibraryId
                 WHERE {string.Join(" AND ", conditions)}
                 GROUP BY m.Id
                 ORDER BY m.Id DESC
                """;
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = r.GetInt64(0);
                string code = r.GetString(1).Trim();
                string title = r.GetString(2).Trim();
                string desc = r.GetString(3).Trim();
                long? libId = r.IsDBNull(4) ? null : r.GetInt64(4);
                string? libName = r.IsDBNull(5) ? null : r.GetString(5);
                bool titleLocked = !r.IsDBNull(6) && r.GetInt64(6) == 1;
                bool descLocked = !r.IsDBNull(7) && r.GetInt64(7) == 1;

                bool titleNeeds = !titleLocked && NeedsMovieTitleTranslation(title, code);
                bool descNeeds = !descLocked && NeedsChineseTranslation(desc);
                if (!titleNeeds && !descNeeds) continue;

                string descPreview = desc.Length > 100 ? desc[..100] + "…" : desc;
                candidates.Add(new(id, code, title, descPreview, titleNeeds, descNeeds, libId, libName));
            }
        }

        AiUntranslatedMovieCandidateDto[] pageItems = candidates.Skip(clampedOffset).Take(clampedLimit).ToArray();
        return new(pageItems, candidates.Count);
    }

    public async Task<AiBatchTranslateResultDto> TranslateMoviesBatchAsync(
        AiBatchTranslateCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        long[] ids = (command.MovieIds ?? []).Where(id => id > 0).Distinct().Take(15).ToArray();
        if (ids.Length == 0)
            return new("", 0, 0, 0, 0, []);

        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);

        var loaded = new List<(long MovieId, string Code, string Title, string OriginalTitle, string Description, bool WantTitle, bool WantDesc)>();
        var skippedResults = new Dictionary<long, AiBatchTranslateItemResultDto>();

        await using (SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false))
        {
            bool hasLibType = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "LibraryType", cancellationToken).ConfigureAwait(false);
            bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", cancellationToken).ConfigureAwait(false);
            bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", cancellationToken).ConfigureAwait(false);
            string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);

            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), COALESCE(m.OriginalTitle,''), COALESCE(m.Description,''),
                       EXISTS(
                           SELECT 1 FROM MediaFiles mf
                             JOIN Libraries l ON l.Id=mf.LibraryId
                            WHERE mf.MovieId=m.Id AND mf.IsPrimary=1 AND mf.MediaType='Video'
                              AND COALESCE(mf.ExistsState,'')<>'Missing'
                              AND l.IsEnabled=1 AND {libTypeExpr}='Standard'
                       ) AS InStandardLib
                  FROM Movies m
                 WHERE m.Id IN (SELECT value FROM json_each($ids))
                """;
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = r.GetInt64(0);
                string code = r.GetString(1).Trim();
                string title = r.GetString(2).Trim();
                string original = r.GetString(3).Trim();
                string desc = r.GetString(4).Trim();
                bool inStandardLib = !r.IsDBNull(5) && r.GetInt64(5) == 1;
                if (!inStandardLib)
                {
                    skippedResults[id] = new(id, code, false, false, false, null, "非标准媒体库影片，已跳过");
                    continue;
                }
                HashSet<string> locks = await MovieManualEditLocks.ReadLockedFieldsAsync(conn, null, id, cancellationToken).ConfigureAwait(false);
                bool wantTitle = command.TranslateTitle && !MovieManualEditLocks.IsLocked(locks, "Title") && NeedsMovieTitleTranslation(title, code);
                bool wantDesc = command.TranslateDescription && !MovieManualEditLocks.IsLocked(locks, "Description") && NeedsChineseTranslation(desc);
                if (!wantTitle && !wantDesc)
                {
                    skippedResults[id] = new(id, code, false, false, false, null, "已为中文、占位名或字段已锁定，已跳过");
                    continue;
                }
                loaded.Add((id, code, title, original, desc, wantTitle, wantDesc));
            }
        }

        if (loaded.Count == 0)
        {
            AiBatchTranslateItemResultDto[] orderedOnlySkipped = ids
                .Select(id => skippedResults.TryGetValue(id, out var s) ? s : new(id, "", false, false, false, null, "影片不存在"))
                .ToArray();
            return new(cfg.Model, ids.Length, 0, orderedOnlySkipped.Length, 0, orderedOnlySkipped);
        }

        string systemPrompt = """
            You are a professional Japanese/English-to-Simplified-Chinese movie metadata translator.
            Translate the requested title and description of each movie cleanly into natural Simplified Chinese while keeping codes and performer names accurate.
            Reply strictly with valid JSON:
            {"items":[{"movieId":1,"title":"...","description":"..."}]}
            Leave unrequested fields as "".
            """;
        string lines = string.Join("\n", loaded.Select(item =>
            $"- movieId={item.MovieId} | code={item.Code} | title={(item.WantTitle ? item.Title : "")} | description={(item.WantDesc ? (item.Description.Length > 450 ? item.Description[..450] : item.Description) : "")}"));

        AiCallResult call = await CompleteJsonWithTransientRetryAsync(
            cfg,
            network,
            systemPrompt,
            $"Movies:\n{lines}",
            allowWebSearch: false,
            cancellationToken: cancellationToken,
            taskTier: AiReasoningTaskTier.Low,
            feature: "movie_translate_batch").ConfigureAwait(false);

        if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
            throw new InvalidOperationException(call.ErrorMessage ?? "AI 批量翻译失败。");

        var parsedByMovie = new Dictionary<long, (string Title, string Description)>();
        using (JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true }))
        {
            if (doc.RootElement.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in itemsEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("movieId", out JsonElement idEl)) continue;
                    long mid = 0;
                    bool okId = idEl.ValueKind == JsonValueKind.Number
                        ? idEl.TryGetInt64(out mid)
                        : idEl.ValueKind == JsonValueKind.String && long.TryParse(idEl.GetString(), out mid);
                    if (!okId || mid <= 0) continue;
                    parsedByMovie[mid] = (CleanText(TryGetString(entry, "title")), CleanText(TryGetString(entry, "description")));
                }
            }
        }

        var updates = new List<(long MovieId, string? NewTitle, string? NewOriginalTitle, string? NewDescription)>();
        var resultById = new Dictionary<long, AiBatchTranslateItemResultDto>(skippedResults);

        foreach (var item in loaded)
        {
            if (!parsedByMovie.TryGetValue(item.MovieId, out var translated))
            {
                resultById[item.MovieId] = new(item.MovieId, item.Code, false, false, false, null, "AI 未返回该影片译文");
                continue;
            }
            bool applyTitle = item.WantTitle && !string.IsNullOrWhiteSpace(translated.Title)
                && !string.Equals(translated.Title, item.Title, StringComparison.Ordinal);
            bool applyDesc = item.WantDesc && !string.IsNullOrWhiteSpace(translated.Description)
                && !string.Equals(translated.Description, item.Description, StringComparison.Ordinal);
            if (!applyTitle && !applyDesc)
            {
                resultById[item.MovieId] = new(item.MovieId, item.Code, false, false, false, null, "译文与原文一致，未修改");
                continue;
            }
            string? newOrig = applyTitle && string.IsNullOrWhiteSpace(item.OriginalTitle) ? item.Title : null;
            updates.Add((item.MovieId, applyTitle ? translated.Title : null, newOrig, applyDesc ? translated.Description : null));
            string msg = $"已译：{(applyTitle && applyDesc ? "标题与简介" : applyTitle ? "标题" : "简介")}";
            resultById[item.MovieId] = new(item.MovieId, item.Code, true, applyTitle, applyDesc, applyTitle ? translated.Title : item.Title, msg);
        }

        if (updates.Count > 0)
            await PersistTranslatedRowsAsync(updates, cancellationToken).ConfigureAwait(false);

        AiBatchTranslateItemResultDto[] ordered = ids
            .Select(id => resultById.TryGetValue(id, out var res) ? res : new(id, "", false, false, false, null, "影片不存在"))
            .ToArray();
        int translatedCount = ordered.Count(r => r.Changed);
        return new(cfg.Model, ids.Length, translatedCount, ordered.Length - translatedCount, call.ElapsedMs, ordered);
    }

    private async Task PersistTranslatedRowsAsync(
        IReadOnlyList<(long MovieId, string? NewTitle, string? NewOriginalTitle, string? NewDescription)> updates,
        CancellationToken cancellationToken)
    {
        if (updates.Count == 0) return;
        string now = DateTimeOffset.UtcNow.ToString("O");
        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var item in updates)
            {
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        UPDATE Movies
                           SET Title=COALESCE($title, Title),
                               SortTitle=COALESCE($title, SortTitle),
                               OriginalTitle=CASE WHEN trim(COALESCE(OriginalTitle,''))='' AND $orig IS NOT NULL THEN $orig ELSE OriginalTitle END,
                               Description=COALESCE($desc, Description),
                               UpdatedAt=$at
                         WHERE Id=$id
                        """;
                    cmd.Parameters.AddWithValueSafe("$title", (object?)item.NewTitle ?? DBNull.Value);
                    cmd.Parameters.AddWithValueSafe("$orig", (object?)item.NewOriginalTitle ?? DBNull.Value);
                    cmd.Parameters.AddWithValueSafe("$desc", (object?)item.NewDescription ?? DBNull.Value);
                    cmd.Parameters.AddWithValueSafe("$at", now);
                    cmd.Parameters.AddWithValueSafe("$id", item.MovieId);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var audit = conn.CreateCommand())
                {
                    audit.Transaction = tx;
                    audit.CommandText = "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES('AiTranslate','Movie',$id,'{}',$after,$at)";
                    audit.Parameters.AddWithValueSafe("$id", item.MovieId);
                    audit.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(new { Title = item.NewTitle, OriginalTitle = item.NewOriginalTitle, Description = item.NewDescription }));
                    audit.Parameters.AddWithValueSafe("$at", now);
                    await audit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }, cancellationToken, maxAttempts: 4).ConfigureAwait(false);

        SmartOrganizationReader.Invalidate(databasePath);
        LibraryCacheVersion.BumpMetadata(databasePath);
    }

    public async Task<IReadOnlyList<long>> ListAllUntranslatedMovieIdsAsync(
        long? libraryId = null,
        string? query = null,
        bool translateTitle = true,
        bool translateDescription = true,
        CancellationToken cancellationToken = default)
    {
        if (!translateTitle && !translateDescription) return [];
        string trimmedQuery = (query ?? string.Empty).Trim();
        var ids = new List<long>();
        await using SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        bool hasLibType = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "LibraryType", cancellationToken).ConfigureAwait(false);
        bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", cancellationToken).ConfigureAwait(false);
        bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", cancellationToken).ConfigureAwait(false);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        bool hasManualEdits = await SqlitePriority.TableExistsAsync(conn, "MovieManualEdits", cancellationToken).ConfigureAwait(false);

        var conditions = new List<string>
        {
            "mf.IsPrimary=1",
            "mf.MediaType='Video'",
            "l.IsEnabled=1",
            $"{libTypeExpr}='Standard'",
            "COALESCE(mf.ExistsState,'')<>'Missing'",
            "(trim(COALESCE(m.Title,''))<>'' OR trim(COALESCE(m.Description,''))<>'')",
        };
        await using SqliteCommand cmd = conn.CreateCommand();
        if (libraryId is > 0)
        {
            conditions.Add("mf.LibraryId=$libId");
            cmd.Parameters.AddWithValueSafe("$libId", libraryId.Value);
        }
        if (!string.IsNullOrWhiteSpace(trimmedQuery))
        {
            conditions.Add("(COALESCE(m.Code,'') LIKE $kw OR COALESCE(m.Title,'') LIKE $kw OR COALESCE(m.Description,'') LIKE $kw)");
            cmd.Parameters.AddWithValueSafe("$kw", $"%{trimmedQuery}%");
        }
        string titleLockExpr = hasManualEdits
            ? "EXISTS(SELECT 1 FROM MovieManualEdits me WHERE me.MovieId=m.Id AND me.FieldName='Title')"
            : "0";
        string descLockExpr = hasManualEdits
            ? "EXISTS(SELECT 1 FROM MovieManualEdits me WHERE me.MovieId=m.Id AND me.FieldName='Description')"
            : "0";
        cmd.CommandText = $"""
            SELECT m.Id, COALESCE(m.Code,''), COALESCE(m.Title,''), COALESCE(m.Description,''),
                   {titleLockExpr}, {descLockExpr}
              FROM Movies m
              JOIN MediaFiles mf ON mf.MovieId=m.Id
              JOIN Libraries l ON l.Id=mf.LibraryId
             WHERE {string.Join(" AND ", conditions)}
             GROUP BY m.Id
             ORDER BY m.Id DESC
            """;
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long id = r.GetInt64(0);
            string code = r.GetString(1).Trim();
            string title = r.GetString(2).Trim();
            string desc = r.GetString(3).Trim();
            bool titleLocked = !r.IsDBNull(4) && r.GetInt64(4) == 1;
            bool descLocked = !r.IsDBNull(5) && r.GetInt64(5) == 1;
            bool titleNeeds = translateTitle && !titleLocked && NeedsMovieTitleTranslation(title, code);
            bool descNeeds = translateDescription && !descLocked && NeedsChineseTranslation(desc);
            if (titleNeeds || descNeeds) ids.Add(id);
        }
        return ids;
    }

    public async Task<AiUntranslatedActorsPageDto> ListUntranslatedActorsAsync(
        string? query = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        int clampedOffset = Math.Max(0, offset);
        string trimmedQuery = (query ?? string.Empty).Trim();

        var candidates = new List<AiUntranslatedActorCandidateDto>();
        await using (SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false))
        {
            bool hasSourcesJson = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "ProfileFieldSourcesJson", cancellationToken).ConfigureAwait(false);
            bool hasBirthPlace = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "BirthPlace", cancellationToken).ConfigureAwait(false);
            bool hasSourceCol = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Source", cancellationToken).ConfigureAwait(false);
            bool hasGenderCol = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Gender", cancellationToken).ConfigureAwait(false);
            bool hasLibType = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "LibraryType", cancellationToken).ConfigureAwait(false);
            bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", cancellationToken).ConfigureAwait(false);
            bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", cancellationToken).ConfigureAwait(false);
            string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
            string sourcesExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
            string birthPlaceExpr = hasBirthPlace ? "COALESCE(a.BirthPlace,'')" : "''";
            string sourceFilter = hasSourceCol ? " AND COALESCE(a.Source,'Scraper')<>'User'" : "";
            string genderFilter = hasGenderCol ? " AND COALESCE(a.Gender,0)<>1" : "";

            await using SqliteCommand cmd = conn.CreateCommand();
            string kwClause = string.IsNullOrWhiteSpace(trimmedQuery)
                ? ""
                : " AND (a.Name LIKE $kw OR COALESCE(a.Alias,'') LIKE $kw OR COALESCE(a.Description,'') LIKE $kw)";
            if (!string.IsNullOrWhiteSpace(trimmedQuery))
                cmd.Parameters.AddWithValueSafe("$kw", $"%{trimmedQuery}%");
            cmd.CommandText = $"""
                SELECT a.Id, a.Name, COALESCE(a.Alias,''), COALESCE(a.Description,''), {birthPlaceExpr}, {sourcesExpr},
                       (SELECT COUNT(DISTINCT ma2.MovieId)
                          FROM MovieActors ma2
                          JOIN MediaFiles mf2 ON mf2.MovieId=ma2.MovieId AND mf2.IsPrimary=1 AND mf2.MediaType='Video' AND COALESCE(mf2.ExistsState,'')<>'Missing'
                          JOIN Libraries l2 ON l2.Id=mf2.LibraryId AND l2.IsEnabled=1
                         WHERE ma2.ActorId=a.Id AND {libTypeExpr.Replace("l.", "l2.")}='Standard') AS StdMovieCnt
                  FROM Actors a
                 WHERE a.Id > 0{sourceFilter}{genderFilter}{kwClause}
                   AND EXISTS (
                       SELECT 1 FROM MovieActors ma
                         JOIN MediaFiles mf ON mf.MovieId=ma.MovieId AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                         JOIN Libraries l ON l.Id=mf.LibraryId AND l.IsEnabled=1
                        WHERE ma.ActorId=a.Id AND {libTypeExpr}='Standard'
                   )
                 ORDER BY StdMovieCnt DESC, a.Id DESC
                """;
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = r.GetInt64(0);
                string name = r.GetString(1).Trim();
                if (ActorNameSanitizer.IsDirtyUiActorName(name) || ActorNameSanitizer.IsAmateurPersonaName(name))
                    continue;
                string alias = r.GetString(2).Trim();
                string desc = r.GetString(3).Trim();
                string birthPlace = r.GetString(4).Trim();
                string sourcesJson = r.GetString(5);
                long movieCount = r.IsDBNull(6) ? 0 : r.GetInt64(6);

                Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(sourcesJson);
                bool descLocked = sources.TryGetValue("Description", out var dSrc) && dSrc.UserEdited;
                bool bpLocked = sources.TryGetValue("BirthPlace", out var bpSrc) && bpSrc.UserEdited;

                // Actor primary names are intentionally NOT translated by AI (keeps official stage names intact).
                const bool nameNeeds = false;
                bool descNeeds = !descLocked && NeedsChineseTranslation(desc);
                bool bpNeeds = !bpLocked && NeedsChineseTranslation(birthPlace);
                if (!descNeeds && !bpNeeds) continue;

                string descPreview = desc.Length > 100 ? desc[..100] + "…" : desc;
                candidates.Add(new(
                    id,
                    name,
                    string.IsNullOrWhiteSpace(alias) ? null : alias,
                    descPreview,
                    string.IsNullOrWhiteSpace(birthPlace) ? null : birthPlace,
                    nameNeeds,
                    descNeeds,
                    bpNeeds,
                    movieCount));
            }
        }

        AiUntranslatedActorCandidateDto[] pageItems = candidates.Skip(clampedOffset).Take(clampedLimit).ToArray();
        return new(pageItems, candidates.Count);
    }

    public async Task<IReadOnlyList<long>> ListAllUntranslatedActorIdsAsync(
        string? query = null,
        bool translateName = false,
        bool translateDescription = true,
        CancellationToken cancellationToken = default)
    {
        _ = translateName;
        if (!translateDescription) return [];
        string trimmedQuery = (query ?? string.Empty).Trim();
        var ids = new List<long>();
        await using SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        bool hasSourcesJson = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "ProfileFieldSourcesJson", cancellationToken).ConfigureAwait(false);
        bool hasBirthPlace = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "BirthPlace", cancellationToken).ConfigureAwait(false);
        bool hasSourceCol = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Source", cancellationToken).ConfigureAwait(false);
        bool hasGenderCol = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Gender", cancellationToken).ConfigureAwait(false);
        bool hasLibType = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "LibraryType", cancellationToken).ConfigureAwait(false);
        bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", cancellationToken).ConfigureAwait(false);
        bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", cancellationToken).ConfigureAwait(false);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        string sourcesExpr = hasSourcesJson ? "COALESCE(a.ProfileFieldSourcesJson,'')" : "''";
        string birthPlaceExpr = hasBirthPlace ? "COALESCE(a.BirthPlace,'')" : "''";
        string sourceFilter = hasSourceCol ? " AND COALESCE(a.Source,'Scraper')<>'User'" : "";
        string genderFilter = hasGenderCol ? " AND COALESCE(a.Gender,0)<>1" : "";

        await using SqliteCommand cmd = conn.CreateCommand();
        string kwClause = string.IsNullOrWhiteSpace(trimmedQuery)
            ? ""
            : " AND (a.Name LIKE $kw OR COALESCE(a.Alias,'') LIKE $kw OR COALESCE(a.Description,'') LIKE $kw)";
        if (!string.IsNullOrWhiteSpace(trimmedQuery))
            cmd.Parameters.AddWithValueSafe("$kw", $"%{trimmedQuery}%");
        cmd.CommandText = $"""
            SELECT a.Id, a.Name, COALESCE(a.Description,''), {birthPlaceExpr}, {sourcesExpr},
                   (SELECT COUNT(DISTINCT ma2.MovieId)
                      FROM MovieActors ma2
                      JOIN MediaFiles mf2 ON mf2.MovieId=ma2.MovieId AND mf2.IsPrimary=1 AND mf2.MediaType='Video' AND COALESCE(mf2.ExistsState,'')<>'Missing'
                      JOIN Libraries l2 ON l2.Id=mf2.LibraryId AND l2.IsEnabled=1
                     WHERE ma2.ActorId=a.Id AND {libTypeExpr.Replace("l.", "l2.")}='Standard') AS StdMovieCnt
              FROM Actors a
             WHERE a.Id > 0{sourceFilter}{genderFilter}{kwClause}
               AND EXISTS (
                   SELECT 1 FROM MovieActors ma
                     JOIN MediaFiles mf ON mf.MovieId=ma.MovieId AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                     JOIN Libraries l ON l.Id=mf.LibraryId AND l.IsEnabled=1
                    WHERE ma.ActorId=a.Id AND {libTypeExpr}='Standard'
               )
             ORDER BY StdMovieCnt DESC, a.Id DESC
            """;
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long id = r.GetInt64(0);
            string name = r.GetString(1).Trim();
            if (ActorNameSanitizer.IsDirtyUiActorName(name) || ActorNameSanitizer.IsAmateurPersonaName(name))
                continue;
            string desc = r.GetString(2).Trim();
            string birthPlace = r.GetString(3).Trim();
            string sourcesJson = r.GetString(4);

            Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(sourcesJson);
            bool descLocked = sources.TryGetValue("Description", out var dSrc) && dSrc.UserEdited;
            bool bpLocked = sources.TryGetValue("BirthPlace", out var bpSrc) && bpSrc.UserEdited;

            bool descNeeds = translateDescription && !descLocked && NeedsChineseTranslation(desc);
            bool bpNeeds = translateDescription && !bpLocked && NeedsChineseTranslation(birthPlace);
            if (descNeeds || bpNeeds) ids.Add(id);
        }
        return ids;
    }

    public async Task<AiActorBatchTranslateResultDto> TranslateActorsBatchAsync(
        AiActorBatchTranslateCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        long[] ids = (command.ActorIds ?? []).Where(id => id > 0).Distinct().Take(20).ToArray();
        if (ids.Length == 0 || !command.TranslateDescription)
            return new("", 0, 0, 0, 0, []);

        (AiProviderSettingsDto cfg, ProviderNetworkSettingsDto network) = await ReadRequiredSettingsAsync().ConfigureAwait(false);

        var loaded = new List<(long ActorId, string Name, string? Alias, string Description, string BirthPlace, string SourcesJson, bool WantName, bool WantDesc, bool WantBirthPlace)>();
        var skippedResults = new Dictionary<long, AiActorBatchTranslateItemResultDto>();

        await using (SqliteConnection conn = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false))
        {
            bool hasSourcesJson = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "ProfileFieldSourcesJson", cancellationToken).ConfigureAwait(false);
            bool hasBirthPlace = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "BirthPlace", cancellationToken).ConfigureAwait(false);
            bool hasSourceCol = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Source", cancellationToken).ConfigureAwait(false);
            bool hasGenderCol = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "Gender", cancellationToken).ConfigureAwait(false);
            bool hasLibType = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "LibraryType", cancellationToken).ConfigureAwait(false);
            bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsFolder", cancellationToken).ConfigureAwait(false);
            bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(conn, "Libraries", "IsReadOnlySidecar", cancellationToken).ConfigureAwait(false);
            string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
            string sourcesExpr = hasSourcesJson ? "COALESCE(ProfileFieldSourcesJson,'')" : "''";
            string birthPlaceExpr = hasBirthPlace ? "COALESCE(BirthPlace,'')" : "''";
            string sourceExpr = hasSourceCol ? "COALESCE(Source,'Scraper')" : "'Scraper'";
            string genderExpr = hasGenderCol ? "COALESCE(Gender,0)" : "0";

            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT Id, Name, COALESCE(Alias,''), COALESCE(Description,''), {birthPlaceExpr}, {sourcesExpr}, {sourceExpr}, {genderExpr},
                       EXISTS(
                           SELECT 1 FROM MovieActors ma
                             JOIN MediaFiles mf ON mf.MovieId=ma.MovieId AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                             JOIN Libraries l ON l.Id=mf.LibraryId AND l.IsEnabled=1
                            WHERE ma.ActorId=Actors.Id
                       ) AS HasActiveMovie,
                       EXISTS(
                           SELECT 1 FROM MovieActors ma
                             JOIN MediaFiles mf ON mf.MovieId=ma.MovieId AND mf.IsPrimary=1 AND mf.MediaType='Video' AND COALESCE(mf.ExistsState,'')<>'Missing'
                             JOIN Libraries l ON l.Id=mf.LibraryId AND l.IsEnabled=1
                            WHERE ma.ActorId=Actors.Id AND {libTypeExpr}='Standard'
                       ) AS InStandardLib
                  FROM Actors
                 WHERE Id IN (SELECT value FROM json_each($ids))
                """;
            cmd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
            await using SqliteDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = r.GetInt64(0);
                string name = r.GetString(1).Trim();
                string alias = r.GetString(2).Trim();
                string desc = r.GetString(3).Trim();
                string birthPlace = r.GetString(4).Trim();
                string sourcesJson = r.GetString(5);
                string source = r.GetString(6);
                int gender = r.GetInt32(7);
                bool hasActiveMovie = !r.IsDBNull(8) && r.GetInt64(8) == 1;
                bool inStandardLib = !r.IsDBNull(9) && r.GetInt64(9) == 1;

                if (string.Equals(source, "User", StringComparison.OrdinalIgnoreCase))
                {
                    skippedResults[id] = new(id, name, false, false, false, false, null, "自定义演员不参与 AI 自动翻译，已跳过");
                    continue;
                }
                if (hasActiveMovie && !inStandardLib)
                {
                    skippedResults[id] = new(id, name, false, false, false, false, null, "未关联标准媒体库影片，已跳过");
                    continue;
                }
                if (gender == 1 || ActorNameSanitizer.IsDirtyUiActorName(name) || ActorNameSanitizer.IsAmateurPersonaName(name))
                {
                    skippedResults[id] = new(id, name, false, false, false, false, null, "非标准女优名称，已跳过");
                    continue;
                }

                Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(sourcesJson);
                bool descLocked = sources.TryGetValue("Description", out var dSrc) && dSrc.UserEdited;
                bool bpLocked = sources.TryGetValue("BirthPlace", out var bpSrc) && bpSrc.UserEdited;

                // Never overwrite actor primary names with AI translations; only translate description and birthPlace.
                const bool wantName = false;
                bool wantDesc = command.TranslateDescription && !descLocked && NeedsChineseTranslation(desc);
                bool wantBp = command.TranslateDescription && !bpLocked && NeedsChineseTranslation(birthPlace);
                if (!wantDesc && !wantBp)
                {
                    skippedResults[id] = new(id, name, false, false, false, false, null, "简介与出生地已为中文、为空或已锁定，已跳过");
                    continue;
                }
                loaded.Add((id, name, string.IsNullOrWhiteSpace(alias) ? null : alias, desc, birthPlace, sourcesJson, wantName, wantDesc, wantBp));
            }
        }

        if (loaded.Count == 0)
        {
            AiActorBatchTranslateItemResultDto[] orderedOnlySkipped = ids
                .Select(id => skippedResults.TryGetValue(id, out var s) ? s : new(id, "", false, false, false, false, null, "演员不存在"))
                .ToArray();
            return new(cfg.Model, ids.Length, 0, orderedOnlySkipped.Length, 0, orderedOnlySkipped);
        }

        string systemPrompt = """
            You are a professional Japanese/English-to-Simplified-Chinese actor biography & birthplace translator.
            Rules:
            - Do NOT translate or modify actor stage names; always return `"name": ""`.
            - For `description` and `birthPlace` (when requested): translate naturally into fluent Simplified Chinese (e.g., 東京都 -> 日本东京都).
            - Leave unrequested or empty fields as "".
            Reply strictly with valid JSON:
            {"items":[{"actorId":1,"name":"","description":"...","birthPlace":"..."}]}
            """;
        string lines = string.Join("\n", loaded.Select(item =>
            $"- actorId={item.ActorId} | actor={item.Name} | birthPlace={(item.WantBirthPlace ? item.BirthPlace : "")} | description={(item.WantDesc ? (item.Description.Length > 450 ? item.Description[..450] : item.Description) : "")}"));

        AiCallResult call = await CompleteJsonWithTransientRetryAsync(
            cfg,
            network,
            systemPrompt,
            $"Actors:\n{lines}",
            allowWebSearch: false,
            cancellationToken: cancellationToken,
            taskTier: AiReasoningTaskTier.Low,
            feature: "actor_translate_batch").ConfigureAwait(false);

        if (!call.Success || string.IsNullOrWhiteSpace(call.JsonText))
            throw new InvalidOperationException(call.ErrorMessage ?? "AI 批量翻译演员失败。");

        var parsedByActor = new Dictionary<long, (string Name, string Description, string BirthPlace)>();
        using (JsonDocument doc = JsonDocument.Parse(call.JsonText, new JsonDocumentOptions { AllowTrailingCommas = true }))
        {
            if (doc.RootElement.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in itemsEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("actorId", out JsonElement idEl)) continue;
                    long aid = 0;
                    bool okId = idEl.ValueKind == JsonValueKind.Number
                        ? idEl.TryGetInt64(out aid)
                        : idEl.ValueKind == JsonValueKind.String && long.TryParse(idEl.GetString(), out aid);
                    if (!okId || aid <= 0) continue;
                    parsedByActor[aid] = (
                        CleanText(TryGetString(entry, "name")),
                        CleanText(TryGetString(entry, "description")),
                        CleanText(TryGetString(entry, "birthPlace")));
                }
            }
        }

        var resultById = new Dictionary<long, AiActorBatchTranslateItemResultDto>(skippedResults);
        bool anyPersisted = false;
        string now = DateTimeOffset.UtcNow.ToString("O");

        await SqliteBusyRetry.ExecuteAsync(async ct =>
        {
            await using var conn = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            bool hasSourcesJson = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "ProfileFieldSourcesJson", ct, tx).ConfigureAwait(false);
            bool hasBirthPlace = await SqlitePriority.ColumnExistsAsync(conn, "Actors", "BirthPlace", ct, tx).ConfigureAwait(false);

            // Preload canonical keys of all actors so collision checks catch spacing/case variants & alias conflicts.
            var existingByCanon = new Dictionary<string, long>(StringComparer.Ordinal);
            await using (var allCmd = conn.CreateCommand())
            {
                allCmd.Transaction = tx;
                allCmd.CommandText = "SELECT Id, Name FROM Actors WHERE Id > 0";
                await using var ar = await allCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await ar.ReadAsync(ct).ConfigureAwait(false))
                {
                    string c = ActorCatalogService.CanonicalKey(ar.GetString(1));
                    if (c.Length > 0 && !existingByCanon.ContainsKey(c))
                        existingByCanon[c] = ar.GetInt64(0);
                }
            }

            foreach (var item in loaded)
            {
                if (!parsedByActor.TryGetValue(item.ActorId, out var translated))
                {
                    resultById[item.ActorId] = new(item.ActorId, item.Name, false, false, false, false, null, "AI 未返回该演员译文");
                    continue;
                }

                string candidateName = translated.Name.Length is >= 2 and <= 100 ? translated.Name : "";
                bool candidateSafe = !string.IsNullOrWhiteSpace(candidateName)
                    && !ActorNameSanitizer.IsDirtyUiActorName(candidateName)
                    && !ActorNameSanitizer.IsAmateurPersonaName(candidateName)
                    && !ActorNameSanitizer.IsUltraShortGenericName(candidateName)
                    && candidateName.IndexOfAny(['(', ')', '（', '）', '[', ']', '【', '】']) < 0;
                bool applyName = item.WantName && candidateSafe
                    && !string.Equals(candidateName, item.Name, StringComparison.Ordinal)
                    && !string.Equals(ActorCatalogService.CanonicalKey(candidateName), ActorCatalogService.CanonicalKey(item.Name), StringComparison.Ordinal);
                bool applyDesc = item.WantDesc && !string.IsNullOrWhiteSpace(translated.Description)
                    && !string.Equals(translated.Description, item.Description, StringComparison.Ordinal);
                bool applyBp = hasBirthPlace && item.WantBirthPlace && !string.IsNullOrWhiteSpace(translated.BirthPlace)
                    && !string.Equals(translated.BirthPlace, item.BirthPlace, StringComparison.Ordinal);

                string? collisionNote = null;
                if (item.WantName && !string.IsNullOrWhiteSpace(translated.Name) && !candidateSafe)
                {
                    collisionNote = $"AI 返回的姓名「{translated.Name}」过短或含括号注释，已拦截";
                }
                if (applyName)
                {
                    string normalizedTarget = NormalizeActorKey(candidateName);
                    string targetCanon = ActorCatalogService.CanonicalKey(candidateName);
                    bool canonCollision = existingByCanon.TryGetValue(targetCanon, out long canonOwnerId) && canonOwnerId != item.ActorId;
                    if (!canonCollision)
                    {
                        await using var dupCmd = conn.CreateCommand();
                        dupCmd.Transaction = tx;
                        dupCmd.CommandText = "SELECT Id FROM Actors WHERE NormalizedName=$norm AND Id<>$id LIMIT 1";
                        dupCmd.Parameters.AddWithValueSafe("$norm", normalizedTarget);
                        dupCmd.Parameters.AddWithValueSafe("$id", item.ActorId);
                        object? dup = await dupCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                        canonCollision = dup is not null and not DBNull;
                    }
                    if (canonCollision)
                    {
                        applyName = false;
                        collisionNote = $"目标中文名「{candidateName}」已存在，请先使用演员查重合并";
                    }
                }

                if (!applyName && !applyDesc && !applyBp)
                {
                    resultById[item.ActorId] = new(item.ActorId, item.Name, false, false, false, false, null, collisionNote ?? "译文与原文一致，未修改");
                    continue;
                }

                string finalName = applyName ? candidateName : item.Name;
                string? finalAlias = applyName
                    ? ActorCatalogService.MergeAliasStrings(item.Alias, item.Name, finalName)
                    : item.Alias;
                string finalNormalized = NormalizeActorKey(finalName);

                Dictionary<string, ActorProfileFieldSource> sources = ActorProfileService.ParseSources(item.SourcesJson);
                if (applyName)
                {
                    sources["Name"] = new("AI", now, false);
                    existingByCanon[ActorCatalogService.CanonicalKey(finalName)] = item.ActorId;
                }
                if (applyDesc) sources["Description"] = new("AI", now, false);
                if (applyBp) sources["BirthPlace"] = new("AI", now, false);

                var setClauses = new List<string> { "UpdatedAt=$at" };
                await using (var updateCmd = conn.CreateCommand())
                {
                    updateCmd.Transaction = tx;
                    updateCmd.Parameters.AddWithValueSafe("$at", now);
                    updateCmd.Parameters.AddWithValueSafe("$id", item.ActorId);
                    if (applyName)
                    {
                        setClauses.Add("Name=$name");
                        setClauses.Add("NormalizedName=$norm");
                        setClauses.Add("SortName=$name");
                        setClauses.Add("Alias=$alias");
                        updateCmd.Parameters.AddWithValueSafe("$name", finalName);
                        updateCmd.Parameters.AddWithValueSafe("$norm", finalNormalized);
                        updateCmd.Parameters.AddWithValueSafe("$alias", (object?)finalAlias ?? DBNull.Value);
                    }
                    if (applyDesc)
                    {
                        setClauses.Add("Description=$desc");
                        updateCmd.Parameters.AddWithValueSafe("$desc", translated.Description);
                    }
                    if (applyBp)
                    {
                        setClauses.Add("BirthPlace=$bp");
                        updateCmd.Parameters.AddWithValueSafe("$bp", translated.BirthPlace);
                    }
                    if (hasSourcesJson)
                    {
                        setClauses.Add("ProfileFieldSourcesJson=$sources");
                        updateCmd.Parameters.AddWithValueSafe("$sources", JsonSerializer.Serialize(sources, JsonOptions));
                    }
                    updateCmd.CommandText = $"UPDATE Actors SET {string.Join(", ", setClauses)} WHERE Id=$id";
                    await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var audit = conn.CreateCommand())
                {
                    audit.Transaction = tx;
                    audit.CommandText = "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES('AiTranslate','Actor',$id,$before,$after,$at)";
                    audit.Parameters.AddWithValueSafe("$id", item.ActorId);
                    audit.Parameters.AddWithValueSafe("$before", JsonSerializer.Serialize(new { Name = item.Name, Alias = item.Alias }));
                    audit.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(new { Name = applyName ? finalName : null, Alias = applyName ? finalAlias : null, Description = applyDesc ? translated.Description : null, BirthPlace = applyBp ? translated.BirthPlace : null }));
                    audit.Parameters.AddWithValueSafe("$at", now);
                    await audit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                anyPersisted = true;
                var labels = new List<string>();
                if (applyName) labels.Add("姓名");
                if (applyDesc) labels.Add("简介");
                if (applyBp) labels.Add("出生地");
                string msg = $"已译：{string.Join("、", labels)}" + (collisionNote is not null ? $"（{collisionNote}）" : "");
                resultById[item.ActorId] = new(item.ActorId, item.Name, true, applyName, applyDesc, applyBp, applyName ? finalName : null, msg);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }, cancellationToken, maxAttempts: 4).ConfigureAwait(false);

        if (anyPersisted)
        {
            SmartOrganizationReader.Invalidate(databasePath);
            LibraryCacheVersion.BumpMetadata(databasePath);
        }

        AiActorBatchTranslateItemResultDto[] ordered = ids
            .Select(id => resultById.TryGetValue(id, out var res) ? res : new(id, "", false, false, false, false, null, "演员不存在"))
            .ToArray();
        int translatedCount = ordered.Count(r => r.Changed);
        return new(cfg.Model, ids.Length, translatedCount, ordered.Length - translatedCount, call.ElapsedMs, ordered);
    }

    private static string NormalizeActorKey(string value) =>
        string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private sealed record CachedSharedEnrichFact(
        string? Code,
        string? Title,
        string? OriginalTitle,
        string? Description,
        string? ReleaseDate,
        string? Director,
        string? Studio,
        string? Series,
        IReadOnlyList<string>? Actors,
        IReadOnlyList<string>? Genres,
        double Confidence,
        string? Notes,
        string? SourceUrl,
        IReadOnlyList<AiSourceCitation>? Sources = null,
        IReadOnlyList<CachedImageCandidate>? DiscoveredImages = null);

    private sealed record CachedMovieEnrichPayload(
        string? Code,
        string? Title,
        string? OriginalTitle,
        string? ReleaseDate,
        string? Studio,
        string? Director,
        string? Series,
        string? Description,
        IReadOnlyList<string>? Actors,
        IReadOnlyList<string>? SuggestedTags,
        string? SuggestedShortStem,
        double Confidence,
        string? Notes,
        IReadOnlyList<AiSourceCitation>? Sources,
        IReadOnlyList<CachedImageCandidate>? DiscoveredImages = null);

    private sealed record CachedWebEnrichPayload(
        string? Code,
        string? Title,
        string? OriginalTitle,
        string? Description,
        string? ReleaseDate,
        string? Director,
        string? Studio,
        string? Series,
        IReadOnlyList<string>? Actors,
        IReadOnlyList<string>? Genres,
        double Confidence,
        string? SourceUrl,
        IReadOnlyList<AiSourceCitation>? Sources = null,
        IReadOnlyList<CachedImageCandidate>? DiscoveredImages = null);

    private sealed record CachedActorProfilePayload(
        string? MatchedName,
        string? BirthDate,
        int? HeightCm,
        string? Cup,
        string? BirthPlace,
        string? ActivityPeriod,
        string? Description,
        IReadOnlyList<string>? Aliases,
        string? Measurements,
        string? BloodType,
        string? DebutDate,
        string? SourceUrl,
        double Confidence);

    private sealed record CachedShortenPayload(string Stem);

    private sealed record CachedNaturalSearchPayload(
        string StructuredQuery,
        string? Sort,
        string Explanation,
        IReadOnlyList<AiNaturalSearchChipDto> Chips,
        bool UsedAi);
}
