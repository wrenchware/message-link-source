namespace MessageLink.Presentation.Services;

/// <summary>
/// Which messages a provider's helper has handed out in its current session, as far as this app has seen it: a page it
/// read, a message that came live, a conversation a catch-up read. The Instagram, Google Messages and Messenger helpers
/// resolve a picture's id only once its message has been handed out that way, and answer "unavailable" for anything
/// else, so the same answer means "not yet" before and "gone" after. Live evidence 2026-10-02: a reel card in the
/// conversation opened at launch asked while Instagram was still reconnecting, was told "unavailable" in 32 ms, and its
/// picture stayed hidden for the whole session; a gallery's sixty-six older pictures were all "unavailable" in 1-2 ms.
/// A picture is only called gone when its own message had been named here before its read began
/// (<see cref="NamedBefore"/>). Thread-safe; <see cref="Arrived"/> is raised on whichever thread named the messages.
/// </summary>
public static class MediaNews
{
    // Enough for a long session's arrivals and every page read in it; the oldest names go first.
    private const int Limit = 4096;
    private static readonly object gate = new();
    private static readonly Dictionary<string, long> named = new(StringComparer.Ordinal);
    private static readonly Queue<string> order = new();
    private static long sequence;

    /// <summary>A conversation's messages were handed out: the conversation and the messages' ids, or null for a read
    /// of the conversation that did not say which messages it held.</summary>
    public static event Action<string, IReadOnlyList<string>?>? Arrived;

    /// <summary>Taken when a picture's read begins, and given back to <see cref="NamedBefore"/> when it fails.</summary>
    public static long Sequence { get { lock (gate) return sequence; } }

    public static void Read(string chatId, IEnumerable<string>? messageIds)
    {
        if (string.IsNullOrEmpty(chatId)) return;
        var ids = messageIds?.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray();
        lock (gate)
        {
            sequence++;
            foreach (var id in ids ?? [])
            {
                var key = Key(chatId, id);
                if (!named.ContainsKey(key)) order.Enqueue(key);
                named[key] = sequence;
            }
            while (named.Count > Limit && order.TryDequeue(out var oldest)) named.Remove(oldest);
        }
        Arrived?.Invoke(chatId, ids);
        Deliver(chatId, ids);
    }

    /// <summary>Whether any of these messages had been handed out by the time a read that took <paramref name="before"/>
    /// began. A name that came while the read was under way does not count: the helper may have answered first.</summary>
    public static bool NamedBefore(string chatId, IEnumerable<string> messageIds, long before)
    {
        lock (gate)
            return messageIds.Any(id => named.TryGetValue(Key(chatId, id), out var at) && at <= before);
    }

    /// <summary>A helper that connected again knows nothing it was told before: what it handed out under these
    /// conversations (all of them for null) no longer counts.</summary>
    public static void Forget(string? chatPrefix = null)
    {
        lock (gate)
        {
            sequence++;
            if (string.IsNullOrEmpty(chatPrefix)) { named.Clear(); order.Clear(); return; }
            foreach (var key in named.Keys.Where(key => key.StartsWith(chatPrefix, StringComparison.Ordinal)).ToArray()) named.Remove(key);
            var kept = order.Where(named.ContainsKey).ToArray();
            order.Clear();
            foreach (var key in kept) order.Enqueue(key);
        }
    }

    /// <summary>How many messages are remembered as handed out; for the offline checks.</summary>
    public static int Count { get { lock (gate) return named.Count; } }

    // Listeners held weakly, each with the context it listened from: a tile that is never drawn again is not kept alive by a
    // list of tiles it once was in, and hears each arrival on its own (interface) thread.
    private static readonly List<(WeakReference<IMediaNewsListener> Listener, SynchronizationContext? Context)> listeners = [];

    /// <summary>Hears each arrival, posted to the context this is called from (inline when there is none). Holds the listener
    /// weakly.</summary>
    public static void Listen(IMediaNewsListener listener) => Listen(listener, SynchronizationContext.Current);

    /// <summary>Hears each arrival, posted to <paramref name="context"/> (inline when null). Holds the listener weakly.</summary>
    public static void Listen(IMediaNewsListener listener, SynchronizationContext? context)
    {
        lock (listeners)
        {
            listeners.RemoveAll(entry => !entry.Listener.TryGetTarget(out _));
            listeners.Add((new(listener), context));
        }
    }

    public static void Unlisten(IMediaNewsListener listener)
    {
        lock (listeners) listeners.RemoveAll(entry => !entry.Listener.TryGetTarget(out var held) || ReferenceEquals(held, listener));
    }

    /// <summary>How many listeners are still alive; for the offline checks.</summary>
    public static int Listeners
    {
        get { lock (listeners) return listeners.Count(entry => entry.Listener.TryGetTarget(out _)); }
    }

    private static void Deliver(string chatId, IReadOnlyList<string>? ids)
    {
        List<(IMediaNewsListener Listener, SynchronizationContext? Context)> heard = [];
        lock (listeners)
        {
            listeners.RemoveAll(entry => !entry.Listener.TryGetTarget(out _));
            foreach (var entry in listeners) if (entry.Listener.TryGetTarget(out var listener)) heard.Add((listener, entry.Context));
        }
        foreach (var (listener, context) in heard)
            if (context is null) listener.Heard(chatId, ids);
            else context.Post(_ => listener.Heard(chatId, ids), null);
    }

    private static string Key(string chat, string message) => chat + "\n" + message;
}

/// <summary>Something that hears when a conversation's messages are handed out (<see cref="MediaNews.Listen"/>).</summary>
public interface IMediaNewsListener
{
    void Heard(string chatId, IReadOnlyList<string>? messageIds);
}
