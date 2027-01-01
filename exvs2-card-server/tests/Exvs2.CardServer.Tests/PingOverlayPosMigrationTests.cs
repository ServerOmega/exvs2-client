using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2027-01-01] Existing cabs on the old ping overlay default (PingOverlayPos=tr) move to bottomleft once.
/// After the marker is written, a player who picks tr again keeps tr. Other positions are left alone.</summary>
public class PingOverlayPosMigrationTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "povpos-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.PingOverlayPosMigratedMarker;
    private static string Pos(string cab) => IniText.Parse(File.ReadAllBytes(Ini(cab))).Get("hook", "PingOverlayPos") ?? "(missing)";
    private static string? Flag(string cab) => IniText.Parse(File.ReadAllBytes(Ini(cab))).Get("hook", Marker);

    private static string OldIni(string pos) =>
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nPingOverlay=1\r\nPingOverlayPos=" + pos + "\r\n";

    [Fact]
    public void New_ini_already_has_bottomleft_and_the_migration_marker()
    {
        foreach (var lockNetcode in new[] { true, false })
        {
            var ini = HookDllSettings.DefaultIni(lockNetcode: lockNetcode);
            Assert.Contains("\r\nPingOverlayPos=bottomleft\r\n", ini);
            Assert.Contains($"\r\n{Marker}=1\r\n", ini);
            Assert.Contains($"\r\n; {Marker}: ", ini);
        }
        Assert.False(HookDllSettings.IsKnownKey(Marker));
        Assert.DoesNotContain(Marker, HookPlayerOptions.All.Select(o => o.Key));
        Assert.False(Marker.StartsWith("PingOverlay", StringComparison.Ordinal));
    }

    [Fact]
    public void Tr_is_migrated_once_and_the_marker_is_written()
    {
        var cab = Tmp();
        try
        {
            File.WriteAllText(Ini(cab), OldIni("tr"), Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Tmp());
            Assert.True(s.EnsureIniKeys(cab));
            Assert.Equal("bottomleft", Pos(cab));
            Assert.Equal("1", Flag(cab));
            Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
            Assert.False(s.EnsureIniKeys(cab));
            Assert.Equal("bottomleft", Pos(cab));
            Assert.Equal("1", Flag(cab));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Missing_position_is_migrated_to_bottomleft_once()
    {
        var cab = Tmp();
        try
        {
            File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nPingOverlay=1\r\n", Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Tmp());
            Assert.True(s.EnsureIniKeys(cab));
            Assert.Equal("bottomleft", Pos(cab));
            Assert.Equal("1", Flag(cab));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Tr_chosen_again_after_the_migration_stays()
    {
        var cab = Tmp();
        try
        {
            File.WriteAllText(Ini(cab), OldIni("tr"), Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Tmp());
            s.EnsureIniKeys(cab);
            Assert.Equal("bottomleft", Pos(cab));
            s.SetValue(cab, "PingOverlayPos", "tr");
            Assert.Equal("tr", Pos(cab));
            Assert.Equal("1", Flag(cab));
            s.EnsureIniKeys(cab);
            Assert.Equal("tr", Pos(cab));
            Assert.Equal("1", Flag(cab));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Theory]
    [InlineData("tl")]
    [InlineData("bl")]
    [InlineData("br")]
    [InlineData("bc")]
    [InlineData("bottomleft")]
    public void Other_saved_positions_are_left_alone_and_the_marker_is_still_written(string pos)
    {
        var cab = Tmp();
        try
        {
            File.WriteAllText(Ini(cab), OldIni(pos), Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Tmp());
            Assert.True(s.EnsureIniKeys(cab));
            Assert.Equal(pos, Pos(cab));
            Assert.Equal("1", Flag(cab));
            s.EnsureIniKeys(cab);
            Assert.Equal(pos, Pos(cab));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Changing_another_setting_first_still_migrates_tr_and_an_explicit_tr_write_wins()
    {
        var cab = Tmp();
        try
        {
            File.WriteAllText(Ini(cab), OldIni("tr"), Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Tmp());
            s.SetValue(cab, "PingOverlayKey", "F9");
            Assert.Equal("bottomleft", Pos(cab));
            Assert.Equal("1", Flag(cab));

            var pick = Tmp();
            try
            {
                File.WriteAllText(Ini(pick), OldIni("tr"), Encoding.ASCII);
                new HookDllSettings(new Run(), Tmp()).SetValue(pick, "PingOverlayPos", "tr");
                Assert.Equal("tr", Pos(pick));
                Assert.Equal("1", Flag(pick));
                new HookDllSettings(new Run(), Tmp()).EnsureIniKeys(pick);
                Assert.Equal("tr", Pos(pick));
            }
            finally { Directory.Delete(pick, true); }
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Marker_persists_across_later_upkeep_and_the_netcode_reset_does_not_touch_position()
    {
        var cab = Tmp();
        try
        {
            File.WriteAllText(Ini(cab), OldIni("tr") + "MicroDupSendMs=0\r\n", Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Tmp());
            s.EnsureIniKeys(cab);
            Assert.Equal("bottomleft", Pos(cab));
            Assert.Equal("1", Flag(cab));
            s.SetValue(cab, "PingOverlayPos", "tr");
            File.WriteAllText(Ini(cab), File.ReadAllText(Ini(cab)).Replace("PingOverlayKey=F10", "PingOverlayKey=F9"), Encoding.ASCII);
            s.EnsureIniKeys(cab);
            Assert.Equal("tr", Pos(cab));
            Assert.Equal("1", Flag(cab));
            Assert.DoesNotContain(HookDllSettings.NetcodeKeys, k => k == "PingOverlayPos");
            Assert.Contains("PingOverlayPos", HookDllSettings.NotNetcodeKeys);
        }
        finally { Directory.Delete(cab, true); }
    }
}
