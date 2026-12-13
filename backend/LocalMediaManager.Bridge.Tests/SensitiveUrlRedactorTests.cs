using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class SensitiveUrlRedactorTests
{
    [Fact]
    public void RedactsSignedQueryAndJsonValues()
    {
        string input = """failed https://cdn/x?sign=sig&X-Amz-Credential=cred&ticket=tick&name=ok raw_url=https://a/b?token=secret""";
        string redacted = SensitiveUrlRedactor.Redact(input);
        Assert.DoesNotContain("secret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("sig&", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("cred", redacted, StringComparison.Ordinal);
        Assert.Contains("name=ok", redacted, StringComparison.Ordinal);
        Assert.Equal("""{"sign":"***","name":"ok"}""", SensitiveUrlRedactor.Redact("""{"sign":"abc","name":"ok"}"""));
    }
}
