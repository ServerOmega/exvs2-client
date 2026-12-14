using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Widescreen Controls page, and TEST menu settings on Cabs / Game folders.</summary>
public class TestMenuAndControlsTests
{
    private sealed class FakeRunning : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    private static byte[] TestMode(params (string Key, long Value)[] kv)
    {
        var storage = new JsonObject();
        foreach (var (k, v) in kv) storage[k] = new JsonObject { ["type"] = "int", ["value"] = v };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        return TestModeFile.Pack(1, body, new byte[] { 0xAA, 0xBB });
    }

    private static (string Dir, GameFolderService Svc, FakeRunning Run, string Name) Make(params (string Key, long Value)[] extra)
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2tm-" + Guid.NewGuid().ToString("n")[..10]);
        var game = Path.Combine(root, "EXVS2IB");
        Directory.CreateDirectory(Path.Combine(game, "29"));
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\n");
        var keys = new List<(string, long)> { (TestModeFile.NetworkIdKey, 0), (TestModeFile.UseGamePadKey, 1) };
        keys.AddRange(extra);
        File.WriteAllBytes(Path.Combine(game, "29", "testmode_pcb.json"), TestMode(keys.ToArray()));
        var run = new FakeRunning();
        var svc = new GameFolderService(Path.Combine(root, "data"), run, new LogFeed());
        var e = svc.Add(game, "Cab 1");
        return (game, svc, run, e.Name);
    }

    static string Text(string f) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(f)!);

    [Fact]
    public void Catalog_HasEveryInGameGroup_AndOnlyKnownRanges()
    {
        var groups = TestMenuOptions.All.Select(o => o.Group).Distinct().ToList();
        foreach (var g in new[] { TestMenuOptions.CoinGroup, TestMenuOptions.CloseGroup, TestMenuOptions.PcbsGroup, TestMenuOptions.LiveGroup, TestMenuOptions.DevGroup })
            Assert.Contains(g, groups);
        // Game options (PCB ID / Game pad) already have dedicated Network / Gamepad play controls.
        Assert.Contains("tmGroup(\"Game options\"", Text("app.js"));
        Assert.Equal(62, TestMenuOptions.All.Count(o => o.Key.Contains("debugParams")));
        Assert.Equal(62, TestMenuOptions.DebugLabels.Length);
        Assert.Contains(TestMenuOptions.All, o => o.Key == TestMenuOptions.FreePlayKey && o.Min == 0 && o.Max == 1);
        Assert.Contains(TestMenuOptions.All, o => o.Key == TestMenuOptions.MasterVolumeKey && o.Min == 0 && o.Max == 10);
        Assert.Contains(TestMenuOptions.All, o => o.Key == TestMenuOptions.UseSettingFileKey && o.Max == 4);
        Assert.All(TestMenuOptions.All, o =>
        {
            Assert.True(o.Min >= 0 && o.Max >= o.Min && o.Max <= 999_999_999);
            Assert.False(string.IsNullOrWhiteSpace(o.Setting));
            Assert.StartsWith(".TestModeParam.", o.Key);
        });
        Assert.Contains(TestMenuOptions.Omitted, x => x.Item.Contains("BOOKKEEPING"));
        Assert.Contains(TestMenuOptions.Omitted, x => x.Item.Contains("CLOCK SETTING"));
        Assert.Contains(TestMenuOptions.Omitted, x => x.Item.Contains("Attract sound"));
        Assert.Contains(TestMenuOptions.Omitted, x => x.Item.Contains("Start / Plus"));
        Assert.DoesNotContain(TestMenuOptions.All, o => o.Key.Contains("attractSound"));
        Assert.DoesNotContain(TestMenuOptions.All, o => o.Key.Contains("startCost"));
        Assert.DoesNotContain(TestMenuOptions.All, o => o.Key.Contains("timeOffset"));
        Assert.DoesNotContain(TestMenuOptions.All, o => o.Key.Contains("entryHour"));
    }

    [Fact]
    public void PreviewApplyAndUndo_WritesMappedTestMenuValues_WithBackup()
    {
        var hour0 = ".TestModeParam.closeTimeSetting.hours.[0]";
        var (dir, svc, _, name) = Make(
            (TestMenuOptions.FreePlayKey, 1),
            (TestMenuOptions.RemoteSetupKey, 0),
            (hour0, 0),
            (TestMenuOptions.MasterVolumeKey, 10),
            (DevMenuSupport.DebugParamKey(3), 0),
            (DevMenuSupport.DebugParamKey(55), 0),
            (TestMenuOptions.SettingFile0 + ".totalConnectionNum", 16));
        var st = svc.State(name);
        Assert.Equal(1, st.TestMenuValues![TestMenuOptions.FreePlayKey]);
        Assert.Equal(10, st.TestMenuValues[TestMenuOptions.MasterVolumeKey]);
        var p = svc.Preview(name, new GameFolderEdit
        {
            BattleModeOnline = false,
            TestMenu = new Dictionary<string, int>
            {
                [TestMenuOptions.FreePlayKey] = 0,
                [hour0] = 22,
                [TestMenuOptions.MasterVolumeKey] = 5,
                [DevMenuSupport.DebugParamKey(3)] = 1,
                [TestMenuOptions.SettingFile0 + ".totalConnectionNum"] = 8,
            }
        });
        Assert.Null(p.Running);
        Assert.Contains(p.Rows, r => r.Setting == "Free play" && r.Before == "1 (on)" && r.After == "0 (off)");
        Assert.Contains(p.Rows, r => r.Setting.StartsWith("Close time hour") && r.Before == "0" && r.After == "22");
        Assert.Contains(p.Rows, r => r.Setting == "Master volume" && r.Before == "10" && r.After == "5");
        Assert.Contains(p.Rows, r => r.Setting.StartsWith("#3") && r.After == "1 (on)");
        Assert.Contains(p.Rows, r => r.Setting.Contains("Total connections") && r.After == "8");
        Assert.Contains(p.Notes, n => n.Contains("backed up first"));
        Assert.True(svc.Apply(p.Id).Ok);
        Assert.True(Directory.GetFiles(Path.Combine(dir, "29"), "testmode_pcb.json" + GameFolderService.BackupTag + "*").Length > 0);
        var after = svc.State(name).TestMenuValues!;
        Assert.Equal(0, after[TestMenuOptions.FreePlayKey]);
        Assert.Equal(22, after[hour0]);
        Assert.Equal(5, after[TestMenuOptions.MasterVolumeKey]);
        Assert.Equal(1, after[DevMenuSupport.DebugParamKey(3)]);
        Assert.Equal(8, after[TestMenuOptions.SettingFile0 + ".totalConnectionNum"]);
        Assert.Equal(0, after[DevMenuSupport.DebugParamKey(55)]);
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(1, svc.State(name).TestMenuValues![TestMenuOptions.FreePlayKey]);
        Assert.Equal(10, svc.State(name).TestMenuValues![TestMenuOptions.MasterVolumeKey]);
    }

    [Fact]
    public void Preview_RejectsUnknownKeys_AndOutOfRangeValues_AndNotesMissingKeys()
    {
        var (dir, svc, _, name) = Make((TestMenuOptions.FreePlayKey, 1));
        var range = Assert.Throws<GameFolderException>(() => svc.Preview(name, new GameFolderEdit { TestMenu = new() { [TestMenuOptions.MasterVolumeKey] = 11 } }));
        // volume key isn't in this file, but range is checked first
        Assert.Contains("0–10", range.Message);
        var unknown = Assert.Throws<GameFolderException>(() => svc.Preview(name, new GameFolderEdit { TestMenu = new() { [".TestModeParam.coin.coinCostSetting.startCost"] = 2 } }));
        Assert.Contains("not a TEST menu setting", unknown.Message);
        var missing = svc.Preview(name, new GameFolderEdit { TestMenu = new() { [TestMenuOptions.MasterVolumeKey] = 5 } });
        Assert.Contains(missing.Notes, n => n.Contains("Master volume") && n.Contains("not written"));
        Assert.DoesNotContain(missing.Rows, r => r.Setting == "Master volume");
    }

    [Fact]
    public void Save_IsAllowed_WhileTheCabRuns()
    {
        var (_, svc, run, name) = Make((TestMenuOptions.FreePlayKey, 1));
        var p = svc.Preview(name, new GameFolderEdit { TestMenu = new() { [TestMenuOptions.FreePlayKey] = 0 } });
        Assert.True(!string.IsNullOrEmpty(p.Id));
        run.Running = "the game is running from this folder";
        var saved = svc.Apply(p.Id);
        Assert.True(saved.Ok);
        Assert.Contains("restarts", saved.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, svc.State(name).TestMenuValues![TestMenuOptions.FreePlayKey]);
        Assert.False(svc.Undo(name).Ok);
    }

    [Fact]
    public void CabsAndGameFolders_ShowTheTestMenuPanel()
    {
        var js = Text("app.js");
        Assert.Contains("group(\"Test menu\", [", js);   // [2026-12-13] a closed group under Advanced
        Assert.Contains("e.testMenu = tm", js);
        Assert.Contains("tmGroup(\"Coin options\")", js);
        Assert.Contains("tmGroup(\"Close time setting\")", js);
        Assert.Contains("tmGroup(\"Game PCBs setting\")", js);
        Assert.Contains("tmGroup(\"Livemonitor options\")", js);
        Assert.Contains("All debug parameters (#0–61)", js);
        Assert.Contains("testMenuOmitted", js);
        var cabs = Text("cabs.html");
        Assert.Contains("bindFolderSettings({ modal: true", Text("parity.js"));
        var css = Text("app.css");
        Assert.Contains(".testmenu", css);
        Assert.Contains("body[data-page=binds] main{max-width:min(96vw,2400px)", css);
    }

    [Fact]
    public void ControlsPage_IsWide_WithCabList_BindGrid_AndTestInputColumns()
    {
        var html = Text("binds.html");
        Assert.Contains("id=\"cabrail\"", html);
        Assert.Contains("id=\"cablist\"", html);
        Assert.Contains("class=\"bindworkspace\"", html);
        Assert.Contains("class=\"bindmain\"", html);
        foreach (var id in new[] { "cab", "secenabled", "xinput", "sharekeys", "gamepadplay", "testtoggle", "sections", "testcard", "tkey", "tpads", "previewbtn" })
            Assert.Contains($"id=\"{id}\"", html);
        var js = Text("binds.js");
        Assert.Contains("function drawCabList", js);
        Assert.Contains("min-width: 1280px", js);
        Assert.Contains("tab = \"cab-controller\"", js);
        var css = Text("binds.css");
        Assert.Contains("@media (min-width:1280px)", css);
        Assert.Contains("grid-template-columns:minmax(200px,260px) minmax(0,1fr)", css);
        Assert.Contains(".bindlayout.withtest{grid-template-columns:minmax(0,1fr) minmax(300px,380px)}", css);
        Assert.Contains(".cabitem.on", css);
    }


    [Fact]
    public void FreePlayDefaults_TurnsOnCoinFreePlay_WithBackup_AndUndo()
    {
        var (dir, svc, _, name) = Make((TestMenuOptions.FreePlayKey, 0));
        var before = File.ReadAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"));
        var msg = svc.FreePlayDefaults(name);
        Assert.StartsWith("Free play on", msg);
        Assert.Equal(1, svc.State(name).TestMenuValues![TestMenuOptions.FreePlayKey]);
        Assert.True(Directory.GetFiles(Path.Combine(dir, "29"), "testmode_pcb.json" + GameFolderService.BackupTag + "*").Length > 0);
        Assert.Equal("Free play was already on.", svc.FreePlayDefaults(name));
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(dir, "29", "testmode_pcb.json")));
        Assert.Equal(0, svc.State(name).TestMenuValues![TestMenuOptions.FreePlayKey]);
    }

    [Fact]
    public void FreePlayDefaults_ReportsAlreadyOn_MissingKey_MissingFile_AndRunningCab()
    {
        var (_, svc, _, name) = Make((TestMenuOptions.FreePlayKey, 1));
        Assert.Equal("Free play was already on.", svc.FreePlayDefaults(name));

        var (_, svc2, _, name2) = Make(); // fixture has no Free play key
        var miss = svc2.FreePlayDefaults(name2);
        Assert.StartsWith("Free play not set:", miss);
        Assert.Contains("not written", miss);
        Assert.Null(svc2.State(name2).TestMenuValues!.GetValueOrDefault(TestMenuOptions.FreePlayKey));

        var (dir3, svc3, _, name3) = Make((TestMenuOptions.FreePlayKey, 0));
        File.Delete(Path.Combine(dir3, "29", "testmode_pcb.json"));
        var nofile = svc3.FreePlayDefaults(name3);
        Assert.StartsWith("Free play not set:", nofile);
        Assert.Contains("not found", nofile);

        var (dir4, svc4, run4, name4) = Make((TestMenuOptions.FreePlayKey, 0));
        var before = File.ReadAllBytes(Path.Combine(dir4, "29", "testmode_pcb.json"));
        run4.Running = "the game is running from this folder";
        var running = svc4.FreePlayDefaults(name4);
        Assert.StartsWith("Free play not set:", running);
        Assert.Contains("running", running);
        Assert.Contains("Test menu", running);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(dir4, "29", "testmode_pcb.json")));
    }

    [Fact]
    public async Task GamesAdd_TurnsOnFreePlay_OnlyWhenAsked()
    {
        await using var c = await TestClient.Start();
        byte[] Mode(long v)
        {
            var storage = new System.Text.Json.Nodes.JsonObject
            {
                [TestModeFile.NetworkIdKey] = new System.Text.Json.Nodes.JsonObject { ["type"] = "int", ["value"] = 0 },
                [TestMenuOptions.FreePlayKey] = new System.Text.Json.Nodes.JsonObject { ["type"] = "int", ["value"] = v },
            };
            var body = Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
            return TestModeFile.Pack(1, body, Array.Empty<byte>());
        }
        string Prep(string name, long v)
        {
            var path = BindsFixtures.Folder(Path.Combine(c.Dir, "Games"), name, snow: false);
            File.WriteAllBytes(Path.Combine(path, "29", "testmode_pcb.json"), Mode(v));
            return path;
        }
        var a = Prep("CAB-OFF", 0);
        var omitted = await c.Post("api/op/games/add", new { path = a, name = "CAB-OFF", devMenu = "0", hook = "0" });
        Assert.True(string.IsNullOrEmpty((string?)omitted["freePlay"]));
        Assert.Equal(0, GameFolderServiceRead(c, "CAB-OFF"));

        var b = Prep("CAB-ON", 0);
        var on = await c.Post("api/op/games/add", new { path = b, name = "CAB-ON", devMenu = "0", hook = "0", freePlay = "1" });
        Assert.StartsWith("Free play on", on["freePlay"]!.GetValue<string>());
        Assert.Equal(1, GameFolderServiceRead(c, "CAB-ON"));

        var d = Prep("CAB-SKIP", 0);
        var skip = await c.Post("api/op/games/add", new { path = d, name = "CAB-SKIP", devMenu = "0", hook = "0", freePlay = "0" });
        Assert.True(string.IsNullOrEmpty((string?)skip["freePlay"]));
        Assert.Equal(0, GameFolderServiceRead(c, "CAB-SKIP"));

        var e = Prep("CAB-ALREADY", 1);
        var already = await c.Post("api/op/games/add", new { path = e, name = "CAB-ALREADY", devMenu = "0", hook = "0", freePlay = "1" });
        Assert.Equal("Free play was already on.", already["freePlay"]!.GetValue<string>());
        Assert.Equal(1, GameFolderServiceRead(c, "CAB-ALREADY"));
    }

    static int? GameFolderServiceRead(TestClient c, string name)
    {
        var st = c.Rt.Games.State(name);
        return st.TestMenuValues is { } d && d.TryGetValue(TestMenuOptions.FreePlayKey, out var v) ? v : null;
    }

    [Fact]
    public void SetupAndAddFolder_OfferFreePlayCheckboxes_WithSetupOnByDefault()
    {
        var setup = Text("setup.html");
        // [2026-12-03] Setup's game folder step has no boxes: free play and the full dev menu are on by default (Quick start)
        Assert.DoesNotContain("id=\"s-addfree\"", setup);
        Assert.Contains("New folders get free play on, the full dev menu", setup);
        var games = Text("games.html");
        var cabs = Text("cabs.html");
        foreach (var page in new[] { games, cabs })
        {
            Assert.Contains("id=\"addfree\"", page);
            Assert.DoesNotContain("id=\"addfree\" checked", page);
            Assert.Contains("Free play on", page);
        }
        var js = Text("app.js");
        Assert.DoesNotContain("#s-addfree", js);   // [2026-12-03] Setup adds folders with Quick start, which turns free play on
        Assert.Contains("freePlay: $(\"#addfree\")?.checked ? \"1\" : \"0\"", js);
        Assert.Contains("(r.freePlay ? \" \" + r.freePlay : \"\")", js);
        Assert.Contains(".filter(t => !opts.compact || t[0] !== \"controls\")", js);
        Assert.DoesNotContain("Controllers and keyboards are the next Setup step", js);
        Assert.Contains("cab-ctl-frame", js);
    }
}
