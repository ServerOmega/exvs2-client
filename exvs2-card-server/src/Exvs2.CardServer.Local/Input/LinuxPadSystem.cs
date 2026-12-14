using System.Globalization;
using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.Input;

/// <summary>One Linux input event node (/dev/input/eventN) with what the kernel says it can do. Nothing here is a secret:
/// the node path stays inside this program, the page only ever sees the pad's name and button numbers. <c>Hidraw</c> is the pad's
/// /dev/hidrawN device when it has one.</summary>
public sealed record EvdevNode(string Node, string Name, int Vid, int Pid, IReadOnlySet<int> Keys, IReadOnlySet<int> Abs,
    bool HasRel = false, IReadOnlySet<int>? Props = null, string? Product = null, string? Hidraw = null);

/// <summary>One absolute axis as the kernel reports it right now.</summary>
public sealed record EvdevAbs(int Value, int Min, int Max);

/// <summary>Which keys are down and where each absolute axis is, read from one event node.</summary>
public sealed record EvdevSnapshot(IReadOnlySet<int> Down, IReadOnlyDictionary<int, EvdevAbs> Abs);

/// <summary>What the Linux pad reader needs from the OS, so the numbering and filtering can be tested with made-up devices.</summary>
public interface IEvdevSystem
{
    /// <summary>True when this PC has an input device directory at all.</summary>
    bool Present { get; }
    /// <summary>Every event node, pads or not (listing needs no permission: it reads /sys).</summary>
    IReadOnlyList<EvdevNode> Nodes();
    /// <summary>The current state of a node, or null when it can't be read (no permission, or it was unplugged).</summary>
    EvdevSnapshot? Read(EvdevNode node);
    /// <summary>[2026-12-13] Whether this user can read and write the pad's /dev/hidraw device (what Proton needs to give the game the
    /// raw pad). Null = this system can't tell, which counts as yes.</summary>
    bool? HidrawOpenable(EvdevNode node) => null;
}

/// <summary>How a Linux pad's buttons are numbered for the game.</summary>
public enum EvdevLayout
{
    /// <summary>Every button the kernel lists, lowest key code first, counted from 1. This is how Windows (and Wine / Proton) number a
    /// DirectInput pad, because the kernel gives HID button N the code BTN_SOUTH + N - 1 (a Razer Panthera: Square 1, Cross 2, Circle 3 ...).</summary>
    DirectInput,
    /// <summary>An Xbox-style pad: the game reads it through XInput (1 A, 2 B, 3 X, 4 Y, 5 LB, 6 RB, 7 Back, 8 Start, 9 LS, 10 RS).</summary>
    XInput,
    /// <summary>A PlayStation 4 / 5 pad on the kernel's own driver, which gives Cross, Circle, Triangle and Square their
    /// gamepad codes; the game numbers them in the PS4 order (Square 1, Cross 2, Circle 3, Triangle 4, L1 5 ...).</summary>
    PlayStation,
    /// <summary>[2026-12-13] A PS4-shaped stick that Wine's SDL layer takes (the game can't open its raw device): the game then gets the
    /// buttons in Xbox order, Cross 1, Circle 2, Square 3, Triangle 4, L1 5, R1 6, Share 7, Options 8, L3 9, R3 10. L2 and R2 become an
    /// analog axis and PS and Touchpad are dropped, so they have no number.</summary>
    XboxMapped,
}

/// <summary>Pure rules for Linux pads (tested on any OS): which input nodes are pads, how their buttons are numbered and how a
/// kernel snapshot becomes a <see cref="PadState"/>.</summary>
public static class EvdevLogic
{
    // linux/input-event-codes.h
    public const int BtnMisc = 0x100, BtnC = 0x132, BtnZ = 0x135, BtnSouth = 0x130, BtnEast = 0x131, BtnNorth = 0x133, BtnWest = 0x134,
        BtnTl = 0x136, BtnTr = 0x137, BtnTl2 = 0x138, BtnTr2 = 0x139, BtnSelect = 0x13a, BtnStart = 0x13b, BtnMode = 0x13c,
        BtnThumbL = 0x13d, BtnThumbR = 0x13e, BtnJoystick = 0x120, BtnGamepadEnd = 0x13f;
    public const int AbsX = 0, AbsY = 1, AbsZ = 2, AbsRx = 3, AbsRy = 4, AbsRz = 5, AbsHat0X = 0x10, AbsHat0Y = 0x11;
    public const int SonyVendor = 0x054c;

