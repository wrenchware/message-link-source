using System.Text.Json;
using MessageLink.App.Services.Backup;

namespace MessageLink.Server.Backup;

/// <summary>What reading the latest backup back found.</summary>
internal enum BackupCheckOutcome
{
    Ok,
    /// <summary>It did not decrypt, or holds something no backup has: damaged, or sealed under another password.</summary>
    Unreadable,
    /// <summary>Made by a newer version.</summary>
    Unsupported,
    /// <summary>Made in a format no longer read (#123).</summary>
    Retired,
    /// <summary>No backup of this server is there.</summary>
    Missing,
    /// <summary>A sync service keeps it online only: left there rather than downloaded.</summary>
    OnlineOnly,
    /// <summary>Written before the password was last set, so sealed under the one before: nothing was decrypted.</summary>
    OldPassword,
    /// <summary>Another program holds it (a sync client uploading it, an SMB lock): not checked, never damage.</summary>
    InUse,
    /// <summary>The location could not be reached or opened, so the backup itself was not read.</summary>
    Unavailable,
}

/// <summary>A check's outcome, the file it read and, when it read back, what it holds.</summary>
internal sealed record BackupCheckResult(BackupCheckOutcome Outcome, string? Name = null, int Pages = 0, int Items = 0, long Bytes = 0)
{
    /// <summary>The word the settings keep, the status carries and the log writes.</summary>
    public string Result => Word(Outcome);

    public static string Word(BackupCheckOutcome outcome) => outcome switch
    {
        BackupCheckOutcome.Ok => "ok",
        BackupCheckOutcome.Unreadable => "unreadable",
        BackupCheckOutcome.Unsupported => "unsupported",
        BackupCheckOutcome.Retired => "retired",
        BackupCheckOutcome.Missing => "missing",
        BackupCheckOutcome.OnlineOnly => "online_only",
        BackupCheckOutcome.OldPassword => "old_password",
        BackupCheckOutcome.InUse => "busy",
        BackupCheckOutcome.Unavailable => "unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };
}

/// <summary>
/// Reads the server's latest backup back the way a restore would, restoring nothing: backups go daily into a folder nothing reads again, so one that no longer
/// decrypts would otherwise be found only during a restore. Nothing in the folder is written, and a file a sync service keeps only online is left there rather than
/// downloaded. A file another program holds is in use, never damage.
/// </summary>
internal static class BackupReadBack
{
    // A cloud placeholder: reading it would make the sync service download it.
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000, RecallOnOpen = (FileAttributes)0x40000;

    /// <summary>
    /// Checks <paramref name="lastName"/> when it is still there, otherwise <paramref name="install"/>'s newest backup in <paramref name="folder"/>. When
    /// <paramref name="passwordSetAt"/> is later than the backup, the password saved here is not the one it was sealed under: old password, with nothing decrypted.
    /// <paramref name="attributes"/> reads a file's attributes, where online-only shows (the location's own; a file on Linux never has those flags).
    /// </summary>
    public static BackupCheckResult Run(string folder, string install, string? lastName, string password, Func<string, FileAttributes> attributes, CancellationToken ct,
        DateTimeOffset? passwordSetAt = null)
    {
        ct.ThrowIfCancellationRequested();
        string? path;
        try
        {
            path = BackupFolder.IsOwnBackupName(lastName, install) && Path.Combine(folder, lastName!) is var last && File.Exists(last) ? last : BackupFolder.Newest(folder, install);
        }
        // A folder that is not there, or not readable, has no backup of this server in it that could be checked.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { path = null; }
        if (path is null) return new(BackupCheckOutcome.Missing);
        var name = Path.GetFileName(path);

        long bytes;
        try
        {
            if ((attributes(path) & (FileAttributes.Offline | RecallOnDataAccess | RecallOnOpen)) != 0) return new(BackupCheckOutcome.OnlineOnly, name);
            var info = new FileInfo(path);
            bytes = info.Length;
            // Written after the password changed means sealed under the new one (ServerBackupService moves PasswordSetAt past a backup that read the old password
            // before the change and finished after it).
            if (passwordSetAt is { } changed && new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) < changed) return new(BackupCheckOutcome.OldPassword, name, Bytes: bytes);
        }
        catch (Exception e) when (Failed(e) is { } outcome) { return new(outcome, name); }

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var reader = BackupFile.Open(file, password);
            using var contents = ServerBackupContents.Open(reader);
            contents.Verify(ct);
            return new(BackupCheckOutcome.Ok, name, contents.Manifest.MessengerPageCount, contents.Manifest.Count(ServerBackupArchive.Parts.Shared), bytes);
        }
        catch (BackupFileException failure) { return new(OutcomeOf(failure.Failure), name, Bytes: bytes); }
        catch (Exception e) when (Failed(e) is { } outcome) { return new(outcome, name, Bytes: outcome == BackupCheckOutcome.Unreadable ? bytes : 0); }
    }

    /// <summary>
    /// Runs a check only when nothing else holds <paramref name="running"/>: a check never overlaps a backup or a restore. Null when one does: the check did not run,
    /// and is tried again later.
    /// </summary>
    public static async Task<BackupCheckResult?> GatedAsync(SemaphoreSlim running, Func<Task<BackupCheckResult?>> check)
    {
        if (!await running.WaitAsync(0).ConfigureAwait(false)) return null;
        try { return await check().ConfigureAwait(false); }
        finally { running.Release(); }
    }

    private static BackupCheckOutcome OutcomeOf(BackupFileFailure failure) => failure switch
    {
        BackupFileFailure.Unsupported => BackupCheckOutcome.Unsupported,
        BackupFileFailure.Retired => BackupCheckOutcome.Retired,
        _ => BackupCheckOutcome.Unreadable,
    };

    // What reading the file threw, sorted; null for anything else, which is not the file's (a cancellation, a fault here).
    private static BackupCheckOutcome? Failed(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => BackupCheckOutcome.Missing,
        // ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION: another program has the file open, or a range of it locked. On Linux .NET says a lock another
        // holds as the raw errno EWOULDBLOCK (11).
        IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => BackupCheckOutcome.InUse,
        IOException { HResult: 11 } when OperatingSystem.IsLinux() => BackupCheckOutcome.InUse,
        // Anything else that stops it being read (access refused, a read error on the disk or share) is a backup that could not be read back, as a restore would
        // find it; and what decompressing or parsing a part throws once it has authenticated: the file holds something no backup has.
        IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException => BackupCheckOutcome.Unreadable,
        _ => null,
    };
}
