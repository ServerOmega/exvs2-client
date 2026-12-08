using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 presence] The player list's main menu / practice status reaches the matchmaker, and a cab that is still running
/// keeps reporting to the server it booted with after a live server switch.</summary>
public sealed class PresenceStatusTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public JsonNode? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Content is not null) Body = JsonNode.Parse(await req.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Presence_carries_the_activity_word_and_its_age()
    {
        var h = new Capture();
        var pl = new PlayerListClient(h);
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "menu", ActivityAgeSeconds = 42 }, default);
        Assert.Equal("menu", h.Body!["activity"]!.GetValue<string>());
        Assert.Equal(42, h.Body!["activityAgeSeconds"]!.GetValue<int>());

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "practice", ActivityAgeSeconds = 99999 }, default);
        Assert.Equal("practice", h.Body!["activity"]!.GetValue<string>());
        Assert.Equal(3600, h.Body!["activityAgeSeconds"]!.GetValue<int>());   // the server's own limit

        // only the three known words go out; anything else, or nothing, clears it
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "192.168.1.5", ActivityAgeSeconds = 5 }, default);
        Assert.Null(h.Body!["activity"]);
        Assert.Null(h.Body!["activityAgeSeconds"]);
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable"), default);
        Assert.Null(h.Body!["activity"]);
    }

    [Fact]
    public async Task A_card_in_reports_main_menu_to_the_matchmaker()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        await ParityWebTests.CardIn(c, FakeCard.Make(61));
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence" && JsonNode.Parse(x.Body)!["name"] is not null));
        var body = mm.Snapshot().Where(x => x.Path == "/tag/presence").Select(x => JsonNode.Parse(x.Body)!).Last(b => b["name"] is not null);
        Assert.Equal("menu", body["activity"]?.GetValue<string>());
        Assert.InRange(body["activityAgeSeconds"]!.GetValue<int>(), 0, 60);
    }

    [Fact]
    public void Pins_keep_the_first_server_per_folder_and_let_go_when_the_cab_closes()
    {
        var pins = new CabMatchPins();
        pins.Pin("E:/cab1", "http://old.example/match", "old-secret");
        pins.Pin("E:/cab1", "http://newer.example/match", "newer-secret");   // a second switch: the older server is the true one
        pins.Pin("E:/cab2", "", "x");
        pins.Pin("E:/cab3", "http://old.example/match", "");
        Assert.Equal(1, pins.Count);
        Assert.Equal(("http://old.example/match", "old-secret"), pins.For(new[] { "E:/none", "e:/CAB1" }));
        Assert.Null(pins.For(new[] { "E:/none" }));
        pins.Release(f => true);
        Assert.Equal(1, pins.Count);
        pins.Release(f => false);
        Assert.Equal(0, pins.Count);
    }

    [Fact]
    public async Task After_a_live_switch_a_running_cabs_card_keeps_reporting_to_the_server_the_cab_booted_with()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(62));
        var id = c.Rt.Parity.Here.Active().Single();
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        await Task.Delay(200);                                // the report is on record once it has been answered

        c.Rt.Parity.CabRunningOverride = _ => true;          // the cab keeps running through the switch
        c.Rt.MatchBusyCheck = () => false;
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        var r = await c.Post($"api/op/servers/{b}/use", new { });
        Assert.False(r["pending"]!.GetValue<bool>());
        await Task.Delay(300);                                // AfterLiveSwitchAsync runs in the background

        // the card is still reported to the old server: that is where the running cab searches
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        var n0 = mm.Snapshot().Count(x => x.Path == "/tag/presence");
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        Assert.All(mm.Snapshot().Where(x => x.Path == "/tag/presence").Skip(n0), x => Assert.Equal("fake-tag-secret-for-tests", x.Secret));
        Assert.DoesNotContain(mm.Snapshot(), x => x.Secret == "fake-b");
        Assert.DoesNotContain(mm.Snapshot(), x => x.Path == "/tag/presence" && JsonNode.Parse(x.Body)!["leave"] is not null);   // no leave sent to the old server

        // the cab is closed: the next start reads the new server, so the card reports there
        c.Rt.Parity.CabRunningOverride = _ => false;
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        Assert.Equal("fake-b", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Secret == "fake-b");
    }
}
