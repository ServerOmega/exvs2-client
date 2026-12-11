using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-09] One order for the cab list everywhere (Cabs page, Setup picker, "Cab N" labels): each main game folder first,
/// then its numbered copies (<c>_P2</c>, <c>_P3</c>, ...) in number order. Folders from different installs stay grouped, in the
/// order their first folder was added. A folder's own seat number never changes the order. Names are not special-cased:
/// "main" means the folder name has no <c>_P&lt;number&gt;</c> ending.
/// </summary>
public static class CabOrder
{
    static readonly Regex PnSuffix = new(@"_P(\d+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The last part of a folder path (the folder's own name), with no trailing slash.</summary>
    public static string Leaf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = path.Trim().TrimEnd('\\', '/');
        var i = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
        return i >= 0 ? p[(i + 1)..] : p;
    }

    /// <summary>The folder name without a <c>_P&lt;number&gt;</c> ending, and that number (0 for a main folder).</summary>
    public static (string Base, int Rank) Split(string? path)
    {
        var leaf = Leaf(path);
        var m = PnSuffix.Match(leaf);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? (leaf[..m.Index], n) : (leaf, 0);
    }

    /// <summary>True when this folder is a main folder (no <c>_P&lt;number&gt;</c> ending).</summary>
    public static bool IsMain(string? path) => Split(path).Rank == 0;

    /// <summary>A stable sort: groups by first appearance, main folder first, then the numbered copies by number.</summary>
    public static List<T> Sort<T>(IEnumerable<T> items, Func<T, string?> path)
    {
        var src = items.ToList();
        var groupFirst = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < src.Count; i++) groupFirst.TryAdd(Split(path(src[i])).Base, i);
        return src.Select((x, i) => (x, i, s: Split(path(x))))
            .OrderBy(t => groupFirst[t.s.Base]).ThenBy(t => t.s.Rank).ThenBy(t => t.i)
            .Select(t => t.x).ToList();
    }

    /// <summary>The folder Setup and the pickers start on: the first main folder in the sorted list, else the first folder.</summary>
    public static T? CabOne<T>(IEnumerable<T> sorted, Func<T, string?> path) where T : class
    {
        var l = sorted.ToList();
        return l.FirstOrDefault(x => IsMain(path(x))) ?? l.FirstOrDefault();
    }
}
