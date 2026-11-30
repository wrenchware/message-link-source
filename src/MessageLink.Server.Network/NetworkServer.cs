using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.Protocol;

namespace MessageLink.Server.Network;

/// <summary>
/// The host's door on the network: Kestrel on one TCP port, HTTPS only (there is no plain listener at all), and one route,
/// <c>GET /v1/socket</c>, a WebSocket carrying the protocol's text frames (<see cref="WebSocketFrameChannel"/>, 4 MiB cap) to a
/// <see cref="ProtocolDispatcher"/> of its own over the one server, as the pipe's <c>ServerPipe</c> does. Beside it, when the owner set a password, the server's own page
/// (<see cref="ServerPage"/>, a few paths of server-made HTML). Everything else is 404; there are no files.
/// <para>
/// An upgrade is admitted by a device token (<c>Authorization: Bearer</c>, <see cref="DeviceRegistry"/>) or by the open pairing code
/// (<see cref="NetworkPairing.Header"/>, <see cref="PairingCodes"/>), which only ever reaches <see cref="PairingSession"/>. Nothing is reachable without one.
/// A request that is refused gets its status and the connection is closed, logged as <c>protocol connection refused reason=token|pairing|handshake</c>,
/// each reason's first and then one in a hundred of it (<see cref="DoorRefusals"/>); the way in is <see cref="DoorAdmission"/>'s. A pairing code tried too soon is answered 429 without being looked at (<c>reason=pairing_paced</c>,
/// <see cref="PairingCodes"/>). No more than <see cref="NetworkServerOptions.MaxPending"/> connections may be in the door at once (not yet through TLS and
/// an admitted upgrade), and no more than <see cref="NetworkServerOptions.MaxPendingPerAddress"/> of them from one address; one past either is dropped
/// unread (<c>protocol connection dropped reason=pending|pending_address</c>, likewise). Kestrel and the WebSocket layer are given no log provider, so
/// nothing a peer sends reaches a log.
/// </para>
/// <para>
/// With <see cref="NetworkServerOptions.RelaySocket"/> a second listener, a Unix socket for the server's door on the owner's tailnet, serves the same routes behind the
/// same TLS and door, each connection first naming its tailnet device (<see cref="TailnetRelay"/>; one without a good line is dropped, <c>reason=relay</c>).
/// </para>
/// </summary>
internal sealed partial class NetworkServer : IAsyncDisposable
{
    /// <summary>How long a peer has for TLS, and then for the request head; what a peer holds a place in the door with.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long each step of a stop waits (closing the connections, then the server), as the pipe's.</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);

    private const string DoorKey = "messages.door";
    private const string RelayKey = "messages.relay";
    private const string PageDoorKey = "messages.page-door";
    private const int MaxRequestHead = 8 * 1024;

    /// <summary>A connection let in with a device token, as the serving delegate gets it.</summary>
    internal sealed class Admitted(string deviceId, WebSocketFrameChannel channel, IPairedDevices devices)
    {
        public string DeviceId { get; } = deviceId;
        public WebSocketFrameChannel Channel { get; } = channel;
        /// <summary>This connection's <c>devices.*</c>: the server's devices, with this one marked as the one asking.</summary>
        public IPairedDevices Devices { get; } = devices;
        /// <summary>Set by whatever serves the connection: refuse new requests from now on (see <see cref="ProtocolDispatcher.BeginDraining"/>).</summary>
        public Action? BeginDraining { get; set; }
        /// <summary>Set by whatever serves the connection: completes once every request it accepted has been answered.</summary>
        public Func<Task>? WhenAnswered { get; set; }

        /// <summary>Admission order across the server: the oldest connection of a device is the lowest.</summary>
        public long Serial { get; init; }

        /// <summary>The address the connection came from (none through the tailnet's door, whose connections all come from the door), for the page.</summary>
        public string? Address { get; init; }
        public bool ViaTailnet { get; init; }

        private int ending;

        /// <summary>Whether <see cref="End"/> has been called: this connection is being answered out and closed.</summary>
        public bool Ending => Volatile.Read(ref ending) != 0;

        // Answers what was accepted (a revoke's own answer among them), then closes: the device's next upgrade is refused.
        public void End()
        {
            if (Interlocked.Exchange(ref ending, 1) != 0) return;
            BeginDraining?.Invoke();
            _ = Task.Run(async () =>
            {
                try { if (WhenAnswered is { } answered) await answered().WaitAsync(StopWait).ConfigureAwait(false); }
                catch (Exception) { }
                Channel.Close();
            });
        }
    }

    // Holds a connection's place in the door (and its address's) until it is admitted or gone, whichever is first.
    // Which door a connection waits in: the home network's port, the tailnet relay, or the page socket (browsers on the tailnet name), each with its own places.
    private enum Waiting { Home, Relay, Page }

    private sealed class DoorTicket(NetworkServer host, string source, Waiting door)
    {
        private int left;
        public long Arrived { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public void Leave()
        {
            if (Interlocked.Exchange(ref left, 1) != 0) return;
            Interlocked.Decrement(ref host.Places(door));
            host.LeaveSource(source);
        }
    }

