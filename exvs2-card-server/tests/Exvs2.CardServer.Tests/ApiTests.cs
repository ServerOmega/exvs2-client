using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Exvs2.CardServer.Tests;

public class AdminApiTests
{
    [Fact]
    public async Task Admin_needs_the_token_and_refuses_browsers()
    {
        await using var s = await TestServer.Start();
        using var anon = new HttpClient { BaseAddress = s.Admin.BaseAddress };
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("admin/v1/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("admin/v1/status")).StatusCode);
        anon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("admin/v1/cards")).StatusCode);
        using var req = new HttpRequestMessage(HttpMethod.Get, "admin/v1/status");
        req.Headers.Add("Origin", "http://example.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Admin.SendAsync(req)).StatusCode);
        var st = await s.AdminGet("admin/v1/status");
        Assert.NotNull(st["listeners"]);
    }

    [Fact]
    public async Task Each_listener_only_answers_its_own_routes()
    {
        await using var s = await TestServer.Start();
        Assert.Equal(HttpStatusCode.NotFound, (await s.Owner.GetAsync("admin/v1/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Admin.PostAsync("owner/v1/auth/challenge", new StringContent("{}"))).StatusCode);
        // The game port only speaks protobuf: a JSON admin call is just a bad game request.
        var g = await s.Game.GetAsync("admin/v1/health");
        Assert.NotEqual(HttpStatusCode.OK, g.StatusCode);
    }

    [Fact]
    public async Task Operator_sees_masked_cards_and_history_but_cannot_edit_a_card()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(21);
        var (session, pilot) = await cab.Login(s, card);
        await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_763_400_000));

        var list = await s.AdminGet("admin/v1/cards");
        var text = list.ToJsonString();
        Assert.Equal(1, (int)list["total"]!);
        Assert.DoesNotContain(card.AccessCode, text);
        Assert.DoesNotContain(card.ChipId, text);
        Assert.DoesNotContain("cardKey", text, StringComparison.OrdinalIgnoreCase);
        long id = (long)list["items"]![0]!["cardId"]!;
        Assert.True((bool)list["items"]![0]!["inUse"]!);

        var one = await s.AdminGet($"admin/v1/cards/{id}");
        Assert.Equal(1, (int)one["stats"]!["totalWin"]!);
        Assert.Single((await s.AdminGet($"admin/v1/cards/{id}/results")).AsArray());

        foreach (var path in new[] { "name", "settings", "teams", "friends", "stats" })
        {
            var r = await s.Admin.PostAsync($"admin/v1/cards/{id}/{path}", new StringContent("{\"name\":\"HACKED\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Contains("operator_cannot_edit_cards", await r.Content.ReadAsStringAsync());
        }
        var put = await s.Admin.PutAsync($"admin/v1/cards/{id}", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.NotEqual(HttpStatusCode.OK, put.StatusCode);
        Assert.NotEqual("HACKED", s.Ctx.Cards.FindById(id)!.User.PlayerName);

        // Unlock is a server operation (end a stuck cab session), not a card edit.
        var unlock = await s.Admin.PostAsync($"admin/v1/cards/{id}/unlock", null);
        Assert.Equal(HttpStatusCode.OK, unlock.StatusCode);
        Assert.Null(s.Ctx.Cards.ActiveCabinet(id));
        Assert.Contains((await s.AdminGet("admin/v1/audit")).AsArray(), a => (string)a!["action"]! == "card.unlock");
    }

    [Fact]
    public async Task No_admin_route_writes_card_data()
    {
        await using var s = await TestServer.Start();
        var routes = s.Handle.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Pattern: e.RoutePattern.RawText ?? "", Methods: e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>()))
            .Where(r => r.Pattern.StartsWith("/admin/v1"))
            .ToList();
        var writes = routes.Where(r => r.Methods.Any(m => m != "GET") && r.Pattern.Contains("/cards/")).Select(r => r.Pattern).ToList();
        Assert.Equal(new[] { "/admin/v1/cards/{cardId:long}/unlock" }, writes);
    }

    [Fact]
    public async Task Leaderboard_backup_and_logs_work()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        for (int i = 0; i < 3; i++)
        {
            var (session, pilot) = await cab.Login(s, FakeCard.Make(30 + i));
            await s.Send(cab.OnlineResult(session, pilot, i != 1, OnlineMatchingMode.OmmClass, 1_763_400_000 + (ulong)i, afterRate: 1500 + 10 * i));
        }
        var board = (await s.AdminGet("admin/v1/leaderboard?board=class-solo")).AsArray();
        Assert.Equal(3, board.Count);
        Assert.Equal(1, (int)board[0]!["rank"]!);
        var b = await s.Admin.PostAsync("admin/v1/backups", null);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        Assert.Single((await s.AdminGet("admin/v1/backups")).AsArray());
        await Task.Delay(100);
        var logs = (await s.AdminGet("admin/v1/logs?lines=50"))["lines"]!.AsArray();
        Assert.NotEmpty(logs);
        Assert.DoesNotContain(FakeCab.DefaultSerial, logs.ToJsonString());
    }
}

