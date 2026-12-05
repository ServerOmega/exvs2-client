using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-21] One way to put a cab on a matchmaking server: its config.ini Server= port, plus listen.extraGame
/// (and the main game port for the Client default). The Cabs / Game folders dropdown reads and writes this.
/// </summary>
public static class CabGamePorts
{
    public static int? PortFromServer(string? server)
    {
        var s = GameOptions.NormalizeServer(server);
        if (s is null) return null;
        var i = s.LastIndexOf(':');
        return i > 0 && int.TryParse(s[(i + 1)..], out var p) ? p : ListenConfig.DefaultGamePort;
    }

    public static string? HostFromServer(string? server)
    {
        var s = GameOptions.NormalizeServer(server);
        if (s is null) return null;
        var i = s.LastIndexOf(':');
        return i > 0 ? s[..i] : s;
    }

    /// <summary>This Server= address is one of this Client's game ports (main or listen.extraGame).</summary>
    public static bool IsOurs(ClientRuntime rt, string? server)
    {
        var port = PortFromServer(server);
        if (port is null) return string.IsNullOrWhiteSpace(server);
        if (port == CardServerPort.Current(rt)) return true;
        foreach (var x in rt.Config.Config.Listen.ExtraGame ?? new())
            if (CardServerPort.PortOf(x.Url) == port) return true;
        return false;
    }

