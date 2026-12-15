using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record RenameAliasRuleDto(string From, string To);

public sealed record OrganizerLearnRuleCommand(string Kind, string From, string? To = null);

public sealed record RenameSettingsDto(
    bool TrimTitle,
    bool RenameAfterFavorite,
    string InformationSeparator,
    string ListSeparator,
    string Template,
    string UncodedTemplate = "{Title}+{Label}+{ActorNames}",
    bool SkipUncodedMovies = false,
    bool CleanNoiseWords = true,
    bool StripMeaninglessSymbols = true,
    bool EnableGibberishNumbering = true,
    string GibberishPrefix = "短视频",
    int GibberishDigits = 4,
    bool PrependFolderForFolderLibrary = true,
    int MaxTitleWidth = 40,
    bool SyncEditedTitleOnRename = true,
    bool AutoLinkDetectedActorsOnRename = true,
    IReadOnlyList<string>? CustomNoiseWords = null,
    IReadOnlyList<RenameAliasRuleDto>? CustomAliasRules = null,
    bool PreserveCodeSuffix = true)
{
    public static RenameSettingsDto Default => new(
        TrimTitle: true,
        RenameAfterFavorite: false,
        InformationSeparator: " - ",
        ListSeparator: " - ",
        Template: "{VID}+{Label}+{ActorNames}",
        UncodedTemplate: "{Title}+{Label}",
        SkipUncodedMovies: false,
        CleanNoiseWords: true,
        StripMeaninglessSymbols: true,
        EnableGibberishNumbering: true,
        GibberishPrefix: "短视频",
        GibberishDigits: 4,
        PrependFolderForFolderLibrary: true,
        MaxTitleWidth: 40,
        SyncEditedTitleOnRename: true,
        AutoLinkDetectedActorsOnRename: true,
        CustomNoiseWords: Array.Empty<string>(),
        CustomAliasRules: Array.Empty<RenameAliasRuleDto>(),
        PreserveCodeSuffix: true);

    public bool Equals(RenameSettingsDto? other) =>
        other is not null &&
        TrimTitle == other.TrimTitle &&
        RenameAfterFavorite == other.RenameAfterFavorite &&
        InformationSeparator == other.InformationSeparator &&
        ListSeparator == other.ListSeparator &&
        Template == other.Template &&
        UncodedTemplate == other.UncodedTemplate &&
        SkipUncodedMovies == other.SkipUncodedMovies &&
        CleanNoiseWords == other.CleanNoiseWords &&
        StripMeaninglessSymbols == other.StripMeaninglessSymbols &&
        EnableGibberishNumbering == other.EnableGibberishNumbering &&
        GibberishPrefix == other.GibberishPrefix &&
        GibberishDigits == other.GibberishDigits &&
        PrependFolderForFolderLibrary == other.PrependFolderForFolderLibrary &&
        MaxTitleWidth == other.MaxTitleWidth &&
        SyncEditedTitleOnRename == other.SyncEditedTitleOnRename &&
        AutoLinkDetectedActorsOnRename == other.AutoLinkDetectedActorsOnRename &&
        PreserveCodeSuffix == other.PreserveCodeSuffix &&
        (CustomNoiseWords ?? []).SequenceEqual(other.CustomNoiseWords ?? [], StringComparer.OrdinalIgnoreCase) &&
        (CustomAliasRules ?? []).SequenceEqual(other.CustomAliasRules ?? []);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(TrimTitle);
        hash.Add(RenameAfterFavorite);
        hash.Add(InformationSeparator);
        hash.Add(ListSeparator);
        hash.Add(Template);
        hash.Add(UncodedTemplate);
        hash.Add(SkipUncodedMovies);
        hash.Add(CleanNoiseWords);
        hash.Add(StripMeaninglessSymbols);
        hash.Add(EnableGibberishNumbering);
        hash.Add(GibberishPrefix);
        hash.Add(GibberishDigits);
        hash.Add(PrependFolderForFolderLibrary);
        hash.Add(MaxTitleWidth);
        hash.Add(SyncEditedTitleOnRename);
        hash.Add(AutoLinkDetectedActorsOnRename);
        hash.Add(PreserveCodeSuffix);
        if (CustomNoiseWords is not null) {
            foreach (string w in CustomNoiseWords)
                hash.Add(w, StringComparer.OrdinalIgnoreCase);
        }
        if (CustomAliasRules is not null) {
            foreach (RenameAliasRuleDto r in CustomAliasRules)
                hash.Add(r);
        }
        return hash.ToHashCode();
    }
}

