using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Friends and tag teams on My card (owner only); the results-screen friend / NG request. Synthetic cards only.</summary>
public class FriendsTeamsWebTests
{
    private static Task<TestServer> Start(FakeMatchmaker mm)
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.Label = "test-mm";
        cfg.Matchmaking.TagUrl = "http://matchmaker.invalid/tag";
        return TestServer.Start(cfg, tagSecret: FakeMatchmaker.Secret, matchmaker: mm);
    }
    private static OwnerSession Session(long cardId) => new() { Id = "test", CardId = cardId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };

    private static async Task<(TestServer S, long A, long B, uint PA, uint PB)> Two(FakeMatchmaker? mm, string? dir = null)
    {
        var s = mm is null ? await TestServer.Start() : await Start(mm);
        var (_, pa) = await new FakeCab().Login(s, FakeCard.Make(41));
        var (_, pb) = await new FakeCab("PCB000000002").Login(s, FakeCard.Make(42));
        long a = s.Ctx.Cards.FindByPilot(pa)!.CardId, b = s.Ctx.Cards.FindByPilot(pb)!.CardId;
        s.Ctx.Cards.EndSessions(a); s.Ctx.Cards.EndSessions(b);   // cards out of the cab
        return (s, a, b, pa, pb);
    }
    private static string J(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Request_accept_block_and_unblock_keep_the_card_NG_list_in_step()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);

        Assert.Contains("\"result\":\"Sent\"", J(await f.Request(Session(a), pb.ToString(), default)));
        Assert.Contains("\"kind\":\"incoming\"", J(await f.List(Session(b), "incoming", null, 1, default)));
        await f.Act(Session(b), "accept", new() { pa }, false, default);
        Assert.Contains(mm.FriendPairs, x => x == (pa, pb));
        Assert.Contains($"\"pilotId\":{pb}", J(await f.List(Session(a), "friends", null, 1, default)));

        await f.Act(Session(a), "block", new() { pb }, false, default);
        Assert.Equal(new uint[] { pb }, CardNgList.Get(s.Ctx.Cards.FindById(a)!));
        Assert.Empty(mm.FriendPairs);
        await f.Act(Session(a), "unblock", new() { pb }, false, default);
        Assert.Empty(CardNgList.Get(s.Ctx.Cards.FindById(a)!));

        // a block made elsewhere (another Client) arrives on the card when the page is opened
        mm.Blocked.Add((pa, 777));
        await f.List(Session(a), "friends", null, 1, default);
        Assert.Equal(new uint[] { 777 }, CardNgList.Get(s.Ctx.Cards.FindById(a)!));

        var self = await Assert.ThrowsAsync<ApiException>(() => f.Request(Session(a), pa.ToString(), default));
        Assert.Equal(400, self.Status);
        var bad = await Assert.ThrowsAsync<ApiException>(() => f.Act(Session(a), "nuke", new() { pb }, false, default));
        Assert.Equal(400, bad.Status);
    }

    [Fact]
    public async Task Results_screen_NG_goes_on_the_card_at_once_and_friend_request_reaches_the_registry()
    {
        var mm = new FakeMatchmaker();
        var (s, a, _, pa, pb) = await Two(mm);
        await using var _ = s;
        var req = new Request { Type = MethodType.MthdRegisterOption, RequestId = "9", RegisterOption = new Request.Types.RegisterOption { MobileUserId = pa, FriendPilotId = pb } };
        await s.Send(req);
        await s.Ctx.Game.LastFriendCall;
        Assert.Contains(mm.Pending, x => x == (pa, pb));

        var ng = new Request { Type = MethodType.MthdRegisterOption, RequestId = "10", RegisterOption = new Request.Types.RegisterOption { MobileUserId = pa, NgPilotId = 4242 } };
        await s.Send(ng);
        Assert.Equal(new uint[] { 4242 }, CardNgList.Get(s.Ctx.Cards.FindById(a)!));
        await s.Ctx.Game.LastFriendCall;
        Assert.Contains(mm.Blocked, x => x == (pa, 4242u));
    }

    [Fact]
    public async Task Invite_join_rename_and_disband_through_the_matchmaker_sync_both_cards()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        var editor = new ClientCardEditor.CardEditor(s.Ctx.Cards, Path.Combine(s.Dir, "bk"));
        var t = new ClientTeams.Teams(s.Ctx.Cards, editor, () => (((LiveMatchmaking)s.Ctx.Rooms).Invites!, "matchmaker"));

        var inv = J(await t.Invite(Session(a), default));
        var code = JsonDocument.Parse(inv).RootElement.GetProperty("code").GetString()!;
        await t.Join(Session(b), code.ToLowerInvariant(), default);
        var id = TagTeamIds.For(code);
        var ta = s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == id);
        var tb = s.Ctx.Cards.FindById(b)!.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == id);   // same PC: partner synced too
        Assert.Equal((pb, pa), (ta.PartnerId, tb.PartnerId));

        await t.Rename(Session(b), code, "Night Owls", default);
        await t.Sync(Session(a), default);
        Assert.Equal("Night Owls", s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == id).Name);

        // an imported team stays when invitation teams change
        s.Ctx.Cards.Update(a, x => { x.LoadCard.MobileUserGroup.TagTeams.Add(new TagTeamGroup { Id = 12, Name = "Old", PartnerId = 5 }); return true; });
        await t.Delete(Session(a), code, default);
        var left = s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams;
        Assert.Equal(new uint[] { 12 }, left.Select(x => x.Id));
        Assert.DoesNotContain(s.Ctx.Cards.FindById(b)!.LoadCard.MobileUserGroup.TagTeams, x => x.Id == id);

        var own = await Assert.ThrowsAsync<ApiException>(async () => { var c2 = JsonDocument.Parse(J(await t.Invite(Session(a), default))).RootElement.GetProperty("code").GetString(); await t.Join(Session(a), c2, default); });
        Assert.Equal(400, own.Status);
    }

    [Fact]
    public async Task A_partner_sync_never_drops_the_cards_other_teams()
    {
        // 2026-11-23: "server" had teams with three partners on the same PC. Each partner's page sync rewrote server's
        // card from that partner's list only, so server kept just the last partner's team and the game showed its
        // default team name when server paired with another partner.
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        var (_, pc) = await new FakeCab("PCB000000003").Login(s, FakeCard.Make(43));
        var (_, pd) = await new FakeCab("PCB000000004").Login(s, FakeCard.Make(44));
        long c = s.Ctx.Cards.FindByPilot(pc)!.CardId, d = s.Ctx.Cards.FindByPilot(pd)!.CardId;
        s.Ctx.Cards.EndSessions(c); s.Ctx.Cards.EndSessions(d);
        var editor = new ClientCardEditor.CardEditor(s.Ctx.Cards, Path.Combine(s.Dir, "bk"));
        var t = new ClientTeams.Teams(s.Ctx.Cards, editor, () => (((LiveMatchmaking)s.Ctx.Rooms).Invites!, "matchmaker"));

        var ids = new List<uint>();
        foreach (var partner in new[] { b, c, d })
        {
            var code = JsonDocument.Parse(J(await t.Invite(Session(a), default))).RootElement.GetProperty("code").GetString()!;
            await t.Join(Session(partner), code, default);
            await t.Rename(Session(partner), code, $"Team {partner}", default);
            ids.Add(TagTeamIds.For(code));
        }
        // every partner opens their page (the last one used to win)
        foreach (var partner in new[] { d, b, c })
            await t.Sync(Session(partner), default);

        var teams = s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams;
        Assert.Equal(ids.OrderBy(x => x), teams.Select(x => x.Id).OrderBy(x => x));
        Assert.Equal(new[] { pb, pc, pd }.OrderBy(x => x), teams.Select(x => x.PartnerId).OrderBy(x => x));
        Assert.Contains(teams, x => x.Name == $"Team {c}");
        // each partner still has exactly its one team with A
        foreach (var partner in new[] { b, c, d })
            Assert.Single(s.Ctx.Cards.FindById(partner)!.LoadCard.MobileUserGroup.TagTeams, x => x.PartnerId == pa);

        // a disband by one partner still removes only that team from A's card
        var gone = ids[1];
        var codeC = JsonDocument.Parse(J(await t.Sync(Session(c), default))).RootElement.GetProperty("invites").EnumerateArray()
            .First(i => i.GetProperty("teamId").GetUInt32() == gone).GetProperty("code").GetString();
        await t.Delete(Session(c), codeC, default);
        teams = s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams;
        Assert.DoesNotContain(teams, x => x.Id == gone);
        Assert.Equal(2, teams.Count(x => x.Id >= TagTeamIds.Base));
    }

    [Fact]
    public void Apply_without_prune_only_adds_or_updates()
    {
        var card = new CardRecord { Uid = "synthetic", Key = new byte[16], PilotId = 1 };
        card.LoadCard.MobileUserGroup = new();
        card.LoadCard.MobileUserGroup.TagTeams.Add(new TagTeamGroup { Id = TagTeamIds.Base + 5, Name = "Keep", PartnerId = 9 });
        var inv = new TagInvite("ABCDEFGH", 1, "one", 2, "two", null, "New");
        Assert.True(ClientTeams.Apply(card, new[] { inv }, prune: false));
        Assert.Equal(2, card.LoadCard.MobileUserGroup.TagTeams.Count);
        Assert.True(ClientTeams.Apply(card, new[] { inv }));          // the owner's full list still prunes
        Assert.Single(card.LoadCard.MobileUserGroup.TagTeams);
    }

    [Fact]
    public async Task Local_invites_work_without_a_matchmaker_and_writes_wait_while_in_a_cab()
    {
        var (s, a, b, pa, pb) = await Two(null);
        await using var _ = s;
        var store = new LocalTagInvites(Path.Combine(s.Dir, "tag-invites.json"));
        var editor = new ClientCardEditor.CardEditor(s.Ctx.Cards, Path.Combine(s.Dir, "bk"));
        var t = new ClientTeams.Teams(s.Ctx.Cards, editor, () => (store, "local"));
        var code = JsonDocument.Parse(J(await t.Invite(Session(a), default))).RootElement.GetProperty("code").GetString()!;

        s.Ctx.Cards.OpenSession(b, null, "CAB", TimeSpan.FromMinutes(5));
        var busy = await Assert.ThrowsAsync<ApiException>(() => t.Join(Session(b), code, default));
        Assert.Equal(409, busy.Status);
        s.Ctx.Cards.EndSessions(b);
        dynamic r = await t.Join(Session(b), code, default);
        Assert.True((bool)r.synced);
        Assert.Single(s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams, x => x.PartnerId == pb);

        // friends' "also delete tag teams"
        Assert.True(ClientTeams.DropPartners(s.Ctx.Cards.FindById(a)!, new() { pb }));
    }

    [Fact]
    public async Task Card_page_scripts_have_friends_and_teams_and_operator_gets_403()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        Assert.Contains("/api/card/friends", js);
        Assert.Contains("/api/card/teams", js);
        foreach (var path in new[] { "api/card/friends", "api/card/teams" })
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await c.Http.GetAsync(path)).StatusCode);

        var page = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("friends.html")!);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await c.Http.GetAsync("friends")).StatusCode);
        Assert.Contains("id=\"friends-root\"", page);
        Assert.Contains("/social.js", page);
        Assert.Contains("data-page=\"friends\"", page);
        Assert.Contains("location.replace(\"/friends\"", js);
        Assert.Contains("dataset.page !== \"friends\"", js);
        var app = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("[\"/friends\", \"Friends\", false, ", app);
        Assert.Contains("[\"/friends#teams\", \"Teams\", false, ", app);
        var card = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!);
        Assert.DoesNotContain("href=\"/friends\">Friends and Teams", card);   // [2026-11-22] nav only
        Assert.DoesNotContain("id=\"friends-host\"", card);
        Assert.Contains("Pilot \" + x.pilotId", js);
        Assert.DoesNotContain("Unknown name", js);
    }

    [Fact]
    public async Task Outgoing_request_to_a_local_card_shows_that_card_name_and_reports_it()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        s.Ctx.Cards.Update(a, x => { x.User.PlayerName = "Kamille"; x.Name = "Kamille"; return true; });
        s.Ctx.Cards.Update(b, x => { x.User.PlayerName = "server"; x.Name = "server"; return true; });
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);

        Assert.Contains("\"result\":\"Sent\"", J(await f.Request(Session(a), pb.ToString(), default)));
        Assert.Equal("server", mm.Names[pb]);
        var json = J(await f.List(Session(a), "outgoing", null, 1, default));
        Assert.Contains("\"name\":\"server\"", json);
        Assert.Contains("\"pilotId\":" + pb, json);
        Assert.Contains(mm.Calls, x => x.EndsWith("/tag/names"));
        Assert.Equal("Kamille", mm.Names[pa]);
    }

    [Fact]
    public async Task Missing_remote_name_falls_back_to_Pilot_id()
    {
        var mm = new FakeMatchmaker();
        var (s, a, _, pa, _) = await Two(mm);
        await using var _ = s;
        const uint remote = 4242424242;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        await f.Request(Session(a), remote.ToString(), default);
        Assert.False(mm.Names.ContainsKey(remote));
        var json = J(await f.List(Session(a), "outgoing", null, 1, default));
        Assert.Contains("\"name\":\"Pilot " + remote + "\"", json);
    }

    [Fact]
    public async Task Results_screen_request_reports_a_local_target_name()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        s.Ctx.Cards.Update(b, x => { x.User.PlayerName = "server"; x.Name = "server"; return true; });
        var req = new Request { Type = MethodType.MthdRegisterOption, RequestId = "11", RegisterOption = new Request.Types.RegisterOption { MobileUserId = pa, FriendPilotId = pb } };
        await s.Send(req);
        await s.Ctx.Game.LastFriendCall;
        Assert.Contains(mm.Pending, x => x == (pa, pb));
        Assert.Equal("server", mm.Names[pb]);
    }

    [Fact]
    public async Task List_includes_public_snippet_fields_when_wired()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        await f.Request(Session(a), pb.ToString(), default);
        await f.Act(Session(b), "accept", new() { pa }, false, default);
        f.Snippets = items => items.ToDictionary(e => e.PilotId, e => new FriendSnippets.Public(2202, "Strike", 3, 8, 42, 1, 54.5, 10, 8, 18, 12, "Ace", "local-shared"));
        var json = J(await f.List(Session(a), "friends", null, 1, default));
        Assert.Contains("\"favMsId\":2202", json);
        Assert.Contains("\"favName\":\"Strike\"", json);
        Assert.Contains("\"classId\":3", json);
        Assert.Contains("\"grade\":8", json);
        Assert.Contains("\"level\":42", json);
        Assert.Contains("\"winRate\":54.5", json);
        Assert.Contains("\"matches\":18", json);
        Assert.Contains("\"profileSource\":\"local-shared\"", json);
        Assert.Contains($"\"pilotId\":{pb}", json);
    }

    [Fact]
    public async Task Local_card_snippet_keeps_fav_and_class_when_not_sharing_and_hides_rates()
    {
        var (s, _, b, _, pb) = await Two(null);
        await using var _ = s;
        s.Ctx.Cards.Update(b, c =>
        {
            c.User.FavoriteMobileSuits.Add(new Response.Types.PreLoadCard.Types.MobileUserGroup.Types.FavoriteMSGroup { MstMobileSuitId = 2202 });
            c.User.BadgeId = 12;
            c.User.OpenPlayerLevel = true;
            c.Profile.ClassIdSolo = 3;
            c.Profile.GradeSolo = 8;
            c.Profile.PlayerLevelId = 42;
            return true;
        });
        var card = s.Ctx.Cards.FindById(b)!;
        var profiles = Exvs2.CardServer.Core.Stats.PlayerProfiles.For(s.Ctx.Cards.Database);
        var shared = FriendSnippets.FromLocalCard(card, profiles, true, false, Exvs2.CardServer.Local.Parity.FlairLabels.Empty);
        Assert.NotNull(shared);
        Assert.Equal(2202u, shared!.FavMsId);
        Assert.Equal(3u, shared.ClassId);
        Assert.Equal(8u, shared.Grade);
        Assert.Equal(42u, shared.Level);
        Assert.Equal("local-shared", shared.Source);
        var basic = FriendSnippets.FromLocalCard(card, profiles, false, false, Exvs2.CardServer.Local.Parity.FlairLabels.Empty);
        Assert.NotNull(basic);
        Assert.Equal(2202u, basic!.FavMsId);
        Assert.Equal(3u, basic.ClassId);
        Assert.Null(basic.WinRate);
        Assert.Null(basic.Level);
        Assert.Equal("local-basic", basic.Source);
        Assert.Null(FriendSnippets.FromRoom(null, Exvs2.CardServer.Local.Parity.FlairLabels.Empty));
        var room = FriendSnippets.FromRoom((2202, 4, 2), Exvs2.CardServer.Local.Parity.FlairLabels.Empty);
        Assert.Equal(2202u, room!.FavMsId);
        Assert.Equal(4u, room.ClassId);
        Assert.Null(room.WinRate);
        Assert.Equal("room", room.Source);
    }

    [Fact]
    public void Friends_page_facelift_fixes_unblock_and_drops_old_chrome()
    {
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        var html = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("friends.html")!);
        Assert.Contains("Object.assign({}, x, { kind: tabKind })", js);
        Assert.Contains("if (k === \"blocked\") return [b(\"Unblock\"", js);
        Assert.DoesNotContain("Menu / Friends", js);
        Assert.DoesNotContain("oe-btn pink", js);
        Assert.Contains("class: \"tabs ft-tabs\"", js);
        Assert.Contains("exvs2SuitPics", js);
        Assert.Contains("ft-chip class", js);
        Assert.Contains("Tag team", js);
        Assert.DoesNotContain("ft-chip stat", js);
        Assert.DoesNotContain("statsLine", js);
        Assert.DoesNotContain("Win rate", js);
        Assert.Contains("ft-card", js);
        Assert.Contains("Create a code", js);
        Assert.Contains("Send a friend request", js);
        Assert.Contains("/friends.css", html);
        Assert.NotNull(ClientWeb.Asset("friends.css"));
    }

    [Fact]
    public async Task A_pilot_claimed_by_another_Client_key_is_not_reported_as_the_matchmaker_not_answering()
    {
        var mm = new FakeMatchmaker { PilotClaimed = true };
        var (s, a, _, _, pb) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var r = await f.Request(Session(a), pb.ToString(), default);
        var j = J(r);
        Assert.Contains("\"ok\":false", j);
        Assert.Contains("\"result\":\"PilotClaimed\"", j);
        Assert.Contains("another Client", j);
        Assert.DoesNotContain("didn't answer", j);
        var act = await f.Act(Session(a), "accept", new() { pb }, false, default);
        var aj = J(act);
        Assert.Contains("\"result\":\"PilotClaimed\"", aj);
        Assert.Contains("another Client", aj);
        Assert.DoesNotContain("didn't answer", aj);
    }

    [Theory]
    [InlineData("friends-identity-conflict", 409)]
    [InlineData("friends-identity-diverged", 409)]
    [InlineData("friends-identity-unseeded", 403)]
    [InlineData("friends-proof-required", 403)]
    [InlineData("pilot-proof-mismatch", 403)]
    [InlineData("pilot-claimed", 403)]
    [InlineData("friends-restricted-key-required", 403)]
    [InlineData("friends-tags-local", 409)]
    [InlineData("friends-proof-replayed", 409)]
    [InlineData("friends-identity-limit", 503)]
    [InlineData("friends-proof-limit", 503)]
    [InlineData("friends-card-proof-limit", 503)]
    [InlineData("friends-storage-unavailable", 503)]
    [InlineData("friends-authority-unavailable", 502)]
    [InlineData("friends-authority-timeout", 504)]
    [InlineData("friends-forwarding-loop", 508)]
    [InlineData("friends-authority-auth", 503)]
    [InlineData("friends-authority-busy", 429)]
    [InlineData("friends-authority-required", 503)]
    public async Task Typed_friends_failures_survive_list_request_and_bulk_without_success_or_local_writes(string code, int status)
    {
        var mm = new FakeMatchmaker();
        var (s, a, _, _, pb) = await Two(mm);
        await using var _ = s;
        mm.FriendsErrorCode = code;
        mm.FriendsErrorStatus = (System.Net.HttpStatusCode)status;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        foreach (var call in new Func<Task<object>>[]
        {
            () => f.Request(Session(a), pb.ToString(), default),
            () => f.Act(Session(a), "block", new() { pb }, false, default),
            () => f.List(Session(a), "friends", null, 1, default),
        })
        {
            var error = await Assert.ThrowsAsync<ApiException>(call);
            // the matchmaker's "routing missing" 503 is reported as a bad upstream (502)
            Assert.Equal(code == "friends-authority-required" ? 502 : status, error.Status);
            Assert.Equal(code, error.Code);
            Assert.DoesNotContain("untrusted upstream detail", error.Message);
            Assert.DoesNotContain("didn't answer", error.Message);
            Assert.DoesNotContain("Try again", error.Message);
            if (code is "friends-storage-unavailable" or "friends-authority-unavailable" or "friends-authority-timeout")
                Assert.Contains("Refresh the list before", error.Message);
            if (code == "friends-authority-required")
                Assert.Contains("nothing was changed", error.Message);
            if (code == "friends-identity-unseeded")
            {
                Assert.Contains("cards or Friend IDs", error.Message);
                Assert.DoesNotContain("enroll", error.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("offline", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            if (code == "friends-card-proof-limit")
                Assert.Contains("Wait a few minutes, then refresh", error.Message);
        }
        Assert.Empty(CardNgList.Get(s.Ctx.Cards.FindById(a)!));
        Assert.Empty(mm.Blocked);
        Assert.Empty(mm.Pending);
        Assert.Single(mm.Calls, c => c == "POST /tag/friends/request");
        Assert.Single(mm.Calls, c => c == "POST /tag/friends/block");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Verified_friend_capabilities_are_additive_and_do_not_change_requests(bool shared, bool autoTeam)
    {
        var mm = new FakeMatchmaker
        {
            FriendsCapabilities = new JsonObject
            {
                ["sharedAuthority"] = shared, ["autoCreateTagTeam"] = autoTeam,
                ["deleteTagTeams"] = !shared, ["cardProofRequired"] = shared,
            },
        };
        var (s, a, _, _, pb) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var page = JsonSerializer.SerializeToElement(await f.List(Session(a), "friends", null, 1, default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(page.GetProperty("down").GetBoolean());
        var caps = page.GetProperty("capabilities");
        Assert.Equal(shared, caps.GetProperty("sharedAuthority").GetBoolean());
        Assert.Equal(autoTeam, caps.GetProperty("autoCreateTagTeam").GetBoolean());
        Assert.Contains("\"result\":\"Sent\"", J(await f.Request(Session(a), pb.ToString(), default)));
        Assert.Contains(mm.Bodies, b => b.Contains("\"toPilotId\":" + pb) && b.Contains("\"source\":\"web\""));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("missing-fields")]
    [InlineData("wrong-type")]
    [InlineData("unreachable")]
    public async Task Missing_or_unreachable_capabilities_remain_unknown_without_breaking_legacy_friends(string mode)
    {
        var mm = new FakeMatchmaker
        {
            FriendsCapabilities = mode switch
            {
                "missing-fields" => new JsonObject { ["sharedAuthority"] = true },
                "wrong-type" => new JsonObject
                {
                    ["sharedAuthority"] = "true", ["autoCreateTagTeam"] = false,
                    ["deleteTagTeams"] = false, ["cardProofRequired"] = true,
                },
                _ => null,
            },
            CapabilitiesUnreachable = mode == "unreachable",
        };
        var (s, a, _, _, pb) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var page = JsonSerializer.SerializeToElement(await f.List(Session(a), "friends", null, 1, default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(page.GetProperty("down").GetBoolean());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("capabilities").ValueKind);
        Assert.Contains("\"result\":\"Sent\"", J(await f.Request(Session(a), pb.ToString(), default)));
    }

    private static JsonObject SharedCapabilities() => new()
    {
        ["sharedAuthority"] = true, ["autoCreateTagTeam"] = false,
        ["deleteTagTeams"] = false, ["cardProofRequired"] = true,
    };

    [Theory]
    [InlineData("legacy")]
    [InlineData("feature-off")]
    [InlineData("capabilities-down")]
    public async Task Legacy_and_feature_off_report_names_before_fetching_friends(string mode)
    {
        var mm = new FakeMatchmaker
        {
            FriendsCapabilities = mode == "feature-off" ? new JsonObject
            {
                ["sharedAuthority"] = false, ["autoCreateTagTeam"] = true,
                ["deleteTagTeams"] = true, ["cardProofRequired"] = false,
            } : null,
            CapabilitiesUnreachable = mode == "capabilities-down",
        };
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        s.Ctx.Cards.Update(b, c => { c.User.PlayerName = "Current name"; c.Name = "Current name"; return true; });
        mm.Names[pb] = "Old name";
        mm.BeforeFriendRead = () =>
        {
            Assert.Equal("Current name", mm.Names[pb]);
            return Task.CompletedTask;
        };
        mm.Calls.Clear();
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var result = await f.List(Session(a), "friends", null, 1, default);
        Assert.Contains("\"down\":false", J(result));
        var fetch = mm.Calls.IndexOf($"GET /tag/friends/{pa}");
        Assert.InRange(mm.Calls.IndexOf("POST /tag/names"), 0, fetch - 1);
        Assert.DoesNotContain("POST /tag/names", mm.Calls.Skip(fetch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unknown_or_feature_off_sharing_never_exposes_cached_pages(bool featureOff)
    {
        var mm = new FakeMatchmaker
        {
            FriendsCapabilities = featureOff ? new JsonObject
            {
                ["sharedAuthority"] = false, ["autoCreateTagTeam"] = true,
                ["deleteTagTeams"] = true, ["cardProofRequired"] = false,
            } : null,
        };
        var (s, a, _, pa, _) = await Two(mm);
        await using var _ = s;
        mm.FriendsErrorBody = CachedFailure(pa);
        mm.FriendsErrorCode = "friends-authority-unavailable";
        mm.FriendsErrorStatus = System.Net.HttpStatusCode.BadGateway;
        mm.Calls.Clear();
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var ex = await Assert.ThrowsAsync<ApiException>(() => f.List(Session(a), "friends", null, 1, default));
        Assert.Equal(502, ex.Status);
        var fetch = mm.Calls.IndexOf($"GET /tag/friends/{pa}");
        Assert.InRange(mm.Calls.IndexOf("POST /tag/names"), 0, fetch - 1);
        Assert.DoesNotContain(mm.Calls, c => c.EndsWith("/blocked", StringComparison.Ordinal));
    }

    private static JsonObject CachedFailure(uint pilot, string tab = "friends") => new()
    {
        ["ok"] = false, ["error"] = "friends-authority-unavailable", ["message"] = "untrusted error",
        ["stale"] = true, ["readOnly"] = true, ["cachedAtUtc"] = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O"),
        ["cacheAgeSeconds"] = 5, ["cacheMaxAgeSeconds"] = 60,
        ["cachedFor"] = new JsonObject
        {
            ["pilotId"] = pilot, ["tab"] = tab, ["page"] = 1, ["pageSize"] = 25,
            ["q"] = "", ["sort"] = "", ["dir"] = "",
        },
        ["cachedPage"] = new JsonObject
        {
            ["tab"] = tab, ["page"] = 1, ["pageSize"] = 25, ["total"] = 1, ["totalPages"] = 1,
            ["items"] = new JsonArray(new JsonObject { ["pilotId"] = 777, ["name"] = "Synthetic", ["kind"] = tab }),
            ["counts"] = new JsonObject { ["friends"] = 1, ["incoming"] = 0, ["outgoing"] = 0, ["blocked"] = 0 },
        },
    };

    [Theory]
    [InlineData(502, "friends-authority-unavailable")]
    [InlineData(504, "friends-authority-timeout")]
    public async Task Authorized_cached_page_retains_outage_without_NG_sync_names_or_enrichment_then_recovers(int status, string code)
    {
        var mm = new FakeMatchmaker { FriendsCapabilities = SharedCapabilities() };
        var (s, a, _, pa, _) = await Two(mm);
        await using var _ = s;
        s.Ctx.Cards.Update(a, c => CardNgList.Add(c, 222));
        mm.FriendsErrorBody = CachedFailure(pa);
        mm.FriendsErrorBody["error"] = code;
        mm.FriendsErrorCode = code;
        mm.FriendsErrorStatus = (System.Net.HttpStatusCode)status;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry)
        {
            Snippets = _ => throw new InvalidOperationException("Cached reads must not enrich"),
        };
        mm.Calls.Clear();
        var result = Assert.IsType<ClientFriends.CachedList>(await f.List(Session(a), "friends", null, 1, default));
        Assert.Equal(status, result.Status);
        var body = JsonSerializer.SerializeToElement(result.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("readOnly").GetBoolean());
        Assert.True(body.GetProperty("stale").GetBoolean());
        Assert.Equal(pa, body.GetProperty("cachedFor").GetProperty("pilotId").GetUInt32());
        Assert.Equal(777u, body.GetProperty("cachedPage").GetProperty("items")[0].GetProperty("pilotId").GetUInt32());
        Assert.DoesNotContain("untrusted error", J(result.Body));
        Assert.Equal(new uint[] { 222 }, CardNgList.Get(s.Ctx.Cards.FindById(a)!));
        Assert.Equal(new[] { "GET /tag/friends/capabilities", $"GET /tag/friends/{pa}" }, mm.Calls);
        mm.FriendsErrorCode = null;
        mm.Calls.Clear();
        var fresh = await f.List(Session(a), "friends", null, 1, default);
        Assert.IsNotType<ClientFriends.CachedList>(fresh);
        Assert.Contains("\"down\":false", J(fresh));
        Assert.True(mm.Calls.IndexOf("POST /tag/names") > mm.Calls.IndexOf($"GET /tag/friends/{pa}"));
    }

    [Theory]
    [InlineData("wrong-pilot")]
    [InlineData("wrong-tab")]
    [InlineData("wrong-query")]
    [InlineData("wrong-page")]
    [InlineData("wrong-size")]
    [InlineData("wrong-sort")]
    [InlineData("wrong-dir")]
    [InlineData("missing-binding")]
    [InlineData("missing-time")]
    [InlineData("missing-page")]
    [InlineData("missing-flag")]
    [InlineData("mutable")]
    [InlineData("expired")]
    [InlineData("unbounded")]
    [InlineData("negative-age")]
    [InlineData("bad-time")]
    [InlineData("not-utc-iso")]
    [InlineData("wrong-age-type")]
    [InlineData("success-envelope")]
    [InlineData("malformed-page")]
    [InlineData("auth-failure")]
    public async Task Unbound_or_invalid_cached_metadata_remains_an_honest_failure(string invalid)
    {
        var mm = new FakeMatchmaker { FriendsCapabilities = SharedCapabilities() };
        var (s, a, _, pa, _) = await Two(mm);
        await using var _ = s;
        var envelope = CachedFailure(pa);
        switch (invalid)
        {
            case "wrong-pilot": envelope["cachedFor"]!["pilotId"] = pa + 1; break;
            case "wrong-tab": envelope["cachedFor"]!["tab"] = "incoming"; break;
            case "wrong-query": envelope["cachedFor"]!["q"] = "other"; break;
            case "wrong-page": envelope["cachedFor"]!["page"] = 2; break;
            case "wrong-size": envelope["cachedFor"]!["pageSize"] = 10; break;
            case "wrong-sort": envelope["cachedFor"]!["sort"] = "name"; break;
            case "wrong-dir": envelope["cachedFor"]!["dir"] = "desc"; break;
            case "missing-binding": envelope.Remove("cachedFor"); break;
            case "missing-time": envelope.Remove("cachedAtUtc"); break;
            case "missing-page": envelope.Remove("cachedPage"); break;
            case "missing-flag": envelope.Remove("stale"); break;
            case "mutable": envelope["readOnly"] = false; break;
            case "expired": envelope["cacheAgeSeconds"] = 61; break;
            case "unbounded": envelope["cacheMaxAgeSeconds"] = 301; break;
            case "negative-age": envelope["cacheAgeSeconds"] = -1; break;
            case "bad-time": envelope["cachedAtUtc"] = "not-a-date"; break;
            case "not-utc-iso": envelope["cachedAtUtc"] = "2026-12-09"; break;
            case "wrong-age-type": envelope["cacheAgeSeconds"] = "5"; break;
            case "malformed-page": envelope["cachedPage"]!["items"] = new JsonArray("not-a-row"); break;
            case "auth-failure": envelope["error"] = "friends-proof-required"; break;
        }
        mm.FriendsErrorBody = envelope;
        mm.FriendsErrorCode = "friends-authority-unavailable";
        mm.FriendsErrorStatus = invalid switch
        {
            "auth-failure" => System.Net.HttpStatusCode.Forbidden,
            "success-envelope" => System.Net.HttpStatusCode.OK,
            _ => System.Net.HttpStatusCode.BadGateway,
        };
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        await Assert.ThrowsAsync<ApiException>(() => f.List(Session(a), "friends", null, 1, default));
    }

    [Fact]
    public async Task Cached_metadata_never_falls_back_for_blocked_IDs_or_mutations_and_inflight_registry_switch_rejects_it()
    {
        var mm = new FakeMatchmaker();
        var (s, _, _, pa, pb) = await Two(mm);
        await using var _ = s;
        mm.FriendsErrorBody = CachedFailure(pa);
        mm.FriendsErrorCode = "friends-authority-unavailable";
        mm.FriendsErrorStatus = System.Net.HttpStatusCode.BadGateway;
        var registry = (LiveMatchmaking)s.Ctx.Rooms;
        var blocked = await Assert.ThrowsAsync<FriendRegistryException>(() => registry.BlockedIds(pa, 100, default));
        Assert.Null(blocked.CachedRead);
        var write = await Assert.ThrowsAsync<FriendRegistryException>(() => registry.Request(pa, "Synthetic", pb, "web", default));
        Assert.Null(write.CachedRead);
        mm.BeforeFriendRead = () =>
        {
            registry.Swap(new Core.Config.MatchmakingConfig(), null);
            return Task.CompletedTask;
        };
        var switched = await Assert.ThrowsAsync<FriendRegistryException>(() => registry.Friends(pa, "friends", null, 1, 25, default));
        Assert.Equal("friends-registry-changed", switched.Code);
        Assert.Null(switched.CachedRead);
    }

    [Fact]
    public void Local_card_snippet_falls_back_to_the_most_used_suit_and_remote_rows_fill_a_missing_favorite()
    {
        var labels = Exvs2.CardServer.Local.Parity.FlairLabels.Empty;
        var prof = new Exvs2.CardServer.Core.Stats.PlayerProfile(
            "k", "Amuro", 1, 0, null, null,
            Array.Empty<uint>(), new[] { new Exvs2.CardServer.Core.Stats.ProfileSuit(2202, 12) }, Array.Empty<Exvs2.CardServer.Core.Stats.ProfileMode>(),
            0, "", 0, 0, Array.Empty<Exvs2.CardServer.Core.Stats.ProfileResult>());
        var fromTop = FriendSnippets.FromProfile(prof, labels);
        Assert.Equal(2202u, fromTop!.FavMsId);
        Assert.Equal("profile", fromTop.Source);

        var withFav = prof with { Favorites = new uint[] { 1101 } };
        Assert.Equal(1101u, FriendSnippets.FromProfile(withFav, labels)!.FavMsId);

        var map = new Dictionary<uint, FriendSnippets.Public>();
        var row = new FriendEntry(7, "Amuro", "friend", null, null, false, FavMsId: 2202, FavName: "Strike", ClassId: 3, Grade: 8);
        FriendSnippets.FillFromRows(map, new[] { row }, labels);
        Assert.Equal(2202u, map[7].FavMsId);
        Assert.Equal("Strike", map[7].FavName);
        Assert.Equal(3u, map[7].ClassId);
        Assert.Equal("friends-row", map[7].Source);

        map[7] = map[7] with { FavMsId = 1101, FavName = "Kept" };
        FriendSnippets.FillFromRows(map, new[] { row }, labels);
        Assert.Equal(1101u, map[7].FavMsId);
        Assert.Equal("Kept", map[7].FavName);

        var empty = new Dictionary<uint, FriendSnippets.Public>();
        var players = new[]
        {
            new Exvs2.CardServer.Local.Parity.PlayerRow("Amuro", "online", null, "wired", "stable", 2, FavMsId: 3303) { ProfileKey = "pk-amuro" },
            new Exvs2.CardServer.Local.Parity.PlayerRow("Kamille", "idle", null, "wifi", "stable", 0, FavMsId: 4404),
            new Exvs2.CardServer.Local.Parity.PlayerRow("Sayla", "online", null, "wired", "stable", 0, FavMsId: 5505),
            new Exvs2.CardServer.Local.Parity.PlayerRow("Sayla", "in_match", null, "wired", "stable", 0, FavMsId: 6606),
        };
        FriendSnippets.FillFromPlayers(empty, new[]
        {
            new FriendEntry(1, "Amuro", "friend", null, null, false, ProfileKey: "pk-amuro"),
            new FriendEntry(2, "Kamille", "friend", null, null, false),
            new FriendEntry(3, "Sayla", "friend", null, null, false),
        }, players, labels);
        Assert.Equal(3303u, empty[1].FavMsId);
        Assert.Equal("list", empty[1].Source);
        Assert.Equal(4404u, empty[2].FavMsId);
        Assert.False(empty.ContainsKey(3)); // two Saylas: do not guess
    }

    [Fact]
    public void Friends_and_card_pages_show_suit_pictures_with_letter_fallback_and_american_english()
    {
        var social = Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        var cardedit = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.js")!);
        var friendsCss = Encoding.UTF8.GetString(ClientWeb.Asset("friends.css")!);
        var cardCss = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.css")!);
        var enJson = Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!);
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(enJson)!;

        Assert.Contains("exvs2GamePic", social);
        Assert.Contains("exvs2SuitPics", social);
        Assert.Contains("class: \"ft-avatar\"", social);
        Assert.Contains("Favorite suit unknown", social);
        Assert.Contains("ft-faces", social);
        Assert.Contains("mePublic", social);
        Assert.Contains("exvs2GamePic", cardedit);
        Assert.Contains("Favorite suits", cardedit);
        Assert.DoesNotContain("Favourite suits", cardedit);
        Assert.DoesNotContain("Favourite Mobile", cardedit);
        Assert.DoesNotContain("favourite suits", cardedit);
        Assert.DoesNotContain("team BGM, colour", social);
        Assert.DoesNotContain("text: \"extra.", social);
        Assert.DoesNotContain("text: \"extra.", cardedit);
        Assert.Contains("object-fit:cover", friendsCss);
        Assert.Contains("object-fit:cover", cardCss);
        Assert.Contains(".card-emblem.has-suit{width:240px;height:150px", cardCss);
        Assert.Contains(".ms-pic-pilot", cardCss);
        Assert.Contains("display:none", cardCss);
        Assert.Contains("Favorite suits", en.Values);
        Assert.DoesNotContain("Favourite", string.Join("\n", en.Values));
        Assert.DoesNotContain("favourite", string.Join("\n", en.Values));
        Assert.DoesNotContain("colours", string.Join("\n", en.Values));
        Assert.DoesNotContain("colour,", string.Join("\n", en.Values));
    }

    [Fact]
    public void Team_cards_keep_pilot_id_and_copy_inside_the_box_and_drop_the_level_outline()
    {
        var social = Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("friends.css")!);
        Assert.Contains("class: \"ft-id-k\", text: \"Friend ID\"", social);
        Assert.Contains(".ft-id-k{white-space:nowrap", css);
        Assert.Contains(".ft-team .ft-id{display:flex;flex-wrap:wrap", css);
        Assert.Contains(".ft-id code{min-width:0;overflow-wrap:anywhere", css);
        Assert.Contains(".ft-chip.level,.ft-card .ft-chip.level{border:0;background:transparent", css);
        Assert.DoesNotContain("#c9a227", css);
        Assert.DoesNotContain("el(\"span\", { text: \"Pilot ID\" })", social);
    }


    // ---- [2026-12-09] automatic team sync: teams made while a card was in a cab reach the card without the Teams tab ----

    [Fact]
    public async Task Auto_sync_puts_a_team_made_in_a_session_onto_the_card_and_waits_while_the_card_is_in_a_cab()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        var editor = new ClientCardEditor.CardEditor(s.Ctx.Cards, Path.Combine(s.Dir, "bk"));
        var invites = ((LiveMatchmaking)s.Ctx.Rooms).Invites!;
        var t = new ClientTeams.Teams(s.Ctx.Cards, editor, () => (invites, "matchmaker"));

        // the team exists on the matchmaker, but nobody opened the Teams tab: the cards hold no team yet
        var code = await invites.CreateInvite(pa, "A", default);
        await invites.JoinInvite(code, pb, "B", default);
        var id = TagTeamIds.For(code);
        Assert.DoesNotContain(s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup?.TagTeams ?? new(), x => x.Id == id);

        // while the card is in a cab the card isn't touched
        var session = s.Ctx.Cards.OpenSession(a, null, "PCB000000001", TimeSpan.FromMinutes(5));
        Assert.False(await t.AutoSync(a, default));
        Assert.DoesNotContain(s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup?.TagTeams ?? new(), x => x.Id == id);

        // card out: the team goes on, with the right partner; the partner's card on this PC follows
        s.Ctx.Cards.EndSessions(a);
        Assert.True(await t.AutoSync(a, default));
        Assert.Equal(pb, s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == id).PartnerId);
        Assert.Equal(pa, s.Ctx.Cards.FindById(b)!.LoadCard.MobileUserGroup.TagTeams.Single(x => x.Id == id).PartnerId);
        // nothing new: no change, no extra backup
        Assert.False(await t.AutoSync(a, default));
    }

    [Fact]
    public async Task Auto_sync_leaves_the_teams_alone_when_the_matchmaker_does_not_answer()
    {
        var mm = new FakeMatchmaker();
        var (s, a, _, pa, pb) = await Two(mm);
        await using var _ = s;
        var editor = new ClientCardEditor.CardEditor(s.Ctx.Cards, Path.Combine(s.Dir, "bk"));
        var invites = ((LiveMatchmaking)s.Ctx.Rooms).Invites!;
        var t = new ClientTeams.Teams(s.Ctx.Cards, editor, () => (invites, "matchmaker"));
        var code = await invites.CreateInvite(pa, "A", default);
        await invites.JoinInvite(code, pb, "B", default);
        Assert.True(await t.AutoSync(a, default));
        var down = new ClientTeams.Teams(s.Ctx.Cards, editor, () => (new DownInvites(), "matchmaker"));
        Assert.False(await down.AutoSync(a, default));   // the card keeps its team
        Assert.Contains(s.Ctx.Cards.FindById(a)!.LoadCard.MobileUserGroup.TagTeams, x => x.Id == TagTeamIds.For(code));
    }

    private sealed class DownInvites : ITagInvites
    {
        public Task<string> CreateInvite(uint pilotId, string name, CancellationToken ct) => throw new HttpRequestException("down");
        public Task<TagInvite> JoinInvite(string code, uint pilotId, string name, CancellationToken ct) => throw new HttpRequestException("down");
        public Task<IReadOnlyList<TagInvite>?> InvitesFor(uint pilotId, CancellationToken ct) => Task.FromResult<IReadOnlyList<TagInvite>?>(null);
        public Task RenameTeam(string code, uint pilotId, string teamName, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> DeleteInvite(string code, uint pilotId, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> UpdateName(uint pilotId, string name, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    public async Task The_cab_reading_a_card_syncs_its_teams_first_and_a_slow_or_failing_sync_never_blocks_the_login()
    {
        var s = await TestServer.Start();
        await using var _ = s;
        var seen = new List<(long Card, bool InCab)>();
        s.Ctx.Game.TeamSync = (card, ct) => { seen.Add((card.CardId, s.Ctx.Cards.ActiveCabinet(card.CardId) is not null)); return Task.CompletedTask; };
        var (_, pa) = await new FakeCab().Login(s, FakeCard.Make(51));
        Assert.Empty(seen);   // a brand-new card has nothing to sync yet
        s.Ctx.Cards.EndSessions(s.Ctx.Cards.FindByPilot(pa)!.CardId);
        await new FakeCab().Login(s, FakeCard.Make(51));
        var one = Assert.Single(seen);
        Assert.False(one.InCab);   // asked before the new session opens, so the card can still be edited

        s.Ctx.Game.TeamSyncWaitMs = 150;
        s.Ctx.Game.TeamSync = async (card, ct) => await Task.Delay(TimeSpan.FromSeconds(30), ct);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await new FakeCab().Login(s, FakeCard.Make(51));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        s.Ctx.Game.TeamSync = (card, ct) => throw new HttpRequestException("down");
        await new FakeCab().Login(s, FakeCard.Make(51));
    }

    [Fact]
    public async Task Accepting_a_friend_syncs_the_card_at_once_only_when_it_is_out_of_a_cab()
    {
        var mm = new FakeMatchmaker();
        var (s, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var calls = new List<long>();
        f.TeamsSync = (id, ct) => { calls.Add(id); return Task.CompletedTask; };
        await f.Request(Session(a), pb.ToString(), default);
        await f.Act(Session(b), "accept", new() { pa }, false, default);
        Assert.Equal(new[] { b }, calls);
        // in a cab: the sync waits for the session to end
        s.Ctx.Cards.OpenSession(b, null, "PCB000000002", TimeSpan.FromMinutes(5));
        await f.Request(Session(a), "4242", default);
        await f.Act(Session(b), "accept", new() { pa }, false, default);
        Assert.Single(calls);
    }

    [Fact]
    public void The_in_cab_banner_says_plainly_when_new_friends_and_teams_reach_the_game()
    {
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("social.js")!);
        const string text = "Your card is in a cab. New friends and teams reach the game the next time you put your card in.";
        Assert.Contains(text, js);
        Assert.Contains("d.me.inCab", js);
        Assert.DoesNotContain("reach it after this session", js);
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("i18n.en.json")!))!;
        Assert.Contains(text, en.Values);
    }

    // ---------------------------------------------------------------- [2026-12-14] cross-server friends (optional fields)

    [Fact]
    public void Cross_server_row_fields_are_optional_and_cleaned()
    {
        var page = FriendOps.Page(JsonNode.Parse(
            """{"items":[{"pilotId":7,"name":"A","kind":"friend","home":"Server Two","presence":"online","delivery":"confirming"},{"pilotId":8,"name":"B","kind":"friend","presence":"<b>","delivery":"maybe"},{"pilotId":9,"name":"C","kind":"friend"}]}"""), "friends")!;
        Assert.Equal("Server Two", page.Items[0].Home);
        Assert.Equal("online", page.Items[0].Presence);
        Assert.Equal("confirming", page.Items[0].Delivery);
        Assert.Null(page.Items[1].Presence);
        Assert.Null(page.Items[1].Delivery);
        Assert.Null(page.Items[2].Home);
        Assert.Null(page.Items[2].Presence);
    }

    [Fact]
    public async Task Cross_server_capabilities_and_move_home_are_additive()
    {
        var mm = new FakeMatchmaker
        {
            FriendsCapabilities = new JsonObject
            {
                ["sharedAuthority"] = false, ["autoCreateTagTeam"] = true, ["deleteTagTeams"] = true, ["cardProofRequired"] = false,
                ["crossServer"] = true, ["presence"] = true, ["serverId"] = "srv1-synthetic", ["serverName"] = "Synthetic",
            },
            HomeReply = new JsonObject { ["ok"] = true, ["home"] = "srv1-synthetic", ["name"] = "Synthetic", ["moved"] = true, ["merged"] = 2 },
        };
        var (s, a, _, pa, _) = await Two(mm);
        await using var _ = s;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var page = JsonSerializer.SerializeToElement(await f.List(Session(a), "friends", null, 1, default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var caps = page.GetProperty("capabilities");
        Assert.True(caps.GetProperty("crossServer").GetBoolean());
        Assert.Equal("srv1-synthetic", caps.GetProperty("serverId").GetString());
        var moved = J(await f.MoveHome(Session(a), default));
        Assert.Contains("\"moved\":true", moved);
        Assert.Contains("now lives on this server", moved);
        Assert.Contains(mm.Bodies, b => b.Contains("\"pilotId\":" + pa) && b.Contains("\"serverId\":\"srv1-synthetic\""));

        // an older matchmaker (no crossServer) gets a plain one-line refusal and no call
        mm.FriendsCapabilities = new JsonObject { ["sharedAuthority"] = false, ["autoCreateTagTeam"] = true, ["deleteTagTeams"] = true, ["cardProofRequired"] = false };
        var before = mm.Calls.Count(c => c == "POST /tag/friends/home");
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => f.MoveHome(Session(a), default));
        Assert.Contains("doesn't share friends", ex.Message);
        Assert.Equal(before, mm.Calls.Count(c => c == "POST /tag/friends/home"));
    }

    [Fact]
    public void Friends_page_shows_cross_server_bits_only_when_offered()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        Assert.Contains("capabilities?.crossServer === true", js);
        Assert.Contains("Move my friends list to this server", js);
        Assert.Contains("/api/card/friends/home", js);
        Assert.Contains("friends-home-unreachable", js);
        Assert.Contains("Your friends server didn't answer. You can move your friends list to this server.", js);
    }

    [Fact]
    public async Task Unreachable_friends_home_is_a_typed_list_failure()
    {
        var mm = new FakeMatchmaker
        {
            FriendsCapabilities = new JsonObject
            {
                ["sharedAuthority"] = false, ["autoCreateTagTeam"] = true, ["deleteTagTeams"] = true, ["cardProofRequired"] = false,
                ["crossServer"] = true, ["presence"] = true, ["serverId"] = "srv1-synthetic", ["serverName"] = "Synthetic",
            },
        };
        var (s, a, _, _, _) = await Two(mm);
        await using var _ = s;
        mm.FriendsErrorCode = "friends-home-unreachable";
        mm.FriendsErrorStatus = System.Net.HttpStatusCode.ServiceUnavailable;
        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry);
        var error = await Assert.ThrowsAsync<ApiException>(() => f.List(Session(a), "friends", null, 1, default));
        Assert.Equal(503, error.Status);
        Assert.Equal("friends-home-unreachable", error.Code);
        Assert.Equal("Your friends server didn't answer, so nothing changed. Try again in a few minutes.", error.Message);
        Assert.DoesNotContain("untrusted upstream detail", error.Message);
    }
}
