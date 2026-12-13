using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>HolePunch and Ipv6Direct remain always on; FastRoomFail preserves user choices.
/// every time it starts or sets up a cab (a player's 0 never sticks), a running cab is left alone until it is closed, the keys stay in
/// every ini for reference, and RelayTestBlockDirect, RelayFallback and FramePacerAlways are never touched. Forced keys stay hidden
/// from Hook settings.</summary>
public class HookAlwaysOnKeysTests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookalwayson-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);

    // an existing player ini, every earlier one-time move marked (old markers included), the three keys off
    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nRelayFallback=0\r\nRelayTestBlockDirect=2\r\n; HolePunch: old note\r\nHolePunch=0\r\n" +
        "Ipv6Direct=0\r\nFastRoomFail=0\r\nFramePacerAlways=0\r\nMapGuard=0\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n" +
        "ClientFastRoomFailDefaultOn=1\r\nClientHolePunchIpv6DefaultOn=1\r\nClientHookDefaults20261212=1\r\n";

    private static void AssertAllOn(string text)
    {
        Assert.Contains("\r\nHolePunch=1\r\n", text);
        Assert.Contains("\r\nIpv6Direct=1\r\n", text);
        Assert.Contains("\r\nFastRoomFail=0\r\n", text);
        Assert.DoesNotContain("\r\nHolePunch=0", text);
        Assert.DoesNotContain("\r\nIpv6Direct=0", text);
        Assert.DoesNotContain("\r\nFastRoomFail=1", text);
    }

    private static void AssertOthersUntouched(string text)
    {
        Assert.Contains("\r\nRelayTestBlockDirect=2\r\n", text);
        Assert.Contains("\r\nRelayFallback=0\r\n", text);
        Assert.Contains("\r\nFramePacerAlways=0\r\n", text);
        Assert.Contains("\r\nMapGuard=0\r\n", text);
        Assert.Contains("\r\nLog=1\r\n", text);
    }

    private static void AssertCrlfNoBom(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
    }

    [Fact]
    public void The_static_moves_raise_the_keys_every_time_even_with_the_old_markers()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nEnabled=1\r\nHolePunch=off\r\nIpv6Direct=0\r\nFastRoomFail=0\r\nRelayTestBlockDirect=2,4\r\nClientFastRoomFailDefaultOn=1\r\nClientHolePunchIpv6DefaultOn=1\r\n"));
        Assert.True(HookDllSettings.ApplyHolePunchIpv6DefaultOn(doc, out var changes));
        Assert.Equal(new[] { "HolePunch off -> 1", "Ipv6Direct 0 -> 1" }, changes);
        Assert.False(HookDllSettings.ApplyFastRoomFailDefaultOn(doc, out var frf));
        Assert.Null(frf);
        Assert.Equal("2,4", doc.Get("hook", "RelayTestBlockDirect"));   // never touched
        doc.Set("hook", "HolePunch", "0");
        doc.Set("hook", "FastRoomFail", "0");
        Assert.True(HookDllSettings.ApplyHolePunchIpv6DefaultOn(doc, out changes));   // again: a later 0 never sticks
        Assert.Equal(new[] { "HolePunch 0 -> 1" }, changes);
        Assert.False(HookDllSettings.ApplyFastRoomFailDefaultOn(doc, out _));
        Assert.Equal("1", doc.Get("hook", "HolePunch"));
        Assert.Equal("0", doc.Get("hook", "FastRoomFail"));
        Assert.False(HookDllSettings.ApplyHolePunchIpv6DefaultOn(doc, out changes));   // already on: nothing to do
        Assert.False(HookDllSettings.ApplyFastRoomFailDefaultOn(doc, out _));
    }

    [Fact]
    public void Startup_turns_all_three_on_with_a_backup_and_other_keys_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        AssertAllOn(text);
        AssertOthersUntouched(text);
        Assert.Contains("; HolePunch: old note\r\n", text);
        AssertCrlfNoBom(Ini(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void A_player_off_never_sticks_setting_them_writes_1_and_the_next_start_raises_a_hand_edit()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        foreach (var k in HookDllSettings.AlwaysOnKeys) s.SetValue(cab, k, "0");   // through the Client: stays 1
        AssertAllOn(File.ReadAllText(Ini(cab)));

        // a hand edit in the ini is put back the next time the Client sets up the cab (EnsureIniKeys runs on every cab start)
        var hand = File.ReadAllText(Ini(cab)).Replace("\r\nHolePunch=1\r\n", "\r\nHolePunch=0\r\n").Replace("\r\nIpv6Direct=1\r\n", "\r\nIpv6Direct=0\r\n").Replace("\r\nFastRoomFail=1\r\n", "\r\nFastRoomFail=0\r\n");
        File.WriteAllText(Ini(cab), hand, Encoding.ASCII);
        s.EnsureIniKeys(cab);
        AssertAllOn(File.ReadAllText(Ini(cab)));

        File.WriteAllText(Ini(cab), hand, Encoding.ASCII);
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        AssertAllOn(text);
        AssertOthersUntouched(text);
    }

    [Fact]
    public void A_running_cab_is_left_alone_and_moved_the_next_time_it_is_closed()
    {
        var running = Tmp();
        File.WriteAllText(Ini(running), OldIni, Encoding.ASCII);
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(running));
        var s = new HookDllSettings(run, Tmp());
        s.AutoInstallAll(new[] { running });
        Assert.Equal(OldIni, File.ReadAllText(Ini(running)));
        run.Busy.Clear();
        s.AutoInstallAll(new[] { running });
        AssertAllOn(File.ReadAllText(Ini(running)));
    }

    [Fact]
    public void Missing_keys_are_added_at_1_and_an_LF_ini_is_saved_as_CRLF_without_BOM()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        s.EnsureIniKeys(cab);
        AssertAllOn(File.ReadAllText(Ini(cab)));

        var lf = Tmp();
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        File.WriteAllBytes(Ini(lf), bom.Concat(Encoding.ASCII.GetBytes(OldIni.Replace("\r\n", "\n"))).ToArray());
        s.AutoInstallAll(new[] { lf });
        AssertAllOn(File.ReadAllText(Ini(lf)));
        AssertCrlfNoBom(Ini(lf));
    }

    [Fact]
    public void New_ini_template_has_all_three_on_marked_always_on_and_hidden_from_Hook_settings()
    {
        var ini = HookDllSettings.DefaultIni();
        AssertAllOn(ini);
        Assert.Contains("\r\nRelayTestBlockDirect=0\r\n", ini);
        Assert.Contains("\r\nRelayFallback=1\r\n", ini);
        Assert.Contains("\r\nFramePacerAlways=1\r\n", ini);
        foreach (var k in HookDllSettings.AlwaysOnKeys)
        {
            Assert.Contains($"; {k}: always on (setting kept for reference)", ini);
            Assert.True(HookPlayerOptions.IsExcluded(k));
            Assert.False(HookPlayerOptions.IsPlayerFacing(k));
        }
        Assert.DoesNotContain(HookDllSettings.FastRoomFailDefaultMarker + "=", ini);   // the one-time markers are gone
        Assert.DoesNotContain(HookDllSettings.HolePunchIpv6DefaultMarker + "=", ini);
        Assert.DoesNotContain("\n", ini.Replace("\r\n", ""));
        Assert.False(HookDllSettings.IsAlwaysOn("RelayTestBlockDirect"));
        Assert.False(HookDllSettings.IsAlwaysOn("RelayFallback"));
        Assert.False(HookDllSettings.IsAlwaysOn("FramePacerAlways"));
        Assert.False(HookDllSettings.IsAlwaysOn("FastRoomFail"));
        Assert.True(HookPlayerOptions.IsPlayerFacing("FastRoomFail"));
        Assert.False(HookPlayerOptions.IsExcluded("FastRoomFail"));
    }

    [Fact]
    public void Existing_on_is_preserved_and_saved_off_survives_every_setup_path()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni.Replace("FastRoomFail=0", "FastRoomFail=1"), Encoding.ASCII);
        var settings = new HookDllSettings(new Run(), Tmp());
        settings.AutoInstallAll(new[] { cab });
        Assert.Contains("\r\nFastRoomFail=1\r\n", File.ReadAllText(Ini(cab)));
        settings.SetValue(cab, "FastRoomFail", "0");
        settings.SetValue(cab, "Log", "1");
        settings.EnsureIniKeys(cab);
        settings.AutoInstallAll(new[] { cab });
        Assert.Contains("\r\nFastRoomFail=0\r\n", File.ReadAllText(Ini(cab)));
        settings.SetValue(cab, "FastRoomFail", "1");
        settings.EnsureIniKeys(cab);
        Assert.Contains("\r\nFastRoomFail=1\r\n", File.ReadAllText(Ini(cab)));
    }
}
