using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-17] A settings write keeps one file.bak, and only when the text changed. Client start drops leftover timestamped copies.</summary>
public class SidecarBackupTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-sidecar-" + Guid.NewGuid().ToString("n")[..10]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Same_ignores_a_bom_and_line_endings_and_keeps_binary_exact()
    {
        var crlf = "HolePunch=1\r\nFastRoomFail=1\r\n"u8.ToArray();
        var lf = "HolePunch=1\nFastRoomFail=1\n"u8.ToArray();
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(lf).ToArray();
        Assert.True(SidecarBackup.Same(crlf, lf));
        Assert.True(SidecarBackup.Same(bom, crlf));
        Assert.False(SidecarBackup.Same(crlf, "HolePunch=0\r\nFastRoomFail=1\r\n"u8));
        var bin = new byte[] { 0x73, 0x76, 0x64, 0x31, 0x00, 0x0D, 0x0A };
        var binLf = new byte[] { 0x73, 0x76, 0x64, 0x31, 0x00, 0x0A };
        Assert.False(SidecarBackup.Same(bin, binLf));
    }

    [Fact]
    public void WriteIfChanged_skips_an_unchanged_file_and_overwrites_one_bak()
    {
        var path = Path.Combine(_root, "cab", "xinput-hook.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.True(SidecarBackup.WriteIfChanged(path, "Enabled=1\r\n"u8.ToArray()));
        Assert.False(File.Exists(path + ".bak"));

        Assert.False(SidecarBackup.WriteIfChanged(path, "Enabled=1\n"u8.ToArray()));
        Assert.False(File.Exists(path + ".bak"));
        Assert.Equal("Enabled=1\r\n", File.ReadAllText(path));

        Assert.True(SidecarBackup.WriteIfChanged(path, "Enabled=0\r\n"u8.ToArray()));
        Assert.Equal("Enabled=1\r\n", File.ReadAllText(path + ".bak"));
        Assert.True(SidecarBackup.WriteIfChanged(path, "Enabled=1\r\n"u8.ToArray()));
        Assert.Equal("Enabled=0\r\n", File.ReadAllText(path + ".bak"));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "xinput-hook.ini.bak"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "xinput-hook.ini.bak-web-*"));
    }

    [Fact]
    public void Collapse_keeps_the_newest_timestamped_copy_and_leaves_other_files()
    {
        var cab = Path.Combine(_root, "game");
        var saves = Path.Combine(cab, "29");
        Directory.CreateDirectory(saves);
        Directory.CreateDirectory(Path.Combine(cab, "data"));
        Directory.CreateDirectory(Path.Combine(cab, "exvs2-backups"));
        File.WriteAllText(Path.Combine(cab, "xinput-hook.ini"), "live");
        File.WriteAllText(Path.Combine(cab, "xinput-hook.ini.bak-web-20261216-223800-100"), "older");
        File.WriteAllText(Path.Combine(cab, "xinput-hook.ini.bak-web-20261216-223900-200"), "middle");
        File.WriteAllText(Path.Combine(cab, "xinput-hook.ini.bak-web-20261216-223900-200-2"), "newest");
        File.WriteAllText(Path.Combine(cab, "vsac29_Release.exe.bak-original-20261216-223800-000"), "original exe");
        File.WriteAllText(Path.Combine(cab, "notes.txt"), "leave me");
        File.WriteAllText(Path.Combine(cab, "card.ini.bak-swap-20261216-220000-000"), "card");
        File.WriteAllText(Path.Combine(cab, "config.ini.bak-preundo-20261216-210000-000"), "pre");
        File.WriteAllText(Path.Combine(saves, "testmode_pcb.json.bak-seat-20261216-223000-000"), "seat-old");
        File.WriteAllText(Path.Combine(saves, "testmode_pcb.json.bak-seat-20261216-224000-000"), "seat-new");
        File.WriteAllText(Path.Combine(cab, "data", "config.ini.bak-web-20261216-223800-000"), "not in the cab root");
        File.WriteAllText(Path.Combine(cab, "exvs2-backups", "xinput-hook.ini.bak-web-20261216-223800-000"), "catalog");

        var removed = SidecarBackup.CollapseCab(cab);

        Assert.Equal("newest", File.ReadAllText(Path.Combine(cab, "xinput-hook.ini.bak")));
        Assert.Equal("seat-new", File.ReadAllText(Path.Combine(saves, "testmode_pcb.json.bak")));
        Assert.Equal("card", File.ReadAllText(Path.Combine(cab, "card.ini.bak")));
        Assert.Equal("pre", File.ReadAllText(Path.Combine(cab, "config.ini.bak")));
        Assert.Equal("original exe", File.ReadAllText(Path.Combine(cab, "vsac29_Release.exe.bak-original-20261216-223800-000")));
        Assert.Equal("leave me", File.ReadAllText(Path.Combine(cab, "notes.txt")));
        Assert.Equal("live", File.ReadAllText(Path.Combine(cab, "xinput-hook.ini")));
        Assert.Equal("not in the cab root", File.ReadAllText(Path.Combine(cab, "data", "config.ini.bak-web-20261216-223800-000")));
        Assert.Equal("catalog", File.ReadAllText(Path.Combine(cab, "exvs2-backups", "xinput-hook.ini.bak-web-20261216-223800-000")));
        Assert.Empty(Directory.GetFiles(cab, "*.bak-web-*"));
        Assert.Empty(Directory.GetFiles(cab, "*.bak-swap-*"));
        Assert.Empty(Directory.GetFiles(cab, "*.bak-preundo-*"));
        Assert.Empty(Directory.GetFiles(saves, "*.bak-seat-*"));
        Assert.True(removed >= 6);
    }

    [Fact]
    public void Collapse_keeps_an_existing_bak_and_still_deletes_timestamped_copies()
    {
        var cab = Path.Combine(_root, "kept");
        Directory.CreateDirectory(cab);
        File.WriteAllText(Path.Combine(cab, "xinput-hook.ini.bak"), "already");
        File.WriteAllText(Path.Combine(cab, "xinput-hook.ini.bak-web-20261216-225900-000"), "later stamp");
        Assert.True(SidecarBackup.CollapseCab(cab) >= 1);
        Assert.Equal("already", File.ReadAllText(Path.Combine(cab, "xinput-hook.ini.bak")));
        Assert.Empty(Directory.GetFiles(cab, "*.bak-web-*"));
    }

    [Fact]
    public void EnsureIniKeys_rewrites_once_and_a_later_launch_does_not_add_a_backup()
    {
        var cab = Path.Combine(_root, "hook");
        Directory.CreateDirectory(cab);
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\n");
        var settings = new HookDllSettings();
        Assert.True(settings.EnsureIniKeys(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + ".bak"));
        Assert.Empty(Directory.GetFiles(cab, HookDllSettings.IniName + ".bak-web-*"));

        for (var i = 0; i < 4; i++) Assert.False(settings.EnsureIniKeys(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + ".bak"));
        Assert.Empty(Directory.GetFiles(cab, "*.bak-web-*"));

        var path = Path.Combine(cab, HookDllSettings.IniName);
        var lf = File.ReadAllText(path).Replace("\r\n", "\n");
        File.WriteAllText(path, lf);
        Assert.False(settings.EnsureIniKeys(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + ".bak"));
        Assert.Empty(Directory.GetFiles(cab, "*.bak-web-*"));
        Assert.DoesNotContain("\r\n", File.ReadAllText(path));
    }
}
