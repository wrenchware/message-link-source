using System.Security.Cryptography;
using System.Text;

namespace MessageLink.App.Services;

internal sealed partial class ProviderAccounts
{
    internal static string Identity(string service, string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(service + ":" + value)));

    // Persist the binding before opening a device. A removed slot's identity remains reserved: restoring a backup
    // or reconnecting it must never attach its old drafts and sends to a different person.
    private async Task BindAsync(string? key, string service, string? identity, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (identity is null)
            {
                if (key is null) return; // Preserve the existing account's older session formats.
                throw new AccountRefusedException(AccountRefusal.NoIdentity);
            }
            var account = key is null ? null : ByKey(key, service);
            if (account?.Registration.Identity is { } kept && kept != identity)
                throw new AccountRefusedException(AccountRefusal.SameAccount);
            var legacy = service switch
            {
                "google" => await google.SavedIdentityAsync(),
                "messenger" => await messenger.SavedIdentityAsync(),
                _ => await instagram.SavedIdentityAsync()
            };
            var legacySaved = service switch { "google" => google.Files.SessionSaved, "messenger" => messenger.SessionSaved, _ => instagram.HasSavedSession };
            // A saved Messenger or Instagram session whose account can't be told, even by its second witness
            // (Messenger's saved list, Instagram's account folder), keeps the original slot for that account: another
            // one signing in would take over its server history and scheduled sends. Removing the account frees the
            // slot. Google's older pairings, which never named an account, still pair again here.
            if (key is null && service is "messenger" or "instagram" && legacySaved && legacy is null)
                throw new AccountRefusedException(AccountRefusal.SameAccount);
            if (key is not null && legacySaved && legacy is null)
                throw new AccountRefusedException(service == "google" ? AccountRefusal.GoogleNoIdentity : AccountRefusal.ReconnectFirst);
            if (key is null && legacy is not null && legacy != identity)
                throw new AccountRefusedException(AccountRefusal.SameAccount);
            if (key is not null && legacy == identity || accounts.Any(a => a.Registration.Service == service && a.Registration.Key != key
                && !a.Registration.Removed && a.Registration.Identity == identity))
                throw new AccountRefusedException(AccountRefusal.AlreadyAdded);
            if (account is not null && account.Registration.Identity is null)
            {
                var next = accounts.Select(a => a.Registration.Key == key ? a with { Registration = a.Registration with { Identity = identity } } : a).ToArray();
                await SaveAsync(next, token);
                Volatile.Write(ref accounts, next);
            }
        }
        finally { gate.Release(); }
    }
}
