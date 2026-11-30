using System.Security.Cryptography;
using System.Text;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>Why Send asks first in a merged conversation.</summary>
public enum RouteAskKind
{
    /// <summary>The message would leave by another service than the last one sent here.</summary>
    Change,
    /// <summary>"Always use" holds the route, and the person's last message came by another service. Asked once per pin, on each device.</summary>
    PinReminder,
}

/// <summary>Words of the card, with the services in them marked so a view can draw each in its service's colour.</summary>
/// <param name="Network">Set on a service's name: its network, for its colour.</param>
/// <param name="Transport">With <paramref name="Network"/>: Google's route (RCS, SMS, MMS), which picks Google's colour.</param>
public sealed record RouteAskWords(string Text, string? Network = null, string? Transport = null);

/// <summary>What Send asks before a merged conversation's message goes (#236): the route it would take, and the one it is set against.</summary>
/// <param name="Route">The selected route, which the message goes by once confirmed.</param>
/// <param name="Other">The route of the last message sent (<see cref="RouteAskKind.Change"/>), or of the person's last message (<see cref="RouteAskKind.PinReminder"/>).</param>
/// <param name="ReminderKey">For a reminder: the one-way tag its seen state is kept under on this device.</param>
public sealed record RouteAsk(RouteAskKind Kind, ConversationMember Route, string RouteTransport, ConversationMember Other, string OtherTransport,
    IReadOnlyList<ConversationMember> Routes, string? ReminderKey)
{
    public string RouteName => RouteConfirmation.Name(Route, Routes, RouteTransport);
    public string OtherName => RouteConfirmation.Name(Other, Routes, OtherTransport);

    /// <summary>"Send with Messenger?"</summary>
    public IReadOnlyList<RouteAskWords> Title => [new("Send with "), new(RouteName, Route.Network, RouteTransport), new("?")];

    /// <summary>The line under the title: what the route is set against, and for a reminder, why nothing moved it.</summary>
    public IReadOnlyList<RouteAskWords> Line(string person) => Kind == RouteAskKind.Change
        ? [new("Your last message went by "), new(OtherName, Other.Network, OtherTransport), new(".")]
        : [new($"\"Always use\" is on for {person}. Their last message came by "), new(OtherName, Other.Network, OtherTransport), new(".")];

    /// <summary>The card's checkbox, which also keeps the route (<see cref="RouteAskKind.Change"/> only); the picker's own words for it.</summary>
    public string KeepWords(string person) => Route.AlwaysUseFor(Routes, person);

    /// <summary>All of it in one line, for the card's spoken name and the log-free announcement.</summary>
    public string Spoken(string person) => string.Concat(Title.Select(w => w.Text)) + " " + string.Concat(Line(person).Select(w => w.Text));
}

