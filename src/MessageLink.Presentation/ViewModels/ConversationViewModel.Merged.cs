using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

public sealed partial class ConversationViewModel
{
    private string? sendChatId;
    public bool IsMerged => MergedConversations.IsMerged(ActiveChatId);
    public string? SendChatId => sendChatId;
    public ChatSummary? SendChat => sendChatId is null ? null : SourceChat(sendChatId);
    public Func<bool>? CanChangeAutomaticRoute { get; set; }
    /// <summary>
    /// The rule a conversation view gives <see cref="CanChangeAutomaticRoute"/>: a merged conversation's route moves by
    /// itself (a newer incoming message, the conversation read again) only while nothing is held for the route it is on —
    /// no words typed, no reply, no attachment waiting, and no voice message being recorded or waiting to be added, which
    /// belongs to the route it was recorded for and would otherwise be thrown away.
    /// </summary>
    public static bool AutomaticRouteMayMove(bool composerReady, bool hasText, bool hasReply, bool hasAttachments, bool hasRecording) =>
        composerReady && !hasText && !hasReply && !hasAttachments && !hasRecording;
    public event EventHandler<string?>? SendChatChanged;
    public bool ContainsChat(string? id) => id is not null && (id == ActiveChatId || IsMerged &&
        (CurrentChat?.MemberChatIds.Contains(id) == true || merges?.DisplayId(id) == ActiveChatId));
    public ChatSummary SourceChat(string id) => merges?.Source(id) ?? CurrentChat!;
    public IReadOnlyList<ConversationAccount> Accounts => CurrentChat is not { } chat ? [] :
        ConversationAccounts.Collect(MergedConversations.IsMerged(chat.Id) && merges is not null ? merges.Members(chat.Id) : [chat],
            merges is null ? null : merges.ServiceRouteLabel);
    public IReadOnlyList<ChatMessage> DisplayedReadTargets() => Messages.Select(m => m.Message)
        .Where(m => !m.Id.StartsWith("local:", StringComparison.Ordinal) && !m.IsHidden && current?.UnavailableSources?.Contains(m.ChatId) != true)
        .GroupBy(m => m.ChatId).Select(g => g.Last()).ToArray();
    /// <summary>
    /// What reading this merged conversation marks: each linked conversation's newest shown message, and for one with
    /// unread but nothing shown, its newest incoming message from the list, as /read would. Its unread is above the
    /// loaded page (Mom's missed call from weeks back), and the merged row is read as one conversation (2026-10-07).
    /// Each service's own rules still apply when the marker is written: an Instagram request is never marked.
    /// </summary>
    public IReadOnlyList<ChatMessage> MergedReadTargets(IReadOnlyList<ChatSummary> loaded)
    {
        var shown = DisplayedReadTargets();
        MergedReadNote = "";
        if (!IsMerged || ActiveChatId is not { } id) return shown;
        var covered = shown.Select(m => m.ChatId).ToHashSet(StringComparer.Ordinal);
        // The merge's own members, as its row and the console count them: a Voice call record taken in from the calls
        // stream is one of them without being a list row (Mom's missed call was neither on the page nor in the list, so
        // nothing read it, 2026-10-07). The list's copy where it has one, being the newer.
        var listed = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var row in loaded) listed.TryAdd(row.Id, row);
        IEnumerable<ChatSummary> members = merges?.Members(id) ?? [];
        if (CurrentChat is { } chat) members = members.Concat(chat.MemberChatIds.Select(m => listed.GetValueOrDefault(m)).OfType<ChatSummary>());
        int unread = 0, onPage = 0, unavailable = 0, nothing = 0, fromList = 0;
        var unseen = new List<ChatMessage>();
        foreach (var member in members.DistinctBy(m => m.Id).Select(m => listed.GetValueOrDefault(m.Id) ?? m))
        {
            if (member.UnreadCount <= 0) continue;
            unread++;
            if (listed.ContainsKey(member.Id)) fromList++;
            if (covered.Contains(member.Id)) { onPage++; continue; }
            if (current?.UnavailableSources?.Contains(member.Id) == true) { unavailable++; continue; }
            if (ExplicitRead.Through(member, null) is not { } newest) { nothing++; continue; }
            unseen.Add(newest with { ChatId = member.Id });
        }
        MergedReadNote = $"members_unread={unread} listed={fromList} on_page={onPage} unavailable={unavailable} no_message={nothing} saved_only={merges?.SavedOnly(id) ?? 0}";
        return [.. shown, .. unseen];
    }
    /// <summary>The counts behind the last <see cref="MergedReadTargets"/>, for the merged read's log line.</summary>
    public string MergedReadNote { get; private set; } = "";
    private void SetSendChat(string? id)
    {
        if (sendChatId == id) return;
        sendChatId = id;
        ExpectedTransport = id is null ? null : SourceChat(id)?.ExpectedTransport;
        OnPropertyChanged(nameof(SendChatId)); OnPropertyChanged(nameof(SendChat));
        SelectedMember = Members.FirstOrDefault(m => m.Id == id);
        SendChatChanged?.Invoke(this, id);
    }
    // The routes Send using offers, and the merged route's answer over what is loaded: every member's rows, whatever one service the history is
    // filtered to or which earlier stretch it shows, the rows drawn (a send confirmed here a moment ago), and the outbox's own sends, drawn or filtered out.
    private ChatSummary[] RouteChoices() => merges!.Members(ActiveChatId!).Where(m => !MergedConversations.IsCall(m) && !m.IsReadOnly).ToArray();
    private IReadOnlyList<ChatMessage> RouteRows() => [.. (current?.Messages ?? []).Concat(Messages.Select(row => row.Message))];
    private IEnumerable<OutgoingMessage> RouteSending(IEnumerable<ChatSummary> choices) =>
        outbox is null ? [] : choices.SelectMany(choice => outbox.ForChat(choice.Id));
    private MergedRoute? MergedAnswer(ChatSummary[] choices) =>
        MergedRoute.Choose(merges!.Find(ActiveChatId!), choices, merges.NeedsSignIn, RouteRows(), RouteSending(choices));
    private void RefreshMergedRoutes()
    {
        if (!IsMerged || merges is null) return;
        var choices = RouteChoices();
        var group = merges.Find(ActiveChatId!);
        var route = MergedAnswer(choices);
        // The house order (Google Messages, Messenger, Google Voice, Instagram), so a service is always in the same place. The badge is where the person
        // last wrote, among every route (a pin or a manual choice does not change it).
        var labels = choices.OrderBy(chat => ConversationMember.ServiceOrder(chat.Network))
            .Select(chat => new ConversationMember(chat.Id, merges.ServiceLabel(chat), chat.Network, merges.ServiceRouteLabel(chat),
            group?.PinnedRoute?.ChatId == chat.Id, ConversationHeaderText.Number(chat) ?? ConversationHeaderText.Handle(chat),
            ConversationHeaderText.RouteKind(chat), chat.Id == route?.Heard?.ChatId)).ToArray();
        if (!Members.SequenceEqual(labels))
        {
            Members.Clear();
            foreach (var label in labels) Members.Add(label);
            SelectedMember = Members.FirstOrDefault(m => m.Id == sendChatId);
        }
        HasMembers = true; // Even one available route needs to be explicit on a combined history.
        AnnouncePinEnded(group);
        if (sendChatId is not null && CanChangeAutomaticRoute?.Invoke() == false) return;
        // "Always send with" outranks everything but a reply's own source (above); the rest is mlink's rule too (MergedRoute).
        if (route is null) { SetSendChat(null); return; }
        if (route.Basis == MergedRouteBasis.Pinned) pinWaitingSaid = null;
        if (route.WaitingPin is { } waiting) AnnouncePinWaiting(waiting);
        // A route from the previews waits for the older pages (FindEarlierIncomingRouteAsync) rather than show a guess and then move.
        if (route.FromPreviews && current?.Cursor is not null && route.LooksBack(current.Messages)) return;
        SetSendChat(route.Chat.Id);
    }
    private async Task FindEarlierIncomingRouteAsync(long version, CancellationToken token)
    {
        if (!IsMerged || merges is null || current is not { Cursor: not null } snapshot) return;
        var choices = RouteChoices();
        var group = merges.Find(snapshot.Chat.Id);
        var first = MergedRoute.Choose(group, choices, merges.NeedsSignIn, snapshot.Messages);
        // Only a route still waiting on the previews, or a choice older than the page, can change; one the user picked meanwhile stays.
        if (first is null || !first.LooksBack(snapshot.Messages) || first.FromPreviews && sendChatId is not null) return;
        MergedRoute? route;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            // Each page only while it can still matter: not once another conversation opened, the user picked a route, or the choice changed.
            route = await MergedRoute.ChooseAsync(group, choices, merges.NeedsSignIn, snapshot.Messages, null, snapshot.Cursor,
                (cursor, t) => version != generation || (first.Choice is null ? sendChatId is not null : merges.Find(snapshot.Chat.Id)?.SendingRoute != first.Choice)
                    ? throw new OperationCanceledException() : reader.GetMessagesAsync(snapshot.Chat.Id, cursor, t), timeout.Token);
        }
        catch (OperationCanceledException) { route = first with { OlderUnread = first.FromPreviews }; }
        if (version != generation || route is null) return;
        if (first.Choice is { } choice)
        {
            // A choice ended further back: the route follows the person, unless the choice changed meanwhile or something is held for it.
            var now = merges.Find(snapshot.Chat.Id)?.SendingRoute;
            if (route.Basis == MergedRouteBasis.Answered && (now is null || now == choice) && CanChangeAutomaticRoute?.Invoke() != false) SetSendChat(route.Chat.Id);
            return;
        }
        if (sendChatId is not null) return;
        if (route.OlderUnread) Status = "Choose a service in Send using. The last incoming message could not be checked yet.";
        else SetSendChat(route.Chat.Id);
    }
    public bool SelectSendRoute(string id)
    {
        if (!IsMerged || !Members.Any(m => m.Id == id)) return false;
        // Replies temporarily select their original source without replacing the saved manual choice.
        SetSendChat(id); return true;
    }
    public void RefreshAutomaticSendRoute() => RefreshMergedRoutes();

    /// <summary>
    /// What Send asks before this conversation's next message goes by the selected route (<see cref="RouteConfirmation"/>); null sends at once.
    /// Single conversations never ask: they have one route.
    /// </summary>
    /// <param name="transport">The composer's expected route label (RCS, SMS, MMS), or empty.</param>
    /// <param name="reminderSeen">This device's record of reminders confirmed.</param>
    public RouteAsk? AskBeforeSend(bool replying, string transport, Func<string, bool> reminderSeen) =>
        !IsMerged || ActiveChatId is not { } id || current is null || merges is null ? null
            : RouteConfirmation.Ask(Members, sendChatId, transport, MergedAnswer(RouteChoices()), replying, id, merges.PinnedRoute(id), reminderSeen);
    /// <summary>What Details offers to add to the open merged conversation ("Also on Instagram"); empty for anything else.</summary>
    public IReadOnlyList<MergeSuggestion> AlsoOn(IEnumerable<ChatSummary> loaded, DateTimeOffset now) =>
        IsMerged && merges is not null && ActiveChatId is { } id ? merges.AlsoOn(id, loaded, now) : [];
    public string ServiceRoute(ChatSummary chat) => merges?.ServiceRouteLabel(chat) ?? chat.Network;
    // Reads the open merged conversation again once the user has added to it. Not through the refresh command, which
    // declines while a batch is being applied; this retires that batch instead. The rows already drawn stay, and paging
    // carries on from where it was, now across the added conversation too (HistoryMerge.KeepOlder).
    // The header and Details name the new membership at once, from the merge itself: they waited for the read to render,
    // and a read that failed or was overtaken left them counting the members as they were.
    public Task ReloadMembershipAsync()
    {
        if (!IsMerged) return Task.CompletedTask;
        if (merges?.Find(ActiveChatId!) is not null)
        {
            (Subtitle, SubtitleDetail) = MergedHeader(ActiveChatId!);
            UpdateHeaderBadge();
            OnPropertyChanged(nameof(Accounts));
        }
        return RefreshAsync();
    }

    /// <summary>
    /// Takes conversations that left the open merged conversation out of it, in one render: their rows go, nothing else
    /// changes text, and paging carries on across the members that stay only. The removal was made by the user; nothing
    /// is read, and nothing is marked read. <see cref="ReloadMembershipAsync"/> follows to read the newest page again.
    /// </summary>
    public void DropMembers(IReadOnlySet<string> chatIds)
    {
        if (!IsMerged || current is null || chatIds.Count == 0) return;
        // The sending choice is worked out again from the members that stay; a draft cannot keep a route that has left.
        if (sendChatId is not null && chatIds.Contains(sendChatId)) SetSendChat(null);
        current = WithoutMembers(current, chatIds);
        // A change made here, with nothing older to lay over it.
        current = Took(current, Details.BeginRead());
        cache.Put(current);
        Render(true, needsRecovery);
    }

    /// <summary>
    /// A merged history without some of its members: their messages, their place in the member list and their paging.
    /// The combined paging token loses those conversations' streams, and their rows waiting in the calls stream, so loading
    /// earlier messages can never read them back in. A token this cannot read is kept; the merged reader drops whatever
    /// has left when it next pages.
    /// </summary>
    public static HistorySnapshot WithoutMembers(HistorySnapshot snapshot, IReadOnlySet<string> chatIds)
    {
        var cursor = snapshot.Cursor;
        var more = snapshot.HasMore;
        if (cursor is not null && MergedCursorWithout(cursor, chatIds) is { } trimmed) { cursor = trimmed.Cursor; more &= trimmed.More; }
        return snapshot with
        {
            Chat = snapshot.Chat with { MemberChatIds = [.. snapshot.Chat.MemberChatIds.Where(id => !chatIds.Contains(id))] },
            Messages = [.. snapshot.Messages.Where(m => !chatIds.Contains(m.ChatId))],
            Cursor = more ? cursor : null, HasMore = more,
            UnavailableSources = snapshot.UnavailableSources?.Where(id => !chatIds.Contains(id)).ToArray()
        };
    }
    private static (string? Cursor, bool More)? MergedCursorWithout(string cursor, IReadOnlySet<string> chatIds)
    {
        MergedChatReader.MergeCursor? parsed;
        try { parsed = System.Text.Json.JsonSerializer.Deserialize<MergedChatReader.MergeCursor>(Convert.FromBase64String(cursor)); }
        catch (Exception) { return null; }
        if (parsed?.Streams is null || parsed.Members is null) return null;
        var streams = parsed.Streams.Where(s => !chatIds.Contains(s.ChatId))
            .Select(s => s.ChatId == "calls" ? s with { Buffer = [.. s.Buffer.Where(m => !chatIds.Contains(m.ChatId))] } : s).ToArray();
        var more = streams.Any(s => !s.Complete || s.Buffer.Length > 0);
        var next = parsed with { Members = [.. parsed.Members.Where(id => !chatIds.Contains(id))], Streams = streams };
        return (more ? Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(next)) : null, more);
    }
}
