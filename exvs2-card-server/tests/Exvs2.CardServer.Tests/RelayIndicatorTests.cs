using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-09 relay indicator] Which players show a "Relay" tag in the Current room and Players views: the matchmaker's
/// per-seat / per-row flag, and the cab's own hook state mapped onto seats by relay slot. Absent means direct or unknown.</summary>
public sealed class RelayIndicatorTests : IDisposable
{
    private const uint Room = 88;
    private const string Cab = "TESTCAB0888";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-relayind-" + Guid.NewGuid().ToString("N"));
    public RelayIndicatorTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static RoomSeat Seat(string? sk, int? slot, bool cpu = false, bool relayed = false) =>
        new(0, false, cpu, "self", null, "P", false, null, 3, "wired", "stable", 0, 0, 0, null, sk) { RelaySlot = slot, Relayed = relayed };

    private static readonly JsonSerializerOptions JsonSerializerDefaults_Web = new(JsonSerializerDefaults.Web);

    private static string Sk(string serial) => SeatKeys.Serial(Room, serial);

    private static HookRelayGrant.State State(string relay, params (int Seat, string How)[] seats) =>
        new(relay, seats.ToDictionary(x => x.Seat, x => x.How));

    // ---------------- room view from the matchmaker ----------------

    private static RoomSnap Parse(string seatsJson) =>
        CurrentRoomClient.Parse(JsonNode.Parse("{\"inRoom\":true,\"room\":{\"roomId\":88,\"mode\":\"mix\",\"crossServer\":false,\"ageSeconds\":3,\"seats\":" + seatsJson + "}}")!.AsObject()).Item2!;

    [Fact]
    public void RoomView_TakesTheRelayFlagAndSlot_AndAnOlderMatchmakerMeansUnknown()
    {
        var snap = Parse("""
            [{"side":0,"you":true,"cpu":false,"home":"self","hidden":false,"bars":4,"connection":"wired","quality":"stable","pk":"0123456789abcdef","sk":"1123456789abcdef","relayed":true,"relaySlot":2},
             {"side":1,"you":false,"cpu":false,"home":"peer","hidden":false,"bars":3,"connection":"wifi","quality":"stable","pk":"2123456789abcdef","sk":"3123456789abcdef","relaySlot":0},
             {"side":1,"you":false,"cpu":true,"home":"cpu","hidden":false,"bars":0,"connection":"unknown","quality":"unknown","relayed":true,"relaySlot":1},
             {"side":1,"you":false,"cpu":false,"home":"peer","hidden":false,"bars":3,"connection":"wifi","quality":"stable","pk":"4123456789abcdef","sk":"5123456789abcdef","relayed":"yes","relaySlot":99}]
            """);
        Assert.True(snap.Seats[0].Relayed);
        Assert.Equal(2, snap.Seats[0].RelaySlot);
        Assert.False(snap.Seats[1].Relayed);               // no flag = direct or unknown
        Assert.Equal(0, snap.Seats[1].RelaySlot);
        Assert.False(snap.Seats[2].Relayed);               // a CPU is never on the relay
        Assert.Null(snap.Seats[2].RelaySlot);
        Assert.False(snap.Seats[3].Relayed);               // not a JSON true
        Assert.Null(snap.Seats[3].RelaySlot);              // outside 0-7
        Assert.Contains("\"relayed\":true", JsonSerializer.Serialize(snap.Seats[0]));
        Assert.DoesNotContain("relayed", JsonSerializer.Serialize(snap.Seats[1]));
        // a stored snapshot never keeps the live mark
        var kept = snap.Seats[0].WithoutLive();
        Assert.False(kept.Relayed);
        Assert.Null(kept.RelaySlot);
    }

    // ---------------- the cab's own hook state, mapped by slot ----------------

    [Fact]
    public void Marked_PutsBothTheCabAndItsRelayedPeerOnTheRelay_AndNobodyElse()
    {
        var seats = new[] { Seat(Sk("A"), 0), Seat(Sk("B"), 1), Seat(Sk("C"), 2), Seat(Sk("D"), 3), Seat(null, 4, cpu: true) };
        // this cab is seat A (slot 0); its hook counts seats from 1: seat 3 = slot 2 (C) goes through the relay, seat 2 = slot 1 (B) is direct, seat 4 = slot 3 (D) is undecided
        var marked = RelaySeatMarks.Marked(seats, new[] { (Sk("A"), (HookRelayGrant.State?)State("ok", (2, "direct"), (3, "relayed"), (4, "pending"))) });
        Assert.Equal(new[] { Sk("A"), Sk("C") }.OrderBy(x => x), marked.OrderBy(x => x));
        // A also relays to seat 4 (slot 3, D); a second cab here (C) relays to seat 2 (slot 1, B)
        marked = RelaySeatMarks.Marked(seats, new (string, HookRelayGrant.State?)[]
        {
            (Sk("A"), State("ok", (4, "relayed"))), (Sk("C"), State("ok", (2, "relayed"))),
        });
        Assert.Equal(4, marked.Count);
        Assert.Contains(Sk("A"), marked); Assert.Contains(Sk("B"), marked); Assert.Contains(Sk("C"), marked); Assert.Contains(Sk("D"), marked);
    }

