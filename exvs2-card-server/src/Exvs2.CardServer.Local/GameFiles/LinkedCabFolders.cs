using System.Diagnostics;
using System.Globalization;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Makes, checks and removes directory links (NTFS junctions on Windows, symlinks elsewhere).</summary>
public interface IDirLinker
{
    void Create(string link, string target);
    /// <summary>The target if <paramref name="path"/> is a directory link, otherwise null.</summary>
    string? TargetOf(string path);
    /// <summary>Removes the link itself, never what it points to.</summary>
    void Remove(string link);
}

/// <summary>
/// Junctions on Windows (<c>mklink /J</c>: no admin, no Developer Mode, local NTFS only); directory symlinks elsewhere
/// (Linux/Wine, tests). The link is read back after creation and removed again if it doesn't point where asked.
/// </summary>
public sealed class DefaultDirLinker : IDirLinker
{
    // cmd.exe would expand or split on these; game paths never need them.
    private static readonly char[] CmdUnsafe = { '"', '%', '^', '&', '|', '<', '>', '!', '\n', '\r' };

    public void Create(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            if (link.IndexOfAny(CmdUnsafe) >= 0 || target.IndexOfAny(CmdUnsafe) >= 0)
                throw new GameFolderException("The folder path has a character a junction can't be made with (\" % ^ & | < > !). Rename the folder first.");
            if (link.EndsWith('\\') || target.EndsWith('\\') || link.EndsWith('/') || target.EndsWith('/'))
                throw new GameFolderException("The folder path ends with a slash, so a junction can't be made. Rename the folder first.");
            // Arguments (not ArgumentList): ArgumentList would quote the whole mklink string and escape the path
            // quotes into the path, which Windows then rejects as a badly formatted name.
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, Arguments = JunctionArguments(link, target) };
            using var p = Process.Start(psi) ?? throw new GameFolderException("Couldn't start cmd.exe to make the junction.");
            var err = p.StandardError.ReadToEnd(); p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } throw new GameFolderException("Making the junction timed out."); }
            if (p.ExitCode != 0) throw new GameFolderException("Windows refused the junction: " + err.Trim());
        }
        else Directory.CreateSymbolicLink(link, target);
        var got = TargetOf(link);
        if (got is null || !LinkedCabFolders.SamePath(got, target))
        {
            try { if (got is not null) Remove(link); } catch { }
            throw new GameFolderException("The link was made but doesn't point at the main folder; it was removed again.");
        }
    }

    public string? TargetOf(string path)
    {
        // LinkTarget also answers for a link whose target is gone (broken), where Exists is false.
        string? t;
        try { t = new DirectoryInfo(path).LinkTarget; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (t is null) return null;
        if (t.StartsWith(@"\??\", StringComparison.Ordinal)) t = t[4..];
        return Path.IsPathRooted(t) ? t : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, t));
    }

    public void Remove(string link)
    {
        if (TargetOf(link) is null) throw new GameFolderException($"{Path.GetFileName(link)} isn't a link; refusing to delete it.");
        try { Directory.Delete(link, recursive: false); }   // removes the junction/symlink only
        catch (IOException) when (!OperatingSystem.IsWindows()) { File.Delete(link); }   // a broken symlink on Linux
    }

    /// <summary>cmd.exe arguments for <c>mklink /J</c>. Paths are quoted; callers must already reject cmd-unsafe characters.</summary>
    public static string JunctionArguments(string link, string target) =>
        "/d /c mklink /J \"" + link + "\" \"" + target + "\"";
}

/// <summary>
/// "Linked cab folders": a cab folder with its own small per-cab files (exe, dlls, ini, the 29\ save folder) and
/// junctions for the big read-only folders (<c>data</c>, <c>mods</c>) that point at the main game folder, so 4 cabs
/// take about 1x the game instead of 4x. Every step is previewed first; nothing in the main folder is ever written.
/// </summary>
public sealed class LinkedCabFolders
{
    /// <summary>Folders shared through a link. The game only reads them during play (mtimes on the user's PC show
    /// writes only from the mod manager / asset tools, never from a match).</summary>
    public static readonly string[] SharedDirs = { "data", "mods" };

