using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Hermes;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

/// <summary>
/// The one lookup from an id to the account that answers it, for all four routers. An id carries its service's prefix
/// (ServiceTags), an added account's ids included, and its account key names the account (ProviderAccounts); an id no
/// service owns is refused and logged by its prefix alone, never handed to Google Messages. Attachments are found by
/// their media names, and one nothing claims is still Google's: its media ids are not all prefixed.
/// </summary>
internal sealed class ConversationOwners
{
    private readonly ConversationService[] services;
    // Attachments are claimed in the routers' order: a media name is checked on the id and the source, so
    // an attachment could carry two.
    private readonly ConversationService[] mediaOrder;
    private readonly ConversationService mediaFallback;
    private readonly ConversationService unowned;

    public ConversationOwners(GoogleMessagesBackend google, GoogleMediaBackend googleMedia, MessengerBackend messenger, GoogleVoiceBackend voice,
        InstagramBackend instagram, HermesBackend? hermes = null) : this(google, googleMedia, messenger, voice, instagram, hermes, AppLog.Write) { }

    internal ConversationOwners(GoogleMessagesBackend google, GoogleMediaBackend googleMedia, MessengerBackend messenger, GoogleVoiceBackend voice,
        InstagramBackend instagram, HermesBackend? hermes, Action<string> log)
    {
        (Google, GoogleMedia, Messenger, Voice, Instagram, Hermes) = (google, googleMedia, messenger, voice, instagram, hermes);
        Unowned = new UnownedConversations(log);
        unowned = new(Unowned.Tag, _ => Unowned, _ => Unowned, () => [], _ => false) { ChangesSentMessages = false };
        // Each account is looked up when asked, so a lookup made before the server has its accounts answers for the
        // first one. An account a client still names after its removal is refused by ProviderAccounts, in its own
        // words.
        var googleService = new ConversationService(ServiceTags.GoogleMessages, id => Accounts?.Google(id) ?? google,
            id => Accounts?.GoogleMedia(id) ?? googleMedia, () => Accounts?.Googles ?? [google], GoogleMediaBackend.OwnsMedia)
            { SendsTyping = true, WarmKey = GoogleMediaBackend.WarmKey };
        var messengerService = new ConversationService(ServiceTags.Messenger, id => Accounts?.Messenger(id) ?? messenger,
            id => Accounts?.Messenger(id) ?? messenger, () => Accounts?.Messengers ?? [messenger], MessengerModels.OwnsMedia)
        {
            SendsTyping = true,
            // Messenger photos are kept in the same encrypted cache as Google Messages', so a conversation seen before
            // draws them at once on the next launch, before Messenger has reconnected; link cards' pictures the helper
            // made are among them.
            ImageKey = MessengerBackend.ImageCacheKey,
            ClipKey = MessengerBackend.ClipCacheKey,
            WarmKey = picture => MessengerBackend.ImageCacheKey(picture, inline: true),
        };
        // Every Voice id carries its account, and the one backend serves every account.
        var voiceService = new ConversationService(ServiceTags.GoogleVoice, _ => voice, _ => voice, () => [voice], GoogleVoiceModels.OwnsMedia)
            { ChangesSentMessages = false, ImageKey = (attachment, _) => attachment.Id, WarmKey = picture => picture.Id };
        // Every read is a request on the real account; Instagram announces only what arrives, and a poll names only the
        // newest of what arrived since the last. It alone keeps some messages in part: the list's words for a photo or
        // a share.
        var instagramService = new ConversationService(ServiceTags.Instagram, id => Accounts?.Instagram(id) ?? instagram,
            id => Accounts?.Instagram(id) ?? instagram, () => Accounts?.Instagrams ?? [instagram], InstagramIdentity.OwnsMedia)
        {
            SendsTyping = true,
            HoldsPartialCopies = true,
            // Kept by the picture's and the clip's own ids, which name the same one in every helper session
            // (Instagram's urls expire): each one read again is a request of the real account. Never warmed ahead, for
            // the same reason.
            ImageKey = InstagramBackend.ImageCacheKey,
            ClipKey = clip => "instagram-clip:" + InstagramIdentity.NativeMedia(clip),
            HistoryFacts = new(ReadsCostBudget: true, EchoesOwnSends: false, EventsNameEveryArrival: false),
        };
        // Hermes keeps its read state here alone and tells no service, so private reading has nothing to hold back, and
        // it only ever reports its own working line into its threads. With no Hermes on this server its threads are
        // nobody's.
        var hermesService = new ConversationService(ServiceTags.Hermes, _ => (IConversationService?)hermes ?? Unowned,
            _ => (IMediaService?)hermes ?? Unowned, () => hermes is null ? [] : [hermes], HermesBackend.OwnsMedia)
            { TellsReads = false, ChangesSentMessages = false, HistoryFacts = new(KeptOnServer: true) };
        services = [googleService, messengerService, voiceService, instagramService, hermesService];
        mediaOrder = [hermesService, voiceService, instagramService, messengerService];
        mediaFallback = googleService;
    }

