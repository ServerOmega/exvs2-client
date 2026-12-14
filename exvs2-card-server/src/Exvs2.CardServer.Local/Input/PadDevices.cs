using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.Input;

/// <summary>A pad or stick plugged into this PC. Api is "xinput" (slot 0-3) or "directinput" (WinMM joystick id 0-15).
/// No device paths, serials or vendor ids are kept: only what the Controls page shows and what the game's INI takes.
/// Name is the product name (e.g. "Razer Panthera PS4"); RawName is WinMM's own name when that differs (often the generic
/// "Microsoft PC-joystick driver"), kept so older INI files that saved the generic name still match.</summary>
/// A pad Windows sees through both APIs (an Xbox-style pad) is ONE device: Api/Index are XInput, and DirectInputId is its
/// WinMM/DirectInput number too, so the operator can choose either mode for it.
/// Notice ([2026-12-13], Linux): one plain line when the game numbers this pad's buttons differently from the usual, or null.</summary>
public sealed record PadDevice(string Key, string Name, string Api, int Index, int Buttons, int Axes, bool HasPov,
    string? RawName = null, int? XInputSlot = null, int? DirectInputId = null, int? Vid = null, int? Pid = null,
    string? RawPath = null, int TwinNo = 1, int TwinCount = 1, string? Notice = null)
{
    /// <summary>True when another pad of the same model is plugged in too. The game matches a controller section by its Name
    /// first, so a Name can't tell two identical pads apart: such a pad is picked by its device path instead.</summary>
    public bool HasTwin => TwinCount > 1;
    /// <summary>What the pages show: the Windows name, plus "(1)", "(2)" when identical pads are plugged in. The Name written to
    /// the INI stays <see cref="Name"/>.</summary>
    public string Label => HasTwin ? $"{Name} ({TwinNo})" : Name;
    /// <summary>"1532-0401": how browsers put VID/PID in a Gamepad id, so the page can show this friendly name for it.</summary>
    public string? VidPid => Vid is { } v && Pid is { } p ? $"{v:x4}-{p:x4}" : null;
    public int? XSlot => XInputSlot ?? (Api == "xinput" ? Index : null);
    public int? DiId => DirectInputId ?? (Api == "directinput" ? Index : null);
    /// <summary>The raw state keys this device reads as (x0 = XInput slot 0, d1 = DirectInput 1).</summary>
    public IReadOnlyList<string> StateKeys => new[] { XSlot is { } x ? "x" + x : null, DiId is { } d ? "d" + d : null }.OfType<string>().ToList();
}

/// <summary>One WinMM (DirectInput-compatible) joystick as Windows reports it, before naming.</summary>
public sealed record JoyInfo(int Id, string WinmmName, int Mid, int Pid, int Buttons, int Axes, bool HasPov);
/// <summary>One HID game device: VID/PID, its product string, and whether its path marks it as an XInput pad (&amp;IG_).</summary>
public sealed record HidInfo(int Vid, int Pid, string? Product, bool XInput);

/// <summary>One HID game device as Windows Raw Input lists it. Path is the exact device name the game's input hook compares
/// (<c>Path=</c> in a controller section); it is never sent to a page or written to a log.</summary>
public sealed record RawPadInfo(string Path, int Vid, int Pid);

/// <summary>Everything Windows Game Controllers (joy.cpl) uses, behind an interface so it can be mocked in tests.</summary>
public interface IPadSystem
{
    bool Available { get; }
    IReadOnlyList<int> XInputSlots();
    IReadOnlyList<JoyInfo> Joysticks();
    /// <summary>"VID_xxxx&amp;PID_yyyy" for a WinMM joystick id (MediaResources\Joystick\...\CurrentJoystickSettings\Joystick{id+1}OEMName).</summary>
    string? JoystickOemKey(int id);
    /// <summary>OEMName under ...\MediaProperties\PrivateProperties\Joystick\OEM\&lt;key&gt; (HKCU, then HKLM).</summary>
    string? OemName(string oemKey);
    IReadOnlyList<HidInfo> HidDevices();
    /// <summary>HID joysticks and gamepads (usage page 1, usage 4 or 5) in Raw Input order, with their device paths.</summary>
    IReadOnlyList<RawPadInfo> RawPads() => Array.Empty<RawPadInfo>();
}

