using System.Text.Json;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// A client of a Messages Server schedules through this (<see cref="ScheduledSends"/>, the server's schedule): the server's scheduled sends are rows
/// of the replica (<c>scheduled:&lt;H(profile, id)&gt;</c>, host-written), and the four changes are <c>scheduled.*</c> commands. Whether the server fires them is
/// its protocol version (<see cref="ProtocolVersion.ServerScheduled"/>): the replica's, which is the connection's while there is one and the last heard otherwise.
/// </summary>
/// <remarks>
/// <para><b>Nothing here is ever asked twice.</b> A command is made once, under one operation id. If its connection ended before the answer, the server's journal
/// is asked what became of that id (<c>ops.status</c>), and what it says is the answer; where it cannot say, the outcome is unknown and the caller is told so, and the
/// replica, which the server's own event keeps, shows what is true. No command queues for a connection: with none it fails at once, as a send does.</para>
/// <para>Logs carry fixed words only.</para>
/// </remarks>
internal sealed class ScheduledServerLink : IScheduledSendServerLink, IServerUnsettledLink, IDisposable
{
    private const string Prefix = SharedCategories.Scheduled + ":", UnsettledPrefix = SharedCategories.Refused + ":";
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
    /// <summary>Once for a change of the server's rows that touches the scheduled sends, the unsettled ones or both: what a reader of the two together (mlink's /queue) reads again on.</summary>
    public event EventHandler? QueueChanged;

    public async ValueTask<bool?> ServerFiresAsync(CancellationToken cancellationToken = default) =>
        ProtocolVersion.ServerFiresScheduledAt(await replica.RowsVersionAsync(cancellationToken).ConfigureAwait(false));

    private void OnServerChanged(object? sender, EventArgs e) => Raise(ServerChanged);

    private void OnRemoteChanged(object? sender, SharedRowsChange change)
    {
        var rows = change.Keys.Any(key => key.StartsWith(Prefix, StringComparison.Ordinal));
        var unsettled = change.Keys.Any(key => key.StartsWith(UnsettledPrefix, StringComparison.Ordinal));
        if (rows) Raise(RowsChanged);
        if (unsettled) Raise(UnsettledChanged);
        if (rows || unsettled) Raise(QueueChanged);
    }

    private void Raise(EventHandler? handler)
    {
        try { handler?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a listener that fails must not stop the others */ }
    }

    public async Task<IReadOnlyList<HostedScheduledRow>> ReadRowsAsync(CancellationToken cancellationToken = default) =>
        await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is { } profile ? await ReadRowsAsync(profile, cancellationToken).ConfigureAwait(false) : [];

