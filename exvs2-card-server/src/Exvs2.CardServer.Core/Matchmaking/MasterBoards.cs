using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-12-06 combined board] The merged "All servers" board from a master that offers it:
/// GET {master}/api/v1/leaderboard/{board}?limit= (public, no secret). The master adds a player's matches from every server it
/// lists into one row (one player, one row, however many servers they played on; see exvs2-lobbies docs/COMBINED-BOARD.md),
/// so this Client never sees an id and never needs a server's tag secret. A master that doesn't have the endpoint yet (404),
/// isn't a master, or doesn't answer is "not available" and the caller falls back to <see cref="CombinedBoards"/>
/// (the servers' own public boards, one row per server). Masters are tried in the player's own order. Never throws.
/// </summary>
public static class MasterBoards
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    public static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();
    private static (string Key, DateTime At, CombinedBoards.Result R)? _cache;

    private sealed class Reply
    {
        public string? Service { get; set; }
        public int MinMatches { get; set; }
        public int Ranked { get; set; }
        public DateTimeOffset? UpdatedUtc { get; set; }
        public List<CommunityBoards.Row>? Rows { get; set; }
        public bool ShowProvisional { get; set; }
        public int ProvisionalCount { get; set; }
        public List<CommunityBoards.Row>? Provisional { get; set; }
        public CombinedBoards.ServersNote? Servers { get; set; }
    }

    internal static void ResetForTests() { lock (Gate) _cache = null; }

    public static async Task<CombinedBoards.Result> Fetch(IReadOnlyList<string> masters, HttpMessageHandler? handler, int limit = CombinedBoards.MaxRows, CancellationToken ct = default)
    {
        if (masters.Count == 0) return CombinedBoards.Unavailable("No server list is set up, so there is no combined board.");
        var key = string.Join("\n", masters) + "|" + limit + "|" + (handler is null ? 0 : RuntimeHelpers.GetHashCode(handler));
        lock (Gate)
            if (_cache is { } c && c.Key == key && UtcNow() - c.At < CacheFor) return c.R;
        using var http = handler is null ? MmHttp.Client(MmHttp.Handler(), Timeout) : MmHttp.Client(handler, Timeout, disposeHandler: false);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-client/1");
        string? reason = null;
        foreach (var master in masters)
        {
            var got = await FromMaster(http, master.TrimEnd('/'), Math.Clamp(limit, 1, CombinedBoards.MaxRows), ct);
            if (got.Available) { lock (Gate) _cache = (key, UtcNow(), got); return got; }
            reason ??= got.Reason;
        }
        return CombinedBoards.Unavailable(reason ?? "The server list didn't answer.");
    }

    private static async Task<CombinedBoards.Result> FromMaster(HttpClient http, string master, int limit, CancellationToken ct)
    {
        var got = await Task.WhenAll(CommunityBoards.Boards.Select(b => One(http, master, b, limit, ct)));
        if (got.FirstOrDefault(g => g.Failure is not null).Failure is { } why) return CombinedBoards.Unavailable(why);
        var note = got.Select(g => g.Note).FirstOrDefault(n => n is not null) ?? new CombinedBoards.ServersNote();
        return new CombinedBoards.Result { Available = true, Merged = true, Servers = note, Pages = got.Select(g => g.Page!).ToList(), Note = CombinedBoards.NoteLine(note) };
    }

    private static async Task<(CommunityBoards.Page? Page, CombinedBoards.ServersNote? Note, string? Failure)> One(HttpClient http, string master, string board, int limit, CancellationToken ct)
    {
        const string Bad = "The server list didn't return the combined board.";
        try
        {
            using var resp = await http.GetAsync($"{master}/api/v1/leaderboard/{board}?limit={limit}", ct);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return (null, null, "This server list doesn't offer a merged board yet.");
            if (resp.StatusCode == HttpStatusCode.TooManyRequests) return (null, null, "The server list is busy. Try again in a minute.");
            if (!resp.IsSuccessStatusCode) return (null, null, Bad);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var p = await JsonSerializer.DeserializeAsync<Reply>(stream, Json, ct);
            if (p is null || !string.Equals(p.Service, "exvs2-master", StringComparison.Ordinal) || p.Rows is null) return (null, null, Bad);
            return (Clean(p, board, limit), CleanNote(p.Servers), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, null, "The server list didn't answer."); }
        catch (HttpRequestException) { return (null, null, "The server list could not be reached."); }
        catch (JsonException) { return (null, null, Bad); }
    }

    private static CombinedBoards.ServersNote CleanNote(CombinedBoards.ServersNote? n)
    {
        if (n is null) return new();
        var listed = Math.Clamp(n.Listed, 0, 1000);
        return new()
        {
            Listed = listed, Answered = Math.Clamp(n.Answered, 0, listed),
            Skipped = (n.Skipped ?? new()).Select(s => CombinedBoards.CleanText(s, CombinedBoards.MaxNameChars)).Where(s => s.Length > 0).Distinct().Take(CombinedBoards.MaxSkippedNames).ToList(),
        };
    }

    private static string? CleanName(string? s) => CombinedBoards.CleanText(s, CombinedBoards.MaxNameChars) is { Length: > 0 } n ? n : null;

    private static CommunityBoards.Row CleanRow(CommunityBoards.Row r) => new()
    {
        Rank = Math.Clamp(r.Rank, 0, 1_000_000),
        // [2026-12-13 show names] a name a server sent is kept even when that server (an older build) marked the row hidden
        Name = CleanName(r.Name),
        Hidden = CleanName(r.Name) is null,   // hidden only when there is no name
        ClassId = r.ClassId <= 4 ? r.ClassId : 0,
        Grade = r.Grade <= 10 ? r.Grade : 0,
        Rate = float.IsFinite(r.Rate) ? Math.Clamp(r.Rate, 0f, 100_000f) : 0f,
        Wins = Math.Min(r.Wins, 10_000_000u),
        Losses = Math.Min(r.Losses, 10_000_000u),
        Matches = Math.Min(r.Wins, 10_000_000u) + Math.Min(r.Losses, 10_000_000u),
        WinRate = double.IsFinite(r.WinRate) ? Math.Clamp(r.WinRate, 0, 100) : 0,
        TopSuitId = r.TopSuitId <= 100_000_000 ? r.TopSuitId : 0,
        Server = null,   // a merged row is a pilot, not a server; any server field a master sends is dropped
    };

    private static CommunityBoards.Page Clean(Reply p, string board, int limit) => new()
    {
        Board = board, Region = "", MinMatches = Math.Clamp(p.MinMatches, 0, 1000), Ranked = Math.Clamp(p.Ranked, 0, 10_000_000), UpdatedUtc = p.UpdatedUtc,
        Rows = (p.Rows ?? new()).Take(limit).Select(CleanRow).ToList(),
        ShowProvisional = p.ShowProvisional, ProvisionalCount = Math.Clamp(p.ProvisionalCount, 0, 10_000_000),
        Provisional = (p.Provisional ?? new()).Take(limit).Select(CleanRow).ToList(), Available = true,
    };
}
