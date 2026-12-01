using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// What a client of a Messages Server schedules through. The server holds the schedule and fires it; the client draws
// its rows from its replica and asks the server for the four commands. The Presentation library does not know the protocol: the app gives ScheduledSends a
// link that does (ScheduledServerLink), and a harness gives it a fake.

/// <summary>One scheduled message as the client's replica holds it, with the rev of the row it was drawn from (the condition of a command on it).</summary>
public sealed record HostedScheduledRow(ScheduledSend Item, long Rev);

/// <summary>
/// What a command did. <see cref="Done"/>: it was carried out. <see cref="Conflict"/>: the row had changed (or was gone) since it was drawn, so nothing was
/// done and the client redraws from its replica; this is no failure. <see cref="AlreadySending"/>: the message is on its way and cannot be changed. <see cref="Retired"/>: a create
/// for an id whose message has since gone from the server; nothing was made, and none will be under that id.
/// </summary>
public enum ScheduledCommandStatus { Done, Conflict, AlreadySending, Retired }

/// <param name="Item">With <see cref="ScheduledCommandStatus.Done"/>: the message a create kept (its id and the rev it was kept at), or the one an edit took back.</param>
/// <param name="WordsLost">
/// With <see cref="ScheduledCommandStatus.Done"/> and no <paramref name="Item"/>, for a stand-in's Edit discard: the server may have made the message and taken it back, and
/// its words are not in the answer (its journal kept none across a restart, or settled the lost answer), so what of it went can't be told.
/// </param>
public sealed record ScheduledCommandResult(ScheduledCommandStatus Status, HostedScheduledRow? Item = null, bool WordsLost = false);

/// <summary>
/// A command handed to the server whose answer was lost, with nothing in its journal to say what became of it: it may or may not have been done. Its words are
/// written for a person, as a refusal's are.
/// </summary>
public class ScheduledAnswerLostException(string message) : IOException(message);

/// <summary>
/// A create whose request was handed to the server and whose answer was lost, with nothing in the server's journal to say what became of it. <see cref="ItemId"/> is the id
/// the message has if the server made it (derived from <see cref="OperationId"/>), so a client can draw a stand-in under it and ask again under the same operation id.
/// </summary>
public sealed class ScheduledOutcomeUnknownException(string message, string operationId, string itemId) : ScheduledAnswerLostException(message)
{
    public string OperationId { get; } = operationId;
    public string ItemId { get; } = itemId;
}

/// <summary>
/// The server cannot be reached, so nothing was asked of it and nothing was done. A refusal in words (<see cref="InvalidOperationException"/>) is the server's; this one is the
/// connection's, and a caller that must tell the two apart (a stand-in that may or may not exist on the server) does.
/// </summary>
public sealed class ScheduledOfflineException(string message) : InvalidOperationException(message);

/// <summary>
/// An edit whose outcome could not be told: the words are given back as <see cref="Copy"/>, but the message may still be scheduled on the server, and will send. It is not a
/// successful edit and must not be shown as one: scheduling the copy again could make the message go twice.
/// </summary>
/// <param name="filesBack">The copy's files come back too: the server holds nothing of the message any more, so the files this PC held are their only copy (#285).</param>
public sealed class ScheduledEditUnresolvedException(ScheduledSend copy, string message, bool filesBack = false) : IOException(message)
{
    public ScheduledSend Copy { get; } = copy;
    public bool FilesBack { get; } = filesBack;
}

/// <summary>
/// A photo or file a message is scheduled with (protocol 37, #206): the composer's staged bytes, uploaded when the message is scheduled, and the photo's size as the sender measured
/// it, so every device draws its tile in shape before reading it.
/// </summary>
public sealed record ScheduledAttachment(AttachmentFile File, int? Width = null, int? Height = null)
{
    /// <summary>How the server's row describes it.</summary>
    public ScheduledFile Described => new(File.Name, File.MimeType, File.Length, File.IsVoiceNote, File.DurationSeconds, Width, Height);
}

/// <summary>A stand-in for a create of unknown outcome, as a device keeps it until its replica settles it: the words, and the operation id that asks for the same create again.</summary>
public sealed record StandInRecord(ScheduledSend Item, string OperationId);

/// <summary>
/// A send of unknown outcome, or failed, that the server made for a client (<c>refused:</c> rows): all a client needs to say "may not have sent". The words are
/// the server's to keep for a later slice; no client draws them. <see cref="State"/> is one of <see cref="UnsettledStates"/>.
/// <see cref="CreatedAt"/> is when the send began (shown); <see cref="RecordedAt"/> is when the server wrote this record, which is what it is kept by: a send interrupted days before a restart is recorded at the restart.
/// </summary>
public sealed record SharedUnsettledSend(string OperationId, string ChatId, string? Text, string State, DateTimeOffset CreatedAt, string? ScheduledId = null, DateTimeOffset? RecordedAt = null);

