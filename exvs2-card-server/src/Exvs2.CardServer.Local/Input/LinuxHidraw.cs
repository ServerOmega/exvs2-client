using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.Input;

/// <summary>A USB vendor and product number, as Proton's <c>PROTON_ENABLE_HIDRAW</c> wants it ("0x1532/0x0401").</summary>
public readonly record struct HidrawId(int Vid, int Pid)
{
    public override string ToString() => $"0x{Vid & 0xFFFF:x4}/0x{Pid & 0xFFFF:x4}";
}

/// <summary>Which connected pads should be handed to the game as raw HID (and can be), and which can't.</summary>
public sealed record HidrawPlan(IReadOnlyList<HidrawId> Enable, IReadOnlyList<HidrawId> Blocked)
{
    public static readonly HidrawPlan None = new(Array.Empty<HidrawId>(), Array.Empty<HidrawId>());
}

/// <summary>
/// [2026-12-13 fight sticks] Linux, Proton: only DualShock 4, DualSense and Switch Pro pads get the game's raw HID device by default.
/// Every other pad (a Razer Panthera, most fight sticks) goes through Wine's SDL layer, which renumbers the buttons in Xbox order
/// (Cross 1, Circle 2, Square 3, Triangle 4, L1 5, R1 6, Share 7, Options 8, L3 9, R3 10), turns L2 / R2 into one analog axis
/// and drops PS and Touchpad. Windows (and the game's own binds) number such a pad in raw DirectInput order (Square 1, Cross 2 ...).
/// Proton-GE's <c>PROTON_ENABLE_HIDRAW=0xVVVV/0xPPPP[,...]</c> switches the listed pads back to raw HID, which needs read and write
/// access to the pad's /dev/hidraw node. This class decides which pads get that, for the launch (<see cref="LinuxEnv.WithHidraw"/>)
/// and for the numbering Controls shows, so the two always agree.
/// </summary>
public static class LinuxHidraw
{
    public const string EnableVar = "PROTON_ENABLE_HIDRAW", DisableVar = "PROTON_DISABLE_HIDRAW", PreferSdlVar = "PROTON_PREFER_SDL";

    /// <summary>A pad the Client should hand over as raw HID: a game pad or stick that is not Xbox-style and not a PlayStation pad on
    /// the kernel's driver (Proton already prefers raw HID for those).</summary>
    public static bool WantsRaw(EvdevNode n) => n.Vid > 0 && EvdevLogic.IsPad(n) && EvdevLogic.LayoutOf(n) == EvdevLayout.DirectInput;

    /// <summary>A stick that numbers its buttons like a PS4 pad in raw order (Square 1, Cross 2, Circle 3, Triangle 4, L1 5, R1 6, L2 7,
    /// R2 8, Share 9, Options 10, L3 11, R3 12 ...): the Razer Panthera and PS4-mode sticks. Only these are renumbered when Wine's SDL
    /// layer takes over; other sticks keep their raw numbers there.</summary>
    public static bool IsPs4Shaped(IReadOnlyList<int> buttonCodes) =>
        buttonCodes.Count >= 12 && Enumerable.Range(EvdevLogic.BtnSouth, 12).All(buttonCodes.Contains);

    /// <summary>What the user's own settings say, so the Client never fights them.</summary>
    public enum UserChoice
    {
        /// <summary>Nothing set: the Client decides.</summary>
        None,
        /// <summary>PROTON_ENABLE_HIDRAW is set: the user picked the pads; the Client adds nothing.</summary>
        OwnList,
        /// <summary>PROTON_DISABLE_HIDRAW or PROTON_PREFER_SDL is on: pads go through SDL on purpose.</summary>
        Sdl,
    }

    private static bool On(string? v) => !string.IsNullOrWhiteSpace(v) && v.Trim() is not ("0" or "false" or "no" or "off");

    /// <summary>Reads the three Proton variables through <paramref name="get"/> (settings, then the process environment).</summary>
    public static UserChoice ChoiceOf(Func<string, string?> get)
    {
        if (get(EnableVar) is not null) return UserChoice.OwnList;
        if (On(get(DisableVar)) || On(get(PreferSdlVar))) return UserChoice.Sdl;
        return UserChoice.None;
    }

