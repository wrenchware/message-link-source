namespace MessageLink.Storage;

// Whether a file failed only because another process (or another handle in this one) has it open or locked, rather than
// for anything wrong with the file or the disk. Windows says ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33).
// Off Windows .NET takes an flock for FileShare.None, and a held one is EWOULDBLOCK (11 on Linux), carried as the
// exception's HResult.
public static class FileInUse
{
    public static bool Is(Exception exception) =>
        exception is IOException io && (OperatingSystem.IsWindows() ? (io.HResult & 0xFFFF) is 32 or 33 : io.HResult == 11);
}
