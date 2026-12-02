using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>One row of a <see cref="ReplicaCategory{T}"/>: its value and the rev it has from the server (0 for a row
/// written here and not yet taken back).</summary>
internal sealed record ReplicaRow<T>(T Value, long Rev);

/// <summary>
/// One category of the replica as a client's own feature reads it, the client's side of the server's
/// <c>SharedSpaceView</c>: the scheduled sends, the unsettled ones and the repeats (rows the server writes), and the
/// stand-ins this device keeps. A row counts only when its value can be read as one of the feature's (<c>read</c>
/// answers null for one that cannot) and it sits under the key its own id gives it under the profile asked for: the
/// in-process app's whole-list rows share these prefixes under another key, and another profile's rows are not this
/// one's. A feature names a profile and gets typed rows; it never sees a key.
/// </summary>
/// <param name="prefix">The category's key prefix, with its colon.</param>
/// <param name="read">A row's value, or null when it is not one of the category's.</param>
/// <param name="keyOf">The key a value's row has under a profile.</param>
internal sealed class ReplicaCategory<T>(string prefix, Func<byte[], T?> read, Func<string, T, string> keyOf) where T : class
{
    /// <summary>A category of shared rows: each under <see cref="SharedCategories.KeyOf"/> of the profile and the id
    /// <paramref name="idOf"/> gives its value.</summary>
    public static ReplicaCategory<T> Shared(string category, Func<byte[], T?> read, Func<T, string> idOf) =>
        new(category + ":", read, (profile, value) => SharedCategories.KeyOf(profile, category, idOf(value)));

    public string Prefix => prefix;

    public bool Holds(string key) => key.StartsWith(prefix, StringComparison.Ordinal);

    /// <summary>This profile's rows of the category in the replica, in the replica's order.</summary>
    public async Task<IReadOnlyList<ReplicaRow<T>>> RowsAsync(ReplicatedStateStore replica, string profile, CancellationToken cancellationToken = default) =>
        Take(await replica.ReadPrefixWithRevAsync(prefix, cancellationToken).ConfigureAwait(false), profile);

    /// <summary>Of these rows, the profile's that can be read, in their order.</summary>
    public IReadOnlyList<ReplicaRow<T>> Take(IEnumerable<(string Key, byte[] Value, long Rev)> rows, string profile)
    {
        var taken = new List<ReplicaRow<T>>();
        foreach (var (key, value, rev) in rows)
            if (read(value) is { } item && string.Equals(key, keyOf(profile, item), StringComparison.Ordinal)) taken.Add(new(item, rev));
        return taken;
    }
}
