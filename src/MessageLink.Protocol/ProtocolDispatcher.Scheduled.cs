using System.Text.Json;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

// scheduled.create, edit, cancel and sendNow (ProtocolMethods.Scheduled.cs): journaled mutations like any other, so a
// repeat of one operation id answers the first answer and a lost answer is settled with ops.status. What each does to
// the schedule, and its once-only rules, are the server's schedule's (ServerScheduledSends); nothing is logged here.
public sealed partial class ProtocolDispatcher
{
    private static Dictionary<string, Route> AddScheduledRoutes(Dictionary<string, Route> routes)
    {
        // An older client's limits (ScheduledClientLimits) hold through the schedule: one below 31 neither schedules,
        // rewrites nor sends early a message to Hermes, and one below 37 does not take back a message with files, which
        // it would lose. A cancel only stops one, so it stays open to every client.
        routes[ProtocolMethods.ScheduledCreate] = Limited(Mutation<IScheduledCommands, ScheduledCreateParams, ScheduledAnswer>(s => s.Scheduled, (port, p, ct) => port.CreateAsync(p, ct)),
            (IScheduledCommands port, ScheduledCreateParams p, ScheduledClientLimits limits, CancellationToken ct) => limits.RefusesChat(p.ChatId)
                ? Task.FromResult(new ScheduledAnswer(ScheduledStatuses.Refused, Message: limits.ChatRefusal)) : port.CreateAsync(p, ct));
        routes[ProtocolMethods.ScheduledEdit] = Limited(Mutation<IScheduledCommands, ScheduledCommandParams, ScheduledAnswer>(s => s.Scheduled, (port, p, ct) => port.EditAsync(p, ct)),
            (IScheduledCommands port, ScheduledCommandParams p, ScheduledClientLimits limits, CancellationToken ct) => port.EditAsync(p, limits, ct));
        routes[ProtocolMethods.ScheduledCancel] = Mutation<IScheduledCommands, ScheduledCommandParams, ScheduledAnswer>(s => s.Scheduled, (port, p, ct) => port.CancelAsync(p, ct));
        routes[ProtocolMethods.ScheduledSendNow] = Limited(Mutation<IScheduledCommands, ScheduledCommandParams, ScheduledAnswer>(s => s.Scheduled, (port, p, ct) => port.SendNowAsync(p, ct)),
            (IScheduledCommands port, ScheduledCommandParams p, ScheduledClientLimits limits, CancellationToken ct) => port.SendNowAsync(p, limits, ct));
        routes[ProtocolMethods.RefusedDismiss] = Mutation<IScheduledCommands, RefusedDismissParams, Done>(s => s.Scheduled, (port, p, ct) => port.DismissAsync(p, ct));
        return routes;
    }

    /// <summary>What a connection at <paramref name="negotiated"/> may not do to the schedule; null from
    /// <see cref="ProtocolVersion.ScheduledFiles"/>, which may do everything.</summary>
    internal static ScheduledClientLimits? ScheduledLimitsAt(int negotiated) => negotiated >= ProtocolVersion.ScheduledFiles ? null
        : new(negotiated < ProtocolVersion.Hermes ? HermesIds.Owns : static _ => false, HermesNeedsUpdate, RefusesFiles: true);

    // A command from an older client is answered refused where its limits say, which every client shows as not kept,
    // rather than an error a client could read as an unknown outcome. A create names its conversation; an edit or a
    // send-now is looked at by the schedule under the message's own gate (`limited`), since a concurrent cancel can
    // take the message out of the list while its save is pending and put it back when the save fails.
    private static Route Limited<TParams>(Route route, Func<IScheduledCommands, TParams, ScheduledClientLimits, CancellationToken, Task<ScheduledAnswer>> limited) where TParams : class
    {
        var prepare = route.Prepare ?? throw new InvalidOperationException("not a mutation");
        return route with
        {
            Prepare = (connection, services, request) =>
            {
                var prepared = prepare(connection, services, request);
                if (ScheduledLimitsAt(connection.negotiated) is not { } limits || services.Scheduled is not { } port) return prepared;
                var parameters = ReadParams<TParams>(request);
                return prepared with
                {
                    Call = async cancellationToken =>
                        JsonSerializer.SerializeToUtf8Bytes(await limited(port, parameters, limits, cancellationToken).ConfigureAwait(false), ProtocolJson.Options),
                };
            },
        };
    }
}
