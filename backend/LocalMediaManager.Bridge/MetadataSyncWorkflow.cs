using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MetadataSyncLaunchResult(long TaskId, string Status, string Message, bool Created = false);
public sealed record MetadataCandidateDto(string Source, string Provider, string ExternalId, string Code,
    string? Title, string? ReleaseDate, string? CoverUrl, bool ExactCodeMatch, string? CoverPreviewToken = null);
public sealed record MetadataCandidateSearchResult(long MovieId, string QueryCode,
    IReadOnlyList<MetadataCandidateDto> Candidates, IReadOnlyList<string> Warnings,
    string? OriginalFileName = null, IReadOnlyList<SuggestedCodeDto>? SuggestedCodes = null,
    bool AmaneEnabled = false);
public sealed record ApplyMetadataCandidateCommand(string Source, string Provider, string ExternalId,
    string? Code = null, bool Overwrite = true);
public sealed record BatchTaskMutationResult(int Count, string Message);
public sealed record SyncBatchItemIssue(long MovieId, string Reason);
public sealed record SyncBatchLaunchResult(int Count, int Reused, int Skipped, int Failed,
    IReadOnlyList<long> TaskIds, IReadOnlyList<SyncBatchItemIssue> Issues, string Message);
public sealed record SyncBatchProgress(int Total, int Active, int Succeeded, int Failed);
public sealed record SyncBatchProgressCommand(IReadOnlyList<long> TaskIds);
public sealed record SyncLibraryCommand(long? LibraryId = null);
public sealed record FilteredMovieSyncCommand(
    string Query = "", long? ActorId = null, long? TagId = null, long? DirectorId = null, long? MovieTagId = null,
    long? CustomTagId = null, long? GenreId = null, long? SeriesId = null, long? StudioId = null, bool? Favorite = null,
    bool? Watched = null, double? RatingMin = null, string? RatingFilter = null, string? Metadata = null,
    string? FileStatus = null, string? MetadataStatus = null, long? LibraryId = null, string? Sort = null,
    IReadOnlyList<string>? TargetFields = null, string? ImageStatus = null, int? RecentDays = null, int? PlayedWithinDays = null,
    bool CollapseFolders = false, bool AllowCloud = false, string? CloudMode = null);
public sealed record FilteredMovieSyncPreview(long Count);
public sealed record FilteredMovieSyncResult(long Count, string Message, long Reused = 0, long Skipped = 0,
    long Failed = 0, IReadOnlyList<long>? TaskIds = null, IReadOnlyList<SyncBatchItemIssue>? Issues = null);
public sealed record SyncMovie(long Id, string Code, string? Title, string? Description, string? ReleaseDate,
    int DurationSeconds, string? PrimaryFile, string? NfoPath, string? BaseUpdatedAt = null);
public sealed record SavedImage(string Type, string Path, string SourceUrl, long Size, bool Created,
    int Width = 0, int Height = 0, string? ContentType = null, string? FileHash = null,
    string Ownership = "Provider", bool IsDerived = false, string? SourceProvider = null);
public sealed record ImageDownloadFailure(
    string Type,
    string Provider,
    string Url,
    bool RefererApplied,
    Exception Error,
    int RetryCount = 0,
    string? DeclaredContentType = null,
    long? ContentLength = null,
    int? StatusCode = null,
    string? DiagnosticReason = null);
public sealed record ImageDownloadBatchResult(IReadOnlyList<SavedImage> Images, IReadOnlyList<ImageDownloadFailure> Failures);
public sealed record PreparedFiles(IReadOnlyList<SavedImage> Images, string? NfoPath, IReadOnlyList<string> CreatedPaths);

internal static class CoverFallbackPolicy
{
    public static bool ShouldQueue(bool scanImport, bool syncTerminal, bool hasFormalPoster) =>
        scanImport && syncTerminal && !hasFormalPoster;
}
public sealed record ImageDownloadOptions(string? Cookie = null, string? Referer = null, string? RestrictedHost = null,
    string? UniqueSuffix = null, string? BearerToken = null, string? CookieRestrictedHost = null,
    bool UseKnownSourceReferer = false, string? AmaneCacheBaseUrl = null,
    IReadOnlyList<string>? KnownMirrorHosts = null);

internal sealed record TaskLogEntry(long Sequence, long TaskId, string Level, string Message, long SubmittedTicks);

internal interface ITaskLogSink
{
    Task WriteAsync(TaskLogEntry entry, CancellationToken token);
}

public sealed class TaskLogService : IAsyncDisposable
{
    private readonly string databasePath;
    private readonly ITaskLogSink? harnessSink;
    private readonly TaskLogBatchWriter? batchWriter;
    private long sequence;

    public TaskLogService(string databasePath)
    {
        this.databasePath = databasePath;
        batchWriter = new TaskLogBatchWriter(databasePath);
    }

    internal TaskLogService(string databasePath, ITaskLogSink sink)
    {
        this.databasePath = databasePath;
        harnessSink = sink;
    }

    internal TaskLogService(string databasePath, TaskLogBatchWriter writer)
    {
        this.databasePath = databasePath;
        batchWriter = writer;
    }

    internal static TaskLogService CreateForHarness(string databasePath, ITaskLogSink sink) => new(databasePath, sink);
    public Task ShutdownAsync(CancellationToken token = default) => batchWriter?.ShutdownAsync(token) ?? Task.CompletedTask;
    public ValueTask DisposeAsync() => batchWriter is null ? ValueTask.CompletedTask : batchWriter.DisposeAsync();

    public async Task WriteAsync(long taskId, string level, string message, CancellationToken cancellationToken = default)
    {
        if (harnessSink is not null)
        {
            TaskLogEntry entry = new(Interlocked.Increment(ref sequence), taskId, level, message, Stopwatch.GetTimestamp());
            await harnessSink.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
            return;
        }
        await batchWriter!.WriteAsync(Interlocked.Increment(ref sequence), taskId, level, message, cancellationToken).ConfigureAwait(false);
    }

    internal async Task EnqueueDetachedAsync(long taskId, string level, string message, CancellationToken cancellationToken = default)
    {
        if (harnessSink is not null)
        {
            TaskLogEntry entry = new(Interlocked.Increment(ref sequence), taskId, level, message, Stopwatch.GetTimestamp());
            await harnessSink.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
            return;
        }
        await batchWriter!.EnqueueAsync(Interlocked.Increment(ref sequence), taskId, level, message, cancellationToken).ConfigureAwait(false);
    }
    private async Task<SqliteConnection> OpenAsync(CancellationToken token) {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadWrite, token);
        return connection;
    }
}

