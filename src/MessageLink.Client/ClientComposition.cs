using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// The client composition: what every client of a server is built from, the same way for the window, mlink and the
/// checks. It takes the port set, where the shared rows come from, a layout of every path, and what the host differs
/// on, and returns every part typed (<see cref="ComposedClient"/>). Building it constructs, reads and awaits nothing:
/// each part is made the first time it is asked for. Only here is a replica made.
/// </summary>
internal static class ClientComposition
{
    /// <param name="ports">Every port the window asks of a server: a server's proxies (<see cref="ClientPorts.Over"/>)
    /// or the sample's stand-ins.</param>
    /// <param name="rows">A replica over a connection, or this PC's own <c>state.db</c>.</param>
    /// <param name="layout">Where each file is.</param>
    /// <param name="host">What the host differs on.</param>
    /// <param name="wrapReplica">
    /// For checks only: what the stores read the replica through (an adapter at the shared-rows seam). Its result backs
    /// the private state and keeps the shared-rows interfaces it implements; the preference rows, the followers and the
    /// links keep the replica itself.
    /// </param>
    public static ComposedClient Compose(ClientPorts ports, ClientRows rows, ClientLayout layout, ClientHost host,
        Func<ReplicatedStateStore, IPrivateStateStore>? wrapReplica = null) => new(ports, rows, layout, host, wrapReplica);
}

/// <summary>Where the shared rows come from: a replica of a server's (<see cref="Replica"/>), or this PC's own
/// <c>state.db</c> (<see cref="StateFile"/>).</summary>
internal abstract record ClientRows
{
    private ClientRows() { }

    /// <summary>
    /// The rows of a server, replicated over <paramref name="Client"/>: the connection that is also what reports the
    /// outcome of a send whose answer was lost, and <paramref name="Scheduled"/>, the server's scheduled commands.
    /// Neither is a port the window asks of the port set: only a server has them.
    /// </summary>
    public sealed record Replica(ProtocolClient Client, IScheduledCommands Scheduled) : ClientRows;

    /// <summary>This PC's <c>state.db</c> (the sample conversations'): no replica, no followers, and the preference
    /// rows are the files themselves.</summary>
    public sealed record StateFile : ClientRows;
}

/// <summary>Every path a composed client opens.</summary>
/// <param name="State">The replica's file, or with <see cref="ClientRows.StateFile"/> the <c>state.db</c>
/// itself.</param>
/// <param name="CarryFrom">A <c>state.db</c> whose sends of unknown outcome a new replica copies once, read-only; none
/// for mlink.</param>
/// <param name="ChatPreferences">The folder of the chat-preference files the rows fall back on (or, with no replica,
/// are).</param>
/// <param name="ContactNames">The folder of the contact-name files, likewise.</param>
/// <param name="Identity">The last identity the host heard, which it remembers for its next start: where the host's
/// identity keeps it.</param>
internal sealed record ClientLayout(string State, string? CarryFrom, string ChatPreferences, string ContactNames, string Identity)
{
    private const string Preferences = "ChatPreferences-v1", Names = "ContactNames-v1";

    /// <summary>
    /// The window as a client of a server, under its data root: a replica file of its own for each server (so this
    /// root's <c>state.db</c>, an earlier copy's, kept for rollback, is never written by a client, and two servers'
    /// rows never mix), carried once from that <c>state.db</c>.
    /// </summary>
    public static ClientLayout Window(string root, string serverId) => new(Path.Combine(root, ReplicatedStateStore.FolderName, serverId, ReplicatedStateStore.FileName),
        Path.Combine(root, "state.db"), Path.Combine(root, Preferences), Path.Combine(root, Names), WindowIdentity(root));

    /// <summary>Where the window remembers the last identity it heard, under its data root, whichever server it is a
    /// client of.</summary>
    public static string WindowIdentity(string root) => Path.Combine(root, "LastKnownHost-v1", "identity.protected");

    /// <summary>
    /// The sample conversations, under their own folder: its <c>state.db</c>, and the files beside it. Its identity has
    /// nothing paired and keeps nothing, so its path is the window's, never opened.
    /// </summary>
    public static ClientLayout Sample(string root) => new(Path.Combine(root, "state.db"), null, Path.Combine(root, Preferences), Path.Combine(root, Names), WindowIdentity(root));

    /// <summary>
    /// mlink, under its own folder per server, so the terminal's copies and the window's never mix: the replica with
    /// the identity beside it, and its own preference and name folders there. Nothing is carried over.
    /// </summary>
    public static ClientLayout Terminal(string folder, string serverId)
    {
        var server = Path.Combine(folder, ReplicatedStateStore.FolderName, serverId);
        return new(Path.Combine(server, ReplicatedStateStore.FileName), null, Path.Combine(server, Preferences), Path.Combine(server, Names), Path.Combine(server, "identity.protected"));
    }
}

/// <summary>What the host differs on.</summary>
internal sealed record ClientHost
{
    public required IStateProtector Protector { get; init; }
    /// <summary>The interface thread, where the outbox applies what a server says became of a send whose answer was
    /// lost.</summary>
    public required IUiDispatcher Dispatcher { get; init; }
    public required Action<string> Log { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>The private-reading state, which the read-here marks take: asked for as they are made, so the host
    /// makes it when it always did.</summary>
    public required Func<PrivateReading> Reading { get; init; }
    /// <summary>The saved messages' kept photos, asked for when the saved messages are made: the window's lazily made
    /// store; none for mlink.</summary>
    public Func<SavedPhotos?>? SavedPhotos { get; init; }
    /// <summary>What the host's conversation list does.</summary>
    public required ClientList List { get; init; }
    /// <summary>How a conversation names its account for Send later (the window's: the Messenger account its list shows
    /// it under); none where no conversation needs it.</summary>
    public Func<string, Task<string?>>? AccountOf { get; init; }
    /// <summary>For checks only: at most one write of the read-here marks in this time, set short; none given, the
    /// marks' own (two seconds over a replica).</summary>
    public TimeSpan? ReadHereWriteDelay { get; init; }
}

/// <summary>Two things a host's conversation list does.</summary>
/// <param name="ReadsAhead">The merged reader reads a Google conversation's next page ahead (the window's); mlink's
/// reads only what it is asked.</param>
/// <param name="ReadHere">What the list does with the read-here marks.</param>
internal sealed record ClientList(bool ReadsAhead, ReadHereRole ReadHere);

/// <summary>What a host's list does with the read-here marks, which are made only for a list that draws them.</summary>
internal enum ReadHereRole
{
    /// <summary>No marks: the checks that count reads and writes without them.</summary>
    None,
    /// <summary>Drawn and followed as another device changes them, never changed (mlink: it reads nothing by itself,
    /// and /read tells the service).</summary>
    Follows,
    /// <summary>Drawn, followed, and made, settled and forgotten as this device reads privately (the window).</summary>
    Keeps,
}
