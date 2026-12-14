using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Single source of truth for:
/// 1) Splitting parenthetical actor names such as "渚あいか（渚あいり）" / "神木彩（月雲よる）" into clean query terms;
/// 2) Detecting obvious web UI garbage strings scraped as actor names (e.g. "▼すべて表示する");
/// 3) Detecting amateur-video character persona descriptions (e.g. "さつきさん 27歳 結婚5年目 専業主婦")
///    so batch profile enrichment does not waste network calls on non-person labels.
/// </summary>
internal static class ActorNameSanitizer
{
    private static readonly Regex ParentheticalSegmentRegex = new(
        @"[（(]\s*([^（）()]+?)\s*[）)]",
        RegexOptions.Compiled);

    private static readonly Regex AliasSplitRegex = new(
        @"[,，/／、;；]+",
        RegexOptions.Compiled);

    private static readonly HashSet<string> ExactDirtyUiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "すべて表示する", "すべて表示", "全て表示する", "全て表示", "もっと見る", "続きを読む",
        "閉じる", "折りたたむ", "一覧を見る", "詳細を見る", "出演者", "出演", "女優", "女優名",
        "キャスト", "スタッフ", "不明", "未知", "なし", "無し", "無名", "その他", "他",
        "unknown", "n/a", "na", "none", "null", "untitled", "-", "--", "---", "?", "？",
    };

    private static readonly Regex DirtyUiPatternRegex = new(
        @"^(?:[▼▲▶▷►▸▽△]+|(?:他|ほか)\s*\d+\s*名$|すべて表示|もっと見る)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AmateurPersonaRegex = new(
        @"(?:\d{2}\s*(?:歳|才|さい)|結婚\s*\d+\s*年目|専業主婦|看護師|バーテンダー|アパレル会社|雑誌編集|動物調教師|専門学生|古書店員|美容師|現●J●|超絶.*カップ|清純系な|清純可憐な|(?:^|\s)OL$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsDirtyUiActorName(string? value)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0) return false;
        if (DirtyUiPatternRegex.IsMatch(trimmed)) return true;
        string stripped = trimmed.TrimStart('▼', '▲', '▶', '▷', '►', '▸', '▽', '△', '・', '•', ' ');
        return ExactDirtyUiNames.Contains(stripped);
    }

    public static bool IsAmateurPersonaName(string? value)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0) return false;
        return AmateurPersonaRegex.IsMatch(trimmed);
    }

    public static bool IsMaleGenderValue(object? raw)
    {
        if (raw is null or DBNull) return false;
        if (raw is int i) return i == 1;
        if (raw is long l) return l == 1;
        string text = Convert.ToString(raw)?.Trim() ?? "";
        return text is "1"
            || text.Equals("Male", StringComparison.OrdinalIgnoreCase)
            || text.Equals("M", StringComparison.OrdinalIgnoreCase)
            || text.Equals("男", StringComparison.OrdinalIgnoreCase)
            || text.Equals("男性", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Expands a primary actor name (possibly containing parenthetical aliases like "渚あいか（渚あいり）")
    /// and existing aliases into clean deduplicated search terms in priority order:
    /// outer main name -> inner parenthetical alias(es) -> explicit aliases -> raw name fallback.
    /// </summary>
    public static IReadOnlyList<string> ExpandQueryNames(string name, IReadOnlyList<string>? aliases = null)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddClean(string? candidate)
        {
            string trimmed = (candidate ?? "").Trim();
            if (trimmed.Length == 0) return;
            if (seen.Add(trimmed))
                ordered.Add(trimmed);
        }

        void ExpandSingle(string? raw)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0) return;

            MatchCollection matches = ParentheticalSegmentRegex.Matches(trimmed);
            if (matches.Count > 0)
            {
                string outer = ParentheticalSegmentRegex.Replace(trimmed, " ");
                outer = Regex.Replace(outer, @"\s+", " ").Trim();
                AddClean(outer);

                foreach (Match match in matches)
                {
                    string inner = match.Groups[1].Value.Trim();
                    foreach (string part in AliasSplitRegex.Split(inner))
                        AddClean(part);
                }
            }

            AddClean(trimmed);
        }

        ExpandSingle(name);
        if (aliases is not null)
        {
            foreach (string alias in aliases)
                ExpandSingle(alias);
        }

        return ordered;
    }
}
