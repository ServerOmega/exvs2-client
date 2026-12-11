using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [0.1.0-pre.8] Frame-timing defaults: the particle-safe move no longer rewrites an existing SkipMethod (0 = no present-skip, safe),
/// and logic catch-up (LogicCatchUp, LogicCatchUpOnline) is off by default until a hook fix for white flashes lands. Existing folders are
/// moved to catch-up off once, recorded with ClientLogicCatchUpOff=1, so a player who turns it on again keeps it on.
/// </summary>
public class Pre8FrametimingDefaultsTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "pre8ft-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Hook(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Ft(string cab) => Path.Combine(cab, HookDllSettings.FrametimingIniName);
    private static HookDllSettings Settings() => new(new Run(), Tmp());
    private static string[] FtBackups(string cab) => Directory.GetFiles(cab, HookDllSettings.FrametimingIniName + HookDllSettings.BackupTag + "*");

    /// <summary>A folder already moved by the pre.6/pre.7 particle-safe migration: marker present, SkipMethod=2, catch-up on.</summary>
    private const string Pre7Ft =
        "[frametiming]\r\n; mine\r\nEnabled=1\r\nHalfRateDraw=1\r\nSkipStages=none\r\nSkipMethod=2\r\nDesyncLog=1\r\n" +
        "LogicCatchUp=1\r\nLogicCatchUpOnline=1\r\nLogicCatchUpEffectBegin=3\r\nClientParticleSafeDefaultsOn=1\r\n";

    private static bool HasBom(byte[] b) => b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;

    [Fact]
    public void New_template_has_catch_up_off_effect_begin_3_and_no_leave_at_2_wording()
    {
        var ft = HookDllSettings.DefaultFrametimingIni();
        Assert.Contains("\r\nLogicCatchUp=0\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpOnline=0\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=3\r\n", ft);
        Assert.Contains($"\r\n{HookDllSettings.LogicCatchUpOffMarker}=1\r\n", ft);
        Assert.Contains($"\r\n{HookDllSettings.ParticleSafeDefaultsMarker}=1\r\n", ft);
        Assert.DoesNotContain("Leave at 2", ft);
        Assert.Contains("0 = no present-skip (the cab draws every frame; safe)", ft);
        Assert.DoesNotContain("'", ft);
        Assert.False(ft.StartsWith('\uFEFF'));
        Assert.DoesNotContain('\n', ft.Replace("\r\n", ""));
    }

    [Fact]
    public void Pre7_folder_gets_catch_up_off_once_with_one_backup_and_keeps_SkipMethod_and_effect_begin()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookDllSettings.DefaultIni(), Encoding.ASCII);
        File.WriteAllBytes(Ft(cab), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(Pre7Ft.Replace("\r\n", "\n"))).ToArray());
        var s = Settings();
        s.EnsureIniKeys(cab);

        var bytes = File.ReadAllBytes(Ft(cab));
        Assert.False(HasBom(bytes));
        var ft = Encoding.ASCII.GetString(bytes);
        Assert.DoesNotContain('\n', ft.Replace("\r\n", ""));
        Assert.Contains("\r\nLogicCatchUp=0\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpOnline=0\r\n", ft);
        Assert.Contains($"\r\n{HookDllSettings.LogicCatchUpOffMarker}=1\r\n", ft);
        Assert.Contains("\r\nSkipMethod=2\r\n", ft);                  // not reverted: cannot tell whether the Client or the player set 2
        Assert.Contains("\r\nLogicCatchUpEffectBegin=3\r\n", ft);
        Assert.Contains("; mine\r\n", ft);
        var backup = Assert.Single(FtBackups(cab));
        Assert.Contains("LogicCatchUp=1", File.ReadAllText(backup));

        s.EnsureIniKeys(cab);
        Assert.Single(FtBackups(cab));   // the marker is there: nothing more to do
    }

    [Fact]
    public void Catch_up_turned_on_after_the_move_stays_on()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookDllSettings.DefaultIni(), Encoding.ASCII);
        File.WriteAllText(Ft(cab), Pre7Ft, Encoding.ASCII);
        var s = Settings();
        s.EnsureIniKeys(cab);
        File.WriteAllText(Ft(cab), File.ReadAllText(Ft(cab)).Replace("LogicCatchUp=0", "LogicCatchUp=1").Replace("LogicCatchUpOnline=0", "LogicCatchUpOnline=1"), Encoding.ASCII);
        s.EnsureIniKeys(cab);
        s.SetValue(cab, "PingOverlayPos", "tl");
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nLogicCatchUp=1\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpOnline=1\r\n", ft);
    }

    [Fact]
    public void Old_folder_without_any_marker_ends_with_catch_up_off_and_SkipMethod_0_kept()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), "; old\r\n[hook]\r\nEnabled=1\r\nJitterAwareDelay=1\r\n", Encoding.ASCII);   // no tester marker
        File.WriteAllText(Ft(cab), "[frametiming]\r\nEnabled=1\r\nSkipStages=23\r\nSkipMethod=0\r\nLogicCatchUp=1\r\nDesyncLog=0\r\n", Encoding.ASCII);
        Settings().EnsureIniKeys(cab);
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nSkipStages=none\r\n", ft);
        Assert.Contains("\r\nSkipMethod=0\r\n", ft);
        Assert.Contains("\r\nLogicCatchUp=0\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpOnline=0\r\n", ft);
        Assert.Contains("\r\nDesyncLog=1\r\n", ft);   // tester move still turns the in-sync log on
        Assert.Contains($"\r\n{HookDllSettings.LogicCatchUpOffMarker}=1\r\n", ft);
    }

    [Fact]
    public void Apply_sets_only_catch_up_keys_and_is_a_no_op_with_its_marker()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes("[frametiming]\r\nLogicCatchUp=1\r\nLogicCatchUpEffectBegin=0\r\nSkipMethod=0\r\n"));
        Assert.True(HookDllSettings.ApplyLogicCatchUpOffDefaults(doc));
        Assert.Equal("0", doc.Get("frametiming", "LogicCatchUp"));
        Assert.Equal("0", doc.Get("frametiming", "LogicCatchUpOnline"));
        Assert.Equal("0", doc.Get("frametiming", "LogicCatchUpEffectBegin"));
        Assert.Equal("0", doc.Get("frametiming", "SkipMethod"));
        Assert.False(HookDllSettings.ApplyLogicCatchUpOffDefaults(doc));

        var again = IniText.Parse(Encoding.ASCII.GetBytes("[frametiming]\r\nLogicCatchUp=1\r\n" + HookDllSettings.LogicCatchUpOffMarker + "=1\r\n"));
        Assert.False(HookDllSettings.ApplyLogicCatchUpOffDefaults(again));
        Assert.Equal("1", again.Get("frametiming", "LogicCatchUp"));
    }

    [Fact]
    public void Particle_safe_move_never_changes_an_existing_SkipMethod_and_adds_a_missing_one_as_2()
    {
        foreach (var v in new[] { "0", "1", "2" })
        {
            var doc = IniText.Parse(Encoding.ASCII.GetBytes($"[frametiming]\r\nSkipMethod={v}\r\n"));
            HookDllSettings.ApplyParticleSafeFrametimingDefaults(doc);
            Assert.Equal(v, doc.Get("frametiming", "SkipMethod"));
        }
        var missing = IniText.Parse(Encoding.ASCII.GetBytes("[frametiming]\r\nEnabled=1\r\n"));
        HookDllSettings.ApplyParticleSafeFrametimingDefaults(missing);
        Assert.Equal("2", missing.Get("frametiming", "SkipMethod"));
    }
}
