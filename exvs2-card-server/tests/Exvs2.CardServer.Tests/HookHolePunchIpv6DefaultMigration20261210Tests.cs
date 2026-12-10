using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-10] One-time move of existing cab inis to the new HolePunch and Ipv6Direct default (on, like RelayFallback):
/// HolePunch=0 and Ipv6Direct=0 become 1 once per cab (marker ClientHolePunchIpv6DefaultOn in that cab's xinput-hook.ini), a
/// running cab is skipped without being marked, a player who turns either off afterwards keeps it off, and RelayTestBlockDirect
/// and every other key are never touched. Both keys stay hidden from Hook settings.</summary>
public class HookHolePunchIpv6DefaultMigration20261210Tests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookhpv6mig-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.HolePunchIpv6DefaultMarker;

    // an existing player ini from before the move: every earlier one-time move already marked, HolePunch and Ipv6Direct off
    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nRelayFallback=1\r\nRelayTestBlockDirect=0\r\n; HolePunch: old note\r\nHolePunch=0\r\n" +
        "Ipv6Direct=0\r\nFastRoomFail=1\r\nMapGuard=0\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\nClientFastRoomFailDefaultOn=1\r\n";

    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    private static void AssertCrlfNoBom(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
    }

    [Fact]
    public void Static_one_time_move_raises_both_off_keys_and_adds_the_marker_only_once()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nEnabled=1\r\nHolePunch=off\r\nIpv6Direct=0\r\nRelayTestBlockDirect=2,4\r\n"));
        Assert.True(HookDllSettings.ApplyHolePunchIpv6DefaultOn(doc, out var changes));
        Assert.Equal(new[] { "HolePunch off -> 1", "Ipv6Direct 0 -> 1" }, changes);
        Assert.Equal("1", doc.Get("hook", "HolePunch"));
        Assert.Equal("1", doc.Get("hook", "Ipv6Direct"));
        Assert.Equal("2,4", doc.Get("hook", "RelayTestBlockDirect"));   // never touched
        doc.Set("hook", "HolePunch", "0");
        Assert.False(HookDllSettings.ApplyHolePunchIpv6DefaultOn(doc, out changes));   // marked: the player's 0 stays
        Assert.Empty(changes);
        Assert.Equal("0", doc.Get("hook", "HolePunch"));
    }

    [Fact]
    public void Existing_ini_with_both_off_is_moved_once_backed_up_and_other_lines_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nHolePunch=1\r\n", text);
        Assert.Contains("\r\nIpv6Direct=1\r\n", text);
        Assert.DoesNotContain("HolePunch=0", text);
        Assert.DoesNotContain("Ipv6Direct=0", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("; HolePunch: old note\r\n", text);
        Assert.Contains("\r\nRelayTestBlockDirect=0\r\n", text);   // never touched
        Assert.Contains("\r\nMapGuard=0\r\n", text);               // other keys are not touched
        Assert.Contains("\r\nLog=1\r\n", text);
        AssertCrlfNoBom(Ini(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var note = Assert.Single(s.DefaultsMigrationNotes);
        Assert.Contains("turned hole punching and IPv6 direct on once (HolePunch 0 -> 1, Ipv6Direct 0 -> 1)", note);
    }

    [Fact]
    public void Only_the_key_that_is_off_is_raised()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni.Replace("HolePunch=0\r\n", "HolePunch=1\r\n"), Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nHolePunch=1\r\n", text);
        Assert.Contains("\r\nIpv6Direct=1\r\n", text);
        var note = Assert.Single(s.DefaultsMigrationNotes);
        Assert.Contains("(Ipv6Direct 0 -> 1)", note);
        Assert.DoesNotContain("HolePunch 0 -> 1", note);
    }

    [Fact]
    public void Does_not_run_twice_and_a_later_player_off_sticks()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        Assert.Single(s.DefaultsMigrationNotes);

        s.SetValue(cab, "HolePunch", "0");     // the player turns them off after the move
        s.SetValue(cab, "Ipv6Direct", "0");
        s.AutoInstallAll(new[] { cab });
        s.AutoInstallAll(new[] { cab });
        Assert.Empty(s.DefaultsMigrationNotes);
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nHolePunch=0\r\n", text);
        Assert.Contains("\r\nIpv6Direct=0\r\n", text);
        Assert.Equal(1, Count(text, $"\r\n{Marker}="));
    }

    [Fact]
    public void Running_cab_is_skipped_without_being_marked_and_moved_on_the_next_chance()
    {
        var running = Tmp();
        var closed = Tmp();
        File.WriteAllText(Ini(running), OldIni, Encoding.ASCII);
        File.WriteAllText(Ini(closed), OldIni, Encoding.ASCII);
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(running));
        var s = new HookDllSettings(run, Tmp());

        s.AutoInstallAll(new[] { running, closed });
        Assert.Equal(OldIni, File.ReadAllText(Ini(running)));
        Assert.Empty(Directory.GetFiles(running, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        Assert.Single(s.DefaultsMigrationNotes);
        Assert.Contains($"\r\n{Marker}=1\r\n", File.ReadAllText(Ini(closed)));

        run.Busy.Clear();
        s.AutoInstallAll(new[] { running, closed });
        var after = File.ReadAllText(Ini(running));
        Assert.Contains("\r\nHolePunch=1\r\n", after);
        Assert.Contains("\r\nIpv6Direct=1\r\n", after);
        Assert.Contains($"\r\n{Marker}=1\r\n", after);
        Assert.Single(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void Already_on_is_only_marked_and_the_key_backfill_adds_missing_keys_at_1()
    {
        var on = Tmp();
        File.WriteAllText(Ini(on), "[hook]\r\nEnabled=1\r\nHolePunch=1\r\nIpv6Direct=1\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\nClientFastRoomFailDefaultOn=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { on });
        Assert.Contains("already on", Assert.Single(s.DefaultsMigrationNotes));
        Assert.Contains($"\r\n{Marker}=1\r\n", File.ReadAllText(Ini(on)));

        var missing = Tmp();
        File.WriteAllText(Ini(missing), "[hook]\r\nEnabled=1\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\nClientFastRoomFailDefaultOn=1\r\n", Encoding.ASCII);
        var s2 = new HookDllSettings(new Run(), Tmp());
        s2.AutoInstallAll(new[] { missing });
        s2.EnsureIniKeys(missing);
        var text = File.ReadAllText(Ini(missing));
        Assert.Contains("\r\nHolePunch=1\r\n", text);
        Assert.Contains("\r\nIpv6Direct=1\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
    }

    [Fact]
    public void Player_edit_before_the_move_wins_and_marks_the_cab_done()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.SetValue(cab, "HolePunch", "0");   // the player picks off before the Client's startup move
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nHolePunch=0\r\n", text);
        Assert.Contains("\r\nIpv6Direct=1\r\n", text);   // the other key was moved once by the edit
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Empty(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void An_LF_ini_is_saved_as_CRLF_without_BOM()
    {
        var cab = Tmp();
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        File.WriteAllBytes(Ini(cab), bom.Concat(Encoding.ASCII.GetBytes(OldIni.Replace("\r\n", "\n"))).ToArray());
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nHolePunch=1\r\n", text);
        Assert.Contains("\r\nIpv6Direct=1\r\n", text);
        AssertCrlfNoBom(Ini(cab));
    }

    [Fact]
    public void New_ini_template_has_both_on_carries_the_marker_and_keeps_them_hidden_from_Hook_settings()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nHolePunch=1\r\n", ini);
        Assert.Contains("\r\nIpv6Direct=1\r\n", ini);
        Assert.Contains("\r\nRelayTestBlockDirect=0\r\n", ini);
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.DoesNotContain("\n", ini.Replace("\r\n", ""));
        Assert.True(HookPlayerOptions.IsExcluded("HolePunch"));
        Assert.True(HookPlayerOptions.IsExcluded("Ipv6Direct"));
        Assert.False(HookPlayerOptions.IsPlayerFacing("HolePunch"));
        Assert.False(HookPlayerOptions.IsPlayerFacing("Ipv6Direct"));
    }
}
