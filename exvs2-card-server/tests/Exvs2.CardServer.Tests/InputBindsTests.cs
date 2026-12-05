using System.Net;
using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Input;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Tests;

/// <summary>Game folders shaped like the operator's real cabs (binding sections only; every other value is fake).</summary>
public static class BindsFixtures
{
    public const string ConfigIni =
        "[config]\r\n# Game mode, Client or LM.\r\nmode=Client\r\nserial=FAKE\r\nServer=127.0.0.1:28080\r\nBootToken=fake-token\r\n" +
        "[keyboard]\r\nEnabled =True\r\nUp =W\r\nLeft =A\r\nDown =S\r\nRight =D\r\nA =J,U,Y,T\r\nB =I,U,O,T\r\nC =K,O,Y,T\r\nD =L\r\nStart =Return\r\nCoin =5\r\nCard =4\r\nService =F2\r\nKill =F4\r\nTest=F3\r\nButtonA=1 (NumPad)\r\nButtonR1=E\r\n" +
        "[controller]\r\nEnabled =True\r\nArcadeButton1 = 4\r\n# DeviceId controls which device (0-15) is used if specified.\r\nDeviceId =15\r\n# Test =9\r\nButtonA=1,5\r\nButtonR1=6\r\nName=Razer Panthera PS4\r\nA=1,5,6,7,12\r\nB=4,6,8,12\r\nC=2,7,8,12\r\nD=3\r\nStart=10,11\r\nCoin=14\r\nCard=14\r\nTest=9\r\nService=15\r\nKill=13\r\n" +
        "[display]\r\nResolution=720p\r\n" +
        "[controller-1]\r\nEnabled=False\r\nName=Controller (Xbox One For Windows)\r\nMode=xinput-native\r\n" +
        "[xinput]\r\nEmulatedXInputEnabled=True\r\n";
    public const string LmIni = "[config]\r\nMode=LM\r\nBootToken=fake-token\r\n[keyboard]\r\nEnabled=True\r\nUp=UpArr\r\nDown=DownArr\r\nLeft=LeftArr\r\nRight=RightArr\r\nA=Z\r\nB=X\r\nC=C\r\nD=V\r\nCoin=5\r\nCard=4\r\nKill=F4\r\nStart=Return\r\nTest=F3\r\n[controller]\r\nEnabled=False\r\n";
    public const string SnowIni = "[Game_Config]\r\nSerial=FAKE\r\nChipId=FAKECHIP\r\nAccessCode=FAKECODE\r\n" +
        "[Game_Client_Keyboard]\r\nEnabled=True\r\nUp=W\r\nDown=S\r\nLeft=A\r\nRight=D\r\nButtonA=J\r\nButtonB=I\r\nButtonC=K\r\nButtonD=L\r\nButtonAB=U\r\nButtonBC=O\r\nButtonAC=Y\r\nButtonABC=T\r\nCoin=5\r\nCard=4\r\nKill=F4\r\nStart=Return\r\nTest=F3\r\nService=F2\r\n" +
        "[Game_Controller]\r\nEnabled=True\r\nButtonA=1,5\r\nButtonB=4\r\nButtonC=2\r\nButtonD=3\r\nButtonAB=6\r\nButtonBC=8\r\nButtonAC=7\r\nButtonABC=12\r\nCoin=14\r\nCard=14\r\nStart=10,11\r\nTest=9\r\nService=15\r\nKill=13\r\nName=Razer Panthera PS4\r\nKillBool=False\r\n";

    public static string Folder(string root, string name, bool snow)
    {
        var d = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(d, "29"));
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(d, "config.ini"), ConfigIni);
        File.WriteAllText(Path.Combine(d, "lmnfig.ini"), LmIni);
        if (snow) File.WriteAllText(Path.Combine(d, "SnowLauncher.ini"), SnowIni);
        return d;
    }
}

