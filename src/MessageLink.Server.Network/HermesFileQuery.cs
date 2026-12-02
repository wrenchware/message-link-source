using MessageLink.Core.Services;

namespace MessageLink.Server.Network;

/// <summary>What kind of file a Hermes file is, from its stored type, as the Files page's chips sort them.</summary>
internal enum HermesFileKind { Picture, Document, Audio, Other }

/// <summary>A column of the Files page's table, which it can be sorted by.</summary>
internal enum HermesFileColumn { Name, Assistant, From, Date, Size }

/// <summary>
/// Which Hermes files the Files page shows and how: a kind, an assistant, who sent them and words in the name; the
/// column it is sorted by and which way; how many are shown; and which file's details are open. Read from an address or
/// a form at the page's edge (<see cref="Parse"/>), where anything unknown falls back to its default, and written back
/// into one (<see cref="Href"/>, <see cref="Fields"/>), so a filter, a sort, Show more and Details are each an address
/// that works with no script and survives a reload. Every rule of the list lives here; the page only draws what
/// <see cref="Apply"/> answers.
/// </summary>
internal sealed record HermesFileQuery(
    HermesFileKind? Kind = null, string Assistant = "", bool? FromHermes = null, string Search = "",
    HermesFileColumn Sort = HermesFileColumn.Date, bool Descending = true, int Shown = HermesFileQuery.Page, string Open = "")
{
    /// <summary>How many files are shown at first, and how many more Show more adds.</summary>
    public const int Page = 50;

    // Far beyond any list a person pages through; keeps a typed address from asking for a page of millions.
    private const int MostShown = 100_000;
    private const int LongestSearch = 200;

    public const string Path = "/manage/hermes/files";

    public static HermesFileQuery Default { get; } = new();

    /// <summary>The list as an address names it; a value it doesn't know is the default.</summary>
    public static HermesFileQuery Parse(Func<string, string> field)
    {
        var (sort, descending) = ParseSort(field("sort"));
        var shown = int.TryParse(field("shown"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > Page
            ? Math.Min(MostShown, n) : Page;
        var search = field("q").Trim();
        return new(
            field("type") switch { "pictures" => HermesFileKind.Picture, "documents" => HermesFileKind.Document, "audio" => HermesFileKind.Audio, "other" => HermesFileKind.Other, _ => null },
            field("assistant").Trim(),
            field("from") switch { "you" => false, "hermes" => true, _ => null },
            search.Length > LongestSearch ? search[..LongestSearch] : search,
            sort, descending, shown, field("open").Trim());
    }

    private static (HermesFileColumn, bool) ParseSort(string value)
    {
        var dash = value.LastIndexOf('-');
        var column = (dash < 0 ? value : value[..dash]) switch
        {
            "name" => HermesFileColumn.Name, "assistant" => HermesFileColumn.Assistant, "from" => HermesFileColumn.From, "size" => HermesFileColumn.Size, "date" => HermesFileColumn.Date,
            _ => (HermesFileColumn?)null,
        };
        if (column is not { } known) return (HermesFileColumn.Date, true);
        return (known, (dash < 0 ? "" : value[(dash + 1)..]) switch { "desc" => true, "asc" => false, _ => FirstWayDown(known) });
    }

    /// <summary>Which way a column sorts when it is first chosen: dates and sizes biggest first, words from
    /// A.</summary>
    public static bool FirstWayDown(HermesFileColumn column) => column is HermesFileColumn.Date or HermesFileColumn.Size;

    /// <summary>The sort as the address says it, such as <c>size-desc</c>.</summary>
    public string SortValue => SortWord(Sort) + (Descending ? "-desc" : "-asc");

    public static string SortWord(HermesFileColumn column) => column switch
    {
        HermesFileColumn.Name => "name", HermesFileColumn.Assistant => "assistant", HermesFileColumn.From => "from", HermesFileColumn.Size => "size", _ => "date",
    };

    public static string KindWord(HermesFileKind kind) => kind switch
    {
        HermesFileKind.Picture => "pictures", HermesFileKind.Document => "documents", HermesFileKind.Audio => "audio", _ => "other",
    };

    /// <summary>Whether Show more can show more than this page does (an address can't ask past
    /// <see cref="MostShown"/>).</summary>
    public bool CanShowMore => Shown < MostShown;

    /// <summary>Whether anything narrows the list (a kind, an assistant, a sender or words).</summary>
    public bool Filtered => Kind is not null || Assistant.Length > 0 || FromHermes is not null || Search.Length > 0;

    /// <summary>The same filters with nothing else: the list as it first shows them, and what the selection's forms
    /// carry back.</summary>
    public HermesFileQuery FiltersOnly => Default with { Kind = Kind, Assistant = Assistant, FromHermes = FromHermes, Search = Search, Sort = Sort, Descending = Descending };

    /// <summary>The fields that differ from the default, in a fixed order: the address's query, and the hidden fields
    /// of a form that comes back here.</summary>
    public IEnumerable<KeyValuePair<string, string>> Fields
    {
        get
        {
            if (Kind is { } kind) yield return new("type", KindWord(kind));
            if (Assistant.Length > 0) yield return new("assistant", Assistant);
            if (FromHermes is { } fromHermes) yield return new("from", fromHermes ? "hermes" : "you");
            if (Search.Length > 0) yield return new("q", Search);
            if (Sort != HermesFileColumn.Date || !Descending) yield return new("sort", SortValue);
            if (Shown != Page) yield return new("shown", Shown.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (Open.Length > 0) yield return new("open", Open);
        }
    }

    /// <summary>This list's address, unescaped for HTML (the page escapes it where it draws it).</summary>
    public string Href(string? fragment = null) =>
        Path + (Fields.Any() ? "?" + string.Join("&", Fields.Select(f => f.Key + "=" + Uri.EscapeDataString(f.Value))) : "") + (fragment is null ? "" : "#" + fragment);

    /// <summary>The address of the list sorted by a column: by it the other way when it is already, else its first
    /// way.</summary>
    public HermesFileQuery SortedBy(HermesFileColumn column) =>
        this with { Sort = column, Descending = column == Sort ? !Descending : FirstWayDown(column), Open = "" };

    /// <summary>What kind of file a stored type is.</summary>
    public static HermesFileKind KindOf(string mimeType)
    {
        var type = mimeType.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (type.StartsWith("image/", StringComparison.Ordinal)) return HermesFileKind.Picture;
        if (type.StartsWith("audio/", StringComparison.Ordinal)) return HermesFileKind.Audio;
        if (type.StartsWith("text/", StringComparison.Ordinal) || DocumentTypes.Contains(type)
            || type.StartsWith("application/vnd.openxmlformats-officedocument.", StringComparison.Ordinal) || type.StartsWith("application/vnd.oasis.opendocument.", StringComparison.Ordinal)
            || type.StartsWith("application/vnd.ms-", StringComparison.Ordinal))
            return HermesFileKind.Document;
        return HermesFileKind.Other;
    }

    private static readonly HashSet<string> DocumentTypes = new(StringComparer.Ordinal)
    {
        "application/pdf", "application/msword", "application/rtf", "application/x-rtf", "application/epub+zip", "application/vnd.apple.pages",
        "application/vnd.apple.numbers", "application/vnd.apple.keynote",
    };

    /// <summary>Every file the filters match, in the list's order, and the first <see cref="Shown"/> of them.</summary>
    public (IReadOnlyList<HermesFileRow> Matching, IReadOnlyList<HermesFileRow> Shown) Apply(IEnumerable<HermesFileRow> files)
    {
        var matching = Match(files);
        return (matching, matching.Count <= Shown ? matching : [.. matching.Take(Shown)]);
    }

    /// <summary>Every file the filters match, in the list's order.</summary>
    public IReadOnlyList<HermesFileRow> Match(IEnumerable<HermesFileRow> files)
    {
        var words = StringComparer.CurrentCultureIgnoreCase;
        var kept = files.Where(file => (Kind is null || KindOf(file.MimeType) == Kind)
            && (Assistant.Length == 0 || file.Profile == Assistant)
            && (FromHermes is null || file.FromHermes == FromHermes)
            && (Search.Length == 0 || file.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase)));
        IOrderedEnumerable<HermesFileRow> sorted = Sort switch
        {
            HermesFileColumn.Name => Descending ? kept.OrderByDescending(f => f.Name, words) : kept.OrderBy(f => f.Name, words),
            HermesFileColumn.Assistant => Descending ? kept.OrderByDescending(f => f.Assistant, words) : kept.OrderBy(f => f.Assistant, words),
            HermesFileColumn.From => Descending ? kept.OrderByDescending(f => f.FromHermes) : kept.OrderBy(f => f.FromHermes),
            HermesFileColumn.Size => Descending ? kept.OrderByDescending(f => f.Size) : kept.OrderBy(f => f.Size),
            _ => Descending ? kept.OrderByDescending(f => f.At) : kept.OrderBy(f => f.At),
        };
        // Ties newest first, then by id, so a page and the next Show more agree on the order.
        return [.. sorted.ThenByDescending(f => f.At).ThenBy(f => f.Id, StringComparer.Ordinal)];
    }
}
