using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MovieNumberExtractionResult(
    string OriginalFileName,
    string? DetectedNumber,
    string? NormalizedNumber,
    string? MatchedRule,
    double Confidence,
    int? PartIndex,
    IReadOnlyList<string> Warnings);

public interface IMovieNumberExtractor
{
    double MinimumAutoSyncConfidence { get; }
    MovieNumberExtractionResult Extract(string fileName);
    bool AreEquivalent(string expected, string actual, string? providerExternalId = null);
}

public sealed class MovieNumberExtractor : IMovieNumberExtractor
{
    private readonly MovieNumberRuleSet rules;
    private readonly IReadOnlyList<CompiledCandidateRule> candidates;
    private readonly IReadOnlyList<CompiledTextRule> noise;
    private readonly IReadOnlyList<CompiledTextRule> suffixes;
    private readonly IReadOnlyList<CompiledTextRule> parts;
    private readonly IReadOnlyList<CompiledTextRule> comparisonAliases;

    public MovieNumberExtractor(string ruleFilePath)
    {
        string json = File.ReadAllText(ruleFilePath);
        rules = JsonSerializer.Deserialize<MovieNumberRuleSet>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("番号识别规则库为空。");
        Validate(rules);
        string tail = string.Join('|', rules.SuffixRules.Concat(rules.PartRules)
            .Select(rule => $"(?:{TrimAnchors(rule.Pattern)})"));
        candidates = rules.CandidateRules.OrderByDescending(rule => rule.Priority)
            .Select(rule => new CompiledCandidateRule(rule, Compile(rule.Pattern.Replace("{{TAIL}}", tail, StringComparison.Ordinal)))).ToArray();
        noise = rules.NoiseRules.Select(rule => new CompiledTextRule(rule.Id, Compile(rule.Pattern), rule.Replacement)).ToArray();
        suffixes = rules.SuffixRules.Select(rule => new CompiledTextRule(rule.Id, Compile(rule.Pattern), string.Empty)).ToArray();
        parts = rules.PartRules.Select(rule => new CompiledTextRule(rule.Id, Compile(rule.Pattern), string.Empty)).ToArray();
        comparisonAliases = (rules.ComparisonAliasRules ?? []).Select(rule =>
            new CompiledTextRule(rule.Id, Compile(rule.Pattern), rule.Replacement)).ToArray();
    }

    private static readonly HashSet<string> BlockedPrefixes = new(StringComparer.OrdinalIgnoreCase) {
        "COM", "NET", "ORG", "XYZ", "VIP", "TOP", "CC", "ME", "TV", "CN", "JP", "TW", "HK",
        "IO", "CO", "LA", "PW", "GG", "TO", "SX", "INFO", "SITE", "APP", "CLUB", "PRO", "ONE",
        "WWW", "HTTP", "HTTPS", "MP4", "MKV", "AVI", "WMV", "MOV",
        "ONLYFANS", "FANSLY", "MANYVIDS", "PATREON", "JUSTFORFANS", "LOYALFANS", "PORNHUB", "XVIDEOS", "XNXX", "CHATURBATE",
        "PORN", "XXX", "HEVC", "X264", "X265", "H264", "H265",
        "PART", "DISC", "SCENE", "VIDEO", "MOVIE", "EPISODE", "SEASON", "VERSION", "CLIP", "SAMPLE", "TRAILER",
        "VLOG", "STUDIO",
        "P2P", "KTR", "KLEENEX",
        "BLACKED", "BLACKEDRAW", "TUSHY", "TUSHYRAW", "VIXEN", "DEEPER", "SLAYED", "BRAZZERS", "BANGBROS",
        "NAUGHTYAMERICA", "REALITYKINGS", "MOFOS", "NUBILES", "NUBILEFILMS", "KELLYMADISON", "EVILANGEL", "JULESJORDAN",
        "TWISTYS", "BABES", "METART", "XART", "SEXART", "PLAYBOY", "PENTHOUSE", "DIGITALPLAYGROUND", "MARCDORCEL",
        "TEAMSKEET", "MYLF", "PURETABOO", "ADULTTIME", "FAKEHOSTEL", "FAKETAXI", "PUBLICAGENT", "CZECHCASTING",
        "WOWGIRLS", "JOYMII", "NEWSENSATIONS", "SWEETHEARTVIDEO", "GIRLFRIENDSFILMS", "LESBIANX", "HARDX", "DARKX",
        "DEVILSFILM", "LEGALPORNO",
    };

