using System.Net;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Custom rooms on the Custom rooms page (/rooms): make, join, list, leave, close, pick; owner only; codes never logged.</summary>
public class CustomRoomsWebTests
{
    private static Task<TestServer> Start(FakeMatchmaker mm)
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.Label = "test-mm";
        cfg.Matchmaking.TagUrl = "http://matchmaker.invalid/tag";
        return TestServer.Start(cfg, tagSecret: FakeMatchmaker.Secret, matchmaker: mm);
    }

    private static OwnerSession Session(long cardId) => new() { Id = "test", CardId = cardId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };

    private static async Task<(TestServer S, ClientRooms.Rooms R, long A, long B, uint PilotA, uint PilotB)> Two(FakeMatchmaker mm)
    {
        var s = await Start(mm);
        var cab = new FakeCab();
        var (_, pa) = await cab.Login(s, FakeCard.Make(31));
        var (_, pb) = await new FakeCab("PCB000000002").Login(s, FakeCard.Make(32));
        var a = s.Ctx.Cards.FindByPilot(pa)!.CardId; var b = s.Ctx.Cards.FindByPilot(pb)!.CardId;
        var r = new ClientRooms.Rooms(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IRoomManager, () => DateTimeOffset.Now);
        return (s, r, a, b, pa, pb);
    }

    [Fact]
    public async Task Make_join_list_pick_leave_and_close_through_the_registry()
    {
        var mm = new FakeMatchmaker();
        var (s, rooms, a, b, pa, pb) = await Two(mm);
        await using var _ = s;
        dynamic made = await rooms.Create(Session(a), new ClientRooms.CreateBody { Name = "Friday", Kind = "private", Mode = "team", MemberLimit = 4, ClassMin = 1, ClassMax = 4 }, default);
        Assert.True((bool)made.picked);                                    // making a room picks it for the cab
        Assert.Equal(900u, s.Ctx.Cards.FindById(a)!.SelectedRoomId);
        Assert.Contains("\"matchingType\":2", mm.Bodies[0]);
        Assert.Contains("\"tagType\":2", mm.Bodies[0]);
        Assert.Contains($"\"ownerPilotId\":{pa}", mm.Bodies[0]);

        dynamic joined = await rooms.Join(Session(b), "qw-0900", default);   // case and dash don't matter
        Assert.True((bool)joined.picked);
        Assert.Equal(900u, s.Ctx.Cards.FindById(b)!.SelectedRoomId);

        var listA = System.Text.Json.JsonSerializer.Serialize(await rooms.List(Session(a), default));
        Assert.Contains("\"owner\":true", listA);
        Assert.Contains("\"code\":\"QW0900\"", listA);                     // members get the code to share it
        var listB = System.Text.Json.JsonSerializer.Serialize(await rooms.List(Session(b), default));
        Assert.Contains("\"owner\":false", listB);

        // B can't close A's room; B can leave it, which clears B's pick
        var notOwner = await Assert.ThrowsAsync<ApiException>(() => rooms.Leave(Session(b), 900, close: true, default));
        Assert.Equal(403, notOwner.Status);
        await rooms.Leave(Session(b), 900, close: false, default);
        Assert.Null(s.Ctx.Cards.FindById(b)!.SelectedRoomId);
        // the owner closes it
        await rooms.Leave(Session(a), 900, close: true, default);
        Assert.Null(s.Ctx.Cards.FindById(a)!.SelectedRoomId);
        Assert.Empty(mm.Rooms[pa]);

        // codes never in the logs
        var logs = string.Join("\n", Directory.GetFiles(s.Dir, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.DoesNotContain("QW0900", logs);
    }

    [Fact]
    public async Task Join_checks_the_class_range_and_bad_codes_and_full_rooms()
    {
        var mm = new FakeMatchmaker();
        var (s, rooms, a, b, _, _) = await Two(mm);
        await using var _ = s;
        await rooms.Create(Session(a), new ClientRooms.CreateBody { MemberLimit = 2, ClassMin = 3, ClassMax = 4 }, default);
        var cls = await Assert.ThrowsAsync<ApiException>(() => rooms.Join(Session(b), "QW0900", default));   // a new card is class 1 (Pilot)
        Assert.Equal("class_range", cls.Code);
        var bad = await Assert.ThrowsAsync<ApiException>(() => rooms.Join(Session(b), "no", default));
        Assert.Equal("code", bad.Code);
        var none = await Assert.ThrowsAsync<ApiException>(() => rooms.Join(Session(b), "ZZZZZZ", default));
        Assert.Equal(404, none.Status);
    }

    [Fact]
    public async Task Create_validates_names_times_and_limits()
    {
        var mm = new FakeMatchmaker();
        var (s, rooms, a, _, _, _) = await Two(mm);
        await using var _ = s;
        async Task<string> Bad(ClientRooms.CreateBody b) => (await Assert.ThrowsAsync<ApiException>(() => rooms.Create(Session(a), b, default))).Code;
        Assert.Equal("name", await Bad(new() { Name = new string('x', 37) }));
        Assert.Equal("name", await Bad(new() { Name = "ああああああああああああああ" }));   // 14 × 3 bytes > 36
        Assert.Equal("limit", await Bad(new() { MemberLimit = 1 }));
        Assert.Equal("class", await Bad(new() { ClassMin = 4, ClassMax = 2 }));
        Assert.Equal("kind", await Bad(new() { Kind = "event" }));
        Assert.Equal("times", await Bad(new() { Opens = "25:00" }));
        Assert.Equal("times", await Bad(new() { Opens = "22:00", Closes = "21:00" }));
        Assert.Empty(mm.Bodies);                                           // nothing was sent for a refused form
    }

    [Fact]
    public async Task An_old_matchmaker_without_rooms_reads_as_registry_down()
    {
        var mm = new FakeMatchmaker { RoomsApiMissing = true };
        var (s, rooms, a, _, _, _) = await Two(mm);
        await using var _ = s;
        var e = await Assert.ThrowsAsync<ApiException>(() => rooms.Create(Session(a), new ClientRooms.CreateBody(), default));
        Assert.Equal("registry_down", e.Code);
    }

    [Fact]
    public async Task Clock_reads_HH_mm_on_this_pc()
    {
        var today = new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.FromHours(-8));
        Assert.Equal(new DateTimeOffset(2026, 11, 19, 21, 30, 0, TimeSpan.FromHours(-8)), ClientRooms.Rooms.Clock("21:30", today, "Opens"));
        Assert.Null(ClientRooms.Rooms.Clock(" ", today, "Opens"));
        Assert.Equal("ABCDEF", RoomCodes.Normalize(" abc-def "));
        Assert.Null(RoomCodes.Normalize("ab!def"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Web_routes_are_owner_only_and_follow_the_feature_flag()
    {
        await using var c = await TestClient.Start();
        // this PC = operator, no card signed in: 403 owner_only
        var r = await c.Http.GetAsync("api/card/rooms");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        var p = await c.PostRaw("api/card/rooms/join", new { code = "ABCDEF" });
        Assert.Equal(HttpStatusCode.Forbidden, p.StatusCode);
        // signed in with a card, no registry configured
        var card = FakeCard.Make(33);
        using var f = new LegacyFixture();
        f.AddCard(card, "ROOMER", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        await c.Post("api/card/login", new { accessCode = card.AccessCode });
        var list = await c.Get("api/card/rooms");
        Assert.False(list["configured"]!.GetValue<bool>());
        var make = await c.PostRaw("api/card/rooms/create", new { name = "x" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, make.StatusCode);
        // flag off
        await c.Post("api/op/settings", new { customRooms = false });
        Assert.False((await c.Get("api/card/rooms"))["enabled"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostRaw("api/card/rooms/join", new { code = "ABCDEF" })).StatusCode);
        Assert.Contains("/social.js", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!));
        Assert.Contains("/rooms.js", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("rooms.html")!));
        Assert.DoesNotContain("id=\"rooms\"", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!));
    }

    [Fact]
    public void Custom_rooms_page_has_named_fes_and_comment_options_and_no_hex_name_prefills()
    {
        var page = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("rooms.html")!);
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("rooms.js")!);
        Assert.Contains("<h1>Custom rooms</h1>", page);
        Assert.Contains("Today's rooms", page);
        Assert.Contains("Join a room", page);
        Assert.Contains("Make a room", page);
        Assert.Contains("id=\"rfes\"", page);
        Assert.Contains("id=\"rcomment\"", page);
        Assert.Contains("[1, \"Dual\"]", js);
        Assert.Contains("[7, \"Mugen\"]", js);
        Assert.Contains("One XU (0)", js);
        Assert.Contains("Preset message ", js);
        Assert.Contains("humanName", js);
        Assert.Contains("/^[0-9a-f]{8,}$/i", js);          // hex-looking old names are not prefilled
        Assert.Contains("value=\"mix\"", page);
        Assert.Contains("Win rate from", page);
        Assert.Contains("Unit setting rule", page);
        Assert.Contains("Experimental (cab side)", page);
        // Return matches: the game only offers RETURN MATCH in a custom room when the room carries the rematch flag, so the
        // checkbox is a normal option, on by default, and no longer inside the Experimental panel.
        Assert.Contains("id=\"rrevenge\" checked", page);
        Assert.True(page.IndexOf("id=\"rrevenge\"", StringComparison.Ordinal) < page.IndexOf("<details id=\"radv\">", StringComparison.Ordinal));
        Assert.Contains("/rooms", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!));
        Assert.DoesNotContain("id=\"roomform\"", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!));
        Assert.DoesNotContain("id=\"roomform\"", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!));
        Assert.Contains("The room was not returned", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("rooms.js")!));
    }

    [Fact]
    public async Task Create_accepts_mix_mode_and_named_fes_presets()
    {
        var mm = new FakeMatchmaker();
        var (s, rooms, a, _, _, _) = await Two(mm);
        await using var _ = s;
        dynamic made = await rooms.Create(Session(a), new ClientRooms.CreateBody { Name = "Mix night", Kind = "private", Mode = "mix", FesRule = 10, Comment = 3 }, default);
        Assert.True((bool)made.picked);
        Assert.Contains("\"matchingType\":3", mm.Bodies[0]);
        Assert.Contains("\"fesRuleType\":10", mm.Bodies[0]);
        var bad = await Assert.ThrowsAsync<ApiException>(() => rooms.Create(Session(a), new ClientRooms.CreateBody { FesRule = 99 }, default));
        Assert.Equal("range", bad.Code);
    }

    [Fact]
    public void Parse_reads_the_live_matchmaker_expiresUtc_close_time()
    {
        var live = System.Text.Json.Nodes.JsonNode.Parse("""
            {"roomId":9,"code":"AB12CD","name":"Nice NAture","tagType":4,"matchingType":1,
             "startUtc":"2026-11-22T19:54:14","expiresUtc":"2026-11-23T08:00:00",
             "ownerPilotId":1001,"memberLimit":32,"classIdMin":1,"classIdMax":4}
            """)!;
        var r = RoomRegistryClient.Parse(live);
        Assert.NotNull(r);
        Assert.Equal(9u, r!.RoomId);
        Assert.Equal("AB12CD", r.Code);
        Assert.Equal("Nice NAture", r.Name);
        Assert.Equal(4u, r.TagType);
        Assert.True(r.End > r.Start);

        var endUtc = System.Text.Json.Nodes.JsonNode.Parse("""
            {"roomId":1,"code":"QW0900","name":"x","startUtc":"2026-11-22T19:00:00Z","endUtc":1795483200}
            """)!;
        Assert.NotNull(RoomRegistryClient.Parse(endUtc));

        var missingClose = System.Text.Json.Nodes.JsonNode.Parse("""
            {"roomId":1,"code":"QW0900","name":"x","startUtc":"2026-11-22T19:00:00Z"}
            """)!;
        Assert.Null(RoomRegistryClient.Parse(missingClose));
    }

    [Fact]
    public async Task Make_list_and_join_when_the_registry_uses_expiresUtc()
    {
        var mm = new FakeMatchmaker { UseMatchmakerExpiresUtc = true };
        var (s, rooms, a, b, _, _) = await Two(mm);
        await using var _ = s;
        dynamic made = await rooms.Create(Session(a), new ClientRooms.CreateBody
        {
            Name = "Nice NAture", Kind = "public", Mode = "solo", MemberLimit = 32,
            ClassMin = 1, ClassMax = 4, WinRateLower = 0, WinRateUpper = 100,
        }, default);
        Assert.True((bool)made.picked);
        Assert.Equal("Nice NAture", (string)made.room.name);
        Assert.True((bool)made.room.open);
        var list = System.Text.Json.JsonSerializer.Serialize(await rooms.List(Session(a), default));
        Assert.Contains("Nice NAture", list);
        Assert.Contains("\"owner\":true", list);
        string code = (string)made.room.code;
        Assert.False(string.IsNullOrEmpty(code));
        dynamic joined = await rooms.Join(Session(b), code, default);
        Assert.True((bool)joined.picked);
        var listB = System.Text.Json.JsonSerializer.Serialize(await rooms.List(Session(b), default));
        Assert.Contains("Nice NAture", listB);
    }

    [Fact]
    public async Task Create_does_not_claim_success_when_the_reply_has_no_room()
    {
        var mm = new FakeMatchmaker { CreateReturnsEmptyRoom = true };
        var (s, rooms, a, _, _, _) = await Two(mm);
        await using var _ = s;
        var e = await Assert.ThrowsAsync<ApiException>(() => rooms.Create(Session(a), new ClientRooms.CreateBody { Name = "Nice NAture" }, default));
        Assert.Equal("room_unreadable", e.Code);
        Assert.Contains("couldn't read the reply", e.Message, StringComparison.OrdinalIgnoreCase);
        // the room was stored on the registry even though the reply was empty
        Assert.NotEmpty(mm.Rooms);
    }

    [Fact]
    public async Task Join_rejects_a_long_number_that_is_not_a_six_character_room_code()
    {
        var mm = new FakeMatchmaker();
        var (s, rooms, _, b, _, _) = await Two(mm);
        await using var _ = s;
        var e = await Assert.ThrowsAsync<ApiException>(() => rooms.Join(Session(b), "1234567890", default));
        Assert.Equal("not_found", e.Code);
        Assert.Contains("six letters or digits", e.Message, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task Federated_rooms_show_their_home_server_and_a_down_home_is_a_clear_error()
    {
        // [2026-11-23 room federation] the matchmaker stamps each room with the server that keeps it
        var mm = new FakeMatchmaker { HomeServer = "My matchmaker" };
        var (s, rooms, a, b, _, _) = await Two(mm);
        await using var _ = s;
        await rooms.Create(Session(a), new ClientRooms.CreateBody { Name = "Nice Nature" }, default);
        var list = System.Text.Json.JsonSerializer.Serialize(await rooms.List(Session(a), default));
        Assert.Contains("\"home\":\"My matchmaker\"", list);
        Assert.Contains("home server:", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("rooms.js")!));
        // a single-server registry sends no home: nothing is shown
        mm.HomeServer = null;
        mm.JoinHomeDown = true;
        var down = await Assert.ThrowsAsync<ApiException>(() => rooms.Join(Session(b), "QW0900", default));
        Assert.Equal(503, down.Status);
        Assert.Equal("home_down", down.Code);
        Assert.Contains("Server C", down.Message);
    }
}