public sealed class RenameSettingsService(string databasePath)
{
    private const string Key = "rename.settings";
    internal static readonly string[] AllowedSeparators = [" - ", "-", "+", "_", " ", "·", ",", "，"];

    public async Task<RenameSettingsDto> ReadAsync(CancellationToken token = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        command.Parameters.AddWithValueSafe("$key", Key);
        string? raw = Convert.ToString(await command.ExecuteScalarAsync(token));
        try {
            return Normalize(string.IsNullOrWhiteSpace(raw)
                ? RenameSettingsDto.Default
                : JsonSerializer.Deserialize<RenameSettingsDto>(raw) ?? RenameSettingsDto.Default);
        } catch (JsonException) {
            return RenameSettingsDto.Default;
        }
    }

    public async Task<RenameSettingsDto> SaveAsync(RenameSettingsDto input, CancellationToken token = default)
    {
        RenameSettingsDto clean = Normalize(input);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await SaveCoreAsync(connection, null, clean, token);
        return clean;
    }

    public async Task<RenameSettingsDto> LearnRulesAsync(IReadOnlyList<OrganizerLearnRuleCommand>? rules, CancellationToken token = default)
    {
        if (rules is null || rules.Count == 0)
            return await ReadAsync(token);

        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using SqliteCommand read = connection.CreateCommand();
        read.Transaction = (SqliteTransaction)transaction;
        read.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        read.Parameters.AddWithValueSafe("$key", Key);
        string? raw = Convert.ToString(await read.ExecuteScalarAsync(token));
        RenameSettingsDto current;
        try {
            current = Normalize(string.IsNullOrWhiteSpace(raw)
                ? RenameSettingsDto.Default
                : JsonSerializer.Deserialize<RenameSettingsDto>(raw) ?? RenameSettingsDto.Default);
        } catch (JsonException) {
            current = RenameSettingsDto.Default;
        }

        var noiseWords = new List<string>(current.CustomNoiseWords ?? []);
        var noiseSeen = new HashSet<string>(noiseWords, StringComparer.OrdinalIgnoreCase);
        var aliasRules = new List<RenameAliasRuleDto>(current.CustomAliasRules ?? []);
        var aliasIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < aliasRules.Count; i++)
            aliasIndex[aliasRules[i].From] = i;

        bool changed = false;
        foreach (OrganizerLearnRuleCommand rule in rules) {
            string kind = rule.Kind?.Trim() ?? string.Empty;
            string from = rule.From?.Trim() ?? string.Empty;
            if (from.Length < 2 || from.Length > 80) continue;
            if (kind.Equals("noise", StringComparison.OrdinalIgnoreCase)) {
                if (noiseSeen.Add(from)) {
                    noiseWords.Add(from);
                    changed = true;
                }
            } else if (kind.Equals("alias", StringComparison.OrdinalIgnoreCase)) {
                string to = rule.To?.Trim() ?? string.Empty;
                if (to.Length > 80 || string.Equals(from, to, StringComparison.Ordinal)) continue;
                if (aliasIndex.TryGetValue(from, out int idx)) {
                    if (!string.Equals(aliasRules[idx].To, to, StringComparison.Ordinal)) {
                        aliasRules[idx] = new(from, to);
                        changed = true;
                    }
                } else {
                    aliasIndex[from] = aliasRules.Count;
                    aliasRules.Add(new(from, to));
                    changed = true;
                }
            }
        }

