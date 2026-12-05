using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>
/// Lite Monitor (LiteMonitor.exe) reads <c>lmnfig.ini</c> next to the exe, not the game folder's file.
/// IpAddress wins over InterfaceName when both are present; we write IpAddress when we have one.
/// </summary>
public static class LmLiteConfig
{
    public const string IniName = "lmnfig.ini";
    public const string BackupTag = ".bak-lm-";

    public static string IniPath(string exePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exePath.Trim())) ?? "", IniName);

    /// <summary>Pure rewrite of a sidecar INI (or a new one). Does not touch the disk.</summary>
    public static byte[] Write(byte[]? existing, string? ip, bool subLmMode, bool cpuExclusion, bool deferShutdown)
    {
        var ini = existing is { Length: > 0 } ? IniText.Parse(existing) : IniText.Empty();
        if (!string.IsNullOrWhiteSpace(ip) && GameOptions.IsIPv4(ip.Trim())) ini.Set("config", "IpAddress", ip.Trim());
        ini.Set("config", "SubLmMode", Flag(subLmMode));
        ini.Set("config", "CpuExclusion", Flag(cpuExclusion));
        ini.Set("config", "DeferShutdown", Flag(deferShutdown));
        return ini.ToBytes();
    }

    /// <summary>Backs up the existing sidecar when it changes, then writes atomically. Returns the INI path.</summary>
    public static string ApplyToExeFolder(string exePath, string? ip, bool subLmMode, bool cpuExclusion, bool deferShutdown)
    {
        var path = IniPath(exePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[]? existing = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var next = Write(existing, ip, subLmMode, cpuExclusion, deferShutdown);
        if (existing is not null && !existing.AsSpan().SequenceEqual(next))
        {
            var bak = path + BackupTag + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            for (var i = 2; File.Exists(bak); i++) bak = path + BackupTag + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + i;
            File.Copy(path, bak);
            var dir = Path.GetDirectoryName(path)!;
            foreach (var old in Directory.GetFiles(dir, IniName + BackupTag + "*").OrderDescending().Skip(20))
                try { File.Delete(old); } catch { }
        }
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, next);
        File.Move(tmp, path, true);
        return path;
    }

    private static string Flag(bool v) => v ? "True" : "False";
}
