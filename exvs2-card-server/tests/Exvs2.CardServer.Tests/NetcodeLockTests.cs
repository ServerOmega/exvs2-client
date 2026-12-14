using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] Netcode lock: the delay netcode (DynamicInputDelay) is always on for every player. The hook ignores its ini
/// value, and the Client never writes the line and removes it (with its comment) from each cab's xinput-hook.ini every time it starts
/// or sets up a cab, so the hook runs at its built-in on. Unlocking netcode under Advanced doesn't change this.</summary>
public class NetcodeLockTests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "netlock-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);

    private const string OffIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\n; DynamicInputDelay: improved delay netcode. Part of the shared netcode profile.\r\n" +
        "DynamicInputDelay=0\r\nMapGuard=0\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n" +
        "ClientFastRoomFailDefaultOn=1\r\nClientHolePunchIpv6DefaultOn=1\r\nClientHookDefaults20261212=1\r\n";

    private static void AssertNoKey(string text)
    {
        Assert.DoesNotContain("DynamicInputDelay=", text);
        Assert.DoesNotContain("; DynamicInputDelay:", text);
    }

    [Fact]
    public void The_static_move_removes_the_line_and_its_comment()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes(OffIni));
        Assert.True(HookDllSettings.ApplyNetcodeLock(doc, out var changes));
        Assert.Equal(new[] { "DynamicInputDelay=0 removed" }, changes);
        var text = Encoding.ASCII.GetString(doc.ToBytes());
        AssertNoKey(text);
        Assert.Contains("\r\nMapGuard=0\r\n", text);
        Assert.False(HookDllSettings.ApplyNetcodeLock(doc, out _));   // nothing left to do
    }

    [Fact]
    public void The_default_ini_has_no_setting_for_it_locked_or_unlocked()
    {
        AssertNoKey(HookDllSettings.DefaultIni());
        AssertNoKey(HookDllSettings.DefaultIni(new Dictionary<string, bool> { ["DynamicInputDelay"] = false }, lockNetcode: false));
        Assert.Contains("; Improved delay netcode is always on for every player", HookDllSettings.DefaultIni());
    }

    [Fact]
    public void Every_client_start_strips_an_off_switch_and_a_hand_edit_never_sticks()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OffIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };   // even with netcode unlocked under Advanced
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        AssertNoKey(text);
        Assert.Contains("\r\nMapGuard=0\r\n", text);
        Assert.Contains(s.DefaultsMigrationNotes, n => n.Contains("improved delay netcode is always on"));
        Assert.True(s.Read(cab).Patches.Single(p => p.Key == "DynamicInputDelay").On);

        File.WriteAllText(Ini(cab), text.Replace("[hook]\r\n", "[hook]\r\nDynamicInputDelay=off\r\n"), Encoding.ASCII);
        Assert.True(s.Read(cab).Patches.Single(p => p.Key == "DynamicInputDelay").On);   // the hook ignores it, so it reads as on
        s.EnsureIniKeys(cab);
        AssertNoKey(File.ReadAllText(Ini(cab)));
    }

    [Fact]
    public void A_running_cab_is_left_alone_until_it_is_closed()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OffIni, Encoding.ASCII);
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(cab));
        var s = new HookDllSettings(run, Tmp());
        s.AutoInstallAll(new[] { cab });
        Assert.Equal(OffIni, File.ReadAllText(Ini(cab)));
        run.Busy.Clear();
        s.AutoInstallAll(new[] { cab });
        AssertNoKey(File.ReadAllText(Ini(cab)));
    }

    [Fact]
    public void Setting_it_off_is_refused_and_on_writes_nothing()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nLog=0\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };
        var ex = Assert.Throws<GameFolderException>(() => s.Set(cab, "DynamicInputDelay", false));
        Assert.Equal(HookDllSettings.NetcodeAlwaysOnMessage, ex.Message);
        Assert.Throws<GameFolderException>(() => s.SetEverywhere(new[] { ("CAB1", cab) }, "DynamicInputDelay", "0"));
        Assert.DoesNotContain("DynamicInputDelay", File.ReadAllText(Ini(cab)));
        s.Set(cab, "DynamicInputDelay", true);
        AssertNoKey(File.ReadAllText(Ini(cab)));
    }

    [Fact]
    public void The_fingerprint_counts_it_as_on_whatever_the_ini_says()
    {
        var on = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nDynamicInputDelay=1\r\n"));
        var off = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nDynamicInputDelay=0\r\n"));
        var none = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nEnabled=1\r\n"));
        Assert.Equal(NetcodeFingerprint.Of(on), NetcodeFingerprint.Of(off));
        Assert.Equal(NetcodeFingerprint.Of(on), NetcodeFingerprint.Of(none));
    }
}
