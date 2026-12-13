using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalMediaManager.Bridge;

public sealed record AccessLockCommand(string Password, string ConfirmPassword, string SecurityQuestion,
    string SecurityAnswer, string? CurrentPassword = null);
public sealed record AccessLockUnlockCommand(string Password, bool Remember = false);
public sealed record AccessLockResetCommand(string SecurityAnswer, string NewPassword, string ConfirmPassword);
public sealed record AccessLockDisableCommand(string? CurrentPassword);
public sealed record AccessLockStatusDto(bool Enabled, bool Locked, string? SecurityQuestion, int RemainingAttempts, int RetryAfterSeconds);
public sealed record AccessLockResultDto(bool Success, bool Locked, string Message, int RemainingAttempts = 0, int RetryAfterSeconds = 0, string? AccessToken = null);

/// <summary>Single-password access lock. The server never returns the password
/// or security answer; both are PBKDF2-hashed with independent random salts.</summary>
public sealed class AccessLockService
{
    public const string CookieName = "lmm_access_unlock";
    private const int Iterations = 120_000;
    private static readonly TimeSpan RememberLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    private const int MaxFailures = 5;

    private readonly string configPath;
    private readonly string sessionsPath;
    private readonly ResourceAccessTicketService? tickets;
    private readonly object sync = new();
    private readonly Dictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> rememberedSessions = new(StringComparer.Ordinal);
    private LockConfig? config;
    private bool configCorrupted;
    private int failures;
    private DateTimeOffset blockedUntil;

    public AccessLockService(string databasePath, ResourceAccessTicketService? tickets = null)
    {
        this.tickets = tickets;
        string directory = Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? AppContext.BaseDirectory;
        configPath = Path.Combine(directory, "access-lock.json");
        sessionsPath = Path.Combine(directory, "access-lock-sessions.json");
        if (string.Equals(Environment.GetEnvironmentVariable("LMM_RESET_ACCESS_LOCK"), "1", StringComparison.Ordinal))
            TryDeleteConfig();
        (config, configCorrupted) = Load();
        LoadRememberedSessions();
    }

    public string ConfigPath => configPath;
    public bool IsEnabled { get { lock (sync) return configCorrupted || config?.Enabled == true; } }
    public bool IsCorrupted { get { lock (sync) return configCorrupted; } }

    public AccessLockStatusDto Status(HttpContext context)
    {
        lock (sync) {
            bool enabled = configCorrupted || config?.Enabled == true;
            int remaining = RemainingAttempts();
            string? question = configCorrupted
                ? "访问密码锁配置已损坏，已进入安全锁定；请使用环境变量 LMM_RESET_ACCESS_LOCK=1 重置。"
                : (enabled ? config!.SecurityQuestion : null);
            return new(enabled, enabled && !IsUnlocked(context), question,
                remaining, RemainingCooldownSeconds());
        }
    }

