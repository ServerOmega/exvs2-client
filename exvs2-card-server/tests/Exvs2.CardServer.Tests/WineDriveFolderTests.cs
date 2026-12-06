using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-28] The Linux cab runs as <c>F:\vsac29_Release.exe</c> (F: = its game folder). Its folder used to be "can't be told", so
/// Stop found no process to end ("button is broken") and Play saw an unknown game running. The drive is mapped through the
/// process's own <c>&lt;WINEPREFIX&gt;/dosdevices</c> links now.
/// </summary>
public class WineDriveFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-winedrive-" + Guid.NewGuid().ToString("N"));
    public WineDriveFolderTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string MakePrefix(string name, string? fTarget, bool relative = false)
    {
        var pfx = Path.Combine(_root, name, "pfx");
        var dev = Path.Combine(pfx, "dosdevices");
        Directory.CreateDirectory(dev);
        Directory.CreateDirectory(Path.Combine(pfx, "drive_c"));
        File.CreateSymbolicLink(Path.Combine(dev, "c:"), "../drive_c");
        if (fTarget is not null) File.CreateSymbolicLink(Path.Combine(dev, "f:"), relative ? Path.GetRelativePath(dev, fTarget) : fTarget);
        return pfx;
    }

    [Fact]
    public void F_drive_maps_to_the_game_folder_through_the_prefix_links()
    {
        if (!OperatingSystem.IsLinux()) return;
        var game = Path.Combine(_root, "games", "EXVS2IB_V29"); Directory.CreateDirectory(game);
        var pfx = MakePrefix("p1", game);
        var drive = (char c) => CabRunningCheck.DriveTarget(pfx + "/", c);   // WINEPREFIX carries a trailing slash under Proton
        Assert.Equal(game, CabRunningCheck.FolderOf(@"F:\vsac29_Release.exe", () => null, drive));
        Assert.Equal(game, CabRunningCheck.FolderOf(@"f:\vsac29_Release.exe", () => null, drive));
        Assert.Equal(Path.Combine(game, "sub"), CabRunningCheck.FolderOf(@"F:\sub\vsac29_Release.exe", () => null, drive));
    }

    [Fact]
    public void Relative_drive_links_resolve_from_dosdevices()
    {
        if (!OperatingSystem.IsLinux()) return;
        var game = Path.Combine(_root, "games", "G1"); Directory.CreateDirectory(game);
        var pfx = MakePrefix("p2", game, relative: true);
        Assert.Equal(game, CabRunningCheck.DriveTarget(pfx, 'f'));
    }

    [Fact]
    public void Unmapped_drives_still_cannot_be_told()
    {
        if (!OperatingSystem.IsLinux()) return;
        var pfx = MakePrefix("p3", null);
        Assert.Null(CabRunningCheck.DriveTarget(pfx, 'f'));
        Assert.Null(CabRunningCheck.FolderOf(@"F:\vsac29_Release.exe", () => null, c => CabRunningCheck.DriveTarget(pfx, c)));
        Assert.Null(CabRunningCheck.FolderOf(@"C:\games\vsac29_Release.exe", () => null));   // no map given
    }

    [Fact]
    public void A_process_maps_its_drive_with_its_own_WINEPREFIX()
    {
        if (!OperatingSystem.IsLinux()) return;
        var gameA = Path.Combine(_root, "games", "A"); Directory.CreateDirectory(gameA);
        var gameB = Path.Combine(_root, "games", "B"); Directory.CreateDirectory(gameB);
        var pa = MakePrefix("pa", gameA); var pb = MakePrefix("pb", gameB);
        string Proc(string n, string pfx) { var d = Path.Combine(_root, "proc", n); Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "environ"), "HOME=/x\0WINEPREFIX=" + pfx + "/\0LANG=C\0"); return d; }
        Assert.Equal(gameA, CabRunningCheck.WineDrive(Proc("1", pa))('F'));
        Assert.Equal(gameB, CabRunningCheck.WineDrive(Proc("2", pb))('F'));
        var none = Path.Combine(_root, "proc", "3"); Directory.CreateDirectory(none);
        Assert.Null(CabRunningCheck.WineDrive(none)('F'));   // no environ readable
    }

    /// <summary>The whole scan: a real process whose command line is F:\vsac29_Release.exe is found, with the game folder.</summary>
    [Fact]
    public void A_running_F_drive_cab_is_found_with_its_folder()
    {
        if (!OperatingSystem.IsLinux()) return;
        var game = Path.Combine(_root, "games", "EXVS2IB_V29"); Directory.CreateDirectory(game);
        var pfx = MakePrefix("pr", game);
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        // "sleep 30; :" is not a single command, so bash (sh on Arch/CachyOS) does not exec sleep and drop the F:\ argument
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("sleep 30; :"); psi.ArgumentList.Add(@"F:\vsac29_Release.exe");
        psi.Environment["WINEPREFIX"] = pfx + "/";
        using var p = System.Diagnostics.Process.Start(psi)!;
        try
        {
            CabRunningCheck.ForgetProcessList();   // [2026-12-06 perf] the process list is reused for 500 ms: a cab started by the Client forgets it
            var hit = CabRunningCheck.RunningExes(CabRunningCheck.IsCabExe).FirstOrDefault(x => x.Pid == p.Id);
            Assert.Equal(p.Id, hit.Pid);
            Assert.Equal(Path.Combine(game, "vsac29_Release.exe"), hit.Path);
            Assert.NotNull(new Exvs2.CardServer.Local.Parity.CabProcessControl().Find(Path.Combine(game, "vsac29_Release.exe")).Where(x => x == p.Id).Select(x => (int?)x).FirstOrDefault());
            Assert.Null(CabRunningCheck.RunningInFrom(Path.Combine(game, "other"), new[] { hit.Path }));
            Assert.NotNull(CabRunningCheck.RunningInFrom(game, new[] { hit.Path }));
        }
        finally { try { p.Kill(true); } catch (InvalidOperationException) { } }
    }
}
