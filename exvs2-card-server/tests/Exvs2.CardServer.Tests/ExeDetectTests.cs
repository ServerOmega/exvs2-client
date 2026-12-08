using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 15 (2026-11-19) follow-up: Original from the first backup, "Patched + unknown changes", status cache.
/// Synthetic dummy exes and patch files only; no game bytes, offsets or real patch data.</summary>
public class ExeDetectTests
{
    private sealed class NotRunning : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    private sealed class Env : IDisposable
    {
        public string Root = "", Game = "", Exe = "", Patches = "";
        public ExePatchService Svc = null!; public NotRunning Run = new();
        public byte[] Original = Array.Empty<byte>(), Patched = Array.Empty<byte>();
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static Env Make(bool withPatchFile = true)
    {
        var e = new Env { Root = Path.Combine(Path.GetTempPath(), "exvs2ed-" + Guid.NewGuid().ToString("n")[..10]) };
        e.Game = Path.Combine(e.Root, "EXVS2IB_V29"); Directory.CreateDirectory(e.Game);
        var data = Path.Combine(e.Root, "data"); Directory.CreateDirectory(data);
        var (original, patched, _, json) = ExePatchFormatTests.MakePatch();
        e.Original = original; e.Patched = patched;
        e.Exe = Path.Combine(e.Game, "vsac29_Release.exe");
        File.WriteAllBytes(e.Exe, original);
        File.WriteAllText(Path.Combine(e.Game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        var games = new GameFolderService(data, e.Run, new LogFeed());
        games.Add(e.Game, "Cab 1");
        e.Patches = Path.Combine(data, "patches"); Directory.CreateDirectory(e.Patches);
        if (withPatchFile) File.WriteAllText(Path.Combine(e.Patches, "sample.json"), json);
        var dir = e.Patches;
        e.Svc = new ExePatchService(data, games, e.Run, new LogFeed(), () => dir);
        return e;
    }

    [Fact]
    public void Exe_equal_to_the_first_original_backup_is_Original_even_without_fingerprints_or_patch_files()
    {
        using var e = Make();
        Assert.True(e.Svc.Apply("Cab 1", new[] { e.Svc.ListPatches()[0].Id }).Ok);     // makes the first original backup
        Assert.NotNull(ExePatchService.FirstBackup(e.Exe));
        File.Delete(Path.Combine(e.Patches, "sample.json"));
        File.WriteAllBytes(e.Exe, e.Original);                                          // put the original back by hand
        var st = e.Svc.Status("Cab 1");
        Assert.Equal(("original", "Original"), (st.State, st.Label));
        Assert.Contains("first original backup", st.Note);
    }

    [Fact]
    public void Known_patch_plus_other_changed_bytes_is_Patched_with_unknown_changes()
    {
        using var e = Make();
        Assert.True(e.Svc.Apply("Cab 1", new[] { e.Svc.ListPatches()[0].Id }).Ok);
        Assert.Equal("patched", e.Svc.Status("Cab 1").State);
        var bytes = File.ReadAllBytes(e.Exe);
        bytes[0x400] ^= 0x5A;                                                           // a change no patch explains
        File.WriteAllBytes(e.Exe, bytes);
        var st = e.Svc.Status("Cab 1");
        Assert.Equal("patched-plus", st.State);
        Assert.Equal("Patched: Sample (synthetic) + unknown changes", st.Label);
        Assert.Contains("no loaded patch explains", st.Note);
        Assert.Contains(st.ChangedRanges!, r => r.StartsWith("0x400", StringComparison.OrdinalIgnoreCase) || r.Contains("400"));
    }

    [Fact]
    public void Only_unknown_changes_against_the_backup_is_Patched_unknown()
    {
        using var e = Make();
        Assert.True(e.Svc.Apply("Cab 1", new[] { e.Svc.ListPatches()[0].Id }).Ok);
        Assert.True(e.Svc.Undo("Cab 1").Ok);
        var bytes = (byte[])e.Original.Clone(); bytes[0x200] ^= 0x01;
        File.WriteAllBytes(e.Exe, bytes);
        var st = e.Svc.Status("Cab 1");
        Assert.Equal(("modified", "Patched (unknown changes)"), (st.State, st.Label));
        Assert.Single(st.ChangedRanges!);
    }

    [Fact]
    public void Unexplained_is_false_inside_patch_edits_and_when_names_come_only_from_the_ledger()
    {
        var o = new byte[64]; var d = (byte[])o.Clone(); d[10] = 1; d[11] = 2;
        var edit = new ExePatchEdit(10, new byte[] { 0, 0 }, new byte[] { 1, 2 });
        Assert.False(ExePatchService.Unexplained(o, d, new[] { edit }, false));
        d[40] = 9;
        Assert.True(ExePatchService.Unexplained(o, d, new[] { edit }, false));
        Assert.False(ExePatchService.Unexplained(o, d, Array.Empty<ExePatchEdit>(), true));
        Assert.True(ExePatchService.Unexplained(o, new byte[65], new[] { edit }, false));
    }

    [Fact]
    public void Status_is_cached_until_the_exe_changes_and_running_is_always_fresh()
    {
        using var e = Make();
        var a = e.Svc.Status("Cab 1");
        e.Run.Running = "Cab 1 is running";
        var b = e.Svc.Status("Cab 1");
        Assert.Equal(a.CurrentSha256, b.CurrentSha256);
        Assert.Equal("Cab 1 is running", b.Running);
        e.Run.Running = null;
        File.WriteAllBytes(e.Exe, e.Patched);
        File.SetLastWriteTimeUtc(e.Exe, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal("patched", e.Svc.Status("Cab 1").State);
    }

    [Fact]
    public void A_fresh_exe_rewritten_within_the_same_file_time_is_read_again()
    {
        // [2026-12-07] the cause of an old flaky failure: a same-size rewrite inside one file-time tick kept the cached status
        using var e = Make();
        Assert.True(e.Svc.Apply("Cab 1", new[] { e.Svc.ListPatches()[0].Id }).Ok);
        var when = File.GetLastWriteTimeUtc(e.Exe);
        Assert.Equal("patched", e.Svc.Status("Cab 1").State);
        var bytes = File.ReadAllBytes(e.Exe);
        bytes[0x400] ^= 0x5A;
        File.WriteAllBytes(e.Exe, bytes);
        File.SetLastWriteTimeUtc(e.Exe, when);                                         // same size, same time
        Assert.Equal("patched-plus", e.Svc.Status("Cab 1").State);
    }

    [Fact]
    public void Game_folders_list_reuses_the_cabs_list_and_hook_settings_still_link_from_settings()
    {
        string T(string f) => System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(f)!);
        Assert.Contains("id=\"cabrows\"", T("games.html"));
        Assert.Contains("id=\"cabfolders\"", T("games.html"));
        Assert.Contains("id=\"cabrows\"", T("cabs.html"));
        Assert.Contains("/settings/hook", T("app.js"));
    }
}
