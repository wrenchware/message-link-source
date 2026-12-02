using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

// Send later from the composer: the text in the box, the message it replies to and the photos and files staged with it, kept for a chosen time instead of
// sent now (ScheduledSends). Nothing is sent from here; the words leave the box as the scheduled row appears.
public sealed partial class ComposerViewModel
{
    private readonly ScheduledSends? scheduledSends;

    // What the flyout needs: a conversation, words within its limit, and a schedule to keep them in. The send check is not
    // needed now; it is asked when the time comes.
    public bool CanSchedule => CanScheduleWith(files: false);

    /// <summary>As <see cref="CanSchedule"/>, for a message with photos or files when <paramref name="files"/>: its words may then be empty, as a send's may.</summary>
    public bool CanScheduleWith(bool files) =>
        !SchedulingHere && scheduledSends is not null && IsReady && editing is null && chatId is not null && (files || !string.IsNullOrWhiteSpace(Text)) && TextFits;

    // The words stay in the box until the schedule is kept, so a refusal has nothing to give back. Until then they are not
    // offered again: otherwise a second pick of a time would make a second scheduled message (a client's create takes no
    // name to match the first by), and Enter would send them now as well. Held per conversation: one still being kept stays held while another is
    // scheduled and kept meanwhile.
    private readonly HashSet<string> schedulingIn = new(StringComparer.Ordinal);
    private bool SchedulingHere => chatId is not null && schedulingIn.Contains(chatId);
    private void SetScheduling(string target, bool held)
    {
        if (held) schedulingIn.Add(target); else schedulingIn.Remove(target);
        OnPropertyChanged(nameof(CanSchedule)); OnPropertyChanged(nameof(CanSendOrQueue)); SendCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Schedules the box's text for <paramref name="due"/>, with <paramref name="files"/> (the window's staged photos and files, which it lets go of on true). False, with
    /// the reason in Status, when it could not.
    /// </summary>
    public async Task<bool> ScheduleAsync(DateTimeOffset due, IReadOnlyList<ScheduledAttachment>? files = null)
    {
        if (!CanScheduleWith(files is { Count: > 0 }) || scheduledSends is null || chatId is null) return false;
        var target = chatId; var body = Text;
        var reply = replies.TryGetValue(target, out var selectedReply) ? selectedReply : default;
        SetScheduling(target, true);
        try
        {
            try { await scheduledSends.ScheduleAsync(target, body, due, reply.Id, reply.Preview, files); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { Status = ex.Message; return false; }
            catch (Exception) { Status = "Couldn't schedule this message: Message Link couldn't save it."; return false; }
            // The words go only once they are kept; typing that happened meanwhile stays, as it does for a send.
            if (reply.Id is not null && replies.TryGetValue(target, out var current) && current == reply) { replies.Remove(target); NotifyReply(); }
            ClearSubmittedText(target, body);
        }
        finally { SetScheduling(target, false); }
        await FlushDraftAsync(target);
        return true;
    }

    /// <summary>The photos and files a scheduled row still carries (protocol 37), which its Edit brings back too: read by the window before it asks, as the server keeps nothing of a
    /// message taken back. Held: the same files as this run staged them, for a stand-in whose create may never have reached the server (none to read there).</summary>
    public (string ChatId, IReadOnlyList<MessageLink.Core.Messaging.MessageAttachment> Files, IReadOnlyList<ScheduledAttachment>? Held)? ScheduledFilesOf(string id) =>
        scheduledSends?.Find(id) is { } item && item.Attachments is { Count: > 0 } files
            ? (item.ChatId, files, scheduledSends.HeldFilesOf(id) is { } held && held.Count == files.Count ? held : null) : null;

    /// <summary>
    /// Edit on a scheduled row: its words and reply come back here and it is no longer scheduled. Null when nothing came back; otherwise how many of its files the server says
    /// were still to go, for the window to join to the box: none when the outcome could not be told, as the words then come back only as a copy and the original may still send.
    /// A copy of a message the server no longer holds (ScheduledEditUnresolvedException.FilesBack) brings them all back with it.
    /// <paramref name="ready"/> (the window reading the row's files) runs first, inside the one Edit of the row under way (ScheduledSends.TakeForEditAsync); false asks nothing.
    /// </summary>
    public async Task<int?> EditScheduledAsync(string id, Func<Task<bool>>? ready = null)
    {
        if (scheduledSends is null) return null;
        ScheduledSend? taken; string? unresolved = null; var filesBack = true;
        // An edit whose outcome could not be told hands the words back as a copy (the server's original may still send); the box takes them, and says so, rather than
        // presenting it as an edit that worked. Its files come back with them only where the server holds none of it any more.
        try { taken = await scheduledSends.TakeForEditAsync(id, ready); }
        catch (ScheduledEditUnresolvedException copy) { taken = copy.Copy; unresolved = copy.Message; filesBack = copy.FilesBack; }
        if (taken is not { } item) return null;
        // Its words are what was asked to come back to the box, so an edit of a sent message there ends first.
        if (Holds(item.ChatId) && !IsSavingEdit) EndEdit();
        if (item.ReplyToId is not null && !replies.ContainsKey(item.ChatId))
        { replies[item.ChatId] = (item.ReplyToId, item.ReplyPreview ?? "Reply to an earlier message"); NotifyReply(); }
        RestoreSubmittedText(item.ChatId, item.Text);
        if (Holds(item.ChatId)) ScheduleDraftSave();
        // Said where the words went: this box, or the one holding the conversation now if this one let it go meanwhile (its window closed).
        if (unresolved is not null) book.Notice(item.ChatId, unresolved);
        return filesBack ? item.Files?.Count ?? 0 : 0;
    }
}
