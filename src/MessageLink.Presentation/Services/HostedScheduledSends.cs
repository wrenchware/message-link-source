using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The server's schedule, one of <see cref="ScheduledSends"/>' two (the PC's is its engine): the rows are the replica's, the alarm does not run here, and every
/// change is a command to the server. Only ScheduledSends uses it, and it alone decides when.
/// </summary>
/// <remarks>
/// <para><b>Nothing here sends.</b> A message goes only when the server's engine fires it. A Send now is a command that asks it to; one that is refused,
/// conflicting or lost is never made again by this class, and the next press is a new command against the row as it is drawn then.</para>
/// <para><b>Optimistic create.</b> The message is drawn at once as <see cref="ScheduledSendReason.Scheduling"/> while the server answers; the box keeps its
/// words until then, so a refusal needs nothing returned. Once kept it stays drawn from the answer until the replica holds the row (a few seconds at most).
/// A cancel or edit that was done hides its row the same way. A lost answer is settled by the link against the server's journal, never asked again.</para>
/// <para><b>Commands at a current rev.</b> Cancel, Edit and Send now of a row name the rev the replica gave it. A row drawn at rev 0 (a cached row not read back from a
/// server yet) is not commanded: the server reads rev 0 as "discard this id" (a stand-in's command), so it is refused as unavailable and the replica read again.</para>
/// <para><paramref name="track"/> runs work that is not a command's (following the replica, reading it again) where <see cref="ScheduledSends.Idle"/> sees it.</para>
/// <para><b>One profile at a time.</b> Every operation runs under one <see cref="ProfileEpoch"/> of <paramref name="profile"/>: a command under the one ScheduledSends
/// hands it, read again as the command starts (a change nothing announced since is noticed there); a read of the replica under the one there is at its start. What is drawn is one <see cref="Shown"/> per epoch, made afresh the moment the profile changes,
/// so an answer that arrives under a later epoch finds nothing of its own to enter, keeps no stand-in and redraws nothing; and the link reads and keeps this device's
/// rows under the epoch's profile, never one read meanwhile.</para>
/// </remarks>
internal sealed class HostedScheduledSends(IScheduledSendServerLink link, ScheduledProfile profile, Action<Func<Task>> track, TimeProvider? time = null, Action<string>? log = null)
    : IScheduledSchedule, IDisposable
{
    // Everything drawn for one profile: the replica's rows as last read; messages being scheduled (drawn as scheduling, with the id the server gives the message if
    // it makes it); messages kept by an answer the replica has not shown yet; ids an answer took out; stand-ins (Placeholder); and one timer per deadline of these (a
    // bridge's or a stand-in's), each raising Changed for its conversation when it ends, so the row changes without anything else redrawing it.
    private sealed class Shown(ProfileEpoch epoch)
    {
        public readonly ProfileEpoch Epoch = epoch;
        public IReadOnlyList<HostedScheduledRow> Replica = [];
        public readonly Dictionary<string, (ScheduledSend Item, string MadeId)> Scheduling = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (HostedScheduledRow Row, DateTimeOffset Until)> Kept = new(StringComparer.Ordinal);
        public readonly Dictionary<string, DateTimeOffset> Taken = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Placeholder> Placeholders = new(StringComparer.Ordinal);
        public bool Loaded, StandInsRead;
        public readonly List<ITimer> Deadlines = [];
    }

    private Shown shown = new(profile.Current);

    // What is drawn now, under the gate: made afresh when the profile changed since the last was, whose deadlines end with it (none of it redraws now); the new
    // profile's rows and stand-ins are read at the next load.
    private Shown Now()
    {
        var current = profile.Current;
        if (shown.Epoch == current) return shown;
        foreach (var timer in shown.Deadlines) timer.Dispose();
        return shown = new(current);
    }

    // What is drawn for this epoch, under the gate; null once it is an earlier one's, which nothing enters.
    private Shown? For(ProfileEpoch at) => Now() is var now && now.Epoch == at ? now : null;

    // How long what a command did is drawn from its answer before the replica must hold it (the shared event follows within milliseconds).
    private static readonly TimeSpan Bridge = TimeSpan.FromSeconds(5);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly SemaphoreSlim refreshing = new(1, 1), readingStandIns = new(1, 1);
    // A create whose outcome could not be told: a stand-in under the id the server would have made, drawn as scheduling for a while and then as not sent (unconfirmed), until the
    // replica shows the message (the server made it after all) or the person edits or cancels it. The words are kept here, in memory; the operation id asks again for the same create.
    // Held: the files of a create with photos or files, while this run has their bytes, for Edit to bring back (HeldFiles) when the server never made the message and has none
    // to read. Never uploaded again under the same operation: the journal holds the first create's upload ids and refuses a repeat named otherwise. A stand-in
    // read back after a restart has none.
    private sealed record Placeholder(ScheduledSend Item, string OperationId, DateTimeOffset Until, IReadOnlyList<ScheduledAttachment>? Held = null);
    private static readonly TimeSpan Unconfirming = TimeSpan.FromSeconds(15);
    private readonly object gate = new();
    private bool listening, disposed;
    private bool Loaded { get { lock (gate) return Now().Loaded; } }
    public event EventHandler<string>? Changed;

    public IReadOnlyList<ScheduledSend> All => [.. Rows().OrderBy(row => row.Due)];
    public ScheduledSend? Find(string id) => Rows().FirstOrDefault(row => row.Id == id);
    public bool IsSendingIn(Func<string, bool> chat) => Rows().Any(row => row.State == ScheduledSendState.Sending && chat(row.ChatId));

    private List<ScheduledSend> Rows()
    {
        lock (gate)
        {
            var shown = Now();
            var now = clock.GetUtcNow();
            foreach (var id in shown.Kept.Where(entry => entry.Value.Until <= now).Select(entry => entry.Key).ToArray()) shown.Kept.Remove(id);
            foreach (var id in shown.Taken.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray()) shown.Taken.Remove(id);
            var rows = shown.Replica.Where(row => !shown.Taken.ContainsKey(row.Item.Id)).Select(row => row.Item).ToList();
            foreach (var (id, entry) in shown.Kept)
                if (!shown.Taken.ContainsKey(id) && rows.All(row => row.Id != id)) rows.Add(entry.Row.Item);
            // One whose message the replica already shows (its event can overtake the create's answer) is that message, drawn once.
            foreach (var (item, madeId) in shown.Scheduling.Values)
                if (rows.All(row => row.Id != madeId)) rows.Add(item);
            foreach (var (id, stand) in shown.Placeholders)
                if (rows.All(row => row.Id != id)) rows.Add(Standing(stand, now));
            return rows;
        }
    }

    private static ScheduledSend Standing(Placeholder stand, DateTimeOffset now) =>
        now < stand.Until ? stand.Item : stand.Item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Unconfirmed };

    // The row as drawn for this epoch; none once it has ended, so a command never finds a later profile's row of the same id, or an earlier one's.
    private (ScheduledSend Item, long Rev)? Drawn(string id, ProfileEpoch at)
    {
        lock (gate)
        {
            if (For(at) is not { } shown) return null;
            if (shown.Taken.ContainsKey(id)) return null;
            if (shown.Replica.FirstOrDefault(row => row.Item.Id == id) is { } held) return (held.Item, held.Rev);
            if (shown.Kept.TryGetValue(id, out var entry)) return (entry.Row.Item, entry.Row.Rev);
            return shown.Placeholders.TryGetValue(id, out var stand) ? (Standing(stand, clock.GetUtcNow()), 0) : null;
        }
    }

    /// <summary>Reads the replica's rows, and from then on follows its changes.</summary>
    public async Task LoadAsync()
    {
        lock (gate) { if (!listening && !disposed) { listening = true; link.RowsChanged += RowsChanged; } }
        await RefreshAsync().ConfigureAwait(false);
        if (StandInsRead) return;
        // One read at a time, through applying it: a second read that overlapped the first could put back a stand-in cancelled in between.
        await readingStandIns.WaitAsync().ConfigureAwait(false);
        try { await ReadKeptStandInsAsync().ConfigureAwait(false); }
        finally { readingStandIns.Release(); }
    }

    private bool StandInsRead { get { lock (gate) return Now().StandInsRead; } }

    private async Task ReadKeptStandInsAsync()
    {
        var at = await profile.FollowAsync().ConfigureAwait(false);
        if (StandInsRead) return;
        // The stand-ins this device kept before it was closed: words of creates that may not have reached the server, back as messages not sent (unconfirmed) unless the replica
        // already shows them. Read once the replica is, so one the server did make is not drawn twice.
        IReadOnlyList<StandInRecord> kept;
        try { kept = await link.ReadStandInsAsync(at.Profile).ConfigureAwait(false); }
        catch (Exception failure) { log?.Invoke($"scheduled-send hosted stand-ins unreadable error={failure.GetType().Name}"); return; }
        // The profile read again before the answer is applied: one changed with nothing else to notice it is noticed here.
        await profile.FollowAsync().ConfigureAwait(false);
        var settled = new List<string>();
        HashSet<string> drawn = new(StringComparer.Ordinal);
        lock (gate)
        {
            // Read for a profile there no longer is: the next load reads the new one's.
            if (For(at) is not { } shown) return;
            shown.StandInsRead = true;
            foreach (var record in kept)
            {
                if (shown.Replica.Any(row => row.Item.Id == record.Item.Id)) settled.Add(record.Item.Id);
                else if (shown.Placeholders.TryAdd(record.Item.Id, new Placeholder(record.Item with { Reason = ScheduledSendReason.Scheduling }, record.OperationId, DateTimeOffset.MinValue)))
                    drawn.Add(record.Item.ChatId);
            }
        }
        foreach (var id in settled) await ForgetQuietAsync(at, id).ConfigureAwait(false);
        foreach (var chatId in drawn) Raise(chatId);
    }

    // Registered before the handler returns, so an Idle awaited after the event includes the read.
    private void RowsChanged(object? sender, EventArgs e) => track(RefreshAsync);

    // A deadline of what is drawn for one epoch: one whose epoch has ended redraws nothing.
    private void RedrawAt(Shown shown, string chatId, DateTimeOffset at)
    {
        var wait = at - clock.GetUtcNow();
        if (wait <= TimeSpan.Zero) return;
        ITimer? timer = null;
        timer = clock.CreateTimer(_ =>
        {
            bool current;
            lock (gate) { if (timer is not null) shown.Deadlines.Remove(timer); current = For(shown.Epoch) == shown; }
            timer?.Dispose();
            if (current) Raise(chatId);
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        lock (gate)
        {
            if (disposed || For(shown.Epoch) != shown) { timer.Dispose(); return; }
            shown.Deadlines.Add(timer);
        }
        timer.Change(wait, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        ITimer[] ending;
        bool following;
        lock (gate) { disposed = true; following = listening; ending = [.. shown.Deadlines]; shown.Deadlines.Clear(); }
        foreach (var timer in ending) timer.Dispose();
        if (following) link.RowsChanged -= RowsChanged;
    }

    // False when the device could not keep the stand-in: the words are then in memory only, and the caller must not let go of the box's copy.
    private async Task<bool> KeepAsync(ProfileEpoch at, Placeholder stand)
    {
        try { await link.KeepStandInAsync(at.Profile, new StandInRecord(stand.Item with { Reason = ScheduledSendReason.None }, stand.OperationId)).ConfigureAwait(false); return true; }
        catch (Exception failure) { log?.Invoke($"scheduled-send hosted stand-in not kept error={failure.GetType().Name}"); return false; }
    }

    public const string StandInNotKeptSentence = "The server hasn't said whether it kept this message, and this device couldn't keep a copy of your words either. Your text is still here: check the conversation before scheduling it again.";

    private async Task ForgetQuietAsync(ProfileEpoch at, string id)
    {
        try { await link.ForgetStandInAsync(at.Profile, id).ConfigureAwait(false); }
        catch (Exception failure) { log?.Invoke($"scheduled-send hosted stand-in not forgotten error={failure.GetType().Name}"); }
    }

    private async Task RefreshQuietAsync()
    {
        try { await RefreshAsync().ConfigureAwait(false); }
        catch (Exception failure) { log?.Invoke($"scheduled-send hosted refresh failed error={failure.GetType().Name}"); }
    }

    /// <summary>Reads the replica again and tells the conversations whose rows changed.</summary>
    public async Task RefreshAsync()
    {
        HashSet<string> changed = new(StringComparer.Ordinal);
        List<string> settledStandIns = [];
        var at = await profile.FollowAsync().ConfigureAwait(false);
        await refreshing.WaitAsync().ConfigureAwait(false);
        try
        {
            var read = await link.ReadRowsAsync(at.Profile).ConfigureAwait(false);
            await profile.FollowAsync().ConfigureAwait(false);
            lock (gate)
            {
                // Read for a profile there no longer is: nothing of it is drawn, and the new profile's read follows the change.
                if (For(at) is not { } shown) return;
                var before = shown.Replica.ToDictionary(row => row.Item.Id);
                var after = read.ToDictionary(row => row.Item.Id);
                foreach (var (id, row) in after)
                    if (!before.TryGetValue(id, out var was) || was.Rev != row.Rev || was.Item != row.Item) changed.Add(row.Item.ChatId);
                foreach (var (id, row) in before)
                    if (!after.ContainsKey(id)) changed.Add(row.Item.ChatId);
                shown.Replica = read;
                // The replica holds it now: the answer's copy has done its part. A row an answer took out and the replica no longer holds is out for good.
                foreach (var id in after.Keys) { shown.Kept.Remove(id); if (shown.Placeholders.Remove(id)) settledStandIns.Add(id); }
                foreach (var id in shown.Taken.Keys.Where(id => !after.ContainsKey(id)).ToArray()) shown.Taken.Remove(id);
                shown.Loaded = true;
            }
        }
        finally { refreshing.Release(); }
        // Told once the read is done, so a listener that reads again does not wait on this one.
        foreach (var chatId in changed) Raise(chatId);
        foreach (var id in settledStandIns) await ForgetQuietAsync(at, id).ConfigureAwait(false);
    }

    private void Raise(string chatId)
    {
        try { Changed?.Invoke(this, chatId); }
        catch (Exception) { /* a listener that fails must not drop the rows */ }
    }

    /// <summary>Keeps this text for <paramref name="due"/> on the server, under <paramref name="at"/>. Throws, with the words safe to show, when it was not kept.</summary>
    public async Task<ScheduledSend> ScheduleAsync(ProfileEpoch at, string chatId, string text, DateTimeOffset due, string? replyToId = null, string? replyPreview = null,
        IReadOnlyList<ScheduledAttachment>? files = null)
    {
        if (!Loaded) await RefreshAsync().ConfigureAwait(false);
        // The profile changed while the replica was read: nothing is asked of the server for the earlier one.
        if (!at.IsCurrent) throw new InvalidOperationException(ScheduledSends.NotConnectedSentence);
        if (files is { Count: 0 }) files = null;
        if (string.IsNullOrWhiteSpace(text) && files is null || string.IsNullOrEmpty(chatId)) throw new ArgumentException("There is nothing to schedule.");
        if (files is { Count: > ScheduledFiles.MaxPerMessage }) throw new ArgumentException($"Attach up to {ScheduledFiles.MaxPerMessage} photos at a time.");
        var now = clock.GetUtcNow();
        // Said in the composer as it is, so no parameter name is attached to it.
        if (due <= now) throw new ArgumentException("Choose a time that hasn't passed yet.");
        if (Rows().Count >= ScheduledSendEngine.Limit) throw new InvalidOperationException("Too many messages are scheduled. Send or cancel some first.");
        var drawing = new ScheduledSend("scheduling:" + Guid.NewGuid().ToString("N"), chatId, text, due, now, replyToId, replyToId is null ? null : replyPreview,
            Reason: ScheduledSendReason.Scheduling, Files: files is null ? null : [.. files.Select(file => file.Described)]);
        // Named here rather than by the link, so the message is known by its server id while it is drawn as being scheduled (the same form the link would make).
        var operationId = Guid.NewGuid().ToString("N");
        lock (gate) For(at)?.Scheduling[drawing.Id] = (drawing, ScheduledIdPrefix + operationId);
        Raise(chatId);
        ScheduledCommandResult result;
        try { result = await link.CreateAsync(chatId, text, due, replyToId, replyToId is null ? null : replyPreview, operationId, files).ConfigureAwait(false); }
        // Handed over and never answered, and the server's journal cannot say: the box must not keep the words (a second press would make a second message, and it
        // would be the person's mistake only because nobody told them). A stand-in row under the id the server would have made keeps them, and the replica settles it.
        catch (ScheduledOutcomeUnknownException unknown)
        {
            var stand = new Placeholder(drawing with { Id = unknown.ItemId, Reason = ScheduledSendReason.Scheduling }, unknown.OperationId, clock.GetUtcNow() + Unconfirming, files);
            // The profile read again just before the stand-in is kept: one asked for an earlier profile keeps no stand-in of its words under this one, and is not drawn.
            // Not a success either, so the box keeps the words.
            await profile.FollowAsync().ConfigureAwait(false);
            Shown? shown;
            lock (gate)
            {
                shown = For(at);
                shown?.Scheduling.Remove(drawing.Id);
                shown?.Placeholders[unknown.ItemId] = stand;
            }
            if (shown is null)
            {
                log?.Invoke($"scheduled-send hosted create outcome=unknown id={ScheduledSendEngine.Tag(unknown.ItemId)} chat={ScheduledSendEngine.Tag(chatId)} profile=changed");
                throw new InvalidOperationException(StandInNotKeptSentence);
            }
            RedrawAt(shown, chatId, stand.Until);
            // Kept on this device before the box lets go of the words: the stand-in is their only copy if the server never got the request, and a restart must not lose it.
            var kept = await KeepAsync(at, stand).ConfigureAwait(false);
            log?.Invoke($"scheduled-send hosted create outcome=unknown id={ScheduledSendEngine.Tag(unknown.ItemId)} chat={ScheduledSendEngine.Tag(chatId)}{(kept ? "" : " kept=0")}");
            Raise(chatId);
            track(RefreshAsync);
            // Not kept: this is not a success, or the box would clear and save an empty draft over the only copy of the words. The stand-in stays drawn for this run (the server may
            // have the message), and the words stay in the box.
            if (!kept) throw new InvalidOperationException(StandInNotKeptSentence);
            return stand.Item;
        }
        catch (Exception failure)
        {
            lock (gate) For(at)?.Scheduling.Remove(drawing.Id);
            if (at.IsCurrent) Raise(chatId);
            // The composer shows the words of an invalid-operation failure and keeps the text; an outcome that could not be told reads the same way, with its own sentence.
            if (failure is IOException) throw new InvalidOperationException(failure.Message);
            throw;
        }
        await profile.FollowAsync().ConfigureAwait(false);
        // An answer for an earlier profile is not drawn: the message is that profile's, kept on the server for it.
        Shown? answered;
        lock (gate)
        {
            answered = For(at);
            answered?.Scheduling.Remove(drawing.Id);
            if (result is { Status: ScheduledCommandStatus.Done, Item: { } row }) answered?.Kept[row.Item.Id] = (row, clock.GetUtcNow() + Bridge);
        }
        if (answered is not null && result is { Status: ScheduledCommandStatus.Done, Item: not null }) RedrawAt(answered, chatId, clock.GetUtcNow() + Bridge);
        if (answered is not null) Raise(chatId);
        if (result is not { Status: ScheduledCommandStatus.Done, Item: { } done })
            throw new InvalidOperationException("The server could not keep this message. Try again.");
        return done.Item;
    }

    /// <summary>Removes a message that has not started sending. False once it has, when another device changed it first, or when it is not here.</summary>
    public async Task<bool> CancelAsync(ProfileEpoch at, string id)
    {
        if (!await at.StillAsync().ConfigureAwait(false)) return false;
        if (Drawn(id, at) is not { Item: { State: not ScheduledSendState.Sending } item, Rev: var rev }) return false;
        // A stand-in is cancelled on the server, by the id it was made with: the server may have made the message and the answer been lost, and the replica not have it
        // yet. Dropping it here alone would leave a message that sends.
        if (StandIn(id, at)) return await CancelStandInAsync(id, item, at).ConfigureAwait(false);
        if (!Current(rev)) return false;
        var result = await CommandAsync(() => link.CancelAsync(id, rev), id, item.ChatId).ConfigureAwait(false);
        if (result.Status != ScheduledCommandStatus.Done) return false;
        await TookAsync(id, item.ChatId, at).ConfigureAwait(false);
        return true;
    }

    /// <summary>Takes a message that has not started sending back for the composer: it is no longer scheduled. Null when it cannot be taken.</summary>
    public async Task<ScheduledSend?> TakeForEditAsync(ProfileEpoch at, string id)
    {
        if (!await at.StillAsync().ConfigureAwait(false)) return null;
        if (Drawn(id, at) is not { Item: { State: not ScheduledSendState.Sending } item, Rev: var rev }) return null;
        if (StandIn(id, at)) return await EditStandInAsync(id, item, at).ConfigureAwait(false);
        if (!Current(rev)) return null;
        ScheduledCommandResult result;
        try { result = await CommandAsync(() => link.EditAsync(id, rev), id, item.ChatId).ConfigureAwait(false); }
        // The edit may or may not have been made. The words are in this client's copy of the row and must not be lost, but handing them back as a finished edit would invite
        // scheduling them again while the original still sends. The outcome is explicit: a copy, and the word that the original may still go.
        catch (IOException unknown) when (unknown is not ScheduledEditUnresolvedException)
        {
            log?.Invoke($"scheduled-send hosted edit outcome=unknown id={ScheduledSendEngine.Tag(id)} chat={ScheduledSendEngine.Tag(item.ChatId)} reason={unknown.GetType().Name}");
            throw new ScheduledEditUnresolvedException(item with { State = ScheduledSendState.Waiting, Reason = ScheduledSendReason.None }, EditUnresolvedSentence);
        }
        if (result.Status != ScheduledCommandStatus.Done) return null;
        await TookAsync(id, item.ChatId, at).ConfigureAwait(false);
        return result.Item?.Item ?? item;
    }

    /// <summary>Asks the server to send a waiting or not-sent message now. False when it cannot be asked: already sending, changed by another device, or not here.</summary>
    public async Task<bool> SendNowAsync(ProfileEpoch at, string id)
    {
        if (!await at.StillAsync().ConfigureAwait(false)) return false;
        if (Drawn(id, at) is not { Item: { State: not ScheduledSendState.Sending } item, Rev: var rev }) return false;
        if (StandIn(id, at))
        {
            // Still waiting for the server's answer: nothing to press yet.
            if (item.Reason == ScheduledSendReason.Scheduling) return false;
            return await SendStandInAsync(id, item, at).ConfigureAwait(false);
        }
        if (!Current(rev)) return false;
        var result = await CommandAsync(() => link.SendNowAsync(id, rev), id, item.ChatId).ConfigureAwait(false);
        if (result.Status != ScheduledCommandStatus.Done) return false;
        // The server's row is what it says next (waiting for its service, or sending): the event that carries it redraws.
        return true;
    }

    // A rev the replica gave the row. Rev 0 is a row not read back from a server yet: not commanded, and the replica read again.
    private bool Current(long rev)
    {
        if (rev > 0) return true;
        track(RefreshAsync);
        return false;
    }

    private bool StandIn(string id, ProfileEpoch at) { lock (gate) return For(at) is { } shown && shown.Placeholders.ContainsKey(id) && shown.Replica.All(row => row.Item.Id != id); }

    // Dropped for the profile it was made under only: under a later one the overlay has none of it, and its stand-in is the earlier profile's to keep.
    private async Task DroppedAsync(string id, string chatId, ProfileEpoch at)
    {
        await profile.FollowAsync().ConfigureAwait(false);
        lock (gate) { if (For(at) is not { } shown) return; shown.Placeholders.Remove(id); }
        await ForgetQuietAsync(at, id).ConfigureAwait(false);
        Raise(chatId);
    }

    public const string FilesAskAgainSentence = "Choose Edit to schedule this message again, or cancel it.";
    // After a restart the PC holds none of its files, and Edit can bring them back only once the server shows it has the message.
    public const string FilesGoneSentence = "This message's files are no longer on this PC. Edit it once the server confirms it, or cancel it.";

    public const string EditUnresolvedSentence = "This edit may not have applied. The original may still send, so what you see here is a copy: check the conversation before scheduling it again.";

    // The create asked again under the operation id it was first asked under, with the words and the time it had. Journaled, so the server makes the message once whichever of
    // the two requests it saw and answers the second with the first's answer. Returns the message as the server holds it, or null when the server holds none and will make none
    // (it refused, or the id has since gone from it). With no connection, or no answer, it throws and the stand-in stays: nothing is guessed about what the server has.
    private async Task<(HostedScheduledRow? Row, bool Retired)> AskAgainAsync(Placeholder stand, string verb)
    {
        // With files it is never asked again: without them a server that never saw the first create would keep the words alone, and with new uploads a server that did would
        // refuse the repeat as a different request. Edit gives the words and files back to schedule again; its discard closes the id, so nothing can send twice.
        if (stand.Item.Files is { Count: > 0 }) throw new InvalidOperationException(stand.Held is null ? FilesGoneSentence : FilesAskAgainSentence);
        try
        {
            var created = await link.CreateAsync(stand.Item.ChatId, stand.Item.Text, stand.Item.Due, stand.Item.ReplyToId, stand.Item.ReplyPreview, stand.OperationId).ConfigureAwait(false);
            if (created.Status == ScheduledCommandStatus.Retired) return (null, true);
            return created is { Status: ScheduledCommandStatus.Done, Item: { } row } ? (row, false) : (null, false);
        }
        catch (ScheduledOfflineException)
        {
            throw new ScheduledOfflineException($"Can't {verb} yet: not connected to the server, which may already have this message. Try again once it is connected.");
        }
        catch (ScheduledOutcomeUnknownException)
        {
            throw new ScheduledAnswerLostException($"Can't {verb} yet: the server hasn't said whether it has this message. Try again in a moment.");
        }
        // The server answered in words that it will not make it: it does not have it.
        catch (InvalidOperationException)
        {
            return (null, false);
        }
    }

    /// <summary>The files of a stand-in as this run staged them, for its Edit; null for any other row, or one read back after a restart.</summary>
    public IReadOnlyList<ScheduledAttachment>? HeldFiles(string id) => TryStand(id, profile.Current, out var stand) ? stand.Held : null;

    private bool TryStand(string id, ProfileEpoch at, out Placeholder stand)
    {
        stand = null!;
        lock (gate) return For(at)?.Placeholders.TryGetValue(id, out stand!) == true;
    }

    // Cancelling or editing a stand-in never asks the server to make the message again: made just before its time and removed just after, it would be sent by the person's own cancel. The
    // command names the id and no rev (the device never saw the row): the server takes the message away if it made it, and if it never did it closes the id, so that no create, lost on the
    // way or asked again, can make it. One command, so nothing can pass between the making and the removal.
    // The operation id is fixed by the stand-in and the verb, so a press whose answer was lost and then pressed again is the same command: the server's journal answers it with the
    // first answer, and a second press can never be told "gone" by the first one's own work.
    private async Task<ScheduledCommandResult> DiscardStandInAsync(Placeholder stand, string chatId, string verb, bool edit)
    {
        var operationId = (edit ? "discard-edit:" : "discard-cancel:") + stand.OperationId;
        try { return await CommandAsync(() => link.DiscardUnseenAsync(stand.Item.Id, edit, operationId), stand.Item.Id, chatId).ConfigureAwait(false); }
        catch (ScheduledOfflineException)
        {
            throw new ScheduledOfflineException($"Can't {verb} yet: not connected to the server, which may already have this message. Try again once it is connected.");
        }
    }

    public const string GoneSentence = "That message has already gone from the server: it was sent, or canceled from another device. Check the conversation.";
    public const string PartlySentCopySentence = "Some of this message may already have been sent, so what you see here is a copy of your words: check the conversation before scheduling it again.";
    public const string GoneCopySentence ="This message has already gone from the server (it was sent, or canceled from another device), so what you see here is a copy of your words: check the conversation before scheduling it again.";

    private async Task<bool> CancelStandInAsync(string id, ScheduledSend item, ProfileEpoch at)
    {
        if (!TryStand(id, at, out var stand)) return false;
        ScheduledCommandResult result;
        try { result = await DiscardStandInAsync(stand, item.ChatId, "cancel", edit: false).ConfigureAwait(false); }
        catch (IOException) { throw new ScheduledAnswerLostException("Can't cancel yet: the server hasn't said whether it has this message. Try again in a moment."); }
        switch (result.Status)
        {
            // The message the server made is gone, or it was never made and never will be: cancelled.
            case ScheduledCommandStatus.Done:
                await DroppedAsync(id, item.ChatId, at).ConfigureAwait(false);
                await TookAsync(id, item.ChatId, at).ConfigureAwait(false);
                return true;
            // Gone from the server already, and what became of it is not ours to say: the person is told so, not left to wonder why the row went.
            case ScheduledCommandStatus.Retired:
                await DroppedAsync(id, item.ChatId, at).ConfigureAwait(false);
                throw new InvalidOperationException(GoneSentence);
            default: return false;
        }
    }

    private async Task<ScheduledSend?> EditStandInAsync(string id, ScheduledSend item, ProfileEpoch at)
    {
        if (!TryStand(id, at, out var stand)) return null;
        var words = item with { State = ScheduledSendState.Waiting, Reason = ScheduledSendReason.None };
        ScheduledCommandResult result;
        // An answer that did not come: the words go back to the person as a copy, with the stand-in still here to press again (same command), and never dropped first.
        try { result = await DiscardStandInAsync(stand, item.ChatId, "edit", edit: true).ConfigureAwait(false); }
        catch (IOException) { throw new ScheduledEditUnresolvedException(words, EditUnresolvedSentence); }
        switch (result.Status)
        {
            case ScheduledCommandStatus.Done:
                await DroppedAsync(id, item.ChatId, at).ConfigureAwait(false);
                await TookAsync(id, item.ChatId, at).ConfigureAwait(false);
                // Taken back, but whether some of it went first can't be told: the words come back as a copy, never as the whole message none of which went (owner, 2026-12-01, #285).
                // Its files with them: the server holds nothing of it now, so this PC's are their only copy (review).
                if (result is { Item: null, WordsLost: true }) throw new ScheduledEditUnresolvedException(words, PartlySentCopySentence, filesBack: true);
                return result.Item?.Item ?? words;
            // The words travel in the exception, which is thrown at once; the stand-in has nothing more to ask.
            case ScheduledCommandStatus.Retired:
                await DroppedAsync(id, item.ChatId, at).ConfigureAwait(false);
                throw new ScheduledEditUnresolvedException(words, GoneCopySentence);
            default: return null;
        }
    }

    // Send now on a stand-in the server never confirmed: the create again, then the message is sent now, as any Send now is.
    private async Task<bool> SendStandInAsync(string id, ScheduledSend item, ProfileEpoch at)
    {
        if (!TryStand(id, at, out var stand)) return false;
        var (row, retired) = await AskAgainAsync(stand, "send").ConfigureAwait(false);
        if (row is null)
        {
            // Not made, and the id has gone from the server or was refused: the words are the person's again, as a message not sent that cannot be sent from here.
            if (retired) await DroppedAsync(id, item.ChatId, at).ConfigureAwait(false);
            return false;
        }
        await profile.FollowAsync().ConfigureAwait(false);
        Shown? shown;
        lock (gate)
        {
            shown = For(at);
            shown?.Placeholders.Remove(id);
            shown?.Kept[row.Item.Id] = (row, clock.GetUtcNow() + Bridge);
        }
        if (shown is not null)
        {
            RedrawAt(shown, item.ChatId, clock.GetUtcNow() + Bridge);
            await ForgetQuietAsync(at, id).ConfigureAwait(false);
            Raise(item.ChatId);
        }
        // The profile changed meanwhile: the message is the earlier profile's (made once, under its operation id), and nothing more is asked for it.
        else return false;
        return await SendNowMadeAsync(row, item.ChatId, at).ConfigureAwait(false) == true;
    }

    // The Send now that follows a create of this press's, under the epoch the press was made under. Null when it was not asked: the profile changed, or no current
    // rev is known (the message then waits on the server, drawn, for the next press).
    private async Task<bool?> SendNowMadeAsync(HostedScheduledRow row, string chatId, ProfileEpoch at)
    {
        // The profile read again after the rev is found: the replica read that finds it can wait on the disk after its own reading.
        if (await AtCurrentRevAsync(row).ConfigureAwait(false) is not { } made || !await at.StillAsync().ConfigureAwait(false)) return null;
        var sent = await CommandAsync(() => link.SendNowAsync(made.Item.Id, made.Rev), made.Item.Id, chatId).ConfigureAwait(false);
        return sent.Status == ScheduledCommandStatus.Done;
    }

    // A create's answer names rev 0 when the server kept the message and could not read its rev back, and the server reads no command at rev 0 as a Send now: the
    // replica's rev is taken instead, read again once if the replica does not hold the row yet, and only for the row as it was made (still waiting, at the same time
    // and attempt), never a later one another device changed meanwhile. Null when there is none: the row is not commanded.
    private async Task<HostedScheduledRow?> AtCurrentRevAsync(HostedScheduledRow row)
    {
        if (row.Rev > 0) return row;
        HostedScheduledRow? Held()
        {
            lock (gate)
                return Now().Replica.FirstOrDefault(found => found.Item.Id == row.Item.Id && found.Rev > 0
                    && found.Item is { State: ScheduledSendState.Waiting } held && held.Due == row.Item.Due && held.Attempt == row.Item.Attempt);
        }
        if (Held() is { } current) return current;
        await RefreshQuietAsync().ConfigureAwait(false);
        return Held();
    }

    /// <summary>
    /// Makes a message this PC kept for an older server on the server, and sends it now: a new operation, named for the message so asking again makes it once. It is made for a time
    /// long after anything, so that if the Send now that follows does not land it waits there for the person rather than going by itself. <paramref name="local"/> is fenced already (ScheduledSends).
    /// <paramref name="at"/> is the epoch the press was made under, read before the fence: once the profile has changed, nothing more is asked of the server.
    /// <paramref name="removeLocal"/> takes the PC's own copy away once the server has the message, and never throws: a copy it could not remove goes at the next
    /// settle, and the Send now goes on.
    /// </summary>
    public async Task<bool> SendMovedAsync(ScheduledSend local, ProfileEpoch at, Func<Task> removeLocal)
    {
        var operationId = "moved:" + local.Id;
        if (!Loaded) await RefreshAsync().ConfigureAwait(false);
        // Read after the replica is: a change of profile during the fence or that read asks nothing of the server under the new one.
        if (!await at.StillAsync().ConfigureAwait(false)) return false;
        HostedScheduledRow? row = null;
        // Looked up in what is drawn for the epoch it was checked for: a change of profile on another thread since draws another, and a miss must not become a create
        // under the new one. What is left is the instant between this and the link's own reading of the credential for the command (#146, accepted residual risks).
        lock (gate) { if (For(at) is not { } shown) return false; if (shown.Replica.FirstOrDefault(found => found.Item.Id == MovedId(local)) is { } held) row = held; }
        if (row is null)
        {
            var created = await link.CreateAsync(local.ChatId, local.Text, local.CreatedAt.AddYears(10), local.ReplyToId, local.ReplyPreview, operationId).ConfigureAwait(false);
            // The profile changed meanwhile: the PC's copy is the earlier profile's, not this one's to remove, and nothing more is asked for it.
            if (!await at.StillAsync()) return false;
            // The server has already finished with this message (it was sent, cancelled or taken back from another device): the PC's copy has nothing left to be, and goes.
            if (created.Status == ScheduledCommandStatus.Retired) { await removeLocal().ConfigureAwait(false); Raise(local.ChatId); return false; }
            if (created is not { Status: ScheduledCommandStatus.Done, Item: { } made }) return false;
            row = made;
            Shown? shown;
            lock (gate) { shown = For(at); shown?.Kept[made.Item.Id] = (made, clock.GetUtcNow() + Bridge); }
            if (shown is not null) RedrawAt(shown, local.ChatId, clock.GetUtcNow() + Bridge);
        }
        if (!at.IsCurrent) return false;
        await removeLocal().ConfigureAwait(false);
        Raise(local.ChatId);
        // The removal can wait on the disk: under a profile changed meanwhile nothing more is asked, and the message waits on the server for the profile it was made for.
        if (!await at.StillAsync().ConfigureAwait(false)) return false;
        try
        {
            if (await SendNowMadeAsync(row, local.ChatId, at).ConfigureAwait(false) is { } sent) return sent;
            // Not asked: the profile changed, or no current rev is known. Made and kept by the server all the same, as below.
            if (!at.IsCurrent) return false;
        }
        // Made and kept by the server, not yet sent: it is a scheduled message there, and the person can send it from its row.
        catch (Exception failure) when (failure is IOException or InvalidOperationException) { }
        log?.Invoke($"scheduled-send hosted moved outcome=made_not_sent id={ScheduledSendEngine.Tag(local.Id)} chat={ScheduledSendEngine.Tag(local.ChatId)}");
        return true;
    }

    /// <summary>The id the server gives the message <see cref="SendMovedAsync"/> makes for <paramref name="local"/>.</summary>
    public static string MovedId(ScheduledSend local) => MovedPrefix + local.Id;

    /// <summary>The PC's id of the message whose moved id this is; null when it is not one.</summary>
    public static string? LocalIdOfMoved(string id) => id.StartsWith(MovedPrefix, StringComparison.Ordinal) ? id[MovedPrefix.Length..] : null;

    private const string MovedPrefix = ScheduledIdPrefix + "moved:";

    /// <summary>The start of every id a server makes for a message (<c>ScheduledIds.Prefix</c> of the protocol, which this library cannot see).</summary>
    public const string ScheduledIdPrefix = "host:scheduled:";

    // A conflict or a row already sending is no failure: the replica is read again and the row drawn as it is. Any other failure goes to the caller as it came.
    private async Task<ScheduledCommandResult> CommandAsync(Func<Task<ScheduledCommandResult>> run, string id, string chatId)
    {
        ScheduledCommandResult result;
        try { result = await run().ConfigureAwait(false); }
        catch (Exception)
        {
            // Whatever happened to the command, the replica is what the row looks like now.
            await RefreshQuietAsync().ConfigureAwait(false);
            throw;
        }
        if (result.Status != ScheduledCommandStatus.Done)
        {
            log?.Invoke($"scheduled-send hosted command outcome={(result.Status == ScheduledCommandStatus.Conflict ? "conflict" : "already_sending")} id={ScheduledSendEngine.Tag(id)} chat={ScheduledSendEngine.Tag(chatId)}");
            await RefreshQuietAsync().ConfigureAwait(false);
        }
        return result;
    }

    private async Task TookAsync(string id, string chatId, ProfileEpoch at)
    {
        await profile.FollowAsync().ConfigureAwait(false);
        Shown? shown;
        lock (gate) { shown = For(at); if (shown is null) return; shown.Taken[id] = clock.GetUtcNow() + Bridge; shown.Kept.Remove(id); }
        RedrawAt(shown, chatId, clock.GetUtcNow() + Bridge);
        Raise(chatId);
    }

    /// <summary>
    /// Removes every message this predicate names that is not already sending (a Google reset), under <paramref name="at"/>; each is a command, and one that cannot be
    /// made is left.
    /// </summary>
    public async Task<int> ForgetAsync(ProfileEpoch at, Func<string, bool> chat)
    {
        if (!Loaded) await RefreshAsync().ConfigureAwait(false);
        var gone = 0;
        foreach (var item in Rows().Where(row => row.State != ScheduledSendState.Sending && chat(row.ChatId)).ToArray())
        {
            try { if (await CancelAsync(at, item.Id).ConfigureAwait(false)) gone++; }
            catch (Exception) { /* left where it is; the reset says how many went */ }
        }
        return gone;
    }
}
