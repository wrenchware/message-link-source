using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// What ScheduledSendEngine acts through. The in-process app gives it PrivateState, the one
// Outbox and the backends' send check (ScheduledSends); a server that fires for its clients gives it its own.

/// <summary>Where scheduled messages are kept: one list per profile, changed a message at a time.</summary>
public interface IScheduledSendStore
{
    /// <summary>The profile the list is kept under now; null while nothing may be kept (no account signed in).</summary>
    Task<string?> ProfileAsync();
    Task<ScheduledSend[]?> ReadAsync(string profile);
    /// <summary>
    /// Keeps these changes for the profile in one commit, all or none, and throws when it kept none. Each names a different message. The engine calls it one call at a time,
    /// and only after reading the profile's list.
    /// </summary>
    Task ApplyAsync(string profile, IReadOnlyList<ScheduledRowChange> changes);
}

/// <summary>
/// One message's change as the store keeps it: made (new to the store), put as it is now, or removed. The engine sends only the messages a step changed, so a save never
/// carries another step's change that is not settled yet, and a failed one leaves only its own message as it was.
/// </summary>
public sealed class ScheduledRowChange
{
    private ScheduledRowChange(string id, ScheduledSend? after, bool makes) { Id = id; After = after; Makes = makes; }

    public string Id { get; }
    /// <summary>The message as the change leaves it; null when it removes it.</summary>
    public ScheduledSend? After { get; }
    /// <summary>Whether it makes a message the store does not hold yet: a store that never makes an id twice looks at the id then (<see cref="ScheduledIdRetiredException"/>).</summary>
    public bool Makes { get; }

    public static ScheduledRowChange Make(ScheduledSend item) => new(item.Id, item, true);
    public static ScheduledRowChange Put(ScheduledSend item) => new(item.Id, item, false);
    public static ScheduledRowChange Remove(string id) => new(id, null, false);

    /// <summary>The list with the changes laid over it in order: a message put keeps its place, a new one goes last.</summary>
    public static List<ScheduledSend> Apply(IEnumerable<ScheduledSend> items, IEnumerable<ScheduledRowChange> changes)
    {
        var list = items.ToList();
        foreach (var change in changes) Lay(list, change.Id, change.After);
        return list;
    }

    /// <summary>Lays one message over the list: <paramref name="after"/> in its place (last when new), or out of it when null.</summary>
    internal static void Lay(List<ScheduledSend> list, string id, ScheduledSend? after)
    {
        var index = list.FindIndex(item => item.Id == id);
        if (after is null) { if (index >= 0) list.RemoveAt(index); }
        else if (index >= 0) list[index] = after;
        else list.Add(after);
    }
}

/// <summary>
/// A store refused to make a message because its id has gone for good (a server keeps the ids of the messages it let go of, so that none is ever made twice), or because a row
/// already holds it that the engine no longer draws (an outlet's answer it still owes the store). The store kept nothing, so there is nothing to put back; the engine hands this on
/// as it is for its caller to answer, and refuses such an id itself before asking the store.
/// </summary>
public sealed class ScheduledIdRetiredException(string message, IReadOnlyCollection<string> ids) : IOException(message)
{
    /// <summary>Every id of the commit that is retired. Only a caller whose own message is among them was refused for it; the commit kept nothing for anyone, so the rest failed to save like any other failure.</summary>
    public IReadOnlyCollection<string> Ids { get; } = ids;
}

/// <summary>The send path a due message is handed to, under its own id, and what became of it there.</summary>
public interface IScheduledSendOutlet
{
    /// <summary>
    /// Hands the message over, once. The task may stay unfinished while the send is under way; what it ends as arrives
    /// through <see cref="Changed"/>. Faulted while <see cref="StateOf"/> knows nothing of the id, it was refused before
    /// anything was submitted.
    /// </summary>
    Task SendAsync(ScheduledSend item);
    /// <summary>The state of the send under this id; null once the send path holds nothing for it.</summary>
    OutgoingState? StateOf(string id);
    /// <summary>A send's id, each time its state changes and once more when it is gone.</summary>
    event EventHandler<string>? Changed;
    /// <summary>Records a message found sending at load as an interrupted send: shown as unknown, never sent again.</summary>
    Task CarryInterruptedAsync(InterruptedSend send);
    /// <summary>
    /// <see cref="CarryInterruptedAsync(InterruptedSend)"/> with the message as it was saved (its words and its attempt), for an outlet that must keep more than the id and the time: a
    /// server's, whose record is shown to every client. The default is the one above, which is all the in-process outbox keeps.
    /// </summary>
    Task CarryInterruptedAsync(ScheduledSend item, InterruptedSend send) => CarryInterruptedAsync(send);
    /// <summary>
    /// For a message sent in pieces (its files, then its words) whose send ended refused or unknown: the message as what is still to go (<see cref="ScheduledSend.SentFiles"/>,
    /// <see cref="ScheduledSend.TextSent"/>), a piece of unknown outcome counted as gone; null when nothing is left, or when this outlet sends a message whole. Asked once,
    /// as the send's end is told.
    /// </summary>
    ScheduledSend? Left(ScheduledSend item) => null;
    /// <summary>
    /// For a message an earlier run left sending: what of its attempt was certainly never asked of its service (an outlet with a journal of what it started can tell),
    /// or null when that can't be told, and it is carried as a send that may not have gone. Asked only at a load, of a message this run never handed over.
    /// </summary>
    ScheduledUnasked? Unasked(ScheduledSend item) => null;
}

/// <summary>
/// A message an earlier run left sending, with every piece of its attempt that was certainly never asked taken back (<see cref="ScheduledSend.SentFiles"/>,
/// <see cref="ScheduledSend.TextSent"/>), and whether that is the whole attempt: then nothing of it reached the service. <paramref name="Refused"/>: what was taken back
/// was asked and plainly refused, so it is held for the person, as the outlet's own answer would have held it, never sent again by itself.
/// </summary>
public sealed record ScheduledUnasked(ScheduledSend Message, bool NothingAsked, bool Refused = false);

/// <summary>What is asked before a due message goes: its account, its service's connection and the service's send check.</summary>
public interface IScheduledSendConditions
{
    /// <summary>False where conversations name their account already: then no message is checked against one.</summary>
    bool TracksAccounts { get; }
    /// <summary>
    /// Whether a conversation belongs to a service whose account must be known to keep or send a message for it (Messenger: its ids name no account). Where it does and the account
    /// cannot be told, a message is refused instead of being kept with none, since one kept with none is sent from whichever account is signed in later. False by default: the in-process
    /// app, as it was, keeps one.
    /// </summary>
    bool ExpectsAccount(string chatId) => false;
    /// <summary>
    /// The signed-in account the conversation belongs to now, from what is listed here (never a service request); null
    /// while that is not known yet.
    /// </summary>
    Task<string?> AccountOfAsync(string chatId);
    /// <summary>False while the conversation's service is known to be away; true when that cannot be told.</summary>
    bool IsConnected(string chatId);
    Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken);
}

/// <summary>
/// Whether this engine holds the schedule. Only one firer may ever act on a message, so an engine whose schedule has
/// been handed to a server, or is being moved there, fires nothing.
/// </summary>
public interface IScheduledSendCustody
{
    ValueTask<bool> IsLocalAsync();
}

public static class ScheduledSendCustody
{
    /// <summary>Always this engine's: the in-process app, whose schedule never moves to a server.</summary>
    public static readonly IScheduledSendCustody Local = new Always();
    private sealed class Always : IScheduledSendCustody { public ValueTask<bool> IsLocalAsync() => ValueTask.FromResult(true); }
}
