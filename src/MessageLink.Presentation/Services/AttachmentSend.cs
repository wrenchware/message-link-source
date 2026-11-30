using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>One attachment waiting in a composer, as a send reads it: the bytes held in memory, under the id its pending
/// row carries, and the connection (profile) it was chosen under. A recording has Seconds. The window's own draft type adds
/// its preview to this.</summary>
public record StagedAttachment(string Id, byte[] Bytes, string? Profile, bool IsGif = false, AttachmentFile? File = null,
    string MimeType = "image/png", double? Width = null, double? Height = null, double? Seconds = null)
{
    public string Type => File?.MimeType ?? MimeType;
    public bool IsImage => Type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    /// <summary>What the service is handed: the chosen file, or the pasted or picked picture under a name of its kind.</summary>
    public AttachmentFile SendFile => File ?? Picture(Bytes, IsGif ? "image/gif" : MimeType);

    public static AttachmentFile Picture(byte[] bytes, string mimeType) => new(mimeType switch
    {
        "image/gif" => "Animation.gif",
        "image/jpeg" => "Clipboard photo.jpg",
        _ => "Clipboard photo.png",
    }, mimeType, bytes.Length, ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult<Stream>(new MemoryStream(bytes, false)); });

    /// <summary>The picture as its pending row draws it, from these same bytes (DraftMediaStore).</summary>
    public MessageAttachment PendingPicture(string? caption = null) =>
        new(File?.Name ?? (IsGif ? "GIF" : "Photo"), "image", Type, Bytes.LongLength, false, IsGif, false, Id,
            DraftMediaStore.Put(Id, Bytes, Type), Width: Width, Height: Height, Caption: caption);

    /// <summary>A file or video as its pending row draws it, in its confirmed shape (AttachmentBatchRules.PendingFile).</summary>
    public MessageAttachment PendingFile(string? caption) =>
        AttachmentBatchRules.PendingFile(Id, File?.Name, Type, Bytes.LongLength, DraftMediaStore.Put(Id, Bytes, Type), caption);
}

/// <summary>The composer's side of a send, called on the caller's own context (the interface thread) as the send goes.</summary>
public interface IAttachmentSendView
{
    /// <summary>A problem to show.</summary>
    void Notice(string text);
    /// <summary>Progress or success, which the conversation itself already shows.</summary>
    void Advise(string text);
    /// <summary>These attachments' rows are drawn in the conversation: their tiles leave the strip.</summary>
    void Drawn(IReadOnlyCollection<string> ids);
    /// <summary>These attachments were submitted (accepted, or refused onto their row with Retry): they leave the draft.</summary>
    void Submitted(IReadOnlyCollection<string> ids);
    /// <summary>The words leave the composer, in the turn their message (a caption's photo, or their own bubble) is drawn.</summary>
    void TextLeaving();
    /// <summary>Words that left and were not submitted come back to the composer.</summary>
    void TextReturned();
}

/// <summary>A send about to go. Accepted is what words queued behind it wait for (true once every attachment, and the
/// separate words if any, were accepted), there before RunAsync starts so a caller can hand it out first: the send calls
/// its view before it first waits, and words queued from there must not wait on the upload before. RunAsync, once, says at
/// its end whether the words went with it.</summary>
public sealed class AttachmentSending
{
    private readonly TaskCompletionSource<bool> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<TaskCompletionSource<bool>, Task<bool>>? run;

    internal AttachmentSending(Func<TaskCompletionSource<bool>, Task<bool>> run) => this.run = run;

    public Task<bool> Accepted => accepted.Task;

    public Task<bool> RunAsync() =>
        (Interlocked.Exchange(ref run, null) ?? throw new InvalidOperationException("This send already ran.")).Invoke(accepted);
}

/// <summary>
/// The rules of sending a composer's staged attachments, in the pieces SendPlan makes: the album when the service has one, every photo drawn at once
/// when the service can name each copy, one by one otherwise; the words as the caption of a single attachment where the
/// service takes one, or as their own message after every attachment was accepted; a changed connection stopping the
/// set before the next attachment goes; and an uncertain send never sent again. No window types, so the harness runs it.
/// </summary>
public sealed class AttachmentSend(IAttachmentBackend backend, IAccessTokenStore tokens, Outbox outbox, IMessageSender textSender, Action<string> log)
{
    /// <summary>The send of these staged attachments and words, not yet started: take its Accepted, then RunAsync.</summary>
    public AttachmentSending Prepare(string target, IReadOnlyList<StagedAttachment> batch, string text, IAttachmentSendView view) =>
        new(accepted => RunAsync(target, batch, text, view, accepted));

