using MessageLink.Core.Backend;

namespace MessageLink.Presentation.Services;

// What a picture's failed read means for the tile showing it: wait for the connection, wait for the picture's message to
// be handed out ("not yet"), gone, or a failure somebody can retry. Decided here, away from the control, so the offline
// checks can hold it to its word.
public static class MediaAnswers
{
    public enum Verdict { Waiting, NotYet, Gone, Failed }

    // What a gone picture's words call the service, and whether that service's helper resolves a picture only after it has
    // handed out the picture's message in its current session (MediaNews). Google Voice fetches by id whatever the session,
    // so its "unavailable" means the picture is not there. Keyed by ProviderMedia's diagnostic name, and every provider in
    // that table has an entry: the contract harness checks it, so a fifth provider cannot quietly fall back to "gone".
    private static readonly Dictionary<string, (string Name, bool KnownOnlyThisSession)> Services = new(StringComparer.Ordinal)
    {
        ["google"] = ("Google Messages", true),
        ["messenger"] = ("Messenger", true),
        ["instagram"] = ("Instagram", true),
        ["voice"] = ("Google Voice", false),
    };

    public static bool Covers(string diagnostic) => Services.ContainsKey(diagnostic);

    // Whether "unavailable" from this picture's provider can mean only that its message has not been handed out yet.
    public static bool MayNotKnowYet(string? mediaId) =>
        Services.TryGetValue(ProviderMedia.DiagnosticFor(mediaId), out var service) && service.KnownOnlyThisSession;

    public static bool IsUnavailable(Exception failure) => failure is InvalidOperationException { Message: "media_unavailable" };

    // A not-yet picture asks again by itself only a few times, a while apart: its message being handed out (MediaNews),
    // a provider recovering (RetryIfFailed) or the tile being drawn again are what it really waits for. Every media tile's
    // schedule, a GIF clip's and the gallery's link thumbnails' included (owner, 2026-11-29). An answer for a
    // message the helper has not seen is local to the helper (1-2 ms for Google, 32 ms for Instagram with the disk cache
    // in front), so these cost nothing on the account.
    public static readonly TimeSpan[] NotYetDelays = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    // A wait the provider ends by itself: still connecting, or a sign-in being renewed invisibly (BackendException.Waits).
    // Instagram also answered AuthenticationRequired while it was reconnecting at launch (2026-10-02), which put a warning
    // and Retry on a reel card for the three seconds it took; a refused sign-in looks the same from here, and is shown
    // once the bounded waiting is over. Null for anything that is not worth waiting for.
    public static string? WaitReason(Exception failure) => failure switch
    {
        BackendException { Waits: true } => "connecting",
        BackendException { Failure: BackendFailure.AuthenticationRequired } => "signin",
        _ => null,
    };

    // What a failed read comes to. Evidence: the picture's own message had been handed out before the read began.
    public static Verdict Judge(Exception failure, string? mediaId, bool evidence) =>
        IsUnavailable(failure) ? MayNotKnowYet(mediaId) && !evidence ? Verdict.NotYet : Verdict.Gone
        : WaitReason(failure) is not null ? Verdict.Waiting
        : Verdict.Failed;

    // How long the media viewer waits before asking again, or null to show its failure now. The viewer gave up on the first
    // "unavailable", so a photo opened from a tile whose message the helper had not handed out yet failed where the tile
    // itself would have waited (2026-10-12). It does not know the picture's message, so there is no evidence of having been
    // handed out: a provider that resolves ids only per session is "not yet" for as many tries as the tiles make.
    public static TimeSpan? ViewerRetryDelay(Exception failure, string? mediaId, int tries) =>
        Judge(failure, mediaId, false) == Verdict.NotYet && tries >= 0 && tries < NotYetDelays.Length ? NotYetDelays[tries] : null;

    // The words for a picture its service no longer holds, naming that service. "Google Messages" stood on every
    // provider's gone picture, Instagram's and Messenger's included.
    public static string GoneText(string? mediaId) =>
        Services.TryGetValue(ProviderMedia.DiagnosticFor(mediaId), out var service)
            ? $"This photo is no longer stored by {service.Name}."
            : "This photo is no longer available.";

    // A not-yet picture says so only in its tooltip and accessible name: nothing is wrong, and nothing is drawn over it.
    public const string NotYetText = "This picture hasn't loaded yet.";
}
