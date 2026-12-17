using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-17 network diagnostics] Settings › Play online › Network diagnostics: seven plain checks for online play, each
/// with one line. Read-only: nothing on the PC, the router or the hook settings is changed (the forced netcode settings
/// stay exactly as the Client sets them at launch). The page shows no addresses, adapter names or network names.
/// </summary>
public static class ClientNetDiag
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const string Ok = "ok", Warn = "warn", Info = "info";

    public sealed record Check(string Id, string Name, string State, string Line);

    /// <summary>What the checks looked at (filled by <see cref="Gather"/>, or by tests).</summary>
    public sealed record Inputs(
        bool NetworkUp, bool? Internet,
        string? ServerName, bool ServerSet, bool? ServerReached, int? ServerMs,
        string LinkKind,
        string PortMapState, string? PortMapLine,
        bool HasPublicIpv6,
        bool VpnOn,
        float? Fps);

    /// <summary>The seven checks, in page order.</summary>
    public static IReadOnlyList<Check> Build(Inputs i)
    {
        var list = new List<Check>();
        list.Add(!i.NetworkUp
            ? new("internet", "Internet connection", Warn, "This PC isn't connected to a network. Check the cable or Wi-Fi.")
            : i.Internet == false
                ? new("internet", "Internet connection", Warn, "This PC is on a network but couldn't reach the internet.")
                : new("internet", "Internet connection", Ok, "Connected. Your PC is online."));
        var srv = string.IsNullOrWhiteSpace(i.ServerName) ? "your matchmaking server" : i.ServerName!;
        list.Add(!i.ServerSet
            ? new("server", "Matchmaking server", Warn, "No matchmaking server is picked yet. Pick one on the Players page, Server tab.")
            : i.ServerReached == true
                ? new("server", "Matchmaking server", i.ServerMs is > 250 ? Warn : Ok, i.ServerMs is int ms ? $"Reached {srv} in {ms} ms." + (ms > 250 ? " That's slow, so matching may take longer." : "") : $"Reached {srv}.")
                : new("server", "Matchmaking server", Warn, $"Couldn't reach {srv}. It may be down, or something on this PC is blocking it."));
        list.Add(i.LinkKind switch
        {
            "wired" => new("link", "Wired or Wi-Fi", Ok, "Wired connection."),
            "wifi" => new("link", "Wired or Wi-Fi", Warn, "Wi-Fi connection. A cable gives steadier matches."),
            _ => new("link", "Wired or Wi-Fi", Info, "Couldn't tell if this PC uses a cable or Wi-Fi."),
        });
        list.Add(i.PortMapState switch
        {
            "mapped" => new("reach", "Other players can reach you", Ok, "Your router opened the game ports, so other players can connect to you."),
            "nocabs" or "working" => new("reach", "Other players can reach you", Info, "Start the game, then check again. The router ports open when a cab starts."),
            "off" => new("reach", "Other players can reach you", i.HasPublicIpv6 ? Info : Warn, "Automatic router port opening is off. Turn it on in Settings, This PC, or forward a UDP port on your router."),
            "shared" => new("reach", "Other players can reach you", Warn, "Your internet provider shares one public address between customers, so some players may not be able to connect to you."),
            _ => new("reach", "Other players can reach you", Warn, "Some players may not be able to connect to you. Turn on UPnP on your router, or forward a UDP port."),
        });
        list.Add(i.HasPublicIpv6
            ? new("ipv6", "IPv6", Ok, "IPv6 is on. It helps you connect to more players.")
            : new("ipv6", "IPv6", Warn, "IPv6 is off on this PC. Turning it on (on the PC and the router) helps you connect to more players."));
        list.Add(i.VpnOn
            ? new("vpn", "VPN", Warn, "A VPN or virtual network looks on. Turn it off while you play online.")
            : new("vpn", "VPN", Ok, "No VPN found."));
        list.Add(i.Fps is not float f
            ? new("fps", "Game frame rate", Info, "Start a match, then check again to see the game's frame rate.")
            : f >= 58.5f
                ? new("fps", "Game frame rate", Ok, $"Running at {Math.Round(f)} FPS.")
                : new("fps", "Game frame rate", Warn, $"Running at {Math.Round(f)} FPS. Below 60 can cause slowdowns. Close other programs or lower the graphics settings."));
        return list;
    }

    /// <summary>A public (2000::/3) IPv6 address that isn't a Teredo tunnel.</summary>
    public static bool PublicV6(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetworkV6 || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Teredo) return false;
        var b = a.GetAddressBytes();
        return (b[0] & 0xE0) == 0x20;
    }

    public static async Task<Inputs> Gather(ClientRuntime rt, CancellationToken ct)
    {
        var up = false; var v6 = false; var vpn = false;
        try
        {
            up = NetworkInterface.GetIsNetworkAvailable();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
                var addrs = props.UnicastAddresses.Select(u => u.Address).ToList();
                var isVpn = LogExportNetwork.VpnWhy(nic.Name, nic.Description, nic.NetworkInterfaceType, addrs) is not null;
                if (isVpn) { vpn = true; continue; }
                if (props.GatewayAddresses.Count > 0 && addrs.Any(PublicV6)) v6 = true;
            }
        }
        catch (Exception) { }

        var url = rt.Config.Config.Matchmaking.MatchUrl;
        var set = Uri.TryCreate(url, UriKind.Absolute, out var u);
        string? name = null;
        try { name = rt.Servers.FindByUrl(url)?.Label; } catch (Exception) { }
        bool? reached = null; int? ms = null; bool? internet = null;
        if (set)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var st = await new MatchmakerProbe(timeout: TimeSpan.FromSeconds(4)).CheckAsync(url, ct);
                sw.Stop();
                reached = st.State == MatchState.Online;
                if (reached == true) ms = (int)Math.Max(1, sw.ElapsedMilliseconds);
            }
            catch (Exception) { reached = false; }
            if (reached == true) internet = true;
            else
            {
                try { internet = (await Dns.GetHostAddressesAsync(u!.Host, ct)).Length > 0; } catch (Exception) { internet = false; }
            }
        }

        var link = "unknown";
        try { link = rt.Parity.Connection(); } catch (Exception) { }
        string state = "off"; string? line = null;
        try
        {
            var view = JsonSerializer.SerializeToElement(rt.PortMap.View(), Json);
            state = view.TryGetProperty("state", out var s) ? s.GetString() ?? "off" : "off";
            line = view.TryGetProperty("line", out var l) ? l.GetString() : null;
        }
        catch (Exception) { }

        float? fps = null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var f in rt.Games.List())
            {
                if (string.IsNullOrWhiteSpace(f.Path)) continue;
                if (HookLiveStats.Read(f.Path, now)?.Net?.Fps is float v && v > 0) { fps = fps is null ? v : Math.Min(fps.Value, v); }
            }
        }
        catch (Exception) { }
        return new Inputs(up, internet, name, set, reached, ms, link, state, line, v6, vpn, fps);
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        app.MapGet("/api/op/netdiag", async (HttpContext h) =>
        {
            if (!rt.Security.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");
            var inputs = await Gather(rt, h.RequestAborted);
            var checks = Build(inputs);
            return Results.Json(new { checks = checks.Select(c => new { id = c.Id, name = c.Name, state = c.State, line = c.Line }), at = DateTimeOffset.UtcNow }, Json);
        });
    }
}
