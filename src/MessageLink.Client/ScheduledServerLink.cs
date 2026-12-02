using System.Text.Json;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// A client of a server schedules through this (<see cref="ScheduledSends"/>, the server's schedule): the server's
/// scheduled sends are rows of the replica (<c>scheduled:&lt;H(profile, id)&gt;</c>, host-written), and the four
/// changes are <c>scheduled.*</c> commands. Whether the server fires them is its protocol version
/// (<see cref="ProtocolVersion.ServerScheduled"/>): the replica's, which is the connection's while there is one and the
/// last heard otherwise.
/// </summary>
/// <remarks>
/// <para><b>Nothing here is ever asked twice.</b> A command is made once, under one operation id. If its connection
/// ended before the answer, the server's journal is asked what became of that id (<c>ops.status</c>), and what it says
/// is the answer; where it cannot say, the outcome is unknown and the caller is told so, and the replica, which the
/// server's own event keeps, shows what is true. No command queues for a connection: with none it fails at once, as a
/// send does.</para>
/// <para>Logs carry fixed words only.</para>
/// </remarks>
internal sealed class ScheduledServerLink : IScheduledServer, IDisposable
{
    // A row counts only under the key its own id gives it under this profile: the in-process schedule's whole-list row,
    // the in-process app's own record of unsettled sends (refused:<H(profile, "unsettled")>, a list) and another
    // profile's rows are not this server's for this client.
    private static readonly ReplicaCategory<ScheduledSend> Scheduled = ReplicaCategory<ScheduledSend>.Shared(SharedCategories.Scheduled, Read, item => item.Id);
    private static readonly ReplicaCategory<SharedUnsettledSend> Unsettled = ReplicaCategory<SharedUnsettledSend>.Shared(SharedCategories.Refused, ReadUnsettled, send => send.OperationId);
    public const string OfflineSentence = "Message Link isn't connected to its server, so nothing can be scheduled or changed right now. Try again once it is.";
    public const string UnsupportedSentence = "This server can't send scheduled messages.";
    public const string UnknownSentence = "The connection to the server was lost before it answered. The message may or may not have been changed; check the conversation.";

    private readonly ReplicatedStateStore replica;
    private readonly ProtocolClient client;
    private readonly IScheduledCommands commands;
    private readonly IAccessTokenStore tokens;
    private readonly Action<string>? log;

    public ScheduledServerLink(ReplicatedStateStore replica, ProtocolClient client, IScheduledCommands commands, IAccessTokenStore tokens, Action<string>? log = null)
    {
        this.replica = replica; this.client = client; this.commands = commands; this.tokens = tokens; this.log = log;
        replica.RemoteChanged += OnRemoteChanged;
        replica.ServerVersionChanged += OnServerChanged;
    }

    public event EventHandler? ServerChanged;
    public event EventHandler? RowsChanged;
    public event EventHandler? UnsettledChanged;
    /// <summary>Once for a change of the server's rows that touches the scheduled sends, the unsettled ones or both:
    /// what a reader of the two together (mlink's /queue) reads again on.</summary>
    public event EventHandler? QueueChanged;

    public async ValueTask<bool?> ServerFiresAsync(CancellationToken cancellationToken = default) =>
        ProtocolVersion.ServerFiresScheduledAt(await replica.RowsVersionAsync(cancellationToken).ConfigureAwait(false));

    private void OnServerChanged(object? sender, EventArgs e) => Raise(ServerChanged);

    private void OnRemoteChanged(object? sender, SharedRowsChange change)
    {
        var rows = change.Keys.Any(Scheduled.Holds);
        var unsettled = change.Keys.Any(Unsettled.Holds);
        if (rows) Raise(RowsChanged);
        if (unsettled) Raise(UnsettledChanged);
        if (rows || unsettled) Raise(QueueChanged);
    }

    private void Raise(EventHandler? handler)
    {
        try { handler?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a listener that fails must not stop the others */ }
    }

    public async Task<IReadOnlyList<HostedScheduledRow>> ReadRowsAsync(string? profile, CancellationToken cancellationToken = default) =>
        profile is null ? [] : [.. (await Scheduled.RowsAsync(replica, profile, cancellationToken).ConfigureAwait(false)).Select(row => new HostedScheduledRow(row.Value, row.Rev))];

