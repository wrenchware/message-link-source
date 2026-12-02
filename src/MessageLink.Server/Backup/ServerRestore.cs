using System.Diagnostics;
using System.Text.Json;
using MessageLink.App.Services.Backup;
using MessageLink.Core.Services;

namespace MessageLink.Server.Backup;

/// <summary>A backup file in the backups folder, as the restore lists it: its name, size and when it was
/// written.</summary>
/// <summary>A backup file at a location. OnlineOnly: its host keeps it online only (BackupReadBack.IsOnlineOnly), so
/// reading it would download it first.</summary>
internal sealed record BackupListing(string Name, long Bytes, DateTimeOffset Written, bool OnlineOnly = false);

/// <summary>
/// What a backup holds, read before anything is restored: a server's (<c>server</c>) or a PC's (<c>pc</c>), when it was
/// made, the devices it would bring back (a server's only) with when each was last seen, and counts. The devices' names
/// are the server's owner's own, shown only on the server's page.
/// </summary>
internal sealed record RestorePreview(string Kind, DateTimeOffset Created, string App, IReadOnlyList<BackupDevice> Devices, int Conversations, int Messages,
    int MessengerPages, int Scheduled, int Photos, string? MessengerLeftOut = null);

/// <summary>A restore the person has chosen, kept sealed until the server applies it at its next start: which file, its
/// password, and the devices to forget.</summary>
internal sealed record RestorePlan(int Version, string File, string Password, List<string> Forget, DateTimeOffset At, string? PreparedFile = null);

/// <summary>How the last restore ended, for the page to say once (<c>Restore/outcome.json</c>): fixed words and counts
/// only.</summary>
internal sealed record RestoreOutcome(string Outcome, string? Kind, DateTimeOffset At, int Devices = 0, int Forgotten = 0, int Held = 0, int Rows = 0, int Messages = 0,
    int MessengerPages = 0, int PcRows = 0);

/// <summary>The words <see cref="RestoreOutcome.Outcome"/> takes.</summary>
internal static class RestoreOutcomes
{
    public const string Restored = "restored", Unreadable = "unreadable", Unsupported = "unsupported", Retired = "retired", Missing = "missing", InUse = "in_use", Failed = "failed",
        PlanUnreadable = "plan_unreadable", Reset = "reset", ResetInUse = "reset_in_use";
}

/// <summary>A restore's moves failed part way: the list of moves stays, the server must not open, and the next start
/// finishes them.</summary>
internal sealed class RestoreUnfinishedException(Exception inner) : Exception("The restore did not finish its moves.", inner);

/// <summary>A move listed with neither its staged file nor its target: a stop lost the file between the two
/// (<see cref="ServerRestore.StartAsync"/> makes the restore again).</summary>
internal sealed class RestoreLostException() : IOException("A restore move has neither its staged file nor its target.");

/// <summary>
/// What waits in <c>Restore/</c> for the next start (<see cref="ServerRestore.Pending"/>). Its files are the restore's
/// whole journal, so this is read from which of them are there, in the order a start takes them: a reset outranks a
/// restore chosen beside it, and a rerun's mark outranks its list of moves.
/// </summary>
internal enum PendingRestore
{
    /// <summary>Nothing waits.</summary>
    None,
    /// <summary>Reset server was chosen (<c>reset.plan</c>). It can be called off until a start applies it, and one
    /// that stops part way keeps the server shut.</summary>
    ResetWaiting,
    /// <summary>A restore was chosen (<c>plan.protected</c>) and nothing of it has moved: it can still be called
    /// off.</summary>
    PlanWaiting,
    /// <summary>A restore's moves began (<c>commit.json</c>): only ever finished, and the server must not open until a
    /// start has.</summary>
    MovesUnfinished,
    /// <summary>A move lost its file (<c>rerun</c>): the restore is made again from its backup, and the server stays
    /// shut while that backup can't be opened.</summary>
    WaitsForBackup,
}

/// <summary>How a start may go once what waited is applied (<see cref="ServerRestore.StartAsync"/>).</summary>
internal abstract record RestoreStart
{
    private RestoreStart() { }

    /// <summary>The server may open. <paramref name="Outcome"/>: how what this start applied ended; null when nothing
    /// waited or nothing was recorded.</summary>
    public sealed record Open(RestoreOutcome? Outcome) : RestoreStart;

    /// <summary>The server must not open: a later start finishes what stopped part way.</summary>
    public sealed record Refused(RestoreRefusal Reason) : RestoreStart
    {
        /// <summary>The fixed word a host logs and explains (<c>server start refused reason=...</c>).</summary>
        public string Word => Reason == RestoreRefusal.BackupUnreachable ? "restore_backup_unreachable" : "restore_unfinished";
    }
}

/// <summary>Why a start refuses to open (<see cref="RestoreStart.Refused"/>).</summary>
internal enum RestoreRefusal
{
    /// <summary>A reset, or a restore's moves, stopped part way.</summary>
    Unfinished,
    /// <summary>A restore that lost a file waits to be made again from its backup, which this start couldn't
    /// open.</summary>
    BackupUnreachable,
}

