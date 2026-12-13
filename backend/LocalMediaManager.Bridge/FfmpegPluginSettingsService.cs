using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record FfmpegPluginSettingsDto(
    string ExecutablePath,
    int ParallelCount,
    bool AutoScreenshotAfterLocalImport,
    bool SkipWhenScreenshotsExist,
    int CandidateCount,
    int RetainedCount,
    int MaximumAttempts,
    double SkipStartValue,
    string SkipStartUnit,
    double SkipEndValue,
    string SkipEndUnit,
    bool FilterNoPerson,
    bool FilterBlackFrames,
    bool FilterDarkFrames,
    bool FilterBlurredFrames,
    bool FilterDuplicateFrames,
    bool Enabled = true,
    int SettingsVersion = 0)
{
    [JsonIgnore]
    public int ThreadCount => Math.Max(1, Environment.ProcessorCount / 2);

    [JsonIgnore]
    public int EffectiveThreadsPerProcess => Math.Max(1, ThreadCount / Math.Max(1, ParallelCount));

    public static FfmpegPluginSettingsDto Default => new("", 1, false, true,
        30, 12, 30, 5, "Percent", 10, "Percent", true, true, true, true, true, true, 3);
}

public sealed class FfmpegPluginSettingsService(string databasePath, FfmpegLocator? ffmpegLocator = null)
{
    private const string Key = "plugins.ffmpeg.settings";

    public async Task<FfmpegPluginSettingsDto> ReadAsync(CancellationToken token = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        command.Parameters.AddWithValueSafe("$key", Key);
        string? raw = Convert.ToString(await command.ExecuteScalarAsync(token));
        if (string.IsNullOrWhiteSpace(raw)) return UnconfiguredDefault();
        try { return Normalize(JsonSerializer.Deserialize<FfmpegPluginSettingsDto>(raw) ?? UnconfiguredDefault()); }
        catch (JsonException) { return UnconfiguredDefault(); }
    }

    private FfmpegPluginSettingsDto UnconfiguredDefault()
    {
        bool available = ffmpegLocator is null || ffmpegLocator.Locate().Found;
        return FfmpegPluginSettingsDto.Default with { Enabled = available };
    }

    public async Task<FfmpegPluginSettingsDto> SaveAsync(FfmpegPluginSettingsDto input, CancellationToken token = default)
    {
        FfmpegPluginSettingsDto clean = Normalize(input);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$value,'json',$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,ValueType='json',UpdatedAt=excluded.UpdatedAt
            """;
        command.Parameters.AddWithValueSafe("$key", Key);
        command.Parameters.AddWithValueSafe("$value", JsonSerializer.Serialize(clean));
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(token);
        return clean;
    }

    internal static FfmpegPluginSettingsDto Normalize(FfmpegPluginSettingsDto input)
    {
        string path = string.IsNullOrWhiteSpace(input.ExecutablePath) ? "" : Path.GetFullPath(input.ExecutablePath.Trim());
        string startUnit = NormalizeUnit(input.SkipStartUnit);
        string endUnit = NormalizeUnit(input.SkipEndUnit);
        double start = ClampSkip(input.SkipStartValue, startUnit);
        double end = ClampSkip(input.SkipEndValue, endUnit);
        bool migrateLegacyDefaults = input.SettingsVersion < 2 && input.CandidateCount == 12 && input.RetainedCount == 8;
        return input with {
            ExecutablePath = path,
            ParallelCount = input.ParallelCount <= 0 ? 1 : Math.Clamp(input.ParallelCount, 1, 5),
            CandidateCount = migrateLegacyDefaults ? 30 : Math.Clamp(input.CandidateCount, 10, 100),
            RetainedCount = migrateLegacyDefaults ? 12 : Math.Clamp(input.RetainedCount, 1, 30),
            MaximumAttempts = Math.Clamp(input.MaximumAttempts, 10, 100),
            SettingsVersion = 3,
            SkipStartValue = start,
            SkipStartUnit = startUnit,
            SkipEndValue = end,
            SkipEndUnit = endUnit,
        };
    }

    private static string NormalizeUnit(string? value) => value?.Equals("Minutes", StringComparison.OrdinalIgnoreCase) == true ? "Minutes" : "Percent";
    private static double ClampSkip(double value, string unit) => double.IsFinite(value) ? Math.Clamp(value, 0, unit == "Minutes" ? 240 : 95) : 0;

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        await SqlitePriority.ConfigureForegroundConnectionAsync(connection, mode, token,
            busyTimeoutOverrideMs: mode == SqliteOpenMode.ReadOnly ? null : 5000);
        return connection;
    }
}
