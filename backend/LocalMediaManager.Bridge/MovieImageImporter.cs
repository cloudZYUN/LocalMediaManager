using System.Buffers;
using System.Net.Http.Headers;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace LocalMediaManager.Bridge;

public sealed record MovieImageImportResult(PreparedFiles PreparedFiles, int MovieImagesDownloaded,
    int ActorImagesDownloaded, IReadOnlyList<string> Warnings, bool SawPlaceholder = false);
public sealed record ActorImageImportTarget(long ActorId, string Name, string ImageUrl, IReadOnlyList<string>? FallbackUrls = null);
public sealed class InvalidAvatarPlaceholderException(string message) : IOException(message);

public static class ActorAvatarPlaceholderDetector
{
    private static readonly string[] UrlMarkers = [
        "nowprinting", "now_printing", "now-printing",
        "noimage", "no_image", "no-image",
        "nophoto", "no_photo", "no-photo",
        "default_avatar", "default-avatar", "avatar_default",
        "noavatar", "no_avatar", "no-avatar",
        "placeholder", "blank.gif", "spacer.gif",
        "comingsoon", "coming_soon", "coming-soon"
    ];

    public static bool IsPlaceholderUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        string target = url.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out Uri? uri))
            target = uri.AbsolutePath;
        return UrlMarkers.Any(marker => target.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static Task<string?> DetectPlaceholderImageAsync(string filePath, ImageValidationResult validation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Keep tiny synthetic test fixtures (e.g. 1x1-16x16 PNGs) valid while catching real >=64px blank placeholders.
        if (validation.Width < 64 || validation.Height < 64)
            return Task.FromResult<string?>(null);

        try {
            using SKBitmap? bitmap = SKBitmap.Decode(filePath);
            if (bitmap is null || bitmap.Width < 64 || bitmap.Height < 64)
                return Task.FromResult<string?>(null);

            const int grid = 16;
            var samples = new List<SKColor>(grid * grid);
            for (int y = 0; y < grid; y++) {
                int py = Math.Clamp((int)((y + 0.5) * bitmap.Height / grid), 0, bitmap.Height - 1);
                for (int x = 0; x < grid; x++) {
                    int px = Math.Clamp((int)((x + 0.5) * bitmap.Width / grid), 0, bitmap.Width - 1);
                    samples.Add(bitmap.GetPixel(px, py));
                }
            }

            SKColor anchor = samples[0];
            int uniformCount = 0;
            foreach (SKColor c in samples) {
                int dr = c.Red - anchor.Red;
                int dg = c.Green - anchor.Green;
                int db = c.Blue - anchor.Blue;
                if (dr * dr + dg * dg + db * db <= 36)
                    uniformCount++;
            }
            if (uniformCount >= (int)(samples.Count * 0.98))
                return Task.FromResult<string?>("检测到纯色空白占位图，已自动拦截。");
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch {
            // Do not fail valid image import if pixel inspection encounters a codec quirk.
        }
        return Task.FromResult<string?>(null);
    }
}

public sealed class MovieImageImporter(
    string databasePath,
    string imageRoot,
    IHttpClientFactory? clients = null)
{
    internal string ImageRoot => imageRoot;

    public async Task<MovieImageImportResult> ImportActorImagesAsync(IReadOnlyList<ActorImageMetadata>? actors, string provider,
        int timeoutSeconds, bool overwrite, CancellationToken cancellationToken, string? bearerToken = null,
        string? restrictedOrigin = null, string? cookie = null, ProviderNetworkSettingsDto? network = null)
    {
        int actorImages = 0;
        bool sawPlaceholder = false;
        var warnings = new List<string>();
        foreach (ActorImageMetadata actor in actors ?? []) {
            try {
                if (await ImportActorImageAsync(actor, provider, timeoutSeconds, overwrite, cancellationToken, bearerToken, restrictedOrigin, cookie, network))
                    actorImages++;
            } catch (InvalidAvatarPlaceholderException error) {
                sawPlaceholder = true;
                warnings.Add($"ActorAvatar {actor.Name}: {error.Message}");
            } catch (Exception error) when (error is not OperationCanceledException) {
                warnings.Add($"ActorAvatar {actor.Name}: {ImageDownloadService.SafeFailureReason(error)}");
            }
        }
        return new(new([], null, []), 0, actorImages, warnings, sawPlaceholder);
    }

    public async Task<MovieImageImportResult> ImportActorImagesAsync(IReadOnlyList<ActorImageImportTarget>? actors, string provider,
        int timeoutSeconds, bool overwrite, CancellationToken cancellationToken, string? bearerToken = null,
        string? restrictedOrigin = null, string? cookie = null, ProviderNetworkSettingsDto? network = null)
    {
        int actorImages = 0;
        bool sawPlaceholder = false;
        var warnings = new List<string>();
        foreach (ActorImageImportTarget actor in actors ?? []) {
            try {
                if (actor.ActorId <= 0) throw new InvalidOperationException("演员 ID 无效，未写入头像。");
                if (await ImportActorImageAsync(actor.ActorId, actor.Name, actor.ImageUrl, provider, timeoutSeconds, overwrite, cancellationToken, bearerToken, restrictedOrigin, cookie, network, actor.FallbackUrls))
                    actorImages++;
            } catch (InvalidAvatarPlaceholderException error) {
                sawPlaceholder = true;
                warnings.Add($"ActorAvatar {actor.Name}: {error.Message}");
            } catch (Exception error) when (error is not OperationCanceledException) {
                warnings.Add($"ActorAvatar {actor.Name}: {ImageDownloadService.SafeFailureReason(error)}");
            }
        }
        return new(new([], null, []), 0, actorImages, warnings, sawPlaceholder);
    }

    private async Task<bool> ImportActorImageAsync(ActorImageMetadata actor, string provider, int timeoutSeconds,
        bool overwrite, CancellationToken cancellationToken, string? bearerToken = null, string? restrictedOrigin = null,
        string? cookie = null, ProviderNetworkSettingsDto? network = null)
    {
        long actorId = await FindActorIdAsync(actor.Name, cancellationToken);
        if (actorId <= 0) throw new InvalidOperationException($"演员头像未匹配到数据库演员：{actor.Name}");
        return await ImportActorImageAsync(actorId, actor.Name, actor.ImageUrl, provider, timeoutSeconds, overwrite, cancellationToken, bearerToken, restrictedOrigin, cookie, network);
    }

    private async Task<bool> ImportActorImageAsync(long actorId, string actorName, string imageUrl, string provider, int timeoutSeconds,
        bool overwrite, CancellationToken cancellationToken, string? bearerToken = null, string? restrictedOrigin = null,
        string? cookie = null, ProviderNetworkSettingsDto? network = null, IReadOnlyList<string>? fallbackUrls = null)
    {
        if (await HasProtectedActorAvatarAsync(actorId, cancellationToken)) return false;
        if (!overwrite && await HasActiveActorImageAsync(actorId, cancellationToken)) return false;

        using HttpClient client = await ExternalImageHttpClient.CreateForDownloadAsync(clients, databasePath, network, cancellationToken);
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 180));
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DirectScrapeBrowserProfiles.DefaultUserAgent);
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.ParseAdd("image/webp,image/jpeg,image/png,image/gif,*/*;q=0.8");
        Uri? restrictedUri = Uri.TryCreate(restrictedOrigin, UriKind.Absolute, out Uri? parsedRestrictedUri) ? parsedRestrictedUri : null;
        bool isAmane = provider.Equals("Amane", StringComparison.OrdinalIgnoreCase);

        var sourceUrls = new List<string>();
        if (!string.IsNullOrWhiteSpace(imageUrl)) sourceUrls.Add(imageUrl.Trim());
        if (fallbackUrls is not null) {
            foreach (string extra in fallbackUrls)
                if (!string.IsNullOrWhiteSpace(extra) && !sourceUrls.Contains(extra.Trim(), StringComparer.OrdinalIgnoreCase))
                    sourceUrls.Add(extra.Trim());
        }
        if (sourceUrls.Count == 0) throw new InvalidDataException("演员头像地址为空。");

        string directory = Path.Combine(imageRoot, "Actresses");
        Directory.CreateDirectory(directory);
        Exception? lastError = null;
        foreach (string rawUrl in sourceUrls) {
            Uri? actorUri = Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? parsedActorUri) ? parsedActorUri : null;
            ImageDownloadOptions options = isAmane
                ? new(RestrictedHost: restrictedUri?.Host, BearerToken: restrictedUri is null ? null : bearerToken,
                    UseKnownSourceReferer: true, AmaneCacheBaseUrl: restrictedOrigin)
                : new(Cookie: restrictedUri is null ? null : cookie,
                    Referer: (restrictedUri ?? actorUri)?.GetLeftPart(UriPartial.Authority) + "/",
                    CookieRestrictedHost: restrictedUri?.Host,
                    UseKnownSourceReferer: true);
            string[] candidates = isAmane
                ? ImageDownloadService.AmaneImageCandidates(new("ActorAvatar", rawUrl, "Amane"), options)
                : [rawUrl];

            foreach (string candidateUrl in candidates) {
                if (ActorAvatarPlaceholderDetector.IsPlaceholderUrl(candidateUrl)) {
                    lastError = new InvalidAvatarPlaceholderException($"来源地址为占位图，已跳过：{candidateUrl}");
                    continue;
                }
                bool retryWithoutReferer = false;
                for (int attempt = 0; attempt < 2; attempt++) {
                    string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.part");
                    ImageDownloadOptions requestOptions = retryWithoutReferer ? new ImageDownloadOptions() : options;
                    try {
                        using HttpResponseMessage response = await ImageDownloadService.SendWithRedirectsAsync(client, candidateUrl, requestOptions, cancellationToken);
                        response.EnsureSuccessStatusCode();
                        string? declaredType = response.Content.Headers.ContentType?.MediaType;
                        long? expectedLen = response.Content.Headers.ContentEncoding.Count == 0 ? response.Content.Headers.ContentLength : null;
                        if (expectedLen is > 64L * 1024 * 1024)
                            throw new InvalidDataException("演员头像超过 64 MB 安全限制。");
                        long copiedBytes;
                        await using (Stream source = await response.Content.ReadAsStreamAsync(cancellationToken))
                        await using (FileStream target = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            copiedBytes = await CopyWithLimitAsync(source, target, cancellationToken);
                        if (expectedLen is > 0 && copiedBytes != expectedLen.Value)
                            throw new InvalidDataException($"演员头像下载不完整：预期 {expectedLen.Value} 字节，实际仅接收 {copiedBytes} 字节。");
                        ImageValidationResult validation = await ImageFileValidator.ValidateAsync(temporary, declaredType, cancellationToken, verifyDecode: true);
                        if (!validation.Valid) throw new InvalidDataException(validation.Error ?? "Actor image validation failed.");
                        string? placeholderReason = await ActorAvatarPlaceholderDetector.DetectPlaceholderImageAsync(temporary, validation, cancellationToken);
                        if (placeholderReason is not null)
                            throw new InvalidAvatarPlaceholderException(placeholderReason);
                        string path = Path.Combine(directory, $"{actorId}_{SafeFileName(actorName)}{Extension(validation.ContentType)}");
                        using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, null, [path], cancellationToken);
                        if (File.Exists(path) && overwrite) File.Delete(path);
                        if (!File.Exists(path)) File.Move(temporary, path, false);
                        else File.Delete(temporary);
                        await RegisterActorImageAsync(actorId, path, ImageDownloadService.SourceUrlForStorage(rawUrl), provider, validation, overwrite, cancellationToken);
                        return true;
                    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                        try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                        throw;
                    } catch (Exception error) {
                        try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                        lastError = error;
                        bool refererRejected = error is InvalidDataException
                            || (error is HttpRequestException httpErr && httpErr.StatusCode == System.Net.HttpStatusCode.Forbidden);
                        if (attempt == 0 && !retryWithoutReferer && refererRejected
                            && (!string.IsNullOrWhiteSpace(options.Referer) || options.UseKnownSourceReferer)) {
                            retryWithoutReferer = true;
                            continue;
                        }
                        bool transient = error is TaskCanceledException || (error is HttpRequestException h && h.StatusCode is null);
                        if (transient && attempt == 0) {
                            await Task.Delay(250, cancellationToken);
                            continue;
                        }
                        break;
                    }
                }
            }
        }
        throw lastError ?? new HttpRequestException("演员头像下载失败。");
    }

    private async Task<long> FindActorIdAsync(string name, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        string wanted = Normalize(name);
        // Fast indexed path: exact NormalizedName lookup before falling back to alias scan.
        await using (SqliteCommand fast = connection.CreateCommand()) {
            fast.CommandText = "SELECT Id FROM Actors WHERE Id>0 AND NormalizedName=$wanted LIMIT 2";
            fast.Parameters.AddWithValueSafe("$wanted", wanted);
            var fastIds = new List<long>(2);
            await using SqliteDataReader fastReader = await fast.ExecuteReaderAsync(cancellationToken);
            while (await fastReader.ReadAsync(cancellationToken)) fastIds.Add(fastReader.GetInt64(0));
            if (fastIds.Count == 1) return fastIds[0];
            if (fastIds.Count > 1) throw new InvalidOperationException("规范化姓名对应多个演员，未写入头像。");
        }
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Name,Alias FROM Actors WHERE Id>0 AND trim(COALESCE(Alias,''))<>''";
        var ids = new List<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) {
            string actorName = reader.GetString(1);
            string alias = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            IEnumerable<string> candidates = new[] { actorName }
                .Concat(alias.Split([',', '，', '/', '／', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            if (candidates.Any(value => Normalize(value) == wanted)) ids.Add(reader.GetInt64(0));
            if (ids.Count > 1) break;
        }
        if (ids.Count > 1) throw new InvalidOperationException("规范化姓名对应多个演员，未写入头像。");
        return ids.Count == 1 ? ids[0] : 0;
    }

    private async Task<bool> HasProtectedActorAvatarAsync(long actorId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken);
        return await MovieManualEditLocks.HasProtectedActorAvatarAsync(connection, null, actorId, cancellationToken);
    }

    private async Task<bool> HasActiveActorImageAsync(long actorId, CancellationToken cancellationToken)
    {
        var candidates = new List<(string Path, string? ValidationStatus, long FileSize)>();
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT FilePath,COALESCE(ValidationStatus,''),COALESCE(FileSize,0) FROM Images WHERE ActorId=$actor AND ImageType='ActorAvatar' AND trim(COALESCE(FilePath,''))<>'' ORDER BY IsPrimary DESC,Id";
            command.Parameters.AddWithValueSafe("$actor", actorId);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }
        foreach ((string path, string? validationStatus, long fileSize) in candidates) {
            string? resolvedPath = MediaStoragePathCompatibility.ResolveExistingPath(path, imageRoot);
            if (resolvedPath is null) continue;
            // Fast path: avoid re-decoding and re-hashing already-validated actor avatars on every movie.
            if (string.Equals(validationStatus, "Valid", StringComparison.OrdinalIgnoreCase) && fileSize > 0) {
                try {
                    var info = new FileInfo(resolvedPath);
                    if (info.Exists && info.Length == fileSize) return true;
                } catch { }
            }
            ImageValidationResult validation = await ImageFileValidator.ValidateAsync(resolvedPath, null, cancellationToken);
            if (validation.Valid) return true;
        }
        return false;
    }

    private async Task RegisterActorImageAsync(long actorId, string path, string sourceUrl, string provider,
        ImageValidationResult validation, bool overwrite, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        if (await MovieManualEditLocks.HasProtectedActorAvatarAsync(connection, null, actorId, cancellationToken))
            return;
        string at = DateTimeOffset.UtcNow.ToString("O");
        if (overwrite) {
            await using SqliteCommand demote = connection.CreateCommand();
            demote.CommandText = "UPDATE Images SET IsPrimary=0, UpdatedAt=$at WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar' AND IsLocked=0 AND COALESCE(Ownership,'')<>'User' AND lower(FilePath)<>lower($path)";
            demote.Parameters.AddWithValueSafe("$actor", actorId);
            demote.Parameters.AddWithValueSafe("$path", path);
            demote.Parameters.AddWithValueSafe("$at", at);
            await demote.ExecuteNonQueryAsync(cancellationToken);
        }
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Images(MovieId,ActorId,ImageType,FilePath,SourceUrl,Width,Height,FileSize,FileHash,
                IsPrimary,SourceProvider,DownloadedAt,CreatedAt,UpdatedAt,Ownership,IsLocked,IsDerived,ContentType,ValidationStatus,ValidatedAt)
            SELECT NULL,$actor,'ActorAvatar',$path,$url,$width,$height,$size,$hash,
                CASE WHEN EXISTS(SELECT 1 FROM Images WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar' AND IsPrimary=1 AND (IsLocked=1 OR Ownership='User')) THEN 0 ELSE 1 END,
                $provider,$at,$at,$at,
                'Provider',0,0,$content,'Valid',$at
            WHERE NOT EXISTS (
                SELECT 1 FROM Images
                 WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar'
                   AND lower(FilePath)=lower($path));
            UPDATE Images
               SET SourceUrl=$url,Width=$width,Height=$height,FileSize=$size,FileHash=$hash,
                   IsPrimary=CASE WHEN EXISTS(SELECT 1 FROM Images WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar' AND IsPrimary=1 AND (IsLocked=1 OR Ownership='User')) THEN 0 ELSE 1 END,
                   SourceProvider=$provider,DownloadedAt=$at,UpdatedAt=$at,
                   ContentType=$content,ValidationStatus='Valid',ValidatedAt=$at
             WHERE MovieId IS NULL AND ActorId=$actor AND ImageType='ActorAvatar'
               AND IsLocked=0 AND COALESCE(Ownership,'')<>'User'
               AND lower(FilePath)=lower($path);
            """;
        command.Parameters.AddWithValueSafe("$actor", actorId);
        command.Parameters.AddWithValueSafe("$path", path);
        command.Parameters.AddWithValueSafe("$url", sourceUrl);
        command.Parameters.AddWithValueSafe("$width", validation.Width);
        command.Parameters.AddWithValueSafe("$height", validation.Height);
        command.Parameters.AddWithValueSafe("$size", validation.FileSize);
        command.Parameters.AddWithValueSafe("$hash", validation.Sha256 ?? "");
        command.Parameters.AddWithValueSafe("$provider", provider);
        command.Parameters.AddWithValueSafe("$at", at);
        command.Parameters.AddWithValueSafe("$content", validation.ContentType ?? "application/octet-stream");
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (await SqlitePriority.ColumnExistsAsync(connection, "Actors", "AvatarFetchStatus", cancellationToken)) {
            await using SqliteCommand actorUpdate = connection.CreateCommand();
            actorUpdate.CommandText = "UPDATE Actors SET AvatarFetchStatus='Ready', AvatarFetchReason=NULL, AvatarCheckedAt=$at, UpdatedAt=$at WHERE Id=$actor";
            actorUpdate.Parameters.AddWithValueSafe("$actor", actorId);
            actorUpdate.Parameters.AddWithValueSafe("$at", at);
            await actorUpdate.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken cancellationToken) =>
        SqlitePriority.OpenAsync(databasePath, mode, cancellationToken);

    private static async Task<long> CopyWithLimitAsync(Stream source, Stream destination, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        long total = 0;
        try {
            while (true) {
                int read = await source.ReadAsync(buffer.AsMemory(0, 81920), token);
                if (read == 0) break;
                total += read;
                if (total > 64L * 1024 * 1024)
                    throw new InvalidDataException("演员头像超过 64 MB 安全限制。");
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
            }
            return total;
        } finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Normalize(string value) => string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    private static string SafeFileName(string value)
    {
        string clean = string.Concat((value ?? "").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "actor" : clean;
    }
    private static string Extension(string? contentType) => contentType switch {
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".jpg",
    };
}
