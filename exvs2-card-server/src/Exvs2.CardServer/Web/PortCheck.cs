using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Core.Config;

namespace Exvs2.CardServer.Web;

/// <summary>Before starting: is something (usually the old card server, or a second Client) already on our TCP ports?</summary>
public static class PortCheck
{
    public sealed record Clash(string Role, IPEndPoint EndPoint);

    public static IReadOnlyList<Clash> FindInUse(ServerConfig c)
    {
        var list = new List<Clash>();
        void Try(string role, string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.EndsWith(":0", StringComparison.Ordinal)) return;
            var u = new Uri(url);
            var ip = u.Host is "localhost" ? IPAddress.Loopback : IPAddress.Parse(u.Host.Trim('[', ']'));
            var ep = new IPEndPoint(ip, u.Port);
            if (InUse(ep)) list.Add(new Clash(role, ep));
        }
        Try("card server (game)", c.Listen.Game);
        Try("admin", c.Listen.Admin);
        if (c.Listen.OwnerEnabled) Try("card owner", c.Listen.Owner);
        return list;
    }

    public static bool InUse(IPEndPoint ep)
    {
        try
        {
            using var s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            // Match Kestrel: on Linux/macOS it binds with SO_REUSEADDR, so leftover TIME_WAIT connections after a
            // restart must not count as "in use"; only a live listener does. Windows uses exclusive binding.
            if (OperatingSystem.IsWindows()) s.ExclusiveAddressUse = true;
            else s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.Bind(ep);
            return false;
        }
        catch (SocketException) { return true; }
    }

    public static string Message(Clash c) =>
        $"Port {c.EndPoint.Port} ({c.Role}) is already in use. Close the old card server (or the other copy of the EXVS2 Client) and start again.";
}
