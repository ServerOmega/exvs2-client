using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2LmStandin.Replays;

namespace Exvs2.CardServer.Web;

/// <summary>Launcher-parity settings (data/client-parity.json), kept apart from client.json.</summary>
public sealed class ParitySettings
{
    /// <summary>Show the player list on this Client's Players page. On by default. Presence is always sent
    /// while a card is in, so this no longer hides anyone from the matchmaker's list.</summary>
    public bool PlayerList { get; set; } = true;
    public int CabDelaySeconds { get; set; } = 3;
    public bool ExternalLm { get; set; }
    /// <summary>Game version to report instead of the one read from the game exe name (null/empty = automatic,
    /// IB-1.13-b106547 from vsac29_Release.exe). See GameVersion.cs.</summary>
    public string? GameVersion { get; set; }
    /// <summary>[2026-11-20 current room] Open the Current room page when one of this Client's cabs joins a room (once per
    /// room; a page with an edit in progress gets a notice with a link instead). On by default.</summary>
    public bool RoomAutoOpen { get; set; } = true;

    public static ParitySettings Load(string dataDir)
    {
        var f = Path.Combine(dataDir, "client-parity.json");
        try { return File.Exists(f) ? JsonSerializer.Deserialize<ParitySettings>(File.ReadAllText(f), ParityJson.Options) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public void Save(string dataDir) => AtomicSettings.Write(Path.Combine(dataDir, "client-parity.json"), JsonSerializer.Serialize(this, ParityJson.Options));
}

/// <summary>
/// Launcher parity for the Client (docs/spec/PARITY.md): cab launching, the player list and
/// matchmaker presence, read-only replays. Separate from ClientRuntime/ClientWeb so other branches merge cleanly.
/// </summary>
public sealed partial class ClientParity : IAsyncDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Source, P2PPingCapability Capability, DateTimeOffset At)> _p2pCapabilities = new();

    internal P2PPingCapability? P2PCapabilityFor(long cardId, string source) =>
        _p2pCapabilities.TryGetValue(cardId, out var saved)
        && PlayerListClient.BaseUrl(saved.Source) == PlayerListClient.BaseUrl(source)
        && DateTimeOffset.UtcNow - saved.At < TimeSpan.FromMinutes(2) ? saved.Capability : null;
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(30);
    /// <summary>[2026-12-10 team-up status] While a card is searching (or waiting for a partner) the heartbeat is shorter, so the
    /// "waiting for your partner" line follows what the matchmaker sees within a few seconds instead of up to 30.</summary>
    public static readonly TimeSpan SearchHeartbeat = TimeSpan.FromSeconds(8);

    /// <summary>The wait before the next presence report: <see cref="SearchHeartbeat"/> while any card here was last seen searching.</summary>
    internal TimeSpan NextHeartbeat()
    {
        try
        {
            foreach (var id in Here.Active())
                if (ConnStatus.TryGetValue(id, out var r) && (r.Search is not null || r.TeamUp is not null)) return SearchHeartbeat;
        }
        catch (Exception) { }
        return Heartbeat;
    }
    private readonly ClientRuntime _rt;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private (string Host, string Kind, DateTimeOffset At) _conn = ("", "unknown", DateTimeOffset.MinValue);
    private string _connWhyLogged = "";

    public ParitySettings Settings { get; }
    public PlayerHideStore Hidden { get; }
    public LocalPlayers Here { get; } = new();
    /// <summary>[2026-12-08 presence] What each card's cab last did (menu / practice / offline), sent with presence.</summary>
    public CardActivityLog Activity { get; } = new();
    /// <summary>[2026-11-19] Seat map: the last card loaded from each cab address (in memory only; addresses never leave
    /// this process).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, (long CardId, DateTimeOffset At)> CabCards { get; } = new();
    /// <summary>[2026-12-05] Per cab: when it came up, whether the game has sent any card request, and the last refusal.
    /// Feeds <see cref="CardLine"/>. In memory only; keyed by the redacted PCB tag, never a card id.</summary>
    public Core.Game.CabCardWatch CardWatch { get; } = new();

    /// <summary>[2026-12-05] The one plain line a cab row shows about its card, or null: a card-server refusal, a card the game
    /// can't read, or "no card read yet". Read only; never a card id or serial. <paramref name="running"/> is the cab's live state.</summary>
    public string? CardLine(GameFolderEntry g, bool running)
    {
        IReadOnlyList<string> tags = Array.Empty<string>();
        try { tags = GameFolderService.PcbTags(g.Path); } catch (Exception) { }
        var refusal = tags.Select(t => CardWatch.Refusal(t, running)).FirstOrDefault(x => x is not null);
        var line = CardReaderCheck.RowLine(refusal, CardReaderCheck.Inspect(g.Path), tags.Any(t => CardWatch.NoCardSeen(t, running)));
        // [2026-12-06 integrity gate] a game exe, hook DLL or bngrw.dll that fails the check: online play is off for this cab, whether or not a server is picked
        if (IntegrityLine(g) is { } off) return off;
        // Ban offline cab mode is independent of the netcode fingerprint check: show it when this PC is banned.
        if (_rt.Moderation?.OfflineLine is { } banned) return banned;
        // [2026-12-15] offline cab mode: netcode settings that still aren't the standard ones
        if (NetcodeLine(g) is { } netOff) return netOff;
        // [2026-12-13] a Client that is out of date plays offline until it is updated
        // (a cab still running from before keeps its online connection until it closes, so only closed or held cabs say it)
        if ((!running || _rt.Outdated.Holds(g.Path)) && _rt.Outdated.RowLine() is { } outdated) return outdated;
        // [2026-12-06 netcode active] a running cab whose netcode didn't turn on (or is still being checked) can't queue online
        if (refusal is null && running && NetLine(g) is { } net) return net;
        return line;
    }

