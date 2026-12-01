using System.Reflection;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

/// <summary>One emoji's reactions on a message: who gave it, by name for the tooltip, and how many for the count beside it.</summary>
public sealed record ReactionChip(string Emoji, string People, int Count)
{
    // By id, so a photo set's chips are joined person by person. The count was taken by splitting People on ", ", which
    // counted a contact saved as "Doe, Jane" twice, and joined two people who share a name as one.
    internal IReadOnlyList<(string Id, string Name)> Reactors { get; private init; } = [];
    internal static ReactionChip Of(string emoji, IEnumerable<(string Id, string Name)> reactors)
    {
        var list = reactors.DistinctBy(reactor => reactor.Id).ToArray();
        return new(emoji, string.Join(", ", list.Select(reactor => reactor.Name)), list.Length) { Reactors = list };
    }
    // What a row shows (MessageRow.Equals): the emoji, the names and the count.
    public bool Equals(ReactionChip? other) => other is not null && Emoji == other.Emoji && People == other.People && Count == other.Count;
    public override int GetHashCode() => HashCode.Combine(Emoji, People, Count);
}

/// <summary>One person's small face, shown beside the newest message they have read.</summary>
public sealed record ReadFace(string ParticipantId, string? AvatarUrl, string Name, string? AvatarOverrideId = null);

