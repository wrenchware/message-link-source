using System.IO.Compression;
using MessageLink.App.Services.Backup;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;

namespace MessageLink.Server.Backup;

/// <summary>
/// Reads a server's stores into a backup payload ("What a server backup holds"), each through its own part
/// (ServerBackupParts.cs). Every value its server's key sealed is unsealed into the backup, which is itself sealed
/// under the backup's password; the restoring server seals each again with its own key. Each store is read in one
/// transaction (each store's own <c>ExportRaw</c>), the history's under its write-ahead log's snapshot, Messenger's
/// through the helper's own export.
/// </summary>
/// <remarks>
/// Left out, on purpose: every service's sign-in (the sessions, Google's browser profiles, Instagram's guard, Voice's
/// cookies), Messenger's encrypted-device database, the tailnet door's identity, the refused sends (<c>refused:</c>
/// rows) and the journal, and the caches and logs. A send in flight is never repeated by a restore, and a sign-in
/// restored beside the one still in use would be two clients on one device.
/// </remarks>
internal static class ServerBackupExport
{
    public static ServerBackupManifest Write(Stream payload, ServerBackupPaths paths, IStateProtector protector, BackupSettingsPart settings,
        IEnumerable<MessengerHistoryPage>? messenger, string? leftOut, string app, DateTimeOffset created, CancellationToken cancellationToken, IReadOnlyDictionary<string, IServerBackupMessenger>? additionalMessenger = null, ServerBackupProgress? progress = null)
    {
        ServerBackupManifest manifest;
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true))
        {
            var writing = new BackupWriting(zip, protector, progress, cancellationToken);
            // The server's identity first: what lets every device come back to it.
            IdentityBackup.Export(writing, paths, protector, settings);
            StateBackup.Export(writing, paths.State);
            // The scheduled messages' files before the rows that name them: a message made between the two is left out
            // by the restore (SharedBackup.Stage), and one gone between them leaves files the restored server removes,
            // as its id is retired with it.
            ScheduledFilesBackup.Export(writing, paths.ScheduledFiles, paths.Snapshots);
            SharedBackup.Export(writing, paths.Shared);
            progress?.Enter(ServerBackupSteps.History);
            var epoch = HistoryBackup.Export(writing, paths.History);
            if (Directory.Exists(paths.Snapshots)) Directory.Delete(paths.Snapshots, recursive: true);
            progress?.Enter(ServerBackupSteps.Archive);
            writing.PutJson(ServerBackupArchive.ArchiveEntry, ArchiveBackup.Export(writing, paths.Archive, ServerBackupArchive.Parts.Archive, paths.Snapshots, progress));
            progress?.Enter(ServerBackupSteps.Photos);
            PhotosBackup.Export(writing, paths.Photos, paths.Snapshots);
            // Messenger's history last: the helper's pages, as a PC backup holds them.
            progress?.Enter(ServerBackupSteps.Messenger);
            var summary = messenger is null ? null : MessengerBackup.Export(writing, messenger);
            var added = ServerBackupAccounts.Write(writing, paths, additionalMessenger);
            if (added.LeftOut is not null && leftOut != "failed") leftOut = added.LeftOut;
            manifest = new(ServerBackupArchive.Format, added.Accounts is null ? 1 : ServerBackupArchive.Version, Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)),
                created, app, epoch, writing.Counts, writing.Pages, summary, leftOut is "not_connected" or "failed" ? leftOut : summary is null ? leftOut : null) { Accounts = added.Accounts };
            // Last, as a PC backup's: only now are the counts known. A reader finds it through the ZIP's directory.
            writing.PutJson(ServerBackupArchive.ManifestEntry, manifest);
        }
        return manifest;
    }
}
