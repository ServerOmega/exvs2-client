using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-20 current room] Polls the matchmaker's room view (GET /tag/room/{pilotId}) for each card in at this Client's
/// cabs, every <see cref="Interval"/>, and remembers each room (RoomSnapshotStore) for the card's match history. A room
/// stays here as "finished" for <see cref="KeepFinished"/> after the matchmaker drops it, so the post-match numbers can
/// be read on the Current room page.
/// </summary>
public sealed partial class CurrentRoomWatch : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan KeepFinished = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan UnsupportedBackoff = TimeSpan.FromMinutes(2);
    /// <summary>At most this many cards are asked about per round (the /tag rate limit is per address).</summary>
    public const int MaxCards = 8;

    private readonly ClientRuntime _rt;
    private readonly ClientParity _p;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _kick = new(0, 1);
    private Task? _loop;
    private RoomSnapshotStore? _snaps;
    private readonly ConcurrentDictionary<long, CardRoom> _cards = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unsupported = new(StringComparer.Ordinal);

    public CurrentRoomClient Client { get; }
    /// <summary>Tests: answer instead of the matchmaker (card id, pilot id).</summary>
    public Func<long, uint, CancellationToken, Task<(RoomAnswer, RoomSnap?)>>? FetchOverride { get; set; }
    /// <summary>Tests: live hook pings for a room (seat key → ping). Null = read xinput-hook-live.json from game folders.</summary>
    public Func<uint, IReadOnlyDictionary<string, LivePing>>? HookPingsOverride { get; set; }
    /// <summary>Tests: live netcode numbers per seat key (hook 1.3.0-dev2 "net" block). Null = read the game folders.</summary>
    public Func<uint, IReadOnlyDictionary<string, SeatNetLive>>? HookNetOverride { get; set; }
    /// <summary>Input-delay samples taken from xinput-hook-live.json while a match is in phases 2..4.</summary>
    public HookDelaySampler Delays { get; } = new();
    private readonly LivePeerLinkHealth.Tracker _peerLinkTracker = new();

    internal IReadOnlyList<LivePeerLinkHealth.Link> PeerLinks(RoomSnap room, DateTimeOffset since)
    {
        List<RelayGrantInfo> grants;
        lock (_relayGate) grants = _relay.Values.ToList();
        return LivePeerLinkHealth.Collect(room, _rt.Games.List(), since, Now(), _peerLinkTracker, grants);
    }
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<uint, DateTimeOffset> _lastPingReport = new();
    // [2026-12-09 relay fallback] each card's relay grant for its live room (never stored with the room snapshot)
    private readonly ConcurrentDictionary<long, RelayGrantInfo> _relay = new();
    /// <summary>[2026-12-16 partner store] The pair's direct-path grant per card (PartnerPlay); used while that card has no room grant.</summary>
    private readonly ConcurrentDictionary<long, RelayGrantInfo> _partner = new();

    /// <summary>[2026-12-16 partner store] Set (or clear with null) the grant for a card playing together across homes.</summary>
    public void SetPartnerGrant(long cardId, RelayGrantInfo? grant)
    {
        if (grant is null) _partner.TryRemove(cardId, out _); else _partner[cardId] = grant;
        try { lock (_relayGate) WriteRelayGrants(); } catch (Exception) { }
    }
    private readonly object _relayGate = new();
    private readonly Dictionary<long, long> _relayEpoch = new();
    private readonly Dictionary<long, (string Url, string Secret)?> _relaySource = new();
    private sealed record PairCandidate(RelayGrantInfo Original, string SelfPk, string PartnerPk);
    private sealed record PairLease(string Id, DateTimeOffset Until, DateTimeOffset HardUntil);
    private sealed record PairRetirement(DateTimeOffset Until);
    private readonly Dictionary<long, PairCandidate> _pairCandidates = new();
    private readonly Dictionary<long, PairLease> _pairLeases = new();
    private readonly Dictionary<long, PairRetirement> _pairRetirements = new();
    /// <summary>Longest single queued-pair renewal the server sends (it checks every ~5 s, so a few missed checks are survived).</summary>
    internal static readonly TimeSpan PairLeaseDuration = TimeSpan.FromSeconds(30);
    /// <summary>Allowance for this PC's clock running behind the matchmaker's when checking a renewal's expiry.</summary>
    internal static readonly TimeSpan PairLeaseClockSlack = TimeSpan.FromSeconds(15);
    private readonly HookRelayFeed _relayFeed = new();
    /// <summary>Tests: the relay grant that comes with a FetchOverride answer (card id), or null.</summary>
    public Func<long, RelayGrantInfo?>? RelayOverride { get; set; }
    /// <summary>Tests: called instead of posting pings to a matchmaker (url, room id, seat count).</summary>
    public Action<string, uint, int>? PingReportOverride { get; set; }

    public sealed class CardRoom
    {
        public RoomSnap? Room { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? SourceUrl { get; set; }
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public bool Live { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
    }

    public CurrentRoomWatch(ClientRuntime rt, ClientParity p, HttpMessageHandler? matchmaker = null)
    {
        _rt = rt; _p = p;
        Client = new CurrentRoomClient(matchmaker);
    }

    public RoomSnapshotStore Snapshots => _snaps ??= new RoomSnapshotStore(_rt.Config.DataDir);
    private SharedReportStore? _sharedStore;
    /// <summary>[2026-12-06 room data] Reports other players' Clients shared through the matchmaker.</summary>
    public SharedReportStore SharedReports => _sharedStore ??= new SharedReportStore(_rt?.Config.DataDir);

    /// <summary>[2026-12-06 room data] Tests: called instead of POST /tag/room/report (card id, room id, report).</summary>
    public Action<long, uint, SharedReport>? ShareOverride { get; set; }
    /// <summary>[2026-12-06 room data] Tests: answer instead of GET /tag/room/reports (room id, asker key).</summary>
    public Func<uint, string, IReadOnlyList<SharedReport>?>? ReportsOverride { get; set; }
    /// <summary>[2026-12-06 room data] Tests: called instead of posting live self numbers (url, room id, self count).</summary>
    public Action<string, uint, int>? SelfReportOverride { get; set; }
    /// <summary>Tests: called instead of posting this Client's own cabs' relay use (server url, room id, seat key and relay slots).</summary>
    public Action<string, uint, IReadOnlyList<(string Sk, IReadOnlyList<int> Slots)>>? RelayReportOverride { get; set; }
    /// <summary>[2026-12-13 room ipv6 tag] Tests: called instead of posting this Client's own cabs' IPv6 flags (server url, room id, seat key and yes / no).</summary>
    public Action<string, uint, IReadOnlyList<(string Sk, bool Has)>>? Ipv6ReportOverride { get; set; }
    // [2026-12-13 room ipv6 tag] what was last said about each own cab's IPv6 (room, seat key): the value and when. Said again when it changes and every 20 s.
    private readonly ConcurrentDictionary<(uint Room, string Sk), (bool Has, DateTimeOffset At)> _v6Said = new();
    private static readonly TimeSpan V6SayEvery = TimeSpan.FromSeconds(20);
    /// <summary>Rooms whose shared reports are still being asked for after a result was saved here (room id → until, askers).</summary>
    private readonly ConcurrentDictionary<uint, (DateTimeOffset Until, List<(long CardId, string Pk)> Askers)> _wantReports = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _suitNamesAsked = new(StringComparer.Ordinal);
    public static readonly TimeSpan WantReportsFor = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan SuitNamesEvery = TimeSpan.FromHours(6);

    /// <summary>The matchmaker gave no answer worth showing for any card because it is too old to have the room view.</summary>
    public bool Unsupported => !_unsupported.IsEmpty && _unsupported.Values.Any(t => t > Now());

    public void Start() => _loop ??= LoopAsync();

    /// <summary>A card's online result was saved: share it with the other players' Clients, ask for theirs, and look again
    /// soon (the room usually ends when the cab searches again).</summary>
    public void ResultSaved(long cardId)
    {
        try { ShareResult(cardId); } catch (Exception) { }
        if (_kick.CurrentCount == 0) try { _kick.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// [2026-12-06 room data] Shares the newest online result of a card here with the matchmaker(s) of its room, so the
    /// other players' Clients (also on other servers) see the same numbers. Per-room keys and numbers only. Returns the
    /// report (null when there is nothing to share).
    /// </summary>
    internal SharedReport? ShareResult(long cardId)
    {
        var ctx = _rt?.Server?.Context;
        if (ctx is null) return null;
        var row = new MatchNetStore(ctx.Db).Latest(cardId, Now().ToUnixTimeSeconds() - 3600);
        if (row is null || row.Report.RoomId == 0 || row.Report.PilotId == 0) return null;
        NoteCompletedResult(cardId, row);
        var rep = row.Report;
        _endedPeerRttRooms[(cardId, rep.RoomId)] = Now();
        var pk = SeatKeys.Pilot(rep.RoomId, rep.PilotId);
        var snap = Snapshots.Find(rep.RoomId, row.PlayedAtUnix);
        var seatInfos = snap?.Seats.Select(x => x.Info()).ToList() ?? new List<MatchNet.SeatInfo>();
        var ownSk = snap?.Seats.FirstOrDefault(x => x.Pk == pk)?.Sk;
        MatchNet.HookDelayOverlay? delay = null;
        try { if (ClientCurrentRoom.HookOverlays(_rt!, rep.RoomId, seatInfos, new[] { rep }).TryGetValue(pk, out var d)) delay = d; } catch (Exception) { }
        string? suitName = null;
        try { suitName = SuitNames.Of(SuitNames.All(_rt!), rep.SuitId); } catch (Exception) { }
        var report = MatchShare.Build(rep, ownSk, suitName, delay);
        if (delay is { Min: not null, Max: not null })
            SharedReports.Note(rep.RoomId, new[] { report }, Now());
        // keep asking for the other players' reports for a while (the room ends before they all arrive)
        _wantReports.AddOrUpdate(rep.RoomId, _ => (Now() + WantReportsFor, new List<(long, string)> { (cardId, pk) }),
            (_, old) => (Now() + WantReportsFor, old.Askers.Any(a => a.CardId == cardId) ? old.Askers : old.Askers.Append((cardId, pk)).ToList()));
        if (ShareOverride is { } o) { o(cardId, rep.RoomId, report); return report; }
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_p.PresenceTarget(cardId) is { } t) targets[t.Url] = t.Secret;
        // a cross-server pair: the partner's server holds the room too
        foreach (var kv in _cards)
            if (kv.Key != cardId && kv.Value.Room?.RoomId == rep.RoomId && _p.PresenceTarget(kv.Key) is { } t2) targets.TryAdd(t2.Url, t2.Secret);
        foreach (var (url, secret) in targets)
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    try { if (await Client.ReportResultAsync(url, secret, rep.RoomId, report, _cts.Token)) return; }
                    catch (Exception) { return; }
                    try { await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token); } catch (OperationCanceledException) { return; }
                }
            });
        return report;
    }

    /// <summary>[2026-12-06 room data] Asks the matchmaker for the reports other players shared about rooms whose result was
    /// saved here, until every human seat of the room is known or the time is up.</summary>
    internal async Task FetchWantedReportsAsync(CancellationToken ct)
    {
        var now = Now();
        foreach (var kv in _wantReports.ToList())
        {
            var (until, askers) = kv.Value;
            if (now > until) { _wantReports.TryRemove(kv.Key, out _); continue; }
            var have = SharedReports.ForRoom(kv.Key).Select(r => r.Pk).ToHashSet(StringComparer.Ordinal);
            foreach (var a in askers) have.Add(a.Pk);
            var snap = Snapshots.Find(kv.Key, now.ToUnixTimeSeconds());
            var humans = snap?.Seats.Where(x => !x.Cpu && x.Pk is not null).Select(x => x.Pk!).ToList() ?? new List<string>();
            if (humans.Count > 0 && humans.All(have.Contains)) { _wantReports.TryRemove(kv.Key, out _); continue; }
            foreach (var (cardId, pk) in askers)
            {
                IReadOnlyList<SharedReport>? got;
                if (ReportsOverride is { } f) got = f(kv.Key, pk);
                else
                {
                    if (_p.PresenceTarget(cardId) is not { } t) continue;
                    got = await Client.FetchReportsAsync(t.Url, t.Secret, kv.Key, pk, ct);
                }
                if (got is null || got.Count == 0) continue;
                NoteShared(kv.Key, got);
                break;
            }
        }
    }

    /// <summary>Keeps shared reports (and the suit names they carry).</summary>
    internal void NoteShared(uint roomId, IEnumerable<SharedReport> reports)
    {
        var list = reports.Where(r => MatchShare.IsKey(r.Pk)).ToList();
        if (list.Count == 0) return;
        try { SharedReports.Note(roomId, list, Now()); } catch (Exception) { }
        try
        {
            var names = list.Where(r => r.SuitId != 0 && !string.IsNullOrEmpty(r.SuitName))
                .Select(r => KeyValuePair.Create(r.SuitId.ToString(CultureInfo.InvariantCulture), r.SuitName!)).ToList();
            if (names.Count > 0 && _rt is not null) SuitNames.Learn(_rt.Config.DataDir, names);
        }
        catch (Exception) { }
    }

    /// <summary>[2026-12-06 room data] Learns suit names from each server this Client's cards use (every few hours).</summary>
    private async Task LearnSuitNamesAsync(CancellationToken ct)
    {
        if (_rt is null) return;
        var now = Now();
        foreach (var id in _p.Here.Active().Take(MaxCards))
        {
            if (_p.PresenceTarget(id) is not { } t) continue;
            if (_suitNamesAsked.TryGetValue(t.Url, out var at) && now - at < SuitNamesEvery) continue;
            _suitNamesAsked[t.Url] = now;
            var names = await Client.FetchSuitNamesAsync(t.Url, t.Secret, ct);
            if (names is { Count: > 0 }) SuitNames.Learn(_rt.Config.DataDir, names);
        }
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await _kick.WaitAsync(Interval, _cts.Token); } catch (OperationCanceledException) { break; }
            try { await PollOnceAsync(_cts.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { NoteWatchFailure("a room check round", ex); }
        }
    }

    private readonly HashSet<string> _watchFailed = new(StringComparer.Ordinal);

    /// <summary>[2026-12-09 relay fallback] A failure in the room watch is written once per kind (not every 5 s), so it can be found in the log.</summary>
    private void NoteWatchFailure(string what, Exception ex)
    {
        bool first;
        lock (_watchFailed) first = _watchFailed.Add(what + "|" + ex.GetType().Name);
        if (first) RelayLog($"Room watch: {what} failed ({ex.GetType().Name}); it will try again", warn: true);
    }

    /// <summary>[2026-12-09 relay fallback] One line in the Client's log page and in the jsonl log file (category "relay").</summary>
    private void RelayLog(string text, bool warn = false)
    {
        text = text.Replace('{', '(').Replace('}', ')');
        try
        {
            if (_rt.Server?.App.Services.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory)) is Microsoft.Extensions.Logging.ILoggerFactory lf)
            {
                var l = lf.CreateLogger("relay");
                if (warn) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(l, text); else Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(l, text);
                return;
            }
        }
        catch (Exception) { }
        if (warn) _rt.Log.Warn("relay", text); else _rt.Log.Info("relay", text);
    }

    /// <summary>One round over the cards in here.</summary>
    public async Task PollOnceAsync(CancellationToken ct)
    {
        try { _p.ContinueDiagnostics.Poll(); }
        catch (Exception ex) { NoteWatchFailure("hook continuation observations", ex); }
        var ctx = _rt.Server?.Context;
        var now = Now();
        PruneCompletedRooms(now);
        var active = _p.Here.Active().Take(MaxCards).ToList();
        foreach (var id in active)
        {
            try
            {
                await PollCardAsync(id, ctx, now, ct);
                UpdateRelayGrants();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { NoteWatchFailure("asking about a card's room", ex); }
        }
        lock (_relayGate)
            foreach (var k in _relay.Keys) if (!active.Contains(k)) ForgetRelay(k, "card no longer active");
        var sampled = new HashSet<uint>();
        // [2026-12-11 room issues] remember what the hooks here say about each live room
        foreach (var kv in _cards)
        {
            RoomSnap? lr; DateTimeOffset fs; bool lv;
            lock (kv.Value) { lr = kv.Value.Room; fs = kv.Value.FirstSeen; lv = kv.Value.Live; }
            if (lv && lr is not null)
            {
                if (sampled.Add(lr.RoomId)) SampleDelays(lr.RoomId);
                NoteLocalHook(lr, fs, now);
                try { MaybeReportIpv6(lr, now); } catch (Exception) { }
            }
            // [2026-12-21 ping filters] the game's pre-battle ping goes to the matchmaker from here too, not only while a room view is open
            if (lv && lr is not null && ctx?.Cards.FindById(kv.Key) is { PilotId: not 0 } pc)
                try { await ReportPreBattleAsync(lr.RoomId, new[] { pc.PilotId }, fs - TimeSpan.FromMinutes(3)); } catch (Exception) { }
        }
        try { UpdateRelayGrants(); } catch (Exception ex) { NoteWatchFailure("the relay grant hand-off", ex); }
        try { await PollPeerRttsAsync(ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { NoteWatchFailure("P2P ping measurements", ex); }
        // [2026-12-06 room data] other players' shared reports, and suit names from the servers
        try { await FetchWantedReportsAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        if (FetchOverride is null) try { await LearnSuitNamesAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        // cards that went out, and finished rooms past their time
        foreach (var kv in _cards)
            if ((!kv.Value.Live && kv.Value.EndedAt is { } e && now - e > KeepFinished) || (kv.Value.Live && !active.Contains(kv.Key) && now - kv.Value.LastSeen > KeepFinished))
                _cards.TryRemove(kv.Key, out _);
        try { UpdateOverlayFeeds(now); } catch (Exception) { }
    }

    private async Task PollCardAsync(long id, ServerContext? ctx, DateTimeOffset now, CancellationToken ct)
    {
        var card = ctx?.Cards.FindById(id);
        if (card is null || card.PilotId == 0) return;
        var source = _p.PresenceTarget(id);
        long epoch;
        PairRetirement? pending;
        lock (_relayGate)
        {
            now = Now();
            if (_relaySource.TryGetValue(id, out var previous) && previous != source) ForgetRelay(id, "issuer changed");
            if (RetireCompletedRoom(id, card.PilotId, ctx, source, now, awaitPairLease: true)) WriteRelayGrants();
            epoch = _relayEpoch.GetValueOrDefault(id);
            pending = _pairRetirements.GetValueOrDefault(id);
        }
        using var stopExpiry = new CancellationTokenSource();
        async Task ExpirePendingAsync()
        {
            if (pending is null) return;
            var left = pending.Until - Now();
            await Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero, stopExpiry.Token);
            lock (_relayGate)
                if (_relayEpoch.GetValueOrDefault(id) == epoch && ReferenceEquals(_pairRetirements.GetValueOrDefault(id), pending))
                {
                    ForgetRelay(id, "completed pair handoff deadline expired", invalidateFetch: false);
                    WriteRelayGrants();
                }
        }
        var expiryTask = ExpirePendingAsync();
        try
        {
            async Task<T> WaitForRoom<T>(Task<T> task)
            {
                if (pending is null) return await task;
                return await task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            }
            (RoomAnswer Answer, RoomSnap? Room) got;
            RelayGrantInfo? relay = null;
            if (FetchOverride is { } f) { got = await WaitForRoom(f(id, card.PilotId, ct)); relay = RelayOverride?.Invoke(id); }
            else
            {
                if (source is not { } t)
                {
                    lock (_relayGate) ForgetRelay(id, "no issuer");
                    return;
                }
                if (_unsupported.TryGetValue(t.Url, out var until) && until > now) return;
                var full = await WaitForRoom(Client.FetchWithRelayAsync(t.Url, t.Secret, card.PilotId, ct));
                got = (full.Answer, full.Room); relay = full.Relay;
                if (got.Answer == RoomAnswer.Refused) _rt.TagKeys.NoteTagRefused(t.Url);
                if (got.Answer == RoomAnswer.Unsupported) _unsupported[t.Url] = now + UnsupportedBackoff;
                else if (got.Answer != RoomAnswer.Refused) _unsupported.TryRemove(t.Url, out _);
            }
            lock (_relayGate)
            {
                if (_relayEpoch.GetValueOrDefault(id) != epoch) return;
                if (_p.PresenceTarget(id) != source)
                {
                    ForgetRelay(id, "issuer changed during fetch");
                    return;
                }
                if (pending is not null) ct.ThrowIfCancellationRequested();
                var received = Now();
                if (pending is not null && received >= pending.Until && ReferenceEquals(_pairRetirements.GetValueOrDefault(id), pending))
                {
                    ForgetRelay(id, "completed pair handoff deadline expired", invalidateFetch: false);
                }
                var keepPair = got.Answer == RoomAnswer.NotInRoom && relay?.PairTransport is not null && KeepPairTransport(id, relay, received);
                if (RetireCompletedRoom(id, card.PilotId, ctx, source, received, keepPairLease: keepPair) && !keepPair) WriteRelayGrants();
                if (got.Room is { } stale && RetiredRoom(id, stale.RoomId, source))
                    got = (RoomAnswer.NotInRoom, null);
                if (!keepPair && relay is not null && RetiredRoom(id, relay.RoomId, source)) relay = null;
                Apply(id, got.Answer, got.Room, received);
                if (got.Answer == RoomAnswer.InRoom && got.Room is { } observed && _cards.TryGetValue(id, out var cardRoom))
                    lock (cardRoom) if (cardRoom.Room?.RoomId == observed.RoomId) cardRoom.SourceUrl = source?.Url;
                if (got.Answer == RoomAnswer.InRoom && relay is { PairTransport: null } && got.Room is { Ended: null } lr && lr.RoomId == relay.RoomId)
                {
                    _relay[id] = relay;
                    _relaySource[id] = source;
                    _pairRetirements.Remove(id);
                    _relayEpoch[id] = epoch + 1;
                    _pairLeases.Remove(id);
                    _pairCandidates.Remove(id);
                    var self = lr.Seats.FirstOrDefault(s => s.Sk == relay.Sk);
                    var other = lr.Seats.Where(s => s.Sk != relay.Sk).ToList();
                    if (self is { Cpu: false, Pk: { } pk } && MatchShare.IsKey(pk) &&
                        other is [{ Cpu: false, Pk: { } partner }] && MatchShare.IsKey(partner) && pk != partner &&
                        self.Side == other[0].Side)
                        _pairCandidates[id] = new(relay, pk, partner);
                }
                else if (keepPair && relay is not null)
                {
                    _relay[id] = relay;
                    _pairRetirements.Remove(id);
                    _relayEpoch[id] = epoch + 1;
                    RelayLog($"Pair transport accepted: fresh queued lease; generation {epoch + 1}; remaining {(_pairLeases[id].Until - Now()).TotalSeconds:F1}s");
                }
                else if (got.Answer is RoomAnswer.InRoom or RoomAnswer.NotInRoom or RoomAnswer.Unsupported or RoomAnswer.Refused)
                    ForgetRelay(id, $"room reply {got.Answer}, no accepted transport");
            }
        }
        finally
        {
            stopExpiry.Cancel();
            try { await expiryTask; }
            catch (OperationCanceledException) when (stopExpiry.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { NoteWatchFailure("releasing an expired completed pair", ex); }
            finally
            {
                if (pending is not null)
                    lock (_relayGate)
                        if (_relayEpoch.GetValueOrDefault(id) == epoch && ReferenceEquals(_pairRetirements.GetValueOrDefault(id), pending))
                        {
                            ForgetRelay(id, "completed pair fetch ended without fresh authorization");
                            WriteRelayGrants();
                        }
            }
        }
    }

    // Called with _relayGate held. Require a narrowed grant, not just an expiry the hook cannot see in metadata.
    private bool KeepPairTransport(long id, RelayGrantInfo grant, DateTimeOffset now)
    {
        bool Reject(string reason)
        {
            RelayLog($"Pair transport rejected: {reason}; generation {_relayEpoch.GetValueOrDefault(id)}");
            return false;
        }
        if (grant.PairTransport is not { } auth || !_pairCandidates.TryGetValue(id, out var pair))
            return Reject("no original two-human candidate");
        if (grant.RoomId != pair.Original.RoomId || grant.Sk != pair.Original.Sk ||
            auth.SelfPk != pair.SelfPk || auth.PartnerPk != pair.PartnerPk)
            return Reject("room, seat or partner changed");
        if (!GrantBinding(pair.Original.Grant, out var originalExpiry, out var originalBinding) ||
            !GrantBinding(grant.Grant, out var expiry, out var binding) || binding != originalBinding || expiry > originalExpiry)
            return Reject("grant binding changed or expiry widened");
        var prior = _pairLeases.GetValueOrDefault(id);
        // The first lease must follow the live room's own grant. After that, the same lease may be renewed even when its short
        // expiry already ran out (a missed check or a slow reply), as long as the server still authorizes that lease for the
        // same pair. A different lease id is never accepted. No fixed ceiling: the server ends the lease with the search, and
        // it can never outlast the original room's grant.
        if (prior is null ? !_relay.ContainsKey(id) : prior.Id != auth.LeaseId) return Reject("no live original grant or lease identity changed");
        var hardUntil = DateTimeOffset.FromUnixTimeSeconds(originalExpiry);
        var until = DateTimeOffset.FromUnixTimeSeconds(expiry);
        if (now >= hardUntil || until <= now || until > now + PairLeaseDuration + PairLeaseClockSlack || until > hardUntil ||
            until.ToUnixTimeMilliseconds() > auth.ExpiresAtUnixMs)
            return Reject("expired or outside original and renewal bounds");
        _pairLeases[id] = new(auth.LeaseId, until, hardUntil);
        return true;
    }

    private static bool GrantBinding(string text, out long expiry, out string binding)
    {
        expiry = 0;
        binding = "";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var expires = lines.Where(l => l.StartsWith("expires=", StringComparison.Ordinal)).ToList();
        if (expires.Count != 1 || !long.TryParse(expires[0].AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out expiry) ||
            expiry is <= 0 or > 253402300799) return false;
        binding = string.Join('\n', lines.Where(l => !l.StartsWith("expires=", StringComparison.Ordinal)));
        return true;
    }

    private void ForgetRelay(long id, string reason, bool invalidateFetch = true)
    {
        if (_relay.ContainsKey(id) || _pairCandidates.ContainsKey(id) || _pairLeases.ContainsKey(id))
            RelayLog($"Transport released: {reason}; generation {_relayEpoch.GetValueOrDefault(id)}; queued lease {_pairLeases.ContainsKey(id)}");
        _relay.TryRemove(id, out _);
        _pairCandidates.Remove(id);
        _pairLeases.Remove(id);
        _relaySource.Remove(id);
        _pairRetirements.Remove(id);
        if (invalidateFetch) _relayEpoch[id] = _relayEpoch.GetValueOrDefault(id) + 1;
    }

    internal void CabClosed(IReadOnlyCollection<long> ids)
    {
        lock (_relayGate)
        {
            foreach (var id in ids) ForgetRelay(id, "cab closed");
            UpdateRelayGrants();
        }
    }

    /// <summary>
    /// [2026-11-27 ping overlay] For every cab whose xinput-hook.ini has PingOverlay=1 and that sits in a live room here, leave
    /// xinput-hook-overlay.ini (teammate / opponent labels, display names and the matchmaker's ping) for the hook's in-game overlay. Cabs with
    /// the overlay off get nothing written. Returns how many files were written.
    /// </summary>
    /// <summary>[2026-12-09 relay fallback] Writes / clears each cab's relay grant (HookRelayFeed). Returns files changed.</summary>
    internal int UpdateRelayGrants()
    {
        lock (_relayGate)
        {
            var now = Now();
            foreach (var (id, retirement) in _pairRetirements.ToList())
                if (now >= retirement.Until) ForgetRelay(id, "completed pair handoff deadline expired", invalidateFetch: false);
            foreach (var (id, lease) in _pairLeases.ToList())
            {
                // past the original room's grant: the pair is over for good
                if (now >= lease.HardUntil) ForgetRelay(id, "original authorization expired");
                // a short lease ran out: stop writing it (the hook drops it too) but remember the pair, so the next reply that still
                // authorizes the same lease puts it back instead of splitting the pair for good
                else if (now >= lease.Until && _relay.TryRemove(id, out _))
                    RelayLog($"Transport released: short queued lease expired; generation {_relayEpoch.GetValueOrDefault(id)}; renewal metadata retained");
            }
            return WriteRelayGrants();
        }
    }

    private int WriteRelayGrants()
    {
        // the grant goes to the cab the card is in (the Client's card-to-cab sessions), not to a cab found by a serial the hook only
        // reports once a battle has started
        var folders = new List<(string Path, string Name)>();
        foreach (var g in _rt.Games.List())
        {
            string name;
            try { name = ClientCardSwitch.CabDisplayName(_rt, g.Id, g.Name); } catch (Exception) { name = g.Name; }
            folders.Add((g.Path, name));
        }
        var grants = _relay.Select(kv => new CardGrant(kv.Key, kv.Value)).ToList();
        foreach (var kv in _partner) if (!_relay.ContainsKey(kv.Key)) grants.Add(new CardGrant(kv.Key, kv.Value));
        return _relayFeed.Update(folders, grants, folder => _p.CardsInFolder(folder), m => RelayLog(m));
    }

    internal int UpdateOverlayFeeds(DateTimeOffset now)
    {
        var rooms = new List<RoomSnap>();
        foreach (var kv in _cards) lock (kv.Value) if (kv.Value.Live && kv.Value.Room is { } r) rooms.Add(r);
        var n = 0;
        foreach (var g in _rt.Games.List()) if (HookOverlayFeed.Update(g.Path, rooms, now)) n++;
        return n;
    }

    internal void Apply(long cardId, RoomAnswer answer, RoomSnap? room, DateTimeOffset now)
    {
        // [2026-12-06 room data] reports the other players' Clients shared, carried on the room view's seats
        if (answer == RoomAnswer.InRoom && room is not null && room.Seats.Any(x => x.Shared is not null))
            NoteShared(room.RoomId, room.Seats.Where(x => x.Shared is not null).Select(x => x.Shared!));
        var st = _cards.GetOrAdd(cardId, _ => new CardRoom());
        lock (st)
        {
            switch (answer)
            {
                case RoomAnswer.InRoom when room is not null:
                    // [2026-11-22 drops] a room that ended because a player dropped out: the finished (post-match) view
                    room = WithLocalDrops(room);
                    if (room.Ended is not null)
                    {
                        var seen = st.Room is not null && st.Room.RoomId == room.RoomId;
                        if (!seen) st.FirstSeen = now - TimeSpan.FromSeconds(Math.Min(room.AgeSeconds, 600));
                        if (st.Live || !seen || st.EndedAt is null) { st.Live = false; st.EndedAt = now - TimeSpan.FromSeconds(Math.Min(room.EndedAgoSeconds ?? 0, 600)); }
                        st.Room = seen ? KeepDrops(st.Room!, room) : room; st.LastSeen = now;
                        try { Snapshots.Note(st.Room, now); } catch (Exception) { }
                        break;
                    }
                    if (st.Room is null || st.Room.RoomId != room.RoomId || !st.Live)
                    {
                        st.FirstSeen = now - TimeSpan.FromSeconds(Math.Min(room.AgeSeconds, 600)); st.EndedAt = null;
                        NewGame(room.RoomId, now);
                    }
                    st.Room = room; st.Live = true; st.LastSeen = now;
                    try { Snapshots.Note(room, now); } catch (Exception) { }
                    break;
                case RoomAnswer.NotInRoom:
                    if (st.Live) { st.Live = false; st.EndedAt = now; }
                    // [2026-12-11 room issues] the matchmaker no longer has the room but remembers why it failed: a stub with the seats'
                    // words, put onto the finished room this card still holds
                    if (room is not null && st.Room is not null && st.Room.RoomId == room.RoomId) st.Room = RoomIssueWire.Merge(st.Room, room);
                    break;
            }
        }
    }

    // [2026-11-22 drops] rooms a cab here reported as failed (room id → dropped seat keys + first named, if any), kept an hour
    private readonly ConcurrentDictionary<uint, DropMemo> _drops = new();
    private readonly object _dropLock = new();
    /// <summary>A cab here's failed-battle reports for one room: every blamed seat and, when knowable, who was first.</summary>
    internal readonly record struct DropMemo(HashSet<string> Pks, DateTimeOffset At, string? FirstPk);
    /// <summary>Tests: called instead of POST /tag/room/drop (card id, room id, reporter key, dropped keys).</summary>
    public Func<long, uint, string, IReadOnlyList<string>, Task<bool>>? DropReportOverride { get; set; }

    /// <summary>
    /// [2026-11-22 drops] The game on a cab here reported a failed online match (SaveFailedBattleLogOn: a player
    /// disconnected or a load failed). The room view ends at once and shows the post-match screen with the blamed seats
    /// marked "Dropped out", and the matchmaker is told (so the other players' Clients see it too). A normal end (a
    /// result saved, losers re-carding, winners carrying on) never comes through here. Nothing is saved; stats are untouched.
    /// </summary>
    public void FailedBattle(Exvs2.CardServer.Core.Game.FailedBattle f)
    {
        if (f.RoomId == 0 || f.PilotId == 0) return;
        if (_rt.Server?.Context.Cards.FindByPilot(f.PilotId) is { } reporterCardRecord)
            _endedPeerRttRooms[(reporterCardRecord.CardId, f.RoomId)] = Now();
        var now = Now();
        var reporter = SeatKeys.Pilot(f.RoomId, f.PilotId);
        var dropped = f.Blamed.Select(p => SeatKeys.Pilot(f.RoomId, p)).ToList();
        if (f.OwnFault) dropped.Add(reporter);
        dropped = dropped.Distinct().ToList();
        // The game's SaveFailedBattleLogOn has no per-seat disconnect time, frame or order: only my_fault_flag.
        // First = the only seat named in this Client's earliest report; a first report that names two or more stays unknown.
        lock (_dropLock)
        {
            _drops.AddOrUpdate(f.RoomId,
                _ => new DropMemo(dropped.ToHashSet(), now, dropped.Count == 1 ? dropped[0] : null),
                (_, old) => new DropMemo(old.Pks.Union(dropped).ToHashSet(), old.At, old.FirstPk));
            foreach (var kv in _drops) if (now - kv.Value.At > TimeSpan.FromHours(1)) _drops.TryRemove(kv.Key, out _);
        }
        long? reporterCard = null;
        var ctx = _rt.Server?.Context;
        foreach (var kv in _cards)
            lock (kv.Value)
            {
                if (kv.Value.Room is not { } r || r.RoomId != f.RoomId) continue;
                kv.Value.Room = WithLocalDrops(r);
                if (kv.Value.Live || kv.Value.EndedAt is null) { kv.Value.Live = false; kv.Value.EndedAt = now; }
                try { Snapshots.Note(kv.Value.Room, now); } catch (Exception) { }
            }
        foreach (var id in _p.Here.Active())
            if ((ctx?.Cards.FindById(id))?.PilotId == f.PilotId) { reporterCard = id; break; }
        if (reporterCard is not long cardId) return;
        if (DropReportOverride is { } o) { _ = o(cardId, f.RoomId, reporter, dropped); return; }
        if (_p.PresenceTarget(cardId) is not { } t) return;
        _ = Task.Run(async () =>
        {
            try { await Client.ReportDropAsync(t.Url, t.Secret, f.RoomId, reporter, dropped, _cts.Token); }
            catch (Exception) { }
        });
    }

    /// <summary>The room with the drops a cab here reported (ended "drop", blamed seats marked); unchanged otherwise.
    /// A firstDrop the matchmaker already sent wins; otherwise the earliest local one-seat report, or the only dropped seat.</summary>
    internal RoomSnap WithLocalDrops(RoomSnap room)
    {
        _drops.TryGetValue(room.RoomId, out var d);
        if (d.Pks is null && !room.Seats.Any(s => s.Dropped || s.FirstDrop)) return room;
        var local = d.Pks ?? new HashSet<string>();
        var seats = room.Seats.Select(s =>
            !s.Cpu && s.Pk is not null && local.Contains(s.Pk) && !s.Dropped ? s with { Dropped = true } : s).ToList();
        return room with { Ended = room.Ended ?? (local.Count > 0 ? "drop" : room.Ended), Seats = MarkFirst(seats, d.FirstPk) };
    }

    /// <summary>A later view of an ended room keeps the seats already marked as dropped, and who dropped first.</summary>
    private static RoomSnap KeepDrops(RoomSnap old, RoomSnap room)
    {
        var seats = room.Seats.Select(s =>
        {
            if (s.Pk is null) return s;
            var was = old.Seats.FirstOrDefault(o => o.Pk == s.Pk);
            if (was is null) return s;
            var dropped = s.Dropped || was.Dropped;
            var first = s.FirstDrop || was.FirstDrop;
            // [2026-12-11 room issues] words already known about the seat stay
            if (s.Issues is not { Count: > 0 } && was.Issues is { Count: > 0 }) s = s with { Issues = was.Issues, DeadKind = was.DeadKind, PairWith = was.PairWith };
            if (s.LoadExit is null && was.LoadExit is not null) s = s with { LoadExit = was.LoadExit };
            if (s.LoadExitCount is null && was.LoadExitCount is not null) s = s with { LoadExitCount = was.LoadExitCount };
            // [2026-12-13 room ipv6 tag] the PC's IPv6 flag stays once known
            if (s.Ipv6 is null && was.Ipv6 is not null) s = s with { Ipv6 = was.Ipv6 };
            return dropped || first ? s with { Dropped = dropped, FirstDrop = first } : s;
        }).ToList();
        var known = old.Seats.FirstOrDefault(s => s.FirstDrop)?.Pk ?? room.Seats.FirstOrDefault(s => s.FirstDrop)?.Pk;
        return room with { Seats = MarkFirst(seats, known) };
    }

    /// <summary>The first-drop key a cab here reported for this room, if the earliest report named exactly one seat.</summary>
    internal string? LocalFirstDrop(uint roomId) => _drops.TryGetValue(roomId, out var d) ? d.FirstPk : null;

    /// <summary>Matchmaker firstDrop wins; else a known first pk; else the only dropped human seat.</summary>
    internal static List<RoomSeat> MarkFirst(IReadOnlyList<RoomSeat> seats, string? firstPk)
    {
        var list = seats.ToList();
        var fromMm = list.FirstOrDefault(s => s.FirstDrop && s.Dropped && !s.Cpu)?.Pk;
        var pick = fromMm ?? firstPk;
        if (pick is null && list.Count(s => s.Dropped && !s.Cpu) == 1)
            pick = list.First(s => s.Dropped && !s.Cpu).Pk;
        return list.Select(s =>
        {
            var first = !s.Cpu && s.Dropped && s.Pk is not null && s.Pk == pick;
            return s.FirstDrop == first ? s : s with { FirstDrop = first };
        }).ToList();
    }

    private uint _pushedRoom;
    private DateTimeOffset _pushedAt;
    /// <summary>[2026-11-22] Tests: called instead of the tab hub when a new game starts.</summary>
    public Action<uint>? NewGameOverride { get; set; }

    /// <summary>[2026-11-22] A new game started on a cab here: open Current room tabs reload and come forward (once per
    /// room, however many cards here are in it).</summary>
    private void NewGame(uint roomId, DateTimeOffset now)
    {
        lock (_cards)
        {
            if (roomId == _pushedRoom && now - _pushedAt < TimeSpan.FromMinutes(10)) return;
            _pushedRoom = roomId; _pushedAt = now;
        }
        try { if (NewGameOverride is { } f) f(roomId); else _rt?.Tabs.NewRoom(); } catch (Exception) { }
    }

    /// <summary>Per-card state (copies), for the page.</summary>
    public IReadOnlyList<(long CardId, CardRoom Room)> Cards()
    {
        var list = new List<(long, CardRoom)>();
        foreach (var kv in _cards)
            lock (kv.Value)
                if (kv.Value.Room is not null)
                    list.Add((kv.Key, new CardRoom { Room = kv.Value.Room, SourceUrl = kv.Value.SourceUrl, FirstSeen = kv.Value.FirstSeen, LastSeen = kv.Value.LastSeen, Live = kv.Value.Live, EndedAt = kv.Value.EndedAt }));
        return list;
    }

    /// <summary>An opaque key per room sighting (the page opens itself once per key). Not the room id.</summary>
    public static string RoomKey(uint roomId, DateTimeOffset firstSeen) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"exvs2-room-view|{roomId}|{firstSeen.ToUnixTimeSeconds() / 600}")))[..12].ToLowerInvariant();

    // [2026-12-11 room issues] what the hooks of the cabs here last said about a room (relay state, FastRoomFail seats, IPv6), kept after the room ends
    private readonly ConcurrentDictionary<(uint Room, string Sk), HookRoomMemo> _hookMemo = new();
    private const int HookMemoMax = 32;

    /// <summary>Reads the hooks of the cabs here that sit in this live room and remembers what they say. Never throws.</summary>
    internal void NoteLocalHook(RoomSnap room, DateTimeOffset since, DateTimeOffset now)
    {
        try
        {
            var cabs = RelaySeatMarks.LocalCabFolders(room.RoomId, _rt.Games.List(), room.Seats.Select(x => x.Sk), now);
            foreach (var (sk, folder, state) in cabs)
            {
                var facts = HookRoomLog.Read(folder, since.LocalDateTime.AddSeconds(-30));
                var fails = facts.Fails.Where(f => f.At >= since.LocalDateTime.AddSeconds(-30)).ToList();
                _hookMemo.AddOrUpdate((room.RoomId, sk),
                    _ => new HookRoomMemo(now, sk, folder, state, fails, facts.HasIpv6),
                    (_, old) => new HookRoomMemo(now, sk, folder, state is not null && state.Relay != "none" ? state : old.State, fails.Count > 0 ? fails : old.Fails, facts.HasIpv6 ?? old.HasIpv6));
            }
            if (_hookMemo.Count > HookMemoMax)
                foreach (var k in _hookMemo.OrderBy(kv => kv.Value.At).Take(_hookMemo.Count - HookMemoMax).Select(kv => kv.Key).ToList()) _hookMemo.TryRemove(k, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    /// <summary>Tests: put what a hook said about a room straight into the memory.</summary>
    internal void InjectHookMemoForTest(uint roomId, HookRoomMemo memo) => _hookMemo[(roomId, memo.OwnSk)] = memo;

    /// <summary>The memos of this room. <paramref name="refresh"/> (a room that is over): look at each cab's log once more, because the
    /// last FastRoomFail line is often written after the last poll.</summary>
    internal IReadOnlyList<HookRoomMemo> HookMemos(uint roomId, DateTimeOffset since, bool refresh)
    {
        var list = new List<HookRoomMemo>();
        foreach (var kv in _hookMemo)
        {
            if (kv.Key.Room != roomId) continue;
            var m = kv.Value;
            if (refresh)
                try
                {
                    var facts = HookRoomLog.Read(m.Folder, since.LocalDateTime.AddSeconds(-30));
                    var fails = facts.Fails.Where(f => f.At >= since.LocalDateTime.AddSeconds(-30)).ToList();
                    m = m with { Fails = fails.Count > 0 ? fails : m.Fails, HasIpv6 = facts.HasIpv6 ?? m.HasIpv6 };
                    _hookMemo[kv.Key] = m;
                }
                catch (Exception) { }
            list.Add(m);
        }
        return list;
    }

    /// <summary>
    /// [2026-12-13 room ipv6 tag] Tells every matchmaker of a live room whether this PC has usable IPv6, once per own cab in the room, so every
    /// player of the room can see a "No IPv6" tag on a seat that had trouble. The hook's own word first (its "Ipv6Direct" log line), else this PC's
    /// network adapters; when neither can tell, nothing is sent (unknown). A yes / no only: never an address. Said again when it changes and every
    /// 20 s (a matchmaker keeps it for the room). Older matchmakers ignore it. Never throws.
    /// </summary>
    internal void MaybeReportIpv6(RoomSnap room, DateTimeOffset now)
    {
        if (room.RoomId == 0) return;
        var say = new List<(string Sk, bool Has)>();
        foreach (var m in HookMemos(room.RoomId, now, refresh: false))
        {
            var has = m.HasIpv6 ?? ClientRoomIssues.HostHasIpv6();
            if (has is not bool h) continue;
            var key = (room.RoomId, m.OwnSk);
            if (_v6Said.TryGetValue(key, out var was) && was.Has == h && now - was.At < V6SayEvery) continue;
            say.Add((m.OwnSk, h));
        }
        if (say.Count == 0) return;
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _cards)
        {
            if (kv.Value.Room?.RoomId is uint rid && rid != room.RoomId) continue;
            if (_p.PresenceTarget(kv.Key) is { } t) targets.TryAdd(t.Url, t.Secret);
        }
        if (targets.Count == 0 && Ipv6ReportOverride is null) return;
        foreach (var (sk, has) in say) _v6Said[(room.RoomId, sk)] = (has, now);
        foreach (var old in _v6Said.Where(x => now - x.Value.At > KeepFinished).Select(x => x.Key).ToList()) _v6Said.TryRemove(old, out _);
        foreach (var (url, secret) in targets)
        {
            if (Ipv6ReportOverride is { } o) { o(url, room.RoomId, say); continue; }
            var rid = room.RoomId;
            _ = Task.Run(async () =>
            {
                try { await Client.ReportPingsAsync(url, secret, rid, Array.Empty<(string, int, int?)>(), CancellationToken.None, null, null, say); }
                catch (Exception) { }
            });
        }
        if (Ipv6ReportOverride is { } ov && targets.Count == 0) ov("", room.RoomId, say);
    }

    /// <summary>[2026-11-21 live ping] P2P readings from local hook files (or a test override).</summary>
    public IReadOnlyDictionary<string, LivePing> HookPings(uint roomId)
    {
        if (HookPingsOverride is { } f) return f(roomId);
        try { return HookLiveStats.Collect(roomId, _rt.Games.List(), Now()); }
        catch (Exception) { return new Dictionary<string, LivePing>(); }
    }

    /// <summary>[2026-11-22 netcode panel] Live per-seat netcode numbers from local hook files (or a test override).</summary>
    public IReadOnlyDictionary<string, SeatNetLive> HookNet(uint roomId)
    {
        if (HookNetOverride is { } f) return f(roomId);
        try { return HookLiveStats.CollectNet(roomId, _rt.Games.List(), Now()); }
        catch (Exception) { return new Dictionary<string, SeatNetLive>(); }
    }

    /// <summary>The page shape of one seat's live netcode numbers (no serials, keys or addresses).</summary>
    public static object? LiveNetJson(SeatNetLive? x)
    {
        if (x is null) return null;
        static double? R1(float? v) => v is float f ? Math.Round(f, 1) : null;
        var n = x.Net;
        return new
        {
            local = x.Local,
            delay = x.Local ? x.Delay : null, startDelay = n?.Start, stalls180 = x.Local ? x.Stalls180 : null,
            stallFrames = n?.StallFrames, stallEvents = n?.StallEvents, stallsPerMin = R1(n?.StallsPerMin),
            fps = R1(n?.Fps), frameMs = R1(n?.FrameMs), frameMaxMs = R1(n?.FrameMaxMs), buffered = n?.Buffered,
            pacer = n?.Pacer, timeSync = n?.TimeSync, smartDelay = n?.SmartDelay, agreedStart = n?.Asd, redundancy = n?.Redundancy,
            rttMs = x.Rtt, maxRttMs = x.MaxRtt, jitterMs = x.Jitter,
            lossPercent = x.Loss is float l ? Math.Round(l, 2) : (double?)null, inputLossPercent = x.InputLoss is float il ? Math.Round(il, 2) : (double?)null,
            rescued = x.Rescued, resendMs = x.GameResendMs, reporters = x.Reporters,
        };
    }

    /// <summary>[2026-12-06 room data] The page shape of a cab at another Client: its own numbers as shared, plus the
    /// ping / loss the cabs here measure towards it.</summary>
    public static object SharedLiveJson(SeatLiveShared x, SeatNetLive? seen)
    {
        static double? R1(float? v) => v is float f ? Math.Round(f, 1) : null;
        return new
        {
            local = false, shared = true,
            delay = x.Delay, startDelay = x.StartDelay, stallFrames = x.StallFrames, stallEvents = x.StallEvents,
            rttMs = seen?.Rtt, maxRttMs = seen?.MaxRtt, jitterMs = seen?.Jitter,
            lossPercent = seen?.Loss is float l ? Math.Round(l, 2) : x.LossPercent,
            inputLossPercent = seen?.InputLoss is float il ? Math.Round(il, 2) : (double?)null,
            fps = (double?)null, frameMs = R1(null), reporters = seen?.Reporters ?? 0,
        };
    }

    /// <summary>Records this room's local cabs on the background poll, independently of any open page.</summary>
    public void SampleDelays(uint roomId)
    {
        var now = Now();
        Delays.ForgetOlderThan(now, KeepFinished);
        if (roomId == 0) return;
        IReadOnlyList<GameFolderEntry> folders;
        try { folders = _rt.Games.List(); }
        catch (Exception ex) { NoteWatchFailure("listing cabs for delay measurements", ex); return; }
        var seats = Cards().Where(c => c.Room.Live && c.Room.Room?.RoomId == roomId)
            .SelectMany(c => c.Room.Room!.Seats).Select(s => s.Sk);
        foreach (var (_, folder, _) in RelaySeatMarks.LocalCabFolders(roomId, folders, seats, now))
        {
            var snap = HookLiveStats.Read(folder, now);
            if (snap?.Delay is int d && HookLiveStats.InBattle(snap.Phase))
                Delays.Sample(roomId, folder, d, now);
        }
    }

    /// <summary>
    /// Posts fresh game pings at most once a second per room, to every matchmaker a card of this room is on
    /// ([2026-12-04] a cross-server room has seats on more than one server; each one shows the pings to its own Clients).
    /// </summary>
    /// <param name="net">[2026-12-06 room data] live netcode numbers: this Client's own cabs' delay and stalls go along ("self").</param>
    /// <param name="relay">[2026-12-09 relay indicator] this Client's own cabs' relay use: seat key and the relay slots of the peers each reaches through the relay.</param>
    public void MaybeReportPings(uint roomId, IReadOnlyDictionary<string, LivePing> hook, IReadOnlyDictionary<string, SeatNetLive>? net = null,
        IReadOnlyList<(string Sk, IReadOnlyList<int> Slots)>? relay = null)
    {
        relay ??= Array.Empty<(string, IReadOnlyList<int>)>();
        var now = Now();
        if (roomId == 0) return;
        if (_lastPingReport.TryGetValue(roomId, out var last) && now - last < TimeSpan.FromSeconds(1)) return;
        var seats = hook.Where(kv => kv.Value.Source == LivePingSource.Game && kv.Value.Ms is int)
            .Select(kv => (kv.Key, kv.Value.Ms!.Value, kv.Value.MaxMs)).ToList();
        var self = SelfLive(net);
        if (seats.Count == 0 && self.Count == 0 && relay.Count == 0) return;
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _cards)
        {
            if (kv.Value.Room?.RoomId is uint rid && rid != roomId) continue;
            if (_p.PresenceTarget(kv.Key) is { } t) targets.TryAdd(t.Url, t.Secret);
        }
        if (targets.Count == 0) return;
        _lastPingReport[roomId] = now;
        foreach (var old in _lastPingReport.Where(x => now - x.Value > KeepFinished).Select(x => x.Key).ToList()) _lastPingReport.TryRemove(old, out _);
        foreach (var (url, secret) in targets)
        {
            if (PingReportOverride is not null || SelfReportOverride is not null || RelayReportOverride is not null)
            {
                if (seats.Count > 0) PingReportOverride?.Invoke(url, roomId, seats.Count);
                if (self.Count > 0) SelfReportOverride?.Invoke(url, roomId, self.Count);
                if (relay.Count > 0) RelayReportOverride?.Invoke(url, roomId, relay);
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await Client.ReportPingsAsync(url, secret, roomId, seats, CancellationToken.None, self, relay); }
                catch (Exception) { }
            });
        }
    }

    // [2026-12-13 ping limit] the newest pre-battle report already sent per (room, local pilot, matchmaker)
    // [2026-12-21 ping filters] marked only once that matchmaker took it (or after PreBattleTries tries), not before the post
    private readonly ConcurrentDictionary<(uint Room, uint Pilot, string Url), DateTimeOffset> _preSaid = new();
    private readonly ConcurrentDictionary<(uint Room, uint Pilot, string Url), Task> _preBusy = new();
    private readonly ConcurrentDictionary<(uint Room, uint Pilot, string Url, DateTimeOffset At), int> _preFails = new();
    internal const int PreBattleTries = 3;
    /// <summary>[2026-12-13 ping limit] Tests: called instead of posting a cab's pre-battle pings (server url, room id, reporter key, seat key and ms).</summary>
    public Action<string, uint, string, IReadOnlyList<(string Sk, int RttMs)>>? PreBattleReportOverride { get; set; }
    /// <summary>[2026-12-21 ping filters] Tests: called instead of the real post (url, secret, room id, reporter key, pings); returns whether the matchmaker took it.</summary>
    public Func<string, string, uint, string, IReadOnlyList<(string Sk, int RttMs)>, Task<bool>>? PreBattlePostOverride { get; set; }
    /// <summary>Tests: the pre-battle store to read instead of the running card server's.</summary>
    public PreBattleStore? PreBattleOverride { get; set; }

    /// <summary>
    /// [2026-12-13 ping limit] Tells every matchmaker of a live room the game's own pre-battle ping (CheckCommunication) from each local
    /// pilot's cab to the other seats, once per new check, so the matchmaker can keep players whose ping can never pass the game's limit
    /// out of the same room. Per-room keys and milliseconds only. Older matchmakers take it as an ordinary ping sample. Never throws.
    /// </summary>
    internal void MaybeReportPreBattle(uint roomId, IReadOnlyList<uint> pilots, DateTimeOffset since) => _ = ReportPreBattleAsync(roomId, pilots, since);

    /// <summary>[2026-12-21 ping filters] <see cref="MaybeReportPreBattle"/>, finishing when this round's posts are done. Called from the
    /// background room check too (not only while a room view is open); a post a matchmaker did not take is tried again next round.</summary>
    internal Task ReportPreBattleAsync(uint roomId, IReadOnlyList<uint> pilots, DateTimeOffset since)
    {
        var posts = new List<Task>();
        try
        {
            var store = PreBattleOverride ?? _rt?.Server?.Context?.Game.PreBattle;
            if (store is null || roomId == 0) return Task.CompletedTask;
            var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _cards)
            {
                if (kv.Value.Room?.RoomId is uint rid && rid != roomId) continue;
                if (_p?.PresenceTarget(kv.Key) is { } t) targets.TryAdd(t.Url, t.Secret);
            }
            if (targets.Count == 0 && PreBattleReportOverride is null) return Task.CompletedTask;
            foreach (var pid in pilots.Distinct())
            {
                if (store.Of(pid, since) is not { } rep) continue;
                var pk = SeatKeys.Pilot(roomId, pid);
                if (PreBattleReportOverride is { } o)
                {
                    if (_preSaid.TryGetValue((roomId, pid, ""), out var seen) && seen >= rep.At) continue;
                    var r = store.PeerRtts(roomId, pid, since);
                    if (r is null || r.Count == 0) continue;
                    _preSaid[(roomId, pid, "")] = rep.At;
                    o("", roomId, pk, r);
                    continue;
                }
                foreach (var (url, secret) in targets)
                {
                    var key = (roomId, pid, url);
                    if (_preSaid.TryGetValue(key, out var at) && at >= rep.At) continue;
                    var rtts = store.PeerRtts(roomId, pid, since);
                    if (rtts is null || rtts.Count == 0) break;
                    // a post already on its way (from the background round or a room view) is waited for, not sent twice
                    if (_preBusy.TryGetValue(key, out var going)) { posts.Add(going); continue; }
                    var checkAt = rep.At;
                    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!_preBusy.TryAdd(key, gate.Task)) { if (_preBusy.TryGetValue(key, out going)) posts.Add(going); continue; }
                    posts.Add(gate.Task);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var ok = false;
                            try
                            {
                                ok = PreBattlePostOverride is { } post ? await post(url, secret, roomId, pk, rtts)
                                    : await Client.ReportPingsAsync(url, secret, roomId, Array.Empty<(string, int, int?)>(), CancellationToken.None, pk: pk, preBattle: rtts);
                            }
                            catch (Exception) { }
                            if (ok || _preFails.AddOrUpdate((roomId, pid, url, checkAt), 1, (_, n) => n + 1) >= PreBattleTries)
                            {
                                _preSaid[key] = checkAt;
                                _preFails.TryRemove((roomId, pid, url, checkAt), out _);
                            }
                        }
                        finally { _preBusy.TryRemove(key, out _); gate.TrySetResult(); }
                    });
                }
            }
            var now = Now();
            foreach (var old in _preSaid.Where(x => now - x.Value > KeepFinished).Select(x => x.Key).ToList()) _preSaid.TryRemove(old, out _);
            foreach (var old in _preFails.Keys.Where(x => now - x.At > KeepFinished).ToList()) _preFails.TryRemove(old, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return Task.WhenAll(posts);
    }

    /// <summary>[2026-12-06 room data] This Client's own cabs' live numbers (serial key → delay, start delay, stalls).</summary>
    internal static List<(string Sk, SeatLiveShared Live)> SelfLive(IReadOnlyDictionary<string, SeatNetLive>? net)
    {
        var list = new List<(string, SeatLiveShared)>();
        if (net is null) return list;
        foreach (var kv in net)
        {
            var x = kv.Value;
            if (!x.Local) continue;
            var live = new SeatLiveShared(x.Delay, x.Net?.Start, x.Net?.StallEvents ?? x.Stalls180, x.Net?.StallFrames, null);
            if (live.Delay is null && live.StallEvents is null && live.StallFrames is null && live.StartDelay is null) continue;
            list.Add((kv.Key, live));
        }
        return list;
    }

    /// <summary>
    /// [2026-12-04] Labels of the saved servers that cards at this Client are on but can't ask about rooms (invite-only with no
    /// key yet, or no key saved). Their rooms show no players until a key is added.
    /// </summary>
    public IReadOnlyList<string> NoKeyServers()
    {
        var labels = new List<string>();
        foreach (var id in _p.Here.Active().Take(MaxCards))
            if (_p.PresenceBlockedLabel(id) is { } l && !labels.Contains(l, StringComparer.Ordinal)) labels.Add(l);
        return labels;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        lock (_relayGate)
        {
            foreach (var id in _pairLeases.Keys.ToList()) ForgetRelay(id, "room watch stopped");
            UpdateRelayGrants();
        }
        _cts.Dispose();
    }
}

