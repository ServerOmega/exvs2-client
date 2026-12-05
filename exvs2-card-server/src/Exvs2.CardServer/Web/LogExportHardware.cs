using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Hardware and environment lines for a log-export system-info file. Every lookup is best-effort: a miss becomes
/// "unknown", and a throw never fails the export. No serial numbers, MACs, IPs, user names or card ids.
/// </summary>
public static class LogExportHardware
{
    public const string Unknown = "unknown";

    /// <summary>Test seam: when set, <see cref="Collect"/> returns this snapshot instead of probing the machine.</summary>
    public static Func<HardwareSnapshot>? SnapshotOverride { get; set; }

    /// <summary>Test seam: replace CIM / helper process output (Windows PowerShell or Linux lspci/glxinfo).</summary>
    public static Func<string, IReadOnlyList<string>, int, string?>? RunOverride { get; set; }

    public const int CommandTimeoutMs = 2500;

    public sealed record DisplayInfo(string Resolution, string Refresh, string Hdr);
    public sealed record DiskInfo(string Drive, string Free, string? Total);
    public sealed record HardwareSnapshot(
        string Cpu,
        string Gpu,
        string Ram,
        string Os,
        IReadOnlyList<DisplayInfo> Displays,
        IReadOnlyList<DiskInfo> Disks,
        string DotNet,
        string Network,
        string? Distro,
        string? Kernel,
        string? Mesa);

    public static HardwareSnapshot Collect(IEnumerable<string>? folderPaths = null)
    {
        if (SnapshotOverride is { } o)
        {
            try { return o(); }
            catch { return Blank(); }
        }
        try { return Probe(folderPaths ?? Array.Empty<string>()); }
        catch { return Blank(); }
    }

    public static HardwareSnapshot Blank() => new(
        Unknown, Unknown, Unknown, Unknown, Array.Empty<DisplayInfo>(), Array.Empty<DiskInfo>(),
        Unknown, Unknown, null, null, null);

    static HardwareSnapshot Probe(IEnumerable<string> folderPaths)
    {
        var cpu = Try(CpuText);
        var gpu = Try(GpuText);
        var ram = Try(RamText);
        var os = Try(OsText);
        var displays = TryList(Displays);
        var disks = TryList(() => Disks(folderPaths));
        var dotnet = Try(DotNetText);
        var network = Try(NetworkText);
        string? distro = null, kernel = null, mesa = null;
        if (OperatingSystem.IsLinux())
        {
            distro = Try(LinuxDistro);
            kernel = Try(LinuxKernel);
            mesa = Try(LinuxMesa);
        }
        return new HardwareSnapshot(cpu, gpu, ram, os, displays, disks, dotnet, network, distro, kernel, mesa);
    }

    public static void Append(StringBuilder sb, HardwareSnapshot h)
    {
        sb.AppendLine("Hardware:");
        sb.AppendLine("  CPU: " + OrUnknown(h.Cpu));
        sb.AppendLine("  GPU: " + OrUnknown(h.Gpu));
        sb.AppendLine("  RAM: " + OrUnknown(h.Ram));
        sb.AppendLine("  OS edition: " + OrUnknown(h.Os));
        if (!string.IsNullOrWhiteSpace(h.Distro)) sb.AppendLine("  Distro: " + h.Distro);
        if (!string.IsNullOrWhiteSpace(h.Kernel)) sb.AppendLine("  Kernel: " + h.Kernel);
        if (!string.IsNullOrWhiteSpace(h.Mesa)) sb.AppendLine("  Mesa / driver: " + h.Mesa);
        sb.AppendLine("  .NET: " + OrUnknown(h.DotNet));
        sb.AppendLine("  Network: " + OrUnknown(h.Network));
        sb.AppendLine("  Displays:");
        if (h.Displays.Count == 0) sb.AppendLine("    " + Unknown);
        else
        {
            var n = 1;
            foreach (var d in h.Displays)
            {
                var hdr = string.IsNullOrWhiteSpace(d.Hdr) || d.Hdr == Unknown ? "HDR unknown" : "HDR " + d.Hdr;
                sb.AppendLine("    " + n + ": " + OrUnknown(d.Resolution) + " @ " + OrUnknown(d.Refresh) + ", " + hdr);
                n++;
            }
        }
        sb.AppendLine("  Disk:");
        if (h.Disks.Count == 0) sb.AppendLine("    " + Unknown);
        else foreach (var d in h.Disks)
        {
            var label = (d.Drive ?? "").Trim();
            var sep = label.EndsWith(':') ? " " : ": ";
            sb.AppendLine("    " + label + sep + d.Free + (string.IsNullOrWhiteSpace(d.Total) ? "" : " free of " + d.Total));
        }
    }

