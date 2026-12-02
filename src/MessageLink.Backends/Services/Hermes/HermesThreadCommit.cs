using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// The Hermes thread commit: the one way a Hermes thread changes, and the one owner of which message a kept file
/// belongs to. It keeps every thread in memory, the gate they change under, the store they are saved to and the files
/// (<see cref="HermesFiles"/>, its private part). A change is saved first, then taken into memory, then settles the
/// files it names or stops naming, then is told to clients from what it changed, so a save that fails leaves the thread
/// on disk, in memory and on every client exactly as it was, and no file named that isn't kept.
/// </summary>
/// <remarks>
/// The gate also covers the backend's settings and report access, which many changes check together with the thread
/// (the profile still set up, a token still on, the settings not moved on): those hold it through
/// <see cref="HoldAsync{T}(Func{Book, Task{T}}, CancellationToken)"/> and change threads only through the
/// <see cref="Book"/> it hands them, which stops working once the gate is let go.
/// <para>
/// A kept file is named by exactly one saved message, or is pending until that message saves. Its bytes are kept first,
/// outside the gate, through a <see cref="Keeping"/> (so sealing a large file never holds up the conversations), and
/// counted but not listed. The commit that saves a message naming it lists it; the commit that takes the message out,
/// or marks the file deleted, removes it. Whatever the keeping didn't see named (a send refused, an upload turned off,
/// a save that failed) is removed when the keeping ends. A start repairs what a crash between the two left
/// (HermesFiles.LoadAsync).
/// </para>
/// <para>
/// What a commit tells, once the gate is let go: each message whose shown form changed (MessageChanged, told as new for
/// the ids the change says arrived), each message taken out (MessageDeleted), then the conversation's row (ChatChanged)
/// when anything shown or the read mark moved. An outgoing message whose turn Hermes hasn't taken yet (its run without
/// an id) isn't told for being added or for its run changing: it is told once its run has an id or its turn ends, as
/// the send's receipt has it meanwhile. A change to what a client reads of it (a file deleted on the page) is told all
/// the same, and so is an id named as arrived. Only a set-up profile's thread is told, or kept in memory unless it
/// already is: a removed profile's thread is changed on disk.
/// </para>
/// </remarks>
internal sealed partial class HermesThreadCommit
{
    private readonly HermesStore store;
    private readonly Func<string, bool> setUp;
    private readonly Func<string, HermesThread> fresh;
    private readonly Action<RealtimeEvent> tell;
    private readonly TimeProvider clock;
    private readonly Action<string> log;
    private readonly HermesFiles files;
    /// <summary>The space for every Hermes file together, unless the server's owner changed it.</summary>
    public const long DefaultFilesLimit = 2L * 1024 * 1024 * 1024;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, HermesThread> threads = new(StringComparer.Ordinal);

    public HermesThreadCommit(HermesStore store, Func<string, bool> setUp, Func<string, HermesThread> fresh, Action<RealtimeEvent> tell, TimeProvider clock, Action<string> log)
    {
        (this.store, this.setUp, this.fresh, this.tell, this.clock, this.log) = (store, setUp, fresh, tell, clock, log);
        files = new(store, log);
    }

    /// <summary>Whether this profile's thread file is there but couldn't be read, so nothing may be saved over it in
    /// this run.</summary>
    public bool Unreadable(string profile) => store.ThreadHeld(profile);

    public async Task<T> HoldAsync<T>(Func<Book, Task<T>> work, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var book = new Book(this);
        try { return await work(book).ConfigureAwait(false); }
        finally
        {
            var told = book.Close();
            gate.Release();
            // Every change that was saved is told, whatever the work did after it.
            foreach (var change in told) tell(change);
        }
    }

    public Task HoldAsync(Func<Book, Task> work, CancellationToken cancellationToken = default) =>
        HoldAsync(async book => { await work(book).ConfigureAwait(false); return true; }, cancellationToken);

    public Task<T> HoldAsync<T>(Func<Book, T> work, CancellationToken cancellationToken = default) =>
        HoldAsync(book => Task.FromResult(work(book)), cancellationToken);

    /// <summary>What <paramref name="read"/> makes of the threads, when the gate is free now; false without waiting
    /// when it isn't.</summary>
    public bool TryRead<T>(Func<Book, T> read, out T value)
    {
        value = default!;
        if (!gate.Wait(0)) return false;
        var book = new Book(this);
        try { value = read(book); }
        finally
        {
            book.Close();
            gate.Release();
        }
        return true;
    }

