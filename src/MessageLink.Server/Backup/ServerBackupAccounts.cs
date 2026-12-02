using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Storage;

namespace MessageLink.Server.Backup;

internal sealed record BackupAccountPart(ProviderAccounts.Registration Account, List<BackupArchiveKey> ArchiveKeys,
    BackupMessengerSummary? Messenger, int MessengerPages);

// Only the registry's immutable bindings and history are exported. No file-tree copy: session, browser, guard and
// encrypted-device stores must never slip into an archive because a provider added another file beside its history.
internal static class ServerBackupAccounts
{
    internal static string Root(ServerBackupPaths paths, string slot) => Path.Combine(paths.Data, "ProviderAccounts", slot);
    internal static string Registry(ServerBackupPaths paths) => Path.Combine(paths.Data, "ProviderAccounts", "registry.protected");

    internal static bool HasSessions(ServerBackupPaths paths, bool includeGoogle = true)
    {
        var root = Path.Combine(paths.Data, "ProviderAccounts");
        if (!Directory.Exists(root)) return false;
        // Names and existence only: restore never opens session contents to decide whether they must be signed out.
        foreach (var slot in Directory.EnumerateDirectories(root))
        {
            if (!AccountNamespace.ValidKey(Path.GetFileName(slot))) continue;
            if ((File.GetAttributes(slot) & FileAttributes.ReparsePoint) != 0) return true;
            if (File.Exists(Path.Combine(slot, "Messenger", "session.protected")) || File.Exists(Path.Combine(slot, "Instagram", "active.protected"))
                || includeGoogle && File.Exists(Path.Combine(slot, "GoogleMessagesSpike", "session.protected"))) return true;
        }
        return false;
    }

    internal static void Validate(ServerBackupManifest manifest)
    {
        var accounts = manifest.Accounts ?? [];
        if (accounts.Count > 256 || accounts.Any(a => a is null || a.Account is null || a.ArchiveKeys is null) || accounts.Select(a => a.Account.Key).Distinct().Count() != accounts.Count
            || accounts.Any(a => a.Account.Pending || !AccountNamespace.ValidKey(a.Account.Key) || a.Account.Service is not ("google" or "messenger" or "instagram")
                || a.Account.Identity is { } id && (id.Length != 64 || !id.All(char.IsAsciiHexDigitLower))
                || a.MessengerPages < 0 || a.MessengerPages > 100000
                || a.Messenger is { } m && (m.Pages < 1 || m.Counts is null || m.Pages != a.MessengerPages || m.Account is not { Length: 32 } || !m.Account.All(char.IsAsciiHexDigitLower) || a.Account.Service != "messenger" || a.Account.Identity is not { } identity || m.Account != identity[..32])))
            throw new BackupFileException(BackupFileFailure.Unreadable);
    }

    /// <summary>The added accounts' registry, each one's search archive and its Messenger pages, staged; the registry
    /// removed when the backup had none.</summary>
    internal static async Task StageAsync(ServerBackupContents contents, RestoreStaging staging, ServerBackupPaths paths)
    {
        if (contents.Manifest.Accounts is not { } added)
        {
            staging.Delete(Registry(paths));
            return;
        }
        await staging.PutSealedAsync(Registry(paths), JsonSerializer.SerializeToUtf8Bytes(added.Select(a => a.Account).ToArray())).ConfigureAwait(false);
        foreach (var account in added)
        {
            ArchiveBackup.Stage(contents, staging, Path.Combine(Root(paths, account.Account.Key), "archive.db"), ServerBackupArchive.AccountPart(account.Account.Key), account.ArchiveKeys);
            await MessengerBackup.StageAsync(staging, paths, account.Messenger, contents.ReadMessengerPages(account), account.Account.Key).ConfigureAwait(false);
        }
    }

    internal static (List<BackupAccountPart>? Accounts, string? LeftOut) Write(BackupWriting writing, ServerBackupPaths paths, IReadOnlyDictionary<string, IServerBackupMessenger>? messenger)
    {
        if (!File.Exists(Registry(paths))) return (null, null);
        var token = writing.Token;
        var plain = writing.Open(File.ReadAllBytes(Registry(paths)));
        ProviderAccounts.Registration[] registrations;
        try { registrations = JsonSerializer.Deserialize<ProviderAccounts.Registration[]>(plain) ?? throw new InvalidDataException("account_registry"); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
        var result = registrations.Where(r => !r.Pending).Select(r => new BackupAccountPart(r, [], null, 0)).ToList();
        // Validate path components before opening any account store.
        Validate(new("", 2, "", default, "", null, [], [], null, null) { Accounts = result });
        string? leftOut = null;
        for (var index = 0; index < result.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var part = result[index];
            var slot = part.Account.Key;
            part.ArchiveKeys.AddRange(ArchiveBackup.Export(writing, Path.Combine(Root(paths, slot), "archive.db"), ServerBackupArchive.AccountPart(slot), paths.Snapshots, progress: null));
            if (part.Account.Service != "messenger" || part.Account.Removed) continue;
            if (messenger?.GetValueOrDefault(slot) is not { Connected: true } source)
            {
                if (part.Account.Identity is not null && leftOut != "failed") leftOut = "not_connected";
                continue;
            }
            var number = 0;
            string? account = null, cursor = null;
            BackupMessengerSummary? summary = null;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var page = source.ExportPageAsync(cursor, token).GetAwaiter().GetResult();
                    if (page.Number != number || part.Account.Identity is { } bound && page.Account != bound[..32] || account is not null && account != page.Account) throw new InvalidDataException("messenger_sequence");
                    account = page.Account;
                    writing.Put(ServerBackupArchive.AccountMessengerPage(slot, number++), Encoding.UTF8.GetBytes(page.Raw.GetRawText()));
                    if (page.IsLast)
                    {
                        var exported = new Dictionary<string, int>();
                        if (!page.Raw.TryGetProperty("exported", out var values)) throw new InvalidDataException("messenger_incomplete");
                        if (values.ValueKind == JsonValueKind.Object)
                            foreach (var value in values.EnumerateObject()) exported[value.Name] = value.Value.GetInt32();
                        summary = new(account, number, exported);
                        break;
                    }
                    if (string.IsNullOrEmpty(page.Next) || page.Next == cursor) throw new InvalidDataException("messenger_cursor");
                    cursor = page.Next;
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { leftOut = "failed"; }
            finally { try { source.EndExportAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch (Exception) { } }
            result[index] = part with { Messenger = summary, MessengerPages = number };
        }
        return (result, leftOut);
    }
}