    /// <summary>[2026-11-22] Server= host is this PC: loopback, localhost, or one of this PC's own adapter addresses.</summary>
    public static bool IsThisPc(string? server)
    {
        var host = HostFromServer(server);
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return false;
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) return true;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.Equals(ip)) return true;
        }
        catch (NetworkInformationException) { }
        return false;
    }

    /// <summary>
    /// [2026-12-05] True when something on this PC is already accepting connections on this port (for example another
    /// Client instance). Used so a cab pointed at that port is left alone.
    /// </summary>
    public static bool SomethingListens(int port)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            var l = new TcpListener(IPAddress.Any, port);
            l.Start();
            l.Stop();
            return false;
        }
        catch (SocketException) { return true; }
    }

    /// <summary>[2026-11-22] Server= points at this PC, but on a port that isn't one of this Client's game ports (for
    /// example one an older Client build opened, whose cardserver.json this build doesn't have). It is still ours, just
    /// stale: the cab's saved dropdown choice can re-open a port for it. A cab pointed at another PC is never stale.
    /// [2026-12-05] A port that already has something listening on this PC is not stale either (another Client may be
    /// serving it); do not heal or warn.</summary>
    public static bool IsStaleOurs(ClientRuntime rt, string? server) =>
        !string.IsNullOrWhiteSpace(server) && PortFromServer(server) is int p && !IsOurs(rt, server) && IsThisPc(server)
        && !SomethingListens(p);

    /// <summary>ServerBook id for this config.ini Server= port, or null for the Client default / an unknown port.</summary>
    public static string? ServerIdFromFolder(ClientRuntime rt, string? server)
    {
        var port = PortFromServer(server);
        if (port is null) return null;
        if (port == CardServerPort.Current(rt)) return null;
        foreach (var x in rt.Config.Config.Listen.ExtraGame ?? new())
        {
            if (CardServerPort.PortOf(x.Url) != port) continue;
            return ResolveId(rt, x.Server);
        }
        return null;
    }

    public static string? ResolveId(ClientRuntime rt, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var e = rt.Servers.List().FirstOrDefault(x => string.Equals(x.Label, name, StringComparison.OrdinalIgnoreCase))
                ?? rt.Servers.List().FirstOrDefault(x => x.Id == name);
        return e?.Id;
    }

    /// <summary>Ensures a listen.extraGame port exists for this saved server (or returns the main game port for the Client default). True if a new port was added (card server restart needed).</summary>
    public static bool EnsureListen(ClientRuntime rt, string? serverId, out int port) => EnsureListen(rt, serverId, null, out port);

    /// <summary>As above; a new port reuses <paramref name="prefer"/> (the cab's old port) when it is valid and free.</summary>
    public static bool EnsureListen(ClientRuntime rt, string? serverId, int? prefer, out int port)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            port = CardServerPort.Current(rt);
            return false;
        }
        var entry = rt.Servers.Get(serverId);
        foreach (var x in rt.Config.Config.Listen.ExtraGame ?? new())
        {
            if (ResolveId(rt, x.Server) != serverId && !string.Equals(x.Server, entry.Label, StringComparison.OrdinalIgnoreCase) && x.Server != serverId)
                continue;
            port = CardServerPort.PortOf(x.Url) ?? throw new GameFolderException("That server's extra game port is not a valid listen URL.");
            return false;
        }
        port = prefer is int want && PortIsFree(rt, want) ? want : NextPort(rt);
        rt.Config.Config.Listen.ExtraGame ??= new List<ExtraGameListen>();
        rt.Config.Config.Listen.ExtraGame.Add(new ExtraGameListen { Url = "http://0.0.0.0:" + port, Server = entry.Label });
        WriteExtraGame(rt);
        return true;
    }

    public static int PortFor(ClientRuntime rt, string? serverId)
    {
        EnsureListen(rt, serverId, out var port); // may add; callers that must not add should look up first
        return port;
    }

    /// <summary>Writes config.ini Server= (and lmnfig.ini / SnowLauncher when they already used the same address) to this Client's port for the chosen server. True if a new listen port was added.</summary>
    public static bool ApplyServer(ClientRuntime rt, GameFolderEntry folder, string? serverId)
    {
        var st = rt.Games.State(folder.Id);
        // [2026-11-22] a stale this-PC port (from an older Client build) is reused for the new listen when it is free
        var stale = IsStaleOurs(rt, st.Server);
        int? prefer = stale && string.IsNullOrWhiteSpace(st.Running) ? PortFromServer(st.Server) : null;
        if (prefer is int pp && SharedWithOtherServer(rt, folder.Id, pp, serverId)) prefer = null;
        var added = EnsureListen(rt, serverId, prefer, out var port);
        if (!string.IsNullOrWhiteSpace(st.Running)) return added;
        var host = IsOurs(rt, st.Server) || stale ? (HostFromServer(st.Server) ?? "127.0.0.1") : "127.0.0.1";
        var target = $"{host}:{port}";
        var have = GameOptions.NormalizeServer(st.Server);
        if (string.Equals(have, GameOptions.NormalizeServer(target), StringComparison.OrdinalIgnoreCase))
            return added;
        var alsoLm = st.HasLmIni && string.Equals(GameOptions.NormalizeServer(st.Server), GameOptions.NormalizeServer(st.LmServer), StringComparison.OrdinalIgnoreCase);
        var pv = rt.Games.Preview(folder.Id, new GameFolderEdit { Server = target, ServerAlsoLm = alsoLm });
        if (string.IsNullOrEmpty(pv.Id)) return added;
        var r = rt.Games.Apply(pv.Id);
        if (!r.Ok) throw new GameFolderException(r.Message);
        return added;
    }

    /// <summary>Another cab's config.ini points at this port on this PC but is saved for a different server (or the
    /// Client default): reusing the port for this server would move that cab too.</summary>
    static bool SharedWithOtherServer(ClientRuntime rt, string folderId, int port, string? serverId)
    {
        foreach (var g in rt.Games.List())
        {
            if (g.Id == folderId) continue;
            string? server;
            try { server = rt.Games.State(g.Id).Server; } catch (GameFolderException) { continue; }
            if (PortFromServer(server) != port || !IsThisPc(server)) continue;
            if (!string.Equals(g.MatchServerId ?? "", serverId ?? "", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static HashSet<int> UsedPorts(ClientRuntime rt)
    {
        var used = new HashSet<int>();
        void Add(string? url) { if (CardServerPort.PortOf(url ?? "") is int p) used.Add(p); }
        var listen = rt.Config.Config.Listen;
        Add(listen.Game); Add(listen.Admin); Add(listen.Owner);
        foreach (var x in listen.ExtraGame ?? new()) Add(x.Url);
        used.Add(CardServerPort.Current(rt));
        return used;
    }

    static bool PortIsFree(ClientRuntime rt, int port) =>
        port is >= 1024 and <= 65535 && !UsedPorts(rt).Contains(port) && CardServerPort.Problem(port, CardServerPort.Current(rt)) is null;

    static int NextPort(ClientRuntime rt)
    {
        var used = UsedPorts(rt);
        var start = Math.Max(CardServerPort.Current(rt) + 1, 28081);
        for (var p = start; p <= 65535; p++)
        {
            if (used.Contains(p)) continue;
            if (CardServerPort.Problem(p, CardServerPort.Current(rt)) is not null) continue;
            return p;
        }
        throw new GameFolderException("Couldn't find a free port for that matchmaking server.");
    }

    /// <summary>[2026-11-23] After merging duplicate saved servers, point listen.extraGame at the survivor (by id or the retired label).</summary>
    public static void RemapListenServers(ClientRuntime rt, IReadOnlyList<ServerBook.Merge> changes)
    {
        if (changes.Count == 0) return;
        var list = rt.Config.Config.Listen.ExtraGame;
        if (list is null || list.Count == 0) return;
        var byFromId = changes.ToDictionary(c => c.FromId, StringComparer.OrdinalIgnoreCase);
        var byFromLabel = changes.Where(c => !string.IsNullOrWhiteSpace(c.FromLabel))
            .GroupBy(c => c.FromLabel!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var x in list)
        {
            ServerBook.Merge? m = null;
            if (x.Server is { Length: > 0 } s && byFromId.TryGetValue(s, out m)) { }
            else if (x.Server is { Length: > 0 } lab && byFromLabel.TryGetValue(lab, out m)) { }
            if (m is null) continue;
            x.Server = m.ToLabel;
            changed = true;
        }
        if (changed) WriteExtraGame(rt);
    }

    static void WriteExtraGame(ClientRuntime rt)
    {
        var path = rt.Config.Path ?? Path.Combine(rt.Config.BaseDir, ConfigLoader.FileName);
        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : JsonSerializer.SerializeToNode(rt.Config.Config, ServerConfig.JsonOptions)!.AsObject();
        root["listen"] ??= new JsonObject();
        var arr = new JsonArray();
        foreach (var x in rt.Config.Config.Listen.ExtraGame ?? new())
            arr.Add(new JsonObject { ["url"] = x.Url, ["server"] = x.Server });
        root["listen"]!["extraGame"] = arr;
        AtomicSettings.Write(path, root.ToJsonString(ServerConfig.JsonOptions));
    }
}
