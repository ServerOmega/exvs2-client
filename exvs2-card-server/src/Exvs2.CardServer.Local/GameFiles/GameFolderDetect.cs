using System.Text.Json;
using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>A folder that looks like an EXVS2 cab install, found next to known game locations or a previous Client.</summary>
public sealed record DetectedGameFolder(string Path, string Name, string Reason, bool Listed);

/// <summary>[2026-12-06 EXV-90] A found folder's cab and LM addresses and its card, masked to the last 4 only.</summary>
public sealed record DetectedFolderInfo(string? CabIp, string? LmIp, string? Card);

/// <summary>
/// [2026-11-30] EXV-90: find cab folders that already have vsac29_Release.exe (plus config.ini or
/// 29/testmode_pcb.json) next to common game locations, Steam libraries, sibling _P2.._Pn folders, and
/// gamefolders.json from a previous Client under _re. The user ticks which to add; nothing is added here.
/// </summary>
public static class GameFolderDetect
{
    public const int MaxResults = 40;
    public const int MaxDepth = 3;
    const int MaxVisited = 4000;

    public static IReadOnlyList<DetectedGameFolder> Find(
        IEnumerable<string> alreadyListed,
        IEnumerable<string>? extraRoots = null,
        IEnumerable<string>? previousClientDirs = null,
        IEnumerable<string>? defaultRoots = null,
        Func<string, string?>? folderProblem = null,
        IEnumerable<string>? nextToRoots = null)
    {
        var listed = new HashSet<string>((alreadyListed ?? Array.Empty<string>()).Select(Norm), StringComparer.OrdinalIgnoreCase);
        var problem = folderProblem ?? GameFolderService.FolderProblem;
        var found = new Dictionary<string, DetectedGameFolder>(StringComparer.OrdinalIgnoreCase);

        // [2026-12-01] A folder this user can't read (C:\Users\<you>\Templates and the other legacy junctions deny listing)
        // is skipped, never an error: Quick start's detect used to fail with UnauthorizedAccessException.
        void Consider(string path, string reason)
        {
            try { ConsiderOne(path, reason); }
            catch (Exception ex) when (Inaccessible(ex)) { }
        }
        void ConsiderOne(string path, string reason)
        {
            if (found.Count >= MaxResults) return;
            string full;
            try { full = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return; }
            if (!Directory.Exists(full)) return;
            if (IsHarnessOrBuildPath(full)) return;
            if (problem(full) is not null) return;
            var key = Norm(full);
            var name = Path.GetFileName(full);
            if (found.TryGetValue(key, out var cur))
            {
                if (!cur.Listed && listed.Contains(key)) found[key] = cur with { Listed = true };
                return;
            }
            found[key] = new DetectedGameFolder(full, name, reason, listed.Contains(key));
            foreach (var sib in NewCabSlots.ExistingSiblings(full, listed))
            {
                if (found.Count >= MaxResults) break;
                if (problem(sib.Path) is not null) continue;
                var sk = Norm(sib.Path);
                if (found.ContainsKey(sk)) continue;
                found[sk] = new DetectedGameFolder(sib.Path, sib.Name, "Sibling of " + name, sib.Listed || listed.Contains(sk));
            }
        }

        // [2026-12-06 EXV-90] A previous Client's list first, so those folders say where they came from.
        foreach (var dir in previousClientDirs ?? Array.Empty<string>())
        {
            foreach (var path in PathsFromPreviousClient(dir))
                Consider(path, ReasonPrevious);
        }

        // [2026-12-06 EXV-90] The folders that hold the game folders already added (a copied cab usually sits next to them).
        foreach (var root in nextToRoots ?? Array.Empty<string>())
            Walk(root, Consider, ReasonNextTo);

        foreach (var root in (defaultRoots ?? DefaultRoots()).Concat(extraRoots ?? Array.Empty<string>()))
            Walk(root, Consider, ReasonCommon);

        return found.Values
            .OrderBy(f => f.Listed ? 1 : 0)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(MaxResults)
            .ToList();
    }

    public const string ReasonCommon = "Next to a common game location";
    public const string ReasonPrevious = "Listed in a previous Client";
    public const string ReasonNextTo = "Next to your other game folders";

    static readonly Regex PnSuffix = new(@"_P\d+$", RegexOptions.CultureInvariant);

    /// <summary>[2026-12-06] The one folder Setup ticks by default: a main folder (not <c>_P2</c>..<c>_Pn</c>) when one is
    /// in the list, else the first folder. Already-listed and previous-Client folders win when several mains are found.
    /// Sibling copies and every other found folder stay unticked until the player ticks them.</summary>
    public static string? DefaultTickPath(IReadOnlyList<DetectedGameFolder> found)
    {
        if (found is null || found.Count == 0) return null;
        if (found.Count == 1) return found[0].Path;
        var mains = found.Where(f => !PnSuffix.IsMatch(f.Name ?? "")).ToList();
        var candidates = mains.Count > 0 ? mains : found.ToList();
        var pick = candidates.FirstOrDefault(f => f.Listed)
            ?? candidates.FirstOrDefault(f => f.Reason == ReasonPrevious)
            ?? candidates[0];
        return pick.Path;
    }