    /// <summary>
    /// Changes one profile's thread: <paramref name="change"/> gets it as it is now, under the gate, and answers the
    /// thread it becomes, or null (or the same thread) to leave it as it is, with nothing saved or told. Answers the
    /// thread committed, or null when the change declined.
    /// </summary>
    public Task<HermesThread?> ChangeAsync(string profile, Func<HermesThread, HermesThread?> change, CancellationToken cancellationToken = default) =>
        HoldAsync(book => book.ChangeAsync(profile, change), cancellationToken);

    /// <summary>
    /// A reply filling in, in memory only: its words so far (<paramref name="reply"/>, added or replaced by id) and the
    /// run's cursor, saved with the thread's next commit. Told as the reply changing; its row moves when the turn ends.
    /// Nothing else ever changes unsaved.
    /// </summary>
    public Task FillAsync(string profile, string outgoingId, string runId, long cursor, HermesStoredMessage? reply) =>
        HoldAsync(book =>
        {
            book.Fill(profile, outgoingId, runId, cursor, reply);
            return true;
        });

    // ---- the files ----

    /// <summary>The space every file may take together (the server's owner's setting).</summary>
    public long FilesLimit { get => files.Limit; set => files.Limit = value; }

    /// <summary>Every file a saved message names, newest first; and the space all kept files take (pending ones too),
    /// with the limit.</summary>
    public IReadOnlyList<HermesFile> ListFiles() => files.List();
    public (long Used, long Limit) FilesUsage => files.Usage;
    public HermesFile? FindFile(string id) => files.Find(id);
    public Task<byte[]?> ReadFileAsync(string id) => files.ReadAsync(id);

    /// <summary>Whether files can be kept: the index read and made to agree with the threads, which is tried again here
    /// when it hasn't been.</summary>
    public async Task<bool> FilesReadyAsync(CancellationToken cancellationToken = default)
    {
        if (!files.Ready) await HoldAsync(book => book.LoadFilesAsync(), cancellationToken).ConfigureAwait(false);
        return files.Ready;
    }

    /// <summary>Files kept for a message of <paramref name="profile"/> not saved yet. End it (await using) once the
    /// message is saved or given up.</summary>
    public Keeping Keep(string profile) => new(this, profile);

    /// <summary>
    /// Files kept ahead of the message that will name them. A file stays pending (counted, not listed) until a commit
    /// saves a message naming it; one still pending when the keeping ends is removed, so a send refused, an upload not
    /// wanted any more or a save that failed leaves nothing behind.
    /// </summary>
    internal sealed class Keeping(HermesThreadCommit owner, string profile) : IAsyncDisposable
    {
        private readonly List<string> kept = [];

        /// <summary>Keeps a file, named and typed as given (already cleaned); null when the space left can't hold it.
        /// Throws when it can't be kept.</summary>
        public async Task<HermesFile?> AddAsync(string name, string mimeType, bool fromHermes, byte[] bytes)
        {
            var file = await owner.files.SaveAsync(profile, name, mimeType, fromHermes, bytes, owner.clock.GetUtcNow()).ConfigureAwait(false);
            if (file is not null) lock (kept) kept.Add(file.Id);
            return file;
        }

