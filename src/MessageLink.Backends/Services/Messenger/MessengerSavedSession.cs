namespace MessageLink.App.Services.Messenger;

// What a slot's saved Facebook session is, read once: nothing saved, its cookies, or a session still on this disk that
// can't be read, which only a new sign-in replaces. Whoever reads it (a launch, a recovery, a restart, a sign-in asking
// whose the slot is) decides from these three and nothing else.
internal abstract record MessengerSavedSession
{
    private MessengerSavedSession() { }

    internal static readonly MessengerSavedSession Nothing = new None();

    internal sealed record None : MessengerSavedSession;

    internal sealed record Usable(Dictionary<string, string> Cookies) : MessengerSavedSession;

    // Reason is a fixed word for the log: held (another program kept the file), denied (no permission), unsealed
    // (sealed elsewhere, or cut short), unparsed (not a session).
    internal sealed record Unusable(string Reason) : MessengerSavedSession;
}
