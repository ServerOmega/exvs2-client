using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Input;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Linux fight sticks (2026-12-13): Proton sends every pad but DS4 / DualSense / Switch Pro through Wine's SDL layer, which
/// renumbers a stick's buttons in Xbox order. The Client hands such pads over as raw HID (PROTON_ENABLE_HIDRAW) when it can, and when
/// it can't, Controls numbers the stick the way the game will get it and says so in one line.</summary>
public class LinuxHidrawTests
{
    static EvdevNode Node(string node, string name, int vid, int pid, string key, string abs, string? hidraw = null) =>
        new(node, name, vid, pid, EvdevLogic.ParseBits(key), EvdevLogic.ParseBits(abs), false, new HashSet<int>(), null, hidraw);
    static string Words(IEnumerable<int> bits, int words)
    {
        var w = new ulong[words];
        foreach (var b in bits) w[b / 64] |= 1UL << (b % 64);
        return string.Join(" ", w.Reverse().Select(x => x.ToString("x")));
    }
    static string KeyBits(params int[] k) => Words(k, 12);
    static string AbsBits(params int[] a) => Words(a, 1);

    // Razer Panthera PS4 (1532:0401): 14 buttons 0x130-0x13d, X Y Z Rx Ry Rz and the hat.
    static EvdevNode Panthera(string ev = "event2", string? hid = "/dev/hidraw3") => Node("/dev/input/" + ev, "Razer Razer Panthera PS4", 0x1532, 0x0401, "3fff000000000000 0 0 0 0", "3003f", hid);
    static EvdevNode Xbox(string ev = "event5") => Node("/dev/input/" + ev, "Microsoft X-Box 360 pad", 0x045e, 0x028e, KeyBits(0x130, 0x131, 0x133, 0x134, 0x136, 0x137, 0x13a, 0x13b, 0x13c, 0x13d, 0x13e), AbsBits(0, 1, 2, 3, 4, 5, 0x10, 0x11), "/dev/hidraw5");
    static EvdevNode Ds4(string ev = "event7") => Node("/dev/input/" + ev, "Sony Interactive Entertainment Wireless Controller", 0x054c, 0x09cc, KeyBits(0x130, 0x131, 0x133, 0x134, 0x136, 0x137, 0x138, 0x139, 0x13a, 0x13b, 0x13c, 0x13d, 0x13e), AbsBits(0, 1, 2, 3, 4, 5, 0x10, 0x11), "/dev/hidraw7");
    // A plain 8-button arcade stick (Hori-style, 0f0d:0087): raw HID buttons 1-8 = codes 0x120.. in order, nothing like a PS4.
    static EvdevNode PlainStick(string ev = "event12") => Node("/dev/input/" + ev, "HORI CO.,LTD. Fighting Stick", 0x0f0d, 0x0087, KeyBits(0x120, 0x121, 0x122, 0x123, 0x124, 0x125, 0x126, 0x127), AbsBits(0x10, 0x11), "/dev/hidraw9");

    sealed class Fake : IEvdevSystem
    {
        public bool Present => true;
        public List<EvdevNode> All { get; } = new();
        public HashSet<string> Locked { get; } = new();          // hidraw paths this user may not open
        public Dictionary<string, EvdevSnapshot> Snaps { get; } = new();
        public IReadOnlyList<EvdevNode> Nodes() => All.ToList();
        public EvdevSnapshot? Read(EvdevNode n) => Snaps.GetValueOrDefault(n.Node) ?? new EvdevSnapshot(new HashSet<int>(), new Dictionary<int, EvdevAbs>());
        public bool? HidrawOpenable(EvdevNode n) => n.Hidraw is { } h && !Locked.Contains(h);
    }

    static string Env(HidrawPlan plan, params string[] alreadySet)
    {
        var env = new Dictionary<string, string>();
        LinuxEnv.WithHidraw(env, k => alreadySet.Contains(k), () => plan);
        return env.GetValueOrDefault("PROTON_ENABLE_HIDRAW", "");
    }

    // ---- which pads get the raw device ----

