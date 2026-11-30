using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

/// <summary>
/// The open conversation's details, the one copy the header's title, Details and Copy name are drawn from. Every change
/// comes through here: the conversation opened (<see cref="Open"/>), a read of it (<see cref="BeginRead"/> before it,
/// <see cref="Took"/> after), and a change another device or this one shared (<see cref="Shared"/>). The history's own
/// copy and the cache's are the view model's to keep, from what this answers.
/// </summary>
/// <param name="titleChanged">Told when <see cref="Current"/>'s title changed.</param>
public sealed class OpenChatDetails(Action titleChanged)
{
    // Counts shared changes; a read's stamp is the count when it began.
    private long changes;
    // The latest shared change and the latest that carried names, each with its count, for a read begun before them. One of
    // each is enough: a change gives every setting it carries, so a later one leaves nothing of an earlier but its names.
    private (long At, ReappliedChat Row)? latest, latestNamed;

    public ChatSummary? Current { get; private set; }

    public void Open(ChatSummary chat) { latest = latestNamed = null; Set(chat); }

    public void Close() { latest = latestNamed = null; Set(null); }

    /// <summary>Taken before a read of the conversation's details begins, and handed back with what it read.</summary>
    public long BeginRead() => changes;

    /// <summary>
    /// What a read begun at <paramref name="stamp"/> brought, with the shared changes taken since laid back over it in the order they
    /// came: the open conversation's details from here on. A read is the service's copy as it was when asked, and the change it missed
    /// would otherwise be undone until the next open. Of a named change only the names are laid over it (the title, each person's
    /// name): the change carries the copy the reader last held, older than this read, and who is in the conversation and who is a
    /// contact are the read's (a contact's link loads its card unasked).
    /// </summary>
    public ChatSummary Took(ChatSummary read, long stamp)
    {
        var chat = read;
        foreach (var (at, row) in new[] { latestNamed, latest }.OfType<(long At, ReappliedChat Row)>().DistinctBy(change => change.At))
            if (at > stamp && row.Chat.Id == read.Id) chat = Names(ChatListViewModel.WithShared(chat, row.Chat, names: false), row);
        Set(chat);
        return chat;
    }

    private static ChatSummary Names(ChatSummary chat, ReappliedChat row)
    {
        if (!row.Names) return chat;
        var named = row.Chat.Participants.DistinctBy(person => person.Id).ToDictionary(person => person.Id, person => person.DisplayName, StringComparer.Ordinal);
        return chat with { Title = row.Chat.Title, Participants = [.. chat.Participants.Select(person =>
            named.TryGetValue(person.Id, out var name) ? person with { DisplayName = name } : person)] };
    }

    /// <summary>
    /// A shared change (<see cref="ChatListViewModel.WithShared"/>), taken when it is the open conversation's. False for any other.
    /// </summary>
    public bool Shared(ReappliedChat row)
    {
        if (Current is not { } chat || chat.Id != row.Chat.Id) return false;
        latest = (++changes, row);
        if (row.Names) latestNamed = latest;
        Set(ChatListViewModel.WithShared(chat, row.Chat, row.Names));
        return true;
    }

    private void Set(ChatSummary? chat)
    {
        var title = Current?.Title;
        Current = chat;
        if (chat?.Title != title) titleChanged();
    }
}
