namespace MessageLink.Presentation.Services;

/// <summary>
/// One table of the kinds of file people send, read both ways (#288): the type a picked file is sent as, by its name's ending, and the ending a received file
/// with no ending of its own is saved with, by its type. Two tables drifted: a picked .flac went as audio/flac while a received audio/flac saved with no
/// ending. The phone's ReceivedNames holds the same rows (Fixtures/file-types.json, which FileTypeChecks writes and the phone's ReceivedNamesTest reads).
/// </summary>
public static class FileTypes
{
    /// <summary>
    /// The rows. Endings: lower case, no dot; the first is the one a save adds. Sent: the standard type, libgm's where its format list has one
    /// (text/vcard, not Android's text/x-vcard). Saved: every type a received file is saved with the first ending for; the first is what the phone opens
    /// a file with one of these endings as. Saved is empty for a kind Windows runs: a declared type never makes a file a program.
    /// </summary>
    public static IReadOnlyList<FileTypeRow> Rows { get; } =
    [
        new(["jpg", "jpeg", "jpe", "jfif"], "image/jpeg"), new(["png"], "image/png"), new(["webp"], "image/webp"), new(["gif"], "image/gif"),
        new(["heic"], "image/heic"), new(["heif"], "image/heif"), new(["avif"], "image/avif"), new(["bmp"], "image/bmp"), new(["tif", "tiff"], "image/tiff"),
        new(["mp4", "m4v"], "video/mp4"), new(["mov"], "video/quicktime"), new(["webm"], "video/webm"), new(["avi"], "video/x-msvideo"),
        new(["mkv"], "video/x-matroska"), new(["3gp"], "video/3gpp"), new(["3g2"], "video/3gpp2"), new(["mpg", "mpeg"], "video/mpeg"),
        new(["wmv"], "video/x-ms-wmv"),
        new(["mp3"], "audio/mpeg"), new(["m4a"], "audio/mp4"), new(["ogg", "opus"], "audio/ogg"), new(["wav"], "audio/wav"), new(["amr"], "audio/amr"),
        new(["aac"], "audio/aac"), new(["flac"], "audio/flac"), new(["wma"], "audio/x-ms-wma"), new(["mid", "midi"], "audio/midi"),
        new(["zip"], "application/zip", ["application/zip", "application/x-zip-compressed"]), new(["7z"], "application/x-7z-compressed"),
        new(["rar"], "application/vnd.rar", ["application/vnd.rar", "application/x-rar-compressed"]),
        new(["gz"], "application/gzip", ["application/gzip", "application/x-gzip"]), new(["tar"], "application/x-tar"), new(["bz2"], "application/x-bzip2"),
        new(["xz"], "application/x-xz"),
        new(["pdf"], "application/pdf"), new(["rtf"], "application/rtf", ["application/rtf", "text/rtf"]),
        new(["doc"], "application/msword"), new(["docx"], "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        new(["xls"], "application/vnd.ms-excel"), new(["xlsx"], "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        new(["ppt"], "application/vnd.ms-powerpoint"), new(["pptx"], "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        new(["odt"], "application/vnd.oasis.opendocument.text"), new(["ods"], "application/vnd.oasis.opendocument.spreadsheet"),
        new(["odp"], "application/vnd.oasis.opendocument.presentation"), new(["epub"], "application/epub+zip"),
        new(["txt", "log"], "text/plain"), new(["csv"], "text/csv"), new(["tsv"], "text/tab-separated-values"), new(["md"], "text/markdown"),
        new(["html", "htm"], "text/html"), new(["ics"], "text/calendar"),
        // The phone opens a .vcf as text/x-vcard, the type Android's contacts app takes.
        new(["vcf"], "text/vcard", ["text/x-vcard", "text/vcard", "text/directory"]),
        new(["json"], "application/json"), new(["xml"], "text/xml", ["application/xml", "text/xml"]),
        new(["apk"], "application/vnd.android.package-archive"),
        // Windows runs a .jar where Java is installed.
        new(["jar"], "application/java-archive", []),
    ];

    private static readonly Dictionary<string, string> SentByEnding = Rows.SelectMany(row => row.Endings.Select(ending => (ending, row.Sent)))
        .ToDictionary(pair => "." + pair.ending, pair => pair.Sent, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> EndingBySaved = Rows.SelectMany(row => row.Saved.Select(type => (type, row.Endings[0])))
        .ToDictionary(pair => pair.type, pair => "." + pair.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The type a picked or dropped file is staged and sent as: its ending's, from the table. Windows' own, from the registry's Content Type, is used only
    /// for an ending the table doesn't hold. That registry is wrong for files people send (owner's PC, 2026-12-01): .zip is x-zip-compressed, which
    /// Google's format list lacks, so the phone saved the file with no extension; .csv is Excel's type and .rtf Word's, so they would be sent as .xls and
    /// .doc; .vcf is text/x-vcard, which Google takes for plain text. A PC whose .heic/.heif carry only PerceivedType=image (2026-11-10) gave iPhone
    /// photos no type at all. The recipient's phone names a Google Messages file by date and type alone, so this type is all that decides its extension
    /// there. SVG and ICO stay out: an image/ type would let them into a photo set, and no service sends either as a photo.
    /// </summary>
    public static string Sent(string name, string? reported) =>
        SentByEnding.TryGetValue(Path.GetExtension(name), out var type) ? type : !string.IsNullOrWhiteSpace(reported) ? reported : "application/octet-stream";

    /// <summary>The ending, with its dot, a received file of this type is saved with when its name has none. Null for a type the table doesn't hold
    /// (application/octet-stream above all), and for a kind Windows runs: the name is then saved as it came.</summary>
    public static string? SavedEnding(string? mime) =>
        mime?.Split(';')[0].Trim() is { Length: > 0 } type && EndingBySaved.TryGetValue(type, out var ending) ? ending : null;
}

/// <summary>A kind of file: its endings (the first is what a save adds), the type it is sent as, and the types a received file is saved with its first
/// ending for (by default the type it is sent as).</summary>
public sealed record FileTypeRow(string[] Endings, string Sent, string[]? Saved = null)
{
    public string[] Saved { get; } = Saved ?? [Sent];
}
