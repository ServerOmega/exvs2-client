using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23 result-fixes] After a saved online result the Client submits a snapshot to /tag/leaderboard/submit.</summary>
public class LeaderboardSnapshotTests : IDisposable
{
    private const string Tag = "http://mm.example.test:28090/tag";
    private const string Secret = "tk1.snapshot-test-key-not-real";   // this Client's own key (the matchmaker stamps the id)
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lbsnap-" + Guid.NewGuid().ToString("n")[..12]);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Mm : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<(string Path, string? Secret, JsonObject Body)> Calls { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            lock (Calls) Calls.Add((req.RequestUri!.AbsolutePath, req.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.First() : null, body));
            return new HttpResponseMessage(Status) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
        }
    }

    private static CardRecord Card(byte seed, string name, uint soloW, uint soloL, bool hidden = false)
    {
        var key = new byte[32];
        key[0] = seed;
        var c = new CardRecord { Uid = "u" + seed, Key = key, PilotId = 2_000_000_000u + seed, Name = name };
        c.Profile.ClassSoloWin = soloW;
        c.Profile.ClassSoloLose = soloL;
        c.Profile.ClassIdSolo = 1;
        c.Profile.RateSolo = 1500;
        c.User.OpenPlayerLevel = !hidden;
        return c;
    }

    [Fact]
    public void Build_includes_cards_that_meet_min_matches_and_sends_every_name()
    {
        var cards = new[] { Card(1, "ANN", 1, 0), Card(2, "BOB", 0, 0), Card(3, "HID", 2, 0, hidden: true) };
        var entries = LeaderboardSnapshotSubmitter.Build(1, cards);
        Assert.Equal(2, entries.Count);
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;
        Assert.Equal("ANN", arr[0].GetProperty("name").GetString());
        Assert.False(arr[0].GetProperty("hidden").GetBoolean());
        Assert.Equal(1u, arr[0].GetProperty("classSolo").GetProperty("wins").GetUInt32());
        // [2026-12-13 show names] HID turned off "Show player level": its name and favorite suit still go to the community board
        Assert.Equal("HID", arr[1].GetProperty("name").GetString());
        Assert.False(arr[1].GetProperty("hidden").GetBoolean());
        Assert.DoesNotContain("u1", json); // no uid
        Assert.DoesNotContain(Convert.ToHexString(cards[0].Key), json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task After_a_result_the_snapshot_is_posted_to_the_tag_url_with_the_secret()
    {
        var mm = new Mm();
        var cfg = new MatchmakingConfig { TagUrl = Tag, SubmitLeaderboard = true, SubmitAfterResultSeconds = 15, SubmitMinMatches = 1 };
        var now = DateTimeOffset.UtcNow;
        await using var s = new LeaderboardSnapshotSubmitter(() => cfg, _ => Secret, () => new[] { Card(1, "ANN", 1, 0) }, mm) { Now = () => now };
        s.KickAfterResult();
        Assert.False(await s.SendDueAsync());          // not due yet
        Assert.Empty(mm.Calls);
        now = now.AddSeconds(16);
        Assert.True(await s.SendDueAsync());
        var call = Assert.Single(mm.Calls);
        Assert.Equal("/tag/leaderboard/submit", call.Path);
        Assert.Equal(Secret, call.Secret);
        Assert.True((bool)call.Body["full"]!);
        Assert.Equal(0, (int)call.Body["serverId"]!);  // the matchmaker stamps the registered id
        Assert.Equal("ANN", (string?)call.Body["entries"]![0]!["name"]);
        Assert.DoesNotContain(Secret, call.Body.ToJsonString());
    }

    private (Mm Mm, LeaderboardSnapshotSubmitter S, List<string> Log, Func<DateTimeOffset> Clock, Action<double> Advance) Make(string secret, HttpStatusCode status)
    {
        var mm = new Mm { Status = status };
        var cfg = new MatchmakingConfig { TagUrl = Tag, SubmitLeaderboard = true, SubmitAfterResultSeconds = 1, SubmitMinMatches = 1 };
        var now = DateTimeOffset.UtcNow;
        var log = new List<string>();
        var s = new LeaderboardSnapshotSubmitter(() => cfg, _ => secret, () => new[] { Card(1, "ANN", 1, 0) }, mm) { Now = () => now, Log = log.Add };
        return (mm, s, log, () => now, sec => now = now.AddSeconds(sec));
    }

    [Fact]
    public async Task A_shared_secret_never_submits_and_says_so_once()
    {
        // live 2026-11-23: a pasted shared secret kept serverId 0, so the matchmaker answered 400 "serverId is required." every 2 s
        var (mm, s, log, _, advance) = Make("pasted-shared-secret-not-real", HttpStatusCode.BadRequest);
        await using var _s = s;
        for (var i = 0; i < 3; i++)
        {
            s.KickAfterResult();
            advance(30);
            Assert.False(await s.SendDueAsync());
        }
        Assert.Empty(mm.Calls);
        Assert.Equal(3, s.SkippedShared);
        Assert.Single(log, l => l.Contains("own key"));
    }

    [Fact]
    public async Task A_refused_snapshot_waits_for_the_next_result()
    {
        var (mm, s, log, _, advance) = Make(Secret, HttpStatusCode.BadRequest);
        await using var _s = s;
        s.KickAfterResult();
        advance(2);
        Assert.False(await s.SendDueAsync());
        for (var i = 0; i < 30; i++) { advance(2); await s.SendDueAsync(); }   // the 2 s loop ticks
        Assert.Single(mm.Calls);
        Assert.Contains(log, l => l.Contains("not retried until the next result"));
        s.KickAfterResult();                                                     // a new result tries again
        advance(2);
        await s.SendDueAsync();
        Assert.Equal(2, mm.Calls.Count);
    }

    [Fact]
    public async Task Server_errors_back_off_and_recover()
    {
        var (mm, s, _, _, advance) = Make(Secret, HttpStatusCode.ServiceUnavailable);
        await using var _s = s;
        s.KickAfterResult();
        advance(2);
        Assert.False(await s.SendDueAsync());                 // 1st failure: wait 20 s
        advance(18); await s.SendDueAsync();
        Assert.Single(mm.Calls);
        advance(3); await s.SendDueAsync();                   // 21 s later: 2nd try, then wait 40 s
        Assert.Equal(2, mm.Calls.Count);
        advance(38); await s.SendDueAsync();
        Assert.Equal(2, mm.Calls.Count);
        mm.Status = HttpStatusCode.OK;
        advance(3);
        Assert.True(await s.SendDueAsync());
        Assert.Equal(3, mm.Calls.Count);
        advance(60); Assert.False(await s.SendDueAsync());   // sent: nothing more until the next result
        Assert.Equal(3, mm.Calls.Count);
    }

    [Theory]
    [InlineData(1, 20)]
    [InlineData(2, 40)]
    [InlineData(5, 320)]
    [InlineData(9, 600)]
    public void Backoff_doubles_up_to_ten_minutes(int failures, double seconds) =>
        Assert.Equal(seconds, LeaderboardSnapshotSubmitter.Backoff(failures).TotalSeconds);
}