    private Task<string?> ProfileAsync() => NotificationIdentity.ProfileAsync(tokens);

    // One attachment's single submission, built from its own values only. The outbox keeps it for Retry while its row is refused,
    // and a lambda over RunAsync's locals would keep every file of the set, and their bytes, alive with it.
    private static Func<CancellationToken, Task<SendReceipt>> SendOne(IAttachmentBackend backend, string chatId, AttachmentFile file, string? caption) =>
        ct => backend.SendAsync(chatId, file, ct, caption);

    // textLeaving takes the text out of the composer in the turn its message is drawn — the caption's photo, or the
    // separate text's own bubble — so the composer, the photo strip and the new row change in one layout pass instead
    // of the caption lingering in the box through the upload. textReturned puts it back if nothing was submitted; a caption
    // whose photo was submitted stays with it, on a refused photo's row (sent again by its Retry) or gone with an uncertain one.
    private async Task<bool> RunAsync(string target, IReadOnlyList<StagedAttachment> batch, string text, IAttachmentSendView view, TaskCompletionSource<bool> uploadAccepted)
    {
        var textHandled = false;
        // Words sent as their own message after the photos (no caption here): out of the box as the first photo is drawn
        // and drawn under the photos, then submitted once they are accepted. Left in the box through the upload, they were
        // typed onto, and a box that no longer matched kept a second copy of words already sent (2026-10-03).
        var separate = false; var separateTaken = false; var separateSent = false; TaskCompletionSource<bool>? separateReady = null; string? separateId = null;
        // allAccepted is set only where the send reached its end without a failure.
        var allAccepted = false; Task<bool>? separateAccepted = null;
        try
        {
            var profile = await ProfileAsync();
            if (batch.Any(photo => photo.Profile != profile)) { view.Notice("Connection changed. Remove these attachments and choose them again."); return false; }
            var files = batch.Select(photo => photo.SendFile).ToArray();
            foreach (var file in files)
            {
                var permission = await backend.GetFilePermissionAsync(target, file);
                if (!permission.Allowed) { view.Notice(permission.Reason); return false; }
            }
            // The composer sends no reply with attachments. A question the service can't answer here fails the send (the catch below).
            // An album changes nothing of where the words go, so words that can't go are refused before the service is asked for one:
            // asked first, an album question that failed hid the reason to edit them.
            var caption = SendPlan.AsksCaption(files.Length, text, false) ? await backend.GetCaptionSupportAsync(target, files[0]) : null;
            var plan = SendPlan.Make(files, text, replies: false, caption, album: false);
            separate = plan.WordsApart;
            if (plan.CaptionTooLong)
            { view.Notice($"This caption is longer than {ServiceScopes.Name(target) ?? "this conversation"} allows. Shorten the text before sending."); return false; }
            if (plan.WordsApart)
            {
                var textPermission = await textSender.GetSendPermissionAsync(target);
                if (!textPermission.Allowed || !textPermission.TextFits(text))
                { view.Notice("This network cannot send this text with the photo or as a separate message. Edit the text before sending."); return false; }
            }
            view.Advise(plan.WordsApart ? $"Sending {files.Length} attachment{(files.Length == 1 ? "" : "s")}, then your text..." : $"Sending {files.Length} attachment{(files.Length == 1 ? "" : "s")}...");
            var batchBackend = backend as IAttachmentBatchBackend;
            if (SendPlan.AsksAlbum(files.Length) && batchBackend is not null && await batchBackend.CanSendBatchAsync(target, files))
                plan = SendPlan.Make(files, text, replies: false, caption, album: true);
            if (plan.Pieces is [SendPiece.Album, ..] && batchBackend is not null)
            {
                if (profile != await ProfileAsync())
                { view.Notice("Connection changed. Unsent attachments were kept in this conversation."); return false; }
                view.Drawn(Ids(batch));
                var sendingBatch = outbox.SendOperationAsync(target, $"{files.Length} Photos", ct => batchBackend.SendBatchAsync(target, files, ct),
                    waitForConfirmation: false, attachments: batch.Select(photo => photo.PendingPicture()).ToArray());
                DrawSeparateText();
                var result = await sendingBatch;
                view.Submitted(Ids(batch));
                if (result is { Explanation: { } problem } && AttachmentBatchRules.NoticeAfter(result.State)) view.Notice(problem);
                if (result is not null && !AttachmentBatchRules.ContinueBatch(result.State)) return false;
            }
            else if (files.Length > 1 && batchBackend?.DrawsPhotosAtOnce(target, files) == true)
            {
                // The same one-photo sends as below, in the same order, but every photo is drawn when Send is pressed: the
                // strip empties once and the photos appear together, each confirmed in place, with the words under them,
                // instead of each photo leaving the strip and arriving on its own as the one before it finished (2026-10-01).
                if (profile != await ProfileAsync())
                { view.Notice("Connection changed. Unsent attachments were kept in this conversation."); return false; }
                var began = System.Diagnostics.Stopwatch.GetTimestamp();
                view.Drawn(Ids(batch));
                var sending = outbox.SendEachAsync(target, "Photo", batch.Select(photo => photo.PendingPicture()).ToArray(),
                    async (index, ct) =>
                    {
                        // As before each photo below: a changed connection stops the set before the next one goes.
                        if (index > 0 && profile != await ProfileAsync()) return null;
                        return await backend.SendAsync(target, files[index], ct);
                    }, index => SendOne(backend, target, files[index], null));
                // The words are drawn under the photos now and sent once every photo has been accepted, so the other
                // person still gets them last. Sending them first would put them first: each is its own message there.
                // Held in the same separate-words state as the other paths, so the finally gives them back on any way out
                // that didn't let them go, a throw included: a failed account read after the photos once left them gated
                // forever, neither sent nor in the box (2026-11-29).
                if (!sending.IsFaulted)
                {
                    DrawSeparateText();
                    // Refused when a hundred sends are pending: back in the box now rather than after the photos.
                    if (separateTaken && separateReady is null) { separateTaken = false; view.TextReturned(); NoteCaption("separate", "unsubmitted"); }
                }
                var outcome = await sending;
                if (outcome.Handled > 0) view.Submitted(Ids(batch.Take(outcome.Handled)));
                var allSent = outcome.Handled == files.Length && outcome.Failed is null;
                log($"photo set sent path=each count={files.Length} handled={outcome.Handled} " +
                    $"failed={outcome.Failed?.ToString().ToLowerInvariant() ?? "none"} text={(separateReady is null ? "none" : "after")} " +
                    $"ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds}");
                if (outcome.Failed is { } failed) { if (outcome.Explanation is { } problem && AttachmentBatchRules.NoticeAfter(failed)) view.Notice(problem); }
                else if (!allSent) view.Notice("Connection changed. Unsent attachments were kept in this conversation.");
                if (separateReady is not null)
                {
                    // Not let go (a photo not sent, a changed connection): the finally withholds them and puts them back in
                    // the composer, beside any photos that are back there too.
                    if (!allSent) return false;
                    if (profile != await ProfileAsync())
                    { view.Notice("The connection changed after the photos went, so the text wasn't sent. It's still in the message box."); return false; }
                    if (!WordsHeld()) return false;
                    separateSent = true; separateReady.TrySetResult(true);
                    NoteCaption("separate", "submitted");
                    allAccepted = true;
                    view.Advise("Photos and text submitted. Check their delivery states in the conversation.");
                    return true;
                }
                if (!allSent) return false;
                // Words the outbox refused to hold went back to the box: not accepted, so nothing queued behind this upload goes ahead of them.
                allAccepted = !separate;
                view.Advise("Photos submitted. Check their delivery status in the conversation.");
                return false;
            }
            else
            {
                foreach (var piece in plan.Pieces.OfType<SendPiece.One>())
                {
                    if (profile != await ProfileAsync())
                    { view.Notice("Connection changed. Unsent attachments were kept in this conversation."); return false; }
                    var index = piece.Item; var photo = batch[index]; var file = files[index];
                    var useCaption = piece.Captioned;
                    if (useCaption) view.TextLeaving();
                    TakeSeparateText();
                    view.Drawn([photo.Id]);
                    var sendingPhoto = outbox.SendOperationAsync(target, (photo.Seconds is not null ? "Voice message" : photo.File is not null ? (photo.File.MimeType.StartsWith("video/") ? "Video" : "Attachment") : photo.IsGif ? "GIF" : "Photo") + (useCaption ? "\n" + System.Net.WebUtility.HtmlEncode(text) : ""),
                        SendOne(backend, target, file, useCaption ? text : null), waitForConfirmation: false,
                        attachments: photo.IsImage ? new[] { photo.PendingPicture(useCaption ? text : null) }
                            // A file or video keeps its confirmed shape too (AttachmentBatchRules.PendingFile). A
                            // recording keeps its text row: its player has no pending state to draw yet.
                            : photo.Seconds is null ? new[] { photo.PendingFile(useCaption ? text : null) } : []);
                    // Under the last photo, so it shows where the other person will get it.
                    if (index == files.Length - 1) DrawSeparateText();
                    OutgoingMessage? result;
                    // The outbox refused to hold the photo at all (a hundred sends already pending): nothing left, so the
                    // caption goes back with the photo the catch below keeps. Any other throw may come after the photo went.
                    try { result = await sendingPhoto; }
                    catch (OutboxRefusedException) when (useCaption) { view.TextReturned(); NoteCaption("caption", "unsubmitted"); throw; }
                    view.Submitted([photo.Id]);
                    if (result is { Explanation: { } problem } && AttachmentBatchRules.NoticeAfter(result.State)) view.Notice(problem);
                    if (result is not null && !AttachmentBatchRules.ContinueBatch(result.State))
                    {
                        // The caption was part of the same mutation as its photo and follows it: on the refused photo's row,
                        // which Retry sends again with it, or gone with it after an uncertain send (AttachmentBatchRules).
                        if (useCaption) NoteCaption("caption", result.State == OutgoingState.Rejected ? "rejected" : "uncertain");
                        // A refused photo's caption left the box when it was drawn; true would clear the box again by prefix and
                        // could take words typed since that begin the same way.
                        return useCaption && result.State == OutgoingState.Unknown;
                    }
                    if (useCaption) NoteCaption("caption", "submitted");
                }
            }
            textHandled = plan.Captioned;
            if (plan.WordsApart)
            {
                // Multiple photo sends stay caption-free so provider/conversation grouping can keep the set together.
                // Text is submitted once, after every attachment has an accepted receipt.
                // Its bubble was drawn with the photos (DrawSeparateText); this lets it go. The finally gives back words that
                // are not let go. A rejected text is then restorable from the outbox like any other.
                if (separateReady is null)
                { view.Notice("The send didn't finish. Check the conversation: anything that wasn't sent is still in the message box."); return false; }
                if (profile != await ProfileAsync())
                { view.Notice("The connection changed after the photos went, so the text wasn't sent. It's still in the message box."); return false; }
                if (!WordsHeld()) return false;
                separateSent = true; separateReady.TrySetResult(true);
                NoteCaption("separate", "submitted");
                textHandled = true;
                view.Advise(files.Length > 1 ? "Photos and text are on their way. The conversation shows when they're delivered." : "Photo and text are on their way, separately. The conversation shows when they're delivered.");
            }
            else view.Advise(files.Length > 1 ? "Photos are on their way. The conversation shows when they're delivered." : "Attachment is on its way. The conversation shows when it's delivered.");
            allAccepted = true;
        }
        catch (Exception) { view.Notice("The send didn't finish. Check the conversation: anything that wasn't sent is still in the message box."); }
        finally
        {
            // Queued words go only behind a whole upload that was accepted, and behind its separate words too (which an
            // accepted upload has always let go, on every path) once those have their own receipt. Anything less and they
            // are withheld and given back (ConversationView.QueueAfterUploadAsync).
            _ = SettleUploadAsync(uploadAccepted, allAccepted, separateAccepted);
            // Separate words taken out and not let go (a photo not sent, a changed connection, an exception): withdrawn
            // from the conversation and back in the box, after anything typed meanwhile.
            if (separateTaken && !separateSent)
            {
                var held = WordsHeld();
                separateReady?.TrySetResult(false);
                if (held) { view.TextReturned(); NoteCaption("separate", separateReady is null ? "unsubmitted" : "withheld"); }
                else NoteCaption("separate", "taken");
            }
        }
        return textHandled;

        // Words the outbox no longer holds were dealt with elsewhere: taken back to their draft for quitting (HeldSends), or removed
        // from the conversation. Given back again they were in the draft twice, and counted as sent the view cleared them from it.
        bool WordsHeld() => separateId is null || outbox.Find(separateId) is not null;
        void TakeSeparateText()
        {
            if (!separate || separateTaken) return;
            separateTaken = true; view.TextLeaving();
        }
        void DrawSeparateText()
        {
            TakeSeparateText();
            if (!separate || separateReady is not null) return;
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Refused when a hundred sends are pending: still out of the box, so the finally gives it back.
            try { (separateId, separateAccepted) = outbox.SendAfter(target, text, ready.Task); separateReady = ready; }
            catch (InvalidOperationException) { }
        }
    }

    private static string[] Ids(IEnumerable<StagedAttachment> attachments) => attachments.Select(attachment => attachment.Id).ToArray();

    private static async Task SettleUploadAsync(TaskCompletionSource<bool> gate, bool attachments, Task<bool>? words)
    {
        try { gate.TrySetResult(attachments && (words is null || await words)); }
        catch (Exception) { gate.TrySetResult(false); }
    }

    // Where the text sent with a photo went, for the log: with it as its caption or after it as its own message, and what
    // became of it. States only.
    private void NoteCaption(string path, string outcome) => log($"photo text path={path} outcome={outcome}");
}
