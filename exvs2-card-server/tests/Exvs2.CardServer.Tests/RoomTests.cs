using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Protocol.Game;
using Rq = Exvs2.CardServer.Protocol.Game.Request.Types;

namespace Exvs2.CardServer.Tests;

/// <summary>Custom rooms (LoadRoom 418, RegisterRoom 419, PreLoadCard matching_tag) against a fake room registry.</summary>
public class RoomTests
{
    private static Task<TestServer> Start(FakeMatchmaker mm)
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.Label = "test-mm";
        cfg.Matchmaking.TagUrl = "http://matchmaker.invalid/tag";
        return TestServer.Start(cfg, tagSecret: FakeMatchmaker.Secret, matchmaker: mm);
    }

    private static Request LoadRoom(FakeCab cab, FakeCard c)
    {
        var r = cab.R(MethodType.MthdLoadRoom);
        r.LoadRoom = new Rq.LoadRoom { IsCard = true, AccessCode = c.AccessCode, ChipId = c.ChipId, MuchaCountryCode = "JPN" };
        return r;
    }

    private static Request RegisterRoom(FakeCab cab, uint pilot, uint room)
    {
        var r = cab.R(MethodType.MthdRegisterRoom);
        r.RegisterRoom = new Rq.RegisterRoom { PilotId = pilot, RoomId = room, TagType = 2 };
        return r;
    }

    [Fact]
    public async Task LoadRoom_for_an_unknown_card_says_new_card_with_status_1()
    {
        var mm = new FakeMatchmaker();
        await using var s = await Start(mm);
        var r = await s.Send(LoadRoom(new FakeCab("FAKELM000001"), FakeCard.Make(7)));
        Assert.Equal(Error.Success, r.Error);
        Assert.Equal(1u, r.LoadRoom.Status);
        Assert.True(r.LoadRoom.IsNewCard);
        Assert.Empty(r.LoadRoom.Rooms);
        Assert.Empty(mm.Calls); // nothing to ask the registry about
    }

    [Fact]
    public async Task LoadRoom_lists_the_pilots_rooms_and_RegisterRoom_selects_one()
    {
        var mm = new FakeMatchmaker();
        await using var s = await Start(mm);
        var cab = new FakeCab();
        var card = FakeCard.Make(8);
        var (_, pilot) = await cab.Login(s, card);
        var now = DateTimeOffset.UtcNow;
        mm.Rooms[pilot] = new()
        {
            FakeMatchmaker.Room(501, "ROOMCODE1", "Tuesday league", now.AddHours(-1), now.AddHours(2)),
            FakeMatchmaker.Room(502, "ROOMCODE2", "Old room", now.AddHours(-1), now.AddHours(2), tagType: 1),
        };

        var lm = new FakeCab("FAKELM000001");
        var list = await s.Send(LoadRoom(lm, card));
        Assert.Equal(1u, list.LoadRoom.Status);
        Assert.False(list.LoadRoom.IsNewCard);
        Assert.Equal(pilot, list.LoadRoom.PilotId);
        Assert.Equal(new uint[] { 501, 502 }, list.LoadRoom.Rooms.Select(r => r.TagId));
        Assert.Equal("ROOMCODE1", list.LoadRoom.Rooms[0].RegistrationCode);
        Assert.Equal(2u, list.LoadRoom.Rooms[1].TagType); // legacy type 1 is shown as 2
        Assert.Equal(8u, list.LoadRoom.Rooms[0].MemberLimit);

        var pick = await s.Send(RegisterRoom(lm, pilot, 501));
        Assert.Equal(0u, pick.RegisterRoom.Status);
        Assert.Equal(501u, mm.Selected[pilot]);
        Assert.Equal(501u, s.Ctx.Cards.FindByPilot(pilot)!.SelectedRoomId);
        Assert.All(mm.SecretsSeen, x => Assert.Equal(FakeMatchmaker.Secret, x));

        var notMember = await s.Send(RegisterRoom(lm, pilot, 999));
        Assert.Equal(1u, notMember.RegisterRoom.Status);
        var unknownPilot = await s.Send(RegisterRoom(lm, 12345, 501));
        Assert.Equal(1u, unknownPilot.RegisterRoom.Status);

        // Next card-in: the cab gets the picked room as its matching tag.
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(501u, pre.PreLoadCard.MatchingTag.Id);
        Assert.Equal("Tuesday league", pre.PreLoadCard.MatchingTag.TagName);

        // The secret and the codes never reach the logs.
        await Task.Delay(100);
        var logs = s.AllLogs();
        Assert.DoesNotContain(FakeMatchmaker.Secret, logs);
        Assert.DoesNotContain("ROOMCODE1", logs);
    }

    [Fact]
    public async Task A_closed_selected_room_is_not_sent_to_the_cab()
    {
        var mm = new FakeMatchmaker();
        await using var s = await Start(mm);
        var cab = new FakeCab();
        var card = FakeCard.Make(9);
        var (_, pilot) = await cab.Login(s, card);
        var now = DateTimeOffset.UtcNow;
        mm.Rooms[pilot] = new() { FakeMatchmaker.Room(601, "ROOMCODE3", "Ended", now.AddHours(-3), now.AddHours(-1)) };
        mm.Selected[pilot] = 601;
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Null(pre.PreLoadCard.MatchingTag);
    }

    [Fact]
    public async Task Registry_down_still_answers_the_LM_with_status_1_and_no_rooms()
    {
        var mm = new FakeMatchmaker();
        await using var s = await Start(mm);
        var cab = new FakeCab();
        var card = FakeCard.Make(10);
        var (_, pilot) = await cab.Login(s, card);
        mm.Down = true;
        var list = await s.Send(LoadRoom(new FakeCab("FAKELM000001"), card));
        Assert.Equal(1u, list.LoadRoom.Status);
        Assert.False(list.LoadRoom.IsNewCard);
        Assert.Empty(list.LoadRoom.Rooms);
        Assert.Equal(1u, (await s.Send(RegisterRoom(cab, pilot, 501))).RegisterRoom.Status);
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        Assert.Null(pre.PreLoadCard.MatchingTag);
    }

    [Fact]
    public async Task Without_a_registry_LoadRoom_still_works()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(11);
        await cab.Login(s, card);
        var list = await s.Send(LoadRoom(cab, card));
        Assert.Equal(1u, list.LoadRoom.Status);
        Assert.Empty(list.LoadRoom.Rooms);
    }

    /// <summary>
    /// [2026-11-23] Cabs on an extra game port get a routed MatchmakingConfig whose SendMatchingTag was
    /// historically false (RouteTarget default). PreLoadCard must still attach the room from the Client's
    /// active registry, or the cab never shows Custom Match settings.
    /// </summary>
    [Fact]
    public async Task PreLoadCard_on_an_extra_game_port_still_sends_the_selected_room()
    {
        var mm = new FakeMatchmaker();
        await using var s = await Start(mm);
        var cab = new FakeCab();
        var card = FakeCard.Make(12);
        var (_, pilot) = await cab.Login(s, card);
        var now = DateTimeOffset.UtcNow;
        mm.Rooms[pilot] = new() { FakeMatchmaker.Room(701, "ROOMCODE4", "Nice Nature", now.AddHours(-1), now.AddHours(2), tagType: 4) };
        mm.Selected[pilot] = 701;

        s.Ctx.Game.RouteMatchmaking = _ => new MatchmakingConfig
        {
            Label = "Server B",
            MatchUrl = "http://server-b.invalid/match",
            SendMatchingTag = false,
            TimeoutMs = 2500,
        };
        var pre = await s.Ctx.Game.HandleAsync(cab.PreLoad(card), null, "127.0.0.1:28081", "Server B", CancellationToken.None);
        Assert.Equal(Error.Success, pre.Error);
        Assert.False(pre.PreLoadCard.IsNewCard);
        Assert.Equal(701u, pre.PreLoadCard.MatchingTag.Id);
        Assert.Equal("Nice Nature", pre.PreLoadCard.MatchingTag.TagName);
        Assert.Equal(4u, pre.PreLoadCard.MatchingTag.TagType);
    }
}
