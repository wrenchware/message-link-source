using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.App.Services.Backup;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Storage;
using Parts = MessageLink.Server.Backup.ServerBackupArchive.Parts;

namespace MessageLink.Server.Backup;

// Each store's share of a server backup, both ways: what its export writes (ServerBackupExport) and how its restore
// stages it back (ServerRestore), so what a store carries is said once. The order each side calls them in is the
// backup's (identity first, Messenger last), but no part reads another's.

/// <summary>A server backup being written: the payload each part writes into, the server's key to unseal its values
/// with, and the counts the manifest keeps.</summary>
internal sealed class BackupWriting(ZipArchive zip, IStateProtector protector, ServerBackupProgress? progress, CancellationToken token)
{
    public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Pages { get; } = new(StringComparer.Ordinal);
    public ServerBackupProgress? Progress => progress;
    public CancellationToken Token => token;
    public byte[] Open(byte[] sealedBytes) => protector.UnprotectAsync(sealedBytes).GetAwaiter().GetResult();
    public void Put(string entry, byte[] content) => ServerBackupArchive.Put(zip, entry, content);
    public void PutJson<T>(string entry, T value) => Put(entry, JsonSerializer.SerializeToUtf8Bytes(value, ServerBackupArchive.Json));
    public PartWriter<T> Part<T>(string part) => new(this, part);
}

/// <summary>state.db's part: the rows a PC backup carries (<see cref="LocalStateBackup.Categories"/>), and nothing else
/// of it.</summary>
internal static class StateBackup
{
    private static readonly string[] Carried = [.. LocalStateBackup.Categories.Keys.Select(category => category + ":")];

    public static void Export(BackupWriting writing, string store)
    {
        var part = writing.Part<PlainRow>(Parts.State);
        foreach (var (key, sealedBytes) in SqlitePrivateStateStore.ReadSealed(store, Carried))
        {
            var value = writing.Open(sealedBytes);
            part.Add(new(key, value), value.Length);
        }
        part.Complete();
    }

    public static async Task StageAsync(ServerBackupContents contents, RestoreStaging staging, string store, CancellationToken token)
    {
        var state = new SqlitePrivateStateStore(staging.Stage(store, store: true), staging.Protector);
        foreach (var row in contents.ReadPart<PlainRow>(Parts.State))
            if (Carried.Any(prefix => row.Key.StartsWith(prefix, StringComparison.Ordinal)) && await state.AddAsync(row.Key, row.Value, token).ConfigureAwait(false)) staging.Rows++;
    }
}

