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

/// <summary>The last message sent through a merged conversation's routes.</summary>
/// <param name="Message">The service's own row; null for a send of this device's still on its way, which counts as sent.</param>
public sealed record MergedSent(string ChatId, DateTimeOffset At, ChatMessage? Message);

/// <summary>Older pages of a merged conversation's history, from <paramref name="cursor"/> back: the one seam of <see cref="MergedRoute.ChooseAsync"/>.</summary>
public delegate Task<Page<ChatMessage>> MergedPages(string cursor, CancellationToken token);

/// <summary>
/// The member a merged conversation's text goes through, and the facts around it: one rule for the window's composer, its picker and Send's card, and
/// mlink, so all pick the same member from the same facts. Android keeps the same rule in Kotlin (MergedRoute.kt). A person's message counts only when
/// it is a real incoming one (<see cref="MergedConversations.IsIncoming"/>, owner 2026-11-29). Where nothing proves which member the person last wrote
/// from (<see cref="Proven"/> false) the window still takes <see cref="Chat"/>, which the person sees and can change, and mlink asks rather than send at
/// once. The answer is a value: it never changes the merge (<see cref="MergedConversations.ObserveIncomingMessagesAsync"/> ends a choice for good).
/// </summary>
/// <param name="WaitingPin">The pinned member passed over while its service waits on the user.</param>
/// <param name="Heard">The person's newest incoming message on any route, waiting on sign-in or not: loaded, else a list preview. Where they last wrote.</param>
/// <param name="LastSent">The newest message sent on any route, a send on its way included; null when nothing was sent in what is loaded.</param>
/// <param name="OlderUnread">Older pages that could have changed a route taken from the previews could not be read (<see cref="ChooseAsync"/>).</param>
/// <param name="Choice">The Send using choice behind <see cref="MergedRouteBasis.Chosen"/>.</param>
public sealed record MergedRoute(ChatSummary Chat, MergedRouteBasis Basis, ChatSummary? WaitingPin, ChatMessage? Heard = null, MergedSent? LastSent = null,
    bool OlderUnread = false, ManualSendingRoute? Choice = null)
{
    /// <summary>The route is settled by a setting or by where the person provably last wrote from.</summary>
    public bool Proven => Basis is not (MergedRouteBasis.NewestPreview or MergedRouteBasis.MostRecent);

    /// <summary>Taken from the list's previews alone: the window looks back through older pages (<see cref="ChooseAsync"/>) before settling on it.</summary>
    public bool FromPreviews => Basis is MergedRouteBasis.Previewed or MergedRouteBasis.NewestPreview or MergedRouteBasis.MostRecent;

    /// <param name="group">The merge, whose pin and Send using choice are read and never changed.</param>
    /// <param name="routes">The members a text can go through: no call record, nothing read-only.</param>
    /// <param name="needsSignIn">A member whose service has stopped and waits on the user (<see cref="MergedConversations.NeedsSignIn"/>).</param>
    /// <param name="loaded">Messages loaded or seen for the conversation, in any order; only those on a route count.</param>
    /// <param name="sending">This device's sends not settled yet, drawn or not: one on its way counts as sent (<see cref="LastSent"/>).</param>
    /// <returns>Null when no member can take a text.</returns>
    public static MergedRoute? Choose(MergedConversation? group, IReadOnlyList<ChatSummary> routes, Func<ChatSummary, bool> needsSignIn,
        IEnumerable<ChatMessage> loaded, IEnumerable<OutgoingMessage>? sending = null)
    {
        if (routes.Count == 0) return null;
        var rows = loaded.Where(message => routes.Any(route => route.Id == message.ChatId)).ToArray();
        var heard = Newest(rows.Where(MergedConversations.IsIncoming))
            ?? routes.Select(route => route.Preview).Where(MergedConversations.IsIncoming).OrderByDescending(preview => preview!.Timestamp)
                .ThenBy(preview => preview!.ChatId, StringComparer.Ordinal).FirstOrDefault();
        var sent = LastSentOf(rows, routes, sending ?? []);
        MergedRoute Answer(ChatSummary chat, MergedRouteBasis basis, ChatSummary? waiting) => new(chat, basis, waiting, heard, sent);

        // A pinned member that is not a route just now is passed over without being forgotten: only the user, its leaving the merge or its service signing
        // out ends a pin. Nowhere else to send from, it stays the route, and sending waits for its service.
        var pinned = group?.PinnedRoute is { } pin ? routes.FirstOrDefault(route => route.Id == pin.ChatId) : null;
        if (pinned is not null && !needsSignIn(pinned)) return Answer(pinned, MergedRouteBasis.Pinned, null);
        var usable = pinned is null ? routes : [.. routes.Where(route => !needsSignIn(route))];
        if (pinned is not null && usable.Count == 0) return Answer(pinned, MergedRouteBasis.PinnedOnly, null);
        bool OnUsable(ChatMessage message) => usable.Any(route => route.Id == message.ChatId);
        // The merge's copy says whether a newer incoming text ended the choice (MergedConversations.ObserveIncomingMessagesAsync, by EndsChoice). Ended
        // here from what is on screen, a fresh choice flipped back at once whenever a service's clock ran ahead of this PC's (review, 2026-11-30).
        if (group?.SendingRoute is { } manual && usable.FirstOrDefault(route => route.Id == manual.ChatId) is { } chosen)
            return Answer(chosen, MergedRouteBasis.Chosen, pinned) with { Choice = manual };
        if (Newest(rows.Where(message => MergedConversations.IsIncoming(message) && OnUsable(message))) is { } answered)
            return Answer(usable.First(route => route.Id == answered.ChatId), MergedRouteBasis.Answered, pinned);
        if (usable.Count == 1) return Answer(usable[0], MergedRouteBasis.Only, pinned);
        // A preview settles it only when it is provably the person's newest incoming message: no other member shows a line of the user's own (or
        // anything else) newer than it, behind which an incoming one could sit.
        if (usable.Where(route => MergedConversations.IsIncoming(route.Preview)).OrderByDescending(route => route.Preview!.Timestamp)
                .ThenBy(route => route.Id, StringComparer.Ordinal).FirstOrDefault() is { } latest)
        {
            var newer = usable.Any(route => !MergedConversations.IsIncoming(route.Preview) &&
                (route.Preview?.Timestamp ?? route.LastActivity ?? DateTimeOffset.MinValue) > latest.Preview!.Timestamp);
            return Answer(latest, newer ? MergedRouteBasis.NewestPreview : MergedRouteBasis.Previewed, pinned);
        }
        return Answer(MostRecentOf(usable), MergedRouteBasis.MostRecent, pinned);
    }

    /// <summary>Whether <see cref="ChooseAsync"/> reads older pages for this answer, given that some are there.</summary>
    /// <remarks>Not while a pin waits: the route must leave the stopped service now rather than after a read. A choice already older than what is loaded
    /// can't be ended by anything further back. Android's (MergedRoute.kt) also takes how far back every member is read, and looks back from an answer
    /// below that: its members' copies reach back different distances, where these pages are whole across the members by construction.</remarks>
    public bool LooksBack(IEnumerable<ChatMessage> loaded) => WaitingPin is null &&
        (FromPreviews || Choice is { } choice && !loaded.Any(message => message.Timestamp <= choice.ChosenAt));

    /// <summary>
    /// <see cref="Choose"/>, then older pages read where they can change the answer (<see cref="LooksBack"/>): for a route taken from the previews or a
    /// choice older than everything loaded, the person's newest incoming message further back settles it (<see cref="MergedRouteBasis.Answered"/>) or
    /// ends the choice, and a history with no incoming message at all goes to the most recent member. Pages that can't be read leave the answer as it
    /// was, <see cref="OlderUnread"/> for a route from the previews.
    /// </summary>
    /// <param name="cursor">Where the loaded page ends; null when nothing is older.</param>
    /// <param name="pages">The one seam: the window's history reader, or a test's pages.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled, or <paramref name="pages"/> threw it to stop.</exception>
    public static async Task<MergedRoute?> ChooseAsync(MergedConversation? group, IReadOnlyList<ChatSummary> routes, Func<ChatSummary, bool> needsSignIn,
        IReadOnlyList<ChatMessage> loaded, IEnumerable<OutgoingMessage>? sending, string? cursor, MergedPages pages, CancellationToken token)
    {
        var route = Choose(group, routes, needsSignIn, loaded, sending);
        if (route is null || cursor is null || !route.LooksBack(loaded)) return route;
        // No pin waits (LooksBack) and none holds the route, so every route takes a text.
        var choice = route.Choice;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            while (cursor is not null && seen.Add(cursor))
            {
                var page = await pages(cursor, token);
                bool Counts(ChatMessage message) => routes.Any(r => r.Id == message.ChatId) && MergedConversations.IsIncoming(message) &&
                    (choice is null || message.CallKind is null && message.EditedAt is null);
                if (Newest(page.Items.Where(Counts)) is { } latest)
                    return choice is null || latest.Timestamp > choice.ChosenAt
                        ? route with { Chat = routes.First(r => r.Id == latest.ChatId), Basis = MergedRouteBasis.Answered, Choice = null, Heard = route.Heard ?? latest }
                        : route;
                if (choice is not null && page.Items.Any(message => message.Timestamp <= choice.ChosenAt)) return route;
                if (page.Warning is not null || page.IsRefreshing) break;
                if (!page.HasMore) return choice is null ? route with { Chat = MostRecentOf(routes), Basis = MergedRouteBasis.MostRecent } : route;
                cursor = page.OldestCursor;
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { }
        return route.FromPreviews ? route with { OlderUnread = true } : route;
    }

    /// <summary>
    /// Whether <paramref name="message"/> ends a Send using choice: an incoming text newer than it. Older paging, the user's own messages, edits, receipts
    /// and call records never do. Whether the message is on one of the merge's routes is the caller's to say.
    /// </summary>
    public static bool EndsChoice(ChatMessage message, ManualSendingRoute choice) =>
        MergedConversations.IsIncoming(message) && message.CallKind is null && message.EditedAt is null && message.Timestamp > choice.ChosenAt;

    /// <summary>
    /// The time a Send using choice made at <paramref name="now"/> carries: now, or the newest of <paramref name="seen"/> that would end it, so nothing
    /// shown when the choice was made ends it (#254). A service stamps its messages by its own clock, and one running ahead of this device's had a text
    /// already on screen end a fresh choice the moment the send's own update arrived. Stored with the merge, the one time is what every device reads, and
    /// Android stamps by the same rule (MergedRoute.kt).
    /// </summary>
    /// <remarks>One time for every route: while one service runs ahead, a text through another whose clock is right ends the choice only once it is past
    /// the ahead one's newest, seconds for an ordinary skew. Ending by what was not yet seen instead would need the merge to keep a mark per route.</remarks>
    /// <param name="seen">Messages on the merge's routes the device holds: loaded rows and the members' list previews.</param>
    public static DateTimeOffset ChoiceTime(DateTimeOffset now, IEnumerable<ChatMessage?> seen)
    {
        var at = now;
        foreach (var message in seen)
            if (message is not null && EndsChoice(message, new(message.ChatId, at))) at = message.Timestamp;
        return at;
    }

    /// <summary>
    /// A choice kept while conversations are added at <paramref name="now"/>: counted from then (<see cref="ChoiceTime"/>), so what the added ones held
    /// before they were linked doesn't end it. One a text on the merge's own routes has ended already stays as it was: counted from past that text, it
    /// would take the route back from where the person last wrote. Android keeps it by the same rule (MergedRoute.kt).
    /// </summary>
    /// <param name="shown">What is shown on the merge's routes before the change.</param>
    /// <param name="added">What is shown on the conversations being added.</param>
    public static ManualSendingRoute? Carried(ManualSendingRoute? choice, DateTimeOffset now, IReadOnlyList<ChatMessage?> shown, IEnumerable<ChatMessage?> added)
    {
        if (choice is null || shown.Any(message => message is not null && EndsChoice(message, choice))) return choice;
        var at = ChoiceTime(now, shown.Concat(added));
        return choice.ChosenAt < at ? choice with { ChosenAt = at } : choice;
    }

    private static ChatSummary MostRecentOf(IEnumerable<ChatSummary> routes) =>
        routes.OrderByDescending(route => route.LastActivity).ThenBy(route => route.Id, StringComparer.Ordinal).First();

    private static ChatMessage? Newest(IEnumerable<ChatMessage> messages) =>
        messages.OrderByDescending(message => message.Timestamp).ThenByDescending(message => message.SortKey, StringComparer.Ordinal).FirstOrDefault();

    // A message of the user's that went: not a scheduled one, not one its service says failed. This device's sends not settled are the outbox's (sending),
    // at the moment they were made: their drawn rows are placed for the eye (PendingRows) and are filtered with the history.
    private static MergedSent? LastSentOf(IEnumerable<ChatMessage> rows, IReadOnlyList<ChatSummary> routes, IEnumerable<OutgoingMessage> sending) =>
        rows.Where(IsSent).Select(message => new MergedSent(message.ChatId, message.Timestamp, message))
            .Concat(sending.Where(send => send.State != OutgoingState.Rejected && routes.Any(route => route.Id == send.ChatId))
                .Select(send => new MergedSent(send.ChatId, send.CreatedAt, null)))
            .OrderByDescending(sent => sent.At).FirstOrDefault();

    private static bool IsSent(ChatMessage m) => m is { IsOutgoing: true, IsDeleted: false, IsHidden: false } && m.Type != "system" &&
        !PendingRows.IsLocal(m) && m.Delivery.SendState is not ("FAIL_RETRIABLE" or "FAIL_PERMANENT");
}