/// <summary>
/// Restore, applied only at a start of the server, before any store is open, and only onto a server with no service
/// signed in.
/// </summary>
/// <remarks>
/// <para><b>Plan, stage, commit.</b> The page checks the file and its password and writes the person's choices as a
/// plan, sealed with the server's own key, then the server stops and starts again. At the start, the restore builds
/// every new store on the disk it goes to (<see cref="RestoreStaging.Folders"/>), each sealed with this server's keys
/// (never the backup's: a master key is never replaced), and only when all are whole and on the disk writes the list of
/// moves (<c>Restore/commit.json</c>) and makes them. A stop before that list leaves the old stores as they were and
/// the staged ones swept at the next start, which starts the restore again from its plan; a stop after it finishes the
/// moves at the next start. A move that lost its file on the way makes the restore again from the same backup, kept
/// until the restore finishes; while that backup can't be opened the server does not start
/// (<see cref="RestoreRefusal.BackupUnreachable"/>). The server opens nothing in between.</para>
/// <para><b>Every copy starts over.</b> The shared state and the whole history are made anew under new epochs, and the
/// list's revisions are not carried: every client's copy from before the restore names an epoch the server does not
/// have, so it is read again whole (the history's start-over). Every scheduled send that has not gone is held as not
/// sent for the person to send or drop; the refused sends are never carried, so no send is repeated.</para>
/// <para><b>A PC's backup</b> brings no identity: its Messenger history and its choices wait (<c>Restore/pending</c>)
/// until the accounts they belong to are signed in again, and are then taken in once
/// (<see cref="PendingImports"/>).</para>
/// <para>Logged as <c>server restore ...</c> with fixed words and counts; never a file name, a password or a device's
/// name.</para>
/// </remarks>
internal static class ServerRestore
{
    private const string PlanFile = "plan.protected", CommitFile = "commit.json", OutcomeFile = "outcome.json", RerunFile = "rerun";
    public const string PendingFolder = "pending";

