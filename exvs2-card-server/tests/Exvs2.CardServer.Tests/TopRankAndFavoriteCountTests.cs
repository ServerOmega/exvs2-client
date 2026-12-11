using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol.Game;
using FavoriteMs = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.FavoriteMSGroup;
using MsSkill = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup.Types.MSSkillGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-07] PreLoadCard sends each favorite suit's use count as the card's sortie count on that suit (like the
/// previous card server). [2026-12-08 ranks-badges] A top-class card's point rank is its place on the matchmaker's
/// leaderboard (the user's choice), and no position when there is no matchmaker or no answer. Synthetic cards only.</summary>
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

    /// <summary>A fake matchmaker: answers POST /tag/leaderboard/position with the given JSON, or a status.</summary>
    private sealed class FakeMatchmaker(System.Net.HttpStatusCode status, string json) : HttpMessageHandler
    {
        public int Calls;
        public string? LastBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            LastPath = request.RequestUri!.AbsolutePath;
            if (LastPath.EndsWith("/leaderboard/position", StringComparison.Ordinal) && LastBody is not null) PositionBodies.Add(LastBody);
            return new HttpResponseMessage(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }
        public string? LastPath;
        public readonly System.Collections.Concurrent.ConcurrentBag<string> PositionBodies = new();
    }

    private static Exvs2.CardServer.Core.Config.ServerConfig WithMatchmaker()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://matchmaker.example/match";
        return cfg;
    }

    [Fact]
    public async Task Top_class_cards_get_their_matchmaker_leaderboard_position()
    {
        var mm = new FakeMatchmaker(System.Net.HttpStatusCode.OK, """{"ok":true,"solo":{"rank":7,"ranked":300,"classId":4},"team":{"rank":2,"ranked":120,"classId":4}}""");
        await using var s = await TestServer.Start(WithMatchmaker(), tagSecret: "test-secret", matchmaker: mm);
        var cab = new FakeCab();
        var p401 = await Card(s, cab, 401, 4, 1800);
        await Card(s, cab, 402, 4, 1700, teamClass: 4, teamRate: 1650);
        await Card(s, cab, 404, 3, 2500);

        async Task<Response.Types.PreLoadCard.Types.LoadPlayer> Pre(int n) => (await s.Send(cab.PreLoad(FakeCard.Make(n)))).PreLoadCard.LoadPlayer;
        Assert.Equal(7u, (await Pre(401)).TopPointRankSolo);
        Assert.Equal(0u, (await Pre(401)).TopPointRankTeam);              // not top class in team: no place
        var both = await Pre(402);
        Assert.Equal((7u, 2u), (both.TopPointRankSolo, both.TopPointRankTeam));
        var lower = await Pre(404);
        Assert.Equal((0u, 0u), (lower.TopPointRankSolo, lower.TopPointRankTeam));   // not top class: no position shown
        // other matchmaker calls (room lookups) share the handler, so look for the position call itself
        Assert.NotEmpty(mm.PositionBodies);
        Assert.All(mm.PositionBodies, b => Assert.Contains("\"key\"", b));
        // the saved card is not changed
        var saved = s.Ctx.Cards.FindByPilot(p401)!.Profile;
        Assert.Equal((0u, 0u), (saved.TopPointRankSolo, saved.TopPointRankTeam));
    }

    [Fact]
    public async Task No_matchmaker_or_no_answer_means_no_position()
    {
        var cab = new FakeCab();
        await using (var s = await TestServer.Start())
        {
            await Card(s, cab, 411, 4, 1800);
            var p = (await s.Send(cab.PreLoad(FakeCard.Make(411)))).PreLoadCard;
            Assert.Equal((0u, 0u), (p.LoadPlayer.TopPointRankSolo, p.LoadPlayer.TopPointRankTeam));
        }
        foreach (var status in new[] { System.Net.HttpStatusCode.NotFound, System.Net.HttpStatusCode.InternalServerError, System.Net.HttpStatusCode.Unauthorized })
        {
            var mm = new FakeMatchmaker(status, "{}");
            await using var s = await TestServer.Start(WithMatchmaker(), tagSecret: "test-secret", matchmaker: mm);
            await Card(s, cab, 412, 4, 1800, teamClass: 4);
            var r = await s.Send(cab.PreLoad(FakeCard.Make(412)));
            Assert.Equal(Error.Success, r.Error);
            Assert.Equal((0u, 0u), (r.PreLoadCard.LoadPlayer.TopPointRankSolo, r.PreLoadCard.LoadPlayer.TopPointRankTeam));
        }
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
