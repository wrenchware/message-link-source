using System.Text.Json;
using Microsoft.Data.Sqlite;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// The private reading choice's rows as the replica keeps them (<see cref="ReplicatedStateStore.PrivateReading"/>), for
/// <see cref="SharedPrivateReading"/>: what a row says, who is told the moment the replica takes one, and what the
/// server said of a row this device has a write pending for. The replica calls in here from inside its own transaction
/// at the points named below, and everything the choice keeps of its own in the replica's file is written here.
/// </summary>
/// <remarks>
/// <para><b>Told before commit.</b> A move toward private must not wait for the event that follows a sync, so the
/// watcher (<see cref="Follow"/>) is told of a row of its keys as the replica takes it, before its transaction commits
/// and before anything is awaited (one that then fails to commit only leaves the watcher private), and of a newer row
/// passed over for a pending write of this device's (whose words the replica keeps until that write loses: a receipt
/// can go out meanwhile).</para>
/// <para><b>Passed over, kept.</b> For such a row the replica's <c>overtaken</c> entry also keeps whether the newest
/// rev passed over said private (<c>priv</c>), for every private reading row under the profile whether or not a watcher
/// is registered yet: a device that starts with its own "off" still pending sees the newer row in its first sync,
/// before the choice has settled and registered, and the choice reads it on its first look
/// (<see cref="PassedOverPrivateAsync"/>). A connection that ends, or an app that restarts, before the write is
/// answered does not lose what the server said. A write made conditional on a rev says the writer knew every row up to
/// it, so what was passed over at or before that rev is no longer news (<see cref="Knew"/>).</para>
/// </remarks>
internal sealed class PrivateReadingRows(ReplicatedStateStore replica)
{
    /// <summary>The rows a watcher is told of the moment the replica takes them, and how: a boolean row's value, none
    /// for a row that is gone.</summary>
    internal sealed record Watch(HashSet<string> Keys, Action<string, bool?, long, string?> Told)
    {
        // `epoch`: the space the rev belongs to (a snapshot's own, the replica's otherwise), so the watcher keeps a rev
        // and its epoch as one condition.
        public void Tell(string key, byte[]? plain, long rev, string? epoch)
        {
            try { Told(key, Value(plain), rev, epoch); }
            catch (Exception) { /* a watcher that fails must not stop the replica */ }
        }
    }

    private volatile Watch? watched;

    /// <summary>Who is told when a row of its keys is taken from the server (or goes with a snapshot). One watcher at a
    /// time.</summary>
    internal Watch? Watched => watched;

    public void Follow(IEnumerable<string> keys, Action<string, bool?, long, string?> told) => watched = new(new HashSet<string>(keys, StringComparer.Ordinal), told);

    public void Unfollow() => watched = null;

    /// <summary>What a row says: none for no row; otherwise false only for a boolean false, and private (true) for
    /// anything else, a row that cannot be read included.</summary>
    public static bool? Value(byte[]? plain)
    {
        if (plain is null) return null;
        try { return JsonSerializer.Deserialize<bool?>(plain) ?? true; }
        catch (JsonException) { return true; }
    }

    /// <summary>The choice's rows under this profile (none without one), whose passed-over answers the replica keeps
    /// whether or not anyone watches yet.</summary>
    internal static HashSet<string> KeysOf(string? profile) =>
        profile is null ? [] : SharedCategories.PrivateReadingWords.Select(word => SharedCategories.PrivateReadingKey(profile, word)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Of these keys, those a write of this device's is (or was, until the server's row is read back) pending for,
    /// whose newest rev passed over said private or was a delete, with that rev. The row the replica holds for such a
    /// key is this device's own words at an older rev; what the server said is this, and survives a restart.
    /// </summary>
    public Task<IReadOnlyDictionary<string, long>> PassedOverPrivateAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        replica.ReadUnderGateAsync(connection =>
        {
            var found = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var key in keys)
                if (ReplicatedStateStore.Scalar(connection, null, "SELECT rev FROM overtaken WHERE key = $key AND priv = 1", ("$key", key)) is long rev) found[key] = rev;
            return (IReadOnlyDictionary<string, long>)found;
        }, cancellationToken);

    /// <summary>In the replica's transaction: a newer row of the server's passed over for a key with a write pending,
    /// at the rev just noted as overtaken.</summary>
    internal static void KeepPassedOver(SqliteConnection connection, SqliteTransaction transaction, string key, byte[]? plain, long rev) =>
        ReplicatedStateStore.Execute(connection, transaction, "UPDATE overtaken SET priv = $priv WHERE key = $key AND rev = $rev",
            ("$priv", Value(plain) != false ? 1 : 0), ("$key", key), ("$rev", rev));

    /// <summary>In the replica's transaction: a write queued conditional on <paramref name="rev"/>, whose writer knew
    /// every row up to it.</summary>
    internal static void Knew(SqliteConnection connection, SqliteTransaction transaction, string key, long rev) =>
        ReplicatedStateStore.Execute(connection, transaction, "UPDATE overtaken SET priv = NULL WHERE key = $key AND rev <= $rev", ("$key", key), ("$rev", rev));
}
