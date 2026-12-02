using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// The private reading choice as one setting for every device (it is a promise to the other person, not a device
/// setting), in a client of a server (<c>local</c> and <c>remote</c>) only. The in-process app and the loopback never
/// make one: their choice is <c>app-preferences.json</c> and the gate reads it.
/// </summary>
/// <remarks>
/// <para><b>Where the choice is read from</b>, decided at each moment from what the replica knows of its server
/// (<see cref="ReplicatedStateStore.ServerKnownAsync"/>: settling or no version is unknown):</para>
/// <list type="bullet">
/// <item><b>Rows</b> (the server keeps them: protocol 7 or later, and a connection has settled during this run): a
/// service is private unless its row (<see cref="SharedCategories.PrivateReadingKey"/>) says it is not. <b>No row means
/// private</b>, the same as an unreadable one. A change made in Settings writes that service's row, and another
/// device's change arrives as a row. Every choice made this way is also kept in this app's saved choice
/// (<c>app-preferences.json</c>), so a rollback, a server older than 7 or the in-process app finds the last shared
/// answer there and not a stale one.</item>
/// <item><b>Files</b> (the server is older than 7): this device's own saved choice, and a change made here is saved
/// there. A service is private if the saved choice or its last shared row says so; a change made here is also written
/// to the row (held for a server that keeps it), so the person's own "not private" is not undone by a row from
/// before.</item>
/// <item><b>Unknown</b>: every service private. That is the state until a connection has settled <i>during this run</i>
/// (whatever the replica holds is last run's, and another device may have turned private reading on since), while a
/// connection is up and not settled, and with no profile to file the rows under. A read receipt cannot be taken
/// back.</item>
/// </list>
/// <para><b>Private unless known otherwise.</b> The <see cref="PrivateReading"/> given to this starts private for every
/// service (the app makes it so for a client of a server before this exists), and this applies Unknown at once on
/// creating itself and whenever a connection begins, before anything is read. A device that is offline after a
/// connection settled keeps the value it had then. A person's change in Settings while the choice is Unknown is not
/// taken (it cannot be shared yet); the dialog shows the choice private again.</para>
/// <para><b>Concurrent changes.</b> Each service is its own row, so a toggle of one service never undoes a toggle of
/// another made at the same time. A change of this device's is held as the value of its service from the moment it is
/// made until the replica has been given it, so a row read in between cannot undo it for a moment. A <i>private</i>
/// choice is written unconditionally and always (the more private answer wins any race; one that failed to write is
/// kept and tried again). A <i>not private</i> choice is written only while the server's row is still at the rev it was
/// chosen against: a newer write of another device's, a private one above all, is never undone by an older queued one
/// arriving after it, and this device then shows the server's answer.</para>
/// <para>Whether the server has moved on is checked under one lock with the application of the choice
/// (<c>knowledge</c>), so a connection that begins while a refresh is under way cannot be overwritten with the last
/// connection's rows.</para>
/// <para>Logs carry fixed words and counts: <c>private-reading source=rows|files|unknown</c>, and
/// <c>private-reading service= on|off source=</c> for each change.</para>
/// </remarks>
internal sealed class SharedPrivateReading : IDisposable
{
    private enum Source { Unknown, Rows, Files }

    // What the person chose for a service and has not been given to the replica yet: the value, and for "not private"
    // the rev of the server's row it was chosen against. The rev and the epoch of the space it was read in are one
    // condition (IfEpoch): a write made later still names the space its rev belongs to.
    private sealed record Override(bool Private, long IfRev, string? IfEpoch = null);
    // One service's row as the replica holds it: explicit (null: none written), its rev and the epoch that rev belongs
    // to.
    private readonly record struct RowState(bool? Explicit, long Rev, string? Epoch = null);

