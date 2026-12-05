using System.Net;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Old editor's team look (BGM, name colour, background, effect, emblem), kept on the Client only. Synthetic cards only.</summary>
public class TeamLookTests
{
    [Fact]
    public async Task Owner_saves_a_look_for_a_team_on_the_card_and_reads_it_back()
    {
        await using var c = await TestClient.Start();
        using var f = new LegacyFixture();
        var a = FakeCard.Make(2501);
        f.AddCard(a, "LOOK", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        c.Rt.Server!.Context.Cards.Update(card.CardId, x => { (x.LoadCard.MobileUserGroup ??= new()).TagTeams.Add(new TagTeamGroup { Id = 5, Name = "EXTREME TEAM", PartnerId = 9 }); return true; });

        // not signed in: no access (loopback is operator, and operators get 403 on owner pages)
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.GetAsync("api/card/teams/looks")).StatusCode);

        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        await c.Post("api/card/teams/look", new { teamId = 5, look = new { bgm = 3, nameColor = 2, background = 7, effect = 1, emblem = 4 } });
        var looks = await c.Get("api/card/teams/looks");
        Assert.Equal(7, looks["5"]!["background"]!.GetValue<int>());
        Assert.Equal(4, looks["5"]!["emblem"]!.GetValue<int>());
        Assert.True(File.Exists(Path.Combine(c.Data, "team-looks.json")));

        Assert.Equal(HttpStatusCode.NotFound, (await c.PostRaw("api/card/teams/look", new { teamId = 77, look = new { bgm = 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/teams/look", new { teamId = 5, look = new { bgm = ClientCardEditor.MaxId + 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/teams/look", new { teamId = 5 })).StatusCode);
    }

    [Fact]
    public void Friends_script_has_the_old_tabs_and_the_team_editor()
    {
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        foreach (var s in new[] { "Friends", "Teams", "Requests", "Blocked", "Send a friend request", "Edit team", "/api/card/teams/look" })
            Assert.Contains(s, js);
        Assert.Contains("class: \"oe-inner\"", js);
        Assert.Contains("Partner on another card server", js);
        Assert.Contains("Create a code", js);
        Assert.DoesNotContain("O.exp(\"Partner on another card server\"", js);
        var p = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("lmhead", p);
    }
}