/// <summary>The shared state's part: live rows but the refused sends, and the ids it has retired for good; restored
/// under a new epoch, every scheduled send held.</summary>
internal static class SharedBackup
{
    // Sends whose outcome is unknown are never replayed elsewhere. Under the name before protocol 35 as well, which a
    // backup made by an older server holds them under if it holds them at all.
    private static readonly string[] LeftOut = [Protocol.SharedCategories.Refused + ":", Protocol.SharedCategories.RefusedBefore + ":"];
    private static bool Carries(string key) => !LeftOut.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal));

    public static void Export(BackupWriting writing, string store)
    {
        var (rows, retired) = SharedStateStore.ReadSealed(store, writing.Token);
        var shared = writing.Part<PlainRow>(Parts.Shared);
        foreach (var row in rows.Where(row => Carries(row.Key)))
        {
            var value = writing.Open(row.Sealed);
            shared.Add(new(row.Key, value, row.Since), value.Length);
        }
        shared.Complete();
        var retiredRows = writing.Part<RetiredRow>(Parts.Retired);
        foreach (var (id, at) in retired) retiredRows.Add(new(id, at), id.Length);
        retiredRows.Complete();
    }

    public static void Stage(ServerBackupContents contents, RestoreStaging staging, string store)
    {
        var rows = new List<SharedStateStore.SealedRow>();
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        // The files are read before the rows (ServerBackupExport): a message made between the two is in the rows
        // without its files, and is left out, as it was only being made.
        var files = ScheduledFilesBackup.Held(contents);
        foreach (var row in contents.ReadPart<PlainRow>(Parts.Shared).Where(row => Carries(row.Key)))
        {
            var value = row.Value;
            if (ServerScheduledSends.FilePlacesOf(row.Key, value) is { Count: > 0 } places && !(files.TryGetValue(ServerScheduledSends.IdOf(row.Key, value)!, out var kept) && places.All(kept.Contains)))
                continue;
            if (ServerScheduledSends.HeldByRestore(row.Key, value, staging.Now) is { } held) { value = held; staging.Held++; }
            rows.Add(new(row.Key, staging.Seal(value), row.Since));
            sizes[row.Key] = value.Length;
            staging.Rows++;
        }
        var retired = contents.ReadPart<RetiredRow>(Parts.Retired).Select(row => (row.Id, row.At)).ToList();
        SharedStateStore.CreateRestored(staging.Stage(store, store: true), rows, row => sizes[row.Key], retired, staging.Now);
    }

    /// <summary>How many scheduled messages the backup would bring back, for the restore's review.</summary>
    public static int Scheduled(ServerBackupContents contents) =>
        contents.ReadPart<PlainRow>(Parts.Shared).Count(row => Carries(row.Key) && ServerScheduledSends.IsRowKey(row.Key));
}

/// <summary>The whole history's part: its rows as kept, and its key unsealed, so the restoring server seals that key
/// with its own under a new epoch.</summary>
internal static class HistoryBackup
{
    /// <summary>Writes the part; the history's epoch, or null when it holds nothing yet.</summary>
    public static string? Export(BackupWriting writing, string store)
    {
        var progress = writing.Progress;
        var chats = writing.Part<HistoryRawChat>(Parts.HistoryChats);
        var messages = writing.Part<HistoryRawMessage>(Parts.HistoryMessages);
        var listed = writing.Part<HistoryRawRow>(Parts.HistoryRows);
        var head = HistoryDatabase.ExportRaw(store, chat => { chats.Add(chat, chat.Payload.Length); progress?.Moved(chat.Payload.Length); },
            message => { messages.Add(message, message.Payload.Length); progress?.Moved(message.Payload.Length); },
            row => { listed.Add(row, row.Payload.Length); progress?.Moved(row.Payload.Length); }, writing.Token);
        HistoryPart? history = head is { } found ? new(writing.Open(found.SealedKey), found.Epoch, found.Seq) : null;
        writing.PutJson(ServerBackupArchive.HistoryEntry, history);
        chats.Complete();
        messages.Complete();
        listed.Complete();
        return history?.Epoch;
    }

    public static void Stage(ServerBackupContents contents, RestoreStaging staging, string store)
    {
        if (contents.ReadHistory() is not { } history)
        {
            staging.Delete(store);
            return;
        }
        using var import = HistoryDatabase.ImportRaw(staging.Stage(store, store: true), staging.Seal(history.Key));
        foreach (var chat in contents.ReadPart<HistoryRawChat>(Parts.HistoryChats)) import.Chat(chat);
        foreach (var message in contents.ReadPart<HistoryRawMessage>(Parts.HistoryMessages)) { import.Message(message); staging.Messages++; }
        foreach (var row in contents.ReadPart<HistoryRawRow>(Parts.HistoryRows)) import.Row(row);
        import.Complete(history.Seq);
    }
}