    /// <summary>[2026-12-15] The cab row's red line when the cab plays offline because its netcode settings aren't the standard ones; else null. Read only.</summary>
    public string? NetcodeLine(GameFolderEntry g)
    {
        try { return NetcodeGate.RowLine(g); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
    }

    /// <summary>[2026-12-15] The big red netcode banner: each cab whose netcode settings differ, with each setting, its value and the standard value.</summary>
    public NetcodeBannerView NetcodeView()
    {
        try { return NetcodeGate.View(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return new NetcodeBannerView(Array.Empty<NetcodeBannerCab>()); }
    }

    /// <summary>[2026-12-06 integrity gate] The cab row's red line (and Play's) when its game exe, hook DLL or bngrw.dll fails; else null. Read only.</summary>
    public string? IntegrityLine(GameFolderEntry g)
    {
        try { return Integrity.Check(g).RowLine; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
    }

    /// <summary>[2026-12-06 integrity gate] The red banner: one plain line per failing file per cab, and the same per cab for its row. Read only.</summary>
    public IntegrityView IntegrityView()
    {
        try
        {
            var p = Integrity.Problems();
            // Lines/Items = what the red banner still shows (dismissed ones left out); AllLines and Cabs = every failing file, which the cab
            // row and the Play button keep showing whatever was dismissed. Banner lines name the file and its SHA-256.
            var items = Integrity.VisibleItems(p);
            try { Integrity.NoteChanges(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
            return new IntegrityView(items.Select(i => i.Text).ToList(),
                p.Select(x => new IntegrityCab(x.Folder.Id, x.Cab, x.Verdict.BannerLines(x.Cab, withHashes: true), x.Verdict.RowLine ?? "",
                    x.Verdict.HashLines.Select(h => new IntegrityHashLine(h.PartLabel, h.FoundLabel, h.Approved, h.Text, h.File)).ToList())).ToList(),
                items, p.SelectMany(x => x.Verdict.BannerLines(x.Cab, withHashes: true)).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return new IntegrityView(Array.Empty<string>(), Array.Empty<IntegrityCab>(), Array.Empty<IntegrityItem>(), Array.Empty<string>()); }
    }

    /// <summary>[2026-12-06] One plain line when this cab would go online but its bngrw.dll isn't a supported one (or is missing); else null. Read only.</summary>
    public string? ReaderLine(GameFolderEntry g)
    {
        try
        {
            if (!File.Exists(Path.Combine(g.Path, ExactExeRunningCheck.CabExe))) return null;
            if (!Match.FolderGoesOnline(g.Id)) return null;
            var ev = Cabs.CardReaders.Evaluate(g.Path, requireSupported: true, forLaunch: false);
            return ev.Kind == CardReaderTrust.Kind.Block ? ev.Message : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
    }

    /// <summary>[2026-12-06 game exe allowlist] One plain line when this cab would go online but its game exe isn't the original; else null. Read only.</summary>
    public string? ExeLine(GameFolderEntry g)
    {
        try
        {
            if (!File.Exists(GameExeTrust.CabPath(g.Path))) return null;
            if (!Match.FolderGoesOnline(g.Id)) return null;
            var ev = Cabs.GameExes.Evaluate(g.Path, requireOfficial: true, forLaunch: false);
            return ev.Kind == GameExeTrust.Kind.Block ? ev.Message : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
    }

    /// <summary>[2026-12-06 netcode active] One plain line when this running cab would go online but can't (netcode off, or still being
    /// checked right after it came up); else null. Read only.</summary>
    public string? NetLine(GameFolderEntry g)
    {
        try
        {
            if (!Match.FolderGoesOnline(g.Id)) return null;
            return NetGate.RowLine(g);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
    }

    /// <summary>[2026-12-05] True when this closed cab's Server= is on this PC but on a port this Client doesn't open (the cab row shows
    /// <see cref="CabMatchBook.StalePortLine"/> and a Fix button).</summary>
    public bool StalePort(GameFolderEntry g) { try { return Match.PointsAtClosedPort(g); } catch (Exception) { return false; } }

    /// <summary>[2026-12-05] Warn only: log a cab's card-reader problem (and a Server= port the Client isn't listening on) when Play is
    /// pressed. Play still goes ahead.</summary>
    internal void WarnCardReader(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                var g = _rt.Games.Find(id);
                if (CardReaderCheck.Line(CardReaderCheck.Inspect(g.Path)) is { } line) _rt.Log.Warn("cabs", $"{_rt.CabName(g.Id)}: {line}");
                var reader = Cabs.CardReaders.Evaluate(g.Path, requireSupported: false, forLaunch: false);
                if (reader.Kind == CardReaderTrust.Kind.Warn && reader.Message is { } rw) _rt.Log.Warn("cabs", $"{_rt.CabName(g.Id)}: {rw}");
                var exeAdvice = Cabs.GameExes.Evaluate(g.Path, requireOfficial: false, forLaunch: false);
                if (exeAdvice.Kind == GameExeTrust.Kind.Warn && exeAdvice.Message is { } ew) _rt.Log.Warn("cabs", $"{_rt.CabName(g.Id)}: {ew}");
                if (StalePort(g)) _rt.Log.Warn("cabs", $"{_rt.CabName(g.Id)}: {CabMatchBook.StalePortLine}");
            }
            catch (GameFolderException) { }
        }
    }
    public PlayerListClient Remote { get; internal set; }
    public CabLauncher Cabs { get; internal set; }
    /// <summary>[2026-11-28] Linux: Steam / Proton / Wine builds and gamemoderun / gamescope found on this PC (cached, Refresh rescans).</summary>
    public LinuxRunnerCache Runners { get; internal set; } = new();
    public CabMatchBook Match { get; }
    /// <summary>[2026-12-06 netcode active] Per-cab online check (game exe + netcode on), used at RegisterPcb, on the cab row and in presence.</summary>
    public CabNetGate NetGate { get; }
    /// <summary>[2026-12-06 integrity gate] Per cab: game exe + hook DLL + bngrw.dll. A cab that fails gets no online matchmaker from this
    /// card server, whether or not a server is picked; the red banner, the cab row, Play and presence all read it.</summary>
    public CabIntegrityGate Integrity { get; }
    /// <summary>[2026-12-15] Offline cab mode for a cab whose netcode settings aren't the standard ones.</summary>
    public NetcodeCabGate NetcodeGate { get; }
    /// <summary>Logs a cab or game LM crash / unexpected exit as an error (Local/Parity/CabWatch.cs).</summary>
    public CabWatch Watch { get; }
    /// <summary>[2026-12-04] Ends a cab or official LM process whose window has closed but the process is still running.</summary>
    public Local.Parity.CabWindowQuit? WindowQuit { get; private set; }
    /// <summary>[2026-11-27 arrange cabs] The cab window tiler (Cabs › Arrange windows).</summary>
    public Local.Arrange.CabArranger Arrange { get; }
    /// <summary>Tests: replace the adapter check (no network). Null = <see cref="Link"/> over the game's routes.</summary>
    public Func<string?, int, string>? ConnectionProbe { get; set; }
    public int PresenceSent { get; private set; }
    /// <summary>[2026-11-21] Auto-detected regions from the matchmaker's presence reply (never an IP, never the server's region).</summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> AutoRegion = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Url, string Secret)> _sentTo = new();
    public int PresenceLeft { get; private set; }
    /// <summary>[2026-11-20 current room] Polls the matchmaker's room view for the cards in here (ClientCurrentRoom.cs).</summary>
    public CurrentRoomWatch Room { get; }
    internal ClientContinueDiagnostics ContinueDiagnostics { get; }
    /// <summary>[2026-11-23 confirmed leaderboard] Result claims to the matchmakers (ResultClaimQueue.cs).</summary>
    public ResultClaimQueue Claims { get; }
    /// <summary>[2026-11-23 result-fixes] Leaderboard snapshots after a saved online result.</summary>
    public LeaderboardSnapshotSubmitter Boards { get; }
    private ServerContext? _ctx;

    // [2026-11-20] connection filter (exvs2-lobbies ONLINE_MATCHMAKING.md "Connection filter")
    /// <summary>Each card's filter (anyone / wired-only, + strict wired), owner-only.</summary>
    public ConnFilterStore Filters { get; }
    /// <summary>[2026-11-20 player region] Each card's own region tag (or None), owner-only.</summary>
    public PlayerRegionStore Regions { get; }
    /// <summary>[2026-12-08 profiles] The retired per-card profile share file; every profile is always shared now.</summary>
    public ProfileShareStore Share { get; }
    /// <summary>The adapter that carries the game's routes (matchmaker, relay hub, default route for peers).</summary>
    public Local.Net.GameLink Link { get; }
    /// <summary>The matchmaker's last connection-filter answer per card (local display only).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<long, ConnReply> ConnStatus { get; } = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _sessionByCard = new();
    private readonly Dictionary<string, Local.Net.LinkProbeClient> _probes = new();
    private readonly object _probeGate = new();
    private IReadOnlyList<Local.Net.GameRoute> _routes = Array.Empty<Local.Net.GameRoute>();
    /// <summary>Tests: turn off the UDP probe answerer.</summary>
    public bool AnswerProbes { get; set; } = true;

    public ClientParity(ClientRuntime rt, HttpMessageHandler? matchmaker = null, CabLauncher? cabs = null)
    {
        _rt = rt;
        Settings = ParitySettings.Load(rt.Config.DataDir);
        Hidden = new PlayerHideStore(rt.Config.DataDir);
        Remote = new PlayerListClient(matchmaker);
        Cabs = cabs ?? new CabLauncher(rt.Config.DataDir, rt.Games, hooks: new HookTrust(rt.Config.DataDir, () => rt.Hooks.HasShipped ? rt.Hooks.ShippedDll : null) { Allowed = rt.AllowedHooks });
        Cabs.Hooks.Allowed ??= rt.AllowedHooks;
        Arrange = new Local.Arrange.CabArranger(rt.Config.DataDir, () => rt.Games.List(), launching: () => Cabs.Starting, log: m => rt.Log.Info("cabs", m));
        Cabs.Launched += _ => Arrange.CabsStarted();
        Cabs.GamescopeTile = (id, starting) => Arrange.LaunchTileSize(id, starting);   // [2026-11-28 Linux tiler]
        Watch = new CabWatch(() => rt.Games.List(), rt.Log, display: g => ClientCardSwitch.CabDisplayName(rt, g.Id, g.Name));
        Watch.Exited += (folder, lm) => { if (!lm) CabClosed(folder); };
        Watch.Stopped += OnCabStopped;
        Filters = new ConnFilterStore(rt.Config.DataDir);
        Regions = new PlayerRegionStore(rt.Config.DataDir);
        Share = new ProfileShareStore(rt.Config.DataDir);
        Link = new Local.Net.GameLink();
        Room = new CurrentRoomWatch(rt, this, matchmaker);
        ContinueDiagnostics = new ClientContinueDiagnostics(rt);
        Claims = new ResultClaimQueue(Path.Combine(rt.Config.DataDir, ResultClaimQueue.FileName), SecretForMatchUrl, matchmaker)
        {
            Log = m => rt.Log.Info("claims", m),
            OnPilotClaimed = h => rt.NotePilotClaim(h),
        };
        Boards = new LeaderboardSnapshotSubmitter(
            () => _rt.Config.Config.Matchmaking,
            tag => SecretForMatchUrl(_rt.Config.Config.Matchmaking.MatchUrl) ?? SecretForMatchUrl(tag),
            () => AllCards(_ctx),
            matchmaker)
        {
            Log = m => rt.Log.Info("leaderboard", m),
            Grades = () => Exvs2.CardServer.Core.Game.GameTables.GradeThresholds(_rt.Config.Config.GameData.TablesPath),
            FavoriteSuits = () => new Exvs2.CardServer.Core.Stats.PlayStats(_ctx!.Db).FavoriteSuits(),
            Usage = () => new Exvs2.CardServer.Core.Stats.PlayStats(_ctx!.Db).UsageByCard(),
            KeptKeys = () => _ctx?.Cards.BoardKeys(),
            KeptHidden = () => _ctx?.Cards.BoardHidden(),
        };
        // [2026-11-25 server package] inside the EXVS2 Server package: the per-board top suit, as the old card server sent
        if (rt.ServerProfile) Boards.TopSuits = id => _ctx is { } cx ? new Core.Play.CombatStats(cx.Db).TopSuitsByBoard(id) : default;
        Match = new CabMatchBook(rt, this);
        Cabs.Installer ??= rt.Hooks;
        Cabs.OfficialHookRequiredFor ??= name => Match.FolderGoesOnline(name);
        Cabs.OutdatedNote ??= () => _rt.Outdated.RowLine();   // [2026-12-13] an out-of-date Client starts cabs for offline play only
        Cabs.BanNote ??= () => _rt.Moderation?.OfflineLine;   // a ban starts cabs for offline play only
        Cabs.OfficialLmExePath ??= () => rt.OfficialLmExeToCheck();
        // [2026-12-06 netcode active] per cab: game exe + the hook's own netcode report decide whether it may queue online
        NetGate = new CabNetGate(() => rt.Games.List(), () => Cabs.GameExes,
            g => CabRunning(g.Path),
            ip => Match.FolderOfIp(ip), id => rt.CabName(id), warn: m => rt.Log.Warn("cabs", m), info: m => rt.Log.Info("cabs", m));
        Integrity = new CabIntegrityGate(() => rt.Games.List(), new CabIntegrity(Cabs.GameExes, Cabs.Hooks, Cabs.CardReaders),
            g => { try { return !string.IsNullOrWhiteSpace(rt.Games.State(g.Id).Running); } catch (GameFolderException) { return false; } },
            ip => Match.FolderOfIp(ip), id => rt.CabName(id), warn: m => rt.Log.Warn("cabs", m), info: m => rt.Log.Info("cabs", m));
        NetcodeGate = new NetcodeCabGate(() => rt.Games.List(),
            g => { try { return !string.IsNullOrWhiteSpace(rt.Games.State(g.Id).Running); } catch (GameFolderException) { return false; } },
            id => rt.CabName(id), warn: m => rt.Log.Warn("cabs", m))
        { HookMismatches = path => rt.Hooks.FolderNetcodeMismatches(path) };
        Cabs.OnCabStart = g => Integrity.Reshow(g);   // Play / any launch of a cab is a fresh check for its dismissed banner lines
        Link.Changed += () =>
        {
            // adapter changed (cable pulled, Wi-Fi joined, VPN up): re-detect and tell the matchmaker now
            if (_cts.IsCancellationRequested) return;
            var ids = Here.Active();
            if (Sending(ids)) _ = Task.Run(() => SendAsync(ids, _cts.Token));
        };
    }

    /// <summary>[2026-12-16 load exit] The cab process is gone and its exit is known. A quit or a process end during
    /// loading is recorded for the Current room, and so is a close while connecting to a formed live room whose battle has
    /// not started (phase 0 or -1). A crash, a hang, or a stop this Client asked for is not. Every close is logged with its
    /// phase, exit code, room state and resulting kind.</summary>
    private void OnCabStopped(CabWatch.CabStop stop)
    {
        try
        {
            var at = new DateTimeOffset(DateTime.SpecifyKind(stop.ExitedUtc, DateTimeKind.Utc));
            var phase = HookExitContext.ReadPhase(stop.Folder);
            var cards = CardsInFolder(stop.Folder);
            var room = Room.LocalLoadExitRoomState(cards, stop.Folder, DateTimeOffset.UtcNow, at);
            var kind = LoadExit.Kind(phase?.Phase, phase?.At, at, stop.ExitCode, stop.CrashCode, stop.ClosedByClient)
                       ?? LoadExit.ConnectingKind(phase?.Phase, phase?.At, at, stop.ExitCode, stop.CrashCode, stop.ClosedByClient, room.ConnectingInFormedRoom);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var cab = LoadExitCabName(stop.Folder);
            var exit = stop.ExitCode is int code ? CabWatch.Code(code) : "unknown";
            var ph = phase is { } p ? HookExitContext.PhaseName(p.Phase) : "unknown";
            var how = stop.ClosedByClient ? " (stopped by this Client)" : stop.CrashCode is uint cc ? $" (crash 0x{cc.ToString("X8", inv)})" : "";
            _rt.Log.Info("room", $"Cab closed: {cab}; phase {ph}; exit code {exit}{how}; {room.Text}; " +
                                $"quit-during-loading kind: {kind ?? "none"}.");
            if (kind is null) return;
            Room.NoteLocalLoadExit(cards, kind, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _rt.Log.Warn("room", "Couldn't record the cab closing during loading: " + ex.GetType().Name); }
    }

    /// <summary>The cab's shown name for the log (as in the Client window), or the folder's own name; never its full path.</summary>
    private string LoadExitCabName(string folder)
    {
        try
        {
            var g = _rt.Games.List().FirstOrDefault(x => string.Equals(Path.GetFullPath(x.Path).TrimEnd('\\', '/'), Path.GetFullPath(folder).TrimEnd('\\', '/'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (g is not null) return ClientCardSwitch.CabDisplayName(_rt, g.Id, g.Name);
        }
        catch (Exception) { }
        try { return new DirectoryInfo(folder.TrimEnd('\\', '/')).Name; } catch (Exception) { return "a cab"; }
    }

    /// <summary>
    /// [2026-11-21] The cab in this folder is gone (process exit or Stop): end its card sessions at once, apply a
    /// pending matchmaking-server change, and free its LM seat.
    /// </summary>
    internal void CabClosed(string folder)
    {
        var ids = CardsInFolder(folder);
        try { CabSessions.EndForFolder(_rt, folder); } catch (Exception ex) when (ex is not OperationCanceledException) { _rt.Log.Warn("cards", "Couldn't end the closed cab's card session: " + ex.GetType().Name); }
        foreach (var id in ids) { Here.Drop(id); Activity.Forget(id); }
        try { Room.CabClosed(ids); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException)
        { _rt.Log.Warn("relay", "Couldn't clear the closed cab's transport grant: " + ex.GetType().Name); }
        if (ids.Count > 0 && _rt.Server?.Context is { } leaveCtx)
            _ = Task.Run(() => LeaveCardsAsync(ids, leaveCtx, _cts.Token));
        try
        {
            var g = _rt.Games.List().FirstOrDefault(x => string.Equals(Path.GetFullPath(x.Path).TrimEnd('\\', '/'), Path.GetFullPath(folder).TrimEnd('\\', '/'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (g is not null) Match.ApplyPending(g);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
        _ = Task.Run(() => FreeSeatOfClosedCabAsync(folder));
    }

    /// <summary>[2026-11-20 item 12] A cab's game process exited: free its LM seat now (the seat map and the hub show it
    /// free at once) instead of after the LM's idle timeout. Retries for a few seconds while the link goes quiet.</summary>
    internal async Task FreeSeatOfClosedCabAsync(string folder)
    {
        try
        {
            var g = _rt.Games.List().FirstOrDefault(x => string.Equals(Path.GetFullPath(x.Path).TrimEnd('\\', '/'), Path.GetFullPath(folder).TrimEnd('\\', '/'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (g is null) return;
            var st = _rt.Games.State(g.Name);
            if (st.Terminal is not int seat) return;
            foreach (var wait in new[] { 0, 1200, 2500 })
            {
                if (wait > 0) await Task.Delay(wait, _cts.Token);
                if (_rt.Lm.ReleaseClosedCab(seat, st.PcbIp) > 0) return;
                if (!_rt.Lm.TakenSeatNumbers().Contains(seat)) return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _rt.Log.Warn("lm", "Couldn't free the closed cab's seat: " + ex.GetType().Name); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Cards last seen on this folder's cab (by PCB IP and by the folder's session tag).</summary>
    internal List<long> CardsInFolder(string folder)
    {
        var ids = new HashSet<long>();
        try
        {
            var key = Local.GameFiles.CabMatchLookup.Normalize(Local.GameFiles.GameFolderService.ReadPcbIp(folder));
            if (key is not null && CabCards.TryGetValue(key, out var cc)) ids.Add(cc.CardId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        try
        {
            var tags = Local.GameFiles.GameFolderService.PcbTags(folder);
            var ctx = _rt.Server?.Context;
            if (tags.Count > 0 && ctx is not null)
                foreach (var s in ctx.Cards.OpenSessions())
                    if (s.CardId is long id && tags.Contains(s.Pcb ?? "", StringComparer.OrdinalIgnoreCase))
                        ids.Add(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        return ids.ToList();
    }

    /// <summary>[2026-11-21] Tell the matchmaker these cards are out, so /players and /status drop them at once.</summary>
    async Task LeaveCardsAsync(IReadOnlyList<long> ids, ServerContext ctx, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            foreach (var id in ids.Distinct())
            {
                if (Here.Active().Contains(id)) continue; // a newer card-in superseded this queued leave
                var c = ctx.Cards.FindById(id);
                if (c is null || c.PilotId == 0) continue;
                var targets = new List<(string Url, string Secret)>();
                if (PresenceTarget(id) is { } now) targets.Add(now);
                if (_sentTo.TryGetValue(id, out var sent)) targets.Add(sent);
                foreach (var t in targets.GroupBy(x => PlayerListClient.BaseUrl(x.Url) ?? x.Url, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
                {
                    try { await Remote.LeaveAsync(t.Url, t.Secret, c.PilotId, ct); PresenceLeft++; }
                    catch (Exception) { }
                }
                _sentTo.TryRemove(id, out _);
            }
        }
        finally { _sendGate.Release(); }
    }

    /// <summary>Presence always goes out while a card is in, so every online Client is visible and reports
    /// hook and netcode data. The operator player-list setting only controls this Client's Players page.</summary>
    public bool Sending(IEnumerable<long> ids) => true;

    /// <summary>Called each time the card server (re)starts.</summary>
    public void Attach(ServerContext ctx)
    {
        _ctx = ctx;
        CabSessions.EndStale(_rt, ctx);
        Match.NoteBoundPorts();
        Match.MigrateClosed();
        ctx.Game.CardActivity += (id, kind) => Activity.Note(id, kind);   // [2026-12-08 presence]
        ctx.Game.CardSeen += id =>
        {
            Here.Seen(id);
            if (Sending(new[] { id })) _ = Task.Run(() => SendAsync(new[] { id }, _cts.Token));
        };
        // [2026-12-08, from #15 by ahhlun] card out (the game's charge request ended this cab's card session): stop presence now
        // and tell the matchmaker these cards left, instead of waiting for the 10-minute idle or the cab to close
        ctx.Game.CardSessionsEnded += ids =>
        {
            foreach (var id in ids) { Here.Drop(id); Activity.Forget(id); }
            // [2026-12-09 auto team sync] the card is out of the cab: teams made during the session reach it now
            if (ids.Count > 0 && _rt.TeamSync is { } teamSync) _ = Task.Run(() => teamSync(ids.ToList(), _cts.Token));
            if (ids.Count > 0 && _rt.Server?.Context is { } outCtx)
                _ = Task.Run(() => LeaveCardsAsync(ids, outCtx, _cts.Token));
        };
        // [2026-11-20 split cabs] cabs on an extra game port use that port's saved server (results label, SRV_MATCH, presence).
        // [2026-11-23] matchingTag true: those cabs still get the custom-room matching tag; the room itself is looked up on the Client's active registry.
        ctx.Game.RouteMatchmaking = route => RouteTarget(route, matchingTag: true)?.Mm;
        ctx.Game.CabMatchmaking = ip => Match.ForIp(ip);
        // [2026-12-08 ranks-badges] the tag secret saved for that matchmaker (a cab on an extra game port or per-cab server)
        ctx.Game.TagSecretFor = mm => SecretForMatchUrl(mm.MatchUrl) ?? SecretForMatchUrl(mm.EffectiveTagUrl());
        // invite-only and this Client has no key: cabs still boot, but they get no SRV_MATCH (they cannot queue)
        ctx.Game.GateMatchmaking = mm =>
        {
            if (string.IsNullOrWhiteSpace(mm.MatchUrl)) return mm;
            var e = _rt.Servers.FindByUrl(mm.MatchUrl);
            if (e is null || !_rt.TagKeys.AccessBlocked(e.Id)) return mm;
            return new Core.Config.MatchmakingConfig
            {
                Label = mm.Label, MatchUrl = "", TagUrl = mm.TagUrl, TagSecretFile = mm.TagSecretFile,
                StunHost = mm.StunHost, StunPort = mm.StunPort, SendMatchingTag = mm.SendMatchingTag, TimeoutMs = mm.TimeoutMs,
            };
        };
        // [2026-12-06 netcode active] a cab whose game exe isn't the original or whose netcode didn't turn on gets no matchmaker this boot
        ctx.Game.CabOnlineGate = (pcb, ip) => NetGate.AllowQueue(pcb, ip);
        // [2026-12-06 integrity gate] every cab boot, with or without a server picked: a cab whose game exe, hook DLL or bngrw.dll fails gets no matchmaker
        // [2026-12-13] an out-of-date Client plays offline: a cab that starts while a newer Client is out (or a matchmaker said this one is too old)
        // gets no matchmaker, like a cab whose files failed. A cab already running keeps the connection it booted with.
        ctx.Game.CabIntegrityBoot = (pcb, ip) =>
        {
            var passed = Integrity.AllowBoot(pcb, ip);
            GameFolderEntry? entry = null;
            try { entry = Integrity.FolderFor(pcb, ip); } catch (Exception) { }
            // [2026-12-15] offline cab mode: a cab whose netcode settings still aren't the standard ones gets no matchmaker this boot
            var netcodeOk = NetcodeGate.AllowBoot(entry);
            // A ban puts every cab offline, including one started later while the ban is in effect. The netcode verdict is still recorded.
            return !_rt.Outdated.CutBoot(entry?.Path) && passed && netcodeOk && _rt.Moderation?.HoldBoot != true && _rt.Moderation?.CabsOffline != true;
        };
        ctx.Game.CabIntegrityBlocked = pcb => Integrity.BlockedForPcb(pcb) || _rt.Outdated.Active || NetcodeGate.Blocked(Integrity.FolderOfPcb(pcb))
            || _rt.Moderation?.CabsOffline == true;
        ctx.Game.CabLiveOffline = _ => _rt.Moderation?.CabsOffline == true;
        ctx.Game.CabBanCut = () => _rt.Moderation?.HoldBoot == true || _rt.Moderation?.CabsOffline == true;
        ctx.Game.IsLmPeer = (pcb, ip) => _rt.IsLmPeer(pcb, ip);
        ctx.Game.CardEvent += (pcb, kind) => CardWatch.Note(pcb, kind);
        ctx.Game.CabinetRegistered += ip =>
        {
            Match.OnRegistered(ip);
            _rt.CabLink.Kick(ip);   // [2026-12-09] can this cab reach the matchmaker's network check? One plain line on Home if not
            if (ip is null) return;
            var key = Local.GameFiles.CabMatchLookup.Normalize(ip);
            if (key is null || !CabCards.TryGetValue(key, out var cc)) return;
            var route = Match.PresenceRouteForIp(ip);
            if (route is null) _routeByCard.TryRemove(cc.CardId, out _);
            else _routeByCard[cc.CardId] = route;
        };
        ctx.Game.CardSeenRoute += (id, route) =>
        {
            if (route is null) _routeByCard.TryRemove(id, out _);
            else _routeByCard[id] = route;
        };
        ctx.Game.CabinetMatchmakingRegistered += (pcb, ip, url, held) =>
        {
            // A boot held offline by a gate reached no server: keep the cab's current pin, do not move it to the new server.
            if (held || string.IsNullOrWhiteSpace(url) || SecretForMatchUrl(url) is not { Length: > 0 } secret) return;
            // Same lookup as the integrity check: the cab's PCB tag first, then its address (an address shared by two
            // folders, or one that is not in config.ini, finds nothing).
            if (Integrity.FolderFor(pcb, ip) is not { } folder) return;
            CabPins.Registered(folder.Path, url, secret);
            var ids = CardsInFolder(folder.Path);
            if (Sending(ids)) _ = Task.Run(() => SendAsync(ids, _cts.Token));
        };
        // [2026-11-22 drops] the game says a match failed (a disconnect or a failed load): end the room view and tell the matchmaker
        ctx.Game.FailedBattle += f => Room.FailedBattle(f);
        // [2026-11-23 confirmed leaderboard] every online result (and every drop) is confirmed to that match's matchmaker
        ctx.Game.ResultClaimed += c => Claims.Enqueue(c);
        ctx.Game.OnlineResultSaved += id =>
        {
            try { ContinueDiagnostics.ResultSaved(id); }
            catch (Exception ex) { _rt.Log.Warn("continue-diagnostic", "Hook continuation observation unavailable: " + ex.GetType().Name); }
            Here.MatchDone(id);
            Room.ResultSaved(id);
            Boards.KickAfterResult();
            if (Sending(new[] { id })) _ = Task.Run(() => SendAsync(new[] { id }, _cts.Token));
        };
        ctx.Game.CardSeenAt += (id, ip) =>
        {
            if (ip is null) return;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var key = ip.ToString();
            foreach (var kv in CabCards) if (kv.Value.CardId == id && kv.Key != key) CabCards.TryRemove(kv.Key, out _);   // a card is in one cab
            CabCards[key] = (id, DateTimeOffset.UtcNow);
            // extra game-port route already set by CardSeenRoute wins; otherwise the folder's matchmaking server
            if (!_routeByCard.ContainsKey(id) && Match.PresenceRouteForIp(ip) is { } folderRoute)
                _routeByCard[id] = folderRoute;
        };
    }

    public void Start()
    {
        _loop ??= LoopAsync();
        Watch.Start();
        WindowQuit ??= new Local.Parity.CabWindowQuit(
            () => _rt.Games.List(),
            _rt.SeatChange.Processes,
            pid => Arrange.Windows.WindowsOf(pid),
            (g, pid) => _rt.SeatChange.KillTargetFor(g, pid),
            _rt.Log,
            display: g => ClientCardSwitch.CabDisplayName(_rt, g.Id, g.Name),
            alreadyStopping: name => _rt.SeatChange.StopStatus(name) is { Phase: "closing" or "force-closing" });
        WindowQuit.Start();
        Room.Start(); Claims.Start(); Boards.Start();
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(NextHeartbeat(), _cts.Token); } catch (OperationCanceledException) { break; }
            try { KeepPlayingCardsActive(); } catch (Exception) { }
            var ids = Here.Active();
            if (Sending(ids)) try { await SendAsync(ids, _cts.Token); } catch (Exception) { }
            PruneProbes(ids);
        }
    }

    /// <summary>The game version this Client reports: the operator's override, else from the game exe name
    /// (vsac29_Release.exe → "IB-1.13-b106547"), else that. TODO: the game's own m_GameVersion once read.</summary>
    public string GameVersion() => Local.GameFiles.GameVersion.Resolve(Settings.GameVersion, _rt.Games.List().Select(g => (string?)g.Path));

    /// <summary>True while the game version is the automatic exe-name placeholder (no real reported value yet).</summary>
    public bool GameVersionIsPlaceholder => Core.BuildInfo.CleanVersion(Settings.GameVersion) is null;

    /// <summary>
    /// [2026-11-20] wired / wifi / unknown for the adapters that carry the GAME's traffic: the route to the matchmaker,
    /// to the relay hub (relay mode) and the default route direct peer traffic takes; the worst one wins. Re-checked every
    /// 30 s and right after any adapter change. Only the word leaves this PC.
    /// [2026-12-17] While a card is searching, the adapter is read again on that send (every few seconds), and an unknown
    /// answer is never cached, so a network that comes up late does not stick.
    /// </summary>
    public string Connection() => Connection(null);

    /// <summary>True while any card in at this Client was last reported as searching or waiting on a partner.</summary>
    private bool AnySearching()
    {
        try
        {
            foreach (var id in Here.Active())
                if (ConnStatus.TryGetValue(id, out var r) && (r.Search is not null || r.TeamUp is not null)) return true;
        }
        catch (Exception) { }
        return false;
    }

    /// <summary>[2026-11-22] The same for a given matchmaker (a cab routed to another server checks the route to THAT
    /// server); null = the Client's active server.</summary>
    /// <summary>[2026-12-20 VPN tag] Per matchmaker host: whether the game's routes go out of a VPN adapter, cached 30 s.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Vpn, DateTimeOffset At)> _vpn = new(StringComparer.OrdinalIgnoreCase);

    public bool Vpn(string? matchUrl)
    {
        var url = string.IsNullOrWhiteSpace(matchUrl) ? _rt.Config.Config.Matchmaking.MatchUrl : matchUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (VpnProbe is { } probe) { try { return probe(u.Host); } catch { return false; } }
        if (_vpn.TryGetValue(u.Host, out var c) && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(30)) return c.Vpn;
        bool vpn;
        try { vpn = Link.DetectVpn(GameTargets(u)); } catch (Exception) { vpn = false; }
        _vpn[u.Host] = (vpn, DateTimeOffset.UtcNow);
        return vpn;
    }

    /// <summary>Tests: replaces the VPN check (host → vpn).</summary>
    public Func<string, bool>? VpnProbe { get; set; }

    public string Connection(string? matchUrl)
    {
        var url = string.IsNullOrWhiteSpace(matchUrl) ? _rt.Config.Config.Matchmaking.MatchUrl : matchUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "unknown";
        if (ConnectionProbe is { } probe)
        {
            if (_conn.Host == u.Host && DateTimeOffset.UtcNow - _conn.At < TimeSpan.FromMinutes(1)) return _conn.Kind;
            string kind;
            try { kind = Badges.Connection(probe(u.Host, u.Port)); } catch { kind = "unknown"; }
            _conn = (u.Host, kind, DateTimeOffset.UtcNow);
            return kind;
        }
        try
        {
            // a search re-reads even when a wired / Wi-Fi answer is still inside the 30 s cache
            if (AnySearching()) Link.Invalidate();
            var k = Link.Detect(GameTargets(u), out var routes);
            _routes = routes;
            NoteConnection(k);
            return Badges.Connection(k);
        }
        catch (Exception) { return "unknown"; }
    }

    /// <summary>Local log only, and only when the reason changes. The phrase has no adapter name, SSID or address.</summary>
    private void NoteConnection(string kind)
    {
        if (kind is "wired" or "wifi") { _connWhyLogged = ""; return; }
        var why = string.IsNullOrWhiteSpace(Link.Why) ? "could not tell wired from Wi-Fi" : Link.Why;
        if (why == _connWhyLogged) return;
        _connWhyLogged = why;
        try { _rt.Log.Info("network", "Connection type is unknown: " + why + "."); } catch (Exception) { }
    }

    /// <summary>
    /// [2026-11-22] The word to show for a card: the matchmaker's effective word, except that a Client-reported "wired"
    /// whose probes haven't produced a verdict yet ("none" / "checking") stays "wired" instead of flashing Unknown. A
    /// wireless-like verdict still shows Unknown (the matchmaker's check against a wrong report).
    /// </summary>
    public static string Shown(Local.Parity.ConnReply? r, string local)
    {
        if (r is null || !r.Enabled) return local;
        if (r.Effective == "unknown" && r.Reported == "wired" && r.Probe is "none" or "checking") return "wired";
        return r.Effective;
    }

    /// <summary>
    /// [2026-11-22] Cards stay "active" (presence + probe answerer running) while a running cab holds an open card
    /// session for them, not just for 10 minutes after the card was put in: a long search or a run of matches used to
    /// drop the card, so the matchmaker lost its presence and probes and showed the player as Unknown.
    /// </summary>
    internal void KeepPlayingCardsActive()
    {
        var ctx = _rt.Server?.Context;
        if (ctx is null) return;
        IReadOnlyList<Core.Cards.CardStore.OpenSessionRow> sessions;
        try { sessions = ctx.Cards.OpenSessions(); } catch (Exception) { return; }
        if (!sessions.Any(s => s.CardId is not null)) return;
        foreach (var g in _rt.Games.List())
        {
            try
            {
                if (!_rt.SeatChange.IsRunning(g.Id)) continue;
                var tags = Local.GameFiles.GameFolderService.PcbTags(g.Path);
                if (tags.Count == 0) continue;
                foreach (var s in sessions)
                    if (s.CardId is long id && tags.Contains(s.Pcb ?? "", StringComparer.OrdinalIgnoreCase)) Here.Seen(id);
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or FormatException or InvalidOperationException) { }
        }
    }

    /// <summary>The per-route kinds from the last check (local page only; target words, no addresses).</summary>
    public IReadOnlyList<Local.Net.GameRoute> Routes => _routes;

    private IEnumerable<(string, string?)> GameTargets(Uri matchmaker)
    {
        yield return ("matchmaker", matchmaker.Host);
        var lm = _rt.Settings.Lm;
        if (lm.Mode == LmMode.Relay && !string.IsNullOrWhiteSpace(lm.HubHost)) yield return ("relay hub", lm.HubHost);
        yield return ("internet (players)", Local.Net.GameLink.DefaultRouteProbe.ToString());
    }

    /// <summary>Starts (or keeps) the UDP answerer for a probe session the matchmaker issued.</summary>
    private void UseProbe(long cardId, string host, ConnReply r)
    {
        if (r.ProbeSession is null || r.ProbePort <= 0) { _sessionByCard.TryRemove(cardId, out _); return; }
        _sessionByCard[cardId] = r.ProbeSession;
        if (!AnswerProbes) return;
        lock (_probeGate)
        {
            if (_probes.TryGetValue(r.ProbeSession, out var have)) { have.LastUsed = DateTimeOffset.UtcNow; return; }
            try { _probes[r.ProbeSession] = new Local.Net.LinkProbeClient(host, r.ProbePort, r.ProbeSession); }
            catch (ArgumentException) { }
        }
    }

    /// <summary>Stops answerers whose cards went idle (or were replaced by a new session).</summary>
    private void PruneProbes(IReadOnlyList<long> active)
    {
        List<Local.Net.LinkProbeClient> stop = new();
        foreach (var id in _sessionByCard.Keys.Where(id => !active.Contains(id)).ToList()) { _sessionByCard.TryRemove(id, out _); ConnStatus.TryRemove(id, out _); }
        foreach (var id in _p2pCapabilities.Keys.Where(id => !active.Contains(id)).ToList()) _p2pCapabilities.TryRemove(id, out _);
        var live = _sessionByCard.Values.ToHashSet();
        lock (_probeGate)
            foreach (var kv in _probes.Where(kv => !live.Contains(kv.Key)).ToList()) { stop.Add(kv.Value); _probes.Remove(kv.Key); }
        foreach (var p in stop) _ = p.DisposeAsync().AsTask();
    }

    public int ProbeAnswerers { get { lock (_probeGate) return _probes.Count; } }

    /// <summary>stable/unstable from the relay's hub ping window; without a relay it is unknown.</summary>
    public string Quality()
    {
        var st = _rt.Lm.Status();
        if (st.Mode != LmMode.Relay || st.State != LmState.Running || !st.HubConnected) return "unknown";
        try { return Badges.Quality(_rt.Lm.Node?.Link.Badge()); } catch { return "unknown"; }
    }

    public async Task SendAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try { await SendCoreAsync(ids, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException) { }
        finally { _sendGate.Release(); }
    }

    // [2026-11-20 split cabs] card -> route of the game port it was last put in at
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _routeByCard = new();

    /// <summary>[2026-11-20 split cabs] A saved server by label or id: what its cabs get, and its own saved tag secret.</summary>
    internal (Core.Config.MatchmakingConfig Mm, string? Secret)? RouteTarget(string route, bool matchingTag = false)
    {
        var r = route.Trim();
        var e = _rt.Servers.List().FirstOrDefault(x => string.Equals(x.Label, r, StringComparison.OrdinalIgnoreCase))
                ?? _rt.Servers.List().FirstOrDefault(x => x.Id == r);
        if (e is null || string.IsNullOrWhiteSpace(e.MatchUrl)) return null;
        var main = _rt.Config.Config.Matchmaking;
        // Extra game ports and per-cab servers use that server's URL, label and tag secret for results and
        // presence. Custom rooms stay on the Client's active registry (GameService looks them up on _rooms).
        // matchingTag true (RouteMatchmaking, CabMatchBook): SendMatchingTag follows the Client setting so
        // those cabs still get the matching tag at card-in. matchingTag false is for presence/status helpers.
        var blocked = _rt.TagKeys.AccessBlocked(e.Id);
        var mm = new Core.Config.MatchmakingConfig { Label = e.Label, MatchUrl = blocked ? "" : e.MatchUrl, StunPort = 3478, SendMatchingTag = matchingTag && main.SendMatchingTag, TimeoutMs = main.TimeoutMs };
        return (mm, blocked ? null : _rt.Servers.ReadSecret(e.Id));
    }

    /// <summary>[2026-11-20 split cabs] Which ports route where (for the Status page); no addresses or secrets.</summary>
    public IReadOnlyList<(string Port, string Server, bool Found, bool SecretSet)> CabRoutes()
    {
        var list = new List<(string, string, bool, bool)>();
        foreach (var x in _rt.Config.Config.Listen.ExtraGame ?? new())
        {
            if (string.IsNullOrWhiteSpace(x.Url) || string.IsNullOrWhiteSpace(x.Server)) continue;
            var port = Uri.TryCreate(x.Url, UriKind.Absolute, out var u) ? u.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?";
            var t = RouteTarget(x.Server);
            list.Add((port, x.Server.Trim(), t is not null, !string.IsNullOrWhiteSpace(t?.Secret)));
        }
        return list;
    }

    /// <summary>[2026-11-20 current room] The matchmaker a card reports to (its cab's routed server, else the active one)
    /// and that server's tag secret; null when either is missing. The secret never leaves this process.</summary>
    /// <summary>[2026-11-23 confirmed leaderboard] The /tag secret for a matchmaker URL: the Client's own server, else the
    /// saved server with that URL (null = none). Looked up when sending, so a secret set later is used.</summary>
    internal string? SecretForMatchUrl(string matchUrl)
    {
        static string? Base(string? u) => PlayerListClient.BaseUrl(u)?.TrimEnd('/');
        var want = Base(matchUrl);
        if (want is null) return null;
        if (string.Equals(Base(_rt.Config.Config.Matchmaking.MatchUrl), want, StringComparison.OrdinalIgnoreCase))
            return ConfigLoader.TagSecret(_rt.Config);
        foreach (var e in _rt.Servers.List())
            if (string.Equals(Base(e.MatchUrl), want, StringComparison.OrdinalIgnoreCase) && _rt.Servers.ReadSecret(e.Id) is { Length: > 0 } sec)
                return sec;
        return null;
    }

    /// <summary>[2026-12-04] The saved server label when this card is on a server this Client has no usable key for
    /// (so <see cref="PresenceTarget"/> sends nothing). Null when the card has a target or isn't on a saved server.</summary>
    internal string? PresenceBlockedLabel(long cardId)
    {
        if (PresenceTarget(cardId) is not null) return null;
        var url = _rt.Config.Config.Matchmaking.MatchUrl;
        if (_routeByCard.TryGetValue(cardId, out var route) && RouteTarget(route) is { } t) url = t.Mm.MatchUrl;
        if (string.IsNullOrWhiteSpace(url)) return null;
        var row = _rt.Servers.FindByUrl(url);
        if (row is null) return null;
        return string.IsNullOrWhiteSpace(row.Label) ? "this server" : row.Label;
    }

    /// <summary>[2026-12-06 integrity gate] True when this card is in a cab whose game exe, hook DLL or bngrw.dll fails: nothing about it goes to a matchmaker.</summary>
    internal bool CardInBlockedCab(long cardId)
    {
        try
        {
            foreach (var g in _rt.Games.List())
                if ((Integrity.Check(g).Blocks || NetcodeGate.Check(g).Blocks || _rt.Moderation?.CabsOffline == true || (_rt.Outdated.Holds(g.Path) && CabRunning(g.Path))) && CardsInFolder(g.Path).Contains(cardId)) return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return true; }
        return false;
    }

    /// <summary>[2026-12-08 presence] Cabs that were running when the matchmaking server was switched live keep using the server they
    /// booted with, so their cards keep reporting there until the cab is closed.</summary>
    internal CabMatchPins CabPins { get; } = new();

    internal (string Url, string Secret)? PinnedFor(long cardId)
    {
        if (CabPins.Count == 0) return null;
        try
        {
            var folders = _rt.Games.List().Where(g => CardsInFolder(g.Path).Contains(cardId)).Select(g => g.Path).ToList();
            return folders.Count == 0 ? null : CabPins.For(folders);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Tests: the grade bands to use instead of the loaded tables.</summary>
    internal Func<IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>?>? GradeTableOverride { get; set; }

    /// <summary>Tests: say which cab folders count as running.</summary>
    internal Func<string, bool>? CabRunningOverride { get; set; }

    private bool CabRunning(string folderPath)
    {
        if (CabRunningOverride is { } o) return o(folderPath);
        try
        {
            var g = _rt.Games.List().FirstOrDefault(x => string.Equals(x.Path, folderPath, StringComparison.OrdinalIgnoreCase));
            return g is not null && !string.IsNullOrWhiteSpace(_rt.Games.State(g.Id).Running);
        }
        catch (Local.GameFiles.GameFolderException) { return false; }
    }

    internal (string Url, string Secret)? PresenceTarget(long cardId)
    {
        if (CardInBlockedCab(cardId)) return null;
        var url = _rt.Config.Config.Matchmaking.MatchUrl;
        var secret = ConfigLoader.TagSecret(_rt.Config);
        if (_routeByCard.TryGetValue(cardId, out var route))
        {
            if (RouteTarget(route) is { } t) { url = t.Mm.MatchUrl; secret = t.Secret; }
            else if (!string.IsNullOrWhiteSpace(route))
            {
                // saved server was removed: use the Client default rather than sending nowhere
            }
        }
        else if (PinnedFor(cardId) is { } pin) { url = pin.Url; secret = pin.Secret; }   // [2026-12-08 presence] the server this card's running cab booted with
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(secret)) return null;
        var row = _rt.Servers.FindByUrl(url);
        if (row is not null && _rt.TagKeys.AccessBlocked(row.Id)) return null;
        return (url, secret);
    }

    /// <summary>[2026-12-13] The grade bands this Client sends the cabs (LoadClassMatch), so a card's grade can be worked out from its rate
    /// like on the leaderboards. Null when no tables are loaded.</summary>
    internal IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>? GradeTable()
    {
        if (GradeTableOverride is { } o) return o();
        try { return Exvs2.CardServer.Core.Game.GameTables.GradeThresholds(_rt.Config.Config.GameData.TablesPath); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private async Task SendCoreAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var ctx = _rt.Server?.Context;
        if (ctx is null) return;
        CabPins.Release(CabRunning);
        string? q = null, game = null;
        var connByUrl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hookNet = _rt.HookNet();
        // [netcode settings] each card reports the fingerprint of the cab it is in; a card not seen at a cab uses the Client's one
        // value when all its cabs agree, and nothing when they don't (so one odd cab can't make every card look mismatched)
        var clientProfile = _rt.NetcodeProfile();
        var netcodeByCard = NetcodeKeyByCard();
        string? hookShas = null;
        try { hookShas = Local.GameFiles.HookPolicy.OfficialFingerprints(Cabs.Hooks, _rt.Games.List().Select(g => g.Path)); } catch (Exception) { }
        var hookByCard = HookKeyByCard();
        var dllByCard = DllKeysByCard();
        var netByCard = NetByCard();
        foreach (var id in ids)
        {
            // [2026-11-20 split cabs] a card at a routed cab reports to that cab's server with its own secret
            var target = PresenceTarget(id);
            await LeaveStaleAsync(new[] { id }, ctx, ct, destination: target);
            if (target is not { } destination) continue;
            var (url, secret) = destination;
            var host = Uri.TryCreate(url, UriKind.Absolute, out var mu) ? mu.Host : null;
            var c = ctx.Cards.FindById(id);
            if (c is null || c.PilotId == 0) continue;
            if (!connByUrl.TryGetValue(url, out var conn)) connByUrl[url] = conn = Connection(url);
            q ??= Quality(); game ??= GameVersion();
            // Everyone shows on the player list. hidden stays in the body as false so older matchmakers still list this card.
            const bool hidden = false;
            var (fl, more) = CardFlair.FromWithMore(c, GradeTable());   // [2026-12-13] the grade the leaderboards show, not the 0 the cabs store
            var prefs = Filters.Prefs(id);
            var (ok, reply, tagRefused) = await Remote.SendWithReplyAsync(url, secret, new PresenceReport(c.PilotId, PlayerListClient.CleanName(c.Name) ?? "", hidden, conn, q, fl.ClassId,
                    ClientVersion: Core.BuildInfo.ClientVersion, GameVersion: game, Grade: fl.Grade, FavMsId: fl.FavMsId, BadgeId: fl.BadgeId,
                    ConnFilter: prefs.Filter, ProbeSession: _sessionByCard.TryGetValue(id, out var sess) ? sess : null,
                    MinBars: prefs.MinBars, NoWiden: prefs.NoWiden, Region: Regions.Get(id), SameRegion: prefs.SameRegion,
                    MatchesDone: Here.MatchesDone(id), StrictWired: prefs.StrictWired)
                    {
                        AvoidLagPairs = prefs.AvoidLagPairs,
                        // [2026-12-20 VPN tag / filter]
                        Vpn = Vpn(url), ExcludeVpn = prefs.ExcludeVpn,
                        // [2026-12-08 profiles] every profile is shared: always say so and always send the summary
                        ShareProfile = true, Profile = ProfileSummary(ctx, id),
                        // [2026-12-13] player level (not when the card's own "Show player level" setting hides it) and the other class board
                        Level = c.User.OpenPlayerLevel == false ? 0 : more.Level, AltClassId = more.AltClassId, AltGrade = more.AltGrade,
                        // [2026-12-02 version compatibility] the hook build here, so a matchmaker can keep incompatible builds apart
                        PortMap = _rt.PortMap.Report(),
                        // [2026-12-20 standing player list tags] read from checks already done: the adapter scan cached for a minute, and
                        // the router port mapper's last result (kept after the cab closes). No probe is started here.
                        Ipv6 = Local.Parity.StandingNetTags.Ipv6(ClientRoomIssues.HostHasIpv6()),
                        PortStatus = Local.Parity.StandingNetTags.NotePortMap(_rt.PortMap.Report()),
                        HookVersion = hookNet.Version, NetProto = hookNet.Net.Proto, NetProtoMin = hookNet.Net.Min, NetProtoMax = hookNet.Net.Max, HookSha256 = hookShas,
                        // [2026-12-05 hook lock] the hook at the cab this card is in, so the matchmaker only pairs the same build
                        HookKey = hookByCard.TryGetValue(id, out var hk) ? hk : null,
                        CardDllKey = dllByCard.TryGetValue(id, out var dk) ? dk.CardDll : null,
                        LmDllKey = dllByCard.TryGetValue(id, out dk) ? dk.LmDll : null,
                        NetcodeProfile = netcodeByCard.TryGetValue(id, out var nk) ? nk : clientProfile.Conflict ? null : clientProfile.Wire,
                        // [2026-12-06 netcode active] this card's cab: game exe hash and verdict, and whether its netcode is on
                        ExeKey = netByCard.TryGetValue(id, out var nb) ? nb.ExeKey : null,
                        ExeOk = netByCard.TryGetValue(id, out nb) ? nb.ExeOk : null,
                        NetActive = netByCard.TryGetValue(id, out nb) ? nb.NetActive : null,
                        // [2026-12-10 file checks] the same for the cab's hook DLL and bngrw.dll (a failing cab sends no presence at all; this is the matchmaker's own second check)
                        HookOk = netByCard.TryGetValue(id, out nb) ? nb.HookOk : null,
                        ReaderOk = netByCard.TryGetValue(id, out nb) ? nb.ReaderOk : null,
                        // [2026-12-08 presence] main menu / practice / offline, for the player list status
                        Activity = Activity.Of(id).Word, ActivityAgeSeconds = Activity.Of(id).AgeSeconds,
                    }, ct);
            if (tagRefused) _rt.TagKeys.NoteTagRefused(url);
            if (!ok) continue;
            PresenceSent++;
            _sentTo[id] = (url, secret);
            if (reply is null) { ConnStatus.TryRemove(id, out _); _sessionByCard.TryRemove(id, out _); _p2pCapabilities.TryRemove(id, out _); continue; }
            if (reply.P2PPing is { } p2pCapability) _p2pCapabilities[id] = (url, p2pCapability, DateTimeOffset.UtcNow);
            else _p2pCapabilities.TryRemove(id, out _);
            ConnStatus[id] = reply;
            if (reply.UpdateNeeded == TeamUpWire.ReasonClientOutdated) _rt.Outdated.NoteServerSaid();   // [2026-12-13] below this server's minimum Client version: online play is off until updated
            if (reply.PlayerRegion.Length > 0) AutoRegion[id] = reply.PlayerRegion;
            else if (RegionCodes.IsAuto(Regions.Get(id))) AutoRegion.TryRemove(id, out _);
            // [2026-11-20 quality] bug 5: "server doesn't use filters" is kept as a status (Enabled = false), not dropped
            // [2026-12-10 bars] filter off but the server measures bars: answer its probes anyway
            if (!reply.Enabled) { if (reply.BarsMeasured && host is not null) UseProbe(id, host, reply); else _sessionByCard.TryRemove(id, out _); continue; }
            if (host is not null) UseProbe(id, host, reply);
        }
    }

    /// <summary>[2026-12-10 team-up status] One card that is waiting for its tag-team partner: its name and a <see cref="TeamUpWire"/> state.</summary>
    public sealed record TeamUpLine(string Card, string State);

    /// <summary>[2026-12-10 team-up status] What the matchmaker said last about the cards in a cab here: who waits for a partner
    /// (most useful first) and whether it asked for an update (<see cref="TeamUpWire.ReasonRelayUnsupported"/> or "update").
    /// Cards that are not in a cab any more are skipped. Never throws.</summary>
    public (IReadOnlyList<TeamUpLine> Lines, string? Update) TeamUpView()
    {
        var lines = new List<TeamUpLine>();
        string? update = null;
        try
        {
            var ctx = _rt.Server?.Context;
            HashSet<long>? differs = null;   // [2026-12-14] cards whose own cab runs netcode settings that aren't the defaults (worked out once, only while someone searches)
            foreach (var id in Here.Active())
            {
                if (!ConnStatus.TryGetValue(id, out var r)) continue;
                // [2026-12-14] a card that is searching (or waiting for a partner) in a cab whose netcode settings aren't the defaults
                // would be kept apart from every other player: say so instead of leaving it waiting with no explanation. The Client
                // sees this from its own files, so it works with every matchmaker. A matchmaker may also say it (KeptApart).
                var name = ctx?.Cards.FindById(id)?.Name ?? "";
                if (r.Search is not null || r.TeamUp is not null)
                {
                    differs ??= CardsWithDifferentNetcode();
                    if (differs.Contains(id)) lines.Add(new TeamUpLine(name, _rt.Hooks.LockNetcode ? TeamUpWire.OwnNetcodeDiffers : TeamUpWire.OwnNetcodeUnlocked));
                    else if (r.KeptApart is { } ka) lines.Add(new TeamUpLine(name, ka));
                }
                // client_outdated has its own banner at the top of the page (online play is off); this one is for the relay word
                if (r.UpdateNeeded is { } u && u != TeamUpWire.ReasonClientOutdated && (update is null || u == TeamUpWire.ReasonRelayUnsupported)) update = u;
                if (r.TeamUp is { } st) lines.Add(new TeamUpLine(name, st));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
        return (lines.OrderBy(l => TeamUpWire.Rank(l.State)).ToList(), update);
    }

    /// <summary>[2026-12-14] Cards last seen at a cab whose hook ini has netcode settings that aren't the shipped defaults (ExactMath left out, like a
    /// matchmaker does), for folders whose hook counts for matchmaking. Never throws.</summary>
    internal HashSet<long> CardsWithDifferentNetcode()
    {
        var set = new HashSet<long>();
        try
        {
            foreach (var g in _rt.Games.List())
            {
                if (Local.GameFiles.HookPolicy.NetcodeOfFolder(Cabs.Hooks, g.Path) is null) continue;
                try { if (_rt.Hooks.NetcodeDifferences(g.Path, ignoreExactMath: true, includeUnlocked: true).Count == 0) continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var id in CardsInFolder(g.Path)) set.Add(id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return set;
    }

    /// <summary>Card id → netcode settings fingerprint of the game folder that card was last seen at (folders with an official or
    /// test-override hook only). Never throws.</summary>
    internal Dictionary<long, string> NetcodeKeyByCard()
    {
        var map = new Dictionary<long, string>();
        try
        {
            foreach (var g in _rt.Games.List())
                if (Local.GameFiles.HookPolicy.NetcodeOfFolder(Cabs.Hooks, g.Path) is { } fp)
                    foreach (var id in CardsInFolder(g.Path)) map[id] = fp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return map;
    }

    /// <summary>[2026-12-06 netcode active] Per cab: the game exe hash and verdict, and whether its netcode is on (null = not known).
    /// [2026-12-10] Also whether its hook DLL and bngrw.dll pass (<see cref="CabIntegrityGate.FileFlags"/>).</summary>
    internal readonly record struct CabNetKeys(string? ExeKey, bool? ExeOk, bool? NetActive, bool? HookOk = null, bool? ReaderOk = null);

    /// <summary>[2026-12-06 netcode active] Card id → its cab's <see cref="CabNetKeys"/>. Never throws; hashes and flags only.</summary>
    internal Dictionary<long, CabNetKeys> NetByCard()
    {
        var map = new Dictionary<long, CabNetKeys>();
        try
        {
            foreach (var g in _rt.Games.List())
            {
                string? exe = null;
                try { exe = GameExeTrust.HashOf(GameExeTrust.CabPath(g.Path))?.ToLowerInvariant(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                var c = NetGate.Check(g);
                var (hookOk, readerOk) = Integrity.FileFlags(g);
                if (exe is null && c.ExeOk is null && c.NetActive is null && hookOk is null && readerOk is null) continue;
                foreach (var id in CardsInFolder(g.Path)) map[id] = new(exe, c.ExeOk, c.NetActive, hookOk, readerOk);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return map;
    }

    /// <summary>[2026-12-05 hook lock] Hashes of the hook, bngrw.dll and lmgrw.dll in a game folder (hash only, never a path).</summary>
    internal readonly record struct CabDllKeys(string? Hook, string? CardDll, string? LmDll);

    /// <summary>Card id → SHA-256 of the hook DLL in the game folder that card was last seen at (official or
    /// test-hook override builds only, like <see cref="Local.GameFiles.HookPolicy.OfficialFingerprints"/>). A card not seen at any
    /// folder is left out, so the matchmaker falls back to this Client's list of hooks. Never throws.</summary>
    internal Dictionary<long, string> HookKeyByCard()
    {
        var map = new Dictionary<long, string>();
        foreach (var (id, k) in DllKeysByCard())
            if (k.Hook is { Length: > 0 } h) map[id] = h;
        return map;
    }

    /// <summary>[2026-12-05 hook lock] Card id → hook (official or test-hook override only), plus bngrw.dll and lmgrw.dll
    /// hashes for every readable file (custom card-reader builds included). Never throws; hashes only.</summary>
    internal Dictionary<long, CabDllKeys> DllKeysByCard()
    {
        var map = new Dictionary<long, CabDllKeys>();
        try
        {
            foreach (var g in _rt.Games.List())
            {
                string? hook = null, card = null, lm = null;
                try
                {
                    hook = Local.GameFiles.HookTrust.CachedHashOf(Path.Combine(g.Path, Local.GameFiles.ExeFingerprints.HookDllName));
                    if (hook is not null && !(Cabs.Hooks.Official(hook) || Cabs.Hooks.DevOverride(hook))) hook = null;
                    else if (hook is not null) hook = hook.ToLowerInvariant();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                try { card = Local.GameFiles.GameDlls.CardSha256(g.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                try { lm = Local.GameFiles.GameDlls.LmSha256(g.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (hook is null && card is null && lm is null) continue;
                foreach (var id in CardsInFolder(g.Path)) map[id] = new(hook, card, lm);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return map;
    }

    /// <summary>[2026-11-22 profiles] Report this card again now (after its owner changed the share switch).</summary>
    internal void ResendSoon(long cardId)
    {
        _profileCache.TryRemove(cardId, out _);
        if (_cts.IsCancellationRequested || !Here.Active().Contains(cardId)) return;
        var ids = new List<long> { cardId };
        if (Sending(ids)) _ = Task.Run(() => SendAsync(ids, _cts.Token));
    }

    // [2026-11-22 profiles] the summary is rebuilt when a match ended or after 5 minutes, not on every heartbeat
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (DateTimeOffset At, int Done, long Revision, object Summary)> _profileCache = new();

    private object? ProfileSummary(ServerContext ctx, long cardId)
    {
        var c = ctx.Cards.FindById(cardId);
        if (c is null) return null;
        var done = Here.MatchesDone(cardId);
        if (_profileCache.TryGetValue(cardId, out var hit) && hit.Done == done && hit.Revision == c.Revision && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromMinutes(5))
            return hit.Summary;
        try
        {
            var labels = FlairLabels.Load(_rt.Config.DataDir);
            var profiles = Core.Stats.PlayerProfiles.For(ctx.Db);
            profiles.Grades ??= GradeTable;   // [2026-12-13] profile grades come from the rate, like the leaderboards
            var p = profiles.Build(cardId, id => labels.Titles.GetValueOrDefault(id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (p is null) return null;
            var s = ProfileWire.Summary(p);
            _profileCache[cardId] = (DateTimeOffset.UtcNow, done, c.Revision, s);
            return s;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    /// <summary>The public rows for cards in at this Client's cabs.
    /// [2026-11-21 player region] Each row carries the player's own or Auto-detected region, never the server's;
    /// Via is the server's region when it differs (e.g. "via TWN"). "" for None or when Auto has no detection yet.</summary>
    public IReadOnlyList<PlayerRow> HereRows(string? serverRegion = null)
    {
        var ctx = _rt.Server?.Context;
        if (ctx is null) return Array.Empty<PlayerRow>();
        var rows = new List<PlayerRow>();
        var rtts = new List<int?>();   // [2026-11-22 ping] the matchmaker's last probe round trip, next to measured bars
        string? conn = null, q = null, game = null;
        IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>? grades = null;
        foreach (var id in Here.Active())
        {
            var c = ctx.Cards.FindById(id);
            if (c is null) continue;
            conn ??= Connection(); q ??= Quality(); game ??= GameVersion();
            var (fl, more) = CardFlair.FromWithMore(c, grades ??= GradeTable());
            // [2026-11-20 quality] with the matchmaker's probes: its word and bars, not this PC's own guess
            var srv = ConnStatus.TryGetValue(id, out var cs) && (cs.Enabled || cs.BarsMeasured) ? cs : null;
            rtts.Add(RttOf(srv));
            var region = ShownRegion(id);
            rows.Add(new PlayerRow(PlayerListClient.CleanName(c.Name), "card_in", null, Shown(srv, conn), q, fl.ClassId, Core.BuildInfo.ClientVersion, game,
                fl.Grade, fl.FavMsId, fl.BadgeId, srv?.Bars ?? 0, region, PlayerListClient.ViaOf(region, serverRegion))
                { ProfileKey = c.Key.Length == 32 ? Core.Security.CardKeys.FromKey(c.Key).ProfileKey : null, Activity = Activity.Of(id).Word, Level = more.Level, HookNote = HookWord(id),
                  // [2026-12-20 standing player list tags] this PC's own cards show the same standing tags as the server list would
                  Ipv6 = Local.Parity.StandingNetTags.Ipv6(ClientRoomIssues.HostHasIpv6()) == false ? false : null,
                  PortStatus = Local.Parity.StandingNetTags.NotePortMap(_rt.PortMap.Report()) is var ownPort && ownPort is Local.Parity.StandingNetTags.Closed or Local.Parity.StandingNetTags.Changed ? ownPort : null });
        }
        return rows.Select((r, i) => rtts[i] is int ms ? r with { RttMs = ms } : r).ToList();
    }

    /// <summary>
    /// [2026-12-16] Training for this Client's own cards, including when the matchmaker dropped the activity word.
    /// Other players are unchanged. A card that is actually searching, or a row in a match, stays as the server sent it.
    /// </summary>
    public IReadOnlyList<PlayerRow> ApplyOwnTraining(IReadOnlyList<PlayerRow> remote)
    {
        try
        {
            var searching = new HashSet<string>(StringComparer.Ordinal);
            var ctx = _rt.Server?.Context;
            if (ctx is not null)
            {
                foreach (var id in Here.Active())
                {
                    if (!ConnStatus.TryGetValue(id, out var cs) || cs.Search is null) continue;
                    var c = ctx.Cards.FindById(id);
                    if (c is null) continue;
                    var key = c.Key.Length == 32 ? Core.Security.CardKeys.FromKey(c.Key).ProfileKey : null;
                    var name = PlayerListClient.CleanName(c.Name);
                    if (!string.IsNullOrEmpty(key)) searching.Add("k:" + key);
                    else if (!string.IsNullOrEmpty(name)) searching.Add("n:" + name);
                }
            }
            return TrainingList.Apply(remote, HereRows(), searching);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return remote; }
    }

    /// <summary>
    /// [2026-12-16] "older", "different", "both", or null for a card in at this Client.
    /// Older: <see cref="SetupHookStep"/> state "old", or the matchmaker's <c>updateNeeded: relay_unsupported</c> on this card.
    /// Different: state "other" (the DLL is not an EXVS2 hook). No other check.
    /// </summary>
    internal string? HookWord(long cardId)
    {
        var relay = false;
        try { relay = ConnStatus.TryGetValue(cardId, out var cs) && cs.UpdateNeeded == Local.Parity.TeamUpWire.ReasonRelayUnsupported; }
        catch (Exception) { }
        string? state = null;
        try
        {
            foreach (var g in _rt.Games.List())
            {
                if (!CardsInFolder(g.Path).Contains(cardId)) continue;
                state = SetupHookStep.StateOf(_rt, g.Path);
                break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return PlayerHookNote.Word(state, relay);
    }

    /// <summary>[2026-12-16] Copies <see cref="HookWord"/> onto rows that are this Client's own cards (profile key, else a name that belongs to one card here). Other players are left alone.</summary>
    internal IReadOnlyList<PlayerRow> WithHookNotes(IReadOnlyList<PlayerRow> rows)
    {
        if (rows.Count == 0) return rows;
        var ctx = _rt.Server?.Context;
        if (ctx is null) return rows;
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var id in Here.Active())
        {
            var word = HookWord(id);
            if (word is null) continue;
            var card = ctx.Cards.FindById(id);
            if (card is null) continue;
            if (card.Key.Length == 32)
            {
                var key = Core.Security.CardKeys.FromKey(card.Key).ProfileKey;
                if (!string.IsNullOrEmpty(key)) byKey[key] = word;
            }
            if (PlayerListClient.CleanName(card.Name) is { } name)
            {
                if (!byName.TryGetValue(name, out var list)) byName[name] = list = new();
                list.Add(word);
            }
        }
        if (byKey.Count == 0 && byName.Count == 0) return rows;
        var changed = false;
        var next = new List<PlayerRow>(rows.Count);
        foreach (var r in rows)
        {
            string? word = null;
            if (!string.IsNullOrEmpty(r.ProfileKey) && byKey.TryGetValue(r.ProfileKey, out var byK)) word = byK;
            else if (string.IsNullOrEmpty(r.ProfileKey) && r.Name is { } nm && byName.TryGetValue(nm, out var names) && names.Count == 1) word = names[0];
            if (word is null || word == r.HookNote) { next.Add(r); continue; }
            changed = true;
            next.Add(r with { HookNote = word });
        }
        return changed ? next : rows;
    }

    /// <summary>[2026-12-15 player list filter note] The matchmaker's last per-viewer answer for a card, and when it was asked (null answer = none available).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (DateTimeOffset At, string Url, FilterAnswer? Answer)> _filterAnswers = new();
    /// <summary>[2026-12-20 players list P2P ping] The same answer's P2P pings, per card.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, P2pListAnswer> _p2pAnswers = new();
    /// <summary>[2026-12-20 players list P2P ping] Servers whose last answer had no p2p list although the filter note worked (older
    /// matchmaker): asked again only once a minute, like a server with no answer.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _p2pUnsupported = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan FilterAnswerFresh = TimeSpan.FromSeconds(5), FilterNoAnswerFresh = TimeSpan.FromSeconds(60);

    /// <summary>
    /// [2026-12-15 player list filter note] Marks the rows of <paramref name="remote"/> (the player list of <paramref name="matchUrl"/>) that this
    /// Client's players can't connect to because of the other player's filter. Asks the matchmaker, per active card on that server, with that
    /// card's tag secret (POST /tag/players/filtered): the public list never says who has a filter on. An older matchmaker, a server without the
    /// connection filter or any error means no answer and no note; "no answer" is remembered for a minute so an older matchmaker isn't asked on every refresh.
    /// </summary>
    internal async Task<RemotePlayers> MarkFilterBlocks(RemotePlayers remote, string? matchUrl, CancellationToken ct)
    {
        if (remote.State != "online" || remote.Players.Count == 0 || string.IsNullOrWhiteSpace(matchUrl)) return remote;
        var ctx = _rt.Server?.Context;
        if (ctx is null) return remote;
        var answers = new List<FilterAnswer?>();
        var p2ps = new List<P2pListAnswer?>();
        var own = new List<Exvs2.CardServer.Core.Cards.CardRecord>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in Here.Active())
        {
            if (!_sentTo.TryGetValue(id, out var sent) || !SamePresenceBase(sent.Url, matchUrl)) continue;
            var card = ctx.Cards.FindById(id);
            if (card is null || card.PilotId == 0) continue;
            if (PlayerListClient.CleanName(card.Name) is { } nm) names.Add(nm);
            var now = DateTimeOffset.UtcNow;
            var baseKey = PlayerListClient.BaseUrl(sent.Url) ?? sent.Url;
            var unsupported = _p2pUnsupported.TryGetValue(baseKey, out var noP2pAt) && now - noP2pAt < FilterNoAnswerFresh;
            if (_filterAnswers.TryGetValue(id, out var last) && SamePresenceBase(last.Url, sent.Url)
                && now - last.At < (unsupported || last.Answer is null && !(_p2pAnswers.TryGetValue(id, out var cp) && cp.Supported) ? FilterNoAnswerFresh : FilterAnswerFresh))
            { answers.Add(last.Answer); p2ps.Add(_p2pAnswers.TryGetValue(id, out var lp) ? lp : null); own.Add(card); continue; }
            var (fresh, p2p) = await Remote.FetchFilteredAndP2pAsync(sent.Url, sent.Secret, card.PilotId, ct);
            _filterAnswers[id] = (now, sent.Url, fresh);
            _p2pAnswers[id] = p2p;
            if (fresh is not null && !p2p.Supported) _p2pUnsupported[baseKey] = now; else if (p2p.Supported) _p2pUnsupported.TryRemove(baseKey, out _);
            answers.Add(fresh);
            p2ps.Add(p2p);
            own.Add(card);
        }
        var marked = FilterAnswer.Mark(remote.Players, answers, names);
        // [2026-12-20 players list P2P ping] the viewer's cab-to-cab ping to each listed player
        var ownKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in own) if (c.Key.Length == 32) ownKeys.Add(Core.Security.CardKeys.FromKey(c.Key).ProfileKey);
        int? ownRtt = null;
        foreach (var id in Here.Active())
            if (ConnStatus.TryGetValue(id, out var cs) && RttOf(cs) is int ms && (ownRtt is null || ms < ownRtt)) ownRtt = ms;
        return remote with { Players = PlayerListP2p.Apply(marked, p2ps, ownKeys, names, ownRtt) };
    }

    /// <summary>[2026-11-22 ping] Whole ms to the matchmaker from its last probe round, or null when not measured.</summary>
    internal static int? RttOf(ConnReply? s) => s is { Bars: > 0 } && (s.Enabled || s.BarsMeasured) && double.IsFinite(s.RttMs) && s.RttMs > 0 ? (int)Math.Clamp(Math.Round(s.RttMs), 1, 5000) : null;

    internal string ShownRegion(long cardId)
    {
        var detected = AutoRegion.TryGetValue(cardId, out var a) ? a
            : ConnStatus.TryGetValue(cardId, out var cs) && cs.PlayerRegion.Length > 0 ? cs.PlayerRegion : "";
        return RegionCodes.Shown(Regions.Get(cardId), detected);
    }

    internal static string ApiChoice(string stored) =>
        stored == RegionCodes.None ? "none" : RegionCodes.IsAuto(stored) ? "auto" : stored;

    /// <summary>[2026-12-08 presence] Call just before a live server switch takes effect. A cab that is running now keeps searching on the
    /// old server (the game reads it at boot), so its card is pinned there: its player-list status isn't moved to a server it isn't
    /// on. Closing the cab lets it go.</summary>
    public void PinRunningCabs(string? oldUrl, string? oldSecret)
    {
        // The secret to use is the one the card's last report to that server used: by now the Client's own tag.secret file already
        // holds the NEW server's secret, so reading it here would pin the old server with the wrong key.
        if (!string.IsNullOrWhiteSpace(oldUrl))
            try
            {
                var fallback = (_rt.Servers.FindByUrl(oldUrl) is { } row ? _rt.Servers.ReadSecret(row.Id) : null) ?? oldSecret;
                foreach (var g in _rt.Games.List())
                {
                    if (!CabRunning(g.Path)) continue;
                    var sent = CardsInFolder(g.Path).Where(_sentTo.ContainsKey).Select(i => _sentTo[i]).FirstOrDefault(t => SamePresenceBase(t.Url, oldUrl));
                    var secret = !string.IsNullOrWhiteSpace(sent.Secret) ? sent.Secret : fallback;
                    CabPins.Pin(g.Path, oldUrl, secret);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    /// <summary>[2026-11-21] After a live server switch: leave the previous matchmaker immediately, then report to the new one.</summary>
    public async Task AfterLiveSwitchAsync(string? oldUrl, string? oldSecret, CancellationToken ct = default)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            var ids = Here.Active();
            var ctx = _rt.Server?.Context;
            if (ctx is not null) await LeaveStaleAsync(ids, ctx, ct, oldUrl, oldSecret);
            if (Sending(ids)) await SendCoreAsync(ids, ct);
        }
        finally { _sendGate.Release(); }
    }

    private async Task LeaveStaleAsync(IEnumerable<long> ids, ServerContext ctx, CancellationToken ct,
        string? extraUrl = null, string? extraSecret = null, (string Url, string Secret)? destination = null)
    {
        foreach (var id in ids.Distinct())
        {
            var now = destination ?? PresenceTarget(id);
            var prevs = new List<(string Url, string Secret)>();
            if (_sentTo.TryGetValue(id, out var s)) prevs.Add(s);
            if (!string.IsNullOrWhiteSpace(extraUrl) && !string.IsNullOrWhiteSpace(extraSecret))
                prevs.Add((extraUrl, extraSecret));
            var left = false;
            foreach (var prev in prevs.GroupBy(x => PlayerListClient.BaseUrl(x.Url) ?? x.Url, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                if (now is { } t && SamePresenceBase(t.Url, prev.Url)) continue;
                var c = ctx.Cards.FindById(id);
                if (c is not null && c.PilotId != 0)
                {
                    try { await Remote.LeaveAsync(prev.Url, prev.Secret, c.PilotId, ct); PresenceLeft++; left = true; }
                    catch (Exception) { }
                }
            }
            if (left || (now is { } n && _sentTo.TryGetValue(id, out var cur) && !SamePresenceBase(n.Url, cur.Url)))
                _sentTo.TryRemove(id, out _);
        }
    }

    internal static bool SamePresenceBase(string? a, string? b)
    {
        var left = PlayerListClient.BaseUrl(a);
        var right = PlayerListClient.BaseUrl(b);
        return left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Logged once per cab launch when the built-in LM is Off and "Another LM or relay is already running" is not ticked.</summary>
    public const string LmOffLaunchWarning = "The built-in LM is Off. Cabs will have no LM unless one is running elsewhere.";
    private int _lmOffWarned;

    /// <summary>Call at the start of a cab launch so <see cref="LmOffLaunchWarning"/> can be logged once for that launch.</summary>
    public void ResetLmOffLaunchWarning() => Interlocked.Exchange(ref _lmOffWarned, 0);

    /// <summary>Card server → LM/relay → cabs. Throws with a message for the page when the LM isn't ready.
    /// When the built-in LM is Off, the launch goes ahead: a warning is logged unless <paramref name="externalLm"/>
    /// is set or <paramref name="warnLmOff"/> is false. <paramref name="delayForCabs"/> waits the configured
    /// LM-to-cab delay only on Official/Lite cab-start paths (remaining time since the exe came up, so repeated
    /// ready checks do not stack).</summary>
    public async Task ReadyAsync(bool externalLm, CancellationToken ct, bool delayForCabs = false, bool withoutLm = false, bool warnLmOff = true)
    {
        if (!_rt.Started || _rt.Server is null) throw new GameFolderException("The card server isn't running yet, so cabs can't start.");
        if (withoutLm) return;
        var st = _rt.Lm.Status();
        if (WatchingOfficialReplay)
        {
            if (st.State == LmState.Running && st.Mode == LmMode.Official) { await AfterLmReadyAsync(st, ct, delayForCabs); return; }
            await StartOfficialLmForWatchAsync(ct);
            st = _rt.Lm.Status();
            if (st.State == LmState.Running && st.Mode == LmMode.Official) { await AfterLmReadyAsync(st, ct, delayForCabs); return; }
            throw new GameFolderException(st.Message.Length > 0 ? st.Message : "The official LM isn't running. Press Watch again.");
        }
        if (st.Mode == LmMode.Off)
        {
            if (!externalLm && warnLmOff && Interlocked.Exchange(ref _lmOffWarned, 1) == 0)
                _rt.Log.Warn("cabs", LmOffLaunchWarning);
            return;
        }
        if (st.State == LmState.Running) { await AfterLmReadyAsync(st, ct, delayForCabs); return; }
        if (st.State == LmState.Blocked && externalLm) return;
        if (st.State is LmState.Off or LmState.Error) await _rt.Lm.ApplyAsync(_rt.Settings.Lm, ct);
        for (var i = 0; i < 40; i++)
        {
            st = _rt.Lm.Status();
            if (st.State != LmState.Checking) break;
            await Task.Delay(250, ct);
        }
        if (st.State == LmState.Running) { await AfterLmReadyAsync(st, ct, delayForCabs); return; }
        if (st.State == LmState.Blocked)
        {
            if (externalLm) return;
            throw new GameFolderException("Another LM or relay is already on this network, so the built-in LM stays off. Tick \"Another LM or relay is already running\" to start cabs with it.");
        }
        var where = st.Mode is LmMode.Official or LmMode.Lite or LmMode.Custom ? "Settings → LM" : "Settings → Stand-in LM";
        throw new GameFolderException("The LM isn't ready yet (" + st.State.ToString().ToLowerInvariant() + $"). Check {where}, then try again.");
    }

    private async Task AfterLmReadyAsync(LmStatus st, CancellationToken ct, bool delayForCabs)
    {
        if (st.Mode is LmMode.Official or LmMode.Lite or LmMode.Custom)
        {
            if (!delayForCabs) return;
            var wait = TimeSpan.FromSeconds(Math.Clamp(_rt.Settings.Lm.LmToCabDelaySeconds, 0, 60));
            if (wait <= TimeSpan.Zero) return;
            var readyAt = _rt.Lm.ExeReadyAt ?? DateTimeOffset.UtcNow;
            var left = readyAt + wait - DateTimeOffset.UtcNow;
            if (left > TimeSpan.Zero) await Task.Delay(left, ct);
            return;
        }
        await WaitForHubAsync(ct);
    }

    /// <summary>True when this launch should skip starting or waiting for any LM (per-launch flag, or every named cab is set to start without an LM).</summary>
    public bool SkipLm(IEnumerable<string> ids, bool withoutLmLaunch = false)
    {
        if (withoutLmLaunch) return true;
        var list = ids.ToList();
        if (list.Count == 0) return false;
        foreach (var id in list)
        {
            try { if (!_rt.Games.Find(id).StartWithoutLm) return false; }
            catch (GameFolderException) { return false; }
        }
        return true;
    }

    /// <summary>
    /// Play: the same start sequence as the Cabs page, for every configured cab. Already-running cabs are skipped;
    /// none are closed or restarted.
    /// </summary>
    /// <remarks>[2026-11-19] Item 28: only the cabs ticked "Start with Play". None ticked: the card server and LM are made
    /// ready and no cab starts (see <see cref="NoneTickedHint"/>).</remarks>
    public async Task<IReadOnlyList<CabLaunchReceipt>> PlayAsync(CancellationToken ct = default)
    {
        _rt.EnsureCabCards();
        var all = _rt.Games.List();
        if (all.Count == 0) throw new GameFolderException("No game folders yet. Add them under Game folders first.");
        var names = all.Where(g => g.LaunchWithPlay).Select(g => g.Id).ToList();
        if (names.Count == 0) { await ReadyAsync(Settings.ExternalLm, ct, warnLmOff: false); return Array.Empty<CabLaunchReceipt>(); }
        ResetLmOffLaunchWarning();
        WarnCardReader(names);
        await ReadyCabRoutesAsync(names, ct);
        var skipLm = SkipLm(names);
        if (!skipLm) await HealNetworkAsync(ct);
        if (!skipLm) { try { await _rt.Lm.FollowLmIniAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { } }
        if (!skipLm) GateAddresses(names);
        return WarnPadOff(await Cabs.StartAsync(names, token => ReadyAsync(Settings.ExternalLm, token, delayForCabs: true, withoutLm: skipLm), TimeSpan.FromSeconds(Settings.CabDelaySeconds), ct));
    }

    /// <summary>Writes each closed cab's pending Server= (healing a stale this-PC port) and returns the cabs whose
    /// matchmaking port isn't open yet.</summary>
    List<GameFolderEntry> HealCabRoutes(IEnumerable<string> ids)
    {
        var missing = new List<GameFolderEntry>();
        foreach (var id in ids)
        {
            var g = _rt.Games.Find(id);
            Match.ApplyPending(g);
            if (Match.PortNotBound(g)) missing.Add(g);
        }
        return missing;
    }

    /// <summary>[2026-11-22] A card server restart can open new matchmaking ports only while no cab is running.</summary>
    bool CanRestartForPorts()
    {
        try
        {
            if (Cabs.RunningCab() is not null) return false;
            if (CabRunningCheck.GameProcessFolders().Any()) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    static string NotBoundMessage(GameFolderEntry g) => "Restart the card server first so " + g.Name + "'s matchmaking port can open.";

    /// <summary>
    /// [2026-11-22] Before Play: write pending Server= lines, and when a cab's matchmaking port isn't open yet, restart
    /// only the card server (the LM and cabs are left alone) so it opens, but only when no cab is running. Not for a
    /// web request: the web UI is served by the card server (see <see cref="PlayNeedsPortRestart"/>).
    /// </summary>
    internal async Task ReadyCabRoutesAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var missing = HealCabRoutes(ids);
        if (missing.Count == 0) return;
        if (!CanRestartForPorts()) throw new GameFolderException(NotBoundMessage(missing[0]));
        ct.ThrowIfCancellationRequested();
        await _rt.RestartCardServerAsync("so " + string.Join(", ", missing.Select(g => g.Name)) + "'s matchmaking port can open (no cab is running)");
        missing = HealCabRoutes(ids);
        if (missing.Count > 0) throw new GameFolderException(NotBoundMessage(missing[0]));
    }

    /// <summary>[2026-11-22] Web Play: true when these cabs need a card server restart for their port first and it can
    /// happen now. The web route then answers, and runs that restart and Play shortly after (outside the request).</summary>
    public bool PlayNeedsPortRestart(IEnumerable<string> ids)
    {
        try { return HealCabRoutes(ids).Count > 0 && CanRestartForPorts(); }
        catch (GameFolderException) { return false; }
    }

    public IReadOnlyList<string> PlayIds() => _rt.Games.List().Where(g => g.LaunchWithPlay).Select(g => g.Id).ToList();

    public const string PortRestartNotice = "Opening the matchmaking port first (a quick card server restart; the LM is left alone). The cabs start by themselves in a moment.";

    /// <summary>[2026-11-20 item 10] Log each started cab whose test menu has Gamepad off, so it shows under Warnings.</summary>
    private IReadOnlyList<CabLaunchReceipt> WarnPadOff(IReadOnlyList<CabLaunchReceipt> r)
    {
        foreach (var x in r) if (x.Message == CabLauncher.GamePadOffWarning) _rt.Log.Warn("cabs", $"{_rt.CabName(x.Name)}: {x.Message}");
        return r;
    }

    /// <summary>
    /// [2026-11-19] Item 29: the main Play button's Stop. Closes every configured cab that is running, each by its own
    /// exact pid (never by name); the card server and LM keep running.
    /// </summary>
    public async Task<IReadOnlyList<(string Name, SeatRestartResult Result)>> StopAllAsync(string from, CancellationToken ct = default)
    {
        // [2026-11-20] All running cabs at once (each: ask to close, then end that one pid after a short wait), not one by one.
        var running = new List<GameFolderEntry>();
        foreach (var g in _rt.Games.List())
        {
            try { if (_rt.SeatChange.IsRunning(g.Id)) running.Add(g); } catch (GameFolderException) { }
        }
        var results = await Task.WhenAll(running.Select(async g => (g.Name, await _rt.SeatChange.StopAsync(g.Id, from, ct))));
        return results;
    }

    public const string NoneTickedHint = "No cab is ticked for Play, so only the card server and LM were started. Tick \"Start with Play\" on a cab, or use that cab's own Play button.";

    /// <summary>[2026-11-19] Item 27: one cab's own Play (same start order: card server → LM → this cab only).</summary>
    public async Task<CabLaunchReceipt> PlayOneAsync(string idOrName, CancellationToken ct = default)
    {
        var g = _rt.Games.Find(idOrName);
        ResetLmOffLaunchWarning();
        WarnCardReader(new[] { g.Id });
        await ReadyCabRoutesAsync(new[] { g.Id }, ct);
        var skipLm = SkipLm(new[] { g.Id });
        if (!skipLm) await HealNetworkAsync(ct);
        if (!skipLm) { try { await _rt.Lm.FollowLmIniAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { } }
        if (!skipLm) GateAddresses(new[] { g.Id });
        var r = WarnPadOff(await Cabs.StartAsync(new[] { g.Id }, token => ReadyAsync(Settings.ExternalLm, token, delayForCabs: true, withoutLm: skipLm), TimeSpan.Zero, ct));
        return r.Single();
    }

    /// <summary>
    /// [2026-12-02 auto network] Before a cab starts on the built-in stand-in LM: match the cab, LM and files to the network this
    /// PC is on now (a new Wi-Fi or hotspot), without any prompt. Play stops with one plain line only when the network can't be
    /// used without the player's OK: this PC's firewall blocks the LM (the line mentions 21-01), no network, or an address
    /// change that needs Fix.
    /// </summary>
    /// <summary>How long Play stands behind a network check that is already running before it goes on (tests shorten it).</summary>
    internal TimeSpan NetworkCheckWait { get; set; } = TimeSpan.FromSeconds(5);

    internal async Task HealNetworkAsync(CancellationToken ct)
    {
        if (Settings.ExternalLm) return;
        AutoNetworkResult r;
        try { r = await _rt.AutoNetwork.RunAsync(user: false, ct, maxWait: NetworkCheckWait); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _rt.Log.Warn("network", "Network check failed: " + ex.Message); return; }
        if (r.State == AutoNetworkResult.NeedsFix && !string.IsNullOrWhiteSpace(r.Message))
        {
            _rt.Log.Warn("cabs", r.Message);
            throw new PlayGateException(r.Message);
        }
    }

    /// <summary>The cabs the last Play gate refused (folder ids), so Fix repairs those too, even when they aren't ticked for Play
    /// (a cab's own Play button gates that cab whether or not it is ticked). Cleared when a gate passes.</summary>
    internal IReadOnlyList<string> GateRefusedIds { get; private set; } = Array.Empty<string>();

    /// <summary>Tests only: this PC's addresses and the stand-in LM's address, in place of asking a running LM.</summary>
    internal Func<(IReadOnlySet<string> Local, string? LanIp)>? GateEnv { get; set; }

    /// <summary>[2026-12-02 item 2] Before any cab starts on the built-in stand-in LM (one LM for this PC): stop with one
    /// plain line when a cab's LM or own address isn't on this PC, or its LM address isn't the one the stand-in uses.
    /// Official / Lite / Custom / Relay, one-LM-per-cab, "Another LM is already running" and start-without-LM are not gated.</summary>
    internal void GateAddresses(IEnumerable<string> ids)
    {
        if (GateProblem(ids, repair: true) is { } why)
        {
            _rt.Log.Warn("cabs", why);
            throw new PlayGateException(why);
        }
    }

    /// <summary>
    /// The gate's one-line problem, or null when every cab can reach the LM. With <paramref name="repair"/> (Play and Fix) a cab whose
    /// LM address is missing, not on this PC, or not the stand-in LM's is repaired first: the stand-in LM's own address (the one
    /// Settings shows, or the automatic pick) is written into that cab's lmnfig.ini (backed up first), so nothing is typed and a
    /// cab that isn't ticked for Play is repaired too. A folder with no lmnfig.ini has no LM address to hold back.
    /// <paramref name="cabAddresses"/> false (Fix) leaves every cab's own address alone and only repairs LM addresses.
    /// </summary>
    internal string? GateProblem(IEnumerable<string> ids, bool repair, bool cabAddresses = true)
    {
        if (Settings.ExternalLm) return null;
        var lm = _rt.Settings.Lm;
        if (lm.Mode != LmMode.Local || lm.OneLmPerCab) return null;
        if (GateEnv is { } probe) { var env = probe(); return GateCore(ids, env.Local, env.LanIp, repair); }
        var st = _rt.Lm.Status();
        if (st.State != LmState.Running) return null;   // ReadyAsync explains an LM that isn't up
        IReadOnlyList<LmLanCandidate> adapters;
        try { adapters = _rt.Lm.Adapters() ?? Array.Empty<LmLanCandidate>(); } catch { return null; }
        var local = adapters.Where(LmLanPick.Usable).Select(a => a.Address.ToString()).ToHashSet(StringComparer.Ordinal);
        if (repair && cabAddresses)
        {
            try
            {
                var present = CabIpRepair.PresentFrom(adapters);
                var fix = CabIpAutoFix.Run(_rt.Games, new[] { st.LanIp }, present, m => _rt.Log.Info("netip", m), m => _rt.Log.Warn("netip", m));
                if (!string.IsNullOrWhiteSpace(fix.Line)) _rt.Log.Info("cabs", fix.Line);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _rt.Log.Warn("netip", "Could not repair cab addresses: " + ex.Message); }
        }
        return GateCore(ids, local, st.LanIp, repair);
    }

    /// <summary>The check and the LM-address repair, given this PC's addresses and the address the stand-in LM is on (tested without an LM).</summary>
    internal string? GateCore(IEnumerable<string> ids, IReadOnlySet<string> local, string? lanIp, bool repair)
    {
        var idList = ids.ToList();
        var problems = ReadGate(idList, local, lanIp);
        if (repair && problems.Any(p => p.LmRepairable))
        {
            RepairLmAddresses(problems.Where(p => p.LmRepairable), local, lanIp);
            problems = ReadGate(idList, local, lanIp);
        }
        GateRefusedIds = problems.Select(p => p.Cab.Id).OfType<string>().Distinct().ToList();
        return problems.FirstOrDefault()?.Message;
    }

    IReadOnlyList<PlayGateProblem> ReadGate(IEnumerable<string> ids, IReadOnlySet<string> local, string? lanIp)
    {
        var cabs = new List<PlayGateCab>();
        foreach (var id in ids)
        {
            try
            {
                var g = _rt.Games.Find(id);
                if (g.StartWithoutLm) continue;
                var f = GameFolderDetect.ReadFolder(g.Path, true, g.Name);
                // The cab's own name in the line: the folder label only, never the matchmaking server it points at.
                cabs.Add(new PlayGateCab(g.Name, f.PcbIp, f.LmIp, File.Exists(Path.Combine(g.Path, GameFolderService.LmIni)), g.Id));
            }
            catch (GameFolderException) { }
        }
        return PlayGate.Problems(cabs, local, lanIp);
    }

    /// <summary>Writes the stand-in LM's address into each listed cab's lmnfig.ini (and SnowLauncher's LM_IpAddress when that key is there),
    /// with a backup. Skips a cab whose game is open and any address the game can't use (not on this PC, or loopback). Never throws.</summary>
    void RepairLmAddresses(IEnumerable<PlayGateProblem> problems, IReadOnlySet<string> local, string? lanIp)
    {
        var bound = LmLanPick.ParseV4(lanIp);
        if (bound is null || System.Net.IPAddress.IsLoopback(bound) || !local.Contains(bound.ToString())) return;
        foreach (var p in problems.Where(x => x.Cab.Id is not null).DistinctBy(x => x.Cab.Id))
        {
            try
            {
                var pv = _rt.Games.Preview(p.Cab.Id!, new GameFolderEdit { LmIp = bound.ToString(), SnowForceAddresses = true });
                if (pv.Running is not null) continue;
                if (pv.Rows.Count == 0) continue;
                var r = _rt.Games.Apply(pv.Id);
                if (r.Ok) _rt.Log.Info("cabs", $"{p.Cab.Name}: its LM address was set to the stand-in LM's address (lmnfig.ini backed up first).");
                else _rt.Log.Warn("cabs", $"{p.Cab.Name}: couldn't set its LM address: {r.Message}");
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
            {
                _rt.Log.Warn("cabs", $"{p.Cab.Name}: couldn't set its LM address: {ex.Message}");
            }
        }
    }

    /// <summary>idle, starting, or playing (a configured cab's exact exe path is running).</summary>
    public string PlayState() => Cabs.Starting ? "starting" : Cabs.RunningCab() is not null ? "playing" : "idle";

    private async Task WaitForHubAsync(CancellationToken ct)
    {
        for (var i = 0; i < 60; i++)
        {
            var s = _rt.Lm.Status();
            if (s.State != LmState.Running) throw new GameFolderException("The LM stopped before the cab could start.");
            if (s.Mode != LmMode.Relay || s.HubConnected) return;
            await Task.Delay(250, ct);
        }
        throw new GameFolderException("The relay hasn't joined its hub yet. Check the relay connection before starting cabs.");
    }

    private static IReadOnlyList<Exvs2.CardServer.Core.Cards.CardRecord> AllCards(ServerContext? ctx)
    {
        if (ctx is null) return Array.Empty<Exvs2.CardServer.Core.Cards.CardRecord>();
        var all = new List<Exvs2.CardServer.Core.Cards.CardRecord>();
        var page = 1;
        while (true)
        {
            var (items, total) = ctx.Cards.List(null, page, 200);
            foreach (var i in items)
                if (ctx.Cards.FindById(i.CardId) is { } c) all.Add(c);
            if (page * 200 >= total || items.Count == 0) break;
            page++;
        }
        return all;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        Link.Dispose();
        List<Local.Net.LinkProbeClient> probes;
        lock (_probeGate) { probes = _probes.Values.ToList(); _probes.Clear(); }
        foreach (var p in probes) try { await p.DisposeAsync(); } catch { }
        try { await Watch.DisposeAsync(); } catch { }
        if (WindowQuit is not null) try { await WindowQuit.DisposeAsync(); } catch { }
        try { Arrange.Dispose(); } catch { }
        try { await Room.DisposeAsync(); } catch { }
        try { await Claims.DisposeAsync(); } catch { }
        try { await Boards.DisposeAsync(); } catch { }
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        await _sendGate.WaitAsync();
        _sendGate.Release();
        _cts.Dispose();
    }

    // ------------------------------------------------------------------ web

    private static readonly string[] ParityPages = { "players", "cabs", "replays" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    public sealed class NameBody { public string? Name { get; set; } }
    public sealed class LaunchBody { public string? Name { get; set; } public bool On { get; set; } }
    public sealed class StartBody { public List<string>? Names { get; set; } public bool ExternalLm { get; set; } public bool WithoutLm { get; set; } }
    /// <summary>[2026-11-28] <c>EnvEdited</c>: the page sends the full variable list from its editor (replaces). False keeps the saved variables (see CabLauncher.SaveFromPage).</summary>
    public sealed class ProfileBody { public string? Name { get; set; } public LinuxRunner? Linux { get; set; } public bool EnvEdited { get; set; } }
    public sealed class PreviewBody { public string? Name { get; set; } public LinuxRunner? Linux { get; set; } public LinuxGlobal? Global { get; set; } }
    public sealed class ParityEdit { public bool? PlayerList { get; set; } public int? CabDelaySeconds { get; set; } public string? GameVersion { get; set; } public bool? RoomAutoOpen { get; set; } }
    public sealed class ConnFilterBody { public string? Filter { get; set; } public int? MinBars { get; set; } public bool? NoWiden { get; set; } public bool? SameRegion { get; set; } public bool? StrictWired { get; set; } public string? AvoidLagPairs { get; set; } public bool? ExcludeVpn { get; set; } }
    public sealed class P2PPingBody { public int? MaxP2PPingMs { get; set; } }
    internal static bool ValidMaxP2PPing(int value) => P2PPingCapability.ValidChoice(value);
    public sealed class RegionBody { public string? Region { get; set; } }
    public sealed class SeatBody { public string? Name { get; set; } public int? Seat { get; set; } public bool Save { get; set; } public string? With { get; set; } }
    /// <summary>[EXV-51]</summary>
    public sealed class ReplayWatchBody { public string? Folder { get; set; } public string? File { get; set; } public string? Upload { get; set; } }
    public sealed class ReplayCopyBody { public string? From { get; set; } public string? To { get; set; } public string? File { get; set; } public bool Apply { get; set; } }

    /// <summary>[2026-11-24 security audit L10] This replay in this folder is linked (ReplayLinks) to the owner's card.</summary>
    internal static bool OwnerMayDownload(ServerContext ctx, GameFolderEntry f, string file, long cardId)
    {
        try
        {
            var entry = ReplayStore.Read(f.Name, f.Path).Replays.FirstOrDefault(x => string.Equals(x.File, file, StringComparison.OrdinalIgnoreCase));
            return entry is not null && ReplayLinks.For(entry, ReplayLinks.Load(ctx)).Any(l => l.CardId == cardId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var p = rt.Parity;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        OwnerSession Me(HttpContext h) => sec.OwnerSession(h) ?? throw new ApiException(401, "signed_out", "Sign in with your card first.");
        T G<T>(Func<T> f) { try { return f(); } catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); } }

        foreach (var page in ParityPages)
            app.MapGet("/" + page, (HttpContext h) =>
            {
                if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
                return Results.Bytes(ClientWeb.Asset(page + ".html")!, "text/html; charset=utf-8");
            });
        app.MapGet("/parity.js", () => ClientWeb.Static(ClientWeb.Asset("parity.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/replays.js", () => ClientWeb.Static(ClientWeb.Asset("replays.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/parity.css", () => ClientWeb.Static(ClientWeb.Asset("parity.css"), "text/css; charset=utf-8"));
        app.MapGet("/cabs.css", () => ClientWeb.Static(ClientWeb.Asset("cabs.css"), "text/css; charset=utf-8"));   // [2026-12-13] Cabs facelift

        // [2026-12-10 bars] Whether a server measures connection bars for its players. Its own /players "barsMeasured" wins.
        // An older server doesn't say: then the master list's connection-filter info decides. Older servers only measure
        // bars while their connection filter is on, so a listed server whose connFilter is missing or disabled measures none.
        // Unknown (not listed anywhere) = null: the page keeps showing bars as before.
        var barsMasters = new System.Runtime.CompilerServices.ConditionalWeakTable<ClientRuntime, ClientMasterList>();
        bool? BarsMeasuredOf(ClientRuntime rt, string? matchUrl, Local.Parity.RemotePlayers remote)
        {
            if (remote.BarsMeasured is bool said) return said;
            if (remote.State != "online" || string.IsNullOrWhiteSpace(matchUrl)) return null;
            try
            {
                var (found, conn) = barsMasters.GetValue(rt, r => new ClientMasterList(r.Config.DataDir)).ListedConnFilter(matchUrl);
                return found ? conn is { Enabled: true } : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
        }

        // ---- player list: public on the LAN, no identifiers of any kind ----
        app.MapGet("/api/players", async (HttpContext h) =>
        {
            if (!p.Settings.PlayerList) return Ok(new { enabled = false, here = Array.Empty<PlayerRow>(), server = (object?)null, labels = FlairLabels.Empty });
            var remote = await p.MarkFilterBlocks(await p.Remote.FetchAsync(rt.Config.Config.Matchmaking.MatchUrl, h.RequestAborted), rt.Config.Config.Matchmaking.MatchUrl, h.RequestAborted);
            remote = remote with { Players = p.WithHookNotes(remote.Players) };
            // [2026-11-19] labels: the operator's own names for suit / badge numbers (data/playerlist-labels.json)
            // [2026-11-21 player region] each card's own pick or Auto-detected region; Via is the server when it differs
            var here = p.HereRows(remote.Region);
            remote = remote with { Players = p.ApplyOwnTraining(remote.Players) };
            // [2026-12-08 presence] id: which saved server this is (the page joins its public rooms through it); publicRooms: today's public rooms there
            var activeId = rt.Servers.FindByUrl(rt.Config.Config.Matchmaking.MatchUrl)?.Id;
            return Ok(new { enabled = true, here, server = new { id = activeId, label = rt.Config.Config.Matchmaking.Label, version = rt.Matchmaker.Last.Version, remote.State, remote.Message, remote.Players, remote.Truncated, region = remote.Region, remote.PublicRooms, remote.PrivateRooms, barsMeasured = BarsMeasuredOf(rt, rt.Config.Config.Matchmaking.MatchUrl, remote) },
                labels = FlairLabels.Load(rt.Config.DataDir) });
        });

        // [2026-11-19] Servers page, right column: one listed server's players, from that server's own GET /players
        // (same public fields and filtering as /api/players; no tag secret is sent for a read).
        bool activeOf(string id) => string.Equals(rt.Servers.FindByUrl(rt.Config.Config.Matchmaking.MatchUrl)?.Id, id, StringComparison.Ordinal);
        app.MapGet("/api/op/servers/{id}/players", async (HttpContext h, string id) =>
        {
            Op(h);
            var e = rt.Servers.Get(id);
            // [2026-12-08, from #15] a row only listed automatically from the player's master is a public discovered read
            var remote = await p.Remote.FetchAsync(e.MatchUrl, privateRooms: true, publicRead: e.AutoListed && !activeOf(e.Id), h.RequestAborted);
            if (activeOf(e.Id)) remote = await p.MarkFilterBlocks(remote, e.MatchUrl, h.RequestAborted);   // [2026-12-15] only the server this Client plays on has answers for its players
            remote = remote with { Players = p.ApplyOwnTraining(remote.Players) };
            remote = remote with { Players = p.WithHookNotes(remote.Players) };
            return Ok(new { id = e.Id, label = e.Label, active = activeOf(e.Id), remote.State, remote.Message, remote.Players, remote.Truncated, region = remote.Region, remote.PublicRooms, remote.PrivateRooms, barsMeasured = BarsMeasuredOf(rt, e.MatchUrl, remote), labels = FlairLabels.Load(rt.Config.DataDir) });
        });

        app.MapPost("/api/op/match-prefs/p2p", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var body = await Body<P2PPingBody>(h);
            if (body.MaxP2PPingMs is not int limit || !ValidMaxP2PPing(limit))
                throw new ApiException(400, "max_p2p_ping", "Pick Any, 80, 120, 160 or 200 ms.");
            var previous = rt.Settings.MaxP2PPingMs;
            rt.Settings.MaxP2PPingMs = limit;
            try { rt.Settings.Save(rt.Config.DataDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { rt.Settings.MaxP2PPingMs = previous; throw; }
            rt.Log.Info("players", "This Client's maximum preferred player-to-player ping changed.");
            var active = p.Here.Active();
            if (p.Sending(active)) _ = Task.Run(() => p.SendAsync(active, p._cts.Token));
            return Ok(new { maxP2PPingMs = limit });
        });
        // ---- [2026-11-20] connection filter: the signed-in card owner only (the operator has no route that changes it) ----
        app.MapGet("/api/card/connfilter", (HttpContext h) =>
        {
            var me = Me(h);
            var here = p.Connection();
            p.ConnStatus.TryGetValue(me.CardId, out var srv);
            var prefs = p.Filters.Prefs(me.CardId);
            var serverSet = !string.IsNullOrWhiteSpace(rt.Config.Config.Matchmaking.MatchUrl);
            return Ok(new
            {
                filter = prefs.Filter,
                minBars = prefs.MinBars,
                avoidLagPairs = prefs.AvoidLagPairs,
                maxP2PPingMs = rt.Settings.MaxP2PPingMs,
                canEditMaxP2PPing = sec.Operator(h),
                p2pPing = p.PresenceTarget(me.CardId) is { } source ? p.P2PCapabilityFor(me.CardId, source.Url) : null,
                noWiden = prefs.NoWiden,
                sameRegion = prefs.SameRegion,
                strictWired = prefs.StrictWired,
                excludeVpn = prefs.ExcludeVpn,
                thisPcVpn = p.Vpn(null),
                thisPc = here,
                routes = p.Routes.Select(r => new { target = r.Target, kind = r.Kind }),
                // the player's own numbers only (other players only ever see bars + wired / wifi / unknown)
                server = srv is null || !srv.Enabled ? null : new
                {
                    srv.Effective, shown = Shown(srv, here), srv.Reported, srv.Probe, srv.JitterMs, srv.SpikeMs, srv.LossPercent, srv.Samples, srv.WidenAfterSeconds,
                    srv.RttMs, srv.Bars, srv.BarsFilter, srv.WidenSteps, srv.AllowNeverWiden, srv.Search, strictWired = srv.StrictWired,
                    srv.RegionFilter, region = srv.Region, srv.SameRegion,
                },
                // [2026-11-20 quality] bug 5: not_set | not_checked (no answer yet) | off (answered, no filters) | on
                serverState = !serverSet ? "not_set" : srv is null ? "not_checked" : srv.Enabled ? "on" : "off",
                serverSet,
            });
        });
        app.MapPost("/api/card/connfilter", async (HttpContext h) =>
        {
            Write(h);
            var me = Me(h);
            var b = await Body<ConnFilterBody>(h);
            var cur = p.Filters.Prefs(me.CardId);
            if (b.Filter is not null && !ConnFilters.Valid(b.Filter)) throw new ApiException(400, "conn_filter", "Pick Anyone, Wired first, or Wired only, no Wi-Fi ever.");
            if (b.MinBars is { } mb && mb is not (0 or 3 or 4 or 5)) throw new ApiException(400, "min_bars", "Pick Any, 3+, 4+ or 5 bars.");
            if (b.AvoidLagPairs is not null && !LagAvoidCapability.ValidChoice(b.AvoidLagPairs))
                throw new ApiException(400, "avoid_lag_pairs", "Pick Off, On or Always.");
            if (b.AvoidLagPairs is { } choice && choice != cur.AvoidLagPairs &&
                (p.PresenceTarget(me.CardId) is not { } target ||
                p.P2PCapabilityFor(me.CardId, target.Url)?.AvoidLag is not { Enabled: true } avoid || !avoid.Choices.Contains(choice)))
                throw new ApiException(400, "avoid_lag_unsupported", "This server does not support that lag avoidance choice.");
            p.Filters.Set(me.CardId, new ConnPrefs(b.Filter ?? cur.Filter, b.MinBars ?? cur.MinBars, b.NoWiden ?? cur.NoWiden, b.SameRegion ?? cur.SameRegion, b.StrictWired ?? cur.StrictWired, b.ExcludeVpn ?? cur.ExcludeVpn)
                { AvoidLagPairs = b.AvoidLagPairs ?? cur.AvoidLagPairs });
            rt.Log.Info("players", "A player changed their connection filter.");
            if (p.Here.Active().Contains(me.CardId)) _ = Task.Run(() => p.SendAsync(new[] { me.CardId }, p._cts.Token));
            var now = p.Filters.Prefs(me.CardId);
            return Ok(new { filter = now.Filter, minBars = now.MinBars, noWiden = now.NoWiden, sameRegion = now.SameRegion, strictWired = now.StrictWired, avoidLagPairs = now.AvoidLagPairs, excludeVpn = now.ExcludeVpn });
        });

        // ---- [2026-11-20 player region] the player's own region tag: the signed-in card owner only (no operator route) ----
        app.MapGet("/api/card/region", async (HttpContext h) =>
        {
            var me = Me(h);
            var choice = p.Regions.Get(me.CardId);
            var server = string.IsNullOrWhiteSpace(rt.Config.Config.Matchmaking.MatchUrl) ? ""
                : (await p.Remote.FetchAsync(rt.Config.Config.Matchmaking.MatchUrl, h.RequestAborted)).Region;
            var auto = p.AutoRegion.TryGetValue(me.CardId, out var ar) ? ar
                : p.ConnStatus.TryGetValue(me.CardId, out var cs) ? cs.PlayerRegion : "";
            var shown = p.ShownRegion(me.CardId);
            return Ok(new
            {
                region = ClientParity.ApiChoice(choice),
                // the owner's own pilot name, for the preview chip (the same name the card page already shows them)
                name = PlayerListClient.CleanName(rt.Server?.Context.Cards.FindById(me.CardId)?.Name) ?? "",
                serverRegion = server,
                autoRegion = RegionCodes.Clean(auto),
                shown,
                via = PlayerListClient.ViaOf(shown, server),
                regions = RegionCodes.All,
            });
        });
        app.MapPost("/api/card/region", async (HttpContext h) =>
        {
            Write(h);
            var me = Me(h);
            var b = await Body<RegionBody>(h);
            if (!PlayerRegionStore.Valid(b.Region)) throw new ApiException(400, "region", "Pick a region from the list, Auto, or None.");
            p.Regions.Set(me.CardId, b.Region);
            if (RegionCodes.IsAuto(b.Region)) { /* keep last Auto detection until the next presence reply */ }
            else p.AutoRegion.TryRemove(me.CardId, out _);
            rt.Log.Info("players", "A player changed their region.");
            if (p.Here.Active().Contains(me.CardId) && p.Sending(new[] { me.CardId })) _ = Task.Run(() => p.SendAsync(new[] { me.CardId }, p._cts.Token));
            var now = p.Regions.Get(me.CardId);
            return Ok(new { region = ClientParity.ApiChoice(now) });
        });

        // ---- operator: parity settings ----
        app.MapGet("/api/op/parity", (HttpContext h) => { Op(h); return Ok(new { p.Settings.PlayerList, p.Settings.CabDelaySeconds, p.Settings.ExternalLm, p.Settings.RoomAutoOpen, gameVersion = p.Settings.GameVersion, gameVersionInUse = p.GameVersion() }); });
        app.MapPost("/api/op/parity", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<ParityEdit>(h);
            if (b.CabDelaySeconds is < 0 or > 60) throw new ApiException(400, "delay", "The delay between cabs is 0–60 seconds.");
            if (b.PlayerList is bool pl) p.Settings.PlayerList = pl;
            if (b.CabDelaySeconds is int d) p.Settings.CabDelaySeconds = d;
            if (b.RoomAutoOpen is bool ao) p.Settings.RoomAutoOpen = ao;
            if (b.GameVersion is { } gv)
            {
                // "" = back to automatic; otherwise letters, digits and . + - _ / (e.g. "IB-1.13-b106547")
                if (gv.Trim().Length > 0 && Core.BuildInfo.CleanVersion(gv) != gv.Trim()) throw new ApiException(400, "game_version", "Use letters, digits and . + - _ / only (48 at most), e.g. IB-1.13-b106547.");
                p.Settings.GameVersion = gv.Trim().Length == 0 ? null : gv.Trim();
            }
            p.Settings.Save(rt.Config.DataDir);
            return Ok(new { ok = true });
        });

        // ---- operator: cabs ----
        app.MapGet("/api/op/cabs", (HttpContext h) =>
        {
            Op(h);
            ClientCabIpRepair.Apply(rt);
            var lm = rt.Lm.Status();
            return Ok(new
            {
                cabs = G(() => p.Cabs.State()), windows = OperatingSystem.IsWindows(), delaySeconds = p.Settings.CabDelaySeconds, externalLm = p.Settings.ExternalLm,
                cardServer = rt.Started, lm = new { lm.Mode, lm.State, ready = lm.State == LmState.Running && (!rt.Lm.SharesCabAddress || lm.Cabs > 0) },
                // [2026-11-20] per-cab Stop progress (closing / force-closing / stopped / failed), so each row shows its own
                stops = rt.Games.List().Select(g => (g.Id, g.Name, s: rt.SeatChange.StopStatus(g.Name))).Where(x => x.s is not null && DateTimeOffset.Now - x.s.Since < TimeSpan.FromSeconds(30))
                    .ToDictionary(x => x.Id, x => new { phase = x.s!.Phase, detail = x.s.Detail }),
                // [2026-11-21] per-cab matchmaking server (Client default or a saved server)
                match = p.Match.FolderViews(), matchDefault = p.Match.DefaultChoice(), matchServers = p.Match.ServerChoices(),
                matchSplitWarning = p.Match.SplitWarning(),
                // [2026-12-05] one plain line per cab about its card (refusal, a card the game can't read, or none read yet)
                cardLines = CardLines(),
                // [2026-12-06 integrity gate] cab ids whose row line is the red "online play is off" one
                cardLinesBad = p.IntegrityView().Cabs.Select(c => c.Id).ToList(),
                // [2026-12-07] SHA-256 found vs approved, for each failing file of each cab (shown in that cab's details)
                integrityHashes = p.IntegrityView().Cabs.ToDictionary(c => c.Id, c => c.Hashes),
                // [2026-12-06] swap/restore a supported bngrw.dll already on this PC
                cardReaders = ClientCardReader.Views(rt),
                // [2026-12-05] cabs whose Server= is on this PC but on a port the Client doesn't open: the row shows a line and a Fix button
                portLine = CabMatchBook.StalePortLine, stalePorts = rt.Games.List().Where(g => p.StalePort(g)).Select(g => g.Id).ToList(),
            });
        });
        app.MapPost("/api/op/cabs/fix-port", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            var name = (b.GetValueOrDefault("name") ?? b.GetValueOrDefault("id") ?? "").Trim();
            if (name.Length == 0) throw new ApiException(400, "name", "Pick a game folder.");
            return G(() =>
            {
                var g = rt.Games.Find(name);
                var fixedIt = p.Match.FixStalePort(g);
                return Ok(new { ok = true, fixedPort = fixedIt, restartNeeded = rt.Settings.RestartNeeded, message = fixedIt ? "Fixed. This cab now uses the right port." : "This cab's port is already fine." });
            });
        });
        // [2026-12-13] Open a registered cab's game folder in the OS file manager. Only a folder the Client already has, found by its id
        // or name; a path in the request is never opened (an unknown value is just "no game folder with that name"). This PC only.
        app.MapPost("/api/op/cabs/open-folder", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "Opening a folder only works on this PC.");
            var b = await Body<Dictionary<string, string>>(h);
            var name = (b.GetValueOrDefault("name") ?? b.GetValueOrDefault("id") ?? "").Trim();
            if (name.Length == 0) throw new ApiException(400, "name", "Pick a game folder.");
            return G(() =>
            {
                var e = rt.Games.Find(name);
                var err = rt.Backups.OpenGameFolder(e.Path);
                if (err is not null) throw new GameFolderException(err);
                return Ok(new { ok = true });
            });
        });
        Dictionary<string, string> CardLines()
        {
            var d = new Dictionary<string, string>();
            foreach (var g in rt.Games.List())
            {
                try
                {
                    var running = rt.SeatChange.IsRunning(g.Id);
                    if (p.CardLine(g, running) is { } line) d[g.Id] = line;
                }
                catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
            }
            return d;
        }
        app.MapPost("/api/op/cabs/play", async (HttpContext h) =>
        {
            Op(h); Write(h);
            // [2026-11-22] a cab's matchmaking port needs a card server restart first: answer now (this page is served by
            // the card server), then restart it and Play from the background
            if (p.PlayNeedsPortRestart(p.PlayIds()))
            {
                rt.Log.Info("cabs", ClientParity.PortRestartNotice);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    try
                    {
                        var r = await p.PlayAsync();
                        foreach (var x in r) (x.Started ? (Action<string, string>)rt.Log.Info : rt.Log.Error)("cabs", $"{rt.CabName(x.Name)}: {x.Message}");
                    }
                    catch (Exception ex) { rt.Log.Error("cabs", ex.Message); }
                });
                return Ok(new { results = Array.Empty<CabLaunchReceipt>(), state = "starting", notice = ClientParity.PortRestartNotice });
            }
            try
            {
                var r = await p.PlayAsync(h.RequestAborted);
                foreach (var x in r) (x.Started ? (Action<string, string>)rt.Log.Info : rt.Log.Error)("cabs", $"{rt.CabName(x.Name)}: {x.Message}");
                if (r.Count == 0) rt.Log.Info("cabs", ClientParity.NoneTickedHint);
                return Ok(new { results = r, state = p.PlayState(), hint = r.Count == 0 ? ClientParity.NoneTickedHint : null });
            }
            catch (GameFolderException ex) { throw new ApiException(409, "not_ready", ex.Message); }
            catch (PlayGateException ex) { throw new ApiException(409, PlayGateException.Code, ex.Message); }
        });
        // [2026-11-19] Items 27/28: one cab's Play / Stop toggle, and whether the main Play starts it.
        app.MapPost("/api/op/cabs/play-one", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<NameBody>(h);
            GameFolderEntry? one = null;
            try { one = rt.Games.Find(b.Name ?? ""); } catch (GameFolderException) { }
            if (one is not null && p.PlayNeedsPortRestart(new[] { one.Id }))
            {
                rt.Log.Info("cabs", $"{rt.CabName(one.Id)}: {ClientParity.PortRestartNotice}");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    try
                    {
                        var r = await p.PlayOneAsync(one.Id);
                        (r.Started ? (Action<string, string>)rt.Log.Info : rt.Log.Warn)("cabs", $"{rt.CabName(r.Name)}: {r.Message}");
                    }
                    catch (Exception ex) { rt.Log.Error("cabs", ex.Message); }
                });
                return Ok(new { result = new CabLaunchReceipt(one.Name, true, ClientParity.PortRestartNotice), state = "starting", restarting = true });
            }
            try
            {
                var r = await p.PlayOneAsync(b.Name ?? "", h.RequestAborted);
                (r.Started ? (Action<string, string>)rt.Log.Info : rt.Log.Warn)("cabs", $"{rt.CabName(r.Name)}: {r.Message}");
                return Ok(new { result = r, state = p.PlayState() });
            }
            catch (GameFolderException ex) { throw new ApiException(409, "not_ready", ex.Message); }
            catch (PlayGateException ex) { throw new ApiException(409, PlayGateException.Code, ex.Message); }
        });
        app.MapPost("/api/op/cabs/stop", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<NameBody>(h);
            var r = await G(() => rt.SeatChange.StopAsync(b.Name ?? "", "the web UI", h.RequestAborted));
            if (!r.Ok) throw new ApiException(409, "not_stopped", r.Message);
            return Ok(new { ok = true, message = r.Message, steps = r.Steps, state = p.PlayState() });
        });
        app.MapPost("/api/op/cabs/stop-all", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var r = await p.StopAllAsync("the web UI's Stop button", h.RequestAborted);
            return Ok(new { results = r.Select(x => new { name = x.Name, ok = x.Result.Ok, message = x.Result.Message }), state = p.PlayState() });
        });
        app.MapPost("/api/op/cabs/launch-with-play", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<LaunchBody>(h);
            var e = G(() => rt.Games.SetLaunchWithPlay(b.Name ?? "", b.On));
            return Ok(new { id = e.Id, launchWithPlay = e.LaunchWithPlay });
        });
        app.MapPost("/api/op/cabs/start-without-lm", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<LaunchBody>(h);
            var e = G(() => rt.Games.SetStartWithoutLm(b.Name ?? "", b.On));
            return Ok(new { id = e.Id, startWithoutLm = e.StartWithoutLm });
        });
        app.MapPost("/api/op/cabs/start", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<StartBody>(h);
            if (b.ExternalLm != p.Settings.ExternalLm) { p.Settings.ExternalLm = b.ExternalLm; p.Settings.Save(rt.Config.DataDir); }
            try
            {
                var names = b.Names ?? new();
                var skipLm = p.SkipLm(names, b.WithoutLm);
                p.ResetLmOffLaunchWarning();
                p.WarnCardReader(names);
                var r = await p.Cabs.StartAsync(names, ct => p.ReadyAsync(b.ExternalLm, ct, delayForCabs: true, withoutLm: skipLm), TimeSpan.FromSeconds(p.Settings.CabDelaySeconds), h.RequestAborted);
                foreach (var x in r) rt.Log.Info("cabs", $"{rt.CabName(x.Name)}: {x.Message}");
                return Ok(new { results = r });
            }
            catch (GameFolderException ex) { throw new ApiException(409, "not_ready", ex.Message); }
            catch (PlayGateException ex) { throw new ApiException(409, PlayGateException.Code, ex.Message); }
        });
        // [2026-11-27 plan §9.4] approve the hook DLL now in one cab folder (its SHA-256 only), after the operator confirmed
        app.MapPost("/api/op/cabs/hook-approve", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<LaunchBody>(h);
            var g = G(() => rt.Games.Find(b.Name ?? ""));
            var sha = G(() => p.Cabs.Hooks.Approve(g.Path));
            rt.Log.Warn("cabs", $"{rt.CabName(g.Id)}: the operator approved a hook DLL that isn't a known EXVS2 build (SHA-256 {sha[..16]}…).");
            return Ok(new { approved = true });
        });
        // "Change seat and restart cab": check (for the confirm dialog), change, undo. Operator only.
        app.MapGet("/api/op/cabs/seat-check", (HttpContext h, string name, int? seat, bool? save) => { Op(h); return G(() => Ok(rt.SeatChange.Check(name, seat, save != true, allowSwap: true))); });
        // [2026-11-28] swap two cabs' seats in one step; "save" = write the seats only (no close / start)
        app.MapGet("/api/op/cabs/seat-swap-check", (HttpContext h, string a, string b, bool? save) => { Op(h); return G(() => Ok(rt.SeatChange.CheckSwap(a, b, save != true))); });
        app.MapPost("/api/op/cabs/seat-swap", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SeatBody>(h);
            return Ok(await G(() => rt.SeatChange.SwapSeatsAsync(b.Name ?? "", b.With ?? "", b.Save != true, WebSecurity.Loopback(h) ? "the web UI on this PC" : "the web UI (operator)", h.RequestAborted)));
        });
        app.MapPost("/api/op/cabs/seat", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SeatBody>(h);
            if (b.Seat is not int seat) throw new ApiException(400, "seat", "Pick a seat (1-16).");
            var who = WebSecurity.Loopback(h) ? "the web UI on this PC" : "the web UI (operator)";
            return Ok(await G(() => b.Save ? rt.SeatChange.SaveSeatAsync(b.Name ?? "", seat, who, h.RequestAborted) : rt.SeatChange.ChangeSeatAsync(b.Name ?? "", seat, who, h.RequestAborted)));
        });
        app.MapPost("/api/op/cabs/seat-undo", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SeatBody>(h);
            return Ok(await G(() => rt.SeatChange.UndoAsync(b.Name ?? "", WebSecurity.Loopback(h) ? "the web UI on this PC" : "the web UI (operator)", h.RequestAborted)));
        });
        app.MapGet("/api/op/cabs/profile", (HttpContext h, string name) =>
        {
            Op(h);
            var prof = p.Cabs.Profiles().FirstOrDefault(x => x.Name == name) ?? new CabLaunchProfile { Name = name };
            // [2026-11-28] runnerReal: the runner folder with links resolved, so the dropdown finds ~/.steam/steam/... under ~/.local/share/Steam/...
            var real = !OperatingSystem.IsWindows() && prof.Linux?.RunnerPath is { Length: > 0 } rp && rp.StartsWith('/') ? LinuxRunnerScanner.Real(rp) : null;
            return Ok(new { prof.Name, prof.Linux, runnerReal = real });
        });
        app.MapPost("/api/op/cabs/profile", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<ProfileBody>(h);
            G(() => { p.Cabs.SaveFromPage(new CabLaunchProfile { Name = b.Name ?? "", Linux = b.Linux }, b.EnvEdited); return 0; });
            return Ok(new { ok = true });
        });
        // [2026-11-28] Linux launch: the runners and wrappers found on this PC (Steam / Proton / Wine / Lutris / Bottles,
        // gamemoderun, gamescope), the global settings for every cab, and a preview of a cab's command line. Read-only scan.
        app.MapGet("/api/op/linux/runners", (HttpContext h, bool? refresh) =>
        {
            Op(h);
            if (OperatingSystem.IsWindows()) return Ok(new { windows = true, runners = Array.Empty<object>(), steamRoots = Array.Empty<string>() });
            var scan = p.Runners.Get(refresh == true);
            return Ok(new { windows = false, runners = scan.Runners, steamRoots = scan.SteamRoots, gameMode = scan.GameMode, gamescope = scan.Gamescope, at = scan.At });
        });
        app.MapGet("/api/op/linux/global", (HttpContext h) => { Op(h); return Ok(G(() => p.Cabs.Global())); });
        app.MapPost("/api/op/linux/global", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<LinuxGlobal>(h);
            G(() => { p.Cabs.SaveGlobal(b); return 0; });
            return Ok(new { ok = true });
        });
        app.MapPost("/api/op/cabs/launch-preview", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PreviewBody>(h);
            if (OperatingSystem.IsWindows()) return Ok(new { windows = true });
            return Ok(G(() =>
            {
                if (b.Linux is { } l && (LinuxEnv.CheckDllOverrides(l.ExtraDllOverrides) ?? LinuxEnv.CheckGamescope(l.Gamescope)) is { } bad1) throw new GameFolderException(bad1);
                if (b.Global is { } gl && (LinuxEnv.CheckEnv(gl.Env) ?? LinuxEnv.CheckGamescope(gl.Gamescope)) is { } bad2) throw new GameFolderException(bad2);
                if (b.Linux is { } l2) l2.Env ??= new();
                if (b.Global is { } g2) { g2.Env ??= new(); g2.Gamescope ??= new(); }
                var plan = p.Cabs.Preview(b.Name ?? "", b.Linux, b.Global);
                var parts = new[] { plan.Psi.FileName }.Concat(plan.Psi.ArgumentList);
                var added = plan.Psi.Environment.Where(kv => kv.Value is not null && Environment.GetEnvironmentVariable(kv.Key) != kv.Value)
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new { name = kv.Key, value = kv.Value }).ToList();
                return (object)new { windows = false, command = LinuxEnv.Quote(parts), env = added, notes = plan.Notes };
            }));
        });

        // ---- operator: replays (read-only) ----
        app.MapGet("/api/op/replays", (HttpContext h) =>
        {
            Op(h);
            var folders = rt.Games.List().Select(f =>
            {
                try { return ReplayStore.Read(f.Name, f.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new ReplayFolder(f.Name, false, "Can't read this folder: " + ex.GetType().Name, 0, 0, Array.Empty<ReplayEntry>()); }
            }).ToList();
            // [2026-11-22] best-guess links to Match history (see ReplayLinks), and who is signed in for "My matches"
            List<ReplayLinks.Candidate> results;
            try { results = ReplayLinks.Load(ctx); } catch (Exception) { results = new(); }
            var me = sec.OwnerSession(h);
            return Ok(new
            {
                folders = folders.Select(f => new
                {
                    f.Folder, f.Found, f.Problem, f.Listed, f.Files,
                    replays = f.Replays.Select(x => new
                    {
                        x.File, x.SavedAt, x.OnDisk, x.Size, x.Spot, x.BattleRule, x.BattleType, x.MatchingType, x.TeamType, x.WinTeam, x.Draw, x.Stage, x.GameVersion,
                        x.Players, x.Listed,
                        links = ReplayLinks.For(x, results).Select(l => new { cardId = l.CardId, card = l.CardName, resultId = l.ResultId, secondsApart = l.SecondsApart, mode = l.Mode, mine = me?.CardId == l.CardId }),
                    }),
                }),
                ownerDownloads = rt.Settings.ReplayDownloadsForOwners,
                me = me is null ? null : new { name = PlayerListClient.CleanName(ctx.Cards.FindById(me.CardId)?.Name) },
                watch = p.ReplayWatchView(rt),
            });
        });

        // [2026-11-19] Download one replay file as-is (read-only: the file and the replay list are never changed).
        // Operator only unless Settings → "Card owners may download replays" is on.
        app.MapGet("/api/replays/download", (HttpContext h, string? folder, string? file) =>
        {
            if (!sec.Operator(h) && !(rt.Settings.ReplayDownloadsForOwners && sec.OwnerSession(h) is not null))
                throw new ApiException(403, "operator_only", "Replay downloads are for the operator on this Client.");
            var f = G(() => rt.Games.Find(folder ?? ""));
            var path = ReplayStore.FilePath(f.Path, file) ?? throw new ApiException(404, "no_replay", "That replay isn't there.");
            // [2026-11-24 security audit L10] a card owner downloads only replays linked to their own card
            if (!sec.Operator(h) && !OwnerMayDownload(ctx, f, Path.GetFileName(path), sec.OwnerSession(h)!.CardId))
                throw new ApiException(403, "not_your_replay", "You can download only replays of your own matches.");
            byte[] bytes;
            try { bytes = ReplayStore.ReadFile(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ReplayFormatException) { throw new ApiException(409, "unreadable", "The replay couldn't be read right now."); }
            return Results.File(bytes, "application/octet-stream", Path.GetFileName(path));
        });

        // Copy a replay into another game folder: preview first, backup, refused while the target cab runs.
        app.MapPost("/api/op/replays/copy", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<ReplayCopyBody>(h);
            var from = G(() => rt.Games.Find(b.From ?? ""));
            var to = G(() => rt.Games.Find(b.To ?? ""));
            if (from.Path == to.Path) throw new ApiException(400, "same_folder", "Pick a different game folder to copy into.");
            ReplayStore.CopyPlan plan;
            try { plan = ReplayStore.Plan(from.Path, to.Path, b.File ?? ""); }
            catch (Exception ex) when (ex is ReplayFormatException or IOException or UnauthorizedAccessException or InvalidDataException) { throw new ApiException(400, "replay", ex.Message); }
            if (!b.Apply) return Ok(new { preview = true, plan });
            bool running;
            try { running = rt.SeatChange.IsRunning(to.Name); } catch (GameFolderException) { running = false; }
            if (running) throw new ApiException(409, "cab_running", $"{to.Name} is running. Close that cab first, then copy.");
            string? backup;
            try { backup = ReplayStore.Copy(from.Path, to.Path, plan.File, Path.Combine(rt.Config.DataDir, "replay-backups")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ApiException(409, "copy_failed", "The copy failed: " + ex.GetType().Name + ". Nothing in the replay list was changed."); }
            rt.Log.Info("replays", $"Copied a replay from {from.Name} to {to.Name}" + (backup is null ? " (already there)." : " (backup kept)."));
            return Ok(new { preview = false, copied = backup is not null, plan });
        });

        // Watch a replay with the official LM: verify it, place it first in the LM and cab replay lists
        // (old list backed up), then start vsac29_Release_LM.exe. Refused while a cab runs.
        app.MapPost("/api/op/replays/watch", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<ReplayWatchBody>(h);
            if (RunningCabs(rt) is { Count: > 0 } running)
                throw new ApiException(409, "cab_running", $"Close {(running.Count == 1 ? running[0] : "the running cabs")} first, then press Watch.");

            string path;
            string folderLabel;
            string? preferred;
            if (!string.IsNullOrWhiteSpace(b.Upload))
            {
                var up = ctx.Game.Uploads ?? throw new ApiException(404, "not_found", "Uploads aren't available.");
                path = up.PathOf(Exvs2.CardServer.Core.Game.CabUploads.Replays, b.Upload) ?? throw new ApiException(404, "no_replay", "That replay isn't there.");
                folderLabel = "Uploads";
                preferred = null;
            }
            else
            {
                var f = G(() => rt.Games.Find(b.Folder ?? ""));
                path = ReplayStore.FilePath(f.Path, b.File ?? "") ?? throw new ApiException(404, "no_replay", "That replay isn't there.");
                folderLabel = f.Name;
                preferred = Path.GetFileName(path);
            }

            byte[] bytes;
            try { bytes = OfficialReplayWatch.LoadAndVerify(path); }
            catch (ReplayFormatException ex) { throw new ApiException(409, "unreadable", ex.Message); }

            var exe = rt.Lm.ResolveOfficialExe();
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                throw new ApiException(409, "lm", "Official LM needs vsac29_Release_LM.exe. Set its path in Settings, or add a game folder that has it.");
            var lmFolder = Path.GetDirectoryName(Path.GetFullPath(exe));
            if (string.IsNullOrWhiteSpace(lmFolder) || !Directory.Exists(lmFolder))
                throw new ApiException(409, "lm", "The official LM folder wasn't found. Check the official LM path in Settings.");

            var previous = rt.Lm.Settings.Clone();
            var wasWatching = p.WatchingOfficialReplay;
            try { await rt.Lm.StopAsync(); }
            catch (Exception ex) { throw new ApiException(409, "lm", "Close the official LM first, then press Watch. (" + ex.Message + ")"); }
            foreach (var pid in rt.Lm.ExeHost.Find(exe))
            {
                try { rt.Lm.ExeHost.Stop(pid); }
                catch (Exception ex) { throw new ApiException(409, "lm", "Close the official LM first, then press Watch. (" + ex.Message + ")"); }
            }
            if (rt.Lm.ExeHost.Find(exe).Count > 0)
                throw new ApiException(409, "lm", "Close the official LM first, then press Watch.");

            OfficialReplayWatch.ClearAutoReplayFlag(lmFolder);

            var backupRoot = Path.Combine(rt.Config.DataDir, "replay-backups", DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
            var folders = new List<string> { lmFolder };
            foreach (var g in rt.Games.List())
                if (!folders.Contains(Path.GetFullPath(g.Path), StringComparer.OrdinalIgnoreCase))
                    folders.Add(Path.GetFullPath(g.Path));

            string? placed = preferred;
            foreach (var folder in folders)
            {
                var backup = Path.Combine(backupRoot, SanitizeFolder(folder));
                ReplayStoreWriter.ReplayPlaceResult placedResult;
                try { placedResult = OfficialReplayWatch.Place(folder, bytes, preferred, backup); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await RestoreLmAfterWatchFail(rt, previous, wasWatching, h.RequestAborted);
                    throw new ApiException(409, "place_failed", "The replay couldn't be placed (" + ex.GetType().Name + "). The replay list was left as it was.");
                }
                if (!placedResult.Ok)
                {
                    await RestoreLmAfterWatchFail(rt, previous, wasWatching, h.RequestAborted);
                    throw new ApiException(409, "list", placedResult.Message);
                }
                placed = placedResult.File ?? placed;
            }

            try { await p.StartOfficialLmForWatchAsync(h.RequestAborted, placed ?? Path.GetFileName(path)); }
            catch (Exception ex)
            {
                OfficialReplayWatch.ClearAutoReplayFlag(lmFolder);
                await RestoreLmAfterWatchFail(rt, previous, wasWatching, h.RequestAborted);
                throw new ApiException(409, "lm", "The official LM didn't start. " + ex.Message);
            }
            var lm = rt.Lm.Status();
            if (lm.State != LmState.Running || lm.Mode != LmMode.Official)
            {
                var why = lm.Message;
                OfficialReplayWatch.ClearAutoReplayFlag(lmFolder);
                await RestoreLmAfterWatchFail(rt, previous, wasWatching, h.RequestAborted);
                throw new ApiException(409, "lm_not_running", string.IsNullOrWhiteSpace(why) ? "The official LM didn't start. Check Settings → LM." : why);
            }

            lock (p.WatchGate)
            {
                p._watch = new ReplayWatchChoice(folderLabel, placed ?? Path.GetFileName(path));
                p._watchPreviousLm = previous;
            }
            rt.Log.Info("replays", $"Watch a replay is on for one replay from {folderLabel}. Official LM started. The replay should start automatically in the LM window.");
            return Ok(new { watch = p.ReplayWatchView(rt), message = WatchReadyText });
        });

        app.MapPost("/api/op/replays/watch/stop", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (RunningCabs(rt) is { Count: > 0 } running)
                throw new ApiException(409, "cab_running", $"Close {(running.Count == 1 ? running[0] : "the running cabs")} first, then stop watching.");
            LmSettings? previous;
            lock (p.WatchGate) { previous = p._watchPreviousLm; p._watch = null; p._watchPreviousLm = null; }
            if (previous is not null) await rt.Lm.ApplyAsync(previous, h.RequestAborted);
            else await rt.Lm.ApplyAsync(rt.Settings.Lm, h.RequestAborted);
            rt.Log.Info("replays", "Watch a replay is off. The previous LM setting is back.");
            return Ok(new { watch = p.ReplayWatchView(rt), message = "Stopped watching. The previous LM is back." });
        });
    }

    private static string SanitizeFolder(string folder)
    {
        var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name)) name = "folder";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    private static async Task RestoreLmAfterWatchFail(ClientRuntime rt, LmSettings previous, bool wasWatching, CancellationToken ct)
    {
        try
        {
            if (wasWatching)
            {
                var official = previous.Clone();
                official.Mode = LmMode.Official;
                await rt.Lm.ApplyAsync(official, ct);
            }
            else await rt.Lm.ApplyAsync(previous, ct);
        }
        catch (Exception) { }
    }
}

/// <summary>The replay the official LM is set to play for watching.</summary>
public sealed record ReplayWatchChoice(string Folder, string File);

public sealed partial class ClientParity
{
    private readonly object WatchGate = new();
    private ReplayWatchChoice? _watch;
    private LmSettings? _watchPreviousLm;

    public const string WatchReadyText = OfficialReplayWatch.ReadyText;

    /// <summary>True while Watch has the official LM running for one replay.</summary>
    public bool WatchingOfficialReplay
    {
        get { lock (WatchGate) return _watch is not null; }
    }

    /// <summary>Starts the official LM for Watch without saving LM settings. Writes the one-shot auto-replay flag first.</summary>
    public async Task StartOfficialLmForWatchAsync(CancellationToken ct = default, string? replayFile = null)
    {
        var exe = _rt.Lm.ResolveOfficialExe();
        var folder = string.IsNullOrWhiteSpace(exe) ? null : Path.GetDirectoryName(Path.GetFullPath(exe));
        string? file;
        lock (WatchGate) file = replayFile ?? _watch?.File;
        if (folder is { Length: > 0 } && file is { Length: > 0 })
            OfficialReplayWatch.WriteAutoReplayFlag(folder, file);
        try
        {
            var s = _rt.Settings.Lm.Clone();
            s.Mode = LmMode.Official;
            await _rt.Lm.ApplyAsync(s, ct);
            var st = _rt.Lm.Status();
            if (st.State != LmState.Running || st.Mode != LmMode.Official)
            {
                if (folder is { Length: > 0 }) OfficialReplayWatch.ClearAutoReplayFlag(folder);
            }
        }
        catch
        {
            if (folder is { Length: > 0 }) OfficialReplayWatch.ClearAutoReplayFlag(folder);
            throw;
        }
    }

    /// <summary>Game folders whose cab is running (display names).</summary>
    private static List<string> RunningCabs(ClientRuntime rt)
    {
        var list = new List<string>();
        foreach (var g in rt.Games.List())
        {
            bool running;
            try { running = rt.SeatChange.IsRunning(g.Id); } catch (GameFolderException) { running = false; }
            if (running) list.Add(g.Name);
        }
        return list;
    }

    /// <summary>What the Replays page shows about watching: the chosen replay, or null. Cleared if the official LM stopped.</summary>
    private object? ReplayWatchView(ClientRuntime rt)
    {
        ReplayWatchChoice? w;
        lock (WatchGate) w = _watch;
        if (w is null) return null;
        var lm = rt.Lm.Status();
        if (lm.State != LmState.Running || lm.Mode != LmMode.Official)
        {
            lock (WatchGate) { _watch = null; _watchPreviousLm = null; }
            return null;
        }
        return new { folder = w.Folder, file = w.File, message = WatchReadyText };
    }
}

/// <summary>[2026-12-06 integrity gate] What the web UI draws: banner lines and the failing cabs.</summary>
public sealed record IntegrityView(IReadOnlyList<string> Lines, IReadOnlyList<IntegrityCab> Cabs, IReadOnlyList<IntegrityItem> Items, IReadOnlyList<string> AllLines);

/// <summary>One red banner line and the key the page sends back to dismiss it.</summary>
public sealed record IntegrityItem(string Key, string Text, string? ApprovedLine = null);

/// <summary>One failing cab: its id, name, its banner lines and its row line.</summary>
public sealed record IntegrityCab(string Id, string Name, IReadOnlyList<string> Lines, string Row, IReadOnlyList<IntegrityHashLine> Hashes);

/// <summary>[2026-12-07] One failing file's SHA-256 next to the approved allow-list hashes, for the cab's details and the Client log.</summary>
public sealed record IntegrityHashLine(string Label, string Found, IReadOnlyList<string> Approved, string Text, string File);
