using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>What a server needs to fire its clients' scheduled sends itself.</summary>
/// <param name="Clock">The time the schedule runs by (the harness moves it by hand).</param>
/// <param name="Custody">
/// Whether this server holds the schedule. Null, as every server gives it: a server's is always its own, the only one
/// that fires. The engine refuses to fire, hold or write without it.
/// </param>
/// <param name="Files">Where the schedule keeps its messages' photos and files (protocol 37): the two servers give
/// their own, beside their protected data. Null keeps none, and a create that names files is refused.</param>
internal sealed record ServerScheduled(TimeProvider? Clock = null, Func<ValueTask<bool>>? Custody = null, MessageLink.Storage.ScheduledFileStore? Files = null);

/// <summary>
/// What a server needs to keep photos and files on its schedule (protocol 37): where they are kept, sealed, until their
/// message leaves the schedule; the uploads a create claims; and the service ports they are checked and sent through at
/// the time, as a send now goes.
/// </summary>
internal sealed record ScheduledFilePorts(MessageLink.Storage.ScheduledFileStore Store, UploadStore Uploads, IAttachmentBackend Attachments, IAttachmentBatchBackend? Batches);

/// <summary>
/// The server's scheduled sends: the server keeps the schedule, fires it with every client closed, and answers its
/// clients' four commands. It is the app's own <see cref="ScheduledSendEngine"/> over the host's ports, so a message
/// goes by the rules it goes by on a PC: within ten minutes of its time, once, and never when the account is not the
/// one it was written for.
/// </summary>
/// <remarks>
/// <para><b>Rows.</b> Each message is a row of the shared state, <c>scheduled:&lt;H(profile, id)&gt;</c>
/// (<see cref="SharedCategories.Scheduled"/>, host-owned), so every client's replica draws it and none can write it.
/// The engine saves each change as the rows of the messages it changed (<see cref="Rows"/>), in one commit. A command
/// is made against the rev of the row its client drew.</para>
/// <para><b>At most once.</b> The engine commits the row <c>Sending</c> with <c>attempt: n</c> before it calls the
/// outlet; the outlet then sends through the <see cref="OperationJournal"/> under the fixed id
/// <c>sched:&lt;id&gt;:&lt;n&gt;</c>. A server that dies after the row was committed finds it <c>Sending</c> at its
/// next start and records it as a send that may not have gone (a shared <c>refused:</c> row every client draws,
/// unknown, and never sent again); the journal, which flushed the operation as running before the provider was asked,
/// calls it <c>outcome_unknown</c> to <c>ops.status</c>. A Send now of a message that was refused is attempt
/// <c>n + 1</c>, another id. Nothing here asks twice.</para>
/// <para><b>One at a time.</b> The engine runs on one thread (<see cref="ServerSerialContext"/>), and each message's
/// commands run one after another: of two clients acting on one message the second finds its rev gone and is answered
/// <c>conflict</c>, and an edit, cancel or Send now of a message that is sending is answered
/// <c>already_sending</c>.</para>
/// <para>Logs carry fixed words, counts and one-way tags; never a message, a name or a number.</para>
/// </remarks>
internal sealed class ServerScheduledSends : IScheduledCommands, IDisposable
{
    // The rows are the server's, whatever the clients call a message: this prefix keeps a server's ids from ever
    // meeting a PC's (local:scheduled:...).
    public const string IdPrefix = ScheduledIds.Prefix;
    /// <summary>The id a send is made under at the provider's door: the message and the attempt, so no attempt is ever
    /// sent under another's id.</summary>
    public static string OperationId(string id, int attempt) => $"sched:{id}:{attempt}";
    /// <summary>A scheduled message as its row holds it, in System.Text.Json's default spelling, which every client
    /// reads it in (ScheduledServerLink): the support window holds the bytes.</summary>
    internal static byte[] RowValue(ScheduledSend item) => JsonSerializer.SerializeToUtf8Bytes(item);

    /// <summary>Whether a shared row's key is one of the schedule's (its category; the whole-list row an in-process app
    /// keeps is one too, and is no message).</summary>
    internal static bool IsRowKey(string key) => key.StartsWith(SharedCategories.Scheduled + ":", StringComparison.Ordinal);

    /// <summary>
    /// A scheduled message's row as a restore brings it back: held as not sent, never sent by the restored server by
    /// itself; null when the row is no message of the schedule, or is held already. A message still to come is held
    /// too: the backup cannot know it was cancelled since, which sent it anyway, or sent early, which sent it twice. It
    /// has no reason of its own, as a client of an older version must know any word a row holds, so the clients word no
    /// reason as this one (ScheduledSendRows.Describe).
    /// </summary>
    internal static byte[]? HeldByRestore(string key, byte[] value, DateTimeOffset now)
    {
        if (!IsRowKey(key)) return null;
        ScheduledSend? item;
        try { item = JsonSerializer.Deserialize<ScheduledSend>(value); }
        catch (JsonException) { return null; }
        if (item is not { Id.Length: > 0, ChatId.Length: > 0 } || item.State is not (ScheduledSendState.Sending or ScheduledSendState.Waiting)) return null;
        var reason = item.State == ScheduledSendState.Sending || item.Due <= now ? ScheduledSendReason.Closed : ScheduledSendReason.None;
        return RowValue(item with { State = ScheduledSendState.NotSent, Reason = reason, SendingAt = null, Asking = null });
    }

    /// <summary>The places of the files a scheduled message's row still has to send, or null when the row is no message
    /// of the schedule or has none (a restore leaves out one whose files the backup does not hold).</summary>
    internal static IReadOnlyList<int>? FilePlacesOf(string key, byte[] value) =>
        IsRowKey(key) && Read(value) is { Files: not null } item ? [.. item.FilesLeft.Select(left => left.Place)] : null;

    /// <summary>The message id a scheduled row holds, or null.</summary>
    internal static string? IdOf(string key, byte[] value) => IsRowKey(key) ? Read(value)?.Id : null;

    private static ScheduledSend? Read(byte[] value)
    {
        try { return JsonSerializer.Deserialize<ScheduledSend>(value); }
        catch (JsonException) { return null; }
    }

    private readonly Rows rows;
    private readonly ScheduledFilePorts? files;
    private readonly ServerUnsettledSends unsettled;
    private readonly ScheduledSendEngine engine;
    private readonly IScheduledSendCustody custody;
    private readonly Outlet outlet;
    private readonly ServerSerialContext serial = new();
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stopping = new();
    private readonly Action<string> log;
    // One command at a time on a message. Only the serial thread touches it.
    private readonly Dictionary<string, Gate> gates = new(StringComparer.Ordinal);
    private sealed class Gate { public readonly SemaphoreSlim Lock = new(1, 1); public int Users; }

    /// <param name="store">The server's shared state: the rows are filed under the profile it files the server's rows
    /// under (its space key's once pinned), read when asked.</param>
    public ServerScheduledSends(SharedStateStore store, IMessageSender sender, IMessageActions actions,
        IChatReader chats, IServerIdentity? identity, OperationJournal journal, ServerUnsettledSends unsettled, ServerScheduled options, Action<string> log,
        ScheduledFilePorts? files = null)
    {
        this.log = log;
        this.files = files;
        var clock = options.Clock ?? TimeProvider.System;
        rows = new Rows(store, files?.Store, log);
        this.clock = clock;
        this.unsettled = unsettled;
        outlet = new Outlet(sender, actions, files, journal, unsettled, clock, serial, log);
        var conditions = new Conditions(sender, chats, identity);
        custody = new Custody(options.Custody);
        engine = new ScheduledSendEngine(rows, outlet, conditions, custody, clock, serial, log) { NumbersAttempts = true, KeepsRejected = true };
        engine.Held += Held;
        outlet.SaveProgress = engine.SaveProgressAsync;
        outlet.SameAccount = async item => !conditions.TracksAccounts || item.Scope is not { } expected || await conditions.AccountOfAsync(item.ChatId).ConfigureAwait(true) == expected;
        outlet.OtherAccount = async item => conditions.TracksAccounts && item.Scope is { } expected && await conditions.AccountOfAsync(item.ChatId).ConfigureAwait(true) is { } now && now != expected;
    }

