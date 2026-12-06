using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 combined board] The master's merged board (one row per pilot) and the fallback to per-server rows.</summary>
[Collection("MasterHandler")]
public class MergedBoardTests
{
    /// <summary>A master with /api/v1/leaderboard/{board} (merged) and /api/v1/servers; a per-server public board at /leaderboard/data.</summary>
    sealed class Master : HttpMessageHandler
    {
        public HttpStatusCode Merged = HttpStatusCode.OK;
        public string Service = "exvs2-master";
        public bool RowsMissing;
        public int MergedCalls, ServerBoardCalls;
        public string Rows = "[{\"rank\":1,\"name\":\"Amuro\",\"hidden\":false,\"classId\":3,\"grade\":2,\"rate\":1600.04,\"wins\":45,\"losses\":10,\"matches\":55,\"winRate\":81.8,\"topSuitId\":326,\"pid\":\"p1-abc\",\"key\":\"deadbeef\",\"server\":\"North\"},"
            + "{\"rank\":2,\"name\":\"\",\"hidden\":true,\"classId\":1,\"grade\":4,\"rate\":1500,\"wins\":5,\"losses\":5,\"matches\":10,\"winRate\":50,\"topSuitId\":0}]";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (path.Contains("/api/v1/leaderboard/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref MergedCalls);
                if (Merged != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Merged) { Content = new StringContent("{}") });
                var board = path.Split('/').Last();
                var rows = RowsMissing ? "" : ",\"rows\":" + Rows;
                return Task.FromResult(Ok("{\"service\":\"" + Service + "\",\"board\":\"" + board + "\",\"minMatches\":5,\"ranked\":2" + rows
                    + ",\"showProvisional\":false,\"provisionalCount\":0,\"provisional\":[],\"servers\":{\"listed\":3,\"answered\":2,\"skipped\":[\"Server C\"]}}"));
            }
            if (path.Contains("/api/v1/servers", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(Ok("""{"service":"exvs2-master","servers":[{"id":"w","name":"West","matchUrl":"http://west.example.net/match"},{"id":"e","name":"East","matchUrl":"http://east.example.net/match"}]}"""));
            Interlocked.Increment(ref ServerBoardCalls);
            var b = request.RequestUri!.Query.Contains("board=mix") ? "mix" : "class-solo";
            return Task.FromResult(Ok("{\"board\":\"" + b + "\",\"minMatches\":5,\"ranked\":1,\"rows\":[{\"rank\":1,\"name\":\"" + (request.RequestUri.Host.StartsWith("west") ? "W-pilot" : "E-pilot")
                + "\",\"hidden\":false,\"classId\":1,\"grade\":5,\"rate\":1510,\"wins\":6,\"losses\":0,\"matches\":6,\"winRate\":100}],\"showProvisional\":false,\"provisionalCount\":0,\"provisional\":[]}"));
        }
    }

    static readonly string[] One = { "https://master.example.net" };

