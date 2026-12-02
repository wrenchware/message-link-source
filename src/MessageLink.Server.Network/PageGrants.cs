using System.Security.Cryptography;
using System.Text;

namespace MessageLink.Server.Network;

/// <summary>
/// How one kind of the page's grants lives: for how long (from when it was given, or with <see cref="Sliding"/> from
/// its last use), and how many may be held at once (one more pushes out the oldest, so a capacity of one is a slot each
/// new grant replaces).
/// </summary>
internal readonly record struct GrantRules(TimeSpan Lifetime, int Capacity, bool Sliding = false);

/// <summary>
/// A grant taken by <see cref="PageGrants{T}.TryTake"/>, so a step that could not finish may put it back: its value,
/// and what the store knows it by (never the token).
/// </summary>
internal sealed class Grant<T>
{
    internal Grant(byte[] digest, string? session, T value, DateTimeOffset at, long order) { Digest = digest; Session = session; Value = value; At = at; Order = order; }
    internal byte[] Digest { get; }
    internal string? Session { get; }
    public T Value { get; }
    internal DateTimeOffset At { get; }
    internal long Order { get; }
}

/// <summary>
/// The page's short-lived grants of one kind (a sign-in view's pass, a phone's New code, the setup's half-finished
/// password, a restore's chosen backup, a file server's sign-in): each held in memory under a random token the browser
/// carries, for the session that was given it alone, until its lifetime ends.
/// <para>
/// The token is 32 random bytes as hex (<see cref="TokenLength"/>); only its SHA-256 is kept, compared with every held
/// one in fixed time, as is the session. A grant past its lifetime is never handed out: it is forgotten on the next
/// call, and by a sweep every <see cref="SweepEvery"/> while any is held, so a password in one is not kept for as long
/// as the server runs. <c>dropped</c> hears of every grant forgotten that way, pushed out, replaced, dropped or
/// disposed of (never one taken, which its taker now owns), outside the store's lock.
/// </para>
/// </summary>
internal sealed class PageGrants<T> : IDisposable
{
    /// <summary>A token's length: 32 random bytes, as lowercase hex.</summary>
    public const int TokenLength = 64;

    /// <summary>How often the sweep looks while a grant is held: one is gone within this of its lifetime even if
    /// nothing asks.</summary>
    public static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(10);

    private sealed record Entry(byte[] Digest, string? Session, T Value, DateTimeOffset At, long Order);

    private readonly TimeProvider time;
    private readonly GrantRules rules;
    private readonly Action<T>? dropped;
    private readonly object gate = new();
    // In the order given. Few (a capacity of at most a few dozen), so each lookup compares every one.
    private readonly List<Entry> held = [];
    private long issued;
    private ITimer? sweep;
    private bool disposed;

    public PageGrants(TimeProvider time, GrantRules rules, Action<T>? dropped = null)
    {
        if (rules.Lifetime <= TimeSpan.Zero || rules.Capacity < 1) throw new ArgumentOutOfRangeException(nameof(rules));
        this.time = time; this.rules = rules; this.dropped = dropped;
    }

    /// <summary>How many are held now, expired ones not counted.</summary>
    public int Count
    {
        get
        {
            List<T>? gone;
            int count;
            lock (gate) { gone = SweepLocked(); count = held.Count; }
            Tell(gone);
            return count;
        }
    }

