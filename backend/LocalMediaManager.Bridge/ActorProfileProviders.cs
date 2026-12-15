using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public interface IActorProfileProvider
{
    string Name { get; }
    Task<IReadOnlyList<ActorProfileCandidate>> SearchAsync(string name, IReadOnlyList<string> aliases, WebMetadataSettingsDto settings, CancellationToken cancellationToken);
    Task<ProviderConnectionResult> TestConnectionAsync(WebMetadataSettingsDto settings, CancellationToken cancellationToken);
}

public sealed record ActorProfilePreview(long ActorId, IReadOnlyList<ActorProfileCandidate> Candidates, IReadOnlyList<string> Warnings,
    IReadOnlyList<string>? AttemptedSources = null);
public sealed record ActorProfileCompleteCommand(string? Search = null, int Limit = 24, bool AllActors = false, long? ActorId = null);
public sealed record ActorProfileCompleteResult(int Checked, int UpdatedProfiles, int DownloadedAvatars, int Skipped, IReadOnlyList<string> Warnings);
public sealed record ActorProfileCompleteLaunchResult(long TaskId, string Status, int TotalItems, string Message);
public sealed record ActorAvatarRefreshResult(long ActorId, bool Downloaded, string AvatarFetchStatus, string Message);
public sealed record AiActorProfileCompleteResultDto(
    bool Success,
    bool Changed,
    string Model,
    IReadOnlyList<string> UpdatedFields,
    int AddedAliases,
    string Message);

