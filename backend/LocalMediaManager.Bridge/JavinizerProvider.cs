using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Metadata provider backed by a self-hosted javinizer-go container (ghcr.io/javinizer/javinizer-go).
/// Maps /api/v1/scrape responses without any CAPTCHA/anti-bot bypass sidecars.
/// </summary>
public sealed class JavinizerProvider : IMetadataProvider
{
    private readonly Func<int, ProviderNetworkSettingsDto?, HttpClient> createClient;
    private readonly ConcurrentDictionary<string, CachedScrape> scrapeCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedScrape(ProviderMetadata Metadata, DateTimeOffset ExpiresAt);

    public string Name => "Javinizer";

    public JavinizerProvider(Func<int, ProviderNetworkSettingsDto?, HttpClient>? clientFactory = null)
    {
        createClient = clientFactory ?? ((timeoutSeconds, network) => ProviderHttpClients.Create(timeoutSeconds, network));
    }

    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
        string code,
        MetadataProviderContext settings,
        CancellationToken cancellationToken)
    {
        JavinizerSettingsDto config = settings.Javinizer;
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.BaseUrl))
            return [];

        string query = JavBusCode.Normalize(code);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        ProviderMetadata? parsed = await ScrapeMovieAsync(query, settings, force: settings.ForceRefresh, cancellationToken).ConfigureAwait(false);
        if (parsed is null || !ProviderMetadataEvidence.HasUsefulMetadata(parsed))
            return [];

        string externalId = string.IsNullOrWhiteSpace(parsed.ExternalId) ? parsed.Code : parsed.ExternalId;
        PruneExpiredCache();
        scrapeCache[CacheKey(config.BaseUrl, externalId)] = new(parsed, DateTimeOffset.UtcNow.AddMinutes(3));
        scrapeCache[CacheKey(config.BaseUrl, query)] = new(parsed, DateTimeOffset.UtcNow.AddMinutes(3));

        string? coverUrl = parsed.Images
            .FirstOrDefault(i => i.Type.Equals("Poster", StringComparison.OrdinalIgnoreCase))?.Url
            ?? parsed.Images.FirstOrDefault(i => i.Type.Equals("Fanart", StringComparison.OrdinalIgnoreCase))?.Url;

        return [new MetadataSearchResult(
            "Javinizer",
            externalId,
            parsed.Code,
            parsed.Title ?? parsed.OriginalTitle,
            parsed.ReleaseDate,
            coverUrl,
            "Javinizer")];
    }

    public async Task<ProviderMetadata?> GetMetadataAsync(
        MetadataSearchResult result,
        MetadataProviderContext settings,
        CancellationToken cancellationToken)
    {
        JavinizerSettingsDto config = settings.Javinizer;
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.BaseUrl))
            return null;

        string lookup = string.IsNullOrWhiteSpace(result.Code) ? result.ExternalId : result.Code;
        string normalized = JavBusCode.Normalize(lookup);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        string key = CacheKey(config.BaseUrl, normalized);
        if (scrapeCache.TryGetValue(key, out CachedScrape? cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Metadata;

        ProviderMetadata? fresh = await ScrapeMovieAsync(normalized, settings, force: settings.ForceRefresh, cancellationToken).ConfigureAwait(false);
        if (fresh is not null) {
            PruneExpiredCache();
            scrapeCache[key] = new(fresh, DateTimeOffset.UtcNow.AddMinutes(3));
        }
        return fresh;
    }

    private void PruneExpiredCache()
    {
        if (scrapeCache.Count <= 256) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, CachedScrape> pair in scrapeCache) {
            if (pair.Value.ExpiresAt <= now) scrapeCache.TryRemove(pair.Key, out _);
        }
    }

    public Task<IReadOnlyList<MetadataImage>> GetImagesAsync(ProviderMetadata metadata, CancellationToken cancellationToken) =>
        Task.FromResult(metadata.Images);

    public async Task<ProviderConnectionResult> TestConnectionAsync(
        MetadataProviderContext settings,
        CancellationToken cancellationToken)
    {
        JavinizerSettingsDto config = settings.Javinizer;
        if (!Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out Uri? baseUri) || baseUri.Scheme is not ("http" or "https"))
            return new(false, "Javinizer", "Javinizer 服务地址无效，请输入有效的 HTTP 或 HTTPS URL。", 0, "InvalidUrl");

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            using HttpClient client = CreateConfiguredClient(Math.Clamp(config.TimeoutSeconds, 5, 180), baseUri, config.ApiToken, settings.Network);
            using HttpResponseMessage healthResponse = await client.GetAsync("health", cancellationToken).ConfigureAwait(false);
            if (!healthResponse.IsSuccessStatusCode)
            {
                sw.Stop();
                int status = (int)healthResponse.StatusCode;
                string code = status == 503 ? "Initializing"
                    : status is 401 or 403 ? "AuthenticationFailed"
                    : status >= 500 ? "UpstreamError"
                    : "HealthCheckFailed";
                string detail = code switch {
                    "Initializing" => "Javinizer 容器/服务首次初始化中（HTTP 503），请等待 60–90 秒后重试。",
                    "AuthenticationFailed" => "Javinizer /health 认证失败，请核对 API Token。",
                    "UpstreamError" => $"Javinizer /health 上游异常（HTTP {status}），请查看容器日志。",
                    _ => $"Javinizer /health 返回 HTTP {status}。",
                };
                return new(false, "Javinizer", detail, sw.ElapsedMilliseconds, code);
            }

            using HttpResponseMessage apiResponse = await client.GetAsync("api/v1/movies?limit=1", cancellationToken).ConfigureAwait(false);
            sw.Stop();
            if (apiResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                string authHint = string.IsNullOrWhiteSpace(config.ApiToken)
                    ? $"Javinizer 需要 API Token 认证（HTTP {(int)apiResponse.StatusCode}），请先自动同步或手动填写 API Token。"
                    : $"Javinizer 接口认证失败（HTTP {(int)apiResponse.StatusCode}），请核对 API Token。";
                return new(false, "Javinizer", authHint, sw.ElapsedMilliseconds, "AuthenticationFailed");
            }
            if (apiResponse.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                string errBody = await apiResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (errBody.Contains("not initialized", StringComparison.OrdinalIgnoreCase))
                {
                    return new(false, "Javinizer",
                        "Javinizer 尚未完成首次初始化（HTTP 503），请完成首次初始化并配置 API Token。",
                        sw.ElapsedMilliseconds, "Initializing");
                }
            }
            if (!apiResponse.IsSuccessStatusCode)
            {
                int status = (int)apiResponse.StatusCode;
                string code = status == 503 ? "Initializing"
                    : status is 401 or 403 ? "AuthenticationFailed"
                    : status >= 500 ? "UpstreamError"
                    : "ApiCheckFailed";
                return new(false, "Javinizer",
                    $"Javinizer API 检查返回 HTTP {status}（{code}）。",
                    sw.ElapsedMilliseconds, code);
            }

            string healthBody = await healthResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? detectedVersion = healthResponse.Headers.TryGetValues("X-Javinizer-Version", out IEnumerable<string>? ver)
                ? ver.FirstOrDefault()?.Trim()
                : null;
            string scraperHint = "";
            if (!string.IsNullOrWhiteSpace(healthBody)) {
                try {
                    using JsonDocument healthDoc = JsonDocument.Parse(healthBody);
                    if (healthDoc.RootElement.ValueKind == JsonValueKind.Object) {
                        if (string.IsNullOrWhiteSpace(detectedVersion)) {
                            detectedVersion = FirstNonBlank(
                                Str(healthDoc.RootElement, "version"),
                                Str(healthDoc.RootElement, "appVersion"),
                                Str(healthDoc.RootElement, "buildVersion"));
                        }
                        if (TryGetPropertyInsensitive(healthDoc.RootElement, "scrapers", out JsonElement scrapersEl)
                            && scrapersEl.ValueKind == JsonValueKind.Array) {
                            string[] enabledScrapers = scrapersEl.EnumerateArray()
                                .Where(item => item.ValueKind == JsonValueKind.String)
                                .Select(item => item.GetString()?.Trim() ?? "")
                                .Where(item => !string.IsNullOrWhiteSpace(item))
                                .ToArray();
                            if (enabledScrapers.Length == 1 && enabledScrapers[0].Equals("r18dev", StringComparison.OrdinalIgnoreCase)) {
                                scraperHint = "（当前仅启用默认源 r18dev，如需覆盖更多番号可在 Javinizer 面板开启其他数据源）";
                            }
                        }
                    }
                } catch (JsonException) { /* ignore non-JSON /health payloads */ }
            }
            string versionNote = !string.IsNullOrWhiteSpace(detectedVersion) ? $"（{detectedVersion}）" : "";
            return new(true, "Javinizer", $"Javinizer 连接与接口检查通过{versionNote}。{scraperHint}", sw.ElapsedMilliseconds, "Available");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new(false, "Javinizer", "连接 Javinizer 超时，请检查容器状态、端口或网络代理。", sw.ElapsedMilliseconds, "Timeout");
        }
        catch (Exception error)
        {
            sw.Stop();
            bool refused = error is HttpRequestException http
                && (http.InnerException is System.Net.Sockets.SocketException socket
                    && socket.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused
                    || error.Message.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
                    || error.Message.Contains("connection refused", StringComparison.OrdinalIgnoreCase));
            string code = refused ? "ConnectionRefused" : "ConnectionFailed";
            string message = refused
                ? "Javinizer 连接被拒绝：容器未运行或端口未监听。请先启动 Javinizer 容器。"
                : $"连接 Javinizer 失败：{error.Message}";
            return new(false, "Javinizer", message, sw.ElapsedMilliseconds, code);
        }
    }

    private async Task<ProviderMetadata?> ScrapeMovieAsync(
        string code,
        MetadataProviderContext settings,
        bool force,
        CancellationToken cancellationToken)
    {
        JavinizerSettingsDto config = settings.Javinizer;
        if (!Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out Uri? baseUri) || baseUri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Javinizer 服务地址必须是有效的 HTTP 或 HTTPS URL。");

        int effectiveTimeout = Math.Clamp(config.TimeoutSeconds, 8, 180);
        using HttpClient client = CreateConfiguredClient(effectiveTimeout, baseUri, config.ApiToken, settings.Network);
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "api/v1/scrape",
            new { id = code, force },
            cancellationToken).ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (settings.ResponseCapture is not null)
            await settings.ResponseCapture("Javinizer", "json", body, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException($"Javinizer API 认证失败：HTTP {(int)response.StatusCode}");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Javinizer 请求触发限速：HTTP 429");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(FormatScrapeFailureMessage((int)response.StatusCode, body));

        if (string.IsNullOrWhiteSpace(body))
            return null;

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        JsonElement movieEl = root.ValueKind == JsonValueKind.Object
            && TryGetPropertyInsensitive(root, "movie", out JsonElement inner)
            && inner.ValueKind == JsonValueKind.Object
            ? inner
            : root;

        if (movieEl.ValueKind != JsonValueKind.Object)
            return null;

        string? parsedCode = FirstNonBlank(Str(movieEl, "code"), Str(movieEl, "id"), code);
        string finalCode = JavBusCode.Normalize(parsedCode ?? code);
        if (string.IsNullOrWhiteSpace(finalCode)) finalCode = code;
        string externalId = FirstNonBlank(Str(movieEl, "id"), Str(movieEl, "code"), finalCode) ?? finalCode;

        string? title = FirstNonBlank(Str(movieEl, "display_title"), Str(movieEl, "title"));
        string? originalTitle = Str(movieEl, "original_title");
        string? description = Str(movieEl, "description");
        string? releaseDate = NormalizeReleaseDate(Str(movieEl, "release_date"));
        int? runtimeMinutes = IntOrNull(movieEl, "runtime");
        int? durationSeconds = runtimeMinutes is > 0 ? runtimeMinutes.Value * 60 : null;
        string? director = Str(movieEl, "director");
        string? studio = FirstNonBlank(Str(movieEl, "maker"), Str(movieEl, "studio"), Str(movieEl, "seller"));
        string? publisher = FirstNonBlank(Str(movieEl, "label"), Str(movieEl, "publisher"));
        string? series = Str(movieEl, "series");
        decimal? rawRating = DecimalOrNull(movieEl, "rating_score")
            ?? DecimalOrNull(movieEl, "score")
            ?? DecimalOrNull(movieEl, "rating")
            ?? NestedDecimal(movieEl, "rating", "score");
        string? sourceNameHint = FirstNonBlank(Str(movieEl, "source_name"), Str(movieEl, "source_url"));
        bool fivePoint = string.IsNullOrWhiteSpace(sourceNameHint) || MetadataRatingNormalizer.IsFivePointSite(sourceNameHint);
        decimal? rating = MetadataRatingNormalizer.NormalizeToTenPoint(rawRating, fivePointScale: fivePoint);
        string? webUrl = ResolveOptionalUrl(baseUri, Str(movieEl, "source_url"));

        List<string> genres = ExtractGenres(movieEl);
        (List<string> actors, List<ActorImageMetadata> actorImages) = ExtractActresses(movieEl, baseUri);
        (List<MetadataImage> images, List<MetadataImage> fallbackImages) = ExtractImages(movieEl, baseUri);

        string rawHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var fieldSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(title)) fieldSources["Title"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(originalTitle)) fieldSources["OriginalTitle"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(description)) fieldSources["Description"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(releaseDate)) fieldSources["ReleaseDate"] = "Javinizer";
        if (durationSeconds is > 0) fieldSources["Duration"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(director)) fieldSources["Director"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(studio) || !string.IsNullOrWhiteSpace(publisher)) fieldSources["Studio"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(publisher)) fieldSources["Publisher"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(series)) fieldSources["Series"] = "Javinizer";
        if (rating is > 0) fieldSources["Rating"] = "Javinizer";
        if (!string.IsNullOrWhiteSpace(webUrl)) fieldSources["SourceURL"] = "Javinizer";
        if (actors.Count > 0) fieldSources["Actors"] = "Javinizer";
        if (genres.Count > 0) fieldSources["Genres"] = "Javinizer";
        foreach (string imgType in images.Select(i => i.Type).Distinct(StringComparer.OrdinalIgnoreCase))
            fieldSources[imgType] = "Javinizer";

        return new ProviderMetadata(
            "Javinizer",
            externalId,
            finalCode,
            title,
            description,
            director,
            studio,
            publisher,
            series,
            durationSeconds,
            releaseDate,
            webUrl,
            genres,
            actors,
            images,
            rating,
            originalTitle,
            null,
            actorImages,
            Confidence: 0.9,
            FieldSources: fieldSources,
            RawResponseHash: rawHash,
            FallbackImages: fallbackImages);
    }

    private HttpClient CreateConfiguredClient(int timeoutSeconds, Uri baseUri, string apiToken, ProviderNetworkSettingsDto? network)
    {
        HttpClient client = createClient(timeoutSeconds, ProviderHttpClients.ForEndpoint(baseUri.ToString(), network));
        if (client.BaseAddress is null)
            client.BaseAddress = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/");
        if (!string.IsNullOrWhiteSpace(apiToken))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());
        return client;
    }

    private static string CacheKey(string baseUrl, string code) =>
        $"{baseUrl.Trim().TrimEnd('/')}|{code.Trim().ToUpperInvariant()}";

    internal static string FormatScrapeFailureMessage(int statusCode, string? rawBody)
    {
        string detail = ExtractErrorDetail(rawBody);
        if (string.IsNullOrWhiteSpace(detail))
            return $"Javinizer 请求失败：HTTP {statusCode}";

        string hint = detail.Contains("circuit breaker", StringComparison.OrdinalIgnoreCase)
            ? "（Javinizer 内部数据源连续失败已熔断，请确认 Javinizer 代理已生效并在必要时重启 Javinizer 容器）"
            : "";
        return $"Javinizer 请求失败：HTTP {statusCode}（{detail}）{hint}";
    }

    private static string ExtractErrorDetail(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return "";
        string trimmed = rawBody.Trim();
        try {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) {
                string? msg = FirstNonBlank(Str(doc.RootElement, "error"), Str(doc.RootElement, "message"), Str(doc.RootElement, "detail"));
                if (!string.IsNullOrWhiteSpace(msg))
                    return SanitizeDetail(msg);
            }
        } catch { /* fall back to plain snippet */ }
        return SanitizeDetail(trimmed);
    }

    private static string SanitizeDetail(string text)
    {
        string singleLine = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        singleLine = ProviderSecretRedactor.Redact(singleLine);
        return singleLine.Length > 240 ? singleLine[..240] + "…" : singleLine;
    }

    private static List<string> ExtractGenres(JsonElement movie)
    {
        var genres = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetPropertyInsensitive(movie, "genres", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return genres;

        foreach (JsonElement item in arr.EnumerateArray())
        {
            string? name = item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : item.ValueKind == JsonValueKind.Object ? Str(item, "name") : null;
            string clean = (name ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
                genres.Add(clean);
        }
        return genres;
    }

    private static (List<string> Actors, List<ActorImageMetadata> ActorImages) ExtractActresses(JsonElement movie, Uri baseUri)
    {
        var actors = new List<string>();
        var actorImages = new List<ActorImageMetadata>();
        var seenActors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!TryGetPropertyInsensitive(movie, "actresses", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return (actors, actorImages);

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string simple = (item.GetString() ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(simple) && seenActors.Add(simple))
                    actors.Add(simple);
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object) continue;

            string? jp = Str(item, "japanese_name");
            string? first = Str(item, "first_name");
            string? last = Str(item, "last_name");
            string full = string.Join(' ', new[] { last, first }.Where(v => !string.IsNullOrWhiteSpace(v))).Trim();
            string? display = FirstNonBlank(jp, full, Str(item, "name"));
            if (string.IsNullOrWhiteSpace(display)) continue;

            if (seenActors.Add(display))
                actors.Add(display);

            string? thumb = ResolveOptionalUrl(baseUri, Str(item, "thumb_url"));
            if (!string.IsNullOrWhiteSpace(thumb))
                actorImages.Add(new ActorImageMetadata(display, thumb, "Javinizer"));
        }

        return (actors, actorImages);
    }

    private static (List<MetadataImage> Images, List<MetadataImage> FallbackImages) ExtractImages(JsonElement movie, Uri baseUri)
    {
        var images = new List<MetadataImage>();
        var fallback = new List<MetadataImage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddImage(List<MetadataImage> target, string type, string? rawUrl)
        {
            string? resolved = ResolveOptionalUrl(baseUri, rawUrl);
            if (string.IsNullOrWhiteSpace(resolved)) return;
            if (seen.Add($"{type}\0{resolved}"))
                target.Add(new MetadataImage(type, resolved, "Javinizer"));
        }

        string? posterUrl = ResolveOptionalUrl(baseUri, FirstNonBlank(Str(movie, "poster_url"), Str(movie, "cropped_poster_url")));
        string? origPoster = ResolveOptionalUrl(baseUri, Str(movie, "original_poster_url"));
        string? croppedPoster = ResolveOptionalUrl(baseUri, Str(movie, "cropped_poster_url"));
        string? coverUrl = ResolveOptionalUrl(baseUri, Str(movie, "cover_url"));
        string? origCover = ResolveOptionalUrl(baseUri, Str(movie, "original_cover_url"));

        if (!string.IsNullOrWhiteSpace(posterUrl))
            AddImage(images, "Poster", posterUrl);
        else if (!string.IsNullOrWhiteSpace(origPoster))
            AddImage(images, "Poster", origPoster);
        else if (!string.IsNullOrWhiteSpace(coverUrl))
            AddImage(images, "Poster", coverUrl);

        if (!string.IsNullOrWhiteSpace(origPoster)) AddImage(fallback, "Poster", origPoster);
        if (!string.IsNullOrWhiteSpace(croppedPoster)) AddImage(fallback, "Poster", croppedPoster);

        if (!string.IsNullOrWhiteSpace(coverUrl))
            AddImage(images, "Fanart", coverUrl);
        else if (!string.IsNullOrWhiteSpace(origCover))
            AddImage(images, "Fanart", origCover);
        else if (!string.IsNullOrWhiteSpace(posterUrl))
            AddImage(images, "Fanart", posterUrl);

        if (!string.IsNullOrWhiteSpace(origCover)) AddImage(fallback, "Fanart", origCover);

        if (TryGetPropertyInsensitive(movie, "screenshot_urls", out JsonElement shots) && shots.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement shot in shots.EnumerateArray())
            {
                if (shot.ValueKind == JsonValueKind.String)
                    AddImage(images, "Preview", shot.GetString());
            }
        }

        return (images, fallback);
    }

    private static string? ResolveOptionalUrl(Uri baseUri, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? abs) && abs.Scheme is "http" or "https")
            return abs.ToString();
        if (Uri.TryCreate(baseUri, trimmed, out Uri? rel) && rel.Scheme is "http" or "https")
            return rel.ToString();
        return null;
    }

    private static string? NormalizeReleaseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length >= 10 && DateOnly.TryParseExact(trimmed[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return trimmed[..10];
        return trimmed;
    }

    private static bool TryGetPropertyInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? Str(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return null;
        string? s = el.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static int? IntOrNull(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num)) return num;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        return null;
    }

    private static decimal? DecimalOrNull(JsonElement obj, string name)
    {
        if (!TryGetPropertyInsensitive(obj, name, out JsonElement el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out decimal num)) return num;
        if (el.ValueKind == JsonValueKind.String && decimal.TryParse(el.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
            return parsed;
        return null;
    }

    private static decimal? NestedDecimal(JsonElement obj, string objectName, string fieldName)
    {
        if (!TryGetPropertyInsensitive(obj, objectName, out JsonElement inner) || inner.ValueKind != JsonValueKind.Object)
            return null;
        return DecimalOrNull(inner, fieldName);
    }

    private static string? FirstNonBlank(params string?[] candidates) =>
        candidates.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
