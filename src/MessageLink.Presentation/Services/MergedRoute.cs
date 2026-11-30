using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>Why a merged conversation's text goes through the member it does, strongest first.</summary>
public enum MergedRouteBasis
{
    /// <summary>"Always send with" this member, and its service is there.</summary>
    Pinned,
    /// <summary>The pinned member's service waits on the user, and no other member can take a text: sending waits for it.</summary>
    PinnedOnly,
    /// <summary>The member chosen in Send using, which no newer incoming message has ended.</summary>
    Chosen,
    /// <summary>The member the person's newest loaded message came through.</summary>
    Answered,
    /// <summary>The only member that can take a text.</summary>
    Only,
    /// <summary>The member whose list preview is the person's, newer than anything else any member shows.</summary>
    Previewed,
    /// <summary>The member with the person's newest list preview, while another member shows something newer, behind which theirs could sit.</summary>
    NewestPreview,
    /// <summary>No member's preview is the person's: the most recently active one.</summary>
    MostRecent,
}

/// <summary>
/// The member a merged conversation's text goes through: one rule for the window's composer and mlink, so both pick the same member from the same facts. A
/// person's message counts only when it is a real incoming one (<see cref="MergedConversations.IsIncoming"/>, owner 2026-11-29). Where nothing proves
/// which member the person last wrote from (<see cref="Proven"/> false) the window still takes <see cref="Chat"/>, which the person sees and can change,
/// and mlink asks rather than send at once.
/// </summary>
/// <param name="WaitingPin">The pinned member passed over while its service waits on the user.</param>
public sealed record MergedRoute(ChatSummary Chat, MergedRouteBasis Basis, ChatSummary? WaitingPin)
{
    /// <summary>The route is settled by a setting or by where the person provably last wrote from.</summary>
    public bool Proven => Basis is not (MergedRouteBasis.NewestPreview or MergedRouteBasis.MostRecent);

    /// <summary>Taken from the list's previews alone: the window looks back through older pages before settling on it.</summary>
    public bool FromPreviews => Basis is MergedRouteBasis.Previewed or MergedRouteBasis.NewestPreview or MergedRouteBasis.MostRecent;

    /// <param name="group">The merge, whose pin and Send using choice are read and never changed.</param>
    /// <param name="routes">The members a text can go through: no call record, nothing read-only.</param>
    /// <param name="needsSignIn">A member whose service has stopped and waits on the user (<see cref="MergedConversations.NeedsSignIn"/>).</param>
    /// <param name="loaded">Messages loaded or seen for the conversation, in any order; only incoming ones on a route count.</param>
    /// <returns>Null when no member can take a text.</returns>
    public static MergedRoute? Choose(MergedConversation? group, IReadOnlyList<ChatSummary> routes, Func<ChatSummary, bool> needsSignIn,
        IEnumerable<ChatMessage> loaded)
    {
        if (routes.Count == 0) return null;
        // A pinned member that is not a route just now is passed over without being forgotten: only the user, its leaving the merge or its service signing
        // out ends a pin. Nowhere else to send from, it stays the route, and sending waits for its service.
        var pinned = group?.PinnedRoute is { } pin ? routes.FirstOrDefault(route => route.Id == pin.ChatId) : null;
        if (pinned is not null && !needsSignIn(pinned)) return new(pinned, MergedRouteBasis.Pinned, null);
        var usable = pinned is null ? routes : [.. routes.Where(route => !needsSignIn(route))];
        if (pinned is not null && usable.Count == 0) return new(pinned, MergedRouteBasis.PinnedOnly, null);
        if (group?.SendingRoute is { } manual && usable.FirstOrDefault(route => route.Id == manual.ChatId) is { } chosen)
            return new(chosen, MergedRouteBasis.Chosen, pinned);
        var answered = loaded.Where(message => MergedConversations.IsIncoming(message) && usable.Any(route => route.Id == message.ChatId))
            .OrderByDescending(message => message.Timestamp).ThenByDescending(message => message.SortKey, StringComparer.Ordinal).FirstOrDefault();
        if (answered is not null) return new(usable.First(route => route.Id == answered.ChatId), MergedRouteBasis.Answered, pinned);
        if (usable.Count == 1) return new(usable[0], MergedRouteBasis.Only, pinned);
        // A preview settles it only when it is provably the person's newest incoming message: no other member shows a line of the user's own (or
        // anything else) newer than it, behind which an incoming one could sit.
        if (usable.Where(route => MergedConversations.IsIncoming(route.Preview)).OrderByDescending(route => route.Preview!.Timestamp)
                .ThenBy(route => route.Id, StringComparer.Ordinal).FirstOrDefault() is { } latest)
        {
            var newer = usable.Any(route => !MergedConversations.IsIncoming(route.Preview) &&
                (route.Preview?.Timestamp ?? route.LastActivity ?? DateTimeOffset.MinValue) > latest.Preview!.Timestamp);
            return new(latest, newer ? MergedRouteBasis.NewestPreview : MergedRouteBasis.Previewed, pinned);
        }
        return new(usable.OrderByDescending(route => route.LastActivity).ThenBy(route => route.Id, StringComparer.Ordinal).First(),
            MergedRouteBasis.MostRecent, pinned);
    }
}