    /// <summary>
    /// Loads the schedule and starts it (the engine's own start): a message found sending was left by a server that
    /// ended mid-send and becomes an interrupted send, never sent; one whose window passed while the server was down is
    /// held as not sent; the rest wait for their time.
    /// </summary>
    public Task StartAsync() => serial.Run(async () =>
    {
        await engine.StartAsync().ConfigureAwait(true);
        if (files is not null && !filesSettled) await SettleFilesAsync(files.Store).ConfigureAwait(true);
        return true;
    });

    // Once a run, after the first load: files a server left pending (kept, and stopped before their message's row was
    // committed, or before it was confirmed after) are confirmed when their message is in the schedule and removed when
    // it is not; those of a message that has gone for good (its id retired) are removed, as a removal that failed when
    // the message left leaves them. Files of a message in another profile's rows are neither, and a create on its way
    // is not looked at.
    private bool filesSettled;
    private readonly HashSet<string> creating = new(StringComparer.Ordinal);

    private async Task SettleFilesAsync(MessageLink.Storage.ScheduledFileStore store)
    {
        try
        {
            List<string> confirmed = [], gone = [];
            foreach (var (id, pending) in await store.HeldAsync().ConfigureAwait(true))
            {
                if (creating.Contains(id)) continue;
                // By the stored row, not the list: the list draws a cancel on its way, and an outlet's answer the store
                // has not kept yet.
                if (await rows.RevOfAsync(id).ConfigureAwait(true) > 0) { if (pending) confirmed.Add(id); }
                else if (pending || await rows.IsRetiredAsync(id).ConfigureAwait(true)) gone.Add(id);
            }
            await store.ConfirmAsync(confirmed).ConfigureAwait(true);
            await store.RemoveAsync(gone).ConfigureAwait(true);
            filesSettled = true;
            if (confirmed.Count + gone.Count > 0) log($"scheduled files settled confirmed={confirmed.Count} removed={gone.Count}");
        }
        // Tried again at the next start of a command; nothing is sent or lost meanwhile, as a message's files are read
        // only when it goes.
        catch (Exception failure) { log($"scheduled files settle failed error={failure.GetType().Name}"); }
    }

