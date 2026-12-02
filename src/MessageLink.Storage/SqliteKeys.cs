using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MessageLink.Storage;

/// <summary>Reads of a key-and-payload table (state.db's, a replica's) by many keys at once.</summary>
public static class SqliteKeys
{
    /// <summary>
    /// The payload of each of <paramref name="keys"/> that <paramref name="table"/> holds, in one statement: the keys
    /// go over as one JSON array rather than a parameter each, so a list of two thousand conversations is one read.
    /// <paramref name="where"/> narrows the rows further (a condition and <c>AND</c>, or empty).
    /// </summary>
    public static Dictionary<string, byte[]> Payloads(SqliteConnection connection, string table, string where, IReadOnlyList<string> keys)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT key, payload FROM {table} WHERE {where} key IN (SELECT value FROM json_each($keys))";
        command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        while (reader.Read()) found[reader.GetString(0)] = (byte[])reader[1];
        return found;
    }
}