public static class UnsettledStates
{
    public const string Unknown = "unknown", Failed = "failed";
}

/// <summary>
/// The server's unsettled sends as a client draws and dismisses them. Dismissing sends nothing and asks nothing of a provider: it removes the shared record, for every device.
/// </summary>
public interface IServerUnsettledLink
{
    Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(CancellationToken cancellationToken = default);
    /// <summary>Rows of the replica changed. Raised on any thread.</summary>
    event EventHandler? UnsettledChanged;
    Task DismissUnsettledAsync(string operationId, CancellationToken cancellationToken = default);
}

/// <summary>What a client of a server is given of it for Send later: the schedule the server fires and its record of sends that may not have gone, which one link carries.</summary>
public interface IScheduledServer : IScheduledSendServerLink, IServerUnsettledLink;

/// <summary>
/// The client's line to the server that fires its scheduled sends. A command that cannot be answered throws: an <see cref="InvalidOperationException"/> whose message is
/// safe to show when the server refused it or is not connected (nothing was done), and an <see cref="IOException"/> when its outcome could not be told (it may have been
/// done; the replica will say). No command is ever repeated by the link, and none waits for a connection: with none it fails at once.
/// </summary>
public interface IScheduledSendServerLink
{
    /// <summary>
    /// Whether the server fires this client's scheduled sends: true from a server of protocol 9, false from an older one (the client fires its own as before), and null while
    /// no server has been heard at all. Unknown is neither: such a client fires nothing, since a server that may fire the same message is the one risk.
    /// </summary>
    ValueTask<bool?> ServerFiresAsync(CancellationToken cancellationToken = default);
    /// <summary>The answer of <see cref="ServerFiresAsync"/> may have changed. Raised on any thread.</summary>
    event EventHandler? ServerChanged;

    /// <summary>
    /// Every scheduled message in the replica filed under <paramref name="profile"/>, with its rev; none for no profile. The caller names the profile its operation
    /// runs under (<see cref="ProfileEpoch"/>), so a read is never of one that changed meanwhile.
    /// </summary>
    Task<IReadOnlyList<HostedScheduledRow>> ReadRowsAsync(string? profile, CancellationToken cancellationToken = default);
    /// <summary>Rows of the replica changed (another device's, or the server's own: a message fired, a remote command). Raised on any thread.</summary>
    event EventHandler? RowsChanged;

    /// <param name="operationId">
    /// Names the create when the caller must be able to ask again for the same one (an unconfirmed create, a message moved from the PC): the server makes the message once for one operation id, and answers
    /// the first answer to a repeat. Left out, a new one is made. A repeat must carry the same words and time.
    /// </param>
    /// <param name="files">Uploaded first, then named by the create; a server below protocol 37 refuses them in words. Left as uploads when the outcome is unknown (the server may hold them).</param>
    /// <exception cref="ScheduledOutcomeUnknownException">The request was handed over and its answer lost, and the server's journal could not say what became of it.</exception>
    Task<ScheduledCommandResult> CreateAsync(string chatId, string text, DateTimeOffset due, string? replyToId, string? replyPreview, string? operationId = null,
        IReadOnlyList<ScheduledAttachment>? files = null, CancellationToken cancellationToken = default);
    Task<ScheduledCommandResult> EditAsync(string id, long ifRev, CancellationToken cancellationToken = default);
    Task<ScheduledCommandResult> CancelAsync(string id, long ifRev, CancellationToken cancellationToken = default);
    Task<ScheduledCommandResult> SendNowAsync(string id, long ifRev, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel (or take back, <paramref name="edit"/>) a message this device never saw the row of: its stand-in for a create of unknown outcome. The server takes the message away if it made it,
    /// and otherwise closes the id for good; it never makes one. <paramref name="operationId"/> is the caller's, fixed per stand-in and verb, so asking again is the same command and the
    /// server answers it with the first answer. Throws <see cref="InvalidOperationException"/> in words when the server is too old to know this command (nothing was done).
    /// </summary>
    Task<ScheduledCommandResult> DiscardUnseenAsync(string id, bool edit, string operationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stand-ins this device kept (its own, never sent anywhere: a row of the device's replica that no category shares), so a restart does not lose the words of a create
    /// that may not have reached the server. Kept until the replica shows the message or the person cancels or edits the stand-in. Each is filed under the
    /// <paramref name="profile"/> its operation runs under: none is read or forgotten for no profile, and keeping one with none throws.
    /// </summary>
    Task<IReadOnlyList<StandInRecord>> ReadStandInsAsync(string? profile, CancellationToken cancellationToken = default);
    Task KeepStandInAsync(string? profile, StandInRecord record, CancellationToken cancellationToken = default);
    Task ForgetStandInAsync(string? profile, string itemId, CancellationToken cancellationToken = default);
}
