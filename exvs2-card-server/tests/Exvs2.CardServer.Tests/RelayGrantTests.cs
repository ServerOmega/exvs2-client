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
    public void Enabled_DefaultsOn_AndRespectsRelayFallbackOff()
    {
        Assert.True(HookRelayGrant.Enabled(Cab("A1")));
        Assert.True(HookRelayGrant.Enabled(Cab("A1", "[hook]\r\nEnabled=1\r\n")));
        Assert.False(HookRelayGrant.Enabled(Cab("A1", "[hook]\r\nRelayFallback=0\r\n")));
        Assert.False(HookRelayGrant.Enabled(Cab("A1", "[hook]\r\nEnabled=0\r\n")));
    }

    [Fact]
    public void Feed_WritesTheGrantToTheMatchingCabOnly_AndClearsItWhenTheRoomEnds()
    {
        var mine = Cab("SERIAL1");
        var other = Cab("SERIAL2");
        var off = Cab("SERIAL3", "[hook]\r\nRelayFallback=0\r\n");
        var g1 = new RelayGrantInfo(42, SeatKeys.Serial(42, "SERIAL1"), Grant);
        var g3 = new RelayGrantInfo(42, SeatKeys.Serial(42, "SERIAL3"), Grant);
        var feed = new HookRelayFeed();
        var log = new List<string>();
        var folders = new[] { (mine, "Cab 1"), (other, "Cab 2"), (off, "Cab 3") };
        Assert.Equal(1, feed.Update(folders, new[] { g1, g3 }, log.Add));
        Assert.Equal(Grant, File.ReadAllText(Path.Combine(mine, HookRelayGrant.FileName), Encoding.ASCII));
        Assert.False(File.Exists(Path.Combine(other, HookRelayGrant.FileName)));
        Assert.False(File.Exists(Path.Combine(off, HookRelayGrant.FileName)));   // RelayFallback=0: nothing written
        Assert.Single(log, l => l.StartsWith("Cab 1: relay ready"));
        Assert.DoesNotContain(log, l => l.Contains("198.51.100") || l.Contains("key"));
        Assert.Equal(0, feed.Update(folders, new[] { g1 }, log.Add));   // same grant: untouched
        File.WriteAllText(Path.Combine(mine, HookRelayGrant.StateFileName), "v=1\nrelay=ok\nseat1=direct\nseat2=relayed\n");
        feed.Update(folders, new[] { g1 }, log.Add);
        Assert.Single(log, l => l == "Cab 1: 1 player(s) reached through the relay");
        Assert.Equal(1, feed.Update(folders, Array.Empty<RelayGrantInfo>(), log.Add));   // room over
        Assert.False(File.Exists(Path.Combine(mine, HookRelayGrant.FileName)));
    }

    [Fact]
    public void HolePunch_IsInTheTemplateOffWithAComment()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nRelayFallback=1\r\n", ini);
        Assert.Contains("\r\nRelayTestBlockDirect=0\r\n", ini);
        Assert.Contains("\r\nHolePunch=0\r\n", ini);
        Assert.Contains("; HolePunch: ", ini);
    }
}
