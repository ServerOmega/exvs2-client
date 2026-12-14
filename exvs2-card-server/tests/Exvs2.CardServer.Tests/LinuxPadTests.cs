using System.Diagnostics;
using Exvs2.CardServer.Local.Input;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Linux pads (2026-12-13): the evdev reader's filtering, numbering and state, with made-up kernel bitmaps (no real device
/// is needed), plus the Firefox-on-Linux button layout in binds.js.</summary>
public class LinuxPadTests
{
    // /proc/bus/input/devices of a Razer Panthera in PS4 mode (Vendor 1532, Product 0401), as a Linux PC prints it.
    const string PantheraKey = "3fff000000000000 0 0 0 0";
    const string PantheraAbs = "3003f";

    static EvdevNode Node(string node, string name, int vid, int pid, string key, string abs, bool rel = false, int[]? props = null, string? product = null) =>
        new(node, name, vid, pid, EvdevLogic.ParseBits(key), EvdevLogic.ParseBits(abs), rel, props?.ToHashSet() ?? new HashSet<int>(), product);

    static EvdevNode Panthera(string node = "/dev/input/event2") => Node(node, "Razer Razer Panthera PS4", 0x1532, 0x0401, PantheraKey, PantheraAbs);

    // An Xbox 360 style pad on the kernel's xpad driver: BTN_A/B/X/Y, TL, TR, SELECT, START, MODE, THUMBL, THUMBR; sticks, triggers, hat.
    static EvdevNode Xbox(string node = "/dev/input/event5") => Node(node, "Microsoft X-Box 360 pad", 0x045e, 0x028e, KeyBits(0x130, 0x131, 0x133, 0x134, 0x136, 0x137, 0x13a, 0x13b, 0x13c, 0x13d, 0x13e), AbsBits(0, 1, 2, 3, 4, 5, 0x10, 0x11));
    // A DualShock 4 on the kernel's hid-playstation driver (Cross = SOUTH, Circle = EAST, Triangle = NORTH, Square = WEST).
    static EvdevNode Ds4(string node = "/dev/input/event7") => Node(node, "Sony Interactive Entertainment Wireless Controller", 0x054c, 0x09cc, KeyBits(0x130, 0x131, 0x133, 0x134, 0x136, 0x137, 0x138, 0x139, 0x13a, 0x13b, 0x13c, 0x13d, 0x13e), AbsBits(0, 1, 2, 3, 4, 5, 0x10, 0x11));

    static string Words(IEnumerable<int> bits, int words)
    {
        var w = new ulong[words];
        foreach (var b in bits) w[b / 64] |= 1UL << (b % 64);
        return string.Join(" ", w.Reverse().Select(x => x.ToString("x")));
    }
    static string KeyBits(params int[] k) => Words(k, 12);
    static string AbsBits(params int[] a) => Words(a, 1);

    static EvdevSnapshot Snap(int[] down, params (int Code, int Value, int Min, int Max)[] abs) =>
        new(down.ToHashSet(), abs.ToDictionary(a => a.Code, a => new EvdevAbs(a.Value, a.Min, a.Max)));

    // ---- the kernel's bitmaps ----

