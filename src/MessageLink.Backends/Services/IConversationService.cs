using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

/// <summary>
/// One account's answers to everything the routers hand on by id: a conversation id, a scope or an account id. Each
/// backend implements it itself (Voice's and Hermes' one backend for all their accounts), and ConversationOwners finds
/// the account an id names. What a service has not built is refused by the defaults here, in the words services share
/// (<see cref="Cannot"/>, RoutedWords); a service with words of its own says them in its backend. Unknown capability
/// means unavailable: a member a backend leaves to its default refuses, and ConversationOwnersChecks pins which those
/// are.
/// </summary>
/// <remarks>
/// The member names are the Core ports' (IChatReader, IMessageSender, IContactBackend, ...) wherever one says the same,
/// so a backend that serves that port answers here with the same method.
/// </remarks>
internal interface IConversationService
{
    ServiceTag Tag { get; }

    // ---- connection (MessagingRouter, IProviderConnectionState) ----
    /// <summary>This account's connection; for Voice's and Hermes' backends, whether any of theirs is
    /// connected.</summary>
    bool AnyConnected { get; }
    bool IsConnected(string chatId);
    /// <summary>A scope without an account key: the prefix itself, or Voice's per-account scope.</summary>
    bool IsScopeConnected(string scope);
    bool IsConfigured(string scope);
    bool NeedsSignInOnly(string scope) => false;

    // ---- reading (MessagingRouter) ----
    /// <summary>Whether a window around any moment can be read here; a service that searches only what this session
    /// loaded cannot.</summary>
    bool CanReadWindow(string chatId) => false;
    Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default)
        => Task.FromException<HistoryWindow>(new NotSupportedException(RoutedWords.CantOpenAtMessage));
    /// <summary>What the service already holds after <paramref name="after"/>; null when the opening waits for its
    /// read.</summary>
    Task<HeldHistory?> ReadHeldAsync(string chatId, DateTimeOffset after, int limit, CancellationToken cancellationToken = default) => Task.FromResult<HeldHistory?>(null);
    Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default);
    Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default);
    Task LoadLinkPreviewsAsync(string chatId, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default);
    /// <summary>Only memory the service already holds: never a request (IMessagePeek).</summary>
    ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken);
    /// <summary>The same memory, whole copies only: where a service keeps some messages in part
    /// (ConversationService.HoldsPartialCopies).</summary>
    ValueTask<ChatMessage?> PeekWholeAsync(string chatId, string messageId, CancellationToken cancellationToken) => PeekAsync(chatId, messageId, cancellationToken);
    Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default);
    Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default);
    /// <summary>One read nobody asked for, out of the account's budget where it has one.</summary>
    bool TryTakeUnaskedRead(string chatId) => true;

    // ---- sending and actions (MessagingRouter) ----
    Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default);
    Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default);
    Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default)
        => Task.FromException(Cannot(Tag, "edit a message"));
    Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default)
        => Task.FromException(Cannot(Tag, "remove a message"));
    Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        => Task.FromResult(new MessageActionOptions(false, [], []));
    Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
        => Task.FromException<SendReceipt>(Cannot(Tag, "reply to a message"));
    Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default)
        => Task.FromException(Cannot(Tag, "react to a message"));
    /// <summary>The conversation described without offering to change it, where the service's own archive is not an
    /// operation this build performs.</summary>
    async Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default)
        => new(await GetChatAsync(chatId, cancellationToken).ConfigureAwait(false), false);
    Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        => Task.FromException<ChatSummary>(Cannot(Tag, "change what a conversation is"));
    Task DeleteChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromException(Cannot(Tag, "delete a conversation"));

    // ---- directory (DirectoryRouter), by account id; groups by conversation id ----
    Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default);
    Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default);
    /// <summary>Instagram alone cannot open a conversation without sending into it.</summary>
    Task<ChatSummary> StartDirectWithMessageAsync(ContactPerson contact, string text, CancellationToken cancellationToken = default)
        => throw new SendException(false, RoutedWords.OpensWithoutSending);
    /// <summary>Who this account writes to most, where the service keeps such a ranking; unknown is nothing.</summary>
    Task<IReadOnlyList<ContactPerson>?> GetFrequentContactsAsync(string accountId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ContactPerson>?>(null);
    ChatSummary? FindDirectChat(ContactPerson contact);
    Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default);
    Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default);
    Task<ChatSummary> RenameGroupAsync(string chatId, string title, CancellationToken cancellationToken = default) => throw RoutedWords.NotMessengerGroup();
    Task<ChatSummary> AddGroupMembersAsync(string chatId, IReadOnlyList<ContactPerson> people, CancellationToken cancellationToken = default) => throw RoutedWords.NotMessengerGroup();
    Task<ChatSummary> RemoveGroupMemberAsync(string chatId, string personId, CancellationToken cancellationToken = default) => throw RoutedWords.NotMessengerGroup();

    // ---- typing (TypingRouter); only a service whose ConversationService.SendsTyping is set is asked to send ----
    Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    /// <summary>Every composer edit, in any conversation, to every account; each decides for itself whether it
    /// cares.</summary>
    void NoteComposerActivity(string? chatId) { }

    /// <summary>A refusal in the words services share: "Hermes in Message Link cannot edit a message."</summary>
    static BackendException Cannot(ServiceTag tag, string what) => new(BackendFailure.Unsupported, $"{tag.Name} in Message Link cannot {what}.");
}

/// <summary>
/// One account's media for MediaRouter: attachments out by conversation id, attachments in by the account their media
/// name says. Google Messages answers it from GoogleMediaBackend; every other service from its one backend.
/// </summary>
internal interface IMediaService
{
    // ---- attachments out ----
    Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default);
    Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default);
    Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default);
    Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null);
    bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) => false;
    Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(RoutedWords.NoPhotoSet);
    /// <summary>Whether every photo can be drawn when Send is pressed: Google Messages' alone (its copies carry their
    /// receipts).</summary>
    bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files) => false;

    // ---- attachments in: the shelf is the router's disk cache and video-still notes ----
    Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false);
    /// <summary>A picture read from the service when the disk cache does not hold it
    /// (ConversationService.ImageKey).</summary>
    Task<byte[]> ReadImageAsync(MessageAttachment attachment, bool inline, IMediaShelf shelf, CancellationToken cancellationToken)
        => ReadImageAsync(attachment, cancellationToken, inline);
    /// <summary>The whole video a still is made from (VideoStills), read as playing it reads it.</summary>
    async Task<byte[]> ReadVideoAsync(MessageAttachment video, IMediaShelf shelf, CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        await CopyToAsync(video, memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }
    Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default);
    /// <summary>The attachment's bytes for a save, or for a kept clip's first read (ClipKey). Drafts and saved photos
    /// the router serves first.</summary>
    Task CopyToAsync(MessageAttachment attachment, Stream destination, IMediaShelf shelf, CancellationToken cancellationToken)
        => CopyToAsync(attachment, destination, cancellationToken);
    bool CanSave(MessageAttachment attachment);
}

/// <summary>What MediaRouter lends a service for reading: its encrypted disk cache, and its note of a provider's own
/// video still.</summary>
internal interface IMediaShelf
{
    /// <summary>From the disk cache when it holds <paramref name="key"/>, otherwise fetched and then kept. A null key
    /// is fetched each time.</summary>
    Task<byte[]> KeptAsync(string? key, Func<CancellationToken, Task<byte[]>> fetch, CancellationToken cancellationToken);
    void NoteProviderStill(MessageAttachment video);
}