    private readonly NetworkServerOptions options;
    private readonly Action<string> log;
    private readonly Func<Admitted, Task> serve;
    private readonly string version;
    private readonly X509Certificate2 certificate;
    private readonly DeviceRegistry devices;
    private readonly PairingCodes pairing;
    private readonly JoinRequests joins;
    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentDictionary<Admitted, bool> connections = new();
    private readonly Dictionary<string, int> pendingBySource = new(StringComparer.Ordinal);
    private readonly Action? flush;
    private readonly Timer pairingCheck;
    private readonly ServerPage? page;
    private WebApplication? app;
    // The tailnet relay's connections wait in a door of their own: machines on the home network that hold the port's places can't keep the phones out.
    // The page socket's browsers wait in a third, so a browser on the PC that also runs Message Link can't hold that PC's places in the relay's door.
    private int pending, relayPending, pagePending, dropped, stopped;

    private ref int Places(Waiting door)
    {
        if (door == Waiting.Page) return ref pagePending;
        if (door == Waiting.Relay) return ref relayPending;
        return ref pending;
    }
    private readonly DoorRefusals refusals = new();
    private long admissions;
    private volatile bool draining;
    // Under its own lock: the push notifier can be added after the start, when pushes are turned on from the page.
    private readonly List<IAsyncDisposable> owns = [];
    private bool ownsClosed;

    /// <summary>The server's pushes as they are now, for the harness; null on a server started without them.</summary>
    internal PushSwitch? Pushes { get; private set; }

    /// <summary>How the server's pushes are doing, for the harness; null on a server started without them.</summary>
    internal PushHealth? PushHealth { get; private set; }

    /// <summary>Each device's push address and reports of a missing app, for the harness; null on a host started without them.</summary>
    internal PushRegistry? PushRegistrations { get; private set; }

    /// <summary>Contacts saved through the phone (protocol 29), for the harness; null on a server started without them.</summary>
    internal PhoneContactsQueue? PhoneContacts { get; private set; }

    /// <summary>Raised with a device's id once it has been removed.</summary>
    internal event Action<string>? DeviceRevoked { add => devices.Revoked += value; remove => devices.Revoked -= value; }

    /// <summary>Something that lives as long as the server and stops with it (the push notifier).</summary>
    internal void Own(IAsyncDisposable owned)
    {
        lock (owns)
        {
            if (!ownsClosed) { owns.Add(owned); return; }
        }
        // Added as the server stopped: it stops at once.
        _ = owned.DisposeAsync().AsTask();
    }

    private NetworkServer(NetworkServerOptions options, Func<Admitted, Task> serve, string version, X509Certificate2 certificate, DeviceRegistry devices, Action? flush,
        IServerAdmin? admin, IServerLogs? logs, ServerPage.Pushes? pushes, IWholeHistory? history, ProtocolServices? signIns)
    {
        this.options = options; log = options.Log; this.serve = serve; this.version = version; this.certificate = certificate; this.devices = devices; this.flush = flush;
        pairing = new PairingCodes(options.Time, log, options.ShowCode);
        joins = new JoinRequests(options.Time, log, Path.Combine(options.KeysFolder ?? options.DataFolder, "join-requests-paused"));
        var keys = options.KeysFolder ?? options.DataFolder;
        // The first run: with no password where the server was installed, the page sets one up; its setup code is shown as a pairing code is.
        var setup = options.FirstRun
            ? new ServerPageSetup(options.ShowCode, options.Tailnet is { Enabled: true } ? new TailscaleAdmin(keys, options.Protector, log, options.TailscaleHandler) : null)
            : null;
        var parts = new ServerPageParts(keys, devices, pairing, joins, () => Fingerprint, options.Time, log)
        {
            Password = options.PagePassword, Admin = admin, Logs = logs, Tailnet = options.Tailnet, Pushes = pushes, History = history, Backups = options.Backups, Setup = setup,
            StorageFolders = [options.DataFolder, keys], SignIns = signIns, DeviceOnline = DeviceOnline, PasswordGrace = options.PasswordGrace,
            // The Windows server on its own PC (ServerPage.Desktop.cs).
            OnceSignIn = options.OnceSignIn, DesktopTrust = options.DesktopTrust, ResetLeavesTailnet = options.ResetLeavesTailnet,
            DesktopSignIn = options.DesktopSignIn, DesktopAccountSignIn = options.DesktopAccountSignIn,
            Hermes = options.Hermes, Reports = options.Reports, ListenPort = () => Port, PublicKeyPin = ReportInstaller.PublicKeyPin(certificate),
            // In a container, Hermes in another container on the same network reaches the server by its container name, which the setup command tries.
            InContainer = options.InContainer ?? File.Exists("/.dockerenv"),
        };
        page = ServerPage.Create(options.PageParts?.Invoke(parts) ?? parts);
        // A browser can't pin the page's self-signed certificate, so an impostor's warning would look like the real one. The fingerprint goes to the
        // server's own output (docker logs), written as Chrome and Edge show it in the certificate viewer, for the owner to compare once.
        if (page is not null && options.ShowCode is { } showPrint)
            showPrint("server page certificate sha256=" + string.Join(' ', Fingerprint.ToUpperInvariant().Chunk(2).Select(pair => new string(pair))));
        devices.Revoked += EndDevice;
        devices.Restored = options.Restored;
        // Real time, whatever clock the codes expire by: the check itself reads that clock (a test calls CheckPairing after moving it).
        pairingCheck = new Timer(_ => CheckPairing(), null, PairingCheckEvery, PairingCheckEvery);
    }

    /// <summary>How often the server looks for an unpaired server whose code has expired (and opens a new one).</summary>
    public static readonly TimeSpan PairingCheckEvery = TimeSpan.FromSeconds(30);