    private readonly ReplicatedStateStore replica;
    private readonly PrivateReading reading;
    private readonly IAccessTokenStore tokens;
    private readonly Func<IReadOnlyList<ReadService>> local;
    private readonly Action<IReadOnlyList<ReadService>> saveLocal;
    private readonly Action<string>? log;
    // Refreshes and this device's writes, one at a time.
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private readonly Dictionary<ReadService, Override> overrides = [];
    private readonly Dictionary<ReadService, RowState> rows = [];
    private volatile Source source = Source.Unknown;
    private Source logged = (Source)(-1);
    private bool disposed;
    // Under the lock: moves each time the connection's state changes (a connection began, a connection settled), so a
    // look begun before it applies nothing; the services the choice has on, as last made; the keys of this profile's
    // rows (what a change from the server is tested against); what was last kept in the saved choice.
    private int knowledge;
    // Under the lock: the rev of the newest private (or deleted) row of each service the replica was given by the
    // server during this connection (see Taken).
    private readonly Dictionary<ReadService, long> newer = [];
    // Under the lock: the epoch each `newer` rev was seen in.
    private readonly Dictionary<ReadService, string?> newerEpoch = [];
    // Under the lock: the newest rev the person had been shown when they chose "not private" for a service this
    // connection. A row at or before it is old news to that choice (the answer to this device's own older write, read
    // back after the choice was written) and does not undo it.
    private readonly Dictionary<ReadService, long> knew = [];
    // Under the lock: the epoch each `knew` rev was shown in.
    private readonly Dictionary<ReadService, string?> knewEpoch = [];
    private HashSet<ReadService> shown = [.. PrivateReading.All];
    private HashSet<string>? ownKeys;
    private Dictionary<string, ReadService>? ownMap;
    private string? mirrored;

    /// <param name="local">The saved choice of this app (<c>app-preferences.json</c>), read when the server keeps no
    /// such rows.</param>
    /// <param name="saveLocal">Where a change made while the server keeps no such rows is saved, and where every shared
    /// answer is kept as well.</param>
    public SharedPrivateReading(ReplicatedStateStore replica, PrivateReading reading, IAccessTokenStore tokens, Func<IReadOnlyList<ReadService>> local,
        Action<IReadOnlyList<ReadService>> saveLocal, Action<string>? log = null)
    {
        Writer = (key, bytes, ifRev, ifEpoch) => ifRev is { } rev ? replica.WriteIfAsync(key, bytes, rev, ifEpoch) : replica.WriteAsync(key, bytes);
        this.replica = replica; this.reading = reading; this.tokens = tokens; this.local = local; this.saveLocal = saveLocal; this.log = log;
        // Private before anything else is decided; the gate and the settings read this object from now on.
        reading.Apply(PrivateReading.All, "unknown");
        reading.Follow(Save);
        replica.RemoteChanged += OnRemote;
        replica.ServerKnowledgeChanged += OnKnowledge;
        _ = RefreshAsync();
    }

    /// <summary>How an answer is given to the replica: the key, the value, and the rev it is conditional on with the
    /// epoch that rev was read in (none: unconditional). Replaceable for the offline checks.</summary>
    internal Func<string, byte[], long?, string?, Task> Writer { get; set; }

    /// <summary>Awaited after the rows are read and before the choice is applied. For the offline checks, which make a
    /// connection begin in between.</summary>
    internal Func<Task>? AfterRead { get; set; }

    private int refreshes;

    /// <summary>How many looks at the choice have been made. For the offline checks (a change to another row must not
    /// cause one).</summary>
    internal int Refreshes => Volatile.Read(ref refreshes);

    /// <summary>Where the choice is read from now:<c>rows</c>, <c>files</c> or <c>unknown</c> (every service private).
    /// For the offline checks.</summary>
    public string SourceWord => source switch { Source.Rows => "rows", Source.Files => "files", _ => "unknown" };

    // A connection began (not settled: private at once, here, before anything is read) or settled (read again).
    private void OnKnowledge(object? sender, EventArgs e)
    {
        if (disposed) return;
        bool settling;
        lock (sync)
        {
            knowledge++;
            settling = replica.ServerNow.Settling;
            // A new connection's sync is about to take the server's rows again (a restarted server may number them
            // anew): what was passed over before means nothing to it.
            if (settling) { newer.Clear(); knew.Clear(); UnknownLocked(); }
        }
        if (settling) Log(Source.Unknown);
        else _ = RefreshAsync();
    }

    private void OnRemote(object? sender, SharedRowsChange change)
    {
        // Only this choice's own rows: every other row of the category changes without this having anything to read.
        // Before the keys are known, any will do.
        HashSet<string>? own;
        lock (sync) own = ownKeys;
        if (own is null ? change.Keys.Any(key => key.StartsWith(SharedCategories.Preferences + ":", StringComparison.Ordinal)) : change.Keys.Any(own.Contains)) _ = RefreshAsync();
    }

