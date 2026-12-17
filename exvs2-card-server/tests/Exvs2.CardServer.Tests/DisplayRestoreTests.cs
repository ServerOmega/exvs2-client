using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06] One-time put-back of display keys an earlier Client overwrote, from the newest non-forced .bak-web- copy.</summary>
public class DisplayRestoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-disp-restore-" + Guid.NewGuid().ToString("n")[..10]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    const string Forced = "[config]\r\nserial=AbC9\r\nWindowed=True\r\nBorderlessWindow=True\r\n[display]\r\n; keep me\r\nResolution=1080p\r\nFramerateLimit=True\r\nWidth=1920\r\n";
    const string Previous = "[config]\r\nserial=AbC9\r\nWindowed=True\r\nBorderlessWindow=False\r\n[display]\r\n; keep me\r\nResolution=720p\r\nFramerateLimit=True\r\nWidth=1920\r\n";

    static byte[] Utf8(string s, bool bom = false)
    {
        var body = Encoding.UTF8.GetBytes(s);
        return bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray() : body;
    }

    static bool HasBom(byte[] b) => b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;

    string Cab(string name = "cab")
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), Array.Empty<byte>());
        return d;
    }

    static void WriteCfg(string folder, string text, bool bom = false) =>
        File.WriteAllBytes(Path.Combine(folder, GameFolderService.ConfigIni), Utf8(text, bom));

    static void WriteBak(string folder, string stamp, string text) =>
        File.WriteAllBytes(Path.Combine(folder, GameFolderService.ConfigIni + GameFolderService.LegacyBackupTag + stamp), Utf8(text));

    string Marker() => Path.Combine(_root, "data", DisplayRestore.MarkerName);

    static string Text(string folder)
    {
        var b = File.ReadAllBytes(Path.Combine(folder, GameFolderService.ConfigIni));
        var i = HasBom(b) ? 3 : 0;
        return Encoding.UTF8.GetString(b, i, b.Length - i);
    }

    static DisplayRestore.Keys KeysOf(string folder) =>
        DisplayRestore.Read(IniText.Parse(File.ReadAllBytes(Path.Combine(folder, GameFolderService.ConfigIni))));

    [Fact]
    public void IsForced_is_case_insensitive_and_needs_all_four_values()
    {
        Assert.True(DisplayRestore.IsForced(new("1080P", "true", "TRUE", "True")));
        Assert.False(DisplayRestore.IsForced(new("720p", "True", "True", "True")));
        Assert.False(DisplayRestore.IsForced(new("1080p", "True", "False", "True")));
        Assert.False(DisplayRestore.IsForced(new("1080p", "True", "True", "False")));
        Assert.False(DisplayRestore.IsForced(null));
    }

    [Fact]
    public void Rewrite_puts_back_only_the_display_keys_and_keeps_everything_else()
    {
        var next = DisplayRestore.Rewrite(Utf8(Forced), DisplayRestore.Read(IniText.Parse(Utf8(Previous))));
        Assert.NotNull(next);
        Assert.False(HasBom(next!));
        var text = Encoding.UTF8.GetString(next);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        Assert.Contains("\r\nResolution=720p\r\n", text);
        Assert.Contains("\r\nWindowed=True\r\n", text);
        Assert.Contains("\r\nBorderlessWindow=False\r\n", text);
        Assert.Contains("\r\nFramerateLimit=True\r\n", text);
        Assert.Contains("\r\nserial=AbC9\r\n", text);
        Assert.Contains("\r\nWidth=1920\r\n", text);
        Assert.Contains("; keep me\r\n", text);
        Assert.DoesNotContain("Resolution=1080p", text);
        Assert.DoesNotContain("BorderlessWindow=True", text);
    }

    [Fact]
    public void Rewrite_is_a_no_op_when_current_is_not_forced_or_the_backup_is()
    {
        Assert.Null(DisplayRestore.Rewrite(Utf8(Previous), DisplayRestore.Read(IniText.Parse(Utf8(Previous)))));
        Assert.Null(DisplayRestore.Rewrite(Utf8(Forced), DisplayRestore.Read(IniText.Parse(Utf8(Forced)))));
    }

    [Fact]
    public void FindPrevious_picks_the_newest_non_forced_backup_by_name_stamp()
    {
        var cab = Cab();
        WriteBak(cab, "20261205-010000-000", Previous.Replace("720p", "480p"));
        WriteBak(cab, "20261206-070428-610", Previous);
        WriteBak(cab, "20261206-080000-000", Forced); // later forced copy is skipped
        var found = DisplayRestore.FindPreviousConfigBackup(cab);
        Assert.NotNull(found);
        Assert.EndsWith("20261206-070428-610", found);
    }

    [Fact]
    public void FindPrevious_uses_config_ini_bak_when_no_timestamped_copy_is_left()
    {
        var cab = Cab();
        WriteCfg(cab, Forced);
        File.WriteAllBytes(Path.Combine(cab, GameFolderService.ConfigIni + ".bak"), Utf8(Previous));
        var found = DisplayRestore.FindPreviousConfigBackup(cab);
        Assert.EndsWith(GameFolderService.ConfigIni + ".bak", found);
    }

    [Fact]
    public void TryRestore_writes_previous_values_backs_up_first_and_marks_done()
    {
        var cab = Cab();
        WriteCfg(cab, Forced);
        WriteBak(cab, "20261206-070428-604", Previous);
        var now = new DateTime(2026, 12, 6, 8, 0, 0);
        Assert.Equal(DisplayRestore.Notice, DisplayRestore.TryRestore(cab, "id-1", Marker(), now));
        var keys = KeysOf(cab);
        Assert.Equal("720p", keys.Resolution);
        Assert.Equal("True", keys.Windowed);
        Assert.Equal("False", keys.Borderless);
        Assert.Equal("True", keys.FramerateLimit);
        Assert.Contains("; keep me\r\n", Text(cab));
        Assert.False(HasBom(File.ReadAllBytes(Path.Combine(cab, GameFolderService.ConfigIni))));
        var bak = Path.Combine(cab, GameFolderService.ConfigIni + ".bak");
        Assert.True(File.Exists(bak));
        Assert.Contains("Resolution=1080p", File.ReadAllText(bak));
        Assert.True(DisplayRestore.AlreadyDone(Marker(), "id-1", cab));

        // already marked: even if the file is forced again, leave it
        WriteCfg(cab, Forced);
        Assert.Null(DisplayRestore.TryRestore(cab, "id-1", Marker(), now));
        Assert.Equal("1080p", KeysOf(cab).Resolution);
    }

    [Fact]
    public void TryRestore_marks_and_leaves_a_file_that_is_already_not_forced()
    {
        var cab = Cab();
        WriteCfg(cab, Previous);
        WriteBak(cab, "20261203-000000-000", Forced);
        Assert.Null(DisplayRestore.TryRestore(cab, "id-2", Marker()));
        Assert.Equal("720p", KeysOf(cab).Resolution);
        Assert.Empty(Directory.GetFiles(cab, "*" + DisplayRestore.BackupTag + "*"));
        Assert.True(DisplayRestore.AlreadyDone(Marker(), "id-2", cab));
        // later intentional 1080p borderless is left alone
        WriteCfg(cab, Forced);
        Assert.Null(DisplayRestore.TryRestore(cab, "id-2", Marker()));
        Assert.Equal("1080p", KeysOf(cab).Resolution);
    }

    [Fact]
    public void TryRestore_never_touches_a_player_chosen_4k_windowed_borderless_file_even_with_an_older_backup()
    {
        // the player's own 4k borderless choice (key written with a space before '=') next to an older 720p backup
        var cab = Cab();
        const string FourK = "[config]\r\nWindowed =True\r\nBorderlessWindow=True\r\n[display]\r\nResolution=4k\r\nFramerateLimit=True\r\n";
        WriteCfg(cab, FourK);
        WriteBak(cab, "20261203-000000-000", Previous);
        var before = File.ReadAllBytes(Path.Combine(cab, GameFolderService.ConfigIni));
        Assert.Null(DisplayRestore.TryRestore(cab, "id-4k", Marker()));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(cab, GameFolderService.ConfigIni)));
        Assert.Empty(Directory.GetFiles(cab, "*" + DisplayRestore.BackupTag + "*"));
        Assert.True(DisplayRestore.AlreadyDone(Marker(), "id-4k", cab));
    }

    [Fact]
    public void TryRestore_marks_and_leaves_a_forced_file_when_there_is_no_usable_backup()
    {
        var cab = Cab();
        WriteCfg(cab, Forced);
        WriteBak(cab, "20261206-070428-000", Forced);
        Assert.Null(DisplayRestore.TryRestore(cab, "id-3", Marker()));
        Assert.Equal("1080p", KeysOf(cab).Resolution);
        Assert.Empty(Directory.GetFiles(cab, "*" + DisplayRestore.BackupTag + "*"));
        Assert.True(DisplayRestore.AlreadyDone(Marker(), "id-3", cab));
    }

    [Fact]
    public void TryRestore_syncs_SnowLauncher_FramerateLimit_only_when_that_key_differs()
    {
        var cab = Cab();
        WriteCfg(cab, Forced);
        WriteBak(cab, "20261206-070428-100", Previous.Replace("FramerateLimit=True", "FramerateLimit=False"));
        File.WriteAllText(Path.Combine(cab, DisplayRestore.SnowIni), "[Game_Config]\r\nServer=127.0.0.1\r\nFramerateLimit=True\r\n");
        Assert.Equal(DisplayRestore.Notice, DisplayRestore.TryRestore(cab, "id-4", Marker()));
        Assert.Equal("False", KeysOf(cab).FramerateLimit);
        var snow = File.ReadAllText(Path.Combine(cab, DisplayRestore.SnowIni));
        Assert.Contains("\r\nFramerateLimit=False\r\n", snow);
        Assert.Contains("\r\nServer=127.0.0.1\r\n", snow);
        Assert.True(File.Exists(Path.Combine(cab, DisplayRestore.SnowIni + ".bak")));
    }

    [Fact]
    public void TryRestore_does_not_add_a_missing_SnowLauncher_FramerateLimit()
    {
        var cab = Cab();
        WriteCfg(cab, Forced);
        WriteBak(cab, "20261206-070428-100", Previous.Replace("FramerateLimit=True", "FramerateLimit=False"));
        File.WriteAllText(Path.Combine(cab, DisplayRestore.SnowIni), "[Game_Config]\r\nServer=127.0.0.1\r\n");
        Assert.Equal(DisplayRestore.Notice, DisplayRestore.TryRestore(cab, "id-5", Marker()));
        Assert.DoesNotContain("FramerateLimit", File.ReadAllText(Path.Combine(cab, DisplayRestore.SnowIni)));
    }

    [Fact]
    public void Service_restores_a_closed_cab_and_skips_a_running_one_without_marking_it()
    {
        Directory.CreateDirectory(_root);
        var closed = Cab("closed");
        var running = Cab("running");
        WriteCfg(closed, Forced);
        WriteBak(closed, "20261206-070428-001", Previous);
        WriteCfg(running, Forced);
        WriteBak(running, "20261206-070428-002", Previous);
        var check = new PathRunning(running);
        var svc = new GameFolderService(Path.Combine(_root, "data"), check, new LogFeed());
        var closedName = svc.Add(closed, "Closed").Name;
        var runningName = svc.Add(running, "Running").Name;
        svc.RestoreForcedDisplayAll();
        Assert.Equal("720p", KeysOf(closed).Resolution);
        Assert.Equal("1080p", KeysOf(running).Resolution);
        Assert.Null(svc.RestoreForcedDisplay(runningName)); // still running: skipped and not marked
        check.Running = null;
        Assert.Equal(DisplayRestore.Notice, svc.RestoreForcedDisplay(runningName));
        Assert.Equal("720p", KeysOf(running).Resolution);
        Assert.Null(svc.RestoreForcedDisplay(closedName)); // already done
    }

    sealed class PathRunning : ICabRunningCheck
    {
        public string? Running;
        public PathRunning(string running) { Running = running; }
        public string? RunningIn(string folder) =>
            Running is not null && CabRunningCheck.SameFolder(folder, Running) ? "vsac29_Release.exe is running." : null;
    }
}