    /// <summary>Parses a kernel capability bitmap as /sys and /proc print it: space-separated hex words, highest word first, each
    /// word as wide as a C long on that machine ("3fff000000000000 0 0 0 0" is keys 0x130-0x13d on a 64-bit machine).</summary>
    public static HashSet<int> ParseBits(string? text, int wordBits = 64)
    {
        var set = new HashSet<int>();
        var words = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var w = 0; w < words.Length; w++)
        {
            if (!ulong.TryParse(words[words.Length - 1 - w], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)) continue;
            for (var b = 0; b < wordBits && b < 64; b++) if ((v & (1UL << b)) != 0) set.Add(w * wordBits + b);
        }
        return set;
    }

    /// <summary>The key codes that count as game buttons: the generic and joystick / gamepad buttons (0x100-0x13f) and the extra
    /// "trigger happy" buttons (0x2c0-0x2ff), lowest first. Pen, touch and wheel codes (0x140-0x15f) are not buttons.</summary>
    public static List<int> ButtonCodes(IEnumerable<int> keys) =>
        keys.Where(k => (k >= BtnMisc && k <= BtnGamepadEnd) || (k >= 0x2c0 && k <= 0x2ff)).Distinct().OrderBy(k => k).ToList();

    /// <summary>True for a game pad or arcade stick: it has joystick / gamepad buttons and a stick or D-pad, and is not a mouse,
    /// keyboard, touchpad, pen tablet, motion sensor or other input device that happens to have a button code in that range.</summary>
    public static bool IsPad(EvdevNode n)
    {
        if (n.HasRel) return false;                                               // mice, trackballs, scroll wheels
        if (!n.Keys.Any(k => k >= BtnJoystick && k <= BtnGamepadEnd)) return false;   // no joystick or gamepad button at all
        if (n.Keys.Any(k => k == 0x140 || k == 0x145 || k == 0x14a || k == 0x14b)) return false;   // pen, finger and touch: touchpads and tablets
        if (n.Keys.Count(k => k > 0 && k < BtnMisc) >= 20) return false;          // a real keyboard (a pad has a handful of keys at most)
        if (n.Props is { } p && p.Any(x => x <= 6)) return false;                 // pointer, direct, button pad, pointing stick, accelerometer
        var stick = n.Abs.Contains(AbsX) && n.Abs.Contains(AbsY);
        var hat = n.Abs.Contains(AbsHat0X) && n.Abs.Contains(AbsHat0Y);
        return stick || hat;
    }

    /// <summary>The button numbering this pad gets.</summary>
    public static EvdevLayout LayoutOf(EvdevNode n)
    {
        var k = n.Keys;
        var face = k.Contains(BtnSouth) && k.Contains(BtnEast) && k.Contains(BtnNorth) && k.Contains(BtnWest) && k.Contains(BtnTl) && k.Contains(BtnTr);
        var generic = k.Contains(BtnC) || k.Contains(BtnZ);   // a pad that fills the codes in order (HID buttons 3 and 6), not a mapped gamepad
        if (face && !generic && n.Vid == SonyVendor) return EvdevLayout.PlayStation;
        if (face && !generic && !k.Contains(BtnTl2) && !k.Contains(BtnTr2) && k.Contains(BtnSelect) && k.Contains(BtnStart)
            && k.Contains(BtnThumbL) && k.Contains(BtnThumbR)) return EvdevLayout.XInput;
        return EvdevLayout.DirectInput;
    }

    private static readonly Dictionary<int, int> PlayStationNumbers = new()
    {
        [BtnWest] = 1, [BtnSouth] = 2, [BtnEast] = 3, [BtnNorth] = 4, [BtnTl] = 5, [BtnTr] = 6, [BtnTl2] = 7, [BtnTr2] = 8,
        [BtnSelect] = 9, [BtnStart] = 10, [BtnThumbL] = 11, [BtnThumbR] = 12, [BtnMode] = 13,
    };
    /// <summary>Raw DirectInput number of a PS4-shaped stick (Square 1, Cross 2, Circle 3 ...) → the Xbox number Wine's SDL layer gives it.</summary>
    private static readonly Dictionary<int, int> XboxFromRaw = new()
    {
        [2] = 1, [3] = 2, [1] = 3, [4] = 4, [5] = 5, [6] = 6, [9] = 7, [10] = 8, [11] = 9, [12] = 10,
    };
    private static readonly Dictionary<int, int> XInputNumbers = new()
    {
        [BtnSouth] = 1, [BtnEast] = 2, [BtnNorth] = 3, [BtnWest] = 4, [BtnTl] = 5, [BtnTr] = 6, [BtnSelect] = 7, [BtnStart] = 8, [BtnThumbL] = 9, [BtnThumbR] = 10,
    };

    /// <summary>The game's 1-based number for each key that is down, lowest first. The Xbox Guide button has no number.</summary>
    public static List<int> Numbers(EvdevLayout layout, IReadOnlyList<int> buttonCodes, IEnumerable<int> down)
    {
        var d = down.ToHashSet();
        var res = new List<int>();
        switch (layout)
        {
            case EvdevLayout.PlayStation:
                foreach (var c in buttonCodes) if (d.Contains(c) && PlayStationNumbers.TryGetValue(c, out var p)) res.Add(p);
                break;
            case EvdevLayout.XInput:
                foreach (var c in buttonCodes) if (d.Contains(c) && XInputNumbers.TryGetValue(c, out var x)) res.Add(x);
                break;
            case EvdevLayout.XboxMapped:
                for (var i = 0; i < buttonCodes.Count; i++) if (d.Contains(buttonCodes[i]) && XboxFromRaw.TryGetValue(i + 1, out var xb)) res.Add(xb);
                break;
            default:
                for (var i = 0; i < buttonCodes.Count; i++) if (d.Contains(buttonCodes[i])) res.Add(i + 1);
                break;
        }
        res.Sort();
        return res;
    }

    /// <summary>How many buttons the Controls page says this pad has.</summary>
    public static int ButtonCount(EvdevLayout layout, IReadOnlyList<int> buttonCodes) => layout switch
    {
        EvdevLayout.XInput => 10,
        EvdevLayout.XboxMapped => XboxFromRaw.Count,
        EvdevLayout.PlayStation => PlayStationNumbers.Keys.Count(buttonCodes.Contains),
        _ => buttonCodes.Count,
    };

    /// <summary>The product name people know: Linux joins the maker and the product ("Razer Razer Panthera PS4"), so when the
    /// first word is doubled one copy is dropped. A USB product string, when /sys has one, wins.</summary>
    public static string FriendlyName(EvdevNode n)
    {
        var p = (n.Product ?? "").Trim().TrimEnd('\0');
        if (p.Length > 0) return p;
        var name = (n.Name ?? "").Trim();
        var w = name.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (w.Length >= 2 && string.Equals(w[0], w[1], StringComparison.OrdinalIgnoreCase)) name = w.Length == 3 ? w[1] + " " + w[2] : w[1];
        return name.Length > 0 ? name : "Game controller";
    }

    private static string AxisName(EvdevLayout layout, int code) => layout == EvdevLayout.XInput
        ? code switch { AbsX => "Left stick X", AbsY => "Left stick Y", AbsRx => "Right stick X", AbsRy => "Right stick Y", AbsZ => "Left trigger", AbsRz => "Right trigger", _ => "Axis " + code }
        : code switch { AbsX => "X", AbsY => "Y", AbsZ => "Z", AbsRx => "Rx", AbsRy => "Ry", AbsRz => "Rz", _ => "Axis " + code };

    /// <summary>Axes (not the hat) a pad has, lowest code first.</summary>
    public static List<int> AxisCodes(EvdevNode n) => n.Abs.Where(a => a < AbsHat0X).OrderBy(a => a).ToList();

    /// <summary>A kernel snapshot as the Controls page's live state.</summary>
    public static PadState ToState(string key, EvdevNode n, EvdevLayout layout, IReadOnlyList<int> buttonCodes, EvdevSnapshot s)
    {
        var axes = new Dictionary<string, double>();
        foreach (var a in AxisCodes(n))
        {
            if (!s.Abs.TryGetValue(a, out var v)) continue;
            var r = layout == EvdevLayout.XInput && (a == AbsZ || a == AbsRz)
                ? Math.Round(Math.Clamp(v.Max <= v.Min ? 0 : (v.Value - (double)v.Min) / (v.Max - v.Min), 0, 1), 2)
                : PadLogic.Range((uint)Math.Max(0, v.Value - (long)v.Min), 0, (uint)Math.Max(0, v.Max - (long)v.Min));
            // XInput sticks are up-positive; the kernel reports up as the low end.
            if (layout == EvdevLayout.XInput && (a == AbsY || a == AbsRy)) r = -r;
            axes[AxisName(layout, a)] = r == 0 ? 0 : r;
        }
        int Hat(int code) => s.Abs.TryGetValue(code, out var v) ? Math.Sign(v.Value) : 0;
        var up = Hat(AbsHat0Y) < 0 || s.Down.Contains(0x220);
        var down = Hat(AbsHat0Y) > 0 || s.Down.Contains(0x221);
        var left = Hat(AbsHat0X) < 0 || s.Down.Contains(0x222);
        var right = Hat(AbsHat0X) > 0 || s.Down.Contains(0x223);
        return new PadState(key, Numbers(layout, buttonCodes, s.Down), axes, PadLogic.Dir(up, down, left, right));
    }
}

