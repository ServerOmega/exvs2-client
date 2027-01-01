using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Microsoft.Extensions.Logging;
using System.Globalization;
using Rsp = Exvs2.CardServer.Protocol.Game.Response.Types;

namespace Exvs2.CardServer.Core.Game;

/// <summary>How completely this build answers each game request (docs/spec/GAME-PROTOCOL.md §3).</summary>
public enum Coverage { Implemented, Partial, Stub, Unsupported }

/// <summary>A Client-owned card used in place of the access and chip a cab sent.</summary>
public readonly record struct ClientCardOverride(CardKeys Keys, string AccessCode);

/// <summary>
/// The game-facing card protocol: one protobuf Request in, one Response out (docs/spec/GAME-PROTOCOL.md).
/// Written from the game's own schema, our own captures and behaviour notes, and the licensed matchmaker docs.
/// </summary>
public sealed class GameService
{
    private readonly CardStore _cards;
    private readonly LoadedConfig _lc;
    private readonly IRoomRegistry _rooms;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly PartialWarning _partial = new();

    /// <summary>Coarse, private-free activity for the Client's Discord presence and notifications: "card_in", "online_result", "local_result".</summary>
    public event Action<string>? Activity;
    /// <summary>Internal presence signal, never serialized; observers cannot break game requests.</summary>
    public event Action<long>? CardSeen;
    /// <summary>[2026-12-08 presence] Per card: "card_in" (LoadCard, a new credit at the mode select) or the kind of a result just
    /// saved ("vsm", "vsm-on", "vsc", "vst", "vsm-to", "practice", "stage"). Words only, for the player list status.</summary>
    public event Action<long, string>? CardActivity;
    private void CardAct(long cardId, string kind) { try { CardActivity?.Invoke(cardId, kind); } catch { /* a listener must never break the game */ } }
    /// <summary>[2026-11-20 status] An online match result was saved for this card (the match is over): presence tells
    /// the matchmaker at once so /status stops counting the cab as in a match.</summary>
    public event Action<long>? OnlineResultSaved;
    /// <summary>[2026-12-08, from #15 by ahhlun] The cards whose open session on this cab the game's card-out/charge request
    /// (SaveCharge) just ended. In memory only; a listener can't change the game's reply.</summary>
    public event Action<IReadOnlyList<long>>? CardSessionsEnded;

    /// <summary>[2026-12-09 auto team sync] Called when the cab reads a card, after any old session on it ended and before the
    /// new one opens, so the teams the game loads next are current (friends made while the card was in a cab).
    /// Waits at most <see cref="TeamSyncWaitMs"/>; a failure never stops the card login.</summary>
    public Func<CardRecord, CancellationToken, Task>? TeamSync { get; set; }
    public int TeamSyncWaitMs { get; set; } = 1500;