    [Fact]
    public void Marked_NothingWhenDirect_NoState_OrTheRelayIsNone()
    {
        var seats = new[] { Seat(Sk("A"), 0), Seat(Sk("B"), 1) };
        Assert.Empty(RelaySeatMarks.Marked(seats, new[] { (Sk("A"), (HookRelayGrant.State?)State("ok", (2, "direct"))) }));
        Assert.Empty(RelaySeatMarks.Marked(seats, new[] { (Sk("A"), (HookRelayGrant.State?)null) }));
        Assert.Empty(RelaySeatMarks.Marked(seats, new[] { (Sk("A"), (HookRelayGrant.State?)State("none", (2, "relayed"))) }));   // a leftover file
        Assert.Empty(RelaySeatMarks.Marked(seats, Array.Empty<(string, HookRelayGrant.State?)>()));
    }

    [Fact]
    public void Marked_AMatchmakerWithoutSlots_StillMarksTheCabItself_NeverAGuessedPeer()
    {
        var seats = new[] { Seat(Sk("A"), null), Seat(Sk("B"), null) };
        var marked = RelaySeatMarks.Marked(seats, new[] { (Sk("A"), (HookRelayGrant.State?)State("ok", (2, "relayed"))) });
        Assert.Equal(new[] { Sk("A") }, marked.ToArray());
    }

    [Fact]
    public void LocalCabs_ReadTheStateOfCabsThatAreLiveInThisRoom_Only()
    {
        var now = DateTimeOffset.UtcNow;
        string Folder(string serial, DateTimeOffset at, string? state)
        {
            var d = Path.Combine(_root, "cab-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, HookLiveStats.FileName),
                $"{{\"v\":1,\"ts\":{at.ToUnixTimeMilliseconds()},\"pid\":1,\"phase\":4,\"delay\":4,\"stalls\":0,\"maxRtt\":-1,\"serial\":\"{serial}\",\"peers\":[]}}");
            if (state is not null) File.WriteAllText(Path.Combine(d, HookRelayGrant.StateFileName), state);
            return d;
        }
        var mine = new GameFolderEntry { Id = "a", Name = "cab", Path = Folder(Cab, now, "v=1\r\nrelay=ok\r\nseat2=relayed\r\nseat3=direct\r\n") };
        var otherRoom = new GameFolderEntry { Id = "b", Name = "cab", Path = Folder("OTHERCAB0001", now, "v=1\r\nrelay=ok\r\nseat2=relayed\r\n") };
        var stale = new GameFolderEntry { Id = "c", Name = "cab", Path = Folder(Cab, now.AddMinutes(-5), "v=1\r\nrelay=ok\r\nseat2=relayed\r\n") };
        var noState = new GameFolderEntry { Id = "d", Name = "cab", Path = Folder(Cab, now, null) };
        var keys = new string?[] { Sk(Cab), Sk("PEER0000001") };

        var cabs = RelaySeatMarks.LocalCabs(Room, new[] { mine, otherRoom, stale }, keys, now);
        var only = Assert.Single(cabs);
        Assert.Equal(Sk(Cab), only.OwnSk);
        Assert.Equal("relayed", only.State!.Seats[2]);
        Assert.Equal("direct", only.State.Seats[3]);
        Assert.Equal(1, only.State.Relayed);
        Assert.Null(Assert.Single(RelaySeatMarks.LocalCabs(Room, new[] { noState }, keys, now)).State);   // live but no state file
        Assert.Empty(RelaySeatMarks.LocalCabs(Room, new[] { mine }, Array.Empty<string?>(), now));
        Assert.Empty(RelaySeatMarks.LocalCabs(0, new[] { mine }, keys, now));
    }

    // ---------------- Players view from the matchmaker ----------------

    [Fact]
    public void PlayerRow_RelayedOnlyForAPlayerInAMatch_AndOlderMatchmakersSendNothing()
    {
        var row = PlayerListClient.Clean(JsonNode.Parse("""{"name":"A","state":"inMatch","connection":"wired","quality":"stable","relayed":true}""")!.AsObject());
        Assert.True(row.Relayed);
        Assert.Contains("\"relayed\":true", JsonSerializer.Serialize(row, JsonSerializerDefaults_Web));
        var searching = PlayerListClient.Clean(JsonNode.Parse("""{"name":"B","state":"searching","connection":"wired","quality":"stable","relayed":true}""")!.AsObject());
        Assert.False(searching.Relayed);
        var old = PlayerListClient.Clean(JsonNode.Parse("""{"name":"C","state":"inMatch","connection":"wired","quality":"stable"}""")!.AsObject());
        Assert.False(old.Relayed);
        Assert.DoesNotContain("relayed", JsonSerializer.Serialize(old, JsonSerializerDefaults_Web));
        var bogus = PlayerListClient.Clean(JsonNode.Parse("""{"name":"D","state":"inMatch","connection":"wired","quality":"stable","relayed":"yes"}""")!.AsObject());
        Assert.False(bogus.Relayed);
    }

