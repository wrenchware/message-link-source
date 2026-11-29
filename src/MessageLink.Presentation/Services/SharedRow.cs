using System.Text.Json;

namespace MessageLink.Presentation.Services;

/// <summary>What a change to a <see cref="SharedRow{T, TNote}"/> came to.</summary>
public enum SharedRowChange
{
    /// <summary>The change left the row as it was (by <see cref="SharedRowRules{T}.Same"/>); nothing is written.</summary>
    Unchanged,
    /// <summary>The row holds the change now, and its write is on its way (the save handed back with it).</summary>
    Changed,
    /// <summary>
    /// Nothing is loaded to change (no profile, or a row that could not be read), or the row is being read again after the replica could not bring it to
    /// the server's, and this row lets such changes go (<see cref="SharedRowRules{T}.HoldWhenAbandoned"/> false). Nothing changed.
    /// </summary>
    Unavailable,
}

/// <summary>What a <see cref="SharedRow{T, TNote}"/> needs to know of its value.</summary>
public sealed class SharedRowRules<T> where T : class
{
    /// <summary>The value of a row that is not there yet.</summary>
    public required Func<T> Empty { get; init; }

    /// <summary>
    /// The value from its saved form, cleaned of anything this build does not hold (a merge with one member). Throws when the bytes are not a value of this
    /// kind: a row a newer build wrote, which a load and a catch-up refuse. By default the JSON as it is, null being refused.
    /// </summary>
    public Func<byte[], T>? Read { get; init; }

    /// <summary>Whether two values are the same row. By default their JSON, byte for byte.</summary>
    public Func<T, T, bool>? Same { get; init; }

    /// <summary>
    /// What a change that could not reach the server becomes. False, drop (the labels, the merges): a change the replica could not bring onto the server's
    /// row is let go and said to be (<see cref="SharedRow{T, TNote}.Dropped"/>), the changes a failed local write carried are undone, and changes are refused
    /// (<see cref="SharedRowChange.Unavailable"/>) while nothing is loaded or the row is being read again. True, hold (the read-here marks, of which none may
    /// be lost): every such change is held, and made over the row at the next load or catch-up. Under either, a write that can never go (too large, not JSON,
    /// refused by the server) lets its changes go.
    /// </summary>
    public bool HoldWhenAbandoned { get; init; }

    /// <summary>
    /// At most one write a delay however many changes come, the last carrying them all (zero: each write as soon as the one before has landed). A catch-up
    /// and a load do not wait it out.
    /// </summary>
    public TimeSpan WriteDelay { get; init; }

    /// <summary>
    /// How a row this device saved while the server did not keep it goes into the server's row: given the saved row and the server's, the server's with the
    /// saved one in it (the server's own value when it holds it already). Only a row of which nothing may be lost sets it (the read-here marks: the later
    /// moment per conversation). A load against a server that does not keep the row reads this device's own row, of this run or one before it, whose changes
    /// are gone with that run; it is folded into the server's row when that comes, ahead of the changes made since. So is the replica's copy of this device's
    /// own row that another device's replaced (<see cref="ISharedRows.ReplacedPrefix"/>: the server came to keep the row before anything here read it), at the
    /// next load or catch-up, and the copy goes once the server holds it. Null: the server's row replaces it.
    /// </summary>
    public Func<T, T, T>? Fold { get; init; }
}

