using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record FilenameSuffixBackfillResult(
    int CheckedMovies,
    int UpdatedMovies,
    int TagsAdded,
    int MergedDuplicateCategories,
    string Message);

public sealed record FileEditionInfo(
    string? EditionLabel,
    int PriorityRank,
    bool IsUncensored,
    bool IsCracked,
    bool HasSubtitle,
    bool IsCensored);

public sealed class FilenameSuffixTagService
{
    public const string SubtitleTag = "字幕";
    public const string SubtitleCategory = "其他";
    public const string UncensoredTag = "无码";
    public const string UncensoredCategory = "马赛克";
    public const string CrackedTag = "AI-破解";
    public const string CrackedCategory = "马赛克";
    public const string CensoredTag = "有码";
    public const string CensoredCategory = "马赛克";

    private static readonly HashSet<string> RatingTagNames = new(
        ["五星", "四星", "三星", "二星", "一星"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> StatusBadgeTagNames = new(
        ["已收藏", "我的收藏", "新加入"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> SubtitleExtensions = new(
        [".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx"],
        StringComparer.OrdinalIgnoreCase);

    // Strip compound "cracked uncensored" / "de-mosaic" phrases before testing native uncensored keywords
    // so AI-cracked files ("无码破解", "去码", "_restored") are never misclassified as native uncensored ("无码").
    private static readonly Regex StripCrackedPhrasesBeforeUncensoredPattern = new(
        @"(?:AI[-_. ]?破解|无码破解|無碼破解|破解无码|破解無碼|去码|去碼|AI[-_. ]?RESTORED)|(?<![A-Z0-9])(?:CRACKED|HACKED|DECODED|RESTORED)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex GlobalCrackedPattern = new(
        @"(?:AI[-_. ]?破解|无码破解|無碼破解|破解无码|破解無碼|破解|去码|去碼|AI[-_. ]?RESTORED)|(?<![A-Z0-9])(?:CRACKED|HACKED|DECODED|RESTORED)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex GlobalSubtitlePattern = new(
        @"(?:中文字幕|中字|简中|繁中|硬字幕|内封字幕|外挂字幕)|(?<![A-Z0-9])(?:SUBBED|CHINESE[-_. ]?SUB)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    // Native uncensored / leaked uncensored (never matches 去码/破解 phrases).
    private static readonly Regex GlobalUncensoredPattern = new(
        @"(?:原片无码|原片無碼|无码流出|無碼流出|无码|無碼|无修正|無修正|流出|步兵)|(?<![A-Z0-9])(?:UNCENSORED|UNCUT|LEAKED|DECENSORED)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex GlobalCensoredPattern = new(
        @"(?:有码|有碼|骑兵|騎兵)|(?<![A-Z0-9])(?:CENSORED)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex IntrinsicUncensoredCodePattern = new(
        @"(?<![A-Z0-9])(?:FC2[-_. ]*(?:PPV)?[-_. ]*\d+|1PONDO|CARIB(?:BEANCOM)?|TOKYO[-_. ]?HOT|HEYZO|10MUSUME|PACOPACOMAMA|MESUBUTA|GACHINCO|H4610|H0930|C0930|1000GIRI|KIN8)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    // Short ASCII suffix tokens are ONLY checked in the tail AFTER the movie code
    // preventing false positives on prefixes like C-2237 or U-123.
    private static readonly Regex TailBothUcPattern = new(
        @"(?:^|(?<=\d)|[-_. \[\]【】()（）+])(?:UC|CU)(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex TailSubtitlePattern = new(
        @"(?:^|(?<=\d)|[-_. \[\]【】()（）+])(?:CH|CHS|CHT|SUB)(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])|(?:(?:^|[-_. \[\]【】()（）+]|(?<=\d))(?<![A-Za-z]\s+)C|[\[\【\(（]C[\]\】\)）])(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])(?!\s*(?:カップ|罩杯|cup(?![A-Za-z])))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex TailUncensoredPattern = new(
        @"(?:^|(?<=\d)|[-_. \[\]【】()（）+])(?:UN|UNC|LEAK|WM)(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])|(?:(?:^|[-_.+]|(?<=\d))(?<![A-Za-z]\s+)U|[\[\【\(（]U[\]\】\)）])(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])(?!-(?!(?:C|CH|CHS|CHT|SUB|UC|CU|UN|UNC|LEAK|WM|HD|FHD|UHD|SD|4K|2K|8K|VR|AI|CD|PART|DISC|RESTORED|LTX|UMR|PJ)(?=$|[^A-Z0-9]))[A-Za-z]{2,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex CodecSpanNoisePattern = new(
        @"^(?:c?h\.?26[45]|x26[45]|hevc\d*|av1\d*|mp4\d*|aac\d*|ac3\d*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex TailCodecStripPattern = new(
        @"(?<![A-Z0-9])(?:c?h\.?26[45]|x26[45]|hevc)(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex TailCrackedPattern = new(
        @"(?:^|[-_. \[\]【】()（）+])(?:LTX(?:MAX)?|LXT|UMR|PJ|RESTORED)(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])|(?<=[0-9A-Za-z])LTX(?:MAX)?(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])|(?<=\p{IsCJKUnifiedIdeographs})LTX(?:MAX)?(?=$|[-_. \[\]【】()（）+]|[^A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex CodeSpanPattern = new(
        @"(?i)(?<![A-Z0-9])(?:FC2[\s._-]*(?:PPV[\s._-]*)?\d{5,9}|(?:\d{2,4})?[A-Z]{2,12}[-_. ]+(?:[A-Z]\d{2,4}|\d{2,12})|(?:\d{2,4})?[A-Z]{2,12}\d{3,6})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly HashSet<string> SubtitleGenreKeywords = new(
        ["字幕", "中文字幕", "中字", "中文", "简中", "繁中"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CrackedGenreKeywords = new(
        ["破解", "AI破解", "AI-破解", "无码破解", "無碼破解", "去码", "去碼", "restored", "AI-restored", "AI restored"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> UncensoredGenreKeywords = new(
        ["无码", "無碼", "无码流出", "無碼流出", "无修正", "無修正", "步兵"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CensoredGenreKeywords = new(
        ["有码", "有碼", "骑兵", "騎兵"],
        StringComparer.OrdinalIgnoreCase);

    // High-confidence 1:1 objective scraped genre -> existing user custom tag mapping.
    // Never auto-creates new tags, and never touches subjective taste or rating tags.
    internal static readonly IReadOnlyDictionary<string, HashSet<string>> ObjectiveGenreToCustomTagMap =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase) {
            ["白虎"] = new(["白虎", "パイパン", "無毛", "无毛"], StringComparer.OrdinalIgnoreCase),
            ["多人"] = new(["多人", "3P・4P", "3P", "4P", "3P/4P", "乱交", "亂交", "複数プレイ", "ハーレム", "群交"], StringComparer.OrdinalIgnoreCase),
            ["按摩"] = new(["按摩", "マッサージ", "エステ", "オイルマッサージ", "精油按摩", "回春マッサージ"], StringComparer.OrdinalIgnoreCase),
            ["丝袜"] = new(["丝袜", "絲襪", "パンスト", "ストッキング", "タイツ", "ニーハイ", "黒パンスト", "网袜", "網襪"], StringComparer.OrdinalIgnoreCase),
            ["紧身裤"] = new(["紧身裤", "緊身褲", "レギンス", "スパッツ", "瑜伽裤", "瑜伽褲"], StringComparer.OrdinalIgnoreCase),
            ["制服"] = new(["制服", "セーラー服", "女子校生", "OL", "看護師", "ナース", "スチュワーデス", "キャビンアテンダント", "メイド", "女仆", "空姐", "护士", "水手服", "校服"], StringComparer.OrdinalIgnoreCase),
            ["剧情"] = new(["剧情", "劇情", "ドラマ", "ストーリー"], StringComparer.OrdinalIgnoreCase),
            ["自慰"] = new(["自慰", "オナニー", "マスターベーション"], StringComparer.OrdinalIgnoreCase),
            ["强制"] = new(["强制", "強制", "強姦", "レイプ", "陵辱", "監禁", "拘束"], StringComparer.OrdinalIgnoreCase),
            ["国产"] = new(["国产", "國產", "中国", "中國", "麻豆", "果冻", "國產AV"], StringComparer.OrdinalIgnoreCase),
            ["外国"] = new(["外国", "外國", "欧美", "歐美", "洋物", "白人", "黒人"], StringComparer.OrdinalIgnoreCase),
            ["换脸AI"] = new(["换脸", "換臉", "AI换脸", "AI換臉", "DEEPFAKE", "AI换脸"], StringComparer.OrdinalIgnoreCase),
            ["不露脸"] = new(["不露脸", "不露臉", "顔出しNG", "覆面", "マスク"], StringComparer.OrdinalIgnoreCase),
        };

    private static readonly ConcurrentDictionary<string, bool> TableExistsCache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<(string Tag, string Category)> DetectTags(string? filePathOrName, string? parentFolderName = null)
    {
        FileEditionInfo edition = DetectFileEdition(filePathOrName, parentFolderName, isStandardScraped: false);
        var tags = new List<(string Tag, string Category)>();
        if (edition.HasSubtitle) tags.Add((SubtitleTag, SubtitleCategory));
        if (edition.IsUncensored) tags.Add((UncensoredTag, UncensoredCategory));
        if (edition.IsCracked) tags.Add((CrackedTag, CrackedCategory));
        if (edition.IsCensored && !edition.IsUncensored && !edition.IsCracked) tags.Add((CensoredTag, CensoredCategory));
        return tags;
    }

    public static FileEditionInfo DetectFileEdition(
        string? filePathOrName,
        string? parentFolderName = null,
        bool isStandardScraped = false,
        string? movieCode = null,
        IEnumerable<string>? genres = null,
        bool checkSidecarSubtitles = true) =>
        DetectFileEditionCore(filePathOrName, parentFolderName, isStandardScraped, movieCode, genres, checkSidecarSubtitles, directoryCache: null);

    private static FileEditionInfo DetectFileEditionCore(
        string? filePathOrName,
        string? parentFolderName,
        bool isStandardScraped,
        string? movieCode,
        IEnumerable<string>? genres,
        bool checkSidecarSubtitles,
        Dictionary<string, string[]?>? directoryCache)
    {
        bool hasSubtitle = false;
        bool isUncensored = false;
        bool isCracked = false;
        bool isCensored = false;

        void MergeSignal(FileSignals signal)
        {
            hasSubtitle |= signal.HasSubtitle;
            isCracked |= signal.IsCracked;
            isUncensored |= signal.IsUncensored;
            isCensored |= signal.IsCensored;
        }

        string stem = ExtractStem(filePathOrName);
        if (stem.Length > 0)
            MergeSignal(AnalyzeText(stem));

        if (!string.IsNullOrWhiteSpace(parentFolderName)) {
            string folder = parentFolderName.Trim();
            if (folder.Length > 0 && !folder.Equals(stem, StringComparison.OrdinalIgnoreCase))
                MergeSignal(AnalyzeText(folder));
        }

        if (checkSidecarSubtitles && !hasSubtitle && HasSidecarSubtitleFile(filePathOrName, directoryCache))
            hasSubtitle = true;

        bool fileHasOwnEditionSignal = isUncensored || isCracked || isCensored;
        if (genres is not null) {
            foreach (string raw in genres) {
                string genre = raw?.Trim() ?? string.Empty;
                if (genre.Length == 0) continue;
                if (SubtitleGenreKeywords.Contains(genre)) hasSubtitle = true;
                if (!fileHasOwnEditionSignal) {
                    if (CrackedGenreKeywords.Contains(genre)) isCracked = true;
                    else if (UncensoredGenreKeywords.Contains(genre)) isUncensored = true;
                    if (CensoredGenreKeywords.Contains(genre)) isCensored = true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(movieCode) && IntrinsicUncensoredCodePattern.IsMatch(movieCode))
            isUncensored = true;
        else if (!string.IsNullOrWhiteSpace(filePathOrName) && IntrinsicUncensoredCodePattern.IsMatch(filePathOrName))
            isUncensored = true;

        // Within a single file, native uncensored and AI-cracked are mutually exclusive if phrase was only uncensored+cracked;
        // if explicit cracked token hit and no separate native uncensored hit, keep only IsCracked.
        // If explicit censored token hit alongside uncensored/cracked, uncensored/cracked takes precedence.
        if (isStandardScraped && !isUncensored && !isCracked)
            isCensored = true;
        if (isUncensored || isCracked)
            isCensored = false;

        int priority = isUncensored ? 300
            : isCracked ? 200
            : isCensored ? 100
            : 0;
        if (hasSubtitle) priority += 10;

        string? baseEdition = isUncensored ? UncensoredTag
            : isCracked ? CrackedTag
            : isCensored ? CensoredTag
            : null;
        string? editionLabel = baseEdition is null
            ? (hasSubtitle ? SubtitleTag : null)
            : (hasSubtitle ? $"{baseEdition} · {SubtitleTag}" : baseEdition);

        return new(editionLabel, priority, isUncensored, isCracked, hasSubtitle, isCensored);
    }

    private readonly record struct FileSignals(bool HasSubtitle, bool IsUncensored, bool IsCracked, bool IsCensored);

    private static FileSignals AnalyzeText(string text)
    {
        bool hasSubtitle = GlobalSubtitlePattern.IsMatch(text);
        bool isCracked = GlobalCrackedPattern.IsMatch(text);
        string textForUncensored = StripCrackedPhrasesBeforeUncensoredPattern.Replace(text, " ");
        bool isUncensored = GlobalUncensoredPattern.IsMatch(textForUncensored);
        bool isCensored = GlobalCensoredPattern.IsMatch(text);

        string tail = string.Empty;
        MatchCollection codeMatches = CodeSpanPattern.Matches(text);
        if (codeMatches.Count > 0) {
            Match? chosen = null;
            for (int i = codeMatches.Count - 1; i >= 0; i--) {
                Match candidate = codeMatches[i];
                if (CodecSpanNoisePattern.IsMatch(candidate.Value)) continue;
                if (candidate.Index > 0 && text[candidate.Index - 1] == '.') continue;
                chosen = candidate;
                break;
            }
            chosen ??= codeMatches.Cast<Match>().LastOrDefault(m => !CodecSpanNoisePattern.IsMatch(m.Value));
            if (chosen is not null)
                tail = text[(chosen.Index + chosen.Length)..];
        }

        if (tail.Length > 0) {
            int plusIndex = tail.IndexOf('+');
            string asciiTail = plusIndex >= 0 ? tail[..plusIndex] : tail;
            asciiTail = TailCodecStripPattern.Replace(asciiTail, " ");

            if (TailBothUcPattern.IsMatch(asciiTail)) {
                isUncensored = true;
                hasSubtitle = true;
            }
            if (TailSubtitlePattern.IsMatch(asciiTail)) hasSubtitle = true;
            if (TailUncensoredPattern.IsMatch(asciiTail)) isUncensored = true;
            if (TailCrackedPattern.IsMatch(asciiTail)) isCracked = true;
        }

        return new(hasSubtitle, isUncensored, isCracked, isCensored);
    }

    internal static bool HasSidecarSubtitleFile(string? filePath) => HasSidecarSubtitleFile(filePath, null);

    private static bool HasSidecarSubtitleFile(string? filePath, Dictionary<string, string[]?>? directoryCache)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (!filePath.Contains('/') && !filePath.Contains('\\')) return false;
        try {
            string? directory = Path.GetDirectoryName(filePath);
            string stem = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(stem))
                return false;

            string[]? subtitleFiles = null;
            if (directoryCache is not null && directoryCache.TryGetValue(directory, out string[]? cached)) {
                subtitleFiles = cached;
            } else {
                if (!Directory.Exists(directory)) {
                    if (directoryCache is not null) directoryCache[directory] = null;
                    return false;
                }
                subtitleFiles = Directory.EnumerateFiles(directory)
                    .Where(candidate => SubtitleExtensions.Contains(Path.GetExtension(candidate)))
                    .ToArray();
                if (directoryCache is not null) directoryCache[directory] = subtitleFiles;
            }
            if (subtitleFiles is null || subtitleFiles.Length == 0) return false;

            foreach (string candidate in subtitleFiles) {
                string subStem = Path.GetFileNameWithoutExtension(candidate);
                if (subStem.Equals(stem, StringComparison.OrdinalIgnoreCase)) return true;
                if (subStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && subStem.Length > stem.Length) {
                    char next = subStem[stem.Length];
                    if (next is '.' or '-' or '_' or ' ' or '[') return true;
                }
            }
        } catch { /* unreadable/offline storage must never break scan or backfill */ }
        return false;
    }

    public static async Task<int> ApplyForMovieAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        string? primaryFile,
        string? parentFolderName = null,
        CancellationToken cancellationToken = default,
        bool inferStandardScrapedCensored = false) =>
        await ApplyForMovieCoreAsync(connection, transaction, movieId, primaryFile, parentFolderName, cancellationToken, inferStandardScrapedCensored, directoryCache: null);

    private static async Task<int> ApplyForMovieCoreAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        string? primaryFile,
        string? parentFolderName,
        CancellationToken cancellationToken,
        bool inferStandardScrapedCensored,
        Dictionary<string, string[]?>? directoryCache,
        string? mediaStorageRoot = null)
    {
        if (movieId <= 0) return 0;
        if (!await TableExistsAsync(connection, transaction, "Tags", cancellationToken)
            || !await TableExistsAsync(connection, transaction, "MovieTags", cancellationToken))
            return 0;

        bool hasTagCategories = await TableExistsAsync(connection, transaction, "TagCategories", cancellationToken);
        bool hasTagSortCache = await TableExistsAsync(connection, transaction, "TagSortCache", cancellationToken);
        bool hasExclusions = await TableExistsAsync(connection, transaction, "MovieTagExclusions", cancellationToken);
        bool hasMovieGenres = await TableExistsAsync(connection, transaction, "MovieGenres", cancellationToken)
            && await TableExistsAsync(connection, transaction, "Genres", cancellationToken);

        var (movieCode, isScraped, isStandardLibrary) = await ReadMovieScopeAsync(connection, transaction, movieId, cancellationToken);
        var genres = hasMovieGenres
            ? await ReadMovieGenresAsync(connection, transaction, movieId, cancellationToken)
            : Array.Empty<string>();
        var files = await ReadMovieVideoFilesAsync(connection, transaction, movieId, cancellationToken);
        HashSet<long>? cloudSubtitleFileIds = files.Any(f => f.IsCloudStorage)
            ? await ReadCloudSubtitleMediaFileIdsAsync(connection, transaction, movieId, cancellationToken)
            : null;

        bool anySubtitle = false;
        bool anyUncensored = false;
        bool anyCracked = false;
        bool anyExplicitCensored = false;

        if (files.Count > 0) {
            foreach (var file in files) {
                string pathOrName = string.IsNullOrWhiteSpace(file.FilePath) ? file.FileName : file.FilePath;
                string? folder = ExtractDedicatedFolderHint(file.FilePath) ?? parentFolderName;
                FileEditionInfo ed = DetectFileEditionCore(pathOrName, folder, isStandardScraped: false, movieCode, genres,
                    checkSidecarSubtitles: !file.IsCloudStorage, directoryCache);
                bool hasCloudSub = file.IsCloudStorage && cloudSubtitleFileIds is not null && cloudSubtitleFileIds.Contains(file.Id);
                anySubtitle |= ed.HasSubtitle || hasCloudSub;
                anyUncensored |= ed.IsUncensored;
                anyCracked |= ed.IsCracked;
                anyExplicitCensored |= ed.IsCensored;
            }
        } else if (!string.IsNullOrWhiteSpace(primaryFile)) {
            FileEditionInfo ed = DetectFileEditionCore(primaryFile, parentFolderName, isStandardScraped: false, movieCode, genres, checkSidecarSubtitles: true, directoryCache);
            anySubtitle |= ed.HasSubtitle;
            anyUncensored |= ed.IsUncensored;
            anyCracked |= ed.IsCracked;
            anyExplicitCensored |= ed.IsCensored;
        }

        // Check existing movie tags so we do not add "有码" if user/backfill already marked 无码 or AI-破解.
        HashSet<string> existingTagNames = await ReadExistingTagNamesAsync(connection, transaction, movieId, cancellationToken);
        bool movieHasUncensoredOrCracked = anyUncensored || anyCracked
            || existingTagNames.Contains(UncensoredTag)
            || existingTagNames.Contains(CrackedTag)
            || existingTagNames.Contains("破解无码");

        bool movieIsCensored = !movieHasUncensoredOrCracked && (
            anyExplicitCensored
            || (inferStandardScrapedCensored && isStandardLibrary && isScraped
                && !string.IsNullOrWhiteSpace(movieCode)
                && !IntrinsicUncensoredCodePattern.IsMatch(movieCode)));

        var detected = new List<(string Tag, string Category)>(4);
        if (!anySubtitle)
        {
            string? resolvedRoot = mediaStorageRoot ?? await ReadMediaStorageRootAsync(connection, transaction, cancellationToken);
            if (HasManagedSubtitleFile(resolvedRoot, movieId, movieCode))
                anySubtitle = true;
        }
        if (anySubtitle) detected.Add((SubtitleTag, SubtitleCategory));
        if (anyUncensored) detected.Add((UncensoredTag, UncensoredCategory));
        if (anyCracked) detected.Add((CrackedTag, CrackedCategory));
        if (movieIsCensored) detected.Add((CensoredTag, CensoredCategory));

        // Collect existing tagIds to assign: created/upgraded edition tags + objective existing custom tags.
        var excludedTagIds = hasExclusions
            ? await ReadExcludedTagIdsAsync(connection, transaction, movieId, cancellationToken)
            : [];

        string at = DateTimeOffset.UtcNow.ToString("O");
        int inserted = 0;
        var touchedTagIds = new List<long>(detected.Count + 4);

        foreach ((string tagName, string categoryName) in detected) {
            if (RatingTagNames.Contains(tagName) || StatusBadgeTagNames.Contains(tagName)) continue;
            long? categoryId = hasTagCategories
                ? await EnsureCategoryAsync(connection, transaction, categoryName, at, cancellationToken)
                : null;
            long tagId = await EnsureCustomTagAsync(connection, transaction, tagName, categoryId, at, cancellationToken);
            if (excludedTagIds.Contains(tagId)) continue;
            int affected = await ExecuteNonQueryAsync(connection, transaction,
                "INSERT OR IGNORE INTO MovieTags(MovieId,TagId,CreatedAt) VALUES($movie,$tag,$at)",
                cancellationToken, ("$movie", movieId), ("$tag", tagId), ("$at", at));
            if (affected > 0) {
                inserted += affected;
                touchedTagIds.Add(tagId);
            }
        }

        if (hasTagSortCache && touchedTagIds.Count > 0) {
            foreach (long tagId in touchedTagIds.Distinct()) {
                await ExecuteNonQueryAsync(connection, transaction,
                    "DELETE FROM TagSortCache WHERE TagId=$tag",
                    cancellationToken, ("$tag", tagId));
            }
        }

        return inserted;
    }

    /// <summary>Reconciles MediaFiles.Edition and chooses the highest-priority primary edition
    /// (无码 > AI-破解 > 有码, subtitle tie-breaker) unless locked by MovieManualEdits.</summary>
    public static async Task<bool> ReconcileMovieEditionsAndPrimaryAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        CancellationToken cancellationToken = default) =>
        await ReconcileMovieEditionsAndPrimaryCoreAsync(connection, transaction, movieId, cancellationToken, directoryCache: null);

    private static async Task<bool> ReconcileMovieEditionsAndPrimaryCoreAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        long movieId,
        CancellationToken cancellationToken,
        Dictionary<string, string[]?>? directoryCache)
    {
        if (movieId <= 0) return false;
        if (!await ColumnExistsAsync(connection, transaction, "MediaFiles", "Edition", cancellationToken)) return false;

        var (movieCode, isScraped, isStandardLibrary) = await ReadMovieScopeAsync(connection, transaction, movieId, cancellationToken);
        if (!isStandardLibrary) {
            // Local/Folder libraries can still record explicit Edition labels without altering primary order rules.
            isScraped = false;
        }
        bool hasMovieGenres = await TableExistsAsync(connection, transaction, "MovieGenres", cancellationToken)
            && await TableExistsAsync(connection, transaction, "Genres", cancellationToken);
        var genres = hasMovieGenres
            ? await ReadMovieGenresAsync(connection, transaction, movieId, cancellationToken)
            : Array.Empty<string>();
        var files = await ReadMovieVideoFilesAsync(connection, transaction, movieId, cancellationToken);
        if (files.Count == 0) return false;

        string at = DateTimeOffset.UtcNow.ToString("O");
        bool changed = false;
        foreach (var file in files) {
            string pathOrName = string.IsNullOrWhiteSpace(file.FilePath) ? file.FileName : file.FilePath;
            string? folder = ExtractDedicatedFolderHint(file.FilePath);
            FileEditionInfo ed = DetectFileEditionCore(pathOrName, folder, isScraped && isStandardLibrary, movieCode, genres,
                checkSidecarSubtitles: !file.IsCloudStorage, directoryCache);
            if (!string.Equals(file.Edition ?? string.Empty, ed.EditionLabel ?? string.Empty, StringComparison.Ordinal)) {
                await ExecuteNonQueryAsync(connection, transaction,
                    "UPDATE MediaFiles SET Edition=$ed, UpdatedAt=$at WHERE Id=$id",
                    cancellationToken, ("$ed", ed.EditionLabel), ("$at", at), ("$id", file.Id));
                changed = true;
            }
        }

        // Preserve whichever valid file is already primary (first-imported wins unless user manually changes it).
        // Only elect the earliest registered valid file when no valid primary currently exists.
        if (files.Count > 0 && !files.Any(f => f.IsPrimary)) {
            MovieVideoFile earliest = files
                .OrderBy(f => string.IsNullOrEmpty(f.CreatedAt) ? "9999" : f.CreatedAt, StringComparer.Ordinal)
                .ThenBy(f => f.Id)
                .First();
            await ExecuteNonQueryAsync(connection, transaction,
                "UPDATE MediaFiles SET IsPrimary=CASE WHEN Id=$id THEN 1 ELSE 0 END, UpdatedAt=$at WHERE MovieId=$movie AND MediaType='Video'",
                cancellationToken, ("$id", earliest.Id), ("$at", at), ("$movie", movieId));
            changed = true;
        }
        return changed;
    }

    public static async Task<FilenameSuffixBackfillResult> BackfillAllMoviesAsync(
        string databasePath,
        long? libraryId = null,
        CancellationToken cancellationToken = default,
        bool background = false)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        if (background)
            await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadWrite, cancellationToken);
        else
            await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadWrite, cancellationToken);

        int mergedCategories = await ReconcileLegacyMosaicCategoriesAsync(connection, cancellationToken);

        var movieIds = new List<long>();
        await using (SqliteCommand read = connection.CreateCommand()) {
            read.CommandText = """
                SELECT DISTINCT f.MovieId
                  FROM MediaFiles f
                  JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.MediaType='Video'
                   AND f.MovieId IS NOT NULL
                   AND COALESCE(f.ExistsState,'')<>'Missing'
                   AND l.IsEnabled=1
                   AND ($library IS NULL OR f.LibraryId=$library)
                 ORDER BY f.MovieId
                """;
            read.Parameters.AddWithValueSafe("$library", libraryId.HasValue ? libraryId.Value : DBNull.Value);
            await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (!reader.IsDBNull(0)) movieIds.Add(reader.GetInt64(0));
        }

        int checkedMovies = 0;
        int updatedMovies = 0;
        int tagsAdded = 0;
        int editionChanges = 0;
        var directoryCache = new Dictionary<string, string[]?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? mediaStorageRoot = await ReadMediaStorageRootAsync(connection, null, cancellationToken);

        foreach (long movieId in movieIds) {
            cancellationToken.ThrowIfCancellationRequested();
            if (background) {
                await SqlitePriority.WaitForBackgroundTurnAsync(cancellationToken);
                if (checkedMovies > 0 && checkedMovies % 32 == 0)
                    await Task.Yield();
            }
            checkedMovies++;

            (bool editionUpdated, int movieAdded) = await SqliteBusyRetry.ExecuteAsync(async ct => {
                await using var tx = await connection.BeginTransactionAsync(ct);
                bool ed = await ReconcileMovieEditionsAndPrimaryCoreAsync(connection, tx, movieId, ct, directoryCache);
                int added = await ApplyForMovieCoreAsync(connection, tx, movieId, null, null, ct, inferStandardScrapedCensored: true, directoryCache, mediaStorageRoot);
                await tx.CommitAsync(ct);
                return (ed, added);
            }, cancellationToken, maxAttempts: 4);

            if (editionUpdated) editionChanges++;
            if (movieAdded > 0 || editionUpdated) updatedMovies++;
            tagsAdded += movieAdded;
        }

        if (tagsAdded > 0 || mergedCategories > 0 || editionChanges > 0) {
            LibraryCacheVersion.BumpMetadata(databasePath);
            SmartOrganizationReader.Invalidate(databasePath);
        }

        return new(
            checkedMovies,
            updatedMovies,
            tagsAdded,
            mergedCategories,
            $"已检查 {checkedMovies} 部影片，为 {updatedMovies} 部影片补打 {tagsAdded} 个自定义标签"
            + (editionChanges > 0 ? $"（更新 {editionChanges} 部版本标识）" : string.Empty)
            + (mergedCategories > 0 ? $"，并合并 {mergedCategories} 个重复分类。" : "。"));
    }

    private static bool HasManagedSubtitleFile(string? mediaStorageRoot, long movieId, string? movieCode)
    {
        if (string.IsNullOrWhiteSpace(mediaStorageRoot) || movieId <= 0) return false;
        try
        {
            string primaryFolder = SafeMovieStorageSegment(MetadataNamingPolicy.NormalizeMovieNumber(movieCode, movieId));
            string[] candidates =
            [
                Path.Combine(mediaStorageRoot, primaryFolder),
                Path.Combine(mediaStorageRoot, primaryFolder, "subtitles"),
                Path.Combine(mediaStorageRoot, $"MOVIE-{movieId}"),
                Path.Combine(mediaStorageRoot, $"MOVIE-{movieId}", "subtitles"),
            ];
            foreach (string dir in candidates.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                if (!Directory.Exists(dir)) continue;
                foreach (FileInfo file in new DirectoryInfo(dir).EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null) continue;
                    if (SubtitleExtensions.Contains(file.Extension)) return true;
                }
            }
        }
        catch { /* unreadable storage must never break scan or backfill */ }
        return false;
    }

    private static string SafeMovieStorageSegment(string value)
    {
        string clean = string.Concat((value ?? string.Empty).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
        while (clean.EndsWith('.') || clean.EndsWith(' ')) clean = clean[..^1];
        return string.IsNullOrWhiteSpace(clean) ? "unknown" : clean;
    }

    private static async Task<string?> ReadMediaStorageRootAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        CancellationToken token)
    {
        string? envOverride = Environment.GetEnvironmentVariable("LMM_IMAGE_ROOT");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            try { return Path.GetFullPath(envOverride.Trim()); }
            catch { }
        }
        try
        {
            if (await TableExistsAsync(connection, transaction, "AppSettings", token))
            {
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.Transaction = transaction as SqliteTransaction;
                cmd.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key='mediaStorage.rootPath' LIMIT 1";
                object? raw = await cmd.ExecuteScalarAsync(token);
                if (raw is string rawJson && !string.IsNullOrWhiteSpace(rawJson))
                {
                    string? parsed = System.Text.Json.JsonSerializer.Deserialize<string>(rawJson);
                    if (!string.IsNullOrWhiteSpace(parsed)) return parsed;
                }
            }
        }
        catch { }
        string? dbPath = string.IsNullOrWhiteSpace(connection.DataSource) ? null : connection.DataSource;
        return SettingsDefaults.MediaStorageForEnvironment(AppContext.BaseDirectory, dbPath).RootPath;
    }

    private sealed record MovieVideoFile(long Id, string FilePath, string FileName, int? PartIndex, string? Edition, bool IsPrimary, string CreatedAt = "", bool IsCloudStorage = false);

    private static async Task<(string? Code, bool IsScraped, bool IsStandardLibrary)> ReadMovieScopeAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, CancellationToken token)
    {
        bool hasLibType = await ColumnExistsAsync(c, tx, "Libraries", "LibraryType", token);
        bool hasIsFolder = await ColumnExistsAsync(c, tx, "Libraries", "IsFolder", token);
        string libTypeExpr = hasLibType ? "COALESCE(l.LibraryType,'Standard')" : "'Standard'";
        string folderExpr = hasIsFolder ? "COALESCE(l.IsFolder,0)" : "0";
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = $"""
            SELECT m.Code, COALESCE(m.IsScraped,0), {libTypeExpr}, {folderExpr}
              FROM Movies m
              LEFT JOIN MediaFiles f ON f.MovieId=m.Id AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
             WHERE m.Id=$id
             ORDER BY f.IsPrimary DESC, f.Id
             LIMIT 1
            """;
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return (null, false, false);
        string? code = r.IsDBNull(0) ? null : r.GetString(0);
        bool scraped = r.GetInt64(1) != 0;
        string libType = r.GetString(2);
        bool isFolder = r.GetInt64(3) != 0;
        bool isStandard = !isFolder && libType.Equals("Standard", StringComparison.OrdinalIgnoreCase);
        return (code, scraped, isStandard);
    }

    private static async Task<IReadOnlyList<string>> ReadMovieGenresAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, CancellationToken token)
    {
        var list = new List<string>();
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = "SELECT g.Name FROM MovieGenres mg JOIN Genres g ON g.Id=mg.GenreId WHERE mg.MovieId=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) if (!r.IsDBNull(0)) list.Add(r.GetString(0));
        return list;
    }

