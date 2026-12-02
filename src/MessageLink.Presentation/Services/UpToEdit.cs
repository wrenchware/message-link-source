using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>What only the conversation's view knows when Up is pressed in its message box.</summary>
public interface IUpToEditScreen
{
    /// <summary>The box's own text, which can be ahead of the composer's.</summary>
    string Text { get; }
    /// <summary>A dialog is open anywhere in the app.</summary>
    bool DialogOpen { get; }
    /// <summary>The hosting window is in front (a probe's window stands in for one).</summary>
    bool Active { get; }
    bool Closed { get; }
    /// <summary>
    /// Whether Instagram would answer the message's options from its memory: it does for a message this session has read on a
    /// page, and reads the thread for any other. Memory only; asks Instagram nothing.
    /// </summary>
    bool InstagramHolds(ChatMessage message);
}

/// <summary>The message Up edits, with what the view begins the composer edit with.</summary>
public sealed record UpToEditStart(ChatMessage Message, ProfileEpoch? Epoch, int MaxEditLength);

/// <summary>
/// Up in an empty message box: edit your newest message in the composer, on Messenger and Instagram where the service says it
/// can be edited (<see cref="EditTarget"/>). Only with nothing written, no reply chosen, no photo waiting and no edit already
/// in the box; otherwise Up is left to the box exactly as before. The view begins the composer edit with what
/// <see cref="BeginAsync"/> gives back, the same edit the message menu's Edit message starts.
/// </summary>
/// <remarks>Runs on the interface thread. <paramref name="photoWaiting"/> is the attachment transfers' HasPhoto.</remarks>
public sealed class UpToEdit(ConversationViewModel history, ComposerViewModel composer, MessageActionsViewModel actions, Func<bool> photoWaiting,
    IUpToEditScreen screen, Action<string> log)
{
    private bool underWay;

    /// <summary>The newest message Up would edit, or null to leave the key to the box.</summary>
    public ChatMessage? Choose()
    {
        if (underWay || composer.IsEditing || screen.DialogOpen || !string.IsNullOrEmpty(screen.Text) || composer.HasReply || photoWaiting()) return null;
        var choice = EditTarget.Choose(history.Messages, history.SendChatId, EditTarget.ProviderHolds(history.IsFromProviderPage, InstagramHolds));
        if (choice.Message is null) log($"edit shortcut none reason={choice.Reason}");
        return choice.Message;
    }

    // Any failure of the screen's check counts as not held (Instagram's services may already have ended).
    private bool InstagramHolds(ChatMessage message)
    {
        try { return screen.InstagramHolds(message); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Asks the service whether <paramref name="message"/> can be edited (reusing a recent answer), then whether anything moved
    /// meanwhile. Null when the view closed, the service refused, or the user did something else while it was asked.
    /// </summary>
    public async Task<UpToEditStart?> BeginAsync(ChatMessage message)
    {
        underWay = true;
        try
        {
            var route = history.SendChatId;
            var (options, epoch) = await actions.GetMenuAsync(message, reuseRecent: true);
            if (screen.Closed) return null;
            if (!options.CanEdit) { log($"edit shortcut none reason={EditTarget.NotEditable}"); return null; }
            // Whatever moved while the service was asked — another route, another window in front, words typed — wins.
            if (history.SendChatId != route || !screen.Active || !string.IsNullOrEmpty(screen.Text) || composer.HasReply ||
                composer.IsEditing || screen.DialogOpen)
            { log("edit shortcut none reason=changed"); return null; }
            return new(message, epoch, options.MaxEditLength);
        }
        finally { underWay = false; }
    }
}
