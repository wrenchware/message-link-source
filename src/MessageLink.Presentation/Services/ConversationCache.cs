using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>Bounded in-memory LRU with optional protected SQLite snapshots for startup display.</summary>
/// <param name="serverCopy">A conversation as this PC's copy of a server's whole history holds it, while that copy is known current (a server's client:
/// HistoryCopies.Snapshot), which an opening draws from (HistoryMerge.KeepOlder). None otherwise.</param>
public sealed class ConversationCache(PrivateState? state = null, Func<string, ServerHistoryCopy?>? serverCopy = null)
{
    public Func<string, ServerHistoryCopy?>? ServerCopy { get; } = serverCopy;
    // KeptAfter appended: a copy saved before it existed reads as one with every row from a read.
    internal sealed record Saved(ChatSummary Chat, ChatMessage[] Messages, string? Cursor, bool HasMore, string[] Seen, bool AtLimit, bool Stalled,
        DateTimeOffset? KeptAfter = null);
    // On the thread pool: the store's read resumes on the caller's thread, and an opening's caller is the window's, which
    // then parsed the whole copy while the conversation waited to be drawn (#271).
    public Task<HistorySnapshot?> ReadSavedAsync(string chatId) => state is null ? Task.FromResult<HistorySnapshot?>(null) : Task.Run(() => ReadSavedCoreAsync(chatId));
    private async Task<HistorySnapshot?> ReadSavedCoreAsync(string chatId)
    {
        if (state is null) return null;
        try
        {
            var profile = await state.ProfileAsync(); if (profile is null) return null;
            var saved = await state.ReadAsync<Saved>(profile, "cache", "history:" + chatId);
            // One saved with its paging stopped says nothing about the next run: it is read afresh rather than opened saying it cannot go back (2026-11-02).
            return saved is null || saved.Chat.Id != chatId || saved.Stalled ? null : new(ReceiptRules.FromSaved(saved.Chat), saved.Messages, saved.Cursor, saved.HasMore, saved.Seen.ToHashSet(), saved.AtLimit, saved.Stalled,
                KeptAfter: saved.KeptAfter);
        }
        catch { return null; } // Cache is expendable; fall through to authoritative network reads.
    }
    // keepPlace: a closed conversation kept up to date, which keeps its place among the saved copies, as Peek and Replace
    // keep its place here: only opening one counts as using it.
    // Serialized off the caller's thread, the interface thread for an open conversation: up to MaxMessages messages were
    // serialized there after every change (#272). Each save takes a ticket as it is asked for, and a save whose
    // conversation already has a later one written is dropped, so a long copy that finishes serializing after a shorter,
    // later one never lands over it, as the store's gate kept them in order when they were serialized in turn.
    private long saveTickets;
    private readonly Dictionary<string, long> savedTickets = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim savedTurn = new(1, 1);
    public async Task SaveAsync(HistorySnapshot snapshot, bool keepPlace = false)
    {
        if (state is null || snapshot.PaginationStalled) return;
        var ticket = Interlocked.Increment(ref saveTickets);
        try
        {
            var profile = await state.ProfileAsync(); if (profile is null) return;
            // The lists are copied here (a reference each); the copies are what is serialized, so nothing later done to the snapshot's own reaches them.
            var saved = new Saved(snapshot.Chat, snapshot.Messages.ToArray(), snapshot.Cursor, snapshot.HasMore,
                snapshot.SeenCursors.ToArray(), snapshot.AtLimit, snapshot.PaginationStalled, snapshot.KeptAfter);
            var json = await Task.Run(() => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(saved, PrivateStateJson.Options)).ConfigureAwait(false);
            var id = snapshot.Chat.Id;
            await savedTurn.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (savedTickets)
                    if (savedTickets.TryGetValue(id, out var later) && later > ticket) return;
                await state.WriteJsonAsync(profile, "cache", "history:" + id, json, inPlace: keepPlace).ConfigureAwait(false);
                // Only once written: a later save that failed leaves an earlier one free to land.
                lock (savedTickets) savedTickets[id] = ticket;
            }
            finally { savedTurn.Release(); }
        }
        catch { } // Failed cache writes must not make successful network reads fail.
    }
    private readonly Dictionary<string, HistorySnapshot> snapshots = [];
    private readonly LinkedList<string> recency = [];
    public const int MaxMessages = 1000;
    // Conversations held in memory, drawn at once on opening; one past these reads its saved copy and waits on the saved
    // copy's grace before it shows (#271). Eight held: 31-38 MB managed in the memory line (2026-12-01); a copy is about a
    // hundred rows, so 24 more cost a few MB.
    public const int Held = 32;
    public int SnapshotCount => snapshots.Count;
    public HistorySnapshot? Get(string chatId)
    {
        if (!snapshots.TryGetValue(chatId, out var value)) return null;
        recency.Remove(chatId); recency.AddLast(chatId);
        return value;
    }
    public void Put(HistorySnapshot snapshot)
    {
        snapshots[snapshot.Chat.Id] = snapshot;
        recency.Remove(snapshot.Chat.Id); recency.AddLast(snapshot.Chat.Id);
        while (recency.Count > Held) { snapshots.Remove(recency.First!.Value); recency.RemoveFirst(); }
    }
    public void Remove(string chatId) { if (snapshots.Remove(chatId)) recency.Remove(chatId); }
    // A kept history read and written back without either counting as a use of it, so keeping it up to date while it is
    // not open does not keep it from making room. The write lands only while the history read is still the one kept.
    public HistorySnapshot? Peek(string chatId) => snapshots.GetValueOrDefault(chatId);
    public bool Replace(HistorySnapshot read, HistorySnapshot next)
    {
        if (!snapshots.TryGetValue(read.Chat.Id, out var held) || !ReferenceEquals(held, read)) return false;
        snapshots[read.Chat.Id] = next;
        return true;
    }
    // Every copy kept, each to be read when it next opens. A resync or a reconnect says something may have moved anywhere,
    // not what: dropping them all (as every provider's connection did, four times at launch and again after each wake) sent
    // each reopening back to an older saved copy, and the messages since slid in after its read (2026-10-02). Kept, each is
    // drawn at once as it was and then read, as a merge kept from its members' events already is.
    public int MarkAllNeedRead()
    {
        var marked = 0;
        foreach (var (id, snapshot) in snapshots.ToArray())
            if (!snapshot.NeedsRead) { snapshots[id] = snapshot with { NeedsRead = true }; marked++; }
        return marked;
    }
    public void Clear() { snapshots.Clear(); recency.Clear(); }

    // One keeper at a time per conversation. Keeping a closed conversation current reads its copy, waits on lookups, and
    // writes the copy back; two at once (a sync batch's members and Instagram's catch-up, at launch) each read the same
    // saved copy and the later write dropped the other's rows — the reel the catch-up had just put in, which then slid in
    // again on opening. Turns, rather than a compare-and-swap, because a saved copy is not held in memory to compare.
    private readonly Dictionary<string, (SemaphoreSlim Gate, int Users)> keeping = new(StringComparer.Ordinal);
    public async Task<IDisposable> KeepingAsync(string chatId, CancellationToken token = default)
    {
        SemaphoreSlim gate;
        lock (keeping)
        {
            var entry = keeping.GetValueOrDefault(chatId);
            gate = entry.Gate ?? new SemaphoreSlim(1, 1);
            keeping[chatId] = (gate, entry.Users + 1);
        }
        try { await gate.WaitAsync(token); }
        catch { Leave(chatId, gate, entered: false); throw; }
        return new Turn(() => Leave(chatId, gate, entered: true));
    }
    private void Leave(string chatId, SemaphoreSlim gate, bool entered)
    {
        if (entered) gate.Release();
        lock (keeping)
        {
            var entry = keeping[chatId];
            if (entry.Users <= 1) keeping.Remove(chatId);
            else keeping[chatId] = (gate, entry.Users - 1);
        }
    }
    private sealed class Turn(Action leave) : IDisposable
    {
        private Action? leave = leave;
        public void Dispose() => Interlocked.Exchange(ref leave, null)?.Invoke();
    }

    // The conversation each view has open, every window's: one open anywhere is kept current by its own view, so keeping
    // closed ones current (KeptHistory) leaves it alone rather than writing a second copy over the first. Held weakly: a
    // view let go without being closed must not be kept alive by this.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> showing = new();
    public void Showing(object view, string? chatId) { if (chatId is null) showing.Remove(view); else showing.AddOrUpdate(view, chatId); }
    public bool IsShowing(string chatId)
    {
        foreach (var (_, open) in showing) if (open == chatId) return true;
        return false;
    }
}

public sealed record HistorySnapshot(ChatSummary Chat, IReadOnlyList<ChatMessage> Messages, string? Cursor,
    bool HasMore, IReadOnlySet<string> SeenCursors, bool AtLimit = false, bool PaginationStalled = false,
    // Transient provider state. It belongs in the in-memory cache so switching away and back cannot make an
    // unfinished refresh look complete; protected disk snapshots intentionally start a new check after launch.
    bool IsRefreshing = false, IReadOnlyList<string>? UnavailableSources = null, string? Warning = null,
    // A conversation that is not open, kept up to date from the events that name it (ConversationViewModel, KeptHistory):
    // its rows are current as far as those events tell, so opening draws them at once, and still reads, since events say
    // nothing of what its details became or of a message no event named.
    bool NeedsRead = false,
    // Rows newer than this came into the copy while it was closed — from events, or a catch-up's page that did not reach
    // back to the copy — rather than from a read of the newest page, so messages nothing named may be missing between them
    // and the rows before. Opening counts only rows up to here as overlapping what it reads (HistoryMerge.KeepOlder): a
    // read that meets only the kept rows could otherwise keep the older rows below a gap for good. Null when every row
    // came from reads. Saved with the copy.
    DateTimeOffset? KeptAfter = null);
