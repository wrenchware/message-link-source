using System.Net;
using System.Net.Sockets;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// The server's way out to one of the server's owner's own devices on the tailnet: its door's dial door
/// (helpers/Tailnet/door/dial.go), on 127.0.0.1 with the secret the server gave that run of the door. The door's node
/// is Tailscale in userspace, so this machine has no route to a tailnet address of its own. Only the Hermes backend
/// connects through it, to a Hermes on another computer, and the door reaches only the server's owner's untagged
/// devices. While no door is open, a tailnet address is connected to directly, as any other: a PC that also runs
/// Tailscale's own app has a route.
/// </summary>
internal sealed class TailnetOutbound
{
    private readonly object gate = new();
    private (int Port, byte[] Secret)? door;

    /// <summary>A run of the door opened its dial door on <paramref name="port"/>, with the <paramref name="secret"/>
    /// the server gave that run.</summary>
    public void Open(int port, byte[] secret)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        if (secret.Length != TailnetDial.SecretLength) throw new ArgumentException("The door's secret is 32 bytes.", nameof(secret));
        lock (gate) door = (port, [.. secret]);
    }

    /// <summary>The run given <paramref name="secret"/> ended. A later run that has already opened stays
    /// open.</summary>
    public void Close(byte[] secret)
    {
        lock (gate)
            if (door is { } open && open.Secret.AsSpan().SequenceEqual(secret)) door = null;
    }

    public bool IsOpen { get { lock (gate) return door is not null; } }

    /// <summary>
    /// A connection to <paramref name="endpoint"/>: through the door when it is open and the host is on the tailnet
    /// (TailnetAddresses), otherwise directly. The door's refusals are <see cref="TailnetDoorException"/>s, which name
    /// only the answer.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        (int Port, byte[] Secret)? open;
        lock (gate) open = door;
        if (open is { } through && MessageLink.Core.Services.TailnetAddresses.IsTailnetHost(endpoint.Host))
            return await TailnetDial.OpenAsync(through.Port, through.Secret, TailnetDial.Target(endpoint.Host, null, endpoint.Port), cancellationToken).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
