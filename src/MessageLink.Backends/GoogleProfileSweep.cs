using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;

namespace MessageLink.App;

/// <summary>
/// At a server's start, before anything opens a profile: the kept Google browser profiles nothing names any more are
/// deleted. Each is a full Google sign-in. Only what is positively known to be unreferenced goes; a list of what is
/// named that can't be read deletes nothing. The Linux and Windows servers both sweep through here. Counts only.
/// </summary>
internal static class GoogleProfileSweep
{
    /// <summary>
    /// Google Voice's profiles: those no saved Voice session names go. Sessions that can't all be read keep every
    /// profile (<see cref="GoogleVoiceAccounts.SavedProfileIdsAsync"/>), and a number removed while its session
    /// couldn't be read leaves its profile for the next start that can.
    /// </summary>
    internal static async Task SweepVoiceAsync(IStateProtector protector, Action<string> log) =>
        SweepVoice(await GoogleVoiceAccounts.SavedProfileIdsAsync(protector).ConfigureAwait(false), log);

    /// <summary>Google Voice's sweep, given the profile ids its saved sessions name (null: they could not be read, so
    /// nothing is deleted).</summary>
    internal static void SweepVoice(IReadOnlySet<string>? named, Action<string> log)
    {
        if (named is null) { log($"browser sweep skipped reason=sessions_unreadable service={GoogleSignInProfile.VoiceService}"); return; }
        Sweep(GoogleSignInProfile.VoiceService, named, log);
    }

    internal static void Sweep(string service, string? keep, Action<string> log) => Sweep(service, keep is null ? new HashSet<string>() : new HashSet<string>(StringComparer.Ordinal) { keep }, log);

    internal static void Sweep(string service, IReadOnlySet<string> keep, Action<string> log)
    {
        if (GoogleSignInProfile.RootIsLink(service)) { log($"browser sweep skipped reason=linked service={service}"); return; }
        int kept = 0, removed = 0, left = 0, other = 0;
        foreach (var name in GoogleSignInProfile.Names(service))
        {
            if (keep.Contains(name)) { kept++; continue; }
            // Only what is shaped as a profile is ever deleted (TryOpen's rules: an opaque id, a real folder, never a
            // link).
            if (!GoogleSignInProfile.TryOpen(name, out _, service)) { other++; continue; }
            // One try: one held open (a browser not yet let go) waits for the next start rather than holding this one
            // up.
            GoogleSignInProfile.DeleteAsync(name, service, attempts: 1).GetAwaiter().GetResult();
            if (GoogleSignInProfile.TryOpen(name, out _, service)) left++;
            else removed++;
        }
        if (kept + removed + left + other > 0) log($"server google profiles service={service} kept={kept} removed={removed} left={left} other={other}");
    }
}
