using System.Text.Json;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security.Secrets;

namespace Exvs2.CardServer.Web;

internal sealed class ClientResearchTelemetry : IAsyncDisposable
{
    private sealed class Capture(long cardId, OnlineMatchStart start, string origin, ResearchConsentStore.Consent preference,
        ResearchCabContext context, DateTimeOffset at)
    {
        internal long CardId { get; } = cardId;
        internal OnlineMatchStart Start { get; } = start;
        internal string Origin { get; } = origin;
        internal string Epoch { get; } = preference.Epoch;
        internal ResearchCabContext Context { get; } = context;
        internal DateTimeOffset At { get; } = at;
        internal ResearchSession? Session { get; set; }
        internal SavedSession? Saved { get; set; }
        internal bool Processed { get; set; }
        internal bool Closed { get; set; }
        internal CancellationTokenSource Cancel { get; } = new();
    }

    private sealed record SavedSession(long CardId, string Epoch, string Origin, string MatchId, string ObserverSeatId,
        string Token, DateTimeOffset ExpiresAt, string ReportId, ResearchCabContext Context)
    {
        public bool Open { get; set; } = true;
        internal string Key => MatchId + "|" + ObserverSeatId;
    }

    private readonly ClientRuntime _rt;
    private readonly ResearchConsentStore _preferences;
    private readonly ResearchProtocol _protocol;
    private readonly ResearchOutbox _outbox;
    private readonly string _sessionPath;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _settings = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, Capture> _captures = new();
    private List<SavedSession> _sessions;
    private Task? _loop;
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<long, ResearchCabContext> ReadContext { get; set; }
    internal int Pending => _outbox.Pending;
    internal string Status => _protocol.Status;

    internal ClientResearchTelemetry(ClientRuntime rt, HttpMessageHandler? handler = null)
    {
        _rt = rt;
        _preferences = new(rt.Config.DataDir, Warn);
        _protocol = new(handler);
        _outbox = new(rt.Config.DataDir, Allowed, _protocol.SendAsync, Warn);
        _sessionPath = Path.Combine(rt.Config.DataDir, "research-sessions.json");
        ReadContext = card => ResearchMatchCapture.Read(rt, card);
        try
        {
            if (File.Exists(_sessionPath) && new FileInfo(_sessionPath).Length > 1024 * 1024) throw new JsonException();
            _sessions = File.Exists(_sessionPath)
                ? JsonSerializer.Deserialize<List<SavedSession>>(File.ReadAllText(_sessionPath)) ?? throw new JsonException()
                : new();
            if (_sessions.Any(s => s is null || s.CardId <= 0 || s.Context is null || s.Context.ClientVersion is null ||
                !ResearchProtocol.Id(s.MatchId) || !ResearchProtocol.Id(s.ObserverSeatId) || !ResearchProtocol.Id(s.ReportId) ||
                !ResearchProtocol.Capability(s.Token) || s.Epoch is null)) throw new JsonException();
            _sessions = _sessions.Where(s => s.ExpiresAt > Now() && Allowed(s.CardId, s.Epoch)
                && ResearchProtocol.Origin(s.Origin) == s.Origin).Take(256).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _sessions = new();
            Warn("Research session state could not be read; stored sessions will not be resumed.");
        }
    }

    private void Warn(string message) => _rt.Log.Warn("research", message);
    private bool Allowed(long card, string epoch)
    {
        var pref = _preferences.Get(card);
        return _rt.Settings.ResearchUploads && pref.Enabled && pref.Epoch == epoch;
    }
    internal bool Preference(long card) => _preferences.Get(card).Enabled;

    internal async Task SetPreferenceAsync(long card, bool enabled)
    {
        await _settings.WaitAsync();
        try
        {
            _preferences.Set(card, enabled, Now());
            if (!enabled) await DisableAsync(card);
        }
        finally { _settings.Release(); }
    }

    internal async Task SetTransportAsync(bool enabled)
    {
        await _settings.WaitAsync();
        try
        {
            _rt.Settings.ResearchUploads = enabled;
            _rt.Settings.Save(_rt.Config.DataDir);
            if (!enabled) await DisableAsync(null);
        }
        finally { _settings.Release(); }
    }

    private async Task DisableAsync(long? card)
    {
        List<SavedSession> withdrawals;
        lock (_gate)
        {
            foreach (var capture in _captures.Values.Where(c => card is null || c.CardId == card)) Close(capture);
            withdrawals = _sessions.Where(s => card is null || s.CardId == card).ToList();
            _sessions.RemoveAll(s => card is null || s.CardId == card);
        }
        await _outbox.PurgeAsync(card);
        lock (_gate) SaveSessions();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            foreach (var s in withdrawals.Where(s => s.ExpiresAt > Now()).OrderByDescending(s => s.Open).ThenByDescending(s => s.ExpiresAt))
                if (!await _protocol.WithdrawAsync(s.Origin, s.Token, s.MatchId, s.ObserverSeatId, limit.Token))
                    Warn("Research uploads stopped locally; session withdrawal could not be confirmed. Server retention still applies.");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        { Warn("Research uploads stopped locally; the bounded withdrawal attempt ended without confirming all sessions."); }
    }

