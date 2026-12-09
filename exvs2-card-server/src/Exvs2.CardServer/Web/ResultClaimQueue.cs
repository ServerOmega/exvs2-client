using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-23 confirmed leaderboard] Sends each online match's result claim (GameService.ResultClaimed: win / loss /
/// abandon, a result hash and the human pilot ids the game saw) to the matchmaker the match was played on:
/// POST {matchmaker}/tag/result-claim with that matchmaker's X-Tag-Secret. The matchmaker counts a match on its
/// leaderboards only once every cab in it confirmed (exvs2-lobbies docs/FEDERATION-MATCHLOG.md "Confirmed leaderboard").
///
/// Durable and idempotent:
/// - The queue is kept in <c>result_claims.json</c> in the data folder (atomic write), so a restart or a crash before
///   the send keeps it. Secrets are never written there: they are looked up when sending.
/// - One claim per (matchmaker, pilot, room). The same save again (game retry, a second Client start) is not queued or
///   sent twice, and a claim that was already accepted is remembered for <see cref="MaxAge"/>. The matchmaker
///   dedupes too.
/// - Retries with backoff (15 s, doubling up to 10 min) on network errors, 401 / 403 (secret not set yet), 429 and
///   5xx, and on 400 not-in-match (a remapped tag-team seat: the same URL succeeds after the matchmaker fix; do not
///   mark Done). Dropped on 2xx (sent), other 400 / 413 (refused), 404 / 405 (an older matchmaker without claims),
///   or after <see cref="MaxAge"/> (past the matchmaker's claim window).
/// The body holds only pilot id, room id, outcome, hash, seen pilot ids and (fed-release) the card's opaque
/// leaderboard key + board: no names, serials or addresses. A 403 marked X-Tag-Key: pilot-claimed is dropped (that
/// pilot belongs to another card server's key; retrying can't help).
/// </summary>
public sealed class ResultClaimQueue : IAsyncDisposable
{
    public const string FileName = "result_claims.json";
    public const int MaxItems = 1000;
    public const int MaxSeen = 8;
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(26);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    public sealed class Item
    {
        public string Url { get; set; } = "";
        public uint PilotId { get; set; }
        public uint RoomId { get; set; }
        public string Outcome { get; set; } = "";
        public string? Hash { get; set; }
        public List<uint> Seen { get; set; } = new();
        /// <summary>Optional in-game partner: 0 = no human partner, null = old queued claim / abandon.</summary>
        public uint? Partner { get; set; }
        /// <summary>[fed-release] the card's opaque leaderboard key + board (both or neither).</summary>
        public string? LbKey { get; set; }
        public string? Board { get; set; }
        public long At { get; set; }
        public int Tries { get; set; }
        public long Next { get; set; }
        public string? Last { get; set; }
        [JsonIgnore] public string Key => KeyOf(Url, PilotId, RoomId);
    }

