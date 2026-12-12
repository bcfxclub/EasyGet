using System.Globalization;
using Microsoft.Data.Sqlite;

namespace EasyGet.Services;

/// <summary>Shared SQLite schema and legacy value handling for the history database.</summary>
internal static class HistorySqlite
{
    public static void EnsureTableColumns(
        SqliteConnection connection,
        string tableName,
        IReadOnlyDictionary<string, string> requiredColumns,
        SqliteTransaction? transaction = null)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.Transaction = transaction;
            info.CommandText = $"PRAGMA table_info({tableName})";
            using var reader = info.ExecuteReader();
            while (reader.Read())
                existingColumns.Add(ReadString(reader, "name"));
        }

        foreach (var column in requiredColumns)
        {
            if (existingColumns.Contains(column.Key))
                continue;

            using var alter = connection.CreateCommand();
            alter.Transaction = transaction;
            alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {column.Key} {column.Value}";
            alter.ExecuteNonQuery();
        }
    }

    public static string ReadString(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return string.Empty;

        return reader.GetValue(ordinal)?.ToString() ?? string.Empty;
    }

    public static string ReadString(SqliteDataReader reader, string columnName)
        => ReadString(reader, reader.GetOrdinal(columnName));

    public static long ReadNonNegativeInt64(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return 0;

        var value = reader.GetValue(ordinal);
        var parsed = value switch
        {
            long longValue => longValue,
            int intValue => intValue,
            short shortValue => shortValue,
            byte byteValue => byteValue,
            double doubleValue when doubleValue >= long.MinValue && doubleValue <= long.MaxValue => (long)doubleValue,
            string text when long.TryParse(
                text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var textValue) => textValue,
            _ => 0
        };

        return Math.Max(0, parsed);
    }

    public static long ReadNonNegativeInt64(SqliteDataReader reader, string columnName)
        => ReadNonNegativeInt64(reader, reader.GetOrdinal(columnName));
}
