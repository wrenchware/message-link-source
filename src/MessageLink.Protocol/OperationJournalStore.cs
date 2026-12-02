using System.Runtime.InteropServices;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

/// <summary>Where an <see cref="OperationJournal"/> keeps itself between runs: one blob, replaced whole. The blob is
/// plain here; a store protects it.</summary>
public interface IOperationJournalStore
{
    /// <summary>What was last written, or null when nothing was. Throws when something is there that cannot be
    /// read.</summary>
    Task<byte[]?> ReadAsync();

    /// <summary>Replaces what is stored, all or nothing: a crash leaves the old blob or the new, never a mix.</summary>
    Task WriteAsync(byte[] value);
}

/// <summary>
/// The journal's file, protected as a whole through <see cref="IStateProtector"/> (DPAPI on Windows, a key file on the
/// server). A write goes to a temporary file beside it and is moved over the old one, as the app's other protected
/// stores do, so a power cut leaves one or the other.
/// </summary>
public sealed class ProtectedFileJournalStore(string path, IStateProtector protector) : IOperationJournalStore
{
    public async Task<byte[]?> ReadAsync()
    {
        if (!File.Exists(path)) return null;
        return await protector.UnprotectAsync(await File.ReadAllBytesAsync(path).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task WriteAsync(byte[] value)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
        var temporary = path + ".tmp";
        var bytes = await protector.ProtectAsync(value).ConfigureAwait(false);
        // On the disk before it replaces the old one: a power cut after the move must not bring back an older blob,
        // which a scheduled send's restart would read as a start that never happened.
        await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
        {
            await file.WriteAsync(bytes).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
        DurableMove(temporary, path);
    }

    // The move on the disk too before the write returns, not only the bytes: a journal start is written before its
    // service is asked, and a power cut that undid the move after the ask would hand a restart the older blob.
    private static void DurableMove(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileEx(Extended(from), Extended(to), MoveFileReplaceExisting | MoveFileWriteThrough)) throw new IOException("The journal could not be moved into place.", Marshal.GetHRForLastWin32Error());
            return;
        }
        File.Move(from, to, true);
        if (!OperatingSystem.IsLinux()) return;
        // The folder, which holds the move, as the restore's staging syncs its folders (RestoreStaging.Folder): best
        // effort where a file system can't sync a folder (a FUSE share may refuse it), as the bytes themselves are on
        // the disk; an I/O error is a write that may not have happened, and fails it.
        int synced;
        try
        {
            var handle = open(Path.GetDirectoryName(Path.GetFullPath(to))!, 0);
            if (handle < 0) return;
            try { synced = fsync(handle) == 0 ? 0 : Marshal.GetLastPInvokeError(); }
            finally { _ = close(handle); }
        }
        catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException) { return; }
        if (synced == InputOutputError) throw new IOException("The journal's folder could not be written to the disk.");
    }

    private const int InputOutputError = 5;

    // The native call takes no path longer than MAX_PATH unless it is written as an extended one, as .NET's own move
    // writes it.
    private static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private const uint MoveFileReplaceExisting = 0x1, MoveFileWriteThrough = 0x8;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
    private static extern bool MoveFileEx(string existing, string replacement, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int handle);
    [DllImport("libc", SetLastError = true)] private static extern int close(int handle);
}
