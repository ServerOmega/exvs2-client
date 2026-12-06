using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-05] The Client keeps each cab's game display at 1080p, borderless windowed, with the frame limit on.</summary>
public class SafeDisplayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2sd-" + Guid.NewGuid().ToString("n")[..10]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private sealed class FakeRunning : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    private (string Game, GameFolderService Svc, FakeRunning Run, string Name) Make(
        string config,
        string? lm = "[config]\r\nIpAddress=192.168.0.11\r\nServer=127.0.0.1:28080\r\nWindowed=True\r\nBorderlessWindow=False\r\n[display]\r\nResolution=480p\r\nFramerateLimit=True\r\n",
        string? snow = "[Game_Config]\r\nServer=127.0.0.1:28080\r\nPCB_IpAddress=192.168.0.10\r\nLM_IpAddress=192.168.0.11\r\nSerial=AbC9\r\nFramerateLimit=False\r\nOpeningScreenSkip=0\r\nPCB_Resolution=3\r\n",
        string name = "Cab")
    {
        var game = Path.Combine(_root, "EXVS2IB-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
        if (config is not null) File.WriteAllText(Path.Combine(game, "config.ini"), config);
        if (lm is not null) File.WriteAllText(Path.Combine(game, "lmnfig.ini"), lm);
        if (snow is not null) File.WriteAllText(Path.Combine(game, "SnowLauncher.ini"), snow);
        var run = new FakeRunning();
        var svc = new GameFolderService(Path.Combine(game, "data"), run, new LogFeed());
        return (game, svc, run, svc.Add(game, name).Name);
    }

    static string Ini(string folder, string file = "config.ini") => File.ReadAllText(Path.Combine(folder, file));
    static byte[] Bytes(string folder, string file = "config.ini") => File.ReadAllBytes(Path.Combine(folder, file));

    [Fact]
    public void DisplayIsSafe_accepts_any_capitalization_of_the_safe_values()
    {
        Assert.True(GameFolderService.DisplayIsSafe("1080p", "True", "True", "True"));
        Assert.True(GameFolderService.DisplayIsSafe("1080P", "true", "TRUE", "True"));
        Assert.False(GameFolderService.DisplayIsSafe("2k", "True", "True", "True"));
        Assert.False(GameFolderService.DisplayIsSafe("1080p", "False", "True", "True"));
        Assert.False(GameFolderService.DisplayIsSafe("1080p", "True", "False", "True"));
        Assert.False(GameFolderService.DisplayIsSafe("1080p", "True", "True", "False"));
        Assert.False(GameFolderService.DisplayIsSafe("1080p", "True", "True", null));
    }

    [Fact]
    public void EnsureSafeDisplay_rewrites_an_unsafe_cab_with_a_backup_and_leaves_everything_else()
    {
        var (game, svc, _, name) = Make("; keep me\r\n[config]\r\nserial=AbC9\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\nWindowed=False\r\nBorderlessWindow=False\r\n[display]\r\nResolution=2k\r\nFramerateLimit=False\r\n");
        var lmBefore = Ini(game, "lmnfig.ini");
        var notice = svc.EnsureSafeDisplay(name);
        Assert.Equal(GameFolderService.SafeDisplayNotice, notice);
        Assert.Equal(GameFolderService.SafeDisplayNotice, svc.State(name).SafeDisplayNotice);
        var cfg = Ini(game);
        Assert.Contains("; keep me", cfg);
        Assert.Contains("serial=AbC9", cfg);
        Assert.Contains("IpAddress=192.168.0.10", cfg);
        Assert.Contains("Server=127.0.0.1:28080", cfg);
        Assert.Contains("Windowed=True", cfg);
        Assert.Contains("BorderlessWindow=True", cfg);
        Assert.Contains("Resolution=1080p", cfg);
        Assert.Contains("FramerateLimit=True", cfg);
        Assert.DoesNotContain("Resolution=2k", cfg);
        Assert.DoesNotContain("\n", cfg.Replace("\r\n", ""));
        var raw = Bytes(game);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        var baks = Directory.GetFiles(game, "config.ini.bak-web-*");
        Assert.NotEmpty(baks);
        Assert.Contains("Resolution=2k", File.ReadAllText(baks[0]));
        Assert.Equal(lmBefore, Ini(game, "lmnfig.ini"));
        var snow = Ini(game, "SnowLauncher.ini");
        Assert.Contains("FramerateLimit=True", snow);
        Assert.Contains("PCB_Resolution=3", snow);
        // Auto display writes are backed up, but they must not replace the Game folders Undo entry (a later
        // Undo would otherwise undo display instead of the player's last save, such as a seat change).
        Assert.False(svc.Undo(name).Ok);
        Assert.Contains("Resolution=1080p", Ini(game));
        var skip = svc.Preview(name, new GameFolderEdit { OpeningScreenSkip = "SkipAll" });
        Assert.True(svc.Apply(skip.Id).Ok);
        Assert.Contains("OpeningScreenSkip=SkipAll", Ini(game));
        Assert.True(svc.Undo(name).Ok);
        Assert.DoesNotContain("OpeningScreenSkip=SkipAll", Ini(game));
        Assert.Contains("Resolution=1080p", Ini(game));
    }

    [Fact]
    public void EnsureSafeDisplay_is_a_no_op_when_the_cab_is_already_safe()
    {
        var (game, svc, _, name) = Make("[config]\r\nWindowed=True\r\nBorderlessWindow=True\r\n[display]\r\nResolution=1080p\r\nFramerateLimit=True\r\n", snow: null);
        var before = Bytes(game);
        Assert.Null(svc.EnsureSafeDisplay(name));
        Assert.Null(svc.State(name).SafeDisplayNotice);
        Assert.Equal(before, Bytes(game));
        Assert.Empty(Directory.GetFiles(game, "config.ini.bak-web-*"));
    }

    [Fact]
    public void EnsureSafeDisplay_does_not_rewrite_safe_values_that_only_differ_in_case()
    {
        var (game, svc, _, name) = Make("[config]\r\nWindowed=true\r\nBorderlessWindow=TRUE\r\n[display]\r\nResolution=1080P\r\nFramerateLimit=True\r\n", snow: null);
        var before = Bytes(game);
        Assert.Null(svc.EnsureSafeDisplay(name));
        Assert.Equal(before, Bytes(game));
    }

    [Fact]
    public void EnsureSafeDisplay_adds_missing_display_keys_and_leaves_other_keys()
    {
        var (game, svc, _, name) = Make("[config]\r\nServer=127.0.0.1:28080\r\n", snow: null);
        Assert.Equal(GameFolderService.SafeDisplayNotice, svc.EnsureSafeDisplay(name));
        var cfg = IniText.Parse(Bytes(game));
        Assert.Equal("127.0.0.1:28080", cfg.Get("config", "Server"));
        Assert.Equal("1080p", cfg.Get("display", "Resolution"));
        Assert.Equal("True", cfg.Get("config", "Windowed"));
        Assert.Equal("True", cfg.Get("config", "BorderlessWindow"));
        Assert.Equal("True", cfg.Get("display", "FramerateLimit"));
    }

    [Fact]
    public void EnsureSafeDisplay_skips_a_running_cab_and_a_folder_with_no_config()
    {
        var (game, svc, run, name) = Make("[config]\r\nWindowed=False\r\n[display]\r\nResolution=720p\r\n", snow: null);
        var before = Bytes(game);
        run.Running = "the game is running";
        Assert.Null(svc.EnsureSafeDisplay(name));
        Assert.Equal(before, Bytes(game));
        run.Running = null;

        File.Delete(Path.Combine(game, "config.ini"));
        Assert.Null(svc.EnsureSafeDisplay(name));
        Assert.False(File.Exists(Path.Combine(game, "config.ini")));
    }

    [Fact]
    public void EnsureSafeDisplayAll_fixes_only_the_unsafe_cabs()
    {
        var (a, svc, _, nameA) = Make("[config]\r\nWindowed=False\r\n[display]\r\nResolution=720p\r\nFramerateLimit=True\r\n", snow: null, name: "One");
        var bGame = Path.Combine(_root, "cab-two");
        Directory.CreateDirectory(bGame);
        File.WriteAllBytes(Path.Combine(bGame, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(bGame, "config.ini"), "[config]\r\nWindowed=True\r\nBorderlessWindow=True\r\n[display]\r\nResolution=1080p\r\nFramerateLimit=True\r\n");
        var nameB = svc.Add(bGame, "Two").Name;
        var cGame = Path.Combine(_root, "cab-three");
        Directory.CreateDirectory(cGame);
        File.WriteAllBytes(Path.Combine(cGame, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(cGame, "config.ini"), "[config]\r\nWindowed=False\r\n[display]\r\nResolution=4k\r\n");
        var nameC = svc.Add(cGame, "Three").Name;
        var done = svc.EnsureSafeDisplayAll();
        Assert.Contains(done, x => x.Name == nameA && x.Notice == GameFolderService.SafeDisplayNotice);
        Assert.DoesNotContain(done, x => x.Name == nameB);
        Assert.Contains(done, x => x.Name == nameC && x.Notice == GameFolderService.SafeDisplayNotice);
        Assert.Contains("Resolution=1080p", Ini(a));
        Assert.Contains("Resolution=1080p", Ini(bGame));
        Assert.Contains("Resolution=1080p", Ini(cGame));
        Assert.Contains("Windowed=True", Ini(cGame));
        Assert.Contains("BorderlessWindow=True", Ini(cGame));
        Assert.Contains("FramerateLimit=True", Ini(cGame));
    }

    [Fact]
    public void Graphics_page_hides_cab_resolution_and_exclusive_fullscreen_but_keeps_the_code()
    {
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("cabDisplayLocked = true", app);
        Assert.Contains("f.safeDisplayNotice", app);
        Assert.Contains(GameFolderService.SafeDisplayHint, app);
        Assert.Contains("el(\"label\", {}, \"Cab resolution\", res)", app);
        Assert.Contains("full: \"Fullscreen\"", app);
        Assert.Contains("if (!cabDisplayLocked)", app);
        Assert.Contains("cabDisplayLocked", app);
        Assert.Contains("el(\"label\", {}, \"LM resolution\", lres)", app);
        Assert.Contains("el(\"label\", {}, \"Cab opening screens\", skip)", app);
    }
}