    private sealed class State
    {
        public List<Item> Items { get; set; } = new();
        /// <summary>Claims already accepted: key → unix seconds.</summary>
        public Dictionary<string, long> Done { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    private readonly string _path;
    private readonly Func<string, string?> _secretFor;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private State _st;
    private Task? _loop;

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    public long Sent { get; private set; }
    public long Retried { get; private set; }
    public long Dropped { get; private set; }
    public long Duplicates { get; private set; }
    /// <summary>Optional log (no secrets). 400 bodies are written here so a not-in-match is visible.</summary>
    public Action<string>? Log { get; set; }
    /// <summary>[2026-11-30] Called when a result-claim is dropped as 403 pilot-claimed. Holder kind only, never a key id.</summary>
    public Action<string?>? OnPilotClaimed { get; set; }

    /// <param name="path">The queue file.</param>
    /// <param name="secretFor">The /tag secret for a matchmaker URL (null = none set yet: kept and retried).</param>
    /// <param name="handler">Tests: answer instead of the network.</param>
    public ResultClaimQueue(string path, Func<string, string?> secretFor, HttpMessageHandler? handler = null)
    {
        _path = path;
        _secretFor = secretFor;
        // [2026-11-24 security audit H1] card proofs on result claims (PilotProofSigner)
        _http = handler is null ? Core.Matchmaking.MmHttp.Client(Core.Matchmaking.PilotProofSigner.Wrap(Core.Matchmaking.MmHttp.Signed(Core.Matchmaking.MmHttp.Handler(), 256 * 1024)), TimeSpan.FromSeconds(10), maxReply: 256 * 1024)
            : Core.Matchmaking.MmHttp.Client(Core.Matchmaking.PilotProofSigner.Wrap(handler), TimeSpan.FromSeconds(10), disposeHandler: false, maxReply: 256 * 1024);
        _st = Load(path);
    }

    public static string KeyOf(string url, uint pilot, uint room) =>
        (PlayerListClient.BaseUrl(url) ?? url).TrimEnd('/').ToLowerInvariant() + "|" + pilot + "|" + room;

    public int Pending { get { lock (_gate) return _st.Items.Count; } }
    public IReadOnlyList<Item> Snapshot() { lock (_gate) return _st.Items.Select(Copy).ToList(); }

    /// <summary>Queue a claim (and send soon). False when it has no matchmaker, or the same claim is already queued or
    /// was already accepted.</summary>
    public bool Enqueue(ResultClaim c)
    {
        if (string.IsNullOrWhiteSpace(c.MatchUrl) || PlayerListClient.BaseUrl(c.MatchUrl) is null || c.PilotId == 0 || c.RoomId == 0) return false;
        var item = new Item
        {
            Url = c.MatchUrl.Trim(), PilotId = c.PilotId, RoomId = c.RoomId, Outcome = c.Outcome, Hash = c.ResultHash,
            Seen = c.Seen.Where(p => p != 0 && p != c.PilotId).Distinct().Take(MaxSeen).ToList(),
            Partner = c.Partner,
            At = c.At.ToUnixTimeSeconds(), Next = 0,
            LbKey = c.LbKey is { Length: >= 16 and <= 64 } k && c.Board is { Length: > 0 } ? k : null,
            Board = c.LbKey is { Length: >= 16 and <= 64 } && c.Board is { Length: > 0 } bd ? bd : null,
        };
        lock (_gate)
        {
            if (_st.Done.ContainsKey(item.Key) || _st.Items.Any(x => x.Key == item.Key)) { Duplicates++; return false; }
            _st.Items.Add(item);
            while (_st.Items.Count > MaxItems) { _st.Items.RemoveAt(0); Dropped++; }
            Save();
        }
        Kick();
        return true;
    }

    public void Start() => _loop ??= LoopAsync();

    private void Kick() { if (_kick.CurrentCount == 0) try { _kick.Release(); } catch (SemaphoreFullException) { } }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await _kick.WaitAsync(Interval, _cts.Token); } catch (OperationCanceledException) { break; }
            try { await SendDueAsync(_cts.Token); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
    }

    /// <summary>Send every claim that is due. Returns how many the matchmakers accepted this round.</summary>
    public async Task<int> SendDueAsync(CancellationToken ct = default)
    {
        await _sending.WaitAsync(ct);
        try
        {
            var now = Now();
            List<Item> due;
            bool pruned;
            lock (_gate)
            {
                pruned = Prune(now);
                due = _st.Items.Where(x => x.Next <= now.ToUnixTimeSeconds()).Select(Copy).ToList();
            }
            var ok = 0;
            foreach (var it in due)
            {
                ct.ThrowIfCancellationRequested();
                var verdict = await SendOneAsync(it, ct);
                lock (_gate)
                {
                    var live = _st.Items.FirstOrDefault(x => x.Key == it.Key);
                    if (live is null) continue;
                    switch (verdict)
                    {
                        case Result.Accepted:
                            _st.Items.Remove(live); _st.Done[live.Key] = now.ToUnixTimeSeconds(); Sent++; ok++;
                            break;
                        case Result.Refused:
                            _st.Items.Remove(live); _st.Done[live.Key] = now.ToUnixTimeSeconds(); Dropped++;
                            break;
                        default:
                            live.Tries++;
                            live.Last = verdict.ToString();
                            var wait = TimeSpan.FromSeconds(Math.Min(MaxRetry.TotalSeconds, FirstRetry.TotalSeconds * Math.Pow(2, Math.Min(live.Tries - 1, 16))));
                            live.Next = (now + wait).ToUnixTimeSeconds();
                            Retried++;
                            break;
                    }
                }
            }
            // [2026-12-06 perf] Written only when something changed (or the last write failed): before, the file was rewritten
            // every 15 s even with nothing queued.
            if (pruned || due.Count > 0 || _saveFailed) lock (_gate) Save();
            return ok;
        }
        finally { _sending.Release(); }
    }

    private enum Result { Accepted, Refused, Retry, NoSecret }

