using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// What this session knows of Instagram's conversations, in memory only: the messages its reads brought, the list's copy of
/// an arrival it could not give whole (a glimpse), each conversation's newest page as a read left it (held), everyone's
/// read position, and the order the reads began in. Every event that changes any of it — a read beginning or answered, an
/// arrival, an unsend, a helper replaced, a sign-out — is told here once, and judged under one lock, so no copy can answer
/// with what another already knows to be older (12918c14, 234ac3a6 and 06283346 each fixed one such gap between stores).
/// </summary>
/// <remarks>
/// Reads finish in either order, and one the old helper answers after a reconnect can come last: a copy from a read that
/// began earlier never replaces one from a read that began later, so an edited message is not given its old words back
/// (ROADMAP, 2026-11-29). An unsend is kept as a mark in the same order, so a page read before it can't draw the message
/// back. Every part is bounded, oldest out first: a long conversation must not become a second copy of itself in memory.
/// </remarks>
internal sealed class InstagramSessionKnowledge
{
    private readonly object gate = new();

    // The order reads begin in, which runs on across connections. retired: the last read begun before the helper was last
    // replaced; nothing from it or before is held, so a read answered late can't stand in for the new connection's page.
    private long begun, retired;

    /// <summary>A place in the order reads begin in, later than every read begun so far. Taken as a read begins.</summary>
    public long BeginRead()
    {
        lock (gate) return ++begun;
    }

    /// <summary>Whether a read begun at <paramref name="stamp"/> belonged to a helper since replaced: nothing it brings is held.</summary>
    public bool Retired(long stamp)
    {
        lock (gate) return stamp <= retired;
    }

    /// <summary>
    /// A page a read begun at <paramref name="stamp"/> brought, its messages mapped with the read positions of that moment.
    /// Each is remembered unless a copy or an unsend known later stands; <paramref name="hold"/> keeps the page as the
    /// conversation's newest on <paramref name="connection"/>, for an opening (<see cref="HeldHistory"/>). Returns the page
    /// as it may be answered: without a message taken back after the read began, which the read may have fetched before the
    /// unsend reached Instagram.
    /// </summary>
    public ChatMessage[] Answered(object connection, string chatId, long stamp, IReadOnlyList<ChatMessage> messages, bool hasMore, bool hold)
    {
        lock (gate)
        {
            var shown = Seen.Remember(messages, stamp);
            if (hold && stamp > retired) Held.Record(connection, chatId, messages, shown, hasMore, stamp);
            return shown;
        }
    }

    /// <summary>
    /// Messages the list carried as arrived: <paramref name="whole"/> the ones it gives entire (text), remembered only where
    /// nothing is known of them, since a read's copy is the whole message; <paramref name="partial"/> its words for a photo,
    /// a video or a share, kept as glimpses.
    /// </summary>
    public void Arrived(IEnumerable<ChatMessage> whole, IEnumerable<ChatMessage> partial)
    {
        lock (gate)
        {
            Seen.Arrived(whole);
            foreach (var message in partial) Glimpses.Keep(message);
        }
    }

    /// <summary>Something asked for this conversation's messages, so from now on it may be on screen.</summary>
    public void Opened(string chatId)
    {
        lock (gate) Glimpses.Opened(chatId);
    }

    /// <summary>
    /// The message was taken back, known now: a page from a read begun before this does not bring it back, and neither a held
    /// page nor a glimpse answers with it any more.
    /// </summary>
    public void Unsent(string messageId)
    {
        lock (gate)
        {
            Seen.Forget(messageId, ++begun);
            Held.Forget(messageId);
            Glimpses.Forget(messageId);
        }
    }

    /// <summary>
    /// Takes the read positions from answers already in hand. Where one moved, the messages remembered in that conversation
    /// are brought up to date; returned are how many conversations moved and, per conversation, the messages whose readers
    /// changed. Only those are worth redrawing; the rest already say what they should.
    /// </summary>
    public (int Moved, List<(string Chat, List<string> Ids)> Redrawn) AdoptReads(IEnumerable<(string Chat, InstagramRead[]? Reads)> answers, InstagramIdentity identity)
    {
        var moved = 0;
        var redrawn = new List<(string Chat, List<string> Ids)>();
        lock (gate)
        {
            foreach (var (chat, reads) in answers)
            {
                if (!Positions.Advance(chat, reads)) continue;
                moved++;
                redrawn.Add((identity.Chat(chat), Seen.Redraw(identity.Chat(chat), Positions.For(chat), identity)));
            }
        }
        return (moved, redrawn);
    }