/// <summary>A Google search archive's part, the server's own or an added account's: its records as kept, each profile's
/// key unsealed.</summary>
internal static class ArchiveBackup
{
    // The archive keeps a rollback journal, so it is copied whole first (StoreSnapshot) and the copy read: a writer
    // waits only for the copy, never for the compressing and encrypting.
    public static List<BackupArchiveKey> Export(BackupWriting writing, string store, string part, string snapshots, ServerBackupProgress? progress)
    {
        var keys = new List<BackupArchiveKey>();
        var records = writing.Part<ArchiveRawRecord>(part);
        MessageArchive.ExportRaw(store, (profile, sealedKey) => keys.Add(new(profile, writing.Open(sealedKey))),
            record => { records.Add(record, record.Payload.Length); progress?.Moved(record.Payload.Length); }, snapshots, writing.Token);
        records.Complete();
        return keys;
    }

    public static void Stage(ServerBackupContents contents, RestoreStaging staging, string store, string part, IEnumerable<BackupArchiveKey> keys)
    {
        using var archive = MessageArchive.ImportRaw(staging.Stage(store, store: true));
        foreach (var profile in keys) archive.Profile(profile.Profile, staging.Seal(profile.Key));
        foreach (var record in contents.ReadPart<ArchiveRawRecord>(part)) archive.Record(record);
        archive.Complete();
    }
}

/// <summary>The saved photos' part, unsealed (their owners too); copied whole before it is read, as the search archive
/// is.</summary>
internal static class PhotosBackup
{
    public static void Export(BackupWriting writing, string store, string snapshots)
    {
        var photos = writing.Part<BackupPhoto>(Parts.Photos);
        var references = writing.Part<BackupPhotoRef>(Parts.PhotoRefs);
        SavedPhotoStore.ExportRaw(store, (key, sealedBytes, kept) =>
        {
            var bytes = writing.Open(sealedBytes);
            photos.Add(new(key, bytes, kept), bytes.Length);
            writing.Progress?.Moved(bytes.Length);
        }, (reference, photo, sealedOwner) => references.Add(new(reference, photo, Encoding.UTF8.GetString(writing.Open(sealedOwner))), 128), snapshots, writing.Token);
        photos.Complete();
        references.Complete();
    }

    public static void Stage(ServerBackupContents contents, RestoreStaging staging, string store)
    {
        using var photos = SavedPhotoStore.ImportRaw(staging.Stage(store, store: true));
        foreach (var photo in contents.ReadPart<BackupPhoto>(Parts.Photos)) photos.Photo(photo.Key, staging.Seal(photo.Bytes), photo.Bytes.Length, photo.Kept);
        foreach (var reference in contents.ReadPart<BackupPhotoRef>(Parts.PhotoRefs)) photos.Reference(reference.Ref, reference.Photo, staging.Seal(Encoding.UTF8.GetBytes(reference.Owner)));
        photos.Complete();
    }
}

/// <summary>
/// The scheduled messages' files, unsealed; copied whole before it is read, as the saved photos are. A restore holds
/// every scheduled message as not sent (HeldByRestore), and these come back beside it whole.
/// </summary>
internal static class ScheduledFilesBackup
{
    /// <summary>The most of a file one row of the part holds: a page then stays well under what a reader takes, its
    /// bytes being base64 in JSON. The harness sets it small.</summary>
    internal static int Piece { get; set; } = ServerBackupArchive.PageBytes;

    public static void Export(BackupWriting writing, string store, string snapshots)
    {
        var files = writing.Part<BackupScheduledFile>(Parts.ScheduledFiles);
        ScheduledFileStore.ExportRaw(store, (id, place, sealedBytes, pending) =>
        {
            var bytes = writing.Open(sealedBytes);
            for (var offset = 0; offset < bytes.Length || offset == 0; offset += Piece)
            {
                var piece = bytes.AsSpan(offset, Math.Min(Piece, bytes.Length - offset)).ToArray();
                files.Add(new(id, place, offset, piece, pending), piece.Length);
                if (bytes.Length == 0) break;
            }
        }, snapshots, writing.Token);
        files.Complete();
    }

