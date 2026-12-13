using Microsoft.AspNetCore.Http;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class AccessLockServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lmm-access-lock-" + Guid.NewGuid().ToString("N"));
    private readonly AccessLockService _service;

    public AccessLockServiceTests()
    {
        Directory.CreateDirectory(_root);
        _service = new AccessLockService(Path.Combine(_root, "data", "LocalMediaManager.db"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static DefaultHttpContext Context() => new();

    [Fact]
    public void PasswordAndAnswerAreHashedAndLockedStateIsPublicOnly()
    {
        AccessLockResultDto configured = _service.Configure(new("secret-123", "secret-123", "你最喜欢的城市是？", "杭州"), Context());
        Assert.True(configured.Success);
        string text = File.ReadAllText(_service.ConfigPath);
        Assert.DoesNotContain("secret-123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("杭州", text, StringComparison.Ordinal);
        AccessLockStatusDto status = _service.Status(Context());
        Assert.True(status.Enabled);
        Assert.True(status.Locked);
        Assert.Equal("你最喜欢的城市是？", status.SecurityQuestion);
    }

    [Fact]
    public void UnlockAndResetShareFiveFailureLimit()
    {
        Assert.True(_service.Configure(new("secret-123", "secret-123", "问题", "答案"), Context()).Success);
        for (int i = 0; i < 5; i++)
            Assert.False(_service.Unlock(new("wrong"), Context()).Success);
        AccessLockResultDto blocked = _service.Unlock(new("secret-123"), Context());
        Assert.False(blocked.Success);
        Assert.True(blocked.RetryAfterSeconds > 0);
        AccessLockResultDto reset = _service.Reset(new("答案", "new-secret", "new-secret"), Context());
        Assert.False(reset.Success);
        Assert.True(reset.RetryAfterSeconds > 0);
    }

    [Fact]
    public void CorrectQuestionAnswerResetsPassword()
    {
        Assert.True(_service.Configure(new("secret-123", "secret-123", "问题", "答案"), Context()).Success);
        Assert.True(_service.Reset(new("答案", "new-secret", "new-secret"), Context()).Success);
        Assert.False(_service.Unlock(new("secret-123"), Context()).Success);
        Assert.True(_service.Unlock(new("new-secret"), Context()).Success);
    }

    [Fact]
    public void RememberedTokenSurvivesServiceRestartButSessionTokenDoesNot()
    {
        string database = Path.Combine(_root, "persist", "LocalMediaManager.db");
        var first = new AccessLockService(database);
        Assert.True(first.Configure(new("secret-123", "secret-123", "问题", "答案"), Context()).Success);
        string remembered = first.Unlock(new("secret-123", Remember: true), Context()).AccessToken!;
        string sessionOnly = first.Unlock(new("secret-123", Remember: false), Context()).AccessToken!;

        var restarted = new AccessLockService(database);
        var rememberContext = Context();
        rememberContext.Request.Headers["X-LMM-Access-Token"] = remembered;
        Assert.True(restarted.IsUnlocked(rememberContext));
        var sessionContext = Context();
        sessionContext.Request.Headers["X-LMM-Access-Token"] = sessionOnly;
        Assert.False(restarted.IsUnlocked(sessionContext));

        restarted.Lock(rememberContext);
        Assert.False(restarted.IsUnlocked(rememberContext));
    }

    [Fact]
    public void CrossOriginAccessTokenUnlocksAndLockRevokesIt()
    {
        _service.Configure(new("secret-123", "secret-123", "问题", "答案"), Context());
        AccessLockResultDto unlocked = _service.Unlock(new("secret-123", Remember: false), Context());
        Assert.False(string.IsNullOrWhiteSpace(unlocked.AccessToken));
        var headerContext = Context();
        headerContext.Request.Headers["X-LMM-Access-Token"] = unlocked.AccessToken;
        Assert.True(_service.IsUnlocked(headerContext));
        _service.Lock(headerContext);
        Assert.False(_service.IsUnlocked(headerContext));
    }

    [Fact]
    public void RememberFalseUsesSessionCookieAndRememberTrueUsesThirtyDayCookie()
    {
        Assert.True(_service.Configure(new("secret-123", "secret-123", "问题", "答案"), Context()).Success);
        var shortContext = Context();
        Assert.True(_service.Unlock(new("secret-123", Remember: false), shortContext).Success);
        string shortCookie = string.Join(";", shortContext.Response.Headers.SetCookie.ToArray());
        Assert.DoesNotContain("max-age", shortCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires", shortCookie, StringComparison.OrdinalIgnoreCase);

        var rememberContext = Context();
        Assert.True(_service.Unlock(new("secret-123", Remember: true), rememberContext).Success);
        string rememberCookie = string.Join(";", rememberContext.Response.Headers.SetCookie.ToArray());
        Assert.Contains("max-age=2592000", rememberCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DisableRequiresCurrentPassword()
    {
        Assert.True(_service.Configure(new("secret-123", "secret-123", "问题", "答案"), Context()).Success);
        Assert.False(_service.Disable("wrong", Context()).Success);
        Assert.True(_service.Disable("secret-123", Context()).Success);
        Assert.False(_service.Status(Context()).Enabled);
    }
}