    /// <summary>A copy of a conversation's read positions, by its own id, so a page can be mapped outside the lock while the poll moves one.</summary>
    public Dictionary<string, long>? ReadsOf(string nativeChat)
    {
        lock (gate) return Positions.For(nativeChat) is { } positions ? new(positions, StringComparer.Ordinal) : null;
    }

    /// <summary>The message as whole as this session has it: one a read brought, or a text the list carried. Never a glimpse.</summary>
    public ChatMessage? Find(string messageId)
    {
        lock (gate) return Seen.Find(messageId);
    }

    /// <summary>
    /// What a lookup of the message may be answered with, and from where: the whole copy (From null); the list's copy when its
    /// conversation was never asked for ("list"); none when it was, and must be read again ("conversation"); none known.
    /// </summary>
    public (ChatMessage? Copy, string? From) Answer(string chatId, string messageId)
    {
        lock (gate)
        {
            if (Seen.Find(messageId) is { } remembered) return (remembered, null);
            return Glimpses.Answer(chatId, messageId);
        }
    }

    /// <summary>
    /// The whole copy, or else the glimpse whatever <see cref="Answer"/> would say, for a one-line mention of the arrival
    /// rather than a conversation view. Reorders nothing, evicts nothing and does not count as opening the conversation.
    /// </summary>
    public ChatMessage? Peek(string messageId)
    {
        lock (gate) return Seen.Find(messageId) ?? Glimpses.Peek(messageId);
    }

    /// <summary>
    /// Whether <paramref name="connection"/> holds the conversation's page as the list shows it now: listed no later than the
    /// page's newest message, or with that message as its newest (the list's time is the conversation's last activity).
    /// </summary>
    public bool Current(object connection, string chatId, long listedAt, string? listedNewestId)
    {
        lock (gate) return Held.Current(connection, chatId, listedAt, listedNewestId);
    }

    /// <summary>
    /// The held page's messages after <paramref name="after"/>, oldest first, at most <paramref name="limit"/> of them; null
    /// when no current page is held. Complete only when the page reaches back to that moment, or holds the whole
    /// conversation, and every message since it fits.
    /// </summary>
    public HeldHistory? HeldHistory(object connection, string chatId, long listedAt, string? listedNewestId, DateTimeOffset after, int limit)
    {
        lock (gate) return Held.Answer(connection, chatId, listedAt, listedNewestId, after, limit);
    }

    /// <summary>The helper was replaced: every page held is forgotten, and every read begun so far is retired. InstagramNewestReads.Clear calls it.</summary>
    public void HelperReplaced()
    {
        lock (gate) Retire();
    }

    /// <summary>
    /// Signed out: as a replaced helper, and the glimpses, the conversations asked for and the read positions go too. The
    /// messages remembered stay, as they always have: they are only ever found by their own ids.
    /// </summary>
    public void SignedOut()
    {
        lock (gate)
        {
            Retire();
            Glimpses.Clear();
            Positions.Clear();
        }
    }

    // Caller holds gate.
    private void Retire()
    {
        Held.Clear();
        retired = begun;
    }

    private SeenMessages Seen { get; } = new();
    private HeldPages Held { get; } = new();
    private GlimpseCopies Glimpses { get; } = new();
    private ReadPositions Positions { get; } = new();

    // Each part below is touched only under the owner's gate.

    // The unsend marks have a bound of their own: sharing the messages' let 2,000 newer messages push a mark out while a
    // read begun before it was still out, and that read drew the message back (#210). Unsends are few, so a mark now
    // goes only after 2,000 newer unsends, far more than come in the seconds a read takes.
    private sealed class SeenMessages
    {
        private const int Limit = 2000;
        private readonly record struct Entry(ChatMessage Message, long Read);
        private readonly Bounded<Entry> entries = new(Limit);
        // Message id → when its unsend was known, in the order reads begin in.
        private readonly Bounded<long> unsent = new(Limit);

        public ChatMessage? Find(string messageId) => entries.TryGet(messageId, out var entry) ? entry.Message : null;

        public ChatMessage[] Remember(IReadOnlyList<ChatMessage> messages, long read)
        {
            var shown = new List<ChatMessage>(messages.Count);
            foreach (var message in messages)
            {
                // Taken back after this read began: the read may have fetched it before the unsend reached Instagram.
                if (unsent.TryGet(message.Id, out var at) && at > read) continue;
                // A read begun after the unsend brings it back: that is Instagram's word.
                unsent.Remove(message.Id);
                if (!entries.TryGet(message.Id, out var kept) || kept.Read <= read) entries.Put(message.Id, new(message, read));
                shown.Add(message);
            }
            return [.. shown];
        }

