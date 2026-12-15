using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed record CustomActorMatchInfo(long Id, string Name, IReadOnlyList<string> Aliases, bool IsUserSource);

public sealed record UncodedCleanResult(
    string CleanStem,
    string CleanTitleForDb,
    string Reason,
    bool IsGibberish,
    bool NeedsManualAttention,
    long? DetectedActorId,
    string? DetectedActorName,
    string? NumberingPrefix,
    string? FolderCreator);

public sealed class UncodedCleanContext
{
    public RenameSettingsDto Settings { get; init; } = RenameSettingsDto.Default;
    public IReadOnlyList<CustomActorMatchInfo> CustomActors { get; init; } = [];
    public IReadOnlyList<CustomActorMatchInfo> LinkedActors { get; init; } = [];
    public string? LibraryType { get; init; }
    public string? LibraryRoot { get; init; }
    public string? SourcePath { get; init; }
    public IReadOnlyCollection<string>? ExistingStemsInTargetDir { get; init; }
    public Dictionary<string, int> BatchNumberCounters { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public static partial class UncodedTitleCleaner
{
    private static readonly HashSet<string> GenericFolders = new([
        "v", "p", "sp", "screen", "idm", "图片", "视频", "合集", "合集2", "合集3",
        "文件夹类型", "国产及短片", "短视频", "非常规影片", "source", "downloads",
        "download", "temp", "tmp", "misc", "other", "其他", "未分类", "成人",
        "av", "movie", "movies", "video", "videos", "1080p", "4k", "fhd",
        "日常视频", "国产", "国产网红", "欧美", "日韩", "日本", "韩国", "无码", "有码",
        "探花", "网红", "主播", "福利姬", "自拍", "偷拍", "短片", "收藏", "待整理",
        "新片", "精品", "私拍", "露出", "cos", "asmr", "默认", "未命名", "新建文件夹"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ExactNonCreatorWords = new([
        "水印", "无水印", "泄密", "流出", "黑料", "吃瓜", "原创", "首发", "重磅", "独家",
        "高清", "原版", "原档", "完整", "完整版", "未删减", "中字", "中文字幕", "字幕",
        "国语", "粤语", "无码", "有码", "国产", "欧美", "日韩", "台湾", "韩国", "日本",
        "探花", "自拍", "偷拍", "私拍", "精选", "推荐", "精品", "热瓜", "福利", "会员",
        "定制", "付费", "剧情", "实拍", "日常", "日常视频", "合集", "全集", "极品", "网红",
        "主播", "女神", "名器", "少妇", "熟女", "人妻", "母狗", "萝莉", "学生", "校花",
        "御姐", "巨乳", "大奶", "黑丝", "白丝", "丝袜", "反差", "纯欲", "清纯", "后入",
        "翘臀", "双飞", "群p", "换妻", "绿帽", "乱伦", "调教", "露出", "颜射", "口交",
        "足交", "内射", "中出", "潮吹", "白虎", "无毛",
        "加速", "慢插", "评选", "精品国产", "超清", "未流出"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] NonCreatorContainsHints = [
        "极品", "名器", "水印", "泄密", "流出", "后入", "翘臀", "细腰",
        "内射", "潮吹", "口交", "中出", "爆操", "颜射", "调教", "偷拍",
        "自拍", "换脸", "高颜值", "完整", "高清", "首发", "重磅", "门事件",
        "求档", "福利", "黑料", "吃瓜", "未删减", "中文字幕", "粉丝", "献祭",
        "无水印", "原版", "定制", "大尺度", "私拍", "嫩鲍", "美穴", "蝴蝶逼",
        "肉丝", "黑丝", "白丝", "4P", "3P", "2P", "纪录片", "武术", "建筑"
    ];

    private static readonly string[] WeakBracketOnlyHints = [
        "白虎", "萝莉", "人妻", "少妇", "网红", "主播", "女神"
    ];

    private static readonly string[] DialoguePhrases = [
        "别说", "求求", "不要", "好爽", "快点", "不行", "受不了", "饶了我"
    ];

    private static readonly char[] SentencePunctuationChars = [
        '！', '!', '？', '?', '。', '，', ',', '；', ';', '：', ':', '…', '~', '～'
    ];

    private static readonly HashSet<string> TrailingEnglishStopWords = new([
        "in", "on", "of", "to", "at", "with", "for", "and", "or", "the", "a", "an",
        "has", "have", "had", "is", "are", "was", "were", "be", "from", "by", "as",
        "his", "her", "my", "your", "our", "their", "until", "till", "after", "before",
        "while", "when", "into", "get", "gets"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly (char Open, char Close)[] BracketPairs = [
        ('【', '】'), ('「', '」'), ('『', '』'), ('〖', '〗'), ('《', '》'), ('(', ')'), ('[', ']')
    ];

    internal static bool IsGenericOrCodeFolder(string? rawName)
    {
        string name = rawName?.Trim() ?? string.Empty;
        if (name.Length < 2) return true;
        if (GenericFolders.Contains(name)) return true;
        if (GenericShortCodeFolderRegex().IsMatch(name)) return true;
        if (YearFolderRegex().IsMatch(name)) return true;
        if (AlphaNumericCodeFolderRegex().IsMatch(name)) return true;
        return false;
    }

    private static bool IsRejectedCreatorCandidate(string candidate, bool isWeakBracket = false)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return true;
        if (ExactNonCreatorWords.Contains(candidate)) return true;
        if (candidate.IndexOfAny(SentencePunctuationChars) >= 0) return true;
        if (DialoguePhrases.Any(p => candidate.Contains(p, StringComparison.OrdinalIgnoreCase))) return true;
        if (NonCreatorContainsHints.Any(hint => candidate.Contains(hint, StringComparison.OrdinalIgnoreCase))) return true;
        if (isWeakBracket && WeakBracketOnlyHints.Any(hint => candidate.Contains(hint, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    public static string? ExtractFolderCreator(string? filePath, string? libraryRoot, string? libraryType = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        string? directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(directory)) return null;

        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(libraryRoot)) {
            string normRoot = Path.GetFullPath(libraryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normDir.Equals(normRoot, StringComparison.OrdinalIgnoreCase))
                return null;
            if (normDir.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || normDir.StartsWith(normRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
                string relative = normDir[(normRoot.Length + 1)..];
                candidates.AddRange(relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
            }
        }

        if (candidates.Count == 0) {
            string immediate = Path.GetFileName(directory);
            string? parentDir = Path.GetDirectoryName(directory);
            string? grand = string.IsNullOrWhiteSpace(parentDir) ? null : Path.GetFileName(parentDir);
            if (!string.IsNullOrWhiteSpace(immediate) && GenericFolders.Contains(immediate) && !string.IsNullOrWhiteSpace(grand))
                candidates.Add(grand);
            else if (!string.IsNullOrWhiteSpace(immediate))
                candidates.Add(immediate);
        }

        for (int i = candidates.Count - 1; i >= 0; i--) {
            string trimmed = candidates[i].Trim();
            if (IsGenericOrCodeFolder(trimmed)) continue;
            string cleaned = CleanFolderCreatorName(trimmed);
            if (cleaned.Length < 2 || IsGenericOrCodeFolder(cleaned)) continue;
            if (IsRejectedCreatorCandidate(cleaned)) continue;
            int cjkCount = CjkCharRegex().Count(cleaned);
            if (cjkCount > 8 || DisplayWidth(cleaned) > 24) continue;
            return cleaned;
        }
        return null;
    }

    internal static string CleanFolderCreatorName(string rawFolder)
    {
        string name = rawFolder.Trim();
        if (name.Length == 0) return string.Empty;

        name = FolderPornhubSuffixRegex().Replace(name, string.Empty);
        name = FolderQualitySuffixRegex().Replace(name, string.Empty);
        name = FolderBracketPrefixRegex().Replace(name, string.Empty);
        name = FolderPornhubPrefixRegex().Replace(name, string.Empty);
        name = DomainPrefixRegex().Replace(name, string.Empty);
        name = FolderTrailingCollectionRegex().Replace(name, string.Empty);
        name = TrailingDuplicateNumberRegex().Replace(name, string.Empty);
        name = name.Trim(' ', '-', '_', '·');

        for (int pass = 0; pass < 2; pass++) {
            string candidate = FolderSeparatedNoisePrefixRegex().Replace(name, string.Empty).Trim(' ', '-', '_', '·');
            if (candidate.Length >= 2) name = candidate;

            candidate = FolderAttachedNoisePrefixRegex().Replace(name, string.Empty).Trim(' ', '-', '_', '·');
            if (candidate.Length >= 2) name = candidate;

            candidate = FolderNoisyTrailingSuffixRegex().Replace(name, string.Empty).Trim(' ', '-', '_', '·');
            if (candidate.Length >= 2) name = candidate;

            candidate = FolderTrailingCjkDigitsRegex().Replace(name, string.Empty).Trim(' ', '-', '_', '·');
            if (candidate.Length >= 2) name = candidate;

            candidate = FolderTrailingAsciiDigitsRegex().Replace(name, string.Empty).Trim(' ', '-', '_', '·');
            if (candidate.Length >= 2) name = candidate;
        }

        return name.Trim(' ', '-', '_', '·');
    }

    internal static bool TryExtractExistingAutoNumber(
        string? rawStem,
        string? configuredPrefix,
        string? resolvedPrefix,
        out string existingCode,
        string? linkedActorPrefix = null,
        int minDigits = 4)
    {
        existingCode = string.Empty;
        string s = (rawStem ?? string.Empty).Trim();
        if (s.Length == 0) return false;

        int safeDigits = Math.Clamp(minDigits, 2, 8);
        foreach (string? rawPrefix in new[] { linkedActorPrefix, resolvedPrefix, configuredPrefix, "短视频" }) {
            string p = SanitizeFileNameChars(rawPrefix ?? string.Empty).Trim();
            if (p.Length == 0) continue;
            string boundary = string.Equals(p, linkedActorPrefix?.Trim(), StringComparison.Ordinal)
                ? "(?:$|\\+)"
                : @"(?:$|[\+\-_（(\s])";
            Match m = Regex.Match(
                s,
                $@"^({Regex.Escape(p)}\d{{{safeDigits},}}){boundary}",
                RegexOptions.IgnoreCase);
            if (m.Success) {
                existingCode = m.Groups[1].Value;
                return true;
            }
        }
        return false;
    }

    public static bool TryDetectGibberish(string stem, out string reason)
    {
        string s = stem.Trim();
        if (s.Length == 0) {
            reason = "空名";
            return true;
        }
        if (UuidRegex().IsMatch(s)) {
            reason = "UUID乱码";
            return true;
        }
        if (HexHashRegex().IsMatch(s)) {
            reason = "哈希串乱码";
            return true;
        }
        if (ExportTimestampRegex().IsMatch(s)) {
            reason = "导出时间戳";
            return true;
        }
        if (PlaceholderNameRegex().IsMatch(s)) {
            reason = "无意义占位名";
            return true;
        }
        if (DomainOnlyPlaceholderRegex().IsMatch(s)) {
            reason = "无意义站点占位名";
            return true;
        }
        if (PureNumericRegex().IsMatch(s)) {
            reason = "纯数字序号";
            return true;
        }
        if (!CodedStemGuardRegex().IsMatch(s)) {
            Match tokenMatch = RandomTokenRegex().Match(s);
            if (tokenMatch.Success && IsHighEntropyRandomToken(tokenMatch.Groups[1].Value, minLength: 12)) {
                reason = "随机字符串乱码";
                return true;
            }
            Match shortIdMatch = ShortRandomIdRegex().Match(s);
            if (shortIdMatch.Success && IsCompactMixedRandomId(shortIdMatch.Groups[1].Value)) {
                reason = "随机字符串乱码";
                return true;
            }
        }
        reason = string.Empty;
        return false;
    }

    internal static bool IsHighEntropyRandomToken(string rawToken, int minLength)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return false;
        if (CodedStemGuardRegex().IsMatch(rawToken)) return false;
        if (rawToken.Contains('-') || rawToken.Contains('_')) {
            string[] segments = rawToken.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Any(seg => KnownMediaSuffixWordRegex().IsMatch(seg)))
                return false;
        }
        var alnumBuilder = new StringBuilder(rawToken.Length);
        foreach (char ch in rawToken) {
            if (ch is '-' or '_') continue;
            if (!char.IsAsciiLetterOrDigit(ch)) return false;
            alnumBuilder.Append(ch);
        }
        string alnum = alnumBuilder.ToString();
        if (alnum.Length < minLength) return false;

        int digits = 0;
        int uppers = 0;
        int lowers = 0;
        int caseTransitions = 0;
        bool hasUpperRun = false;
        char? prevLetter = null;

        foreach (char ch in alnum) {
            if (char.IsAsciiDigit(ch)) {
                digits++;
                prevLetter = null;
                continue;
            }
            bool isUpper = char.IsAsciiLetterUpper(ch);
            if (isUpper) uppers++;
            else lowers++;

            if (prevLetter is char p) {
                bool prevUpper = char.IsAsciiLetterUpper(p);
                if (prevUpper != isUpper)
                    caseTransitions++;
                if (prevUpper && isUpper)
                    hasUpperRun = true;
            }
            prevLetter = ch;
        }

        if (digits == 0) {
            if (uppers == 0 || lowers == 0) return false;
            if (IsReadableCamelCase(alnum)) return false;
            return uppers >= 2 && lowers >= 2 && (caseTransitions >= 4 || (caseTransitions >= 3 && hasUpperRun));
        }

        if (uppers > 0 && lowers > 0) return true;
        if (alnum.Length >= 16 && digits >= 4) return true;
        return false;
    }

    private static bool IsReadableCamelCase(string alnum)
    {
        if (!CleanCamelCaseRegex().IsMatch(alnum)) return false;
        var words = new List<string>();
        int start = 0;
        for (int i = 1; i < alnum.Length; i++) {
            if (char.IsAsciiLetterUpper(alnum[i])) {
                words.Add(alnum[start..i]);
                start = i;
            }
        }
        words.Add(alnum[start..]);

        static bool IsVowelOrY(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'A' or 'E' or 'I' or 'O' or 'U' or 'Y';
        static bool IsStrictVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'A' or 'E' or 'I' or 'O' or 'U';

        int noStrictVowelCount = 0;
        foreach (string w in words) {
            if (w.Length >= 3 && !w.Any(IsVowelOrY))
                return false;
            if (w.Length >= 3 && !w.Any(IsStrictVowel))
                noStrictVowelCount++;
            if (FourConsecutiveConsonantsRegex().IsMatch(w))
                return false;
        }
        if (words.Count >= 4 && noStrictVowelCount >= 2)
            return false;
        return true;
    }

    internal static bool IsCompactMixedRandomId(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length is < 8 or > 11) return false;
        int uppers = 0;
        int lowers = 0;
        int digits = 0;
        int classTransitions = 0;
        int prevClass = -1;
        foreach (char ch in token) {
            if (!char.IsAsciiLetterOrDigit(ch)) return false;
            int cls;
            if (char.IsAsciiDigit(ch)) {
                digits++;
                cls = 0;
            } else if (char.IsAsciiLetterUpper(ch)) {
                uppers++;
                cls = 2;
            } else {
                lowers++;
                cls = 1;
            }
            if (prevClass >= 0 && prevClass != cls)
                classTransitions++;
            prevClass = cls;
        }
        return uppers >= 1 && lowers >= 1 && digits >= 2 && classTransitions >= 4;
    }

    private static bool IsReadableAsciiWord(string word)
    {
        if (word.Length < 4 || !word.All(char.IsAsciiLetter)) return false;
        bool isTitleOrLower = word.All(char.IsAsciiLetterLower)
            || (char.IsAsciiLetterUpper(word[0]) && word.Skip(1).All(char.IsAsciiLetterLower));
        if (!isTitleOrLower) return false;

        int vowels = 0;
        foreach (char ch in word) {
            if (ch is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'A' or 'E' or 'I' or 'O' or 'U' or 'Y')
                vowels++;
        }
        int requiredVowels = word.Length >= 5 ? 2 : 1;
        return vowels >= requiredVowels && !FourConsecutiveConsonantsRegex().IsMatch(word);
    }

    private static bool IsReadablePrefixBeforeRandomSuffix(string prefix)
    {
        string p = prefix.Trim(' ', '-', '_');
        if (p.Length == 0) return false;
        if (CjkCharRegex().IsMatch(p) || p.Contains(' ')) return true;

        string[] parts = p.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        bool hasReadableWord = false;
        foreach (string part in parts) {
            if (part.Length is >= 1 and <= 3 && part.All(char.IsAsciiDigit))
                continue;
            if (IsReadableAsciiWord(part)
                || (part.Length >= 6 && CleanCamelCaseRegex().IsMatch(part) && !FourConsecutiveConsonantsRegex().IsMatch(part))) {
                hasReadableWord = true;
                continue;
            }
            return false;
        }
        return hasReadableWord;
    }

    internal static bool TryStripTrailingRandomSuffix(string stem, out string stripped)
    {
        stripped = stem;
        if (string.IsNullOrWhiteSpace(stem)) return false;

        Match parenMatch = TrailingParenRandomIdRegex().Match(stem);
        if (parenMatch.Success && IsHighEntropyRandomToken(parenMatch.Groups[2].Value, minLength: 6)) {
            string inner = parenMatch.Groups[1].Value.Trim(' ', ',');
            string replacement = string.IsNullOrWhiteSpace(inner) ? string.Empty : $"({inner})";
            string candidate = (stem[..parenMatch.Index] + replacement + stem[(parenMatch.Index + parenMatch.Length)..]).Trim(' ', '-', '_');
            if (!string.IsNullOrWhiteSpace(candidate)) {
                stripped = candidate;
                return true;
            }
        }

        Match suffixMatch = TrailingRandomSuffixRegex().Match(stem);
        if (suffixMatch.Success
            && IsHighEntropyRandomToken(suffixMatch.Groups[2].Value, minLength: 6)
            && IsReadablePrefixBeforeRandomSuffix(suffixMatch.Groups[1].Value)) {
            string candidate = suffixMatch.Groups[1].Value.Trim(' ', '-', '_');
            if (!string.IsNullOrWhiteSpace(candidate)) {
                stripped = candidate;
                return true;
            }
        }

        return false;
    }

    internal static bool TryExtractLeadingPureNumericFromTaggedStem(
        string? stem,
        IReadOnlySet<string> knownTagAndActorNames,
        out string numericLead)
    {
        numericLead = string.Empty;
        if (string.IsNullOrWhiteSpace(stem) || !stem.Contains('+', StringComparison.Ordinal))
            return false;

        string[] segments = stem.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length >= 2
            && PureNumericRegex().IsMatch(segments[0])
            && segments.Skip(1).All(seg => knownTagAndActorNames.Contains(seg))) {
            numericLead = segments[0];
            return true;
        }
        return false;
    }

    internal static bool TryStripTrailingKnownTags(
        string? stem,
        IReadOnlySet<string> allowedTags,
        out string baseStem)
    {
        baseStem = string.Empty;
        if (string.IsNullOrWhiteSpace(stem) || !stem.Contains('+', StringComparison.Ordinal))
            return false;

        string[] segments = stem.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length < 2)
            return false;

        int end = segments.Length;
        while (end > 1 && allowedTags.Contains(segments[end - 1]))
            end--;
        if (end == segments.Length)
            return false;

        baseStem = string.Join("+", segments[..end]).Trim();
        return !string.IsNullOrWhiteSpace(baseStem);
    }

    public static (string Candidate, string RemainingBody)? ExtractBracketedProtagonistCandidate(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;

        (int Tier, int Index, int Length, string Candidate)? best = null;
        void Consider(int tier, int index, int length, string candidate)
        {
            if (best is null || tier < best.Value.Tier || (tier == best.Value.Tier && index < best.Value.Index))
                best = (tier, index, length, candidate);
        }

        // Tier 0 (strongest): 『...』 / 「...」 / 〖...〗
        foreach (Match m in StrongBracketCandidateRegex().Matches(rawText)) {
            string cand = m.Groups[1].Value.Trim();
            if (cand.Length is < 2 or > 10) continue;
            if (DateOrCountBracketRegex().IsMatch(cand)) continue;
            if (IsRejectedCreatorCandidate(cand, isWeakBracket: false)) continue;
            Consider(0, m.Index, m.Length, cand);
        }

        // Tier 1: leading [...] like [Diana Rider]
        Match leadSq = LeadingSquareBracketRegex().Match(rawText);
        if (leadSq.Success) {
            string cand = leadSq.Groups[1].Value.Trim();
            if (IsValidLeadingSquareCreator(cand))
                Consider(1, leadSq.Index, leadSq.Length, cand);
        }

        // Tier 2 (weak): 【...】 (exclude trailing tags like "... 【水印】", non-creator words, digits except leading 91)
        foreach (Match m in WeakBracketCandidateRegex().Matches(rawText)) {
            string cand = m.Groups[1].Value.Trim();
            if (cand.Length is < 2 or > 6) continue;
            if (DateOrCountBracketRegex().IsMatch(cand)) continue;
            if (!Leading91OnlyLettersOrCjkRegex().IsMatch(cand)) continue;
            string after = rawText[(m.Index + m.Length)..].Trim();
            if (after.Length == 0) continue;
            if (IsRejectedCreatorCandidate(cand, isWeakBracket: true)) continue;
            Consider(2, m.Index, m.Length, cand);
        }

        if (best is null) return null;

        string before = rawText[..best.Value.Index].Trim();
        string afterRaw = rawText[(best.Value.Index + best.Value.Length)..].Trim();
        string afterClean = LeadingTrackNumberRegex().Replace(afterRaw, string.Empty).Trim(' ', '-', '_');
        string body;
        if (DisplayWidth(afterClean) >= 8 && !afterClean.StartsWith("色情又高级", StringComparison.Ordinal))
            body = afterClean;
        else if (DisplayWidth(before) >= 6)
            body = before;
        else
            body = $"{before} {afterClean}".Trim();
        return (best.Value.Candidate, body);
    }

    private static bool IsValidLeadingSquareCreator(string cand)
    {
        if (cand.Length is < 2 or > 30) return false;
        if (DateOrCountBracketRegex().IsMatch(cand)) return false;
        if (SquareBracketDomainOrResRegex().IsMatch(cand)) return false;
        if (TrailingHexTagRegex().IsMatch($" [{cand}]")) return false;
        if (IsRejectedCreatorCandidate(cand, isWeakBracket: false)) return false;

        string[] words = cand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is >= 2 and <= 3) {
            return words.All(w => w.All(char.IsAsciiLetter));
        }
        if (words.Length == 1) {
            if (cand.All(ch => ch < 128))
                return cand.Length <= 20 && cand.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');
            int cjkLen = CjkCharRegex().Count(cand);
            return cjkLen >= 2 && cand.Length <= 6 && !cand.Any(char.IsAsciiDigit);
        }
        return false;
    }

    public static string? ExtractWesternActorCandidate(string rawStem)
    {
        if (string.IsNullOrWhiteSpace(rawStem)) return null;
        string cleaned = CleanNoisePass(rawStem, null, null, out _);
        Match m = WesternStudioActorTitleRegex().Match(cleaned);
        if (!m.Success) return null;
        string actorSegment = m.Groups[1].Value.Trim();
        // Exclude phrases containing common non-name words or excessive commas
        if (actorSegment.Contains(',') || actorSegment.Length is < 5 or > 28) return null;
        if (IsRejectedCreatorCandidate(actorSegment, isWeakBracket: false)) return null;
        string[] words = actorSegment.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 2 or > 3) return null;
        if (words.All(w => char.IsAsciiLetterUpper(w[0]) && w.All(ch => char.IsAsciiLetter(ch))))
            return actorSegment;
        return null;
    }

    public static UncodedCleanResult Clean(string rawTitleOrStem, string? extension, UncodedCleanContext context)
    {
        RenameSettingsDto settings = RenameSettingsService.Normalize(context.Settings);
        List<string> rules = [];
        string stem = (settings.TrimTitle ? rawTitleOrStem.Trim() : rawTitleOrStem);
        if (string.IsNullOrWhiteSpace(stem) && !string.IsNullOrWhiteSpace(context.SourcePath))
            stem = Path.GetFileNameWithoutExtension(context.SourcePath);

        string normalizedExt = string.IsNullOrWhiteSpace(extension)
            ? string.Empty
            : (extension.StartsWith('.') ? extension : "." + extension);

        // 0. Strip accidental double extension (e.g. name.mp4.mp4 -> stem ends with .mp4)
        if (!string.IsNullOrEmpty(normalizedExt) && stem.EndsWith(normalizedExt, StringComparison.OrdinalIgnoreCase)) {
            stem = stem[..^normalizedExt.Length];
            rules.Add("修复双重后缀");
        }

        // 1. Protect historical broken tag-only names (e.g. +不露脸+制服+...+四星, -三星+口交)
        if (BrokenLegacyTagNameRegex().IsMatch(stem)) {
            string preserved = DeduplicatePlusSegments(SanitizeFileNameChars(stem));
            if (string.IsNullOrWhiteSpace(preserved)) preserved = "未命名";
            return new(preserved, preserved, "历史残缺名（已无原始主体，建议在输入框手改）", false, true, null, null, null, null);
        }

        if (settings.CleanNoiseWords && TryStripTrailingRandomSuffix(stem, out string strippedRandom)) {
            stem = strippedRandom;
            rules.Add("去末尾随机串");
        }

        bool isFolderLibrary = string.Equals(context.LibraryType, "Folder", StringComparison.OrdinalIgnoreCase);
        string? folderCreator = ExtractFolderCreator(context.SourcePath, context.LibraryRoot, context.LibraryType);

        UncodedCleanResult BuildGibberishResult(string gibReason)
        {
            CustomActorMatchInfo? primaryLinked = context.LinkedActors
                .OrderByDescending(a => a.IsUserSource)
                .FirstOrDefault();
            CustomActorMatchInfo? matchedFolderActor = null;
            if (primaryLinked is null && !string.IsNullOrWhiteSpace(folderCreator))
                matchedFolderActor = FindBestActorMatch(folderCreator, context.CustomActors);

            string prefix = primaryLinked?.Name
                ?? matchedFolderActor?.Name
                ?? (settings.PrependFolderForFolderLibrary && isFolderLibrary && !string.IsNullOrWhiteSpace(folderCreator) ? folderCreator : null)
                ?? settings.GibberishPrefix;
            prefix = SanitizeFileNameChars(prefix);
            if (string.IsNullOrWhiteSpace(prefix)) prefix = "短视频";

            int nextNum = AllocateNextNumber(prefix, context.ExistingStemsInTargetDir, context.BatchNumberCounters);
            string code = prefix + nextNum.ToString($"D{settings.GibberishDigits}", CultureInfo.InvariantCulture);
            rules.Add($"识别为{gibReason} → {settings.GibberishDigits}位自动编号({code})");
            return new(
                code,
                code,
                string.Join("；", rules),
                IsGibberish: true,
                NeedsManualAttention: false,
                DetectedActorId: matchedFolderActor?.Id,
                DetectedActorName: matchedFolderActor?.Name,
                NumberingPrefix: prefix,
                FolderCreator: folderCreator);
        }

        string? linkedActorPrefix = context.LinkedActors
            .OrderByDescending(a => a.IsUserSource)
            .Select(a => a.Name)
            .FirstOrDefault();

        // 2. Preserve existing auto-numbered stem before gibberish detection (idempotent rename)
        if (TryExtractExistingAutoNumber(stem, settings.GibberishPrefix, folderCreator, out string existingAutoCode, linkedActorPrefix, settings.GibberishDigits)) {
            rules.Add($"保留已有自动编号({existingAutoCode})");
            return new(
                existingAutoCode,
                existingAutoCode,
                string.Join("；", rules),
                IsGibberish: false,
                NeedsManualAttention: false,
                null,
                null,
                null,
                folderCreator);
        }

        // 2b. Gibberish / short numeric sequence -> 4-digit auto-incrementing numbering
        if (settings.EnableGibberishNumbering && TryDetectGibberish(stem, out string gibReason))
            return BuildGibberishResult(gibReason);

        // 3. Extract & protect episode/part suffix before punctuation truncation
        string episodeSuffix = string.Empty;
        Match epMatch = TrailingEpisodeRegex().Match(stem);
        if (epMatch.Success && stem.Length - epMatch.Length >= 8) {
            string cand = epMatch.Value.Trim();
            bool had2V = cand.StartsWith("(2V)", StringComparison.OrdinalIgnoreCase);
            if (had2V) cand = cand[4..];
            if (!ExcludedTrailingNumberRegex().IsMatch(cand)) {
                bool circleNum = cand.Length == 1 && "①②③④⑤⑥⑦⑧⑨⑩".Contains(cand[0]);
                episodeSuffix = (circleNum || (!had2V && cand.Length <= 2 && char.IsDigit(cand[0])))
                    ? cand
                    : " " + cand;
                stem = stem[..epMatch.Index].TrimEnd(' ', '-', '_', '，', ',', '。', '！', '!', '~', '～');
                if (had2V) episodeSuffix = " " + cand;
            }
        }

        string s = stem;
        if (settings.CleanNoiseWords) {
            s = CleanNoisePass(s, settings.CustomNoiseWords, settings.CustomAliasRules, out List<string> noiseReasons);
            rules.AddRange(noiseReasons);
        } else {
            s = ApplyAliasRulesOnly(s, settings.CustomAliasRules, out bool aliasApplied);
            if (aliasApplied) rules.Add("应用简称替换");
        }

        if (settings.EnableGibberishNumbering
            && !string.Equals(s, stem, StringComparison.Ordinal)
            && TryDetectGibberish(s, out string postNoiseReason)) {
            return BuildGibberishResult(postNoiseReason);
        }

        // Remove duplicate trailing creator name matching folder (e.g. - MilaGrace_MilaGrace)
        if (!string.IsNullOrWhiteSpace(folderCreator)) {
            string strippedDup = Regex.Replace(s, $@"(?:[-_\s]+{Regex.Escape(folderCreator)})+$", string.Empty, RegexOptions.IgnoreCase).Trim(' ', '-', '_');
            if (!string.Equals(strippedDup, s, StringComparison.Ordinal)) {
                s = strippedDup;
                rules.Add("去末尾重复作者名");
            }
        }

        // 4. Protagonist resolution (Linked -> Unlinked CustomActors -> Folder -> Bracket Heuristic)
        string? protagonist = null;
        long? detectedActorId = null;
        string? detectedActorName = null;

        CustomActorMatchInfo? linkedPrimary = context.LinkedActors.OrderByDescending(a => a.IsUserSource).FirstOrDefault();
        if (linkedPrimary is not null) {
            protagonist = linkedPrimary.Name;
            s = RemoveActorMentions(s, linkedPrimary);
            rules.Add($"已关联演员前置({protagonist})");
        } else {
            CustomActorMatchInfo? customMatch = FindBestActorMatch(s, context.CustomActors);
            if (customMatch is null && !string.IsNullOrWhiteSpace(folderCreator))
                customMatch = FindBestActorMatch(folderCreator, context.CustomActors);
            if (customMatch is not null) {
                protagonist = customMatch.Name;
                detectedActorId = customMatch.Id;
                detectedActorName = customMatch.Name;
                s = RemoveActorMentions(s, customMatch);
                rules.Add($"匹配自定义演员({protagonist})前置");
            } else if (settings.PrependFolderForFolderLibrary && isFolderLibrary && !string.IsNullOrWhiteSpace(folderCreator)) {
                if (!s.Contains(folderCreator, StringComparison.OrdinalIgnoreCase)) {
                    protagonist = folderCreator;
                    rules.Add($"前置文件夹名({folderCreator})");
                } else {
                    rules.Add($"已含作者名({folderCreator})免重复");
                }
            } else {
                var bracketMatch = ExtractBracketedProtagonistCandidate(s);
                if (bracketMatch is not null) {
                    protagonist = bracketMatch.Value.Candidate;
                    s = bracketMatch.Value.RemainingBody;
                    rules.Add($"提取主角({protagonist})前置");
                }
            }
        }

        // Re-apply alias rules if protagonist extracted a known alias
        if (!string.IsNullOrEmpty(protagonist) && settings.CustomAliasRules is { Count: > 0 }) {
            foreach (RenameAliasRuleDto rule in settings.CustomAliasRules) {
                if (string.Equals(protagonist, rule.From, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rule.To)) {
                    protagonist = rule.To;
                    break;
                }
            }
        }

        // 5. Strip meaningless symbols & normalize whitespace
        if (settings.StripMeaninglessSymbols) {
            string stripped = StripMeaninglessSymbols(s);
            if (!string.Equals(stripped, s, StringComparison.Ordinal)) {
                s = stripped;
                rules.Add("去除无用符号");
            }
        } else {
            s = MultiSpaceRegex().Replace(s, " ").Trim(' ', '-', '_');
        }

        // Convert Beeg-style " _ " or 3+ English underscores to cleaner separators
        if (s.Contains(" _ ", StringComparison.Ordinal)) {
            s = s.Replace(" _ ", " - ", StringComparison.Ordinal);
        }
        if (s.Contains('_') && !CjkCharRegex().IsMatch(s) && s.Count(c => c == '_') >= 3) {
            s = s.Replace('_', ' ');
            s = MultiSpaceRegex().Replace(s, " ").Trim();
            rules.Add("英文下划线转空格");
        }

        // 6. Soft truncation preserving word boundaries, stop-words, and episode suffix
        bool skipAlreadyNumberedTaggedTruncation = AlreadyNumberedTaggedPrefixRegex().IsMatch(s)
            || (!string.IsNullOrWhiteSpace(settings.GibberishPrefix)
                && Regex.IsMatch(s, $@"^{Regex.Escape(SanitizeFileNameChars(settings.GibberishPrefix))}\d{{3,}}\+", RegexOptions.IgnoreCase));
        if (settings.MaxTitleWidth > 0 && !skipAlreadyNumberedTaggedTruncation) {
            int bodyMaxWidth = string.IsNullOrEmpty(protagonist)
                ? settings.MaxTitleWidth
                : Math.Max(16, settings.MaxTitleWidth - DisplayWidth(protagonist) - 1);
            int availForBody = Math.Max(10, bodyMaxWidth - DisplayWidth(episodeSuffix));
            if (DisplayWidth(s) > availForBody) {
                s = SoftTruncateBody(s, availForBody);
                rules.Add($"柔和截断(≤{Math.Max(1, settings.MaxTitleWidth / 2)}字)");
            }
        }

        string combined;
        if (!string.IsNullOrEmpty(protagonist) && !string.IsNullOrEmpty(s))
            combined = $"{protagonist}-{s}{episodeSuffix}";
        else if (!string.IsNullOrEmpty(protagonist))
            combined = $"{protagonist}{episodeSuffix}";
        else
            combined = $"{s}{episodeSuffix}";

        combined = MultiSpaceRegex().Replace(combined, " ").Trim(' ', '-', '_');
        combined = SanitizeFileNameChars(combined).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(combined))
            combined = "未命名影片";

        bool needsManual = combined.Contains("我无法协助", StringComparison.Ordinal);
        if (needsManual)
            rules.Add("⚠️ 原下载源AI翻译出错，建议手改");

        string reason = rules.Count > 0 ? string.Join("；", rules.Distinct()) : "保留简洁原标题";
        return new(combined, combined, reason, false, needsManual, detectedActorId, detectedActorName, null, folderCreator);
    }

    public static string ClampUtf8Bytes(string stem, string suffixAndExtension, int maxTotalBytes = 240)
    {
        string suffix = suffixAndExtension ?? string.Empty;
        string cleanStem = SanitizeFileNameChars(stem).Trim().TrimEnd('.');
        int suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        int maxStemBytes = Math.Max(16, maxTotalBytes - suffixBytes);
        if (Encoding.UTF8.GetByteCount(cleanStem) <= maxStemBytes)
            return cleanStem + suffix;

        var builder = new StringBuilder(cleanStem.Length);
        int currentBytes = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(cleanStem);
        while (enumerator.MoveNext()) {
            string element = enumerator.GetTextElement();
            int bytes = Encoding.UTF8.GetByteCount(element);
            if (currentBytes + bytes > maxStemBytes)
                break;
            builder.Append(element);
            currentBytes += bytes;
        }
        string clamped = builder.ToString().TrimEnd(' ', '-', '_', '+', '.');
        if (clamped.Length == 0)
            clamped = "file";
        return clamped + suffix;
    }

    public static string SanitizeFileNameChars(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        char[] invalid = Path.GetInvalidFileNameChars();
        string s = value;
        foreach (char c in invalid)
            s = s.Replace(c, '_');
        // Also replace Windows reserved filename chars on Linux containers so NAS -> Windows Samba never breaks
        s = s.Replace('<', '_').Replace('>', '_').Replace(':', '_').Replace('"', '_')
             .Replace('/', '_').Replace('\\', '_').Replace('|', '_').Replace('?', '_').Replace('*', '_');
        return MultiSpaceRegex().Replace(s, " ").Trim();
    }

    internal static int DisplayWidth(string text)
    {
        int width = 0;
        foreach (char ch in text)
            width += ch > 127 ? 2 : 1;
        return width;
    }

    private static string CleanNoisePass(string raw, IReadOnlyList<string>? customNoiseWords, IReadOnlyList<RenameAliasRuleDto>? aliasRules, out List<string> reasons)
    {
        reasons = [];
        string s = raw;

        string afterDomain = DomainPrefixRegex().Replace(s, string.Empty);
        if (!string.Equals(afterDomain, s, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(afterDomain)
            && !string.IsNullOrWhiteSpace(TrailingDuplicateNumberRegex().Replace(afterDomain.Trim(), string.Empty))) {
            s = afterDomain;
            reasons.Add("去站点域名前缀");
        }
        string afterWww = BareWwwPrefixRegex().Replace(s, string.Empty);
        if (!string.Equals(afterWww, s, StringComparison.Ordinal)) {
            s = afterWww;
            reasons.Add("去www前缀");
        }
        string afterAt = KnownSiteAtPrefixRegex().Replace(s, string.Empty);
        if (!string.Equals(afterAt, s, StringComparison.Ordinal)) {
            s = afterAt;
            reasons.Add("去站点水印");
        }
        string afterXv = XvideosPrefixRegex().Replace(s, string.Empty);
        if (!string.Equals(afterXv, s, StringComparison.Ordinal)) {
            s = afterXv;
            reasons.Add("去Xvideos前缀");
        }

        bool removedSite = false;
        while (true) {
            string next = TrailingSiteRegex().Replace(s, string.Empty);
            if (string.Equals(next, s, StringComparison.Ordinal)) break;
            s = next;
            removedSite = true;
        }
        string afterChv = ChineseHomemadeSuffixRegex().Replace(s, string.Empty);
        if (!string.Equals(afterChv, s, StringComparison.Ordinal)) {
            s = afterChv;
            removedSite = true;
        }
        if (removedSite) reasons.Add("去下载站尾巴");

        string afterQuality = TrailingQualityRegex().Replace(s, string.Empty);
        afterQuality = InlineResTagRegex().Replace(afterQuality, string.Empty);
        afterQuality = TrailingHexTagRegex().Replace(afterQuality, string.Empty);
        if (!string.Equals(afterQuality, s, StringComparison.Ordinal)) {
            s = afterQuality;
            reasons.Add("去画质编码尾巴");
        }

        string afterEmoji = EmojiDecorRegex().Replace(s, " ").TrimStart();
        if (!string.Equals(afterEmoji, s, StringComparison.Ordinal)) {
            s = afterEmoji;
            reasons.Add("清装饰符号");
        }

        string afterBuiltInAd = BuiltInAdRegex().Replace(s, string.Empty).TrimStart();
        if (!string.Equals(afterBuiltInAd, s, StringComparison.Ordinal)) {
            s = afterBuiltInAd;
            reasons.Add("去广告套话");
        }

        if (customNoiseWords is { Count: > 0 }) {
            bool hitCustomNoise = false;
            foreach (string word in customNoiseWords.OrderByDescending(w => w.Length)) {
                string next = s.Replace(word, " ", StringComparison.OrdinalIgnoreCase);
                if (!string.Equals(next, s, StringComparison.Ordinal)) {
                    s = next;
                    hitCustomNoise = true;
                }
            }
            if (hitCustomNoise) reasons.Add("应用自定义清理词");
        }

        s = ApplyAliasRulesOnly(s, aliasRules, out bool hitAlias);
        if (hitAlias) reasons.Add("应用简称替换");

        return s.Trim(' ', '+', '-', '_', '~', '～');
    }

    private static string ApplyAliasRulesOnly(string text, IReadOnlyList<RenameAliasRuleDto>? aliasRules, out bool applied)
    {
        applied = false;
        if (aliasRules is null || aliasRules.Count == 0) return text;
        string s = text;
        foreach (RenameAliasRuleDto rule in aliasRules.OrderByDescending(r => r.From.Length)) {
            if (string.IsNullOrWhiteSpace(rule.From)) continue;
            string replacement = rule.To ?? string.Empty;
            string next = s.Replace(rule.From, string.IsNullOrEmpty(replacement) ? " " : replacement, StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(next, s, StringComparison.Ordinal)) {
                s = next;
                applied = true;
            }
        }
        return s;
    }

    internal static bool MatchesActorToken(string text, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(rawToken)) return false;
        string token = rawToken.Trim();
        if (!ActorNameSanitizer.IsSafeTokenForUncodedMatch(token)) return false;
        if (token.All(ch => ch < 128)) {
            string pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(token)}(?![A-Za-z0-9])";
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
        }
        if (token.Length <= 2) {
            string boundaryPattern =
                $@"(?<![\p{{IsCJKUnifiedIdeographs}}\p{{IsHiragana}}\p{{IsKatakana}}A-Za-z0-9]){Regex.Escape(token)}(?:系列)?(?![\p{{IsCJKUnifiedIdeographs}}\p{{IsHiragana}}\p{{IsKatakana}}A-Za-z0-9])";
            return Regex.IsMatch(text, boundaryPattern, RegexOptions.IgnoreCase);
        }
        return text.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool MatchesExplicitBracketOrExactToken(string text, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(rawToken)) return false;
        string token = rawToken.Trim();
        if (!ActorNameSanitizer.IsSafeShortAsciiPrimaryToken(token)) return false;
        if (string.Equals(text.Trim(), token, StringComparison.OrdinalIgnoreCase))
            return true;
        string bracketPattern = $@"(?:\[|【|「|『)\s*{Regex.Escape(token)}\s*(?:\]|】|」|』)";
        return Regex.IsMatch(text, bracketPattern, RegexOptions.IgnoreCase);
    }

    internal static CustomActorMatchInfo? FindBestActorMatch(string text, IReadOnlyList<CustomActorMatchInfo> candidates)
    {
        if (string.IsNullOrWhiteSpace(text) || candidates.Count == 0) return null;
        CustomActorMatchInfo? bestActor = null;
        int bestLength = 0;

        foreach (CustomActorMatchInfo actor in candidates) {
            IEnumerable<string> tokens = new[] { actor.Name }.Concat(actor.Aliases);
            foreach (string rawToken in tokens) {
                string token = rawToken.Trim();
                if (MatchesActorToken(text, token) && token.Length > bestLength) {
                    bestLength = token.Length;
                    bestActor = actor;
                }
            }
        }
        return bestActor;
    }

    private static string RemoveActorMentions(string text, CustomActorMatchInfo actor)
    {
        string result = text;
        foreach (string token in new[] { actor.Name }.Concat(actor.Aliases)
                     .Select(t => t.Trim())
                     .Where(ActorNameSanitizer.IsSafeTokenForUncodedMatch)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(t => t.Length)) {
            // Remove bracketed actor mention like 『热带鱼』 or 【是小桃呢】 first
            result = Regex.Replace(result, $@"[【「『〖\(]\s*{Regex.Escape(token)}\s*(?:系列)?[】」』〗\)]", " ", RegexOptions.IgnoreCase);
            if (token.All(ch => ch < 128) && token.Length <= 5) {
                result = Regex.Replace(result, $@"(?<![A-Za-z0-9]){Regex.Escape(token)}(?![A-Za-z0-9])", " ", RegexOptions.IgnoreCase);
            } else {
                result = Regex.Replace(result, $@"{Regex.Escape(token)}(?:\s*系列)?", " ", RegexOptions.IgnoreCase);
            }
        }
        return LeadingTrackNumberRegex().Replace(result.Trim(' ', '-', '_'), string.Empty).Trim(' ', '-', '_');
    }

    private static string StripMeaninglessSymbols(string s)
    {
        string cleaned = EmojiDecorRegex().Replace(s, " ");
        cleaned = WrapperBracketsRegex().Replace(cleaned, string.Empty);
        cleaned = NoisyPunctuationRegex().Replace(cleaned, " ");
        // Also collapse duplicated consecutive spaces and trim edge separators
        return MultiSpaceRegex().Replace(cleaned, " ").Trim(' ', '-', '_', '·');
    }

    private static string SoftTruncateBody(string body, int maxWidth)
    {
        if (DisplayWidth(body) <= maxWidth) return body;
        var sb = new StringBuilder(body.Length);
        int width = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(body);
        while (enumerator.MoveNext()) {
            string element = enumerator.GetTextElement();
            int ew = element.Length == 1 && element[0] <= 127 ? 1 : 2;
            if (width + ew > maxWidth) break;
            sb.Append(element);
            width += ew;
        }
        string cut = sb.ToString();

        // Try pulling back to a space or dot separator if past 52% of maxWidth
        int bestBreak = -1;
        for (int i = 0; i < cut.Length; i++) {
            char ch = cut[i];
            bool isDotBreak = ch == '.' && i > 0 && i + 1 < cut.Length && !(char.IsAsciiDigit(cut[i - 1]) && char.IsAsciiDigit(cut[i + 1]));
            if ((ch == ' ' || ch == '_' || ch == '-' || isDotBreak) && DisplayWidth(cut[..i]) >= maxWidth * 0.52)
                bestBreak = i;
        }
        if (bestBreak > 0)
            cut = cut[..bestBreak];

        // Avoid breaking mid-ASCII-word when ending in ASCII letters and remaining text continues word
        if (cut.Length < body.Length && cut.Length > 0 && char.IsAsciiLetter(cut[^1]) && char.IsAsciiLetter(body[cut.Length])) {
            int lastSpace = cut.LastIndexOf(' ');
            if (lastSpace >= 4 && DisplayWidth(cut[..lastSpace]) >= maxWidth * 0.40)
                cut = cut[..lastSpace];
        }

        // Balance brackets if any remain (when StripMeaninglessSymbols=false)
        foreach ((char op, char cl) in BracketPairs) {
            int opens = cut.Count(c => c == op);
            int closes = cut.Count(c => c == cl);
            if (opens > closes) {
                int closeIdx = body.IndexOf(cl, cut.Length);
                if (closeIdx >= 0 && DisplayWidth(body[cut.Length..(closeIdx + 1)]) <= 8)
                    cut = body[..(closeIdx + 1)];
                else {
                    int openIdx = cut.LastIndexOf(op);
                    if (openIdx >= 4) cut = cut[..openIdx];
                }
            }
        }

        // Trim dangling English stop words (e.g. "... with" or "... has")
        cut = cut.Trim(' ', '-', '_', '.', '·');
        if (!CjkCharRegex().IsMatch(cut)) {
            string[] words = cut.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            while (words.Length >= 3 && TrailingEnglishStopWords.Contains(words[^1]))
                words = words[..^1];
            cut = string.Join(' ', words);
        }

        return cut.Trim(' ', '-', '_', '.', '·');
    }

    private static int AllocateNextNumber(string prefix, IReadOnlyCollection<string>? existingStems, Dictionary<string, int> batchCounters)
    {
        int maxUsed = batchCounters.GetValueOrDefault(prefix, 0);
        if (existingStems is not null && existingStems.Count > 0) {
            Regex pattern = new($@"^{Regex.Escape(prefix)}(\d+)(?:\D|$)", RegexOptions.IgnoreCase);
            foreach (string existing in existingStems) {
                Match m = pattern.Match(existing);
                if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int found) && found > maxUsed)
                    maxUsed = found;
            }
        }
        int next = maxUsed + 1;
        batchCounters[prefix] = next;
        return next;
    }

