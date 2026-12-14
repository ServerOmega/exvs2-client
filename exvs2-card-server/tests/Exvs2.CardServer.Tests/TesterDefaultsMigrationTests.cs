using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06] Tester defaults (spike hold, online catch-up, in-sync log): new folders get them; an existing folder is moved
/// once, recorded with ClientTesterNetcodeDefaultsOn=1, so a tester who turns them off afterwards stays off.</summary>
public class TesterDefaultsMigrationTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "tstdef-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Hook(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Ft(string cab) => Path.Combine(cab, HookDllSettings.FrametimingIniName);
    private static string Marker => HookDllSettings.TesterDefaultsMarker;
    private static HookDllSettings Settings() => new(new Run(), Tmp()) { LockNetcode = false };   // [2026-12-14] unlocked: these tests are about the one-time move and values set by hand (a locked cab resets netcode keys on every start)

    private const string OldFt = "[frametiming]\r\n; mine\r\nEnabled=1\r\nHalfRateDraw=1\r\nLogicCatchUp=0\r\nDesyncLog=0\r\nDesyncEveryFrame=0\r\n";

    private static string OldHook(string hold) =>
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nJitterAwareDelay=1\r\nJitterHoldMs=" + hold + "\r\nPingOverlayPos=bl\r\n";

    private static bool HasBom(byte[] b) => b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;

    [Fact]
    public void Defaults_are_the_agreed_values_everywhere()
    {
        Assert.Equal("10000", HookDllSettings.Extra.Single(k => k.Key == "JitterHoldMs").Default);
        Assert.Equal("5000", HookDllSettings.Extra.Single(k => k.Key == "JitterLowerStepMs").Default);
        Assert.Equal("0", HookDllSettings.Extra.Single(k => k.Key == "JitterRaiseBurst").Default);
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nJitterHoldMs=10000\r\n", ini);
        Assert.Contains("\r\nJitterLowerStepMs=5000\r\n", ini);
        Assert.Contains("\r\nJitterRaiseBurst=0\r\n", ini);
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.DoesNotContain(HookDllSettings.NetcodeProfile.Keys, k => k.StartsWith("Jitter") && k != "JitterAwareDelay" && k != "JitterDelayPct");
        var ft = HookDllSettings.DefaultFrametimingIni();
        Assert.Contains("\r\nDesyncLog=1\r\n", ft);
        // [0.1.0-pre.8] logic catch-up is off by default until a hook fix for white flashes lands
        foreach (var k in new[] { "LogicCatchUp", "LogicCatchUpOnline" }) Assert.Contains($"\r\n{k}=0\r\n", ft);
    }

    [Fact]
    public void Existing_folder_is_moved_once_with_backups_and_everything_else_kept()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), OldHook("0"), Encoding.ASCII);
        // an old frametiming file with a BOM and LF endings: written back as CRLF without a BOM
        File.WriteAllBytes(Ft(cab), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(OldFt.Replace("\r\n", "\n"))).ToArray());
        var s = Settings();
        Assert.True(s.EnsureIniKeys(cab));

        var hook = File.ReadAllText(Hook(cab));
        Assert.Contains("\r\nJitterHoldMs=10000\r\n", hook);
        Assert.Contains("\r\nJitterLowerStepMs=5000\r\n", hook);
        Assert.Contains("\r\nJitterRaiseBurst=0\r\n", hook);
        Assert.Contains($"\r\n{Marker}=1\r\n", hook);
        Assert.Contains("PingOverlayPos=bl\r\n", hook);
        Assert.Equal(1, hook.Split("\r\nJitterHoldMs=").Length - 1);

        var bytes = File.ReadAllBytes(Ft(cab));
        Assert.False(HasBom(bytes));
        var ft = Encoding.ASCII.GetString(bytes);
        Assert.DoesNotContain("\n", ft.Replace("\r\n", ""));
        Assert.Contains("\r\nLogicCatchUp=0\r\n", ft);   // [0.1.0-pre.8] catch-up off
        Assert.Contains("\r\nLogicCatchUpOnline=0\r\n", ft);
        Assert.Contains("\r\nDesyncLog=1\r\n", ft);
        Assert.Contains("\r\nDesyncEveryFrame=0\r\n", ft);   // other keys and comments stay
        Assert.Contains("; mine\r\n", ft);
        Assert.Contains("\r\nHalfRateDraw=1\r\n", ft);
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var backup = Assert.Single(Directory.GetFiles(cab, HookDllSettings.FrametimingIniName + HookDllSettings.BackupTag + "*"));
        Assert.Contains("LogicCatchUp=0", File.ReadAllText(backup));

        Assert.False(s.EnsureIniKeys(cab));   // nothing more to do: the marker is there
    }

    [Fact]
    public void Hold_is_raised_only_from_zero_or_missing_and_a_testers_own_value_is_kept()
    {
        var s = Settings();
        var own = Tmp();
        File.WriteAllText(Hook(own), OldHook("7000") + "JitterLowerStepMs=3000\r\n", Encoding.ASCII);
        s.EnsureIniKeys(own);
        var t = File.ReadAllText(Hook(own));
        Assert.Contains("\r\nJitterHoldMs=7000\r\n", t);
        Assert.Contains("\r\nJitterLowerStepMs=3000\r\n", t);

        var missing = Tmp();
        File.WriteAllText(Hook(missing), "[hook]\r\nEnabled=1\r\nJitterAwareDelay=1\r\n", Encoding.ASCII);
        s.EnsureIniKeys(missing);
        var m = File.ReadAllText(Hook(missing));
        Assert.Contains("JitterHoldMs=10000\r\n", m);
        Assert.Contains("JitterLowerStepMs=5000\r\n", m);
        Assert.Contains("JitterRaiseBurst=0\r\n", m);
        Assert.Contains($"{Marker}=1\r\n", m);
    }

    [Fact]
    public void Turned_off_after_the_move_stays_off()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), OldHook("0"), Encoding.ASCII);
        File.WriteAllText(Ft(cab), OldFt, Encoding.ASCII);
        var s = Settings();
        s.EnsureIniKeys(cab);
        s.SetValue(cab, "JitterHoldMs", "0");
        File.WriteAllText(Ft(cab), File.ReadAllText(Ft(cab)).Replace("LogicCatchUp=1", "LogicCatchUp=0").Replace("DesyncLog=1", "DesyncLog=0"), Encoding.ASCII);
        Assert.False(s.EnsureIniKeys(cab));
        s.EnsureIniKeys(cab);
        Assert.Contains("\r\nJitterHoldMs=0\r\n", File.ReadAllText(Hook(cab)));
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nLogicCatchUp=0\r\n", ft);
        Assert.Contains("\r\nDesyncLog=0\r\n", ft);
    }

    [Fact]
    public void A_setting_changed_before_the_first_check_still_applies_the_move_and_the_testers_value_wins()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), OldHook("0"), Encoding.ASCII);
        File.WriteAllText(Ft(cab), OldFt, Encoding.ASCII);
        var s = Settings();
        s.SetValue(cab, "JitterHoldMs", "0");   // the first write after the update is the tester's own 0
        var hook = File.ReadAllText(Hook(cab));
        Assert.Contains("\r\nJitterHoldMs=0\r\n", hook);
        Assert.Contains($"\r\n{Marker}=1\r\n", hook);
        Assert.Contains("\r\nLogicCatchUp=0\r\n", File.ReadAllText(Ft(cab)));
        s.EnsureIniKeys(cab);
        Assert.Contains("\r\nJitterHoldMs=0\r\n", File.ReadAllText(Hook(cab)));

        var other = Tmp();
        File.WriteAllText(Hook(other), OldHook("0"), Encoding.ASCII);
        s.SetValue(other, "PingOverlayPos", "tl");
        Assert.Contains("\r\nJitterHoldMs=10000\r\n", File.ReadAllText(Hook(other)));
    }

    [Fact]
    public void Missing_frametiming_file_is_not_created_by_the_move_and_a_new_ini_never_touches_an_existing_one()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), OldHook("0"), Encoding.ASCII);
        var s = Settings();
        s.EnsureIniKeys(cab);
        Assert.False(File.Exists(Ft(cab)));
        Assert.True(s.EnsureFrametimingIni(cab));   // the normal path writes the template (logic catch-up off since 0.1.0-pre.8)
        Assert.Contains("\r\nLogicCatchUp=0\r\n", File.ReadAllText(Ft(cab)));

        var fresh = Tmp();
        File.WriteAllText(Ft(fresh), OldFt, Encoding.ASCII);
        s.EnsureIniKeys(fresh);   // no ini yet: written at the new defaults with the marker
        Assert.Contains($"\r\n{Marker}=1\r\n", File.ReadAllText(Hook(fresh)));
        Assert.Contains("LogicCatchUp=0", File.ReadAllText(Ft(fresh)));
    }

    [Fact]
    public void Missing_catch_up_keys_are_added_to_an_old_frametiming_file_and_no_apostrophes_are_written()
    {
        var cab = Tmp();
        File.WriteAllText(Hook(cab), OldHook("0"), Encoding.ASCII);
        File.WriteAllText(Ft(cab), "[frametiming]\r\nEnabled=1\r\n", Encoding.ASCII);
        Settings().EnsureIniKeys(cab);
        var ft = File.ReadAllText(Ft(cab));
        Assert.Contains("\r\nDesyncLog=1\r\n", ft);
        foreach (var k in new[] { "LogicCatchUp", "LogicCatchUpOnline" }) Assert.Contains($"\r\n{k}=0\r\n", ft);   // [0.1.0-pre.8]
        Assert.DoesNotContain("'", ft);
        Assert.DoesNotContain("LogicCatchUpMaxBurst", ft);
        Assert.DoesNotContain("LogicCatchUpSkipVisual", ft);
    }
}
