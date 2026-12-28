using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-27 ping overlay] PingOverlay ini keys and the Client's xinput-hook-overlay.ini feed.</summary>
public class HookPingOverlayTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "pingov-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    [Fact]
    public void Template_ships_every_ping_overlay_key_at_its_default_with_a_comment()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nPingOverlay=1\r\n", ini);   // [2026-12-06] the in-game ping overlay is on by default
        Assert.Contains($"\r\n{HookDllSettings.PingOverlayDefaultMarker}=1\r\n", ini);   // a new ini never needs the one-time move
        Assert.Contains("\r\nPingOverlayKey=F10\r\n", ini);
        Assert.Contains("\r\nPingOverlayProfile=simple\r\n", ini);
        Assert.Contains("\r\nPingOverlayKeyMode=cycle\r\n", ini);
        Assert.Contains("\r\nPingOverlayPos=tr\r\n", ini);
        Assert.Contains("\r\nPingOverlayWhen=battle\r\n", ini);
        Assert.Contains("\r\nPingOverlayScale=70\r\n", ini);
        Assert.Contains("\r\nPingOverlayOpacity=0\r\n", ini);
        foreach (var k in HookDllSettings.PingOverlayKeys) Assert.Contains($"; {k}: ", ini);
        Assert.Equal(11, HookDllSettings.PingOverlayKeys.Length);
        foreach (var k in HookDllSettings.Extra.Where(x => x.Kind == "choice"))
            Assert.Contains(k.Default, HookDllSettings.Choices[k.Key]);
        Assert.All(HookDllSettings.Choices.Keys, k => Assert.Equal("choice", HookDllSettings.Extra.Single(x => x.Key == k).Kind));
        // the old Overlay window keys are gone (see RetiredOverlayKeysTests)
        Assert.DoesNotContain("\r\nOverlay=", ini);
        Assert.DoesNotContain("\r\nOverlayKey=", ini);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ini_upkeep_writes_minimized_transparent_defaults_only_where_missing(bool existingIni)
    {
        var cab = Tmp();
        try
        {
            var path = Path.Combine(cab, HookDllSettings.IniName);
            if (existingIni) File.WriteAllText(path, "[hook]\r\nEnabled=1\r\n");
            new HookDllSettings(new Run(), cab).EnsureIniKeys(cab);
            var text = File.ReadAllText(path);
            Assert.Contains("\r\nPingOverlayProfile=simple\r\n", text);
            Assert.Contains("\r\nPingOverlayOpacity=0\r\n", text);
        }
        finally { Directory.Delete(cab, true); }
    }

    [Theory]
    [InlineData("simple", "35")]
    [InlineData("fps", "0")]
    [InlineData("all", "100")]
    public void Ini_upkeep_and_unrelated_writes_preserve_saved_overlay_settings(string profile, string opacity)
    {
        var cab = Tmp();
        try
        {
            var path = Path.Combine(cab, HookDllSettings.IniName);
            File.WriteAllText(path, $"[hook]\r\nPingOverlayProfile={profile}\r\nPingOverlayOpacity={opacity}\r\n");
            var s = new HookDllSettings(new Run(), cab);
            s.EnsureIniKeys(cab);
            s.SetValue(cab, "PingOverlayKey", "F9");
            var text = File.ReadAllText(path);
            Assert.Contains($"\r\nPingOverlayProfile={profile}\r\n", text);
            Assert.Contains($"\r\nPingOverlayOpacity={opacity}\r\n", text);
            Assert.Equal(profile, s.Read(cab).Settings.Single(x => x.Key == "PingOverlayProfile").Value);
            Assert.Equal(opacity, s.Read(cab).Settings.Single(x => x.Key == "PingOverlayOpacity").Value);
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Read_returns_the_choice_options_and_SetValue_checks_choices_and_ranges()
    {
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        var st = s.Read(cab);
        var prof = st.Settings.Single(x => x.Key == "PingOverlayProfile");
        Assert.Equal("choice", prof.Kind);
        Assert.Equal(new[] { "simple", "fps", "all" }, prof.Options);
        Assert.Null(st.Settings.Single(x => x.Key == "PingOverlay").Options);

        s.SetValue(cab, "PingOverlayProfile", "ALL");
        s.SetValue(cab, "PingOverlayKey", "f9");
        s.SetValue(cab, "PingOverlayScale", " 150 ");
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("PingOverlayProfile=all\r\n", text);
        Assert.Contains("PingOverlayKey=F9\r\n", text);
        Assert.Contains("PingOverlayScale=150\r\n", text);
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "PingOverlayProfile", "fancy"));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "PingOverlayKey", "Ctrl+F10"));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "PingOverlayScale", "1000"));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "PingOverlayOpacity", "-1"));
        s.SetValue(cab, "PingOverlayKey", "");   // blank = the DLL's built-in default
        Assert.Contains("PingOverlayKey=\r\n", File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName)));
    }

    [Fact]
    public void SetEverywhere_writes_every_cab_reports_a_missing_folder_and_refuses_a_locked_or_bad_value_first()
    {
        var a = Tmp(); var b = Tmp(); var gone = Path.Combine(Tmp(), "missing");
        File.WriteAllText(Path.Combine(a, HookDllSettings.IniName), "; mine\r\n[hook]\r\nEnabled=1\r\nLog=0\r\n");
        var s = new HookDllSettings(new Run(), Tmp());
        var res = s.SetEverywhere(new[] { ("A", a), ("B", b), ("Gone", gone) }, "PingOverlay", "1");
        Assert.Equal(new[] { true, true, false }, res.Select(r => r.Ok));
        var ta = File.ReadAllText(Path.Combine(a, HookDllSettings.IniName));
        Assert.Contains("; mine", ta); Assert.Contains("Log=0", ta); Assert.Contains("PingOverlay=1", ta);
        Assert.Single(Directory.GetFiles(a, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        Assert.Contains("PingOverlay=1\r\n", File.ReadAllText(Path.Combine(b, HookDllSettings.IniName)));   // created from the template
        Assert.True(HookOverlayFeed.Enabled(a)); Assert.True(HookOverlayFeed.Enabled(b));
        // player-facing optional mods can also be written to every cab
        var mods = s.SetEverywhere(new[] { ("A", a), ("B", b) }, "TimeRentalInfinite", "1");
        Assert.All(mods, r => Assert.True(r.Ok));
        Assert.Contains("TimeRentalInfinite=1", File.ReadAllText(Path.Combine(a, HookDllSettings.IniName)));
        var ex = Assert.Throws<GameFolderException>(() => s.SetEverywhere(new[] { ("A", a) }, "SmartDelay", "0"));
        Assert.Equal(HookDllSettings.NetcodeLockedMessage, ex.Message);
        Assert.Throws<GameFolderException>(() => s.SetEverywhere(new[] { ("A", a) }, "Bogus", "1"));
        // a bad value is refused before any cab is written
        Assert.Throws<GameFolderException>(() => s.SetEverywhere(new[] { ("A", a), ("B", b) }, "PingOverlayPos", "middle"));
        Assert.DoesNotContain("PingOverlayPos=middle", File.ReadAllText(Path.Combine(b, HookDllSettings.IniName)));
    }

    private static RoomSeat Seat(uint room, int side, string? serial, bool cpu = false, int? srv = null) =>
        new(side, false, cpu, "home", null, "Name", false, null, 3, "wired", "good", 0, 0, 0, null,
            serial is null ? null : SeatKeys.Serial(room, serial), ServerRttMs: srv);

    [Fact]
    public void Rows_label_the_teammate_and_opponents_from_this_cabs_side_and_pair_them_with_the_hooks_serials()
    {
        const uint room = 4242;
        var seats = new[] { Seat(room, 1, "AAA0001"), Seat(room, 1, "BBB0002", srv: 35), Seat(room, 2, "CCC0003", srv: 80), Seat(room, 2, "DDD0004", srv: 120) };
        var rows = HookOverlayFeed.Rows(room, seats, "AAA0001", new[] { "BBB0002", "CCC0003", "AAA0001", "bad serial!" })!;
        Assert.Equal(3, rows.Count);
        Assert.Equal(new HookOverlayRow("mate", "Mate", "BBB0002", 35), rows[0]);
        Assert.Equal(new HookOverlayRow("opp", "Opp 1", "CCC0003", 80), rows[1]);
        Assert.Equal(new HookOverlayRow("opp", "Opp 2", null, 120), rows[2]);   // not measured by this hook: matchmaker number only

        // from the other side's cab the same room flips
        var other = HookOverlayFeed.Rows(room, seats, "CCC0003", new[] { "DDD0004" })!;
        Assert.Equal(new[] { "Mate", "Opp 1", "Opp 2" }, other.Select(r => r.Label));
        Assert.Equal(new[] { "mate", "opp", "opp" }, other.Select(r => r.Role));
        Assert.Equal("DDD0004", other[0].Serial);

        // CPU seats are skipped, a cab not in the room gets nothing
        var cpuRoom = new[] { Seat(room, 1, "AAA0001"), Seat(room, 1, null, cpu: true), Seat(room, 2, "CCC0003") };
        Assert.Equal(new[] { "Opp 1" }, HookOverlayFeed.Rows(room, cpuRoom, "AAA0001", Array.Empty<string>())!.Select(r => r.Label));
        Assert.Null(HookOverlayFeed.Rows(room, seats, "ZZZ9999", Array.Empty<string>()));
        Assert.Null(HookOverlayFeed.Rows(0, seats, "AAA0001", Array.Empty<string>()));
    }

    [Fact]
    public void Text_is_ascii_with_no_names_and_Update_writes_only_for_cabs_with_the_overlay_on()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var t = HookOverlayFeed.Text(new[] { new HookOverlayRow("opp", "Opp 1", "CCC0003", 80), new HookOverlayRow("mate", "Mate,é", null, null) }, now);
        Assert.Equal("; Written by the EXVS2 Client for the hook's PingOverlay: who each peer is and the matchmaker's ping. Safe to delete.\r\n" +
                     "[overlay]\r\nv=1\r\nat=1800000000\r\npeers=2\r\npeer1=opp,Opp 1,CCC0003,80\r\npeer2=mate,Mate??,,\r\n", t);
        Assert.All(t, c => Assert.True(c < 128));

        const uint room = 77;
        var cab = Tmp();
        File.WriteAllText(Path.Combine(cab, GameFolderService.ConfigIni), "[config]\r\nserial=AAA0001\r\n");
        var seats = new[] { Seat(room, 1, "AAA0001"), Seat(room, 2, "CCC0003", srv: 50) };
        var rooms = new[] { new RoomSnap(room, "ranked", false, null, 10, seats) };
        Assert.False(HookOverlayFeed.Update(cab, rooms, now));                       // no xinput-hook.ini: off
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), HookDllSettings.DefaultIni());
        new HookDllSettings(new Run(), Tmp()).Set(cab, "PingOverlay", false);       // on by default since 2026-12-06: turned off here
        Assert.False(HookOverlayFeed.Update(cab, rooms, now));                       // PingOverlay=0: nothing written
        Assert.False(File.Exists(Path.Combine(cab, HookOverlayFeed.FileName)));
        new HookDllSettings(new Run(), Tmp()).Set(cab, "PingOverlay", true);
        Assert.True(HookOverlayFeed.Update(cab, rooms, now));
        var feed = File.ReadAllText(Path.Combine(cab, HookOverlayFeed.FileName));
        Assert.Contains("peer1=opp,Opp 1,,50\r\n", feed);
        Assert.DoesNotContain("Name", feed);
        Assert.False(File.Exists(Path.Combine(cab, HookOverlayFeed.FileName + ".tmp")));
        Assert.True(HookOverlayFeed.Update(cab, new[] { new RoomSnap(room + 1, "ranked", false, null, 10, seats) }, now));    // no longer in that room: clear stale feed
        Assert.False(File.Exists(Path.Combine(cab, HookOverlayFeed.FileName)));
        new HookDllSettings(new Run(), Tmp()).Set(cab, "Enabled", false);
        Assert.False(HookOverlayFeed.Enabled(cab));                                  // Enabled=0 turns the whole hook off
    }
}