/// <summary>Game pads on Linux, read straight from the kernel's evdev nodes (/dev/input/event*), so the Controls page can show and
/// bind the same button numbers the game gets under Wine / Proton, in any browser. Listing reads /sys and needs no permission;
/// reading a pad needs permission on its /dev/input node (normally given to whoever is signed in at the PC). A pad Linux won't let
/// us read is left out of the list, and <see cref="Note"/> says so, so the page falls back to the browser's own pad test.</summary>
public sealed class LinuxPadSource : IPadSource
{
    private readonly IEvdevSystem _sys;
    private readonly Func<string, string?> _setting;
    public LinuxPadSource() : this(new SysfsEvdevSystem()) { }
    /// <param name="setting">[2026-12-13] Looks up a Proton variable the user set (PROTON_ENABLE_HIDRAW, PROTON_DISABLE_HIDRAW,
    /// PROTON_PREFER_SDL) in the Client's Linux settings; the process environment is checked after it. Null = environment only.</param>
    public LinuxPadSource(IEvdevSystem sys, Func<string, string?>? setting = null)
    {
        _sys = sys;
        _setting = setting ?? (_ => null);
    }

    private string? Setting(string name) => _setting(name) ?? Environment.GetEnvironmentVariable(name);

    public bool Available => _sys.Present;

