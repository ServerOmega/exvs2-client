using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-28] Community board favorite suit is sent (it was always 0); Suit boxes under the player boxes.</summary>
public class BoardsAndSuitFilterTests
{
    private static CardRecord Card(long id, string name)
    {
        var key = new byte[32]; key[0] = (byte)id;
        var c = new CardRecord { CardId = id, Uid = "u" + id, Key = key, PilotId = 2_000_000_000u + (uint)id, Name = name };
        c.Profile.ClassSoloWin = 3; c.Profile.ClassSoloLose = 1; c.Profile.ClassIdSolo = 1; c.Profile.RateSolo = 1500;
        c.Profile.FreeWin = 2;
        c.User.OpenPlayerLevel = true;
        return c;
    }

    [Fact]
    public void The_snapshot_carries_each_cards_favorite_suit_as_topSuitId_on_every_board_even_when_player_level_is_off()
    {
        var ann = Card(1, "ANN"); var hid = Card(2, "HID"); hid.User.OpenPlayerLevel = false;
        var fav = new Dictionary<long, uint> { [1] = 1234, [2] = 99 };
        var json = JsonSerializer.Serialize(LeaderboardSnapshotSubmitter.Build(1, new[] { ann, hid }, null, fav), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        var a = doc.RootElement[0];
        Assert.Equal(1234u, a.GetProperty("classSolo").GetProperty("topSuitId").GetUInt32());
        Assert.Equal(1234u, a.GetProperty("mix").GetProperty("topSuitId").GetUInt32());
        Assert.Equal(99u, doc.RootElement[1].GetProperty("classSolo").GetProperty("topSuitId").GetUInt32());   // [2026-12-13 show names]
        // without a lookup it stays 0 (old behaviour), never throws
        var none = JsonSerializer.Serialize(LeaderboardSnapshotSubmitter.Build(1, new[] { ann }), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Contains("\"topSuitId\":0", none);
    }

    private static MatchTeamFilter.Player P(string n, uint suit) => new(n, 0, 0, suit);

    [Fact]
    public void A_suit_box_pairs_with_its_player_box_and_needs_a_different_seat_per_box()
    {
        var team = new[] { P("Me", 10), P("Ann", 20) };
        var foes = new[] { P("Bob", 30), P("Cy", 30) };
        // name + suit in one slot = one seat that has both
        Assert.True(MatchTeamFilter.MatchTeams(team, foes, new[] { new MatchTeamFilter.Query("Ann", true, 20), default }, new[] { default(MatchTeamFilter.Query), default }));
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { new MatchTeamFilter.Query("Ann", true, 10), default }, new[] { default(MatchTeamFilter.Query), default }));
        // a suit alone = any seat on that side with it; either seat of the team
        Assert.True(MatchTeamFilter.MatchTeams(team, foes, new[] { new MatchTeamFilter.Query(null, false, 20), default }, new MatchTeamFilter.Query[2]));
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { new MatchTeamFilter.Query(null, false, 30), default }, new MatchTeamFilter.Query[2]));   // 30 is on the other team
        // the same suit in both opponent boxes works only when two opponents used it (mirror)
        Assert.True(MatchTeamFilter.MatchTeams(team, foes, new MatchTeamFilter.Query[2], new[] { new MatchTeamFilter.Query(null, false, 30), new MatchTeamFilter.Query(null, false, 30) }));
        Assert.False(MatchTeamFilter.MatchTeams(team, new[] { P("Bob", 30), P("Cy", 31) }, new MatchTeamFilter.Query[2], new[] { new MatchTeamFilter.Query(null, false, 30), new MatchTeamFilter.Query(null, false, 30) }));
        // name in one box + the same player's suit in another box are two different seats
        Assert.False(MatchTeamFilter.MatchTeams(team, foes, new[] { new MatchTeamFilter.Query("Ann", true, 0), new MatchTeamFilter.Query(null, false, 20) }, new MatchTeamFilter.Query[2]));
    }

    [Fact]
    public void Suit_menus_list_only_suits_that_still_fit_the_other_boxes()
    {
        var m1 = new MatchTeamFilter.Sides(new[] { P("Me", 10), P("Ann", 20) }, new[] { P("Bob", 30), P("Cy", 31) });
        var m2 = new MatchTeamFilter.Sides(new[] { P("Me", 11), P("Dee", 21) }, new[] { P("Bob", 32), P("Cy", 33) });
        var teamQ = new[] { new MatchTeamFilter.Query("Ann", true), default };
        var foeQ = new MatchTeamFilter.Query[2];
        // second team slot suit menu: only suits of seats other than Ann's, in matches Ann played
        var menu = MatchTeamFilter.SuggestBox(new[] { m1, m2 }, teamQ, foeQ, true, 1, true);
        Assert.Equal(new uint[] { 10 }, menu.Select(o => o.SuitId).ToArray());
        // the first team slot's suit menu with Ann typed: only Ann's suit
        var own = MatchTeamFilter.SuggestBox(new[] { m1, m2 }, teamQ, foeQ, true, 0, true);
        Assert.Equal(new uint[] { 20 }, own.Select(o => o.SuitId).ToArray());
        // opponent suit menu follows the team pick
        var foe = MatchTeamFilter.SuggestBox(new[] { m1, m2 }, teamQ, foeQ, false, 0, true);
        Assert.Equal(new uint[] { 30, 31 }, foe.Select(o => o.SuitId).OrderBy(x => x).ToArray());
        // player menu respects the box's own suit: players with suit 21 are only Dee
        var teamQ2 = new[] { default, new MatchTeamFilter.Query(null, false, 21) };
        var names = MatchTeamFilter.SuggestBox(new[] { m1, m2 }, new[] { new MatchTeamFilter.Query(null, false, 21), default }, foeQ, true, 0, false);
        Assert.Equal(new[] { "Dee" }, names.Select(o => o.Label).ToArray());
        _ = teamQ2;
    }
}
