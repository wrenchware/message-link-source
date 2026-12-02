using System.Globalization;
using System.Text.Json;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Storage;
using static MessageLink.Server.HistoryParts;

namespace MessageLink.Server;

/// <summary>
/// The conversations a connected service keeps saying it doesn't have, and when one is forgotten for it: refused
/// (<see cref="NoSuchChatException"/>, never an outage or a failed lookup) on at least <see cref="Days"/> separate UTC
/// days, the first at least <see cref="Span"/> days before, with no lookup answered since the first. Counting days
/// rather than lookups keeps a burst of restarts or reconnects from counting five times; asking for both keeps a
/// two-week outage, or five refusals in an hour, from forgetting anything. A lookup the service answers, or the
/// conversation in a list the service read, clears the record. A page of messages does not: a service may answer one
/// for a conversation it doesn't have with an empty page.
/// </summary>
/// <remarks>
/// A refusal is not taken as a deletion at once: Messenger's helper also refuses a stand-in a pairing renumbered, so
/// time and repetition are the proof. What forgetting does is the history's (<see cref="ConversationHistory"/>):
/// exactly what a deletion the service announces does. The records are a sealed note in the history store, so they
/// outlive the restarts two weeks hold and the file names no conversation; a record stays until its forget has
/// finished, so a stop part-way forgets it again at the next refusal. Logs carry tags, counts and dates only.
/// </remarks>
/// <param name="forget">Forgets the conversation, asking the second argument whether it is still due (no lookup
/// answered since) before each step that can't be taken back; false when it didn't finish.</param>
internal sealed class RefusalLedger(HistoryDatabase db, HistoryTimings timings, Func<string, Func<bool>, Task<bool>> forget, Action<string> log)
{
    public const int Days = 5;
    public const int Span = 14;
    private const string Note = "refusals";

    private sealed record Refusal(DateOnly First, DateOnly Last, int Days);

    private readonly object sync = new();
    // One write at a time, each of the records as they are when it runs, so an older state never lands after a newer
    // one.
    private readonly SemaphoreSlim writes = new(1, 1);
    // Null until read from the store (or for good when it never opens).
    private Dictionary<string, Refusal>? records;
    // Refusals reported and not yet counted, by conversation: an answer behind one must be counted after it.
    private readonly Dictionary<string, int> pending = new(StringComparer.Ordinal);
    // Being forgotten now; an answer meanwhile takes it out, and the forget stops short of what it hasn't done.
    private readonly HashSet<string> forgetting = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task counting = Task.CompletedTask;

    /// <summary>The service as lookups through it count: each refusal toward forgetting the conversation, each answer
    /// clearing its record.</summary>
    public IChatReader Over(IChatReader service) => new Watched(this, service);

