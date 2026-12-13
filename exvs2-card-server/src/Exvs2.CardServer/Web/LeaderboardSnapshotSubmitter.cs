using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-23 result-fixes] After a saved online result, POST a snapshot of this Client's cards to
/// {EffectiveTagUrl}/leaderboard/submit with X-Tag-Secret. The matchmaker stamps the registered card-server id, so
/// this never hardcodes a server name or IP. No card secrets are sent (opaque leaderboard keys only).
/// [2026-11-23] Only with this Client's own key (tk1.): the matchmaker stamps the server id from the key. With a pasted
/// shared secret it keeps serverId 0 and answers 400 "serverId is required.", and this Client has no numeric id of its
/// own to send (inventing one could split a player into two leaderboard rows), so it doesn't submit and says so once.
/// A refused snapshot is not retried every loop tick: a 4xx (except 429) drops the kick until the next result, a
/// 429 / 5xx / network error backs off (20 s doubling, at most 10 min). Seen live on 2026-11-23: a 400 every 2 s to a matchmaker.
/// </summary>
public sealed class LeaderboardSnapshotSubmitter : IAsyncDisposable
{
    public const int MaxEntries = 2000;
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);

    private readonly Func<MatchmakingConfig> _mm;
    private readonly Func<string, string?> _secretForTag;
    private readonly Func<IReadOnlyList<CardRecord>> _cards;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private DateTimeOffset _due = DateTimeOffset.MaxValue;
    private DateTimeOffset _lastSent = DateTimeOffset.MinValue;
    private int _failStreak;
    private bool _toldShared;

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    public Action<string>? Log { get; set; }
    /// <summary>[2026-11-25 server package] Board keys cards kept from the card server they came from (CardStore.BoardKeys).</summary>
    public Func<IReadOnlyDictionary<long, string>?>? KeptKeys { get; set; }


    /// <summary>[2026-11-25 server package] Most played suit per board for a card (class solo, class team, mix), the
    /// rule the old card server's board snapshot used. Set only inside the EXVS2 Server package, so its boards look the
    /// same after a switch; null = the card's favorite suit on every board (<see cref="FavoriteSuits"/>).</summary>
    public Func<long, (uint ClassSolo, uint ClassTeam, uint Mix)>? TopSuits { get; set; }

    /// <summary>[2026-11-25 server package] Board name choices kept from the card server a card came from.</summary>
    public Func<IReadOnlyDictionary<long, bool>?>? KeptHidden { get; set; }
    public long Sent { get; private set; }
    public long Failed { get; private set; }
    public int LastAccepted { get; private set; }
    /// <summary>Snapshots not sent because the saved secret is a shared one (not this Client's own key).</summary>
    public long SkippedShared { get; private set; }
    /// <summary>[2026-11-24 leaderboard-fix] The last try, for the Leaderboards page: HTTP status (0 = network error or
    /// not sent), the matchmaker's error code / message, and when. Null until the first try.</summary>
    public SnapshotStatus? Last { get; private set; }
    public sealed record SnapshotStatus(DateTimeOffset At, bool Ok, int Status, string? Error, string? Message, int Cards);
    /// <summary>[2026-11-24 leaderboard-fix] First snapshot this long after start, so cards' records reach the board
    /// without waiting for the next match (a refused snapshot used to wait for the next result).</summary>
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    /// <summary>Wait after the n-th failure in a row: 20 s, 40 s, 80 s … at most <see cref="MaxBackoff"/>.</summary>
    public static TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, MinInterval.TotalSeconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 10))));

    public LeaderboardSnapshotSubmitter(Func<MatchmakingConfig> mm, Func<string, string?> secretForTag,
        Func<IReadOnlyList<CardRecord>> cards, HttpMessageHandler? handler = null)
    {
        _mm = mm;
        _secretForTag = secretForTag;
        _cards = cards;
        _http = handler is null ? MmHttp.Client(MmHttp.Signed(MmHttp.Handler(), 256 * 1024), TimeSpan.FromSeconds(15), maxReply: 256 * 1024)
            : MmHttp.Client(handler, TimeSpan.FromSeconds(15), disposeHandler: false, maxReply: 256 * 1024);
    }

    public void Start()
    {
        if (_loop is not null) return;
        if (_mm().SubmitLeaderboard) lock (_gate) { var at = Now() + StartupDelay; if (at < _due) _due = at; }
        _loop = LoopAsync();
    }

    /// <summary>Schedule a snapshot after <see cref="MatchmakingConfig.SubmitAfterResultSeconds"/> (batched).</summary>
    public void KickAfterResult()
    {
        var mm = _mm();
        if (!mm.SubmitLeaderboard || mm.SubmitAfterResultSeconds <= 0) return;
        var when = Now() + TimeSpan.FromSeconds(Math.Max(0, mm.SubmitAfterResultSeconds));
        lock (_gate) if (when < _due) _due = when;
    }

    /// <summary>Send now if due (tests). Returns true when the matchmaker accepted the snapshot.</summary>
    public Task<bool> SendDueAsync(CancellationToken ct = default) => SendAsync(force: false, ct);

    public Task<bool> SendNowAsync(CancellationToken ct = default) => SendAsync(force: true, ct);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token);
                await SendDueAsync(_cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { /* next tick */ }
        }
    }

    private async Task<bool> SendAsync(bool force, CancellationToken ct)
    {
        var mm = _mm();
        if (!mm.SubmitLeaderboard) return false;
        var now = Now();
        lock (_gate)
        {
            if (!force && (now < _due || _due == DateTimeOffset.MaxValue)) return false;
            if (!force && now - _lastSent < MinInterval) return false;
        }
        var tag = mm.EffectiveTagUrl();
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string? secret;
        try { secret = _secretForTag(tag); } catch (Exception) { secret = null; }
        if (string.IsNullOrWhiteSpace(secret)) return false;
        if (!TagKeyClient.IsOwnKey(secret))
        {
            bool tell;
            lock (_gate) { _due = DateTimeOffset.MaxValue; tell = !_toldShared; _toldShared = true; }
            SkippedShared++;
            if (tell) Log?.Invoke("leaderboard snapshots need this Client's own key for this server (Servers page: Switch to own key); a shared secret can't submit, so none are sent");
            Last = new SnapshotStatus(now, false, 0, "shared-secret", "Community boards need this Client's own key for this server (Servers page: Switch to own key).", 0);
            return false;
        }

        await _sending.WaitAsync(ct);
        try
        {
            IReadOnlyDictionary<long, string>? kept = null;
            try { kept = KeptKeys?.Invoke(); } catch (Exception) { kept = null; }
            IReadOnlyDictionary<long, bool>? keptHidden;
            try { keptHidden = KeptHidden?.Invoke(); } catch (Exception) { keptHidden = null; }
            var cards = _cards();
            var usage = CardUsage();
            var entries = Build(mm.SubmitMinMatches, cards, GradeTable(), FavSuits(), kept, keptHidden, TopSuits, usage);
            var json = Body(now, entries);
            // [2026-12-13 suit usage] too big for the matchmaker: send the same snapshot without usage (the boards matter more)
            if (usage is not null && json.Length > MaxBodyWithUsage)
            {
                entries = Build(mm.SubmitMinMatches, cards, GradeTable(), FavSuits(), kept, keptHidden, TopSuits, null);
                json = Body(now, entries);
            }
            using var req = new HttpRequestMessage(HttpMethod.Post, tag.TrimEnd('/') + "/leaderboard/submit")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("X-Tag-Secret", secret.Trim());
            using var resp = await _http.SendAsync(req, ct);
            var body = resp.Content is null ? "" : await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                Sent++;
                LastAccepted = entries.Count;
                lock (_gate) { _lastSent = Now(); _due = DateTimeOffset.MaxValue; _failStreak = 0; }
                Last = new SnapshotStatus(now, true, (int)resp.StatusCode, null, null, entries.Count);
                Log?.Invoke($"leaderboard snapshot sent ({entries.Count} card(s))");
                return true;
            }
            Failed++;
            var code = (int)resp.StatusCode;
            // 404/405: older matchmaker; 400/403…: the same snapshot would be refused again. Wait for the next result.
            var permanent = code is >= 400 and < 500 && resp.StatusCode != HttpStatusCode.TooManyRequests;
            var wait = permanent ? (TimeSpan?)null : Failure();
            if (permanent) lock (_gate) _due = DateTimeOffset.MaxValue;
            var (err, message) = ErrorOf(body);
            Last = new SnapshotStatus(now, false, code, err, message, entries.Count);
            Log?.Invoke($"leaderboard snapshot {code}: {Trim(body)}" + (wait is { } w ? $" (next try in {w.TotalSeconds:0} s)" : " (not retried until the next result)"));
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            Failed++;
            var wait = Failure();
            Last = new SnapshotStatus(now, false, 0, "unreachable", "The matchmaker could not be reached.", 0);
            Log?.Invoke($"leaderboard snapshot failed ({ex.GetType().Name}; next try in {wait.TotalSeconds:0} s)");
            return false;
        }
        finally { _sending.Release(); }
    }

    private TimeSpan Failure()
    {
        lock (_gate)
        {
            _failStreak++;
            var wait = Backoff(_failStreak);
            var at = Now() + wait;
            if (_due != DateTimeOffset.MaxValue && _due < at) _due = at;
            return wait;
        }
    }

    /// <summary>[2026-11-25 class-rank] The LoadClassMatch grade bands, so a snapshot carries the grade the card's rate
    /// gives when the cab didn't report one (it never does). Null = send the stored grade as is.</summary>
    public Func<IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>>? Grades { get; init; }

    /// <summary>[2026-11-28] Each card's favorite suit (see PlayStats.FavoriteSuits), sent as topSuitId on every board row.</summary>
    public Func<IReadOnlyDictionary<long, uint>>? FavoriteSuits { get; init; }

    private IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>? GradeTable()
    {
        try { return Grades?.Invoke(); } catch (Exception) { return null; }
    }

    /// <summary>[2026-12-13 suit usage] Each card's suit and burst counts (see PlayStats.UsageByCard), sent as `usage` so the matchmaker can add up
    /// suit usage for its "Suit usage" page. Counts only. Dropped when the snapshot would be too big for the matchmaker's size limit.</summary>
    public Func<IReadOnlyDictionary<long, Exvs2.CardServer.Core.Stats.UsageReport>>? Usage { get; init; }

    /// <summary>Snapshots above this size are sent without usage (the matchmaker refuses bodies above 512 KB by default).</summary>
    public const int MaxBodyWithUsage = 400 * 1024;

    private IReadOnlyDictionary<long, Exvs2.CardServer.Core.Stats.UsageReport>? CardUsage()
    {
        try { return Usage?.Invoke(); } catch (Exception) { return null; }
    }

    private IReadOnlyDictionary<long, uint>? FavSuits()
    {
        try { return FavoriteSuits?.Invoke(); } catch (Exception) { return null; }
    }

    private static string Body(DateTimeOffset now, List<object> entries) => JsonSerializer.Serialize(new
    {
        serverId = 0,
        generatedUnixMs = now.ToUnixTimeMilliseconds(),
        full = true,
        entries,
    }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    public static List<object> Build(int minMatches, IReadOnlyList<CardRecord> cards,
        IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>? grades = null,
        IReadOnlyDictionary<long, uint>? favoriteSuits = null,
        IReadOnlyDictionary<long, string>? keptKeys = null,
        IReadOnlyDictionary<long, bool>? keptHidden = null, Func<long, (uint ClassSolo, uint ClassTeam, uint Mix)>? topSuits = null,
        IReadOnlyDictionary<long, Exvs2.CardServer.Core.Stats.UsageReport>? usage = null)
    {
        minMatches = Math.Max(1, minMatches);
        var list = new List<object>();
        foreach (var c in cards)
        {
            if (list.Count >= MaxEntries) break;
            var p = c.Profile;
            var soloM = p.ClassSoloWin + p.ClassSoloLose;
            var teamM = p.ClassTeamWin + p.ClassTeamLose;
            var mixM = p.FreeWin + p.FreeLose;
            if (soloM < minMatches && teamM < minMatches && mixM < minMatches) continue;
            // [2026-11-25 server package] a card moved here from another card server keeps that server's board key
            string key;
            if (keptKeys is not null && keptKeys.TryGetValue(c.CardId, out var kept)) key = kept;
            else if (c.Key is { Length: 32 }) key = CardKeys.FromKey(c.Key).LeaderboardKey;
            else continue;
            // [2026-12-13 show names] The community boards show every pilot's real name: neither the card's "Show player level"
            // setting nor a board name choice kept from another card server hides it any more. hidden is only true (with no
            // name) for a card that has no name at all.
            var hidden = string.IsNullOrWhiteSpace(c.Name);
            var fav = !hidden && favoriteSuits is not null && favoriteSuits.TryGetValue(c.CardId, out var fs) ? fs : 0u;
            (uint ClassSolo, uint ClassTeam, uint Mix) top = (fav, fav, fav);
            if (topSuits is not null) try { top = topSuits(c.CardId); } catch (Exception) { top = (fav, fav, fav); }
            list.Add(new
            {
                key,
                pilotId = c.PilotId,
                name = hidden || string.IsNullOrEmpty(c.Name) ? "" : c.Name,
                hidden,
                classSolo = soloM > 0 ? Stats(p.ClassSoloWin, p.ClassSoloLose, p.ClassIdSolo, ClassRank.Shown(p.GradeSolo, grades, false, p.ClassIdSolo, p.RateSolo), p.RateSolo, top.ClassSolo) : null,
                classTeam = teamM > 0 ? Stats(p.ClassTeamWin, p.ClassTeamLose, p.ClassIdTeam, ClassRank.Shown(p.GradeTeam, grades, true, p.ClassIdTeam, p.RateTeam), p.RateTeam, top.ClassTeam) : null,
                mix = mixM > 0 ? Stats(p.FreeWin, p.FreeLose, 0, 0, 0, top.Mix) : null,
                usage = UsageOf(usage, c.CardId),
            });
        }
        return list;
    }

    /// <summary>[2026-12-13 suit usage] <c>{ suits: [[id, battles, wins], ...], bursts: [[type, battles, wins], ...] }</c>; null (left out of the JSON
    /// by the matchmaker's reader) when the card has none.</summary>
    private static object? UsageOf(IReadOnlyDictionary<long, Exvs2.CardServer.Core.Stats.UsageReport>? usage, long cardId)
    {
        if (usage is null || !usage.TryGetValue(cardId, out var u)) return null;
        var suits = u.Suits.Take(400).Select(x => new[] { (long)x.Id, x.Battles, x.Wins }).ToList();
        var bursts = u.Bursts.Take(8).Select(x => new[] { (long)x.Id, x.Battles, x.Wins }).ToList();
        return suits.Count == 0 && bursts.Count == 0 ? null : new { suits, bursts };
    }

    private static object Stats(uint w, uint l, uint classId, uint grade, float rate, uint topSuit = 0) => new
    {
        wins = w, losses = l, classId, grade, rate, topSuitId = topSuit,
    };

    /// <summary>The matchmaker's { error, message } reply (either may be missing; a bare 403 has no body).</summary>
    internal static (string? Error, string? Message) ErrorOf(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            string? S(string n) => doc.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var err = S("error");
            var msg = S("message") ?? (err is { Length: > 0 } && err.Contains(' ') ? err : null);
            return (err is null ? null : Trim(err), msg is null ? null : Trim(msg));
        }
        catch (JsonException) { return (null, Trim(body)); }
    }

    private static string Trim(string text)
    {
        text = (text ?? "").ReplaceLineEndings(" ").Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        _http.Dispose();
        _cts.Dispose();
    }
}
