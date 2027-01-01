using System.Collections.Concurrent;
using System.Globalization;
using Exvs2.CardServer.Core;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Asks the matchmaker whether this PC or a card on it is banned or timed out, and keeps the sentence the web UI shows.
/// An explicit blocked reply also puts every cab this Client manages into offline cab mode. An older server (HTTP 404)
/// or a call that fails leaves play alone and does not show a ban. Card codes are sent to the matchmaker the player
/// chose and are never logged or put in the page.
/// </summary>
public sealed class ClientModeration
{
    public const int MaxUrls = 8;
    public const int MaxCards = 32;
    public const int MaxCalls = 256;
    public const string StateFile = "moderation-offline.json";

    readonly ClientRuntime _rt;
    readonly ConcurrentDictionary<uint, long> _pilots = new();
    readonly object _gate = new();
    HttpClient? _http;
    string _targets = "";
    ModerationView? _view;
    bool _cabsOffline;
    string? _offlineLine;
    bool _loggedFail;
    bool _firstCheckDone;

    /// <summary>Tests supply the handler. Production uses the usual matchmaker client (no redirects, signed when that is on).</summary>
    public Func<HttpMessageHandler?>? Handler { get; set; }

    /// <summary>Tests freeze the clock. Production uses UTC now.</summary>
    public Func<DateTimeOffset>? Clock { get; set; }

    /// <summary>Tests pin the zone used for the fallback sentence. The page still draws the end time in the browser's zone.</summary>
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    public ClientModeration(ClientRuntime rt)
    {
        _rt = rt;
        LoadPersisted();
    }

    /// <summary>True after the first poll finishes, including a poll with no matchmaker to ask.</summary>
    public bool FirstCheckDone
    {
        get { lock (_gate) return _firstCheckDone; }
    }

    /// <summary>True when a cab boot should wait: a matchmaker is configured and the first ban check has not finished.</summary>
    public bool HoldBoot
    {
        get
        {
            lock (_gate)
            {
                if (_cabsOffline) return true;
                if (_firstCheckDone) return false;
            }
            try { return Urls().Count > 0; } catch (Exception) { return false; }
        }
    }

    /// <summary>The notice to show, or null when this PC is not blocked.</summary>
    public ModerationView? View()
    {
        lock (_gate) return _view;
    }

    /// <summary>True when an explicit ban check said blocked: every cab this Client manages plays offline.
    /// A failed check does not change this. Independent of the netcode fingerprint offline mode.</summary>
    public bool CabsOffline
    {
        get { lock (_gate) return _cabsOffline; }
    }

    /// <summary>The red offline-banner line while <see cref="CabsOffline"/> is set; else null.</summary>
    public string? OfflineLine
    {
        get { lock (_gate) return _cabsOffline ? _offlineLine : null; }
    }

