using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using Marks = System.Collections.Generic.Dictionary<string, System.DateTimeOffset>;

namespace MessageLink.Presentation.Services;

/// <summary>
/// How far each conversation was read on this PC while private reading kept its service from being told. The service
/// goes on reporting it unread — that is the point — so without these the row, the badge, the tray list, "Still unread"
/// repeats and the "New messages" line would all come back with every refresh and every launch. Each mark is the
/// conversation's newest activity when it was read: everything up to it counts as read here, anything newer is unread
/// as usual, and the conversation's read watermark (where "New messages" goes) moves up to it. Kept in the protected
/// store under the profile, like the pin order. A mark goes once the service itself says the conversation is read
/// (read on the phone, a reply sent, a receipt sent from here), since there is then nothing left for it to cover.
/// </summary>
/// <remarks>
/// <para>Thread-safe: the list applies marks on the interface thread, the notification repeats on the pool.</para>
/// <para>The marks are one <see cref="SharedRow{T, TNote}"/> under the hold policy, since a mark lost would leave a conversation read here showing unread:
/// a change the replica could not bring onto the server's row, one made before the row was read or while it is read again, and one whose write failed are
/// held and made over the row at the next load or catch-up. Over a client's replica of a Messages Server the row is shared with the server's other clients,
/// so a private read on one device clears the row's bold on the others; each change made again over another device's row is made by the same rule it was
/// made by here: a mark is the later moment per conversation, then the cap, and dropping a mark is made again only over a mark no newer than the one
/// dropped, so a read made on another device meanwhile stays. Over a replica the row is written at most once in <see cref="DefaultWriteDelay"/> however many marks
/// come (it is the whole row, up to the cap). The in-process app and the loopback keep the store they always had, with the same rules and nothing shared.</para>
/// </remarks>
public sealed class ReadHereMarks
{
    /// <summary>At most this many conversations are remembered; the ones read here longest ago go first.</summary>
    public const int Kept = 2000;

    /// <summary>
    /// How long a mark waits for others before the row is written, over a client's replica (each write is the whole row, sent to the server and on to every
    /// device), and a quit writes what waits at once (<see cref="WriteNowAsync"/>). A store that shares nothing writes at once, as it always did.
    /// </summary>
    public static readonly TimeSpan DefaultWriteDelay = TimeSpan.FromSeconds(2);

    private const string Category = "preferences";
    private const string Id = "read-here";
    private readonly PrivateReading? reading;
    private readonly SharedRow<Marks, Change> row;

    // What a change was, for the module's drop report; nothing here says it to anyone.
    private enum Kind { Mark, Drop, Forget }
    private sealed record Change(Kind Kind);

    /// <param name="state">Where the marks are kept; none (a probe, an offline check) keeps them in memory only.</param>
    /// <param name="writeDelay">At most one write of the row in this time (when not given, <see cref="DefaultWriteDelay"/> over a replica and none otherwise); checks set it short.</param>
    /// <param name="followsOnly">Followed and applied, never changed: see <see cref="FollowsOnly"/>.</param>
    public ReadHereMarks(PrivateState? state = null, PrivateReading? reading = null, TimeSpan? writeDelay = null, bool followsOnly = false)
    {
        this.reading = reading;
        FollowsOnly = followsOnly;
        row = new(state ?? new PrivateState(new Nowhere(), () => Task.FromResult<string?>(Nowhere.Profile)), Category, Id, new()
        {
            Empty = () => new(StringComparer.Ordinal),
            Read = Read,
            Same = Same,
            HoldWhenAbandoned = true,
            WriteDelay = writeDelay ?? (state?.Shared is null ? TimeSpan.Zero : DefaultWriteDelay),
            // A follower has nothing of its own to fold into the server's row: what it read before the server kept the row is never written over it.
            Fold = followsOnly ? null : Fold,
        });
    }

