using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

namespace MessageLink.Client;

/// <summary>
/// A client as <see cref="ClientComposition"/> composes it: one typed member per part, each made once, thread-safely,
/// the first time it is asked for, so a host pays only for what it uses and a part it never asks for writes nothing.
/// The order parts are made in is the host's. The members that exist only over a replica (<see cref="Replica"/>, the
/// preference rows' replica halves, <see cref="Followers"/>, <see cref="Scheduled"/>, <see cref="Repeats"/>) are null
/// over <c>state.db</c>, and <see cref="ReadHereMarks"/> is null where the list draws none.
/// </summary>
/// <remarks>
/// The composed client owns what it made and disposes each part once, the last made first, so nothing is disposed
/// before what was made over it. A host's container that hands the parts out disposes whatever its factories returned
/// too, as Microsoft's container does, and no registration opts out of that and stays lazy: the window disposes its
/// container first, newest first, so its own parts let go before the parts they were made over, and this after it. Each
/// part therefore does nothing when it is disposed a second time.
/// </remarks>
internal sealed class ComposedClient : IDisposable
{
    private readonly ClientPorts ports;
    private readonly ClientHost host;
    private readonly ClientLayout layout;
    private readonly ClientRows.Replica? over;
    private readonly object owning = new();
    private readonly List<IDisposable> owned = [];
    private bool disposed;

    private readonly Part<ReplicatedStateStore>? replicaPart;
    private readonly Part<IPrivateStateStore> store;
    private readonly Part<PrivateState> privateState;
    private readonly Part<ReplicaPreferenceSource>? preferenceSource;
    private readonly Part<ReplicaChatPreferences>? replicaPreferences;
    private readonly Part<ReplicaContactNames>? replicaNames;
    private readonly Part<ReplicaChatSnoozes>? replicaSnoozes;
    private readonly Part<ILocalChatPreferences> chatPreferences;
    private readonly Part<ILocalContactNames> contactNames;
    private readonly Part<ObservedChatSnoozes> snoozes;
    private readonly Part<MergedConversations> merges;
    private readonly Part<LabelStore> labels;
    private readonly Part<ReadHereMarks>? readHere;
    private readonly Part<SavedMessages> saved;
    private readonly Part<DraftOwners> draftOwners;
    private readonly Part<ComposerDrafts> drafts;
    private readonly Part<Outbox> outbox;
    private readonly Part<LocalSearchCatalog> catalog;
    private readonly Part<LocalPreferenceChatReader> sources;
    private readonly Part<IChatReader> reader;
    private readonly Part<SharedListChanges>? followers;
    private readonly Part<ScheduledServerLink>? scheduled;
    private readonly Part<RepeatServerLink>? repeats;
    private readonly Part<SendLater> sendLater;

