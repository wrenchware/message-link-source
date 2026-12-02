using MessageLink.Core.Backend;

namespace MessageLink.App.Services;

/// <summary>Why a sign-in was refused for the account it signed in with (<see cref="ProviderAccounts"/>' binding, or
/// Google's helper renewing another account's pairing).</summary>
internal enum AccountRefusal { NoIdentity, SameAccount, ReconnectFirst, GoogleNoIdentity, AlreadyAdded, GoogleWrongAccount }

/// <summary>
/// An account refusal: its sentence tells the person what to do, so every face that ends a sign-in (the server page,
/// the desktop's sign-in window) shows it as it is, and logs <see cref="Word"/>, never the sentence. Every other
/// failure keeps its face's generic line: a provider's message may carry a URL or a credential, so faces relay this
/// type, never a message they recognize.
/// </summary>
internal sealed class AccountRefusedException(AccountRefusal refusal) : BackendException(FailureOf(refusal), Sentence(refusal))
{
    public AccountRefusal Refusal { get; } = refusal;

    public string Word => WordOf(Refusal);

    /// <summary>The refusal a <see cref="Word"/> names, for a face that carries the word (a redirect's query) rather
    /// than the exception.</summary>
    internal static AccountRefusal? FromWord(string word) => Enum.GetValues<AccountRefusal>().Cast<AccountRefusal?>().FirstOrDefault(refusal => WordOf(refusal!.Value) == word);

    private static string WordOf(AccountRefusal refusal) => refusal switch
    {
        AccountRefusal.NoIdentity => "no_identity",
        AccountRefusal.SameAccount => "same_account",
        AccountRefusal.ReconnectFirst => "reconnect_first",
        AccountRefusal.GoogleNoIdentity => "google_no_identity",
        AccountRefusal.AlreadyAdded => "already_added",
        AccountRefusal.GoogleWrongAccount => "google_wrong_account",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };

    private static BackendFailure FailureOf(AccountRefusal refusal) => refusal is AccountRefusal.SameAccount or AccountRefusal.AlreadyAdded or AccountRefusal.GoogleWrongAccount
        ? BackendFailure.AuthenticationRequired : BackendFailure.Unsupported;

    internal static string Sentence(AccountRefusal refusal) => refusal switch
    {
        AccountRefusal.NoIdentity => "The service did not provide a stable account identity.",
        AccountRefusal.SameAccount => "Sign in with the same account. To use another account, choose Add account.",
        AccountRefusal.ReconnectFirst => "Reconnect the existing account before adding another account.",
        AccountRefusal.GoogleNoIdentity => "The existing Google Messages pairing has no stable account identity. Adding another account is unavailable with this pairing.",
        AccountRefusal.AlreadyAdded => "This account is already added. Use its Sign in again option.",
        AccountRefusal.GoogleWrongAccount => "Sign in with the same Google account already paired with this app.",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };
}
