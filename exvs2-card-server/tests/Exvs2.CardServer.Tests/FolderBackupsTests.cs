using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Timestamped hook and config copies under a game folder's exvs2-backups/ catalog.</summary>
public class FolderBackupsTests
{
    sealed class Run(string? why = null) : ICabRunningCheck { public string? RunningIn(string folder) => why; }

    static string Folder()
    {
        var d = Path.Combine(Path.GetTempPath(), "exvs2-backups-test-" + Guid.NewGuid().ToString("n")[..12]);
        Directory.CreateDirectory(d);
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 0 });
        return d;
    }

    static void Wipe(string d) { try { Directory.Delete(d, true); } catch (IOException) { } }

    [Fact]
    public void Proxy_dll_names_include_xinput_dinput_and_d3d_but_not_compiler_or_vendor_fixes()
    {
        Assert.True(FolderBackups.IsProxyDll("XINPUT9_1_0.dll"));
        Assert.True(FolderBackups.IsProxyDll("dinput8.dll"));
        Assert.True(FolderBackups.IsProxyDll("d3d9.dll"));
        Assert.True(FolderBackups.IsProxyDll("dxgi.dll"));
        Assert.False(FolderBackups.IsProxyDll("d3dcompiler_47.dll"));
        Assert.False(FolderBackups.IsProxyDll("nvapi64.dll"));
        Assert.False(FolderBackups.IsProxyDll("config.ini"));
        Assert.False(FolderBackups.IsProxyDll("xinput-hook.ini"));
        Assert.True(FolderBackups.IsConfigName("xinput-hook.ini"));
        Assert.True(FolderBackups.IsConfigName("exvs2-frametiming.ini"));
        Assert.True(FolderBackups.IsConfigName("config.ini"));
    }

    [Fact]
    public void Replacing_a_hook_moves_the_live_file_into_the_catalog_and_never_deletes_it()
    {
        var d = Folder();
        try
        {
            var official = "aa" + new string('b', 62);
            var cat = new FolderBackups(() => new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.FromHours(-8))) { OfficialSha = sha => sha == official };
            var hook = Path.Combine(d, ExeFingerprints.HookDllName);
            File.WriteAllBytes(hook, new byte[] { 9, 9, 9 });
            var entry = cat.Snapshot(d, hook, force: true, move: true, note: "Replaced by Client hook");
            Assert.NotNull(entry);
            Assert.False(File.Exists(hook));
            Assert.True(File.Exists(Path.Combine(FolderBackups.BackupRoot(d), entry!.RelPath.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Equal(FolderBackups.KindHook, entry.Kind);
            Assert.Equal(FolderBackups.SourceThirdParty, entry.Source);
            Assert.Equal("Replaced by Client hook", entry.Note);
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Other_hooks_are_copied_when_the_option_is_on_and_skipped_when_it_is_off()
    {
        var d = Folder();
        try
        {
            var opts = new FolderBackupOptions { BackupOtherHooks = true, BackupConfigs = true };
            var cat = new FolderBackups { Options = () => opts };
            var other = Path.Combine(d, "dinput8.dll");
            File.WriteAllBytes(other, new byte[] { 2, 2 });
            Assert.NotNull(cat.Snapshot(d, other));
            Assert.True(File.Exists(other)); // copy, not move
            opts.BackupOtherHooks = false;
            File.WriteAllBytes(Path.Combine(d, "d3d9.dll"), new byte[] { 3 });
            Assert.Null(cat.Snapshot(d, Path.Combine(d, "d3d9.dll"))); // skipped
            Assert.NotNull(cat.Snapshot(d, Path.Combine(d, "d3d9.dll"), force: true));
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Configs_are_copied_once_per_change_and_same_bytes_do_not_add_a_duplicate()
    {
        var d = Folder();
        try
        {
            var t = new DateTimeOffset(2026, 11, 29, 11, 0, 0, TimeSpan.FromHours(-8));
            var cat = new FolderBackups(() => t);
            var ini = Path.Combine(d, HookDllSettings.IniName);
            File.WriteAllText(ini, "[hook]\r\nEnabled=1\r\n");
            var first = cat.Snapshot(d, ini, force: true);
            Assert.NotNull(first);
            Assert.Equal(FolderBackups.SourceUser, first!.Source);
            Assert.Single(cat.List(d));
            Assert.Equal(first.Id, cat.Snapshot(d, ini, force: true)!.Id); // same bytes, no new catalog entry
            File.WriteAllText(ini, "[hook]\r\nEnabled=0\r\n");
            t = t.AddSeconds(1);
            var second = cat.Snapshot(d, ini, force: true);
            Assert.NotNull(second);
            Assert.NotEqual(first.Id, second!.Id);
            Assert.Equal(2, cat.List(d).Count);
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Config_option_off_skips_unless_forced()
    {
        var d = Folder();
        try
        {
            var cat = new FolderBackups { Options = () => new FolderBackupOptions { BackupConfigs = false } };
            var ini = Path.Combine(d, "config.ini");
            File.WriteAllText(ini, "x=1");
            Assert.Null(cat.Snapshot(d, ini));
            Assert.NotNull(cat.Snapshot(d, ini, force: true));
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Restore_archives_the_current_file_first_and_unofficial_hooks_are_flagged()
    {
        var d = Folder();
        try
        {
            var official = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[] { 1, 2, 3 })).ToLowerInvariant();
            var t = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(-8));
            var cat = new FolderBackups(() => t) { OfficialSha = sha => sha == official };
            var hook = Path.Combine(d, ExeFingerprints.HookDllName);
            File.WriteAllBytes(hook, new byte[] { 9, 9, 9 });
            var old = cat.Snapshot(d, hook, force: true, move: false)!;
            File.WriteAllBytes(hook, new byte[] { 1, 2, 3 }); // official now live
            t = t.AddSeconds(1);
            var r = cat.Restore(d, old.Id, new Run());
            Assert.True(r.UnofficialHook);
            Assert.Contains("isn't the official", r.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(hook));
            Assert.Equal(2, cat.List(d).Count(e => e.Kind == FolderBackups.KindHook)); // current official was archived first
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Restore_is_blocked_while_the_cab_is_running()
    {
        var d = Folder();
        try
        {
            var cat = new FolderBackups();
            var ini = Path.Combine(d, "config.ini");
            File.WriteAllText(ini, "a=1");
            var e = cat.Snapshot(d, ini, force: true)!;
            var ex = Assert.Throws<GameFolderException>(() => cat.Restore(d, e.Id, new Run("vsac29_Release.exe is running")));
            Assert.Contains("running", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("a=1", File.ReadAllText(ini));
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Keep_zero_never_deletes_and_a_positive_keep_drops_only_the_oldest_extra_copies()
    {
        var d = Folder();
        try
        {
            var t = new DateTimeOffset(2026, 11, 29, 13, 0, 0, TimeSpan.FromHours(-8));
            var opts = new FolderBackupOptions { Keep = 0 };
            var cat = new FolderBackups(() => t) { Options = () => opts };
            var ini = Path.Combine(d, "config.ini");
            for (var i = 0; i < 4; i++)
            {
                File.WriteAllText(ini, "n=" + i);
                t = t.AddSeconds(i == 0 ? 0 : 1);
                cat.Snapshot(d, ini, force: true);
            }
            Assert.Equal(4, cat.List(d).Count);
            opts.Keep = 2;
            File.WriteAllText(ini, "n=4");
            t = t.AddSeconds(1);
            cat.Snapshot(d, ini, force: true);
            var left = cat.List(d);
            Assert.Equal(2, left.Count);
            Assert.DoesNotContain(left, e => e.Note is null && File.ReadAllBytes(Path.Combine(FolderBackups.BackupRoot(d), e.RelPath.Replace('/', Path.DirectorySeparatorChar))).Length >= 0 && System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(FolderBackups.BackupRoot(d), e.RelPath.Replace('/', Path.DirectorySeparatorChar)))).Contains("n=0"));
            Assert.All(left, e => Assert.True(File.Exists(Path.Combine(FolderBackups.BackupRoot(d), e.RelPath.Replace('/', Path.DirectorySeparatorChar)))));
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Snapshot_existing_backs_up_hooks_and_configs_already_in_the_folder()
    {
        var d = Folder();
        try
        {
            File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), new byte[] { 4 });
            File.WriteAllBytes(Path.Combine(d, "dinput8.dll"), new byte[] { 5 });
            File.WriteAllText(Path.Combine(d, "config.ini"), "x=1");
            File.WriteAllText(Path.Combine(d, "readme.txt"), "ignore");
            var list = new FolderBackups().SnapshotExisting(d);
            Assert.Equal(3, list.Count);
            Assert.Contains(list, e => e.OriginalName.Equals(ExeFingerprints.HookDllName, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(list, e => e.OriginalName.Equals("dinput8.dll", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(list, e => e.OriginalName.Equals("config.ini", StringComparison.OrdinalIgnoreCase));
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Hook_install_moves_a_different_dll_into_the_catalog()
    {
        var d = Folder();
        var ship = Path.Combine(Path.GetTempPath(), "exvs2-ship-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(ship);
        try
        {
            File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
            var cat = new FolderBackups();
            var hooks = new HookDllSettings(new Run(), ship) { Catalog = cat };
            File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), new byte[] { 9, 9, 9 });
            var msg = hooks.Install(d);
            Assert.Contains("backed up", msg, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.GetFiles(d, "XINPUT9_1_0.dll.bak-web-*").Any()); // moved into the catalog, not a sidecar next to the exe
            Assert.Single(cat.List(d), e => e.Kind == FolderBackups.KindHook && e.OriginalName.Equals(ExeFingerprints.HookDllName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new byte[] { 1, 1, 0 }, File.ReadAllBytes(Path.Combine(d, ExeFingerprints.HookDllName)));
        }
        finally { Wipe(d); Wipe(ship); }
    }
}