    private static readonly Regex WesternDotDateReleaseRegex = new(
        @"(?i)(?:^|[\s._-])[A-Z][A-Z0-9-]{1,28}\.(?:(?:19|20)\d{2}|\d{2})\.(?:0[1-9]|1[0-2])\.(?:0[1-9]|[12]\d|3[01])\.[A-Z]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex WesternDotXxxReleaseRegex = new(
        @"(?i)(?:[A-Z][A-Z0-9-]{0,30}\.){3,10}XXX(?:\.|$|[^A-Z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex WesternCreatorPlatformPrefixRegex = new(
        @"(?i)^(?:91porn|OnlyFans|Fansly|ManyVids|Patreon|JustForFans|LoyalFans|Pornhub|XVideos|XNXX|Chaturbate|MyFreeCams|CamSoda|BongaCams)(?:[\s._@-]+|$)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex HyphenYearMonthContinuationRegex = new(
        @"^-(?:0[1-9]|1[0-2])(?=$|[^A-Z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex DotDateContinuationRegex = new(
        @"^\.(?:0[1-9]|1[0-2])\.(?:0[1-9]|[12]\d|3[01])(?=$|[^0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex HyphenDateContinuationRegex = new(
        @"^-(?:0[1-9]|1[0-2])-(?:0[1-9]|[12]\d|3[01])(?=$|[^0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex DotWordContinuationRegex = new(
        @"^\.[A-Za-z]{2,}(?=$|[^A-Za-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex HyphenWordContinuationRegex = new(
        @"^[-_][A-Za-z]{2,}(?=$|[^A-Za-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex BracketDelimiterRegex = new(
        @"[\[\]【】()（）]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex LegacyTailExplicitPartRegex = new(
        @"(?:[-_\s](?:part|cd|disc|disk)|[-_\s]?分集)[-_\s]*(?<part>0?[1-9]|[1-9]\d)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static bool IsLikelyWesternOrCreatorRelease(string rawStem) =>
        WesternDotDateReleaseRegex.IsMatch(rawStem)
        || WesternDotXxxReleaseRegex.IsMatch(rawStem)
        || WesternCreatorPlatformPrefixRegex.IsMatch(rawStem.TrimStart());

    public double MinimumAutoSyncConfidence => rules.MinimumAutoSyncConfidence;

    public bool AreEquivalent(string expected, string actual, string? providerExternalId = null)
    {
        string left = ComparisonCode(expected);
        string right = ComparisonCode(actual);
        if (left.Equals(right, StringComparison.OrdinalIgnoreCase)) return true;
        if (AreCanonicallyEquivalent(left, right)) return true;
        // Tier-2 fallback only after exact/canonical checks: official one-letter
        // release suffixes (IBW-647z ↔ IBW-647) are the same title, but numeric
        // extensions (647 ↔ 6470) must never pass this gate.
        if (MovieNumberFallback.AreOfficialSuffixEquivalent(left, right)) return true;

        // Some providers keep a numeric studio prefix in their external ID or omit
        // a FANZA/site numeric prefix from the canonical code. Require explicit
        // providerExternalId corroboration for either form.
        if (string.IsNullOrWhiteSpace(providerExternalId))
            return false;
        Match prefixed = Regex.Match(left, @"^\d{2,4}(?<canonical>[A-Z]{2,12}-\d{1,12})$",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!prefixed.Success) return false;
        string canonical = prefixed.Groups["canonical"].Value;
        if (!canonical.Equals(right, StringComparison.OrdinalIgnoreCase)
            && !AreCanonicallyEquivalent(canonical, right))
            return false;

        string ext = NormalizeExternalIdForComparison(providerExternalId);
        if (Comparable(expected).Equals(Comparable(ext), StringComparison.OrdinalIgnoreCase)
            || Comparable(canonical).Equals(Comparable(ext), StringComparison.OrdinalIgnoreCase))
            return true;
        string normalizedExt = ComparisonCode(ext);
        return AreCanonicallyEquivalent(left, normalizedExt)
            || AreCanonicallyEquivalent(canonical, normalizedExt);
    }

    private static string NormalizeExternalIdForComparison(string providerExternalId)
    {
        string text = providerExternalId.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https") {
            string? segment = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(segment)) text = Uri.UnescapeDataString(segment);
        }
        return Regex.Replace(text, @"^h[-_](?=(?:\d{2,4})?[A-Z]{2,12})", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    }

