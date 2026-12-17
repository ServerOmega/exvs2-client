using System.Net;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-12-06 combined board] The "All servers" community board: this Client asks every matchmaker on the player's
/// master list for its public board (GET {origin}/leaderboard/data?board=&amp;limit=) and merges the rows. A pilot who
/// played on more than one server appears once per server (records are not added together). Names come from the list
/// or the player's own saved server name; addresses never appear in the result. Down or silent servers are skipped
/// with a one-line note. Timeouts and missing boards degrade to an unavailable page — never throws into the web UI.
/// </summary>
public sealed class CombinedBoards(HttpMessageHandler? handler = null) : IDisposable
{
    public const int MaxRows = 200, MaxServers = 12, MaxSkippedNames = 8, MaxNameChars = 40;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>One matchmaker on the master list. <see cref="Name"/> is what the board may show (a saved name, else the list name).</summary>
    public sealed record Listed(string Name, string MatchUrl, string? HttpsUrl = null);

    /// <summary>How many listed servers were asked, how many answered, and the names of the ones skipped (down or no board).</summary>
    public sealed class ServersNote
    {
        public int Listed { get; set; }
        public int Answered { get; set; }
        public List<string> Skipped { get; set; } = new();
    }

    private sealed class Reply
    {
        public string? Board { get; set; }
        public int MinMatches { get; set; }
        public int Ranked { get; set; }
        public DateTimeOffset? UpdatedUtc { get; set; }
        public List<CommunityBoards.Row>? Rows { get; set; }
        public bool ShowProvisional { get; set; }
        public int ProvisionalCount { get; set; }
        public List<CommunityBoards.Row>? Provisional { get; set; }
    }

    public sealed class Result
    {
        public bool Available { get; set; }
        /// <summary>[2026-12-06] True when the master merged the boards (one row per pilot, see <see cref="MasterBoards"/>);
        /// false for the per-server fallback (a pilot appears once per server they played on).</summary>
        public bool Merged { get; set; }
        /// <summary>One plain line, set when not available.</summary>
        public string? Reason { get; set; }
        public ServersNote Servers { get; set; } = new();
        public List<CommunityBoards.Page> Pages { get; set; } = new();
        /// <summary>One plain line for the page ("2 of 3 servers answered. Skipped: North."), "" when every server answered.</summary>
        public string Note { get; set; } = "";
    }

    private readonly object _gate = new();
    private (string Key, DateTime At, Result R)? _cache;
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public void Dispose() { }

    public static Result Unavailable(string reason) => new() { Available = false, Reason = reason };

