using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Settings Backups, Setup backups step, and /api/op/backups.</summary>
public class FolderBackupsWebTests
{
    private sealed class NotRunning : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    static async Task<TestClient> Start()
    {
        var c = await TestClient.Start();
        var ship = Path.Combine(c.Dir, "ship"); Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
        File.WriteAllText(Path.Combine(ship, "VERSION.txt"), "test-hook");
        c.Rt.Hooks = new HookDllSettings(new NotRunning(), ship);
        return c;
    }

    [Fact]
    public async Task Settings_default_to_backing_up_other_hooks_and_configs_and_keeping_all()
    {
        await using var c = await Start();
        var st = await c.Get("api/op/settings");
        Assert.True(st["backupOtherHooks"]!.GetValue<bool>());
        Assert.True(st["backupConfigs"]!.GetValue<bool>());
        Assert.Equal(0, st["backupKeep"]!.GetValue<int>());
        await c.Post("api/op/settings", new { backupOtherHooks = false, backupConfigs = false, backupKeep = 5 });
        var after = await c.Get("api/op/settings");
        Assert.False(after["backupOtherHooks"]!.GetValue<bool>());
        Assert.False(after["backupConfigs"]!.GetValue<bool>());
        Assert.Equal(5, after["backupKeep"]!.GetValue<int>());
        var bad = await c.PostRaw("api/op/settings", new { backupKeep = -1 });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Api_lists_restores_and_snapshots_backups_per_folder()
    {
        await using var c = await Start();
        var folder = ParityFixtures.GameFolder(c.Dir, "CAB1");
        File.WriteAllBytes(Path.Combine(folder, ExeFingerprints.HookDllName), new byte[] { 9, 9, 9 });
        File.WriteAllText(Path.Combine(folder, "exvs2-frametiming.ini"), "RenderLog=0\r\n");
        await c.Post("api/op/games/add", new { path = folder, name = "CAB1" });

        var now = await c.Post("api/op/backups/now", new { folder = "CAB1" });
        Assert.True(now["ok"]!.GetValue<bool>());
        Assert.True(now["count"]!.GetValue<int>() >= 2);

        var list = await c.Get("api/op/backups");
        var cab = list["folders"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "CAB1")!;
        var entries = cab["entries"]!.AsArray();
        Assert.Contains(entries, e => e!["kind"]!.GetValue<string>() == "hook" && e["originalName"]!.GetValue<string>() == ExeFingerprints.HookDllName);
        Assert.Contains(entries, e => e!["kind"]!.GetValue<string>() == "config" && e["originalName"]!.GetValue<string>() == "exvs2-frametiming.ini");
        var hook = entries.First(e => e!["kind"]!.GetValue<string>() == "hook")!;
        Assert.False(hook["official"]!.GetValue<bool>());

        // current hook is the shipped one (games/add installed it). Restore the third-party backup.
        var id = hook["id"]!.GetValue<string>();
        var restore = await c.Post("api/op/backups/restore", new { folder = "CAB1", id });
        Assert.True(restore["ok"]!.GetValue<bool>());
        Assert.True(restore["unofficialHook"]!.GetValue<bool>());
        Assert.Contains("online", restore["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(Path.Combine(folder, ExeFingerprints.HookDllName)));
    }

    [Fact]
    public async Task Open_folder_uses_the_catalog_directory()
    {
        await using var c = await Start();
        var folder = ParityFixtures.GameFolder(c.Dir, "CAB1");
        await c.Post("api/op/games/add", new { path = folder, name = "CAB1" });
        string? opened = null;
        c.Rt.Backups.OpenDir = dir => { opened = dir; return null; };
        var r = await c.Post("api/op/backups/open", new { folder = "CAB1" });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(FolderBackups.BackupRoot(folder), opened);
        Assert.True(Directory.Exists(FolderBackups.BackupRoot(folder)));
    }

    [Fact]
    public void Settings_and_setup_pages_have_the_backups_section()
    {
        var settings = Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!);
        var setup = Encoding.UTF8.GetString(ClientWeb.Asset("setup.html")!);
        var tabs = Encoding.UTF8.GetString(ClientWeb.Asset("settings-tabs.js")!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("data-stab=\"backups\"", settings);
        Assert.Contains("id=\"backupotherhooks\"", settings);
        Assert.Contains("id=\"backupconfigs\"", settings);
        Assert.Contains("id=\"backupkeep\"", settings);
        Assert.Contains("id=\"backupslist\"", settings);
        Assert.Contains("isn't the official EXVS2 hook, or a card reader that isn't supported, blocks online play", settings);
        Assert.Contains("[\"backups\", \"Backups\"]", tabs);
        Assert.Contains("backups", ClientWeb.SettingsTabs);
        // [2026-12-03] Backups are on by default and in Settings only; Setup says so on its last step
        Assert.DoesNotContain("data-step=\"backups\"", setup);
        Assert.Contains("Everything else is set for you: backups on", setup);
        Assert.Contains("function fillBackupsList()", js);
        Assert.Equal(-1, SetupWizard.IndexOf("backups"));
        Assert.Equal("cabsettings", SetupWizard.Resolve("backups"));
    }

    [Fact]
    public async Task Setup_check_no_longer_has_a_backups_step()
    {
        await using var c = await Start();
        var r = await c.PostRaw("api/op/setup/check", new { step = "backups", fields = new Dictionary<string, string> { ["s-backupkeep"] = "0" } });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, r.StatusCode);
    }
}
