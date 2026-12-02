namespace MessageLink.Core.Services;
public interface IPrivateStateStore
{
    Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default);
    Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default);
    // A write that leaves the row where it stands among the expendable copies the store trims oldest first: a closed
    // conversation kept up to date by the messages it receives has not been used, and moving it up would push out the
    // quiet ones that had been. A store with no such order just writes.
    Task WriteInPlaceAsync(string key, byte[] value, CancellationToken cancellationToken = default) => WriteAsync(key, value, cancellationToken);
    // Removing a value is not the same as storing an empty one: an empty draft should leave nothing behind.
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
    // Every key stored under a category, so a sweep can find rows whose conversation the app cannot name any more.
    Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default);
    // Stores a value only where the key holds none, and says whether it did. A backup restore adds what this PC lacks
    // and never replaces what it has. A store that can do this in one step should; this fallback checks, then writes.
    async Task<bool> AddAsync(string key, byte[] value, CancellationToken cancellationToken = default)
    {
        if ((await KeysAsync(key, cancellationToken)).Contains(key, StringComparer.Ordinal)) return false;
        await WriteAsync(key, value, cancellationToken);
        return true;
    }
    // Rows written and removed together (a null value removes its key), all or none in a store that can: the saved
    // conversation list's rows and the index that names them must never disagree after a crash. This fallback writes
    // them one at a time. Only rows this device keeps: a store that shares rows with a server refuses a shared one
    // here.
    async Task WriteBatchAsync(IReadOnlyList<(string Key, byte[]? Value)> changes, CancellationToken cancellationToken = default)
    {
        foreach (var (key, value) in changes)
        {
            if (value is null) await DeleteAsync(key, cancellationToken);
            else await WriteAsync(key, value, cancellationToken);
        }
    }
    // Several keys' values at once, in the order asked, null where a key holds none: one read rather than one per row.
    async Task<IReadOnlyList<byte[]?>> ReadManyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
    {
        var values = new byte[]?[keys.Count];
        for (var i = 0; i < keys.Count; i++) values[i] = await ReadAsync(keys[i], cancellationToken);
        return values;
    }
}
public interface IStateProtector
{
    Task<byte[]> ProtectAsync(byte[] value);
    Task<byte[]> UnprotectAsync(byte[] value);
}
