using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol.Game;
using FavoriteMs = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.FavoriteMSGroup;
using MsSkill = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup.Types.MSSkillGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-07] PreLoadCard sends a top-class card's place on this server by rate, and each favorite suit's
/// use count is the card's sortie count on that suit (both like the previous card server). Synthetic cards only.</summary>
public class TopRankAndFavoriteCountTests
{
    private static async Task<uint> Card(TestServer s, FakeCab cab, int n, uint soloClass, float soloRate, uint teamClass = 1, float teamRate = 0)
    {
        var (_, pilot) = await cab.Login(s, FakeCard.Make(n));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c =>
        {
            c.Profile.ClassIdSolo = soloClass; c.Profile.RateSolo = soloRate;
            c.Profile.ClassIdTeam = teamClass; c.Profile.RateTeam = teamRate;
            return true;
        });
        return pilot;
    }

    [Fact]
    public async Task Top_class_cards_get_their_dense_place_by_rate()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        await Card(s, cab, 401, 4, 1800);
        await Card(s, cab, 402, 4, 1700, teamClass: 4, teamRate: 1650);
        await Card(s, cab, 403, 4, 1700);
        await Card(s, cab, 404, 3, 2500);

        async Task<Response.Types.PreLoadCard.Types.LoadPlayer> Pre(int n) => (await s.Send(cab.PreLoad(FakeCard.Make(n)))).PreLoadCard.LoadPlayer;
        Assert.Equal(1u, (await Pre(401)).TopPointRankSolo);
        var second = await Pre(402);
        Assert.Equal((2u, 1u), (second.TopPointRankSolo, second.TopPointRankTeam));
        Assert.Equal(2u, (await Pre(403)).TopPointRankSolo);              // same rate, same place
        Assert.Equal(0u, (await Pre(403)).TopPointRankTeam);              // not top class in team
        Assert.Equal(0u, (await Pre(404)).TopPointRankSolo);              // not top class: no place even with a higher rate
    }

    [Fact]
    public async Task A_favorite_shows_its_suit_sortie_count()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (_, pilot) = await cab.Login(s, FakeCard.Make(405));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c =>
        {
            c.LoadCard.PilotDataGroup ??= new Response.Types.LoadCard.Types.PilotDataGroup();
            c.LoadCard.PilotDataGroup.MsSkills.Add(new MsSkill { MstMobileSuitId = 7, MsUsedNum = 12 });
            c.User.FavoriteMobileSuits.Add(new FavoriteMs { MstMobileSuitId = 7, MsUsedNum = 0 });
            c.User.FavoriteMobileSuits.Add(new FavoriteMs { MstMobileSuitId = 8, MsUsedNum = 3 });
            return true;
        });
        var favs = (await s.Send(cab.PreLoad(FakeCard.Make(405)))).PreLoadCard.User.FavoriteMobileSuits;
        Assert.Equal(12u, favs.Single(f => f.MstMobileSuitId == 7).MsUsedNum);
        Assert.Equal(3u, favs.Single(f => f.MstMobileSuitId == 8).MsUsedNum);   // no sorties recorded: keeps its count
    }
}