    /// <summary>
    /// The marks are followed and applied, never changed: no mark made, settled or forgotten here (mlink, which reads nothing by itself, owner 2026-11-29).
    /// Tidying a mark the service caught up with is left to a device that makes them, so a terminal never writes the row.
    /// </summary>
    public bool FollowsOnly { get; }

    /// <summary>Whether a read of this conversation stays on this PC: its service has private reading on.</summary>
    public bool Wants(string chatId) => !FollowsOnly && reading?.IsOn(chatId) == true;

    public int Count => row.Value.Count;

    /// <summary>How far this conversation was read here, or null when it has no mark.</summary>
    public DateTimeOffset? Through(string chatId) => row.Value.TryGetValue(chatId, out var at) ? at : null;

    /// <summary>
    /// The save of the most recent change: awaiting it says whether that change reached the store. A change whose write failed is held all the same, and
    /// written at the next load.
    /// </summary>
    public Task LastSave => row.LastSave;

    /// <summary>
    /// Completes once this device's own marks are done with: none unconfirmed by the server, no write waiting, delayed or on its way, no load or catch-up
    /// running (<see cref="SharedRow{T, TNote}.Settled"/>). Held marks do not keep it from completing.
    /// </summary>
    public Task Settled => row.Settled;

    /// <summary>How many changes the server has not taken yet, held ones included (not those made while the server does not keep the row).</summary>
    public int Unconfirmed => row.Unconfirmed;

    /// <summary>
    /// Reads the saved marks for the current profile: once per profile, again when the replica could not bring them to the server's row, and again while
    /// marks are held, which it then writes. Marks that cannot be read only mean those conversations show unread again until they can; marks made
    /// meanwhile are held for them.
    /// </summary>
    public async Task EnsureLoadedAsync()
    {
        try { await row.LoadAsync().ConfigureAwait(false); }
        catch (Exception) { /* Unreadable: nothing is written over the row, and the next load reads it again. */ }
    }

    /// <summary>
    /// Writes now the marks waiting out <see cref="DefaultWriteDelay"/>, for a quit: written to the store, they reach the server when the replica next can.
    /// </summary>
    public Task WriteNowAsync() => row.WriteNowAsync();

    /// <summary>The conversation was read here through <paramref name="through"/> without its service being told.</summary>
    public void Mark(string chatId, DateTimeOffset through)
    {
        if (!FollowsOnly) row.Change(marks => Put(marks, chatId, through), new(Kind.Mark));
    }

    /// <summary>
    /// The conversation as read here: nothing unread up to its mark, and its read watermark no earlier than the mark.
    /// Changes nothing else, and nothing for a conversation with no mark. Safe to apply more than once.
    /// </summary>
    public ChatSummary Apply(ChatSummary chat)
    {
        if (Through(chat.Id) is not { } through) return chat;
        // Only a service that says how far reading went has a watermark to move; the others place no "New messages".
        var readUpTo = chat.ReadUpTo is { } upTo && upTo < through ? through : chat.ReadUpTo;
        var unread = ShownUnread.Covers(chat.LastActivity, through) ? 0 : chat.UnreadCount;
        return readUpTo == chat.ReadUpTo && unread == chat.UnreadCount ? chat : chat with { ReadUpTo = readUpTo, UnreadCount = unread };
    }

    /// <summary>
    /// Drops the marks the service has caught up with: the conversations among these, as the service reports them, that
    /// it says have nothing unread and whose newest activity is at or after the mark. Given the service's own rows, never ones a mark was already applied to.
    /// </summary>
    public void Settle(IEnumerable<ChatSummary> fromService)
    {
        if (FollowsOnly || row.Value.Count == 0) return;
        var chats = fromService as IReadOnlyCollection<ChatSummary> ?? [.. fromService];
        // What the service caught up with is worked out once, from the marks held when the change is made; made again over another device's row, the same
        // marks are dropped there, each only if no newer.
        List<(string ChatId, DateTimeOffset At)>? caught = null;
        row.Change(marks => Drop(marks, caught ??= Caught(marks, chats)), new(Kind.Drop));
    }

