using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Config;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// GET {tagUrl}/leaderboard/{board} with X-Tag-Secret, the same base and header as the room registry.
/// Boards are class-solo, class-team and mix. Missing config, a timeout, or a 404 degrades to an empty
/// unavailable page — never throws into the web UI.
/// </summary>
public sealed class CommunityBoards(HttpMessageHandler? handler = null) : IDisposable
{
    public static readonly string[] Boards = { "class-solo", "class-team", "mix" };
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public sealed class Row
    {
        public int Rank { get; set; }
        public string? Name { get; set; }
        public bool Hidden { get; set; }
        public uint ClassId { get; set; }
        public uint Grade { get; set; }
        public float Rate { get; set; }
        public uint Wins { get; set; }
        public uint Losses { get; set; }
        public uint Matches { get; set; }
        public double WinRate { get; set; }
        public uint TopSuitId { get; set; }
        /// <summary>[2026-12-06 combined board] The listed or saved server name; empty on a single-server board. Never an address.</summary>
        public string? Server { get; set; }
        /// <summary>[2026-12-17 friend id] The player's Friend ID (pilot id) when the matchmaker sends it (null = older matchmaker,
        /// a hidden player, or the combined board from the master list, which sends none).</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public uint? PilotId { get; set; }
    }

    public sealed class Page
    {
        public string Board { get; set; } = "";
        public string Region { get; set; } = "";
        public int MinMatches { get; set; }
        public int Ranked { get; set; }
        public DateTimeOffset? UpdatedUtc { get; set; }
        public List<Row> Rows { get; set; } = new();
        public bool ShowProvisional { get; set; }
        public int ProvisionalCount { get; set; }
        public List<Row> Provisional { get; set; } = new();
        public bool Available { get; set; }
        public string? Reason { get; set; }
    }

    public void Dispose() { }

    public async Task<IReadOnlyList<Page>> Fetch(MatchmakingConfig mm, string? secret, int limit = 50, CancellationToken ct = default)
    {
        var pages = new List<Page>();
        var tag = mm.EffectiveTagUrl();
        if (string.IsNullOrWhiteSpace(tag))
            return Boards.Select(b => new Page { Board = b, Available = false, Reason = "No matchmaker is configured." }).ToList();
        if (string.IsNullOrWhiteSpace(secret))
            return Boards.Select(b => new Page { Board = b, Available = false, Reason = "The matchmaker tag secret is not set." }).ToList();

        using var http = handler is null ? MmHttp.Client(MmHttp.Signed(MmHttp.Handler()), TimeSpan.FromSeconds(3))
            : MmHttp.Client(handler, TimeSpan.FromSeconds(3), disposeHandler: false);
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-Tag-Secret", secret.Trim());
        foreach (var board in Boards)
        {
            pages.Add(await One(http, tag.TrimEnd('/'), board, Math.Clamp(limit, 1, 200), ct));
        }
        return pages;
    }

    private static async Task<Page> One(HttpClient http, string tag, string board, int limit, CancellationToken ct)
    {
        var page = new Page { Board = board };
        try
        {
            using var resp = await http.GetAsync($"{tag}/leaderboard/{board}?limit={limit}", ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                page.Reason = "This matchmaker has no community leaderboard (or it is turned off).";
                return page;
            }
            if (HookReject.IsHookRefuse(resp))
            {
                page.Reason = await HookReject.MessageAsync(resp, ct);
                return page;
            }
            if (TagAuthWatch.IsRejection(resp.StatusCode))
            {
                page.Reason = TagAuthWatch.Message;
                return page;
            }
            if (!resp.IsSuccessStatusCode)
            {
                page.Reason = "The matchmaker did not return the community board.";
                return page;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var got = await JsonSerializer.DeserializeAsync<Page>(stream, Json, ct);
            if (got is null) { page.Reason = "The community board reply was empty."; return page; }
            got.Board = string.IsNullOrWhiteSpace(got.Board) ? board : got.Board;
            got.Available = true;
            got.Reason = null;
            return got;
        }
        catch (TaskCanceledException)
        {
            page.Reason = "The matchmaker timed out.";
            return page;
        }
        catch (HttpRequestException)
        {
            page.Reason = "The matchmaker could not be reached.";
            return page;
        }
        catch (JsonException)
        {
            page.Reason = "The community board reply was not valid JSON.";
            return page;
        }
    }
}
