using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services.Messenger;

internal sealed partial class MessagingRouter
{
    public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
    {
        if (Accounts is null) return await LegacyChatsAsync(olderThan, cancellationToken);
        await Accounts.LoadAsync(cancellationToken);
        var sources = Accounts.Added.Where(a => a.Google?.Files.SessionSaved == true || a.Messenger?.SessionSaved == true || a.Instagram?.HasSavedSession == true).ToArray();
        if (olderThan is null ? sources.Length == 0 : !AccountsChatCursor.IsAccounts(olderThan))
            return await LegacyChatsAsync(olderThan, cancellationToken);
        var previous = olderThan is null ? null : AccountsChatCursor.Decode(olderThan);
        var cursors = previous?.Positions;
        var tasks = new List<Task<(string Key, Page<ChatSummary> Page)>>();
        async Task<(string, Page<ChatSummary>)> Read(string key, Func<string?, CancellationToken, Task<Page<ChatSummary>>> read, string scope, string name)
        {
            var cursor = cursors?.GetValueOrDefault(key);
            var page = await PartialChatPages.ReadAsync(() => read(cursor, cancellationToken), scope, name, cursor ?? "retry:first", cancellationToken);
            return (key, page);
        }
        if (cursors is null || cursors.ContainsKey(AccountsChatCursor.Legacy))
            tasks.Add(Read(AccountsChatCursor.Legacy,(cursor, token) => LegacyChatsAsync(cursor == "retry:first" ? null : cursor, token), "legacy:", "Services"));
        foreach (var account in sources)
        {
            var key = account.Registration.Key;
            if (cursors is not null && !cursors.ContainsKey(key)) continue;
            IChatReader reader = (IChatReader?)account.Google ?? (IChatReader?)account.Messenger ?? account.Instagram!;
            var prefix = (account.Google is not null ? ServiceTags.GoogleMessages : account.Messenger is not null ? ServiceTags.Messenger : ServiceTags.Instagram).Prefix;
            tasks.Add(Read(key, (cursor, token) => reader.GetChatsAsync(cursor == "retry:first" ? null : cursor, token), account.Slot.Ids.Qualify(prefix), account.Registration.Service));
        }
        var pages = await Task.WhenAll(tasks);
        var next = AccountsChatCursor.Next(pages, previous);
        return new(pages.SelectMany(p => p.Page.Items).OrderByDescending(c => c.LastActivity).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray(), next is not null,
            next, null,
            Warning: string.Join(" ", pages.Select(p => p.Page.Warning).Where(w => !string.IsNullOrEmpty(w))),
            UnavailableScopes: pages.SelectMany(p => p.Page.UnavailableScopes ?? []).Distinct().ToArray());
    }
}
