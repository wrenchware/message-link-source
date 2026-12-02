using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// Google Voice's rows in a server's account list, the same on Windows and Linux: each listed number as it stands, then
/// each saved number that didn't come back at the start, as not connected with Remove beside it, named by the number
/// its saved session holds when that can still be read.
/// </summary>
internal static class VoiceAccountRows
{
    /// <param name="savedNumber">The number a saved session holds, by key, or null when it can't be read; null when the
    /// host can't read saved sessions.</param>
    public static async Task<IReadOnlyList<ServerAccount>> OfAsync(IGoogleVoiceAccounts voice, Func<string, Task<string?>>? savedNumber)
    {
        var listed = voice.Accounts;
        var rows = listed.Select(account => new ServerAccount(ServerAccountProviders.GoogleVoice,
            account.Connected ? ServerAccountStates.Connected : ServerAccountStates.Saved, Removable: true, account.Key, account.Number)).ToList();
        foreach (var key in voice.KnownAccountKeys.Where(key => listed.All(account => account.Key != key)))
            rows.Add(new(ServerAccountProviders.GoogleVoice, ServerAccountStates.Saved, Removable: true, key,
                savedNumber is null ? null : await savedNumber(key).ConfigureAwait(false)));
        return rows;
    }
}