    internal ComposedClient(ClientPorts ports, ClientRows rows, ClientLayout layout, ClientHost host, Func<ReplicatedStateStore, IPrivateStateStore>? wrapReplica)
    {
        this.ports = ports; this.layout = layout; this.host = host;
        over = rows as ClientRows.Replica;
        var tokens = ports.AccessTokens;
        if (over is { } from)
        {
            // A root that was used in process keeps its sends of unknown outcome: they are copied, read-only, when the
            // replica is made.
            replicaPart = new(this, () => new ReplicatedStateStore(layout.State, host.Protector, from.Client, tokens, host.Log, carryFrom: layout.CarryFrom));
            store = new(this, () => wrapReplica?.Invoke(Replica!) ?? Replica!);
            // The chat preferences, names and snoozes: rows of the replica, shared with the server's other clients,
            // once the server keeps them (protocol version 3); before that, and with an older server, this PC's own
            // files and the server's snoozes.*.
            preferenceSource = new(this, () => new ReplicaPreferenceSource(Replica!, host.Log));
            replicaPreferences = new(this, () => new ReplicaChatPreferences(preferenceSource.Value, new LocalChatPreferenceStore(layout.ChatPreferences), host.Log));
            replicaNames = new(this, () => new ReplicaContactNames(preferenceSource.Value, new LocalContactNameStore(layout.ContactNames, host.Protector)));
            replicaSnoozes = new(this, () => new ReplicaChatSnoozes(preferenceSource.Value, ports.Snoozes));
            chatPreferences = new(this, () => replicaPreferences.Value);
            contactNames = new(this, () => replicaNames.Value);
            snoozes = new(this, () => new ObservedChatSnoozes(replicaSnoozes.Value));
            // Another device's changes to those rows, the pinned order, the merges, the labels and, where the list
            // draws them, the read-here marks, reaching the list with no reload. The reader wires them (below); the
            // host attaches its list.
            followers = new(this, () => new SharedListChanges(Replica!, replicaPreferences.Value, replicaNames.Value, replicaSnoozes.Value, tokens, host.Log));
            // Scheduled sends as a client of a server that fires them (protocol 9): the rows are the replica's and the
            // changes are commands to the server; a server below 9 leaves this PC's own schedule as it was. Also the
            // server's record of its sends that may not have gone.
            scheduled = new(this, () => new ScheduledServerLink(Replica!, from.Client, from.Scheduled, tokens, host.Log));
            // The server's repeats (protocol 31), rows of the replica like the scheduled sends; changed only through
            // the port set's repeats.create and repeats.cancel.
            repeats = new(this, () => new RepeatServerLink(Replica!, tokens, ports.Repeats));
        }
        else
        {
            store = new(this, () => new SqlitePrivateStateStore(layout.State, host.Protector));
            chatPreferences = new(this, () => new LocalChatPreferenceStore(layout.ChatPreferences));
            contactNames = new(this, () => new LocalContactNameStore(layout.ContactNames, host.Protector));
            // The port set's own: the sample keeps its snoozes for its run.
            snoozes = new(this, () => new ObservedChatSnoozes(ports.Snoozes));
        }
        privateState = new(this, () => new PrivateState(store.Value, tokens));
        merges = new(this, () => new MergedConversations(privateState.Value, GoogleVoiceIds.TextRouteForCall, host.Clock));
        // A book that cannot be read is logged by the error's type alone.
        labels = new(this, () => new LabelStore(privateState.Value, error => host.Log($"labels load failed error={error}")));
        if (host.List.ReadHere is not ReadHereRole.None)
            readHere = new(this, () => new ReadHereMarks(privateState.Value, host.Reading(), host.ReadHereWriteDelay, followsOnly: host.List.ReadHere is ReadHereRole.Follows));
        saved = new(this, () => new SavedMessages(store.Value, host.Clock, host.SavedPhotos?.Invoke()));
        // A Messenger conversation's draft is filed under the account that wrote it (its ids name no account).
        draftOwners = new(this, () => new DraftOwners(ports.Identity, ports.MessengerAccount, privateState.Value, host.Log));
        drafts = new(this, () => new ComposerDrafts(draftOwners.Value));
        // A server over a connection says what became of a send whose answer was lost, applied on the interface thread.
        outbox = new(this, () => new Outbox(ports.Sender, outcomes: over?.Client, dispatcher: host.Dispatcher));
        // Send later over the outbox and the private state: over a replica, the server's schedule and its unsettled
        // sends (its link), and the connection that says what became of a lost send and is asked about an earlier
        // run's; over state.db, this PC's own schedule only.
        sendLater = new(this, () => new SendLater(outbox.Value, ports.Sender, ports.Actions, privateState.Value, host.Dispatcher, host.Log, host.Clock, host.AccountOf,
            scheduled?.Value, over?.Client));
        catalog = new(this, () => new LocalSearchCatalog());
        sources = new(this, MakeSources);
        reader = new(this, MakeReader);
    }

    // The port set's conversations with this PC's preferences, names and snoozes, under the search and the merges. Over
    // a replica it keeps the copies it read, so another device's change to a row is applied to them again; with no
    // followers it keeps nothing.
    private LocalPreferenceChatReader MakeSources()
    {
        var shared = followers?.Value;
        var sources = new LocalPreferenceChatReader(ports.Reader, chatPreferences.Value, ports.AccessTokens, contactNames.Value, snoozes.Value, clock: host.Clock,
            remembersSources: shared is not null);
        shared?.ReappliesWith(sources);
        return sources;
    }

    // The conversation list's reader: the port set's conversations with this PC's preferences, names and snoozes,
    // searched, merged, and the merged rows' own preferences on top. Source metadata keeps the local names and read
    // preferences; the outer layer applies only the new parent row's own preferences, without reading every source's
    // twice.
    private IChatReader MakeReader()
    {
        var preferences = chatPreferences.Value;
        var names = contactNames.Value;
        var observed = snoozes.Value;
        var tokens = ports.AccessTokens;
        var shared = followers?.Value;
        var sources = this.sources.Value;
        var searched = new LocalSearchChatReader(sources, catalog.Value, tokens, host.Log);
        // The window's merged reads read ahead and are timed in its log; mlink's list reads only what it reads.
        var merged = new MergedChatReader(searched, merges.Value) { Timed = host.List.ReadsAhead ? host.Log : null, ReadsAhead = host.List.ReadsAhead };
        var reader = new LocalPreferenceChatReader(merged, preferences, tokens, names, observed, mergedOnly: true, clock: host.Clock);
        // The merges, the labels and the read-here marks another device's changes reach, followed once the list reads:
        // what it left out of this one's is said in the list's notice. The merges' open headers take each merge as this
        // reader reads it.
        shared?.Follows(merges.Value, labels.Value, readHere?.Value, reader);
        return reader;
    }

    /// <summary>The port set the client was composed over.</summary>
    public ClientPorts Ports => ports;
    /// <summary>The paths it opens.</summary>
    public ClientLayout Layout => layout;