public sealed class ActorProfileProviderService(string databasePath, MetadataProviderSettingsService settings, MinnanoActorProfileProvider minnano,
    WikipediaJpActorProfileProvider wikipedia, ActorProfileService profiles, MovieImageImporter? imageImporter = null, JavBusProvider? javBus = null,
    AmaneActorProfileProvider? amane = null, MetaTubeActorProfileProvider? metaTube = null, AiMetadataService? aiService = null)
{
    public Task<ActorProfilePreview> PreviewAsync(long actorId, string? source, CancellationToken cancellationToken) =>
        PreviewCoreAsync(actorId, source, stopWhenComplete: false, cancellationToken);

    private sealed record ActorExistingState(string Name, IReadOnlyList<string> Aliases, bool HasBirth, bool HasHeight, bool HasCup, bool HasDesc, bool HasAvatar,
        string AvatarFetchStatus = "Unknown",
        bool HasMeasurements = false, bool HasBloodType = false, bool HasDebutDate = false, bool HasSourceUrl = false,
        bool HasExtendedChecked0043 = false);

    private async Task<ActorProfilePreview> PreviewCoreAsync(long actorId, string? source, bool stopWhenComplete, CancellationToken cancellationToken, ActorExistingState? existing = null)
    {
        if (actorId <= 0) throw new ArgumentOutOfRangeException(nameof(actorId));
        ActorExistingState actor = existing ?? await ReadActorStateAsync(actorId, cancellationToken);
        var candidates = new List<ActorProfileCandidate>();
        var warnings = new List<string>();
        var attemptedSources = new List<string>();
        if (aiService is not null && (string.IsNullOrWhiteSpace(source) || string.Equals(source, "AI", StringComparison.OrdinalIgnoreCase))) {
            try {
                ActorProfileCandidate? aiCandidate = await aiService.TryLookupActorProfileAsync(actor.Name, actor.Aliases, cancellationToken);
                if (aiCandidate is not null && aiCandidate.Confidence >= 0.85) {
                    attemptedSources.Add("AI");
                    candidates.Add(aiCandidate);
                }
            } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                attemptedSources.Add("AI");
                warnings.Add($"AI: {SafeError(error)}");
            }
        }
        foreach ((IActorProfileProvider provider, WebMetadataSettingsDto providerSettings) in await ProvidersAsync(source)) {
            if (!providerSettings.Enabled) continue;
            attemptedSources.Add(provider.Name);
            try {
                candidates.AddRange((await provider.SearchAsync(actor.Name, actor.Aliases, providerSettings, cancellationToken))
                    .Where(candidate => candidate.Confidence >= 0.85));
                if (stopWhenComplete && HasCompleteCoreProfile(actor, candidates))
                    break;
            } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                string detail = SafeError(error);
                string formatted = detail.StartsWith($"{provider.Name}:", StringComparison.OrdinalIgnoreCase)
                    || detail.StartsWith($"{provider.Name} ", StringComparison.OrdinalIgnoreCase)
                    ? detail
                    : $"{provider.Name}: {detail}";
                warnings.Add(formatted);
            }
        }
        return new(actorId, candidates, warnings, attemptedSources);
    }

    private static bool HasCompleteCoreProfile(ActorExistingState existing, IReadOnlyList<ActorProfileCandidate> candidates)
    {
        if (!candidates.Any(c => c.Confidence >= 0.95 || candidates.Count == 1)) return false;
        bool hasBirth = existing.HasBirth || candidates.Any(c => ActorProfileService.IsValidStoredDate(c.Profile.BirthDate));
        bool hasHeight = existing.HasHeight || candidates.Any(c => c.Profile.HeightCm is >= 100 and <= 250);
        bool hasCup = existing.HasCup || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.Cup));
        bool hasAvatar = existing.HasAvatar || candidates.Any(c => c.Confidence >= 0.9 && !string.IsNullOrWhiteSpace(c.Profile.AvatarUrl));
        bool hasMeasurements = existing.HasMeasurements || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.Measurements));
        return hasBirth && hasHeight && hasCup && hasMeasurements && hasAvatar;
    }

    public async Task<AiActorProfileCompleteResultDto> CompleteWithAiAsync(long actorId, CancellationToken cancellationToken)
    {
        if (actorId <= 0) throw new ArgumentOutOfRangeException(nameof(actorId));
        if (aiService is null)
            throw new InvalidOperationException("AI 服务未初始化。");

        AiProviderStatusDto status = await aiService.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.Configured)
            throw new ArgumentException("请先在「AI 智能助手 → 配置 AI 服务」完整填写并开启 AI 服务。");

        ActorExistingState actor = await ReadActorStateAsync(actorId, cancellationToken).ConfigureAwait(false);
        if (ActorNameSanitizer.IsUltraShortGenericName(actor.Name))
        {
            return new(false, false, status.Model, [], 0,
                "该演员名称过短或为泛用名（如单字/两字假名/常见词），无法唯一确定身份；为避免错配他人资料已自动跳过，如需资料请手动编辑。");
        }
        ActorProfileCandidate? candidate = await aiService.TryLookupActorProfileAsync(
            actor.Name,
            actor.Aliases,
            cancellationToken,
            manualRequest: true,
            bypassCache: false).ConfigureAwait(false);

        if (candidate is null)
        {
            return new(false, false, status.Model, [], 0, "AI 未检索到足够可靠的简介或常用别名信息。");
        }

        ActorProfileCandidate mergeCandidate = candidate with { Confidence = Math.Max(candidate.Confidence, 0.85) };
        ActorProfileMergeResult mergeResult = await ApplyAsync(actorId, mergeCandidate, cancellationToken).ConfigureAwait(false);
        ActorExistingState updatedState = await ReadActorStateAsync(actorId, cancellationToken).ConfigureAwait(false);
        int addedAliases = Math.Max(0, updatedState.Aliases.Count - actor.Aliases.Count);

        var labels = new List<string>();
        foreach (string field in mergeResult.UpdatedFields)
        {
            if (field.Equals("Description", StringComparison.OrdinalIgnoreCase)) labels.Add("简介");
            else if (field.Equals("Alias", StringComparison.OrdinalIgnoreCase)) labels.Add(addedAliases > 0 ? $"别名 (+{addedAliases})" : "别名");
            else if (field.Equals("BirthDate", StringComparison.OrdinalIgnoreCase)) labels.Add("生日");
            else if (field.Equals("HeightCm", StringComparison.OrdinalIgnoreCase)) labels.Add("身高");
            else if (field.Equals("Cup", StringComparison.OrdinalIgnoreCase)) labels.Add("罩杯");
            else if (field.Equals("Measurements", StringComparison.OrdinalIgnoreCase)) labels.Add("三围");
            else if (field.Equals("BirthPlace", StringComparison.OrdinalIgnoreCase)) labels.Add("出生地");
            else if (field.Equals("DebutDate", StringComparison.OrdinalIgnoreCase)) labels.Add("出道日期");
            else if (field.Equals("ActivityPeriod", StringComparison.OrdinalIgnoreCase)) labels.Add("活跃时期");
            else if (field.Equals("BloodType", StringComparison.OrdinalIgnoreCase)) labels.Add("血型");
        }

        if (labels.Count == 0)
        {
            return new(true, false, status.Model, [], 0, "当前演员已有简介和已知别名均已完整（或已手动锁定），未改动。");
        }

        return new(
            true,
            true,
            status.Model,
            mergeResult.UpdatedFields,
            addedAliases,
            $"AI 已补充：{string.Join("、", labels.Distinct())}。");
    }

    public async Task<ActorProfileMergeResult> ApplyAsync(long actorId, ActorProfileCandidate candidate, CancellationToken cancellationToken)
    {
        ActorProfileMergeResult merged = await profiles.MergeAsync(actorId, candidate, cancellationToken);
        if (imageImporter is not null && !string.IsNullOrWhiteSpace(candidate.Profile.AvatarUrl)) {
            try {
                ActorExistingState state = await ReadActorStateAsync(actorId, cancellationToken);
                if (!state.HasAvatar) {
                    (string? bearerToken, string? restrictedOrigin, string? cookie) = await AvatarAuthForSourceAsync(candidate.Source);
                    MovieImageImportResult avatar = await imageImporter.ImportActorImagesAsync(
                        [new ActorImageImportTarget(actorId, state.Name, candidate.Profile.AvatarUrl!, candidate.Profile.FallbackAvatarUrls)],
                        candidate.Source, 25, overwrite: false, cancellationToken,
                        bearerToken: bearerToken, restrictedOrigin: restrictedOrigin, cookie: cookie,
                        network: await settings.ReadNetworkAsync());
                    if (avatar.ActorImagesDownloaded > 0) {
                        var fields = merged.UpdatedFields.Append("Avatar").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        return merged with { UpdatedFields = fields };
                    }
                }
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch {
                // Keep successfully merged text profile even if avatar download fails.
            }
        }
        return merged;
    }

    private async Task<(string? BearerToken, string? RestrictedOrigin, string? Cookie)> AvatarAuthForSourceAsync(string source)
    {
        if (source.Equals("Amane", StringComparison.OrdinalIgnoreCase)) {
            AmaneSettingsDto amaneSettings = await settings.ReadAmaneAsync();
            return (amaneSettings.ApiToken, amaneSettings.BaseUrl, null);
        }
        if (source.Equals("JavBus", StringComparison.OrdinalIgnoreCase)) {
            JavBusSettingsDto javBusSettings = await settings.ReadJavBusAsync();
            return (null, javBusSettings.BaseUrl, javBusSettings.Cookie);
        }
        return (null, null, null);
    }

    public async Task<ActorProfileCompleteResult> CompleteMissingAsync(ActorProfileCompleteCommand command, CancellationToken cancellationToken,
        Func<int, int, ActorProfileTarget, Task>? onActorStart = null,
        Func<ActorProfileTarget, string, Task>? onActorLog = null,
        Func<CancellationToken, Task<bool>>? shouldStop = null)
    {
        IReadOnlyList<ActorProfileTarget> targets = await ReadTargetsAsync(command, cancellationToken);
        int checkedCount = 0;
        int updatedProfiles = 0;
        int downloadedAvatars = 0;
        int skipped = 0;
        var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
        HashSet<string>? enabledAvatarSources = imageImporter is null ? null
            : (await ProvidersAsync(null))
                .Where(value => value.Item2.Enabled && value.Item2.DownloadImages)
                .Select(value => value.Item1.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        int startedIndex = 0;
        int stopped = 0;
        int parallelism = targets.Count > 1 ? 3 : 1;
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try {
            await Parallel.ForEachAsync(targets,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = stopCts.Token },
                async (actor, actorToken) => {
                    actorToken.ThrowIfCancellationRequested();
                    if (shouldStop is not null && await shouldStop(actorToken)) {
                        Interlocked.Exchange(ref stopped, 1);
                        stopCts.Cancel();
                        return;
                    }
                    int index = Interlocked.Increment(ref startedIndex);
                    if (onActorStart is not null) await onActorStart(index, targets.Count, actor);
                    Interlocked.Increment(ref checkedCount);
                    var localWarnings = new List<string>();
                    try {
                        ActorExistingState existingState = await ReadActorStateAsync(actor.Id, actorToken);
                        bool isSingleManual = command.ActorId is > 0;
                        if (ActorNameSanitizer.IsUltraShortGenericName(actor.Name)) {
                            if (onActorLog is not null)
                                await onActorLog(actor, "名称过短或为泛用名（如单字/两字假名/常见词），为避免错配他人资料与头像已自动跳过；如需资料请手动编辑。");
                            Interlocked.Increment(ref skipped);
                            return;
                        }
                        ActorProfilePreview preview = await PreviewCoreAsync(actor.Id, null, stopWhenComplete: !isSingleManual, actorToken, existingState);
                        foreach (string w in preview.Warnings) warnings.Enqueue(w);
                        if (onActorLog is not null)
                            foreach (string warning in preview.Warnings) await onActorLog(actor, warning);
                        ActorProfileCandidate? candidate = SelectSafeAnchorCandidate(actor.Name, preview.Candidates);
                        if (candidate is null) {
                            string sourcesSummary = preview.AttemptedSources is { Count: > 0 }
                                ? $"已查询来源（{string.Join("、", preview.AttemptedSources)}），暂无可自动匹配的资料。"
                                : "未启用任何演员资料来源，无法补全资料。";
                            if (preview.AttemptedSources is null or { Count: 0 })
                                warnings.Enqueue($"{actor.Name}: {sourcesSummary}");
                            if (onActorLog is not null) await onActorLog(actor, sourcesSummary);
                            if (preview.Warnings.Count == 0 && !existingState.HasExtendedChecked0043)
                                await profiles.MarkExtendedProfileCheckedAsync(actor.Id, actorToken);
                            (int javBusAvatars, bool javBusPlaceholder, string? javBusError) = existingState.HasAvatar
                                ? (0, false, (string?)null)
                                : await TryDownloadJavBusActorAvatarWithOutcomeAsync(actor, localWarnings, onActorLog, actorToken);
                            foreach (string w in localWarnings) warnings.Enqueue(w);
                            Interlocked.Add(ref downloadedAvatars, javBusAvatars);
                            if (!existingState.HasAvatar) {
                                if (javBusAvatars > 0)
                                    await UpdateAvatarFetchStateAsync(actor.Id, "Ready", null, actorToken);
                                else if (javBusPlaceholder && javBusError is null)
                                    await UpdateAvatarFetchStateAsync(actor.Id, "InvalidPlaceholder", "来源仅返回占位图，已拦截保存（可稍后重试或手动上传）", actorToken);
                                else if (preview.Warnings.Count > 0 || javBusError is not null)
                                    await UpdateAvatarFetchStateAsync(actor.Id, "TransientFailure", javBusError ?? preview.Warnings.FirstOrDefault(), actorToken);
                                else
                                    await UpdateAvatarFetchStateAsync(actor.Id, "NoSource", "已查来源暂未提供头像（可稍后重试或手动上传）", actorToken);
                            }
                            if (javBusAvatars == 0) Interlocked.Increment(ref skipped);
                            return;
                        }

                        List<ActorProfileCandidate> compatibleCandidates = preview.Candidates
                            .Where(value => value.Confidence >= 0.85 && IsSameActorIdentity(candidate, value, actor.Name))
                            .ToList();
                        var updatedFields = new List<string>();
                        foreach (ActorProfileCandidate item in compatibleCandidates) {
                            ActorProfileMergeResult merge = await profiles.MergeAsync(actor.Id, item, actorToken);
                            updatedFields.AddRange(merge.UpdatedFields);
                            if (item.Diagnostic is not null) {
                                RuntimeLogHub.WriteApp("Info", "ActorProfile",
                                    $"{actor.Name} [{item.Source}] {item.Diagnostic}; saved={string.Join(",", merge.UpdatedFields)}");
                            }
                        }
                        if (preview.Warnings.Count == 0 && !existingState.HasExtendedChecked0043)
                            await profiles.MarkExtendedProfileCheckedAsync(actor.Id, actorToken);
                        if (updatedFields.Count > 0) Interlocked.Increment(ref updatedProfiles);
                        if (onActorLog is not null)
                            await onActorLog(actor, updatedFields.Count > 0
                                ? $"已从 {string.Join("、", compatibleCandidates.Select(v => v.Source).Distinct())} 补全资料：{FormatActorProfileFields(updatedFields)}。"
                                : $"已核对 {candidate.Source}，现有资料已是最新。");

                        bool avatarReady = existingState.HasAvatar;
                        if (avatarReady) {
                            if (existingState.AvatarFetchStatus != "Ready")
                                await UpdateAvatarFetchStateAsync(actor.Id, "Ready", null, actorToken);
                        } else {
                            bool sawPlaceholder = false;
                            string? transientAvatarError = null;
                            if (imageImporter is not null && enabledAvatarSources is not null) {
                                foreach (ActorProfileCandidate avatarCandidate in compatibleCandidates
                                    .Where(value => value.Confidence >= 0.9 && !string.IsNullOrWhiteSpace(value.Profile.AvatarUrl)
                                        && enabledAvatarSources.Contains(value.Source))
                                    .DistinctBy(value => (value.Source, value.Profile.AvatarUrl))) {
                                    (string? bearerToken, string? restrictedOrigin, string? cookie) = await AvatarAuthForSourceAsync(avatarCandidate.Source);
                                    MovieImageImportResult avatar = await imageImporter.ImportActorImagesAsync(
                                        [new ActorImageImportTarget(actor.Id, actor.Name, avatarCandidate.Profile.AvatarUrl!, avatarCandidate.Profile.FallbackAvatarUrls)],
                                        avatarCandidate.Source, 25, overwrite: false, actorToken,
                                        bearerToken: bearerToken, restrictedOrigin: restrictedOrigin, cookie: cookie,
                                        network: await settings.ReadNetworkAsync());
                                    Interlocked.Add(ref downloadedAvatars, avatar.ActorImagesDownloaded);
                                    if (avatar.SawPlaceholder) sawPlaceholder = true;
                                    foreach (string w in avatar.Warnings) {
                                        if (!avatar.SawPlaceholder) {
                                            warnings.Enqueue(w);
                                            if (transientAvatarError is null)
                                                transientAvatarError = w;
                                        }
                                    }
                                    if (onActorLog is not null) {
                                        if (avatar.ActorImagesDownloaded > 0) await onActorLog(actor, $"演员头像已从 {avatarCandidate.Source} 补齐。");
                                        foreach (string warning in avatar.Warnings) await onActorLog(actor, $"{avatarCandidate.Source}: {warning}");
                                    }
                                    if (avatar.ActorImagesDownloaded > 0 || avatar.Warnings.Count == 0) {
                                        avatarReady = true;
                                        break;
                                    }
                                }
                            }
                            if (!avatarReady) {
                                (int javBusAvatars, bool javBusPlaceholder, string? javBusError) =
                                    await TryDownloadJavBusActorAvatarWithOutcomeAsync(actor, localWarnings, onActorLog, actorToken);
                                foreach (string w in localWarnings) warnings.Enqueue(w);
                                Interlocked.Add(ref downloadedAvatars, javBusAvatars);
                                if (javBusPlaceholder) sawPlaceholder = true;
                                if (javBusError is not null && transientAvatarError is null) transientAvatarError = javBusError;
                                if (javBusAvatars > 0) {
                                    avatarReady = true;
                                    await UpdateAvatarFetchStateAsync(actor.Id, "Ready", null, actorToken);
                                } else if (sawPlaceholder && transientAvatarError is null && preview.Warnings.Count == 0) {
                                    await UpdateAvatarFetchStateAsync(actor.Id, "InvalidPlaceholder", "来源仅返回占位图，批量补全已自动跳过（可单点重试）", actorToken);
                                } else if (transientAvatarError is not null || preview.Warnings.Count > 0) {
                                    await UpdateAvatarFetchStateAsync(actor.Id, "TransientFailure", transientAvatarError ?? preview.Warnings.FirstOrDefault(), actorToken);
                                } else {
                                    await UpdateAvatarFetchStateAsync(actor.Id, "NoSource", "已查来源均未提供头像，批量补全已自动跳过（可单点重试）", actorToken);
                                }
                                if (javBusAvatars == 0 && updatedFields.Count == 0) Interlocked.Increment(ref skipped);
                            } else {
                                await UpdateAvatarFetchStateAsync(actor.Id, "Ready", null, actorToken);
                            }
                        }
                    } catch (Exception error) when (error is not OperationCanceledException || !actorToken.IsCancellationRequested) {
                        Interlocked.Increment(ref skipped);
                        string message = $"{actor.Name}: {SafeError(error)}";
                        warnings.Enqueue(message);
                        if (onActorLog is not null) await onActorLog(actor, message);
                    }
                });
        } catch (OperationCanceledException) when (Volatile.Read(ref stopped) == 1 && !cancellationToken.IsCancellationRequested) {
            // Stopped gracefully due to pause/external command.
        }

        if (updatedProfiles > 0 || downloadedAvatars > 0)
            LibraryCacheVersion.BumpMetadata(databasePath);

        return new(checkedCount, updatedProfiles, downloadedAvatars, skipped, warnings.Take(8).ToArray());
    }

    private static string FormatActorProfileFields(IEnumerable<string> fields) =>
        string.Join("、", fields
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(field => field.ToLowerInvariant() switch {
                "birthdate" => "生日",
                "gender" => "性别",
                "heightcm" => "身高",
                "cup" => "罩杯",
                "birthplace" => "出生地",
                "activityperiod" => "活跃时期",
                "description" => "简介",
                "measurements" => "三围",
                "bloodtype" => "血型",
                "debutdate" => "出道日期",
                "sourceurl" => "来源链接",
                "alias" => "别名",
                "avatar" => "头像",
                _ => field,
            }));

    private static string LocalizeAvatarStatus(string? status) => status switch {
        "NoSource" => "暂无可用头像源",
        "InvalidPlaceholder" => "占位图已跳过",
        "TransientFailure" => "临时抓取失败",
        "Ready" => "已就绪",
        _ => status ?? "未知",
    };

    private async Task<IReadOnlyList<(IActorProfileProvider, WebMetadataSettingsDto)>> ProvidersAsync(string? source)
    {
        WebMetadataSettingsDto minnanoSettings = await settings.ReadMinnanoAsync();
        WebMetadataSettingsDto wikipediaSettings = await settings.ReadWikipediaJpAsync();
        var values = new List<(IActorProfileProvider, WebMetadataSettingsDto)> {
            (minnano, minnanoSettings),
        };
        int maxPrimaryPriority = 0;
        if (amane is not null) {
            AmaneSettingsDto amaneSettings = await settings.ReadAmaneAsync();
            maxPrimaryPriority = Math.Max(maxPrimaryPriority, amaneSettings.ActorProfilePriority);
            values.Add((amane, new WebMetadataSettingsDto(amaneSettings.Enabled, amaneSettings.ActorProfilePriority,
                amaneSettings.BaseUrl, Math.Min(amaneSettings.TimeoutSeconds, 35), 0, amaneSettings.ApiToken,
                amaneSettings.DownloadImages, amaneSettings.FillMissingOnly)));
        }
        if (metaTube is not null) {
            MetaTubeSettingsDto metaTubeSettings = await settings.ReadMetaTubeAsync();
            const int metaTubePriority = 4;
            maxPrimaryPriority = Math.Max(maxPrimaryPriority, metaTubePriority);
            values.Add((metaTube, new WebMetadataSettingsDto(metaTubeSettings.Enabled, metaTubePriority,
                metaTubeSettings.BaseUrl, Math.Min(metaTubeSettings.TimeoutSeconds, 30), 1, "",
                metaTubeSettings.DownloadImages, true)));
        }
        // Keep Wikipedia JP strictly after Amane / MetaTube even if an existing DB still stores legacy priority=2.
        int effectiveWikiPriority = Math.Max(wikipediaSettings.Priority, maxPrimaryPriority + 1);
        values.Add((wikipedia, wikipediaSettings with { Priority = effectiveWikiPriority }));
        values = values.OrderBy(item => item.Item2.Priority).ToList();
        return string.IsNullOrWhiteSpace(source) ? values : values.Where(item => item.Item1.Name.Equals(source, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public async Task<ActorAvatarRefreshResult> RefreshActorAvatarAsync(long actorId, CancellationToken cancellationToken)
    {
        if (actorId <= 0) throw new ArgumentOutOfRangeException(nameof(actorId));
        if (imageImporter is null)
            return new(actorId, false, "Unavailable", "头像下载组件未就绪。");

        ActorExistingState state = await ReadActorStateAsync(actorId, cancellationToken);
        if (ActorNameSanitizer.IsUltraShortGenericName(state.Name))
            return new(actorId, false, "NoSource", "该演员名称过短或为泛用名，为避免抓取他人头像已跳过自动拉取；请手动上传或从关联作品选封面。");
        var actor = new ActorProfileTarget(actorId, state.Name);
        ActorProfilePreview preview = await PreviewCoreAsync(actorId, null, stopWhenComplete: false, cancellationToken, state);
        HashSet<string> enabledAvatarSources = (await ProvidersAsync(null))
            .Where(value => value.Item2.Enabled && value.Item2.DownloadImages)
            .Select(value => value.Item1.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        ActorProfileCandidate? safeAnchor = SelectSafeAnchorCandidate(state.Name, preview.Candidates);
        IEnumerable<ActorProfileCandidate> safeAvatarCandidates = safeAnchor is null
            ? []
            : preview.Candidates.Where(value => value.Confidence >= 0.85
                && IsSameActorIdentity(safeAnchor, value, state.Name)
                && !string.IsNullOrWhiteSpace(value.Profile.AvatarUrl)
                && enabledAvatarSources.Contains(value.Source))
                .DistinctBy(value => (value.Source, value.Profile.AvatarUrl));

        bool sawPlaceholder = false;
        string? transientError = preview.Warnings.FirstOrDefault();
        foreach (ActorProfileCandidate avatarCandidate in safeAvatarCandidates) {
            (string? bearerToken, string? restrictedOrigin, string? cookie) = await AvatarAuthForSourceAsync(avatarCandidate.Source);
            MovieImageImportResult avatar = await imageImporter.ImportActorImagesAsync(
                [new ActorImageImportTarget(actorId, state.Name, avatarCandidate.Profile.AvatarUrl!, avatarCandidate.Profile.FallbackAvatarUrls)],
                avatarCandidate.Source, 25, overwrite: true, cancellationToken,
                bearerToken: bearerToken, restrictedOrigin: restrictedOrigin, cookie: cookie,
                network: await settings.ReadNetworkAsync());
            if (avatar.ActorImagesDownloaded > 0) {
                await UpdateAvatarFetchStateAsync(actorId, "Ready", null, cancellationToken);
                return new(actorId, true, "Ready", $"已从 {avatarCandidate.Source} 重新拉取演员头像。");
            }
            if (avatar.SawPlaceholder) sawPlaceholder = true;
            else if (avatar.Warnings.Count > 0 && transientError is null) transientError = avatar.Warnings[0];
        }

        var localWarnings = new List<string>();
        (int javBusAvatars, bool javBusPlaceholder, string? javBusError) =
            await TryDownloadJavBusActorAvatarWithOutcomeAsync(actor, localWarnings, null, cancellationToken, overwrite: true);
        if (javBusAvatars > 0) {
            await UpdateAvatarFetchStateAsync(actorId, "Ready", null, cancellationToken);
            return new(actorId, true, "Ready", "已从 JavBus 关联影片重新拉取演员头像。");
        }
        if (javBusPlaceholder) sawPlaceholder = true;
        if (javBusError is not null && transientError is null) transientError = javBusError;

        if (sawPlaceholder && transientError is null) {
            const string reason = "所有来源仅返回占位图，已拦截保存（批量补全将跳过）。";
            await UpdateAvatarFetchStateAsync(actorId, "InvalidPlaceholder", reason, cancellationToken);
            return new(actorId, false, "InvalidPlaceholder", reason);
        }
        if (transientError is not null) {
            await UpdateAvatarFetchStateAsync(actorId, "TransientFailure", transientError, cancellationToken);
            return new(actorId, false, "TransientFailure", $"头像拉取失败：{transientError}");
        }
        const string noSource = "已查来源均未提供可用头像（批量补全将自动跳过）。";
        await UpdateAvatarFetchStateAsync(actorId, "NoSource", noSource, cancellationToken);
        return new(actorId, false, "NoSource", noSource);
    }

    private async Task<(int Downloaded, bool SawPlaceholder, string? TransientError)> TryDownloadJavBusActorAvatarWithOutcomeAsync(
        ActorProfileTarget actor, List<string> warnings, Func<ActorProfileTarget, string, Task>? onActorLog,
        CancellationToken cancellationToken, bool overwrite = false)
    {
        if (javBus is null || imageImporter is null) return (0, false, null);
        JavBusSettingsDto javBusSettings = await settings.ReadJavBusAsync();
        if (!javBusSettings.Enabled || !javBusSettings.DownloadImages) return (0, false, null);

        ActorExistingState actorInfo = await ReadActorStateAsync(actor.Id, cancellationToken);
        IReadOnlyList<string> codes = await ReadRelatedMovieCodesAsync(actor.Id, cancellationToken);
        if (codes.Count == 0) {
            if (onActorLog is not null) await onActorLog(actor, "未找到可用于 JavBus 头像兜底的关联影片番号。");
            return (0, false, null);
        }

        MetadataProviderContext context = (await settings.ReadAllContextAsync(cancellationToken)) with {
            JavBus = javBusSettings,
            PreferredSource = "JavBus",
        };
        HashSet<string> names = ActorNameSanitizer.ExpandQueryNames(actorInfo.Name, actorInfo.Aliases)
            .Select(NormalizeActorName)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool sawPlaceholder = false;
        string? transientError = null;
        foreach (string code in codes.Take(5)) {
            try {
                MetadataSearchResult? result = (await javBus.SearchAsync(code, context, cancellationToken)).FirstOrDefault();
                if (result is null) continue;
                ProviderMetadata? metadata = await javBus.GetMetadataAsync(result, context, cancellationToken);
                ActorImageMetadata? image = metadata?.ActorImages?
                    .FirstOrDefault(value => names.Contains(NormalizeActorName(value.Name)));
                if (image is null) continue;

                MovieImageImportResult imported = await imageImporter.ImportActorImagesAsync(
                    [new ActorImageImportTarget(actor.Id, actorInfo.Name, image.ImageUrl)], "JavBus", javBusSettings.TimeoutSeconds, overwrite, cancellationToken,
                    restrictedOrigin: javBusSettings.BaseUrl, cookie: javBusSettings.Cookie,
                    network: await settings.ReadNetworkAsync());
                if (!imported.SawPlaceholder) warnings.AddRange(imported.Warnings);
                if (imported.SawPlaceholder) sawPlaceholder = true;
                else if (imported.Warnings.Count > 0 && transientError is null) transientError = imported.Warnings[0];
                if (onActorLog is not null) {
                    if (imported.ActorImagesDownloaded > 0)
                        await onActorLog(actor, $"演员头像已从 JavBus 关联影片 {code} 补齐。");
                    foreach (string warning in imported.Warnings) await onActorLog(actor, warning);
                }
                if (imported.ActorImagesDownloaded > 0 || imported.Warnings.Count == 0)
                    return (imported.ActorImagesDownloaded, sawPlaceholder, transientError);
            } catch (Exception error) when (error is not OperationCanceledException) {
                string reason = SafeError(error);
                if (transientError is null) transientError = reason;
                string warning = $"JavBus 头像兜底 {code}: {reason}";
                warnings.Add(warning);
                if (onActorLog is not null) await onActorLog(actor, warning);
            }
        }

        if (onActorLog is not null)
            await onActorLog(actor, transientError is null
                ? "JavBus 关联影片未提供该演员头像。"
                : "JavBus 关联影片未提供可成功下载的演员头像；请查看上方番号来源错误。");
        return (0, sawPlaceholder, transientError);
    }

    private async Task UpdateAvatarFetchStateAsync(long actorId, string status, string? reason, CancellationToken cancellationToken)
    {
        try {
            await using var connection = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, cancellationToken);
            if (!await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", cancellationToken))
                return;
            string at = DateTimeOffset.UtcNow.ToString("O");
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Actors SET AvatarFetchStatus=$status, AvatarFetchReason=$reason, AvatarCheckedAt=$at, UpdatedAt=$at WHERE Id=$id";
            command.Parameters.AddWithValueSafe("$status", status);
            command.Parameters.AddWithValueSafe("$reason", (object?)reason ?? DBNull.Value);
            command.Parameters.AddWithValueSafe("$at", at);
            command.Parameters.AddWithValueSafe("$id", actorId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        } catch (SqliteException) {
            // Do not fail actor profile completion if state persistence encounters an older schema.
        }
    }

    private async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(cancellationToken);
        await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadOnly, cancellationToken);
        return connection;
    }

    private static Task<bool> HasImageValidationColumnAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        SqlitePriority.ColumnExistsAsync(connection, "Images", "ValidationStatus", cancellationToken);

    private async Task<ActorExistingState> ReadActorStateAsync(long actorId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        bool hasValidationCol = await HasImageValidationColumnAsync(connection, cancellationToken);
        bool hasAvatarStatusCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", cancellationToken);
        bool hasExtendedCols = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements", cancellationToken);
        bool hasSourcesCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", cancellationToken);
        string validClause = hasValidationCol ? " AND COALESCE(ValidationStatus,'Valid')<>'Invalid'" : "";
        string avatarStatusExpr = hasAvatarStatusCol ? "COALESCE(AvatarFetchStatus,'Unknown')" : "'Unknown'";
        string extendedExpr = hasExtendedCols ? ",Measurements,BloodType,DebutDate,SourceUrl" : ",NULL,NULL,NULL,NULL";
        string sourcesExpr = hasSourcesCol ? ",ProfileFieldSourcesJson" : ",NULL";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Name, Alias, BirthDate, HeightCm, Cup, Description,
                   (SELECT FilePath FROM Images WHERE ActorId=Actors.Id AND ImageType='ActorAvatar' AND trim(COALESCE(FilePath,''))<>''{validClause} ORDER BY IsLocked DESC, IsPrimary DESC, Id LIMIT 1),
                   {avatarStatusExpr}{extendedExpr}{sourcesExpr}
              FROM Actors WHERE Id=$id AND Id>0
            """;
        command.Parameters.AddWithValueSafe("$id", actorId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException($"Actor {actorId} was not found.");
        string name = reader.GetString(0);
        string[] aliases = reader.IsDBNull(1) ? [] : reader.GetString(1).Split([',', '，', '/', '／'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        bool hasBirth = !reader.IsDBNull(2) && ActorProfileService.IsValidStoredDate(reader.GetString(2));
        bool hasHeight = !reader.IsDBNull(3) && reader.GetInt32(3) is >= 100 and <= 250;
        bool hasCup = !reader.IsDBNull(4) && !string.IsNullOrWhiteSpace(reader.GetString(4));
        bool hasDesc = !reader.IsDBNull(5) && !string.IsNullOrWhiteSpace(reader.GetString(5));
        string? avatarPath = reader.IsDBNull(6) ? null : reader.GetString(6);
        bool hasAvatar = !string.IsNullOrWhiteSpace(avatarPath) && MediaStoragePathCompatibility.ResolveExistingPath(avatarPath, imageImporter?.ImageRoot) is not null;
        string avatarFetchStatus = reader.IsDBNull(7) ? "Unknown" : reader.GetString(7);
        bool hasMeasurements = !reader.IsDBNull(8) && !string.IsNullOrWhiteSpace(reader.GetString(8));
        bool hasBloodType = !reader.IsDBNull(9) && !string.IsNullOrWhiteSpace(reader.GetString(9));
        bool hasDebutDate = !reader.IsDBNull(10) && ActorProfileService.IsValidStoredDate(reader.GetString(10));
        bool hasSourceUrl = !reader.IsDBNull(11) && !string.IsNullOrWhiteSpace(reader.GetString(11));
        string? sourcesJson = reader.IsDBNull(12) ? null : reader.GetString(12);
        bool hasExtendedChecked = !string.IsNullOrWhiteSpace(sourcesJson)
            && sourcesJson.Contains($"\"{ActorProfileService.ExtendedProfileChecked0043Marker}\"", StringComparison.Ordinal);
        return new(name, aliases, hasBirth, hasHeight, hasCup, hasDesc, hasAvatar, avatarFetchStatus,
            hasMeasurements, hasBloodType, hasDebutDate, hasSourceUrl, hasExtendedChecked);
    }

    internal async Task<IReadOnlyList<ActorProfileTarget>> ReadTargetsAsync(ActorProfileCompleteCommand command, CancellationToken cancellationToken)
    {
        if (command.ActorId is > 0) {
            string? actorName = await ReadActorNameByIdAsync(command.ActorId.Value, cancellationToken);
            return actorName is null ? [] : [new ActorProfileTarget(command.ActorId.Value, actorName)];
        }
        string search = command.AllActors ? "" : command.Search?.Trim() ?? "";
        int limit = command.AllActors ? int.MaxValue : Math.Clamp(command.Limit, 1, 50);
        return await ReadMissingActorsAsync(search, limit, cancellationToken);
    }

    internal async Task<string?> ReadActorNameByIdAsync(long actorId, CancellationToken cancellationToken)
    {
        if (actorId <= 0) return null;
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name FROM Actors WHERE Id=$id AND Id>0";
        command.Parameters.AddWithValueSafe("$id", actorId);
        object? raw = await command.ExecuteScalarAsync(cancellationToken);
        return raw is null or DBNull ? null : Convert.ToString(raw);
    }

    internal async Task<int> CountTargetsAsync(ActorProfileCompleteCommand command, CancellationToken cancellationToken)
    {
        if (command.ActorId is > 0)
            return await ReadActorNameByIdAsync(command.ActorId.Value, cancellationToken) is null ? 0 : 1;
        string search = command.AllActors ? "" : command.Search?.Trim() ?? "";
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        bool hasValidationCol = await HasImageValidationColumnAsync(connection, cancellationToken);
        bool hasAvatarStatusCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", cancellationToken);
        bool hasGenderCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Gender", cancellationToken);
        bool hasSourcesCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", cancellationToken);
        bool hasExtended0043 = hasSourcesCol
            && await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements", cancellationToken);
        var existsMemo = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        string? knownImageRoot = imageImporter?.ImageRoot;
        connection.CreateFunction("lmm_file_exists", (string? path) => {
            if (string.IsNullOrWhiteSpace(path)) return 0L;
            if (!existsMemo.TryGetValue(path, out bool exists)) existsMemo[path] = exists = MediaStoragePathCompatibility.ResolveExistingPath(path, knownImageRoot) is not null;
            return exists ? 1L : 0L;
        });
        connection.CreateFunction("lmm_skip_batch_actor", (string? actorName, object? gender, string? sourcesJson, string? alias) =>
            ShouldSkipInBatchCompletion(actorName, gender, sourcesJson, alias) ? 1L : 0L);
        string genderExpr = hasGenderCol ? "a.Gender" : "NULL";
        string sourcesExpr = hasSourcesCol ? "a.ProfileFieldSourcesJson" : "NULL";
        string nonStandardCustomExclusion = await BuildNonStandardCustomExclusionClauseAsync(connection, cancellationToken);
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM Actors a WHERE {BuildMissingActorPredicate(hasValidationCol, hasAvatarStatusCol, hasExtended0043)} AND lmm_skip_batch_actor(a.Name, {genderExpr}, {sourcesExpr}, a.Alias)=0 {nonStandardCustomExclusion}";
        count.Parameters.AddWithValueSafe("$search", search);
        count.Parameters.AddWithValueSafe("$like", $"%{EscapeLike(search)}%");
        int total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));
        return command.AllActors ? total : Math.Min(total, Math.Clamp(command.Limit, 1, 50));
    }

    internal static readonly string MissingActorPredicate = BuildMissingActorPredicate(hasValidationStatus: true);

    internal static string BuildMissingActorPredicate(bool hasValidationStatus, bool hasAvatarFetchStatus = false, bool hasExtended0043 = false)
    {
        string validClause = hasValidationStatus ? " AND COALESCE(i.ValidationStatus,'Valid')<>'Invalid'" : "";
        _ = hasAvatarFetchStatus;
        const string avatarSkipClause = "";
        string extendedMissingClause = hasExtended0043
            ? $"""
                OR (COALESCE(a.ProfileFieldSourcesJson,'') NOT LIKE '%"{ActorProfileService.ExtendedProfileChecked0043Marker}"%'
                    AND (trim(COALESCE(a.Description,''))='' OR trim(COALESCE(a.Measurements,''))='' OR trim(COALESCE(a.BloodType,''))='' OR trim(COALESCE(a.DebutDate,''))='' OR a.DebutDate LIKE '000%' OR trim(COALESCE(a.SourceUrl,''))=''))
               """
            : "";
        return $"""
        a.Id>0
        AND ($search='' OR a.Name LIKE $like ESCAPE '\' OR COALESCE(a.Alias,'') LIKE $like ESCAPE '\')
        AND (
             a.BirthDate IS NULL OR trim(COALESCE(a.BirthDate,''))='' OR a.BirthDate LIKE '000%' OR a.HeightCm IS NULL OR a.Cup IS NULL
             OR ({avatarSkipClause}NOT EXISTS(SELECT 1 FROM Images i WHERE i.ActorId=a.Id AND i.ImageType='ActorAvatar' AND trim(COALESCE(i.FilePath,''))<>''{validClause} AND lmm_file_exists(i.FilePath)=1))
             {extendedMissingClause}
        )
        """;
    }

    private static async Task<string> BuildNonStandardCustomExclusionClauseAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        bool hasSource = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Source", cancellationToken);
        bool hasCategory = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "CategoryId", cancellationToken);
        if (!hasSource && !hasCategory) return "";
        if (!await SqlitePriority.TableExistsAsync(connection, "MovieActors", cancellationToken)
            || !await SqlitePriority.TableExistsAsync(connection, "MediaFiles", cancellationToken)
            || !await SqlitePriority.TableExistsAsync(connection, "Libraries", cancellationToken))
            return "";
        bool hasLibType = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "LibraryType", cancellationToken);
        bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsFolder", cancellationToken);
        bool hasIsReadOnly = await SqlitePriority.ColumnExistsAsync(connection, "Libraries", "IsReadOnlySidecar", cancellationToken);
        string libTypeExpr = MediaLibraryType.SqlEffectiveTypeExpression("l", hasLibType, hasIsFolder, hasIsReadOnly);
        string isCustomExpr = (hasSource, hasCategory) switch {
            (true, true) => "(LOWER(COALESCE(a.Source,'')) IN ('user','custom') OR COALESCE(a.CategoryId,0)>0)",
            (true, false) => "(LOWER(COALESCE(a.Source,'')) IN ('user','custom'))",
            (false, true) => "(COALESCE(a.CategoryId,0)>0)",
            _ => "0=1",
        };
        // Skip custom creators who ONLY appear in non-standard (Local/Folder) libraries (e.g. OnlyFans/网红/博主),
        // while keeping manually-added real actresses linked to Standard libraries (or not yet linked to non-standard movies).
        return $"""
            AND NOT (
                {isCustomExpr}
                AND EXISTS(
                    SELECT 1 FROM MovieActors ma
                      JOIN MediaFiles mf ON mf.MovieId=ma.MovieId
                      LEFT JOIN Libraries l ON l.Id=mf.LibraryId
                     WHERE ma.ActorId=a.Id AND {libTypeExpr} IN ('Local','Folder')
                )
                AND NOT EXISTS(
                    SELECT 1 FROM MovieActors ma
                      JOIN MediaFiles mf ON mf.MovieId=ma.MovieId
                      LEFT JOIN Libraries l ON l.Id=mf.LibraryId
                     WHERE ma.ActorId=a.Id AND {libTypeExpr}='Standard'
                )
            )
            """;
    }

    private async Task<IReadOnlyList<ActorProfileTarget>> ReadMissingActorsAsync(string search, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        bool hasValidationCol = await HasImageValidationColumnAsync(connection, cancellationToken);
        bool hasAvatarStatusCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", cancellationToken);
        bool hasGenderCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Gender", cancellationToken);
        bool hasSourcesCol = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", cancellationToken);
        bool hasExtended0043 = hasSourcesCol
            && await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements", cancellationToken);
        var existsMemo = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        string? knownImageRoot = imageImporter?.ImageRoot;
        connection.CreateFunction("lmm_file_exists", (string? path) => {
            if (string.IsNullOrWhiteSpace(path)) return 0L;
            if (!existsMemo.TryGetValue(path, out bool exists)) existsMemo[path] = exists = MediaStoragePathCompatibility.ResolveExistingPath(path, knownImageRoot) is not null;
            return exists ? 1L : 0L;
        });
        connection.CreateFunction("lmm_skip_batch_actor", (string? actorName, object? gender, string? sourcesJson, string? alias) =>
            ShouldSkipInBatchCompletion(actorName, gender, sourcesJson, alias) ? 1L : 0L);
        string genderExpr = hasGenderCol ? "a.Gender" : "NULL";
        string sourcesExpr = hasSourcesCol ? "a.ProfileFieldSourcesJson" : "NULL";
        string nonStandardCustomExclusion = await BuildNonStandardCustomExclusionClauseAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.Id,a.Name
              FROM Actors a
             WHERE {BuildMissingActorPredicate(hasValidationCol, hasAvatarStatusCol, hasExtended0043)}
               AND lmm_skip_batch_actor(a.Name, {genderExpr}, {sourcesExpr}, a.Alias)=0
               {nonStandardCustomExclusion}
             ORDER BY (
                    SELECT COUNT(*) FROM MovieActors ma WHERE ma.ActorId=a.Id
               ) DESC,a.Name
             LIMIT $limit
            """;
        command.Parameters.AddWithValueSafe("$search", search);
        command.Parameters.AddWithValueSafe("$like", $"%{EscapeLike(search)}%");
        command.Parameters.AddWithValueSafe("$limit", limit);
        var result = new List<ActorProfileTarget>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetInt64(0), reader.GetString(1)));
        return result;
    }

    private async Task<IReadOnlyList<string>> ReadRelatedMovieCodesAsync(long actorId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT trim(COALESCE(m.Code,'')) AS Code
              FROM MovieActors ma JOIN Movies m ON m.Id=ma.MovieId
             WHERE ma.ActorId=$actor AND trim(COALESCE(m.Code,''))<>''
             GROUP BY Code
             ORDER BY MAX(COALESCE(m.UpdatedAt,m.CreatedAt,'')) DESC LIMIT 8
            """;
        command.Parameters.AddWithValueSafe("$actor", actorId);
        var result = new List<string>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetString(0));
        return result;
    }

    private static string SafeError(Exception error) => error switch {
        TaskCanceledException => "请求超时，请检查代理后重试。",
        TimeoutException => error.Message,
        HttpRequestException http when http.StatusCode is not null => $"HTTP {(int)http.StatusCode.Value}",
        InvalidDataException => "页面结构已变化，当前结果未写入。",
        InvalidOperationException => error.Message,
        _ => "网络请求失败，完整错误已写入 Debug 日志。",
    };
    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    public sealed record ActorProfileTarget(long Id, string Name);
    internal static bool ShouldSkipInBatchCompletion(string? actorName, object? gender, string? sourcesJson, string? alias = null)
    {
        _ = sourcesJson;
        return ActorNameSanitizer.IsMaleActor(gender, alias)
            || ActorNameSanitizer.IsDirtyUiActorName(actorName)
            || ActorNameSanitizer.IsAmateurPersonaName(actorName)
            || ActorNameSanitizer.IsUltraShortGenericName(actorName);
    }

    internal static ActorProfileCandidate? SelectSafeAnchorCandidate(string actorName, IReadOnlyList<ActorProfileCandidate> candidates)
    {
        if (candidates.Count == 0) return null;
        string actorNorm = NormalizeActorName(actorName);
        if (ActorNameSanitizer.IsUltraShortGenericName(actorName))
            return null;

        // Filter out any candidate whose returned alias list is already cross-person polluted for this actor name
        // (e.g. Amane/MetaTube 3-kana "ほのか" bucket carrying multiple unrelated kanji surnames).
        string actorCanon = ActorCatalogService.CanonicalKey(actorName);
        IReadOnlyList<ActorProfileCandidate> safeCandidates = candidates
            .Where(c => c.Profile.Aliases is null
                || c.Profile.Aliases.Count == 0
                || !ActorCatalogService.IsLikelyPollutedAliasSet(actorName, actorCanon, c.Profile.Aliases))
            .ToArray();
        if (safeCandidates.Count == 0) return null;

        bool actorNameIsSafe = ActorNameSanitizer.IsSafeForAliasReverseMatch(actorName);
        if (!actorNameIsSafe) {
            // For shorter non-ultra-short names (e.g. 3-kana "つぼみ", 3-letter ASCII "Nia"/"RUU", or >=4-char ASCII "JULIA"/"miru"),
            // require full primary-name agreement across returned candidates; never auto-pick when candidates disagree.
            string[] distinctMatched = safeCandidates
                .Select(c => NormalizeActorName(c.MatchedName))
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (distinctMatched.Length > 1) return null;
            return safeCandidates.FirstOrDefault(c => c.Confidence >= 0.95 && NormalizeActorName(c.MatchedName) == actorNorm)
                ?? safeCandidates.FirstOrDefault(c => NormalizeActorName(c.MatchedName) == actorNorm);
        }

        ActorProfileCandidate? exactMatch = safeCandidates.FirstOrDefault(c => c.Confidence >= 0.95 && NormalizeActorName(c.MatchedName) == actorNorm);
        if (exactMatch is not null) return exactMatch;

        return safeCandidates.FirstOrDefault(value => value.Confidence >= 0.95)
            ?? (safeCandidates.Count == 1 ? safeCandidates[0] : null);
    }

    internal static bool IsSameActorIdentity(ActorProfileCandidate anchor, ActorProfileCandidate other, string actorName)
    {
        if (ReferenceEquals(anchor, other)) return true;

        string? anchorBirth = ActorProfileService.NormalizeDate(anchor.Profile.BirthDate);
        string? otherBirth = ActorProfileService.NormalizeDate(other.Profile.BirthDate);
        if (anchorBirth is not null && otherBirth is not null) {
            if (!string.Equals(anchorBirth, otherBirth, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        string anchorNameNorm = NormalizeActorName(anchor.MatchedName);
        string otherNameNorm = NormalizeActorName(other.MatchedName);
        if (anchorNameNorm.Length > 0 && string.Equals(anchorNameNorm, otherNameNorm, StringComparison.OrdinalIgnoreCase))
            return true;

        string localNorm = NormalizeActorName(actorName);
        if (localNorm.Length > 0 && ActorNameSanitizer.IsSafeForAliasReverseMatch(actorName)
            && string.Equals(otherNameNorm, localNorm, StringComparison.OrdinalIgnoreCase))
            return true;

        if (ActorNameSanitizer.IsSafeForAliasReverseMatch(anchor.MatchedName)
            && (other.Profile.Aliases?.Any(a => string.Equals(NormalizeActorName(a), anchorNameNorm, StringComparison.OrdinalIgnoreCase)) ?? false))
            return true;

        if (ActorNameSanitizer.IsSafeForAliasReverseMatch(other.MatchedName)
            && (anchor.Profile.Aliases?.Any(a => string.Equals(NormalizeActorName(a), otherNameNorm, StringComparison.OrdinalIgnoreCase)) ?? false))
            return true;

        RuntimeLogHub.WriteApp("Warning", "ActorProfile",
            $"Skipped merging mismatched secondary candidate for {actorName}: anchor={anchor.Source}({anchor.MatchedName}) vs other={other.Source}({other.MatchedName}).");
        return false;
    }

    private static string NormalizeActorName(string value) => Regex.Replace(value ?? "", @"[\s・･·（）()]", "").ToUpperInvariant();
}

public sealed class AmaneActorProfileProvider(
    IHttpClientFactory? clients = null,
    MetadataProviderSettingsService? settingsService = null,
    AdaptiveMetadataConcurrency? adaptiveConcurrency = null) : IActorProfileProvider
{
    private const int ActorTaskBudgetSeconds = 55;
    private const int FastLookupBudgetSeconds = 20;
    private static readonly TimeSpan PendingTaskTtl = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim remoteScrapeGate = new(2, 2);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long TaskId, DateTimeOffset SavedAt)> pendingTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ActorProfileCandidate Candidate, DateTimeOffset Expires)> recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> actorGates = new(StringComparer.OrdinalIgnoreCase);
    public string Name => "Amane";
    public async Task<IReadOnlyList<ActorProfileCandidate>> SearchAsync(string name, IReadOnlyList<string> aliases,
        WebMetadataSettingsDto settings, CancellationToken cancellationToken)
    {
        if (!settings.Enabled) return [];
        ProviderNetworkSettingsDto network = settingsService is null ? ProviderNetworkSettingsDto.Default : await settingsService.ReadNetworkAsync();
        using HttpClient client = CreateClient(settings, network);
        client.Timeout = Timeout.InfiniteTimeSpan;
        AmaneApiClient api = new(client, settings.BaseUrl, settings.Cookie);
        using var lookupDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lookupDeadline.CancelAfter(TimeSpan.FromSeconds(FastLookupBudgetSeconds));
        Stopwatch overall = Stopwatch.StartNew();
        string stage = "actor search";
        IReadOnlyList<string> primaryExpanded = ActorNameSanitizer.ExpandQueryNames(name, null);
        IReadOnlyList<string> expandedQueries = ActorNameSanitizer.ExpandQueryNames(name, aliases);
        var primaryNames = primaryExpanded.Select(Normalize).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var safeReverseNames = expandedQueries
            .Where(ActorNameSanitizer.IsSafeForAliasReverseMatch)
            .Select(Normalize)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        try {
            IReadOnlyList<AmaneActorCandidate> matches = [];
            foreach (string query in expandedQueries) {
                matches = ExactMatches(await api.SearchActorsAsync(query, lookupDeadline.Token), primaryNames, safeReverseNames);
                if (matches.Count > 0) break;
            }
            if (matches.Count == 0) return [];
            AmaneActorCandidate? match = matches.Count == 1
                ? matches[0]
                : await SelectBestAmaneMatchAsync(api, matches, primaryNames, lookupDeadline.Token);
            if (match is null) return [];
            double matchConfidence = primaryNames.Contains(Normalize(match.Name)) ? 0.97 : 0.92;
            string key = new Uri(settings.BaseUrl).GetLeftPart(UriPartial.Authority) + "/" + match.Id;
            SemaphoreSlim gate = actorGates.GetOrAdd(key, _ => new(1, 1));
            await gate.WaitAsync(cancellationToken);
            try {
                if (recent.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
                    return [cached.Candidate with { Diagnostic = "Amane actor-scrape 最近 15 分钟缓存命中；未重复提交 Task。" }];

                // Fast path: check Amane's stored actor detail first before triggering a remote scrape task.
                ActorProfileCandidate? existingCandidate = null;
                try {
                    stage = "actor existing read";
                    JsonElement existingActor = await api.ReadActorAsync(match.Id, lookupDeadline.Token);
                    existingCandidate = TryBuildCandidate(existingActor, match, primaryNames, safeReverseNames, matchConfidence, settings.BaseUrl,
                        "Amane 已有演员库直读命中；无需提交异步同步任务。");
                    if (existingCandidate is not null && HasSufficientExistingProfile(existingCandidate.Profile)) {
                        recent[key] = (existingCandidate, DateTimeOffset.UtcNow.AddMinutes(15));
                        PruneCachesIfNeeded();
                        return [existingCandidate];
                    }
                } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                    throw;
                } catch {
                    // Fall through to remote actor_scrape if existing detail read isn't available yet.
                }

                // Serialize/cap uncached remote Amane scrape tasks so batch bursts do not pile up
                // and exhaust the per-actor budget while waiting in Amane's single-worker queue.
                await remoteScrapeGate.WaitAsync(cancellationToken);
                using var scrapeDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                scrapeDeadline.CancelAfter(TimeSpan.FromSeconds(ActorTaskBudgetSeconds));
                Stopwatch total = Stopwatch.StartNew();
                AmaneActorScrapeTask? task = null;
                IDisposable? amaneLaneLease = null;
                try {
                    if (adaptiveConcurrency is not null) {
                        int maxConcurrent = 2;
                        if (settingsService is not null) {
                            try {
                                AmaneSettingsDto amaneSettings = await settingsService.ReadAmaneAsync();
                                if (amaneSettings.MaxConcurrent > 0)
                                    maxConcurrent = Math.Clamp(amaneSettings.MaxConcurrent, 1, 12);
                            } catch { }
                        }
                        adaptiveConcurrency.SetMaxCapacity(MetadataConcurrencyLane.AmanePolling, maxConcurrent);
                        amaneLaneLease = await adaptiveConcurrency.EnterAsync(MetadataConcurrencyLane.AmanePolling, scrapeDeadline.Token);
                    }
                    if (pendingTasks.TryGetValue(key, out var pendingEntry)) {
                        if (DateTimeOffset.UtcNow - pendingEntry.SavedAt <= PendingTaskTtl) {
                            try {
                                task = await api.ReadActorScrapeTaskAsync(pendingEntry.TaskId, match.Id, scrapeDeadline.Token);
                            } catch (HttpRequestException err) when (err.StatusCode == HttpStatusCode.NotFound) {
                                pendingTasks.TryRemove(key, out _);
                                stage = "actor task submission";
                                task = await api.SubmitActorScrapeAsync(match.Id, scrapeDeadline.Token);
                                pendingTasks[key] = (task.Id, DateTimeOffset.UtcNow);
                            }
                        } else {
                            pendingTasks.TryRemove(key, out _);
                            stage = "actor task submission";
                            task = await api.SubmitActorScrapeAsync(match.Id, scrapeDeadline.Token);
                            pendingTasks[key] = (task.Id, DateTimeOffset.UtcNow);
                        }
                    } else {
                        stage = "actor task submission";
                        task = await api.SubmitActorScrapeAsync(match.Id, scrapeDeadline.Token);
                        pendingTasks[key] = (task.Id, DateTimeOffset.UtcNow);
                    }
                    stage = "actor task polling and detail";
                    TimeSpan remaining = TimeSpan.FromSeconds(ActorTaskBudgetSeconds) - total.Elapsed;
                    if (remaining <= TimeSpan.Zero) {
                        pendingTasks.TryRemove(key, out _);
                        if (string.IsNullOrWhiteSpace(task.Status) || task.Status.Equals("queued", StringComparison.OrdinalIgnoreCase))
                            await TryCancelQueuedActorTaskAsync(api, task.Id);
                        RuntimeLogHub.WriteApp("Warning", "AmaneActor", $"Actor task timeout before poll: TaskId={task.Id}; status={task.Status}.");
                        throw new TimeoutException("等待 Amane 演员资料补全超时，已自动清理排队任务。");
                    }
                    (task, JsonElement? actorResult, long elapsed) = await api.WaitForActorScrapeAsync(task,
                        remaining, TimeSpan.FromMilliseconds(500), scrapeDeadline.Token);
                    if (task.Status != "done" || actorResult is not JsonElement actor) {
                        pendingTasks.TryRemove(key, out _);
                        if (existingCandidate is not null && HasAnyUsefulProfile(existingCandidate.Profile))
                            return [existingCandidate with { Diagnostic = "Amane 异步补全未完成，已回退复用已有演员资料与头像。" }];
                        RuntimeLogHub.WriteApp("Warning", "AmaneActor", $"Actor task failed: TaskId={task.Id}; status={task.Status}; outcomes={SummarizeActorOutcomes(task.Result)}.");
                        throw new InvalidOperationException("Amane 演员资料抓取未返回有效结果。");
                    }
                    pendingTasks.TryRemove(key, out _);
                    adaptiveConcurrency?.ReportSuccess(MetadataConcurrencyLane.AmanePolling);
                    string returnedName = Text(actor, "name") ?? "";
                    IReadOnlyList<string> returnedAliases = Strings(actor, "aliases");
                    if (!IsNameOrSafeAliasMatch(returnedName, returnedAliases, primaryNames, safeReverseNames))
                        throw new InvalidOperationException("Amane 返回的演员名称与本地演员不一致，已忽略。");
                    ActorProfileData profile = BuildProfile(actor, match.Aliases, settings.BaseUrl);
                    string[] sourceDetails = actor.TryGetProperty("field_sources", out JsonElement sourceFields) && sourceFields.ValueKind == JsonValueKind.Object
                        ? sourceFields.EnumerateObject().Select(item => item.Name + "=" + (item.Value.GetString() ?? "unknown")).Take(12).ToArray() : [];
                    string fields = SummarizeFields(profile);
                    string diagnostic = $"TaskId={task.Id}; status={task.Status}; elapsed={elapsed}ms; fields={fields}; field_sources={string.Join(',', sourceDetails)}; outcomes={SummarizeActorOutcomes(task.Result)}";
                    ActorProfileCandidate candidate = new(Name, match.Name, SourceUrl(actor), matchConfidence, profile, diagnostic);
                    recent[key] = (candidate, DateTimeOffset.UtcNow.AddMinutes(15));
                    PruneCachesIfNeeded();
                    return [candidate];
                } catch (Exception scrapeError) when (scrapeError is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    bool taskStillRunning = task is not null && task.Status.Equals("running", StringComparison.OrdinalIgnoreCase);
                    if (scrapeError is TimeoutException || scrapeError is OperationCanceledException) {
                        adaptiveConcurrency?.ReportFailure(MetadataConcurrencyLane.AmanePolling);
                        if (task is not null && (string.IsNullOrWhiteSpace(task.Status) || task.Status.Equals("queued", StringComparison.OrdinalIgnoreCase)))
                            await TryCancelQueuedActorTaskAsync(api, task.Id);
                    }
                    if (scrapeError is HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                        || scrapeError is InvalidOperationException
                        || (!taskStillRunning && (scrapeError is TimeoutException || scrapeError is OperationCanceledException))) {
                        pendingTasks.TryRemove(key, out _);
                    }
                    if (existingCandidate is not null && HasAnyUsefulProfile(existingCandidate.Profile)) {
                        recent[key] = (existingCandidate, DateTimeOffset.UtcNow.AddMinutes(5));
                        PruneCachesIfNeeded();
                        return [existingCandidate with { Diagnostic = "Amane 异步补全超时，已回退复用已有演员资料与头像。" }];
                    }
                    throw;
                } finally {
                    try { amaneLaneLease?.Dispose(); }
                    finally { remoteScrapeGate.Release(); }
                }
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            RuntimeLogHub.WriteApp("Warning", "AmaneActor", $"Amane actor provider timeout: stage={stage}; elapsed={overall.ElapsedMilliseconds}ms.");
            throw new TimeoutException($"Amane 演员资料补全超时（耗时 {overall.Elapsed.TotalSeconds:0.0} 秒），请稍后重试。");
        }
    }
    private static async Task TryCancelQueuedActorTaskAsync(AmaneApiClient api, long taskId)
    {
        try {
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await api.CancelAsync(taskId, cancelCts.Token);
        } catch {
            // Best-effort cleanup of queued actor task.
        }
    }
    private HttpClient CreateClient(WebMetadataSettingsDto settings, ProviderNetworkSettingsDto network)
    {
        if (clients is not null && network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            return clients.CreateClient("Amane");
        return ProviderHttpClients.Create(Math.Clamp(settings.TimeoutSeconds, 10, 35), ProviderHttpClients.ForEndpoint(settings.BaseUrl, network));
    }
    private ActorProfileCandidate? TryBuildCandidate(JsonElement actor, AmaneActorCandidate match, IReadOnlySet<string> primaryNames, IReadOnlySet<string> safeReverseNames, double confidence, string baseUrl, string diagnostic)
    {
        string returnedName = Text(actor, "name") ?? "";
        IReadOnlyList<string> returnedAliases = Strings(actor, "aliases");
        if (!IsNameOrSafeAliasMatch(returnedName, returnedAliases, primaryNames, safeReverseNames))
            return null;
        ActorProfileData profile = BuildProfile(actor, match.Aliases, baseUrl);
        return new(Name, match.Name, SourceUrl(actor), confidence, profile, $"{diagnostic} fields={SummarizeFields(profile)}");
    }
    private static ActorProfileData BuildProfile(JsonElement actor, IReadOnlyList<string> fallbackAliases, string baseUrl)
    {
        IReadOnlyList<string> returnedAliases = Strings(actor, "aliases");
        string[] resolvedAvatars = Strings(actor, "image_urls")
            .Select(url => ResolveAvatar(url, baseUrl))
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? measurements = ActorProfileService.NormalizeMeasurements(
            Text(actor, "measurements") ?? Text(actor, "bwh") ?? Text(actor, "three_sizes"));
        if (measurements is null && actor.TryGetProperty("measurements", out JsonElement measurementsObj) && measurementsObj.ValueKind == JsonValueKind.Object) {
            measurements = ActorProfileService.FormatMeasurements(
                Int(measurementsObj, "bust"), Int(measurementsObj, "waist"), Int(measurementsObj, "hip") ?? Int(measurementsObj, "hips"));
        }
        measurements ??= ActorProfileService.FormatMeasurements(
            Int(actor, "bust"), Int(actor, "waist"), Int(actor, "hip") ?? Int(actor, "hips"));
        string? bloodType = ActorProfileService.NormalizeBloodType(
            Text(actor, "blood_type") ?? Text(actor, "bloodType") ?? Text(actor, "blood"));
        string? debutDate = ActorProfileService.NormalizeDebutDate(
            Text(actor, "debut_date") ?? Text(actor, "debut") ?? Text(actor, "debutDate"));
        string? sourceUrl = ActorProfileService.NormalizeSourceUrl(SourceUrl(actor));
        return new(
            BirthDate: Text(actor, "birthday") ?? Text(actor, "birth_date"),
            HeightCm: Int(actor, "height"),
            Cup: Text(actor, "cup"),
            BirthPlace: Text(actor, "birthplace"),
            ActivityPeriod: Text(actor, "activity_period"),
            Description: Text(actor, "overview") ?? Text(actor, "tagline"),
            Aliases: returnedAliases.Count > 0 ? returnedAliases : fallbackAliases,
            AvatarUrl: resolvedAvatars.FirstOrDefault(),
            Gender: GenderCode(Text(actor, "gender")),
            FallbackAvatarUrls: resolvedAvatars.Length > 1 ? resolvedAvatars[1..] : null,
            Measurements: measurements,
            BloodType: bloodType,
            DebutDate: debutDate,
            SourceUrl: sourceUrl);
    }
    private static bool HasSufficientExistingProfile(ActorProfileData profile)
    {
        if (string.IsNullOrWhiteSpace(profile.AvatarUrl)) return false;
        int bioCount = 0;
        if (!string.IsNullOrWhiteSpace(profile.BirthDate)) bioCount++;
        if (profile.HeightCm is >= 100 and <= 250) bioCount++;
        if (!string.IsNullOrWhiteSpace(profile.Cup)) bioCount++;
        if (!string.IsNullOrWhiteSpace(profile.Description)) bioCount++;
        return bioCount >= 2;
    }
    private static bool HasAnyUsefulProfile(ActorProfileData profile) =>
        !string.IsNullOrWhiteSpace(profile.AvatarUrl)
        || !string.IsNullOrWhiteSpace(profile.BirthDate)
        || profile.HeightCm is >= 100 and <= 250
        || !string.IsNullOrWhiteSpace(profile.Cup)
        || !string.IsNullOrWhiteSpace(profile.Measurements)
        || !string.IsNullOrWhiteSpace(profile.BloodType)
        || !string.IsNullOrWhiteSpace(profile.DebutDate)
        || !string.IsNullOrWhiteSpace(profile.Description);
    private static string SummarizeFields(ActorProfileData profile) =>
        string.Join(',', new[] { profile.BirthDate is null ? null : "birthday", profile.Gender is null ? null : "gender", profile.HeightCm is null ? null : "height",
            profile.Cup is null ? null : "cup", profile.Measurements is null ? null : "measurements", profile.BloodType is null ? null : "blood_type",
            profile.DebutDate is null ? null : "debut_date", profile.BirthPlace is null ? null : "birthplace", profile.Description is null ? null : "overview",
            profile.Aliases?.Count > 0 ? "aliases" : null, profile.AvatarUrl is null ? null : "avatar" }.Where(value => value is not null));
    private void PruneCachesIfNeeded()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (recent.Count > 500) {
            foreach (var entry in recent)
                if (entry.Value.Expires <= now) recent.TryRemove(entry.Key, out _);
            if (recent.Count > 500) {
                foreach (var oldest in recent.OrderBy(e => e.Value.Expires).Take(recent.Count - 400))
                    recent.TryRemove(oldest.Key, out _);
            }
        }
        if (actorGates.Count > 500) {
            foreach (var entry in actorGates)
                if (entry.Value.CurrentCount == 1 && !pendingTasks.ContainsKey(entry.Key))
                    actorGates.TryRemove(entry.Key, out _);
        }
        foreach (var entry in pendingTasks)
            if (now - entry.Value.SavedAt > PendingTaskTtl)
                pendingTasks.TryRemove(entry.Key, out _);
    }
    public Task<ProviderConnectionResult> TestConnectionAsync(WebMetadataSettingsDto settings, CancellationToken cancellationToken) =>
        TestAsync(settings, cancellationToken);
    private async Task<ProviderConnectionResult> TestAsync(WebMetadataSettingsDto settings, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        try {
            ProviderNetworkSettingsDto network = settingsService is null ? ProviderNetworkSettingsDto.Default : await settingsService.ReadNetworkAsync();
            using HttpClient client = CreateClient(settings, network);
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 180));
            var api = new AmaneApiClient(client, settings.BaseUrl, settings.Cookie);
            AmaneConnection connection = await api.InspectAsync(token);
            _ = await api.SearchActorsAsync("LMM-actor-contract-probe", token);
            return new(true, Name, $"Amane 演员 API 可用，版本 {connection.Version}", watch.ElapsedMilliseconds); }
        catch (Exception error) when (error is not OperationCanceledException) { return new(false, Name, error.Message, watch.ElapsedMilliseconds); }
    }
    private static string Normalize(string value) => Regex.Replace(value ?? "", @"[\s・･·（）()]", "").ToUpperInvariant();
    private static int? GenderCode(string? value) => value?.Trim().ToUpperInvariant() switch {
        "MALE" or "M" => 1,
        "FEMALE" or "F" => 2,
        _ => null,
    };
    private static bool IsNameOrSafeAliasMatch(string candidateName, IReadOnlyList<string> candidateAliases, IReadOnlySet<string> primaryNames, IReadOnlySet<string> safeReverseNames)
    {
        string normName = Normalize(candidateName);
        if (normName.Length > 0 && (primaryNames.Contains(normName) || safeReverseNames.Contains(normName)))
            return true;
        return safeReverseNames.Count > 0 && candidateAliases.Any(alias => safeReverseNames.Contains(Normalize(alias)));
    }

    private static IReadOnlyList<AmaneActorCandidate> ExactMatches(IReadOnlyList<AmaneActorCandidate> candidates, IReadOnlySet<string> primaryNames, IReadOnlySet<string> safeReverseNames) =>
        candidates
            .Where(item => IsNameOrSafeAliasMatch(item.Name, item.Aliases, primaryNames, safeReverseNames))
            .DistinctBy(item => item.Id)
            .ToArray();

    private static async Task<AmaneActorCandidate?> SelectBestAmaneMatchAsync(
        AmaneApiClient api,
        IReadOnlyList<AmaneActorCandidate> matches,
        IReadOnlySet<string> primaryNames,
        CancellationToken token)
    {
        // Evaluate top candidates from Amane (same actor can have duplicate rows under old/new stage names
        // or variant spellings, e.g. "凪ひかる" vs "汐世", "東雲みれい" vs "宇野みれい", "百田光稀" vs "百田光希").
        AmaneActorCandidate[] subset = matches.Take(4).ToArray();
        var evaluated = new List<(AmaneActorCandidate Candidate, string NormName, HashSet<string> AllNames, string? BirthDate, int Score)>(subset.Length);

        foreach (AmaneActorCandidate candidate in subset)
        {
            string normName = Normalize(candidate.Name);
            var allNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (normName.Length > 0) allNames.Add(normName);
            foreach (string alias in candidate.Aliases)
            {
                string normAlias = Normalize(alias);
                if (normAlias.Length > 0) allNames.Add(normAlias);
            }

            string? birthDate = null;
            int score = Math.Min(candidate.Aliases.Count, 5);
            if (normName.Length > 0 && primaryNames.Contains(normName))
                score += 100;

            try {
                JsonElement detail = await api.ReadActorAsync(candidate.Id, token);
                string? detailName = Text(detail, "name");
                if (!string.IsNullOrWhiteSpace(detailName))
                {
                    string normDetail = Normalize(detailName);
                    if (normDetail.Length > 0) allNames.Add(normDetail);
                }
                foreach (string alias in Strings(detail, "aliases"))
                {
                    string normAlias = Normalize(alias);
                    if (normAlias.Length > 0) allNames.Add(normAlias);
                }
                birthDate = ActorProfileService.NormalizeDate(Text(detail, "birthday") ?? Text(detail, "birth_date"));
                if (!string.IsNullOrWhiteSpace(Text(detail, "image_url")) || Strings(detail, "image_urls").Count > 0) score += 20;
                if (birthDate is not null) score += 10;
                if (Int(detail, "height") is >= 100 and <= 250) score += 8;
                if (!string.IsNullOrWhiteSpace(Text(detail, "cup"))) score += 8;
                if (Int(detail, "bust") is > 0 && Int(detail, "waist") is > 0 && Int(detail, "hip") is > 0) score += 10;
                if (GenderCode(Text(detail, "gender")) == 2) score += 6;
            } catch {
                // Fall back to search-level aliases / primary name when detail read is unavailable.
            }

            evaluated.Add((candidate, normName, allNames, birthDate, score));
        }

        string[] distinctNames = evaluated
            .Select(item => item.NormName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinctNames.Length > 1)
        {
            // Hard safety check: if any two candidates carry conflicting non-null birthdays, they are distinct people.
            string[] distinctBirthdays = evaluated
                .Where(item => item.BirthDate is not null)
                .Select(item => item.BirthDate!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (distinctBirthdays.Length > 1)
            {
                RuntimeLogHub.WriteApp("Info", "AmaneActor",
                    $"Amane 搜索命中 {matches.Count} 个不同生日候选（{string.Join(" / ", evaluated.Select(e => $"{e.Candidate.Name}({e.BirthDate ?? "?"})"))}），已安全跳过。");
                return null;
            }

            bool sameConfirmedBirthday = distinctBirthdays.Length == 1
                && evaluated.Count(item => item.BirthDate is not null) >= 2;
            bool mutualStageNameLink = evaluated.All(a =>
                evaluated.Any(b => b.Candidate.Id != a.Candidate.Id
                    && b.AllNames.Contains(a.NormName)
                    && a.AllNames.Contains(b.NormName)));

            if (!sameConfirmedBirthday && !mutualStageNameLink)
            {
                RuntimeLogHub.WriteApp("Info", "AmaneActor",
                    $"Amane 搜索存在 {matches.Count} 个无法确认同一身份的候选（{string.Join(" / ", evaluated.Select(e => e.Candidate.Name))}），已安全跳过。");
                return null;
            }
        }

        var best = evaluated[0];
        foreach (var item in evaluated.Skip(1))
        {
            if (item.Score > best.Score || (item.Score == best.Score && item.Candidate.Id < best.Candidate.Id))
                best = item;
        }
        return best.Candidate;
    }
    private static string? ResolveAvatar(string? value, string baseUrl) => string.IsNullOrWhiteSpace(value) ? null
        : Uri.TryCreate(value, UriKind.Absolute, out Uri? absolute) ? absolute.ToString() : new Uri(new Uri(baseUrl), value).ToString();
    private static string SummarizeActorOutcomes(JsonElement? result) => result is JsonElement value && value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("outcomes", out JsonElement outcomes) && outcomes.ValueKind == JsonValueKind.Array
        ? string.Join(',', outcomes.EnumerateArray().Select(row => $"{Text(row, "site") ?? "?"}:{Text(row, "outcome") ?? "?"}/{Text(row, "reason") ?? "?"}").Take(12))
        : "未返回来源结果";
    private static string? Text(JsonElement source, string key) => source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? Int(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out int result) ? result : null;
    private static IReadOnlyList<string> Strings(JsonElement source, string key) => source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).Where(item => !string.IsNullOrWhiteSpace(item)).ToArray() : [];
    private static string SourceUrl(JsonElement source) => source.TryGetProperty("source_urls", out JsonElement urls) && urls.ValueKind == JsonValueKind.Object
        ? urls.EnumerateObject().Where(item => item.Value.ValueKind == JsonValueKind.String).Select(item => item.Value.GetString()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "amane://actor" : "amane://actor";
}

public sealed class MetaTubeActorProfileProvider(IHttpClientFactory? clients = null, MetadataProviderSettingsService? settingsService = null) : IActorProfileProvider
{
    private static readonly string[] AvatarProviderPreference = ["Gfriends", "AVBASE", "XSlist", "JavDB", "FANZA"];
    private static readonly string[] TextProviderPreference = ["XSlist", "AVBASE", "FANZA", "JavDB", "Gfriends"];
    private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(15);
    public string Name => "MetaTube";

    public async Task<IReadOnlyList<ActorProfileCandidate>> SearchAsync(string name, IReadOnlyList<string> aliases,
        WebMetadataSettingsDto settings, CancellationToken cancellationToken)
    {
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.BaseUrl)) return [];
        ProviderNetworkSettingsDto network = settingsService is null ? ProviderNetworkSettingsDto.Default : await settingsService.ReadNetworkAsync();
        using HttpClient client = CreateClient(settings, network);
        IReadOnlyList<string> primaryExpanded = ActorNameSanitizer.ExpandQueryNames(name, null);
        IReadOnlyList<string> expandedQueries = ActorNameSanitizer.ExpandQueryNames(name, aliases);
        var primaryNames = primaryExpanded.Select(Normalize).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var safeReverseNames = expandedQueries
            .Where(ActorNameSanitizer.IsSafeForAliasReverseMatch)
            .Select(Normalize)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queryOrder = expandedQueries.Take(4).ToArray();
        var rawMatches = new List<(string Provider, string Id, string Name, string? Homepage, string[] Images)>();
        foreach (string query in queryOrder) {
            Uri searchUri = new(new Uri(settings.BaseUrl), $"v1/actors/search?q={Uri.EscapeDataString(query.Trim())}&fallback=True");
            using JsonDocument? doc = await GetJsonAsync(client, searchUri, cancellationToken);
            if (doc is null || !doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement item in data.EnumerateArray()) {
                string provider = Text(item, "provider") ?? "";
                string id = Text(item, "id") ?? "";
                string itemName = Text(item, "name") ?? "";
                if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(itemName)) continue;
                string[] itemAliases = Strings(item, "aliases");
                string itemNorm = Normalize(itemName);
                bool matchedByName = primaryNames.Contains(itemNorm) || safeReverseNames.Contains(itemNorm);
                bool matchedBySafeAlias = !matchedByName && safeReverseNames.Count > 0 && itemAliases.Any(a => safeReverseNames.Contains(Normalize(a)));
                if (!matchedByName && !matchedBySafeAlias) continue;
                rawMatches.Add((provider, id, itemName, Text(item, "homepage"), Strings(item, "images")));
            }
            if (rawMatches.Count > 0) break;
        }
        if (rawMatches.Count == 0) return [];

        var distinctMatches = rawMatches
            .DistinctBy(m => $"{m.Provider}\0{m.Id}", StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Narrow to exact primary-name hits when available; if multiple distinct people
        // still match (common on short generic kana names or shared aliases), refuse safely.
        var exactPrimaryMatches = distinctMatches
            .Where(m => primaryNames.Contains(Normalize(m.Name)))
            .ToArray();
        if (exactPrimaryMatches.Length > 0)
            distinctMatches = exactPrimaryMatches;

        string[] distinctPeople = distinctMatches
            .Select(m => Normalize(m.Name))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctPeople.Length > 1) {
            RuntimeLogHub.WriteApp("Warning", "MetaTubeActor",
                $"Refused ambiguous MetaTube actor search for '{name}': matched {distinctPeople.Length} distinct primary names ({string.Join(", ", distinctMatches.Select(m => m.Name).Distinct().Take(5))}).");
            return [];
        }

        static int RankOf(string[] pref, string provider) =>
            Array.FindIndex(pref, p => p.Equals(provider, StringComparison.OrdinalIgnoreCase)) is int idx && idx >= 0
                ? idx
                : int.MaxValue;

        // Separate avatar-rich selection (e.g. Gfriends) from text-profile selection
        // (XSlist / AVBASE / FANZA / JavDB) so avatar-only Gfriends entries never
        // crowd out text profile sources.
        var bestAvatarMatch = distinctMatches
            .Where(m => m.Images.Length > 0)
            .OrderBy(m => RankOf(AvatarProviderPreference, m.Provider))
            .FirstOrDefault();
        var textMatches = distinctMatches
            .Where(m => !m.Provider.Equals("Gfriends", StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => RankOf(TextProviderPreference, m.Provider))
            .ThenByDescending(m => m.Images.Length > 0)
            .Take(2)
            .ToList();

        var ordered = new List<(string Provider, string Id, string Name, string? Homepage, string[] Images)>(textMatches);
        if (!string.IsNullOrWhiteSpace(bestAvatarMatch.Provider)
            && !ordered.Any(m => m.Provider.Equals(bestAvatarMatch.Provider, StringComparison.OrdinalIgnoreCase)
                && m.Id.Equals(bestAvatarMatch.Id, StringComparison.OrdinalIgnoreCase))) {
            ordered.Add(bestAvatarMatch);
        }
        if (ordered.Count == 0)
            ordered.AddRange(distinctMatches.Take(2));

        var fetched = new List<(string Provider, ActorProfileCandidate Candidate)>();
        Uri root = new(settings.BaseUrl);
        foreach (var match in ordered) {
            JsonElement? detail = null;
            try {
                Uri detailUri = new(root, $"v1/actors/{Uri.EscapeDataString(match.Provider)}/{Uri.EscapeDataString(match.Id)}?lazy=True");
                using JsonDocument? detailDoc = await GetJsonAsync(client, detailUri, cancellationToken);
                if (detailDoc is not null && detailDoc.RootElement.TryGetProperty("data", out JsonElement d) && d.ValueKind == JsonValueKind.Object)
                    detail = d.Clone();
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch {
                // Fall back to search item images if detail call fails or times out.
            }

            string[] detailImages = detail is JsonElement d1 ? Strings(d1, "images") : [];
            string[] allDirect = detailImages.Concat(match.Images).Where(IsHttpUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string proxyPrimary = new Uri(root, $"v1/images/primary/{Uri.EscapeDataString(match.Provider)}/{Uri.EscapeDataString(match.Id)}").AbsoluteUri;
            string? primaryAvatar = allDirect.Length > 0 ? proxyPrimary : null;
            string[] fallbacks = allDirect.Length > 0 ? allDirect.Take(4).ToArray() : [];

            string? birthday = detail is JsonElement d2 ? NormalizeDate(Text(d2, "birthday")) : null;
            int? height = detail is JsonElement d3 ? Int(d3, "height") : null;
            string? cup = detail is JsonElement d4 ? Text(d4, "cup_size") ?? Text(d4, "cup") : null;
            string? nationality = detail is JsonElement d5 ? Text(d5, "nationality") : null;
            string? summary = detail is JsonElement d6 ? Text(d6, "summary") : null;
            string[] returnedAliases = detail is JsonElement d7 ? Strings(d7, "aliases") : [];
            string? measurements = detail is JsonElement dm ? ActorProfileService.NormalizeMeasurements(Text(dm, "measurements") ?? Text(dm, "bwh")) : null;
            string? bloodType = detail is JsonElement db ? ActorProfileService.NormalizeBloodType(Text(db, "blood_type")) : null;
            string? debutDate = detail is JsonElement dd ? ActorProfileService.NormalizeDebutDate(Text(dd, "debut_date")) : null;
            string sourceUrl = (detail is JsonElement d8 ? Text(d8, "homepage") : null) ?? match.Homepage ?? $"metatube://{match.Provider}/{match.Id}";
            string? httpSourceUrl = ActorProfileService.NormalizeSourceUrl(sourceUrl);

            ActorProfileData profile = new(
                BirthDate: birthday,
                HeightCm: height is >= 100 and <= 250 ? height : null,
                Cup: cup,
                BirthPlace: nationality,
                ActivityPeriod: null,
                Description: summary,
                Aliases: returnedAliases,
                AvatarUrl: primaryAvatar,
                Gender: null,
                FallbackAvatarUrls: fallbacks.Length > 0 ? fallbacks : null,
                Measurements: measurements,
                BloodType: bloodType,
                DebutDate: debutDate,
                SourceUrl: httpSourceUrl);
            double confidence = Normalize(match.Name) == Normalize(name) ? 0.96 : 0.92;
            fetched.Add((match.Provider, new(Name, match.Name, sourceUrl, confidence, profile,
                $"MetaTube/{match.Provider} 命中；候选头像 {allDirect.Length} 张（优先走 MetaTube 代理缓存）。")));
        }

        // Discard any secondary sub-provider whose valid BirthDate disagrees with the leading text candidate.
        string? primaryBirth = fetched
            .Select(item => ActorProfileService.NormalizeDate(item.Candidate.Profile.BirthDate))
            .FirstOrDefault(b => b is not null);
        if (primaryBirth is not null) {
            fetched = fetched
                .Where(item => {
                    string? itemBirth = ActorProfileService.NormalizeDate(item.Candidate.Profile.BirthDate);
                    return itemBirth is null || string.Equals(itemBirth, primaryBirth, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }

        // If a dedicated avatar provider (like Gfriends) returned an avatar, enrich
        // the leading text-profile candidate so single-candidate auto-apply gets both
        // rich bio/measurements/aliases and the best avatar without losing either.
        // Guard: for unsafe short names, never borrow an undated Gfriends avatar across providers
        // because multiple homonymous actresses share the same short name.
        bool safeNameForCrossProviderAvatar = ActorNameSanitizer.IsSafeForAliasReverseMatch(name)
            || (!ActorNameSanitizer.IsUltraShortGenericName(name) && !ActorNameSanitizer.IsShortPureKanaName(name));
        var avatarDonor = safeNameForCrossProviderAvatar
            ? fetched
                .OrderBy(item => RankOf(AvatarProviderPreference, item.Provider))
                .Select(item => item.Candidate.Profile)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.AvatarUrl))
            : null;
        var candidates = new List<ActorProfileCandidate>(fetched.Count);
        foreach ((string provider, ActorProfileCandidate candidate) in fetched) {
            if (avatarDonor is not null
                && !provider.Equals("Gfriends", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(candidate.Profile.AvatarUrl)) {
                candidates.Add(candidate with {
                    Profile = candidate.Profile with {
                        AvatarUrl = avatarDonor.AvatarUrl,
                        FallbackAvatarUrls = avatarDonor.FallbackAvatarUrls,
                    },
                });
            } else {
                candidates.Add(candidate);
            }
        }
        return candidates;
    }

    public async Task<ProviderConnectionResult> TestConnectionAsync(WebMetadataSettingsDto settings, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try {
            ProviderNetworkSettingsDto network = settingsService is null ? ProviderNetworkSettingsDto.Default : await settingsService.ReadNetworkAsync();
            using HttpClient client = CreateClient(settings, network);
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 180));
            using HttpResponseMessage response = await client.GetAsync(new Uri(settings.BaseUrl.TrimEnd('/') + "/"), cancellationToken);
            bool ok = response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
            return new(ok, Name, ok ? "MetaTube 演员 API 可用" : $"HTTP {(int)response.StatusCode}", watch.ElapsedMilliseconds);
        } catch (Exception error) when (error is not OperationCanceledException) {
            return new(false, Name, error.Message, watch.ElapsedMilliseconds);
        }
    }

    private HttpClient CreateClient(WebMetadataSettingsDto settings, ProviderNetworkSettingsDto network)
    {
        HttpClient client = clients is not null && network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)
            ? clients.CreateClient("MetaTube")
            : ProviderHttpClients.Create(Math.Clamp(settings.TimeoutSeconds, 10, 30), ProviderHttpClients.ForEndpoint(settings.BaseUrl, network));
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 10, 30));
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LocalMediaManager", ProductVersion.Current));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    private static async Task<JsonDocument?> GetJsonAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        callCts.CancelAfter(PerRequestTimeout);
        try {
            using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, callCts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"MetaTube 演员请求失败：HTTP {(int)response.StatusCode}");
            await using Stream stream = await response.Content.ReadAsStreamAsync(callCts.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: callCts.Token);
        } catch (OperationCanceledException error) when (!token.IsCancellationRequested) {
            throw new TimeoutException($"MetaTube 演员请求超时（{(int)PerRequestTimeout.TotalSeconds}s）。", error);
        }
    }

    private static string Normalize(string value) => Regex.Replace(value ?? "", @"[\s・･·（）()]", "").ToUpperInvariant();
    private static bool IsHttpUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out Uri? u) && u.Scheme is "http" or "https";
    private static string? Text(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;
    private static int? Int(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out int result) && result > 0 ? result : null;
    private static string[] Strings(JsonElement source, string key) => source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!.Trim()).Where(item => item.Length > 0).ToArray()
        : [];
    private static string? NormalizeDate(string? value) =>
        !string.IsNullOrWhiteSpace(value) && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime dt) && dt.Year > 1900
            ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
}

public sealed class ActorProfileCompleteTaskService(
    string databasePath,
    ActorProfileProviderService profiles,
    TaskLogService logs) : BackgroundService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var source) ? source.CancelAsync() : Task.CompletedTask;

    public async Task<ActorProfileCompleteLaunchResult> EnqueueAsync(ActorProfileCompleteCommand command, CancellationToken cancellationToken = default)
    {
        bool isSingleActor = command.ActorId is > 0;
        string? singleActorName = null;
        ActorProfileCompleteCommand normalized;
        if (isSingleActor) {
            singleActorName = await profiles.ReadActorNameByIdAsync(command.ActorId!.Value, cancellationToken)
                ?? throw new KeyNotFoundException($"演员 #{command.ActorId.Value} 不存在。");
            normalized = new ActorProfileCompleteCommand(singleActorName, 1, false, command.ActorId.Value);
        } else {
            normalized = command.AllActors
                ? new ActorProfileCompleteCommand("", 24, true, null)
                : new ActorProfileCompleteCommand(command.Search?.Trim(), Math.Clamp(command.Limit, 1, 50), false, null);
        }
        int total = isSingleActor ? 1 : await profiles.CountTargetsAsync(normalized, cancellationToken);
        string payload = JsonSerializer.Serialize(normalized);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteCommand existing = connection.CreateCommand();
        existing.CommandText = "SELECT Id,Status,TotalItems,PayloadJson FROM Tasks WHERE TaskType='ActorProfileComplete' AND Status NOT IN ('Completed','CompletedWithErrors','Failed','Cancelled') ORDER BY Id DESC";
        await using (SqliteDataReader reader = await existing.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
                long existingId = reader.GetInt64(0);
                string existingStatus = reader.GetString(1);
                int existingTotal = reader.GetInt32(2);
                string? existingPayload = reader.IsDBNull(3) ? null : reader.GetString(3);
                long? existingActorId = null;
                if (!string.IsNullOrWhiteSpace(existingPayload)) {
                    try {
                        existingActorId = JsonSerializer.Deserialize<ActorProfileCompleteCommand>(existingPayload, new JsonSerializerOptions(JsonSerializerDefaults.Web))?.ActorId;
                    } catch (JsonException) { }
                }
                if (isSingleActor) {
                    if (existingActorId == command.ActorId)
                        return new(existingId, existingStatus, existingTotal, $"「{singleActorName}」的补全任务已在任务中心执行中。");
                } else if (existingActorId is null or <= 0) {
                    return new(existingId, existingStatus, existingTotal, "演员信息补全任务已在任务中心。");
                }
            }
        }
        await using SqliteCommand create = connection.CreateCommand();
        create.CommandText = """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,Provider,PayloadJson,CreatedAt,UpdatedAt)
            VALUES('ActorProfileComplete','Pending','Pending',0,$total,0,$provider,$payload,$at,$at);
            SELECT last_insert_rowid();
            """;
        create.Parameters.AddWithValueSafe("$total", total);
        create.Parameters.AddWithValueSafe("$provider", isSingleActor ? singleActorName : (object?)DBNull.Value);
        create.Parameters.AddWithValueSafe("$payload", payload);
        create.Parameters.AddWithValueSafe("$at", Now());
        long id = Convert.ToInt64(await create.ExecuteScalarAsync(cancellationToken));
        await logs.WriteAsync(id, "Info", isSingleActor
            ? $"单人演员补全任务已创建：将检查「{singleActorName}」的缺失资料与头像。"
            : normalized.AllActors
                ? $"演员信息补全任务已创建，将检查全部 {total} 个资料不完整的演员。"
                : $"演员信息补全任务已创建，本批将检查 {total} 个演员。", cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        return new(id, "Pending", total, isSingleActor
            ? $"已将「{singleActorName}」加入任务中心，正在后台补全资料与头像。"
            : "演员信息补全任务已进入任务中心。");
    }

    public Task<TaskMutationResult> PauseAsync(long id) => UpdateCommandAsync(id, "Paused", "Paused", "演员信息补全任务已暂停。", false);
    public async Task<TaskMutationResult> ResumeAsync(long id)
    {
        TaskMutationResult result = await UpdateCommandAsync(id, "Pending", "Pending", "演员信息补全任务已继续。", false);
        TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        return result;
    }
    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        if (cancellations.TryGetValue(id, out CancellationTokenSource? source)) source.Cancel();
        return await UpdateCommandAsync(id, "Cancelled", "Cancelled", "演员信息补全任务已取消。", true);
    }
    public async Task<ActorProfileCompleteLaunchResult> RetryAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType='ActorProfileComplete'", ("$id", id));
        if (status is null) throw new KeyNotFoundException("演员信息补全任务不存在。");
        if (status is not ("Failed" or "Cancelled"))
            throw new InvalidOperationException("只有失败或已取消的演员信息补全任务可以重试。");
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Pending',Stage='Pending',Progress=0,CompletedItems=0,ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,RetryCount=RetryCount+1,UpdatedAt=$at WHERE Id=$id", ("$at", Now()), ("$id", id));
        long total = await ScalarLongAsync(connection, "SELECT TotalItems FROM Tasks WHERE Id=$id", ("$id", id));
        await logs.WriteAsync(id, "Info", "演员信息补全任务已重新进入队列。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        return new(id, "Pending", (int)total, "演员信息补全任务已重试。");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Actor profile worker");
        try { await SqliteBusyRetry.ExecuteAsync(RecoverInterruptedAsync, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Actor profile recovery skipped: {error}"); }
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.ActorProfile);
                long? id = await SqliteBusyRetry.ExecuteAsync(ClaimAsync, stoppingToken);
                errorBackoff.Reset();
                if (id is null) { await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.ActorProfile, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken); continue; }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cancellations[id.Value] = linked;
                try { await RunAsync(id.Value, linked.Token); }
                catch (OperationCanceledException) { await MarkCancelledAsync(id.Value); }
                catch (Exception error) { await FailAsync(id.Value, error); }
                finally { cancellations.TryRemove(id.Value, out _); }
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { await errorBackoff.DelayAfterFailureAsync(error, stoppingToken); }
        }
    }

    private async Task RunAsync(long id, CancellationToken token)
    {
        ActorProfileCompleteCommand command = await ReadCommandAsync(id, token);
        int completed = 0;
        bool paused = false;
        var emittedWarnings = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        await logs.WriteAsync(id, "Info", "开始补全演员资料与头像。", token);
        ActorProfileCompleteResult result = await profiles.CompleteMissingAsync(command, token,
            async (index, total, actor) => {
                int progressDone = Math.Max(0, index - 1);
                int prev;
                do { prev = Volatile.Read(ref completed); } while (progressDone > prev && Interlocked.CompareExchange(ref completed, progressDone, prev) != prev);
                int currentDone = Volatile.Read(ref completed);
                await UpdateProgressAsync(id, "Running", total, currentDone, total == 0 ? 100 : Math.Round(currentDone * 100d / total, 2), actor.Name, token);
                await logs.EnqueueDetachedAsync(id, "Info", $"正在检查：{actor.Name}", token);
            },
            async (actor, message) => {
                bool isWarning = message.Contains("失败") || message.Contains("验证") || message.Contains("超时") || message.Contains("HTTP ") || message.Contains("异常") || message.Contains("拒绝") || message.Contains("未启用任何");
                string formatted = $"{actor.Name}: {message}";
                if (isWarning) emittedWarnings.TryAdd(formatted, 0);
                await logs.EnqueueDetachedAsync(id, isWarning ? "Warning" : "Info", formatted, token);
            },
            async ct => {
                await using SqliteConnection checkConn = await OpenAsync(SqliteOpenMode.ReadOnly, ct);
                string? current = await ScalarTextAsync(checkConn, "SELECT Status FROM Tasks WHERE Id=$id", ("$id", id));
                if (current == "Paused") { paused = true; return true; }
                if (current == "Cancelled") throw new OperationCanceledException(ct);
                return false;
            });
        if (paused) {
            await logs.WriteAsync(id, "Info", $"演员信息补全已暂停：已完成 {result.Checked} 个演员，继续后将处理剩余项。", CancellationToken.None);
            return;
        }
        completed = result.Checked;
        string summary = $"已检查 {result.Checked} 个演员，更新资料 {result.UpdatedProfiles} 个，补头像 {result.DownloadedAvatars} 张，无新资料 {result.Skipped} 个。";
        string status = result.Warnings.Count > 0 ? "CompletedWithErrors" : "Completed";
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, """
            UPDATE Tasks SET Status=$status,Stage='Completed',Progress=100,CompletedItems=$completed,ResultJson=$result,
                ResultSummary=$summary,ErrorMessage=NULL,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND Status IN ('Preparing','Running')
            """, ("$status", status), ("$completed", completed), ("$result", JsonSerializer.Serialize(result)), ("$summary", summary), ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Info", summary, token);
        foreach (string warning in result.Warnings) {
            if (emittedWarnings.TryAdd(warning, 0))
                await logs.WriteAsync(id, "Warning", warning, token);
        }
    }

    private async Task<long?> ClaimAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        long id = await ScalarLongAsync(connection, "SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType='ActorProfileComplete' AND Status IN ('Pending','Retrying')", ("$none", 0));
        if (id == 0) return null;
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Preparing',Stage='Preparing',StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id AND Status IN ('Pending','Retrying')", ("$at", Now()), ("$id", id));
        return id;
    }

    private async Task<ActorProfileCompleteCommand> ReadCommandAsync(long id, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        string? payload = await ScalarTextAsync(connection, "SELECT PayloadJson FROM Tasks WHERE Id=$id", ("$id", id));
        try { return JsonSerializer.Deserialize<ActorProfileCompleteCommand>(payload ?? "{}", new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private async Task UpdateProgressAsync(long id, string stage, int total, int completed, double progress, string? provider, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Running',Stage=$stage,Progress=$progress,TotalItems=$total,CompletedItems=$completed,Provider=$provider,UpdatedAt=$at WHERE Id=$id AND Status IN ('Preparing','Running')",
            ("$stage", stage), ("$progress", progress), ("$total", total), ("$completed", completed), ("$provider", provider), ("$at", Now()), ("$id", id));
    }

    private async Task RecoverInterruptedAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Pending',Stage='Pending',ErrorMessage='上次运行异常中断，已恢复到队列。',UpdatedAt=$at WHERE TaskType='ActorProfileComplete' AND Status IN ('Preparing','Running')", ("$at", Now()));
    }
    private async Task MarkCancelledAsync(long id)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CompletedAt=$at,UpdatedAt=$at WHERE Id=$id", ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Warning", "演员信息补全任务已取消。");
    }
    private async Task FailAsync(long id, Exception error)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id", ("$error", error.Message), ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, "Error", error.Message);
    }
    private async Task<TaskMutationResult> UpdateCommandAsync(long id, string status, string stage, string message, bool cancel)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite);
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType='ActorProfileComplete'", ("$id", id)) == 0)
            throw new KeyNotFoundException("演员信息补全任务不存在。");
        await ExecuteAsync(connection, "UPDATE Tasks SET Status=$status,Stage=$stage,CancellationRequested=$cancel,CompletedAt=CASE WHEN $status='Cancelled' THEN $at ELSE CompletedAt END,UpdatedAt=$at WHERE Id=$id",
            ("$status", status), ("$stage", stage), ("$cancel", cancel ? 1 : 0), ("$at", Now()), ("$id", id));
        await logs.WriteAsync(id, status == "Cancelled" ? "Warning" : "Info", message);
        return new(id, status, message);
    }
    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token = default)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = mode,
            // A read-only shared-cache connection can otherwise make this process's
            // subsequent write connection fail with SQLITE_READONLY.
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        if (mode != SqliteOpenMode.ReadOnly) {
            await using SqliteCommand pragma = connection.CreateCommand();
            await SqlitePriority.ConfigureConnectionAsync(connection, mode, token);
        }
        return connection;
    }
    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand(); command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand(); command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }
    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand(); command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValueSafe(name, value ?? DBNull.Value);
        return (await command.ExecuteScalarAsync())?.ToString();
    }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
}

public sealed class MinnanoActorProfileProvider(IHttpClientFactory? clients = null, MetadataProviderSettingsService? settingsService = null) : IActorProfileProvider
{
    public const string DefaultBaseUrl = "https://www.minnano-av.com/";
    public string Name => "Minnano";
    public async Task<IReadOnlyList<ActorProfileCandidate>> SearchAsync(string name, IReadOnlyList<string> aliases, WebMetadataSettingsDto settings, CancellationToken cancellationToken)
    {
        ProviderNetworkSettingsDto network = settingsService is null ? ProviderNetworkSettingsDto.Default : await settingsService.ReadNetworkAsync();
        using HttpClient client = ActorHttp(clients, Name, settings, network);
        IReadOnlyList<string> primaryExpanded = ActorNameSanitizer.ExpandQueryNames(name, null);
        IReadOnlyList<string> expandedQueries = ActorNameSanitizer.ExpandQueryNames(name, aliases);
        var primaryNames = primaryExpanded.Select(NormalizeName).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var safeReverseNames = expandedQueries.Where(ActorNameSanitizer.IsSafeForAliasReverseMatch)
            .Select(NormalizeName).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var searchTerms = expandedQueries.Take(4).ToArray();
        var candidates = new List<ActorProfileCandidate>();
        foreach (string term in searchTerms) {
            Uri search = new(new Uri(settings.BaseUrl), $"search_result.php?search_word={Uri.EscapeDataString(term)}");
            string html = await GetTextAsync(client, search, settings, cancellationToken);
            foreach ((string url, string candidateName) in MinnanoParser.Results(html, search)) {
                string normCandidate = NormalizeName(candidateName);
                if (!primaryNames.Contains(normCandidate) && !safeReverseNames.Contains(normCandidate)) continue;
                string detail = await GetTextAsync(client, new Uri(url), settings, cancellationToken);
                ActorProfileData profile = MinnanoParser.Profile(detail) with { SourceUrl = ActorProfileService.NormalizeSourceUrl(url) };
                candidates.Add(new(Name, candidateName, url, primaryNames.Contains(normCandidate) ? 0.98 : 0.9, profile));
                if (candidates.Count >= 3) break;
            }
            if (candidates.Count > 0) break;
        }
        string[] distinctMinnano = candidates.Select(c => NormalizeName(c.MatchedName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctMinnano.Length > 1) {
            var exactMinnano = candidates.Where(c => primaryNames.Contains(NormalizeName(c.MatchedName))).ToList();
            if (exactMinnano.Select(c => NormalizeName(c.MatchedName)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                return exactMinnano;
            return [];
        }
        return candidates;
    }
    public async Task<ProviderConnectionResult> TestConnectionAsync(WebMetadataSettingsDto settings, CancellationToken cancellationToken) =>
        await TestAsync(clients, Name, settings, cancellationToken, settingsService is null ? null : await settingsService.ReadNetworkAsync());

    internal static HttpClient ActorHttp(IHttpClientFactory? clients, string name, WebMetadataSettingsDto settings, ProviderNetworkSettingsDto? network = null)
    {
        HttpClient client = clients is not null && (network is null || network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            ? clients.CreateClient(name)
            : ProviderHttpClients.Create(settings.TimeoutSeconds, ProviderHttpClients.ForEndpoint(settings.BaseUrl, network ?? ProviderNetworkSettingsDto.Default), settings.Cookie);
        client.Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        return client;
    }
    internal static async Task<string> GetTextAsync(HttpClient client, Uri uri, WebMetadataSettingsDto settings, CancellationToken token, bool skipHtmlBlockCheck = false)
    {
        try {
            Uri credentialOrigin = new(settings.BaseUrl);
            for (int attempt = 0; attempt < 2; attempt++) {
                using HttpResponseMessage response = await ScopedProviderHttp.GetAsync(
                    client, uri, credentialOrigin, settings.Cookie, token,
                    cookieJar: null, defaultCookies: null, referer: settings.BaseUrl, applyBrowserHeaders: true);
                if (response.StatusCode == (HttpStatusCode)429 && attempt == 0) {
                    TimeSpan? wait = response.Headers.RetryAfter?.Delta;
                    if (wait is { } d && d > TimeSpan.Zero && d <= TimeSpan.FromSeconds(5)) {
                        await Task.Delay(d, token);
                        continue;
                    }
                }
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(ProviderParsing.StatusMessage(uri.Host, response.StatusCode));
                string text = await response.Content.ReadAsStringAsync(token);
                if (!skipHtmlBlockCheck) {
                    if (DirectScrapeBlockDetector.Detect(response.StatusCode, response.RequestMessage?.RequestUri, text) is { } blocked)
                        throw DirectScrapeBlockExceptionHelper.Create(blocked.Kind, blocked.Message);
                    if (ProviderParsing.LooksBlocked(text)) throw new InvalidOperationException("来源返回了验证或登录页面。");
                }
                return text;
            }
            throw new InvalidOperationException(ProviderParsing.StatusMessage(uri.Host, (HttpStatusCode)429));
        } catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested) {
            throw new ProviderNetworkException(uri.Host, uri, error is TaskCanceledException ? $"{uri.Host} 请求超时。" : error.Message, error);
        }
    }
    internal static async Task<ProviderConnectionResult> TestAsync(IHttpClientFactory? clients, string name, WebMetadataSettingsDto settings, CancellationToken token, ProviderNetworkSettingsDto? network = null)
    {
        var watch = Stopwatch.StartNew();
        try {
            Uri uri = new(settings.BaseUrl);
            string trace = await ProviderNetworkDiagnostics.ProbeAsync(name, uri, settings.TimeoutSeconds,
                request => ProviderNetworkDiagnostics.BrowserHeaders(request, settings.Cookie, settings.BaseUrl), token, network);
            bool success = trace.Contains("HTTP 200", StringComparison.OrdinalIgnoreCase)
                && !trace.Contains("Cloudflare: detected", StringComparison.OrdinalIgnoreCase)
                && !trace.Contains("Blocked Page:", StringComparison.OrdinalIgnoreCase);
            return new(success, name, trace, watch.ElapsedMilliseconds);
        } catch (Exception error) when (error is HttpRequestException or TaskCanceledException) {
            return new(false, name, error is TaskCanceledException ? $"{name} HTTP Timeout" : $"{name} 网络请求失败：{error.Message}", watch.ElapsedMilliseconds);
        }
    }
    private static string NormalizeName(string value) => Regex.Replace(value ?? "", @"[\s・･·]", "").ToUpperInvariant();
}

public sealed class WikipediaJpActorProfileProvider(IHttpClientFactory? clients = null, MetadataProviderSettingsService? settingsService = null) : IActorProfileProvider
{
    public const string DefaultBaseUrl = "https://ja.wikipedia.org/";
    public string Name => "Wikipedia JP";
    public async Task<IReadOnlyList<ActorProfileCandidate>> SearchAsync(string name, IReadOnlyList<string> aliases, WebMetadataSettingsDto settings, CancellationToken cancellationToken)
    {
        ProviderNetworkSettingsDto network = settingsService is null ? ProviderNetworkSettingsDto.Default : await settingsService.ReadNetworkAsync();
        using HttpClient client = MinnanoActorProfileProvider.ActorHttp(clients, Name, settings, network);
        string[] searchTerms = ActorNameSanitizer.ExpandQueryNames(name, aliases)
            .Take(4)
            .ToArray();
        foreach (string term in searchTerms) {
            Uri uri = new(new Uri(settings.BaseUrl), $"w/api.php?action=query&generator=search&gsrsearch={Uri.EscapeDataString(term)}&gsrlimit=5&prop=extracts|info|revisions&exintro=1&explaintext=1&inprop=url&rvprop=content&rvsection=0&rvslots=main&format=json&formatversion=2");
            string json = await MinnanoActorProfileProvider.GetTextAsync(client, uri, settings, cancellationToken, skipHtmlBlockCheck: true);
            IReadOnlyList<ActorProfileCandidate> parsed = WikipediaJpParser.Parse(json, name, aliases);
            if (parsed.Count > 0) return parsed;
        }
        return [];
    }
    public async Task<ProviderConnectionResult> TestConnectionAsync(WebMetadataSettingsDto settings, CancellationToken cancellationToken) =>
        await MinnanoActorProfileProvider.TestAsync(clients, Name, settings, cancellationToken, settingsService is null ? null : await settingsService.ReadNetworkAsync());
}

internal static class MinnanoParser
{
    public static IReadOnlyList<(string Url, string Name)> Results(string html, Uri baseUri) =>
        Regex.Matches(html, @"<a[^>]*href=[""']([^""']*(?:actress|av_actress)[^""']*)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)
            .Select(match => (ProviderParsing.Absolute(match.Groups[1].Value, baseUri)!, ProviderParsing.Text(match.Groups[2].Value)))
            .Where(value => value.Item1 is not null && value.Item2.Length > 0).Distinct().ToArray();

    public static ActorProfileData Profile(string html)
    {
        string? birthday = ProviderParsing.Date(ProviderParsing.Labeled(html, "生年月日", "誕生日"));
        int? height = Number(ProviderParsing.Labeled(html, "身長"));
        string? rawMeasurements = ProviderParsing.Labeled(html, "スリーサイズ", "3サイズ", "サイズ");
        string? measurements = ActorProfileService.NormalizeMeasurements(rawMeasurements);
        string? labeledCup = ProviderParsing.Labeled(html, "カップ", "罩杯");
        string? cup = Regex.Match(labeledCup ?? "", @"(?<![A-Za-z])([A-N])(?=\s*(?:カップ|罩杯)|(?![A-Za-z]))", RegexOptions.IgnoreCase) is { Success: true } cupMatch
            ? cupMatch.Groups[1].Value.ToUpperInvariant()
            : null;
        if (cup is null && !string.IsNullOrWhiteSpace(rawMeasurements)) {
            Match parenCup = Regex.Match(rawMeasurements, @"[\(（]\s*([A-N])\s*(?:カップ|罩杯)?\s*[\)）]|([A-N])\s*(?:カップ|罩杯)", RegexOptions.IgnoreCase);
            if (parenCup.Success)
                cup = (parenCup.Groups[1].Success ? parenCup.Groups[1].Value : parenCup.Groups[2].Value).ToUpperInvariant();
        }
        string? bloodType = ActorProfileService.NormalizeBloodType(ProviderParsing.Labeled(html, "血液型"));
        string? debutDate = ActorProfileService.NormalizeDebutDate(ProviderParsing.Labeled(html, "デビュー", "デビュー日", "デビュー作"));
        string[] aliases = ProviderParsing.Links(html, "alias", "actress").Take(12).ToArray();
        string? avatar = ProviderParsing.Meta(html, "og:image");
        return new(birthday, height, cup, null, ProviderParsing.Labeled(html, "デビュー", "活動期間"), null, aliases, avatar,
            Measurements: measurements, BloodType: bloodType, DebutDate: debutDate);
    }
    private static int? Number(string? value) => Regex.Match(value ?? "", @"\d{3}") is { Success: true } match && int.TryParse(match.Value, out int number) && number is >= 100 and <= 250 ? number : null;
}

internal static class WikipediaJpParser
{
    private static readonly Regex PersonInfoboxRegex = new(
        @"\{\{\s*(?:AV女優|女優|タレント|モデル|グラビアアイドル|Infobox\s+(?:人物|person|actor|actress|model|adult\s+biography)|基礎情報\s+人物)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TargetDomainPositiveRegex = new(
        @"(?:AV女優|アダルトビデオ|セクシー女優|グラビアアイドル|ストリッパー|ヌードモデル|着エロ|ピンク映画|イメージビデオ|スリーサイズ|[A-NＡ-Ｎ]\s*カップ|AVデビュー|女優)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PersonExtractRegex = new(
        @"(?:AV女優|セクシー女優|女優|タレント|モデル|グラビア|アイドル|ストリッパー|ヌードモデル|デビュー|スリーサイズ|身長\s*\d{3}|[A-NＡ-Ｎ]\s*カップ|生年月日)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NonTargetDomainNegativeRegex = new(
        @"(?:プロレスラー|総合格闘家|格闘家|ボクサー|プロ野球|野球選手|サッカー選手|バスケットボール選手|バレーボール選手|テニス選手|ゴルファー|力士|大相撲|競輪選手|競艇選手|騎手|陸上競技|水泳選手|フィギュアスケート|柔道家|剣道家|空手家|シンガーソングライター|ロックバンド|音楽グループ|音楽ユニット|ボーカリスト|ギタリスト|ベーシスト|ドラマー|ピアニスト|作曲家|作詞家|指揮者|ラッパー|架空の人物|登場人物|マスコット|ゆるキャラ|キャラクター|バーチャルYouTuber|VTuber|漫画作品|日本の漫画|日本のアニメ|テレビアニメ|コンピューターゲーム|コンピュータゲーム|政治家|衆議院議員|参議院議員|お笑い芸人|お笑いタレント|落語家|漫才師|小説家|漫画家|映画監督|実業家|学者|大学教授|アナウンサー|男性声優|男性俳優|日本の男優|男子プロ|男子選手)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NonTargetDisambiguationTitleRegex = new(
        @"[\(（]\s*(?:プロレスラー|格闘家|歌手|ミュージシャン|バンド|声優|漫画|アニメ|ゲーム|キャラクター|架空|政治家|芸人|小説家|映画|楽曲|アルバム|曲|駅|企業|町|市|村)\s*[\)）]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WikiParserCssRegex = new(
        @"(?:\.mw-parser-output[^{}\n]*\{[^}]*\}\s*)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string CleanWikiPlainText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = WebUtility.HtmlDecode(raw);
        s = WikiParserCssRegex.Replace(s, " ");
        s = Regex.Replace(s, @"\.mw-parser-output[^\n]*", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[ \t\u00A0]+", " ");
        s = Regex.Replace(s, @"\s*\r?\n\s*", "\n").Trim();
        return s;
    }

    public static IReadOnlyList<ActorProfileCandidate> Parse(string json, string name, IReadOnlyList<string> aliases)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("query", out JsonElement query) || !query.TryGetProperty("pages", out JsonElement pages) || pages.ValueKind != JsonValueKind.Array) return [];
        IReadOnlyList<string> primaryExpanded = ActorNameSanitizer.ExpandQueryNames(name, null);
        IReadOnlyList<string> expandedQueries = ActorNameSanitizer.ExpandQueryNames(name, aliases);
        var primaryNames = primaryExpanded.Select(Normalize).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var safeReverseNames = expandedQueries
            .Where(ActorNameSanitizer.IsSafeForAliasReverseMatch)
            .Select(Normalize)
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<ActorProfileCandidate>();
        foreach (JsonElement page in pages.EnumerateArray()) {
            string title = page.TryGetProperty("title", out JsonElement titleValue) ? titleValue.GetString() ?? "" : "";
            string rawExtract = page.TryGetProperty("extract", out JsonElement extractValue) ? extractValue.GetString() ?? "" : "";
            string extract = CleanWikiPlainText(rawExtract);
            if (IsDisambiguation(extract)) continue;
            if (NonTargetDisambiguationTitleRegex.IsMatch(title)) continue;

            string wikitext = ReadSection0Wikitext(page);
            Dictionary<string, string> infobox = ParseInfobox(wikitext);
            string baseTitle = StripDisambiguationSuffix(title);
            if (Regex.IsMatch(baseTitle, @"^\d+$")) continue;
            string[] parsedAliases = ExtractAliases(infobox, title, baseTitle);

            string normTitle = Normalize(title);
            string normBase = Normalize(baseTitle);
            bool exactPrimaryTitle = primaryNames.Contains(normTitle) || primaryNames.Contains(normBase);
            bool safeAliasTitle = safeReverseNames.Contains(normTitle) || safeReverseNames.Contains(normBase);
            bool titleMatched = exactPrimaryTitle || safeAliasTitle;
            bool aliasMatched = safeReverseNames.Count > 0 && parsedAliases.Any(alias => safeReverseNames.Contains(Normalize(alias)));
            if (!titleMatched && !aliasMatched) continue;

            string leadSnippet = extract.Length <= 220 ? extract : extract[..220];
            bool hasTargetPositive = TargetDomainPositiveRegex.IsMatch(extract)
                || Regex.IsMatch(wikitext, @"\{\{\s*AV女優", RegexOptions.IgnoreCase)
                || GetField(infobox, "スリーサイズ", "ブラのサイズ", "カップ") is not null;
            if (NonTargetDomainNegativeRegex.IsMatch(leadSnippet) && !hasTargetPositive) continue;
            string? wikiGender = CleanWikiValue(GetField(infobox, "性別"));
            if (!string.IsNullOrWhiteSpace(wikiGender) && ActorNameSanitizer.IsMaleGenderValue(wikiGender)) continue;

            bool hasPersonInfobox = PersonInfoboxRegex.IsMatch(wikitext)
                || GetField(infobox, "生年月日", "誕生日", "身長", "スリーサイズ", "ブラのサイズ", "カップ", "デビュー") is not null;
            bool hasPersonExtract = PersonExtractRegex.IsMatch(extract);
            if (!hasPersonInfobox && !hasPersonExtract) continue;

            string url = page.TryGetProperty("fullurl", out JsonElement urlValue) ? urlValue.GetString() ?? "" : "";

            string? birth = ParseWikiDate(GetField(infobox, "生年月日", "誕生日"))
                ?? ParseWikiBirthDateFromExtract(extract);
            int? height = ParseHeight(GetField(infobox, "身長"))
                ?? (Regex.Match(extract, @"身長\s*(\d{3})\s*cm", RegexOptions.IgnoreCase) is { Success: true } heightMatch ? int.Parse(heightMatch.Groups[1].Value) : null);
            string? birthplace = CleanWikiValue(GetField(infobox, "出身地", "出生地"));
            if (string.IsNullOrWhiteSpace(birthplace))
                birthplace = Regex.Match(extract, @"(?:出身地|出生地)[は:：\s]*([^。、\n]{2,40})") is { Success: true } place ? place.Groups[1].Value.Trim() : null;

            string? rawInfoboxMeas = CleanWikiValue(GetField(infobox, "スリーサイズ", "3サイズ", "サイズ"));
            string? measurements = ActorProfileService.NormalizeMeasurements(rawInfoboxMeas);
            if (measurements is null
                && Regex.Match(extract, @"(?:スリーサイズ|サイズ)[は:：\s]*([BＢ]?\s*\d{2,3}\s*(?:cm)?\s*(?:[\(（][A-NＡ-Ｎ](?:カップ)?[\)）])?\s*[-‐–/・\s]+[WＷ]?\s*\d{2,3}\s*(?:cm)?\s*[-‐–/・\s]+[HＨ]?\s*\d{2,3})") is { Success: true } measMatch) {
                measurements = ActorProfileService.NormalizeMeasurements(measMatch.Groups[1].Value);
            }

            string? cup = ParseCup(CleanWikiValue(GetField(infobox, "ブラのサイズ", "カップ", "カップサイズ")))
                ?? ParseCup(rawInfoboxMeas)
                ?? (Regex.Match(extract, @"([A-N])\s*カップ", RegexOptions.IgnoreCase) is { Success: true } extractCup ? extractCup.Groups[1].Value.ToUpperInvariant() : null);

            string? bloodType = ActorProfileService.NormalizeBloodType(CleanWikiValue(GetField(infobox, "血液型")));
            if (bloodType is null && Regex.Match(extract, @"血液型[は:：\s]*([ABOＡＢＯ]{1,2})\s*型?") is { Success: true } bloodMatch)
                bloodType = ActorProfileService.NormalizeBloodType(bloodMatch.Groups[1].Value);

            string? activityPeriod = CleanWikiValue(GetField(infobox, "活動期間"));
            string? debutDate = ActorProfileService.NormalizeDebutDate(CleanWikiValue(GetField(infobox, "デビュー", "デビュー日", "デビュー年", "活動開始")));
            if (debutDate is null && Regex.Match(extract, @"(19\d{2}|20\d{2})年(\d{1,2})月(?:(\d{1,2})日)?[^。\n]{0,24}デビュー") is { Success: true } debutBefore)
                debutDate = ActorProfileService.NormalizeDebutDate(debutBefore.Value);
            else if (debutDate is null && Regex.Match(extract, @"デビュー[は:：\s]*(19\d{2}|20\d{2})年(?:(\d{1,2})月)?(?:(\d{1,2})日)?") is { Success: true } debutAfter)
                debutDate = ActorProfileService.NormalizeDebutDate(debutAfter.Value);

            // Include the canonical Wikipedia title as an alias when matched via former name / alias
            var finalAliases = new List<string>(parsedAliases);
            if (!string.IsNullOrWhiteSpace(baseTitle) && !Normalize(baseTitle).Equals(Normalize(name), StringComparison.OrdinalIgnoreCase))
                finalAliases.Add(baseTitle);
            string[] distinctAliases = finalAliases
                .Where(a => !string.IsNullOrWhiteSpace(a) && !Normalize(a).Equals(Normalize(name), StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(16)
                .ToArray();

            string description = extract.Length <= 500 ? extract : extract[..500];
            double confidence = exactPrimaryTitle ? 0.96 : 0.92;
            results.Add(new("Wikipedia JP", baseTitle.Length > 0 ? baseTitle : title, url, confidence, new(
                birth, height, cup, birthplace, activityPeriod, description, distinctAliases,
                Measurements: measurements, BloodType: bloodType, DebutDate: debutDate,
                SourceUrl: ActorProfileService.NormalizeSourceUrl(url))));
        }
        string[] distinctWikiPeople = results.Select(r => Normalize(r.MatchedName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctWikiPeople.Length > 1) {
            var exactWiki = results.Where(r => primaryNames.Contains(Normalize(r.MatchedName))).ToList();
            if (exactWiki.Select(r => Normalize(r.MatchedName)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                return exactWiki;
            return [];
        }
        return results;
    }

    private static string ReadSection0Wikitext(JsonElement page)
    {
        if (!page.TryGetProperty("revisions", out JsonElement revisions) || revisions.ValueKind != JsonValueKind.Array)
            return string.Empty;
        foreach (JsonElement rev in revisions.EnumerateArray()) {
            if (rev.ValueKind != JsonValueKind.Object) continue;
            if (rev.TryGetProperty("slots", out JsonElement slots) && slots.ValueKind == JsonValueKind.Object
                && slots.TryGetProperty("main", out JsonElement main) && main.ValueKind == JsonValueKind.Object
                && main.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? string.Empty;
            if (rev.TryGetProperty("content", out JsonElement direct) && direct.ValueKind == JsonValueKind.String)
                return direct.GetString() ?? string.Empty;
            if (rev.TryGetProperty("*", out JsonElement legacy) && legacy.ValueKind == JsonValueKind.String)
                return legacy.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    internal static Dictionary<string, string> ParseInfobox(string wikitext)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(wikitext)) return fields;
        Match start = Regex.Match(wikitext, @"\{\{\s*(?:AV女優|Infobox\b[^|\r\n]*|基礎情報\b[^|\r\n]*)", RegexOptions.IgnoreCase);
        if (!start.Success) return fields;

        int pos = start.Index + 2;
        int depth = 1;
        int end = wikitext.Length;
        while (pos < wikitext.Length - 1 && depth > 0) {
            if (wikitext[pos] == '{' && wikitext[pos + 1] == '{') { depth++; pos += 2; continue; }
            if (wikitext[pos] == '}' && wikitext[pos + 1] == '}') { depth--; pos += 2; if (depth == 0) { end = pos - 2; break; } continue; }
            pos++;
        }
        string block = wikitext[start.Index..Math.Min(end, wikitext.Length)];

        // Split top-level parameters separated by '|' outside nested {{...}} and [[...]].
        var parts = new List<string>();
        int braceDepth = 0, bracketDepth = 0, partStart = 0;
        for (int i = 0; i < block.Length; i++) {
            char c = block[i];
            char next = i + 1 < block.Length ? block[i + 1] : '\0';
            if (c == '{' && next == '{') { braceDepth++; i++; continue; }
            if (c == '}' && next == '}') { braceDepth = Math.Max(0, braceDepth - 1); i++; continue; }
            if (c == '[' && next == '[') { bracketDepth++; i++; continue; }
            if (c == ']' && next == ']') { bracketDepth = Math.Max(0, bracketDepth - 1); i++; continue; }
            if (c == '|' && braceDepth == 1 && bracketDepth == 0) {
                parts.Add(block[partStart..i]);
                partStart = i + 1;
            }
        }
        if (partStart < block.Length) parts.Add(block[partStart..]);

        foreach (string rawPart in parts.Skip(1)) {
            int eq = rawPart.IndexOf('=');
            if (eq <= 0) continue;
            string key = rawPart[..eq].Trim();
            string value = rawPart[(eq + 1)..].Trim();
            if (key.Length > 0 && value.Length > 0 && !fields.ContainsKey(key))
                fields[key] = value;
        }
        return fields;
    }

    private static string? GetField(Dictionary<string, string> fields, params string[] keys)
    {
        foreach (string key in keys)
            if (fields.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }

    private static string? ParseWikiDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        Match tmpl = Regex.Match(raw, @"\{\{\s*(?:生年月日と年齢|Birth date and age|生年月日と年齢2|death date and age)[^|]*\|(?<y>19\d{2}|20\d{2})\|(?<m>\d{1,2})\|(?<d>\d{1,2})", RegexOptions.IgnoreCase);
        if (tmpl.Success)
            return $"{tmpl.Groups["y"].Value}-{int.Parse(tmpl.Groups["m"].Value):00}-{int.Parse(tmpl.Groups["d"].Value):00}";
        Match jp = Regex.Match(raw, @"(?<y>19\d{2}|20\d{2})年\s*(?<m>\d{1,2})月\s*(?<d>\d{1,2})日");
        if (jp.Success)
            return $"{jp.Groups["y"].Value}-{int.Parse(jp.Groups["m"].Value):00}-{int.Parse(jp.Groups["d"].Value):00}";
        Match iso = Regex.Match(raw, @"(?<y>19\d{2}|20\d{2})[-/](?<m>\d{1,2})[-/](?<d>\d{1,2})");
        if (iso.Success)
            return $"{iso.Groups["y"].Value}-{int.Parse(iso.Groups["m"].Value):00}-{int.Parse(iso.Groups["d"].Value):00}";
        return null;
    }

    private static int? ParseHeight(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string clean = CleanWikiValue(raw) ?? raw;
        Match m = Regex.Match(clean, @"(?<!\d)(\d{3})(?:\.\d+)?\s*(?:cm|センチ)?", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out int h) && h is >= 100 and <= 250 ? h : null;
    }

    private static string? ParseCup(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        Match m = Regex.Match(raw, @"(?<![A-Za-z])([A-N])(?=\s*(?:カップ|罩杯|[\)）])|(?![A-Za-z]))", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? ParseWikiBirthDateFromExtract(string? extract)
    {
        if (string.IsNullOrWhiteSpace(extract)) return null;
        // Prefer dates inside the opening biographical parentheses (e.g. "1997年2月25日 - ") or near birth markers.
        Match parenBirth = Regex.Match(extract, @"[\(（][^\)）]{0,80}?(?<y>19\d{2}|20\d{2})年\s*(?<m>\d{1,2})月\s*(?<d>\d{1,2})日(?:\s*[-–—~〜]|\s*生まれ)");
        if (parenBirth.Success)
            return $"{parenBirth.Groups["y"].Value}-{int.Parse(parenBirth.Groups["m"].Value):00}-{int.Parse(parenBirth.Groups["d"].Value):00}";
        Match explicitBirth = Regex.Match(extract, @"(?:生年月日|誕生日)[は:：\s]*(?<y>19\d{2}|20\d{2})年\s*(?<m>\d{1,2})月\s*(?<d>\d{1,2})日");
        if (explicitBirth.Success)
            return $"{explicitBirth.Groups["y"].Value}-{int.Parse(explicitBirth.Groups["m"].Value):00}-{int.Parse(explicitBirth.Groups["d"].Value):00}";
        Match bornSuffix = Regex.Match(extract, @"(?<y>19\d{2}|20\d{2})年\s*(?<m>\d{1,2})月\s*(?<d>\d{1,2})日\s*(?:生まれ|生\b)");
        if (bornSuffix.Success)
            return $"{bornSuffix.Groups["y"].Value}-{int.Parse(bornSuffix.Groups["m"].Value):00}-{int.Parse(bornSuffix.Groups["d"].Value):00}";
        return null;
    }

    private static string[] ExtractAliases(Dictionary<string, string> infobox, string title, string baseTitle)
    {
        var list = new List<string>();
        // Exclude "愛称" (nicknames) so short generic pet names never pollute Alias.
        foreach (string key in new[] { "別名", "旧芸名", "別名義" }) {
            if (!infobox.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw)) continue;
            string pre = Regex.Replace(raw, @"<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^>]*/>|<!--[\s\S]*?-->", " ", RegexOptions.IgnoreCase);
            pre = Regex.Replace(pre, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            pre = Regex.Replace(pre, @"\{\{\s*(?:ubl|unbulleted list|plainlist|hlist|flatlist)\s*\|([\s\S]*?)\}\}", "$1", RegexOptions.IgnoreCase);
            foreach (string token in pre.Split(['\n', '、', '，', ',', '/', '／', '|', '*'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                string? cleaned = CleanWikiValue(token);
                if (string.IsNullOrWhiteSpace(cleaned)) continue;
                // Remove trailing explanatory notes like "(旧名)" or "（2020年まで）"
                cleaned = Regex.Replace(cleaned, @"\s*[\(（][^\)）]{1,24}[\)）]\s*$", "").Trim();
                if (cleaned.Length is < 2 or > 40) continue;
                if (ActorNameSanitizer.IsUltraShortGenericName(cleaned)) continue;
                if (Normalize(cleaned) == Normalize(title) || Normalize(cleaned) == Normalize(baseTitle)) continue;
                list.Add(cleaned);
            }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
    }

    private static string? CleanWikiValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = WebUtility.HtmlDecode(raw);
        s = Regex.Replace(s, @"<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^>]*/>|<!--[\s\S]*?-->", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*/?>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        // Unwrap [[Target|Label]] -> Label and [[Target]] -> Target
        s = Regex.Replace(s, @"\[\[[^|\]]+\|([^\]]+)\]\]", "$1");
        s = Regex.Replace(s, @"\[\[([^\]]+)\]\]", "$1");
        // Unwrap common Japanese location/flag templates like {{JPN}} or {{仮リンク|表示|...}}
        s = Regex.Replace(s, @"\{\{\s*仮リンク\|([^|\}]+)[^}]*\}\}", "$1");
        s = Regex.Replace(s, @"\{\{\s*(?:JPN|Flagicon[^}]*|efn[^}]*|要出典[^}]*)\s*\}\}", "", RegexOptions.IgnoreCase);
        // Strip nested {{...}} templates iteratively from innermost outward.
        for (int pass = 0; pass < 4; pass++) {
            string next = Regex.Replace(s, @"\{\{[^{}]*\}\}", "");
            if (string.Equals(next, s, StringComparison.Ordinal)) break;
            s = next;
        }
        s = WikiParserCssRegex.Replace(s, " ");
        s = s.Replace("'''", "").Replace("''", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s;
    }

    private static string StripDisambiguationSuffix(string title) =>
        Regex.Replace(title ?? "", @"\s*[\(（]\s*(?:AV女優|女優|タレント|モデル|グラビアアイドル)\s*[\)）]\s*$", "").Trim();

    private static string Normalize(string value) => Regex.Replace(value ?? "", @"[\s・･·（）()]", "").ToUpperInvariant();
    private static bool IsDisambiguation(string value) => value.Contains("曖昧さ回避", StringComparison.Ordinal) || value.Contains("同名", StringComparison.Ordinal) && value.Length < 150;
}