    private sealed record Entry(string Key, EvdevNode Node, EvdevLayout Layout, List<int> Codes, PadDevice Pad, EvdevSnapshot Snap);

    private int _unreadable;
    public string? Note => _unreadable > 0 ? "Linux isn't letting the Client read a controller. Add your user to the \"input\" group, then sign out and back in, or use the browser test below." : null;

    private static int NodeNumber(string node)
    {
        var d = new string((node ?? "").Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
    }

    private List<Entry> Build()
    {
        var res = new List<Entry>();
        var unreadable = 0;
        int dInput = 0, xSlot = 0;
        // [2026-12-13] The same decision the launch makes (LinuxEnv.WithHidraw), so Controls numbers a stick the way the game gets it.
        var user = LinuxHidraw.ChoiceOf(Setting);
        var plan = LinuxHidraw.PlanFor(_sys);
        foreach (var n in _sys.Nodes().Where(EvdevLogic.IsPad).OrderBy(x => NodeNumber(x.Node)).ThenBy(x => x.Node, StringComparer.Ordinal))
        {
            if (_sys.Read(n) is not { } snap) { unreadable++; continue; }
            var layout = EvdevLogic.LayoutOf(n);
            var codes = EvdevLogic.ButtonCodes(n.Keys);
            string? notice = null;
            if (layout == EvdevLayout.DirectInput && LinuxHidraw.IsPs4Shaped(codes) && LinuxHidraw.Route(n, plan, user) is { Raw: false } way)
            { layout = EvdevLayout.XboxMapped; notice = way.Note; }
            var name = EvdevLogic.FriendlyName(n);
            var raw = string.Equals(name, n.Name, StringComparison.Ordinal) ? null : n.Name;
            var buttons = EvdevLogic.ButtonCount(layout, codes);
            var axes = EvdevLogic.AxisCodes(n).Count;
            var pov = n.Abs.Contains(EvdevLogic.AbsHat0X) || n.Keys.Contains(0x220);
            PadDevice pad; string key;
            if (layout == EvdevLayout.XInput && xSlot < 4)
            {
                key = "x" + xSlot;
                pad = new PadDevice(key, name, "xinput", xSlot, buttons, axes, true, raw, XInputSlot: xSlot, Vid: n.Vid, Pid: n.Pid);
                xSlot++;
            }
            else
            {
                key = "d" + dInput;
                pad = new PadDevice(key, name, "directinput", dInput, buttons, axes, pov, raw, DirectInputId: dInput, Vid: n.Vid, Pid: n.Pid, Notice: notice);
                dInput++;
            }
            res.Add(new Entry(key, n, layout, codes, pad, snap));
        }
        _unreadable = unreadable;
        return res;
    }

    public IReadOnlyList<PadDevice> List()
    {
        if (!Available) return Array.Empty<PadDevice>();
        try { return PadLogic.WithTwins(Build().Select(e => e.Pad).ToList(), Array.Empty<RawPadInfo>()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<PadDevice>(); }
    }

    /// <summary>The pads' names and where they are, from /sys only (no device is opened), so a hotplug check is cheap.</summary>
    public string Probe()
    {
        if (!Available) return "";
        try { return string.Join(",", _sys.Nodes().Where(EvdevLogic.IsPad).OrderBy(x => NodeNumber(x.Node)).Select(x => x.Node + "=" + x.Name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    // The live view, a Bind capture (about 33 a second) and the hotplug check can all ask at once: one read at a time, and a
    // read newer than StateFor is shared (same as the Windows source).
    private readonly object _gate = new();
    private IReadOnlyList<PadState> _st = Array.Empty<PadState>();
    private long _stAt;
    private bool _stHave;
    public static TimeSpan StateFor { get; set; } = TimeSpan.FromMilliseconds(25);

    public IReadOnlyList<PadState> States()
    {
        if (!Available) return Array.Empty<PadState>();
        lock (_gate)
        {
            if (_stHave && System.Diagnostics.Stopwatch.GetElapsedTime(_stAt) < StateFor) return _st;
            var l = new List<PadState>();
            try
            {
                foreach (var e in Build()) l.Add(EvdevLogic.ToState(e.Key, e.Node, e.Layout, e.Codes, e.Snap));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _st = l; _stAt = System.Diagnostics.Stopwatch.GetTimestamp(); _stHave = true;
            return l;
        }
    }
}

/// <summary>The real thing: /sys/class/input for the list, /dev/input/event* (libc open + ioctl) for the state. Handles stay open
/// between reads and are closed when a pad goes away.</summary>
public sealed class SysfsEvdevSystem : IEvdevSystem, IDisposable
{
    private readonly string _sys, _dev;
    private readonly Dictionary<string, int> _fds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _denied = new(StringComparer.Ordinal);   // node -> when it was refused
    /// <summary>A refused node is tried again after this long: the permission for a pad that was just plugged in can arrive a moment late.</summary>
    public static TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private static readonly int WordBits = IntPtr.Size * 8;

    public SysfsEvdevSystem(string sysClassInput = "/sys/class/input", string devInput = "/dev/input") { _sys = sysClassInput; _dev = devInput; }

    /// <summary>[2026-12-13] True inside a Flatpak, where this program can't see the host's /dev permissions: every pad counts as openable.</summary>
    public bool AssumeOpenable { get; init; }

    public bool? HidrawOpenable(EvdevNode node) => AssumeOpenable ? null : node.Hidraw is { } h && LinuxHidraw.CanReadWrite(h);

    public bool Present => OperatingSystem.IsLinux() && Directory.Exists(_sys) && Directory.Exists(_dev);

    private static string? Text(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<EvdevNode> Nodes()
    {
        var list = new List<EvdevNode>();
        if (!Present) return list;
        IEnumerable<string> dirs;
        try { dirs = Directory.GetDirectories(_sys, "event*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return list; }
        foreach (var dir in dirs)
        {
            var ev = Path.GetFileName(dir);
            if (!ev.StartsWith("event", StringComparison.Ordinal) || !ev.Skip(5).All(char.IsDigit)) continue;
            var d = Path.Combine(dir, "device");
            var caps = Path.Combine(d, "capabilities");
            var keys = EvdevLogic.ParseBits(Text(Path.Combine(caps, "key")), WordBits);
            var abs = EvdevLogic.ParseBits(Text(Path.Combine(caps, "abs")), WordBits);
            var rel = EvdevLogic.ParseBits(Text(Path.Combine(caps, "rel")), WordBits).Count > 0;
            var props = EvdevLogic.ParseBits(Text(Path.Combine(d, "properties")), WordBits);
            int Hex(string f) => int.TryParse(Text(Path.Combine(d, "id", f)), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v) ? v : 0;
            list.Add(new EvdevNode(Path.Combine(_dev, ev), Text(Path.Combine(d, "name")) ?? "", Hex("vendor"), Hex("product"), keys, abs, rel, props, UsbProduct(d),
                LinuxHidraw.FindHidraw(d, Path.GetDirectoryName(_dev.TrimEnd('/')) ?? "/dev")));
        }
        Prune(list.Select(n => n.Node));
        return list;
    }

    /// <summary>The USB product string, found by walking up from the input device to the USB device that has one.</summary>
    private static string? UsbProduct(string deviceDir)
    {
        try
        {
            var start = new DirectoryInfo(deviceDir);
            var real = start.ResolveLinkTarget(true) as DirectoryInfo ?? start;
            var cur = real;
            for (var i = 0; i < 6 && cur is not null; i++, cur = cur.Parent)
                if (File.Exists(Path.Combine(cur.FullName, "idVendor"))) return Text(Path.Combine(cur.FullName, "product"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public EvdevSnapshot? Read(EvdevNode node)
    {
        if (!OperatingSystem.IsLinux()) return null;
        lock (_gate)
        {
            try
            {
                if (!_fds.TryGetValue(node.Node, out var fd))
                {
                    if (_denied.TryGetValue(node.Node, out var at) && System.Diagnostics.Stopwatch.GetElapsedTime(at) < RetryAfter) return null;
                    fd = open(node.Node, ORdOnly | ONonBlock | OCloExec);
                    if (fd < 0) { _denied[node.Node] = System.Diagnostics.Stopwatch.GetTimestamp(); return null; }   // no permission, or gone
                    _denied.Remove(node.Node);
                    _fds[node.Node] = fd;
                }
                var keyBuf = new byte[96];   // KEY_MAX 0x2ff -> 768 bits
                if (ioctl(fd, Ioc(2, 0x18, keyBuf.Length), keyBuf) < 0) { Drop(node.Node); return null; }
                var down = new HashSet<int>();
                for (var c = 0; c < keyBuf.Length * 8; c++) if ((keyBuf[c / 8] & (1 << (c % 8))) != 0) down.Add(c);
                var abs = new Dictionary<int, EvdevAbs>();
                foreach (var a in node.Abs.Where(a => a <= EvdevLogic.AbsHat0Y))
                {
                    var buf = new byte[24];
                    if (ioctl(fd, Ioc(2, 0x40 + a, buf.Length), buf) < 0) continue;
                    abs[a] = new EvdevAbs(BitConverter.ToInt32(buf, 0), BitConverter.ToInt32(buf, 4), BitConverter.ToInt32(buf, 8));
                }
                return new EvdevSnapshot(down, abs);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { _denied[node.Node] = System.Diagnostics.Stopwatch.GetTimestamp(); return null; }
        }
    }

    private void Drop(string node)
    {
        if (_fds.Remove(node, out var fd)) close(fd);
    }

    /// <summary>Closes the handles of nodes that are no longer there (a pad that was unplugged).</summary>
    private void Prune(IEnumerable<string> present)
    {
        var keep = present.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var n in _fds.Keys.Where(k => !keep.Contains(k)).ToList()) Drop(n);
            foreach (var n in _denied.Keys.Where(k => !keep.Contains(k)).ToList()) _denied.Remove(n);
        }
    }

    public void Dispose() { lock (_gate) { foreach (var fd in _fds.Values) close(fd); _fds.Clear(); } }

    /// <summary>True when libc's open / ioctl can be called from here (a Linux libc is there).</summary>
    internal static bool NativeAvailable()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try { _ = ioctl(-1, Ioc(2, 0x18, 1), new byte[1]); _ = close(-1); return true; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    // _IOC(_IOC_READ, 'E', nr, size)
    internal static nuint Ioc(int dir, int nr, int size) => (nuint)(((uint)dir << 30) | ((uint)size << 16) | ((uint)'E' << 8) | (uint)nr);

    private const int ORdOnly = 0, ONonBlock = 0x800, OCloExec = 0x80000;
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
    [DllImport("libc", EntryPoint = "close")] private static extern int close(int fd);
    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)] private static extern int ioctl(int fd, nuint request, byte[] data);
}
