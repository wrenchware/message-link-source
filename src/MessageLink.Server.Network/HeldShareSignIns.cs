using System.Security.Cryptography;
using System.Text;
using MessageLink.Server.Backup;

namespace MessageLink.Server.Network;

/// <summary>
/// A file server's sign-in, typed once on the backup location's Connect (or taken from the share in use), held in memory for the browser that typed it, under a
/// random id, for ten minutes from its last use: the lists' links carry the id, never the sign-in. A refused one keeps only its server and username, to type the
/// password again; one ten minutes unused goes even if its browser never comes back, so a password isn't kept for as long as the server runs.
/// </summary>
internal sealed class HeldShareSignIns(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    // A few at once, each its own browser's or tab's, so connecting on the phone doesn't end a list open on the PC; past that the oldest goes.
    private const int Most = 8;
    // How often the sweep looks: a sign-in is gone within this of its ten minutes.
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(10);

    // Refused: the file server refused it (or couldn't be reached to list), so its password is gone and it only fills in Connect again.
    private sealed record Held(string Id, string? Session, BackupDestination SignIn, DateTimeOffset At, bool Refused);
    private readonly object gate = new();
    private readonly List<Held> held = [];
    // Runs only while one is held. A request already past its lookup keeps the copy it took until it finishes; the service's one-at-a-time hold still paces
    // what it can do with it.
    private ITimer? sweep;

    /// <summary>Holds a sign-in for the browser of <paramref name="session"/>, its share and folder left out; the id its links carry.</summary>
    public string Hold(BackupDestination signIn, string? session)
    {
        var made = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (gate)
        {
            Sweep();
            if (held.Count >= Most) held.RemoveAt(0);
            held.Add(new(made, session, signIn with { Share = "", Subfolder = "", Id = null }, time.GetUtcNow(), false));
            sweep ??= time.CreateTimer(_ => { lock (gate) Sweep(); }, null, SweepEvery, SweepEvery);
        }
        return made;
    }

    /// <summary>The sign-in held for the browser that typed it, its ten minutes starting again; another browser with the id has nothing, nor has a refused one.</summary>
    public BackupDestination? Use(string id, string? session)
    {
        lock (gate)
        {
            if (At(id, session) is not (>= 0 and var at) || held[at].Refused) return null;
            held[at] = held[at] with { At = time.GetUtcNow() };
            return held[at].SignIn;
        }
    }

    /// <summary>What Connect fills in again after a refusal: the server, username and domain, never the password.</summary>
    public BackupDestination? Prefill(string id, string? session)
    {
        lock (gate) return At(id, session) is >= 0 and var at ? held[at].SignIn with { Password = null } : null;
    }

    /// <summary>The file server refused it: its password goes, its server and username stay to fill in Connect.</summary>
    public void Refuse(string id)
    {
        lock (gate)
        {
            var at = held.FindIndex(entry => entry.Id == id);
            if (at >= 0) held[at] = held[at] with { SignIn = held[at].SignIn with { Password = null }, Refused = true };
        }
    }

    /// <summary>Done with: a share chosen with it.</summary>
    public void Drop(string id)
    {
        lock (gate) held.RemoveAll(entry => entry.Id == id);
    }

    // The entry held under an id for this browser, while its lifetime lasts (under gate). Every entry is compared, in constant time.
    private int At(string id, string? session)
    {
        Sweep();
        var at = -1;
        var asked = Encoding.ASCII.GetBytes(id);
        for (var i = 0; i < held.Count; i++)
        {
            var entry = held[i];
            if (session is not null && entry.Session == session && asked.Length == entry.Id.Length && CryptographicOperations.FixedTimeEquals(asked, Encoding.ASCII.GetBytes(entry.Id)))
                at = i;
        }
        return at;
    }

    // Forgets every sign-in past its lifetime (under gate), and stops the sweep when none is left.
    private void Sweep()
    {
        var now = time.GetUtcNow();
        held.RemoveAll(entry => now - entry.At > Lifetime);
        if (held.Count == 0 && sweep is not null)
        {
            sweep.Dispose();
            sweep = null;
        }
    }
}