    /// <summary>
    /// The scheduled sends and the unsettled ones together, both read under the one profile signed in now (mlink's
    /// /queue, which reads them again on <see cref="QueueChanged"/>); null when nothing is signed in, and nothing was
    /// read. <paramref name="reading"/> is told once the profile is known, as the reads under it begin.
    /// </summary>
    public async Task<(IReadOnlyList<HostedScheduledRow> Scheduled, IReadOnlyList<SharedUnsettledSend> Unsettled)?> ReadQueueAsync(Action? reading = null,
        CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) return null;
        reading?.Invoke();
        return (await ReadRowsAsync(profile, cancellationToken).ConfigureAwait(false), await ReadUnsettledAsync(profile, cancellationToken).ConfigureAwait(false));
    }

    private static ScheduledSend? Read(byte[] value)
    {
        try { return JsonSerializer.Deserialize<ScheduledSend>(value) is { Id.Length: > 0, ChatId.Length: > 0 } item ? item : null; }
        catch (JsonException) { return null; }
    }

    // ---- Stand-ins this device keeps ----

    // A row of this device's replica under a prefix no SharedCategory names, so it is never queued, sent or replaced by
    // a snapshot: the stand-in for a create of unknown outcome, keyed by the digest of its profile and item id, sealed
    // by the replica like every row in it.
    private const string StandInPrefix = "standin:";

    private static string StandInKey(string profile, string itemId) => StandInPrefix + NotificationIdentity.Hash(profile + "\n" + itemId);

    public async Task<IReadOnlyList<StandInRecord>> ReadStandInsAsync(string? profile, CancellationToken cancellationToken = default) =>
        profile is null ? [] : [.. (await StandIns.RowsAsync(replica, profile, cancellationToken).ConfigureAwait(false)).Select(row => row.Value)];

    private static readonly ReplicaCategory<StandInRecord> StandIns = new(StandInPrefix, ReadStandIn, (profile, record) => StandInKey(profile, record.Item.Id));

    private static StandInRecord? ReadStandIn(byte[] value)
    {
        try { return JsonSerializer.Deserialize<StandInRecord>(value) is { Item.Id.Length: > 0, OperationId.Length: > 0 } record ? record : null; }
        catch (JsonException) { return null; }
    }

    public Task KeepStandInAsync(string? profile, StandInRecord record, CancellationToken cancellationToken = default) =>
        profile is null ? Task.FromException(new IOException("There is no key to keep the stand-in under."))
            : replica.WriteAsync(StandInKey(profile, record.Item.Id), JsonSerializer.SerializeToUtf8Bytes(record), cancellationToken);

    public Task ForgetStandInAsync(string? profile, string itemId, CancellationToken cancellationToken = default) =>
        profile is null ? Task.CompletedTask : replica.DeleteAsync(StandInKey(profile, itemId), cancellationToken);

    // ---- The server's unsettled sends ----

    public async Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(CancellationToken cancellationToken = default) =>
        await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is { } profile ? await ReadUnsettledAsync(profile, cancellationToken).ConfigureAwait(false) : [];

    private async Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(string profile, CancellationToken cancellationToken) =>
        [.. (await Unsettled.RowsAsync(replica, profile, cancellationToken).ConfigureAwait(false)).Select(row => row.Value)];

    private static SharedUnsettledSend? ReadUnsettled(byte[] value)
    {
        try { return JsonSerializer.Deserialize<SharedUnsettledSend>(value) is { OperationId.Length: > 0, ChatId.Length: > 0 } send ? send : null; }
        catch (JsonException) { return null; }
    }

    // Journaled by an operation id of its own, so a repeat is the first answer; it removes the shared record and asks
    // no provider for anything.
    public async Task DismissUnsettledAsync(string operationId, CancellationToken cancellationToken = default)
    {
        var request = new RefusedDismissParams(ProtocolClient.NewOperationId(), operationId);
        try { await commands.DismissAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (BackendException failure) when (failure.Failure == BackendFailure.Unavailable) { throw new ScheduledOfflineException(OfflineSentence); }
        catch (NotSupportedException) { throw new InvalidOperationException(UnsupportedSentence); }
    }

    // ---- The four commands ----

    public async Task<ScheduledCommandResult> CreateAsync(string chatId, string text, DateTimeOffset due, string? replyToId, string? replyPreview, string? operationId = null,
        IReadOnlyList<ScheduledAttachment>? files = null, CancellationToken cancellationToken = default)
    {
        // The files go up first, and the create names them; nothing is kept or sent until it does. Uploads no create
        // claimed are dropped (best effort: the server expires them too), except when its outcome is unknown, as the
        // server may hold them then. A server below 37 would refuse them only after every byte went up.
        if (files is { Count: > 0 } && client.Version is { } version && version < ProtocolVersion.ScheduledFiles) throw new InvalidOperationException(ScheduledSends.FilesNeedServerSentence);
        var uploads = files is { Count: > 0 } ? await UploadAsync(files, cancellationToken).ConfigureAwait(false) : null;
        var request = new ScheduledCreateParams(operationId ?? ProtocolClient.NewOperationId(), chatId, text, due, replyToId, replyPreview, uploads);
        var kept = false;
        try
        {
            var answer = await AskAsync(request.ClientOpId, () => commands.CreateAsync(request, cancellationToken), cancellationToken, ScheduledIds.Of(request.ClientOpId)).ConfigureAwait(false);
            kept = answer.Status == ScheduledStatuses.Done;
            return Result(answer, id => new ScheduledSend(id, chatId, text, due, DateTimeOffset.UtcNow, replyToId, replyPreview,
                Files: files is { Count: > 0 } ? [.. files.Select(file => file.Described)] : null));
        }
        catch (ScheduledOutcomeUnknownException) { kept = true; throw; }
        finally
        {
            if (!kept && uploads is not null) await MediaTransfer.AbortAsync(client, uploads.Select(upload => upload.Upload.UploadId)).ConfigureAwait(false);
        }
    }

    public const string UploadFailedSentence = "Couldn't schedule this message: its files couldn't be handed to the server. Try again.";

    // Each file up in order; one that fails drops those already up, and nothing was scheduled.
    private async Task<IReadOnlyList<ScheduledUpload>> UploadAsync(IReadOnlyList<ScheduledAttachment> files, CancellationToken cancellationToken)
    {
        var uploads = new List<ScheduledUpload>(files.Count);
        try
        {
            foreach (var file in files)
                uploads.Add(new ScheduledUpload(await MediaTransfer.UploadAsync(client, file.File, cancellationToken).ConfigureAwait(false), file.Width, file.Height));
            return uploads;
        }
        catch (Exception failure)
        {
            await MediaTransfer.AbortAsync(client, uploads.Select(upload => upload.Upload.UploadId)).ConfigureAwait(false);
            log?.Invoke($"scheduled create outcome=upload_failed error={failure.GetType().Name}");
            if (failure is OperationCanceledException) throw;
            if (failure is BackendException { Failure: BackendFailure.Unavailable }) throw new ScheduledOfflineException(OfflineSentence);
            // The server's own words (it is full) are safe to show, as a send's are; anything else is the fixed
            // sentence.
            if (failure is BackendException { Failure: not BackendFailure.InvalidResponse } backend) throw new InvalidOperationException(backend.Message);
            throw new InvalidOperationException(UploadFailedSentence);
        }
    }

    public async Task<ScheduledCommandResult> EditAsync(string id, long ifRev, CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, ifRev);
        var answer = await AskAsync(request.ClientOpId, () => commands.EditAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
        return Result(answer, _ => answer.Text is { } words
            ? new ScheduledSend(id, words.ChatId, words.Text, words.Due, DateTimeOffset.UtcNow, words.ReplyToId, words.ReplyPreview,
                Files: words.Files is { Count: > 0 } left ? [.. left.Select(file => file.File)] : null) : null);
    }

    public async Task<ScheduledCommandResult> CancelAsync(string id, long ifRev, CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, ifRev);
        return Result(await AskAsync(request.ClientOpId, () => commands.CancelAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false), _ => null);
    }

    public const string DiscardUnsupportedSentence = "This server is too old to cancel or edit a message it hasn't confirmed. Update it, then try again: the message is still here.";

    public async Task<ScheduledCommandResult> DiscardUnseenAsync(string id, bool edit, string operationId, CancellationToken cancellationToken = default)
    {
        // A server below 10 reads a rev of 0 as a row that is not there and answers conflict; it would never close the
        // id, and a client that dropped its stand-in on that would have left a create that can still make the message.
        // Unknown (0) is let through: with no connection the command fails as offline.
        var version = await replica.RowsVersionAsync(cancellationToken).ConfigureAwait(false);
        if (version > 0 && version < ProtocolVersion.ScheduledDiscard) throw new InvalidOperationException(DiscardUnsupportedSentence);
        var request = new ScheduledCommandParams(operationId, id, 0);
        if (edit)
        {
            var (answer, journaled) = await AskJournaledAsync(operationId, () => commands.EditAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            var result = Result(answer, _ => answer.Text is { } words
                ? new ScheduledSend(id, words.ChatId, words.Text, words.Due, DateTimeOffset.UtcNow, words.ReplyToId, words.ReplyPreview,
                Files: words.Files is { Count: > 0 } left ? [.. left.Select(file => file.File)] : null) : null);
            // Done with no words: the server says it made the message and its journal kept none (a repeat after a
            // restart), or its journal settled the lost answer, where an older server says nothing either way. Only an
            // answer that came straight back means the id was never made (Android's replace reads it the same way).
            return result.Status == ScheduledCommandStatus.Done && answer.Text is null && (answer.TextLost || journaled) ? result with { WordsLost = true } : result;
        }
        return Result(await AskAsync(operationId, () => commands.CancelAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false), _ => null);
    }

    public async Task<ScheduledCommandResult> SendNowAsync(string id, long ifRev, CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, ifRev);
        return Result(await AskAsync(request.ClientOpId, () => commands.SendNowAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false), _ => null);
    }

    // The answer of a command, or the throw that tells the caller what it may say. Made once: a connection that ended
    // after the request was handed over asks the server's journal what became of that operation id, and a journal that
    // cannot say leaves the outcome unknown, never made again.
    private async Task<ScheduledAnswer> AskAsync(string clientOpId, Func<Task<ScheduledAnswer>> call, CancellationToken cancellationToken, string? createdId = null) =>
        (await AskJournaledAsync(clientOpId, call, cancellationToken, createdId).ConfigureAwait(false)).Answer;

    // Journaled: the answer is the journal's, the command's own having been lost.
    private async Task<(ScheduledAnswer Answer, bool Journaled)> AskJournaledAsync(string clientOpId, Func<Task<ScheduledAnswer>> call, CancellationToken cancellationToken,
        string? createdId = null)
    {
        try { return (await call().ConfigureAwait(false), false); }
        catch (SendException unknown) when (unknown.OutcomeUnknown)
        {
            if (await SettledAsync(clientOpId, cancellationToken).ConfigureAwait(false) is { } settled) return (settled, true);
            log?.Invoke("scheduled command outcome=unknown");
            throw createdId is null ? new ScheduledAnswerLostException(UnknownSentence) : new ScheduledOutcomeUnknownException(UnknownSentence, clientOpId, createdId);
        }
        // Not connected (or the connection ended before the request was handed over): certainly nothing was done, and
        // nothing is queued.
        catch (BackendException failure) when (failure.Failure == BackendFailure.Unavailable)
        {
            log?.Invoke("scheduled command outcome=offline");
            throw new ScheduledOfflineException(OfflineSentence);
        }
        catch (NotSupportedException)
        {
            log?.Invoke("scheduled command outcome=unsupported");
            throw new InvalidOperationException(UnsupportedSentence);
        }
    }

    // What the server's journal holds for the operation: a finished command's own answer, or nothing certain. Asked
    // once, and not at all without a connection.
    private async Task<ScheduledAnswer?> SettledAsync(string clientOpId, CancellationToken cancellationToken)
    {
        try
        {
            var status = await client.OperationStatusAsync(clientOpId, cancellationToken).ConfigureAwait(false);
            if (status is { State: OpState.Done, Result: { } result })
                return JsonSerializer.Deserialize<ScheduledAnswer>(result.GetRawText(), ProtocolJson.Options);
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { /* not reachable now: unknown, and the replica will say */ }
        return null;
    }

    private static ScheduledCommandResult Result(ScheduledAnswer answer, Func<string, ScheduledSend?> item)
    {
        switch (answer.Status)
        {
            case ScheduledStatuses.Done:
                var found = answer.Id is { Length: > 0 } id ? item(id) : null;
                return new ScheduledCommandResult(ScheduledCommandStatus.Done, found is null ? null : new HostedScheduledRow(found, answer.Rev));
            case ScheduledStatuses.Conflict: return new ScheduledCommandResult(ScheduledCommandStatus.Conflict);
            case ScheduledStatuses.AlreadySending: return new ScheduledCommandResult(ScheduledCommandStatus.AlreadySending);
            case ScheduledStatuses.Retired: return new ScheduledCommandResult(ScheduledCommandStatus.Retired);
            // The server's sentence is authored to be shown (the engine's own); a word this build does not know says
            // nothing certain.
            case ScheduledStatuses.Refused:
                throw new InvalidOperationException(answer.Message is { Length: > 0 and <= 300 } message ? message : "The server could not do that.");
            default: throw new ScheduledAnswerLostException(UnknownSentence);
        }
    }

    public void Dispose()
    {
        replica.RemoteChanged -= OnRemoteChanged;
        replica.ServerVersionChanged -= OnServerChanged;
    }
}