    [GeneratedRegex(@"\s*[-–—]\s*pornhub\.com$", RegexOptions.IgnoreCase)]
    private static partial Regex FolderPornhubSuffixRegex();

    [GeneratedRegex(@"[-_\s]*(?:FHD|4K|1080p|2160p)$", RegexOptions.IgnoreCase)]
    private static partial Regex FolderQualitySuffixRegex();

    [GeneratedRegex(@"^\[(?:Fanly|Fansly|Pornhub)\]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex FolderBracketPrefixRegex();

    [GeneratedRegex(@"^Pornhub_+", RegexOptions.IgnoreCase)]
    private static partial Regex FolderPornhubPrefixRegex();

    [GeneratedRegex(@"合集\d*$")]
    private static partial Regex FolderTrailingCollectionRegex();

    [GeneratedRegex(@"\s*\(\d+\)$")]
    private static partial Regex TrailingDuplicateNumberRegex();

    [GeneratedRegex(@"^(?:\[?(?:www\.)?[a-zA-Z0-9-]+\.(?:com|cc|vip|la|net|tv|xyz|top|me|bi|org|cn|info|club|live)\]?\s*[-_@\s]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex DomainPrefixRegex();

    [GeneratedRegex(@"^www\.(?=[\u4e00-\u9fa5【\[])", RegexOptions.IgnoreCase)]
    private static partial Regex BareWwwPrefixRegex();

    [GeneratedRegex(@"^(?:调侃网|出品|hgshequ\.cc|CCAV原创UP主)@", RegexOptions.IgnoreCase)]
    private static partial Regex KnownSiteAtPrefixRegex();

    [GeneratedRegex(@"^Xvideos_", RegexOptions.IgnoreCase)]
    private static partial Regex XvideosPrefixRegex();

    [GeneratedRegex(@"(?:\s*[-–—_]+\s*(?:好色™?\s*Tv|XVIDEOS\.COM|Pornhub\.com|XNXX\.COM|Beeg|91视频-91自拍-国产自拍|黑料不打烊|PH|肉視頻\s*您的私人AV影院))(?:\s*_\d+)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingSiteRegex();

    [GeneratedRegex(@"\s+Chinese homemade video\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ChineseHomemadeSuffixRegex();

    [GeneratedRegex(@"[-_\s\.]*(?:\(?(?:2160p|1080p\d*|1080pNone|720p\d*|480p|4K|FHD|7680x4320)\)?|高清\d+P?原版|高清原版|\.XXX(?:\.\.MP4-KTR|-KTR)?|(?<=[\s\-_.])SD(?=\s*$))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingQualityRegex();

    [GeneratedRegex(@"-\(1080p(?:30|25|60|None)?\)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineResTagRegex();

    [GeneratedRegex(@"\s*\[[0-9a-fA-F]{10,16}\]\s*$")]
    private static partial Regex TrailingHexTagRegex();

    [GeneratedRegex(@"[✨❤️❤🔥🔴⚫️⚫🍑💦♡♥▌™♈✅]+|\(｡♥‿♥｡\)")]
    private static partial Regex EmojiDecorRegex();

    [GeneratedRegex(@"\[原创\]|【万人求档】|【最新门事件\s*重磅核弹】|【超顶[^】]{0,12}大神】|【精品推荐】|【高清首发】|【国产】|【\d+月最新】|「YU原创」|万人求资源[_\s\-，,]*|^(?:20\d{2}年)?\d{1,2}月最新[，,\s]*|推特猎艳大神\s*|CCAV原创UP主\s*")]
    private static partial Regex BuiltInAdRegex();

    [GeneratedRegex(@"[【】「」『』〖〗《》\[\]“”""'’]")]
    private static partial Regex WrapperBracketsRegex();

    [GeneratedRegex(@"[！!？?，,。、；;：:·…~～]+")]
    private static partial Regex NoisyPunctuationRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"[\u4e00-\u9fa5]")]
    private static partial Regex CjkCharRegex();

    private static readonly HashSet<string> PlaceholderDbTitles = new([
        "未命名", "未命名影片", "无标题", "untitled", "unnamed", "no title", "no-title", "no_title"
    ], StringComparer.OrdinalIgnoreCase);

    internal static bool IsBrokenLegacyTagName(string? rawStem) =>
        !string.IsNullOrWhiteSpace(rawStem) && BrokenLegacyTagNameRegex().IsMatch(rawStem.Trim());

    internal static string DeduplicatePlusSegments(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return string.Empty;
        string trimmed = stem.Trim('+', '-', ' ');
        if (!trimmed.Contains('+', StringComparison.Ordinal))
            return trimmed;
        string[] segments = trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>(segments.Length);
        foreach (string seg in segments) {
            if (seen.Add(seg))
                unique.Add(seg);
        }
        return string.Join("+", unique).Trim('+', '-', ' ');
    }

    internal static bool IsBrokenTagOnlyStem(
        string? rawStem,
        string? dirtyCodeTrimmed,
        IReadOnlySet<string> knownTagAndActorNames) =>
        IsBrokenTagOnlyStem(rawStem, dirtyCodeTrimmed, knownTagAndActorNames, null, allowSingleTag: false);

    internal static bool IsBrokenTagOnlyStem(
        string? rawStem,
        string? dirtyCodeTrimmed,
        IReadOnlySet<string> knownTagAndActorNames,
        IReadOnlySet<string>? knownTagNamesOnly,
        bool allowSingleTag = false)
    {
        string s = rawStem?.Trim() ?? string.Empty;
        if (s.Length == 0) return false;
        if (IsBrokenLegacyTagName(s)) return true;

        string trimmed = s.Trim('+', '-', ' ');
        if (trimmed.Length == 0 || PlaceholderDbTitles.Contains(trimmed))
            return true;

        if ((s[0] is '+' or '-') && knownTagNamesOnly is not null) {
            string[] leadTokens = trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int idx = leadTokens.Length > 0 && leadTokens[0] == "0" ? 1 : 0;
            if (idx < leadTokens.Length && knownTagNamesOnly.Contains(leadTokens[idx]))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(dirtyCodeTrimmed)
            && (trimmed.Equals(dirtyCodeTrimmed, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(dirtyCodeTrimmed + "+", StringComparison.OrdinalIgnoreCase))) {
            return true;
        }

        if (trimmed.Contains('+', StringComparison.Ordinal)) {
            string[] segments = trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length >= 2
                && segments.All(seg => seg == "0" || knownTagAndActorNames.Contains(seg))
                && (knownTagNamesOnly is null || segments.Any(seg => knownTagNamesOnly.Contains(seg)))) {
                return true;
            }
            return false;
        }

        if (knownTagNamesOnly is not null) {
            string[] sepSegments = trimmed.Contains(" - ", StringComparison.Ordinal)
                ? trimmed.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : TagDelimiterRegex().Split(trimmed).Where(seg => !string.IsNullOrWhiteSpace(seg)).ToArray();
            if (sepSegments.Length >= 2 && sepSegments.All(seg => seg == "0" || knownTagNamesOnly.Contains(seg)))
                return true;

            if (allowSingleTag && knownTagNamesOnly.Contains(trimmed))
                return true;
        }

        return false;
    }

    [GeneratedRegex(@"[、,，\s]+")]
    private static partial Regex TagDelimiterRegex();

    [GeneratedRegex(@"^[+\-](?:0\+)?(?:五星|四星|三星|二星|一星|不露脸)")]
    private static partial Regex BrokenLegacyTagNameRegex();

    [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"^(?:tangxin_|找这个视频[-_\s]*|_)?[0-9a-f]{16,64}(?:_(?:raw|source|wm)|-\d+)?(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex HexHashRegex();

    [GeneratedRegex(@"^(?:video_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}|(?:VID|IMG|MOV|REC|DCIM|WX|MMEXPORT|SCREEN)[-_]?\d{8}[-_]\d{6}(?:[-_]\d{1,6})?)(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex ExportTimestampRegex();

    [GeneratedRegex(@"^(?:no[-_ ]?title|unnamed|untitled|v|vid\d*|videos?(?:[-_ ]*\d+)?|clip(?:[-_ ]*\d+)?)(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderNameRegex();

    [GeneratedRegex(@"^\[?(?:www\.)?[a-zA-Z0-9-]+\.(?:com|cc|vip|la|net|tv|xyz|top|me|bi|org|cn|info|club|live|store)\]?(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex DomainOnlyPlaceholderRegex();

    [GeneratedRegex(@"^(?:\d{2,4})?[A-Za-z]{2,8}[-_][A-Za-z]?\d{2,6}(?:[-_].+)?$")]
    private static partial Regex CodedStemGuardRegex();

    [GeneratedRegex(@"^([A-Za-z0-9]{8,11})(?:\s*\(\d+\))?$")]
    private static partial Regex ShortRandomIdRegex();

    [GeneratedRegex(@"^(?:restored|uncensored|subbed|dubbed|preview|trailer|sample|remux|final|fixed|edited|version|part\d+|hd|fhd|uhd|ltx|umr)$", RegexOptions.IgnoreCase)]
    private static partial Regex KnownMediaSuffixWordRegex();

    [GeneratedRegex(@"^短视频\d{3,}\+")]
    private static partial Regex AlreadyNumberedTaggedPrefixRegex();

    [GeneratedRegex(@"^(?:\d{1,16}(?:\s*\(\d+\))?|\d{1,3}_\d+)$")]
    private static partial Regex PureNumericRegex();

    [GeneratedRegex(@"^([A-Za-z0-9_-]{12,36})(?:_source)?(?:\s*\(\d+\))?$")]
    private static partial Regex RandomTokenRegex();

    [GeneratedRegex(@"^(?:[A-Z][a-z]{1,12}|[a-z]{2,12})(?:[A-Z][a-z]{1,12})*$")]
    private static partial Regex CleanCamelCaseRegex();

    [GeneratedRegex(@"[bcdfghjklmnpqrstvwxz]{4,}", RegexOptions.IgnoreCase)]
    private static partial Regex FourConsecutiveConsonantsRegex();

    [GeneratedRegex(@"^(.+?)(?<![-_])\s*[-_]\s*(?![-_])([A-Za-z0-9]{6,16})$")]
    private static partial Regex TrailingRandomSuffixRegex();

    [GeneratedRegex(@"\(([^()]*?),\s*([A-Za-z0-9]{6,16})\)\s*$")]
    private static partial Regex TrailingParenRandomIdRegex();

    [GeneratedRegex(@"^(?:[vpVP]\d+)$")]
    private static partial Regex GenericShortCodeFolderRegex();

    [GeneratedRegex(@"^(?:19|20)\d{2}年?$")]
    private static partial Regex YearFolderRegex();

    [GeneratedRegex(@"^[A-Za-z]{1,4}\d+(?:\.\d+)?$")]
    private static partial Regex AlphaNumericCodeFolderRegex();

    [GeneratedRegex(@"^(?:福利姬|极品网红|极品主播|极品女神|极品警花|极品|警花|网红|超可爱|推特(?:性爱大师|大神|网红|博主)?|模特)[\s_\-·]+")]
    private static partial Regex FolderSeparatedNoisePrefixRegex();

    [GeneratedRegex(@"^(?:福利姬|超可爱|模特)(?=[\u4e00-\u9fa5]{2,})")]
    private static partial Regex FolderAttachedNoisePrefixRegex();

    [GeneratedRegex(@"(?:全集|合集|合辑|精选|作品集?|系列|复出|星选|的?日常|近期.*)$")]
    private static partial Regex FolderNoisyTrailingSuffixRegex();

    [GeneratedRegex(@"(?<=[\u4e00-\u9fa5]{2,})\d{1,2}$")]
    private static partial Regex FolderTrailingCjkDigitsRegex();

    [GeneratedRegex(@"(?<=[A-Za-z]{4,})[\s_-]+\d{1,2}$")]
    private static partial Regex FolderTrailingAsciiDigitsRegex();

    [GeneratedRegex(@"[『「〖]([^』」〗]{2,12})[』」〗]")]
    private static partial Regex StrongBracketCandidateRegex();

    [GeneratedRegex(@"【([^】]{2,10})】")]
    private static partial Regex WeakBracketCandidateRegex();

    [GeneratedRegex(@"^\s*\[([^\[\]]{2,30})\]")]
    private static partial Regex LeadingSquareBracketRegex();

    [GeneratedRegex(@"(?:www\.|\.(?:com|cc|vip|la|net|tv|xyz|top|me|bi|org|cn|info|club|live)\b|^\d{2,4}[-./]\d{1,2}|^(?:4K|FHD|HD|SD|1080P|720P|2160P|VR)$)", RegexOptions.IgnoreCase)]
    private static partial Regex SquareBracketDomainOrResRegex();

    [GeneratedRegex(@"^(?:91)?\D+$")]
    private static partial Regex Leading91OnlyLettersOrCjkRegex();

    [GeneratedRegex(@"^\d+[月日年PpVv]*$")]
    private static partial Regex DateOrCountBracketRegex();

    [GeneratedRegex(@"^\d{2}(?=[\u4e00-\u9fa5])(?![年月日号岁后天周次期集部级分秒米斤])")]
    private static partial Regex LeadingTrackNumberRegex();

    [GeneratedRegex(@"^[A-Za-z0-9.\s]+?\s-\s([A-Za-z][A-Za-z\s]{4,27})\s-\s.+")]
    private static partial Regex WesternStudioActorTitleRegex();

    [GeneratedRegex(@"(\s*(?:Pt\.?\s*\d+|Part\s*\d+|Vol\.?\s*\d+|第?\d+[话集部]|[①②③④⑤⑥⑦⑧⑨⑩])|\(2V\)\d+|(?<=[\u4e00-\u9fa5])([1-9]|1[0-9]))$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingEpisodeRegex();

    [GeneratedRegex(@"^(?:18|19|20|30|40|50|60|70|80|90|300)$")]
    private static partial Regex ExcludedTrailingNumberRegex();
}
