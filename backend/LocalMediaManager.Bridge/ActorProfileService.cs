using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record ActorProfileFieldSource(string Source, string UpdatedAt, bool UserEdited);
public sealed record ActorProfileData(string? BirthDate = null, int? HeightCm = null, string? Cup = null,
    string? BirthPlace = null, string? ActivityPeriod = null, string? Description = null,
    IReadOnlyList<string>? Aliases = null, string? AvatarUrl = null, int? Gender = null,
    IReadOnlyList<string>? FallbackAvatarUrls = null,
    string? Measurements = null, string? BloodType = null, string? DebutDate = null, string? SourceUrl = null);
public sealed record ActorProfileCandidate(string Source, string MatchedName, string SourceUrl, double Confidence, ActorProfileData Profile,
    string? Diagnostic = null);
public sealed record ActorProfileMergeResult(long ActorId, IReadOnlyList<string> UpdatedFields, IReadOnlyList<string> Conflicts, string SourcesJson);

public sealed class ActorProfileService(string databasePath)
{
    internal const string ExtendedProfileChecked0043Marker = "_extendedChecked0043";
    internal const string BatchNoMetadataCheckedMarker = "_batchNoMetadataChecked";
    // Mathematical anti-loop invariant: auto-enrichment caps MUST remain strictly below
    // ActorCatalogService.InspectActorPollution thresholds (AliasExplosion: >= 35 total or >= 12 kanji full aliases).
    internal const int MaxIncomingAliasesPerCandidate = 25;
    internal const int MaxTotalAutoAliases = 30;
    internal const int MaxAutoKanjiFullAliases = 10;
    internal static readonly TimeSpan BatchNoMetadataCooldown = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ActorProfileMergeResult> MergeAsync(long actorId, ActorProfileCandidate candidate, CancellationToken cancellationToken)
    {
        if (actorId <= 0) throw new ArgumentOutOfRangeException(nameof(actorId), "ActorId must be greater than zero.");
        if (candidate.Confidence < 0.85) throw new ArgumentException("Low-confidence actor profiles cannot be merged automatically.");
        return await SqliteBusyRetry.ExecuteAsync(ct => MergeCoreAsync(actorId, candidate, ct), cancellationToken, maxAttempts: 4);
    }

