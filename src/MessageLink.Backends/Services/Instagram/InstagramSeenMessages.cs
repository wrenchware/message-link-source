using MessageLink.Core.Messaging;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// The messages this session has read, so one can be found again without paging back to it, each with when the read that
/// brought it began (InstagramNewestReads' order). Reads finish in either order, and one the old helper answers after a
/// reconnect can come last: a copy from a read that began earlier never replaces one from a read that began later, so an
/// edited message is not given its old words back (ROADMAP, 2026-11-29). An unsend is kept as a mark in the same order, so
/// a page read before it can't draw the message back.
/// </summary>
/// <remarks>
/// Bounded, oldest remembered out first: a long conversation must not become a second copy of itself in memory. Not
/// thread-safe; the backend holds its receipt lock.
/// </remarks>
internal sealed class InstagramSeenMessages
{
    private const int Limit = 2000;
    // Message is null for one taken back: Read is then when that was known.
    private readonly record struct Entry(ChatMessage? Message, long Read);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    public ChatMessage? Find(string messageId) => entries.TryGetValue(messageId, out var entry) ? entry.Message : null;

    /// <summary>
    /// A page's messages, from a read that began at <paramref name="read"/>; none over a copy or an unsend known later. Returns the page as it may be
    /// answered and held: without a message taken back after the read began, which the read may have fetched before the unsend reached Instagram.
    /// </summary>
    public ChatMessage[] Remember(IReadOnlyList<ChatMessage> messages, long read)
    {
        var shown = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (!entries.TryGetValue(message.Id, out var kept) || kept.Read <= read) Put(message.Id, new(message, read));
            else if (kept.Message is null) continue;
            shown.Add(message);
        }
        return [.. shown];
    }

    /// <summary>The list's copy of a message that arrived; only where nothing is known of it, since a read's copy is the whole message.</summary>
    public void Arrived(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
            if (!entries.ContainsKey(message.Id)) Put(message.Id, new(message, 0));
    }

    /// <summary>The message was taken back, known at <paramref name="at"/>: a page from a read begun earlier does not bring it back.</summary>
    public void Forget(string messageId, long at) => Put(messageId, new(null, at));

    /// <summary>
    /// Brings the remembered messages of one conversation up to date with its read positions, and names those whose
    /// readers changed. Only those are worth redrawing; the rest already say what they should.
    /// </summary>
    public List<string> Redraw(string chat, IReadOnlyDictionary<string, long>? positions, InstagramIdentity identity)
    {
        var changed = new List<string>();
        foreach (var (id, entry) in entries.Where(pair => pair.Value.Message?.ChatId == chat).ToArray())
        {
            var updated = identity.WithReaders(entry.Message!, positions);
            if (ReferenceEquals(updated, entry.Message)) continue;
            entries[id] = entry with { Message = updated };
            changed.Add(id);
        }
        return changed;
    }

    private void Put(string messageId, Entry entry)
    {
        if (!entries.ContainsKey(messageId)) order.Enqueue(messageId);
        entries[messageId] = entry;
        while (order.Count > Limit) entries.Remove(order.Dequeue());
    }
}
