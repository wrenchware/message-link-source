using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Instagram;

// Instagram's answers to the routers, on this account (IConversationService, IMediaService). Instagram sends, replies,
// reacts, edits, takes back and marks read; changing a conversation's own settings and deleting one are not
// implemented, and are refused by the shared words. It searches only what this session loaded, which paging back
// reaches; its newest pages answer a held read (InstagramSessionKnowledge.HeldHistory).
internal sealed partial class InstagramBackend : IConversationService, IMediaService
{
    public ServiceTag Tag => ServiceTags.Instagram;
    bool IConversationService.AnyConnected => IsConnected;
    bool IConversationService.IsConnected(string chatId) => IsConnected;
    bool IConversationService.IsScopeConnected(string scope) => scope == ServiceTags.Instagram.Prefix && IsConnected;
    bool IConversationService.IsConfigured(string scope) => HasSavedSession;

    // A page Instagram's helper has just read hands its messages out for this session, so their pictures can now be
    // fetched (MediaNews): one waiting for exactly that asks again, and one refused after it is gone.
    async Task<Page<ChatMessage>> IConversationService.GetMessagesAsync(string chatId, string? olderThan, CancellationToken cancellationToken)
    {
        var page = await GetMessagesAsync(chatId, olderThan, cancellationToken);
        foreach (var read in page.Items.GroupBy(message => message.ChatId))
            MessageLink.Presentation.Services.MediaNews.Read(read.Key, read.Select(message => message.Id));
        return page;
    }

    ValueTask<ChatMessage?> IConversationService.PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult(PeekMessage(messageId));
    // Instagram alone keeps some messages in part: the list's words for a photo or a share. A whole copy leaves those
    // out.
    ValueTask<ChatMessage?> IConversationService.PeekWholeAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult(PeekWholeMessage(messageId));
    bool IConversationService.TryTakeUnaskedRead(string chatId) => TryTakeHistoryRead(DateTimeOffset.UtcNow);
}