    /// <summary>Main-folder-only things never copied into a cab folder: tools, backups, research, the card server, and the Linux Wine/Proton prefix
    /// (<c>.exvs2-prefix</c>: it is the main cab's own, a copy loses its symbolic links and breaks, and each cab makes its own at its first start).</summary>
    public static readonly string[] SkipDirs = { "_re", "backup_mods", "backup_traduccion", "server", "extracted", "traduccion_imagenes", ".exvs2-prefix" };
    public static readonly string[] SkipFiles = { "EXVSIB_Mod_Manager.exe", "SnowLauncher.exe", "SnowLauncher_English.exe", "SnowLauncher.ini", "install_history.log", "tap-windows-9.24.7-I601.exe", "xinput-hook.log" };

    /// <summary>Inside the 29\ save folder: replays and their backups stay with the cab that recorded them.</summary>
    public static bool SkipSaveDir(string name) =>
        name.StartsWith("replay_", StringComparison.OrdinalIgnoreCase) || name.Contains("_backup", StringComparison.OrdinalIgnoreCase);

    /// <summary>Backup copies the Client and tools leave next to config files.</summary>
    public static bool IsBackupFile(string name) =>
        name.Contains(".bak", StringComparison.OrdinalIgnoreCase) || name.Contains(".before-", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".1lm", StringComparison.OrdinalIgnoreCase) || name.Contains("-backup", StringComparison.OrdinalIgnoreCase);

    public const string ExeName = "vsac29_Release.exe";
    public const string CreatingSuffix = ".creating";
    public const string BeforeLinkTag = ".before-link-";

    public enum Kind { Copy, MakeDir, Link, MoveAside, NewCard }
    public sealed record Step(Kind Kind, string RelPath, long Bytes, string? Target = null);
    public sealed record Plan(string Main, string Cab, bool Convert, IReadOnlyList<Step> Steps, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes)
    {
        public bool Ok => Problems.Count == 0;
        public long CopyBytes => Steps.Where(s => s.Kind == Kind.Copy).Sum(s => s.Bytes);
        public long SharedBytes => Steps.Where(s => s.Kind == Kind.Link).Sum(s => s.Bytes);
        /// <summary>Space given back by a conversion once the moved-aside folders are deleted.</summary>
        public long FreedLaterBytes => Steps.Where(s => s.Kind == Kind.MoveAside).Sum(s => s.Bytes);
    }
    public sealed record LinkStatus(string Name, string State, string? Target);

    private readonly IDirLinker _links;
    private readonly ICabRunningCheck _running;
    private readonly Func<DateTime> _now;

    public LinkedCabFolders(IDirLinker? links = null, ICabRunningCheck? running = null, Func<DateTime>? now = null)
    { _links = links ?? new DefaultDirLinker(); _running = running ?? new CabRunningCheck(); _now = now ?? (() => DateTime.Now); }

    public static bool SamePath(string a, string b) => CabRunningCheck.SameFolder(a, b);
    private static bool Inside(string child, string parent) => CabRunningCheck.IsUnder(parent, child);

    /// <summary>Link/unlink is blocked while the cab exe or any other program from this folder (including the LM) is running.</summary>
    private string? Busy(string folder) => _running.RunningIn(folder) ?? CabRunningCheck.ProgramRunningFrom(folder);

