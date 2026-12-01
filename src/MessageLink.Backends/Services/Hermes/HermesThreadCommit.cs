using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// The Hermes thread commit: the one way a Hermes thread changes (#260). It keeps every thread in memory, the gate they change under and the store they are
/// saved to. A change is saved first, then taken into memory, then told to clients from what it changed, so a save that fails leaves the thread on disk, in
/// memory and on every client exactly as it was.
/// </summary>
/// <remarks>
/// The gate also covers the backend's settings and report access, which many changes check together with the thread (the profile still set up, a token
/// still on, the settings not moved on): those hold it through <see cref="HoldAsync{T}(Func{Book, Task{T}}, CancellationToken)"/> and change threads only
/// through the <see cref="Book"/> it hands them, which stops working once the gate is let go.
/// <para>
/// What a commit tells, once the gate is let go: each message whose shown form changed (MessageChanged, told as new for the ids the change says arrived),
/// each message taken out (MessageDeleted), then the conversation's row (ChatChanged) when anything shown or the read mark moved. An owner's message whose
/// turn Hermes hasn't taken yet (its run without an id) isn't told for being added or for its run changing: it is told once its run has an id or its
/// turn ends, as the send's receipt has it meanwhile. A change to what a client reads of it (a file deleted on the page) is told all the same, and so is
/// an id named as arrived. Only a set-up profile's thread is told, or kept in memory unless it already is: a removed profile's thread is changed on disk.
/// </para>
/// </remarks>
internal sealed class HermesThreadCommit(HermesStore store, Func<string, bool> setUp, Func<string, HermesThread> fresh, Action<RealtimeEvent> tell, TimeProvider clock)
{
    private readonly HermesStore store = store;
    private readonly Func<string, bool> setUp = setUp;
    private readonly Func<string, HermesThread> fresh = fresh;
    private readonly TimeProvider clock = clock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, HermesThread> threads = new(StringComparer.Ordinal);

    /// <summary>Whether this profile's thread file is there but couldn't be read, so nothing may be saved over it in this run.</summary>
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

    /// <summary>What <paramref name="read"/> makes of the threads, when the gate is free now; false without waiting when it isn't.</summary>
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
    /// Changes one profile's thread: <paramref name="change"/> gets it as it is now, under the gate, and answers the thread it becomes, or null (or the same
    /// thread) to leave it as it is, with nothing saved or told. Answers the thread committed, or null when the change declined.
    /// </summary>
    public Task<HermesThread?> ChangeAsync(string profile, Func<HermesThread, HermesThread?> change, CancellationToken cancellationToken = default) =>
        HoldAsync(book => book.ChangeAsync(profile, change), cancellationToken);

    /// <summary>
    /// A reply filling in, in memory only: its words so far (<paramref name="reply"/>, added or replaced by id) and the run's cursor, saved with the thread's
    /// next commit. Told as the reply changing; its row moves when the turn ends. Nothing else ever changes unsaved.
    /// </summary>
    public Task FillAsync(string profile, string outgoingId, string runId, long cursor, HermesStoredMessage? reply) =>
        HoldAsync(book =>
        {
            book.Fill(profile, outgoingId, runId, cursor, reply);
            return true;
        });

    /// <summary>The threads while the gate is held; nothing once it is let go.</summary>
    internal sealed class Book(HermesThreadCommit owner)
    {
        private List<RealtimeEvent>? told = [];

        private HermesThreadCommit Owner => told is null ? throw Closed() : owner;
        private List<RealtimeEvent> Said => told ?? throw Closed();
        private static InvalidOperationException Closed() => new("The Hermes threads were used after their gate was let go.");

        internal List<RealtimeEvent> Close()
        {
            var said = told ?? [];
            told = null;
            return said;
        }

        /// <summary>The profile's thread as it stands: a new, empty one when none is here yet (none saved, or its file couldn't be read).</summary>
        public HermesThread Thread(string profile)
        {
            var threads = Owner.threads;
            return threads.TryGetValue(profile, out var thread) ? thread : threads[profile] = owner.fresh(profile);
        }

        /// <summary>The profile's thread when one is in memory; null, and none made, otherwise.</summary>
        public HermesThread? Find(string profile) => Owner.threads.GetValueOrDefault(profile);

        public IReadOnlyList<HermesThread> All => [.. Owner.threads.Values];

        public bool Unreadable(string profile) => Owner.store.ThreadHeld(profile);

        /// <summary>The profile's thread as saved, read now and not taken into memory: a removed profile's, which nothing else holds.</summary>
        public Task<HermesThread?> ReadSavedAsync(string profile) => Owner.store.ReadThreadAsync(profile);

        public async Task<HermesThread?> ChangeAsync(string profile, Func<HermesThread, HermesThread?> change) =>
            change(Thread(profile)) is { } next ? await CommitAsync(next).ConfigureAwait(false) : null;

        /// <summary>
        /// Saves <paramref name="next"/>, then holds it as its profile's thread, then tells what it changed; <paramref name="arrived"/>: the messages told as
        /// new (a whole reply, a report, a request), whether or not they changed. Throws, with nothing changed or told, when the save fails. Null when it is
        /// the thread already held: nothing to save.
        /// </summary>
        public async Task<HermesThread?> CommitAsync(HermesThread next, IReadOnlyCollection<string>? arrived = null)
        {
            var self = Owner;
            var before = self.threads.GetValueOrDefault(next.Profile);
            if (ReferenceEquals(before, next)) return null;
            await self.store.SaveThreadAsync(next).ConfigureAwait(false);
            var listed = self.setUp(next.Profile);
            if (before is not null || listed) self.threads[next.Profile] = next;
            if (listed) Told(before, next, arrived);
            return next;
        }

        /// <summary>
        /// Reads the profile's thread from its file into memory, in place of any held, then commits what <paramref name="open"/> makes of it (runs settled
        /// while this side was stopped, reports sequenced). Null, with nothing changed, when there is none to read or it couldn't be read. A thread that
        /// replaced one held is told as its row, so the clients that drew the stand-in read it again, whether or not its commit then saves. A failed commit
        /// throws and leaves the thread as read: <paramref name="open"/> answers the thread itself when it changes nothing, so there is nothing to save.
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
                    // Not shown yet and not changed in a way a client sees (a run started again in a new session): nothing to tell. A message the send's
                    // receipt already named whose face changes (a file of it deleted on the page) is told, shown or not (code review of #260).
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

        // An owner's message is shown once Hermes has taken its turn (its run has an id) or the turn has ended (no run): before that only the send's
        // receipt names it.
        private static bool Shown(HermesStoredMessage message) => !(message.Outgoing && message.Run is { Id: null });

        // What a client reads of a message: everything but what only this side uses to follow its run, answer its request and recognise a retried report.
        private static HermesStoredMessage Face(HermesStoredMessage message) =>
            message with { Run = null, Hold = null, ReportKey = null, ReportDigest = null, ReportSeq = 0 };
    }
}
