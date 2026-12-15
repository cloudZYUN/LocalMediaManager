using System.Text.Json;

namespace LocalMediaManager.Bridge;

public sealed record DirectWebAccessStatusDto(
    bool Available,
    bool Enabled,
    int Port,
    string? Message = null);

public sealed record DirectWebAccessUpdateCommand(bool Enabled);

/// <summary>
/// Manages the optional fnOS standalone direct-web listener toggle (e.g. port 47832).
/// Persists user preference alongside access-lock.json in /data/config and mirrors it
/// to a shared flag file under /run/localmediamanager so nginx evaluates ON/OFF in real time
/// with zero container restarts and fail-closed default (OFF).
/// </summary>
public sealed class DirectWebAccessService
{
    private readonly string configPath;
    private readonly string flagPath;
    private readonly int port;
    private readonly object gate = new();
    private bool enabled;

    public DirectWebAccessService(string databasePath, int? portOverride = null, string? flagPathOverride = null)
    {
        string dbDir = Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? ".";
        configPath = Path.Combine(dbDir, "direct-web.json");
        port = portOverride ?? ParseConfiguredPort();
        flagPath = !string.IsNullOrWhiteSpace(flagPathOverride)
            ? flagPathOverride
            : (Environment.GetEnvironmentVariable("LMM_DIRECT_WEB_FLAG_PATH")?.Trim() is { Length: > 0 } envFlag
                ? envFlag
                : "/run/localmediamanager/direct-web-enabled");
        enabled = LoadPersistedState();
        if (Available) SyncFlagFileBestEffort(enabled);
    }

    public bool Available => port > 0;
    public int Port => port;

    public DirectWebAccessStatusDto Status()
    {
        lock (gate) {
            if (!Available) return new(false, false, 0);
            bool flagExists = File.Exists(flagPath);
            if (enabled != flagExists) SyncFlagFileBestEffort(enabled);
            return new(true, enabled, port);
        }
    }

    public DirectWebAccessStatusDto SetEnabled(bool nextEnabled)
    {
        lock (gate) {
            if (!Available)
                throw new InvalidOperationException("当前部署模式不支持飞牛独立网页直连开关。");
            SyncFlagFileStrict(nextEnabled);
            try {
                SavePersistedState(nextEnabled);
            } catch {
                SyncFlagFileBestEffort(enabled);
                throw;
            }
            enabled = nextEnabled;
            string msg = enabled
                ? $"独立网页直连已开启（端口 {port}），立即生效。"
                : "独立网页直连已关闭，立即生效。";
            return new(true, enabled, port, msg);
        }
    }

    private static int ParseConfiguredPort()
    {
        string? raw = Environment.GetEnvironmentVariable("LMM_FNOS_DIRECT_WEB_PORT")?.Trim();
        return int.TryParse(raw, out int parsed) && parsed is >= 1024 and <= 65535 ? parsed : 0;
    }

    private bool LoadPersistedState()
    {
        try {
            if (!File.Exists(configPath)) return false;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath));
            return doc.RootElement.TryGetProperty("enabled", out JsonElement el) && el.ValueKind == JsonValueKind.True;
        } catch {
            return false;
        }
    }

    private void SavePersistedState(bool value)
    {
        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{configPath}.tmp.{Guid.NewGuid():N}";
        string payload = JsonSerializer.Serialize(new {
            enabled = value,
            updatedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        File.WriteAllText(tmp, payload);
        File.Move(tmp, configPath, overwrite: true);
    }

    private void SyncFlagFileBestEffort(bool value)
    {
        try {
            SyncFlagFileStrict(value);
        } catch (Exception ex) {
            RuntimeLogHub.WriteApp("Warning", "DirectWeb", $"Sync direct-web flag failed: {ex.Message}");
        }
    }

    private void SyncFlagFileStrict(bool value)
    {
        if (value) {
            string? dir = Path.GetDirectoryName(flagPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = $"{flagPath}.tmp.{Guid.NewGuid():N}";
            File.WriteAllText(tmp, "1\n");
            if (!OperatingSystem.IsWindows()) {
                try {
                    File.SetUnixFileMode(tmp,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                } catch { }
            }
            File.Move(tmp, flagPath, overwrite: true);
        } else if (File.Exists(flagPath)) {
            File.Delete(flagPath);
        }
    }
}