    // The replica has taken a row of this choice from the server (called on its thread, before its transaction commits,
    // with nothing awaited). A move toward private is applied here and now: the look at the choice that follows waits
    // its turn behind the gate (a write of this device's may hold it), and a conversation that is open reads in the
    // meantime. A move toward "not private" waits for that look, as it only ever lowers the guard.
    private void Taken(string key, bool? value, long rev, string? epoch)
    {
        if (value == false || disposed) return;
        string word;
        lock (sync)
        {
            if (ownMap is not { } map || !map.TryGetValue(key, out var service)) return;
            // Old news only within the space the person was shown it in: a rev of another space's numbering says
            // nothing of this row.
            if (rev > 0 && rev <= knew.GetValueOrDefault(service) && (epoch is null || knewEpoch.GetValueOrDefault(service) is not { } shownIn || shownIn == epoch)) return;
            // Any look that read the rows before this one holds older data than this row: it applies nothing (the look
            // that follows this row's event reads it). A look may never take a service from private to "not private" on
            // data older than the newest row taken, and the generation is what it checks, under this lock, when it
            // applies.
            knowledge++;
            // Remembered whatever the source is now, and whether or not a write of this device's is pending for the row
            // (the replica then keeps this device's own words in the row, with the rev it had, until that write loses):
            // a look that reads the replica must not take the service back to "not private" from that older row.
            if (rev >= newer.GetValueOrDefault(service)) newerEpoch[service] = epoch;
            newer[service] = Math.Max(newer.GetValueOrDefault(service), rev);
            // A "not private" answer of the person's that was chosen against an older row than this one, or in another
            // space, cannot land (its write is conditional on that rev and its epoch): let it go now, or the look that
            // follows would put it back over the private row.
            if (overrides.TryGetValue(service, out var mine) && !mine.Private && (mine.IfRev < rev || epoch is not null && mine.IfEpoch is not null && mine.IfEpoch != epoch)) overrides.Remove(service);
            if (source == Source.Unknown) return;
            rows[service] = new(value, rev, epoch);
            var on = EffectiveLocked();
            shown = [.. on];
            word = source == Source.Rows ? "rows" : "files";
            reading.Apply(on, word);
        }
    }

    /// <summary>The saved choice of this app changed (a backup restore): it is what runs while the server keeps no such
    /// rows.</summary>
    public void LocalChanged()
    {
        if (source == Source.Files) _ = RefreshAsync();
    }

    // Under the lock. Every service private, now.
    private void UnknownLocked()
    {
        source = Source.Unknown;
        shown = [.. PrivateReading.All];
        reading.Apply(PrivateReading.All, "unknown");
    }

    private void MakeUnknown()
    {
        lock (sync) UnknownLocked();
        Log(Source.Unknown);
    }