    /// <summary>
    /// Dry run. New cab folder (<paramref name="cab"/> missing or empty): copy the small files and link the shared
    /// folders. Existing full copy (<paramref name="cab"/> has its own <c>data</c>): only when its shared folders match
    /// the main folder file-for-file (relative path + size), move them aside to <c>data.before-link-…</c> and link.
    /// </summary>
    public Plan Preview(string main, string cab)
    {
        var problems = new List<string>(); var notes = new List<string>(); var steps = new List<Step>();
        main = Path.GetFullPath(main); cab = Path.GetFullPath(cab);
        if (!Directory.Exists(main)) problems.Add("The main game folder doesn't exist.");
        else
        {
            if (!File.Exists(Path.Combine(main, ExeName))) problems.Add($"The main folder has no {ExeName}.");
            if (!Directory.Exists(Path.Combine(main, "data"))) problems.Add("The main folder has no data folder.");
            foreach (var d in SharedDirs)
                if (_links.TargetOf(Path.Combine(main, d)) is not null) problems.Add($"The main folder's {d} is itself a link. Pick the folder that really holds the game files.");
        }
        if (SamePath(main, cab)) problems.Add("The cab folder is the main folder.");
        else if (Inside(cab, main) || Inside(main, cab)) problems.Add("One folder is inside the other. Put the cab folder next to the main folder.");
        if (OperatingSystem.IsWindows())
        {
            var r1 = Path.GetPathRoot(main); var r2 = Path.GetPathRoot(cab);
            try
            {
                if (r1 is not null && new DriveInfo(r1).DriveFormat != "NTFS") problems.Add("Junctions need the main folder on an NTFS drive.");
                if (r2 is not null && new DriveInfo(r2).DriveFormat != "NTFS") problems.Add("Junctions need the cab folder on an NTFS drive.");
                if (r1 is not null && r1.StartsWith(@"\\", StringComparison.Ordinal)) problems.Add("The main folder is on a network share; junctions need a local drive.");
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { problems.Add("Couldn't read the drive type."); }
        }
        if (Busy(main) is { } why1) problems.Add("Main folder: " + why1);
        if (Directory.Exists(cab) && Busy(cab) is { } why2) problems.Add("Cab folder: " + why2);
        if (Directory.Exists(cab + CreatingSuffix))
            notes.Add($"A half-made {Path.GetFileName(cab)}{CreatingSuffix} folder is left from an earlier try. Create will remove it first (your real cab folders are not touched).");
        if (problems.Count > 0) return new(main, cab, false, steps, problems, notes);

        if (Directory.Exists(cab) && Directory.EnumerateFileSystemEntries(cab).Any())
        {

            if (!File.Exists(Path.Combine(cab, ExeName))) problems.Add($"The cab folder isn't empty and has no {ExeName}. Pick an empty folder or a full cab copy.");
            foreach (var d in SharedDirs)
            {
                var cd = Path.Combine(cab, d); var md = Path.Combine(main, d);
                if (_links.TargetOf(cd) is { } t)
                {
                    if (SamePath(t, md)) notes.Add($"{d} is already linked to the main folder.");
                    else problems.Add($"{d} is a link to another folder ({t}).");
                    continue;
                }
                if (!Directory.Exists(md)) continue;
                if (!Directory.Exists(cd)) { steps.Add(new(Kind.Link, d, DirBytes(md), md)); continue; }
                var diff = FirstDifference(md, cd);
                if (diff is not null) { problems.Add($"The cab's {d} folder isn't the same as the main folder's ({diff}). Linking would change this cab's game files, so it's left alone."); continue; }
                var bytes = DirBytes(cd);
                steps.Add(new(Kind.MoveAside, d, bytes, d + BeforeLinkTag + Stamp()));
                steps.Add(new(Kind.Link, d, bytes, md));
            }
            if (problems.Count == 0 && steps.Count > 0)
                notes.Add("The cab's own copies are moved aside, not deleted. Delete the .before-link folders yourself after a match works.");
            return new(main, cab, true, steps, problems, notes);
        }

        // New cab folder.
        foreach (var e in new DirectoryInfo(main).EnumerateFileSystemInfos())
        {
            if (e is DirectoryInfo di)
            {
                if (SharedDirs.Contains(di.Name, StringComparer.OrdinalIgnoreCase)) { steps.Add(new(Kind.Link, di.Name, DirBytes(di.FullName), di.FullName)); continue; }
                if (SkipDirs.Contains(di.Name, StringComparer.OrdinalIgnoreCase)) continue;
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) { notes.Add($"{di.Name} is a link in the main folder and was skipped."); continue; }
                AddTree(steps, main, di, di.Name == "29");
            }
            else if (e is FileInfo fi && !SkipFiles.Contains(fi.Name, StringComparer.OrdinalIgnoreCase) && !IsBackupFile(fi.Name)
                     && !fi.Name.Equals(CardIdentity.FileName, StringComparison.OrdinalIgnoreCase))
                steps.Add(new(Kind.Copy, fi.Name, fi.Length));
        }
        // [2026-11-30] Never copy or write card.ini. A Client-owned card is minted when the folder is added to the Client.
        notes.Add($"{ExeName} is a real copy, so exe patches stay per cab (the patcher writes a new file and swaps it in).");
        notes.Add("The new folder's card.ini is left uncreated, so the main cab's card is never copied. The Client gives this cab its own card in Client storage when the folder is added. config.ini and 29\\testmode_pcb.json are copied from the main cab; the page then gives the new cab its own IP, seat and serial.");
        return new(main, cab, false, steps, problems, notes);
    }

