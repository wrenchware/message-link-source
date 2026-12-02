using System.Text.Json;
using MessageLink.Core.Messaging;

namespace MessageLink.App.Services.Messenger;

// Where the chat list continues once added accounts page: each source's own position ("legacy" for the first accounts,
// whose own cursor is CombinedChatCursor, and each added account under its key), and how many pages in a row some
// source failed to read. A source that fails hands back the position it was asked for, so without the count a failing
// account would make the same cursor again, which the list reads as paging that stopped, and Load more would start the
// list over from the top.
internal sealed record AccountsChatCursor(IReadOnlyDictionary<string, string?> Positions, int Retry = 0)
{
    private const string Prefix = "accounts:";
    private const int MaxLength = 128 * 1024;
    public const string Legacy = "legacy";

    public static bool IsAccounts(string? cursor) => cursor?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    // The cursor after these pages, or null when none has more. A page read in place of a failure (PartialChatPages)
    // names the scope it could not reach, which moves the count on.
    public static string? Next(IEnumerable<(string Key, Page<ChatSummary> Page)> pages, AccountsChatCursor? previous)
    {
        var read = pages.ToArray();
        var next = read.Where(p => p.Page.HasMore && p.Page.OldestCursor is not null).ToDictionary(p => p.Key, p => p.Page.OldestCursor);
        if (next.Count == 0) return null;
        var failed = read.Any(p => p.Page.UnavailableScopes?.Count > 0);
        return new AccountsChatCursor(next, failed ? Math.Min(1_000_000, (previous?.Retry ?? 0) + 1) : 0).Encode();
    }

    public string Encode() => Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new Wire(new(Positions), Retry)));

    // Refuses text this server did not write: damaged, too long, or naming something no account could be.
    public static AccountsChatCursor Decode(string cursor)
    {
        try
        {
            if (!IsAccounts(cursor) || cursor.Length > MaxLength) throw new FormatException();
            var wire = JsonSerializer.Deserialize<Wire>(Convert.FromBase64String(cursor[Prefix.Length..]));
            if (wire?.P is not { } positions || wire.R is < 0 or > 1_000_000
                || positions.Keys.Any(key => key != Legacy && !AccountNamespace.ValidKey(key))) throw new FormatException();
            return new(positions, wire.R);
        }
        catch (Exception failure) when (failure is JsonException or FormatException)
        { throw new ArgumentException("That list position is no longer valid. Refresh chats."); }
    }

    private sealed record Wire(Dictionary<string, string?>? P, int R = 0);
}