    /// <summary>Every message whose files the backup holds, and the places it holds for each.</summary>
    public static Dictionary<string, HashSet<int>> Held(ServerBackupContents contents)
    {
        var held = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var file in contents.ReadPart<BackupScheduledFile>(Parts.ScheduledFiles))
            if (file.Offset == 0) (held.TryGetValue(file.Id, out var places) ? places : held[file.Id] = []).Add(file.Place);
        return held;
    }

    // Pieces come in the order they were written (a file's in order of offset): each file is joined, then kept sealed.
    // A piece out of its place is a damaged backup.
    public static void Stage(ServerBackupContents contents, RestoreStaging staging, string store)
    {
        using var files = ScheduledFileStore.ImportRaw(staging.Stage(store, store: true));
        (string Id, int Place, bool Pending)? current = null;
        using var joined = new MemoryStream();
        void Flush()
        {
            if (current is not { } done) return;
            var bytes = joined.ToArray();
            files.File(done.Id, done.Place, staging.Seal(bytes), bytes.LongLength, done.Pending);
            joined.SetLength(0);
            current = null;
        }
        foreach (var piece in contents.ReadPart<BackupScheduledFile>(Parts.ScheduledFiles))
        {
            if (current is not { } at || at.Id != piece.Id || at.Place != piece.Place)
            {
                Flush();
                if (piece.Offset != 0) throw new InvalidDataException("The backup's scheduled files are damaged.");
                current = (piece.Id, piece.Place, piece.Pending);
            }
            if (piece.Offset != joined.Length) throw new InvalidDataException("The backup's scheduled files are damaged.");
            joined.Write(piece.Bytes);
        }
        Flush();
        files.Complete();
    }
}

/// <summary>Messenger's history: the helper's pages as a PC backup holds them; restored as pages that wait for
/// Messenger to be signed in again (<see cref="PendingImports"/>).</summary>
internal static class MessengerBackup
{
    /// <summary>The server's own Messenger account's pages, in the order the helper exported them, with what the last
    /// one counted.</summary>
    public static BackupMessengerSummary Export(BackupWriting writing, IEnumerable<MessengerHistoryPage> pages)
    {
        string? account = null;
        var number = 0;
        foreach (var page in pages)
        {
            writing.Token.ThrowIfCancellationRequested();
            if (page.Number != number || account is not null && page.Account != account) throw new InvalidDataException("messenger_sequence");
            account = page.Account;
            var raw = Encoding.UTF8.GetBytes(page.Raw.GetRawText());
            writing.Put(BackupArchive.PageEntry(number++), raw);
            writing.Progress?.Moved(raw.Length);
            if (page.IsLast) return new(account, number, Exported(page.Raw));
        }
        throw new InvalidDataException("messenger_incomplete");
    }

    /// <summary>What the last page says it exported, by kind.</summary>
    public static Dictionary<string, int> Exported(JsonElement last)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (last.TryGetProperty("exported", out var section) && section.ValueKind == JsonValueKind.Object)
            foreach (var count in section.EnumerateObject())
                if (count.Value.ValueKind == JsonValueKind.Number && count.Value.TryGetInt32(out var value)) counts[count.Name] = value;
        return counts;
    }

    /// <summary>Each page sealed into its own file, with the account it belongs to: taken in once Messenger is signed
    /// in again. The pages staged.</summary>
    public static async Task<int> StageAsync(RestoreStaging staging, ServerBackupPaths paths, BackupMessengerSummary? summary, IEnumerable<JsonElement> pages, string? slot = null)
    {
        if (summary is null) return 0;
        var number = 0;
        foreach (var page in pages)
            await staging.PutSealedAsync(PendingImports.MessengerPagePath(paths, number++, slot), Encoding.UTF8.GetBytes(page.GetRawText())).ConfigureAwait(false);
        await staging.PutAsync(PendingImports.MessengerAccountPath(paths, slot), JsonSerializer.SerializeToUtf8Bytes(new PendingImports.MessengerPending(summary.Account, number))).ConfigureAwait(false);
        staging.MessengerPages += number;
        return number;
    }
}

