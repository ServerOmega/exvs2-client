using Exvs2.CardServer.Core.Game;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-21] When a fresh Client folder is missing <c>gamedata-defaults.json</c>, list earlier Client folders
/// under the same <c>_re</c> (or sibling test folders) that have it, and copy one folder's data in.
/// Never copies the game exe, hook DLLs or patch data.
/// </summary>
public static class PreviousClientData
{
    public sealed record Candidate(string Name, string Path, DateTimeOffset Written, bool HasConfig);

    public const string DefaultsName = GameTables.FileName;
    const int MaxCandidates = 30;

    public static IReadOnlyList<Candidate> Find(string? dataDir, string? exeDir = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in new[] { exeDir, dataDir, dataDir is { } d ? Path.GetDirectoryName(Path.GetFullPath(d)) : null })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            try
            {
                var cur = new DirectoryInfo(Path.GetFullPath(start));
                for (var i = 0; i < 5 && cur is not null; i++, cur = cur.Parent)
                {
                    if (string.Equals(cur.Name, "_re", StringComparison.OrdinalIgnoreCase)) { roots.Add(cur.FullName); break; }
                    if (LooksLikeClient(cur.FullName) && cur.Parent is { } p) roots.Add(p.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        var selfData = dataDir is { } dd && Directory.Exists(dd) ? Path.GetFullPath(dd) : null;
        var selfExe = exeDir is { } ed && Directory.Exists(ed) ? Path.GetFullPath(ed) : null;
        var list = new List<Candidate>();
        foreach (var root in roots)
        {
            DirectoryInfo[] kids;
            try { kids = new DirectoryInfo(root).GetDirectories(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var dir in kids)
            {
                if (!LooksLikeClient(dir.FullName)) continue;
                if (selfExe is not null && PathsEqual(dir.FullName, selfExe)) continue;
                var data = Path.Combine(dir.FullName, "data");
                if (selfData is not null && PathsEqual(data, selfData)) continue;
                var defaults = Path.Combine(data, DefaultsName);
                if (!File.Exists(defaults)) continue;
                DateTimeOffset written;
                try { written = File.GetLastWriteTimeUtc(defaults); } catch { continue; }
                list.Add(new Candidate(dir.Name, dir.FullName, written, File.Exists(Path.Combine(dir.FullName, "cardserver.json"))));
            }
        }
        return list
            .GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(c => c.Written)
            .Take(MaxCandidates)
            .ToList();
    }

    public static bool LooksLikeClient(string dir) =>
        File.Exists(Path.Combine(dir, "exvs2-client.exe")) ||
        (File.Exists(Path.Combine(dir, "cardserver.json")) && File.Exists(Path.Combine(dir, "data", DefaultsName)));

    /// <summary>
    /// Copy <c>gamedata-defaults.json</c> into the current data folder (this is what stops cabs crashing).
    /// Other data files are copied only when the destination does not already have them, so a live database is left alone.
    /// </summary>
    public static string Import(string sourceDir, string destDataDir, string? destConfigDir, IEnumerable<Candidate> allowed)
    {
        sourceDir = Path.GetFullPath(sourceDir);
        destDataDir = Path.GetFullPath(destDataDir);
        var pick = allowed.FirstOrDefault(c => PathsEqual(c.Path, sourceDir))
            ?? throw new GameFolderException("That folder isn't a previous Client in _re.");
        var srcData = Path.Combine(pick.Path, "data");
        var srcDefaults = Path.Combine(srcData, DefaultsName);
        if (!File.Exists(srcDefaults))
            throw new GameFolderException("That folder has no gamedata-defaults.json.");
        if (PathsEqual(srcData, destDataDir))
            throw new GameFolderException("That is the data folder already in use.");

        Directory.CreateDirectory(destDataDir);
        File.Copy(srcDefaults, Path.Combine(destDataDir, DefaultsName), overwrite: true);
        var destHasDb = File.Exists(Path.Combine(destDataDir, "cardserver.db"));
        var copied = CopyTree(srcData, destDataDir, overwrite: false);
        var cfgNote = "";
        var cfgDir = string.IsNullOrWhiteSpace(destConfigDir) ? Path.GetDirectoryName(destDataDir) : Path.GetFullPath(destConfigDir);
        var srcCfg = Path.Combine(pick.Path, "cardserver.json");
        if (cfgDir is not null && File.Exists(srcCfg) && !PathsEqual(pick.Path, cfgDir))
        {
            var destCfg = Path.Combine(cfgDir, "cardserver.json");
            if (!File.Exists(destCfg)) { File.Copy(srcCfg, destCfg); cfgNote = " cardserver.json was added too."; }
        }
        GameTables.ClearCache();
        if (destHasDb)
            return $"Copied gamedata-defaults.json from {pick.Name}. This Client already has a data folder, so cards and settings were left as they are. To bring those over, exit this Client, replace its data folder and cardserver.json from {pick.Name}, then start it again.{cfgNote}";
        return $"Imported data from {pick.Name} ({copied + 1} file(s), including gamedata-defaults.json).{cfgNote}";
    }

    static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "client.instance", "cardserver.db-shm", "cardserver.db-wal",
    };

    static int CopyTree(string src, string dest, bool overwrite)
    {
        Directory.CreateDirectory(dest);
        var n = 0;
        var walk = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var destRoot = Path.GetFullPath(dest);
        foreach (var dir in Directory.EnumerateDirectories(src, "*", walk))
        {
            var rel = Path.GetRelativePath(src, dir);
            if (rel.Contains("bak-import", StringComparison.OrdinalIgnoreCase) || HasDotDot(rel)) continue;
            var made = Path.GetFullPath(Path.Combine(dest, rel));
            if (!IsUnder(destRoot, made)) continue;
            Directory.CreateDirectory(made);
        }
        foreach (var file in Directory.EnumerateFiles(src, "*", walk))
        {
            var name = Path.GetFileName(file);
            if (SkipNames.Contains(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            if (file.Contains("bak-import", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals(DefaultsName, StringComparison.OrdinalIgnoreCase)) continue; // already copied
            // never copy a game or hook binary if one was misplaced in data
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("XINPUT9_1_0.dll", StringComparison.OrdinalIgnoreCase)) continue;
            try { if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue; } catch (Exception) { continue; }
            var rel = Path.GetRelativePath(src, file);
            if (HasDotDot(rel)) continue;
            var to = Path.GetFullPath(Path.Combine(dest, rel));
            if (!IsUnder(destRoot, to)) continue;
            if (!overwrite && File.Exists(to)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: overwrite);
            n++;
        }
        return n;
    }

    internal static bool HasDotDot(string rel) =>
        rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p == "..");

    static bool IsUnder(string root, string path) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static bool PathsEqual(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
