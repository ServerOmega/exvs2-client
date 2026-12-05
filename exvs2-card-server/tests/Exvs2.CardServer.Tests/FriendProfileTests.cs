using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23] Friends / requests / blocked / Teams open a profile by pilot ID: this Client's card for that pilot,
/// else the profile key a remembered room showed for the pilot (re-checked with the matchmaker), else "not shared".
/// Never a card id, chip id or access code in the reply; the pilot is only a lookup. Synthetic players only.</summary>
public class FriendProfileTests
{
    private const string RemoteKey = "abcdefabcdefabcdefabcdefabcdef01";
    private const string OtherKey = "abcdefabcdefabcdefabcdefabcdef02";
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    private sealed class ProfileMm : HttpMessageHandler
    {
        public List<string> Paths { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add(path);
            HttpResponseMessage J(string s, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
            if (path.EndsWith("/players")) return Task.FromResult(J("""{"players":[]}"""));
            if (path == "/tag/profile/" + RemoteKey && r.Headers.Contains("X-Tag-Secret"))
                return Task.FromResult(J($$$"""{"ok":true,"profile":{"key":"{{{RemoteKey}}}","name":"FAR","level":222,"cardId":12345}}"""));
            if (path.StartsWith("/tag/profile/")) return Task.FromResult(J("""{"ok":false}""", HttpStatusCode.NotFound));
            return Task.FromResult(J("""{"ok":true}"""));
        }
    }

    private static RoomSeat Seat(uint room, uint pilot, string? name, string? key, bool hidden = false) =>
        new RoomSeat(2, false, false, "peer", "Server B", name, hidden, "EU", 2, "wifi", "stable", 0, 0, 0, SeatKeys.Pilot(room, pilot), null) { ProfileKey = key };

    [Fact]
    public void Remembered_rooms_map_a_pilot_to_its_profile_key_but_not_hidden_or_ambiguous_ones()
    {
        var s = new RoomSnapshotStore(null);
        var now = DateTimeOffset.UtcNow;
        s.Note(new RoomSnap(71001, "free", true, "Server A", 4, new[] { Seat(71001, 9101, "FAR", RemoteKey), Seat(71001, 9102, "SHY", OtherKey, hidden: true) }), now);
        s.Note(new RoomSnap(71002, "free", true, "Server A", 4, new[] { Seat(71002, 9103, "TWO", RemoteKey), Seat(71002, 9104, null, null) }), now);
        s.Note(new RoomSnap(71003, "free", true, "Server A", 4, new[] { Seat(71003, 9103, "TWO", OtherKey) }), now);
        Assert.Equal(RemoteKey, s.KeyByPilot(9101));
        Assert.Null(s.KeyByPilot(9102));   // hidden seat
        Assert.Null(s.KeyByPilot(9103));   // two different keys for one pilot: no guess
        Assert.Null(s.KeyByPilot(9104));   // not sharing
        Assert.Null(s.KeyByPilot(9999));
        Assert.Null(s.KeyByPilot(0));
    }

    [Fact]
    public async Task Profile_by_pilot_opens_the_right_card_even_with_duplicate_names()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var mm = new ProfileMm();
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Parity.AnswerProbes = false;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 861, "TWIN");
        var b = await CurrentRoomTests.MakeCard(c, 862, "TWIN");
        var keyA = CardKeys.FromKey(ctx.Cards.FindById(a.Id)!.Key).ProfileKey;
        var keyB = CardKeys.FromKey(ctx.Cards.FindById(b.Id)!.Key).ProfileKey;

        // the name alone is ambiguous; the pilot picks the card (also when the name rides along)
        Assert.False((await c.Get("api/profile?name=TWIN"))["found"]!.GetValue<bool>());
        var pa = await c.Get($"api/profile?pilot={a.Pilot}&name=TWIN");
        Assert.Equal("local", pa["source"]!.GetValue<string>());
        Assert.Equal(keyA, pa["key"]!.GetValue<string>());
        Assert.Equal(keyB, (await c.Get($"api/profile?pilot={b.Pilot}"))["key"]!.GetValue<string>());

