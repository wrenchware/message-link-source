using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

public sealed partial class ConversationViewModel
{
    // A copy in memory whose details can stand without a read: not one kept current while closed, whose details no event
    // says anything about. Those used to be dropped, which sent their details to the service as this does.
    private HistorySnapshot? Clean(string chatId) => cache.Get(chatId) is { NeedsRead: false } clean ? clean : null;

    // ---- Quoted messages ----

    // Messages that replies quote, which are not loaded rows themselves, as a service's memory gave them whole. A reply drew
    // "Earlier message isn't loaded" even while the service held the message it quotes; asked before the rows are drawn,
    // the quote is drawn once, as it is. Bounded; a quote memory cannot give is not asked again this opening and keeps
    // the words it always had.
    private readonly Dictionary<string, ChatMessage> quotes = new(StringComparer.Ordinal);
    private readonly HashSet<string> quoteMisses = new(StringComparer.Ordinal);
    private const int QuotesPerDrawing = 24, QuotesKept = 500;
    // A drawing never waits longer than this for them; the rest keep their words and are asked again on the next drawing.
    private static readonly TimeSpan QuoteWait = TimeSpan.FromMilliseconds(100);

    private async Task PeekQuotesAsync(IReadOnlyList<ChatMessage> rows, IMessagePeek? source, long version, CancellationToken token)
    {
        if ((peek ?? source) is not { } memory) return;
        // What these rows quote, newest reply first, up to the bound: the newest are the ones drawn where the reader is. Only
        // these are kept or asked for, so the bound holds however many replies are loaded; keeping every quote the rows
        // named let a long conversation pass it (2026-11-18 review). An older reply past the bound keeps its words.
        HashSet<string>? loaded = null;
        var ranked = new List<(string Chat, string Id, string Key)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = rows.Count - 1; index >= 0 && ranked.Count < QuotesKept; index--)
        {
            var row = rows[index];
            if (row.ReplyToId is not { } reply || row.IsDeleted) continue;
            var key = MessageIdentity.Key(row.ChatId, reply);
            if (!seen.Add(key)) continue;
            loaded ??= rows.Select(MessageIdentity.Key).ToHashSet(StringComparer.Ordinal);
            if (!loaded.Contains(key)) ranked.Add((row.ChatId, reply, key));
        }
        // Bounded before this drawing's answers go in, so they are there for its render, and only by what the rows no longer
        // need: trimmed with Keys.First() after them, a full map let go of the quotes just found (a Dictionary refills freed
        // slots last in, first out), so they never drew and were asked for again on every drawing.
        if (quotes.Count > QuotesKept - QuotesPerDrawing || quoteMisses.Count > QuotesKept - QuotesPerDrawing)
        {
            var kept = ranked.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var key in quotes.Keys.Where(key => !kept.Contains(key)).ToArray()) quotes.Remove(key);
            quoteMisses.IntersectWith(kept);
        }
        var wanted = ranked.Where(item => !quotes.ContainsKey(item.Key) && !quoteMisses.Contains(item.Key)).ToList();
        if (wanted.Count == 0) return;
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        int asked = 0, found = 0;
        foreach (var (chat, id, key) in wanted.Take(QuotesPerDrawing))
        {
            var left = QuoteWait - System.Diagnostics.Stopwatch.GetElapsedTime(began);
            if (left <= TimeSpan.Zero) break;
            ChatMessage? message;
            // Each ask is held to what is left of the wait: one Messenger ask is a helper call that may take two seconds, and
            // the drawing waits for it. One cut short is not a miss; it is asked again on the next drawing.
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
            bound.CancelAfter(left);
            try { message = await memory.PeekWholeAsync(chat, id, bound.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
            catch (Exception) { break; }
            if (bound.IsCancellationRequested && !token.IsCancellationRequested) break;
            if (version != generation) return;
            asked++;
            if (message is { } whole && whole.ChatId == chat && whole.Id == id) { quotes[key] = whole; found++; }
            else quoteMisses.Add(key);
        }
        if (asked > 0)
            Timed?.Invoke(this, $"history quotes asked={asked} found={found} left={wanted.Count - asked} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds}");
    }

    // A message an event names may have changed: its quote is asked again.
    private void ForgetQuotes(IReadOnlyList<RealtimeEvent> events)
    {
        if (quotes.Count == 0 && quoteMisses.Count == 0) return;
        foreach (var change in events)
            if (change is { Kind: RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted, ChatId: { } chat, Ids: { } ids })
                foreach (var id in ids) { var key = MessageIdentity.Key(chat, id); quotes.Remove(key); quoteMisses.Remove(key); }
    }

    // ---- Link cards a helper made ----

    // A fresh read over rows already held keeps the link cards a helper made for those rows' words until it supplies its
    // own (HistoryMerge.KeepCard). Not while link previews are off here: the card then goes, as it always did.
    private HistorySnapshot WithCards(HistorySnapshot? before, HistorySnapshot fresh)
    {
        if (!LinkPreviewsEnabled) return fresh;
        var carried = HistoryMerge.KeepCards(before, fresh, out var kept);
        cardsKept += kept;
        return carried;
    }
    // Rows an opening's read left with the card they had, for its line (history open … cards=).
    private int cardsKept;
    private ChatMessage WithCard(ChatMessage? before, ChatMessage after) =>
        LinkPreviewsEnabled ? HistoryMerge.KeepCard(before, after) : after;
}
