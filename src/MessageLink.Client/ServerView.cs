using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// What the replica knows of its server at one moment (<see cref="ReplicatedStateStore.ServerNow"/>, or
/// <see cref="ReplicatedStateStore.ServerKnownAsync"/> once the last version heard is read from the replica's file).
/// The facts are the replica's; each caller's rule over them is one of the members below, and none of them reads the
/// connection itself.
/// </summary>
/// <param name="Connected">The connection's protocol version while one is up, as the client negotiated it; null with
/// none.</param>
/// <param name="KeepsNone">The server keeps no shared state (version 1, or a server without the store), as the replica
/// found when the connection it last took up began: until its worker takes up a new connection, that is still the last
/// one's word.</param>
/// <param name="Told">The replica has been told of the connection that is up (its Connected handler is a moment behind
/// the client's).</param>
/// <param name="Settled">As many connections have settled as the replica was told of (true before any): its first sync
/// applied, or it keeps no shared state.</param>
/// <param name="EverSettled">A connection has settled during this run: before one has, what the rows hold is last
/// run's.</param>
/// <param name="LastHeard">The version the server last settled on, as the replica keeps it for the next launch: 0
/// before any is heard, or before it is read.</param>
internal readonly record struct ServerView(int? Connected, bool KeepsNone, bool Told, bool Settled, bool EverSettled, int LastHeard)
{
    // The connection's version as the rows go by it: the first version for a server that keeps no shared state.
    private int? Connection => Connected is null ? null : KeepsNone ? ProtocolVersion.Minimum : Connected;

    /// <summary>
    /// The rows held here are not known to be the server's now: a connection is up that the replica has not been told
    /// of or that has not settled (its version is not the one the rows belong to), or there is none and none settled
    /// during this run (another device may have changed the server since).
    /// </summary>
    public bool Settling => Connection is not null ? !Told || !Settled : !EverSettled;

    /// <summary>
    /// The version the server is known to speak: the connection's once the replica has been told of it and it settled,
    /// otherwise the last one heard. Whether a row is kept (<see cref="ReplicatedStateStore.Shares"/>) and the shared
    /// private-reading choice go by it.
    /// </summary>
    public int Version => Connection is { } version && Told && Settled ? version : LastHeard;

    /// <summary>
    /// <see cref="RowsVersion"/> is the connection's, and needs no version read from the replica's file
    /// (<see cref="ReplicatedStateStore.RowsVersionAsync"/>).
    /// </summary>
    public bool RowsByConnection => Connection is not null && Settled;

    /// <summary>
    /// The version the preference rows and the scheduled-send link's firing and discard gates go by: the connection's
    /// once as many connections have settled as the replica was told of, otherwise the last one heard. A connection the
    /// replica has not been told of yet answers with its version here for that moment, where <see cref="Version"/>
    /// waits for it.
    /// </summary>
    public int RowsVersion => RowsByConnection ? Connection!.Value : LastHeard;
}
