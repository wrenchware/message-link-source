using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

// The server page's Hermes file library (IHermesFiles, #239): every file both ways, its bytes for Download, Delete, and the space limit. All of it reads and
// changes the one file store (HermesFiles), so the page's space bar and an upload's refusal never count differently.
internal sealed partial class HermesBackend : IHermesFiles
{
    public async Task<HermesFilesState> FilesAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        var (used, limit) = files.Usage;
        return new([.. files.List().Select(f => new HermesFileRow(f.Id, f.Profile, Title(f.Profile), f.Name, f.MimeType, f.Size, f.FromHermes, f.At))], used, limit);
    }

    public async Task<HermesFileContent?> ReadFileAsync(string id, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        if (files.Find(id) is not { } file || await files.ReadAsync(id).ConfigureAwait(false) is not { } bytes) return null;
        return new(file.Name, file.MimeType, bytes);
    }

    /// <summary>
    /// The message that carried the file is marked first, then the file goes: a crash between the two leaves a file no message names, which the next start
    /// removes (HermesFiles.LoadAsync). A set-up profile's thread is the one held here; a removed profile's is read from disk and saved back, under the gate,
    /// as nothing else writes it.
    /// </summary>
    public async Task<bool> DeleteFileAsync(string id, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        // A set-up profile's thread that couldn't be read is read again first, as a send's is.
        if (files.Find(id) is { } asked && Has(asked.Profile)) await ReadHeldThreadAsync(asked.Profile, cancellationToken).ConfigureAwait(false);
        string? changed = null;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (files.Find(id) is not { } file) return false;
                var profile = file.Profile;
                // The thread held here when there is one (a removed profile's stays in memory, and is the one brought back if it is added again), else the one
                // on disk. One that couldn't be read is refused: its message would keep naming the file, its bytes gone.
                var held = threads.ContainsKey(profile) || Has(profile);
                var thread = held ? store.ThreadHeld(profile) ? null : Thread(profile) : await store.ReadThreadAsync(profile).ConfigureAwait(false);
                if (thread is null && store.ThreadHeld(profile)) throw new IOException("hermes_store_unreadable");
                // The message naming the file, marked now, or by an earlier try whose bytes couldn't go: either way the clients are told, once it is saved.
                if (thread?.Messages.FirstOrDefault(m => m.Files?.Any(f => f.Id == id) == true) is { } message)
                {
                    if (message.Files!.Any(f => f.Id == id && f.Deleted is null))
                    {
                        var now = clock.GetUtcNow();
                        var marked = message with { Files = [.. message.Files!.Select(f => f.Id == id ? f with { Deleted = now } : f)] };
                        var next = thread with { Messages = [.. thread.Messages.Select(m => m.Id == message.Id ? marked : m)] };
                        await store.SaveThreadAsync(next).ConfigureAwait(false);
                        if (held) threads[profile] = next;
                    }
                    if (Has(profile)) changed = message.Id;
                }
                await files.DeleteAsync(id).ConfigureAwait(false);
                log($"hermes files outcome=deleted profile={Tag(profile)} bytes={file.Size}");
            }
            finally { gate.Release(); }
        }
        finally
        {
            // Told even when the bytes couldn't go: the message is already saved as deleted.
            if (changed is not null)
            {
                var chatId = HermesIds.Chat(HermesIds.ProfileOf(changed)!);
                realtime.TryWrite(new(RealtimeKind.MessageChanged, chatId, [changed], false, clock.GetUtcNow()));
                realtime.TryWrite(new(RealtimeKind.ChatChanged, null, [chatId], null, clock.GetUtcNow()));
            }
        }
        return true;
    }

    /// <summary>The most the owner may set: well past any disk this runs on, so the number stays a plain one.</summary>
    internal const long MaxFilesLimit = 1L << 50;

    public async Task SetFilesLimitAsync(long bytes, CancellationToken cancellationToken = default)
    {
        if (bytes is < 0 or > MaxFilesLimit) throw new ArgumentOutOfRangeException(nameof(bytes));
        await LoadAsync().ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = settings with { FilesLimit = bytes == HermesFiles.DefaultLimit ? null : bytes };
            await store.SaveSettingsAsync(next).ConfigureAwait(false);
            settings = next;
            files.Limit = bytes;
        }
        finally { gate.Release(); }
        log($"hermes files limit={bytes}");
    }
}
