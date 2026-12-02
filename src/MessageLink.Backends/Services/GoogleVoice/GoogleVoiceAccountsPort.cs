using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleVoice;

// The Voice accounts behind IGoogleVoiceAccounts, so a window (or a remote client, later) manages them without holding
// GoogleVoiceAccounts. Every call is the manager's own; nothing here decides anything.
internal sealed class GoogleVoiceAccountsPort(GoogleVoiceAccounts voice) : IGoogleVoiceAccounts
{
    public IReadOnlyList<GoogleVoiceAccountState> Accounts => [.. voice.Accounts.Select(Snapshot)];
    public IReadOnlyList<string> KnownAccountKeys => voice.KnownAccountKeys;

    public event EventHandler? Changed
    {
        add => voice.Changed += value;
        remove => voice.Changed -= value;
    }

    public Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default) => voice.RestoreAsync(cancellationToken);

    public async Task<GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default) =>
        Snapshot(await voice.AddAsync(cookies, profileId, cancellationToken));

    public Task SignOutAsync(string key) => voice.SignOutAsync(key);

    private static GoogleVoiceAccountState Snapshot(GoogleVoiceAccount account) =>
        new(account.Key, account.Number, account.State, account.ConversationCount, account.IsConnected);
}
