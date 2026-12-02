using System.Net;
using System.Net.Sockets;

namespace MessageLink.Core.Services;

/// <summary>The names and addresses only Tailscale reaches, as every part that tells a tailnet device from the home
/// network reads them.</summary>
public static class TailnetAddresses
{
    /// <summary>Whether an address is one Tailscale gives a tailnet's devices: 100.64.0.0/10, or fd7a:115c:a1e0::/48.
    /// An IPv4-mapped IPv6 address is not one.</summary>
    public static bool Contains(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] == 100 && (bytes[1] & 0xC0) == 64
            : !address.IsIPv4MappedToIPv6 && bytes is [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0, ..];
    }

    /// <summary>A name or address only Tailscale reaches: a MagicDNS name (<c>*.ts.net</c>), or an address in its
    /// ranges, bracketed or IPv4-mapped.</summary>
    public static bool IsTailnetHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var name = host.Trim().TrimEnd('.');
        if (name.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(name.Trim('[', ']'), out var address)) return false;
        return Contains(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }
}