    /// <summary>Forgets the marks of the conversations the test matches (a service signed out, a Google reset).</summary>
    public void Forget(Func<string, bool> matches)
    {
        if (!FollowsOnly) row.Change(marks => ForgetWhere(marks, matches), new(Kind.Forget));
    }

    // ---- The rules, over a value that is never changed in place ----

    // The later moment wins, then the cap. The one rule a mark is made by, here and over another device's row.
    private static Marks Put(Marks marks, string chatId, DateTimeOffset through)
    {
        if (marks.TryGetValue(chatId, out var current) && current >= through) return marks;
        var next = new Marks(marks, StringComparer.Ordinal) { [chatId] = through };
        Trim(next);
        return next;
    }

    // This device's copy of the service's row can be older than a read made on another device since: it says nothing unread, but its newest activity is before
    // the mark, and the mark (everywhere) is dropped only once the service has caught up with it.
    private static List<(string ChatId, DateTimeOffset At)> Caught(Marks marks, IEnumerable<ChatSummary> chats)
    {
        var caught = new List<(string ChatId, DateTimeOffset At)>();
        foreach (var chat in chats)
            if (chat.UnreadCount <= 0 && marks.TryGetValue(chat.Id, out var covered) && chat.LastActivity is { } last && last >= covered) caught.Add((chat.Id, covered));
        return caught;
    }

    // A mark dropped is made again only over a mark no newer than the one that was dropped: a conversation read here since, on another device, keeps its mark.
    private static Marks Drop(Marks marks, List<(string ChatId, DateTimeOffset At)> dropped)
    {
        var gone = dropped.Where(pair => marks.TryGetValue(pair.ChatId, out var current) && current <= pair.At).Select(pair => pair.ChatId).ToList();
        return gone.Count == 0 ? marks : Without(marks, gone);
    }

    private static Marks ForgetWhere(Marks marks, Func<string, bool> matches)
    {
        var gone = marks.Keys.Where(matches).ToList();
        return gone.Count == 0 ? marks : Without(marks, gone);
    }

    private static Marks Without(Marks marks, List<string> gone)
    {
        var next = new Marks(marks, StringComparer.Ordinal);
        foreach (var chatId in gone) next.Remove(chatId);
        return next;
    }

    // Marks this device saved while the server did not keep the row, folded into the server's row by the later moment per conversation, then the cap.
    private static Marks Fold(Marks saved, Marks server)
    {
        Marks? next = null;
        foreach (var (chatId, at) in saved)
            if (!server.TryGetValue(chatId, out var current) || current < at) (next ??= new(server, StringComparer.Ordinal))[chatId] = at;
        if (next is null) return server;
        Trim(next);
        return Same(next, server) ? server : next;
    }

    // The oldest reads go first.
    private static void Trim(Marks marks)
    {
        if (marks.Count <= Kept) return;
        foreach (var chatId in marks.OrderBy(pair => pair.Value).Take(marks.Count - Kept).Select(pair => pair.Key).ToArray()) marks.Remove(chatId);
    }

    private static Marks Read(byte[] bytes)
    {
        var saved = JsonSerializer.Deserialize<Marks>(bytes) ?? throw new InvalidDataException("The read-here marks could not be read.");
        var clean = new Marks(StringComparer.Ordinal);
        foreach (var (chatId, at) in saved) if (!string.IsNullOrEmpty(chatId)) clean[chatId] = at;
        Trim(clean);
        return clean;
    }

    // The same marks at the same moments, whatever their order.
    private static bool Same(Marks a, Marks b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var at) && at == pair.Value);

    // The store of marks given none: a profile of its own, so they load and are let go once written like any others, with nothing read or kept.
    private sealed class Nowhere : IPrivateStateStore
    {
        public const string Profile = "memory";
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
