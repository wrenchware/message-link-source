using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>One piece of a send of files and words, in the order the pieces go: several files as one album, one file (carrying
/// the words as its caption or not), or the words as their own message. Files are indexes into the list the plan was made from.</summary>
public abstract record SendPiece
{
    private SendPiece() { }

    public sealed record Album(IReadOnlyList<int> Items) : SendPiece;
    public sealed record One(int Item, bool Captioned) : SendPiece;
    public sealed record Words : SendPiece;

    /// <summary>The files this piece sends.</summary>
    public IReadOnlyList<int> Files => this switch { Album album => album.Items, One one => [one.Item], _ => [] };
    /// <summary>Whether the words go with this piece, as a caption or as the piece itself.</summary>
    public bool CarriesWords => this is Words or One { Captioned: true };
}

/// <summary>
/// How a set of files and words goes out, for the composer's Send and for a scheduled message the server sends: one file carries
/// the words as its caption where the service takes a caption that long, the file is not a recording and the message replies to
/// nothing; several files go as one album where the service makes one, else one by one; words no file carried follow as their
/// own message. A pure function of the service's answers, which each caller asks its own way (the composer shows a failure, the
/// scheduled outlet falls back) and only when <see cref="AsksCaption"/> or <see cref="AsksAlbum"/> says the answer is used.
/// CaptionTooLong is each caller's to answer: the composer refuses the send, the outlet, with nobody to ask, sends the words apart.
/// </summary>
public sealed record SendPlan(IReadOnlyList<SendPiece> Pieces, bool CaptionTooLong)
{
    public bool Captioned => Pieces.Any(piece => piece is SendPiece.One { Captioned: true });
    public bool WordsApart => Pieces.Any(piece => piece is SendPiece.Words);

    public static bool AsksCaption(int files, string words, bool replies) => files == 1 && !string.IsNullOrWhiteSpace(words) && !replies;
    public static bool AsksAlbum(int files) => files > 1;

    /// <param name="caption">The service's caption answer for the one file, or null where it was not asked or not answered.</param>
    /// <param name="album">Whether the service sends these files as one album; false where it was not asked or not answered.</param>
    public static SendPlan Make(IReadOnlyList<AttachmentFile> files, string words, bool replies, AttachmentCaptionSupport? caption, bool album)
    {
        // A recording takes no caption: Messenger would carry it as the recording's caption, which an encrypted Messenger audio
        // message has nowhere to put. A caption is measured in UTF-8 bytes, held to the default limit at most.
        var offered = AsksCaption(files.Count, words, replies) && caption is { Supported: true } && !files[0].IsVoiceNote;
        var fits = offered && TextLimit.Fits(words, Math.Min(caption!.MaxLength ?? TextLimit.Default, TextLimit.Default));
        var pieces = new List<SendPiece>();
        if (AsksAlbum(files.Count) && album) pieces.Add(new SendPiece.Album([.. Enumerable.Range(0, files.Count)]));
        else for (var index = 0; index < files.Count; index++) pieces.Add(new SendPiece.One(index, fits));
        if (!string.IsNullOrWhiteSpace(words) && !fits) pieces.Add(new SendPiece.Words());
        return new(pieces, offered && !fits);
    }
}
