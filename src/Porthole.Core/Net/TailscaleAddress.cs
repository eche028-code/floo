using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Porthole.Core.Net;

public static class TailscaleAddress
{
    /// <summary>True for 100.64.0.0/10, the range Tailscale hands out.</summary>
    public static bool IsTailscale(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out _) && bytes[0] == 100 && (bytes[1] & 0xC0) == 0x40;
    }

    /// <summary>This PC's Tailscale IPv4 address, or null when Tailscale is not up.</summary>
    public static IPAddress? FindLocal()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (IsTailscale(unicast.Address))
                {
                    return unicast.Address;
                }
            }
        }

        return null;
    }
}