    /// <summary>Public board origin from a match or tag URL (https preferred). Null when the address is not usable.</summary>
    internal static string? BoardOrigin(string? matchUrl, string? httpsUrl = null)
    {
        foreach (var raw in new[] { httpsUrl, matchUrl })
        {
            var s = (raw ?? "").Trim();
            if (s.Length == 0) continue;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0) continue;
            var path = u.AbsolutePath.TrimEnd('/');
            foreach (var suf in new[] { "/match", "/tag" })
                if (path.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) path = path[..^suf.Length];
            var b = new UriBuilder(u) { Path = path.Length == 0 ? "/" : path, Query = "", Fragment = "" };
            var origin = b.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (origin.Length > 0) return origin;
        }
        return null;
    }


    /// <summary>Same matchmaker on HTTP and HTTPS (80/443 or the usual 28090/28443 pair) is one server.</summary>
    internal static string OriginKey(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var u)) return origin.ToLowerInvariant();
        var port = u.Port;
        if (u.Scheme == Uri.UriSchemeHttps)
            port = port == 28443 ? 28090 : port == 443 ? 80 : port;
        return $"{u.Host}:{port}{u.AbsolutePath.TrimEnd('/')}".ToLowerInvariant();
    }

    public async Task<Result> Fetch(IReadOnlyList<Listed> servers, int limit = MaxRows, CancellationToken ct = default)
    {
        var ready = new List<(string Name, string Origin)>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in servers)
        {
            var name = CleanText(s.Name, MaxNameChars);
            var origin = BoardOrigin(s.MatchUrl, s.HttpsUrl);
            if (name.Length == 0 || origin is null) continue;
            var originKey = OriginKey(origin);
            if (seen.TryGetValue(originKey, out var i))
            {
                // same server listed twice: keep the HTTPS origin when we have one
                if (origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    && !ready[i].Origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    ready[i] = (ready[i].Name, origin);
                continue;
            }
            seen[originKey] = ready.Count;
            ready.Add((name, origin));
            if (ready.Count >= MaxServers) break;
        }
        if (ready.Count == 0) return Unavailable("No server list is set up, so there is no combined board.");

        var key = string.Join("\n", ready.Select(s => s.Origin)) + "|" + limit;
        lock (_gate)
            if (_cache is { } c && c.Key == key && c.R.Available && UtcNow() - c.At < CacheFor) return c.R;

        using var http = handler is null ? MmHttp.Client(MmHttp.Handler(), Timeout)
            : MmHttp.Client(handler, Timeout, disposeHandler: false);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-client/1");
        var cap = Math.Clamp(limit, 1, MaxRows);
        var got = await Task.WhenAll(ready.Select(s => FromServer(http, s.Name, s.Origin, cap, ct)));

        var answered = got.Where(g => g.Ok).ToList();
        var skipped = got.Where(g => !g.Ok).Select(g => g.Name).Distinct().Take(MaxSkippedNames).ToList();
        if (answered.Count == 0)
            return Unavailable("None of the listed servers returned a community board.");

        var note = new ServersNote { Listed = ready.Count, Answered = answered.Count, Skipped = skipped };
        var pages = CommunityBoards.Boards.Select(b => Merge(b, cap, answered)).ToList();
        var result = new Result { Available = true, Servers = note, Pages = pages, Note = NoteLine(note) };
        lock (_gate) _cache = (key, UtcNow(), result);
        return result;
    }

    /// <summary>
    /// [2026-12-12 server picker] One listed or saved server's own public board, asked on demand when the player picks that server
    /// in the Leaderboards Server menu (the page never loads it with the "All servers" board). Returns the same shape as
    /// <see cref="Fetch"/> for a single server. Failure is one plain line that names the server by its saved name only:
    /// refused (401/403), no public board (404), not answering, or any other answer. Never throws, never carries an address.
    /// </summary>
    public async Task<Result> FetchOne(string name, string? matchUrl, string? httpsUrl = null, int limit = MaxRows, CancellationToken ct = default)
    {
        var label = CleanText(name, MaxNameChars);
        if (label.Length == 0) label = "This server";
        var origin = BoardOrigin(matchUrl, httpsUrl);
        if (origin is null) return Unavailable($"{label} has no address its leaderboard can be read from.");
        using var http = handler is null ? MmHttp.Client(MmHttp.Handler(), Timeout)
            : MmHttp.Client(handler, Timeout, disposeHandler: false);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-client/1");
        var cap = Math.Clamp(limit, 1, MaxRows);
        var got = await Task.WhenAll(CommunityBoards.Boards.Select(async b => (Board: b, Got: await Probe(http, origin, b, cap, ct))));
        var pages = got.Where(g => g.Got.Page is not null).Select(g => (g.Board, g.Got.Page!)).ToList();
        if (pages.Count == 0)
        {
            var fails = got.Select(g => g.Got.Failure).ToList();
            var why = fails.Contains(Failure.Refused) ? Failure.Refused : fails.Contains(Failure.Missing) ? Failure.Missing
                : fails.Contains(Failure.Down) ? Failure.Down : Failure.Other;
            return Unavailable(why switch
            {
                Failure.Refused => $"{label} doesn't share its leaderboard publicly.",
                Failure.Missing => $"{label} doesn't offer a public leaderboard.",
                Failure.Down => $"{label} isn't answering right now.",
                _ => $"{label} didn't return a leaderboard.",
            });
        }
        var answered = new List<(string Name, bool Ok, List<(string Board, Reply Page)> Pages)> { (label, true, pages) };
        var note = new ServersNote { Listed = 1, Answered = 1 };
        return new Result { Available = true, Servers = note, Pages = CommunityBoards.Boards.Select(b => Merge(b, cap, answered)).ToList(), Note = "" };
    }

    private enum Failure { None, Refused, Missing, Down, Other }

    private static async Task<(Reply? Page, Failure Failure)> Probe(HttpClient http, string origin, string board, int limit, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"{origin}/leaderboard/data?board={board}&limit={limit}", ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (null, Failure.Refused);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return (null, Failure.Missing);
            if (!resp.IsSuccessStatusCode) return (null, Failure.Other);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var r = await JsonSerializer.DeserializeAsync<Reply>(stream, Json, ct);
            return r is null ? (null, Failure.Other) : (r, Failure.None);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, Failure.Down); }
        catch (HttpRequestException) { return (null, Failure.Down); }
        catch (JsonException) { return (null, Failure.Other); }
    }

    private static async Task<(string Name, bool Ok, List<(string Board, Reply Page)> Pages)> FromServer(
        HttpClient http, string name, string origin, int limit, CancellationToken ct)
    {
        var pages = new List<(string, Reply)>();
        foreach (var board in CommunityBoards.Boards)
        {
            var one = await OneBoard(http, origin, board, limit, ct);
            if (one is not null) pages.Add((board, one));
        }
        return (name, pages.Count > 0, pages);
    }

    private static async Task<Reply?> OneBoard(HttpClient http, string origin, string board, int limit, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"{origin}/leaderboard/data?board={board}&limit={limit}", ct);
            if (!resp.IsSuccessStatusCode) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<Reply>(stream, Json, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
    }

    private static CommunityBoards.Page Merge(string board, int limit, List<(string Name, bool Ok, List<(string Board, Reply Page)> Pages)> answered)
    {
        var rows = new List<CommunityBoards.Row>();
        var provisional = new List<CommunityBoards.Row>();
        var minMatches = 0;
        DateTimeOffset? updated = null;
        var showProv = false;
        foreach (var (name, _, pages) in answered)
        {
            var p = pages.FirstOrDefault(x => x.Board == board).Page;
            if (p is null) continue;
            if (p.MinMatches > minMatches) minMatches = p.MinMatches;
            if (p.UpdatedUtc is { } u && (updated is null || u > updated)) updated = u;
            showProv |= p.ShowProvisional;
            rows.AddRange((p.Rows ?? new()).Select(r => CleanRow(r, name)));
            if (p.ShowProvisional) provisional.AddRange((p.Provisional ?? new()).Select(r => CleanRow(r, name)));
        }
        var ranked = Rank(rows, board != "mix");
        var prov = Rank(provisional, board != "mix");
        // provisional ranks are not shown as numbered; keep them after the ranked list
        return new CommunityBoards.Page
        {
            Board = board,
            Region = "",
            MinMatches = Math.Clamp(minMatches, 0, 1000),
            Ranked = ranked.Count,
            UpdatedUtc = updated,
            Rows = ranked.Take(limit).ToList(),
            ShowProvisional = showProv,
            ProvisionalCount = prov.Count,
            Provisional = prov.Take(limit).ToList(),
            Available = true,
        };
    }

    internal static List<CommunityBoards.Row> Rank(IEnumerable<CommunityBoards.Row> rows, bool isClass)
    {
        IOrderedEnumerable<CommunityBoards.Row> ordered = isClass
            ? rows.OrderByDescending(r => r.ClassId).ThenByDescending(r => r.Rate).ThenByDescending(r => r.WinRate).ThenByDescending(r => r.Matches)
            : rows.OrderByDescending(r => r.WinRate).ThenByDescending(r => r.Wins).ThenByDescending(r => r.Matches);
        return ordered.ThenBy(r => r.Name ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Server ?? "", StringComparer.OrdinalIgnoreCase)
            .Select((r, i) => { r.Rank = i + 1; return r; })
            .ToList();
    }

    internal static string NoteLine(ServersNote n)
    {
        if (n.Listed <= 0 || n.Answered >= n.Listed) return "";
        var line = $"{n.Answered} of {n.Listed} servers answered.";
        if (n.Skipped.Count > 0) line += " Skipped: " + string.Join(", ", n.Skipped) + ".";
        return line;
    }

    public static string CleanText(string? s, int max)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    private static string? CleanName(string? s) => CleanText(s, MaxNameChars) is { Length: > 0 } n ? n : null;

    private static CommunityBoards.Row CleanRow(CommunityBoards.Row r, string server) => new()
    {
        Rank = 0,
        // [2026-12-13 show names] a name a server sent is kept even when that server (an older build) marked the row hidden
        Name = CleanName(r.Name),
        Hidden = CleanName(r.Name) is null,   // hidden only when there is no name
        ClassId = r.ClassId <= 4 ? r.ClassId : 0,
        Grade = r.Grade <= 10 ? r.Grade : 0,
        Rate = float.IsFinite(r.Rate) ? Math.Clamp(r.Rate, 0f, 100_000f) : 0f,
        Wins = Math.Min(r.Wins, 10_000_000u),
        Losses = Math.Min(r.Losses, 10_000_000u),
        Matches = (uint)Math.Min((ulong)Math.Min(r.Wins, 10_000_000u) + Math.Min(r.Losses, 10_000_000u), 20_000_000u),
        WinRate = double.IsFinite(r.WinRate) ? Math.Clamp(r.WinRate, 0, 100) : 0,
        TopSuitId = r.TopSuitId <= 100_000_000 ? r.TopSuitId : 0,
        Server = CleanText(server, MaxNameChars),
        PilotId = r.PilotId is > 0 ? r.PilotId : null,   // [2026-12-17 friend id]
    };
}
