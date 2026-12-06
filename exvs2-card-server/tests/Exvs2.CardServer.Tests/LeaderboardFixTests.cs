using System.Net;
using System.Text;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-24 leaderboard-fix] Live on the PC: every card stayed at level 1 / exp 10 after 70+ online matches (the
/// level board tied everyone at rank 1), and the matchmaker refused every snapshot with 403 server-id-mismatch while the page only
/// said "No rows yet.".
/// </summary>
public class LeaderboardFixTests
{
    private static Request.Types.SaveVsmOnResult Online(uint before, uint after, uint exp)
    {
        var save = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult { PilotId = 2_131_559_272u });
        save.Result.LevelId = before;
        save.Result.PlayerLevelId = after;
        save.Result.LevelExp = exp;
        save.Result.OnlineMatchingMode = OnlineMatchingMode.OmmClass;
        return save;
    }

    private static CardRecord NewCard(uint level = 1, uint exp = 0)
    {
        var c = new CardRecord { Uid = "u1", Key = new byte[32], PilotId = 2_131_559_272u, Name = "Amuro" };
        c.Profile.PlayerLevelId = level;
        c.Profile.PlayerExp = exp;
        return c;
    }

    [Fact]
    public void Level_exp_is_added_per_match_like_the_old_server()
    {
        // what the PC's cabs send after every online match: level_id 1, player_level_id 1, level_exp 10
        var card = NewCard();
        for (var i = 0; i < 3; i++) Assert.True(ResultApplier.ApplyOnline(card, Online(1, 1, 10), DateTimeOffset.UtcNow));
        Assert.Equal(1u, card.Profile.PlayerLevelId);
        Assert.Equal(30u, card.Profile.PlayerExp);
    }

    [Fact]
    public void A_level_up_takes_the_new_level_with_exp_zero()
    {
        var card = NewCard(level: 4, exp: 380);
        ResultApplier.ApplyOnline(card, Online(4, 5, 10), DateTimeOffset.UtcNow);
        Assert.Equal((5u, 0u), (card.Profile.PlayerLevelId, card.Profile.PlayerExp));
        ResultApplier.ApplyOnline(card, Online(5, 5, 10), DateTimeOffset.UtcNow);
        Assert.Equal((5u, 10u), (card.Profile.PlayerLevelId, card.Profile.PlayerExp));
    }

    [Fact]
    public void A_result_behind_the_card_changes_nothing()
    {
        var card = NewCard(level: 7, exp: 345);   // imported from the old server
        ResultApplier.ApplyOnline(card, Online(3, 3, 10), DateTimeOffset.UtcNow);
        Assert.Equal((7u, 345u), (card.Profile.PlayerLevelId, card.Profile.PlayerExp));
        ResultApplier.ApplyOnline(card, Online(7, 7, 10), DateTimeOffset.UtcNow);
        Assert.Equal((7u, 355u), (card.Profile.PlayerLevelId, card.Profile.PlayerExp));
    }

    [Fact]
    public void A_result_without_level_id_keeps_the_raise_only_rule()
    {
        var card = NewCard();
        ResultApplier.ApplyOnline(card, Online(0, 8, 250), DateTimeOffset.UtcNow);
        Assert.Equal((8u, 250u), (card.Profile.PlayerLevelId, card.Profile.PlayerExp));
        ResultApplier.ApplyOnline(card, Online(0, 3, 1), DateTimeOffset.UtcNow);
        Assert.Equal((8u, 250u), (card.Profile.PlayerLevelId, card.Profile.PlayerExp));
    }

    private sealed class Refuse(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static CardRecord Ranked()
    {
        var key = new byte[32]; key[0] = 9;
        var c = new CardRecord { Uid = "u9", Key = key, PilotId = 2_133_680_843u, Name = "server" };
        c.Profile.ClassSoloWin = 9; c.Profile.ClassIdSolo = 1; c.Profile.RateSolo = 1500;
        c.User.OpenPlayerLevel = true;
        return c;
    }

    [Fact]
    public async Task A_refused_snapshot_is_kept_for_the_leaderboards_page()
    {
        // A matchmaker 0.7.0+b567afe answers a Client key (server id 0) like this
        var mm = new Refuse(HttpStatusCode.Forbidden,
            "{\"ok\":false,\"error\":\"server-id-mismatch\",\"message\":\"This card server's key was registered for another server id.\"}");
        var cfg = new MatchmakingConfig { TagUrl = "http://mm.example.test:28090/tag", SubmitLeaderboard = true, SubmitAfterResultSeconds = 1, SubmitMinMatches = 1 };
        var now = DateTimeOffset.UtcNow;
        await using var s = new LeaderboardSnapshotSubmitter(() => cfg, _ => "tk1.fix-test-key-not-real", () => new[] { Ranked() }, mm) { Now = () => now };
        Assert.Null(s.Last);
        Assert.False(await s.SendNowAsync());
        var last = Assert.IsType<LeaderboardSnapshotSubmitter.SnapshotStatus>(s.Last);
        Assert.False(last.Ok);
        Assert.Equal(403, last.Status);
        Assert.Equal("server-id-mismatch", last.Error);
        Assert.Equal(1, last.Cards);
    }

    [Fact]
    public async Task A_shared_secret_is_reported_too()
    {
        var mm = new Refuse(HttpStatusCode.OK, "{}");
        var cfg = new MatchmakingConfig { TagUrl = "http://mm.example.test:28090/tag", SubmitLeaderboard = true, SubmitMinMatches = 1 };
        await using var s = new LeaderboardSnapshotSubmitter(() => cfg, _ => "shared-secret-not-real", () => new[] { Ranked() }, mm);
        Assert.False(await s.SendNowAsync());
        Assert.Equal("shared-secret", s.Last?.Error);
        Assert.Equal(0, mm.Calls);
    }

    [Fact]
    public async Task Start_sends_a_first_snapshot_without_waiting_for_a_match()
    {
        var mm = new Refuse(HttpStatusCode.OK, "{\"ok\":true,\"accepted\":1}");
        var cfg = new MatchmakingConfig { TagUrl = "http://mm.example.test:28090/tag", SubmitLeaderboard = true, SubmitMinMatches = 1 };
        var now = DateTimeOffset.UtcNow;
        await using var s = new LeaderboardSnapshotSubmitter(() => cfg, _ => "tk1.fix-test-key-not-real", () => new[] { Ranked() }, mm) { Now = () => now };
        s.Start();
        Assert.False(await s.SendDueAsync());
        now += LeaderboardSnapshotSubmitter.StartupDelay + TimeSpan.FromSeconds(1);
        Assert.True(await s.SendDueAsync());
        Assert.True(s.Last?.Ok);
        Assert.False(await s.SendDueAsync());   // once, not every tick
    }

    [Theory]
    [InlineData("{\"ok\":false,\"error\":\"server-id-has-key\",\"message\":\"Use that key.\"}", "server-id-has-key", "Use that key.")]
    [InlineData("{\"ok\":false,\"error\":\"snapshot is not valid JSON.\"}", "snapshot is not valid JSON.", "snapshot is not valid JSON.")]
    [InlineData("", null, null)]
    public void ErrorOf_reads_the_matchmaker_reply(string body, string? error, string? message)
    {
        var (e, m) = LeaderboardSnapshotSubmitter.ErrorOf(body);
        Assert.Equal(error, e);
        Assert.Equal(message, m);
    }
}
