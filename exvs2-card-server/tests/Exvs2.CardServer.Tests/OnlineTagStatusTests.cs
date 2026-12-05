using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23] With tag_status 0 the game hides every tag team and greys out オンラインタッグ on TEAM SELECT
/// (all 4 cabs, 21:18 PT; Server-Infinite b368843 on 2026-11-15). Teams must reach the cab with tag_status 1.</summary>
public class OnlineTagStatusTests
{
    [Fact]
    public async Task Card_load_lists_teams_stored_with_status_0_and_leaves_the_card_as_stored()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(7));
        var id = s.Ctx.Cards.FindByPilot(pilot)!.CardId;
        s.Ctx.Cards.Update(id, c =>
        {
            var mu = c.LoadCard.MobileUserGroup ??= new();
            mu.TagTeams.Add(new TagTeamGroup { Id = TagTeamIds.Base + 1, Name = "Old", PartnerId = 2_000_000_001, TagStatus = 0 });
            mu.TagTeams.Add(new TagTeamGroup { Id = 5, Name = "Imported", PartnerId = 2_000_000_002, TagStatus = 1 });
            return true;
        });

        var load = await s.Send(cab.Load(session, pilot));
        Assert.Equal(Error.Success, load.Error);
        Assert.Equal(2, load.LoadCard.MobileUserGroup.TagTeams.Count);
        Assert.All(load.LoadCard.MobileUserGroup.TagTeams, t => Assert.Equal(TagTeamIds.ListedStatus, t.TagStatus));
        // response only: the stored card is not rewritten by a cab read
        Assert.Contains(s.Ctx.Cards.FindById(id)!.LoadCard.MobileUserGroup.TagTeams, t => t.TagStatus == 0);
    }

    [Fact]
    public void Apply_creates_listed_teams_and_upgrades_old_ones()
    {
        var card = new CardRecord { Uid = "synthetic", Key = new byte[16], PilotId = 1 };
        var inv = new TagInvite("ABCDEFGH", 1, "one", 2, "two", null, "New");
        Assert.True(ClientTeams.Apply(card, new[] { inv }));
        var team = Assert.Single(card.LoadCard.MobileUserGroup.TagTeams);
        Assert.Equal(1u, team.TagStatus);
        Assert.False(ClientTeams.Apply(card, new[] { inv }));          // nothing left to change

        team.TagStatus = 0;                                              // a team saved by an older Client
        Assert.True(ClientTeams.Apply(card, new[] { inv }, prune: false)); // marked changed so the save persists it
        Assert.Equal(1u, Assert.Single(card.LoadCard.MobileUserGroup.TagTeams).TagStatus);
    }

    [Fact]
    public void MarkListed_counts_only_teams_at_0()
    {
        var teams = new[] { new TagTeamGroup { TagStatus = 0 }, new TagTeamGroup { TagStatus = 1 }, new TagTeamGroup { TagStatus = 3 } };
        Assert.Equal(1, TagTeamIds.MarkListed(teams));
        Assert.Equal(new uint[] { 1, 1, 3 }, teams.Select(t => t.TagStatus));
    }
}