    private async Task SyncTeamsForCardRead(CardRecord card, CancellationToken ct)
    {
        if (TeamSync is not { } sync) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TeamSyncWaitMs);
            await sync(card, cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _log.LogDebug("teams not refreshed at card read ({Why})", ex.GetType().Name);
        }
    }
    /// <summary>[2026-11-19] Same as <see cref="CardSeen"/>, with the cab's address (seat map: which card is on which seat).
    /// The address stays in this process; it is never logged or sent to a page.</summary>
    public event Action<long, System.Net.IPAddress?>? CardSeenAt;
    /// <summary>The actual matchmaking URI generated for a cabinet boot, after its online checks; not a receipt acknowledgement.
    /// Arguments: the cab's PCB tag, its address, the URI (null when none was given) and whether the boot was held offline by the
    /// integrity or online gate. A held boot did not reach any server, so listeners must not treat it as a move to a new one.</summary>
    public event Action<string, System.Net.IPAddress?, string?, bool>? CabinetMatchmakingRegistered;
    /// <summary>[2026-12-05] A cab booted, loaded game data, or had a card request answered (redacted PCB tag, no card values).
    /// Feeds the Cabs page's card line. Observers cannot break game requests.</summary>
    public event Action<string, CardEventKind>? CardEvent;
    private void CardNote(string pcb, CardEventKind kind) { try { CardEvent?.Invoke(pcb, kind); } catch { /* a listener must never break the game */ } }
    private static readonly AsyncLocal<System.Net.IPAddress?> RemoteAddress = new();
    private static readonly AsyncLocal<string?> UploadHost = new();
    /// <summary>[2026-11-19] Cab replay / screenshot uploads (null or turned off: the game hears "not saved").</summary>
    public CabUploads? Uploads { get; set; }
    /// <summary>[2026-11-25 class-rank] The Client's "Class promotion and demotion" switch; null = <c>cards.classProgression</c>.
    /// [2026-12-17] No longer read: class promotion and demotion is always on.</summary>
    public Func<bool>? ClassProgressionOn { get; set; }
    /// <summary>
    /// [2026-11-30] When a cab has a Client-owned card in use, this returns that card for the redacted PCB tag.
    /// Null means use the access and chip the cab sent. The callback must not throw: a failure is logged and the
    /// wire values are used.
    /// </summary>
    public Func<string, ClientCardOverride?>? ClientCardForPcb { get; set; }

    /// <summary>[2026-12-05] Called with (pcb, card uid) when a card signs in on a cab (an existing profile loads or a new
    /// one is registered). Used for "Last used" in Your cards. Must not throw; failures are ignored.</summary>
    public Action<string, string>? CardSignedIn { get; set; }

    void NoteSignedIn(string pcb, string uid)
    {
        if (CardSignedIn is not { } cb) return;
        try { cb(pcb, uid); } catch (Exception) { }
    }
    /// <summary>
    /// [2026-12-05] True when "use Client card" is on for this redacted PCB tag but the cab's Client card secret is missing or
    /// unreadable. The request is refused with a card error so play does not fall back to the folder card. The callback must not throw.
    /// </summary>
    public Func<string, bool>? ClientCardMissingForPcb { get; set; }

    /// <summary>[2026-11-25 class-rank] The tables class progression judges by (the same LoadClassMatch the cabs get).
    /// [2026-12-17] Class promotion and demotion is always on: the old switches (cards.classProgression and the Client's
    /// "Class promotion and demotion" setting) are ignored, so a saved off value counts as on.</summary>
    private Exvs2.CardServer.Core.Cards.ClassProgression.Context? Progression()
    {
        var t = GameTables.ClassTables(Cfg.GameData.TablesPath);
        var initial = Cfg.GameData.InitialClassRate > 0 ? Cfg.GameData.InitialClassRate : t.InitialRate;
        return new(t.GradeThresholds, t.ClassChangeInitialRate, initial, Zone);
    }
    /// <summary>[2026-11-22 drops] The game reported an online match that failed (a player disconnected or a load
    /// failed): the Client ends the room view and tells the matchmaker who dropped. Display only: nothing is saved and
    /// no stats change. Observers cannot break game requests.</summary>
    public event Action<FailedBattle>? FailedBattle;
    /// <summary>[2026-11-23 confirmed leaderboard] A card here finished an online match (result saved) or dropped out of
    /// one (SaveFailedBattleLogOn: "abandon"): the Client tells that match's matchmaker (POST /tag/result-claim), so the
    /// leaderboards count the match once every cab in it confirmed. Carries no card id, name or serial. Observers cannot
    /// break game requests.</summary>
    public event Action<ResultClaim>? ResultClaimed;
    /// <summary>[2026-11-22] Pre-battle reports (picked suit, peers' suits and RTT) for the Current room page.</summary>
    public PreBattleStore PreBattle { get; } = new();

    /// <summary>Same, plus the Host header the cab used, so an upload URL points back at the address it already reaches.</summary>
    public async Task<Response> HandleAsync(Request req, System.Net.IPAddress? remote, string? host, CancellationToken ct) =>
        await HandleAsync(req, remote, host, null, ct);

    /// <summary>Same, for a cab on the game port with this route (null = the main port).</summary>
    public async Task<Response> HandleAsync(Request req, System.Net.IPAddress? remote, string? host, string? route, CancellationToken ct)
    {
        Route.Value = string.IsNullOrWhiteSpace(route) ? null : route;
        UploadHost.Value = host is { Length: > 0 and <= 80 } && host.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or ':' or '-' or '[' or ']') ? host : null;
        return await HandleAsync(req, remote, ct);
    }

    /// <summary>Handles a request from the cab at <paramref name="remote"/> (used only for <see cref="CardSeenAt"/>).</summary>
    public async Task<Response> HandleAsync(Request req, System.Net.IPAddress? remote, CancellationToken ct)
    {
        RemoteAddress.Value = remote;
        return await HandleAsync(req, ct);
    }
    private void Raise(string kind) { try { Activity?.Invoke(kind); } catch { /* a listener must never break the game */ } }

    /// <summary>Public mode name for Discord / UI (class-solo, free, fes, …). Null when the result has no mode.</summary>
    private static string? OnlineModeKind(Request req)
    {
        if (req.SaveVsmOnResult is not { } s) return null;
        return s.Result?.OnlineMatchingMode switch
        {
            OnlineMatchingMode.OmmClass => Exvs2.CardServer.Core.Cards.ClassRank.IsTeam(s) ? "class-team" : "class-solo",
            OnlineMatchingMode.OmmFes => "fes",
            OnlineMatchingMode.OmmFree => s.ShuffleFlag ? "shuffle" : "free",
            OnlineMatchingMode.OmmPrivate => "private",
            _ => null,
        };
    }

    public GameService(CardStore cards, LoadedConfig lc, IRoomRegistry rooms, ILogger log, TimeProvider? time = null, CardPlayData? play = null)
    {
        _cards = cards; _lc = lc; _rooms = rooms; _log = log; _time = time ?? TimeProvider.System; _play = play;
        GameTables.Ensure(Cfg, _log);
    }

    private readonly CardPlayData? _play;

    private ServerConfig Cfg => _lc.Config;
    /// <summary>Matchmaking in use now: switched live by the Client (<see cref="LiveMatchmaking"/>), else the config.</summary>
    private MatchmakingConfig Mm
    {
        get
        {
            if (Offline.Value) return OfflineMm;   // [2026-12-06 integrity gate] this cab's files failed the check: it sees no online network at all
            var raw = RoutedMm() ?? (_rooms as LiveMatchmaking)?.Settings ?? Cfg.Matchmaking;
            if (GateMatchmaking is null) return raw;
            try { return GateMatchmaking(raw) ?? raw; } catch { return raw; }
        }
    }

    /// <summary>
    /// Optional filter on the matchmaking settings a cab gets at RegisterPcb (SRV_MATCH). Used to withhold the
    /// matchmaker URL when the server is invite-only and this Client has no key yet. Must not throw; a failure
    /// leaves the settings as they were.
    /// </summary>
    public Func<MatchmakingConfig, MatchmakingConfig?>? GateMatchmaking { get; set; }

    /// <summary>
    /// [2026-12-06 netcode active] Per cab, at RegisterPcb only: false = this cab gets no SRV_MATCH this boot (it plays offline but
    /// can't queue online), e.g. its game exe isn't the original or its netcode didn't turn on. Arguments are the request's PCB tag and
    /// the cab's address (never logged). Called only when a matchmaker would be handed out; may wait a few seconds for the cab's
    /// status. Must not throw; a failure lets the cab queue as before.
    /// </summary>
    public Func<string, System.Net.IPAddress?, bool>? CabOnlineGate { get; set; }

    /// <summary>
    /// [2026-12-06 integrity gate] Every RegisterPcb of a cabinet (never the LM), whether or not a matchmaker is set: true = this cab's game
    /// exe, hook DLL and bngrw.dll passed, false = it gets no matchmaker, no STUN and no room, friend or claim traffic from this process,
    /// so it looks like a cab with no online network (local play through the stand-in LM still works). The verdict is kept per PCB tag until
    /// the cab registers again. Arguments are the request's PCB tag and the cab's address (never logged). A throw counts as false.
    /// </summary>
    public Func<string, System.Net.IPAddress?, bool>? CabIntegrityBoot { get; set; }

    /// <summary>[2026-12-06 integrity gate] Any later request from a PCB tag with no boot verdict kept (the Client started after the cab
    /// did): true = treat this cab as offline. Must not throw.</summary>
    public Func<string, bool>? CabIntegrityBlocked { get; set; }

    /// <summary>
    /// Live cut for a cabinet that already registered: true = this request looks offline even if the cab booted online.
    /// Used when a ban starts while a cab is running. A cab that is not in the boot map is left to
    /// <see cref="CabIntegrityBlocked"/>. Must not throw. Clearing this does not change a boot verdict.
    /// </summary>
    public Func<string, bool>? CabLiveOffline { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _offlineCabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _lmPcbs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AsyncLocal<bool> Offline = new();
    /// <summary>What an integrity-blocked cab sees: no matchmaker, no STUN, no custom rooms.</summary>
    private static readonly MatchmakingConfig OfflineMm = new()
    {
        Label = "local", MatchUrl = "", TagUrl = "", StunHost = "off", SendMatchingTag = false,
    };

    private bool LiveOffline(string pcb)
    {
        if (CabLiveOffline is not { } f) return false;
        try { return f(pcb); } catch { return false; }
    }

    /// <summary>True when this request is the stand-in LM: known LM address, and the PCB is not a managed cab.
    /// Request PcbType is never enough on its own when the Client has wired <see cref="IsLmPeer"/>.</summary>
    public Func<string, System.Net.IPAddress?, bool>? IsLmPeer { get; set; }

    /// <summary>Ban hold or cab-offline for every PCB, including the LM. Must not throw.</summary>
    public Func<bool>? CabBanCut { get; set; }

    bool LmPeer(string pcb, PcbType type)
    {
        if (IsLmPeer is { } f)
        {
            try { return f(pcb, RemoteAddress.Value); } catch { return false; }
        }
        return type != PcbType.PcbCabinet;
    }

    bool BanCut()
    {
        if (CabBanCut is not { } f) return LiveOffline("");
        try { return f(); } catch { return true; }
    }

    private bool IsOfflineCab(string pcb)
    {
        if (LiveOffline(pcb) || BanCut()) return true;
        if (_lmPcbs.ContainsKey(pcb)) return false;
        if (_offlineCabs.TryGetValue(pcb, out var b)) return b;
        if (CabIntegrityBlocked is not { } f) return false;
        try { return f(pcb); } catch { return false; }
    }

    private bool RoomsConfigured => !Offline.Value && _rooms.Configured;

    /// <summary>
    /// Whether PreLoadCard attaches the card's selected custom room. This follows the Client's
    /// active matchmaking setting, not a cab's routed server. Extra game ports keep results and
    /// presence on their saved server, but custom rooms are looked up on the Client's active
    /// registry (<see cref="_rooms"/>).
    /// </summary>
    private bool AttachMatchingTag =>
        !Offline.Value && ((_rooms as LiveMatchmaking)?.Settings.SendMatchingTag ?? Cfg.Matchmaking.SendMatchingTag);

    /// <summary>[2026-11-20 split cabs] The matchmaking server of this request's game port (null = the Client's active one).
    /// Set by the Client: route = an extra game port's saved server (label or id).</summary>
    public Func<string, MatchmakingConfig?>? RouteMatchmaking { get; set; }
    /// <summary>[2026-11-21] Per-cab matchmaking from the cab's LAN / PCB IP, used when this request is not on an extra
    /// game port. Null = the Client's active server.</summary>
    public Func<System.Net.IPAddress?, MatchmakingConfig?>? CabMatchmaking { get; set; }
    /// <summary>A cab at this address just sent RegisterPcb, so a per-cab server choice can be pinned until the next boot.</summary>
    public event Action<System.Net.IPAddress?>? CabinetRegistered;
    private long _lastCabRegisteredTicks;
    /// <summary>[2026-12-14] When a cabinet (never an LM) last sent RegisterPcb to this card server, UTC; null = none since this card server
    /// started. The Client uses it to tell "the game never reached the Client" from "the LM never heard the cab".</summary>
    public DateTimeOffset? LastCabinetRegisteredAt
    {
        get { var t = Interlocked.Read(ref _lastCabRegisteredTicks); return t == 0 ? null : new DateTimeOffset(t, TimeSpan.Zero); }
    }
    private static readonly AsyncLocal<string?> Route = new();
    private MatchmakingConfig? RoutedMm()
    {
        if (Route.Value is { Length: > 0 } r && RouteMatchmaking is not null)
        {
            try { var m = RouteMatchmaking(r); if (m is not null) return m; } catch { }
        }
        if (CabMatchmaking is null) return null;
        try { return CabMatchmaking(RemoteAddress.Value); } catch { return null; }
    }
    /// <summary>[2026-11-20 split cabs] A card was put in at a cab on an extra game port (route), or on the main one (null).</summary>
    public event Action<long, string?>? CardSeenRoute;
    private DateTimeOffset Now => _time.GetUtcNow();
    private TimeSpan SessionTtl => TimeSpan.FromMinutes(Math.Max(1, Cfg.Cards.SessionMinutes));

    /// <summary>Coverage table. Anything not listed is <see cref="Coverage.Unsupported"/> and answered with ERR_REQUEST.</summary>
    public static readonly IReadOnlyDictionary<MethodType, Coverage> Table = new Dictionary<MethodType, Coverage>
    {
        [MethodType.MthdRegisterPcb] = Coverage.Implemented,
        [MethodType.MthdRegisterPcbAck] = Coverage.Implemented,
        [MethodType.MthdSaveInsideData] = Coverage.Implemented,
        [MethodType.MthdLoadGameData] = Coverage.Implemented,
        [MethodType.MthdLoadClassMatch] = Coverage.Implemented,
        [MethodType.MthdLoadRankMatch] = Coverage.Implemented,
        [MethodType.MthdPreLoadCard] = Coverage.Implemented,
        [MethodType.MthdRegisterCard] = Coverage.Implemented,
        [MethodType.MthdLoadCard] = Coverage.Implemented,
        [MethodType.MthdSaveVsmResult] = Coverage.Implemented,
        [MethodType.MthdSaveVsmOnResult] = Coverage.Implemented,
        [MethodType.MthdSaveVscResult] = Coverage.Implemented,
        [MethodType.MthdSaveVstResult] = Coverage.Implemented,
        [MethodType.MthdSaveVsmToResult] = Coverage.Implemented,
        [MethodType.MthdSavePracticeResult] = Coverage.Implemented,
        [MethodType.MthdSaveStageResult] = Coverage.Implemented,
        [MethodType.MthdSaveCharge] = Coverage.Implemented,
        [MethodType.MthdSaveMedal] = Coverage.Stub,
        [MethodType.MthdSaveBattleLog] = Coverage.Stub,
        [MethodType.MthdSaveBattleLogOn] = Coverage.Stub,
        [MethodType.MthdSaveUserPlayResearchData] = Coverage.Implemented,
        [MethodType.MthdSaveResultCapture] = Coverage.Implemented,
        [MethodType.MthdSaveFailedBattleLogOn] = Coverage.Partial,
        [MethodType.MthdCheckCommunication] = Coverage.Implemented,
        [MethodType.MthdUsePCoinTicket] = Coverage.Stub,
        [MethodType.MthdRegisterOption] = Coverage.Implemented,
        [MethodType.MthdLoadSpotInfo] = Coverage.Implemented,
        [MethodType.MthdLoadRanking] = Coverage.Stub,
        [MethodType.MthdCheckTelop] = Coverage.Implemented,
        [MethodType.MthdLoadTelop] = Coverage.Implemented,
        [MethodType.MthdCheckMovieRelease] = Coverage.Stub,
        [MethodType.MthdLoadSpotUrl] = Coverage.Stub,
        [MethodType.MthdLoadReplayCard] = Coverage.Stub,
        [MethodType.MthdPreSaveReplay] = Coverage.Implemented,
        [MethodType.MthdLoadMeetingCard] = Coverage.Stub,
        [MethodType.MthdSaveTournamentResult] = Coverage.Stub,
        [MethodType.MthdLoadBlackList] = Coverage.Implemented,
        [MethodType.MthdStartTournament] = Coverage.Stub,
        [MethodType.MthdLoadRoom] = Coverage.Implemented,
        [MethodType.MthdRegisterRoom] = Coverage.Implemented,
        [MethodType.MthdPing] = Coverage.Implemented,
        [MethodType.MthdCheckTime] = Coverage.Implemented,
        [MethodType.MthdSaveLog] = Coverage.Implemented,
        [MethodType.MthdCheckResourceData] = Coverage.Implemented,
    };

    public async Task<Response> HandleAsync(Request req, CancellationToken ct)
    {
        var resp = new Response { Type = req.Type, RequestId = req.HasRequestId ? req.RequestId : "", Error = Error.Success };
        var pcb = Redact.Serial(req.PcbSerial);
        Offline.Value = req.Type != MethodType.MthdRegisterPcb && IsOfflineCab(pcb);   // RegisterPcb decides afresh below
        try
        {
            switch (req.Type)
            {
                case MethodType.MthdRegisterPcb: RegisterPcb(req, resp, pcb); break;
                case MethodType.MthdRegisterPcbAck: resp.RegisterPcbAck = new(); break;
                case MethodType.MthdSaveInsideData: resp.SaveInsideData = new(); _cards.TouchCabinet(pcb, (int)(req.SaveInsideData?.PcbType ?? PcbType.PcbCabinet), false); break;
                case MethodType.MthdLoadGameData: resp.LoadGameData = LoadGameData(); CardNote(pcb, CardEventKind.Loaded); break;
                case MethodType.MthdLoadClassMatch: resp.LoadClassMatch = GameTables.ClassMatch(Cfg, Now, Zone, _log); break;
                case MethodType.MthdLoadRankMatch: resp.LoadRankMatch = GameTables.RankMatch(Now, Zone, Cfg.GameData.TablesPath, _log); break;
                case MethodType.MthdPreLoadCard: await PreLoadCard(req, resp, pcb, ct); break;
                case MethodType.MthdRegisterCard: RegisterCard(req, resp, pcb); break;
                case MethodType.MthdLoadCard: LoadCard(req, resp); Raise("card_in"); break;
                case MethodType.MthdSaveVsmResult: SaveVsm(req, resp); Raise("local_result"); break;
                case MethodType.MthdSaveVsmOnResult: if (SaveVsmOn(req, resp)) { Raise("online_result"); if (OnlineModeKind(req) is { } om) Raise("mode:" + om); } break;
                case MethodType.MthdSaveVscResult: SaveVsc(req, resp); Raise("cpu_result"); break;
                case MethodType.MthdSaveVstResult: SaveVst(req, resp); Raise("training_result"); break;
                case MethodType.MthdSaveVsmToResult: SaveVsmTo(req, resp); Raise("tournament_result"); break;
                case MethodType.MthdSavePracticeResult: SavePractice(req, resp); Raise("practice_result"); break;
                case MethodType.MthdSaveStageResult: SaveStage(req, resp); Raise("stage_result"); break;
                case MethodType.MthdSaveTournamentResult: Ledger(req.SaveTournamentResult, "tournament"); resp.SaveTournamentResult = new(); break;
                case MethodType.MthdSaveCharge: SaveCharge(req, resp, pcb); break;
                case MethodType.MthdSaveMedal: resp.SaveMedal = new(); break;
                case MethodType.MthdSaveBattleLog: resp.SaveBattleLog = new(); break;
                case MethodType.MthdSaveBattleLogOn: resp.SaveBattleLogOn = new(); break;
                case MethodType.MthdSaveUserPlayResearchData: SaveResearch(req, resp); break;
                case MethodType.MthdSaveResultCapture: SaveResultCapture(req, resp); break;
                case MethodType.MthdSaveFailedBattleLogOn: NoteFailedBattle(req); resp.SaveFailedBattleLogOn = new(); break;
                case MethodType.MthdCheckCommunication: NotePreBattle(req); resp.CheckCommunication = new(); break;
                case MethodType.MthdUsePCoinTicket: resp.UsePCoinTicket = new(); break;
                case MethodType.MthdRegisterOption: RegisterOption(req, resp); break;
                case MethodType.MthdLoadSpotInfo: resp.LoadSpotInfo = SpotInfo(); break;
                case MethodType.MthdLoadRanking: resp.LoadRanking = new(); break;
                case MethodType.MthdCheckTelop: resp.CheckTelop = new(); break;
                case MethodType.MthdLoadTelop: resp.LoadTelop = new Rsp.LoadTelop { TelopData = "" }; break;
                case MethodType.MthdCheckMovieRelease: resp.CheckMovieRelease = new(); break;
                case MethodType.MthdLoadSpotUrl: resp.LoadSpotUrl = new(); break;
                case MethodType.MthdLoadReplayCard: resp.LoadReplayCard = new(); break;
                case MethodType.MthdPreSaveReplay: PreSaveReplay(req, resp); break;
                case MethodType.MthdLoadMeetingCard: resp.LoadMeetingCard = new(); break;
                case MethodType.MthdLoadBlackList: resp.LoadBlackList = GameTables.BlackList(Cfg.GameData, _log); break;
                case MethodType.MthdStartTournament: resp.StartTournament = new(); break;
                case MethodType.MthdLoadRoom: await LoadRoom(req, resp, pcb, ct); break;
                case MethodType.MthdRegisterRoom: await RegisterRoom(req, resp, ct); break;
                case MethodType.MthdPing: Ping(req, resp); break;
                case MethodType.MthdCheckTime: resp.CheckTime = new Rsp.CheckTime { At = (ulong)Now.ToUnixTimeSeconds() }; break;
                case MethodType.MthdSaveLog: resp.SaveLog = new Rsp.SaveLog { LoadGameDataVer = GameTables.Version(Cfg.GameData) }; break;
                case MethodType.MthdCheckResourceData: resp.CheckResourceData = new(); break;
                default:
                    resp.Error = Error.ErrRequest;
                    resp.ErrorMsg = "unsupported request";
                    break;
            }
        }
        catch (GameRequestException ex)
        {
            resp = new Response { Type = req.Type, RequestId = resp.RequestId, Error = ex.Error, ErrorMsg = ex.Message };
        }
        catch (Exception ex) when (CardStore.IsRetryable(ex))
        {
            // [2026-12-07] the card kept changing (or the database stayed busy) through every retry: a plain server error
            // the cab can retry, never an HTTP 500. Nothing was saved, so a resend still counts once.
            _log.LogWarning("{Type}: card busy after retries ({Why})", req.Type, ex.GetType().Name);
            resp = new Response { Type = req.Type, RequestId = resp.RequestId, Error = Error.ErrServer, ErrorMsg = "card busy, try again" };
        }
        _partial.Once(req.Type, _log);
        var response = ProtoRequired.Fill(resp);
        try { _postMatchDiagnostics.Observe(req, response, req.PcbSerial, Now, _log); }
        catch (Exception) { /* Optional observations must not break game requests, including when a logger fails. */ }
        try { LogBootSchedule(response); }
        catch (Exception) { /* Optional diagnostics must not fail the game; the logger itself may be unavailable. */ }
        return response;
    }

    private readonly PostMatchDiagnostics _postMatchDiagnostics = new();

    private void LogBootSchedule(Response response)
    {
        if (response.Error != Error.Success || response.Type is not (MethodType.MthdLoadGameData or MethodType.MthdCheckTime)) return;
        var now = Now;
        var zone = Zone;
        var utc = now.ToString("O", CultureInfo.InvariantCulture);
        var local = TimeZoneInfo.ConvertTime(now, zone).ToString("O", CultureInfo.InvariantCulture);
        if (response.Type == MethodType.MthdLoadGameData)
        {
            var data = response.LoadGameData;
            var fes = data?.FesSetting;
            _log.LogInformation(
                "Generated LoadGameData event schedule (not receipt): generatedUtc={GeneratedUtc} timeZone={TimeZone} localTime={LocalTime} version={LoadGameDataVersion} fesPresent={FesPresent} ruleType={RuleType} startDate={StartDate} endDate={EndDate} playableStartDate={PlayableStartDate} playableEndDate={PlayableEndDate}",
                utc, zone.Id, local, data?.LoadGameDataVer, fes is not null, fes?.RuleType,
                fes?.StartDate, fes?.EndDate, fes?.PlayableStartDate, fes?.PlayableEndDate);
        }
        else
            _log.LogInformation(
                "Generated CheckTime response (not receipt): generatedUtc={GeneratedUtc} timeZone={TimeZone} localTime={LocalTime} at={CheckTimeAt}",
                utc, zone.Id, local, response.CheckTime?.At);
    }

    // ------------------------------------------------------------------ boot

    private void RegisterPcb(Request req, Response resp, string pcb)
    {
        var type = req.RegisterPcb?.PcbType ?? PcbType.PcbCabinet;
        var lm = LmPeer(pcb, type);
        _cards.TouchCabinet(pcb, (int)type, boot: true);
        CardNote(pcb, CardEventKind.Registered);
        if (!lm) Interlocked.Exchange(ref _lastCabRegisteredTicks, Now.UtcTicks);
        try { CabinetRegistered?.Invoke(RemoteAddress.Value); } catch { /* a listener must never break the game */ }
        // [2026-11-24] boot flags as the previous card server sent them (docs/CONFIG.md gameData.sramClear ...)
        var boot = Cfg.GameData;
        var r = new Rsp.RegisterPcb
        {
            SramClear = boot.SramClear, NextMaintenanceStartAt = boot.NextMaintenanceStartAt, NextMaintenanceEndAt = boot.NextMaintenanceEndAt,
            Ipv4Flag = boot.Ipv4Flag,
        };
        // Integrity and netcode gates stay on cabinets. Ban hold and cab-offline apply to every PCB, including the LM.
        var cutOff = lm ? BanCut() || LiveOffline(pcb) : false;
        if (!lm && CabIntegrityBoot is { } integrity)
        {
            try { cutOff = !integrity(pcb, RemoteAddress.Value); } catch { cutOff = true; }
        }
        else if (!lm) cutOff = BanCut() || LiveOffline(pcb);
        if (!lm) { _offlineCabs[pcb] = cutOff; _lmPcbs.TryRemove(pcb, out _); }
        else _lmPcbs[pcb] = 1;
        Offline.Value = cutOff;
        var mm = Mm;
        var held = cutOff;   // held offline by a gate: this boot reaches no server
        if (!string.IsNullOrWhiteSpace(mm.MatchUrl) && !lm && CabOnlineGate is { } gate)   // cabs only, never the LM
        {
            var allow = true;
            try { allow = gate(pcb, RemoteAddress.Value); } catch { }
            if (!allow)
            {
                held = true;
                mm = new MatchmakingConfig
                {
                    Label = mm.Label, MatchUrl = "", TagUrl = mm.TagUrl, TagSecretFile = mm.TagSecretFile,
                    StunHost = mm.StunHost, StunPort = mm.StunPort, SendMatchingTag = mm.SendMatchingTag, TimeoutMs = mm.TimeoutMs,
                };
            }
        }
        if (!string.IsNullOrWhiteSpace(mm.MatchUrl))
        {
            // The cab uses this URI verbatim as the MMS URL; the port field is informational.
            var port = Uri.TryCreate(mm.MatchUrl, UriKind.Absolute, out var u) ? (uint)u.Port : 0;
            r.ServerInfo.Add(new Rsp.RegisterPcb.Types.ServerInfo { ServerType = ServerType.SrvMatch, Uri = mm.MatchUrl, Port = port });
        }
        // SRV_STUN is required for online play: without it the cab never runs its NAT check and never sends EntryMatching.
        // [2026-11-25 server package] a matchmaker reached on a private address (a server on this LAN) with no StunHost set
        // here: use the STUN it advertises outside its NAT, so the cabs learn their public address (docs/SERVER-PACKAGE.md 9.3)
        if (Exvs2.CardServer.Core.Matchmaking.AdvertisedStun.CabStun(mm) is { } cabStun)
            r.ServerInfo.Add(new Rsp.RegisterPcb.Types.ServerInfo { ServerType = ServerType.SrvStun, Uri = cabStun.Host, Port = (uint)cabStun.Port });
        resp.RegisterPcb = r;
        if (!lm)
            try { CabinetMatchmakingRegistered?.Invoke(pcb, RemoteAddress.Value, r.ServerInfo.FirstOrDefault(s => s.ServerType == ServerType.SrvMatch)?.Uri, held); }
            catch (Exception ex) { _log.LogWarning("cab presence boot notification failed ({Why})", ex.GetType().Name); }
        _log.LogInformation("cabinet registered {Pcb} type={Type} matchmaker={Label}", pcb, type.ToString(), cutOff ? "none (held offline)" : mm.Label);
    }

    private void NoteFailedBattle(Request req)
    {
        if (req.SaveFailedBattleLogOn is not { } f || f.PilotId == 0 || f.RoomId == 0 || f.RoomId > uint.MaxValue) return;
        var blamed = f.Pilots.Where(p => p.MyFaultFlag && p.PilotId != 0).Select(p => p.PilotId).Distinct().ToList();
        _log.LogInformation("online match failed: the game reported a drop (own fault={Own}, others at fault={Others})", f.MyFaultFlag, blamed.Count(p => p != f.PilotId));
        try { FailedBattle?.Invoke(new FailedBattle(f.PilotId, (uint)f.RoomId, f.MyFaultFlag, blamed, Now)); } catch { /* a listener must never break the game */ }
        // the game saved no win or loss for this card: it confirms the match as "abandon" (agrees with any result)
        Claim(f.PilotId, (uint)f.RoomId, ResultClaim.Abandon, null, Array.Empty<uint>());
    }

    /// <summary>[2026-11-23 confirmed leaderboard] Hand a result claim to the Client (see <see cref="ResultClaimed"/>).</summary>
    private void Claim(uint pilotId, uint roomId, string outcome, string? hash, IReadOnlyList<uint> seen, string? lbKey = null, string? board = null, uint? partner = null)
    {
        if (pilotId == 0 || roomId == 0 || ResultClaimed is null) return;
        try { ResultClaimed.Invoke(new ResultClaim(Mm.MatchUrl, pilotId, roomId, outcome, hash, seen, Now, board is null ? null : lbKey, lbKey is null ? null : board, partner)); }
        catch { /* a listener must never break the game */ }
    }

    // [2026-11-22] The picked suit and the game's pre-battle RTT per peer, before the result arrives (Current room).
    private void NotePreBattle(Request req)
    {
        if (req.CheckCommunication is not { } c) return;
        try
        {
            PreBattle.Note(new PreBattleStore.Report(Now, c.PilotId, c.SkillPointMobileSuitId, c.ClassId, c.LevelId,
                c.Players.Select(p => new PreBattleStore.Peer(p.PilotId, p.PcbSerial ?? "", p.SkillPointMobileSuitId, p.Rtt, p.ClassId, p.LevelId)).ToList(),
                c.HasUdpHpResult ? (int)c.UdpHpResult : -1,
                c.StunResult is { HasNatMappingType: true } sm ? (int)sm.NatMappingType : -1,
                c.StunResult is { HasNatFilteringType: true } sf ? (int)sf.NatFilteringType : -1)
                { FoundPlayer = c.HasFoundPlayerFlag ? c.FoundPlayerFlag : null });
            // [2026-12-13 ping limit] the game's own pre-battle verdict as a word (no addresses, no ids)
            var worst = c.Players.Where(p => p.Rtt is > 0 and < 5000).Select(p => p.Rtt).DefaultIfEmpty(0u).Max();
            _log.LogInformation("pre-battle check: {Result} (nat {Mapping}/{Filtering}, {Peers} peers, worst ping {Worst} ms, limit {Limit} ms)",
                PreBattleStore.HpWord(c.HasUdpHpResult ? (int)c.UdpHpResult : -1),
                PreBattleStore.NatWord(c.StunResult is { HasNatMappingType: true } m2 ? (int)m2.NatMappingType : -1),
                PreBattleStore.NatWord(c.StunResult is { HasNatFilteringType: true } f2 ? (int)f2.NatFilteringType : -1),
                c.Players.Count, worst, PingLimitMs);
        }
        catch (Exception) { }
    }

    /// <summary>[2026-12-13 ping limit] The game's pre-battle ping limit in effect (gameData.blacklistThresholdRtt, else 300 ms).</summary>
    public uint PingLimitMs => PreBattleStore.PingLimit(Cfg.GameData.BlacklistThresholdRtt);

    private Rsp.LoadGameData LoadGameData()
    {
        var d = GameTables.GameData(Cfg, Now, Zone, _log);
        // [2026-12-17] The game drops a battle navigator whose id is not in this boot list and uses the default
        // one instead, so the player neither sees nor hears the navigator they picked. Add the ids their cards
        // actually use. A list that already has the id is left as it is.
        var have = new HashSet<uint>(d.ReleaseGuestNavId);
        foreach (var id in _cards.GuestNavigatorIds())
            if (id <= 999 && have.Add(id)) d.ReleaseGuestNavId.Add(id);
        return d;
    }

    private (string Id, TimeZoneInfo Tz)? _zone;
    private TimeZoneInfo Zone
    {
        get
        {
            var id = Cfg.TimeZone;
            if (_zone is { } z && z.Id == id) return z.Tz;
            var tz = EventSchedule.Zone(id);
            _zone = (id, tz);
            return tz;
        }
    }

    private Rsp.LoadSpotInfo SpotInfo()
    {
        var s = new Rsp.LoadSpotInfo();
        if (Cfg.GameData.SpotTitle.Length > 0) s.SinfoTitle = Cfg.GameData.SpotTitle;
        if (Cfg.GameData.SpotText.Length > 0) s.SinfoText = Cfg.GameData.SpotText;
        return s;
    }

    private void Ping(Request req, Response resp)
    {
        var now = Now;
        // Answer in the same unit the cab used (seconds or milliseconds).
        ulong at = req.Ping is { RequestAt: > 100_000_000_000UL } ? (ulong)now.ToUnixTimeMilliseconds() : (ulong)now.ToUnixTimeSeconds();
        resp.Ping = new Rsp.Ping { ResponseAt = at, GameServer = true, AcidServer = true, MatchmakingServer = !string.IsNullOrEmpty(Mm.MatchUrl) };
    }

    // ------------------------------------------------------------------ cards

    /// <summary>
    /// [2026-12-05] The card the cab sent, the way the upstream card server reads it: whatever access code and chip id came, with
    /// no strict is_card check (a cab that sends them without the flag still works). If only one of the two arrived, that one stands
    /// in for both so the card still has a steady identity. Null only when the cab sent neither: there is truly nothing to use.
    /// </summary>
    internal static CardKeys? KeysFrom(string? accessCode, string? chipId)
    {
        var ac = CardKeys.Normalize(accessCode);
        var chip = CardKeys.Normalize(chipId);
        if (ac.Length == 0 && chip.Length == 0) return null;
        if (ac.Length == 0) ac = chip;
        if (chip.Length == 0) chip = ac;
        return CardKeys.Derive(ac, chip);
    }

    /// <summary>
    /// Client-owned card when override is on for this PCB; otherwise the values the cab sent. Never throws for a missing card:
    /// returns null when there is nothing to use, so the caller can refuse with a proper card error the game can show.
    /// </summary>
    private CardKeys? KeysFor(string pcb, bool isCard, string? accessCode, string? chipId, out string? notedAccess)
    {
        try
        {
            if (ClientCardForPcb?.Invoke(pcb) is { } o)
            {
                notedAccess = o.AccessCode;
                return o.Keys;
            }
        }
        catch (Exception ex) { _log.LogWarning("client card override failed {Pcb}: {Why}", pcb, ex.GetType().Name); }
        bool missing;
        try { missing = ClientCardMissingForPcb?.Invoke(pcb) ?? false; } catch { missing = true; }
        if (missing)
        {
            CardNote(pcb, CardEventKind.ClientCardMissing);
            _log.LogWarning("client card is on for {Pcb} but its card file is missing; refusing the folder card", pcb);
            notedAccess = null;
            return null;
        }
        notedAccess = string.IsNullOrWhiteSpace(accessCode) ? chipId : accessCode;
        return KeysFrom(accessCode, chipId);
    }

    private async Task PreLoadCard(Request req, Response resp, string pcb, CancellationToken ct)
    {
        var p = req.PreLoadCard ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        CardNote(pcb, CardEventKind.Requested);
        var keys = KeysFor(pcb, p.IsCard, p.AccessCode, p.ChipId, out var notedAccess);
        var r = new Rsp.PreLoadCard { AcidError = AcidError.AcidSuccess };
        if (keys is null)
        {
            // Nothing to use: not the Client card and no card values from the cab. Say so in a way the game can show,
            // instead of failing the whole request.
            r.SessionId = "";
            r.AcidError = AcidError.AcidNoUse;
            resp.PreLoadCard = r;
            bool clientMissing = false;
            try { clientMissing = ClientCardMissingForPcb?.Invoke(pcb) ?? false; } catch { clientMissing = true; }
            if (!clientMissing) CardNote(pcb, CardEventKind.NoCardData);
            _log.LogWarning("card request from {Pcb} had no card data (is_card={IsCard}); answered with a card error", pcb, p.IsCard);
            return;
        }
        var card = _cards.FindByUid(keys.Uid);
        if (card is null)
        {
            if (!Cfg.Cards.AllowRegistration)
            {
                r.SessionId = "";
                r.AcidError = AcidError.AcidForbidden;
                resp.PreLoadCard = r;
                CardNote(pcb, CardEventKind.RefusedClosed);
                _log.LogInformation("card login refused (registration closed) {Pcb} card={Card}", pcb, keys.Hint);
                return;
            }
            // [2026-12-05] A repeat read of the same new card on this cab (a retry or a second tap) keeps the session the create-card
            // screen is waiting on. Any other session on this cab is over: a card read means the cab is between players.
            if (_cards.FindPendingSession(pcb, keys.Key) is { } kept)
            {
                _cards.EndSessionsByPcbExcept(pcb, kept.SessionId);
                _cards.ExtendSession(kept.SessionId, SessionTtl);
                r.SessionId = kept.SessionId;
            }
            else
            {
                _cards.EndSessionsByPcb(pcb);
                r.SessionId = _cards.OpenSession(null, keys.Key, pcb, SessionTtl);
            }
            r.IsNewCard = true;
            resp.PreLoadCard = r;
            CardNote(pcb, CardEventKind.Accepted);
            _log.LogInformation("new card seen {Pcb} card={Card}", pcb, keys.Hint);
            return;
        }

        var holder = _cards.ActiveCabinet(card.CardId);
        if (holder is not null && holder != pcb)
        {
            // Two running cabs must not load the same card. If the holder is gone, its session should already
            // have been ended (cab exit / Client start / Unlock).
            _log.LogWarning("card {Card} refused on {Pcb}; already in use on {Other}", keys.Hint, pcb, holder);
            r.AcidError = AcidError.AcidForbidden;
            resp.PreLoadCard = r;
            CardNote(pcb, CardEventKind.RefusedInUse);
            return;
        }
        // [2026-12-05] a new card read means this cab is between players (cards can change while it runs, like a real cab):
        // the previous card on this cab is done, so its session ends here, never mid-game
        _cards.EndSessionsByPcb(pcb);
        _cards.EndSessions(card.CardId);
        await SyncTeamsForCardRead(card, ct);
        try { _cards.NoteAccessCode(card.CardId, notedAccess); }   // access-code-only web sign-in; the code itself isn't stored
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { _log.LogWarning("access index not updated: {Why}", ex.GetType().Name); }
        r.SessionId = _cards.OpenSession(card.CardId, null, pcb, SessionTtl);
        r.IsNewCard = false;
        r.AmId = card.PilotId;
        r.LoadPlayer = card.Profile.Clone();
        r.User = card.User.Clone();
        // [2026-12-21 bgm cap] at most 8 BGM tracks per favorite suit, no 0 (the saved card keeps its list)
        BgmReply.SanitizePreLoad(r.User);
        CardDefaults.Normalize(r.LoadPlayer, r.User, null);
        ResultApplier.SyncFavoriteUseCounts(card, r.User);
        // [2026-12-08 ranks-badges] a top-class card's place on the matchmaker's leaderboard (the user chose the matchmaker's
        // position over this server's own count); no matchmaker or no answer = no position
        await TopClassPosition(card, r.LoadPlayer, ct);
        if (AttachMatchingTag && await SelectedRoom(card, ct) is { } room)
            r.MatchingTag = MatchingTag(room);
        if (Offline.Value)
        {
            // [2026-12-07 integrity gate] a cab cut off from online play gets a card reply without the VS. Mobile data (user, matching_tag), so
            // the game greys out every online mode and leaves only Local Match. Only the reply changes: the saved card keeps all of it.
            r.User = null;
            r.MatchingTag = null;
        }
        resp.PreLoadCard = r;
        CardNote(pcb, CardEventKind.Accepted);
        _log.LogInformation("card login {Pcb} card={Card} pilot={Pilot} room={Room}", pcb, keys.Hint, card.PilotId, r.MatchingTag?.Id ?? 0);
        NoteSignedIn(pcb, keys.Uid);
    }

    /// <summary>[2026-12-08 ranks-badges] Where to ask for leaderboard positions. Null = no position is ever sent.</summary>
    public Matchmaking.BoardPositions? Positions { get; set; }
    /// <summary>[2026-12-08 ranks-badges] The tag secret for a matchmaker (by its settings), when the Client keeps one per saved
    /// server. Null = the live tag secret file.</summary>
    public Func<MatchmakingConfig, string?>? TagSecretFor { get; set; }

    /// <summary>
    /// [2026-12-08 ranks-badges] Top-class (class 4) point rank on the card reply: the card's place on the class solo / class
    /// team leaderboard of the matchmaker this cab uses. Only a side where the card is top class gets a place, and only up to
    /// <see cref="CardStore.TopRankLimit"/>, like Server-Infinite 1.13.3. No matchmaker connected, or no answer: 0 (no
    /// position), and the card still loads. Only the reply changes; the saved card is not touched.
    /// </summary>
    private async Task TopClassPosition(CardRecord card, Rsp.PreLoadCard.Types.LoadPlayer lp, CancellationToken ct)
    {
        lp.TopPointRankSolo = 0;
        lp.TopPointRankTeam = 0;
        var soloTop = lp.ClassIdSolo == CardStore.TopClass;
        var teamTop = lp.ClassIdTeam == CardStore.TopClass;
        if (Positions is not { } pos || (!soloTop && !teamTop)) return;
        try
        {
            var mm = Mm;
            string? secret = null;
            if (TagSecretFor is { } f) { try { secret = f(mm); } catch { secret = null; } }
            secret ??= ConfigLoader.TagSecret(_lc);
            var got = await pos.Get(mm, secret, _cards.LeaderboardKeyOf(card), ct);
            if (got is null) return;
            static uint Place(uint rank) => rank is > 0 and <= CardStore.TopRankLimit ? rank : 0;
            if (soloTop) lp.TopPointRankSolo = Place(got.Solo.Rank);
            if (teamTop) lp.TopPointRankTeam = Place(got.Team.Rank);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug("leaderboard position not read: {Why}", ex.GetType().Name);
        }
    }

    /// <summary>Why a RegisterCard was refused (internal log only; the game always gets the same "unknown session" error).</summary>
    internal enum RegisterRefusal { None, EmptySessionId, NotFound, NoCardValues, KeyMismatch }

    internal static RegisterRefusal ClassifyRegister(string? sessionId, SessionInfo? s, CardKeys? keys)
    {
        if (s is null) return string.IsNullOrWhiteSpace(sessionId) ? RegisterRefusal.EmptySessionId : RegisterRefusal.NotFound;
        if (keys is null) return RegisterRefusal.NoCardValues;
        if (s.PendingKey is { } pk && !pk.AsSpan().SequenceEqual(keys.Key)) return RegisterRefusal.KeyMismatch;
        return RegisterRefusal.None;
    }

    private static string RefusalText(RegisterRefusal r) => r switch
    {
        RegisterRefusal.EmptySessionId => "the cab sent an empty session id",
        RegisterRefusal.NotFound => "no open session has the id the cab sent (ended, expired or never opened)",
        RegisterRefusal.NoCardValues => "the cab sent no card values and the session has none",
        RegisterRefusal.KeyMismatch => "the card the cab sent is not the card the session was opened for",
        _ => "refused",
    };

    /// <summary>
    /// [2026-12-07] The Client sets this so a card the player already named there (a card that isn't on this card server yet) is
    /// registered under that name, not "PILOT", when the game registers it. Gets the card's uid; null = the default name.
    /// </summary>
    public Func<string, string?>? NewCardNameFor { get; set; }

    private string? NewCardName(string uid)
    {
        try
        {
            var n = NewCardNameFor?.Invoke(uid);
            return n is not null && PlayerNames.TryClean(n, out var clean, out _) ? clean : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException) { return null; }
    }

    private void RegisterCard(Request req, Response resp, string pcb)
    {
        var p = req.RegisterCard ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var keys = KeysFor(pcb, p.IsCard, p.AccessCode, p.ChipId, out var notedAccess);
        var found = _cards.GetSession(p.SessionId);
        // A cab that sends no card values on this step still finishes the card the session opened.
        if (keys is null && found?.PendingKey is { Length: 32 } sk) keys = CardKeys.FromKey(sk);
        // [2026-12-05] If the id the game sent doesn't match an open session, this cab's own pending session for this same card
        // (same cab, same card key) is the one it means. Only a card whose values the cab just proved can finish that way.
        var viaCab = false;
        if (found is null && keys is not null && _cards.FindPendingSession(pcb, keys.Key) is { } own) { found = own; viaCab = true; }
        var refusal = ClassifyRegister(p.SessionId, found, keys);
        if (refusal != RegisterRefusal.None)
        {
            // Lengths and yes/no only: never an id, card value or key.
            _log.LogWarning("card registration refused on {Pcb}: {Reason} (session id length {IdLen}, access code length {AcLen}, chip id length {ChipLen}, is_card={IsCard}, cab has a pending card={Pending})",
                pcb, RefusalText(refusal), (p.SessionId ?? "").Trim().Length, (p.AccessCode ?? "").Trim().Length, (p.ChipId ?? "").Trim().Length, p.IsCard, _cards.HasPendingSession(pcb));
            throw new GameRequestException(Error.ErrRequest, "unknown session");
        }
        if (viaCab) _log.LogInformation("card registration on {Pcb} used the cab's pending session (the session id sent did not match, length {IdLen})", pcb, (p.SessionId ?? "").Trim().Length);
        var s = found!; var k = keys!;
        if (!Cfg.Cards.AllowRegistration) throw new GameRequestException(Error.ErrServiceSuspend, "registration closed");
        var (card, created) = _cards.Create(k, Cfg, playerName: NewCardName(k.Uid));
        _cards.BindSession(s.SessionId, card.CardId, SessionTtl);
        try { _cards.NoteAccessCode(card.CardId, notedAccess); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { _log.LogWarning("access index not updated: {Why}", ex.GetType().Name); }
        if (created) _cards.Audit("cab:" + pcb, "card.register", card.CardId, "registered on a cabinet");
        resp.RegisterCard = new Rsp.RegisterCard
        {
            SessionId = s.SessionId, PilotId = card.PilotId, IsRegistered = true, AcidError = AcidError.AcidSuccess,
        };
        _log.LogInformation("card registered {Pcb} card={Card} pilot={Pilot} new={New}", pcb, k.Hint, card.PilotId, created);
        NoteSignedIn(pcb, k.Uid);
    }

    /// <summary>
    /// [2026-11-19] The game asks before uploading a replay. Status 1 = upload to the URL, 2 = rejected (already stored),
    /// 0 = not saved (uploads off, no address, unknown pilot). The URL holds a one-time token, never ids.
    /// </summary>
    private void PreSaveReplay(Request req, Response resp)
    {
        var p = req.PreSaveReplay ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        resp.PreSaveReplay = new Rsp.PreSaveReplay { Url = "", Status = 0 };
        if (Uploads is not { Enabled: true } up || UploadHost.Value is not { } host) return;
        if (p.ReplaySize > CabUploads.MaxReplay) return;
        long cardId = 0;
        if (p.MobileUserId != 0)
        {
            if (_cards.FindByPilot(p.MobileUserId) is not { } card) return;
            cardId = card.CardId;
        }
        if (up.HasReplay(cardId, p.PlayedAt)) { resp.PreSaveReplay.Status = 2; return; }
        var meta = new { stageId = p.StageId, matchingMode = p.MatchingMode, teamType = p.TeamType, size = p.ReplaySize,
            pilots = p.Pilots.Select(x => new { name = x.PlayerName, suitId = x.MstMobileSuitId }).ToList() };
        if (up.Grant(CabUploads.Replays, cardId, p.PlayedAt, 0, meta) is not { } token) return;
        resp.PreSaveReplay.Url = $"http://{host}/upload/{CabUploads.Replays}/{token}";
        resp.PreSaveReplay.Status = 1;
        _log.LogInformation("replay upload offered card={Card} bytes={Bytes}", cardId == 0 ? "lm" : "card", p.ReplaySize);
    }

    /// <summary>[2026-11-19] Result screenshot: one upload URL for the signed-in card (session and pilot must match).</summary>
    /// <summary>
    /// [2026-11-25] End-of-play charge: acknowledge each item and close this cab's card session so a later swipe
    /// (including on another cab) is not blocked as "card in use". Same-cab re-swipe already cleared the lock in
    /// PreLoadCard; this covers ending the play. Sessions also expire after the configured session minutes (default 30) without a request that carries them (each one renews it).
    /// The game can still show "card in use" from its own local lock after an abnormal end; a test reset or relaunch clears that.
    /// </summary>
    private void SaveCharge(Request req, Response resp, string pcb)
    {
        var p = req.SaveCharge ?? new();
        resp.SaveCharge = new();
        foreach (var _ in p.ChargeData)
            resp.SaveCharge.SaveChargeResult.Add(new Rsp.SaveCharge.Types.SaveChargeResult { Hc2Error = Rsp.SaveCharge.Types.SaveChargeResult.Types.Hc2Error.Hc2Success });
        IReadOnlyList<long> ended = Array.Empty<long>();
        if (CardSessionsEnded is not null)
            try { ended = _cards.OpenSessions().Where(x => x.Pcb == pcb).Select(x => x.CardId).OfType<long>().Distinct().ToList(); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            { _log.LogWarning("Card-out observer metadata unavailable ({ErrorType})", ex.GetType().Name); }
        // [2026-12-13 badge after charge] remember which card each ended session belonged to, so the play report
        // (SaveUserPlayResearchData) the cab sends right after the charge can still save the badge
        var n = _cards.EndSessionsByPcbRemembering(pcb, CardStore.EndedSessionGrace);
        if (n > 0 && ended.Count > 0)
            try { CardSessionsEnded?.Invoke(ended); }
            catch (Exception ex) { _log.LogWarning("Card-out observer failed ({ErrorType})", ex.GetType().Name); }
        _log.LogInformation("charge saved sessionsEnded={N} items={Items}", n, p.ChargeData.Count);
    }

    private void SaveResultCapture(Request req, Response resp)
    {
        var r = req.SaveResultCapture ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        resp.SaveResultCapture = new();
        if (Uploads is not { Enabled: true } up || UploadHost.Value is not { } host) return;
        var s = _cards.GetSession(r.SessionId);
        if (s?.CardId is not { } id || _cards.FindById(id) is not { } card || card.PilotId != r.PilotId) return;
        _cards.RenewSession(s.SessionId, SessionTtl);
        if (up.Grant(CabUploads.Captures, card.CardId, r.PlayedAt) is { } token)
            resp.SaveResultCapture.Url.Add($"http://{host}/upload/{CabUploads.Captures}/{token}");
    }

    private CardRecord SessionCard(string? sessionId)
    {
        var s = _cards.GetSession(sessionId);
        if (s?.CardId is not { } id) throw new GameRequestException(Error.ErrTokenExpire, "session expired");
        var card = _cards.FindById(id) ?? throw new GameRequestException(Error.ErrTokenExpire, "session expired");
        // [2026-12-10] Sliding: every authenticated use keeps the card "in use" for another SessionMinutes. Before this the
        // 30 minutes ran from the card read only, so a long evening of matches ended in ErrTokenExpire mid-session.
        _cards.RenewSession(s.SessionId, SessionTtl);
        return card;
    }

    private void LoadCard(Request req, Response resp)
    {
        var p = req.LoadCard ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(p.SessionId);
        if (p.PilotId != 0 && p.PilotId != card.PilotId) throw new GameRequestException(Error.ErrRequest, "pilot mismatch");
        _cards.BindSession(p.SessionId, card.CardId, SessionTtl);
        // [2026-12-07 ex tutorial] the cab says it has shown the EX tutorial notice: stop offering it on this card, like the
        // previous card server; the PreLoadCard reply then sends ex_tutorial_playable_flag false
        // [2026-12-07 last played] and a card loaded on a cab counts as played now
        bool tutorialShown = p.HasExTutorialDispFlag && p.ExTutorialDispFlag;
        var now = Now;
        card = _cards.Update(card.CardId, c =>
        {
            if (tutorialShown) c.Profile.ExTutorialPlayableFlag = false;
            ResultApplier.Played(c, now);
            return true;
        });
        resp.LoadCard = card.LoadCard.Clone();
        // [2026-12-21 bgm cap] at most 8 default BGM tracks, no 0 (the saved card keeps its list)
        BgmReply.SanitizeLoad(resp.LoadCard);
        // [2026-12-17] sortie options go out only while the card has them switched on and the balance covers them.
        // A card that has never set Route Battle is left as stored (the three slots stay absent).
        RouteBattle.MaskReply(_cards.Database, card.CardId, resp.LoadCard);
        // the stored card may still hold teams made with tag_status 0, which the game hides (Online Tag greyed out)
        if (resp.LoadCard.MobileUserGroup is { } mu && TagTeamIds.MarkListed(mu.TagTeams) is > 0 and var listed)
            _log.LogDebug("tag teams listed for the cab: {Count}", listed);
        // [2026-12-07 quick start] the saved Quick Start choices go to the cab only while Quick Start is on for the card,
        // like the previous card server; the saved card keeps them either way
        if (card.User?.CustomizeGroup?.QuickStartFlag != true && resp.LoadCard.MobileUserGroup is { } qmu) qmu.QuickStartInfo = null;
        if (resp.LoadCard.MobileUserGroup is { } mut) PartnerSnapshot(mut.TagTeams, card);
        if (CardDefaults.Normalize(null, null, resp.LoadCard) is { Count: > 0 } filled)
            _log.LogDebug("card data gaps filled for the cab: {Filled}", string.Join(",", filled));
        StickerReply(card, resp.LoadCard);
        // [2026-12-07 integrity gate] same for a cut-off cab: no mobile_user_group (and with it no mobile_user_id) in the reply; the saved card keeps it
        if (Offline.Value) resp.LoadCard.MobileUserGroup = null;
        CardAct(card.CardId, "card_in");
        try { CardSeenRoute?.Invoke(card.CardId, Route.Value); } catch { }
        try { CardSeenAt?.Invoke(card.CardId, RemoteAddress.Value); } catch { }
        try { CardSeen?.Invoke(card.CardId); } catch { }
        _log.LogInformation("card loaded card={Card} pilot={Pilot}", card.Uid[..6], card.PilotId);
    }

    /// <summary>
    /// [2026-12-08 ranks-badges] The partner's level, badge, team class and team grade on each tag team, read from the
    /// partner's card when it is on this Client (TagTeamGroup partner_player_level_id / partner_badge_id /
    /// partner_class_id / partner_grade_id / partner_name), like Server-Infinite 1.13.3 fills them. Only the reply
    /// changes; the saved card is not touched. A partner whose card isn't here keeps what the card already holds.
    /// </summary>
    internal void PartnerSnapshot(IEnumerable<TagTeamGroup> teams, CardRecord self)
    {
        IReadOnlyList<Rsp.LoadClassMatch.Types.ClassGradeThreshold>? table = null;
        foreach (var t in teams)
        {
            if (t.PartnerId == 0 || t.PartnerId == self.PilotId) continue;
            CardRecord? partner;
            try { partner = _cards.FindByPilot(t.PartnerId); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidProtocolBufferException) { continue; }
            if (partner is null) continue;
            var p = partner.Profile;
            if (p.PlayerLevelId > 0) t.PartnerPlayerLevelId = p.PlayerLevelId;
            if (partner.User is { } pu) t.PartnerBadgeId = pu.BadgeId;
            if (p.ClassIdTeam is >= ClassRank.MinClass and <= ClassRank.MaxClass)
            {
                t.PartnerClassId = p.ClassIdTeam;
                try { table ??= GameTables.GradeThresholds(Cfg.GameData.TablesPath); } catch (Exception) { table = Array.Empty<Rsp.LoadClassMatch.Types.ClassGradeThreshold>(); }
                if (ClassRank.Shown(p.GradeTeam, table, true, p.ClassIdTeam, p.RateTeam) is > 0 and var g) t.PartnerGradeId = g;
            }
            var name = !string.IsNullOrWhiteSpace(partner.User?.PlayerName) ? partner.User.PlayerName : partner.Name;   // the name the game shows
            if (string.IsNullOrEmpty(t.PartnerName) && !string.IsNullOrWhiteSpace(name)) t.PartnerName = name;
        }
    }

    /// <summary>
    /// [2026-12-07 sticker trackers] Reads a catalog file from the operator's image folder (relative path such as
    /// "sticker/TrackerTypes.json"), or null when there is none. Set by the Client; null = no catalog (no tracker frame rarity).
    /// </summary>
    public Func<string, string?>? CatalogJson { get; set; }
    private (DateTimeOffset At, StickerStatValues.Catalog? Value)? _catalog;

    private StickerStatValues.Catalog? TrackerCatalog()
    {
        if (CatalogJson is not { } read) return null;
        var now = Now;
        if (_catalog is { } c && now - c.At < TimeSpan.FromMinutes(1)) return c.Value;
        StickerStatValues.Catalog? v = null;
        try { v = StickerStatValues.ParseCatalog(read("sticker/TrackerTypes.json"), read("mastery/MobileSuitFamiliarity.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException) { _log.LogDebug("tracker list not read: {Why}", ex.GetType().Name); }
        _catalog = (now, v);
        return v;
    }

    /// <summary>[2026-12-07 sticker trackers] Live tracker numbers and the cut-in pool, on the reply copy only.</summary>
    private void StickerReply(CardRecord card, Rsp.LoadCard lc)
    {
        if (lc.MobileUserGroup is not { } mu) return;
        foreach (var st in mu.PlayerSticker) StickerStatValues.CutIn(st);
        if (!StickerStatValues.NeedsNumbers(lc)) return;
        try
        {
            var n = StickerStatValues.For(card, new Play.CombatStats(_cards.Database));
            var filled = StickerStatValues.Fill(lc, n, TrackerCatalog());
            _log.LogDebug("sticker trackers filled for the cab: {Count}", filled);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException)
        {
            _log.LogWarning("sticker tracker numbers not filled: {Why}", ex.GetType().Name);   // the card still loads
        }
    }

    // ------------------------------------------------------------------ results

    private void SaveVsm(Request req, Response resp)
    {
        var s = req.SaveVsmResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        CardAct(card.CardId, "vsm");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "vsm", Canonical(s), at, null, s.Result?.WinFlag, Mm.Label,
            c => ResultApplier.ApplyOffline(c, s, at));
        resp.SaveVsmResult = new();
        _log.LogInformation("result saved kind=vsm card={Card} outcome={Outcome}", card.Uid[..6], outcome.ToString());
    }

    /// <summary>
    /// [2026-12-07 waiting practice] Practice-only room ids: 0x7F000000..0x7FFFFFFF (custom rooms from other servers have the
    /// 0x80000000 bit set and are real matches). Same range as the previous card server's matchmaker.
    /// </summary>
    public const uint WaitingPracticeRoomBase = 0x7F000000u;

    public static bool IsWaitingPracticeRoom(uint roomId) => roomId >= WaitingPracticeRoomBase && (roomId & 0x80000000u) == 0;

    /// <returns>False for a waiting-practice result, which is acknowledged and otherwise ignored.</returns>
    private bool SaveVsmOn(Request req, Response resp)
    {
        var s = req.SaveVsmOnResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        // [2026-12-07 waiting practice] a CPU fight while waiting for a match is not a match: no ledger row, no stats, no
        // leaderboard claim and no "match over" signal (the player is still searching), like the previous card server
        if (s.Result is { } wr && IsWaitingPracticeRoom(wr.RoomId))
        {
            resp.SaveVsmOnResult = new();
            _log.LogInformation("result ignored kind=vsm-on (waiting practice room)");
            return false;
        }
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        string? classNote = null;
        CardAct(card.CardId, "vsm-on");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "vsm-on", Canonical(s), at, (int?)s.Result?.OnlineMatchingMode, s.Result?.WinFlag,
            Mm.Label, c =>
            {
                var applied = ResultApplier.ApplyOnline(c, s, at, s.Result?.OnlineMatchingMode == OnlineMatchingMode.OmmClass ? Progression() : null);
                classNote = c.ClassChangeNote;
                return applied;
            });
        resp.SaveVsmOnResult = new();
        _log.LogInformation("result saved kind=vsm-on mode={Mode} card={Card} outcome={Outcome}", s.Result?.OnlineMatchingMode.ToString() ?? "-", card.Uid[..6], outcome.ToString());
        if (outcome == ResultOutcome.Applied && classNote is { } note)
            _log.LogInformation("class change card={Card} {Note}", card.Uid[..6], note);
        try { OnlineResultSaved?.Invoke(card.CardId); } catch { }
        // [2026-11-23 confirmed leaderboard] every save (a retried one too: the claim is idempotent per pilot + room)
        if (s.Result is { RoomId: > 0 } r)
            Claim(s.PilotId, r.RoomId, r.WinFlag ? ResultClaim.Win : ResultClaim.Loss,
                ResultClaim.Hash(r.RoomId, r.PlayedAt, r.MstMobileSuitId, r.WinFlag, (int)r.OnlineMatchingMode), ResultClaim.HumansSeen(r),
                _cards.LeaderboardKeyOf(card), ResultClaim.BoardOf(s), ResultClaim.HumanPartner(r));   // [fed-release] which leaderboard row
        return true;
    }

    private void SaveVsc(Request req, Response resp)
    {
        var s = req.SaveVscResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        CardAct(card.CardId, "vsc");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "vsc", Canonical(s), at, null, s.Result?.WinFlag, Mm.Label,
            c => ResultApplier.ApplyVsc(c, s, at));
        if (outcome == ResultOutcome.Applied) _play?.ApplyVsc(card.CardId, s);
        resp.SaveVscResult = new();
        _log.LogInformation("result saved kind=vsc card={Card} outcome={Outcome}", card.Uid[..6], outcome.ToString());
    }

    private void SaveVst(Request req, Response resp)
    {
        var s = req.SaveVstResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        CardAct(card.CardId, "vst");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "vst", Canonical(s), at, null, null, Mm.Label,
            c => ResultApplier.ApplyVst(c, s, at));
        resp.SaveVstResult = new();
        _log.LogInformation("result saved kind=vst card={Card} outcome={Outcome}", card.Uid[..6], outcome.ToString());
    }

    private void SaveVsmTo(Request req, Response resp)
    {
        var s = req.SaveVsmToResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        CardAct(card.CardId, "vsm-to");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "vsm-to", Canonical(s), at, null, s.Result?.WinFlag, Mm.Label,
            c => ResultApplier.ApplyVsmTo(c, s, at));
        resp.SaveVsmToResult = new();
        _log.LogInformation("result saved kind=vsm-to card={Card} outcome={Outcome}", card.Uid[..6], outcome.ToString());
    }

    private void SavePractice(Request req, Response resp)
    {
        var s = req.SavePracticeResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        CardAct(card.CardId, "practice");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "practice", Canonical(s), at, null, s.Result?.WinFlag, Mm.Label,
            c => ResultApplier.ApplyPractice(c, s, at));
        resp.SavePracticeResult = new();
        _log.LogInformation("result saved kind=practice card={Card} outcome={Outcome}", card.Uid[..6], outcome.ToString());
    }

    /// <summary>
    /// [2026-12-08 ranks-badges] The cab sends this after every play, Route Battle and CPU included. Only its badge_id is
    /// kept: it is the badge (VS. Route Battle rank) the game decided on, and the only place a Route Battle rank change is
    /// reported (SaveVscResult has no badge_id). Same as Server-Infinite 1.13.3. Always answers success; an unknown or
    /// expired session, or a pilot that isn't the session's card, changes nothing.
    /// </summary>
    private void SaveResearch(Request req, Response resp)
    {
        resp.SaveUserPlayResearchData = new();
        var d = req.SaveUserPlayResearchData;
        if (d is null || string.IsNullOrEmpty(d.SessionId)) return;
        // [2026-12-13 badge after charge] the cab sends this right after the end-of-play charge, which already ended the
        // session; then the session remembered by the charge names the card instead
        var s = _cards.GetSession(d.SessionId);
        long? cardId = s?.CardId ?? _cards.GetEndedSession(d.SessionId);
        if (cardId is not { } id)
        {
            _log.LogWarning("badge report ignored: session not found (not open, and not ended by a charge in the last {Minutes} min)", (int)CardStore.EndedSessionGrace.TotalMinutes);
            return;
        }
        if (_cards.FindById(id) is not { } card) { _log.LogWarning("badge report ignored: the session's card no longer exists"); return; }
        if (d.PilotId != 0 && d.PilotId != card.PilotId)
        {
            _log.LogWarning("badge report ignored card={Card}: pilot does not match the session's card", card.Uid[..6]);
            return;
        }
        if (s is not null) _cards.RenewSession(s.SessionId, SessionTtl);
        // no badge (0): never clears one, and there is nothing to remember
        if (d.BadgeId == 0) return;
        var before = card.User?.BadgeId ?? 0;
        try
        {
            // [2026-12-08 badge resend] the report goes through the result ledger (kind "badge"), so a report the cab sends
            // again later, even in a new session or after a restart, is a duplicate and cannot put back a badge the card
            // has since moved off. The row is written even when the badge is the one already kept, so that report is
            // remembered too. Based on ideas and tests from PR 17.
            var outcome = _cards.RecordResult(card.CardId, card.Uid, CardStore.BadgeReportKind, Canonical(d), Now, null, null, Mm.Label,
                c => ResultApplier.ReportedBadge(c, d.BadgeId));
            if (outcome == ResultOutcome.Applied && _cards.FindById(id)?.User?.BadgeId == d.BadgeId && d.BadgeId != before)
                _log.LogInformation("badge {Dir} card={Card} {Before} -> {After}", d.BadgeId > before ? "up" : "down", card.Uid[..6], before, d.BadgeId);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ConcurrencyException or Microsoft.Data.Sqlite.SqliteException)
        { _log.LogWarning("badge not saved card={Card}: {Why}", card.Uid[..6], ex.GetType().Name); }
    }

    private void SaveStage(Request req, Response resp)
    {
        var s = req.SaveStageResult ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = SessionCard(s.SessionId);
        var at = ResultApplier.Time(s.Result?.PlayedAt ?? 0, Now);
        CardAct(card.CardId, "stage");
        var outcome = _cards.RecordResult(card.CardId, card.Uid, "stage", Canonical(s), at, null, s.Result?.StageClearFlag, Mm.Label,
            c => ResultApplier.ApplyStage(c, s, at));
        if (outcome == ResultOutcome.Applied)
        {
            try { RouteBattle.Settle(_cards, card.CardId, s); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            { _log.LogWarning("route battle points not saved card={Card}: {Why}", card.Uid[..6], ex.GetType().Name); }
        }
        resp.SaveStageResult = new();
        _log.LogInformation("result saved kind=stage card={Card} outcome={Outcome}", card.Uid[..6], outcome.ToString());
    }

    /// <summary>Applies previously ledger-only CPU/offline results once (idempotent).</summary>
    public int ApplyPendingResults()
    {
        var vsc = new List<(long CardId, byte[] Payload)>();
        var stages = new List<(long CardId, byte[] Payload)>();
        int n = _cards.ReplayUnapplied((card, kind, payload, at) =>
        {
            try
            {
                return kind switch
                {
                    "vsc" => ApplyParsed(payload, Request.Types.SaveVscResult.Parser, (c, s) =>
                    {
                        var ok = ResultApplier.ApplyVsc(c, s, at);
                        if (ok) vsc.Add((c.CardId, payload));
                        return ok;
                    }, card),
                    "vst" => ApplyParsed(payload, Request.Types.SaveVstResult.Parser, (c, s) => ResultApplier.ApplyVst(c, s, at), card),
                    "vsm-to" => ApplyParsed(payload, Request.Types.SaveVsmToResult.Parser, (c, s) => ResultApplier.ApplyVsmTo(c, s, at), card),
                    "practice" => ApplyParsed(payload, Request.Types.SavePracticeResult.Parser, (c, s) => ResultApplier.ApplyPractice(c, s, at), card),
                    "stage" => ApplyParsed(payload, Request.Types.SaveStageResult.Parser, (c, s) =>
                    {
                        var ok = ResultApplier.ApplyStage(c, s, at);
                        if (ok) stages.Add((c.CardId, payload));
                        return ok;
                    }, card),
                    _ => false,
                };
            }
            catch (Google.Protobuf.InvalidProtocolBufferException) { return false; }
        });
        foreach (var (id, payload) in vsc)
        {
            try { _play?.ApplyVsc(id, Request.Types.SaveVscResult.Parser.ParseFrom(payload)); }
            catch (Google.Protobuf.InvalidProtocolBufferException) { }
        }
        foreach (var (id, payload) in stages)
        {
            try { RouteBattle.Settle(_cards, id, Request.Types.SaveStageResult.Parser.ParseFrom(payload)); }
            catch (Exception ex) when (ex is Google.Protobuf.InvalidProtocolBufferException or Microsoft.Data.Sqlite.SqliteException or IOException) { }
        }
        return n;
    }

    private static bool ApplyParsed<T>(byte[] payload, Google.Protobuf.MessageParser<T> parser, Func<CardRecord, T, bool> apply, CardRecord card) where T : Google.Protobuf.IMessage<T> =>
        apply(card, parser.ParseFrom(payload));

    /// <summary>
    /// The bytes a result is stored and de-duplicated by: the game's own result body with the server-issued session id
    /// cleared. The session id differs per card server, so leaving it in would let the same match count twice after a
    /// card moves servers (docs/spec/IDENTITY.md §results).
    /// </summary>
    internal static byte[] Canonical(IMessage body)
    {
        var copy = body.Descriptor.Parser.ParseFrom(body.ToByteString());
        var f = copy.Descriptor.FindFieldByName("session_id");
        if (f?.FieldType == FieldType.String) f.Accessor.Clear(copy);
        return copy.ToByteArray();
    }

    /// <summary>Results we don't apply yet are still kept (idempotently) so a later build can apply them without data loss.</summary>
    private void Ledger(IMessage? body, string kind)
    {
        if (body is null) return;
        var sessionField = body.Descriptor.FindFieldByName("session_id");
        if (sessionField?.FieldType != FieldType.String) return;
        var s = _cards.GetSession((string)sessionField.Accessor.GetValue(body));
        if (s?.CardId is not { } id || _cards.FindById(id) is not { } card) return;
        _cards.RenewSession(s.SessionId, SessionTtl);
        var outcome = _cards.RecordResult(id, card.Uid, kind, Canonical(body), Now, null, null, Mm.Label, apply: null);
        _log.LogInformation("result stored kind={Kind} card={Card} outcome={Outcome}", kind, card.Uid[..6], outcome.ToString());
    }

    // ------------------------------------------------------------------ custom rooms (docs/spec/CUSTOM-MATCH-ROOMS.md)

    private async Task<RoomInfo?> SelectedRoom(CardRecord card, CancellationToken ct)
    {
        if (!RoomsConfigured) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Clamp(Mm.TimeoutMs, 200, 10_000));
        try
        {
            var room = await _rooms.SelectedFor(card.PilotId, cts.Token);
            var now = Now;
            return room is not null && room.Start <= now && now < room.End ? room : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    internal static Rsp.PreLoadCard.Types.MatchingTag MatchingTag(RoomInfo room)
    {
        var t = new Rsp.PreLoadCard.Types.MatchingTag
        {
            Id = room.RoomId, TagName = room.Name, TagType = room.TagType == 1 ? 2 : room.TagType, MatchingType = room.MatchingType,
            EndDate = (ulong)room.End.ToUnixTimeSeconds(), MatchingAttribute = 0, OncompeMatchingFlag = false,
        };
        if (room.RuleType is { } rt) t.RuleType = rt;
        if (room.FesRuleType is { } fr) t.FesRuleType = fr;
        if (room.WorldId is { } w) t.WorldId = w;
        if (room.Timer is { } tm) t.Timer = tm;
        if (room.RevengeFlag is { } rv) t.RevengeFlag = rv;
        if (room.RandomStageOnly is { } rs) t.RandomstageOnlyFlag = rs;
        return t;
    }

    /// <summary>Background friend / block calls from RegisterOption (tests wait on it).</summary>
    public Task LastFriendCall { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// [2026-11-19] Results screen → hold Start → friend request or NG (block). Answered at once with the empty reply the
    /// game expects; the request goes to the matchmaker's friend registry in the background. An NG is also added to the
    /// card's own block list right away (LoadCard partner_recruit_am_id_nglist, newest first), so the next insert has
    /// it even if the matchmaker is down.
    /// </summary>
    private void RegisterOption(Request req, Response resp)
    {
        resp.RegisterOption = new();
        var p = req.RegisterOption;
        if (p is null) return;
        var card = _cards.FindByPilot(p.MobileUserId);
        if (card is null) return;
        uint friend = p.HasFriendPilotId ? p.FriendPilotId : 0, ng = p.HasNgPilotId ? p.NgPilotId : 0;
        if (ng != 0 && ng != card.PilotId)
        {
            _cards.Update(card.CardId, c => Cards.CardNgList.Add(c, ng));
            _log.LogInformation("NG from the results screen pilot={Pilot} ng={Ng}", card.PilotId, ng);
        }
        if (_rooms is not IFriendsRegistry reg || !RoomsConfigured) return;
        var name = card.Name;
        LastFriendCall = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                if (friend != 0 && friend != card.PilotId)
                {
                    var r = await reg.Request(card.PilotId, name, friend, "game", cts.Token);
                    _log.LogInformation("friend request from the results screen pilot={Pilot} to={To} result={Result}", card.PilotId, friend, r.Result);
                    // the request only carries the sender's name; if the target is a card on this Client, tell the matchmaker
                    if (r.Ok && _cards.FindByPilot(friend) is { } other && !string.IsNullOrWhiteSpace(other.Name))
                        await reg.UpdateName(friend, other.Name, cts.Token);
                }
                if (ng != 0 && ng != card.PilotId) await reg.Act("block", card.PilotId, name, new[] { ng }, false, "game", cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException) { _log.LogWarning("friend registry call failed: {Why}", ex.GetType().Name); }
        });
    }

    private async Task LoadRoom(Request req, Response resp, string pcb, CancellationToken ct)
    {
        var p = req.LoadRoom ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var keys = KeysFor(pcb, p.IsCard, p.AccessCode, p.ChipId, out _);
        var card = keys is null ? null : _cards.FindByUid(keys.Uid);
        // Status must be 1 for the LM to read the reply at all; is_new_card=true makes it show "card cannot be used".
        var r = new Rsp.LoadRoom { Status = 1, AcidError = AcidError.AcidSuccess };
        if (card is null) { r.IsNewCard = true; resp.LoadRoom = r; return; }
        r.PilotId = card.PilotId;
        r.IsNewCard = false;
        IReadOnlyList<RoomInfo>? rooms = null;
        if (RoomsConfigured)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Clamp(Mm.TimeoutMs, 200, 10_000));
            try { rooms = await _rooms.RoomsFor(card.PilotId, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { rooms = null; }
        }
        foreach (var room in rooms ?? Array.Empty<RoomInfo>())
        {
            var g = new Rsp.LoadRoom.Types.RoomGroup
            {
                TagId = room.RoomId, RegistrationCode = room.Code, TagType = room.TagType == 1 ? 2 : room.TagType, MatchingType = room.MatchingType,
                StartDate = (ulong)room.Start.ToUnixTimeSeconds(), EndDate = (ulong)room.End.ToUnixTimeSeconds(),
                ClassIdMin = room.ClassIdMin, ClassIdMax = room.ClassIdMax,
            };
            if (room.MemberCount is { } mc) g.CurrentNum = mc;
            if (room.MemberLimit is { } ml) g.MemberLimit = ml;
            if (room.WinRateMin is { } wmin) g.WinRateMin = wmin;
            if (room.WinRateMax is { } wmax) g.WinRateMax = wmax;
            if (room.GradeIdMin is { } gmin) g.GradeIdMin = gmin;
            if (room.GradeIdMax is { } gmax) g.GradeIdMax = gmax;
            if (room.RuleType is { } rt) g.RuleType = rt;
            if (room.FesRuleType is { } fr) g.FesRuleType = fr;
            r.Rooms.Add(g);
        }
        resp.LoadRoom = r;
        _log.LogInformation("LM room list card={Card} rooms={Count} registry={Registry}", keys?.Hint, r.Rooms.Count, rooms is null ? "down" : "ok");
    }

    private async Task RegisterRoom(Request req, Response resp, CancellationToken ct)
    {
        var p = req.RegisterRoom ?? throw new GameRequestException(Error.ErrRequest, "missing body");
        var card = _cards.FindByPilot(p.PilotId);
        bool ok = false;
        if (card is not null && RoomsConfigured)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Clamp(Mm.TimeoutMs, 200, 10_000));
            try { ok = await _rooms.Register(card.PilotId, p.RoomId, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { ok = false; }
            if (ok)
                _cards.Update(card.CardId, c => { c.SelectedRoomId = p.RoomId; c.SelectedRoomAt = Now; return true; });
        }
        resp.RegisterRoom = new Rsp.RegisterRoom { Status = ok ? 0u : 1u };
        _log.LogInformation("LM room pick pilot={Pilot} room={Room} ok={Ok}", p.PilotId, p.RoomId, ok);
    }
}

