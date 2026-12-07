using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Exvs2.CardServer.Local.Input;

/// <summary>
/// Read-only Windows sources for the pad list, the same ones Windows Game Controllers (joy.cpl) uses: XInput slots,
/// WinMM joysticks, the joystick OEM registry (names) and HID device paths (IG_ = XInput pad, product strings).
/// Nothing is written; VID/PID are only used to look names up and are not shown or stored.
/// </summary>
public sealed class WindowsPadSystem : IPadSystem
{
    public bool Available => OperatingSystem.IsWindows();

    public IReadOnlyList<int> XInputSlots()
    {
        var l = new List<int>();
        if (!Available) return l;
        try { for (var i = 0; i < 4; i++) if (XInputGetCapabilities(i, 0, out _) == 0) l.Add(i); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return l;
    }

    private string? _regKey;   // WinMM's szRegKey (usually "DINPUT.DLL"), for the MediaResources lookup

    public IReadOnlyList<JoyInfo> Joysticks()
    {
        var l = new List<JoyInfo>();
        if (!Available) return l;
        try
        {
            var max = joyGetNumDevs();
            for (var i = 0; i < Math.Min(max, 16); i++)
            {
                var caps = new JoyCaps();
                if (joyGetDevCaps(i, ref caps, Marshal.SizeOf<JoyCaps>()) != 0) continue;
                var info = new JoyInfoEx { dwSize = (uint)Marshal.SizeOf<JoyInfoEx>(), dwFlags = 0xFF };
                if (joyGetPosEx(i, ref info) != 0) continue;   // not connected
                if (!string.IsNullOrWhiteSpace(caps.szRegKey)) _regKey = caps.szRegKey.Trim();
                l.Add(new JoyInfo(i, (caps.szPname ?? "").Trim(), caps.wMid, caps.wPid, (int)caps.wNumButtons, (int)caps.wNumAxes, (caps.wCaps & 0x10) != 0));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return l;
    }

    public string? JoystickOemKey(int id)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var name = $"Joystick{id + 1}OEMName";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var root = hive.OpenSubKey(@"System\CurrentControlSet\Control\MediaResources\Joystick");
                if (root is null) continue;
                var keys = _regKey is { } rk ? new[] { rk }.Concat(root.GetSubKeyNames().Where(n => n != rk)) : root.GetSubKeyNames();
                foreach (var k in keys)
                {
                    using var cur = root.OpenSubKey(k + @"\CurrentJoystickSettings");
                    if (cur?.GetValue(name) is string v && !string.IsNullOrWhiteSpace(v)) return v.Trim().TrimEnd('\0');
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    public string? OemName(string oemKey)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const string path = @"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var k = hive.OpenSubKey(path + oemKey);
                if (k?.GetValue("OEMName") is string n && !string.IsNullOrWhiteSpace(n)) return n.Trim().TrimEnd('\0');
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    /// <summary>HID joysticks and gamepads (usage page 1, usage 4 or 5: the ones the game's input hook listens to) as Raw Input
    /// lists them, with the exact device name the hook compares. Read-only; never throws.</summary>
    public IReadOnlyList<RawPadInfo> RawPads()
    {
        var l = new List<RawPadInfo>();
        if (!Available) return l;
        try
        {
            uint count = 0, size = (uint)Marshal.SizeOf<RawInputDeviceList>();
            if (GetRawInputDeviceList(null, ref count, size) != 0 || count == 0 || count > 512) return l;
            var devs = new RawInputDeviceList[count];
            var got = GetRawInputDeviceList(devs, ref count, size);
            if (got == uint.MaxValue) return l;
            for (var i = 0; i < Math.Min(got, (uint)devs.Length); i++)
            {
                if (devs[i].dwType != 2) continue;   // RIM_TYPEHID
                var info = new RidDeviceInfo { cbSize = (uint)Marshal.SizeOf<RidDeviceInfo>() };
                var isz = info.cbSize;
                if (GetRawInputDeviceInfoHid(devs[i].hDevice, 0x2000000b, ref info, ref isz) == uint.MaxValue) continue;   // RIDI_DEVICEINFO
                if (info.usUsagePage != 1 || (info.usUsage != 4 && info.usUsage != 5)) continue;
                uint nsz = 0;
                if (GetRawInputDeviceInfoName(devs[i].hDevice, 0x20000007, null, ref nsz) != 0 || nsz == 0 || nsz > 1024) continue;   // RIDI_DEVICENAME
                var buf = new byte[nsz];
                var n = GetRawInputDeviceInfoName(devs[i].hDevice, 0x20000007, buf, ref nsz);
                if (n == uint.MaxValue || n == 0) continue;
                var name = System.Text.Encoding.ASCII.GetString(buf, 0, (int)Math.Min(n, (uint)buf.Length)).TrimEnd('\0');
                if (name.Length > 0) l.Add(new RawPadInfo(name, (int)info.dwVendorId, (int)info.dwProductId));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return l;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RawInputDeviceList { public IntPtr hDevice; public uint dwType; }
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct RidDeviceInfo
    {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint dwType;
        [FieldOffset(8)] public uint dwVendorId;
        [FieldOffset(12)] public uint dwProductId;
        [FieldOffset(16)] public uint dwVersionNumber;
        [FieldOffset(20)] public ushort usUsagePage;
        [FieldOffset(22)] public ushort usUsage;
    }
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceList([Out] RawInputDeviceList[]? list, ref uint count, uint size);
    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoA")] private static extern uint GetRawInputDeviceInfoName(IntPtr device, uint command, [Out] byte[]? data, ref uint size);
    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoA")] private static extern uint GetRawInputDeviceInfoHid(IntPtr device, uint command, ref RidDeviceInfo data, ref uint size);

    private sealed record HidCache(DateTime At, IReadOnlyList<HidInfo> List);
    private volatile HidCache _hid = new(DateTime.MinValue, Array.Empty<HidInfo>());
    private readonly object _hidGate = new();

    /// <summary>HID devices with their VID/PID, product string and IG_ flag. Cached for 5 s (the page asks often).
    /// [2026-12-05 controller freeze] Asking each HID device for its product string can take seconds on a PC with many
    /// peripherals (wireless dongles, RGB, headsets). One scan runs at a time and anyone who arrives meanwhile gets the
    /// previous list; only the very first scan is waited for.</summary>
    public IReadOnlyList<HidInfo> HidDevices()
    {
        if (!Available) return Array.Empty<HidInfo>();
        var c = _hid;
        if (DateTime.UtcNow - c.At < TimeSpan.FromSeconds(5)) return c.List;
        var have = c.At != DateTime.MinValue;
        if (!Monitor.TryEnter(_hidGate, have ? 0 : Timeout.Infinite)) return c.List;
        try
        {
            c = _hid;
            if (DateTime.UtcNow - c.At < TimeSpan.FromSeconds(5)) return c.List;
            var l = ScanHid();
            _hid = new HidCache(DateTime.UtcNow, l);
            return l;
        }
        finally { Monitor.Exit(_hidGate); }
    }

    private List<HidInfo> ScanHid()
    {
        var l = new List<HidInfo>();
        try
        {
            HidD_GetHidGuid(out var guid);
            var set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x12);   // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
            if (set == new IntPtr(-1)) return l;
            try
            {
                for (uint i = 0; i < 256; i++)
                {
                    var iface = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref iface)) break;
                    var path = InterfacePath(set, ref iface);
                    if (path is null) continue;
                    var m = System.Text.RegularExpressions.Regex.Match(path, @"vid_([0-9a-f]{4})&pid_([0-9a-f]{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    int vid = Convert.ToInt32(m.Groups[1].Value, 16), pid = Convert.ToInt32(m.Groups[2].Value, 16);
                    var ig = path.Contains("&ig_", StringComparison.OrdinalIgnoreCase);
                    l.Add(new HidInfo(vid, pid, Product(path), ig));
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return l;
    }

    private static string? InterfacePath(IntPtr set, ref SpDeviceInterfaceData iface)
    {
        SetupDiGetDeviceInterfaceDetail(set, ref iface, IntPtr.Zero, 0, out var need, IntPtr.Zero);
        if (need <= 0 || need > 4096) return null;
        var buf = Marshal.AllocHGlobal(need);
        try
        {
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);   // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
            if (!SetupDiGetDeviceInterfaceDetail(set, ref iface, buf, need, out _, IntPtr.Zero)) return null;
            return Marshal.PtrToStringUni(buf + 4);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>The HID product string. Opened with no access rights (query only), so it works while the game holds the pad.</summary>
    private static string? Product(string path)
    {
        var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);   // no access, share read|write, OPEN_EXISTING
        if (h == new IntPtr(-1)) return null;
        try
        {
            var buf = new byte[256];
            if (!HidD_GetProductString(h, buf, buf.Length)) return null;
            var s = System.Text.Encoding.Unicode.GetString(buf);
            var z = s.IndexOf('\0');
            return (z >= 0 ? s[..z] : s).Trim();
        }
        finally { CloseHandle(h); }
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetCapabilities")] private static extern int XInputGetCapabilities(int dwUserIndex, int dwFlags, out XInputCaps caps);
    [StructLayout(LayoutKind.Sequential)] private struct XInputCaps { public byte Type, SubType; public ushort Flags; public ushort wButtons; public byte bLT, bRT; public short lx, ly, rx, ry; public ushort lm, rm; }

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
    private struct JoyInfoEx { public uint dwSize, dwFlags, dwXpos, dwYpos, dwZpos, dwRpos, dwUpos, dwVpos, dwButtons, dwButtonNumber, dwPOV, dwReserved1, dwReserved2; }

    [StructLayout(LayoutKind.Sequential)] private struct SpDeviceInterfaceData { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] private static extern bool HidD_GetProductString(IntPtr h, byte[] buffer, int length);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")] private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, uint index, ref SpDeviceInterfaceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