    /// <summary>A new grant of <paramref name="value"/> for <paramref name="session"/> (null for a browser not signed
    /// in yet, as at setup); its token.</summary>
    public string Issue(T value, string? session)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(TokenLength / 2));
        List<T>? gone;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            gone = SweepLocked();
            while (held.Count >= rules.Capacity)
            {
                (gone ??= []).Add(held[0].Value);
                held.RemoveAt(0);
            }
            held.Add(new(Digest(token), session, value, time.GetUtcNow(), ++issued));
            StartSweepLocked();
        }
        Tell(gone);
        return token;
    }

    /// <summary>The grant under <paramref name="token"/> when it is <paramref name="session"/>'s and still lives; a
    /// sliding one lives on from now. It stays held.</summary>
    public bool TryUse(string? token, string? session, out T value) => Look(token, session, touch: rules.Sliding, out value);

    /// <summary>The same as <see cref="TryUse"/>, but a look only: a sliding grant's lifetime runs on as it was
    /// (filling in a form again isn't using what it holds).</summary>
    public bool TryPeek(string? token, string? session, out T value) => Look(token, session, touch: false, out value);

    /// <summary>
    /// Spends the grant under <paramref name="token"/>: it is gone whatever the answer, so a token is asked of once
    /// (another session's or a late one is spent too). The grant when it was <paramref name="session"/>'s and still
    /// lived.
    /// </summary>
    public bool TryTake(string? token, string? session, out Grant<T> grant)
    {
        List<T>? gone;
        grant = null!;
        lock (gate)
        {
            // Expired ones go in the sweep, so a held one found here still lives.
            gone = SweepLocked();
            if (Find(token) is { } at)
            {
                var entry = held[at];
                held.RemoveAt(at);
                if (SameSession(entry.Session, session)) grant = new(entry.Digest, entry.Session, entry.Value, entry.At, entry.Order);
                else (gone ??= []).Add(entry.Value);
            }
        }
        Tell(gone);
        return grant is not null;
    }

    /// <summary>
    /// A grant taken and not used up (its step failed) held again as it was, unless another was given since or its
    /// lifetime ran out: then false, and the caller still owns it.
    /// </summary>
    public bool PutBack(Grant<T> grant)
    {
        List<T>? gone;
        bool back;
        lock (gate)
        {
            gone = SweepLocked();
            back = !disposed && grant.Order == issued && held.Count < rules.Capacity && Lives(grant.At, time.GetUtcNow());
            if (back)
            {
                held.Add(new(grant.Digest, grant.Session, grant.Value, grant.At, grant.Order));
                StartSweepLocked();
            }
        }
        Tell(gone);
        return back;
    }

    /// <summary>Changes the grant under <paramref name="token"/> in place (a file server that refused its password
    /// keeps only its name); its lifetime is unchanged.</summary>
    public void Change(string token, Func<T, T> change)
    {
        lock (gate)
            if (Find(token) is { } at) held[at] = held[at] with { Value = change(held[at].Value) };
    }

    /// <summary>Forgets the grant under <paramref name="token"/>, if held.</summary>
    public void Drop(string token)
    {
        Entry? entry = null;
        lock (gate)
            if (Find(token) is { } at)
            {
                entry = held[at];
                held.RemoveAt(at);
            }
        if (entry is not null) dropped?.Invoke(entry.Value);
    }

    /// <summary>Forgets every grant (the step they were for ended for everyone).</summary>
    public void Clear() => Tell(Empty(dispose: false));

    /// <summary>Forgets every grant, telling <c>dropped</c> of each, and takes no more.</summary>
    public void Dispose() => Tell(Empty(dispose: true));

    private List<T> Empty(bool dispose)
    {
        lock (gate)
        {
            var gone = held.Select(entry => entry.Value).ToList();
            held.Clear();
            StopSweepLocked();
            disposed |= dispose;
            return gone;
        }
    }

    private bool Look(string? token, string? session, bool touch, out T value)
    {
        List<T>? gone;
        var found = false;
        value = default!;
        lock (gate)
        {
            gone = SweepLocked();
            if (Find(token) is { } at && SameSession(held[at].Session, session))
            {
                if (touch) held[at] = held[at] with { At = time.GetUtcNow() };
                value = held[at].Value;
                found = true;
            }
        }
        Tell(gone);
        return found;
    }

    // Under the gate: where the token's grant is, comparing its digest with every held one in fixed time.
    private int? Find(string? token)
    {
        if (token is not { Length: TokenLength }) return null;
        var digest = Digest(token);
        int? at = null;
        for (var i = 0; i < held.Count; i++)
            if (CryptographicOperations.FixedTimeEquals(held[i].Digest, digest)) at = i;
        return at;
    }

    private List<T>? SweepNow()
    {
        lock (gate) return SweepLocked();
    }

    // Under the gate: forgets every grant past its lifetime, and stops the sweep when none is left.
    private List<T>? SweepLocked()
    {
        var now = time.GetUtcNow();
        List<T>? gone = null;
        for (var i = held.Count - 1; i >= 0; i--)
            if (!Lives(held[i].At, now))
            {
                (gone ??= []).Insert(0, held[i].Value);
                held.RemoveAt(i);
            }
        if (held.Count == 0) StopSweepLocked();
        return gone;
    }

    private void StartSweepLocked() => sweep ??= time.CreateTimer(_ => Tell(SweepNow()), null, SweepEvery, SweepEvery);

    private void StopSweepLocked()
    {
        sweep?.Dispose();
        sweep = null;
    }

    private bool Lives(DateTimeOffset at, DateTimeOffset now) => now - at < rules.Lifetime;

    private static bool SameSession(string? kept, string? presented) =>
        kept is null ? presented is null
        : presented is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(kept), Encoding.ASCII.GetBytes(presented));

    private static byte[] Digest(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    private void Tell(List<T>? gone)
    {
        if (gone is null || dropped is null) return;
        foreach (var value in gone) dropped(value);
    }
}
