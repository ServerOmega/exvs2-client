using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] New defaults: NoFullscreenFlash=1, ClearRentalOnTestReset=1 and TeamUpLanRedirect=1 (on),
/// PairKeepContinuePair=0 (off). New inis and missing keys get the new defaults; a value already in a cab's
/// xinput-hook.ini is switched once by the one-time move, and the player's own changes after that move stay.</summary>
public class HookDefaults20261208Tests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookdef1208-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    public static TheoryData<string, string, string> Cases => new()
    {
        // key, new default, the opposite (explicit) value
        { "NoFullscreenFlash", "1", "0" },
        { "ClearRentalOnTestReset", "1", "0" },
        { "TeamUpLanRedirect", "1", "0" },
        { "PairKeepContinuePair", "0", "1" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Player_option_and_ini_entry_carry_the_new_default_and_say_so(string key, string def, string _)
    {
        var word = def == "1" ? "On by default" : "Off by default";
        var other = def == "1" ? "Off by default" : "On by default";
        var o = HookPlayerOptions.All.Single(x => x.Key == key);
        Assert.Equal(def, o.Default);
        Assert.Equal(def, HookPlayerOptions.EffectiveDefault(key, o.Default));
        Assert.Contains(word, o.Note);
        Assert.DoesNotContain(other, o.Note);
        var dll = HookDllSettings.Extra.Single(k => k.Key == key);
        Assert.Equal(def, dll.Default);
        Assert.Contains(word, dll.Note);
        Assert.DoesNotContain(other, dll.Note);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void New_ini_gets_the_new_default(string key, string def, string _)
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains($"\r\n{key}={def}\r\n", ini);
        Assert.True(ini.IndexOf($"\r\n{key}={def}\r\n", StringComparison.Ordinal) < 65536);   // the hook reads the first 64 KB
        Assert.Contains("\r\n", ini);
        Assert.False(ini.StartsWith('\uFEFF'));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Missing_key_is_added_at_the_new_default_and_a_value_present_before_the_one_time_move_is_switched_once(string key, string def, string explicitValue)
    {
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };   // [2026-12-14] unlocked: this test is about the one-time move and a value that is set by hand (a locked cab resets netcode keys on every start)

        var missing = Tmp();
        File.WriteAllText(Path.Combine(missing, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\nLog=1\r\n");
        s.EnsureIniKeys(missing);
        var added = File.ReadAllText(Path.Combine(missing, HookDllSettings.IniName));
        Assert.Contains($"\r\n{key}={def}\r\n", added);

        // [2026-12-08] existing players are switched to the new defaults once on update
        var old = Tmp();
        File.WriteAllText(Path.Combine(old, HookDllSettings.IniName), $"[hook]\r\nEnabled=1\r\n{key}={explicitValue}\r\n");
        s.EnsureIniKeys(old);
        var moved = File.ReadAllText(Path.Combine(old, HookDllSettings.IniName));
        Assert.Contains($"\r\n{key}={def}\r\n", moved);
        Assert.Contains($"\r\n{HookDllSettings.Defaults20261208Marker}=1\r\n", moved);

        // after the move, the player's own value stays
        s.SetValue(old, key, explicitValue);
        s.EnsureIniKeys(old);
        s.SetValue(old, "CleanQuit", "1");
        var text = File.ReadAllText(Path.Combine(old, HookDllSettings.IniName));
        Assert.Contains($"\r\n{key}={explicitValue}\r\n", text);
        Assert.Equal(explicitValue, s.Read(old).Settings.Single(x => x.Key == key).Value);
    }
}
