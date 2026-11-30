using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// A client of a server reads the server's repeats here (protocol 31): host-written <c>repeat:&lt;H(profile, id)&gt;</c> rows of the replica, one
/// <see cref="RepeatingSend"/> each, as <see cref="ScheduledServerLink"/> reads the scheduled sends. Nothing is written here; a repeat changes only
/// through <c>repeats.create</c> and <c>repeats.cancel</c>, which the server answers by rewriting its rows. The
/// window's conversation view and mlink both read them here: a repeat is a valid one in a Hermes conversation, under the signed-in profile
/// (<see cref="HermesThreads.ReadRow"/>). Made only over a replica: elsewhere there is none and no repeat is offered.
/// </summary>
internal sealed class RepeatServerLink : IDisposable
{
    /// <summary>The server's repeats among the replica's rows (<see cref="HermesThreads.ReadRow"/>), each under the key its own id gives it.</summary>
    internal static readonly ReplicaCategory<RepeatingSend> Repeats = ReplicaCategory<RepeatingSend>.Shared(SharedCategories.Repeat, HermesThreads.ReadRow, repeat => repeat.Id);
    private readonly ReplicatedStateStore replica;
    private readonly IAccessTokenStore tokens;

    public RepeatServerLink(ReplicatedStateStore replica, IAccessTokenStore tokens)
    {
        this.replica = replica; this.tokens = tokens;
        replica.RemoteChanged += OnRemoteChanged;
    }

    public event EventHandler? RowsChanged;

    private void OnRemoteChanged(object? sender, SharedRowsChange change)
    {
        if (!change.Keys.Any(Repeats.Holds)) return;
        try { RowsChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a listener that fails must not stop the replica */ }
    }

    public async Task<IReadOnlyList<RepeatingSend>> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) return [];
        return HermesThreads.InTimeOrder((await Repeats.RowsAsync(replica, profile, cancellationToken).ConfigureAwait(false)).Select(row => row.Value));
    }

    public void Dispose() => replica.RemoteChanged -= OnRemoteChanged;
}