/// <summary>
/// One row of the protected store under the signed-in profile, held in memory and changed there, with its writes behind it. Over a client's replica of a
/// Messages Server (<see cref="ISharedRows"/>) it is a row the server's other clients write too, and this is its follower: each change is kept, as the
/// transform it was, until the server has taken a write holding it; when the server's row comes instead (another device's write, or this device's that lost
/// to one) every change still kept is made again over it, and one that no longer holds there (it throws <see cref="InvalidOperationException"/>) is left out
/// and said to be. Over the in-process app's and the loopback's <c>state.db</c> the same code runs: nothing is shared, so nothing is made again.
/// </summary>
/// <remarks>
/// <para>A value is never changed in place: a change returns a new one (or the same one, for no change), so <see cref="Value"/> can be read from any thread.</para>
/// <para>A write carries the value as it stands when it is taken, with the newest change's tag, so several changes may ride one write. A write that fails
/// fails every change it carried, and the next write is taken only once the value no longer holds them.</para>
/// <para>A change made while the server does not keep the row (an older server, or before the first connection settles) is kept for the run, made over the
/// server's row when it comes, and retired when a write holding it is confirmed; it is not counted as unconfirmed.</para>
/// <para>A load and a catch-up never overlap (one gate): a server row the replica takes while a load is still on its way is handed over only once that load
/// has put its older row in place, so the load never puts the older one back over it.</para>
/// </remarks>
public sealed class SharedRow<T, TNote> where T : class
{
    private readonly PrivateState state;
    private readonly string category;
    private readonly string id;
    private readonly SharedRowRules<T> rules;
    // A replica, whose writes the server confirms; a store that shares nothing retires a change once its write has landed.
    private readonly bool replica;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    // Everything below is under the lock.
    private T value;
    // The server's row as last known (loaded, taken from it, or what a confirmed write carried); over state.db, what the last write that landed carried.
    // The base the value is rebuilt from: it, with every kept change made again over it, is the value.
    private T serverValue;
    private string? profile;
    // The profile the kept changes were made under, once a load has named one (before the first load they go to the profile it reads): a load of another
    // lets them go, a row of the same one that could not be read does not.
    private string? keptFor;
    private bool keptForNamed;
    // The profile whose row the last load could not read: a readable row of it the replica hands over is taken as that load would have taken it.
    private string? unreadableFor;
    private bool loaded;
    private bool stale;
    // A load is reading the row: a change made now would be put back over by what it reads.
    private bool reading;
    private bool remaking;
    private long version;
    // Every change not retired yet, in the order made (and so by tag).
    private List<Kept> kept = [];
    // The value holds changes no write has taken yet; the pump is running; a catch-up or an abandon keeps it from taking a write; a load or a catch-up has
    // asked it not to wait out the write delay.
    private bool dirty;
    private bool writing;
    private bool paused;
    private bool flushNow;
    private TaskCompletionSource? flushed;
    private Task pump = Task.CompletedTask;
    // The newest write's tag handed to the store: what an abandon leaves the replica to drop.
    private long lastTag;
    // The value each write not confirmed yet carried, by its tag, for a confirmation to say what the server holds now. The oldest and the newest few only:
    // one a confirmation finds no longer here leaves the server's row as last known.
    private readonly SortedDictionary<long, T> carriedValues = [];
    private const int CarriedValuesKept = 64;
    // Loads, catch-ups and abandons on their way.
    private int busy;
    private Task lastSave = Task.CompletedTask;
    private TaskCompletionSource? settled;
    // Copies the server holds (ServerHolds), never seeded again this run, whether or not their deletion has landed.
    private readonly List<byte[]> copiesHeld = [];
    // Confirmations so far: a load that sees one come after it read the row knows the server holds what that read held.
    private long confirmations;
    // The tags of writes the replica said it will never send, for a catch-up to ask after its own.
    private readonly HashSet<long> refusedWrites = [];

    // Unconfirmed: made while the server keeps the row, until a write holding it is confirmed. Unshared: made while it does not (kept for the run, not
    // counted). Held: the hold policy's, made over the row at the next load or catch-up. Local: over a store that shares nothing, until its write lands.
    private enum Kind { Unconfirmed, Unshared, Held, Local }

    private sealed class Kept(Func<T, T> apply, long tag, TNote note, Kind kind)
    {
        public readonly Func<T, T> Apply = apply;
        public readonly TNote Note = note;
        // When it was made: a write taken after it carries a newer tag, so a confirmation of that write retires it.
        public readonly long Tag = tag;
        public Kind Kind = kind;
        // In a write handed to the store; and the tag of the newest write that carried it.
        public bool Taken;
        public long WrittenTag;
        public TaskCompletionSource Saved = NewSignal();
        // The row a load read against a server that did not keep it, to be folded into the server's (SharedRowRules.Fold): no change of the person's, so
        // nothing is said of it.
        public bool Seed { get; init; }
        // A seed from the replica's copy of this device's own words (ISharedRows.ReplacedPrefix): the copy's bytes, for letting it go once folded in.
        public byte[]? Copy { get; init; }
    }

