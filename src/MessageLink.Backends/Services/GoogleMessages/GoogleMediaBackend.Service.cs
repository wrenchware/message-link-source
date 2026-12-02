using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Google Messages' media for MediaRouter (IMediaService). Google's media keeps its own cache rather than the router's.
internal sealed partial class GoogleMediaBackend : IMediaService
{
    // Not asked by the lookup, which gives Google every attachment nothing else claims (ConversationOwners.OfMedia).
    internal static bool OwnsMedia(MessageAttachment attachment) => Named(attachment.Id) || Named(attachment.SourceUrl);
    private static bool Named(string? value) => value is not null && (value.StartsWith("google-media:", StringComparison.Ordinal) || value.StartsWith("google-preview:", StringComparison.Ordinal));

    // Google Messages sends each photo as its own message, and each copy carries its receipt's transaction id, so all
    // of them can be drawn when Send is pressed. Still photos only, as chosen together in the composer.
    bool IMediaService.DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files)
        => files.Count is >= 2 and <= AttachmentBatchRules.ItemLimit &&
            files.All(file => file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !file.MimeType.Equals("image/gif", StringComparison.OrdinalIgnoreCase));

    // A drawn video still that Google sent itself is noted, so the log says how often it sends none.
    async Task<byte[]> IMediaService.ReadImageAsync(MessageAttachment attachment, bool inline, IMediaShelf shelf, CancellationToken cancellationToken)
    {
        var bytes = await ReadImageAsync(attachment, cancellationToken, inline);
        if (inline && attachment.Type == "video" && !attachment.IsGif && ProviderMedia.IsVideoStill(attachment.SourceUrl)) shelf.NoteProviderStill(attachment);
        return bytes;
    }

    // By its id, a video's still under ":thumbnail", as this backend keeps them; only a picture it can save (CanSave)
    // is warmed.
    internal static string? WarmKey(MessageAttachment picture) =>
        picture.Id?.StartsWith("google-media:", StringComparison.Ordinal) == true ? picture.Id + (picture.Type == "video" ? ":thumbnail" : "") : null;
}