    /// <summary>True when Setup should tick this folder on first load.</summary>
    public static bool TickByDefault(DetectedGameFolder folder, IReadOnlyList<DetectedGameFolder> found) =>
        DefaultTickPath(found) is { } path && string.Equals(path, folder.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>[2026-12-06 EXV-90] The parent folders of the game folders already added (each once), for <c>nextToRoots</c>.</summary>
    public static IReadOnlyList<string> ParentsOf(IEnumerable<string> listed)
    {
        var r = new List<string>();
        foreach (var p in listed ?? Array.Empty<string>())
        {
            try
            {
                var full = Path.GetFullPath(p.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) r.Add(parent);
            }
            catch (Exception ex) when (Inaccessible(ex)) { }
        }
        return r.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>[2026-12-06 EXV-90] What a found folder already has: its cab and LM addresses (config.ini, lmnfig.ini) and its
    /// card masked to the last 4 characters ("•••• 1234"), or null when there is no card.ini. Read-only; never the card itself.</summary>
    public static DetectedFolderInfo Describe(string path)
    {
        Exvs2.CardServer.Local.Net.QuickFolderIn? f = null;
        try { f = ReadFolder(path, false); } catch (Exception ex) when (Inaccessible(ex)) { }
        string? card = null;
        try { card = CardIdentity.ReadFolder(path)?.Masked; } catch (Exception ex) when (Inaccessible(ex)) { }
        return new DetectedFolderInfo(Clean(f?.PcbIp), Clean(f?.LmIp), card);
        static string? Clean(string? ip) => Exvs2.CardServer.Local.Lm.LmLanPick.ParseV4(ip)?.ToString();
    }

    /// <summary>Usual places to look, on this OS. Tests pass their own roots and can skip this.</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        var roots = new List<string>();
        void Add(string? p) { if (!string.IsNullOrWhiteSpace(p)) roots.Add(p); }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); } catch { }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)); } catch { }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments)); } catch { }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)); } catch { }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)); } catch { }
        try { Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)); } catch { }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            foreach (var leaf in new[] { "Games", "Game", "SteamLibrary", "Steam", Path.Combine("Documents", "Games"), Path.Combine(".local", "share", "Steam"), Path.Combine(".steam", "steam"), Path.Combine(".steam", "root") })
                Add(Path.Combine(home, leaf));
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
                {
                    Add(d.RootDirectory.FullName);
                    Add(Path.Combine(d.RootDirectory.FullName, "Games"));
                    Add(Path.Combine(d.RootDirectory.FullName, "SteamLibrary"));
                    Add(Path.Combine(d.RootDirectory.FullName, "Steam"));
                    Add(Path.Combine(d.RootDirectory.FullName, "Program Files (x86)", "Steam"));
                }
            }
            catch (IOException) { }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(home))
            {
                Add(Path.Combine("/run/media", Path.GetFileName(home)));
                Add(Path.Combine("/media", Path.GetFileName(home)));
            }
            Add("/mnt");
        }
        foreach (var steam in roots.ToList())
            foreach (var lib in SteamLibraries(steam)) Add(lib);
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
    }

    public static IReadOnlyList<string> PathsFromPreviousClient(string clientDir)
    {
        var r = new List<string>();
        if (string.IsNullOrWhiteSpace(clientDir) || !Directory.Exists(clientDir)) return r;
        foreach (var file in new[] { Path.Combine(clientDir, "data", "gamefolders.json"), Path.Combine(clientDir, "gamefolders.json") })
        {
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("path", out var p))
                    { var s = p.GetString(); if (!string.IsNullOrWhiteSpace(s)) r.Add(s); }
                    else if (e.ValueKind == JsonValueKind.String)
                    { var s = e.GetString(); if (!string.IsNullOrWhiteSpace(s)) r.Add(s); }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return r;
    }

    static void Walk(string root, Action<string, string> consider, string reason)
    {
        string full;
        try { full = Path.GetFullPath(root); } catch { return; }
        if (!Directory.Exists(full)) return;
        var visited = 0;
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((full, 0));
        while (stack.Count > 0 && visited < MaxVisited)
        {
            var (dir, depth) = stack.Pop();
            visited++;
            consider(dir, reason);
            if (depth >= MaxDepth) continue;
            // Read the whole listing here: EnumerateDirectories is lazy, so a denied folder used to throw from the foreach
            // below (outside any catch). The legacy system junctions ("My Documents", "Templates") are not followed.
            List<string> kids;
            try { kids = Directory.EnumerateDirectories(dir, "*", SkipLinks).ToList(); }
            catch (Exception ex) when (Inaccessible(ex)) { continue; }
            foreach (var kid in kids)
            {
                var name = Path.GetFileName(kid);
                if (name.Length == 0 || name[0] == '.') continue;
                if (SkipName(name) && depth > 0) continue;
                if (IsHarnessOrBuildPath(kid)) continue;
                var nextDepth = InterestingName(name) ? depth : depth + 1;
                // Drive roots and huge folders only go one level unless the name looks like a game library.
                if (IsDriveRoot(dir) && !InterestingName(name) && depth == 0)
                {
                    if (!LibraryName(name)) continue;
                }
                stack.Push((kid, nextDepth));
            }
        }
    }

    /// <summary>Directory listing options for the scan: skip what can't be read and the system junctions (Templates, My Documents, …).</summary>
    internal static readonly EnumerationOptions SkipLinks = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.System | FileAttributes.Offline,   // the legacy profile junctions are System; a cab folder you linked yourself still counts
        ReturnSpecialDirectories = false,
    };

    /// <summary>The errors a folder we may not read (or that vanished mid-scan) throws.</summary>
    internal static bool Inaccessible(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException or NotSupportedException;

    static bool IsDriveRoot(string path)
    {
        try { var f = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); return string.Equals(f, Path.GetPathRoot(f)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    static bool LibraryName(string name) =>
        name.Equals("Games", StringComparison.OrdinalIgnoreCase) || name.Equals("Game", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Steam", StringComparison.OrdinalIgnoreCase) || name.Equals("SteamLibrary", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Program Files", StringComparison.OrdinalIgnoreCase) || name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)
        || InterestingName(name);

    static bool InterestingName(string name)
    {
        var n = name.Replace(" ", "").Replace(".", "").Replace("_", "");
        return n.Contains("EXVS", StringComparison.OrdinalIgnoreCase)
            || n.Contains("EXVSMB", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Gundam", StringComparison.OrdinalIgnoreCase)
            || n.Contains("InfiniteBoost", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Infinite_Boost".Replace("_", ""), StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(name, @"_P\d+$");
    }

    static bool SkipName(string name)
    {
        string[] skip = { "Windows", "System Volume Information", "$Recycle.Bin", "node_modules", "Proc", "sys", "dev", "proc", "tmp", "var", "usr", "bin", "sbin", "boot", "lost+found", "AppData", "Application Data", "Library", "exvs2-build" };
        return skip.Any(s => name.Equals(s, StringComparison.OrdinalIgnoreCase))
            || name.StartsWith("smoke-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Folders from this Client's own builds or test runs (for example under exvs2-build/smoke-...), not real cab installs.
    /// Auto-detect skips these so a leftover test folder is not offered as a game folder. No user-specific paths.
    /// </summary>
    public static bool IsHarnessOrBuildPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); } catch { full = path; }
        var parts = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        var seenClient = false;
        foreach (var part in parts)
        {
            if (part.Equals("exvs2-build", StringComparison.OrdinalIgnoreCase)) return true;
            if (part.StartsWith("smoke-", StringComparison.OrdinalIgnoreCase)) return true;
            if (part.Contains("Exvs2.Client", StringComparison.OrdinalIgnoreCase)
                || part.Contains("Exvs2.CardServer", StringComparison.OrdinalIgnoreCase)
                || part.Equals("exvs2-client", StringComparison.OrdinalIgnoreCase))
                seenClient = true;
            if (seenClient && (part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public static IReadOnlyList<string> SteamLibraries(string steamRoot)
    {
        var r = new List<string>();
        foreach (var vdf in new[]
        {
            Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            Path.Combine(steamRoot, "config", "libraryfolders.vdf"),
            Path.Combine(steamRoot, "libraryfolders.vdf"),
        })
        {
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s*\"([^\"]+)\""))
                {
                    var p = m.Groups[1].Value.Replace(@"\\", @"\");
                    if (!string.IsNullOrWhiteSpace(p)) r.Add(p);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return r;
    }

    static string Norm(string path)
    {
        try { return CabRunningCheck.Norm(path); }
        catch { return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
    }

    /// <summary>Read seat and IPs from a folder that may not be listed yet. Never returns card values.</summary>
    public static Exvs2.CardServer.Local.Net.QuickFolderIn ReadFolder(string path, bool listed, string? name = null)
    {
        string full;
        try { full = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { full = path; }
        var n = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(full) : name;
        byte[]? Read(string file) { try { return CabFileIo.ReadShared(file); } catch { return null; } }
        var cfgB = Read(Path.Combine(full, GameFolderService.ConfigIni));
        var lmB = Read(Path.Combine(full, GameFolderService.LmIni));
        var tmB = Read(Path.Combine(full, "29", "testmode_pcb.json"));
        var cfg = cfgB is null ? null : IniText.Parse(cfgB);
        var lm = lmB is null ? null : IniText.Parse(lmB);
        int? terminal = null;
        if (tmB is not null && TestModeFile.TryParse(tmB, out var tm, out _) && tm is not null && tm.Ints.TryGetValue(TestModeFile.NetworkIdKey, out var nid))
            terminal = (int)nid.Value + 1;
        return new Exvs2.CardServer.Local.Net.QuickFolderIn(full, n, listed, cfg?.Get("config", "IpAddress"), lm?.Get("config", "IpAddress"), cfg?.Get("config", "Server"), terminal);
    }
}