        public void Arrived(IEnumerable<ChatMessage> messages)
        {
            foreach (var message in messages)
                if (!entries.Contains(message.Id) && !unsent.Contains(message.Id)) entries.Put(message.Id, new(message, 0));
        }

        public void Forget(string messageId, long at)
        {
            entries.Remove(messageId);
            unsent.Put(messageId, at);
        }

        public List<string> Redraw(string chat, IReadOnlyDictionary<string, long>? positions, InstagramIdentity identity)
        {
            var changed = new List<string>();
            foreach (var (id, entry) in entries.Where(entry => entry.Message.ChatId == chat))
            {
                var updated = identity.WithReaders(entry.Message, positions);
                if (ReferenceEquals(updated, entry.Message)) continue;
                entries.Put(id, entry with { Message = updated });
                changed.Add(id);
            }
            return changed;
        }
    }

    /// <summary>Values by id, the oldest put out first once there are more than the limit.</summary>
    /// <remarks>
    /// One removed keeps its place in the order until it comes round, which only makes the bound reached a little sooner.
    /// Each place carries the ticket of the put that took it, so a place come round takes only that put's value: one removed
    /// and put again lives from its new place (review of #210: a mark put back went with its first place).
    /// </remarks>
    private sealed class Bounded<T>(int limit)
    {
        private readonly Dictionary<string, (T Value, long Ticket)> items = new(StringComparer.Ordinal);
        private readonly Queue<(string Id, long Ticket)> order = new();
        private long tickets;

        public bool TryGet(string id, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value)
        {
            var found = items.TryGetValue(id, out var item);
            value = item.Value;
            return found;
        }

        public bool Contains(string id) => items.ContainsKey(id);

        public void Put(string id, T value)
        {
            if (items.TryGetValue(id, out var kept)) { items[id] = (value, kept.Ticket); return; }
            items[id] = (value, ++tickets);
            order.Enqueue((id, tickets));
            while (order.Count > limit)
            {
                var (oldest, ticket) = order.Dequeue();
                if (items.TryGetValue(oldest, out var item) && item.Ticket == ticket) items.Remove(oldest);
            }
        }

        public void Remove(string id) => items.Remove(id);

        /// <summary>The entries whose value matches, copied, so the caller may put while going through them.</summary>
        public (string Id, T Value)[] Where(Func<T, bool> match) => [.. items.Where(pair => match(pair.Value.Value)).Select(pair => (pair.Key, pair.Value.Value))];

        public void Clear() { items.Clear(); order.Clear(); }
    }

    /// <summary>
    /// Each conversation's newest page as a connection last read it, so an opening can draw what came after its saved copy
    /// at once (ReadHeldAsync) rather than a second later, when Instagram answers the opening's own read (2026-10-02: a reel
    /// that came while the app was closed slid in 1.0 s after its conversation opened, moving it 683 px).
    /// </summary>
    /// <remarks>
    /// A page stands for its conversation only while the list shows nothing newer than it: the list carries a conversation's
    /// newest activity, and anything later means the page no longer holds everything, so it answers nothing until the
    /// conversation is read again. A page another helper read answers nothing either. Bounded, least recently read out first.
    /// </remarks>
    private sealed class HeldPages
    {
        private const int Limit = 64;
        // Oldest, Newest and NewestId are how far the read reached, as it saw the conversation: a message taken back since, or before the read
        // was answered, leaves the page's messages but not its reach, so the page still stands for what the read covered.
        private sealed record Page(object Connection, ChatMessage[] Messages, bool HasMore, DateTimeOffset? Oldest, long Newest, string? NewestId, long Read, long Started);
        private readonly Dictionary<string, Page> pages = new(StringComparer.Ordinal);
        private long reads;

        // started: when the read began; one that began before the page held now finished after it, and is older.
        // read: the page as the read brought it; shown: what of it may be answered.
        public void Record(object connection, string chatId, IReadOnlyList<ChatMessage> read, IReadOnlyList<ChatMessage> shown, bool hasMore, long started)
        {
            if (pages.TryGetValue(chatId, out var kept) && kept.Started > started) return;
            var reach = Sorted(read);
            var last = reach.LastOrDefault();
            pages[chatId] = new(connection, Sorted(shown), hasMore, reach.FirstOrDefault()?.Timestamp, last?.Timestamp.ToUnixTimeMilliseconds() ?? 0, last?.Id, ++reads, started);
            if (pages.Count > Limit) pages.Remove(pages.MinBy(pair => pair.Value.Read).Key);
        }