public class OwnerApiTests
{
    [Fact]
    public async Task Owner_signs_in_with_the_card_key_reads_and_renames_only_their_card()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var mine = FakeCard.Make(41);
        var other = FakeCard.Make(42);
        var (session, pilot) = await cab.Login(s, mine);
        await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_763_400_000));
        await new FakeCab("FAKEPCB00002").Login(s, other);

        var me = OwnerClient.For(s, mine);
        Assert.Equal(HttpStatusCode.OK, (await me.SignIn()).StatusCode);
        var (st, card) = await me.Call(HttpMethod.Get, "owner/v1/me");
        Assert.Equal(200, st);
        Assert.Equal(pilot, (uint)card!["pilotId"]!);
        Assert.Equal(1, (int)card["stats"]!["totalWin"]!);
        Assert.Single((await me.Call(HttpMethod.Get, "owner/v1/me/results")).Body!.AsArray());

        // In a cab right now: renaming waits until the session ends.
        var busy = await me.Call(HttpMethod.Post, "owner/v1/me/name", new JsonObject { ["name"] = "NEWNAME" });
        Assert.Equal(409, busy.Status);
        s.Ctx.Cards.EndSessions(me.CardId);
        var rev = (long)card["revision"]!;
        var stale = await me.Call(HttpMethod.Post, "owner/v1/me/name", new JsonObject { ["name"] = "NEWNAME", ["revision"] = rev - 1 });
        Assert.Equal(409, stale.Status);
        var ok = await me.Call(HttpMethod.Post, "owner/v1/me/name", new JsonObject { ["name"] = "NEWNAME", ["revision"] = rev });
        Assert.Equal(200, ok.Status);
        Assert.Equal("NEWNAME", (string)ok.Body!["name"]!);
        Assert.Equal(400, (await me.Call(HttpMethod.Post, "owner/v1/me/name", new JsonObject { ["name"] = "THIS NAME IS FAR TOO LONG" })).Status);

        // The other card is untouched, and the cab sees the new name on the next load.
        var otherRec = s.Ctx.Cards.FindByUid(Core.Security.CardKeys.Derive(other.AccessCode, other.ChipId).Uid)!;
        Assert.NotEqual("NEWNAME", otherRec.User.PlayerName);
        var (session2, pilot2) = await cab.Login(s, mine);
        var load = await s.Send(cab.Load(session2, pilot2));
        Assert.Equal("NEWNAME", s.Ctx.Cards.FindByPilot(pilot2)!.User.PlayerName);
        Assert.Contains((await s.AdminGet("admin/v1/audit")).AsArray(), a => (string)a!["action"]! == "card.rename" && (string)a["actor"]! == "owner");
    }

    [Fact]
    public async Task Wrong_key_unknown_card_bad_signature_replay_and_operator_token_are_refused()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var mine = FakeCard.Make(43);
        await cab.Login(s, mine);
        var uid = Core.Security.CardKeys.Derive(mine.AccessCode, mine.ChipId).Uid;

        // Knowing the lookup id is not enough: the proof needs K.
        var impostor = new OwnerClient(s.Owner, Core.Security.CardKeys.Derive(mine.AccessCode, "FAKECHIPWRONG").Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await impostor.SignIn(uid)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await OwnerClient.For(s, FakeCard.Make(44)).SignIn()).StatusCode);

        var me = OwnerClient.For(s, mine);
        await me.SignIn();
        Assert.Equal(401, (await me.Call(HttpMethod.Get, "owner/v1/me", keyOverride: new byte[32])).Status);
        var nonce = Http.OwnerCrypto.RandomB64(18);
        Assert.Equal(200, (await me.Call(HttpMethod.Get, "owner/v1/me", nonceOverride: nonce)).Status);
        Assert.Equal(401, (await me.Call(HttpMethod.Get, "owner/v1/me", nonceOverride: nonce)).Status);

        using var op = new HttpRequestMessage(HttpMethod.Get, "owner/v1/me");
        op.Headers.Authorization = s.Admin.DefaultRequestHeaders.Authorization;
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Owner.SendAsync(op)).StatusCode);
    }

    [Fact]
    public async Task Owner_picks_a_room_through_the_api_like_the_old_web_join()
    {
        var mm = new FakeMatchmaker();
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.TagUrl = "http://matchmaker.invalid/tag";
        await using var s = await TestServer.Start(cfg, tagSecret: FakeMatchmaker.Secret, matchmaker: mm);
        var cab = new FakeCab();
        var mine = FakeCard.Make(45);
        var (_, pilot) = await cab.Login(s, mine);
        var now = DateTimeOffset.UtcNow;
        mm.Rooms[pilot] = new() { FakeMatchmaker.Room(701, "ROOMCODE7", "Friday", now.AddHours(-1), now.AddHours(1)) };

        var me = OwnerClient.For(s, mine);
        await me.SignIn();
        var rooms = await me.Call(HttpMethod.Get, "owner/v1/me/rooms");
        Assert.Equal(701, (int)rooms.Body!.AsArray().Single()!["roomId"]!);
        Assert.Equal(409, (await me.Call(HttpMethod.Post, "owner/v1/me/rooms/select", new JsonObject { ["roomId"] = 999 })).Status);
        var sel = await me.Call(HttpMethod.Post, "owner/v1/me/rooms/select", new JsonObject { ["roomId"] = 701 });
        Assert.Equal(200, sel.Status);
        Assert.Equal(701, (int)sel.Body!["selectedRoomId"]!);
        Assert.Equal(701u, mm.Selected[pilot]);
        var pre = await s.Send(cab.PreLoad(mine));
        Assert.Equal(701u, pre.PreLoadCard.MatchingTag.Id);
        var clear = await me.Call(HttpMethod.Post, "owner/v1/me/rooms/clear");
        Assert.Null(clear.Body!["selectedRoomId"]);
    }
}

