using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class LivePeerLinkHealthTests : IDisposable
{
    private const uint Room = 42;
    private readonly string _root = Directory.CreateTempSubdirectory("live-peer-links-").FullName;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static RoomSeat Seat(string serial, string name, bool hidden = false) =>
        new(1, false, false, "peer", "Server", name, hidden, "NA", 4, "wired", "stable", 0, 0, 0,
            null, SeatKeys.Serial(Room, serial));
    private static RoomSnap Snap(params RoomSeat[] seats) => new(Room, "mix", false, "Server", 2, seats);
    public void Dispose() => Directory.Delete(_root, true);

    private GameFolderEntry File(string name, string own, int rtt, int jitter, float loss, int phase = 4,
        DateTimeOffset? at = null, string source = "pkt")
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        System.IO.File.WriteAllText(Path.Combine(path, HookLiveStats.FileName), JsonSerializer.Serialize(new
        {
            v = 1, ts = (at ?? Now).ToUnixTimeMilliseconds(), phase, serial = own,
            peers = new object[] { new { s = "REMOTE0001", rtt, max = rtt + jitter, jit = jitter, loss, src = source, n = 30 } },
        }));
        return new GameFolderEntry { Name = name, Path = path };
    }

    [Fact]
    public void Older_hooks_keep_each_observers_metrics_separate_without_claiming_late_inputs()
    {
        var a = File("a", "LOCAL0001", 40, 4, 0);
        var b = File("b", "LOCAL0002", 150, 25, 2);
        var room = Snap(Seat("LOCAL0001", "LOCAL A"), Seat("LOCAL0002", "LOCAL B"), Seat("REMOTE0001", "REMOTE"));
        var links = LivePeerLinkHealth.Collect(room, new[] { a, b }, Now.AddSeconds(-2), Now);
        Assert.Equal(2, links.Count);
        Assert.Equal(new int?[] { 40, 150 }, links.Select(l => l.RttMs));
        Assert.Equal(new[] { "LOCAL A", "LOCAL B" }, links.Select(l => l.Observer));
        Assert.All(links, l =>
        {
            Assert.Equal("REMOTE", l.Player);
            Assert.Null(l.WaitedFrames);
            Assert.False(l.LateInputsAvailable);
            Assert.False(l.Lagging);
        });
        var json = JsonSerializer.Serialize(links);
        Assert.DoesNotContain("REMOTE0001", json);
        Assert.DoesNotContain("LOCAL000", json);
        Assert.DoesNotContain("Serial", json);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(8, 4)]
    [InlineData(0, 3)]
    [InlineData(0, 5)]
    public void Only_fresh_battle_samples_from_the_current_room_are_used(int age, int phase)
    {
        var folder = File("a", "LOCAL0001", 40, 4, 0, phase, Now.AddSeconds(-age));
        var room = Snap(Seat("LOCAL0001", "LOCAL"), Seat("REMOTE0001", "REMOTE"));
        var links = LivePeerLinkHealth.Collect(room, new[] { folder }, Now.AddSeconds(-2), Now);
        Assert.Equal(age == 0 && phase == 4 ? 1 : 0, links.Count);
        Assert.Empty(LivePeerLinkHealth.Collect(room, new[] { folder }, Now.AddSeconds(1), Now));
        Assert.Empty(LivePeerLinkHealth.Collect(Snap(Seat("OTHER0001", "OTHER"), Seat("REMOTE0001", "REMOTE")),
            new[] { folder }, Now.AddSeconds(-2), Now));
    }

    [Fact]
    public void Duplicate_identity_is_not_named_and_hidden_names_are_never_leaked()
    {
        var folder = File("a", "LOCAL0001", 40, 4, 0);
        var room = Snap(Seat("LOCAL0001", "LOCAL"), Seat("REMOTE0001", "SECRET", true));
        Assert.Equal("Hidden player", Assert.Single(LivePeerLinkHealth.Collect(room, new[] { folder }, Now.AddSeconds(-2), Now)).Player);
        var duplicate = room with { Seats = room.Seats.Append(Seat("REMOTE0001", "IMPOSTOR")).ToArray() };
        Assert.Empty(LivePeerLinkHealth.Collect(duplicate, new[] { folder }, Now.AddSeconds(-2), Now));
    }

    [Fact]
    public void Setup_ping_is_not_shown_as_live_gameplay_rtt()
    {
        var folder = File("a", "LOCAL0001", 40, 4, 0, source: "game");
        var room = Snap(Seat("LOCAL0001", "LOCAL"), Seat("REMOTE0001", "REMOTE"));
        var link = Assert.Single(LivePeerLinkHealth.Collect(room, new[] { folder }, Now.AddSeconds(-2), Now));
        Assert.Null(link.RttMs);
        Assert.Null(link.JitterMs);
        Assert.Null(link.LossPercent);
    }

    private GameFolderEntry HealthFile(DateTimeOffset at, long unrescued = 0, long rescued = 0, string mapping = "exact",
        string identity = "serial", int battle = 1, int pid = 123)
    {
        var path = Path.Combine(_root, "health");
        Directory.CreateDirectory(path);
        var root = new
        {
            v = 1, pid, ts = at.ToUnixTimeMilliseconds(), phase = 4, serial = "LOCAL0001", peers = Array.Empty<object>(),
            lh = new
            {
                lv = 1, room = "00000000000000ab", bat = battle, bst = Now.AddSeconds(-1).ToUnixTimeMilliseconds(), fr = 100000,
                peers = new[] { new
                {
                    h = "1234abcd", idq = identity, s = "REMOTE0001", seat = 2, path = "punched",
                    rtt = 51, rtt3 = 49, jit = 4.5, n = 50, loss = 0.25,
                    pad = 1055000000L, pm = mapping, w = rescued + unrescued, wr = rescued, wu = unrescued,
                    l1 = rescued + unrescued, l2 = 0, l3 = 0,
                } },
            },
        };
        System.IO.File.WriteAllText(Path.Combine(path, HookLiveStats.FileName), JsonSerializer.Serialize(root));
        return new GameFolderEntry { Name = "Health", Path = path };
    }

    private static RoomSnap HealthRoom() => Snap(
        Seat("LOCAL0001", "LOCAL") with { RelaySlot = 0 },
        Seat("REMOTE0001", "REMOTE") with { RelaySlot = 1 });
    private static RelayGrantInfo[] Grants() => new[]
    {
        new RelayGrantInfo(Room, SeatKeys.Serial(Room, "LOCAL0001"), "v=1\nsession=00000000000000AB\n"),
    };

    [Fact]
    public void Live_contract_uses_exact_session_identity_and_separates_rescued_waits()
    {
        var folder = HealthFile(Now, 900, 12);
        var link = Assert.Single(LivePeerLinkHealth.Collect(HealthRoom(), new[] { folder }, Now.AddSeconds(-2), Now,
            new(), Grants()));
        Assert.True(link.DiagnosticsAvailable);
        Assert.True(link.LateInputsAvailable);
        Assert.Equal(49, link.RttMs);
        Assert.Equal(4.5, link.JitterMs);
        Assert.Equal(0.25, link.LossPercent);
        Assert.Equal(912, link.WaitedFrames);
        Assert.Equal(12, link.RescuedFrames);
        Assert.Equal(900, link.UnrescuedFrames);
        Assert.False(link.Lagging); // no baseline: do not treat historical totals as a current warning
        Assert.Null(link.RecentUnrescuedFrames);
        Assert.Empty(LivePeerLinkHealth.Collect(HealthRoom(), new[] { folder }, Now.AddSeconds(-2), Now, new(),
            new[] { Grants()[0] with { Grant = "v=1\nsession=00000000000000ac\n" } }));
        var text = JsonSerializer.Serialize(link);
        Assert.DoesNotContain("1234abcd", text);
        Assert.DoesNotContain("1055000000", text);
        Assert.DoesNotContain("00000000000000ab", text);
    }

    [Fact]
    public void Warning_uses_recent_unrescued_growth_and_resets_on_battle_process_counter_or_mapping_change()
    {
        var tracker = new LivePeerLinkHealth.Tracker();
        LivePeerLinkHealth.Link Read(double seconds, long unrescued, long rescued, int battle = 1, int pid = 123, string mapping = "exact")
        {
            var at = Now.AddSeconds(seconds);
            var folder = HealthFile(at, unrescued, rescued, mapping, battle: battle, pid: pid);
            return Assert.Single(LivePeerLinkHealth.Collect(HealthRoom(), new[] { folder }, Now.AddSeconds(-2), at, tracker, Grants()));
        }
        Assert.False(Read(0, 900, 0).Lagging);
        Assert.False(Read(1, 900, 200).Lagging);
        Assert.False(Read(3, 900, 300).Lagging); // all growth was rescued
        Assert.True(Read(4, 940, 300).Lagging);
        Assert.False(Read(5, 2000, 0, battle: 2).Lagging);
        Assert.False(Read(6, 3000, 0, pid: 124).Lagging);
        Assert.False(Read(7, 4000, 0, mapping: "corr").Lagging);
        Assert.False(Read(8, 1, 0).Lagging); // counter reset cannot be a spike
        Assert.False(Read(20, 900, 0).Lagging); // a polling gap cannot be treated as a recent 3-second window
    }

    [Theory]
    [InlineData("serial", true)]
    [InlineData("seat", true)]
    [InlineData("none", false)]
    [InlineData("guess", false)]
    public void Named_players_require_strict_endpoint_identity(string identity, bool accepted)
    {
        var folder = HealthFile(Now, identity: identity);
        var links = LivePeerLinkHealth.Collect(HealthRoom(), new[] { folder }, Now.AddSeconds(-2), Now, new(), Grants());
        Assert.Equal(accepted ? 1 : 0, links.Count);
        var noSlots = HealthRoom() with { Seats = HealthRoom().Seats.Select(s => s with { RelaySlot = null }).ToArray() };
        if (identity == "seat")
            Assert.Empty(LivePeerLinkHealth.Collect(noSlots, new[] { folder }, Now.AddSeconds(-2), Now, new(), Grants()));
    }

    [Theory]
    [InlineData("w", -1)]
    [InlineData("w", 999)]
    [InlineData("wu", 999)]
    [InlineData("pad", 4294967295L)]
    public void Malformed_waits_are_not_zeroes_or_late_input_warnings(string field, long value)
    {
        var folder = HealthFile(Now, 50);
        var path = Path.Combine(folder.Path, HookLiveStats.FileName);
        var json = JsonNode.Parse(System.IO.File.ReadAllText(path))!;
        json["lh"]!["peers"]![0]![field] = value;
        System.IO.File.WriteAllText(path, json.ToJsonString());
        var link = Assert.Single(LivePeerLinkHealth.Collect(HealthRoom(), new[] { folder }, Now.AddSeconds(-2), Now, new(), Grants()));
        Assert.Null(link.WaitedFrames);
        Assert.False(link.LateInputsAvailable);
        Assert.False(link.Lagging);
        Assert.Equal(49, link.RttMs);
    }

    [Fact]
    public async Task Current_room_exposes_and_clears_the_directional_warning_only_while_live()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var card = await CurrentRoomTests.MakeCard(c, 578, "LOCAL");
        var folder = HealthFile(Now, 900);
        System.IO.File.WriteAllBytes(Path.Combine(folder.Path, "vsac29_Release.exe"), new byte[] { 0 });
        System.IO.File.WriteAllText(Path.Combine(folder.Path, "config.ini"), "[config]\r\nserial=LOCAL0001\r\n");
        c.Rt.Games.Add(folder.Path, folder.Name);
        var watch = c.Rt.Parity.Room;
        watch.Now = () => Now;
        watch.Apply(card.Id, RoomAnswer.InRoom, HealthRoom(), Now.AddSeconds(-2));
        void NoGrant()
        {
            var path = Path.Combine(folder.Path, HookLiveStats.FileName);
            var json = JsonNode.Parse(System.IO.File.ReadAllText(path))!;
            json["lh"]!.AsObject().Remove("room");
            System.IO.File.WriteAllText(path, json.ToJsonString());
        }
        NoGrant();
        var first = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.False(first["peerLinks"]![0]!["lagging"]!.GetValue<bool>());
        HealthFile(Now.AddSeconds(3), 950);
        NoGrant();
        watch.Now = () => Now.AddSeconds(3);
        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("REMOTE", room["peerLinks"]![0]!["player"]!.GetValue<string>());
        Assert.True(room["peerLinks"]![0]!["lagging"]!.GetValue<bool>());
        Assert.Equal(50, room["peerLinks"]![0]!["recentUnrescuedFrames"]!.GetValue<int>());
        Assert.DoesNotContain("REMOTE0001", room["peerLinks"]!.ToJsonString());
        watch.Apply(card.Id, RoomAnswer.NotInRoom, null, Now.AddSeconds(4));
        Assert.Empty((await c.Get("api/room/current"))["rooms"]![0]!["peerLinks"]!.AsArray());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void Unknown_schema_version_is_not_used_for_late_attribution(int version)
    {
        var folder = HealthFile(Now, 50);
        var path = Path.Combine(folder.Path, HookLiveStats.FileName);
        var json = JsonNode.Parse(System.IO.File.ReadAllText(path))!;
        json["lh"]!["lv"] = version;
        System.IO.File.WriteAllText(path, json.ToJsonString());
        Assert.Empty(LivePeerLinkHealth.Collect(HealthRoom(), new[] { folder }, Now.AddSeconds(-2), Now, new(), Grants()));
    }

    [Fact]
    public void Peer_health_text_is_localized_in_every_supported_locale()
    {
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(ClientWeb.Asset("i18n.en.json")!)!;
        foreach (var language in new[] { "ja", "ko", "zh-Hans", "zh-Hant", "es", "pt" })
        {
            var table = JsonSerializer.Deserialize<Dictionary<string, string>>(ClientWeb.Asset($"i18n.{language}.json")!)!;
            foreach (var key in en.Keys.Where(k => k.StartsWith("room.peer_links_", StringComparison.Ordinal)))
            {
                Assert.False(string.IsNullOrWhiteSpace(table[key]));
                Assert.NotEqual(en[key], table[key]);
            }
        }

    }

    [Theory]
    [InlineData("duplicate-hash")]
    [InlineData("duplicate-seat")]
    [InlineData("conflicting-slot")]
    [InlineData("old-battle")]
    [InlineData("no-session-seat")]
    public void Ambiguous_or_wrong_battle_mappings_never_produce_a_named_link(string kind)
    {
        var folder = HealthFile(Now, 50, identity: kind == "no-session-seat" ? "seat" : "serial");
        var path = Path.Combine(folder.Path, HookLiveStats.FileName);
        var json = JsonNode.Parse(System.IO.File.ReadAllText(path))!;
        var room = HealthRoom();
        if (kind == "duplicate-hash") json["lh"]!["peers"]!.AsArray().Add(json["lh"]!["peers"]![0]!.DeepClone());
        if (kind == "duplicate-seat") room = room with { Seats = room.Seats.Append(room.Seats[1]).ToArray() };
        if (kind == "conflicting-slot") json["lh"]!["peers"]![0]!["seat"] = 1;
        if (kind == "old-battle") json["lh"]!["bst"] = Now.AddMinutes(-1).ToUnixTimeMilliseconds();
        if (kind == "no-session-seat") json["lh"]!.AsObject().Remove("room");
        System.IO.File.WriteAllText(path, json.ToJsonString());
        Assert.Empty(LivePeerLinkHealth.Collect(room, new[] { folder }, Now.AddSeconds(-2), Now, new(), Grants()));
    }

    [Theory]
    [InlineData("ABC", true)]
    [InlineData("CAB.01-A_2", true)]
    [InlineData("  REM01  ", true)]
    [InlineData("AB", false)]
    [InlineData("BAD SERIAL", false)]
    public void Hook_link_health_accepts_short_dotted_and_trimmed_serials(string rawSerial, bool valid)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            v = 1, pid = 42, ts = Now.ToUnixTimeMilliseconds(), phase = 4,
            lh = new
            {
                lv = 1, bat = 1, bst = Now.AddSeconds(-5).ToUnixTimeMilliseconds(), fr = 300,
                peers = new object[] { new { h = "01234567", idq = "serial", s = rawSerial, n = 10, rtt = 25, path = "direct" } },
            },
        }))!.AsObject();
        var snap = HookLinkHealth.Parse(json);
        Assert.NotNull(snap);
        if (valid) Assert.Equal(rawSerial.Trim(), Assert.Single(snap!.Peers).Serial);
        else Assert.Empty(snap!.Peers);
    }
}