    [Fact]
    public void A_Panthera_with_read_write_hidraw_access_is_handed_over_and_the_value_has_the_id_in_Proton_form()
    {
        var f = new Fake(); f.All.Add(Panthera());
        var plan = LinuxHidraw.PlanFor(f);
        Assert.Equal(new[] { new HidrawId(0x1532, 0x0401) }, plan.Enable);
        Assert.Empty(plan.Blocked);
        Assert.Equal("0x1532/0x0401", Env(plan));
    }

    [Fact]
    public void Xbox_pads_PlayStation_pads_and_non_pads_are_left_alone()
    {
        var f = new Fake();
        f.All.Add(Xbox()); f.All.Add(Ds4());
        f.All.Add(Node("/dev/input/event3", "AT keyboard", 1, 1, KeyBits(Enumerable.Range(1, 100).ToArray()), "0", "/dev/hidraw1"));
        var plan = LinuxHidraw.PlanFor(f);
        Assert.Empty(plan.Enable); Assert.Empty(plan.Blocked);
        Assert.Equal("", Env(plan));                                                  // nothing added when there is nothing to add
    }

    [Fact]
    public void Several_models_become_one_comma_separated_list_and_a_model_is_listed_once()
    {
        var f = new Fake();
        f.All.Add(Panthera("event2", "/dev/hidraw3")); f.All.Add(Panthera("event9", "/dev/hidraw4")); f.All.Add(PlainStick());
        Assert.Equal("0x0f0d/0x0087,0x1532/0x0401", Env(LinuxHidraw.PlanFor(f)));
    }

    [Fact]
    public void A_pad_without_hidraw_access_is_blocked_not_enabled_and_one_locked_twin_blocks_its_model()
    {
        var f = new Fake(); f.All.Add(Panthera("event2", "/dev/hidraw3")); f.All.Add(PlainStick());
        f.Locked.Add("/dev/hidraw3");
        var plan = LinuxHidraw.PlanFor(f);
        Assert.Equal(new[] { new HidrawId(0x0f0d, 0x0087) }, plan.Enable);
        Assert.Equal(new[] { new HidrawId(0x1532, 0x0401) }, plan.Blocked);
        Assert.Equal("0x0f0d/0x0087", Env(plan));

        var twins = new Fake(); twins.All.Add(Panthera("event2", "/dev/hidraw3")); twins.All.Add(Panthera("event9", "/dev/hidraw4")); twins.Locked.Add("/dev/hidraw4");
        Assert.Equal(new[] { new HidrawId(0x1532, 0x0401) }, LinuxHidraw.PlanFor(twins).Blocked);

        var noNode = new Fake(); noNode.All.Add(Panthera("event2", null));           // no /dev/hidraw at all (a virtual pad)
        Assert.Equal(new[] { new HidrawId(0x1532, 0x0401) }, LinuxHidraw.PlanFor(noNode).Blocked);
    }

    // ---- the user's own settings win ----

    [Theory]
    [InlineData("PROTON_ENABLE_HIDRAW")]
    [InlineData("PROTON_DISABLE_HIDRAW")]
    [InlineData("PROTON_PREFER_SDL")]
    public void Nothing_is_added_when_the_user_already_set_one_of_the_three_variables(string set)
    {
        var f = new Fake(); f.All.Add(Panthera());
        Assert.Equal("", Env(LinuxHidraw.PlanFor(f), set));
    }

    static LinuxRunner Ge(Dictionary<string, string>? env = null, RunnerKind kind = RunnerKind.Proton) =>
        new() { Kind = kind, RunnerPath = kind == RunnerKind.Wine ? "/usr/bin/wine" : "/opt/GE-Proton", Env = env ?? new() };
    static HidrawPlan Plan() => new(new[] { new HidrawId(0x1532, 0x0401) }, Array.Empty<HidrawId>());
    static Func<string, string?> NoneInstalled => _ => null;

