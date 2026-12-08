using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using PreUser = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>2026-11-19 player list flair (favorite suit, badge, class/grade) and the one Start/Stop LM button. Fake data only.</summary>
public sealed class FlairTests
{
    private static CardRecord Card(params uint[] favorites)
    {
        var c = new CardRecord { Uid = "fake-uid", Key = new byte[16], PilotId = 1000001, Name = "ANN" };
        foreach (var f in favorites) c.User.FavoriteMobileSuits.Add(new PreUser.Types.FavoriteMSGroup { MstMobileSuitId = f });
        return c;
    }

    [Fact]
    public void Flair_FirstNonZeroFavorite_Badge_SoloClassAndGrade_NotTheTriadPartner()
    {
        var c = Card(0, 1234, 999);
        c.User.BadgeId = 12;
        c.Profile.ClassIdSolo = 3; c.Profile.GradeSolo = 4;
        c.Profile.ClassIdTeam = 2; c.Profile.GradeTeam = 9;
        c.LoadCard.MobileUserGroup = new() { MstMobileSuitId = 777 };   // Triad CPU partner: never the default suit
        Assert.Equal(new CardFlair(1234, 12, 3, 4), CardFlair.From(c));
    }

    [Fact]
    public void Flair_TeamClassOnlyWithoutSolo_AndOutOfRangeIsBlank()
    {
        var c = Card();
        c.Profile.ClassIdTeam = 4; c.Profile.GradeTeam = 1;
        Assert.Equal(new CardFlair(0, 0, 4, 1), CardFlair.From(c));
        Assert.Equal(CardFlair.None, CardFlair.From(null));
        Assert.Equal(new CardFlair(0, 0, 0, 0), new CardFlair(5_000_000, 70_000, 9, 3).Clean());
        Assert.Equal(new CardFlair(5, 6, 2, 0), new CardFlair(5, 6, 2, 11).Clean());
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body;
        public string Reply = "{}";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.Content is not null) Body = await r.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Presence_SendsFlair_AndNoneForAHiddenPlayer()
    {
        var h = new Capture();
        var pl = new PlayerListClient(h);
        Assert.True(await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable", 3,
            "exvs2-client/0.1.0", "IB-1.13-b106547", Grade: 4, FavMsId: 1234, BadgeId: 12), default));
        var b = JsonNode.Parse(h.Body!)!;
        Assert.Equal((3u, 4u, 1234u, 12u), (b["classId"]!.GetValue<uint>(), b["grade"]!.GetValue<uint>(), b["favMsId"]!.GetValue<uint>(), b["badgeId"]!.GetValue<uint>()));

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", true, "wired", "stable", 3,
            Grade: 4, FavMsId: 1234, BadgeId: 12), default);
        var hid = JsonNode.Parse(h.Body!)!;
        Assert.True(hid["hidden"]!.GetValue<bool>());
        Assert.Equal((0u, 0u, 0u, 0u), (hid["classId"]!.GetValue<uint>(), hid["grade"]!.GetValue<uint>(), hid["favMsId"]!.GetValue<uint>(), hid["badgeId"]!.GetValue<uint>()));
    }

    [Fact]
    public async Task RemoteRows_ReadFlair_BlankBadValues_AndMapInMatch()
    {
        var h = new Capture
        {
            Reply = "{\"players\":[{\"name\":\"A\",\"state\":\"inMatch\",\"classId\":3,\"grade\":4,\"favMsId\":1234,\"badgeId\":12}," +
                    "{\"name\":\"B\",\"state\":\"idle\",\"classId\":0,\"grade\":4,\"favMsId\":-1,\"badgeId\":99999999},{\"name\":\"C\",\"state\":\"searching\"}]}",
        };
        var r = await new PlayerListClient(h).FetchAsync("http://mm.example:28090/match", default);
        Assert.Equal("in_match", r.Players[0].State);
        Assert.Equal((3u, 4u, 1234u, 12u), (r.Players[0].ClassId, r.Players[0].Grade, r.Players[0].FavMsId, r.Players[0].BadgeId));
        Assert.Equal("idle", r.Players[1].State);
        Assert.Equal((0u, 0u, 0u, 0u), (r.Players[1].ClassId, r.Players[1].Grade, r.Players[1].FavMsId, r.Players[1].BadgeId));
        Assert.Equal((0u, 0u, 0u), (r.Players[2].Grade, r.Players[2].FavMsId, r.Players[2].BadgeId));
    }

    [Fact]
    public void Labels_AreKeptUntilTheFileChanges()
    {
        // [2026-12-06 perf] read once per change, not per refresh; an edit with the same size is still seen (newer time)
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-labels-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, FlairLabels.FileName);
            File.WriteAllText(file, "{\"suits\": {\"1234\": \"Aaaa\"}}");
            var a = FlairLabels.Load(dir);
            Assert.Same(a, FlairLabels.Load(dir));
            File.WriteAllText(file, "{\"suits\": {\"1234\": \"Bbbb\"}}");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
            Assert.Equal("Bbbb", FlairLabels.Load(dir).Suits["1234"]);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Labels_TemplateIsCreatedEmpty_AndOperatorNamesAreRead()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-labels-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var first = FlairLabels.Load(dir);
            Assert.Empty(first.Suits);
            var file = Path.Combine(dir, FlairLabels.FileName);
            Assert.True(File.Exists(file));
            var tmpl = FlairLabels.Parse(File.ReadAllText(file));
            Assert.Empty(tmpl.Suits); Assert.Empty(tmpl.Badges);
            File.WriteAllText(file, "{ // mine\n \"suits\": {\"1234\": \"My Suit\", \"0\": \"zero\", \"x\": \"bad\", \"7\": \" \\u0001 \"}, \"badges\": {\"12\": \"Gold\"}, }");
            var l = FlairLabels.Load(dir);
            Assert.Equal("My Suit", l.Suits["1234"]);
            Assert.Single(l.Suits);
            Assert.Equal("Gold", l.Badges["12"]);
            File.WriteAllText(file, "not json");
            Assert.Empty(FlairLabels.Load(dir).Suits);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Players_page_has_the_flair_columns()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        foreach (var col in new[] { "Favorite suit", "Class/Grade" }) Assert.Equal(2, html.Split("<th>" + col + "</th>").Length - 1);
        Assert.DoesNotContain("<th>Badge</th>", html);   // [2026-12-08] the Badge column is gone
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("MS #", js);
        Assert.Contains("exvs2GamePicPath(\"suit\"", js);   // suit picture from the player's own image folder
    }

    [Fact]
    public void Status_page_has_one_Start_Stop_LM_button()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("index.html")!);
        Assert.Contains("id=\"lmtoggle\"", html);
        Assert.DoesNotContain("id=\"lmstart\"", html);
        Assert.DoesNotContain("id=\"lmstop\"", html);
        Assert.DoesNotContain(">Stop LM<", html);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("function lmToggleView", js);
        Assert.Contains("Starting…", js);
        Assert.Contains("Stopping…", js);
        Assert.Contains("/api/op/lm/${action}", js);
        Assert.DoesNotContain("#lmstart", js);
        Assert.DoesNotContain("#lmstop", js);
    }

    [Fact]
    public void Web_errors_read_the_flat_message_shape()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("function errorText", js);
        Assert.DoesNotContain("j?.error?.message ||", js);
    }
}
