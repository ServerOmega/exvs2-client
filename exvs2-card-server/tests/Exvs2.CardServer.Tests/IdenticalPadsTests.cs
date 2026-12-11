using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Input;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Tests;

/// <summary>2026-12-07: two pads of the same model on one PC both moved one cab, and the Controls page couldn't separate them.
/// The game's input hook picks a pad for a controller section when its Path equals the pad's device path, OR its Name equals the
/// pad's product name, OR the pad sits at the hook's own number (DeviceId): a Name line therefore matched both identical pads
/// whatever the number said. Identical pads are now numbered "(1)" "(2)" and picked by device path, with no Name line.
/// All Windows data is mocked; the paths below are made up.</summary>
public class IdenticalPadsTests
{
    private const string Generic = "Microsoft PC-joystick driver";
    private const string PathA = @"\\?\HID#VID_4444&PID_0004&IG_00#9&aaaa&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string PathB = @"\\?\HID#VID_4444&PID_0004&IG_00#9&bbbb&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    private sealed class Sys : IPadSystem
    {
        public bool Available => true;
        public List<int> Slots { get; } = new();
        public List<JoyInfo> Joys { get; } = new();
        public Dictionary<int, string> JoyKeys { get; } = new();
        public Dictionary<string, string> Oem { get; } = new();
        public List<HidInfo> Hid { get; } = new();
        public List<RawPadInfo> Raw { get; } = new();
        public IReadOnlyList<int> XInputSlots() => Slots;
        public IReadOnlyList<JoyInfo> Joysticks() => Joys;
        public string? JoystickOemKey(int id) => JoyKeys.GetValueOrDefault(id);
        public string? OemName(string key) => Oem.GetValueOrDefault(key);
        public IReadOnlyList<HidInfo> HidDevices() => Hid;
        public IReadOnlyList<RawPadInfo> RawPads() => Raw;
    }

    private static Sys TwoXInput(bool withRaw = true)
    {
        var s = new Sys();
        s.Slots.AddRange(new[] { 0, 1 });
        s.Joys.Add(new JoyInfo(0, Generic, 1, 2, 10, 5, true));
        s.Joys.Add(new JoyInfo(1, Generic, 1, 2, 10, 5, true));
        s.JoyKeys[0] = s.JoyKeys[1] = "VID_4444&PID_0004";
        s.Hid.Add(new HidInfo(0x4444, 4, "Pad X", true)); s.Hid.Add(new HidInfo(0x4444, 4, "Pad X", true));
        if (withRaw) { s.Raw.Add(new RawPadInfo(PathA, 0x4444, 4)); s.Raw.Add(new RawPadInfo(PathB, 0x4444, 4)); }
        return s;
    }

    [Fact]
    public void Identical_pads_are_numbered_and_each_gets_its_own_device_path()
    {
        var pads = PadLogic.Enumerate(TwoXInput());
        Assert.Equal(new[] { "Pad X (1)", "Pad X (2)" }, pads.Select(p => p.Label));
        Assert.All(pads, p => { Assert.Equal("Pad X", p.Name); Assert.True(p.HasTwin); });
        Assert.Equal(new[] { PathA, PathB }, pads.Select(p => p.RawPath));
    }

    [Fact]
    public void An_identical_pad_is_written_without_a_Name_and_by_path_with_number_16()
    {
        var pads = PadLogic.Enumerate(TwoXInput());
        Assert.True(PadLogic.UsesPath(pads[1]));
        Assert.Equal(("xinput-native", "16", ""), PadLogic.Assign(pads[1], "xinput"));
        Assert.Equal(("", "16", ""), PadLogic.Assign(pads[1], "directinput"));
    }

    [Fact]
    public void A_pad_with_no_twin_is_written_exactly_as_before()
    {
        var s = TwoXInput(); s.Slots.RemoveAt(1); s.Joys.RemoveAt(1); s.Hid.RemoveAt(1); s.Raw.RemoveAt(1);
        var p = Assert.Single(PadLogic.Enumerate(s));
        Assert.False(p.HasTwin);
        Assert.Equal("Pad X", p.Label);
        Assert.False(PadLogic.UsesPath(p));
        Assert.Equal(("xinput-native", "0", "Pad X"), PadLogic.Assign(p, "xinput"));
    }

