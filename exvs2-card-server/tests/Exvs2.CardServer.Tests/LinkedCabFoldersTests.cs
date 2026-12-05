using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class LinkedCabFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "linkedcab-" + Guid.NewGuid().ToString("N"));
    public LinkedCabFoldersTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private sealed class NotRunning : ICabRunningCheck { public HashSet<string> Busy = new(); public string? RunningIn(string f) => Busy.Contains(CabRunningCheck.Norm(f)) ? "running" : null; }

    /// <summary>Fails on the Nth link, to test rollback.</summary>
    private sealed class FlakyLinker(int failAt) : IDirLinker
    {
        private readonly DefaultDirLinker _real = new(); private int _n;
        public void Create(string link, string target) { if (++_n == failAt) throw new IOException("boom"); _real.Create(link, target); }
        public string? TargetOf(string path) => _real.TargetOf(path);
        public void Remove(string link) => _real.Remove(link);
    }

    private static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }

    private static readonly CardIdentity MainCard = new("12345678901234567890", "C6000000000000000000000000000001");
    private string Main()
    {
        var m = Path.Combine(_root, "EXVS2IB_V29");
        Write(Path.Combine(m, "vsac29_Release.exe"), "EXE");
        Write(Path.Combine(m, "bngrw.dll"), "DLL");
        Write(Path.Combine(m, "config.ini"), "[config]\r\nIpAddress=192.168.1.69\r\n");
        Write(Path.Combine(m, "config.ini.bak-web-1"), "old");
        Write(Path.Combine(m, "SnowLauncher.exe"), "tool");
        Write(Path.Combine(m, "card.ini"), MainCard.ToIni());
        Write(Path.Combine(m, "data", "x64", "big.fhm2d"), new string('x', 5000));
        Write(Path.Combine(m, "mods", "mod_manager.json"), "{}");
        Write(Path.Combine(m, "_re", "secret.txt"), "nope");
        Write(Path.Combine(m, "backup_mods", "a.bin"), "nope");
        Write(Path.Combine(m, "AMCUS", "AMConfig.ini"), "am");
        Write(Path.Combine(m, "29", "testmode_pcb.json"), "{\"seat\":1}");
        Write(Path.Combine(m, "29", "replay_store", "r1.bin"), "replay");
        Write(Path.Combine(m, "29", "replay_store_backup_1", "r0.bin"), "replay");
        return m;
    }

    [Fact]
    public void New_cab_copies_small_files_links_data_and_mods_and_skips_tools_backups_and_replays()
    {
        var main = Main(); var cab = Path.Combine(_root, "EXVS2IB_V29_P2");
        var svc = new LinkedCabFolders(running: new NotRunning());
        var plan = svc.Preview(main, cab);
        Assert.True(plan.Ok, string.Join(";", plan.Problems));
        Assert.False(plan.Convert);
        Assert.Equal(5000 + 2, plan.SharedBytes);
        Assert.False(Directory.Exists(cab)); // preview writes nothing

        svc.Apply(plan);
        var links = new DefaultDirLinker();
        Assert.True(LinkedCabFolders.SamePath(links.TargetOf(Path.Combine(cab, "data"))!, Path.Combine(main, "data")));
        Assert.True(LinkedCabFolders.SamePath(links.TargetOf(Path.Combine(cab, "mods"))!, Path.Combine(main, "mods")));
        Assert.Equal("EXE", File.ReadAllText(Path.Combine(cab, "vsac29_Release.exe")));
        Assert.Null(links.TargetOf(Path.Combine(cab, "29")));
        Assert.True(File.Exists(Path.Combine(cab, "29", "testmode_pcb.json")));
        Assert.True(File.Exists(Path.Combine(cab, "AMCUS", "AMConfig.ini")));
        Assert.True(Directory.Exists(Path.Combine(cab, "29", "replay_store")));
        Assert.False(File.Exists(Path.Combine(cab, "29", "replay_store", "r1.bin")));
        Assert.False(Directory.Exists(Path.Combine(cab, "29", "replay_store_backup_1", "r0.bin")));
        Assert.False(Directory.Exists(Path.Combine(cab, "_re")));
        Assert.False(Directory.Exists(Path.Combine(cab, "backup_mods")));
        Assert.False(File.Exists(Path.Combine(cab, "config.ini.bak-web-1")));
        Assert.False(File.Exists(Path.Combine(cab, "SnowLauncher.exe")));
        Assert.True(File.Exists(Path.Combine(cab, "data", "x64", "big.fhm2d"))); // readable through the link
        Assert.False(Directory.Exists(cab + LinkedCabFolders.CreatingSuffix));
        Assert.All(svc.Status(main, cab), s => Assert.Equal("linked", s.State));
        Assert.Equal("linked", svc.Badge(cab));
        Assert.Equal("own copy", svc.Badge(main));
        // new folder has no card.ini; the main cab's file is untouched
        Assert.False(File.Exists(Path.Combine(cab, "card.ini")));
        Assert.True(CardIdentity.ReadFolder(main)!.SameCard(MainCard));
        Assert.DoesNotContain(plan.Steps, s => s.Kind == LinkedCabFolders.Kind.NewCard);
        Assert.DoesNotContain(plan.Steps, s => s.Kind == LinkedCabFolders.Kind.Copy && s.RelPath == "card.ini");
    }

    [Fact]
    public void New_cab_does_not_write_card_ini_even_when_a_card_factory_is_passed()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var svc = new LinkedCabFolders(running: new NotRunning());
        var given = new CardIdentity("98765432109876543210", "ABCDEF00000000000000000000000002");
        svc.Apply(svc.Preview(main, cab), () => given);
        Assert.False(File.Exists(Path.Combine(cab, "card.ini")));
        Assert.Equal(MainCard.AccessCode, CardIdentity.ReadFolder(main)!.AccessCode);   // main untouched
    }

    [Fact]
    public void Broken_link_badge()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var other = Path.Combine(_root, "gone"); Directory.CreateDirectory(other);
        Directory.CreateDirectory(cab);
        Directory.CreateSymbolicLink(Path.Combine(cab, "data"), other);
        Directory.Delete(other);
        Assert.Equal("broken", new LinkedCabFolders(running: new NotRunning()).Badge(cab));
    }

    [Fact]
    public void Per_cab_exe_is_a_real_file_so_patching_one_cab_never_changes_another()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var svc = new LinkedCabFolders(running: new NotRunning());
        svc.Apply(svc.Preview(main, cab));
        // The patcher writes a temp file and swaps it in; even an in-place write must not reach main.
        File.WriteAllText(Path.Combine(cab, "vsac29_Release.exe"), "PATCHED");
        Assert.Equal("EXE", File.ReadAllText(Path.Combine(main, "vsac29_Release.exe")));
    }

    [Fact]
    public void Unlink_removes_only_the_links_and_never_main_files()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var svc = new LinkedCabFolders(running: new NotRunning());
        svc.Apply(svc.Preview(main, cab));
        var said = svc.Unlink(cab);
        Assert.False(Directory.Exists(Path.Combine(cab, "data")));
        Assert.True(File.Exists(Path.Combine(main, "data", "x64", "big.fhm2d")));
        Assert.True(File.Exists(Path.Combine(main, "mods", "mod_manager.json")));
        Assert.Contains(said, s => s.Contains("no own copy"));
    }

    [Fact]
    public void Failure_midway_leaves_no_half_cab_and_main_untouched()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var svc = new LinkedCabFolders(links: new FlakyLinker(failAt: 2), running: new NotRunning());
        var plan = svc.Preview(main, cab);
        Assert.Throws<IOException>(() => svc.Apply(plan));
        Assert.False(Directory.Exists(cab));
        Assert.False(Directory.Exists(cab + LinkedCabFolders.CreatingSuffix));
        Assert.True(File.Exists(Path.Combine(main, "data", "x64", "big.fhm2d")));
        Assert.True(File.Exists(Path.Combine(main, "mods", "mod_manager.json")));
    }

    [Fact]
    public void Existing_full_copy_converts_only_when_identical_and_undo_puts_it_back()
    {
        var main = Main(); var cab = Path.Combine(_root, "P3");
        foreach (var f in Directory.EnumerateFiles(main, "*", SearchOption.AllDirectories))
        { var d = Path.Combine(cab, Path.GetRelativePath(main, f)); Directory.CreateDirectory(Path.GetDirectoryName(d)!); File.Copy(f, d); }
        var svc = new LinkedCabFolders(running: new NotRunning(), now: () => new DateTime(2026, 11, 21, 1, 30, 0));
        var plan = svc.Preview(main, cab);
        Assert.True(plan.Ok, string.Join(";", plan.Problems));
        Assert.True(plan.Convert);
        Assert.Equal(5002, plan.FreedLaterBytes);
        svc.Apply(plan);
        Assert.True(Directory.Exists(Path.Combine(cab, "data" + LinkedCabFolders.BeforeLinkTag + "20261121-013000")));
        Assert.All(svc.Status(main, cab), s => Assert.Equal("linked", s.State));
        Assert.Null(new DefaultDirLinker().TargetOf(Path.Combine(cab, "29")));

        svc.Unlink(cab);
        Assert.All(svc.Status(main, cab), s => Assert.Equal("own copy", s.State));
        Assert.True(File.Exists(Path.Combine(cab, "data", "x64", "big.fhm2d")));
    }

    [Fact]
    public void Different_data_in_a_cab_copy_is_refused()
    {
        var main = Main(); var cab = Path.Combine(_root, "P3");
        Write(Path.Combine(cab, "vsac29_Release.exe"), "EXE");
        Write(Path.Combine(cab, "data", "x64", "big.fhm2d"), "modded differently");
        var plan = new LinkedCabFolders(running: new NotRunning()).Preview(main, cab);
        Assert.False(plan.Ok);
        Assert.Contains(plan.Problems, p => p.Contains("isn't the same"));
    }

    [Fact]
    public void Refuses_running_cabs_nested_folders_same_folder_and_non_game_folders()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var run = new NotRunning(); run.Busy.Add(CabRunningCheck.Norm(main));
        Assert.Contains(new LinkedCabFolders(running: run).Preview(main, cab).Problems, p => p.StartsWith("Main folder:"));
        var svc = new LinkedCabFolders(running: new NotRunning());
        Assert.False(svc.Preview(main, main).Ok);
        Assert.False(svc.Preview(main, Path.Combine(main, "cab2")).Ok);
        var empty = Path.Combine(_root, "empty"); Directory.CreateDirectory(empty);
        Assert.False(svc.Preview(empty, cab).Ok);
        Write(Path.Combine(_root, "junk", "notes.txt"), "x");
        Assert.Contains(svc.Preview(main, Path.Combine(_root, "junk")).Problems, p => p.Contains("isn't empty"));
    }

    [Fact]
    public void A_main_folder_whose_data_is_a_link_is_refused()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var svc = new LinkedCabFolders(running: new NotRunning());
        svc.Apply(svc.Preview(main, cab));
        Assert.Contains(svc.Preview(cab, Path.Combine(_root, "P3")).Problems, p => p.Contains("itself a link"));
    }

    [Fact]
    public void Backup_and_save_folder_rules()
    {
        Assert.True(LinkedCabFolders.IsBackupFile("config.ini.bak-binds-20261119"));
        Assert.True(LinkedCabFolders.IsBackupFile("config.ini.before-1080p"));
        Assert.True(LinkedCabFolders.IsBackupFile("lmnfig.ini.2cab-backup"));
        Assert.False(LinkedCabFolders.IsBackupFile("bngrw_orig.dll"));
        Assert.True(LinkedCabFolders.SkipSaveDir("replay_store"));
        Assert.True(LinkedCabFolders.SkipSaveDir("replay_merged_aside_20261118-2043"));
        Assert.False(LinkedCabFolders.SkipSaveDir("http"));
        Assert.False(LinkedCabFolders.SkipSaveDir("route_battle"));
    }

    private static void MarkReadOnly(string path) =>
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);

    [Fact]
    public void New_cab_clears_readonly_on_copies_and_leaves_the_source_flag_alone()
    {
        var main = Main(); var cab = Path.Combine(_root, "EXVS2IB_V29_P2");
        var pem = Path.Combine(main, "amactivator", "cacert", "cacert-2021-10-26.pem");
        var dll = Path.Combine(main, "bngrw.dll");
        var exe = Path.Combine(main, "amactivator", "tool", "USBMemoryDataCopyTool.exe");
        var script = Path.Combine(main, "data", "x64", "aiscript.bin"); // data is linked, not copied — also drop a copied sibling
        var copiedPs1 = Path.Combine(main, "amactivator", "tool", "copy.ps1");
        Write(pem, "CERT"); Write(exe, "TOOL"); Write(copiedPs1, "Write-Host hi");
        MarkReadOnly(pem); MarkReadOnly(dll); MarkReadOnly(exe); MarkReadOnly(copiedPs1);
        var svc = new LinkedCabFolders(running: new NotRunning());
        svc.Apply(svc.Preview(main, cab));
        Assert.True(File.GetAttributes(pem).HasFlag(FileAttributes.ReadOnly));
        Assert.True(File.GetAttributes(dll).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(Path.Combine(cab, "amactivator", "cacert", "cacert-2021-10-26.pem")).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(Path.Combine(cab, "bngrw.dll")).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(Path.Combine(cab, "amactivator", "tool", "USBMemoryDataCopyTool.exe")).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(Path.Combine(cab, "amactivator", "tool", "copy.ps1")).HasFlag(FileAttributes.ReadOnly));
        Assert.False(Directory.Exists(cab + LinkedCabFolders.CreatingSuffix));
    }

    [Fact]
    public void Failure_with_readonly_copies_still_removes_the_creating_folder_and_retry_works()
    {
        var main = Main(); var cab = Path.Combine(_root, "P2");
        var pem = Path.Combine(main, "amactivator", "cacert", "cacert-2021-10-26.pem");
        Write(pem, "CERT"); MarkReadOnly(pem); MarkReadOnly(Path.Combine(main, "bngrw.dll"));
        var flaky = new LinkedCabFolders(links: new FlakyLinker(failAt: 1), running: new NotRunning());
        Assert.Throws<IOException>(() => flaky.Apply(flaky.Preview(main, cab)));
        Assert.False(Directory.Exists(cab));
        Assert.False(Directory.Exists(cab + LinkedCabFolders.CreatingSuffix));
        var svc = new LinkedCabFolders(running: new NotRunning());
        svc.Apply(svc.Preview(main, cab));
        Assert.True(File.Exists(Path.Combine(cab, "vsac29_Release.exe")));
        Assert.False(File.GetAttributes(Path.Combine(cab, "amactivator", "cacert", "cacert-2021-10-26.pem")).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void Leftover_creating_folder_with_readonly_files_is_found_cleaned_and_does_not_steal_the_next_name()
    {
        var main = Main();
        var leftover = Path.Combine(_root, "EXVS2IB_V29_P5.creating");
        var pem = Path.Combine(leftover, "amactivator", "cacert", "cacert-2021-10-26.pem");
        Write(pem, "CERT"); MarkReadOnly(pem);
        Write(Path.Combine(leftover, "vsac29_Release.exe"), "EXE"); MarkReadOnly(Path.Combine(leftover, "vsac29_Release.exe"));
        // P2–P4 are taken, so the next name is P5 even though P5.creating is left from a failed try (not P6).
        var listed = new[] { main };
        for (var n = 2; n <= 4; n++)
        {
            var taken = Path.Combine(_root, "EXVS2IB_V29_P" + n);
            Directory.CreateDirectory(taken);
            File.WriteAllText(Path.Combine(taken, "x"), "used");
            listed = listed.Append(taken).ToArray();
        }
        var found = LinkedCabFolders.FindLeftovers(listed);
        Assert.Equal("EXVS2IB_V29_P5.creating", Assert.Single(found).Name);
        Assert.Equal("EXVS2IB_V29_P5", found[0].CabName);
        Assert.Equal("EXVS2IB_V29_P5", Path.GetFileName(Assert.Single(NewCabSlots.Paths(main, listed, 1))));
        var svc = new LinkedCabFolders(running: new NotRunning());
        var plan = svc.Preview(main, Path.Combine(_root, "EXVS2IB_V29_P5"));
        Assert.True(plan.Ok, string.Join(";", plan.Problems));
        Assert.Contains(plan.Notes, n => n.Contains("EXVS2IB_V29_P5.creating") && n.Contains("remove"));
        svc.CleanLeftover(leftover);
        Assert.False(Directory.Exists(leftover));
        Assert.Empty(LinkedCabFolders.FindLeftovers(listed));
        // a planted leftover is also removed automatically when Apply starts
        var again = Path.Combine(_root, "EXVS2IB_V29_P6.creating");
        Write(Path.Combine(again, "amactivator", "cacert", "cacert-2021-10-26.pem"), "CERT");
        MarkReadOnly(Path.Combine(again, "amactivator", "cacert", "cacert-2021-10-26.pem"));
        var p6 = Path.Combine(_root, "EXVS2IB_V29_P6");
        svc.Apply(svc.Preview(main, p6));
        Assert.False(Directory.Exists(again));
        Assert.True(File.Exists(Path.Combine(p6, "vsac29_Release.exe")));
    }

    [Fact]
    public void CleanLeftover_refuses_a_non_creating_path_and_a_running_leftover_and_leaves_real_cabs_alone()
    {
        var main = Main();
        var leftover = Path.Combine(_root, "EXVS2IB_V29_P5.creating");
        Write(Path.Combine(leftover, "amactivator", "cacert", "cacert-2021-10-26.pem"), "CERT");
        MarkReadOnly(Path.Combine(leftover, "amactivator", "cacert", "cacert-2021-10-26.pem"));
        var run = new NotRunning();
        run.Busy.Add(CabRunningCheck.Norm(leftover));
        var svc = new LinkedCabFolders(running: run);
        Assert.Contains("running", Assert.Throws<GameFolderException>(() => svc.CleanLeftover(leftover)).Message);
        Assert.True(Directory.Exists(leftover));
        run.Busy.Clear();
        run.Busy.Add(CabRunningCheck.Norm(main)); // a running real cab must not be touched
        svc.CleanLeftover(leftover);
        Assert.False(Directory.Exists(leftover));
        Assert.True(File.Exists(Path.Combine(main, "vsac29_Release.exe")));
        Assert.Throws<GameFolderException>(() => svc.CleanLeftover(main));
        Assert.True(Directory.Exists(main));
    }

    [Fact]
    public void Windows_junction_command_quotes_each_path_and_does_not_wrap_the_whole_mklink_string()
    {
        var s = DefaultDirLinker.JunctionArguments(@"E:\Games\EXVS2IB_V29_P5.creating\data", @"E:\Games\EXVS2IB_V29\data");
        Assert.Equal(@"/d /c mklink /J ""E:\Games\EXVS2IB_V29_P5.creating\data"" ""E:\Games\EXVS2IB_V29\data""", s);
        Assert.StartsWith(@"/d /c mklink /J """, s);
        Assert.DoesNotContain(@"\""", s);
    }
}
