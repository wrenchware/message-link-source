using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The copies kept of conversations open in no window, brought up to date once per sync batch: marked to be read when an event names them, and the messages
/// a batch names taken into them from what each service already holds. A conversation open in a window (<see cref="ConversationCache.IsShowing"/>) is that
/// view's to keep current. Every window's view model used to do this for the same batch, the first to ask claiming it (2026-10-03 review) and the others
/// still marking and removing copies by their own open conversation.
/// </summary>
/// <remarks>Runs on the interface thread, as the cache it keeps does.</remarks>
public sealed class KeptCopies(ConversationCache cache, MergedConversations? merges = null, IMessagePeek? peek = null, Func<bool>? linkPreviews = null,
    Action<string>? log = null)
{
    // At most this many messages looked up, and conversations kept, per batch. Each lookup is memory a backend already holds —
    // Messenger's is a call to its own helper — and each conversation not in memory is one read and one write of its saved
    // copy on the store's one gate; the batch's sends and receipts wait behind them, so a backfill naming hundreds is left
    // to the openings' reads, as before.
    // A saved copy costs a read and a write on that gate, each a few to a hundred milliseconds, and the next batch waits for
    // them: fewer of those than of copies already in memory.
    private const int LookupsPerBatch = 100, ChatsPerBatch = 32, SavedPerBatch = 6;

    // Link cards a helper made are kept only while link previews are on, as a read keeps them (ConversationViewModel.WithCard).
    private bool KeepCards => linkPreviews?.Invoke() ?? true;

    /// <summary>
    /// The batch's first half, before any window applies it and after <see cref="Invalidate"/>: an ordinary batch's receipts and merged conversations'
    /// messages taken into their copies, as each window used to before its own open conversation.
    /// </summary>
    public async Task BeforeWindowsAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, bool full, CancellationToken token)
    {
        if (full) return;
        var shown = await KeepReceiptsAsync(lookup, events, token);
        await KeepMergesAsync(lookup, events, token);
        // And one that closed while the merges were looked up: the windows are taken after this half too.
        await KeepClosedReceiptsAsync(lookup, shown, token);
    }

    /// <summary>
    /// The batch's second half, once every open conversation is current: conversations of their own, and a resync's merged conversations, whose lookups
    /// can ask a service, which none of the open conversations waits for. Opening one meanwhile is safe, as each lands only on a copy still not open.
    /// </summary>
    public async Task AfterWindowsAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, bool full, CancellationToken token)
    {
        if (full) await KeepMergesAsync(lookup, events, token);
        await KeepSinglesAsync(lookup, events, token);
    }

    /// <summary>
    /// Marks the copies a batch names to be read when they open, or drops them, before any window applies it, so a conversation opened meanwhile never
    /// draws a copy the batch made out of date as current. Marking again changes nothing, so it is asked every pass with everything still held for
    /// the windows: a conversation whose window closed before it took them is then marked here. No inactive conversation may reuse history
    /// invalidated by an event or reconnect without reading it again; chats an event doesn't name keep their copies, so reopening them shows current
    /// history at once with no read.
    /// </summary>
    public void Invalidate(IReadOnlyList<RealtimeEvent> events, bool full)
    {
        if (Sweeps(events, full))
        {
            // A deletion that names no conversation could be any of them.
            if (events.Any(e => e.Kind == RealtimeKind.ChatDeleted && e.ChatId is null && e.Ids is null)) { cache.Clear(); return; }
            // A resync or a connection says only that something may have moved: every copy is kept, to be read when it opens
            // (ConversationCache.MarkAllNeedRead), where all were dropped and each reopening fell back to an older saved copy.
            // An open conversation's is read again by the batch; a conversation deleted in it still goes.
            var marked = cache.MarkAllNeedRead();
            foreach (var deleted in events.Where(e => e.Kind == RealtimeKind.ChatDeleted))
                foreach (var id in (deleted.Ids ?? []).Concat(deleted.ChatId is null ? [] : new[] { deleted.ChatId }))
                { cache.Remove(id); if (merges is not null && merges.DisplayId(id) is { } display && display != id) cache.Remove(display); }
            // Counts only: how many copies a resync kept to be read on opening, where it used to drop every one.
            if (marked > 0) log?.Invoke($"history kept resync marked={marked} held={cache.SnapshotCount} full={full}");
            return;
        }
        foreach (var change in events)
        {
            // Receipts are taken into the copies they name where they are (KeepReceiptsAsync).
            if (IsReceipt(change)) continue;
            // Only a chat event's ids are conversations. A message event's are its messages, and working out which merge
            // each belonged to walked every merge's members per id to find none — megabytes for one backfill batch.
            foreach (var affected in Names(change))
            {
                var display = merges?.DisplayId(affected) ?? affected;
                if (cache.IsShowing(display)) continue;
                // A conversation that is not open keeps its rows for a change, marked to be read again when it opens; the
                // messages the change names are brought into it where it is (KeepMergesAsync for a merge, KeepSinglesAsync for
                // one of its own). Dropped, it reopened on its older saved copy, about a second behind (2026-10-01). Deleted,
                // it goes, and so does a merge a member left.
                if (change.Kind != RealtimeKind.ChatDeleted && !MergedConversations.IsMerged(affected) && cache.Peek(display) is { } kept)
                { if (!kept.NeedsRead) cache.Replace(kept, kept with { NeedsRead = true }); }
                else cache.Remove(display);
                // A merge's member is drawn only as part of the merge; its own copy goes, as before.
                if (display != affected) cache.Remove(affected);
            }
        }
    }

    /// <summary>The batch may have moved anything, not only what it names: a resync, a connection, or an event that names no conversation.</summary>
    public static bool Sweeps(IReadOnlyList<RealtimeEvent> events, bool full) =>
        full || events.Any(e => e.Kind is not (RealtimeKind.ChatChanged or RealtimeKind.ChatDeleted or RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted)
            || e.ChatId is null && (e.Kind is RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted || e.Ids is null));

    /// <summary>A receipt changes who has read rows a copy already holds, not what it holds.</summary>
    public static bool IsReceipt(RealtimeEvent change) =>
        change is { ReceiptOnly: true, Kind: RealtimeKind.MessageChanged, ChatId: not null, Ids: not null };

    /// <summary>The conversations an event names, as their own ids: a chat event's ids, and the event's conversation. A message event's ids are messages.</summary>
    public static IEnumerable<string> Names(RealtimeEvent change) =>
        (change.Kind is RealtimeKind.ChatChanged or RealtimeKind.ChatDeleted ? change.Ids ?? [] : []).Concat(change.ChatId is null ? [] : [change.ChatId]);

    // Receipts change who has read rows a conversation already holds, not what it holds. A copy kept here of a conversation
    // not open takes the rows they name again from the service's own copy — Instagram answers from memory — instead of
    // being dropped, since dropped, its next opening read the newest page again, which for Instagram is a request. A row the
    // service cannot give drops the kept history as before, and one changed meanwhile, by a later batch, is left as it is.
    // A receipt for a conversation a window shows is that window's, but one whose window closed (or moved to another conversation) while another receipt
    // was looked up is in no window the batch then goes to: the pass takes its windows after this half (SyncViewModel). Its copy takes the receipt here,
    // once the others are done, or reopening drew the old receipt as current until the next update (2026-11-29). Returns those still shown.
    private async Task<List<(RealtimeEvent Change, string Kept)>> KeepReceiptsAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, CancellationToken token)
    {
        var shown = new List<(RealtimeEvent Change, string Kept)>();
        foreach (var change in events.Where(IsReceipt))
            foreach (var kept in new[] { change.ChatId!, merges?.DisplayId(change.ChatId!) ?? change.ChatId! }.Distinct(StringComparer.Ordinal))
            {
                if (cache.IsShowing(kept)) shown.Add((change, kept));
                else await KeepReceiptAsync(lookup, change, kept, token);
            }
        await KeepClosedReceiptsAsync(lookup, shown, token);
        return shown;
    }

    private async Task KeepClosedReceiptsAsync(IMessageSender lookup, List<(RealtimeEvent Change, string Kept)> shown, CancellationToken token)
    {
        while (shown.FindIndex(item => !cache.IsShowing(item.Kept)) is var closed and >= 0)
        {
            var (change, kept) = shown[closed];
            shown.RemoveAt(closed);
            await KeepReceiptAsync(lookup, change, kept, token);
        }
    }

    private async Task KeepReceiptAsync(IMessageSender lookup, RealtimeEvent change, string kept, CancellationToken token)
    {
        var chat = change.ChatId!;
        if (cache.IsShowing(kept) || cache.Peek(kept) is not { } snapshot) return;
        var rows = snapshot.Messages.ToArray();
        var changed = false;
        try
        {
            foreach (var messageId in change.Ids!)
            {
                var index = Array.FindIndex(rows, m => m.ChatId == chat && m.Id == messageId);
                if (index < 0) continue;
                // Memory holding only part of it keeps the row as it was.
                if (await CopyAsync(lookup, chat, messageId, token) is not { } message) continue;
                if (message.ChatId != chat || message.Id != messageId) throw new InvalidDataException("A different message came back.");
                rows[index] = WithCard(rows[index], message); changed = true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { cache.Remove(kept); return; }
        if (changed) cache.Replace(snapshot, snapshot with { Messages = rows });
    }

    // A merged conversation that is not open takes the messages its members' events name, from each service's own copy,
    // into the rows it keeps, so opening it again draws what is there now at once instead of its older saved copy. A row
    // it cannot have leaves it to be read whole on opening, as before. A merge opened meanwhile is brought up to date by its
    // view, and a copy changed meanwhile is left as it is (ConversationCache.Replace).
    private async Task KeepMergesAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, CancellationToken token)
    {
        if (merges is null) return;
        foreach (var named in events.Where(e => e.Kind is RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted && !e.ReceiptOnly &&
            e.ChatId is not null && e.Ids is { Count: > 0 }).GroupBy(e => merges.DisplayId(e.ChatId!)))
        {
            var display = named.Key;
            if (!MergedConversations.IsMerged(display) || cache.IsShowing(display)) continue;
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            // One keeper at a time for this conversation (ConversationCache.KeepingAsync): Instagram's catch-up writing the same
            // saved copy meanwhile lost its rows to this write, or this one's to it.
            using var turn = await cache.KeepingAsync(display, token);
            var snapshot = cache.Peek(display);
            var fromSaved = snapshot is null;
            if (fromSaved)
            {
                // Not opened since launch, or made room for others: its saved copy is what opening would draw first, so that
                // is the copy to bring up to date (2026-10-01: texts that came while it was closed appeared only after the
                // read, 3.9 s, with a 749 px jump). One without the members it has now opens as it always did.
                try { snapshot = await cache.ReadSavedAsync(display); }
                catch (Exception ex) when (ex is not OperationCanceledException) { snapshot = null; }
                if (snapshot is null || merges.AddedSince(display, snapshot.Chat.MemberChatIds) || cache.IsShowing(display) || cache.Peek(display) is not null) continue;
            }
            var rows = snapshot!.Messages.ToDictionary(MessageIdentity.Key);
            int changed = 0, left = 0;
            var added = false;
            try
            {
                foreach (var change in named)
                    foreach (var messageId in change.Ids!)
                    {
                        var key = MessageIdentity.Key(change.ChatId!, messageId);
                        if (change.Kind == RealtimeKind.MessageDeleted) { if (rows.Remove(key)) changed++; continue; }
                        if (await CopyAsync(lookup, change.ChatId!, messageId, token) is not { } message) { left++; continue; }
                        if (message.ChatId != change.ChatId || message.Id != messageId) throw new InvalidDataException("A different message came back.");
                        // A reaction or an edit to a message older than everything kept would sit above a gap: left to the read.
                        if (!rows.TryGetValue(key, out var before) && KeptHistory.BeforeHeld(snapshot, message)) { left++; continue; }
                        added |= before is null;
                        rows[key] = WithCard(before, message); changed++;
                    }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                if (!fromSaved) cache.Remove(display);
                log?.Invoke($"history merged kept outcome=dropped from={(fromSaved ? "saved" : "memory")}");
                continue;
            }
            // A new row says nothing of messages no event named before it (HistorySnapshot.KeptAfter).
            var ordered = rows.Values.OrderBy(m => m.Timestamp).ThenBy(m => m.SortKey, StringComparer.Ordinal)
                .ThenBy(MessageIdentity.Key, StringComparer.Ordinal).TakeLast(ConversationCache.MaxMessages).ToArray();
            var updated = snapshot with { Messages = ordered, NeedsRead = true, KeptAfter = added ? KeptHistory.ReadThrough(snapshot) : snapshot.KeptAfter };
            bool kept;
            if (!fromSaved) kept = cache.Replace(snapshot, updated);
            // Opened while its messages were being looked up: that copy stands.
            else if (kept = !cache.IsShowing(display) && cache.Peek(display) is null) cache.Put(updated);
            // Written back too, so the first opening after a restart starts from what had arrived before it.
            if (kept) await cache.SaveAsync(updated, keepPlace: true);
            log?.Invoke($"history merged kept outcome={(kept ? "updated" : "superseded")} from={(fromSaved ? "saved" : "memory")} " +
                $"changed={changed} left={left} rows={rows.Count} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds}");
        }
    }

    // A conversation of its own that is not open takes the messages a batch names into the copy kept of it: the one in
    // memory, marked to be read when it opens, or else its saved copy on disk. Only what a service holds in memory, and
    // whole (IMessagePeek.PeekWholeAsync): no request, and never the list's words for an Instagram photo. Before, any event
    // naming it dropped its copy and the saved copy was never touched while it was closed, so a message that came meanwhile
    // slid in a second after the click, behind the read: an Instagram read is about 600 ms, and Google Voice reads on every
    // opening. One that cannot be had whole is left to that read, as before. A conversation in a merge is drawn only as
    // part of it.
    private async Task KeepSinglesAsync(IMessageSender lookup, IReadOnlyList<RealtimeEvent> events, CancellationToken token)
    {
        if ((peek ?? lookup as IMessagePeek) is not { } memory) return;
        int chats = 0, updated = 0, unchanged = 0, superseded = 0, saved = 0, changed = 0, missing = 0, deferred = 0, lookups = 0, fromDisk = 0;
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var named in events.Where(e => e.Kind is RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted && !e.ReceiptOnly &&
            e.ChatId is not null && e.Ids is { Count: > 0 }).GroupBy(e => e.ChatId!, StringComparer.Ordinal))
        {
            var chatId = named.Key;
            if (cache.IsShowing(chatId) || MergedConversations.IsMerged(chatId) || merges is not null && merges.DisplayId(chatId) != chatId) continue;
            var wanted = named.SelectMany(e => e.Ids!.Select(id => (chatId, id, e.Kind == RealtimeKind.MessageDeleted))).Distinct().ToArray();
            var asks = wanted.Count(item => !item.Item3);
            var onDisk = cache.Peek(chatId) is null;
            if (chats >= ChatsPerBatch || lookups + asks > LookupsPerBatch || onDisk && fromDisk >= SavedPerBatch) { deferred++; continue; }
            if (onDisk) fromDisk++;
            lookups += asks;
            chats++;
            KeptHistory.Result result;
            try
            {
                result = await KeptHistory.KeepAsync(cache, chatId, () => !cache.IsShowing(chatId),
                    copy => KeptHistory.BringInAsync(copy, wanted, memory, token, KeepCards));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { superseded++; continue; }
            if (result.From == "saved" && result.Outcome != "none") saved++;
            switch (result.Outcome)
            {
                case "updated": updated++; break;
                case "superseded": superseded++; break;
                case "unchanged": unchanged++; break;
            }
            changed += result.Changed; missing += result.Missing;
        }
        if (chats + deferred == 0) return;
        // Counts and a time only: how many closed conversations a batch kept current, from memory or their saved copy, and
        // how many of the messages it named no service could give whole.
        log?.Invoke($"history kept singles chats={chats} updated={updated} unchanged={unchanged} superseded={superseded} " +
            $"from_saved={saved} changed={changed} missing={missing} deferred={deferred} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds}");
    }

    // A message for a kept copy: memory's whole copy when there is one, else the service's own resolve, as before — unless
    // memory holds only part of it (an Instagram glimpse of a photo or a share in a conversation not read this session),
    // which the resolve would hand back as it is and a reel would be drawn with no picture. That one is left to the
    // opening's read: null.
    private async Task<ChatMessage?> CopyAsync(IMessageSender lookup, string chatId, string messageId, CancellationToken token)
    {
        if ((peek ?? lookup as IMessagePeek) is { } memory)
        {
            if (await memory.PeekWholeAsync(chatId, messageId, token) is { } whole && whole.ChatId == chatId && whole.Id == messageId) return whole;
            // Only a service that holds copies in part (Instagram) answers "part" this way; Messenger misses a whole copy when its
            // pipe is merely busy, and its own resolve, below, is its helper's store as well.
            if (memory.HoldsPartialCopies(chatId) && await memory.PeekAsync(chatId, messageId, token) is not null) return null;
        }
        return await lookup.ResolveMessageAsync(chatId, messageId, token);
    }

    private ChatMessage WithCard(ChatMessage? before, ChatMessage after) => KeepCards ? HistoryMerge.KeepCard(before, after) : after;
}