    /// <summary>The backup files in <paramref name="folder"/>, newest first; none when it cannot be read.</summary>
    public static IReadOnlyList<BackupListing> List(string? folder)
    {
        if (folder is null) return [];
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFiles("*" + BackupFile.Extension, SearchOption.TopDirectoryOnly)
                .Where(file => file.Name.EndsWith(BackupFile.Extension, StringComparison.OrdinalIgnoreCase))
                .Select(file => new BackupListing(file.Name, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)))
                .OrderByDescending(file => file.Written)];
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return []; }
    }

    /// <summary>
    /// The path of <paramref name="name"/> in <paramref name="folder"/>, or null when it is not a plain name of a
    /// backup file there: a name from a form never reaches another folder.
    /// </summary>
    public static string? PathOf(string? folder, string? name)
    {
        if (folder is null || name is not { Length: > 0 and <= 255 } || name != Path.GetFileName(name) || name.Contains("..", StringComparison.Ordinal)
            || !name.EndsWith(BackupFile.Extension, StringComparison.OrdinalIgnoreCase)) return null;
        var path = Path.Combine(folder, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Opens a backup with its password and reads every part of it, as a restore would, without writing anything.
    /// Throws <see cref="BackupFileException"/> for a file that is not a backup, one this build cannot read (or recognizes
    /// as a retired format: Retired), a wrong password or damage (those two are one answer, as for a PC backup).
    /// </summary>
    public static RestorePreview Preview(string path, string password, CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var reader = BackupFile.Open(file, password);
        switch (ServerBackupContents.FormatOf(reader))
        {
            case ServerBackupArchive.Format:
            {
                using var contents = ServerBackupContents.Open(reader);
                contents.Verify(cancellationToken);
                var identity = contents.ReadIdentity();
                var scheduled = SharedBackup.Scheduled(contents);
                var manifest = contents.Manifest;
                return new("server", manifest.Created, manifest.App, identity.Devices, manifest.Count(ServerBackupArchive.Parts.HistoryChats),
                    manifest.Count(ServerBackupArchive.Parts.HistoryMessages), manifest.MessengerPageCount, scheduled, manifest.Count(ServerBackupArchive.Parts.Photos), manifest.LeftOut);
            }
            case BackupArchive.Format:
            {
                using var contents = BackupContents.Open(reader);
                _ = contents.ReadLocal();
                var pages = 0;
                foreach (var _ in contents.ReadPages()) { pages++; cancellationToken.ThrowIfCancellationRequested(); }
                if (pages != (contents.Manifest.Messenger?.Pages ?? 0)) throw new BackupFileException(BackupFileFailure.Unreadable);
                return new("pc", contents.Manifest.Created, contents.Manifest.App, [], contents.Manifest.MessengerConversations, contents.Manifest.MessengerMessages,
                    pages, 0, 0, contents.Manifest.LeftOut);
            }
            case var format when RetiredBackupFormats.Is(format):
                throw new BackupFileException(BackupFileFailure.Retired);
            default:
                throw new BackupFileException(BackupFileFailure.Unreadable);
        }
    }

    /// <summary>Keeps the person's choice of restore, sealed, for the next start (<see cref="StartAsync"/>). Replaces
    /// an earlier one not yet applied.</summary>
    public static async Task StageAsync(ServerBackupPaths paths, IStateProtector protector, RestorePlan plan)
    {
        Directory.CreateDirectory(paths.Restore);
        var path = Path.Combine(paths.Restore, PlanFile);
        var plain = JsonSerializer.SerializeToUtf8Bytes(plan);
        try { await WriteWholeAsync(path, await protector.ProtectAsync(plain).ConfigureAwait(false)).ConfigureAwait(false); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>What waits for the next start, read from the journal's files alone.</summary>
    public static PendingRestore Pending(ServerBackupPaths paths) =>
        Has(paths, ResetFile) ? PendingRestore.ResetWaiting
        : Has(paths, RerunFile) ? PendingRestore.WaitsForBackup
        : Has(paths, CommitFile) ? PendingRestore.MovesUnfinished
        : Has(paths, PlanFile) ? PendingRestore.PlanWaiting
        : PendingRestore.None;

    private static bool Has(ServerBackupPaths paths, string name) => File.Exists(Path.Combine(paths.Restore, name));

    /// <summary>
    /// The copies the page prepared to restore from (<c>Restore/downloads</c>) older than <paramref name="age"/>, by
    /// name: none while a restore is chosen, at any stage, as its plan may name one and a rerun reads it again; a reset
    /// chosen beside that restore may yet be refused, leaving the restore to go.
    /// </summary>
    public static IReadOnlyList<string> StalePrepared(ServerBackupPaths paths, DateTime nowUtc, TimeSpan age)
    {
        var downloads = Path.Combine(paths.Restore, "downloads");
        if (Has(paths, PlanFile) || Has(paths, CommitFile) || !Directory.Exists(downloads)) return [];
        return [.. Directory.GetFiles(downloads).Where(file => nowUtc - File.GetLastWriteTimeUtc(file) > age).Select(file => Path.GetFileName(file))];
    }

    /// <summary>How the last restore ended, once it has (the page says so until a backup or another restore replaces
    /// it); null when none is recorded.</summary>
    public static RestoreOutcome? LastOutcome(ServerBackupPaths paths)
    {
        try
        {
            var path = Path.Combine(paths.Restore, OutcomeFile);
            return File.Exists(path) && new FileInfo(path).Length < 64 << 10 ? JsonSerializer.Deserialize<RestoreOutcome>(File.ReadAllBytes(path)) : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Forgets the recorded outcome (the page's notice, once read).</summary>
    public static void ClearOutcome(ServerBackupPaths paths)
    {
        try { File.Delete(Path.Combine(paths.Restore, OutcomeFile)); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// What waits for this start (<see cref="Pending"/>), applied before anything opens a store, and whether the server
    /// may open after it. Nothing is touched when nothing waits. A reset is applied whole; a list of moves a stop left
    /// is finished; a restore lost part way is made again from its backup; staged files a stop left are swept, and a
    /// plan is applied from the beginning. <paramref name="signedIn"/> says whether any service is signed in on this
    /// server, which refuses the restore. <paramref name="signedInForReset"/> says whether an account Reset server
    /// signs out (Messenger, Instagram, Google Voice) is still signed in at the reset's start, which refuses the reset;
    /// Google Messages is unpaired here by the reset itself. Anything that fails before the list of moves is written
    /// ends the plan as failed, with nothing changed, and the server opens. A reset or the moves stopped part way
    /// refuse it (<see cref="RestoreStart.Refused"/>): the journal stays, and a later start finishes it.
    /// </summary>
    public static async Task<RestoreStart> StartAsync(ServerBackupPaths paths, IStateProtector protector, string? folder, Func<bool> signedIn, Action<string> log,
        TimeProvider? time = null, IReadOnlySet<string>? keep = null, Func<bool>? signedInForReset = null, bool restorePagePassword = true, CancellationToken cancellationToken = default)
    {
        var pending = Pending(paths);
        if (pending == PendingRestore.None) return new RestoreStart.Open(null);
        RestoreOutcome? outcome = null;
        var movesStopped = false;
        try
        {
            outcome = await ApplyAsync(paths, pending, protector, folder, signedIn, log, time ?? TimeProvider.System, keep, signedInForReset, restorePagePassword, cancellationToken)
                .ConfigureAwait(false);
        }
        // Whatever stopped it, the journal says what is left (read below): a failure before the list of moves has
        // already ended the plan. Moves that stopped refuse whatever the files read now: a list File.Exists can't see
        // for an I/O error must not open stores that are part replaced.
        catch (Exception failure)
        {
            log($"server restore failed type={failure.GetType().Name}");
            movesStopped = failure is RestoreUnfinishedException;
        }
        if (!movesStopped && Pending(paths) is PendingRestore.None or PendingRestore.PlanWaiting) return new RestoreStart.Open(outcome);
        // The rerun's mark says why, even beside a reset that stopped too: the backup is still wanted.
        return new RestoreStart.Refused(Has(paths, RerunFile) ? RestoreRefusal.BackupUnreachable : RestoreRefusal.Unfinished);
    }

    // Returns how what waited ended, or null when nothing was recorded. A failure while the moves are made is thrown
    // (RestoreUnfinishedException) with the list kept.
    private static async Task<RestoreOutcome?> ApplyAsync(ServerBackupPaths paths, PendingRestore pending, IStateProtector protector, string? folder, Func<bool> signedIn,
        Action<string> log, TimeProvider time, IReadOnlySet<string>? keep, Func<bool>? signedInForReset, bool restorePagePassword, CancellationToken cancellationToken)
    {
        var commitPath = Path.Combine(paths.Restore, CommitFile);
        var planPath = Path.Combine(paths.Restore, PlanFile);
        switch (pending)
        {
            case PendingRestore.ResetWaiting:
                // Reset removes Google sessions itself, including added slots; the other services must sign out first.
                if (signedInForReset?.Invoke() == true || ServerBackupAccounts.HasSessions(paths, includeGoogle: false))
                {
                    File.Delete(Path.Combine(paths.Restore, ResetFile));
                    var refused = new RestoreOutcome(RestoreOutcomes.ResetInUse, null, time.GetUtcNow());
                    WriteOutcome(paths, refused);
                    log("server reset refused outcome=in_use");
                    return refused;
                }
                return Reset(paths, keep ?? new HashSet<string>(StringComparer.Ordinal), time, log);
            // A rerun once begun is made whatever its list says: stores were part replaced before it, so the plain path
            // (refused when in use, ended when the backup is gone) must never run in its place.
            case PendingRestore.WaitsForBackup:
                return await RerunAsync(paths, protector, folder, planPath, commitPath, log, time, restorePagePassword, cancellationToken).ConfigureAwait(false);
            case PendingRestore.MovesUnfinished:
                RestoreCommit? left = null;
                try { left = JsonSerializer.Deserialize<RestoreCommit>(await File.ReadAllBytesAsync(commitPath, cancellationToken).ConfigureAwait(false)); }
                catch (JsonException) { }
                if (left is not null)
                {
                    try
                    {
                        Finish(paths, protector, left);
                        log($"server restore finished resumed=yes moves={left.Moves.Count}");
                        return left.Outcome;
                    }
                    // A file a stop lost on its way, the staged copy gone and its place without it: the restore is made
                    // again from its backup, which the plan still names. Recorded first, so a stop during the rerun
                    // reruns again rather than finishing a list that lost a file.
                    catch (RestoreLostException)
                    {
                        await WriteWholeAsync(Path.Combine(paths.Restore, RerunFile), "rerun"u8.ToArray()).ConfigureAwait(false);
                        DiskFlush.Folders([paths.Restore]);
                        log($"server restore lost moves={left.Moves.Count} action=rerun");
                    }
                    catch (Exception failure) { throw Unfinished(log, failure); }
                    return await RerunAsync(paths, protector, folder, planPath, commitPath, log, time, restorePagePassword, cancellationToken).ConfigureAwait(false);
                }
                // Written whole and flushed before any move, and again so after the deletions, so one that cannot be
                // read was never begun: nothing has moved, and a plan beside it is applied from the start below.
                File.Delete(commitPath);
                break;
        }
        foreach (var staged in RestoreStaging.Folders(paths).Where(Directory.Exists))
        {
            try { Directory.Delete(staged, recursive: true); }
            // Left as it is, and the plan ends: a sweep that keeps failing must not make every start try the restore
            // again.
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                log($"server restore sweep failed type={failure.GetType().Name}");
                return File.Exists(planPath) ? Ended(paths, planPath, new(RestoreOutcomes.Failed, null, time.GetUtcNow()), log) : null;
            }
            log("server restore swept staged=yes");
        }
        if (!File.Exists(planPath)) return null;
        var clock = Stopwatch.StartNew();
        var plan = await ReadPlanAsync(protector, planPath, cancellationToken).ConfigureAwait(false);
        if (plan is null) return Ended(paths, planPath, new(RestoreOutcomes.PlanUnreadable, null, time.GetUtcNow()), log);
        if (signedIn() || ServerBackupAccounts.HasSessions(paths)) return Ended(paths, planPath, new(RestoreOutcomes.InUse, null, time.GetUtcNow()), log);
        var file = BackupOf(paths, folder, plan);
        if (file is null) return Ended(paths, planPath, new(RestoreOutcomes.Missing, null, time.GetUtcNow()), log);
        RestoreCommit built;
        try
        {
            built = await CommitAsync(paths, protector, file, plan, commitPath, time, restorePagePassword, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupFileException failure)
        {
            TrySweep(paths);
            return Ended(paths, planPath, new(failure.Failure switch
            {
                BackupFileFailure.Unsupported => RestoreOutcomes.Unsupported,
                BackupFileFailure.Retired => RestoreOutcomes.Retired,
                _ => RestoreOutcomes.Unreadable,
            }, null, time.GetUtcNow()), log);
        }
        // Whatever it was: nothing has moved (the list of moves was not written), so the old stores stand, the staged
        // ones go and the plan ends, said on the page as failed. Never left to be tried again at every start.
        catch (Exception failure)
        {
            TrySweep(paths);
            try { File.Delete(commitPath); } catch (Exception) { }
            log($"server restore failed type={failure.GetType().Name}");
            return Ended(paths, planPath, new(RestoreOutcomes.Failed, null, time.GetUtcNow()), log);
        }
        try { Finish(paths, protector, built); }
        catch (Exception failure) { throw Unfinished(log, failure); }
        var o = built.Outcome;
        log($"server restore applied kind={o.Kind} devices={o.Devices} forgotten={o.Forgotten} rows={o.Rows} messages={o.Messages} held={o.Held} " +
            $"messenger_pages={o.MessengerPages} pc_rows={o.PcRows} ms={clock.ElapsedMilliseconds}");
        return o;
    }

    // The restore made again from the start, over stores its moves had begun to replace: never refused as in use (what
    // stood before is part gone), never ended as failed. A backup this start can't open, or anything else that stops
    // it, leaves the list and the mark, and the server does not open; the next start tries again. The plan and a
    // prepared download stay until a finish (ServerBackupService.SweepTransfers keeps one while a restore is planned).
    private static async Task<RestoreOutcome> RerunAsync(ServerBackupPaths paths, IStateProtector protector, string? folder, string planPath, string commitPath,
        Action<string> log, TimeProvider time, bool restorePagePassword, CancellationToken cancellationToken)
    {
        var plan = File.Exists(planPath) ? await ReadPlanAsync(protector, planPath, cancellationToken).ConfigureAwait(false) : null;
        if (plan is null) throw Unfinished(log, new InvalidDataException("The restore's plan can't be read."));
        if (BackupOf(paths, folder, plan) is not { } file)
        {
            log("server restore rerun refused reason=backup_unreachable");
            throw new RestoreUnfinishedException(new FileNotFoundException());
        }
        TrySweep(paths);
        RestoreCommit built;
        try { built = await CommitAsync(paths, protector, file, plan, commitPath, time, restorePagePassword, cancellationToken).ConfigureAwait(false); }
        catch (BackupFileException failure)
        {
            log($"server restore rerun refused reason=backup_unreadable failure={failure.Failure}");
            throw new RestoreUnfinishedException(failure);
        }
        catch (Exception failure) { throw Unfinished(log, failure); }
        File.Delete(Path.Combine(paths.Restore, RerunFile));
        DiskFlush.Folders([paths.Restore]);
        try { Finish(paths, protector, built); }
        catch (Exception failure) { throw Unfinished(log, failure); }
        log($"server restore rerun outcome={built.Outcome.Outcome} moves={built.Moves.Count}");
        return built.Outcome;
    }

    private static async Task<RestorePlan?> ReadPlanAsync(IStateProtector protector, string planPath, CancellationToken cancellationToken)
    {
        RestorePlan? plan = null;
        try { plan = JsonSerializer.Deserialize<RestorePlan>(await protector.UnprotectAsync(await File.ReadAllBytesAsync(planPath, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false)); }
        catch (Exception failure) when (failure is IOException or JsonException or System.Security.Cryptography.CryptographicException or InvalidDataException) { }
        return plan is { Version: 1, File.Length: > 0, Password.Length: > 0 } ? plan : null;
    }

    // The copy the page prepared, or the backup itself in the backups folder when that copy is gone: the same file, as
    // a share's is copied whole.
    private static string? BackupOf(ServerBackupPaths paths, string? folder, RestorePlan plan) =>
        (plan.PreparedFile is { } prepared ? PathOf(Path.Combine(paths.Restore, "downloads"), prepared) : null) ?? PathOf(folder, plan.File);

    // Builds every new file, puts each and its folder on the disk, then writes the list of moves and puts that there
    // too: a list on the disk names only files that are.
    private static async Task<RestoreCommit> CommitAsync(ServerBackupPaths paths, IStateProtector protector, string file, RestorePlan plan, string commitPath, TimeProvider time,
        bool restorePagePassword, CancellationToken cancellationToken)
    {
        var built = OnlyStaged(await BuildAsync(paths, protector, file, plan, time, restorePagePassword, cancellationToken).ConfigureAwait(false));
        foreach (var move in built.Moves) DiskFlush.File(move.From);
        // Each staged folder with every folder above it: a folder made for the restore (the keys volume's
        // restore-staged) is an entry in its parent.
        DiskFlush.Folders(RestoreStaging.Folders(paths).Where(Directory.Exists));
        // What each place holds once its move is made, so a move found made at a later start is one whose place holds
        // the backup's file, not one a stop lost while the old file stayed there.
        var moves = new List<RestoreMove>();
        foreach (var move in built.Moves) moves.Add(move with { Digest = await DigestAsync(protector, move).ConfigureAwait(false) });
        built = built with { Moves = moves };
        await WriteWholeAsync(commitPath, JsonSerializer.SerializeToUtf8Bytes(built)).ConfigureAwait(false);
        DiskFlush.Folders([paths.Restore]);
        return built;
    }

    private static async Task<string> DigestAsync(IStateProtector protector, RestoreMove move)
    {
        if (!move.Sealed) return Digest(move.From);
        var plain = await protector.UnprotectAsync(await File.ReadAllBytesAsync(move.From).ConfigureAwait(false)).ConfigureAwait(false);
        try { return Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(plain)); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
    }

    private static string Digest(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        return Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(file));
    }

    // Made: the staged copy gone and its place holding what it held. A list from before digests (an earlier build's)
    // takes a place that is there as made.
    private static bool Made(RestoreMove move) =>
        !File.Exists(move.From) && File.Exists(move.To) && (move.Digest is null || Digest(move.To) == move.Digest);

    // Only what was written is listed. A store the backup held nothing for is never made (state.db with no rows), and
    // its move, listed with no staged file, read on a replay as a move already made: such a store is emptied instead,
    // as the backup's was. Any other file missing is a staging that failed, before anything moved.
    private static RestoreCommit OnlyStaged(RestoreCommit commit)
    {
        var moves = new List<RestoreMove>();
        var deletes = new List<string>(commit.Deletes);
        foreach (var move in commit.Moves)
            if (File.Exists(move.From)) moves.Add(move);
            else if (move.Store) deletes.Add(move.To);
            else throw new IOException("A staged file is missing.");
        return commit with { Moves = moves, Deletes = deletes };
    }

    private static RestoreUnfinishedException Unfinished(Action<string> log, Exception failure)
    {
        log($"server restore unfinished type={failure.GetType().Name} action=refuse_to_open");
        return new RestoreUnfinishedException(failure);
    }

    /// <summary>Asks the next start to reset the server (<see cref="ResetAsync"/>): the page's Reset server, once every
    /// account it could sign out is signed out.</summary>
    public static async Task StageResetAsync(ServerBackupPaths paths)
    {
        Directory.CreateDirectory(paths.Restore);
        await WriteWholeAsync(Path.Combine(paths.Restore, ResetFile), "reset"u8.ToArray()).ConfigureAwait(false);
    }

    private const string ResetFile = "reset.plan";

    /// <summary>
    /// Drops a reset or a restore that waits for the next start (the page's Cancel, when the server could not start
    /// again by itself). False when a restore's moves have begun: those are only ever finished.
    /// </summary>
    public static bool CancelPending(ServerBackupPaths paths)
    {
        // By the files, not Pending: a reset chosen beside moves that began (a PC server that stopped waiting for the
        // window's restore) outranks them there, and calling it off would take the plan a rerun needs with it.
        if (Has(paths, CommitFile) || Has(paths, RerunFile)) return false;
        foreach (var name in new[] { ResetFile, PlanFile })
            if (File.Exists(Path.Combine(paths.Restore, name))) File.Delete(Path.Combine(paths.Restore, name));
        return true;
    }

    /// <summary>
    /// Resets the server, keeping nothing of what it held: every store, sign-in and paired device in the data folder,
    /// and in the keys folder Messenger's helper store, Google's browser profiles, the certificate, the Firebase files,
    /// the join pause and the Tailscale admin credential (it can change the server's owner's machines and access rules,
    /// and must not stay on hardware reset to be given away). Kept: the keys themselves and their id (a master key is
    /// never replaced), the devices' generation (a list from before the reset must never be taken back), the page's own
    /// key, the tailnet door's identity, and whatever <paramref name="keep"/> names in the data folder (the log, the
    /// lease, the run marker). A plan to restore waiting beside it is dropped: a reset is a fresh start.
    /// </summary>
    // TailscaleAdmin.FileName, in the project above this one.
    private const string TailscaleAdminFile = "tailscale-oauth.protected";
    private static RestoreOutcome Reset(ServerBackupPaths paths, IReadOnlySet<string> keep, TimeProvider time, Action<string> log)
    {
        // Cleared inside by name below, so never through a link into some other folder: refused before anything is
        // deleted, and the plan stays. The keys only where they sit inside the data folder (a PC's Server\Keys); a
        // Linux server's keys folder is a mount of its own, wherever it points.
        var keysInside = Path.GetFullPath(paths.Keys).StartsWith(Path.GetFullPath(paths.Data).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, NameComparison);
        if (keysInside && IsLink(paths.Keys) || IsLink(paths.Restore)) throw new IOException("A reset would follow a link out of the server's folders.");
        var removed = Clear(paths.Data, "", keep, Path.GetFileName(paths.Restore));
        if (!string.Equals(Path.GetFullPath(paths.Keys), Path.GetFullPath(paths.Data), StringComparison.Ordinal))
            foreach (var entry in new[] { "Messenger", "Google", "tls", "push", "join-requests-paused", TailscaleAdminFile }.Select(name => Path.Combine(paths.Keys, name)))
            {
                if (Directory.Exists(entry)) { Directory.Delete(entry, recursive: true); removed++; }
                else if (File.Exists(entry)) { File.Delete(entry); removed++; }
            }
        foreach (var entry in Directory.EnumerateFileSystemEntries(paths.Restore).ToList())
            if (Path.GetFileName(entry) is not (OutcomeFile or ResetFile)) { if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true); else File.Delete(entry); }
        var outcome = new RestoreOutcome(RestoreOutcomes.Reset, null, time.GetUtcNow());
        WriteOutcome(paths, outcome);
        // Last: a stop anywhere above leaves the plan, and the next start resets again from where it was.
        File.Delete(Path.Combine(paths.Restore, ResetFile));
        log($"server reset applied removed={removed}");
        return outcome;
    }

    // Everything in a folder except what keep names, by its path under the data folder with '/' between folders: a
    // folder holding a kept path is cleared around it (a PC's Server/Keys, inside the Server folder that otherwise
    // goes). A link is removed, never followed.
    private static int Clear(string folder, string prefix, IReadOnlySet<string> keep, string restoreName)
    {
        int removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToList())
        {
            var name = prefix + Path.GetFileName(entry);
            if (keep.Contains(name) || prefix.Length == 0 && (string.Equals(name, HostKeysMarker, NameComparison) || string.Equals(name, restoreName, NameComparison))) continue;
            var info = new DirectoryInfo(entry);
            var isFolder = info.Exists && info.LinkTarget is null;
            if (isFolder && keep.Any(kept => kept.StartsWith(name + "/", NameComparison)))
            {
                removed += Clear(entry, name + "/", keep, restoreName);
                continue;
            }
            if (isFolder) Directory.Delete(entry, recursive: true);
            else if (info.Exists) Directory.Delete(entry);
            else File.Delete(entry);
            removed++;
        }
        return removed;
    }

    // Names as the file system compares them: a PC's folders are found whatever their case.
    private static StringComparison NameComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsLink(string folder) => new DirectoryInfo(folder) is { Exists: true, LinkTarget: not null };

    // The data folder's copy of the keys' id (LinuxServerKeys.MarkerFile): kept, so the keys still meet their data
    // after a reset.
    private const string HostKeysMarker = "key.id";

    private static RestoreOutcome Ended(ServerBackupPaths paths, string planPath, RestoreOutcome outcome, Action<string> log)
    {
        try { File.Delete(planPath); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        WriteOutcome(paths, outcome);
        log($"server restore refused outcome={outcome.Outcome}");
        return outcome;
    }

    private static void TrySweep(ServerBackupPaths paths)
    {
        foreach (var staged in RestoreStaging.Folders(paths))
            try { if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    // Every new file in the staged folder, sealed with this server's protector, each store through its own part
    // (ServerBackupParts.cs); nothing outside it is touched. Returns the moves that put them in place.
    private static async Task<RestoreCommit> BuildAsync(ServerBackupPaths paths, IStateProtector protector, string file, RestorePlan plan, TimeProvider time,
        bool restorePagePassword, CancellationToken cancellationToken)
    {
        foreach (var staged in RestoreStaging.Folders(paths)) Directory.CreateDirectory(staged);
        var staging = new RestoreStaging(protector, paths, time.GetUtcNow());
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var reader = BackupFile.Open(stream, plan.Password);
        var format = ServerBackupContents.FormatOf(reader);
        if (format == BackupArchive.Format) return await BuildFromPcAsync(paths, reader, staging, cancellationToken).ConfigureAwait(false);
        if (format != ServerBackupArchive.Format) throw new BackupFileException(RetiredBackupFormats.Is(format) ? BackupFileFailure.Retired : BackupFileFailure.Unreadable);
        using var contents = ServerBackupContents.Open(reader);
        contents.Verify(cancellationToken);
        var identity = contents.ReadIdentity();

        var kept = await IdentityBackup.StageAsync(identity, staging, paths, plan, restorePagePassword).ConfigureAwait(false);
        await StateBackup.StageAsync(contents, staging, paths.State, cancellationToken).ConfigureAwait(false);
        SharedBackup.Stage(contents, staging, paths.Shared);
        HistoryBackup.Stage(contents, staging, paths.History);
        ArchiveBackup.Stage(contents, staging, paths.Archive, ServerBackupArchive.Parts.Archive, contents.ReadArchiveKeys());
        PhotosBackup.Stage(contents, staging, paths.Photos);
        ScheduledFilesBackup.Stage(contents, staging, paths.ScheduledFiles);
        // Messenger's history waits for Messenger to be signed in again.
        await MessengerBackup.StageAsync(staging, paths, contents.Manifest.Messenger, contents.ReadMessengerPages()).ConfigureAwait(false);
        await ServerBackupAccounts.StageAsync(contents, staging, paths).ConfigureAwait(false);

        // Read by the network server: an unknown token from now on may be a device that joined after this backup.
        await RestoredMark.WriteAsync(staging.Stage(paths.Restored), protector, staging.Now, contents.Manifest.Created).ConfigureAwait(false);
        // Whatever an earlier restore left waiting belongs to the server that was; this one's own is staged above.
        staging.Delete(Path.Combine(paths.Restore, PendingFolder));
        return staging.Commit(new(RestoreOutcomes.Restored, "server", staging.Now, kept, identity.Devices.Count - kept, staging.Held, staging.Rows, staging.Messages, staging.MessengerPages));
    }

    // A PC's backup: no identity. Its Messenger pages and its choices wait for the accounts they belong to.
    private static async Task<RestoreCommit> BuildFromPcAsync(ServerBackupPaths paths, Stream reader, RestoreStaging staging, CancellationToken cancellationToken)
    {
        using var contents = BackupContents.Open(reader);
        var local = contents.ReadLocal();
        await MessengerBackup.StageAsync(staging, paths, contents.Manifest.Messenger, contents.ReadPages()).ConfigureAwait(false);
        var plain = JsonSerializer.SerializeToUtf8Bytes(local, BackupArchive.Json);
        try { await staging.PutSealedAsync(PendingImports.PcLocalPath(paths), plain).ConfigureAwait(false); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
        cancellationToken.ThrowIfCancellationRequested();
        var count = local.State.Length + local.ChatPreferences.Length + local.ContactNames.Length;
        return staging.Commit(new(RestoreOutcomes.Restored, "pc", staging.Now, MessengerPages: staging.MessengerPages, PcRows: count));
    }

    // The deletes first, then the commit list again without them (so a resumed finish never deletes what a move has
    // since put there), then the moves, each made once: a file already moved (its staged copy gone, the target there)
    // is done. A store's old log goes only once the new store is in place, and again on a resumed finish: nothing opens
    // a store between the two (the server refuses to open while the list is there), so a log beside a moved store is
    // always the old one's. A failure here is thrown, never swept or called "nothing was changed": the list stays, and
    // the next start finishes it.
    private static void Finish(ServerBackupPaths paths, IStateProtector protector, RestoreCommit commit)
    {
        // Every move listed was staged (OnlyStaged), so one whose staged file is gone and whose place doesn't hold it
        // has lost the file: the restore is made again.
        if (commit.Moves.Any(move => !File.Exists(move.From) && !Made(move)))
            throw new RestoreLostException();
        // A move whose staged file is gone was made, and moves come only after the deletes: those were done, and done
        // again they would delete what the move put there (the pending folder's pages). The rewritten list's rename is
        // not on the disk until its folder is, and a power cut can lose it while a later move stays.
        if (commit.Deletes.Count > 0 && !commit.Moves.Any(move => !File.Exists(move.From)))
        {
            foreach (var path in commit.Deletes)
            {
                foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
                    if (File.Exists(file)) File.Delete(file);
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            DiskFlush.Folders(commit.Deletes.Select(path => Path.GetDirectoryName(path)!).Where(Directory.Exists));
            // On the disk before the rename, as the first write was: a list lost to a power cut after the deletions
            // would read as never begun.
            WritePrivateAsync(Path.Combine(paths.Restore, CommitFile), JsonSerializer.SerializeToUtf8Bytes(commit with { Deletes = [] })).GetAwaiter().GetResult();
            DiskFlush.Folders([paths.Restore]);
        }
        foreach (var move in commit.Moves)
        {
            if (File.Exists(move.From))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
                if (move.Sealed)
                {
                    // Unsealed only into its place: written whole beside the target, then moved over it, then the
                    // staged copy goes.
                    var plain = protector.UnprotectAsync(File.ReadAllBytes(move.From)).GetAwaiter().GetResult();
                    try { WritePrivateAsync(move.To, plain).GetAwaiter().GetResult(); }
                    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
                    // The target on the disk before its staged copy goes: the two are in different folders.
                    DiskFlush.Folder(Path.GetDirectoryName(move.To)!);
                    File.Delete(move.From);
                }
                else File.Move(move.From, move.To, overwrite: true);
            }
            if (move.Store)
                foreach (var leftover in new[] { move.To + "-wal", move.To + "-shm", move.To + "-journal" })
                    if (File.Exists(leftover)) File.Delete(leftover);
        }
        // Every move on the disk before the list goes: a list gone with a move still only in memory would read as a
        // restore finished.
        DiskFlush.Folders(commit.Moves.Select(move => Path.GetDirectoryName(move.To)!));
        WriteOutcome(paths, commit.Outcome);
        TrySweep(paths);
        foreach (var name in new[] { RerunFile, PlanFile, CommitFile })
            if (File.Exists(Path.Combine(paths.Restore, name))) File.Delete(Path.Combine(paths.Restore, name));
    }

    private static void WriteOutcome(ServerBackupPaths paths, RestoreOutcome outcome)
    {
        try
        {
            Directory.CreateDirectory(paths.Restore);
            var path = Path.Combine(paths.Restore, OutcomeFile);
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(outcome));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    // Written whole, flushed, and moved into place, private to the server's account off Windows.
    internal static async Task WritePrivateAsync(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(temporary, options))
        {
            await file.WriteAsync(bytes).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static Task WriteWholeAsync(string path, byte[] bytes) => WritePrivateAsync(path, bytes);
}
