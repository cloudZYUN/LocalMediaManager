using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

/// <summary>SQLite parameter helpers. Microsoft.Data.Sqlite rejects a CLR
/// <c>null</c> parameter value; nullable scan fields must bind as DBNull.</summary>
public static class SqliteValueExtensions
{
    public static SqliteParameter AddWithValueSafe(this SqliteParameterCollection parameters, string name, object? value) =>
        parameters.AddWithValue(name, value ?? DBNull.Value);
}