    /// <summary>
    /// The scheduled sends and the unsettled ones together, both read under the one profile signed in now (mlink's /queue, which reads them again on
    /// <see cref="QueueChanged"/>); null when nothing is signed in, and nothing was read. <paramref name="reading"/> is told once the profile is known, as
    /// the reads under it begin.
    /// </summary>
    public async Task<(IReadOnlyList<HostedScheduledRow> Scheduled, IReadOnlyList<SharedUnsettledSend> Unsettled)?> ReadQueueAsync(Action? reading = null,
        CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) return null;
        reading?.Invoke();
        return (await ReadRowsAsync(profile, cancellationToken).ConfigureAwait(false), await ReadUnsettledAsync(profile, cancellationToken).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<HostedScheduledRow>> ReadRowsAsync(string profile, CancellationToken cancellationToken)
    {
        var rows = new List<HostedScheduledRow>();
        foreach (var (key, value, rev) in await replica.ReadPrefixWithRevAsync(Prefix, cancellationToken).ConfigureAwait(false))
        {
            // The in-process schedule's whole-list row and a row of another profile are not this server's messages for this client: a row counts only under the key its own
            // id gives it under this profile.
            if (Read(value) is { } item && string.Equals(key, SharedCategories.KeyOf(profile, SharedCategories.Scheduled, item.Id), StringComparison.Ordinal))
                rows.Add(new HostedScheduledRow(item, rev));
        }
        return rows;
    }

    private static ScheduledSend? Read(byte[] value)
    {
        try { return JsonSerializer.Deserialize<ScheduledSend>(value) is { Id.Length: > 0, ChatId.Length: > 0 } item ? item : null; }
        catch (JsonException) { return null; }
    }

    // ---- Stand-ins this device keeps ----

    // A row of this device's replica under a prefix no SharedCategory names, so it is never queued, sent or replaced by a snapshot: the stand-in for a create of unknown outcome,
    // keyed by the digest of its profile and item id, sealed by the replica like every row in it.
    private const string StandInPrefix = "standin:";

    private static string StandInKey(string profile, string itemId) => StandInPrefix + NotificationIdentity.Hash(profile + "\n" + itemId);

    public async Task<IReadOnlyList<StandInRecord>> ReadStandInsAsync(CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) return [];
        var found = new List<StandInRecord>();
        foreach (var (key, value) in await replica.ReadPrefixAsync(StandInPrefix, cancellationToken).ConfigureAwait(false))
        {
            StandInRecord? record = null;
            try { record = JsonSerializer.Deserialize<StandInRecord>(value); }
            catch (JsonException) { }
            if (record is { Item.Id.Length: > 0, OperationId.Length: > 0 } && string.Equals(key, StandInKey(profile, record.Item.Id), StringComparison.Ordinal)) found.Add(record);
        }
        return found;
    }