public sealed class ImageDownloadService(IHttpClientFactory? clients = null, MetadataResourceGates? gates = null,
    AdaptiveMetadataConcurrency? adaptiveConcurrency = null)
{
    private const long MaximumDownloadBytes = 64L * 1024 * 1024;
    private const int MaximumTransientRetries = 2;
    private const int MaximumImageRequestSeconds = 15;

    public async Task<IReadOnlyList<SavedImage>> DownloadAsync(MediaStoragePathResolver pathResolver, MediaStorageMovie movie,
        IReadOnlyList<MetadataImage> images, int timeoutSeconds, bool overwriteExisting, CancellationToken cancellationToken,
        ImageDownloadOptions? options = null, ProviderNetworkSettingsDto? network = null)
    {
        using IDisposable slot = await EnterImageLaneAsync(cancellationToken);
        ImageDownloadBatchResult result = await DownloadCoreAsync(pathResolver, movie, images, timeoutSeconds,
            overwriteExisting, cancellationToken, options, continueOnError: false, optionsForImage: null, network);
        ReportImageLane(result);
        return result.Images;
    }

    public Task<ImageDownloadBatchResult> DownloadBatchAsync(MediaStoragePathResolver pathResolver, MediaStorageMovie movie,
        IReadOnlyList<MetadataImage> images, int timeoutSeconds, bool overwriteExisting, CancellationToken cancellationToken,
        ImageDownloadOptions? options = null, Func<MetadataImage, ImageDownloadOptions?>? optionsForImage = null,
        ProviderNetworkSettingsDto? network = null, Func<int, int, Task>? progress = null) =>
        DownloadBatchCoreAsync(pathResolver, movie, images, timeoutSeconds, overwriteExisting, cancellationToken, options,
            continueOnError: true, optionsForImage: optionsForImage, network, progress);

    private async Task<ImageDownloadBatchResult> DownloadBatchCoreAsync(MediaStoragePathResolver pathResolver, MediaStorageMovie movie,
        IReadOnlyList<MetadataImage> images, int timeoutSeconds, bool overwriteExisting, CancellationToken cancellationToken,
        ImageDownloadOptions? options, bool continueOnError, Func<MetadataImage, ImageDownloadOptions?>? optionsForImage,
        ProviderNetworkSettingsDto? network, Func<int, int, Task>? progress = null)
    {
        using IDisposable slot = await EnterImageLaneAsync(cancellationToken);
        ImageDownloadBatchResult result = await DownloadCoreAsync(pathResolver, movie, images, timeoutSeconds, overwriteExisting, cancellationToken,
            options, continueOnError, optionsForImage, network, progress);
        ReportImageLane(result);
        return result;
    }

    private ValueTask<IDisposable> EnterImageLaneAsync(CancellationToken token) => adaptiveConcurrency is not null
        ? adaptiveConcurrency.EnterAsync(MetadataConcurrencyLane.ImageDownload, token)
        : (gates?.ImageDownload ?? new ResourceGate(1)).EnterAsync(token);

    private void ReportImageLane(ImageDownloadBatchResult result)
    {
        if (adaptiveConcurrency is null) return;
        if (result.Failures.Count == 0)
        {
            adaptiveConcurrency.ReportSuccess(MetadataConcurrencyLane.ImageDownload);
            return;
        }
        int transportPressureCount = result.Failures.Count(failure => failure.Error switch {
            TimeoutException => true,
            TaskCanceledException => true,
            HttpRequestException http => http.StatusCode is null or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError,
            _ => false,
        });
        bool majorityFailed = result.Failures.Count >= 2 && result.Failures.Count > result.Images.Count;
        // An isolated single preview still timeout/5xx out of 20 images should not trigger global backoff.
        if (majorityFailed || transportPressureCount >= 3)
            adaptiveConcurrency.ReportFailure(MetadataConcurrencyLane.ImageDownload, pressure: true);
        else
            adaptiveConcurrency.ReportFailure(MetadataConcurrencyLane.ImageDownload, pressure: false);
    }

    private async Task<ImageDownloadBatchResult> DownloadCoreAsync(MediaStoragePathResolver pathResolver, MediaStorageMovie movie,
        IReadOnlyList<MetadataImage> images, int timeoutSeconds, bool overwriteExisting, CancellationToken cancellationToken,
        ImageDownloadOptions? options, bool continueOnError, Func<MetadataImage, ImageDownloadOptions?>? optionsForImage,
        ProviderNetworkSettingsDto? network, Func<int, int, Task>? progress = null)
    {
        var saved = new System.Collections.Concurrent.ConcurrentBag<SavedImage>();
        var failures = new System.Collections.Concurrent.ConcurrentBag<ImageDownloadFailure>();
        if (images.Count == 0) return new(saved.ToList(), failures.ToList());
        using HttpClient client = await ExternalImageHttpClient.CreateForDownloadAsync(clients, pathResolver.DatabasePath, network, cancellationToken);
        // Provider metadata timeouts can be several minutes. They must not be
        // reused for individual images: one stalled image should be recorded as
        // a partial image failure and never hold the whole sync task hostage.
        int imageTimeoutSeconds = Math.Clamp(timeoutSeconds, 5, MaximumImageRequestSeconds);
        client.Timeout = TimeSpan.FromSeconds(imageTimeoutSeconds);
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DirectScrapeBrowserProfiles.DefaultUserAgent);
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.ParseAdd("image/webp,image/jpeg,image/png,image/gif,*/*;q=0.8");
        var entries = new List<(MetadataImage Image, int? Index)>(images.Count);
        int previewIndex = 0;
        foreach (MetadataImage entryImage in images) {
            string entryType = MediaStoragePathResolver.NormalizeResourceType(entryImage.Type);
            int? entryIndex = null;
            if (entryType == "Preview") entryIndex = ++previewIndex;
            entries.Add((entryImage, entryIndex));
        }
        int imageParallelism = ImagePipelineValidationDiagnostics.IsEnabled ? 1 : Math.Min(6, Math.Max(1, images.Count));
        int completed = 0;
        const int previewHostTimeoutLimit = 3;
        var hostTimeouts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        MediaStorageSettingsDto storageSettings = await pathResolver.GetSettingsAsync(cancellationToken);
        MovieStorageContext movieStorageCtx = movie.Id > 0
            ? await pathResolver.ResolveMovieContextAsync(movie.Id, cancellationToken, movieOverride: movie)
            : new MovieStorageContext(movie, "centralized", null, null, null, null, null);
        HashSet<string> protectedTypes = await MovieManualEditLocks.ReadProtectedMovieImageTypesAsync(pathResolver.DatabasePath, movie.Id, cancellationToken);
        string temporaryRoot = Path.Combine(storageSettings.RootPath, ".lmm-temp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        try {
            await Parallel.ForEachAsync(entries, new ParallelOptions { MaxDegreeOfParallelism = imageParallelism, CancellationToken = cancellationToken }, async (entry, itemToken) => {
                MetadataImage image = entry.Image;
                int? index = entry.Index;
                cancellationToken.ThrowIfCancellationRequested();
                string normalizedType = MediaStoragePathResolver.NormalizeResourceType(image.Type);
                if (protectedTypes.Contains(normalizedType))
                    return;
                ImageDownloadOptions? imageOptions = optionsForImage?.Invoke(image) ?? options;
                int retryCount = 0;
                int? lastHttpStatus = null;
                string? lastDeclaredType = null;
                long? lastContentLength = null;
                string? lastDiagnosticReason = null;
                Uri? parsedImageUri = Uri.TryCreate(image.Url, UriKind.Absolute, out Uri? initialUri) ? initialUri : null;
                Uri? initialReferer = RefererFor(parsedImageUri, imageOptions);
                bool usedCrossSiteReferer = initialReferer is not null
                    && parsedImageUri is not null
                    && !BaseHost(initialReferer.Host).Equals(BaseHost(parsedImageUri.Host), StringComparison.OrdinalIgnoreCase);
                if (continueOnError
                    && normalizedType == "Preview"
                    && parsedImageUri is not null
                    && hostTimeouts.TryGetValue(parsedImageUri.Host, out int hostTimeoutCount)
                    && hostTimeoutCount >= previewHostTimeoutLimit) {
                    failures.Add(new(normalizedType, image.Provider ?? "Unknown", image.Url, false,
                        new TimeoutException($"同源图床 {parsedImageUri.Host} 连续超时已达 {previewHostTimeoutLimit} 次，跳过剩余剧照下载。"),
                        0, null, null, null, "HostTimeoutCircuitOpen"));
                    int skippedFinished = Interlocked.Increment(ref completed);
                    if (progress is not null) {
                        try { await progress(skippedFinished, images.Count); }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch { }
                    }
                    return;
                }
                try {
                    MediaStorageResourcePath targetPath = pathResolver.ResolveForMovie(storageSettings, movieStorageCtx, normalizedType, ".jpg", index, imageOptions?.UniqueSuffix);
                    string targetDirectory = Path.GetDirectoryName(targetPath.FullPath)!;
                    string baseName = Path.GetFileNameWithoutExtension(targetPath.FullPath);
                    string? existing = FindExisting(targetDirectory, baseName);
                    using var imageDeletePermit = await MediaMutationGuard.EnterAsync(pathResolver.DatabasePath, movie.Id, [targetPath.FullPath, existing], cancellationToken);
                    if (existing is not null && !overwriteExisting) {
                        ImageValidationResult current = await ValidateAsync(existing, null, cancellationToken);
                        if (current.Valid) {
                            saved.Add(new(normalizedType, existing, SourceUrlForStorage(image.Url), current.FileSize, false, current.Width,
                                current.Height, current.ContentType, current.Sha256, "Legacy", false, image.Provider));
                            return;
                        }
                        // Locked/User-owned types were skipped before this point.
                        // An unlocked corrupt file is not a hard failure: fall
                        // through to re-download and self-heal it in place.
                    }

                    for (int refererAttempt = 0; refererAttempt < 2; refererAttempt++) {
                        ImageDownloadOptions? attemptOptions = refererAttempt == 0 ? imageOptions : new ImageDownloadOptions();
                        string temporary = Path.Combine(temporaryRoot, Guid.NewGuid().ToString("N") + ".part");
                        try {
                            using var imageDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            imageDeadline.CancelAfter(TimeSpan.FromSeconds(imageTimeoutSeconds));
                            CancellationToken imageToken = imageDeadline.Token;
                            using IDisposable requestLifetime = ImagePipelineValidationDiagnostics.TrackRequest();
                            (HttpResponseMessage response, string requestUrl) = await SendImageWithAmaneCacheFallbackAsync(
                                client, image, attemptOptions, imageToken, () => retryCount++, () => retryCount);
                            requestUrl = ImagePipelineValidationDiagnostics.RequestUrl(requestUrl);
                            using (response) {
                                using IDisposable responseLifetime = ImagePipelineValidationDiagnostics.TrackResponse();
                                lastHttpStatus = (int)response.StatusCode;
                                lastDeclaredType = response.Content.Headers.ContentType?.MediaType;
                                lastContentLength = response.Content.Headers.ContentLength;
                                response.EnsureSuccessStatusCode();
                                string? declaredType = lastDeclaredType;
                                if (lastContentLength is > MaximumDownloadBytes)
                                    throw new InvalidDataException("远程图片超过 64 MB 安全限制。");
                                ImagePipelineValidationDiagnostics.Downloaded();
                                ImagePipelineValidationMode validationMode = ImagePipelineValidationDiagnostics.Mode;
                                if (ImagePipelineValidationDiagnostics.IsEnabled && validationMode is not ImagePipelineValidationMode.Full and not ImagePipelineValidationMode.FullWithoutFileWrite and not ImagePipelineValidationMode.FullEarlyResponseDispose) {
                                    using IDisposable streamLifetime = ImagePipelineValidationDiagnostics.TrackStream();
                                    await using Stream diagnosticSource = await response.Content.ReadAsStreamAsync(imageToken);
                                    if (validationMode == ImagePipelineValidationMode.DownloadAndDrainOnly) {
                                        await ImagePipelineValidationDiagnostics.DrainAsync(diagnosticSource, imageToken);
                                    } else {
                                        byte[] bytes = await ImagePipelineValidationDiagnostics.BufferAsync(diagnosticSource, imageToken);
                                        if (validationMode == ImagePipelineValidationMode.DownloadAndProbeOnly)
                                            ImagePipelineValidationDiagnostics.Probe(bytes);
                                        else if (validationMode == ImagePipelineValidationMode.DownloadAndDecodeOnly) {
                                            ImagePipelineValidationDiagnostics.Probe(bytes);
                                            ImagePipelineValidationDiagnostics.Decode(bytes);
                                        } else if (validationMode == ImagePipelineValidationMode.DownloadDecodeAndHash) {
                                            ImagePipelineValidationDiagnostics.Probe(bytes);
                                            ImagePipelineValidationDiagnostics.Decode(bytes);
                                            ImagePipelineValidationDiagnostics.Hash(bytes);
                                        }
                                    }
                                    return;
                                }
                                string downloadedSha256;
                                using (IDisposable streamLifetime = ImagePipelineValidationDiagnostics.TrackStream())
                                await using (Stream source = await response.Content.ReadAsStreamAsync(imageToken))
                                await using (FileStream destination = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                    downloadedSha256 = await CopyWithLimitAsync(source, destination, imageToken,
                                        expectedContentLength: response.Content.Headers.ContentEncoding.Count == 0 ? lastContentLength : null);
                                if (ImagePipelineValidationDiagnostics.IsEnabled && validationMode == ImagePipelineValidationMode.FullEarlyResponseDispose) {
                                    response.Dispose();
                                    responseLifetime.Dispose();
                                }
                                ImageValidationResult validation = await ValidateAsync(temporary, declaredType, imageToken, downloadedSha256);
                                if (!validation.Valid) {
                                    lastDiagnosticReason = validation.Error;
                                    throw new InvalidDataException(validation.Error ?? "图片校验失败。");
                                }
                                if (ImagePipelineValidationDiagnostics.IsEnabled) {
                                    ImagePipelineValidationDiagnostics.Probed();
                                    ImagePipelineValidationDiagnostics.Hashed();
                                }
                                if (ImagePipelineValidationDiagnostics.IsEnabled && validationMode == ImagePipelineValidationMode.FullWithoutFileWrite) {
                                    File.Delete(temporary);
                                    return;
                                }
                                string target = pathResolver.ResolveForMovie(storageSettings, movieStorageCtx, normalizedType, Extension(validation.ContentType), index, attemptOptions?.UniqueSuffix ?? imageOptions?.UniqueSuffix).FullPath;
                                pathResolver.EnsureDirectoryForWrite(target);
                                if (existing is not null && !string.Equals(existing, target, StringComparison.OrdinalIgnoreCase) && File.Exists(existing))
                                    File.Delete(existing);
                                if (File.Exists(target)) {
                                    if (overwriteExisting) {
                                        File.Move(temporary, target, true);
                                        ImagePipelineValidationDiagnostics.Written();
                                        saved.Add(new(normalizedType, target, SourceUrlForStorage(image.Url), validation.FileSize, true, validation.Width,
                                            validation.Height, validation.ContentType, validation.Sha256, "Provider", false, image.Provider));
                                        return;
                                    }
                                    ImageValidationResult concurrent = await ValidateAsync(target, null, cancellationToken);
                                    if (!concurrent.Valid) {
                                        File.Move(temporary, target, true);
                                        ImagePipelineValidationDiagnostics.Written();
                                        saved.Add(new(normalizedType, target, SourceUrlForStorage(image.Url), validation.FileSize, true, validation.Width,
                                            validation.Height, validation.ContentType, validation.Sha256, "Provider", false, image.Provider));
                                        return;
                                    }
                                    File.Delete(temporary);
                                    saved.Add(new(normalizedType, target, SourceUrlForStorage(image.Url), concurrent.FileSize, false, concurrent.Width,
                                        concurrent.Height, concurrent.ContentType, concurrent.Sha256, "Legacy", false, image.Provider));
                                    return;
                                }
                                File.Move(temporary, target, false);
                                ImagePipelineValidationDiagnostics.Written();
                                saved.Add(new(normalizedType, target, SourceUrlForStorage(image.Url), validation.FileSize, true, validation.Width,
                                    validation.Height, validation.ContentType, validation.Sha256, "Provider", false, image.Provider));
                                return;
                            }
                        } catch (Exception attemptError) when (
                            refererAttempt == 0
                            && usedCrossSiteReferer
                            && !cancellationToken.IsCancellationRequested
                            && (attemptError is InvalidDataException || (attemptError is HttpRequestException hre && hre.StatusCode == System.Net.HttpStatusCode.Forbidden))) {
                            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                            retryCount++;
                        } catch {
                            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                            throw;
                        }
                    }
                } catch (OperationCanceledException error) when (continueOnError && !cancellationToken.IsCancellationRequested) {
                    if (parsedImageUri is not null)
                        hostTimeouts.AddOrUpdate(parsedImageUri.Host, 1, static (_, c) => c + 1);
                    failures.Add(new(normalizedType, image.Provider ?? "Unknown", image.Url,
                        initialReferer is not null,
                        new TimeoutException($"图片下载超时（单次上限 {MaximumImageRequestSeconds} 秒）。", error), retryCount,
                        lastDeclaredType, lastContentLength, lastHttpStatus, "Timeout"));
                } catch (Exception error) when (continueOnError && error is not OperationCanceledException) {
                    if (error is TimeoutException && parsedImageUri is not null)
                        hostTimeouts.AddOrUpdate(parsedImageUri.Host, 1, static (_, c) => c + 1);
                    failures.Add(new(normalizedType, image.Provider ?? "Unknown", image.Url,
                        initialReferer is not null, error, retryCount,
                        lastDeclaredType, lastContentLength, lastHttpStatus, lastDiagnosticReason ?? SafeFailureReason(error)));
                } finally {
                    int finished = Interlocked.Increment(ref completed);
                    if (progress is not null) {
                        try { await progress(finished, images.Count); }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch { /* Progress UI ticks must never abort downloaded images. */ }
                    }
                }
            });
        } finally {
            try { if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, true); } catch { }
        }
        return new(saved.ToList(), failures.ToList());
    }
    private async Task<ImageValidationResult> ValidateAsync(string path, string? declaredType, CancellationToken token, string? precomputedSha256 = null)
    {
        using IDisposable slot = await (gates?.ImageCpu ?? new ResourceGate(1)).EnterAsync(token);
        return await ImageFileValidator.ValidateAsync(path, declaredType, token, precomputedSha256: precomputedSha256,
            allowCdnImageMimeMismatch: declaredType is not null, verifyDecode: true);
    }

    private static async Task<(HttpResponseMessage Response, string Url)> SendImageWithAmaneCacheFallbackAsync(
        HttpClient client, MetadataImage image, ImageDownloadOptions? options, CancellationToken cancellationToken,
        Action incrementRetry, Func<int> retryCount)
    {
        string[] candidates = AmaneImageCandidates(image, options);
        Exception? last = null;
        foreach (string candidate in candidates)
        {
            while (true)
            {
                try
                {
                    HttpResponseMessage response = await SendWithRedirectsAsync(client, candidate, options, cancellationToken);
                    if (response.IsSuccessStatusCode || candidate == candidates[^1]) return (response, candidate);
                    response.Dispose();
                    break;
                }
                catch (Exception error) when (IsTransientNetworkFailure(error, cancellationToken) && retryCount() < MaximumTransientRetries)
                {
                    incrementRetry();
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * retryCount()), cancellationToken);
                }
                catch (TaskCanceledException error) when (!cancellationToken.IsCancellationRequested)
                {
                    last = new TimeoutException($"图片请求超时（单次上限 {MaximumImageRequestSeconds} 秒）。", error);
                    break;
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    last = error;
                    break;
                }
            }
        }
        throw last ?? new HttpRequestException("图片请求失败。");
    }

    internal static string[] AmaneImageCandidates(MetadataImage image, ImageDownloadOptions? options)
    {
        if (!string.Equals(image.Provider, "Amane", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(options?.AmaneCacheBaseUrl)
            || !Uri.TryCreate(image.Url, UriKind.Absolute, out Uri? source)
            || source.Scheme is not ("http" or "https"))
            return [image.Url];

        string baseUrl = options.AmaneCacheBaseUrl.TrimEnd('/');
        // Amane already exposes cached resources by URL hash. External image
        // URLs should go through its proxy/cache first; this is the path that
        // makes Amane sync fast instead of fetching every cover/still from the
        // upstream site.
        if (source.AbsolutePath.StartsWith("/api/resources/", StringComparison.OrdinalIgnoreCase))
            return [image.Url];
        string proxyUrl = $"{baseUrl}/api/resources/proxy?url={Uri.EscapeDataString(image.Url)}";
        return [proxyUrl, image.Url];
    }

    internal static string SourceUrlForStorage(string url) {
        int suffix = url.IndexOfAny(['?', '#']);
        return suffix < 0 ? url : url[..suffix];
    }

    internal static string SafeFailureReason(Exception error) => error switch {
        HttpRequestException http when http.StatusCode is { } status => $"HTTP {(int)status}",
        HttpRequestException http when http.HttpRequestError != HttpRequestError.Unknown => http.HttpRequestError.ToString(),
        TaskCanceledException => "Timeout",
        InvalidDataException => "InvalidImage",
        _ => error.GetType().Name,
    };

    private static bool IsTransientNetworkFailure(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && error is HttpRequestException { StatusCode: null };

    internal static ImageDownloadOptions OptionsForSource(MetadataProviderContext settings, string source)
    {
        IReadOnlyList<string> javBusHosts = CollectJavBusHosts(settings.JavBus);
        if (source.Equals("Amane", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(settings.Amane.BaseUrl, UriKind.Absolute, out Uri? amaneUri))
            return new(RestrictedHost: amaneUri.Host, BearerToken: settings.Amane.ApiToken,
                UseKnownSourceReferer: true, AmaneCacheBaseUrl: settings.Amane.BaseUrl, KnownMirrorHosts: javBusHosts);
        if (source.Equals("Javinizer", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(settings.Javinizer.BaseUrl, UriKind.Absolute, out Uri? javUri))
            return new(RestrictedHost: javUri.Host, BearerToken: settings.Javinizer.ApiToken,
                UseKnownSourceReferer: true, KnownMirrorHosts: javBusHosts);
        if (source.Equals("JavBus", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(settings.JavBus.BaseUrl, UriKind.Absolute, out Uri? busUri))
            return new(string.IsNullOrWhiteSpace(settings.JavBus.Cookie) ? null : settings.JavBus.Cookie,
                busUri.GetLeftPart(UriPartial.Authority) + "/", null,
                CookieRestrictedHost: busUri.Host, UseKnownSourceReferer: true, KnownMirrorHosts: javBusHosts);
        return new(UseKnownSourceReferer: true, KnownMirrorHosts: javBusHosts);
    }

    private static IReadOnlyList<string> CollectJavBusHosts(JavBusSettingsDto javBus)
    {
        var hosts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddUrl(string? raw)
        {
            if (Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out Uri? uri)
                && uri.Scheme is "http" or "https"
                && seen.Add(uri.Host))
                hosts.Add(uri.Host);
        }
        AddUrl(javBus.BaseUrl);
        if (javBus.MirrorUrls is not null) {
            foreach (string mirror in javBus.MirrorUrls) AddUrl(mirror);
        }
        return hosts;
    }

    private static string BaseHost(string? host)
    {
        string trimmed = (host ?? string.Empty).Trim().TrimEnd('.');
        return trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? trimmed[4..] : trimmed;
    }

    private static void ApplyOptions(HttpRequestMessage request, ImageDownloadOptions? options) {
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "image");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        request.Headers.TryAddWithoutValidation("Accept-Language", "ja,zh-CN;q=0.9,en;q=0.8");
        if (options is null) return;
        string? credentialHost = options.CookieRestrictedHost ?? options.RestrictedHost;
        bool credentialMatch = AppliesTo(request.RequestUri, options.RestrictedHost)
            && (AppliesTo(request.RequestUri, credentialHost)
                || (string.IsNullOrWhiteSpace(options.RestrictedHost)
                    && options.KnownMirrorHosts is { Count: > 0 }
                    && options.KnownMirrorHosts.Any(mirror => AppliesTo(request.RequestUri, mirror))));
        if (credentialMatch) {
            if (!string.IsNullOrWhiteSpace(options.Cookie)) request.Headers.TryAddWithoutValidation("Cookie", options.Cookie);
            if (!string.IsNullOrWhiteSpace(options.BearerToken)) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.BearerToken);
        }
        if (RefererFor(request.RequestUri, options) is { } referer) request.Headers.Referrer = referer;
    }
    internal static Uri? RefererFor(Uri? imageUri, ImageDownloadOptions? options) {
        if (imageUri is null || options is null) return null;
        if (imageUri.Scheme is "http" or "https" && options.KnownMirrorHosts is { Count: > 0 }) {
            Uri? configuredUri = !string.IsNullOrWhiteSpace(options.Referer)
                && Uri.TryCreate(options.Referer, UriKind.Absolute, out Uri? parsedRef)
                ? parsedRef
                : null;
            if (configuredUri is null || !AppliesTo(imageUri, configuredUri.Host)) {
                string? matchedMirror = options.KnownMirrorHosts.FirstOrDefault(mirror => AppliesTo(imageUri, mirror));
                if (!string.IsNullOrWhiteSpace(matchedMirror)) {
                    string scheme = matchedMirror.Equals(imageUri.Host, StringComparison.OrdinalIgnoreCase)
                        ? imageUri.Scheme
                        : Uri.UriSchemeHttps;
                    return new Uri($"{scheme}://{matchedMirror}/");
                }
            }
        }
        if (imageUri.Scheme == Uri.UriSchemeHttps && AppliesTo(imageUri, "mgstage.com"))
            return new Uri("https://www.mgstage.com/");
        if (!string.IsNullOrWhiteSpace(options.Referer) && AppliesTo(imageUri, options.RestrictedHost)
            && Uri.TryCreate(options.Referer, UriKind.Absolute, out Uri? configured)) return configured;
        if (!options.UseKnownSourceReferer || imageUri.Scheme != Uri.UriSchemeHttps) return null;
        if (AppliesTo(imageUri, "javbus.com")) return new Uri("https://www.javbus.com/");
        if (AppliesTo(imageUri, "jdbstatic.com")) return new Uri("https://javdb.com/");
        if (AppliesTo(imageUri, "heyzo.com")) return new Uri("https://www.heyzo.com/");
        if (AppliesTo(imageUri, "1pondo.tv")) return new Uri("https://www.1pondo.tv/");
        if (AppliesTo(imageUri, "caribbeancom.com")) return new Uri("https://www.caribbeancom.com/");
        if (AppliesTo(imageUri, "10musume.com")) return new Uri("https://www.10musume.com/");
        if (AppliesTo(imageUri, "pacopacomama.com")) return new Uri("https://www.pacopacomama.com/");
        if (AppliesTo(imageUri, "contents.fc2.com")) return new Uri("https://adult.contents.fc2.com/");
        if (AppliesTo(imageUri, "fc2ppvdb.com")) return new Uri("https://fc2ppvdb.com/");
        return null;
    }
    internal static async Task<HttpResponseMessage> SendWithRedirectsAsync(HttpClient client, string url,
        ImageDownloadOptions? options, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? current))
            throw new InvalidDataException("图片地址不是有效的绝对 URL。");
        for (int redirect = 0; redirect <= 5; redirect++) {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            ApplyOptions(request, options);
            HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!IsRedirect(response.StatusCode)) return response;
            Uri? location = response.Headers.Location;
            if (location is null) return response;
            Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
            response.Dispose();
            current = next;
        }
        throw new HttpRequestException("图片重定向次数超过安全上限。");
    }
    private static bool IsRedirect(System.Net.HttpStatusCode status) =>
        status is System.Net.HttpStatusCode.Moved or System.Net.HttpStatusCode.Redirect or System.Net.HttpStatusCode.SeeOther or System.Net.HttpStatusCode.RedirectMethod
            or System.Net.HttpStatusCode.TemporaryRedirect or System.Net.HttpStatusCode.PermanentRedirect;
    private static bool AppliesTo(Uri? uri, string? restrictedHost) {
        if (string.IsNullOrWhiteSpace(restrictedHost)) return true;
        if (uri is null) return false;
        string host = restrictedHost.Trim().TrimEnd('.');
        string baseHost = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        return uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals(baseHost, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith('.' + baseHost, StringComparison.OrdinalIgnoreCase);
    }
    private static string? FindExisting(string directory, string baseName) {
        foreach (string extension in new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" }) {
            string candidate = Path.Combine(directory, baseName + extension);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
    private static string Extension(string? contentType) => contentType switch {
        "image/png" => ".png", "image/webp" => ".webp", "image/gif" => ".gif", _ => ".jpg"
    };
    private static async Task<string> CopyWithLimitAsync(Stream source, Stream destination, CancellationToken token,
        long? expectedContentLength = null) {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        try {
            while (true) {
                int read = await source.ReadAsync(buffer.AsMemory(0, 81920), token);
                if (read == 0) break;
                total += read;
                if (total > MaximumDownloadBytes) throw new InvalidDataException("远程图片超过 64 MB 安全限制。");
                if (ImagePipelineValidationDiagnostics.IsEnabled) ImagePipelineValidationDiagnostics.Read(read);
                hasher.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (expectedContentLength is > 0 && total != expectedContentLength.Value)
                throw new InvalidDataException($"远程图片下载不完整：预期 {expectedContentLength.Value} 字节，实际仅接收 {total} 字节。");
            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        } finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string FormatFailureEvidence(ImageDownloadFailure failure)
    {
        string host = Uri.TryCreate(failure.Url, UriKind.Absolute, out Uri? uri) ? uri.Host : "invalid-url";
        string status = failure.StatusCode is { } explicitCode
            ? explicitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : failure.Error is HttpRequestException http && http.StatusCode is not null
                ? ((int)http.StatusCode.Value).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "Unavailable";
        string contentType = string.IsNullOrWhiteSpace(failure.DeclaredContentType) ? "Unavailable" : failure.DeclaredContentType;
        string contentLength = failure.ContentLength is { } len && len >= 0
            ? len.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "Unavailable";
        string detail = SanitizeDiagnosticReason(failure.DiagnosticReason);
        string detailPart = string.IsNullOrEmpty(detail) ? "" : $"; Detail={detail}";
        return $"[Image Resource] Type={failure.Type}; Provider={failure.Provider}; Host={host}; HTTP={status}; "
            + $"ContentType={contentType}; ContentLength={contentLength}; Referer={(failure.RefererApplied ? "Applied" : "NotApplied")}; "
            + $"UserAgent=Browser/Chrome134; Retry={failure.RetryCount}; Result=Failed; "
            + $"Error={failure.Error.GetType().Name}; Network={(failure.Error is HttpRequestException network ? network.HttpRequestError.ToString() : "Unavailable")}{detailPart}";
    }

    private static string SanitizeDiagnosticReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string clean = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Contains("http://", StringComparison.OrdinalIgnoreCase)
            || clean.Contains("https://", StringComparison.OrdinalIgnoreCase)
            || clean.Contains('?')
            || clean.Contains('='))
            return string.Empty;
        return clean.Length > 80 ? clean[..80] : clean;
    }
}

public sealed class MetadataWriteService(string databasePath)
{
    public async Task<string> ApplyAsync(long taskId, SyncMovie movie, ProviderMetadata metadata,
        PreparedFiles files, bool overwrite, CancellationToken cancellationToken, bool markScraped = true, bool forceUpdateCode = false,
        string? placeholderTitle = null, bool ignoreEmptyFieldLocks = false, string scrapeStatus = "complete")
    {
        SqliteConnection connection = await OpenAsync();
        await using SqliteConnection connectionLifetime = connection;
        System.Data.Common.DbTransaction? transaction = null;
        long beginStartTicks = Stopwatch.GetTimestamp();
        string beginOperationId = taskId.ToString();
        WriterDiagnostics.EmitEvent("MW_BEGIN_START", beginOperationId, ("startTicks", beginStartTicks));
        using (WriterDiagnostics.BeginStage("MW_BEGIN", beginOperationId, "MainWriter"))
        {
            try
            {
                transaction = await connection.BeginTransactionAsync(cancellationToken);
            }
            finally
            {
                long beginEndTicks = Stopwatch.GetTimestamp();
                WriterDiagnostics.WriterOverlapSnapshot taskLog = WriterDiagnostics.SnapshotWriterOverlap("TaskLog", beginStartTicks, beginEndTicks);
                WriterDiagnostics.EmitEvent("MW_BEGIN_END", beginOperationId,
                    ("beginDurationMs", Stopwatch.GetElapsedTime(beginStartTicks, beginEndTicks).TotalMilliseconds),
                    ("taskLogActiveAtBegin", taskLog.ActiveAtStart),
                    ("taskLogOverlapDuringBegin", taskLog.Count > 0),
                    ("taskLogOverlapCount", taskLog.Count),
                    ("taskLogOverlapMs", taskLog.OverlapMs),
                    ("taskLogRemainingMsAtBegin", taskLog.RemainingMsAtStart),
                    ("transactionIsolationLevel", transaction?.IsolationLevel.ToString() ?? "NOT_OBSERVABLE"));
            }
        }
        if (transaction is null) throw new InvalidOperationException("SQLite transaction was not created.");
        await using System.Data.Common.DbTransaction transactionLifetime = transaction;
        using var diagnostics = SqliteLockDiagnostics.Begin("MetadataSync", nameof(ApplyAsync), taskId, movie.Id, transaction);
        if (!string.IsNullOrWhiteSpace(movie.BaseUpdatedAt)) {
            string? currentUpdatedAt = await ScalarTextAsync(connection, transaction,
                "SELECT UpdatedAt FROM Movies WHERE Id=$id", ("$id", movie.Id));
            if (!string.Equals(currentUpdatedAt, movie.BaseUpdatedAt, StringComparison.Ordinal)) {
                await transaction.CommitAsync(cancellationToken);
                diagnostics?.Complete("stale-skip");
                return "后台结果已过期，检测到用户或其他更新，已保留当前数据。";
            }
        }
        bool normalizeEquivalentCode = !string.IsNullOrWhiteSpace(metadata.Code)
            && JavBusCode.Normalize(movie.Code).Equals(JavBusCode.Normalize(metadata.Code), StringComparison.OrdinalIgnoreCase);
        HashSet<string> manualLocks = await MovieManualEditLocks.ReadLockedFieldsAsync(connection, transaction, movie.Id, cancellationToken);
        HashSet<string> effectiveManualLocks = new(manualLocks, StringComparer.OrdinalIgnoreCase);
        var clearedStaleLocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // WebEnrich may bypass only locks whose fields are actually empty right now.
        // Non-empty manually edited values stay fully protected.
        if (ignoreEmptyFieldLocks && manualLocks.Count > 0)
        {
            void ClearStaleLock(string canonicalKey, bool isEmpty)
            {
                if (!isEmpty) return;
                if (effectiveManualLocks.Remove(canonicalKey)) clearedStaleLocks.Add(canonicalKey);
                switch (canonicalKey)
                {
                    case "DurationSeconds":
                        if (effectiveManualLocks.Remove("Duration")) clearedStaleLocks.Add("Duration");
                        break;
                    case "ProviderRating":
                        if (effectiveManualLocks.Remove("Rating")) clearedStaleLocks.Add("Rating");
                        break;
                }
            }

            async Task<bool> HasNonEmptyRelationAsync(string entityTable, string relationTable, string relationKey)
            {
                if (!await TableExistsAsync(connection, transaction, entityTable)
                    || !await TableExistsAsync(connection, transaction, relationTable))
                    return false;
                return await ScalarLongAsync(connection, transaction,
                    $"SELECT COUNT(*) FROM {relationTable} r JOIN {entityTable} e ON e.Id=r.{relationKey} WHERE r.MovieId=$movie AND trim(COALESCE(e.Name,''))<>''",
                    ("$movie", movie.Id)) > 0;
            }

            if (MovieManualEditLocks.IsLocked(manualLocks, "Title"))
                ClearStaleLock("Title", string.IsNullOrWhiteSpace(await ScalarTextAsync(connection, transaction,
                    "SELECT Title FROM Movies WHERE Id=$id", ("$id", movie.Id))));
            if (MovieManualEditLocks.IsLocked(manualLocks, "OriginalTitle"))
                ClearStaleLock("OriginalTitle", string.IsNullOrWhiteSpace(await ScalarTextAsync(connection, transaction,
                    "SELECT OriginalTitle FROM Movies WHERE Id=$id", ("$id", movie.Id))));
            if (MovieManualEditLocks.IsLocked(manualLocks, "Description"))
                ClearStaleLock("Description", string.IsNullOrWhiteSpace(await ScalarTextAsync(connection, transaction,
                    "SELECT Description FROM Movies WHERE Id=$id", ("$id", movie.Id))));
            if (MovieManualEditLocks.IsLocked(manualLocks, "ReleaseDate"))
                ClearStaleLock("ReleaseDate", string.IsNullOrWhiteSpace(await ScalarTextAsync(connection, transaction,
                    "SELECT ReleaseDate FROM Movies WHERE Id=$id", ("$id", movie.Id))));
            if (MovieManualEditLocks.IsLocked(manualLocks, "DurationSeconds"))
                ClearStaleLock("DurationSeconds", await ScalarLongAsync(connection, transaction,
                    "SELECT COALESCE(DurationSeconds,0) FROM Movies WHERE Id=$id", ("$id", movie.Id)) <= 0);
            if (MovieManualEditLocks.IsLocked(manualLocks, "ProviderRating"))
                ClearStaleLock("ProviderRating", await ScalarLongAsync(connection, transaction,
                    "SELECT CASE WHEN COALESCE(ProviderRating,0)>0 THEN 1 ELSE 0 END FROM Movies WHERE Id=$id", ("$id", movie.Id)) == 0);
            if (MovieManualEditLocks.IsLocked(manualLocks, "Director"))
                ClearStaleLock("Director", !await HasNonEmptyRelationAsync("Directors", "MovieDirectors", "DirectorId"));
            if (MovieManualEditLocks.IsLocked(manualLocks, "Studio"))
                ClearStaleLock("Studio", !await HasNonEmptyRelationAsync("Studios", "MovieStudios", "StudioId"));
            if (MovieManualEditLocks.IsLocked(manualLocks, "Series"))
                ClearStaleLock("Series", !await HasNonEmptyRelationAsync("Series", "MovieSeries", "SeriesId"));
            if (MovieManualEditLocks.IsLocked(manualLocks, "Actors"))
                ClearStaleLock("Actors", !await HasNonEmptyRelationAsync("Actors", "MovieActors", "ActorId"));
            if (MovieManualEditLocks.IsLocked(manualLocks, "Genres"))
                ClearStaleLock("Genres", !await HasNonEmptyRelationAsync("Genres", "MovieGenres", "GenreId"));
        }
        var existingMovieActorIds = new HashSet<long>();
        if (await TableExistsAsync(connection, transaction, "MovieActors")) {
            await using var actorCmd = connection.CreateCommand();
            actorCmd.Transaction = (SqliteTransaction)transaction;
            actorCmd.CommandText = "SELECT ActorId FROM MovieActors WHERE MovieId=$movie";
            actorCmd.Parameters.AddWithValueSafe("$movie", movie.Id);
            await using var actorReader = await actorCmd.ExecuteReaderAsync(cancellationToken);
            while (await actorReader.ReadAsync(cancellationToken))
                existingMovieActorIds.Add(actorReader.GetInt64(0));
        }
        IReadOnlyList<string> addedFields = await DetermineAddedFieldsAsync(connection, transaction, movie, metadata, files, overwrite, effectiveManualLocks, existingMovieActorIds);
        string before = JsonSerializer.Serialize(new { movie.Title, movie.Description, movie.ReleaseDate, movie.DurationSeconds, movie.NfoPath });
        long snapshotId;
        using (WriterDiagnostics.BeginStage("MW_SNAPSHOT", taskId.ToString(), "MetadataSync"))
            snapshotId = await InsertIdAsync(connection, transaction, """
            INSERT INTO MetadataSyncSnapshots(TaskId,MovieId,Provider,BeforeJson,CreatedAt)
            VALUES($task,$movie,$provider,$before,$at); SELECT last_insert_rowid();
            """, ("$task", taskId), ("$movie", movie.Id), ("$provider", metadata.Provider), ("$before", before), ("$at", Now()));

        bool codeManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Code");
        bool actorsManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Actors");
        bool genresManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Genres");
        bool seriesManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Series");
        bool directorManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Director");
        bool studioManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Studio");
        bool titleManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Title");
        bool originalTitleManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "OriginalTitle");
        bool descriptionManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "Description");
        bool releaseDateManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "ReleaseDate");
        bool durationManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "DurationSeconds");
        bool ratingManuallyLocked = MovieManualEditLocks.IsLocked(effectiveManualLocks, "ProviderRating");
        using (WriterDiagnostics.BeginStage("MW_MOVIE_WRITE", taskId.ToString(), "Movies"))
            await ExecuteAsync(connection, transaction, """
            UPDATE Movies SET
              Code=CASE WHEN $forceUpdateCode=1 THEN COALESCE($code,Code) WHEN $codeLocked=1 THEN Code WHEN $overwrite=1 THEN COALESCE($code,Code) WHEN trim(ifnull(Code,''))='' OR $normalizeCode=1 THEN $code ELSE Code END,
              Title=CASE WHEN $titleLocked=1 THEN Title WHEN $overwrite=1 THEN COALESCE($title,Title) WHEN trim(ifnull(Title,''))='' OR Title=Code OR (trim(ifnull($placeholderTitle,''))<>'' AND Title=$placeholderTitle) THEN COALESCE($title,Title) ELSE Title END,
              OriginalTitle=CASE WHEN $originalLocked=1 THEN OriginalTitle WHEN $overwrite=1 THEN COALESCE($original,OriginalTitle) WHEN trim(ifnull(OriginalTitle,''))='' THEN $original ELSE OriginalTitle END,
              SortTitle=CASE WHEN $titleLocked=1 THEN SortTitle WHEN $overwrite=1 THEN COALESCE($title,SortTitle) WHEN trim(ifnull(SortTitle,''))='' OR SortTitle=Code OR (trim(ifnull($placeholderTitle,''))<>'' AND SortTitle=$placeholderTitle) THEN COALESCE($title,SortTitle) ELSE SortTitle END,
              Description=CASE WHEN $descriptionLocked=1 THEN Description WHEN $overwrite=1 THEN COALESCE($description,Description) WHEN trim(ifnull(Description,''))='' THEN $description ELSE Description END,
              ReleaseDate=CASE WHEN $releaseLocked=1 THEN ReleaseDate WHEN $overwrite=1 THEN COALESCE($release,ReleaseDate) WHEN trim(ifnull(ReleaseDate,''))='' THEN $release ELSE ReleaseDate END,
              DurationSeconds=CASE WHEN $durationLocked=1 THEN DurationSeconds WHEN $overwrite=1 THEN COALESCE($duration,DurationSeconds) WHEN DurationSeconds=0 THEN COALESCE($duration,0) ELSE DurationSeconds END,
              ProviderRating=CASE WHEN $ratingLocked=1 THEN ProviderRating WHEN $overwrite=1 THEN COALESCE($rating,ProviderRating) WHEN ProviderRating IS NULL OR ProviderRating=0 THEN $rating ELSE ProviderRating END,
              NfoPath=CASE WHEN $overwrite=1 THEN COALESCE($nfo,NfoPath) WHEN trim(ifnull(NfoPath,''))='' THEN $nfo ELSE NfoPath END,
              IsScraped=CASE WHEN $markScraped=1 AND $scrapeStatus='complete' THEN 1 WHEN $markScraped=1 AND $scrapeStatus='partial' THEN 0 ELSE IsScraped END,
              ScrapeStatus=CASE WHEN $markScraped=1 THEN $scrapeStatus ELSE ScrapeStatus END,UpdatedAt=$at
            WHERE Id=$movie
            """, ("$code", metadata.Code), ("$title", metadata.Title), ("$description", metadata.Description),
            ("$original", metadata.OriginalTitle), ("$release", metadata.ReleaseDate), ("$duration", metadata.DurationSeconds),
            ("$rating", metadata.Rating), ("$nfo", files.NfoPath), ("$overwrite", overwrite ? 1 : 0),
            ("$forceUpdateCode", forceUpdateCode ? 1 : 0),
            ("$codeLocked", codeManuallyLocked ? 1 : 0), ("$titleLocked", titleManuallyLocked ? 1 : 0),
            ("$originalLocked", originalTitleManuallyLocked ? 1 : 0), ("$descriptionLocked", descriptionManuallyLocked ? 1 : 0),
            ("$releaseLocked", releaseDateManuallyLocked ? 1 : 0), ("$durationLocked", durationManuallyLocked ? 1 : 0),
            ("$ratingLocked", ratingManuallyLocked ? 1 : 0), ("$normalizeCode", normalizeEquivalentCode ? 1 : 0),
            ("$markScraped", markScraped ? 1 : 0), ("$scrapeStatus", string.Equals(scrapeStatus, "partial", StringComparison.OrdinalIgnoreCase) ? "partial" : "complete"),
            ("$placeholderTitle", placeholderTitle ?? string.Empty), ("$at", Now()), ("$movie", movie.Id));
        using (WriterDiagnostics.BeginStage("MW_EXTERNAL_IDS", taskId.ToString(), "ExternalIds"))
        {
            await ExecuteAsync(connection, transaction,
                "INSERT OR IGNORE INTO ExternalIds(EntityType,EntityId,Provider,ExternalId) VALUES('Movie',$movie,$provider,$external)",
                ("$movie", movie.Id), ("$provider", metadata.Provider), ("$external", metadata.ExternalId));
            if (!string.IsNullOrWhiteSpace(metadata.Provider) && MetadataRatingNormalizer.IsPublicHttpUrl(metadata.WebUrl)) {
                await ExecuteAsync(connection, transaction,
                    "INSERT OR IGNORE INTO ExternalIds(EntityType,EntityId,Provider,ExternalId) VALUES('Movie',$movie,$provider,$external)",
                    ("$movie", movie.Id), ("$provider", $"{metadata.Provider.Trim()}:url"), ("$external", metadata.WebUrl!.Trim()));
            }
        }

        // Optional relations are replaced only when the provider supplied a value. A missing
        // optional field is not an instruction to discard a previously stored relation.
        bool hasExistingDirector = !overwrite
            && await TableExistsAsync(connection, transaction, "MovieDirectors")
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieDirectors WHERE MovieId=$movie", ("$movie", movie.Id)) > 0;
        bool hasExistingStudio = !overwrite
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieStudios WHERE MovieId=$movie AND RelationType='Studio'", ("$movie", movie.Id)) > 0;
        bool hasExistingPublisher = !overwrite
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieStudios WHERE MovieId=$movie AND RelationType='Publisher'", ("$movie", movie.Id)) > 0;
        bool hasExistingSeries = !overwrite
            && await TableExistsAsync(connection, transaction, "MovieSeries")
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieSeries WHERE MovieId=$movie", ("$movie", movie.Id)) > 0;

        bool writeDirector = !directorManuallyLocked && !hasExistingDirector && SourceProvided(metadata, "Director", metadata.Director);
        bool writeSeries = !seriesManuallyLocked && !hasExistingSeries && SourceProvided(metadata, "Series", metadata.Series);
        bool replaceDirector = overwrite && writeDirector;
        bool replaceSeries = overwrite && writeSeries;
        bool replaceGenres = overwrite && !genresManuallyLocked && metadata.Genres.Count > 0;
        bool replaceStudios = overwrite && !studioManuallyLocked && (!string.IsNullOrWhiteSpace(metadata.Studio) || !string.IsNullOrWhiteSpace(metadata.Publisher));
        bool replaceActors = overwrite && !actorsManuallyLocked && metadata.Actors.Count > 0;
        int genresWritten = 0;
        using (WriterDiagnostics.BeginStage("MW_GENRES", taskId.ToString(), "Genres"))
        {
        if (overwrite) {
            if (replaceGenres)
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieGenres WHERE MovieId=$movie", ("$movie", movie.Id));
            if (replaceSeries)
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieSeries WHERE MovieId=$movie", ("$movie", movie.Id));
            if (replaceStudios)
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieStudios WHERE MovieId=$movie", ("$movie", movie.Id));
            if (replaceActors)
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieActors WHERE MovieId=$movie", ("$movie", movie.Id));
            if (replaceDirector && await TableExistsAsync(connection, transaction, "MovieDirectors"))
                await ExecuteAsync(connection, transaction, "DELETE FROM MovieDirectors WHERE MovieId=$movie", ("$movie", movie.Id));
        }
        if (!genresManuallyLocked) {
            foreach (string genre in metadata.Genres) {
                long id = await EnsureNamedAsync(connection, transaction, "Genres", genre);
                if (await ExecuteCountAsync(connection, transaction, "INSERT OR IGNORE INTO MovieGenres(MovieId,GenreId) VALUES($movie,$id)", ("$movie", movie.Id), ("$id", id)) > 0)
                    genresWritten++;
            }
        }
        }
        int actorsWritten = 0;
        using (WriterDiagnostics.BeginStage("MW_ACTORS", taskId.ToString(), "Actors"))
        {
        if (!actorsManuallyLocked) {
            foreach (string actor in metadata.Actors) {
                if (string.IsNullOrWhiteSpace(actor) || ActorNameSanitizer.IsDirtyUiActorName(actor)) continue;
                long id = await EnsureActorAsync(connection, transaction, actor, metadata.Provider, existingMovieActorIds, cancellationToken);
                if (await ExecuteCountAsync(connection, transaction, "INSERT OR IGNORE INTO MovieActors(MovieId,ActorId,RoleName,SortOrder) VALUES($movie,$id,'',999)", ("$movie", movie.Id), ("$id", id)) > 0)
                    actorsWritten++;
            }
        }
        await ApplyFilenameSuffixTagsAsync(connection, transaction, movie.Id, movie.PrimaryFile);
        }
        int directorsWritten = 0;
        using (WriterDiagnostics.BeginStage("MW_DIRECTORS", taskId.ToString(), "Directors"))
        {
        if (writeDirector
            && await TableExistsAsync(connection, transaction, "Directors")
            && await TableExistsAsync(connection, transaction, "MovieDirectors")) {
            long id = await EnsureNamedAsync(connection, transaction, "Directors", metadata.Director!);
            directorsWritten += await ExecuteCountAsync(connection, transaction, "INSERT OR IGNORE INTO MovieDirectors(MovieId,DirectorId) VALUES($movie,$id)", ("$movie", movie.Id), ("$id", id));
        }
        }
        int studiosWritten = 0;
        using (WriterDiagnostics.BeginStage("MW_STUDIOS", taskId.ToString(), "Studios"))
        {
        if (!studioManuallyLocked) {
            foreach ((string? name, string relation) in new[] { (metadata.Studio, "Studio"), (metadata.Publisher, "Publisher") }) {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (relation == "Studio" && hasExistingStudio) continue;
                if (relation == "Publisher" && hasExistingPublisher) continue;
                long id = await EnsureNamedAsync(connection, transaction, "Studios", name);
                studiosWritten += await ExecuteCountAsync(connection, transaction, "INSERT OR IGNORE INTO MovieStudios(MovieId,StudioId,RelationType) VALUES($movie,$id,$type)", ("$movie", movie.Id), ("$id", id), ("$type", relation));
            }
        }
        }
        int seriesWritten = 0;
        using (WriterDiagnostics.BeginStage("MW_SERIES", taskId.ToString(), "Series"))
        {
        if (writeSeries) {
            long id = await EnsureNamedAsync(connection, transaction, "Series", metadata.Series!);
            seriesWritten += await ExecuteCountAsync(connection, transaction, "INSERT OR IGNORE INTO MovieSeries(MovieId,SeriesId,SortOrder) VALUES($movie,$id,0)", ("$movie", movie.Id), ("$id", id));
        }
        }
        using (WriterDiagnostics.BeginStage("MW_IMAGES", taskId.ToString(), "Images"))
        {
        bool coverImageChanged = false;
        foreach (SavedImage image in files.Images) {
            bool isProvider = !string.Equals(image.Ownership, "User", StringComparison.OrdinalIgnoreCase);
            if (isProvider) {
                long lockedOrUserCount = await ScalarLongAsync(connection, transaction,
                    "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type AND (IsLocked=1 OR Ownership='User')",
                    ("$movie", movie.Id), ("$type", image.Type));
                if (lockedOrUserCount > 0) continue;
            }
            long lockedPrimaryPoster = image.Type == "Poster"
                ? await ScalarLongAsync(connection, transaction,
                    "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Poster' AND IsPrimary=1 AND (IsLocked=1 OR Ownership='User')",
                    ("$movie", movie.Id))
                : 0;
            string at = Now();
            // A repaired/replaced file usually keeps its path. Refresh the row in
            // place so Size/Hash/Status never remain stale after self-healing.
            int updated = await ExecuteCountAsync(connection, transaction, """
                UPDATE Images
                   SET SourceUrl=$url, Width=$width, Height=$height, FileSize=$size, FileHash=$hash,
                       SourceProvider=$provider, DownloadedAt=$at, UpdatedAt=$at,
                       ContentType=$content, ValidationStatus='Valid', ValidatedAt=$at,
                       IsPrimary=CASE WHEN $primary=1 THEN 1 ELSE IsPrimary END
                 WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type
                   AND lower(FilePath)=lower($path)
                   AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'
                """, ("$movie", movie.Id), ("$type", image.Type), ("$path", image.Path), ("$url", image.SourceUrl),
                ("$width", image.Width), ("$height", image.Height), ("$size", image.Size), ("$hash", image.FileHash),
                ("$primary", image.Type == "Poster" && lockedPrimaryPoster == 0 ? 1 : 0), ("$provider", image.SourceProvider ?? metadata.Provider),
                ("$content", image.ContentType), ("$at", at));
            int inserted = 0;
            if (updated == 0) {
                inserted = await ExecuteCountAsync(connection, transaction, """
                    INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,SourceUrl,Width,Height,FileSize,FileHash,
                        IsPrimary,SourceProvider,DownloadedAt,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt)
                    SELECT $movie,NULL,$type,$path,$url,$width,$height,$size,$hash,$primary,$provider,$at,$at,$at,
                        $ownership,0,$derived,$content,'Valid',$at
                    WHERE NOT EXISTS (
                        SELECT 1 FROM Images
                         WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type
                           AND lower(FilePath)=lower($path))
                    """, ("$movie", movie.Id), ("$type", image.Type), ("$path", image.Path), ("$url", image.SourceUrl),
                    ("$width", image.Width), ("$height", image.Height), ("$size", image.Size), ("$hash", image.FileHash),
                    ("$primary", image.Type == "Poster" && lockedPrimaryPoster == 0 ? 1 : 0), ("$provider", image.SourceProvider ?? metadata.Provider),
                    ("$ownership", image.Ownership), ("$derived", image.IsDerived ? 1 : 0),
                    ("$content", image.ContentType), ("$at", at));
            }
            // A formal/official poster supersedes an automatic fallback screenshot,
            // but never a screenshot the user pinned or locked manually.
            if (image.Type == "Poster" && lockedPrimaryPoster == 0 && (updated > 0 || inserted > 0)) {
                long lockedScreenshotCount = await ScalarLongAsync(connection, transaction,
                    "SELECT COUNT(*) FROM Images WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Screenshot' AND IsPrimary=1 AND (IsLocked=1 OR COALESCE(Ownership,'')='User')",
                    ("$movie", movie.Id));
                if (lockedScreenshotCount == 0) {
                    await ExecuteAsync(connection, transaction, """
                        UPDATE Images
                           SET IsPrimary=0, UpdatedAt=$at
                         WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Screenshot'
                           AND IsPrimary=1 AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'
                        """, ("$movie", movie.Id), ("$at", at));
                    // Movies.CoverSource is constrained to None/Uploaded/Screenshot/Scraped;
                    // an official provider poster is stored as 'Scraped'.
                    await ExecuteAsync(connection, transaction, """
                        UPDATE Movies
                           SET CoverSource='Scraped', UpdatedAt=$at
                         WHERE Id=$movie AND COALESCE(CoverSource,'')='Screenshot'
                        """, ("$movie", movie.Id), ("$at", at));
                    // The visible cover just changed from screenshot to poster, so
                    // stale card thumbnails must be rebuilt on the next request.
                    if (await TableExistsAsync(connection, transaction, "ImageCacheEntries"))
                        await ExecuteAsync(connection, transaction,
                            "DELETE FROM ImageCacheEntries WHERE MovieId=$movie",
                            ("$movie", movie.Id));
                    coverImageChanged = true;
                }
            }
            if (image.Created && isProvider) {
                // Clean up stale broken rows of the same type at other paths so
                // a freshly repaired image is not shadowed by dead metadata.
                await ExecuteAsync(connection, transaction, """
                    DELETE FROM Images
                     WHERE MovieId=$movie AND ActorId IS NULL AND ImageType=$type
                       AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'
                       AND lower(FilePath)<>lower($path)
                       AND ValidationStatus IN ('Missing','Corrupt','Unsupported')
                    """, ("$movie", movie.Id), ("$type", image.Type), ("$path", image.Path));
                if (image.Type == "Poster" && lockedPrimaryPoster == 0) {
                    string stalePosterPredicate = overwrite
                        ? "AND lower(FilePath)<>lower($path)"
                        : "AND lower(FilePath)<>lower($path) AND COALESCE(ValidationStatus,'')<>'Valid'";
                    await ExecuteAsync(connection, transaction, $"""
                        UPDATE Images SET IsPrimary=0, UpdatedAt=$at
                         WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Poster'
                           AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'
                           {stalePosterPredicate}
                        """, ("$movie", movie.Id), ("$path", image.Path), ("$at", at));
                    await ExecuteAsync(connection, transaction, """
                        UPDATE Images SET IsPrimary=1, UpdatedAt=$at
                         WHERE MovieId=$movie AND ActorId IS NULL AND ImageType='Poster'
                           AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'
                           AND lower(FilePath)=lower($path)
                        """, ("$movie", movie.Id), ("$path", image.Path), ("$at", at));
                }
            }
            if ((image.Created || overwrite)
                && image.Type is "Poster" or "Fanart" or "Thumbnail" or "GeneratedCard") {
                coverImageChanged = true;
            }
        }
        if (coverImageChanged && await TableExistsAsync(connection, transaction, "MovieCoverCropSettings")) {
            await ExecuteAsync(connection, transaction,
                "DELETE FROM MovieCoverCropSettings WHERE MovieId=$movie AND CoverCropMode='AutoFace'",
                ("$movie", movie.Id));
        }
        }
        string[] createdImageTypes = files.Images
            .Where(value => value.Created)
            .Select(value => MediaStoragePathResolver.NormalizeResourceType(value.Type))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string applied = JsonSerializer.Serialize(new { metadata.Provider, metadata.ExternalId, metadata.Code, metadata.Title, metadata.OriginalTitle, metadata.Rating,
            metadata.Confidence, metadata.FieldSources, metadata.RawResponseHash,
            ImagesDownloaded = files.Images.Count(value => value.Created), ImagesPreserved = files.Images.Count(value => !value.Created),
            CreatedImageTypes = createdImageTypes,
            Genres = metadata.Genres.Count, Actors = metadata.Actors.Count,
            GenresWritten = genresWritten, ActorsWritten = actorsWritten,
            Director = directorsWritten > 0 ? 1 : 0,
            DirectorsWritten = directorsWritten, StudiosWritten = studiosWritten, SeriesWritten = seriesWritten,
            AddedFields = addedFields, NonDestructive = !overwrite });
        using (WriterDiagnostics.BeginStage("MW_SNAPSHOT", taskId.ToString(), "MetadataSync"))
            await ExecuteAsync(connection, transaction, "UPDATE MetadataSyncSnapshots SET AppliedJson=$applied,AppliedAt=$at WHERE Id=$id",
                ("$applied", applied), ("$at", Now()), ("$id", snapshotId));
        if (clearedStaleLocks.Count > 0 && await TableExistsAsync(connection, transaction, "MovieManualEdits"))
        {
            bool WroteStaleField(string fieldName) => fieldName switch
            {
                "Actors" => actorsWritten > 0,
                "Director" => directorsWritten > 0,
                "Studio" => studiosWritten > 0,
                "Series" => seriesWritten > 0,
                "Genres" => genresWritten > 0,
                "Title" => addedFields.Contains("标题", StringComparer.OrdinalIgnoreCase),
                "OriginalTitle" => addedFields.Contains("原始标题", StringComparer.OrdinalIgnoreCase),
                "Description" => addedFields.Contains("简介", StringComparer.OrdinalIgnoreCase),
                "ReleaseDate" => addedFields.Contains("日期", StringComparer.OrdinalIgnoreCase),
                "DurationSeconds" or "Duration" => addedFields.Contains("时长", StringComparer.OrdinalIgnoreCase),
                "ProviderRating" or "Rating" => addedFields.Contains("评分", StringComparer.OrdinalIgnoreCase),
                _ => false,
            };
            foreach (string staleField in clearedStaleLocks)
            {
                if (!WroteStaleField(staleField)) continue;
                await ExecuteAsync(connection, transaction,
                    "DELETE FROM MovieManualEdits WHERE MovieId=$movie AND FieldName=$field",
                    ("$movie", movie.Id), ("$field", staleField));
            }
        }
        using (WriterDiagnostics.BeginStage("MW_COMMIT", taskId.ToString(), "Commit"))
            await transaction.CommitAsync(cancellationToken);
        SmartOrganizationReader.Invalidate(databasePath);
        LibraryCacheVersion.BumpMetadata(databasePath);
        diagnostics?.Complete("commit");
        return applied;
    }

    private static async Task<IReadOnlyList<string>> DetermineAddedFieldsAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, SyncMovie movie, ProviderMetadata metadata, PreparedFiles files, bool overwrite,
        HashSet<string>? manualLocks = null, IReadOnlySet<long>? existingMovieActorIds = null)
    {
        manualLocks ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Title")
            && (overwrite || MetadataTitlePolicy.IsPlaceholderTitle(movie.Title, movie.Code, movie.PrimaryFile))
            && !MetadataTitlePolicy.IsPlaceholderTitle(metadata.Title, movie.Code, movie.PrimaryFile))
            AddIf(fields, "标题", metadata.Title);
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Description") && (overwrite || string.IsNullOrWhiteSpace(movie.Description))) AddIf(fields, "简介", metadata.Description);
        if (!MovieManualEditLocks.IsLocked(manualLocks, "ReleaseDate") && (overwrite || string.IsNullOrWhiteSpace(movie.ReleaseDate))) AddIf(fields, "日期", metadata.ReleaseDate);
        if (!MovieManualEditLocks.IsLocked(manualLocks, "DurationSeconds") && (overwrite || movie.DurationSeconds <= 0) && metadata.DurationSeconds is > 0) fields.Add("时长");
        string? original = await ScalarTextAsync(connection, transaction, "SELECT OriginalTitle FROM Movies WHERE Id=$id", ("$id", movie.Id));
        if (!MovieManualEditLocks.IsLocked(manualLocks, "OriginalTitle") && (overwrite || string.IsNullOrWhiteSpace(original))) AddIf(fields, "原始标题", metadata.OriginalTitle);
        long hasRating = await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM Movies WHERE Id=$id AND ProviderRating IS NOT NULL AND ProviderRating<>0", ("$id", movie.Id));
        if (!MovieManualEditLocks.IsLocked(manualLocks, "ProviderRating") && (overwrite || hasRating == 0) && metadata.Rating is > 0) fields.Add("评分");
        bool hasDirectorAlready = !overwrite
            && await TableExistsAsync(connection, transaction, "MovieDirectors")
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieDirectors WHERE MovieId=$movie", ("$movie", movie.Id)) > 0;
        bool hasStudioAlready = !overwrite
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieStudios WHERE MovieId=$movie AND RelationType='Studio'", ("$movie", movie.Id)) > 0;
        bool hasPublisherAlready = !overwrite
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieStudios WHERE MovieId=$movie AND RelationType='Publisher'", ("$movie", movie.Id)) > 0;
        bool hasSeriesAlready = !overwrite
            && await TableExistsAsync(connection, transaction, "MovieSeries")
            && await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM MovieSeries WHERE MovieId=$movie", ("$movie", movie.Id)) > 0;
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Director") && !hasDirectorAlready && await HasNewRelationAsync(connection, transaction, movie.Id, "Directors", "MovieDirectors", "DirectorId", Values(metadata.Director))) fields.Add("导演");
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Studio") && ((!hasStudioAlready && await HasNewRelationAsync(connection, transaction, movie.Id, "Studios", "MovieStudios", "StudioId", Values(metadata.Studio))) || (!hasPublisherAlready && await HasNewRelationAsync(connection, transaction, movie.Id, "Studios", "MovieStudios", "StudioId", Values(metadata.Publisher))))) fields.Add("厂商");
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Series") && !hasSeriesAlready && await HasNewRelationAsync(connection, transaction, movie.Id, "Series", "MovieSeries", "SeriesId", Values(metadata.Series))) fields.Add("系列");
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Genres") && await HasNewRelationAsync(connection, transaction, movie.Id, "Genres", "MovieGenres", "GenreId", metadata.Genres)) fields.Add("标签");
        if (!MovieManualEditLocks.IsLocked(manualLocks, "Actors") && await HasNewActorsAsync(connection, transaction, existingMovieActorIds, metadata.Actors)) fields.Add("演员");
        foreach (SavedImage image in files.Images.Where(value => value.Created)) fields.Add(image.Type);
        if (!string.IsNullOrWhiteSpace(files.NfoPath) && files.CreatedPaths.Contains(files.NfoPath, StringComparer.OrdinalIgnoreCase)) fields.Add("NFO");
        return fields.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async Task<bool> HasNewRelationAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction,
        long movieId, string entityTable, string relationTable, string relationKey, IReadOnlyList<string> values)
    {
        if (!await TableExistsAsync(connection, transaction, entityTable) || !await TableExistsAsync(connection, transaction, relationTable)) return false;
        foreach (string value in values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase)) {
            long exists = await ScalarLongAsync(connection, transaction,
                $"SELECT COUNT(*) FROM {relationTable} r JOIN {entityTable} e ON e.Id=r.{relationKey} WHERE r.MovieId=$movie AND e.NormalizedName=$name",
                ("$movie", movieId), ("$name", Normalize(value)));
            if (exists == 0) return true;
        }
        return false;
    }

    private static async Task<bool> HasNewActorsAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction,
        IReadOnlySet<long>? existingMovieActorIds, IReadOnlyList<string> values)
    {
        if (!await TableExistsAsync(connection, transaction, "Actors")
            || !await TableExistsAsync(connection, transaction, "MovieActors")) return false;
        existingMovieActorIds ??= new HashSet<long>();
        foreach (string value in values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase)) {
            long resolvedId = await ActorCatalogService.ResolveExistingActorForSyncAsync(
                connection, transaction as SqliteTransaction, value, existingMovieActorIds);
            if (resolvedId == 0 || !existingMovieActorIds.Contains(resolvedId)) return true;
        }
        return false;
    }

    private static IReadOnlyList<string> Values(params string?[] values) => values.Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().ToArray();
    private static bool SourceProvided(ProviderMetadata metadata, string field, string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (metadata.FieldSources is null || metadata.FieldSources.ContainsKey(field));
    private static void AddIf(HashSet<string> fields, string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) fields.Add(name); }

    private static async Task<long> EnsureNamedAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string table, string value) {
        string name = value.Trim(); string normalized = Normalize(name);
        string idColumn = table == "Genres" ? "GenreId" : table == "Studios" ? "StudioId" : "SeriesId";
        _ = idColumn;
        long existing = await ScalarLongAsync(c, tx, $"SELECT COALESCE(MAX(Id),0) FROM {table} WHERE NormalizedName=$name", ("$name", normalized));
        if (existing > 0) return existing;
        string columns = table is "Genres" or "Directors" ? "Name,NormalizedName" : table == "Studios" ? "Name,NormalizedName,Description" : "Name,NormalizedName,Description,ExternalId";
        string values = table is "Genres" or "Directors" ? "$name,$normalized" : table == "Studios" ? "$name,$normalized,NULL" : "$name,$normalized,NULL,NULL";
        return await InsertIdAsync(c, tx, $"INSERT INTO {table}({columns}) VALUES({values}); SELECT last_insert_rowid();", ("$name", name), ("$normalized", normalized));
    }

    private static readonly ConcurrentDictionary<string, bool> MetadataWriteTableExistsCache = new(StringComparer.OrdinalIgnoreCase);

    private static async Task ApplyFilenameSuffixTagsAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, long movieId, string? primaryFile)
    {
        await FilenameSuffixTagService.ReconcileMovieEditionsAndPrimaryAsync(c, tx, movieId);
        await FilenameSuffixTagService.ApplyForMovieAsync(c, tx, movieId, primaryFile, FilenameSuffixTagService.ExtractDedicatedFolderHint(primaryFile));
    }
    private static async Task<long> EnsureActorAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string value, string source,
        IReadOnlyCollection<long>? preferredMovieActorIds = null, CancellationToken cancellationToken = default) {
        string name = value.Trim(); string normalized = Normalize(name);
        long existing = await ActorCatalogService.ResolveExistingActorForSyncAsync(
            c, tx as SqliteTransaction, name, preferredMovieActorIds, cancellationToken);
        if (existing > 0) return existing;
        return await InsertIdAsync(c, tx, """
            INSERT INTO Actors(Name,NormalizedName,LegacySource,CreatedAt,UpdatedAt)
            VALUES($name,$normalized,$source,$at,$at); SELECT last_insert_rowid();
            """, ("$name", name), ("$normalized", normalized), ("$source", source), ("$at", Now()));
    }
    private async Task<SqliteConnection> OpenAsync() {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private,
        }.ToString());
        using (WriterDiagnostics.BeginStage("MW_CONNECTION_OPEN", "MetadataWrite", "MainWriter"))
            await c.OpenAsync();
        using (WriterDiagnostics.BeginStage("MW_CONFIGURE", "MetadataWrite", "MainWriter"))
            await SqlitePriority.ConfigureConnectionAsync(c, SqliteOpenMode.ReadWrite);
        return c;
    }
    private static string Normalize(string value) => string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static async Task ExecuteAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string,object?)[] p) { _ = await ExecuteCountAsync(c, tx, sql, p); }
    private static async Task<int> ExecuteCountAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string,object?)[] p) { SqliteLockDiagnostics.ObserveSql(tx,sql,"metadata-sync"); await using var x=c.CreateCommand(); x.Transaction=(SqliteTransaction)tx; x.CommandText=sql; foreach(var (n,v) in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value); try { return await x.ExecuteNonQueryAsync(); } catch(Exception e) { SqliteLockDiagnostics.ObserveException(e,"metadata-sync"); throw; } }
    private static async Task<long> InsertIdAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string,object?)[] p) { SqliteLockDiagnostics.ObserveSql(tx,sql,"metadata-sync"); await using var x=c.CreateCommand(); x.Transaction=(SqliteTransaction)tx; x.CommandText=sql; foreach(var (n,v) in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value); try { return Convert.ToInt64(await x.ExecuteScalarAsync()); } catch(Exception e) { SqliteLockDiagnostics.ObserveException(e,"metadata-sync"); throw; } }
    private static async Task<long> ScalarLongAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string,object?)[] p) { SqliteLockDiagnostics.ObserveSql(tx,sql,"metadata-sync"); await using var x=c.CreateCommand(); x.Transaction=(SqliteTransaction)tx; x.CommandText=sql; foreach(var (n,v) in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value); return Convert.ToInt64(await x.ExecuteScalarAsync()??0L); }
    private static async Task<string?> ScalarTextAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string sql, params (string,object?)[] p) { await using var x=c.CreateCommand(); x.Transaction=(SqliteTransaction)tx; x.CommandText=sql; foreach(var (n,v) in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value); return (await x.ExecuteScalarAsync())?.ToString(); }
    private static async Task<bool> TableExistsAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string table) { string key = $"{c.DataSource}|{table}"; if (MetadataWriteTableExistsCache.TryGetValue(key, out bool cached) && cached) return true; using var stage=WriterDiagnostics.BeginStage("SCHEMA_PROBE", table, table); bool exists = await SqlitePriority.TableExistsAsync(c, table, transaction: tx as SqliteTransaction); if (exists) MetadataWriteTableExistsCache[key] = true; return exists; }
}

