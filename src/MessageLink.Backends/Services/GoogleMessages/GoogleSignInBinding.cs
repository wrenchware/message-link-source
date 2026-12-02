using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

/// <summary>
/// What a hand-over sign-in's cookie jar says about how Google bound the session. Switching the sign-in browser's own
/// binding off for a server does not work (Google then issues no timestamp cookie, and Google Messages refuses the
/// sign-in), so nothing here changes how any sign-in browser is created.
/// </summary>
internal static class GoogleSignInBinding
{
    /// <summary>Whether the jar holds <c>__Secure-1PSIDRTS</c>, which may mark a bound session: a fixed word, never a
    /// value.</summary>
    public static string RtsWord(IEnumerable<GoogleProfileCookie> jar) =>
        jar.Any(cookie => cookie.Name == "__Secure-1PSIDRTS") ? "rts=yes" : "rts=no";
}
