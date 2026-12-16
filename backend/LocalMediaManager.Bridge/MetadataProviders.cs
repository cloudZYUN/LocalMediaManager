using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace LocalMediaManager.Bridge;

public sealed record ActorImageMetadata(string Name, string ImageUrl, string? Provider = null);
public sealed record MetadataSearchResult(string Provider, string ExternalId, string Code, string? Title,
    string? ReleaseDate = null, string? CoverUrl = null, string? Source = null);
public sealed record JavBusUrlTestCommand(string Url, string? Cookie = null, int TimeoutSeconds = 15,
    ProviderNetworkSettingsDto? Network = null);
public sealed record MetadataImage(string Type, string Url, string? Provider = null);
public sealed record ProviderMetadata(
    string Provider, string ExternalId, string Code, string? Title, string? Description,
    string? Director, string? Studio, string? Publisher, string? Series, int? DurationSeconds,
    string? ReleaseDate, string? WebUrl, IReadOnlyList<string> Genres, IReadOnlyList<string> Actors,
    IReadOnlyList<MetadataImage> Images, decimal? Rating = null, string? OriginalTitle = null,
    string? Country = null, IReadOnlyList<ActorImageMetadata>? ActorImages = null,
    double Confidence = 0, IReadOnlyDictionary<string, string>? FieldSources = null,
    string? RawResponseHash = null, string? ErrorCode = null, string? ErrorMessage = null,
    IReadOnlyList<MetadataImage>? FallbackImages = null)
{
    public bool CacheHit { get; init; }
}

internal static class MetadataRatingNormalizer
{
    private static readonly string[] FivePointSites = [
        "dmm", "fanza", "mgs", "mgstage", "javdb", "fc2", "fc2club", "fc2ppvdb",
        "heyzo", "1pondo", "carib", "caribbeancom", "caribbeancompr", "10musume",
        "pacopacomama", "duga", "getchu", "r18", "r18dev", "jav321", "avbase",
    ];

    public static bool IsFivePointSite(string? siteOrUrl)
    {
        if (string.IsNullOrWhiteSpace(siteOrUrl)) return false;
        string lower = siteOrUrl.Trim().ToLowerInvariant();
        if (lower.Contains("javlibrary", StringComparison.Ordinal)
            || lower.Contains("imdb", StringComparison.Ordinal)
            || lower.Contains("tmdb", StringComparison.Ordinal))
            return false;
        return FivePointSites.Any(token => lower.Contains(token, StringComparison.Ordinal));
    }

    public static decimal? NormalizeToTenPoint(decimal? raw, bool fivePointScale = false)
    {
        if (raw is not > 0m || raw > 100m) return null;
        decimal value = raw.Value;
        if (value > 10m)
            return Math.Round(value / 10m, 2, MidpointRounding.AwayFromZero);
        if (fivePointScale && value <= 5m)
            return Math.Round(value * 2m, 2, MidpointRounding.AwayFromZero);
        return Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    public static bool IsPublicHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        return !ProviderHttpClients.IsInternalHost(uri.Host);
    }

    public static string? FirstPublicUrl(params string?[] values) =>
        values.FirstOrDefault(IsPublicHttpUrl)?.Trim();
}

public static class ProviderMetadataEvidence
{
    public static bool HasUsefulMetadata(ProviderMetadata value) =>
        !string.IsNullOrWhiteSpace(value.Title)
        || !string.IsNullOrWhiteSpace(value.OriginalTitle)
        || !string.IsNullOrWhiteSpace(value.Description)
        || !string.IsNullOrWhiteSpace(value.Director)
        || !string.IsNullOrWhiteSpace(value.Studio)
        || !string.IsNullOrWhiteSpace(value.Publisher)
        || !string.IsNullOrWhiteSpace(value.Series)
        || !string.IsNullOrWhiteSpace(value.ReleaseDate)
        || value.DurationSeconds is > 0
        || value.Rating is > 0
        || value.Actors.Count > 0
        || value.Genres.Count > 0
        || value.Images.Count > 0;

    public static ProviderMetadata Attach(ProviderMetadata metadata, string source, string rawResponse, double confidence)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Code"] = source };
        Add(fields, "Title", metadata.Title, source); Add(fields, "OriginalTitle", metadata.OriginalTitle, source);
        Add(fields, "Plot", metadata.Description, source); Add(fields, "Director", metadata.Director, source);
        Add(fields, "Studio", metadata.Studio, source); Add(fields, "Publisher", metadata.Publisher, source);
        Add(fields, "Series", metadata.Series, source); Add(fields, "ReleaseDate", metadata.ReleaseDate, source);
        Add(fields, "Country", metadata.Country, source);
        if (metadata.DurationSeconds is > 0) fields["Duration"] = source;
        if (metadata.Rating is > 0) fields["Rating"] = source;
        if (metadata.Actors.Count > 0) fields["Actors"] = source;
        if (metadata.Genres.Count > 0) fields["Genres"] = source;
        foreach (string type in metadata.Images.Where(image => !string.IsNullOrWhiteSpace(image.Url))
                     .Select(image => MediaStoragePathResolver.NormalizeResourceType(image.Type)).Distinct(StringComparer.OrdinalIgnoreCase))
            fields[type] = source;
        return metadata with {
            Confidence = Math.Clamp(confidence, 0, 1),
            FieldSources = fields,
            RawResponseHash = Sha256(rawResponse),
        };
    }

    public static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? ""))).ToLowerInvariant();

    private static void Add(Dictionary<string, string> fields, string name, string? value, string source)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields[name] = source;
    }
}

public interface IMetadataProvider
{
    string Name { get; }
    Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext settings, CancellationToken cancellationToken);
    Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext settings, CancellationToken cancellationToken);
    Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken);
    Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext settings, CancellationToken cancellationToken);
}

public interface IImageFallbackProvider
{
    Task<IReadOnlyList<MetadataImage>> FindAlternateImagesAsync(string code, MetadataProviderContext settings,
        IReadOnlyList<ImageDownloadFailure> failures, CancellationToken cancellationToken);
}

public sealed class MetadataNoResultException(string message, bool stableResourceFailure = true) : InvalidOperationException(message)
{
    public bool StableResourceFailure { get; } = stableResourceFailure;
}

public sealed class MetadataFieldUnsupportedException(string message) : InvalidOperationException(message);
public sealed class MetadataProviderBlockedException(string message) : InvalidOperationException(message);

