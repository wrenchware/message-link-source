using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

/// <summary>
/// What one message's row shows, worked out from the message and its place in the conversation: the one owner of that
/// derivation (<see cref="Derive"/>). Immutable, so a render can lay rows out, group photos and place the unread line on
/// them before anything reaches the screen, and compare with what is drawn by content (<see cref="Equals(MessageRow?)"/>).
/// What a message works out alone — its key, whether it is only an emoji, its quoted preview — is worked out once per
/// message object (<see cref="MessageFacts"/>), not on every render.
/// </summary>
public sealed record MessageRow
{
    public required ChatMessage Message { get; init; }
    // MessageIdentity.Key, made once per message.
    public required string Key { get; init; }
    public required ChatSummary SourceChat { get; init; }
    public string SourceNetwork => SourceChat.Network;
    public bool IsMergedSource { get; init; }
    public required string Sender { get; init; }
    public string? SenderAvatarUrl { get; init; }
    public bool ShowDate { get; init; }
    // Scheduled rows count as sent now (Derive); the header's date and time come from this.
    public DateTimeOffset HeaderTimestamp { get; init; }
    public bool ShowUnreadDivider { get; init; }
    public bool ShowHeader { get; init; }
    public bool ShowTime { get; init; }
    public string HeaderName { get; init; } = "";
    public bool ShowSender { get; init; }
    public bool ContinuesGroup { get; init; }
    public IReadOnlyList<ChatMessage> PhotoGroupMessages { get; init; } = [];
    public bool IsPhotoGroupMember { get; init; }
    public string Reply { get; init; } = "";
    public string ReplyAuthor { get; init; } = "";
    public string Attachments { get; init; } = "";
    public IReadOnlyList<ReactionChip> ReactionChips { get; init; } = [];
    public string Reactions { get; init; } = "";
    public string Status { get; init; } = "";
    public string ReceiptStage { get; init; } = "";
    public bool ShowReceipt { get; init; }
    public bool IsLargeEmoji { get; init; }
    public IReadOnlyList<ReadFace> ReadBy { get; init; } = [];
    public bool ShowLock { get; init; }
    public int MediaReloadVersion { get; init; }

    public bool IsOutgoing => Message.IsOutgoing;
    public bool IsScheduledPrompt => HermesThreads.IsScheduledPrompt(Message);
    public bool IsSystem => Message.Type == "system" || IsScheduledPrompt;
    public bool IsEdited => Message.EditedAt is not null && !Message.IsDeleted;
    public bool HasReply => Reply.Length > 0;
    public string DateLabel => HeaderTimestamp.LocalDateTime.Date == DateTime.Today ? "Today" : HeaderTimestamp.ToLocalTime().ToString("D");
    public string HeaderTime => HeaderTimestamp.ToLocalTime().ToString("t");

    public static readonly TimeSpan TimeGap = TimeSpan.FromMinutes(10);

