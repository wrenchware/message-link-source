using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Messenger;

namespace MessageLink.Server.Backup;

/// <summary>
/// The accounts saved in this data root, as a start asks before a restore or a reset (<see cref="ServerRestore.StartAsync"/>): read from their files alone, since
/// nothing is open yet. The same on a PC's server and a Linux one.
/// </summary>
internal static class SavedSessions
{
    /// <summary>An account Reset server signs out before it is applied; Google Messages is unpaired by the reset itself.</summary>
    public static bool SignedInForReset() => MessengerBackend.HasSavedSession || GoogleVoiceAccounts.HasSavedSessions
        || MessageLink.Storage.InstagramSessionStore.Exists(AppPaths.Combine("Instagram"));

    /// <summary>Any account: a restore never goes onto a server with one signed in.</summary>
    // Google Messages second, as the Linux server asked: a saved pairing refuses the restore before Voice's folders are walked, which can throw (review, 2026-11-30).
    public static bool SignedIn() => MessengerBackend.HasSavedSession || GoogleSessionProfile.HasSavedSession || GoogleVoiceAccounts.HasSavedSessions
        || MessageLink.Storage.InstagramSessionStore.Exists(AppPaths.Combine("Instagram"));
}
