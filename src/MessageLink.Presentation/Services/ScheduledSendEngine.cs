using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>The schedule's store could not keep a change, so it was not made; its words are the engine's own, written for a person.</summary>
public sealed class ScheduledStoreException(string message) : IOException(message);

/// <summary>
/// Send later's policy: when a scheduled message goes, waits or is held, and that it goes at most once. Everything it
/// acts on is a port (ScheduledSendPorts.cs), so the in-process app (ScheduledSends) and a host firing for its clients
/// run the same rules.
/// </summary>
/// <remarks>
/// <para>It sends only while it is running. A message whose time passed more than <see cref="SendWindow"/> ago —
/// Messages was closed, the PC asleep, the service unreachable the whole time — is not sent by itself: it stays in its
/// conversation as not sent, with Send now, Edit and Cancel. Within the window it goes as soon as its service can take it.</para>
/// <para>It is marked as sending, and that is saved, before the outlet is called. A run that ends after that point cannot
/// know whether the service has it, so the next load records it as an interrupted send and never sends it again.
/// Quitting while a message is only waiting sends nothing; it waits for the next run.</para>
/// <para>Signing out of a service keeps its scheduled messages, unsent: while the service is away its messages cannot go,
/// and once their window has passed they are held as not sent like any other, until the user decides.</para>
/// <para>While the custody port says the schedule is not this engine's, a pass sends, holds and saves nothing (and
/// stops at once if custody goes during it), a load only reads, and Send now is refused. The answer to a send already
/// handed over is still recorded.</para>
/// <para>The log gets one line per step with a one-way tag of the message and its conversation: never the text, a name
/// or a number.</para>
/// </remarks>
public sealed class ScheduledSendEngine : IDisposable
{
    public static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(10);
    // While a due message waits for its service to connect, it is looked at again this often.
    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);
    // A cancel or edit the store did not keep says "couldn't cancel, try again", so the message is not sent in the seconds
    // after that: it waits this long past its time (or past the failure, if that is later) for the user to try again.
    public static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(60);
    public const int Limit = 200;
    private readonly IScheduledSendStore? store;
    private readonly IScheduledSendOutlet outlet;
    private readonly IScheduledSendConditions conditions;
    private readonly IScheduledSendCustody custody;
    private readonly TimeProvider clock;
    private readonly Action<string>? log;
    private readonly LocalAlarm alarm;
    // writing: one store call at a time, and a load's read and settling with none between.
    private readonly SemaphoreSlim writing = new(1), loading = new(1);
    // The messages as the store holds them for the profile, in its order.
    private List<ScheduledSend> stored = [];
    // The change of a message the store has not answered yet, one per message. It is drawn over the stored rows, so a message shows as it is becoming and a pass
    // leaves it alone; the message's next change waits for it (SettledAsync), so no change is ever made from one that may still fail, and one that fails leaves its
    // message as the store holds it, with nothing to put back.
    private readonly Dictionary<string, Pending> inFlight = new(StringComparer.Ordinal);
    private sealed record Pending(ScheduledSend? After, string ChatId, long Generation, TaskCompletionSource Done);
    // What the outlet answered for a message, where the store did not keep it: true however the store failed, so drawn over the stored rows and written again, alone,
    // at the next pass (RepayAsync). A run that ends first leaves the message stored as sending, which the next load carries as interrupted, never sent.
    private readonly Dictionary<string, ScheduledSend?> owed = new(StringComparer.Ordinal);
    // Counts loads: a change made from one load's rows is not kept after another (another profile's, or this one's read again).
    private long generation;
    // Every message this run saved as sending, kept for the run: a load finds one of them sending only while the outlet may still ask for it, so only a message an
    // earlier run left is ever judged never asked (Unasked).
    private readonly HashSet<string> handed = new(StringComparer.Ordinal);
    // Due messages that have already waited for their service at least once this run, so one that runs out of its window
    // that way is said to have been unreachable rather than missed.
    private readonly HashSet<string> waited = new(StringComparer.Ordinal);
    // Messages whose cancel or edit failed, and when each may go after all. Cleared by the next thing done with it.
    private readonly Dictionary<string, DateTimeOffset> heldAfterFailure = new(StringComparer.Ordinal);
    private string? profile;
    // judged: what was loaded has been looked at with custody (interrupted and overdue messages settled). A load without
    // custody only reads, so it is judged at the first pass that has custody again.
    private bool loaded, judged, stopped;
    public event EventHandler<string>? Changed;
    /// <summary>A message has just stopped waiting to go, held as not sent, so the person may want to know: once for each, as a hold happens once.</summary>
    public event Action<ScheduledSend>? Held;

    /// <summary>
    /// Counts hand-overs (<see cref="ScheduledSend.Attempt"/>): each one is written, with the row marked sending, as one more than the last, so a server can send
    /// under the fixed id <c>sched:&lt;id&gt;:&lt;n&gt;</c>. The in-process app leaves it off and its rows are as they always were.
    /// </summary>
    public bool NumbersAttempts { get; init; }

    /// <summary>
    /// A send the outlet reports certainly refused is kept as a not-sent message (reason refused) with its words, for the user to decide, instead of ending the
    /// schedule. A server needs it: the in-process outbox hands such a send's words back to the composer, and nobody is at a server's composer to take them.
    /// </summary>
    public bool KeepsRejected { get; init; }

    /// <param name="store">Null keeps nothing: every message lives only in this run (the layout probe).</param>
    /// <param name="dispatcher">Where passes run, when the outlet belongs to one thread (the in-process Outbox).</param>
    public ScheduledSendEngine(IScheduledSendStore? store, IScheduledSendOutlet outlet, IScheduledSendConditions conditions,
        IScheduledSendCustody custody, TimeProvider? clock = null, IUiDispatcher? dispatcher = null, Action<string>? log = null)
    {
        this.store = store; this.outlet = outlet; this.conditions = conditions; this.custody = custody;
        this.clock = clock ?? TimeProvider.System; this.log = log;
        alarm = new LocalAlarm(this.clock, PassAsync, dispatcher);
        outlet.Changed += OutletChanged;
    }

    public IReadOnlyList<ScheduledSend> ForChat(string chatId) => [.. Items().Where(item => item.ChatId == chatId).OrderBy(item => item.Due)];
    public IReadOnlyList<ScheduledSend> All => [.. Items().OrderBy(item => item.Due)];
    public ScheduledSend? Find(string id) =>
        inFlight.TryGetValue(id, out var change) && change.Generation == generation ? change.After
        : owed.TryGetValue(id, out var answered) ? answered
        : stored.FirstOrDefault(item => item.Id == id);

    // The list as it is drawn: the stored rows, with what the outlet answered and each change in flight over them.
    private List<ScheduledSend> Items()
    {
        var items = new List<ScheduledSend>(stored);
        foreach (var (id, after) in owed) ScheduledRowChange.Lay(items, id, after);
        foreach (var (id, change) in inFlight) if (change.Generation == generation) ScheduledRowChange.Lay(items, id, change.After);
        return items;
    }
    // Work the outlet's events started (a send's answer being saved), and when it is all done.
    private readonly Lock outletGate = new();
    private int outletWork;
    private TaskCompletionSource outletQuiet = Quiet();
    private static TaskCompletionSource Quiet() { var quiet = new TaskCompletionSource(); quiet.SetResult(); return quiet; }

    /// <summary>The latest pass, and the outlet's answers being saved; the offline checks await it after moving the clock.</summary>
    public Task Idle
    {
        get
        {
            var pass = alarm.Idle;
            Task outlet;
            lock (outletGate) outlet = outletQuiet.Task;
            return outlet.IsCompleted ? pass : pass.IsCompleted ? outlet : Task.WhenAll(pass, outlet);
        }
    }

    /// <summary>
    /// Reads this profile's scheduled messages, once per run (again if the profile changes). A message found sending was
    /// left that way by a run that ended mid-send: it becomes an interrupted send. One whose time passed more than the
    /// window ago was due while Messages was closed: it is held as not sent. Then the schedule starts.
    /// </summary>
    public async Task LoadAsync()
    {
        // One at a time: a message scheduled while the launch's load was still reading must not be replaced by it.
        await loading.WaitAsync();
        try { await LoadCoreAsync(); }
        finally { loading.Release(); }
    }

    private async Task LoadCoreAsync()
    {
        var current = store is null ? "" : await store.ProfileAsync();
        if (loaded && judged && current == profile) return;
        List<ScheduledSend> heldAtStart;
        // Read and settled under the writer: no change is kept between the read and the load's own, and one made from the rows before is not kept after (generation).
        await writing.WaitAsync();
        try
        {
            var saved = store is null || current is null ? null : await store.ReadAsync(current);
            profile = current; loaded = true; generation++; waited.Clear(); heldAfterFailure.Clear(); owed.Clear();
            stored = [.. saved ?? []];
            // Not this engine's schedule: read to be shown, nothing more. A message found sending is not called
            // interrupted, an overdue one is not held and nothing is saved: whoever holds the schedule settles those, and this
            // copy is the one a rollback returns to. The in-process app's custody is always local, so this never stops it.
            judged = await custody.IsLocalAsync();
            heldAtStart = judged ? await SettleLoadedAsync() : [];
        }
        finally { writing.Release(); }
        if (!judged)
        {
            Changed?.Invoke(this, "");
            alarm.WakeAt(null);
            return;
        }
        foreach (var item in heldAtStart) Held?.Invoke(item);
        Changed?.Invoke(this, "");
        alarm.WakeAt(clock.GetUtcNow());
    }

    // Under the writer, with custody: each message found sending is carried as interrupted and leaves the list, each long overdue is held, in one commit. Returns those held.
    // Anything that fails fails the load (loaded is false again): the store still holds the messages as they were, so the next load reads them and settles them again, and no
    // change is kept meanwhile (ApplyAsync keeps nothing before a load has finished).
    private async Task<List<ScheduledSend>> SettleLoadedAsync()
    {
        var now = clock.GetUtcNow();
        var held = new List<ScheduledSend>();
        var changes = new List<ScheduledRowChange>();
        foreach (var item in stored.ToArray())
        {
            // Left by an earlier run, which the outlet can show never asked the service for some of it (a stop between the save as sending, or a piece's progress, and
            // the ask): that much is still to go, never dropped as "may not have gone". One this run handed over is the outlet's to answer, however long it takes.
            if (item.State == ScheduledSendState.Sending && !handed.Contains(item.Id) && outlet.StateOf(item.Id) is null && outlet.Unasked(item) is { } unasked)
            {
                var back = unasked.Message with { Asking = null, SendingAt = null };
                if (unasked.NothingAsked && !unasked.Refused && now - item.Due <= SendWindow)
                {
                    changes.Add(ScheduledRowChange.Put(back with { State = ScheduledSendState.Waiting }));
                    Log("not_handed_over", item, "reason=stopped");
                    continue;
                }
                // Refused by its service, too late to go by itself now, or part of it went before the stop (every piece before the one taken back was answered): held as
                // not sent, as the outlet's refusal or a message found overdue or partly sent is, with nothing recorded as may not have gone.
                var stays = back with { State = ScheduledSendState.NotSent, Reason = unasked.Refused ? ScheduledSendReason.Refused : ScheduledSendReason.Closed };
                changes.Add(ScheduledRowChange.Put(stays));
                Log("overdue_held", stays, $"reason={(unasked.Refused ? "refused" : "closed")}{(unasked.NothingAsked ? "" : " partly=1")}");
                // A refusal is told as the outlet's own is, with no hold notice.
                if (!unasked.Refused) held.Add(stays);
                continue;
            }
            if (item.State == ScheduledSendState.Sending)
            {
                try { await outlet.CarryInterruptedAsync(item, Carried(item)); }
                catch (Exception) { loaded = false; throw; }
                Log("interrupted", item);
                // A message sent in pieces keeps what was never asked (its progress was saved before each piece, the piece counted as gone): held as not sent for Send now
                // to send only that, or Cancel.
                if (item.Files is not null && (item.FilesLeft.Any() || !string.IsNullOrWhiteSpace(item.TextLeft)))
                {
                    var rest = item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Closed, SendingAt = null, Asking = null };
                    changes.Add(ScheduledRowChange.Put(rest));
                    Log("overdue_held", rest, "reason=closed partly=1");
                    held.Add(rest);
                }
                else changes.Add(ScheduledRowChange.Remove(item.Id));
            }
            else if (item.State == ScheduledSendState.Waiting && now - item.Due > SendWindow)
            {
                changes.Add(ScheduledRowChange.Put(item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Closed }));
                Log("overdue_held", item, "reason=closed");
                held.Add(item);
            }
        }
        if (changes.Count == 0) return held;
        bool kept;
        try { kept = await KeepAsync(profile, generation, changes); }
        catch (Exception) { loaded = false; throw; }
        if (kept) return held;
        loaded = false;
        return [];
    }

    /// <summary>
    /// Keeps this text for <paramref name="due"/>. Throws when it cannot be kept; nothing is sent here. <paramref name="id"/> names the message when the
    /// caller has to know it before it is kept (a server makes it from the client's operation id, so a lost answer can be looked for); a message with that
    /// id already here is returned as it is, kept once.
    /// </summary>
    public Task<ScheduledSend> ScheduleAsync(string chatId, string text, DateTimeOffset due, string? replyToId = null, string? replyPreview = null, string? id = null,
        IReadOnlyList<ScheduledFile>? files = null) =>
        ScheduleAsync(chatId, text, due, replyToId, replyPreview, id, null, files);

    // under: the profile epoch a client's command started under (ScheduledSends); the server's own schedule passes none.
    internal async Task<ScheduledSend> ScheduleAsync(string chatId, string text, DateTimeOffset due, string? replyToId, string? replyPreview, string? id, ProfileEpoch? under, IReadOnlyList<ScheduledFile>? files = null)
    {
        await LoadAsync();
        if (id is not null)
        {
            // As the store will hold it: a change of it on its way (an outlet's answer being kept) is waited for.
            while (inFlight.TryGetValue(id, out var change)) await change.Done.Task;
            // Gone for this list, though the store still holds its row (an outlet's answer whose removal it did not keep, owed): never made again over that row, where it
            // would wait to go a second time. Refused as an id that has gone, as the store refuses it once the removal is kept.
            if (owed.TryGetValue(id, out var answered) && answered is null)
                throw new ScheduledIdRetiredException("That message has already gone from the server.", [id]);
            if (Find(id) is { } already) return already;
        }
        if (files is { Count: 0 }) files = null;
        if (string.IsNullOrWhiteSpace(text) && files is null || string.IsNullOrEmpty(chatId)) throw new ArgumentException("There is nothing to schedule.");
        if (files is { Count: > ScheduledFiles.MaxPerMessage }) throw new ArgumentException($"Attach up to {ScheduledFiles.MaxPerMessage} photos at a time.");
        // Asked before the checks below, which must hold when the message is added: the profile, the time and the count can all move while the service answers.
        await RefuseTooLongAsync(chatId, text);
        if (store is not null && profile is null) throw new InvalidOperationException("Sign in to a service before scheduling a message.");
        var now = clock.GetUtcNow();
        // Said in the composer as it is, so no parameter name is attached to it.
        if (due <= now) throw new ArgumentException("Choose a time that hasn't passed yet.");
        if (Items().Count >= Limit) throw new InvalidOperationException("Too many messages are scheduled. Send or cancel some first.");
        var scope = conditions.TracksAccounts ? await conditions.AccountOfAsync(chatId) : null;
        if (scope is null && conditions.TracksAccounts && conditions.ExpectsAccount(chatId))
            throw new InvalidOperationException("Message Link can't tell which account this conversation belongs to yet. Try again in a moment.");
        // A client's device joined its server again while this was being asked: the list here is another profile's now, or the epoch it was asked under has ended.
        // Refused before it is added, so the new profile's list never keeps the earlier one's message, and the box keeps the words.
        if (under is not null && !under.Holds(profile)) throw new InvalidOperationException(ScheduledSends.NotConnectedSentence);
        var item = new ScheduledSend(id ?? "local:scheduled:" + Guid.NewGuid().ToString("N"), chatId, text, due, now, replyToId,
            replyToId is null ? null : replyPreview, Scope: scope, Files: files);
        // Scheduled only once it is kept: the composer says it was not, so it must not stay queued for the alarm to send,
        // and a second try must not make two.
        bool saved;
        try { saved = await ApplyAsync([ScheduledRowChange.Make(item)]); }
        // The store looked at the id and made nothing (a server never makes a message twice).
        catch (ScheduledIdRetiredException) { throw; }
        catch (Exception) { saved = false; }
        if (!saved) throw new ScheduledStoreException("Couldn't schedule this message: Message Link couldn't save it on this PC.");
        Log("scheduled", item, $"in_min={(long)Math.Ceiling((due - now).TotalMinutes)}{(replyToId is null ? "" : " reply=1")}{(files is null ? "" : " files=" + files.Count)}");
        Changed?.Invoke(this, chatId);
        alarm.WakeAt(Next(now));
        return item;
    }

    /// <summary>
    /// Removes a message that has not started sending. False once it has, or when it is not here. Throws when the removal
    /// could not be kept: the message is then back, scheduled and cancellable, exactly as it was.
    /// </summary>
    public async Task<bool> CancelAsync(string id) => await RemoveAsync(id, "cancelled") is not null;

    /// <summary>
    /// Takes a message that has not started sending back for the composer to edit: it is no longer scheduled. Throws,
    /// leaving it scheduled, when that could not be kept.
    /// </summary>
    public Task<ScheduledSend?> TakeForEditAsync(string id) => RemoveAsync(id, "cancelled", "by=edit");

    // Gone once the store says so. Its removal is drawn while it is in flight, so the alarm cannot send it while the save is
    // pending; if the save fails it is back as the store holds it, still scheduled, as a restart would find it.
    private async Task<ScheduledSend?> RemoveAsync(string id, string step, string detail = "by=user")
    {
        if (await SettledAsync(id, NotSending) is not { } item) return null;
        heldAfterFailure.Remove(id);
        bool saved;
        try { saved = await ApplyAsync([ScheduledRowChange.Remove(id)]); }
        catch (Exception) { saved = false; }
        if (!saved)
        {
            // The person is told it is still scheduled, so it does not go in the seconds after that; the alarm looks at
            // it again once the grace has passed. Not here (another profile was loaded meanwhile), there is nothing to hold.
            if (Find(id) is not null)
            {
                var now = clock.GetUtcNow();
                var until = (item.Due > now ? item.Due : now) + CancelGrace;
                heldAfterFailure[id] = until;
                alarm.WakeAt(until);
            }
            Log("cancel_failed", item, detail);
            throw new ScheduledStoreException("Couldn't cancel this scheduled message: Message Link couldn't save the change on this PC.");
        }
        Log(step, item, detail);
        Changed?.Invoke(this, item.ChatId);
        return item;
    }

    /// <summary>
    /// Asks for a waiting or not-sent message to go now. It goes through the same check as one whose time came: if its
    /// service is still connecting it goes when it can, within the window from now, and is held again after that.
    /// </summary>
    public async Task<bool> SendNowAsync(string id)
    {
        if (await SettledAsync(id, NotSending) is not { } item) return false;
        // Not this engine's schedule: refused, with nothing changed. Accepted, it would wait here and go by itself
        // once custody came back, long after the person asked and without asking them again. Asked once no change of it is on its way, as nothing waits
        // between the answer and the change.
        if (!await custody.IsLocalAsync())
        {
            Log("send_now_refused", item, "reason=custody");
            return false;
        }
        // Not kept, it is as it was (a failed cancel's grace too), and nothing goes by itself: the store's failure is thrown as it came; another profile loaded
        // meanwhile is false.
        if (!await ApplyAsync([ScheduledRowChange.Put(item with { Due = clock.GetUtcNow(), State = ScheduledSendState.Waiting, Reason = ScheduledSendReason.None })])) return false;
        waited.Remove(id);
        heldAfterFailure.Remove(id);
        Log("send_now", item);
        Changed?.Invoke(this, item.ChatId);
        await alarm.RunAsync();
        return true;
    }

    /// <summary>
    /// Removes every scheduled message this predicate names that is not already sending (a Google reset). When the removal is not kept, none is removed: they are
    /// all back as they were, the store's failure is thrown as it came, and nothing kept at all (the profile changed meanwhile) returns 0.
    /// </summary>
    public Task<int> ForgetAsync(Func<string, bool> chat) => ForgetAsync(chat, (ProfileEpoch?)null);

    /// <summary>As <see cref="ForgetAsync(Func{string, bool})"/>, keeping the messages made at or after createdBefore when it is given.</summary>
    public Task<int> ForgetAsync(Func<string, bool> chat, DateTimeOffset? createdBefore) => ForgetAsync(chat, null, createdBefore);

    // under: the profile epoch a reset started under. One loaded meanwhile (the device joined again) is not this reset's to empty.
    internal async Task<int> ForgetAsync(Func<string, bool> chat, ProfileEpoch? under, DateTimeOffset? createdBefore = null)
    {
        await LoadAsync();
        var at = profile;
        bool Mine() => under?.Holds(profile) ?? profile == at;
        if (!Mine()) return 0;
        // Removed as the store holds them: a change of one of these conversations' messages that is on its way is waited for first.
        while (inFlight.Values.FirstOrDefault(change => chat(change.ChatId)) is { } busy) await busy.Done.Task;
        // Another profile was loaded while it waited: that list is not this reset's to empty.
        if (!Mine()) return 0;
        var gone = Items().Where(item => item.State != ScheduledSendState.Sending && chat(item.ChatId) && (createdBefore is null || item.CreatedAt < createdBefore)).ToArray();
        if (gone.Length == 0) return 0;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        bool saved;
        try { saved = await ApplyAsync([.. gone.Select(item => ScheduledRowChange.Remove(item.Id))]); }
        catch (Exception failure) { failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure); saved = false; }
        if (!saved)
        {
            // Not removed: the store still holds them, and the next run would send them, so they stay here too, drawn and cancellable.
            foreach (var item in gone) Log("cancel_failed", item, "by=reset");
            failed?.Throw();
            return 0;
        }
        foreach (var item in gone) Log("cancelled", item, "by=reset");
        Changed?.Invoke(this, "");
        return gone.Length;
    }

    /// <summary>
    /// For an outlet that sends a message in pieces (a server's, with files): saves how far it has gone (<see cref="ScheduledSend.SentFiles"/>, <see cref="ScheduledSend.TextSent"/>)
    /// while the message is still sending, before it asks for the next piece, the piece itself counted as gone and named (<see cref="ScheduledSend.Asking"/>). A server that
    /// stops mid-message then finds what was never asked still to go (LoadAsync), and nothing it may have sent is ever sent again. False, with nothing changed, when it was
    /// not kept: the piece is not asked.
    /// </summary>
    public async Task<bool> SaveProgressAsync(ScheduledSend progressed)
    {
        if (await SettledAsync(progressed.Id, IsSending) is not { } item) return false;
        try { return await ApplyAsync([ScheduledRowChange.Put(item with { SentFiles = progressed.SentFiles, TextSent = progressed.TextSent, Asking = progressed.Asking })]); }
        catch (Exception) { return false; }
    }

    public bool IsSendingIn(Func<string, bool> chat) => Items().Any(item => item.State == ScheduledSendState.Sending && chat(item.ChatId));

    /// <summary>Starts the schedule: loads, then wakes at each message's time.</summary>
    public Task StartAsync() => LoadAsync();

    /// <summary>No scheduled message starts sending after this: quitting leaves waiting ones for the next run.</summary>
    public void Stop() { stopped = true; alarm.Stop(); EndBetween(); }

    /// <summary>
    /// Asks for a pass now, through the alarm: on its dispatcher, as the alarm's own passes are, and never alongside one already running, which runs once more
    /// instead. With <see cref="BetweenPassesAsync"/>, the only way a pass starts from outside (ScheduledSends, when custody becomes this engine's); <see cref="Idle"/>
    /// covers it.
    /// </summary>
    public void RequestPass() => _ = alarm.RunAsync();

    // ---- ScheduledSends' own work on this list while a server holds custody: none of it decides when a message goes ----

    private readonly System.Collections.Concurrent.ConcurrentQueue<(Func<Task> Work, TaskCompletionSource Done)> between = new();

    /// <summary>
    /// Runs <paramref name="work"/> through the alarm, before its next pass: on its dispatcher and never alongside a pass, as the passes are. Completes when it has run;
    /// once stopped it runs no more and completes at once. <see cref="Idle"/> covers it.
    /// </summary>
    internal Task BetweenPassesAsync(Func<Task> work)
    {
        if (stopped) return Task.CompletedTask;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        between.Enqueue((work, done));
        // Stopped meanwhile: the alarm runs nothing more.
        if (stopped) EndBetween();
        else _ = alarm.RunAsync();
        return done.Task;
    }

    private void EndBetween() { while (between.TryDequeue(out var job)) job.Done.TrySetResult(); }

    private async Task PassAsync()
    {
        while (between.TryDequeue(out var job))
        {
            try { await job.Work(); job.Done.TrySetResult(); }
            catch (Exception failure) { job.Done.TrySetException(failure); }
        }
        await RunDueAsync();
    }

    /// <summary>
    /// The fence of a moved send: the message saved as not sent (moved), which no pass fires, before a server is asked to make it. Returns it as fenced, or null when
    /// it is not here, is sending, or could not be saved: then it is as it was.
    /// </summary>
    internal async Task<ScheduledSend?> FenceAsync(string id)
    {
        if (await SettledAsync(id, NotSending) is not { } item) return null;
        if (item is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved }) return item;
        var fenced = item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Moved };
        bool saved;
        try { saved = await ApplyAsync([ScheduledRowChange.Put(fenced)]); }
        catch (Exception) { saved = false; }
        if (!saved)
        {
            Log("move_failed", item, "reason=unsaved");
            return null;
        }
        waited.Remove(id);
        heldAfterFailure.Remove(id);
        Log("moved", item);
        Changed?.Invoke(this, item.ChatId);
        return fenced;
    }

    /// <summary>Removes a fenced message, once the server holds it. False when it is not here or not fenced, or the removal could not be saved: then it stays, fenced.</summary>
    internal async Task<bool> DropMovedAsync(string id)
    {
        if (await SettledAsync(id, found => found is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Moved }) is not { } item) return false;
        bool saved;
        try { saved = await ApplyAsync([ScheduledRowChange.Remove(id)]); }
        catch (Exception) { saved = false; }
        if (!saved)
        {
            Log("move_drop_failed", item, "reason=unsaved");
            return false;
        }
        Log("cancelled", item, "by=move");
        Changed?.Invoke(this, item.ChatId);
        return true;
    }

    /// <summary>
    /// Records each message found sending that the outlet holds nothing for as an interrupted send, then removes it, as a load with custody does: while a server holds
    /// custody this engine never loads with it, and such a row would sit unseen. The record is kept first; one that could not be kept leaves its row for the next call.
    /// Asks <paramref name="may"/> before each, and stops when it says no. Runs between passes (<see cref="BetweenPassesAsync"/>).
    /// </summary>
    // A message found sending, as the interrupted-send record holds it: worded as a scheduled message that may not have gone, never as one Message Link closed on
    // (owner, 2026-11-29, #184): found after the server took custody, nothing need have closed.
    private static InterruptedSend Carried(ScheduledSend item) => new(item.Id, item.ChatId, item.SendingAt ?? item.Due, null, null, Scheduled: true);

    internal async Task CarryStrandedAsync(Func<bool> may)
    {
        foreach (var item in Items().Where(item => item.State == ScheduledSendState.Sending).ToArray())
        {
            if (stopped || !may()) return;
            // The outbox's to settle: its answer reaches this list through the outlet's event.
            if (outlet.StateOf(item.Id) is not null) continue;
            try { await outlet.CarryInterruptedAsync(item, Carried(item)); }
            catch (Exception failure) { Log("interrupted_unrecorded", item, "error=" + failure.GetType().Name); continue; }
            if (await SettledAsync(item.Id, IsSending) is null) continue;
            bool saved;
            try { saved = await ApplyAsync([ScheduledRowChange.Remove(item.Id)]); }
            catch (Exception) { saved = false; }
            // Recorded, and the store still holds it as sending, as this list does: the next call takes it out again (the record is kept once).
            if (!saved) continue;
            Log("interrupted", item, "by=custody");
            Changed?.Invoke(this, item.ChatId);
        }
    }

    private static bool IsSending(ScheduledSend item) => item.State == ScheduledSendState.Sending;
    private static bool NotSending(ScheduledSend item) => item.State != ScheduledSendState.Sending;

    // The message once no change of it is in flight, or null when it is not here then, or `may` refuses it as it is. Looked at as it is drawn first, so a step that a
    // change on its way already refuses (one being marked sending) is answered at once. The caller makes its change before it awaits anything else, so a change is only
    // ever made from what the store holds, never from one that may still fail.
    private async Task<ScheduledSend?> SettledAsync(string id, Func<ScheduledSend, bool> may)
    {
        while (true)
        {
            if (Find(id) is not { } item || !may(item)) return null;
            if (!inFlight.TryGetValue(id, out var change)) return item;
            await change.Done.Task;
        }
    }

    // Makes these changes, each of a message with no change in flight (SettledAsync, or a pass that saw none): drawn at once and kept once the store says so. True once
    // kept; false when another load came meanwhile (the profile changed) or the store files under another profile; the store's failure is thrown. Not kept, each message
    // is as the store holds it, except an outlet's answer (fact), which stays as answered, owed to the store.
    private Task<bool> ApplyAsync(IReadOnlyList<ScheduledRowChange> changes, bool fact = false) => Begin(changes, fact)();

    // ApplyAsync in two steps: the changes are drawn now, and kept by the function returned, so what is told of them (a log line, Changed) can come between, as it did.
    private Func<Task<bool>> Begin(IReadOnlyList<ScheduledRowChange> changes, bool fact = false)
    {
        var (at, made) = (profile, generation);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var change in changes) inFlight[change.Id] = new(change.After, (change.After ?? Find(change.Id))?.ChatId ?? "", made, done);
        return async () =>
        {
            var kept = false;
            try
            {
                await writing.WaitAsync();
                try { return kept = await KeepAsync(at, made, changes); }
                finally { writing.Release(); }
            }
            finally
            {
                foreach (var change in changes)
                {
                    if (inFlight.TryGetValue(change.Id, out var mine) && mine.Done == done) inFlight.Remove(change.Id);
                    if (!kept && fact && generation == made) owed[change.Id] = change.After;
                }
                done.TrySetResult();
            }
        };
    }

    // Under the writer: the store keeps the changes under the profile and the load they were made from, and the stored rows take them. False, with nothing kept, when
    // another load came between or the store files under another profile now (a different account on this PC keeps its own schedule; nothing carries across profiles).
    private async Task<bool> KeepAsync(string? at, long made, IReadOnlyList<ScheduledRowChange> changes)
    {
        if (store is not null)
        {
            if (!loaded || at is null || generation != made || profile != at || await store.ProfileAsync() != at) return false;
            await store.ApplyAsync(at, changes);
        }
        stored = ScheduledRowChange.Apply(stored, changes);
        foreach (var change in changes) owed.Remove(change.Id);
        return true;
    }

    // What the outlet answered that the store did not keep, written again, each alone. One that fails again stays owed.
    private async Task RepayAsync()
    {
        foreach (var id in owed.Keys.ToArray())
        {
            if (inFlight.ContainsKey(id) || !owed.TryGetValue(id, out var after)) continue;
            try { await ApplyAsync([after is null ? ScheduledRowChange.Remove(id) : ScheduledRowChange.Put(after)], fact: true); }
            catch (Exception) { /* Owed still. */ }
        }
    }

    // One pass: every waiting message whose time has come is sent, waited for, or held. Only the alarm runs it.
    private async Task RunDueAsync()
    {
        if (stopped) return;
        if (await CustodyLostAsync()) return;
        if (!loaded || !judged || store is not null && await store.ProfileAsync() != profile) await LoadAsync();
        await RepayAsync();
        var now = clock.GetUtcNow();
        var retry = false;
        // A message with a change in flight is left to that change: a removal is not drawn at all, and one that comes back (not kept) or is sent now asks for a pass.
        foreach (var id in Items().Where(item => item.State == ScheduledSendState.Waiting && Ready(item) <= now && !inFlight.ContainsKey(item.Id))
            .OrderBy(item => item.Due).Select(item => item.Id).ToArray())
        {
            if (stopped) return;
            if (await CustodyLostAsync()) return;
            // As it is now: an earlier message's turn can take seconds.
            if (Find(id) is not { State: ScheduledSendState.Waiting } item || Ready(item) > now || inFlight.ContainsKey(id)) continue;
            if (IsLate(item))
            {
                // Its time went by without Messages being able to send it: never sent by itself this late.
                await HoldAsync(item, LateReason(item));
                continue;
            }
            var ready = await ReadyAsync(item);
            if (stopped) return;
            // Asked again after the service was: the check can take half a minute, and the schedule may have been handed
            // over meanwhile. Nothing waits between here and the write that follows (Sending, or a hold).
            if (await CustodyLostAsync()) return;
            // The user may have cancelled, edited or sent it while the service was asked, or be doing so now.
            if (Find(id) is not { State: ScheduledSendState.Waiting } still || Ready(still) > now || inFlight.ContainsKey(id)) continue;
            // The check can take up to half a minute, and earlier messages in this pass took theirs: the window is judged
            // again at the moment it would go.
            if (IsLate(still)) { await HoldAsync(still, LateReason(still)); continue; }
            if (ready == Readiness.Wait)
            {
                if (waited.Add(item.Id)) Log("waiting", item);
                retry = true;
                continue;
            }
            if (ready == Readiness.Refused) { await HoldAsync(still, ScheduledSendReason.Refused); continue; }
            if (ready == Readiness.OtherAccount) { await HoldAsync(still, ScheduledSendReason.Account); continue; }
            await BeginSendAsync(still);
        }
        var next = Next(now);
        if (retry) next = next is { } at && at < now + RetryInterval ? at : now + RetryInterval;
        alarm.WakeAt(next);
    }

    // Not this engine's schedule: the pass stops where it is, before anything more is sent, held or saved, and
    // custody is looked at again at the alarm's longest wait. Always false in the in-process app, whose custody is local.
    private async ValueTask<bool> CustodyLostAsync()
    {
        if (await custody.IsLocalAsync()) return false;
        alarm.WakeAt(null);
        return true;
    }

    // The next time still to come. One already due and waiting for its service is looked at again after RetryInterval,
    // never at once: that would ask the service over and over while it connects.
    private DateTimeOffset? Next(DateTimeOffset now) =>
        Items().Where(item => item.State == ScheduledSendState.Waiting && Ready(item) > now).Select(item => (DateTimeOffset?)Ready(item)).Min();

    // When the alarm may act on a message: its time, or later while a cancel or edit that failed holds it.
    private DateTimeOffset Ready(ScheduledSend item) =>
        heldAfterFailure.TryGetValue(item.Id, out var until) && until > item.Due ? until : item.Due;

    // Read from the clock each time, never from the pass's start: a pass can spend seconds per message.
    private bool IsLate(ScheduledSend item) => clock.GetUtcNow() - item.Due > SendWindow;
    private ScheduledSendReason LateReason(ScheduledSend item) => waited.Contains(item.Id) ? ScheduledSendReason.Offline : ScheduledSendReason.Late;

    // Held to its conversation's length when it is scheduled, not only when due: a client that counts nothing itself (Android, an older window) is told while
    // the words are still in its box. Only what the service answers now: a service away, or a check that fails, leaves it to the send at its time, which holds it.
    private async Task RefuseTooLongAsync(string chatId, string text)
    {
        if (!conditions.IsConnected(chatId)) return;
        SendPermission permission;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            permission = await conditions.GetSendPermissionAsync(chatId, limit.Token);
        }
        catch (Exception) { return; }
        if (permission.Allowed && !permission.TextFits(text)) throw new ArgumentException(ServiceScopes.TooLong(chatId));
    }

    private enum Readiness { Ready, Wait, Refused, OtherAccount }

    // What the composer asks before sending, asked the same way: a service still connecting is waited for.
    private async Task<Readiness> ReadyAsync(ScheduledSend item)
    {
        // Scheduled from one account, it never goes from another: held for the user instead. Not listed yet (the service
        // still loading) is waited for like a connection.
        // A message of a service whose account must be known, kept with none (before this was refused), is held for the user rather than sent from whichever account is there.
        if (item.Scope is null && conditions.TracksAccounts && conditions.ExpectsAccount(item.ChatId)) return Readiness.OtherAccount;
        if (item.Scope is { } expected && conditions.TracksAccounts)
        {
            var current = await conditions.AccountOfAsync(item.ChatId);
            if (current is null) return Readiness.Wait;
            if (current != expected) return Readiness.OtherAccount;
        }
        if (!conditions.IsConnected(item.ChatId)) return Readiness.Wait;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var permission = await conditions.GetSendPermissionAsync(item.ChatId, limit.Token);
            if (permission.Allowed) return permission.TextFits(item.TextLeft) ? Readiness.Ready : Readiness.Refused;
            return permission.Pending ? Readiness.Wait : Readiness.Refused;
        }
        catch (BackendException ex) when (ex.Waits) { return Readiness.Wait; }
        // A failed check is not a refusal: the composer calls it temporary, and it is asked again shortly.
        catch (Exception) { return Readiness.Wait; }
    }

    // sending: the message is stored as sending but was certainly not handed over (its window closed while that was saved, or the outlet refused it before submitting
    // anything). Held is then what is so, as an outlet's answer is: drawn, and owed to the store when it is not kept, so the message stays actionable this run (a restart
    // first finds it sending and carries it as interrupted, never sent).
    private async Task HoldAsync(ScheduledSend item, ScheduledSendReason reason, bool sending = false)
    {
        waited.Remove(item.Id);
        heldAfterFailure.Remove(item.Id);
        var held = item with { State = ScheduledSendState.NotSent, Reason = reason };
        // Not kept, it is as the store holds it and the next pass looks at it again; the store's failure ends this pass, as it did.
        try { if (!await ApplyAsync([ScheduledRowChange.Put(held)], fact: sending)) return; }
        catch (Exception) when (sending && Find(item.Id) == held) { /* Owed: written again at the next pass. */ }
        Log("overdue_held", item, "reason=" + reason.ToString().ToLowerInvariant());
        Held?.Invoke(item);
        Changed?.Invoke(this, item.ChatId);
    }

    // Saved as sending before the outlet is called: from here on a run that ends is an interrupted send, never a resend.
    private async Task BeginSendAsync(ScheduledSend item)
    {
        var lateReason = LateReason(item);
        waited.Remove(item.Id);
        heldAfterFailure.Remove(item.Id);
        var sending = item with { State = ScheduledSendState.Sending, SendingAt = clock.GetUtcNow(), Attempt = NumbersAttempts ? item.Attempt + 1 : item.Attempt };
        bool saved;
        // Before the save is asked for: from then on the store may hold it as sending.
        handed.Add(item.Id);
        try
        {
            // Another profile was loaded meanwhile: not this list's message.
            if (!await ApplyAsync([ScheduledRowChange.Put(sending)])) return;
            saved = true;
        }
        catch (Exception) { saved = false; }
        // Custody lost while Sending was being written: the outlet is not called and nothing more is written. Saved as
        // sending, it stays sending, as a crash at this point would leave it. A load with custody (this engine's, or the
        // export to the new custodian) then records it as an interrupted send, never sent. Putting it back to waiting
        // instead would need a write this engine may no longer make, and a copy taken as waiting could then be fired by the
        // new custodian as well as by this engine once custody came back. Not judged, so a pass with custody again loads
        // and settles it. Not saved, it is still waiting, as the store holds it.
        if (await CustodyLostAsync())
        {
            if (saved) judged = false;
            Log("not_handed_over", item, "reason=custody");
            Changed?.Invoke(this, item.ChatId);
            return;
        }
        // Unsaved as sending, it is still waiting, as the store holds it: a send now could be sent again by a run that found it waiting after a crash.
        if (!saved)
        {
            Log("waiting", item, "reason=unsaved");
            return;
        }
        // Stopped: not handed over after all, so back to waiting, which it certainly still is; left sending, the next launch would call a message that was never handed
        // over an interrupted send.
        if (stopped)
        {
            try { await ApplyAsync([ScheduledRowChange.Put(item)]); } catch (Exception) { /* Unsaved, the next launch carries it as interrupted, never sent. */ }
            return;
        }
        // Its window closed while it was being saved: not handed over, so held like any other late message.
        if (IsLate(item))
        {
            await HoldAsync(item, lateReason, sending: true);
            return;
        }
        Log("due", item, $"late_s={(long)Math.Max(0, (clock.GetUtcNow() - item.Due).TotalSeconds)}");
        Changed?.Invoke(this, item.ChatId);
        Task send;
        // The message as it was saved as sending, so an outlet that names a hand-over (the server's: sched:<id>:<n>) names the one that was written down.
        try { send = outlet.SendAsync(sending); }
        catch (Exception ex) { send = Task.FromException(ex); }
        // The outlet refuses before submitting anything when too many sends are unsettled: then it certainly was not
        // sent, and it is held for the user rather than tried again by itself.
        if (send.IsFaulted && outlet.StateOf(item.Id) is null)
        {
            _ = send.Exception;
            if (Find(item.Id) is { } refused) await HoldAsync(refused, ScheduledSendReason.Refused, sending: true);
            return;
        }
        // The outlet settles every outcome itself; what it decides reaches here through Changed.
        _ = send.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    // Once the outlet has an answer for a scheduled message it is the outlet's, like any other send: accepted, refused
    // (Restore puts it back in the composer) or uncertain (an interrupted send if Messages closes). Its schedule ends.
    private async void OutletChanged(object? source, string localId)
    {
        // Counted before the handler returns, so Idle awaited after the event includes it.
        lock (outletGate) { if (outletWork++ == 0) outletQuiet = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        try { await SettleOutletAsync(localId); }
        finally
        {
            TaskCompletionSource? done = null;
            lock (outletGate) { if (--outletWork == 0) done = outletQuiet; }
            done?.TrySetResult();
        }
    }

    private async Task SettleOutletAsync(string localId)
    {
        if (await SettledAsync(localId, IsSending) is not { } item) return;
        var sent = outlet.StateOf(localId);
        if (sent is OutgoingState.Sending) return;
        // What the outlet answered is so whatever the store does: drawn at once, and owed to the store if it does not keep it (written again at the next pass; a
        // restart before then finds the message sending and carries it as interrupted, never sent).
        // Part of a message with files went (a piece refused, or one whose outcome is unknown, which is never sent again): what is left stays, as not sent, for Send now to send
        // only that, or Cancel (owner, 2026-11-29).
        if (KeepsRejected && sent is OutgoingState.Rejected or OutgoingState.Unknown && outlet.Left(item) is { } left)
        {
            var keep = Begin([ScheduledRowChange.Put(left with
                { State = ScheduledSendState.NotSent, Reason = left.Reason == ScheduledSendReason.None ? ScheduledSendReason.Refused : left.Reason, SendingAt = null, Asking = null })], fact: true);
            Log("partly_kept", item, $"files_sent={left.SentFiles} text_sent={(left.TextSent ? 1 : 0)}");
            Changed?.Invoke(this, item.ChatId);
            await AnsweredAsync(keep);
            return;
        }
        // Certainly refused, on a host: the words stay, as a message not sent for the user to send again (a new attempt) or cancel.
        if (sent is OutgoingState.Rejected && KeepsRejected)
        {
            var keep = Begin([ScheduledRowChange.Put(item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Refused, Asking = null })], fact: true);
            Log("rejected_kept", item);
            Changed?.Invoke(this, item.ChatId);
            await AnsweredAsync(keep);
            return;
        }
        var step = sent switch
        {
            OutgoingState.Pending => "sent",
            OutgoingState.Rejected => "rejected",
            OutgoingState.Unknown => "unknown",
            // Gone from the outbox with no answer seen here: the outbox was cleared (signing out), which ends its sends.
            _ => "cleared",
        };
        var removal = Begin([ScheduledRowChange.Remove(item.Id)], fact: true);
        Log(step, item);
        Changed?.Invoke(this, item.ChatId);
        // The outbox's own record covers the send while it is owed.
        await AnsweredAsync(removal);
    }

    private static async Task AnsweredAsync(Func<Task<bool>> keep)
    {
        try { await keep(); }
        catch (Exception) { /* Owed: written again at the next pass. */ }
    }

    // A one-way tag of the message and of its conversation, so a live run can be followed without naming anything.
    public static string Tag(string value) => NotificationIdentity.Hash("scheduled\n" + value)[..10].ToLowerInvariant();
    private void Log(string step, ScheduledSend item, string? detail = null) =>
        log?.Invoke($"scheduled-send {step} id={Tag(item.Id)} chat={Tag(item.ChatId)}{(detail is null ? "" : " " + detail)}");

    public void Dispose() { Stop(); outlet.Changed -= OutletChanged; }
}
