using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Input delay defaults: MinInputDelay=2, EarlyInputSend=1 and EarlySendDelayCredit=1 in new inis, and a
/// one-time move of existing cab inis to them (marker ClientInputDelayDefaultsOn in that cab's xinput-hook.ini). The move runs once
/// per cab, skips a running cab without marking it, and keeps the player's later changes.</summary>
public class InputDelayDefaultsTests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "inputdelay-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.InputDelayDefaultsMarker;
    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    // an existing cab ini from before: old marker present, credit off, early send off, min delay 4
    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nMinInputDelay=4\r\nEarlyInputSend=0\r\n" +
        "; EarlySendDelayCredit: old note\r\nEarlySendDelayCredit=0\r\nCleanQuit=2\r\nClientHookDefaults20261208=1\r\n";

    [Fact]
    public void New_ini_has_the_three_input_delay_defaults_on_and_the_marker()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nMinInputDelay=2\r\n", ini);
        Assert.Contains("\r\nEarlyInputSend=1\r\n", ini);
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", ini);
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.Contains($"\r\n; {Marker}: ", ini);
        Assert.DoesNotContain("\n", ini.Replace("\r\n", ""));
        Assert.True(ini.All(ch => ch < 128));
    }

    [Fact]
    public void Existing_ini_is_moved_once_backed_up_and_other_lines_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nMinInputDelay=2\r\n", text);
        Assert.Contains("\r\nEarlyInputSend=1\r\n", text);
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("; old Client ini\r\n", text);
        Assert.Contains("; EarlySendDelayCredit: old note\r\n", text);
        Assert.Contains("\r\nCleanQuit=2\r\n", text);
        Assert.Contains("\r\nLog=1\r\n", text);
        var bytes = File.ReadAllBytes(Ini(cab));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var note = Assert.Single(s.DefaultsMigrationNotes);
        Assert.Contains("switched input delay settings to the new defaults once (", note);
        Assert.Contains("EarlySendDelayCredit 0 -> 1", note);
    }

    [Fact]
    public void Missing_keys_are_added_at_the_input_delay_defaults()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nClientHookDefaults20261208=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nMinInputDelay=2\r\n", text);
        Assert.Contains("\r\nEarlyInputSend=1\r\n", text);
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
    }

    [Fact]
    public void Does_not_run_twice_so_turning_the_credit_off_later_sticks()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };   // [2026-12-14] unlocked: this test is about the one-time move and a value that is set by hand (a locked cab resets netcode keys on every start)
        s.AutoInstallAll(new[] { cab });
        Assert.Single(s.DefaultsMigrationNotes);

        s.SetValue(cab, "EarlySendDelayCredit", "0");   // turned off by hand after the move
        s.AutoInstallAll(new[] { cab });
        s.AutoInstallAll(new[] { cab });
        Assert.Empty(s.DefaultsMigrationNotes);
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nEarlySendDelayCredit=0\r\n", text);
        Assert.Equal(1, Count(text, $"\r\n{Marker}="));
    }

    [Fact]
    public void Running_cab_is_skipped_without_being_marked_and_moved_on_the_next_chance()
    {
        var running = Tmp();
        File.WriteAllText(Ini(running), OldIni, Encoding.ASCII);
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(running));
        var s = new HookDllSettings(run, Tmp());
        s.AutoInstallAll(new[] { running });
        Assert.Equal(OldIni, File.ReadAllText(Ini(running)));
        Assert.Empty(s.DefaultsMigrationNotes);

        run.Busy.Clear();
        s.AutoInstallAll(new[] { running });
        var after = File.ReadAllText(Ini(running));
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", after);
        Assert.Contains($"\r\n{Marker}=1\r\n", after);
        Assert.Single(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void Already_at_the_defaults_only_gets_the_marker()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nMinInputDelay=2\r\nEarlyInputSend=1\r\nEarlySendDelayCredit=1\r\nClientHookDefaults20261208=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("input delay settings were already at the new defaults", Assert.Single(s.DefaultsMigrationNotes));
    }
}
