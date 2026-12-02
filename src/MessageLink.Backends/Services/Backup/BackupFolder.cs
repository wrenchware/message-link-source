using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MessageLink.App.Services.Backup;

/// <summary>What a prune did: the names it removed, how many old backups it left because they are spared, and how many
/// it could not remove.</summary>
internal sealed record PruneResult(IReadOnlyList<string> Removed, int Spared, int Failed = 0);

/// <summary>
/// The backup folder: how a backup is named and how the folder is kept to the newest few. The folder is the user's,
/// and may hold anything else, so nothing here touches a file whose name this app did not give it.
/// </summary>
/// <remarks>
/// Several installs may share one folder. Each signs its backups' names with a
/// short random tag of its own and prunes only names carrying that tag, so one PC's backups are never pushed out by
/// another's, however long it stays off.
/// </remarks>
internal static class BackupFolder
{
    public const int Keep = 5;
    private const string TagPattern = "[a-z0-9]{4}";
    private static readonly Regex Tag = new("^" + TagPattern + "$", RegexOptions.CultureInvariant);
    // Exactly the names FileName gives, and the temporary names a write in progress uses beside them. "Messages backup
    // …" is the same file under the product's earlier name, kept, counted and offered for restore.
    private static readonly Regex Name = new(@"^(?:Message Link|Messages) backup (\d{4}-\d{2}-\d{2} \d{4}) (" + TagPattern + @")(?: \(([2-9]|[1-9]\d{1,2})\))?\.msgbackup$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Temporary = new(@"^(?:Message Link|Messages) backup \d{4}-\d{2}-\d{2} \d{4} (" + TagPattern + @")(?: \((?:[2-9]|[1-9]\d{1,2})\))?\.msgbackup\.[0-9a-f]{32}\.tmp$",
        RegexOptions.CultureInvariant);

    /// <summary>A new install's tag: random, and saying nothing about the PC, the user or an account.</summary>
    public static string NewInstallTag() => RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 4);

    public static bool IsInstallTag(string? tag) => tag is not null && Tag.IsMatch(tag);

    public static string FileName(DateTime local, string install, int copy = 1) =>
        "Message Link backup " + local.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + " " + install + (copy > 1 ? $" ({copy})" : "") + BackupFile.Extension;

    /// <summary>Whether a name is one some install of this app gave a backup.</summary>
    public static bool IsBackupName(string name) => Name.IsMatch(name);

    /// <summary>The path the next backup takes: named for the minute, with a number when that minute already has
    /// one.</summary>
    public static string NextPath(string folder, DateTime local, string install)
    {
        // A minute is taken under either name, so two backups of one minute never share a number and keep their order.
        static bool Taken(string path) => File.Exists(path) || Directory.Exists(path);
        for (var copy = 1; copy < 1000; copy++)
            if (FileName(local, install, copy) is var name && Path.Combine(folder, name) is var path && !Taken(path) &&
                !Taken(Path.Combine(folder, "Messages" + name["Message Link".Length..]))) return path;
        throw new IOException("Too many backups for one minute.");
    }

    public static string TemporaryPath(string final) => final + "." + Guid.NewGuid().ToString("N") + ".tmp";

    /// <summary>
    /// Removes all but the newest <paramref name="keep"/> of this install's backups, and nothing else. A name in
    /// <paramref name="spare"/> is never removed: it holds history no newer backup has.
    /// </summary>
    public static PruneResult Prune(string folder, string install, IEnumerable<string>? spare = null, int keep = Keep) =>
        Prune(Directory.GetFiles(folder), install, File.Delete, spare, keep);

    /// <summary>
    /// The same pruning over a listing of names or paths (a share's), each removed by <paramref name="delete"/>. One
    /// that cannot be removed is passed over and tried again after the next backup, and the older ones are still
    /// removed: a file held for good never stops the folder being kept to the newest few.
    /// </summary>
    public static PruneResult Prune(IEnumerable<string> files, string install, Action<string> delete, IEnumerable<string>? spare = null, int keep = Keep)
    {
        var spared = new HashSet<string>(spare ?? [], StringComparer.OrdinalIgnoreCase);
        var removed = new List<string>();
        var left = 0;
        var failed = 0;
        foreach (var path in OrderOwnNames(files, install).Skip(keep))
        {
            if (spared.Contains(Path.GetFileName(path))) { left++; continue; }
            try { delete(path); removed.Add(Path.GetFileName(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; }
        }
        return new(removed, left, failed);
    }

    /// <summary>
    /// This install's newest backup in the folder, by the minute its name carries and then its copy number, or null
    /// when there is none. Another PC's backups, and a write still arriving under its temporary name, are never picked.
    /// Reads the folder's listing only; nothing is opened.
    /// </summary>
    public static string? Newest(string folder, string install) => Ours(folder, install).FirstOrDefault();

    /// <summary>Whether <paramref name="name"/> is a bare file name this install gave one of its backups.</summary>
    public static bool IsOwnBackupName(string? name, string install) =>
        name is not null && Name.Match(name) is { Success: true } match && match.Groups[2].Value == install;

    // This install's backups, newest first: the order Prune keeps by and Newest picks from.
    private static IReadOnlyList<string> Ours(string folder, string install) => OrderOwnNames(Directory.GetFiles(folder), install);

    internal static IReadOnlyList<string> OrderOwnNames(IEnumerable<string> files, string install)
    {
        var ours = new List<(string Path, DateTime At, int Copy)>();
        foreach (var path in files)
        {
            if (Name.Match(Path.GetFileName(path)) is not { Success: true } match || match.Groups[2].Value != install) continue;
            if (!DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
            ours.Add((path, at, match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 1));
        }
        return ours.OrderByDescending(item => item.At).ThenByDescending(item => item.Copy).Select(item => item.Path).ToArray();
    }

    /// <summary>Removes what this install's backup interrupted mid-write left behind, once it is old enough that
    /// nothing can still be writing it. Only this install's temporary names are touched: another PC's may still be
    /// arriving.</summary>
    internal static bool IsOwnTemporaryName(string name, string install) => Temporary.Match(name) is { Success: true } match && match.Groups[1].Value == install;

    public static int SweepTemporary(string folder, string install, TimeSpan age, DateTime nowUtc)
    {
        var removed = 0;
        foreach (var path in Directory.GetFiles(folder))
        {
            if (Temporary.Match(Path.GetFileName(path)) is not { Success: true } match || match.Groups[1].Value != install) continue;
            try
            {
                if (nowUtc - File.GetLastWriteTimeUtc(path) < age) continue;
                File.Delete(path);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
