using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record PlaybackSettingsDto(
    string PlayerPath, bool UseSystemDefault,
    bool RememberPosition = true, bool RememberSize = true, string DefaultMode = "floating",
    int SeekForwardSeconds = 30, int SeekBackwardSeconds = 5, bool RememberProgress = true,
    double WindowX = 0, double WindowY = 0, double WindowWidth = 960, double WindowHeight = 600,
    double PlaybackRate = 1, bool AutoPlayNext = false, bool RememberVolume = true, bool DefaultMuted = false,
    double Volume = 1);

public sealed class PlaybackSettingsService(string databasePath, string legacyConfigDatabasePath)
{
    private readonly object legacyLock = new();
    private long legacyLastWriteTicks = long.MinValue;
    private long legacyFileLength = -1;
    private string? cachedLegacyPlayer;

    public async Task<PlaybackSettingsDto> ReadAsync(CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, cancellationToken)) {
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT Key, ValueJson FROM AppSettings WHERE Key LIKE 'playback.%'";
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                    values[reader.GetString(0)] = reader.GetString(1);
            }
        }
        string path = values.TryGetValue("playback.playerPath", out string? rawPath) ? Deserialize(rawPath) : "";
        if (string.IsNullOrWhiteSpace(path))
            path = await ReadLegacyPlayerAsync(cancellationToken) ?? "";
        var result = new PlaybackSettingsDto(path, string.IsNullOrWhiteSpace(path));
        foreach (var (key, apply) in SettingsReaders(result)) {
            if (values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                result = apply(result, value);
        }
        return Normalize(result);
    }

    public async Task<PlaybackSettingsDto> SaveAsync(
        PlaybackSettingsDto input,
        CancellationToken cancellationToken = default)
    {
        string path = input.UseSystemDefault || string.IsNullOrWhiteSpace(input.PlayerPath)
            ? ""
            : Path.GetFullPath(input.PlayerPath.Trim());
        if (path.Length > 0 && (!File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("播放器路径必须指向现有的 Windows 可执行文件。");

        PlaybackSettingsDto clean = Normalize(input with { PlayerPath = path, UseSystemDefault = path.Length == 0 });
        await SaveEntriesAsync(SettingValues(clean), cancellationToken);
        return clean;
    }

    public async Task<PlaybackSettingsDto> SavePreferencesAsync(PlaybackSettingsDto input, CancellationToken cancellationToken = default)
    {
        PlaybackSettingsDto current = await ReadAsync(cancellationToken);
        PlaybackSettingsDto clean = Normalize(input with { PlayerPath = current.PlayerPath, UseSystemDefault = current.UseSystemDefault });
        await SaveEntriesAsync(SettingValues(clean).Where(item => item.Key != "playback.playerPath"), cancellationToken);
        return clean;
    }

    private async Task SaveEntriesAsync(IEnumerable<(string Key, object Value, string Type)> entries, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$value,$type,$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,ValueType=excluded.ValueType,UpdatedAt=excluded.UpdatedAt
            """;
        SqliteParameter keyParam = command.Parameters.Add("$key", SqliteType.Text);
        SqliteParameter valueParam = command.Parameters.Add("$value", SqliteType.Text);
        SqliteParameter typeParam = command.Parameters.Add("$type", SqliteType.Text);
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        foreach (var (key, value, type) in entries) {
            keyParam.Value = key;
            valueParam.Value = JsonSerializer.Serialize(value);
            typeParam.Value = type;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static PlaybackSettingsDto Normalize(PlaybackSettingsDto value) => value with {
        DefaultMode = value.DefaultMode == "fullscreen" ? "fullscreen" : "floating",
        // Auto-play-next was removed from the UI. Ignore legacy persisted true
        // values so an upgrade cannot silently turn it back on.
        AutoPlayNext = false,
        SeekForwardSeconds = Math.Clamp(value.SeekForwardSeconds, 1, 600),
        SeekBackwardSeconds = Math.Clamp(value.SeekBackwardSeconds, 1, 600),
        PlaybackRate = double.IsFinite(value.PlaybackRate) && value.PlaybackRate is >= .5 and <= 2 ? value.PlaybackRate : 1,
        Volume = Math.Clamp(double.IsFinite(value.Volume) ? value.Volume : 1, 0, 1),
        WindowX = double.IsFinite(value.WindowX) ? value.WindowX : 0,
        WindowY = double.IsFinite(value.WindowY) ? value.WindowY : 0,
        WindowWidth = Math.Clamp(double.IsFinite(value.WindowWidth) ? value.WindowWidth : 960, 480, 2400),
        WindowHeight = Math.Clamp(double.IsFinite(value.WindowHeight) ? value.WindowHeight : 600, 320, 1600),
    };

    private static IEnumerable<(string Key, object Value, string Type)> SettingValues(PlaybackSettingsDto s) {
        yield return ("playback.playerPath", s.UseSystemDefault ? "" : s.PlayerPath, "string");
        yield return ("playback.rememberPosition", s.RememberPosition, "boolean");
        yield return ("playback.rememberSize", s.RememberSize, "boolean");
        yield return ("playback.defaultMode", s.DefaultMode, "string");
        yield return ("playback.seekForwardSeconds", s.SeekForwardSeconds, "integer");
        yield return ("playback.seekBackwardSeconds", s.SeekBackwardSeconds, "integer");
        yield return ("playback.rememberProgress", s.RememberProgress, "boolean");
        yield return ("playback.playbackRate", s.PlaybackRate, "number");
        yield return ("playback.autoPlayNext", s.AutoPlayNext, "boolean");
        yield return ("playback.rememberVolume", s.RememberVolume, "boolean");
        yield return ("playback.defaultMuted", s.DefaultMuted, "boolean");
        yield return ("playback.volume", s.Volume, "number");
        yield return ("playback.windowX", s.WindowX, "number");
        yield return ("playback.windowY", s.WindowY, "number");
        yield return ("playback.windowWidth", s.WindowWidth, "number");
        yield return ("playback.windowHeight", s.WindowHeight, "number");
    }

    private static IEnumerable<(string Key, Func<PlaybackSettingsDto, string, PlaybackSettingsDto> Apply)> SettingsReaders(PlaybackSettingsDto _) {
        yield return ("playback.rememberPosition", (s,v) => s with { RememberPosition = Read<bool>(v, true) });
        yield return ("playback.rememberSize", (s,v) => s with { RememberSize = Read<bool>(v, true) });
        yield return ("playback.defaultMode", (s,v) => s with { DefaultMode = Read<string>(v, "floating") });
        yield return ("playback.seekForwardSeconds", (s,v) => s with { SeekForwardSeconds = Read<int>(v, 30) });
        yield return ("playback.seekBackwardSeconds", (s,v) => s with { SeekBackwardSeconds = Read<int>(v, 5) });
        yield return ("playback.rememberProgress", (s,v) => s with { RememberProgress = Read<bool>(v, true) });
        yield return ("playback.playbackRate", (s,v) => s with { PlaybackRate = Read<double>(v, 1) });
        yield return ("playback.autoPlayNext", (s,v) => s with { AutoPlayNext = Read<bool>(v, false) });
        yield return ("playback.rememberVolume", (s,v) => s with { RememberVolume = Read<bool>(v, true) });
        yield return ("playback.defaultMuted", (s,v) => s with { DefaultMuted = Read<bool>(v, false) });
        yield return ("playback.volume", (s,v) => s with { Volume = Read<double>(v, 1) });
        yield return ("playback.windowX", (s,v) => s with { WindowX = Read<double>(v, 0) });
        yield return ("playback.windowY", (s,v) => s with { WindowY = Read<double>(v, 0) });
        yield return ("playback.windowWidth", (s,v) => s with { WindowWidth = Read<double>(v, 960) });
        yield return ("playback.windowHeight", (s,v) => s with { WindowHeight = Read<double>(v, 600) });
    }

    private static T Read<T>(string json, T fallback) { try { return JsonSerializer.Deserialize<T>(json) ?? fallback; } catch (JsonException) { return fallback; } }

    private async Task<string?> ReadLegacyPlayerAsync(CancellationToken cancellationToken)
    {
        FileInfo info = new(legacyConfigDatabasePath);
        if (!info.Exists)
            return null;
        long mtime = info.LastWriteTimeUtc.Ticks;
        long length = info.Length;
        lock (legacyLock) {
            if (legacyLastWriteTicks == mtime && legacyFileLength == length)
                return cachedLegacyPlayer;
        }
        string? resolved = null;
        try
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = legacyConfigDatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
            }.ToString());
            await connection.OpenAsync(cancellationToken);
            await SqlitePriority.ConfigureForegroundConnectionAsync(connection, SqliteOpenMode.ReadOnly, cancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT ConfigValue FROM app_configs WHERE ConfigName='WindowConfig.Settings' LIMIT 1";
            string? json = (await command.ExecuteScalarAsync(cancellationToken))?.ToString();
            JsonNode? node = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
            resolved = node?["VideoPlayerPath"]?.GetValue<string>();
        }
        catch (SqliteException)
        {
            resolved = null;
        }
        catch (JsonException)
        {
            resolved = null;
        }
        lock (legacyLock) {
            legacyLastWriteTicks = mtime;
            legacyFileLength = length;
            cachedLegacyPlayer = resolved;
        }
        return resolved;
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, mode, token);
        return connection;
    }

    private static string Deserialize(string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch (JsonException)
        {
            return "";
        }
    }
}