public static class MetadataTitlePolicy
{
    public static bool IsPlaceholderTitle(string? title, string? code, string? moviePath = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        string clean = title.Trim();
        if (clean is "未知" or "未知标题" or "无标题" or "未命名" or "-" or "N/A" or "n/a") return true;
        string normalizedTitle = Normalize(clean);
        if (normalizedTitle.Length == 0) return true;
        if (clean.Contains('/') || clean.Contains('\\')
            || Regex.IsMatch(clean, @"\.(mp4|mkv|avi|wmv|mov|ts|m2ts|flv|webm)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return true;
        string normalizedCode = Normalize(code);
        if (normalizedCode.Length > 0 && normalizedTitle == normalizedCode) return true;
        if (normalizedCode.Length > 0 && IsSuffixedCodePlaceholder(clean, code)) return true;
        if (!string.IsNullOrWhiteSpace(moviePath)) {
            try {
                string fileName = Path.GetFileName(moviePath);
                string stem = Path.GetFileNameWithoutExtension(fileName);
                if (normalizedTitle == Normalize(fileName) || normalizedTitle == Normalize(stem)) return true;
                // A raw filename plus extension is never a meaningful metadata title.
                if (clean.EndsWith(Path.GetExtension(moviePath), StringComparison.OrdinalIgnoreCase)
                    && normalizedTitle.StartsWith(Normalize(stem), StringComparison.Ordinal)) return true;
            } catch { }
        }
        return false;
    }

    private static readonly HashSet<string> PlaceholderSuffixTokens = new(StringComparer.OrdinalIgnoreCase) {
        "c", "uc", "u", "unc", "uncensored", "ch", "chs", "cht", "sub", "subtitle",
        "ltx", "ltxmax", "lxt", "umr", "pj", "restored",
        "hd", "fhd", "4k", "uhd", "1080p", "2160p", "720p", "vr",
        "leak", "leaked", "hack", "hacked", "crack", "cracked", "ai", "decensored",
        "cd1", "cd2", "cd3", "cd4", "cd5", "cd6", "part1", "part2", "part3", "part4",
        "a", "b", "d", "1", "2", "3", "4",
    };

    private static bool IsSuffixedCodePlaceholder(string cleanTitle, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        string cleanCode = code.Trim();
        if (cleanCode.Length == 0 || cleanTitle.Length <= cleanCode.Length) return false;
        if (!cleanTitle.StartsWith(cleanCode, StringComparison.OrdinalIgnoreCase)) return false;
        string tail = cleanTitle[cleanCode.Length..].Trim();
        if (tail.Length == 0) return true;
        // Require a separator or bracket right after the code so real titles
        // starting with the code as prose aren't misclassified.
        char first = cleanTitle[cleanCode.Length];
        if (first is not ('-' or '_' or '.' or ' ' or '[' or '(' or '【' or '（')) return false;
        string[] tokens = tail.Split(['-', '_', '.', ' ', '[', ']', '(', ')', '【', '】', '（', '）', '+'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length > 0 && tokens.All(PlaceholderSuffixTokens.Contains);
    }

    private static string Normalize(string? value) => new((value ?? string.Empty)
        .Where(char.IsLetterOrDigit)
        .Select(char.ToLowerInvariant)
        .ToArray());
}

/// <summary>
/// One source of truth for "this movie still needs provider data". Kept independent
/// from health-defect rules (which intentionally do not treat rating as a defect).
/// </summary>
public static class MetadataCompletenessPolicy
{
    public static IReadOnlyList<string> MissingFields(ProviderMetadata? metadata, string? moviePath = null,
        bool includeWeakGenres = false)
    {
        var missing = new List<string>();
        if (metadata is null) {
            missing.AddRange(["Title", "Rating", "Preview", "Description", "Series", "Director", "Duration", "Genres", "Actors", "Poster", "Fanart", "ReleaseDate", "Studio"]);
            return missing;
        }
        if (MetadataTitlePolicy.IsPlaceholderTitle(metadata.Title, metadata.Code, moviePath)) missing.Add("Title");
        if (metadata.Rating is not > 0) missing.Add("Rating");
        if (!HasImage(metadata.Images, "Preview")) missing.Add("Preview");
        if (string.IsNullOrWhiteSpace(metadata.Description)) missing.Add("Description");
        if (string.IsNullOrWhiteSpace(metadata.Series)) missing.Add("Series");
        if (string.IsNullOrWhiteSpace(metadata.Director)) missing.Add("Director");
        if (metadata.DurationSeconds is not > 0) missing.Add("Duration");
        if (metadata.Genres.Count == 0 || (includeWeakGenres && metadata.Genres.Count < 2)) missing.Add("Genres");
        if (metadata.Actors.Count == 0) missing.Add("Actors");
        if (!HasImage(metadata.Images, "Poster")) missing.Add("Poster");
        if (!HasImage(metadata.Images, "Fanart")) missing.Add("Fanart");
        if (string.IsNullOrWhiteSpace(metadata.ReleaseDate)) missing.Add("ReleaseDate");
        if (string.IsNullOrWhiteSpace(metadata.Studio) && string.IsNullOrWhiteSpace(metadata.Publisher)) missing.Add("Studio");
        return missing;
    }

    public static bool HasCompletableGap(ProviderMetadata? metadata, string? moviePath = null) =>
        MissingFields(metadata, moviePath, includeWeakGenres: true).Count > 0;

    public static bool HasImage(IReadOnlyList<MetadataImage>? images, string type) =>
        images is not null && images.Any(image => !string.IsNullOrWhiteSpace(image.Url)
            && MediaStoragePathResolver.NormalizeResourceType(image.Type).Equals(type, StringComparison.OrdinalIgnoreCase));
}

public static class MetadataProviderCapabilities
{
    public static IReadOnlySet<string> For(string provider) => ProviderCatalog.Fields(provider);

    public static bool SupportsAny(string provider, IReadOnlySet<string>? requested)
    {
        if (requested is null || requested.Count == 0) return true;
        HashSet<string> normalized = Normalize(requested);
        return normalized.Count == 0 || normalized.Overlaps(For(provider));
    }

    public static bool Satisfies(ProviderMetadata metadata, IReadOnlySet<string>? requested)
    {
        if (requested is null || requested.Count == 0) return false;
        foreach (string field in Normalize(requested)) {
            bool present = field switch {
                "Title" => !MetadataTitlePolicy.IsPlaceholderTitle(metadata.Title, metadata.Code),
                "OriginalTitle" => !string.IsNullOrWhiteSpace(metadata.OriginalTitle),
                "Actors" => metadata.Actors.Count > 0,
                "Genres" => metadata.Genres.Count > 0,
                "Director" => !string.IsNullOrWhiteSpace(metadata.Director),
                "Studio" => !string.IsNullOrWhiteSpace(metadata.Studio) || !string.IsNullOrWhiteSpace(metadata.Publisher),
                "Publisher" => !string.IsNullOrWhiteSpace(metadata.Publisher),
                "Series" => !string.IsNullOrWhiteSpace(metadata.Series),
                "ReleaseDate" => !string.IsNullOrWhiteSpace(metadata.ReleaseDate),
                "Duration" => metadata.DurationSeconds is > 0,
                "Rating" => metadata.Rating is > 0,
                "Description" => !string.IsNullOrWhiteSpace(metadata.Description),
                "Poster" or "Fanart" or "Preview" or "Screenshot" => metadata.Images.Any(image =>
                    !string.IsNullOrWhiteSpace(image.Url)
                    && MediaStoragePathResolver.NormalizeResourceType(image.Type).Equals(field, StringComparison.OrdinalIgnoreCase)),
                _ => true,
            };
            if (!present) return false;
        }
        return true;
    }

    private static HashSet<string> Normalize(IEnumerable<string> fields) => fields
        .Select(field => field.Equals("Tags", StringComparison.OrdinalIgnoreCase) ? "Genres" : field)
        .Where(field => !field.Equals("NFO", StringComparison.OrdinalIgnoreCase))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

}
public sealed class MetaTubeProvider(IHttpClientFactory? clients = null) : IMetadataProvider
{
    private static readonly string[] ProviderPreference = ["FANZA", "MGS", "JavBus", "JAV321", "AVBASE"];
    private int consecutiveEmptySearches;
    private long lastProxyHintLoggedTicks;
    public string Name => "MetaTube";
    public int ConsecutiveEmptySearches => Volatile.Read(ref consecutiveEmptySearches);
    public const string ConsecutiveEmptyProxyHint =
        "MetaTube 连续多次搜索返回空结果/404，可能是容器未能通过代理访问外网数据源；请检查「设置 → 刮削与插件 → 外网刮削与更新代理」，如为旧容器请重新应用同步服务配置。";

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext context, CancellationToken cancellationToken)
    {
        MetaTubeSettingsDto settings = context.MetaTube;
        using HttpClient client = CreateClient(settings, context.NetworkSettings, context.DeepRetry);
        IReadOnlyList<string> queryCandidates = MovieNumberFallback.QueryCandidates(NormalizeCode(code));
        if (queryCandidates.Count == 0) return [];

        var results = new List<MetadataSearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var acceptedTargets = new HashSet<string>(queryCandidates.Select(Comparable), StringComparer.OrdinalIgnoreCase);

        foreach (string query in queryCandidates) {
            IReadOnlyList<MetadataSearchResult> round = await SearchSingleAsync(client, settings, query, context, cancellationToken);
            foreach (MetadataSearchResult item in round) {
                if (seen.Add($"{item.Provider}\0{item.ExternalId}"))
                    results.Add(item);
            }
            string comparableQuery = Comparable(query);
            bool hasDirectOrFallbackMatch = round.Any(item =>
                acceptedTargets.Contains(Comparable(item.Code))
                || acceptedTargets.Contains(Comparable(item.ExternalId))
                || Comparable(item.Code) == comparableQuery);
            if (hasDirectOrFallbackMatch)
                break;
        }

        if (results.Count > 0) {
            Interlocked.Exchange(ref consecutiveEmptySearches, 0);
        } else {
            int streak = Interlocked.Increment(ref consecutiveEmptySearches);
            if (streak >= 3) {
                long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
                long prevTicks = Volatile.Read(ref lastProxyHintLoggedTicks);
                if (nowTicks - prevTicks >= TimeSpan.FromMinutes(5).Ticks
                    && Interlocked.CompareExchange(ref lastProxyHintLoggedTicks, nowTicks, prevTicks) == prevTicks) {
                    RuntimeLogHub.WriteApp("WARN", "metatube.proxy_hint", $"{ConsecutiveEmptyProxyHint}（连续空结果 {streak} 次）");
                }
                if (context.ProviderLog is not null)
                    await context.ProviderLog(Name, $"{ConsecutiveEmptyProxyHint}（连续 {streak} 次）", cancellationToken);
            }
        }

        string primaryTarget = Comparable(code);
        return results
            .OrderByDescending(result => Comparable(result.Code) == primaryTarget)
            .ThenByDescending(result => acceptedTargets.Contains(Comparable(result.Code)) || acceptedTargets.Contains(Comparable(result.ExternalId)))
            .ThenBy(result => Array.FindIndex(ProviderPreference, provider => provider.Equals(result.Provider, StringComparison.OrdinalIgnoreCase)) is int index && index >= 0 ? index : int.MaxValue)
            .ToArray();
    }

    private async Task<IReadOnlyList<MetadataSearchResult>> SearchSingleAsync(HttpClient client, MetaTubeSettingsDto settings,
        string queryCode, MetadataProviderContext context, CancellationToken cancellationToken)
    {
        using JsonDocument document = await GetJsonAsync(client,
            new Uri(new Uri(settings.BaseUrl), $"v1/movies/search?q={Uri.EscapeDataString(queryCode)}&fallback=True"), cancellationToken, notFoundAsEmpty: true);
        if (context.ResponseCapture is not null)
            await context.ResponseCapture(Name, "json", document.RootElement.GetRawText(), cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return [];
        var results = new List<MetadataSearchResult>();
        foreach (JsonElement item in data.EnumerateArray()) {
            string provider = String(item, "provider");
            string id = String(item, "id");
            string number = String(item, "number");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(provider)) continue;
            // A missing source number is not evidence that this result matches the query.
            // The detail endpoint may still supply a verifiable number.
            string? releaseDate = NormalizeDate(NullableString(item, "release_date"));
            string? coverUrl = FirstImageUrl(item, settings.BaseUrl, "thumb_url", "cover_url", "big_thumb_url", "big_cover_url");
            results.Add(new(provider, id, JavBusCode.Normalize(NormalizeCode(number)), NullableString(item, "title"),
                releaseDate, coverUrl is null ? null : StripFragment(coverUrl), "MetaTube"));
        }
        return results;
    }

    public async Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext context, CancellationToken cancellationToken)
    {
        MetaTubeSettingsDto settings = context.MetaTube;
        using HttpClient client = CreateClient(settings, context.NetworkSettings, context.DeepRetry);
        Uri detailUrl = new(new Uri(settings.BaseUrl), $"v1/movies/{Uri.EscapeDataString(result.Provider)}/{Uri.EscapeDataString(result.ExternalId)}?lazy=True");
        using JsonDocument document = await GetJsonAsync(client, detailUrl, cancellationToken);
        if (context.ResponseCapture is not null)
            await context.ResponseCapture(Name, "json", document.RootElement.GetRawText(), cancellationToken);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("data", out JsonElement missing) && missing.ValueKind == JsonValueKind.Null)
            return null;
        JsonElement movie = root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object ? data : root;
        string code = JavBusCode.Normalize(NormalizeCode(String(movie, "number")));
        if (string.IsNullOrWhiteSpace(code)) code = result.Code;
        if (string.IsNullOrWhiteSpace(code)) return null;
        string? releaseDate = NormalizeDate(NullableString(movie, "release_date"));
        int? runtimeMinutes = NullableInt(movie, "runtime");
        decimal? rating = MetadataRatingNormalizer.NormalizeToTenPoint(NullableDecimal(movie, "score"), fivePointScale: true)
            ?? MetadataRatingNormalizer.NormalizeToTenPoint(NullableDecimal(movie, "rating"), fivePointScale: false);
        string evidenceSource = $"MetaTube/{result.Provider}";
        string? directCover = FirstUrl(movie, "big_cover_url", "cover_url", "big_thumb_url", "thumb_url");
        string? fanart = FirstUrl(movie, "backdrop_url", "fanart_url", "background_url", "landscape_url")
            ?? FirstUrl(movie, "big_cover_url", "cover_url");
        MetadataImage[] previewImages = movie.TryGetProperty("preview_images", out JsonElement previews) && previews.ValueKind == JsonValueKind.Array
            ? previews.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()).Where(IsHttpUrl).Select(value => new MetadataImage("Preview", StripFragment(value!), evidenceSource)).Take(30).ToArray()
            : [];
        string? primary = null;
        if (!string.IsNullOrWhiteSpace(directCover) || !string.IsNullOrWhiteSpace(fanart) || previewImages.Length > 0) {
            primary = !string.IsNullOrWhiteSpace(result.Provider) && !string.IsNullOrWhiteSpace(result.ExternalId)
                ? new Uri(new Uri(settings.BaseUrl), $"v1/images/primary/{Uri.EscapeDataString(result.Provider)}/{Uri.EscapeDataString(result.ExternalId)}").ToString()
                : directCover;
        }
        var images = new List<MetadataImage>();
        if (!string.IsNullOrWhiteSpace(primary)) images.Add(new("Poster", StripFragment(primary), evidenceSource));
        MetadataImage[] fallbackImages = !string.IsNullOrWhiteSpace(directCover)
            && !string.Equals(StripFragment(directCover), StripFragment(primary ?? ""), StringComparison.OrdinalIgnoreCase)
                ? [new("Poster", StripFragment(directCover), evidenceSource)] : [];
        if (!string.IsNullOrWhiteSpace(fanart)) images.Add(new("Fanart", StripFragment(fanart), evidenceSource));
        if (string.IsNullOrWhiteSpace(fanart)) {
            string? fallbackFanart = previewImages.FirstOrDefault()?.Url ?? primary;
            if (!string.IsNullOrWhiteSpace(fallbackFanart)) images.Add(new("Fanart", fallbackFanart, evidenceSource));
        }
        images.AddRange(previewImages);
        var metadata = new ProviderMetadata(
            result.Provider, result.ExternalId, code, NullableString(movie, "title"), NullableString(movie, "summary"),
            NullableString(movie, "director"), NullableString(movie, "maker"), NullableString(movie, "label"),
            NullableString(movie, "series"), runtimeMinutes is > 0 ? runtimeMinutes * 60 : null, releaseDate,
            NullableString(movie, "homepage") ?? detailUrl.ToString(), Strings(movie, "genres"), ActorNames(movie),
            images.DistinctBy(image => $"{image.Type}\u0000{image.Url}", StringComparer.OrdinalIgnoreCase).ToArray(),
            Rating: rating,
            ActorImages: ActorImages(movie, settings.BaseUrl), FallbackImages: fallbackImages);
        metadata = ProviderMetadataEvidence.Attach(metadata, evidenceSource, movie.GetRawText(),
            Comparable(code) == Comparable(result.Code) ? 0.98 : 0.85);
        return HasUsefulMetadata(metadata) ? metadata : null;
    }