    /// <summary>A card signed in on the web UI. Kept until the next checks, then dropped if it is not seen again.</summary>
    public void NotePilot(uint pilotId)
    {
        if (pilotId == 0) return;
        _pilots[pilotId] = Environment.TickCount64;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await OnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception) { /* a bad check must not stop the Client */ }
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task OnceAsync(CancellationToken ct)
    {
        var urls = Urls();
        var key = string.Join("\n", urls);
        if (urls.Count == 0)
        {
            // No matchmaker to ask: keep the last explicit ban-offline flag. Do not lift a ban just because the URL list is empty.
            Publish(null, key, cabOffline: null, offlineLine: null);
            MarkChecked();
            return;
        }
        var subjects = Subjects();
        var http = Client();
        var hits = new List<ModerationHit>();
        var any = false;
        var failed = false;
        var truncated = false;
        var calls = 0;
        foreach (var url in urls)
        {
            if (calls >= MaxCalls) { truncated = true; break; }
            ModerationRead first;
            try { first = await ModerationCheck.PostAsync(http, url, null, 0, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { first = new(ModerationReadKind.Failed, null); }
            calls++;
            Note(first, hits, ref any);
            if (first.Kind == ModerationReadKind.Failed) failed = true;
            if (first.Kind is ModerationReadKind.Unsupported or ModerationReadKind.Failed) continue;
            foreach (var s in subjects)
            {
                if (calls >= MaxCalls) { truncated = true; break; }
                ModerationRead next;
                try { next = await ModerationCheck.PostAsync(http, url, s.Access, s.Pilot, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { next = new(ModerationReadKind.Failed, null); }
                calls++;
                Note(next, hits, ref any);
                if (next.Kind == ModerationReadKind.Failed) failed = true;
                if (next.Kind == ModerationReadKind.Unsupported) break;
            }
        }
        if (failed || truncated) LogFail();
        else _loggedFail = false;
        var now = Clock?.Invoke() ?? DateTimeOffset.UtcNow;
        bool same;
        ModerationView? previous;
        lock (_gate) { same = _targets == key; previous = _view; }
        var nextView = ModerationText.Decide(asked: true, any, hits, previous, same, now, Zone);
        // An explicit blocked answer puts cabs offline. A complete clear/unsupported round lifts it.
        // Any failed or truncated call keeps the previous cab-offline flag, even if another call succeeded.
        // A total read failure still leaves play alone (PR #98 fail-open) and does not lift an existing ban.
        bool? cabOffline = hits.Count > 0 ? true : (failed || truncated) ? null : any ? false : null;
        string? offlineLine = cabOffline == true && nextView is { Blocked: true } ? ModerationText.OfflineBanner(nextView, Zone)
            : cabOffline == true ? "Banned: No reason was given. Offline play still works."
            : null;
        Publish(nextView, key, cabOffline, offlineLine);
        MarkChecked();
    }

    void MarkChecked()
    {
        lock (_gate) _firstCheckDone = true;
    }

    void LoadPersisted()
    {
        try
        {
            var path = Path.Combine(_rt.Config.DataDir, StateFile);
            if (!File.Exists(path)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("offline", out var off) && off.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                _cabsOffline = true;
                _offlineLine = doc.RootElement.TryGetProperty("line", out var line) ? line.GetString() : "Banned: No reason was given. Offline play still works.";
            }
        }
        catch (Exception) { }
    }

    void SavePersisted(bool offline, string? line)
    {
        try
        {
            var path = Path.Combine(_rt.Config.DataDir, StateFile);
            if (!offline) { try { File.Delete(path); } catch (Exception) { } return; }
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { offline = true, line }));
        }
        catch (Exception) { }
    }

    void LogFail()
    {
        if (_loggedFail) return;
        _loggedFail = true;
        try { _rt.Log.Warn("moderation", "The ban check couldn't be read. Cabs stay as they are."); } catch (Exception) { }
    }

    void Note(ModerationRead read, List<ModerationHit> hits, ref bool any)
    {
        if (read.Kind is ModerationReadKind.Clear or ModerationReadKind.Unsupported or ModerationReadKind.Blocked)
            any = true;
        if (read.Kind == ModerationReadKind.Blocked && read.Hit is { } hit) hits.Add(hit);
    }

    void Publish(ModerationView? next, string targets, bool? cabOffline, string? offlineLine)
    {
        bool changed;
        bool was;
        bool offlineChanged;
        bool nowOffline;
        lock (_gate)
        {
            was = _view is { Blocked: true };
            var before = _view is null ? "" : string.Join("\n", _view.Lines.Select(l => l.Text));
            var after = next is null ? "" : string.Join("\n", next.Lines.Select(l => l.Text));
            changed = before != after;
            _view = next;
            _targets = targets;
            offlineChanged = false;
            if (cabOffline is bool want)
            {
                var line = want ? offlineLine : null;
                offlineChanged = _cabsOffline != want || _offlineLine != line;
                _cabsOffline = want;
                _offlineLine = line;
            }
            nowOffline = _cabsOffline;
        }
        if (cabOffline is bool) SavePersisted(nowOffline, nowOffline ? offlineLine : null);
        if (!changed && !offlineChanged) return;
        try
        {
            if (next is { Blocked: true })
            {
                foreach (var line in next.Lines) _rt.Log.Info("moderation", line.Text);
            }
            else if (was) _rt.Log.Info("moderation", "This PC can play on the matchmaking server again.");
            if (offlineChanged && nowOffline) _rt.Log.Info("moderation", "Every cab plays offline while this ban is in effect.");
            else if (offlineChanged) _rt.Log.Info("moderation", "Ban offline cab mode is cleared. Cabs can go online again.");
        }
        catch (Exception) { }
        try { _rt.NotifyChanged(); } catch (Exception) { }
    }

    HttpClient Client()
    {
        if (_http is not null) return _http;
        var handler = Handler?.Invoke();
        _http = handler is null
            ? MmHttp.Client(MmHttp.Signed(MmHttp.Handler()), TimeSpan.FromSeconds(4))
            : MmHttp.Client(handler, TimeSpan.FromSeconds(4), disposeHandler: true);
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(BuildInfo.UserAgent);
        return _http;
    }

    List<string> Urls()
    {
        var list = new List<string>();
        void Add(string? url)
        {
            if (list.Count >= MaxUrls) return;
            if (ModerationCheck.BaseUrl(url) is null) return;
            var u = url!.Trim();
            if (list.Any(x => string.Equals(x, u, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(u);
        }
        try { Add(_rt.SelectedMatchUrl()); } catch (Exception) { }
        try
        {
            foreach (var g in _rt.Games.List())
            {
                if (string.IsNullOrWhiteSpace(g.MatchServerId)) continue;
                var row = _rt.Servers.List().FirstOrDefault(e => string.Equals(e.Id, g.MatchServerId, StringComparison.OrdinalIgnoreCase));
                if (row is not null) Add(row.MatchUrl);
            }
        }
        catch (Exception) { }
        return list;
    }

    List<Subject> Subjects()
    {
        var list = new List<Subject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? access, uint pilot)
        {
            if (list.Count >= MaxCards) return;
            var code = CardCode(access);
            if (code.Length == 0 && pilot == 0) return;
            var key = code + "\n" + pilot.ToString(CultureInfo.InvariantCulture);
            if (!seen.Add(key)) return;
            list.Add(new Subject(code.Length == 0 ? null : code, pilot));
        }
        try
        {
            var cards = _rt.Server?.Context.Cards;
            foreach (var g in _rt.Games.List())
            {
                string? code = null;
                try
                {
                    var useClient = _rt.Games.CabCards.Get(g.Id) is { UseClientCard: true };
                    if (useClient && _rt.Games.CabCards.Identity(g.Id) is { Valid: true } client) code = client.AccessCode;
                    else if (CardIdentity.ReadFolder(g.Path) is { Valid: true } folder) code = folder.AccessCode;
                }
                catch (Exception) { continue; }
                uint pilot = 0;
                if (code is not null && cards is not null)
                {
                    try
                    {
                        var ids = cards.FindByAccessCode(code);
                        if (ids.Count > 0 && cards.FindById(ids[0]) is { PilotId: > 0 } rec) pilot = rec.PilotId;
                    }
                    catch (Exception) { }
                }
                Add(code, pilot);
            }
        }
        catch (Exception) { }
        var now = Environment.TickCount64;
        foreach (var (pilot, at) in _pilots.ToArray())
        {
            if (now - at > TimeSpan.FromMinutes(10).TotalMilliseconds) { _pilots.TryRemove(pilot, out _); continue; }
            if (list.Any(s => s.Pilot == pilot && s.Access is not null)) continue;
            Add(null, pilot);
        }
        return list;
    }

    /// <summary>A card access code the matchmaker accepts (4–32 letters or digits). Anything else is left out.</summary>
    public static string CardCode(string? raw)
    {
        var s = new string((raw ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        if (s.Length is < 4 or > 32 || s.Any(c => !char.IsAsciiLetterOrDigit(c))) return "";
        return s;
    }

    public readonly record struct Subject(string? Access, uint Pilot);
}