    public static string OrUnknown(string? s) => string.IsNullOrWhiteSpace(s) ? Unknown : s.Trim();

    static string Try(Func<string?> f)
    {
        try { return OrUnknown(f()); }
        catch { return Unknown; }
    }

    static IReadOnlyList<T> TryList<T>(Func<IReadOnlyList<T>> f)
    {
        try { return f() ?? Array.Empty<T>(); }
        catch { return Array.Empty<T>(); }
    }

    static string CpuText()
    {
        if (OperatingSystem.IsWindows())
        {
            var name = ReadReg(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
            var cim = WindowsCim();
            var cores = Cims(cim, "cpu", "NumberOfCores");
            var threads = Cims(cim, "cpu", "NumberOfLogicalProcessors");
            if (string.IsNullOrWhiteSpace(name)) name = Cims(cim, "cpu", "Name");
            if (string.IsNullOrWhiteSpace(threads)) threads = Environment.ProcessorCount.ToString();
            if (string.IsNullOrWhiteSpace(name)) name = Unknown;
            var bits = new List<string>();
            if (!string.IsNullOrWhiteSpace(cores) && cores != Unknown) bits.Add(cores + " cores");
            if (!string.IsNullOrWhiteSpace(threads) && threads != Unknown) bits.Add(threads + " threads");
            return bits.Count == 0 ? name : name + " (" + string.Join(", ", bits) + ")";
        }
        var model = LinuxCpuModel();
        var (coresL, threadsL) = LinuxCpuCounts();
        var t = threadsL > 0 ? threadsL : Environment.ProcessorCount;
        var bitsL = new List<string>();
        if (coresL > 0) bitsL.Add(coresL + " cores");
        if (t > 0) bitsL.Add(t + " threads");
        return bitsL.Count == 0 ? OrUnknown(model) : OrUnknown(model) + " (" + string.Join(", ", bitsL) + ")";
    }

    static string GpuText()
    {
        if (OperatingSystem.IsWindows())
        {
            var cim = WindowsCim();
            var names = CimArray(cim, "gpus", "Name");
            var drivers = CimArray(cim, "gpus", "DriverVersion");
            if (names.Count == 0) return Unknown;
            var parts = new List<string>();
            for (var i = 0; i < names.Count; i++)
            {
                var n = names[i];
                if (string.IsNullOrWhiteSpace(n)) continue;
                var d = i < drivers.Count ? drivers[i] : "";
                parts.Add(string.IsNullOrWhiteSpace(d) ? n : n + " (driver " + d + ")");
            }
            return parts.Count == 0 ? Unknown : string.Join("; ", parts);
        }
        var pci = Run("lspci", new[] { "-nn" });
        if (!string.IsNullOrWhiteSpace(pci))
        {
            var gpus = new List<string>();
            foreach (var line in pci.Split('\n'))
            {
                var l = line.Trim();
                if (l.Length == 0) continue;
                if (!(l.Contains("VGA compatible", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("3D controller", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("Display controller", StringComparison.OrdinalIgnoreCase))) continue;
                var i = l.IndexOf(": ", StringComparison.Ordinal);
                gpus.Add(i >= 0 ? l[(i + 2)..].Trim() : l);
            }
            if (gpus.Count > 0) return string.Join("; ", gpus);
        }
        return Unknown;
    }

    static string RamText()
    {
        if (OperatingSystem.IsWindows())
        {
            if (WindowsMemory(out var total, out var avail) && total > 0)
                return Bytes(total) + " total, " + Bytes(avail) + " available";
            var cim = WindowsCim();
            var t = Cims(cim, "cs", "TotalPhysicalMemory");
            var f = Cims(cim, "os", "FreePhysicalMemory"); // KB
            if (ulong.TryParse(t, out var tb) && tb > 0)
            {
                var free = ulong.TryParse(f, out var kb) ? kb * 1024UL : 0;
                return Bytes(tb) + " total" + (free > 0 ? ", " + Bytes(free) + " available" : "");
            }
            return Unknown;
        }
        var mem = ReadFile("/proc/meminfo");
        if (string.IsNullOrEmpty(mem)) return Unknown;
        var totalKb = MemKb(mem, "MemTotal:");
        var availKb = MemKb(mem, "MemAvailable:");
        if (totalKb is null) return Unknown;
        return Bytes(totalKb.Value * 1024) + " total" + (availKb is { } a ? ", " + Bytes(a * 1024) + " available" : "");
    }

    static string OsText()
    {
        if (OperatingSystem.IsWindows())
        {
            var caption = ReadReg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName")
                ?? Cims(WindowsCim(), "os", "Caption");
            var display = ReadReg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");
            var build = ReadReg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild")
                ?? Cims(WindowsCim(), "os", "BuildNumber");
            var ubr = ReadReg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR");
            if (string.IsNullOrWhiteSpace(caption)) caption = RuntimeInformation.OSDescription;
            var extra = new List<string>();
            if (!string.IsNullOrWhiteSpace(display)) extra.Add(display);
            if (!string.IsNullOrWhiteSpace(build))
                extra.Add("build " + build + (!string.IsNullOrWhiteSpace(ubr) ? "." + ubr : ""));
            return extra.Count == 0 ? OrUnknown(caption) : caption + " (" + string.Join(", ", extra) + ")";
        }
        var pretty = LinuxDistro();
        var kernel = LinuxKernel();
        if (pretty == Unknown && kernel == Unknown) return RuntimeInformation.OSDescription;
        if (pretty == Unknown) return "Linux " + kernel;
        if (kernel == Unknown) return pretty;
        return pretty + " (kernel " + kernel + ")";
    }

    static IReadOnlyList<DisplayInfo> Displays()
    {
        if (OperatingSystem.IsWindows())
        {
            var cim = WindowsCim();
            var w = CimArray(cim, "gpus", "CurrentHorizontalResolution");
            var h = CimArray(cim, "gpus", "CurrentVerticalResolution");
            var r = CimArray(cim, "gpus", "CurrentRefreshRate");
            var list = new List<DisplayInfo>();
            var n = Math.Max(w.Count, Math.Max(h.Count, r.Count));
            for (var i = 0; i < n; i++)
            {
                var ww = i < w.Count ? w[i] : "";
                var hh = i < h.Count ? h[i] : "";
                var rr = i < r.Count ? r[i] : "";
                if ((ww is "" or "0") && (hh is "" or "0")) continue;
                var res = (ww is "" or "0" || hh is "" or "0") ? Unknown : ww + "x" + hh;
                var hz = rr is "" or "0" ? Unknown : rr + " Hz";
                list.Add(new DisplayInfo(res, hz, Unknown));
            }
            return list;
        }
        return LinuxDisplays();
    }

    static IReadOnlyList<DiskInfo> Disks(IEnumerable<string> folderPaths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<DiskInfo>();
        foreach (var p in folderPaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            try
            {
                var full = Path.GetFullPath(p);
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrWhiteSpace(root)) continue;
                var key = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (key.Length == 0) key = root;
                if (!seen.Add(key)) continue;
                var d = new DriveInfo(root);
                if (!d.IsReady) { list.Add(new DiskInfo(LabelDrive(root), Unknown, null)); continue; }
                list.Add(new DiskInfo(LabelDrive(root), Bytes((ulong)Math.Max(0, d.AvailableFreeSpace)), Bytes((ulong)Math.Max(0, d.TotalSize))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return list;
    }

    static string LabelDrive(string root)
    {
        var s = root.Trim();
        if (s.Length == 2 && s[1] == ':') return s;
        s = s.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrEmpty(s) ? root : LogExportRedactor.UserPath(s);
    }

    static string DotNetText()
    {
        var fw = RuntimeInformation.FrameworkDescription?.Trim();
        var ver = Environment.Version.ToString();
        if (string.IsNullOrWhiteSpace(fw)) return string.IsNullOrWhiteSpace(ver) ? Unknown : ver;
        if (fw.Contains(ver, StringComparison.Ordinal)) return fw;
        return fw + " (" + ver + ")";
    }

    static string NetworkText()
    {
        var types = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up) continue;
            if (n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var label = n.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit
                    or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx
                    or NetworkInterfaceType.GigabitEthernet => "Ethernet",
                NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                NetworkInterfaceType.Ppp => "PPP",
                _ => n.NetworkInterfaceType.ToString(),
            };
            if (seen.Add(label)) types.Add(label);
        }
        return types.Count == 0 ? Unknown : string.Join(", ", types);
    }

    static string LinuxDistro()
    {
        var text = ReadFile("/etc/os-release") ?? ReadFile("/usr/lib/os-release");
        if (string.IsNullOrEmpty(text)) return Unknown;
        foreach (var line in text.Split('\n'))
        {
            var s = line.Trim();
            if (s.StartsWith("PRETTY_NAME=", StringComparison.OrdinalIgnoreCase))
                return Unquote(s["PRETTY_NAME=".Length..]);
        }
        return Unknown;
    }

    static string LinuxKernel()
    {
        var v = ReadFile("/proc/sys/kernel/osrelease");
        return string.IsNullOrWhiteSpace(v) ? Unknown : v.Trim();
    }

    static string? LinuxMesa()
    {
        var g = Run("glxinfo", new[] { "-B" });
        if (string.IsNullOrWhiteSpace(g)) return null;
        string? renderer = null, version = null;
        foreach (var line in g.Split('\n'))
        {
            var s = line.Trim();
            if (s.StartsWith("OpenGL renderer string:", StringComparison.OrdinalIgnoreCase))
                renderer = s["OpenGL renderer string:".Length..].Trim();
            else if (s.StartsWith("OpenGL version string:", StringComparison.OrdinalIgnoreCase))
                version = s["OpenGL version string:".Length..].Trim();
        }
        if (renderer is null && version is null) return null;
        if (renderer is null) return version;
        if (version is null) return renderer;
        return renderer + " (" + version + ")";
    }

    static string? LinuxCpuModel()
    {
        var t = ReadFile("/proc/cpuinfo");
        if (string.IsNullOrEmpty(t)) return null;
        foreach (var key in new[] { "model name", "Hardware", "cpu model" })
            foreach (var line in t.Split('\n'))
                if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    var i = line.IndexOf(':');
                    if (i >= 0) return line[(i + 1)..].Trim();
                }
        return null;
    }

    static (int Cores, int Threads) LinuxCpuCounts()
    {
        var t = ReadFile("/proc/cpuinfo");
        if (string.IsNullOrEmpty(t)) return (0, Environment.ProcessorCount);
        var threads = 0;
        var cores = 0;
        foreach (var line in t.Split('\n'))
        {
            if (line.StartsWith("processor", StringComparison.OrdinalIgnoreCase)) threads++;
            if (line.StartsWith("cpu cores", StringComparison.OrdinalIgnoreCase) && cores == 0)
            {
                var i = line.IndexOf(':');
                if (i >= 0 && int.TryParse(line[(i + 1)..].Trim(), out var n)) cores = n;
            }
        }
        return (cores, threads);
    }

    static IReadOnlyList<DisplayInfo> LinuxDisplays()
    {
        var list = new List<DisplayInfo>();
        try
        {
            foreach (var card in Directory.Exists("/sys/class/drm") ? Directory.EnumerateDirectories("/sys/class/drm") : Array.Empty<string>())
            {
                var name = Path.GetFileName(card);
                if (name.StartsWith("card", StringComparison.Ordinal) && !name.Contains('-')) continue; // skip the card itself, use connectors
                var status = ReadFile(Path.Combine(card, "status"));
                if (!string.Equals((status ?? "").Trim(), "connected", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(card, "status"))) continue;
                var modes = ReadFile(Path.Combine(card, "modes"));
                if (string.IsNullOrWhiteSpace(modes)) continue;
                var mode = modes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(mode)) continue;
                list.Add(new DisplayInfo(mode, Unknown, Unknown));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }

    static string Bytes(ulong n)
    {
        const double Gb = 1024d * 1024d * 1024d;
        var g = n / Gb;
        if (g >= 10) return Math.Round(g).ToString("0") + " GB";
        if (g >= 1) return g.ToString("0.0") + " GB";
        var m = n / (1024d * 1024d);
        return m >= 1 ? Math.Round(m).ToString("0") + " MB" : n + " B";
    }

    static ulong? MemKb(string mem, string key)
    {
        foreach (var line in mem.Split('\n'))
        {
            if (!line.StartsWith(key, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = line[key.Length..].Trim();
            var i = rest.IndexOf(' ');
            var num = i < 0 ? rest : rest[..i];
            if (ulong.TryParse(num, out var v)) return v;
        }
        return null;
    }

    static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1];
        return s;
    }

    static string? ReadFile(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    static string? ReadReg(string subkey, string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subkey);
            var v = k?.GetValue(name)?.ToString();
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
        catch { return null; }
    }

    static string? Run(string file, IReadOnlyList<string> args)
    {
        if (RunOverride is { } o)
        {
            try { return o(file, args, CommandTimeoutMs); }
            catch { return null; }
        }
        return HostProcess.Run(file, args, CommandTimeoutMs);
    }

    static JsonElement? _cim;
    static bool _cimTried;

    [SupportedOSPlatform("windows")]
    static JsonElement? WindowsCim()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (_cimTried) return _cim;
        _cimTried = true;
        try
        {
            const string script =
                "$p=Get-CimInstance Win32_Processor | Select-Object -First 1 Name,NumberOfCores,NumberOfLogicalProcessors;" +
                "$v=@(Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate);" +
                "$c=Get-CimInstance Win32_ComputerSystem | Select-Object TotalPhysicalMemory;" +
                "$o=Get-CimInstance Win32_OperatingSystem | Select-Object Caption,BuildNumber,Version,FreePhysicalMemory;" +
                "@{cpu=$p;gpus=$v;cs=$c;os=$o} | ConvertTo-Json -Compress -Depth 5";
            var text = Run("powershell", new[] { "-NoProfile", "-NonInteractive", "-Command", script });
            if (string.IsNullOrWhiteSpace(text)) { _cim = null; return null; }
            using var doc = JsonDocument.Parse(text.Trim());
            _cim = doc.RootElement.Clone();
            return _cim;
        }
        catch { _cim = null; return null; }
    }

    /// <summary>Reset cached CIM data (tests).</summary>
    public static void ResetCache() { _cim = null; _cimTried = false; }

    static string? Cims(JsonElement? root, string obj, string prop)
    {
        if (root is not { } r || r.ValueKind != JsonValueKind.Object) return null;
        if (!r.TryGetProperty(obj, out var o) || o.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (o.ValueKind == JsonValueKind.Array) o = o.GetArrayLength() > 0 ? o[0] : default;
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(prop, out var p)) return null;
        return JsonString(p);
    }

    static List<string> CimArray(JsonElement? root, string obj, string prop)
    {
        var list = new List<string>();
        if (root is not { } r || r.ValueKind != JsonValueKind.Object) return list;
        if (!r.TryGetProperty(obj, out var o)) return list;
        if (o.ValueKind == JsonValueKind.Object)
        {
            if (o.TryGetProperty(prop, out var p) && JsonString(p) is { } s) list.Add(s);
            return list;
        }
        if (o.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in o.EnumerateArray())
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var p) && JsonString(p) is { } s)
                list.Add(s);
        return list;
    }

    static string? JsonString(JsonElement p) => p.ValueKind switch
    {
        JsonValueKind.String => p.GetString(),
        JsonValueKind.Number => p.ToString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx st);

    [SupportedOSPlatform("windows")]
    static bool WindowsMemory(out ulong total, out ulong avail)
    {
        total = 0; avail = 0;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var st = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref st)) return false;
            total = st.TotalPhys;
            avail = st.AvailPhys;
            return total > 0;
        }
        catch { return false; }
    }
}