    /// <summary>Reads the records, once the store has opened (the history's start). Refusals wait for it.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var read = Parse(await db.ReadNoteAsync(Note, seal: true).ConfigureAwait(false));
            lock (sync) records = read;
        }
        catch (Exception failure) { log($"history refusals failed step=load error={failure.GetType().Name}"); }
        finally { loaded.TrySetResult(); }
    }

    /// <summary>The store never opened: nothing is counted.</summary>
    public void Abandon() => loaded.TrySetResult();

    /// <summary>Every lookup reported so far has been counted and kept, and its conversation forgotten where the rule
    /// held.</summary>
    internal Task Counted { get { lock (sync) return counting; } }

    /// <summary>
    /// The service answered for these conversations. A forget under way stops at once; the record is cleared in turn
    /// with the refusals reported before the answer, so one counted after it can't count toward the rule. Nothing is
    /// queued for a conversation with no record and no refusal waiting, the usual case.
    /// </summary>
    internal void Answered(IEnumerable<string> chatIds)
    {
        List<string>? clear = null;
        lock (sync)
            foreach (var chatId in chatIds)
            {
                forgetting.Remove(chatId);
                if (records is not null && !records.ContainsKey(chatId) && !pending.ContainsKey(chatId)) continue;
                (clear ??= []).Add(chatId);
            }
        if (clear is not null) Behind(() => ClearAsync(clear));
    }

    private async Task ClearAsync(IReadOnlyList<string> chatIds)
    {
        await loaded.Task.ConfigureAwait(false);
        bool cleared;
        lock (sync) cleared = records is not null && chatIds.Count(records.Remove) > 0;
        if (cleared) await SaveAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The connected service said it has no such conversation. Counted behind the lookup, never waited for by it: a
    /// lookup can be made under a lock the forget takes (the list rows'), and before the store has opened. Counted on
    /// the day it was said, however long it waits.
    /// </summary>
    internal void Refused(string chatId)
    {
        var day = DateOnly.FromDateTime(timings.Clock.GetUtcNow().UtcDateTime);
        lock (sync) pending[chatId] = pending.GetValueOrDefault(chatId) + 1;
        Behind(() => RefusedAsync(chatId, day));
    }

    // One after another, in the order the lookups were reported. Each step catches its own failures, so one never stops
    // the next.
    private void Behind(Func<Task> step)
    {
        lock (sync) counting = counting.ContinueWith(_ => step(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task RefusedAsync(string chatId, DateOnly day)
    {
        await loaded.Task.ConfigureAwait(false);
        Refusal now;
        lock (sync)
        {
            if (pending[chatId] == 1) pending.Remove(chatId);
            else pending[chatId]--;
            if (records is null) return;
            var held = records.GetValueOrDefault(chatId);
            // A second refusal the same day (or with the clock set back) adds nothing, unless an earlier forget didn't
            // finish.
            if (held is not null && held.Last >= day && !Due(held, day)) return;
            now = held is null ? new Refusal(day, day, 1) : held.Last >= day ? held : held with { Last = day, Days = held.Days + 1 };
            records[chatId] = now;
            if (Due(now, day)) forgetting.Add(chatId);
        }
        await SaveAsync().ConfigureAwait(false);
        if (!Due(now, day)) return;
        var done = false;
        try { done = await forget(chatId, () => { lock (sync) return forgetting.Contains(chatId); }).ConfigureAwait(false); }
        catch (Exception failure) { log($"history refusals failed step=forget error={failure.GetType().Name}"); }
        lock (sync)
        {
            // An answer meanwhile has taken it out (and clears the record in turn); a forget that didn't finish keeps
            // the record, to be done again.
            if (!forgetting.Remove(chatId) || !done) return;
            records.Remove(chatId);
        }
        log($"history forget refused chat={Tag(chatId)} days={now.Days} first={now.First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        await SaveAsync().ConfigureAwait(false);
    }

    private static bool Due(Refusal refusal, DateOnly day) => refusal.Days >= Days && day.DayNumber - refusal.First.DayNumber >= Span;

    private async Task SaveAsync()
    {
        await writes.WaitAsync().ConfigureAwait(false);
        try
        {
            string text;
            lock (sync) text = JsonSerializer.Serialize(records!.ToDictionary(pair => pair.Key, pair => new[]
            {
                pair.Value.First.ToString("O", CultureInfo.InvariantCulture), pair.Value.Last.ToString("O", CultureInfo.InvariantCulture),
                pair.Value.Days.ToString(CultureInfo.InvariantCulture),
            }));
            await db.WriteNoteAsync(Note, text, seal: true).ConfigureAwait(false);
        }
        catch (Exception failure) { log($"history refusals failed step=save error={failure.GetType().Name}"); }
        finally { writes.Release(); }
    }

    // Kept as { chat: [first, last, days] }. One that can't be read starts over: what it loses is at most two weeks of
    // counting.
    private Dictionary<string, Refusal> Parse(string? text)
    {
        var read = new Dictionary<string, Refusal>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return read;
        try
        {
            foreach (var (chatId, fields) in JsonSerializer.Deserialize<Dictionary<string, string[]>>(text) ?? [])
                read[chatId] = new(DateOnly.ParseExact(fields[0], "O", CultureInfo.InvariantCulture), DateOnly.ParseExact(fields[1], "O", CultureInfo.InvariantCulture),
                    int.Parse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture));
        }
        catch (Exception failure) when (failure is JsonException or FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or NullReferenceException)
        {
            log($"history refusals unreadable error={failure.GetType().Name}");
            read.Clear();
        }
        return read;
    }

    private sealed class Watched(RefusalLedger ledger, IChatReader service) : IChatReader
    {
        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var page = await service.GetChatsAsync(olderThan, cancellationToken).ConfigureAwait(false);
            ledger.Answered(page.Items.Select(row => row.Id));
            return page;
        }

        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            ChatSummary row;
            try { row = await service.GetChatAsync(chatId, cancellationToken).ConfigureAwait(false); }
            catch (NoSuchChatException)
            {
                ledger.Refused(chatId);
                throw;
            }
            ledger.Answered([chatId]);
            return row;
        }

        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            service.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }
}
