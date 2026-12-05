using System.Net;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>[2026-11-21] Where new linked cabs go and what they get: the next free sibling folder name
/// (<c>EXVS2IB_V29_P5</c>), the next free cab IP on the main cab's network, and the next free seat (1-16).</summary>
public static class NewCabSlots
{
    public static List<string> Paths(string mainPath, IEnumerable<string> listed, int count)
    {
        mainPath = Path.GetFullPath(mainPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var taken = listed.Select(CabRunningCheck.Norm).ToHashSet();
        var parent = Path.GetDirectoryName(mainPath)!; var baseName = Path.GetFileName(mainPath);
        var m = System.Text.RegularExpressions.Regex.Match(baseName, @"^(.*)_P\d+$");
        if (m.Success) baseName = m.Groups[1].Value;
        var r = new List<string>();
        for (var j = 2; r.Count < count && j < 100; j++)
        {
            var p = Path.Combine(parent, $"{baseName}_P{j}");
            if (taken.Contains(CabRunningCheck.Norm(p))) continue;
            if (Directory.Exists(p) && Directory.EnumerateFileSystemEntries(p).Any()) continue;
            // A leftover <name>.creating does not take this name: Create/Resume removes it first.
            r.Add(p);
        }
        return r;
    }

    /// <summary>Next free addresses after <paramref name="mainIp"/> on its /24 (skips .0, .1, .254, .255 and anything used).</summary>
    public static List<string> Ips(string? mainIp, IEnumerable<string?> used, int count)
    {
        var r = new List<string>();
        if (!IPAddress.TryParse(mainIp ?? "", out var a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return r;
        var b = a.GetAddressBytes(); var start = b[3];
        var u = used.Where(x => x is not null).Select(x => x!.Trim()).ToHashSet();
        for (var k = 1; k < 254 && r.Count < count; k++)
        {
            var o = (start + k) % 256;
            if (o is 0 or 1 or 254 or 255) continue;
            var ip = $"{b[0]}.{b[1]}.{b[2]}.{o}";
            if (!u.Contains(ip)) { r.Add(ip); u.Add(ip); }
        }
        return r;
    }

    public static List<int> Seats(IEnumerable<int?> used, int count)
    {
        var u = used.OfType<int>().ToHashSet();
        return Enumerable.Range(1, 16).Where(s => !u.Contains(s)).Take(count).ToList();
    }

    /// <summary>Existing cab folders next to <paramref name="path"/>: the base folder (EXVS2IB_V29) and
    /// any <c>_P2</c>..<c>_Pn</c> siblings that already have files. Empty folders are ignored (those are free slots
    /// for Create). <see cref="Sibling.Listed"/> is true when the folder is already in the Client's folder list.</summary>
    public readonly record struct Sibling(string Path, string Name, bool Listed);

    public static List<Sibling> ExistingSiblings(string path, IEnumerable<string> listed)
    {
        var r = new List<Sibling>();
        if (string.IsNullOrWhiteSpace(path)) return r;
        string full;
        try { full = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return r; }
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent)) return r;
        var baseName = Path.GetFileName(full);
        var m = System.Text.RegularExpressions.Regex.Match(baseName, @"^(.*)_P\d+$");
        if (m.Success) baseName = m.Groups[1].Value;
        var taken = listed.Select(CabRunningCheck.Norm).ToHashSet();
        IEnumerable<string> Names()
        {
            yield return baseName;
            for (var j = 2; j < 100; j++) yield return $"{baseName}_P{j}";
        }
        foreach (var n in Names())
        {
            var p = Path.Combine(parent, n);
            if (!Directory.Exists(p)) continue;
            try { if (!Directory.EnumerateFileSystemEntries(p).Any()) continue; } catch { continue; }
            r.Add(new Sibling(p, n, taken.Contains(CabRunningCheck.Norm(p))));
        }
        return r;
    }
}
