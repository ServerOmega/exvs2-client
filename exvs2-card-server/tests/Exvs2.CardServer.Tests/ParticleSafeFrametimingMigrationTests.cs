using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Particle-safe frametiming defaults (SkipStages=none, SkipMethod=2, LogicCatchUpEffectBegin=3): new folders get them;
/// an existing pre.4/pre.5 file is moved once when its values still match the old shipped defaults, recorded with
/// ClientParticleSafeDefaultsOn=1, so a player who changes them afterwards keeps their own values.
/// </summary>
public class ParticleSafeFrametimingMigrationTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "ftpsafe-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Hook(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Ft(string cab) => Path.Combine(cab, HookDllSettings.FrametimingIniName);
    private static string Marker => HookDllSettings.ParticleSafeDefaultsMarker;
    private static HookDllSettings Settings() => new(new Run(), Tmp());

    /// <summary>pre.5-shaped frametiming file: SkipStages=23, SkipMethod=0, no LogicCatchUpEffectBegin, plus a player comment and HalfRateDraw=0.</summary>
    private const string Pre5Ft =
        "[frametiming]\r\n; mine\r\nEnabled=1\r\nHalfRateDraw=0\r\nSkipStages=23\r\nSkipMethod=0\r\nLogicCatchUp=1\r\nLogicCatchUpOnline=1\r\nDesyncLog=1\r\n";

    private static string HookWithTesterMarker() => HookDllSettings.DefaultIni();

    private static bool HasBom(byte[] b) => b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;

    [Fact]
    public void New_template_has_the_particle_safe_defaults()
    {
        var ft = HookDllSettings.DefaultFrametimingIni();
        Assert.Contains("\r\nHalfRateDraw=1\r\n", ft);
        Assert.Contains("\r\nSkipMethod=2\r\n", ft);
        Assert.Contains("\r\nSkipStages=none\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=3\r\n", ft);
        Assert.Contains($"\r\n{Marker}=1\r\n", ft);
        Assert.DoesNotContain("SkipStages=23", ft);
        Assert.DoesNotContain("SkipMethod=0", ft);
        Assert.DoesNotContain("'", ft);
        Assert.False(ft.StartsWith('\uFEFF'));
        Assert.DoesNotContain('\n', ft.Replace("\r\n", ""));
    }

    [Fact]
    public void Existing_pre5_file_is_moved_once_with_a_backup_and_the_players_other_values_are_kept()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookWithTesterMarker(), Encoding.ASCII);
        File.WriteAllBytes(Ft(cab), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(Pre5Ft.Replace("\r\n", "\n"))).ToArray());
        var s = Settings();
        Assert.False(s.EnsureIniKeys(cab));   // hook ini already complete; the frametiming file is still moved

        var bytes = File.ReadAllBytes(Ft(cab));
        Assert.False(HasBom(bytes));
        var ft = Encoding.ASCII.GetString(bytes);
        Assert.DoesNotContain("\n", ft.Replace("\r\n", ""));
        Assert.Contains("\r\nSkipStages=none\r\n", ft);
        Assert.Contains("\r\nSkipMethod=0\r\n", ft);   // [0.1.0-pre.8] an existing SkipMethod=0 is no longer rewritten to 2
        Assert.DoesNotContain("\r\nSkipMethod=2\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=3\r\n", ft);
        Assert.Contains($"\r\n{Marker}=1\r\n", ft);
        Assert.Contains("\r\nHalfRateDraw=0\r\n", ft);   // the player's own value, not the new default
        Assert.Contains("; mine\r\n", ft);
        Assert.Contains("\r\nLogicCatchUp=0\r\n", ft);   // [0.1.0-pre.8] logic catch-up off
        Assert.DoesNotContain("SkipStages=23", ft);
        var backup = Assert.Single(Directory.GetFiles(cab, HookDllSettings.FrametimingIniName + HookDllSettings.BackupTag + "*"));
        Assert.Contains("SkipStages=23", File.ReadAllText(backup));
        Assert.Contains("SkipMethod=0", File.ReadAllText(backup));
        Assert.False(s.EnsureIniKeys(cab));   // the marker is there: nothing more to do
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.FrametimingIniName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void Only_the_old_shipped_defaults_are_replaced_and_a_chosen_value_is_kept()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookWithTesterMarker(), Encoding.ASCII);
        File.WriteAllText(Ft(cab),
            "[frametiming]\r\nEnabled=1\r\nSkipStages=22,23\r\nSkipMethod=1\r\nLogicCatchUpEffectBegin=0\r\nHalfRateDraw=0\r\n",
            Encoding.ASCII);
        Settings().EnsureIniKeys(cab);
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nSkipStages=22,23\r\n", ft);
        Assert.Contains("\r\nSkipMethod=1\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=0\r\n", ft);
        Assert.Contains("\r\nHalfRateDraw=0\r\n", ft);
        Assert.Contains($"\r\n{Marker}=1\r\n", ft);
    }

    [Fact]
    public void Missing_keys_are_added_at_the_safe_defaults()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookWithTesterMarker(), Encoding.ASCII);
        File.WriteAllText(Ft(cab), "[frametiming]\r\nEnabled=1\r\nHalfRateDraw=1\r\n", Encoding.ASCII);
        Settings().EnsureIniKeys(cab);
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nSkipStages=none\r\n", ft);
        Assert.Contains("\r\nSkipMethod=2\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=3\r\n", ft);
        Assert.Contains($"\r\n{Marker}=1\r\n", ft);
        Assert.DoesNotContain("'", ft);
    }

    [Fact]
    public void Turned_back_after_the_move_stays()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookWithTesterMarker(), Encoding.ASCII);
        File.WriteAllText(Ft(cab), Pre5Ft, Encoding.ASCII);
        var s = Settings();
        s.EnsureIniKeys(cab);
        var after = File.ReadAllText(Ft(cab))
            .Replace("SkipStages=none", "SkipStages=23")
            .Replace("SkipMethod=2", "SkipMethod=0")
            .Replace("LogicCatchUpEffectBegin=3", "LogicCatchUpEffectBegin=0");
        File.WriteAllText(Ft(cab), after, Encoding.ASCII);
        Assert.False(s.EnsureIniKeys(cab));
        s.EnsureIniKeys(cab);
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nSkipStages=23\r\n", ft);
        Assert.Contains("\r\nSkipMethod=0\r\n", ft);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=0\r\n", ft);
    }

    [Fact]
    public void A_missing_frametiming_file_is_not_created_by_the_move()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), HookWithTesterMarker(), Encoding.ASCII);
        Settings().EnsureIniKeys(cab);
        Assert.False(File.Exists(Ft(cab)));
    }

    [Fact]
    public void Apply_is_a_no_op_when_the_marker_is_already_present()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes(
            "[frametiming]\r\nSkipStages=23\r\nSkipMethod=0\r\n" + Marker + "=1\r\n"));
        Assert.False(HookDllSettings.ApplyParticleSafeFrametimingDefaults(doc));
        Assert.Equal("23", doc.Get("frametiming", "SkipStages"));
        Assert.Equal("0", doc.Get("frametiming", "SkipMethod"));
        Assert.Null(doc.Get("frametiming", "LogicCatchUpEffectBegin"));
    }
}