    /// <summary>The port it listens on (the one asked for, or the one taken when that was 0).</summary>
    public int Port { get; private set; }

    /// <summary>What Kestrel says it listens on: one <c>https://</c> address.</summary>
    public IReadOnlyList<string> Addresses { get; private set; } = [];

    /// <summary>The certificate's SHA-256 as lowercase hex: what a client pins.</summary>
    public string Fingerprint => NetworkEndpoint.Fingerprint(certificate);

    /// <summary>curl's pin for the certificate's public key, which the reports' setup command carries.</summary>
    internal string PublicKeyPin => ReportInstaller.PublicKeyPin(certificate);

    /// <summary>How many connections are in the door now, and how many were let go unread because it was full.</summary>
    public int Pending => Volatile.Read(ref pending) + Volatile.Read(ref relayPending) + Volatile.Read(ref pagePending);
    public int Dropped => Volatile.Read(ref dropped);

    /// <summary>How many requests have been refused at the door.</summary>
    public int Refused => refusals.Total;

    /// <summary>How many admitted devices' connections are open now.</summary>
    public int Connections => connections.Count;

    /// <summary>Raised when <see cref="Connections"/> changes, from the thread that changed it.</summary>
    public event Action? ConnectionsChanged;

    internal DeviceRegistry Devices => devices;
    internal PairingCodes Pairing => pairing;
    internal JoinRequests Joins => joins;
    internal bool HasPage => page is not null;
    internal ServerPage? Page => page;
    private bool DeviceOnline(string device) => connections.Keys.Any(connection => connection.DeviceId == device && !connection.Ending);

    /// <summary>Opens a new pairing code in place of any other and logs it (<c>server pairing code=</c>): what an integrator's <c>--pair</c> does on a server that is running.</summary>
    public string IssuePairingCode() => pairing.Issue();

