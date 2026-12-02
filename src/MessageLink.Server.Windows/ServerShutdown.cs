using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server.Windows;

/// <summary>
/// How long a stop on <see cref="ShutdownBudget.Normal"/> can take at worst, which is what
/// <c>MessageLinkServer.exe --quit</c> waits for and what <c>Stop-MessageLink.ps1</c> allows a server before it stops
/// it by force: the restore's wait (the sends bound), the pipe (its listener, the clients' drain on the sends bound,
/// and the closes: <see cref="PipeServer.WorstStop"/>), the providers' shutdown (<see cref="ShutdownBudget.Total"/>),
/// the event log's close (2 s) and 5 s of slack. Forty-five seconds; a harness check fails if a bound changes without
/// this.
/// </summary>
internal static class ServerStopBounds
{
    public static TimeSpan WorstCase { get; } = ShutdownBudget.Normal.Sends + PipeServer.WorstStop + ShutdownBudget.Normal.Sends + ShutdownBudget.Normal.Total + TimeSpan.FromSeconds(7);
}

/// <summary>
/// <c>host.shutdown</c> for the server: the app's Quit asking the server it started to stop. It is
/// <c>MessageLinkServer.exe --quit</c> for a client on the pipe, so the same rule holds: a send still waiting for its
/// answer is not cut off (<see cref="ServerShutdownOutcomes.Busy"/>; the client waits and asks again). A server started
/// on its own (no <c>--owner</c>) is nobody's to stop from the pipe, and says so.
/// </summary>
internal sealed class ServerShutdown(bool owned, Func<string?> refuse, Action<string> stop, Action<string> log) : IServerShutdown
{
    public Task<ServerShutdownResult> RequestAsync(CancellationToken cancellationToken = default)
    {
        if (!owned)
        {
            log("shutdown request refused reason=headless");
            return Task.FromResult(new ServerShutdownResult(ServerShutdownOutcomes.Refused));
        }
        if (refuse() is { } reason)
        {
            log($"shutdown request refused reason={reason}");
            return Task.FromResult(new ServerShutdownResult(ServerShutdownOutcomes.Busy));
        }
        log("shutdown request outcome=closing");
        // Begun, not finished: the stop closes the connection this answer goes out on, and waits for the answer to be
        // written before it does.
        stop("host_shutdown");
        return Task.FromResult(new ServerShutdownResult(ServerShutdownOutcomes.Stopping));
    }
}
