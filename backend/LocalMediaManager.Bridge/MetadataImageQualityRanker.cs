namespace LocalMediaManager.Bridge;

/// <summary>
/// Scores and ranks candidate cover/fanart URLs so official watermark-free high-resolution
/// artwork is selected over watermarked mirrors and low-resolution thumbnails.
/// </summary>
internal static class MetadataImageQualityRanker
{
    private static readonly string[] OfficialDomains = [
        "awsimgsrc.dmm.co.jp",
        "pics.dmm.co.jp",
        "pics.dmm.com",
        "image.mgstage.com",
        "www.prestige-av.com",
        "prestige-av.com",
        "faleno.jp",
        "dahlia-av.jp",
        "ec.sod.co.jp",
        "sod.co.jp",
        "ideapocket.com",
        "s1s1s1.com",
        "moodyz.com",
        "madonna-av.com",
        "1pondo.tv",
        "caribbeancom.com",
        "caribbeancompr.com",
        "10musume.com",
        "pacopacomama.com",
        "heyzo.com",
        "tokyo-hot.com",
        "kin8tengoku.com",
        "c0930.com",
        "h0930.com",
        "h4610.com",
        "muramura.tv",
        "getchu.com",
        "duga.jp",
    ];

    private static readonly string[] CleanMirrorDomains = [
        "javbus.com",
        "buscdn.",
        "javcdn.",
        "seejav.",
        "javlibrary.com",
        "xcity.jp",
        "avbase.net",
    ];

    private static readonly string[] WatermarkProneDomains = [
        "airav.",
        "freejavbt.",
        "iqqtv.",
        "fc2club.",
        "avsox.",
        "jav321.",
        "jdbstatic.",
        "javdb.",
        "missav.",
        "7mmtv.",
        "jable.",
        "netflav.",
        "supjav.",
        "av01.",
    ];

    private static readonly string[] OfficialProviderMarkers = [
        "fanza", "dmm", "mgs", "mgstage", "prestige", "faleno", "dahlia", "sod",
        "1pondo", "caribbeancom", "10musume", "pacopacomama", "heyzo", "getchu", "duga",
    ];

    private static readonly string[] WatermarkProneProviderMarkers = [
        "airav", "freejavbt", "iqqtv", "fc2club", "avsox", "jav321", "javdb",
    ];