/// <summary>
/// The server's identity: certificate and key, devices, push, the Firebase files, the join pause, the space key, the
/// page's password and the backup's own settings, unsealed into the backup; staged sealed with the restoring server's
/// key, less the devices the person chose to forget.
/// </summary>
internal static class IdentityBackup
{
    public static ServerIdentityPart Export(BackupWriting writing, ServerBackupPaths paths, IStateProtector protector, BackupSettingsPart settings)
    {
        var identity = Read(paths, protector, settings);
        writing.PutJson(ServerBackupArchive.IdentityEntry, identity);
        writing.Counts["devices"] = identity.Devices.Count;
        return identity;
    }

    /// <summary>The server's identity as it is now, unsealed.</summary>
    internal static ServerIdentityPart Read(ServerBackupPaths paths, IStateProtector protector, BackupSettingsPart settings)
    {
        byte[]? Opened(string path) => File.Exists(path) ? protector.UnprotectAsync(File.ReadAllBytes(path)).GetAwaiter().GetResult() : null;
        string? Text(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
        var devices = new List<BackupDevice>();
        long generation = 0;
        if (Opened(paths.Devices) is { } list)
        {
            using var document = JsonDocument.Parse(list);
            var root = document.RootElement;
            // A list from before generations is a bare array.
            var items = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("devices");
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("generation", out var written)) generation = written.GetInt64();
            devices.AddRange(items.Deserialize<List<BackupDevice>>(ServerBackupArchive.Json) ?? []);
        }
        JsonElement? push = Opened(paths.Push) is { } registrations ? JsonSerializer.Deserialize<JsonElement>(registrations) : null;
        string? space = null;
        if (Opened(paths.Space) is { } spaceFile)
        {
            using var document = JsonDocument.Parse(spaceFile);
            space = document.RootElement.TryGetProperty("LocalKey", out var key) ? key.GetString() : null;
        }
        // The project's files where the server reads them: the keys folder's, or the data folder's push folder when the
        // keys folder has none.
        var project = File.Exists(Path.Combine(paths.PushProject, ServerBackupPaths.FirebaseSettings)) ? paths.PushProject : Path.Combine(paths.Data, "push");
        string? settingsFile = Text(Path.Combine(project, ServerBackupPaths.FirebaseSettings)), accountFile = Text(Path.Combine(project, ServerBackupPaths.FirebaseAccount));
        if (settingsFile is null || accountFile is null) settingsFile = accountFile = null;
        // A Windows server keeps the certificate's key sealed to its user (TlsKeySealed); the backup holds it unsealed,
        // as it holds every other secret.
        var tlsKey = paths.TlsKeySealed && Opened(paths.TlsKey) is { } openedKey ? Encoding.UTF8.GetString(openedKey) : paths.TlsKeySealed ? null : Text(paths.TlsKey);
        return new(Text(paths.TlsCertificate), tlsKey, generation, devices, push, settingsFile, accountFile, File.Exists(paths.JoinPause), space, settings,
            Text(paths.PagePassword));
    }