    internal void MatchStarting(OnlineMatchStart start)
    {
        if (!_rt.Settings.ResearchUploads || start.PilotId == 0 || ResearchProtocol.Origin(start.MatchUrl) is not { } origin) return;
        var card = _rt.Server?.Context.Cards.FindByPilot(start.PilotId);
        if (card is null) return;
        var preference = _preferences.Get(card.CardId);
        if (!preference.Enabled) return;
        lock (_gate)
        {
            if (_captures.TryGetValue(card.CardId, out var old))
            {
                if (old.Start == start && Now() - old.At < TimeSpan.FromMinutes(15)) return;
                Finish(old, "unknown", "client-ended", null);
            }
            if (_captures.Count >= 16)
            {
                var oldest = _captures.MinBy(kv => kv.Value.At);
                Finish(oldest.Value, "unknown", "capture-expired", null);
                _captures.Remove(oldest.Key);
            }
            _captures[card.CardId] = new(card.CardId, start, origin, preference, ReadContext(card.CardId), Now());
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    internal void ResultCommitted(CommittedOnlineResult result)
    {
        lock (_gate)
        {
            if (result.IsDuplicate || !_captures.TryGetValue(result.CardId, out var capture) || capture.Closed ||
                result.Report.PilotId != capture.Start.PilotId || ResearchProtocol.Origin(result.MatchUrl) != capture.Origin) return;
            if (capture.Session is null) { Close(capture); return; }
            if (capture.Session.RoomId != result.Report.RoomId) return;
            Finish(capture, "complete", "game-result", result.Report);
        }
    }

    internal void Failed(FailedBattle failure)
    {
        lock (_gate)
        {
            var capture = _captures.Values.FirstOrDefault(c => !c.Closed && c.Start.PilotId == failure.PilotId &&
                (c.Session is null || c.Session.RoomId == failure.RoomId));
            if (capture is not null) Finish(capture, "unknown", "game-failed-battle", null);
        }
    }

    internal void CabClosed(IEnumerable<long> cards)
    {
        lock (_gate)
            foreach (var card in cards)
                if (_captures.TryGetValue(card, out var capture)) Finish(capture, "unknown", "client-ended", null);
    }

    internal void Start()
    {
        try
        {
            lock (_gate)
            {
                foreach (var session in _sessions.Where(s => s.Open).ToList())
                {
                    if (Allowed(session.CardId, session.Epoch))
                        Queue(session, new ResearchReport(session.ReportId, session.MatchId, session.ObserverSeatId, "unknown")
                        { EndSource = "client-restarted", Cohort = Cohort(session.Context, null) });
                    session.Open = false;
                }
                SaveSessions();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Warn("Research recovery state could not be saved; gameplay will continue without recovery uploads."); }
        _loop ??= LoopAsync();
        _outbox.Start();
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(15), _stop.Token);
                await EnrollPendingAsync();
                lock (_gate)
                {
                    foreach (var capture in _captures.Values.Where(c => !c.Closed && Now() - c.At > TimeSpan.FromHours(1)).ToList())
                        Finish(capture, "unknown", "capture-expired", null);
                    if (_sessions.RemoveAll(s => s.ExpiresAt <= Now()) > 0) SaveSessions();
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Warn("Research state could not be saved; this capture was skipped without changing gameplay."); }
        }
    }

    internal async Task EnrollPendingAsync()
    {
        while (true)
        {
            Capture? capture;
            lock (_gate) capture = _captures.Values.FirstOrDefault(c => !c.Closed && !c.Processed);
            if (capture is null) return;
            await EnrollAsync(capture);
        }
    }

    internal Task SendDueAsync() => _outbox.SendDueAsync(_stop.Token);

    private async Task EnrollAsync(Capture capture)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, capture.Cancel.Token);
        try
        {
            if (!Current(capture) || !await _protocol.SupportedAsync(capture.Origin, request.Token) || !Current(capture)) return;
            var session = await _protocol.EnrollAsync(capture.Origin, capture.Start.PilotId, request.Token);
            if (session is null) { Warn(_protocol.Status); return; }
            lock (_gate)
            {
                if (!Current(capture)) return;
                capture.Session = session;
                var saved = new SavedSession(capture.CardId, capture.Epoch, capture.Origin, session.MatchId, session.ObserverSeatId,
                    session.UploadToken, session.ExpiresAt, Guid.NewGuid().ToString("N"), capture.Context);
                // Repeated communication checks may enroll the same observer. Never replace its immutable result.
                var existing = _sessions.FirstOrDefault(s => s.Key == saved.Key);
                if (existing is not null) { Close(capture); return; }
                _sessions.RemoveAll(s => s.ExpiresAt <= Now());
                if (_sessions.Count >= 256) { Close(capture); Warn("Research session limit reached; this capture was skipped."); return; }
                capture.Saved = saved;
                _sessions.Add(saved);
                SaveSessions();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                capture.Processed = true;
                if (capture.Closed) capture.Cancel.Dispose();
            }
        }
    }

    private bool Current(Capture capture)
    {
        lock (_gate) return !capture.Closed && Allowed(capture.CardId, capture.Epoch) &&
            _captures.TryGetValue(capture.CardId, out var current) && ReferenceEquals(capture, current);
    }

    private void Finish(Capture capture, string outcome, string endSource, MatchNet.Report? game)
    {
        if (capture.Closed) return;
        Close(capture);
        if (capture.Saved is not { } saved || capture.Session is not { } session) return;
        if (Allowed(capture.CardId, capture.Epoch))
        {
            bool? changed = null;
            try
            {
                var current = ReadContext(capture.CardId);
                if ((saved.Context.SettingsSha256 is { } before && current.SettingsSha256 is { } after && before != after) ||
                    (saved.Context.HookBuild is { } hook && current.HookBuild is { } endHook && hook != endHook)) changed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            { Warn("Research could not compare end-of-match settings; configuration change status is unknown."); }
            Queue(saved, BuildReport(saved.ReportId, session, outcome, game) with
            { EndSource = endSource, Cohort = Cohort(saved.Context, changed) });
        }
        saved.Open = false;
        SaveSessions();
    }

    internal static ResearchReport BuildReport(string reportId, ResearchSession session, string outcome, MatchNet.Report? game)
    {
        var net = game?.Net;
        var links = new List<ResearchLink>();
        if (net is not null)
            foreach (var peer in net.Peers)
            {
                var sk = SeatKeys.Serial(session.RoomId, peer.Serial);
                var seat = session.Seats.FirstOrDefault(s => !s.Cpu && s.SeatId != session.ObserverSeatId && s.Sk == sk);
                if (seat is null || links.Any(l => l.PeerSeatId == seat.SeatId)) continue;
                var rtt = peer.Rtt <= 5000 ? (uint?)peer.Rtt : null;
                var max = peer.MaxRtt <= 5000 && (rtt is null || peer.MaxRtt >= rtt) ? (uint?)peer.MaxRtt : null;
                if (rtt is not null || max is not null) links.Add(new(seat.SeatId, rtt, max));
                if (links.Count == 3) break;
            }
        return new(reportId, session.MatchId, session.ObserverSeatId, outcome)
        {
            ElapsedSeconds = game?.Battle?.ElapsedSeconds is <= 3600 ? game.Battle.ElapsedSeconds : null,
            InputDelayFrames = net?.InputDelay is <= 60 ? net.InputDelay : null,
            StartDelayFrames = net?.StartDelay is <= 60 ? net.StartDelay : null,
            DelaySource = net is null ? null : "game",
            DelayCoverage = net is null ? null : "result-snapshot",
            DelayMeasurementSource = net is null ? null : "game-result",
            StallEvents = net?.Stalls is <= 1_000_000 ? net.Stalls : null,
            StallFrames = net?.StallFrames is <= 10_000_000 ? net.StallFrames : null,
            Links = links,
        };
    }

    private static ResearchCohort Cohort(ResearchCabContext context, bool? changed) => new(context.ClientVersion)
    {
        HookVersion = context.HookVersion,
        HookSha256 = context.HookBuild,
        HookIdentitySource = context.HookIdentitySource,
        SettingsSha256 = context.SettingsSha256,
        SettingsHashVersion = context.SettingsSha256 is null ? null : 1,
        NetProto = context.NetcodeProtocol is >= 0 and <= 65535 ? context.NetcodeProtocol : null,
        NetActive = context.NetActive,
        NetcodeProfile = context.SettingsFingerprint is null ? "unknown" :
            context.SettingsFingerprint == Local.GameFiles.NetcodeFingerprint.Shared ? "stock" : "custom",
        PlayerRegion = context.PlayerRegion,
        Connection = context.Connection,
        ConfigurationChanged = changed,
        ConfigurationSource = changed == true ? "mixed" : context.ConfigurationSource,
    };

    private void Queue(SavedSession session, ResearchReport report) =>
        _outbox.Enqueue(new(session.Key, report.ReportId, session.CardId, session.Epoch, session.Origin, session.Token,
            JsonSerializer.Serialize(report, ResearchProtocol.Json), Now().ToUnixTimeSeconds()) { ExpiresAt = session.ExpiresAt.ToUnixTimeSeconds() });

    private static void Close(Capture capture)
    {
        if (capture.Closed) return;
        capture.Closed = true;
        capture.Cancel.Cancel();
        if (capture.Processed) capture.Cancel.Dispose();
    }

    private void SaveSessions() => OwnerOnlyFile.WriteAllText(_sessionPath, JsonSerializer.Serialize(_sessions));

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            if (_loop is not null) await _loop;
            lock (_gate)
            {
                foreach (var capture in _captures.Values.Where(c => !c.Closed).ToList()) Finish(capture, "unknown", "client-ended", null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Warn("Research shutdown state could not be saved; some incomplete outcomes may be missing."); }
        finally
        {
            await _outbox.DisposeAsync();
            _protocol.Dispose();
            _stop.Dispose();
        }
    }
}
