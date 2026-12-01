using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

public sealed record AttachmentBatchItem(string MimeType, long Length);

public static class AttachmentBatchRules
{
    public const int ItemLimit = 10;
    public const long BatchBytesLimit = 100L * 1024 * 1024;
    public const long AllDraftBytesLimit = 200L * 1024 * 1024;

    // One file's most, by its conversation. Hermes takes a file of up to 100 MB (AgentReportRules.MaxFileBytes; owner, 2026-11-30, #240). Every
    // other service is held to 50 MB, the most Google Messages and Google Voice take; each service's own check may say less.
    public const long ServiceFileBytes = 50L * 1024 * 1024;
    public static long FileBytesLimit(string chatId) => HermesIds.Owns(chatId) ? AgentReportRules.MaxFileBytes : ServiceFileBytes;

    public static string Megabytes(long bytes) => $"{bytes / (1024 * 1024)} MB";
    public static string FileTooLarge(string chatId) => $"Choose files under {Megabytes(FileBytesLimit(chatId))} each.";

    public static string? Validate(string chatId, int existingCount, long existingBytes, long allDraftBytes, IReadOnlyList<AttachmentBatchItem> additions)
    {
        if (additions.Count == 0) return "Choose at least one file.";
        if (existingCount + additions.Count > ItemLimit) return $"Attach up to {ItemLimit} photos at a time.";
        if (additions.Any(item => item.Length < 0 || item.Length > FileBytesLimit(chatId))) return FileTooLarge(chatId);
        if (existingBytes + additions.Sum(item => item.Length) > BatchBytesLimit) return "Keep the photo set under 100 MB.";
        if (allDraftBytes + additions.Sum(item => item.Length) > AllDraftBytesLimit) return "Send or remove another attachment draft before adding these photos.";
        if (existingCount + additions.Count > 1 && additions.Any(item => !item.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            return "Choose photos for multiple selection. Other files can be sent one at a time.";
        return null;
    }

    // The type a picked or dropped file is staged and sent as: the standard type of its extension, libgm's where its
    // format list has one (text/vcard, not Android's text/x-vcard). Windows' own, from the registry's Content Type, is used
    // only for an extension this table doesn't hold. SVG and ICO stay out: an image/ type would let them into a photo set,
    // and no service sends either as a photo.
    // That registry is wrong for files people send (owner's PC, 2026-12-01): .zip is x-zip-compressed, which Google's
    // format list lacks, so the phone saved the file with no extension; .csv is Excel's type and .rtf Word's, so they would
    // be sent as .xls and .doc; .vcf is text/x-vcard, which Google takes for plain text. A PC whose .heic/.heif carry
    // only PerceivedType=image (2026-11-10) gave iPhone photos no type at all. The recipient's phone names a Google
    // Messages file by date and type alone, so this type is all that decides its extension there.
    public static string FileType(string name, string? reported) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "image/jpeg",
        ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp",
        ".heic" => "image/heic", ".heif" => "image/heif", ".avif" => "image/avif", ".tif" or ".tiff" => "image/tiff",
        ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".3gp" => "video/3gpp", ".3g2" => "video/3gpp2",
        ".webm" => "video/webm", ".mkv" => "video/x-matroska", ".avi" => "video/x-msvideo", ".wmv" => "video/x-ms-wmv",
        ".mpg" or ".mpeg" => "video/mpeg",
        ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".aac" => "audio/aac", ".wav" => "audio/wav", ".ogg" or ".opus" => "audio/ogg",
        ".amr" => "audio/amr", ".flac" => "audio/flac", ".wma" => "audio/x-ms-wma", ".mid" or ".midi" => "audio/midi",
        ".pdf" => "application/pdf", ".rtf" => "application/rtf",
        ".doc" => "application/msword", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel", ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".ppt" => "application/vnd.ms-powerpoint", ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".odt" => "application/vnd.oasis.opendocument.text", ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
        ".odp" => "application/vnd.oasis.opendocument.presentation", ".epub" => "application/epub+zip",
        ".txt" or ".log" => "text/plain", ".csv" => "text/csv", ".tsv" => "text/tab-separated-values", ".md" => "text/markdown",
        ".html" or ".htm" => "text/html", ".xml" => "text/xml", ".json" => "application/json",
        ".vcf" => "text/vcard", ".ics" => "text/calendar",
        ".zip" => "application/zip", ".7z" => "application/x-7z-compressed", ".rar" => "application/vnd.rar",
        ".gz" => "application/gzip", ".tar" => "application/x-tar", ".bz2" => "application/x-bzip2", ".xz" => "application/x-xz",
        ".apk" => "application/vnd.android.package-archive", ".jar" => "application/java-archive",
        _ when !string.IsNullOrWhiteSpace(reported) => reported,
        _ => "application/octet-stream",
    };

    // Staged as a JPEG instead. Google Messages for Web sent a HEIC as an unreadable .bin (owner, 2026-11-10), and a JPEG
    // is the one photo format every service and phone takes.
    public static bool ConvertsToJpeg(string mimeType) =>
        mimeType.Equals("image/heic", StringComparison.OrdinalIgnoreCase) || mimeType.Equals("image/heif", StringComparison.OrdinalIgnoreCase);

    // Every submitted attachment leaves the draft: an unknown result may already be visible to the other person and must never remain
    // in the draft to be sent again, and a refused one stays on its own row with Retry (owner, 2026-11-19; it used to go back to the
    // draft, and the row said to choose it again). That row is where a refusal is reported, so only an uncertain result also gets a notice.
    public static bool NoticeAfter(OutgoingState state) => state != OutgoingState.Rejected;
    public static bool ContinueBatch(OutgoingState state) => state is not (OutgoingState.Rejected or OutgoingState.Unknown);

    // A file or video on its way, drawn as its confirmed copy will be (2026-10-04): its card or play button, with any
    // caption as the message's words above it, the way a captioned photo has been drawn since 2026-09-24. It was a text
    // bubble ("Video", "Attachment" and the caption) that became a card when the send was confirmed, and the row changed
    // shape. The kind follows the providers' own mapping (video/, audio/, anything else a file), so the confirmed row
    // draws the same control; sourceUrl is the local copy, so its card can be saved while it is still sending.
    public static MessageAttachment PendingFile(string id, string? name, string mimeType, long size, string? sourceUrl, string? caption = null) =>
        new(string.IsNullOrWhiteSpace(name) ? "Attachment" : name, PendingKind(mimeType), mimeType, size, false, false, false, id, sourceUrl,
            Caption: string.IsNullOrEmpty(caption) ? null : caption);
    public static string PendingKind(string mimeType) =>
        mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video"
        : mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? "audio" : "file";

    // Enter while an attachment uploads in this conversation (2026-10-04). It used to do nothing until every photo was
    // accepted. Now plain words are queued behind the upload (Outbox.SendAfter): out of the box at once, sent after the
    // attachments and anything already queued, and never before them, and given back unsent if one of them is not
    // accepted. A reply is not queued (a queued send carries none) and is said instead; an edit is saved as before; and
    // another conversation's upload leaves Enter as it was. Staged photos here mean Send is for them, as before.
    public enum UploadEnter { NotUploading, Queue, ReplyWaits, Ignore }
    public static UploadEnter WhileUploading(bool uploadingHere, bool busy, bool hasStagedPhoto, bool editing, bool hasReply, string text) =>
        !busy ? UploadEnter.NotUploading
        : !uploadingHere || hasStagedPhoto || editing || string.IsNullOrWhiteSpace(text) ? UploadEnter.Ignore
        : hasReply ? UploadEnter.ReplyWaits : UploadEnter.Queue;
    public const string ReplyWaitsForUpload = "Wait for the attachment to finish sending before sending a reply.";
    public const string QueuedTextKept = "An attachment didn't send, so the words written after it were kept here and not sent.";
}