        // privacy: no ids in the reply, and a card that stopped sharing shows the basics only
        var json = pa.ToJsonString();
        foreach (var bad in new[] { "pilotId", "cardId", "\"pilot\"", a.Pilot.ToString(), a.Uid }) Assert.DoesNotContain(bad, json, StringComparison.OrdinalIgnoreCase);
        c.Rt.Parity.Share.Set(a.Id, false);
        var off = await c.Get($"api/profile?pilot={a.Pilot}");
        Assert.True(off["found"]!.GetValue<bool>());
        Assert.False(off["shared"]!.GetValue<bool>());
        Assert.Null(off["level"]);
    }

    [Fact]
    public async Task Profile_by_pilot_uses_the_remembered_room_key_else_says_not_shared()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var mm = new ProfileMm();
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Parity.AnswerProbes = false;
        var now = DateTimeOffset.UtcNow;
        c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(72001, "free", true, "Server A", 4,
            new[] { Seat(72001, 9201, "FAR", RemoteKey), Seat(72001, 9202, "SHY", OtherKey, hidden: true) }), now);

        // a friend on another Client: no card here, a room showed their key → the matchmaker's shared profile
        var far = await c.Get("api/profile?pilot=9201");
        Assert.True(far["found"]!.GetValue<bool>());
        Assert.Equal("server", far["source"]!.GetValue<string>());
        Assert.Equal(222, far["level"]!.GetValue<int>());
        Assert.DoesNotContain("9201", far.ToJsonString());
        Assert.DoesNotContain("12345", far.ToJsonString());
        lock (mm.Paths) Assert.Contains("/tag/profile/" + RemoteKey, mm.Paths);

        // hidden in that room, or never seen ("Pilot N" rows): a clean not-found, not an error, and no key leaked
        foreach (var p in new[] { "9202", "9999" })
        {
            var none = await c.Get("api/profile?pilot=" + p);
            Assert.False(none["found"]!.GetValue<bool>());
            Assert.DoesNotContain(OtherKey, none.ToJsonString());
        }
        lock (mm.Paths) Assert.DoesNotContain("/tag/profile/" + OtherKey, mm.Paths);

        // junk or zero pilot with nothing else: "pick a player"
        foreach (var q in new[] { "pilot=0", "pilot=abc", "pilot=-5" })
            Assert.Equal(HttpStatusCode.BadRequest, (await c.Http.GetAsync("api/profile?" + q)).StatusCode);
    }

    private static OwnerSession Session(long cardId) => new() { Id = "test", CardId = cardId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };

    [Fact]
    public async Task Friends_list_rows_carry_the_profile_key_when_known()
    {
        var mm = new FakeMatchmaker();
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.Label = "test-mm";
        cfg.Matchmaking.TagUrl = "http://matchmaker.invalid/tag";
        await using var s = await TestServer.Start(cfg, tagSecret: FakeMatchmaker.Secret, matchmaker: mm);
        var (_, pa) = await new FakeCab().Login(s, FakeCard.Make(43));
        var (_, pb) = await new FakeCab("PCB000000002").Login(s, FakeCard.Make(44));
        long a = s.Ctx.Cards.FindByPilot(pa)!.CardId, b = s.Ctx.Cards.FindByPilot(pb)!.CardId;
        s.Ctx.Cards.EndSessions(a); s.Ctx.Cards.EndSessions(b);
        var keyB = CardKeys.FromKey(s.Ctx.Cards.FindById(b)!.Key).ProfileKey;
        mm.FriendPairs.Add((pa, pb));
        mm.FriendPairs.Add((pa, 9301));   // on another Client, seen in a room
        mm.FriendPairs.Add((pa, 9302));   // never seen: "Pilot 9302"

        var f = new ClientFriends.Friends(s.Ctx.Cards, s.Ctx.Rooms, s.Ctx.Rooms as IFriendsRegistry, p => p == 9301 ? RemoteKey : null);
        var page = JsonNode.Parse(JsonSerializer.Serialize(await f.List(Session(a), "friends", null, 1, default), new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        var items = page["page"]!["items"]!.AsArray();
        string? Key(uint p) => items.Single(x => x!["pilotId"]!.GetValue<uint>() == p)!["profileKey"]?.GetValue<string>();
        Assert.Equal(keyB, Key(pb));
        Assert.Equal(RemoteKey, Key(9301));
        Assert.Null(Key(9302));
        var json = page.ToJsonString();
        foreach (var bad in new[] { "cardId", "chipId", "accessCode" }) Assert.DoesNotContain(bad, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_profile_key_sent_by_the_matchmaker_is_kept_only_when_valid()
    {
        var page = FriendOps.Page(JsonNode.Parse($$$"""{"items":[{"pilotId":5,"name":"A","profileKey":"{{{RemoteKey}}}"},{"pilotId":6,"name":"B","profileKey":"../etc"}]}"""), "friends")!;
        Assert.Equal(RemoteKey, page.Items[0].ProfileKey);
        Assert.Null(page.Items[1].ProfileKey);

        var withFav = FriendOps.Page(JsonNode.Parse("""{"items":[{"pilotId":7,"name":"Amuro","kind":"friend","favMsId":2202,"favName":"Strike","classId":3,"grade":8}]}"""), "friends")!;
        Assert.Equal(2202u, withFav.Items[0].FavMsId);
        Assert.Equal("Strike", withFav.Items[0].FavName);
        Assert.Equal(3u, withFav.Items[0].ClassId);
        Assert.Equal(8u, withFav.Items[0].Grade);
    }

    [Fact]
    public void Ui_opens_friends_requests_blocked_and_team_partners_by_pilot()
    {
        var social = Asset("social.js");
        Assert.Contains("const friendName = (x) =>", social);
        Assert.Contains("\"data-ppilot\": x.pilotId ? String(x.pilotId) : null", social);
        Assert.Contains("\"data-pkey\": x.profileKey || null", social);
        Assert.Contains("\"data-pname\": real || null", social);   // "Pilot N" is never looked up as a name
        Assert.Contains("\"data-ppilot\": x.partnerId ? String(x.partnerId) : null", social);
        Assert.DoesNotContain("\"data-pname\": x.name || (\"Pilot \" + x.pilotId)", social);
        var app = Asset("app.js");
        Assert.Contains("[data-ppilot]:not([data-ppilot=''])", app);
        Assert.Contains("q.set(\"pilot\", String(pilot))", app);
        Assert.Contains("profileView(p, name || label)", app);
    }
}