    /// <summary>Stages the identity, and the backup's own settings with the password just used, so the restored server
    /// goes on backing up under the tag it had. The devices kept.</summary>
    public static async Task<int> StageAsync(ServerIdentityPart identity, RestoreStaging staging, ServerBackupPaths paths, RestorePlan plan, bool restorePagePassword)
    {
        // The certificate and its key: every device that pinned it reconnects by itself. The key first, as the
        // certificate's own writer does; unsealed into its place, except where the host keeps it sealed (a Windows
        // server, TlsKeySealed): there the staged, sealed bytes are the file.
        if (identity.Certificate is { Length: > 0 } certificate && identity.CertificateKey is { Length: > 0 } key)
        {
            await staging.PutSealedAsync(paths.TlsKey, Encoding.UTF8.GetBytes(key), unsealInPlace: !paths.TlsKeySealed).ConfigureAwait(false);
            await staging.PutAsync(paths.TlsCertificate, Encoding.UTF8.GetBytes(certificate)).ConfigureAwait(false);
        }

        // The devices, less those the person chose to forget, numbered past whatever this server's keys folder last
        // recorded so the list is never taken for a rollback.
        var forget = plan.Forget.ToHashSet(StringComparer.Ordinal);
        var kept = identity.Devices.Where(device => !forget.Contains(device.Id) && !forget.Contains("*")).ToList();
        var recorded = 0L;
        try { if (File.Exists(paths.DevicesGeneration)) _ = long.TryParse(File.ReadAllText(paths.DevicesGeneration).Trim(), out recorded); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        var generation = Math.Max(recorded, identity.DevicesGeneration) + 1;
        var list = new JsonObject
        {
            ["generation"] = generation,
            ["devices"] = JsonSerializer.SerializeToNode(kept, ServerBackupArchive.Json),
        };
        await staging.PutSealedAsync(paths.Devices, Encoding.UTF8.GetBytes(list.ToJsonString())).ConfigureAwait(false);
        await staging.PutAsync(paths.DevicesGeneration, Encoding.ASCII.GetBytes(generation.ToString(System.Globalization.CultureInfo.InvariantCulture))).ConfigureAwait(false);
        // Each phone's push address: the network host lets go of a forgotten device's at its start.
        if (identity.Push is { } push) await staging.PutSealedAsync(paths.Push, Encoding.UTF8.GetBytes(push.GetRawText())).ConfigureAwait(false);
        else staging.Delete(paths.Push);
        if (identity.FirebaseSettings is { } settingsFile && identity.FirebaseAccount is { } accountFile)
        {
            await staging.PutAsync(Path.Combine(paths.PushProject, ServerBackupPaths.FirebaseSettings), Encoding.UTF8.GetBytes(settingsFile)).ConfigureAwait(false);
            await staging.PutSealedAsync(Path.Combine(paths.PushProject, ServerBackupPaths.FirebaseAccount), Encoding.UTF8.GetBytes(accountFile), unsealInPlace: true).ConfigureAwait(false);
        }
        if (identity.JoinPaused) await staging.PutAsync(paths.JoinPause, "paused"u8.ToArray()).ConfigureAwait(false);
        else staging.Delete(paths.JoinPause);
        // The key the shared state is filed under travels with its rows: without it every row would be orphaned by the
        // next key served.
        if (identity.SpaceKey is { Length: > 0 } spaceKey)
            await staging.PutSealedAsync(paths.Space, JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, LocalKey = spaceKey })).ConfigureAwait(false);
        else staging.Delete(paths.Space);
        // The page's password as the old server's first run chose it (a hash), staged sealed as the other secrets are.
        // Not when this server's password is in its environment, which wins anyway; and a backup without one leaves
        // this server's as it is, so nobody is locked out of the page.
        if (restorePagePassword && identity.PagePassword is { Length: > 0 } pagePassword)
            await staging.PutSealedAsync(paths.PagePassword, Encoding.UTF8.GetBytes(pagePassword), unsealInPlace: true).ConfigureAwait(false);

        if (identity.Backup is { } backup)
        {
            var settings = new BackupSettings(Enabled: backup.Enabled, Install: BackupFolder.IsInstallTag(backup.Install) ? backup.Install : null, MessengerKept: backup.MessengerKept,
                PasswordSetAt: staging.Now);
            await staging.PutAsync(paths.BackupSettings, JsonSerializer.SerializeToUtf8Bytes(settings)).ConfigureAwait(false);
        }
        var password = Encoding.UTF8.GetBytes(plan.Password);
        try { await staging.PutSealedAsync(paths.BackupPassword, password).ConfigureAwait(false); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(password); }
        return kept.Count;
    }
}