public sealed partial class MetadataSyncExecutor(
    string databasePath,
    MediaStoragePathResolver pathResolver,
    MetadataProviderSettingsService settingsService,
    ProviderDiagnosticsService diagnostics,
    IMetadataProvider provider,
    MetadataWriteService writer,
    ImageDownloadService images,
    NfoService nfo,
    TaskLogService logs,
    MetadataHealthAnalysisService? health = null,
    IMovieNumberExtractor? movieNumberExtractor = null,
    MetadataAutoSyncFailureService? autoSyncFailures = null,
#pragma warning disable CS9113
    ImageGenerationTaskService? imageTasks = null,
#pragma warning restore CS9113
    MetadataBackgroundBufferService? buffer = null,
    MetadataResourceGates? resourceGates = null,
    AdaptiveMetadataScheduler? scheduler = null,
    ImageWorkflowService? imageWorkflow = null,
    GeneratedCoverSettingsService? generatedCoverSettings = null,
    IHttpClientFactory? httpClients = null,
    AdaptiveMetadataConcurrency? adaptiveConcurrency = null,
    MovieImageImporter? actorImageImporter = null,
    CandidateCoverPreviewStore? coverPreviews = null,
    AmaneConfigSyncService? amaneConfigSync = null,
    FfmpegPluginSettingsService? ffmpegSettings = null) : BackgroundService
{
    // The worker pool is only the upper bound for whole movie workflows. Actual
    // provider, polling, parsing, and image stages are independently gated.
    private const int MaxConcurrentSyncTasks = 20;
    private readonly IHttpClientFactory? httpClientFactory = httpClients;
    private int maxConcurrentSyncTasks = MaxConcurrentSyncTasks;
    private readonly MetadataResourceGates gates = resourceGates ?? new();
    private readonly AdaptiveMetadataScheduler adaptiveScheduler = scheduler ?? new();
    // Per-stage adaptive gates are the production control plane; the legacy
    // scheduler remains available for foreground/database pressure tests.
    // Adaptive scheduling is part of the production control plane. The test
    // hook remains available for deterministic harness scenarios, but normal
    // workers must never fall back to the old fixed 20-workflow ceiling.
    private bool adaptiveEnabled = true;
    private static readonly string[] ActiveStates = ["Preparing", "FetchingMetadata", "DownloadingImages", "WritingMetadata", "WritingNfo", "Running"];
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var source) ? source.CancelAsync() : Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorBackoff = new WorkerErrorBackoff("Metadata sync runner");
        try { await RecoverInterruptedAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { Console.Error.WriteLine($"Metadata sync recovery skipped: {error}"); }
        if (amaneConfigSync is not null) {
            try { await amaneConfigSync.RestorePendingSnapshotIfAnyAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) { Console.Error.WriteLine($"Amane deep-sync startup restore skipped: {error}"); }
        }
        var running = new List<Task>();
        bool hadActiveSync = false;
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await SqlitePriority.WaitForBackgroundTurnAsync(stoppingToken);
                if (adaptiveEnabled)
                {
                    bool bufferPressure = buffer is not null && buffer.PendingCount >= 48;
                    bool memoryPressure = IsMemoryPressure();
                    bool providerPressure = adaptiveConcurrency?.HasRecentPressure == true;
                    // Do not let routine foreground UI read polling slash remote network sync concurrency down to 1;
                    // SQLite writes already yield to foreground reads via SqlitePriority and MetadataBackgroundBuffer.
                    maxConcurrentSyncTasks = adaptiveScheduler.Evaluate(
                        foregroundActive: false,
                        backgroundBufferPressure: bufferPressure,
                        providerPressure: providerPressure,
                        memoryPressure: memoryPressure,
                        severe: memoryPressure || (buffer is not null && buffer.PendingCount >= 64));
                }
                foreach (Task completed in running.Where(task => task.IsCompleted).ToArray()) {
                    running.Remove(completed);
                    if (completed.IsFaulted) await completed;
                }
                MetadataProviderContext? waveSettings = null;
                long wakeVersion = TaskQueueWakeup.Capture(TaskQueueWakeup.MetadataSync);
                while (running.Count < maxConcurrentSyncTasks) {
                    long? taskId = await ClaimAsync(stoppingToken);
                    if (taskId is null) break;
                    waveSettings ??= await ReadProviderContextAsync(stoppingToken);
                    running.Add(RunClaimedAsync(taskId.Value, waveSettings, stoppingToken));
                }
                errorBackoff.Reset();
                if (running.Count > 0) hadActiveSync = true;
                if (running.Count == 0) {
                    if (hadActiveSync) {
                        hadActiveSync = false;
                        TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
                    }
                    if (amaneConfigSync is not null)
                        await amaneConfigSync.RestorePendingSnapshotIfAnyAsync(stoppingToken);
                    await TaskQueueWakeup.WaitAsync(TaskQueueWakeup.MetadataSync, wakeVersion, TimeSpan.FromSeconds(3), stoppingToken);
                    continue;
                }
                Task finished = await Task.WhenAny(running.Append(Task.Delay(250, stoppingToken)));
                if (finished.IsFaulted) await finished;
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { await errorBackoff.DelayAfterFailureAsync(error, stoppingToken); }
        }
        if (running.Count > 0) {
            try { await Task.WhenAll(running); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }
    // Harness-only diagnostic hook. Production uses the bounded 20-workflow ceiling
    // plus independent adaptive stage gates.
    internal void SetTestConcurrencyForHarness(int requestedConcurrency)
    {
        if (requestedConcurrency is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(requestedConcurrency));
        if (cancellations.Count != 0)
            throw new InvalidOperationException("Harness concurrency must be set before the executor starts.");
        maxConcurrentSyncTasks = requestedConcurrency;
    }
    internal void ConfigureResourceGatesForHarness(int provider, int imageDownload, int imageCpu) => gates.ConfigureForHarness(provider, imageDownload, imageCpu);
    internal SchedulerSnapshot SchedulerSnapshot => adaptiveScheduler.Snapshot;
    internal void ConfigureAdaptiveForHarness(bool enabled) { adaptiveEnabled = enabled; if (!enabled) maxConcurrentSyncTasks = 1; }
    internal int EvaluateAdaptiveForHarness(bool foreground, bool dbPressure = false, bool severe = false) => adaptiveScheduler.Evaluate(foreground, dbPressure, severe: severe);
    private static bool IsMemoryPressure()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
    }
    private async Task RunClaimedAsync(long taskId, MetadataProviderContext settings, CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cancellations[taskId] = linked;
        try { await ExecuteOneAsync(taskId, settings, linked.Token); }
        finally { cancellations.TryRemove(taskId, out _); }
    }

    public async Task<TaskMutationResult> PauseAsync(long taskId) {
        await UpdateTaskAsync(taskId, "Paused", "Paused", null, null, false);
        // Cooperatively release the active worker slot so pausing never starves the pool
        // or causes Pause->Resume double-execution races; MarkInterruptedAsync preserves Paused.
        if (cancellations.TryGetValue(taskId, out CancellationTokenSource? source)) {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }
        await logs.EnqueueDetachedAsync(taskId, "Info", "同步任务已暂停；工作槽位已释放，继续后将从断点恢复。");
        _ = amaneConfigSync?.RestorePendingSnapshotIfAnyAsync(CancellationToken.None);
        return new(taskId, "Paused", "同步任务已暂停。");
    }
    public async Task<TaskMutationResult> ResumeAsync(long taskId) {
        await UpdateTaskAsync(taskId, "Pending", "Pending", null, null, false);
        await logs.EnqueueDetachedAsync(taskId, "Info", "同步任务已继续并重新进入队列。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        return new(taskId, "Pending", "同步任务已继续。");
    }
    public async Task<TaskMutationResult> CancelAsync(long taskId) {
        // Persist Cancelled before signaling the worker so MarkInterruptedAsync never races and flips it to Retrying.
        await UpdateTaskAsync(taskId, "Cancelled", "Cancelled", null, "用户取消", true);
        if (cancellations.TryGetValue(taskId, out CancellationTokenSource? source)) {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }
        await logs.EnqueueDetachedAsync(taskId, "Warning", "同步任务已由用户取消。");
        _ = amaneConfigSync?.RestorePendingSnapshotIfAnyAsync(CancellationToken.None);
        return new(taskId, "Cancelled", "同步任务已取消；已有有效数据未被覆盖。");
    }
    public async Task<MetadataSyncLaunchResult> RetryAsync(long taskId) {
        await using var connection = await OpenAsync();
        string? status = await ScalarTextAsync(connection, "SELECT Status FROM Tasks WHERE Id=$id AND TaskType='Sync'", ("$id", taskId));
        if (status is null) throw new KeyNotFoundException("同步任务不存在。");
        if (status is not ("Failed" or "Cancelled" or "NoResult" or "Blocked" or "CompletedWithErrors")) throw new InvalidOperationException("只有失败、部分失败、无结果、被阻断或已取消的同步任务可以重试。");
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Retrying',Stage='Retrying',RetryCount=RetryCount+1,ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,UpdatedAt=$at WHERE Id=$id", ("$at", Now()), ("$id", taskId));
        await logs.WriteAsync(taskId, "Info", "同步任务已进入重试队列。");
        TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        return new(taskId, "Retrying", "同步任务已进入重试队列。");
    }

    public async Task<MetadataCandidateSearchResult> SearchCandidatesAsync(long movieId, string? queryCode,
        string? source, CancellationToken cancellationToken = default)
    {
        SyncMovie movie = await EnsureStandardMovieForSyncAsync(movieId, cancellationToken);
        string? normalizedSource = NormalizeSource(source);
        if (!string.IsNullOrWhiteSpace(source) && normalizedSource is null)
            throw new ArgumentException("不支持的元数据源。");

        string effectiveQuery = !string.IsNullOrWhiteSpace(queryCode)
            ? queryCode.Trim()
            : (movieNumberExtractor?.Extract(movie.Code)?.NormalizedNumber ?? NormalizeSyncCode(movie.Code) ?? movie.Code ?? "").Trim();
        if (string.IsNullOrWhiteSpace(effectiveQuery))
            throw new ArgumentException("请输入要搜索的番号。");

        string? originalFileName = string.IsNullOrWhiteSpace(movie.PrimaryFile)
            ? null
            : CandidateNumberSuggester.ExtractBaseFileName(movie.PrimaryFile);
        IReadOnlyList<SuggestedCodeDto> suggestedCodes = CandidateNumberSuggester.Suggest(
            movie.Code, effectiveQuery, originalFileName);

        MetadataProviderContext context = (await ReadProviderContextAsync(cancellationToken)) with {
            PreferredSource = normalizedSource,
        };
        if (string.Equals(normalizedSource, "Amane", StringComparison.OrdinalIgnoreCase)) {
            if (!context.Amane.Enabled)
                return new(movieId, effectiveQuery, [], ["Amane 未启用，请先在「设置 → 插件」中启用。"],
                    originalFileName, suggestedCodes, false);
            return new(movieId, effectiveQuery, [], [], originalFileName, suggestedCodes, true);
        }

        bool hasSearchable = normalizedSource switch {
            "MetaTube" => context.MetaTube.Enabled,
            "JavBus" => context.JavBus.Enabled,
            _ => context.MetaTube.Enabled || context.JavBus.Enabled,
        };
        if (!hasSearchable) {
            string warning = context.Amane.Enabled && normalizedSource is null
                ? "MetaTube 与 JavBus 未启用；可直接点击「用 Amane 按此番号同步」发起异步同步。"
                : "当前未启用任何元数据源，请先在「设置 → 插件」中启用。";
            return new(movieId, effectiveQuery, [], [warning], originalFileName, suggestedCodes, context.Amane.Enabled);
        }

        IReadOnlyList<MetadataSearchResult> raw;
        IReadOnlyList<string> warnings;
        if (provider is CompositeMetadataProvider composite) {
            (raw, warnings) = await composite.SearchCandidatesAsync(effectiveQuery, context, cancellationToken);
        } else {
            raw = await RunProviderCallAsync(() => provider.SearchAsync(effectiveQuery, context, cancellationToken), cancellationToken);
            warnings = [];
        }

        string comparableQuery = JavBusCode.Normalize(effectiveQuery);
        MetadataCandidateDto[] candidates = raw
            .Where(item => !string.IsNullOrWhiteSpace(item.Provider) && !string.IsNullOrWhiteSpace(item.ExternalId))
            .Select(item => {
                string itemSource = !string.IsNullOrWhiteSpace(item.Source)
                    ? item.Source
                    : (normalizedSource ?? (item.Provider.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? "JavBus" : "MetaTube"));
                bool exact = JavBusCode.Normalize(item.Code).Equals(comparableQuery, StringComparison.OrdinalIgnoreCase)
                    || (movieNumberExtractor?.AreEquivalent(effectiveQuery, item.Code, item.ExternalId) ?? false);
                string? previewToken = coverPreviews?.Register(item.CoverUrl, itemSource);
                return new MetadataCandidateDto(itemSource, item.Provider, item.ExternalId, item.Code,
                    item.Title, item.ReleaseDate, item.CoverUrl, exact, previewToken);
            })
            .DistinctBy(item => $"{item.Source}\0{item.Provider}\0{item.ExternalId}", StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(item => item.ExactCodeMatch)
            .ThenBy(item => item.Source.Equals("MetaTube", StringComparison.OrdinalIgnoreCase) ? 0 : item.Source.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ToArray();
        return new(movieId, effectiveQuery, candidates, warnings, originalFileName, suggestedCodes, context.Amane.Enabled);
    }

    public async Task<MetadataSyncLaunchResult> EnqueueCandidateAsync(long movieId, ApplyMetadataCandidateCommand command,
        CancellationToken cancellationToken = default)
    {
        string normalizedSource = NormalizeSource(command.Source)
            ?? throw new ArgumentException("请指定有效的候选来源（MetaTube、JavBus 或 Amane）。");
        string selectedProvider = command.Provider?.Trim() ?? "";
        string selectedExternalId = command.ExternalId?.Trim() ?? "";
        string? selectedCode = string.IsNullOrWhiteSpace(command.Code) ? null : command.Code.Trim();
        if (normalizedSource.Equals("Amane", StringComparison.OrdinalIgnoreCase)) {
            selectedCode = AmaneApiClient.NormalizeNumber(!string.IsNullOrWhiteSpace(selectedCode) ? selectedCode : selectedExternalId);
            selectedProvider = "Amane";
            selectedExternalId = selectedCode;
        }
        if (string.IsNullOrWhiteSpace(selectedProvider) || string.IsNullOrWhiteSpace(selectedExternalId))
            throw new ArgumentException("候选元数据缺少 Provider 或 ExternalId。");

        await EnsureStandardMovieForSyncAsync(movieId, cancellationToken);
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: false);
        long existing = await ScalarLongAsync(connection, "SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=$movie AND Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')", transaction, ("$movie", movieId));
        if (existing > 0) return new(existing, "Pending", "该影片已有同步任务。", false);
        string payloadJson = JsonSerializer.Serialize(new {
            MovieId = movieId,
            Trigger = "ManualCandidate",
            Overwrite = command.Overwrite,
            Source = normalizedSource,
            SelectedProvider = selectedProvider,
            SelectedExternalId = selectedExternalId,
            SelectedCode = selectedCode,
        });
        long id = await InsertIdAsync(connection, transaction, """
            INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
            VALUES('Sync','Pending','Pending',$provider,0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();
            """, ("$provider", normalizedSource), ("$payload", payloadJson), ("$at", Now()), ("$movie", movieId));
        await transaction.CommitAsync(cancellationToken);
        TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        await logs.WriteAsync(id, "Info", $"已按用户选定候选创建同步任务：{normalizedSource}/{selectedProvider}（{selectedExternalId}）。", cancellationToken);
        return new(id, "Pending", "已按选定候选创建同步任务。", true);
    }

    private async Task<SyncMovie> EnsureStandardMovieForSyncAsync(long movieId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id,Code,Title,Description,ReleaseDate,DurationSeconds,NfoPath,UpdatedAt FROM Movies WHERE Id=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        SyncMovie? movie = null;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken)) {
            if (await reader.ReadAsync(cancellationToken)) {
                movie = new SyncMovie(reader.GetInt64(0), reader.IsDBNull(1) ? "" : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5), null,
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7));
            }
        }
        if (movie is null) throw new KeyNotFoundException("影片不存在。");
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        bool hasReadOnlySidecarColumn = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar");
        string nonStandardPrimaryPredicate = BuildNonStandardPrimaryMoviePredicate("$id", hasFolderColumn, excludeReadOnlySidecarFromBlock: hasReadOnlySidecarColumn);
        if (await ScalarLongAsync(connection, $"SELECT CASE WHEN ({nonStandardPrimaryPredicate}) THEN 1 ELSE 0 END", ("$id", movieId)) > 0)
            throw new InvalidOperationException("非标准媒体库影片不执行番号同步或 Provider 元数据同步；仅支持截图任务。");
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video'", ("$id", movieId)) == 0)
            throw new InvalidOperationException("当前影片没有主媒体关联，不能创建同步任务。");
        string? primaryFile = null;
        await using (var fileCmd = connection.CreateCommand()) {
            fileCmd.CommandText = "SELECT FilePath, FileName FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video' ORDER BY CASE WHEN COALESCE(ExistsState,'')<>'Missing' THEN 0 ELSE 1 END, Id LIMIT 1";
            fileCmd.Parameters.AddWithValueSafe("$id", movieId);
            await using var fileReader = await fileCmd.ExecuteReaderAsync(cancellationToken);
            if (await fileReader.ReadAsync(cancellationToken)) {
                string? filePath = fileReader.IsDBNull(0) ? null : fileReader.GetString(0);
                string? fileName = fileReader.IsDBNull(1) ? null : fileReader.GetString(1);
                primaryFile = !string.IsNullOrWhiteSpace(filePath) ? filePath : fileName;
            }
        }
        return movie with { PrimaryFile = primaryFile };
    }
    public async Task<MetadataSyncLaunchResult> EnqueueAsync(long movieId, string trigger, bool overwrite = false, string? source = null, IReadOnlyList<string>? targetFields = null, bool deepRetry = false) {
        await using var connection = await OpenAsync();
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$id", ("$id", movieId)) == 0) throw new KeyNotFoundException("影片不存在。");
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        bool hasReadOnlySidecarColumn = await HasColumnAsync(connection, "Libraries", "IsReadOnlySidecar");
        string nonStandardPrimaryPredicate = BuildNonStandardPrimaryMoviePredicate("$id", hasFolderColumn, excludeReadOnlySidecarFromBlock: hasReadOnlySidecarColumn && !IsAutomaticTrigger(trigger));
        if (await ScalarLongAsync(connection, $"SELECT CASE WHEN ({nonStandardPrimaryPredicate}) THEN 1 ELSE 0 END", ("$id", movieId)) > 0)
            throw new InvalidOperationException("非标准媒体库影片不执行番号同步或 Provider 元数据同步；仅支持截图任务。");
        if (await ScalarLongAsync(connection, "SELECT COUNT(*) FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video'", ("$id", movieId)) == 0)
            throw new InvalidOperationException("当前影片没有主媒体关联，不能创建同步任务。");
        if ((string.Equals(trigger, "FilteredRepair", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trigger, "Batch", StringComparison.OrdinalIgnoreCase))
            && await ScalarLongAsync(connection, "SELECT COUNT(*) FROM Movies WHERE Id=$id AND NULLIF(TRIM(COALESCE(Code,'')),'') IS NULL", ("$id", movieId)) > 0)
            return new(0, "Skipped", "该影片没有番号，未创建无法执行的同步任务。");
        if (!deepRetry && IsAutomaticTrigger(trigger) && autoSyncFailures is not null && await autoSyncFailures.ShouldSkipAsync(movieId))
            return new(0, "Skipped", "该影片已连续 3 次因相同番号或资源问题自动同步失败，已跳过；手动同步仍可执行。");
        await using var transaction = connection.BeginTransaction(deferred: false);
        long existing = await ScalarLongAsync(connection, "SELECT COALESCE(MAX(Id),0) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=$movie AND Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')", transaction, ("$movie", movieId));
        if (existing > 0) return new(existing, "Pending", "该影片已有同步任务。", false);
        long id = await InsertIdAsync(connection, transaction, """
            INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId)
            VALUES('Sync','Pending','Pending',$provider,0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();
            """, ("$provider", NormalizeSource(source) ?? "Auto"), ("$payload", JsonSerializer.Serialize(new { MovieId=movieId, Trigger=trigger, Overwrite=overwrite, Source=NormalizeSource(source), TargetFields=targetFields, DeepRetry=deepRetry })), ("$at", Now()), ("$movie", movieId));
        await transaction.CommitAsync();
        TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        await logs.WriteAsync(id, "Info", deepRetry ? $"同步任务已创建（{trigger}，全站深度重试）。" : $"同步任务已创建（{trigger}）。");
        return new(id, "Pending", deepRetry ? "全站深度重试任务已创建。" : "同步任务已创建。", true);
    }

    public async Task<SyncBatchLaunchResult> EnqueueBatchAsync(IReadOnlyList<long> movieIds, bool deepRetry = false) {
        long[] ids = movieIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length is 0 or > 10000) throw new ArgumentException("Select 1 to 10000 movies.");
        (int created, int reused, int skipped, List<long> taskIds, List<SyncBatchItemIssue> issues) =
            await EnqueueManyAsync(ids, deepRetry ? "ProblemDeepRetry" : "Batch", null, CancellationToken.None, deepRetry);
        int failed = issues.Count - skipped;
        return new(created, reused, skipped, failed, taskIds.Distinct().ToArray(), issues,
            $"新建 {created} 项，已有任务 {reused} 项，跳过 {skipped} 项，未创建 {failed} 项；任务完成后才会更新同步状态。");
    }

    private async Task<(int Created, int Reused, int Skipped, List<long> TaskIds, List<SyncBatchItemIssue> Issues)> EnqueueManyAsync(
        IReadOnlyList<long> ids, string trigger, IReadOnlyList<string>? targetFields, CancellationToken token, bool deepRetry = false)
    {
        int created = 0, reused = 0, skipped = 0;
        var taskIds = new List<long>(ids.Count);
        var batchCandidates = new List<(long LocalTaskId, long MovieId, string Code)>();
        var issues = new List<SyncBatchItemIssue>();
        var skippedAutoSyncIds = new HashSet<long>();
        if (!deepRetry && IsAutomaticTrigger(trigger) && autoSyncFailures is not null) {
            foreach (long id in ids) {
                token.ThrowIfCancellationRequested();
                if (await autoSyncFailures.ShouldSkipAsync(id, token))
                    skippedAutoSyncIds.Add(id);
            }
        }
        await using SqliteConnection connection = await OpenAsync();
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder", transaction);
        string nonStandardPrimaryPredicate = BuildNonStandardPrimaryMoviePredicate("m.Id", hasFolderColumn);
        // Load all validation facts in one query. The previous loop issued up to
        // five SELECTs per movie while holding the write transaction.
        var preloaded = new Dictionary<long, (string Code, bool NonStandard, bool HasPrimaryVideo, long ExistingTaskId)>(ids.Count);
        await using (SqliteCommand facts = connection.CreateCommand()) {
            facts.Transaction = transaction;
            facts.CommandText = $"""
                SELECT m.Id, COALESCE(m.Code, ''),
                       ({nonStandardPrimaryPredicate}),
                       EXISTS(SELECT 1 FROM MediaFiles WHERE MovieId=m.Id AND IsPrimary=1 AND MediaType='Video'),
                       COALESCE((SELECT MAX(Id) FROM Tasks WHERE TaskType='Sync' AND CurrentMovieId=m.Id
                           AND Status NOT IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')), 0)
                  FROM Movies m WHERE m.Id IN (SELECT value FROM json_each($ids))
                """;
            facts.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
            await using SqliteDataReader reader = await facts.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                preloaded[reader.GetInt64(0)] = (reader.GetString(1).Trim(), reader.GetInt64(2) > 0, reader.GetInt64(3) > 0, reader.GetInt64(4));
        }
        foreach (long movieId in ids) {
            token.ThrowIfCancellationRequested();
            try {
                if (!preloaded.TryGetValue(movieId, out var facts))
                    throw new KeyNotFoundException("影片不存在。");
                if (facts.NonStandard)
                    throw new InvalidOperationException("非标准媒体库影片不执行番号同步或 Provider 元数据同步；仅支持截图任务。");
                if (!facts.HasPrimaryVideo)
                    throw new InvalidOperationException("当前影片没有主媒体关联，不能创建同步任务。");
                if (string.IsNullOrWhiteSpace(facts.Code)) {
                    skipped++; issues.Add(new(movieId, "该影片没有番号，未创建无法执行的同步任务。"));
                    continue;
                }
                if (facts.ExistingTaskId > 0) { reused++; taskIds.Add(facts.ExistingTaskId); continue; }
                if (skippedAutoSyncIds.Contains(movieId)) {
                    skipped++; issues.Add(new(movieId, "该影片已连续 3 次因相同番号或资源问题自动同步失败，已跳过；手动同步仍可执行。"));
                    continue;
                }
                long taskId = await InsertIdAsync(connection, transaction, "INSERT INTO Tasks(TaskType,Status,Stage,Provider,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt,CurrentMovieId) VALUES('Sync','Pending','Pending',$provider,0,1,0,$payload,$at,$at,$movie); SELECT last_insert_rowid();", ("$provider", "Auto"), ("$payload", JsonSerializer.Serialize(new { MovieId=movieId, Trigger=trigger, Overwrite=false, Source=(string?)null, TargetFields=targetFields, DeepRetry=deepRetry })), ("$at", Now()), ("$movie", movieId));
                created++; taskIds.Add(taskId); batchCandidates.Add((taskId, movieId, facts.Code));
            } catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException) {
                issues.Add(new(movieId, error.Message));
            }
        }
        await transaction.CommitAsync(token);
        if (created > 0) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        // Log only newly created tasks (skipping reused) to avoid flooding TaskLogs on huge batches.
        foreach (var item in batchCandidates.Take(200))
            await logs.EnqueueDetachedAsync(item.LocalTaskId, "Info", deepRetry ? $"同步任务已创建（{trigger}，批量深度重试）。" : $"同步任务已创建（{trigger}，批量）。", token);
        // In deep-retry mode, Amane's global route/timeout expansion must take effect
        // inside ExecuteOneAsync before any scrape jobs are submitted to Amane.
        if (!deepRetry)
            _ = TryPrefetchAmaneBatchAsync(batchCandidates, CancellationToken.None);
        return (created, reused, skipped, taskIds, issues);
    }

    private async Task TryPrefetchAmaneBatchAsync(IReadOnlyList<(long LocalTaskId, long MovieId, string Code)> candidates, CancellationToken token)
    {
        if (candidates.Count == 0) return;
        try
        {
            MetadataProviderContext settings = await ReadProviderContextAsync(token);
            if (!settings.Amane.Enabled || string.IsNullOrWhiteSpace(settings.Amane.BaseUrl)) return;
            var validCandidates = new List<(long LocalTaskId, long MovieId, string Code)>(candidates.Count);
            foreach (var item in candidates) {
                try {
                    string? extracted = movieNumberExtractor?.Extract(item.Code)?.NormalizedNumber ?? NormalizeSyncCode(item.Code);
                    if (string.IsNullOrWhiteSpace(extracted)) continue;
                    string amaneCode = AmaneApiClient.NormalizeNumber(extracted);
                    if (!string.IsNullOrWhiteSpace(amaneCode))
                        validCandidates.Add((item.LocalTaskId, item.MovieId, amaneCode));
                } catch { /* Skip individual malformed code instead of aborting the entire batch chunk. */ }
            }
            if (validCandidates.Count == 0) return;
            using HttpClient client = httpClientFactory is not null
                && settings.NetworkSettings.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)
                ? httpClientFactory.CreateClient("Amane")
                : ProviderHttpClients.Create(settings.Amane.TimeoutSeconds,
                    ProviderHttpClients.ForEndpoint(settings.Amane.BaseUrl, settings.NetworkSettings));
            var api = new AmaneApiClient(client, settings.Amane.BaseUrl, settings.Amane.ApiToken);
            // Submit in 50-item chunks so Amane's remote queue stays responsive within the 35s worker budget.
            foreach (var chunk in validCandidates.Chunk(50))
            {
                IReadOnlyList<AmaneBatchSubmission> submitted = await api.SubmitScrapeBatchAsync(
                    chunk.Select(item => (item.Code, false)).ToArray(), token);
                await SaveAmaneRemoteTaskIdsBatchAsync(chunk, submitted, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            // The local tasks remain valid and fall back to the existing per-movie submission path.
            foreach (var item in candidates.Take(200))
                await logs.EnqueueDetachedAsync(item.LocalTaskId, "Warning", $"Amane 批量预提交未完成，将按单部任务继续：{error.Message}", CancellationToken.None);
        }
    }

    public async Task<SyncBatchProgress> ReadBatchProgressAsync(IReadOnlyList<long> taskIds, CancellationToken token) {
        long[] ids = taskIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length is 0 or > 10000) throw new ArgumentException("请选择 1 到 10000 个同步任务。");
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadOnly, token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status,COUNT(*) FROM Tasks WHERE TaskType='Sync' AND Id IN (SELECT value FROM json_each($ids)) GROUP BY Status";
        command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
        int active = 0, succeeded = 0, failed = 0;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) {
            int count = checked((int)reader.GetInt64(1));
            switch (reader.GetString(0)) {
                case "Completed": case "CompletedWithWarnings": succeeded += count; break;
                case "CompletedWithErrors": case "Failed": case "Blocked": case "NoResult": case "Cancelled": failed += count; break;
                default: active += count; break;
            }
        }
        int missing = ids.Length - active - succeeded - failed;
        failed += missing;
        return new(ids.Length, active, succeeded, failed);
    }

    public async Task<BatchTaskMutationResult> EnqueueLibraryAsync(long? libraryId = null, bool onlyUnscraped = false) {
        SyncBatchLaunchResult result = await EnqueueLibraryWithIdsAsync(libraryId, onlyUnscraped);
        return new(result.Count, result.Message);
    }

    public async Task<SyncBatchLaunchResult> EnqueueLibraryWithIdsAsync(long? libraryId = null, bool onlyUnscraped = false) {
        await using var connection = await OpenAsync();
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        if (libraryId.HasValue) {
            string? type = await ScalarTextAsync(connection, "SELECT LibraryType FROM Libraries WHERE Id=$id", ("$id", libraryId.Value));
            if (type is null) throw new KeyNotFoundException("Library does not exist.");
            bool isFolder = hasFolderColumn
                && await ScalarLongAsync(connection, "SELECT COALESCE(IsFolder,0) FROM Libraries WHERE Id=$id", ("$id", libraryId.Value)) == 1;
            if (isFolder || MediaLibraryType.Parse(type) != LibraryType.Standard)
                return new(0, 0, 0, 0, [], [], "非标准媒体库不创建元数据同步任务；仅支持截图任务。");
        }
        string standardFolderFilter = hasFolderColumn ? " AND COALESCE(l.IsFolder,0)=0" : string.Empty;
        await using var command = connection.CreateCommand();
        command.CommandText = libraryId.HasValue
            ? """
              SELECT DISTINCT m.Id
              FROM Movies m
              JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              WHERE f.LibraryId=$library AND COALESCE(f.ExistsState,'')<>'Missing' AND ($onlyUnscraped = 0 OR COALESCE(m.IsScraped,0)=0)
              ORDER BY m.Id
              """
            : $"""
              SELECT DISTINCT m.Id
              FROM Movies m
              JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              JOIN Libraries l ON l.Id=f.LibraryId AND l.LibraryType='Standard'{standardFolderFilter}
              WHERE COALESCE(f.ExistsState,'')<>'Missing' AND ($onlyUnscraped = 0 OR COALESCE(m.IsScraped,0)=0)
              ORDER BY m.Id
              """;
        if (libraryId.HasValue) command.Parameters.AddWithValueSafe("$library", libraryId.Value);
        command.Parameters.AddWithValueSafe("$onlyUnscraped", onlyUnscraped ? 1 : 0);
        var ids = new List<long>();
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync()) {
            while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        }
        if (ids.Count == 0)
            return new(0, 0, 0, 0, [], [], libraryId.HasValue ? "库中没有可同步的影片。" : "没有可同步的影片。");
        (int created, int reused, int skipped, List<long> taskIds, List<SyncBatchItemIssue> issues) =
            await EnqueueManyAsync(ids, "Library", null, CancellationToken.None);
        int failed = issues.Count - skipped;
        string scope = libraryId.HasValue ? $"库内 {ids.Count} 部影片" : $"全部 {ids.Count} 部影片";
        return new(ids.Count, reused, skipped, failed, taskIds, issues,
            $"{scope}：新建 {created} 项，已有任务 {reused} 项，跳过 {skipped} 项，未创建 {failed} 项；任务完成后才会更新同步状态。");
    }

    public async Task<FilteredMovieSyncPreview> PreviewFilteredAsync(FilteredMovieSyncCommand command, CancellationToken cancellationToken) {
        IReadOnlyList<long> ids = await ReadFilteredMovieIdsAsync(command);
        return new(ids.Count);
    }

    public async Task<FilteredMovieSyncResult> EnqueueFilteredAsync(FilteredMovieSyncCommand command, CancellationToken cancellationToken) {
        IReadOnlyList<long> ids = await ReadFilteredMovieIdsAsync(command);
        if (ids.Count == 0) return new(0, "当前筛选结果没有匹配影片，未创建同步任务。");
        (int created, int reused, int skipped, List<long> taskIds, List<SyncBatchItemIssue> issues) =
            await EnqueueManyAsync(ids, "FilteredRepair", command.TargetFields, cancellationToken);
        int failed = issues.Count - skipped;
        return new(created, $"筛选结果 {ids.Count} 部：新建 {created} 项，已有任务 {reused} 项，跳过 {skipped} 项，未创建 {failed} 项；任务完成后才会更新同步状态。",
            reused, skipped, failed, taskIds.Distinct().ToArray(), issues);
    }

    private async Task<IReadOnlyList<long>> ReadFilteredMovieIdsAsync(FilteredMovieSyncCommand command) {
        IReadOnlyList<long> candidates = await ProductReader.ReadAdvancedSearchMovieIdsAsync(databasePath, command.Query ?? "", command.ActorId, command.TagId,
            command.DirectorId, command.MovieTagId, command.CustomTagId, command.SeriesId, command.Favorite, command.Watched,
            Math.Clamp(command.RatingMin ?? 0, 0, 5), command.RatingFilter ?? "all", command.Metadata ?? "all",
            command.FileStatus ?? "all", command.MetadataStatus ?? "all", command.LibraryId, command.Sort ?? "newest",
            command.GenreId, command.StudioId, command.ImageStatus ?? "all", command.RecentDays, command.PlayedWithinDays);
        return await FilterStandardMovieIdsAsync(candidates);
    }

    private async Task<IReadOnlyList<long>> FilterStandardMovieIdsAsync(IReadOnlyList<long> candidates) {
        long[] ids = candidates.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0) return [];
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync();
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder");
        string folderCondition = hasFolderColumn ? " AND COALESCE(l.IsFolder,0)=0" : string.Empty;
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT DISTINCT f.MovieId
              FROM MediaFiles f
              JOIN Libraries l ON l.Id=f.LibraryId AND l.LibraryType='Standard'{folderCondition} AND l.IsEnabled=1
             WHERE f.MovieId IN (SELECT value FROM json_each($ids))
               AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
            """;
        command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
        var allowed = new HashSet<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) allowed.Add(reader.GetInt64(0));
        return ids.Where(allowed.Contains).ToArray();
    }

    private async Task ExecuteOneAsync(long taskId, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        var createdPaths = new List<string>();
        var partialFailures = new List<string>();
        bool automatic = false;
        long movieId = 0;
        IDisposable? deletePermit = null;
        try {
            (SyncMovie movie, SyncTaskPayload taskPayload) = await ReadMovieAndPayloadAsync(taskId, cancellationToken);
            if (taskPayload.IsImageRepair) {
                await RunImageRepairAsync(taskId, settings, cancellationToken);
                return;
            }
            movieId = movie.Id;
            automatic = taskPayload.Automatic;
            bool deepRetry = taskPayload.DeepRetry;
            if (!deepRetry && automatic && autoSyncFailures is not null) {
                if (await autoSyncFailures.ShouldSkipAsync(movie.Id, cancellationToken)) {
                    await FinishWithoutWriteAsync(taskId, "Blocked", "已跳过重复资源失败的自动同步",
                        "该影片已连续 3 次因相同番号或资源问题自动同步失败；手动同步仍可执行。");
                    await EnqueueAutoScreenshotAfterSyncAsync(movieId, automatic, CancellationToken.None);
                    return;
                }
                await autoSyncFailures.RecordAutomaticAttemptAsync(movie.Id, cancellationToken);
            }
            bool overwrite = taskPayload.Overwrite;
            HashSet<string>? targets = taskPayload.TargetFields;
            bool isManualCandidate = taskPayload.IsManualCandidate;
            MovieNumberExtractionResult? extraction = isManualCandidate ? null : movieNumberExtractor?.Extract(movie.Code);
            string? normalizedCode = isManualCandidate
                ? (!string.IsNullOrWhiteSpace(taskPayload.SelectedCode) ? taskPayload.SelectedCode.Trim() : movie.Code?.Trim())
                : (extraction?.NormalizedNumber ?? NormalizeSyncCode(movie.Code));
            bool forceUpdateCode = isManualCandidate && !string.IsNullOrWhiteSpace(taskPayload.SelectedCode);
            if (!isManualCandidate && !string.IsNullOrWhiteSpace(extraction?.NormalizedNumber)
                && extraction.Confidence < movieNumberExtractor!.MinimumAutoSyncConfidence)
                throw new MetadataProviderBlockedException($"番号识别置信度 {extraction.Confidence:0.00} 低于自动同步阈值 {movieNumberExtractor.MinimumAutoSyncConfidence:0.00}。");
            if (string.IsNullOrWhiteSpace(normalizedCode))
                throw new MetadataProviderBlockedException("影片没有可用于同步的番号。");
            movie = movie with { Code = normalizedCode };
            if (extraction is not null)
                await logs.EnqueueDetachedAsync(taskId, "Info", $"影片番号识别：原始文件名：{extraction.OriginalFileName}；匹配规则：{extraction.MatchedRule ?? "无"}；识别结果：{extraction.DetectedNumber ?? "无"}；标准番号：{extraction.NormalizedNumber ?? "无"}；置信度：{extraction.Confidence:0.00}；分集：{extraction.PartIndex?.ToString() ?? "无"}", cancellationToken);
            await StageAsync(taskId, "Preparing", 8, deepRetry ? $"深度准备影片 {movie.Code}" : $"准备影片 {movie.Code}", cancellationToken);

            (HashSet<string>? enabledHealthSet, HashSet<string>? missingFieldsHint, HashSet<string>? allMissingCatalogFields) =
                await ReadEnabledHealthAndMissingFieldsAsync(movie, targets, overwrite, cancellationToken);

            var diagnosticHints = new ConcurrentQueue<string>();
            MetadataCompletion? completion = null;
            settings = settings with {
                PreferredSource = taskPayload.Source,
                CurrentMoviePath = movie.PrimaryFile,
                RequestedFields = targets,
                EnabledHealthFields = enabledHealthSet,
                MissingFieldsHint = missingFieldsHint,
                ForceRefresh = overwrite || deepRetry,
                DeepRetry = deepRetry,
                AllowIncompleteCacheBypass = !taskPayload.Automatic,
                Completion = value => completion = value,
                RecordDiagnosticHint = hint => { if (!string.IsNullOrWhiteSpace(hint)) diagnosticHints.Enqueue(hint); },
                ProviderLog = (source, message, token) => logs.EnqueueDetachedAsync(taskId, "Info", $"【{source}】{message}", token),
                ProviderDebugLog = (source, message, token) => logs.EnqueueDetachedAsync(taskId, "Debug", $"【{source}】{message}", token),
                ProviderFailure = diagnostics.ReportRuntimeFailureAsync,
                ProviderSuccess = diagnostics.ReportRuntimeSuccessAsync,
                ReadAmaneRemoteTaskId = (code, token) => ReadAmaneRemoteTaskIdAsync(taskId, code, token),
                SaveAmaneRemoteTaskId = (code, remoteTaskId, token) => SaveAmaneRemoteTaskIdAsync(taskId, code, remoteTaskId, token),
                ClearAmaneRemoteTaskId = token => ClearAmaneRemoteTaskIdAsync(taskId, token),
            };
            MetadataProviderContext configuredSettings = settings;
            var skippedSources = new List<string>();
            if (!isManualCandidate) {
                settings = await diagnostics.FilterMovieProvidersAsync(settings, cancellationToken);
                bool selected(string name) => string.IsNullOrWhiteSpace(configuredSettings.PreferredSource)
                    || configuredSettings.PreferredSource.Equals(name, StringComparison.OrdinalIgnoreCase);
                if (selected("Amane") && configuredSettings.Amane.Enabled && !settings.Amane.Enabled) skippedSources.Add("Amane");
                if (selected("MetaTube") && configuredSettings.MetaTube.Enabled && !settings.MetaTube.Enabled) skippedSources.Add("MetaTube");
                if (selected("Javinizer") && configuredSettings.Javinizer.Enabled && !settings.Javinizer.Enabled) skippedSources.Add("Javinizer");
                if (selected("JavBus") && configuredSettings.JavBus.Enabled && !settings.JavBus.Enabled) skippedSources.Add("JavBus");
                if (skippedSources.Count > 0)
                    await logs.EnqueueDetachedAsync(taskId, "Warning", $"已配置来源 {string.Join("、", skippedSources)} 未通过当前健康或路径检查，本次不会把剩余来源查空认定为全部来源无结果。", cancellationToken);
            }
            async Task<ProviderMetadata> ResolveCandidateMetadataAsync(MetadataProviderContext callSettings)
            {
                IReadOnlyList<MetadataSearchResult> results;
                if (isManualCandidate) {
                    await StageAsync(taskId, "FetchingMetadata", 22, $"按选定候选拉取详情：{taskPayload.Source}/{taskPayload.SelectedProvider}", cancellationToken);
                    string candidateCode = !string.IsNullOrWhiteSpace(taskPayload.SelectedCode) ? taskPayload.SelectedCode! : movie.Code;
                    results = [new MetadataSearchResult(taskPayload.SelectedProvider!, taskPayload.SelectedExternalId!, candidateCode, null, Source: taskPayload.Source)];
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"按用户选定候选拉取详情：来源={taskPayload.Source}/{taskPayload.SelectedProvider}；外部编号={taskPayload.SelectedExternalId}", cancellationToken);
                } else {
                    await StageAsync(taskId, "FetchingMetadata", callSettings.DeepRetry ? 32 : 22,
                        $"{callSettings.PreferredSource ?? "自动数据源"} {(callSettings.DeepRetry ? "全站深度搜索" : "搜索")}：{movie.Code}", cancellationToken);
                    results = provider is CompositeMetadataProvider
                        ? await provider.SearchAsync(movie.Code, callSettings, cancellationToken)
                        : await RunProviderCallAsync(() => provider.SearchAsync(movie.Code, callSettings, cancellationToken), cancellationToken);
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"数据源搜索完成：找到 {results.Count} 个候选结果。", cancellationToken);
                }
                if (results.Count == 0) {
                    if (skippedSources.Count > 0)
                        throw new MetadataProviderBlockedException($"已配置来源 {string.Join("、", skippedSources)} 未完成核查，不能认定 {movie.Code} 在全部来源均无结果。");
                    string hintSuffix = diagnosticHints.IsEmpty ? "" : $"；诊断：{string.Join("；", diagnosticHints.Distinct(StringComparer.Ordinal))}";
                    throw new MetadataNoResultException($"{callSettings.PreferredSource ?? "元数据源"} 未找到 {movie.Code} 的结果{hintSuffix}。");
                }
                var attemptErrors = new List<string>();
                bool detailRequestFailed = false;
                foreach (MetadataSearchResult candidateResult in results) {
                    await SetProviderAsync(taskId, candidateResult.Provider, cancellationToken);
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"请求数据源详情：数据源={candidateResult.Provider}；外部编号={candidateResult.ExternalId}", cancellationToken);
                    try {
                        ProviderMetadata? candidate = provider is CompositeMetadataProvider
                            ? await provider.GetMetadataAsync(candidateResult, callSettings, cancellationToken)
                            : await RunProviderCallAsync(() => provider.GetMetadataAsync(candidateResult, callSettings, cancellationToken), cancellationToken);
                        if (candidate is null) {
                            attemptErrors.Add($"{candidateResult.Provider}: empty metadata");
                            await logs.EnqueueDetachedAsync(taskId, "Warning", $"{candidateResult.Provider} 返回结果缺少可用元数据，继续尝试下一个候选。", cancellationToken);
                            continue;
                        }
                        if (!isManualCandidate && !(movieNumberExtractor?.AreEquivalent(movie.Code, candidate.Code, candidate.ExternalId)
                            ?? Comparable(candidate.Code).Equals(Comparable(movie.Code), StringComparison.OrdinalIgnoreCase))) {
                            attemptErrors.Add($"{candidateResult.Provider}: expected {movie.Code}, got {candidate.Code}");
                            await logs.EnqueueDetachedAsync(taskId, "Warning", $"{candidateResult.Provider} 结果番号不匹配：期望 {movie.Code}，实际 {candidate.Code}，继续尝试下一个候选。", cancellationToken);
                            continue;
                        }
                        return candidate;
                    } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                        detailRequestFailed = true;
                        attemptErrors.Add($"{candidateResult.Provider}: {error.Message}");
                        await logs.EnqueueDetachedAsync(taskId, "Warning", $"{candidateResult.Provider} 详情获取失败，继续尝试下一个候选：{error.Message}", cancellationToken);
                    }
                }
                string attempts = string.Join(" | ", attemptErrors);
                string errHintSuffix = diagnosticHints.IsEmpty ? "" : $" 诊断：{string.Join("；", diagnosticHints.Distinct(StringComparer.Ordinal))}。";
                if (detailRequestFailed)
                    throw new HttpRequestException($"部分来源的详情请求失败，尚不能认定 {movie.Code} 在全部来源均无结果。尝试记录：{attempts}{errHintSuffix}");
                if (skippedSources.Count > 0)
                    throw new MetadataProviderBlockedException($"已配置来源 {string.Join("、", skippedSources)} 未完成核查，不能认定 {movie.Code} 在全部来源均无结果。尝试记录：{attempts}{errHintSuffix}");
                throw new MetadataNoResultException($"{callSettings.PreferredSource ?? "元数据源"} 未找到 {movie.Code} 的可用详情。尝试记录：{attempts}{errHintSuffix}");
            }

            ProviderMetadata? metadata = null;
            bool useAmaneDeepScope = deepRetry
                && !isManualCandidate
                && amaneConfigSync is not null
                && settings.Amane.Enabled
                && (string.IsNullOrWhiteSpace(settings.PreferredSource) || settings.PreferredSource.Equals("Amane", StringComparison.OrdinalIgnoreCase));

            if (deepRetry && !isManualCandidate) {
                // Stage 1: Fast gap-fill reusing Amane cache and default routes before expanding to all sites.
                ProviderMetadata? stage1Metadata = null;
                try {
                    MetadataProviderContext stage1Settings = settings with {
                        ForceRefresh = overwrite,
                        DeepRetry = false,
                    };
                    stage1Metadata = await ResolveCandidateMetadataAsync(stage1Settings);
                } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"【两段式深度同步】第一阶段常规查找未完成（{error.Message}），准备升级至全站深度检索。", cancellationToken);
                }

                IReadOnlyList<string>? enabledHealthFields = enabledHealthSet?.ToArray();
                if (Stage1SatisfiesDeepTargets(stage1Metadata, movie, targets, overwrite, enabledHealthFields)) {
                    metadata = stage1Metadata;
                    await logs.EnqueueDetachedAsync(taskId, "Info", "【两段式深度同步】常规缓存/基础路由已补齐目标字段，跳过全站深度扩展。", cancellationToken);
                } else {
                    HashSet<string>? stage2BaseHints = missingFieldsHint is { Count: > 0 }
                        ? missingFieldsHint
                        : allMissingCatalogFields;
                    HashSet<string>? stage2MissingHint = stage2BaseHints is not null
                        ? new HashSet<string>(stage2BaseHints, StringComparer.OrdinalIgnoreCase)
                        : null;
                    if (stage2MissingHint is not null && !overwrite && stage1Metadata is not null) {
                        stage2MissingHint.RemoveWhere(field => MetadataProviderCapabilities.Satisfies(stage1Metadata, new HashSet<string>([field], StringComparer.OrdinalIgnoreCase)));
                    }
                    await logs.EnqueueDetachedAsync(taskId, "Info",
                        stage1Metadata is null
                            ? "【两段式深度同步】第一阶段未命中有效元数据，升级至全站深度检索（开启全站路由 + fc2club 限速）。"
                            : "【两段式深度同步】第一阶段仍缺少部分目标字段，升级至全站深度检索（开启全站路由 + fc2club 限速）。",
                        cancellationToken);
                    await ClearAmaneRemoteTaskIdAsync(taskId, cancellationToken);
                    await using IAsyncDisposable? amaneDeepScope = useAmaneDeepScope
                        ? await amaneConfigSync!.EnterDeepSyncAsync(settings.Amane, settings.NetworkSettings,
                            (msg, ct) => logs.EnqueueDetachedAsync(taskId, "Info", $"【Amane 深度模式】{msg}", ct), cancellationToken)
                        : null;
                    try {
                        ProviderMetadata stage2Metadata = await ResolveCandidateMetadataAsync(settings with {
                            ForceRefresh = true,
                            DeepRetry = true,
                            MissingFieldsHint = stage2MissingHint,
                        });
                        metadata = stage1Metadata is not null ? MergeStageMetadata(stage2Metadata, stage1Metadata) : stage2Metadata;
                    } catch (Exception error) when (stage1Metadata is not null && (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)) {
                        metadata = stage1Metadata;
                        await logs.EnqueueDetachedAsync(taskId, "Warning", $"【两段式深度同步】全站深度检索未获更完整结果（{error.Message}），保留第一阶段已获取数据继续合并。", cancellationToken);
                    }
                }
            } else {
                metadata = await ResolveCandidateMetadataAsync(settings);
            }
            if (metadata is null)
                throw new MetadataNoResultException($"{settings.PreferredSource ?? "元数据源"} 未找到 {movie.Code} 的可用详情。");
            completion ??= new MetadataCompletion(false,
                MetadataCompletenessPolicy.MissingFields(metadata, movie.PrimaryFile), [], [], "单一来源查询完成");
            (string scrapeStatus, string? scrapeStatusNote) = ResolveScrapeStatus(metadata, completion, targets, skippedSources, movie.PrimaryFile);
            if (!string.Equals(scrapeStatus, "complete", StringComparison.OrdinalIgnoreCase))
                await logs.EnqueueDetachedAsync(taskId, "Warning", scrapeStatusNote ?? "部分来源未查完，本片标记为部分完成，后续可继续补全。", cancellationToken);
            bool originalTargetsAllowsNfo = targets is null || targets.Contains("NFO");
            if (!overwrite && deepRetry) {
                HashSet<string>? missingCatalog = allMissingCatalogFields;
                if (missingCatalog is null) {
                    (_, _, missingCatalog) = await ReadEnabledHealthAndMissingFieldsAsync(movie, null, overwrite: false, cancellationToken);
                }
                var gapTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (missingCatalog is not null) {
                    foreach (string f in missingCatalog) {
                        if (string.Equals(f, "Genres", StringComparison.OrdinalIgnoreCase)) gapTargets.Add("Tags");
                        else if (string.Equals(f, "Publisher", StringComparison.OrdinalIgnoreCase)) gapTargets.Add("Studio");
                        else gapTargets.Add(f);
                    }
                    if (gapTargets.Contains("Title")) gapTargets.Add("OriginalTitle");
                }
                if (targets is { Count: > 0 }) {
                    gapTargets.IntersectWith(targets);
                }
                targets = gapTargets;
            }
            if (targets is not null) {
                metadata = RestrictToTargets(metadata, movie, targets);
                await logs.EnqueueDetachedAsync(taskId, "Info",
                    targets.Count > 0 ? $"定向补缺字段：{string.Join("、", targets.Order())}" : "当前影片目标字段均已存在或已锁定，不重复补充。",
                    cancellationToken);
            }
            await logs.EnqueueDetachedAsync(taskId, "Info",
                $"元数据解析完成：标题={(string.IsNullOrWhiteSpace(metadata.Title) ? 0 : 1)}；演员={metadata.Actors.Count}；厂商={(string.IsNullOrWhiteSpace(metadata.Studio) && string.IsNullOrWhiteSpace(metadata.Publisher) ? 0 : 1)}；导演={(string.IsNullOrWhiteSpace(metadata.Director) ? 0 : 1)}；系列={(string.IsNullOrWhiteSpace(metadata.Series) ? 0 : 1)}；评分={(metadata.Rating is > 0 ? metadata.Rating.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "无")}；标签={metadata.Genres.Count}；图片={metadata.Images.Count}",
                cancellationToken);

            deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movie.Id, [movie.PrimaryFile, movie.NfoPath], cancellationToken);
            try {
                string resolvedCodeForFolder = !string.IsNullOrWhiteSpace(metadata.Code) ? metadata.Code : movie.Code;
                AutoPerMovieFolderResult autoFolder = await StorageLayoutMigrationService.TryEnsureDedicatedMovieFolderForSyncAsync(
                    databasePath, pathResolver, movie.Id, resolvedCodeForFolder, cancellationToken);
                if (autoFolder.Moved) {
                    movie = movie with {
                        PrimaryFile = autoFolder.NewPrimaryVideoPath ?? movie.PrimaryFile,
                        NfoPath = autoFolder.NewNfoPath ?? movie.NfoPath,
                    };
                    await logs.EnqueueDetachedAsync(taskId, "Info",
                        $"已自动归入一部一目录：{Path.GetFileName(autoFolder.TargetDirectory)}/", cancellationToken);
                } else if (!string.IsNullOrWhiteSpace(autoFolder.SkipReason)) {
                    await logs.EnqueueDetachedAsync(taskId, "Warning", autoFolder.SkipReason, cancellationToken);
                }
            } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                await logs.EnqueueDetachedAsync(taskId, "Warning", $"自动归入一部一目录跳过：{error.Message}", cancellationToken);
            }
            IReadOnlyList<SavedImage> savedImages = [];
            if (targets is null || targets.Overlaps(["Poster", "Fanart", "Preview"])) {
                IReadOnlyList<MetadataImage> candidates = await provider.GetImagesAsync(metadata, cancellationToken);
                MetadataImage[] enabledImages = candidates.Where(image =>
                    settings.DownloadImages(ImageSourceName(image, metadata.Provider))).ToArray();
                ImageDownloadFailure[] disabledImages = candidates.Where(image =>
                        !settings.DownloadImages(ImageSourceName(image, metadata.Provider)))
                    .Select(image => new ImageDownloadFailure(MediaStoragePathResolver.NormalizeResourceType(image.Type),
                        ImageSourceName(image, metadata.Provider), image.Url, false,
                        new InvalidOperationException("该来源的图片下载已关闭。"))).ToArray();
                await StageAsync(taskId, "DownloadingImages", 48, $"下载图片（{enabledImages.Length} 项；来源关闭 {disabledImages.Length} 项）", cancellationToken);
                try {
                    long lastProgressTicks = Stopwatch.GetTimestamp();
                    ImageDownloadBatchResult download = await images.DownloadBatchAsync(pathResolver, new(movie.Id, movie.Code, movie.Title),
                        enabledImages, settings.TimeoutSeconds(metadata.Provider), overwrite, cancellationToken,
                        optionsForImage: image => ImageOptionsForSource(settings, ImageSourceName(image, metadata.Provider)),
                        network: settings.NetworkSettings,
                        progress: async (completed, total) => {
                            long now = Stopwatch.GetTimestamp();
                            long prev = Volatile.Read(ref lastProgressTicks);
                            bool elapsed = Stopwatch.GetElapsedTime(prev, now) >= TimeSpan.FromSeconds(2.5);
                            if (completed == total || (elapsed && Interlocked.CompareExchange(ref lastProgressTicks, now, prev) == prev))
                                await StageAsync(taskId, "DownloadingImages", 48 + (20d * completed / Math.Max(1, total)),
                                    $"下载图片（{completed}/{total}）", cancellationToken);
                        });
                    var allSaved = download.Images.ToList();
                    var missingAddresses = new List<ImageDownloadFailure>();
                    string[] addresslessTypes = new[] { "Poster", "Fanart" }.Where(type =>
                            (targets is null || targets.Contains(type))
                            && !allSaved.Any(image => image.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                            && !download.Failures.Concat(disabledImages).Any(failure =>
                                MediaStoragePathResolver.NormalizeResourceType(failure.Type).Equals(type, StringComparison.OrdinalIgnoreCase)))
                        .ToArray();
                    if (addresslessTypes.Length > 0) {
                        var storage = await pathResolver.GetSettingsAsync(cancellationToken);
                        var assets = new ImageWorkflowService(databasePath, storage.RootPath, pathResolver);
                        string[] physicallyMissing = await assets.MissingRepairImagesAsync(movie.Id, cancellationToken);
                        missingAddresses.AddRange(addresslessTypes.Where(type => physicallyMissing.Contains(type, StringComparer.OrdinalIgnoreCase))
                            .Select(type => new ImageDownloadFailure(type, metadata.Provider, string.Empty, false,
                                new InvalidOperationException("当前来源未提供图片地址。"))));
                    }
                    var originalFailures = download.Failures.Concat(disabledImages).Concat(missingAddresses).ToArray();
                    var allFailures = originalFailures.ToList();
                    IReadOnlySet<string> recoveredTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (originalFailures.Length > 0) {
                        string fallbackAction = provider is IImageFallbackProvider && string.IsNullOrWhiteSpace(settings.PreferredSource)
                            ? "开始检查其他已启用来源" : "当前任务未启用跨来源图片回退";
                        await logs.EnqueueDetachedAsync(taskId, "Warning", $"图片地址缺失、请求失败或下载已关闭；{fallbackAction}：{ImageFailureSummary(originalFailures)}", cancellationToken);
                        var fallbackResult = await TryAlternateImagesAsync(taskId, movie, settings, originalFailures, cancellationToken, metadata.FallbackImages);
                        recoveredTypes = fallbackResult.RecoveredTypes;
                        allSaved.AddRange(fallbackResult.Images);
                        allFailures.AddRange(fallbackResult.Failures);
                        if (recoveredTypes.Count > 0)
                            await logs.EnqueueDetachedAsync(taskId, "Info", $"备用来源已补齐：{string.Join("、", recoveredTypes)}。", cancellationToken);
                    }
                    savedImages = allSaved;
                    createdPaths.AddRange(savedImages.Where(value => value.Created).Select(value => value.Path));
                    if (allFailures.Count > 0) {
                        foreach (ImageDownloadFailure failure in allFailures.Where(failure => !string.IsNullOrWhiteSpace(failure.Url)))
                            await logs.EnqueueDetachedAsync(taskId, "Warning", ImageDownloadService.FormatFailureEvidence(failure), cancellationToken);
                        var originalCounts = originalFailures.GroupBy(value => MediaStoragePathResolver.NormalizeResourceType(value.Type), StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
                        var availableCoreImages = allSaved.Where(image => image.Type is "Poster" or "Fanart")
                            .Select(image => image.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        ImageDownloadFailure[] unresolved = allFailures.Where(failure => {
                            string type = MediaStoragePathResolver.NormalizeResourceType(failure.Type);
                            if ((type is "Poster" or "Fanart") && availableCoreImages.Contains(type)) return false;
                            return !recoveredTypes.Contains(type) || originalCounts.GetValueOrDefault(type) > 1;
                        }).ToArray();
                        if (unresolved.Length > 0) {
                            string imageFailureSummary = ImageFailureSummary(unresolved);
                            partialFailures.Add($"图片来源/下载未完成: {imageFailureSummary}");
                            await logs.EnqueueDetachedAsync(taskId, "Warning", $"部分图片来源不可用，已保留有效图片并继续同步：{imageFailureSummary}", cancellationToken);
                        }
                    }
                } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    partialFailures.Add($"图片写入失败: {error.Message}");
                    await logs.EnqueueDetachedAsync(taskId, "Warning", $"图片写入失败，元数据合并将继续执行：{error.Message}", cancellationToken);
                }
            }
            string? nfoPath = null;
            if (settings.MetaTube.WriteNfo && originalTargetsAllowsNfo) {
                await StageAsync(taskId, "WritingNfo", 68, "生成 NFO（已有文件不会覆盖）", cancellationToken);
                try {
                    (nfoPath, bool created) = targets is not null && targets.SetEquals(["NFO"])
                        ? await nfo.WriteFromDatabaseToStorageAsync(movie.Id, cancellationToken)
                        : await nfo.WriteAsync(movie, metadata, cancellationToken);
                    if (created && nfoPath is not null) createdPaths.Add(nfoPath);
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"NFO 写入完成：{nfoPath ?? "已跳过"}", cancellationToken);
                } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    partialFailures.Add($"NFO 写入失败: {error.Message}");
                    await logs.EnqueueDetachedAsync(taskId, "Warning", $"NFO 写入失败，元数据合并将继续执行：{error.Message}", cancellationToken);
                }
            }
            await StageAsync(taskId, "WritingMetadata", 82, overwrite ? "覆盖同步元数据" : "非破坏合并元数据", cancellationToken);
            // File/NFO steps above may legitimately update the movie timestamp as
            // part of this same worker. Capture the current value immediately
            // before handing the result to the serialized writer so only changes
            // made while the result was waiting can be treated as stale.
            string? currentUpdatedAt = await ReadUpdatedAtAsync(movie.Id, cancellationToken);
            SyncMovie writeMovie = movie with { BaseUpdatedAt = currentUpdatedAt };
            string summary = await ApplyLocalMetadataAsync(taskId, writeMovie, metadata,
                new(savedImages, nfoPath, createdPaths), overwrite, cancellationToken, forceUpdateCode,
                scrapeStatus);
            if (summary.StartsWith("后台结果已过期", StringComparison.Ordinal)) {
                await SafeDeleteAsync(createdPaths);
                await logs.EnqueueDetachedAsync(taskId, "Warning", summary, cancellationToken);
                await FinishWithoutWriteAsync(taskId, "Blocked", "后台结果已过期，已保留最新数据", summary);
                await EnqueueAutoScreenshotAfterSyncAsync(movieId, automatic, CancellationToken.None);
                return;
            }
            await logs.EnqueueDetachedAsync(taskId, "Info", $"数据库合并：{summary}", cancellationToken);
            await logs.EnqueueDetachedAsync(taskId, "Info", "数据库合并成功。", cancellationToken);
            if (savedImages.Any(x => x.Created)) {
                try {
                    MediaStorageSettingsDto storageForCache = await pathResolver.GetSettingsAsync(cancellationToken);
                    await new ImageWorkflowService(databasePath, storageForCache.RootPath, pathResolver)
                        .InvalidateMovieCacheAsync(movie.Id, cancellationToken);
                } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch { }
            }
            await ImportMovieActorImagesBestEffortAsync(taskId, metadata, settings, targets, cancellationToken);
            health?.Invalidate();
            SmartOrganizationReader.Invalidate(databasePath);
            await CompleteAsync(taskId, summary, partialFailures, overwrite, cancellationToken, scrapeStatusNote);
            await SelectCoverFallbackAsync(movie.Id, automatic, cancellationToken);
            await EnqueueAutoScreenshotAfterSyncAsync(movie.Id, automatic, cancellationToken);
            if (automatic && autoSyncFailures is not null)
                await autoSyncFailures.RecordSuccessfulAutomaticSyncAsync(movie.Id, cancellationToken);
        } catch (OperationCanceledException) {
            await SafeDeleteAsync(createdPaths);
            await MarkInterruptedAsync(taskId);
        } catch (MetadataProviderBlockedException error) {
            await SafeDeleteAsync(createdPaths);
            await FinishWithoutWriteAsync(taskId, "Blocked", "同步被 Provider 可用性检查阻断", error.Message);
            await SelectCoverFallbackAsync(movieId, automatic, CancellationToken.None);
            await EnqueueAutoScreenshotAfterSyncAsync(movieId, automatic, CancellationToken.None);
            if (automatic && movieId > 0 && autoSyncFailures is not null && IsInvalidNumberFailure(error))
                await autoSyncFailures.RecordResourceFailureAsync(movieId, "InvalidNumber", error.Message, cancellationToken);
        } catch (MetadataFieldUnsupportedException error) {
            await SafeDeleteAsync(createdPaths);
            await FinishWithoutWriteAsync(taskId, "NoResult", "当前来源不支持所请求字段", error.Message);
            await SelectCoverFallbackAsync(movieId, automatic, CancellationToken.None);
            await EnqueueAutoScreenshotAfterSyncAsync(movieId, automatic, CancellationToken.None);
        } catch (MetadataNoResultException error) {
            await SafeDeleteAsync(createdPaths);
            await FinishWithoutWriteAsync(taskId, "NoResult", "Provider 没有返回匹配结果", error.Message);
            await SelectCoverFallbackAsync(movieId, automatic, CancellationToken.None);
            await EnqueueAutoScreenshotAfterSyncAsync(movieId, automatic, CancellationToken.None);
            if (automatic && movieId > 0 && autoSyncFailures is not null && error.StableResourceFailure)
                await autoSyncFailures.RecordResourceFailureAsync(movieId, "ProviderNoResult", error.Message, cancellationToken);
        } catch (Exception error) {
            await SafeDeleteAsync(createdPaths);
            await FailAsync(taskId, error);
            await SelectCoverFallbackAsync(movieId, automatic, CancellationToken.None);
            await EnqueueAutoScreenshotAfterSyncAsync(movieId, automatic, CancellationToken.None);
        } finally { deletePermit?.Dispose(); }
    }

    private async Task<T> RunProviderCallAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        using IDisposable lease = await gates.Provider.EnterAsync(cancellationToken);
        return await operation();
    }

    private async Task<string> ApplyLocalMetadataAsync(long taskId, SyncMovie movie, ProviderMetadata metadata,
        PreparedFiles assets, bool overwrite, CancellationToken cancellationToken, bool forceUpdateCode = false,
        string scrapeStatus = "complete")
    {
        string? placeholderTitle = MetadataTitlePolicy.IsPlaceholderTitle(movie.Title, movie.Code, movie.PrimaryFile)
            ? movie.Title
            : null;
        if (adaptiveConcurrency is null)
            return buffer is null
                ? await writer.ApplyAsync(taskId, movie, metadata, assets, overwrite, cancellationToken, forceUpdateCode: forceUpdateCode, scrapeStatus: scrapeStatus, placeholderTitle: placeholderTitle)
                : await buffer.EnqueueAndWaitAsync(new BufferedMetadataResult(
                    taskId, movie, metadata, assets, overwrite, movie.BaseUpdatedAt ?? string.Empty, forceUpdateCode, scrapeStatus, placeholderTitle), cancellationToken);
        using IDisposable lease = await adaptiveConcurrency.EnterAsync(MetadataConcurrencyLane.LocalMetadataParse, cancellationToken);
        try
        {
            string result = buffer is null
                ? await writer.ApplyAsync(taskId, movie, metadata, assets, overwrite, cancellationToken, forceUpdateCode: forceUpdateCode, scrapeStatus: scrapeStatus, placeholderTitle: placeholderTitle)
                : await buffer.EnqueueAndWaitAsync(new BufferedMetadataResult(
                    taskId, movie, metadata, assets, overwrite, movie.BaseUpdatedAt ?? string.Empty, forceUpdateCode, scrapeStatus, placeholderTitle), cancellationToken);
            adaptiveConcurrency.ReportSuccess(MetadataConcurrencyLane.LocalMetadataParse);
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            adaptiveConcurrency.ReportFailure(MetadataConcurrencyLane.LocalMetadataParse);
            throw;
        }
    }

    private async Task ImportMovieActorImagesBestEffortAsync(long taskId, ProviderMetadata metadata,
        MetadataProviderContext settings, HashSet<string>? targets, CancellationToken cancellationToken)
    {
        if (actorImageImporter is null || metadata.ActorImages is not { Count: > 0 }) return;
        if (targets is not null && !targets.Contains("Actors")) return;
        string defaultProvider = (metadata.Provider ?? string.Empty).Split('/')[0];
        foreach (IGrouping<string, ActorImageMetadata> group in metadata.ActorImages
                     .GroupBy(item => string.IsNullOrWhiteSpace(item.Provider) ? defaultProvider : item.Provider.Split('/')[0], StringComparer.OrdinalIgnoreCase)) {
            string providerName = group.Key;
            if (string.IsNullOrWhiteSpace(providerName) || !settings.DownloadImages(providerName)) continue;
            try {
                string? bearerToken = providerName.Equals("Amane", StringComparison.OrdinalIgnoreCase)
                    ? settings.Amane.ApiToken
                    : providerName.Equals("Javinizer", StringComparison.OrdinalIgnoreCase)
                        ? settings.Javinizer.ApiToken
                        : null;
                string? restrictedOrigin = providerName.Equals("Amane", StringComparison.OrdinalIgnoreCase)
                    ? settings.Amane.BaseUrl
                    : providerName.Equals("JavBus", StringComparison.OrdinalIgnoreCase)
                        ? settings.JavBus.BaseUrl
                        : providerName.Equals("Javinizer", StringComparison.OrdinalIgnoreCase)
                            ? settings.Javinizer.BaseUrl
                            : null;
                string? cookie = providerName.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? settings.JavBus.Cookie : null;
                MovieImageImportResult result = await actorImageImporter.ImportActorImagesAsync(
                    group.ToArray(),
                    providerName,
                    Math.Min(settings.TimeoutSeconds(providerName), 30),
                    overwrite: false,
                    cancellationToken,
                    bearerToken: bearerToken,
                    restrictedOrigin: restrictedOrigin,
                    cookie: cookie,
                    network: settings.NetworkSettings);
                if (result.ActorImagesDownloaded > 0)
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"顺带补齐演员头像：{result.ActorImagesDownloaded} 张（来源：{providerName}）。", cancellationToken);
                foreach (string warning in result.Warnings.Take(5))
                    await logs.EnqueueDetachedAsync(taskId, "Warning", $"演员头像补充提示：{warning}", cancellationToken);
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch (Exception error) {
                await logs.EnqueueDetachedAsync(taskId, "Warning", $"演员头像顺带补齐跳过：{error.Message}", cancellationToken);
            }
        }
    }

    private async Task SelectCoverFallbackAsync(long movieId, bool automaticScanImport, CancellationToken token)
    {
        if (!automaticScanImport || imageWorkflow is null || movieId <= 0)
            return;
        try
        {
            if (generatedCoverSettings is not null && !(await generatedCoverSettings.ReadAsync(token)).Enabled) return;
            CoverResolver covers = new(databasePath);
            bool hasFormalPoster = await covers.HasFormalPosterAsync(movieId, token);
            if (!CoverFallbackPolicy.ShouldQueue(automaticScanImport, syncTerminal: true, hasFormalPoster)) return;
            ImageDisplaySelectionResult? result = await imageWorkflow.SelectExistingScreenshotAsDisplayAsync(movieId, token);
            if (result is null)
            {
                Console.WriteLine($"同步任务已结束且没有正式封面，未找到可用截图，已跳过封面兜底：MovieId={movieId}。");
                return;
            }
            Console.WriteLine($"同步任务已结束且没有正式封面，已从已有截图选择展示图：MovieId={movieId}。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Could not select screenshot fallback for MovieId={movieId}: {error}");
        }
    }

    private async Task EnqueueAutoScreenshotAfterSyncAsync(long movieId, bool automaticScanImport, CancellationToken token)
    {
        if (!automaticScanImport || movieId <= 0 || imageTasks is null || ffmpegSettings is null)
            return;
        try
        {
            FfmpegPluginSettingsDto ffmpeg = await ffmpegSettings.ReadAsync(token);
            if (!ffmpeg.Enabled || !ffmpeg.AutoScreenshotAfterLocalImport)
                return;
            if (ffmpeg.SkipWhenScreenshotsExist && await imageTasks.HasGeneratedScreenshotsAsync(movieId, token))
                return;
            await imageTasks.EnqueueAsync(movieId, "Screenshot", token, force: false, automatic: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Could not enqueue post-sync auto screenshot for MovieId={movieId}: {error.Message}");
        }
    }

    private async Task RecoverInterruptedAsync(CancellationToken token) {
        await using var connection = await OpenAsync();
        var interrupted = new List<long>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"SELECT Id FROM Tasks WHERE TaskType='Sync' AND Status IN ({string.Join(',', ActiveStates.Select((_,i)=>"$s"+i))})";
            for(int i=0;i<ActiveStates.Length;i++) command.Parameters.AddWithValueSafe("$s"+i,ActiveStates[i]);
            await using var reader = await command.ExecuteReaderAsync(token); while(await reader.ReadAsync(token)) interrupted.Add(reader.GetInt64(0));
        }
        foreach(long id in interrupted) {
            await ExecuteAsync(connection, "UPDATE Tasks SET Status='Retrying',Stage='Retrying',RetryCount=RetryCount+1,ErrorMessage='上次异常中断',UpdatedAt=$at WHERE Id=$id", ("$at",Now()),("$id",id));
            await logs.WriteAsync(id,"Warning","上次异常中断，任务已恢复到可重试队列。",token);
        }
    }
    internal async Task<long?> ClaimAsync(CancellationToken token) {
        (long Id, string? CreatedAt, string? PreviousStartedAt)? claimed = await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using var connection = await OpenAsync();
            await using var tx = await connection.BeginTransactionAsync(ct);
            // Reverse Id order syncs the newest imports (page 1 of the Movie Wall)
            // first during bulk import and lets manual sync clicks jump ahead.
            long id = await ScalarLongAsync(connection,
                "SELECT COALESCE((SELECT Id FROM Tasks WHERE TaskType='Sync' AND Status='Retrying' ORDER BY Id DESC LIMIT 1),0)", tx);
            if (id == 0)
                id = await ScalarLongAsync(connection,
                    "SELECT COALESCE((SELECT Id FROM Tasks WHERE TaskType='Sync' AND Status='Pending' ORDER BY Id DESC LIMIT 1),0)", tx);
            if (id == 0) { await tx.RollbackAsync(ct); return ((long, string?, string?)?)null; }

            string? createdAt;
            string? previousStartedAt;
            await using (var command = connection.CreateCommand()) {
                command.Transaction = (SqliteTransaction)tx;
                command.CommandText = "SELECT CreatedAt,StartedAt FROM Tasks WHERE Id=$id";
                command.Parameters.AddWithValueSafe("$id", id);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("同步任务在领取时消失。");
                createdAt = reader.IsDBNull(0) ? null : reader.GetString(0);
                previousStartedAt = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
            await ExecuteAsync(connection,
                "UPDATE Tasks SET Status='Preparing',Stage='Preparing',Provider=COALESCE(NULLIF(Provider,''),'Auto'),Progress=3,StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at,CancellationRequested=0 WHERE Id=$id",
                tx, ("$at", Now()), ("$id", id));
            await tx.CommitAsync(ct);
            return (id, createdAt, previousStartedAt);
        }, token, maxAttempts: 4);
        if (claimed is null) return null;

        if (claimed.Value.PreviousStartedAt is null && DateTimeOffset.TryParse(claimed.Value.CreatedAt, out DateTimeOffset created)) {
            long queueWaitMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - created).TotalMilliseconds);
            await logs.EnqueueDetachedAsync(claimed.Value.Id, "Info", $"执行器开始处理：创建至首次开始排队等待 {queueWaitMs}ms。", token);
        }
        return claimed.Value.Id;
    }
    private sealed record SyncTaskPayload(bool Automatic, bool Overwrite, HashSet<string>? TargetFields, string? Source,
        bool IsImageRepair = false, string? SelectedProvider = null, string? SelectedExternalId = null, string? SelectedCode = null,
        bool DeepRetry = false)
    {
        public bool IsManualCandidate => !string.IsNullOrWhiteSpace(SelectedProvider) && !string.IsNullOrWhiteSpace(SelectedExternalId);
    }

    private async Task<SyncMovie> ReadMovieAsync(long taskId, CancellationToken token) =>
        (await ReadMovieAndPayloadAsync(taskId, token)).Movie;

    private async Task<(SyncMovie Movie, SyncTaskPayload Payload)> ReadMovieAndPayloadAsync(long taskId, CancellationToken token) {
        await using var c = await OpenReadOnlyAsync(token);
        await using var x = c.CreateCommand();
        x.CommandText = """
             SELECT m.Id,COALESCE(m.Code,''),m.Title,m.Description,m.ReleaseDate,m.DurationSeconds,m.NfoPath,m.UpdatedAt,
                   (SELECT FilePath FROM MediaFiles WHERE MovieId=m.Id AND IsPrimary=1 AND MediaType='Video' ORDER BY Id LIMIT 1),
                   t.PayloadJson
            FROM Tasks t JOIN Movies m ON m.Id=COALESCE(t.CurrentMovieId,json_extract(t.PayloadJson,'$.MovieId')) WHERE t.Id=$task
            """;
        x.Parameters.AddWithValueSafe("$task", taskId);
        await using var r = await x.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) throw new KeyNotFoundException("同步任务关联的影片不存在。");
        var movie = new SyncMovie(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(6) ? null : r.GetString(6),
            r.IsDBNull(7) ? null : r.GetString(7));
        string? rawPayload = r.IsDBNull(9) ? null : r.GetString(9);
        return (movie, ParseTaskPayload(rawPayload));
    }

    private static SyncTaskPayload ParseTaskPayload(string? payload) {
        if (string.IsNullOrWhiteSpace(payload)) return new(false, false, null, null);
        try {
            using JsonDocument json = JsonDocument.Parse(payload);
            JsonElement root = json.RootElement;
            string? triggerText = root.TryGetProperty("Trigger", out JsonElement trigger) && trigger.ValueKind == JsonValueKind.String ? trigger.GetString() : null;
            bool automatic = IsAutomaticTrigger(triggerText);
            bool isImageRepair = string.Equals(triggerText, "ImageRepair", StringComparison.OrdinalIgnoreCase);
            bool overwrite = root.TryGetProperty("Overwrite", out JsonElement ow) && ow.ValueKind is JsonValueKind.True;
            bool deepRetry = root.TryGetProperty("DeepRetry", out JsonElement dr) && dr.ValueKind is JsonValueKind.True;
            string? source = root.TryGetProperty("Source", out JsonElement src) && src.ValueKind == JsonValueKind.String ? NormalizeSource(src.GetString()) : null;
            string? selectedProvider = root.TryGetProperty("SelectedProvider", out JsonElement sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString()?.Trim() : null;
            string? selectedExternalId = root.TryGetProperty("SelectedExternalId", out JsonElement se) && se.ValueKind == JsonValueKind.String ? se.GetString()?.Trim() : null;
            string? selectedCode = root.TryGetProperty("SelectedCode", out JsonElement sc) && sc.ValueKind == JsonValueKind.String ? sc.GetString()?.Trim() : null;
            HashSet<string>? targets = null;
            if (root.TryGetProperty("TargetFields", out JsonElement tf) && tf.ValueKind == JsonValueKind.Array) {
                var set = tf.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (set.Count > 0) targets = set;
            }
            return new(automatic, overwrite, targets, source, isImageRepair, selectedProvider, selectedExternalId, selectedCode, deepRetry);
        } catch (JsonException) { return new(false, false, null, null); }
    }

    private Task<MetadataProviderContext> ReadProviderContextAsync(CancellationToken token) =>
        settingsService.ReadAllContextAsync(token);
    private async Task<string?> ReadUpdatedAtAsync(long movieId, CancellationToken token) {
        await using var c = await OpenReadOnlyAsync(token);
        await using var command = c.CreateCommand();
        command.CommandText = "SELECT UpdatedAt FROM Movies WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", movieId);
        return (await command.ExecuteScalarAsync(token))?.ToString();
    }
    private async Task<long?> ReadAmaneRemoteTaskIdAsync(long syncTaskId, string code, CancellationToken token) {
        await using var connection = await OpenReadOnlyAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CASE WHEN json_extract(PayloadJson,'$.AmaneTaskCode')=$code THEN json_extract(PayloadJson,'$.AmaneTaskId') END FROM Tasks WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$code", code);
        command.Parameters.AddWithValueSafe("$id", syncTaskId);
        object? value = await command.ExecuteScalarAsync(token);
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }
    private async Task SaveAmaneRemoteTaskIdsBatchAsync(
        (long LocalTaskId, long MovieId, string Code)[] chunk,
        IReadOnlyList<AmaneBatchSubmission> submitted,
        CancellationToken token)
    {
        if (submitted.Count == 0) return;
        await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "UPDATE Tasks SET PayloadJson=json_set(COALESCE(PayloadJson,'{}'),'$.AmaneTaskCode',$code,'$.AmaneTaskId',$remote) WHERE Id=$id AND TaskType='Sync' AND Status IN ('Pending','Retrying') AND json_extract(PayloadJson,'$.AmaneTaskId') IS NULL";
            SqliteParameter pCode = command.Parameters.Add("$code", SqliteType.Text);
            SqliteParameter pRemote = command.Parameters.Add("$remote", SqliteType.Integer);
            SqliteParameter pId = command.Parameters.Add("$id", SqliteType.Integer);
            int count = Math.Min(chunk.Length, submitted.Count);
            for (int index = 0; index < count; index++) {
                pCode.Value = submitted[index].Number;
                pRemote.Value = submitted[index].TaskId;
                pId.Value = chunk[index].LocalTaskId;
                await command.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }, token, maxAttempts: 4);
    }
    private async Task SaveAmaneRemoteTaskIdAsync(long syncTaskId, string code, long remoteTaskId, CancellationToken token) {
        await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using var connection = await OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Tasks SET PayloadJson=json_set(COALESCE(PayloadJson,'{}'),'$.AmaneTaskCode',$code,'$.AmaneTaskId',$remote) WHERE Id=$id AND TaskType='Sync'";
            command.Parameters.AddWithValueSafe("$code", code);
            command.Parameters.AddWithValueSafe("$remote", remoteTaskId);
            command.Parameters.AddWithValueSafe("$id", syncTaskId);
            if (await command.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("无法将 Amane 远端 Task ID 保存到本地同步任务。");
        }, token, maxAttempts: 4);
    }
    private async Task ClearAmaneRemoteTaskIdAsync(long syncTaskId, CancellationToken token) {
        await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using var connection = await OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Tasks SET PayloadJson=json_set(COALESCE(PayloadJson,'{}'),'$.AmaneTaskCode',NULL,'$.AmaneTaskId',NULL) WHERE Id=$id AND TaskType='Sync'";
            command.Parameters.AddWithValueSafe("$id", syncTaskId);
            await command.ExecuteNonQueryAsync(ct);
        }, token, maxAttempts: 4);
    }
    private static ProviderMetadata RestrictToTargets(ProviderMetadata value, SyncMovie movie, HashSet<string> targets) => value with {
        Code = movie.Code,
        Title = targets.Contains("Title") ? value.Title : null,
        Description = targets.Contains("Description") ? value.Description : null,
        Director = targets.Contains("Director") ? value.Director : null,
        Studio = targets.Contains("Studio") ? value.Studio : null,
        Publisher = targets.Contains("Studio") ? value.Publisher : null,
        Series = targets.Contains("Series") ? value.Series : null,
        DurationSeconds = targets.Contains("Duration") ? value.DurationSeconds : null,
        ReleaseDate = targets.Contains("ReleaseDate") ? value.ReleaseDate : null,
        Genres = targets.Contains("Tags") ? value.Genres : [],
        Actors = targets.Contains("Actors") ? value.Actors : [],
        Images = value.Images.Where(image => targets.Contains(MediaStoragePathResolver.NormalizeResourceType(image.Type))).ToArray(),
        Rating = targets.Contains("Rating") ? value.Rating : null,
        OriginalTitle = (targets.Contains("OriginalTitle") || targets.Contains("Title")) ? value.OriginalTitle : null,
        ActorImages = targets.Contains("Actors") ? value.ActorImages : [],
    };
    private async Task<(HashSet<string>? EnabledHealthFields, HashSet<string>? MissingFieldsHint, HashSet<string>? AllMissingCatalogFields)> ReadEnabledHealthAndMissingFieldsAsync(
        SyncMovie movie, HashSet<string>? targets, bool overwrite, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return (null, null, null);
        try {
            await using SqliteConnection conn = await OpenReadOnlyAsync(token);
            IReadOnlyList<string> enabledKeys = await MetadataHealthRules.ReadEnabledFieldsAsync(conn, token);
            var enabledSet = new HashSet<string>(enabledKeys, StringComparer.OrdinalIgnoreCase);
            if (overwrite || targets is { Count: > 0 })
                return (enabledSet, null, null);

            bool hasDirectors = await ScalarLongAsync(conn,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MovieDirectors'") > 0;
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT CASE WHEN {MetadataHealthDefinition.Duration("m")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.Directors("m", hasDirectors)} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.Studios("m")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.Series("m")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.Actors("m")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.ProviderTags("m")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.ImageDatabase("m", "Poster")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.ImageDatabase("m", "Fanart")} THEN 1 ELSE 0 END,
                       CASE WHEN {MetadataHealthDefinition.ImageDatabase("m", "Preview")} THEN 1 ELSE 0 END,
                       CASE WHEN COALESCE(m.ProviderRating,0)>0 THEN 1 ELSE 0 END,
                       CASE WHEN EXISTS(SELECT 1 FROM MovieStudios hms JOIN Studios hs ON hs.Id=hms.StudioId AND trim(COALESCE(hs.Name,''))<>'' WHERE hms.MovieId=m.Id AND hms.RelationType='Publisher') THEN 1 ELSE 0 END,
                       CASE WHEN trim(COALESCE(m.OriginalTitle,''))<>'' THEN 1 ELSE 0 END
                  FROM Movies m WHERE m.Id=$id
                """;
            cmd.Parameters.AddWithValueSafe("$id", movie.Id);
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                return (enabledSet, null, null);

            var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allMissingCatalog = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddMissing(string field, string? key, bool isMissing, bool requireHealthEnabledForCatalog = false)
            {
                if (!isMissing) return;
                bool enabled = key is not null && enabledSet.Contains(key);
                if (enabled) missing.Add(field);
                if (!requireHealthEnabledForCatalog || enabled)
                    allMissingCatalog.Add(field);
            }

            bool titleMissing = MetadataTitlePolicy.IsPlaceholderTitle(movie.Title, movie.Code, movie.PrimaryFile);
            AddMissing("Title", "title", titleMissing);
            AddMissing("OriginalTitle", null, reader.GetInt64(11) <= 0);
            AddMissing("Description", "description", string.IsNullOrWhiteSpace(movie.Description));
            AddMissing("ReleaseDate", "releaseDate", string.IsNullOrWhiteSpace(movie.ReleaseDate));
            AddMissing("Duration", "duration", reader.GetInt64(0) <= 0);
            AddMissing("Director", "director", reader.GetInt64(1) <= 0);
            AddMissing("Studio", "studio", reader.GetInt64(2) <= 0);
            AddMissing("Publisher", null, reader.GetInt64(10) <= 0);
            AddMissing("Series", "series", reader.GetInt64(3) <= 0);
            AddMissing("Rating", null, reader.GetInt64(9) <= 0);
            AddMissing("Actors", "actors", reader.GetInt64(4) <= 0);
            AddMissing("Genres", "officialTags", reader.GetInt64(5) <= 0);
            AddMissing("Poster", "poster", reader.GetInt64(6) <= 0, requireHealthEnabledForCatalog: true);
            AddMissing("Fanart", "fanart", reader.GetInt64(7) <= 0, requireHealthEnabledForCatalog: true);
            AddMissing("Preview", "preview", reader.GetInt64(8) <= 0, requireHealthEnabledForCatalog: true);
            return (enabledSet,
                missing.Count > 0 ? missing : null,
                allMissingCatalog.Count > 0 ? allMissingCatalog : null);
        } catch {
            return (null, null, null);
        }
    }

    private static string ImageSourceName(MetadataImage image, string fallback) =>
        (string.IsNullOrWhiteSpace(image.Provider) ? fallback : image.Provider).Split('/')[0];
    private static ImageDownloadOptions? ImageOptionsForSource(MetadataProviderContext settings, string source) =>
        ImageDownloadService.OptionsForSource(settings, source);
    private static string? NormalizeSyncCode(string value) {
        string? standard = MovieCodeNormalizer.Normalize(value);
        if (!string.IsNullOrWhiteSpace(standard)) return standard;
        string fc2 = JavBusCode.Normalize(value);
        return fc2.StartsWith("FC2-PPV-", StringComparison.OrdinalIgnoreCase) ? fc2 : null;
    }
    private async Task SetProviderAsync(long id,string providerName,CancellationToken token){await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();await ExecuteAsync(c,"UPDATE Tasks SET Provider=$provider,UpdatedAt=$at WHERE Id=$id",("$provider",providerName),("$at",Now()),("$id",id));},token, maxAttempts: 4);await logs.EnqueueDetachedAsync(id,"Info",$"使用数据源：{providerName}",token);}
    private static string BuildNonStandardPrimaryMoviePredicate(string movieIdExpr, bool hasFolderColumn, bool excludeReadOnlySidecarFromBlock = false)
    {
        string nonStandard = excludeReadOnlySidecarFromBlock
            ? (hasFolderColumn
                ? "((l.LibraryType<>'Standard' OR COALESCE(l.IsFolder,0)=1) AND COALESCE(l.IsReadOnlySidecar,0)=0)"
                : "(l.LibraryType<>'Standard' AND COALESCE(l.IsReadOnlySidecar,0)=0)")
            : (hasFolderColumn
                ? "(l.LibraryType<>'Standard' OR COALESCE(l.IsFolder,0)=1)"
                : "l.LibraryType<>'Standard'");
        string standard = hasFolderColumn
            ? "l.LibraryType='Standard' AND COALESCE(l.IsFolder,0)=0"
            : "l.LibraryType='Standard'";
        return $"EXISTS(SELECT 1 FROM MediaFiles f JOIN Libraries l ON l.Id=f.LibraryId WHERE f.MovieId={movieIdExpr} AND f.IsPrimary=1 AND f.MediaType='Video' AND {nonStandard}) AND NOT EXISTS(SELECT 1 FROM MediaFiles f JOIN Libraries l ON l.Id=f.LibraryId WHERE f.MovieId={movieIdExpr} AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' AND {standard})";
    }

    internal static bool Stage1SatisfiesDeepTargets(ProviderMetadata? metadata, SyncMovie movie, IReadOnlySet<string>? targets, bool overwrite,
        IReadOnlyCollection<string>? enabledHealthFields = null)
    {
        if (metadata is null) return false;
        if (targets is { Count: > 0 }) {
            foreach (string target in targets) {
                switch (target) {
                    case "Title":
                        if (MetadataTitlePolicy.IsPlaceholderTitle(metadata.Title, movie.Code, movie.PrimaryFile)
                            && (overwrite || MetadataTitlePolicy.IsPlaceholderTitle(movie.Title, movie.Code, movie.PrimaryFile)))
                            return false;
                        break;
                    case "OriginalTitle":
                        if (string.IsNullOrWhiteSpace(metadata.OriginalTitle)) return false;
                        break;
                    case "Description":
                        if (string.IsNullOrWhiteSpace(metadata.Description) && (overwrite || string.IsNullOrWhiteSpace(movie.Description)))
                            return false;
                        break;
                    case "ReleaseDate":
                        if (string.IsNullOrWhiteSpace(metadata.ReleaseDate) && (overwrite || string.IsNullOrWhiteSpace(movie.ReleaseDate)))
                            return false;
                        break;
                    case "Duration":
                        if (metadata.DurationSeconds is not > 0 && (overwrite || movie.DurationSeconds <= 0))
                            return false;
                        break;
                    case "Director":
                        if (string.IsNullOrWhiteSpace(metadata.Director)) return false;
                        break;
                    case "Studio":
                        if (string.IsNullOrWhiteSpace(metadata.Studio) && string.IsNullOrWhiteSpace(metadata.Publisher)) return false;
                        break;
                    case "Publisher":
                        if (string.IsNullOrWhiteSpace(metadata.Publisher)) return false;
                        break;
                    case "Series":
                        if (string.IsNullOrWhiteSpace(metadata.Series)) return false;
                        break;
                    case "Rating":
                        if (metadata.Rating is not > 0) return false;
                        break;
                    case "Actors":
                        if (metadata.Actors.Count == 0) return false;
                        break;
                    case "Genres":
                        if (metadata.Genres.Count == 0) return false;
                        break;
                    case "Poster":
                        if (!HasImageType(metadata, "Poster")) return false;
                        break;
                    case "Fanart":
                        if (!HasImageType(metadata, "Fanart")) return false;
                        break;
                    case "Preview":
                        if (!HasImageType(metadata, "Preview")) return false;
                        break;
                    case "NFO":
                        if (string.IsNullOrWhiteSpace(metadata.Title) && (overwrite || string.IsNullOrWhiteSpace(movie.Title)))
                            return false;
                        break;
                }
            }
            return true;
        }
        bool coreComplete = (!MetadataTitlePolicy.IsPlaceholderTitle(metadata.Title, movie.Code, movie.PrimaryFile)
                || (!overwrite && !MetadataTitlePolicy.IsPlaceholderTitle(movie.Title, movie.Code, movie.PrimaryFile)))
            && (!string.IsNullOrWhiteSpace(metadata.ReleaseDate) || (!overwrite && !string.IsNullOrWhiteSpace(movie.ReleaseDate)))
            && metadata.Actors.Count > 0
            && metadata.Genres.Count > 0
            && (!string.IsNullOrWhiteSpace(metadata.Studio) || !string.IsNullOrWhiteSpace(metadata.Publisher))
            && HasImageType(metadata, "Poster")
            && HasImageType(metadata, "Fanart");
        if (!coreComplete) return false;
        if (enabledHealthFields is { Count: > 0 }) {
            foreach (string key in enabledHealthFields) {
                switch (key.ToLowerInvariant()) {
                    case "preview":
                        if (!HasImageType(metadata, "Preview")) return false;
                        break;
                    case "director":
                        if (string.IsNullOrWhiteSpace(metadata.Director)) return false;
                        break;
                    case "series":
                        if (string.IsNullOrWhiteSpace(metadata.Series)) return false;
                        break;
                    case "description":
                        if (string.IsNullOrWhiteSpace(metadata.Description) && (overwrite || string.IsNullOrWhiteSpace(movie.Description)))
                            return false;
                        break;
                    case "duration":
                        if (metadata.DurationSeconds is not > 0 && (overwrite || movie.DurationSeconds <= 0))
                            return false;
                        break;
                    case "rating":
                        if (metadata.Rating is not > 0)
                            return false;
                        break;
                }
            }
        }
        return true;

        static bool HasImageType(ProviderMetadata m, string type) =>
            m.Images.Any(img => MediaStoragePathResolver.NormalizeResourceType(img.Type).Equals(type, StringComparison.OrdinalIgnoreCase))
            || (m.FallbackImages?.Any(img => MediaStoragePathResolver.NormalizeResourceType(img.Type).Equals(type, StringComparison.OrdinalIgnoreCase)) ?? false);
    }

    internal static ProviderMetadata MergeStageMetadata(ProviderMetadata primary, ProviderMetadata fallback)
    {
        var mergedImages = new List<MetadataImage>(primary.Images);
        var coveredTypes = mergedImages
            .Select(i => MediaStoragePathResolver.NormalizeResourceType(i.Type))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (MetadataImage img in fallback.Images) {
            string type = MediaStoragePathResolver.NormalizeResourceType(img.Type);
            if (!coveredTypes.Contains(type) || type == "Preview")
                mergedImages.Add(img);
        }

        IReadOnlyList<MetadataImage>? mergedFallbackImages = (primary.FallbackImages, fallback.FallbackImages) switch {
            (null, null) => null,
            (not null, null) => primary.FallbackImages,
            (null, not null) => fallback.FallbackImages,
            (not null, not null) => primary.FallbackImages.Concat(fallback.FallbackImages).ToArray(),
        };

        IReadOnlyList<ActorImageMetadata>? mergedActorImages = (primary.ActorImages, fallback.ActorImages) switch {
            (null, null) => null,
            (not null, null) => primary.ActorImages,
            (null, not null) => fallback.ActorImages,
            (not null, not null) => MergeActorImages(primary.ActorImages, fallback.ActorImages),
        };

        Dictionary<string, string>? mergedFieldSources = MergeFieldSources(primary.FieldSources, fallback.FieldSources);

        return primary with {
            Title = !string.IsNullOrWhiteSpace(primary.Title) ? primary.Title : fallback.Title,
            OriginalTitle = !string.IsNullOrWhiteSpace(primary.OriginalTitle) ? primary.OriginalTitle : fallback.OriginalTitle,
            Description = !string.IsNullOrWhiteSpace(primary.Description) ? primary.Description : fallback.Description,
            Director = !string.IsNullOrWhiteSpace(primary.Director) ? primary.Director : fallback.Director,
            Studio = !string.IsNullOrWhiteSpace(primary.Studio) ? primary.Studio : fallback.Studio,
            Publisher = !string.IsNullOrWhiteSpace(primary.Publisher) ? primary.Publisher : fallback.Publisher,
            Series = !string.IsNullOrWhiteSpace(primary.Series) ? primary.Series : fallback.Series,
            DurationSeconds = primary.DurationSeconds is > 0 ? primary.DurationSeconds : fallback.DurationSeconds,
            ReleaseDate = !string.IsNullOrWhiteSpace(primary.ReleaseDate) ? primary.ReleaseDate : fallback.ReleaseDate,
            WebUrl = MetadataRatingNormalizer.FirstPublicUrl(primary.WebUrl, fallback.WebUrl) ?? (!string.IsNullOrWhiteSpace(primary.WebUrl) ? primary.WebUrl : fallback.WebUrl),
            Genres = primary.Genres.Count > 0 ? primary.Genres : fallback.Genres,
            Actors = primary.Actors.Count > 0 ? primary.Actors : fallback.Actors,
            Images = mergedImages,
            FallbackImages = mergedFallbackImages,
            Rating = primary.Rating is > 0 ? primary.Rating : (fallback.Rating is > 0 ? fallback.Rating : null),
            Country = !string.IsNullOrWhiteSpace(primary.Country) ? primary.Country : fallback.Country,
            ActorImages = mergedActorImages,
            FieldSources = mergedFieldSources,
        };

        static Dictionary<string, string>? MergeFieldSources(
            IReadOnlyDictionary<string, string>? primarySources,
            IReadOnlyDictionary<string, string>? fallbackSources)
        {
            if (primarySources is null && fallbackSources is null) return null;
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (fallbackSources is not null) {
                foreach (KeyValuePair<string, string> entry in fallbackSources) {
                    if (!string.IsNullOrWhiteSpace(entry.Value)) merged[entry.Key] = entry.Value;
                }
            }
            if (primarySources is not null) {
                foreach (KeyValuePair<string, string> entry in primarySources) {
                    if (!string.IsNullOrWhiteSpace(entry.Value)) merged[entry.Key] = entry.Value;
                }
            }
            return merged;
        }

        static IReadOnlyList<ActorImageMetadata> MergeActorImages(
            IReadOnlyList<ActorImageMetadata> a, IReadOnlyList<ActorImageMetadata> b)
        {
            var merged = new List<ActorImageMetadata>(a);
            var seen = a.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (ActorImageMetadata item in b) {
                if (seen.Add(item.Name)) merged.Add(item);
            }
            return merged;
        }
    }

    private static string? NormalizeSource(string? value) => value?.Trim().ToLowerInvariant() switch { "javbus" => "JavBus", "metatube" => "MetaTube", "amane" => "Amane", "javinizer" => "Javinizer", _ => null };
    private static bool IsAutomaticTrigger(string? trigger) =>
        string.Equals(trigger, "ScanImport", StringComparison.OrdinalIgnoreCase)
        || string.Equals(trigger, "Library", StringComparison.OrdinalIgnoreCase);
    private static bool IsInvalidNumberFailure(MetadataProviderBlockedException error) => error.Message.Contains("番号", StringComparison.Ordinal);
    private async Task StageAsync(long id,string stage,double progress,string message,CancellationToken token){await EnsureRunnableAsync(id,token);await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();await ExecuteAsync(c,"UPDATE Tasks SET Status=$stage,Stage=$stage,Progress=$progress,UpdatedAt=$at WHERE Id=$id AND Status NOT IN ('Paused','Cancelled')",("$stage",stage),("$progress",progress),("$at",Now()),("$id",id));},token, maxAttempts: 4);await logs.EnqueueDetachedAsync(id,"Info",message,token);}
    private async Task EnsureRunnableAsync(long id,CancellationToken token){token.ThrowIfCancellationRequested();await using var c=await OpenReadOnlyAsync(token);string? s=await ScalarTextAsync(c,"SELECT Status FROM Tasks WHERE Id=$id",("$id",id));if(s is "Cancelled" or "Paused")throw new OperationCanceledException(token);}
    private async Task CompleteAsync(long id,string summary,IReadOnlyList<string> partialFailures,bool overwrite,CancellationToken token,string? completionNote=null){string status=partialFailures.Count==0?"Completed":"CompletedWithWarnings";string resultSummary=FormatSyncCompletedSummary(summary,overwrite,partialFailures);if(!string.IsNullOrWhiteSpace(completionNote))resultSummary+="；"+completionNote;string? error=partialFailures.Count==0?null:string.Join(" | ",partialFailures);await logs.WriteAsync(id,partialFailures.Count==0?"Info":"Warning",partialFailures.Count==0?resultSummary:$"[Final] CompletedWithWarnings: {resultSummary}; {error}",token);await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();await ExecuteAsync(c,"UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,CompletedItems=1,ResultJson=$result,ResultSummary=$summary,ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",("$status",status),("$result",summary),("$summary",resultSummary),("$error",error),("$at",Now()),("$id",id));},token, maxAttempts: 4);}

    internal static (string Status, string? Note) ResolveScrapeStatus(ProviderMetadata metadata, MetadataCompletion? completion,
        IReadOnlySet<string>? targets, IReadOnlyList<string> skippedSources, string? moviePath)
    {
        HashSet<string>? requested = targets is { Count: > 0 }
            ? new HashSet<string>(targets.Select(field => field.Equals("Tags", StringComparison.OrdinalIgnoreCase) ? "Genres" : field), StringComparer.OrdinalIgnoreCase)
            : null;
        IReadOnlyList<string> missing = completion?.MissingFields
            ?? MetadataCompletenessPolicy.MissingFields(metadata, moviePath);
        if (requested is not null)
            missing = missing.Where(requested.Contains).ToArray();
        if (missing.Count == 0) return ("complete", null);
        bool exhausted = completion?.Exhausted == true
            && completion.FailedProviders.Count == 0
            && skippedSources.Count == 0;
        string missingText = string.Join("、", missing.Select(MetadataHealthRules.UserLabelFor));
        if (exhausted)
            return ("complete", $"已穷尽当前已启用来源，缺失字段为来源本身无数据：{missingText}");
        var reasons = new List<string>();
        if (completion is not null && completion.FailedProviders.Count > 0)
            reasons.Add($"来源失败：{string.Join("、", completion.FailedProviders)}");
        if (skippedSources.Count > 0) reasons.Add($"来源跳过：{string.Join("、", skippedSources)}");
        if (completion is not null && completion.RemainingProviders.Count > 0)
            reasons.Add($"未查询：{string.Join("、", completion.RemainingProviders)}");
        if (!string.IsNullOrWhiteSpace(completion?.StopReason)) reasons.Add(completion.StopReason!);
        string reason = reasons.Count > 0 ? string.Join("；", reasons) : "部分来源未查完";
        return ("partial", $"部分来源未查完（{reason}），本片标记为部分完成，缺失字段：{missingText}；后续可继续补全。");
    }

    internal static string FormatSyncCompletedSummary(string? appliedJson, bool overwrite, IReadOnlyList<string>? partialFailures = null)
    {
        bool hasWarnings = partialFailures is { Count: > 0 };
        string warnSuffix = hasWarnings ? "（部分文件步骤跳过或失败）" : string.Empty;
        if (string.IsNullOrWhiteSpace(appliedJson))
            return (overwrite ? "元数据同步完成" : "未补充新内容（已有资料完整或已锁定）") + warnSuffix;
        try {
            using var doc = JsonDocument.Parse(appliedJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (overwrite ? "元数据同步完成" : "未补充新内容（已有资料完整或已锁定）") + warnSuffix;

            var addedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("AddedFields", out JsonElement addedEl) && addedEl.ValueKind == JsonValueKind.Array) {
                foreach (JsonElement item in addedEl.EnumerateArray()) {
                    string? v = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(v)) addedSet.Add(v);
                }
            }
            int actorsWritten = root.TryGetProperty("ActorsWritten", out JsonElement aw) && aw.TryGetInt32(out int awVal) ? awVal : 0;
            int genresWritten = root.TryGetProperty("GenresWritten", out JsonElement gw) && gw.TryGetInt32(out int gwVal) ? gwVal : 0;
            int directorsWritten = root.TryGetProperty("DirectorsWritten", out JsonElement dw) && dw.TryGetInt32(out int dwVal) ? dwVal : 0;
            int studiosWritten = root.TryGetProperty("StudiosWritten", out JsonElement sw) && sw.TryGetInt32(out int swVal) ? swVal : 0;
            int seriesWritten = root.TryGetProperty("SeriesWritten", out JsonElement srw) && srw.TryGetInt32(out int srwVal) ? srwVal : 0;
            int imagesDownloaded = root.TryGetProperty("ImagesDownloaded", out JsonElement idl) && idl.TryGetInt32(out int idlVal) ? idlVal : 0;

            var imageTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("CreatedImageTypes", out JsonElement citEl) && citEl.ValueKind == JsonValueKind.Array) {
                foreach (JsonElement item in citEl.EnumerateArray()) {
                    string? v = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(v)) imageTypes.Add(MediaStoragePathResolver.NormalizeResourceType(v));
                }
            }

            var items = new List<string>();
            if (addedSet.Contains("标题")) items.Add("标题");
            if (addedSet.Contains("原始标题")) items.Add("原始标题");
            if (actorsWritten > 0) items.Add($"演员（{actorsWritten} 位）");
            if (studiosWritten > 0 || addedSet.Contains("厂商")) items.Add("片商");
            if (directorsWritten > 0 || addedSet.Contains("导演")) items.Add("导演");
            if (seriesWritten > 0 || addedSet.Contains("系列")) items.Add("系列");
            if (addedSet.Contains("日期")) items.Add("发行日期");
            if (addedSet.Contains("时长")) items.Add("时长");
            if (addedSet.Contains("简介")) items.Add("简介");
            if (addedSet.Contains("评分")) items.Add("评分");
            if (genresWritten > 0) items.Add($"标签（{genresWritten} 个）");
            if (imagesDownloaded > 0) {
                if (imageTypes.Contains("Poster") || addedSet.Contains("Poster")) items.Add("封面图");
                if (imageTypes.Contains("Fanart") || addedSet.Contains("Fanart")) items.Add("背景图");
                if (imageTypes.Contains("Preview") || addedSet.Contains("Preview")) items.Add("剧照");
                if (imageTypes.Contains("Thumbnail") || addedSet.Contains("Thumbnail")) items.Add("缩略图");
                if (imageTypes.Count == 0 && !addedSet.Overlaps(["Poster", "Fanart", "Preview", "Thumbnail"]))
                    items.Add($"图片（{imagesDownloaded} 张）");
            }
            if (addedSet.Contains("NFO")) items.Add("NFO");

            if (items.Count == 0)
                return (overwrite ? "元数据同步完成（数据无变化）" : "未补充新内容（已有资料完整或已锁定）") + warnSuffix;
            return $"{(overwrite ? "已更新" : "已补充")}：{string.Join("、", items)}{warnSuffix}";
        } catch {
            return (overwrite ? "元数据同步完成" : "未补充新内容（已有资料完整或已锁定）") + warnSuffix;
        }
    }
    private async Task FinishWithoutWriteAsync(long id,string status,string summary,string reason){await logs.WriteAsync(id,status=="Blocked"?"Warning":"Info",$"[Final] {status}: {reason}");await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();await ExecuteAsync(c,"UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,CompletedItems=0,ResultSummary=$summary,ErrorMessage=$reason,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",("$status",status),("$summary",summary),("$reason",reason),("$at",Now()),("$id",id));},CancellationToken.None, maxAttempts: 4);}
    private async Task FailAsync(long id,Exception error){try{await logs.WriteAsync(id,"Error",error.Message);await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();await ExecuteAsync(c,"UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,ResultSummary='同步失败，已有有效数据未被覆盖',CompletedAt=$at,UpdatedAt=$at WHERE Id=$id",("$error",error.Message),("$at",Now()),("$id",id));},CancellationToken.None, maxAttempts: 4);}catch(Exception e){Console.Error.WriteLine($"Could not persist sync failure {id}: {e}");}}
    private async Task MarkInterruptedAsync(long id){try{await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();string active=string.Join(',',ActiveStates.Select((_,index)=>"$state"+index));await using var x=c.CreateCommand();x.CommandText=$"""
        UPDATE Tasks
           SET Status=CASE WHEN Status='Cancelled' AND CancellationRequested=1 THEN 'Cancelled' WHEN Status='Paused' THEN 'Paused' ELSE 'Retrying' END,
               Stage=CASE WHEN Status='Cancelled' AND CancellationRequested=1 THEN 'Cancelled' WHEN Status='Paused' THEN 'Paused' ELSE 'Retrying' END,
               ResultSummary=CASE WHEN Status='Cancelled' AND CancellationRequested=1 THEN '用户取消' WHEN Status='Paused' THEN '同步已暂停' ELSE '同步中断，等待继续' END,
               CompletedAt=CASE WHEN Status='Cancelled' AND CancellationRequested=1 THEN $at ELSE NULL END,
               UpdatedAt=$at
         WHERE Id=$id AND (Status IN ('Cancelled','Paused') OR Status IN ({active}))
        """;x.Parameters.AddWithValueSafe("$at",Now());x.Parameters.AddWithValueSafe("$id",id);for(int index=0;index<ActiveStates.Length;index++)x.Parameters.AddWithValueSafe("$state"+index,ActiveStates[index]);await x.ExecuteNonQueryAsync(ct);},CancellationToken.None, maxAttempts: 4);}catch(Exception e){Console.Error.WriteLine(e);}}
    private async Task UpdateTaskAsync(long id,string status,string stage,double? progress,string? error,bool cancel){await SqliteBusyRetry.ExecuteAsync(async ct=>{await using var c=await OpenAsync();if(await ScalarLongAsync(c,"SELECT COUNT(*) FROM Tasks WHERE Id=$id AND TaskType='Sync'",("$id",id))==0)throw new KeyNotFoundException("同步任务不存在。");await ExecuteAsync(c,"UPDATE Tasks SET Status=$status,Stage=$stage,Progress=COALESCE($progress,Progress),ErrorMessage=$error,CancellationRequested=$cancel,UpdatedAt=$at WHERE Id=$id",("$status",status),("$stage",stage),("$progress",progress),("$error",error),("$cancel",cancel?1:0),("$at",Now()),("$id",id));},CancellationToken.None, maxAttempts: 4);}
    private async Task<SqliteConnection> OpenAsync(){var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=databasePath,Mode=SqliteOpenMode.ReadWrite,Cache=SqliteCacheMode.Private}.ToString());await c.OpenAsync();SqliteLockDiagnostics.AttachConnection(c,"MetadataSync","write");await SqlitePriority.ConfigureConnectionAsync(c,SqliteOpenMode.ReadWrite);return c;}
    private async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken token=default){var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=databasePath,Mode=SqliteOpenMode.ReadOnly,Cache=SqliteCacheMode.Private}.ToString());await c.OpenAsync(token);await SqlitePriority.ConfigureConnectionAsync(c,SqliteOpenMode.ReadOnly,token);return c;}
    private static async Task SafeDeleteAsync(IEnumerable<string> paths){foreach(string p in paths.Reverse())try{if(File.Exists(p))File.Delete(p);}catch{await Task.Yield();}}
    private static string Comparable(string value)=>JavBusCode.Normalize(value);
    private static string Now()=>DateTimeOffset.UtcNow.ToString("O");
    private static Task ExecuteAsync(SqliteConnection c,string sql,params (string,object?)[] p)=>ExecuteAsync(c,sql,null,p);
    private static async Task ExecuteAsync(SqliteConnection c,string sql,System.Data.Common.DbTransaction? tx,params (string,object?)[] p){await using var x=c.CreateCommand();x.Transaction=(SqliteTransaction?)tx;x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);await x.ExecuteNonQueryAsync();}
    private static async Task<long> InsertIdAsync(SqliteConnection c,string sql,params (string,object?)[] p){await using var x=c.CreateCommand();x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);return Convert.ToInt64(await x.ExecuteScalarAsync());}
    private static async Task<long> InsertIdAsync(SqliteConnection c,System.Data.Common.DbTransaction tx,string sql,params (string,object?)[] p){await using var x=c.CreateCommand();x.Transaction=(SqliteTransaction)tx;x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);return Convert.ToInt64(await x.ExecuteScalarAsync());}
    private static Task<long> ScalarLongAsync(SqliteConnection c,string sql,params (string,object?)[] p)=>ScalarLongAsync(c,sql,null,p);
    private static async Task<long> ScalarLongAsync(SqliteConnection c,string sql,System.Data.Common.DbTransaction? tx,params (string,object?)[] p){await using var x=c.CreateCommand();x.Transaction=(SqliteTransaction?)tx;x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);return Convert.ToInt64(await x.ExecuteScalarAsync()??0L);}
    private static async Task<bool> HasColumnAsync(SqliteConnection c, string table, string column, System.Data.Common.DbTransaction? tx = null)
    {
        await using var command = c.CreateCommand();
        command.Transaction = (SqliteTransaction?)tx;
        command.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name=$column LIMIT 1";
        command.Parameters.AddWithValueSafe("$table", table);
        command.Parameters.AddWithValueSafe("$column", column);
        return await command.ExecuteScalarAsync() is not null;
    }
    private static async Task<string?> ScalarTextAsync(SqliteConnection c,string sql,params (string,object?)[] p){await using var x=c.CreateCommand();x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);return(await x.ExecuteScalarAsync())?.ToString();}
}

