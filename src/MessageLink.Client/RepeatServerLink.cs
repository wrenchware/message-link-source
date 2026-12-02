using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>How a repeat's create or cancel ended. Refused and Offline changed nothing; Unknown may or may not have,
/// and is never asked again.</summary>
internal enum RepeatOutcome { Done, Refused, Offline, Unsupported, Unknown }

/// <summary>A repeat command's outcome, with the server's own words when it refused, and when a created repeat next
/// fires.</summary>
internal sealed record RepeatResult(RepeatOutcome Outcome, string? Message = null, DateTimeOffset? NextDue = null);

/// <summary>
/// The server's repeats (protocol 31), for the window's conversation view and mlink alike: whether a conversation is
/// offered them, its repeats, and their create and cancel. The rows are host-written
/// <c>repeat:&lt;H(profile, id)&gt;</c> rows of the replica, one <see cref="RepeatingSend"/> each, as
/// <see cref="ScheduledServerLink"/> reads the scheduled sends; a repeat changes only through <c>repeats.create</c> and
/// <c>repeats.cancel</c>, which the server answers by rewriting its rows. A repeat is a valid one in a Hermes
/// conversation, under the signed-in profile (<see cref="HermesThreads.ReadRow"/>). Made only over a replica: elsewhere
/// there is none and no repeat is offered.
/// </summary>
/// <remarks>
/// Each command is asked once under one operation id and never again. Its outcome is sorted here, so both hosts tell a
/// person the same thing: the server's clear refusal and "not connected" changed nothing; anything else (an answer lost
/// on the way, an error the server didn't give) is unknown, as a retry could make a second repeat. Each host words the
/// outcome itself.
/// </remarks>
internal sealed class RepeatServerLink : IDisposable
{
    /// <summary>The server's repeats among the replica's rows (<see cref="HermesThreads.ReadRow"/>), each under the key
    /// its own id gives it.</summary>
    internal static readonly ReplicaCategory<RepeatingSend> Repeats = ReplicaCategory<RepeatingSend>.Shared(SharedCategories.Repeat, HermesThreads.ReadRow, repeat => repeat.Id);
    private readonly ReplicatedStateStore replica;
    private readonly IAccessTokenStore tokens;
    private readonly IRepeatCommands commands;

    public RepeatServerLink(ReplicatedStateStore replica, IAccessTokenStore tokens, IRepeatCommands commands)
    {
        this.replica = replica; this.tokens = tokens; this.commands = commands;
        replica.RemoteChanged += OnRemoteChanged;
    }

    public event EventHandler? RowsChanged;

    private void OnRemoteChanged(object? sender, SharedRowsChange change)
    {
        if (!change.Keys.Any(Repeats.Holds)) return;
        try { RowsChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a listener that fails must not stop the replica */ }
    }

    /// <summary>Whether <paramref name="chatId"/> is offered repeats: a Hermes conversation, on a server whose
    /// <paramref name="limits"/> say it keeps them.</summary>
    public static bool Offers(string? chatId, ServerLimits? limits) => limits?.Repeats == true && HermesThreads.Is(chatId);

    /// <summary>The repeats of <paramref name="chatId"/>, in time order; none when nothing is signed in.</summary>
    public async Task<IReadOnlyList<RepeatingSend>> ReadAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (await NotificationIdentity.ProfileAsync(tokens, cancellationToken).ConfigureAwait(false) is not { } profile) return [];
        return HermesThreads.InTimeOrder((await Repeats.RowsAsync(replica, profile, cancellationToken).ConfigureAwait(false))
            .Select(row => row.Value).Where(repeat => repeat.ChatId == chatId));
    }

    public Task<RepeatResult> CreateAsync(string chatId, string text, int days, int minute, CancellationToken cancellationToken = default) =>
        AskAsync(() => commands.CreateAsync(new(ProtocolClient.NewOperationId(), chatId, text, days, minute), cancellationToken));

    public Task<RepeatResult> CancelAsync(string id, CancellationToken cancellationToken = default) =>
        AskAsync(() => commands.CancelAsync(new(ProtocolClient.NewOperationId(), id), cancellationToken));

    private static async Task<RepeatResult> AskAsync(Func<Task<RepeatAnswer>> call)
    {
        try
        {
            var answer = await call().ConfigureAwait(false);
            // Only an answer that says refused is one: a status this build does not know says nothing certain about
            // whether the repeat was made.
            return answer.Status switch
            {
                RepeatStatuses.Done => new(RepeatOutcome.Done, NextDue: answer.NextDue),
                RepeatStatuses.Refused => new(RepeatOutcome.Refused, Words(answer.Message)),
                _ => new(RepeatOutcome.Unknown),
            };
        }
        catch (Exception failure) { return Sorted(failure); }
    }

    /// <summary>What a command that threw means for the repeat.</summary>
    internal static RepeatResult Sorted(Exception failure) => failure switch
    {
        SendException { OutcomeUnknown: true } lost => new(RepeatOutcome.Unknown, Words(lost.Message)),
        // The server said it went through, though what came after failed: never asked again.
        SendException { Done: true } => new(RepeatOutcome.Done),
        // The server said it did not do it.
        SendException refused => new(RepeatOutcome.Refused, Words(refused.Message)),
        // Not connected, or the connection ended before the request was handed over: certainly nothing was done.
        BackendException { Failure: BackendFailure.Unavailable } offline => new(RepeatOutcome.Offline, Words(offline.Message)),
        BackendException refused => new(RepeatOutcome.Refused, Words(refused.Message)),
        NotSupportedException => new(RepeatOutcome.Unsupported),
        // Refused here, before anything was asked.
        ArgumentException refused => new(RepeatOutcome.Refused, Words(refused.Message)),
        _ => new(RepeatOutcome.Unknown),
    };

    private static string? Words(string? message) => message is { Length: > 0 } ? message : null;

    public void Dispose() => replica.RemoteChanged -= OnRemoteChanged;
}
