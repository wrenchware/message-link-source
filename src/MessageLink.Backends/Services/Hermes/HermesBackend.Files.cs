using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

// The server page's Hermes file library (IHermesFiles): every file both ways, its bytes for Download, Delete, and the
// space limit. All of it reads and changes the one file store the thread commit keeps, so the page's space bar and an
// upload's refusal never count differently, and a file is listed or removed only as the message naming it is saved
// (HermesThreadCommit).
internal sealed partial class HermesBackend : IHermesFiles
{
    public async Task<HermesFilesState> FilesAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        var (used, limit) = threads.FilesUsage;
        return new([.. threads.ListFiles().Select(f => new HermesFileRow(f.Id, f.Profile, Title(f.Profile), f.Name, f.MimeType, f.Size, f.FromHermes, f.At))], used, limit);
    }

    public async Task<HermesFileContent?> ReadFileAsync(string id, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        if (threads.FindFile(id) is not { } file || await threads.ReadFileAsync(id).ConfigureAwait(false) is not { } bytes) return null;
        return new(file.Name, file.MimeType, bytes);
    }

    public async Task<HermesFilesDeleted> DeleteFilesAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        // A set-up profile's thread that couldn't be read is read again first, as a send's is.
        foreach (var profile in ids.Select(threads.FindFile).OfType<HermesFile>().Select(f => f.Profile).Distinct(StringComparer.Ordinal).Where(Has).ToArray())
            await ReadHeldThreadAsync(profile, cancellationToken).ConfigureAwait(false);
        return await threads.DeleteFilesAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The most the server's owner may set: well past any disk this runs on, so the number stays a plain
    /// one.</summary>
    internal const long MaxFilesLimit = 1L << 50;

    public async Task SetFilesLimitAsync(long bytes, CancellationToken cancellationToken = default)
    {
        if (bytes is < 0 or > MaxFilesLimit) throw new ArgumentOutOfRangeException(nameof(bytes));
        await LoadAsync().ConfigureAwait(false);
        await threads.HoldAsync(async _ =>
        {
            var next = settings with { FilesLimit = bytes == HermesThreadCommit.DefaultFilesLimit ? null : bytes };
            await store.SaveSettingsAsync(next).ConfigureAwait(false);
            settings = next;
            threads.FilesLimit = bytes;
        }, cancellationToken).ConfigureAwait(false);
        log($"hermes files limit={bytes}");
    }
}
