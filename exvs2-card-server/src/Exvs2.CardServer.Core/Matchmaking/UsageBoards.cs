using System.Net;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-12-13 suit usage] Suit and burst usage from the matchmakers: one server's own answer (GET {origin}/leaderboard/usage)
/// or every server on the player's master list added together (the same servers the "All servers" leaderboard asks).
/// Counts only: a reply never carries a name, key or address, and neither does the result. A server that has no such
/// endpoint (an older matchmaker answers 404) is "too old"; down or refusing servers are skipped with a one-line note.
/// Timeouts and bad replies degrade to an unavailable result with one plain line, never an exception.
/// </summary>
public sealed class UsageBoards(HttpMessageHandler? handler = null) : IDisposable
{
    public const int MaxSuits = 400, MaxBursts = 8;
    public static readonly TimeSpan Timeout = CombinedBoards.Timeout;
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private const long MaxCount = 100_000_000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public sealed class Row
    {
        public uint Id { get; set; }
        public long Battles { get; set; }
        public long Wins { get; set; }
        public double WinRate { get; set; }
    }

    private sealed class Reply
    {
        public bool Available { get; set; }
        public int Cards { get; set; }
        public DateTimeOffset? UpdatedUtc { get; set; }
        public List<Row>? Suits { get; set; }
        public List<Row>? Bursts { get; set; }
    }

    public sealed class Result
    {
        public bool Available { get; set; }
        /// <summary>True when every server asked has no suit usage endpoint yet (an older matchmaker): the page says so.</summary>
        public bool TooOld { get; set; }
        /// <summary>One plain line, set when not available.</summary>
        public string? Reason { get; set; }
        public int Cards { get; set; }
        public long Battles { get; set; }
        public DateTimeOffset? UpdatedUtc { get; set; }
        public List<Row> Suits { get; set; } = new();
        public List<Row> Bursts { get; set; } = new();
        public CombinedBoards.ServersNote Servers { get; set; } = new();
        /// <summary>"2 of 3 servers answered. Skipped: North." or "" when every server answered.</summary>
        public string Note { get; set; } = "";
    }

    private enum Outcome { Ok, NotEnough, TooOld, Refused, Down, Other }

    private readonly object _gate = new();
    private (string Key, DateTime At, Result R)? _cache;
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public void Dispose() { }

    public static Result Unavailable(string reason, bool tooOld = false) => new() { Available = false, Reason = reason, TooOld = tooOld };

    private HttpClient NewClient()
    {
        var http = handler is null ? MmHttp.Client(MmHttp.Handler(), Timeout) : MmHttp.Client(handler, Timeout, disposeHandler: false);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-client/1");
        return http;
    }

    private static string LabelOf(string? name) => CombinedBoards.CleanText(name, CombinedBoards.MaxNameChars) is { Length: > 0 } n ? n : "This server";

    /// <summary>One server's own usage, asked on demand. Failure is one plain line naming the server by its saved name only.</summary>
    public async Task<Result> FetchOne(string name, string? matchUrl, string? httpsUrl = null, CancellationToken ct = default)
    {
        var label = LabelOf(name);
        var origin = CombinedBoards.BoardOrigin(matchUrl, httpsUrl);
        if (origin is null) return Unavailable($"{label} has no address its suit usage can be read from.");
        using var http = NewClient();
        var (outcome, reply) = await Probe(http, origin, ct);
        switch (outcome)
        {
            case Outcome.Ok:
                var one = new Result { Available = true, Servers = new() { Listed = 1, Answered = 1 } };
                Add(one, reply!);
                return Finish(one);
            case Outcome.NotEnough: return Unavailable($"Not enough players on {label} have shared suit usage yet.");
            case Outcome.TooOld: return Unavailable($"{label} doesn't have suit usage yet (the server needs an update).", tooOld: true);
            case Outcome.Refused: return Unavailable($"{label} doesn't share suit usage publicly.");
            case Outcome.Down: return Unavailable($"{label} isn't answering right now.");
            default: return Unavailable($"{label} didn't return suit usage.");
        }
    }

    /// <summary>Every listed server's usage added together. A player who played on two servers recently can be in both.</summary>
    public async Task<Result> Fetch(IReadOnlyList<CombinedBoards.Listed> servers, CancellationToken ct = default)
    {
        var ready = new List<(string Name, string Origin)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in servers)
        {
            var name = CombinedBoards.CleanText(s.Name, CombinedBoards.MaxNameChars);
            var origin = CombinedBoards.BoardOrigin(s.MatchUrl, s.HttpsUrl);
            if (name.Length == 0 || origin is null || !seen.Add(CombinedBoards.OriginKey(origin))) continue;
            ready.Add((name, origin));
            if (ready.Count >= CombinedBoards.MaxServers) break;
        }
        if (ready.Count == 0) return Unavailable("No server list is set up, so there is no combined suit usage.");