    /// <summary>The replica of the server's shared rows; null over <c>state.db</c>.</summary>
    public ReplicatedStateStore? Replica => replicaPart?.Value;
    /// <summary>The store under the private state: the replica (or, in a check, what wraps it), or
    /// <c>state.db</c>.</summary>
    public IPrivateStateStore Store => store.Value;
    public PrivateState PrivateState => privateState.Value;
    public ReplicaPreferenceSource? PreferenceSource => preferenceSource?.Value;
    public ReplicaChatPreferences? ReplicaChatPreferences => replicaPreferences?.Value;
    public ReplicaContactNames? ReplicaContactNames => replicaNames?.Value;
    public ReplicaChatSnoozes? ReplicaChatSnoozes => replicaSnoozes?.Value;
    /// <summary>The chat preferences: the replica's rows over their fallback files, or the files themselves.</summary>
    public ILocalChatPreferences ChatPreferences => chatPreferences.Value;
    /// <summary>The names for people, likewise.</summary>
    public ILocalContactNames ContactNames => contactNames.Value;
    /// <summary>The snoozes, announcing every change (the window's snooze reminders follow it).</summary>
    public ObservedChatSnoozes Snoozes => snoozes.Value;
    public MergedConversations Merges => merges.Value;
    public LabelStore Labels => labels.Value;
    /// <summary>This PC's read-here marks; null where the list draws none.</summary>
    public ReadHereMarks? ReadHereMarks => readHere?.Value;
    public SavedMessages SavedMessages => saved.Value;
    public DraftOwners DraftOwners => draftOwners.Value;
    public ComposerDrafts ComposerDrafts => drafts.Value;
    public Outbox Outbox => outbox.Value;
    public LocalSearchCatalog SearchCatalog => catalog.Value;
    /// <summary>The conversation list's reader.</summary>
    public IChatReader Reader => reader.Value;
    /// <summary>The reader under the search and the merges, which over a replica keeps what it read: for the checks,
    /// which look at what it keeps.</summary>
    internal LocalPreferenceChatReader SourceReader => sources.Value;
    /// <summary>Another device's changes, for the host's list to follow; null over <c>state.db</c>.</summary>
    public SharedListChanges? Followers => followers?.Value;
    /// <summary>The server's scheduled sends and its unsettled ones; null over <c>state.db</c>.</summary>
    public ScheduledServerLink? Scheduled => scheduled?.Value;
    /// <summary>The server's repeats; null over <c>state.db</c>.</summary>
    public RepeatServerLink? Repeats => repeats?.Value;
    /// <summary>Send later's client half: the scheduled sends, the interrupted sends and, over a replica, the
    /// reconcile.</summary>
    public SendLater SendLater => sendLater.Value;

    /// <summary>Raised once for each part this client disposes, after it is disposed. For the checks, which count
    /// it.</summary>
    internal event Action<object>? Released;

    // False for a part made as this client was being disposed: it is let go at once, as the rest were, and never handed
    // out.
    private bool Own(object part)
    {
        lock (owning)
        {
            if (disposed)
            {
                (part as IDisposable)?.Dispose();
                return false;
            }
            // A part over another (the private-reading store over the replica, the preferences over their rows) is the
            // same object only once.
            if (part is IDisposable disposable && !owned.Any(held => ReferenceEquals(held, disposable))) owned.Add(disposable);
            return true;
        }
    }

    public void Dispose()
    {
        IDisposable[] release;
        lock (owning)
        {
            if (disposed) return;
            disposed = true;
            release = [.. owned];
            owned.Clear();
        }
        for (var i = release.Length - 1; i >= 0; i--)
        {
            try
            {
                release[i].Dispose();
                // Only a dispose that finished counts as released.
                Released?.Invoke(release[i]);
            }
            catch (Exception failure) { host.Log($"client dispose failed part={release[i].GetType().Name} error={failure.GetType().Name}"); }
        }
    }

    // One part: made once, under its own lock, the first time it is asked for. A failed make is not kept, so the next
    // ask tries again, as a container's factory would. The parts form no cycle, so a part made inside another's make
    // takes only its own lock.
    private sealed class Part<T>(ComposedClient owner, Func<T> make) where T : class
    {
        private readonly object gate = new();
        private T? value;

        public T Value
        {
            get
            {
                // Nothing is handed out once the client is disposed, as a disposed container resolves nothing.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref owner.disposed), owner);
                if (Volatile.Read(ref value) is { } made) return made;
                T part;
                lock (gate)
                {
                    if (value is { } again) part = again;
                    else
                    {
                        part = make();
                        if (!owner.Own(part)) throw new ObjectDisposedException(nameof(ComposedClient));
                        Volatile.Write(ref value, part);
                    }
                }
                // A dispose that began once the part was owned has let it go already: it is not handed out, to this
                // caller or one that waited on the lock.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref owner.disposed), owner);
                return part;
            }
        }
    }
}