    private static void AddTree(List<Step> steps, string root, DirectoryInfo dir, bool saveFolder)
    {
        steps.Add(new(Kind.MakeDir, Path.GetRelativePath(root, dir.FullName), 0));
        foreach (var e in dir.EnumerateFileSystemInfos())
        {
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (e is DirectoryInfo sub)
            {
                if (saveFolder && SkipSaveDir(sub.Name)) { steps.Add(new(Kind.MakeDir, Path.GetRelativePath(root, sub.FullName), 0)); continue; }
                AddTree(steps, root, sub, false);
            }
            else if (e is FileInfo f && !IsBackupFile(f.Name)) steps.Add(new(Kind.Copy, Path.GetRelativePath(root, f.FullName), f.Length));
        }
    }

    /// <summary>Runs a plan. New folders are built in <c>cab.creating</c> and renamed at the end, so a failure leaves no
    /// half cab; conversions undo their own steps in reverse on failure.</summary>
    public void Apply(Plan plan, Func<CardIdentity>? newCard = null)
    {
        _ = newCard;
        if (!plan.Ok) throw new GameFolderException(string.Join(" ", plan.Problems));
        var again = Preview(plan.Main, plan.Cab); // the world may have changed since the preview
        if (!again.Ok) throw new GameFolderException(string.Join(" ", again.Problems));
        if (plan.Convert) { ApplyConvert(again); return; }
        var tmp = plan.Cab + CreatingSuffix;
        if (Directory.Exists(tmp)) RemoveTree(tmp); // leftover from a failed try; never leave it blocking this name
        Directory.CreateDirectory(tmp);
        try
        {
            foreach (var s in again.Steps)
            {
                var dst = Path.Combine(tmp, s.RelPath);
                switch (s.Kind)
                {
                    case Kind.MakeDir: Directory.CreateDirectory(dst); break;
                    case Kind.Copy: CopyFile(Path.Combine(plan.Main, s.RelPath), dst); break;
                    case Kind.Link: _links.Create(dst, s.Target!); break;
                    case Kind.NewCard: break; // never write card.ini
                }
            }
            if (Directory.Exists(plan.Cab)) Directory.Delete(plan.Cab, recursive: false); // only ever an empty folder here
            Directory.Move(tmp, plan.Cab);
        }
        catch (Exception ex)
        {
            try { RemoveTree(tmp); }
            catch (Exception clean) { throw new GameFolderException("Creating the cab folder failed, and the half-made " + Path.GetFileName(tmp) + " folder couldn't be removed: " + clean.Message, ex); }
            throw;
        }
    }

