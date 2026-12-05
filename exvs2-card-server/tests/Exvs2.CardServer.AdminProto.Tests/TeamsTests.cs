using System.Text.Json;
using Exvs2.CardServer.AdminProto.Json;
using Exvs2.CardServer.AdminProto.Service;

namespace Exvs2.CardServer.AdminProto.Tests;

public class TeamsTests
{
    private static TeamChangeRequest Create(long user, string code) => new() { Op = "create", PartnerUserId = user, InvitationCode = code };

    [Fact]
    public void Lists_teams_with_partner_details()
    {
        var (svc, _, _) = Demo.Create();
        var t = svc.GetTeams(1);
        Assert.Equal(2, t.Teams.Count);
        Assert.Equal(2, t.OnlineCount);
        Assert.Equal(5, t.OnlineLimit);
        var local = t.Teams.Single(x => x.Partner.PilotId == Demo.Bravo);
        Assert.Equal(("AB TEAM", "BRAVO", 17, false), (local.DisplayName, local.Partner.Name, local.Partner.Level, local.Partner.OnOtherServer));
        var remote = t.Teams.Single(x => x.Partner.PilotId == Demo.Remote);
        Assert.True(remote.Partner.OnOtherServer);
        Assert.Null(remote.Partner.Level);
        Assert.StartsWith("Team #", remote.DisplayName);
        // The team view never carries the invitation code.
        Assert.DoesNotContain("FAKEINVITE", JsonSerializer.Serialize(t, AdminJson.Options));
    }

    [Fact]
    public void Create_with_the_right_code_adds_a_team_for_both_cards()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewTeam(1, Create(5003, "FAKEINVITE3"), "t");
        Assert.Equal(new[] { 1, 3 }, p.CardIds);
        Assert.Contains(p.Changes, c => c.After == "(redacted)");
        Assert.DoesNotContain("FAKEINVITE3", JsonSerializer.Serialize(p, AdminJson.Options));
        var r = svc.Apply(p.PreviewId, "t", 1);
        Assert.Equal(2, r.Revisions["1"]);
        Assert.Equal(2, r.Revisions["3"]);
        Assert.Contains(svc.GetTeams(3).Teams, x => x.Partner.PilotId == Demo.Alpha);
        Assert.DoesNotContain("FAKEINVITE3", JsonSerializer.Serialize(svc.Audit.Query(null, 50), AdminJson.Options));
    }

    [Theory]
    [InlineData(5003L, "WRONG", "partner_not_found_or_wrong_code")]
    [InlineData(5999L, "FAKEINVITE3", "partner_not_found_or_wrong_code")]
    [InlineData(5001L, "FAKEINVITE1", "partner_is_self")]
    [InlineData(0L, "X", "partner_required")]
    [InlineData(5003L, " ", "invitation_required")]
    [InlineData(5002L, "FAKEINVITE2", "already_teamed")]
    public void Create_errors(long user, string code, string error)
    {
        var (svc, _, _) = Demo.Create();
        var ex = Demo.Throws(() => svc.PreviewTeam(1, Create(user, code), "t"));
        Assert.Equal((422, error), (ex.Status, ex.Code));
    }

    [Fact]
    public void New_team_starts_local_when_the_online_limit_is_reached()
    {
        var (svc, store, _) = Demo.Create();
        store.MaxOnlineTeams = 2;
        var p = svc.PreviewTeam(1, Create(5003, "FAKEINVITE3"), "t");
        Assert.Contains(p.Changes, c => c.Path.EndsWith(".online") && c.After == "false");
        Assert.NotEmpty(p.Warnings);
    }

    [Fact]
    public void Update_name_and_look()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewTeam(1, new TeamChangeRequest { Op = "update", TeamId = 1, Patch = new TeamPatch { Name = "NEW NAME", EmblemId = 7 } }, "t");
        Assert.Equal(2, p.Changes.Count);
        svc.Apply(p.PreviewId, "t", 1);
        var t = store.Teams.Single(x => x.TeamId == 1);
        Assert.Equal(("NEW NAME", 7u), (t.Name, t.EmblemId));
    }

    [Fact]
    public void Update_rejects_a_long_name_and_the_sixth_online_team()
    {
        var (svc, store, _) = Demo.Create();
        Assert.Equal(422, Demo.Throws(() => svc.PreviewTeam(1, new TeamChangeRequest { Op = "update", TeamId = 1, Patch = new TeamPatch { Name = "THIRTEENCHARS" } }, "t")).Status);
        store.Teams.Single(x => x.TeamId == 1).Online = false;
        store.MaxOnlineTeams = 1;
        Assert.Equal("online_limit", Demo.Throws(() => svc.PreviewTeam(1, new TeamChangeRequest { Op = "update", TeamId = 1, Patch = new TeamPatch { Online = true } }, "t")).Code);
    }

    [Fact]
    public void Someone_elses_team_is_not_found()
    {
        var (svc, _, _) = Demo.Create();
        Assert.Equal("team_not_found", Demo.Throws(() => svc.PreviewTeam(3, new TeamChangeRequest { Op = "delete", TeamId = 1 }, "t")).Code);
    }

    [Fact]
    public void Delete_needs_both_local_cards_idle()
    {
        var (svc, store, _) = Demo.Create();
        svc.SetInUse(2, true); // the partner is in a cab
        var p = svc.PreviewTeam(1, new TeamChangeRequest { Op = "delete", TeamId = 1 }, "t");
        Assert.Equal("cardInUse", p.BlockedReason);
        Assert.Equal(423, Demo.Throws(() => svc.Apply(p.PreviewId, "t", 1)).Status);
        svc.SetInUse(2, false);
        var q = svc.PreviewTeam(1, new TeamChangeRequest { Op = "delete", TeamId = 1 }, "t");
        svc.Apply(q.PreviewId, "t", 1);
        Assert.DoesNotContain(store.Teams, x => x.TeamId == 1);
    }

    [Fact]
    public void Bad_op_is_400()
    {
        var (svc, _, _) = Demo.Create();
        Assert.Equal(400, Demo.Throws(() => svc.PreviewTeam(1, new TeamChangeRequest { Op = "merge" }, "t")).Status);
    }
}
