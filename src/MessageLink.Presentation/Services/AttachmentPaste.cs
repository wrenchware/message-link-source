namespace MessageLink.Presentation.Services;

/// <summary>
/// A paste of copied files or a copied picture, from the paste until it is staged, refused or lost (#294). The whole paste is one attachment operation,
/// as a drop is (AttachmentDrop): the composer is busy from the paste, through reading the copied files, until staging ends. A conversation window
/// refuses to close while its composer is busy, so it can no longer close mid-read and leave the paste to stage into a composer no window shows, and a
/// drop can no longer start alongside it.
/// </summary>
public static class AttachmentPaste
{
    public const string NotFiles = "Paste photos rather than folders.";
    public const string PhotosUnprepared = "Could not prepare these photos. Copy them again and retry.";
    public const string GifUnprepared = "Could not prepare this GIF. Copy it again and retry.";
    public const string PictureUnprepared = "Could not prepare this clipboard photo. Copy the image again and retry.";

    /// <summary>
    /// One paste, held by <paramref name="hold"/> from before <paramref name="readFiles"/> starts until staging ends, however it ends.
    /// <paramref name="readFiles"/> gives the copied files, null for an item that is not a file (a folder); it is null itself when nothing was copied as
    /// files, and a read that fails falls back to the picture, as a copy can carry both. Several files, or one GIF (kept as it is so it stays animated:
    /// re-encoding sends a still PNG), go to <paramref name="stageFiles"/>; anything else is the copied picture (<paramref name="stagePicture"/>).
    /// Returns what to tell the person, or null when there is nothing to say (staged, or staging said its own refusal).
    /// </summary>
    public static async Task<string?> StageAsync<TFile>(Func<IDisposable> hold, Func<Task<IReadOnlyList<TFile?>>>? readFiles, Func<TFile, bool> isGif,
        Func<IReadOnlyList<TFile>, Task> stageFiles, Func<Task> stagePicture) where TFile : class
    {
        using var held = hold();
        if (readFiles is not null)
        {
            IReadOnlyList<TFile?>? items = null;
            try { items = await readFiles(); }
            catch (Exception) { }
            if (items is { Count: > 1 } && items.Any(item => item is null)) return NotFiles;
            var files = items?.OfType<TFile>().ToArray() ?? [];
            if (files.Length > 1 || files is [var one] && isGif(one))
            {
                try { await stageFiles(files); return null; }
                catch (Exception) { return files.Length > 1 ? PhotosUnprepared : GifUnprepared; }
            }
        }
        try { await stagePicture(); return null; }
        catch (Exception) { return PictureUnprepared; }
    }
}
