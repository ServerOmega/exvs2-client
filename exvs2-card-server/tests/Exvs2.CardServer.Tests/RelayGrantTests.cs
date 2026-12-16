using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-09 relay fallback] The relay grant the Client passes from the room view to each cab's hook.</summary>
public class RelayGrantTests
{
    private const string Grant = "v=1\nrelay=198.51.100.1:28093\nsession=0123456789abcdef\nslot=0\nkey=000102030405060708090a0b0c0d0e0f\nexpires=4000000000\npeer=1,12,203.0.113.2:50000\n";

    private static string Cab(string serial, string? hookIni = null)
    {
        var d = Path.Combine(Path.GetTempPath(), "relaygrant-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, GameFolderService.ConfigIni), $"[config]\r\nserial={serial}\r\n");
        if (hookIni is not null) File.WriteAllText(Path.Combine(d, HookDllSettings.IniName), hookIni);
        return d;
    }

    [Fact]
    public void Parse_TakesOnlyAWellFormedGrant()
    {
        var ok = RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "0123456789ABCDEF", ["grant"] = Grant });
        Assert.NotNull(ok);
        Assert.Equal(42u, ok!.RoomId);
        Assert.Equal("0123456789abcdef", ok.Sk);
        var fromWire = RelayGrantParse.Parse(JsonNode.Parse("{\"roomId\":42,\"sk\":\"0123456789abcdef\",\"grant\":\"v=1\\nrelay=198.51.100.1:28093\\n\"}"));
        Assert.Equal(42u, fromWire?.RoomId);
        Assert.Null(RelayGrantParse.Parse(null));
        Assert.Null(RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "short", ["grant"] = Grant }));
        Assert.Null(RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "0123456789abcdef", ["grant"] = "v=2\nx=1\n" }));
        Assert.Null(RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "0123456789abcdef", ["grant"] = "v=1\nbad\u0001=1\n" }));
        Assert.Null(RelayGrantParse.Parse(new JsonObject { ["roomId"] = 0, ["sk"] = "0123456789abcdef", ["grant"] = Grant }));
    }

    [Fact]
    public void Enabled_DefaultsOn_AndIgnoresRelayFallbackOff()
    {
        Assert.True(HookRelayGrant.Enabled(Cab("A1")));
        Assert.True(HookRelayGrant.Enabled(Cab("A1", "[hook]\r\nEnabled=1\r\n")));
        Assert.True(HookRelayGrant.Enabled(Cab("A1", "[hook]\r\nRelayFallback=0\r\n")));   // [2026-12-16] always on, as in the hook
        Assert.False(HookRelayGrant.Enabled(Cab("A1", "[hook]\r\nEnabled=0\r\n")));
    }

    [Fact]
    public void Feed_WritesTheGrantToTheCabTheCardIsIn_WithoutAnySerial_AndClearsItWhenTheRoomEnds()
    {
        // no xinput-hook-live.json in these folders: the hook has not seen a battle, so there is no full serial to match
        var mine = Cab("A");
        var other = Cab("B");
        var off = Cab("C", "[hook]\r\nEnabled=0\r\n");   // [2026-12-16] RelayFallback=0 no longer stops grants; a hook that is off does
        var g1 = new CardGrant(101, new RelayGrantInfo(42, "0123456789abcdef", Grant));
        var g3 = new CardGrant(103, new RelayGrantInfo(42, "fedcba9876543210", Grant));
        Func<string, IReadOnlyCollection<long>> cardsIn = f => f == mine ? new long[] { 101 } : f == off ? new long[] { 103 } : Array.Empty<long>();
        var feed = new HookRelayFeed();
        var log = new List<string>();
        var folders = new[] { (mine, "Cab 1"), (other, "Cab 2"), (off, "Cab 3") };
        Assert.Equal(1, feed.Update(folders, new[] { g1, g3 }, cardsIn, log.Add));
        Assert.Equal(Grant, File.ReadAllText(Path.Combine(mine, HookRelayGrant.FileName), Encoding.ASCII));
        Assert.False(File.Exists(Path.Combine(other, HookRelayGrant.FileName)));
        Assert.False(File.Exists(Path.Combine(off, HookRelayGrant.FileName)));   // hook off: nothing written
        Assert.Contains(log, l => l == "Cab 1: relay grant fetched for room 42");
        Assert.Single(log, l => l.StartsWith("Cab 1: relay ready for room 42"));
        Assert.Contains(log, l => l.StartsWith("Relay grant fetched for room 42, but no cab"));
        Assert.DoesNotContain(log, l => l.Contains("198.51.100") || l.Contains("key") || l.Contains("101") || l.Contains("0123456789abcdef"));
        Assert.Equal(0, feed.Update(folders, new[] { g1 }, cardsIn, log.Add));   // same grant: untouched
        File.WriteAllText(Path.Combine(mine, HookRelayGrant.StateFileName), "v=1\nrelay=ok\nseat1=direct\nseat2=relayed\n");
        feed.Update(folders, new[] { g1 }, cardsIn, log.Add);
        Assert.Single(log, l => l == "Cab 1: 1 player(s) reached through the relay");
        Assert.Equal(1, feed.Update(folders, Array.Empty<CardGrant>(), cardsIn, log.Add));   // room over
        Assert.False(File.Exists(Path.Combine(mine, HookRelayGrant.FileName)));
        Assert.Contains(log, l => l == "Cab 1: relay grant for room 42 removed (the room is over)");
    }

    [Fact]
    public void Feed_RemovesAGrantLeftByAnEarlierRun_AndReplacesOneFromAnEarlierRoom()
    {
        var cab = Cab("A");
        var file = Path.Combine(cab, HookRelayGrant.FileName);
        File.WriteAllText(file, "v=1\nrelay=198.51.100.1:28093\nsession=1111111111111111\n", Encoding.ASCII);   // left by a crashed run
        var feed = new HookRelayFeed();
        var log = new List<string>();
        Func<string, IReadOnlyCollection<long>> cardsIn = _ => new long[] { 7 };
        Assert.Equal(1, feed.Update(new[] { (cab, "Cab 1") }, Array.Empty<CardGrant>(), cardsIn, log.Add));
        Assert.False(File.Exists(file));
        Assert.Contains(log, l => l == "Cab 1: removed an old relay grant left in the game folder");
        // a grant of room 41 is there, the card moves into room 42: the file now holds room 42's grant
        var g41 = "v=1\nrelay=198.51.100.1:28093\nsession=aaaaaaaaaaaaaaaa\n";
        feed.Update(new[] { (cab, "Cab 1") }, new[] { new CardGrant(7, new RelayGrantInfo(41, "0123456789abcdef", g41)) }, cardsIn, log.Add);
        Assert.Equal(g41, File.ReadAllText(file, Encoding.ASCII));
        feed.Update(new[] { (cab, "Cab 1") }, new[] { new CardGrant(7, new RelayGrantInfo(42, "0123456789abcdef", Grant)) }, cardsIn, log.Add);
        Assert.Equal(Grant, File.ReadAllText(file, Encoding.ASCII));
        Assert.Contains(log, l => l == "Cab 1: relay grant fetched for room 42");
    }

    [Fact]
    public void Feed_OneBrokenFolder_DoesNotStopTheOthers()
    {
        var good = Cab("A");
        var broken = Path.Combine(good, "no-such-dir", "x");   // writing here fails
        var feed = new HookRelayFeed();
        var log = new List<string>();
        var g = new CardGrant(1, new RelayGrantInfo(42, "0123456789abcdef", Grant));
        Func<string, IReadOnlyCollection<long>> cardsIn = f => f == good ? new long[] { 1 } : throw new NullReferenceException();
        Assert.Equal(1, feed.Update(new[] { (broken, "Cab 0"), (good, "Cab 1") }, new[] { g }, cardsIn, log.Add));
        Assert.True(File.Exists(Path.Combine(good, HookRelayGrant.FileName)));
        Assert.Contains(log, l => l == "Cab 0: relay grant hand-off failed (NullReferenceException)");
    }

    [Fact]
    public void HolePunch_IsInTheTemplateOnWithAComment()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nRelayFallback=1\r\n", ini);
        Assert.Contains("\r\nRelayTestBlockDirect=0\r\n", ini);
        Assert.Contains("\r\nHolePunch=1\r\n", ini);
        Assert.Contains("; HolePunch: always on (setting kept for reference)", ini);
    }

    [Fact]
    public void Ipv6Direct_IsInTheTemplateOnWithAComment_AndNotAPlayerSwitch()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nIpv6Direct=1\r\n", ini);
        Assert.Contains("; Ipv6Direct: always on (setting kept for reference)", ini);
        Assert.True(ini.IndexOf("\r\nHolePunch=1\r\n", StringComparison.Ordinal) < ini.IndexOf("\r\nIpv6Direct=1\r\n", StringComparison.Ordinal));
    }
}