    // Quoted: messages a reply quotes that are not loaded rows, by MessageIdentity.Key, as a service's memory gave them whole
    // (ConversationViewModel.PeekQuotesAsync). Not rows of the conversation, so they never place a reader's face.
    public static MessageRow Derive(ChatMessage message, ChatMessage? previous, ChatSummary chat, IReadOnlyDictionary<string, ChatMessage> loaded,
        bool latestOutgoing = true, bool newest = false, bool showService = false, IReadOnlyDictionary<string, ChatMessage>? quoted = null,
        DateTimeOffset? now = null, int mediaReloadVersion = 0)
    {
        var facts = MessageFacts.Of(message);
        var people = People.Of(chat.Participants);
        ChatParticipant? Person(string? id) => id is null ? null : people.GetValueOrDefault(id);
        var sender = message.IsOutgoing ? "You" : message.SenderName ?? Person(message.SenderId)?.DisplayName ?? "Unknown sender";
        var continuesGroup = ConversationReading.ContinuesGroup(message, previous);
        // Scheduled rows sit after today's history; their due time belongs to the footer. Group them as a send of now
        // so Send now neither removes tomorrow's divider nor adds today's date/time header in an old or empty thread.
        var current = now ?? DateTimeOffset.Now;
        var headerTimestamp = ScheduledSendRows.Is(message) ? current : message.Timestamp;
        var previousTime = previous is not null && ScheduledSendRows.Is(previous) ? current : previous?.Timestamp;
        var showDate = previousTime is null || previousTime.Value.LocalDateTime.Date != headerTimestamp.LocalDateTime.Date;
        var headed = !message.IsHidden && message.Type != "system";
        var showTime = headed && (showDate || headerTimestamp - previousTime!.Value >= TimeGap);
        var headerName = !message.IsOutgoing && chat.Type == "group" ? sender : "";
        var original = message.ReplyToId is not { } replyId ? null
            : loaded.TryGetValue(replyId, out var quotedRow) ? quotedRow : quoted?.GetValueOrDefault(MessageIdentity.Key(message.ChatId, replyId));
        ReactionChip[] chips = message.IsDeleted ? [] : message.Reactions.GroupBy(r => r.Key).Select(g => ReactionChip.Of(g.Key,
            g.Select(r => r.ParticipantId).Distinct().Select(id =>
            {
                var person = Person(id);
                return (id, person?.IsSelf == true || id == ReactionPrediction.LocalSelf ? "You"
                    : person?.DisplayName ?? (id == message.SenderId ? sender : "Unknown participant"));
            }))).ToArray();
        var edited = message.EditedAt is not null && !message.IsDeleted;
        var delivery = DeliveryText(message, chat);
        return new()
        {
            Message = message, Key = facts.Key, SourceChat = chat, IsMergedSource = showService, Sender = sender,
            ShowLock = newest && !message.IsDeleted && !message.IsHidden && ConversationEncryption.LockAllowed(message, chat),
            // A send still going says so only on the newest row, like any receipt. Otherwise photos sent one at a
            // time would each carry a "sending" mark that goes as each is confirmed, and each row would shrink by it. One
            // that needs attention keeps it.
            ShowReceipt = latestOutgoing || message.EditedAt is not null ||
                (message.IsOutgoing && (PendingRows.Of(message) is { } local ? local is not (LocalSendState.Sending or LocalSendState.Pending) : message.Delivery.SendState is not (null or "SUCCESS" or "PENDING"))),
            ContinuesGroup = continuesGroup,
            SenderAvatarUrl = Person(message.SenderId)?.AvatarUrl,
            IsLargeEmoji = !message.IsDeleted && !message.IsHidden && message.Attachments.Count == 0 && message.ReplyToId is null && facts.ShortEmojiText,
            HeaderTimestamp = headerTimestamp, ShowDate = showDate, ShowTime = showTime, HeaderName = headerName,
            ShowHeader = showTime || headed && headerName.Length > 0 && !continuesGroup,
            ShowSender = !message.IsOutgoing && (showDate || previous!.SenderId != message.SenderId || previous.IsOutgoing != message.IsOutgoing ||
                message.Timestamp - previous.Timestamp > TimeSpan.FromMinutes(5)),
            Reply = message.IsDeleted || message.ReplyToId is null ? "" : original is not null ? MessageFacts.Of(original).Preview : "Earlier message isn’t loaded",
            ReplyAuthor = original is null ? "Replying to a message" : original.IsOutgoing ? "Replying to you" : original.SenderName ??
                Person(original.SenderId)?.DisplayName ?? "Original message",
            Attachments = message.IsDeleted ? "" : facts.AttachmentText,
            ReactionChips = chips,
            Reactions = string.Join("   ", chips.Select(r => r.Emoji)),
            Status = edited ? delivery is { Length: > 0 } ? "Edited · " + delivery : "Edited" : delivery ?? "",
            ReceiptStage = Stage(message, chat) ?? "",
            ReadBy = showService ? [] : ReadFaces(message, chat, loaded),
            MediaReloadVersion = mediaReloadVersion,
        };
    }