        if (!changed) {
            await transaction.CommitAsync(token);
            return current;
        }

        RenameSettingsDto updated = Normalize(current with {
            CustomNoiseWords = noiseWords,
            CustomAliasRules = aliasRules,
        });
        await SaveCoreAsync(connection, (SqliteTransaction)transaction, updated, token);
        await transaction.CommitAsync(token);
        return updated;
    }

    internal static RenameSettingsDto Normalize(RenameSettingsDto input)
    {
        string info = AllowedSeparators.Contains(input.InformationSeparator) ? input.InformationSeparator : " - ";
        string list = AllowedSeparators.Contains(input.ListSeparator) ? input.ListSeparator : " - ";
        string template = string.IsNullOrWhiteSpace(input.Template) ? RenameSettingsDto.Default.Template : input.Template.Trim();
        string uncodedTemplate = string.IsNullOrWhiteSpace(input.UncodedTemplate) ? RenameSettingsDto.Default.UncodedTemplate : input.UncodedTemplate.Trim();

        string gibberishPrefix = SanitizePrefix(input.GibberishPrefix);
        if (string.IsNullOrWhiteSpace(gibberishPrefix))
            gibberishPrefix = RenameSettingsDto.Default.GibberishPrefix;

        int gibberishDigits = Math.Clamp(input.GibberishDigits == 0 ? 4 : input.GibberishDigits, 3, 6);
        int maxTitleWidth = input.MaxTitleWidth <= 0 ? 0 : Math.Clamp(input.MaxTitleWidth, 16, 120);

        var noiseSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var noiseWords = new List<string>();
        if (input.CustomNoiseWords is not null) {
            foreach (string rawWord in input.CustomNoiseWords) {
                string word = rawWord?.Trim() ?? string.Empty;
                if (word.Length is >= 1 and <= 80 && noiseSeen.Add(word))
                    noiseWords.Add(word);
                if (noiseWords.Count >= 200) break;
            }
        }

        var aliasSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliasRules = new List<RenameAliasRuleDto>();
        if (input.CustomAliasRules is not null) {
            foreach (RenameAliasRuleDto? rawRule in input.CustomAliasRules) {
                if (rawRule is null) continue;
                string from = rawRule.From?.Trim() ?? string.Empty;
                string to = rawRule.To?.Trim() ?? string.Empty;
                if (from.Length is >= 1 and <= 80 && to.Length <= 80 && aliasSeen.Add(from))
                    aliasRules.Add(new(from, to));
                if (aliasRules.Count >= 200) break;
            }
        }

        return input with {
            InformationSeparator = info,
            ListSeparator = list,
            Template = template,
            UncodedTemplate = uncodedTemplate,
            GibberishPrefix = gibberishPrefix,
            GibberishDigits = gibberishDigits,
            MaxTitleWidth = maxTitleWidth,
            CustomNoiseWords = noiseWords.ToArray(),
            CustomAliasRules = aliasRules.ToArray(),
        };
    }

    private static string SanitizePrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string trimmed = value.Trim();
        foreach (char invalid in Path.GetInvalidFileNameChars())
            trimmed = trimmed.Replace(invalid.ToString(), string.Empty, StringComparison.Ordinal);
        trimmed = trimmed.Trim();
        return trimmed.Length > 30 ? trimmed[..30].Trim() : trimmed;
    }

    private static async Task SaveCoreAsync(SqliteConnection connection, SqliteTransaction? tx, RenameSettingsDto clean, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$value,'json',$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,UpdatedAt=excluded.UpdatedAt
            """;
        command.Parameters.AddWithValueSafe("$key", Key);
        command.Parameters.AddWithValueSafe("$value", JsonSerializer.Serialize(clean));
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode }.ToString());
        await connection.OpenAsync(token);
        return connection;
    }
}
