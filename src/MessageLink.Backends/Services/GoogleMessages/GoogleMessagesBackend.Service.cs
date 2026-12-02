using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Google Messages' answers to the routers, on this account's paired phone (IConversationService); its media are
// GoogleMediaBackend's. Google can remove a message but has no way to edit one, and changes no existing group.
internal sealed partial class GoogleMessagesBackend : IConversationService
{
    public ServiceTag Tag => ServiceTags.GoogleMessages;
    bool IConversationService.AnyConnected => CanReceive;
    bool IConversationService.IsConnected(string chatId) => CanReceive;
    bool IConversationService.IsScopeConnected(string scope) => scope == ServiceTags.GoogleMessages.Prefix && CanReceive;
    bool IConversationService.IsConfigured(string scope) => Files.SessionSaved;
    bool IConversationService.NeedsSignInOnly(string scope) => SignInExpired;

    // A window around a moment is read from Google's archive, for a conversation it has crawled to the beginning.
    Task<HistoryWindow> IConversationService.ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken)
        => CanReadWindow(chatId) ? ReadWindowAsync(chatId, at, older, newer, cancellationToken)
            : Task.FromException<HistoryWindow>(new NotSupportedException(RoutedWords.CantOpenAtMessage));

    // A page Google's helper has just read hands its messages out for this session, so their pictures can now be
    // fetched (MediaNews): one waiting for exactly that asks again, and one refused after it is gone.
    async Task<Page<ChatMessage>> IConversationService.GetMessagesAsync(string chatId, string? olderThan, CancellationToken cancellationToken)
    {
        var page = await GetMessagesAsync(chatId, olderThan, cancellationToken);
        foreach (var read in page.Items.GroupBy(message => message.ChatId))
            MessageLink.Presentation.Services.MediaNews.Read(read.Key, read.Select(message => message.Id));
        return page;
    }

    ValueTask<ChatMessage?> IConversationService.PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult(PeekMessage(chatId, messageId));
}