    [Fact]
    public void Identical_pads_without_a_matching_raw_list_fall_back_to_no_Name_and_their_number()
    {
        var pads = PadLogic.Enumerate(TwoXInput(withRaw: false));
        Assert.All(pads, p => Assert.Null(p.RawPath));
        Assert.False(PadLogic.UsesPath(pads[1]));
        Assert.Equal(("xinput-native", "1", ""), PadLogic.Assign(pads[1], "xinput"));   // still no Name: it would match both pads
        var s = TwoXInput(); s.Raw.RemoveAt(1);                                          // the raw list shows only one of the two
        Assert.All(PadLogic.Enumerate(s), p => Assert.Null(p.RawPath));
    }

    [Fact]
    public void A_too_long_path_is_not_used()
    {
        var s = TwoXInput(); s.Raw[1] = new RawPadInfo(PathB + new string('x', 200), 0x4444, 4);
        var pads = PadLogic.Enumerate(s);
        Assert.True(PadLogic.UsesPath(pads[0])); Assert.False(PadLogic.UsesPath(pads[1]));
    }

    [Fact]
    public void Twins_of_different_models_are_not_mixed_up()
    {
        var s = TwoXInput();
        s.Joys.Add(new JoyInfo(2, Generic, 1, 3, 12, 2, true)); s.JoyKeys[2] = "VID_5555&PID_0005"; s.Oem["VID_5555&PID_0005"] = "Fight Stick";
        s.Raw.Add(new RawPadInfo(@"\\?\HID#VID_5555&PID_0005#7&cccc&0&0000#{x}", 0x5555, 5));
        var pads = PadLogic.Enumerate(s);
        var stick = Assert.Single(pads, p => p.Name == "Fight Stick");
        Assert.False(stick.HasTwin);
        Assert.Equal("Fight Stick", stick.Label);
        Assert.Equal(2, pads.Count(p => p.HasTwin));
    }

    [Fact]
    public void Match_follows_the_path_ignoring_case_and_the_number()
    {
        var pads = PadLogic.Enumerate(TwoXInput());
        Assert.Equal("x1", PadLogic.Match(pads, "xinput-native", "16", PathB.ToLowerInvariant())?.Key);
        Assert.Equal("x0", PadLogic.Match(pads, "xinput-native", "1", PathA)?.Key);   // the path wins over a number that points elsewhere
        Assert.Null(PadLogic.Match(pads, "xinput-native", "0", @"\\?\HID#unplugged"));
    }

    [Fact]
    public void Advice_warns_when_a_Name_matches_both_pads_and_when_a_path_pad_is_gone()
    {
        var pads = PadLogic.Enumerate(TwoXInput());
        var byName = PadLogic.Advice(pads, "xinput-native", "1", "Pad X", true);
        Assert.Contains(byName, a => a.Contains("2 pads called \"Pad X\"") && a.Contains("all of them move this cab"));
        var byPath = PadLogic.Advice(pads, "xinput-native", "16", "", true, PathA);
        Assert.Empty(byPath);
        Assert.Contains(PadLogic.Advice(pads, "xinput-native", "16", "", true, @"\\?\HID#gone"), a => a.Contains("isn't plugged in"));
        Assert.Contains(PadLogic.Advice(pads, "xinput-native", "16", "Pad X", true, PathA), a => a.Contains("Clear the name"));
        Assert.Empty(PadLogic.Advice(pads, "xinput-native", "1", "Pad X", false));
    }

    [Fact]
    public void Two_cabs_on_different_pads_by_path_are_not_a_shared_pad_but_the_same_path_is()
    {
        var a = new PadLogic.SectionUse("V29", "controller", "Cab controller", true, "xinput-native", "16", PathA);
        var b = new PadLogic.SectionUse("V29_P3", "controller", "Cab controller", true, "xinput-native", "16", PathB);
        // [2026-12-10 two cabs] Both are XInput sections: paths don't separate them, and two cabs in XInput get the warning.
        Assert.Equal(new[] { PadLogic.XInputTwoCabs }, PadLogic.Conflicts(new[] { a, b }));
        Assert.Equal(new[] { PadLogic.XInputTwoCabs }, PadLogic.Conflicts(new[] { a, b with { Path = PathA.ToLowerInvariant() } }));
        // In DirectInput, two cabs on different pads by path are not a shared pad, but the same path is.
        var da = a with { Mode = "" }; var db = b with { Mode = "" };
        Assert.Empty(PadLogic.Conflicts(new[] { da, db }));
        var same = PadLogic.Conflicts(new[] { da, db with { Path = PathA.ToLowerInvariant() } });
        Assert.Single(same); Assert.Contains("the same pad", same[0]);
    }

    // ---- the INI side ----

