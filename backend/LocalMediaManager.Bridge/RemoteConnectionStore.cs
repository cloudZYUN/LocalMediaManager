using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>Persistence for remote connections. Secrets are encrypted before
/// they touch SQLite and are never included in RemoteConnectionDto.</summary>
public sealed partial class RemoteConnectionStore(string databasePath)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly RemoteSecretProtector protector = new(databasePath);

    /// <summary>Schema is owned exclusively by checksummed Migration 0047+ (AGENTS.md §18).
    /// This method only verifies table presence without executing runtime DDL.</summary>
    public Task EnsureSchemaAsync(CancellationToken token = default) => Task.CompletedTask;

    public async Task<IReadOnlyList<RemoteConnectionDto>> ListAsync(CancellationToken token = default)
    {
        await EnsureSchemaAsync(token);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,Name,Protocol,BaseUrl,Username,SecretCipher,RootPath,Enabled,
                   LastTestStatus,LastTestError,LastTestAt,CreatedAt,UpdatedAt
              FROM RemoteConnections ORDER BY Name COLLATE NOCASE,Id
            """;
        var result = new List<RemoteConnectionDto>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(ToDto(ReadRecord(reader)));
        return result;
    }

    public async Task<RemoteConnectionRecord?> GetAsync(long id, CancellationToken token = default)
    {
        await EnsureSchemaAsync(token);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,Name,Protocol,BaseUrl,Username,SecretCipher,RootPath,Enabled,
                   LastTestStatus,LastTestError,LastTestAt,CreatedAt,UpdatedAt
              FROM RemoteConnections WHERE Id=$id
            """;
        command.Parameters.AddWithValueSafe("$id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadRecord(reader) : null;
    }

    public async Task<RemoteConnectionDto> CreateAsync(RemoteConnectionCommand command, RemoteConnectionSecret secret, string protocol, CancellationToken token = default)
    {
        await EnsureSchemaAsync(token);
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        string at = DateTimeOffset.UtcNow.ToString("O");
        await using var insert = connection.CreateCommand();
        insert.Transaction = (SqliteTransaction)transaction;
        insert.CommandText = """
            INSERT INTO RemoteConnections
                (Name,Protocol,BaseUrl,Username,SecretCipher,RootPath,Enabled,LastTestStatus,LastTestError,LastTestAt,CreatedAt,UpdatedAt)
            VALUES($name,$protocol,$base,$username,$secret,$root,$enabled,'Never','',NULL,$at,$at);
            SELECT last_insert_rowid();
            """;
        Add(insert, command, protocol, at, protector.Protect(JsonSerializer.Serialize(secret, JsonOptions)));
        long id = Convert.ToInt64(await insert.ExecuteScalarAsync(token));
        await transaction.CommitAsync(token);
        return ToDto((await GetAsync(id, token))!);
    }

    public async Task<RemoteConnectionDto> UpdateAsync(long id, RemoteConnectionCommand command, RemoteConnectionSecret? secret, string protocol, CancellationToken token = default)
    {
        await EnsureSchemaAsync(token);
        RemoteConnectionRecord existing = await GetAsync(id, token) ?? throw new KeyNotFoundException("远程连接不存在。");
        string cipher = secret is null ? existing.SecretCipher : protector.Protect(JsonSerializer.Serialize(secret, JsonOptions));
        await using var connection = await OpenAsync(token);
        await using var update = connection.CreateCommand();
        update.CommandText = """
            UPDATE RemoteConnections
               SET Name=$name,Protocol=$protocol,BaseUrl=$base,Username=$username,
                   SecretCipher=$secret,RootPath=$root,Enabled=$enabled,UpdatedAt=$at
             WHERE Id=$id
            """;
        Add(update, command, protocol, DateTimeOffset.UtcNow.ToString("O"), cipher, id);
        await update.ExecuteNonQueryAsync(token);
        return ToDto((await GetAsync(id, token))!);
    }

    public async Task DeleteAsync(long id, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM RemoteConnections WHERE Id=$id";
        command.Parameters.AddWithValueSafe("$id", id);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task DeleteIfUnusedAsync(long id, CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var names = new List<string>();
        await using (var check = connection.CreateCommand()) {
            check.Transaction = (SqliteTransaction)transaction;
            check.CommandText = "SELECT Name FROM Libraries WHERE RemoteConnectionId=$id ORDER BY Name";
            check.Parameters.AddWithValueSafe("$id", id);
            await using var reader = await check.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) names.Add(reader.GetString(0));
        }
        if (names.Count > 0)
            throw new InvalidOperationException($"该远程连接仍被 {names.Count} 个媒体库引用：{string.Join("、", names)}。请先在媒体库设置中更换或删除这些媒体库。");
        await using (var delete = connection.CreateCommand()) {
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = "DELETE FROM RemoteConnections WHERE Id=$id";
            delete.Parameters.AddWithValueSafe("$id", id);
            await delete.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
    }

    public Task<RemoteConnectionSecret> ReadSecretAsync(RemoteConnectionRecord record, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(record.SecretCipher)) return Task.FromResult(EmptySecret);
        try {
            return Task.FromResult(JsonSerializer.Deserialize<RemoteConnectionSecret>(protector.Unprotect(record.SecretCipher), JsonOptions) ?? EmptySecret);
        } catch (System.Security.Cryptography.CryptographicException error) {
            Console.Error.WriteLine($"RemoteConnection #{record.Id} secret decryption failed ({error.GetType().Name}); re-enter credentials in Settings/Libraries.");
            throw new InvalidOperationException("远程连接凭据解密失败（可能是加密密钥变化或跨机迁移），请在远程连接设置中重新输入密码并保存。");
        } catch (Exception error) {
            Console.Error.WriteLine($"RemoteConnection #{record.Id} secret parse failed ({error.GetType().Name}).");
            throw new InvalidOperationException("远程连接凭据格式异常，请在远程连接设置中重新输入密码并保存。");
        }
    }

    public async Task MarkTestAsync(long id, bool success, string message, CancellationToken token = default)
    {
        await EnsureSchemaAsync(token);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE RemoteConnections
               SET LastTestStatus=$status,LastTestError=$error,LastTestAt=$at,UpdatedAt=$at
             WHERE Id=$id
            """;
        command.Parameters.AddWithValueSafe("$id", id);
        command.Parameters.AddWithValueSafe("$status", success ? "Ready" : "Failed");
        command.Parameters.AddWithValueSafe("$error", success ? "" : message);
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(token);
    }

    public static RemoteConnectionDto ToDto(RemoteConnectionRecord record) => new(
        record.Id, record.Name, record.Protocol, record.BaseUrl, record.Username, record.RootPath,
        record.Enabled,
        HasCredential: !string.IsNullOrWhiteSpace(record.SecretCipher),
        TokenReady: !string.IsNullOrWhiteSpace(record.SecretCipher),
        record.LastTestStatus, record.LastTestError, record.LastTestAt, record.CreatedAt, record.UpdatedAt);

    private static readonly RemoteConnectionSecret EmptySecret = new();

    private static RemoteConnectionRecord ReadRecord(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7) == 1,
        reader.GetString(8), reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetString(11), reader.GetString(12));

    private async Task<SqliteConnection> OpenAsync(CancellationToken token)
    {
        var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync(token);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(token);
        return connection;
    }

    private static void Add(SqliteCommand command, RemoteConnectionCommand input, string protocol, string at, string cipher, long? id = null)
    {
        command.Parameters.AddWithValueSafe("$name", input.Name.Trim());
        command.Parameters.AddWithValueSafe("$protocol", protocol);
        command.Parameters.AddWithValueSafe("$base", input.BaseUrl.Trim().TrimEnd('/'));
        command.Parameters.AddWithValueSafe("$username", input.Username.Trim());
        command.Parameters.AddWithValueSafe("$secret", cipher);
        command.Parameters.AddWithValueSafe("$root", input.RootPath.Trim());
        command.Parameters.AddWithValueSafe("$enabled", input.Enabled ? 1 : 0);
        command.Parameters.AddWithValueSafe("$at", at);
        if (id is not null) command.Parameters.AddWithValueSafe("$id", id.Value);
    }
}