    private async Task<Result> SendOneAsync(Item it, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(it.Url);
        if (b is null) return Result.Refused;
        string? secret;
        try { secret = _secretFor(it.Url); } catch (Exception) { secret = null; }
        if (string.IsNullOrWhiteSpace(secret)) return Result.NoSecret;
        var o = new System.Text.Json.Nodes.JsonObject
        {
            ["pilotId"] = it.PilotId, ["roomId"] = it.RoomId, ["outcome"] = it.Outcome, ["resultHash"] = it.Hash,
            ["seen"] = new System.Text.Json.Nodes.JsonArray(it.Seen.Select(x => (System.Text.Json.Nodes.JsonNode?)x).ToArray()),
        };
        if (it.Partner is { } partner) o["partner"] = partner;
        if (it.LbKey is { } lk && it.Board is { } bd) { o["lbKey"] = lk; o["board"] = bd; }   // [fed-release]
        var body = o.ToJsonString();
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/result-claim") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var text = resp.Content is null ? "" : await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                Log?.Invoke(Exvs2.CardServer.Core.Matchmaking.TagAuthWatch.RefusalLine((int)resp.StatusCode, "/tag/result-claim",
                    resp.Headers.TryGetValues("X-Tag-Key", out var rk) ? rk.FirstOrDefault() : null, Exvs2.CardServer.Core.Matchmaking.TagAuthWatch.HolderKind(resp), false)
                    + " " + TrimBody(text));
            if (resp.IsSuccessStatusCode) return Result.Accepted;
            // [fed-release] 403 with X-Tag-Key pilot-claimed: this key may never claim that pilot (it is another card
            // server's), so retrying can't help; any other 401 / 403 is a secret not set yet and is retried
            if (resp.StatusCode == HttpStatusCode.Forbidden && resp.Headers.TryGetValues("X-Tag-Key", out var tk) && tk.Contains("pilot-claimed"))
            {
                OnPilotClaimed?.Invoke(Exvs2.CardServer.Core.Matchmaking.TagAuthWatch.HolderKind(resp));
                return Result.Refused;
            }
            // [result-fixes] 400 not-in-match is retried (the matchmaker may remap the seat after a deploy); other 400s stay dropped
            if (resp.StatusCode == HttpStatusCode.BadRequest && IsNotInMatch(text)) return Result.Retry;
            return resp.StatusCode switch
            {
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.RequestEntityTooLarge => Result.Refused,
                _ => Result.Retry,   // 401 / 403 (secret), 408, 429, 5xx
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException && !ct.IsCancellationRequested) { return Result.Retry; }
    }

    /// <summary>Drops expired items and old done-marks. True when anything was dropped.</summary>
    private bool Prune(DateTimeOffset now)
    {
        var cut = (now - MaxAge).ToUnixTimeSeconds();
        var doneBefore = _st.Done.Count;
        var old = _st.Items.RemoveAll(x => x.At < cut);
        Dropped += old;
        foreach (var k in _st.Done.Where(kv => kv.Value < cut).Select(kv => kv.Key).ToList()) _st.Done.Remove(k);
        while (_st.Done.Count > 4 * MaxItems)
            _st.Done.Remove(_st.Done.MinBy(kv => kv.Value).Key);
        return old > 0 || _st.Done.Count != doneBefore;
    }

    private static Item Copy(Item x) => new()
    {
        Url = x.Url, PilotId = x.PilotId, RoomId = x.RoomId, Outcome = x.Outcome, Hash = x.Hash, Seen = x.Seen.ToList(), Partner = x.Partner, LbKey = x.LbKey, Board = x.Board,
        At = x.At, Tries = x.Tries, Next = x.Next, Last = x.Last,
    };

    private static State Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new State();
            var st = JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json) ?? new State();
            st.Items = st.Items.Where(x => x is { PilotId: > 0, RoomId: > 0 } && !string.IsNullOrWhiteSpace(x.Url) && !string.IsNullOrWhiteSpace(x.Outcome))
                .GroupBy(x => x.Key).Select(g => g.First()).ToList();
            st.Done ??= new();
            return st;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { File.Copy(path, path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), overwrite: true); } catch (Exception) { }
            return new State();
        }
    }

    private bool _saveFailed;

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_st, Json));
            File.Move(tmp, _path, overwrite: true);
            _saveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _saveFailed = true; /* kept in memory; next save retries */ }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        _http.Dispose();
        _cts.Dispose();
    }

    internal static bool IsNotInMatch(string? body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        return body.Contains("not-in-match", StringComparison.OrdinalIgnoreCase)
            || body.Contains("not_in_match", StringComparison.OrdinalIgnoreCase)
            || body.Contains("not in that match", StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimBody(string text)
    {
        text = (text ?? "").ReplaceLineEndings(" ").Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }
}
