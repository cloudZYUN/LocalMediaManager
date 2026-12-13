namespace LocalMediaManager.Bridge;

public sealed partial class MetadataSyncExecutor
{
    private async Task<(IReadOnlyList<SavedImage> Images, IReadOnlyList<ImageDownloadFailure> Failures,
        IReadOnlySet<string> RecoveredTypes)> TryAlternateImagesAsync(long taskId, SyncMovie movie, MetadataProviderContext settings,
        IReadOnlyList<ImageDownloadFailure> originalFailures, CancellationToken token,
        IReadOnlyList<MetadataImage>? preloadedFallbacks = null)
    {
        var saved = new List<SavedImage>();
        var failures = new List<ImageDownloadFailure>();
        var recovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var attemptedUrls = originalFailures
            .Select(failure => MediaStoragePathResolver.NormalizeResourceType(failure.Type) + "\0" + failure.Url)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var neededTypes = originalFailures
            .Select(failure => MediaStoragePathResolver.NormalizeResourceType(failure.Type))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // First try alternate image URLs already returned during multi-provider merge (0 extra provider scrapes).
        if (preloadedFallbacks is { Count: > 0 }) {
            foreach (MetadataImage candidate in preloadedFallbacks) {
                token.ThrowIfCancellationRequested();
                string type = MediaStoragePathResolver.NormalizeResourceType(candidate.Type);
                if (!neededTypes.Contains(type) || recovered.Contains(type) || string.IsNullOrWhiteSpace(candidate.Url)) continue;
                if (!attemptedUrls.Add(type + "\0" + candidate.Url)) continue;
                string source = candidate.Provider?.Split('/')[0] ?? "MetaTube";
                if (!settings.DownloadImages(source)) continue;
                ImageDownloadOptions? options = ImageOptionsForSource(settings, source);
                try {
                    ImageDownloadBatchResult result = await images.DownloadBatchAsync(pathResolver,
                        new(movie.Id, movie.Code, movie.Title), [candidate with { Type = type }], settings.TimeoutSeconds(source), false, token, options,
                        network: settings.NetworkSettings);
                    saved.AddRange(result.Images);
                    failures.AddRange(result.Failures);
                    if (result.Images.Any(image => image.Type.Equals(type, StringComparison.OrdinalIgnoreCase)))
                        recovered.Add(type);
                } catch (Exception error) when (error is not OperationCanceledException) {
                    failures.Add(new(type, candidate.Provider ?? source, candidate.Url, false, error));
                }
            }
        }

        ImageDownloadFailure[] remainingFailures = originalFailures
            .Where(failure => {
                string type = MediaStoragePathResolver.NormalizeResourceType(failure.Type);
                // Preview is now part of the completable sync fields, so a missing
                // or failed preview may use the same cross-provider image fallback.
                return (type is "Poster" or "Fanart" or "Preview") && !recovered.Contains(type);
            })
            .ToArray();
        if (remainingFailures.Length == 0 || provider is not IImageFallbackProvider fallback || !string.IsNullOrWhiteSpace(settings.PreferredSource))
            return (saved, failures, recovered);

        IReadOnlyList<MetadataImage> candidates;
        try {
            using (await gates.Provider.EnterAsync(token))
                candidates = await fallback.FindAlternateImagesAsync(movie.Code, settings, remainingFailures, token);
        } catch (Exception error) when (error is not OperationCanceledException) {
            await logs.EnqueueDetachedAsync(taskId, "Warning", $"图片备用来源查询失败：{error.GetType().Name}；元数据合并继续。", token);
            return (saved, failures, recovered);
        }
        foreach (MetadataImage candidate in candidates) {
            token.ThrowIfCancellationRequested();
            string type = MediaStoragePathResolver.NormalizeResourceType(candidate.Type);
            if (recovered.Contains(type) || !attemptedUrls.Add(type + "\0" + candidate.Url)) continue;
            string source = candidate.Provider?.Split('/')[0] ?? "MetaTube";
            if (!settings.DownloadImages(source)) continue;
            ImageDownloadOptions? options = ImageOptionsForSource(settings, source);
            try {
                ImageDownloadBatchResult result = await images.DownloadBatchAsync(pathResolver,
                    new(movie.Id, movie.Code, movie.Title), [candidate], settings.TimeoutSeconds(source), false, token, options,
                    network: settings.NetworkSettings);
                saved.AddRange(result.Images);
                failures.AddRange(result.Failures);
                if (result.Images.Any(image => image.Type.Equals(type, StringComparison.OrdinalIgnoreCase)))
                    recovered.Add(type);
            } catch (Exception error) when (error is not OperationCanceledException) {
                failures.Add(new(type, candidate.Provider ?? source, candidate.Url, false, error));
            }
        }
        return (saved, failures, recovered);
    }

    private static string ImageFailureSummary(IReadOnlyList<ImageDownloadFailure> failures)
    {
        var groups = new List<string>();
        foreach (IGrouping<string, ImageDownloadFailure> group in failures.GroupBy(
                     failure => MediaStoragePathResolver.NormalizeResourceType(failure.Type), StringComparer.OrdinalIgnoreCase)) {
            var sources = new List<string>();
            foreach (ImageDownloadFailure failure in group) {
                string host = string.IsNullOrWhiteSpace(failure.Url) ? "未提供地址"
                    : Uri.TryCreate(failure.Url, UriKind.Absolute, out Uri? uri) ? uri.Host : "无效地址";
                string reason = string.IsNullOrWhiteSpace(failure.Url) ? "无图片地址"
                    : failure.Error is HttpRequestException http && http.StatusCode is { } status
                    ? $"HTTP {(int)status}"
                    : failure.Error is HttpRequestException network && network.HttpRequestError != HttpRequestError.Unknown
                        ? network.HttpRequestError.ToString()
                        : failure.Error.GetType().Name;
                sources.Add($"{failure.Provider}/{host} {reason}");
            }
            groups.Add($"{group.Key} {group.Count()} 项（{string.Join("、", sources.Distinct().Take(4))}）");
        }
        return string.Join("; ", groups);
    }
}
