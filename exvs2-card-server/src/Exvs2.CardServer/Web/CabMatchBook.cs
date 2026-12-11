using System.Collections.Concurrent;
using System.Net;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-21] Per-cab matchmaking server: the dropdown drives config.ini Server= and listen.extraGame (one
/// mechanism). The port a cab talks to is the source of truth. IP-based RegisterPcb routing is only a fallback
/// when a cab is still on the main game port (pending apply, or a cab started outside Play).
/// </summary>
public sealed class CabMatchBook
{
    public sealed record View(string? Id, string Label, string? LiveId, string LiveLabel, bool Pending, string? Note);

    readonly ClientRuntime _rt;
    readonly ClientParity _parity;
    // PCB IP -> ServerBook id or "" (Client default), pinned at RegisterPcb.
    readonly ConcurrentDictionary<string, string> _pinByIp = new(StringComparer.OrdinalIgnoreCase);
    // folder id -> last pinned server id (for the Cabs / seat map "takes effect next start" note)
    readonly ConcurrentDictionary<string, string> _liveByFolder = new(StringComparer.OrdinalIgnoreCase);

    public CabMatchBook(ClientRuntime rt, ClientParity parity) { _rt = rt; _parity = parity; }

    // Extra game ports that were bound when the card server last started (new listen.extraGame ports need a restart).
    readonly HashSet<int> _boundExtra = new();

    public void NoteBoundPorts()
    {
        _boundExtra.Clear();
        foreach (var x in _rt.Config.Config.Listen.ExtraGame ?? new())
            if (CardServerPort.PortOf(x.Url) is int p) _boundExtra.Add(p);
    }

    public bool PortIsBound(int port) => port == CardServerPort.Current(_rt) || _boundExtra.Contains(port);

    public bool PortNotBound(GameFolderEntry e)
    {
        try
        {
            var want = e.MatchServerId;
            if (string.IsNullOrWhiteSpace(want))
                want = CabGamePorts.ServerIdFromFolder(_rt, _rt.Games.State(e.Id).Server);
            if (string.IsNullOrWhiteSpace(want)) return false;
            foreach (var x in _rt.Config.Config.Listen.ExtraGame ?? new())
            {
                if (CabGamePorts.ResolveId(_rt, x.Server) != want && !string.Equals(x.Server, want, StringComparison.OrdinalIgnoreCase))
                    continue;
                var port = CardServerPort.PortOf(x.Url);
                return port is int p && !PortIsBound(p);
            }
            // no listen yet (or not written): needs a restart after Assign
            return true;
        }
        catch (Exception ex) when (ex is GameFolderException or IOException) { return false; }
    }

    /// <summary>If this closed cab's Server= port doesn't yet match its saved dropdown choice, write Server= now.</summary>
    public void ApplyPending(GameFolderEntry e)
    {
        try
        {
            var st = _rt.Games.State(e.Id);
            if (!string.IsNullOrWhiteSpace(st.Running)) return;
            var want = e.MatchServerId ?? "";
            var have = CabGamePorts.ServerIdFromFolder(_rt, st.Server) ?? "";
            if (want == have) return;
            // [2026-11-22] a this-PC Server= on a port this Client doesn't listen on (an older build's) is ours too, just stale
            if (!CabGamePorts.IsOurs(_rt, st.Server) && !string.IsNullOrWhiteSpace(st.Server) && !(want.Length > 0 && CabGamePorts.IsStaleOurs(_rt, st.Server))) return;
            var added = CabGamePorts.ApplyServer(_rt, e, string.IsNullOrWhiteSpace(want) ? null : want);
            if (added) _rt.Settings.RestartNeeded = true;
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _rt.Log.Warn("cabs", $"Couldn't apply {_rt.CabName(e.Id)}'s matchmaking server to config.ini: " + ex.Message);
        }
    }

    /// <summary>Closed cabs: write Server= for an a5f0ea4 MatchServerId that isn't on the extraGame port yet, and sync MatchServerId from an existing Server= port.</summary>
    /// <remarks>[2026-11-22] A cab whose Server= is on this PC but on a port this Client doesn't listen on (opened by an
    /// older Client build) gets its port back: the old port is reused when free, two cabs on one server share one port.
    /// <paramref name="beforeBind"/>: called while the card server is starting, so new ports open with it (no restart).</remarks>
    public void MigrateClosed(bool beforeBind = false)
    {
        foreach (var g in _rt.Games.List())
        {
            try
            {
                var st = _rt.Games.State(g.Id);
                var fromPort = CabGamePorts.ServerIdFromFolder(_rt, st.Server) ?? "";
                var saved = g.MatchServerId ?? "";
                if (!string.IsNullOrWhiteSpace(st.Running)) continue;
                var stale = CabGamePorts.IsStaleOurs(_rt, st.Server);
                if (saved.Length > 0 && fromPort != saved && (CabGamePorts.IsOurs(_rt, st.Server) || string.IsNullOrWhiteSpace(st.Server) || stale))
                {
                    var before = st.Server;
                    var added = CabGamePorts.ApplyServer(_rt, g, saved);
                    if (added && !beforeBind) _rt.Settings.RestartNeeded = true;
                    if (stale) _rt.Log.Info("cabs", $"{_rt.CabName(g.Id)}: its config.ini Server= ({before}) was a port this Client didn't open; it now uses {_rt.Games.State(g.Id).Server} for its saved matchmaking server.");
                }
                else if (saved.Length == 0 && fromPort.Length > 0)
                    _rt.Games.SetMatchServer(g.Id, fromPort);
                else if (saved.Length == 0 && stale)
                {
                    // [2026-12-05] no saved server and a this-PC port this Client doesn't open (a test Client's, an older build's): the
                    // cab can't reach any card server. Point it at the main game port (the Client default); host stays as it was.
                    var before = st.Server;
                    CabGamePorts.ApplyServer(_rt, g, null);
                    _rt.Log.Info("cabs", $"{_rt.CabName(g.Id)}: its config.ini Server= ({before}) was a port this Client doesn't open; it now uses {_rt.Games.State(g.Id).Server}.");
                }
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
    }

    /// <summary>One plain line for a cab row and the pre-launch warning.</summary>
    public const string StalePortLine = "This cab points at a port the Client isn't listening on.";

    /// <summary>
    /// [2026-12-05] True when this closed cab's config.ini Server= is on this PC but on a port this Client doesn't open, so the cab
    /// can't reach the card server. A running cab or a cab pointed at another PC never counts.
    /// </summary>
    public bool PointsAtClosedPort(GameFolderEntry e)
    {
        try
        {
            var st = _rt.Games.State(e.Id);
            return string.IsNullOrWhiteSpace(st.Running) && CabGamePorts.IsStaleOurs(_rt, st.Server);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    /// <summary>
    /// [2026-12-05] The Fix button: point a closed cab with a stale port at its saved server's port, or the main game port when it
    /// has none. True when it wrote Server= (false: nothing to fix). A new listen port needs a card server restart, as in Assign.
    /// </summary>
    public bool FixStalePort(GameFolderEntry e)
    {
        if (!PointsAtClosedPort(e)) return false;
        var saved = e.MatchServerId ?? "";
        var before = _rt.Games.State(e.Id).Server;
        var added = CabGamePorts.ApplyServer(_rt, e, saved.Length == 0 ? null : saved);
        if (added) _rt.Settings.RestartNeeded = true;
        _rt.Log.Info("cabs", $"{_rt.CabName(e.Id)}: its config.ini Server= ({before}) was a port this Client doesn't open; it now uses {_rt.Games.State(e.Id).Server}.");
        return true;
    }

    /// <summary>True when this folder will talk to a matchmaking server (its own choice, or the Client default).</summary>
    public bool FolderGoesOnline(string nameOrId)
    {
        GameFolderEntry? e = null;
        try { e = _rt.Games.Find(nameOrId); } catch (GameFolderException) { }
        var id = e is null ? null : IdOf(e);
        var url = e is null ? _rt.Config.Config.Matchmaking.MatchUrl : UrlOf(id);
        if (string.IsNullOrWhiteSpace(url)) return false;
        var row = !string.IsNullOrWhiteSpace(id) ? _rt.Servers.List().FirstOrDefault(s => s.Id == id) : _rt.Servers.FindByUrl(url);
        return row is null || !_rt.TagKeys.AccessBlocked(row.Id);
    }

    /// <summary>Dropdown change: save the choice, ensure a listen.extraGame port, write config.ini Server= when the cab is closed.</summary>
    public object Assign(string folder, string? serverId)
    {
        serverId = string.IsNullOrWhiteSpace(serverId) ? "" : serverId.Trim();
        if (serverId.Length > 0) _rt.Servers.Get(serverId);
        if (serverId.Length > 0) _rt.TagKeys.ThrowIfBlocked(serverId);
        else if (_rt.Servers.FindByUrl(_rt.Config.Config.Matchmaking.MatchUrl) is { } def)
            _rt.TagKeys.ThrowIfBlocked(def.Id);
        var nextUrl = serverId.Length > 0 ? _rt.Servers.Get(serverId).MatchUrl : _rt.Config.Config.Matchmaking.MatchUrl;
        var e0 = _rt.Games.Find(folder);
        if (!string.IsNullOrWhiteSpace(nextUrl) && (HookPolicy.BlocksOnline(_rt.Hooks, _parity.Cabs.Hooks, new[] { (e0.Name, e0.Path) }) ?? CardReaderPolicy.BlocksOnline(_parity.Cabs.CardReaders, new[] { (e0.Name, e0.Path) })
            ?? GameExePolicy.BlocksOnline(_parity.Cabs.GameExes, new[] { (e0.Name, e0.Path) }, _rt.OfficialLmExeToCheck())) is { } why)
            throw new ApiException(409, "hook_required", why);
        var e = _rt.Games.SetMatchServer(folder, serverId);
        var st = _rt.Games.State(e.Id);
        var running = !string.IsNullOrWhiteSpace(st.Running);
        bool added;
        if (running)
            added = CabGamePorts.EnsureListen(_rt, string.IsNullOrWhiteSpace(serverId) ? null : serverId, out _);
        else
            added = CabGamePorts.ApplyServer(_rt, e, string.IsNullOrWhiteSpace(serverId) ? null : serverId);
        if (added) _rt.Settings.RestartNeeded = true;
        var pending = running;
        string message;
        var label = string.IsNullOrWhiteSpace(serverId) ? "the Client default" : (_rt.Servers.List().FirstOrDefault(s => s.Id == serverId)?.Label ?? serverId);
        if (added)
            message = pending
                ? $"Saved. {e.Name} will use {label} the next time it starts. Restart the card server first so the new port can open."
                : $"Saved. {e.Name} will use {label}. Restart the card server so its port can open, then start the cab.";
        else
            message = pending
                ? $"Saved. {e.Name} will use {label} the next time it starts."
                : $"Saved. {e.Name} will use {label}. Start the cab to connect it.";
        return new
        {
            ok = true,
            e.Id,
            e.Name,
            matchServerId = e.MatchServerId,
            restartNeeded = added || _rt.Settings.RestartNeeded,
            pending,
            message,
            match = FolderViews(),
            matchSplitWarning = SplitWarning(),
        };
    }

    public void OnRegistered(IPAddress? ip)
    {
        var key = CabMatchLookup.Normalize(ip);
        if (key is null) return;
        var folder = FolderForIp(ip);
        var id = folder is null ? "" : IdOf(folder) ?? "";
        _pinByIp[key] = id;
        if (folder is not null) _liveByFolder[folder.Id] = id;
    }

    public MatchmakingConfig? ForIp(IPAddress? ip)
    {
        var key = CabMatchLookup.Normalize(ip);
        string? id;
        if (key is not null && _pinByIp.TryGetValue(key, out var pinned)) id = pinned;
        else id = FolderForIp(ip) is { } f ? IdOf(f) : null;
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _parity.RouteTarget(id, matchingTag: true)?.Mm;
    }

    /// <summary>ServerBook id (or label) to register presence with for a cab at this IP; null means the Client default.</summary>
    public string? PresenceRouteForIp(IPAddress? ip)
    {
        var key = CabMatchLookup.Normalize(ip);
        string? id;
        if (key is not null && _pinByIp.TryGetValue(key, out var pinned)) id = pinned;
        else id = FolderForIp(ip) is { } f ? IdOf(f) : null;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    public View ForFolder(GameFolderEntry e, string? pcbIp, string? running)
    {
        string? serverAddr = null;
        try { serverAddr = _rt.Games.State(e.Id).Server; } catch (GameFolderException) { }
        // Source of truth: this cab's config.ini Server= port (main game port = Client default, extraGame port = that server).
        var liveId = CabGamePorts.ServerIdFromFolder(_rt, serverAddr);
        if (!string.IsNullOrWhiteSpace(running) && _liveByFolder.TryGetValue(e.Id, out var pinned) && string.IsNullOrWhiteSpace(liveId))
            liveId = string.IsNullOrWhiteSpace(pinned) ? null : pinned;
        var intended = string.IsNullOrWhiteSpace(running) ? liveId : (IdOf(e) ?? liveId);
        // When the cab is closed the port is both live and intended. When it is running, a new dropdown choice is pending.
        if (string.IsNullOrWhiteSpace(running)) intended = liveId;
        var id = intended;
        var label = LabelOf(id);
        var liveLabel = LabelOf(liveId);
        var pending = !string.IsNullOrWhiteSpace(running) && !IdsEqual(id, liveId);
        string? note = null;
        if (!string.IsNullOrWhiteSpace(serverAddr) && !CabGamePorts.IsOurs(_rt, serverAddr))
            note = "This cab's config.ini Server= is " + serverAddr + ", which is not a game port on this Client, so the dropdown cannot change it until that is set back to this PC.";
        else if (!string.IsNullOrWhiteSpace(id) && _rt.Servers.List().All(s => s.Id != id))
            note = "The saved server is no longer in the list, so this cab will use the Client default.";
        else if (pending)
            note = "Takes effect next cab start.";
        if (_rt.Settings.RestartNeeded && !string.IsNullOrWhiteSpace(id) && PortNotBound(e))
            note = string.IsNullOrWhiteSpace(note)
                ? "Restart the card server so this cab's matchmaking port can open."
                : note + " Restart the card server so this cab's matchmaking port can open.";
        return new View(string.IsNullOrWhiteSpace(id) ? null : id, label, string.IsNullOrWhiteSpace(liveId) ? null : liveId, liveLabel, pending, note);
    }

    public object ApiView(GameFolderEntry e, string? pcbIp, string? running)
    {
        var v = ForFolder(e, pcbIp, running);
        return new { id = v.Id, label = v.Label, liveId = v.LiveId, liveLabel = v.LiveLabel, pending = v.Pending, note = v.Note };
    }

    public IReadOnlyDictionary<string, object> FolderViews()
    {
        var d = new Dictionary<string, object>();
        foreach (var e in _rt.Games.List())
        {
            string? ip = null, running = null;
            try { ip = GameFolderService.ReadPcbIp(e.Path); } catch { }
            try { running = _rt.Games.State(e.Name).Running; } catch { }
            d[e.Id] = ApiView(e, ip, running);
        }
        return d;
    }

    /// <summary>[2026-11-22] The server a cab actually uses, from its config.ini Server= port (main game port = Client
    /// default, an extraGame port = that server). Never the folder's name.</summary>
    public string? ActualServerName(string? folderId)
    {
        var v = ForFolderId(folderId);
        if (v is null) return null;
        // the user's own saved name for that server (no server names or addresses are built into the Client)
        return string.IsNullOrWhiteSpace(v.LiveLabel) ? null : v.LiveLabel;
    }

    /// <summary>[2026-11-22] Cabs on more than one matchmaking server: say so, neutrally. Whether those servers are linked
    /// (federated) isn't known to the Client, so it never assumes either way and names no particular server.</summary>
    public static string? LinkWarning(IEnumerable<(string Label, string? MatchUrl)> servers)
    {
        var byKey = new Dictionary<string, (string Label, string? Url)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, url) in servers)
        {
            var key = string.IsNullOrWhiteSpace(url) ? "label:" + label : ServerBook.Key(url);
            byKey.TryAdd(key, (label, url));
        }
        if (byKey.Count <= 1) return null;
        var names = byKey.Values.Select(v => v.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return "Cabs here use more than one matchmaking server: " + string.Join(", ", names) + ". Cabs on different servers only match each other if those servers are linked.";
    }

    public string? SplitWarning()
    {
        var used = new List<(string, string?)>();
        foreach (var e in _rt.Games.List())
        {
            string? ip = null, running = null;
            try { ip = GameFolderService.ReadPcbIp(e.Path); } catch { }
            try { running = _rt.Games.State(e.Name).Running; } catch { }
            var v = ForFolder(e, ip, running);
            // intended server (what it will use next boot) plus what a running cab is on now
            used.Add((v.Label, UrlOf(v.Id)));
            if (v.Pending) used.Add((v.LiveLabel, UrlOf(v.LiveId)));
        }
        return LinkWarning(used);
    }

    string? UrlOf(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id) && _rt.Servers.List().FirstOrDefault(s => s.Id == id) is { } e) return e.MatchUrl;
        return _rt.Config.Config.Matchmaking.MatchUrl;
    }

    public IReadOnlyList<object> ServerChoices()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<object>();
        foreach (var s in _rt.Servers.List())
        {
            if (!seen.Add(ServerBook.Key(s.MatchUrl))) continue;
            rows.Add(new { s.Id, s.Label, s.Region, locked = _rt.TagKeys.AccessBlocked(s.Id), lockMessage = _rt.TagKeys.AccessBlocked(s.Id) ? ClientTagKeys.InviteNeededMessage : (string?)null });
        }
        return rows;
    }

    public object DefaultChoice()
    {
        var url = _rt.Config.Config.Matchmaking.MatchUrl;
        if (MatchmakingCarryover.IsEmptyOrStarterUrl(url))
            return new { label = "not set", set = false, hint = MatchmakingCarryover.NoDefaultServer };
        var label = string.IsNullOrWhiteSpace(_rt.Config.Config.Matchmaking.Label) ? "Client default" : _rt.Config.Config.Matchmaking.Label;
        return new { label, set = true };
    }

    public View? ForFolderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        GameFolderEntry e;
        try { e = _rt.Games.Find(id); } catch (GameFolderException) { return null; }
        string? ip = null, running = null;
        try { ip = GameFolderService.ReadPcbIp(e.Path); } catch { }
        try { running = _rt.Games.State(e.Name).Running; } catch { }
        return ForFolder(e, ip, running);
    }

    /// <summary>[2026-12-06 netcode active] The game folder whose config.ini IpAddress is this cab's address (null = none).</summary>
    public GameFolderEntry? FolderOfIp(IPAddress? ip) => FolderForIp(ip);

    GameFolderEntry? FolderForIp(IPAddress? ip)
    {
        var folders = new List<(string Id, string? PcbIp)>();
        var byId = new Dictionary<string, GameFolderEntry>(StringComparer.Ordinal);
        foreach (var e in _rt.Games.List())
        {
            byId[e.Id] = e;
            folders.Add((e.Id, GameFolderService.ReadPcbIp(e.Path)));
        }
        var id = CabMatchLookup.FolderIdForIp(folders, ip);
        return id is not null && byId.TryGetValue(id, out var hit) ? hit : null;
    }

    IEnumerable<string?> AllPcbIps() => _rt.Games.List().Select(e => GameFolderService.ReadPcbIp(e.Path));

    string? IdOf(GameFolderEntry e)
    {
        var id = (e.MatchServerId ?? "").Trim();
        return id.Length == 0 ? null : id;
    }

    /// <summary>[2026-12-08] Plain wording for a cab that uses the Client default while no default matchmaking server is chosen.</summary>
    public const string NoDefaultServerChosen = "No default server chosen";

    string LabelOf(string? id)
    {
        var def = _rt.Config.Config.Matchmaking.Label;
        var fallback = MatchmakingCarryover.IsEmptyOrStarterUrl(_rt.Config.Config.Matchmaking.MatchUrl)
            ? NoDefaultServerChosen
            : (string.IsNullOrWhiteSpace(def) ? "Client default" : "Client default (" + def + ")");
        if (string.IsNullOrWhiteSpace(id)) return fallback;
        var e = _rt.Servers.List().FirstOrDefault(s => s.Id == id);
        return e is null ? fallback : e.Label;   // the user's own saved name
    }

    static bool IdsEqual(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
}