    public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) =>
        Task.FromResult(metadata.Images);

    public async Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext context, CancellationToken cancellationToken)
    {
        MetaTubeSettingsDto settings = context.MetaTube;
        var watch = Stopwatch.StartNew();
        try {
            // MetaTube exposes its service/version document at the configured base URL.
            // Keep availability independent from any external metadata provider: a
            // provider search can legitimately return 404 even while the container is
            // reachable.  Older compatible builds may also answer 404 at the base
            // route, which still proves that DNS, TCP and the MetaTube HTTP server are
            // alive; transport failures and 5xx responses remain unavailable.
            Uri uri = HealthEndpoint(settings.BaseUrl);
            string networkTrace = await ProviderNetworkDiagnostics.ProbeHttpAsync(Name, uri, Math.Clamp(settings.TimeoutSeconds, 5, 180),
                ProviderNetworkDiagnostics.JsonHeaders, cancellationToken, ProviderHttpClients.ForEndpoint(uri.AbsoluteUri, context.NetworkSettings));
            string trace = $"Health Endpoint: {uri.AbsolutePath} -> {networkTrace}";
            watch.Stop();
            bool success = IsHealthyTrace(networkTrace);
            return new(success, Name, trace, watch.ElapsedMilliseconds);
        } catch (Exception error) when (error is HttpRequestException or TaskCanceledException) {
            watch.Stop();
            return new(false, Name, error is TaskCanceledException ? "连接超时。" : error.Message, watch.ElapsedMilliseconds);
        }
    }

    internal static Uri HealthEndpoint(string baseUrl) => new(baseUrl.Trim().TrimEnd('/') + "/");

    internal static bool IsHealthyTrace(string trace) =>
        Regex.IsMatch(trace, @"\bHTTP (?:2\d\d|3\d\d|404)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private HttpClient CreateClient(MetaTubeSettingsDto settings, ProviderNetworkSettingsDto network, bool deepRetry = false)
    {
        int effectiveTimeout = deepRetry
            ? Math.Clamp(settings.TimeoutSeconds, 10, 30)
            : Math.Clamp(settings.TimeoutSeconds, 8, 25);
        ProviderNetworkSettingsDto effectiveNetwork = ProviderHttpClients.ForEndpoint(settings.BaseUrl, network);
        HttpClient client = clients is not null && network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)
            ? clients.CreateClient("MetaTube")
            : ProviderHttpClients.Create(effectiveTimeout, effectiveNetwork);
        client.Timeout = TimeSpan.FromSeconds(effectiveTimeout);
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LocalMediaManager", ProductVersion.Current));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, Uri uri, CancellationToken cancellationToken,
        bool notFoundAsEmpty = false)
    {
        Exception? lastError = null;
        const int maxAttempts = 2;
        for (int attempt = 0; attempt < maxAttempts; attempt++) {
            try {
                using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return JsonDocument.Parse(notFoundAsEmpty ? "{\"data\":[]}" : "{\"data\":null}");
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"MetaTube 请求失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                        null,
                        response.StatusCode);
                await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                try { return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken); }
                catch (JsonException error) { throw new InvalidDataException("MetaTube 返回了无法解析的 JSON。", error); }
            } catch (Exception error) when (IsRetryableMetaTubeFailure(error, cancellationToken)) {
                lastError = error;
                if (attempt < maxAttempts - 1) await Task.Delay(350, cancellationToken);
            } catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested) {
                lastError = error;
                break;
            }
        }
        if (lastError is HttpRequestException { StatusCode: not null } httpError)
            throw new ProviderNetworkException("MetaTube", uri, httpError.Message, httpError);
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(TimeSpan.FromSeconds(2));
        string trace = await ProviderNetworkDiagnostics.ProbeAsync("MetaTube", uri, 2,
            ProviderNetworkDiagnostics.JsonHeaders, probeCts.Token);
        throw new ProviderNetworkException("MetaTube", uri, $"MetaTube 请求失败：{lastError?.Message ?? "未知错误"}。{trace}", lastError);
    }

    private static bool IsRetryableMetaTubeFailure(Exception error, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (error is TaskCanceledException) return false;
        if (error is HttpRequestException http) {
            return http.StatusCode is null
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout
                or (HttpStatusCode)429;
        }
        return false;
    }

    private static bool HasUsefulMetadata(ProviderMetadata value) => ProviderMetadataEvidence.HasUsefulMetadata(value);
    private static string NormalizeCode(string value)
    {
        string collapsed = string.Join(' ', (value ?? "").Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return JavBusCode.NormalizePreservingUncensoredSeparator(collapsed);
    }
    private static string Comparable(string value) => JavBusCode.ComparableKeyPreservingUncensoredSeparator(NormalizeCode(value));
    private static string String(JsonElement source, string name) => NullableString(source, name) ?? "";
    private static string? NullableString(JsonElement source, string name) =>
        source.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;
    private static int? NullableInt(JsonElement source, string name) {
        if (!source.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)) return number;
        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number) ? number : null;
    }
    private static decimal? NullableDecimal(JsonElement source, string name) {
        if (!source.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number)) return number;
        return value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out number) ? number : null;
    }
    private static IReadOnlyList<string> Strings(JsonElement source, string name) {
        if (!source.TryGetProperty(name, out JsonElement values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()?.Trim()).Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static IReadOnlyList<string> ActorNames(JsonElement source) {
        if (!source.TryGetProperty("actors", out JsonElement values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Select(value => value.ValueKind switch {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => FirstString(value, "name", "jp_name", "ja_name", "display_name", "title"),
            _ => null,
        }).Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static IReadOnlyList<ActorImageMetadata> ActorImages(JsonElement source, string baseUrl) {
        var result = new List<ActorImageMetadata>();
        if (source.TryGetProperty("actors", out JsonElement actors) && actors.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement actor in actors.EnumerateArray()) {
                if (actor.ValueKind != JsonValueKind.Object) continue;
                AddActorImage(result, actor, baseUrl, "name", "jp_name", "ja_name", "display_name", "title");
            }
        }
        foreach (string groupName in new[] { "actor_images", "actorImages", "actor_avatars", "actorAvatars" }) {
            if (!source.TryGetProperty(groupName, out JsonElement values) || values.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement item in values.EnumerateArray()) {
                if (item.ValueKind == JsonValueKind.Object) AddActorImage(result, item, baseUrl, "name", "actor", "actress", "jp_name", "ja_name", "display_name", "title");
            }
        }
        return result.DistinctBy(value => $"{value.Name}\u0000{value.ImageUrl}", StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static void AddActorImage(List<ActorImageMetadata> result, JsonElement source, string baseUrl, params string[] nameKeys) {
        string? name = FirstString(source, nameKeys);
        string? image = FirstImageUrl(source, baseUrl, "image_url", "avatar_url", "photo_url", "portrait_url", "thumbnail_url", "thumb_url", "url", "image", "avatar", "photo", "portrait", "thumbnail");
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(image))
            result.Add(new(name.Trim(), StripFragment(image), "MetaTube"));
    }
    private static string? FirstImageUrl(JsonElement source, string baseUrl, params string[] names) {
        foreach (string name in names) {
            string? value = NullableString(source, name);
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (IsHttpUrl(value)) return value;
            if (Uri.TryCreate(new Uri(baseUrl), value, out Uri? relative) && relative.Scheme is "http" or "https") return relative.ToString();
        }
        return null;
    }
    private static string? FirstString(JsonElement source, params string[] names) =>
        names.Select(name => NullableString(source, name)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    private static string? FirstUrl(JsonElement source, params string[] names) => names.Select(name => NullableString(source, name)).FirstOrDefault(IsHttpUrl);
    private static bool IsHttpUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https";
    private static string StripFragment(string value) { int index = value.IndexOf('#'); return index >= 0 ? value[..index] : value; }
    private static string? NormalizeDate(string? value) {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime date) && date.Year > 1900
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    }
}

public sealed class CompositeMetadataProvider(AmaneProvider amane, MetaTubeProvider metaTube, JavBusProvider javBus,
    IMovieNumberExtractor? movieNumberExtractor = null, AdaptiveMetadataConcurrency? adaptiveConcurrency = null,
    AiMetadataService? aiService = null) : IMetadataProvider, IImageFallbackProvider
{
    private readonly AiMetadataService? aiService = aiService;
    private readonly ProviderManager providerManager = new(
        new IMetadataProvider[] { amane, metaTube, javBus }, movieNumberExtractor);
    public string Name => "Metadata";

    public CompositeMetadataProvider(ProviderManager providerManager, AmaneProvider amane, MetaTubeProvider metaTube,
        JavBusProvider javBus, IMovieNumberExtractor? movieNumberExtractor = null, AdaptiveMetadataConcurrency? adaptiveConcurrency = null,
        AiMetadataService? aiService = null)
        : this(amane, metaTube, javBus, movieNumberExtractor, adaptiveConcurrency, aiService)
    {
        this.providerManager = providerManager;
    }

    // Compatibility constructor for existing tests and callers that do not need Amane explicitly.
    public CompositeMetadataProvider(MetaTubeProvider metaTube, JavBusProvider javBus,
        IMovieNumberExtractor? movieNumberExtractor = null)
        : this(new AmaneProvider(), metaTube, javBus, movieNumberExtractor, null, null) { }

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        if (!Ordered(settings).Any())
            throw new MetadataProviderBlockedException("当前没有可用于此影片的元数据来源；请检查已启用 Provider 的健康状态。");
        if (string.IsNullOrWhiteSpace(settings.PreferredSource))
            return [new("Composite", code, code, null)];
        var providers = Ordered(settings).ToArray();
        if (providers.Length == 0)
            throw new InvalidOperationException("当前网络检测没有可用的元数据来源，本次同步已跳过不可达 Provider。");
        var results = new List<MetadataSearchResult>();
        foreach (IProviderSdk provider in providers) {
            try {
                IReadOnlyList<MetadataSearchResult> found = await SearchSourceAsync(provider, code, settings, cancellationToken);
                results.AddRange(found);
                if (found.Count > 0 && !string.IsNullOrWhiteSpace(settings.PreferredSource)) break;
            } catch (Exception error) when (error is not OperationCanceledException && string.IsNullOrWhiteSpace(settings.PreferredSource)) {
                results.Add(new($"__error:{provider.Descriptor.Name}", error.Message, code, null));
            }
        }
        MetadataSearchResult[] errors = results.Where(value => value.Provider.StartsWith("__error:", StringComparison.Ordinal)).ToArray();
        results.RemoveAll(value => value.Provider.StartsWith("__error:", StringComparison.Ordinal));
        if (results.Count == 0 && errors.Length > 0)
            throw new HttpRequestException("All metadata providers failed: " + string.Join(" | ", errors.Select(value => $"{value.Provider[8..]}: {value.ExternalId}")));
        return results;
    }

    public async Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        string targetSource = !string.IsNullOrWhiteSpace(result.Source)
            ? result.Source
            : !string.IsNullOrWhiteSpace(settings.PreferredSource)
                ? settings.PreferredSource
                : ResolveSourceName(result.Provider);
        IProviderSdk provider = providerManager.Resolve(targetSource);
        if (result.Provider.Equals("Composite", StringComparison.OrdinalIgnoreCase))
            return await CompositeAsync(result.Code, settings, cancellationToken);
        if (provider.Descriptor.Name.Equals("JavBus", StringComparison.OrdinalIgnoreCase) || !settings.JavBus.Enabled || !string.IsNullOrWhiteSpace(settings.PreferredSource))
            return await GetDetailSourceAsync(provider, result, settings, cancellationToken);

        ProviderMetadata? primary = null;
        Exception? primaryError = null;
        try {
            primary = await GetDetailSourceAsync(provider, result, settings, cancellationToken);
        } catch (Exception error) when (error is not OperationCanceledException) {
            primaryError = error;
        }

        if (primary is not null && !settings.DeepRetry && !NeedsJavBusSupplement(primary))
            return primary;

        ProviderMetadata? fallback = await TryJavBusAsync(result.Code, settings, cancellationToken);
        if (primary is null) {
            if (fallback is not null) return fallback;
            if (primaryError is not null) throw primaryError;
            return null;
        }
        return fallback is null ? primary : Merge(primary, fallback);
    }

    public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) =>
        Task.FromResult(metadata.Images);

    public async Task<IReadOnlyList<MetadataImage>> FindAlternateImagesAsync(string code, MetadataProviderContext settings,
        IReadOnlyList<ImageDownloadFailure> failures, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.PreferredSource) || failures.Count == 0) return [];
        string[] needed = failures.Select(failure => MediaStoragePathResolver.NormalizeResourceType(failure.Type))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var attemptedUrls = failures.Select(failure => MediaStoragePathResolver.NormalizeResourceType(failure.Type) + "\0" + failure.Url)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failedProviders = failures.Select(failure => (failure.Provider ?? "").Split('/')[0])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var alternatives = new List<MetadataImage>();
        foreach (IProviderSdk source in Ordered(settings)) {
            cancellationToken.ThrowIfCancellationRequested();
            string sourceName = source.Descriptor.Name;
            if (!settings.DownloadImages(sourceName)) continue;
            // Never submit a brand-new Amane remote task just because Amane's own image failed seconds ago;
            // attemptedUrls already filters out any exact URLs that failed from peers like MetaTube/JavBus.
            if (sourceName.Equals("Amane", StringComparison.OrdinalIgnoreCase) && failedProviders.Contains("Amane")) continue;
            try {
                MetadataProviderContext scoped = settings with { PreferredSource = sourceName, RequestedFields = needed.ToHashSet(StringComparer.OrdinalIgnoreCase) };
                IReadOnlyList<MetadataSearchResult> matches = await SearchSourceAsync(source, code, scoped, cancellationToken);
                foreach (MetadataSearchResult match in matches.Take(2)) {
                    try {
                        ProviderMetadata? detail = await GetDetailSourceAsync(source, match, scoped, cancellationToken);
                        if (detail is null || !(movieNumberExtractor?.AreEquivalent(code, detail.Code, detail.ExternalId)
                            ?? JavBusCode.Normalize(detail.Code).Equals(JavBusCode.Normalize(code), StringComparison.OrdinalIgnoreCase))) continue;
                        foreach (MetadataImage image in detail.Images.Concat(detail.FallbackImages ?? [])) {
                            string type = MediaStoragePathResolver.NormalizeResourceType(image.Type);
                            if (needed.Contains(type, StringComparer.OrdinalIgnoreCase)
                                && !string.IsNullOrWhiteSpace(image.Url) && attemptedUrls.Add(type + "\0" + image.Url))
                                alternatives.Add(image with { Type = type, Provider = image.Provider ?? sourceName });
                        }
                    } catch (Exception error) when (error is not OperationCanceledException) {
                        await (settings.ProviderLog?.Invoke(sourceName, $"图片备用候选查询失败：{error.GetType().Name}", cancellationToken) ?? Task.CompletedTask);
                    }
                }
            } catch (Exception error) when (error is not OperationCanceledException) {
                await (settings.ProviderLog?.Invoke(sourceName, $"图片备用来源查询失败：{error.GetType().Name}", cancellationToken) ?? Task.CompletedTask);
            }
        }
        return alternatives;
    }

    public Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext settings, CancellationToken cancellationToken) =>
        metaTube.TestConnectionAsync(settings, cancellationToken);

    public async Task<(IReadOnlyList<MetadataSearchResult> Candidates, IReadOnlyList<string> Warnings)> SearchCandidatesAsync(
        string code, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        var candidates = new List<MetadataSearchResult>();
        var warnings = new List<string>();
        var sources = new List<(string Name, IMetadataProvider Provider, bool Enabled)> {
            ("MetaTube", metaTube, settings.MetaTube.Enabled),
            ("JavBus", javBus, settings.JavBus.Enabled),
        };
        if (!string.IsNullOrWhiteSpace(settings.PreferredSource)) {
            if (settings.PreferredSource.Equals("Amane", StringComparison.OrdinalIgnoreCase))
                sources = [("Amane", amane, settings.Amane.Enabled)];
            else
                sources = sources.Where(item => item.Name.Equals(settings.PreferredSource, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        foreach ((string name, IMetadataProvider provider, bool enabled) in sources) {
            if (!enabled) continue;
            try {
                MetadataProviderContext scoped = settings with { PreferredSource = name };
                IReadOnlyList<MetadataSearchResult> found = await SearchSourceAsync(provider, code, scoped, cancellationToken);
                foreach (MetadataSearchResult item in found)
                    candidates.Add(item with { Source = string.IsNullOrWhiteSpace(item.Source) ? name : item.Source });
            } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                warnings.Add($"{name} 搜索失败：{MetadataSyncFailureCatalog.SummarizeForCandidateWarning(error)}");
            }
        }
        return (candidates, warnings);
    }

    private async Task<IReadOnlyList<MetadataSearchResult>> DisambiguateWithAiAsync(
        string code,
        string sourceName,
        MetadataProviderContext settings,
        IReadOnlyList<MetadataSearchResult> results,
        CancellationToken cancellationToken)
    {
        if (aiService is null || results.Count < 2)
            return results;
        bool hasAmbiguity = results
            .Select(r => $"{JavBusCode.Normalize(r.Code)}|{r.Title?.Trim()}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() >= 2;
        if (!hasAmbiguity)
            return results;

        string? fileName = string.IsNullOrWhiteSpace(settings.CurrentMoviePath)
            ? null
            : Path.GetFileName(settings.CurrentMoviePath);
        AiCandidatePickResult? pick = await aiService.TryPickBestCandidateIndexAsync(
            code,
            fileName,
            0,
            results,
            cancellationToken);
        if (pick is null || pick.Index <= 0 || pick.Index >= results.Count)
            return results;

        var reordered = new List<MetadataSearchResult>(results.Count) { results[pick.Index] };
        for (int i = 0; i < results.Count; i++)
        {
            if (i != pick.Index) reordered.Add(results[i]);
        }
        await LogAsync(settings, sourceName, $"AI 候选择优：优先 [{pick.Index}] {results[pick.Index].Code}（{pick.Reason}）", cancellationToken);
        return reordered;
    }

    private async Task<IReadOnlyList<MetadataSearchResult>> SearchSourceAsync(IProviderSdk source, string code,
        MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        MetadataConcurrencyLane? lane = SupplementLane(source.Descriptor.Name);
        if (lane is null || adaptiveConcurrency is null)
            return await source.SearchAsync(code, settings, cancellationToken);
        using IDisposable lease = await adaptiveConcurrency.EnterAsync(lane.Value, cancellationToken);
        try
        {
            IReadOnlyList<MetadataSearchResult> result = await source.SearchAsync(code, settings, cancellationToken);
            adaptiveConcurrency.ReportSuccess(lane.Value);
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            adaptiveConcurrency.ReportFailure(lane.Value);
            throw;
        }
    }

    private async Task<IReadOnlyList<MetadataSearchResult>> SearchSourceAsync(IMetadataProvider source, string code,
        MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        MetadataConcurrencyLane? lane = SupplementLane(source.Name);
        if (lane is null || adaptiveConcurrency is null)
            return await source.SearchAsync(code, settings, cancellationToken);
        using IDisposable lease = await adaptiveConcurrency.EnterAsync(lane.Value, cancellationToken);
        try
        {
            IReadOnlyList<MetadataSearchResult> result = await source.SearchAsync(code, settings, cancellationToken);
            adaptiveConcurrency.ReportSuccess(lane.Value);
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            adaptiveConcurrency.ReportFailure(lane.Value);
            throw;
        }
    }

    private async Task<ProviderMetadata?> GetDetailSourceAsync(IProviderSdk source, MetadataSearchResult result,
        MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        MetadataConcurrencyLane? lane = SupplementLane(source.Descriptor.Name);
        if (lane is null || adaptiveConcurrency is null)
            return await source.GetDetailAsync(result, settings, cancellationToken);
        using IDisposable lease = await adaptiveConcurrency.EnterAsync(lane.Value, cancellationToken);
        try
        {
            ProviderMetadata? metadata = await source.GetDetailAsync(result, settings, cancellationToken);
            adaptiveConcurrency.ReportSuccess(lane.Value);
            return metadata;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            adaptiveConcurrency.ReportFailure(lane.Value);
            throw;
        }
    }

    private async Task<ProviderMetadata?> GetDetailSourceAsync(IMetadataProvider source, MetadataSearchResult result,
        MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        MetadataConcurrencyLane? lane = SupplementLane(source.Name);
        if (lane is null || adaptiveConcurrency is null)
            return await source.GetMetadataAsync(result, settings, cancellationToken);
        using IDisposable lease = await adaptiveConcurrency.EnterAsync(lane.Value, cancellationToken);
        try
        {
            ProviderMetadata? metadata = await source.GetMetadataAsync(result, settings, cancellationToken);
            adaptiveConcurrency.ReportSuccess(lane.Value);
            return metadata;
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            adaptiveConcurrency.ReportFailure(lane.Value);
            throw;
        }
    }

    private static MetadataConcurrencyLane? SupplementLane(string provider) =>
        provider.Equals("MetaTube", StringComparison.OrdinalIgnoreCase) ? MetadataConcurrencyLane.MetaTubeSupplement
        : provider.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? MetadataConcurrencyLane.JavBusSupplement
        : null;

    private IEnumerable<IProviderSdk> Ordered(MetadataProviderContext settings) =>
        providerManager.OrderedProviders(settings);

    private static string ResolveSourceName(string provider) =>
        provider.Equals("Amane", StringComparison.OrdinalIgnoreCase) ? "Amane"
        : provider.Equals("JavBus", StringComparison.OrdinalIgnoreCase) ? "JavBus"
        : "MetaTube";

    private static readonly string[] DefaultDeepTrackedFields = [
        "Title", "OriginalTitle", "Description", "ReleaseDate", "Duration",
        "Director", "Studio", "Publisher", "Series", "Rating", "Actors", "Genres",
        "Poster", "Fanart", "Preview",
    ];

    private async Task<ProviderMetadata?> CompositeAsync(string code, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        ProviderMetadata? merged = null;
        int providerFailures = 0;
        bool deep = settings.DeepRetry;
        Stopwatch compositeWatch = Stopwatch.StartNew();
        long queueWaitTicks = 0;
        Action<TimeSpan>? upstreamQueueWait = settings.RecordQueueWait;
        settings = settings with {
            RecordQueueWait = wait => {
                if (wait > TimeSpan.Zero) Interlocked.Add(ref queueWaitTicks, wait.Ticks);
                upstreamQueueWait?.Invoke(wait);
            },
        };
        int amaneTimeout = Math.Clamp(settings.Amane.TimeoutSeconds, 1, AmaneProvider.MaximumSyncWaitSeconds);
        TimeSpan deepSoftDeadline = TimeSpan.FromSeconds(Math.Max(180, amaneTimeout + 60));
        IProviderSdk[] orderedSources = Ordered(settings).ToArray();
        var queriedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedSources = new List<string>();
        var failureDetails = new List<string>();
        var sourceStatuses = orderedSources.ToDictionary(source => source.Descriptor.Name,
            _ => "未查询", StringComparer.OrdinalIgnoreCase);
        bool stoppedBeforeExhausting = false;
        bool skippedUnsupportedSource = false;
        string? stopReason = null;
        var initialTracked = new HashSet<string>(
            settings.RequestedFields is { Count: > 0 }
                ? settings.RequestedFields
                : settings.MissingFieldsHint is { Count: > 0 }
                    ? settings.MissingFieldsHint
                    : DefaultDeepTrackedFields,
            StringComparer.OrdinalIgnoreCase);
        var remaining = new HashSet<string>(initialTracked, StringComparer.OrdinalIgnoreCase);
        var providerContributions = new List<string>();

        foreach (IProviderSdk source in orderedSources) {
            string sourceName = source.Descriptor.Name;
            IReadOnlySet<string>? activeTargets = deep ? remaining : settings.RequestedFields;
            if (deep && remaining.Count == 0) {
                await LogAsync(settings, "元数据路由", "深度补齐目标字段已全部满足，停止调用后续数据源", cancellationToken);
                stopReason = "目标字段已全部补齐";
                break;
            }
            TimeSpan effectiveElapsed = compositeWatch.Elapsed - TimeSpan.FromTicks(Interlocked.Read(ref queueWaitTicks));
            if (effectiveElapsed < TimeSpan.Zero) effectiveElapsed = TimeSpan.Zero;
            if (deep && merged is not null && effectiveElapsed >= deepSoftDeadline) {
                await LogAsync(settings, "元数据路由", $"深度同步有效执行已耗时 {effectiveElapsed.TotalSeconds:0.0}s（不含排队等待），保留已汇总字段提前结束后续来源查询", cancellationToken);
                stoppedBeforeExhausting = true;
                stopReason = "深度同步达到时间上限";
                break;
            }
            if (!MetadataProviderCapabilities.SupportsAny(sourceName, activeTargets)) {
                skippedUnsupportedSource = true;
                sourceStatuses[sourceName] = "不负责目标字段";
                await LogAsync(settings, sourceName, "跳过：该 Provider 不负责本次目标字段", cancellationToken);
                continue;
            }
            queriedSources.Add(sourceName);
            sourceStatuses[sourceName] = "查询中";
            await LogAsync(settings, sourceName,
                deep && remaining.Count > 0 ? $"开始（当前待补：{string.Join("、", remaining.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}）" : "开始",
                cancellationToken);
            IReadOnlyList<MetadataSearchResult> results;
            try {
                results = await SearchSourceAsync(source, code, settings, cancellationToken);
                await LogAsync(settings, sourceName, $"搜索结束：候选 {results.Count} 个", cancellationToken);
                results = await DisambiguateWithAiAsync(code, sourceName, settings, results, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                providerFailures++;
                if (failedSources.Count == 0 || !failedSources.Contains(sourceName, StringComparer.OrdinalIgnoreCase))
                    failedSources.Add(sourceName);
                failureDetails.Add($"{sourceName}: {ProviderSecretRedactor.Redact(error.Message)}");
                sourceStatuses[sourceName] = $"请求失败：{MetadataSyncFailureCatalog.SummarizeForCandidateWarning(error)}";
                await (settings.ProviderFailure?.Invoke(sourceName, error, cancellationToken) ?? Task.CompletedTask);
                await LogAsync(settings, sourceName, $"失败：{error.Message}", cancellationToken);
                continue;
            }
            bool accepted = false;
            int maxCandidates = deep ? 4 : 2;
            var distinctCandidates = new List<MetadataSearchResult>(maxCandidates);
            var seenSubProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (MetadataSearchResult result in results) {
                string subProviderKey = string.IsNullOrWhiteSpace(result.Provider) ? sourceName : result.Provider;
                if (deep && !seenSubProviders.Add(subProviderKey))
                    continue;
                distinctCandidates.Add(result);
                if (distinctCandidates.Count >= maxCandidates)
                    break;
            }

            if (deep && distinctCandidates.Count > 1) {
                var fetched = new (ProviderMetadata? Candidate, Exception? Error)[distinctCandidates.Count];
                using var candidateGate = new SemaphoreSlim(3, 3);
                await Task.WhenAll(distinctCandidates.Select(async (cand, idx) => {
                    await candidateGate.WaitAsync(cancellationToken);
                    try {
                        fetched[idx] = (await GetDetailSourceAsync(source, cand, settings, cancellationToken), null);
                    }
                    catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                        fetched[idx] = (null, error);
                    }
                    finally {
                        candidateGate.Release();
                    }
                }));

                for (int i = 0; i < distinctCandidates.Count; i++) {
                    string subProviderKey = string.IsNullOrWhiteSpace(distinctCandidates[i].Provider) ? sourceName : distinctCandidates[i].Provider;
                    if (fetched[i].Error is { } detailError) {
                        providerFailures++;
                        if (!failedSources.Contains(sourceName, StringComparer.OrdinalIgnoreCase)) failedSources.Add(sourceName);
                        failureDetails.Add($"{sourceName}: {ProviderSecretRedactor.Redact(detailError.Message)}");
                        sourceStatuses[sourceName] = $"详情失败：{MetadataSyncFailureCatalog.SummarizeForCandidateWarning(detailError)}";
                        await (settings.ProviderFailure?.Invoke(sourceName, detailError, cancellationToken) ?? Task.CompletedTask);
                        await LogAsync(settings, sourceName, $"详情失败：{detailError.Message}", cancellationToken);
                        continue;
                    }
                    ProviderMetadata? candidate = fetched[i].Candidate;
                    if (candidate is null) {
                        await LogAsync(settings, sourceName, "详情为空，继续下一候选", cancellationToken);
                        continue;
                    }
                    if (!(movieNumberExtractor?.AreEquivalent(code, candidate.Code, candidate.ExternalId)
                        ?? JavBusCode.Normalize(candidate.Code).Equals(JavBusCode.Normalize(code), StringComparison.OrdinalIgnoreCase))) {
                        await LogAsync(settings, sourceName, $"番号不匹配：期望 {code}，实际 {candidate.Code}", cancellationToken);
                        continue;
                    }
                    string returned = Describe(candidate);
                    ProviderMetadata next = merged is null ? candidate : Merge(merged, candidate);
                    string added = merged is null ? Describe(candidate) : DescribeAdded(merged, next);
                    merged = next;
                    accepted = true;
                    string[] newlySatisfied = remaining
                        .Where(field => MetadataProviderCapabilities.Satisfies(merged, new HashSet<string>([field], StringComparer.OrdinalIgnoreCase)))
                        .ToArray();
                    if (newlySatisfied.Length > 0) {
                        remaining.ExceptWith(newlySatisfied);
                        string subLabel = string.Equals(subProviderKey, sourceName, StringComparison.OrdinalIgnoreCase)
                            ? sourceName
                            : $"{sourceName}/{subProviderKey}";
                        providerContributions.Add($"{subLabel}:+{string.Join('/', newlySatisfied)}");
                    }
                    await (settings.ProviderSuccess?.Invoke(sourceName, cancellationToken) ?? Task.CompletedTask);
                    await LogAsync(settings, sourceName, $"返回：{returned}", cancellationToken);
                    await LogAsync(settings, sourceName, $"补全：{added}", cancellationToken);
                    if (remaining.Count == 0 || !MetadataProviderCapabilities.SupportsAny(sourceName, remaining))
                        break;
                }
            } else {
                foreach (MetadataSearchResult result in distinctCandidates) {
                    string subProviderKey = string.IsNullOrWhiteSpace(result.Provider) ? sourceName : result.Provider;
                    try {
                        ProviderMetadata? candidate = await GetDetailSourceAsync(source, result, settings, cancellationToken);
                        if (candidate is null) {
                            await LogAsync(settings, sourceName, "详情为空，继续下一候选", cancellationToken);
                            continue;
                        }
                        if (!(movieNumberExtractor?.AreEquivalent(code, candidate.Code, candidate.ExternalId)
                            ?? JavBusCode.Normalize(candidate.Code).Equals(JavBusCode.Normalize(code), StringComparison.OrdinalIgnoreCase))) {
                            await LogAsync(settings, sourceName, $"番号不匹配：期望 {code}，实际 {candidate.Code}", cancellationToken);
                            continue;
                        }
                        string returned = Describe(candidate);
                        ProviderMetadata next = merged is null ? candidate : Merge(merged, candidate);
                        string added = merged is null ? Describe(candidate) : DescribeAdded(merged, next);
                        merged = next;
                        accepted = true;
                        string[] newlySatisfied = remaining
                            .Where(field => MetadataProviderCapabilities.Satisfies(merged, new HashSet<string>([field], StringComparer.OrdinalIgnoreCase)))
                            .ToArray();
                        if (newlySatisfied.Length > 0) {
                            remaining.ExceptWith(newlySatisfied);
                            string subLabel = string.Equals(subProviderKey, sourceName, StringComparison.OrdinalIgnoreCase)
                                ? sourceName
                                : $"{sourceName}/{subProviderKey}";
                            providerContributions.Add($"{subLabel}:+{string.Join('/', newlySatisfied)}");
                        }
                        await (settings.ProviderSuccess?.Invoke(sourceName, cancellationToken) ?? Task.CompletedTask);
                        await LogAsync(settings, sourceName, $"返回：{returned}", cancellationToken);
                        await LogAsync(settings, sourceName, $"补全：{added}", cancellationToken);
                        if (!deep || remaining.Count == 0 || !MetadataProviderCapabilities.SupportsAny(sourceName, remaining))
                            break;
                    }
                    catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                        providerFailures++;
                        if (!failedSources.Contains(sourceName, StringComparer.OrdinalIgnoreCase)) failedSources.Add(sourceName);
                        failureDetails.Add($"{sourceName}: {ProviderSecretRedactor.Redact(error.Message)}");
                        sourceStatuses[sourceName] = $"详情失败：{MetadataSyncFailureCatalog.SummarizeForCandidateWarning(error)}";
                        await (settings.ProviderFailure?.Invoke(sourceName, error, cancellationToken) ?? Task.CompletedTask);
                        await LogAsync(settings, sourceName, $"详情失败：{error.Message}", cancellationToken);
                    }
                }
            }
            if (sourceStatuses.TryGetValue(sourceName, out string? currentStatus) && currentStatus == "查询中")
                sourceStatuses[sourceName] = accepted ? "成功" : results.Count == 0 ? "无结果" : "无匹配详情";
            await LogAsync(settings, sourceName, accepted ? "结束：已参与合并" : "结束：无可合并结果", cancellationToken);
            if (merged is not null) {
                bool complete = deep
                    ? remaining.Count == 0
                    : settings.RequestedFields is { Count: > 0 }
                        ? MetadataProviderCapabilities.Satisfies(merged, settings.RequestedFields)
                        : !MetadataCompletenessPolicy.HasCompletableGap(merged, settings.CurrentMoviePath);
                if (complete) {
                    await LogAsync(settings, "元数据路由", "目标字段已满足，停止调用后续数据源", cancellationToken);
                    stopReason = "目标字段已满足";
                    break;
                }
            }
        }
        IReadOnlyList<string> missingFields = MetadataCompletenessPolicy.MissingFields(merged, settings.CurrentMoviePath);
        IReadOnlyList<string> remainingProviders = orderedSources.Select(source => source.Descriptor.Name)
            .Where(name => !queriedSources.Contains(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool hasFailuresOrSkips = providerFailures > 0 || failedSources.Count > 0 || skippedUnsupportedSource;
        bool allQueried = remainingProviders.Count == 0 && !hasFailuresOrSkips;
        bool exhausted = !stoppedBeforeExhausting
            && !hasFailuresOrSkips
            && (allQueried || string.Equals(stopReason, "目标字段已满足", StringComparison.Ordinal));
        if (merged is null && providerFailures == 0 && queriedSources.Count == 0 && skippedUnsupportedSource) {
            settings.Completion?.Invoke(new(true, missingFields, remainingProviders, failedSources, "已启用来源不支持所请求字段"));
            throw new MetadataFieldUnsupportedException("当前已启用来源不支持所请求字段；请启用支持该字段的来源后重试。");
        }
        if (merged is null && providerFailures > 0) {
            settings.Completion?.Invoke(new(false, missingFields, remainingProviders, failedSources, "全部候选来源均查询失败"));
            string statuses = string.Join("；", sourceStatuses.Select(item => $"{item.Key}: {item.Value}"));
            string[] extraDetails = failureDetails
                .Distinct(StringComparer.Ordinal)
                .Where(detail => !statuses.Contains(detail, StringComparison.Ordinal))
                .ToArray();
            string suffix = extraDetails.Length > 0 ? $"；{string.Join(" | ", extraDetails)}" : "";
            throw new HttpRequestException($"部分已启用数据源查询失败，尚不能认定全部来源均无结果；各来源状态：{statuses}{suffix}");
        }
        if (merged is not null) {
            await LogAsync(settings, "元数据合并", $"最终字段：{Describe(merged)}", cancellationToken);
            string remainText = missingFields.Count == 0 ? "无" : string.Join("、", missingFields.Select(MetadataHealthRules.UserLabelFor));
            if (deep) {
                string contribText = providerContributions.Count > 0 ? string.Join("，", providerContributions) : "无新增缺失字段";
                await LogAsync(settings, "深度同步汇总", $"已查完所有启用来源；来源贡献：{contribText}；仍缺字段：{remainText}", cancellationToken);
            }
            if (exhausted)
                await LogAsync(settings, "元数据路由", $"已穷尽当前已启用来源，缺失字段为来源本身无数据：{remainText}", cancellationToken);
            else {
                string reasonText = !string.IsNullOrWhiteSpace(stopReason)
                    ? stopReason
                    : failedSources.Count > 0
                        ? $"以下来源查询失败：{string.Join("、", failedSources)}"
                        : "部分来源失败或跳过";
                await LogAsync(settings, "元数据路由", $"尚未查完全部启用来源（原因：{reasonText}），缺失字段：{remainText}", cancellationToken);
            }
        }
        settings.Completion?.Invoke(new(exhausted, missingFields, remainingProviders, failedSources, stopReason));
        return merged;
    }

    private async Task<ProviderMetadata?> TryJavBusAsync(string code, MetadataProviderContext settings, CancellationToken cancellationToken)
    {
        try {
            MetadataProviderContext javBusOnly = settings with { PreferredSource = "JavBus" };
            MetadataSearchResult? result = (await SearchSourceAsync(javBus, code, javBusOnly, cancellationToken)).FirstOrDefault();
            return result is null ? null : await GetDetailSourceAsync(javBus, result, javBusOnly, cancellationToken);
        } catch (Exception error) when (error is HttpRequestException or InvalidDataException or InvalidOperationException or TaskCanceledException) {
            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return null;
        }
    }

    // Standard sync keeps querying while any completable field is still open.
    // Health rules deliberately stay out of this decision.
    private static bool NeedsJavBusSupplement(ProviderMetadata metadata) =>
        MetadataCompletenessPolicy.HasCompletableGap(metadata);

    public static ProviderMetadata Merge(ProviderMetadata primary, ProviderMetadata fallback)
    {
        IReadOnlyList<MetadataImage> mergedImages = MergeImages(primary.Images, fallback.Images);
        return primary with {
            Title = MetadataTitlePolicy.IsPlaceholderTitle(primary.Title, primary.Code)
                ? FirstText(fallback.Title, primary.Title)
                : FirstText(primary.Title, fallback.Title),
            OriginalTitle = FirstText(primary.OriginalTitle, fallback.OriginalTitle),
            Description = FirstText(primary.Description, fallback.Description),
            Director = FirstText(primary.Director, fallback.Director),
            Studio = FirstText(primary.Studio, fallback.Studio),
            Publisher = FirstText(primary.Publisher, fallback.Publisher),
            Series = FirstText(primary.Series, fallback.Series),
            DurationSeconds = primary.DurationSeconds is > 0 ? primary.DurationSeconds : fallback.DurationSeconds,
            ReleaseDate = FirstText(primary.ReleaseDate, fallback.ReleaseDate),
            WebUrl = MetadataRatingNormalizer.FirstPublicUrl(primary.WebUrl, fallback.WebUrl) ?? FirstText(primary.WebUrl, fallback.WebUrl),
            Country = FirstText(primary.Country, fallback.Country),
            Rating = primary.Rating is > 0 ? primary.Rating : fallback.Rating,
            Genres = UnionValues(primary.Genres, fallback.Genres),
            Actors = MergeActorNames(primary.Actors, fallback.Actors),
            Images = mergedImages,
            FallbackImages = (primary.FallbackImages ?? [])
                .Concat(CollectUnusedFallbackImages(mergedImages, primary.Images.Concat(fallback.Images).ToArray()))
                .Concat(fallback.FallbackImages ?? [])
                .DistinctBy(image => $"{image.Type}\u0000{image.Url}", StringComparer.OrdinalIgnoreCase).ToArray(),
            ActorImages = FillMissingActorImages(primary.ActorImages ?? [], fallback.ActorImages ?? []),
            Confidence = Math.Max(primary.Confidence, fallback.Confidence),
            FieldSources = MergeFieldSources(primary, fallback),
            RawResponseHash = MergeHashes(primary.RawResponseHash, fallback.RawResponseHash),
        };
    }

    private static bool HasImageType(IReadOnlyList<MetadataImage> images, string type) =>
        images.Any(image => image.Type.Equals(type, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(image.Url));

    private static IEnumerable<MetadataImage> CollectUnusedFallbackImages(IReadOnlyList<MetadataImage> primary,
        IReadOnlyList<MetadataImage> fallback)
    {
        var primaryKeys = primary
            .Where(image => !string.IsNullOrWhiteSpace(image.Url))
            .Select(image => $"{MediaStoragePathResolver.NormalizeResourceType(image.Type)}\u0000{image.Url}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (MetadataImage candidate in fallback)
        {
            if (string.IsNullOrWhiteSpace(candidate.Url)) continue;
            string type = MediaStoragePathResolver.NormalizeResourceType(candidate.Type);
            if (!primaryKeys.Contains($"{type}\u0000{candidate.Url}") && HasImageType(primary, candidate.Type))
                yield return candidate;
        }
    }

    private static IReadOnlyList<MetadataImage> MergeImages(IReadOnlyList<MetadataImage> primary,
        IReadOnlyList<MetadataImage> fallback)
    {
        var result = primary.Where(image => !string.IsNullOrWhiteSpace(image.Url)).ToList();
        foreach (IGrouping<string, MetadataImage> group in fallback.Where(image => !string.IsNullOrWhiteSpace(image.Url))
                     .GroupBy(image => image.Type, StringComparer.OrdinalIgnoreCase)) {
            if (group.Key.Equals("Preview", StringComparison.OrdinalIgnoreCase) || !HasImageType(result, group.Key)) {
                result.AddRange(group.DistinctBy(candidate => candidate.Url, StringComparer.OrdinalIgnoreCase));
                continue;
            }
            if (group.Key.Equals("Poster", StringComparison.OrdinalIgnoreCase)
                || group.Key.Equals("Fanart", StringComparison.OrdinalIgnoreCase)) {
                int existingIndex = result.FindIndex(image => image.Type.Equals(group.Key, StringComparison.OrdinalIgnoreCase));
                if (existingIndex >= 0) {
                    MetadataImage? bestCandidate = group
                        .OrderByDescending(candidate => MetadataImageQualityRanker.Score(candidate.Url, candidate.Type, candidate.Provider))
                        .FirstOrDefault();
                    if (bestCandidate is not null && MetadataImageQualityRanker.ShouldReplacePrimary(result[existingIndex], bestCandidate)) {
                        result[existingIndex] = bestCandidate;
                    }
                }
            }
        }
        return result.DistinctBy(image => $"{image.Type}\u0000{image.Url}", StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> UnionValues(IReadOnlyList<string> primary, IReadOnlyList<string> fallback) =>
        primary.Concat(fallback).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static IReadOnlyList<string> MergeActorNames(IReadOnlyList<string> primary, IReadOnlyList<string> fallback)
    {
        var raw = primary.Concat(fallback)
            .Select(value => value?.Trim() ?? "")
            .Where(value => value.Length > 0
                && !ActorNameSanitizer.IsDirtyUiActorName(value)
                && !ActorNameSanitizer.IsAmateurPersonaName(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (raw.Count <= 1) return raw;

        static string Compact(string value) =>
            new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());

        var dropped = new HashSet<int>();
        for (int i = 0; i < raw.Count; i++) {
            if (dropped.Contains(i)) continue;
            string a = raw[i];
            string aCompact = Compact(a);
            for (int j = 0; j < raw.Count; j++) {
                if (i == j || dropped.Contains(j)) continue;
                string b = raw[j];
                string bCompact = Compact(b);
                if (string.Equals(aCompact, bCompact, StringComparison.OrdinalIgnoreCase)) {
                    // Exact whitespace-only duplicate: keep the earlier entry.
                    if (j > i) dropped.Add(j);
                    continue;
                }
                // Case 1: Truncated prefix within the same movie (e.g. "ヒカリちゃ" vs "ヒカリちゃん").
                bool bHasDelimiters = b.Contains(' ') || b.Contains('　') || b.Contains('(') || b.Contains('（');
                if (!bHasDelimiters && aCompact.Length >= 3 && bCompact.Length > aCompact.Length
                    && bCompact.Length - aCompact.Length <= 2
                    && bCompact.StartsWith(aCompact, StringComparison.OrdinalIgnoreCase)) {
                    dropped.Add(i);
                    break;
                }
                // Case 2: Base name vs base name + space/parenthetical suffix (e.g. "渚あいか" vs "渚あいか（渚あいり）").
                if (a.Length >= 2 && b.Length > a.Length && b.StartsWith(a, StringComparison.OrdinalIgnoreCase)) {
                    char nextChar = b[a.Length];
                    if (nextChar is ' ' or '　' or '(' or '（') {
                        dropped.Add(j);
                    }
                }
            }
        }
        return raw.Where((_, idx) => !dropped.Contains(idx)).ToArray();
    }

    private static IReadOnlyList<ActorImageMetadata> FillMissingActorImages(IReadOnlyList<ActorImageMetadata> primary,
        IReadOnlyList<ActorImageMetadata> fallback) =>
        (primary.Count > 0 ? primary : fallback).Where(value => !string.IsNullOrWhiteSpace(value.Name) && !string.IsNullOrWhiteSpace(value.ImageUrl))
            .DistinctBy(value => value.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private static IReadOnlyDictionary<string, string> MergeFieldSources(ProviderMetadata primary, ProviderMetadata fallback)
    {
        var result = new Dictionary<string, string>(primary.FieldSources ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach ((string field, string source) in fallback.FieldSources ?? new Dictionary<string, string>()) {
            if (!result.ContainsKey(field) && !HasField(primary, field)) {
                result[field] = source;
            }
        }
        return result;
    }

    private static bool HasField(ProviderMetadata metadata, string field) => field switch {
        "Code" => !string.IsNullOrWhiteSpace(metadata.Code),
        "Title" => !string.IsNullOrWhiteSpace(metadata.Title),
        "OriginalTitle" => !string.IsNullOrWhiteSpace(metadata.OriginalTitle),
        "Plot" or "Description" => !string.IsNullOrWhiteSpace(metadata.Description),
        "Director" => !string.IsNullOrWhiteSpace(metadata.Director),
        "Studio" => !string.IsNullOrWhiteSpace(metadata.Studio),
        "Publisher" => !string.IsNullOrWhiteSpace(metadata.Publisher),
        "Series" => !string.IsNullOrWhiteSpace(metadata.Series),
        "ReleaseDate" => !string.IsNullOrWhiteSpace(metadata.ReleaseDate),
        "Country" => !string.IsNullOrWhiteSpace(metadata.Country),
        "Duration" => metadata.DurationSeconds is > 0,
        "Rating" => metadata.Rating is > 0,
        "Actors" => metadata.Actors.Count > 0,
        "Genres" => metadata.Genres.Count > 0,
        _ => HasImageType(metadata.Images, field),
    };

    private static string? MergeHashes(string? primary, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(primary)) return fallback;
        if (string.IsNullOrWhiteSpace(fallback)) return primary;
        return ProviderMetadataEvidence.Sha256($"{primary}:{fallback}");
    }

    private static string? FirstText(string? primary, string? fallback) =>
        string.IsNullOrWhiteSpace(primary) ? fallback : primary;

    private static Task LogAsync(MetadataProviderContext settings, string provider, string message, CancellationToken token) =>
        settings.ProviderLog?.Invoke(provider, message, token) ?? Task.CompletedTask;

    private static string Describe(ProviderMetadata value)
    {
        var fields = new List<string>();
        var empty = new List<string>();
        AddState(fields, empty, "标题", value.Title); AddState(fields, empty, "番号", value.Code);
        AddState(fields, empty, "日期", value.ReleaseDate); AddState(fields, empty, "时长", value.DurationSeconds is > 0);
        AddState(fields, empty, "导演", value.Director); AddState(fields, empty, "厂商", value.Studio);
        AddState(fields, empty, "系列", value.Series); AddState(fields, empty, "标签", value.Genres.Count > 0, value.Genres.Count);
        AddState(fields, empty, "演员", value.Actors.Count > 0, value.Actors.Count);
        AddState(fields, empty, "封面图", HasImageType(value.Images, "Poster"));
        AddState(fields, empty, "背景图", HasImageType(value.Images, "Fanart"));
        AddState(fields, empty, "剧照", HasImageType(value.Images, "Preview"), value.Images.Count(image => image.Type.Equals("Preview", StringComparison.OrdinalIgnoreCase)));
        AddState(fields, empty, "截图", HasImageType(value.Images, "Screenshot"), value.Images.Count(image => image.Type.Equals("Screenshot", StringComparison.OrdinalIgnoreCase)));
        AddState(fields, empty, "简介", value.Description); AddState(fields, empty, "评分", value.Rating is > 0);
        empty.Add("NFO(由同步流程生成，数据源不直接返回)");
        return $"有 {fields.Count} 项：{(fields.Count == 0 ? "无" : string.Join("、", fields))}；空：{string.Join("、", empty)}";
    }

    private static string DescribeAdded(ProviderMetadata before, ProviderMetadata after)
    {
        var fields = new List<string>();
        Added(fields, "标题", before.Title, after.Title); Added(fields, "日期", before.ReleaseDate, after.ReleaseDate);
        if (before.DurationSeconds is null or <= 0 && after.DurationSeconds is > 0) fields.Add("时长");
        Added(fields, "导演", before.Director, after.Director); Added(fields, "厂商", before.Studio, after.Studio);
        Added(fields, "发行商", before.Publisher, after.Publisher); Added(fields, "系列", before.Series, after.Series);
        Added(fields, "简介", before.Description, after.Description); Added(fields, "原始标题", before.OriginalTitle, after.OriginalTitle);
        Added(fields, "国家", before.Country, after.Country);
        if (before.Rating is null or <= 0 && after.Rating is > 0) fields.Add("评分");
        int genres = after.Genres.Count - before.Genres.Count; if (genres > 0) fields.Add($"标签(+{genres})");
        int actors = after.Actors.Count - before.Actors.Count; if (actors > 0) fields.Add($"演员(+{actors})");
        foreach (IGrouping<string, MetadataImage> images in after.Images.Except(before.Images).GroupBy(image => image.Type, StringComparer.OrdinalIgnoreCase))
            fields.Add($"{images.Key}(+{images.Count()})");
        int actorImages = (after.ActorImages?.Count ?? 0) - (before.ActorImages?.Count ?? 0);
        if (actorImages > 0) fields.Add($"演员头像(+{actorImages})");
        return fields.Count == 0 ? "无新增，保留现有值" : string.Join("、", fields);
    }

    private static void AddState(List<string> fields, List<string> empty, string name, string? value) =>
        AddState(fields, empty, name, !string.IsNullOrWhiteSpace(value));
    private static void AddState(List<string> fields, List<string> empty, string name, bool present, int count = 0) {
        if (present) fields.Add(count > 0 ? $"{name}({count})" : name); else empty.Add(name);
    }
    private static void Added(List<string> fields, string name, string? before, string? after) {
        if (string.IsNullOrWhiteSpace(before) && !string.IsNullOrWhiteSpace(after)) fields.Add(name);
    }

}

public sealed class JavBusProvider(IHttpClientFactory? clients = null) : IMetadataProvider
{
    private const int MaximumPageCacheEntries = 64;
    private static readonly TimeSpan PageCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly IReadOnlyDictionary<string, string> JavBusDefaultCookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
        ["existmag"] = "all",
        ["dv"] = "1",
    };
    private readonly ConcurrentDictionary<string, CachedPage> pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim requestPacer = new(1, 1);
    private readonly ScopedSessionCookieJar cookieJar = new();
    private readonly DirectScrapeDomainHealth domainHealth = new();
    private long lastNetworkRequestEndTicks;
    private int lastRequestWasRealNetwork;
    public const string DefaultBaseUrl = "https://www.javbus.com/";
    public string Name => "JavBus";
    internal int PageCacheEntryCount => pageCache.Count;
    internal DirectScrapeDomainHealth DomainHealth => domainHealth;

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string code, MetadataProviderContext context, CancellationToken cancellationToken)
    {
        string normalized = JavBusCode.Normalize(code);
        if (string.IsNullOrWhiteSpace(normalized) || JavBusCode.IsUnsupported(normalized)) return [];
        JavBusSettingsDto settings = context.JavBus;
        IReadOnlyList<string> slugs = JavBusCode.DirectPathSlugs(normalized);
        Exception? last = null;
        bool sawDefinitiveNotFound = false;
        IReadOnlyList<JavBusSettingsDto> orderedCandidates = OrderedCandidates(settings);
        bool hasAlternativeMirrors = orderedCandidates.Count > 1;
        var notFoundMirrors = new List<JavBusSettingsDto>();
        var triedDetailUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string slug in slugs) {
            string urlCode = Uri.EscapeDataString(slug);
            foreach (JavBusSettingsDto candidate in orderedCandidates) {
                var attemptWatch = Stopwatch.StartNew();
                try {
                    Uri uri = new(new Uri(candidate.BaseUrl), urlCode);
                    triedDetailUris.Add(uri.AbsoluteUri);
                    using HttpClient client = CreateClient(candidate, context.NetworkSettings, context.DeepRetry);
                    string html = await GetHtmlAsync(client, uri, candidate, context.NetworkSettings, hasAlternativeMirrors, cancellationToken);
                    if (context.ResponseCapture is not null && !string.IsNullOrWhiteSpace(html))
                        await context.ResponseCapture(Name, "html", html, cancellationToken);
                    if (string.IsNullOrWhiteSpace(html)) {
                        domainHealth.RecordSuccess(candidate.BaseUrl, attemptWatch.ElapsedMilliseconds);
                        sawDefinitiveNotFound = true;
                        if (!notFoundMirrors.Any(m => m.BaseUrl.Equals(candidate.BaseUrl, StringComparison.OrdinalIgnoreCase)))
                            notFoundMirrors.Add(candidate);
                        continue;
                    }
                    JavBusPageGuard.EnsureMoviePage(html, uri);
                    string? parsedCode = JavBusParser.Code(html);
                    if (!string.IsNullOrWhiteSpace(parsedCode) && (JavBusCode.CodeMatches(parsedCode, slug) || JavBusCode.CodeMatches(parsedCode, normalized))) {
                        domainHealth.RecordSuccess(candidate.BaseUrl, attemptWatch.ElapsedMilliseconds);
                        StorePage(uri, candidate, html);
                        return [new("JavBus", uri.ToString(), parsedCode, JavBusParser.Title(html),
                            JavBusParser.ReleaseDate(html), JavBusParser.CoverUrl(html, uri.ToString()), "JavBus")];
                    }
                } catch (InvalidOperationException blocked) when (DirectScrapeBlockExceptionHelper.TryRead(blocked, out string kind, out TimeSpan? retryAfter)) {
                    domainHealth.RecordFailure(candidate.BaseUrl, kind, blocked.Message, retryAfter);
                    last = blocked;
                } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                    string kind = error is TaskCanceledException or TimeoutException ? "Timeout" : "NetworkError";
                    domainHealth.RecordFailure(candidate.BaseUrl, kind, error.Message);
                    last = error;
                }
            }
        }

        if (sawDefinitiveNotFound && notFoundMirrors.Count > 0) {
            IReadOnlyList<string> searchPaths = BuildSearchPaths(normalized, slugs);
            foreach (JavBusSettingsDto mirror in notFoundMirrors.Take(1)) {
                foreach (string searchPath in searchPaths) {
                    try {
                        Uri searchUri = new(new Uri(mirror.BaseUrl), searchPath);
                        using HttpClient client = CreateClient(mirror, context.NetworkSettings, context.DeepRetry);
                        string searchHtml = await GetHtmlAsync(client, searchUri, mirror, context.NetworkSettings, hasAlternativeMirrors: false, cancellationToken);
                        if (string.IsNullOrWhiteSpace(searchHtml)) continue;
                        JavBusPageGuard.EnsureMoviePage(searchHtml, searchUri);
                        foreach ((string cardCode, string detailUrl) in JavBusParser.ParseSearchResults(searchHtml, searchUri.ToString())) {
                            if (!slugs.Any(slug => JavBusCode.CodeMatches(cardCode, slug)) && !JavBusCode.CodeMatches(cardCode, normalized))
                                continue;
                            if (!Uri.TryCreate(detailUrl, UriKind.Absolute, out Uri? detailUri)) continue;
                            if (!triedDetailUris.Add(detailUri.AbsoluteUri)) continue;
                            string detailHtml = await GetHtmlAsync(client, detailUri, mirror, context.NetworkSettings, hasAlternativeMirrors: false, cancellationToken);
                            if (string.IsNullOrWhiteSpace(detailHtml)) continue;
                            if (context.ResponseCapture is not null)
                                await context.ResponseCapture(Name, "html", detailHtml, cancellationToken);
                            JavBusPageGuard.EnsureMoviePage(detailHtml, detailUri);
                            string? parsedCode = JavBusParser.Code(detailHtml);
                            if (!string.IsNullOrWhiteSpace(parsedCode)
                                && (slugs.Any(slug => JavBusCode.CodeMatches(parsedCode, slug)) || JavBusCode.CodeMatches(parsedCode, normalized))) {
                                domainHealth.RecordSuccess(mirror.BaseUrl, 0);
                                StorePage(detailUri, mirror, detailHtml);
                                return [new("JavBus", detailUri.ToString(), parsedCode, JavBusParser.Title(detailHtml),
                                    JavBusParser.ReleaseDate(detailHtml), JavBusParser.CoverUrl(detailHtml, detailUri.ToString()), "JavBus")];
                            }
                        }
                    } catch (InvalidOperationException blocked) when (DirectScrapeBlockExceptionHelper.TryRead(blocked, out string kind, out TimeSpan? retryAfter)) {
                        domainHealth.RecordFailure(mirror.BaseUrl, kind, blocked.Message, retryAfter);
                        last ??= blocked;
                    } catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                        last ??= error;
                    }
                }
            }
        }

        if (last is not null && !sawDefinitiveNotFound) throw last;
        return [];
    }

    private static IReadOnlyList<string> BuildSearchPaths(string normalized, IReadOnlyList<string> slugs)
    {
        string primary = slugs.FirstOrDefault() ?? normalized;
        string? stripped = MovieNumberFallback.StripNumericStudioPrefix(primary);
        bool uncensored = JavBusCode.IsLikelyUncensored(normalized);
        var paths = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddPath(string prefix, string term)
        {
            string path = $"{prefix}/{Uri.EscapeDataString(term)}";
            if (seen.Add(path)) paths.Add(path);
        }

        if (uncensored) {
            AddPath("uncensored/search", primary);
            AddPath("search", primary);
        } else {
            AddPath("search", primary);
            if (!string.IsNullOrWhiteSpace(stripped)) AddPath("search", stripped);
        }
        return paths;
    }

    public async Task<ProviderMetadata?> GetMetadataAsync(MetadataSearchResult result, MetadataProviderContext context, CancellationToken cancellationToken)
    {
        JavBusSettingsDto settings = context.JavBus;
        Uri uri = Uri.TryCreate(result.ExternalId, UriKind.Absolute, out Uri? absolute)
            ? absolute
            : new Uri(new Uri(settings.BaseUrl), Uri.EscapeDataString(JavBusCode.Normalize(result.ExternalId)));
        JavBusSettingsDto effective = Candidates(settings).FirstOrDefault(candidate =>
            Uri.TryCreate(candidate.BaseUrl, UriKind.Absolute, out Uri? origin)
            && origin.Host.Equals(uri.Host, StringComparison.OrdinalIgnoreCase)) ?? settings;
        bool cacheHit = TryTakePage(uri, effective, out string html);
        if (!cacheHit) {
            using HttpClient client = CreateClient(effective, context.NetworkSettings, context.DeepRetry);
            html = await GetHtmlAsync(client, uri, effective, context.NetworkSettings, hasAlternativeMirrors: false, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(html)) return null;
        if (context.ResponseCapture is not null && !cacheHit)
            await context.ResponseCapture(Name, "html", html, cancellationToken);
        JavBusPageGuard.EnsureMoviePage(html, uri);
        string? pageCode = JavBusParser.Code(html);
        if (string.IsNullOrWhiteSpace(pageCode) || !JavBusCode.CodeMatches(pageCode, result.Code)) return null;
        ProviderMetadata parsed = JavBusParser.Parse(html, uri.ToString(), result.Code);
        ProviderMetadata metadata = ProviderMetadataEvidence.Attach(parsed with {
            Images = parsed.Images.Select(image => image with { Provider = "JavBus" }).ToArray(),
        }, "JavBus", html, 0.96);
        return HasUsefulMetadata(metadata) ? metadata : null;
    }

    public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) =>
        Task.FromResult(metadata.Images);

    public async Task<ProviderConnectionResult> TestConnectionAsync(MetadataProviderContext context, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        IReadOnlyList<JavBusSettingsDto> candidates = Candidates(context.JavBus);
        if (candidates.Count == 0) {
            watch.Stop();
            return new(false, Name, "JavBus 未配置有效地址。", watch.ElapsedMilliseconds);
        }

        using var winnerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(3, 3);
        ProviderConnectionResult? winningResult = null;
        string? lastTrace = null;
        object resultLock = new();

        await Task.WhenAll(candidates.Select(async candidate => {
            try {
                await gate.WaitAsync(winnerCts.Token);
            } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                return;
            }
            try {
                int probeTimeout = Math.Clamp(candidate.TimeoutSeconds, 5, 180);
                ProviderConnectionResult attempt = await ProbeSingleUrlAsync(
                    candidate.BaseUrl, candidate.Cookie, probeTimeout, context.NetworkSettings, winnerCts.Token);
                if (attempt.Success) {
                    if (!context.DiagnosticDryRun) {
                        domainHealth.Clear();
                        domainHealth.RecordSuccess(candidate.BaseUrl, attempt.ElapsedMilliseconds);
                    }
                    bool won = false;
                    lock (resultLock) {
                        if (winningResult is null) {
                            winningResult = attempt;
                            won = true;
                        }
                    }
                    if (won) await winnerCts.CancelAsync();
                } else {
                    if (!winnerCts.IsCancellationRequested) {
                        if (!context.DiagnosticDryRun)
                            domainHealth.RecordFailure(candidate.BaseUrl, ClassifyProbeFailureKind(attempt.Message), attempt.Message);
                        lock (resultLock) {
                            lastTrace ??= attempt.Message;
                        }
                    }
                }
            } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                // Cancelled because a faster mirror already succeeded.
            } finally {
                gate.Release();
            }
        }));

        watch.Stop();
        if (winningResult is not null)
            return winningResult with { ElapsedMilliseconds = watch.ElapsedMilliseconds };
        return new(false, Name, lastTrace ?? "JavBus 未返回有效响应。", watch.ElapsedMilliseconds);
    }

    public async Task<JavBusMirrorBatchTestResult> TestAllMirrorsAsync(JavBusMirrorBatchTestCommand command,
        ProviderNetworkSettingsDto savedNetwork, CancellationToken cancellationToken)
    {
        List<string> urls = new[] { command.BaseUrl }
            .Concat(command.MirrorUrls ?? [])
            .Select(raw => (raw ?? string.Empty).Trim())
            .Where(raw => Uri.TryCreate(raw, UriKind.Absolute, out Uri? u) && u.Scheme is "http" or "https")
            .Select(raw => raw.TrimEnd('/') + "/")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();
        if (urls.Count == 0)
            throw new ArgumentException("请先提供至少一个有效的 http:// 或 https:// JavBus 域名或镜像地址。");

        ProviderNetworkSettingsDto effectiveNetwork = command.Network ?? savedNetwork;
        var results = new JavBusMirrorProbeItemDto[urls.Count];
        using var gate = new SemaphoreSlim(3, 3);
        await Task.WhenAll(urls.Select(async (url, index) => {
            await gate.WaitAsync(cancellationToken);
            try {
                ProviderConnectionResult probe = await ProbeSingleUrlAsync(url, command.Cookie, command.TimeoutSeconds, effectiveNetwork, cancellationToken);
                string status;
                string label;
                if (probe.Success) {
                    status = "Available";
                    label = "测通可用";
                } else {
                    string kind = ClassifyProbeFailureKind(probe.Message);
                    (status, label) = kind switch {
                        "Verification" => ("VerificationBlocked", "需要验证/Cookie"),
                        "Cloudflare" => ("CloudflareBlocked", "拦截盾/403"),
                        "RateLimited" => ("RateLimited", "限流 429"),
                        "Timeout" => ("Timeout", "请求超时"),
                        _ => ("Unavailable", "不可达"),
                    };
                }
                results[index] = new(url, probe.Success, status, label, probe.ElapsedMilliseconds, probe.Message);
            } finally {
                gate.Release();
            }
        }));

        string? recommended = results.Where(item => item.Reachable)
            .OrderBy(item => item.ElapsedMilliseconds)
            .Select(item => item.Url)
            .FirstOrDefault();
        return new(results, recommended);
    }

    public void ClearDomainHealth() => domainHealth.Clear();

    public IReadOnlyList<MirrorHealthItemDto> GetDomainHealthSnapshot(JavBusSettingsDto settings) =>
        domainHealth.Snapshot(Candidates(settings).Select(candidate => candidate.BaseUrl).ToArray());

    public Task<ProviderConnectionResult> TestSingleUrlAsync(JavBusUrlTestCommand command,
        ProviderNetworkSettingsDto savedNetwork, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(command.Url?.Trim(), UriKind.Absolute, out Uri? uri)
            || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("请输入有效的 http:// 或 https:// 域名地址。");
        string normalizedUrl = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/";
        return ProbeSingleUrlAsync(normalizedUrl, command.Cookie, command.TimeoutSeconds, command.Network ?? savedNetwork, cancellationToken);
    }

    private async Task<ProviderConnectionResult> ProbeSingleUrlAsync(string baseUrl, string? cookie,
        int timeoutSeconds, ProviderNetworkSettingsDto network, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try {
            Uri uri = new(baseUrl);
            int timeout = Math.Clamp(timeoutSeconds, 5, 60);
            string effectiveCookie = cookieJar.BuildCookieHeader(uri, uri, cookie, JavBusDefaultCookies) ?? cookie ?? "";
            // 连接检测使用用户配置的完整超时；此前固定最多 10 秒会把慢速 NAS/代理误报为超时。
            string trace = await ProviderNetworkDiagnostics.ProbeHttpAsync(Name, uri, timeout,
                request => ProviderNetworkDiagnostics.BrowserHeaders(request, effectiveCookie, baseUrl), cancellationToken, EffectiveNetwork(network));
            watch.Stop();
            bool success = trace.Contains("HTTP 200", StringComparison.OrdinalIgnoreCase)
                && !trace.Contains("Cloudflare: detected", StringComparison.OrdinalIgnoreCase)
                && !trace.Contains("Blocked Page:", StringComparison.OrdinalIgnoreCase);
            return new(success, Name, trace, watch.ElapsedMilliseconds);
        } catch (Exception error) when (error is HttpRequestException or TaskCanceledException) {
            watch.Stop();
            return new(false, Name, error is TaskCanceledException ? "JavBus 请求超时，请检查网络或代理。" : $"JavBus 网络错误：{error.Message}", watch.ElapsedMilliseconds);
        }
    }

    private HttpClient CreateClient(JavBusSettingsDto settings, ProviderNetworkSettingsDto network, bool deepRetry = false)
    {
        int effectiveTimeout = deepRetry
            ? Math.Clamp(settings.TimeoutSeconds, 10, 22)
            : Math.Clamp(settings.TimeoutSeconds, 8, 18);
        ProviderNetworkSettingsDto effectiveNetwork = EffectiveNetwork(network);
        HttpClient client = clients is not null && network.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)
            ? clients.CreateClient("JavBus")
            : ProviderHttpClients.Create(effectiveTimeout, effectiveNetwork, settings.Cookie);
        client.Timeout = TimeSpan.FromSeconds(effectiveTimeout);
        return client;
    }

    private static ProviderNetworkSettingsDto EffectiveNetwork(ProviderNetworkSettingsDto network)
    {
        string dedicatedProxy = Environment.GetEnvironmentVariable("LMM_JAVBUS_PROXY_URL")?.Trim() ?? "";
        return !string.IsNullOrWhiteSpace(dedicatedProxy) ? new("Manual", dedicatedProxy) : network;
    }

    private static IReadOnlyList<JavBusSettingsDto> Candidates(JavBusSettingsDto settings) =>
        new[] { settings.BaseUrl }.Concat(settings.MirrorUrls ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(url => settings with { BaseUrl = url })
            .ToArray();

    private IReadOnlyList<JavBusSettingsDto> OrderedCandidates(JavBusSettingsDto settings)
    {
        string[] raw = new[] { settings.BaseUrl }.Concat(settings.MirrorUrls ?? [])
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        IReadOnlyList<string> ordered = domainHealth.OrderMirrors(raw);
        return ordered.Select(url => settings with { BaseUrl = url }).ToArray();
    }

    private async Task<string> GetHtmlAsync(HttpClient client, Uri uri, JavBusSettingsDto settings,
        ProviderNetworkSettingsDto network, bool hasAlternativeMirrors, CancellationToken cancellationToken)
    {
        await requestPacer.WaitAsync(cancellationToken);
        try {
            if (Volatile.Read(ref lastRequestWasRealNetwork) == 1) {
                long prevEnd = Volatile.Read(ref lastNetworkRequestEndTicks);
                if (prevEnd != 0) {
                    TimeSpan elapsed = Stopwatch.GetElapsedTime(prevEnd);
                    TimeSpan minSpacing = TimeSpan.FromMilliseconds(domainHealth.GetEffectiveSpacingMs(settings.BaseUrl));
                    if (elapsed < minSpacing)
                        await Task.Delay(minSpacing - elapsed, cancellationToken);
                }
            }
            Exception? lastError = null;
            int attempts = Math.Max(1, settings.RetryCount + 1);
            Uri credentialOrigin = new(settings.BaseUrl);
            for (int attempt = 0; attempt < attempts; attempt++) {
                long started = Stopwatch.GetTimestamp();
                try {
                    using HttpResponseMessage response = await ScopedProviderHttp.GetAsync(
                        client, uri, credentialOrigin, settings.Cookie, cancellationToken,
                        cookieJar, JavBusDefaultCookies, settings.BaseUrl, applyBrowserHeaders: true);
                    if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(20)) {
                        Volatile.Write(ref lastRequestWasRealNetwork, 1);
                        Volatile.Write(ref lastNetworkRequestEndTicks, Stopwatch.GetTimestamp());
                    }
                    if (response.StatusCode == HttpStatusCode.NotFound) {
                        return "";
                    }
                    TimeSpan? retryAfter = ParseRetryAfter(response);
                    if (response.StatusCode == (HttpStatusCode)429) {
                        if (!hasAlternativeMirrors && retryAfter is { } wait && wait > TimeSpan.Zero && wait <= TimeSpan.FromSeconds(8) && attempt < attempts - 1) {
                            await Task.Delay(wait, cancellationToken);
                            continue;
                        }
                        throw DirectScrapeBlockExceptionHelper.Create("RateLimited", JavBusErrors.ForStatus(response.StatusCode), retryAfter);
                    }
                    if (response.StatusCode == HttpStatusCode.Forbidden) {
                        string forbiddenBody = await SafeReadStringAsync(response, cancellationToken);
                        if (DirectScrapeBlockDetector.Detect(response.StatusCode, response.RequestMessage?.RequestUri, forbiddenBody) is { } forbiddenSignal)
                            throw DirectScrapeBlockExceptionHelper.Create(forbiddenSignal.Kind, forbiddenSignal.Message);
                        throw DirectScrapeBlockExceptionHelper.Create("Cloudflare", JavBusErrors.ForStatus(response.StatusCode));
                    }
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException(JavBusErrors.ForStatus(response.StatusCode));
                    Uri? finalUri = response.RequestMessage?.RequestUri;
                    if (DirectScrapeBlockDetector.IsChallengeRedirectLocation(response.Headers.Location))
                        throw DirectScrapeBlockExceptionHelper.Create("Verification",
                            "JavBus authentication required: verification redirect returned (driver-verify). Configure a valid Cookie.");
                    string html = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (string.IsNullOrWhiteSpace(html))
                        throw new InvalidDataException("JavBus 返回空页面。");
                    if (DirectScrapeBlockDetector.Detect(response.StatusCode, finalUri, html) is { } htmlSignal)
                        throw DirectScrapeBlockExceptionHelper.Create(htmlSignal.Kind, htmlSignal.Message);
                    return html;
                } catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested) {
                    if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(20)) {
                        Volatile.Write(ref lastRequestWasRealNetwork, 1);
                        Volatile.Write(ref lastNetworkRequestEndTicks, Stopwatch.GetTimestamp());
                    }
                    lastError = error;
                    if (error is not TaskCanceledException && attempt < attempts - 1)
                        await Task.Delay(attempt == 0 ? 350 : 900, cancellationToken);
                    else if (error is TaskCanceledException)
                        break;
                }
            }
            if (hasAlternativeMirrors || lastError is HttpRequestException { StatusCode: not null }) {
                throw new ProviderNetworkException("JavBus", uri,
                    lastError is TaskCanceledException
                        ? "JavBus 请求超时，已切换或跳过。"
                        : $"JavBus 网络错误：{lastError?.Message ?? "未知错误"}",
                    lastError);
            }
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));
            string trace = await ProviderNetworkDiagnostics.ProbeAsync("JavBus", uri, Math.Min(settings.TimeoutSeconds, 2),
                request => ProviderNetworkDiagnostics.BrowserHeaders(request,
                    ScopedProviderHttp.CredentialHostMatches(uri, credentialOrigin) ? settings.Cookie : null,
                    settings.BaseUrl), probeCts.Token, EffectiveNetwork(network));
            throw new ProviderNetworkException("JavBus", uri,
                lastError is TaskCanceledException ? $"JavBus 请求超时，请检查网络或代理。{trace}" : $"JavBus 网络错误：{lastError?.Message ?? "未知错误"}。{trace}", lastError);
        } finally {
            requestPacer.Release();
        }
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        if (response.Headers.RetryAfter?.Date is { } date) {
            TimeSpan span = date - DateTimeOffset.UtcNow;
            return span > TimeSpan.Zero ? span : TimeSpan.Zero;
        }
        return null;
    }

    private static async Task<string> SafeReadStringAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try { return await response.Content.ReadAsStringAsync(cancellationToken); }
        catch { return string.Empty; }
    }

    private static string ClassifyProbeFailureKind(string message)
    {
        if (message.Contains("429", StringComparison.OrdinalIgnoreCase) || message.Contains("限流", StringComparison.OrdinalIgnoreCase))
            return "RateLimited";
        if (message.Contains("driver-verify", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Blocked Page:", StringComparison.OrdinalIgnoreCase)
            || message.Contains("authentication", StringComparison.OrdinalIgnoreCase))
            return "Verification";
        if (message.Contains("Cloudflare", StringComparison.OrdinalIgnoreCase) || message.Contains("403", StringComparison.OrdinalIgnoreCase))
            return "Cloudflare";
        if (message.Contains("Timeout", StringComparison.OrdinalIgnoreCase) || message.Contains("超时", StringComparison.OrdinalIgnoreCase))
            return "Timeout";
        return "NetworkError";
    }

    private static bool HasUsefulMetadata(ProviderMetadata value) => ProviderMetadataEvidence.HasUsefulMetadata(value);
    private static string Comparable(string value) => value.Replace("-", "").Replace("_", "").Replace(" ", "").Trim().ToUpperInvariant();

    private void StorePage(Uri uri, JavBusSettingsDto settings, string html)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach ((string key, CachedPage value) in pageCache.Where(value => value.Value.ExpiresAt <= now))
            pageCache.TryRemove(key, out _);
        if (pageCache.Count >= MaximumPageCacheEntries) {
            foreach (string key in pageCache.OrderBy(value => value.Value.ExpiresAt)
                         .Take(pageCache.Count - MaximumPageCacheEntries + 1).Select(value => value.Key))
                pageCache.TryRemove(key, out _);
        }
        pageCache[PageKey(uri, settings)] = new(html, now.Add(PageCacheTtl));
    }

    private bool TryTakePage(Uri uri, JavBusSettingsDto settings, out string html)
    {
        if (pageCache.TryRemove(PageKey(uri, settings), out CachedPage? cached)
            && cached.ExpiresAt > DateTimeOffset.UtcNow) {
            html = cached.Html;
            return true;
        }
        html = "";
        return false;
    }

    private static string PageKey(Uri uri, JavBusSettingsDto settings) =>
        $"{uri.AbsoluteUri}|{ProviderMetadataEvidence.Sha256(settings.Cookie ?? "")}";

    private sealed record CachedPage(string Html, DateTimeOffset ExpiresAt);
}