/// <summary>
/// A message's row on screen: its <see cref="MessageRow"/>, which a render replaces only when what it draws changed
/// (<see cref="UpdateFrom"/>), raising only the properties whose values changed, plus what the conversation sets on the
/// drawn row itself (a held link preview, an entrance to play, the confirmed send it came from).
/// </summary>
public sealed class MessageItemViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private MessageRow row;
    public MessageItemViewModel(MessageRow row) => this.row = row;
    public MessageItemViewModel(ChatMessage message, ChatMessage? previous, ChatSummary chat, IReadOnlyDictionary<string, ChatMessage> loaded, bool latestOutgoing = true,
        bool newest = false, bool showService = false, IReadOnlyDictionary<string, ChatMessage>? quoted = null, DateTimeOffset? now = null)
        : this(MessageRow.Derive(message, previous, chat, loaded, latestOutgoing, newest, showService, quoted, now)) { }

    public MessageRow Row => row;
    internal string Key => row.Key;
    // Counts each change that reached the row, so a view hearing several properties of one change can act on it once.
    public int Revision { get; private set; }

    public ChatMessage Message => row.Message;
    // Exact outbox confirmation only; ordinary history updates cannot assert this link.
    public string? ConfirmedLocalId { get; private set; }
    public string SourceNetwork => row.SourceNetwork;
    public ChatSummary SourceChat => row.SourceChat;
    public bool IsMergedSource => row.IsMergedSource;
    public string Sender => row.Sender;
    public bool IsOutgoing => Message.IsOutgoing;
    public bool IsIncoming => !IsOutgoing;
    // A conversation event from the phone (for example switching between SMS and RCS), shown as a centered note.
    // A Hermes repeat's prompt is drawn the same way, as a small "Scheduled: …" label rather than a bubble the person sent.
    public bool IsSystem => row.IsSystem;
    public bool IsScheduledPrompt => row.IsScheduledPrompt;
    public string Body => Message.IsDeleted ? "Message deleted" : MetaAiMessages.Text(Message) ?? (Message.Attachments.Count == 0 ? $"[{Message.Type ?? "Message"}]" : "");
    // Whether the bubble draws the body: a body that is only the address of the reel card under it is left to the card
    // (SharedLinkPresentation.CardReplacesText). The body itself is unchanged for copying, search and the list preview.
    public bool ShowsBody => !IsApprovalRequest && Body.Length > 0 &&
        (Message.IsDeleted || Message.IsHidden || !SharedLinkPresentation.CardReplacesText(Message.Text, Message.Attachments)) ||
        AnswerInBubble;
    // A service's own note arrives as markup: Google's "Link previews are off.<br />Learn more or turn on in <u>Settings</u>."
    // showed its tags. Read as text, the way a bubble reads its body, without the links a note has no use for.
    public string SystemBody => IsScheduledPrompt ? HermesThreads.ScheduledLabel(Message.Text)
        : IsSystem ? EncryptionLineText(MessageText.PlainText(Body)) : "";
    // The line Google adds when a conversation becomes end-to-end encrypted. Its text is the phone's, the same as the
    // line before it ("RCS chat with …" twice, 2026-10-01); Messages for Web draws it as a lock and "Private chat with …".
    public bool IsEncryptionLine => IsSystem && Message.EncryptionSwitch == true;
    private string EncryptionLineText(string text) =>
        IsEncryptionLine && text.StartsWith("RCS chat with ", StringComparison.Ordinal) ? "Private chat with " + text["RCS chat with ".Length..] : text;
    public string Time => Message.Timestamp.ToLocalTime().ToString("t");
    // Reported route in text too, so transport is never conveyed by bubble color alone.
    public string FullTime => Message.Timestamp.ToLocalTime().ToString("f") +
        (IsMergedSource ? " · " + SourceNetwork : "") +
        (Message.Transport is { Length: > 0 } transport && !PendingRows.IsLocal(Message) ? " · " + transport : "");
    public bool ShowDate => row.ShowDate;
    public string DateLabel => row.DateLabel;
    // Centered divider on a new day; within a day, group headers carry the time.
    public bool ShowDivider => ShowDate;
    public string DividerText => DateLabel;
    // "New messages" above the first message that was unread when the conversation was opened (ConversationViewModel.UnreadDivider).
    public bool ShowUnreadDivider => row.ShowUnreadDivider;
    // Teams-style line above a message: the sender's name in a group chat when the sender changes, and the time only after
    // a gap of TimeGap or on a new day. A time over every turn read as clutter, five in three minutes (owner, 2026-10-29);
    // each message's own time stays on hover.
    public bool ShowHeader => row.ShowHeader;
    public bool ShowTime => row.ShowTime;
    public string HeaderTime => row.HeaderTime;
    public string HeaderName => row.HeaderName;
    public bool HasHeaderName => HeaderName.Length > 0;
    public string SystemContext => IsSystem ? IsMergedSource ? Time : HasHeaderName ? HeaderName + " · " + Time : "" : "";
    public bool HasSystemContext => SystemContext.Length > 0;
    // A button on a service's own line (Messenger's "View buyer profile"); only an https address is ever opened.
    public Uri? SystemActionUri => IsSystem && Message.Action is { } action && Uri.TryCreate(action.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    public string SystemActionTitle => SystemActionUri is null ? "" : Message.Action!.Title;
    // A link under a message that asks something only the service can answer (Messenger's Marketplace Assistant: "Answer
    // in Messenger"); only an https address is ever opened.
    public Uri? AnswerUri => !IsSystem && !Message.IsDeleted && Message.Action is { } action && action.Title.Length > 0 &&
        Uri.TryCreate(action.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    public string AnswerTitle => AnswerUri is null ? "" : Message.Action!.Title;
    // In the bubble under the words; a pictured card that asks something, with no words of the message's own (they are the
    // card's), has it under the card instead, since the bubble is drawn above the card (code review, 2026-11-14).
    public bool AnswerInBubble => AnswerUri is not null && !(string.IsNullOrWhiteSpace(Body) && Message.Attachments.Count > 0);
    public bool AnswerUnderCard => AnswerUri is not null && !AnswerInBubble;
    public bool HasSystemAction => SystemActionUri is not null;
    // A command Hermes holds for approval (protocol 32), drawn as a card in place of the bubble: the command, why it was held, how the request stands, and
    // Approve and Deny while Hermes waits (AgentApprovals). A change of state arrives as the message changing, which redraws the card.
    public bool IsApprovalRequest => AgentApprovals.IsRequest(Message);
    public string ApprovalTitle => IsApprovalRequest ? AgentApprovals.Title(Message) : "";
    public string ApprovalCommand => IsApprovalRequest ? Message.Approval!.Command : "";
    public string ApprovalReason => IsApprovalRequest && AgentApprovals.Reason(Message.Approval!) is { } reason ? reason : "";
    public bool HasApprovalReason => ApprovalReason.Length > 0;
    public bool ApprovalAdvised => IsApprovalRequest && Message.Approval!.Advised;
    public string ApprovalAdvisedText => AgentApprovals.AdvisedText;
    public string ApprovalStatus => IsApprovalRequest ? AgentApprovals.Status(Message.Approval!, DateTimeOffset.UtcNow, TimeZoneInfo.Local) : "";
    public bool CanAnswerApproval => IsApprovalRequest && AgentApprovals.Answerable(Message.Approval!, DateTimeOffset.UtcNow);
    // A command cut short is never approved here: what would run isn't all shown (AgentApproval.Cut). Deny stays.
    public bool CanApproveApproval => IsApprovalRequest && AgentApprovals.Approvable(Message.Approval!, DateTimeOffset.UtcNow);
    public bool ApprovalCut => IsApprovalRequest && Message.Approval!.Cut;
    public string ApprovalCutText => AgentApprovals.CutText;
    public bool ShowSender => row.ShowSender;
    public bool ContinuesGroup => row.ContinuesGroup;
    public IReadOnlyList<ChatMessage> PhotoGroupMessages => row.PhotoGroupMessages;
    public bool IsPhotoGroupMember => row.IsPhotoGroupMember;
    // What the message toolbar and reaction picker act on. Messenger's own client treats a photo set as its first
    // photo: a reaction added to the set lands there. Right-clicking a single photo still acts on that photo.
    public ChatMessage ActionMessage => PhotoGroupMessages.Count > 1 ? PhotoGroupMessages[0] : Message;
    public string Reply => row.Reply;
    public string ReplyAuthor => row.ReplyAuthor;
    public bool HasReply => row.HasReply;
    public string Attachments => row.Attachments;
    public bool HasAttachments => Attachments.Length > 0;
    public string Reactions => row.Reactions;
    public IReadOnlyList<ReactionChip> ReactionChips => row.ReactionChips;
    public bool HasReactions => Reactions.Length > 0;
    // Words for the delivery state (tooltip, screen readers, and the text-receipt setting).
    public string Status => row.Status;
    public bool HasStatus => Status.Length > 0;
    // Words shown beside the receipt icon too, for a state the icon alone would leave looking like an ordinary send.
    public string AttentionText => Message.IsDeleted ? "" : IsScheduled ? ScheduledSendRows.Describe(Message.Delivery.SendState, Message.Timestamp, DateTimeOffset.Now)
        : PendingRows.Of(Message) switch
    {
        LocalSendState.Unconfirmed => "Not confirmed yet",
        LocalSendState.Unknown => "May not have sent",
        LocalSendState.Rejected or LocalSendState.AttachmentRejected => "Not sent",
        _ => ""
    };
    // A send this PC made that its service refused: drawn in the error color with Retry and Remove (Edit for words) on its row, the
    // only place it is reported (owner, 2026-11-19).
    public bool IsNotSent => !Message.IsDeleted && PendingRows.Of(Message) is LocalSendState.Rejected or LocalSendState.AttachmentRejected;
    public bool IsNotSentText => IsNotSent && PendingRows.Of(Message) == LocalSendState.Rejected;
    // Send later: a message kept on this PC for its time (or one whose time passed unsent), with Send now, Edit and Cancel.
    public bool IsScheduled => ScheduledSendRows.Is(Message);
    // Receipt icon stage: sending, sent, delivered, read, failed or unknown; empty for incoming or deleted messages.
    public string ReceiptStage => row.ReceiptStage;
    public bool IsEdited => row.IsEdited;
    // Undo send's wait (Outbox.Hold): the message has not reached the provider, and its row offers Undo.
    public bool IsHeld => PendingRows.Of(Message) == LocalSendState.Held;
    // The latest sent message, plus any message still sending, failed, uncertain or edited.
    public bool ShowReceipt => row.ShowReceipt;
    public bool IsLargeEmoji => row.IsLargeEmoji;
    public string? SenderAvatarUrl => row.SenderAvatarUrl;
    // The people whose reading has reached this message and no further: a row of small faces under the last message
    // each person has seen, for any service whose messages say where each reader stopped. Group conversations only —
    // with one other person the receipt already says it in words, and a face beside it says the same thing twice. A
    // merged conversation is always one person, so it never draws them either.
    public IReadOnlyList<ReadFace> ReadBy => row.ReadBy;
    public bool HasReadBy => ReadBy.Count > 0;
    // A small lock beside the receipt under the newest message, when the conversation is known to be end-to-end
    // encrypted and that message went the encrypted way — where Google Messages shows it. Never shown on a guess.
    public bool ShowLock => row.ShowLock;
    // The same thing in words, for the tooltip and for anyone reading the conversation with a screen reader.
    public string ReadByText => ReadBy.Count == 0 ? "" : "Read by " + string.Join(", ", ReadBy.Select(person => person.Name));

    // Set for a message that arrived live at the end of the conversation; the view plays its entrance once.
    public bool AnimateEntrance { get; set; }
    // Its link's page was not fetched by itself (a stranger's link, or private reading on; ConversationViewModel.LinkPreviews),
    // so the row offers Load preview where the card would be. Set by the conversation after each render, not by UpdateFrom.
    public bool PreviewHeld { get; private set; }
    internal void SetPreviewHeld(bool value)
    {
        if (PreviewHeld == value) return;
        PreviewHeld = value;
        Revision++;
        OnPropertyChanged(nameof(PreviewHeld));
    }
    // Incremented only when a provider becomes ready after an initial failure. The bubble uses it to replace failed
    // media controls once; ordinary receipt/reaction updates keep the already-decoded image in place.
    public int MediaReloadVersion => row.MediaReloadVersion;
    // The send it came from is taken as part of the same change, so the views hear it with the rest.
    internal void ConfirmFrom(MessageRow value) => Update(value, confirm: true);

    // What a view can bind to here, read before and after a change so only those whose values moved are raised. Revision
    // counts changes and AnimateEntrance is the view's own to spend; neither is a value a change raises.
    private static readonly PropertyInfo[] Observed = typeof(MessageItemViewModel).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(property => property.GetIndexParameters().Length == 0 && property.Name is not (nameof(Revision) or nameof(AnimateEntrance))).ToArray();

    /// <summary>Draws value instead, raising each property whose value it changes; nothing at all when it draws the same.</summary>
    public void UpdateFrom(MessageRow value) => Update(value, confirm: false);
    private void Update(MessageRow value, bool confirm)
    {
        if (ReferenceEquals(row, value) && (!confirm || ConfirmedLocalId is not null)) return;
        var before = new object?[Observed.Length];
        for (var index = 0; index < Observed.Length; index++) before[index] = Observed[index].GetValue(this);
        if (confirm) ConfirmedLocalId ??= Message.Id;
        row = value;
        List<string>? changed = null;
        for (var index = 0; index < Observed.Length; index++)
            if (!Same(before[index], Observed[index].GetValue(this))) (changed ??= []).Add(Observed[index].Name);
        if (changed is null) return;
        Revision++;
        foreach (var name in changed) OnPropertyChanged(name);
    }
    private static bool Same(object? before, object? after) => before is System.Collections.IEnumerable first and not string && after is System.Collections.IEnumerable second
        ? first.Cast<object?>().SequenceEqual(second.Cast<object?>()) : Equals(before, after);

    public bool HasSameContent(MessageItemViewModel other) => row == other.row;
}
