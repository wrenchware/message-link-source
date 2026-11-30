using System.Security.Cryptography;
using System.Text.Json;
using MessageLink.App.Services.Backup;

namespace MessageLink.Server.Backup;

internal sealed partial class ServerBackupService
{
    // Where backups go (BackupLocation.cs); null until one is chosen or mapped. The schedule and page read it across threads.
    private volatile BackupLocation? location;
    private bool destinationUnreadable;
    private DateTimeOffset? destinationNotBefore;
    private string DestinationFile => Path.Combine(paths.Backup, "destination.protected");

    /// <summary>The file server shares are reached through: SMB, or the harness's own.</summary>
    internal IFileServer FileServer { get; init; } = new SmbFileServer();
    // Made with the service, before any location: every sign-in to a file server, browsed, chosen or tested, waits on this one.
    private readonly FileServerSignIns signIns;
    public bool DestinationUnreadable => destinationUnreadable;

    private BackupLocation Located(BackupDestination saved) => saved.Kind == "smb"
        ? new ShareBackupLocation(saved, () => FileServer, signIns, paths.Backup, time, () => AuthenticationBlocked,
            // Only while it is still the location in use: a Restore list begun before another was chosen must not pause the new one's backups.
            refusedBy => { if (ReferenceEquals(location, refusedBy)) RecordFailure("auth"); })
        : new LocalBackupLocation(saved);