    private static (string Root, string Folder, InputBindsService Svc) MakeCab(string controllerSection)
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2pads-" + Guid.NewGuid().ToString("n")[..10]);
        var folder = BindsFixtures.Folder(root, "EXVS2IB_V29", snow: false);
        var ini = BindsFixtures.ConfigIni.Replace("[controller]\r\nEnabled =True", controllerSection + "[controllerold]\r\nEnabled =True");
        File.WriteAllText(Path.Combine(folder, "config.ini"), ini);
        var run = new NoRun();
        var games = new GameFolderService(Path.Combine(root, "data"), run, new LogFeed());
        games.Add(folder, "EXVS2IB_V29");
        return (root, folder, new InputBindsService(Path.Combine(root, "data"), games, run, new LogFeed()));
    }

    private sealed class NoRun : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    private static BindsEdit Pick(string? path, string deviceId, string name, string mode = "xinput-native") =>
        new() { AlsoSnowLauncher = false, Sections = new() { ["cab-controller"] = new BindSectionEdit { Enabled = true, Mode = mode, ModeChangeConfirmed = true, DeviceId = deviceId, DeviceName = name, Path = path } } };

    private const string OldPad = "[controller]\r\nEnabled=True\r\nDeviceId=0\r\nName=Pad X\r\nMode=xinput-native\r\nA=1\r\n";

    [Fact]
    public void Picking_an_identical_pad_writes_Path_and_16_and_removes_the_Name_that_matched_both()
    {
        var (_, folder, svc) = MakeCab(OldPad);
        var pv = svc.Preview("EXVS2IB_V29", Pick(PathB, "16", ""));
        Assert.DoesNotContain(pv.Rows, r => r.Before.Contains("9&bbbb") || r.After.Contains("9&bbbb"));          // the page never shows a path
        Assert.Contains(pv.Rows, r => r.Setting == "[controller] Path" && r.After == InputBindsService.PathShown);
        Assert.True(svc.Apply(pv.Id).Ok);
        var ini = File.ReadAllText(Path.Combine(folder, "config.ini"));
        var section = ini[ini.IndexOf("[controller]", StringComparison.Ordinal)..ini.IndexOf("[controllerold]", StringComparison.Ordinal)];
        Assert.Contains("Path=" + PathB + "\r\n", section);
        Assert.Contains("DeviceId=16\r\n", section);
        Assert.DoesNotContain("Name=", section);
        Assert.Contains("Mode=xinput-native", section);
        var st = svc.State("EXVS2IB_V29").Sections.Single(x => x.Id == "cab-controller");
        Assert.True(st.HasPath); Assert.Equal(PathB, st.Path); Assert.Null(st.DeviceName);
        Assert.DoesNotContain("Path", st.OtherKeys);
        Assert.DoesNotContain("9&bbbb", System.Text.Json.JsonSerializer.Serialize(st));                           // not in anything sent to a page
    }

    [Fact]
    public void Picking_any_other_pad_removes_an_old_Path_so_it_cannot_keep_picking_the_old_pad()
    {
        var (_, folder, svc) = MakeCab("[controller]\r\nEnabled=True\r\nDeviceId=16\r\nPath=" + PathA + "\r\nMode=xinput-native\r\nA=1\r\n");
        var pv = svc.Preview("EXVS2IB_V29", Pick("", "0", "Pad Y"));
        Assert.True(svc.Apply(pv.Id).Ok);
        var ini = File.ReadAllText(Path.Combine(folder, "config.ini"));
        Assert.DoesNotContain("Path=", ini);
        Assert.Contains("Name=Pad Y\r\n", ini);
    }

    [Fact]
    public void Keyboard_only_comments_out_the_Path_line_too()
    {
        var (_, folder, svc) = MakeCab("[controller]\r\nEnabled=True\r\nDeviceId=16\r\nPath=" + PathA + "\r\nMode=xinput-native\r\nA=1\r\n");
        var pv = svc.Preview("EXVS2IB_V29", new BindsEdit { AlsoSnowLauncher = false, Sections = new() { ["cab-controller"] = new BindSectionEdit { Enabled = false } } });
        Assert.True(svc.Apply(pv.Id).Ok);
        var ini = File.ReadAllText(Path.Combine(folder, "config.ini"));
        Assert.DoesNotContain("\r\nPath=", ini);
        Assert.Contains("# Path=", ini);
    }

    [Fact]
    public void A_cab_cannot_take_the_exact_pad_another_cab_already_follows()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2pads-" + Guid.NewGuid().ToString("n")[..10]);
        var a = BindsFixtures.Folder(root, "EXVS2IB_V29", snow: false);
        var b = BindsFixtures.Folder(root, "EXVS2IB_V29_P3", snow: false);
        File.WriteAllText(Path.Combine(a, "config.ini"), BindsFixtures.ConfigIni.Replace("[controller]\r\nEnabled =True", "[controller]\r\nEnabled=True\r\nDeviceId=16\r\nPath=" + PathA + "\r\nMode=xinput-native\r\n[controllerold]\r\nEnabled =True"));
        var run = new NoRun();
        var games = new GameFolderService(Path.Combine(root, "data"), run, new LogFeed());
        games.Add(a, "EXVS2IB_V29"); games.Add(b, "EXVS2IB_V29_P3");
        var svc = new InputBindsService(Path.Combine(root, "data"), games, run, new LogFeed());
        var edit = Pick(PathA.ToUpperInvariant().Replace("HID#", "HID#"), "16", ""); edit.ExclusivePad = true;
        edit.Sections!["cab-controller"].Path = PathA;
        var ex = Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29_P3", edit));
        Assert.Contains("already uses this pad", ex.Message);
        var other = Pick(PathB, "16", ""); other.ExclusivePad = true;
        Assert.NotNull(svc.Preview("EXVS2IB_V29_P3", other).Id);
    }

    [Fact]
    public void A_path_with_a_semicolon_or_a_control_character_is_refused()
    {
        var (_, _, svc) = MakeCab(OldPad);
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", Pick(@"\\?\HID#a;b", "16", "")));
        Assert.Throws<GameFolderException>(() => svc.Preview("EXVS2IB_V29", Pick("\\\\?\\HID#a\r\nb", "16", "")));
    }

    // ---- the web side ----

    private sealed class SysPads(IPadSystem sys) : IPadSource
    {
        public bool Available => true;
        public IReadOnlyList<PadDevice> List() => PadLogic.Enumerate(sys);
        public IReadOnlyList<PadState> States() => Array.Empty<PadState>();
    }

    [Fact]
    public async Task Pads_route_numbers_identical_pads_and_never_sends_a_device_path_to_the_page()
    {
        await using var c = await TestClient.Start();
        c.Rt.Pads = new SysPads(TwoXInput());
        var l = await c.Get("api/op/pads");
        var pads = l["pads"]!.AsArray();
        Assert.Equal(new[] { "Pad X (1)", "Pad X (2)" }, pads.Select(p => p!["label"]!.GetValue<string>()));
        Assert.All(pads, p => { Assert.True(p!["twin"]!.GetValue<bool>()); Assert.True(p["usePath"]!.GetValue<bool>()); Assert.Equal("16", p["assign"]!["deviceId"]!.GetValue<string>()); Assert.Equal("", p["assign"]!["name"]!.GetValue<string>()); });
        Assert.DoesNotContain("9&aaaa", l.ToJsonString());
        Assert.DoesNotContain("9&bbbb", l.ToJsonString());
    }

    [Fact]
    public async Task Preview_turns_the_picked_pad_key_into_a_Path_on_the_server_and_ignores_a_path_from_the_page()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Pads = new SysPads(TwoXInput());
        var folder = BindsFixtures.Folder(c.Dir, "EXVS2IB_V29", snow: false);
        File.WriteAllText(Path.Combine(folder, "config.ini"), BindsFixtures.ConfigIni.Replace("[controller]\r\nEnabled =True", OldPad + "[controllerold]\r\nEnabled =True"));
        await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29" });
        var pv = await c.Post("api/op/binds/preview", new { name = "EXVS2IB_V29", edit = new { alsoSnowLauncher = false, sections = new Dictionary<string, object> { ["cab-controller"] = new { enabled = true, mode = "xinput-native", deviceId = "16", deviceName = "", padKey = "x1", path = @"\\?\HID#evil" } } } });
        Assert.DoesNotContain("9&bbbb", pv.ToJsonString());
        Assert.DoesNotContain("evil", pv.ToJsonString());
        var r = await c.Post("api/op/binds/apply", new { id = pv["id"]!.GetValue<string>() });
        Assert.True(r["ok"]!.GetValue<bool>());
        var ini = File.ReadAllText(Path.Combine(folder, "config.ini"));
        Assert.Contains("Path=" + PathB + "\r\n", ini);
        Assert.DoesNotContain("evil", ini);
        Assert.DoesNotContain("Name=Pad X", ini);
        var st = await c.Get("api/op/binds");
        Assert.DoesNotContain("9&bbbb", st.ToJsonString());
        var l = await c.Get("api/op/pads");
        var sec = l["sections"]!.AsArray().First(x => x!["id"]!.GetValue<string>() == "cab-controller")!;
        Assert.Equal("x1", sec["matched"]!.GetValue<string>());
        Assert.True(sec["hasPath"]!.GetValue<bool>());
    }
}