    [Fact]
    public async Task The_merged_board_has_one_row_per_pilot_no_ids_and_no_server_names_on_rows()
    {
        MasterBoards.ResetForTests();
        var h = new Master();
        var r = await MasterBoards.Fetch(One, h);
        Assert.True(r.Available);
        Assert.True(r.Merged);
        Assert.Equal(new[] { "class-solo", "class-team", "mix" }, r.Pages.Select(p => p.Board).ToArray());
        Assert.Equal("2 of 3 servers answered. Skipped: Server C.", r.Note);
        var top = r.Pages[0].Rows[0];
        Assert.Equal("Amuro", top.Name);
        Assert.Equal(55u, top.Matches);
        Assert.Null(top.Server);
        Assert.True(r.Pages[0].Rows[1].Hidden);
        Assert.Null(r.Pages[0].Rows[1].Name);
        var json = JsonSerializer.Serialize(r, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ToLowerInvariant();
        Assert.DoesNotContain("pid", json); Assert.DoesNotContain("p1-", json); Assert.DoesNotContain("deadbeef", json); Assert.DoesNotContain("north", json);
    }

    [Fact]
    public async Task A_good_answer_is_cached_for_a_minute()
    {
        MasterBoards.ResetForTests();
        var now = new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);
        MasterBoards.UtcNow = () => now;
        try
        {
            var h = new Master();
            await MasterBoards.Fetch(One, h);
            var first = h.MergedCalls;
            await MasterBoards.Fetch(One, h);
            Assert.Equal(first, h.MergedCalls);
            now = now.AddSeconds(61);
            await MasterBoards.Fetch(One, h);
            Assert.Equal(first * 2, h.MergedCalls);
        }
        finally { MasterBoards.UtcNow = () => DateTime.UtcNow; MasterBoards.ResetForTests(); }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "This server list doesn't offer a merged board yet.")]
    [InlineData(HttpStatusCode.TooManyRequests, "The server list is busy. Try again in a minute.")]
    [InlineData(HttpStatusCode.BadGateway, "The server list didn't return the combined board.")]
    public async Task A_master_that_cannot_help_is_one_plain_line(HttpStatusCode status, string line)
    {
        MasterBoards.ResetForTests();
        var r = await MasterBoards.Fetch(One, new Master { Merged = status });
        Assert.False(r.Available);
        Assert.Equal(line, r.Reason);
    }

    [Fact]
    public async Task Something_that_is_not_a_master_or_has_no_rows_is_refused()
    {
        MasterBoards.ResetForTests();
        Assert.False((await MasterBoards.Fetch(One, new Master { Service = "other" })).Available);
        Assert.False((await MasterBoards.Fetch(One, new Master { RowsMissing = true })).Available);
        Assert.Equal("No server list is set up, so there is no combined board.", (await MasterBoards.Fetch(Array.Empty<string>(), new Master())).Reason);
    }

    [Fact]
    public async Task The_page_uses_the_merged_board_and_never_asks_the_servers()
    {
        MasterBoards.ResetForTests();
        var h = new Master();
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start(dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"url\":\"https://master.example.net\"}");
            });
            c.Rt.Settings.SetupComplete = true;
            var combined = (await c.Get("api/leaderboards"))["combined"]!;
            Assert.True(combined["available"]!.GetValue<bool>());
            Assert.True(combined["merged"]!.GetValue<bool>());
            Assert.Equal(0, h.ServerBoardCalls);
            Assert.Equal("Amuro", combined["boards"]![0]!["rows"]![0]!["name"]!.GetValue<string>());
        }
        finally { ClientLeaderboards.MasterHandler = null; MasterBoards.ResetForTests(); }
    }

    [Fact]
    public async Task Without_a_merged_board_the_page_falls_back_to_one_row_per_server()
    {
        MasterBoards.ResetForTests();
        var h = new Master { Merged = HttpStatusCode.NotFound };
        try
        {
            ClientLeaderboards.MasterHandler = h;
            await using var c = await TestClient.Start(dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"url\":\"https://master.example.net\"}");
            });
            c.Rt.Settings.SetupComplete = true;
            var combined = (await c.Get("api/leaderboards"))["combined"]!;
            Assert.True(combined["available"]!.GetValue<bool>());
            Assert.False(combined["merged"]!.GetValue<bool>());
            Assert.True(h.ServerBoardCalls > 0);
            var names = combined["boards"]![0]!["rows"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToList();
            Assert.Contains("W-pilot", names); Assert.Contains("E-pilot", names);
        }
        finally { ClientLeaderboards.MasterHandler = null; MasterBoards.ResetForTests(); }
    }

    [Fact]
    public void The_merged_hint_says_a_pilot_appears_once_and_exists_in_every_language()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("leaderboard.js")!);
        Assert.Contains("cmb.merged ? L(\"extra.lb_all_hint_merged\"", js);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.True(t.TryGetValue("extra.lb_all_hint_merged", out var v) && !string.IsNullOrWhiteSpace(v), loc);
        }
        var banned = "roll" + "back";
        Assert.DoesNotContain(banned, js, StringComparison.OrdinalIgnoreCase);
    }
}