    private void ApplyConvert(Plan plan)
    {
        var done = new Stack<Action>();
        try
        {
            foreach (var s in plan.Steps)
            {
                var path = Path.Combine(plan.Cab, s.RelPath);
                if (s.Kind == Kind.MoveAside)
                {
                    var aside = Path.Combine(plan.Cab, s.Target!);
                    Directory.Move(path, aside);
                    done.Push(() => Directory.Move(aside, path));
                }
                else if (s.Kind == Kind.Link)
                {
                    _links.Create(path, s.Target!);
                    done.Push(() => _links.Remove(path));
                }
            }
        }
        catch
        {
            while (done.Count > 0) { try { done.Pop()(); } catch { } }
            throw;
        }
    }

    /// <summary>Link state of the shared folders in a cab folder (Game folders page badge).</summary>
    public IReadOnlyList<LinkStatus> Status(string main, string cab)
    {
        var list = new List<LinkStatus>();
        foreach (var d in SharedDirs)
        {
            var p = Path.Combine(cab, d);
            var t = _links.TargetOf(p);
            if (t is null) list.Add(new(d, Directory.Exists(p) ? "own copy" : "missing", null));
            else if (!Directory.Exists(t)) list.Add(new(d, "broken link", t));
            else list.Add(new(d, SamePath(t, Path.Combine(main, d)) ? "linked" : "linked elsewhere", t));
        }
        return list;
    }

    /// <summary>One badge for a folder (no main folder needed): "linked" when every shared folder is a link to a folder
    /// that exists, "broken" when a link points nowhere, "partly linked", or "own copy".</summary>
    public string Badge(string folder)
    {
        int links = 0, broken = 0;
        foreach (var d in SharedDirs)
        {
            var t = _links.TargetOf(Path.Combine(folder, d));
            if (t is null) continue;
            links++; if (!Directory.Exists(t)) broken++;
        }
        return broken > 0 ? "broken" : links == SharedDirs.Length ? "linked" : links > 0 ? "partly linked" : "own copy";
    }

    /// <summary>
    /// Undo: removes this cab's links (never the main folder's files) and puts back the newest moved-aside copy if
    /// there is one. A cab without a moved-aside copy is left without that folder until the user copies it back.
    /// Also cleans up a half-made <c>.creating</c> folder.
    /// </summary>
    public IReadOnlyList<string> Unlink(string cab)
    {
        cab = Path.GetFullPath(cab);
        var said = new List<string>();
        if (Directory.Exists(cab + CreatingSuffix)) { RemoveTree(cab + CreatingSuffix); said.Add("Removed a half-made cab folder."); }
        if (!Directory.Exists(cab)) return said;
        if (Busy(cab) is { } why) throw new GameFolderException(why);
        foreach (var d in SharedDirs)
        {
            var p = Path.Combine(cab, d);
            if (_links.TargetOf(p) is null) continue;
            _links.Remove(p);
            var aside = Directory.EnumerateDirectories(cab, d + BeforeLinkTag + "*").OrderByDescending(x => x, StringComparer.Ordinal).FirstOrDefault();
            if (aside is not null) { Directory.Move(aside, p); said.Add($"{d}: link removed, the cab's own copy is back."); }
            else said.Add($"{d}: link removed. This cab has no own copy; copy {d} from the main folder before starting it.");
        }
        return said;
    }

    /// <summary>Clears ReadOnly, Hidden and System on a destination file or folder so it can be overwritten or deleted.
    /// Never call this on the main folder: only on copies under <c>.creating</c> or a leftover of one.</summary>
    public static void ClearWriteAttrs(string path)
    {
        FileAttributes attrs;
        try { attrs = File.GetAttributes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return; }
        const FileAttributes block = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        if ((attrs & block) == 0) return;
        File.SetAttributes(path, attrs & ~block);
    }