    // A set is one row on screen: its other photos' rows are hidden members, and its last row draws the set under the first
    // row's header. Every photo's reactions and every reader's face appear under the set, as Messenger's phone client shows it.
    internal MessageRow InPhotoGroup(IReadOnlyList<ChatMessage> messages, bool hidden, MessageRow first, IReadOnlyList<MessageRow>? members = null)
    {
        if (hidden) return this with { PhotoGroupMessages = messages, IsPhotoGroupMember = true };
        var chips = members is null ? ReactionChips : members.SelectMany(member => member.ReactionChips).GroupBy(chip => chip.Emoji)
            .Select(chips => ReactionChip.Of(chips.Key, chips.SelectMany(chip => chip.Reactors))).ToArray();
        return this with
        {
            PhotoGroupMessages = messages, IsPhotoGroupMember = false,
            ShowDate = first.ShowDate, ShowHeader = first.ShowHeader, ShowTime = first.ShowTime, ContinuesGroup = first.ContinuesGroup,
            ReactionChips = chips,
            Reactions = members is null ? Reactions : string.Join("   ", chips.Select(chip => chip.Emoji)),
            ReadBy = members is null ? ReadBy : members.SelectMany(member => member.ReadBy).Reverse().DistinctBy(face => face.ParticipantId).Reverse().ToArray(),
        };
    }

    /// <summary>Whether the two draw the same row: a render leaves a drawn row alone when its new derivation equals it.</summary>
    public bool Equals(MessageRow? other) => other is not null && (ReferenceEquals(this, other) ||
        (Message with { Attachments = other.Message.Attachments, Reactions = other.Message.Reactions, Delivery = other.Message.Delivery }) == other.Message &&
        Message.Attachments.SequenceEqual(other.Message.Attachments) && Message.Reactions.SequenceEqual(other.Message.Reactions) &&
        (Message.Delivery with { SeenBy = other.Message.Delivery.SeenBy, ReadMark = other.Message.Delivery.ReadMark }) == other.Message.Delivery &&
        Message.Delivery.SeenBy.Count == other.Message.Delivery.SeenBy.Count &&
        Message.Delivery.SeenBy.All(p => other.Message.Delivery.SeenBy.TryGetValue(p.Key, out var value) && value == p.Value) &&
        SourceNetwork == other.SourceNetwork && IsMergedSource == other.IsMergedSource &&
        SourceChat.AccountId == other.SourceChat.AccountId && SourceChat.Title == other.SourceChat.Title && SourceChat.IsEncrypted == other.SourceChat.IsEncrypted &&
        Status == other.Status && Sender == other.Sender && SenderAvatarUrl == other.SenderAvatarUrl && Reply == other.Reply && ReplyAuthor == other.ReplyAuthor &&
        ShowDate == other.ShowDate && DateLabel == other.DateLabel && ShowUnreadDivider == other.ShowUnreadDivider && ShowSender == other.ShowSender && ContinuesGroup == other.ContinuesGroup &&
        ShowHeader == other.ShowHeader && ShowTime == other.ShowTime && (!ShowTime || HeaderTime == other.HeaderTime) && HeaderName == other.HeaderName && ReceiptStage == other.ReceiptStage && ShowReceipt == other.ShowReceipt &&
        // A reader's face moves from one message to another as they read on, which changes no other part of the row.
        ReadBy.SequenceEqual(other.ReadBy) && ShowLock == other.ShowLock &&
        // Reactors' names come from the participants, which can arrive or change while the reactions stay the same.
        ReactionChips.SequenceEqual(other.ReactionChips) && IsPhotoGroupMember == other.IsPhotoGroupMember &&
        PhotoGroupMessages.SequenceEqual(other.PhotoGroupMessages) && MediaReloadVersion == other.MediaReloadVersion);
    public override int GetHashCode() => HashCode.Combine(Key, Status, ReceiptStage, ShowDate, ShowHeader, IsPhotoGroupMember);

