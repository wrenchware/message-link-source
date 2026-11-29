namespace MessageLink.Presentation.Services;

/// <summary>The keys the message box decides about; every other key is <see cref="Other"/>.</summary>
public enum ComposerKey { Other, Enter, Escape, Up, Down, V }

[Flags]
public enum KeyModifiers { None = 0, Control = 1, Shift = 2, Alt = 4, Windows = 8 }

/// <summary>What one key press in the message box does.</summary>
public enum ComposerKeyAction
{
    /// <summary>The key is the box's own: typing, the caret, a new line.</summary>
    LeaveToBox,
    OpenServicePicker,
    CancelEdit,
    CancelReply,
    /// <summary>Handled, and nothing happens: a held key's repeat, or any key while a draft is restored or an edit saved.</summary>
    Swallow,
    SaveEdit,
    /// <summary>The view asks <see cref="UpToEdit.Choose"/>; it handles the key only when that gives a message, and otherwise
    /// leaves it to the box.</summary>
    AskUpToEdit,
    PastePhoto,
    SendLater,
    Send,
}

public readonly record struct ComposerKeyRoute(ComposerKeyAction Action)
{
    /// <summary>Whether the view marks the key handled (for <see cref="ComposerKeyAction.AskUpToEdit"/>, only once it has a message).</summary>
    public bool Handled => Action is not (ComposerKeyAction.LeaveToBox or ComposerKeyAction.AskUpToEdit);
}

/// <summary>The composer's state a key press is decided by.</summary>
/// <param name="HasMembers">A merged conversation, whose service picker Alt+Down opens.</param>
/// <param name="Ready">False while a draft is being restored: the box stays enabled (for its focus and look) but read-only.</param>
/// <param name="SendLaterMenu">Scheduled sends are available here, so the send button carries the Send later menu.</param>
/// <param name="CanSchedule">Asked only for a first Ctrl+Shift+Enter with the Send later menu: it reads the whole draft.</param>
/// <param name="PhotoWaiting">Asked only for a first Ctrl+Shift+Enter with the Send later menu, once the message can be scheduled.</param>
/// <param name="ClipboardMayHoldPhoto">Asked only for Ctrl+V outside an edit.</param>
public sealed record ComposerKeyFacts(bool HasMembers, bool Editing, bool HasReply, bool Ready, bool SavingEdit, Func<bool> CanSchedule,
    Func<bool> PhotoWaiting, bool SendLaterMenu, Func<bool> ClipboardMayHoldPhoto);

public readonly record struct ComposerKeyInput(ComposerKey Key, KeyModifiers Modifiers, bool Repeat, ComposerKeyFacts Facts);

/// <summary>
/// What Enter, Shift+Enter, Esc, Up, Alt+Down, Ctrl+V and Ctrl+Shift+Enter do in the message box, first match winning. A
/// modifier a row does not name is allowed. A held key (a repeat) acts once, on its first press; Esc acts on every press.
/// </summary>
public static class ComposerKeys
{
    public static ComposerKeyRoute Route(ComposerKeyInput input)
    {
        var (key, modifiers, repeat, facts) = input;
        bool Held(KeyModifiers modifier) => (modifiers & modifier) != 0;
        static ComposerKeyRoute To(ComposerKeyAction action) => new(action);
        ComposerKeyRoute Once(ComposerKeyAction action) => new(repeat ? ComposerKeyAction.Swallow : action);

        if (key == ComposerKey.Down && Held(KeyModifiers.Alt) && facts.HasMembers && !facts.Editing) return Once(ComposerKeyAction.OpenServicePicker);
        if (key == ComposerKey.Escape && facts.Editing) return To(ComposerKeyAction.CancelEdit);
        if (key == ComposerKey.Escape && facts.HasReply) return To(ComposerKeyAction.CancelReply);
        // The box stays enabled while a draft is restored (ReadOnly blocks ordinary edits); this also closes the paste and
        // Enter paths below for that time, and while an edit is saved.
        if (!facts.Ready || facts.SavingEdit) return To(ComposerKeyAction.Swallow);
        // Shift+Enter is a new line in an edit, as in a message.
        if (key == ComposerKey.Enter && facts.Editing && !Held(KeyModifiers.Shift)) return Once(ComposerKeyAction.SaveEdit);
        if (key == ComposerKey.Up)
            return To(!repeat && modifiers == KeyModifiers.None
                ? ComposerKeyAction.AskUpToEdit : ComposerKeyAction.LeaveToBox);
        if (key == ComposerKey.V && !facts.Editing && Held(KeyModifiers.Control) && facts.ClipboardMayHoldPhoto()) return Once(ComposerKeyAction.PastePhoto);
        // Send later is text only, and not offered while editing.
        if (key == ComposerKey.Enter && facts.SendLaterMenu && Held(KeyModifiers.Control) && Held(KeyModifiers.Shift))
            return To(!repeat && facts.CanSchedule() && !facts.PhotoWaiting() ? ComposerKeyAction.SendLater : ComposerKeyAction.Swallow);
        // Taken before the multiline box turns Enter into a new line.
        if (key == ComposerKey.Enter && !Held(KeyModifiers.Shift)) return Once(ComposerKeyAction.Send);
        return To(ComposerKeyAction.LeaveToBox);
    }
}