    private static async Task<List<MovieVideoFile>> ReadMovieVideoFilesAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, CancellationToken token)
    {
        bool hasPartIndex = await ColumnExistsAsync(c, tx, "MediaFiles", "PartIndex", token);
        bool hasEdition = await ColumnExistsAsync(c, tx, "MediaFiles", "Edition", token);
        bool hasStorageType = await TableExistsAsync(c, tx, "Libraries", token)
            && await ColumnExistsAsync(c, tx, "Libraries", "StorageType", token);
        string partExpr = hasPartIndex ? "f.PartIndex" : "NULL";
        string editionExpr = hasEdition ? "f.Edition" : "NULL";
        string storageExpr = hasStorageType ? "COALESCE(l.StorageType,'local')" : "'local'";
        string joinLibraries = hasStorageType ? "LEFT JOIN Libraries l ON l.Id=f.LibraryId" : "";
        var files = new List<MovieVideoFile>();
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = $"""
            SELECT f.Id, COALESCE(f.FilePath,''), COALESCE(f.FileName,''), {partExpr}, {editionExpr}, COALESCE(f.IsPrimary,0), COALESCE(f.CreatedAt,''), {storageExpr}
              FROM MediaFiles f
              {joinLibraries}
             WHERE f.MovieId=$id AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing'
             ORDER BY f.IsPrimary DESC, f.Id
            """;
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) {
            string storage = r.IsDBNull(7) ? "local" : r.GetString(7);
            bool isCloud = storage.Equals("cloud_mount", StringComparison.OrdinalIgnoreCase)
                || storage.Equals("remote_cloud", StringComparison.OrdinalIgnoreCase);
            files.Add(new(
                r.GetInt64(0),
                r.GetString(1),
                r.GetString(2),
                r.IsDBNull(3) ? null : Convert.ToInt32(r.GetInt64(3)),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.GetInt64(5) == 1,
                r.GetString(6),
                isCloud));
        }
        return files;
    }

    private static async Task<HashSet<long>> ReadCloudSubtitleMediaFileIdsAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, CancellationToken token)
    {
        var ids = new HashSet<long>();
        if (!await TableExistsAsync(c, tx, "CloudSubtitleFiles", token))
            return ids;
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = "SELECT DISTINCT MediaFileId FROM CloudSubtitleFiles WHERE MovieId=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) {
            if (!r.IsDBNull(0)) ids.Add(r.GetInt64(0));
        }
        return ids;
    }

    private static async Task<HashSet<string>> ReadExistingTagNamesAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = "SELECT t.Name FROM MovieTags mt JOIN Tags t ON t.Id=mt.TagId WHERE mt.MovieId=$id";
        cmd.Parameters.AddWithValueSafe("$id", movieId);
        await using SqliteDataReader r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) if (!r.IsDBNull(0)) names.Add(r.GetString(0).Trim());
        return names;
    }

    private static Task<HashSet<long>> ReadExcludedTagIdsAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, CancellationToken token) =>
        MovieManualEditLocks.ReadExcludedTagIdsAsync(c, tx, movieId, token);

    private static async Task<bool> IsFieldManuallyLockedAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, long movieId, string fieldName, CancellationToken token)
    {
        HashSet<string> locked = await MovieManualEditLocks.ReadLockedFieldsAsync(c, tx, movieId, token);
        return MovieManualEditLocks.IsLocked(locked, fieldName);
    }

    internal static async Task<int> ReconcileLegacyMosaicCategoriesAsync(string databasePath, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath)) return 0;
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadWrite, token);
        return await ReconcileLegacyMosaicCategoriesAsync(connection, token);
    }

    internal static async Task<int> ReconcileLegacyMosaicCategoriesAsync(SqliteConnection connection, CancellationToken token)
    {
        if (!await TableExistsAsync(connection, null, "TagCategories", token)) return 0;
        var legacyIds = new List<long>();
        await using (SqliteCommand q = connection.CreateCommand()) {
            q.CommandText = """
                SELECT Id
                  FROM TagCategories
                 WHERE Name IN ('骑兵 / 步兵','骑兵/步兵')
                    OR NormalizedName IN ('骑兵 / 步兵','骑兵/步兵')
                 ORDER BY CASE WHEN Name='骑兵 / 步兵' THEN 0 ELSE 1 END, SortOrder, Id
                """;
            await using SqliteDataReader r = await q.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) legacyIds.Add(r.GetInt64(0));
        }
        if (legacyIds.Count == 0) return 0;

        long existingMosaicId = await ScalarLongAsync(connection, null,
            "SELECT COALESCE(MAX(Id),0) FROM TagCategories WHERE NormalizedName='马赛克' COLLATE NOCASE OR Name='马赛克' COLLATE NOCASE", token);
        string at = DateTimeOffset.UtcNow.ToString("O");

        await using var tx = await connection.BeginTransactionAsync(token);
        long targetId = existingMosaicId > 0 ? existingMosaicId : legacyIds[0];
        if (existingMosaicId <= 0) {
            await ExecuteNonQueryAsync(connection, tx,
                "UPDATE TagCategories SET Name='马赛克', NormalizedName='马赛克', UpdatedAt=$at WHERE Id=$target",
                token, ("$at", at), ("$target", targetId));
        }

        foreach (long legacyId in legacyIds) {
            if (legacyId == targetId) continue;
            await ExecuteNonQueryAsync(connection, tx,
                "UPDATE Tags SET CategoryId=$target, UpdatedAt=$at WHERE CategoryId=$legacy",
                token, ("$target", targetId), ("$at", at), ("$legacy", legacyId));
            await ExecuteNonQueryAsync(connection, tx,
                "DELETE FROM TagCategories WHERE Id=$legacy",
                token, ("$legacy", legacyId));
        }
        await tx.CommitAsync(token);
        return legacyIds.Count;
    }

    private static async Task<long> EnsureCategoryAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, string categoryName, string at, CancellationToken token)
    {
        string normalized = Normalize(categoryName);
        string compact = Regex.Replace(normalized, @"\s+", "");
        long existing = await ScalarLongAsync(c, tx,
            "SELECT COALESCE(MAX(Id),0) FROM TagCategories WHERE NormalizedName=$name COLLATE NOCASE OR replace(NormalizedName,' ','')=$compact COLLATE NOCASE",
            token, ("$name", normalized), ("$compact", compact));
        if (existing > 0) return existing;
        return await ScalarLongAsync(c, tx,
            "INSERT INTO TagCategories(Name,NormalizedName,SortOrder,IsSystem,CreatedAt,UpdatedAt) VALUES($name,$normalized,COALESCE((SELECT MAX(SortOrder)+1 FROM TagCategories),0),0,$at,$at); SELECT last_insert_rowid();",
            token, ("$name", categoryName), ("$normalized", normalized), ("$at", at));
    }

    private static async Task<long> EnsureCustomTagAsync(
        SqliteConnection c, System.Data.Common.DbTransaction? tx, string tagName, long? categoryId, string at, CancellationToken token)
    {
        bool hasCategoryColumn = categoryId.HasValue && await ColumnExistsAsync(c, tx, "Tags", "CategoryId", token);
        string normalized = Normalize(tagName);
        await using (SqliteCommand check = c.CreateCommand()) {
            check.Transaction = tx as SqliteTransaction;
            check.CommandText = hasCategoryColumn
                ? "SELECT Id, COALESCE(Source,''), CategoryId FROM Tags WHERE NormalizedName=$name COLLATE NOCASE OR Name=$raw COLLATE NOCASE ORDER BY CASE WHEN Source IN ('User','LegacyLabel') THEN 0 ELSE 1 END, Id LIMIT 1"
                : "SELECT Id, COALESCE(Source,''), NULL FROM Tags WHERE NormalizedName=$name COLLATE NOCASE OR Name=$raw COLLATE NOCASE ORDER BY CASE WHEN Source IN ('User','LegacyLabel') THEN 0 ELSE 1 END, Id LIMIT 1";
            check.Parameters.AddWithValueSafe("$name", normalized);
            check.Parameters.AddWithValueSafe("$raw", tagName);
            await using SqliteDataReader reader = await check.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) {
                long id = reader.GetInt64(0);
                string source = reader.GetString(1);
                bool missingCategory = hasCategoryColumn && reader.IsDBNull(2);
                await reader.DisposeAsync();
                if (!source.Equals("User", StringComparison.OrdinalIgnoreCase) && !source.Equals("LegacyLabel", StringComparison.OrdinalIgnoreCase)) {
                    if (hasCategoryColumn) {
                        await ExecuteNonQueryAsync(c, tx,
                            "UPDATE Tags SET Source='User', CategoryId=COALESCE(CategoryId,$category), UpdatedAt=$at WHERE Id=$id",
                            token, ("$category", categoryId!.Value), ("$at", at), ("$id", id));
                    } else {
                        await ExecuteNonQueryAsync(c, tx,
                            "UPDATE Tags SET Source='User', UpdatedAt=$at WHERE Id=$id",
                            token, ("$at", at), ("$id", id));
                    }
                } else if (missingCategory) {
                    await ExecuteNonQueryAsync(c, tx,
                        "UPDATE Tags SET CategoryId=$category, UpdatedAt=$at WHERE Id=$id",
                        token, ("$category", categoryId!.Value), ("$at", at), ("$id", id));
                }
                return id;
            }
        }
        return hasCategoryColumn
            ? await ScalarLongAsync(c, tx,
                "INSERT INTO Tags(Name,NormalizedName,Source,CategoryId,CreatedAt,UpdatedAt) VALUES($name,$normalized,'User',$category,$at,$at); SELECT last_insert_rowid();",
                token, ("$name", tagName), ("$normalized", normalized),
                ("$category", categoryId!.Value), ("$at", at))
            : await ScalarLongAsync(c, tx,
                "INSERT INTO Tags(Name,NormalizedName,Source,CreatedAt,UpdatedAt) VALUES($name,$normalized,'User',$at,$at); SELECT last_insert_rowid();",
                token, ("$name", tagName), ("$normalized", normalized), ("$at", at));
    }

    internal static string? ExtractDedicatedFolderHint(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        string normalized = filePath.Replace('\\', '/').TrimEnd('/');
        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash <= 0) return null;
        string parentPath = normalized[..lastSlash];
        int prevSlash = parentPath.LastIndexOf('/');
        string folderName = prevSlash >= 0 ? parentPath[(prevSlash + 1)..] : parentPath;
        if (string.IsNullOrWhiteSpace(folderName) || folderName.StartsWith("media-roots", StringComparison.OrdinalIgnoreCase))
            return null;
        if (GlobalSubtitlePattern.IsMatch(folderName) || GlobalUncensoredPattern.IsMatch(folderName)
            || GlobalCrackedPattern.IsMatch(folderName) || GlobalCensoredPattern.IsMatch(folderName)
            || CodeSpanPattern.IsMatch(folderName))
            return folderName;
        return null;
    }

    private static string ExtractStem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : MediaFileExtensions.StripKnownExtension(value);

    private static string Normalize(string value) =>
        string.Join(' ', (value ?? string.Empty).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static async Task<bool> TableExistsAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string table, CancellationToken token)
    {
        string key = $"{c.DataSource}|{table}";
        if (TableExistsCache.TryGetValue(key, out bool cached) && cached) return true;
        bool exists = await SqlitePriority.TableExistsAsync(c, table, token, tx as SqliteTransaction);
        if (exists) TableExistsCache[key] = true;
        return exists;
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string table, string column, CancellationToken token)
    {
        string key = $"{c.DataSource}|{table}.{column}";
        if (TableExistsCache.TryGetValue(key, out bool cached) && cached) return true;
        bool exists = await SqlitePriority.ColumnExistsAsync(c, table, column, token, tx as SqliteTransaction);
        if (exists) TableExistsCache[key] = true;
        return exists;
    }

    private static async Task<int> ExecuteNonQueryAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, CancellationToken token, params (string, object?)[] parameters)
    {
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = sql;
        foreach ((string k, object? v) in parameters) cmd.Parameters.AddWithValueSafe(k, v ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection c, System.Data.Common.DbTransaction? tx, string sql, CancellationToken token, params (string, object?)[] parameters)
    {
        await using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx as SqliteTransaction;
        cmd.CommandText = sql;
        foreach ((string k, object? v) in parameters) cmd.Parameters.AddWithValueSafe(k, v ?? DBNull.Value);
        object? raw = await cmd.ExecuteScalarAsync(token);
        return raw is null or DBNull ? 0L : Convert.ToInt64(raw);
    }
}
