using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server.Network;

/// <summary>
/// Everything the server's page is made from, given at once (<see cref="ServerPage.Create"/>): what the host hands it,
/// and the few timings a check shortens. The page holds it for as long as it runs and never changes it, so a page is
/// whole from its first request, and a check can build one with no listener at all.
/// </summary>
internal sealed record ServerPageParts(string KeysFolder, DeviceRegistry Devices, PairingCodes Pairing, JoinRequests Joins, Func<string> Fingerprint, TimeProvider Time,
    Action<string> Log)
{
    /// <summary>The password set where the server was installed; none leaves the page off, unless <see cref="Setup"/>
    /// lets the first run choose one.</summary>
    public string? Password { get; init; }
    public IServerAdmin? Admin { get; init; }
    public IServerLogs? Logs { get; init; }
    public TailnetBoard? Tailnet { get; init; }
    public ServerPage.Pushes? Pushes { get; init; }
    public IWholeHistory? History { get; init; }
    public ServerPageBackups? Backups { get; init; }
    /// <summary>The server's first run (<see cref="ServerPageSetup"/>); null once it has been set up.</summary>
    public ServerPageSetup? Setup { get; init; }

    /// <summary>The folders the Storage card measures (the data and the keys); none shows no card.</summary>
    public IReadOnlyList<string> StorageFolders { get; init; } = [];

    /// <summary>The host's services, whose browser sign-ins the page offers. Without them every service says where to
    /// connect it instead.</summary>
    public ProtocolServices? SignIns { get; init; }

    /// <summary>Whether a device has a connection open now. One that has is another device of the same name, never an
    /// old entry of the one asking.</summary>
    public Func<string, bool>? DeviceOnline { get; init; }

    /// <summary>Takes a one-time code from Message Link (<see cref="NetworkServerOptions.OnceSignIn"/>); null on a host
    /// without one.</summary>
    public Func<string?, bool>? OnceSignIn { get; init; }

    /// <summary>A signed-in browser on this PC needs no password again
    /// (<see cref="NetworkServerOptions.DesktopTrust"/>, decided in <see cref="PasswordAgain"/>).</summary>
    public bool DesktopTrust { get; init; }

    /// <summary>Reset server signs the tailnet door's node out first
    /// (<see cref="NetworkServerOptions.ResetLeavesTailnet"/>).</summary>
    public bool ResetLeavesTailnet { get; init; }

    /// <summary>How long a password typed once stands for the steps that ask for it again
    /// (<see cref="PasswordAgain.Grace"/>).</summary>
    public TimeSpan PasswordGrace { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Opens a service's sign-in on this PC's desktop (<see cref="NetworkServerOptions.DesktopSignIn"/>); null
    /// on every other server.</summary>
    public Func<string, bool>? DesktopSignIn { get; init; }
    public Func<string, string?, Func<bool>, Task<MessageLink.App.Services.NativeAuthenticationStart>>? DesktopAccountSignIn { get; init; }

    /// <summary>Hermes as the page sets it up (<see cref="NetworkServerOptions.Hermes"/>); null shows none.</summary>
    public IHermesAccount? Hermes { get; init; }

    /// <summary>The report tokens the page turns on and off (<see cref="NetworkServerOptions.Reports"/>); null shows no
    /// Reports line.</summary>
    public IAgentReports? Reports { get; init; }

    /// <summary>The port the server's door listens on, once it does (the Windows server's report code names
    /// it).</summary>
    public Func<int>? ListenPort { get; init; }

    /// <summary>curl's pin for this server's public key (<see cref="ReportInstaller.PublicKeyPin"/>).</summary>
    public string? PublicKeyPin { get; init; }

    /// <summary>Whether this server runs in a container: Hermes in a container beside it reaches it by its container
    /// name, which the setup command then tries.</summary>
    public bool InContainer { get; init; }

    /// <summary>How often a running sign-in checks the page is still signed in (a sign-out anywhere ends it).</summary>
    public TimeSpan SignInRecheck { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>For the checks: told the path of each route a request reached, before its answer runs.</summary>
    public Action<string>? Answering { get; init; }
}
