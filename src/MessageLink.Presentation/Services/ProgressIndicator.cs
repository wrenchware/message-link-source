namespace MessageLink.Presentation.Services;

// How long something is allowed to take before the interface admits it is taking time.
//
// Most of the work these indicators stand for finishes in well under a second: a conversation row reads its summary
// back after a receipt, an open conversation waits for a provider that is already nearly connected. A swirl that
// appears and vanishes inside that time does not read as progress — it reads as a flicker, or as something wrong
// with the row it appeared on, and it is the only part of the app that moves while nothing is happening.
//
// So progress waits. Work that finishes first is never announced at all, and work that is genuinely slow still says
// so, a little later, which is the only case where saying it was ever useful. Two seconds because that is roughly
// where waiting stops feeling instant and starts feeling like waiting — and because the alternative, tuning it per
// indicator, would give the same app several different ideas about how long is too long.
//
// Kept here rather than as a number in each view model so both of them mean the same thing by it, and so a check can
// read it.
public static class ProgressIndicator
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(2);

    // For the first seconds after launch every provider is restoring at once, and a recovery or reconnection notice
    // there announces the start-up itself rather than anything slow about one conversation. The user asked for none
    // within five seconds of starting. A recovery that begins inside it never shows its pill; the offline notice
    // still appears once the period has passed if the connection is still missing.
    public static readonly TimeSpan StartupQuiet = TimeSpan.FromSeconds(5);
    // The process start: the moment a module that reads the quiet through its own clock is given.
    public static DateTimeOffset Launched { get; } = LaunchTime();
    public static TimeSpan SinceLaunch => DateTimeOffset.UtcNow - Launched;
    // How much longer a notice waits so that it cannot appear inside the quiet period; zero once it has passed.
    public static TimeSpan QuietRemaining(TimeSpan quiet) => QuietRemaining(quiet, TimeProvider.System, Launched);
    // The same, read through a clock from a given launch moment, so a check can move time rather than wait.
    public static TimeSpan QuietRemaining(TimeSpan quiet, TimeProvider clock, DateTimeOffset launched) =>
        quiet - (clock.GetUtcNow() - launched) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;
    private static DateTimeOffset LaunchTime()
    {
        try { return new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero); }
        catch (Exception) { return DateTimeOffset.UtcNow; }
    }
}