        var key = string.Join("\n", ready.Select(s => s.Origin));
        lock (_gate)
            if (_cache is { } c && c.Key == key && c.R.Available && UtcNow() - c.At < CacheFor) return c.R;

        using var http = NewClient();
        var got = await Task.WhenAll(ready.Select(async s => (s.Name, R: await Probe(http, s.Origin, ct))));
        var counted = got.Where(g => g.R.Outcome == Outcome.Ok).ToList();
        var answered = got.Count(g => g.R.Outcome is Outcome.Ok or Outcome.NotEnough);
        var skipped = got.Where(g => g.R.Outcome is not (Outcome.Ok or Outcome.NotEnough)).Select(g => g.Name).Distinct().Take(CombinedBoards.MaxSkippedNames).ToList();
        if (counted.Count == 0)
        {
            if (got.All(g => g.R.Outcome == Outcome.TooOld)) return Unavailable("None of the servers on your list have suit usage yet (they need an update).", tooOld: true);
            if (answered > 0) return Unavailable("Not enough players have shared suit usage yet.");
            return Unavailable("None of the listed servers returned suit usage.");
        }
        var result = new Result { Available = true, Servers = new() { Listed = ready.Count, Answered = answered, Skipped = skipped } };
        foreach (var g in counted) Add(result, g.R.Reply!);
        result.Note = CombinedBoards.NoteLine(result.Servers);
        Finish(result);
        lock (_gate) _cache = (key, UtcNow(), result);
        return result;
    }

    private async Task<(Outcome Outcome, Reply? Reply)> Probe(HttpClient http, string origin, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"{origin}/leaderboard/usage", ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (Outcome.Refused, null);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return (Outcome.TooOld, null);
            if (!resp.IsSuccessStatusCode) return (Outcome.Other, null);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var r = await JsonSerializer.DeserializeAsync<Reply>(stream, Json, ct);
            if (r is null) return (Outcome.Other, null);
            return (r.Available ? Outcome.Ok : Outcome.NotEnough, r);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (Outcome.Down, null); }
        catch (HttpRequestException) { return (Outcome.Down, null); }
        catch (JsonException) { return (Outcome.Other, null); }
    }

    /// <summary>Adds one server's rows (bounded and cleaned) to the total.</summary>
    private static void Add(Result into, Reply r)
    {
        into.Cards = (int)Math.Min(int.MaxValue, (long)into.Cards + Math.Clamp(r.Cards, 0, 10_000_000));
        if (r.UpdatedUtc is { } u && (into.UpdatedUtc is null || u > into.UpdatedUtc)) into.UpdatedUtc = u;
        Merge(into.Suits, r.Suits, 1, 99_999, MaxSuits);
        Merge(into.Bursts, r.Bursts, 0, 7, MaxBursts);
    }

    private static void Merge(List<Row> into, List<Row>? rows, uint minId, uint maxId, int cap)
    {
        foreach (var x in (rows ?? new()).Take(cap))
        {
            if (x is null || x.Id < minId || x.Id > maxId) continue;
            var battles = Math.Clamp(x.Battles, 0, MaxCount);
            var wins = Math.Clamp(x.Wins, 0, battles);
            if (battles == 0) continue;
            var have = into.FirstOrDefault(y => y.Id == x.Id);
            if (have is null) into.Add(new Row { Id = x.Id, Battles = battles, Wins = wins });
            else { have.Battles = Math.Min(MaxCount, have.Battles + battles); have.Wins = Math.Min(have.Battles, have.Wins + wins); }
        }
    }

    private static Result Finish(Result r)
    {
        static List<Row> Sorted(List<Row> rows, int cap) => rows
            .Select(x => new Row { Id = x.Id, Battles = x.Battles, Wins = x.Wins, WinRate = x.Battles == 0 ? 0 : Math.Round(100.0 * x.Wins / x.Battles, 1) })
            .OrderByDescending(x => x.Battles).ThenBy(x => x.Id).Take(cap).ToList();
        r.Suits = Sorted(r.Suits, MaxSuits);
        r.Bursts = Sorted(r.Bursts, MaxBursts);
        // every battle uses exactly one burst type, so the burst total is the battle count
        r.Battles = r.Bursts.Count > 0 ? r.Bursts.Sum(x => x.Battles) : r.Suits.Sum(x => x.Battles);
        return r;
    }
}
