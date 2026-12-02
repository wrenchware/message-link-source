using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// The port set: every port the window asks of a server, filled whole by a server's proxies (<see cref="Over"/>) or by
/// the sample conversations' stand-ins (SampleConversations.Ports.cs). Each member is required, so a port either side
/// leaves out fails to build. The ones the window wraps in its own decorators (the reader, the read-state writer, the
/// history windows, typing, the feed, both searches and the snoozes) are here as the server gives them, below those
/// decorators.
/// </summary>
/// <remarks>
/// Not here: what only a server has (the client as the one that says what became of a send whose answer was lost, and
/// the scheduled commands), which a replica is given with its connection; and this PC's own stores (the preference and
/// name files, the avatar reader), which are the client's.
/// </remarks>
internal sealed record ClientPorts
{
    // ---- Messaging ----
    public required IMessageSender Sender { get; init; }
    public required IMessageActions Actions { get; init; }
    public required IMessageMutations Mutations { get; init; }
    public required IChatSettingsBackend ChatSettings { get; init; }
    public required IChatDeletion Deletion { get; init; }
    public required IMessagePeek Peek { get; init; }
    /// <summary>What is connected and set up, for the startup indicator and Connection health. Read, not registered:
    /// the window asks it of the port set.</summary>
    public required IProviderConnectionState Connections { get; init; }

    // ---- Below the window's decorators ----
    /// <summary>The conversations, under the preference, search and merge readers.</summary>
    public required IChatReader Reader { get; init; }
    /// <summary>Read markers, under the private-reading gate.</summary>
    public required IReadStateWriter ReadState { get; init; }
    /// <summary>History around a search result, under the merged windows.</summary>
    public required IHistoryWindowReader HistoryWindows { get; init; }
    /// <summary>Typing out and in, under the private-reading gate.</summary>
    public required ITypingService Typing { get; init; }
    /// <summary>The providers' realtime feed, under the notification, search and connection-health
    /// decorators.</summary>
    public required IRealtimeFeed Events { get; init; }
    /// <summary>Google's own archive search, which the universal search merges with this PC's catalogue.</summary>
    public required ISearchBackend ArchiveSearch { get; init; }
    /// <summary>Messenger's kept history, for the universal search.</summary>
    public required IKeptHistorySearch KeptHistory { get; init; }
    /// <summary>The snoozes: what the replica's snooze rows fall back on, or, with no replica, the store under the
    /// observed snoozes itself.</summary>
    public required IChatSnoozes Snoozes { get; init; }

    // ---- Directory ----
    public required IContactBackend Contacts { get; init; }
    public required IGroupBackend Groups { get; init; }
    public required IGroupManagement GroupManagement { get; init; }

    // ---- Media ----
    public required IMediaReader MediaReader { get; init; }
    public required IAttachmentBackend Attachments { get; init; }
    /// <summary>Pictures and clips warmed in the server's cache: the parts that only ever touch the host's
    /// cache.</summary>
    public required IMediaPreparer MediaPreparer { get; init; }
    public required IIncomingCards IncomingCards { get; init; }
    public required ICaughtUpFeed CaughtUp { get; init; }

    // ---- Accounts ----
    /// <summary>The accounts the window lists.</summary>
    public required IChatBackend Accounts { get; init; }
    public required IMessengerAccount MessengerAccount { get; init; }
    public required IInstagramAccount InstagramAccount { get; init; }
    public required IGoogleMessagesAccount GoogleAccount { get; init; }
    public required IGoogleVoiceAccounts VoiceAccounts { get; init; }
    public required IHermesAccount HermesAccount { get; init; }
    /// <summary>The server's repeats, which the window offers only where the server's limits say it keeps them
    /// (ServerLimits.Repeats).</summary>
    public required IRepeatCommands Repeats { get; init; }

    // ---- The server and who is paired ----
    /// <summary>The host's helpers and cache sizes, for the window, the console and Settings.</summary>
    public required IServerDiagnostics Diagnostics { get; init; }
    /// <summary>Google paired, the key local data is filed under and the saved-message scopes.</summary>
    public required IServerIdentity Identity { get; init; }
    /// <summary>
    /// The profile keys the window and the Presentation services file things under. A server's follow
    /// <see cref="Identity"/>; the sample's are its fixture's, whose identity has none.
    /// </summary>
    public required IAccessTokenStore AccessTokens { get; init; }

    /// <summary>
    /// A server's port set: the proxies over <paramref name="client"/> and the pushed state it holds
    /// (<paramref name="state"/>). The host makes the three that carry its own choices: the messaging proxy (its log,
    /// and the copies it reads back), the media proxy (with its own media extras: drafted pictures, and stills for a
    /// server on the network) and the identity (where it remembers the last one). No proxy takes a real object:
    /// everything a port is asked crosses as a method or is read from the pushed state.
    /// </summary>
    public static ClientPorts Over(ProtocolClient client, ServerStateCache state, MessagingProxy messaging, MediaProxy media, StateIdentity identity)
    {
        var directory = new DirectoryProxy(client, state);
        return new ClientPorts
        {
            Sender = messaging, Actions = messaging, Mutations = messaging, ChatSettings = messaging, Deletion = messaging, Peek = messaging, Connections = messaging,
            Reader = messaging, ReadState = messaging, HistoryWindows = messaging,
            // The proxy states the admission on the wire under the private-reading gate (IAdmittedTypingService).
            Typing = new TypingProxy(client, state),
            // A subscription to the server's event log.
            Events = new RealtimeFeedProxy(client, state),
            ArchiveSearch = new SearchProxy(client),
            KeptHistory = new KeptHistoryProxy(client),
            Snoozes = new SnoozeProxy(client),
            Contacts = directory, Groups = directory, GroupManagement = directory,
            MediaReader = media, Attachments = media,
            MediaPreparer = new MediaPrepareProxy(client), IncomingCards = new IncomingCardsProxy(client), CaughtUp = new CaughtUpProxy(state),
            // The account ports read their snapshots from the pushed state and send their actions over the wire as
            // journaled mutations.
            Accounts = new ChatBackendProxy(client),
            MessengerAccount = new MessengerAccountProxy(client, state), InstagramAccount = new InstagramAccountProxy(client, state),
            GoogleAccount = new GoogleMessagesAccountProxy(client, state), VoiceAccounts = new GoogleVoiceAccountsProxy(client, state),
            HermesAccount = new HermesAccountProxy(client, state),
            // A host that keeps none answers not supported.
            Repeats = new RepeatsProxy(client),
            Diagnostics = new ServerDiagnosticsProxy(client),
            // A server keeps its own keyed token store, so only the client's IAccessTokenStore follows the state.
            Identity = identity, AccessTokens = new IdentityAccessTokens(identity),
        };
    }
}
