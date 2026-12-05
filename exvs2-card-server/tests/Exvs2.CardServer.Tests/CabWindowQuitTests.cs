using Exvs2.CardServer.Local.Arrange;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04] Closing the game window ends a leftover cab or official LM process in that folder only.</summary>
public sealed class CabWindowQuitTests
{
    private sealed class Procs : ICabProcessControl
    {
        public readonly Dictionary<string, List<int>> ByExe = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<int> Exited = new();
        public readonly List<CabKillTarget> Trees = new();
        public IReadOnlyList<int> Find(string exePath) => ByExe.TryGetValue(Path.GetFullPath(exePath), out var l) ? l.Where(p => !Exited.Contains(p)).ToList() : new List<int>();
        public bool AskToClose(int pid) => true;
        public bool HasExited(int pid) => Exited.Contains(pid);
        public void Kill(int pid) => Exited.Add(pid);
        public IReadOnlyList<int> KillTree(CabKillTarget t) { Trees.Add(t); Exited.Add(t.Pid); return new[] { t.Pid }; }
    }

    private static GameFolderEntry Folder(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, ExactExeRunningCheck.CabExe), new byte[64]);
        File.WriteAllBytes(Path.Combine(path, CabWatch.LmExe), new byte[64]);
        return new GameFolderEntry { Id = name, Name = name, Path = path };
    }

    private static CabWindow Win(int pid, nint handle = 1) =>
        new(handle, pid, new PxRect(0, 0, 1280, 720), Insets.Zero);

    [Fact]
    public void A_closed_window_ends_only_that_folders_leftover_process()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-wq-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var a = Folder(root, "CabA"); var b = Folder(root, "CabB");
            var procs = new Procs();
            procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a.Path))] = new() { 11 };
            procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(b.Path))] = new() { 22 };
            var windows = new Dictionary<int, List<CabWindow>> { [11] = new() { Win(11) }, [22] = new() { Win(22) } };
            var now = new DateTime(2026, 12, 4, 19, 0, 0, DateTimeKind.Utc);
            var log = new LogFeed();
            var q = new CabWindowQuit(() => new[] { a, b }, procs, pid => windows.TryGetValue(pid, out var w) ? w : Array.Empty<CabWindow>(),
                (g, pid) => new CabKillTarget(pid), log, utcNow: () => now) { Linger = TimeSpan.FromSeconds(2) };

            Assert.Empty(q.Tick());                                   // first seen with a window
            windows[11].Clear();
            Assert.Empty(q.Tick());                                   // just went away: wait
            now = now.AddSeconds(2);
            var ended = q.Tick();
            Assert.Equal(new[] { 11 }, ended);
            Assert.Equal(11, Assert.Single(procs.Trees).Pid);
            Assert.DoesNotContain(22, procs.Trees.Select(t => t.Pid));
            Assert.Contains("window closed; ending the process that was still running (pid 11)", log.Since(0).Single().Text);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void A_process_that_never_showed_a_window_is_left_alone()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-wq-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var a = Folder(root, "CabA");
            var procs = new Procs();
            procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a.Path))] = new() { 11 };
            var now = new DateTime(2026, 12, 4, 19, 0, 0, DateTimeKind.Utc);
            var q = new CabWindowQuit(() => new[] { a }, procs, _ => Array.Empty<CabWindow>(),
                (g, pid) => new CabKillTarget(pid), new LogFeed(), utcNow: () => now) { Linger = TimeSpan.FromSeconds(1) };
            q.Tick();
            now = now.AddMinutes(1);
            Assert.Empty(q.Tick());
            Assert.Empty(procs.Trees);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Official_LM_leftover_in_the_same_folder_is_ended_and_a_busy_cab_is_skipped()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-wq-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var a = Folder(root, "CabA");
            var procs = new Procs();
            var lmExe = Path.GetFullPath(Path.Combine(a.Path, CabWatch.LmExe));
            procs.ByExe[lmExe] = new() { 33 };
            var windows = new Dictionary<int, List<CabWindow>> { [33] = new() { Win(33) } };
            var now = new DateTime(2026, 12, 4, 19, 0, 0, DateTimeKind.Utc);
            var busy = false;
            var q = new CabWindowQuit(() => new[] { a }, procs, pid => windows.TryGetValue(pid, out var w) ? w : Array.Empty<CabWindow>(),
                (g, pid) => new CabKillTarget(pid), new LogFeed(), alreadyStopping: _ => busy, utcNow: () => now) { Linger = TimeSpan.FromSeconds(1) };
            q.Tick();
            windows[33].Clear();
            q.Tick();
            now = now.AddSeconds(1);
            busy = true;
            Assert.Empty(q.Tick());
            Assert.Empty(procs.Trees);
            busy = false;
            Assert.Equal(new[] { 33 }, q.Tick());
            Assert.Equal(33, Assert.Single(procs.Trees).Pid);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Home_action_row_has_Start_and_Stop_LM_and_Arrange_game_windows()
    {
        var home = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("home.html")!);
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("home.js")!);
        Assert.Contains("id=\"h-lm-start\"", home);
        Assert.Contains("id=\"h-lm-stop\"", home);
        Assert.Contains(">Arrange game windows<", home);
        Assert.DoesNotContain(">Arrange cabs<", home);
        Assert.Contains("function lmToggleView", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!));
        Assert.Contains("$(\"#h-lm-start\").addEventListener", js);
        Assert.Contains("$(\"#h-lm-stop\").addEventListener", js);
        Assert.Contains("api(\"/api/op/lm/start\"", js);
        Assert.Contains("apiConfirm(\"/api/op/lm/stop\")", js);
        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        Assert.Equal("Arrange game windows", en["extra.arrange_cabs"]);
        Assert.Contains("force-quits the game and everything it started", en["home.stop_cab_confirm"]);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.False(string.IsNullOrWhiteSpace(t["extra.arrange_cabs"]));
            Assert.False(string.IsNullOrWhiteSpace(t["cabs.window_closed_ending"]));
            Assert.Contains("{0}", t["cabs.window_closed_ending"]);
            Assert.Contains("{1}", t["cabs.window_closed_ending"]);
        }
    }
}
