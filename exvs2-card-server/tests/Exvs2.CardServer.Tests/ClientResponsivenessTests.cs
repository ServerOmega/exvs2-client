using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-23] "The Client window goes unresponsive, especially with several cabs." On the game PC one process scan that
/// read MainModule for every process took ~0.8 s (147 processes), and the window ran several scans per cab on its UI
/// thread every 2 s (and N×(N+2) on every activation). Scans now read the path only for name matches, and the window
/// gathers on a worker thread.
/// </summary>
public class ClientResponsivenessTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d!.FullName;
    }
    private static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));

    private static bool Cab(string n) => string.Equals(n, ExactExeRunningCheck.CabExe, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Process_scan_reads_the_path_only_for_processes_whose_name_matches()
    {
        var reads = 0;
        var names = Enumerable.Range(0, 150).Select(i => "svchost" + i).Concat(new[] { "vsac29_Release", "vsac29_Release_LM", "exvs2-client" }).ToList();
        var hits = new List<CabRunningCheck.RunningExe>();
        for (var i = 0; i < names.Count; i++)
        {
            var n = names[i];
            if (CabRunningCheck.Match(i, n, () => { reads++; return Path.Combine("games", "EXVS2IB_V29_P2", n + ".exe"); }, Cab) is { } hit) hits.Add(hit);
        }
        Assert.Equal(1, reads);                                   // not 153
        var h = Assert.Single(hits);
        Assert.Equal(Path.Combine("games", "EXVS2IB_V29_P2", "vsac29_Release.exe"), h.Path);
    }

    [Fact]
    public void Process_scan_still_counts_a_matching_process_whose_path_cant_be_read_and_checks_the_real_file_name()
    {
        Assert.Equal(new CabRunningCheck.RunningExe(7, null), CabRunningCheck.Match(7, "vsac29_Release", () => null, Cab));
        // name matched but the image is something else (renamed copy): not this cab
        Assert.Null(CabRunningCheck.Match(8, "vsac29_Release", () => Path.Combine("x", "other.exe"), Cab));
        // the game LM in the same folder never counts as the cab
        Assert.Null(CabRunningCheck.Match(9, "vsac29_Release_LM", () => throw new InvalidOperationException("path read for a non-match"), Cab));
        // predicates that take the name without .exe still work (exe patcher: any vsac29*.exe)
        Assert.NotNull(CabRunningCheck.Match(10, "vsac29_Release", () => Path.Combine("g", "vsac29_Release.exe"), CabRunningCheck.IsGameExe));
    }

    [Fact]
    public void Windows_scans_use_QueryFullProcessImageName_and_MainModule_only_as_a_fallback()
    {
        var src = Src("Exvs2.CardServer.Local", "GameFiles", "CabRunning.cs");
        Assert.Contains("QueryFullProcessImageNameW", src);
        Assert.Contains("const uint QueryLimitedInformation = 0x1000", src);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(src, @"MainModule\?\.FileName"));   // only inside ImagePath
        Assert.Contains("hit = Match(pid, name, () => ImagePathOfPid(pid), fileNameMatches);", src);   // name from the (briefly reused) process list, path only for name matches
    }

    [Fact]
    public void Home_gathers_with_one_scan_per_pass_and_never_overlaps_refreshes()
    {
        // [2026-12-01] the Client window is gone; Home asks the server once every 2 s, one process scan per answer
        var shell = Src("Exvs2.CardServer", "Web", "ClientShell.cs");
        var js = Src("Exvs2.CardServer", "Web", "wwwroot", "home.js");
        Assert.Contains("var running = games.Count > 0 ? SafeRunning() : new();", shell);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(shell, @"= games\.Count > 0 \? SafeRunning\(\)"));
        Assert.Contains("setInterval(() => { if (!document.hidden) refresh(); }, 2000);", js);
        Assert.Contains("if (drawing) return; drawing = true;", js);
    }

    [Fact]
    public async Task Cab_state_reads_a_testmode_file_the_game_holds_open_for_writing()
    {
        await using var c = await TestClient.Start();
        var game = Path.Combine(c.Dir, "CabHeld");
        Directory.CreateDirectory(Path.Combine(game, "29"));
        File.WriteAllBytes(Path.Combine(game, ExactExeRunningCheck.CabExe), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        var tm = Path.Combine(game, "29", "testmode_pcb.json");
        File.WriteAllText(tm, "{\"networkId\":2}");
        var e = c.Rt.Games.Add(game, "Held");
        // the game keeps its own handle open with write access (sharing read and write)
        using var held = new FileStream(tm, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var st = c.Rt.Games.State(e.Name);
        Assert.True(st.HasTestMode);
    }
}