/// <summary>
/// Whether Send asks before a merged conversation's message goes (#236, owner 2026-11-30). The view only shows the card and carries the answer
/// back. Android keeps the same rule in Kotlin (RouteConfirmation.kt).
/// </summary>
public static class RouteConfirmation
{
    /// <param name="routes">The merged conversation's routes (Send using's members); fewer than two never asks.</param>
    /// <param name="selectedId">The route the message would go by.</param>
    /// <param name="routeTransport">The composer's expected route for it (RCS, SMS, MMS), or empty.</param>
    /// <param name="shown">The conversation's rows: every member's, whatever the history is filtered to.</param>
    /// <param name="sending">This PC's sends not yet settled, drawn or not: one on its way counts as sent, so two quick sends ask once.</param>
    /// <param name="replying">A reply's route is the quoted message's and is never asked about.</param>
    /// <param name="pin">The merged conversation's "Always use", if any.</param>
    /// <param name="reminderSeen">Whether this device has had the reminder for a tag confirmed already.</param>
    /// <remarks>
    /// Only what is loaded counts: a last message sent, or heard, before the loaded page is not looked for, and nothing is asked then (as for a
    /// conversation where nothing was sent yet). Paging back for it would hold Send on a read.
    /// </remarks>
    public static RouteAsk? Ask(IReadOnlyList<ConversationMember> routes, string? selectedId, string routeTransport, IEnumerable<ChatMessage> shown,
        IEnumerable<OutgoingMessage> sending, bool replying, string mergedId, PinnedSendingRoute? pin, Func<string, bool> reminderSeen)
    {
        if (replying || routes.Count < 2 || routes.FirstOrDefault(m => m.Id == selectedId) is not { } route) return null;
        bool OnRoute(string chatId) => routes.Any(r => r.Id == chatId);
        var rows = shown.Where(m => OnRoute(m.ChatId)).OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.SortKey, StringComparer.Ordinal);
        if (pin?.ChatId == route.Id)
        {
            // Pinned, the route moves only when the person moves it: no change to ask about. Once per pin, though, it says the person wrote by
            // another service (another of the same service's numbers is not that; Google's RCS and SMS are one service).
            if (rows.FirstOrDefault(MergedConversations.IsIncoming) is not { } heard) return null;
            var from = routes.First(r => r.Id == heard.ChatId);
            var key = ReminderKey(mergedId, pin);
            return from.Network == route.Network || reminderSeen(key) ? null
                : new(RouteAskKind.PinReminder, route, routeTransport, from, Transport(from, heard), routes, key);
        }
        var newest = rows.Where(IsSent).Select(m => (m.ChatId, m.Timestamp, Message: (ChatMessage?)m))
            .Concat(sending.Where(s => s.State != OutgoingState.Rejected && OnRoute(s.ChatId)).Select(s => (s.ChatId, Timestamp: s.CreatedAt, Message: (ChatMessage?)null)))
            .OrderByDescending(s => s.Timestamp).FirstOrDefault();
        if (newest.ChatId is null) return null;
        var last = routes.First(r => r.Id == newest.ChatId);
        return SameRoute(last, route) ? null
            : new(RouteAskKind.Change, route, routeTransport, last, newest.Message is { } sent ? Transport(last, sent) : "", routes, null);
    }

    /// <summary>
    /// One route for this rule: the same conversation, or two of Google's at one known number (its RCS and SMS threads), between which the phone
    /// decides. A number not known is not taken to be the same one: that asks.
    /// </summary>
    public static bool SameRoute(ConversationMember a, ConversationMember b) => a.Id == b.Id ||
        a.Network == Google && b.Network == Google && a.Detail is not null && a.Detail == b.Detail;

    /// <summary>A route in the composer's own words ("Google Messages · RCS", "Google Voice · (202) 555-0182"), as its empty box names it.</summary>
    public static string Name(ConversationMember member, IEnumerable<ConversationMember> routes, string transport) =>
        ComposeTransport.Placeholder(member, routes, transport, false);

    /// <summary>The one-way tag a pin's reminder is kept under: the conversation, the pinned route and when it was pinned, so pinning again asks again.</summary>
    public static string ReminderKey(string mergedId, PinnedSendingRoute pin) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{mergedId}\n{pin.ChatId}\n{pin.PinnedAt.UtcTicks}")))[..16].ToLowerInvariant();

    private const string Google = "Google Messages";

    // A service's message of the user's that went: not a scheduled one, not one it says failed. This PC's sends not settled are the outbox's
    // (sending), at the moment they were made: their drawn rows are placed for the eye (PendingRows) and are filtered with the history.
    private static bool IsSent(ChatMessage m) => m is { IsOutgoing: true, IsDeleted: false, IsHidden: false } && m.Type != "system" &&
        !PendingRows.IsLocal(m) && m.Delivery.SendState is not ("FAIL_RETRIABLE" or "FAIL_PERMANENT");

    private static string Transport(ConversationMember member, ChatMessage message) =>
        member.Network == Google ? ComposeTransport.Label(message.Transport, message.Attachments.Count > 0, true) : "";
}