public class InputBindsTests
{
    private sealed class PathRunning : ICabRunningCheck
    {
        public HashSet<string> Folders = new();
        public string? RunningIn(string folder) => Folders.Contains(CabRunningCheck.Norm(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static (string Root, string V29, string P2, InputBindsService Svc, PathRunning Run) Make(Func<DateTime>? now = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2binds-" + Guid.NewGuid().ToString("n")[..10]);
        var v29 = BindsFixtures.Folder(root, "EXVS2IB_V29", snow: true);
        var p2 = BindsFixtures.Folder(root, "EXVS2IB_V29_P2", snow: false);
        var run = new PathRunning();
        var games = new GameFolderService(Path.Combine(root, "data"), run, new LogFeed());
        games.Add(v29, "EXVS2IB_V29");
        games.Add(p2, "EXVS2IB_V29_P2");
        return (root, v29, p2, new InputBindsService(Path.Combine(root, "data"), games, run, new LogFeed(), now), run);
    }

    private static BindsEdit One(string section, string action, string value, bool snow = true) =>
        new() { AlsoSnowLauncher = snow, Sections = new() { [section] = new BindSectionEdit { Binds = new() { [action] = value } } } };

    [Fact]
    public void State_SplitsCombosOutOfTheHookLists()
    {
        var (_, _, _, svc, _) = Make();
        var s = svc.State("EXVS2IB_V29");
        var kb = s.Sections.Single(x => x.Id == "cab-keyboard");
        Assert.Equal(new[] { "J" }, kb.Binds["A"]);
        Assert.Equal(new[] { "U" }, kb.Binds["AB"]);
        Assert.Equal(new[] { "O" }, kb.Binds["BC"]);
        Assert.Equal(new[] { "Y" }, kb.Binds["AC"]);
        Assert.Equal(new[] { "T" }, kb.Binds["ABC"]);
        Assert.Equal(new[] { "Return" }, kb.Binds["Start"]);
        Assert.Contains("ButtonA", kb.OtherKeys);
        var ct = s.Sections.Single(x => x.Id == "cab-controller");
        Assert.Equal(new[] { "1", "5" }, ct.Binds["A"]);
        Assert.Equal(new[] { "6" }, ct.Binds["AB"]);
        Assert.Equal(new[] { "7" }, ct.Binds["AC"]);
        Assert.Equal(new[] { "8" }, ct.Binds["BC"]);
        Assert.Equal(new[] { "12" }, ct.Binds["ABC"]);
        Assert.Equal("15", ct.DeviceId);
        Assert.Equal("Razer Panthera PS4", ct.DeviceName);
        Assert.Contains("ArcadeButton1", ct.OtherKeys);
        Assert.Equal("True", s.XInputEmulated);
        Assert.True(s.HasSnowLauncher);
        Assert.Empty(kb.NotUnderstood);
    }

    [Fact]
    public void ExpandThenDerive_RoundTrips_AndKeepsTheOriginalOrderWhenNothingChanged()
    {
        var (_, v29, _, svc, _) = Make();
        // Re-sending the same combos changes nothing (C=K,O,Y,T keeps its order even though we'd write K,Y,O,T).
        var p = svc.Preview("EXVS2IB_V29", new BindsEdit { Sections = new() { ["cab-keyboard"] = new BindSectionEdit { Binds = new() { ["A"] = "J", ["AB"] = "U", ["BC"] = "O", ["AC"] = "Y", ["ABC"] = "T" } } } });
        Assert.Empty(p.Rows);
        Assert.Equal("", p.Id);
    }

    [Fact]
    public void ChangingACombo_RewritesEveryListItBelongsTo_AndMirrorsSnowLauncher()
    {
        var (_, v29, _, svc, _) = Make();
        var p = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "AB", "N"));
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting == "[keyboard] A" && r.After == "J,N,Y,T");
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting == "[keyboard] B" && r.After == "I,N,O,T");
        Assert.DoesNotContain(p.Rows, r => r.Setting == "[keyboard] C");
        Assert.Contains(p.Rows, r => r.File == "SnowLauncher.ini" && r.Setting == "[Game_Client_Keyboard] ButtonAB" && r.After == "N");
        Assert.True(svc.Apply(p.Id).Ok);
        var cfg = File.ReadAllText(Path.Combine(v29, "config.ini"));
        Assert.Contains("A =J,N,Y,T\r\n", cfg);              // the line's own spacing stays
        Assert.Contains("ButtonA=1 (NumPad)\r\n", cfg);      // leftovers untouched
        Assert.Contains("BootToken=fake-token\r\n", cfg);
        Assert.Contains("ChipId=FAKECHIP", File.ReadAllText(Path.Combine(v29, "SnowLauncher.ini")));
        // Nothing but binding keys show up in the preview.
        Assert.DoesNotContain(p.Rows, r => r.Setting.Contains("serial", StringComparison.OrdinalIgnoreCase) || r.Setting.Contains("Token") || r.Setting.Contains("Chip") || r.Setting.Contains("Access"));
    }

    [Fact]
    public void Controller_NumbersOnly_AndClearingRemovesTheLine()
    {
        var (_, v29, _, svc, _) = Make();
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", One("cab-controller", "Start", "X")));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", One("cab-controller", "Start", "0")));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", One("cab-controller", "Up", "1")));   // directions aren't controller keys
        var p = svc.Preview("EXVS2IB_V29", new BindsEdit { AlsoSnowLauncher = false, Sections = new() { ["cab-controller"] = new BindSectionEdit { Binds = new() { ["Kill"] = "", ["Start"] = "10" }, DeviceId = "16" } } });
        Assert.Contains(p.Rows, r => r.Setting == "[controller] Kill" && r.After == "(removed)");
        Assert.Contains(p.Rows, r => r.Setting == "[controller] DeviceId" && r.Before == "15" && r.After == "16");
        Assert.Contains(p.Notes, n => n.Contains("SnowLauncher.ini is left as it is"));
        Assert.True(svc.Apply(p.Id).Ok);
        var cfg = File.ReadAllText(Path.Combine(v29, "config.ini"));
        Assert.DoesNotContain("Kill=13", cfg);
        Assert.Contains("Start=10\r\n", cfg);
        Assert.Contains("DeviceId =16\r\n", cfg);
        Assert.Contains("# Test =9\r\n", cfg);
    }

    [Fact]
    public void Keyboard_RefusesUnknownKeys_AndBlankRequiredKeys_AcceptsEnter()
    {
        var (_, _, _, svc, _) = Make();
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", One("cab-keyboard", "Start", "Shift")));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", One("cab-keyboard", "Start", "")));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", One("bogus", "Start", "Q")));
        var p = svc.Preview("EXVS2IB_V29", One("lm-keyboard", "Start", "enter,q"));
        Assert.Contains(p.Rows, r => r.File == "lmnfig.ini" && r.Setting == "[keyboard] Start" && r.After == "Return,Q");
        var shared = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "Card", "5"));
        Assert.Contains(shared.Notes, n => n.Contains("5 is bound to Coin and Card"));
    }

    [Fact]
    public void Saving_WhileRunning_IsAllowed_AndDoesNotAffectASibling()
    {
        var (_, v29, p2, svc, run) = Make();
        run.Folders.Add(CabRunningCheck.Norm(v29));
        var p = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "D", "M"));
        Assert.NotNull(p.Running);
        var saved = svc.Apply(p.Id);
        Assert.True(saved.Ok);
        Assert.Contains("restarts", saved.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("D =M\r\n", File.ReadAllText(Path.Combine(v29, "config.ini")));
        Assert.False(svc.Undo("EXVS2IB_V29").Ok);   // undo stays blocked while this cab is running
        // V29 running never blocks V29_P2.
        var q = svc.Preview("EXVS2IB_V29_P2", One("cab-keyboard", "D", "M"));
        Assert.Null(q.Running);
        Assert.True(svc.Apply(q.Id).Ok);
        Assert.Contains("D =M\r\n", File.ReadAllText(Path.Combine(p2, "config.ini")));
    }

    [Fact]
    public void StalePreview_IsRefused_AndUndoPutsEveryFileBack()
    {
        var (_, v29, _, svc, _) = Make();
        var cfgPath = Path.Combine(v29, "config.ini");
        var snowPath = Path.Combine(v29, "SnowLauncher.ini");
        var before = File.ReadAllBytes(cfgPath); var snowBefore = File.ReadAllBytes(snowPath);
        var p = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "D", "M"));
        File.AppendAllText(cfgPath, "; touched\r\n");
        Assert.False(svc.Apply(p.Id).Ok);
        File.WriteAllBytes(cfgPath, before);
        p = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "D", "M"));
        var r = svc.Apply(p.Id);
        Assert.True(r.Ok);
        Assert.Contains("SnowLauncher.ini", r.Files);
        Assert.True(Directory.GetFiles(v29, "config.ini" + InputBindsService.BackupTag + "*").Length == 1);
        Assert.True(svc.State("EXVS2IB_V29").CanUndo);
        Assert.True(svc.Undo("EXVS2IB_V29").Ok);
        Assert.Equal(before, File.ReadAllBytes(cfgPath));
        Assert.Equal(snowBefore, File.ReadAllBytes(snowPath));
        Assert.False(svc.State("EXVS2IB_V29").CanUndo);
    }

    [Fact]
    public void MissingSection_IsAdded_AndXInputToggle()
    {
        var (_, _, p2, svc, _) = Make();
        File.WriteAllText(Path.Combine(p2, "config.ini"), "[config]\r\nserial=FAKE\r\n");
        var p = svc.Preview("EXVS2IB_V29_P2", new BindsEdit { XInputEmulated = false, Sections = new() { ["cab-controller-1"] = new BindSectionEdit { Enabled = true, Mode = "xinput-native", Binds = new() { ["A"] = "1" } } } });
        Assert.Contains(p.Notes, n => n.Contains("no [controller-1] section"));
        Assert.True(svc.Apply(p.Id).Ok);
        var cfg = File.ReadAllText(Path.Combine(p2, "config.ini"));
        Assert.Contains("[controller-1]\r\nEnabled=True\r\nMode=xinput-native\r\nA=1\r\n", cfg);
        Assert.Contains("[xinput]\r\nEmulatedXInputEnabled=False\r\n", cfg);
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29_P2", new BindsEdit { Sections = new() { ["cab-controller"] = new BindSectionEdit { Mode = "evil" } } }));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29_P2", new BindsEdit { Sections = new() { ["cab-controller"] = new BindSectionEdit { DeviceId = "17" } } }));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29_P2", new BindsEdit { Sections = new() { ["cab-controller"] = new BindSectionEdit { DeviceName = "x=y" } } }));
    }

    [Fact]
    public async Task Api_PageListPreviewApplyUndo_AndCrossSiteRefused()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var folder = BindsFixtures.Folder(c.Dir, "EXVS2IB_V29", snow: true);
        await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29" });
        var page = await c.Http.GetAsync("binds");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Test input", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("binds.js")).StatusCode);
        var st = await c.Get("api/op/binds");
        var json = st.ToJsonString();
        Assert.DoesNotContain("FAKECHIP", json);
        Assert.DoesNotContain("fake-token", json);
        Assert.True(st["thisPc"]!.GetValue<bool>());
        var p = await c.Post("api/op/binds/preview", new { name = "EXVS2IB_V29", edit = new { sections = new Dictionary<string, object> { ["cab-controller"] = new { binds = new Dictionary<string, string> { ["Coin"] = "9" } } } } });
        Assert.DoesNotContain("FAKECHIP", p.ToJsonString());
        var id = p["id"]!.GetValue<string>();
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsync("api/op/binds/apply", new StringContent("{\"id\":\"" + id + "\"}", Encoding.UTF8, "application/json"))).StatusCode);
        var r = await c.Post("api/op/binds/apply", new { id });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Contains("Coin=9\r\n", File.ReadAllText(Path.Combine(folder, "config.ini")));
        var bad = await c.PostRaw("api/op/binds/preview", new { name = "EXVS2IB_V29", edit = new { sections = new Dictionary<string, object> { ["cab-keyboard"] = new { binds = new Dictionary<string, string> { ["Start"] = "Shift" } } } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var u = await c.Post("api/op/binds/undo", new { name = "EXVS2IB_V29" });
        Assert.True(u["ok"]!.GetValue<bool>());
        Assert.Contains("Coin=14\r\n", File.ReadAllText(Path.Combine(folder, "config.ini")));
    }

    [Fact]
    public void Layout_DeriveExpand_Basics()
    {
        var hook = new Dictionary<string, List<string>> { ["A"] = new() { "1", "5", "6", "7", "12" }, ["B"] = new() { "4", "6", "8", "12" }, ["C"] = new() { "2", "7", "8", "12" }, ["D"] = new() { "3" } };
        var d = InputBindLayout.Derive(hook, BindKind.Controller);
        var e = InputBindLayout.Expand(d, BindKind.Controller);
        Assert.Equal("1,5,6,7,12", string.Join(",", e["A"]));
        Assert.Equal("4,6,8,12", string.Join(",", e["B"]));
        Assert.Equal("2,7,8,12", string.Join(",", e["C"]));
        Assert.Equal("Return", InputBindLayout.Canonical("ENTER", BindKind.Keyboard));
        Assert.Null(InputBindLayout.Canonical("Shift", BindKind.Keyboard));
        Assert.Equal("1 (NumPad)", InputBindLayout.Canonical("1 (numpad)", BindKind.Keyboard));
    }

    [Fact]
    public void Controls_defaults_to_Cab_controller_and_Test_input_always_shows_pads_and_keys()
    {
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("binds.js")!);
        Assert.Contains("tab = \"cab-controller\"", js);
        Assert.DoesNotContain("tab = \"cab-keyboard\"", js);
        Assert.Contains("folder.sections.find(s => s.kind === \"controller\")", js);
        Assert.Contains("$(\"#tkeywrap\").hidden = false", js);
        Assert.Contains("$(\"#tpadswrap\").hidden = false", js);
        Assert.DoesNotContain("$(\"#tpadswrap\").hidden = !!s && kb", js);
    }

    [Fact]
    public void SharedKeyboardKeys_OptionChangesWording_AndPersistsPerCab()
    {
        var (root, v29, _, svc, _) = Make();
        Assert.False(svc.State("EXVS2IB_V29").AllowSharedKeyboardKeys);
        var warn = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "Card", "5"));
        Assert.Contains(warn.Notes, n => n.Contains("5 is bound to Coin and Card"));
        Assert.Contains("warn", warn.NoteKinds!);
        Assert.DoesNotContain(warn.Notes, n => n.Contains("triggers"));

        svc.SetAllowSharedKeyboardKeys("EXVS2IB_V29", true);
        Assert.True(svc.State("EXVS2IB_V29").AllowSharedKeyboardKeys);
        Assert.False(svc.State("EXVS2IB_V29_P2").AllowSharedKeyboardKeys);
        var info = svc.Preview("EXVS2IB_V29", One("cab-keyboard", "Card", "5"));
        Assert.Contains(info.Notes, n => n.Contains("5 triggers Coin and Card"));
        Assert.Contains("info", info.NoteKinds!);
        Assert.DoesNotContain(info.Notes, n => n.Contains("is bound to"));

        var games = new GameFolderService(Path.Combine(root, "data"), new PathRunning(), new LogFeed());
        var again = new InputBindsService(Path.Combine(root, "data"), games, new PathRunning(), new LogFeed());
        Assert.True(again.State("EXVS2IB_V29").AllowSharedKeyboardKeys);
        Assert.False(again.State("EXVS2IB_V29_P2").AllowSharedKeyboardKeys);
        Assert.False(File.ReadAllText(Path.Combine(v29, "config.ini")).Contains("allowShared", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OneKeyOnStartCoinAndCard_IsSavedOnEachLine()
    {
        var (_, v29, _, svc, _) = Make();
        svc.SetAllowSharedKeyboardKeys("EXVS2IB_V29", true);
        var p = svc.Preview("EXVS2IB_V29", new BindsEdit { AlsoSnowLauncher = true, Sections = new() { ["cab-keyboard"] = new BindSectionEdit { Binds = new() { ["Start"] = "3", ["Coin"] = "3", ["Card"] = "3" } } } });
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting == "[keyboard] Start" && r.After == "3");
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting == "[keyboard] Coin" && r.After == "3");
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting == "[keyboard] Card" && r.After == "3");
        Assert.Contains(p.Notes, n => n.Contains("3 triggers Start and Coin and Card"));
        Assert.DoesNotContain(p.Notes, n => n.Contains("is stored as"));
        Assert.True(svc.Apply(p.Id).Ok);
        var cfg = File.ReadAllText(Path.Combine(v29, "config.ini"));
        Assert.Contains("Start =3\r\n", cfg);
        Assert.Contains("Coin =3\r\n", cfg);
        Assert.Contains("Card =3\r\n", cfg);
    }

    [Fact]
    public void KeyOnAAndAB_IsStoredAsAB_AndPreviewCanBeNothingToChange()
    {
        var (_, _, _, svc, _) = Make();
        svc.SetAllowSharedKeyboardKeys("EXVS2IB_V29", true);
        // U is already A+B in the fixture. Putting U on the A row as well does not change the hook lines.
        var p = svc.Preview("EXVS2IB_V29", new BindsEdit { AlsoSnowLauncher = false, Sections = new() { ["cab-keyboard"] = new BindSectionEdit { Binds = new() { ["A"] = "J,U", ["AB"] = "U" } } } });
        Assert.Empty(p.Rows);
        Assert.Equal("", p.Id);
        Assert.Contains(p.Notes, n => n.Contains("Nothing to change"));
        Assert.Contains(p.Notes, n => n.Contains("U triggers A and A+B"));
        Assert.Contains(p.Notes, n => n.Contains("U on A and A+B is stored as A+B"));
        Assert.Contains(p.NoteKinds!, k => k == "info");

        var hook = new Dictionary<string, List<string>> { ["A"] = new() { "U" }, ["B"] = new() { "I" }, ["C"] = new() { "O" }, ["Start"] = new() { "3" }, ["Coin"] = new() { "3" }, ["Card"] = new() { "3" } };
        var actions = InputBindLayout.Derive(hook, BindKind.Keyboard);
        actions["AB"] = new() { "U" };
        var folds = InputBindLayout.ComboFolds(actions, BindKind.Keyboard);
        Assert.Contains(folds, n => n.Contains("U on A and A+B is stored as A+B"));
        var expanded = InputBindLayout.Expand(actions, BindKind.Keyboard);
        Assert.Equal(new[] { "U" }, expanded["A"]);
        Assert.Equal(new[] { "I", "U" }, expanded["B"]);
        var back = InputBindLayout.Derive(expanded, BindKind.Keyboard);
        Assert.Empty(back["A"]);
        Assert.Equal(new[] { "U" }, back["AB"]);
    }

    [Fact]
    public async Task Api_SharedKeysOption_IsPerCab_AndDefaultsOff()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var folder = BindsFixtures.Folder(c.Dir, "EXVS2IB_V29", snow: true);
        await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29" });
        var st = await c.Get("api/op/binds");
        Assert.False(st["folders"]![0]!["allowSharedKeyboardKeys"]!.GetValue<bool>());
        var page = await c.Http.GetAsync("binds");
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("id=\"sharekeys\"", html);
        Assert.Contains("Allow one key for several buttons", html);
        var set = await c.Post("api/op/binds/shared-keys", new { name = "EXVS2IB_V29", allow = true });
        Assert.True(set["ok"]!.GetValue<bool>());
        Assert.True(set["allow"]!.GetValue<bool>());
        var st2 = await c.Get("api/op/binds");
        Assert.True(st2["folders"]![0]!["allowSharedKeyboardKeys"]!.GetValue<bool>());
        var p = await c.Post("api/op/binds/preview", new { name = "EXVS2IB_V29", edit = new { alsoSnowLauncher = false, sections = new Dictionary<string, object> { ["cab-keyboard"] = new { binds = new Dictionary<string, string> { ["Card"] = "5" } } } } });
        var notes = string.Join("\n", p["notes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("5 triggers Coin and Card", notes);
        Assert.Contains("info", string.Join(",", p["noteKinds"]!.AsArray().Select(n => n!.GetValue<string>())));
    }

    [Fact]
    public void IniText_CommentOut_UsesOffStamp()
    {
        var doc = IniText.Parse(System.Text.Encoding.UTF8.GetBytes("[controller]\r\nEnabled=False\r\nName=Keyboard only\r\nMode=xinput-native\r\nButtonA=1\r\nButtonR1=6\r\nDeviceId=15\r\n"));
        Assert.Equal("# Mode=xinput-native  (off 20261121-085159)", doc.CommentOut("controller", "Mode", "20261121-085159"));
        Assert.Equal("# Name=Keyboard only  (off 20261121-085159)", doc.CommentOut("controller", "Name", "20261121-085159"));
        Assert.Null(doc.CommentOut("controller", "Mode", "20261121-085159"));
        Assert.Equal("False", doc.Get("controller", "Enabled"));
        Assert.Equal("15", doc.Get("controller", "DeviceId"));
        Assert.Null(doc.Get("controller", "Mode"));
        Assert.Null(doc.Get("controller", "Name"));
        var text = System.Text.Encoding.UTF8.GetString(doc.ToBytes());
        Assert.Contains("# Name=Keyboard only  (off 20261121-085159)", text);
        Assert.Contains("# Mode=xinput-native  (off 20261121-085159)", text);
        Assert.Contains("DeviceId=15", text);
        Assert.DoesNotContain("\r\nMode=", text);
    }

    [Fact]
    public void State_MarksDisabledMode_AndKeyboardOnlyWhenEveryCabControllerIsOff()
    {
        var (_, v29, p2, svc, _) = Make();
        var s = svc.State("EXVS2IB_V29");
        Assert.False(s.KeyboardOnly);
        Assert.False(s.Sections.Single(x => x.Id == "cab-controller").DisabledModePresent);
        var c1 = s.Sections.Single(x => x.Id == "cab-controller-1");
        Assert.True(c1.DisabledModePresent);
        Assert.Equal("xinput-native", c1.Mode);

        var cfg = File.ReadAllText(Path.Combine(p2, "config.ini"));
        cfg = cfg.Replace("[controller]\r\nEnabled =True", "[controller]\r\nEnabled =False\r\nMode=directinput");
        File.WriteAllText(Path.Combine(p2, "config.ini"), cfg);
        var k = svc.State("EXVS2IB_V29_P2");
        Assert.True(k.KeyboardOnly);
        Assert.True(k.Sections.Single(x => x.Id == "cab-controller").DisabledModePresent);
        Assert.True(k.Sections.Single(x => x.Id == "cab-controller-1").DisabledModePresent);
    }

    [Fact]
    public void Preview_DisablingAController_CommentsModeAndName_AndNeverWritesKeyboardOnly()
    {
        var now = new DateTime(2026, 11, 21, 8, 51, 59);
        var (_, v29, _, svc, _) = Make(() => now);
        var p = svc.Preview("EXVS2IB_V29", new BindsEdit { AlsoSnowLauncher = false, Sections = new() { ["cab-controller"] = new BindSectionEdit { Enabled = false, Mode = "xinput-native", DeviceName = "Keyboard only" } } });
        Assert.DoesNotContain(p.Rows, r => r.Setting.Contains("Mode") && r.After == "xinput-native");
        Assert.DoesNotContain(p.Rows, r => r.Setting.Contains("Name") && r.After.Contains("Keyboard only") && !r.After.StartsWith("#"));
        Assert.Contains(p.Rows, r => r.Setting == "[controller] Enabled" && r.After == "False");
        Assert.Contains(p.Rows, r => r.Setting == "[controller] Name" && r.After == "# Name=Razer Panthera PS4  (off 20261121-085159)");
        Assert.True(svc.Apply(p.Id).Ok);
        var text = File.ReadAllText(Path.Combine(v29, "config.ini"));
        Assert.Contains("Enabled =False", text.Split("[controller]", 2)[1].Split("[display]", 2)[0]);
        Assert.Contains("# Name=Razer Panthera PS4  (off 20261121-085159)", text);
        Assert.DoesNotContain("Name=Keyboard only", text);
        var cab = text.Replace("\r\n", "\n").Split("[controller]", 2)[1].Split("[", 2)[0];
        Assert.DoesNotContain("\nMode=xinput-native", cab);
    }

    [Fact]
    public void Preview_FixDisabledControllers_CommentsLeftoverMode_WithKeyboardWarning()
    {
        var now = new DateTime(2026, 11, 21, 8, 51, 59);
        var (_, _, p2, svc, _) = Make(() => now);
        var cfg = File.ReadAllText(Path.Combine(p2, "config.ini"));
        cfg = cfg.Replace("[controller]\r\nEnabled =True\r\n", "[controller]\r\nEnabled =False\r\nName=Keyboard only\r\nMode=xinput-native\r\nButtonA=1\r\nButtonR1=6\r\n");
        File.WriteAllText(Path.Combine(p2, "config.ini"), cfg);
        var p = svc.Preview("EXVS2IB_V29_P2", new BindsEdit { AlsoSnowLauncher = false, FixDisabledControllers = true });
        Assert.Contains(p.Notes, n => n.Contains("This can stop the keyboard working"));
        Assert.NotNull(p.NoteKinds);
        Assert.Equal("warn", p.NoteKinds[p.Notes.ToList().FindIndex(n => n.Contains("This can stop the keyboard working"))]);
        Assert.Contains(p.Rows, r => r.Setting == "[controller] Mode" && r.After == "# Mode=xinput-native  (off 20261121-085159)");
        Assert.Contains(p.Rows, r => r.Setting == "[controller] Name" && r.After == "# Name=Keyboard only  (off 20261121-085159)");
        Assert.Contains(p.Rows, r => r.Setting == "[controller] ButtonA" && r.After == "# ButtonA=1  (off 20261121-085159)");
        Assert.Contains(p.Rows, r => r.Setting == "[controller] ButtonR1" && r.After == "# ButtonR1=6  (off 20261121-085159)");
        Assert.Contains(p.Rows, r => r.Setting == "[controller-1] Mode" && r.After == "# Mode=xinput-native  (off 20261121-085159)");
        Assert.True(svc.Apply(p.Id).Ok);
        var after = File.ReadAllText(Path.Combine(p2, "config.ini"));
        Assert.Contains("# Mode=xinput-native  (off 20261121-085159)", after);
        Assert.Contains("# Name=Keyboard only  (off 20261121-085159)", after);
        Assert.Contains("# ButtonA=1  (off 20261121-085159)", after);
        Assert.Contains("# ButtonR1=6  (off 20261121-085159)", after);
        Assert.DoesNotContain("\nButtonA=1\n", after.Replace("\r\n", "\n"));
        Assert.DoesNotContain("\nName=Keyboard only\n", after.Replace("\r\n", "\n"));
        var st = svc.State("EXVS2IB_V29_P2");
        Assert.True(st.KeyboardOnly);
        Assert.DoesNotContain(st.Sections, x => x.DisabledModePresent);
        var again = svc.Preview("EXVS2IB_V29_P2", new BindsEdit { AlsoSnowLauncher = false, FixDisabledControllers = true });
        Assert.Empty(again.Rows);
        Assert.Contains(again.Notes, n => n.Contains("Nothing to change"));
    }

    [Fact]
    public void Preview_NameKeyboardOnlyOnAnEnabledSection_IsNotWritten()
    {
        var (_, _, _, svc, _) = Make();
        var p = svc.Preview("EXVS2IB_V29", new BindsEdit { AlsoSnowLauncher = false, Sections = new() { ["cab-controller"] = new BindSectionEdit { Enabled = true, DeviceName = "Keyboard only" } } });
        Assert.DoesNotContain(p.Rows, r => r.Setting.Contains("Name"));
        Assert.Contains(p.Notes, n => n.Contains("Name 'Keyboard only' is not written"));
    }

    [Fact]
    public async Task Api_FixDisabledControllers_AndControlsPageWarn()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var folder = BindsFixtures.Folder(c.Dir, "EXVS2IB_V29_P2", snow: false);
        var cfg = File.ReadAllText(Path.Combine(folder, "config.ini"));
        File.WriteAllText(Path.Combine(folder, "config.ini"), cfg.Replace("[controller]\r\nEnabled =True\r\n", "[controller]\r\nEnabled =False\r\nMode=directinput\r\n"));
        await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29_P2" });
        var st = await c.Get("api/op/binds");
        var f = st["folders"]![0]!;
        Assert.True(f["keyboardOnly"]!.GetValue<bool>());
        Assert.True(f["sections"]!.AsArray().First(s => s!["id"]!.GetValue<string>() == "cab-controller")!["disabledModePresent"]!.GetValue<bool>());
        var html = await (await c.Http.GetAsync("binds")).Content.ReadAsStringAsync();
        Assert.Contains("id=\"kbmode\"", html);
        Assert.Contains("id=\"cabkind\"", html);
        var p = await c.Post("api/op/binds/preview", new { name = "EXVS2IB_V29_P2", edit = new { alsoSnowLauncher = false, fixDisabledControllers = true } });
        var notes = string.Join("\n", p["notes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("This can stop the keyboard working", notes);
        Assert.False(string.IsNullOrEmpty(p["id"]!.GetValue<string>()));
    }

    [Fact]
    public void TakePadFrom_turns_the_other_cab_off_so_this_cab_can_use_the_pad()
    {
        var (_, v29, p2, svc, _) = Make();
        static void SetDevice(string folder)
        {
            var path = Path.Combine(folder, "config.ini");
            var text = File.ReadAllText(path).Replace("DeviceId =15", "DeviceId =1");
            File.WriteAllText(path, text);
        }
        SetDevice(v29);
        SetDevice(p2);
        var preview = svc.Preview("EXVS2IB_V29_P2", new BindsEdit
        {
            AlsoSnowLauncher = false,
            TakePadFrom = new() { "EXVS2IB_V29" },
            Sections = new() { ["cab-controller"] = new BindSectionEdit { Enabled = true, DeviceId = "1", DeviceName = "Razer Panthera PS4" } },
        });
        Assert.Contains(preview.Rows, r => r.File.Contains("EXVS2IB_V29") && r.Setting.Contains("Enabled") && r.After == "False");
        Assert.Contains(preview.Notes, n => n.Contains("EXVS2IB_V29") && n.Contains("turned off"));
        Assert.False(string.IsNullOrEmpty(preview.Id));
        var saved = svc.Apply(preview.Id);
        Assert.True(saved.Ok, saved.Message);
        var from = svc.State("EXVS2IB_V29").Sections.Single(s => s.Id == "cab-controller");
        var to = svc.State("EXVS2IB_V29_P2").Sections.Single(s => s.Id == "cab-controller");
        Assert.Equal("False", from.Enabled, ignoreCase: true);
        Assert.Equal("True", to.Enabled, ignoreCase: true);
        Assert.Equal("1", to.DeviceId);
    }

}