public sealed class GameRequestException(Error error, string message) : Exception(message)
{
    public Error Error { get; } = error;
}

/// <summary>[2026-11-22 drops] A failed online match as the game reported it (SaveFailedBattleLogOn): the reporting
/// card's pilot, the matchmaker room, whether the game blamed this cab, and the pilots it blamed.</summary>
/// <summary>[2026-11-23 confirmed leaderboard] One cab's word on how an online match ended for its own card: outcome
/// win / loss / abandon, a hash of the saved result fields (no ids or names), and the human pilot ids its game reported
/// (partner and foes, CPU seats left out). <see cref="MatchUrl"/> is the matchmaker this cab played the match on.</summary>
/// [2026-11-23 fed-release] <see cref="LbKey"/> + <see cref="Board"/>: the card's opaque leaderboard key (CardKeys
/// LeaderboardKey, the same salted hash a leaderboard snapshot would use) and the board this result counts on, so the
/// matchmaker moves the right row once every cab confirmed. Null when unknown (abandon, no card key, a mode no board
/// counts); the matchmaker then finds the row from the pilot id itself.
public sealed record ResultClaim(string? MatchUrl, uint PilotId, uint RoomId, string Outcome, string? ResultHash, IReadOnlyList<uint> Seen, DateTimeOffset At,
    string? LbKey = null, string? Board = null, uint? Partner = null)
{
    public const string Win = "win", Loss = "loss", Abandon = "abandon";
    public const string ClassSolo = "class-solo", ClassTeam = "class-team", Mix = "mix";

    /// <summary>The matchmaker board this saved result counts on (as this card's own counters: Class solo / team, Free = mix).</summary>
    public static string? BoardOf(Request.Types.SaveVsmOnResult s) => s.Result is not { } r ? null : r.OnlineMatchingMode switch
    {
        OnlineMatchingMode.OmmClass => Exvs2.CardServer.Core.Cards.ClassRank.IsTeam(s) ? ClassTeam : ClassSolo,   // [2026-11-25] shuffle_flag, as the matchmaker
        OnlineMatchingMode.OmmFree => Mix,
        _ => null,
    };

    /// <summary>The card's leaderboard key, or null when the card has no 32-byte key.</summary>
    public static string? LbKeyOf(byte[]? cardKey) =>
        cardKey is { Length: 32 } ? Exvs2.CardServer.Core.Security.CardKeys.FromKey(cardKey).LeaderboardKey : null;

    /// <summary>Same formula as the matchmaker's own card server (FedResultWatch.ResultHash): sha256 of the fields joined
    /// with "|", first 32 hex digits.</summary>
    public static string Hash(params object[] fields) =>
        "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("|", fields.Select(f => Convert.ToString(f, System.Globalization.CultureInfo.InvariantCulture)))))).ToLowerInvariant()[..32];

    /// <summary>[2026-11-23 partner verdict] In-game partner, not the server's planned team: 0 = CPU / no human partner.
    /// Partner is optional on the report so an older Client's claims remain readable. Abandon reports leave it null.</summary>
    public static uint HumanPartner(Request.Types.SaveVsmOnResult.Types.PlayResultGroup r) =>
        r.Partner is { CpuFlag: 0, PilotId: > 0 } p ? p.PilotId : 0;

    /// <summary>The human pilots the game listed in this result (partner + foes), CPU seats and zeros left out.</summary>
    public static IReadOnlyList<uint> HumansSeen(Request.Types.SaveVsmOnResult.Types.PlayResultGroup r)
    {
        var seen = r.Foes.Where(f => f.CpuFlag == 0 && f.PilotId != 0).Select(f => f.PilotId).ToList();
        if (r.Partner is { CpuFlag: 0, PilotId: > 0 } p) seen.Add(p.PilotId);
        return seen.Distinct().Take(8).ToList();
    }
}

/// <summary>The game's SaveFailedBattleLogOn names blamed pilots with my_fault_flag only: it has no per-seat disconnect
/// time, frame or order, so "who dropped first" has to come from report order (this Client, or the matchmaker).</summary>
public sealed record FailedBattle(uint PilotId, uint RoomId, bool OwnFault, IReadOnlyList<uint> Blamed, DateTimeOffset At);
