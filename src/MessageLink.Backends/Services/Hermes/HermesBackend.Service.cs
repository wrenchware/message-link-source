using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

// Hermes' answers to the routers (IConversationService, IMediaService). Hermes answers only for its own threads: text
// and pictures in, its reply out. Everything else is refused, and nothing here hands it another conversation (the
// owner's privacy line, 2026-11-14). Its threads are its profiles, set up in Settings: nobody is found, started or
// grouped there. Its pictures are its own store's, read fresh; never warmed ahead and never kept as clips.
internal sealed partial class HermesBackend : IConversationService, IMediaService
{
    private const string FromProfiles = "Hermes conversations come from its profiles in Settings.";
    private static Task<T> NotHere<T>() => Task.FromException<T>(new SendException(false, FromProfiles));

    ServiceTag IConversationService.Tag => ServiceTags.Hermes;
    bool IConversationService.IsScopeConnected(string scope) => scope == HermesIds.Scope ? AnyConnected : IsConnected(scope);
    bool IConversationService.IsConfigured(string scope) => Configured;
    ValueTask<ChatMessage?> IConversationService.PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult(PeekMessage(chatId, messageId));

    Task<ContactOptions> IConversationService.GetContactOptionsAsync(string accountId, CancellationToken cancellationToken) => NotHere<ContactOptions>();
    Task<IReadOnlyList<ContactPerson>> IConversationService.FindContactsAsync(string accountId, string query, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ContactPerson>>([]);
    Task<ChatSummary> IConversationService.StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken) => NotHere<ChatSummary>();
    ChatSummary? IConversationService.FindDirectChat(ContactPerson contact) => null;
    Task<GroupOptions> IConversationService.GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken) => Task.FromResult(new GroupOptions(false, FromProfiles));
    Task<ChatSummary> IConversationService.CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken) => NotHere<ChatSummary>();

    Task<byte[]> IMediaService.ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken, bool inline) => ReadImageAsync(attachment, cancellationToken);
}
