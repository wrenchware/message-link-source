using Microsoft.Data.Sqlite;
using MessageLink.Core.Services;

namespace MessageLink.Storage;

/// <summary>
/// The photos and files of a server's scheduled messages, in a database of their own (scheduled-files.db) beside the
/// server's other protected data. Each is kept sealed (<see cref="IStateProtector"/>) under its message's id and its
/// place in it, from Schedule until the message leaves the schedule; nothing evicts them, so a message never goes
/// without a file it was scheduled with. <see cref="Capacity"/> bounds them all together, and a schedule past it is
/// refused.
/// </summary>
/// <remarks>
/// A message's files are put <c>pending</c> before its row is committed, and confirmed after: a server that stopped
/// between the two finds them pending at its start and keeps those whose message is in its schedule
/// (ServerScheduledSends). Ids are the schedule's own (made from a client's operation id), never a name.
/// </remarks>
public sealed partial class ScheduledFileStore(string path, IStateProtector protector, long capacity = ScheduledFileStore.DefaultCapacity)
{
    public const long DefaultCapacity = 1024L * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1);

    public long Capacity => capacity;

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(command.ExecuteScalar());
            if (version > 1) throw new InvalidDataException("Scheduled files require a newer server.");
            if (version == 0)
            {
                command.CommandText = """
                    PRAGMA auto_vacuum=INCREMENTAL;
                    CREATE TABLE IF NOT EXISTS files(id TEXT NOT NULL, place INTEGER NOT NULL, payload BLOB NOT NULL, bytes INTEGER NOT NULL, pending INTEGER NOT NULL, PRIMARY KEY(id, place));
                    PRAGMA user_version=1;
                    """;
                command.ExecuteNonQuery();
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private async Task<T> UnderGateAsync<T>(Func<SqliteConnection, T> work, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            return await Task.Run(() =>
            {
                using var connection = Open();
                return work(connection);
            }, CancellationToken.None);
        }
        finally { gate.Release(); }
    }

    /// <summary>The bytes every kept file holds, before sealing.</summary>
    public Task<long> UsedAsync(CancellationToken token = default) =>
        File.Exists(path) ? UnderGateAsync(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(SUM(bytes), 0) FROM files";
            return Convert.ToInt64(command.ExecuteScalar());
        }, token) : Task.FromResult(0L);

    /// <summary>Keeps a message's files, pending until <see cref="ConfirmAsync"/>, in place of any it had. Throws when
    /// they could not be kept; then none is.</summary>
    public async Task PutAsync(string id, IReadOnlyList<byte[]> files, CancellationToken token = default)
    {
        var sealedFiles = new List<(byte[] Payload, long Bytes)>(files.Count);
        foreach (var file in files) sealedFiles.Add((await protector.ProtectAsync(file), file.LongLength));
        await UnderGateAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "DELETE FROM files WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO files VALUES($id,$place,$payload,$bytes,1)";
            var place = command.Parameters.Add("$place", SqliteType.Integer);
            var payload = command.Parameters.Add("$payload", SqliteType.Blob);
            var bytes = command.Parameters.Add("$bytes", SqliteType.Integer);
            for (var index = 0; index < sealedFiles.Count; index++)
            {
                place.Value = index; payload.Value = sealedFiles[index].Payload; bytes.Value = sealedFiles[index].Bytes;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return true;
        }, token);
    }

    /// <summary>The message's row is committed: its files are its own now.</summary>
    public Task ConfirmAsync(IReadOnlyCollection<string> ids) => ids.Count == 0 ? Task.CompletedTask : UnderGateAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE files SET pending=0 WHERE id=$id";
        var id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var each in ids) { id.Value = each; command.ExecuteNonQuery(); }
        transaction.Commit();
        return true;
    });

    /// <summary>A file's bytes, or null when it is not kept.</summary>
    public async Task<byte[]?> ReadAsync(string id, int place, CancellationToken token = default)
    {
        if (!File.Exists(path)) return null;
        var payload = await UnderGateAsync(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload FROM files WHERE id=$id AND place=$place";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$place", place);
            return command.ExecuteScalar() as byte[];
        }, token);
        return payload is null ? null : await protector.UnprotectAsync(payload);
    }

    /// <summary>Removes the files of every message named. Removing what is not kept changes nothing.</summary>
    public Task RemoveAsync(IReadOnlyCollection<string> ids) => ids.Count == 0 || !File.Exists(path) ? Task.CompletedTask : UnderGateAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "DELETE FROM files WHERE id=$id";
        var id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var each in ids) { id.Value = each; command.ExecuteNonQuery(); }
        transaction.Commit();
        command.CommandText = "PRAGMA incremental_vacuum";
        command.Transaction = null;
        command.ExecuteNonQuery();
        return true;
    });

    /// <summary>Every message whose files are kept, and whether they are still pending (put, and their message not yet
    /// confirmed).</summary>
    public Task<IReadOnlyList<(string Id, bool Pending)>> HeldAsync() => !File.Exists(path) ? Task.FromResult<IReadOnlyList<(string, bool)>>([]) : UnderGateAsync<IReadOnlyList<(string, bool)>>(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, MAX(pending) FROM files GROUP BY id";
        using var rows = command.ExecuteReader();
        var ids = new List<(string, bool)>();
        while (rows.Read()) ids.Add((rows.GetString(0), rows.GetInt64(1) != 0));
        return ids;
    });
}
