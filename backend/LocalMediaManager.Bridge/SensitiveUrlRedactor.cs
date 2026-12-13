using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

/// <summary>Redacts bearer/signature values before logs or diagnostic text leave the process.</summary>
public static partial class SensitiveUrlRedactor
{
    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        string redacted = QueryParameterRegex().Replace(value, match =>
            $"{match.Groups[1].Value}***");
        redacted = JsonValueRegex().Replace(redacted, match =>
            $"{match.Groups[1].Value}\"***\"");
        return redacted;
    }

    [GeneratedRegex(@"(?i)([?&](?:token|sign|signature|sig|auth|key|access_token|ticket|alist_ts|raw_url|X-Amz-[^=&]+)=)[^&\s""'<>]+")]
    private static partial Regex QueryParameterRegex();

    [GeneratedRegex("(?i)(\"(?:token|sign|signature|sig|auth|key|access_token|ticket|alist_ts|raw_url|X-Amz-[^\"]+)\"\\s*:\\s*)\"[^\"]*\"")]
    private static partial Regex JsonValueRegex();
}
