using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// Send later's client half: the record of sends that may not have gone (<see cref="InterruptedSends"/>), the scheduled
/// module the window draws and commands (<see cref="ScheduledSends"/>, which records into it), and, over a server's
/// connection, the reconcile that asks the server about the sends an earlier run left unknown. Made only here, in this
/// order and over the same parts: by the composed client (<see cref="ComposedClient.SendLater"/>), and by what stands
/// in for one where there is no connection to compose over (the checks' rigs, the layout probe). A harness check holds
/// every other file to that.
/// </summary>
internal sealed class SendLater : IDisposable
{
    private readonly ReconcileWiring? reconcile;

    /// <param name="state">This device's protected store; none keeps nothing past the run (the layout probe).</param>
    /// <param name="dispatcher">The interface thread: where the engine runs and the window draws, and where a server's
    /// answer about a lost send is applied.</param>
    /// <param name="accountOf">How a conversation names its account (the window's: the Messenger account it is listed
    /// under); none where no conversation needs it.</param>
    /// <param name="server">The server's schedule and its record of unsettled sends, for a client of a server; none
    /// otherwise.</param>
    /// <param name="connection">The connection to that server, which says what became of a send whose answer was lost
    /// and is asked about an earlier run's.</param>
    public SendLater(Outbox outbox, IMessageSender sender, IMessageActions? actions = null, PrivateState? state = null, IUiDispatcher? dispatcher = null,
        Action<string>? log = null, TimeProvider? clock = null, Func<string, Task<string?>>? accountOf = null, IScheduledServer? server = null,
        ProtocolClient? connection = null)
    {
        Connection = connection;
        Interrupted = new InterruptedSends(outbox, sender, state, connection, dispatcher, server);
        scheduled = new(() => new ScheduledSends(outbox, sender, actions, state, Interrupted, clock, dispatcher, log, accountOf, server));
        if (connection is not null) reconcile = new ReconcileWiring(Interrupted, connection.Reconcile);
    }

    // Made the first time it is asked for, never with the interrupted sends: the window makes those as it starts, for
    // the reconcile, while the schedule follows the link from the moment it exists and may fire once custody is this
    // PC's, which must wait for the window to start it (App.StartScheduling).
    private readonly Lazy<ScheduledSends> scheduled;

    public InterruptedSends Interrupted { get; }
    /// <summary>The connection it reconciles over and takes lost sends' outcomes from; none over state.db.</summary>
    public ProtocolClient? Connection { get; }
    public ScheduledSends Scheduled => scheduled.Value;

    /// <summary>The reconcile first, then the schedule (if it was made), which records into the interrupted sends, then
    /// those. Each does nothing a second time.</summary>
    public void Dispose()
    {
        reconcile?.Dispose();
        if (scheduled.IsValueCreated) scheduled.Value.Dispose();
        Interrupted.Dispose();
    }
}

/// <summary>
/// The sends an earlier run left unknown, asked about once after the connection is made: whenever
/// <c>InterruptedSends</c> has read what it carries, the operation ids in it go to
/// <see cref="ProtocolClient.Reconcile"/>, each id once in this run. The server's answer reaches the carried list
/// through <see cref="IOperationOutcomes"/> (the client is that, and <c>InterruptedSends</c> listens): done settles
/// through the lookups, failed and unknown keep the warning. A lookup only; nothing is sent again.
/// </summary>
internal sealed class ReconcileWiring : IDisposable
{
    private readonly Action<IEnumerable<string>> reconcile;
    private readonly Action detach;
    private readonly HashSet<string> asked = new(StringComparer.Ordinal);

    public ReconcileWiring(InterruptedSends carried, Action<IEnumerable<string>> reconcile)
    {
        this.reconcile = reconcile;
        void Loaded(object? sender, IReadOnlyList<string> ids) => Ask(ids);
        carried.Loaded += Loaded;
        detach = () => carried.Loaded -= Loaded;
        // Already read before this was wired: the ids it holds are asked about now.
        Ask(carried.OperationIds);
    }

    private void Ask(IEnumerable<string> ids)
    {
        string[] fresh;
        lock (asked) fresh = [.. ids.Where(id => !string.IsNullOrEmpty(id) && asked.Add(id))];
        if (fresh.Length > 0) reconcile(fresh);
    }

    public void Dispose() => detach();
}