    /// <summary>The added accounts, once the server has them: each service reads its account's backend from
    /// here.</summary>
    internal ProviderAccounts? Accounts { get; set; }

    /// <summary>Every service, in ServiceTags.All's order.</summary>
    internal IReadOnlyList<ConversationService> Services => services;

    /// <summary>The service whose prefix the id carries, or the refusal for an id none does.</summary>
    internal ConversationService ServiceOf(string id)
    {
        foreach (var service in services) if (service.Tag.Owns(id)) return service;
        return unowned;
    }

    /// <summary>The account the id names, in the service whose prefix it carries; the refusal for an id no service
    /// owns.</summary>
    internal IConversationService Of(string id) => ServiceOf(id).Account(id);

    /// <summary>The media of the account a conversation id names, for an attachment sent there.</summary>
    internal IMediaService MediaOf(string chatId) => ServiceOf(chatId).Media(chatId);

    internal ConversationService MediaOwner(MessageAttachment attachment)
    {
        foreach (var service in mediaOrder) if (service.OwnsMedia(attachment)) return service;
        return mediaFallback;
    }

    /// <summary>The account an attachment belongs to, as its id or else its source names it.</summary>
    internal IMediaService OfMedia(MessageAttachment attachment) => MediaOwner(attachment).Media(attachment.Id ?? attachment.SourceUrl ?? "");

    internal UnownedConversations Unowned { get; }

    // The backends themselves, for what is read from every service at once rather than routed by id: the combined chat
    // list, and constants of the one service that has them (Messenger's group limits, Instagram's first message).
    internal GoogleMessagesBackend Google { get; }
    internal GoogleMediaBackend GoogleMedia { get; }
    internal MessengerBackend Messenger { get; }
    internal GoogleVoiceBackend Voice { get; }
    internal InstagramBackend Instagram { get; }
    internal HermesBackend? Hermes { get; }
}

/// <summary>
/// One service as the routers see it before any account is reached: its tag, the media names it claims, how the
/// server's whole history reads it, and how an id finds its account. Everything an account answers is its backend's.
/// </summary>
internal sealed class ConversationService(ServiceTag tag, Func<string, IConversationService> account, Func<string, IMediaService> media,
    Func<IEnumerable<IConversationService>> accounts, Func<MessageAttachment, bool> ownsMedia)
{
    public ServiceTag Tag => tag;
    public bool OwnsMedia(MessageAttachment attachment) => ownsMedia(attachment);
    public IConversationService Account(string id) => account(id);
    public IMediaService Media(string id) => media(id);
    /// <summary>Every account the service has now: the first, then each added one that finished signing in.</summary>
    public IEnumerable<IConversationService> Accounts => accounts();
    public bool AnyConnected => Accounts.Any(each => each.AnyConnected);
    public IEnumerable<ITypingService> TypingSources => Accounts.OfType<ITypingService>();

    /// <summary>What the server's whole history reads and fills by (its budget, its echo of sends, its
    /// events).</summary>
    public HistoryFacts HistoryFacts { get; init; } = HistoryFacts.Plain;
    /// <summary>Whether its read markers reach a service, so they pass PrivateReadingGate first and ReadDrift
    /// after.</summary>
    public bool TellsReads { get; init; } = true;
    public bool HoldsPartialCopies { get; init; }
    /// <summary>Whether this account's typing is told to the other end.</summary>
    public bool SendsTyping { get; init; }
    /// <summary>
    /// Whether the service can edit or remove a sent message at all. One that can has each edit and delete checked
    /// against its offer as it goes (MessagingRouter); one that cannot refuses both in its own words, which say so
    /// better than a "too late" refusal.
    /// </summary>
    public bool ChangesSentMessages { get; init; } = true;

    // The disk keys the router's cache keeps this service's media under. Each is the attachment's own and asks no
    // account, so a picture or clip kept on disk is still drawn, played and saved from there for an added account since
    // removed, or one not yet reconnected; only a cache miss reaches the account (MediaRouter).
    /// <summary>A picture kept once read, so it draws at once on the next launch; null for one read fresh each
    /// time.</summary>
    public Func<MessageAttachment, bool, string?> ImageKey { get; init; } = (_, _) => null;
    /// <summary>A GIF delivered as a clip, so it plays without a download; null where its clips are not kept.</summary>
    public Func<MessageAttachment, string?> ClipKey { get; init; } = _ => null;
    /// <summary>A picture warmed ahead of its conversation (RecentPhotos); null for one not warmed.</summary>
    public Func<MessageAttachment, string?> WarmKey { get; init; } = _ => null;
}