public sealed class TaskCommandService(string databasePath, LibraryWorkflowService libraries,
    MetadataSyncExecutor sync, ImageCacheTaskService imageCache, FileOrganizerService organizer,
    ImageGenerationTaskService imageGeneration, SafeDeleteWorkflowService safeDelete,
    ActorProfileCompleteTaskService actorProfileComplete, GeneratedCoverTaskService? generatedCover = null,
    MetadataRepairWorkflow? repair = null, TaskLogService? logs = null,
    LocalSidecarImportService? sidecarImport = null, VisualDuplicateService? visualDuplicate = null,
    Crawl4AiWebEnrichService? webEnrich = null, StorageLayoutMigrationService? storageMigration = null,
    AiActorDuplicateTaskService? aiActorDuplicates = null)
{
    private static readonly HashSet<string> TerminalStatuses = new(StringComparer.OrdinalIgnoreCase) { "Completed", "CompletedWithErrors", "CompletedWithWarnings", "NoResult", "Blocked", "Failed", "Cancelled" };
    private static bool IsImageGeneration(string type) => type is "Poster" or "Preview" or "Screenshot" or "GIF";
    private static bool IsDelete(string type) => type is "DeleteMetadata" or "DeleteMedia" or "OrphanResourceScan" or "DeleteResources";
    public async Task<TaskMutationResult> PauseAsync(long id)=>(await TypeAsync(id)) switch { "Sync"=>await sync.PauseAsync(id), "ImageCacheRebuild"=>await imageCache.PauseAsync(id), "Organizer"=>await organizer.PauseAsync(id), "ActorProfileComplete"=>await actorProfileComplete.PauseAsync(id), var type when IsImageGeneration(type)=>await imageGeneration.PauseAsync(id), var type when IsDelete(type)=>await safeDelete.PauseAsync(id), _=>await libraries.PauseTaskAsync(id) };
    public async Task<TaskMutationResult> ResumeAsync(long id)=>(await TypeAsync(id)) switch { "Sync"=>await sync.ResumeAsync(id), "ImageCacheRebuild"=>await imageCache.ResumeAsync(id), "Organizer"=>await organizer.ResumeAsync(id), "ActorProfileComplete"=>await actorProfileComplete.ResumeAsync(id), var type when IsImageGeneration(type)=>await imageGeneration.ResumeAsync(id), var type when IsDelete(type)=>await safeDelete.ResumeAsync(id), _=>await libraries.ResumeTaskAsync(id) };
    public async Task<TaskMutationResult> CancelAsync(long id)
    {
        string type = await TypeAsync(id);
        if (type is "VisualDuplicateScan" or "VisualDuplicateVerify" && visualDuplicate is not null)
        {
            return await visualDuplicate.CancelTaskAsync(id);
        }
        if (type == "WebEnrich" && webEnrich is not null)
            return await webEnrich.CancelAsync(id);
        if (type == "StorageLayoutMigration" && storageMigration is not null)
            return await storageMigration.CancelAsync(id);
        if (type == "AiActorDuplicateScan" && aiActorDuplicates is not null)
            return await aiActorDuplicates.CancelAsync(id);
        return type switch { "Sync"=>await sync.CancelAsync(id), "MetadataRepair" when repair is not null=>await repair.CancelAsync(id), "SidecarImport" when sidecarImport is not null=>await sidecarImport.CancelAsync(id), "ImageCacheRebuild"=>await imageCache.CancelAsync(id), "Organizer"=>await organizer.CancelAsync(id), "ActorProfileComplete"=>await actorProfileComplete.CancelAsync(id), "GeneratedCover" when generatedCover is not null=>await generatedCover.CancelAsync(id), var t when IsImageGeneration(t)=>await imageGeneration.CancelAsync(id), var t when IsDelete(t)=>await safeDelete.CancelAsync(id), _=>await libraries.CancelTaskAsync(id) };
    }
    public async Task<object> RetryAsync(long id)
    {
        string type = await TypeAsync(id);
        if (type == "WebEnrich" && webEnrich is not null)
            return await webEnrich.RetryAsync(id);
        return type switch { "Sync"=>await sync.RetryAsync(id), "ImageCacheRebuild"=>await imageCache.RetryAsync(id), "Organizer"=>await organizer.RetryAsync(id), "ActorProfileComplete"=>await actorProfileComplete.RetryAsync(id), var t when IsImageGeneration(t)=>await imageGeneration.RetryAsync(id), var t when IsDelete(t)=>await safeDelete.RetryAsync(id), _=>await libraries.RetryTaskAsync(id) };
    }
    public async Task<TaskCleanupResult> DeleteAsync(long id)
    {
        // PreviewReady is a plan awaiting a decision, not active work. Discard
        // only known dry-run types and never erase an organizer recovery journal.
        string type = await TypeAsync(id);
        if (type is "MetadataCompletion" or "MetadataRepair" or "Organizer")
        {
            await using var previewConnection = await OpenWriteAsync();
            await using var previewTransaction = await previewConnection.BeginTransactionAsync();
            await using var previewCommand = previewConnection.CreateCommand();
            previewCommand.Transaction = (SqliteTransaction)previewTransaction;
            previewCommand.CommandText = "SELECT Status FROM Tasks WHERE Id=$id AND TaskType=$type";
            previewCommand.Parameters.AddWithValueSafe("$id", id);
            previewCommand.Parameters.AddWithValueSafe("$type", type);
            string? previewStatus = (await previewCommand.ExecuteScalarAsync())?.ToString();
            if (previewStatus == "PreviewReady" && !IsExecuting(id))
            {
                if (await TableExistsAsync(previewConnection, previewTransaction, "DeleteProtections")
                    && await ScalarLongAsync(previewConnection,
                        "SELECT COUNT(*) FROM DeleteProtections WHERE TaskId=$id", previewTransaction, ("$id", id)) > 0)
                    throw new InvalidOperationException("预检任务仍有资源保护依赖，记录已保留。");
                if (await TableExistsAsync(previewConnection, previewTransaction, "FileOperationJournal")) {
                    long recoveryEntries = await ScalarLongAsync(previewConnection,
                        type == "Organizer"
                            ? "SELECT COUNT(*) FROM FileOperationJournal WHERE TaskId=$id AND Status<>'Planned'"
                            : "SELECT COUNT(*) FROM FileOperationJournal WHERE TaskId=$id",
                        previewTransaction, ("$id", id));
                    if (recoveryEntries > 0)
                        throw new InvalidOperationException("预检任务仍有文件操作或恢复记录，不能丢弃。");
                    if (type == "Organizer")
                        await ExecuteAsync(previewConnection,
                            "DELETE FROM FileOperationJournal WHERE TaskId=$id AND Status='Planned'",
                            previewTransaction, ("$id", id));
                }
                await ExecuteAsync(previewConnection,
                    "DELETE FROM TaskLogs WHERE TaskId=$id; DELETE FROM Tasks WHERE Id=$id AND TaskType=$type AND Status='PreviewReady'",
                    previewTransaction, ("$id", id), ("$type", type));
                await previewTransaction.CommitAsync();
                return new(1, $"{type} 预检计划已丢弃；没有执行影片、图片、NFO 或文件操作。");
            }
            await previewTransaction.RollbackAsync();
        }
        TaskCleanupResult result = await CleanupAsync("terminal", taskId: id);
        if (result.Count == 0) {
            await using var connection = await OpenWriteAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            connection.CreateFunction<string,string,string?,long,string>("lmm_task_status", MetadataCompletionTaskStatus.NormalizeSummary);
            connection.CreateFunction<long,bool>("lmm_task_executing", IsExecuting);
            string references = await TableExistsAsync(connection, transaction, "DeleteProtections") ? "EXISTS(SELECT 1 FROM DeleteProtections dp WHERE dp.TaskId=t.Id)" : "0";
            if (await TableExistsAsync(connection, transaction, "FileOperationJournal")) references += " OR EXISTS(SELECT 1 FROM FileOperationJournal j WHERE j.TaskId=t.Id AND j.Status IN ('Planned','Moved','RecoveryRequired','Failed'))";
            long retained = await ScalarLongAsync(connection, $"""
                SELECT COUNT(*) FROM Tasks t
                WHERE t.Id=$id AND lmm_task_status(t.TaskType,t.Status,t.ResultSummary,t.TotalItems) IN ('Completed','CompletedWithErrors','CompletedWithWarnings','NoResult','Blocked','Failed','Cancelled')
                  AND NOT lmm_task_executing(t.Id)
                  AND ({references})
                """, transaction, ("$id", id));
            if (retained == 0) {
                await transaction.RollbackAsync();
                throw new InvalidOperationException("任务仍在执行或不能安全隐藏，记录已保留。");
            }
            await ExecuteAsync(connection, "INSERT INTO TaskHistoryDismissals(TaskId,DismissedAt) VALUES($id,$at) ON CONFLICT(TaskId) DO NOTHING", transaction, ("$id", id), ("$at", DateTimeOffset.UtcNow.ToString("O")));
            await transaction.CommitAsync();
            return new(1, "任务已从任务中心隐藏；资源保护、孤立资源快照和原任务日志仍保留。");
        }
        return result;
    }

    public async Task<TaskCleanupResult> CleanupAsync(string? status, string? types = null, long? taskId = null)
    {
        if (string.Equals(status?.Trim(), "preview", StringComparison.OrdinalIgnoreCase))
            return await DiscardPreviewsAsync(types);
        string[] pendingStatuses = ["Pending", "Retrying", "Paused", "PreviewReady"];
        string[] statuses = (status ?? "terminal").Trim().ToLowerInvariant() switch {
            "terminal" => TerminalStatuses.ToArray(),
            "pending" or "waiting" => pendingStatuses,
            "all-tasks" or "all" => TerminalStatuses.Concat(pendingStatuses).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            "completed" => ["Completed"], "failed" => ["Failed"],
            "cancelled" or "canceled" => ["Cancelled"],
            "warning" => ["CompletedWithErrors", "CompletedWithWarnings"],
            "attention" => ["Failed", "Blocked", "NoResult"],
            _ => throw new ArgumentException("不支持此任务清理筛选。"),
        };
        await using var connection = await OpenWriteAsync();
        connection.CreateFunction<string,string,string?,long,string>("lmm_task_status", MetadataCompletionTaskStatus.NormalizeSummary);
        connection.CreateFunction<long,bool>("lmm_task_executing", IsExecuting);
        await using var transaction = await connection.BeginTransactionAsync();
        string condition = "lmm_task_status(TaskType,Status,ResultSummary,TotalItems) IN (SELECT value FROM json_each($states))";
        // Dismissal affects presentation only. Re-evaluate hidden tasks on every
        // cleanup pass so a task becomes physically removable as soon as its
        // recovery dependencies are gone; the protection/snapshot/journal gates
        // below remain authoritative.
        var parameters = new List<(string, object?)> { ("$states", JsonSerializer.Serialize(statuses)) };
        if (!string.IsNullOrWhiteSpace(types)) {
            condition += " AND TaskType IN (SELECT value FROM json_each($types))";
            parameters.Add(("$types", JsonSerializer.Serialize(types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))));
        }
        if (taskId.HasValue) { condition += " AND Id=$id"; parameters.Add(("$id", taskId.Value)); }
        long matched = await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM Tasks WHERE {condition}", transaction, parameters.ToArray());
        condition += " AND NOT lmm_task_executing(Id)";
        if (await TableExistsAsync(connection, transaction, "DeleteProtections"))
            condition += " AND NOT EXISTS (SELECT 1 FROM DeleteProtections dp WHERE dp.TaskId=Tasks.Id)";
        if (await TableExistsAsync(connection, transaction, "FileOperationJournal"))
            condition += " AND NOT EXISTS (SELECT 1 FROM FileOperationJournal j WHERE j.TaskId=Tasks.Id AND (j.Status IN ('Moved','RecoveryRequired','Failed') OR (j.Status='Planned' AND NOT (Tasks.TaskType='Organizer' AND Tasks.Status IN ('NoResult','PreviewReady')))))";
        long count = await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM Tasks WHERE {condition}", transaction, parameters.ToArray());
        if (count > 0) {
            // Pin the exact IDs: execution state may finish between statements.
            await ExecuteAsync(connection, $"CREATE TEMP TABLE CleanupTaskIds AS SELECT Id FROM Tasks WHERE {condition}", transaction, parameters.ToArray());
            if (await TableExistsAsync(connection, transaction, "FileOperationJournal"))
                await ExecuteAsync(connection, "DELETE FROM FileOperationJournal WHERE Status='Planned' AND TaskId IN (SELECT Id FROM CleanupTaskIds WHERE Id IN (SELECT Id FROM Tasks WHERE TaskType='Organizer' AND Status IN ('NoResult','PreviewReady')))", transaction);
            if (await TableExistsAsync(connection, transaction, "OrphanResourceScan"))
                await ExecuteAsync(connection, "UPDATE OrphanResourceScan SET LastTaskId=NULL WHERE LastTaskId IN (SELECT Id FROM CleanupTaskIds)", transaction);
            await ExecuteAsync(connection, "DELETE FROM TaskLogs WHERE TaskId IN (SELECT Id FROM CleanupTaskIds); DELETE FROM Tasks WHERE Id IN (SELECT Id FROM CleanupTaskIds); DROP TABLE CleanupTaskIds", transaction);
        }
        await transaction.CommitAsync();
        long retained = matched - count;
        return new(count, $"已清理 {count} 个任务。" + (retained > 0 ? $"{retained} 个仍在结束执行或有恢复、快照依赖的任务已保留。" : ""));
    }

    public async Task<TaskCleanupResult> PauseQueuedAsync()
    {
        await using var connection = await OpenWriteAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        const string types = "('Scan','Sync','Screenshot','GIF','Organizer','DeleteMetadata','DeleteMedia','OrphanResourceScan','DeleteResources','ImageCacheRebuild','ActorProfileComplete','Poster','Preview')";
        long count = await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM Tasks WHERE Status IN ('Pending','Retrying') AND TaskType IN {types}", transaction);
        if (count > 0)
            await ExecuteAsync(connection, $"UPDATE Tasks SET Status='Paused',Stage='Paused',UpdatedAt=$at WHERE Status IN ('Pending','Retrying') AND TaskType IN {types}", transaction, ("$at", DateTimeOffset.UtcNow.ToString("O")));
        await transaction.CommitAsync();
        return new(count, count == 0 ? "当前没有可暂停的排队任务。" : $"已暂停 {count} 个排队任务；正在执行的任务未中断。");
    }

    public async Task<TaskCleanupResult> ResumePausedAsync()
    {
        await using var connection = await OpenWriteAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        const string types = "('Scan','Sync','Screenshot','GIF','Organizer','DeleteMetadata','DeleteMedia','OrphanResourceScan','DeleteResources','ImageCacheRebuild','ActorProfileComplete','Poster','Preview')";
        var resumedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long count = 0;
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = $"UPDATE Tasks SET Status='Pending',Stage='Pending',UpdatedAt=$at WHERE Status='Paused' AND TaskType IN {types} RETURNING TaskType";
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { count++; resumedTypes.Add(reader.GetString(0)); }
        }
        await transaction.CommitAsync();
        if (resumedTypes.Contains("Sync")) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        if (resumedTypes.Contains("Scan")) TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        if (resumedTypes.Contains("ActorProfileComplete")) TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        if (resumedTypes.Contains("ImageCacheRebuild")) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageCache);
        if (resumedTypes.Overlaps(["Poster", "Preview", "Screenshot", "GIF"])) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        if (resumedTypes.Overlaps(["DeleteMetadata", "DeleteMedia", "OrphanResourceScan", "DeleteResources"])) TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        if (resumedTypes.Contains("Organizer")) TaskQueueWakeup.Signal(TaskQueueWakeup.FileOrganizer);
        return new(count, count == 0 ? "当前没有已暂停的任务。" : $"已恢复 {count} 个已暂停任务，重新进入队列。");
    }

    public async Task<BatchTaskMutationResult> RetryBatchAsync(IReadOnlyList<long> ids)
    {
        long[] values = ids.Distinct().Where(id => id > 0).ToArray();
        if (values.Length is 0 or > 500) throw new ArgumentException("请选择 1 到 500 个任务。");
        await using var connection = await OpenWriteAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var retriedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                UPDATE Tasks
                   SET Status='Retrying',Stage='Retrying',RetryCount=RetryCount+1,ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,UpdatedAt=$at
                 WHERE Id IN (SELECT value FROM json_each($ids))
                   AND TaskType IN ('Scan','Sync','Screenshot','GIF','Organizer','DeleteMetadata','DeleteMedia','OrphanResourceScan','DeleteResources','ImageCacheRebuild','ActorProfileComplete','Poster','Preview')
                   AND Status IN ('Failed','Cancelled','NoResult','Blocked','CompletedWithErrors')
                RETURNING TaskType
                """;
            command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(values));
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { count++; retriedTypes.Add(reader.GetString(0)); }
        }
        await transaction.CommitAsync();
        if (retriedTypes.Contains("Sync")) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        if (retriedTypes.Contains("Scan")) TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        if (retriedTypes.Contains("ActorProfileComplete")) TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        if (retriedTypes.Contains("ImageCacheRebuild")) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageCache);
        if (retriedTypes.Overlaps(["Poster", "Preview", "Screenshot", "GIF"])) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        if (retriedTypes.Overlaps(["DeleteMetadata", "DeleteMedia", "OrphanResourceScan", "DeleteResources"])) TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        if (retriedTypes.Contains("Organizer")) TaskQueueWakeup.Signal(TaskQueueWakeup.FileOrganizer);
        return new(count, count == 0 ? "所选任务中没有可重试的项。" : $"已将 {count} 个任务重新加入重试队列。");
    }

    public async Task<(int Count, string Message)> ResumeManyAsync(IReadOnlyList<long> taskIds)
    {
        long[] values = taskIds.Distinct().Where(id => id > 0).ToArray();
        if (values.Length == 0) return (0, "没有可继续的暂停或中断任务。");
        await using var connection = await OpenWriteAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var resumedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                UPDATE Tasks SET Status='Pending',Stage='Pending',UpdatedAt=$at
                 WHERE Id IN (SELECT value FROM json_each($ids))
                   AND Status IN ('Paused','Retrying')
                RETURNING TaskType
                """;
            command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(values));
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { count++; resumedTypes.Add(reader.GetString(0)); }
        }
        await transaction.CommitAsync();
        if (resumedTypes.Contains("Sync")) TaskQueueWakeup.Signal(TaskQueueWakeup.MetadataSync);
        if (resumedTypes.Contains("Scan")) TaskQueueWakeup.Signal(TaskQueueWakeup.LibraryScan);
        if (resumedTypes.Contains("ActorProfileComplete")) TaskQueueWakeup.Signal(TaskQueueWakeup.ActorProfile);
        if (resumedTypes.Contains("ImageCacheRebuild")) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageCache);
        if (resumedTypes.Overlaps(["Poster", "Preview", "Screenshot", "GIF"])) TaskQueueWakeup.Signal(TaskQueueWakeup.ImageGeneration);
        if (resumedTypes.Overlaps(["DeleteMetadata", "DeleteMedia", "OrphanResourceScan", "DeleteResources"])) TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        if (resumedTypes.Contains("Organizer")) TaskQueueWakeup.Signal(TaskQueueWakeup.FileOrganizer);
        return (count, count == 0 ? "没有可继续的暂停或中断任务。" : $"已恢复 {count} 个任务，重新进入队列。");
    }

    private async Task<TaskCleanupResult> DiscardPreviewsAsync(string? types)
    {
        string[] selectedTypes = (types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] allowedTypes = ["MetadataCompletion", "MetadataRepair", "Organizer"];
        string[] targets = selectedTypes.Length == 0 ? allowedTypes
            : selectedTypes.Intersect(allowedTypes, StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length == 0) return new(0, "当前类型没有可丢弃的预演计划。");
        await using var connection = await OpenWriteAsync();
        connection.CreateFunction<long,bool>("lmm_task_executing", IsExecuting);
        await using var transaction = await connection.BeginTransactionAsync();
        string filter = "Status='PreviewReady' AND TaskType IN (SELECT value FROM json_each($types))";
        string references = await TableExistsAsync(connection, transaction, "DeleteProtections")
            ? " AND NOT EXISTS (SELECT 1 FROM DeleteProtections dp WHERE dp.TaskId=Tasks.Id)" : "";
        bool hasJournal = await TableExistsAsync(connection, transaction, "FileOperationJournal");
        if (hasJournal) references += " AND NOT EXISTS (SELECT 1 FROM FileOperationJournal j WHERE j.TaskId=Tasks.Id AND (Tasks.TaskType<>'Organizer' OR j.Status<>'Planned'))";
        long matched = await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM Tasks WHERE {filter}", transaction,
            ("$types", JsonSerializer.Serialize(targets)));
        await ExecuteAsync(connection, $"""
            CREATE TEMP TABLE DiscardPreviewIds AS
            SELECT Id FROM Tasks WHERE {filter} AND NOT lmm_task_executing(Id) {references}
            ORDER BY Id
            """, transaction, ("$types", JsonSerializer.Serialize(targets)));
        long count = await ScalarLongAsync(connection, "SELECT COUNT(*) FROM DiscardPreviewIds", transaction);
        if (count > 0) {
            if (hasJournal)
                await ExecuteAsync(connection, "DELETE FROM FileOperationJournal WHERE TaskId IN (SELECT Id FROM DiscardPreviewIds) AND Status='Planned'", transaction);
            await ExecuteAsync(connection, "DELETE FROM TaskLogs WHERE TaskId IN (SELECT Id FROM DiscardPreviewIds); DELETE FROM Tasks WHERE Id IN (SELECT Id FROM DiscardPreviewIds)", transaction);
        }
        await ExecuteAsync(connection, "DROP TABLE DiscardPreviewIds", transaction);
        await transaction.CommitAsync();
        return new(count, $"已丢弃 {count} 个未执行的预演计划。" + (matched > count ? $"其余 {matched - count} 个因保护依赖或仍在执行而保留。" : ""));
    }

    private bool IsExecuting(long id) => libraries?.IsExecuting(id) == true || sync?.IsExecuting(id) == true
        || imageCache?.IsExecuting(id) == true || organizer?.IsExecuting(id) == true
        || imageGeneration?.IsExecuting(id) == true || safeDelete?.IsExecuting(id) == true
        || actorProfileComplete?.IsExecuting(id) == true || generatedCover?.IsExecuting(id) == true
        || repair?.IsExecuting(id) == true
        || sidecarImport?.IsExecuting(id) == true || visualDuplicate?.IsExecuting(id) == true
        || webEnrich?.IsExecuting(id) == true || aiActorDuplicates?.IsExecuting(id) == true;

    public async Task<BatchTaskMutationResult> CancelBatchAsync(IReadOnlyList<long> ids)
    {
        long[] values = ids.Distinct().Where(id => id > 0).ToArray();
        if (values.Length is 0 or >500) throw new ArgumentException("请选择 1 到 500 个任务。");
        var accepted = new List<(long Id, string Type)>();
        await using var connection = await OpenWriteAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                UPDATE Tasks SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
                WHERE Id IN (SELECT value FROM json_each($ids))
                  AND Status IN ('Pending','Preparing','FetchingMetadata','DownloadingImages','WritingMetadata','WritingNfo','Retrying','Running','Paused')
                RETURNING Id,TaskType
                """;
            command.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(values));
            command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) accepted.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        foreach (var task in accepted)
            await ExecuteAsync(connection, "INSERT INTO TaskLogs(TaskId,Level,Message,CreatedAt) VALUES($id,'Warning','用户取消已受理；执行器将在安全边界停止，已完成操作保留。',$at)", transaction, ("$id", task.Id), ("$at", DateTimeOffset.UtcNow.ToString("O")));
        await transaction.CommitAsync();
        // Signal existing workers without awaiting their file/provider operations.
        foreach (var task in accepted) {
            try {
                Task? signal=task.Type switch {
                    "Sync" => sync?.SignalCancellation(task.Id),
                    "MetadataRepair" => repair?.SignalCancellation(task.Id),
                    "Scan" => libraries?.SignalCancellation(task.Id),
                    "ImageCacheRebuild" => imageCache?.SignalCancellation(task.Id),
                    "Organizer" => organizer?.SignalCancellation(task.Id),
                    "ActorProfileComplete" => actorProfileComplete?.SignalCancellation(task.Id),
                    "AiActorDuplicateScan" => aiActorDuplicates?.SignalCancellation(task.Id),
                    "GeneratedCover" => generatedCover?.SignalCancellation(task.Id),
                    var type when IsImageGeneration(type) => imageGeneration?.SignalCancellation(task.Id),
                    var type when IsDelete(type) => safeDelete?.SignalCancellation(task.Id),
                    _ => null,
                };
                if(signal is not null) _=ObserveCancellationAsync(task.Id,signal);
            } catch (Exception error) {
                await WriteCancellationLogAsync(task.Id, "取消信号发送失败：" + error.Message);
            }
        }
        return new(accepted.Count, $"已受理 {accepted.Count} 个任务的取消请求；执行中的任务正在安全停止。");
    }
    private async Task ObserveCancellationAsync(long id,Task signal)
    {
        try { await signal; }
        catch(Exception error) {
            try { await WriteCancellationLogAsync(id, "取消回调失败：" + error.Message); }
            catch(Exception logError) { Console.Error.WriteLine($"Cancellation callback/log failed for task {id}: {logError.Message}"); }
        }
    }
    private async Task WriteCancellationLogAsync(long taskId, string message)
    {
        if (logs is not null) {
            await logs.WriteAsync(taskId, "Error", message);
            return;
        }
        await using var c = await OpenWriteAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO TaskLogs(TaskId,Level,Message,CreatedAt) VALUES($id,'Error',$msg,$at)";
        cmd.Parameters.AddWithValueSafe("$id", taskId);
        cmd.Parameters.AddWithValueSafe("$msg", message);
        cmd.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }
    public async Task<BatchTaskMutationResult> CancelSyncBatchAsync(IReadOnlyList<long> ids)
    {
        long[] values=ids.Distinct().Where(id=>id>0).ToArray();
        if(values.Length is 0 or >500) throw new ArgumentException("请选择 1 到 500 个同步任务。");
        await using var connection=await OpenWriteAsync();
        await using var command=connection.CreateCommand();
        command.CommandText="SELECT COUNT(*) FROM Tasks WHERE Id IN (SELECT value FROM json_each($ids)) AND TaskType='Sync'";
        command.Parameters.AddWithValueSafe("$ids",JsonSerializer.Serialize(values));
        if(Convert.ToInt64(await command.ExecuteScalarAsync())!=values.Length) throw new ArgumentException("仅支持取消同步任务。");
        return await CancelBatchAsync(values);
    }
    private async Task<string> TypeAsync(long id){await using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=databasePath,Mode=SqliteOpenMode.ReadOnly}.ToString());await c.OpenAsync();await using var x=c.CreateCommand();x.CommandText="SELECT TaskType FROM Tasks WHERE Id=$id";x.Parameters.AddWithValueSafe("$id",id);return(await x.ExecuteScalarAsync())?.ToString()??throw new KeyNotFoundException("任务不存在。");}
    private async Task<TaskSnapshot> SnapshotAsync(long id){await using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=databasePath,Mode=SqliteOpenMode.ReadOnly}.ToString());await c.OpenAsync();await using var x=c.CreateCommand();x.CommandText="SELECT TaskType,Status FROM Tasks WHERE Id=$id";x.Parameters.AddWithValueSafe("$id",id);await using var r=await x.ExecuteReaderAsync();if(!await r.ReadAsync())throw new KeyNotFoundException("任务不存在。");return new(r.GetString(0),r.GetString(1));}
    private async Task<SqliteConnection> OpenWriteAsync()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private }.ToString());
        await c.OpenAsync();
        await SqlitePriority.ConfigureForegroundConnectionAsync(c, SqliteOpenMode.ReadWrite, busyTimeoutOverrideMs: 5000);
        return c;
    }
    private static Task<bool> TableExistsAsync(SqliteConnection c, System.Data.Common.DbTransaction tx, string name)=>SqlitePriority.TableExistsAsync(c,name,transaction:tx as SqliteTransaction);
    private static async Task ExecuteAsync(SqliteConnection c,string sql,System.Data.Common.DbTransaction tx,params (string,object?)[] p){await using var x=c.CreateCommand();x.Transaction=(SqliteTransaction)tx;x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);await x.ExecuteNonQueryAsync();}
    private static async Task<long> ScalarLongAsync(SqliteConnection c,string sql,System.Data.Common.DbTransaction tx,params (string,object?)[] p){await using var x=c.CreateCommand();x.Transaction=(SqliteTransaction)tx;x.CommandText=sql;foreach(var(n,v)in p)x.Parameters.AddWithValueSafe(n,v??DBNull.Value);return Convert.ToInt64(await x.ExecuteScalarAsync()??0L);}
    private sealed record TaskSnapshot(string Type, string Status);
}

public sealed record TaskCleanupCommand(string? Status, string? Types = null);
public sealed record TaskCleanupResult(long Count, string Message);
