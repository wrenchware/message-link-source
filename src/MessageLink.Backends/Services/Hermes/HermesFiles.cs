namespace MessageLink.App.Services.Hermes;

/// <summary>A file kept for Hermes, either way: its profile, its name and type as shown, its size, which side sent it and when it arrived.</summary>
public sealed record HermesFile(string Id, string Profile, string Name, string MimeType, long Size, bool FromHermes, DateTimeOffset At);

/// <summary>Every file kept for Hermes, as saved (sealed) beside the threads.</summary>
public sealed record HermesFileIndex(IReadOnlyList<HermesFile> Files);

internal sealed partial class HermesThreadCommit
{
    /// <summary>
    /// Every file Hermes and the owner send each other (#237): pictures sent to Hermes, files Hermes sends through its report token. One index for all of them, so
    /// the space they take is counted in one place and the page's list, a send's refusal and an upload's refusal can't disagree. The bytes are sealed one file
    /// each (<see cref="HermesStore"/>'s media), the index beside them. A thread's message names a file by its id; the file's own record is here.
    /// </summary>
    /// <remarks>
    /// When it is full, a new file is refused and nothing old is removed (owner, 2026-11-30): room is made by deleting files. A file's bytes are written before the
    /// index names it, so a crash between the two leaves at most a file nobody counts, never a listed file without bytes. Saves are one at a time; reads need no
    /// turn. The index is built once from the threads the first time a server runs it (the pictures sent before it existed), under the thread commit's gate. Which
    /// message names a file, and so when a file is listed or removed, is the thread commit's to settle (#261): nothing else calls Commit or DeleteAsync.
    /// </remarks>
    private sealed class HermesFiles(HermesStore store, Action<string> log)
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private HermesFile[] files = [];
        private volatile bool ready;

        public long Limit { get; set; } = DefaultFilesLimit;

        /// <summary>Whether the index has been read; until it has, no file can be kept.</summary>
        public bool Ready => ready;

        /// <summary>Every file kept, newest first.</summary>
        // Files kept whose message isn't saved yet (a send or an upload under way): counted in the space, but not listed, found or deletable from the page until
        // Commit, so the page can't delete one its message is about to name (code review, 2026-11-30). In memory: a start finds such a file unnamed and removes it.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> pending = new(StringComparer.Ordinal);

        /// <summary>The message naming this file is saved: the page may list it now.</summary>
        public void Commit(string id) => pending.TryRemove(id, out _);

        /// <summary>Whether this file is kept with no saved message naming it yet.</summary>
        public bool Pending(string id) => pending.ContainsKey(id);

        public IReadOnlyList<HermesFile> List() => [.. Volatile.Read(ref files).Where(f => !pending.ContainsKey(f.Id)).OrderByDescending(f => f.At).ThenBy(f => f.Id, StringComparer.Ordinal)];

        /// <summary>The bytes all the files take, and the space they may.</summary>
        public (long Used, long Limit) Usage => (Volatile.Read(ref files).Sum(f => f.Size), Limit);

        public HermesFile? Find(string id) => pending.ContainsKey(id) ? null : Volatile.Read(ref files).FirstOrDefault(f => f.Id == id);