    // ---------------- words on the page ----------------

    [Fact]
    public void TheTagAndItsTooltip_AreInEveryLanguage_AndBothPagesUseTheSameWords()
    {
        const string tip = "Connected through the server relay";
        foreach (var loc in new[] { "en", "ja", "zh-Hant", "zh-Hans", "ko" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.False(string.IsNullOrWhiteSpace(t["room.connected_through_the_server_relay"]));
            Assert.False(string.IsNullOrWhiteSpace(t["common.relay"]));
            if (loc != "en") Assert.NotEqual(tip, t["room.connected_through_the_server_relay"]);
        }
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("i18n.en.json")!))!;
        Assert.Equal(tip, en["room.connected_through_the_server_relay"]);
        Assert.Equal("Relay", en["common.relay"]);
        foreach (var js in new[] { "room.js", "parity.js" })
        {
            var src = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(js)!);
            Assert.Contains($"title: \"{tip}\", text: \"Relay\"", src);
        }
    }

    // ---------------- reporting this Client's own cabs to the matchmakers ----------------

    [Fact]
    public void Reports_NameEachCabWithAGrantAndTheSlotsItRelaysTo_AndNothingElse()
    {
        var reports = RelaySeatMarks.Reports(new (string, HookRelayGrant.State?)[]
        {
            (Sk("A"), State("ok", (2, "relayed"), (4, "relayed"), (3, "direct"))),   // seats 2 and 4 = slots 1 and 3
            (Sk("B"), State("waiting")),                                              // has a grant, nothing relayed: an empty report clears the old one
            (Sk("C"), State("none", (2, "relayed"))),                                 // no grant (a leftover file): nothing to say
            (Sk("D"), null),                                                          // no state file
            (Sk("E"), State("ok", (9, "relayed"), (0, "relayed"))),                   // seat numbers outside 1-8 never become slots
        });
        Assert.Equal(3, reports.Count);
        Assert.Equal(new[] { 1, 3 }, reports.Single(r => r.Sk == Sk("A")).Slots);
        Assert.Empty(reports.Single(r => r.Sk == Sk("B")).Slots);
        Assert.Empty(reports.Single(r => r.Sk == Sk("E")).Slots);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body; public string? Path;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    [Fact]
    public async Task ThePingBody_CarriesRelayReportsOnlyWhenThereAreSome_SoOlderServersSeeTheSameBodyAsBefore()
    {
        var cap = new Capture();
        var client = new CurrentRoomClient(cap);
        var seats = new[] { ("0123456789abcdef", 40, (int?)60) };
        var live = new[] { ("1123456789abcdef", new SeatLiveShared(4, 3, 1, 2, null)) };

        Assert.True(await client.ReportPingsAsync("http://matchmaker.invalid:1", "secret", Room, seats, CancellationToken.None, live));
        Assert.Equal("/tag/room/ping", cap.Path);
        var plain = JsonNode.Parse(cap.Body!)!.AsObject();
        Assert.DoesNotContain("relay", cap.Body!);
        Assert.Single(plain["self"]!.AsArray());

        var relay = new[] { ("1123456789abcdef", (IReadOnlyList<int>)new[] { 1, 3, 3, 9 }), ("2123456789abcdef", (IReadOnlyList<int>)Array.Empty<int>()) };
        Assert.True(await client.ReportPingsAsync("http://matchmaker.invalid:1", "secret", Room, seats, CancellationToken.None, live, relay));
        var body = JsonNode.Parse(cap.Body!)!.AsObject();
        var self = body["self"]!.AsArray();
        Assert.Equal(3, self.Count);                                     // the cab's numbers, plus one relay row per cab
        Assert.Null(self[0]!["kind"]);                                   // numbers keep their old shape
        Assert.Equal("relay", (string?)self[1]!["kind"]);
        Assert.Equal("[1,3]", self[1]!["slots"]!.ToJsonString());        // slot numbers only, deduplicated, 0-7
        Assert.Equal("[]", self[2]!["slots"]!.ToJsonString());
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", cap.Body!);            // never an address

        // a Client with only relay data still reports it
        Assert.True(await client.ReportPingsAsync("http://matchmaker.invalid:1", "secret", Room, Array.Empty<(string, int, int?)>(), CancellationToken.None, null, relay));
        Assert.Equal(2, JsonNode.Parse(cap.Body!)!["self"]!.AsArray().Count);
    }
}