    public static int Score(string? url, string? imageType, string? provider = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return int.MinValue;
        string trimmed = url.Trim();
        string lower = trimmed.ToLowerInvariant();
        string normalizedType = MediaStoragePathResolver.NormalizeResourceType(imageType ?? "");
        string providerLower = (provider ?? string.Empty).Trim().ToLowerInvariant();

        string host = string.Empty;
        string pathOnly = lower;
        string pathAndQuery = lower;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)) {
            host = uri.Host.ToLowerInvariant();
            pathOnly = uri.AbsolutePath.ToLowerInvariant();
            pathAndQuery = (uri.AbsolutePath + uri.Query).ToLowerInvariant();
        } else {
            int queryIndex = lower.IndexOf('?');
            if (queryIndex >= 0) pathOnly = lower[..queryIndex];
        }

        int score = ClassifySourceTier(host, pathAndQuery, providerLower);
        score += ScoreResolutionAndWatermarkSignals(host, pathOnly, pathAndQuery, normalizedType);
        return score;
    }

    public static IReadOnlyList<string> RankUrls(IEnumerable<string> urls, string imageType, string? provider = null)
    {
        return urls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select((url, index) => (Url: url, Score: Score(url, imageType, provider), Index: index))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Index)
            .Select(item => item.Url)
            .ToArray();
    }

    /// <summary>
    /// Returns true when a later candidate image is strictly cleaner/higher-res enough to replace
    /// an earlier Poster/Fanart primary (e.g., official HD artwork superseding a watermark-prone mirror
    /// or a tiny low-res thumbnail).
    /// </summary>
    public static bool ShouldReplacePrimary(MetadataImage existing, MetadataImage candidate)
    {
        int existingScore = Score(existing.Url, existing.Type, existing.Provider);
        int candidateScore = Score(candidate.Url, candidate.Type, candidate.Provider);
        return candidateScore >= existingScore + 15;
    }

    private static int ClassifySourceTier(string host, string pathAndQuery, string providerLower)
    {
        // MetaTube proxy endpoint: /v1/images/primary/{provider}/{id}
        if (pathAndQuery.Contains("/v1/images/", StringComparison.Ordinal)) {
            if (HasMarker(pathAndQuery, OfficialProviderMarkers) || HasMarker(providerLower, OfficialProviderMarkers))
                return 100;
            if (pathAndQuery.Contains("/javbus/", StringComparison.Ordinal) || providerLower.Contains("javbus", StringComparison.Ordinal))
                return 78;
            if (HasMarker(pathAndQuery, WatermarkProneProviderMarkers) || HasMarker(providerLower, WatermarkProneProviderMarkers))
                return 30;
            return 68;
        }

        if (MatchesDomain(host, OfficialDomains)) return 100;
        if (MatchesDomain(host, CleanMirrorDomains)) return 78;
        if (MatchesDomain(host, WatermarkProneDomains)) return 30;

        // Relative or self-hosted cached image endpoints (e.g., Amane /api/images/...)
        if (string.IsNullOrEmpty(host) || pathAndQuery.StartsWith("/api/", StringComparison.Ordinal))
            return 65;

        // Provider hint fallback when domain is a CDN mirror.
        if (HasMarker(providerLower, OfficialProviderMarkers)) return 88;
        if (providerLower.Contains("javbus", StringComparison.Ordinal)) return 75;
        if (HasMarker(providerLower, WatermarkProneProviderMarkers)) return 32;

        return 55;
    }

    private static int ScoreResolutionAndWatermarkSignals(string host, string pathOnly, string pathAndQuery, string normalizedType)
    {
        int delta = 0;

        // Explicit watermark / burned-in badge signals always incur a heavy penalty.
        if (pathAndQuery.Contains("watermark", StringComparison.Ordinal)
            || pathAndQuery.Contains("badge=", StringComparison.Ordinal)
            || pathOnly.Contains("/wm/", StringComparison.Ordinal)
            || pathOnly.Contains("_wm.", StringComparison.Ordinal)
            || pathOnly.Contains("-wm.", StringComparison.Ordinal)) {
            delta -= 65;
        }

        // High-resolution official artwork indicators.
        if (host.Contains("awsimgsrc.dmm.co.jp", StringComparison.Ordinal)) {
            delta += 18;
        }
        if (pathOnly.EndsWith("pl.jpg", StringComparison.Ordinal)
            || pathOnly.EndsWith("pl.webp", StringComparison.Ordinal)
            || pathOnly.Contains("/pb_e_", StringComparison.Ordinal)
            || pathOnly.Contains("/pf_e_", StringComparison.Ordinal)
            || pathOnly.Contains("/pf_o_", StringComparison.Ordinal)
            || pathOnly.Contains("_b.jpg", StringComparison.Ordinal)
            || pathOnly.Contains("/cover/", StringComparison.Ordinal)
            || pathOnly.Contains("/big/", StringComparison.Ordinal)
            || pathOnly.Contains("/large/", StringComparison.Ordinal)) {
            delta += 15;
        }

        // Known low-resolution thumbnail suffixes on DMM / MGStage / mirrors.
        if (pathOnly.EndsWith("pt.jpg", StringComparison.Ordinal)
            || pathOnly.EndsWith("pt.webp", StringComparison.Ordinal)
            || pathOnly.Contains("/pb_t1_", StringComparison.Ordinal)
            || pathOnly.Contains("/pf_t1_", StringComparison.Ordinal)
            || pathOnly.Contains("_tiny", StringComparison.Ordinal)
            || pathOnly.Contains("_small", StringComparison.Ordinal)) {
            delta -= 35;
        } else if (pathOnly.EndsWith("ps.jpg", StringComparison.Ordinal)
            || pathOnly.EndsWith("ps.webp", StringComparison.Ordinal)) {
            // DMM ps.jpg is 147x200 low-res; penalize strongly for Fanart and moderately for Poster
            // so HD vertical posters or clean JavBus/awsimgsrc covers win.
            delta -= normalizedType.Equals("Fanart", StringComparison.OrdinalIgnoreCase) ? 40 : 25;
        } else if (pathOnly.Contains("/thumbs/", StringComparison.Ordinal)
            || pathOnly.Contains("/thumb/", StringComparison.Ordinal)
            || pathOnly.EndsWith("_s.jpg", StringComparison.Ordinal)) {
            delta -= normalizedType.Equals("Fanart", StringComparison.OrdinalIgnoreCase) ? 28 : 16;
        }

        return delta;
    }

    private static bool MatchesDomain(string host, string[] patterns)
    {
        if (string.IsNullOrEmpty(host)) return false;
        foreach (string pattern in patterns) {
            if (pattern.EndsWith('.')) {
                if (host.Contains(pattern, StringComparison.Ordinal)) return true;
            } else if (host.Equals(pattern, StringComparison.Ordinal)
                || host.EndsWith("." + pattern, StringComparison.Ordinal)) {
                return true;
            }
        }
        return false;
    }

    private static bool HasMarker(string text, string[] markers)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string marker in markers) {
            if (text.Contains(marker, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
