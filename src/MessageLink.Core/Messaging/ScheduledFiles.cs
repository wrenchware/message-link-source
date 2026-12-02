using System.Globalization;

namespace MessageLink.Core.Messaging;

/// <summary>
/// One photo or file a scheduled message carries (protocol 37): what describes it, never its bytes, which its server
/// keeps sealed until the message leaves the schedule. Width and height are the sender's, so a photo's tile has its
/// shape before it is read.
/// </summary>
public sealed record ScheduledFile(string Name, string MimeType, long Length, bool IsVoiceNote = false, double? DurationSeconds = null, int? Width = null, int? Height = null);

/// <summary>How a scheduled message's file is named to <c>media.read</c>: by the message's id and the file's place in
/// it, so every client draws and reads it as any attachment.</summary>
public static class ScheduledFiles
{
    /// <summary>The most files one scheduled message carries: what one send takes
    /// (AttachmentBatchRules.ItemLimit).</summary>
    public const int MaxPerMessage = 10;

    public const string IdPrefix = "scheduled-file:";

    public static string IdOf(string messageId, int index) => IdPrefix + index.ToString(CultureInfo.InvariantCulture) + ":" + messageId;

    /// <summary>The message and the place a file id names; false for any other attachment id.</summary>
    public static bool TryParse(string? id, out string messageId, out int index)
    {
        messageId = ""; index = -1;
        if (id is null || !id.StartsWith(IdPrefix, StringComparison.Ordinal)) return false;
        var rest = id.AsSpan(IdPrefix.Length);
        var colon = rest.IndexOf(':');
        if (colon <= 0 || !int.TryParse(rest[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out index) || index >= MaxPerMessage) return false;
        messageId = rest[(colon + 1)..].ToString();
        return messageId.Length > 0;
    }

    /// <summary>The file as a conversation draws it: a photo tile, a clip, a recording or a file's card, read from the
    /// server by its id.</summary>
    public static MessageAttachment Attachment(string messageId, int index, ScheduledFile file) =>
        new(file.Name, KindOf(file), file.MimeType, file.Length, file.IsVoiceNote, file.MimeType.Equals("image/gif", StringComparison.OrdinalIgnoreCase), false,
            IdOf(messageId, index), Width: file.Width, Height: file.Height, DurationSeconds: file.DurationSeconds);

    // The providers' own mapping (AttachmentBatchRules.PendingKind), with photos their own kind.
    private static string KindOf(ScheduledFile file) =>
        file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image"
        : file.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video"
        : file.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? "audio" : "file";
}
