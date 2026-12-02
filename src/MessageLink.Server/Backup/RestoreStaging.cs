using System.Runtime.InteropServices;
using MessageLink.Core.Services;

namespace MessageLink.Server.Backup;

// Sealed: the staged file holds the target's bytes sealed with the server's key (a secret staged on the data volume,
// the certificate's key and the Firebase key), unsealed as it is put in place. Digest: the SHA-256 of what the place
// holds once moved (the plain text of a sealed one), base64; null in a list an earlier build wrote.
internal sealed record RestoreMove(string From, string To, bool Store, bool Sealed = false, string? Digest = null);
internal sealed record RestoreCommit(int Version, List<RestoreMove> Moves, List<string> Deletes, RestoreOutcome Outcome);

/// <summary>
/// A restore being built (<see cref="ServerRestore"/>): every new file goes into a staged folder, each sealed with this
/// server's protector, and is listed with the place it moves to; nothing outside the staged folders is touched until
/// the list is committed. Each store's backup part stages its own files through this and adds what it restored to the
/// counts the outcome reports.
/// </summary>
/// <remarks>
/// A file is staged on the disk it moves to (<see cref="Folders"/>): a Linux server's keys are a volume of their own,
/// and a move between two disks is a copy and a delete, which a power cut can leave with the copy unwritten and the
/// staged file gone. On one disk a move is a rename, so the file is in one place or the other.
/// </remarks>
internal sealed class RestoreStaging(IStateProtector protector, ServerBackupPaths paths, DateTimeOffset now)
{
    private readonly List<RestoreMove> moves = [];
    private readonly List<string> deletes = [];

    /// <summary>Where a restore stages its files: the data folder's <c>Restore/staged</c>, and a keys folder of its
    /// own's <c>restore-staged</c>.</summary>
    public static IReadOnlyList<string> Folders(ServerBackupPaths paths) =>
        KeysApart(paths) ? [DataFolder(paths), KeysFolder(paths)] : [DataFolder(paths)];

    private static string DataFolder(ServerBackupPaths paths) => Path.Combine(paths.Restore, "staged");
    private static string KeysFolder(ServerBackupPaths paths) => Path.Combine(paths.Keys, "restore-staged");
    private static bool KeysApart(ServerBackupPaths paths) => !Inside(paths.Keys, paths.Data);

    private static bool Inside(string path, string folder) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public IStateProtector Protector => protector;
    public DateTimeOffset Now => now;
    public int Rows { get; set; }
    public int Messages { get; set; }
    public int Held { get; set; }
    public int MessengerPages { get; set; }

    /// <summary>Where the new file for <paramref name="final"/> is written. <paramref name="store"/>: a SQLite store,
    /// whose old logs go once it is in place, and which is emptied instead when nothing was written for it.
    /// <paramref name="unsealInPlace"/>: the staged bytes are sealed and the target is their plain text.</summary>
    public string Stage(string final, bool store = false, bool unsealInPlace = false)
    {
        var folder = KeysApart(paths) && Inside(final, paths.Keys) ? KeysFolder(paths) : DataFolder(paths);
        var at = Path.Combine(folder, moves.Count.ToString("D3", System.Globalization.CultureInfo.InvariantCulture) + "-" + Path.GetFileName(final));
        moves.Add(new(at, final, store, unsealInPlace));
        return at;
    }

    public byte[] Seal(byte[] plain) => protector.ProtectAsync(plain).GetAwaiter().GetResult();

    /// <summary>A small file staged whole, as it will be.</summary>
    public Task PutAsync(string final, byte[] bytes) => ServerRestore.WritePrivateAsync(Stage(final), bytes);

    /// <summary>A small file staged sealed: kept sealed in place, or unsealed only as it is moved there
    /// (<paramref name="unsealInPlace"/>).</summary>
    public Task PutSealedAsync(string final, byte[] plain, bool unsealInPlace = false) => ServerRestore.WritePrivateAsync(Stage(final, unsealInPlace: unsealInPlace), Seal(plain));

    /// <summary>A file or folder the restore removes, for one the backup had nothing for.</summary>
    public void Delete(string final) => deletes.Add(final);

    public RestoreCommit Commit(RestoreOutcome outcome) => new(1, [.. moves], [.. deletes], outcome);
}

/// <summary>
/// Puts what was written on the disk itself, before the step that depends on it: a file's bytes, and a folder's own
/// entries (a file made, renamed or deleted in it).
/// </summary>
/// <remarks>
/// A folder is flushed on Linux alone: there a rename reaches the disk only with its folder, while NTFS journals its
/// own entries in order and .NET opens no handle on a folder on Windows. A folder that can't be flushed (a file system
/// that refuses it) is left to the file system's own order: a restore is never failed for it, and a file lost that way
/// is still found and restored again.
/// </remarks>
internal static class DiskFlush
{
    public static void File(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        file.Flush(flushToDisk: true);
    }

    /// <summary>Each folder and every folder above it, each once: a folder made new is itself an entry in its
    /// parent.</summary>
    public static void Folders(IEnumerable<string> folders)
    {
        var flushed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in folders)
            for (var folder = Path.GetFullPath(start); folder is { Length: > 0 } && flushed.Add(folder); folder = Path.GetDirectoryName(folder))
                Folder(folder);
    }

    public static void Folder(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var handle = Open(path, 0);
            if (handle < 0) return;
            try { _ = Sync(handle); }
            finally { _ = Close(handle); }
        }
        catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Sync(int handle);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int handle);
}