    private static bool AreCanonicallyEquivalent(string left, string right)
    {
        if (JavBusCode.CompareUncensoredDateCodes(left, right) is bool uncensoredMatch)
            return uncensoredMatch;
        if (Comparable(left).Equals(Comparable(right), StringComparison.OrdinalIgnoreCase)) return true;
        Match leftFc2 = Regex.Match(left, @"^FC2-PPV-(?<digits>\d{5,9})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (leftFc2.Success) {
            Match rightFc2 = Regex.Match(right, @"^(?:FC2-PPV-|FC2-|PPV-?)?(?<digits>\d{5,9})$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            if (!rightFc2.Success) return false;
            string fc2LeftDigits = leftFc2.Groups["digits"].Value.TrimStart('0');
            string fc2RightDigits = rightFc2.Groups["digits"].Value.TrimStart('0');
            return fc2LeftDigits.Length > 0 && fc2LeftDigits.Equals(fc2RightDigits, StringComparison.Ordinal);
        }
        Match l = Regex.Match(left, @"^(?<prefix>(?:\d{2,4})?[A-Z]{2,12})-?(?<series>[A-Z])?(?<digits>\d{2,12})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Match r = Regex.Match(right, @"^(?<prefix>(?:\d{2,4})?[A-Z]{2,12})-?(?<series>[A-Z])?(?<digits>\d{2,12})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!l.Success || !r.Success) return false;
        if (!l.Groups["prefix"].Value.Equals(r.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase)) return false;
        if (!l.Groups["series"].Value.Equals(r.Groups["series"].Value, StringComparison.OrdinalIgnoreCase)) return false;
        string ld = l.Groups["digits"].Value, rd = r.Groups["digits"].Value;
        if (ld.Equals(rd, StringComparison.Ordinal)) return true;
        return ld.Length >= 3 && rd.Length >= 3 && ld.TrimStart('0').Equals(rd.TrimStart('0'), StringComparison.Ordinal);
    }

    private string ComparisonCode(string value)
    {
        string normalized = JavBusCode.Normalize(value);
        foreach (CompiledTextRule rule in comparisonAliases)
            normalized = rule.Regex.Replace(normalized, rule.Replacement);
        return normalized;
    }

    private static string Comparable(string value) => Regex.Replace(value ?? "", @"[-_\s]", "").Trim();

    private static string ExtractFileNameCrossPlatform(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        int slash = Math.Max(value.LastIndexOf('/'), value.LastIndexOf('\\'));
        return slash >= 0 ? value[(slash + 1)..] : value;
    }

    private static string StripKnownMediaExtension(string name) => MediaFileExtensions.StripKnownExtension(name);

    private static string NormalizeCandidateValue(string ruleId, Match match, string rawNormalized)
    {
        if (ruleId.Equals("StandardCompact", StringComparison.OrdinalIgnoreCase)) {
            string prefix = match.Groups["prefix"].Value.ToUpperInvariant();
            string digits = MovieCodeNormalizer.NormalizeCompactDmmDigits(match.Groups["number"].Value);
            return $"{prefix}-{digits}";
        }
        if (ruleId.Equals("StandardSeparated", StringComparison.OrdinalIgnoreCase)) {
            string prefix = match.Groups["prefix"].Value.ToUpperInvariant();
            string digits = match.Groups["number"].Value;
            if (digits.Length == 5 && digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
            return $"{prefix}-{digits}";
        }
        return rawNormalized.ToUpperInvariant();
    }

    public MovieNumberExtractionResult Extract(string fileName)
    {
        string original = ExtractFileNameCrossPlatform(fileName ?? string.Empty);
        string rawStem = StripKnownMediaExtension(original);
        string westernCheckSource = rawStem;
        foreach (CompiledTextRule rule in noise) {
            if (rule.Id.Equals("DomainPrefix", StringComparison.OrdinalIgnoreCase)
                || rule.Id.Equals("ForumTagNoise", StringComparison.OrdinalIgnoreCase))
                westernCheckSource = rule.Regex.Replace(westernCheckSource, rule.Replacement);
        }
        bool isWesternOrCreator = IsLikelyWesternOrCreatorRelease(westernCheckSource);
        var warnings = new List<string>();

        string source = rawStem;
        foreach (CompiledTextRule rule in noise) source = rule.Regex.Replace(source, rule.Replacement);
        source = TrimUserLabelSeparator(source);

        CandidateMatch[] distinct = FindCandidates(source, isWesternOrCreator);
        if (distinct.Length == 0) {
            string bracketSource = BracketDelimiterRegex.Replace(rawStem, " | ");
            foreach (CompiledTextRule rule in noise) {
                if (!rule.Id.Equals("BracketNoise", StringComparison.OrdinalIgnoreCase))
                    bracketSource = rule.Regex.Replace(bracketSource, rule.Replacement);
            }
            bracketSource = TrimUserLabelSeparator(bracketSource);
            CandidateMatch[] fallbackDistinct = FindCandidates(bracketSource, isWesternOrCreator);
            if (fallbackDistinct.Length > 0) {
                distinct = fallbackDistinct;
                source = bracketSource;
            }
        }
        if (distinct.Length == 0)
            return new(original, null, null, null, 0, null, ["NoCandidate"]);

        CandidateMatch selected = distinct[0];
        double confidence = selected.Rule.Rule.Confidence;
        CandidateMatch[] competing = distinct.Where(value => value.Rule.Rule.Priority == selected.Rule.Rule.Priority).ToArray();
        if (competing.Length > 1) {
            confidence = Math.Min(confidence, 0.69);
            warnings.Add($"MultipleCandidates:{string.Join(',', competing.Select(value => value.Normalized))}");
        }

        string tail = source[(selected.Match.Index + selected.Match.Length)..];
        var matchedRules = new List<string> { selected.Rule.Rule.Id };
        int? partIndex = null;
        bool advanced;
        do {
            advanced = false;
            foreach (CompiledTextRule rule in suffixes.Concat(parts)) {
                Match match = rule.Regex.Match(tail);
                if (!match.Success || match.Index != 0 || match.Length == 0) continue;
                matchedRules.Add(rule.Id);
                if (match.Groups["part"].Success && int.TryParse(match.Groups["part"].Value, out int parsed)) partIndex ??= parsed;
                tail = tail[match.Length..];
                advanced = true;
                break;
            }
        } while (advanced);

        if (partIndex is null) {
            Match legacyTail = LegacyTailExplicitPartRegex.Match(rawStem.TrimEnd());
            if (legacyTail.Success
                && int.TryParse(legacyTail.Groups["part"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int legacyParsed)
                && legacyParsed is >= 1 and <= 99) {
                partIndex = legacyParsed;
                matchedRules.Add("LegacyTailPart");
            }
        }

        if (confidence < rules.MinimumAutoSyncConfidence) warnings.Add("BelowAutoSyncThreshold");
        return new(original, selected.Match.Value.ToUpperInvariant(), selected.Normalized,
            string.Join(" + ", matchedRules), Math.Round(confidence, 2), partIndex, warnings);
    }

    private static string TrimUserLabelSeparator(string source)
    {
        // LMM-managed filenames use '+' to separate the number from user labels.
        // A label may itself look like another number; it must not become a competing candidate.
        int labelSeparator = source.IndexOf('+');
        return labelSeparator >= 0 ? source[..labelSeparator].Trim() : source;
    }

    private CandidateMatch[] FindCandidates(string source, bool isWesternOrCreator)
    {
        var matches = new List<CandidateMatch>();
        foreach (CompiledCandidateRule rule in candidates)
            foreach (Match match in rule.Regex.Matches(source)) {
                if (isWesternOrCreator && rule.Rule.Priority < 91) continue;
                string normalized = NormalizeCandidateValue(rule.Rule.Id, match, match.Result(rule.Rule.Replacement));
                string prefix = match.Groups["prefix"].Success ? match.Groups["prefix"].Value : string.Empty;
                if (!string.IsNullOrEmpty(prefix) && BlockedPrefixes.Contains(prefix)) continue;
                if (rule.Rule.Id.Equals("StandardSeparated", StringComparison.OrdinalIgnoreCase)) {
                    string digits = match.Groups["number"].Value;
                    string afterMatch = source[(match.Index + match.Length)..];
                    bool isYear = digits.Length == 4
                        && (digits.StartsWith("19", StringComparison.Ordinal) || digits.StartsWith("20", StringComparison.Ordinal));
                    bool isTwoDigitOrYear = digits.Length == 2 || isYear;
                    if (isTwoDigitOrYear && (DotDateContinuationRegex.IsMatch(afterMatch) || HyphenDateContinuationRegex.IsMatch(afterMatch)))
                        continue;
                    if (isYear && HyphenYearMonthContinuationRegex.IsMatch(afterMatch))
                        continue;
                    if (digits.Length == 2) {
                        string separator = match.Value[prefix.Length..(match.Value.Length - digits.Length)];
                        if (separator.Length > 0 && separator.All(char.IsWhiteSpace))
                            continue;
                    }
                    if (match.Value.Contains('.', StringComparison.Ordinal)
                        && isYear
                        && DotWordContinuationRegex.IsMatch(afterMatch))
                        continue;
                    if ((match.Value.Contains('-', StringComparison.Ordinal)
                            || match.Value.Contains('_', StringComparison.Ordinal)
                            || match.Value.Contains(' ', StringComparison.Ordinal))
                        && isYear
                        && HyphenWordContinuationRegex.IsMatch(afterMatch)
                        && !StartsWithKnownSuffixOrPart(afterMatch))
                        continue;
                }
                matches.Add(new(rule, match, normalized));
            }

        return matches
            .GroupBy(value => value.Normalized, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(value => value.Rule.Rule.Priority).First())
            .OrderByDescending(value => value.Rule.Rule.Priority).ThenBy(value => value.Match.Index).ToArray();
    }

    private bool StartsWithKnownSuffixOrPart(string tail)
    {
        foreach (CompiledTextRule rule in suffixes.Concat(parts)) {
            Match match = rule.Regex.Match(tail);
            if (match.Success && match.Index == 0 && match.Length > 0)
                return true;
        }
        return false;
    }

    private static Regex Compile(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static string TrimAnchors(string pattern) => pattern.StartsWith("(?i)^", StringComparison.Ordinal)
        ? "(?i:" + pattern[5..] + ")"
        : pattern.StartsWith('^') ? pattern[1..] : pattern;

    private static void Validate(MovieNumberRuleSet value)
    {
        if (value.MinimumAutoSyncConfidence is < 0 or > 1) throw new InvalidOperationException("番号识别自动同步阈值无效。");
        if (value.CandidateRules.Count == 0) throw new InvalidOperationException("番号识别规则库没有候选规则。");
        IEnumerable<string> ids = value.NoiseRules.Select(x => x.Id).Concat(value.CandidateRules.Select(x => x.Id))
            .Concat(value.SuffixRules.Select(x => x.Id)).Concat(value.PartRules.Select(x => x.Id))
            .Concat((value.ComparisonAliasRules ?? []).Select(x => x.Id));
        string? duplicate = ids.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault(x => x.Count() > 1)?.Key;
        if (duplicate is not null) throw new InvalidOperationException($"番号识别规则 ID 重复：{duplicate}");
    }

    private sealed record CompiledCandidateRule(MovieNumberCandidateRule Rule, Regex Regex);
    private sealed record CompiledTextRule(string Id, Regex Regex, string Replacement);
    private sealed record CandidateMatch(CompiledCandidateRule Rule, Match Match, string Normalized);
}

public static partial class MovieNumberFallback
{
    public static string? StripNumericStudioPrefix(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        string clean = code.Trim().ToUpperInvariant();
        Match match = NumericStudioPrefixPattern().Match(clean);
        return match.Success ? match.Groups["canonical"].Value : null;
    }

    public static string? TrimSingleLeadingZeroFiveDigit(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        string clean = code.Trim().ToUpperInvariant();
        Match match = FiveDigitZeroPaddedPattern().Match(clean);
        if (!match.Success) return null;
        string trimmed = MovieCodeNormalizer.NormalizeCompactDmmDigits(match.Groups["digits"].Value);
        if (trimmed.Equals(match.Groups["digits"].Value, StringComparison.Ordinal)) return null;
        return $"{match.Groups["prefix"].Value}-{trimmed}";
    }

    public static IReadOnlyList<string> QueryCandidates(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return [];
        string primary = code.Trim();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(3);
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                result.Add(value);
        }

        Add(primary);
        string? stripped = StripNumericStudioPrefix(primary);
        if (!string.IsNullOrWhiteSpace(stripped)) {
            Add(stripped);
            Add(TrimSingleLeadingZeroFiveDigit(stripped));
        } else {
            Add(TrimSingleLeadingZeroFiveDigit(primary));
        }
        return result;
    }

    private static void AddCandidate(List<string> result, HashSet<string> seen, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && seen.Add(value)) result.Add(value);
    }

    /// <summary>Official release suffixes such as IBW-647z are one-letter
    /// variants of the same base number. This is only a fallback after exact
    /// matching; numeric extensions (647 → 6470) never compare equal.</summary>
    public static bool AreOfficialSuffixEquivalent(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        string a = left.Trim().ToUpperInvariant();
        string b = right.Trim().ToUpperInvariant();
        Match am = Regex.Match(a, @"^(?<base>[A-Z]{2,12}-\d{2,12})(?<suffix>[ZR])?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Match bm = Regex.Match(b, @"^(?<base>[A-Z]{2,12}-\d{2,12})(?<suffix>[ZR])?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!am.Success || !bm.Success
            || !am.Groups["base"].Value.Equals(bm.Groups["base"].Value, StringComparison.OrdinalIgnoreCase)) return false;
        string asuf = am.Groups["suffix"].Value;
        string bsuf = bm.Groups["suffix"].Value;
        return asuf.Length == 0 || bsuf.Length == 0;
    }

    /// <summary>Bidirectional official suffix candidates for Amane fallback
    /// searches. Kept separate from QueryCandidates so unrelated providers keep
    /// their existing query shape.</summary>
    public static IReadOnlyList<string> QueryCandidatesWithOfficialSuffix(string? code)
    {
        var result = new List<string>(QueryCandidates(code));
        var seen = new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
        AddSuffixFallback(code, result, seen);
        return result;
    }

    // Known studio prefixes whose official catalog codes frequently carry a
    // trailing "Z" suffix (e.g., I.B.Works: IBW-647 -> IBW-647Z). Avoid
    // blindly appending "Z" to arbitrary codes on miss.
    private static readonly HashSet<string> OfficialZSuffixPrefixes = new(StringComparer.OrdinalIgnoreCase) {
        "IBW",
    };

    private static void AddSuffixFallback(string? code, List<string> result, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        string value = code.Trim().ToUpperInvariant();
        Match suffixed = Regex.Match(value, @"^(?<base>[A-Z]{2,12}-\d{2,12})[ZR]$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (suffixed.Success) {
            AddCandidate(result, seen, suffixed.Groups["base"].Value);
            return;
        }
        Match plain = Regex.Match(value, @"^(?<prefix>[A-Z]{2,12})-\d{2,12}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (plain.Success && OfficialZSuffixPrefixes.Contains(plain.Groups["prefix"].Value))
            AddCandidate(result, seen, value + "Z");
    }

    [GeneratedRegex(@"^\d{2,4}(?<canonical>[A-Z]{2,12}-\d{2,12})$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericStudioPrefixPattern();

    [GeneratedRegex(@"^(?<prefix>(?:\d{2,4})?[A-Z]{2,12})-(?<digits>0\d{4})$", RegexOptions.CultureInvariant)]
    private static partial Regex FiveDigitZeroPaddedPattern();
}

public sealed record MovieNumberRuleSet(
    double MinimumAutoSyncConfidence,
    IReadOnlyList<MovieNumberTextRule> NoiseRules,
    IReadOnlyList<MovieNumberCandidateRule> CandidateRules,
    IReadOnlyList<MovieNumberTextRule> SuffixRules,
    IReadOnlyList<MovieNumberTextRule> PartRules,
    IReadOnlyList<MovieNumberTextRule>? ComparisonAliasRules = null);
public sealed record MovieNumberTextRule(string Id, string Pattern, string Replacement = "");
public sealed record MovieNumberCandidateRule(string Id, int Priority, string Pattern, string Replacement, double Confidence);

public sealed record MovieNumberUpdateCommand(string? Number = null);
public sealed record MovieNumberUpdateResult(bool Changed, string Message, MovieNumberExtractionResult Recognition);
public sealed record BatchNumberRepairPreviewCommand(long? LibraryId = null, bool IncludeScraped = false);
public sealed record BatchNumberRepairCandidate(
    long MovieId,
    string FileName,
    string CurrentCode,
    string ProposedCode,
    string? MatchedRule,
    double Confidence,
    bool IsScraped,
    string Status,
    IReadOnlyList<long> ConflictMovieIds,
    string? FilePath = null);
public sealed record BatchNumberRepairPreviewResult(
    int CheckedMovies,
    int SafeUpdateCount,
    int ConflictCount,
    int AlreadyScrapedCount,
    int UnrecognizedCount,
    string ConfirmationToken,
    IReadOnlyList<BatchNumberRepairCandidate> Candidates);
public sealed record BatchNumberRepairExecuteCommand(
    string ConfirmationToken,
    IReadOnlyList<long>? MovieIds = null,
    bool ApplySuffixTags = true);
public sealed record BatchNumberRepairExecuteResult(
    int UpdatedMovies,
    int SkippedMovies,
    int SuffixTagsAdded,
    string Message);

public sealed class MovieNumberManagementService(string databasePath, IMovieNumberExtractor extractor)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, IReadOnlyList<BatchNumberRepairCandidate> Candidates)> previewTokens = new();

    public async Task<MovieNumberUpdateResult> ReidentifyAsync(long movieId, string? manualNumber = null)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync();
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadWrite);
        await using var read = connection.CreateCommand();
        read.CommandText = """
            SELECT COALESCE(m.Code,''),COALESCE(f.FileName,''),COALESCE(l.LibraryType,'Standard'),COALESCE(f.FilePath,'')
              FROM Movies m
              LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video'
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
             WHERE m.Id=$id LIMIT 1
            """;
        read.Parameters.AddWithValueSafe("$id", movieId);
        await using var reader = await read.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new KeyNotFoundException("影片不存在。");
        string current = reader.GetString(0);
        string fileName = reader.GetString(1);
        string libraryType = reader.GetString(2);
        string filePath = reader.GetString(3);
        if (!libraryType.Equals("Standard", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("普通媒体库不执行番号识别。");
        await reader.DisposeAsync();

        MovieNumberExtractionResult recognition = extractor.Extract(string.IsNullOrWhiteSpace(manualNumber) ? fileName : manualNumber.Trim());
        if (string.IsNullOrWhiteSpace(recognition.NormalizedNumber)) throw new ArgumentException("未识别到可用番号。");
        if (string.IsNullOrWhiteSpace(manualNumber) && recognition.Confidence < extractor.MinimumAutoSyncConfidence)
            throw new InvalidOperationException($"识别置信度 {recognition.Confidence:0.00} 低于自动应用阈值 {extractor.MinimumAutoSyncConfidence:0.00}。");

        bool changed = !current.Equals(recognition.NormalizedNumber, StringComparison.Ordinal);
        bool isManual = !string.IsNullOrWhiteSpace(manualNumber);
        if (changed || isManual) {
            string at = DateTimeOffset.UtcNow.ToString("O");
            await using var tx = await connection.BeginTransactionAsync();
            if (changed) {
                await using (var update = connection.CreateCommand()) {
                    update.Transaction = (SqliteTransaction)tx;
                    update.CommandText = """
                        UPDATE Movies
                           SET Code=$code,
                               Title=CASE WHEN trim(COALESCE(Title,''))='' OR Title=$oldCode THEN $code ELSE Title END,
                               SortTitle=CASE WHEN trim(COALESCE(SortTitle,''))='' OR SortTitle=$oldCode THEN $code ELSE SortTitle END,
                               UpdatedAt=$at
                         WHERE Id=$id
                        """;
                    update.Parameters.AddWithValueSafe("$code", recognition.NormalizedNumber);
                    update.Parameters.AddWithValueSafe("$oldCode", current);
                    update.Parameters.AddWithValueSafe("$at", at);
                    update.Parameters.AddWithValueSafe("$id", movieId);
                    await update.ExecuteNonQueryAsync();
                }
                await ResetAutoSyncFailureAsync(connection, tx, movieId);
                await FilenameSuffixTagService.ApplyForMovieAsync(connection, tx, movieId, string.IsNullOrWhiteSpace(filePath) ? fileName : filePath,
                    FilenameSuffixTagService.ExtractDedicatedFolderHint(filePath));
            }
            if (isManual)
                await RecordManualEditAsync(connection, tx, movieId, "Code", at);
            await tx.CommitAsync();
            if (changed)
                LibraryCacheVersion.BumpMetadata(databasePath);
        }
        return new(changed, changed ? "标准番号已更新；原始文件名和路径未修改。" : "番号无需更新。", recognition);
    }

    public async Task<BatchNumberRepairPreviewResult> PreviewBatchRepairAsync(BatchNumberRepairPreviewCommand command, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(cancellationToken);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadOnly, cancellationToken);

        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder", cancellationToken);
        bool hasAvailabilityColumn = await HasColumnAsync(connection, "Libraries", "AvailabilityStatus", cancellationToken);
        string activeStandardScope = ActiveStandardScopeSql(hasFolderColumn, hasAvailabilityColumn);

        var rows = new List<(long MovieId, string CurrentCode, long LibraryId, bool IsScraped, string FileName, string FilePath)>();
        var existingByCode = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);

        await using (var read = connection.CreateCommand()) {
            read.CommandText = $"""
                SELECT m.Id, COALESCE(m.Code,''), f.LibraryId, COALESCE(m.IsScraped,0), COALESCE(f.FileName,''), COALESCE(f.FilePath,'')
                  FROM Movies m
                  JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                  JOIN Libraries l ON l.Id=f.LibraryId AND {activeStandardScope}
                 ORDER BY m.Id
                """;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                long id = reader.GetInt64(0);
                string code = reader.GetString(1).Trim();
                long libraryId = reader.GetInt64(2);
                bool isScraped = reader.GetInt64(3) != 0;
                string fn = reader.GetString(4);
                string fp = reader.GetString(5);
                if (!string.IsNullOrWhiteSpace(code)) {
                    if (!existingByCode.TryGetValue(code, out var list)) existingByCode[code] = list = [];
                    list.Add(id);
                }
                if (!command.LibraryId.HasValue || libraryId == command.LibraryId.Value)
                    rows.Add((id, code, libraryId, isScraped, fn, fp));
            }
        }

        HashSet<long> manuallyEditedCodeIds = await ReadManualCodeEditIdsAsync(connection, null, cancellationToken);
        var candidates = new List<BatchNumberRepairCandidate>();
        int safeCount = 0, conflictCount = 0, scrapedCount = 0, unrecognizedCount = 0;

        foreach (var row in rows) {
            cancellationToken.ThrowIfCancellationRequested();
            if (manuallyEditedCodeIds.Contains(row.MovieId)) continue;
            MovieNumberExtractionResult extracted = extractor.Extract(row.FileName);
            string? proposed = extracted.NormalizedNumber;
            if (string.IsNullOrWhiteSpace(proposed) || extracted.Confidence < extractor.MinimumAutoSyncConfidence) {
                if (string.IsNullOrWhiteSpace(row.CurrentCode)) unrecognizedCount++;
                continue;
            }
            if (row.CurrentCode.Equals(proposed, StringComparison.OrdinalIgnoreCase)) continue;
            if (row.IsScraped && !command.IncludeScraped) {
                scrapedCount++;
                continue;
            }

            long[] conflicts = existingByCode.TryGetValue(proposed, out var ids)
                ? ids.Where(otherId => otherId != row.MovieId).ToArray()
                : [];
            string status;
            if (conflicts.Length > 0) {
                status = "ConflictDuplicate";
                conflictCount++;
            } else if (row.IsScraped) {
                status = "AlreadyScraped";
                scrapedCount++;
            } else {
                status = "SafeUpdate";
                safeCount++;
            }
            candidates.Add(new(row.MovieId, row.FileName, row.CurrentCode, proposed, extracted.MatchedRule,
                extracted.Confidence, row.IsScraped, status, conflicts, row.FilePath));
        }

        PruneExpiredTokens();
        string token = Guid.NewGuid().ToString("N");
        previewTokens[token] = (DateTimeOffset.UtcNow.AddMinutes(30), candidates);
        return new(rows.Count, safeCount, conflictCount, scrapedCount, unrecognizedCount, token, candidates);
    }

