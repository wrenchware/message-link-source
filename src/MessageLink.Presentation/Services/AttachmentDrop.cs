namespace MessageLink.Presentation.Services;

/// <summary>
/// Files dropped on a composer, from the drop until they are staged, refused or lost (#286). The whole drop is one attachment operation: the composer is
/// busy from the moment the drop is taken, through reading what was dropped, until staging ends. A conversation window refuses to close while its composer
/// is busy, so it can no longer close during the read, hand its draft to the main window, and then take the files into a composer no window shows.
/// </summary>
public static class AttachmentDrop
{
    public const string Unreadable = "Could not read what was dropped. Try dragging it again.";
    public const string NotFiles = "Drop files rather than folders.";
    public const string Unprepared = "Could not prepare the dropped file. Check the file and connection, then try again.";

    /// <summary>
    /// One drop, held by <paramref name="hold"/> from before <paramref name="read"/> starts until <paramref name="stage"/> ends, however it ends.
    /// <paramref name="read"/> gives what was dropped, null for an item that is not a file (a folder); <paramref name="stillShown"/> says whether the
    /// composer still shows the conversation once the read is done. Returns what to tell the person, or null when there is nothing to say (staged, the
    /// conversation left meanwhile, or <paramref name="stage"/> said its own refusal).
    /// </summary>
    public static async Task<string?> StageAsync<TFile>(Func<IDisposable> hold, Func<Task<IReadOnlyList<TFile?>>> read, Func<bool> stillShown,
        Func<IReadOnlyList<TFile>, Task> stage) where TFile : class
    {
        using var held = hold();
        IReadOnlyList<TFile?> items;
        try { items = await read(); }
        catch (Exception) { return Unreadable; }
        if (!stillShown()) return null;
        if (items.Count == 0 || items.Any(item => item is null)) return NotFiles;
        try { await stage(items.Select(item => item!).ToArray()); return null; }
        catch (Exception) { return Unprepared; }
    }
}
