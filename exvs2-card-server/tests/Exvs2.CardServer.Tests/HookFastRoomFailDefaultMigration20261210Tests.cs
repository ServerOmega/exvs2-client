using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-10] One-time move of existing cab inis to FastRoomFail's new default (on): FastRoomFail=0 becomes 1 once per
/// cab (marker in that cab's xinput-hook.ini), a running cab is skipped without being marked, and a player who turns it off
/// afterwards keeps it off.</summary>
public class HookFastRoomFailDefaultMigration20261210Tests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookfrfmig-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.FastRoomFailDefaultMarker;

    // an existing player ini from before the move: every earlier one-time move already marked, FastRoomFail off
    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nRelayFallback=1\r\nHolePunch=0\r\n; FastRoomFail: old note\r\nFastRoomFail=0\r\n" +
        "MapGuard=0\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n";

    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    [Fact]
    public void Static_one_time_moves_add_a_marker_only_once()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nEnabled=1\r\nFastRoomFail=off\r\n"));
        Assert.True(HookDllSettings.ApplyFastRoomFailDefaultOn(doc, out var change));
        Assert.Equal("FastRoomFail off -> 1", change);
        Assert.Equal("1", doc.Get("hook", "FastRoomFail"));
        doc.Set("hook", "FastRoomFail", "0");
        Assert.False(HookDllSettings.ApplyFastRoomFailDefaultOn(doc, out change));   // marked: the player's 0 stays
        Assert.Null(change);
        Assert.Equal("0", doc.Get("hook", "FastRoomFail"));
    }

    private static void AssertCrlfNoBom(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
    }

    [Fact]
    public void Existing_ini_with_FastRoomFail_off_is_moved_once_backed_up_and_other_lines_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nFastRoomFail=1\r\n", text);
        Assert.DoesNotContain("FastRoomFail=0", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("; FastRoomFail: old note\r\n", text);
        Assert.Contains("\r\nHolePunch=1\r\n", text);   // HolePunch: its own one-time move (HookHolePunchIpv6DefaultMigration20261210Tests)
        Assert.Contains("\r\nMapGuard=0\r\n", text);
        AssertCrlfNoBom(Ini(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var note = Assert.Single(s.DefaultsMigrationNotes);
        Assert.Contains("turned FastRoomFail on once (FastRoomFail 0 -> 1)", note);
    }

    [Fact]
    public void Does_not_run_twice_and_a_later_player_off_sticks()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        Assert.Single(s.DefaultsMigrationNotes);

        s.SetValue(cab, "FastRoomFail", "0");   // the player turns it off after the move
        s.AutoInstallAll(new[] { cab });
        s.AutoInstallAll(new[] { cab });
        Assert.Empty(s.DefaultsMigrationNotes);
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nFastRoomFail=0\r\n", text);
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
        Assert.Contains("\r\nFastRoomFail=1\r\n", after);
        Assert.Contains($"\r\n{Marker}=1\r\n", after);
        Assert.Single(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void Already_on_is_only_marked_and_the_key_backfill_adds_a_missing_key_at_1()
    {
        var on = Tmp();
        File.WriteAllText(Ini(on), "[hook]\r\nEnabled=1\r\nFastRoomFail=1\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { on });
        Assert.Contains("already on", Assert.Single(s.DefaultsMigrationNotes));
        Assert.Contains($"\r\n{Marker}=1\r\n", File.ReadAllText(Ini(on)));

        var missing = Tmp();
        File.WriteAllText(Ini(missing), "[hook]\r\nEnabled=1\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n", Encoding.ASCII);
        var s2 = new HookDllSettings(new Run(), Tmp());
        s2.AutoInstallAll(new[] { missing });
        s2.EnsureIniKeys(missing);
        var text = File.ReadAllText(Ini(missing));
        Assert.Contains("\r\nFastRoomFail=1\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
    }

    [Fact]
    public void Player_edit_before_the_move_wins_and_marks_the_cab_done()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.SetValue(cab, "FastRoomFail", "0");   // the player picks off before the Client's startup move
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nFastRoomFail=0\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Empty(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void New_ini_template_has_FastRoomFail_on_and_carries_the_marker()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nFastRoomFail=1\r\n", ini);
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.DoesNotContain("\n", ini.Replace("\r\n", ""));
    }
}