    /// <summary>True when any of the three variables is present at all (even "0"): the user has decided, so the Client adds nothing.</summary>
    public static bool AnySet(Func<string, string?> get) => get(EnableVar) is not null || get(DisableVar) is not null || get(PreferSdlVar) is not null;

    /// <summary>Which pad models can be handed over as raw HID: every connected node of that model has a /dev/hidraw device this
    /// user can read and write. A model with any node that hasn't is blocked (Wine's SDL layer takes it, Xbox numbering).</summary>
    public static HidrawPlan PlanFor(IEvdevSystem sys)
    {
        var groups = sys.Nodes().Where(WantsRaw).GroupBy(n => new HidrawId(n.Vid, n.Pid)).OrderBy(g => g.Key.Vid).ThenBy(g => g.Key.Pid);
        var enable = new List<HidrawId>(); var blocked = new List<HidrawId>();
        foreach (var g in groups)
            (g.All(n => sys.HidrawOpenable(n) != false) ? enable : blocked).Add(g.Key);
        return new(enable, blocked);
    }

    /// <summary>The real PC's plan; an unreadable /sys gives an empty one (nothing is added).</summary>
    public static HidrawPlan Detect()
    {
        if (!OperatingSystem.IsLinux()) return HidrawPlan.None;
        try
        {
            using var sys = new SysfsEvdevSystem { AssumeOpenable = GameFiles.HostProcess.InFlatpak };   // a Flatpak can't see the host's /dev permissions
            return PlanFor(sys);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return HidrawPlan.None; }
    }

    /// <summary>The PROTON_ENABLE_HIDRAW value for this plan, or null when there is nothing to add or the user already set any of the
    /// three variables (<paramref name="isSet"/>).</summary>
    public static string? Value(HidrawPlan plan, Func<string, bool> isSet)
    {
        if (plan.Enable.Count == 0) return null;
        if (isSet(EnableVar) || isSet(DisableVar) || isSet(PreferSdlVar)) return null;
        return string.Join(",", plan.Enable.Select(i => i.ToString()));
    }

    /// <summary>One plain line for Controls when this pad's buttons are numbered Xbox style, or null.</summary>
    public const string NoAccessNote = "Linux won't let the game open this controller directly, so its buttons use Xbox numbers here (Cross 1, Circle 2, Square 3). Allow access to its /dev/hidraw device to get the normal numbers.";
    public const string SdlNote = "Your Proton settings send this controller through SDL, so its buttons use Xbox numbers here (Cross 1, Circle 2, Square 3).";

    /// <summary>How the game will see <paramref name="n"/>: the numbering and, when it isn't the normal one, the note for Controls.</summary>
    public static (bool Raw, string? Note) Route(EvdevNode n, HidrawPlan plan, UserChoice user)
    {
        if (user == UserChoice.OwnList) return (true, null);
        if (user == UserChoice.Sdl) return (false, SdlNote);
        return plan.Blocked.Contains(new HidrawId(n.Vid, n.Pid)) ? (false, NoAccessNote) : (true, null);
    }

    /// <summary>The hidraw device of an input node, from /sys: <c>device/…/hidraw/hidrawN</c> above the input device.</summary>
    internal static string? FindHidraw(string deviceDir, string devRoot)
    {
        try
        {
            var start = new DirectoryInfo(deviceDir);
            var cur = start.ResolveLinkTarget(true) as DirectoryInfo ?? start;
            for (var i = 0; i < 5 && cur is not null; i++, cur = cur.Parent)
            {
                var h = Path.Combine(cur.FullName, "hidraw");
                if (!Directory.Exists(h)) continue;
                var name = Directory.GetDirectories(h, "hidraw*").Select(Path.GetFileName).Where(x => x is not null && x.Skip(6).All(char.IsDigit)).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
                if (name is not null) return Path.Combine(devRoot, name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private const int RamOk = 4 | 2;   // R_OK | W_OK
    [DllImport("libc", EntryPoint = "access", SetLastError = true)] private static extern int access([MarshalAs(UnmanagedType.LPStr)] string path, int mode);

    /// <summary>True when this user can read and write <paramref name="path"/> (permissions and ACLs, like open() would see them).</summary>
    internal static bool CanReadWrite(string path)
    {
        try { return OperatingSystem.IsLinux() && access(path, RamOk) == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }
}
