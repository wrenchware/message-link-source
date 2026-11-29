using MessageLink.Core.Services;

namespace MessageLink.Server.Backup;

// Sealed: the staged file holds the target's bytes sealed with the server's key (a secret staged on the data volume, the certificate's key and the Firebase key), unsealed
// as it is put in place.
internal sealed record RestoreMove(string From, string To, bool Store, bool Sealed = false);
internal sealed record RestoreCommit(int Version, List<RestoreMove> Moves, List<string> Deletes, RestoreOutcome Outcome);

/// <summary>
/// A restore being built (<see cref="ServerRestore"/>): every new file goes into the staged folder, each sealed with this server's protector, and is listed with
/// the place it moves to; nothing outside the staged folder is touched until the list is committed. Each store's backup part stages its own files through this and
/// adds what it restored to the counts the outcome reports.
/// </summary>
internal sealed class RestoreStaging(IStateProtector protector, string folder, DateTimeOffset now)
{
    private readonly List<RestoreMove> moves = [];
    private readonly List<string> deletes = [];

    public IStateProtector Protector => protector;
    public DateTimeOffset Now => now;
    public int Rows { get; set; }
    public int Messages { get; set; }
    public int Held { get; set; }
    public int MessengerPages { get; set; }

    /// <summary>Where the new file for <paramref name="final"/> is written. <paramref name="store"/>: a SQLite store, whose old logs go once it is in place, and which
    /// is emptied instead when nothing was written for it. <paramref name="unsealInPlace"/>: the staged bytes are sealed and the target is their plain text.</summary>
    public string Stage(string final, bool store = false, bool unsealInPlace = false)
    {
        var at = Path.Combine(folder, moves.Count.ToString("D3", System.Globalization.CultureInfo.InvariantCulture) + "-" + Path.GetFileName(final));
        moves.Add(new(at, final, store, unsealInPlace));
        return at;
    }

    public byte[] Seal(byte[] plain) => protector.ProtectAsync(plain).GetAwaiter().GetResult();

    /// <summary>A small file staged whole, as it will be.</summary>
    public Task PutAsync(string final, byte[] bytes) => ServerRestore.WritePrivateAsync(Stage(final), bytes);

    /// <summary>A small file staged sealed: kept sealed in place, or unsealed only as it is moved there (<paramref name="unsealInPlace"/>).</summary>
    public Task PutSealedAsync(string final, byte[] plain, bool unsealInPlace = false) => ServerRestore.WritePrivateAsync(Stage(final, unsealInPlace: unsealInPlace), Seal(plain));

    /// <summary>A file or folder the restore removes, for one the backup had nothing for.</summary>
    public void Delete(string final) => deletes.Add(final);

    public RestoreCommit Commit(RestoreOutcome outcome) => new(1, [.. moves], [.. deletes], outcome);
}