/// <summary>
/// The answer for an id no service owns. An action is refused as unavailable and logged with the id's prefix alone; a
/// question about it (connected? can it be read here?) is answered no, without a line, since lists ask those often.
/// Typing goes nowhere.
/// </summary>
internal sealed class UnownedConversations(Action<string> log) : IConversationService, IMediaService
{
    internal const string ConversationWords = "This conversation isn't available.";
    internal const string AccountWords = "This account isn't available.";
    private static readonly ServiceTag None = new("", "", HasHelper: false);
    public ServiceTag Tag => None;

    private Exception Refused(string id, string action, string words)
    {
        log($"conversation refused owner=none prefix={ServiceTags.LogPrefix(id)} action={action}");
        return new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unsupported, words);
    }
    private Task Fail(string id, string action) => Task.FromException(Refused(id, action, ConversationWords));
    private Task<T> Fail<T>(string id, string action) => Task.FromException<T>(Refused(id, action, ConversationWords));
    private Task<T> FailAccount<T>(string accountId, string action) => Task.FromException<T>(Refused(accountId, action, AccountWords));

    public bool AnyConnected => false;
    public bool IsConnected(string chatId) => false;
    public bool IsScopeConnected(string scope) => false;
    public bool IsConfigured(string scope) => false;

    public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken) => Fail<HistoryWindow>(chatId, "window");
    public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken) => Fail<ChatSummary>(chatId, "chat");
    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan, CancellationToken cancellationToken) => Fail<Page<ChatMessage>>(chatId, "messages");
    public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken) => Fail<ChatMessage>(chatId, "resolve");
    public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult<ChatMessage?>(null);
    public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken) => Fail(chatId, "read");

    public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken) => Fail<SendPermission>(chatId, "send_permission");
    public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken) => Fail<SendReceipt>(chatId, "send");
    public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken) => Fail(chatId, "edit");
    public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken) => Fail(chatId, "delete");
    public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken) => Fail<MessageActionOptions>(chatId, "options");
    public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken) => Fail<SendReceipt>(chatId, "reply");
    public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken) => Fail(chatId, "react");
    public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken) => Fail<ChatSettings>(chatId, "settings");
    public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken) => Fail<ChatSummary>(chatId, "set");
    public Task DeleteChatAsync(string chatId, CancellationToken cancellationToken) => Fail(chatId, "delete_chat");

    public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken) => Fail<SendPermission>(chatId, "attachment_permission");
    public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken) => Fail<SendPermission>(chatId, "file_permission");
    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken) => Fail<AttachmentCaptionSupport>(chatId, "caption");
    public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken, string? caption) => Fail<SendReceipt>(chatId, "send_file");
    public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken) => Fail<SendReceipt>(chatId, "send_batch");

    // Reached only for Hermes' media on a server with no Hermes: any other attachment nothing claims is Google's
    // (ConversationOwners.OfMedia).
    public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken, bool inline) => Fail<byte[]>("", "image");
    public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken) => Fail("", "copy");
    public bool CanSave(MessageAttachment attachment) => false;

    public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken) => FailAccount<ContactOptions>(accountId, "contact_options");
    public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken) => FailAccount<IReadOnlyList<ContactPerson>>(accountId, "find_contacts");
    public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken) => FailAccount<ChatSummary>(contact.AccountId, "start_direct");
    public Task<ChatSummary> StartDirectWithMessageAsync(ContactPerson contact, string text, CancellationToken cancellationToken) => FailAccount<ChatSummary>(contact.AccountId, "start_with_message");
    public ChatSummary? FindDirectChat(ContactPerson contact) => null;
    public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken) => FailAccount<GroupOptions>(accountId, "group_options");
    public Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken) => FailAccount<ChatSummary>(accountId, "create_group");
    public Task<ChatSummary> RenameGroupAsync(string chatId, string title, CancellationToken cancellationToken) => Fail<ChatSummary>(chatId, "rename_group");
    public Task<ChatSummary> AddGroupMembersAsync(string chatId, IReadOnlyList<ContactPerson> people, CancellationToken cancellationToken) => Fail<ChatSummary>(chatId, "add_members");
    public Task<ChatSummary> RemoveGroupMemberAsync(string chatId, string personId, CancellationToken cancellationToken) => Fail<ChatSummary>(chatId, "remove_member");
}