/// <summary>Live readout of one pad. Buttons are the game's 1-based numbers for that API (XInput: 1 A, 2 B, 3 X, 4 Y,
/// 5 LB, 6 RB, 7 Back, 8 Start, 9 LS, 10 RS; DirectInput: the button bit + 1, as in "Set up USB game controllers").
/// Axes are -1..1 (triggers 0..1). Dpad is "", "Up", "Up-Right", ... — shown only, the game reads directions itself.</summary>
public sealed record PadState(string Key, IReadOnlyList<int> Pressed, IReadOnlyDictionary<string, double> Axes, string Dpad);

public interface IPadSource
{
    /// <summary>False when this PC can't list pads (not Windows, or the APIs are missing).</summary>
    bool Available { get; }
    IReadOnlyList<PadDevice> List();
    IReadOnlyList<PadState> States();
    /// <summary>[2026-12-03 hotplug] A short text that changes when a pad is plugged in or unplugged. Cheaper than
    /// <see cref="List"/> where the source can do better; never a secret.</summary>
    string Probe() => string.Join(",", List().Select(p => p.Key + "=" + p.Name));
    /// <summary>A short plain line for the Controls page when pads exist that this source can't read (Linux permission), or null.</summary>
    string? Note => null;
}

public sealed class NullPadSource : IPadSource
{
    public bool Available => false;
    public IReadOnlyList<PadDevice> List() => Array.Empty<PadDevice>();
    public IReadOnlyList<PadState> States() => Array.Empty<PadState>();
}

/// <summary>Pure helpers for the Controls page (tested on any OS).</summary>
public static class PadLogic
{
    public const int AllDevices = 16;

    /// <summary>The INI values for "use this pad" in a [controller] / [controller-1] section.
    /// XInput pads: Mode xinput-native, DeviceId = XInput slot. DirectInput sticks: Mode blank (the hook's DirectInput path), DeviceId = joystick id.</summary>
    public static (string Mode, string DeviceId, string Name) Assign(PadDevice d) => Assign(d, d.Api);