        // Under the commit's gate, so a commit naming one of these files that is under way finishes first, and its file
        // is named, not removed.
        public async ValueTask DisposeAsync()
        {
            string[] ids;
            lock (kept) ids = [.. kept];
            if (ids.Length == 0) return;
            await owner.HoldAsync(async _ => await owner.ForgetAsync([.. ids.Where(owner.files.Pending)]).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes files on the server's page, in one hold of the gate. Each thread naming some is saved once with all of
    /// them marked; once every thread is, all their bytes are removed with one index write, so a crash between the two
    /// leaves files no message names, which the next start removes. An id not listed is counted gone. A thread that
    /// can't be read or saved fails its own files and changes nothing of them; bytes that can't be removed fail theirs,
    /// the message staying marked, and told, and the file listed, to be deleted again.
    /// </summary>
    public Task<HermesFilesDeleted> DeleteFilesAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default) =>
        HoldAsync(async book =>
        {
            var asked = ids.Distinct(StringComparer.Ordinal).ToArray();
            var found = asked.Select(files.Find).OfType<HermesFile>().ToArray();
            var failed = new Dictionary<string, Exception>(StringComparer.Ordinal);
            var forgetting = new List<string>();
            book.DeferForgetting();
            foreach (var group in found.GroupBy(f => f.Profile, StringComparer.Ordinal))
                try { forgetting.AddRange(await MarkDeletedAsync(book, group.Key, group.Select(f => f.Id).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false)); }
                // Whatever stopped it (the file unreadable, the disk, the protector refusing its key), nothing of this
                // thread's files changed.
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    foreach (var file in group) failed[file.Id] = exception;
                }
            foreach (var (id, failure) in await ForgetAsync([.. forgetting.Concat(book.Deferred()).Distinct(StringComparer.Ordinal)]).ConfigureAwait(false)) failed[id] = failure;
            foreach (var group in found.GroupBy(f => f.Profile, StringComparer.Ordinal))
            {
                var gone = group.Where(f => !failed.ContainsKey(f.Id)).ToArray();
                var refused = group.Where(f => failed.ContainsKey(f.Id)).Select(f => failed[f.Id]).ToArray();
                log($"hermes files outcome={(refused.Length > 0 ? "delete_failed" : "deleted")} profile={HermesBackend.Tag(group.Key)} files={gone.Length} bytes={gone.Sum(f => f.Size)}"
                    + (refused.Length > 0 ? $" failed={refused.Length} error={refused[0].GetType().Name}" : ""));
            }
            var first = found.Select(f => failed.GetValueOrDefault(f.Id)).OfType<Exception>().FirstOrDefault();
            return new HermesFilesDeleted(found.Length - failed.Count, asked.Length - found.Length, failed.Count, first?.GetType().Name);
        }, cancellationToken);

