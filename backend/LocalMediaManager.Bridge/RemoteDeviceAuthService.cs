using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record RemotePairingRequestResponse(
    string PairingId, string DeviceCode, string UserCode, DateTimeOffset ExpiresAt);

public sealed record RemotePairingSummary(
    string PairingId, string DeviceName, string? ConfirmationCode, string Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

public sealed record RemoteDeviceSummary(
    string DeviceId, string DeviceName, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

public sealed record RemoteTokenResponse(
    string AccessToken, DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken, DateTimeOffset RefreshTokenExpiresAt, string DeviceId);

public sealed record RemoteDevicePrincipal(string DeviceId, string DeviceName);

public sealed class RemoteAuthException : Exception
{
    public RemoteAuthException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}

public sealed class RemoteDeviceAuthService
{
    private static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(30);
    // LastUsedAt is an audit hint, not part of authorization. Updating it for
    // every authenticated image request turns a burst of poster loads into a
    // serialized SQLite write stream and makes remote clients wait seconds.
    private static readonly TimeSpan LastUsedTouchInterval = TimeSpan.FromSeconds(30);
    private readonly string _databasePath;
    private readonly ConcurrentDictionary<string, long> _lastUsedTouchTicks = new(StringComparer.Ordinal);

    public RemoteDeviceAuthService(string databasePath) => _databasePath = databasePath;

    public async Task<RemotePairingRequestResponse> CreatePairingRequestAsync(string? deviceName, CancellationToken token)
    {
        string normalizedName = (deviceName ?? string.Empty).Trim();
        if (normalizedName.Length is < 1 or > 128)
            throw new RemoteAuthException(400, "INVALID_DEVICE_NAME", "设备名称必须为 1-128 个字符。");
        string pairingId = Guid.NewGuid().ToString("N");
        string deviceCode = Encode(RandomNumberGenerator.GetBytes(32));
        string userCode = CreateUserCode();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expires = now.Add(PairingLifetime);
        await using var connection = await OpenWriteAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO RemotePairingRequests
              (PairingId,DeviceCodeHash,UserCodeHash,ConfirmationCode,DeviceName,CreatedAt,ExpiresAt,Status)
            VALUES ($id,$device,$user,$code,$name,$created,$expires,'Pending');
            """;
        command.Parameters.AddWithValueSafe("$id", pairingId);
        command.Parameters.AddWithValueSafe("$device", Hash(deviceCode));
        command.Parameters.AddWithValueSafe("$user", Hash(userCode));
        command.Parameters.AddWithValueSafe("$code", userCode);
        command.Parameters.AddWithValueSafe("$name", normalizedName);
        command.Parameters.AddWithValueSafe("$created", now.ToString("O"));
        command.Parameters.AddWithValueSafe("$expires", expires.ToString("O"));
        await command.ExecuteNonQueryAsync(token);
        return new(pairingId, deviceCode, userCode, expires);
    }

    public async Task<IReadOnlyList<RemotePairingSummary>> GetPairingHistoryAsync(int limit, CancellationToken token)
    {
        await using var connection = await OpenReadAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PairingId,DeviceName,CASE WHEN Status='Pending' AND ExpiresAt<=$now THEN NULL ELSE ConfirmationCode END,CASE WHEN Status='Pending' AND ExpiresAt<=$now THEN 'Expired' ELSE Status END,CreatedAt,ExpiresAt FROM RemotePairingRequests ORDER BY CreatedAt DESC LIMIT $limit";
        command.Parameters.AddWithValueSafe("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValueSafe("$limit", Math.Clamp(limit, 1, 200));
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<RemotePairingSummary>();
        while (await reader.ReadAsync(token))
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), ParseTime(reader.GetString(4)), ParseTime(reader.GetString(5))));
        return result;
    }

    public Task<IReadOnlyList<RemotePairingSummary>> GetPendingPairingsAsync(CancellationToken token) => GetPairingHistoryAsync(200, token);

    public async Task ApprovePairingAsync(string pairingId, bool approve, CancellationToken token)
    {
        await using var connection = await OpenWriteAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        string status = await ReadPairingStatusAsync(connection, transaction, pairingId, token);
        if (!status.Equals("Pending", StringComparison.Ordinal))
            throw new RemoteAuthException(409, "PAIRING_NOT_PENDING", "配对请求已处理或已过期。");
        string next = approve ? "Approved" : "Rejected";
        await ExecuteAsync(connection, transaction,
            "UPDATE RemotePairingRequests SET Status=$status, ConfirmationCode=NULL, ApprovedAt=CASE WHEN $status='Approved' THEN $now ELSE ApprovedAt END, RejectedAt=CASE WHEN $status='Rejected' THEN $now ELSE RejectedAt END WHERE PairingId=$id",
            token, ("$status", next), ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$id", pairingId));
        await transaction.CommitAsync(token);
    }

    public async Task<RemoteTokenResponse> CompletePairingAsync(string pairingId, string? deviceCode, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(deviceCode)) throw InvalidCredentials();
        await using var connection = await OpenWriteAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT DeviceCodeHash,Status,ExpiresAt,DeviceName,DeviceId FROM RemotePairingRequests WHERE PairingId=$id";
        command.Parameters.AddWithValueSafe("$id", pairingId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw InvalidCredentials();
        string hash = reader.GetString(0), status = reader.GetString(1), expiresRaw = reader.GetString(2), name = reader.GetString(3);
        string? existingDeviceId = reader.IsDBNull(4) ? null : reader.GetString(4);
        if (!CryptographicEquals(hash, Hash(deviceCode)) || ParseTime(expiresRaw) <= DateTimeOffset.UtcNow)
            throw InvalidCredentials();
        if (status.Equals("Pending", StringComparison.Ordinal))
            throw new RemoteAuthException(409, "PAIRING_PENDING", "配对请求尚未批准。");
        if (!status.Equals("Approved", StringComparison.Ordinal) || existingDeviceId is not null)
            throw InvalidCredentials();
        string deviceId = Guid.NewGuid().ToString("N"), familyId = Guid.NewGuid().ToString("N");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await reader.DisposeAsync();
        await ExecuteAsync(connection, transaction, "INSERT INTO RemoteDevices(DeviceId,DeviceName,Status,CreatedAt) VALUES($id,$name,'Active',$now)", token,
            ("$id", deviceId), ("$name", name), ("$now", now.ToString("O")));
        await ExecuteAsync(connection, transaction, "INSERT INTO RemoteTokenFamilies(FamilyId,DeviceId,CreatedAt) VALUES($family,$device,$now)", token,
            ("$family", familyId), ("$device", deviceId), ("$now", now.ToString("O")));
        RemoteTokenResponse tokens = await InsertTokensAsync(connection, transaction, deviceId, familyId, now, token);
        await ExecuteAsync(connection, transaction, "UPDATE RemotePairingRequests SET Status='Completed',ConfirmationCode=NULL,CompletedAt=$now,DeviceId=$device WHERE PairingId=$id", token,
            ("$now", now.ToString("O")), ("$device", deviceId), ("$id", pairingId));
        await transaction.CommitAsync(token);
        return tokens;
    }

    public async Task<RemoteTokenResponse> RefreshAsync(string? refreshToken, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) throw InvalidCredentials();
        await using var connection = await OpenWriteAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT r.TokenId,r.FamilyId,r.ExpiresAt,r.UsedAt,r.RevokedAt,f.DeviceId,d.Status FROM RemoteRefreshTokens r JOIN RemoteTokenFamilies f ON f.FamilyId=r.FamilyId JOIN RemoteDevices d ON d.DeviceId=f.DeviceId WHERE r.TokenHash=$hash";
        command.Parameters.AddWithValueSafe("$hash", Hash(refreshToken));
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw InvalidCredentials();
        string tokenId = reader.GetString(0), familyId = reader.GetString(1), expires = reader.GetString(2), deviceId = reader.GetString(5);
        bool invalid = !reader.IsDBNull(3) || !reader.IsDBNull(4) || ParseTime(expires) <= DateTimeOffset.UtcNow || !reader.GetString(6).Equals("Active", StringComparison.Ordinal);
        await reader.DisposeAsync();
        if (invalid) {
            await RevokeFamilyAsync(connection, transaction, familyId, token);
            await transaction.CommitAsync(token);
            throw new RemoteAuthException(401, "REFRESH_REUSED", "Refresh Token 无效，设备需要重新配对。");
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await ExecuteAsync(connection, transaction, "UPDATE RemoteRefreshTokens SET UsedAt=$now WHERE TokenId=$id", token, ("$now", now.ToString("O")), ("$id", tokenId));
        RemoteTokenResponse result = await InsertTokensAsync(connection, transaction, deviceId, familyId, now, token);
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task<RemoteDevicePrincipal?> ValidateAccessTokenAsync(string? accessToken, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) return null;
        await using var connection = await OpenReadAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT d.DeviceId,d.DeviceName FROM RemoteAccessTokens a JOIN RemoteDevices d ON d.DeviceId=a.DeviceId JOIN RemoteTokenFamilies f ON f.FamilyId=a.FamilyId WHERE a.TokenHash=$hash AND a.RevokedAt IS NULL AND a.ExpiresAt>$now AND d.Status='Active' AND d.RevokedAt IS NULL AND f.RevokedAt IS NULL";
        command.Parameters.AddWithValueSafe("$hash", Hash(accessToken));
        command.Parameters.AddWithValueSafe("$now", DateTimeOffset.UtcNow.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var principal = new RemoteDevicePrincipal(reader.GetString(0), reader.GetString(1));
        await reader.DisposeAsync();
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        long previous = _lastUsedTouchTicks.GetOrAdd(principal.DeviceId, 0);
        bool shouldTouch = previous == 0
            ? _lastUsedTouchTicks.TryUpdate(principal.DeviceId, nowTicks, 0)
            : nowTicks - previous >= LastUsedTouchInterval.Ticks
              && _lastUsedTouchTicks.TryUpdate(principal.DeviceId, nowTicks, previous);
        // LastUsedAt is audit metadata. Do not make every authenticated image
        // request wait for a RemoteDevices write while background work owns the
        // SQLite writer. Authorization has already succeeded from the read
        // query above; the touch is best-effort and runs independently.
        if (shouldTouch) _ = TouchDeviceInBackgroundAsync(principal.DeviceId);
        return principal;
    }

    public async Task<IReadOnlyList<RemoteDeviceSummary>> ListDevicesAsync(CancellationToken token)
    {
        await using var connection = await OpenReadAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DeviceId,DeviceName,Status,CreatedAt,LastUsedAt,RevokedAt FROM RemoteDevices ORDER BY CreatedAt";
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<RemoteDeviceSummary>();
        while (await reader.ReadAsync(token)) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), ParseTime(reader.GetString(3)), reader.IsDBNull(4) ? null : ParseTime(reader.GetString(4)), reader.IsDBNull(5) ? null : ParseTime(reader.GetString(5))));
        return result;
    }

    public async Task RevokeDeviceAsync(string deviceId, CancellationToken token)
    {
        await using var connection = await OpenWriteAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await ExecuteAsync(connection, transaction, "UPDATE RemoteDevices SET Status='Revoked',RevokedAt=$now WHERE DeviceId=$id", token, ("$now", now.ToString("O")), ("$id", deviceId));
        await ExecuteAsync(connection, transaction, "UPDATE RemoteTokenFamilies SET RevokedAt=$now WHERE DeviceId=$id", token, ("$now", now.ToString("O")), ("$id", deviceId));
        await ExecuteAsync(connection, transaction, "UPDATE RemoteAccessTokens SET RevokedAt=$now WHERE DeviceId=$id", token, ("$now", now.ToString("O")), ("$id", deviceId));
        await transaction.CommitAsync(token);
    }

    private async Task<RemoteTokenResponse> InsertTokensAsync(SqliteConnection c, SqliteTransaction tx, string deviceId, string familyId, DateTimeOffset now, CancellationToken token)
    {
        string access = Encode(RandomNumberGenerator.GetBytes(32)), refresh = Encode(RandomNumberGenerator.GetBytes(48));
        DateTimeOffset accessExpires = now.Add(AccessLifetime), refreshExpires = now.Add(RefreshLifetime);
        await ExecuteAsync(c, tx, "INSERT INTO RemoteAccessTokens(TokenId,FamilyId,DeviceId,TokenHash,CreatedAt,ExpiresAt) VALUES($id,$family,$device,$hash,$now,$expires)", token,
            ("$id", Guid.NewGuid().ToString("N")), ("$family", familyId), ("$device", deviceId), ("$hash", Hash(access)), ("$now", now.ToString("O")), ("$expires", accessExpires.ToString("O")));
        await ExecuteAsync(c, tx, "INSERT INTO RemoteRefreshTokens(TokenId,FamilyId,TokenHash,CreatedAt,ExpiresAt) VALUES($id,$family,$hash,$now,$expires)", token,
            ("$id", Guid.NewGuid().ToString("N")), ("$family", familyId), ("$hash", Hash(refresh)), ("$now", now.ToString("O")), ("$expires", refreshExpires.ToString("O")));
        return new(access, accessExpires, refresh, refreshExpires, deviceId);
    }

    private static async Task<string> ReadPairingStatusAsync(SqliteConnection c, SqliteTransaction tx, string id, CancellationToken token)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Status,ExpiresAt FROM RemotePairingRequests WHERE PairingId=$id";
        cmd.Parameters.AddWithValueSafe("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new RemoteAuthException(404, "PAIRING_NOT_FOUND", "配对请求不存在。");
        string status = reader.GetString(0);
        DateTimeOffset expires = ParseTime(reader.GetString(1));
        await reader.DisposeAsync();
        if (status.Equals("Pending", StringComparison.Ordinal) && expires <= DateTimeOffset.UtcNow) {
            await ExecuteAsync(c, tx, "UPDATE RemotePairingRequests SET Status='Expired' WHERE PairingId=$id AND Status='Pending'", token, ("$id", id));
            return "Expired";
        }
        return status;
    }

    private async Task TouchDeviceAsync(string deviceId, CancellationToken token)
    {
        await using var c = await OpenWriteAsync(token); await using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE RemoteDevices SET LastUsedAt=$now WHERE DeviceId=$id AND Status='Active'"; cmd.Parameters.AddWithValueSafe("$now", DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValueSafe("$id", deviceId); await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task TouchDeviceInBackgroundAsync(string deviceId)
    {
        try { await TouchDeviceAsync(deviceId, CancellationToken.None); }
        catch { /* audit metadata must not fail an otherwise valid request */ }
    }

    private static async Task RevokeFamilyAsync(SqliteConnection c, SqliteTransaction tx, string familyId, CancellationToken token)
    {
        string now = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(c, tx, "UPDATE RemoteTokenFamilies SET RevokedAt=$now WHERE FamilyId=$family", token, ("$now", now), ("$family", familyId));
        await ExecuteAsync(c, tx, "UPDATE RemoteAccessTokens SET RevokedAt=$now WHERE FamilyId=$family", token, ("$now", now), ("$family", familyId));
    }

    private static async Task ExecuteAsync(SqliteConnection c, SqliteTransaction tx, string sql, CancellationToken token, params (string, object)[] values)
    {
        await using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; foreach (var (name, value) in values) cmd.Parameters.AddWithValueSafe(name, value); await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task<SqliteConnection> OpenWriteAsync(CancellationToken token) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private, Pooling = true }.ToString()); await c.OpenAsync(token); await SqlitePriority.ConfigureForegroundConnectionAsync(c, SqliteOpenMode.ReadWrite, token); return c; }
    private async Task<SqliteConnection> OpenReadAsync(CancellationToken token) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = true }.ToString()); await c.OpenAsync(token); await SqlitePriority.ConfigureConnectionAsync(c, SqliteOpenMode.ReadOnly, token); return c; }
    private static RemoteAuthException InvalidCredentials() => new(401, "INVALID_REMOTE_CREDENTIALS", "Remote 凭据无效或已过期。");
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
    private static string CreateUserCode() { const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; byte[] bytes = RandomNumberGenerator.GetBytes(8); return string.Concat(bytes.Select(b => alphabet[b % alphabet.Length])); }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static bool CryptographicEquals(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    private static DateTimeOffset ParseTime(string value) => DateTimeOffset.Parse(value, null, System.Globalization.DateTimeStyles.RoundtripKind);
}