        private static ChatMessage[] Sorted(IReadOnlyList<ChatMessage> page) =>
            [.. page.OrderBy(message => message.Timestamp).ThenBy(message => message.SortKey, StringComparer.Ordinal).ThenBy(message => message.Id, StringComparer.Ordinal)];

        public HeldHistory? Answer(object connection, string chatId, long listedAt, string? listedNewestId, DateTimeOffset after, int limit)
        {
            if (Find(connection, chatId, listedAt, listedNewestId) is not { } page) return null;
            var newer = page.Messages.Where(message => message.Timestamp > after).ToArray();
            var reaches = !page.HasMore || page.Oldest is { } oldest && oldest <= after;
            var taken = newer.TakeLast(Math.Max(0, limit)).ToArray();
            return new(taken, reaches && taken.Length == newer.Length);
        }

        public bool Current(object connection, string chatId, long listedAt, string? listedNewestId) => Find(connection, chatId, listedAt, listedNewestId) is not null;

        private Page? Find(object connection, string chatId, long listedAt, string? listedNewestId)
        {
            if (!pages.TryGetValue(chatId, out var page) || !ReferenceEquals(page.Connection, connection) || page.NewestId is null) return null;
            return listedAt <= page.Newest || listedNewestId == page.NewestId ? page : null;
        }

        public void Forget(string messageId)
        {
            foreach (var (chatId, page) in pages.ToArray())
                if (page.Messages.Any(message => message.Id == messageId))
                    pages[chatId] = page with { Messages = [.. page.Messages.Where(message => message.Id != messageId)] };
        }

        public void Clear() => pages.Clear();
    }

    /// <summary>
    /// The list's copy of each arrival it could not give whole — a photograph, a video, a share — so that telling somebody
    /// it came reads nothing of Instagram. The notifier and the unarchiver each ask for every arrival, and before this each
    /// such question was a conversation read on the real account.
    /// </summary>
    /// <remarks>
    /// Answered only for a conversation the app has never asked for messages, which nothing can be showing: whoever asks
    /// then is saying the message came, and the list's words for it ("sent a photo") are all that takes. A conversation
    /// that has been read may be open, and an open one would draw the copy as a photograph with no picture, so there the
    /// conversation is read as for any message. Once read, the conversation's own copy answers first.
    /// </remarks>
    private sealed class GlimpseCopies
    {
        private readonly Bounded<ChatMessage> copies = new(200);
        private readonly HashSet<string> opened = new(StringComparer.Ordinal);

        public void Keep(ChatMessage message) => copies.Put(message.Id, message);

        public void Opened(string chatId) => opened.Add(chatId);

        public (ChatMessage? Copy, string? From) Answer(string chatId, string messageId)
        {
            if (!copies.TryGet(messageId, out var copy)) return (null, null);
            return opened.Contains(chatId) ? (null, "conversation") : (copy, "list");
        }

        public ChatMessage? Peek(string messageId) => copies.TryGet(messageId, out var copy) ? copy : null;

        public void Forget(string messageId) => copies.Remove(messageId);

        public void Clear() { copies.Clear(); opened.Clear(); }
    }

    // How far each other person has read each conversation: conversation → person → the time of the newest message they have read, by
    // Instagram's own ids. Only ever forward: a conversation somebody has read stays read whichever answer arrives last, the same rule the
    // Messenger helper keeps its watermarks by.
    private sealed class ReadPositions
    {
        private readonly Dictionary<string, Dictionary<string, long>> chats = new(StringComparer.Ordinal);

        public bool Advance(string chat, InstagramRead[]? reads)
        {
            if (reads is not { Length: > 0 }) return false;
            if (!chats.TryGetValue(chat, out var positions)) chats[chat] = positions = new(StringComparer.Ordinal);
            var moved = false;
            foreach (var read in reads)
            {
                if (string.IsNullOrEmpty(read.Person) || read.At <= 0) continue;
                if (positions.TryGetValue(read.Person, out var known) && known >= read.At) continue;
                positions[read.Person] = read.At;
                moved = true;
            }
            return moved;
        }

        public IReadOnlyDictionary<string, long>? For(string chat) => chats.TryGetValue(chat, out var positions) ? positions : null;

        public void Clear() => chats.Clear();
    }
}
