using Exvs2.CardServer.AdminProto.Model;
using Exvs2.CardServer.AdminProto.Service;
using Exvs2.CardServer.AdminProto.Store;

namespace Exvs2.CardServer.AdminProto.Tests;

public class FriendsTests
{
    private static FriendOutcome Do(AdminService svc, int card, FriendOp op, long target, bool deleteTeams = false)
    {
        var p = svc.PreviewFriends(card, new FriendChangeRequest { Op = op, PilotIds = new() { target }, DeleteTagTeams = deleteTeams }, "t");
        var r = svc.Apply(p.PreviewId, "t", card);
        Assert.Equal(p.Outcomes.Single().Outcome, r.Outcomes.Single().Outcome); // the preview predicted the result
        return r.Outcomes.Single().Outcome;
    }

    [Theory]
    [InlineData(FriendOp.Request, Demo.Alpha, FriendOutcome.RefusedSelf)]
    [InlineData(FriendOp.Request, 12L, FriendOutcome.RefusedInvalid)]
    [InlineData(FriendOp.Request, Demo.Bravo, FriendOutcome.AlreadyFriends)]
    [InlineData(FriendOp.Request, Demo.Unknown, FriendOutcome.AlreadyPending)]
    [InlineData(FriendOp.Request, Demo.Delta, FriendOutcome.RefusedYouBlocked)]
    [InlineData(FriendOp.Request, 400000001L, FriendOutcome.Sent)]
    [InlineData(FriendOp.Accept, Demo.Charlie, FriendOutcome.Accepted)]
    [InlineData(FriendOp.Accept, Demo.Bravo, FriendOutcome.NotFound)]
    [InlineData(FriendOp.Decline, Demo.Charlie, FriendOutcome.Removed)]
    [InlineData(FriendOp.Decline, Demo.Unknown, FriendOutcome.Removed)]
    [InlineData(FriendOp.Remove, Demo.Bravo, FriendOutcome.Removed)]
    [InlineData(FriendOp.Remove, Demo.Charlie, FriendOutcome.NotFound)]
    [InlineData(FriendOp.Block, Demo.Delta, FriendOutcome.AlreadyBlocked)]
    [InlineData(FriendOp.Block, Demo.Bravo, FriendOutcome.Blocked)]
    [InlineData(FriendOp.Unblock, Demo.Delta, FriendOutcome.Unblocked)]
    [InlineData(FriendOp.Unblock, Demo.Bravo, FriendOutcome.NotFound)]
    public void Outcomes_for_alpha(FriendOp op, long target, FriendOutcome expected)
    {
        var (svc, _, _) = Demo.Create();
        Assert.Equal(expected, Do(svc, 1, op, target));
    }

    [Fact]
    public void Blocked_player_cannot_request()
    {
        var (svc, _, _) = Demo.Create();
        Assert.Equal(FriendOutcome.RefusedBlocked, Do(svc, 4, FriendOp.Request, Demo.Alpha)); // ALPHA blocked DELTA
    }

