using MessageLink.GoogleMessages.Spike;

namespace MessageLink.App.Services;

/// <summary>
/// One service's helper as its backend starts, greets and restarts it: which executable, the protocol its hello must
/// say and the service's own refusal of one that says another, and the seal and restart target every restart uses. The
/// backend keeps which helper is its current one and everything it says to it after hello; this owns how one comes to
/// be running. The process behind it is the launcher's: a helper beside the application
/// (<see cref="HelperProcesses"/>), or a stand-in the harness answers for, so a backend's start, restart and seal are
/// tested without any process.
/// </summary>
internal sealed class HelperSupervisor(string executable, int protocol, Func<Exception> outOfDate, string? arguments = null, IHelperLauncher? launcher = null)
{
    private readonly IHelperLauncher launch = launcher ?? HelperProcesses.Launcher;

    /// <summary>The helper's file name without its suffix: gmessages-helper, messenger-helper, gvoice-helper or
    /// instagram-helper.</summary>
    public string Executable => executable;
    /// <summary>The protocol this build speaks with the helper, as its hello says it.</summary>
    public int Protocol => protocol;
    /// <summary>Whether the helper is installed where it is started from.</summary>
    public bool Installed => launch.Installed(executable);

    /// <summary>
    /// Starts the helper and gives it the connection scope it serves, when it has one: only a scoped helper is a
    /// service's own in Connection health (HelperConnection.Scope). Nothing has been said to it yet; the caller adopts
    /// its events, then greets it.
    /// </summary>
    public async Task<HelperConnection> StartAsync(string? scope, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var started = await launch.StartAsync(executable, arguments, environment, cancellationToken);
        if (scope is not null) started.Scope = scope;
        return started;
    }

    /// <summary>The helper's hello. One that names another protocol, or none, is refused in the service's words, before
    /// anything else is asked of it.</summary>
    public async Task GreetAsync(HelperConnection helper, CancellationToken cancellationToken)
    {
        var hello = await helper.CallAsync("hello", null, cancellationToken);
        if (hello.ValueKind != System.Text.Json.JsonValueKind.Object || !hello.TryGetProperty("protocol", out var spoken)
            || spoken.ValueKind != System.Text.Json.JsonValueKind.Number || !spoken.TryGetInt32(out var said) || said != protocol) throw outOfDate();
    }

    /// <summary>
    /// Stops <paramref name="helper"/> taking calls for a restart that closes it next. Unforced, only while no call
    /// someone else would see is under way; forced with a mark, only while none has begun since the mark was read;
    /// forced alone, whatever is in flight. False, with nothing changed, when it may not.
    /// </summary>
    public static bool Seal(HelperConnection helper, bool force, string? through) =>
        force ? through is null || helper.SealThrough(through) : helper.SealIfIdle();

    /// <summary>Connection health's Restart for a service's helper: its sends in flight and mark read from whichever
    /// helper is current.</summary>
    public static IHelperRestartTarget Target(string name, Func<HelperConnection?> current, Func<string?> refusal, Func<bool, string?, Task<string?>> restart)
        => new HelperRestartTarget(name, refusal, () => current()?.OwnMutationsInFlight ?? 0, () => current()?.OwnMutationMark, restart);
}

/// <summary>Where a helper's process comes from: the executable beside the application, or a stand-in.</summary>
internal interface IHelperLauncher
{
    bool Installed(string executable);
    Task<HelperConnection> StartAsync(string executable, string? arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken);
}