    [Fact]
    public void Capability_bitmaps_parse_like_the_kernel_prints_them()
    {
        var keys = EvdevLogic.ParseBits(PantheraKey);
        Assert.Equal(Enumerable.Range(0x130, 14), keys.OrderBy(k => k));          // 14 buttons: 0x130 .. 0x13d
        var abs = EvdevLogic.ParseBits(PantheraAbs);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 0x10, 0x11 }, abs.OrderBy(a => a));  // X Y Z Rx Ry Rz and the hat
        Assert.Empty(EvdevLogic.ParseBits(""));
        Assert.Empty(EvdevLogic.ParseBits("0 0 0"));
        Assert.Equal(new[] { 1, 33 }, EvdevLogic.ParseBits("2 2", 32).OrderBy(x => x));   // a 32-bit machine prints 32-bit words
        Assert.Equal(new[] { 0 }, EvdevLogic.ParseBits("zz 1"));                  // an unreadable word is skipped
    }

    // ---- which nodes are pads ----

    [Fact]
    public void The_Razer_Panthera_is_a_pad_and_other_input_devices_are_not()
    {
        Assert.True(EvdevLogic.IsPad(Panthera()));
        Assert.True(EvdevLogic.IsPad(Xbox()));
        Assert.True(EvdevLogic.IsPad(Ds4()));

        var keyboard = Node("/dev/input/event3", "AT Translated Set 2 keyboard", 1, 1, KeyBits(Enumerable.Range(1, 120).ToArray()), "0");
        var mouse = Node("/dev/input/event4", "Logitech USB Mouse", 0x046d, 0xc077, KeyBits(0x110, 0x111, 0x112), "0", rel: true);
        var touchpad = Node("/dev/input/event6", "SYNA8004:00 06CB:CD8B Touchpad", 0x6cb, 0xcd8b, KeyBits(0x110, 0x145, 0x14a, 0x14d), AbsBits(0, 1, 0x2f, 0x35), props: new[] { 0, 2 });
        var power = Node("/dev/input/event0", "Power Button", 0, 1, KeyBits(0x74), "0");
        var jack = Node("/dev/input/event8", "HDA Intel PCH Headphone", 0, 0, KeyBits(), "0");
        var tablet = Node("/dev/input/event9", "Wacom Intuos", 0x56a, 0x374, KeyBits(0x110, 0x140, 0x14a, 0x131), AbsBits(0, 1, 0x18));
        var ds4Touch = Node("/dev/input/event10", "Sony Interactive Entertainment Wireless Controller Touchpad", 0x054c, 0x09cc, KeyBits(0x110, 0x145, 0x14a), AbsBits(0x2f, 0x35, 0x36), props: new[] { 0, 2 });
        var ds4Motion = Node("/dev/input/event11", "Sony Interactive Entertainment Wireless Controller Motion Sensors", 0x054c, 0x09cc, KeyBits(), AbsBits(0, 1, 2, 3, 4, 5), props: new[] { 6 });
        var hatOnly = Node("/dev/input/event12", "Fight Stick", 0x0f0d, 0x0087, KeyBits(0x120, 0x121, 0x122, 0x123), AbsBits(0x10, 0x11));
        var noAxes = Node("/dev/input/event13", "Some remote", 1, 2, KeyBits(0x130, 0x131), "0");
        var fakeKeyboardWithPadCodes = Node("/dev/input/event14", "USB keyboard", 3, 4, KeyBits(Enumerable.Range(1, 90).Concat(new[] { 0x130 }).ToArray()), AbsBits(0, 1));
        foreach (var n in new[] { keyboard, mouse, touchpad, power, jack, tablet, ds4Touch, ds4Motion, noAxes, fakeKeyboardWithPadCodes })
            Assert.False(EvdevLogic.IsPad(n), n.Name);
        Assert.True(EvdevLogic.IsPad(hatOnly));                                    // a stick that only reports a hat is still a stick
    }

    // ---- numbering ----

    [Fact]
    public void Button_numbers_follow_the_key_codes_in_order_as_Wine_and_Proton_number_a_DirectInput_pad()
    {
        var n = Panthera();
        var codes = EvdevLogic.ButtonCodes(n.Keys);
        Assert.Equal(EvdevLayout.DirectInput, EvdevLogic.LayoutOf(n));
        Assert.Equal(14, codes.Count);
        Assert.Equal(14, EvdevLogic.ButtonCount(EvdevLayout.DirectInput, codes));
        // PS4 order from HID button 1: Square 1, Cross 2, Circle 3, Triangle 4, L1 5, R1 6, L2 7, R2 8, Share 9, Options 10, L3 11, R3 12, PS 13, Touchpad 14.
        Assert.Equal(new[] { 1 }, EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x130 }));      // Square
        Assert.Equal(new[] { 3 }, EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x132 }));      // Circle (BTN_C, browser button 17 in Firefox)
        Assert.Equal(new[] { 6 }, EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x135 }));      // R1 (BTN_Z, browser button 18 in Firefox)
        Assert.Equal(new[] { 14 }, EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x13d }));
        Assert.Equal(new[] { 2, 4, 9 }, EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x138, 0x133, 0x131 }));   // sorted, not in press order
        Assert.Empty(EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x13f, 0x100, 30 }));        // codes the pad doesn't have, and plain keys
    }

    [Fact]
    public void A_pad_with_gaps_in_its_codes_still_counts_only_the_buttons_it_has()
    {
        // 0x120.. joystick buttons plus two "trigger happy" extras: the extras come after, as Windows lists them.
        var n = Node("/dev/input/event1", "Arcade Panel", 1, 2, KeyBits(0x120, 0x121, 0x123, 0x2c0, 0x2c3, 0x14a, 0x160), AbsBits(0, 1));
        var codes = EvdevLogic.ButtonCodes(n.Keys);
        Assert.Equal(new[] { 0x120, 0x121, 0x123, 0x2c0, 0x2c3 }, codes);          // the touch and OK codes are not buttons
        Assert.Equal(new[] { 3, 5 }, EvdevLogic.Numbers(EvdevLayout.DirectInput, codes, new[] { 0x123, 0x2c3 }));
    }

    [Fact]
    public void Xbox_style_pads_use_the_XInput_numbers_and_PlayStation_pads_the_PS4_order()
    {
        var x = Xbox();
        Assert.Equal(EvdevLayout.XInput, EvdevLogic.LayoutOf(x));
        var xc = EvdevLogic.ButtonCodes(x.Keys);
        Assert.Equal(10, EvdevLogic.ButtonCount(EvdevLayout.XInput, xc));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, EvdevLogic.Numbers(EvdevLayout.XInput, xc, new[] { 0x130, 0x131, 0x133, 0x134, 0x136, 0x137, 0x13a, 0x13b, 0x13d, 0x13e }));
        Assert.Empty(EvdevLogic.Numbers(EvdevLayout.XInput, xc, new[] { 0x13c }));   // the Guide button isn't given to games

        var d = Ds4();
        Assert.Equal(EvdevLayout.PlayStation, EvdevLogic.LayoutOf(d));
        var dc = EvdevLogic.ButtonCodes(d.Keys);
        // Square (WEST) 1, Cross (SOUTH) 2, Circle (EAST) 3, Triangle (NORTH) 4, L1 5, R1 6, L2 7, R2 8, Share 9, Options 10, L3 11, R3 12, PS 13
        Assert.Equal(new[] { 1, 2, 3, 4 }, EvdevLogic.Numbers(EvdevLayout.PlayStation, dc, new[] { 0x134, 0x130, 0x131, 0x133 }));
        Assert.Equal(new[] { 13 }, EvdevLogic.Numbers(EvdevLayout.PlayStation, dc, new[] { 0x13c }));
        Assert.Equal(13, EvdevLogic.ButtonCount(EvdevLayout.PlayStation, dc));
        // The same codes with HID buttons 3 and 6 present is a generic stick, not a mapped gamepad, even from Sony's vendor id.
        Assert.Equal(EvdevLayout.DirectInput, EvdevLogic.LayoutOf(Node("/dev/input/event2", "Sony-like stick", 0x054c, 1, PantheraKey, PantheraAbs)));
    }

    [Fact]
    public void Names_drop_the_doubled_maker_Linux_adds()
    {
        Assert.Equal("Razer Panthera PS4", EvdevLogic.FriendlyName(Panthera()));
        Assert.Equal("Razer Panthera PS4", EvdevLogic.FriendlyName(Node("/dev/input/event2", "Razer Razer Panthera PS4", 1, 2, PantheraKey, PantheraAbs, product: "Razer Panthera PS4")));   // the USB product wins
        Assert.Equal("Xbox Controller", EvdevLogic.FriendlyName(Node("/dev/input/event2", "Microsoft Xbox Controller", 1, 2, "0", "0", product: "Xbox Controller")));
        Assert.Equal("Microsoft X-Box 360 pad", EvdevLogic.FriendlyName(Xbox()));
        Assert.Equal("Game controller", EvdevLogic.FriendlyName(Node("/dev/input/event2", "", 1, 2, "0", "0")));
    }

    // ---- live state ----

    [Fact]
    public void A_snapshot_becomes_the_pressed_buttons_axes_and_D_pad()
    {
        var n = Panthera();
        var codes = EvdevLogic.ButtonCodes(n.Keys);
        var st = EvdevLogic.ToState("d0", n, EvdevLayout.DirectInput, codes,
            Snap(new[] { 0x132, 0x135 }, (0, 255, 0, 255), (1, 0, 0, 255), (2, 128, 0, 255), (0x10, 1, -1, 1), (0x11, -1, -1, 1)));
        Assert.Equal("d0", st.Key);
        Assert.Equal(new[] { 3, 6 }, st.Pressed);
        Assert.Equal("Up-Right", st.Dpad);
        Assert.Equal(1.0, st.Axes["X"]);
        Assert.Equal(-1.0, st.Axes["Y"]);
        Assert.InRange(st.Axes["Z"], 0.0, 0.01);
        Assert.False(st.Axes.ContainsKey("Axis 16"));                              // the hat is the D-pad, not an axis
        var idle = EvdevLogic.ToState("d0", n, EvdevLayout.DirectInput, codes, Snap(Array.Empty<int>(), (0x10, 0, -1, 1), (0x11, 0, -1, 1)));
        Assert.Empty(idle.Pressed); Assert.Equal("", idle.Dpad);
    }

    [Fact]
    public void Xbox_style_pads_report_up_positive_sticks_and_zero_to_one_triggers()
    {
        var x = Xbox();
        var st = EvdevLogic.ToState("x0", x, EvdevLayout.XInput, EvdevLogic.ButtonCodes(x.Keys),
            Snap(new[] { 0x130 }, (0, 32767, -32768, 32767), (1, -32768, -32768, 32767), (2, 255, 0, 255), (5, 0, 0, 255), (0x10, -1, -1, 1), (0x11, 0, -1, 1)));
        Assert.Equal(new[] { 1 }, st.Pressed);
        Assert.Equal(1.0, st.Axes["Left stick X"]);
        Assert.Equal(1.0, st.Axes["Left stick Y"]);                                // pushed up
        Assert.Equal(1.0, st.Axes["Left trigger"]);
        Assert.Equal(0.0, st.Axes["Right trigger"]);
        Assert.Equal("Left", st.Dpad);
    }

    // ---- the pad source ----

    sealed class FakeEvdev : IEvdevSystem
    {
        public bool Present { get; set; } = true;
        public List<EvdevNode> All { get; } = new();
        public HashSet<string> Denied { get; } = new();
        public Dictionary<string, EvdevSnapshot> Snaps { get; } = new();
        public int Reads;
        public IReadOnlyList<EvdevNode> Nodes() => All.ToList();
        public EvdevSnapshot? Read(EvdevNode n)
        {
            Reads++;
            return Denied.Contains(n.Node) ? null : Snaps.GetValueOrDefault(n.Node) ?? Snap(Array.Empty<int>());
        }
    }

    [Fact]
    public void The_source_lists_only_readable_pads_numbered_by_event_number_and_says_when_one_is_off_limits()
    {
        var f = new FakeEvdev();
        f.All.Add(Node("/dev/input/event3", "AT keyboard", 1, 1, KeyBits(Enumerable.Range(1, 100).ToArray()), "0"));
        f.All.Add(Node("/dev/input/event12", "Fight Stick", 0x0f0d, 0x0087, KeyBits(0x120, 0x121), AbsBits(0x10, 0x11)));
        f.All.Add(Panthera("/dev/input/event2"));
        f.All.Add(Xbox("/dev/input/event5"));
        var src = new LinuxPadSource(f);
        Assert.True(src.Available);
        var pads = src.List();
        Assert.Equal(new[] { "d0", "x0", "d1" }, pads.Select(p => p.Key).ToArray());                 // event2, event5 (Xbox slot 0), event12
        var p0 = pads[0];
        Assert.Equal("Razer Panthera PS4", p0.Name);
        Assert.Equal("Razer Razer Panthera PS4", p0.RawName);
        Assert.Equal(("", "0", "Razer Panthera PS4"), PadLogic.Assign(p0));
        Assert.Equal("1532-0401", p0.VidPid);
        Assert.Equal(14, p0.Buttons); Assert.Equal(6, p0.Axes); Assert.True(p0.HasPov);
        Assert.Equal("directinput", p0.Api); Assert.Equal(0, p0.DiId);
        Assert.Equal("xinput", pads[1].Api); Assert.Equal(0, pads[1].XSlot);
        Assert.Equal(("xinput-native", "0", "Microsoft X-Box 360 pad"), PadLogic.Assign(pads[1]));
        Assert.Null(src.Note);

        f.Denied.Add("/dev/input/event12");
        Assert.Equal(new[] { "d0", "x0" }, src.List().Select(p => p.Key).ToArray());
        Assert.Contains("isn't letting the Client read a controller", src.Note);
        f.Denied.Add("/dev/input/event2"); f.Denied.Add("/dev/input/event5");
        Assert.Empty(src.List());
        Assert.Empty(src.States());
        Assert.NotNull(src.Note);
    }

    [Fact]
    public void The_source_reads_live_buttons_and_the_hotplug_probe_never_opens_a_device()
    {
        var f = new FakeEvdev();
        f.All.Add(Panthera());
        f.Snaps["/dev/input/event2"] = Snap(new[] { 0x135 }, (0x10, 0, -1, 1), (0x11, 0, -1, 1));
        var src = new LinuxPadSource(f);
        var before = f.Reads;
        var probe = src.Probe();
        Assert.Equal(before, f.Reads);                                             // /sys only: cheap enough to run every second
        Assert.Equal("/dev/input/event2=Razer Razer Panthera PS4", probe);
        var old = LinuxPadSource.StateFor; LinuxPadSource.StateFor = TimeSpan.Zero;
        try
        {
            var st = Assert.Single(src.States());
            Assert.Equal("d0", st.Key); Assert.Equal(new[] { 6 }, st.Pressed);        // R1
            f.Snaps["/dev/input/event2"] = Snap(new[] { 0x132 }, (0x10, 0, -1, 1), (0x11, 0, -1, 1));
            var next = src.States();
            var hit = PadLogic.FirstNewPress(new[] { new PadState("d0", Array.Empty<int>(), st.Axes, "") }, next);   // what Bind capture does
            Assert.Equal("d0", hit!.Value.Key); Assert.Equal(3, hit.Value.Button);
        }
        finally { LinuxPadSource.StateFor = old; }
        f.All.Add(Ds4());
        Assert.NotEqual(probe, src.Probe());                                       // a new pad changes the probe, so the page reloads its list
    }

    [Fact]
    public void Two_identical_pads_are_numbered_and_a_missing_input_directory_means_no_pads()
    {
        var f = new FakeEvdev();
        f.All.Add(Panthera("/dev/input/event2")); f.All.Add(Panthera("/dev/input/event9"));
        var l = new LinuxPadSource(f).List();
        Assert.Equal(new[] { "Razer Panthera PS4 (1)", "Razer Panthera PS4 (2)" }, l.Select(p => p.Label).ToArray());
        f.Present = false;
        var none = new LinuxPadSource(f);
        Assert.False(none.Available);
        Assert.Empty(none.List()); Assert.Empty(none.States()); Assert.Equal("", none.Probe());
    }

    // ---- the real /sys and libc side (Linux only) ----

    [Fact]
    public void The_kernel_ioctl_numbers_match_linux_input_h()
    {
        Assert.Equal((nuint)0x80604518, SysfsEvdevSystem.Ioc(2, 0x18, 96));        // EVIOCGKEY(96)
        Assert.Equal((nuint)0x80184540, SysfsEvdevSystem.Ioc(2, 0x40, 24));        // EVIOCGABS(ABS_X)
        Assert.Equal((nuint)0x80184551, SysfsEvdevSystem.Ioc(2, 0x40 + 0x11, 24)); // EVIOCGABS(ABS_HAT0Y)
    }

    [Fact]
    public void Sysfs_listing_reads_a_Panthera_like_the_kernel_describes_it()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "exvs2-evdev-" + Guid.NewGuid().ToString("N"));
        try
        {
            var usb = Path.Combine(root, "usb", "8-3");
            var input = Path.Combine(usb, "8-3:1.0", "0003:1532:0401.0001", "input", "input2");
            Directory.CreateDirectory(Path.Combine(input, "capabilities")); Directory.CreateDirectory(Path.Combine(input, "id"));
            File.WriteAllText(Path.Combine(usb, "idVendor"), "1532\n"); File.WriteAllText(Path.Combine(usb, "product"), "Razer Panthera PS4\n");
            File.WriteAllText(Path.Combine(input, "name"), "Razer Razer Panthera PS4\n");
            File.WriteAllText(Path.Combine(input, "id", "vendor"), "1532\n"); File.WriteAllText(Path.Combine(input, "id", "product"), "0401\n");
            File.WriteAllText(Path.Combine(input, "capabilities", "key"), PantheraKey + "\n");
            File.WriteAllText(Path.Combine(input, "capabilities", "abs"), PantheraAbs + "\n");
            File.WriteAllText(Path.Combine(input, "capabilities", "rel"), "0\n");
            File.WriteAllText(Path.Combine(input, "properties"), "0\n");
            var cls = Path.Combine(root, "class", "input"); var dev = Path.Combine(root, "dev");
            Directory.CreateDirectory(Path.Combine(cls, "event2")); Directory.CreateDirectory(Path.Combine(cls, "js0")); Directory.CreateDirectory(Path.Combine(cls, "input2")); Directory.CreateDirectory(dev);
            File.CreateSymbolicLink(Path.Combine(cls, "event2", "device"), input);          // like /sys: the node's device is a link up into the USB tree
            using var sys = new SysfsEvdevSystem(cls, dev);
            Assert.True(sys.Present);
            var n = Assert.Single(sys.Nodes());                                           // js0 and input2 are not event nodes
            Assert.Equal(Path.Combine(dev, "event2"), n.Node);
            Assert.Equal(0x1532, n.Vid); Assert.Equal(0x0401, n.Pid);
            Assert.Equal("Razer Razer Panthera PS4", n.Name);
            Assert.Equal("Razer Panthera PS4", n.Product);
            Assert.Equal(14, n.Keys.Count); Assert.Contains(0x132, n.Keys); Assert.False(n.HasRel);
            Assert.True(EvdevLogic.IsPad(n));
            Assert.Null(sys.Read(n));                                                      // no such /dev node here: unreadable, not a crash
            var src = new LinuxPadSource(sys);
            Assert.Empty(src.List());
            Assert.NotNull(src.Note);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void Reading_a_node_that_is_not_an_input_device_fails_cleanly_and_libc_is_found()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.True(SysfsEvdevSystem.NativeAvailable());                               // open / ioctl resolve in this libc
        using var sys = new SysfsEvdevSystem();
        Assert.Null(sys.Read(Node("/dev/null", "not a pad", 0, 0, PantheraKey, PantheraAbs)));   // opens, but the input ioctl is refused
        Assert.Null(sys.Read(Node("/dev/input/does-not-exist", "gone", 0, 0, PantheraKey, PantheraAbs)));
    }

    // ---- binds.js: the Firefox-on-Linux layout ----

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    const string Harness = """
        const fs = require("fs"), vm = require("vm");
        const src = fs.readFileSync(process.argv[2], "utf8");
        const a = src.indexOf("// BEGIN pad numbering"), b = src.indexOf("// END pad numbering");
        if (a < 0 || b < a) { console.log("no block"); process.exit(0); }
        const ctx = {};
        vm.runInNewContext(src.slice(a, b) + "\nthis.out = { schemeFor, gameButton, SCHEME };", ctx);
        const { schemeFor, gameButton } = ctx.out;
        const pad = (id, mapping, n) => ({ id, mapping, buttons: Array.from({ length: n }, () => ({ pressed: false })), axes: [0, 0, 0, 0] });
        const show = (p, i, pick) => { const g = gameButton(p, i, schemeFor(p, pick)); return g.n ? "#" + g.n : "x"; };
        const out = [];
        const ff = pad("1532-0401-Razer Razer Panthera PS4", "standard", 19);   // Firefox on Linux: 17 standard slots, then BTN_C and BTN_Z
        out.push("ffscheme=" + schemeFor(ff, "auto"));
        out.push("ff=" + [0, 1, 2, 3, 4, 5, 7, 8, 9, 10, 16, 17, 18].map(i => i + ":" + show(ff, i)).join(","));
        out.push("ffdpad=" + [12, 13, 14, 15].map(i => show(ff, i)).join(","));
        out.push("ffnone=" + [11, 19, 20].map(i => show(ff, i)).join(","));
        const ds = pad("Wireless Controller (STANDARD GAMEPAD Vendor: 054c Product: 09cc)", "standard", 17);   // Chromium
        out.push("chrome=" + [0, 1, 2, 3, 16].map(i => i + ":" + show(ds, i)).join(","));
        const ds18 = pad("Wireless Controller (STANDARD GAMEPAD Vendor: 054c Product: 09cc)", "standard", 18);   // Chromium DualShock 4 with its touchpad
        out.push("chrome18=" + show(ds18, 17));
        const ffds = pad("054c-09cc-Wireless Controller", "standard", 18);
        out.push("ff18=" + [0, 17].map(i => i + ":" + show(ffds, i)).join(","));
        const wk = pad("Razer Panthera PS4", "standard", 17);   // WebKitGTK: 17 buttons
        out.push("webkit=" + [0, 2, 16].map(i => i + ":" + show(wk, i)).join(","));
        const raw = pad("1532-0401-Razer Panthera PS4", "", 14);
        out.push("raw=" + [0, 13].map(i => i + ":" + show(raw, i)).join(","));
        out.push("xbox=" + show(pad("Xbox 360 Controller (XInput STANDARD GAMEPAD)", "standard", 17), 0));
        out.push("picked-raw=" + show(ff, 18, "raw") + show(ff, 0, "raw"));
        console.log(out.join("\n"));
        """;

    [Fact]
    public void Firefox_on_Linux_numbers_a_19_button_Panthera_by_key_code_and_other_layouts_are_unchanged()
    {
        var node = FindNode();
        if (node is null) return;   // no Node here: the source checks below still run
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-padjs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), Harness);
            File.WriteAllBytes(Path.Combine(dir, "s.js"), Exvs2.CardServer.Web.ClientWeb.Asset("binds.js")!);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "s.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            Assert.Equal(new[]
            {
                "ffscheme=ps",
                // Firefox lays the pad out by key code: 0 Square, 1 Cross, 2 L1 (BTN_WEST), 3 Triangle, 4 L2, 5 R2, 7 Options, 8 L3, 9 R3, 10 Touchpad, 16 PS, 17 Circle (BTN_C), 18 R1 (BTN_Z)
                "ff=0:#1,1:#2,2:#5,3:#4,4:#7,5:#8,7:#10,8:#11,9:#12,10:#14,16:#13,17:#3,18:#6",
                "ffdpad=x,x,x,x",
                "ffnone=x,x,x",
                "chrome=0:#2,1:#3,2:#1,3:#4,16:#13",   // Chromium's PS4 table is untouched: 0 Cross, 1 Circle, 2 Square
                "chrome18=#14",                         // and its 18th button is still the touchpad
                "ff18=0:#2,17:#14",                     // 18 buttons is not the 19-button layout
                "webkit=0:#2,2:#1,16:#13",
                "raw=0:#1,13:#14",
                "xbox=#1",
                "picked-raw=#19#1",
            }, o.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Bind_takes_a_bindable_button_even_when_an_unbindable_one_is_pressed_with_it()
    {
        var js = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("binds.js")!);
        Assert.Contains("const fresh = p.buttons.map((b, k) => b.pressed && !before[k] ? k : -1).filter(k => k >= 0);", js);
        Assert.Contains("const ok = tries.find(g => g.n);", js);
        Assert.Contains("if (ok) { finishCapture(String(ok.n)); break; }", js);
        Assert.Contains("capture.base[p.index] = p.buttons.map(b => b.pressed);", js);   // a refused press is remembered, so a held one never blocks the next
        Assert.Contains("srv.note", js);                                                  // the page says why a pad can't be read
    }

    [Fact]
    public void The_permission_note_is_translated_in_every_language()
    {
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.False(string.IsNullOrWhiteSpace(json["server.linux_isn_t_letting_the"]), loc);
        }
        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("i18n.en.json")!))!;
        var f = new FakeEvdev(); f.All.Add(Panthera()); f.Denied.Add("/dev/input/event2");
        var src = new LinuxPadSource(f);
        src.List();
        Assert.Equal(src.Note, en["server.linux_isn_t_letting_the"]);
    }
}
