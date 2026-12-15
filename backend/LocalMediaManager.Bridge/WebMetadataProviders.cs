using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

internal static class ProviderParsing
{
    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex AnchorLinks = new(@"<a[^>]*href=[""']([^""']+)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Digits = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex HeadingH1 = new(@"<h1[^>]*>([\s\S]*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HeadingTitle = new(@"<title[^>]*>([\s\S]*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BlockedPattern = new("captcha|cf-chl|cloudflare|turnstile|年齢認証|age.?check|sign.?in|login|not-available-in-your-region|This content is not available in your region", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Code = new(@"(?<![A-Z0-9])([A-Z]{2,10})[-_\s]?(\d{2,7})(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static string NormalizeCode(string value) { string decoded = WebUtility.HtmlDecode(value) ?? ""; if (JavBusCode.TryParseUncensoredDateCode(decoded, out _, out _, out _, out _)) return JavBusCode.NormalizePreservingUncensoredSeparator(decoded); Match match = Code.Match(decoded.ToUpperInvariant()); return match.Success ? $"{match.Groups[1].Value}-{match.Groups[2].Value}" : decoded.Trim().ToUpperInvariant().Replace('_', '-'); }
    public static string Comparable(string value) => JavBusCode.ComparableKeyPreservingUncensoredSeparator(NormalizeCode(value));
    public static string? FindCode(string value) => Code.Match(Text(value)) is { Success: true } match ? NormalizeCode(match.Value) : null;
    public static string Text(string value) => Whitespace.Replace(WebUtility.HtmlDecode(Tags.Replace(value ?? "", " ")), " ").Trim();
    public static string? Meta(string html, string key) => Match(html, $@"<meta[^>]*(?:property|name)=[""']{Regex.Escape(key)}[""'][^>]*content=[""']([^""']+)[""']");
    public static string? Heading(string html) => Text(Match(html, HeadingH1) ?? Match(html, HeadingTitle) ?? "") is { Length: > 0 } value ? value : null;
    public static string? Labeled(string html, params string[] labels)
    {
        foreach (string label in labels) {
            string? value = Match(html, $@"(?:<[^>]+>\s*)?{Regex.Escape(label)}\s*[:：]?\s*(?:</[^>]+>\s*)*(?:<[^>]+>)*([^<\r\n]+)");
            value = Text(value ?? "");
            if (value.Length > 0) return value;
        }
        return null;
    }
    public static IReadOnlyList<string> Links(string html, params string[] fragments) =>
        AnchorLinks.Matches(html)
            .Where(match => fragments.Any(fragment => match.Groups[1].Value.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
            .Select(match => Text(match.Groups[2].Value)).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public static string? ClassText(string html, string className) => Text(Match(html, $@"class=[""'][^""']*{Regex.Escape(className)}[^""']*[""'][^>]*>([\s\S]*?)</") ?? "") is { Length: > 0 } value ? value : null;
    public static string? AttributeOrText(string html, string attribute) => Match(html, $@"{attribute}=[""']([^""']+)[""']") is { Length: > 0 } value ? Text(value) : Text(html);
    public static string? Absolute(string? value, Uri baseUri) => string.IsNullOrWhiteSpace(value) ? null : Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri.ToString() : new Uri(baseUri, WebUtility.HtmlDecode(value)).ToString();
    public static int? Minutes(string? value) => Digits.Match(value ?? "") is { Success: true } match && int.TryParse(match.Value, out int minutes) ? minutes * 60 : null;
    public static string? Date(string? value) => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date) && date.Year > 1900 ? date.ToString("yyyy-MM-dd") : null;
    public static bool Useful(ProviderMetadata value) => ProviderMetadataEvidence.HasUsefulMetadata(value);
    public static bool LooksBlocked(string html) => BlockedPattern.IsMatch(html);
    public static string StatusMessage(string provider, HttpStatusCode status) => status switch {
        HttpStatusCode.Forbidden => $"{provider} 请求被拒绝，请检查 Cookie、代理或地区网络。",
        (HttpStatusCode)429 => $"{provider} 请求过于频繁，请稍后重试。",
        HttpStatusCode.NotFound => $"{provider} 未找到结果。",
        _ => $"{provider} 请求失败：HTTP {(int)status}。",
    };
    private static string? Match(string input, Regex regex) => regex.Match(input) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : null;
    private static string? Match(string input, string pattern) => Regex.Match(input, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : null;
}
