using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Messenger;

// Messenger's answers to the routers, on this account (IConversationService, IMediaService). Messenger does everything
// the routers route; it alone changes an existing group.
internal sealed partial class MessengerBackend : IConversationService, IMediaService
{
    public ServiceTag Tag => ServiceTags.Messenger;
    bool IConversationService.AnyConnected => IsConnected;
    bool IConversationService.IsConnected(string chatId) => IsConnected;
    bool IConversationService.IsScopeConnected(string scope) => scope == ServiceTags.Messenger.Prefix && IsConnected;
    bool IConversationService.IsConfigured(string scope) => SessionSaved;

    // Its history is kept on this PC by its helper, so a window around any moment can be read. Its opening waits for
    // its read (no held history): that comes from the helper's memory within milliseconds, and the messages it delivers
    // as it connects reach a merge's saved copy through their events.
    bool IConversationService.CanReadWindow(string chatId) => true;
    // Its helper's own store, skipped when the pipe is busy: still never a request.
    ValueTask<ChatMessage?> IConversationService.PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => PeekMessageAsync(chatId, messageId, cancellationToken);
}
