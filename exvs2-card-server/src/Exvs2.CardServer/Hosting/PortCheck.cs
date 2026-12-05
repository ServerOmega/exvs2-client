using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Core.Config;
using Microsoft.AspNetCore.Connections;

namespace Exvs2.CardServer.Hosting;

/// <summary>
/// Drop-in replacement support: the game port defaults to 28080, the port the previous card server listens on, so a
/// cab's Server= line does not change. Only one program can hold a port, so before starting we check each listener and
/// explain what to do instead of failing with a socket error.
/// </summary>
public static class PortCheck
{
    public sealed record Clash(string Listener, IPEndPoint EndPoint)
    {
        public int Port => EndPoint.Port;
    }

    /// <summary>The listeners that cannot bind right now (port 0 means "any free port" and is never a clash).</summary>
    public static IReadOnlyList<Clash> FindInUse(ServerConfig cfg)
    {
        var list = new List<(string Name, string Url)> { ("game", cfg.Listen.Game), ("admin", cfg.Listen.Admin) };
        if (cfg.Listen.OwnerEnabled) list.Add(("owner", cfg.Listen.Owner));
        var clashes = new List<Clash>();
        foreach (var (name, url) in list)
        {
            var ep = ServerHost.EndPoint(url);
            if (ep.Port != 0 && !CanBind(ep)) clashes.Add(new Clash(name, ep));
        }
        return clashes;
    }

    public static bool CanBind(IPEndPoint ep)
    {
        var l = new TcpListener(ep);
        try
        {
            if (OperatingSystem.IsWindows()) l.ExclusiveAddressUse = true;
            l.Start();
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return false;
        }
        finally
        {
            try { l.Stop(); } catch (SocketException) { }
        }
    }

    public static string Message(Clash c) => c.Listener == "game"
        ? $"Port {c.Port} (game) is already in use. Close the old card server first (Server.exe, or whatever is listening on {c.Port}), then start this one again. " +
          $"To run both side by side instead, set listen.game in cardserver.json to a free port (for example 28100) and point one test cab's Server= at it."
        : $"Port {c.Port} ({c.Listener}) is already in use by another program. Close that program, or set listen.{c.Listener} in cardserver.json to a free port.";

    /// <summary>True when Kestrel (or a socket under it) failed because the address is taken.</summary>
    public static bool IsAddressInUse(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AddressInUseException) return true;
            if (e is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse) return true;
        }
        return false;
    }

    public static string GenericMessage(ServerConfig cfg)
    {
        int port;
        try { port = ServerHost.EndPoint(cfg.Listen.Game).Port; } catch (ConfigException) { port = 28080; }
        return $"A listen port is already in use. If the old card server is running on {port}, close the old card server first, then start this one again. " +
               "Otherwise change the listen ports in cardserver.json.";
    }
}