    public async Task KeepStandInAsync(StandInRecord record, CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) throw new IOException("There is no key to keep the stand-in under.");
        await replica.WriteAsync(StandInKey(profile, record.Item.Id), JsonSerializer.SerializeToUtf8Bytes(record), cancellationToken).ConfigureAwait(false);
    }

    public async Task ForgetStandInAsync(string itemId, CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) return;
        await replica.DeleteAsync(StandInKey(profile, itemId), cancellationToken).ConfigureAwait(false);
    }

    // ---- The server's unsettled sends ----

    public async Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(CancellationToken cancellationToken = default) =>
        await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is { } profile ? await ReadUnsettledAsync(profile, cancellationToken).ConfigureAwait(false) : [];

    private async Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(string profile, CancellationToken cancellationToken)
    {
        var rows = new List<SharedUnsettledSend>();
        foreach (var (key, value, _) in await replica.ReadPrefixWithRevAsync(UnsettledPrefix, cancellationToken).ConfigureAwait(false))
        {
            // Only a row under the key its own operation id gives it: the in-process app's own record (refused:<H(profile, "unsettled")>, a list) and another profile's are not the server's.
            SharedUnsettledSend? send = null;
            try { send = JsonSerializer.Deserialize<SharedUnsettledSend>(value); }
            catch (JsonException) { }
            if (send is { OperationId.Length: > 0, ChatId.Length: > 0 } && string.Equals(key, SharedCategories.KeyOf(profile, SharedCategories.Refused, send.OperationId), StringComparison.Ordinal))
                rows.Add(send);
        }
        return rows;
    }

    // Journaled by an operation id of its own, so a repeat is the first answer; it removes the shared record and asks no provider for anything.
    public async Task DismissUnsettledAsync(string operationId, CancellationToken cancellationToken = default)
    {
        var request = new RefusedDismissParams(ProtocolClient.NewOperationId(), operationId);
        try { await commands.DismissAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (BackendException failure) when (failure.Failure == BackendFailure.Unavailable) { throw new ScheduledOfflineException(OfflineSentence); }
        catch (NotSupportedException) { throw new InvalidOperationException(UnsupportedSentence); }
    }

    // ---- The four commands ----

    public async Task<ScheduledCommandResult> CreateAsync(string chatId, string text, DateTimeOffset due, string? replyToId, string? replyPreview, string? operationId = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCreateParams(operationId ?? ProtocolClient.NewOperationId(), chatId, text, due, replyToId, replyPreview);
        var answer = await AskAsync(request.ClientOpId, () => commands.CreateAsync(request, cancellationToken), cancellationToken, ScheduledIds.Of(request.ClientOpId)).ConfigureAwait(false);
        return Result(answer, id => new ScheduledSend(id, chatId, text, due, DateTimeOffset.UtcNow, replyToId, replyPreview));
    }

    public async Task<ScheduledCommandResult> EditAsync(string id, long ifRev, CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, ifRev);
        var answer = await AskAsync(request.ClientOpId, () => commands.EditAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
        return Result(answer, _ => answer.Text is { } words
            ? new ScheduledSend(id, words.ChatId, words.Text, words.Due, DateTimeOffset.UtcNow, words.ReplyToId, words.ReplyPreview) : null);
    }

    public async Task<ScheduledCommandResult> CancelAsync(string id, long ifRev, CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, ifRev);
        return Result(await AskAsync(request.ClientOpId, () => commands.CancelAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false), _ => null);
    }

    public const string DiscardUnsupportedSentence = "This server is too old to cancel or edit a message it hasn't confirmed. Update it, then try again: the message is still here.";

    public async Task<ScheduledCommandResult> DiscardUnseenAsync(string id, bool edit, string operationId, CancellationToken cancellationToken = default)
    {
        // A server below 10 reads a rev of 0 as a row that is not there and answers conflict; it would never close the id, and a client that dropped its stand-in on that would have
        // left a create that can still make the message. Unknown (0) is let through: with no connection the command fails as offline.
        var version = await replica.RowsVersionAsync(cancellationToken).ConfigureAwait(false);
        if (version > 0 && version < ProtocolVersion.ScheduledDiscard) throw new InvalidOperationException(DiscardUnsupportedSentence);
        var request = new ScheduledCommandParams(operationId, id, 0);
        if (edit)
        {
            var answer = await AskAsync(operationId, () => commands.EditAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            return Result(answer, _ => answer.Text is { } words
                ? new ScheduledSend(id, words.ChatId, words.Text, words.Due, DateTimeOffset.UtcNow, words.ReplyToId, words.ReplyPreview) : null);
        }
        return Result(await AskAsync(operationId, () => commands.CancelAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false), _ => null);
    }

    public async Task<ScheduledCommandResult> SendNowAsync(string id, long ifRev, CancellationToken cancellationToken = default)
    {
        var request = new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, ifRev);
        return Result(await AskAsync(request.ClientOpId, () => commands.SendNowAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false), _ => null);
    }

    // The answer of a command, or the throw that tells the caller what it may say. Made once: a connection that ended after the request was handed over asks the
    // server's journal what became of that operation id, and a journal that cannot say leaves the outcome unknown, never made again.
    private async Task<ScheduledAnswer> AskAsync(string clientOpId, Func<Task<ScheduledAnswer>> call, CancellationToken cancellationToken, string? createdId = null)
    {
        try { return await call().ConfigureAwait(false); }
        catch (SendException unknown) when (unknown.OutcomeUnknown)
        {
            if (await SettledAsync(clientOpId, cancellationToken).ConfigureAwait(false) is { } settled) return settled;
            log?.Invoke("scheduled command outcome=unknown");
            throw createdId is null ? new ScheduledAnswerLostException(UnknownSentence) : new ScheduledOutcomeUnknownException(UnknownSentence, clientOpId, createdId);
        }
        // Not connected (or the connection ended before the request was handed over): certainly nothing was done, and nothing is queued.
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

    // What the server's journal holds for the operation: a finished command's own answer, or nothing certain. Asked once, and not at all without a connection.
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
            // The server's sentence is authored to be shown (the engine's own); a word this build does not know says nothing certain.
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