    /// <summary>Copies one file into the new cab folder and clears write-blocking attributes on the copy only. The source is never changed.</summary>
    public static void CopyFile(string src, string dst)
    {
        var dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(dst)) { ClearWriteAttrs(dst); File.Delete(dst); }
        File.Copy(src, dst, overwrite: false);
        ClearWriteAttrs(dst);
    }

    public sealed record Leftover(string Path, string Name, string CabPath, string CabName, long Bytes);

    /// <summary>Half-made <c>&lt;name&gt;.creating</c> folders next to listed game folders (failed creates).</summary>
    public static IReadOnlyList<Leftover> FindLeftovers(IEnumerable<string> listedFolders)
    {
        var parents = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var f in listedFolders)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            try
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(f.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                if (parent is not null) parents.Add(parent);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { }
        }
        var list = new List<Leftover>();
        foreach (var parent in parents)
        {
            if (!Directory.Exists(parent)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(parent, "*" + CreatingSuffix); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var d in dirs)
            {
                var name = Path.GetFileName(d);
                if (!name.EndsWith(CreatingSuffix, StringComparison.OrdinalIgnoreCase) || name.Length <= CreatingSuffix.Length) continue;
                var cabName = name[..^CreatingSuffix.Length];
                list.Add(new(d, name, Path.Combine(parent, cabName), cabName, DirBytes(d)));
            }
        }
        return list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Deletes a leftover <c>.creating</c> folder (attributes cleared first). Running cabs and any folder that is not a leftover are left alone.</summary>
    public void CleanLeftover(string creatingPath)
    {
        creatingPath = Path.GetFullPath(creatingPath);
        var name = Path.GetFileName(creatingPath);
        if (!name.EndsWith(CreatingSuffix, StringComparison.OrdinalIgnoreCase) || name.Length <= CreatingSuffix.Length)
            throw new GameFolderException("That's not a half-made cab folder.");
        if (Busy(creatingPath) is { } why) throw new GameFolderException(why);
        if (!Directory.Exists(creatingPath)) return;
        RemoveTree(creatingPath);
    }

    /// <summary>Deletes a folder tree, removing links first so nothing behind a link is ever touched. Write-blocking attributes are cleared so a read-only copy can be removed.</summary>
    private void RemoveTree(string dir)
    {
        if (!Directory.Exists(dir) && _links.TargetOf(dir) is null) return;
        if (_links.TargetOf(dir) is not null) { _links.Remove(dir); return; }
        var opts = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = true, ReturnSpecialDirectories = false };
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", opts)) RemoveTree(sub);
        foreach (var f in Directory.EnumerateFiles(dir, "*", opts)) { ClearWriteAttrs(f); File.Delete(f); }
        ClearWriteAttrs(dir);
        Directory.Delete(dir, recursive: false);
    }

    private static long DirBytes(string dir)
    {
        long n = 0;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
            n += f.Length;
        return n;
    }

    /// <summary>Null when both trees hold the same relative paths with the same sizes; otherwise the first difference.</summary>
    public static string? FirstDifference(string a, string b)
    {
        static Dictionary<string, long> Index(string root) => new DirectoryInfo(root)
            .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
            .ToDictionary(f => Path.GetRelativePath(root, f.FullName).ToUpperInvariant(), f => f.Length);
        var ia = Index(a); var ib = Index(b);
        foreach (var (k, v) in ia)
        {
            if (!ib.TryGetValue(k, out var w)) return "missing " + k.ToLowerInvariant();
            if (v != w) return "different size: " + k.ToLowerInvariant();
        }
        foreach (var k in ib.Keys) if (!ia.ContainsKey(k)) return "extra file " + k.ToLowerInvariant();
        return null;
    }

    private string Stamp() => _now().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
}