/// <summary>
/// [2026-11-20 current room] The Current room page (/room), its JSON (/api/room/current) and the post-match summary of a
/// match-history row (/api/card/match/{id}/net). The operator sees every room a card in here is in; a signed-in card
/// owner sees only their own. No ids, serials or addresses: names (hidden players stay hidden), servers, regions,
/// connection bars and words, suits and the game's own network numbers.
/// </summary>
public static class ClientCurrentRoom
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var p = rt.Parity;
        var store = new MatchNetStore(ctx.Db);

        app.MapGet("/room", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("room.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/room.js", () => ClientWeb.Static(ClientWeb.Asset("room.js"), "text/javascript; charset=utf-8"));

        app.MapGet("/api/room/current", (HttpContext h, int? lite) =>
        {
            var op = sec.Operator(h);
            var me = op ? null : sec.OwnerSession(h);
            if (!op && me is null) throw new ApiException(401, "signed_out", "Sign in with your card first (or use this PC).");
            var labels = SuitNames.WithAllSuits(rt, FlairLabels.Load(rt.Config.DataDir));
            var rooms = Build(rt, ctx, store, me?.CardId, lite == 1, labels);
            // [2026-12-10 room card clarity] the live state on top: "searching" while a card here searches again after a room
            var you = SearchingNow(rt, me?.CardId);
            return Results.Json(new { autoOpen = p.Settings.RoomAutoOpen, operatorView = op, presence = p.Settings.PlayerList, unsupported = p.Room.Unsupported, noKeyServers = op ? p.Room.NoKeyServers() : Array.Empty<string>(), you, rooms, labels = lite == 1 ? null : labels }, Json);
        });

        // the signed-in owner's match-history row → that match's post-match summary (operator: any card's row)
        app.MapGet("/api/card/match/{resultId:long}/net", (HttpContext h, long resultId) =>
        {
            var op = sec.Operator(h);
            var me = sec.OwnerSession(h);
            if (me is null && !op) throw new ApiException(401, "signed_out", "Sign in with your card first.");
            var row = store.Get(resultId, me?.CardId);
            if (row is null) throw new ApiException(404, "not_found", "That match isn't in your history, or it wasn't an online match.");
            var labels = SuitNames.WithAllSuits(rt, FlairLabels.Load(rt.Config.DataDir));
            var sum = Summary(ctx, store, rt, row, rt.Parity.Hidden.IsHidden, op && me is null);
            return Results.Json(new { resultId, summary = SummaryJson(sum, labels) }, Json);
        });
    }

    /// <summary>The summary of a ledger row, with the room view remembered for its match (if any). A card at this Client
    /// that hides from the player list shows as "Hidden player" to everyone but itself (and the operator).</summary>
    internal static MatchNet.Summary Summary(ServerContext ctx, MatchNetStore store, ClientRuntime rt, MatchNetStore.Row row, Func<long, bool> hidden, bool operatorView)
    {
        var sib = store.Siblings(row).Where(r => r.ResultId != row.ResultId).Select(r => r.Report).ToList();
        var snap = rt.Parity.Room.Snapshots.Find(row.Report.RoomId, row.PlayedAtUnix);
        var seats = snap?.Seats.Select(s => s.Info()).ToList() ?? new List<MatchNet.SeatInfo>();
        var names = new Dictionary<uint, string?>();
        string? NameOf(uint pilot)
        {
            if (pilot == 0) return null;
            if (names.TryGetValue(pilot, out var n)) return n;
            var c = ctx.Cards.FindByPilot(pilot);
            if (c is null) return names[pilot] = null;
            if (!operatorView && c.CardId != row.CardId && hidden(c.CardId)) return names[pilot] = "Hidden player";
            return names[pilot] = PlayerListClient.CleanName(c.Name) ?? "Card here";
        }
        var all = new List<MatchNet.Report> { row.Report }; all.AddRange(sib);
        // [2026-12-06 room data] the other players' own numbers, shared by their Clients through the matchmaker
        IReadOnlyList<SharedReport> shared;
        try { shared = rt.Parity.Room.SharedReports.ForRoom(row.Report.RoomId); } catch (Exception) { shared = Array.Empty<SharedReport>(); }
        var overlays = HookOverlays(rt, row.Report.RoomId, seats, all);
        foreach (var report in all)
        {
            if (report.PilotId == 0 || report.PlayedAt == 0) continue;
            var pk = SeatKeys.Pilot(report.RoomId, report.PilotId);
            if (overlays.TryGetValue(pk, out var current) && current.Min is not null && current.Max is not null) continue;
            // A later hook snapshot can lose the serial prefix. Recover only this exact result's saved delay metadata,
            // not the shared copy's game input delay, stalls, start delay, battle stats or links. The saved copy must
            // come from this seat's own cab (same player key and same cab key), so another cab's range is never borrowed.
            var ownSk = seats.FirstOrDefault(x => x.PilotKey == pk)?.SerialKey;
            if (string.IsNullOrEmpty(ownSk)) continue;
            var saved = shared.LastOrDefault(s => s.Pk == pk && s.Sk == ownSk && s.Revenge == report.Revenge
                && s.PlayedAt > 0 && (ulong)s.PlayedAt == report.PlayedAt
                && s.Net is { DelayMin: >= 0 and <= 32, DelayMax: >= 0 and <= 32, DelaySource: "adaptive" or "fixed" } n
                && n.DelayMin <= n.DelayMax
                && (n.DelayAvg is null || double.IsFinite(n.DelayAvg.Value) && n.DelayAvg >= n.DelayMin && n.DelayAvg <= n.DelayMax));
            if (saved?.Net is not { DelaySource: { } source } delay) continue;
            var label = delay.DelayLabel;
            if (string.IsNullOrWhiteSpace(label))
                label = HookDelayStats.Label(new HookDelay(delay.DelayMin, delay.DelayMax, delay.DelayAvg,
                    null, null, null, null, null, null, null, source == "adaptive"));
            overlays[pk] = new(delay.DelayMin, delay.DelayMax, delay.DelayAvg, label, source);
        }
        return MatchNet.WithHookDelay(MatchNet.Summarize(row.Report, sib, NameOf, seats, shared), overlays);
    }

    /// <summary>Hook / keyDelay delay labels for local cabs, keyed by the matchmaker's per-room pilot key.</summary>
    internal static Dictionary<string, MatchNet.HookDelayOverlay> HookOverlays(ClientRuntime rt, uint roomId, IReadOnlyList<MatchNet.SeatInfo> seats, IReadOnlyList<MatchNet.Report> reports)
    {
        var byPk = new Dictionary<string, MatchNet.HookDelayOverlay>(StringComparer.Ordinal);
        IReadOnlyList<GameFolderEntry> folders;
        try { folders = rt.Games.List(); } catch (Exception) { return byPk; }
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f.Path)) continue;
            int? keyDelay = null;
            try { keyDelay = rt.Games.State(f.Id).DevOptions?.KeyDelay; } catch (GameFolderException) { }
            string? pk = null;
            var serial = HookLiveStats.FolderFullSerial(f.Path);   // config.ini may hold only the short serial
            if (serial is not null)
            {
                var sk = SeatKeys.Serial(roomId, serial);
                pk = seats.FirstOrDefault(s => s.SerialKey == sk)?.PilotKey;
            }
            if (pk is null) continue;
            int? reported = null, stalls = null, stallFrames = null;
            var mine = reports.FirstOrDefault(r => r.PilotId != 0 && SeatKeys.Pilot(roomId, r.PilotId) == pk);
            if (mine?.Net is { } vn)
            { reported = (int)vn.InputDelay; stalls = (int)vn.Stalls; stallFrames = (int)vn.StallFrames; }
            var live = rt.Parity.Room.Delays.ForFolder(roomId, f.Path);
            DateTimeOffset? playedAt = mine is { PlayedAt: > 0 } pm ? DateTimeOffset.FromUnixTimeSeconds((long)pm.PlayedAt) : null;
            var d = HookDelayStats.ForMatch(f.Path, reported, stalls, stallFrames, live, keyDelay, playedAt);
            bool? netActive = null;
            try { netActive = rt.Parity.NetGate.Check(f).NetActive; } catch (Exception) { }
            byPk[pk] = HookDelayStats.Overlay(d, netActive);
        }
        return byPk;
    }

    internal static object SummaryJson(MatchNet.Summary s, FlairLabels.Labels labels) => new
    {
        hasNetwork = s.HasNetwork,
        note = s.Note,
        playedAt = (long)s.PlayedAt,
        s.Win,
        s.Mode,
        s.Reporters,
        players = s.Players.Select(x => new
        {
            x.Key, x.Team, x.You, x.Here, x.Cpu, x.Name, x.Hidden, x.SuitId, suitName = Suit(labels, x.SuitId), x.Server, x.Region, x.Bars, x.Connection,
            net = x.Net, x.WorstRtt, x.WorstMaxRtt, x.WorstLossPercent, battle = x.Battle,
        }),
        elapsedSeconds = s.ElapsedSeconds,
        hasBattle = s.HasBattle,
        links = s.Links,
        flags = s.Flags,
        info = s.Info ?? Array.Empty<string>(),
        sharedReports = s.SharedReports,
    };

    private static string Suit(FlairLabels.Labels l, uint id) => SuitNames.Label(l.Suits, id);

    /// <summary>[2026-12-08 player list] See <see cref="HookLiveStats.IsFormingRoom"/>. Never throws.</summary>
    internal static bool FormingRoom(ClientRuntime rt, RoomSnap snap, DateTimeOffset now)
    {
        try { return HookLiveStats.IsFormingRoom(snap.RoomId, rt.Games.List(), snap.Seats.Select(x => x.Sk), now); }
        catch (Exception) { return false; }
    }

    /// <summary>[2026-12-16 player list] See <see cref="HookLiveStats.IsEveryoneIn"/>. Never throws.</summary>
    internal static bool EveryoneIn(ClientRuntime rt, RoomSnap snap, DateTimeOffset now)
    {
        try { return HookLiveStats.IsEveryoneIn(snap.RoomId, rt.Games.List(), snap.Seats.Select(x => x.Sk), now); }
        catch (Exception) { return false; }
    }

    /// <summary>[2026-12-09 relay indicator] The cabs here that are live in this room, with their hooks' relay state. Never throws.</summary>
    internal static List<(string OwnSk, HookRelayGrant.State? State)> RelayCabsFor(ClientRuntime rt, RoomSnap snap, DateTimeOffset now)
    {
        try { return RelaySeatMarks.LocalCabs(snap.RoomId, rt.Games.List(), snap.Seats.Select(x => x.Sk), now); }
        catch (Exception) { return new List<(string OwnSk, HookRelayGrant.State? State)>(); }
    }

    /// <summary>A seat's key for <see cref="GameTeams"/>: its pilot key, or "cpu:" and its place in the room (by reference).</summary>
    private static string SeatId(IReadOnlyList<RoomSeat> seats, RoomSeat s)
    {
        if (s.Pk is not null) return s.Pk;
        for (var i = 0; i < seats.Count; i++) if (ReferenceEquals(seats[i], s)) return "cpu:" + i.ToString(CultureInfo.InvariantCulture);
        return "cpu:?";
    }

    /// <summary>
    /// [2026-12-04 EXV-144] Team 1 / 2 per seat from the saved game result ("yours" = team 1), or null when any human seat can't be
    /// matched to the result. CPU seats fill the team that still has room.
    /// </summary>
    internal static Dictionary<string, int>? GameTeams(IReadOnlyList<RoomSeat> seats, MatchNet.Summary? sum)
    {
        if (sum is null || seats.Count == 0) return null;
        var byPk = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in sum.Players)
            if (p.Pk is { } pk && (p.Team == "yours" || p.Team == "theirs")) byPk[pk] = p.Team == "yours" ? 1 : 2;
        var humans = seats.Where(x => !x.Cpu).ToList();
        if (humans.Count == 0 || humans.Any(x => x.Pk is null || !byPk.ContainsKey(x.Pk))) return null;
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var h in humans) map[h.Pk!] = byPk[h.Pk!];
        var half = Math.Max(1, (seats.Count + 1) / 2);
        foreach (var c in seats.Where(x => x.Cpu))
        {
            var t = map.Values.Count(v => v == 1) < half ? 1 : 2;
            map[SeatId(seats, c)] = t;
        }
        if (map.Values.Count(v => v == 1) > half || map.Values.Count(v => v == 2) > half) return null;
        return map;
    }

    /// <summary>[2026-12-14 prepare check] The game's own connection-check result (CheckCommunication udp_hp_result) from the newest
    /// report of a cab here inside this room's time (from when it was first seen to a little after it was last seen).
    /// Null when no cab here sent one for this room.</summary>
    internal static int? PrepareCheckOf(ServerContext ctx, IEnumerable<uint> localPilots, DateTimeOffset firstSeen, DateTimeOffset lastSeen)
    {
        PreBattleStore.Report? newest = null;
        foreach (var pid in localPilots)
        {
            if (ctx.Game.PreBattle.Of(pid, firstSeen) is not { } r) continue;
            if (r.At > lastSeen + TimeSpan.FromSeconds(30)) continue;
            if (newest is null || r.At > newest.At) newest = r;
        }
        return newest is null || newest.UdpHp < 0 ? null : newest.UdpHp;
    }

    /// <summary>
    /// [2026-12-10 room card clarity] What the cards here are doing right now, for the line on top of the Current room page:
    /// <c>{ state: "searching" }</c> when a card in a cab here (the signed-in owner's card, for a card owner) is searching for a
    /// match, from the matchmaker's presence reply (<c>search</c>, the same sign that speeds up the presence heartbeat).
    /// Null when nobody here is searching, or when the matchmaker doesn't say. The presence reply carries no count of the
    /// players waiting in that search, so no "3 of 4" is sent and the page writes "Searching" alone.
    /// A card that is in a live room is not searching.
    /// </summary>
    internal static object? SearchingNow(ClientRuntime rt, long? onlyCard)
    {
        try
        {
            var p = rt.Parity;
            var watch = p.Room;
            var inLiveRoom = new HashSet<long>();
            foreach (var (id, room) in watch.Cards()) if (room.Live) inLiveRoom.Add(id);
            foreach (var id in p.Here.Active())
            {
                if (onlyCard is long only && id != only) continue;
                if (inLiveRoom.Contains(id)) continue;
                if (watch.LocallySearching(id)) return new { state = "searching" };
                if (p.ConnStatus.TryGetValue(id, out var r) && r.Search is not null)
                    // [2026-12-10 room outcome] the server's own count of the compatible humans waiting (older servers: none)
                    return r.Queue is { } q ? new { state = "searching", humans = q.Humans, needed = q.Needed } : new { state = "searching" };
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
        return null;
    }

    /// <summary>[2026-12-10 room card clarity] True for a room that is over, has no saved battle result from any card here and
    /// was not ended by a player dropping out (that one is "Match cancelled").</summary>
    internal static bool NeverStarted(bool live, string? ended, object? summary, int droppedSeats, string? endReason = null)
    {
        if (live) return false;
        // [2026-12-10 room outcome] the matchmaker says why the room ended: it wins over the no-result guess
        if (endReason is "played") return false;
        if (endReason is "failed" or "noshow") return true;
        return summary is null && ended != "drop" && droppedSeats == 0;
    }

    /// <summary>[2026-12-10 room outcome] The end reason of a room on this page: the room view's own word, else what the presence
    /// reply said about a card here's last room (<c>lastRoom</c>), matched by room id. Null = unknown.</summary>
    internal static string? EndReasonOf(uint roomId, IEnumerable<string?> fromViews, ClientParity p, IEnumerable<long> cardIds)
    {
        foreach (var v in fromViews) if (RoomOutcomeWire.Reasons.Contains(v ?? "")) return v;
        foreach (var id in cardIds)
            if (p.ConnStatus.TryGetValue(id, out var r) && r.LastRoom is { } l && l.RoomId == roomId) return l.Reason;
        return null;
    }

    /// <summary>The rooms for the page: one entry per room (cards in the same room share it), live first, newest first.</summary>
    internal static List<object> Build(ClientRuntime rt, ServerContext ctx, MatchNetStore store, long? onlyCard, bool lite, FlairLabels.Labels labels)
    {
        var watch = rt.Parity.Room;
        var states = watch.Cards().Where(x => onlyCard is null || x.CardId == onlyCard).ToList();
        var groups = states.GroupBy(x => (x.Room.Room!.RoomId, Key: CurrentRoomWatch.RoomKey(x.Room.Room!.RoomId, x.Room.FirstSeen)));
        var output = new List<(bool Live, DateTimeOffset At, object View)>();
        foreach (var g in groups)
        {
            var newest = g.OrderByDescending(x => x.Room.LastSeen).First();
            var snap = newest.Room.Room!;
            var live = g.Any(x => x.Room.Live);
            // [2026-11-22 drops] the match ended because a player dropped out (any card's view says so): marked seats from all views
            var ended = g.Select(x => x.Room.Room!.Ended).FirstOrDefault(e => e is not null);
            // [2026-12-10 room outcome] why it ended (the room view, else the presence reply's lastRoom of a card here)
            var endReason = EndReasonOf(snap.RoomId, g.Select(x => x.Room.Room!.EndReason), rt.Parity, g.Select(x => x.CardId));
            var droppedPks = g.SelectMany(x => x.Room.Room!.Seats).Where(x => x.Dropped && x.Pk is not null).Select(x => x.Pk!).ToHashSet();
            var firstFromViews = g.SelectMany(x => x.Room.Room!.Seats).Where(x => x.FirstDrop && x.Pk is not null).Select(x => x.Pk!).Distinct().ToList();
            string? firstPk = firstFromViews.Count == 1 ? firstFromViews[0] : null;
            if (firstPk is null && watch.LocalFirstDrop(snap.RoomId) is { } localFirst) firstPk = localFirst;
            if (firstPk is null && droppedPks.Count == 1) firstPk = droppedPks.First();
            var first = g.Min(x => x.Room.FirstSeen);
            if (lite)
            {
                output.Add((live, first, new { key = g.Key.Key, state = live ? "live" : "finished", ageSeconds = Math.Round((watch.Now() - first).TotalSeconds) }));
                continue;
            }
            var peerLinks = live ? watch.PeerLinks(snap, first)
                : Array.Empty<LivePeerLinkHealth.Link>();
            var cards = g.Select(x => (x.CardId, Card: ctx.Cards.FindById(x.CardId))).Where(x => x.Card is not null).ToList();
            var localPk = cards.Where(x => x.Card!.PilotId != 0).ToDictionary(x => SeatKeys.Pilot(snap.RoomId, x.Card!.PilotId), x => x);
            // [2026-11-22 partner names] A card in at a cab here can sit in this room without its own server reporting the
            // room: in a cross-server pair the room is held by the LEADER's server, so the partner's server answers "not in
            // a room" and the leader's server has no presence (name, class, connection) for the partner. Its seat then came
            // through with no name and showed as "Player". Match such seats to the cards in here by pilot key.
            foreach (var id in rt.Parity.Here.Active())
            {
                if (onlyCard is not null && id != onlyCard) continue;
                if (cards.Any(x => x.CardId == id)) continue;
                var card = ctx.Cards.FindById(id);
                if (card is null || card.PilotId == 0) continue;
                var k = SeatKeys.Pilot(snap.RoomId, card.PilotId);
                if (snap.Seats.Any(s => s.Pk == k)) localPk.TryAdd(k, (id, card));
            }

            // the newest saved result of this room from any card in it → the post-match numbers
            MatchNet.Summary? sum = null; long? resultId = null;
            var rows = cards.Select(x => store.Latest(x.CardId, first.ToUnixTimeSeconds() - 120)).Where(r => r is not null && r.Report.RoomId == snap.RoomId).ToList();
            if (rows.Count > 0)
            {
                var pick = rows.OrderByDescending(r => r!.ResultId).First()!;
                sum = Summary(ctx, store, rt, pick, rt.Parity.Hidden.IsHidden, onlyCard is null);
                resultId = pick.ResultId;
            }
            var sides = snap.Seats.Select(s => s.Side).Distinct().OrderBy(x => x).ToList();
            // [2026-12-04 EXV-144] Once a result is saved, teams come from the game: in a class solo room the game doesn't keep
            // the matchmaker's groups as teams. Before that (or when a seat can't be matched) the matchmaker's groups are shown.
            var gameTeam = GameTeams(snap.Seats, sum);
            var hook = live ? watch.HookPings(snap.RoomId) : (IReadOnlyDictionary<string, LivePing>)new Dictionary<string, LivePing>();
            var hookNet = live ? watch.HookNet(snap.RoomId) : (IReadOnlyDictionary<string, SeatNetLive>)new Dictionary<string, SeatNetLive>();
            // [2026-12-09 relay indicator] the cabs here that are in this room, with their hooks' relay state: shown here, and reported to every server of the room
            var relayCabs = live ? RelayCabsFor(rt, snap, watch.Now()) : new List<(string OwnSk, HookRelayGrant.State? State)>();
            var relayReports = RelaySeatMarks.Reports(relayCabs);
            if (live && (hook.Count > 0 || hookNet.Values.Any(x => x.Local) || relayReports.Count > 0)) watch.MaybeReportPings(snap.RoomId, hook, hookNet, relayReports);
            // [2026-12-06 room data] a cab here: its own worst cab-to-cab ping (what its hook measures towards the others)
            var ownSks = hookNet.Where(kv => kv.Value.Local).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
            var worstPeer = hook.Where(kv => !ownSks.Contains(kv.Key) && kv.Value.Ms is int).Select(kv => kv.Value).ToList();
            // [2026-11-22] before the result: picked suits and the game's own pre-battle RTT from the cabs here (CheckCommunication)
            // [2026-12-13 ping limit] also on a finished room: the Game ping column and "Ping too high" need it after the room is gone
            var localPilots = cards.Where(x => x.Card!.PilotId != 0).Select(x => x.Card!.PilotId).ToList();
            var preSince = first - TimeSpan.FromMinutes(3);
            var preAll = ctx.Game.PreBattle.ForRoom(snap.RoomId, localPilots, preSince);
            var pre = (Suits: live ? preAll.Suits : new Dictionary<string, uint>(), preAll.Rtt);
            var overLimit = ctx.Game.PreBattle.OverLimit(snap.RoomId, localPilots, preSince, ctx.Game.PingLimitMs);
            if (live) watch.MaybeReportPreBattle(snap.RoomId, localPilots, preSince);
            uint PreOf(Dictionary<string, uint> d, RoomSeat s) => (s.Pk is not null && d.TryGetValue(s.Pk, out var a) ? a : 0) is var v && v != 0 ? v : (s.Sk is not null && d.TryGetValue(s.Sk, out var b) ? b : 0);
            // [2026-12-09 relay indicator] seats on the relay: what the matchmaker says, plus what the hooks of the cabs here say
            var relayMarks = live && relayCabs.Count > 0 ? RelaySeatMarks.Marked(snap.Seats, relayCabs) : new HashSet<string>(StringComparer.Ordinal);
            // [2026-12-11 room issues] who had trouble and why: the matchmaker's per-seat words (every view of the room), plus what the
            // hooks here saw (kept after the room is gone, so an older matchmaker still gets an answer). IPv6 of this PC for the advice line.
            var memos = watch.HookMemos(snap.RoomId, first, refresh: !live);
            // The final report may follow the last poll, but later rooms' failures must not be attached here.
            var hookUntil = live ? watch.Now() : g.Max(x => x.Room.LastSeen).AddSeconds(5);
            memos = memos.Select(m => m with
            {
                Fails = m.Fails.Where(f => f.At >= first.LocalDateTime && f.At <= hookUntil.LocalDateTime).ToList(),
            }).ToList();
            var v6 = ClientRoomIssues.V6State(memos);
            var (localIssues, unmatchedLocal) = ClientRoomIssues.LocalIssues(snap, memos);
            var serverIssues = g.SelectMany(x => x.Room.Room!.Seats).Where(x => x.Pk is not null && x.Issues is { Count: > 0 }).GroupBy(x => x.Pk!)
                .ToDictionary(x => x.Key, x => (Codes: x.SelectMany(y => y.Issues!).Distinct().ToList(), Kind: x.Select(y => y.DeadKind).FirstOrDefault(k => k is not null),
                    PairWith: x.Select(y => y.PairWith).FirstOrDefault(k => k is not null)));
            // [2026-12-16 load exit] a saved result, or the server saying the match was played, is not "quit during loading"
            var playedMatch = endReason == "played" || sum is not null;
            var issuesOn = !playedMatch || ended == "drop";
            var loadLines = new List<ClientRoomIssues.SeatIssue>();
            // [2026-12-14 prepare check] the newest connection-check result a cab here sent for this room (null = none)
            var prepareHp = PrepareCheckOf(ctx, localPilots, first, g.Max(x => x.Room.LastSeen));
            var lastRelayMarks = !live && memos.Count > 0 ? RelaySeatMarks.Marked(snap.Seats, memos.Select(m => (m.OwnSk, m.State)).ToList()) : new HashSet<string>(StringComparer.Ordinal);
            // [2026-12-13 room disconnect v2] one primary sentence per affected seat (or pair); router advice never goes in the banner
            var issueLines = new List<ClientRoomIssues.SeatIssue>();
            var pairSeen = new List<(string Pk, string? With, string Name, bool You)>();
            var pairCause = new Dictionary<string, string>(StringComparer.Ordinal);   // a cab here's seat in a pair → its cause
            var ownPortIssue = false; var ownRelayed = false;
            var seats = snap.Seats.Select(s =>
            {
                var here = s.Pk is not null && localPk.ContainsKey(s.Pk);
                // [2026-12-16 players highlight] you is only the signed-in card owner. The operator view (this PC) leaves it
                // false and sets here on each local seat. The Players page treats you as the viewer, and here as the viewer
                // when no seat is you, and does not highlight that row.
                var you = onlyCard is not null && here && localPk[s.Pk!].CardId == onlyCard;
                var pl = s.Pk is null ? null : sum?.Players.FirstOrDefault(x => x.Pk == s.Pk);
                // a local card's own name: shown to the operator (this PC) and to the card's owner; hidden stays hidden otherwise
                string? name = s.Name;
                if (here && (onlyCard is null || you) && (s.Name is null || s.Hidden)) name = PlayerListClient.CleanName(localPk[s.Pk!].Card!.Name);
                // [2026-11-22 partner names] a local card whose server sent no profile for its seat: fill flair and
                // connection from this Client (what its own server would have said), never for a card hidden here
                var bare = here && s.Name is null && !s.Hidden && s.ClassId == 0 && s.Bars == 0 && !rt.Parity.Hidden.IsHidden(localPk[s.Pk!].CardId);
                var flair = bare ? CardFlair.From(localPk[s.Pk!].Card) : null;
                var cs = bare && rt.Parity.ConnStatus.TryGetValue(localPk[s.Pk!].CardId, out var csr) && csr.Enabled ? csr : null;
                var region = bare ? (rt.Parity.ShownRegion(localPk[s.Pk!].CardId) is { Length: > 0 } rg ? rg : s.Region) : s.Region;
                var bars = cs is not null ? Math.Clamp(cs.Bars, 0, 5) : s.Bars;
                var connection = cs is not null && s.Connection == "unknown" ? ClientParity.Shown(cs, "unknown") : s.Connection;
                var ping = LivePing.Unknown;
                if (live && !s.Cpu)
                {
                    var game = s.Sk is not null && hook.TryGetValue(s.Sk, out var h) ? h : LivePing.Unknown;
                    if (game.Ms is null && s.PingMs is int gm && gm > 0 && LivePing.ParseSource(s.PingSource) == LivePingSource.Game)   // 0 = an older Client's "self" placeholder, not a ping
                        game = new LivePing(gm, s.PingMaxMs, LivePingSource.Game);
                    if (game.Ms is null && s.Sk is not null && ownSks.Contains(s.Sk) && worstPeer.Count > 0)
                        game = worstPeer.Aggregate(LivePing.Unknown, LivePing.Worse);
                    var server = s.ServerRttMs is int sr ? new LivePing(sr, null, LivePingSource.Server) : LivePing.Unknown;
                    ping = LivePing.Prefer(game, server);
                }
                var relayedNow = live && !s.Cpu && (s.Relayed || (s.Sk is not null && relayMarks.Contains(s.Sk)));
                var shownName = s.Hidden && name is null ? "Hidden player" : name ?? "A player";
                // [2026-12-16 load exit] a quit or a process end during loading replaces a connection-failure label on this seat
                var loadKind = !s.Cpu && s.Pk is not null ? watch.ShownLoadExit(snap.RoomId, s.Pk, s.LoadExit, playedMatch) : null;
                var loadRepeat = !s.Cpu ? watch.ShownLoadRepeat(s.LoadExitCount, here ? localPk[s.Pk!].Card!.PilotId : null, watch.Now()) : null;
                var codes = new List<string>(); string? deadKind = null; string? pairWith = null;
                var hadWords = false;   // [2026-12-13 room ipv6 tag] the seat had trouble (any word from the matchmaker, or one cab here couldn't hear it)
                // your own seat (or a cab at this PC in the operator view); never a remote player's
                var own = you || here && onlyCard is null;
                if (issuesOn && !s.Cpu && s.Pk is not null && serverIssues.TryGetValue(s.Pk, out var si))
                {
                    codes.AddRange(si.Codes); deadKind = si.Kind; pairWith = si.PairWith;
                    // Partial or conflicting snapshots must not name an unconfirmed pair.
                    if (codes.Contains(RoomIssueWire.Pair) && (pairWith is null || pairWith == s.Pk
                        || !serverIssues.TryGetValue(pairWith, out var peer) || peer.PairWith != s.Pk
                        || !peer.Codes.Contains(RoomIssueWire.Pair)
                        || snap.Seats.Count(x => !x.Cpu && x.Pk == s.Pk) != 1
                        || snap.Seats.Count(x => !x.Cpu && x.Pk == pairWith) != 1))
                        codes.Remove(RoomIssueWire.Pair);
                    hadWords = si.Codes.Count > 0;
                    if (!own) codes.RemoveAll(RoomIssueWire.IsPort);   // an older matchmaker sends router words on every seat: not for others to see
                }
                // [2026-12-15 room cause] your own seat: why other players couldn't reach it, when the Client has evidence (no IPv6, router words)
                var ownCause = own ? ClientRoomIssues.OwnCause(codes, deadKind, ClientRoomIssues.ReachedDirectly(memos, s.Sk), v6, you) : null;
                var issue = loadKind is null && codes.Count > 0 ? ClientRoomIssues.Describe(shownName, you, codes, deadKind, ownCause, noIpv6: !own && s.Ipv6 == false) : null;
                // [2026-12-13 ping limit] the game's own pre-battle ping check to this player was over its limit: that is why the match didn't start
                if (loadKind is null && issuesOn && !s.Cpu && !here && PreOf(overLimit, s) is var overMs && overMs != 0
                    && (issue is null || issue.Code == RoomIssueWire.Dead && deadKind != RoomIssueWire.DeadLeft))
                    issue = ClientRoomIssues.PingTooHigh(shownName, overMs);
                // router advice: only the player's own seat, only when others couldn't reach it, this PC has no working IPv6 and no cab here reached anyone directly
                var portIssue = loadKind is null && own && ClientRoomIssues.PortEvidence(codes, deadKind, ClientRoomIssues.ReachedDirectly(memos, s.Sk), v6)
                    ? ClientRoomIssues.DescribePort(you, codes) : null;
                var loadIssue = loadKind is null ? null : ClientRoomIssues.LoadExitIssue(shownName, you, loadKind);
                if (issue is null && loadKind is null && !playedMatch && !s.Cpu && s.Pk is not null
                    && !codes.Contains(RoomIssueWire.Pair) && localIssues.ContainsKey(s.Pk))
                    issue = ClientRoomIssues.LocalLine(shownName);
                if (loadIssue is not null) loadLines.Add(loadIssue);
                else if (issue is not null) issueLines.Add(issue);
                if (loadKind is null && issuesOn && codes.Contains(RoomIssueWire.Pair) && s.Pk is not null) pairSeen.Add((s.Pk, pairWith, shownName, you));
                if (loadKind is null && own && s.Pk is not null && ownCause is not null && codes.Contains(RoomIssueWire.Pair)) pairCause[s.Pk] = ownCause;
                // [2026-12-13 room ipv6 tag] "No IPv6" for a seat that had trouble, when its PC has none: what its own Client said (everyone sees it); for
                // your own seat also what this PC knows when the matchmaker is older. Never on a seat without trouble, and never for a seat nobody reported.
                var troubled = issuesOn && !s.Cpu && s.Pk is not null && (hadWords || localIssues.ContainsKey(s.Pk));
                var noIpv6 = loadKind is null && troubled && (s.Ipv6 == false || s.Ipv6 is null && own && v6 == "none");
                if (portIssue is not null) ownPortIssue = true;
                if (you && relayedNow) ownRelayed = true;
                var rowIssue = issue;
                if (rowIssue is null && loadKind is null && issuesOn && codes.Contains(RoomIssueWire.Pair)
                    && pairWith is not null && snap.Seats.FirstOrDefault(x => !x.Cpu && x.Pk == pairWith) is { } other)
                    rowIssue = ClientRoomIssues.PairLine(shownName, you,
                        other.Hidden ? "Hidden player" : other.Name ?? "A player", false) with { Pill = "Pair connection failed" };
                return new
                {
                    team = gameTeam is not null && gameTeam.TryGetValue(SeatId(snap.Seats, s), out var gt) ? gt : sides.IndexOf(s.Side) + 1,
                    you, here, s.Cpu, home = s.Home, s.Server, name, hidden = s.Hidden && name is null, region, bars, connection, s.Quality,
                    // [2026-11-22 profiles] opens the read-only profile (a local card: its own key; else what its server shared)
                    profileKey = s.Cpu || (s.Hidden && name is null) ? null
                        : here && localPk[s.Pk!].Card!.Key.Length == 32 ? Core.Security.CardKeys.FromKey(localPk[s.Pk!].Card!.Key).ProfileKey : s.ProfileKey,
                    // [2026-12-17 friend id] the seat's Friend ID: a card at this Client's own, else what the matchmaker sent
                    pilotId = s.Cpu || (s.Hidden && name is null) ? null
                        : here && localPk[s.Pk!].Card!.PilotId != 0 ? localPk[s.Pk!].Card!.PilotId : s.PilotId != 0 ? s.PilotId : (uint?)null,
                    favMsId = flair?.FavMsId ?? s.FavMsId, favName = Suit(labels, flair?.FavMsId ?? s.FavMsId), classId = flair?.ClassId ?? s.ClassId, grade = flair?.Grade ?? s.Grade,
                    suitId = pl?.SuitId ?? (s.Cpu ? 0 : PreOf(pre.Suits, s)), suitName = pl is not null ? Suit(labels, pl.SuitId) : s.Cpu ? "" : Suit(labels, PreOf(pre.Suits, s)),
                    suitLive = pl is null && !s.Cpu && PreOf(pre.Suits, s) != 0,
                    preRttMs = s.Cpu ? (uint?)null : PreOf(pre.Rtt, s) is var pr && pr != 0 ? pr : null,
                    net = pl?.Net, worstRtt = pl?.WorstRtt, worstMaxRtt = pl?.WorstMaxRtt, worstLossPercent = pl?.WorstLossPercent,
                    battle = pl?.Battle,
                    pingMs = ping.Ms, pingMaxMs = ping.MaxMs, pingSource = LivePing.Word(ping.Source) is { Length: > 0 } src ? src : null,
                    liveNet = live && !s.Cpu && s.Sk is not null && hookNet.TryGetValue(s.Sk, out var ln) && ln.Local ? CurrentRoomWatch.LiveNetJson(ln)
                        // [2026-12-06 room data] a cab at another Client: its own delay / stalls as its Client sent them (ping and loss from here)
                        : live && !s.Cpu && s.LiveShared is { } ls ? CurrentRoomWatch.SharedLiveJson(ls, s.Sk is not null && hookNet.TryGetValue(s.Sk, out var ln2) ? ln2 : null)
                        : live && !s.Cpu && s.Sk is not null && hookNet.TryGetValue(s.Sk, out var ln3) ? CurrentRoomWatch.LiveNetJson(ln3) : null,
                    shared = !here && sum?.Players.FirstOrDefault(x => x.Pk == s.Pk)?.Battle?.Source == "shared",
                    // [2026-11-22 ping] the matchmaker's last probe round trip for the bars tooltip ("42 ms to server")
                    serverRttMs = live && !s.Cpu ? s.ServerRttMs ?? ClientParity.RttOf(cs) : null,
                    relayed = relayedNow,
                    // [2026-12-11 room issues] was on the relay when the room ended (a finished room keeps its last relay state)
                    relayedLast = !live && !s.Cpu && s.Sk is not null && lastRelayMarks.Contains(s.Sk),
                    issue = rowIssue is null ? null : (object)new { code = rowIssue.Code, pill = rowIssue.Pill, tip = rowIssue.Tip, line = rowIssue.Line },
                    portIssue = portIssue is null ? null : (object)new { code = portIssue.Code, pill = portIssue.Pill, tip = portIssue.Tip, line = portIssue.Line },
                    loadExit = loadIssue is null ? null : (object)new { kind = loadKind, pill = loadIssue.Pill, tip = loadIssue.Tip, line = loadIssue.Line },
                    loadRepeat = loadRepeat is null ? null : (object)new { count = loadRepeat.Value.Count, pill = loadRepeat.Value.Pill, tip = loadRepeat.Value.Tip },
                    noIpv6,
                    vpn = !s.Cpu && s.Vpn,   // [2026-12-20 VPN tag]
                    dropped = !s.Cpu && (s.Dropped || (s.Pk is not null && droppedPks.Contains(s.Pk))),
                    firstDrop = !s.Cpu && (s.Pk is not null && s.Pk == firstPk) && (s.Dropped || droppedPks.Contains(s.Pk) || s.FirstDrop),
                };
            }).ToList();
            // [2026-12-13] two players who couldn't connect to each other: one neutral line, nobody blamed
            foreach (var p in pairSeen)
            {
                var other = pairSeen.FirstOrDefault(q => q.Pk == p.With);
                if (other.Pk is null || pairSeen.IndexOf(other) < pairSeen.IndexOf(p)) continue;   // once, in seat order
                issueLines.Add(ClientRoomIssues.PairLine(p.Name, p.You, other.Name, other.You, pairCause.TryGetValue(p.Pk, out var pc) ? pc : pairCause.TryGetValue(other.Pk, out var oc) ? oc : null));
            }
            // a failed room nobody can be named for (or a cab here heard a seat drop that can't be matched)
            var missingEvidence = !playedMatch && issueLines.Count == 0 && (unmatchedLocal || !live && (endReason is "failed" or "noshow"));
            if (missingEvidence) issueLines.Add(ClientRoomIssues.MissingFailureEvidence(unmatchedLocal));
            // [2026-12-14 prepare check] the game's own check while preparing the match failed.
            // [2026-12-16] A drop before any battle is the same failed connection. When no line already names a cause, say the check
            // (timed out, no packets, and the rest) instead of only "lost connection". A saved battle keeps its own result.
            if (issuesOn && endReason != "played" && (ended != "drop" || sum is null) && prepareHp is int hp && ClientRoomIssues.PrepareCheck(hp) is { } prep
                && !issueLines.Any(ClientRoomIssues.NamesCause))
            {
                if (issueLines.All(l => l.Code == "unnamed"))
                {
                    issueLines.Clear();
                    issueLines.Add(prep);
                }
                else issueLines.Add(prep);
            }
            // one line about the player's own connection: a port problem recommends IPv6 / UPnP / a forwarded port; relayed with no IPv6 gets a tip
            var selfHint = ownPortIssue ? ClientRoomIssues.SelfPortHint(v6) : live && ownRelayed && v6 == "none" ? ClientRoomIssues.SelfRelayHint() : null;
            output.Add((live, first, new
            {
                key = g.Key.Key,
                issueLines = issueLines.Select(l => l.Line).Distinct().ToList(),
                // [2026-12-13] the banner body ("Match didn't start: " + this): every affected seat once, no router lines
                issueText = ClientRoomIssues.Banner(issueLines),
                failureDetails = !playedMatch && loadLines.Count == 0 && (missingEvidence || unmatchedLocal)
                    ? ClientRoomIssues.MissingFailureEvidence(unmatchedLocal).Tip : null,
                // [2026-12-16 load exit] sentences for seats whose game quit or ended during loading (not lower-cased)
                loadExitText = loadLines.Count == 0 ? null : string.Join(" ", loadLines.Select(l => l.Line).Distinct()),
                selfHint,
                state = live ? "live" : "finished",
                mode = snap.Mode, crossServer = snap.CrossServer, hostServer = snap.HostServer,
                teamsFromGame = gameTeam is not null,
                teamsMayChange = gameTeam is null && !snap.Mode.Contains("team", StringComparison.OrdinalIgnoreCase),
                suitNamesMissing = seats.Any(x => x.suitName is { Length: > 0 } n && n.StartsWith("MS #", StringComparison.Ordinal)) && CardImages.Root(rt).Root is null,
                // [2026-12-06 room data] names can come from the servers, pictures only from the image folder
                picturesMissing = CardImages.Root(rt).Root is null && seats.Any(x => x.suitId != 0 || x.favMsId != 0),
                ageSeconds = Math.Round((watch.Now() - first).TotalSeconds),
                // [2026-12-06 desync warning] a cab here says its match fell out of sync (needs a hook that writes "sync")
                desync = live && HookLiveStats.Desynced(hookNet.Values),
                // [2026-12-08 player list] true only while a cab here is on the versus screen (game phase 2 or 3).
                forming = live && FormingRoom(rt, snap, watch.Now()),
                // [2026-12-16 player list] true once every local cab in this room with a fresh hook file has reached the
                // battle (phase 4) or the result screen, and at least one has. The Players page turns the other players'
                // rows yellow until then (they may still be connecting) and blue once this is true (everyone is in the room).
                everyoneIn = live && EveryoneIn(rt, snap, watch.Now()),
                cards = cards.Select(x => PlayerListClient.CleanName(x.Card!.Name) ?? "Card"),
                seats,
                peerLinks,
                summary = sum is null ? null : SummaryJson(sum, labels),
                resultId,
                ended,
                // [2026-12-10 room card clarity] a finished room with no saved battle result and no dropped player: the match
                // never started (the room failed or a seat never showed up). The page says "Match didn't start" instead of "Finished".
                neverStarted = NeverStarted(live, ended, sum, droppedPks.Count, endReason),
                // [2026-12-10 room outcome] played / failed / noshow / drop, when the matchmaker says (older servers: absent)
                endReason,
            }));
        }
        return output.OrderByDescending(x => x.Live).ThenByDescending(x => x.At).Select(x => x.View).ToList();
    }
}