    // One profile's files: the messages naming them marked in one save, their bytes left to the hold's one forget.
    // Answers the files no message names any more (marked by an earlier try whose bytes couldn't go), whose bytes are
    // all that is left to remove. Throws, with nothing changed, when the thread can't be read or saved.
    private async Task<IEnumerable<string>> MarkDeletedAsync(Book book, string profile, HashSet<string> wanted)
    {
        // The thread held here when there is one (a removed profile's stays in memory, and is the one brought back if
        // it is added again), else the one on disk, saved back without being held. One that couldn't be read is
        // refused: its messages would keep naming the files, their bytes gone.
        var held = threads.ContainsKey(profile) || setUp(profile);
        var thread = held ? store.ThreadHeld(profile) ? null : book.Thread(profile) : await store.ReadThreadAsync(profile).ConfigureAwait(false);
        if (thread is null && store.ThreadHeld(profile)) throw new IOException("hermes_store_unreadable");
        var marking = (thread?.Messages ?? []).SelectMany(m => m.Files ?? []).Where(f => f.Deleted is null && wanted.Contains(f.Id)).Select(f => f.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (marking.Count > 0)
        {
            var now = clock.GetUtcNow();
            await book.CommitAsync(held ? threads.GetValueOrDefault(profile) : thread, thread! with
            {
                Messages = [.. thread.Messages.Select(m => m.Files?.Any(f => marking.Contains(f.Id) && f.Deleted is null) != true ? m
                    : m with { Files = [.. m.Files!.Select(f => marking.Contains(f.Id) && f.Deleted is null ? f with { Deleted = now } : f)] })],
            }, null).ConfigureAwait(false);
        }
        return wanted.Where(id => !marking.Contains(id));
    }

    // Files no saved message names any more, with one index write. One whose bytes couldn't go stays listed, where the
    // page can delete it, never counted and hidden. Answers those, and why.
    private async Task<IReadOnlyDictionary<string, Exception>> ForgetAsync(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return new Dictionary<string, Exception>();
        var unremoved = await files.DeleteAsync(ids).ConfigureAwait(false);
        foreach (var (id, failure) in unremoved)
        {
            files.Commit(id);
            log($"hermes files outcome=forget_failed error={failure.GetType().Name}");
        }
        return unremoved;
    }

    // Under the gate: the index is read and made to agree with the threads once (HermesFiles.LoadAsync); a load that
    // failed is tried again by the next file. Not while the settings couldn't be read: every profile would look
    // removed, and its thread be read behind the backend.
    private async Task LoadFilesAsync()
    {
        if (store.SettingsHeld) return;
        try { await files.LoadAsync(setUp, threads.GetValueOrDefault).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { log($"hermes files load_failed error={exception.GetType().Name}"); }
    }

    /// <summary>The threads while the gate is held; nothing once it is let go.</summary>
    internal sealed class Book(HermesThreadCommit owner)
    {
        private List<RealtimeEvent>? told = [];
        // While a batch defers them (DeleteFilesAsync): the files a commit of this hold stopped naming, gathered to be
        // forgotten together, not at each commit.
        private List<string>? deferred;

        private HermesThreadCommit Owner => told is null ? throw Closed() : owner;
        private List<RealtimeEvent> Said => told ?? throw Closed();
        private static InvalidOperationException Closed() => new("The Hermes threads were used after their gate was let go.");

        internal List<RealtimeEvent> Close()
        {
            var said = told ?? [];
            told = null;
            return said;
        }

        /// <summary>From here, the files a commit stops naming are gathered for <see cref="Deferred"/> instead of
        /// forgotten at once.</summary>
        internal void DeferForgetting() => deferred ??= [];

        /// <summary>The files gathered since <see cref="DeferForgetting"/>, for the caller to forget; commits after it
        /// forget their own again.</summary>
        internal IReadOnlyList<string> Deferred()
        {
            var gathered = deferred ?? [];
            deferred = null;
            return gathered;
        }

        /// <summary>The profile's thread as it stands: a new, empty one when none is here yet (none saved, or its file
        /// couldn't be read).</summary>
        /// <remarks>Only a set-up profile keeps that stand-in: a removed profile's thread in memory is always one it
        /// had, so a delete of its file never takes an empty stand-in for its saved thread.</remarks>
        public HermesThread Thread(string profile)
        {
            var self = Owner;
            if (self.threads.TryGetValue(profile, out var thread)) return thread;
            thread = self.fresh(profile);
            if (self.setUp(profile)) self.threads[profile] = thread;
            return thread;
        }

        /// <summary>The profile's thread when one is in memory; null, and none made, otherwise.</summary>
        public HermesThread? Find(string profile) => Owner.threads.GetValueOrDefault(profile);

        public IReadOnlyList<HermesThread> All => [.. Owner.threads.Values];

        public bool Unreadable(string profile) => Owner.store.ThreadHeld(profile);

        /// <summary>Reads the file index and makes it agree with the threads, when that hasn't been done (the load, or
        /// a file asked for after it failed).</summary>
        public Task LoadFilesAsync() => Owner.LoadFilesAsync();

        public async Task<HermesThread?> ChangeAsync(string profile, Func<HermesThread, HermesThread?> change) =>
            change(Thread(profile)) is { } next ? await CommitAsync(next).ConfigureAwait(false) : null;

        /// <summary>
        /// Saves <paramref name="next"/>, then holds it as its profile's thread, then settles its files, then tells
        /// what it changed; <paramref name="arrived"/>: the messages told as new (a whole reply, a report, a request),
        /// whether or not they changed. Throws, with nothing changed or told, when the save fails. Null when it is the
        /// thread already held: nothing to save.
        /// </summary>
        public Task<HermesThread?> CommitAsync(HermesThread next, IReadOnlyCollection<string>? arrived = null) =>
            CommitAsync(Owner.threads.GetValueOrDefault(next.Profile), next, arrived);

        // `before`: the thread as it was, held or (a removed profile's) read from disk; what the change names and tells
        // is measured from it.
        internal async Task<HermesThread?> CommitAsync(HermesThread? before, HermesThread next, IReadOnlyCollection<string>? arrived)
        {
            var self = Owner;
            if (ReferenceEquals(before, next)) return null;
            await self.store.SaveThreadAsync(next).ConfigureAwait(false);
            var listed = self.setUp(next.Profile);
            if (self.threads.ContainsKey(next.Profile) || listed) self.threads[next.Profile] = next;
            await SettleFilesAsync(before, next).ConfigureAwait(false);
            if (listed) Told(before, next, arrived);
            return next;
        }

        // A file a saved message now names is listed; one no saved message names any more (its message taken out, or
        // the file marked deleted) is removed.
        private async Task SettleFilesAsync(HermesThread? before, HermesThread after)
        {
            var was = Named(before);
            var now = Named(after);
            foreach (var id in now.Where(id => !was.Contains(id))) owner.files.Commit(id);
            string[] unnamed = [.. was.Where(id => !now.Contains(id))];
            if (deferred is not null) deferred.AddRange(unnamed);
            else await owner.ForgetAsync(unnamed).ConfigureAwait(false);
        }

        private static HashSet<string> Named(HermesThread? thread) =>
            [.. (thread?.Messages ?? []).SelectMany(m => m.Files ?? []).Where(f => f.Deleted is null).Select(f => f.Id)];

        /// <summary>
        /// Reads the profile's thread from its file into memory, in place of any held, then commits what
        /// <paramref name="open"/> makes of it (runs settled while this side was stopped, reports sequenced). Null,
        /// with nothing changed, when there is none to read or it couldn't be read. A thread that replaced one held is
        /// told as its row, so the clients that drew the stand-in read it again, whether or not its commit then saves.
        /// A failed commit throws and leaves the thread as read: <paramref name="open"/> answers the thread itself when
        /// it changes nothing, so there is nothing to save.
        /// </summary>
        public async Task<HermesThread?> OpenAsync(string profile, Func<HermesThread, HermesThread> open)
        {
            var self = Owner;
            if (await self.store.ReadThreadAsync(profile).ConfigureAwait(false) is not { } read) return null;
            var replaced = self.threads.ContainsKey(profile);
            self.threads[profile] = read;
            var rows = Said.Count(e => e.Kind == RealtimeKind.ChatChanged);
            try
            {
                var opened = open(read);
                await CommitAsync(opened).ConfigureAwait(false);
                return opened;
            }
            finally
            {
                if (replaced && self.setUp(profile) && Said.Count(e => e.Kind == RealtimeKind.ChatChanged) == rows)
                    Said.Add(new(RealtimeKind.ChatChanged, null, [HermesIds.Chat(profile)], null, self.clock.GetUtcNow()));
            }
        }

        internal void Fill(string profile, string outgoingId, string runId, long cursor, HermesStoredMessage? reply)
        {
            var self = Owner;
            if (self.threads.GetValueOrDefault(profile) is not { } thread) return;
            var list = thread.Messages.ToList();
            var at = list.FindIndex(m => m.Id == outgoingId);
            if (at >= 0 && list[at].Run is { } run && run.Id == runId) list[at] = list[at] with { Run = run with { Seq = cursor } };
            if (reply is not null)
            {
                var shown = list.FindIndex(m => m.Id == reply.Id);
                if (shown >= 0) list[shown] = reply; else list.Add(reply);
            }
            self.threads[profile] = thread with { Messages = list };
            if (reply is not null && self.setUp(profile))
                Said.Add(new(RealtimeKind.MessageChanged, HermesIds.Chat(profile), [reply.Id], false, self.clock.GetUtcNow()));
        }

        private void Told(HermesThread? before, HermesThread after, IReadOnlyCollection<string>? arrived)
        {
            var chatId = HermesIds.Chat(after.Profile);
            var now = owner.clock.GetUtcNow();
            var was = new Dictionary<string, HermesStoredMessage>(StringComparer.Ordinal);
            foreach (var m in before?.Messages ?? []) was.TryAdd(m.Id, m);
            var row = before?.ReadUpTo != after.ReadUpTo;
            var kept = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in after.Messages)
            {
                kept.Add(m.Id);
                var isNew = arrived?.Contains(m.Id) == true;
                if (!isNew)
                {
                    // Not shown yet and not changed in a way a client sees (a run started again in a new session):
                    // nothing to tell. A message the send's receipt already named whose face changes (a file of it
                    // deleted on the page) is told, shown or not.
                    if (!was.TryGetValue(m.Id, out var old)) { if (!Shown(m)) continue; }
                    else if (ReferenceEquals(old, m) || Face(old) == Face(m) && (Shown(old) || !Shown(m))) continue;
                }
                Said.Add(new(RealtimeKind.MessageChanged, chatId, [m.Id], isNew, now));
                row = true;
            }
            foreach (var old in was.Values.Where(m => !kept.Contains(m.Id)))
            {
                Said.Add(new(RealtimeKind.MessageDeleted, chatId, [old.Id], false, now));
                row |= Shown(old);
            }
            if (row) Said.Add(new(RealtimeKind.ChatChanged, null, [chatId], null, now));
        }

        // An outgoing message is shown once Hermes has taken its turn (its run has an id) or the turn has ended (no
        // run): before that only the send's receipt names it.
        private static bool Shown(HermesStoredMessage message) => !(message.Outgoing && message.Run is { Id: null });

        // What a client reads of a message: everything but what only this side uses to follow its run, answer its
        // request and recognise a retried report.
        private static HermesStoredMessage Face(HermesStoredMessage message) =>
            message with { Run = null, Hold = null, ReportKey = null, ReportDigest = null, ReportSeq = 0 };
    }
}