    public bool IsUnlocked(HttpContext context)
    {
        lock (sync) {
            if (configCorrupted) return false;
            if (config?.Enabled != true) return true;
            // DEC-027: Never accept access tokens from URL query strings.
            // Same-origin Web/fnOS uses the HttpOnly cookie; cross-origin Desktop fetch uses X-LMM-Access-Token header.
            string? token = context.Request.Headers["X-LMM-Access-Token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(token))
                context.Request.Cookies.TryGetValue(CookieName, out token);
            if (string.IsNullOrWhiteSpace(token)) return false;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (sessions.TryGetValue(token, out DateTimeOffset expires)) {
                if (expires <= now) { sessions.Remove(token); return false; }
                if (!rememberedSessions.ContainsKey(HashToken(token)))
                    sessions[token] = now.AddHours(12); // session-only tokens slide; remembered tokens keep their 30-day deadline
                return true;
            }
            string key = HashToken(token);
            if (!rememberedSessions.TryGetValue(key, out expires)) return false;
            if (expires <= now) {
                rememberedSessions.Remove(key);
                SaveRememberedSessions();
                return false;
            }
            sessions[token] = expires;
            return true;
        }
    }

    public AccessLockResultDto Configure(AccessLockCommand command, HttpContext context)
    {
        string password = (command.Password ?? "").Trim();
        if (password.Length is < 4 or > 200) return Fail("访问密码长度需为 4 到 200 个字符。", context);
        if (!string.Equals(password, (command.ConfirmPassword ?? "").Trim(), StringComparison.Ordinal))
            return Fail("两次输入的访问密码不一致。", context);
        string question = (command.SecurityQuestion ?? "").Trim();
        string answer = (command.SecurityAnswer ?? "").Trim();
        if (question.Length is < 2 or > 120) return Fail("请选择或填写密保问题。", context);
        if (answer.Length is < 1 or > 200) return Fail("请填写密保答案。", context);

        lock (sync) {
            if (configCorrupted)
                return new(false, true, "访问密码锁配置已损坏，无法修改；请使用环境变量 LMM_RESET_ACCESS_LOCK=1 重置。", 0, 0);
            if (config?.Enabled == true) {
                if (blockedUntil > DateTimeOffset.UtcNow)
                    return new(false, true, $"尝试次数过多，请在 {RemainingCooldownSeconds()} 秒后重试。", 0, RemainingCooldownSeconds());
                if (!VerifyPassword(command.CurrentPassword)) {
                    RecordVerificationFailure();
                    return new(false, true, "当前访问密码不正确，无法修改密码锁。", RemainingAttempts(), RemainingCooldownSeconds());
                }
            }
            string salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            string answerSalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            config = new LockConfig(true, salt, Hash(password, salt), question, answerSalt, Hash(answer, answerSalt));
            configCorrupted = false;
            Save(config);
            ClearSessions();
            ClearCookie(context);
            failures = 0;
            blockedUntil = default;
            return new(true, true, "访问密码锁已开启，请重新解锁。");
        }
    }

    public AccessLockResultDto Disable(string? currentPassword, HttpContext context)
    {
        lock (sync) {
            if (configCorrupted)
                return new(false, true, "访问密码锁配置已损坏，无法关闭；请使用环境变量 LMM_RESET_ACCESS_LOCK=1 重置。", 0, 0);
            if (config?.Enabled == true) {
                if (blockedUntil > DateTimeOffset.UtcNow)
                    return new(false, true, $"尝试次数过多，请在 {RemainingCooldownSeconds()} 秒后重试。", 0, RemainingCooldownSeconds());
                if (!VerifyPassword(currentPassword)) {
                    RecordVerificationFailure();
                    return new(false, true, "当前访问密码不正确，无法关闭密码锁。", RemainingAttempts(), RemainingCooldownSeconds());
                }
            }
            config = new LockConfig(false, "", "", "", "", "");
            configCorrupted = false;
            Save(config);
            ClearSessions();
            ClearCookie(context);
            failures = 0;
            blockedUntil = default;
            return new(true, false, "访问密码锁已关闭。");
        }
    }

    public AccessLockResultDto Unlock(AccessLockUnlockCommand command, HttpContext context)
    {
        lock (sync) {
            if (configCorrupted)
                return new(false, true, "访问密码锁配置已损坏，已进入安全锁定；请使用环境变量 LMM_RESET_ACCESS_LOCK=1 重置。", 0, 0);
            if (config?.Enabled != true) return new(true, false, "访问密码锁未开启。");
            if (blockedUntil > DateTimeOffset.UtcNow)
                return new(false, true, $"尝试次数过多，请在 {RemainingCooldownSeconds()} 秒后重试。", 0, RemainingCooldownSeconds());
            if (!VerifyPassword(command.Password)) {
                RecordVerificationFailure();
                return new(false, true, "访问密码不正确。", RemainingAttempts(), RemainingCooldownSeconds());
            }
            failures = 0; blockedUntil = default;
            string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            DateTimeOffset expires = DateTimeOffset.UtcNow.Add(command.Remember ? RememberLifetime : TimeSpan.FromHours(12));
            sessions[token] = expires;
            if (command.Remember) {
                rememberedSessions[HashToken(token)] = expires;
                SaveRememberedSessions();
            }
            SetCookie(context, token, command.Remember);
            return new(true, false, "已解锁。", AccessToken: token);
        }
    }

    public AccessLockResultDto Reset(AccessLockResetCommand command, HttpContext context)
    {
        lock (sync) {
            if (configCorrupted)
                return new(false, true, "访问密码锁配置已损坏，无法通过密保重置；请使用环境变量 LMM_RESET_ACCESS_LOCK=1 重置。", 0, 0);
            if (config?.Enabled != true) return new(true, false, "访问密码锁未开启。");
            if (blockedUntil > DateTimeOffset.UtcNow)
                return new(false, true, $"尝试次数过多，请在 {RemainingCooldownSeconds()} 秒后重试。", 0, RemainingCooldownSeconds());
            string answer = (command.SecurityAnswer ?? "").Trim();
            if (!FixedEquals(Hash(answer, config.AnswerSalt), config.AnswerHash)) {
                RecordVerificationFailure();
                return new(false, true, "密保答案不正确。", RemainingAttempts(), RemainingCooldownSeconds());
            }
            string password = (command.NewPassword ?? "").Trim();
            if (password.Length is < 4 or > 200) return Fail("新访问密码长度需为 4 到 200 个字符。", context);
            if (!string.Equals(password, (command.ConfirmPassword ?? "").Trim(), StringComparison.Ordinal))
                return Fail("两次输入的新密码不一致。", context);
            string salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            config = config with { PasswordSalt = salt, PasswordHash = Hash(password, salt) };
            Save(config);
            ClearSessions();
            failures = 0; blockedUntil = default;
            string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            sessions[token] = DateTimeOffset.UtcNow.AddHours(12);
            SetCookie(context, token, false);
            return new(true, false, "密码已重置并解锁。", AccessToken: token);
        }
    }

    public AccessLockResultDto Lock(HttpContext context)
    {
        lock (sync) {
            string? token = context.Request.Headers["X-LMM-Access-Token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(token))
                context.Request.Cookies.TryGetValue(CookieName, out token);
            if (!string.IsNullOrWhiteSpace(token)) {
                sessions.Remove(token);
                if (rememberedSessions.Remove(HashToken(token))) SaveRememberedSessions();
            }
            tickets?.InvalidateAll();
            ClearCookie(context);
            return new(true, configCorrupted || config?.Enabled == true, "已锁定。");
        }
    }

    private void RecordVerificationFailure()
    {
        failures++;
        if (failures >= MaxFailures) {
            blockedUntil = DateTimeOffset.UtcNow.Add(FailureWindow);
            failures = 0;
        }
    }

    private bool VerifyPassword(string? password) =>
        !configCorrupted
        && config?.Enabled == true
        && !string.IsNullOrWhiteSpace(config.PasswordSalt)
        && !string.IsNullOrWhiteSpace(config.PasswordHash)
        && FixedEquals(Hash((password ?? "").Trim(), config.PasswordSalt), config.PasswordHash);

    private int RemainingAttempts() => blockedUntil > DateTimeOffset.UtcNow ? 0 : Math.Max(0, MaxFailures - failures);
    private int RemainingCooldownSeconds() => blockedUntil > DateTimeOffset.UtcNow ? Math.Max(1, (int)Math.Ceiling((blockedUntil - DateTimeOffset.UtcNow).TotalSeconds)) : 0;

    private static AccessLockResultDto Fail(string message, HttpContext context) => new(false, true, message);

    private static string Hash(string value, string salt) =>
        Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(value), Convert.FromBase64String(salt), Iterations, HashAlgorithmName.SHA256, 32));
    private static bool FixedEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static void SetCookie(HttpContext context, string token, bool remember)
    {
        context.Response.Cookies.Append(CookieName, token, new CookieOptions {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps,
            MaxAge = remember ? RememberLifetime : null, Path = "/",
        });
    }
    private static void ClearCookie(HttpContext context) => context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });

    private void Save(LockConfig value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        string temp = configPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(temp, configPath, true);
    }

    private (LockConfig? Config, bool Corrupted) Load()
    {
        if (!File.Exists(configPath)) return (null, false);
        try {
            LockConfig? parsed = JsonSerializer.Deserialize<LockConfig>(File.ReadAllText(configPath));
            if (parsed is null) {
                Console.Error.WriteLine("AccessLock config file deserialized to null; failing closed. Set LMM_RESET_ACCESS_LOCK=1 to recover.");
                return (null, true);
            }
            if (parsed.Enabled && (string.IsNullOrWhiteSpace(parsed.PasswordSalt) || string.IsNullOrWhiteSpace(parsed.PasswordHash))) {
                Console.Error.WriteLine("AccessLock config file is missing password hash/salt; failing closed. Set LMM_RESET_ACCESS_LOCK=1 to recover.");
                return (null, true);
            }
            return (parsed, false);
        } catch (Exception error) {
            Console.Error.WriteLine($"AccessLock config file failed to load ({error.GetType().Name}); failing closed. Set LMM_RESET_ACCESS_LOCK=1 to recover.");
            return (null, true);
        }
    }
    private void TryDeleteConfig()
    {
        try { if (File.Exists(configPath)) File.Delete(configPath); } catch { }
        try { if (File.Exists(sessionsPath)) File.Delete(sessionsPath); } catch { }
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private void ClearSessions()
    {
        sessions.Clear();
        rememberedSessions.Clear();
        tickets?.InvalidateAll();
        SaveRememberedSessions();
    }

    private void LoadRememberedSessions()
    {
        try {
            if (!File.Exists(sessionsPath)) return;
            foreach (RememberedSession item in JsonSerializer.Deserialize<List<RememberedSession>>(File.ReadAllText(sessionsPath)) ?? []) {
                if (item.ExpiresAt > DateTimeOffset.UtcNow) rememberedSessions[item.TokenHash] = item.ExpiresAt;
            }
        } catch { rememberedSessions.Clear(); }
    }

    private void SaveRememberedSessions()
    {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(sessionsPath)!);
            string temp = sessionsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(
                rememberedSessions.Select(pair => new RememberedSession(pair.Key, pair.Value)).ToList()), new UTF8Encoding(false));
            File.Move(temp, sessionsPath, true);
        } catch { }
    }

    private sealed record RememberedSession(string TokenHash, DateTimeOffset ExpiresAt);

    private sealed record LockConfig(bool Enabled, string PasswordSalt, string PasswordHash, string SecurityQuestion,
        string AnswerSalt, string AnswerHash);
}
