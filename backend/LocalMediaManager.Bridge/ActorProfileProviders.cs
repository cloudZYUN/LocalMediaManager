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
public sealed record ActorProfileCompleteCommand(string? Search = null, int Limit = 24, bool AllActors = false);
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
        bool hasBirth = existing.HasBirth || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.BirthDate));
        bool hasHeight = existing.HasHeight || candidates.Any(c => c.Profile.HeightCm is >= 100 and <= 250);
        bool hasCup = existing.HasCup || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.Cup));
        bool hasDesc = existing.HasDesc || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.Description));
        bool hasAvatar = existing.HasAvatar || candidates.Any(c => c.Confidence >= 0.9 && !string.IsNullOrWhiteSpace(c.Profile.AvatarUrl));
        bool hasMeasurements = existing.HasMeasurements || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.Measurements));
        bool hasBloodType = existing.HasBloodType || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.BloodType));
        bool hasDebutDate = existing.HasDebutDate || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.DebutDate));
        bool hasSourceUrl = existing.HasSourceUrl || candidates.Any(c => !string.IsNullOrWhiteSpace(c.Profile.SourceUrl) || !string.IsNullOrWhiteSpace(c.SourceUrl));
        return hasBirth && hasHeight && hasCup && hasDesc && hasAvatar && hasMeasurements && hasBloodType && hasDebutDate && hasSourceUrl;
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
        int parallelism = targets.Count > 1 ? 4 : 1;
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
                        bool skipAvatarInBatch = !existingState.HasAvatar
                            && existingState.AvatarFetchStatus is "NoSource" or "InvalidPlaceholder";
                        ActorProfilePreview preview = await PreviewCoreAsync(actor.Id, null, stopWhenComplete: true, actorToken, existingState);
                        foreach (string w in preview.Warnings) warnings.Enqueue(w);
                        if (onActorLog is not null)
                            foreach (string warning in preview.Warnings) await onActorLog(actor, warning);
                        ActorProfileCandidate? candidate = preview.Candidates.FirstOrDefault(value => value.Confidence >= 0.95)
                            ?? (preview.Candidates.Count == 1 ? preview.Candidates[0] : null);
                        if (candidate is null) {
                            string sourcesSummary = preview.AttemptedSources is { Count: > 0 }
                                ? $"已查询来源（{string.Join("、", preview.AttemptedSources)}），未找到可自动确认的资料候选。"
                                : "未启用任何演员资料来源，无法补全资料。";
                            if (preview.Warnings.Count == 0) {
                                string message = $"{actor.Name}: {sourcesSummary}";
                                warnings.Enqueue(message);
                                if (onActorLog is not null) await onActorLog(actor, sourcesSummary);
                            } else if (preview.AttemptedSources is { Count: > 1 } && onActorLog is not null) {
                                await onActorLog(actor, sourcesSummary);
                            }
                            if (preview.Warnings.Count == 0 && !existingState.HasExtendedChecked0043)
                                await profiles.MarkExtendedProfileCheckedAsync(actor.Id, actorToken);
                            if (preview.Warnings.Count == 0 && preview.AttemptedSources is { Count: > 0 })
                                await profiles.MarkBatchNoMetadataCheckedAsync(actor.Id, actorToken);
                            if (skipAvatarInBatch) {
                                if (onActorLog is not null) await onActorLog(actor, $"演员头像已记忆为「{existingState.AvatarFetchStatus}」，本次批量补全跳过重试。");
                                Interlocked.Increment(ref skipped);
                                return;
                            }
                            (int javBusAvatars, bool javBusPlaceholder, string? javBusError) = existingState.HasAvatar
                                ? (0, false, (string?)null)
                                : await TryDownloadJavBusActorAvatarWithOutcomeAsync(actor, localWarnings, onActorLog, actorToken);
                            foreach (string w in localWarnings) warnings.Enqueue(w);
                            Interlocked.Add(ref downloadedAvatars, javBusAvatars);
                            if (!existingState.HasAvatar) {
                                if (javBusAvatars > 0)
                                    await UpdateAvatarFetchStateAsync(actor.Id, "Ready", null, actorToken);
                                else if (javBusPlaceholder && javBusError is null)
                                    await UpdateAvatarFetchStateAsync(actor.Id, "InvalidPlaceholder", "来源仅返回占位图，批量补全已自动跳过（可单点重试）", actorToken);
                                else if (preview.Warnings.Count > 0 || javBusError is not null)
                                    await UpdateAvatarFetchStateAsync(actor.Id, "TransientFailure", javBusError ?? preview.Warnings.FirstOrDefault(), actorToken);
                                else
                                    await UpdateAvatarFetchStateAsync(actor.Id, "NoSource", "已查来源均未提供头像，批量补全已自动跳过（可单点重试）", actorToken);
                            }
                            if (javBusAvatars == 0) Interlocked.Increment(ref skipped);
                            return;
                        }

                        var updatedFields = new List<string>();
                        foreach (ActorProfileCandidate item in preview.Candidates.Where(value => value.Confidence >= 0.85)) {
                            ActorProfileMergeResult merge = await profiles.MergeAsync(actor.Id, item, actorToken);
                            updatedFields.AddRange(merge.UpdatedFields);
                            if (onActorLog is not null && item.Diagnostic is not null)
                                await onActorLog(actor, $"{item.Source} 演员资料诊断：{item.Diagnostic}；本来源保存字段：{string.Join(", ", merge.UpdatedFields)}。");
                        }
                        if (preview.Warnings.Count == 0 && !existingState.HasExtendedChecked0043)
                            await profiles.MarkExtendedProfileCheckedAsync(actor.Id, actorToken);
                        if (preview.Warnings.Count == 0 && updatedFields.Count == 0 && preview.AttemptedSources is { Count: > 0 })
                            await profiles.MarkBatchNoMetadataCheckedAsync(actor.Id, actorToken);
                        if (updatedFields.Count > 0) Interlocked.Increment(ref updatedProfiles);
                        if (onActorLog is not null)
                            await onActorLog(actor, updatedFields.Count > 0
                                ? $"按来源优先级补全资料，新增字段：{string.Join(", ", updatedFields.Distinct(StringComparer.OrdinalIgnoreCase))}。"
                                : $"已匹配 {candidate.Source}，资料无需更新。");

                        bool avatarReady = existingState.HasAvatar;
                        if (avatarReady) {
                            if (existingState.AvatarFetchStatus != "Ready")
                                await UpdateAvatarFetchStateAsync(actor.Id, "Ready", null, actorToken);
                        } else if (skipAvatarInBatch) {
                            if (onActorLog is not null)
                                await onActorLog(actor, $"演员头像已记忆为「{existingState.AvatarFetchStatus}」，本次批量补全跳过头像抓取（可在演员详情页单独重试）。");
                        } else {
                            bool sawPlaceholder = false;
                            string? transientAvatarError = null;
                            if (imageImporter is not null && enabledAvatarSources is not null) {
                                foreach (ActorProfileCandidate avatarCandidate in preview.Candidates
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
                                        warnings.Enqueue(w);
                                        if (!avatar.SawPlaceholder && transientAvatarError is null)
                                            transientAvatarError = w;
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

        return new(checkedCount, updatedProfiles, downloadedAvatars, skipped, warnings.Take(8).ToArray());
    }

    private async Task<IReadOnlyList<(IActorProfileProvider, WebMetadataSettingsDto)>> ProvidersAsync(string? source)
    {
        var values = new List<(IActorProfileProvider, WebMetadataSettingsDto)> {
            (minnano, await settings.ReadMinnanoAsync()),
            (wikipedia, await settings.ReadWikipediaJpAsync()),
        };
        if (amane is not null) {
            AmaneSettingsDto amaneSettings = await settings.ReadAmaneAsync();
            values.Add((amane, new WebMetadataSettingsDto(amaneSettings.Enabled, amaneSettings.ActorProfilePriority,
                amaneSettings.BaseUrl, Math.Min(amaneSettings.TimeoutSeconds, 35), 0, amaneSettings.ApiToken,
                amaneSettings.DownloadImages, amaneSettings.FillMissingOnly)));
        }
        if (metaTube is not null) {
            MetaTubeSettingsDto metaTubeSettings = await settings.ReadMetaTubeAsync();
            values.Add((metaTube, new WebMetadataSettingsDto(metaTubeSettings.Enabled, 4,
                metaTubeSettings.BaseUrl, Math.Min(metaTubeSettings.TimeoutSeconds, 30), 1, "",
                metaTubeSettings.DownloadImages, true)));
        }
        values = values.OrderBy(item => item.Item2.Priority).ToList();
        return string.IsNullOrWhiteSpace(source) ? values : values.Where(item => item.Item1.Name.Equals(source, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public async Task<ActorAvatarRefreshResult> RefreshActorAvatarAsync(long actorId, CancellationToken cancellationToken)
    {
        if (actorId <= 0) throw new ArgumentOutOfRangeException(nameof(actorId));
        if (imageImporter is null)
            return new(actorId, false, "Unavailable", "头像下载组件未就绪。");

        ActorExistingState state = await ReadActorStateAsync(actorId, cancellationToken);
        var actor = new ActorProfileTarget(actorId, state.Name);
        ActorProfilePreview preview = await PreviewCoreAsync(actorId, null, stopWhenComplete: false, cancellationToken, state);
        HashSet<string> enabledAvatarSources = (await ProvidersAsync(null))
            .Where(value => value.Item2.Enabled && value.Item2.DownloadImages)
            .Select(value => value.Item1.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool sawPlaceholder = false;
        string? transientError = preview.Warnings.FirstOrDefault();
        foreach (ActorProfileCandidate avatarCandidate in preview.Candidates
            .Where(value => value.Confidence >= 0.85 && !string.IsNullOrWhiteSpace(value.Profile.AvatarUrl)
                && enabledAvatarSources.Contains(value.Source))
            .DistinctBy(value => (value.Source, value.Profile.AvatarUrl))) {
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
                warnings.AddRange(imported.Warnings);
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

        if (onActorLog is not null) await onActorLog(actor, "JavBus 关联影片未提供可成功下载的演员头像；请查看各番号的来源错误。");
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
        bool hasBirth = !reader.IsDBNull(2) && !string.IsNullOrWhiteSpace(reader.GetString(2));
        bool hasHeight = !reader.IsDBNull(3) && reader.GetInt32(3) is >= 100 and <= 250;
        bool hasCup = !reader.IsDBNull(4) && !string.IsNullOrWhiteSpace(reader.GetString(4));
        bool hasDesc = !reader.IsDBNull(5) && !string.IsNullOrWhiteSpace(reader.GetString(5));
        string? avatarPath = reader.IsDBNull(6) ? null : reader.GetString(6);
        bool hasAvatar = !string.IsNullOrWhiteSpace(avatarPath) && MediaStoragePathCompatibility.ResolveExistingPath(avatarPath, imageImporter?.ImageRoot) is not null;
        string avatarFetchStatus = reader.IsDBNull(7) ? "Unknown" : reader.GetString(7);
        bool hasMeasurements = !reader.IsDBNull(8) && !string.IsNullOrWhiteSpace(reader.GetString(8));
        bool hasBloodType = !reader.IsDBNull(9) && !string.IsNullOrWhiteSpace(reader.GetString(9));
        bool hasDebutDate = !reader.IsDBNull(10) && !string.IsNullOrWhiteSpace(reader.GetString(10));
        bool hasSourceUrl = !reader.IsDBNull(11) && !string.IsNullOrWhiteSpace(reader.GetString(11));
        string? sourcesJson = reader.IsDBNull(12) ? null : reader.GetString(12);
        bool hasExtendedChecked = !string.IsNullOrWhiteSpace(sourcesJson)
            && sourcesJson.Contains($"\"{ActorProfileService.ExtendedProfileChecked0043Marker}\"", StringComparison.Ordinal);
        return new(name, aliases, hasBirth, hasHeight, hasCup, hasDesc, hasAvatar, avatarFetchStatus,
            hasMeasurements, hasBloodType, hasDebutDate, hasSourceUrl, hasExtendedChecked);
    }

    internal Task<IReadOnlyList<ActorProfileTarget>> ReadTargetsAsync(ActorProfileCompleteCommand command, CancellationToken cancellationToken)
    {
        string search = command.AllActors ? "" : command.Search?.Trim() ?? "";
        int limit = command.AllActors ? int.MaxValue : Math.Clamp(command.Limit, 1, 50);
        return ReadMissingActorsAsync(search, limit, cancellationToken);
    }

    internal async Task<int> CountTargetsAsync(ActorProfileCompleteCommand command, CancellationToken cancellationToken)
    {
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
        connection.CreateFunction("lmm_skip_batch_actor", (string? actorName, object? gender, string? sourcesJson) =>
            ShouldSkipInBatchCompletion(actorName, gender, sourcesJson) ? 1L : 0L);
        string genderExpr = hasGenderCol ? "a.Gender" : "NULL";
        string sourcesExpr = hasSourcesCol ? "a.ProfileFieldSourcesJson" : "NULL";
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM Actors a WHERE {BuildMissingActorPredicate(hasValidationCol, hasAvatarStatusCol, hasExtended0043)} AND lmm_skip_batch_actor(a.Name, {genderExpr}, {sourcesExpr})=0";
        count.Parameters.AddWithValueSafe("$search", search);
        count.Parameters.AddWithValueSafe("$like", $"%{EscapeLike(search)}%");
        int total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));
        return command.AllActors ? total : Math.Min(total, Math.Clamp(command.Limit, 1, 50));
    }

    internal static readonly string MissingActorPredicate = BuildMissingActorPredicate(hasValidationStatus: true);

    internal static string BuildMissingActorPredicate(bool hasValidationStatus, bool hasAvatarFetchStatus = false, bool hasExtended0043 = false)
    {
        string validClause = hasValidationStatus ? " AND COALESCE(i.ValidationStatus,'Valid')<>'Invalid'" : "";
        string avatarSkipClause = hasAvatarFetchStatus
            ? "COALESCE(a.AvatarFetchStatus,'Unknown') NOT IN ('NoSource','InvalidPlaceholder') AND "
            : "";
        string extendedMissingClause = hasExtended0043
            ? $"""
                OR (COALESCE(a.ProfileFieldSourcesJson,'') NOT LIKE '%"{ActorProfileService.ExtendedProfileChecked0043Marker}"%'
                    AND (trim(COALESCE(a.Measurements,''))='' OR trim(COALESCE(a.BloodType,''))='' OR trim(COALESCE(a.DebutDate,''))='' OR trim(COALESCE(a.SourceUrl,''))=''))
               """
            : "";
        return $"""
        a.Id>0
        AND ($search='' OR a.Name LIKE $like ESCAPE '\' OR COALESCE(a.Alias,'') LIKE $like ESCAPE '\')
        AND (
             a.BirthDate IS NULL OR a.HeightCm IS NULL OR a.Cup IS NULL OR trim(COALESCE(a.Description,''))=''
             OR ({avatarSkipClause}NOT EXISTS(SELECT 1 FROM Images i WHERE i.ActorId=a.Id AND i.ImageType='ActorAvatar' AND trim(COALESCE(i.FilePath,''))<>''{validClause} AND lmm_file_exists(i.FilePath)=1))
             {extendedMissingClause}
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
        connection.CreateFunction("lmm_skip_batch_actor", (string? actorName, object? gender, string? sourcesJson) =>
            ShouldSkipInBatchCompletion(actorName, gender, sourcesJson) ? 1L : 0L);
        string genderExpr = hasGenderCol ? "a.Gender" : "NULL";
        string sourcesExpr = hasSourcesCol ? "a.ProfileFieldSourcesJson" : "NULL";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.Id,a.Name
              FROM Actors a
             WHERE {BuildMissingActorPredicate(hasValidationCol, hasAvatarStatusCol, hasExtended0043)}
               AND lmm_skip_batch_actor(a.Name, {genderExpr}, {sourcesExpr})=0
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
    internal static bool ShouldSkipInBatchCompletion(string? actorName, object? gender, string? sourcesJson) =>
        ActorNameSanitizer.IsMaleGenderValue(gender)
        || ActorNameSanitizer.IsDirtyUiActorName(actorName)
        || ActorNameSanitizer.IsAmateurPersonaName(actorName)
        || ActorProfileService.IsBatchNoMetadataCooldownActive(sourcesJson);

    private static string NormalizeActorName(string value) => Regex.Replace(value ?? "", @"[\s・･·（）()]", "").ToUpperInvariant();
}

public sealed class AmaneActorProfileProvider(IHttpClientFactory? clients = null, MetadataProviderSettingsService? settingsService = null) : IActorProfileProvider
{
    private const int ActorTaskBudgetSeconds = 35;
    private static readonly TimeSpan PendingTaskTtl = TimeSpan.FromMinutes(15);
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
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(ActorTaskBudgetSeconds));
        Stopwatch total = Stopwatch.StartNew();
        string stage = "actor search";
        IReadOnlyList<string> expandedQueries = ActorNameSanitizer.ExpandQueryNames(name, aliases);
        var names = expandedQueries.Select(Normalize).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try {
            IReadOnlyList<AmaneActorCandidate> matches = [];
            foreach (string query in expandedQueries) {
                matches = ExactMatches(await api.SearchActorsAsync(query, deadline.Token), names);
                if (matches.Count > 0) break;
            }
            if (matches.Count == 0) return [];
            AmaneActorCandidate match = matches.Count == 1
                ? matches[0]
                : await SelectBestAmaneMatchAsync(api, matches, deadline.Token);
            string key = new Uri(settings.BaseUrl).GetLeftPart(UriPartial.Authority) + "/" + match.Id;
            SemaphoreSlim gate = actorGates.GetOrAdd(key, _ => new(1, 1));
            await gate.WaitAsync(deadline.Token);
            try {
                if (recent.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
                    return [cached.Candidate with { Diagnostic = "Amane actor-scrape 最近 15 分钟缓存命中；未重复提交 Task。" }];

                // Fast path: check Amane's stored actor detail first before triggering a remote scrape task.
                ActorProfileCandidate? existingCandidate = null;
                try {
                    stage = "actor existing read";
                    JsonElement existingActor = await api.ReadActorAsync(match.Id, deadline.Token);
                    existingCandidate = TryBuildCandidate(existingActor, match, names, settings.BaseUrl,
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

                AmaneActorScrapeTask task;
                try {
                    if (pendingTasks.TryGetValue(key, out var pendingEntry)) {
                        if (DateTimeOffset.UtcNow - pendingEntry.SavedAt <= PendingTaskTtl) {
                            try {
                                task = await api.ReadActorScrapeTaskAsync(pendingEntry.TaskId, match.Id, deadline.Token);
                            } catch (HttpRequestException err) when (err.StatusCode == HttpStatusCode.NotFound) {
                                pendingTasks.TryRemove(key, out _);
                                stage = "actor task submission";
                                task = await api.SubmitActorScrapeAsync(match.Id, deadline.Token);
                                pendingTasks[key] = (task.Id, DateTimeOffset.UtcNow);
                            }
                        } else {
                            pendingTasks.TryRemove(key, out _);
                            stage = "actor task submission";
                            task = await api.SubmitActorScrapeAsync(match.Id, deadline.Token);
                            pendingTasks[key] = (task.Id, DateTimeOffset.UtcNow);
                        }
                    } else {
                        stage = "actor task submission";
                        task = await api.SubmitActorScrapeAsync(match.Id, deadline.Token);
                        pendingTasks[key] = (task.Id, DateTimeOffset.UtcNow);
                    }
                    stage = "actor task polling and detail";
                    TimeSpan remaining = TimeSpan.FromSeconds(ActorTaskBudgetSeconds) - total.Elapsed;
                    if (remaining <= TimeSpan.Zero) {
                        pendingTasks.TryRemove(key, out _);
                        throw new TimeoutException($"等待 Amane 演员任务超时；TaskId={task.Id}；status={task.Status}；已清理超时任务引用。");
                    }
                    (task, JsonElement? actorResult, long elapsed) = await api.WaitForActorScrapeAsync(task,
                        remaining, TimeSpan.FromMilliseconds(500), deadline.Token);
                    if (task.Status != "done" || actorResult is not JsonElement actor) {
                        pendingTasks.TryRemove(key, out _);
                        if (existingCandidate is not null && HasAnyUsefulProfile(existingCandidate.Profile))
                            return [existingCandidate with { Diagnostic = $"Amane 异步同步未完成（status={task.Status}），已回退复用已有演员资料/头像。" }];
                        throw new InvalidOperationException($"Amane 演员任务失败：TaskId={task.Id}；status={task.Status}；{SummarizeActorOutcomes(task.Result)}。");
                    }
                    pendingTasks.TryRemove(key, out _);
                    string returnedName = Text(actor, "name") ?? "";
                    IReadOnlyList<string> returnedAliases = Strings(actor, "aliases");
                    if (!names.Contains(Normalize(returnedName)) && !returnedAliases.Any(value => names.Contains(Normalize(value))))
                        throw new InvalidOperationException($"Amane 演员详情身份校验失败：TaskId={task.Id}；返回名称与本地演员姓名/别名不一致。");
                    ActorProfileData profile = BuildProfile(actor, match.Aliases, settings.BaseUrl);
                    string[] sourceDetails = actor.TryGetProperty("field_sources", out JsonElement sourceFields) && sourceFields.ValueKind == JsonValueKind.Object
                        ? sourceFields.EnumerateObject().Select(item => item.Name + "=" + (item.Value.GetString() ?? "unknown")).Take(12).ToArray() : [];
                    string fields = SummarizeFields(profile);
                    string diagnostic = $"TaskId={task.Id}; status={task.Status}; elapsed={elapsed}ms; fields={fields}; field_sources={string.Join(',', sourceDetails)}; outcomes={SummarizeActorOutcomes(task.Result)}";
                    ActorProfileCandidate candidate = new(Name, match.Name, SourceUrl(actor), 0.97, profile, diagnostic);
                    recent[key] = (candidate, DateTimeOffset.UtcNow.AddMinutes(15));
                    PruneCachesIfNeeded();
                    return [candidate];
                } catch (Exception scrapeError) when (scrapeError is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    if (scrapeError is HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                        || scrapeError is InvalidOperationException
                        || scrapeError is TimeoutException
                        || scrapeError is OperationCanceledException) {
                        pendingTasks.TryRemove(key, out _);
                    }
                    if (existingCandidate is not null && HasAnyUsefulProfile(existingCandidate.Profile))
                        return [existingCandidate with { Diagnostic = $"Amane 异步同步失败/超时，已回退复用已有演员资料/头像：{scrapeError.Message}" }];
                    throw;
                }
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            throw new TimeoutException($"Amane 演员来源超时：阶段={stage}；总耗时={total.ElapsedMilliseconds}ms；若已取得远端 Task ID，将保留并在下次尝试续查。");
        }
    }
    private HttpClient CreateClient(WebMetadataSettingsDto settings, ProviderNetworkSettingsDto network)
    {
        if (clients is not null && network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            return clients.CreateClient("Amane");
        return ProviderHttpClients.Create(Math.Clamp(settings.TimeoutSeconds, 10, 35), ProviderHttpClients.ForEndpoint(settings.BaseUrl, network));
    }
    private ActorProfileCandidate? TryBuildCandidate(JsonElement actor, AmaneActorCandidate match, IReadOnlySet<string> names, string baseUrl, string diagnostic)
    {
        string returnedName = Text(actor, "name") ?? "";
        IReadOnlyList<string> returnedAliases = Strings(actor, "aliases");
        if (!names.Contains(Normalize(returnedName)) && !returnedAliases.Any(value => names.Contains(Normalize(value))))
            return null;
        ActorProfileData profile = BuildProfile(actor, match.Aliases, baseUrl);
        return new(Name, match.Name, SourceUrl(actor), 0.97, profile, $"{diagnostic} fields={SummarizeFields(profile)}");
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
    private static IReadOnlyList<AmaneActorCandidate> ExactMatches(IReadOnlyList<AmaneActorCandidate> candidates, IReadOnlySet<string> names) =>
        candidates.Where(item => names.Contains(Normalize(item.Name)) || item.Aliases.Any(alias => names.Contains(Normalize(alias))))
            .DistinctBy(item => item.Id).ToArray();

    private static async Task<AmaneActorCandidate> SelectBestAmaneMatchAsync(
        AmaneApiClient api,
        IReadOnlyList<AmaneActorCandidate> matches,
        CancellationToken token)
    {
        // Only auto-disambiguate when every strict match shares the exact same normalized
        // primary name (duplicate actor rows inside Amane's own DB, e.g. "水川スミレ" vs "水川 スミレ").
        // If two distinct people collide via aliases (e.g. "架空花子" vs "花子"), refuse safely.
        string[] distinctNames = matches
            .Select(item => Normalize(item.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctNames.Length != 1)
            throw new InvalidOperationException($"Amane 演员搜索存在 {matches.Count} 个严格匹配结果，无法确认唯一身份；未提交任务。");

        AmaneActorCandidate best = matches[0];
        int bestScore = int.MinValue;
        foreach (AmaneActorCandidate candidate in matches.Take(3))
        {
            int score = Math.Min(candidate.Aliases.Count, 5);
            try {
                JsonElement detail = await api.ReadActorAsync(candidate.Id, token);
                if (!string.IsNullOrWhiteSpace(Text(detail, "image_url")) || Strings(detail, "image_urls").Count > 0) score += 20;
                if (!string.IsNullOrWhiteSpace(Text(detail, "birthday"))) score += 10;
                if (Int(detail, "height") is >= 100 and <= 250) score += 8;
                if (!string.IsNullOrWhiteSpace(Text(detail, "cup"))) score += 8;
                if (Int(detail, "bust") is > 0 && Int(detail, "waist") is > 0 && Int(detail, "hip") is > 0) score += 10;
                if (GenderCode(Text(detail, "gender")) == 2) score += 6;
            } catch {
                // Fall back to alias count / id ordering when detail read is unavailable
            }
            if (score > bestScore || (score == bestScore && candidate.Id < best.Id))
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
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
        IReadOnlyList<string> expandedQueries = ActorNameSanitizer.ExpandQueryNames(name, aliases);
        var names = expandedQueries.Select(Normalize).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
                if (!names.Contains(Normalize(itemName)) && !itemAliases.Any(a => names.Contains(Normalize(a)))) continue;
                rawMatches.Add((provider, id, itemName, Text(item, "homepage"), Strings(item, "images")));
            }
            if (rawMatches.Count > 0) break;
        }
        if (rawMatches.Count == 0) return [];

        var distinctMatches = rawMatches
            .DistinctBy(m => $"{m.Provider}\0{m.Id}", StringComparer.OrdinalIgnoreCase)
            .ToArray();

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

        // If a dedicated avatar provider (like Gfriends) returned an avatar, enrich
        // the leading text-profile candidate so single-candidate auto-apply gets both
        // rich bio/measurements/aliases and the best avatar without losing either.
        var avatarDonor = fetched
            .OrderBy(item => RankOf(AvatarProviderPreference, item.Provider))
            .Select(item => item.Candidate.Profile)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.AvatarUrl));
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
        var normalized = command.AllActors
            ? new ActorProfileCompleteCommand("", 24, true)
            : new ActorProfileCompleteCommand(command.Search?.Trim(), Math.Clamp(command.Limit, 1, 50));
        int total = await profiles.CountTargetsAsync(normalized, cancellationToken);
        string payload = JsonSerializer.Serialize(normalized);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteCommand existing = connection.CreateCommand();
        existing.CommandText = "SELECT Id,Status,TotalItems FROM Tasks WHERE TaskType='ActorProfileComplete' AND Status NOT IN ('Completed','CompletedWithErrors','Failed','Cancelled') ORDER BY Id DESC LIMIT 1";
        await using (SqliteDataReader reader = await existing.ExecuteReaderAsync(cancellationToken)) {
            if (await reader.ReadAsync(cancellationToken))
                return new(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), "演员信息补全任务已在任务中心。");
        }
        await using SqliteCommand create = connection.CreateCommand();
        create.CommandText = """
            INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt)
            VALUES('ActorProfileComplete','Pending','Pending',0,$total,0,$payload,$at,$at);
            SELECT last_insert_rowid();
            """;
        create.Parameters.AddWithValueSafe("$total", total);
        create.Parameters.AddWithValueSafe("$payload", payload);
        create.Parameters.AddWithValueSafe("$at", Now());
        long id = Convert.ToInt64(await create.ExecuteScalarAsync(cancellationToken));
        await logs.WriteAsync(id, "Info", normalized.AllActors
            ? $"演员信息补全任务已创建，将检查全部 {total} 个资料不完整的演员。"
            : $"演员信息补全任务已创建，本批将检查 {total} 个演员。", cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        return new(id, "Pending", total, "演员信息补全任务已进入任务中心。");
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
                bool isWarning = message.Contains("失败") || message.Contains("验证") || message.Contains("未找到") || message.Contains("超时") || message.Contains("HTTP ");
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
        string summary = $"已检查 {result.Checked} 个演员，更新资料 {result.UpdatedProfiles} 个，补头像 {result.DownloadedAvatars} 张，跳过 {result.Skipped} 个。";
        string status = result.Skipped > 0 ? "CompletedWithErrors" : "Completed";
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
        var names = new[] { name }.Concat(aliases).Select(NormalizeName).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var searchTerms = new[] { name }.Concat(aliases)
            .Select(term => term?.Trim() ?? "")
            .Where(term => term.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();
        var candidates = new List<ActorProfileCandidate>();
        foreach (string term in searchTerms) {
            Uri search = new(new Uri(settings.BaseUrl), $"search_result.php?search_word={Uri.EscapeDataString(term)}");
            string html = await GetTextAsync(client, search, settings, cancellationToken);
            foreach ((string url, string candidateName) in MinnanoParser.Results(html, search)) {
                if (!names.Contains(NormalizeName(candidateName))) continue;
                string detail = await GetTextAsync(client, new Uri(url), settings, cancellationToken);
                ActorProfileData profile = MinnanoParser.Profile(detail) with { SourceUrl = ActorProfileService.NormalizeSourceUrl(url) };
                candidates.Add(new(Name, candidateName, url, NormalizeName(candidateName) == NormalizeName(name) ? 0.98 : 0.9, profile));
                if (candidates.Count >= 3) break;
            }
            if (candidates.Count > 0) break;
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
    internal static async Task<string> GetTextAsync(HttpClient client, Uri uri, WebMetadataSettingsDto settings, CancellationToken token)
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
                if (DirectScrapeBlockDetector.Detect(response.StatusCode, response.RequestMessage?.RequestUri, text) is { } blocked)
                    throw DirectScrapeBlockExceptionHelper.Create(blocked.Kind, blocked.Message);
                if (ProviderParsing.LooksBlocked(text)) throw new InvalidOperationException("来源返回了验证或登录页面。");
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
            string json = await MinnanoActorProfileProvider.GetTextAsync(client, uri, settings, cancellationToken);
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
    public static IReadOnlyList<ActorProfileCandidate> Parse(string json, string name, IReadOnlyList<string> aliases)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("query", out JsonElement query) || !query.TryGetProperty("pages", out JsonElement pages) || pages.ValueKind != JsonValueKind.Array) return [];
        var names = ActorNameSanitizer.ExpandQueryNames(name, aliases).Select(Normalize).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<ActorProfileCandidate>();
        foreach (JsonElement page in pages.EnumerateArray()) {
            string title = page.TryGetProperty("title", out JsonElement titleValue) ? titleValue.GetString() ?? "" : "";
            string extract = page.TryGetProperty("extract", out JsonElement extractValue) ? extractValue.GetString() ?? "" : "";
            if (IsDisambiguation(extract)) continue;

            string wikitext = ReadSection0Wikitext(page);
            Dictionary<string, string> infobox = ParseInfobox(wikitext);
            string baseTitle = StripDisambiguationSuffix(title);
            string[] parsedAliases = ExtractAliases(infobox, title, baseTitle);

            bool titleMatched = names.Contains(Normalize(title)) || names.Contains(Normalize(baseTitle));
            bool aliasMatched = parsedAliases.Any(alias => names.Contains(Normalize(alias)));
            if (!titleMatched && !aliasMatched) continue;

            string url = page.TryGetProperty("fullurl", out JsonElement urlValue) ? urlValue.GetString() ?? "" : "";

            string? birth = ParseWikiDate(GetField(infobox, "生年月日", "誕生日"))
                ?? ParseWikiDate(extract);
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
            double confidence = titleMatched ? 0.96 : 0.92;
            results.Add(new("Wikipedia JP", baseTitle.Length > 0 ? baseTitle : title, url, confidence, new(
                birth, height, cup, birthplace, activityPeriod, description, distinctAliases,
                Measurements: measurements, BloodType: bloodType, DebutDate: debutDate,
                SourceUrl: ActorProfileService.NormalizeSourceUrl(url))));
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

    private static string[] ExtractAliases(Dictionary<string, string> infobox, string title, string baseTitle)
    {
        var list = new List<string>();
        foreach (string key in new[] { "別名", "旧芸名", "別名義", "愛称" }) {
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
                if (Normalize(cleaned) == Normalize(title) || Normalize(cleaned) == Normalize(baseTitle)) continue;
                list.Add(cleaned);
            }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
    }

    private static string? CleanWikiValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = Regex.Replace(raw, @"<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^>]*/>|<!--[\s\S]*?-->", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*/?>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        // Unwrap [[Target|Label]] -> Label and [[Target]] -> Target
        s = Regex.Replace(s, @"\[\[[^|\]]+\|([^\]]+)\]\]", "$1");
        s = Regex.Replace(s, @"\[\[([^\]]+)\]\]", "$1");
        // Unwrap common Japanese location/flag templates like {{JPN}} or {{仮リンク|表示|...}}
        s = Regex.Replace(s, @"\{\{\s*仮リンク\|([^|\}]+)[^}]*\}\}", "$1");
        s = Regex.Replace(s, @"\{\{\s*(?:JPN|Flagicon[^}]*|efn[^}]*|要出典[^}]*)\s*\}\}", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\{\{[^}]*\}\}", "");
        s = s.Replace("'''", "").Replace("''", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s;
    }

    private static string StripDisambiguationSuffix(string title) =>
        Regex.Replace(title ?? "", @"\s*[\(（]\s*(?:AV女優|女優|タレント|モデル|グラビアアイドル)\s*[\)）]\s*$", "").Trim();

    private static string Normalize(string value) => Regex.Replace(value ?? "", @"[\s・･·（）()]", "").ToUpperInvariant();
    private static bool IsDisambiguation(string value) => value.Contains("曖昧さ回避", StringComparison.Ordinal) || value.Contains("同名", StringComparison.Ordinal) && value.Length < 150;
}