    /// <summary>
    /// <see cref="StartAsync"/> until it has loaded: a start that fails (the key or the store could not be read yet) is
    /// tried again after 5 seconds, then 10, 20, 40 and every minute, until it holds or the schedule is disposed. Left
    /// to one try, a server whose first read failed would run the whole of its life with a schedule that was never
    /// loaded and an alarm that never rang. Each try is the same load, which carries a message found sending again from
    /// the row that still says so.
    /// </summary>
    public async Task StartWithRetryAsync()
    {
        var wait = TimeSpan.FromSeconds(5);
        while (!stopping.IsCancellationRequested)
        {
            try { await StartAsync().ConfigureAwait(false); return; }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception failure) { log($"scheduled start failed error={failure.GetType().Name} retry_s={(int)wait.TotalSeconds}"); }
            try { await Task.Delay(wait, clock, stopping.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            wait = TimeSpan.FromSeconds(Math.Min(60, wait.TotalSeconds * 2));
        }
    }

    // Held before anyone was listening, as the commonest hold comes at the start: the server was off at the time. Only
    // those from the last hour are told, so that pushes turned on days later don't announce old news.
    private static readonly TimeSpan HeldTellable = TimeSpan.FromHours(1);
    private readonly object heldLock = new();
    private readonly List<(string ChatId, DateTimeOffset At)> heldUntold = [];
    private Action<string>? heldListener;

    /// <summary>Who to tell of a message held as not sent, by its conversation. Given once; what was held just before
    /// it is told at once.</summary>
    public void OnHeld(Action<string> listener)
    {
        string[] told;
        lock (heldLock)
        {
            heldListener = listener;
            var now = clock.GetUtcNow();
            told = [.. heldUntold.Where(held => now - held.At < HeldTellable).Select(held => held.ChatId)];
            heldUntold.Clear();
        }
        foreach (var chatId in told) listener(chatId);
    }

    private void Held(ScheduledSend item)
    {
        Action<string>? listener;
        lock (heldLock)
        {
            listener = heldListener;
            if (listener is null) heldUntold.Add((item.ChatId, clock.GetUtcNow()));
        }
        listener?.Invoke(item.ChatId);
    }

    /// <summary>The messages the schedule holds, for the harness and the diagnostics' count (read on the schedule's own
    /// thread, which owns the list).</summary>
    public Task<int> CountAsync() => serial.Run(() => Task.FromResult(engine.All.Count));

    /// <summary>
    /// An account was signed out, removed from the server, or Google's local data was reset
    /// (<c>ProtocolServices.AccountEnded</c>): its scheduled messages go with their files, as its conversations' copies
    /// do; left, they could never be sent. One already sending finishes as it would. Never waits; the task ends when
    /// they have gone, for a Voice sign-out that lets no sign-in of the number in before then. It never fails.
    /// </summary>
    public Task Ended(string account, string? key, DateTimeOffset? createdBefore = null)
    {
        var prefixes = ServiceTags.EndedPrefixes(account, key);
        if (prefixes.Count == 0) return Task.CompletedTask;
        bool Owned(string chatId) => prefixes.Any(prefix => ServiceTags.EndedOwns(prefix, chatId));
        return Task.Run(async () =>
        {
            try
            {
                var gone = await serial.Run(() => engine.ForgetAsync(Owned, createdBefore), stopping.Token).ConfigureAwait(false);
                log($"scheduled account ended removed={gone}");
            }
            catch (Exception failure) when (!stopping.IsCancellationRequested) { log($"scheduled account ended remove failed error={failure.GetType().Name}"); }
            catch (Exception) { }
        });
    }

    /// <summary>Now on the schedule's clock, which stamps a message's <see cref="ScheduledSend.CreatedAt"/>.</summary>
    public DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>The latest pass of the schedule's alarm; the harness awaits it after moving the clock.</summary>
    public Task Idle => engine.Idle;

    // ---- The four commands ----

    public Task<ScheduledAnswer> CreateAsync(ScheduledCreateParams request, CancellationToken cancellationToken = default) => serial.Run(async () =>
    {
        // Made from the client's operation id: a lost answer is looked for in the replica by this id, and the same
        // operation never makes a second message.
        var id = IdPrefix + request.ClientOpId;
        // Under the message's gate, so that nothing that ends a message with this id (a cancel, a take-back, a discard)
        // runs between the looks below and the making of the message. The sending of a message that ends it is not
        // under the gate; the store's own commit looks at the retired ids once more (ScheduledIdRetiredException).
        return await WithGateAsync(id, async () =>
        {
            // Loaded before anything is asked of the retired ids: a load settles the rows an earlier server left
            // sending, and retires them.
            try { await engine.StartAsync().ConfigureAwait(true); }
            catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or IOException) { return Refused("scheduled create", failure); }
            // An id whose message has gone (cancelled, taken back, sent, interrupted) is not made again, whether or not
            // the journal still remembers its create: two sends under one id, with the attempt count starting over, is
            // what that would be. The answer says so, so the client does not offer it again.
            if (await rows.IsRetiredAsync(id).ConfigureAwait(true)) return Gone("scheduled create");
            // Its files are kept (pending) before its row is made, so no row ever names a file the server does not
            // hold; a message already made keeps the ones it has.
            IReadOnlyList<ScheduledFile>? kept = null;
            if (request.Files is { Count: > 0 } asked && engine.Find(id) is null)
            {
                creating.Add(id);
                (ScheduledAnswer? Refusal, IReadOnlyList<ScheduledFile>? Files) answer;
                try { answer = await KeepFilesAsync(id, request.ChatId, asked).ConfigureAwait(true); }
                catch { creating.Remove(id); throw; }
                var (refusal, described) = answer;
                if (refusal is not null) { creating.Remove(id); return refusal; }
                kept = described;
            }
            try { await engine.ScheduleAsync(request.ChatId, request.Text ?? "", request.Due, request.ReplyToId, request.ReplyPreview, id, kept).ConfigureAwait(true); }
            catch (ScheduledIdRetiredException) { await DropFilesAsync(id, kept).ConfigureAwait(true); return Gone("scheduled create"); }
            // The engine's own sentences are written to be shown; a store that could not keep the message left nothing
            // behind.
            catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or IOException)
            {
                await DropFilesAsync(id, kept).ConfigureAwait(true);
                return Refused("scheduled create", failure);
            }
            finally { creating.Remove(id); }
            // Kept. Nothing after this may refuse it, or the person schedules it again and both send; a rev that cannot
            // be read now is 0, and the replica gives the client the real one.
            long rev;
            try { rev = await rows.RevOfAsync(id).ConfigureAwait(true); }
            catch (Exception) { rev = 0; log("scheduled create rev unread"); }
            return new ScheduledAnswer(ScheduledStatuses.Done, id, rev);
        }).ConfigureAwait(true);
    }, cancellationToken);

    /// <summary>The sentence the user sees for a schedule whose files would pass
    /// <see cref="MessageLink.Storage.ScheduledFileStore.Capacity"/>.</summary>
    internal const string FilesFullSentence = "The server can't hold more files for later. Send or cancel a scheduled message with files first.";

    private ScheduledAnswer RefusedFiles(string reason, string sentence)
    {
        log($"scheduled create refused reason={reason}");
        return new ScheduledAnswer(ScheduledStatuses.Refused, Message: sentence);
    }

    // A create's files, claimed from the uploads and kept pending under the message's id, each checked as Send checks
    // it now: the composer's own limits (ten, 50 MB each or 100 MB to Hermes, 100 MB a set, a set of photos only) and
    // the service's file check, where it answers. A service that cannot be asked now is asked again when the message
    // goes. The claimed uploads are let go however this ends, so a refused create is uploaded again if it is asked
    // again.
    private async Task<(ScheduledAnswer? Refusal, IReadOnlyList<ScheduledFile>? Files)> KeepFilesAsync(string id, string chatId, IReadOnlyList<ScheduledUpload> asked)
    {
        if (files is null) return (RefusedFiles("files", "This server can't keep photos or files for later."), null);
        if (asked.Any(file => file?.Upload is not { UploadId.Length: > 0, FileName: not null, MimeType: not null, Length: >= 0 }))
            throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.InvalidRequest, "The request's params are missing or not valid."));
        var refs = asked.Select(file => file.Upload).ToArray();
        if (AttachmentBatchRules.Validate(chatId, 0, 0, 0, [.. refs.Select(upload => new AttachmentBatchItem(upload.MimeType, upload.Length))]) is { } limit)
            return (RefusedFiles("limit", limit), null);
        using var claim = files.Uploads.Claim(refs);
        // Reserved before anything is awaited: two creates of other messages run between each other's awaits, and each
        // must count the other's files.
        var total = refs.Sum(upload => upload.Length);
        if (await files.Store.UsedAsync().ConfigureAwait(true) + reservedFiles + total > files.Store.Capacity) return (RefusedFiles("full", FilesFullSentence), null);
        reservedFiles += total;
        try { return await ReadAndKeepAsync(id, chatId, asked, claim).ConfigureAwait(true); }
        finally { reservedFiles -= total; }
    }

    // The bytes of files being kept by creates still on their way, which the store does not count yet. Only the
    // schedule's thread touches it.
    private long reservedFiles;

    private async Task<(ScheduledAnswer? Refusal, IReadOnlyList<ScheduledFile>? Files)> ReadAndKeepAsync(string id, string chatId, IReadOnlyList<ScheduledUpload> asked, UploadStore.UploadClaim claim)
    {
        var refs = asked.Select(file => file.Upload).ToArray();
        var bytes = new List<byte[]>(refs.Length);
        for (var index = 0; index < refs.Length; index++)
        {
            var file = claim.FileAt(index);
            SendPermission? permission = null;
            try { permission = await files!.Attachments.GetFilePermissionAsync(chatId, file).ConfigureAwait(true); }
            catch (Exception) { /* Not answered now: asked again by the send itself. */ }
            if (permission is { Allowed: false, Pending: false })
                return (RefusedFiles("permission", string.IsNullOrWhiteSpace(permission.Reason) ? "This file can't be sent in this conversation." : permission.Reason), null);
            await using var source = await file.OpenRead(CancellationToken.None).ConfigureAwait(true);
            using var copy = new MemoryStream(checked((int)file.Length));
            await source.CopyToAsync(copy).ConfigureAwait(true);
            bytes.Add(copy.ToArray());
        }
        try { await files!.Store.PutAsync(id, bytes).ConfigureAwait(true); }
        catch (Exception failure)
        {
            log($"scheduled create refused reason=store error={failure.GetType().Name}");
            return (new ScheduledAnswer(ScheduledStatuses.Refused, Message: "Couldn't schedule this message: the server couldn't keep its files."), null);
        }
        return (null, [.. asked.Select(file => new ScheduledFile(file.Upload.FileName, file.Upload.MimeType, file.Upload.Length, file.Upload.IsVoiceNote, file.Upload.DurationSeconds,
            file.Width, file.Height))]);
    }

    // A create that kept files and then made no message: they go with it. A removal that fails leaves them pending,
    // which the next start removes.
    private async Task DropFilesAsync(string id, IReadOnlyList<ScheduledFile>? kept)
    {
        if (kept is null || files is null) return;
        try { await files.Store.RemoveAsync([id]).ConfigureAwait(true); }
        catch (Exception failure) { log($"scheduled files remove failed error={failure.GetType().Name}"); }
    }

    private ScheduledAnswer Refused(string what, Exception failure)
    {
        log($"{what} refused reason={(failure is IOException ? "store" : failure is ArgumentException ? "invalid" : "state")}");
        return new ScheduledAnswer(ScheduledStatuses.Refused, Message: Shown(failure));
    }

    // Only words written for a person cross to the client: the engine's refusals (an ArgumentException or
    // InvalidOperationException of its own) and a store it could not save to (ScheduledStoreException). Any other
    // failure's text (a path, a lock, a disposed object) stays here; the client says a refusal without words as "The
    // server could not do that."
    internal static string? Shown(Exception failure) =>
        failure.GetType() == typeof(ArgumentException) || failure.GetType() == typeof(InvalidOperationException) || failure is ScheduledStoreException ? failure.Message : null;

    private ScheduledAnswer NotNow(string reason)
    {
        log($"scheduled command outcome=refused reason={reason}");
        return new ScheduledAnswer(ScheduledStatuses.Refused, Message: "The server can't change this message right now. Try again in a moment.");
    }

    private ScheduledAnswer Gone(string what)
    {
        log($"{what} outcome=retired");
        return new ScheduledAnswer(ScheduledStatuses.Retired, Message: "That message has already gone from the server.");
    }

    public Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) =>
        request.IfRev == 0 ? DiscardAsync(request, TakeBack, cancellationToken) : CommandAsync(request, TakeBack, cancellationToken);

    public Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, ScheduledClientLimits limits, CancellationToken cancellationToken = default)
    {
        var act = Unless(limits, TakeBack, edit: true);
        return request.IfRev == 0 ? DiscardAsync(request, act, cancellationToken) : CommandAsync(request, act, cancellationToken);
    }

    public Task<ScheduledAnswer> CancelAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) =>
        request.IfRev == 0 ? DiscardAsync(request, CancelIt, cancellationToken) : CommandAsync(request, CancelIt, cancellationToken);

    // The dispatcher's limits for an older client (ScheduledClientLimits), looked at once the message is found under
    // its own gate: a look before the gate could miss a message a cancel had taken out while its save was pending, and
    // that a failed save then put back. An edit of a message with files by a client that cannot hold them would lose
    // them, so it is refused; its Send now sends them all the same.
    private Func<ScheduledSend, Task<ScheduledAnswer>> Unless(ScheduledClientLimits limits, Func<ScheduledSend, Task<ScheduledAnswer>> act, bool edit) => item =>
    {
        var refusal = limits.RefusesChat(item.ChatId) ? limits.ChatRefusal
            : edit && limits.RefusesFiles && item.FilesLeft.Any() ? ScheduledClientLimits.FilesRefusal : null;
        if (refusal is null) return act(item);
        log("scheduled command outcome=refused reason=client");
        return Task.FromResult(new ScheduledAnswer(ScheduledStatuses.Refused, Message: refusal));
    };

    private async Task<ScheduledAnswer> TakeBack(ScheduledSend item)
    {
        if (await engine.TakeForEditAsync(item.Id).ConfigureAwait(true) is not { } taken) return Sending();
        // What is still to go: the words unless they went, and the files that did not, by their place (the client read
        // them before it asked).
        var left = taken.Files is null ? null : (IReadOnlyList<ScheduledPlacedFile>)[.. taken.FilesLeft.Select(file => new ScheduledPlacedFile(file.Place, file.File))];
        return new ScheduledAnswer(ScheduledStatuses.Done, item.Id, 0, Text: new ScheduledText(taken.ChatId, taken.TextLeft, taken.Due, taken.ReplyToId, taken.ReplyPreview, left));
    }

    private async Task<ScheduledAnswer> CancelIt(ScheduledSend item) =>
        await engine.CancelAsync(item.Id).ConfigureAwait(true) ? new ScheduledAnswer(ScheduledStatuses.Done, item.Id) : Sending();

    /// <summary>
    /// A cancel or an edit that names no rev (<c>IfRev</c> 0), because the client never saw the row: it holds a
    /// stand-in for a create whose outcome it could not tell. The message is taken away if the server made it; if it
    /// never did, its id is retired, so that the create, whether lost on the way or asked again by anything, can never
    /// make it. Nothing here makes a message, so nothing can be sent by it. An id already gone is answered
    /// <c>retired</c>: what became of that message is not this command's to say.
    /// </summary>
    private Task<ScheduledAnswer> DiscardAsync(ScheduledCommandParams request, Func<ScheduledSend, Task<ScheduledAnswer>> act, CancellationToken cancellationToken) => serial.Run(() =>
        WithGateAsync(request.Id, async () =>
        {
            if (!request.Id.StartsWith(IdPrefix, StringComparison.Ordinal))
            {
                log("scheduled command outcome=conflict");
                return new ScheduledAnswer(ScheduledStatuses.Conflict);
            }
            try
            {
                // Closing an id says "no such message here". That is only true of a server that holds the schedule and
                // can tell whose it is: with no key (signed out) the engine loads nothing and a row that exists under
                // the profile it had would be reloaded, and sent, when that profile returns; and a schedule that is not
                // this server's to change is left alone.
                if (!await custody.IsLocalAsync().ConfigureAwait(true)) return NotNow("custody");
                await engine.StartAsync().ConfigureAwait(true);
                if (await rows.ProfileAsync().ConfigureAwait(true) is null) return NotNow("profile");
                if (engine.Find(request.Id) is { } item)
                {
                    if (item.State == ScheduledSendState.Sending)
                    {
                        log("scheduled command outcome=already_sending");
                        return Sending();
                    }
                    return await act(item).ConfigureAwait(true);
                }
                if (await rows.IsRetiredAsync(request.Id).ConfigureAwait(true)) return Gone("scheduled command");
                await rows.RetireAsync(request.Id).ConfigureAwait(true);
                log("scheduled command outcome=discarded_unmade");
                return new ScheduledAnswer(ScheduledStatuses.Done, request.Id);
            }
            catch (Exception failure) when (failure is InvalidOperationException or IOException)
            {
                log("scheduled command outcome=refused reason=store");
                return new ScheduledAnswer(ScheduledStatuses.Refused, Message: Shown(failure));
            }
        }), cancellationToken);

    public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => CommandAsync(request, SendItNow, cancellationToken);

    public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, ScheduledClientLimits limits, CancellationToken cancellationToken = default) =>
        CommandAsync(request, Unless(limits, SendItNow, edit: false), cancellationToken);

    private async Task<ScheduledAnswer> SendItNow(ScheduledSend item)
    {
        if (!await engine.SendNowAsync(item.Id).ConfigureAwait(true)) return Sending();
        // Sent now. Nothing after this may refuse it, or the person presses Send now again on a message that went; a
        // rev that cannot be read now is 0, as a create's.
        long rev;
        try { rev = await rows.RevOfAsync(item.Id).ConfigureAwait(true); }
        catch (Exception) { rev = 0; log("scheduled send_now rev unread"); }
        return new ScheduledAnswer(ScheduledStatuses.Done, item.Id, rev);
    }

    /// <summary>
    /// Removes the shared record of a send that may not have gone (<c>refused:</c>), for every client. It sends and
    /// asks nothing: the send is never made again whatever the person does with its record. One already gone is done
    /// (the journal answers a repeat, and two clients dismissing at once both succeed).
    /// </summary>
    public Task<Done> DismissAsync(RefusedDismissParams request, CancellationToken cancellationToken = default) => serial.Run(async () =>
    {
        if (request.OperationId is not { Length: > 0 and <= 300 }) throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.InvalidRequest, "The request's params are missing or not valid."));
        await unsettled.DismissAsync(request.OperationId).ConfigureAwait(true);
        log("scheduled unsettled dismissed");
        return new Done();
    }, cancellationToken);

    /// <summary>A file of a message in the schedule, by its place; null once the message has gone, or for a place it
    /// has none at.</summary>
    public async Task<byte[]?> ReadFileAsync(string messageId, int place, CancellationToken cancellationToken = default)
    {
        if (files is null) return null;
        // The list is the schedule thread's; the bytes are read off it.
        var holds = await serial.Run(() => Task.FromResult(engine.Find(messageId) is { Files: { } kept } && place >= 0 && place < kept.Count), cancellationToken).ConfigureAwait(false);
        return holds ? await files.Store.ReadAsync(messageId, place, cancellationToken).ConfigureAwait(false) : null;
    }

    private static ScheduledAnswer Sending() => new(ScheduledStatuses.AlreadySending);

    // One command at a time on a message, then its rev held against the one the client drew. Whichever command comes
    // second finds the rev moved (or the row gone) and nothing is done: that is a conflict, not a failure. A message
    // that is sending cannot be changed whatever rev is named: the engine answers false for it, which is
    // `already_sending`, and the alarm that makes a waiting message sending runs on this same thread, so no step
    // between the check and the engine's own can be passed by it unseen (the engine re-reads the message itself).
    private Task<ScheduledAnswer> CommandAsync(ScheduledCommandParams request, Func<ScheduledSend, Task<ScheduledAnswer>> act, CancellationToken cancellationToken) => serial.Run(() =>
        WithGateAsync(request.Id, async () =>
        {
            var rev = await rows.RevOfAsync(request.Id).ConfigureAwait(true);
            if (rev == 0 || rev != request.IfRev || engine.Find(request.Id) is not { } item)
            {
                log("scheduled command outcome=conflict");
                return new ScheduledAnswer(ScheduledStatuses.Conflict);
            }
            if (item.State == ScheduledSendState.Sending)
            {
                log("scheduled command outcome=already_sending");
                return Sending();
            }
            try { return await act(item).ConfigureAwait(true); }
            // A removal the store could not keep: the engine put the message back as it was, so nothing was done.
            catch (IOException failure)
            {
                log("scheduled command outcome=refused reason=store");
                return new ScheduledAnswer(ScheduledStatuses.Refused, Message: Shown(failure));
            }
        }), cancellationToken);

    // One thing at a time on a message id, create included. Only the serial thread calls it.
    private async Task<T> WithGateAsync<T>(string id, Func<Task<T>> run)
    {
        if (!gates.TryGetValue(id, out var gate)) gates[id] = gate = new Gate();
        gate.Users++;
        await gate.Lock.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try { return await run().ConfigureAwait(true); }
        finally
        {
            gate.Lock.Release();
            if (--gate.Users == 0) gates.Remove(id);
        }
    }

    public void Dispose()
    {
        stopping.Cancel();
        engine.Dispose();
        outlet.Dispose();
        serial.Dispose();
    }

    // ---- The schedule's rows ----

    /// <summary>
    /// The engine's store over the shared state: each message is its row, and each change the engine makes is written
    /// as those rows (a message made or put is a write, one removed a delete), in one commit, so the clients' replicas
    /// hear one change however many messages it touched. Only the rows that belong to the server's profile are its: a
    /// row of another profile in the space is neither read nor deleted.
    /// </summary>
    /// <remarks>A message's files (protocol 37) follow its row: confirmed in the files' store once the commit that
    /// makes the row is kept, and removed once the commit that removes it is. A store that fails either leaves them for
    /// the next start to settle (SettleFilesAsync); the row is what counts.</remarks>
    private sealed class Rows(SharedStateStore store, MessageLink.Storage.ScheduledFileStore? files, Action<string> log) : IScheduledSendStore
    {
        // The whole-list row the in-process app keeps (scheduled:<H(profile, "all")>) is an array, not a message: not
        // one of these.
        private readonly SharedSpaceView<ScheduledSend> scheduled =
            store.View<ScheduledSend>(SharedCategories.Scheduled, item => item is { Id.Length: > 0, ChatId.Length: > 0 } ? item.Id : null, RowValue);

        public async Task<string?> ProfileAsync() => (await scheduled.FiledAsync().ConfigureAwait(false))?.Profile;

        public async Task<ScheduledSend[]?> ReadAsync(string profile) => [.. (await scheduled.Under(profile).RowsAsync().ConfigureAwait(false)).Select(row => row.Value)];

        public async Task ApplyAsync(string profile, IReadOnlyList<ScheduledRowChange> changes)
        {
            // A message that leaves the schedule is retired in the same commit that removes its row: its id is never
            // made again, whatever the journal remembers.
            var retired = changes.Where(change => change.After is null).Select(change => change.Id).ToList();
            // A message being made: the same commit looks at the retired ids, so a message that went (cancelled, sent,
            // interrupted) can never be made again by a create that checked a moment too early.
            var made = changes.Where(change => change.Makes).Select(change => change.Id).ToList();
            // One change is one commit, however many messages it touches: one that stopped halfway would leave rows the
            // engine does not hold (a reset that removed half a conversation's messages), and the clients would draw
            // the half. The first row kept in a space pins its key. And a message is made only where no live row holds
            // its id: one the engine owes a removal to (its answer not kept yet) is never made again over it as
            // waiting.
            IReadOnlyList<long?>? fresh = made.Count == 0 ? null : [.. changes.Select(change => change.Makes ? 0L : (long?)null)];
            try { await scheduled.Under(profile).WriteAsync([.. changes.Select(change => (change.Id, change.After))], pin: true, retire: retired, makes: made, ifRevs: fresh).ConfigureAwait(false); }
            catch (RetiredIdException failure) { throw new ScheduledIdRetiredException(failure.Message, failure.Ids); }
            catch (SharedRowMovedException) { throw new ScheduledIdRetiredException("That message has already gone from the server.", made); }
            if (files is null) return;
            try
            {
                await files.ConfirmAsync([.. changes.Where(change => change.Makes && change.After?.Files is not null).Select(change => change.Id)]).ConfigureAwait(false);
                await files.RemoveAsync(retired).ConfigureAwait(false);
            }
            catch (Exception failure) { log($"scheduled files follow failed error={failure.GetType().Name}"); }
        }

        public Task<bool> IsRetiredAsync(string id) => store.IsRetiredAsync(id);
        public Task RetireAsync(string id) => store.RetireAsync([id]);

        /// <summary>The rev of the message's row, or 0 when it has none.</summary>
        public async Task<long> RevOfAsync(string id) =>
            await scheduled.FiledAsync().ConfigureAwait(false) is { } filed ? await filed.RevAsync(id).ConfigureAwait(false) : 0;
    }

    // ---- Custody ----

    private sealed class Custody(Func<ValueTask<bool>>? held) : IScheduledSendCustody
    {
        public ValueTask<bool> IsLocalAsync() => held is null ? ValueTask.FromResult(true) : held();
    }

    // ---- What a due message is asked before it goes ----

    private sealed class Conditions(IMessageSender sender, IChatReader chats, IServerIdentity? identity) : IScheduledSendConditions
    {
        // The account a message was written from is checked where a conversation names none (Messenger's): the scope
        // the saved messages use.
        public bool TracksAccounts => identity is not null;

        public bool ExpectsAccount(string chatId) => chatId.StartsWith("messenger:", StringComparison.Ordinal);

        // As the app's: from the conversation as the server lists it, never a request to the service for the sake of
        // this. Not listed yet (null) is waited for.
        public async Task<string?> AccountOfAsync(string chatId)
        {
            if (identity is null || !chatId.StartsWith("messenger:", StringComparison.Ordinal)) return null;
            ChatSummary source;
            try { source = await chats.GetChatAsync(chatId).ConfigureAwait(false); }
            catch (Exception) { return null; }
            var scopes = (await identity.ReadAsync().ConfigureAwait(false)).SavedScopes;
            if (scopes.FirstOrDefault(scope => scope.AccountId == source.AccountId)?.Scope is not { } found) return null;
            // A row can outlive an account switch: Messenger rows name their own signed-in participant
            // (SavedMessageScopeAsync).
            if (source.Participants.FirstOrDefault(person => person.IsSelf == true) is { } self && found != "messenger:" + NotificationIdentity.Hash(self.Id)) return null;
            return found;
        }

        // The router's state where the sender is the whole history, which has none: read as connected, a service away
        // was asked for its permission all the same.
        public bool IsConnected(string chatId) => (sender as IProviderConnectionState ?? chats as IProviderConnectionState) is not { } connections || connections.IsConnected(chatId);

        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken) => sender.GetSendPermissionAsync(chatId, cancellationToken);
    }

    // ---- The send path ----

    /// <summary>
    /// What the engine hands a due message to. Not the app's outbox (that is an interface object): a send here goes
    /// straight to the provider through the server's journal under <see cref="OperationId"/>, and the message is the
    /// schedule's until the provider has it and its copy has come back.
    /// </summary>
    /// <remarks>
    /// An accepted send stays <c>Sending</c> in the schedule (drawn on every client as on its way) until the provider
    /// shows the message under the receipt's id, by the same lookups the app's outbox makes, a few seconds at most;
    /// then the row is removed with its receipt. A send the provider certainly refused is kept as not sent with its
    /// words (the engine's KeepsRejected). A send whose outcome is unknown is recorded the same way (a <c>refused:</c>
    /// row, dismissed by <c>outbox.dismiss</c>), and never made again.
    /// </remarks>
    private sealed class Outlet : IScheduledSendOutlet, IDisposable
    {
        private const int ConfirmAttempts = 4;
        private static readonly TimeSpan ConfirmStep = TimeSpan.FromSeconds(1.5);
        private readonly IMessageSender sender;
        private readonly IMessageActions actions;
        private readonly OperationJournal journal;
        private readonly ServerUnsettledSends unsettled;
        private readonly TimeProvider clock;
        private readonly ServerSerialContext serial;
        private readonly Action<string> log;
        private readonly CancellationTokenSource lifetime = new();
        private readonly Dictionary<string, OutgoingState> states = new(StringComparer.Ordinal);
        public event EventHandler<string>? Changed;

        private readonly ScheduledFilePorts? files;
        // How far a message sent in pieces has gone, while it is sent and until the engine asks (Left).
        private readonly Dictionary<string, ScheduledSend> reached = new(StringComparer.Ordinal);
        /// <summary>Saves how far a message sent in pieces has gone while it is still sending (the engine's
        /// SaveProgressAsync); set once the engine exists.</summary>
        public Func<ScheduledSend, Task<bool>>? SaveProgress { get; set; }
        /// <summary>Whether a message may still go from the account signed in now, asked before each piece after the
        /// first.</summary>
        public Func<ScheduledSend, Task<bool>>? SameAccount { get; set; }
        /// <summary>Whether another account than the message's is signed in now, for certain (null while it can't be
        /// told), asked once each piece's progress is saved.</summary>
        public Func<ScheduledSend, Task<bool>>? OtherAccount { get; set; }

        public Outlet(IMessageSender sender, IMessageActions actions, ScheduledFilePorts? files, OperationJournal journal, ServerUnsettledSends unsettled, TimeProvider clock,
            ServerSerialContext serial, Action<string> log)
        {
            this.sender = sender; this.actions = actions; this.files = files; this.journal = journal; this.unsettled = unsettled; this.clock = clock; this.serial = serial; this.log = log;
        }

        public OutgoingState? StateOf(string id) => states.TryGetValue(id, out var found) ? found : null;

        public async Task SendAsync(ScheduledSend item)
        {
            // Refused before anything is submitted, so the engine holds the message for the user: an attempt that was
            // not numbered cannot be given its own id.
            if (item.Attempt < 1) throw new InvalidOperationException("A scheduled send is made under a numbered attempt.");
            var id = OperationId(item.Id, item.Attempt);
            states[item.Id] = OutgoingState.Sending;
            log($"scheduled fire via=host id={ScheduledSendEngine.Tag(item.Id)} attempt={item.Attempt}");
            if (item.Files is not null) { await SendPiecesAsync(item).ConfigureAwait(true); return; }
            SendReceipt receipt;
            try { receipt = await SubmitAsync(item, id).ConfigureAwait(true); }
            catch (Exception failure)
            {
                // The same reading of the server's answer as a client's outbox makes: only what says plainly that
                // nothing was done is a refusal; anything else, a cancellation included, is unknown.
                var refused = IsRefusal(failure) || NotStarted(failure);
                // The provider did it and only what followed failed (SendException.Done): it went, so the row goes as
                // an accepted send does, and it is neither kept to be sent again nor recorded as one that may not have
                // gone.
                if (failure is ProtocolException { Error.Done: true })
                {
                    log($"scheduled fire outcome=done id={ScheduledSendEngine.Tag(item.Id)}");
                    Settle(item.Id, OutgoingState.Pending);
                    return;
                }
                log($"scheduled fire outcome={(refused ? "refused" : "unknown")} id={ScheduledSendEngine.Tag(item.Id)}");
                // Recorded as a row every client draws before the schedule lets go of the message. Should the record
                // not be kept, the message stays sending: a restart finds it so and carries it again, and nothing is
                // sent again meanwhile.
                if (!refused && !await CarryAsync(item, id).ConfigureAwait(true))
                {
                    log($"scheduled fire kept_sending id={ScheduledSendEngine.Tag(item.Id)}");
                    return;
                }
                Settle(item.Id, refused ? OutgoingState.Rejected : OutgoingState.Unknown);
                return;
            }
            await ConfirmAsync(receipt).ConfigureAwait(true);
            Settle(item.Id, OutgoingState.Pending);
        }

        // Accepted. The row stays as sending until the provider's copy is found under the receipt's id (or the lookups
        // run out): the shared event that carries it draws it on every client as on its way, and the echo that follows
        // is the message itself.
        private async Task ConfirmAsync(SendReceipt receipt)
        {
            for (var attempt = 0; attempt < ConfirmAttempts; attempt++)
            {
                if (attempt > 0)
                    try { await Task.Delay(ConfirmStep * attempt, clock, lifetime.Token).ConfigureAwait(true); }
                    catch (OperationCanceledException) { break; }
                try
                {
                    await sender.ResolveMessageAsync(receipt.ChatId, receipt.PendingMessageId, lifetime.Token).ConfigureAwait(true);
                    break;
                }
                // Not found yet, or not reachable now: accepted all the same, as the app's outbox treats it.
                catch (Exception) { }
            }
        }

        // Only what says plainly that nothing was done is a refusal, as a client's outbox reads the server's answer;
        // anything else, a cancellation included, is unknown.
        private static bool IsRefusal(Exception failure) =>
            failure is ProtocolException { Error: { } error } && ProtocolErrors.IsKnown(error.Code)
            && error.Code is not (ProtocolErrorCodes.Internal or ProtocolErrorCodes.OutcomeUnknown or ProtocolErrorCodes.Cancelled) && !error.OutcomeUnknown && !error.Done;

        // The journal's own "never made": its start could not be written (durableStart), or the server was stopping
        // before it was asked. Every attempt and piece has an id of its own, never asked twice, so it can only be this
        // one's, and the service was not asked: refused, as nothing went.
        private static bool NotStarted(Exception failure) => failure is ProtocolException { Error: { } error } && NeverMade(error);

        private static bool NeverMade(ProtocolError error) => error is { Code: ProtocolErrorCodes.Cancelled, OutcomeUnknown: false, Done: false };

        private enum Witness { Maybe, NeverAsked, Refused }

        // What the journal shows of this operation, read only from an entry the outlet started itself (durably): never
        // asked, when it ended as never made, or has no entry at all while it remembers every start since before the
        // save that preceded it (`saved`: the row's save as sending, or a piece's progress), which a restart, an old
        // journal or one pruned for room may not, nor a row saved later than now (a clock set back); refused, when the
        // service answered plainly that nothing was done.
        private Witness Witnessed(string operationId, DateTimeOffset? saved) => journal.LookupDurable(operationId) switch
        {
            { State: OpState.Failed, Error: { } error } when NeverMade(error) => Witness.NeverAsked,
            { State: OpState.Failed, Error: { } error } when IsRefusal(new ProtocolException(error)) => Witness.Refused,
            { State: OpState.Unknown } when saved is { } at && at > journal.RemembersFrom && at <= clock.GetUtcNow() => Witness.NeverAsked,
            _ => Witness.Maybe,
        };

        // A message a server that stopped left sending. Without files: its attempt was never asked or was refused, or
        // nothing is proven. With files: each piece's progress is saved before it is asked, naming the piece (Asking);
        // the one named is taken back if it never went, and a row that names none (saved as sending, stopped before the
        // first piece's save, or written by an earlier version) is judged by its first piece.
        public ScheduledUnasked? Unasked(ScheduledSend item)
        {
            if (item.Attempt < 1) return null;
            var (id, saved) = item.Files is null ? (OperationId(item.Id, item.Attempt), item.SendingAt)
                : item.Asking is { } named ? (PieceId(item.Id, item.Attempt, named.Number), named.At) : (PieceId(item.Id, item.Attempt, 0), item.SendingAt);
            var witness = Witnessed(id, saved);
            if (witness == Witness.Maybe) return null;
            var refused = witness == Witness.Refused;
            if (item.Files is null || item.Asking is not { } asking) return new(item, NothingAsked: true, refused);
            return new(item with { SentFiles = Math.Max(0, item.SentFiles - asking.Files), TextSent = item.TextSent && !asking.Words }, NothingAsked: asking.Number == 0, refused);
        }

        /// <summary>The id one piece of a message with files goes under: the message, the attempt and the piece, so no
        /// piece is ever sent under another's id.</summary>
        public static string PieceId(string id, int attempt, int piece) => $"sched:{id}:{attempt}:{piece}";

        public ScheduledSend? Left(ScheduledSend item)
        {
            if (!reached.Remove(item.Id, out var now)) return null;
            return now.FilesLeft.Any() || !string.IsNullOrWhiteSpace(now.TextLeft) ? now : null;
        }

        private sealed record PieceRequest(string Message, IReadOnlyList<int> Places, string? Caption);

        // The files left, in their places' order, as SendPlan takes them: a piece's file indexes are positions in this
        // list.
        private sealed record Held(IReadOnlyList<int> Places, IReadOnlyList<AttachmentFile> Files)
        {
            public List<int> PlacesOf(SendPiece piece) => [.. piece.Files.Select(index => Places[index])];
        }

        // As Send sends the same files and words now (SendPlan). The service is asked only where the plan uses its
        // answer; a question it can't answer falls back to what every service takes: the words on their own, the files
        // one by one. A caption too long goes as the words on their own, as there is nobody to ask to shorten it.
        private async Task<SendPlan> PlanAsync(ScheduledSend item, Held held)
        {
            var replies = item.ReplyToId is not null;
            AttachmentCaptionSupport? caption = null;
            var album = false;
            if (SendPlan.AsksCaption(held.Files.Count, item.TextLeft, replies))
                try { caption = await files!.Attachments.GetCaptionSupportAsync(item.ChatId, held.Files[0], lifetime.Token).ConfigureAwait(true); }
                catch (Exception failure) when (failure is not OperationCanceledException) { }
            if (SendPlan.AsksAlbum(held.Files.Count) && files!.Batches is { } batches)
                try { album = await batches.CanSendBatchAsync(item.ChatId, held.Files, lifetime.Token).ConfigureAwait(true); }
                catch (Exception failure) when (failure is not OperationCanceledException) { }
            return SendPlan.Make(held.Files, item.TextLeft, replies, caption, album);
        }

        // A message with files, piece by piece, each under its own id through the journal. Each piece that goes is
        // counted (reached) before the next is asked; one refused ends the send there, and one of unknown outcome is
        // recorded as a send that may not have gone and counted as gone, never sent again. Either way what is left is
        // the engine's to keep as not sent (Left). A message missing any of its files is refused before anything is
        // asked.
        private async Task SendPiecesAsync(ScheduledSend item)
        {
            reached[item.Id] = item;
            var places = new List<int>();
            var held = new List<AttachmentFile>();
            if (files is null) { Settle(item.Id, OutgoingState.Rejected); return; }
            foreach (var (place, file) in item.FilesLeft)
            {
                byte[]? bytes;
                try { bytes = await files.Store.ReadAsync(item.Id, place, lifetime.Token).ConfigureAwait(true); }
                catch (Exception) { bytes = null; }
                if (bytes is null)
                {
                    log($"scheduled fire outcome=refused reason=files id={ScheduledSendEngine.Tag(item.Id)}");
                    Settle(item.Id, OutgoingState.Rejected);
                    return;
                }
                places.Add(place);
                held.Add(new AttachmentFile(file.Name, file.MimeType, bytes.LongLength, _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)),
                    file.IsVoiceNote, file.DurationSeconds));
            }
            var left = new Held(places, held);
            IReadOnlyList<SendPiece> pieces;
            try { pieces = (await PlanAsync(item, left).ConfigureAwait(true)).Pieces; }
            catch (OperationCanceledException) { Settle(item.Id, OutgoingState.Rejected); return; }
            SendReceipt? last = null;
            for (var number = 0; number < pieces.Count; number++)
            {
                var piece = pieces[number];
                var id = PieceId(item.Id, item.Attempt, number);
                // Asked again before each later piece, as the engine asked before the first: a message scheduled from
                // one account never goes on from another signed in since.
                if (number > 0 && SameAccount is { } same && !await same(item).ConfigureAwait(true))
                {
                    log($"scheduled fire outcome=refused reason=account id={ScheduledSendEngine.Tag(item.Id)} piece={number}");
                    reached[item.Id] = reached[item.Id] with { Reason = ScheduledSendReason.Account };
                    Settle(item.Id, OutgoingState.Rejected);
                    return;
                }
                // Saved as gone before it is asked, so a server that stops while it is asked never sends it again, and
                // finds what follows it still to go; named, so one that stops before it is asked (the account check
                // below, the journal's start) finds it never went (Unasked) and still to go.
                var asking = new ScheduledPieceAsked(number, piece.Files.Count, piece.CarriesWords, clock.GetUtcNow());
                if (SaveProgress is { } save && !await save(Advance(reached[item.Id], piece) with { Asking = asking }).ConfigureAwait(true))
                {
                    log($"scheduled fire outcome=held reason=unsaved id={ScheduledSendEngine.Tag(item.Id)} piece={number}");
                    Settle(item.Id, OutgoingState.Rejected);
                    return;
                }
                // And once more after that save, the first piece too, for an account switched while it was written:
                // refused only on another account seen for certain, as the progress already counts this piece as gone
                // and the engine's correction (Left, what was reached) is one more save. No answer leaves the check
                // above standing.
                bool switched;
                try { switched = OtherAccount is { } other && await other(item).ConfigureAwait(true); }
                catch (Exception) { switched = false; }
                if (switched)
                {
                    log($"scheduled fire outcome=refused reason=account id={ScheduledSendEngine.Tag(item.Id)} piece={number}");
                    reached[item.Id] = reached[item.Id] with { Reason = ScheduledSendReason.Account };
                    Settle(item.Id, OutgoingState.Rejected);
                    return;
                }
                try { last = await SubmitPieceAsync(item, piece, left, id).ConfigureAwait(true); }
                catch (Exception failure)
                {
                    if (failure is ProtocolException { Error.Done: true })
                    {
                        // The provider has it and only what followed failed: it went.
                        reached[item.Id] = Advance(reached[item.Id], piece);
                        continue;
                    }
                    var refused = IsRefusal(failure) || NotStarted(failure);
                    log($"scheduled fire outcome={(refused ? "refused" : "unknown")} id={ScheduledSendEngine.Tag(item.Id)} piece={number} pieces={pieces.Count}");
                    if (!refused)
                    {
                        // As a whole message's: recorded before the schedule lets go of the piece, or the message stays
                        // sending, carried at the next start and never sent again.
                        if (!await CarryAsync(item, id).ConfigureAwait(true)) { log($"scheduled fire kept_sending id={ScheduledSendEngine.Tag(item.Id)}"); return; }
                        reached[item.Id] = Advance(reached[item.Id], piece);
                    }
                    Settle(item.Id, refused ? OutgoingState.Rejected : OutgoingState.Unknown);
                    return;
                }
                reached[item.Id] = Advance(reached[item.Id], piece);
            }
            reached.Remove(item.Id);
            if (last is not null) await ConfirmAsync(last).ConfigureAwait(true);
            Settle(item.Id, OutgoingState.Pending);
        }

        private static ScheduledSend Advance(ScheduledSend item, SendPiece piece) => item with
        {
            SentFiles = item.SentFiles + piece.Files.Count,
            TextSent = item.TextSent || piece.CarriesWords,
        };

        // One piece through the journal, as attachments.send, attachments.sendBatch or messages.send would be served
        // under its id; the fingerprint names what the piece is (the message, its places and words), so the same id can
        // never be asked for anything else.
        private async Task<SendReceipt> SubmitPieceAsync(ScheduledSend item, SendPiece piece, Held held, string id)
        {
            if (piece is SendPiece.Words) return await SubmitAsync(item with { Text = item.TextLeft }, id).ConfigureAwait(true);
            var caption = piece.CarriesWords ? item.TextLeft : null;
            var request = ProtocolJson.ToElement(new PieceRequest(item.Id, held.PlacesOf(piece), caption));
            Func<CancellationToken, Task<SendReceipt>> call;
            string method;
            if (piece is SendPiece.One one)
            {
                method = ProtocolMethods.AttachmentsSend;
                call = token => files!.Attachments.SendAsync(item.ChatId, held.Files[one.Item], token, caption);
            }
            else
            {
                method = ProtocolMethods.AttachmentsSendBatch;
                call = token => files!.Batches!.SendBatchAsync(item.ChatId, [.. piece.Files.Select(index => held.Files[index])], token);
            }
            var answer = await journal.ExecuteAsync(id, OperationJournal.Fingerprint(method, request),
                async token => JsonSerializer.SerializeToUtf8Bytes(await call(token).ConfigureAwait(false), ProtocolJson.Options), lifetime.Token, durableStart: true).ConfigureAwait(true);
            var receipt = JsonSerializer.Deserialize<SendReceipt>(answer, ProtocolJson.Options);
            if (receipt is null || receipt.ChatId != item.ChatId || string.IsNullOrWhiteSpace(receipt.PendingMessageId))
                throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.OutcomeUnknown, OperationJournal.UnknownSentence, OutcomeUnknown: true));
            return receipt;
        }

        // The send through the server's journal, as messages.send (or messages.reply) would be served: the same params
        // and fingerprint, one operation id for the attempt, so a repeat of the attempt answers the first outcome and a
        // server that died mid-send answers outcome_unknown.
        private async Task<SendReceipt> SubmitAsync(ScheduledSend item, string id)
        {
            JsonElement request;
            string method;
            Func<CancellationToken, Task<SendReceipt>> call;
            if (item.ReplyToId is { } replyTo)
            {
                method = ProtocolMethods.MessagesReply;
                request = ProtocolJson.ToElement(new ReplyParams(id, item.ChatId, replyTo, item.Text));
                call = token => actions.ReplyAsync(item.ChatId, replyTo, item.Text, token);
            }
            else
            {
                method = ProtocolMethods.MessagesSend;
                request = ProtocolJson.ToElement(new SendTextParams(id, item.ChatId, item.Text));
                call = token => sender.SendTextAsync(item.ChatId, item.Text, token);
            }
            var answer = await journal.ExecuteAsync(id, OperationJournal.Fingerprint(method, request),
                async token => JsonSerializer.SerializeToUtf8Bytes(await call(token).ConfigureAwait(false), ProtocolJson.Options), lifetime.Token, durableStart: true).ConfigureAwait(true);
            var receipt = JsonSerializer.Deserialize<SendReceipt>(answer, ProtocolJson.Options);
            if (receipt is null || receipt.ChatId != item.ChatId || string.IsNullOrWhiteSpace(receipt.PendingMessageId))
                throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.OutcomeUnknown, OperationJournal.UnknownSentence, OutcomeUnknown: true));
            return receipt;
        }

        // The engine reads the state when told, and reads it once: it is let go as soon as it has been told.
        private void Settle(string id, OutgoingState outcome)
        {
            states[id] = outcome;
            Changed?.Invoke(this, id);
            states.Remove(id);
        }

        // The engine hands the message itself (the overload below). The one that has only an id and a time cannot name
        // the attempt, so it is named by the message.
        public Task CarryInterruptedAsync(InterruptedSend send) => throw new NotSupportedException("A host carries an interrupted send with its message.");

        // A message found sending at the server's start: the attempt in its row is the one that was begun, so its
        // record has the operation id that attempt was sent under. Not kept, this throws: the row still says sending,
        // the load fails and is tried again, and the message is neither dropped nor sent.
        public async Task CarryInterruptedAsync(ScheduledSend item, InterruptedSend send)
        {
            await unsettled.RecordAsync(Record(item, OperationId(item.Id, Math.Max(1, item.Attempt)))).ConfigureAwait(false);
            log($"scheduled interrupted id={ScheduledSendEngine.Tag(send.LocalId)}");
        }

        // The record every client draws as "may not have sent": the attempt, the conversation, the words (the server's
        // to keep; no client draws them) and when it began.
        private SharedUnsettledSend Record(ScheduledSend item, string operationId) =>
            new(operationId, item.ChatId, item.Text, UnsettledStates.Unknown, item.SendingAt ?? item.Due, item.Id, clock.GetUtcNow());

        private async Task<bool> CarryAsync(ScheduledSend item, string operationId)
        {
            try { await unsettled.RecordAsync(Record(item, operationId)).ConfigureAwait(true); return true; }
            catch (Exception failure)
            {
                log($"scheduled unsettled record failed error={failure.GetType().Name}");
                return false;
            }
        }

        public void Dispose() => lifetime.Cancel();
    }
}
