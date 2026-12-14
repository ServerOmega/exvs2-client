using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] One-time move of existing cab inis to the new defaults: NoFullscreenFlash=1, ClearRentalOnTestReset=1,
/// TeamUpLanRedirect=1, PairKeepContinuePair=0. Runs once per cab (marker in that cab's xinput-hook.ini), skips a running cab
/// without marking it, keeps the player's later changes, and leaves NoFullscreenFlash=2 ("On, without resize events") alone.</summary>
public class HookDefaultsMigration20261208Tests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookmig1208-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.Defaults20261208Marker;

    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\n; PairKeepContinuePair: old note\r\nPairKeepContinuePair=1\r\n" +
        "ClearRentalOnTestReset=0\r\nTeamUpLanRedirect=0\r\nNoFullscreenFlash=0\r\nCleanQuit=2\r\n";

    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    private static void AssertCrlfNoBom(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
    }

    [Fact]
    public void Existing_ini_is_moved_once_backed_up_and_other_lines_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        var results = s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nNoFullscreenFlash=1\r\n", text);
        Assert.Contains("\r\nClearRentalOnTestReset=1\r\n", text);
        Assert.Contains("\r\nTeamUpLanRedirect=1\r\n", text);
        Assert.Contains("\r\nPairKeepContinuePair=0\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        // every other line as it was
        Assert.Contains("; old Client ini\r\n", text);
        Assert.Contains("; PairKeepContinuePair: old note\r\n", text);
        Assert.Contains("\r\nCleanQuit=2\r\n", text);
        Assert.Contains("\r\nLog=1\r\n", text);
        AssertCrlfNoBom(Ini(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var note = Assert.Single(s.DefaultsMigrationNotes);
        Assert.StartsWith(Path.GetFileName(cab) + ": switched hook settings to the new defaults once (", note);
        Assert.Contains("NoFullscreenFlash 0 -> 1", note);
        Assert.Contains("PairKeepContinuePair 1 -> 0", note);
        Assert.Single(results);
    }

    [Fact]
    public void Missing_keys_are_added_at_the_new_defaults()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nNoFullscreenFlash=1\r\n", text);
        Assert.Contains("\r\nClearRentalOnTestReset=1\r\n", text);
        Assert.Contains("\r\nTeamUpLanRedirect=1\r\n", text);
        Assert.Contains("\r\nPairKeepContinuePair=0\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("added=", Assert.Single(s.DefaultsMigrationNotes));
    }

    [Fact]
    public void Does_not_run_twice_and_later_player_changes_stick()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };   // [2026-12-14] unlocked: this test is about the one-time move and a value that is set by hand (a locked cab resets netcode keys on every start)
        s.AutoInstallAll(new[] { cab });
        Assert.Single(s.DefaultsMigrationNotes);

        // the player turns them the other way after the move
        s.SetValue(cab, "NoFullscreenFlash", "0");
        s.SetValue(cab, "ClearRentalOnTestReset", "0");
        s.SetValue(cab, "TeamUpLanRedirect", "0");
        s.SetValue(cab, "PairKeepContinuePair", "1");

        s.AutoInstallAll(new[] { cab });
        s.AutoInstallAll(new[] { cab });
        Assert.Empty(s.DefaultsMigrationNotes);
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nNoFullscreenFlash=0\r\n", text);
        Assert.Contains("\r\nClearRentalOnTestReset=0\r\n", text);
        Assert.Contains("\r\nTeamUpLanRedirect=0\r\n", text);
        Assert.Contains("\r\nPairKeepContinuePair=1\r\n", text);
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
        var r = File.ReadAllText(Ini(running));
        Assert.Equal(OldIni, r);   // untouched, no marker
        Assert.DoesNotContain(Marker, r);
        Assert.Empty(Directory.GetFiles(running, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        Assert.Single(s.DefaultsMigrationNotes);   // only the closed cab
        Assert.Contains($"\r\n{Marker}=1\r\n", File.ReadAllText(Ini(closed)));

        run.Busy.Clear();   // the cab closed: next chance
        s.AutoInstallAll(new[] { running, closed });
        var after = File.ReadAllText(Ini(running));
        Assert.Contains("\r\nNoFullscreenFlash=1\r\n", after);
        Assert.Contains("\r\nPairKeepContinuePair=0\r\n", after);
        Assert.Contains($"\r\n{Marker}=1\r\n", after);
        Assert.Single(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void NoFullscreenFlash_2_on_without_resize_events_is_kept()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nNoFullscreenFlash=2\r\nClearRentalOnTestReset=0\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nNoFullscreenFlash=2\r\n", text);
        Assert.DoesNotContain("NoFullscreenFlash=1", text);
        Assert.Contains("\r\nClearRentalOnTestReset=1\r\n", text);
        Assert.DoesNotContain("NoFullscreenFlash", Assert.Single(s.DefaultsMigrationNotes));
    }

    [Fact]
    public void Player_edit_before_the_move_wins_and_marks_the_cab_done()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.SetValue(cab, "PairKeepContinuePair", "1");   // the player picks on before the Client's startup move
        s.SetValue(cab, "NoFullscreenFlash", "0");
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nPairKeepContinuePair=1\r\n", text);
        Assert.Contains("\r\nNoFullscreenFlash=0\r\n", text);
        Assert.Contains("\r\nTeamUpLanRedirect=1\r\n", text);   // the other keys were moved once by the edit
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Empty(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void New_ini_template_carries_the_marker_and_is_not_logged_as_moved()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.Contains("\r\nNoFullscreenFlash=1\r\n", ini);
        Assert.Contains("\r\nPairKeepContinuePair=0\r\n", ini);
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        Assert.False(File.Exists(Ini(cab)));   // no shipped hook and no ini: nothing written
        Assert.Empty(s.DefaultsMigrationNotes);
    }
}