    /// <summary>
    /// Reads where the choice comes from and what it is, and makes the gate's choice that. Safe to call at any time and
    /// from any thread; the newest look wins.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (disposed) return;
        try
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { await ApplyAsync().ConfigureAwait(false); }
            finally { gate.Release(); }
        }
        catch (Exception failure)
        {
            // Not knowing is private; the next event looks again.
            try { MakeUnknown(); } catch (Exception) { /* the gate keeps what it has */ }
            log?.Invoke($"private-reading refresh failed error={failure.GetType().Name}");
        }
    }

    // Under the gate.
    private async Task ApplyAsync()
    {
        Interlocked.Increment(ref refreshes);
        int seen;
        lock (sync) seen = knowledge;
        var view = await replica.ServerKnownAsync().ConfigureAwait(false);
        var profile = await NotificationIdentity.ProfileAsync(tokens).ConfigureAwait(false);
        if (view.Settling || view.Version <= 0 || view.Version >= ProtocolVersion.SharedReading && profile is null)
        {
            lock (sync) { if (seen == knowledge) UnknownLocked(); }
            Log(Source.Unknown);
            return;
        }
        var states = new Dictionary<ReadService, RowState>();
        if (profile is not null)
        {
            foreach (var service in PrivateReading.All) states[service] = await ReadRowAsync(profile, service).ConfigureAwait(false);
            var keys = PrivateReading.All.ToDictionary(service => SharedCategories.PrivateReadingKey(profile, PrivateReading.Word(service)));
            lock (sync) { ownKeys = [.. keys.Keys]; ownMap = keys; }
            // What the server said of a row this device has a write pending for, kept by the replica: this device's own
            // words stand in the row it reads, at an older rev, and a connection that ended (or a restart) since the
            // server's newer private row arrived has forgotten it otherwise.
            var passed = await replica.PrivateReading.PassedOverPrivateAsync([.. keys.Keys]).ConfigureAwait(false);
            lock (sync)
                foreach (var (key, service) in keys)
                    if (passed.TryGetValue(key, out var newest) && newest > states[service].Rev) newer[service] = Math.Max(newer.GetValueOrDefault(service), newest);
            replica.PrivateReading.Follow(keys.Keys, Taken);
        }
        if (AfterRead is { } between) await between().ConfigureAwait(false);
        if (view.Version < ProtocolVersion.SharedReading)
        {
            // A device that has been on a server of 7 or later cannot know the shared choice here: another device may
            // have turned private on while it was away, and what it saved or last read is no longer that. Every service
            // private, saved so, until it is on a server of 7 or later again; the person turns a service off again in
            // Settings, which is saved here (and written to its row, held for such a server) and kept. A device that
            // never shared keeps its own saved choice.
            if (await replica.PeakProtocolAsync().ConfigureAwait(false) >= ProtocolVersion.SharedReading)
            {
                saveLocal([.. PrivateReading.All]);
                lock (sync) mirrored = null;
                await replica.ForgetPeakAsync().ConfigureAwait(false);
                log?.Invoke("private-reading shared before reset=all_private");
            }
            // A server that keeps no such rows: this device's own saved choice. A service a shared row said was private
            // (the last answer of a server that did keep them) stays private here too, until the person says otherwise
            // in Settings (which writes the row as well).
            lock (sync)
            {
                if (seen != knowledge) return;
                RememberLocked(states);
                source = Source.Files;
                var priv = EffectiveLocked();
                shown = [.. priv];
                reading.Apply(priv, "files");
            }
            Log(Source.Files);
            return;
        }
        bool applied;
        List<ReadService> on = [];
        lock (sync)
        {
            applied = seen == knowledge;
            if (applied)
            {
                RememberLocked(states);
                source = Source.Rows;
                on = EffectiveLocked();
                shown = [.. on];
                reading.Apply(on, "rows");
            }
        }
        if (!applied) return;
        Log(Source.Rows);
        Mirror(on);
        // A change the person made while the choice was not read from the rows is given to the replica now.
        bool waiting;
        lock (sync) waiting = overrides.Count > 0;
        if (waiting) _ = WriteAsync();
    }

    // Under the lock.
    private void RememberLocked(Dictionary<ReadService, RowState> states)
    {
        rows.Clear();
        foreach (var (service, state) in states)
            // The row the replica holds is older than a private (or deleted) one the server has shown it: this device's
            // own pending write is in the replica's row, and the server's newer answer is private.
            rows[service] = newer.TryGetValue(service, out var rev) && state.Rev < rev ? new(true, rev, newerEpoch.GetValueOrDefault(service)) : state;
    }

    // Under the lock: the choice as it stands, this device's changes the replica has not been given over the rows'
    // answer. From the rows: no row is private. From the files (a server older than 7): this PC's saved choice, and
    // private also for a service whose last row says so.
    private List<ReadService> EffectiveLocked()
    {
        var saved = source == Source.Files ? new HashSet<ReadService>(local()) : null;
        return [.. PrivateReading.All.Where(service => overrides.TryGetValue(service, out var mine) ? mine.Private
            : saved is not null ? saved.Contains(service) || rows.TryGetValue(service, out var row) && row.Explicit == true
            : !rows.TryGetValue(service, out var state) || state.Explicit != false)];
    }

    // The shared answer, kept in this app's saved choice as well: the in-process app, a server older than 7 and a
    // rollback read it from there, and a stale "not private" kept there would be a receipt they sent on the strength of
    // an answer the other devices no longer hold.
    private void Mirror(IReadOnlyCollection<ReadService> on)
    {
        var word = string.Join("|", PrivateReading.All.Where(on.Contains).Select(PrivateReading.Word));
        lock (sync)
        {
            if (word == mirrored) return;
            mirrored = word;
        }
        try { saveLocal([.. on]); }
        catch (Exception failure) { log?.Invoke($"private-reading mirror failed error={failure.GetType().Name}"); }
    }

    // True (private) unless the row says false: no row, a row that is not a boolean and a row that cannot be read are
    // all private. The rev is the replica's.
    private async Task<RowState> ReadRowAsync(string profile, ReadService service)
    {
        try
        {
            var (bytes, rev, epoch) = await replica.ReadWithRevAsync(SharedCategories.PrivateReadingKey(profile, PrivateReading.Word(service))).ConfigureAwait(false);
            return new(bytes is null ? null : JsonSerializer.Deserialize<bool?>(bytes) is not false, rev, epoch);
        }
        catch (Exception) { return new(true, 0); }
    }

    /// <summary>
    /// A person's change in Settings (<see cref="PrivateReading.Set"/> has already made it): written to the rows, or
    /// saved to the files while the server keeps none. Not taken while the choice is unknown.
    /// </summary>
    public void Save(IReadOnlyCollection<ReadService> now)
    {
        var current = source;
        if (current == Source.Unknown)
        {
            // Private again at once, here, and the dialog (which follows the choice) with it; then looked at again, in
            // case the server is known by now.
            MakeUnknown();
            log?.Invoke("private-reading change refused reason=host_unknown");
            _ = RefreshAsync();
            return;
        }
        if (current == Source.Files) saveLocal([.. now]);
        // Held from this moment, before anything is awaited, so a refresh that runs first cannot put the old value
        // back. Only the services the person changed (against what was shown): the others stay the rows', so another
        // device's change to them is never written over by a stale one. A "not private" answer carries the rev of the
        // row it was chosen against.
        lock (sync)
        {
            foreach (var service in PrivateReading.All)
                if (now.Contains(service) != shown.Contains(service))
                {
                    var chosenAgainst = now.Contains(service) || !rows.TryGetValue(service, out var state) ? default : state;
                    overrides[service] = new(now.Contains(service), chosenAgainst.Rev, chosenAgainst.Epoch);
                    // A deliberate "not private" is written against the newest rev the person was shown (the forced one
                    // included), so what was passed over before it is not news.
                    if (!now.Contains(service))
                    {
                        newer.Remove(service);
                        var sameSpace = knewEpoch.GetValueOrDefault(service) is not { } before || overrides[service].IfEpoch is not { } after || before == after;
                        knew[service] = sameSpace ? Math.Max(knew.GetValueOrDefault(service), overrides[service].IfRev) : overrides[service].IfRev;
                        knewEpoch[service] = overrides[service].IfEpoch;
                    }
                }
            var on = EffectiveLocked();
            shown = [.. on];
            reading.Apply(on, current == Source.Rows ? "rows" : "files");
        }
        _ = WriteAsync();
    }

    // Gives the replica the changes the person made, each written as it was chosen. Always written: a private one even
    // when the row says private already, since another device's write may be on its way and the person's answer must be
    // the one in the server's order after it; a "not private" one against the rev it was chosen against.
    private async Task WriteAsync()
    {
        try
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (source == Source.Unknown) return;
                var profile = await NotificationIdentity.ProfileAsync(tokens).ConfigureAwait(false);
                if (profile is null) return;
                KeyValuePair<ReadService, Override>[] wanted;
                lock (sync) wanted = [.. overrides];
                var written = 0;
                foreach (var (service, change) in wanted)
                {
                    var key = SharedCategories.PrivateReadingKey(profile, PrivateReading.Word(service));
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(change.Private);
                    try
                    {
                        await Writer(key, bytes, change.Private ? null : change.IfRev, change.Private ? null : change.IfEpoch).ConfigureAwait(false);
                    }
                    catch (Exception failure)
                    {
                        // A private choice that did not get written is kept and tried again at the next look; a "not
                        // private" one is let go, so the answer shown is the rows' (private unless they say otherwise).
                        log?.Invoke($"private-reading write failed error={failure.GetType().Name}");
                        if (!change.Private) lock (sync) { if (overrides.TryGetValue(service, out var still) && still == change) overrides.Remove(service); }
                        continue;
                    }
                    lock (sync)
                    {
                        // The replica holds it now (and sends it on); the override is no longer needed unless the
                        // person changed it again meanwhile.
                        if (overrides.TryGetValue(service, out var still) && still == change) overrides.Remove(service);
                        rows[service] = new(change.Private, rows.TryGetValue(service, out var held) ? held.Rev : 0, held.Epoch);
                    }
                    written++;
                }
                if (written > 0) log?.Invoke($"private-reading shared written n={written}");
                List<ReadService> on;
                lock (sync)
                {
                    on = EffectiveLocked();
                    if (source != Source.Unknown)
                    {
                        shown = [.. on];
                        reading.Apply(on, source == Source.Rows ? "rows" : "files");
                    }
                }
                if (source == Source.Rows) Mirror(on);
            }
            finally { gate.Release(); }
        }
        catch (Exception failure)
        {
            log?.Invoke($"private-reading write failed error={failure.GetType().Name}");
            // The answers shown are the rows' and the private choices kept; a "not private" one that did not get
            // written is let go.
            lock (sync) foreach (var (service, change) in overrides.ToArray()) if (!change.Private) overrides.Remove(service);
            _ = RefreshAsync();
        }
    }

    private void Log(Source now)
    {
        lock (sync)
        {
            if (logged == now) return;
            logged = now;
        }
        log?.Invoke($"private-reading source={(now switch { Source.Rows => "rows", Source.Files => "files", _ => "unknown" })} on={PrivateReading.All.Count(reading.IsOn)}");
    }

    public void Dispose()
    {
        disposed = true;
        replica.RemoteChanged -= OnRemote;
        replica.ServerKnowledgeChanged -= OnKnowledge;
        replica.PrivateReading.Unfollow();
    }
}