    private void LoadDestination(string? mapped)
    {
        if (!File.Exists(DestinationFile))
        {
            if (mapped is not null) location = new LocalBackupLocation(new("local", Local: mapped));
            return;
        }
        try
        {
            if (new FileInfo(DestinationFile).Length > 16384) throw new InvalidDataException();
            var plain = protector.UnprotectAsync(File.ReadAllBytes(DestinationFile)).GetAwaiter().GetResult();
            BackupDestination? saved;
            try { saved = JsonSerializer.Deserialize<BackupDestination>(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (saved is null || (saved.Kind == "smb" ? !BackupDestination.ValidSmb(saved) :
                saved.Kind != "local" || !Path.IsPathFullyQualified(saved.Local!))) throw new InvalidDataException();
            location = Located(saved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or CryptographicException or ArgumentException)
        {
            // Never fall back to a different disk when a saved share cannot be read.
            location = null;
            destinationUnreadable = true;
            log("server backup destination outcome=unreadable");
        }
    }

    public Task<string> ChooseSmbAsync(string server, string share, string subfolder, string user, string domain, string password,
        CancellationToken token) => ChooseDestinationAsync(new("smb", Server: server.Trim(), Share: share.Trim(),
            Subfolder: subfolder.Trim().Replace('/', '\\'), User: user, Domain: domain, Password: password), token);

    /// <summary>
    /// The sign-in of the share in use, for the page to hold while a person browses that file server again without typing its password (ServerPage.BackupBrowse.cs);
    /// null when the location isn't a share. Never put into a page, an address or a log.
    /// </summary>
    public BackupDestination? SavedShare => location?.Saved is { Kind: "smb" } saved ? saved with { Id = null } : null;

    /// <summary>The folder on this server in use, for the browser to open at; null for none or a share.</summary>
    public string? LocalFolder => (location as LocalBackupLocation)?.Folder;

    /// <summary>
    /// For the backup location's browser: a file server's shares (no share named) or the folders in a share's subfolder, with "ok" or why not. A sign-in that is
    /// refused or a server that doesn't answer holds every browse and choice of a share for 30 seconds, as a failed choice of a share does: never a sign-in loop.
    /// </summary>
    public async Task<ShareListing> BrowseSmbAsync(BackupDestination signIn, CancellationToken token)
    {
        signIn = signIn with { Server = signIn.Server?.Trim(), Share = signIn.Share?.Trim() ?? "", Subfolder = signIn.Subfolder?.Trim().Replace('/', '\\').Trim('\\') ?? "" };
        if (!BackupDestination.ValidSignIn(signIn) || signIn.Share!.Length > 0 && !BackupDestination.ValidSmb(signIn)) return new("path", []);
        try { return await signIns.RunAsync(() => FileServer.Browse(signIn, token), token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            var code = e is BackupDestinationException failure ? failure.Code : "unavailable";
            if (code != "wait") log($"server backup browse share outcome={code}");
            return new(code, []);
        }
    }

    /// <summary>
    /// For the browser's New folder on a share: a folder by a plain name in the share's subfolder, with the browser's own sign-in and its 30-second hold. "made",
    /// "exists", "name", "path", "wait", or why the share refused.
    /// </summary>
    public async Task<string> MakeSmbFolderAsync(BackupDestination place, string? name, CancellationToken token)
    {
        name = name?.Trim();
        if (!BackupDestination.Segment(name)) return "name";
        place = place with { Server = place.Server?.Trim(), Share = place.Share?.Trim(), Subfolder = place.Subfolder?.Trim().Replace('/', '\\').Trim('\\') ?? "" };
        if (!BackupDestination.ValidSmb(place)) return "path";
        string made;
        try { made = await signIns.RunAsync(() => FileServer.MakeFolder(place, name!, token), token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { made = e is BackupDestinationException failure ? failure.Code : "unavailable"; }
        if (made != "wait") log($"server backup browse share_folder outcome={made}");
        return made;
    }

    private async Task<string> ChooseDestinationAsync(BackupDestination chosen, CancellationToken token)
    {
        if (!await running.WaitAsync(0, token).ConfigureAwait(false)) return "busy";
        try
        {
            if (destinationNotBefore > time.GetUtcNow()) return "wait";
            if (chosen.Kind == "smb" && !BackupDestination.ValidSmb(chosen)) return "path";
            var same = SameLocation(chosen, location?.Saved);
            chosen = chosen with { Id = same ? location?.Saved.Id ?? Settings.DestinationId ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N") };
            var candidate = Located(chosen);
            try
            {
                await candidate.ProbeAsync(token).ConfigureAwait(false);
                var plain = JsonSerializer.SerializeToUtf8Bytes(chosen);
                try { await ServerRestore.WritePrivateAsync(DestinationFile, await protector.ProtectAsync(plain).ConfigureAwait(false)).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (OperationCanceledException) { throw; }
            catch (BackupDestinationException e) when (e.Code == "wait") { return "wait"; }
            catch (Exception e)
            {
                // Applies to page submissions too, so a failing share cannot become a tight authentication loop.
                destinationNotBefore = time.GetUtcNow() + TimeSpan.FromSeconds(30);
                return e is BackupDestinationException failure ? failure.Code : e is UnauthorizedAccessException ? "denied" :
                    e is System.Net.Sockets.SocketException or TimeoutException ? "unavailable" : "unsaved";
            }
            location = candidate;
            destinationUnreadable = false;
            // A different destination has not received a good backup yet. Retain the per-account retention anchors.
            BackupSettings Selected(BackupSettings current) => same ? current with { DestinationId = chosen.Id,
                LastFailure = current.LastFailure == "auth" ? null : current.LastFailure, LastFailureAt = current.LastFailure == "auth" ? null : current.LastFailureAt } : ForDestination(current, chosen.Id);
            try { Update(Selected); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log("server backup settings outcome=unsaved");
                lock (gate) settings = Selected(settings) with { Folder = Folder, LastFailure = "settings", LastFailureAt = time.GetUtcNow() };
                return "chosen_settings";
            }
            log("server backup destination outcome=chosen");
            return "chosen";
        }
        finally { running.Release(); }
    }

    /// <summary>
    /// Test, on the page's Backup location screen: the location in use gets the check a new choice gets (a test file written, read back, renamed and removed),
    /// with its saved sign-in, and nothing is changed but what the check proves: a share whose refused sign-in paused backups works again, so they resume, and
    /// one that refuses it now pauses them, as a refused backup would. "ok", "none" (no location), "busy", "wait" (a share's 30-second hold after a refused
    /// sign-in or a server that didn't answer, which a failure here sets too), or why it failed.
    /// </summary>
    public async Task<string> TestDestinationAsync(CancellationToken token)
    {
        if (!await running.WaitAsync(0, token).ConfigureAwait(false)) return "busy";
        try
        {
            // Read under the slot a choice takes, so the location tested is the one the page then names.
            if (location is not { } tested) return "none";
            try { await tested.ProbeAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (BackupDestinationException e) when (e.Code == "wait") { return "wait"; }
            catch (Exception e)
            {
                var code = tested.ProbeFailure(e);
                // The saved sign-in refused: the scheduled backup would only be refused too, so backups wait for it as they do when a backup is refused; a
                // share that didn't answer holds the backup's next try as a failed backup does.
                if (code == "auth") RecordFailure("auth");
                else if (code == "unavailable") tested.Failed();
                log($"server backup test outcome={code}");
                return code;
            }
            tested.Answered();
            if (Settings.LastFailure == "auth")
                try { Update(current => current with { LastFailure = null, LastFailureAt = null }); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lock (gate) settings = settings with { LastFailure = null, LastFailureAt = null }; }
            log("server backup test outcome=ok");
            return "ok";
        }
        finally { running.Release(); }
    }

    // A failure kept even when the settings can't be saved, as the status's latest word.
    private void RecordFailure(string reason)
    {
        try { Update(current => current with { LastFailure = reason, LastFailureAt = time.GetUtcNow() }); }
        catch (Exception save) when (save is IOException or UnauthorizedAccessException) { lock (gate) settings = settings with { LastFailure = reason, LastFailureAt = time.GetUtcNow() }; }
    }

    private static bool SameLocation(BackupDestination chosen, BackupDestination? previous) => previous is not null && chosen.Kind == previous.Kind &&
        (chosen.Kind == "smb" ? string.Equals(chosen.Server, previous.Server, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(chosen.Share, previous.Share, StringComparison.OrdinalIgnoreCase) && string.Equals(chosen.Subfolder, previous.Subfolder, StringComparison.Ordinal) :
            string.Equals(chosen.Local, previous.Local, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    // Only a share refuses a sign-in, so only a share's backups are ever paused by one.
    private bool AuthenticationBlocked => Settings.LastFailure == "auth";

    // The protected destination is the commit point. If its settings save was interrupted, a new process must not
    // attribute the previous location's successful backup to this one.
    private static BackupSettings ForDestination(BackupSettings current, string? id) => current with
    {
        // Keep history anchors if the person switches back; absent names protect nothing at the new destination.
        DestinationId = id, LastSuccess = null, LastWrittenAt = null, LastName = null, LastBytes = 0, LastFailure = null, LastFailureAt = null,
        LastVerifiedAt = null, LastVerifyResult = null, MessengerLeftOut = null,
    };

    public Task<IReadOnlyList<BackupListing>> ListRestoreAsync(CancellationToken token) =>
        Task.Run<IReadOnlyList<BackupListing>>(() => location is { } chosen ? chosen.Backups(token) : [], token);

    // Review and restart use the same encrypted snapshot, even if retention or another writer changes the destination.
    public Task<string> PrepareRestoreAsync(string name, CancellationToken token) => Task.Run(() =>
    {
        if (!BackupDestination.Segment(name) || !name.EndsWith(BackupFile.Extension, StringComparison.OrdinalIgnoreCase)) throw new IOException();
        var source = location ?? throw new IOException();
        var downloads = Path.Combine(paths.Restore, "downloads");
        Directory.CreateDirectory(downloads);
        var local = Path.Combine(downloads, Guid.NewGuid().ToString("N") + BackupFile.Extension);
        try
        {
            using var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.Download(name, output, token);
            output.Flush(true);
            // The copy's name on the disk too: a restore that has to start again reads it at a later start.
            DiskFlush.Folders([downloads]);
            return local;
        }
        catch { try { File.Delete(local); } catch (IOException) { } throw; }
    }, token);

    public void DiscardPrepared(string name)
    {
        if (!name.EndsWith(BackupFile.Extension, StringComparison.Ordinal) || !Guid.TryParseExact(name[..^BackupFile.Extension.Length], "N", out _)) return;
        try { File.Delete(Path.Combine(paths.Restore, "downloads", name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void SweepTransfers()
    {
        try
        {
            if (Directory.Exists(paths.Backup))
                foreach (var directory in Directory.GetDirectories(paths.Backup, "transfer-*"))
                    if (Guid.TryParseExact(Path.GetFileName(directory)["transfer-".Length..], "N", out _) &&
                        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 && Directory.GetDirectories(directory).Length == 0)
                        ShareBackupLocation.RemoveScratch(directory);
            var downloads = Path.Combine(paths.Restore, "downloads");
            if (!ServerRestore.Planned(paths) && Directory.Exists(downloads))
                foreach (var file in Directory.GetFiles(downloads))
                    if (time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(1)) DiscardPrepared(Path.GetFileName(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("server backup temporary outcome=unswept"); }
    }
}
