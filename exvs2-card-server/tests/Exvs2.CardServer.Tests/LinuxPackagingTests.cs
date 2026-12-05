using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-29] XDG data paths, package-manager update detection, and Flatpak host-process wrapping.</summary>
public class LinuxPackagingTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-pack-" + Guid.NewGuid().ToString("n"));
    readonly Func<bool>? _flatpakWas;
    readonly Func<string, string?>? _whichWas;

    public LinuxPackagingTests()
    {
        Directory.CreateDirectory(_root);
        _flatpakWas = HostProcess.InFlatpakOverride;
        _whichWas = HostProcess.WhichOverride;
        HostProcess.InFlatpakOverride = () => false;
        HostProcess.WhichOverride = null;
    }

    public void Dispose()
    {
        HostProcess.InFlatpakOverride = _flatpakWas;
        HostProcess.WhichOverride = _whichWas;
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    AppInstall Install(PackageKind kind, bool writable = false, string? home = null)
    {
        home ??= Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var exe = Path.Combine(_root, kind == PackageKind.Pacman ? "opt/exvs2-client" : "app", "bin");
        Directory.CreateDirectory(exe);
        return new AppInstall
        {
            FlatpakId = kind == PackageKind.Flatpak ? AppInstall.FlatpakIdDefault : null,
            AppImagePath = kind == PackageKind.AppImage ? Path.Combine(home, "EXVS2-Client-x86_64.AppImage") : null,
            PackageEnv = kind == PackageKind.Pacman ? "aur" : kind == PackageKind.AppImage ? "appimage" : kind == PackageKind.System ? "system" : null,
            ProcessPath = Path.Combine(exe, "exvs2-client"),
            BaseDirectory = exe,
            Home = home,
            ConfigHome = Path.Combine(home, ".config"),
            DataHome = Path.Combine(home, ".local", "share"),
            ExeDirWritable = writable,
            IsWindows = false,
        };
    }

    [Fact]
    public void Detects_flatpak_appimage_and_aur_and_disables_self_update()
    {
        foreach (var kind in new[] { PackageKind.Flatpak, PackageKind.AppImage, PackageKind.Pacman, PackageKind.System })
        {
            var inst = Install(kind);
            Assert.Equal(kind, inst.Kind);
            Assert.True(inst.IsPackaged);
            Assert.True(inst.PreferXdg);
            Assert.False(ClientRuntime.CanSelfUpdate(out _, inst));
            Assert.Equal(Path.Combine(inst.Home, ".config", "exvs2-client", "cardserver.json"), inst.DefaultConfigPath());
            Assert.EndsWith(Path.Combine(".local", "share", "exvs2-client", "data"), inst.XdgDataDir);
        }
        var portable = Install(PackageKind.Portable, writable: true);
        // no package env and writable dir → portable
        portable = new AppInstall
        {
            ProcessPath = Path.Combine(_root, "portable", "exvs2-client"),
            BaseDirectory = Path.Combine(_root, "portable"),
            Home = Path.Combine(_root, "home"),
            ExeDirWritable = true,
            IsWindows = false,
        };
        Directory.CreateDirectory(portable.BaseDirectory);
        Assert.Equal(PackageKind.Portable, portable.Kind);
        Assert.False(portable.IsPackaged);
        Assert.Equal(Path.Combine(portable.BaseDirectory, "cardserver.json"), portable.DefaultConfigPath());
    }

    [Fact]
    public void Update_commands_match_the_package()
    {
        Assert.Equal("flatpak update " + AppInstall.FlatpakIdDefault, Install(PackageKind.Flatpak).UpdateCommand);
        Assert.Null(Install(PackageKind.AppImage).UpdateCommand);
        Assert.Equal("pacman -Syu exvs2-client", Install(PackageKind.Pacman).UpdateCommand);
        Assert.Contains("Flatpak", Install(PackageKind.Flatpak).UpdateHintEnglish);
        Assert.Contains("AppImage", Install(PackageKind.AppImage).UpdateHintEnglish);
        Assert.Contains("pacman -Syu", Install(PackageKind.Pacman).UpdateHintEnglish);
    }

    [Fact]
    public void LoadOrCreateDefault_uses_xdg_and_sets_dataDir()
    {
        var inst = Install(PackageKind.AppImage);
        var lc = ConfigLoader.LoadOrCreateDefault(inst);
        Assert.Equal(inst.XdgConfigFile, lc.Path);
        Assert.Equal(Path.GetFullPath(inst.XdgDataDir), lc.DataDir);
        Assert.True(File.Exists(inst.XdgConfigFile));
        Assert.Contains("exvs2-client", File.ReadAllText(inst.XdgConfigFile));
    }

    [Fact]
    public void Migrates_legacy_config_by_copy_and_never_deletes_the_source()
    {
        var inst = Install(PackageKind.Flatpak);
        var legacyDir = Path.Combine(inst.ConfigHome!, AppInstall.LegacyConfigFolder);
        var legacyData = Path.Combine(legacyDir, "data");
        Directory.CreateDirectory(legacyData);
        File.WriteAllText(Path.Combine(legacyDir, "cardserver.json"), "{\n  \"dataDir\": \"data\",\n  \"listen\": { \"game\": \"http://127.0.0.1:28080\", \"admin\": \"http://127.0.0.1:28105\" }\n}\n");
        File.WriteAllText(Path.Combine(legacyData, "cardserver.db"), "old-db");
        File.WriteAllText(Path.Combine(legacyData, "keep-me.txt"), "keep");

        var note = inst.MigrateFromPrevious(inst.XdgConfigFile, inst.XdgDataDir);
        Assert.NotNull(note);
        Assert.True(File.Exists(Path.Combine(legacyDir, "cardserver.json")), "source config must stay");
        Assert.True(File.Exists(Path.Combine(legacyData, "cardserver.db")), "source data must stay");
        Assert.True(File.Exists(inst.XdgConfigFile));
        Assert.True(File.Exists(Path.Combine(inst.XdgDataDir, "cardserver.db")));
        Assert.Contains(inst.XdgDataDir, File.ReadAllText(inst.XdgConfigFile).Replace("\\\\", "/").Replace("\\", "/"));

        // a second run must not overwrite dest or delete source
        File.WriteAllText(Path.Combine(inst.XdgDataDir, "cardserver.db"), "new-db");
        Assert.Null(inst.MigrateFromPrevious(inst.XdgConfigFile, inst.XdgDataDir));
        Assert.Equal("new-db", File.ReadAllText(Path.Combine(inst.XdgDataDir, "cardserver.db")));
        Assert.Equal("old-db", File.ReadAllText(Path.Combine(legacyData, "cardserver.db")));
    }

    [Fact]
    public void CopyTree_skips_hook_and_game_binaries()
    {
        var src = Path.Combine(_root, "srcdata");
        var dest = Path.Combine(_root, "destdata");
        Directory.CreateDirectory(Path.Combine(src, "hook"));
        File.WriteAllText(Path.Combine(src, "cardserver.db"), "db");
        File.WriteAllText(Path.Combine(src, "XINPUT9_1_0.dll"), "hook");
        File.WriteAllText(Path.Combine(src, "game.exe"), "game");
        File.WriteAllText(Path.Combine(src, "hook", "XINPUT9_1_0.dll"), "hook");
        File.WriteAllText(Path.Combine(src, "exvs2-client"), "bin");
        var n = AppInstall.CopyTree(src, dest);
        Assert.True(File.Exists(Path.Combine(dest, "cardserver.db")));
        Assert.False(File.Exists(Path.Combine(dest, "XINPUT9_1_0.dll")));
        Assert.False(File.Exists(Path.Combine(dest, "game.exe")));
        Assert.False(File.Exists(Path.Combine(dest, "exvs2-client")));
        Assert.False(Directory.Exists(Path.Combine(dest, "hook")));
        Assert.Equal(1, n);
    }

    [Fact]
    public void Flatpak_compose_wraps_the_launch_with_flatpak_spawn_and_forwards_proton_env()
    {
        var game = Path.Combine(_root, "game");
        var proton = Path.Combine(_root, "proton-build");
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(proton);
        File.WriteAllText(Path.Combine(proton, "proton"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(game, "vsacnext.exe"), "");
        var linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = proton, PrefixPath = Path.Combine(game, ".exvs2-prefix"), SteamClientPath = "/home/user/.steam/steam" };
        var plan = CabLaunch.Compose(game, "vsacnext.exe", linux, null, windows: false, which: _ => "/usr/bin/gamescope", spawnOnHost: true);
        Assert.Equal(HostProcess.Spawn, plan.Psi.FileName);
        var args = plan.Psi.ArgumentList.ToList();
        Assert.Equal("--host", args[0]);
        Assert.Contains(args, a => a.StartsWith("--directory=", StringComparison.Ordinal));
        Assert.Contains(args, a => a.StartsWith("--env=STEAM_COMPAT_DATA_PATH=", StringComparison.Ordinal));
        Assert.Contains(args, a => a.StartsWith("--env=STEAM_COMPAT_CLIENT_INSTALL_PATH=", StringComparison.Ordinal));
        Assert.Contains(Path.Combine(proton, "proton"), args);
        Assert.Contains("run", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--env=PATH=", StringComparison.Ordinal));
    }

    [Fact]
    public void Flatpak_compose_does_not_double_wrap()
    {
        var game = Path.Combine(_root, "game2");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "vsacnext.exe"), "");
        var linux = new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine", PrefixPath = Path.Combine(game, ".pfx") };
        var once = CabLaunch.Compose(game, "vsacnext.exe", linux, null, windows: false, spawnOnHost: true);
        Assert.Equal(1, once.Psi.ArgumentList.Count(a => a == "--host"));
        var again = HostProcess.Wrap(once.Psi);
        Assert.Same(once.Psi, again);
    }
}