public class CliTests
{
    [Fact]
    public async Task Admin_cli_talks_to_a_running_server_with_the_token_file()
    {
        var cfg = TestServer.BaseConfig();
        await using var s = await TestServer.Start(cfg);
        await new FakeCab().Login(s, FakeCard.Make(71));
        // Point a config file at the live listeners so the CLI finds the server and its token.
        var cfgPath = Path.Combine(s.Dir, "cardserver.json");
        File.WriteAllText(cfgPath, $$"""{ "dataDir": "{{s.Dir.Replace("\\", "\\\\")}}", "listen": { "game": "http://127.0.0.1:0", "admin": "{{s.Ctx.AdminAddress}}", "owner": "http://127.0.0.1:0" } }""");
        var output = new StringWriter();
        var code = await Cli.AdminCli.Run(new[] { "cards" }, cfgPath, output);
        Assert.Equal(0, code);
        Assert.Contains("\"total\": 1", output.ToString());
        var logs = new StringWriter();
        Assert.Equal(0, await Cli.AdminCli.Run(new[] { "logs", "--lines", "20" }, cfgPath, logs));
        Assert.StartsWith("{", logs.ToString().TrimStart());
        Assert.NotEqual(0, await Cli.AdminCli.Run(new[] { "no-such-command" }, cfgPath, new StringWriter()));
    }
}