internal static class JavBusPageGuard
{
    public static void EnsureMoviePage(string html, Uri? finalUri = null)
    {
        if (DirectScrapeBlockDetector.Detect(HttpStatusCode.OK, finalUri, html) is { } signal)
            throw DirectScrapeBlockExceptionHelper.Create(signal.Kind, signal.Message);
    }
}

internal static class JavBusCode
{
    private static readonly Regex Fc2 = new(@"FC2(?:[-_\s]*PPV)?[-_\s]*(\d{5,9})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FcShort = new(@"(?<![A-Z0-9])FC(?:[-_\s]*PPV)?[-_\s]*(\d{6,8})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OnePondo = new(@"(?<![A-Z0-9])1PONDO[-_\s]*(\d{6})[_-](\d{3})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TenMusume = new(@"(?<![A-Z0-9])10MUSUME[-_\s]*(\d{6})[_-](\d{2})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Paco = new(@"(?<![A-Z0-9])PACO(?:PACOMAMA)?[-_\s]*(\d{6})[_-](\d{3})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Carib = new(@"(?<![A-Z0-9])CARIB(?:BEANCOM)?[-_\s]*(\d{6})[-_](\d{3})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Heydouga = new(@"(?<![A-Z0-9])HEYDOUGA[-_\s]*(\d{3,5})[-_](\d{3,5})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Heyzo = new(@"(?<![A-Z0-9])HEYZO[-_\s]*(?:(?:HD|FHD|SD|4K|LT)[-_\s]+)?(\d{4})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UncensoredDate = new(@"(?<![A-Z0-9])(\d{6})([_-])(\d{2,3})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StrictPrefixedUncensoredDate = new(@"^(?<site>1PONDO|10MUSUME|PACO|PACOPACOMAMA|CARIB|CARIBBEANCOM)[-_\s]+(?<date>\d{6})(?<sep>[-_])(?<seq>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StrictBareUncensoredDate = new(@"^(?<date>\d{6})(?<sep>[-_])(?<seq>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex C0930Family = new(@"(?<![A-Z0-9])(C0930|H0930|H4610)[-_\s]+([A-Z]{2,5})[-_\s]?(\d{3,6})(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AlphaNumericStudio = new(@"(?<![A-Z0-9])(?:55(?=[Tt]28))?(T28|S2MBD|S2M|3DSVR)[-_\s]+(\d{2,6})(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NumericStudio = new(@"(?<![A-Z0-9])(\d{2,4}[A-Z]{2,12})[-_\s]?(\d{2,12})(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Code = new(@"(?<![A-Z0-9])([A-Z]{2,12})[-_\s]?(\d{2,12})(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SingleLetter = new(@"(?<![A-Z0-9-])([A-Z])-(\d{4})(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Normalize(string value)
    {
        string clean = WebUtility.HtmlDecode(value ?? "").Replace('（', ' ').Replace('）', ' ').Replace('(', ' ').Replace(')', ' ').Trim();
        Match fc2 = Fc2.Match(clean);
        if (fc2.Success) return $"FC2-PPV-{fc2.Groups[1].Value}";
        Match fcShort = FcShort.Match(clean);
        if (fcShort.Success) return $"FC2-PPV-{fcShort.Groups[1].Value}";
        Match pondo = OnePondo.Match(clean);
        if (pondo.Success) return $"1PONDO-{pondo.Groups[1].Value}_{pondo.Groups[2].Value}";
        Match musume = TenMusume.Match(clean);
        if (musume.Success) return $"10MUSUME-{musume.Groups[1].Value}_{musume.Groups[2].Value}";
        Match paco = Paco.Match(clean);
        if (paco.Success) return $"PACO-{paco.Groups[1].Value}_{paco.Groups[2].Value}";
        Match carib = Carib.Match(clean);
        if (carib.Success) return $"CARIB-{carib.Groups[1].Value}-{carib.Groups[2].Value}";
        Match heydouga = Heydouga.Match(clean);
        if (heydouga.Success) return $"HEYDOUGA-{heydouga.Groups[1].Value}-{heydouga.Groups[2].Value}";
        Match heyzo = Heyzo.Match(clean);
        if (heyzo.Success) return $"HEYZO-{heyzo.Groups[1].Value}";
        Match uncDate = UncensoredDate.Match(clean);
        if (uncDate.Success) return $"{uncDate.Groups[1].Value}{uncDate.Groups[2].Value}{uncDate.Groups[3].Value}";

        string upper = clean.ToUpperInvariant();
        Match c0930 = C0930Family.Match(upper);
        if (c0930.Success) return $"{c0930.Groups[1].Value}-{c0930.Groups[2].Value}{c0930.Groups[3].Value}";
        Match alphaNum = AlphaNumericStudio.Match(upper);
        if (alphaNum.Success) return $"{alphaNum.Groups[1].Value}-{alphaNum.Groups[2].Value}";
        Match numericStudio = NumericStudio.Match(upper);
        if (numericStudio.Success) return $"{numericStudio.Groups[1].Value}-{numericStudio.Groups[2].Value}";
        Match code = Code.Match(upper);
        if (code.Success) return $"{code.Groups[1].Value}-{code.Groups[2].Value}";
        Match single = SingleLetter.Match(upper);
        if (single.Success) return $"{single.Groups[1].Value}-{single.Groups[2].Value}";
        return upper.Replace('_', '-');
    }

    public static bool IsUnsupported(string value) => value.StartsWith("FC2-", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> DirectPathSlugs(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized)) return [];
        Match siteDate = Regex.Match(normalized.Trim(), @"^(?:1PONDO|CARIB|10MUSUME|PACO)-(\d{6}[_-]\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (siteDate.Success) return [siteDate.Groups[1].Value];
        return MovieNumberFallback.QueryCandidates(normalized);
    }

    internal static bool IsLikelyUncensored(string normalized) =>
        normalized.StartsWith("HEYZO-", StringComparison.OrdinalIgnoreCase)
        || normalized.StartsWith("1PONDO-", StringComparison.OrdinalIgnoreCase)
        || normalized.StartsWith("CARIB-", StringComparison.OrdinalIgnoreCase)
        || normalized.StartsWith("10MUSUME-", StringComparison.OrdinalIgnoreCase)
        || normalized.StartsWith("PACO-", StringComparison.OrdinalIgnoreCase)
        || normalized.StartsWith("HEYDOUGA-", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(normalized, @"^\d{6}[_-]\d{2,3}$", RegexOptions.CultureInvariant)
        || Regex.IsMatch(normalized, @"^[NK]\d{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Parses a 6-digit uncensored date code (e.g. 052721-001 Caribbeancom vs 052721_001 1Pondo/Paco,
    /// with or without explicit studio prefix). The separator ('-' vs '_') identifies the studio and
    /// must never be collapsed across studios.
    /// </summary>
    internal static bool TryParseUncensoredDateCode(
        string? value,
        out string? sitePrefix,
        out string dateDigits,
        out char separator,
        out string sequence)
    {
        sitePrefix = null;
        dateDigits = "";
        separator = '\0';
        sequence = "";
        string clean = WebUtility.HtmlDecode(value ?? "").Trim().ToUpperInvariant();
        if (clean.Length == 0) return false;

        Match prefixed = StrictPrefixedUncensoredDate.Match(clean);
        if (prefixed.Success) {
            string rawSite = prefixed.Groups["site"].Value;
            sitePrefix = rawSite switch {
                "CARIBBEANCOM" => "CARIB",
                "PACOPACOMAMA" => "PACO",
                _ => rawSite,
            };
            dateDigits = prefixed.Groups["date"].Value;
            // Canonical studio separator: CARIB uses '-', while 1PONDO/10MUSUME/PACO use '_'.
            separator = sitePrefix == "CARIB" ? '-' : '_';
            sequence = prefixed.Groups["seq"].Value;
            return true;
        }

        Match bare = StrictBareUncensoredDate.Match(clean);
        if (bare.Success) {
            dateDigits = bare.Groups["date"].Value;
            separator = bare.Groups["sep"].Value[0];
            sequence = bare.Groups["seq"].Value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true/false when either side is a 6-digit uncensored date code (strictly enforcing
    /// '-' vs '_' separator equality and explicit studio compatibility), or null when neither side
    /// is an uncensored date code so callers can fall through to standard code equivalence.
    /// </summary>
    internal static bool? CompareUncensoredDateCodes(string? left, string? right)
    {
        bool leftParsed = TryParseUncensoredDateCode(left, out string? siteA, out string dateA, out char sepA, out string seqA);
        bool rightParsed = TryParseUncensoredDateCode(right, out string? siteB, out string dateB, out char sepB, out string seqB);
        if (!leftParsed && !rightParsed) return null;
        if (!leftParsed || !rightParsed) return false;
        if (!string.Equals(dateA, dateB, StringComparison.Ordinal)
            || !string.Equals(seqA, seqB, StringComparison.Ordinal)
            || sepA != sepB)
            return false;
        if (siteA is not null && siteB is not null && !string.Equals(siteA, siteB, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    internal static string NormalizePreservingUncensoredSeparator(string? value)
    {
        string trimmed = WebUtility.HtmlDecode(value ?? "").Trim().ToUpperInvariant();
        if (TryParseUncensoredDateCode(trimmed, out string? site, out string date, out char sep, out string seq))
            return site is null ? $"{date}{sep}{seq}" : $"{site}-{date}{sep}{seq}";
        return trimmed.Replace('_', '-');
    }

    internal static string ComparableKeyPreservingUncensoredSeparator(string? value)
    {
        if (TryParseUncensoredDateCode(value, out _, out string date, out char sep, out string seq))
            return $"{date}{sep}{seq}";
        return (value ?? "").Replace("-", "").Replace("_", "").Replace(" ", "").Trim().ToUpperInvariant();
    }

    internal static bool CodeMatches(string left, string right)
    {
        string a = Normalize(left);
        string b = Normalize(right);
        if (CompareUncensoredDateCodes(a, b) is bool uncensoredMatch)
            return uncensoredMatch;
        if (Comparable(a).Equals(Comparable(b), StringComparison.OrdinalIgnoreCase)) return true;
        if (Comparable(StripUncensoredSite(a)).Equals(Comparable(StripUncensoredSite(b)), StringComparison.OrdinalIgnoreCase)) return true;
        Match la = Regex.Match(a, @"^((?:\d{2,4})?[A-Z]{2,12})-?(\d{2,12})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Match rb = Regex.Match(b, @"^((?:\d{2,4})?[A-Z]{2,12})-?(\d{2,12})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (la.Success && rb.Success && la.Groups[1].Value.Equals(rb.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) {
            string ld = la.Groups[2].Value, rd = rb.Groups[2].Value;
            if (ld.Length >= 3 && rd.Length >= 3 && ld.TrimStart('0').Equals(rd.TrimStart('0'), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string StripUncensoredSite(string code) =>
        Regex.Replace(code, @"^(?:1PONDO|CARIB|10MUSUME|PACO)-", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Comparable(string value) => value.Replace("-", "").Replace("_", "").Replace(" ", "").Trim().ToUpperInvariant();
}

internal static class JavBusParser
{
    private static readonly Regex H3 = new(@"<h3[^>]*>(.*?)</h3>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BigImage = new(@"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bbigImage\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Sample = new(@"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bsample-box\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MovieBox = new(@"<a\b(?=(?:[^>]*?\bclass\s*=\s*[""'][^""']*\bmovie-box\b[^""']*[""']))(?=(?:[^>]*?\bhref\s*=\s*[""']([^""']+)[""']))[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex DateTag = new(@"<date\b[^>]*>(.*?)</date>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Genre = new(@"href\s*=\s*[""'][^""']*/genre/[^""']+[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Actor = new(@"href\s*=\s*[""'][^""']*/star/[^""']+[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ActorLink = new(@"<a\b[^>]*href\s*=\s*[""'][^""']*/star/[^""']+[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Image = new(@"<img\b[^>]*\bsrc\s*=\s*[""']([^""']+)[""'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public static ProviderMetadata Parse(string html, string webUrl, string fallbackCode)
    {
        string code = Code(html) ?? fallbackCode;
        string? title = Title(html);
        var images = new List<MetadataImage>();
        string? cover = Absolute(First(BigImage, html), webUrl);
        if (!string.IsNullOrWhiteSpace(cover)) {
            images.Add(new("Poster", cover));
            images.Add(new("Fanart", cover));
        }
        images.AddRange(Sample.Matches(html).Select(match => Absolute(Html(match.Groups[1].Value), webUrl))
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).Take(30)
            .Select(value => new MetadataImage("Preview", value!)));
        return new("JavBus", code, code, title, null,
            Field(html, "導演", "导演", "監督", "Director"),
            Field(html, "製作商", "制作商", "メーカー", "Studio"),
            Field(html, "發行商", "发行商", "レーベル", "Label"),
            Field(html, "系列", "シリーズ", "Series"),
            Duration(Field(html, "長度", "长度", "収録時間", "Length")),
            Date(Field(html, "發行日期", "发行日期", "発売日", "Release Date")),
            webUrl,
            Links(Genre, html),
            Links(Actor, html),
            images,
            ActorImages: ActorImages(html, webUrl));
    }

    public static IReadOnlyList<(string Code, string Url)> ParseSearchResults(string html, string baseUrl)
    {
        var results = new List<(string Code, string Url)>();
        foreach (Match box in MovieBox.Matches(html)) {
            string? url = Absolute(Html(box.Groups[1].Value), baseUrl);
            if (string.IsNullOrWhiteSpace(url)) continue;
            Match dateMatch = DateTag.Match(box.Groups[2].Value);
            string? cardCode = dateMatch.Success ? Html(dateMatch.Groups[1].Value) : null;
            if (string.IsNullOrWhiteSpace(cardCode)) {
                cardCode = Uri.TryCreate(url, UriKind.Absolute, out Uri? u)
                    ? Uri.UnescapeDataString(u.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "")
                    : null;
            }
            if (!string.IsNullOrWhiteSpace(cardCode))
                results.Add((cardCode.Trim(), url));
        }
        return results;
    }

    public static string? Code(string html) => Field(html, "識別碼", "识别码", "品番", "番号", "ID");
    public static string? CoverUrl(string html, string webUrl) => Absolute(First(BigImage, html), webUrl);
    public static string? ReleaseDate(string html) => Date(Field(html, "發行日期", "发行日期", "発売日", "Release Date"));
    public static string? Title(string html)
    {
        string? text = Html(First(H3, html));
        if (string.IsNullOrWhiteSpace(text)) return null;
        string? code = Code(html);
        return !string.IsNullOrWhiteSpace(code) && text.StartsWith(code, StringComparison.OrdinalIgnoreCase)
            ? text[code.Length..].Trim([' ', '\t', '-', '　'])
            : text;
    }
    private static string? Field(string html, params string[] labels)
    {
        foreach (string label in labels) {
            string pattern = $@"<span[^>]*class\s*=\s*[""'][^""']*\bheader\b[^""']*[""'][^>]*>\s*{Regex.Escape(label)}\s*[:：]?\s*</span>\s*(.*?)\s*</p>";
            Match match = Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (match.Success) {
                string value = NormalizeSpace(Html(match.Groups[1].Value));
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            string twoParagraphPattern = $@"<p[^>]*class\s*=\s*[""'][^""']*\bheader\b[^""']*[""'][^>]*>\s*{Regex.Escape(label)}\s*[:：]?\s*</p>\s*<p[^>]*>(.*?)</p>";
            Match altMatch = Regex.Match(html, twoParagraphPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (altMatch.Success) {
                string value = NormalizeSpace(Html(altMatch.Groups[1].Value));
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        return null;
    }
    private static string NormalizeSpace(string value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();
    private static IReadOnlyList<string> Links(Regex regex, string html) => regex.Matches(html).Select(match => Html(match.Groups[1].Value))
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static IReadOnlyList<ActorImageMetadata> ActorImages(string html, string webUrl) =>
        ActorLink.Matches(html)
            .Select(match => {
                string body = match.Groups[1].Value;
                string? image = Absolute(First(Image, body), webUrl);
                string name = Html(body);
                return !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(image) && !IsPlaceholderActorImage(image)
                    ? new ActorImageMetadata(name, image, "JavBus")
                    : null;
            })
            .Where(value => value is not null)
            .Cast<ActorImageMetadata>()
            .DistinctBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    private static bool IsPlaceholderActorImage(string imageUrl) =>
        imageUrl.Contains("nowprinting", StringComparison.OrdinalIgnoreCase)
        || imageUrl.Contains("no-image", StringComparison.OrdinalIgnoreCase)
        || imageUrl.Contains("noimage", StringComparison.OrdinalIgnoreCase);
    private static string? First(Regex regex, string html) => regex.Match(html) is { Success: true } match ? Html(match.Groups[1].Value) : null;
    private static string Html(string? value) => Regex.Replace(WebUtility.HtmlDecode(value ?? ""), "<.*?>", " ").Trim();
    private static string? Absolute(string? value, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? page)
            || page.Scheme is not ("http" or "https")) return null;
        return Uri.TryCreate(page, value, out Uri? uri) && uri.Scheme is "http" or "https"
            ? uri.ToString()
            : null;
    }
    private static int? Duration(string? value) => Regex.Match(value ?? "", @"\d+") is { Success: true } match && int.TryParse(match.Value, out int minutes) ? minutes * 60 : null;
    private static string? Date(string? value) => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date) && date.Year > 1900 ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
}

internal static class JavBusErrors
{
    public static string ForStatus(HttpStatusCode status) => status switch {
        HttpStatusCode.Forbidden => "JavBus 请求被拒绝，请检查网络、代理或 Cookie。",
        (HttpStatusCode)429 => "JavBus 请求过于频繁，请稍后再试。",
        HttpStatusCode.NotFound => "JavBus 未找到对应番号。",
        _ => $"JavBus 请求失败：HTTP {(int)status} {status}",
    };
}