    private async Task<ActorProfileMergeResult> MergeCoreAsync(long actorId, ActorProfileCandidate candidate, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        bool hasExtended = await SqlitePriority.ColumnExistsAsync(connection, "Actors", "Measurements", cancellationToken, (SqliteTransaction)transaction);
        ActorRow actor = await ReadAsync(connection, (SqliteTransaction)transaction, actorId, hasExtended, cancellationToken)
            ?? throw new KeyNotFoundException($"Actor {actorId} was not found.");
        Dictionary<string, ActorProfileFieldSource> sources = ParseSources(actor.SourcesJson);
        var values = new Dictionary<string, object?>();
        var updated = new List<string>();
        var conflicts = new List<string>();
        string now = DateTimeOffset.UtcNow.ToString("O");

        // Identity conflict circuit breaker: if this actor already has a valid stored BirthDate
        // and an alias-matched or short-name candidate has a DIFFERENT valid BirthDate, refuse the
        // entire merge so unrelated actresses are never combined onto one card.
        // When an exact same safe full primary name has a minor birth-year discrepancy across sources,
        // keep existing BirthDate (tracked in conflicts) while still filling other empty fields.
        string? existingValidBirth = IsValidStoredDate(actor.BirthDate) ? NormalizeDate(actor.BirthDate) ?? actor.BirthDate?.Trim() : null;
        string? incomingValidBirth = NormalizeDate(candidate.Profile.BirthDate);
        bool exactSameSafePrimary = ActorNameSanitizer.IsSafeForAliasReverseMatch(actor.Name)
            && string.Equals(ActorCatalogService.CanonicalKey(actor.Name), ActorCatalogService.CanonicalKey(candidate.MatchedName), StringComparison.Ordinal);
        if (existingValidBirth is not null && incomingValidBirth is not null
            && !string.Equals(existingValidBirth, incomingValidBirth, StringComparison.OrdinalIgnoreCase)
            && !exactSameSafePrimary) {
            conflicts.Add($"IdentityConflict:BirthDate:{candidate.Source}");
            RuntimeLogHub.WriteApp("Warning", "ActorProfile",
                $"Refused auto-merge for actor #{actorId} ({actor.Name}) from {candidate.Source} ({candidate.MatchedName}): existing BirthDate={existingValidBirth} conflicts with incoming BirthDate={incomingValidBirth}.");
            await transaction.CommitAsync(cancellationToken);
            return new(actorId, updated, conflicts, JsonSerializer.Serialize(sources, JsonOptions));
        }

        Add("BirthDate", existingValidBirth, incomingValidBirth);
        Add("Gender", actor.Gender is 0 ? null : actor.Gender, candidate.Profile.Gender is >= 1 and <= 2 ? candidate.Profile.Gender : null);
        Add("HeightCm", actor.HeightCm, candidate.Profile.HeightCm is >= 100 and <= 250 ? candidate.Profile.HeightCm : null);
        Add("Cup", actor.Cup, NormalizeCup(candidate.Profile.Cup));
        Add("BirthPlace", actor.BirthPlace, Clean(candidate.Profile.BirthPlace, 160));
        Add("ActivityPeriod", actor.ActivityPeriod, Clean(candidate.Profile.ActivityPeriod, 160));
        Add("Description", actor.Description, Clean(candidate.Profile.Description, 1200));
        if (hasExtended) {
            Add("Measurements", actor.Measurements, NormalizeMeasurements(candidate.Profile.Measurements));
            Add("BloodType", actor.BloodType, NormalizeBloodType(candidate.Profile.BloodType));
            Add("DebutDate", ActorProfileService.IsValidStoredDate(actor.DebutDate) ? actor.DebutDate : null, NormalizeDebutDate(candidate.Profile.DebutDate));
            Add("SourceUrl", actor.SourceUrl, NormalizeSourceUrl(candidate.Profile.SourceUrl) ?? NormalizeSourceUrl(candidate.SourceUrl));
        }

        (string? aliases, string? aliasGuardConflict) = MergeAliasesGuarded(actor.Name, actor.Alias, candidate.Profile.Aliases);
        if (aliasGuardConflict is not null) {
            conflicts.Add(aliasGuardConflict);
            RuntimeLogHub.WriteApp("Warning", "ActorProfile",
                $"Blocked suspicious alias expansion for actor #{actorId} ({actor.Name}) from {candidate.Source} ({candidate.MatchedName}): {aliasGuardConflict}.");
        } else if (!string.Equals(actor.Alias, aliases, StringComparison.Ordinal)) {
            bool aliasEmpty = string.IsNullOrWhiteSpace(actor.Alias);
            if (!aliasEmpty && sources.TryGetValue("Alias", out ActorProfileFieldSource? tracked) && tracked.UserEdited)
                conflicts.Add("Alias:userEdited");
            else Set("Alias", aliases);
        }
        if (values.Count > 0) {
            values["ProfileFieldSourcesJson"] = JsonSerializer.Serialize(sources, JsonOptions);
            values["UpdatedAt"] = now;
            await UpdateAsync(connection, (SqliteTransaction)transaction, actorId, values, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(actorId, updated, conflicts, JsonSerializer.Serialize(sources, JsonOptions));

        void Add(string field, object? current, object? incoming)
        {
            if (incoming is null || incoming is string text && string.IsNullOrWhiteSpace(text)) return;
            bool currentEmpty = current is null || (current is string currentText && string.IsNullOrWhiteSpace(currentText));
            if (!currentEmpty) {
                if (sources.TryGetValue(field, out ActorProfileFieldSource? tracked) && tracked.UserEdited) {
                    if (!Same(current, incoming)) conflicts.Add($"{field}:userEdited");
                    return;
                }
                if (!Same(current, incoming)) conflicts.Add($"{field}:{candidate.Source}");
                return;
            }
            Set(field, incoming);
        }
        void Set(string field, object? value)
        {
            values[field] = value;
            updated.Add(field);
            sources[field] = new(candidate.Source, now, false);
        }
    }

    public static string MarkUserEdited(string? json, IEnumerable<string> fields, string now)
    {
        Dictionary<string, ActorProfileFieldSource> sources = ParseSources(json);
        foreach (string field in fields) sources[field] = new("User", now, true);
        return JsonSerializer.Serialize(sources, JsonOptions);
    }

    public static string UpdateUserEditedSources(string? json, IEnumerable<string> lockFields, IEnumerable<string> unlockFields, string now)
    {
        Dictionary<string, ActorProfileFieldSource> sources = ParseSources(json);
        foreach (string field in unlockFields) {
            if (sources.TryGetValue(field, out ActorProfileFieldSource? prev) && prev.UserEdited)
                sources.Remove(field);
        }
        foreach (string field in lockFields)
            sources[field] = new("User", now, true);
        return JsonSerializer.Serialize(sources, JsonOptions);
    }

    public static IReadOnlyDictionary<string, ActorProfileFieldSource> ParseFieldSources(string? json) =>
        ParseSources(json)
            .Where(static entry => !entry.Key.StartsWith('_'))
            .ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.OrdinalIgnoreCase);

    public async Task MarkExtendedProfileCheckedAsync(long actorId, CancellationToken cancellationToken)
    {
        if (actorId <= 0) return;
        await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(ct);
            if (!await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", ct, (SqliteTransaction)transaction))
                return;
            await using var read = connection.CreateCommand();
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = "SELECT ProfileFieldSourcesJson FROM Actors WHERE Id=$id AND Id>0";
            read.Parameters.AddWithValueSafe("$id", actorId);
            object? raw = await read.ExecuteScalarAsync(ct);
            if (raw is null) return;
            Dictionary<string, ActorProfileFieldSource> sources = ParseSources(raw is DBNull ? null : Convert.ToString(raw));
            if (sources.ContainsKey(ExtendedProfileChecked0043Marker)) return;
            string now = DateTimeOffset.UtcNow.ToString("O");
            sources[ExtendedProfileChecked0043Marker] = new("System", now, false);
            await UpdateAsync(connection, (SqliteTransaction)transaction, actorId, new Dictionary<string, object?> {
                ["ProfileFieldSourcesJson"] = JsonSerializer.Serialize(sources, JsonOptions),
                ["UpdatedAt"] = now,
            }, ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken, maxAttempts: 4);
    }

    /// <summary>
    /// Records a lightweight 30-day cooldown marker in ProfileFieldSourcesJson (zero DB migration)
    /// when a clean batch run found no new metadata across all enabled sources.
    /// </summary>
    public async Task MarkBatchNoMetadataCheckedAsync(long actorId, CancellationToken cancellationToken = default)
    {
        if (actorId <= 0) return;
        await SqliteBusyRetry.ExecuteAsync(async ct => {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(ct);
            if (!await SqlitePriority.ColumnExistsAsync(connection, "Actors", "ProfileFieldSourcesJson", ct, (SqliteTransaction)transaction))
                return;
            await using var read = connection.CreateCommand();
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = "SELECT ProfileFieldSourcesJson FROM Actors WHERE Id=$id AND Id>0";
            read.Parameters.AddWithValueSafe("$id", actorId);
            object? raw = await read.ExecuteScalarAsync(ct);
            if (raw is null) return;
            Dictionary<string, ActorProfileFieldSource> sources = ParseSources(raw is DBNull ? null : Convert.ToString(raw));
            string now = DateTimeOffset.UtcNow.ToString("O");
            sources[BatchNoMetadataCheckedMarker] = new("System", now, false);
            await UpdateAsync(connection, (SqliteTransaction)transaction, actorId, new Dictionary<string, object?> {
                ["ProfileFieldSourcesJson"] = JsonSerializer.Serialize(sources, JsonOptions),
                ["UpdatedAt"] = now,
            }, ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken, maxAttempts: 4);
    }

    internal static bool IsBatchNoMetadataCooldownActive(string? sourcesJson, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(sourcesJson)
            || !sourcesJson.Contains($"\"{BatchNoMetadataCheckedMarker}\"", StringComparison.Ordinal))
            return false;
        Dictionary<string, ActorProfileFieldSource> sources = ParseSources(sourcesJson);
        if (!sources.TryGetValue(BatchNoMetadataCheckedMarker, out ActorProfileFieldSource? entry))
            return false;
        if (!DateTimeOffset.TryParse(entry.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset checkedAt))
            return false;
        return (nowUtc ?? DateTimeOffset.UtcNow) - checkedAt < BatchNoMetadataCooldown;
    }

    private static async Task UpdateAsync(SqliteConnection connection, SqliteTransaction transaction, long actorId,
        IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        string[] allowed = ["Gender", "BirthDate", "HeightCm", "Cup", "BirthPlace", "ActivityPeriod", "Description", "Alias",
            "Measurements", "BloodType", "DebutDate", "SourceUrl", "ProfileFieldSourcesJson", "UpdatedAt"];
        if (values.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal))) throw new InvalidOperationException("Unsupported actor profile field.");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE Actors SET {string.Join(",", values.Keys.Select(key => $"{key}=${key}"))} WHERE Id=$id AND Id>0";
        foreach ((string key, object? value) in values) command.Parameters.AddWithValueSafe($"${key}", value ?? DBNull.Value);
        command.Parameters.AddWithValueSafe("$id", actorId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Actor profile update did not affect exactly one actor.");
    }

    private static async Task<ActorRow?> ReadAsync(SqliteConnection connection, SqliteTransaction transaction, long actorId, bool hasExtended, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        string extendedCols = hasExtended ? ",Measurements,BloodType,DebutDate,SourceUrl" : ",NULL,NULL,NULL,NULL";
        command.CommandText = $"SELECT Alias,BirthDate,Description,HeightCm,Cup,BirthPlace,ActivityPeriod,ProfileFieldSourcesJson,Gender{extendedCols},Name FROM Actors WHERE Id=$id AND Id>0";
        command.Parameters.AddWithValueSafe("$id", actorId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(Text(reader, 0), Text(reader, 1), Text(reader, 2), Int(reader, 3), Text(reader, 4), Text(reader, 5), Text(reader, 6), reader.GetString(7), Int(reader, 8),
                Text(reader, 9), Text(reader, 10), Text(reader, 11), Text(reader, 12), Text(reader, 13) ?? "")
            : null;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync();
        await SqlitePriority.ConfigureConnectionAsync(connection, SqliteOpenMode.ReadWrite);
        return connection;
    }

    internal static Dictionary<string, ActorProfileFieldSource> ParseSources(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.OrdinalIgnoreCase);
        try { return JsonSerializer.Deserialize<Dictionary<string, ActorProfileFieldSource>>(json, JsonOptions) ?? new(StringComparer.OrdinalIgnoreCase); }
        catch (JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    internal static (string? Merged, string? Conflict) MergeAliasesGuarded(string? primaryName, string? existing, IReadOnlyList<string>? incoming)
    {
        if (incoming is null || incoming.Count == 0)
            return (existing, null);

        string primaryCanon = ActorCatalogService.CanonicalKey(primaryName);
        var cleanIncoming = new List<string>();
        var incomingSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in incoming) {
            foreach (string part in ActorCatalogService.SplitAliases(raw)) {
                string trimmed = part.Trim();
                if (trimmed.Length == 0) continue;
                if (ActorNameSanitizer.IsDirtyUiActorName(trimmed) || ActorNameSanitizer.IsAmateurPersonaName(trimmed))
                    continue;
                string canon = ActorCatalogService.CanonicalKey(trimmed);
                if (canon.Length == 0) continue;
                if (primaryCanon.Length > 0 && canon == primaryCanon) continue;
                if (incomingSeen.Add(canon))
                    cleanIncoming.Add(trimmed);
            }
        }

        if (cleanIncoming.Count == 0)
            return (existing, null);
        if (ActorNameSanitizer.IsUltraShortGenericName(primaryName, primaryCanon)
            && cleanIncoming.Any(item => ActorNameSanitizer.IsKanjiFullActorName(item)))
            return (existing, "Alias:ultraShortPrimaryBlocked");
        int incomingKanjiCount = cleanIncoming.Count(item => ActorNameSanitizer.IsKanjiFullActorName(item));
        if (cleanIncoming.Count > MaxIncomingAliasesPerCandidate || incomingKanjiCount > MaxAutoKanjiFullAliases)
            return (existing, $"Alias:tooManyIncoming({cleanIncoming.Count},kanji={incomingKanjiCount})");

        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string part in ActorCatalogService.SplitAliases(existing)) {
            string trimmed = part.Trim();
            if (trimmed.Length == 0) continue;
            string canon = ActorCatalogService.CanonicalKey(trimmed);
            if (canon.Length == 0) continue;
            if (seen.Add(canon)) values.Add(trimmed);
        }
        int existingCount = values.Count;
        foreach (string item in cleanIncoming) {
            string canon = ActorCatalogService.CanonicalKey(item);
            if (seen.Add(canon)) values.Add(item);
        }
        if (values.Count == existingCount)
            return (existing, null);
        int totalKanjiCount = values.Count(item => ActorNameSanitizer.IsKanjiFullActorName(item));
        if (values.Count > MaxTotalAutoAliases || totalKanjiCount > MaxAutoKanjiFullAliases)
            return (existing, $"Alias:limitExceeded({values.Count},kanji={totalKanjiCount})");

        return (string.Join(", ", values), null);
    }

    internal static bool IsValidStoredDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        Match yearMatch = Regex.Match(trimmed, @"^(\d{4})");
        if (yearMatch.Success && int.TryParse(yearMatch.Groups[1].Value, out int year))
            return year is >= 1900 and <= 2100;
        if (DateOnly.TryParse(trimmed, out DateOnly parsed))
            return parsed.Year is >= 1900 and <= 2100;
        return false;
    }

    internal static string? SanitizeStoredDate(string? value) => IsValidStoredDate(value) ? value!.Trim() : null;

    internal static string? NormalizeDate(string? value) =>
        DateOnly.TryParse(value, out DateOnly date) && date.Year is >= 1900 and <= 2100
            ? date.ToString("yyyy-MM-dd")
            : null;
    private static string? NormalizeCup(string? value)
    {
        string? clean = Clean(value, 8)?.ToUpperInvariant().Replace("カップ", "", StringComparison.Ordinal);
        return clean is not null && Regex.IsMatch(clean, "^[A-N]$") ? clean : null;
    }

    public static string? NormalizeMeasurements(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string normalized = ToAsciiWidth(value).Trim();
        normalized = Regex.Replace(normalized, @"[\(（]\s*[A-N]\s*(?:カップ|罩杯)?\s*[\)）]", " ", RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\bcm\b", "", RegexOptions.IgnoreCase).Trim();

        Match bMatch = Regex.Match(normalized, @"(?<![A-Za-z])B\s*[:=]?\s*(\d{2,3})(?![\d.])", RegexOptions.IgnoreCase);
        Match wMatch = Regex.Match(normalized, @"(?<![A-Za-z])W\s*[:=]?\s*(\d{2,3})(?![\d.])", RegexOptions.IgnoreCase);
        Match hMatch = Regex.Match(normalized, @"(?<![A-Za-z])H\s*[:=]?\s*(\d{2,3})(?![\d.])", RegexOptions.IgnoreCase);
        if (bMatch.Success || wMatch.Success || hMatch.Success) {
            int? ParsePart(Match match, out bool invalid)
            {
                invalid = false;
                if (!match.Success) return null;
                if (int.TryParse(match.Groups[1].Value, out int n) && n is >= 40 and <= 200) return n;
                invalid = true;
                return null;
            }
            int? b = ParsePart(bMatch, out bool bBad);
            int? w = ParsePart(wMatch, out bool wBad);
            int? h = ParsePart(hMatch, out bool hBad);
            if (bBad || wBad || hBad) return null;
            return FormatMeasurements(b, w, h);
        }

        Match triple = Regex.Match(normalized, @"^(\d{2,3})\s*[-/・･,\s]+\s*(\d{2,3})\s*[-/・･,\s]+\s*(\d{2,3})$");
        if (triple.Success
            && int.TryParse(triple.Groups[1].Value, out int pb) && pb is >= 40 and <= 200
            && int.TryParse(triple.Groups[2].Value, out int pw) && pw is >= 40 and <= 200
            && int.TryParse(triple.Groups[3].Value, out int ph) && ph is >= 40 and <= 200) {
            return FormatMeasurements(pb, pw, ph);
        }
        return null;
    }

    public static string? FormatMeasurements(int? bust, int? waist, int? hip)
    {
        var parts = new List<string>(3);
        if (bust is >= 40 and <= 200) parts.Add($"B{bust.Value}");
        else if (bust.HasValue) return null;
        if (waist is >= 40 and <= 200) parts.Add($"W{waist.Value}");
        else if (waist.HasValue) return null;
        if (hip is >= 40 and <= 200) parts.Add($"H{hip.Value}");
        else if (hip.HasValue) return null;
        return parts.Count > 0 ? string.Join(" / ", parts) : null;
    }

    public static string? NormalizeBloodType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string clean = ToAsciiWidth(value).Trim().ToUpperInvariant()
            .Replace("TYPE", "", StringComparison.Ordinal)
            .Replace("型", "", StringComparison.Ordinal)
            .Trim();
        return clean is "A" or "B" or "O" or "AB" ? clean : null;
    }

    public static string? NormalizeDebutDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string text = ToAsciiWidth(value).Trim();
        Match ymd = Regex.Match(text, @"(?<y>19\d{2}|20\d{2})\s*[年/\-\.]\s*(?<m>\d{1,2})\s*[月/\-\.]\s*(?<d>\d{1,2})\s*日?");
        if (ymd.Success
            && int.TryParse(ymd.Groups["y"].Value, out int y1)
            && int.TryParse(ymd.Groups["m"].Value, out int m1) && m1 is >= 1 and <= 12
            && int.TryParse(ymd.Groups["d"].Value, out int d1) && d1 is >= 1 and <= 31) {
            try { return new DateOnly(y1, m1, d1).ToString("yyyy-MM-dd"); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        Match ym = Regex.Match(text, @"(?<y>19\d{2}|20\d{2})\s*[年/\-\.]\s*(?<m>\d{1,2})\s*月?");
        if (ym.Success
            && int.TryParse(ym.Groups["y"].Value, out int y2)
            && int.TryParse(ym.Groups["m"].Value, out int m2) && m2 is >= 1 and <= 12) {
            return $"{y2:0000}-{m2:00}";
        }
        Match yOnly = Regex.Match(text, @"^(?<y>19\d{2}|20\d{2})\s*年?$");
        if (yOnly.Success) return yOnly.Groups["y"].Value;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto)
            && dto.Year is >= 1900 and <= 2100
            ? dto.ToString("yyyy-MM-dd")
            : null;
    }

    public static string? NormalizeSourceUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string clean = value.Trim();
        if (clean.Length > 500) return null;
        return Uri.TryCreate(clean, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;
    }

    private static string ToAsciiWidth(string value) =>
        new(value.Select(ch => ch switch {
            >= '０' and <= '９' => (char)(ch - '０' + '0'),
            >= 'Ａ' and <= 'Ｚ' => (char)(ch - 'Ａ' + 'A'),
            >= 'ａ' and <= 'ｚ' => (char)(ch - 'ａ' + 'a'),
            '／' => '/',
            '－' or '‐' or '–' or '—' => '-',
            '：' => ':',
            '（' => '(',
            '）' => ')',
            _ => ch,
        }).ToArray());

    private static string? Clean(string? value, int max) { string? text = value?.Trim(); return string.IsNullOrEmpty(text) ? null : text[..Math.Min(text.Length, max)]; }
    private static bool Same(object? left, object? right) => string.Equals(Convert.ToString(left), Convert.ToString(right), StringComparison.OrdinalIgnoreCase);
    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static int? Int(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
    private sealed record ActorRow(string? Alias, string? BirthDate, string? Description, int? HeightCm, string? Cup, string? BirthPlace, string? ActivityPeriod, string SourcesJson, int? Gender,
        string? Measurements = null, string? BloodType = null, string? DebutDate = null, string? SourceUrl = null, string Name = "");
}