    /// <summary>
    /// A server with no device paired and no code open opens a new one: nobody can reach it until something pairs, and a code that ran out must not need a
    /// restart (which reconnects the accounts) to replace. Runs every <see cref="PairingCheckEvery"/>.
    /// </summary>
    internal void CheckPairing()
    {
        if (Volatile.Read(ref stopped) != 0 || draining) return;
        try
        {
            if (devices.Count == 0 && !pairing.Open) pairing.Issue();
            // Requests to join that ran out end here too, within a check of their time.
            joins.Sweep();
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Serves <paramref name="host"/> on the network: a dispatcher per admitted connection, every one over the server's services and its one journal, so a
    /// client that comes back finds what it started. Makes the certificate and opens a pairing code on the way when they are needed (see
    /// <see cref="NetworkServerOptions"/>).
    /// </summary>
    public static Task<NetworkServer> StartAsync(ProtocolServer host, NetworkServerOptions options, CancellationToken cancellationToken = default) =>
        StartAsync(host.Services, host.Journal, host.Version, options with
        {
            Hermes = options.Hermes ?? host.HermesSetup,
            Reports = options.Reports ?? host.HermesSetup as MessageLink.Core.Services.IAgentReports,
        }, cancellationToken);

    /// <summary>The same, over services and a journal given directly (the harness serves fakes this way).</summary>
    public static async Task<NetworkServer> StartAsync(ProtocolServices services, OperationJournal journal, string version, NetworkServerOptions options,
        CancellationToken cancellationToken = default)
    {
        var served = new ProtocolCallStats("protocol served", options.Log);
        // Each device's push address, and which of its connections are in front, so a push goes only to a phone not showing the app.
        // The device list is read first, so a push address counts only while its device is paired.
        Directory.CreateDirectory(options.DataFolder);
        var devices = await DeviceRegistry.LoadAsync(options.DataFolder, options.Protector, options.Time, options.Log, options.KeysFolder).ConfigureAwait(false);
        var pushes = await PushRegistry.LoadAsync(options.DataFolder, options.Protector, options.Log, devices.Has).ConfigureAwait(false);
        // Pushes as they are now: on from the start with the folder's files, or turned on later from the server's page.
        var pushSwitch = new PushSwitch(options.Push, options.PushFolder, options.Log, options.PushHandler);
        // How they are doing, for the page's card and push.status.
        var health = new PushHealth(options.Time, options.Log);
        var presence = new DevicePresence();
        // Contacts saved through the phone (protocol 29): the phone that saves them is woken with its own push, kind contacts, and every open device hears the signal.
        var contacts = await PhoneContactsQueue.LoadAsync(options.DataFolder, options.Protector, devices.Has,
            id => devices.List(null).FirstOrDefault(device => device.Id == id)?.Name, presence.Connected, presence.InFront,
            (id, urgent) => WakeForContactsAsync(pushSwitch, pushes, health, id, urgent, options.Log),
            () => services.Events?.AppendSignal(new AccountSignal(AccountSignals.PhoneContacts)), options.Time, options.Log).ConfigureAwait(false);
        var host = await StartAsync(admitted =>
        {
            var dispatcher = new ProtocolDispatcher(admitted.Channel, services with
            {
                Devices = admitted.Devices,
                Push = new DevicePush(() => pushSwitch.Current, pushes, admitted.DeviceId, health, () => devices.List(null), options.Time),
                PhoneContacts = new DevicePhoneContacts(contacts, admitted.DeviceId),
                ClientState = presence.For(admitted.DeviceId, services.ClientState),
            }, version, served, options.Log, journal)
            {
                Greeted = hello => devices.Describe(admitted.DeviceId,
                    new DeviceSystem(hello.Client, hello.App, hello.Os, hello.OsVersion, hello.Model, admitted.Address, admitted.ViaTailnet)),
            };
            admitted.BeginDraining = dispatcher.BeginDraining;
            admitted.WhenAnswered = dispatcher.WhenAnsweredAsync;
            presence.Opened(dispatcher, admitted.DeviceId);
            var run = dispatcher.Start();
            _ = run.ContinueWith(_ => presence.Closed(dispatcher), TaskScheduler.Default);
            return run;
        }, version, options, cancellationToken, served.Flush, services.Admin, services.Logs, devices, new ServerPage.Pushes(pushSwitch, pushes, health, contacts), services.WholeHistory,
            // Signing in on the page runs through the same sign-ins as every connection's (services.SignIns).
            signIns: services).ConfigureAwait(false);
        host.DeviceRevoked += device =>
        {
            _ = pushes.RemoveAsync(device, "device_removed");
            health.Forget(device);
            _ = contacts.ForgetAsync(device);
        };
        host.PhoneContacts = contacts;
        host.Pushes = pushSwitch;
        host.PushHealth = health;
        host.PushRegistrations = pushes;
        // Another project's files: every phone's address was the old project's, so each is forgotten and signs up again (at once when it is open: below).
        pushSwitch.ProjectChanged += changedAt =>
        {
            foreach (var registration in pushes.All().Where(registration => registration.At < changedAt)) _ = pushes.RemoveAsync(registration.DeviceId, "project_changed", registration.Token);
        };
        // Pushes turned on, or the files replaced: the reports of a missing app were about the old files, and every open phone of 27 or later is told to ask
        // for the offer again, so it signs up now rather than at its next connection.
        pushSwitch.Installed += () =>
        {
            _ = pushes.ClearMissingAsync();
            if (services.Events is { } announced)
            {
                announced.AppendSignal(new AccountSignal(AccountSignals.Push));
                options.Log("push announced");
            }
        };
        if (services.Events is { } events && services.Chats is { } chats && services.Sender is { } sender)
        {
            // Started once pushes are on, at the start or when the page turns them on, and sending through the switch, so new files take over at once.
            var started = 0;
            PushNotifier? notifier = null;
            void Start()
            {
                if (Interlocked.Exchange(ref started, 1) == 0) host.Own(notifier = new PushNotifier(events, chats, sender, pushes, pushSwitch, presence.InFront, options.Log, services.SharedState,
                    quietFor: presence.AtAnotherDevice, health: health));
                if (services.Scheduled is ServerScheduledSends schedule) schedule.OnHeld(chatId => notifier?.ScheduledHeld(chatId));
            }
            // Two days without a good backup: every phone signed up for notifications is told; with none, nobody is, and the backup asks again later.
            if (options.Backups?.Service is { } backup) backup.StaleNotice = _ => Task.FromResult(notifier?.BackupStale() > 0);
            pushSwitch.TurnedOn += Start;
            if (pushSwitch.Current is not null) Start();
        }
        return host;
    }

    // A phone that saves contacts woken to take what waits (protocol 29): kind contacts, which names nothing, sealed to its key like every push. A phone built before it
    // opens it and does nothing. Whether one went; a phone Google says is gone is forgotten, as the notifier does.
    private static async Task<bool> WakeForContactsAsync(PushSwitch transport, PushRegistry registry, PushHealth health, string deviceId, bool urgent, Action<string> log)
    {
        try
        {
            if (transport.Current is null || registry.Get(deviceId) is not { } device || !registry.Paired(deviceId)) return false;
            if (await PushNotifier.DeliverAsync(new PushMessage(1, "contacts", ""), device, transport, registry, health, urgent, PushCollapse.None).ConfigureAwait(false)
                is not { } result) return false;
            log($"push sent kind=contacts outcome={result.Outcome.ToString().ToLowerInvariant()}{(urgent ? " urgent=yes" : "")}");
            return result.Outcome == PushOutcome.Sent;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            log($"push send failed kind=contacts type={failure.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// The door alone: <paramref name="serve"/> gets each admitted connection and returns what completes when it is done. It must set the connection's
    /// <see cref="Admitted.BeginDraining"/> and <see cref="Admitted.WhenAnswered"/> before it first awaits, or a revoke and a stop simply close it.
    /// </summary>
    /// <param name="loaded">The paired devices, when the caller has read them already (the push registrations are judged by them); otherwise read here.</param>
    internal static async Task<NetworkServer> StartAsync(Func<Admitted, Task> serve, string version, NetworkServerOptions options, CancellationToken cancellationToken = default,
        Action? flush = null, IServerAdmin? admin = null, IServerLogs? logs = null, DeviceRegistry? loaded = null, ServerPage.Pushes? pushes = null, IWholeHistory? history = null,
        ProtocolServices? signIns = null)
    {
        if (!IPAddress.TryParse(options.BindAddress, out var address)) throw new ArgumentException("The bind address is not an IP address.", nameof(options));
        Directory.CreateDirectory(options.DataFolder);
        var devices = loaded ?? await DeviceRegistry.LoadAsync(options.DataFolder, options.Protector, options.Time, options.Log, options.KeysFolder).ConfigureAwait(false);
        var certificate = ServerCertificate.LoadOrCreate(options.KeysFolder ?? options.DataFolder, options.HostNames, options.Log, options.SealTlsKey ? options.Protector : null);
        var host = new NetworkServer(options, serve, version, certificate, devices, flush, admin, logs, pushes, history, signIns);
        try
        {
            await host.ListenAsync(address, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        // No device yet means nobody can reach anything until one pairs, so a code is printed with no need to ask.
        if (options.Pair || devices.Count == 0) host.IssuePairingCode();
        return host;
    }

    private async Task ListenAsync(IPAddress address, CancellationToken cancellationToken)
    {
        // The empty builder: no configuration sources (so no ASPNETCORE_URLS or appsettings can add a listener), no log providers, no static files.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddLogging();
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestHeadersTotalSize = MaxRequestHead;
            kestrel.Limits.MaxRequestHeaderCount = 32;
            kestrel.Limits.MaxRequestBodySize = 0;
            kestrel.Limits.RequestHeadersTimeout = HandshakeTimeout;
            kestrel.Limits.KeepAliveTimeout = HandshakeTimeout;
            kestrel.Limits.MaxConcurrentConnections = 256;
            // An upgraded WebSocket stops counting against the limit above, so it needs its own: without one, connections that are through the door and
            // upgraded are limited by nothing but the per-device share below.
            kestrel.Limits.MaxConcurrentUpgradedConnections = options.MaxUpgradedConnections;
            kestrel.Listen(address, options.Port, listen =>
            {
                // WebSockets over HTTP/1.1 only: one request per connection, and the upgrade is the whole of the protocol.
                listen.Protocols = HttpProtocols.Http1;
                // Ahead of TLS, so a peer that never finishes its handshake still holds one of the few places.
                listen.Use(next => connection => DoorAsync(connection, next));
                listen.UseHttps(Tls());
            });
            // The tailnet door's connections: the same door, TLS and routes, each connection first naming its device (TailnetRelay).
            if (options.RelaySocket is { } relay)
            {
                TailnetRelay.Prepare(relay);
                kestrel.ListenUnixSocket(relay, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1;
                    listen.Use(next => connection => RelayAsync(connection, next));
                    listen.Use(next => connection => DoorAsync(connection, next));
                    listen.UseHttps(Tls());
                });
                // The page for a browser on the tailnet's own name: the door ends TLS with Tailscale's certificate on 443 and hands the plain request here, beside
                // the relay socket and as private, naming its device the same way. Only the page answers it (DoorAdmission).
                if (page is not null)
                {
                    var pageSocket = TailnetRelay.PageSocket(relay);
                    if (File.Exists(pageSocket)) File.Delete(pageSocket);
                    kestrel.ListenUnixSocket(pageSocket, listen =>
                    {
                        listen.Protocols = HttpProtocols.Http1;
                        listen.Use(next => connection => RelayAsync(connection, next, pageDoor: true));
                        listen.Use(next => connection => DoorAsync(connection, next));
                    });
                }
            }
        });
        var built = builder.Build();
        app = built;
        built.UseWebSockets(new WebSocketOptions { KeepAliveInterval = NetworkEndpoint.KeepAlive, KeepAliveTimeout = NetworkEndpoint.KeepAlive });
        built.Run(HandleAsync);
        await built.StartAsync(cancellationToken).ConfigureAwait(false);
        Addresses = [.. built.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? []];
        // The port's address, not the relay socket's (Kestrel names that one https://unix:...).
        Port = Addresses.FirstOrDefault(bound => !bound.Contains("unix:", StringComparison.Ordinal)) is { } bound && Uri.TryCreate(bound, UriKind.Absolute, out var uri) ? uri.Port : options.Port;
        log($"server network listening port={Port}{(options.RelaySocket is null ? "" : " relay=on")}");
    }

    private HttpsConnectionAdapterOptions Tls() => new()
    {
        ServerCertificate = certificate,
        SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        ClientCertificateMode = ClientCertificateMode.NoCertificate,
        HandshakeTimeout = HandshakeTimeout,
    };

    // The relay socket's first line names the tailnet device, which from then on is the connection's address (TailnetRelay). The socket is reachable only from
    // this machine's account (the door), but its line is still read strictly and within the handshake's time, and a connection without a good one is dropped.
    private async Task RelayAsync(ConnectionContext connection, ConnectionDelegate next, bool pageDoor = false)
    {
        IPEndPoint? device;
        using (var limit = new CancellationTokenSource(HandshakeTimeout))
        {
            try { device = await TailnetRelay.ReadAsync(connection.Transport.Input, limit.Token).ConfigureAwait(false); }
            catch (Exception) { device = null; }
        }
        if (device is null)
        {
            Drop(connection, "relay");
            return;
        }
        connection.RemoteEndPoint = device;
        connection.Items[RelayKey] = true;
        if (pageDoor) connection.Items[PageDoorKey] = true;
        await next(connection).ConfigureAwait(false);
    }

    private async Task DoorAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        var door = connection.Items.ContainsKey(PageDoorKey) ? Waiting.Page : connection.Items.ContainsKey(RelayKey) ? Waiting.Relay : Waiting.Home;
        ref var waiting = ref Places(door);
        if (Interlocked.Increment(ref waiting) > options.MaxPending)
        {
            Interlocked.Decrement(ref waiting);
            // Unread and unanswered: whoever fills the door does not get to take the rest of the server's time.
            Drop(connection, "pending");
            return;
        }
        // Under the door's size, each address's own: one machine on the home network cannot hold every place and keep the owner's devices out.
        var source = (door == Waiting.Page ? "page|" : "") + PairingCodes.Key((connection.RemoteEndPoint as IPEndPoint)?.Address);
        if (!EnterSource(source))
        {
            Interlocked.Decrement(ref waiting);
            Drop(connection, "pending_address");
            return;
        }
        var ticket = new DoorTicket(this, source, door);
        connection.Items[DoorKey] = ticket;
        try { await next(connection).ConfigureAwait(false); }
        finally { ticket.Leave(); }
    }

    private void Drop(ConnectionContext connection, string reason)
    {
        var count = Interlocked.Increment(ref dropped);
        if (count == 1 || count % 100 == 0) log($"protocol connection dropped reason={reason} count={count}");
        connection.Abort();
    }

    private bool EnterSource(string source)
    {
        lock (pendingBySource)
        {
            var held = pendingBySource.GetValueOrDefault(source);
            if (held >= options.MaxPendingPerAddress) return false;
            pendingBySource[source] = held + 1;
            return true;
        }
    }

    private void LeaveSource(string source)
    {
        lock (pendingBySource)
        {
            if (!pendingBySource.TryGetValue(source, out var held)) return;
            if (held <= 1) pendingBySource.Remove(source);
            else pendingBySource[source] = held - 1;
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        // Which way in is DoorAdmission's alone; accepting the connection and running it is the server's.
        var decision = DoorAdmission.Decide(new DoorRequest
        {
            Path = request.Path.Value,
            HasQuery = request.QueryString.HasValue,
            IsGet = HttpMethods.IsGet(request.Method),
            HasOrigin = request.Headers.ContainsKey("Origin"),
            IsWebSocket = context.WebSockets.IsWebSocketRequest,
            Authorization = [.. request.Headers.Authorization],
            PairingCode = request.Headers.TryGetValue(NetworkPairing.Header, out var code) ? [.. code] : [],
            Join = request.Headers.TryGetValue(NetworkPairing.JoinHeader, out var join) ? [.. join] : [],
            Source = context.Connection.RemoteIpAddress,
            Trusted = () => FromTrustedNetwork(context),
            PageDoor = ThroughPageDoor(context),
            // A browser there asked for the server's own Tailscale name, the one its certificate is for: any other Host is not this page's.
            PageDoorHost = options.Tailnet?.Latest?.DnsName is { Length: > 0 } dnsName && string.Equals(request.Host.Host, dnsName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
                && request.Host.Port is null or 443,
            HasPage = page is not null,
            Approver = () => page is { SettingUp: false },
            Draining = () => draining,
        }, answers);
        switch (decision.Way)
        {
            case DoorWay.SignInSocket:
                await page!.SignInSocketAsync(context, draining, () => Ticket(context)?.Leave(), stopping.Token).ConfigureAwait(false);
                return;
            case DoorWay.Page:
                await page!.HandleAsync(context, draining).ConfigureAwait(false);
                return;
            case DoorWay.Report:
                await ReportAsync(context).ConfigureAwait(false);
                return;
            case DoorWay.ReportSetup:
                await ReportSetupAsync(context).ConfigureAwait(false);
                return;
            case DoorWay.Refused:
                await RefuseAsync(context, decision.Status, decision.Reason!, decision.Word).ConfigureAwait(false);
                return;
        }
        var joining = decision.Joining;
        WebSocket socket;
        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = NetworkEndpoint.KeepAlive, KeepAliveTimeout = NetworkEndpoint.KeepAlive, DangerousEnableCompression = false,
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A join let in holds its place until its connection is done: one that never opened gives it back.
            if (joining is not null) joins.Leave(joining);
            throw;
        }
        var ticket = Ticket(context);
        ticket?.Leave();
        var channel = new WebSocketFrameChannel(socket, log);
        if (joining is not null)
        {
            log("protocol connection accepted transport=network purpose=join");
            await JoinSession.RunAsync(channel, joining, joins, devices, certificate.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256), version, log, stopping.Token)
                .ConfigureAwait(false);
            await ClosedAsync(channel).ConfigureAwait(false);
            return;
        }
        if (decision.Code is { } taken)
        {
            log("protocol connection accepted transport=network purpose=pairing");
            await PairingSession.RunAsync(channel, taken, devices, version, log, stopping.Token).ConfigureAwait(false);
            await ClosedAsync(channel).ConfigureAwait(false);
            return;
        }
        var relayed = Relayed(context);
        await ServeDeviceAsync(decision.Device!, channel, ticket?.Arrived, relayed, relayed ? null : PlainAddress(context.Connection.RemoteIpAddress)).ConfigureAwait(false);
    }

    // An IPv4 address the dual-stack socket reports as ::ffff:a.b.c.d is shown as a.b.c.d.
    private static string? PlainAddress(System.Net.IPAddress? address) => address is null ? null : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    private async Task ServeDeviceAsync(string device, WebSocketFrameChannel channel, long? arrived, bool relayed, string? address = null)
    {
        var admitted = new Admitted(device, channel, new DeviceView(devices, device, joins, log))
        {
            Serial = Interlocked.Increment(ref admissions), Address = address, ViaTailnet = relayed,
        };
        // Seen before serve starts the dispatcher: from then on the device's requests are answered on other threads while this one carries on below, so a
        // devices.list among its first could list the device asking as never connected (the harness caught it under load, 2026-10-16).
        devices.Seen(device);
        Task running;
        try { running = serve(admitted); }
        catch (Exception)
        {
            channel.Abort();
            throw;
        }
        connections[admitted] = true;
        // After it is in the set, so either a revoke or a stop finds it there, or this sees what they did: a connection admitted at the moment its device
        // was revoked, or the server began to stop, is never left open.
        if (!devices.Has(device) || draining) admitted.End();
        EndSurplus(device);
        // ms: from the TCP connection to here (TLS, the request, the upgrade, the dispatcher), so a slow first connection says which side was slow.
        // via=tailnet: through the server's door on the owner's tailnet, so its ms include the phone's tunnel.
        log($"protocol connection accepted transport=network device={device}{(arrived is { } at ? $" ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds}" : "")}{(relayed ? " via=tailnet" : "")}");
        ConnectionsChanged?.Invoke();
        try { await running.ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            connections.TryRemove(admitted, out _);
            ConnectionsChanged?.Invoke();
            await ClosedAsync(channel).ConfigureAwait(false);
        }
    }

    // A device holds at most MaxConnectionsPerDevice connections: the newest are kept, the oldest are answered out and closed. A paired device that opens
    // connections without end (a compromised one, or a client with a bug) is held to a few instead of to the server's memory and sockets.
    private void EndSurplus(string device)
    {
        var mine = connections.Keys.Where(connection => connection.DeviceId == device && !connection.Ending).OrderBy(connection => connection.Serial).ToArray();
        for (var i = 0; i < mine.Length - options.MaxConnectionsPerDevice; i++)
        {
            log($"protocol connection ended reason=device_limit device={device}");
            mine[i].End();
        }
    }

    // Kestrel ends the connection when the handler returns, so the handler stays until the close handshake is done (or the channel's own bound ends it).
    private static async Task ClosedAsync(WebSocketFrameChannel channel)
    {
        channel.Close();
        try { await channel.Completion.WaitAsync(StopWait).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static DoorTicket? Ticket(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(DoorKey, out var ticket) == true ? ticket as DoorTicket : null;

    /// <summary>Whether a request came through the door's page socket: a browser on the tailnet's own name, with Tailscale's certificate.</summary>
    internal static bool ThroughPageDoor(HttpContext context) => context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(PageDoorKey) == true;
    private static bool Relayed(HttpContext context) => context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(RelayKey) == true;
    // The private relay socket authenticates the tailnet path before TLS; an address or HTTP header cannot do that.
    private bool FromTrustedNetwork(HttpContext context) => Relayed(context) || FromHome(context);

    // Where a report or its setup comes from: the tailnet device the door named (the relay makes it the connection's address, TailnetRelay), the home network,
    // or neither. Through the door only while it says its node is untagged: a tagged node can't tell the owner's devices from anyone's (relay.go's admit lets
    // every untagged device in), and only the owner's may report (owner, 2026-11-29). The device is every address the door names for it now, at a setup and at
    // each report, so a report over its other address family is still its own, even when the door learned that address after the setup.
    private MessageLink.Core.Services.AgentReportPlace? ReportPlace(HttpContext context)
    {
        if (!Relayed(context)) return FromHome(context) ? MessageLink.Core.Services.AgentReportPlace.Home.Network : null;
        if (context.Connection.RemoteIpAddress is not { } device || !MessageLink.Core.Services.TailnetAddresses.Contains(device)
            || options.Tailnet?.Latest is not { Running: true, Tagged: false } view)
            return null;
        return new MessageLink.Core.Services.AgentReportPlace.TailnetDevice(view.DeviceAddresses(device));
    }

    // A request that came through a reverse proxy (SWAG, Nginx Proxy Manager, Cloudflare's tunnel) arrives from the proxy's private address whoever sent
    // it, so the home check would let the internet in. The server is never meant to sit behind one; a request that says it did is refused.
    private bool FromHome(HttpContext context)
    {
        if (ServerPage.Proxied(context.Request))
        {
            if (Interlocked.Exchange(ref proxiedLogged, 1) == 0) log("server network refused reason=proxied");
            return false;
        }
        return (options.HomeCheck ?? ServerPage.FromHome)(context.Connection.RemoteIpAddress);
    }
    private int proxiedLogged;

    private async Task RefuseAsync(HttpContext context, int status, string reason, string? word = null)
    {
        if (refusals.Count(reason) is { } line) log(line);
        var response = context.Response;
        response.StatusCode = status;
        if (status == StatusCodes.Status401Unauthorized) response.Headers.WWWAuthenticate = "Bearer";
        if (word is not null) response.Headers[NetworkPairing.RefusalHeader] = word;
        // One answer per connection: a refused peer cannot keep its place in the door by asking again on it.
        response.Headers.Connection = "close";
        response.ContentLength = 0;
        await response.CompleteAsync().ConfigureAwait(false);
    }

    private void EndDevice(string device)
    {
        foreach (var admitted in connections.Keys.Where(admitted => admitted.DeviceId == device).ToArray()) admitted.End();
    }

    /// <summary>
    /// From now on every connection refuses its requests (<c>unavailable</c>), and an upgrade is refused; what each already accepted goes on to its answer.
    /// A stop begins with this; <see cref="StopAsync"/> repeats it harmlessly.
    /// </summary>
    public void BeginDraining()
    {
        draining = true;
        foreach (var admitted in connections.Keys.ToArray()) admitted.BeginDraining?.Invoke();
    }

    /// <summary>
    /// Stops the way a stopping server needs it: no new connection, each open one given up to <paramref name="drain"/> to have the answers to what it asked
    /// written, then every connection closed and the listener let go. Safe to call twice and after a failed start.
    /// </summary>
    public async Task StopAsync(TimeSpan drain)
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        BeginDraining();
        var open = connections.Keys.ToArray();
        try { await Task.WhenAll(open.Select(admitted => admitted.WhenAnswered?.Invoke() ?? Task.CompletedTask)).WaitAsync(drain).ConfigureAwait(false); }
        catch (TimeoutException) { log("server stop clients_still_asking transport=network"); }
        catch (Exception) { }
        stopping.Cancel();
        foreach (var admitted in connections.Keys.ToArray()) admitted.Channel.Close();
        if (app is { } running)
        {
            using var limit = new CancellationTokenSource(StopWait);
            try { await running.StopAsync(limit.Token).ConfigureAwait(false); }
            catch (Exception) { }
            await running.DisposeAsync().ConfigureAwait(false);
        }
        // No request is left to use them: the page's grants go, each with what it held (a backup's prepared copy, a file server's password).
        page?.Dispose();
        devices.Revoked -= EndDevice;
        IAsyncDisposable[] owned;
        lock (owns) { ownsClosed = true; owned = [.. owns]; }
        foreach (var each in owned) await each.DisposeAsync().ConfigureAwait(false);
        await pairingCheck.DisposeAsync().ConfigureAwait(false);
        certificate.Dispose();
        flush?.Invoke();
    }

    public async ValueTask DisposeAsync() => await StopAsync(TimeSpan.Zero).ConfigureAwait(false);

    // A new pairing code as the join link and the PC's line (protocol 27): the address the owner's PC reaches the server by (or the first name the
    // server was given), its tailnet name and Tailscale account when its door is signed in, and its fingerprint.
    private JoinLinkIssued JoinLinkFor(string? address)
    {
        address = string.IsNullOrWhiteSpace(address) ? options.HostNames.FirstOrDefault() is { Length: > 0 } named ? Port == NetworkEndpoint.DefaultPort ? named : $"{named}:{Port}" : null
            : address.Trim();
        var view = options.Tailnet?.Latest is { Running: true } running ? running : null;
        var code = pairing.Issue();
        var link = JoinLink.Build(view?.Name, address, Fingerprint, code, view is { Tagged: false } ? view.Owner : null, options.Tailnet?.Port ?? NetworkEndpoint.DefaultPort);
        return new(link, address is null ? null : JoinLink.Line(address, Fingerprint, code), code, (int)PairingCodes.Lifetime.TotalSeconds, Fingerprint, address, view?.Name);
    }

    // One connection's devices.*: the server's list with this device marked. A device token is never an admin's: any device may revoke (which ends this
    // connection once the answer is written) or rename itself, and may see who is asking to join so that its person can be told; everything else about devices is the page's (owner, 2026-11-03).
    // What the door asks of the devices, the pairing code and the joins (DoorAdmission).
    private IDoorAnswers answers => doorAnswers ??= new DoorAnswers(devices, pairing, joins);
    private IDoorAnswers? doorAnswers;

    private sealed class DoorAnswers(DeviceRegistry devices, PairingCodes pairing, JoinRequests joins) : IDoorAnswers
    {
        public string? Authenticate(byte[]? token) => devices.Authenticate(token);
        public bool RefusesAsRestored(byte[]? token) => devices.RefusesAsRestored(token);
        public byte[]? TakePairingCode(string? presented, System.Net.IPAddress? source, out bool paced) => pairing.Take(presented, source, out paced);
        public JoinRequests.Admission AdmitJoin(System.Net.IPAddress? source, out JoinRequests.Request? request) => joins.Admit(source, out request);
    }
    private sealed class DeviceView(DeviceRegistry devices, string current, JoinRequests joins, Action<string> log)
        : IPairedDevices
    {
        private MessageLink.Core.Backend.BackendException OnPage(string what, string sentence)
        {
            log($"server {what} refused reason=on_page");
            return new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Forbidden, sentence);
        }

        private const string AddOnPage = "New devices are added on the server's page.";
        private const string AnswerOnPage = "Requests to join are answered on the server's page.";

        public Task<JoinLinkIssued> JoinLinkAsync(string? address, CancellationToken cancellationToken = default) => throw OnPage("pairing", AddOnPage);

        public Task<IReadOnlyList<JoinRequest>> JoinRequestsAsync(CancellationToken cancellationToken = default) => Task.FromResult(joins.Waiting());

        public Task<JoinApproved> ApproveJoinAsync(string id, CancellationToken cancellationToken = default) => throw OnPage("join approve", AnswerOnPage);

        public Task<JoinDenied> DenyJoinAsync(string id, CancellationToken cancellationToken = default) => throw OnPage("join deny", AnswerOnPage);

        public Task<IReadOnlyList<PairedDevice>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult(devices.List(current));

        public async Task<DeviceRevoked> RevokeAsync(string id, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(id, current, StringComparison.Ordinal)) throw OnPage("device revoke", "Other devices are removed on the server's page.");
            return new(await devices.RevokeAsync(id).ConfigureAwait(false));
        }

        // The same rule as a revoke. No such device answers false with the name asked for, cleaned.
        public async Task<DeviceRenamed> RenameAsync(string id, string name, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(id, current, StringComparison.Ordinal)) throw OnPage("device rename", "Other devices are renamed on the server's page.");
            return await devices.RenameAsync(id, name).ConfigureAwait(false) is { } kept ? new(true, kept) : new(false, DeviceRegistry.CleanName(name));
        }

        public Task<PairingCodeIssued> PairNewAsync(CancellationToken cancellationToken = default) => throw OnPage("pairing", AddOnPage);
    }
}