        /// <summary>
        /// Reads the index and makes it agree with the threads and the bytes on disk, once, before any file can be kept (so nothing is half-kept meanwhile). A
        /// file a message names but the index doesn't (its bytes there) is counted; with every saved thread read, a file no message names is forgotten (a crash
        /// between keeping it and saving its message) and bytes nothing names are removed (a crash before the index named them). With no index yet (a server's
        /// first start with files), every thread with files is saved again too, in the shape with files (#242).
        /// </summary>
        /// <remarks>
        /// Under the thread commit's gate, which every thread save holds (HermesThreadCommit, whose private part this is). A profile set up here is the backend's: its thread is taken from <paramref name="loaded"/>
        /// (null when the backend couldn't read it), never read here, so the backend's hold on an unreadable file and its copy in memory stay its own. A removed
        /// profile's thread stays on disk and is read here. A thread that couldn't be read leaves the index as it was but for what it can add, until a later start.
        /// An index that couldn't be read is asked for again at the next call.
        /// </remarks>
        public async Task LoadAsync(Func<string, bool> setUp, Func<string, HermesThread?> loaded)
        {
            if (ready) return;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ready) return;
                var index = await store.ReadFileIndexAsync().ConfigureAwait(false);
                if (index is null && store.FileIndexHeld) return;
                var first = index is null;
                var named = new Dictionary<string, HermesFile>(StringComparer.Ordinal);
                // A thread set aside as unreadable is kept to be recovered by hand, and the files its messages name with it.
                var complete = !store.HasSetAsideThreads();
                // No save can be under way before this load: whatever was being written was cut off.
                var leftovers = store.DeleteMediaLeftovers();
                foreach (var profile in store.SavedThreadProfiles())
                {
                    // A held thread may stand in memory as an empty new one (a list drawn meanwhile): it names nothing, so it counts as unread.
                    var thread = !setUp(profile) ? await store.ReadThreadAsync(profile).ConfigureAwait(false) : store.ThreadHeld(profile) ? null : loaded(profile);
                    if (thread is null)
                    {
                        complete = false;
                        continue;
                    }
                    var any = false;
                    foreach (var message in thread.Messages)
                        foreach (var file in message.Files ?? [])
                        {
                            any = true;
                            // Deleted on the page: its message says so, and its bytes are not kept (a crash between the two leaves them to be removed here).
                            if (file.Deleted is not null) continue;
                            named.TryAdd(file.Id, new(file.Id, profile, file.Name ?? HermesBackend.PictureName(file.MimeType, message.At), file.MimeType, file.Size, !message.Outgoing, message.At));
                        }
                    if (first && any && !store.ThreadHeld(profile)) await store.SaveThreadAsync(thread).ConfigureAwait(false);
                }
                var listed = (index?.Files ?? []).DistinctBy(f => f.Id).ToList();
                var forgotten = complete ? listed.RemoveAll(f => !named.ContainsKey(f.Id)) : 0;
                var known = listed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                var adopted = named.Values.Where(f => !known.Contains(f.Id) && store.MediaExists(f.Id)).ToArray();
                listed.AddRange(adopted);
                if (first || forgotten > 0 || adopted.Length > 0) await store.SaveFileIndexAsync(new(listed)).ConfigureAwait(false);
                var swept = 0;
                if (complete)
                {
                    known = listed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var id in store.SavedMediaIds().Where(id => !known.Contains(id)))
                    {
                        store.DeleteMedia(id);
                        swept++;
                    }
                }
                Volatile.Write(ref files, [.. listed]);
                ready = true;
                log($"hermes files loaded files={listed.Count} bytes={listed.Sum(f => f.Size)} built={(first ? 1 : 0)} adopted={adopted.Length} forgotten={forgotten} swept={swept}" + (leftovers > 0 ? $" leftovers={leftovers}" : "")
                    + (complete ? "" : " complete=0"));
            }
            finally { gate.Release(); }
        }

        /// <summary>
        /// Keeps a file, named and typed as given (already cleaned), and answers its record; null when the space left can't hold it. Throws when the index can't be
        /// written (nothing is then kept).
        /// </summary>
        public async Task<HermesFile?> SaveAsync(string profile, string name, string mimeType, bool fromHermes, byte[] bytes, DateTimeOffset at)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ready) throw new IOException("hermes_files_unavailable");
                var used = files.Sum(f => f.Size);
                if (used + bytes.LongLength > Limit)
                {
                    log($"hermes files outcome=space_full profile={HermesBackend.Tag(profile)} bytes={bytes.LongLength} used={used} limit={Limit}");
                    return null;
                }
                var file = new HermesFile(HermesStore.NewMediaId(), profile, name, mimeType, bytes.LongLength, fromHermes, at);
                await store.SaveMediaAsync(file.Id, bytes).ConfigureAwait(false);
                HermesFile[] next = [.. files, file];
                try { await store.SaveFileIndexAsync(new(next)).ConfigureAwait(false); }
                catch
                {
                    store.DeleteMedia(file.Id);
                    throw;
                }
                pending[file.Id] = 0;
                Volatile.Write(ref files, next);
                return file;
            }
            finally { gate.Release(); }
        }

        /// <summary>A file's bytes; null when it isn't kept, or couldn't be read.</summary>
        public Task<byte[]?> ReadAsync(string id) => store.ReadMediaAsync(id);

        /// <summary>
        /// Forgets a file and removes its bytes; answers its record, or null when it wasn't kept. Throws when the bytes can't be removed (nothing changes),
        /// or when the index can't be written (forgotten here all the same, and in the index at the next start).
        /// </summary>
        public async Task<HermesFile?> DeleteAsync(string id)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (files.FirstOrDefault(f => f.Id == id) is not { } file) return null;
                // The bytes first, and for certain (a file another process holds open refuses): a delete that says done has removed them. Once they are gone, a
                // failed index save leaves an entry no message names, which the next start forgets.
                store.RemoveMedia(id);
                // Gone from here at once: listed or counted without its bytes, it could be neither read nor deleted again (code review of #261). The index on
                // disk follows, or the next start forgets the entry.
                HermesFile[] next = [.. files.Where(f => f.Id != id)];
                Volatile.Write(ref files, next);
                pending.TryRemove(id, out _);
                await store.SaveFileIndexAsync(new(next)).ConfigureAwait(false);
                return file;
            }
            finally { gate.Release(); }
        }
    }
}