    [Fact]
    public void Requesting_someone_who_asked_you_makes_friends_and_a_local_tag_team()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Request, PilotIds = new() { Demo.Charlie } }, "t");
        var o = p.Outcomes.Single();
        Assert.Equal((FriendOutcome.BecameFriends, true), (o.Outcome, o.TagTeamCreated));
        Assert.Contains(p.Warnings, w => w.Contains("next card insert"));
        Assert.Equal(new[] { 1, 3 }, p.CardIds);
        svc.Apply(p.PreviewId, "t", 1);
        Assert.True(store.Graph.AreFriends(Demo.Alpha, Demo.Charlie));
        Assert.Contains(store.Teams, t => t.Has(Demo.Alpha) && t.Has(Demo.Charlie));
    }

    [Fact]
    public void Block_removes_friendship_and_requests_but_keeps_teams_unless_asked()
    {
        var (svc, store, _) = Demo.Create();
        Do(svc, 1, FriendOp.Block, Demo.Bravo);
        Assert.False(store.Graph.AreFriends(Demo.Alpha, Demo.Bravo));
        Assert.Contains(store.Teams, t => t.Has(Demo.Alpha) && t.Has(Demo.Bravo));
        Do(svc, 1, FriendOp.Block, Demo.Charlie);
        Assert.False(store.Graph.Requests.ContainsKey((Demo.Charlie, Demo.Alpha)));
    }

    [Fact]
    public void Remove_with_delete_tag_teams()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Remove, PilotIds = new() { Demo.Bravo }, DeleteTagTeams = true }, "t");
        Assert.Equal(1, p.Outcomes.Single().TagTeamsDeleted);
        Assert.Contains(p.Changes, c => c.Path == "teams[1]" && c.After is null);
        svc.Apply(p.PreviewId, "t", 1);
        Assert.DoesNotContain(store.Teams, t => t.Has(Demo.Alpha) && t.Has(Demo.Bravo));
    }

    [Fact]
    public void Friends_do_not_need_the_card_idle_but_team_side_effects_do()
    {
        var (svc, _, _) = Demo.Create();
        svc.SetInUse(1, true);
        Assert.Equal(FriendOutcome.Unblocked, Do(svc, 1, FriendOp.Unblock, Demo.Delta));
        var p = svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Accept, PilotIds = new() { Demo.Charlie } }, "t");
        Assert.Equal("cardInUse", p.BlockedReason);
        Assert.Equal(423, Demo.Throws(() => svc.Apply(p.PreviewId, "t", 1)).Status);
    }

    [Fact]
    public void Bulk_actions_report_each_target()
    {
        var (svc, _, _) = Demo.Create();
        var p = svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Remove, PilotIds = new() { Demo.Bravo, Demo.Remote, Demo.Charlie, Demo.Bravo } }, "t");
        Assert.Equal(3, p.Outcomes.Count); // duplicates dropped
        Assert.Equal("Friends: remove, done for 2 of 3", p.Summary);
    }

    [Fact]
    public void Limits_and_disabled()
    {
        var (svc, store, _) = Demo.Create();
        store.MaxFriends = 2;
        Assert.Equal(FriendOutcome.RefusedLimit, Do(svc, 1, FriendOp.Accept, Demo.Charlie));
        store.FriendsEnabled = false;
        Assert.Equal(FriendOutcome.Disabled, Do(svc, 1, FriendOp.Request, 400000001));
    }

    [Fact]
    public void Too_many_or_no_targets_is_400()
    {
        var (svc, _, _) = Demo.Create();
        Assert.Equal(400, Demo.Throws(() => svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Block }, "t")).Status);
        var many = Enumerable.Range(0, 51).Select(i => 400000000L + i).ToList();
        Assert.Equal(400, Demo.Throws(() => svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Block, PilotIds = many }, "t")).Status);
    }

    [Fact]
    public void Lists_with_filter_search_sort_and_paging()
    {
        var (svc, _, _) = Demo.Create();
        var friends = svc.GetFriends(1, new FriendQuery());
        Assert.Equal(Demo.Alpha, friends.Self.PilotId);
        Assert.Equal(2, friends.Total);
        var bravo = friends.Items.Single(i => i.PilotId == Demo.Bravo);
        Assert.NotNull(bravo.LastPlayed);
        Assert.Equal(new[] { 1 }, bravo.TeamIds);

        Assert.Equal(new[] { Demo.Remote, Demo.Bravo }, svc.GetFriends(1, new FriendQuery(Sort: "added", Order: "desc")).Items.Select(i => i.PilotId));
        Assert.Equal(new[] { Demo.Bravo, Demo.Remote }, svc.GetFriends(1, new FriendQuery(Sort: "name", Order: "asc")).Items.Select(i => i.PilotId));
        Assert.Equal(Demo.Bravo, svc.GetFriends(1, new FriendQuery(Sort: "lastPlayed", Order: "desc")).Items[0].PilotId);
        Assert.Single(svc.GetFriends(1, new FriendQuery(Search: "rem")).Items);
        var page2 = svc.GetFriends(1, new FriendQuery(Page: 2, PageSize: 1));
        Assert.Equal((2, 1, 2), (page2.Page, page2.Items.Count, page2.Total));

        var incoming = svc.GetFriends(1, new FriendQuery(List: "requests", Direction: "incoming")).Items.Single();
        Assert.Equal((Demo.Charlie, "incoming"), (incoming.PilotId, incoming.Direction));
        var outgoing = svc.GetFriends(1, new FriendQuery(List: "requests", Direction: "outgoing")).Items.Single();
        Assert.Null(outgoing.Name); // a pilot this server hasn't seen
        Assert.Equal(Demo.Delta, svc.GetFriends(1, new FriendQuery(List: "blocked")).Items.Single().PilotId);
        Assert.Equal(400, Demo.Throws(() => svc.GetFriends(1, new FriendQuery(List: "enemies"))).Status);
    }

    [Fact]
    public void Preview_runs_on_a_copy()
    {
        var (svc, store, _) = Demo.Create();
        svc.PreviewFriends(1, new FriendChangeRequest { Op = FriendOp.Block, PilotIds = new() { Demo.Bravo }, DeleteTagTeams = true }, "t");
        Assert.True(store.Graph.AreFriends(Demo.Alpha, Demo.Bravo));
        Assert.Equal(2, store.Teams.Count);
    }

    [Fact]
    public void Pilot_id_validity() =>
        Assert.True(AdminStore.IsValidPilotId(Demo.Alpha) && !AdminStore.IsValidPilotId(99) && !AdminStore.IsValidPilotId(1_000_000_000));
}
