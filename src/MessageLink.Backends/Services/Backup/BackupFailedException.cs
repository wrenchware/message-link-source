namespace MessageLink.App.Services.Backup;

/// <summary>A backup step that failed, by a short code the Settings line turns into words
/// (ServerBackupStanding.Failure).</summary>
internal sealed class BackupFailedException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason => Message;

    /// <summary>A folder or disk failure by its code (<c>space</c>, <c>folder</c>), or
    /// <paramref name="otherwise"/>.</summary>
    public static BackupFailedException From(Exception e, string otherwise) => new(e switch
    {
        IOException io when (io.HResult & 0xFFFF) is 0x70 or 0x27 => "space",
        UnauthorizedAccessException or DirectoryNotFoundException or DriveNotFoundException or PathTooLongException => "folder",
        _ => otherwise,
    }, e);
}
