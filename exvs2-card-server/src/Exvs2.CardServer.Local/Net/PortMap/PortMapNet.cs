using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>Small address helpers for the port mapper. IPv4 only: the game's peer-to-peer socket is IPv4.</summary>
public static class PortMapNet
{
    public static bool IsPrivate(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || IsLinkLocal(a);
    }

    public static bool IsLinkLocal(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [169, 254, ..];

    /// <summary>100.64.0.0/10: the address range providers use for carrier-grade NAT.</summary>
    public static bool IsCgnat(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [100, >= 64 and <= 127, ..];

    /// <summary>A router's "public" address that is really private, shared or unusable: another router or the provider is in front.</summary>
    public static bool IsNotPublic(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = a.GetAddressBytes();
        return IsPrivate(a) || IsCgnat(a) || IPAddress.IsLoopback(a) || b[0] == 0 || b[0] >= 224;
    }

    /// <summary>The adapter's IPv4 gateway for the adapter that owns <paramref name="lan"/>; else the first gateway of any up adapter.</summary>
    public static IPAddress? GatewayFor(IPAddress? lan)
    {
        IPAddress? any = null;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var gw = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                if (gw is null) continue;
                any ??= gw;
                if (lan is not null && props.UnicastAddresses.Any(u => u.Address.Equals(lan))) return gw;
            }
        }
        catch (NetworkInformationException) { }
        return any;
    }

    /// <summary>The first private IPv4 address of the adapter that has the gateway (the PC's main LAN address).</summary>
    public static IPAddress? MainLan()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                var u = props.UnicastAddresses.Select(x => x.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(a));
                if (u is not null) return u;
            }
        }
        catch (NetworkInformationException) { }
        return null;
    }

    public static IReadOnlyCollection<IPAddress> OwnAddresses()
    {
        var l = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork) l.Add(u.Address);
        }
        catch (NetworkInformationException) { }
        return l;
    }

    /// <summary>The cab's own address when this PC has it on an adapter that has a gateway; otherwise the main LAN address.</summary>
    public static IPAddress? LanAddressFor(IPAddress? wanted)
    {
        if (wanted is not null && wanted.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(wanted) && !wanted.Equals(IPAddress.Any))
        {
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    var props = nic.GetIPProperties();
                    if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    if (props.UnicastAddresses.Any(u => u.Address.Equals(wanted))) return wanted;
                }
            }
            catch (NetworkInformationException) { }
        }
        return MainLan();
    }
}