    public static string PreviewText(ChatMessage message)
    {
        if (message.IsDeleted) return "Message deleted";
        if (message.IsHidden) return "Message unavailable";
        var media = message.Attachments.FirstOrDefault();
        var mediaLabel = media is null ? null : AttachmentAvailability.IsDeleted(media) ? AttachmentLabel.Deleted : media.IsGif ? "GIF" : media.IsSticker ? "Sticker" : media.IsVoiceNote ? "Voice message" :
            media.MimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true || media.Type == "img" ? "Photo" : media.Type == "video" ? "Video" :
            media.Type == "audio" ? RecordingLabel.Preview(media.Name, false) : "File";
        var readableText = MetaAiMessages.Text(message);
        var text = string.IsNullOrWhiteSpace(readableText) ? mediaLabel ?? message.Type ?? "Message" : readableText;
        text = (!string.IsNullOrWhiteSpace(readableText) && MessageText.IsMarkdown(message)
            ? MessageText.Readable(message) : MessageText.PlainText(text)).Replace('\r', ' ').Replace('\n', ' ');
        return text.Length > 160 ? text[..160] + "…" : text;
    }

    // ReadMark is a conversation position, which may be on the reader's own message.
    // SeenBy separately controls whether an outgoing message is labelled Read.
    private static IReadOnlyList<ReadFace> ReadFaces(ChatMessage message, ChatSummary chat, IReadOnlyDictionary<string, ChatMessage> loaded)
    {
        if (!ReceiptRules.IsGroup(chat) || !ReceiptRules.HasReceipts(chat) || message.IsDeleted || message.IsHidden) return [];
        if (message.Delivery.ReadMark is not { Count: > 0 } marks) return [];
        var people = People.Of(chat.Participants);
        var faces = new List<ReadFace>();
        foreach (var id in marks.Distinct(StringComparer.Ordinal))
        {
            // Saved/older pages can still carry the previous mark after the current page has
            // moved it. Keep only the newest explicit mark; SeenBy alone never invents one.
            if (loaded.Values.Any(other => other.ChatId == message.ChatId && !other.IsDeleted && !other.IsHidden &&
                other.Delivery.ReadMark?.Contains(id) == true &&
                (other.Timestamp > message.Timestamp || other.Timestamp == message.Timestamp &&
                    string.CompareOrdinal(other.Id, message.Id) > 0))) continue;
            var person = people.GetValueOrDefault(id);
            if (person is { IsSelf: true }) continue;
            // Somebody who has left the conversation, or whose participant row has not arrived, still read it.
            faces.Add(new(id, person?.AvatarUrl, person?.DisplayName ?? "Someone", AvatarOverrideIdentity.ForParticipant(chat, id)));
        }
        return faces;
    }

    private static string? DeliveryText(ChatMessage message, ChatSummary chat)
    {
        if (!message.IsOutgoing || message.IsDeleted) return null;
        var delivery = message.Delivery;
        if (ScheduledSendRows.Is(delivery.SendState)) return ScheduledSendRows.Describe(delivery.SendState, message.Timestamp, DateTimeOffset.Now);
        if (ReceiptRules.IsRead(message, chat)) return "Read";
        if (ReceiptRules.IsDelivered(message, chat)) return "Delivered";
        if (PendingRows.Of(message) is { } local) return local switch
        {
            LocalSendState.Sending or LocalSendState.Pending => "Sending…",
            LocalSendState.Held => "Not sent yet · Undo takes it back",
            LocalSendState.Unconfirmed => "Not confirmed yet · It won't be sent twice",
            LocalSendState.Unknown => "May not have sent · Check the conversation before sending it again",
            // Retry, Edit and Remove sit beside these words on the row (MessageBubble), and the reason is its tooltip.
            _ => "Not sent",
        };
        return delivery.SendState switch
        {
            "SUCCESS" => "Sent", "PENDING" => "Sending…", "FAIL_RETRIABLE" => "Send failed", "FAIL_PERMANENT" => "Send failed", _ => null
        };
    }