    public SharedRow(PrivateState state, string category, string id, SharedRowRules<T> rules)
    {
        this.state = state;
        this.category = category;
        this.id = id;
        this.rules = rules;
        replica = state.Shared is not null;
        value = serverValue = rules.Empty();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The row as this device holds it: the server's, with this device's changes the server has not taken yet made over it.</summary>
    public T Value { get { lock (sync) return value; } }

    /// <summary>The profile the row is loaded for; null while nothing is (no profile, or a row that could not be read).</summary>
    public string? Profile { get { lock (sync) return profile; } }

    /// <summary>The replica could not bring the row to the server's (<see cref="ISharedRowFollower.AbandonAsync"/>): the next load reads it again.</summary>
    public bool Stale { get { lock (sync) return stale; } }

    /// <summary>Moves with every change of <see cref="Value"/>, so a reader can tell whether what it worked out from the value is current.</summary>
    public long Version { get { lock (sync) return version; } }

    /// <summary>
    /// The row as the server last held it, as far as this device knows: loaded, taken from it, or what a write the server confirmed carried. What a store judges
    /// the server by while its own changes are still on their way.
    /// </summary>
    public T ServerValue { get { lock (sync) return serverValue; } }

    /// <summary>How many of this device's changes the server has not taken yet, held ones included; not those made while the server does not keep the row.</summary>
    public int Unconfirmed { get { lock (sync) return kept.Count(change => change.Kind is Kind.Unconfirmed or Kind.Held); } }

    /// <summary>
    /// True while a change is being made again over the server's row (<see cref="Change(Func{T, T}, TNote, out Task)"/>'s transform is then given the server's
    /// value, with this device's earlier changes made over it, rather than what this device held), for a change that is already done when the server's row holds it.
    /// </summary>
    public bool Remaking { get { lock (sync) return remaking; } }

    /// <summary>The save of the most recent change: awaiting it says whether that change reached the store.</summary>
    public Task LastSave { get { lock (sync) return lastSave; } }

    /// <summary>
    /// Completes once this device's own work on the row is done: no change unconfirmed, no write waiting, being written or delayed, and no load, catch-up or
    /// abandon on its way. Changes held because the server does not keep the row, or held until the next load, do not keep it from completing. A newer row of
    /// the server's may still be on its way.
    /// </summary>
    public Task Settled
    {
        get
        {
            lock (sync) return IsSettled ? Task.CompletedTask : (settled ??= NewSignal()).Task;
        }
    }

    /// <summary>
    /// Changes of this device's were let go: they no longer hold over another device's row, the replica could not bring this row to the server's, their write
    /// failed (drop) or can never go. Raised off the caller's thread with the notes they were made with, outside every lock, once <see cref="Value"/> is without them.
    /// </summary>
    public event EventHandler<IReadOnlyList<TNote>>? Dropped;

    /// <summary>
    /// The server's row replaced what was held (a catch-up), or what was held went back to it (a change let go), raised outside every lock once
    /// <see cref="Value"/> holds it.
    /// </summary>
    public event EventHandler? Replaced;

    /// <summary>
    /// Reads the row for the signed-in profile, and over a replica becomes its follower in the same step. Reads nothing when the same profile is loaded and
    /// not stale, unless <paramref name="reload"/> (a restore added a row beside the one held); and never while this device's changes are on their way to the
    /// server, which brings its row here as it comes; changes held after their write failed are written then all the same. A row that cannot be read leaves
    /// nothing loaded (<see cref="Profile"/> null) and throws; under hold the changes kept stay, shown over the empty row, until a load of the same profile can
    /// read it, or the replica hands over a readable row of it.
    /// </summary>
    /// <returns>True when the row was read.</returns>
    public async Task<bool> LoadAsync(bool reload = false)
    {
        // Counted from before it waits its turn, so the row is not settled with a load queued.
        lock (sync) busy++;
        await gate.WaitAsync().ConfigureAwait(false);
        List<TNote> dropped = [];
        try
        {
            var next = await state.ProfileAsync().ConfigureAwait(false);
            lock (sync)
            {
                if (loaded && next == profile && !stale && (!reload || kept.Any(change => change.Kind == Kind.Unconfirmed)))
                {
                    // Held now are changes whose write failed (under hold): the value holds them still, so a write of it now carries them (PumpAsync), with
                    // nothing read again, and even while changes made before them wait for the server.
                    if (kept.Any(change => change.Kind == Kind.Held))
                    {
                        dirty = true;
                        Kick();
                    }
                    return false;
                }
            }
            // From now until the row read is in place a change is refused (held, under the hold policy): one made meanwhile would be put back over by it.
            long confirmedBefore;
            lock (sync)
            {
                reading = true;
                confirmedBefore = confirmations;
            }
            // Every write still to be taken lands first, under the profile it was made for, so a row read again never comes back without this device's latest change.
            await FlushAsync().ConfigureAwait(false);
            T read;
            // The row read is the server's as far as this device knows: no write of this device's waits for the server, so a change it already holds is one the
            // server holds. One that waits holds this device's own words, which that write may yet lose with.
            var server = true;
            Exception? unreadable = null;
            try
            {
                var followed = next is null ? default : await state.FollowAsync(next, category, id, new Follower(this, next)).ConfigureAwait(false);
                server = !followed.Waiting;
                read = followed.Value is { } bytes ? Parse(bytes) : rules.Empty();
            }
            catch (Exception error)
            {
                unreadable = error;
                read = rules.Empty();
            }
            // This device's own words, kept by the replica when another device's row replaced them, to fold in.
            var copy = unreadable is null && next is not null ? await CopyAsync(next).ConfigureAwait(false) : null;
            lock (sync)
            {
                // A write of this device's confirmed since the read: the row read was the newest this device wrote, so the server holds it now.
                if (confirmations != confirmedBefore) server = true;
                // Never another profile's changes, whatever the new one holds. A row that could not be read leaves them the profile's they were made under, and
                // under hold so does a load that finds no profile: only a load of another profile lets them go.
                if (next is null ? !rules.HoldWhenAbandoned : keptForNamed && next != keptFor)
                {
                    foreach (var change in kept) change.Saved.TrySetException(new InvalidOperationException("Another profile was loaded."));
                    kept = [];
                    dirty = false;
                }
                if (next is not null)
                {
                    keptFor = next;
                    keptForNamed = true;
                }
                value = serverValue = read;
                carriedValues.Clear();
                profile = unreadable is null ? next : null;
                unreadableFor = unreadable is null ? null : next;
                loaded = unreadable is null;
                stale = false;
                reading = false;
                version++;
                // Under hold, what is kept waits for a row that can be read (and a profile to read it for), and shows over the empty one meanwhile.
                if ((unreadable is not null || next is null) && rules.HoldWhenAbandoned)
                {
                    foreach (var change in kept) change.Kind = Kind.Held;
                    value = Shown(read, kept);
                }
                if (loaded && next is not null && copy is { } words) SeedCopy(words, Kind.Held);
                // What was held until now is made over the row just read, and written.
                var held = kept.Where(change => change.Kind == Kind.Held).ToList();
                if (loaded && next is not null) SeedFold(next, read);
                if (loaded && next is not null && held.Count > 0)
                {
                    kept.RemoveAll(change => change.Kind == Kind.Held);
                    var (made, survivors) = Replay(read, held, dropped, null, server);
                    if (survivors.Count > 0 && !Same(made, read))
                    {
                        foreach (var change in survivors) change.Kind = KindNow(next);
                        kept.AddRange(survivors);
                        Rewrite(survivors);
                        value = made;
                    }
                    // Already what the row holds: nothing to write, and done. A copy's seed the row holds only as this device's waiting write stays, taken by
                    // that write: its confirmation lets the copy go, and if it loses, the catch-up folds the copy in again.
                    else foreach (var change in survivors)
                    {
                        change.Saved.TrySetResult();
                        if (change.Copy is not null && !server)
                        {
                            change.Kind = KindNow(next);
                            change.Taken = true;
                            kept.Add(change);
                        }
                        else ServerHolds(change);
                    }
                }
                Kick();
            }
            if (unreadable is not null) throw unreadable;
            return true;
        }
        finally
        {
            lock (sync) { busy--; reading = false; Settle(); }
            gate.Release();
            if (dropped.Count > 0) Dropped?.Invoke(this, dropped);
        }
    }

    /// <summary>
    /// Makes a change on the row held, at once, and writes the result behind it. The transform returns the new value, or the one it was given for no change;
    /// what it throws reaches the caller and changes nothing. Over a replica the change is kept until the server takes it, to be made again over the server's
    /// row if this write loses: then it is given that row rather than what this device holds (<see cref="Remaking"/>), and its throwing
    /// <see cref="InvalidOperationException"/> leaves it out. <paramref name="note"/> is what <see cref="Dropped"/> says of it, and
    /// <paramref name="saved"/> completes once the write carrying it has landed in the store (or fails with what failed it).
    /// </summary>
    public SharedRowChange Change(Func<T, T> change, TNote note, out Task saved)
    {
        saved = Task.CompletedTask;
        lock (sync)
        {
            var holding = profile is null || !loaded || stale || reading;
            if (holding && !rules.HoldWhenAbandoned) return SharedRowChange.Unavailable;
            var next = change(value);
            if (ReferenceEquals(next, value) || Same(next, value)) return SharedRowChange.Unchanged;
            value = next;
            version++;
            var kept = new Kept(change, SharedRowTags.Next(), note, holding ? Kind.Held : KindNow(profile!));
            this.kept.Add(kept);
            saved = lastSave = kept.Saved.Task;
            // Held: made over the row once it is read, and written then.
            if (!holding)
            {
                dirty = true;
                Kick();
            }
            Settle();
            return SharedRowChange.Changed;
        }
    }

    /// <summary>As <see cref="Change(Func{T, T}, TNote, out Task)"/>, for a caller that awaits <see cref="LastSave"/> or nothing.</summary>
    public SharedRowChange Change(Func<T, T> change, TNote note) => Change(change, note, out _);

    // Under the lock: what a change made now is kept as.
    private Kind KindNow(string owner) => !replica ? Kind.Local : state.Shares(owner, category, id) ? Kind.Unconfirmed : Kind.Unshared;

    private T Parse(byte[] bytes) => rules.Read is { } read ? read(bytes)
        : JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("The row could not be read.");

    private bool Same(T a, T b) => rules.Same is { } same ? same(a, b)
        : JsonSerializer.SerializeToUtf8Bytes(a).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));

    private bool IsSettled => busy == 0 && !dirty && !writing && !kept.Any(change => change.Kind == Kind.Unconfirmed);

    // Under the lock, after anything that may settle the row.
    private void Settle()
    {
        if (settled is { } signal && IsSettled)
        {
            settled = null;
            signal.TrySetResult();
        }
    }

    // ---- The writes ----

    // Under the lock: starts the pump when the value holds something no write has taken and nothing is writing.
    private void Kick()
    {
        if (writing || paused || !dirty) return;
        writing = true;
        pump = Task.Run(PumpAsync);
    }

    // One write at a time, each carrying the value as it stands when taken. A write that fails fails what it carried (UndoFailed) before the next is taken.
    private async Task PumpAsync()
    {
        while (true)
        {
            TimeSpan delay;
            Task flush;
            lock (sync)
            {
                delay = flushNow ? TimeSpan.Zero : rules.WriteDelay;
                flush = (flushed ??= NewSignal()).Task;
            }
            if (delay > TimeSpan.Zero) await Task.WhenAny(Task.Delay(delay), flush).ConfigureAwait(false);
            T snapshot;
            long tag;
            string owner;
            List<Kept> carried;
            // The saves this write answers, as they are now: a change made again later (Rewrite) gets a save of its own for the write that carries it then.
            List<TaskCompletionSource> saves;
            lock (sync)
            {
                if (!dirty || paused || profile is null)
                {
                    if (profile is null) dirty = false;
                    writing = false;
                    flushNow = false;
                    flushed = null;
                    Settle();
                    return;
                }
                dirty = false;
                snapshot = value;
                // Newer than every change it carries, and than any write an abandon before it named.
                tag = SharedRowTags.Next();
                owner = profile;
                // A change held after its write failed is in the value still, so this write carries it too and it is no longer held: made again at a load, it
                // would be put after the changes this write carries, which were made after it. Not while stale: the load that reads the row again makes those.
                carried = kept.Where(change => !change.Taken || change.Kind == Kind.Held && !stale).ToList();
                saves = carried.Select(change => change.Saved).ToList();
                foreach (var change in carried)
                {
                    change.Taken = true;
                    change.WrittenTag = tag;
                    if (change.Kind == Kind.Held) change.Kind = KindNow(owner);
                }
                if (replica)
                {
                    carriedValues[tag] = snapshot;
                    // The oldest stays: it may be the write on its way to the server, whose answer is waited for. Those after it wait unsent behind it, and the
                    // replica folds them into the newest, so their own tags are never confirmed.
                    if (carriedValues.Count > CarriedValuesKept) carriedValues.Remove(carriedValues.Keys.Skip(1).First());
                }
                lastTag = Math.Max(lastTag, tag);
            }
            Exception? failure = null;
            try { await state.WriteAsync(owner, category, id, snapshot, tag).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            List<TNote> dropped = [];
            var undone = false;
            lock (sync)
            {
                if (failure is not null) undone = Failed(carried, failure, dropped);
                // Over a store that shares nothing, what landed is the base from now on.
                else if (!replica)
                {
                    serverValue = snapshot;
                    kept.RemoveAll(change => change.Taken && change.WrittenTag <= tag);
                }
                Settle();
            }
            foreach (var save in saves)
                if (failure is null) save.TrySetResult();
                else save.TrySetException(failure);
            if (undone) Replaced?.Invoke(this, EventArgs.Empty);
            if (dropped.Count > 0) Dropped?.Invoke(this, dropped);
        }
    }

    // Under the lock: the write carrying `carried` failed. Hold: they are held, still in the value, to be written at the next load or catch-up. Drop: they are let
    // go and said to be, and the value is rebuilt from the base with every other kept change made again over it (one that no longer holds without them is let
    // go too). Returns whether the value went back.
    private bool Failed(List<Kept> carried, Exception failure, List<TNote> dropped)
    {
        // Every one it carried still kept (a refusal may have let some go), even one a rewrite meanwhile put in a later write: its caller was told it failed.
        var failed = carried.Where(kept.Contains).ToHashSet();
        if (failed.Count == 0) return false;
        if (rules.HoldWhenAbandoned)
        {
            foreach (var change in failed) change.Kind = Kind.Held;
            return false;
        }
        dropped.AddRange(failed.Select(change => change.Note));
        var (made, survivors) = Replay(serverValue, [.. kept.Where(change => !failed.Contains(change))], dropped, failure, server: false);
        kept = survivors;
        value = made;
        version++;
        // What is left that no write has taken is written as the value is now.
        dirty = kept.Any(change => !change.Taken);
        return true;
    }

    // Under the lock: the changes in `survivors`, made over a row just taken, are written again as one write (its tag, taken then, is newer than any an abandon
    // before it named, so the replica's cleanup after that abandon leaves it). Their own tags stay: a late confirmation of a write that carried them before
    // still retires them.
    private void Rewrite(List<Kept> survivors)
    {
        foreach (var change in survivors)
        {
            // A save whose write already landed was told; the change rides the new write unseen. One no write has taken yet keeps its caller's save.
            if (change.Taken) change.Saved = NewSignal();
            change.Taken = false;
        }
        dirty = true;
    }

    /// <summary>
    /// Writes now what waits out the write delay, done once it has landed in the store: for a quit, which would otherwise end the process with it unwritten.
    /// Throws what failed the write, when it failed.
    /// </summary>
    public async Task WriteNowAsync()
    {
        lock (sync) busy++;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Task[] waiting;
            // Not those held for the next load: no write takes them before it.
            // Only what this flush writes: nothing when no write is due (a seed of the row read, which no write takes until a change is made), and not those held
            // for the next load.
            lock (sync) waiting = dirty ? [.. kept.Where(change => !change.Taken && change.Kind != Kind.Held).Select(change => change.Saved.Task)] : [];
            await FlushAsync().ConfigureAwait(false);
            await Task.WhenAll(waiting).ConfigureAwait(false);
        }
        finally
        {
            lock (sync) { busy--; Settle(); }
            gate.Release();
        }
    }

    // Every change taken so far has landed, without waiting out the write delay. Under the gate (a load), so no catch-up pauses the pump meanwhile.
    private async Task FlushAsync()
    {
        while (true)
        {
            Task running;
            lock (sync)
            {
                flushNow = true;
                flushed?.TrySetResult();
                flushed = null;
                Kick();
                if (!writing)
                {
                    flushNow = false;
                    return;
                }
                running = pump;
            }
            await running.ConfigureAwait(false);
        }
    }

    // Under the gate: no write is taken from now until Resume, and the one being written has landed.
    private async Task PauseAsync()
    {
        Task running;
        lock (sync)
        {
            busy++;
            paused = true;
            // A write delay still running ends now: the pump finds itself paused and stops.
            flushed?.TrySetResult();
            flushed = null;
            running = writing ? pump : Task.CompletedTask;
        }
        await running.ConfigureAwait(false);
    }

    private void Resume()
    {
        lock (sync)
        {
            busy--;
            paused = false;
            Kick();
            Settle();
        }
    }

    // Under the lock: each change made again over `over` as it was made here; one that no longer holds is left out, said to be, and its save (when no write
    // took it yet) fails with `failure` or what it threw. One that leaves the row as it was is already done there, and retired, but for a copy's seed over a row
    // that may not be the server's (`server` false: this device's own words, or the server's as last known): kept, so the copy goes only once the server holds it.
    private (T Next, List<Kept> Survivors) Replay(T over, List<Kept> changes, List<TNote> dropped, Exception? failure, bool server)
    {
        var next = over;
        var survivors = new List<Kept>();
        remaking = true;
        try
        {
            foreach (var change in changes)
            {
                try
                {
                    var made = change.Apply(next);
                    if (ReferenceEquals(made, next) && (change.Copy is null || server))
                    {
                        change.Saved.TrySetResult();
                        ServerHolds(change);
                        continue;
                    }
                    next = made;
                    survivors.Add(change);
                }
                catch (InvalidOperationException error) { LetGo([change], failure ?? error, dropped); }
            }
        }
        finally { remaking = false; }
        return (next, survivors);
    }

    // Under the lock: the changes made over `over` to be shown, with nothing retired or let go (a row that could not be read, under hold).
    private T Shown(T over, List<Kept> changes)
    {
        var next = over;
        remaking = true;
        try
        {
            foreach (var change in changes)
                try { next = change.Apply(next); }
                catch (InvalidOperationException) { /* made again over a row that can be read, it is let go there */ }
        }
        finally { remaking = false; }
        return next;
    }

    // Under the lock, at a load that read `read` for `owner`: against a server that does not keep the row, what was read is this device's own (this run's, or
    // a run's before it whose changes went with it), so with a fold rule it is kept as the first change, folded into the server's row when that comes, and the
    // changes made since are made over it in order. It replaces the one an earlier load kept.
    private void SeedFold(string owner, T read)
    {
        if (!replica || rules.Fold is not { } fold || state.Shares(owner, category, id) || Same(read, rules.Empty())) return;
        kept.RemoveAll(change => change.Seed && change.Copy is null);
        kept.Insert(0, new Kept(server => fold(read, server), SharedRowTags.Next(), default!, Kind.Unshared) { Seed = true });
    }

    // The replica's copy of this device's own words of the row, which another device's replaced before this device had them folded in: read only by a row that
    // folds them (SharedRowRules.Fold), and none when it cannot be read.
    private async Task<(byte[] Bytes, T Words)?> CopyAsync(string owner)
    {
        if (!replica || rules.Fold is null) return null;
        try { return await state.ReplacedAsync(owner, category, id).ConfigureAwait(false) is { } bytes ? (bytes, Parse(bytes)) : null; }
        catch (Exception) { return null; }
    }

    // Under the lock: the copy kept as the first change, folded into the server's row ahead of the changes made since, and let go once the server holds it (a
    // write holding it confirmed, or the server's row holding it already: ServerHolds), not when a write of it lands here: a write that then loses after a
    // restart is made again from what the next run kept, and only the copy still holds those words then. It replaces a seed from the copy an earlier load or
    // catch-up kept.
    private void SeedCopy((byte[] Bytes, T Words) copy, Kind kind)
    {
        // The server holds it already, and its deletion has not landed yet: folded in again, it would bring back what another device let go since.
        if (copiesHeld.Any(held => held.AsSpan().SequenceEqual(copy.Bytes))) return;
        var fold = rules.Fold!;
        foreach (var earlier in kept.Where(change => change.Copy is not null)) earlier.Saved.TrySetException(new InvalidOperationException("Folded in again."));
        kept.RemoveAll(change => change.Copy is not null);
        var seed = new Kept(server => fold(copy.Words, server), SharedRowTags.Next(), default!, kind) { Seed = true, Copy = copy.Bytes };
        kept.Insert(0, seed);
    }

    // Under the lock: the server holds `change`; a seed from the copy lets the copy go (off the lock, and only if no newer replacement has put others there).
    private void ServerHolds(Kept change)
    {
        if (change.Copy is not { } copy || keptFor is not { } owner) return;
        copiesHeld.Add(copy);
        _ = Task.Run(async () =>
        {
            try { await state.ForgetReplacedAsync(owner, category, id, copy).ConfigureAwait(false); }
            catch (Exception) { /* kept: the next load folds it in again */ }
        });
    }

    // Under the lock: changes let go, said to be (their notes), and each one's save, when no write has answered it yet, failing with `why`.
    private static void LetGo(IEnumerable<Kept> changes, Exception why, List<TNote> dropped)
    {
        foreach (var change in changes)
        {
            if (!change.Seed) dropped.Add(change.Note);
            change.Saved.TrySetException(why);
        }
    }

    // ---- What the replica tells ----

    // The server's row, handed over by the replica: each change still kept is made again over it, in the order made, and written. No write is taken
    // meanwhile, and the one being written lands first (it was made over the old row); this one has landed when this returns, so the replica sends nothing in
    // between.
    private async Task<SharedRowCaughtUp> CatchUpAsync(string owner, byte[]? current)
    {
        lock (sync) busy++;
        await gate.WaitAsync().ConfigureAwait(false);
        List<TNote> dropped = [];
        SharedRowCaughtUp outcome;
        Kept? last = null;
        Exception? failed = null;
        try
        {
            await PauseAsync().ConfigureAwait(false);
            try
            {
                var host = current is null ? rules.Empty() : Parse(current);
                var copy = await CopyAsync(owner).ConfigureAwait(false);
                lock (sync)
                {
                    // The row the last load could not read, readable now: taken as that load would have taken it, and what was held is made over it below.
                    if (owner != profile && owner == unreadableFor)
                    {
                        profile = owner;
                        loaded = true;
                        unreadableFor = null;
                    }
                    // A profile no longer loaded: nothing here holds this row.
                    if (owner != profile) return new(false, 0);
                    // The waiting writes of the row are all this device's made over the older row.
                    var through = kept.Count > 0 ? lastTag : 0;
                    if (copy is { } words) SeedCopy(words, KindNow(owner));
                    var (next, survivors) = Replay(host, kept, dropped, null, server: true);
                    serverValue = host;
                    // The writes before were made over the older row: none of them is confirmed now.
                    carriedValues.Clear();
                    if (survivors.Count > 0 && !Same(next, host))
                    {
                        foreach (var change in survivors) change.Kind = KindNow(owner);
                        kept = survivors;
                        Rewrite(survivors);
                        last = survivors[^1];
                        value = next;
                        outcome = new(true, through);
                    }
                    else
                    {
                        // Nothing of this device's is left to send (left out, or already what the server holds): the server's row as it is.
                        foreach (var change in kept) {
                            change.Saved.TrySetResult();
                            ServerHolds(change);
                        }
                        kept = [];
                        dirty = false;
                        value = host;
                        outcome = new(false, through);
                    }
                    version++;
                    stale = false;
                    flushNow = true;
                }
            }
            finally { Resume(); }
            if (last is not null)
            {
                Task landing;
                lock (sync) landing = last.Saved.Task;
                try { await landing.ConfigureAwait(false); }
                catch (Exception error) { failed = error; }
                lock (sync)
                {
                    // The replica would never send that write (too large for the server): nothing of it was queued, so the writes made before over the older row
                    // are still there, and are the replica's to drop.
                    if (refusedWrites.Contains(last.WrittenTag))
                    {
                        outcome = new(false, last.WrittenTag);
                        failed = null;
                    }
                    refusedWrites.RemoveWhere(tag => tag <= last.WrittenTag);
                }
            }
        }
        finally
        {
            lock (sync) { busy--; Settle(); }
            gate.Release();
        }
        Replaced?.Invoke(this, EventArgs.Empty);
        // What the catch-up left out is said even when its write then failed: the abandon that follows no longer holds those changes to say.
        if (dropped.Count > 0) Dropped?.Invoke(this, dropped);
        // Its local write failing reaches the replica, which abandons this follower.
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return outcome;
    }

    // Tags grow across profiles and runs, so a late confirmation of an older write never takes a newer change for done. Every kept change at or below the tag
    // is retired, whatever it was kept for: a write the server took holds it. Called by the replica's worker, as CatchUpAsync is, so the two never overlap.
    private void Confirm(long tag, bool last)
    {
        lock (sync)
        {
            confirmations++;
            if (carriedValues.TryGetValue(tag, out var carried)) serverValue = carried;
            foreach (var older in carriedValues.Keys.Where(written => written <= tag).ToList()) carriedValues.Remove(older);
            // A seed goes with the confirmation of the row's last waiting write, even one from a run before it (an older tag): the seed is the row the replica
            // held at the load, which the replica's newest write of it carries (those not sent yet are folded into it), so the server holds it then. Kept, it
            // would fold that row in again over another device's that has let marks go since. Not with an earlier one: a write sent before the restart goes
            // again as it was, without the marks of the write queued behind it, which the seed alone still holds should that one lose. A copy's seed goes with
            // any write that carries it: one kept at a load over a waiting write (taken, by no write of this run's) goes with the first confirmation, since every
            // write waiting then was made after the copy, over it, or holds the words the copy was taken from (#168).
            foreach (var held in kept.Where(change => change.Tag < tag || change.Seed && last || change.Copy is not null && change.Taken && change.WrittenTag <= tag).ToList())
            {
                kept.Remove(held);
                ServerHolds(held);
            }
            refusedWrites.RemoveWhere(refused => refused <= tag);
            Settle();
        }
    }

    // The replica will never send the write tagged `through` (too large for the server, not JSON, or refused by it): the changes it alone carried, tagged above
    // `after`, are let go and said to be under either policy, since made again they could only be refused again. What is held goes back to the server's row as
    // last known with the changes left made again over it (one that no longer holds without them is let go too), and is written behind the writes before,
    // which still carry what was let go, with a newer tag: a write of theirs not sent yet is folded into it, and one the server takes first is written over.
    private void Refuse(string owner, long after, long through)
    {
        List<TNote> dropped = [];
        lock (sync)
        {
            if (owner != profile) return;
            refusedWrites.Add(through);
            carriedValues.Remove(through);
            // Those whose newest write was one of these: a change a later write carries again is that write's to answer for.
            var refused = kept.Where(change => change.Taken && change.WrittenTag > after && change.WrittenTag <= through).ToHashSet();
            if (refused.Count == 0) return;
            LetGo(refused, new InvalidDataException("The server cannot keep this change."), dropped);
            var (next, survivors) = Replay(serverValue, [.. kept.Where(change => !refused.Contains(change))], dropped, null, server: false);
            kept = survivors;
            value = next;
            version++;
            if (survivors.Count > 0) Rewrite(survivors);
            // A write handed to the store after the refused one carries what was let go too (a rename of a refused label, itself let go above): it waits behind
            // the refused one unsent, so the value as it is now is written over it even with nothing of this device's left.
            if (survivors.Count > 0 || lastTag > through)
            {
                dirty = true;
                Kick();
            }
            Settle();
        }
        Replaced?.Invoke(this, EventArgs.Empty);
        Dropped?.Invoke(this, dropped);
    }

    // The replica could not bring the row to the server's: the kept changes are let go (said to be, and the value goes back to the server's row as last known)
    // or held (HoldWhenAbandoned), the next load reads the row again, and every write taken has landed when this returns (the replica then drops them, up to
    // the tag returned). Under the gate, so a load on its way does not clear `stale` behind it.
    private async Task<long> AbandonAsync(string owner)
    {
        List<TNote> dropped = [];
        long through;
        var undone = false;
        lock (sync) busy++;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await PauseAsync().ConfigureAwait(false);
            try
            {
                lock (sync)
                {
                    through = lastTag;
                    if (owner != profile) return through;
                    stale = true;
                    carriedValues.Clear();
                    dirty = false;
                    if (rules.HoldWhenAbandoned)
                        foreach (var change in kept) change.Kind = Kind.Held;
                    else
                    {
                        LetGo(kept, new InvalidOperationException("The row is being read again."), dropped);
                        kept = [];
                        undone = !ReferenceEquals(value, serverValue);
                        value = serverValue;
                        version++;
                    }
                }
            }
            finally { Resume(); }
        }
        finally
        {
            lock (sync) { busy--; Settle(); }
            gate.Release();
        }
        if (undone) Replaced?.Invoke(this, EventArgs.Empty);
        if (dropped.Count > 0) Dropped?.Invoke(this, dropped);
        return through;
    }

    private sealed class Follower(SharedRow<T, TNote> owner, string profile) : ISharedRowFollower
    {
        public Task<SharedRowCaughtUp> CatchUpAsync(byte[]? current, CancellationToken cancellationToken) => owner.CatchUpAsync(profile, current);
        public void Confirmed(long tag, bool last) => owner.Confirm(tag, last);
        public void Refused(long after, long through) => owner.Refuse(profile, after, through);
        public Task<long> AbandonAsync() => owner.AbandonAsync(profile);
    }
}
