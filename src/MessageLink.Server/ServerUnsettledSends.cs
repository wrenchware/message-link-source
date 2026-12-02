using System.Text.Json;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// The server's records of sends that may not have gone (<c>refused:</c> rows, one a send, by its operation id), which
/// every client draws: the one writer of them. It records the ordinary sends its journal could not settle and the
/// scheduled sends the schedule let go of, dismisses one for every device, and lets each go a week after it was
/// recorded. A dismissal retires the id in the same commit, and a record is never written for a retired id, so nothing
/// brings back a record the person dismissed (a journal that replays its publication after a crash, a schedule that
/// carries the same send again after a restart).
/// </summary>
internal sealed class ServerUnsettledSends(SharedStateStore store, TimeProvider? time = null, Action<string>? log = null)
{
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    // Looked at again for expiry when a day has passed, so a server that runs for weeks still lets old records go.
    private static readonly TimeSpan ExpireEvery = TimeSpan.FromDays(1);
    private readonly SharedSpaceView<SharedUnsettledSend> rows = Rows(store);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private long expiredAt = long.MinValue;
    // One write of these at a time: an expiry reads the records and then removes the old ones by id, and a record
    // written between (a send carried again under the same operation id at a restart) would go with them.
    private readonly SemaphoreSlim writing = new(1, 1);

    // The id a dismissal retires, kept as it was first written: the retired table holds only its digest, so ids already
    // retired could not be renamed with the rows (protocol 35), and a different prefix would let a replayed publication
    // bring back a warning the person dismissed.
    internal static string RetirementId(string operationId) => "outbox:" + operationId;

    /// <summary>A send's warning as its row holds it, in System.Text.Json's default spelling, which every client reads
    /// it in (ScheduledServerLink): the support window holds the bytes.</summary>
    internal static byte[] RowValue(SharedUnsettledSend send) => JsonSerializer.SerializeToUtf8Bytes(send);

    /// <summary>The <c>refused:</c> rows, one a send, by its operation id.</summary>
    internal static SharedSpaceView<SharedUnsettledSend> Rows(SharedStateStore store) =>
        store.View<SharedUnsettledSend>(SharedCategories.Refused, send => send is { OperationId.Length: > 0 } ? send.OperationId : null, RowValue);

    /// <summary>
    /// What a server does with these at its start: its journal publishes through this
    /// (<see cref="OperationJournal.UnsettledSendRecorder"/>), what it owes from before is published, and the records
    /// past their week go. Neither is waited for.
    /// </summary>
    public void Serve(OperationJournal journal)
    {
        journal.UnsettledSendRecorder = RecordAsync;
        _ = journal.PublishUnsettledSendsAsync();
        _ = ExpireIfDueAsync();
    }

    /// <summary>An ordinary send the journal could not settle (its words were never kept). The journal's
    /// publisher.</summary>
    public Task RecordAsync(UnsettledSendOperation operation) =>
        RecordAsync(new SharedUnsettledSend(operation.OperationId, operation.ChatId, null,
            operation.OutcomeUnknown ? UnsettledStates.Unknown : UnsettledStates.Failed, operation.Started, RecordedAt: clock.GetUtcNow()));

    /// <summary>
    /// Keeps the record, pinning the space's key as any first row does. Throws when it could not be kept: nothing may
    /// go on as if it had been. One the person dismissed already is done, and nothing is written.
    /// </summary>
    public async Task RecordAsync(SharedUnsettledSend send)
    {
        await ExpireIfDueAsync().ConfigureAwait(false);
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            var filed = await rows.FiledAsync().ConfigureAwait(false) ?? throw new IOException("There is no key to file the send under.");
            await filed.WriteAsync([(send.OperationId, send)], pin: true, makes: [RetirementId(send.OperationId)]).ConfigureAwait(false);
        }
        catch (RetiredIdException) { log?.Invoke("unsettled record outcome=dismissed_before"); }
        finally { writing.Release(); }
    }

    /// <summary>Removes the record for every device and retires its id, also when it is not written yet (a client
    /// settles a refusal before the journal publishes it).</summary>
    public async Task DismissAsync(string operationId)
    {
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await rows.FiledAsync().ConfigureAwait(false) is not { } filed) return;
            await filed.WriteAsync([(operationId, null)], retire: [RetirementId(operationId)]).ConfigureAwait(false);
        }
        finally { writing.Release(); }
    }

    /// <summary>
    /// Removes the records recorded more than <see cref="Kept"/> ago: a week is long enough to have seen one. Run at
    /// the server's start and, through every record, once a day after; a failure is logged and tried again at the next
    /// record.
    /// </summary>
    public async Task ExpireIfDueAsync()
    {
        var now = clock.GetUtcNow();
        var last = Interlocked.Read(ref expiredAt);
        if (last != long.MinValue && now.ToUnixTimeMilliseconds() - last < (long)ExpireEvery.TotalMilliseconds) return;
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await rows.FiledAsync().ConfigureAwait(false) is not { } filed) return;
            var old = (await filed.RowsAsync().ConfigureAwait(false)).Where(row => (row.Value.RecordedAt ?? row.Value.CreatedAt) < now - Kept)
                .Select(row => (row.Id, (SharedUnsettledSend?)null)).ToList();
            for (var at = 0; at < old.Count; at += SharedLimits.PutWrites)
                await filed.WriteAsync(old.Skip(at).Take(SharedLimits.PutWrites).ToArray()).ConfigureAwait(false);
            Interlocked.Exchange(ref expiredAt, now.ToUnixTimeMilliseconds());
            if (old.Count > 0) log?.Invoke($"unsettled expired n={old.Count}");
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { log?.Invoke($"unsettled expire failed error={failure.GetType().Name}"); }
        finally { writing.Release(); }
    }
}
