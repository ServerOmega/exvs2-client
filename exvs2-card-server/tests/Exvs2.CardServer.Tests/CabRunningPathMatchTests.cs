using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Exact folder match (V29 vs V29_P2), one running-state source, Play/Stop as explicit intents, save while running.</summary>
public class CabRunningPathMatchTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d!.FullName;
    }
    private static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));
    private static string Asset(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    [Fact]
    public void SameFolder_and_IsUnder_tell_V29_apart_from_V29_P2()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-cab-path-" + Guid.NewGuid().ToString("n"));
        var v29 = Path.Combine(root, "EXVS2IB_V29");
        var p2 = Path.Combine(root, "EXVS2IB_V29_P2");
        var p3 = Path.Combine(root, "EXVS2IB_V29_P3");
        Directory.CreateDirectory(v29);
        Directory.CreateDirectory(p2);
        Directory.CreateDirectory(p3);
        try
        {
            Assert.True(CabRunningCheck.SameFolder(v29, v29 + Path.DirectorySeparatorChar));
            Assert.True(CabRunningCheck.SameFolder(v29, Path.Combine(v29, ".")));
            Assert.False(CabRunningCheck.SameFolder(v29, p2));
            Assert.False(CabRunningCheck.SameFolder(v29, p3));
            Assert.False(CabRunningCheck.IsUnder(v29, p2));
            Assert.False(CabRunningCheck.IsUnder(v29, Path.Combine(p2, CabRunningCheck.CabExe)));
            Assert.True(CabRunningCheck.IsUnder(v29, Path.Combine(v29, CabRunningCheck.CabExe)));
            Assert.True(CabRunningCheck.IsUnder(v29, v29));
            Assert.False(CabRunningCheck.NormDir(p2).StartsWith(CabRunningCheck.NormDir(v29), StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void RunningInFrom_counts_only_the_cab_exe_in_that_exact_folder_not_the_LM_or_a_sibling()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-cab-run-" + Guid.NewGuid().ToString("n"));
        var v29 = Path.Combine(root, "EXVS2IB_V29");
        var p2 = Path.Combine(root, "EXVS2IB_V29_P2");
        var cab = Path.Combine(v29, CabRunningCheck.CabExe);
        var lm = Path.Combine(v29, "vsac29_Release_LM.exe");
        var sibling = Path.Combine(p2, CabRunningCheck.CabExe);
        Assert.Null(CabRunningCheck.RunningInFrom(v29, new string?[] { lm }));
        Assert.Null(CabRunningCheck.RunningInFrom(v29, new string?[] { sibling }));
        Assert.NotNull(CabRunningCheck.RunningInFrom(v29, new string?[] { cab }));
        Assert.Null(CabRunningCheck.RunningInFrom(p2, new string?[] { cab }));
        Assert.NotNull(CabRunningCheck.RunningInFrom(v29, new string?[] { null }));
        Assert.True(CabRunningCheck.IsCabExe(CabRunningCheck.CabExe));
        Assert.False(CabRunningCheck.IsCabExe("vsac29_Release_LM.exe"));
        Assert.True(CabRunningCheck.IsGameExe("vsac29_Release_LM.exe"));
        Assert.Equal(CabRunningCheck.CabExe, ExactExeRunningCheck.CabExe);
    }

    [Fact]
    public void Play_and_Stop_are_explicit_intents_and_a_stale_Stop_never_starts()
    {
        Assert.Equal(CabPlayIntent.Action.Start, CabPlayIntent.Decide(CabPlayIntent.Kind.Start, isRunning: false));
        Assert.Equal(CabPlayIntent.Action.Stop, CabPlayIntent.Decide(CabPlayIntent.Kind.Stop, isRunning: true));
        Assert.Equal(CabPlayIntent.Action.Refresh, CabPlayIntent.Decide(CabPlayIntent.Kind.Stop, isRunning: false));
        Assert.Equal(CabPlayIntent.Action.Refresh, CabPlayIntent.Decide(CabPlayIntent.Kind.Start, isRunning: true));
    }

    [Fact]
    public void Home_and_web_UI_refresh_when_Play_or_Stop_disagrees_with_live_state()
    {
        // [2026-12-01] the Client window is gone; Home re-checks live state before Play / Stop
        var mw = Asset("home.js");
        Assert.Contains("a stale Stop never starts this cab", mw);
        Assert.Contains("await refresh(); if (!rows.get(id)?.cab.running) return;", mw);
        Assert.Contains("await refresh(); if (rows.get(id)?.cab.running) return;", mw);
        Assert.Contains("SafeRunning()", Src("Exvs2.CardServer", "Web", "ClientShell.cs"));

        var js = Asset("app.js") + Asset("parity.js");
        Assert.Contains("stale Stop never starts", js);
        Assert.Contains("wantStop !== playing", js);
        Assert.Contains("now !== stop", js);
        Assert.Contains("Cab is running: changes apply after the cab restarts", js);
        Assert.DoesNotContain("Cab running: close it to save", js);
        Assert.Contains("class: \"pill warn\"", js);
        Assert.Contains("Undo is blocked while the cab is running", js);
        Assert.Contains("disabled: !!f.running, title: f.running ? \"Undo is blocked", js);

        var binds = Asset("binds.js");
        Assert.Contains("Cab is running: changes apply after the cab restarts", binds);
        Assert.DoesNotContain("Running: close it to save", binds);
        Assert.Contains("Undo is blocked while the cab is running", binds);
        Assert.Contains("$(\"#pvok\").disabled = !p.rows.length;", binds);
    }

    [Fact]
    public void Hook_DLL_install_and_exe_patches_stay_blocked_while_the_cab_is_running()
    {
        var js = Asset("app.js");
        Assert.Contains("disabled: !!f.running || !f.hasOriginalBackup, onclick: undo", js);
        Assert.Contains("Restore original exe", js);
        var hook = Src("Exvs2.CardServer.Local", "GameFiles", "HookDllSettings.cs");
        Assert.Contains("if (Busy(folder) is { } why) throw new GameFolderException(\"Close the cab first: \" + why + \".\");", hook);
        Assert.Contains("public string Install(string folder", hook);
        // SetValue must not call Busy
        var set = hook[hook.IndexOf("public string SetValue", StringComparison.Ordinal)..hook.IndexOf("public string Install", StringComparison.Ordinal)];
        Assert.DoesNotContain("Busy(folder)", set);
        var games = Src("Exvs2.CardServer.Local", "GameFiles", "GameFolderService.cs");
        var apply = games[games.IndexOf("private GameFolderResult ApplyCore", StringComparison.Ordinal)..games.IndexOf("public GameFolderResult Undo", StringComparison.Ordinal)];
        Assert.DoesNotContain("if (_running.RunningIn(p.Folder) is { } why)", apply);
        Assert.Contains("CabFileIo.IsLock", apply);
        Assert.Contains("changes apply after the cab restarts", apply);
        var undo = games[games.IndexOf("private GameFolderResult UndoCore", StringComparison.Ordinal)..];
        Assert.Contains("RunningIn(e.Path)", undo);
        Assert.Contains("Undo moves files and stays blocked while the cab is running", undo);
    }

    private sealed class FakeRunning : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    [Fact]
    public void Save_while_running_writes_files_and_a_locked_file_is_reported_without_killing_anything()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-cab-save-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var game = Path.Combine(root, "EXVS2IB_V29");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, CabRunningCheck.CabExe), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n[display]\r\nResolution=720p\r\n");
        File.WriteAllText(Path.Combine(game, "lmnfig.ini"), "[config]\r\n");
        var run = new FakeRunning();
        var svc = new GameFolderService(Path.Combine(root, "data"), run);
        var e = svc.Add(game, "Cab 1 (Test)");
        run.Running = "the game is running from this folder; close it first";
        var p = svc.Preview(e.Id, new GameFolderEdit { Resolution = "1080p" });
        Assert.NotNull(p.Running);
        Assert.Contains(p.Notes, n => n.Contains("changes apply after the cab restarts", StringComparison.OrdinalIgnoreCase));
        var r = svc.Apply(p.Id);
        Assert.True(r.Ok);
        Assert.Contains("restarts", r.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Resolution=1080p", File.ReadAllText(Path.Combine(game, "config.ini")));
        Assert.False(svc.Undo(e.Id).Ok);
        Assert.Contains("blocked while the cab is running", svc.Undo(e.Id).Message);

        // Locked file: exclusive lock, then a new preview/apply should return a clear message and leave files put back.
        var q = svc.Preview(e.Id, new GameFolderEdit { Resolution = "4k" });
        var cfg = Path.Combine(game, "config.ini");
        using (var lockStream = new FileStream(cfg, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = svc.Apply(q.Id);
            Assert.False(locked.Ok);
            Assert.Contains("locked", locked.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("not stopped", locked.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("killed", locked.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("Resolution=1080p", File.ReadAllText(cfg));
        try { Directory.Delete(root, true); } catch { }
    }
}
