using System.Text.Json.Serialization;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// Waiting: its time has not come. Sending: handed to the outbox; if Messages ends now it is an interrupted send, never
// sent again. NotSent: its time came and it was not sent, for Reason; it waits for Send now, Edit or Cancel.
public enum ScheduledSendState { Waiting, Sending, NotSent }
// Account (appended): it was scheduled while a different account of its service was signed in.
// Scheduling (appended): a client's own, never stored or sent to a server: a message drawn as waiting while the server that keeps the schedule has not answered yet.
// Moved (appended): kept on this PC for a server that fired it itself until the server became one that fires for every client; it is not fired by anyone, and Send now makes it on the server.
// Unconfirmed (appended): a client asked its server to keep it and never learned whether it did; Send now asks again under the same operation id, so the server makes it once.
public enum ScheduledSendReason { None, Closed, Offline, Refused, Late, Account, Scheduling, Moved, Unconfirmed }

// One message the user asked Messages to send later: the words, the conversation and the message it replies to. Kept in
// the protected local store (PrivateState), as drafts are; never written to a log.
public sealed record ScheduledSend(string Id, string ChatId, string Text, DateTimeOffset Due, DateTimeOffset CreatedAt,
    string? ReplyToId = null, string? ReplyPreview = null, ScheduledSendState State = ScheduledSendState.Waiting,
    ScheduledSendReason Reason = ScheduledSendReason.None, DateTimeOffset? SendingAt = null,
    // Which signed-in account it was scheduled from (App.SavedMessageScopeAsync), so it never goes from another one: a
    // Messenger conversation id names no account, and a one-to-one thread with the same person has the same id under
    // each. Null when that could not be told. Appended: built positionally.
    string? Scope = null,
    // Which hand-over this is: a server that fires for its clients writes n here, in the same save that marks the row Sending, and
    // sends under the fixed id sched:<id>:<n>; a Send now of a not-sent row is attempt n + 1, a different id. 0 where nothing counts (the in-process app), and
    // then not written at all, so a row there is exactly the bytes it always was.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Attempt = 0,
    // The photos and files it carries (protocol 37), kept sealed on the server that keeps the schedule (ScheduledFileStore), read by ScheduledFiles.IdOf. Only a server's
    // schedule carries any; a row without is exactly the bytes it always was, as are the two below while nothing has gone.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ScheduledFile>? Files = null,
    // How far a message with files has gone (owner, 2026-11-29: Send now sends only what did not go): the first SentFiles of Files, in order, and whether the words went.
    // Written in the save that holds a partly sent message as not sent; a file whose send's outcome is unknown counts as gone, since it is never sent again.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SentFiles = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TextSent = false,
    // The piece of a message with files being asked of its service now: already counted in SentFiles and TextSent, saved with them before it is asked, so a server
    // that stops finds it never sent again; and named here, so that one which never reached the service (its journal says so) is taken back as still to go. Only while
    // the message is sending.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduledPieceAsked? Asking = null)
{
    /// <summary>The files still to go, each with its place in <see cref="Files"/> (which names it to the server).</summary>
    [JsonIgnore] public IEnumerable<(int Place, ScheduledFile File)> FilesLeft =>
        (Files ?? []).Select((file, place) => (place, file)).Skip(SentFiles);

    /// <summary>The words still to go: none once they went, or when there were none.</summary>
    [JsonIgnore] public string TextLeft => TextSent ? "" : Text;

    /// <summary>The files left, as a conversation draws them (read from the server by id).</summary>
    [JsonIgnore] public IReadOnlyList<MessageAttachment> Attachments => [.. FilesLeft.Select(left => ScheduledFiles.Attachment(Id, left.Place, left.File))];
}

/// <summary>
/// One piece of a message with files, as its row names it while it is asked (<see cref="ScheduledSend.Asking"/>): its number in the send (its operation id), the files
/// and whether the words go with it, and when its progress was saved, after which its service can have been asked.
/// </summary>
public sealed record ScheduledPieceAsked(int Number, int Files, bool Words, DateTimeOffset At);

/// <summary>What a scheduled row offers: Send now, Edit and Cancel.</summary>
public enum ScheduledRowAction { SendNow, Edit, Cancel }

/// <summary>
/// What a row's command asks of the schedule whose row it is, the PC's or the server's (<see cref="ScheduledSends"/>' Owner), under the profile epoch the command
/// started under. No caller sees either.
/// </summary>
internal interface IScheduledSchedule
{
    Task<bool> CancelAsync(ProfileEpoch at, string id);
    Task<ScheduledSend?> TakeForEditAsync(ProfileEpoch at, string id);
    Task<bool> SendNowAsync(ProfileEpoch at, string id);
}

/// <summary>
/// Send later, as the window and the held notices use it. A message is kept by one of two schedules: the PC's own (<see cref="ScheduledSendEngine"/>, over this PC's
/// protected store, the one <see cref="Outbox"/>, the interrupted-send record and the backends' send check), or, for a client of a server of protocol 9 or later,
/// the server's (drawn from the replica, every change a command). This module alone decides between them.
/// </summary>
/// <remarks>
/// <para><b>Custody</b> (which schedule may fire) is one settled value read from the link: unknown, the PC's or the server's. It is revoked the moment the link says
/// it may have changed, so the engine fires nothing while an answer is on its way; settles run one at a time, and one publishes only if no newer one started. Each
/// command reads it once. Without a link (the sample, the layout probe) it is always the PC's, and every member is the engine's own.</para>
/// <para><b>Commands go to the schedule whose row it is</b>, whatever custody says then. Custody decides only where a new message is kept, whether the engine may
/// fire, and how the PC's rows are drawn: as they are, or, once the server holds custody, as moved sends (not sent, moved), which nobody fires.</para>
/// <para><b>Moved sends</b> are claimed, fenced on the PC (saved as not sent, moved), made on the server, removed from the PC and sent, in that order. Each settle
/// removes a fenced one the server holds and, under the server's custody, records a PC row left sending that nothing will settle as an interrupted send.</para>
/// <para><b>One profile at a time</b> (the hash of this device's credential to its server, which changes when it joins again), held by one <see cref="ProfileEpochs"/> of its own:
/// read at start, at each settle, refresh and command, before a stand-in is kept and at each of the engine's own reads. Each operation runs under the epoch it read and asks it whether it is still
/// current. When it changed, nothing of the earlier one is drawn or commanded: the server's schedule draws the new profile's rows and stand-ins, and the PC's list is
/// drawn again once the engine has loaded the new one's. An answer for an earlier profile is not drawn. With none, nothing is drawn and nothing can be scheduled.</para>
/// <para><b><see cref="Idle"/></b> completes when nothing this module started is running or queued: no custody settle, no read of the replica or its stand-ins, no
/// moved-send cleanup, no stuck-sending recovery, no engine pass. A future timer is not running work; a check moves the clock and then awaits it.</para>
/// </remarks>
public sealed class ScheduledSends : IDisposable
{
    internal const string NotConnectedSentence = "Message Link isn't connected to its server yet. Try again in a moment.";
    // The words ScheduledProxy answers for a server below protocol 37, which this library cannot name.
    public const string FilesNeedServerSentence = "Update the server to schedule photos and files.";
    private const string Category = "scheduled", Key = "all";
    private readonly ScheduledSendEngine engine;
    private readonly PcSchedule pc;
    // A client of a server: the server's schedule and the link it is drawn through. Null in the sample and the layout probe.
    private readonly IScheduledSendServerLink? link;
    private readonly HostedScheduledSends? server;
    private readonly Action<string>? log;
    // Where the engine runs and the window draws; null in checks with no interface thread.
    private readonly IUiDispatcher? dispatcher;

    private enum Custody { Unknown, Pc, Server }
    private readonly Lock custodyGate = new();
    private Custody custody;
    // Settles asked for (one each time the link says custody may have changed) and the one whose answer custody holds: unequal, custody is revoked. Cleaned: the
    // latest settle whose moved-send cleanup is done; until it is the answered one, the engine is not told the custody is its own.
    private long asked, answered, cleaned;
    // Moved sends under way, by the PC's id, with their conversation: while one runs, its Edit, Cancel and Send now (by either id) are refused.
    private readonly Dictionary<string, string> moving = new(StringComparer.Ordinal);
    // Edits under way, by id: one per message at a time, whichever window asks (#255). A conversation in a window of its own still shows its history in the main window, so
    // Edit can be pressed on one row in both; a stand-in's discard is one journaled operation, and an Edit asked while another waited got the same success and brought the
    // words and files back twice.
    private readonly HashSet<string> taking = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim settling = new(1, 1);

    private const string SignInSentence = "Sign in to a service before scheduling a message.";
    // The profile both schedules are drawn for: the store's (the hash of this device's credential to its server). Without a link there is one, always.
    private readonly ProfileEpochs profile;
    private readonly Lock profileGate = new();
    // The epoch whose list the engine has loaded and tidied: from start, the one read then. While another is current, the PC's list is an earlier profile's (PcStale).
    // reloading: a load is on its way.
    private ProfileEpoch? pcFor;
    private bool reloading;
    // The PC's list could not be read at start. Unlike a stale list it hides nothing (none was read) and withholds no custody: it only asks for the reload.
    private bool pcUnread;

    private readonly Lock workGate = new();
    private int working;
    private TaskCompletionSource quiet = Done();
    // Completed by Stop, so an Idle already awaited ends too.
    private readonly TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool stopped;

    public event EventHandler<string>? Changed;

    /// <param name="hostLink">
    /// Given by a client of a server (<c>local</c> and <c>remote</c>): the server keeps and fires the schedule from protocol 9, and this PC's engine only for an older
    /// server. Null otherwise: every member is the engine's.
    /// </param>
    public ScheduledSends(Outbox outbox, IMessageSender sender, IMessageActions? actions = null, PrivateState? state = null,
        InterruptedSends? interrupted = null, TimeProvider? clock = null, IUiDispatcher? dispatcher = null, Action<string>? log = null,
        Func<string, Task<string?>>? scopeOf = null, IScheduledSendServerLink? hostLink = null)
    {
        // A server's schedule is drawn for this device's profile, which only the protected store can say: never one with no profile to follow.
        if (hostLink is not null && state is null) throw new ArgumentNullException(nameof(state), "A client of a server keeps its schedule under its profile.");
        link = hostLink;
        this.log = log;
        this.dispatcher = dispatcher;
        profile = new ProfileEpochs(hostLink is null ? _ => Task.FromResult<string?>("") : _ => state!.ProfileAsync(), Followed);
        // A client's engine reads the profile through the epochs too (#290): read from the store beside them, a newer profile's list could be loaded, and drawn, under
        // the epoch read just before it. Without a link the store's own profile is the one list there is.
        Func<Task<string?>>? profileOf = hostLink is null ? null : async () =>
        {
            engineReading.Value = true;
            try { return (await FollowAsync().ConfigureAwait(false)).Profile; }
            finally { engineReading.Value = false; }
        };
        engine = new ScheduledSendEngine(state is null ? null : new Store(state, profileOf ?? state.ProfileAsync), new Outlet(outbox, sender, actions, interrupted),
            new Conditions(sender, scopeOf), hostLink is null ? ScheduledSendCustody.Local : new SettledCustody(this), clock, dispatcher, log);
        pc = new PcSchedule(engine);
        // Raised as this object, as it was before the rules moved into the engine.
        engine.Changed += (_, chatId) => Raise(chatId);
        if (hostLink is not null)
        {
            server = new HostedScheduledSends(hostLink, profile, work => Track(work), clock, log);
            server.Changed += (_, chatId) => RaiseFromServer(chatId);
            hostLink.ServerChanged += ServerChanged;
        }
    }

    // ---- Custody ----

    // Revoked here, before the handler returns: until the settle it starts has answered, the engine fires nothing and nothing new is scheduled.
    private void ServerChanged(object? sender, EventArgs e) => Settle();

    private Task Settle()
    {
        long generation;
        lock (custodyGate) generation = ++asked;
        return Track(() => SettleAsync(generation));
    }

    private async Task SettleAsync(long generation)
    {
        Custody before, after;
        await FollowAsync().ConfigureAwait(false);
        await settling.WaitAsync().ConfigureAwait(false);
        try
        {
            // A newer settle was asked for while this one waited its turn: that one answers. One whose answer fails leaves custody revoked until the link next
            // says it may have changed: the engine fires nothing and nothing new is scheduled meanwhile, which is safe.
            lock (custodyGate) if (generation != asked) return;
            var fires = await link!.ServerFiresAsync().ConfigureAwait(false);
            lock (custodyGate)
            {
                // Made stale while it was asked: its answer may be one the link no longer gives.
                if (generation != asked) return;
                before = custody;
                custody = fires switch { true => Custody.Server, false => Custody.Pc, null => Custody.Unknown };
                answered = generation;
                after = custody;
            }
        }
        finally { settling.Release(); }
        if (before != after) RaiseFromServer("");
        // The server's rows read again, and this device's stand-ins if they could not be read before.
        var read = true;
        try { await server!.LoadAsync().ConfigureAwait(false); }
        catch (Exception failure) { read = false; log?.Invoke($"scheduled-send hosted refresh failed error={failure.GetType().Name}"); }
        // Then the PC's list is tidied. While it is still an earlier profile's, the reload under way tidies the new one instead.
        var at = profile.Current;
        var tidied = !PcStale && await TidyAsync(read, at).ConfigureAwait(false);
        // Done once it has run, whatever it could remove: a fenced row it left is one no pass fires, and it is tried again at the next settle. Waiting for every removal
        // to be saved instead would stop the PC's every other message for one row.
        if (tidied) lock (custodyGate) cleaned = Math.Max(cleaned, generation);
        // The engine looks at its own rows as soon as they are its to fire, through its alarm.
        if (after == Custody.Pc) engine.RequestPass();
    }

    // The PC's list tidied where its passes run, never alongside one: fenced moved sends the server holds go, and under the server's custody a row left sending that
    // nothing will settle becomes an interrupted send. Only while the list is that of the epoch at: an earlier profile's stranded send recorded now would be recorded
    // under the profile there is now. True once it has run. Every await inside stays on the engine's thread: the list is changed, and Changed raised, only there.
    private async Task<bool> TidyAsync(bool read, ProfileEpoch at)
    {
        var tidied = false;
        await engine.BetweenPassesAsync(async () =>
        {
            if (!at.IsCurrent) return;
            if (read) await TidyMovedAsync();
            tidied = true;
            if (Current == Custody.Server) await engine.CarryStrandedAsync(() => Current == Custody.Server && at.IsCurrent);
        }).ConfigureAwait(false);
        return tidied;
    }

    // Removes every fenced moved send whose moved id the server's rows hold: the server has the message, and the PC's copy must not be one the engine could be asked to
    // send. One whose removal is not saved stays, fenced.
    private async Task TidyMovedAsync()
    {
        foreach (var item in engine.All.Where(item => item is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved }).ToArray())
            if (server!.Find(HostedScheduledSends.MovedId(item)) is not null) await engine.DropMovedAsync(item.Id);
    }

    // Custody read once: Now, as a command acts on it (unknown while a settle is on its way); Drawn, as the rows are drawn (the last answer, so a reconnect that
    // settles to the same answer does not flicker them; a command pressed meanwhile reads Now and is refused).
    private (Custody Now, Custody Drawn) Read()
    {
        if (link is null) return (Custody.Pc, Custody.Pc);
        lock (custodyGate) return (answered == asked ? custody : Custody.Unknown, custody);
    }
    private Custody Current => Read().Now;

    // The engine's custody port: the PC's only when custody is the PC's, no settle is on its way, that settle's moved-send cleanup is done and the PC's list is the
    // profile's there is now (a pass of the earlier profile's list stops where it is, as for a custody change). Asked by the engine at each of its own points.
    private sealed class SettledCustody(ScheduledSends module) : IScheduledSendCustody
    {
        public ValueTask<bool> IsLocalAsync()
        {
            if (module.PcStale) return ValueTask.FromResult(false);
            lock (module.custodyGate) return ValueTask.FromResult(module.answered == module.asked && module.custody == Custody.Pc && module.cleaned == module.answered);
        }
    }

    // ---- The profile ----

    /// <summary>
    /// Reads the profile and returns the epoch there is now: from a change on, the server's schedule draws the new profile's rows and stand-ins, and the PC's list is not
    /// drawn until the engine has loaded the new profile's (<see cref="Followed"/>).
    /// </summary>
    private Task<ProfileEpoch> FollowAsync() => profile.FollowAsync();

    // Set while the engine reads the profile itself (#290): its own load failing must not start another, which would start the next (review).
    private readonly AsyncLocal<bool> engineReading = new();

    // Every read of the profile, either schedule's: the PC's list is loaded again while it is an earlier profile's or could not be read (a load that failed is tried
    // again at the next read from outside the engine; its own passes try as well), one load at a time; and a change is told.
    private void Followed(ProfileEpoch at, bool changed)
    {
        bool reload;
        lock (profileGate)
        {
            // Not once stopped (Quit): the engine loads nothing then, and the load would only read the server again.
            reload = (pcFor is { } loaded && loaded != profile.Current || pcUnread && !engineReading.Value) && !reloading && !stopped;
            if (reload) reloading = true;
        }
        // Counted before anything is told, so an Idle awaited from a listener includes the load.
        if (reload) _ = Track(() => ReloadAsync(at));
        if (changed)
        {
            log?.Invoke("scheduled-send profile changed");
            RaiseFromServer("");
        }
    }

    // The engine loads the profile there is now, between its passes as all work on its list is (a pass of the earlier list stops at its next custody check, and none
    // runs alongside the load); the server's rows and stand-ins are read for it whatever the PC's list did; then the new list is tidied as a settle tidies one, and only
    // then drawn and fired. Only one runs at a time, through its read of the server's rows: that read follows the profile too, and must not start another load (a load
    // that failed would start the next at once, without end). A load that failed is tried again at the next read of the profile from outside it.
    private async Task ReloadAsync(ProfileEpoch at)
    {
        var current = false;
        try
        {
            Exception? failed = null;
            try { await engine.BetweenPassesAsync(engine.LoadAsync).ConfigureAwait(false); }
            catch (Exception failure) { failed = failure; }
            var read = true;
            try { await server!.LoadAsync().ConfigureAwait(false); }
            catch (Exception failure) { read = false; log?.Invoke($"scheduled-send hosted refresh failed error={failure.GetType().Name}"); }
            if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
            if (stopped) return;
            long tidiedFor;
            lock (custodyGate) tidiedFor = answered;
            var tidied = await TidyAsync(read, at).ConfigureAwait(false);
            lock (profileGate) { current = at.IsCurrent; if (current) { pcFor = at; pcUnread = false; } }
            if (current)
            {
                // The settle that answered custody skipped the tidy while the list was the earlier profile's: this one stands for it. One that answered while this
                // tidied skipped its own too, and this tidy was not for it: custody is settled again, now with the list current, so that one's tidy is not left undone.
                bool overtaken;
                // Only while that answer still lacks its tidy and no newer settle is on its way, which tidies for itself.
                lock (custodyGate) { if (tidied) cleaned = Math.Max(cleaned, tidiedFor); overtaken = answered != tidiedFor && cleaned != answered && asked == answered; }
                if (overtaken) _ = Settle();
                RaiseFromServer("");
                // The load ran with custody withheld, so it only read: the engine settles and fires the new list at a pass of its own.
                if (Current == Custody.Pc) engine.RequestPass();
            }
        }
        finally { lock (profileGate) reloading = false; }
        // A newer profile came while this one loaded: that one's load runs now. Also one read after the list was marked current (a listener told it is drawn can
        // change it): that read found this load still on its way and started none (#265).
        if (!current || PcStale) await FollowAsync().ConfigureAwait(false);
    }

    // The PC's list is an earlier profile's until the engine has loaded the one there is now: not drawn, so not commanded, meanwhile.
    private bool PcStale { get { lock (profileGate) return pcFor is { } loaded && loaded != profile.Current; } }

    // ---- The settled signal ----

    // Counted before it starts, so an Idle awaited once the caller returns includes it. A failure is logged and still ends the work.
    private Task Track(Func<Task> work)
    {
        lock (workGate) { if (working++ == 0) quiet = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        return RunTrackedAsync(work);
    }

    private async Task RunTrackedAsync(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception failure) { log?.Invoke($"scheduled-send work failed error={failure.GetType().Name}"); }
        finally
        {
            TaskCompletionSource? ended = null;
            lock (workGate) { if (--working == 0) ended = quiet; }
            ended?.TrySetResult();
        }
    }

    /// <summary>
    /// Completes when no custody settle, no read of the replica or its stand-ins, no moved-send cleanup, no stuck-sending recovery and no engine pass is running
    /// or queued. Commands are not part of it. <see cref="Stop"/>
    /// completes it.
    /// </summary>
    public Task Idle => IdleAsync();

    private async Task IdleAsync()
    {
        while (!stopped)
        {
            Task tracked;
            lock (workGate) tracked = quiet.Task;
            await Task.WhenAny(tracked, stopping.Task).ConfigureAwait(false);
            if (stopped) return;
            var pass = engine.Idle;
            await Task.WhenAny(pass, stopping.Task).ConfigureAwait(false);
            // A pass that failed is over; the alarm tries again at its next wake.
            _ = pass.Exception;
            // A pass can start more (a settle's), and work can start a pass: quiet only when both are.
            lock (workGate) if (working == 0 && engine.Idle.IsCompleted) return;
        }
    }

    private static TaskCompletionSource Done() { var done = new TaskCompletionSource(); done.SetResult(); return done; }

    // ---- The rows ----

    public IReadOnlyList<ScheduledSend> ForChat(string chatId) => server is null ? engine.ForChat(chatId) : [.. Rows(Read().Drawn).Where(item => item.ChatId == chatId).OrderBy(item => item.Due)];
    public IReadOnlyList<ScheduledSend> All => server is null ? engine.All : [.. Rows(Read().Drawn).OrderBy(item => item.Due)];
    public ScheduledSend? Find(string id) => server is null ? engine.Find(id) : Rows(Read().Drawn).FirstOrDefault(item => item.Id == id);

    /// <summary>The photos and files a stand-in (a create whose outcome is unknown) was scheduled with, as this run staged them: its Edit brings them back from here, as a
    /// server that never made the message has none to read. Null for any other row.</summary>
    public IReadOnlyList<ScheduledAttachment>? HeldFilesOf(string id) => server?.HeldFiles(id);
    // A moved send under way counts: its Send now is on its way.
    public bool IsSendingIn(Func<string, bool> chat) => server?.IsSendingIn(chat) == true || engine.IsSendingIn(chat) || MovingIn(chat);
    private bool MovingIn(Func<string, bool> chat) { lock (moving) return moving.Values.Any(chat); }

    // The server's rows (the replica's, placeholders, stand-ins) under every custody: the replica holds server rows only where a server of protocol 9 or later wrote
    // them, and one that may still send never disappears. The PC's as they are while custody is unknown or the PC's; once it is the server's, as moved sends (not
    // sent, moved: fired by nobody), leaving out one found sending, which is the engine's to settle. Never a PC row whose moved id the server's rows hold: that is one
    // message, drawn once.
    private List<ScheduledSend> Rows(Custody drawn)
    {
        var rows = new List<ScheduledSend>(server!.All);
        var held = rows.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var moved = drawn == Custody.Server;
        // Another profile's list is never drawn: the earlier one's until the engine has loaded the one there is now.
        if (PcStale) return rows;
        foreach (var item in engine.All)
        {
            if (held.Contains(HostedScheduledSends.MovedId(item))) continue;
            if (!moved) rows.Add(item);
            else if (item.State != ScheduledSendState.Sending) rows.Add(item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Moved });
        }
        return rows;
    }

    private void Raise(string chatId)
    {
        try { Changed?.Invoke(this, chatId); }
        catch (Exception) { /* a listener that fails must not stop the schedule */ }
    }

    // The server's changes arrive on any thread (the replica's events, a deadline's timer, a command's continuation); the window draws on its own, so they are
    // raised there, and Idle waits for the delivery. The engine's are raised where it runs, as they always were.
    private void RaiseFromServer(string chatId)
    {
        if (dispatcher is null) { Raise(chatId); return; }
        Track(() => dispatcher.InvokeAsync(() => { Raise(chatId); return Task.CompletedTask; }));
    }

    // ---- Start and stop ----

    /// <summary>
    /// Loads this PC's list, settles custody, then reads the server's rows and this device's stand-ins (under every custody: a server's row may still send), and from
    /// then on follows the link.
    /// </summary>
    public Task StartAsync() => server is null ? engine.StartAsync() : StartWithServerAsync();

    private async Task StartWithServerAsync()
    {
        // On the caller's thread, as the engine's own work is. With custody not known yet the load only reads; the pass custody's answer requests settles the rest.
        // The profile is read first: it is the one both schedules load.
        var first = await FollowAsync();
        lock (profileGate) pcFor = first;
        Exception? failed = null;
        try { await engine.StartAsync(); }
        // Not read: under the server's custody nothing else would load it (the engine loads only at a pass with custody), and its moved and stranded sends would stay
        // hidden for the run. It is loaded again at each read of the profile until it is read; under the PC's custody the engine's own passes try as well.
        catch (Exception failure) { failed = failure; lock (profileGate) pcUnread = true; }
        // Settled and read whatever the PC's list did: a server's row may still send.
        await Settle().ConfigureAwait(false);
        await Track(server!.LoadAsync).ConfigureAwait(false);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
    }

    /// <summary>No scheduled message starts sending after this: quitting leaves waiting ones for the next run.</summary>
    public void Stop() { stopped = true; engine.Stop(); stopping.TrySetResult(); }

    // ---- Commands ----

    /// <summary>
    /// Keeps this text for <paramref name="due"/> in the schedule custody names now: the server's, or this PC's. With custody not known (no server heard yet, or an answer
    /// on its way) nothing is kept. Throws, with words safe to show, when it was not kept.
    /// </summary>
    public async Task<ScheduledSend> ScheduleAsync(string chatId, string text, DateTimeOffset due, string? replyToId = null, string? replyPreview = null,
        IReadOnlyList<ScheduledAttachment>? files = null)
    {
        // With no profile there is nowhere to keep it, whichever schedule holds custody.
        var at = await FollowAsync();
        if (at.Profile is null) throw new InvalidOperationException(SignInSentence);
        var custody = Current;
        // Photos and files are kept only by a server (protocol 37, #188): this PC's own schedule has nowhere to keep their bytes.
        if (files is { Count: > 0 } && custody == Custody.Pc) throw new InvalidOperationException(FilesNeedServerSentence);
        return await (custody switch
        {
            // Kept only in the list of the profile it was asked under: B's list loaded while the account was looked up refuses A's message. Without a link there is one
            // profile, always.
            Custody.Pc => engine.ScheduleAsync(chatId, text, due, replyToId, replyPreview, null, link is null ? null : at),
            Custody.Server => server!.ScheduleAsync(at, chatId, text, due, replyToId, replyPreview, files),
            // The server that may hold the schedule is the one thing this must not guess at.
            _ => Task.FromException<ScheduledSend>(new InvalidOperationException(NotConnectedSentence)),
        });
    }

    /// <summary>
    /// What a row says when its Send now, Cancel or Edit did nothing (false, or nothing taken back): the message is already sending, changed on another device
    /// meanwhile, or gone (owner, 2026-11-29).
    /// </summary>
    public static string NotDoneSentence(ScheduledRowAction action) => action switch
    {
        ScheduledRowAction.SendNow => "Couldn't send the scheduled message now. It may already be sending, or it changed on another device.",
        ScheduledRowAction.Edit => "Couldn't edit the scheduled message. It may already be sending, or it changed on another device.",
        _ => "Couldn't cancel the scheduled message. It may already be sending, or it changed on another device.",
    };

    /// <summary>
    /// What a row says when its Send now, Cancel or Edit threw: the module's own sentence where the failure carries one (a refusal in words, an
    /// <see cref="InvalidOperationException"/> itself: not connected, refused; <see cref="ScheduledOfflineException"/>; a lost answer,
    /// <see cref="ScheduledAnswerLostException"/>; or the engine's own store failure, <see cref="ScheduledStoreException"/>), otherwise a fixed one, since
    /// anything else (a store's own exception, a disposed object) has words not written for a person.
    /// </summary>
    public static string FailedSentence(ScheduledRowAction action, Exception failure) =>
        (failure.GetType() == typeof(InvalidOperationException) || failure is ScheduledOfflineException or ScheduledAnswerLostException or ScheduledStoreException) &&
        failure.Message is { Length: > 0 } words ? words : action switch
    {
        ScheduledRowAction.SendNow => "Couldn't send the scheduled message now. Try again.",
        ScheduledRowAction.Edit => "Couldn't edit the scheduled message. Try again.",
        _ => "Couldn't cancel the scheduled message. Try again.",
    };

    /// <summary>Removes a message that has not started sending, in the schedule that holds it. False once it has, or when it is not here.</summary>
    public async Task<bool> CancelAsync(string id)
    {
        var at = await FollowAsync();
        return !Moving(id) && await (Owner(id, Read().Drawn)?.CancelAsync(at, id) ?? Task.FromResult(false));
    }

    /// <summary>
    /// Takes a message that has not started sending back for the composer, from the schedule that holds it. Null when it cannot be taken, or another Edit of it is under
    /// way. <paramref name="ready"/> runs first, inside this Edit (the window reads the row's files, which the server keeps nothing of once it is taken); false takes nothing.
    /// </summary>
    public async Task<ScheduledSend?> TakeForEditAsync(string id, Func<Task<bool>>? ready = null)
    {
        lock (taking) if (!taking.Add(id)) return null;
        try
        {
            if (ready is not null && !await ready()) return null;
            var at = await FollowAsync();
            return Moving(id) ? null : await (Owner(id, Read().Drawn)?.TakeForEditAsync(at, id) ?? Task.FromResult<ScheduledSend?>(null));
        }
        finally { lock (taking) taking.Remove(id); }
    }

    /// <summary>
    /// Sends a waiting or not-sent message now, through the schedule that holds it. A PC row while the server holds custody is a moved send: made on the server, then
    /// sent from there.
    /// </summary>
    public async Task<bool> SendNowAsync(string id)
    {
        var at = await FollowAsync();
        return await SendNowCoreAsync(id, at);
    }

    private Task<bool> SendNowCoreAsync(string id, ProfileEpoch at)
    {
        if (Moving(id)) return Task.FromResult(false);
        var (now, drawn) = Read();
        var owner = Owner(id, drawn);
        if (owner == pc && server is not null && now == Custody.Server && engine.Find(id) is { State: not ScheduledSendState.Sending } local)
            return MoveAsync(local, at);
        return owner?.SendNowAsync(at, id) ?? Task.FromResult(false);
    }

    // A moved send, in this order: claimed here, so nothing else acts on it meanwhile; fenced, saved as not sent (moved) so the engine never fires it whatever custody
    // does next (not saved, nothing is made on the server and it is as it was); made on the server under moved:<id>, which its journal answers once however often it
    // is asked; the PC's copy removed (failing that, it goes at the next settle, and the move carries on); then sent now. at: the epoch the press was made under, read
    // before the fence: once it has ended, nothing more of the move is asked of the server.
    private async Task<bool> MoveAsync(ScheduledSend local, ProfileEpoch at)
    {
        lock (moving) if (!moving.TryAdd(local.Id, local.ChatId)) return false;
        try
        {
            // Between the engine's passes: a pass that reloaded the list while the fence was being saved would put the message back as waiting, for it to fire.
            ScheduledSend? fenced = null;
            await engine.BetweenPassesAsync(async () => fenced = await engine.FenceAsync(local.Id)).ConfigureAwait(false);
            if (fenced is null) return false;
            return await server!.SendMovedAsync(fenced, at, () => engine.BetweenPassesAsync(async () =>
            {
                if (!await engine.DropMovedAsync(local.Id)) log?.Invoke($"scheduled-send moved copy kept id={Tag(local.Id)} chat={Tag(local.ChatId)}");
            })).ConfigureAwait(false);
        }
        finally { lock (moving) moving.Remove(local.Id); }
    }

    // Whether this id, the PC's or the moved id the server gives it, names a moved send under way.
    private bool Moving(string id)
    {
        lock (moving)
        {
            if (moving.Count == 0) return false;
            return moving.ContainsKey(id) || HostedScheduledSends.LocalIdOfMoved(id) is { } local && moving.ContainsKey(local);
        }
    }

    /// <summary>Removes every scheduled message this predicate names that is not already sending, from both schedules (a Google reset).</summary>
    public Task<int> ForgetAsync(Func<string, bool> chat) => server is null ? engine.ForgetAsync(chat) : ForgetBothAsync(chat);
    // Back on the caller's thread for the PC's half: the engine's list is changed only where its passes run.
    private async Task<int> ForgetBothAsync(Func<string, bool> chat)
    {
        // With no profile neither schedule holds anything of this device's (the engine reads an empty list for none).
        var at = await FollowAsync();
        if (at.Profile is null) return 0;
        var gone = await server!.ForgetAsync(at, chat);
        // A reset is of the profile it started under: one changed meanwhile has the new profile's list on the PC, which is not this reset's to empty.
        if (!await at.StillAsync() || PcStale) return gone;
        return gone + await engine.ForgetAsync(chat, at);
    }

    // Whose row this is, by the row drawn: the server's rows, placeholders and stand-ins are the server's; the PC's drawn rows the PC's. Null when none is drawn.
    private IScheduledSchedule? Owner(string id, Custody drawn)
    {
        if (server is null) return pc;
        if (server.Find(id) is not null) return server;
        return Rows(drawn).Any(item => item.Id == id) ? pc : null;
    }

    // A one-way tag of the message and of its conversation, so a live run can be followed without naming anything.
    public static string Tag(string value) => ScheduledSendEngine.Tag(value);

    public void Dispose()
    {
        stopped = true;
        stopping.TrySetResult();
        if (link is not null) link.ServerChanged -= ServerChanged;
        server?.Dispose();
        engine.Dispose();
    }

    // The PC's schedule's row commands: the engine's. A row of an earlier profile's list is never drawn (Rows), so Owner never names this schedule for one, and the
    // engine's own load generation keeps a change made from one list out of the next: the epoch has nothing more to say here.
    private sealed class PcSchedule(ScheduledSendEngine engine) : IScheduledSchedule
    {
        public Task<bool> CancelAsync(ProfileEpoch at, string id) => engine.CancelAsync(id);
        public Task<ScheduledSend?> TakeForEditAsync(ProfileEpoch at, string id) => engine.TakeForEditAsync(id);
        public Task<bool> SendNowAsync(ProfileEpoch at, string id) => engine.SendNowAsync(id);
    }

    // This PC's protected store: one list per profile under scheduled:all, removed when empty. A change is laid over the list as this store last read or wrote it
    // (the engine reads before it changes anything, and is its only writer), and the whole list is written.
    private sealed class Store(PrivateState state, Func<Task<string?>> profileOf) : IScheduledSendStore
    {
        private (string Profile, ScheduledSend[] Items)? kept;
        public Task<string?> ProfileAsync() => profileOf();
        public async Task<ScheduledSend[]?> ReadAsync(string profile)
        {
            var items = await state.ReadAsync<ScheduledSend[]>(profile, Category, Key);
            kept = (profile, items ?? []);
            return items;
        }
        public async Task ApplyAsync(string profile, IReadOnlyList<ScheduledRowChange> changes)
        {
            var was = kept is { } copy && copy.Profile == profile ? copy.Items : await state.ReadAsync<ScheduledSend[]>(profile, Category, Key) ?? [];
            ScheduledSend[] items = [.. ScheduledRowChange.Apply(was, changes)];
            await (items.Length == 0 ? state.RemoveAsync(profile, Category, Key) : state.WriteAsync(profile, Category, Key, items));
            kept = (profile, items);
        }
    }

    // The outbox every composer uses, under the scheduled message's own id, so its row stays the same row as it starts
    // sending and a send begun before a crash is known by that id.
    private sealed class Outlet(Outbox outbox, IMessageSender sender, IMessageActions? actions, InterruptedSends? interrupted) : IScheduledSendOutlet
    {
        public Task SendAsync(ScheduledSend item)
        {
            var chatId = item.ChatId; var text = item.Text;
            // No Undo send wait: the time was chosen, and the message has waited already.
            return item.ReplyToId is { } replyTo && actions is not null
                ? outbox.SendOperationAsync(chatId, text, ct => actions.ReplyAsync(chatId, replyTo, text, ct), true, replyTo, localId: item.Id, retryable: false)
                : outbox.SendOperationAsync(chatId, text, ct => sender.SendTextAsync(chatId, text, ct), true, localId: item.Id, retryable: false);
        }
        public OutgoingState? StateOf(string id) => outbox.Find(id)?.State;
        // Added and removed on the outbox itself, so the engine is called in the order it subscribed, as before.
        public event EventHandler<string>? Changed { add => outbox.ItemChanged += value; remove => outbox.ItemChanged -= value; }
        public Task CarryInterruptedAsync(InterruptedSend send) => interrupted is null ? Task.CompletedTask : interrupted.CarryAsync(send);
    }

    // What the composer asks before sending. scopeOf is null where no conversation needs its account checked.
    private sealed class Conditions(IMessageSender sender, Func<string, Task<string?>>? scopeOf) : IScheduledSendConditions
    {
        public bool TracksAccounts => scopeOf is not null;
        public Task<string?> AccountOfAsync(string chatId) => scopeOf!(chatId);
        public bool IsConnected(string chatId) => sender is not IProviderConnectionState connections || connections.IsConnected(chatId);
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken) =>
            sender.GetSendPermissionAsync(chatId, cancellationToken);
    }
}