    public async Task<BatchNumberRepairExecuteResult> ExecuteBatchRepairAsync(BatchNumberRepairExecuteCommand command, CancellationToken cancellationToken = default)
    {
        PruneExpiredTokens();
        if (string.IsNullOrWhiteSpace(command.ConfirmationToken)
            || !previewTokens.TryRemove(command.ConfirmationToken, out var entry)
            || entry.ExpiresAt < DateTimeOffset.UtcNow)
            throw new InvalidOperationException("批量番号修复预览令牌无效或已过期，请重新预览。");

        HashSet<long>? selectedIds = command.MovieIds is { Count: > 0 } ? command.MovieIds.ToHashSet() : null;
        BatchNumberRepairCandidate[] toApply = entry.Candidates
            .Where(c => c.Status is "SafeUpdate" or "AlreadyScraped")
            .Where(c => selectedIds is null ? c.Status == "SafeUpdate" : selectedIds.Contains(c.MovieId))
            .ToArray();
        int skipped = entry.Candidates.Count - toApply.Length;
        if (toApply.Length == 0)
            return new(0, skipped, 0, "没有可安全更新的番号变更项。");

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(cancellationToken);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadWrite, cancellationToken);

        string at = DateTimeOffset.UtcNow.ToString("O");
        int updated = 0;
        int suffixTagsAdded = 0;
        var appliedSummary = new List<object>();

        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        bool hasFolderColumn = await HasColumnAsync(connection, "Libraries", "IsFolder", cancellationToken, tx);
        bool hasAvailabilityColumn = await HasColumnAsync(connection, "Libraries", "AvailabilityStatus", cancellationToken, tx);
        string activeStandardScope = ActiveStandardScopeSql(hasFolderColumn, hasAvailabilityColumn);
        HashSet<long> manuallyEditedCodeIds = await ReadManualCodeEditIdsAsync(connection, tx, cancellationToken);
        foreach (BatchNumberRepairCandidate item in toApply) {
            cancellationToken.ThrowIfCancellationRequested();
            if (manuallyEditedCodeIds.Contains(item.MovieId)) {
                skipped++;
                continue;
            }
            // Double-check duplicate collision right before writing using the same scope as preview.
            long collision = 0;
            await using (var check = connection.CreateCommand()) {
                check.Transaction = (SqliteTransaction)tx;
                check.CommandText = $"""
                    SELECT COALESCE(MAX(m.Id),0)
                      FROM Movies m
                      JOIN MediaFiles f ON f.MovieId=m.Id AND f.IsPrimary=1 AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
                      JOIN Libraries l ON l.Id=f.LibraryId AND {activeStandardScope}
                     WHERE lower(m.Code)=lower($code) AND m.Id<>$id
                    """;
                check.Parameters.AddWithValueSafe("$code", item.ProposedCode);
                check.Parameters.AddWithValueSafe("$id", item.MovieId);
                collision = Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken) ?? 0L);
            }
            if (collision > 0) {
                skipped++;
                continue;
            }
            await using (var update = connection.CreateCommand()) {
                update.Transaction = (SqliteTransaction)tx;
                update.CommandText = """
                    UPDATE Movies
                       SET Code=$code,
                           Title=CASE WHEN trim(COALESCE(Title,''))='' OR Title=$oldCode THEN $code ELSE Title END,
                           SortTitle=CASE WHEN trim(COALESCE(SortTitle,''))='' OR SortTitle=$oldCode THEN $code ELSE SortTitle END,
                           UpdatedAt=$at
                     WHERE Id=$id
                    """;
                update.Parameters.AddWithValueSafe("$code", item.ProposedCode);
                update.Parameters.AddWithValueSafe("$oldCode", item.CurrentCode);
                update.Parameters.AddWithValueSafe("$at", at);
                update.Parameters.AddWithValueSafe("$id", item.MovieId);
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 1) {
                    updated++;
                    appliedSummary.Add(new { item.MovieId, Before = item.CurrentCode, After = item.ProposedCode });
                    await ResetAutoSyncFailureAsync(connection, tx, item.MovieId);
                    if (command.ApplySuffixTags) {
                        string suffixSource = string.IsNullOrWhiteSpace(item.FilePath) ? item.FileName : item.FilePath;
                        suffixTagsAdded += await FilenameSuffixTagService.ApplyForMovieAsync(
                            connection,
                            tx,
                            item.MovieId,
                            suffixSource,
                            FilenameSuffixTagService.ExtractDedicatedFolderHint(item.FilePath),
                            cancellationToken);
                    }
                }
            }
        }
        if (updated > 0 && await TableExistsAsync(connection, tx, "OperationAudit", cancellationToken)) {
            await using var audit = connection.CreateCommand();
            audit.Transaction = (SqliteTransaction)tx;
            audit.CommandText = "INSERT INTO OperationAudit(OperationType,EntityType,EntityId,BeforeJson,AfterJson,CreatedAt) VALUES('BatchNumberRepair','Movies',0,$before,$after,$at)";
            audit.Parameters.AddWithValueSafe("$before", JsonSerializer.Serialize(new { Count = updated }));
            audit.Parameters.AddWithValueSafe("$after", JsonSerializer.Serialize(appliedSummary.Take(200)));
            audit.Parameters.AddWithValueSafe("$at", at);
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        if (updated > 0 || suffixTagsAdded > 0) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }
        return new(updated, skipped, suffixTagsAdded,
            $"已批量修正 {updated} 部影片的标准番号（跳过 {skipped} 项），并补打 {suffixTagsAdded} 个自定义标签。");
    }

    private void PruneExpiredTokens()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (var pair in previewTokens)
            if (pair.Value.ExpiresAt < now) previewTokens.TryRemove(pair.Key, out _);
    }

    private static async Task ResetAutoSyncFailureAsync(SqliteConnection connection, System.Data.Common.DbTransaction tx, long movieId)
    {
        if (!await TableExistsAsync(connection, tx, "MetadataAutoSyncFailureStats", CancellationToken.None)) return;
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "DELETE FROM MetadataAutoSyncFailureStats WHERE MovieId=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task RecordManualEditAsync(SqliteConnection connection, System.Data.Common.DbTransaction tx, long movieId, string fieldName, string at)
    {
        if (!await TableExistsAsync(connection, tx, "MovieManualEdits", CancellationToken.None)) return;
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT OR REPLACE INTO MovieManualEdits(MovieId,FieldName,UpdatedAt) VALUES($id,$field,$at)";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        cmd.Parameters.AddWithValueSafe("$field", fieldName);
        cmd.Parameters.AddWithValueSafe("$at", at);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<HashSet<long>> ReadManualCodeEditIdsAsync(SqliteConnection connection, System.Data.Common.DbTransaction? tx, CancellationToken token)
    {
        var ids = new HashSet<long>();
        if (!await TableExistsAsync(connection, tx, "MovieManualEdits", token)) return ids;
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = "SELECT MovieId FROM MovieManualEdits WHERE FieldName='Code'";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static string ActiveStandardScopeSql(bool hasFolderColumn, bool hasAvailabilityColumn) =>
        $"l.LibraryType='Standard'{(hasFolderColumn ? " AND COALESCE(l.IsFolder,0)=0" : string.Empty)}{(hasAvailabilityColumn ? " AND COALESCE(l.AvailabilityStatus,'Online')<>'Offline'" : string.Empty)} AND l.IsEnabled=1";

    private static Task<bool> TableExistsAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string table, CancellationToken token) =>
        SqlitePriority.TableExistsAsync(c, table, token, tx as SqliteTransaction);

    private static Task<bool> HasColumnAsync(SqliteConnection c, string table, string column, CancellationToken token, System.Data.Common.DbTransaction? tx = null) =>
        SqlitePriority.ColumnExistsAsync(c, table, column, token, tx as SqliteTransaction);
}
