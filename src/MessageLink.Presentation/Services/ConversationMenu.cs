using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>An item of a conversation's menu, in the list and a conversation window's ⋯; <see cref="ConversationMenu.Layout"/> orders them.</summary>
public enum ConversationMenuItem
{
    /// <summary>Open in new window, or Move to main window.</summary>
    Window, KeepOnTop, Details, SharedContent, MessengerPage, NewHermesConversation,
    Pin, MarkUnread, SendReadReceipt, Mute, RemindMe, Labels, Archive,
    /// <summary>Custom name and photo, set and removed. <see cref="AddContact"/> is its place: the item comes as the menu opens.</summary>
    NameAndPhoto, AddContact, Merge,
    Export, Block, NotSpam,
    Delete,
}

/// <summary>The name half of Name and photo: Set custom name… or Change custom name…, and whether Remove custom name goes with it.</summary>
public sealed record NameOffer(string Label, bool Remove);

/// <summary>
/// The order and groups of a conversation's menu (owner, 2026-11-30, #195): where it is shown, then what is kept about it on every device, then what
/// it is called and who it is, then what leaves Message Link, then Delete alone. An item offered only for some conversations sits in the group it
/// belongs to (a Messenger conversation's web page beside Shared content, Hermes' New conversation in the first group, Not spam where Block would be).
/// Also the custom name's words, which the list's menu and the conversation header's share: "custom name", never Rename, which Messenger's Rename
/// group… uses for a change every member sees.
/// </summary>
public static class ConversationMenu
{
    public const string NameAndPhoto = "Name and photo", SetName = "Set custom name…", ChangeName = "Change custom name…", RemoveName = "Remove custom name";

    private static readonly ConversationMenuItem[][] Groups =
    [
        [ConversationMenuItem.Window, ConversationMenuItem.KeepOnTop, ConversationMenuItem.Details, ConversationMenuItem.SharedContent,
            ConversationMenuItem.MessengerPage, ConversationMenuItem.NewHermesConversation],
        [ConversationMenuItem.Pin, ConversationMenuItem.MarkUnread, ConversationMenuItem.SendReadReceipt, ConversationMenuItem.Mute,
            ConversationMenuItem.RemindMe, ConversationMenuItem.Labels, ConversationMenuItem.Archive],
        [ConversationMenuItem.NameAndPhoto, ConversationMenuItem.AddContact, ConversationMenuItem.Merge],
        [ConversationMenuItem.Export, ConversationMenuItem.Block, ConversationMenuItem.NotSpam],
        [ConversationMenuItem.Delete],
    ];

    /// <summary>
    /// The items <paramref name="offered"/> for a conversation, in order, with null where a separator goes: between two groups that each offer
    /// something, never at either end or twice in a row.
    /// </summary>
    public static IReadOnlyList<ConversationMenuItem?> Layout(Func<ConversationMenuItem, bool> offered)
    {
        var layout = new List<ConversationMenuItem?>();
        foreach (var group in Groups)
        {
            var items = group.Where(offered).ToArray();
            if (items.Length == 0) continue;
            if (layout.Count > 0) layout.Add(null);
            foreach (var item in items) layout.Add(item);
        }
        return layout;
    }

    /// <summary>
    /// Set custom name… until one is set (<paramref name="named"/>), then Change custom name… with Remove custom name. A merged conversation always
    /// has a name of its own (the merge's), so it offers Change alone, with no service name to go back to.
    /// </summary>
    public static NameOffer Name(ChatSummary chat, bool named) =>
        MergedConversations.IsMerged(chat.Id) ? new(ChangeName, false) : named ? new(ChangeName, true) : new(SetName, false);
}
