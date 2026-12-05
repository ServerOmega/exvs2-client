using System.Net;
using System.Text;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Stats;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Import coverage: sections the game has no field for are shown read-only (or used by a feature). Synthetic data.</summary>
public class OldServerDataTests
{
    [Fact]
    public async Task Kept_sections_are_listed_without_ids_and_old_room_setting_seeds_new_rooms()
    {
        await using var c = await TestClient.Start();
        using var f = new LegacyFixture();
        var a = FakeCard.Make(2601);
        var la = f.AddCard(a, "ALPHA", 4, 2, battles: 0);
        f.Exec($"""
            CREATE TABLE exvs2ob_opening_message (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), MessageId INTEGER, CreateTime TEXT, ClientIp TEXT);
            INSERT INTO exvs2ob_opening_message(CardId, MessageId, CreateTime, ClientIp) VALUES({la}, 77, '2026-01-01', '10.9.8.7');
            CREATE TABLE exvs2ob_user_private_match_room_setting (PrivateMatchRoomSettingId INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), EnablePrivateMatch INTEGER, IsPrivateMatchHost INTEGER, ParticipatedPrivateRoomId INTEGER);
            INSERT INTO exvs2ob_user_private_match_room_setting(CardId, EnablePrivateMatch, IsPrivateMatchHost, ParticipatedPrivateRoomId) VALUES({la}, 1, 1, 0);
            """);
        var preview = await (await c.PostRaw("api/op/import", new { path = f.DbPath, serverId = 1 })).Content.ReadAsStringAsync();
        Assert.Contains("Stats page", preview);                                    // per-suit PvP stats are used now
        Assert.Contains("Old server data", preview);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var id = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!.CardId;

        var old = new OldServerData(c.Rt.Server!.Context.Db);
        var msg = old.Sections(id).Single(s => s.Name == "Messages (opening)");
        Assert.Equal(1, msg.Rows);
        Assert.Equal(new[] { "MessageId" }, msg.Columns);                          // no Id, CardId, time or address
        Assert.Equal("77", msg.Sample[0][0]);
        Assert.Contains(old.Sections(id), s => s.Name == "Per-suit PvP stats" && s.UsedIn.Contains("Stats page"));
        Assert.Contains(old.Sections(id), s => s.Name == "Private match room settings" && s.UsedIn.Contains("custom room"));
        Assert.Null(old.Room(id));                                                 // no room row in this fixture

        // owner only: the operator (this PC) is refused
        var r = await c.Http.GetAsync("api/card/oldserver");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Contains("/api/card/oldserver", Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("cardedit.js")!));
        Assert.Contains("/api/card/oldserver", Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("rooms.js")!));
    }

    [Fact]
    public async Task Old_private_room_becomes_the_new_room_defaults()
    {
        await using var c = await TestClient.Start();
        using var f = new LegacyFixture();
        var a = FakeCard.Make(2602);
        var la = f.AddCard(a, "BRAVO", 1, 1, battles: 0);
        f.Exec($"""
            CREATE TABLE exvs2ob_user_private_match_room_setting (PrivateMatchRoomSettingId INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), EnablePrivateMatch INTEGER, IsPrivateMatchHost INTEGER, ParticipatedPrivateRoomId INTEGER);
            INSERT INTO exvs2ob_user_private_match_room_setting(CardId, EnablePrivateMatch, IsPrivateMatchHost, ParticipatedPrivateRoomId) VALUES({la}, 1, 1, 0);
            CREATE TABLE exvs2ob_private_match_room (Id INTEGER PRIMARY KEY AUTOINCREMENT, PrivateMatchRoomSettingId INTEGER NOT NULL REFERENCES exvs2ob_user_private_match_room_setting(PrivateMatchRoomSettingId), TagName TEXT, TagType INTEGER, MatchingType INTEGER, MatchingAttribute INTEGER, RuleType INTEGER, SelectableMsIds TEXT, RevengeFlag INTEGER);
            INSERT INTO exvs2ob_private_match_room(PrivateMatchRoomSettingId, TagName, TagType, MatchingType, MatchingAttribute, RuleType, SelectableMsIds, RevengeFlag) VALUES(1, 'Friday 2v2', 4, 2, 0, 0, '', 0);
            """);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var id = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!.CardId;
        Assert.Equal(new RoomDefaults("Friday 2v2", "public", "team"), new OldServerData(c.Rt.Server!.Context.Db).Room(id));
    }
}