    /// <summary>"Use this pad" in a chosen mode: "xinput" (needs an XInput slot) or "directinput" (needs a DirectInput number).</summary>
    public static (string Mode, string DeviceId, string Name) Assign(PadDevice d, string api)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string mode, id;
        if (api == "xinput" && d.XSlot is { } x) (mode, id) = ("xinput-native", x.ToString(inv));
        else if (d.DiId is { } di) (mode, id) = ("", di.ToString(inv));
        else (mode, id) = ("xinput-native", (d.XSlot ?? d.Index).ToString(inv));
        // [2026-12-07 identical pads] The game's input hook picks a pad for a controller section when its Path equals the
        // pad's device path, OR its Name equals the pad's product name, OR the pad sits at the hook's own number DeviceId.
        // Two identical pads share a Name, so a Name line makes both of them move the cab and no number can undo that.
        // Such a pad is written without a Name; its device path (UsesPath) picks exactly that pad and the number is 16.
        if (!d.HasTwin) return (mode, id, d.Name);
        return (mode, UsesPath(d) ? AllDevices.ToString(inv) : id, "");
    }

    /// <summary>True when this pad is picked by its device path (identical pads plugged in and the path is known).</summary>
    public static bool UsesPath(PadDevice d) => d.HasTwin && !string.IsNullOrEmpty(d.RawPath) && d.RawPath.Length <= InputBindsService.MaxPathLength && !d.RawPath.Contains(';');

    public static string ModeLabel(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "xinput-native" => "XInput",
        "directinput" => "DirectInput",
        "" => "DirectInput (default)",
        var m => m,
    };

    private static bool IsXInput(string? mode) => string.Equals((mode ?? "").Trim(), "xinput-native", StringComparison.OrdinalIgnoreCase);

    /// <summary>Which of this PC's pads a section points at, or null (blank DeviceId, 16 = all, or nothing there).</summary>
    public static PadDevice? Match(IReadOnlyList<PadDevice> pads, string? mode, string? deviceId, string? path = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
            return pads.FirstOrDefault(p => p.RawPath is { } rp && string.Equals(rp, path.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!int.TryParse((deviceId ?? "").Trim(), out var id) || id == AllDevices) return null;
        return IsXInput(mode) ? pads.FirstOrDefault(p => p.XSlot == id) : pads.FirstOrDefault(p => p.DiId == id);
    }

    /// <summary>Plain advice for one section against the pads on this PC.</summary>
    public static List<string> Advice(IReadOnlyList<PadDevice> pads, string? mode, string? deviceId, string? name, bool enabled, string? path = null)
    {
        var l = new List<string>();
        if (!enabled) return l;
        var did = (deviceId ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(path))
        {
            var pm = Match(pads, mode, deviceId, path);
            if (pm is null && pads.Count > 0)
                l.Add("The pad this controller follows isn't plugged in right now. Identical pads are told apart by USB port, so if you moved it, use \"Use this pad\" to pick it again.");
            if (!string.IsNullOrWhiteSpace(name))
                l.Add($"This section also has the name \"{name}\", and the game accepts every pad with that name. Clear the name so only the chosen pad moves this cab.");
            return l;
        }
        if (!string.IsNullOrWhiteSpace(name))
        {
            var same = pads.Count(p => NameLike(p.Name, name) || (p.RawName is { } rn && NameLike(rn, name)));
            if (same > 1)
                l.Add($"{same} pads called \"{name}\" are plugged in, and the game accepts every pad with that name, so all of them move this cab. Use \"Use this pad\" to pick one.");
        }
        // [2026-12-10 two cabs] The game's input hook matches a DirectInput section when its Name equals the pad's name, or its
        // Path equals the pad's path, or DeviceId is 0-15 and the pad sits at that number. A blank DeviceId (read as 16) or 16
        // adds no match, so with no Name and no Path the section gets no pad at all. An xinput-native section is not matched
        // this way: the game reads the real XInput pads, and the number does nothing.
        if (!IsXInput(mode) && (did == "" || did == "16") && string.IsNullOrWhiteSpace(name))
            l.Add("Device number is " + (did == "" ? "blank" : "16") + " and there's no device name: this section gets no pad. Use \"Use this pad\" to pick one.");
        var m = Match(pads, mode, deviceId);
        if (pads.Count > 0 && did is not ("" or "16") && m is null)
            l.Add($"No {(IsXInput(mode) ? "XInput slot" : "DirectInput joystick")} {did} is plugged in right now. Use \"Use this pad\" to pick one that is.");
        if (m is not null && !string.IsNullOrWhiteSpace(name) && !NameLike(m.Name, name) && !(m.RawName is { } raw && NameLike(raw, name)))
            l.Add($"Device {did} is \"{m.Name}\" now, but the file names \"{name}\". Windows can renumber pads after a replug; pick it again if it's the wrong one.");
        if (!IsXInput(mode) && pads.Any(p => p.Api == "xinput") && m is null && did is not ("" or "16"))
            l.Add("Xbox-style pads also work in XInput mode (Mode xinput-native, device = slot 0-3), which keeps their button numbers fixed.");
        return l;
    }

    /// <summary>WinMM names that say nothing about the pad (the generic HID joystick driver, or blank).</summary>
    public static bool GenericName(string? n)
    {
        n = (n ?? "").Trim();
        return n.Length == 0 || n.Equals("Microsoft PC-joystick driver", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Joystick ", StringComparison.OrdinalIgnoreCase) || n.Equals("HID-compliant game controller", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The registry key name Windows uses for a USB pad's OEM data: "VID_1532&amp;PID_0401".</summary>
    public static string OemKey(int vid, int pid) => $"VID_{vid & 0xFFFF:X4}&PID_{pid & 0xFFFF:X4}";

    public static (int Vid, int Pid)? ParseOemKey(string? key)
    {
        var m = System.Text.RegularExpressions.Regex.Match(key ?? "", @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})");
        return m.Success ? (Convert.ToInt32(m.Groups[1].Value, 16), Convert.ToInt32(m.Groups[2].Value, 16)) : null;
    }

    private static string? Good(string? n) => string.IsNullOrWhiteSpace(n) || GenericName(n) ? null : n.Trim().TrimEnd('\0');

    /// <summary>
    /// The pad list, matching Windows Game Controllers (joy.cpl): every WinMM/DirectInput joystick, named like joy.cpl
    /// names it: the OEMName for its VID/PID, else its DirectInput product name, else the HID product string; never
    /// the generic "Microsoft PC-joystick driver" when anything better exists. A pad that is also an XInput pad (HID path
    /// with IG_) is listed once, with its XInput slot and DirectInput number together. No device names are built in.
    /// </summary>
    public static List<PadDevice> Enumerate(IPadSystem sys)
    {
        var list = new List<PadDevice>();
        if (!sys.Available) return list;
        var hid = sys.HidDevices();
        var joys = sys.Joysticks().OrderBy(j => j.Id).Select(j =>
        {
            var key = sys.JoystickOemKey(j.Id);
            var ids = ParseOemKey(key) ?? (j.Mid > 1 && j.Pid > 0 ? (j.Mid, j.Pid) : ((int, int)?)null);   // Mid 1 = Microsoft's generic driver id, not a VID
            string? oem = null, product = null; var xinput = false;
            if (ids is { } v)
            {
                oem = Good(sys.OemName(key ?? OemKey(v.Item1, v.Item2)));
                var h = hid.Where(x => x.Vid == v.Item1 && x.Pid == v.Item2).ToList();
                product = h.Select(x => Good(x.Product)).FirstOrDefault(x => x is not null);
                xinput = h.Any(x => x.XInput);
            }
            var raw = (j.WinmmName ?? "").Trim();
            var name = oem ?? Good(raw) ?? product ?? (raw.Length > 0 ? raw : "Game controller " + (j.Id + 1));
            return (j, name, raw, xinput, vidpid: ids);
        }).ToList();

        // XInput slots pair with the DirectInput entries of XInput pads (IG_), in order. Windows doesn't say which slot is
        // which physical pad, so with several identical XInput pads the pairing is by order.
        var slots = sys.XInputSlots().OrderBy(x => x).ToList();
        var xjoys = joys.Where(x => x.xinput).ToList();
        var paired = new Dictionary<int, int>();   // joystick id -> slot
        for (var i = 0; i < Math.Min(slots.Count, xjoys.Count); i++) paired[xjoys[i].j.Id] = slots[i];
        // XInput pads WinMM doesn't list (it shows at most 16, some drivers none): name them from their own IG_ HID entry.
        var pairedIds = joys.Where(x => paired.ContainsKey(x.j.Id) && x.vidpid is not null).Select(x => x.vidpid!.Value).ToList();
        var xNames = hid.Where(x => x.XInput).GroupBy(x => (x.Vid, x.Pid)).SelectMany(g => g.Skip(pairedIds.Count(p => p == g.Key)))
            .Select(x => (Name: Good(sys.OemName(OemKey(x.Vid, x.Pid))) ?? Good(x.Product), x.Vid, x.Pid)).ToList();
        var nextName = 0;
        foreach (var s in slots.Where(s => !paired.ContainsValue(s)))
        {
            var has = nextName < xNames.Count;
            var xh = has ? xNames[nextName++] : default;
            var n = xh.Name ?? $"XInput pad {s + 1} (Xbox-style)";
            list.Add(new PadDevice("x" + s, n, "xinput", s, 10, 6, true, XInputSlot: s, Vid: has ? xh.Vid : null, Pid: has ? xh.Pid : null));
        }
        foreach (var (j, name, raw, _, vp) in joys)
        {
            var rawName = raw.Length > 0 && raw != name ? raw : null;
            if (paired.TryGetValue(j.Id, out var slot))
                list.Add(new PadDevice("x" + slot, name, "xinput", slot, 10, 6, true, rawName, slot, j.Id, vp?.Item1, vp?.Item2));
            else
                list.Add(new PadDevice("d" + j.Id, name, "directinput", j.Id, j.Buttons, j.Axes, j.HasPov, rawName, null, j.Id, vp?.Item1, vp?.Item2));
        }
        return WithTwins(list.OrderBy(p => p.DiId ?? 100 + (p.XSlot ?? 0)).ToList(), sys.RawPads());
    }

    private static string Ident(PadDevice p) => p.Vid is { } v && p.Pid is { } q ? $"{v & 0xFFFF:x4}-{q & 0xFFFF:x4}" : "name:" + p.Name.Trim().ToLowerInvariant();

    /// <summary>
    /// Numbers pads of the same model ("Name (1)", "Name (2)") and gives each its Raw Input device path. Raw Input lists the same
    /// physical pads, so with as many raw entries as pads the i-th pad of a model gets the i-th raw path (Windows doesn't say which
    /// is which; the order is the same one the pad list uses). With a different count nothing is paired and no path is used.
    /// </summary>
    internal static List<PadDevice> WithTwins(List<PadDevice> pads, IReadOnlyList<RawPadInfo> raws)
    {
        var res = new List<PadDevice>(pads);
        foreach (var g in pads.Select((p, i) => (p, i)).GroupBy(x => Ident(x.p)))
        {
            var m = g.ToList();
            List<RawPadInfo>? rl = null;
            if (m[0].p.Vid is { } v && m[0].p.Pid is { } q)
            {
                var r = raws.Where(x => x.Vid == v && x.Pid == q).ToList();
                if (r.Count == m.Count) rl = r;
            }
            for (var k = 0; k < m.Count; k++)
                res[m[k].i] = m[k].p with { RawPath = rl?[k].Path, TwinNo = k + 1, TwinCount = m.Count };
        }
        return res;
    }

    private static bool NameLike(string a, string b) =>
        a.Contains(b.Trim(), StringComparison.OrdinalIgnoreCase) || b.Contains(a.Trim(), StringComparison.OrdinalIgnoreCase);

    public sealed record SectionUse(string Folder, string Section, string Label, bool Enabled, string? Mode, string? DeviceId, string? Path = null, string? Name = null);

    /// <summary>Two enabled controller sections (on different cabs, or both of one cab) that would read the same pad, plus the
    /// two-cab XInput warning.</summary>
    public static List<string> Conflicts(IEnumerable<SectionUse> uses)
    {
        var on = uses.Where(u => u.Enabled).ToList();
        var r = new List<string>();
        var xiCabs = on.Where(u => IsXInput(u.Mode)).Select(u => u.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (xiCabs.Count >= 2) r.Add(XInputTwoCabs);
        for (var i = 0; i < on.Count; i++)
            for (var j = i + 1; j < on.Count; j++)
            {
                var a = on[i]; var b = on[j];
                if (SamePad(a, b)) r.Add($"{a.Folder} {a.Label} and {b.Folder} {b.Label} both read {Describe(a, b)}: one pad would move both.");
            }
        return r;
    }

    /// <summary>[2026-12-10 two cabs] Shown when two or more cabs have an enabled XInput (xinput-native) controller section.</summary>
    public const string XInputTwoCabs = "XInput can't be split per cab; both cabs read every Xbox-style pad. Use DirectInput with \"Use this pad\" for each cab.";

    private static string Id(string? d) => string.IsNullOrWhiteSpace(d) ? "16" : d.Trim();
    private static string Nm(string? n) => (n ?? "").Trim();
    private static bool Numbered(string? d) => int.TryParse(Id(d), out var n) && n >= 0 && n <= 15;

    // [2026-12-10 two cabs] Mirrors the game's input hook. A DirectInput section reads a pad when its Path equals the pad's
    // path, or its Name equals the pad's name, or DeviceId is 0-15 and the pad is at that number (blank / 16 add nothing).
    // An xinput-native section is not matched by any of these, so the "same slot" check never applies to it.
    private static bool SamePad(SectionUse a, SectionUse b)
    {
        if (IsXInput(a.Mode) || IsXInput(b.Mode)) return false;
        string pa = Nm(a.Path), pb = Nm(b.Path), na = Nm(a.Name), nb = Nm(b.Name);
        bool samePath = pa.Length > 0 && pb.Length > 0 && string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
        if (samePath) return true;
        bool sameName = na.Length > 0 && nb.Length > 0 && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
        if (sameName) return true;
        bool sameNo = Numbered(a.DeviceId) && Numbered(b.DeviceId) && Id(a.DeviceId) == Id(b.DeviceId);
        if (sameNo) return true;
        // A name reads every pad with that name, so a number or path on the other side can't rule it out. Only a section that
        // reads nothing at all (no name, no path, number blank or 16) stays apart from it.
        bool readsA = na.Length > 0 || pa.Length > 0 || Numbered(a.DeviceId);
        bool readsB = nb.Length > 0 || pb.Length > 0 || Numbered(b.DeviceId);
        if (na.Length > 0 && nb.Length == 0 && readsB) return true;
        if (nb.Length > 0 && na.Length == 0 && readsA) return true;
        return false;
    }

    private static string Describe(SectionUse a, SectionUse b) =>
        !string.IsNullOrWhiteSpace(a.Path) && string.Equals(Nm(a.Path), Nm(b.Path), StringComparison.OrdinalIgnoreCase) ? "the same pad" :
        Nm(a.Name).Length > 0 && string.Equals(Nm(a.Name), Nm(b.Name), StringComparison.OrdinalIgnoreCase) ? $"every pad named \"{Nm(a.Name)}\"" :
        $"{ModeLabel(a.Mode)} device {Id(a.DeviceId)}";

    // ---- raw decoding (shared by the Windows source and the tests) ----

    public static IReadOnlyList<int> XInputButtons(ushort w)
    {
        var ids = new List<int>();
        void Add(ushort mask, int id) { if ((w & mask) != 0) ids.Add(id); }
        Add(0x1000, 1); Add(0x2000, 2); Add(0x4000, 3); Add(0x8000, 4);
        Add(0x0100, 5); Add(0x0200, 6); Add(0x0020, 7); Add(0x0010, 8); Add(0x0040, 9); Add(0x0080, 10);
        return ids;
    }

    public static string XInputDpad(ushort w) => Dir((w & 1) != 0, (w & 2) != 0, (w & 4) != 0, (w & 8) != 0);

    public static IReadOnlyList<int> Bits(uint bits)
    {
        var ids = new List<int>();
        for (var i = 0; i < 32; i++) if ((bits & (1u << i)) != 0) ids.Add(i + 1);
        return ids;
    }

    /// <summary>WinMM POV: hundredths of a degree clockwise from up, 0xFFFF (or above 35900) = centred.</summary>
    public static string Pov(uint pov)
    {
        if (pov > 35900) return "";
        var o = (int)Math.Round(pov / 4500.0) % 8;
        return new[] { "Up", "Up-Right", "Right", "Down-Right", "Down", "Down-Left", "Left", "Up-Left" }[o];
    }

    internal static string Dir(bool up, bool down, bool left, bool right)
    {
        var v = up && !down ? "Up" : down && !up ? "Down" : "";
        var h = left && !right ? "Left" : right && !left ? "Right" : "";
        return v != "" && h != "" ? v + "-" + h : v + h;
    }

    public static double Stick(short v) => Math.Round(Math.Max(-1, v / 32767.0), 2);
    public static double Trigger(byte v) => Math.Round(v / 255.0, 2);
    public static double Range(uint v, uint min, uint max) => max <= min ? 0 : Math.Round(Math.Clamp((v - (double)min) / (max - min) * 2 - 1, -1, 1), 2);

    /// <summary>Buttons newly down in <paramref name="now"/> compared with <paramref name="before"/> (for server-side capture).</summary>
    public static (string Key, int Button)? FirstNewPress(IReadOnlyList<PadState> before, IReadOnlyList<PadState> now)
    {
        foreach (var s in now)
        {
            var old = before.FirstOrDefault(b => b.Key == s.Key)?.Pressed ?? Array.Empty<int>();
            var n = s.Pressed.FirstOrDefault(p => !old.Contains(p));
            if (n > 0) return (s.Key, n);
        }
        return null;
    }
}

/// <summary>XInput slots (xinput1_4.dll) and WinMM joysticks (winmm.dll) on Windows. Read-only: lists devices and reads
/// buttons, sticks, triggers and the D-pad/POV. Ported from the old launcher's ControllerDevices (our own code).</summary>
public sealed class WindowsPadSource : IPadSource
{
    public bool Available => OperatingSystem.IsWindows();

    private readonly WindowsPadSystem _sys = new();
    public IReadOnlyList<PadDevice> List() => PadLogic.Enumerate(_sys);
    /// <summary>[2026-12-03 hotplug] XInput slots that answer plus the WinMM (DirectInput) joysticks that are connected:
    /// no registry or HID scan, so it is cheap enough to run every second.</summary>
    public string Probe() => "x:" + string.Join(",", _sys.XInputSlots()) + ";d:" + string.Join(",", _sys.Joysticks().Select(j => $"{j.Id}/{j.Mid}/{j.Pid}/{j.WinmmName}"));

    // [2026-12-05 controller freeze] The live view (about 8 reads a second), a Bind capture (about 33 a second) and the hotplug
    // check can all be asking at once, and each read walks 4 XInput slots and up to 16 WinMM joysticks. One read runs at a time:
    // a read newer than StateFor is shared, and a caller that can't get in within a moment gets the last read, so a slow
    // driver can't stack up request threads.
    private readonly object _stGate = new();
    private IReadOnlyList<PadState> _st = Array.Empty<PadState>();
    private long _stAt;
    private bool _stHave;
    /// <summary>How long one read of the pads may be shared with the next caller.</summary>
    public static TimeSpan StateFor { get; set; } = TimeSpan.FromMilliseconds(25);
    /// <summary>How long a caller waits for a read that is already running before it takes the last one.</summary>
    public static TimeSpan StateWait { get; set; } = TimeSpan.FromMilliseconds(250);

    public IReadOnlyList<PadState> States()
    {
        if (!Available) return Array.Empty<PadState>();
        if (!Monitor.TryEnter(_stGate, StateWait)) return _st;
        try
        {
            if (_stHave && Stopwatch.GetElapsedTime(_stAt) < StateFor) return _st;
            var l = ReadStates();
            _st = l; _stAt = Stopwatch.GetTimestamp(); _stHave = true;
            return l;
        }
        finally { Monitor.Exit(_stGate); }
    }

    private IReadOnlyList<PadState> ReadStates()
    {
        var l = new List<PadState>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out var s) != 0) continue;
                var g = s.Gamepad;
                l.Add(new PadState("x" + i, PadLogic.XInputButtons(g.wButtons), new Dictionary<string, double>
                {
                    ["Left stick X"] = PadLogic.Stick(g.sThumbLX), ["Left stick Y"] = PadLogic.Stick(g.sThumbLY),
                    ["Right stick X"] = PadLogic.Stick(g.sThumbRX), ["Right stick Y"] = PadLogic.Stick(g.sThumbRY),
                    ["Left trigger"] = PadLogic.Trigger(g.bLeftTrigger), ["Right trigger"] = PadLogic.Trigger(g.bRightTrigger),
                }, PadLogic.XInputDpad(g.wButtons)));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        try
        {
            var max = joyGetNumDevs();
            for (var i = 0; i < Math.Min(max, 16); i++)
            {
                var caps = new JoyCaps();
                if (joyGetDevCaps(i, ref caps, Marshal.SizeOf<JoyCaps>()) != 0) continue;
                var info = new JoyInfoEx { dwSize = (uint)Marshal.SizeOf<JoyInfoEx>(), dwFlags = JoyAll };
                if (joyGetPosEx(i, ref info) != 0) continue;
                var axes = new Dictionary<string, double>
                {
                    ["X"] = PadLogic.Range(info.dwXpos, caps.wXmin, caps.wXmax),
                    ["Y"] = PadLogic.Range(info.dwYpos, caps.wYmin, caps.wYmax),
                };
                if (caps.wNumAxes > 2) axes["Z"] = PadLogic.Range(info.dwZpos, caps.wZmin, caps.wZmax);
                if (caps.wNumAxes > 3) axes["R"] = PadLogic.Range(info.dwRpos, caps.wRmin, caps.wRmax);
                if (caps.wNumAxes > 4) axes["U"] = PadLogic.Range(info.dwUpos, caps.wUmin, caps.wUmax);
                if (caps.wNumAxes > 5) axes["V"] = PadLogic.Range(info.dwVpos, caps.wVmin, caps.wVmax);
                l.Add(new PadState("d" + i, PadLogic.Bits(info.dwButtons), axes, (caps.wCaps & 0x10) != 0 ? PadLogic.Pov(info.dwPOV) : ""));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return l;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetCapabilities")]
    private static extern int XInputGetCapabilities(int dwUserIndex, int dwFlags, out XInputCapabilities pCapabilities);
    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState(int dwUserIndex, out XInputState pState);

    [StructLayout(LayoutKind.Sequential)] private struct XInputGamepad { public ushort wButtons; public byte bLeftTrigger, bRightTrigger; public short sThumbLX, sThumbLY, sThumbRX, sThumbRY; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputVibration { public ushort wLeftMotorSpeed, wRightMotorSpeed; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputCapabilities { public byte Type, SubType; public ushort Flags; public XInputGamepad Gamepad; public XInputVibration Vibration; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputState { public uint dwPacketNumber; public XInputGamepad Gamepad; }

    private const uint JoyAll = 0xFF;
    [DllImport("winmm.dll", EntryPoint = "joyGetNumDevs")] private static extern int joyGetNumDevs();
    [DllImport("winmm.dll", EntryPoint = "joyGetDevCapsW", CharSet = CharSet.Unicode)] private static extern int joyGetDevCaps(int uJoyID, ref JoyCaps pjc, int cbjc);
    [DllImport("winmm.dll", EntryPoint = "joyGetPosEx")] private static extern int joyGetPosEx(int uJoyID, ref JoyInfoEx pji);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JoyCaps
    {
        public ushort wMid, wPid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint wXmin, wXmax, wYmin, wYmax, wZmin, wZmax;
        public uint wNumButtons, wPeriodMin, wPeriodMax;
        public uint wRmin, wRmax, wUmin, wUmax, wVmin, wVmax;
        public uint wCaps, wMaxAxes, wNumAxes, wMaxButtons;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szRegKey;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szOEMVxD;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JoyInfoEx
    {
        public uint dwSize, dwFlags;
        public uint dwXpos, dwYpos, dwZpos, dwRpos, dwUpos, dwVpos;
        public uint dwButtons, dwButtonNumber, dwPOV;
        public uint dwReserved1, dwReserved2;
    }
}