    // Sending, failed and uncertain states come first; otherwise read, delivered, then sent. SMS never reports read, and
    // a group is read only once everyone else in it has read (ReceiptRules).
    private static string? Stage(ChatMessage message, ChatSummary chat)
    {
        if (!message.IsOutgoing || message.IsDeleted) return null;
        var delivery = message.Delivery;
        switch (PendingRows.Of(message))
        {
            case LocalSendState.Sending or LocalSendState.Pending or LocalSendState.Unconfirmed or LocalSendState.Held: return "sending";
            case LocalSendState.Unknown: return "unknown";
            case LocalSendState.Rejected or LocalSendState.AttachmentRejected: return "failed";
        }
        switch (delivery.SendState)
        {
            case "PENDING" or ScheduledSendRows.Scheduled or ScheduledSendRows.Scheduling: return "sending";
            case var state when ScheduledSendRows.IsNotSent(state): return "failed";
            case "FAIL_RETRIABLE" or "FAIL_PERMANENT": return "failed";
        }
        if (ReceiptRules.IsRead(message, chat)) return "read";
        if (ReceiptRules.IsDelivered(message, chat)) return "delivered";
        return delivery.SendState == "SUCCESS" ? "sent" : null;
    }

    // A conversation's people by id, the first one listed winning, as in a search through the list. Made once per
    // participant list, which a conversation's every copy (`with`) shares, instead of searched several times for every row.
    private static class People
    {
        private static readonly ConditionalWeakTable<IReadOnlyList<ChatParticipant>, Index> Indexes = new();
        private sealed record Index(int Count, Dictionary<string, ChatParticipant> ById);
        public static Dictionary<string, ChatParticipant> Of(IReadOnlyList<ChatParticipant> participants)
        {
            if (Indexes.TryGetValue(participants, out var index) && index.Count == participants.Count) return index.ById;
            var byId = new Dictionary<string, ChatParticipant>(participants.Count, StringComparer.Ordinal);
            foreach (var person in participants) byId.TryAdd(person.Id, person);
            Indexes.AddOrUpdate(participants, new(participants.Count, byId));
            return byId;
        }
    }
}

/// <summary>
/// What a message works out from itself alone, once per message object: a render draws the same objects again and again,
/// and the text work here (a full parse with the link pattern) would otherwise run for every row on every receipt.
/// </summary>
internal sealed class MessageFacts
{
    private static readonly ConditionalWeakTable<ChatMessage, MessageFacts> Table = new();
    private static int textDerivations;
    // How many times a message's text has been worked out, for the checks: a receipt on one row works out one.
    internal static int TextDerivations => Volatile.Read(ref textDerivations);

    private readonly ChatMessage message;
    private bool? shortEmojiText;
    private string? preview;
    private string? attachmentText;
    private MessageFacts(ChatMessage message) { this.message = message; Key = MessageIdentity.Key(message); }
    public static MessageFacts Of(ChatMessage message) => Table.GetValue(message, static value => new(value));

    public string Key { get; }
    // Whether its words alone are a short run of emoji, drawn large.
    public bool ShortEmojiText => shortEmojiText ??= Counted(() => EmojiText.IsShortEmojiOnly(MessageText.PlainText(message)));
    // How a reply quoting it shows it.
    public string Preview => preview ??= Counted(() => MessageRow.PreviewText(message));
    // Its files in words; photos draw themselves.
    public string AttachmentText => attachmentText ??= string.Join("\n", message.Attachments.Where(a => a.Type != "img" && a.MimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true).Select(a =>
        $"{(a.IsVoiceNote ? "Voice message" : a.IsSticker ? "Sticker" : a.IsGif ? "GIF" : a.Type switch { "img" => "Image", "video" => "Video", "audio" => "Audio", _ => "File" })}" +
        (string.IsNullOrWhiteSpace(a.Name) ? "" : $" · {a.Name}") + (a.Size is > 0 ? $" · {a.Size / 1024.0:0.#} KB" : "")));

    private static T Counted<T>(Func<T> derive) { Interlocked.Increment(ref textDerivations); return derive(); }
}