    [Fact]
    public void A_Proton_cab_gets_the_variable_through_Compose_and_the_preview_shows_it()
    {
        var plan = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: false, which: NoneInstalled, hidraw: () => Plan());
        Assert.Equal("0x1532/0x0401", plan.Psi.Environment["PROTON_ENABLE_HIDRAW"]);
        var umu = CabLaunch.Compose("/g", "x.exe", new LinuxRunner { Kind = RunnerKind.Umu }, null, windows: false, which: NoneInstalled, hidraw: () => Plan());
        Assert.Equal("0x1532/0x0401", umu.Psi.Environment["PROTON_ENABLE_HIDRAW"]);
    }

    [Fact]
    public void Wine_cabs_and_calls_without_a_pad_list_are_unchanged()
    {
        var wine = CabLaunch.Compose("/g", "x.exe", Ge(kind: RunnerKind.Wine), null, windows: false, which: NoneInstalled, hidraw: () => Plan());
        Assert.False(wine.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
        var off = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: false, which: NoneInstalled);
        Assert.False(off.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
        var empty = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: false, which: NoneInstalled, hidraw: () => HidrawPlan.None);
        Assert.False(empty.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
        var win = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: true, which: NoneInstalled, hidraw: () => Plan());
        Assert.False(win.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
    }

    [Fact]
    public void The_cabs_and_global_settings_and_the_inherited_environment_keep_their_choice()
    {
        var mine = CabLaunch.Compose("/g", "x.exe", Ge(new() { ["PROTON_ENABLE_HIDRAW"] = "0x0f0d/0x0087" }), null, windows: false, which: NoneInstalled, hidraw: () => Plan());
        Assert.Equal("0x0f0d/0x0087", mine.Psi.Environment["PROTON_ENABLE_HIDRAW"]);
        var global = new LinuxGlobal { Env = new() { ["PROTON_PREFER_SDL"] = "1" } };
        var sdl = CabLaunch.Compose("/g", "x.exe", Ge(), global, windows: false, which: NoneInstalled, hidraw: () => Plan());
        Assert.False(sdl.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
        var off = CabLaunch.Compose("/g", "x.exe", Ge(new() { ["PROTON_DISABLE_HIDRAW"] = "1" }), null, windows: false, which: NoneInstalled, hidraw: () => Plan());
        Assert.False(off.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));

        var old = Environment.GetEnvironmentVariable("PROTON_DISABLE_HIDRAW");       // started from a shell that already set it
        try
        {
            Environment.SetEnvironmentVariable("PROTON_DISABLE_HIDRAW", "1");
            var inherited = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: false, which: NoneInstalled, hidraw: () => Plan());
            Assert.False(inherited.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
        }
        finally { Environment.SetEnvironmentVariable("PROTON_DISABLE_HIDRAW", old); }
    }

    [Fact]
    public void A_pad_list_that_fails_to_read_adds_nothing_and_does_not_stop_the_launch()
    {
        var plan = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: false, which: NoneInstalled, hidraw: () => throw new IOException("sys gone"));
        Assert.False(plan.Psi.Environment.ContainsKey("PROTON_ENABLE_HIDRAW"));
    }

    [Fact]
    public void Flatpak_launches_forward_the_variable_to_the_host()
    {
        var plan = CabLaunch.Compose("/g", "x.exe", Ge(), null, windows: false, which: NoneInstalled, spawnOnHost: true, hidraw: () => Plan());
        Assert.Contains(plan.Psi.ArgumentList, a => a.Contains("PROTON_ENABLE_HIDRAW=0x1532/0x0401"));
    }

    // ---- Controls: the numbers the game will get ----

    static LinuxPadSource Source(Fake f, Dictionary<string, string>? settings = null) =>
        new(f, n => settings?.GetValueOrDefault(n));

    [Fact]
    public void A_Panthera_the_game_can_open_raw_keeps_the_normal_numbers_and_has_no_notice()
    {
        var f = new Fake(); f.All.Add(Panthera());
        f.Snaps["/dev/input/event2"] = new EvdevSnapshot(new HashSet<int> { 0x131, 0x138 }, new Dictionary<int, EvdevAbs>());
        var src = Source(f);
        var pad = Assert.Single(src.List());
        Assert.Null(pad.Notice); Assert.Equal(14, pad.Buttons);
        Assert.Equal(new[] { 2, 9 }, Assert.Single(src.States()).Pressed);              // Cross 2, Share 9: raw DirectInput order
    }

    [Fact]
    public void A_Panthera_Linux_won_t_hand_over_is_numbered_in_Xbox_order_with_one_plain_line()
    {
        var f = new Fake(); f.All.Add(Panthera()); f.Locked.Add("/dev/hidraw3");
        var old = LinuxPadSource.StateFor; LinuxPadSource.StateFor = TimeSpan.Zero;
        try
        {
            var src = Source(f);
            var pad = Assert.Single(src.List());
            Assert.Equal(10, pad.Buttons);
            Assert.Equal(LinuxHidraw.NoAccessNote, pad.Notice);
            Assert.DoesNotContain("\n", pad.Notice);
            // Panthera key codes in order: Square 0x130, Cross 0x131, Circle 0x132, Triangle 0x133, L1 0x134, R1 0x135, L2 0x136, R2 0x137,
            // Share 0x138, Options 0x139, L3 0x13a, R3 0x13b, PS 0x13c, Touchpad 0x13d.
            (int Code, int Number)[] expect = { (0x131, 1), (0x132, 2), (0x130, 3), (0x133, 4), (0x134, 5), (0x135, 6), (0x138, 7), (0x139, 8), (0x13a, 9), (0x13b, 10) };
            foreach (var (code, number) in expect)
            {
                f.Snaps["/dev/input/event2"] = new EvdevSnapshot(new HashSet<int> { code }, new Dictionary<int, EvdevAbs>());
                Assert.Equal(new[] { number }, Assert.Single(src.States()).Pressed);
            }
            foreach (var none in new[] { 0x136, 0x137, 0x13c, 0x13d })                  // L2 / R2 are analog there; PS and Touchpad are dropped
            {
                f.Snaps["/dev/input/event2"] = new EvdevSnapshot(new HashSet<int> { none }, new Dictionary<int, EvdevAbs>());
                Assert.Empty(Assert.Single(src.States()).Pressed);
            }
            f.Locked.Clear();                                                             // access arrives (udev rule, new session): normal numbers again
            f.Snaps["/dev/input/event2"] = new EvdevSnapshot(new HashSet<int> { 0x131 }, new Dictionary<int, EvdevAbs>());
            Assert.Equal(new[] { 2 }, Assert.Single(src.States()).Pressed);
            Assert.Null(Assert.Single(src.List()).Notice);
        }
        finally { LinuxPadSource.StateFor = old; }
    }

    [Fact]
    public void Other_sticks_keep_their_raw_numbers_and_the_users_own_settings_decide_the_rest()
    {
        var f = new Fake(); f.All.Add(PlainStick()); f.Locked.Add("/dev/hidraw9");
        Assert.Null(Assert.Single(Source(f).List()).Notice);                              // not PS4-shaped: nothing known to renumber
        Assert.Equal(8, Assert.Single(Source(f).List()).Buttons);

        var g = new Fake(); g.All.Add(Panthera());                                       // access is fine, but the user forces SDL
        foreach (var v in new[] { "PROTON_PREFER_SDL", "PROTON_DISABLE_HIDRAW" })
        {
            var pad = Assert.Single(Source(g, new() { [v] = "1" }).List());
            Assert.Equal(LinuxHidraw.SdlNote, pad.Notice); Assert.Equal(10, pad.Buttons);
        }
        Assert.Null(Assert.Single(Source(g, new() { ["PROTON_PREFER_SDL"] = "0" }).List()).Notice);   // "0" is off
        var own = new Fake(); own.All.Add(Panthera()); own.Locked.Add("/dev/hidraw3");   // the user listed their own pads: their call
        Assert.Null(Assert.Single(Source(own, new() { ["PROTON_ENABLE_HIDRAW"] = "0x1532/0x0401" }).List()).Notice);
    }

    [Fact]
    public void The_notice_reaches_the_page_and_is_translated_in_every_language()
    {
        var js = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("binds.js")!);
        Assert.Contains("p.notice", js);
        foreach (var loc in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.False(string.IsNullOrWhiteSpace(json["binds.pad_xbox_numbers_no_access"]), loc);
            Assert.False(string.IsNullOrWhiteSpace(json["binds.pad_xbox_numbers_sdl"]), loc);
            if (loc == "en") { Assert.Equal(LinuxHidraw.NoAccessNote, json["binds.pad_xbox_numbers_no_access"]); Assert.Equal(LinuxHidraw.SdlNote, json["binds.pad_xbox_numbers_sdl"]); }
        }
    }

    // ---- the real /sys and libc side (Linux only) ----

    [Fact]
    public void Sysfs_finds_the_hidraw_node_above_the_input_device_and_checks_access_with_the_kernel()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "exvs2-hidraw-" + Guid.NewGuid().ToString("N"));
        try
        {
            var hid = Path.Combine(root, "usb", "8-3", "8-3:1.0", "0003:1532:0401.0001");
            var input = Path.Combine(hid, "input", "input2");
            Directory.CreateDirectory(Path.Combine(input, "capabilities")); Directory.CreateDirectory(Path.Combine(input, "id"));
            Directory.CreateDirectory(Path.Combine(hid, "hidraw", "hidraw3"));
            File.WriteAllText(Path.Combine(input, "name"), "Razer Razer Panthera PS4\n");
            File.WriteAllText(Path.Combine(input, "id", "vendor"), "1532\n"); File.WriteAllText(Path.Combine(input, "id", "product"), "0401\n");
            File.WriteAllText(Path.Combine(input, "capabilities", "key"), "3fff000000000000 0 0 0 0\n");
            File.WriteAllText(Path.Combine(input, "capabilities", "abs"), "3003f\n");
            File.WriteAllText(Path.Combine(input, "capabilities", "rel"), "0\n");
            File.WriteAllText(Path.Combine(input, "properties"), "0\n");
            var cls = Path.Combine(root, "class", "input"); var dev = Path.Combine(root, "dev", "input");
            Directory.CreateDirectory(Path.Combine(cls, "event2")); Directory.CreateDirectory(dev);
            File.CreateSymbolicLink(Path.Combine(cls, "event2", "device"), input);
            using var sys = new SysfsEvdevSystem(cls, dev);
            var n = Assert.Single(sys.Nodes());
            Assert.Equal(Path.Combine(root, "dev", "hidraw3"), n.Hidraw);
            Assert.False(sys.HidrawOpenable(n));                                         // /dev/hidraw3 doesn't exist here
            Assert.Equal(new[] { new HidrawId(0x1532, 0x0401) }, LinuxHidraw.PlanFor(sys).Blocked);
            File.WriteAllText(n.Hidraw!, "");                                            // now it exists and this user owns it
            Assert.True(sys.HidrawOpenable(n));
            Assert.Equal(new[] { new HidrawId(0x1532, 0x0401) }, LinuxHidraw.PlanFor(sys).Enable);
            if (Environment.UserName != "root")
            {
                File.SetUnixFileMode(n.Hidraw!, UnixFileMode.UserRead);                  // read only: Proton needs write too
                Assert.False(sys.HidrawOpenable(n));
            }
            using var inFlatpak = new SysfsEvdevSystem(cls, dev) { AssumeOpenable = true };
            Assert.Null(inFlatpak.HidrawOpenable(n));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void The_game_numbers_in_the_docs_match_the_code()
    {
        var docs = File.ReadAllText(FindUp("exvs2-card-server/docs/INPUT-BINDS.md"));
        Assert.Contains("PROTON_ENABLE_HIDRAW", docs);
        Assert.Contains("0x1532/0x0401", docs);
    }

    static string FindUp(string rel)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, rel))) return Path.Combine(d.FullName, rel);
        throw new FileNotFoundException(rel);
    }
}
